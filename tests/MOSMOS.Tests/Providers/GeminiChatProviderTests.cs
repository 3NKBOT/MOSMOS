using System.Net;
using System.Text.Json;
using MOSMOS.Core.Exceptions;
using MOSMOS.Infrastructure.Providers;
using MOSMOS.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace MOSMOS.Tests.Providers;

public sealed class GeminiChatProviderTests
{
    private static readonly ProviderConfiguration GeminiConfiguration = new()
    {
        Id = "google-gemini",
        DisplayName = "Google Gemini",
        Kind = ProviderKind.Gemini,
        BaseUrl = "https://generativelanguage.googleapis.com/v1beta",
        ApiKey = "gm-test-key",
        IsEnabled = true,
        TimeoutSeconds = 30,
    };

    [Fact]
    public async Task GetModelsAsync_PaginatesFiltersEmbeddingModelsAndReadsMetadata()
    {
        const string pageOne = """
            {
              "models": [
                {
                  "name": "models/gemini-2.0-flash",
                  "supportedGenerationMethods": ["generateContent", "countTokens"],
                  "inputTokenLimit": 1048576
                },
                {
                  "name": "models/text-embedding-004",
                  "supportedGenerationMethods": ["embedContent", "countTokens"]
                },
                {
                  "name": "models/gemini-1.0-pro",
                  "supportedGenerationMethods": ["generateContent"]
                }
              ],
              "nextPageToken": "page-2"
            }
            """;
        const string pageTwo = """
            {
              "models": [
                {
                  "name": "models/gemma-3-27b-it",
                  "supportedGenerationMethods": ["generateContent"],
                  "inputTokenLimit": 131072,
                  "supportsTools": false,
                  "supportsVision": true
                },
                {
                  "name": "models/gemini-pro",
                  "supportedGenerationMethods": ["generateContent"],
                  "supportsVision": false
                },
                {
                  "name": "models/",
                  "supportedGenerationMethods": ["generateContent"]
                }
              ]
            }
            """;
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            var uri = request.RequestUri?.AbsoluteUri ?? string.Empty;
            return Task.FromResult(uri.Contains("pageToken=", StringComparison.Ordinal)
                ? HttpTestResponses.Json(pageTwo)
                : HttpTestResponses.Json(pageOne));
        });
        var provider = CreateProvider(handler);

        var models = await provider.GetModelsAsync(GeminiConfiguration, CancellationToken.None);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models?pageSize=1000", handler.Requests[0].Uri);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models?pageSize=1000&pageToken=page-2", handler.Requests[1].Uri);
        Assert.All(handler.Requests, request =>
        {
            Assert.Equal("gm-test-key", request.Header("x-goog-api-key"));
            Assert.Equal("application/json", request.Accept);
        });

        Assert.Equal(
            new[] { "gemini-2.0-flash", "gemini-1.0-pro", "gemma-3-27b-it", "gemini-pro" },
            models.Select(model => model.ModelId).ToArray());
        Assert.All(models, model =>
        {
            Assert.Equal("google-gemini", model.ProviderId);
            Assert.Equal("Google Gemini", model.ProviderName);
        });

        var flash = models[0];
        Assert.Equal(1_048_576, flash.ContextWindowTokens);
        Assert.True(flash.SupportsTools);
        Assert.True(flash.SupportsVision);

        var legacy = models[1];
        Assert.Equal(32_768, legacy.ContextWindowTokens);
        Assert.True(legacy.SupportsTools);
        Assert.True(legacy.SupportsVision);

        var gemma = models[2];
        Assert.Equal(131_072, gemma.ContextWindowTokens);
        Assert.False(gemma.SupportsTools);
        Assert.True(gemma.SupportsVision);

        var pro = models[3];
        Assert.Equal(32_768, pro.ContextWindowTokens);
        Assert.True(pro.SupportsTools);
        Assert.False(pro.SupportsVision);
    }

    [Fact]
    public async Task StreamChatAsync_SendsSystemInstructionContentsImagesToolsAndGenerationConfigThenParsesSse()
    {
        const string sse = """
            data: {"candidates":[{"content":{"role":"model","parts":[{"text":"thinking...","thought":true}]}}]}

            data: {"candidates":[{"content":{"role":"model","parts":[{"text":"Hello "}]}}],"usageMetadata":{"promptTokenCount":12,"candidatesTokenCount":3,"thoughtsTokenCount":2}}

            data: {"candidates":[{"content":{"role":"model","parts":[{"text":"world"}]}}]}

            data: {"candidates":[{"content":{"role":"model","parts":[{"functionCall":{"name":"read_file","args":{"path":"README.md"}}}]},"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":12,"candidatesTokenCount":7,"thoughtsTokenCount":2}}

            """;
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(sse, "text/event-stream")));
        var provider = CreateProvider(handler);
        var request = new ChatRequest
        {
            ModelId = "models/gemini-2.0-flash",
            Temperature = 0.5,
            MaxOutputTokens = 512,
            Messages =
            [
                new ChatMessage(ChatRole.System, "Be terse."),
                new ChatMessage(ChatRole.User, "Describe this")
                {
                    Images = [new ImageAttachment("image/png", "iVBORw0KGgo=", "shot.png")],
                },
                new ChatMessage(ChatRole.Assistant, "Reading.")
                {
                    ToolCalls = [new ToolCall("gemini_call_0", "read_file", """{"path":"README.md"}""")],
                },
                new ChatMessage(ChatRole.Tool, """{"content":"file body"}""")
                {
                    ToolCallId = "gemini_call_0",
                    ToolName = "read_file",
                },
                new ChatMessage(ChatRole.User, "Now summarize."),
            ],
            Tools =
            [
                new ToolDefinition
                {
                    Name = "read_file",
                    Description = "Read file.",
                    ParametersSchemaJson = """{"type":"object","properties":{"path":{"type":"string","description":"Path"},"limit":{"type":"integer","unsupportedKeyword":"drop"}},"required":["path"],"additionalProperties":false}""",
                },
            ],
        };

        var events = await StreamAssertions.CollectAsync(provider.StreamChatAsync(GeminiConfiguration, request, CancellationToken.None));

        Assert.Equal(5, events.Count);
        Assert.Equal(ChatStreamEventKind.ReasoningDelta, events[0].Kind);
        Assert.Equal("thinking...", events[0].ReasoningDelta);
        Assert.Equal(ChatStreamEventKind.TextDelta, events[1].Kind);
        Assert.Equal("Hello ", events[1].TextDelta);
        Assert.Equal(ChatStreamEventKind.TextDelta, events[2].Kind);
        Assert.Equal("world", events[2].TextDelta);
        Assert.Equal(ChatStreamEventKind.ToolCall, events[3].Kind);
        Assert.StartsWith("gemini_call_", events[3].ToolCall!.Id);
        Assert.Equal("read_file", events[3].ToolCall!.Name);
        using (var arguments = JsonDocument.Parse(events[3].ToolCall!.ArgumentsJson))
        {
            Assert.Equal("README.md", arguments.RootElement.GetProperty("path").GetString());
        }

        Assert.Equal(ChatStreamEventKind.Completed, events[4].Kind);
        Assert.Equal("STOP", events[4].FinishReason);
        Assert.Equal(12, events[4].PromptTokens);
        Assert.Equal(9, events[4].CompletionTokens);

        var captured = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, captured.Method);
        Assert.Equal(
            "https://generativelanguage.googleapis.com/v1beta/models/gemini-2.0-flash:streamGenerateContent?alt=sse",
            captured.Uri);
        Assert.Equal("gm-test-key", captured.Header("x-goog-api-key"));
        Assert.Equal("text/event-stream", captured.Accept);
        Assert.Contains("application/json", captured.Header("Content-Type"), StringComparison.OrdinalIgnoreCase);

        using var body = JsonDocument.Parse(captured.Body!);
        var root = body.RootElement;

        Assert.Equal("Be terse.", root.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString());

        var contents = root.GetProperty("contents");
        Assert.Equal(3, contents.GetArrayLength());

        Assert.Equal("user", contents[0].GetProperty("role").GetString());
        var firstParts = contents[0].GetProperty("parts");
        Assert.Equal(2, firstParts.GetArrayLength());
        var inlineData = firstParts[0].GetProperty("inlineData");
        Assert.Equal("image/png", inlineData.GetProperty("mimeType").GetString());
        Assert.Equal("iVBORw0KGgo=", inlineData.GetProperty("data").GetString());
        Assert.Equal("Describe this", firstParts[1].GetProperty("text").GetString());

        Assert.Equal("model", contents[1].GetProperty("role").GetString());
        var secondParts = contents[1].GetProperty("parts");
        Assert.Equal(2, secondParts.GetArrayLength());
        Assert.Equal("Reading.", secondParts[0].GetProperty("text").GetString());
        var functionCall = secondParts[1].GetProperty("functionCall");
        Assert.Equal("read_file", functionCall.GetProperty("name").GetString());
        Assert.Equal("README.md", functionCall.GetProperty("args").GetProperty("path").GetString());
        Assert.False(secondParts[1].TryGetProperty("thoughtSignature", out _));

        Assert.Equal("user", contents[2].GetProperty("role").GetString());
        var thirdParts = contents[2].GetProperty("parts");
        Assert.Equal(2, thirdParts.GetArrayLength());
        var functionResponse = thirdParts[0].GetProperty("functionResponse");
        Assert.Equal("read_file", functionResponse.GetProperty("name").GetString());
        Assert.Equal("file body", functionResponse.GetProperty("response").GetProperty("content").GetString());
        Assert.Equal("Now summarize.", thirdParts[1].GetProperty("text").GetString());

        var generationConfig = root.GetProperty("generationConfig");
        Assert.Equal(0.5, generationConfig.GetProperty("temperature").GetDouble(), 3);
        Assert.Equal(512, generationConfig.GetProperty("maxOutputTokens").GetInt32());

        var declarations = root.GetProperty("tools")[0].GetProperty("functionDeclarations");
        Assert.Equal(1, declarations.GetArrayLength());
        var declaration = declarations[0];
        Assert.Equal("read_file", declaration.GetProperty("name").GetString());
        Assert.Equal("Read file.", declaration.GetProperty("description").GetString());
        var parameters = declaration.GetProperty("parameters");
        Assert.Equal("object", parameters.GetProperty("type").GetString());
        Assert.Equal("path", parameters.GetProperty("required")[0].GetString());
        Assert.False(parameters.TryGetProperty("additionalProperties", out _));
        var properties = parameters.GetProperty("properties");
        Assert.Equal("Path", properties.GetProperty("path").GetProperty("description").GetString());
        Assert.Equal("integer", properties.GetProperty("limit").GetProperty("type").GetString());
        Assert.False(properties.GetProperty("limit").TryGetProperty("unsupportedKeyword", out _));
    }

    [Fact]
    public async Task StreamChatAsync_CapturesAndReplaysThoughtSignaturesOnFunctionCallParts()
    {
        const string firstResponse = """
            data: {"candidates":[{"content":{"role":"model","parts":[{"functionCall":{"name":"update_task_plan","args":{"steps":[]}},"thoughtSignature":"sig-first-call"}]}}]}

            data: {"candidates":[{"content":{"role":"model","parts":[{"functionCall":{"name":"get_time","args":{"tz":"UTC"}}}]}}]}

            data: {"candidates":[{"content":{"role":"model","parts":[{"text":""}]},"finishReason":"STOP"}]}

            """;
        const string secondResponse = """
            data: {"candidates":[{"content":{"role":"model","parts":[{"text":"done"}]},"finishReason":"STOP"}]}

            """;
        var responses = new Queue<string>([firstResponse, secondResponse]);
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(responses.Dequeue(), "text/event-stream")));
        var provider = CreateProvider(handler);
        var firstRequest = new ChatRequest
        {
            ModelId = "gemini-3.5-flash-lite",
            Messages = [new ChatMessage(ChatRole.User, "hello")],
        };

        var firstEvents = await StreamAssertions.CollectAsync(
            provider.StreamChatAsync(GeminiConfiguration, firstRequest, CancellationToken.None));

        var calls = firstEvents
            .Where(streamEvent => streamEvent.Kind == ChatStreamEventKind.ToolCall)
            .Select(streamEvent => streamEvent.ToolCall!)
            .ToArray();
        Assert.Equal(2, calls.Length);
        Assert.Equal("update_task_plan", calls[0].Name);
        Assert.Equal("sig-first-call", calls[0].ThoughtSignature);
        Assert.Equal("get_time", calls[1].Name);
        Assert.Null(calls[1].ThoughtSignature);

        var followUpRequest = new ChatRequest
        {
            ModelId = "gemini-3.5-flash-lite",
            Messages =
            [
                new ChatMessage(ChatRole.User, "hello"),
                new ChatMessage(ChatRole.Assistant, "Checking.") { ToolCalls = calls },
                new ChatMessage(ChatRole.Tool, """{"ok":true}""") { ToolCallId = calls[0].Id, ToolName = calls[0].Name },
                new ChatMessage(ChatRole.Tool, """{"ok":true}""") { ToolCallId = calls[1].Id, ToolName = calls[1].Name },
            ],
        };

        await StreamAssertions.CollectAsync(
            provider.StreamChatAsync(GeminiConfiguration, followUpRequest, CancellationToken.None));

        Assert.Equal(2, handler.Requests.Count);
        using var body = JsonDocument.Parse(handler.Requests[1].Body!);
        var contents = body.RootElement.GetProperty("contents");
        Assert.Equal(3, contents.GetArrayLength());
        var modelParts = contents[1].GetProperty("parts");
        Assert.Equal(3, modelParts.GetArrayLength());
        Assert.Equal("Checking.", modelParts[0].GetProperty("text").GetString());

        var signedCallPart = modelParts[1];
        Assert.Equal("update_task_plan", signedCallPart.GetProperty("functionCall").GetProperty("name").GetString());
        Assert.Equal("sig-first-call", signedCallPart.GetProperty("thoughtSignature").GetString());

        var unsignedCallPart = modelParts[2];
        Assert.Equal("get_time", unsignedCallPart.GetProperty("functionCall").GetProperty("name").GetString());
        Assert.False(unsignedCallPart.TryGetProperty("thoughtSignature", out _));
    }

    [Fact]
    public async Task StreamChatAsync_ErrorObjectInStream_MapsRetryableCodeToTransientFailure()
    {
        const string sse = """
            data: {"error":{"code":429,"message":"Resource exhausted","status":"RESOURCE_EXHAUSTED"}}
            """;
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(sse, "text/event-stream")));
        var provider = CreateProvider(handler);

        var exception = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAssertions.CollectAsync(provider.StreamChatAsync(GeminiConfiguration, CreateRequest(), CancellationToken.None)));

        Assert.Equal(429, exception.StatusCode);
        Assert.True(exception.IsTransient);
        Assert.Contains("Gemini error: Resource exhausted", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamChatAsync_ErrorObjectInStream_WithInvalidArgumentCode_IsNotTransient()
    {
        const string sse = """
            data: {"error":{"code":400,"message":"Invalid JSON payload","status":"INVALID_ARGUMENT"}}
            """;
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(sse, "text/event-stream")));
        var provider = CreateProvider(handler);

        var exception = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAssertions.CollectAsync(provider.StreamChatAsync(GeminiConfiguration, CreateRequest(), CancellationToken.None)));

        Assert.Equal(400, exception.StatusCode);
        Assert.False(exception.IsTransient);
        Assert.Contains("Invalid JSON payload", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamChatAsync_HttpFailure_IsMarkedTransientForRetryableStatus()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(HttpTestResponses.Text(
            """{"error":{"code":503,"message":"The service is currently unavailable."}}""",
            "application/json",
            HttpStatusCode.ServiceUnavailable)));
        var provider = CreateProvider(handler);

        var exception = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAssertions.CollectAsync(provider.StreamChatAsync(GeminiConfiguration, CreateRequest(), CancellationToken.None)));

        Assert.Equal(503, exception.StatusCode);
        Assert.True(exception.IsTransient);
        Assert.Contains("HTTP 503", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamChatAsync_NonVisionModelRejectsImagesBeforeHttp()
    {
        var handler = new StubHttpMessageHandler((_, _) => throw new InvalidOperationException("HTTP must not be called."));
        var provider = CreateProvider(handler);
        var request = new ChatRequest
        {
            ModelId = "imagen-3.0-generate-002",
            Messages =
            [
                new ChatMessage(ChatRole.User, "Describe")
                {
                    Images = [new ImageAttachment("image/png", "iVBORw0KGgo=")],
                },
            ],
        };

        var exception = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAssertions.CollectAsync(provider.StreamChatAsync(GeminiConfiguration, request, CancellationToken.None)));

        Assert.Contains("does not support image input", exception.Message, StringComparison.Ordinal);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void SupportsImages_UsesMetadataOverrideThenModelNameHeuristics()
    {
        var provider = CreateProvider(new StubHttpMessageHandler((_, _) => throw new InvalidOperationException("No HTTP expected.")));

        Assert.True(provider.SupportsImages("gemini-2.0-flash", null));
        Assert.True(provider.SupportsImages("models/gemini-1.5-pro", null));
        Assert.True(provider.SupportsImages("gemma-3-27b-it", null));
        Assert.True(provider.SupportsImages("learnlm-1.5-pro-experimental", null));
        Assert.False(provider.SupportsImages("text-embedding-004", null));
        Assert.False(provider.SupportsImages("gemini-embedding-001", null));
        Assert.False(provider.SupportsImages("imagen-3.0-generate-002", null));
        Assert.False(provider.SupportsImages("veo-2.0-generate-001", null));
        Assert.False(provider.SupportsImages("aqa", null));

        var disabled = new ModelDescriptor("google-gemini", "Google Gemini", "gemini-2.0-flash", "gemini-2.0-flash") { SupportsVision = false };
        Assert.False(provider.SupportsImages("gemini-2.0-flash", disabled));
        var enabled = new ModelDescriptor("google-gemini", "Google Gemini", "custom-vision", "custom-vision") { SupportsVision = true };
        Assert.True(provider.SupportsImages("custom-vision", enabled));
    }

    private static GeminiChatProvider CreateProvider(StubHttpMessageHandler handler) =>
        new(new StubHttpClientFactory(handler), NullLogger<GeminiChatProvider>.Instance);

    private static ChatRequest CreateRequest() => new()
    {
        ModelId = "gemini-2.0-flash",
        Messages = [new ChatMessage(ChatRole.User, "Hi")],
    };
}
