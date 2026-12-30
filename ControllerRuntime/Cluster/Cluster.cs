using ControllerRuntime.Cache;
using ControllerRuntime.Client;
using ControllerRuntime.Manager;
using ControllerRuntime.Recorder;
using k8s;
using KubeMachinery.Schema;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ControllerRuntime.Cluster;

/// <summary>Shared connection options for a standalone cluster or a manager. Injected resources remain caller-owned.</summary>
public class ClusterOptions
{
    public Scheme? Scheme { get; set; }
    /// <summary>Direct client. Supply a matching cache unless using an in-memory fake.</summary>
    public IKubeClient? Client { get; set; }
    public ICache? Cache { get; set; }
    public CacheOptions? CacheOptions { get; set; }
    /// <summary>Preconfigured HTTP client, including authentication and TLS. The configuration supplies the API server URI.</summary>
    public HttpClient? HttpClient { get; set; }
    public KubeTransportOptions? TransportOptions { get; set; }
    public IRestMapper? RestMapper { get; set; }
    public IList<Type>? UncachedTypes { get; set; }
    public bool CacheUnstructured { get; set; }
    public ILoggerFactory? LoggerFactory { get; set; }
    public IEventRecorder? EventRecorder { get; set; }
    public EventRecorderOptions? EventRecorderOptions { get; set; }
    public TimeSpan GracefulShutdownTimeout { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// A Kubernetes connection with a shared informer cache. Start it once and await
/// Cache.WaitForCacheSyncAsync before reading, or register it with a manager.
/// Config, HttpClient and RestMapper can be absent when the direct client is injected.
/// </summary>
public interface ICluster : IRunnable, IAsyncDisposable
{
    KubernetesClientConfiguration? Config { get; }
    HttpClient? HttpClient { get; }
    Scheme Scheme { get; }
    IKubeClient Client { get; }
    IReader ApiReader { get; }
    ICache Cache { get; }
    IFieldIndexer FieldIndexer { get; }
    IRestMapper? RestMapper { get; }
    ILoggerFactory LoggerFactory { get; }
    ILogger Logger { get; }
    IEventRecorder GetEventRecorderFor(string name);
}

/// <summary>Standalone connection corresponding to controller-runtime/pkg/cluster.</summary>
public sealed class Cluster : ICluster
{
    private readonly KubeHttpTransport? _transport;
    private readonly IDisposable? _ownedCache;
    private readonly IEventRecorder? _recorder;
    private readonly EventRecorderOptions? _recorderOptions;
    private readonly TimeSpan _shutdownTimeout;
    private readonly Dictionary<string, KubeEventRecorder> _recorders = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private bool _started;
    private bool _disposed;

    public KubernetesClientConfiguration? Config { get; }
    public HttpClient? HttpClient { get; }
    public Scheme Scheme { get; }
    public IKubeClient Client { get; }
    internal IKubeClient DirectClient { get; }
    public IReader ApiReader => DirectClient;
    public ICache Cache { get; }
    public IFieldIndexer FieldIndexer => Cache;
    public IRestMapper? RestMapper { get; }
    public ILoggerFactory LoggerFactory { get; }
    public ILogger Logger { get; }

    public Cluster(KubernetesClientConfiguration? config = null, ClusterOptions? options = null)
    {
        options ??= new ClusterOptions();
        Scheme = options.Scheme ?? options.Client?.Scheme ?? Scheme.CreateDefault();
        LoggerFactory = options.LoggerFactory ?? NullLoggerFactory.Instance;
        Logger = LoggerFactory.CreateLogger<Cluster>();
        _recorder = options.EventRecorder;
        _recorderOptions = options.EventRecorderOptions;
        _shutdownTimeout = options.GracefulShutdownTimeout;

        try
        {
            if (options.Client is { } direct)
            {
                Config = config;
                HttpClient = options.HttpClient;
                DirectClient = direct;
                RestMapper = options.RestMapper ?? (direct as KubernetesApiClient)?.RestMapper ?? options.CacheOptions?.RestMapper;
                Cache = options.Cache ?? (direct is InMemoryFakeClient fake
                    ? new FakeCache(fake, LoggerFactory)
                    : throw new InvalidOperationException("A custom non-fake client requires a matching cache."));
            }
            else
            {
                Config = config ?? Ctrl.GetConfig();
                _transport = options.HttpClient is { } http
                    ? new KubeHttpTransport(http, new Uri(Config.Host, UriKind.Absolute), options.TransportOptions)
                    : new KubeHttpTransport(Config, options: options.TransportOptions);
                HttpClient = _transport.HttpClient;
                RestMapper = options.RestMapper ?? options.CacheOptions?.RestMapper ?? new DynamicRestMapper(_transport);
                DirectClient = new KubernetesApiClient(_transport, Scheme, RestMapper);
                Cache = options.Cache ?? new InformerCache(_transport, Scheme, options.CacheOptions, LoggerFactory, RestMapper);
            }

            if (options.Cache is null) _ownedCache = Cache as IDisposable;
            Client = new DelegatingClient(DirectClient, Cache, options.UncachedTypes, options.CacheUnstructured);
        }
        catch
        {
            DisposeResources();
            throw;
        }
    }

    public IEventRecorder GetEventRecorderFor(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_recorder is not null) return _recorder;
            if (!_recorders.TryGetValue(name, out var recorder))
            {
                recorder = new KubeEventRecorder(DirectClient, name, _recorderOptions, LoggerFactory.CreateLogger<KubeEventRecorder>());
                _recorders.Add(name, recorder);
            }
            return recorder;
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) =>
        RunAsync(cancellationToken, flushOnStop: true);

    // A manager defers the flush until all event producers have drained.
    internal async Task RunAsync(CancellationToken cancellationToken, bool flushOnStop)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started) throw new InvalidOperationException("Cluster has already been started.");
            _started = true;
        }

        try
        {
            await Cache.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            if (flushOnStop) await FlushEventsAsync(_shutdownTimeout).ConfigureAwait(false);
        }
    }

    internal async Task FlushEventsAsync(TimeSpan timeout)
    {
        if (timeout == TimeSpan.Zero) return;
        KubeEventRecorder[] recorders;
        lock (_gate)
        {
            recorders = _recorder is KubeEventRecorder custom ? [custom] : [.. _recorders.Values];
        }
        if (recorders.Length == 0) return;

        using var deadline = timeout > TimeSpan.Zero ? new CancellationTokenSource(timeout) : null;
        try
        {
            var token = deadline?.Token ?? CancellationToken.None;
            await Task.WhenAll(recorders.Select(r => r.FlushAsync(token))).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline?.IsCancellationRequested == true)
        {
            Logger.LogWarning("Timed out flushing in-flight Kubernetes Events during shutdown.");
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return ValueTask.CompletedTask;
            _disposed = true;
        }

        foreach (var recorder in _recorders.Values) recorder.Dispose();
        DisposeResources();
        return ValueTask.CompletedTask;
    }

    private void DisposeResources()
    {
        _ownedCache?.Dispose();
        if (_transport is not null)
        {
            (DirectClient as IDisposable)?.Dispose();
            _transport.Dispose();
        }
    }
}
