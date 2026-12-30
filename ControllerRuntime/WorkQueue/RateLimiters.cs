using System.Collections.Concurrent;

namespace ControllerRuntime.WorkQueue;

/// <summary>
/// Computes requeue delays for items in a rate-limited work queue.
/// Mirrors k8s.io/client-go/util/workqueue.TypedRateLimiter.
/// </summary>
public interface IRateLimiter<in T>
{
    TimeSpan When(T item);
    void Forget(T item);
    int NumRequeues(T item);
}

/// <summary>
/// Exponential backoff rate limiter: baseDelay * 2^(failures), capped at maxDelay.
/// Mirrors k8s.io/client-go/util/workqueue.ItemExponentialFailureRateLimiter.
/// </summary>
public sealed class ExponentialFailureRateLimiter<T> : IRateLimiter<T> where T : notnull
{
    private readonly TimeSpan _baseDelay;
    private readonly TimeSpan _maxDelay;
    private readonly ConcurrentDictionary<T, int> _failures = new();

    public ExponentialFailureRateLimiter(TimeSpan? baseDelay = null, TimeSpan? maxDelay = null)
    {
        _baseDelay = baseDelay ?? TimeSpan.FromMilliseconds(5);
        _maxDelay = maxDelay ?? TimeSpan.FromSeconds(1000);
        if (_baseDelay <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(baseDelay), "Base delay must be positive.");
        }

        if (_maxDelay < _baseDelay)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDelay), "Max delay must be greater than or equal to base delay.");
        }
    }

    public TimeSpan When(T item)
    {
        var exp = _failures.AddOrUpdate(item, 1, static (_, existing) => existing + 1) - 1;
        if (exp <= 0)
        {
            return _baseDelay;
        }

        // Prevent overflow when exp is large
        var maxShift = 62;
        if (exp >= maxShift)
        {
            return _maxDelay;
        }

        var multiplier = 1L << exp;
        var baseTicks = _baseDelay.Ticks;
        if (baseTicks > _maxDelay.Ticks / multiplier)
        {
            return _maxDelay;
        }

        var backoff = TimeSpan.FromTicks(baseTicks * multiplier);
        return backoff > _maxDelay ? _maxDelay : backoff;
    }

    public void Forget(T item) => _failures.TryRemove(item, out _);

    public int NumRequeues(T item) => _failures.GetValueOrDefault(item, 0);
}

/// <summary>
/// Token bucket rate limiter controlling overall queue throughput across all items.
/// Mirrors k8s.io/client-go/util/workqueue.BucketRateLimiter.
/// </summary>
public sealed class BucketRateLimiter<T> : IRateLimiter<T>
{
    private readonly double _qps;
    private readonly double _burst;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _lock = new();
    private double _tokens;
    private DateTimeOffset _lastUpdate;

    public BucketRateLimiter(double qps = 10.0, int burst = 100, TimeProvider? timeProvider = null)
    {
        if (qps <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(qps), "QPS must be positive.");
        }

        if (burst <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(burst), "Burst must be positive.");
        }

        _qps = qps;
        _burst = burst;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _tokens = burst;
        _lastUpdate = _timeProvider.GetUtcNow();
    }

    public TimeSpan When(T item)
    {
        lock (_lock)
        {
            var now = _timeProvider.GetUtcNow();
            var elapsedSeconds = Math.Max(0, (now - _lastUpdate).TotalSeconds);
            _tokens = Math.Min(_burst, _tokens + elapsedSeconds * _qps);
            _lastUpdate = now;

            _tokens -= 1.0;
            if (_tokens >= 0)
            {
                return TimeSpan.Zero;
            }

            var waitSeconds = -_tokens / _qps;
            return TimeSpan.FromSeconds(waitSeconds);
        }
    }

    public void Forget(T item)
    {
    }

    public int NumRequeues(T item) => 0;
}

/// <summary>
/// Combines multiple rate limiters and returns the worst (maximum) delay among them.
/// Mirrors k8s.io/client-go/util/workqueue.MaxOfRateLimiter.
/// </summary>
public sealed class MaxOfRateLimiter<T> : IRateLimiter<T>
{
    private readonly IRateLimiter<T>[] _limiters;

    public MaxOfRateLimiter(params IRateLimiter<T>[] limiters)
    {
        ArgumentNullException.ThrowIfNull(limiters);
        _limiters = limiters;
    }

    public MaxOfRateLimiter(IEnumerable<IRateLimiter<T>> limiters)
    {
        ArgumentNullException.ThrowIfNull(limiters);
        _limiters = limiters.ToArray();
    }

    public TimeSpan When(T item)
    {
        var max = TimeSpan.Zero;
        foreach (var limiter in _limiters)
        {
            var delay = limiter.When(item);
            if (delay > max)
            {
                max = delay;
            }
        }

        return max;
    }

    public void Forget(T item)
    {
        foreach (var limiter in _limiters)
        {
            limiter.Forget(item);
        }
    }

    public int NumRequeues(T item)
    {
        var max = 0;
        foreach (var limiter in _limiters)
        {
            var count = limiter.NumRequeues(item);
            if (count > max)
            {
                max = count;
            }
        }

        return max;
    }
}

/// <summary>
/// Standard controller rate limiter combining per-item exponential backoff (5ms..1000s)
/// and an overall token bucket (10 QPS, burst 100).
/// Mirrors k8s.io/client-go/util/workqueue.DefaultTypedControllerRateLimiter.
/// </summary>
public sealed class DefaultControllerRateLimiter<T> : IRateLimiter<T> where T : notnull
{
    private readonly MaxOfRateLimiter<T> _inner;

    public DefaultControllerRateLimiter(
        TimeSpan? baseDelay = null,
        TimeSpan? maxDelay = null,
        double qps = 10.0,
        int burst = 100)
    {
        _inner = new MaxOfRateLimiter<T>(
            new ExponentialFailureRateLimiter<T>(baseDelay ?? TimeSpan.FromMilliseconds(5), maxDelay ?? TimeSpan.FromSeconds(1000)),
            new BucketRateLimiter<T>(qps, burst));
    }

    public TimeSpan When(T item) => _inner.When(item);
    public void Forget(T item) => _inner.Forget(item);
    public int NumRequeues(T item) => _inner.NumRequeues(item);
}
