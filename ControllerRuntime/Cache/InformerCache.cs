using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading.Channels;
using ControllerRuntime.Client;
using k8s;
using k8s.Models;
using KubeMachinery.Annotations;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ControllerRuntime.Cache;

/// <summary>
/// Thrown when <see cref="ICache"/> read operations (<c>GetAsync</c>/<c>ListAsync</c>) are invoked before <c>StartAsync</c>.
/// Mirrors <c>sigs.k8s.io/controller-runtime/pkg/cache.ErrCacheNotStarted</c>.
/// </summary>
public sealed class CacheNotStartedException()
    : InvalidOperationException("The cache is not started, cannot read objects.");

/// <summary>Invalid cache configuration detected when resolving a watch scope.</summary>
public sealed class CacheConfigurationException(string message, string parameterName)
    : ArgumentException(message, parameterName);

/// <summary>
/// Per-namespace selector configuration for <see cref="CacheOptions"/>.
/// </summary>
public sealed class CacheNamespaceConfig
{
    public string? LabelSelector { get; set; }
    public string? FieldSelector { get; set; }
}

/// <summary>
/// Per-object cache configuration overriding <see cref="CacheOptions"/> defaults for a specific resource type.
/// Mirrors <c>sigs.k8s.io/controller-runtime/pkg/cache.ByObject</c>.
/// </summary>
public sealed class CacheObjectOptions
{
    public IDictionary<string, CacheNamespaceConfig>? Namespaces { get; set; }
    public string? LabelSelector { get; set; }
    public string? FieldSelector { get; set; }
    public Func<IKubernetesObject<V1ObjectMeta>, IKubernetesObject<V1ObjectMeta>>? Transform { get; set; }
    public bool UnsafeDisableDeepCopy { get; set; }
}

/// <summary>
/// Built-in cache object transforms for reducing informer memory footprint.
/// Mirrors <c>sigs.k8s.io/controller-runtime/pkg/cache.TransformStripManagedFields</c>.
/// </summary>
public static class CacheTransforms
{
    public static IKubernetesObject<V1ObjectMeta> StripManagedFields(IKubernetesObject<V1ObjectMeta> obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        if (obj is UnstructuredObject unstructured)
        {
            unstructured.RemoveNestedField("metadata", "managedFields");
            return obj;
        }

        if (obj.Metadata?.ManagedFields is not null)
        {
            obj.Metadata.ManagedFields = null;
        }

        return obj;
    }
}

/// <summary>
/// Configuration for <see cref="InformerCache"/>.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/cache.Options.
/// </summary>
public sealed class CacheOptions
{
    public const string AllNamespaces = "";

    public IDictionary<string, CacheNamespaceConfig>? DefaultNamespaces { get; set; }
    public int ListPageSize { get; set; } = 500;
    public int MinWatchTimeoutSeconds { get; set; } = 300;
    public int MaxWatchTimeoutSeconds { get; set; } = 600;
    public TimeSpan WatchReadTimeout { get; set; } = TimeSpan.FromMinutes(11);
    public int WatchChannelCapacity { get; set; } = 256;
    public TimeSpan? SyncPeriod { get; set; } = TimeSpan.FromHours(10);
    public string? DefaultLabelSelector { get; set; }
    public string? DefaultFieldSelector { get; set; }
    public Func<IKubernetesObject<V1ObjectMeta>, IKubernetesObject<V1ObjectMeta>>? DefaultTransform { get; set; }
    public IDictionary<Type, CacheObjectOptions>? ByObject { get; set; }
    public IRestMapper? RestMapper { get; set; }
}

/// <summary>
/// Kubernetes List-Watch informer cache managing one <see cref="SharedInformer{T}"/> per resource type.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/cache.informerCache.
/// </summary>
public sealed class InformerCache : ICache, IDisposable
{
    private readonly KubeHttpTransport _transport;
    private readonly bool _ownsTransport;
    private readonly Scheme _scheme;
    private readonly CacheOptions _options;
    private readonly IReadOnlyDictionary<GroupVersionKind, CacheObjectOptions> _byGvk;
    private readonly IRestMapper _restMapper;
    private readonly ILoggerFactory _loggerFactory;
    private sealed record Registration(IInformer Informer, ICacheWatch Watcher, Action<Exception> FaultSync);
    private readonly ConcurrentDictionary<(Type Type, GroupVersionKind? Gvk), Registration> _informers = new();
    private readonly Lock _lifecycleLock = new();
    private readonly List<Task> _runningTasks = [];

