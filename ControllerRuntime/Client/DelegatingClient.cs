using ControllerRuntime.Cache;
using k8s;
using k8s.Models;
using KubeMachinery.Apply;
using KubeMachinery.Meta;
using KubeMachinery.Schema;

namespace ControllerRuntime.Client;

/// <summary>
/// Split client that reads from an <see cref="ICache"/> (unless a type is explicitly configured as uncached)
/// and sends all mutating write requests directly to the underlying <see cref="IKubeClient"/>.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/client.client (split reader/writer).
/// </summary>
public sealed class DelegatingClient : IKubeClient
{
    private readonly IKubeClient _writeClient;
    private readonly ICache _cache;
    private readonly HashSet<Type> _uncachedTypes;
    private readonly bool _cacheUnstructured;

    public Scheme Scheme => _writeClient.Scheme;

    public IReadOnlySet<Type> UncachedTypes => _uncachedTypes;

    public DelegatingClient(
        IKubeClient writeClient,
        ICache cache,
        IEnumerable<Type>? uncachedTypes = null,
        bool cacheUnstructured = false)
    {
        ArgumentNullException.ThrowIfNull(writeClient);
        ArgumentNullException.ThrowIfNull(cache);
        _writeClient = writeClient;
        _cache = cache;
        _uncachedTypes = uncachedTypes is not null ? new HashSet<Type>(uncachedTypes) : [];
        _cacheUnstructured = cacheUnstructured;
    }

    private bool ShouldBypassCache(Type type) =>
        _uncachedTypes.Contains(type) || (type == typeof(UnstructuredObject) && !_cacheUnstructured);

    public Task<T> GetAsync<T>(NamespacedName key, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta> =>
        ShouldBypassCache(typeof(T))
            ? _writeClient.GetAsync<T>(key, cancellationToken)
            : _cache.GetAsync<T>(key, cancellationToken);

    public Task<ListPage<T>> ListAsync<T>(ListOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta> =>
        ShouldBypassCache(typeof(T))
            ? _writeClient.ListAsync<T>(options, cancellationToken)
            : _cache.ListAsync<T>(options, cancellationToken);

    public Task<UnstructuredObject> GetAsync(
        NamespacedName key,
        UnstructuredObject target,
        CancellationToken cancellationToken = default) =>
        (ShouldBypassCache(typeof(UnstructuredObject)) ? (IReader)_writeClient : _cache).GetAsync(key, target, cancellationToken);

    public Task<ListPage<UnstructuredObject>> ListAsync(
        GroupVersionKind gvk,
        ListOptions? options = null,
        CancellationToken cancellationToken = default) =>
        (ShouldBypassCache(typeof(UnstructuredObject)) ? (IReader)_writeClient : _cache).ListAsync(gvk, options, cancellationToken);

    public Task CreateAsync<T>(T obj, CreateOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta> =>
        _writeClient.CreateAsync(obj, options, cancellationToken);

    public Task UpdateAsync<T>(T obj, UpdateOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta> =>
        _writeClient.UpdateAsync(obj, options, cancellationToken);

    public Task DeleteAsync<T>(T obj, DeleteOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta> =>
        _writeClient.DeleteAsync(obj, options, cancellationToken);

    public Task DeleteAllOfAsync<T>(DeleteAllOfOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta> =>
        _writeClient.DeleteAllOfAsync<T>(options, cancellationToken);

    public Task PatchAsync<T>(T obj, IPatch patch, PatchOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta> =>
        _writeClient.PatchAsync(obj, patch, options, cancellationToken);

    public Task ApplyAsync(IApplyConfiguration applyConfiguration, ApplyOptions? options = null, CancellationToken cancellationToken = default) =>
        _writeClient.ApplyAsync(applyConfiguration, options, cancellationToken);

    public IStatusWriter Status() => _writeClient.Status();

    public ISubResourceClient SubResource(string subResource) => _writeClient.SubResource(subResource);
}
