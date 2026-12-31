using System.Collections.Concurrent;
using MOSMOS.Models;

namespace MOSMOS.Core.Agents;

/// <summary>
/// Mutable state for one agent run: limits, the authorized workspace, and the conversation and tool-call record the
/// loop builds up. One context belongs to exactly one run; the loop clears and repopulates <see cref="Messages"/> and
/// <see cref="ToolInvocations"/> at the start.
/// </summary>
public sealed class AgentExecutionContext
{
    public required string TaskId { get; init; }

    public string? SessionId { get; init; }

    /// <summary>Run available .NET build and test tools after file edits before completing.</summary>
    public bool AutoVerifyBuildAndTests { get; init; }

    /// <summary>Restrict the run to read-only inspection and planning tools; edits, deletion, and commands are rejected.</summary>
    public bool PlanOnly { get; init; }

    /// <summary>
    /// Run without a project workspace. <see cref="WorkspaceRoot"/> is an internal scratch directory; file, web,
    /// desktop, command, and task-plan tools are available (file tools get full file access when
    /// <see cref="AllowOutsideWorkspace"/> is set). Build, test, memory, and code-navigation tools stay unavailable.
    /// </summary>
    public bool GeneralChat { get; init; }

    /// <summary>
    /// Allow file tools to address absolute paths outside <see cref="WorkspaceRoot"/>. Enabled for general chat full
    /// file access; constraints such as plan/read-only mode, protected paths, and deny rules still apply.
    /// </summary>
    public bool AllowOutsideWorkspace { get; init; }

    /// <summary>Absolute path of the authorized workspace. By default tools may only read inside this directory tree.</summary>
    public required string WorkspaceRoot { get; init; }

    /// <summary>Maximum number of model requests in one run.</summary>
    public int MaxIterations { get; init; } = AgentDefaults.DefaultMaxIterations;

    /// <summary>
    /// Optional cumulative token budget for the whole run: prompt plus completion tokens reported by completed model
    /// responses. Once the accumulated total reaches this value, no further model request is started and the run fails.
    /// Null means no token budget. A final answer that arrives within budget still completes.
    /// </summary>
    public int? MaxTotalTokens { get; init; }

    /// <summary>Configured model context capacity, or null to use the conservative default.</summary>
    public int? ContextWindowTokens { get; init; }

    /// <summary>
    /// Ordered fallback models the run may switch to when the selected model/provider is unavailable. Already
    /// filtered by the host for provider availability and required capabilities (for example vision for images).
    /// </summary>
    public IReadOnlyList<ModelDescriptor> FallbackModels { get; init; } = [];

    /// <summary>Optional wall-clock limit for the whole task. Null means no task-level limit beyond provider timeouts.</summary>
    public TimeSpan? TaskTimeout { get; init; }

    /// <summary>Maximum characters of a tool result sent back to the model before truncation.</summary>
    public int MaxToolResultCharacters { get; init; } = AgentDefaults.DefaultMaxToolResultCharacters;

    /// <summary>Upper bound passed to tools for a single tool output.</summary>
    public int MaxToolOutputCharacters { get; init; } = AgentDefaults.DefaultMaxToolOutputCharacters;

    /// <summary>
    /// Approval callback for destructive tools (file deletion). When null, destructive operations are denied.
    /// </summary>
    public Func<ToolApprovalRequest, CancellationToken, Task<ToolApprovalDecision>>? ApprovalHandler { get; init; }

    /// <summary>Callback that shows an ask_user question to the user. When null, the tool reports that no user is available.</summary>
    public Func<AskUserRequest, CancellationToken, Task<AskUserAnswer>>? UserQuestionHandler { get; init; }

    /// <summary>Permission rules, read-only mode, workspace trust, and command lists forwarded to every tool call.</summary>
    public ToolPermissionPolicy? PermissionPolicy { get; set; }

    /// <summary>Percent of the context window at which automatic compaction starts; null uses the default.</summary>
    public int? CompactionTriggerPercent { get; init; }

    /// <summary>Percent of the context window compaction aims to shrink to; null uses the default.</summary>
    public int? CompactionTargetPercent { get; init; }