    private CancellationToken _cacheCancellationToken;
    private readonly TaskCompletionSource<ExceptionDispatchInfo> _failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _started;

    public InformerCache(KubernetesClientConfiguration config, Scheme? scheme = null,
        CacheOptions? options = null, ILoggerFactory? loggerFactory = null, IRestMapper? restMapper = null)
        : this(new KubeHttpTransport(config), scheme, options, loggerFactory, restMapper) => _ownsTransport = true;

    public InformerCache(HttpClient client, Uri baseUri, Scheme? scheme = null,
        CacheOptions? options = null, ILoggerFactory? loggerFactory = null, IRestMapper? restMapper = null)
        : this(new KubeHttpTransport(client, baseUri), scheme, options, loggerFactory, restMapper) { }

    public InformerCache(IKubernetes kubernetes, Scheme? scheme = null,
        CacheOptions? options = null, ILoggerFactory? loggerFactory = null, IRestMapper? restMapper = null)
        : this(new KubeHttpTransport(kubernetes), scheme, options, loggerFactory, restMapper) { }

    public InformerCache(
        KubeHttpTransport transport,
        Scheme? scheme = null,
        CacheOptions? options = null,
        ILoggerFactory? loggerFactory = null,
        IRestMapper? restMapper = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _transport = transport;
        _scheme = scheme ?? Scheme.CreateDefault();
        _options = options ?? new CacheOptions();
        _byGvk = IndexByObjectOptions(_scheme, _options);
        _restMapper = _options.RestMapper ?? restMapper ?? new DynamicRestMapper(_transport);
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
    }

    private static Dictionary<GroupVersionKind, CacheObjectOptions> IndexByObjectOptions(Scheme scheme, CacheOptions options)
    {
        var byGvk = new Dictionary<GroupVersionKind, CacheObjectOptions>();
        if (options.ByObject is null) return byGvk;

        foreach (var (type, objectOptions) in options.ByObject)
        {
            if (!scheme.TryGetGvk(type, out var gvk) && !KubernetesRestHelper.TryInferGvk(type, null, out gvk))
            {
                // An unregistered UnstructuredObject is the fallback for unconfigured kinds.
                if (type == typeof(UnstructuredObject)) continue;
                throw new CacheConfigurationException(
                    $"Cannot determine the GroupVersionKind for ByObject type '{type.FullName}'.", nameof(options));
            }

            if (!byGvk.TryAdd(gvk, objectOptions))
            {
                throw new CacheConfigurationException(
                    $"Multiple ByObject entries configure the same GroupVersionKind '{gvk}'.", nameof(options));
            }

            if (objectOptions.Namespaces is not null &&
                ((scheme.TryGetEntry(gvk, out var entry) && entry.Scope == ResourceScope.Cluster)
                 || type.GetCustomAttribute<KubebuilderResourceAttribute>()?.ScopeValue == ResourceScope.Cluster))
            {
                throw new CacheConfigurationException(
                    $"Type '{type.Name}' is cluster-scoped (not namespaced), but its ByObject.Namespaces setting is not null.",
                    nameof(options));
            }
        }

        return byGvk;
    }

    public void Dispose()
    {
        if (_ownsTransport)
        {
            _transport.Dispose();
        }
    }

    public Task<IInformer<T>> GetInformerAsync<T>(CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta> =>
        GetInformerCoreAsync<T>(null, cancellationToken);

    public Task<IInformer<UnstructuredObject>> GetInformerAsync(GroupVersionKind gvk, CancellationToken cancellationToken = default) =>
        GetInformerCoreAsync<UnstructuredObject>(gvk, cancellationToken);

    private async Task<IInformer<T>> GetInformerCoreAsync<T>(GroupVersionKind? gvk, CancellationToken cancellationToken)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var informer = GetOrCreateInformer<T>(gvk);
        if (_started && !informer.HasSynced)
        {
            await WaitForInformerAsync(informer, cancellationToken).ConfigureAwait(false);
        }

        return informer;
    }

