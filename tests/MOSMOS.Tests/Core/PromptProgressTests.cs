using System.Runtime.CompilerServices;
using MOSMOS.Core.Agents;
using MOSMOS.Models;

namespace MOSMOS.Tests.Core;

public sealed class PromptProgressTests
{
    [Fact]
    public void Format_ReportsPercentageAndRemainingSeconds()
    {
        var progress = new PromptProgressInfo
        {
            TotalTokens = 1000,
            ProcessedTokens = 810,
            Elapsed = TimeSpan.FromSeconds(42.6),
        };

        Assert.Equal(81, PromptProgressFormatter.Percent(progress));
        Assert.Equal("81% · 10s left", PromptProgressFormatter.FormatDetail(progress));
        Assert.Equal("Processing prompt 81% · 10s left", PromptProgressFormatter.Format(progress));
    }

    [Fact]
    public void Format_RemovesCachedPrefixFromPercentageAndEta()
    {
        // 400 of the 1000 prompt tokens came from the cache, so only 600 had to be evaluated.
        var progress = new PromptProgressInfo
        {
            TotalTokens = 1000,
            CachedTokens = 400,
            ProcessedTokens = 800,
            Elapsed = TimeSpan.FromSeconds(10),
        };

        Assert.Equal(66, PromptProgressFormatter.Percent(progress));
        Assert.Equal("66% · 5s left", PromptProgressFormatter.FormatDetail(progress));
    }

    [Fact]
    public void Format_NoTimeElapsedYet_ShowsPercentageOnly()
    {
        var progress = new PromptProgressInfo
        {
            TotalTokens = 1000,
            ProcessedTokens = 250,
            Elapsed = TimeSpan.FromMilliseconds(200),
        };

        Assert.Null(PromptProgressFormatter.EstimateRemaining(progress));
        Assert.Equal("Processing prompt 25%", PromptProgressFormatter.Format(progress));
    }

    [Fact]
    public void Format_NoPromptTokens_ShowsZeroPercent()
    {
        var progress = new PromptProgressInfo { TotalTokens = 0, Elapsed = TimeSpan.FromSeconds(5) };

        Assert.Equal(0, PromptProgressFormatter.Percent(progress));
        Assert.Equal("Processing prompt 0%", PromptProgressFormatter.Format(progress));
    }

    [Fact]
    public void Format_ClampsOutOfRangeProviderNumbers()
    {
        var progress = new PromptProgressInfo
        {
            TotalTokens = 1000,
            CachedTokens = 200,
            ProcessedTokens = 5000,
            Elapsed = TimeSpan.FromSeconds(4),
        };

        Assert.Equal(1.0, progress.Fraction);
        Assert.Equal(100, PromptProgressFormatter.Percent(progress));
        Assert.Equal("100% · 0s left", PromptProgressFormatter.FormatDetail(progress));
    }

    [Fact]
    public void Format_Estimate_MarksEtaAsApproximateAndNeverReachesHundredPercent()
    {
        var underway = new PromptProgressInfo
        {
            TotalTokens = 1000,
            ProcessedTokens = 500,
            Elapsed = TimeSpan.FromSeconds(5),
            IsEstimated = true,
        };
        Assert.Equal("Processing prompt 50% · ~5s left", PromptProgressFormatter.Format(underway));

        var pastNominalEnd = new PromptProgressInfo
        {
            TotalTokens = 1000,
            ProcessedTokens = 1000,
            Elapsed = TimeSpan.FromSeconds(20),
            IsEstimated = true,
        };
        Assert.Equal(99, PromptProgressFormatter.Percent(pastNominalEnd));
        Assert.Null(PromptProgressFormatter.EstimateRemaining(pastNominalEnd));
        Assert.Equal("Processing prompt 99%", PromptProgressFormatter.Format(pastNominalEnd));
    }

    [Fact]
    public void Format_Estimate_JustBeforeNominalEnd_DropsEtaInsteadOfClaimingZeroSeconds()
    {
        var progress = new PromptProgressInfo
        {
            TotalTokens = 1000,
            ProcessedTokens = 999,
            Elapsed = TimeSpan.FromSeconds(19.9),
            IsEstimated = true,
        };

        Assert.Equal("Processing prompt 99%", PromptProgressFormatter.Format(progress));
    }

