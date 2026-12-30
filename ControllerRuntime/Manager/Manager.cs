using System.Diagnostics;
using System.Runtime.ExceptionServices;
using ControllerRuntime.Cache;
using ControllerRuntime.Client;
using ControllerRuntime.Cluster;
using ControllerRuntime.Healthz;
using ControllerRuntime.LeaderElection;
using ControllerRuntime.Metrics;
using ControllerRuntime.Recorder;
using ControllerRuntime.Webhook;
using k8s;
using KubeMachinery.Schema;
using Microsoft.Extensions.Logging;

namespace ControllerRuntime.Manager;

/// <summary>
/// Configuration options for creating a <see cref="Manager"/>.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/manager.Options.
/// </summary>
public sealed class ManagerOptions : ClusterOptions
{
    public string? HealthProbeBindAddress { get; set; }
    public string? MetricsBindAddress { get; set; }
    public MetricsServerOptions? MetricsServerOptions { get; set; }
    public MetricsRegistry? MetricsRegistry { get; set; }
    public IWebhookServer? WebhookServer { get; set; }
    public WebhookServerOptions? WebhookServerOptions { get; set; }
    public LeaderElectionOptions? LeaderElection { get; set; }
    public TimeSpan CacheSyncTimeout { get; set; } = TimeSpan.FromMinutes(2);
}

/// <summary>
/// Coordinates shared dependencies (Client, Cache, Scheme, EventRecorder, Webhooks, Healthz, Metrics,
/// LeaderElection) and runs all registered controllers and runnables with graceful shutdown.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/manager.Manager.
/// </summary>
public interface IManager : ICluster
{
    IWebhookServer WebhookServer { get; }
    IHealthzServer? HealthzServer { get; }
    MetricsServer? MetricsServer { get; }
    Task Elected { get; }

    /// <summary>
    /// Registers a runnable before startup. Added clusters synchronize alongside the
    /// primary cluster. The caller remains responsible for disposing added clusters.
    /// </summary>
    void Add(IRunnable runnable);
    void AddHealthzCheck(string name, HealthCheck check);
    void AddReadyzCheck(string name, HealthCheck check);
}

/// <summary>
/// Production controller-runtime Manager coordinating Cache, Split/Delegating Client, Controllers,
/// Webhooks, Healthz, Metrics, Leader Election, and EventRecorder.
/// </summary>
public sealed class Manager : IManager
{
    private readonly Cluster.Cluster _cluster;
    private readonly List<ICluster> _clusters = [];
    private readonly ManagerOptions _options;
    private readonly Lock _runnablesLock = new();
    private readonly List<IRunnable> _nonLeaderRunnables = [];
    private readonly List<IRunnable> _leaderRunnables = [];
    private readonly TaskCompletionSource _electedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _started;

    public KubernetesClientConfiguration? Config => _cluster.Config;
    public HttpClient? HttpClient => _cluster.HttpClient;
    public IKubeClient Client => _cluster.Client;
    public IReader ApiReader => _cluster.ApiReader;
    public ICache Cache => _cluster.Cache;
    public IFieldIndexer FieldIndexer => _cluster.FieldIndexer;
    public Scheme Scheme => _cluster.Scheme;
    public IRestMapper? RestMapper => _cluster.RestMapper;
    public IWebhookServer WebhookServer { get; }
    public IHealthzServer? HealthzServer { get; }
    public MetricsServer? MetricsServer { get; }
    public ILoggerFactory LoggerFactory => _cluster.LoggerFactory;
    public ILogger Logger { get; }
    public Task Elected => _electedTcs.Task;

