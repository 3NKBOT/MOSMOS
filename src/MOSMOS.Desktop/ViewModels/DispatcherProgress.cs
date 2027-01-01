using System.Collections.Concurrent;
using System.Windows.Threading;

namespace MOSMOS.Desktop.ViewModels;

/// <summary>
/// Delivers high-frequency progress updates to the UI thread without blocking the producer.
/// Updates are queued, coalesced in batches (so streamed tokens do not re-render per token) and drained at
/// background dispatcher priority so input and rendering stay responsive. Call <see cref="FlushAsync"/> before
/// finishing the operation to guarantee that every queued update has been applied. Updates reported on the UI
/// thread are delivered synchronously as before.
/// </summary>
internal sealed class DispatcherProgress<T> : IProgress<T>
{
    private const int MaxBatchSize = 256;
    private static readonly TimeSpan MaxBatchDuration = TimeSpan.FromMilliseconds(10);

    private readonly Dispatcher _dispatcher;
    private readonly Action<T> _handler;
    private readonly Func<IReadOnlyList<T>, IReadOnlyList<T>>? _coalesceBatch;
    private readonly ConcurrentQueue<T> _queue = new();
    private readonly object _idleLock = new();
    private TaskCompletionSource? _idle;
    private int _scheduled;

    public DispatcherProgress(
        Dispatcher dispatcher,
        Action<T> handler,
        Func<IReadOnlyList<T>, IReadOnlyList<T>>? coalesceBatch = null)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _coalesceBatch = coalesceBatch;
    }

    public void Report(T value)
    {
        if (_dispatcher.CheckAccess())
        {
            _handler(value);
            return;
        }

        _queue.Enqueue(value);
        Schedule();
    }

    /// <summary>Completes once every update reported so far (from any thread) has been delivered to the UI thread.</summary>
    public Task FlushAsync()
    {
        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            return Task.CompletedTask;
        }

        lock (_idleLock)
        {
            if (_queue.IsEmpty && Volatile.Read(ref _scheduled) == 0)
            {
                return Task.CompletedTask;
            }

            _idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _idle.Task;
        }
    }

    private void Schedule()
    {
        if (Interlocked.CompareExchange(ref _scheduled, 1, 0) != 0)
        {
            return;
        }

        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            Interlocked.Exchange(ref _scheduled, 0);
            _queue.Clear();
            CompleteIdleIfEmpty();
            return;
        }

        _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(Drain));
    }

    private void Drain()
    {
        try
        {
            var startedAt = Environment.TickCount64;
            var batch = new List<T>(MaxBatchSize);
            while (true)
            {
                batch.Clear();
                while (batch.Count < MaxBatchSize && _queue.TryDequeue(out var item))
                {
                    batch.Add(item);
                }

                if (batch.Count > 0)
                {
                    if (_coalesceBatch is null)
                    {
                        foreach (var item in batch)
                        {
                            _handler(item);
                        }
                    }
                    else
                    {
                        foreach (var item in _coalesceBatch(batch))
                        {
                            _handler(item);
                        }
                    }
                }

                if (_queue.IsEmpty || Environment.TickCount64 - startedAt >= MaxBatchDuration.TotalMilliseconds)
                {
                    break;
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _scheduled, 0);
            if (!_queue.IsEmpty)
            {
                Schedule();
            }
            else
            {
                CompleteIdleIfEmpty();
            }
        }
    }

    private void CompleteIdleIfEmpty()
    {
        lock (_idleLock)
        {
            if (!_queue.IsEmpty || Volatile.Read(ref _scheduled) != 0)
            {
                return;
            }

            _idle?.TrySetResult();
            _idle = null;
        }
    }
}
