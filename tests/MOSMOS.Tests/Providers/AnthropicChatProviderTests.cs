using System.Net;
using System.Text.Json;
using MOSMOS.Core.Exceptions;
using MOSMOS.Infrastructure.Providers;
using MOSMOS.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace MOSMOS.Tests.Providers;

public sealed class AnthropicChatProviderTests
{
    private static readonly ProviderConfiguration AnthropicConfiguration = new()
    {
        Id = "anthropic",
        DisplayName = "Anthropic",
        Kind = ProviderKind.Anthropic,
        BaseUrl = "https://api.anthropic.com",
        ApiKey = "sk-ant-test",
        IsEnabled = true,
        TimeoutSeconds = 30,
    };

    [Fact]
    public async Task GetModelsAsync_PaginatesWithAfterIdAndReadsMetadata()
    {
        const string pageOne = """
            {
              "data": [
                { "id": "claude-sonnet-4-5", "display_name": "Claude Sonnet 4.5", "type": "model" },
                { "id": "claude-2.1", "display_name": "Claude 2.1", "type": "model" }
              ],
              "has_more": true,
              "last_id": "claude-2.1"
            }
            """;
        const string pageTwo = """
            {
              "data": [
                {
                  "id": "claude-haiku-custom",
                  "display_name": "Claude Haiku custom",
                  "type": "model",
                  "context_window": 180000,
                  "supports_tools": false,
                  "supports_vision": true
                },
                { "id": "  " }
              ],
              "has_more": false,
              "last_id": "claude-haiku-custom"
            }
            """;
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            var uri = request.RequestUri?.AbsoluteUri ?? string.Empty;
            return Task.FromResult(uri.Contains("after_id=", StringComparison.Ordinal)
                ? HttpTestResponses.Json(pageTwo)
                : HttpTestResponses.Json(pageOne));
        });
        var provider = CreateProvider(handler);

        var models = await provider.GetModelsAsync(AnthropicConfiguration, CancellationToken.None);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Equal("https://api.anthropic.com/v1/models?limit=100", handler.Requests[0].Uri);
        Assert.Equal("https://api.anthropic.com/v1/models?limit=100&after_id=claude-2.1", handler.Requests[1].Uri);
        Assert.All(handler.Requests, request =>
        {
            Assert.Equal("sk-ant-test", request.Header("x-api-key"));
            Assert.Equal("2023-06-01", request.Header("anthropic-version"));
            Assert.Equal("application/json", request.Accept);
        });

        Assert.Equal(
            new[] { "claude-sonnet-4-5", "claude-2.1", "claude-haiku-custom" },
            models.Select(model => model.ModelId).ToArray());
        Assert.All(models, model =>
        {
            Assert.Equal("anthropic", model.ProviderId);
            Assert.Equal("Anthropic", model.ProviderName);
        });

        var sonnet = models[0];
        Assert.Equal(200_000, sonnet.ContextWindowTokens);
        Assert.True(sonnet.SupportsTools);
        Assert.True(sonnet.SupportsVision);

        var legacy = models[1];
        Assert.Equal(100_000, legacy.ContextWindowTokens);
        Assert.False(legacy.SupportsTools);
        Assert.False(legacy.SupportsVision);

        var custom = models[2];
        Assert.Equal(180_000, custom.ContextWindowTokens);
        Assert.False(custom.SupportsTools);
        Assert.True(custom.SupportsVision);
    }

    [Fact]
    public async Task StreamChatAsync_SendsSystemCachingToolsImagesAndToolHistoryThenParsesSse()
    {
        const string sse = """
            event: message_start
            data: {"type":"message_start","message":{"id":"msg_1","usage":{"input_tokens":100,"cache_creation_input_tokens":20,"cache_read_input_tokens":5,"output_tokens":1}}}

            event: content_block_start
            data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Hello "}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"world"}}

            event: content_block_stop
            data: {"type":"content_block_stop","index":0}

            event: content_block_start
            data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"toolu_abc","name":"read_file","input":{}}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"path\":"}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"\"README.md\"}"}}

            event: content_block_stop
            data: {"type":"content_block_stop","index":1}

            event: message_delta
            data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":42}}

            event: message_stop
            data: {"type":"message_stop"}

            """;
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(sse, "text/event-stream")));
        var provider = CreateProvider(handler);
        var request = new ChatRequest
        {
            ModelId = "claude-sonnet-4-5",
            MaxOutputTokens = 1024,
            Temperature = 0.4,
            Messages =
            [
                new ChatMessage(ChatRole.System, "You are terse."),
                new ChatMessage(ChatRole.User, "Look at this")
                {
                    Images = [new ImageAttachment("image/png", "iVBORw0KGgo=", "shot.png")],
                },
                new ChatMessage(ChatRole.Assistant, "I will read the file.")
                {
                    ToolCalls = [new ToolCall("toolu_1", "read_file", """{"path":"README.md"}""")],
                },
                new ChatMessage(ChatRole.Tool, "file body")
                {
                    ToolCallId = "toolu_1",
                    ToolName = "read_file",
                },
                new ChatMessage(ChatRole.User, "Summarize it."),
            ],
            Tools =
            [
                new ToolDefinition
                {
                    Name = "read_file",
                    Description = "Read file.",
                    ParametersSchemaJson = """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"],"additionalProperties":false}""",
                },
            ],
        };

        var events = await StreamAssertions.CollectAsync(provider.StreamChatAsync(AnthropicConfiguration, request, CancellationToken.None));

        Assert.Equal(7, events.Count);
        Assert.Equal(ChatStreamEventKind.TextDelta, events[0].Kind);
        Assert.Equal("Hello ", events[0].TextDelta);
        Assert.Equal(ChatStreamEventKind.TextDelta, events[1].Kind);
        Assert.Equal("world", events[1].TextDelta);

        var deltas = events.Where(item => item.Kind == ChatStreamEventKind.ToolCallDelta).ToArray();
        Assert.Equal(3, deltas.Length);
        Assert.All(deltas, item => Assert.Equal("toolu_abc", item.ToolCallId));
        Assert.All(deltas, item => Assert.Equal("read_file", item.ToolName));
        Assert.Equal([string.Empty, "{\"path\":", "\"README.md\"}"],
            deltas.Select(item => item.ToolArgumentsDelta ?? string.Empty).ToArray());

        var toolCallEvent = Assert.Single(events, item => item.Kind == ChatStreamEventKind.ToolCall);
        Assert.Equal("toolu_abc", toolCallEvent.ToolCall!.Id);
        Assert.Equal("read_file", toolCallEvent.ToolCall!.Name);
        using (var arguments = JsonDocument.Parse(toolCallEvent.ToolCall!.ArgumentsJson))
        {
            Assert.Equal("README.md", arguments.RootElement.GetProperty("path").GetString());
        }

        var completedEvent = events[^1];
        Assert.Equal(ChatStreamEventKind.Completed, completedEvent.Kind);
        Assert.Equal("tool_use", completedEvent.FinishReason);
        Assert.Equal(125, completedEvent.PromptTokens);
        Assert.Equal(42, completedEvent.CompletionTokens);

        var captured = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, captured.Method);
        Assert.Equal("https://api.anthropic.com/v1/messages", captured.Uri);
        Assert.Equal("sk-ant-test", captured.Header("x-api-key"));
        Assert.Equal("2023-06-01", captured.Header("anthropic-version"));
        Assert.Equal("text/event-stream", captured.Accept);
        Assert.Contains("application/json", captured.Header("Content-Type"), StringComparison.OrdinalIgnoreCase);

        using var body = JsonDocument.Parse(captured.Body!);
        var root = body.RootElement;
        Assert.Equal("claude-sonnet-4-5", root.GetProperty("model").GetString());
        Assert.Equal(1024, root.GetProperty("max_tokens").GetInt32());
        Assert.True(root.GetProperty("stream").GetBoolean());
        Assert.Equal(0.4, root.GetProperty("temperature").GetDouble(), 3);

        var system = root.GetProperty("system");
        Assert.Equal(1, system.GetArrayLength());
        Assert.Equal("You are terse.", system[0].GetProperty("text").GetString());
        Assert.Equal("ephemeral", system[0].GetProperty("cache_control").GetProperty("type").GetString());

        var tools = root.GetProperty("tools");
        Assert.Equal(1, tools.GetArrayLength());
        Assert.Equal("read_file", tools[0].GetProperty("name").GetString());
        Assert.Equal("Read file.", tools[0].GetProperty("description").GetString());
        var schema = tools[0].GetProperty("input_schema");
        Assert.Equal("object", schema.GetProperty("type").GetString());
        Assert.Equal("path", schema.GetProperty("required")[0].GetString());
        Assert.False(tools[0].TryGetProperty("cache_control", out _));

        var messages = root.GetProperty("messages");
        Assert.Equal(3, messages.GetArrayLength());

        Assert.Equal("user", messages[0].GetProperty("role").GetString());
        var userBlocks = messages[0].GetProperty("content");
        Assert.Equal(2, userBlocks.GetArrayLength());
        Assert.Equal("image", userBlocks[0].GetProperty("type").GetString());
        var source = userBlocks[0].GetProperty("source");
        Assert.Equal("base64", source.GetProperty("type").GetString());
        Assert.Equal("image/png", source.GetProperty("media_type").GetString());
        Assert.Equal("iVBORw0KGgo=", source.GetProperty("data").GetString());
        Assert.Equal("text", userBlocks[1].GetProperty("type").GetString());
        Assert.Equal("Look at this", userBlocks[1].GetProperty("text").GetString());

        Assert.Equal("assistant", messages[1].GetProperty("role").GetString());
        var assistantBlocks = messages[1].GetProperty("content");
        Assert.Equal(2, assistantBlocks.GetArrayLength());
        Assert.Equal("I will read the file.", assistantBlocks[0].GetProperty("text").GetString());
        Assert.Equal("tool_use", assistantBlocks[1].GetProperty("type").GetString());
        Assert.Equal("toolu_1", assistantBlocks[1].GetProperty("id").GetString());
        Assert.Equal("read_file", assistantBlocks[1].GetProperty("name").GetString());
        Assert.Equal("README.md", assistantBlocks[1].GetProperty("input").GetProperty("path").GetString());

        Assert.Equal("user", messages[2].GetProperty("role").GetString());
        var mergedBlocks = messages[2].GetProperty("content");
        Assert.Equal(2, mergedBlocks.GetArrayLength());
        Assert.Equal("tool_result", mergedBlocks[0].GetProperty("type").GetString());
        Assert.Equal("toolu_1", mergedBlocks[0].GetProperty("tool_use_id").GetString());
        Assert.Equal("file body", mergedBlocks[0].GetProperty("content").GetString());
        Assert.Equal("text", mergedBlocks[1].GetProperty("type").GetString());
        Assert.Equal("Summarize it.", mergedBlocks[1].GetProperty("text").GetString());
    }

    [Fact]
    public async Task StreamChatAsync_WithoutSystemPrompt_CachesLastToolDefinition()
    {
        const string sse = """
            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"ok"}}
            data: {"type":"message_delta","delta":{"stop_reason":"end_turn"}}
            data: {"type":"message_stop"}
            """;
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(sse, "text/event-stream")));
        var provider = CreateProvider(handler);
        var request = new ChatRequest
        {
            ModelId = "claude-sonnet-4-5",
            Messages = [new ChatMessage(ChatRole.User, "Hi")],
            Tools =
            [
                new ToolDefinition { Name = "list_files", Description = "List files.", ParametersSchemaJson = """{"type":"object"}""" },
                new ToolDefinition { Name = "get_file_info", Description = "Inspect a file.", ParametersSchemaJson = """{"type":"object"}""" },
            ],
        };

        var events = await StreamAssertions.CollectAsync(provider.StreamChatAsync(AnthropicConfiguration, request, CancellationToken.None));

        Assert.Equal(ChatStreamEventKind.Completed, events[^1].Kind);
        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body!);
        var root = body.RootElement;
        Assert.False(root.TryGetProperty("system", out _));
        var tools = root.GetProperty("tools");
        Assert.Equal(2, tools.GetArrayLength());
        Assert.False(tools[0].TryGetProperty("cache_control", out _));
        Assert.Equal("ephemeral", tools[1].GetProperty("cache_control").GetProperty("type").GetString());
        Assert.Equal(4096, root.GetProperty("max_tokens").GetInt32());
    }

    [Fact]
    public async Task StreamChatAsync_ThinkingDeltas_AreEmittedAsReasoning()
    {
        const string sse = """
            data: {"type":"message_start","message":{"usage":{"input_tokens":7,"output_tokens":0}}}
            data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}
            data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"step one"}}
            data: {"type":"content_block_stop","index":0}
            data: {"type":"content_block_start","index":1,"content_block":{"type":"text","text":""}}
            data: {"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"Answer"}}
            data: {"type":"content_block_stop","index":1}
            data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":3}}
            data: {"type":"message_stop"}
            """;
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(sse, "text/event-stream")));
        var provider = CreateProvider(handler);

        var events = await StreamAssertions.CollectAsync(
            provider.StreamChatAsync(AnthropicConfiguration, CreateRequest(), CancellationToken.None));

        Assert.Equal(3, events.Count);
        Assert.Equal(ChatStreamEventKind.ReasoningDelta, events[0].Kind);
        Assert.Equal("step one", events[0].ReasoningDelta);
        Assert.Equal(ChatStreamEventKind.TextDelta, events[1].Kind);
        Assert.Equal("Answer", events[1].TextDelta);
        Assert.Equal(ChatStreamEventKind.Completed, events[2].Kind);
        Assert.Equal("end_turn", events[2].FinishReason);
        Assert.Equal(7, events[2].PromptTokens);
        Assert.Equal(3, events[2].CompletionTokens);
    }

    [Fact]
    public async Task StreamChatAsync_StreamErrorEvent_IsMappedToTransientProviderException()
    {
        const string sse = """
            data: {"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}
            """;
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(sse, "text/event-stream")));
        var provider = CreateProvider(handler);

        var exception = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAssertions.CollectAsync(provider.StreamChatAsync(AnthropicConfiguration, CreateRequest(), CancellationToken.None)));

        Assert.Contains("Anthropic error: Overloaded", exception.Message, StringComparison.Ordinal);
        Assert.True(exception.IsTransient);
        Assert.Null(exception.StatusCode);
    }

    [Fact]
    public async Task StreamChatAsync_HttpFailure_IsMarkedTransientForRetryableStatus()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(
            """{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}""",
            "application/json",
            (HttpStatusCode)529)));
        var provider = CreateProvider(handler);

        var exception = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAssertions.CollectAsync(provider.StreamChatAsync(AnthropicConfiguration, CreateRequest(), CancellationToken.None)));

        Assert.Equal(529, exception.StatusCode);
        Assert.True(exception.IsTransient);
        Assert.Contains("HTTP 529", exception.Message, StringComparison.Ordinal);
        Assert.Contains("overloaded_error", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamChatAsync_HttpBadRequest_IsNotTransient()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(
            """{"type":"error","error":{"type":"invalid_request_error","message":"max_tokens is too large"}}""",
            "application/json",
            HttpStatusCode.BadRequest)));
        var provider = CreateProvider(handler);

        var exception = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAssertions.CollectAsync(provider.StreamChatAsync(AnthropicConfiguration, CreateRequest(), CancellationToken.None)));

        Assert.Equal(400, exception.StatusCode);
        Assert.False(exception.IsTransient);
        Assert.Contains("max_tokens is too large", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamChatAsync_ImagesOnLegacyClaude2Model_AreRejectedBeforeHttp()
    {
        var handler = new StubHttpMessageHandler((_, _) => throw new InvalidOperationException("HTTP must not be called."));
        var provider = CreateProvider(handler);
        var request = new ChatRequest
        {
            ModelId = "claude-2.1",
            Messages =
            [
                new ChatMessage(ChatRole.User, "Describe")
                {
                    Images = [new ImageAttachment("image/png", "iVBORw0KGgo=")],
                },
            ],
        };

        var exception = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAssertions.CollectAsync(provider.StreamChatAsync(AnthropicConfiguration, request, CancellationToken.None)));

        Assert.Contains("does not support image input", exception.Message, StringComparison.Ordinal);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void SupportsImages_UsesMetadataOverrideThenModelNameHeuristics()
    {
        var provider = CreateProvider(new StubHttpMessageHandler((_, _) => throw new InvalidOperationException("No HTTP expected.")));

        Assert.True(provider.SupportsImages("claude-sonnet-4-5", null));
        Assert.False(provider.SupportsImages("claude-2.1", null));
        Assert.False(provider.SupportsImages("claude-instant-1.2", null));
        Assert.False(provider.SupportsImages("plain-model", null));

        var vision = new ModelDescriptor("anthropic", "Anthropic", "plain-model", "plain-model") { SupportsVision = true };
        Assert.True(provider.SupportsImages("plain-model", vision));
        var noVision = new ModelDescriptor("anthropic", "Anthropic", "claude-sonnet-4-5", "claude-sonnet-4-5") { SupportsVision = false };
        Assert.False(provider.SupportsImages("claude-sonnet-4-5", noVision));
    }

    private static AnthropicChatProvider CreateProvider(StubHttpMessageHandler handler) =>
        new(new StubHttpClientFactory(handler), NullLogger<AnthropicChatProvider>.Instance);

    private static ChatRequest CreateRequest() => new()
    {
        ModelId = "claude-sonnet-4-5",
        Messages = [new ChatMessage(ChatRole.User, "Hi")],
    };
}
