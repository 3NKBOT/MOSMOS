using System.Net;
using System.Net.Http;
using System.Text;
using MOSMOS.Core.Agents;
using MOSMOS.Models;
using MOSMOS.Tools;
using MOSMOS.Tools.Web;
using Microsoft.Extensions.Logging.Abstractions;

namespace MOSMOS.Tests.Tools;

public sealed class WebResearchClientTests
{
    private const string DuckDuckGoHtml = """
        <html><body>
        <a class="result__a" href="//duckduckgo.com/y.js?ad_domain=ads.example">Sponsored result</a>
        <a class="result__a" href="//duckduckgo.com/l/?uddg=https%3A%2F%2Flearn.microsoft.com%2Fen-us%2Fdotnet%2Fwhats-new%2Fdotnet-10&amp;rut=abc">What&#x27;s new in <b>.NET 10</b> | Microsoft Learn</a>
        <a class="result__snippet" href="//duckduckgo.com/l/?uddg=https%3A%2F%2Flearn.microsoft.com%2Fen-us%2Fdotnet%2Fwhats-new%2Fdotnet-10">Learn about the <b>new features</b> in .NET 10.</a>
        <a class="result__a" href="https://example.com/docs">Example Docs</a>
        <div class="result__snippet">Plain <em>snippet</em> text.</div>
        </body></html>
        """;

