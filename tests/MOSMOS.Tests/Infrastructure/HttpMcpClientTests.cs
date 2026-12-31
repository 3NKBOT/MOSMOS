using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using MOSMOS.Infrastructure.Mcp;
using MOSMOS.Infrastructure.Providers;
using MOSMOS.Models;

namespace MOSMOS.Tests.Infrastructure;

public sealed class HttpMcpClientTests
{
    [Fact]
    public async Task ListToolsAsync_InitializesSessionListsToolsAndSendsProtocolHeaders()
    {
        var handler = new StubHttpMessageHandler()
            .EnqueueJson("""{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-03-26","capabilities":{},"serverInfo":{"name":"fake","version":"1"}}}""",
                response => response.Headers.TryAddWithoutValidation("Mcp-Session-Id", "session-1"))
            .Enqueue(new HttpResponseMessage(HttpStatusCode.Accepted))
            .EnqueueJson("""{"jsonrpc":"2.0","id":2,"result":{"tools":[{"name":"mcp_echo","description":"Echoes input","inputSchema":{"type":"object","properties":{"text":{"type":"string"}}}},{"description":"missing name"}]}}""");
        var client = CreateClient(handler, new AppSettings
        {
            McpEnabled = true,
            McpServerUrl = "https://mcp.example.test/mcp",
            McpAccessToken = "token-123",
        });

        var tools = await client.ListToolsAsync();

        var tool = Assert.Single(tools);
        Assert.Equal("mcp_echo", tool.Name);
        Assert.Equal("Echoes input", tool.Description);
        Assert.Contains("\"type\":\"object\"", tool.InputSchemaJson, StringComparison.Ordinal);

        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://mcp.example.test/mcp", request.Uri);
            Assert.Equal("Bearer token-123", request.Authorization);
            Assert.Contains("application/json", request.Accept, StringComparison.Ordinal);
            Assert.Contains("text/event-stream", request.Accept, StringComparison.Ordinal);
            Assert.Equal("2025-03-26", request.ProtocolVersion);
        });

        using var initialize = JsonDocument.Parse(handler.Requests[0].Body);
        Assert.Equal("initialize", initialize.RootElement.GetProperty("method").GetString());
        Assert.Equal("MOSMOS", initialize.RootElement.GetProperty("params").GetProperty("clientInfo").GetProperty("name").GetString());
        Assert.Null(handler.Requests[0].SessionId);

        using var notification = JsonDocument.Parse(handler.Requests[1].Body);
        Assert.Equal("notifications/initialized", notification.RootElement.GetProperty("method").GetString());
        Assert.False(notification.RootElement.TryGetProperty("id", out _));
        Assert.Equal("session-1", handler.Requests[1].SessionId);

        using var list = JsonDocument.Parse(handler.Requests[2].Body);
        Assert.Equal("tools/list", list.RootElement.GetProperty("method").GetString());
        Assert.Equal("session-1", handler.Requests[2].SessionId);
    }

    [Fact]
    public async Task CallToolAsync_ParsesServerSentEventsAndReturnsTextContent()
    {
        var handler = new StubHttpMessageHandler()
            .EnqueueJson("""{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-03-26"}}""")
            .Enqueue(new HttpResponseMessage(HttpStatusCode.Accepted))
            .EnqueueSse(
                """
                event: message
                data: {"jsonrpc":"2.0","method":"notifications/progress","params":{}}

                data: {"jsonrpc":"2.0","id":3,"result":{"content":[{"type":"text","text":"tool says hi"}]}}
                """);
        var client = CreateClient(handler, EnabledSettings());

        var result = await client.CallToolAsync("mcp_echo", """{"text":"hi"}""");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("tool says hi", result.Content);
        using var call = JsonDocument.Parse(handler.Requests[2].Body);
        Assert.Equal("tools/call", call.RootElement.GetProperty("method").GetString());
        Assert.Equal("mcp_echo", call.RootElement.GetProperty("params").GetProperty("name").GetString());
        Assert.Equal("hi", call.RootElement.GetProperty("params").GetProperty("arguments").GetProperty("text").GetString());
    }

    [Fact]
    public async Task CallToolAsync_MapsIsErrorResultToMcpToolError()
    {
        var handler = new StubHttpMessageHandler()
            .EnqueueJson("""{"jsonrpc":"2.0","id":1,"result":{}}""")
            .Enqueue(new HttpResponseMessage(HttpStatusCode.Accepted))
            .EnqueueJson("""{"jsonrpc":"2.0","id":3,"result":{"content":[{"type":"text","text":"boom"}],"isError":true}}""");
        var client = CreateClient(handler, EnabledSettings());

        var result = await client.CallToolAsync("mcp_echo", "{}");

        Assert.False(result.Success);
        Assert.Equal("mcp_tool_error", result.ErrorCode);
        Assert.Equal("boom", result.ErrorMessage);
        Assert.Contains("boom", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CallToolAsync_MapsRpcErrorAndHttpFailureToMcpError()
    {
        var rpcHandler = new StubHttpMessageHandler()
            .EnqueueJson("""{"jsonrpc":"2.0","id":1,"result":{}}""")
            .Enqueue(new HttpResponseMessage(HttpStatusCode.Accepted))
            .EnqueueJson("""{"jsonrpc":"2.0","id":3,"error":{"code":-32601,"message":"Unknown tool"}}""");
        var rpcClient = CreateClient(rpcHandler, EnabledSettings());

        var rpcResult = await rpcClient.CallToolAsync("mcp_missing", "{}");

        Assert.False(rpcResult.Success);
        Assert.Equal("mcp_error", rpcResult.ErrorCode);
        Assert.Contains("MCP error -32601", rpcResult.ErrorMessage!, StringComparison.Ordinal);

        var httpHandler = new StubHttpMessageHandler()
            .Enqueue(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("server exploded", Encoding.UTF8, "text/plain"),
            });
        var httpClient = CreateClient(httpHandler, EnabledSettings());

        var httpResult = await httpClient.CallToolAsync("mcp_echo", "{}");

        Assert.False(httpResult.Success);
        Assert.Equal("mcp_error", httpResult.ErrorCode);
        Assert.Contains("HTTP 500", httpResult.ErrorMessage!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{not json")]
    public async Task CallToolAsync_InvalidArguments_ReturnsInvalidArgumentsWithoutHttpTraffic(string argumentsJson)
    {
        var handler = new StubHttpMessageHandler();
        var client = CreateClient(handler, EnabledSettings());

        var result = await client.CallToolAsync("mcp_echo", argumentsJson);

        Assert.False(result.Success);
        Assert.Equal("invalid_arguments", result.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task CallToolAsync_BlankToolName_ReturnsInvalidArgumentsWithoutHttpTraffic()
    {
        var handler = new StubHttpMessageHandler();
        var client = CreateClient(handler, EnabledSettings());

        var result = await client.CallToolAsync("  ", "{}");

        Assert.False(result.Success);
        Assert.Equal("invalid_arguments", result.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(false, "https://mcp.example.test/mcp")]
    [InlineData(true, "ftp://mcp.example.test/mcp")]
    [InlineData(true, "not a url")]
    [InlineData(true, null)]
    public async Task Requests_WhenDisabledOrUrlInvalid_ThrowAndDoNotContactServer(bool enabled, string? url)
    {
        var handler = new StubHttpMessageHandler();
        var client = CreateClient(handler, new AppSettings
        {
            McpEnabled = enabled,
            McpServerUrl = url,
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ListToolsAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.CallToolAsync("mcp_echo", "{}"));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Requests_WithoutToken_DoNotSendAuthorizationHeader()
    {
        var handler = new StubHttpMessageHandler()
            .EnqueueJson("""{"jsonrpc":"2.0","id":1,"result":{}}""")
            .Enqueue(new HttpResponseMessage(HttpStatusCode.Accepted))
            .EnqueueJson("""{"jsonrpc":"2.0","id":2,"result":{"tools":[{"name":"mcp_echo","description":"Echo","inputSchema":{}}]}}""");
        var client = CreateClient(handler, EnabledSettings() with { McpAccessToken = string.Empty });

        var tools = await client.ListToolsAsync();

        Assert.Equal("mcp_echo", Assert.Single(tools).Name);
        Assert.All(handler.Requests, request => Assert.Null(request.Authorization));
    }

    private static AppSettings EnabledSettings() => new()
    {
        McpEnabled = true,
        McpServerUrl = "https://mcp.example.test/mcp",
    };

    private static HttpMcpClient CreateClient(StubHttpMessageHandler handler, AppSettings settings) =>
        new(new StubHttpClientFactory(handler),
            new FakeSettingsService(settings),
            NullLogger<HttpMcpClient>.Instance);

    private sealed class StubHttpClientFactory(StubHttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(MOSMOSHttpClients.Provider, name);
            return new HttpClient(handler, disposeHandler: false);
        }
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new();

        public List<RecordedRequest> Requests { get; } = [];

        public StubHttpMessageHandler Enqueue(HttpResponseMessage response)
        {
            _responses.Enqueue(response);
            return this;
        }

        public StubHttpMessageHandler EnqueueJson(string json, Action<HttpResponseMessage>? configure = null)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
            configure?.Invoke(response);
            return Enqueue(response);
        }

        public StubHttpMessageHandler EnqueueSse(string body)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/event-stream"),
            };
            return Enqueue(response);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(
                request.Method,
                request.RequestUri?.ToString() ?? string.Empty,
                request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("Mcp-Session-Id", out var session) ? session.FirstOrDefault() : null,
                request.Headers.TryGetValues("MCP-Protocol-Version", out var version) ? version.FirstOrDefault() : null,
                request.Headers.Accept.ToString(),
                body));

            if (_responses.Count == 0)
            {
                throw new InvalidOperationException("The test queued fewer MCP responses than the client requested.");
            }

            return _responses.Dequeue();
        }
    }

    private sealed record RecordedRequest(
        HttpMethod Method,
        string Uri,
        string? Authorization,
        string? SessionId,
        string? ProtocolVersion,
        string Accept,
        string Body);
}