    public Manager(KubernetesClientConfiguration? config = null, ManagerOptions? options = null)
    {
        _options = options ?? new ManagerOptions();
        _cluster = new Cluster.Cluster(config, _options);
        _clusters.Add(_cluster);
        Logger = LoggerFactory.CreateLogger<Manager>();

        WebhookServer = _options.WebhookServer
            ?? new KestrelWebhookServer(_options.WebhookServerOptions, LoggerFactory);

        if (IsBindAddressEnabled(_options.HealthProbeBindAddress))
        {
            HealthzServer = new HealthzServer(_options.HealthProbeBindAddress!, LoggerFactory.CreateLogger<HealthzServer>());
        }

        if (_options.MetricsServerOptions is not null)
        {
            var metricsOpts = _options.MetricsServerOptions;
            var bindAddr = !string.IsNullOrWhiteSpace(metricsOpts.BindAddress)
                ? metricsOpts.BindAddress
                : _options.MetricsBindAddress;
            if (IsBindAddressEnabled(bindAddr))
            {
                var effectiveMetricsOpts = new MetricsServerOptions
                {
                    BindAddress = bindAddr!,
                    SecureServing = metricsOpts.SecureServing,
                    CertDir = metricsOpts.CertDir,
                    CertName = metricsOpts.CertName,
                    KeyName = metricsOpts.KeyName,
                    CertPath = metricsOpts.CertPath,
                    KeyPath = metricsOpts.KeyPath,
                    Certificate = metricsOpts.Certificate,
                    EnableHttp2 = metricsOpts.EnableHttp2,
                    Filter = metricsOpts.Filter ?? (metricsOpts.EnableAuthenticationAndAuthorization
                        ? MetricsFilters.WithAuthenticationAndAuthorization(_cluster.DirectClient, LoggerFactory.CreateLogger<MetricsServer>())
                        : null),
                    Registry = metricsOpts.Registry ?? _options.MetricsRegistry ?? MetricsRegistry.Default
                };
                MetricsServer = new MetricsServer(effectiveMetricsOpts, LoggerFactory);
            }
        }
        else if (IsBindAddressEnabled(_options.MetricsBindAddress))
        {
            MetricsServer = new MetricsServer(
                _options.MetricsBindAddress!,
                _options.MetricsRegistry ?? MetricsRegistry.Default,
                LoggerFactory.CreateLogger<MetricsServer>());
        }
    }

    public IEventRecorder GetEventRecorderFor(string name) => _cluster.GetEventRecorderFor(name);

    public void Add(IRunnable runnable)
    {
        ArgumentNullException.ThrowIfNull(runnable);
        var needsLeader = runnable is not ILeaderElectionRunnable ler || ler.NeedLeaderElection;
        lock (_runnablesLock)
        {
            if (_started)
            {
                throw new InvalidOperationException("Cannot add runnables after Manager has started.");
            }

            if (runnable is ICluster cluster)
            {
                if (ReferenceEquals(cluster, this) || _clusters.Contains(cluster))
                    throw new InvalidOperationException("Cannot add the same cluster twice.");
                _clusters.Add(cluster);
            }
            else if (needsLeader)
            {
                _leaderRunnables.Add(runnable);
            }
            else
            {
                _nonLeaderRunnables.Add(runnable);
            }
        }
    }

    public void AddHealthzCheck(string name, HealthCheck check)
    {
        HealthzServer?.AddHealthzCheck(name, check);
    }

