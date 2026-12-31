namespace MOSMOS.Core.Agents;

/// <summary>Outcome of an agent task. Only <see cref="AgentState.Completed"/> means the task produced a final answer.</summary>
public sealed record AgentRunResult
{
    public required string TaskId { get; init; }

    public required AgentState FinalState { get; init; }

    /// <summary>The final assistant answer when the task completed. May hold partial text for non-completed runs.</summary>
    public string? FinalResponse { get; init; }

    public string? Error { get; init; }

    /// <summary>Number of model requests made (or attempted when cancelled mid-request).</summary>
    public int Iterations { get; init; }

    /// <summary>Number of tool calls that passed validation and were dispatched (successful or not).</summary>
    public int ToolCallsExecuted { get; init; }

    public bool Succeeded => FinalState == AgentState.Completed;

    public static AgentRunResult Completed(string taskId, string finalResponse, int iterations, int toolCallsExecuted) => new()
    {
        TaskId = taskId,
        FinalState = AgentState.Completed,
        FinalResponse = finalResponse,
        Iterations = iterations,
        ToolCallsExecuted = toolCallsExecuted,
    };

    public static AgentRunResult Failed(string taskId, AgentState finalState, string error, int iterations, int toolCallsExecuted, string? partialText = null) => new()
    {
        TaskId = taskId,
        FinalState = finalState,
        Error = error,
        FinalResponse = partialText,
        Iterations = iterations,
        ToolCallsExecuted = toolCallsExecuted,
    };

    public static AgentRunResult Cancelled(string taskId, int iterations, int toolCallsExecuted, string? partialText = null) => new()
    {
        TaskId = taskId,
        FinalState = AgentState.Cancelled,
        FinalResponse = partialText,
        Iterations = iterations,
        ToolCallsExecuted = toolCallsExecuted,
    };
}
