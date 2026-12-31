namespace MOSMOS.Models;

/// <summary>Authorization and limits passed to every tool execution.</summary>
public sealed record ToolExecutionContext
{
    /// <summary>Absolute path of the workspace root. By default this is the only directory tree tools may access.</summary>
    public required string WorkspaceRoot { get; init; }

    /// <summary>
    /// When true, file tools may also address absolute paths outside <see cref="WorkspaceRoot"/> (general chat full
    /// file access). Traversal segments, reserved device names, alternate data streams, and reparse points are still
    /// rejected, and tool permission policy (read-only mode, protected paths, deny rules) still applies.
    /// </summary>
    public bool AllowOutsideWorkspace { get; init; }

    /// <summary>Upper bound for a single tool's textual output. Tools truncate with a visible note when they hit it.</summary>
    public int MaxOutputCharacters { get; init; } = 12_000;

    /// <summary>Id of the agent task that triggered the call, for diagnostics.</summary>
    public string? TaskId { get; init; }

    public string? SessionId { get; init; }

    public string? ProviderId { get; init; }
    public string? ModelId { get; init; }
    public double? Temperature { get; init; }
    public Action<string>? ReportSubagentProgress { get; init; }

    /// <summary>Optional live output line callback for long-running tools such as build, test, and command tools.</summary>
    public Action<string>? ReportOutputProgress { get; init; }

    /// <summary>
    /// Explicit approval callback for destructive operations (file deletion). When null, destructive operations are
    /// denied by default; the caller must opt in to asking the user.
    /// </summary>
    public Func<ToolApprovalRequest, CancellationToken, Task<ToolApprovalDecision>>? ApprovalHandler { get; init; }

    /// <summary>Tool permission rules, read-only mode, workspace trust, and command lists applied before dispatch.</summary>
    public ToolPermissionPolicy? PermissionPolicy { get; init; }

    /// <summary>Result of policy evaluation for this call. An Allow lets self-approving tools skip their own prompt.</summary>
    public ToolPermissionDecision? PermissionDecision { get; init; }

    /// <summary>Callback that shows a question to the user for ask_user. When null, no user is available to answer.</summary>
    public Func<AskUserRequest, CancellationToken, Task<AskUserAnswer>>? UserQuestionHandler { get; init; }

    /// <summary>Optional callback that returns a cancellation token scoped to the current command execution.</summary>
    public Func<CancellationToken>? AcquireCommandCancellationToken { get; init; }
}
