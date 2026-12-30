using System.Diagnostics;
using System.Runtime.ExceptionServices;
using ControllerRuntime.Manager;
using ControllerRuntime.Metrics;
using ControllerRuntime.Reconcile;
using ControllerRuntime.Source;
using ControllerRuntime.WorkQueue;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ControllerRuntime.Controller;

/// <summary>
/// Runs a reconciliation loop fed by one or more <see cref="ISource"/> event sources.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/controller.Controller.
/// </summary>
public interface IController : IReconciler, ILeaderElectionRunnable
{
    string Name { get; }
    void Watch(ISource source);
    Task WatchAsync(ISource source, CancellationToken cancellationToken = default);
}

/// <summary>
/// Production controller implementation with bounded worker pool, rate-limited workqueue,
/// <see cref="TerminalError"/> suppression, panic recovery, reconciliation timeouts,
/// cache sync timeouts, structured logging, and Prometheus metrics instrumentation.
/// </summary>
public sealed class Controller : IController
{
    private readonly IReconciler _reconciler;
    private readonly ControllerOptions _options;
    private readonly ILogger _logger;
    private readonly Lock _stateLock = new();
    private readonly List<ISource> _sources = [];
    private IRateLimitingQueue<ReconcileRequest>? _queue;
    private CancellationToken _startToken;
    private bool _started;

    public string Name { get; }
    public bool NeedLeaderElection => _options.NeedLeaderElection ?? true;

    public Controller(string name, IReconciler reconciler, ControllerOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(reconciler);

        Name = name;
        _reconciler = reconciler;
        _options = options ?? new ControllerOptions();
        if (_options.MaxConcurrentReconciles < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxConcurrentReconciles must be at least 1.");
        }

        _logger = _options.Logger ?? NullLogger.Instance;
    }

    internal void PrepareSources()
    {
        List<ISource> snapshot;
        lock (_stateLock)
        {
            snapshot = [.. _sources];
        }

        foreach (var source in snapshot)
        {
            if (source is ISyncingSource syncingSource)
            {
                syncingSource.Prepare();
            }
        }
    }

    public void Watch(ISource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        IRateLimitingQueue<ReconcileRequest>? activeQueue = null;
        CancellationToken activeToken = default;

        lock (_stateLock)
        {
            _sources.Add(source);
            if (_started && _queue is not null)
            {
                activeQueue = _queue;
                activeToken = _startToken;
            }
        }

        if (activeQueue is not null)
        {
            _ = StartSourceWithTimeoutAsync(source, activeQueue, activeToken);
        }
    }

    public async Task WatchAsync(ISource source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        IRateLimitingQueue<ReconcileRequest>? activeQueue = null;
        CancellationToken activeToken = default;

        lock (_stateLock)
        {
            _sources.Add(source);
            if (_started && _queue is not null)
            {
                activeQueue = _queue;
                activeToken = _startToken;
            }
        }

        if (activeQueue is not null)
        {
            var linked = CancellationTokenSource.CreateLinkedTokenSource(activeToken, cancellationToken);
            try
            {
                await StartSourceWithTimeoutAsync(source, activeQueue, linked.Token).ConfigureAwait(false);
                linked.Token.Register(linked.Dispose);
            }
            catch
            {
                linked.Dispose();
                throw;
            }
        }
    }

    private sealed class ReconciliationTimeoutException(OperationCanceledException cause)
        : OperationCanceledException(cause.Message, cause, cause.CancellationToken);

