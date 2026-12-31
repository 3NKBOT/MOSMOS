using System.Diagnostics;
using System.Runtime.CompilerServices;
using MOSMOS.Models;

namespace MOSMOS.Core.Agents;

/// <summary>
/// Bridges providers that report prompt-processing progress (such as llama.cpp with <c>return_progress</c>) and
/// providers that stay silent until the first token (such as Ollama). Before the provider produces its first event,
/// this wrapper publishes estimated progress snapshots on a short interval using the estimated prompt size and a
/// prompt-evaluation rate measured from earlier requests. As soon as the provider yields any event, the estimates stop
/// for that request: real progress events then carry the status on their own.
/// </summary>
public static class PromptProgressEstimator
{
    /// <summary>Fallback prompt-evaluation speed used before a provider/model has reported its own.</summary>
    public const double DefaultPromptTokensPerSecond = 60.0;

    /// <summary>How often estimated progress is refreshed while the provider is silent.</summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Wraps <paramref name="source"/> and yields <see cref="ChatStreamEventKind.PromptProgress"/> events marked as
    /// estimated while waiting for its first event. The wrapper never changes or delays events from the provider.
    /// </summary>
    public static async IAsyncEnumerable<ChatStreamEvent> WithEstimatedProgressAsync(
        IAsyncEnumerable<ChatStreamEvent> source,
        int estimatedPromptTokens,
        double promptTokensPerSecond,
        TimeSpan? interval = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        var tick = interval is { } requested && requested > TimeSpan.Zero ? requested : DefaultInterval;
        var rate = promptTokensPerSecond is > 0 and <= 100_000 ? promptTokensPerSecond : DefaultPromptTokensPerSecond;
        var estimate = estimatedPromptTokens > 0;
        var started = Stopwatch.StartNew();

        // The source gets a linked token so an early stop (consumer break or cancellation) can end a pending read
        // before the enumerator is disposed; concurrent MoveNext and Dispose are not safe on provider iterators.
        using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using var enumerator = source.GetAsyncEnumerator(streamCts.Token);
        var moveNext = enumerator.MoveNextAsync().AsTask();
        try
        {
            // Estimate only until the provider's first event arrives. A provider that reports real prompt progress
            // sends one right away, so estimates stop before generation begins.
            while (estimate && !moveNext.IsCompleted)
            {
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var delay = Task.Delay(tick, waitCts.Token);
                var winner = await Task.WhenAny(moveNext, delay).ConfigureAwait(false);
                if (winner == moveNext)
                {
                    waitCts.Cancel();
                    break;
                }

                cancellationToken.ThrowIfCancellationRequested();
                var elapsed = started.Elapsed;
                var processed = (int)Math.Min(estimatedPromptTokens, Math.Floor(elapsed.TotalSeconds * rate));
                if (processed <= 0)
                {
                    continue;
                }

                yield return ChatStreamEvent.ForPromptProgress(
                    estimatedPromptTokens,
                    cachedTokens: 0,
                    processedTokens: processed,
                    elapsed,
                    isEstimated: true);
            }

            var hasNext = await moveNext.ConfigureAwait(false);
            if (!hasNext)
            {
                yield break;
            }

            yield return enumerator.Current;
            if (enumerator.Current.Kind == ChatStreamEventKind.Completed)
            {
                yield break;
            }

            moveNext = enumerator.MoveNextAsync().AsTask();
            while (await moveNext.ConfigureAwait(false))
            {
                var current = enumerator.Current;
                yield return current;
                if (current.Kind == ChatStreamEventKind.Completed)
                {
                    yield break;
                }

                moveNext = enumerator.MoveNextAsync().AsTask();
            }
        }
        finally
        {
            if (!moveNext.IsCompleted)
            {
                // Stop an in-flight provider read (for example the user cancelled during prompt processing) and let it
                // finish before the enumerator is disposed. Failures here are expected and belong to the abandoned read.
                streamCts.Cancel();
                try
                {
                    await moveNext.ConfigureAwait(false);
                }
                catch
                {
                    // The abandoned MoveNext reported the cancellation/disposal; nothing left to surface.
                }
            }
        }
    }
}
