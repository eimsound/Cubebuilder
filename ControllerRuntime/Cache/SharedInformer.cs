using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using ControllerRuntime.Client;
using k8s;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ControllerRuntime.Cache;

/// <summary>
/// Snapshot returned by an <see cref="IListWatcher{T}"/> list operation.
/// </summary>
public sealed record ListResult<T>(IReadOnlyList<T> Items, string ResourceVersion);

/// <summary>
/// Watch event yielded by an <see cref="IListWatcher{T}"/> watch stream.
/// For <see cref="WatchEventType.Bookmark"/> events, <see cref="Object"/> may be <c>null</c>
/// while <see cref="ResourceVersion"/> carries the bookmark offset without instantiating <typeparamref name="T"/>.
/// </summary>
public sealed record WatchNotification<T>(WatchEventType Type, T? Object, string? ResourceVersion = null);

/// <summary>
/// Abstracts List + Watch operations for <see cref="SharedInformer{T}"/>.
/// </summary>
public interface IListWatcher<T> where T : class, IKubernetesObject<V1ObjectMeta>
{
    Task<ListResult<T>> ListAsync(CancellationToken cancellationToken);

    IAsyncEnumerable<WatchNotification<T>> WatchAsync(
        string resourceVersion,
        CancellationToken cancellationToken);
}

internal interface ICacheWatch
{
    // Discovery can resolve the mapped kind after the informer has been registered.
    CacheObjectOptions? ObjectOptions { get; }
    bool IsNamespaced { get; }
    void ValidateNamespace(NamespacedName? key, string? listNamespace);
}

