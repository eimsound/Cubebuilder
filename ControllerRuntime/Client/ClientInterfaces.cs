using System.Runtime.CompilerServices;
using k8s;
using k8s.Models;
using KubeMachinery.Apply;
using KubeMachinery.Meta;
using KubeMachinery.Schema;

namespace ControllerRuntime.Client;

/// <summary>
/// Read-only Kubernetes resource operations (Get and List).
/// Mirrors sigs.k8s.io/controller-runtime/pkg/client.Reader.
/// </summary>
public interface IReader
{
    Task<T> GetAsync<T>(NamespacedName key, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>;

    /// <summary>
    /// Reads one page. Use the manager's ApiReader for server pagination. Keep the query unchanged
    /// except for ListOptions.Continue. An expired token propagates as HTTP 410 without a relist.
    /// </summary>
    Task<ListPage<T>> ListAsync<T>(ListOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>;

    Task<UnstructuredObject> GetAsync(
        NamespacedName key,
        UnstructuredObject target,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"'{GetType().Name}' does not support UnstructuredObject GetAsync with a target template.");

    Task<ListPage<UnstructuredObject>> ListAsync(
        GroupVersionKind gvk,
        ListOptions? options = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"'{GetType().Name}' does not support UnstructuredObject ListAsync by GVK.");

    Task<ListPage<UnstructuredObject>> ListAsync(
        UnstructuredObject template,
        ListOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(template);
        return ListAsync(template.GroupVersionKind, options, cancellationToken);
    }
}

/// <summary>
/// Mutating Kubernetes resource operations (Create, Update, Delete, DeleteAllOf, Patch, Apply).
/// Mirrors sigs.k8s.io/controller-runtime/pkg/client.Writer.
/// </summary>
public interface IWriter
{
    Task CreateAsync<T>(T obj, CreateOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>;

    Task UpdateAsync<T>(T obj, UpdateOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>;

    Task DeleteAsync<T>(T obj, DeleteOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>;

    Task DeleteAllOfAsync<T>(DeleteAllOfOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>;

    Task PatchAsync<T>(T obj, IPatch patch, PatchOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>;

    Task ApplyAsync(IApplyConfiguration applyConfiguration, ApplyOptions? options = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// Subresource writer for the <c>/status</c> subresource.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/client.SubResourceWriter.
/// </summary>
public interface IStatusWriter
{
    Task UpdateAsync<T>(T obj, UpdateOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>;

    Task PatchAsync<T>(T obj, IPatch patch, PatchOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>;

    Task ApplyAsync(IApplyConfiguration applyConfiguration, ApplyOptions? options = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// Generic subresource client (e.g. <c>status</c>, <c>scale</c>, <c>eviction</c>).
/// Mirrors sigs.k8s.io/controller-runtime/pkg/client.SubResourceClient.
/// </summary>
public interface ISubResourceClient : IStatusWriter
{
    Task<T> GetAsync<T>(T obj, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta> => GetAsync<T, T>(obj, cancellationToken);

    [OverloadResolutionPriority(1)]
    Task CreateAsync<T>(T obj, T subResource, CreateOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta> => CreateAsync<T, T>(obj, subResource, options, cancellationToken);

    [OverloadResolutionPriority(1)]
    new Task UpdateAsync<T>(T obj, UpdateOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta> =>
        UpdateAsync<T, T>(obj, obj, options, cancellationToken);

    [OverloadResolutionPriority(1)]
    new Task PatchAsync<T>(T obj, IPatch patch, PatchOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta> =>
        PatchAsync<T, T>(obj, obj, patch, options, cancellationToken);

    [OverloadResolutionPriority(1)]
    new Task ApplyAsync(IApplyConfiguration applyConfiguration, ApplyOptions? options = null, CancellationToken cancellationToken = default) =>
        ApplyAsync(applyConfiguration, applyConfiguration, options, cancellationToken);

    Task IStatusWriter.UpdateAsync<T>(T obj, UpdateOptions? options, CancellationToken cancellationToken) =>
        UpdateAsync(obj, options, cancellationToken);

    Task IStatusWriter.PatchAsync<T>(T obj, IPatch patch, PatchOptions? options, CancellationToken cancellationToken) =>
        PatchAsync(obj, patch, options, cancellationToken);

    Task IStatusWriter.ApplyAsync(IApplyConfiguration applyConfiguration, ApplyOptions? options, CancellationToken cancellationToken) =>
        ApplyAsync(applyConfiguration, options, cancellationToken);

    Task<TSub> GetAsync<TParent, TSub>(TParent obj, CancellationToken cancellationToken = default)
        where TParent : class, IKubernetesObject<V1ObjectMeta>
        where TSub : class, IKubernetesObject<V1ObjectMeta>;

    Task CreateAsync<TParent, TSub>(TParent obj, TSub subResource, CreateOptions? options = null, CancellationToken cancellationToken = default)
        where TParent : class, IKubernetesObject<V1ObjectMeta>
        where TSub : class, IKubernetesObject<V1ObjectMeta>;

    Task UpdateAsync<TParent, TSub>(TParent obj, TSub subResource, UpdateOptions? options = null, CancellationToken cancellationToken = default)
        where TParent : class, IKubernetesObject<V1ObjectMeta>
        where TSub : class, IKubernetesObject<V1ObjectMeta>;

    Task PatchAsync<TParent, TSub>(TParent obj, TSub subResource, IPatch patch, PatchOptions? options = null, CancellationToken cancellationToken = default)
        where TParent : class, IKubernetesObject<V1ObjectMeta>
        where TSub : class, IKubernetesObject<V1ObjectMeta>;

    Task ApplyAsync(
        IApplyConfiguration applyConfiguration,
        IApplyConfiguration subResourceBody,
        ApplyOptions? options = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Unified Kubernetes operator client combining reading, writing, status, and subresource operations.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/client.Client.
/// </summary>
public interface IKubeClient : IReader, IWriter
{
    Scheme Scheme { get; }
    IStatusWriter Status();
    ISubResourceClient SubResource(string subResource);
}
