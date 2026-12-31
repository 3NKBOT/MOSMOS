using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MOSMOS.Core.Abstractions;
using MOSMOS.Models;

namespace MOSMOS.Tools.Web;

public interface IInternetTool
{
    bool IsEnabled { get; }
}

public sealed record WebSearchResult(string Title, string Url, string Snippet);

/// <summary>
/// Searches the web (DuckDuckGo HTML by default with a Bing fallback, or a configured SearXNG instance) and reads
/// public web pages directly, converting HTML into plain text. Local and private network addresses are never fetched.
/// </summary>
public sealed partial class WebResearchClient : IDisposable
{
    public const int MaximumResults = 8;
    public const int MaximumSearchBytes = 1_000_000;
    public const int MaximumPageBytes = 1_000_000;
    public const int MaximumPageCharacters = 16_000;

    private const int MaximumRedirects = 5;
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36";

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);

    private readonly ISettingsService _settings;
    private readonly HttpClient _http;
    private readonly HttpClient? _pinnedHttp;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolveHost;

    public WebResearchClient(ISettingsService settings)
        : this(settings, handler: null, hostResolver: null, pinPublicHosts: true)
    {
    }

    public WebResearchClient(
        ISettingsService settings,
        HttpMessageHandler handler,
        Func<string, CancellationToken, Task<IPAddress[]>>? hostResolver = null)
        : this(settings, handler, hostResolver, pinPublicHosts: false)
    {
    }

    private WebResearchClient(
        ISettingsService settings,
        HttpMessageHandler? handler,
        Func<string, CancellationToken, Task<IPAddress[]>>? hostResolver,
        bool pinPublicHosts)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _resolveHost = hostResolver ?? ((host, cancellationToken) => Dns.GetHostAddressesAsync(host, cancellationToken));
        if (pinPublicHosts)
        {
            // Public mode dials only addresses validated inside the connect callback (no DNS-rebinding TOCTOU);
            // the local/non-public mode keeps normal resolution on a separate handler.
            _pinnedHttp = CreateClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.All,
                ConnectTimeout = TimeSpan.FromSeconds(15),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                ConnectCallback = ConnectToValidatedPublicHostAsync,
            });
            _http = CreateClient(CreateHandler());
        }
        else
        {
            ArgumentNullException.ThrowIfNull(handler);
            _pinnedHttp = null;
            _http = CreateClient(handler);
        }
    }

    private static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    };

    private static HttpClient CreateClient(HttpMessageHandler handler)
    {
        var client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
        return client;
    }

    /// <summary>
    /// Resolves the host, requires every resolved address to be public, and dials a validated public address
    /// directly. The handler still derives TLS SNI/certificate validation from the request authority.
    /// </summary>
    private async ValueTask<Stream> ConnectToValidatedPublicHostAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host.TrimEnd('.');
        var port = context.DnsEndPoint.Port;
        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            try
            {
                addresses = await _resolveHost(host, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or ArgumentException)
            {
                throw new HttpRequestException($"Could not resolve host '{host}'.", ex);
            }
        }

        if (addresses.Length == 0)
        {
            throw new HttpRequestException($"Could not resolve host '{host}'.");
        }

        if (addresses.Any(address => !WebUrlPolicy.IsPublicAddress(address)))
        {
            throw new HttpRequestException(WebUrlPolicy.BlockedAddressMessage);
        }

        SocketException? lastError = null;
        foreach (var address in addresses)
        {
            var endpointAddress = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            var socket = new Socket(endpointAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(endpointAddress, port), cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException ex)
            {
                lastError = ex;
                socket.Dispose();
            }
        }

        throw lastError is null
            ? new HttpRequestException($"Could not connect to host '{host}'.")
            : new HttpRequestException($"Could not connect to host '{host}': {lastError.Message}", lastError);
    }

    public bool IsEnabled => _settings.Current.InternetAccessEnabled;

    public async Task<ToolResult> SearchAsync(string query, CancellationToken cancellationToken)
    {
        var settings = _settings.Current;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);

        try
        {
            if (AppSettingsDefaults.IsSearxngWebSearchProvider(settings.WebSearchProvider))
            {
                return await SearchSearxngAsync(settings.SearchEndpoint, query, timeout.Token).ConfigureAwait(false);
            }

            return await SearchDuckDuckGoAsync(query, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ToolResult.Fail("web_timeout", "The search service did not respond within 60 seconds.");
        }
        catch (JsonException)
        {
            return ToolResult.Fail("invalid_response", "The search service did not return valid JSON. Check its JSON format setting.");
        }
        catch (RegexMatchTimeoutException)
        {
            return ToolResult.Fail("invalid_response", "The search service returned content that could not be processed.");
        }
    }

    public async Task<ToolResult> ReadAsync(string url, CancellationToken cancellationToken)
    {
        if (!WebUrlPolicy.TryValidate(url, out var target, out var urlError))
        {
            return ToolResult.Fail("blocked_address", urlError);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);

        try
        {
            var fetched = await FetchAsync(target!, MaximumPageBytes, requirePublicHost: true, timeout.Token).ConfigureAwait(false);
            if (fetched.ErrorCode is not null)
            {
                return ToolResult.Fail(fetched.ErrorCode, fetched.ErrorMessage ?? "The page could not be read.");
            }

            if (!IsSuccess(fetched.StatusCode))
            {
                return ToolResult.Fail("web_request_failed", $"The page returned HTTP {fetched.StatusCode}.");
            }

            var raw = DecodeText(fetched.Body, fetched.Charset);
            var mediaType = fetched.MediaType ?? string.Empty;
            string text;
            if (mediaType.Length == 0)
            {
                text = raw.TrimStart().StartsWith('<') ? WebContentText.ExtractReadableText(raw) : raw;
            }
            else if (IsHtmlMediaType(mediaType))
            {
                text = WebContentText.ExtractReadableText(raw);
            }
            else if (IsTextMediaType(mediaType))
            {
                text = raw;
            }
            else
            {
                return ToolResult.Fail(
                    "unsupported_content",
                    $"Only HTML and plain-text web pages can be read (the page is '{mediaType}').");
            }

            text = text.Trim();
            if (text.Length == 0)
            {
                text = "(The page contained no readable text.)";
            }
            else if (text.Length > MaximumPageCharacters)
            {
                text = text[..MaximumPageCharacters] + "\n[Page truncated]";
            }

            var source = string.Equals(fetched.FinalUri.AbsoluteUri, target!.AbsoluteUri, StringComparison.Ordinal)
                ? $"Source: {target.AbsoluteUri}"
                : $"Source: {target.AbsoluteUri}\nFinal URL: {fetched.FinalUri.AbsoluteUri}";
            return ToolResult.Ok($"{source}\n\n{text}", "Web page read.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ToolResult.Fail("web_timeout", "The page did not respond within 60 seconds.");
        }
        catch (RegexMatchTimeoutException)
        {
            return ToolResult.Fail("invalid_response", "The page content could not be processed.");
        }
    }

    private async Task<ToolResult> SearchDuckDuckGoAsync(string query, CancellationToken cancellationToken)
    {
        var encoded = Uri.EscapeDataString(query);
        var duckUri = new Uri($"https://html.duckduckgo.com/html/?q={encoded}");
        var duck = await FetchAsync(duckUri, MaximumSearchBytes, requirePublicHost: true, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<WebSearchResult> results = [];
        if (duck.ErrorCode is null && IsSuccess(duck.StatusCode) && !duck.Truncated)
        {
            results = ParseDuckDuckGo(DecodeText(duck.Body, duck.Charset));
        }

        if (results.Count == 0)
        {
            var bingUri = new Uri($"https://www.bing.com/search?q={encoded}&count={MaximumResults}&setlang=en-US&mkt=en-US");
            var bing = await FetchAsync(bingUri, MaximumSearchBytes, requirePublicHost: true, cancellationToken).ConfigureAwait(false);
            if (bing.ErrorCode is null && IsSuccess(bing.StatusCode) && !bing.Truncated)
            {
                results = ParseBing(DecodeText(bing.Body, bing.Charset));
            }

            if (results.Count == 0)
            {
                var duckOk = duck.ErrorCode is null && IsSuccess(duck.StatusCode) && !duck.Truncated;
                var bingOk = bing.ErrorCode is null && IsSuccess(bing.StatusCode) && !bing.Truncated;
                if (duckOk && bingOk)
                {
                    return ToolResult.Ok("No search results found.", "Web search completed.");
                }

                var problems = new[] { DescribeFetch("DuckDuckGo", duck), DescribeFetch("Bing", bing) }
                    .Where(problem => problem is not null)
                    .ToArray();
                return ToolResult.Fail("web_search_failed", $"Web search failed. {string.Join(" ", problems)}");
            }
        }

        return FormatResults(results);
    }

    private async Task<ToolResult> SearchSearxngAsync(string endpoint, string query, CancellationToken cancellationToken)
    {
        var searchUrl = $"{endpoint.TrimEnd('/')}/search?q={Uri.EscapeDataString(query)}&format=json";
        if (!WebUrlPolicy.TryValidateEndpoint(searchUrl, out var uri, out var urlError))
        {
            return ToolResult.Fail("invalid_endpoint", urlError);
        }

        var fetched = await FetchAsync(uri!, MaximumSearchBytes, requirePublicHost: false, cancellationToken).ConfigureAwait(false);
        if (fetched.ErrorCode is not null)
        {
            return ToolResult.Fail(fetched.ErrorCode, fetched.ErrorMessage ?? "The SearXNG request failed.");
        }

        if (!IsSuccess(fetched.StatusCode))
        {
            return ToolResult.Fail(
                "web_request_failed",
                $"SearXNG returned HTTP {fetched.StatusCode}. Check the connection and service settings.");
        }

        if (fetched.Truncated)
        {
            return ToolResult.Fail("response_too_large", "The search response exceeded the size limit.");
        }

        var json = DecodeText(fetched.Body, fetched.Charset);
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("results", out var resultElements) ||
            resultElements.ValueKind != JsonValueKind.Array)
        {
            return ToolResult.Fail("invalid_response", "SearXNG returned no results array. Ensure JSON output is enabled.");
        }

        var results = new List<WebSearchResult>();
        foreach (var item in resultElements.EnumerateArray().Take(MaximumResults))
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string Field(string name) => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? string.Empty
                : string.Empty;
            var title = WebContentText.CleanInline(Field("title"));
            var link = Field("url").Trim();
            var snippet = WebContentText.CleanInline(Field("content"));
            if (link.Length == 0)
            {
                continue;
            }

            results.Add(new WebSearchResult(title, link, snippet));
        }

        return FormatResults(results);
    }

    public static IReadOnlyList<WebSearchResult> ParseDuckDuckGo(string html)
    {
        var results = new List<WebSearchResult>();
        if (string.IsNullOrEmpty(html))
        {
            return results;
        }

        var anchors = DuckDuckGoResultPattern().Matches(html);
        for (var index = 0; index < anchors.Count && results.Count < MaximumResults; index++)
        {
            var anchor = anchors[index];
            var hrefMatch = HrefPattern().Match(anchor.Value);
            var url = ResolveDuckDuckGoUrl(hrefMatch.Success ? hrefMatch.Groups["href"].Value : null);
            var title = WebContentText.CleanInline(anchor.Groups["title"].Value);
            if (url is null || string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            var blockEnd = index + 1 < anchors.Count ? anchors[index + 1].Index : html.Length;
            var window = html.Substring(anchor.Index, blockEnd - anchor.Index);
            var snippetMatch = DuckDuckGoSnippetPattern().Match(window);
            var snippet = snippetMatch.Success ? WebContentText.CleanInline(snippetMatch.Groups["text"].Value) : string.Empty;
            results.Add(new WebSearchResult(title, url, snippet));
        }

        return results;
    }

    public static IReadOnlyList<WebSearchResult> ParseBing(string html)
    {
        var results = new List<WebSearchResult>();
        if (string.IsNullOrEmpty(html))
        {
            return results;
        }

        var blocks = BingResultPattern().Matches(html);
        for (var index = 0; index < blocks.Count && results.Count < MaximumResults; index++)
        {
            var blockEnd = index + 1 < blocks.Count ? blocks[index + 1].Index : html.Length;
            var block = html.Substring(blocks[index].Index, blockEnd - blocks[index].Index);
            var anchor = BingTitlePattern().Match(block);
            if (!anchor.Success)
            {
                continue;
            }

            var url = ResolveBingUrl(anchor.Groups["href"].Value);
            var title = WebContentText.CleanInline(anchor.Groups["title"].Value);
            if (url is null || string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            var snippet = string.Empty;
            foreach (Match paragraph in BingSnippetPattern().Matches(block))
            {
                snippet = WebContentText.CleanInline(paragraph.Groups["text"].Value);
                if (snippet.Length > 0)
                {
                    break;
                }
            }

            results.Add(new WebSearchResult(title, url, snippet));
        }

        return results;
    }

    private static string? ResolveDuckDuckGoUrl(string? rawHref)
    {
        if (string.IsNullOrWhiteSpace(rawHref))
        {
            return null;
        }

        var href = WebUtility.HtmlDecode(rawHref).Trim();
        if (href.StartsWith("//", StringComparison.Ordinal))
        {
            href = "https:" + href;
        }

        if (!Uri.TryCreate(href, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (uri.Host.EndsWith("duckduckgo.com", StringComparison.OrdinalIgnoreCase))
        {
            if (!uri.AbsolutePath.StartsWith("/l/", StringComparison.Ordinal))
            {
                return null;
            }

            foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = pair.IndexOf('=');
                if (separator <= 0 || !string.Equals(pair[..separator], "uddg", StringComparison.Ordinal))
                {
                    continue;
                }

                var decodedText = Uri.UnescapeDataString(pair[(separator + 1)..]);
                return IsHttpUrl(decodedText);
            }

            return null;
        }

        return IsHttpUrl(uri.AbsoluteUri);
    }

    private static string? ResolveBingUrl(string? rawHref)
    {
        if (string.IsNullOrWhiteSpace(rawHref))
        {
            return null;
        }

        var href = WebUtility.HtmlDecode(rawHref).Trim();
        if (!Uri.TryCreate(href, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (uri.Host.Equals("bing.com", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.EndsWith(".bing.com", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = pair.IndexOf('=');
                if (separator <= 0 || !string.Equals(pair[..separator], "u", StringComparison.Ordinal))
                {
                    continue;
                }

                var value = Uri.UnescapeDataString(pair[(separator + 1)..]);
                if (value.StartsWith("a1", StringComparison.Ordinal))
                {
                    value = value[2..];
                }

                try
                {
                    var base64 = value.Replace('-', '+').Replace('_', '/');
                    base64 = (base64.Length % 4) switch
                    {
                        2 => base64 + "==",
                        3 => base64 + "=",
                        _ => base64,
                    };
                    var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(base64));
                    return IsHttpUrl(decoded);
                }
                catch (FormatException)
                {
                    return null;
                }
            }

            return null;
        }

        return IsHttpUrl(uri.AbsoluteUri);
    }

    private static string? IsHttpUrl(string candidate) =>
        Uri.TryCreate(candidate, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri.AbsoluteUri
            : null;

    private static ToolResult FormatResults(IReadOnlyList<WebSearchResult> results)
    {
        var output = new StringBuilder();
        var count = 0;
        foreach (var result in results.Take(MaximumResults))
        {
            var url = result.Url.Trim();
            if (url.Length == 0)
            {
                continue;
            }

            output.AppendLine(Limit(result.Title.Trim(), 200));
            output.AppendLine(Limit(url, 1500));
            var snippet = result.Snippet.Trim();
            if (snippet.Length > 0)
            {
                output.AppendLine(Limit(snippet, 700));
            }

            output.AppendLine();
            count++;
        }

        return count == 0
            ? ToolResult.Ok("No search results found.", "Web search completed.")
            : ToolResult.Ok(output.ToString(), "Web search completed.");
    }

    private static string? DescribeFetch(string name, FetchOutcome outcome)
    {
        if (outcome.ErrorCode is not null)
        {
            return $"{name}: {outcome.ErrorMessage}";
        }

        if (outcome.Truncated)
        {
            return $"{name}: the response exceeded the size limit.";
        }

        return IsSuccess(outcome.StatusCode) ? null : $"{name} returned HTTP {outcome.StatusCode}.";
    }

    private async Task<FetchOutcome> FetchAsync(Uri initial, int maxBytes, bool requirePublicHost, CancellationToken cancellationToken)
    {
        var current = initial;
        for (var hop = 0; hop <= MaximumRedirects; hop++)
        {
            if (requirePublicHost)
            {
                if (!WebUrlPolicy.TryValidate(current, out var urlError))
                {
                    return new FetchOutcome([], 0, null, null, current, "blocked_address", urlError);
                }

                var hostError = await ValidatePublicHostAsync(current, cancellationToken).ConfigureAwait(false);
                if (hostError is not null)
                {
                    var code = string.Equals(hostError, WebUrlPolicy.BlockedAddressMessage, StringComparison.Ordinal)
                        ? "blocked_address"
                        : "web_request_failed";
                    return new FetchOutcome([], 0, null, null, current, code, hostError);
                }
            }
            else if (!WebUrlPolicy.IsHttpEndpoint(current))
            {
                return new FetchOutcome(
                    [], 0, null, null, current, "invalid_endpoint", "Provide an absolute HTTP or HTTPS endpoint URL.");
            }

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                var client = requirePublicHost && _pinnedHttp is not null ? _pinnedHttp : _http;
                using var response = await client
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);

                if (IsRedirect(response.StatusCode) && response.Headers.Location is { } location)
                {
                    current = location.IsAbsoluteUri ? location : new Uri(current, location);
                    continue;
                }

                if (IsRedirect(response.StatusCode))
                {
                    return new FetchOutcome(
                        [], (int)response.StatusCode, null, null, current, "web_request_failed",
                        $"HTTP {(int)response.StatusCode} redirect had no location.");
                }

                var (body, truncated) = await ReadBodyAsync(response.Content, maxBytes, cancellationToken).ConfigureAwait(false);
                var contentType = response.Content.Headers.ContentType;
                return new FetchOutcome(
                    body,
                    (int)response.StatusCode,
                    contentType?.CharSet,
                    contentType?.MediaType,
                    current,
                    Truncated: truncated);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException ex)
            {
                return new FetchOutcome([], 0, null, null, current, "web_request_failed", Describe(ex));
            }
            catch (IOException ex)
            {
                return new FetchOutcome([], 0, null, null, current, "web_request_failed", ex.Message);
            }
        }

        return new FetchOutcome([], 0, null, null, current, "web_request_failed", "The page redirected too many times.");
    }

    private async Task<string?> ValidatePublicHostAsync(Uri uri, CancellationToken cancellationToken)
    {
        var host = uri.IdnHost.TrimEnd('.');
        if (IPAddress.TryParse(host, out var literal))
        {
            return WebUrlPolicy.IsPublicAddress(literal) ? null : WebUrlPolicy.BlockedAddressMessage;
        }

        IPAddress[] addresses;
        try
        {
            addresses = await _resolveHost(host, cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException)
        {
            return $"Could not resolve host '{host}'.";
        }
        catch (ArgumentException)
        {
            return $"Could not resolve host '{host}'.";
        }

        if (addresses.Length == 0)
        {
            return $"Could not resolve host '{host}'.";
        }

        return addresses.Any(address => !WebUrlPolicy.IsPublicAddress(address))
            ? WebUrlPolicy.BlockedAddressMessage
            : null;
    }

    private static async Task<(byte[] Body, bool Truncated)> ReadBodyAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return (buffer.ToArray(), false);
            }

            var remaining = maxBytes - (int)buffer.Length;
            if (remaining <= 0)
            {
                return (buffer.ToArray(), true);
            }

            buffer.Write(chunk, 0, Math.Min(read, remaining));
            if (read > remaining)
            {
                return (buffer.ToArray(), true);
            }
        }
    }

    private static string DecodeText(byte[] body, string? charset)
    {
        if (body.Length == 0)
        {
            return string.Empty;
        }

        var encoding = Encoding.UTF8;
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                encoding = Encoding.GetEncoding(charset.Trim().Trim('"'));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                encoding = Encoding.UTF8;
            }
        }

        return encoding.GetString(body);
    }

    private static bool IsSuccess(int statusCode) => statusCode is >= 200 and < 300;

    private static bool IsRedirect(HttpStatusCode statusCode) => statusCode is
        HttpStatusCode.MovedPermanently or
        HttpStatusCode.Redirect or
        HttpStatusCode.RedirectMethod or
        HttpStatusCode.TemporaryRedirect or
        HttpStatusCode.PermanentRedirect;

    private static bool IsHtmlMediaType(string mediaType) =>
        mediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase) ||
        mediaType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase);

    private static bool IsTextMediaType(string mediaType) =>
        mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
        mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
        mediaType.Equals("application/xml", StringComparison.OrdinalIgnoreCase) ||
        mediaType.Equals("application/rss+xml", StringComparison.OrdinalIgnoreCase) ||
        mediaType.Equals("application/atom+xml", StringComparison.OrdinalIgnoreCase);

    private static string Describe(Exception exception)
    {
        if (exception is HttpRequestException &&
            exception.InnerException is not null &&
            exception.Message.Contains("error occurred while sending", StringComparison.OrdinalIgnoreCase))
        {
            return Describe(exception.InnerException);
        }

        return exception.Message;
    }

    private static string Limit(string value, int length) => value.Length <= length ? value : value[..length] + "…";

    public void Dispose()
    {
        _http.Dispose();
        _pinnedHttp?.Dispose();
    }

    private sealed record FetchOutcome(
        byte[] Body,
        int StatusCode,
        string? Charset,
        string? MediaType,
        Uri FinalUri,
        string? ErrorCode = null,
        string? ErrorMessage = null,
        bool Truncated = false);

    [GeneratedRegex(@"<a\b[^>]*\sclass\s*=\s*[""'][^""']*\bresult__a\b[^""']*[""'][^>]*>(?<title>.*?)</a>", RegexOptions.Singleline | RegexOptions.IgnoreCase, 3000)]
    private static partial Regex DuckDuckGoResultPattern();

    [GeneratedRegex(@"<(?<tag>[a-z][a-z0-9]*)\b[^>]*\sclass\s*=\s*[""'][^""']*\bresult__snippet\b[^""']*[""'][^>]*>(?<text>.*?)</\k<tag>>", RegexOptions.Singleline | RegexOptions.IgnoreCase, 3000)]
    private static partial Regex DuckDuckGoSnippetPattern();

    [GeneratedRegex(@"\shref\s*=\s*[""'](?<href>[^""']*)[""']", RegexOptions.IgnoreCase, 3000)]
    private static partial Regex HrefPattern();

    [GeneratedRegex(@"<li\b[^>]*\sclass\s*=\s*[""'][^""']*\bb_algo\b[^""']*[""'][^>]*>", RegexOptions.IgnoreCase, 3000)]
    private static partial Regex BingResultPattern();

    [GeneratedRegex(@"<h2\b[^>]*>\s*<a\b[^>]*\shref\s*=\s*[""'](?<href>[^""']+)[""'][^>]*>(?<title>.*?)</a>", RegexOptions.Singleline | RegexOptions.IgnoreCase, 3000)]
    private static partial Regex BingTitlePattern();

    [GeneratedRegex(@"<p\b[^>]*>(?<text>.*?)</p>", RegexOptions.Singleline | RegexOptions.IgnoreCase, 3000)]
    private static partial Regex BingSnippetPattern();
}
