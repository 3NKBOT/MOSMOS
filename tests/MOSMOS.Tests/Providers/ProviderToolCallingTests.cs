using System.Text.Json;
using MOSMOS.Infrastructure.Providers;
using MOSMOS.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace MOSMOS.Tests.Providers;

public sealed class ProviderToolCallingTests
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

    private static readonly ToolDefinition[] Tools =
    [
        new()
        {
            Name = "read_file",
            Description = "Read a workspace file.",
            ParametersSchemaJson = """
                {"type":"object","properties":{"path":{"type":"string"}},"required":["path"],"additionalProperties":false}
                """,
        },
    ];

    [Fact]
    public async Task Ollama_SendsToolDefinitionsAndToolConversationMessages()
    {
        const string ndjson = """
            {"message":{"role":"assistant","content":""},"done":true,"done_reason":"stop"}
            """;
        var handler = new StubHttpMessageHandler(
            (_, _) => Task.FromResult(HttpTestResponses.Text(ndjson + "\n", "application/x-ndjson")));
        var provider = new OllamaChatProvider(new StubHttpClientFactory(handler), NullLogger<OllamaChatProvider>.Instance);
        var request = new ChatRequest
        {
            ModelId = "qwen2.5-coder:7b",
            Messages =
            [
                new ChatMessage(ChatRole.System, "Explore the workspace."),
                new ChatMessage(ChatRole.User, "Explore my project."),
                new ChatMessage(ChatRole.Assistant, "Let me read the README.")
                {
                    ToolCalls = [new ToolCall("call-1", "read_file", """{"path":"README.md"}""")],
                },
                new ChatMessage(ChatRole.Tool, "1| # Demo") { ToolCallId = "call-1", ToolName = "read_file" },
            ],
            Tools = Tools,
        };

        var events = await StreamAssertions.CollectAsync(
            provider.StreamChatAsync(OllamaConfiguration, request, CancellationToken.None));

        Assert.Single(events);
        Assert.Equal(ChatStreamEventKind.Completed, events[0].Kind);

        var captured = Assert.Single(handler.Requests);
        Assert.Equal("http://localhost:11434/api/chat", captured.Uri);
        using var body = JsonDocument.Parse(captured.Body!);
        var root = body.RootElement;

        var tool = Assert.Single(root.GetProperty("tools").EnumerateArray());
        Assert.Equal("function", tool.GetProperty("type").GetString());
        Assert.Equal("read_file", tool.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("Read a workspace file.", tool.GetProperty("function").GetProperty("description").GetString());
        Assert.Equal("object", tool.GetProperty("function").GetProperty("parameters").GetProperty("type").GetString());
        Assert.Equal("path", tool.GetProperty("function").GetProperty("parameters").GetProperty("required")[0].GetString());

        var messages = root.GetProperty("messages");
        var assistant = messages[2];
        Assert.Equal("assistant", assistant.GetProperty("role").GetString());
        var wireCall = Assert.Single(assistant.GetProperty("tool_calls").EnumerateArray());
        Assert.Equal("read_file", wireCall.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Object, wireCall.GetProperty("function").GetProperty("arguments").ValueKind);
        Assert.Equal("README.md", wireCall.GetProperty("function").GetProperty("arguments").GetProperty("path").GetString());
        Assert.False(wireCall.TryGetProperty("id", out _));

        var toolMessage = messages[3];
        Assert.Equal("tool", toolMessage.GetProperty("role").GetString());
        Assert.Equal("read_file", toolMessage.GetProperty("tool_name").GetString());
        Assert.Equal("1| # Demo", toolMessage.GetProperty("content").GetString());
    }

    [Fact]
    public async Task Ollama_ParsesNativeToolCallsWithObjectArgumentsAndSynthesizesMissingIds()
    {
        var ndjson = string.Join(
            '\n',
            """{"message":{"role":"assistant","content":"Checking the project."},"done":false}""",
            """{"message":{"role":"assistant","content":"","tool_calls":[{"function":{"name":"list_files","arguments":{"recursive":true,"max_depth":2}}}]},"done":false}""",
            """{"message":{"role":"assistant","content":"","tool_calls":[{"id":"call-7","function":{"name":"read_file","arguments":"{\"path\":\"README.md\"}"}}]},"done":false}""",
            """{"message":{"role":"assistant","content":""},"done":true,"done_reason":"stop"}""") + "\n";
        var handler = new StubHttpMessageHandler(
            (_, _) => Task.FromResult(HttpTestResponses.Text(ndjson, "application/x-ndjson")));
        var provider = new OllamaChatProvider(new StubHttpClientFactory(handler), NullLogger<OllamaChatProvider>.Instance);
        var request = new ChatRequest
        {
            ModelId = "qwen2.5-coder:7b",
            Messages = [new ChatMessage(ChatRole.User, "Explore my project.")],
            Tools = Tools,
        };

        var events = await StreamAssertions.CollectAsync(
            provider.StreamChatAsync(OllamaConfiguration, request, CancellationToken.None));

        Assert.Equal(4, events.Count);
        Assert.Equal(ChatStreamEventKind.TextDelta, events[0].Kind);
        Assert.Equal("Checking the project.", events[0].TextDelta);

        Assert.Equal(ChatStreamEventKind.ToolCall, events[1].Kind);
        Assert.StartsWith("ollama_call_", events[1].ToolCall!.Id);
        Assert.Equal("list_files", events[1].ToolCall!.Name);
        using (var firstArguments = JsonDocument.Parse(events[1].ToolCall!.ArgumentsJson))
        {
            Assert.True(firstArguments.RootElement.GetProperty("recursive").GetBoolean());
            Assert.Equal(2, firstArguments.RootElement.GetProperty("max_depth").GetInt32());
        }

        Assert.Equal(ChatStreamEventKind.ToolCall, events[2].Kind);
        Assert.Equal("call-7", events[2].ToolCall!.Id);
        Assert.Equal("read_file", events[2].ToolCall!.Name);
        Assert.Equal("""{"path":"README.md"}""", events[2].ToolCall!.ArgumentsJson);

        Assert.Equal(ChatStreamEventKind.Completed, events[3].Kind);
        Assert.Equal("stop", events[3].FinishReason);
    }

    [Fact]
    public async Task OpenAiCompatible_SendsToolDefinitionsAndToolConversationMessages()
    {
        const string sse = "data: {\"choices\":[{\"delta\":{\"content\":\"Done.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
        var handler = new StubHttpMessageHandler(
            (_, _) => Task.FromResult(HttpTestResponses.Text(sse, "text/event-stream")));
        var provider = new OpenAiCompatibleChatProvider(
            new StubHttpClientFactory(handler),
            NullLogger<OpenAiCompatibleChatProvider>.Instance);
        var request = new ChatRequest
        {
            ModelId = "gpt-4o-mini",
            Messages =
            [
                new ChatMessage(ChatRole.User, "Explore my project."),
                new ChatMessage(ChatRole.Assistant, string.Empty)
                {
                    ToolCalls = [new ToolCall("call-1", "read_file", """{"path":"README.md"}""")],
                },
                new ChatMessage(ChatRole.Tool, "1| # Demo") { ToolCallId = "call-1", ToolName = "read_file" },
            ],
            Tools = Tools,
        };

        var events = await StreamAssertions.CollectAsync(
            provider.StreamChatAsync(CompatibleConfiguration, request, CancellationToken.None));

        Assert.Equal(2, events.Count);
        Assert.Equal("Done.", events[0].TextDelta);

        var captured = Assert.Single(handler.Requests);
        Assert.Equal("https://api.example.test/v1/chat/completions", captured.Uri);
        using var body = JsonDocument.Parse(captured.Body!);
        var root = body.RootElement;

        var tool = Assert.Single(root.GetProperty("tools").EnumerateArray());
        Assert.Equal("function", tool.GetProperty("type").GetString());
        Assert.Equal("read_file", tool.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("Read a workspace file.", tool.GetProperty("function").GetProperty("description").GetString());
        Assert.Equal("object", tool.GetProperty("function").GetProperty("parameters").GetProperty("type").GetString());

        var messages = root.GetProperty("messages");
        var assistant = messages[1];
        var wireCall = Assert.Single(assistant.GetProperty("tool_calls").EnumerateArray());
        Assert.Equal("call-1", wireCall.GetProperty("id").GetString());
        Assert.Equal("function", wireCall.GetProperty("type").GetString());
        Assert.Equal("read_file", wireCall.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.String, wireCall.GetProperty("function").GetProperty("arguments").ValueKind);
        Assert.Equal("""{"path":"README.md"}""", wireCall.GetProperty("function").GetProperty("arguments").GetString());

        var toolMessage = messages[2];
        Assert.Equal("tool", toolMessage.GetProperty("role").GetString());
        Assert.Equal("call-1", toolMessage.GetProperty("tool_call_id").GetString());
        Assert.Equal("read_file", toolMessage.GetProperty("name").GetString());
        Assert.Equal("1| # Demo", toolMessage.GetProperty("content").GetString());
    }

    [Fact]
    public async Task OpenAiCompatible_AccumulatesStreamedToolCallDeltasByIndex()
    {
        var sse = string.Join(
            "\n",
            """data: {"choices":[{"delta":{"content":"Let me look."},"finish_reason":null}]}""",
            string.Empty,
            """data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_a","type":"function","function":{"name":"list_f","arguments":"{\"rec"}}]},"finish_reason":null}]}""",
            string.Empty,
            """data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"name":"iles","arguments":"ursive\":true}"}}]},"finish_reason":null}]}""",
            string.Empty,
            """data: {"choices":[{"delta":{"tool_calls":[{"index":1,"id":"call_b","type":"function","function":{"name":"read_file","arguments":"{\"path\":"}}]},"finish_reason":null}]}""",
            string.Empty,
            """data: {"choices":[{"delta":{"tool_calls":[{"index":1,"function":{"arguments":"\"README.md\"}"}}]},"finish_reason":null}]}""",
            string.Empty,
            """data: {"choices":[{"delta":{},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":20,"completion_tokens":9}}""",
            string.Empty,
            "data: [DONE]",
            string.Empty);
        var handler = new StubHttpMessageHandler(
            (_, _) => Task.FromResult(HttpTestResponses.Text(sse, "text/event-stream")));
        var provider = new OpenAiCompatibleChatProvider(
            new StubHttpClientFactory(handler),
            NullLogger<OpenAiCompatibleChatProvider>.Instance);
        var request = new ChatRequest
        {
            ModelId = "gpt-4o-mini",
            Messages = [new ChatMessage(ChatRole.User, "Explore my project.")],
            Tools = Tools,
        };

        var events = await StreamAssertions.CollectAsync(
            provider.StreamChatAsync(CompatibleConfiguration, request, CancellationToken.None));

        Assert.Equal(8, events.Count);
        Assert.Equal("Let me look.", events[0].TextDelta);

        // Partial tool calls are surfaced as deltas so the UI can show pending rows while arguments stream in.
        var deltas = events.Where(item => item.Kind == ChatStreamEventKind.ToolCallDelta).ToArray();
        Assert.Equal(4, deltas.Length);
        Assert.Equal(["call_a", "call_a", "call_b", "call_b"], deltas.Select(item => item.ToolCallId ?? string.Empty).ToArray());
        Assert.Equal(["list_f", "list_files", "read_file", "read_file"], deltas.Select(item => item.ToolName ?? string.Empty).ToArray());
        Assert.Equal(["{\"rec", "ursive\":true}", "{\"path\":", "\"README.md\"}"],
            deltas.Select(item => item.ToolArgumentsDelta ?? string.Empty).ToArray());

        Assert.Equal(ChatStreamEventKind.ToolCall, events[5].Kind);
        Assert.Equal("call_a", events[5].ToolCall!.Id);
        Assert.Equal("list_files", events[5].ToolCall!.Name);
        Assert.Equal("""{"recursive":true}""", events[5].ToolCall!.ArgumentsJson);

        Assert.Equal(ChatStreamEventKind.ToolCall, events[6].Kind);
        Assert.Equal("call_b", events[6].ToolCall!.Id);
        Assert.Equal("read_file", events[6].ToolCall!.Name);
        Assert.Equal("""{"path":"README.md"}""", events[6].ToolCall!.ArgumentsJson);

        var completed = events[7];
        Assert.Equal(ChatStreamEventKind.Completed, completed.Kind);
        Assert.Equal("tool_calls", completed.FinishReason);
        Assert.Equal(20, completed.PromptTokens);
        Assert.Equal(9, completed.CompletionTokens);
    }

    [Fact]
    public async Task OpenAiCompatible_StreamedToolCallWithoutProviderId_UsesSameSyntheticIdForDeltasAndFinalCall()
    {
        var sse = string.Join(
            "\n",
            """data: {"choices":[{"delta":{"tool_calls":[{"index":0,"type":"function","function":{"name":"write_file","arguments":"{\"path\":\"note.txt\","}}]},"finish_reason":null}]}""",
            string.Empty,
            """data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"content\":\"hi\"}"}}]},"finish_reason":null}]}""",
            string.Empty,
            """data: {"choices":[{"delta":{},"finish_reason":"tool_calls"}]}""",
            string.Empty,
            "data: [DONE]",
            string.Empty);
        var handler = new StubHttpMessageHandler(
            (_, _) => Task.FromResult(HttpTestResponses.Text(sse, "text/event-stream")));
        var provider = new OpenAiCompatibleChatProvider(
            new StubHttpClientFactory(handler),
            NullLogger<OpenAiCompatibleChatProvider>.Instance);
        var request = new ChatRequest
        {
            ModelId = "local-model",
            Messages = [new ChatMessage(ChatRole.User, "Create note.txt.")],
            Tools = Tools,
        };

        var events = await StreamAssertions.CollectAsync(
            provider.StreamChatAsync(CompatibleConfiguration, request, CancellationToken.None));

        var deltas = events.Where(item => item.Kind == ChatStreamEventKind.ToolCallDelta).ToArray();
        Assert.Equal(2, deltas.Length);
        Assert.All(deltas, item => Assert.False(string.IsNullOrWhiteSpace(item.ToolCallId)));
        Assert.Equal(deltas[0].ToolCallId, deltas[1].ToolCallId);
        var finalCall = Assert.Single(events, item => item.Kind == ChatStreamEventKind.ToolCall);
        Assert.Equal(deltas[0].ToolCallId, finalCall.ToolCall!.Id);
        Assert.Equal("write_file", finalCall.ToolCall!.Name);
        Assert.Equal("""{"path":"note.txt","content":"hi"}""", finalCall.ToolCall!.ArgumentsJson);
    }

    [Fact]
    public async Task OpenAiCompatible_ParsesNonStreamedMessageToolCalls()
    {
        const string sse =
            "data: {\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":null,\"tool_calls\":[{\"id\":\"call_x\",\"type\":\"function\",\"function\":{\"name\":\"get_project_structure\",\"arguments\":{\"max_depth\":3}}}]},\"finish_reason\":\"tool_calls\"}]}\n\n" +
            "data: [DONE]\n\n";
        var handler = new StubHttpMessageHandler(
            (_, _) => Task.FromResult(HttpTestResponses.Text(sse, "text/event-stream")));
        var provider = new OpenAiCompatibleChatProvider(
            new StubHttpClientFactory(handler),
            NullLogger<OpenAiCompatibleChatProvider>.Instance);
        var request = new ChatRequest
        {
            ModelId = "gpt-4o-mini",
            Messages = [new ChatMessage(ChatRole.User, "Explore my project.")],
            Tools = Tools,
        };

        var events = await StreamAssertions.CollectAsync(
            provider.StreamChatAsync(CompatibleConfiguration, request, CancellationToken.None));

        Assert.Equal(2, events.Count);
        Assert.Equal(ChatStreamEventKind.ToolCall, events[0].Kind);
        Assert.Equal("call_x", events[0].ToolCall!.Id);
        Assert.Equal("get_project_structure", events[0].ToolCall!.Name);
        Assert.Equal("""{"max_depth":3}""", events[0].ToolCall!.ArgumentsJson);
        Assert.Equal(ChatStreamEventKind.Completed, events[1].Kind);
        Assert.Equal("tool_calls", events[1].FinishReason);
    }

    [Fact]
    public async Task OpenAiCompatible_RecoversQwenXmlToolCallsFromStreamedContent()
    {
        var sse = SseWithContentChunks(
            "Let me look.\n",
            "<tool_",
            "call>\n<function=read_file>\n<parameter=path>\nREADME.md\n</parameter>\n</function>\n</tool_call>\n",
            "<tool_call>\n<function=write_file>\n<parameter=path>C:\\Temp\\a.txt</parameter>\n" +
            "<parameter=content>\nline1\n  line2\n</parameter>\n</function>\n</tool_call>");
        var events = await CollectCompatibleAsync(sse);

        Assert.Equal(4, events.Count);
        Assert.Equal(ChatStreamEventKind.TextDelta, events[0].Kind);
        Assert.Equal("Let me look.", events[0].TextDelta);

        Assert.Equal(ChatStreamEventKind.ToolCall, events[1].Kind);
        Assert.Equal("read_file", events[1].ToolCall!.Name);
        Assert.StartsWith("inline_call_", events[1].ToolCall!.Id);
        using (var arguments = JsonDocument.Parse(events[1].ToolCall!.ArgumentsJson))
        {
            Assert.Equal("README.md", arguments.RootElement.GetProperty("path").GetString());
        }

        Assert.Equal(ChatStreamEventKind.ToolCall, events[2].Kind);
        Assert.Equal("write_file", events[2].ToolCall!.Name);
        Assert.NotEqual(events[1].ToolCall!.Id, events[2].ToolCall!.Id);
        using (var arguments = JsonDocument.Parse(events[2].ToolCall!.ArgumentsJson))
        {
            Assert.Equal("C:\\Temp\\a.txt", arguments.RootElement.GetProperty("path").GetString());
            Assert.Equal("line1\n  line2", arguments.RootElement.GetProperty("content").GetString());
        }

        Assert.Equal(ChatStreamEventKind.Completed, events[3].Kind);
    }

    [Fact]
    public async Task OpenAiCompatible_RecoversJsonToolCallsInsideXmlContentBlocks()
    {
        var sse = SseWithContentChunks(
            "Checking ",
            "<tool_call>\n{\"name\":\"get_project_structure\",\"arguments\":{\"max_depth\":3}}\n</tool_call>",
            " now.");
        var events = await CollectCompatibleAsync(sse);

        var text = string.Concat(events.Where(e => e.Kind == ChatStreamEventKind.TextDelta).Select(e => e.TextDelta));
        Assert.Equal("Checking  now.", text);

        var call = Assert.Single(events, e => e.Kind == ChatStreamEventKind.ToolCall).ToolCall!;
        Assert.Equal("get_project_structure", call.Name);
        Assert.Equal("""{"max_depth":3}""", call.ArgumentsJson);
    }

    [Fact]
    public async Task OpenAiCompatible_RecoversKimiStyleToolCallsFromStreamedContent()
    {
        var sse = SseWithContentChunks(
            "<|tool_call_",
            "begin|>functions.run_command:0<|tool_call_argument_begin|>",
            "{\"command\":\"dotnet\",\"arguments\":\"--version\"}<|tool_call_end|>");
        var events = await CollectCompatibleAsync(sse);

        Assert.Equal(2, events.Count);
        Assert.Equal(ChatStreamEventKind.ToolCall, events[0].Kind);
        Assert.Equal("run_command", events[0].ToolCall!.Name);
        using var arguments = JsonDocument.Parse(events[0].ToolCall!.ArgumentsJson);
        Assert.Equal("dotnet", arguments.RootElement.GetProperty("command").GetString());
        Assert.Equal("--version", arguments.RootElement.GetProperty("arguments").GetString());
        Assert.Equal(ChatStreamEventKind.Completed, events[1].Kind);
    }

    [Fact]
    public async Task OpenAiCompatible_StreamsOrdinaryTextContainingMarkerLikeTextUnchanged()
    {
        const string original = "Use a < b and mention <tool_call> only as an example, without closing it.";
        var sse = SseWithContentChunks("Use a < b and mention <tool_", "call> only as an example, without closing it.");
        var events = await CollectCompatibleAsync(sse);

        var text = string.Concat(events.Where(e => e.Kind == ChatStreamEventKind.TextDelta).Select(e => e.TextDelta));
        Assert.Equal(original, text);
        Assert.DoesNotContain(events, e => e.Kind == ChatStreamEventKind.ToolCall);
        Assert.Equal(ChatStreamEventKind.Completed, events[^1].Kind);
    }

    [Fact]
    public async Task OpenAiCompatible_WithoutToolsOffered_DoesNotParseInlineMarkup()
    {
        var sse = SseWithContentChunks("<tool_call><function=read_file><parameter=path>x</parameter></function></tool_call>");
        var handler = new StubHttpMessageHandler(
            (_, _) => Task.FromResult(HttpTestResponses.Text(sse, "text/event-stream")));
        var provider = new OpenAiCompatibleChatProvider(
            new StubHttpClientFactory(handler),
            NullLogger<OpenAiCompatibleChatProvider>.Instance);
        var request = new ChatRequest
        {
            ModelId = "gpt-4o-mini",
            Messages = [new ChatMessage(ChatRole.User, "Hello")],
        };

        var events = await StreamAssertions.CollectAsync(
            provider.StreamChatAsync(CompatibleConfiguration, request, CancellationToken.None));

        Assert.DoesNotContain(events, e => e.Kind == ChatStreamEventKind.ToolCall);
        var text = string.Concat(events.Where(e => e.Kind == ChatStreamEventKind.TextDelta).Select(e => e.TextDelta));
        Assert.Contains("<function=read_file>", text, StringComparison.Ordinal);
    }

    private static async Task<List<ChatStreamEvent>> CollectCompatibleAsync(string sse)
    {
        var handler = new StubHttpMessageHandler(
            (_, _) => Task.FromResult(HttpTestResponses.Text(sse, "text/event-stream")));
        var provider = new OpenAiCompatibleChatProvider(
            new StubHttpClientFactory(handler),
            NullLogger<OpenAiCompatibleChatProvider>.Instance);
        var request = new ChatRequest
        {
            ModelId = "qwen3.5-9b",
            Messages = [new ChatMessage(ChatRole.User, "Explore my project.")],
            Tools = Tools,
        };

        return await StreamAssertions.CollectAsync(
            provider.StreamChatAsync(CompatibleConfiguration, request, CancellationToken.None));
    }

    private static string SseWithContentChunks(params string[] chunks)
    {
        var lines = new List<string>();
        foreach (var chunk in chunks)
        {
            var json = JsonSerializer.Serialize(chunk);
            lines.Add($"data: {{\"choices\":[{{\"delta\":{{\"content\":{json}}},\"finish_reason\":null}}]}}");
            lines.Add(string.Empty);
        }

        lines.Add("""data: {"choices":[{"delta":{},"finish_reason":"stop"}]}""");
        lines.Add(string.Empty);
        lines.Add("data: [DONE]");
        lines.Add(string.Empty);
        return string.Join("\n", lines);
    }
}
