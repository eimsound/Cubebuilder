using System.Diagnostics;
using ControllerRuntime.Metrics;

namespace ControllerRuntime.WorkQueue;

/// <summary>
/// Thread-safe deduplicating work queue with delayed and rate-limited re-enqueueing.
/// Mirrors k8s.io/client-go/util/workqueue.TypedRateLimitingInterface.
/// </summary>
public interface IRateLimitingQueue<T> : IDisposable
{
    void Add(T item);
    void AddAfter(T item, TimeSpan duration);
    void AddRateLimited(T item);
    ValueTask<(T Item, bool Shutdown)> GetAsync(CancellationToken cancellationToken = default);
    void Done(T item);
    void Forget(T item);
    int NumRequeues(T item);
    int Len { get; }
    void Shutdown();
    bool ShuttingDown { get; }
}

/// <summary>
/// Production implementation of a deduplicating dirty/processing work queue with rate limiting and delayed items.
/// Mirrors k8s.io/client-go/util/workqueue.
/// </summary>
public sealed class RateLimitingQueue<T> : IRateLimitingQueue<T>, IWorkQueueMetricsSource where T : notnull
{
    private readonly IRateLimiter<T> _rateLimiter;
    private readonly string _name;
    private readonly long _metricsRegistrationId;
    private readonly Lock _lock = new();
    private readonly Queue<T> _queue = new();
    private readonly HashSet<T> _dirty = new();
    private readonly HashSet<T> _processing = new();
    private readonly Dictionary<T, long> _enqueuedTimestamps = new();
    private readonly Dictionary<T, long> _processingStartTimestamps = new();
    private readonly LinkedList<TaskCompletionSource<(T Item, bool Shutdown)>> _waiters = new();
    private readonly Dictionary<T, (DateTimeOffset ReadyAt, CancellationTokenSource Cts)> _delayed = new();
    private bool _shuttingDown;
    private bool _disposed;

    string IWorkQueueMetricsSource.Name => _name;

    public RateLimitingQueue(IRateLimiter<T>? rateLimiter = null, string name = "default")
    {
        _rateLimiter = rateLimiter ?? new DefaultControllerRateLimiter<T>();
        _name = string.IsNullOrWhiteSpace(name) ? "default" : name;
        _metricsRegistrationId = ControllerMetrics.RegisterWorkQueue(this);
    }

    public int Len
    {
        get
        {
            lock (_lock)
            {
                return _queue.Count;
            }
        }
    }

    public bool ShuttingDown
    {
        get
        {
            lock (_lock)
            {
                return _shuttingDown;
            }
        }
    }

    public void Add(T item)
    {
        lock (_lock)
        {
            if (_shuttingDown)
            {
                return;
            }

            if (!_dirty.Add(item))
            {
                return;
            }

            _enqueuedTimestamps[item] = Stopwatch.GetTimestamp();
            ControllerMetrics.RecordWorkQueueAdd(_name);
            ControllerMetrics.RecordWorkQueueDepthDelta(_name, 1);

            if (_processing.Contains(item))
            {
                return;
            }

            if (!TryHandOffToWaiterLocked(item))
            {
                _queue.Enqueue(item);
            }
        }
    }

    public void AddAfter(T item, TimeSpan duration)
    {
        if (ShuttingDown)
        {
            return;
        }

        ControllerMetrics.RecordWorkQueueRetry(_name);

        if (duration <= TimeSpan.Zero)
        {
            Add(item);
            return;
        }

        CancellationTokenSource cts;
        if (duration.TotalMilliseconds > int.MaxValue) duration = TimeSpan.FromMilliseconds(int.MaxValue);
        var readyAt = DateTimeOffset.UtcNow + duration;

        lock (_lock)
        {
            if (_shuttingDown)
            {
                return;
            }

            if (_delayed.TryGetValue(item, out var existing))
            {
                // Keep the earlier scheduled time
                if (existing.ReadyAt <= readyAt)
                {
                    return;
                }

                existing.Cts.Cancel();
                existing.Cts.Dispose();
            }

            cts = new CancellationTokenSource();
            _delayed[item] = (readyAt, cts);
        }

        _ = ScheduleDelayedAddAsync(item, duration, cts);
    }

    public void AddRateLimited(T item) => AddAfter(item, _rateLimiter.When(item));

    public ValueTask<(T Item, bool Shutdown)> GetAsync(CancellationToken cancellationToken = default)
    {
        LinkedListNode<TaskCompletionSource<(T Item, bool Shutdown)>> node;

        lock (_lock)
        {
            if (_queue.Count > 0)
            {
                var item = _queue.Dequeue();
                BeginProcessingLocked(item);
                return ValueTask.FromResult((item, false));
            }

            if (_shuttingDown)
            {
                return ValueTask.FromResult((default(T)!, true));
            }

            node = _waiters.AddLast(new TaskCompletionSource<(T Item, bool Shutdown)>(TaskCreationOptions.RunContinuationsAsynchronously));
        }

        if (!cancellationToken.CanBeCanceled)
        {
            return new ValueTask<(T Item, bool Shutdown)>(node.Value.Task);
        }

        return WaitWithCancellationAsync(node, cancellationToken);
    }