    [Fact]
    public async Task SearchAsync_DuckDuckGoDefault_ParsesResultsAndSkipsAds()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(DuckDuckGoHtml, "text/html")));
        using var client = CreateClient(handler);

        var result = await client.SearchAsync("dotnet 10", CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains("What's new in .NET 10 | Microsoft Learn", result.Content, StringComparison.Ordinal);
        Assert.Contains("https://learn.microsoft.com/en-us/dotnet/whats-new/dotnet-10", result.Content, StringComparison.Ordinal);
        Assert.Contains("Learn about the new features in .NET 10.", result.Content, StringComparison.Ordinal);
        Assert.Contains("https://example.com/docs", result.Content, StringComparison.Ordinal);
        Assert.Contains("Plain snippet text.", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("Sponsored result", result.Content, StringComparison.Ordinal);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://html.duckduckgo.com/html/?q=dotnet%2010", request.Uri);
        Assert.Contains("Mozilla/5.0", request.Header("User-Agent"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchAsync_DuckDuckGoChallenge_FallsBackToBingAndDecodesLinks()
    {
        var target = "https://docs.example.com/guide";
        var encoded = "a1" + Convert.ToBase64String(Encoding.UTF8.GetBytes(target)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var bingHtml = $"""
            <html><body><ol>
            <li class="b_algo"><h2><a target="_blank" href="https://www.bing.com/ck/a?!&amp;&amp;p=abc&amp;u={encoded}&amp;ntb=1">Guide <strong>Title</strong></a></h2>
            <div class="b_caption"><p>Bing snippet text.</p></div></li>
            </ol></body></html>
            """;
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            if (request.RequestUri!.Host.Contains("duckduckgo", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(HttpTestResponses.Text("<html><body>challenge</body></html>", "text/html", HttpStatusCode.Accepted));
            }

            return Task.FromResult(HttpTestResponses.Text(bingHtml, "text/html"));
        });
        using var client = CreateClient(handler);

        var result = await client.SearchAsync("dotnet 10", CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains("Guide Title", result.Content, StringComparison.Ordinal);
        Assert.Contains(target, result.Content, StringComparison.Ordinal);
        Assert.Contains("Bing snippet text.", result.Content, StringComparison.Ordinal);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("bing.com/search?q=dotnet%2010", handler.Requests[1].Uri, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchAsync_WhenProvidersFail_ReturnsStructuredFailure()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        using var client = CreateClient(handler);

        var result = await client.SearchAsync("dotnet 10", CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("web_search_failed", result.ErrorCode);
        Assert.Contains("DuckDuckGo", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("Bing", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("503", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchAsync_SearxngProvider_QueriesConfiguredInstanceWithoutPublicHostRestriction()
    {
        var settings = new FakeSettingsService(AppSettingsDefaults.Create() with
        {
            WebSearchProvider = " SearXNG ",
            SearchEndpoint = "http://localhost:8080/",
        });
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Json(
            """{"results":[{"title":"Result <b>One</b>","url":"https://a.test/page","content":"Snippet text"}]}""")));
        using var client = new WebResearchClient(settings, handler, ResolveUnexpected);

        var result = await client.SearchAsync("hello world", CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains("Result One", result.Content, StringComparison.Ordinal);
        Assert.Contains("https://a.test/page", result.Content, StringComparison.Ordinal);
        Assert.Contains("Snippet text", result.Content, StringComparison.Ordinal);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("http://localhost:8080/search?q=hello%20world&format=json", request.Uri);
    }

    [Fact]
    public async Task SearchAsync_SearxngInvalidJson_ReturnsInvalidResponse()
    {
        var settings = new FakeSettingsService(AppSettingsDefaults.Create() with
        {
            WebSearchProvider = AppSettingsDefaults.SearxngSearchProvider,
        });
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text("not json", "application/json")));
        using var client = new WebResearchClient(settings, handler, ResolveUnexpected);

        var result = await client.SearchAsync("hello", CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("invalid_response", result.ErrorCode);
    }

    [Fact]
    public async Task SearchAsync_NoResultsFromWorkingProviders_ReturnsEmptySuccess()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text("<html><body>nothing</body></html>", "text/html")));
        using var client = CreateClient(handler);

        var result = await client.SearchAsync("zxqv-no-such-term", CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("No search results found.", result.Content);
    }

    [Fact]
    public async Task ReadAsync_HtmlPage_ExtractsReadableTextAndSkipsScriptsAndStyles()
    {
        const string html = """
            <!DOCTYPE html>
            <html><head><title>Ignored title</title><style>.x { color: red; }</style></head>
            <body><h1>Heading</h1><p>Hello <b>world</b> &amp; friends.</p><script>alert('injected')</script><noscript>Enable JS</noscript><p>Second paragraph.</p></body></html>
            """;
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(html, "text/html")));
        using var client = CreateClient(handler);

        var result = await client.ReadAsync("https://example.com/page", CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.StartsWith("Source: https://example.com/page\n\n", result.Content, StringComparison.Ordinal);
        Assert.Contains("Heading", result.Content, StringComparison.Ordinal);
        Assert.Contains("Hello world & friends.", result.Content, StringComparison.Ordinal);
        Assert.Contains("Second paragraph.", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("Ignored title", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("alert", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("Enable JS", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("color: red", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadAsync_LongPlainText_IsTruncated()
    {
        var text = new string('a', 20_000);
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(text, "text/plain")));
        using var client = CreateClient(handler);

        var result = await client.ReadAsync("https://example.com/long.txt", CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.EndsWith("[Page truncated]", result.Content, StringComparison.Ordinal);
        Assert.True(result.Content.Length < 16_500, $"Length was {result.Content.Length}.");
        Assert.StartsWith("Source: https://example.com/long.txt\n\n", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadAsync_FollowsPublicRedirectAndReportsFinalUrl()
    {
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            if (request.RequestUri!.AbsoluteUri == "https://example.com/start")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                redirect.Headers.Location = new Uri("/final", UriKind.Relative);
                return Task.FromResult(redirect);
            }

            return Task.FromResult(HttpTestResponses.Text("<p>Arrived at the final page.</p>", "text/html"));
        });
        using var client = CreateClient(handler);

        var result = await client.ReadAsync("https://example.com/start", CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains("Source: https://example.com/start", result.Content, StringComparison.Ordinal);
        Assert.Contains("Final URL: https://example.com/final", result.Content, StringComparison.Ordinal);
        Assert.Contains("Arrived at the final page.", result.Content, StringComparison.Ordinal);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData("http://localhost:8080/x")]
    [InlineData("http://sub.localhost/x")]
    [InlineData("http://127.0.0.1/")]
    [InlineData("http://10.0.0.5/")]
    [InlineData("http://172.16.0.1/")]
    [InlineData("http://192.168.1.1/")]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("http://100.64.0.1/")]
    [InlineData("http://0.0.0.0/")]
    [InlineData("http://[::1]/")]
    [InlineData("http://router.local/")]
    [InlineData("http://service.internal/")]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("ftp://example.com/file.txt")]
    [InlineData("https://user:pass@example.com/")]
    public async Task ReadAsync_BlocksLocalPrivateAndNonHttpUrlsWithoutSendingRequests(string url)
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text("should not be read", "text/html")));
        using var client = CreateClient(handler);

        var result = await client.ReadAsync(url, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("blocked_address", result.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ReadAsync_BlocksHostNameThatResolvesToPrivateAddress()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text("should not be read", "text/html")));
        using var client = new WebResearchClient(
            new FakeSettingsService(AppSettingsDefaults.Create()),
            handler,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("10.1.2.3") }));

        var result = await client.ReadAsync("https://intranet.example.test/secret", CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("blocked_address", result.ErrorCode);
        Assert.Contains("Local and private network addresses", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ReadAsync_BlocksRedirectToLocalAddress()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
            redirect.Headers.Location = new Uri("http://127.0.0.1/admin");
            return Task.FromResult(redirect);
        });
        using var client = CreateClient(handler);

        var result = await client.ReadAsync("https://example.com/jump", CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("blocked_address", result.ErrorCode);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://example.com/jump", request.Uri);
    }

    [Fact]
    public async Task ReadAsync_UnsupportedContentType_ReturnsFailure()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text("%PDF-1.4", "application/pdf")));
        using var client = CreateClient(handler);

        var result = await client.ReadAsync("https://example.com/file.pdf", CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("unsupported_content", result.ErrorCode);
        Assert.Contains("application/pdf", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadAsync_HttpErrorStatus_ReturnsFailure()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));
        using var client = CreateClient(handler);

        var result = await client.ReadAsync("https://example.com/missing", CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("web_request_failed", result.ErrorCode);
        Assert.Contains("HTTP 404", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InternetTools_AreHiddenWhenDisabledAndValidatedWhenEnabled()
    {
        var settings = new FakeSettingsService(AppSettingsDefaults.Create() with { InternetAccessEnabled = false });
        using var client = new WebResearchClient(settings, new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text("{}", "application/json"))), ResolvePublic);
        var registry = new ToolRegistry(
            [new SearchWebTool(client), new ReadWebpageTool(client)],
            NullLogger<ToolRegistry>.Instance);

        Assert.Empty(registry.GetTools());
        var disabled = registry.Validate(new ToolCall("1", "search_web", """{"query":"dotnet"}"""));
        Assert.False(disabled.IsValid);
        Assert.Equal("internet_disabled", disabled.ErrorCode);

        await settings.SaveAsync(settings.Current with { InternetAccessEnabled = true });

        Assert.Equal(["read_webpage", "search_web"], registry.GetTools().Select(tool => tool.Name).ToArray());
        Assert.True(registry.Validate(new ToolCall("2", "search_web", """{"query":"dotnet"}""")).IsValid);
        var blocked = registry.Validate(new ToolCall("3", "read_webpage", """{"url":"http://localhost:8080/"}"""));
        Assert.False(blocked.IsValid);
        Assert.Equal("invalid_arguments", blocked.ErrorCode);
        Assert.Contains("Local and private network addresses", blocked.ErrorMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("93.184.216.34", true)]
    [InlineData("172.32.0.1", true)]
    [InlineData("2606:2800:220:1:248:1893:25c8:1946", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("10.0.0.1", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.1.1", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("192.168.0.1", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("::1", false)]
    [InlineData("fc00::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("2002:7f00:1::", false)]
    public void WebUrlPolicy_ClassifiesPublicAndPrivateAddresses(string address, bool expected)
    {
        Assert.Equal(expected, WebUrlPolicy.IsPublicAddress(IPAddress.Parse(address)));
    }

    private static WebResearchClient CreateClient(StubHttpMessageHandler handler) =>
        new(new FakeSettingsService(AppSettingsDefaults.Create()), handler, ResolvePublic);

    private static Task<IPAddress[]> ResolvePublic(string host, CancellationToken cancellationToken) =>
        Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") });

    private static Task<IPAddress[]> ResolveUnexpected(string host, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("DNS resolution should not be used for this request.");
}
