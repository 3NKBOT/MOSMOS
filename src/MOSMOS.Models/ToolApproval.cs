namespace MOSMOS.Models;

/// <summary>
/// A request for explicit user approval before a destructive tool operation (currently file deletion).
/// The agent loop forwards these requests to the UI through <see cref="ToolExecutionContext.ApprovalHandler"/>.
/// </summary>
public sealed record ToolApprovalRequest
{
    public required string ToolName { get; init; }

    /// <summary>Short verb for the operation, for example <c>Delete file</c>.</summary>
    public required string Operation { get; init; }

    /// <summary>Workspace-relative path the operation targets.</summary>
    public required string Path { get; init; }

    /// <summary>Human-readable details shown in the approval prompt (size, reason, consequences).</summary>
    public string Details { get; init; } = string.Empty;

    /// <summary>Full command line when the request is for run_command; used for "always allow this command".</summary>
    public string CommandLine { get; init; } = string.Empty;
}

/// <summary>Outcome of an approval request. Deletion is denied unless this explicitly approves it.</summary>
public sealed record ToolApprovalDecision(bool Approved, string? Reason = null)
{
    public static ToolApprovalDecision Allow { get; } = new(true);

    public static ToolApprovalDecision Deny(string? reason = null) => new(false, reason);
}