    public Task IndexFieldAsync<T>(
        string field,
        Func<T, IEnumerable<string>> extractor,
        CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var informer = GetOrCreateInformer<T>();
        informer.AddIndex(field, extractor);
        return Task.CompletedTask;
    }

    public async Task<T> GetAsync<T>(NamespacedName key, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var informer = await GetReadInformerAsync<T>(null, key, null, cancellationToken).ConfigureAwait(false);
        if (informer.TryGet(key, out var obj) && obj is not null)
        {
            return obj;
        }

        var gvk = _scheme.TryGetGvk(typeof(T), out var foundGvk) ? foundGvk : new GroupVersionKind("", "", typeof(T).Name);
        throw KubeApiException.NotFound(gvk.Kind, key.ToString());
    }

    public async Task<IReadOnlyList<T>> ListAsync<T>(ListOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var informer = await GetReadInformerAsync<T>(null, null, options?.Namespace, cancellationToken).ConfigureAwait(false);
        return informer.List(options);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        using var internalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_lifecycleLock)
        {
            if (_started)
            {
                return;
            }

            _started = true;
            _cacheCancellationToken = internalCts.Token;
            foreach (var registration in _informers.Values)
            {
                if (_failure.Task.IsCompleted) break;
                _runningTasks.Add(RunInformerAsync(registration.Informer));
            }
        }

        try
        {
            await _failure.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }

        await internalCts.CancelAsync().ConfigureAwait(false);
        Task[] tasks;
        lock (_lifecycleLock)
        {
            tasks = [.. _runningTasks];
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        ThrowIfFailed();
    }

    private async Task RunInformerAsync(IInformer informer)
    {
        try
        {
            await informer.StartAsync(_cacheCancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_cacheCancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            FailCache(ex);
        }
    }

    private void FailCache(Exception cause)
    {
        lock (_lifecycleLock)
        {
            if (_failure.Task.IsCompleted) return;

            // Fault direct handles before waking StartAsync to cancel the LIST requests.
            // The same lock prevents a new informer slipping past ThrowIfFailed during publication.
            foreach (var registration in _informers.Values)
                registration.FaultSync(cause);
            _failure.SetResult(ExceptionDispatchInfo.Capture(cause));
        }
    }

    private void ThrowIfFailed()
    {
        if (_failure.Task.IsCompletedSuccessfully)
        {
            _failure.Task.Result.Throw();
        }
    }

    private async Task<bool> WaitForInformerAsync(IInformer informer, CancellationToken cancellationToken)
    {
        ThrowIfFailed();
        var synced = await informer.WaitForSyncAsync(cancellationToken).ConfigureAwait(false);
        ThrowIfFailed();
        return synced;
    }

    public async Task<bool> WaitForCacheSyncAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfFailed();
        foreach (var registration in _informers.Values)
        {
            var synced = await WaitForInformerAsync(registration.Informer, cancellationToken).ConfigureAwait(false);
            if (!synced)
            {
                return false;
            }
        }

        return true;
    }

    public async Task<UnstructuredObject> GetAsync(NamespacedName key, UnstructuredObject target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        var informer = await GetReadInformerAsync<UnstructuredObject>(
            target.GroupVersionKind, key, null, cancellationToken).ConfigureAwait(false);
        if (!informer.TryGet(key, out var found) || found is null)
            throw KubeApiException.NotFound(target.Kind, key.ToString());
        target.Content = found.Content;
        return target;
    }

    public async Task<IReadOnlyList<UnstructuredObject>> ListAsync(GroupVersionKind gvk, ListOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var informer = await GetReadInformerAsync<UnstructuredObject>(
            gvk, null, options?.Namespace, cancellationToken).ConfigureAwait(false);
        return informer.List(options);
    }

    private async Task<SharedInformer<T>> GetReadInformerAsync<T>(
        GroupVersionKind? gvk, NamespacedName? key, string? listNamespace, CancellationToken cancellationToken)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        EnsureStarted();
        var watcher = _informers.TryGetValue((typeof(T), gvk), out var existing)
            ? (KubernetesListWatcher<T>)existing.Watcher
            : CreateWatcher<T>(gvk);

