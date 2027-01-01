using ControllerRuntime.Client;
using k8s;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;

namespace ControllerRuntime.Cache;

/// <summary>
/// Registers secondary field indexes on cached resources for fast field selector queries.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/client.FieldIndexer.
/// </summary>
public interface IFieldIndexer
{
    Task IndexFieldAsync<T>(
        string field,
        Func<T, IEnumerable<string>> extractor,
        CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>;
}

/// <summary>
/// Receives resource lifecycle notifications from an <see cref="IInformer{T}"/>.
/// </summary>
public interface IResourceEventHandler<in T>
{
    void OnAdd(T obj);
    void OnUpdate(T oldObj, T newObj);
    void OnDelete(T obj);
}

/// <summary>
/// Delegate-based <see cref="IResourceEventHandler{T}"/> adapter.
/// </summary>
public sealed class ResourceEventHandlerFuncs<T> : IResourceEventHandler<T>
{
    public Action<T>? AddFunc { get; init; }
    public Action<T, T>? UpdateFunc { get; init; }
    public Action<T>? DeleteFunc { get; init; }

    public void OnAdd(T obj) => AddFunc?.Invoke(obj);
    public void OnUpdate(T oldObj, T newObj) => UpdateFunc?.Invoke(oldObj, newObj);
    public void OnDelete(T obj) => DeleteFunc?.Invoke(obj);
}

/// <summary>
/// Non-generic base contract for a cached resource informer.
/// </summary>
public interface IInformer
{
    bool HasSynced { get; }
    Task StartAsync(CancellationToken cancellationToken);
    Task<bool> WaitForSyncAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Strongly-typed informer maintaining an indexed local store and broadcasting add/update/delete events.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/cache.Informer.
/// </summary>
public interface IInformer<T> : IInformer
    where T : class, IKubernetesObject<V1ObjectMeta>
{
    IDisposable AddEventHandler(IResourceEventHandler<T> handler);

    IDisposable AddEventHandler(
        Action<T>? onAdd = null,
        Action<T, T>? onUpdate = null,
        Action<T>? onDelete = null);

    void AddIndex(string field, Func<T, IEnumerable<string>> extractor);

    bool TryGet(NamespacedName key, out T? obj);

    ListPage<T> List(ListOptions? options = null);
}

/// <summary>
/// Multi-resource informer cache supporting cached reads, secondary field indexing, and informer retrieval.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/cache.Cache.
/// </summary>
public interface ICache : IReader, IFieldIndexer
{
    Task<IInformer<T>> GetInformerAsync<T>(CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>;

    /// <summary>Gets the unstructured informer for one group, version and kind.</summary>
    Task<IInformer<UnstructuredObject>> GetInformerAsync(GroupVersionKind gvk, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"'{GetType().Name}' does not support unstructured informers by GVK.");

    Task StartAsync(CancellationToken cancellationToken);

    Task<bool> WaitForCacheSyncAsync(CancellationToken cancellationToken = default);
}