/// <summary>
/// Thread-safe in-memory indexed store, secondary field indexer, event dispatcher,
/// and List-Watch reflector with ResourceVersion tracking, HTTP 410 Gone relist recovery,
/// periodic local resync, and exponential backoff.
/// Mirrors k8s.io/client-go/tools/cache.SharedIndexInformer.
/// </summary>
public sealed class SharedInformer<T> : IInformer<T>
    where T : class, IKubernetesObject<V1ObjectMeta>
{
    private readonly IListWatcher<T>? _listWatcher;
    private readonly ICacheWatch? _cacheWatch;
    private readonly TimeSpan? _syncPeriod;
    private readonly ILogger _logger;
    private readonly Func<IKubernetesObject<V1ObjectMeta>, IKubernetesObject<V1ObjectMeta>>? _transform;
    private readonly bool _unsafeDisableDeepCopy;
    private readonly Lock _storeLock = new();
    private readonly Dictionary<NamespacedName, T> _store = new();
    private readonly Dictionary<string, SecondaryIndex> _indexes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, HandlerEntry> _handlers = new();
    private readonly TaskCompletionSource<bool> _syncedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private volatile ExceptionDispatchInfo? _terminalFailure;
    private volatile bool _hasSynced;
    private int _started;

    public bool HasSynced => _hasSynced && _terminalFailure is null;

    public SharedInformer(
        IListWatcher<T>? listWatcher = null,
        TimeSpan? syncPeriod = null,
        ILogger? logger = null,
        Func<IKubernetesObject<V1ObjectMeta>, IKubernetesObject<V1ObjectMeta>>? transform = null,
        bool unsafeDisableDeepCopy = false)
    {
        _listWatcher = listWatcher;
        _cacheWatch = listWatcher as ICacheWatch;
        _syncPeriod = syncPeriod;
        _logger = logger ?? NullLogger.Instance;
        _transform = transform;
        _unsafeDisableDeepCopy = unsafeDisableDeepCopy;
    }

    public IDisposable AddEventHandler(
        Action<T>? onAdd = null,
        Action<T, T>? onUpdate = null,
        Action<T>? onDelete = null) =>
        AddEventHandler(new ResourceEventHandlerFuncs<T>
        {
            AddFunc = onAdd,
            UpdateFunc = onUpdate,
            DeleteFunc = onDelete
        });

    public IDisposable AddEventHandler(IResourceEventHandler<T> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var id = Guid.NewGuid();

        List<T>? replay = null;
        HandlerEntry entry;

        lock (_storeLock)
        {
            var hasInitial = _hasSynced && _store.Count > 0;
            entry = new HandlerEntry(handler, initialReplayPending: hasInitial);
            _handlers[id] = entry;
            if (hasInitial)
            {
                replay = _store.Values.Select(CloneObject).ToList();
            }
        }

        if (replay is not null)
        {
            entry.CompleteInitialReplay(replay, SafeInvoke);
        }

        return new HandlerRegistration(() =>
        {
            if (_handlers.TryRemove(id, out var removed))
            {
                removed.Dispose();
            }
        });
    }

    public void AddIndex(string field, Func<T, IEnumerable<string>> extractor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        ArgumentNullException.ThrowIfNull(extractor);

        lock (_storeLock)
        {
            var index = new SecondaryIndex(extractor);
            foreach (var (key, obj) in _store)
            {
                index.IndexObject(key, index.Extract(obj));
            }

            _indexes[field] = index;
        }
    }

    public bool TryGet(NamespacedName key, out T? obj)
    {
        _terminalFailure?.Throw();
        if (_cacheWatch is { IsNamespaced: false })
            key = new NamespacedName(string.Empty, key.Name);
        else
            _cacheWatch?.ValidateNamespace(key, null);

        lock (_storeLock)
        {
            if (_store.TryGetValue(key, out var found))
            {
                obj = CloneForRead(found);
                return true;
            }
        }

        obj = null;
        return false;
    }

    public ListPage<T> List(ListOptions? options = null)
    {
        _terminalFailure?.Throw();
        if (!string.IsNullOrEmpty(options?.Continue))
            throw new NotSupportedException("continue list option is not supported by the cache");
        _cacheWatch?.ValidateNamespace(null, options?.Namespace);

        var labelSelector = options?.GetEffectiveLabelSelector();
        var fieldReqs = options?.GetFieldRequirements() ?? [];

        List<T> candidates;
        lock (_storeLock)
        {
            // Narrow candidates via secondary index when an equality requirement matches an indexed field
            HashSet<NamespacedName>? indexedKeys = null;
            foreach (var req in fieldReqs)
            {
                if (req.EqualsOperator && _indexes.TryGetValue(req.Field, out var index))
                {
                    var matchingKeys = index.Lookup(req.Value);
                    if (indexedKeys is null)
                    {
                        indexedKeys = new HashSet<NamespacedName>(matchingKeys);
                    }
                    else
                    {
                        indexedKeys.IntersectWith(matchingKeys);
                    }
                }
            }

            IEnumerable<KeyValuePair<NamespacedName, T>> source = indexedKeys is not null
                ? indexedKeys.Where(_store.ContainsKey).Select(k => new KeyValuePair<NamespacedName, T>(k, _store[k]))
                : _store;

            candidates = [];
            foreach (var (key, item) in source)
            {
                if (!string.IsNullOrEmpty(options?.Namespace) &&
                    !string.Equals(key.Namespace, options.Namespace, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(labelSelector) &&
                    !LabelSelectorMatcher.Matches(labelSelector, item.Metadata?.Labels))
                {
                    continue;
                }

                if (fieldReqs.Count > 0 &&
                    !FieldSelectorMatcher.Matches(fieldReqs, field => ResolveFieldValuesLocked(item, field)))
                {
                    continue;
                }

                candidates.Add(CloneForRead(item));
                if (options?.Limit is > 0 && candidates.Count >= options.Limit.Value)
                    break;
            }
        }

        // Match controller-runtime's CacheReader even when the result fits within the limit.
        return new ListPage<T>(candidates, string.Empty, "continue-not-supported");
    }

    internal void FaultSync(Exception cause)
    {
        // A sibling can fail after our initial sync task has already completed successfully.
        _terminalFailure = ExceptionDispatchInfo.Capture(cause);
        _syncedTcs.TrySetException(cause);
    }

    public async Task<bool> WaitForSyncAsync(CancellationToken cancellationToken = default)
    {
        _terminalFailure?.Throw();
        var synced = await _syncedTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        _terminalFailure?.Throw();
        return synced;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        if (_listWatcher is null)
        {
            // Push-driven informer (e.g. FakeCache)
            MarkSynced();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            return;
        }

        using var resyncCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task? resyncTask = null;
        if (_syncPeriod is { } period && period > TimeSpan.Zero)
        {
            resyncTask = RunResyncLoopAsync(period, resyncCts.Token);
        }

        var backoff = TimeSpan.FromMilliseconds(100);
        var maxBackoff = TimeSpan.FromSeconds(30);
        string? currentRv = null;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    if (currentRv is null)
                    {
                        var listResult = await _listWatcher.ListAsync(cancellationToken).ConfigureAwait(false);
                        ReplaceStore(listResult.Items, markSynced: true);
                        currentRv = listResult.ResourceVersion ?? string.Empty;
                        backoff = TimeSpan.FromMilliseconds(100);
                    }

                    var watchStart = Environment.TickCount64;
                    var received = false;
                    await foreach (var evt in _listWatcher.WatchAsync(currentRv, cancellationToken).ConfigureAwait(false))
                    {
                        received = true;
                        switch (evt.Type)
                        {
                            case WatchEventType.Added:
                                if (evt.Object is not null)
                                {
                                    ApplyAdded(evt.Object);
                                }

                                break;
                            case WatchEventType.Modified:
                                if (evt.Object is not null)
                                {
                                    ApplyModified(evt.Object);
                                }

                                break;
                            case WatchEventType.Deleted:
                                if (evt.Object is not null)
                                {
                                    ApplyDeleted(evt.Object);
                                }

                                break;
                            case WatchEventType.Bookmark:
                                break;
                            case WatchEventType.Error:
                                throw KubeApiException.Gone("Watch stream returned Error event; relisting.");
                        }

                        var evtRv = evt.ResourceVersion ?? evt.Object?.Metadata?.ResourceVersion;
                        if (!string.IsNullOrEmpty(evtRv))
                        {
                            currentRv = evtRv;
                        }

                        backoff = TimeSpan.FromMilliseconds(100);
                    }
                    if (!received && Environment.TickCount64 - watchStart < 1000)
                        throw new EndOfStreamException("Watch ended immediately without events.");

                    // Normal watch EOF/timeout: resume WatchAsync from currentRv without forcing a full ListAsync.
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (CacheConfigurationException ex)
                {
                    FaultSync(ex);
                    throw;
                }
                catch (Exception ex) when (KubeErrorHelper.IsGone(ex))
                {
                    _logger.LogInformation("Watch expired (410 Gone) for {Type}; relisting immediately.", typeof(T).Name);
                    currentRv = null;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Informer list/watch error for {Type}; retrying after {Delay}.", typeof(T).Name, backoff);
                    try
                    {
                        await Task.Delay(backoff, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    var nextMs = Math.Min(backoff.TotalMilliseconds * 2, maxBackoff.TotalMilliseconds);
                    backoff = TimeSpan.FromMilliseconds(nextMs);
                }
            }
        }
        finally
        {
            _syncedTcs.TrySetCanceled(cancellationToken);
            await resyncCts.CancelAsync().ConfigureAwait(false);
            if (resyncTask is not null)
            {
                try
                {
                    await resyncTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }
    }

    public void MarkSynced()
    {
        lock (_storeLock)
        {
            _hasSynced = true;
        }

        _syncedTcs.TrySetResult(true);
    }

    public void ReplaceStore(IEnumerable<T> items) => ReplaceStore(items, markSynced: false);

    public void ReplaceStore(IEnumerable<T> items, bool markSynced)
    {
        var added = new List<T>();
        var updated = new List<(T Old, T New)>();
        var deleted = new List<T>();
        HandlerEntry[] handlersSnapshot;

        lock (_storeLock)
        {
            var seen = new HashSet<NamespacedName>();
            var prepared = items.Select(PrepareForStore).Select(item => (item, keys: PrepareIndexes(item))).ToList();
            foreach (var (item, keys) in prepared)
            {
                var key = NamespacedName.FromObject(item);
                seen.Add(key);

                if (_store.TryGetValue(key, out var existing))
                {
                    var existingRv = existing.Metadata?.ResourceVersion;
                    var newRv = item.Metadata?.ResourceVersion;
                    _store[key] = item;
                    ReindexLocked(key, keys);
                    if (!string.Equals(existingRv, newRv, StringComparison.Ordinal))
                    {
                        updated.Add((CloneObject(existing), CloneObject(item)));
                    }
                }
                else
                {
                    _store[key] = item;
                    ReindexLocked(key, keys);
                    added.Add(CloneObject(item));
                }
            }

            foreach (var existingKey in _store.Keys.ToList())
            {
                if (!seen.Contains(existingKey))
                {
                    var removed = _store[existingKey];
                    _store.Remove(existingKey);
                    RemoveFromIndexesLocked(existingKey);
                    deleted.Add(CloneObject(removed));
                }
            }

            // Capture handlers atomically with store replacement + sync flag so late handlers replay
            // the populated store without missing items or receiving duplicate initial adds.
            handlersSnapshot = _handlers.Values.ToArray();
            if (markSynced)
            {
                _hasSynced = true;
            }
        }

        if (markSynced)
        {
            _syncedTcs.TrySetResult(true);
        }

        foreach (var item in added)
        {
            DispatchAdd(item, handlersSnapshot);
        }

        foreach (var (oldObj, newObj) in updated)
        {
            DispatchUpdate(oldObj, newObj, handlersSnapshot);
        }

        foreach (var item in deleted)
        {
            DispatchDelete(item, handlersSnapshot);
        }
    }

    public void ApplyAdded(T obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        var prepared = PrepareForStore(obj);
        var key = NamespacedName.FromObject(prepared);
        T? previous;
        HandlerEntry[] handlersSnapshot;

        lock (_storeLock)
        {
            _store.TryGetValue(key, out previous);
            ReindexLocked(key, PrepareIndexes(prepared));
            _store[key] = prepared;
            handlersSnapshot = _handlers.Values.ToArray();
        }

        if (previous is not null)
        {
            DispatchUpdate(CloneObject(previous), CloneObject(prepared), handlersSnapshot);
        }
        else
        {
            DispatchAdd(CloneObject(prepared), handlersSnapshot);
        }
    }

    public void ApplyModified(T obj) => ApplyAdded(obj);

    public void ApplyDeleted(T obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        var cloned = obj.Metadata is null ? CloneObject(obj) : PrepareForStore(obj);
        var key = NamespacedName.FromObject(cloned);
        T? removed = null;
        HandlerEntry[]? handlersSnapshot = null;

        lock (_storeLock)
        {
            if (_store.TryGetValue(key, out var existing))
            {
                _store.Remove(key);
                RemoveFromIndexesLocked(key);
                removed = cloned.Metadata is null ? CloneObject(existing) : cloned;
                handlersSnapshot = _handlers.Values.ToArray();
            }
        }

        if (removed is not null && handlersSnapshot is not null)
        {
            DispatchDelete(CloneObject(removed), handlersSnapshot);
        }
    }

    private async Task RunResyncLoopAsync(TimeSpan period, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(period);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!_hasSynced)
                {
                    continue;
                }

                List<T> snapshot;
                HandlerEntry[] handlersSnapshot;
                lock (_storeLock)
                {
                    if (_store.Count == 0 || _handlers.IsEmpty)
                    {
                        continue;
                    }

                    snapshot = _store.Values.Select(CloneObject).ToList();
                    handlersSnapshot = _handlers.Values.ToArray();
                }

                foreach (var item in snapshot)
                {
                    DispatchUpdate(item, item, handlersSnapshot);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void DispatchAdd(T obj, HandlerEntry[] handlers)
    {
        foreach (var entry in handlers)
        {
            var copy = CloneObject(obj);
            entry.Dispatch(() => entry.Handler.OnAdd(copy), SafeInvoke);
        }
    }

    private void DispatchUpdate(T oldObj, T newObj, HandlerEntry[] handlers)
    {
        foreach (var entry in handlers)
        {
            var oldCopy = CloneObject(oldObj);
            var newCopy = CloneObject(newObj);
            entry.Dispatch(() => entry.Handler.OnUpdate(oldCopy, newCopy), SafeInvoke);
        }
    }

    private void DispatchDelete(T obj, HandlerEntry[] handlers)
    {
        foreach (var entry in handlers)
        {
            var copy = CloneObject(obj);
            entry.Dispatch(() => entry.Handler.OnDelete(copy), SafeInvoke);
        }
    }

    private void SafeInvoke(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Informer event handler threw an unhandled exception for {Type}.", typeof(T).Name);
        }
    }

    private (SecondaryIndex, List<string>)[] PrepareIndexes(T obj) =>
        _indexes.Values.Select(index => (index, index.Extract(obj))).ToArray();

    private static void ReindexLocked(NamespacedName key, (SecondaryIndex, List<string>)[] prepared)
    {
        foreach (var (index, values) in prepared) index.IndexObject(key, values);
    }

    private void RemoveFromIndexesLocked(NamespacedName key)
    {
        foreach (var index in _indexes.Values)
        {
            index.RemoveObject(key);
        }
    }

    private IEnumerable<string> ResolveFieldValuesLocked(T item, string field)
    {
        if (_indexes.TryGetValue(field, out var index))
        {
            return index.Extract(item);
        }

        if (field == "metadata.name")
        {
            return [item.Metadata?.Name ?? string.Empty];
        }

        if (field == "metadata.namespace")
        {
            return [item.Metadata?.NamespaceProperty ?? string.Empty];
        }

        var json = MergeFromPatch.SerializeToJsonObject(item);
        JsonNode? current = json;
        foreach (var segment in field.Split('.'))
        {
            if (current is JsonObject obj && obj.TryGetPropertyValue(segment, out var next))
            {
                current = next;
            }
            else
            {
                return [];
            }
        }

        if (current is JsonValue val)
        {
            return [val.TryGetValue<string>(out var s) ? s : val.ToJsonString()];
        }

        return [];
    }

    private T PrepareForStore(T obj)
    {
        var item = CloneObject(obj);
        var transform = _cacheWatch?.ObjectOptions?.Transform ?? _transform;
        if (transform is null)
        {
            return item;
        }

        var transformed = transform(item)
            ?? throw new InvalidOperationException($"Cache transform returned null for {typeof(T).Name}.");
        if (transformed is not T typed)
        {
            throw new InvalidOperationException(
                $"Cache transform for {typeof(T).Name} returned incompatible type '{transformed.GetType().FullName}'.");
        }

        return typed;
    }

    private T CloneForRead(T obj) =>
        (_cacheWatch?.ObjectOptions?.UnsafeDisableDeepCopy ?? _unsafeDisableDeepCopy) ? obj : CloneObject(obj);

    private static T CloneObject(T obj)
    {
        if (obj is IDeepCopyable<T> typedCopy)
        {
            return typedCopy.DeepCopy();
        }

        if (obj is IDeepCopyable copyable && copyable.DeepCopyObject() is T copied)
        {
            return copied;
        }

        var json = KubeJsonSerializer.Serialize(obj, obj.GetType());
        return KubeJsonSerializer.Deserialize<T>(json)
               ?? throw new InvalidOperationException($"Failed to deep copy {typeof(T).Name}.");
    }

    private sealed class HandlerEntry(IResourceEventHandler<T> handler, bool initialReplayPending)
    {
        private readonly Lock _gate = new();
        private readonly Queue<Action> _queue = new();
        private bool _replaying = initialReplayPending;
        private bool _draining;
        private volatile bool _disposed;

        public IResourceEventHandler<T> Handler => handler;

        public void Dispose() => _disposed = true;

        public void CompleteInitialReplay(List<T> snapshot, Action<Action> safeInvoke)
        {
            foreach (var item in snapshot)
            {
                if (_disposed)
                {
                    return;
                }

                safeInvoke(() => handler.OnAdd(item));
            }

            lock (_gate)
            {
                _replaying = false;
                if (_draining || _queue.Count == 0)
                {
                    return;
                }

                _draining = true;
            }

            DrainQueue(safeInvoke);
        }

        public void Dispatch(Action action, Action<Action> safeInvoke)
        {
            if (_disposed)
            {
                return;
            }

            lock (_gate)
            {
                if (_replaying || _draining)
                {
                    _queue.Enqueue(action);
                    return;
                }

                _draining = true;
            }

            safeInvoke(action);
            DrainQueue(safeInvoke);
        }

        private void DrainQueue(Action<Action> safeInvoke)
        {
            while (true)
            {
                Action next;
                lock (_gate)
                {
                    if (_queue.Count == 0 || _disposed)
                    {
                        _queue.Clear();
                        _draining = false;
                        return;
                    }

                    next = _queue.Dequeue();
                }

                safeInvoke(next);
            }
        }
    }

    private sealed class SecondaryIndex(Func<T, IEnumerable<string>> extractor)
    {
        private readonly Dictionary<string, HashSet<NamespacedName>> _byValue = new(StringComparer.Ordinal);
        private readonly Dictionary<NamespacedName, List<string>> _byKey = new();

        public List<string> Extract(T obj) =>
            (extractor(CloneObject(obj)) ?? []).Where(v => v is not null).Distinct(StringComparer.Ordinal).ToList();

        public void IndexObject(NamespacedName key, List<string> values)
        {
            RemoveObject(key);
            if (values.Count == 0)
            {
                return;
            }

            _byKey[key] = values;
            foreach (var value in values)
            {
                if (!_byValue.TryGetValue(value, out var set))
                {
                    set = [];
                    _byValue[value] = set;
                }

                set.Add(key);
            }
        }

        public void RemoveObject(NamespacedName key)
        {
            if (!_byKey.Remove(key, out var oldValues))
            {
                return;
            }

            foreach (var value in oldValues)
            {
                if (_byValue.TryGetValue(value, out var set))
                {
                    set.Remove(key);
                    if (set.Count == 0)
                    {
                        _byValue.Remove(value);
                    }
                }
            }
        }

        public IReadOnlyCollection<NamespacedName> Lookup(string value) =>
            _byValue.TryGetValue(value, out var set) ? set : Array.Empty<NamespacedName>();
    }

    private sealed class HandlerRegistration(Action unregister) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                unregister();
            }
        }
    }
}