    /// <summary>Replace oversized old tool results with short stubs before summarizing.</summary>
    public bool CompactionMicrocompactEnabled { get; init; } = true;

    /// <summary>Allow the model (or the configured utility model) to write compaction handoff summaries.</summary>
    public bool CompactionModelSummaries { get; init; } = true;

    /// <summary>Optional provider id for compaction summaries; null uses the task provider.</summary>
    public string? CompactionProviderId { get; init; }

    /// <summary>Optional model id for compaction summaries; null uses the task model.</summary>
    public string? CompactionModelId { get; init; }

    /// <summary>Lifecycle hook runner for this run (SessionStart, PreToolUse, PostToolUse, PreCompact, Stop).</summary>
    public AgentHookRunner? Hooks { get; init; }

    /// <summary>
    /// Optional C# diagnostics callback invoked after successful edits. Receives the edited path as written by the
    /// model and returns a short diagnostics report, or null when there is nothing to report.
    /// </summary>
    public Func<string, CancellationToken, Task<string?>>? PostEditDiagnostics { get; init; }

    /// <summary>Tool-name patterns hidden from the model and rejected if called (for example "mcp_*").</summary>
    public IReadOnlyList<string>? DisabledTools { get; init; }

    /// <summary>Optional callback that returns a cancellation token scoped to the current command execution.</summary>
    public Func<CancellationToken>? AcquireCommandCancellationToken { get; init; }

    /// <summary>Offer only the small lite-profile tool set and run tool calls one at a time for small local models.</summary>
    public bool LiteMode { get; init; }

    /// <summary>Tool names offered to the model in this run; set by the loop before the planner writes the prompt.</summary>
    internal HashSet<string>? AvailableToolNames { get; set; }

    private bool? _workspaceHasDotNetProject;
    private string? _uniqueDotNetTarget;
    private bool _uniqueDotNetTargetResolved;

    /// <summary>True when the workspace has a .NET solution or project within two folders of the root.</summary>
    internal bool WorkspaceHasDotNetProject => _workspaceHasDotNetProject ??= DotNetWorkspace.HasDotNetProject(WorkspaceRoot);

    /// <summary>The single .NET build target when the workspace has exactly one, otherwise null.</summary>
    internal string? UniqueDotNetTarget
    {
        get
        {
            if (!_uniqueDotNetTargetResolved)
            {
                _uniqueDotNetTarget = DotNetWorkspace.FindUniqueTarget(WorkspaceRoot);
                _uniqueDotNetTargetResolved = true;
            }

            return _uniqueDotNetTarget;
        }
    }

    /// <summary>Full provider-neutral conversation built by the loop, including system, tool, and nudge messages.</summary>
    public List<ChatMessage> Messages { get; } = [];

    /// <summary>Every tool call the loop considered (including rejected calls), in execution order.</summary>
    public List<ToolInvocationRecord> ToolInvocations { get; } = [];

    public AgentState State { get; internal set; } = AgentState.Created;

    /// <summary>Number of model requests started during the run.</summary>
    public int IterationsCompleted { get; internal set; }

    private readonly ConcurrentQueue<string> _steeringMessages = new();

    /// <summary>Queues a short user message to be injected before the next model request of this run.</summary>
    public bool EnqueueSteering(string? message)
    {
        var trimmed = message?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return false;
        }

        _steeringMessages.Enqueue(trimmed);
        return true;
    }

    /// <summary>Number of queued steering messages not yet applied to the conversation.</summary>
    public int PendingSteeringCount => _steeringMessages.Count;

    public bool TryDequeueSteering(out string message) => _steeringMessages.TryDequeue(out message!);

    public ToolExecutionContext ToToolContext() => new()
    {
        WorkspaceRoot = WorkspaceRoot,
        AllowOutsideWorkspace = AllowOutsideWorkspace,
        MaxOutputCharacters = MaxToolOutputCharacters,
        TaskId = TaskId,
        SessionId = SessionId,
        ApprovalHandler = ApprovalHandler,
        UserQuestionHandler = UserQuestionHandler,
        PermissionPolicy = PermissionPolicy,
        AcquireCommandCancellationToken = AcquireCommandCancellationToken,
    };
}
