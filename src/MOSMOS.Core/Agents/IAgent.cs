namespace MOSMOS.Core.Agents;

/// <summary>Agent entry point used by the UI. Independent of WPF and of any provider-specific implementation.</summary>
public interface IAgent
{
    Task<AgentRunResult> RunAsync(
        AgentTask task,
        AgentExecutionContext context,
        IProgress<AgentEvent>? progress = null,
        CancellationToken cancellationToken = default);
}