    [Fact]
    public async Task WithEstimatedProgressAsync_EmitsEstimatesBeforeFirstProviderEvent()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async IAsyncEnumerable<ChatStreamEvent> SilentThenText([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await gate.Task.WaitAsync(cancellationToken);
            yield return ChatStreamEvent.Delta("hello");
            await Task.Delay(60, cancellationToken);
            yield return ChatStreamEvent.Delta(" world");
            yield return ChatStreamEvent.Completed("stop");
        }

        await using var enumerator = PromptProgressEstimator
            .WithEstimatedProgressAsync(
                SilentThenText(),
                estimatedPromptTokens: 1000,
                promptTokensPerSecond: 1000,
                interval: TimeSpan.FromMilliseconds(15))
            .GetAsyncEnumerator();

        Assert.True(await enumerator.MoveNextAsync());
        var first = enumerator.Current;
        Assert.Equal(ChatStreamEventKind.PromptProgress, first.Kind);
        Assert.NotNull(first.PromptProgress);
        Assert.True(first.PromptProgress!.IsEstimated);
        Assert.Equal(1000, first.PromptProgress.TotalTokens);
        Assert.InRange(first.PromptProgress.ProcessedTokens, 1, 1000);
        Assert.True(first.PromptProgress.Elapsed > TimeSpan.Zero);

        gate.SetResult();
        var all = new List<ChatStreamEvent> { first };
        while (await enumerator.MoveNextAsync())
        {
            all.Add(enumerator.Current);
        }

        // The wrapper may refresh its estimate a few more times while the provider is still waking up, but once the
        // provider's first event arrives no further estimates are injected into the stream.
        var firstProviderEvent = all.FindIndex(item => item.Kind != ChatStreamEventKind.PromptProgress);
        Assert.True(firstProviderEvent > 0);
        Assert.All(all.Take(firstProviderEvent), item =>
        {
            Assert.Equal(ChatStreamEventKind.PromptProgress, item.Kind);
            Assert.True(item.PromptProgress!.IsEstimated);
        });
        Assert.DoesNotContain(all.Skip(firstProviderEvent), item => item.Kind == ChatStreamEventKind.PromptProgress);
        Assert.Equal(
            ["hello", " world"],
            all.Skip(firstProviderEvent).Where(item => item.Kind == ChatStreamEventKind.TextDelta).Select(item => item.TextDelta ?? string.Empty).ToArray());
        Assert.Equal(ChatStreamEventKind.Completed, all[^1].Kind);
    }

    [Fact]
    public async Task WithEstimatedProgressAsync_PassesThroughEventsWithoutAddingEstimatesWhenProviderIsReady()
    {
        var realProgress = ChatStreamEvent.ForPromptProgress(500, 0, 100, TimeSpan.FromMilliseconds(900));

        async IAsyncEnumerable<ChatStreamEvent> Source()
        {
            await Task.Yield();
            yield return realProgress;
            yield return ChatStreamEvent.Delta("ok");
            yield return ChatStreamEvent.Completed("stop");
        }

        var events = new List<ChatStreamEvent>();
        await foreach (var item in PromptProgressEstimator.WithEstimatedProgressAsync(
            Source(),
            estimatedPromptTokens: 500,
            promptTokensPerSecond: 100,
            interval: TimeSpan.FromSeconds(30)))
        {
            events.Add(item);
        }

        Assert.Equal(3, events.Count);
        Assert.Same(realProgress, events[0]);
        Assert.Equal(ChatStreamEventKind.TextDelta, events[1].Kind);
        Assert.Equal(ChatStreamEventKind.Completed, events[2].Kind);
    }

    [Fact]
    public async Task WithEstimatedProgressAsync_CancellationDuringSilentWaitStopsPromptly()
    {
        using var cts = new CancellationTokenSource();

        async IAsyncEnumerable<ChatStreamEvent> Silent([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            yield return ChatStreamEvent.Completed("stop");
        }

        var enumerator = PromptProgressEstimator
            .WithEstimatedProgressAsync(
                Silent(),
                estimatedPromptTokens: 1000,
                promptTokensPerSecond: 1000,
                interval: TimeSpan.FromMilliseconds(10),
                cancellationToken: cts.Token)
            .GetAsyncEnumerator(cts.Token);
        try
        {
            Assert.True(await enumerator.MoveNextAsync());
            Assert.Equal(ChatStreamEventKind.PromptProgress, enumerator.Current.Kind);

            cts.Cancel();
            var drain = Task.Run(async () =>
            {
                while (await enumerator.MoveNextAsync())
                {
                }
            });

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => drain.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            await enumerator.DisposeAsync();
        }
    }
}
