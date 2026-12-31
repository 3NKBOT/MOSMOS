using MOSMOS.Models;
using Microsoft.Extensions.Logging;

namespace MOSMOS.Core.Agents;

/// <summary>
/// Public agent entry point. Validates the task and workspace boundary before any model call, publishes the task-start
/// event, delegates iteration handling to <see cref="AgentExecutionLoop"/>, and guarantees that unexpected failures
/// are turned into structured events and results rather than escaping into the UI.
/// </summary>
public sealed class AgentOrchestrator : IAgent
{
    private readonly AgentExecutionLoop _loop;
    private readonly ILogger<AgentOrchestrator> _logger;

    public AgentOrchestrator(AgentExecutionLoop loop, ILogger<AgentOrchestrator> logger)
    {
        _loop = loop ?? throw new ArgumentNullException(nameof(loop));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<AgentRunResult> RunAsync(
        AgentTask task,
        AgentExecutionContext context,
        IProgress<AgentEvent>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(context);

        var validationError = Validate(task, context);
        if (validationError is not null)
        {
            _logger.LogWarning("Agent task {TaskId} was rejected before starting: {Error}", task.TaskId, validationError);
            Emit(progress, new AgentEvent
            {
                Kind = AgentEventKind.TaskFailed,
                Iteration = 0,
                Text = validationError,
                Error = validationError,
                IsError = true,
            });
            return AgentRunResult.Failed(task.TaskId, AgentState.Failed, validationError, 0, 0);
        }

        Emit(progress, new AgentEvent
        {
            Kind = AgentEventKind.TaskStarted,
            Iteration = 0,
            Text = task.UserRequest,
        });
        _logger.LogInformation(
            "Agent task {TaskId} started with model {ProviderId}/{ModelId}, workspace {WorkspaceRoot}, max iterations {MaxIterations}.",
            task.TaskId,
            task.ProviderId,
            task.ModelId,
            context.WorkspaceRoot,
            context.MaxIterations);

        try
        {
            return await _loop.RunAsync(task, context, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Agent task {TaskId} was cancelled.", task.TaskId);
            context.State = AgentState.Cancelled;
            Emit(progress, new AgentEvent
            {
                Kind = AgentEventKind.TaskCancelled,
                Text = "Task cancelled.",
                Error = "The task was cancelled.",
            });
            return AgentRunResult.Cancelled(task.TaskId, context.IterationsCompleted, 0);
        }
        catch (Exception ex)
        {
            var error = $"Agent execution failed: {ex.Message}";
            _logger.LogError(ex, "Agent task {TaskId} failed unexpectedly.", task.TaskId);
            context.State = AgentState.Failed;
            Emit(progress, new AgentEvent
            {
                Kind = AgentEventKind.TaskFailed,
                Iteration = context.IterationsCompleted,
                Text = error,
                Error = error,
                IsError = true,
            });
            return AgentRunResult.Failed(
                task.TaskId,
                AgentState.Failed,
                error,
                context.IterationsCompleted,
                0,
                context.Messages.LastOrDefault(message => message.Role == ChatRole.Assistant)?.Content);
        }
    }

    private static string? Validate(AgentTask task, AgentExecutionContext context)
    {
        if (string.IsNullOrWhiteSpace(task.UserRequest))
        {
            return "The agent task needs a non-empty user request.";
        }

        if (string.IsNullOrWhiteSpace(task.ProviderId))
        {
            return "The agent task needs a provider id.";
        }

        if (string.IsNullOrWhiteSpace(task.ModelId))
        {
            return "The agent task needs a model id.";
        }

        if (string.IsNullOrWhiteSpace(context.TaskId))
        {
            return "The agent execution context needs a task id.";
        }

        if (string.IsNullOrWhiteSpace(context.WorkspaceRoot) || !Path.IsPathFullyQualified(context.WorkspaceRoot))
        {
            return "The authorized workspace root must be an absolute path.";
        }

        if (!Directory.Exists(context.WorkspaceRoot))
        {
            return $"The authorized workspace folder does not exist: {context.WorkspaceRoot}";
        }

        if (context.MaxIterations < 0 || context.MaxIterations > AgentDefaults.MaximumMaxIterations)
        {
            return $"MaxIterations must be 0 (unlimited) or between 1 and {AgentDefaults.MaximumMaxIterations}.";
        }

        if (context.TaskTimeout is { } timeout && timeout <= TimeSpan.Zero)
        {
            return "TaskTimeout must be greater than zero when specified.";
        }

        if (context.MaxTotalTokens is <= 0)
        {
            return "MaxTotalTokens must be greater than zero when specified.";
        }

        if (context.MaxToolResultCharacters < 1)
        {
            return "MaxToolResultCharacters must be greater than zero.";
        }

        if (context.MaxToolOutputCharacters < 1)
        {
            return "MaxToolOutputCharacters must be greater than zero.";
        }

        return null;
    }

    private static void Emit(IProgress<AgentEvent>? progress, AgentEvent agentEvent) => progress?.Report(agentEvent);
}
