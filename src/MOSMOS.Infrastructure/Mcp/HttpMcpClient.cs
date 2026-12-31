using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Mcp;
using MOSMOS.Infrastructure.Providers;
using MOSMOS.Models;
using Microsoft.Extensions.Logging;

namespace MOSMOS.Infrastructure.Mcp;

/// <summary>
/// Minimal MCP client over Streamable HTTP (JSON-RPC 2.0). Performs the initialize handshake, then lists and calls tools.
/// It never spawns a process; only the explicitly configured HTTP(S) endpoint is contacted.
/// </summary>
public sealed class HttpMcpClient(
    IHttpClientFactory httpClientFactory,
    ISettingsService settingsService,
    ILogger<HttpMcpClient> logger) : IMcpClient
{
    private const string ClientProtocolVersion = "2025-03-26";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _sessionId;
    private string? _sessionKey;
    private string? _protocolVersion;
    private bool _initialized;
    private int _nextId;

    public async Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken cancellationToken = default)
    {
        var settings = RequireEnabledSettings();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureInitializedAsync(settings, cancellationToken).ConfigureAwait(false);
            var id = Interlocked.Increment(ref _nextId);
            var result = await SendRequestAsync(settings, "tools/list", new Dictionary<string, object?>(), id, cancellationToken)
                .ConfigureAwait(false);

            var tools = new List<McpToolDescriptor>();
            if (!result.TryGetProperty("tools", out var array) || array.ValueKind != JsonValueKind.Array)
            {
                return tools;
            }

            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("name", out var nameElement) ||
                    nameElement.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var name = nameElement.GetString()!.Trim();
                if (name.Length == 0)
                {
                    continue;
                }

                var description = item.TryGetProperty("description", out var descriptionElement) &&
                                  descriptionElement.ValueKind == JsonValueKind.String
                    ? descriptionElement.GetString() ?? string.Empty
                    : string.Empty;
                var schema = item.TryGetProperty("inputSchema", out var schemaElement)
                    ? schemaElement.GetRawText()
                    : "{}";
                tools.Add(new McpToolDescriptor(name, description, schema));
            }

            return tools;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ToolResult> CallToolAsync(string toolName, string argumentsJson, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(toolName))
        {
            return ToolResult.Fail("invalid_arguments", "The MCP tool name is required.");
        }

        var settings = RequireEnabledSettings();
        JsonElement arguments;
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return ToolResult.Fail("invalid_arguments", "MCP tool arguments must be a JSON object.");
            }

            arguments = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            return ToolResult.Fail("invalid_arguments", $"MCP tool arguments are not valid JSON: {ex.Message}");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureInitializedAsync(settings, cancellationToken).ConfigureAwait(false);
            var id = Interlocked.Increment(ref _nextId);
            var parameters = new Dictionary<string, object?>
            {
                ["name"] = toolName.Trim(),
                ["arguments"] = arguments,
            };
            var result = await SendRequestAsync(settings, "tools/call", parameters, id, cancellationToken)
                .ConfigureAwait(false);

            var isError = result.TryGetProperty("isError", out var errorFlag) &&
                          errorFlag.ValueKind == JsonValueKind.True;
            var text = ExtractContent(result);
            if (string.IsNullOrWhiteSpace(text))
            {
                text = result.TryGetProperty("structuredContent", out var structured)
                    ? structured.GetRawText()
                    : string.Empty;
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                text = isError ? "The MCP tool reported an error without details." : "(the MCP tool returned no output)";
            }

            return isError
                ? ToolResult.Fail("mcp_tool_error", text)
                : ToolResult.Ok(text, toolName.Trim());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "MCP request for tool {ToolName} failed.", toolName);
            return ToolResult.Fail("mcp_error", $"MCP tool '{toolName}' failed: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    private AppSettings RequireEnabledSettings()
    {
        var settings = settingsService.Current;
        if (!settings.McpEnabled)
        {
            throw new InvalidOperationException("MCP is disabled in Settings.");
        }

        if (!Uri.TryCreate(settings.McpServerUrl?.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("The MCP server URL is not a valid HTTP(S) URL.");
        }

        return settings;
    }

    private async Task EnsureInitializedAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        var endpoint = GetEndpoint(settings);
        var token = settings.McpAccessToken ?? string.Empty;
        var key = endpoint + "|" + token;
        if (!string.Equals(_sessionKey, key, StringComparison.Ordinal))
        {
            _sessionKey = key;
            _sessionId = null;
            _protocolVersion = null;
            _initialized = false;
        }

        if (_initialized)
        {
            return;
        }

        var id = Interlocked.Increment(ref _nextId);
        var parameters = new Dictionary<string, object?>
        {
            ["protocolVersion"] = ClientProtocolVersion,
            ["capabilities"] = new Dictionary<string, object?>(),
            ["clientInfo"] = new Dictionary<string, object?> { ["name"] = "MOSMOS", ["version"] = "0.1" },
        };
        var result = await SendRequestAsync(settings, "initialize", parameters, id, cancellationToken, allowUninitialized: true)
            .ConfigureAwait(false);
        _protocolVersion = result.TryGetProperty("protocolVersion", out var version) && version.ValueKind == JsonValueKind.String
            ? version.GetString()
            : ClientProtocolVersion;
        try
        {
            await SendNotificationAsync(settings, "notifications/initialized", null, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _initialized = false;
            _sessionId = null;
            throw;
        }

        _initialized = true;
    }

    private async Task<JsonElement> SendRequestAsync(
        AppSettings settings,
        string method,
        object? parameters,
        int id,
        CancellationToken cancellationToken,
        bool allowUninitialized = false)
    {
        var payload = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
        };
        if (parameters is not null)
        {
            payload["params"] = parameters;
        }

        using var request = CreateRequest(settings, payload, allowUninitialized);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(RequestTimeout);
        using var response = await CreateClient()
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
            .ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                // Session expired/unknown: force a fresh handshake on the next call.
                _initialized = false;
                _sessionId = null;
            }

            throw new InvalidOperationException(
                $"MCP server returned HTTP {(int)response.StatusCode} {response.ReasonPhrase}: {Clip(body, 280)}");
        }

        // The initialize response carries the session id (when stateful) and the negotiated protocol version.
        if (method == "initialize")
        {
            var session = response.Headers.TryGetValues("Mcp-Session-Id", out var values)
                ? values.FirstOrDefault()
                : null;
            if (!string.IsNullOrWhiteSpace(session))
            {
                _sessionId = session.Trim();
            }
        }

        var content = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
        var root = ParseRpcPayload(body, content, id);
        if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
        {
            var code = error.TryGetProperty("code", out var codeElement) ? codeElement.ToString() : "error";
            var message = error.TryGetProperty("message", out var messageElement) ? messageElement.GetString() : null;
            throw new InvalidOperationException($"MCP error {code}: {message ?? "unknown error"}");
        }

        if (!root.TryGetProperty("result", out var result))
        {
            throw new InvalidOperationException("MCP response did not include a result.");
        }

        return result.Clone();
    }

    private async Task SendNotificationAsync(
        AppSettings settings,
        string method,
        object? parameters,
        CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
        };
        if (parameters is not null)
        {
            payload["params"] = parameters;
        }

        using var request = CreateRequest(settings, payload, allowUninitialized: false);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(RequestTimeout);
        using var response = await CreateClient().SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            throw new InvalidOperationException(
                $"MCP server returned HTTP {(int)response.StatusCode} {response.ReasonPhrase} for {method}: {Clip(body, 280)}");
        }
    }

    private HttpRequestMessage CreateRequest(AppSettings settings, Dictionary<string, object?> payload, bool allowUninitialized)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, GetEndpoint(settings))
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", _protocolVersion ?? ClientProtocolVersion);
        if (!allowUninitialized && !string.IsNullOrWhiteSpace(_sessionId))
        {
            request.Headers.TryAddWithoutValidation("Mcp-Session-Id", _sessionId);
        }

        var token = settings.McpAccessToken?.Trim();
        if (!string.IsNullOrEmpty(token))
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        }

        return request;
    }

    private HttpClient CreateClient() => httpClientFactory.CreateClient(MOSMOSHttpClients.Provider);

    private static string GetEndpoint(AppSettings settings) => settings.McpServerUrl!.Trim();

    private static JsonElement ParseRpcPayload(string body, string mediaType, int id)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            throw new InvalidOperationException("MCP server returned an empty response.");
        }

        if (mediaType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase) ||
            body.TrimStart().StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            JsonElement? fallback = null;
            foreach (var line in body.Split('\n'))
            {
                var trimmed = line.Trim();
                if (!trimmed.StartsWith("data:", StringComparison.Ordinal))
                {
                    continue;
                }

                var data = trimmed[5..].Trim();
                if (data.Length == 0 || data == "[DONE]")
                {
                    continue;
                }

                JsonElement candidate;
                try
                {
                    using var document = JsonDocument.Parse(data);
                    candidate = document.RootElement.Clone();
                }
                catch (JsonException)
                {
                    continue;
                }

                if (candidate.ValueKind == JsonValueKind.Object &&
                    candidate.TryGetProperty("id", out var idElement) &&
                    idElement.ValueKind == JsonValueKind.Number &&
                    idElement.TryGetInt32(out var numericId) &&
                    numericId == id)
                {
                    return candidate;
                }

                fallback = candidate;
            }

            return fallback ?? throw new InvalidOperationException("MCP event stream did not contain a JSON-RPC response.");
        }

        using var parsed = JsonDocument.Parse(body);
        if (parsed.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("MCP response was not a JSON object.");
        }

        return parsed.RootElement.Clone();
    }

    private static string ExtractContent(JsonElement result)
    {
        if (!result.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        foreach (var item in content.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (item.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
            {
                var value = text.GetString();
                if (!string.IsNullOrEmpty(value))
                {
                    parts.Add(value);
                }
                continue;
            }

            if (item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String)
            {
                parts.Add($"[{type.GetString()} content]");
            }
        }

        return string.Join("\n", parts);
    }

    private static string Clip(string? text, int max)
    {
        var value = text ?? string.Empty;
        return value.Length <= max ? value : value[..max] + "…";
    }
}
