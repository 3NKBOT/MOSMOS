using System.Runtime.CompilerServices;
using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Exceptions;
using MOSMOS.Models;
using MOSMOS.Tools;

namespace MOSMOS.Tests;

/// <summary>Deterministic IChatService: each call dequeues one scripted model response and records the request.</summary>
internal sealed class ScriptedChatService : IChatService
{
    private readonly Queue<Func<ChatRequest, CancellationToken, IAsyncEnumerable<ChatStreamEvent>>> _scripts = new();

    public List<ChatRequest> Requests { get; } = [];

    public List<string> ProviderIds { get; } = [];

    public Func<string, string, bool>? SupportsImagesHandler { get; init; }

    public bool SupportsImages(string providerId, string modelId) => SupportsImagesHandler?.Invoke(providerId, modelId) ?? false;

    public void Enqueue(Func<ChatRequest, CancellationToken, IAsyncEnumerable<ChatStreamEvent>> script) => _scripts.Enqueue(script);

    public IAsyncEnumerable<ChatStreamEvent> StreamAsync(string providerId, ChatRequest request, CancellationToken cancellationToken = default)
    {
        Requests.Add(request);
        ProviderIds.Add(providerId);
        if (_scripts.Count == 0)
        {
            throw new InvalidOperationException("The test scripted fewer model responses than the agent requested.");
        }

        var script = _scripts.Dequeue();
        return script(request, cancellationToken);
    }
}

internal static class AgentScripts
{
    public static Func<ChatRequest, CancellationToken, IAsyncEnumerable<ChatStreamEvent>> Reply(string? text = null, params ToolCall[] toolCalls) =>
        (_, _) => BuildReply(text, toolCalls);

    public static Func<ChatRequest, CancellationToken, IAsyncEnumerable<ChatStreamEvent>> Fail(string message) =>
        (_, _) => FailingStream(message);

    public static Func<ChatRequest, CancellationToken, IAsyncEnumerable<ChatStreamEvent>> Hang(TaskCompletionSource started) =>
        (_, cancellationToken) => HangStream(started, cancellationToken);

    private static async IAsyncEnumerable<ChatStreamEvent> HangStream(TaskCompletionSource started, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        started.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        yield break;
    }

    private static async IAsyncEnumerable<ChatStreamEvent> BuildReply(string? text, ToolCall[] toolCalls)
    {
        await Task.Yield();
        if (!string.IsNullOrEmpty(text))
        {
            // Emit in two deltas so streaming accumulation is exercised as well.
            var split = text.Length / 2;
            yield return ChatStreamEvent.Delta(text[..split]);
            yield return ChatStreamEvent.Delta(text[split..]);
        }

        foreach (var call in toolCalls)
        {
            yield return ChatStreamEvent.ForToolCall(call);
        }

        yield return ChatStreamEvent.Completed(toolCalls.Length > 0 ? "tool_calls" : "stop");
    }

    private static async IAsyncEnumerable<ChatStreamEvent> FailingStream(string message)
    {
        await Task.Yield();
        if (message.Length >= 0)
        {
            throw new ProviderException(message);
        }

        yield break;
    }
}

/// <summary>A tool that reports when execution starts and then blocks until cancelled.</summary>
internal sealed class BlockingTool : ITool
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ToolDefinition Definition { get; } = new()
    {
        Name = "blocking_tool",
        Description = "Test tool that waits until cancelled.",
        ParametersSchemaJson = """{"type":"object","properties":{},"additionalProperties":false}""",
    };

    public ToolArgumentValidationResult ValidateArguments(string? argumentsJson) => ToolArgumentValidationResult.Valid;

    public async Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken cancellationToken)
    {
        Started.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        return ToolResult.Ok("finished");
    }
}
