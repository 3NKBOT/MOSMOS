namespace MOSMOS.Models;

public enum ChatStreamEventKind
{
    /// <summary>Incremental assistant text.</summary>
    TextDelta,

    /// <summary>
    /// Incremental model reasoning/thinking text exposed by some providers (Ollama <c>message.thinking</c>,
    /// OpenAI-compatible <c>reasoning_content</c> or <c>reasoning</c>). It is displayed as collapsible thinking and is
    /// never mixed into the assistant's visible answer or replayed as conversation content.
    /// </summary>
    ReasoningDelta,

    /// <summary>
    /// Progress for a tool call the model is still generating. Adapters that receive a function name or arguments as
    /// fragments (OpenAI SSE) emit this before the complete <see cref="ToolCall"/> so the UI can show the pending call
    /// (for example a file being created) while the model is still writing it.
    /// </summary>
    ToolCallDelta,

    /// <summary>
    /// A complete tool call requested by the model. Adapters that receive tool-call arguments as fragments (OpenAI SSE)
    /// accumulate them and emit complete calls; this event is always followed by more events or by <see cref="Completed"/>.
    /// </summary>
    ToolCall,

    /// <summary>
    /// The server is still processing the prompt (prefill) and reported how far it has got. Providers such as
    /// llama.cpp stream this when asked with <c>return_progress</c>; the agent loop also emits estimated progress for
    /// servers that stay silent until their first token.
    /// </summary>
    PromptProgress,

    /// <summary>
    /// The primary provider/model failed before producing substantive output and the request is continuing on a
    /// fallback model. <see cref="ChatStreamEvent.ProviderId"/> and <see cref="ChatStreamEvent.ModelId"/> identify the
    /// model now answering; callers use this to remember the switch for subsequent requests.
    /// </summary>
    ModelSwitched,

    /// <summary>The provider finished the response. This is always the last event on a successful stream.</summary>
    Completed,
}

/// <summary>
/// Snapshot of prompt-processing (prefill) progress. <see cref="ProcessedTokens"/> and <see cref="CachedTokens"/>
/// use the provider's raw numbers: llama.cpp reports the prompt-cache prefix in <see cref="CachedTokens"/>, and only
/// the tokens after it have to be evaluated.
/// </summary>
public sealed record PromptProgressInfo
{
    public int TotalTokens { get; init; }

    public int CachedTokens { get; init; }

    public int ProcessedTokens { get; init; }

    public TimeSpan Elapsed { get; init; }

    /// <summary>True when the values were estimated locally because the provider does not report progress.</summary>
    public bool IsEstimated { get; init; }

    /// <summary>Tokens that actually have to be evaluated after the cached prefix.</summary>
    public int RequiredTokens => Math.Max(0, TotalTokens - Math.Min(Math.Max(0, CachedTokens), Math.Max(0, TotalTokens)));

    /// <summary>Tokens evaluated so far, relative to the cached prefix and bounded by what has to be evaluated.</summary>
    public int CompletedTokens => Math.Clamp(ProcessedTokens - Math.Max(0, CachedTokens), 0, RequiredTokens);

    /// <summary>Completed share of the required prompt work in the range 0..1.</summary>
    public double Fraction => RequiredTokens > 0 ? (double)CompletedTokens / RequiredTokens : 0.0;
}

/// <summary>One event from a streaming chat completion. Failures are reported by exceptions, not by an event.</summary>
public sealed record ChatStreamEvent
{
    public ChatStreamEventKind Kind { get; init; }

    public string? TextDelta { get; init; }

    /// <summary>Set when <see cref="Kind"/> is <see cref="ChatStreamEventKind.ReasoningDelta"/>.</summary>
    public string? ReasoningDelta { get; init; }

    /// <summary>Set when <see cref="Kind"/> is <see cref="ChatStreamEventKind.ToolCall"/>.</summary>
    public ToolCall? ToolCall { get; init; }

    /// <summary>Stable call id for <see cref="ChatStreamEventKind.ToolCallDelta"/>; matches the final call's id.</summary>
    public string? ToolCallId { get; init; }