    public void AddReadyzCheck(string name, HealthCheck check)
    {
        HealthzServer?.AddReadyzCheck(name, check);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        List<IRunnable> nonLeaderSnapshot;
        List<IRunnable> leaderSnapshot;
        lock (_runnablesLock)
        {
            if (_started)
            {
                throw new InvalidOperationException("Manager has already been started.");
            }

            _started = true;
            nonLeaderSnapshot = [.. _nonLeaderRunnables];
            leaderSnapshot = [.. _leaderRunnables];
        }

        Logger.LogInformation("Starting controller-runtime Manager");

        using var internalCts = new CancellationTokenSource();
        using var probeAndMetricsCts = new CancellationTokenSource();
        void BeginShutdown()
        {
            HealthzServer?.BeginShutdown();
            TryCancel(internalCts);
        }

        using var shutdownRegistration = cancellationToken.Register(BeginShutdown);
        var probeAndMetricsTasks = new List<Task>();
        var backgroundTasks = new List<Task>();
        var supervisedTasks = backgroundTasks.Concat(probeAndMetricsTasks);
        var leaseLostTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? fatalException = null;
        Exception? electionFailure = null;

        try
        {
            // 1. Start servers (Healthz, Metrics, and Webhook BEFORE Cache so conversion webhooks are ready during sync)
            if (HealthzServer is not null)
            {
                probeAndMetricsTasks.Add(RunTrackedAsync("HealthzServer", HealthzServer.StartAsync, probeAndMetricsCts.Token));
            }

            if (MetricsServer is not null)
            {
                probeAndMetricsTasks.Add(RunTrackedAsync("MetricsServer", MetricsServer.StartAsync, probeAndMetricsCts.Token));
            }

            if (WebhookServer.HasHandlers && _options.WebhookServerOptions is not { Port: < 0 })
            {
                var webhookTask = RunTrackedAsync("WebhookServer", WebhookServer.StartAsync, internalCts.Token);
                backgroundTasks.Add(webhookTask);

                await SuperviseStartupAsync(WebhookServer.Started, supervisedTasks, internalCts.Token).ConfigureAwait(false);
            }

            // 2. Eagerly register informers for all controller KindSources before starting Cache
            foreach (var runnable in nonLeaderSnapshot.Concat(leaderSnapshot))
            {
                if (runnable is Controller.Controller ctrl)
                {
                    ctrl.PrepareSources();
                }
            }

            // 3. All clusters start before leader election. Keep supervising servers
            // and caches while the slowest initial LIST is outstanding.
            foreach (var cluster in _clusters)
            {
                backgroundTasks.Add(RunTrackedAsync("Cluster",
                    cluster is Cluster.Cluster connection
                        ? ct => connection.RunAsync(ct, flushOnStop: false)
                        : cluster.StartAsync,
                    internalCts.Token));
            }

            var syncTask = WaitForCachesAsync(internalCts.Token).WaitAsync(_options.CacheSyncTimeout, internalCts.Token);
            await SuperviseStartupAsync(syncTask, supervisedTasks, internalCts.Token).ConfigureAwait(false);
            internalCts.Token.ThrowIfCancellationRequested();

            // 4. Start non-leader-election runnables
            foreach (var runnable in nonLeaderSnapshot)
            {
                backgroundTasks.Add(RunTrackedAsync(runnable.GetType().Name, runnable.StartAsync, internalCts.Token));
            }

            // 5. Leader election or immediate controller startup
            if (_options.LeaderElection is { Enabled: true } leOptions)
            {
                var effectiveLeOptions = new LeaderElectionOptions
                {
                    Enabled = leOptions.Enabled,
                    LeaseName = leOptions.LeaseName,
                    LeaseNamespace = leOptions.LeaseNamespace,
                    Identity = leOptions.Identity,
                    LeaseDuration = leOptions.LeaseDuration,
                    RenewDeadline = leOptions.RenewDeadline,
                    RetryPeriod = leOptions.RetryPeriod,
                    ReleaseOnCancel = leOptions.ReleaseOnCancel,
                    ShutdownTimeout = leOptions.ShutdownTimeout ??
                                      (_options.GracefulShutdownTimeout >= TimeSpan.Zero ? _options.GracefulShutdownTimeout : null)
                };
                var elector = new LeaseLeaderElector(_cluster.DirectClient, effectiveLeOptions, LoggerFactory.CreateLogger<LeaseLeaderElector>());
                backgroundTasks.Add(RunTrackedAsync(
                    "LeaderElector",
                    async ct =>
                    {
                        try
                        {
                            await elector.RunAsync(
                                onStartedLeading: async leaderToken =>
                                {
                                    _electedTcs.TrySetResult();
                                    using var group = CancellationTokenSource.CreateLinkedTokenSource(leaderToken);
                                    var allLeaderTasks = leaderSnapshot
                                        .Select(r => RunTrackedAsync(r.GetType().Name, r.StartAsync, group.Token))
                                        .ToList();
                                    var remainingTasks = new List<Task>(allLeaderTasks);
                                    try
                                    {
                                        while (remainingTasks.Count > 0)
                                        {
                                            var finished = await Task.WhenAny(remainingTasks).ConfigureAwait(false);
                                            remainingTasks.Remove(finished);
                                            await finished.ConfigureAwait(false);
                                        }

                                        await WaitForCancellationAsync(leaderToken).ConfigureAwait(false);
                                    }
                                    catch (Exception ex) when (!leaderToken.IsCancellationRequested)
                                    {
                                        Interlocked.CompareExchange(ref electionFailure, ex, null);
                                        BeginShutdown();
                                        throw;
                                    }
                                    finally
                                    {
                                        TryCancel(group);
                                        if (allLeaderTasks.Count > 0)
                                        {
                                            try
                                            {
                                                await Task.WhenAll(allLeaderTasks).ConfigureAwait(false);
                                            }
                                            catch
                                            {
                                                // Primary exception is already captured; ensure sibling leader tasks drain before lease release.
                                            }
                                        }
                                    }
                                },
                                onStoppedLeading: () =>
                                {
                                    if (ct.IsCancellationRequested) return;
                                    leaseLostTcs.TrySetResult();
                                    Interlocked.CompareExchange(ref electionFailure, new LeaderElectionLostException(), null);
                                    BeginShutdown();
                                },
                                cancellationToken: ct).ConfigureAwait(false);
                        }
                        catch (LeaderElectionLostException ex)
                        {
                            leaseLostTcs.TrySetResult();
                            if (!cancellationToken.IsCancellationRequested)
                            {
                                Interlocked.CompareExchange(ref electionFailure, ex, null);
                                BeginShutdown();
                                throw;
                            }

                            Logger.LogInformation("Leader election lost during shutdown; skipping remaining graceful shutdown.");
                        }
                    },
                    internalCts.Token));
            }
            else
            {
                _electedTcs.TrySetResult();
                foreach (var runnable in leaderSnapshot)
                {
                    backgroundTasks.Add(RunTrackedAsync(runnable.GetType().Name, runnable.StartAsync, internalCts.Token));
                }
            }

            // 6. Wait for cancellation OR any fatal runnable/server failure
            var activeTasks = supervisedTasks.ToList();
            var cancelTask = WaitForCancellationAsync(internalCts.Token);

            while (!internalCts.IsCancellationRequested)
            {
                if (activeTasks.Count == 0)
                {
                    await cancelTask.ConfigureAwait(false);
                    break;
                }

                var waitSet = new List<Task>(activeTasks.Count + 1) { cancelTask };
                waitSet.AddRange(activeTasks);

                var finished = await Task.WhenAny(waitSet).ConfigureAwait(false);
                if (finished == cancelTask)
                {
                    break;
                }

                activeTasks.Remove(finished);
                if (finished.IsFaulted)
                {
                    fatalException = ExtractFirstException(finished.Exception);
                    Logger.LogError(fatalException, "Fatal runnable failure detected; initiating Manager shutdown.");
                    BeginShutdown();
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            fatalException ??= ex;
            BeginShutdown();
        }

        Logger.LogInformation("Stopping controller-runtime Manager (graceful timeout: {Timeout})",
            _options.GracefulShutdownTimeout);

        var shutdownStartTs = Stopwatch.GetTimestamp();
        BeginShutdown();
        fatalException ??= electionFailure;

        try
        {
            if (backgroundTasks.Count > 0)
            {
                var allDone = Task.WhenAll(backgroundTasks);
                var completed = _options.GracefulShutdownTimeout < TimeSpan.Zero
                    ? await Task.WhenAny(allDone, leaseLostTcs.Task).ConfigureAwait(false)
                    : await Task.WhenAny(allDone, leaseLostTcs.Task, Task.Delay(_options.GracefulShutdownTimeout)).ConfigureAwait(false);
                fatalException ??= electionFailure;
                if (completed != allDone && !leaseLostTcs.Task.IsCompleted)
                {
                    Logger.LogWarning("Manager graceful shutdown timed out after {Timeout}.", _options.GracefulShutdownTimeout);
                    if (_options.GracefulShutdownTimeout > TimeSpan.Zero)
                    {
                        fatalException ??= new TimeoutException(
                            $"Failed waiting for all runnables to end within grace period of {_options.GracefulShutdownTimeout}.");
                    }
                }
                else if (completed == allDone && allDone.IsFaulted && fatalException is null)
                {
                    var candidate = ExtractFirstException(allDone.Exception);
                    if (candidate is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    {
                        fatalException = candidate;
                    }
                }
            }

            if (!leaseLostTcs.Task.IsCompleted)
            {
                var timeout = _options.GracefulShutdownTimeout;
                if (timeout > TimeSpan.Zero)
                {
                    timeout -= Stopwatch.GetElapsedTime(shutdownStartTs);
                    if (timeout < TimeSpan.Zero) timeout = TimeSpan.Zero;
                }
                await Task.WhenAll(_clusters.OfType<Cluster.Cluster>().Select(c => c.FlushEventsAsync(timeout))).ConfigureAwait(false);
            }
        }
        finally
        {
            // Keep probes and metrics available through workload drain and event delivery.
            TryCancel(probeAndMetricsCts);
            try
            {
                await Task.WhenAll(probeAndMetricsTasks).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                fatalException ??= ex;
            }
        }

        if (fatalException is not null)
        {
            ExceptionDispatchInfo.Capture(fatalException).Throw();
        }
    }

    private async Task WaitForCachesAsync(CancellationToken token)
    {
        var pending = _clusters.Select(c => c.Cache.WaitForCacheSyncAsync(token));
        await foreach (var sync in Task.WhenEach(pending).WithCancellation(token).ConfigureAwait(false))
        {
            if (!await sync.ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException("Failed to sync Manager cache before starting controllers.");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (HealthzServer is IAsyncDisposable hd)
        {
            await hd.DisposeAsync().ConfigureAwait(false);
        }

        if (MetricsServer is not null)
        {
            await MetricsServer.DisposeAsync().ConfigureAwait(false);
        }

        if (WebhookServer is IAsyncDisposable wd)
        {
            await wd.DisposeAsync().ConfigureAwait(false);
        }

        await _cluster.DisposeAsync().ConfigureAwait(false);
    }

    private static async Task SuperviseStartupAsync(Task ready, IEnumerable<Task> tasks, CancellationToken token)
    {
        var pending = new List<Task>(tasks) { ready };
        while (true)
        {
            var done = await Task.WhenAny(pending).WaitAsync(token).ConfigureAwait(false);
            await done.ConfigureAwait(false);
            if (done == ready) return;
            pending.Remove(done);
        }
    }

    private async Task RunTrackedAsync(string name, Func<CancellationToken, Task> startFunc, CancellationToken token)
    {
        try
        {
            await startFunc(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Runnable '{Name}' failed with an unhandled exception.", name);
            throw;
        }
    }

    private static Task WaitForCancellationAsync(CancellationToken token)
    {
        if (token.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        token.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), tcs);
        return tcs.Task;
    }

    private static void TryCancel(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static Exception? ExtractFirstException(AggregateException? agg)
    {
        if (agg is null)
        {
            return null;
        }

        var flattened = agg.Flatten();
        return flattened.InnerExceptions.Count > 0 ? flattened.InnerExceptions[0] : agg;
    }

    private static bool IsBindAddressEnabled(string? bindAddress) =>
        !string.IsNullOrWhiteSpace(bindAddress) && !string.Equals(bindAddress.Trim(), "0", StringComparison.Ordinal);
}
