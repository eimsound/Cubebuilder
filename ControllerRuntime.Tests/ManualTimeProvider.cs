namespace ControllerRuntime.Tests;

internal sealed class ManualTimeProvider(DateTimeOffset startUtc) : TimeProvider
{
    private readonly Lock _lock = new();
    private readonly List<ManualTimer> _timers = [];
    private readonly List<(int MinCount, TaskCompletionSource Tcs)> _timerWaiters = [];
    private DateTimeOffset _utcNow = startUtc;
    private long _timestampTicks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock) return _utcNow;
    }

    public override long GetTimestamp()
    {
        lock (_lock) return _timestampTicks;
    }

    public Task WaitForActiveTimersAsync(int minCount = 1, TimeSpan? timeout = null)
    {
        TaskCompletionSource tcs;
        lock (_lock)
        {
            if (_timers.Count >= minCount)
            {
                return Task.CompletedTask;
            }

            tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _timerWaiters.Add((minCount, tcs));
        }

        return tcs.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(5));
    }

    public void Advance(TimeSpan delta)
    {
        List<ManualTimer> due = [];
        lock (_lock)
        {
            _utcNow += delta;
            _timestampTicks += delta.Ticks;
            for (var i = _timers.Count - 1; i >= 0; i--)
            {
                if (_timers[i].DueTicks <= _timestampTicks)
                {
                    due.Add(_timers[i]);
                    _timers.RemoveAt(i);
                }
            }
        }

        foreach (var timer in due)
        {
            timer.Fire();
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    private void Register(ManualTimer timer)
    {
        bool fireNow;
        List<TaskCompletionSource>? satisfied = null;
        lock (_lock)
        {
            _timers.Remove(timer);
            fireNow = timer.DueTicks <= _timestampTicks;
            if (!fireNow && timer.DueTicks != long.MaxValue)
            {
                _timers.Add(timer);
                for (var i = _timerWaiters.Count - 1; i >= 0; i--)
                {
                    if (_timers.Count >= _timerWaiters[i].MinCount)
                    {
                        (satisfied ??= []).Add(_timerWaiters[i].Tcs);
                        _timerWaiters.RemoveAt(i);
                    }
                }
            }
        }

        if (satisfied is not null)
        {
            foreach (var waiter in satisfied)
            {
                waiter.TrySetResult();
            }
        }

        if (fireNow)
        {
            Task.Run(timer.Fire);
        }
    }

    private void Unregister(ManualTimer timer)
    {
        lock (_lock) _timers.Remove(timer);
    }

    private sealed class ManualTimer(ManualTimeProvider provider, TimerCallback callback, object? state) : ITimer
    {
        private int _disposed;
        public long DueTicks { get; private set; } = long.MaxValue;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            if (dueTime == Timeout.InfiniteTimeSpan)
            {
                DueTicks = long.MaxValue;
                provider.Unregister(this);
                return true;
            }

            DueTicks = provider.GetTimestamp() + Math.Max(0, dueTime.Ticks);
            provider.Register(this);
            return true;
        }

        public void Fire()
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                callback(state);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                provider.Unregister(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
