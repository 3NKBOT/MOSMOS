using MOSMOS.Infrastructure.Providers;
using MOSMOS.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace MOSMOS.Tests.Providers;

public sealed class ReasoningStreamTests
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

    private static ChatRequest Request() => new()
    {
        ModelId = "test-model",
        Messages = [new ChatMessage(ChatRole.User, "Hello")],
    };

    [Fact]
    public async Task Ollama_EmitsReasoningDeltaBeforeContent()
    {
        var ndjson = string.Join(
            '\n',
            """{"message":{"role":"assistant","content":"","thinking":"First I should "},"done":false}""",
            """{"message":{"role":"assistant","content":"","thinking":"check the files."},"done":false}""",
            """{"message":{"role":"assistant","content":"All done."},"done":false}""",
            """{"message":{"role":"assistant","content":""},"done":true,"done_reason":"stop"}""") + "\n";
        var handler = new StubHttpMessageHandler(
            (_, _) => Task.FromResult(HttpTestResponses.Text(ndjson, "application/x-ndjson")));
        var provider = new OllamaChatProvider(new StubHttpClientFactory(handler), NullLogger<OllamaChatProvider>.Instance);

        var events = await StreamAssertions.CollectAsync(
            provider.StreamChatAsync(OllamaConfiguration, Request(), CancellationToken.None));

        Assert.Equal(4, events.Count);
        Assert.Equal(ChatStreamEventKind.ReasoningDelta, events[0].Kind);
        Assert.Equal("First I should ", events[0].ReasoningDelta);
        Assert.Null(events[0].TextDelta);
        Assert.Equal(ChatStreamEventKind.ReasoningDelta, events[1].Kind);
        Assert.Equal("check the files.", events[1].ReasoningDelta);
        Assert.Equal(ChatStreamEventKind.TextDelta, events[2].Kind);
        Assert.Equal("All done.", events[2].TextDelta);
        Assert.Equal(ChatStreamEventKind.Completed, events[3].Kind);
    }

    [Fact]
    public async Task OpenAiCompatible_EmitsReasoningContentAndReasoningDeltasSeparateFromContent()
    {
        const string sse =
            "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"Think \"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"reasoning\":\"hard.\"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"Answer.\"},\"finish_reason\":\"stop\"}]}\n\n" +
            "data: [DONE]\n\n";
        var handler = new StubHttpMessageHandler(
            (_, _) => Task.FromResult(HttpTestResponses.Text(sse, "text/event-stream")));
        var provider = new OpenAiCompatibleChatProvider(
            new StubHttpClientFactory(handler),
            NullLogger<OpenAiCompatibleChatProvider>.Instance);

        var events = await StreamAssertions.CollectAsync(
            provider.StreamChatAsync(CompatibleConfiguration, Request(), CancellationToken.None));

        Assert.Equal(4, events.Count);
        Assert.Equal(ChatStreamEventKind.ReasoningDelta, events[0].Kind);
        Assert.Equal("Think ", events[0].ReasoningDelta);
        Assert.Equal(ChatStreamEventKind.ReasoningDelta, events[1].Kind);
        Assert.Equal("hard.", events[1].ReasoningDelta);
        Assert.Equal(ChatStreamEventKind.TextDelta, events[2].Kind);
        Assert.Equal("Answer.", events[2].TextDelta);
        Assert.Equal(ChatStreamEventKind.Completed, events[3].Kind);
    }

    [Fact]
    public async Task OpenAiCompatible_EmitsReasoningFromCompleteMessageFallback()
    {
        const string sse =
            "data: {\"choices\":[{\"message\":{\"content\":\"Answer.\",\"reasoning_content\":\"Plan first.\"},\"finish_reason\":\"stop\"}]}\n\n" +
            "data: [DONE]\n\n";
        var handler = new StubHttpMessageHandler(
            (_, _) => Task.FromResult(HttpTestResponses.Text(sse, "text/event-stream")));
        var provider = new OpenAiCompatibleChatProvider(
            new StubHttpClientFactory(handler),
            NullLogger<OpenAiCompatibleChatProvider>.Instance);

        var events = await StreamAssertions.CollectAsync(
            provider.StreamChatAsync(CompatibleConfiguration, Request(), CancellationToken.None));

        Assert.Equal(3, events.Count);
        Assert.Equal("Plan first.", events[0].ReasoningDelta);
        Assert.Equal("Answer.", events[1].TextDelta);
    }
}