        // Resolve before registration so an unknown kind cannot start a LIST or WATCH.
        if (watcher.NeedsDiscovery)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cacheCancellationToken);
            try
            {
                await watcher.EnsureResolvedAsync(linked.Token).ConfigureAwait(false);
            }
            catch (CacheConfigurationException ex)
            {
                FailCache(ex);
                ThrowIfFailed();
                throw;
            }
            catch (OperationCanceledException)
            {
                ThrowIfFailed();
                throw;
            }
        }

        if (key is { } name)
            KubernetesRestHelper.ValidateKey(name, watcher.IsNamespaced);
        if (watcher.IsNamespaced) watcher.ValidateNamespace(key, listNamespace);

        var informer = GetOrCreateInformer(gvk, watcher);
        await WaitForInformerAsync(informer, cancellationToken).ConfigureAwait(false);
        return informer;
    }

    private void EnsureStarted()
    {
        lock (_lifecycleLock)
        {
            ThrowIfFailed();
            if (!_started)
            {
                throw new CacheNotStartedException();
            }
        }
    }

    private KubernetesListWatcher<T> CreateWatcher<T>(GroupVersionKind? gvk)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        if (typeof(T) == typeof(UnstructuredObject) && (gvk is null || string.IsNullOrWhiteSpace(gvk.Value.Kind) || string.IsNullOrWhiteSpace(gvk.Value.Version)))
            throw new ArgumentException("Unstructured informers require a GroupVersionKind.", nameof(gvk));
        return new KubernetesListWatcher<T>(_transport, _scheme, _options, gvk, _restMapper, _byGvk);
    }

    private SharedInformer<T> GetOrCreateInformer<T>(GroupVersionKind? gvk = null, KubernetesListWatcher<T>? watcher = null)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        lock (_lifecycleLock)
        {
            ThrowIfFailed();
            var key = (typeof(T), gvk);
            if (_informers.TryGetValue(key, out var existing)) return (SharedInformer<T>)existing.Informer;
            watcher ??= CreateWatcher<T>(gvk);
            var informer = new SharedInformer<T>(
                watcher,
                _options.SyncPeriod,
                _loggerFactory.CreateLogger<SharedInformer<T>>(),
                _options.DefaultTransform);
            _informers[key] = new Registration(informer, watcher, informer.FaultSync);
            if (_started)
            {
                _runningTasks.Add(RunInformerAsync(informer));
            }

            return informer;
        }
    }

    private sealed record WatchScope(string? Namespace, string? LabelSelector, string? FieldSelector);

    internal sealed class KubernetesListWatcher<T> : IListWatcher<T>, ICacheWatch
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        private readonly KubeHttpTransport _transport;
        private readonly IRestMapper? _restMapper;
        private readonly CacheOptions _options;
        private readonly IReadOnlyDictionary<GroupVersionKind, CacheObjectOptions> _byGvk;
        private readonly GroupVersionKind _requestedGvk;
        public CacheObjectOptions? ObjectOptions { get; private set; }
        private readonly SemaphoreSlim _resolveLock = new(1, 1);
        private readonly ConcurrentDictionary<string, string> _namespaceRvs = new(StringComparer.Ordinal);
        private RestMapping _mapping;
        private List<WatchScope> _scopes = [];
        private volatile bool _needsDiscovery;

        public KubernetesListWatcher(
            KubeHttpTransport transport,
            Scheme scheme,
            CacheOptions options,
            GroupVersionKind? gvk = null,
            IRestMapper? restMapper = null,
            IReadOnlyDictionary<GroupVersionKind, CacheObjectOptions>? byGvk = null)
        {
            _transport = transport;
            _options = options;
            _restMapper = restMapper;
            if (options.ListPageSize < 0 ||
                options.MinWatchTimeoutSeconds <= 0 || options.MaxWatchTimeoutSeconds < options.MinWatchTimeoutSeconds ||
                options.WatchReadTimeout <= TimeSpan.Zero || options.WatchChannelCapacity <= 0)
                throw new ArgumentOutOfRangeException(nameof(options));
            _byGvk = byGvk ?? IndexByObjectOptions(scheme, options);
            if (gvk is { } kind
                ? scheme.TryGetEntry(kind, out var entry)
                : scheme.TryGetEntry(typeof(T), out entry))
            {
                _requestedGvk = entry.Gvk;
                SetMapping(new RestMapping(entry.Gvk, entry.Gvr, entry.Scope, entry.HasStatusSubresource));
                return;
            }

            if (gvk.HasValue)
                _requestedGvk = gvk.Value;
            else if (!KubernetesRestHelper.TryInferGvk(typeof(T), null, out _requestedGvk))
                throw new KeyNotFoundException($"Type '{typeof(T).FullName}' is not registered in Scheme.");

            if (_restMapper is null)
                throw new KeyNotFoundException($"No REST mapping found for '{_requestedGvk}'.");

            _needsDiscovery = true;
        }

        private CacheObjectOptions? ResolveObjectOptions(GroupVersionKind gvk)
        {
            if (!_byGvk.TryGetValue(gvk, out var objectOptions) && typeof(T) == typeof(UnstructuredObject))
                _options.ByObject?.TryGetValue(typeof(T), out objectOptions);
            return objectOptions;
        }

        private void SetMapping(RestMapping mapping)
        {
            var objectOptions = ResolveObjectOptions(mapping.Gvk);
            _scopes = BuildWatchScopes(mapping, _options, objectOptions);
            ObjectOptions = objectOptions;
            _mapping = mapping;
        }

        public void ValidateNamespace(NamespacedName? key, string? listNamespace)
        {
            if (!IsNamespaced) return;
            var ns = key?.Namespace ?? listNamespace;
            if (string.IsNullOrEmpty(ns) && !key.HasValue) return;
            if (_scopes.Exists(scope => scope.Namespace is null || scope.Namespace == ns)) return;

            var operation = key.HasValue ? $"get {key}" : $"list {ns}";
            throw new InvalidOperationException($"Unable to {operation} because of unknown namespace for the cache.");
        }

        internal bool NeedsDiscovery => _needsDiscovery;
        public bool IsNamespaced => _mapping.IsNamespaced;

        internal async Task EnsureResolvedAsync(CancellationToken cancellationToken)
        {
            if (!_needsDiscovery || _restMapper is null)
            {
                return;
            }

            await _resolveLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!_needsDiscovery)
                {
                    return;
                }

                var mapping = await _restMapper.TryMapAsync(_requestedGvk, cancellationToken).ConfigureAwait(false)
                    ?? throw new KeyNotFoundException($"No REST mapping found for '{_requestedGvk}'.");
                SetMapping(mapping);
                _needsDiscovery = false;
            }
            finally
            {
                _resolveLock.Release();
            }
        }

        public async Task<ListResult<T>> ListAsync(CancellationToken cancellationToken)
        {
            await EnsureResolvedAsync(cancellationToken).ConfigureAwait(false);

            if (_scopes.Count == 1)
            {
                var (items, rv) = await ListSingleScopeAsync(_scopes[0], cancellationToken).ConfigureAwait(false);
                _namespaceRvs[_scopes[0].Namespace ?? string.Empty] = rv;

                return new ListResult<T>(items, rv);
            }

            var allItems = new List<T>();
            var latestRv = string.Empty;
            long maxNumericRv = -1;

            foreach (var scope in _scopes)
            {
                var (items, rv) = await ListSingleScopeAsync(scope, cancellationToken).ConfigureAwait(false);
                _namespaceRvs[scope.Namespace ?? string.Empty] = rv;

                allItems.AddRange(items);
                if (long.TryParse(rv, out var parsedRv))
                {
                    if (parsedRv > maxNumericRv)
                    {
                        maxNumericRv = parsedRv;
                        latestRv = rv;
                    }
                }
                else if (!string.IsNullOrEmpty(rv) && maxNumericRv < 0)
                {
                    latestRv = rv;
                }
            }

            return new ListResult<T>(allItems, latestRv);
        }

        public async IAsyncEnumerable<WatchNotification<T>> WatchAsync(
            string resourceVersion,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await EnsureResolvedAsync(cancellationToken).ConfigureAwait(false);

            var source = _scopes.Count == 1
                ? WatchSingleScopeAsync(_scopes[0], resourceVersion, cancellationToken)
                : WatchMultiNamespaceAsync(resourceVersion, cancellationToken);

            await foreach (var notification in source.ConfigureAwait(false))
            {
                yield return notification;
            }
        }

        private async Task<(List<T> Items, string ResourceVersion)> ListSingleScopeAsync(
            WatchScope scope,
            CancellationToken cancellationToken)
        {
            var path = KubernetesRestHelper.BuildCollectionPath(_mapping.Gvr, scope.Namespace);
            var pageSize = _options.ListPageSize;
            List<T>? allItems = null;
            string? continueToken = null;
            var finalRv = string.Empty;

            while (true)
            {
                List<T> pageItems;
                string pageRv;
                string? nextContinue;
                try
                {
                    (pageItems, pageRv, nextContinue) = await FetchListPageAsync(
                        path,
                        scope,
                        pageSize,
                        continueToken,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (continueToken is not null && KubeErrorHelper.IsGone(ex))
                {
                    // Continue token expired mid-pagination: fall back to an unpaginated full relist
                    // matching k8s.io/client-go/tools/pager.
                    var (fallbackItems, fallbackRv, _) = await FetchListPageAsync(
                        path,
                        scope,
                        pageSize: 0,
                        continueToken: null,
                        cancellationToken).ConfigureAwait(false);
                    return (fallbackItems, fallbackRv);
                }

                if (allItems is null)
                    allItems = pageItems;
                else
                    allItems.AddRange(pageItems);
                if (string.IsNullOrEmpty(finalRv) && !string.IsNullOrEmpty(pageRv))
                {
                    finalRv = pageRv;
                }

                if (pageSize <= 0 || string.IsNullOrEmpty(nextContinue))
                {
                    break;
                }

                continueToken = nextContinue;
            }

            return (allItems, finalRv);
        }

        private async Task<(List<T> Items, string ResourceVersion, string? ContinueToken)> FetchListPageAsync(
            string path,
            WatchScope scope,
            int pageSize,
            string? continueToken,
            CancellationToken cancellationToken)
        {
            var query = new List<KeyValuePair<string, string>>();
            if (!string.IsNullOrWhiteSpace(scope.LabelSelector))
            {
                query.Add(new("labelSelector", scope.LabelSelector));
            }

            if (!string.IsNullOrWhiteSpace(scope.FieldSelector))
            {
                query.Add(new("fieldSelector", scope.FieldSelector));
            }

            if (pageSize > 0)
            {
                query.Add(new("limit", pageSize.ToString(CultureInfo.InvariantCulture)));
            }

            if (!string.IsNullOrEmpty(continueToken))
            {
                query.Add(new("continue", continueToken));
            }

            return await KubernetesRestHelper.GetStreamedAsync(_transport, path, query,
                new ListPageReader<T>(_mapping.Gvk).ReadAsync, cancellationToken,
                new RestResource(_mapping.Gvk, typeof(T))).ConfigureAwait(false);
        }

        private async IAsyncEnumerable<WatchNotification<T>> WatchSingleScopeAsync(
            WatchScope scope,
            string resourceVersion,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var path = KubernetesRestHelper.BuildCollectionPath(_mapping.Gvr, scope.Namespace);
            var query = new List<KeyValuePair<string, string>>
            {
                new("watch", "true"),
                new("timeoutSeconds", Random.Shared.NextInt64(_options.MinWatchTimeoutSeconds,
                    (long)_options.MaxWatchTimeoutSeconds + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new("allowWatchBookmarks", "true")
            };

            if (!string.IsNullOrEmpty(resourceVersion))
            {
                query.Add(new("resourceVersion", resourceVersion));
            }

            if (!string.IsNullOrWhiteSpace(scope.LabelSelector))
            {
                query.Add(new("labelSelector", scope.LabelSelector));
            }

            if (!string.IsNullOrWhiteSpace(scope.FieldSelector))
            {
                query.Add(new("fieldSelector", scope.FieldSelector));
            }

            using var response = await KubernetesRestHelper.SendAsync(
                _transport,
                HttpMethod.Get,
                path,
                query,
                new RestResource(_mapping.Gvk, typeof(T)),
                completionOption: HttpCompletionOption.ResponseHeadersRead,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var serializer = _transport.Media.ResponseSerializer(response.Content, watch: true).StreamSerializer
                ?? throw new MediaTypeNegotiationException(response.Content.Headers.ContentType?.MediaType ?? "", isStream: true);
            using var reader = serializer.Framer.CreateFrameReader(stream, leaveOpen: true);

            while (!cancellationToken.IsCancellationRequested)
            {
                byte[]? frame;
                try
                {
                    using var read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    read.CancelAfter(_options.WatchReadTimeout);
                    frame = await reader.ReadFrameAsync(read.Token).AsTask().WaitAsync(read.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    yield break;
                }

                if (frame is null) yield break;

                var (typeStr, objElem) = serializer.DecodeWatchEvent(frame, _mapping.Gvk);
                if (string.Equals(typeStr, "ERROR", StringComparison.OrdinalIgnoreCase))
                {
                    throw KubernetesRestHelper.ParseStatusElement(objElem);
                }

                if (!TryParseWatchEventType(typeStr, out var eventType))
                    throw new InvalidDataException($"Invalid watch event type '{typeStr}'.");

                if (eventType == WatchEventType.Bookmark)
                {
                    string? bookmarkRv = null;
                    if (objElem.ValueKind == JsonValueKind.Object &&
                        objElem.TryGetProperty("metadata", out var bmMeta) &&
                        bmMeta.ValueKind == JsonValueKind.Object &&
                        bmMeta.TryGetProperty("resourceVersion", out var bmRvElem) &&
                        bmRvElem.ValueKind == JsonValueKind.String)
                    {
                        bookmarkRv = bmRvElem.GetString();
                    }

                    yield return new WatchNotification<T>(eventType, default, bookmarkRv);
                    continue;
                }
                var item = WireTypeMeta.Deserialize<T>(objElem, _mapping.Gvk);
                yield return new WatchNotification<T>(eventType, item, item.Metadata?.ResourceVersion);
            }
        }

        private async IAsyncEnumerable<WatchNotification<T>> WatchMultiNamespaceAsync(
            string resourceVersion,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var channel = Channel.CreateBounded<(string Namespace, WatchNotification<T> Event)>(_options.WatchChannelCapacity);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var linkedToken = linkedCts.Token;
            Exception? fatalException = null;

            var tasks = _scopes.Select(scope => Task.Run(async () =>
            {
                var scopeKey = scope.Namespace ?? string.Empty;
                var nsRv = string.IsNullOrEmpty(resourceVersion)
                    ? string.Empty
                    : _namespaceRvs.GetValueOrDefault(scopeKey, resourceVersion);

                try
                {
                    while (!linkedToken.IsCancellationRequested)
                    {
                        var received = false;
                        await foreach (var evt in WatchSingleScopeAsync(scope, nsRv, linkedToken).ConfigureAwait(false))
                        {
                            var rv = evt.ResourceVersion ?? evt.Object?.Metadata?.ResourceVersion;
                            if (!string.IsNullOrEmpty(rv))
                            {
                                nsRv = rv;
                            }

                            received = true;
                            await channel.Writer.WriteAsync((scopeKey, evt), linkedToken).ConfigureAwait(false);
                        }
                        if (!received) await Task.Delay(250, linkedToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (linkedToken.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref fatalException, ex, null);
                    await linkedCts.CancelAsync().ConfigureAwait(false);
                }
            }, CancellationToken.None)).ToArray();

            async Task CompleteChannelAsync()
            {
                try
                {
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }
                finally
                {
                    channel.Writer.TryComplete();
                }
            }

            var completionTask = CompleteChannelAsync();
            try
            {
                await foreach (var (scopeKey, evt) in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                {
                    yield return evt;
                    // Only commit an offset when the consumer requests the next event.
                    var rv = evt.ResourceVersion ?? evt.Object?.Metadata?.ResourceVersion;
                    if (!string.IsNullOrEmpty(rv))
                    {
                        _namespaceRvs[scopeKey] = rv;
                    }
                }
            }
            finally
            {
                await linkedCts.CancelAsync().ConfigureAwait(false);
                try
                {
                    await completionTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (linkedToken.IsCancellationRequested)
                {
                }
            }

            if (fatalException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(fatalException).Throw();
            }
        }

        private static List<WatchScope> BuildWatchScopes(
            RestMapping mapping,
            CacheOptions options,
            CacheObjectOptions? objectOptions = null)
        {
            if (mapping.Scope == ResourceScope.Cluster && objectOptions?.Namespaces is not null)
            {
                throw new CacheConfigurationException(
                    $"Type '{typeof(T).Name}' ({mapping.Gvk}) is cluster-scoped (not namespaced), but its ByObject.Namespaces setting is not null.",
                    nameof(objectOptions));
            }

            var baseLabelSelector = objectOptions?.LabelSelector ?? options.DefaultLabelSelector;
            var baseFieldSelector = objectOptions?.FieldSelector ?? options.DefaultFieldSelector;

            if (mapping.Scope == ResourceScope.Namespaced)
            {
                var effectiveNamespaces = objectOptions is not null
                    ? (objectOptions.Namespaces ?? options.DefaultNamespaces)
                    : options.DefaultNamespaces;

                if (effectiveNamespaces is { Count: > 0 })
                {
                    var allNamespacesExclusion = BuildNamespaceAllExclusionSelector(effectiveNamespaces.Keys);
                    var scopes = new List<WatchScope>(effectiveNamespaces.Count);
                    foreach (var (ns, nsCfg) in effectiveNamespaces)
                    {
                        CacheNamespaceConfig? defaultNsCfg = null;
                        options.DefaultNamespaces?.TryGetValue(ns, out defaultNsCfg);

                        var labelSel = nsCfg?.LabelSelector
                            ?? objectOptions?.LabelSelector
                            ?? defaultNsCfg?.LabelSelector
                            ?? options.DefaultLabelSelector;

                        var fieldSel = nsCfg?.FieldSelector
                            ?? objectOptions?.FieldSelector
                            ?? defaultNsCfg?.FieldSelector
                            ?? options.DefaultFieldSelector;

                        if (string.IsNullOrEmpty(ns) && !string.IsNullOrEmpty(allNamespacesExclusion))
                        {
                            fieldSel = string.IsNullOrWhiteSpace(fieldSel)
                                ? allNamespacesExclusion
                                : $"{allNamespacesExclusion},{fieldSel}";
                        }

                        var targetNs = string.IsNullOrEmpty(ns) ? null : ns;
                        scopes.Add(new WatchScope(targetNs, labelSel, fieldSel));
                    }

                    return scopes;
                }
            }

            return [new WatchScope(null, baseLabelSelector, baseFieldSelector)];
        }

        private static string? BuildNamespaceAllExclusionSelector(ICollection<string> namespaces)
        {
            if (!namespaces.Contains(string.Empty))
            {
                return null;
            }

            var exclusions = namespaces
                .Where(static ns => !string.IsNullOrEmpty(ns))
                .OrderBy(static ns => ns, StringComparer.Ordinal)
                .Select(static ns => $"metadata.namespace!={ns}")
                .ToArray();

            return exclusions.Length == 0 ? null : string.Join(",", exclusions);
        }

        private static bool TryParseWatchEventType(string? raw, out WatchEventType eventType)
        {
            if (string.Equals(raw, "ADDED", StringComparison.OrdinalIgnoreCase))
            {
                eventType = WatchEventType.Added;
                return true;
            }

            if (string.Equals(raw, "MODIFIED", StringComparison.OrdinalIgnoreCase))
            {
                eventType = WatchEventType.Modified;
                return true;
            }

            if (string.Equals(raw, "DELETED", StringComparison.OrdinalIgnoreCase))
            {
                eventType = WatchEventType.Deleted;
                return true;
            }

            if (string.Equals(raw, "BOOKMARK", StringComparison.OrdinalIgnoreCase))
            {
                eventType = WatchEventType.Bookmark;
                return true;
            }

            eventType = default;
            return false;
        }
    }
}