    /// <summary>Tool name accumulated so far for <see cref="ChatStreamEventKind.ToolCallDelta"/>.</summary>
    public string? ToolName { get; init; }

    /// <summary>Argument text fragment carried by this <see cref="ChatStreamEventKind.ToolCallDelta"/> event.</summary>
    public string? ToolArgumentsDelta { get; init; }

    /// <summary>Prompt-processing progress carried by a <see cref="ChatStreamEventKind.PromptProgress"/> event.</summary>
    public PromptProgressInfo? PromptProgress { get; init; }

    public string? FinishReason { get; init; }

    public int? PromptTokens { get; init; }

    public int? CompletionTokens { get; init; }
    /// <summary>Provider-reported time spent generating output, when available.</summary>
    public TimeSpan? GenerationDuration { get; init; }
    /// <summary>Provider-reported time spent evaluating the prompt, when available.</summary>
    public TimeSpan? PromptDuration { get; init; }

    /// <summary>Target provider id for <see cref="ChatStreamEventKind.ModelSwitched"/>.</summary>
    public string? ProviderId { get; init; }

    /// <summary>Target model id for <see cref="ChatStreamEventKind.ModelSwitched"/>.</summary>
    public string? ModelId { get; init; }

    /// <summary>Human-readable target model label for <see cref="ChatStreamEventKind.ModelSwitched"/>.</summary>
    public string? ModelDisplayName { get; init; }

    /// <summary>Why the previous model failed, for <see cref="ChatStreamEventKind.ModelSwitched"/>.</summary>
    public string? SwitchReason { get; init; }

    /// <summary>Context capacity of the target model, when known, for <see cref="ChatStreamEventKind.ModelSwitched"/>.</summary>
    public int? ContextWindowTokens { get; init; }

    public static ChatStreamEvent Delta(string text) => new()
    {
        Kind = ChatStreamEventKind.TextDelta,
        TextDelta = text,
    };

    public static ChatStreamEvent Reasoning(string text) => new()
    {
        Kind = ChatStreamEventKind.ReasoningDelta,
        ReasoningDelta = text,
    };

    /// <summary>Creates an incremental progress event for a tool call that is still being generated.</summary>
    public static ChatStreamEvent ToolCallDelta(string toolCallId, string toolName, string argumentsFragment) => new()
    {
        Kind = ChatStreamEventKind.ToolCallDelta,
        ToolCallId = toolCallId,
        ToolName = toolName,
        ToolArgumentsDelta = argumentsFragment,
    };

    public static ChatStreamEvent ForToolCall(ToolCall toolCall)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        return new ChatStreamEvent
        {
            Kind = ChatStreamEventKind.ToolCall,
            ToolCall = toolCall,
        };
    }

    public static ChatStreamEvent ForPromptProgress(
        int totalTokens,
        int cachedTokens,
        int processedTokens,
        TimeSpan elapsed,
        bool isEstimated = false) => new()
    {
        Kind = ChatStreamEventKind.PromptProgress,
        PromptProgress = new PromptProgressInfo
        {
            TotalTokens = totalTokens,
            CachedTokens = cachedTokens,
            ProcessedTokens = processedTokens,
            Elapsed = elapsed,
            IsEstimated = isEstimated,
        },
    };

    public static ChatStreamEvent ForModelSwitch(
        string providerId,
        string modelId,
        string? modelDisplayName = null,
        string? reason = null,
        int? contextWindowTokens = null) => new()
    {
        Kind = ChatStreamEventKind.ModelSwitched,
        ProviderId = providerId,
        ModelId = modelId,
        ModelDisplayName = modelDisplayName,
        SwitchReason = reason,
        ContextWindowTokens = contextWindowTokens,
    };

    public static ChatStreamEvent Completed(
        string? finishReason = null,
        int? promptTokens = null,
        int? completionTokens = null,
        TimeSpan? generationDuration = null,
        TimeSpan? promptDuration = null) => new()
    {
        Kind = ChatStreamEventKind.Completed,
        FinishReason = finishReason,
        PromptTokens = promptTokens,
        CompletionTokens = completionTokens,
        GenerationDuration = generationDuration,
        PromptDuration = promptDuration,
    };
}
