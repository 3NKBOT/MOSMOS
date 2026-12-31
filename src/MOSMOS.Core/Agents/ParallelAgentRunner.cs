namespace MOSMOS.Core.Agents;

public sealed record ParallelAgentWorkItem(AgentTask Task, AgentExecutionContext Context)
{
    public IProgress<AgentEvent>? Progress { get; init; }
}

/// <summary>
/// Executes multiple independent agent tasks concurrently with bounded parallelism.
/// </summary>
public sealed class ParallelAgentRunner(IAgent agent)
{
    public async Task<IReadOnlyList<AgentRunResult>> RunAllAsync(
        IReadOnlyList<ParallelAgentWorkItem> items,
        int maxConcurrency = 4,
        IProgress<AgentEvent>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
        {
            return [];
        }

        var boundedConcurrency = Math.Clamp(maxConcurrency, 1, 16);
        using var semaphore = new SemaphoreSlim(boundedConcurrency, boundedConcurrency);
        var results = new AgentRunResult[items.Count];

        var tasks = items.Select(async (item, index) =>
        {
            await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                results[index] = await agent.RunAsync(item.Task, item.Context, item.Progress ?? progress, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return results;
    }
}
