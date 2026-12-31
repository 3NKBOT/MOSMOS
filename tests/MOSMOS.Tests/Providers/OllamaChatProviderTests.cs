using System.Net;
using System.Text.Json;
using MOSMOS.Core.Exceptions;
using MOSMOS.Infrastructure.Providers;
using MOSMOS.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace MOSMOS.Tests.Providers;

public sealed class OllamaChatProviderTests
{
    private static readonly ProviderConfiguration OllamaConfiguration = new()
    {
        Id = "ollama-local",
        DisplayName = "Ollama (local)",
        Kind = ProviderKind.Ollama,
        BaseUrl = "http://localhost:11434",
        IsEnabled = true,
        TimeoutSeconds = 30,
    };

    [Fact]
    public async Task GetModelsAsync_ParsesApiTagsAndNormalizesTrailingSlash()
    {
        const string json = """
            {
              "models": [
                { "name": "llama3.2:latest", "model": "llama3.2:latest" },
                { "name": "qwen2.5-coder:7b", "model": "qwen2.5-coder:7b" },
                { "name": "  " }
              ]
            }
            """;
        const string showJson = """
            {
              "model_info": { "llama.context_length": 131072 },
              "capabilities": ["completion", "tools", "vision"]
            }
            """;
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            var uri = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (uri.EndsWith("/api/tags", StringComparison.Ordinal))
            {
                return Task.FromResult(HttpTestResponses.Json(json));
            }

            if (uri.EndsWith("/api/show", StringComparison.Ordinal))
            {
                return Task.FromResult(HttpTestResponses.Json(showJson));
            }

            return Task.FromResult(HttpTestResponses.Text("not found", "text/plain", HttpStatusCode.NotFound));
        });
        var provider = CreateProvider(handler);

        var models = await provider.GetModelsAsync(
            OllamaConfiguration with { BaseUrl = "http://localhost:11434/" },
            CancellationToken.None);

        Assert.Equal(3, handler.Requests.Count);
        var tagsRequest = handler.Requests[0];
        Assert.Equal(HttpMethod.Get, tagsRequest.Method);
        Assert.Equal("http://localhost:11434/api/tags", tagsRequest.Uri);

        var showRequests = handler.Requests.Skip(1).ToArray();
        Assert.All(showRequests, request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("http://localhost:11434/api/show", request.Uri);
        });
        var shownModels = showRequests
            .Select(request => JsonDocument.Parse(request.Body!).RootElement.GetProperty("model").GetString())
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(new[] { "llama3.2:latest", "qwen2.5-coder:7b" }, shownModels);

        Assert.Equal(new[] { "llama3.2:latest", "qwen2.5-coder:7b" }, models.Select(model => model.ModelId).ToArray());
        Assert.All(models, model => Assert.Equal("ollama-local", model.ProviderId));
        Assert.All(models, model =>
        {
            Assert.Equal(131072, model.ContextWindowTokens);
            Assert.True(model.SupportsTools);
            Assert.True(model.SupportsVision);
        });
    }

    [Fact]
    public async Task GetModelsAsync_ToleratesShowEndpointFailure()
    {
        const string json = """{ "models": [ { "name": "llama3.2:latest", "model": "llama3.2:latest" } ] }""";
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            var uri = request.RequestUri?.AbsoluteUri ?? string.Empty;
            return Task.FromResult(uri.EndsWith("/api/tags", StringComparison.Ordinal)
                ? HttpTestResponses.Json(json)
                : HttpTestResponses.Text("show unavailable", "text/plain", HttpStatusCode.InternalServerError));
        });
        var provider = CreateProvider(handler);

        var model = Assert.Single(await provider.GetModelsAsync(OllamaConfiguration, CancellationToken.None));

        Assert.Equal("llama3.2:latest", model.ModelId);
        Assert.Null(model.ContextWindowTokens);
        Assert.Null(model.SupportsTools);
        Assert.Null(model.SupportsVision);
    }

    [Fact]
    public async Task StreamChatAsync_UserImages_AreSentAsBase64Array()
    {
        var ndjson = """{"message":{"role":"assistant","content":"ok"},"done":true,"done_reason":"stop"}""" + "\n";
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(ndjson, "application/x-ndjson")));
        var provider = CreateProvider(handler);
        var request = new ChatRequest
        {
            ModelId = "llava",
            Messages =
            [
                new ChatMessage(ChatRole.User, "What is this?")
                {
                    Images = [new ImageAttachment("image/png", "iVBORw0KGgo=", "shot.png")],
                },
            ],
        };

        await StreamAssertions.CollectAsync(provider.StreamChatAsync(OllamaConfiguration, request, CancellationToken.None));

        var captured = Assert.Single(handler.Requests);
        using var body = JsonDocument.Parse(captured.Body!);
        var message = body.RootElement.GetProperty("messages")[0];
        Assert.Equal("user", message.GetProperty("role").GetString());
        Assert.Equal("What is this?", message.GetProperty("content").GetString());
        Assert.Equal("iVBORw0KGgo=", message.GetProperty("images")[0].GetString());
    }

    [Fact]
    public async Task StreamChatAsync_ImagesOnMetadataVisionModel_AreSentEvenWhenNameLacksHeuristic()
    {
        var ndjson = """{"message":{"role":"assistant","content":"ok"},"done":true,"done_reason":"stop"}""" + "\n";
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(ndjson, "application/x-ndjson")));
        var provider = CreateProvider(handler);
        var request = new ChatRequest
        {
            ModelId = "qwen3.5:4b",
            SupportsVision = true,
            Messages =
            [
                new ChatMessage(ChatRole.User, "What is this?")
                {
                    Images = [new ImageAttachment("image/png", "iVBORw0KGgo=", "shot.png")],
                },
            ],
        };

        await StreamAssertions.CollectAsync(provider.StreamChatAsync(OllamaConfiguration, request, CancellationToken.None));

        var captured = Assert.Single(handler.Requests);
        using var body = JsonDocument.Parse(captured.Body!);
        Assert.Equal("iVBORw0KGgo=", body.RootElement.GetProperty("messages")[0].GetProperty("images")[0].GetString());
    }

    [Fact]
    public async Task StreamChatAsync_ImagesOnUnknownNonVisionModel_AreRejectedBeforeHttp()
    {
        var handler = new StubHttpMessageHandler((_, _) => throw new InvalidOperationException("HTTP must not be called."));
        var provider = CreateProvider(handler);
        var request = new ChatRequest
        {
            ModelId = "llama3.2:3b",
            Messages =
            [
                new ChatMessage(ChatRole.User, "What is this?")
                {
                    Images = [new ImageAttachment("image/png", "iVBORw0KGgo=", "shot.png")],
                },
            ],
        };

        var exception = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAssertions.CollectAsync(provider.StreamChatAsync(OllamaConfiguration, request, CancellationToken.None)));

        Assert.Contains("does not support image input", exception.Message, StringComparison.Ordinal);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void SupportsImages_UsesCatalogMetadataThenModelNameHeuristics()
    {
        var provider = CreateProvider(new StubHttpMessageHandler((_, _) => throw new InvalidOperationException("No HTTP expected.")));

        Assert.True(provider.SupportsImages("llava:13b", null));
        Assert.False(provider.SupportsImages("llama3.2:3b", null));
        var descriptor = new ModelDescriptor("ollama-local", "Ollama", "custom-model", "custom-model") { SupportsVision = true };
        Assert.True(provider.SupportsImages("custom-model", descriptor));
        var disabled = new ModelDescriptor("ollama-local", "Ollama", "llava:13b", "llava:13b") { SupportsVision = false };
        Assert.False(provider.SupportsImages("llava:13b", disabled));
    }

    [Fact]
    public async Task StreamChatAsync_SendsChatRequestAndParsesNdjson()
    {
        var ndjson = string.Join(
            '\n',
            """{"message":{"role":"assistant","content":"Hel"},"done":false}""",
            """{"message":{"role":"assistant","content":"lo"},"done":false}""",
            """{"message":{"role":"assistant","content":""},"done":false}""",
            """{"model":"llama3.2","message":{"role":"assistant","content":""},"done":true,"done_reason":"stop","prompt_eval_count":14,"eval_count":5,"prompt_eval_duration":2000000000}""") + "\n";

        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(ndjson, "application/x-ndjson")));
        var provider = CreateProvider(handler);
        var request = new ChatRequest
        {
            ModelId = "llama3.2",
            Messages =
            [
                new ChatMessage(ChatRole.System, "Be brief."),
                new ChatMessage(ChatRole.User, "Hi"),
            ],
            Temperature = 0.3,
        };

        var events = await StreamAssertions.CollectAsync(provider.StreamChatAsync(OllamaConfiguration, request, CancellationToken.None));

        Assert.Equal(3, events.Count);
        Assert.Equal("Hel", events[0].TextDelta);
        Assert.Equal("lo", events[1].TextDelta);
        Assert.Equal(ChatStreamEventKind.Completed, events[2].Kind);
        Assert.Equal("stop", events[2].FinishReason);
        Assert.Equal(14, events[2].PromptTokens);
        Assert.Equal(5, events[2].CompletionTokens);
        Assert.Equal(TimeSpan.FromSeconds(2), events[2].PromptDuration);

        var captured = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, captured.Method);
        Assert.Equal("http://localhost:11434/api/chat", captured.Uri);

        using var body = JsonDocument.Parse(captured.Body!);
        var root = body.RootElement;
        Assert.Equal("llama3.2", root.GetProperty("model").GetString());
        Assert.True(root.GetProperty("stream").GetBoolean());
        Assert.Equal(0.3, root.GetProperty("options").GetProperty("temperature").GetDouble(), 3);

        var messages = root.GetProperty("messages");
        Assert.Equal(2, messages.GetArrayLength());
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("Be brief.", messages[0].GetProperty("content").GetString());
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        Assert.Equal("Hi", messages[1].GetProperty("content").GetString());
    }

    [Fact]
    public async Task StreamChatAsync_LocalControls_AreSentWhenConfigured()
    {
        var ndjson = """{"message":{"role":"assistant","content":"ok"},"done":true,"done_reason":"stop"}""" + "\n";
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(ndjson, "application/x-ndjson")));
        var provider = CreateProvider(handler);
        var configuration = OllamaConfiguration with
        {
            ContextWindowTokens = 24576,
            ReasoningEffort = "Off",
            KeepAlive = " 30m ",
        };
        var request = CreateRequest() with { MaxOutputTokens = 2048 };

        await StreamAssertions.CollectAsync(provider.StreamChatAsync(configuration, request, CancellationToken.None));

        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body!);
        var root = body.RootElement;
        var options = root.GetProperty("options");
        Assert.Equal(24576, options.GetProperty("num_ctx").GetInt32());
        Assert.Equal(2048, options.GetProperty("num_predict").GetInt32());
        Assert.False(root.GetProperty("think").GetBoolean());
        Assert.Equal("30m", root.GetProperty("keep_alive").GetString());
    }

    [Fact]
    public async Task StreamChatAsync_LocalControls_UseDefaultsWhenUnconfigured()
    {
        var ndjson = """{"message":{"role":"assistant","content":"ok"},"done":true,"done_reason":"stop"}""" + "\n";
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(ndjson, "application/x-ndjson")));
        var provider = CreateProvider(handler);

        await StreamAssertions.CollectAsync(provider.StreamChatAsync(OllamaConfiguration, CreateRequest(), CancellationToken.None));

        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body!);
        var root = body.RootElement;
        var options = root.GetProperty("options");
        Assert.Equal(AppSettingsDefaults.DefaultContextWindowTokens, options.GetProperty("num_ctx").GetInt32());
        Assert.False(options.TryGetProperty("num_predict", out _));
        Assert.False(root.TryGetProperty("think", out _));
        Assert.False(root.TryGetProperty("keep_alive", out _));
    }

    [Theory]
    [InlineData("low", "low")]
    [InlineData("medium", "medium")]
    [InlineData("high", "high")]
    public async Task StreamChatAsync_ReasoningEffortLevel_IsForwardedAsThink(string effort, string expected)
    {
        var ndjson = """{"message":{"role":"assistant","content":"ok"},"done":true,"done_reason":"stop"}""" + "\n";
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(ndjson, "application/x-ndjson")));
        var provider = CreateProvider(handler);

        await StreamAssertions.CollectAsync(provider.StreamChatAsync(
            OllamaConfiguration with { ReasoningEffort = effort },
            CreateRequest(),
            CancellationToken.None));

        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body!);
        Assert.Equal(expected, body.RootElement.GetProperty("think").GetString());
    }

    [Fact]
    public async Task StreamChatAsync_HttpFailure_ThrowsProviderExceptionWithStatusAndBody()
    {
        var handler = new StubHttpMessageHandler(
            (_, _) => Task.FromResult(HttpTestResponses.Text("model 'missing' not found", "text/plain", HttpStatusCode.NotFound)));
        var provider = CreateProvider(handler);

        var exception = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAssertions.CollectAsync(provider.StreamChatAsync(OllamaConfiguration, CreateRequest(), CancellationToken.None)));

        Assert.Equal(404, exception.StatusCode);
        Assert.Contains("HTTP 404", exception.Message, StringComparison.Ordinal);
        Assert.Contains("model 'missing' not found", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamChatAsync_ErrorRecordInsideStream_ThrowsProviderException()
    {
        var handler = new StubHttpMessageHandler(
            (_, _) => Task.FromResult(HttpTestResponses.Text("""{"error":"model not loaded"}""" + "\n", "application/x-ndjson")));
        var provider = CreateProvider(handler);

        var exception = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAssertions.CollectAsync(provider.StreamChatAsync(OllamaConfiguration, CreateRequest(), CancellationToken.None)));

        Assert.Contains("model not loaded", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetModelsAsync_InvalidBaseUrl_ThrowsProviderException()
    {
        var handler = new StubHttpMessageHandler((_, _) => throw new InvalidOperationException("HTTP must not be called."));
        var provider = CreateProvider(handler);

        var exception = await Assert.ThrowsAsync<ProviderException>(
            () => provider.GetModelsAsync(OllamaConfiguration with { BaseUrl = "localhost:11434" }, CancellationToken.None));

        Assert.Contains("not a valid absolute http", exception.Message, StringComparison.Ordinal);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task StreamChatAsync_RecoversXmlToolCallsFromContent_WhenNoStructuredToolCalls()
    {
        var ndjson = string.Join(
            '\n',
            """{"message":{"role":"assistant","content":"Let me check.\n<tool_"},"done":false}""",
            """{"message":{"role":"assistant","content":"call>\n<function=bash>\n<parameter=command>\nls -R\n</parameter>\n</function>\n</tool_call>"},"done":false}""",
            """{"message":{"role":"assistant","content":""},"done":true,"done_reason":"stop"}""") + "\n";

        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(ndjson, "application/x-ndjson")));
        var provider = CreateProvider(handler);
        var request = CreateRequest() with
        {
            Tools =
            [
                new ToolDefinition
                {
                    Name = "run_command",
                    Description = "Run a command.",
                    ParametersSchemaJson = """{"type":"object","properties":{"command":{"type":"string"}}}""",
                },
            ],
        };

        var events = await StreamAssertions.CollectAsync(provider.StreamChatAsync(OllamaConfiguration, request, CancellationToken.None));

        Assert.Equal(3, events.Count);
        Assert.Equal(ChatStreamEventKind.TextDelta, events[0].Kind);
        Assert.Equal("Let me check.", events[0].TextDelta);
        Assert.Equal(ChatStreamEventKind.ToolCall, events[1].Kind);
        Assert.Equal("bash", events[1].ToolCall!.Name);
        using (var arguments = JsonDocument.Parse(events[1].ToolCall!.ArgumentsJson))
        {
            Assert.Equal("ls -R", arguments.RootElement.GetProperty("command").GetString());
        }

        Assert.Equal(ChatStreamEventKind.Completed, events[2].Kind);
    }

    [Fact]
    public async Task StreamChatAsync_StructuredToolCallsTakePriorityOverInlineMarkup()
    {
        var ndjson = string.Join(
            '\n',
            """{"message":{"role":"assistant","content":"<tool_call><function=bash><parameter=command>ls</parameter></function></tool_call>"},"done":false}""",
            """{"message":{"role":"assistant","content":"","tool_calls":[{"function":{"name":"run_command","arguments":{"command":"pwd"}}}]},"done":true,"done_reason":"stop"}""") + "\n";

        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(ndjson, "application/x-ndjson")));
        var provider = CreateProvider(handler);
        var request = CreateRequest() with
        {
            Tools =
            [
                new ToolDefinition
                {
                    Name = "run_command",
                    Description = "Run a command.",
                    ParametersSchemaJson = """{"type":"object","properties":{"command":{"type":"string"}}}""",
                },
            ],
        };

        var events = await StreamAssertions.CollectAsync(provider.StreamChatAsync(OllamaConfiguration, request, CancellationToken.None));

        var call = Assert.Single(events, e => e.Kind == ChatStreamEventKind.ToolCall);
        Assert.Equal("run_command", call.ToolCall!.Name);
        Assert.DoesNotContain(events, e => e.Kind == ChatStreamEventKind.TextDelta);
        Assert.Equal(ChatStreamEventKind.Completed, events[^1].Kind);
    }

    private static OllamaChatProvider CreateProvider(StubHttpMessageHandler handler) =>
        new(new StubHttpClientFactory(handler), NullLogger<OllamaChatProvider>.Instance);

    private static ChatRequest CreateRequest() => new()
    {
        ModelId = "llama3.2",
        Messages = [new ChatMessage(ChatRole.User, "Hi")],
    };
}
