using MOSMOS.Models;

namespace MOSMOS.Core.Agents;

/// <summary>Defaults and hard limits for agent execution.</summary>
public static class AgentDefaults
{
    public const int DefaultMaxIterations = AppSettingsDefaults.DefaultAgentMaxIterations;

    public const int MaximumMaxIterations = AppSettingsDefaults.MaximumAgentMaxIterations;

    public const int DefaultMaxToolResultCharacters = 12_000;

    public const int DefaultMaxToolOutputCharacters = 12_000;

    /// <summary>
    /// Wall-clock safety limit applied when <see cref="AgentExecutionContext.MaxIterations"/> is unlimited (0) and the
    /// caller did not supply an explicit <see cref="AgentExecutionContext.TaskTimeout"/>. Without it an unlimited run
    /// could loop forever on a retrying or continuously continuing model.
    /// </summary>
    public static readonly TimeSpan UnlimitedIterationsSafetyTimeout = TimeSpan.FromHours(2);
}

/// <summary>A user task for the agent, including the model selection and optional prior chat turns.</summary>
public sealed record AgentTask
{
    public string TaskId { get; init; } = Guid.NewGuid().ToString("N");

    public required string UserRequest { get; init; }

    public required string ProviderId { get; init; }

    public required string ModelId { get; init; }

    /// <summary>Optional user-configured system prompt. Agent rules are layered on top by the planner.</summary>
    public string? SystemPrompt { get; init; }

    /// <summary>Retrieved project information supplied by the host for this run.</summary>
    public string? ProjectContext { get; init; }

    /// <summary>Repository guidance loaded from AGENTS.md or CLAUDE.md files in the workspace.</summary>
    public string? RepositoryInstructions { get; init; }

    public double? Temperature { get; init; }

    /// <summary>Images attached to the current user request.</summary>
    public IReadOnlyList<ImageAttachment> Images { get; init; } = [];

    /// <summary>Earlier chat turns that give the task context. System messages are ignored; the planner owns the system prompt.</summary>
    public IReadOnlyList<ChatMessage> History { get; init; } = [];

    /// <summary>User-selected skills whose instructions are layered into the planner's system prompt for this task.</summary>
    public IReadOnlyList<Skill> Skills { get; init; } = [];
}
