using MOSMOS.Models;

namespace MOSMOS.Core.Agents;

/// <summary>Audit record for one tool call the agent considered, whether it ran or was rejected.</summary>
public sealed record ToolInvocationRecord
{
    public required string ToolCallId { get; init; }

    public required string ToolName { get; init; }

    public required string ArgumentsJson { get; init; }

    public required ToolResult Result { get; init; }

    public TimeSpan Elapsed { get; init; }

    public int Iteration { get; init; }

    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
}