    public async Task<ReconcileResult> ReconcileAsync(ReconcileRequest request, CancellationToken cancellationToken = default)
    {
        if (_options.ReconciliationTimeout is not { } timeout || timeout <= TimeSpan.Zero)
            return await _reconciler.ReconcileAsync(request, cancellationToken).ConfigureAwait(false);

        using var reconcile = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource();
        const int parentCancelled = 1, timedOut = 2;
        var cause = 0;

        // Publish the first cause before waking the reconciler, even if cleanup outlives both tokens.
        void Cancel(int source)
        {
            if (Interlocked.CompareExchange(ref cause, source, 0) == 0)
                reconcile.Cancel();
        }

        using var parentRegistration = cancellationToken.UnsafeRegister(_ => Cancel(parentCancelled), null);
        using var deadlineRegistration = deadline.Token.UnsafeRegister(_ => Cancel(timedOut), null);
        deadline.CancelAfter(timeout);
        try
        {
            return await _reconciler.ReconcileAsync(request, reconcile.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (Volatile.Read(ref cause) == timedOut)
        {
            // Preserve deadline errors through the worker's shutdown cancellation filter.
            throw new ReconciliationTimeoutException(ex);
        }
        finally
        {
            if (Volatile.Read(ref cause) == timedOut)
                ControllerMetrics.RecordReconcileTimeout(Name);
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        List<ISource> sourcesSnapshot;
        IRateLimitingQueue<ReconcileRequest> queue;

        lock (_stateLock)
        {
            if (_started)
            {
                throw new InvalidOperationException($"Controller '{Name}' has already been started.");
            }

            _started = true;
            _startToken = cancellationToken;
            queue = new RateLimitingQueue<ReconcileRequest>(_options.RateLimiter, Name);
            _queue = queue;
            sourcesSnapshot = [.. _sources];
        }

        using var _ = queue;
        using var workerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using var shutdownReg = workerCts.Token.Register(queue.Shutdown);

        ControllerMetrics.InitializeController(Name, _options.MaxConcurrentReconciles);
        _logger.LogInformation("Starting EventSource(s) for controller {Controller}", Name);
        foreach (var source in sourcesSnapshot)
        {
            await StartSourceWithTimeoutAsync(source, queue, workerCts.Token).ConfigureAwait(false);
        }

        _logger.LogInformation("Starting {WorkerCount} worker(s) for controller {Controller}",
            _options.MaxConcurrentReconciles, Name);

        Exception? fatalWorkerException = null;
        var workers = new Task[_options.MaxConcurrentReconciles];
        for (var i = 0; i < _options.MaxConcurrentReconciles; i++)
        {
            workers[i] = Task.Run(async () =>
            {
                try
                {
                    await WorkerLoopAsync(queue, workerCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (workerCts.Token.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref fatalWorkerException, ex, null);
                    try
                    {
                        await workerCts.CancelAsync().ConfigureAwait(false);
                    }
                    catch (ObjectDisposedException)
                    {
                    }

                    throw;
                }
            }, CancellationToken.None);
        }

        try
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        catch when (fatalWorkerException is not null)
        {
            ExceptionDispatchInfo.Capture(fatalWorkerException).Throw();
        }

        _logger.LogInformation("Shutdown complete for controller {Controller}", Name);
    }

    private async Task StartSourceWithTimeoutAsync(
        ISource source,
        IRateLimitingQueue<ReconcileRequest> queue,
        CancellationToken lifetimeToken)
    {
        if (source is ISyncingSource syncingSource && _options.CacheSyncTimeout > TimeSpan.Zero)
        {
            using var syncCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
            syncCts.CancelAfter(_options.CacheSyncTimeout);
            try
            {
                await syncingSource.StartAsync(queue, lifetimeToken, syncCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!lifetimeToken.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"Timed out waiting for cache sync in controller '{Name}' after {_options.CacheSyncTimeout}.");
            }

            return;
        }

        await source.StartAsync(queue, lifetimeToken).ConfigureAwait(false);
    }

    private async Task WorkerLoopAsync(IRateLimitingQueue<ReconcileRequest> queue, CancellationToken cancellationToken)
    {
        while (true)
        {
            (ReconcileRequest request, bool shutdown) dequeued;
            try
            {
                dequeued = await queue.GetAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (dequeued.shutdown)
            {
                return;
            }

            var request = dequeued.request;
            ControllerMetrics.RecordActiveWorkersDelta(Name, 1);
            var startTimestamp = Stopwatch.GetTimestamp();

            try
            {
                await ReconcileHandlerAsync(queue, request, startTimestamp, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                ControllerMetrics.RecordActiveWorkersDelta(Name, -1);
                queue.Done(request);
            }
        }
    }

    private async Task ReconcileHandlerAsync(
        IRateLimitingQueue<ReconcileRequest> queue,
        ReconcileRequest request,
        long startTimestamp,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await ReconcileAsync(request, cancellationToken).ConfigureAwait(false);
            var elapsed = Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds;

            if (result.RequeueAfter > TimeSpan.Zero)
            {
                queue.Forget(request);
                queue.AddAfter(request, result.RequeueAfter);
                ControllerMetrics.RecordReconcileResult(Name, "requeue_after", elapsed);
            }
            else if (result.Requeue)
            {
                queue.AddRateLimited(request);
                ControllerMetrics.RecordReconcileResult(Name, "requeue", elapsed);
            }
            else
            {
                queue.Forget(request);
                ControllerMetrics.RecordReconcileResult(Name, "success", elapsed);
            }
        }
        catch (OperationCanceledException ex) when (ex is not ReconciliationTimeoutException && cancellationToken.IsCancellationRequested)
        {
            // Controller shutting down cleanly
        }
        catch (Exception ex) when (TerminalError.IsTerminal(ex))
        {
            var elapsed = Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds;
            _logger.LogError(ex, "Terminal error reconciling {Request} in controller {Controller}; not requeuing.",
                request, Name);
            queue.Forget(request);
            ControllerMetrics.RecordReconcileError(Name, isTerminal: true);
            ControllerMetrics.RecordReconcileResult(Name, "error", elapsed);
        }
        catch (Exception ex) when (IsPanicException(ex))
        {
            var elapsed = Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds;
            ControllerMetrics.RecordReconcilePanic(Name);
            ControllerMetrics.RecordReconcileError(Name, isTerminal: false);
            ControllerMetrics.RecordReconcileResult(Name, "error", elapsed);

            if (!_options.RecoverPanic)
            {
                _logger.LogCritical(ex, "Unhandled panic reconciling {Request} in controller {Controller}; terminating worker pool.",
                    request, Name);
                throw;
            }

            _logger.LogError(ex, "Recovered panic reconciling {Request} in controller {Controller}; requeuing with rate limit.",
                request, Name);
            queue.AddRateLimited(request);
        }
        catch (Exception ex)
        {
            var elapsed = Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds;
            ControllerMetrics.RecordReconcileError(Name, isTerminal: false);
            ControllerMetrics.RecordReconcileResult(Name, "error", elapsed);
            _logger.LogError(ex, "Reconciler error for {Request} in controller {Controller}; requeuing with rate limit.",
                request, Name);
            queue.AddRateLimited(request);
        }
    }

    private static bool IsPanicException(Exception ex) => ex is
        NullReferenceException or
        IndexOutOfRangeException or
        ArgumentException or
        InvalidCastException or
        ArithmeticException or
        KeyNotFoundException or
        NotImplementedException or
        NotSupportedException or
        TypeInitializationException;
}
