using ControllerRuntime.Client;
using k8s;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ControllerRuntime.Cache;

/// <summary>
/// In-memory <see cref="ICache"/> backed by <see cref="InMemoryFakeClient"/>.
/// Subscribes to all create/update/delete mutations on the fake client and pushes live watch events
/// to registered <see cref="SharedInformer{T}"/> instances and <see cref="ControllerRuntime.Source.KindSource{T}"/>.
/// </summary>
public sealed class FakeCache : ICache, IDisposable
{
    private readonly InMemoryFakeClient _client;
    private readonly ILoggerFactory _loggerFactory;
    private readonly Dictionary<(Type Type, GroupVersionKind Gvk), IInformer> _informers = new();
    private readonly List<IDisposable> _subscriptions = [];
    private readonly Lock _gate = new();
    private int _disposed;

    public FakeCache(InMemoryFakeClient client, ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
    }

    public Task<IInformer<T>> GetInformerAsync<T>(CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        cancellationToken.ThrowIfCancellationRequested();
        var informer = GetOrCreateInformer<T>();
        return Task.FromResult<IInformer<T>>(informer);
    }

    public Task<IInformer<UnstructuredObject>> GetInformerAsync(GroupVersionKind gvk, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IInformer<UnstructuredObject>>(GetOrCreateInformer<UnstructuredObject>(gvk));
    }

    public Task IndexFieldAsync<T>(
        string field,
        Func<T, IEnumerable<string>> extractor,
        CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        cancellationToken.ThrowIfCancellationRequested();
        var informer = GetOrCreateInformer<T>();
        informer.AddIndex(field, extractor);
        _client.IndexField(field, extractor);
        return Task.CompletedTask;
    }

    public Task<T> GetAsync<T>(NamespacedName key, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        cancellationToken.ThrowIfCancellationRequested();
        KubernetesRestHelper.ValidateKey(key, _client.Scheme.TryGetEntry(typeof(T), out var entry) && entry?.Scope == ResourceScope.Namespaced);
        var informer = GetOrCreateInformer<T>();
        if (informer.TryGet(key, out var found) && found is not null)
        {
            return Task.FromResult(found);
        }

        var gvk = _client.Scheme.TryGetGvk(typeof(T), out var g) ? g : new GroupVersionKind("", "", typeof(T).Name);
        throw KubeApiException.NotFound(gvk.Kind, key.ToString());
    }

    public Task<IReadOnlyList<T>> ListAsync<T>(ListOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        cancellationToken.ThrowIfCancellationRequested();
        var informer = GetOrCreateInformer<T>();
        return Task.FromResult(informer.List(options));
    }

    public Task<UnstructuredObject> GetAsync(NamespacedName key, UnstructuredObject target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        cancellationToken.ThrowIfCancellationRequested();
        var gvk = target.GroupVersionKind;
        KubernetesRestHelper.ValidateKey(key, _client.Scheme.TryGetEntry(gvk, out var entry) && entry?.Scope == ResourceScope.Namespaced);
        var informer = GetOrCreateInformer<UnstructuredObject>(gvk);
        if (!informer.TryGet(key, out var found) || found is null)
            throw KubeApiException.NotFound(gvk.Kind, key.ToString());
        target.Content = found.Content;
        return Task.FromResult(target);
    }

    public Task<IReadOnlyList<UnstructuredObject>> ListAsync(GroupVersionKind gvk, ListOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(GetOrCreateInformer<UnstructuredObject>(gvk).List(options));
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public Task<bool> WaitForCacheSyncAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(true);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_gate)
        {
            foreach (var subscription in _subscriptions) subscription.Dispose();
            _subscriptions.Clear();
        }
    }

    private SharedInformer<T> GetOrCreateInformer<T>(GroupVersionKind? requested = null)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            var gvk = requested ?? _client.Scheme.GetGvk<T>();
            if (string.IsNullOrWhiteSpace(gvk.Version) || string.IsNullOrWhiteSpace(gvk.Kind))
                throw new ArgumentException("A valid GroupVersionKind is required.", nameof(requested));
            if (_informers.TryGetValue((typeof(T), gvk), out var existing)) return (SharedInformer<T>)existing;
            var informer = new SharedInformer<T>(
                listWatcher: null,
                syncPeriod: null,
                logger: _loggerFactory.CreateLogger<SharedInformer<T>>());

            var subscription = _client.SubscribeWithSnapshot<T>(gvk, items => informer.ReplaceStore(items, markSynced: true), Apply);

            void Apply(FakeClientWatchEvent evt)
            {
                var obj = InMemoryFakeClient.DeserializeObject<T>(evt.NewObjectJson);
                switch (evt.Type)
                {
                    case FakeWatchEventType.Added:
                        informer.ApplyAdded(obj);
                        break;
                    case FakeWatchEventType.Modified:
                        informer.ApplyModified(obj);
                        break;
                    case FakeWatchEventType.Deleted:
                        informer.ApplyDeleted(obj);
                        break;
                }
            }

            _subscriptions.Add(subscription);

            _informers[(typeof(T), gvk)] = informer;
            return informer;
        }
    }
}
