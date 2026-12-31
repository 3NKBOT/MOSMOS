using System.Net;
using System.Text.Json;
using MOSMOS.Core.Exceptions;
using MOSMOS.Infrastructure.Providers;
using MOSMOS.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace MOSMOS.Tests.Providers;

public sealed class OpenAiCompatibleChatProviderTests
{
    private static readonly ProviderConfiguration CompatibleConfiguration = new()
    {
        Id = "openai-compatible",
        DisplayName = "OpenAI-compatible",
        Kind = ProviderKind.OpenAiCompatible,
        BaseUrl = "https://api.example.test/v1",
        ApiKey = "sk-test",
        IsEnabled = true,
        TimeoutSeconds = 30,
    };

    [Fact]
    public async Task GetModelsAsync_ParsesModelListAndSendsBearerToken()
    {
        const string json = """
            {
              "object": "list",
              "data": [
                { "id": "gpt-4o-mini", "object": "model" },
                { "id": "local-coder", "object": "model" },
                { "id": "" }
              ]
            }
            """;
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Json(json)));
        var provider = CreateProvider(handler);

        var models = await provider.GetModelsAsync(
            CompatibleConfiguration with { BaseUrl = "https://api.example.test/v1/" },
            CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://api.example.test/v1/models", request.Uri);
        Assert.Equal("Bearer sk-test", request.Authorization);
        Assert.Equal(new[] { "gpt-4o-mini", "local-coder" }, models.Select(model => model.ModelId).ToArray());
        Assert.All(models, model => Assert.Equal("openai-compatible", model.ProviderId));
    }

    [Fact]
    public async Task GetModelsAsync_WithoutApiKey_OmitsAuthorizationHeader()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Json("""{"data":[]}""")));
        var provider = CreateProvider(handler);

        var models = await provider.GetModelsAsync(CompatibleConfiguration with { ApiKey = " " }, CancellationToken.None);

        Assert.Empty(models);
        Assert.Null(Assert.Single(handler.Requests).Authorization);
    }

    [Fact]
    public async Task StreamChatAsync_ParsesSseDeltasUsageAndDoneMarker()
    {
        var sse = string.Join(
            "\r\n",
            """data: {"id":"1","choices":[{"delta":{"role":"assistant","content":"Hel"},"finish_reason":null}]}""",
            string.Empty,
            ": keep-alive comment",
            """data: {"id":"1","choices":[{"delta":{"content":"lo"},"finish_reason":null}]}""",
            string.Empty,
            """data: {"id":"1","choices":[{"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":9,"completion_tokens":4,"total_tokens":13}}""",
            string.Empty,
            "data: [DONE]",
            string.Empty);

        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(sse, "text/event-stream")));
        var provider = CreateProvider(handler);
        var request = new ChatRequest
        {
            ModelId = "gpt-4o-mini",
            Messages =
            [
                new ChatMessage(ChatRole.System, "Be brief."),
                new ChatMessage(ChatRole.User, "Hello"),
            ],
            Temperature = 0.7,
        };

        var events = await StreamAssertions.CollectAsync(provider.StreamChatAsync(CompatibleConfiguration, request, CancellationToken.None));

        Assert.Equal(3, events.Count);
        Assert.Equal("Hel", events[0].TextDelta);
        Assert.Equal("lo", events[1].TextDelta);
        Assert.Equal(ChatStreamEventKind.Completed, events[2].Kind);
        Assert.Equal("stop", events[2].FinishReason);
        Assert.Equal(9, events[2].PromptTokens);
        Assert.Equal(4, events[2].CompletionTokens);

        var captured = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, captured.Method);
        Assert.Equal("https://api.example.test/v1/chat/completions", captured.Uri);
        Assert.Equal("Bearer sk-test", captured.Authorization);
        Assert.Contains("text/event-stream", captured.Accept, StringComparison.Ordinal);

        using var body = JsonDocument.Parse(captured.Body!);
        var root = body.RootElement;
        Assert.Equal("gpt-4o-mini", root.GetProperty("model").GetString());
        Assert.True(root.GetProperty("stream").GetBoolean());
        Assert.Equal(0.7, root.GetProperty("temperature").GetDouble(), 3);

        var messages = root.GetProperty("messages");
        Assert.Equal(2, messages.GetArrayLength());
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("Be brief.", messages[0].GetProperty("content").GetString());
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        Assert.Equal("Hello", messages[1].GetProperty("content").GetString());
    }

    [Fact]
    public async Task StreamChatAsync_LocalControls_AreSentWhenConfigured()
    {
        var sse = string.Join(
            "\r\n",
            """data: {"id":"1","choices":[{"delta":{"content":"ok"},"finish_reason":"stop"}]}""",
            string.Empty,
            "data: [DONE]",
            string.Empty);
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(sse, "text/event-stream")));
        var provider = CreateProvider(handler);

        await StreamAssertions.CollectAsync(provider.StreamChatAsync(
            CompatibleConfiguration with { ReasoningEffort = "Off" },
            CreateRequest() with { MaxOutputTokens = 1024 },
            CancellationToken.None));

        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body!);
        var root = body.RootElement;
        Assert.Equal(1024, root.GetProperty("max_tokens").GetInt32());
        Assert.Equal("none", root.GetProperty("reasoning_effort").GetString());
    }

    [Fact]
    public async Task StreamChatAsync_LocalControls_AreOmittedWhenUnconfigured()
    {
        var sse = string.Join(
            "\r\n",
            """data: {"id":"1","choices":[{"delta":{"content":"ok"},"finish_reason":"stop"}]}""",
            string.Empty,
            "data: [DONE]",
            string.Empty);
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(sse, "text/event-stream")));
        var provider = CreateProvider(handler);

        await StreamAssertions.CollectAsync(provider.StreamChatAsync(CompatibleConfiguration, CreateRequest(), CancellationToken.None));

        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body!);
        Assert.False(body.RootElement.TryGetProperty("max_tokens", out _));
        Assert.False(body.RootElement.TryGetProperty("reasoning_effort", out _));
    }

    [Fact]
    public async Task StreamChatAsync_ErrorEventInSseStream_ThrowsProviderException()
    {
        var sse = string.Join(
            "\r\n",
            """data: {"error":{"message":"model not found","type":"invalid_request_error"}}""",
            string.Empty,
            "data: [DONE]",
            string.Empty);
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(sse, "text/event-stream")));
        var provider = CreateProvider(handler);

        var exception = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAssertions.CollectAsync(provider.StreamChatAsync(CompatibleConfiguration, CreateRequest(), CancellationToken.None)));

        Assert.Contains("model not found", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamChatAsync_Unauthorized_ThrowsProviderExceptionWithStatus()
    {
        var handler = new StubHttpMessageHandler(
            (_, _) => Task.FromResult(HttpTestResponses.Json(
                """{"error":{"message":"Incorrect API key provided"}}""",
                HttpStatusCode.Unauthorized)));
        var provider = CreateProvider(handler);

        var exception = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAssertions.CollectAsync(provider.StreamChatAsync(CompatibleConfiguration, CreateRequest(), CancellationToken.None)));

        Assert.Equal(401, exception.StatusCode);
        Assert.Contains("HTTP 401", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Incorrect API key provided", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamChatAsync_LocalEndpoint_RequestsAndParsesPromptProgress()
    {
        var sse = string.Join(
            "\r\n",
            """data: {"id":"1","choices":[{"delta":{"role":"assistant","content":null},"finish_reason":null}],"prompt_progress":{"total":1000,"cache":200,"processed":200,"time_ms":0}}""",
            string.Empty,
            """data: {"id":"1","choices":[{"delta":{"role":"assistant","content":null},"finish_reason":null}],"prompt_progress":{"total":1000,"cache":200,"processed":1000,"time_ms":5000}}""",
            string.Empty,
            """data: {"id":"1","choices":[{"delta":{"content":"Done"},"finish_reason":null}]}""",
            string.Empty,
            """data: {"id":"1","choices":[{"delta":{},"finish_reason":"stop"}]}""",
            string.Empty,
            "data: [DONE]",
            string.Empty);
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(sse, "text/event-stream")));
        var provider = CreateProvider(handler);
        var configuration = CompatibleConfiguration with { BaseUrl = "http://127.0.0.1:8081/v1", ApiKey = "" };

        var events = await StreamAssertions.CollectAsync(provider.StreamChatAsync(configuration, CreateRequest(), CancellationToken.None));

        Assert.Equal(4, events.Count);
        Assert.Equal(ChatStreamEventKind.PromptProgress, events[0].Kind);
        var first = Assert.IsType<PromptProgressInfo>(events[0].PromptProgress);
        Assert.Equal(1000, first.TotalTokens);
        Assert.Equal(200, first.CachedTokens);
        Assert.Equal(200, first.ProcessedTokens);
        Assert.Equal(TimeSpan.Zero, first.Elapsed);
        Assert.False(first.IsEstimated);
        Assert.Equal(ChatStreamEventKind.PromptProgress, events[1].Kind);
        var second = Assert.IsType<PromptProgressInfo>(events[1].PromptProgress);
        Assert.Equal(1000, second.ProcessedTokens);
        Assert.Equal(TimeSpan.FromSeconds(5), second.Elapsed);
        Assert.Equal("Done", events[2].TextDelta);
        Assert.Equal(ChatStreamEventKind.Completed, events[3].Kind);

        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body!);
        Assert.True(body.RootElement.GetProperty("return_progress").GetBoolean());
    }

    [Fact]
    public async Task StreamChatAsync_RemoteEndpoint_DoesNotRequestPromptProgress()
    {
        var sse = string.Join(
            "\r\n",
            """data: {"id":"1","choices":[{"delta":{"content":"ok"},"finish_reason":"stop"}]}""",
            string.Empty,
            "data: [DONE]",
            string.Empty);
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(sse, "text/event-stream")));
        var provider = CreateProvider(handler);

        await StreamAssertions.CollectAsync(provider.StreamChatAsync(CompatibleConfiguration, CreateRequest(), CancellationToken.None));

        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body!);
        Assert.False(body.RootElement.TryGetProperty("return_progress", out _));
    }

    [Fact]
    public async Task StreamChatAsync_LocalServerRejectingReturnProgress_RetriesWithoutIt()
    {
        var calls = 0;
        var sse = string.Join(
            "\r\n",
            """data: {"id":"1","choices":[{"delta":{"content":"ok"},"finish_reason":"stop"}]}""",
            string.Empty,
            "data: [DONE]",
            string.Empty);
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(calls == 1
                ? HttpTestResponses.Json("""{"error":{"message":"unknown field: return_progress"}}""", HttpStatusCode.BadRequest)
                : HttpTestResponses.Text(sse, "text/event-stream"));
        });
        var provider = CreateProvider(handler);
        var configuration = CompatibleConfiguration with { BaseUrl = "http://localhost:8080/v1", ApiKey = "" };

        var events = await StreamAssertions.CollectAsync(provider.StreamChatAsync(configuration, CreateRequest(), CancellationToken.None));

        Assert.Equal("ok", Assert.Single(events, item => item.Kind == ChatStreamEventKind.TextDelta).TextDelta);
        Assert.Equal(2, handler.Requests.Count);
        using var firstBody = JsonDocument.Parse(handler.Requests[0].Body!);
        Assert.True(firstBody.RootElement.TryGetProperty("return_progress", out _));
        using var secondBody = JsonDocument.Parse(handler.Requests[1].Body!);
        Assert.False(secondBody.RootElement.TryGetProperty("return_progress", out _));
        Assert.True(secondBody.RootElement.TryGetProperty("stream_options", out _));
    }

    [Fact]
    public async Task StreamChatAsync_BaseUrlWithQuery_IsRejectedBeforeHttpCall()
    {
        var handler = new StubHttpMessageHandler((_, _) => throw new InvalidOperationException("HTTP must not be called."));
        var provider = CreateProvider(handler);

        var exception = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAssertions.CollectAsync(
                provider.StreamChatAsync(
                    CompatibleConfiguration with { BaseUrl = "https://api.example.test/v1?x=1" },
                    CreateRequest(),
                    CancellationToken.None)));

        Assert.Contains("must not contain a query string", exception.Message, StringComparison.Ordinal);
        Assert.Empty(handler.Requests);
    }

    private static OpenAiCompatibleChatProvider CreateProvider(StubHttpMessageHandler handler) =>
        new(new StubHttpClientFactory(handler), NullLogger<OpenAiCompatibleChatProvider>.Instance);

    private static ChatRequest CreateRequest() => new()
    {
        ModelId = "gpt-4o-mini",
        Messages = [new ChatMessage(ChatRole.User, "Hi")],
    };
}
