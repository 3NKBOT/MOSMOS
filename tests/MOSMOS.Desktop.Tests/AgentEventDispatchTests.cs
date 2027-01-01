using System.Windows.Threading;
using MOSMOS.Core.Agents;
using MOSMOS.Desktop.ViewModels;

namespace MOSMOS.Desktop.Tests;

public sealed class AgentEventDispatchTests
{
    [Fact]
    public void Coalesce_MergesAdjacentTextDeltasOfSameIteration()
    {
        var batch = new[]
        {
            Delta(AgentEventKind.TextDelta, 1, "Hel"),
            Delta(AgentEventKind.TextDelta, 1, "lo "),
            Delta(AgentEventKind.TextDelta, 1, "world"),
        };

        var result = AgentEventCoalescer.Coalesce(batch);

        var merged = Assert.Single(result);
        Assert.Equal(AgentEventKind.TextDelta, merged.Kind);
        Assert.Equal(1, merged.Iteration);
        Assert.Equal("Hello world", merged.Text);
    }

    [Fact]
    public void Coalesce_DoesNotMergeAcrossOtherEventsOrIterations()
    {
        var batch = new[]
        {
            Delta(AgentEventKind.TextDelta, 1, "a"),
            Delta(AgentEventKind.ModelResponseReceived, 1, null),
            Delta(AgentEventKind.TextDelta, 1, "b"),
            Delta(AgentEventKind.TextDelta, 2, "c"),
            Delta(AgentEventKind.ReasoningDelta, 2, "d"),
            Delta(AgentEventKind.TextDelta, 2, "e"),
        };

        var result = AgentEventCoalescer.Coalesce(batch);

        Assert.Equal(6, result.Count);
        Assert.Equal("a", result[0].Text);
        Assert.Equal(AgentEventKind.ModelResponseReceived, result[1].Kind);
        Assert.Equal("b", result[2].Text);
        Assert.Equal("c", result[3].Text);
        Assert.Equal("d", result[4].Text);
        Assert.Equal("e", result[5].Text);
    }

    [Fact]
    public void Coalesce_MergesReasoningDeltas_AndRespectsMaximumMergedLength()
    {
        var chunk = new string('r', 8_000);
        var batch = new[]
        {
            Delta(AgentEventKind.ReasoningDelta, 3, chunk),
            Delta(AgentEventKind.ReasoningDelta, 3, chunk),
            Delta(AgentEventKind.ReasoningDelta, 3, chunk),
        };

        var result = AgentEventCoalescer.Coalesce(batch);

        Assert.Equal(2, result.Count);
        Assert.Equal(16_000, result[0].Text!.Length);
        Assert.Equal(8_000, result[1].Text!.Length);
    }

    [Fact]
    public void Coalesce_LeavesSingleAndEmptyEventsUntouched()
    {
        var single = new[] { Delta(AgentEventKind.TextDelta, 1, "x") };
        Assert.Same(single, AgentEventCoalescer.Coalesce(single));

        var emptyText = new[]
        {
            Delta(AgentEventKind.TextDelta, 1, ""),
            Delta(AgentEventKind.TextDelta, 1, ""),
        };
        var result = AgentEventCoalescer.Coalesce(emptyText);

        Assert.Equal(2, result.Count);
    }

    [Fact]
    public void DispatcherProgress_OnDispatcherThread_DeliversSynchronously()
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var received = new List<AgentEvent>();
        var progress = new DispatcherProgress<AgentEvent>(dispatcher, received.Add, AgentEventCoalescer.Coalesce);

        for (var index = 0; index < 5; index++)
        {
            progress.Report(Delta(AgentEventKind.TextDelta, 1, "x"));
        }

        Assert.Equal(5, received.Count);
        Assert.True(progress.FlushAsync().IsCompleted);
    }

    [Fact]
    public async Task DispatcherProgress_FromBackgroundThread_DoesNotBlockProducer_AndFlushDeliversCoalescedInOrder()
    {
        var completed = new TaskCompletionSource<IReadOnlyList<AgentEvent>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            var received = new List<AgentEvent>();
            var progress = new DispatcherProgress<AgentEvent>(
                dispatcher,
                received.Add,
                AgentEventCoalescer.Coalesce);

            _ = Task.Run(async () =>
            {
                try
                {
                    progress.Report(Delta(AgentEventKind.IterationStarted, 1, null));
                    for (var index = 0; index < 2000; index++)
                    {
                        progress.Report(Delta(AgentEventKind.TextDelta, 1, "t"));
                    }

                    progress.Report(Delta(AgentEventKind.ModelResponseReceived, 1, null));
                    await progress.FlushAsync().ConfigureAwait(false);
                    completed.TrySetResult(received.ToArray());
                }
                catch (Exception ex)
                {
                    completed.TrySetException(ex);
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            });

            Dispatcher.Run();
        })
        {
            IsBackground = true,
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        var events = await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(events.Count >= 3);
        Assert.Equal(AgentEventKind.IterationStarted, events[0].Kind);
        Assert.Equal(AgentEventKind.ModelResponseReceived, events[^1].Kind);
        var deltas = events.Skip(1).Take(events.Count - 2).ToArray();
        Assert.NotEmpty(deltas);
        Assert.All(deltas, item => Assert.Equal(AgentEventKind.TextDelta, item.Kind));
        Assert.Equal(2000, deltas.Sum(item => item.Text!.Length));
        thread.Join(TimeSpan.FromSeconds(5));
    }

    private static AgentEvent Delta(AgentEventKind kind, int iteration, string? text) =>
        new() { Kind = kind, Iteration = iteration, Text = text };
}
