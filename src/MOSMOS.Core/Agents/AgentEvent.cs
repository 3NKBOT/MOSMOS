using MOSMOS.Models;

namespace MOSMOS.Core.Agents;

public enum AgentEventKind
{
    TaskStarted,
    ProjectPlanUpdated,
    SubagentProgress,
    StateChanged,
    IterationStarted,
    ModelRequestStarted,
    /// <summary>The previous model was unavailable, so the run switched to another available model.</summary>
    ModelSwitched,
    /// <summary>The model is still processing the prompt (prefill); <see cref="AgentEvent.PromptProgress"/> has the snapshot.</summary>
    PromptProgress,
    ContextCompacted,
    HookTriggered,
    SteeringApplied,
    TextDelta,
    ReasoningDelta,
    ModelResponseReceived,
    /// <summary>The model is still generating a tool call; <see cref="AgentEvent.ToolArguments"/> holds the latest fragment.</summary>
    ToolCallStreaming,
    ToolCallRequested,
    ToolCallRejected,
    ToolExecutionStarted,
    ToolExecutionCompleted,
    ToolExecutionFailed,
    ToolOutput,
    ContinuationRequested,
    ChangesVerified,
    ChangeVerificationFailed,
    TaskCompleted,
    TaskFailed,
    TaskCancelled,
    MaxIterationsReached,
}

/// <summary>Structured progress event published by the agent as a task runs.</summary>
public sealed record AgentEvent
{
    public required AgentEventKind Kind { get; init; }

    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>1-based iteration (model call) the event belongs to; 0 for task-level events.</summary>
    public int Iteration { get; init; }

    public string? Text { get; init; }

    public string? ToolCallId { get; init; }

    public string? ToolName { get; init; }

    public string? ToolArguments { get; init; }

    public ToolResult? ToolResult { get; init; }

    public TimeSpan? Elapsed { get; init; }

    /// <summary>Prompt-processing snapshot for <see cref="AgentEventKind.PromptProgress"/> events.</summary>
    public PromptProgressInfo? PromptProgress { get; init; }

    public int? PromptTokens { get; init; }
    public int? CompletionTokens { get; init; }
    public TimeSpan? GenerationDuration { get; init; }

    /// <summary>Provider id now used by the run after a <see cref="AgentEventKind.ModelSwitched"/> event.</summary>
    public string? ProviderId { get; init; }

    /// <summary>Model id now used by the run after a <see cref="AgentEventKind.ModelSwitched"/> event.</summary>
    public string? ModelId { get; init; }

    /// <summary>Display label of the model now used after a <see cref="AgentEventKind.ModelSwitched"/> event.</summary>
    public string? ModelDisplayName { get; init; }

    /// <summary>Context capacity of the new model, when known, after a <see cref="AgentEventKind.ModelSwitched"/> event.</summary>
    public int? ContextWindowTokens { get; init; }

    public string? Error { get; init; }

    public string? FinalResponse { get; init; }

    public string? FinishReason { get; init; }

    public AgentState? State { get; init; }

    /// <summary>True for events that report a failure or an incomplete stop.</summary>
    public bool IsError { get; init; }
}