    public void Done(T item)
    {
        lock (_lock)
        {
            var removed = _processing.Remove(item);
            if (removed && _processingStartTimestamps.Remove(item, out var startTs))
            {
                ControllerMetrics.RecordWorkQueueWorkDuration(_name, Stopwatch.GetElapsedTime(startTs).TotalSeconds);
            }

            if (_dirty.Contains(item) && !_shuttingDown)
            {
                if (!TryHandOffToWaiterLocked(item))
                {
                    _queue.Enqueue(item);
                }
            }
            else if (_shuttingDown && _queue.Count == 0 && _processing.Count == 0)
            {
                // Wake any remaining waiters if drained
                DrainWaitersLocked();
            }
        }
    }

    public void Forget(T item) => _rateLimiter.Forget(item);

    public int NumRequeues(T item) => _rateLimiter.NumRequeues(item);

    public void Shutdown()
    {
        List<TaskCompletionSource<(T Item, bool Shutdown)>> waitersToRelease;
        List<CancellationTokenSource> delayedToCancel;

        lock (_lock)
        {
            if (_shuttingDown)
            {
                return;
            }

            _shuttingDown = true;
            var remainingDirty = _dirty.Count;
            if (remainingDirty > 0)
            {
                _queue.Clear();
                _dirty.Clear();
                _enqueuedTimestamps.Clear();
                ControllerMetrics.RecordWorkQueueDepthDelta(_name, -remainingDirty);
            }

            waitersToRelease = new List<TaskCompletionSource<(T Item, bool Shutdown)>>(_waiters);
            _waiters.Clear();

            delayedToCancel = new List<CancellationTokenSource>(_delayed.Count);
            foreach (var entry in _delayed.Values)
            {
                delayedToCancel.Add(entry.Cts);
            }

            _delayed.Clear();
        }

        foreach (var cts in delayedToCancel)
        {
            try
            {
                cts.Cancel();
                cts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        foreach (var waiter in waitersToRelease)
        {
            waiter.TrySetResult((default!, true));
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ControllerMetrics.UnregisterWorkQueue(_metricsRegistrationId);
        Shutdown();
    }

    (double UnfinishedWorkSeconds, double LongestRunningProcessorSeconds) IWorkQueueMetricsSource.ObserveProcessingWork()
    {
        lock (_lock)
        {
            if (_processingStartTimestamps.Count == 0)
            {
                return (0.0, 0.0);
            }

            var nowTs = Stopwatch.GetTimestamp();
            var sum = 0.0;
            var max = 0.0;
            foreach (var startTs in _processingStartTimestamps.Values)
            {
                var elapsed = Stopwatch.GetElapsedTime(startTs, nowTs).TotalSeconds;
                sum += elapsed;
                if (elapsed > max)
                {
                    max = elapsed;
                }
            }

            return (sum, max);
        }
    }

    private async Task ScheduleDelayedAddAsync(T item, TimeSpan duration, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(duration, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        var shouldAdd = false;
        lock (_lock)
        {
            if (_delayed.TryGetValue(item, out var entry) && ReferenceEquals(entry.Cts, cts))
            {
                _delayed.Remove(item);
                shouldAdd = !_shuttingDown;
            }
        }

        try
        {
            cts.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        if (shouldAdd)
        {
            Add(item);
        }
    }

    private async ValueTask<(T Item, bool Shutdown)> WaitWithCancellationAsync(
        LinkedListNode<TaskCompletionSource<(T Item, bool Shutdown)>> node, CancellationToken cancellationToken)
    {
        await using var reg = cancellationToken.Register(() =>
        {
            lock (_lock)
            {
                if (node.List is null) return;
                _waiters.Remove(node);
                node.Value.TrySetCanceled(cancellationToken);
            }
        });
        return await node.Value.Task.ConfigureAwait(false);
    }

    private void BeginProcessingLocked(T item)
    {
        _dirty.Remove(item);
        _processing.Add(item);
        var now = Stopwatch.GetTimestamp();
        _processingStartTimestamps[item] = now;
        ControllerMetrics.RecordWorkQueueDepthDelta(_name, -1);
        if (_enqueuedTimestamps.Remove(item, out var enqueued))
            ControllerMetrics.RecordWorkQueueQueueDuration(_name, Stopwatch.GetElapsedTime(enqueued, now).TotalSeconds);
    }

    private bool TryHandOffToWaiterLocked(T item)
    {
        // All waiter TCS instances use RunContinuationsAsynchronously, so TrySetResult never runs user code inline.
        while (_waiters.Count > 0)
        {
            var candidate = _waiters.First!.Value;
            _waiters.RemoveFirst();
            if (candidate.TrySetResult((item, false)))
            {
                BeginProcessingLocked(item);
                return true;
            }
        }

        return false;
    }

    private void DrainWaitersLocked()
    {
        while (_waiters.Count > 0)
        {
            var waiter = _waiters.First!.Value;
            _waiters.RemoveFirst();
            waiter.TrySetResult((default!, true));
        }
    }
}
