using System.Text;
using MOSMOS.Core.Agents;

namespace MOSMOS.Desktop.ViewModels;

/// <summary>
/// Merges adjacent streaming text or reasoning deltas from one UI dispatch batch so the chat view updates at a
/// readable frame rate instead of re-rendering once per model token. Event order is preserved: non-delta events and
/// deltas from different iterations are never merged across each other.
/// </summary>
internal static class AgentEventCoalescer
{
    private const int MaxMergedTextLength = 16_384;

    public static IReadOnlyList<AgentEvent> Coalesce(IReadOnlyList<AgentEvent> batch)
    {
        if (batch.Count <= 1)
        {
            return batch;
        }

        var result = new List<AgentEvent>(batch.Count);
        AgentEvent? pending = null;
        StringBuilder? pendingText = null;

        void Flush()
        {
            if (pending is null)
            {
                return;
            }

            result.Add(pending with { Text = pendingText!.ToString() });
            pending = null;
            pendingText = null;
        }

        foreach (var item in batch)
        {
            if (IsMergeableDelta(item))
            {
                if (pending is not null
                    && pending.Kind == item.Kind
                    && pending.Iteration == item.Iteration
                    && pendingText!.Length + item.Text!.Length <= MaxMergedTextLength)
                {
                    pendingText.Append(item.Text);
                    pending = item;
                    continue;
                }

                Flush();
                pending = item;
                pendingText = new StringBuilder(item.Text);
                continue;
            }

            Flush();
            result.Add(item);
        }

        Flush();
        return result;
    }

    private static bool IsMergeableDelta(AgentEvent item) =>
        item.Kind is AgentEventKind.TextDelta or AgentEventKind.ReasoningDelta
        && !string.IsNullOrEmpty(item.Text);
}
