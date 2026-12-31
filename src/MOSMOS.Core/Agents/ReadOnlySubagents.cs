using MOSMOS.Core.Abstractions;
using MOSMOS.Models;
using Microsoft.Extensions.Logging;

namespace MOSMOS.Core.Agents;

public sealed record SubagentAssignment(string Role, string Task);
public sealed record SubagentOutcome(string Role, bool Succeeded, string Summary);

/// <summary>Restricts child runs to workspace inspection and code navigation.</summary>
public sealed class ReadOnlyToolDispatcher(IToolDispatcher inner) : IToolDispatcher
{
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "list_files", "read_file", "search_files", "get_file_info", "get_project_structure",
        "find_definition", "find_references", "read_symbol", "code_diagnostics",
    };

    public IReadOnlyList<ToolDefinition> GetTools() => inner.GetTools().Where(t => Allowed.Contains(t.Name)).ToArray();

    public ToolCallValidation Validate(ToolCall call) => Allowed.Contains(call.Name)
        ? inner.Validate(call)
        : ToolCallValidation.Invalid("read_only", "This subagent can only inspect workspace files.");

    public Task<ToolResult> DispatchAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default) =>
        Allowed.Contains(call.Name)
            ? inner.DispatchAsync(call, context, cancellationToken)
            : Task.FromResult(ToolResult.Fail("read_only", "This subagent can only inspect workspace files."));
}

public sealed class ReadOnlySubagentCoordinator(IChatService chat, IToolDispatcher dispatcher, ILoggerFactory loggers)
{
    public async Task<IReadOnlyList<SubagentOutcome>> RunAsync(
        IReadOnlyList<SubagentAssignment> assignments, ToolExecutionContext parent,
        int maxConcurrency, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(assignments);
        if (assignments.Count is < 1 or > 3) throw new ArgumentOutOfRangeException(nameof(assignments));
        if (string.IsNullOrWhiteSpace(parent.ProviderId) || string.IsNullOrWhiteSpace(parent.ModelId))
            throw new ArgumentException("A parent model is required.", nameof(parent));
        if (assignments.Any(a => a.Role is not ("explorer" or "reviewer") || string.IsNullOrWhiteSpace(a.Task)))
            throw new ArgumentException("Each assignment needs an explorer or reviewer role and a task.", nameof(assignments));

        var loop = new AgentExecutionLoop(chat, new ReadOnlyToolDispatcher(dispatcher), new DefaultAgentPlanner(),
            loggers.CreateLogger<AgentExecutionLoop>());
        var runner = new ParallelAgentRunner(new AgentOrchestrator(loop, loggers.CreateLogger<AgentOrchestrator>()));
        var items = assignments.Select((assignment, index) =>
        {
            var id = Guid.NewGuid().ToString("N");
            var label = $"{assignment.Role} {index + 1}";
            var role = assignment.Role == "explorer"
                ? "Explore the requested code and report relevant files, symbols and evidence."
                : "Review the requested code for correctness and report actionable findings with file locations.";
            var task = new AgentTask
            {
                TaskId = id, UserRequest = assignment.Task, ProviderId = parent.ProviderId,
                ModelId = parent.ModelId, Temperature = parent.Temperature,
                SystemPrompt = $"You are the {label} read-only subagent. {role} " +
                    "Use only the provided inspection tools. Do not modify files, delegate, or run builds. " +
                    "Return a concise summary with file paths and line numbers.",
            };
            var context = new AgentExecutionContext
            {
                TaskId = id, WorkspaceRoot = parent.WorkspaceRoot, MaxIterations = 8,
                MaxToolResultCharacters = 6000, MaxToolOutputCharacters = 6000,
                PermissionPolicy = parent.PermissionPolicy is { } policy ? policy with { ReadOnly = true } : null,
            };
            return new ParallelAgentWorkItem(task, context)
            {
                Progress = new InlineProgress(e =>
                {
                    var detail = e.Kind switch
                    {
                        AgentEventKind.IterationStarted => $"iteration {e.Iteration}",
                        AgentEventKind.ToolExecutionStarted => $"reading with {e.ToolName}",
                        AgentEventKind.TaskCompleted => "completed",
                        AgentEventKind.TaskFailed => "failed",
                        AgentEventKind.TaskCancelled => "cancelled",
                        _ => null,
                    };
                    if (detail is not null) parent.ReportSubagentProgress?.Invoke($"{label} · {detail}");
                }),
            };
        }).ToArray();
        var results = await runner.RunAllAsync(items, Math.Clamp(maxConcurrency, 1, 3), cancellationToken: token)
            .ConfigureAwait(false);
        return results.Select((result, i) => new SubagentOutcome(assignments[i].Role, result.Succeeded,
            Clip(result.Succeeded ? result.FinalResponse ?? "" : result.Error ?? result.FinalResponse ?? "Stopped."))).ToArray();
    }

    private static string Clip(string text) => text.Length <= 3000 ? text : text[..3000] + "…";

    private sealed class InlineProgress(Action<AgentEvent> report) : IProgress<AgentEvent>
    {
        public void Report(AgentEvent value) => report(value);
    }
}
