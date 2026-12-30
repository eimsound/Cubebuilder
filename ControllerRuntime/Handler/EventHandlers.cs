using ControllerRuntime.Event;
using ControllerRuntime.Reconcile;
using ControllerRuntime.WorkQueue;
using k8s;
using k8s.Models;
using KubeMachinery.Schema;

namespace ControllerRuntime.Handler;

/// <summary>
/// Enqueues <see cref="ReconcileRequest"/> items in response to resource events.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/handler.TypedEventHandler.
/// </summary>
public interface IEventHandler<T>
{
    void Create(CreateEvent<T> e, IRateLimitingQueue<ReconcileRequest> queue, CancellationToken cancellationToken = default);
    void Update(UpdateEvent<T> e, IRateLimitingQueue<ReconcileRequest> queue, CancellationToken cancellationToken = default);
    void Delete(DeleteEvent<T> e, IRateLimitingQueue<ReconcileRequest> queue, CancellationToken cancellationToken = default);
    void Generic(GenericEvent<T> e, IRateLimitingQueue<ReconcileRequest> queue, CancellationToken cancellationToken = default);
}

/// <summary>
/// Enqueues a <see cref="ReconcileRequest"/> containing the Namespace and Name of the event's object.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/handler.TypedEnqueueRequestForObject.
/// </summary>
public sealed class EnqueueRequestForObject<T> : IEventHandler<T>
    where T : IKubernetesObject<V1ObjectMeta>
{
    public void Create(CreateEvent<T> e, IRateLimitingQueue<ReconcileRequest> queue, CancellationToken cancellationToken = default)
    {
        if (e.Object is not null)
        {
            queue.Add(new ReconcileRequest(NamespacedName.FromObject(e.Object)));
        }
    }

    public void Update(UpdateEvent<T> e, IRateLimitingQueue<ReconcileRequest> queue, CancellationToken cancellationToken = default)
    {
        if (e.ObjectNew is not null)
        {
            queue.Add(new ReconcileRequest(NamespacedName.FromObject(e.ObjectNew)));
        }
        else if (e.ObjectOld is not null)
        {
            queue.Add(new ReconcileRequest(NamespacedName.FromObject(e.ObjectOld)));
        }
    }

    public void Delete(DeleteEvent<T> e, IRateLimitingQueue<ReconcileRequest> queue, CancellationToken cancellationToken = default)
    {
        if (e.Object is not null)
        {
            queue.Add(new ReconcileRequest(NamespacedName.FromObject(e.Object)));
        }
    }

    public void Generic(GenericEvent<T> e, IRateLimitingQueue<ReconcileRequest> queue, CancellationToken cancellationToken = default)
    {
        if (e.Object is not null)
        {
            queue.Add(new ReconcileRequest(NamespacedName.FromObject(e.Object)));
        }
    }
}

/// <summary>
/// Enqueues a <see cref="ReconcileRequest"/> for the owner of an object matching the configured owner type.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/handler.TypedEnqueueRequestForOwner.
/// </summary>
public sealed class EnqueueRequestForOwner<T> : IEventHandler<T>
    where T : IKubernetesObject<V1ObjectMeta>
{
    private readonly GroupVersionKind _ownerGvk;
    private readonly bool _ownerIsNamespaced;

    public bool IsController { get; }

    public EnqueueRequestForOwner(Scheme scheme, Type ownerType, bool isController = true)
    {
        ArgumentNullException.ThrowIfNull(scheme);
        ArgumentNullException.ThrowIfNull(ownerType);

        if (!scheme.TryGetEntry(ownerType, out var entry) || entry is null)
        {
            throw new KeyNotFoundException($"Owner type '{ownerType.FullName}' is not registered in Scheme.");
        }

        _ownerGvk = entry.Gvk;
        _ownerIsNamespaced = entry.Scope == ResourceScope.Namespaced;
        IsController = isController;
    }

    public EnqueueRequestForOwner(GroupVersionKind ownerGvk, bool isController = true, bool ownerIsNamespaced = true)
    {
        _ownerGvk = ownerGvk;
        IsController = isController;
        _ownerIsNamespaced = ownerIsNamespaced;
    }

    public void Create(CreateEvent<T> e, IRateLimitingQueue<ReconcileRequest> queue, CancellationToken cancellationToken = default) =>
        EnqueueOwners(e.Object, queue);

    public void Update(UpdateEvent<T> e, IRateLimitingQueue<ReconcileRequest> queue, CancellationToken cancellationToken = default)
    {
        EnqueueOwners(e.ObjectOld, queue);
        EnqueueOwners(e.ObjectNew, queue);
    }

    public void Delete(DeleteEvent<T> e, IRateLimitingQueue<ReconcileRequest> queue, CancellationToken cancellationToken = default) =>
        EnqueueOwners(e.Object, queue);

    public void Generic(GenericEvent<T> e, IRateLimitingQueue<ReconcileRequest> queue, CancellationToken cancellationToken = default) =>
        EnqueueOwners(e.Object, queue);

    private void EnqueueOwners(T? obj, IRateLimitingQueue<ReconcileRequest> queue)
    {
        if (obj?.Metadata?.OwnerReferences is null || obj.Metadata.OwnerReferences.Count == 0)
        {
            return;
        }

        var childNamespace = obj.Metadata.NamespaceProperty ?? string.Empty;
        foreach (var ownerRef in obj.Metadata.OwnerReferences)
        {
            if (IsController && ownerRef.Controller != true)
            {
                continue;
            }

            var refGv = GroupVersion.Parse(ownerRef.ApiVersion ?? string.Empty);
            if (!string.Equals(refGv.Group, _ownerGvk.Group, StringComparison.Ordinal) ||
                !string.Equals(ownerRef.Kind, _ownerGvk.Kind, StringComparison.Ordinal))
            {
                continue;
            }

            var ownerNamespace = _ownerIsNamespaced ? childNamespace : string.Empty;
            queue.Add(new ReconcileRequest(new NamespacedName(ownerNamespace, ownerRef.Name ?? string.Empty)));
        }
    }
}

/// <summary>
/// Enqueues arbitrary <see cref="ReconcileRequest"/> items computed by a user-supplied mapping function.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/handler.TypedEnqueueRequestsFromMapFunc.
/// </summary>
public sealed class EnqueueRequestsFromMapFunc<T> : IEventHandler<T>
{
    private readonly Func<T, CancellationToken, IEnumerable<ReconcileRequest>> _mapFunc;

    public EnqueueRequestsFromMapFunc(Func<T, IEnumerable<ReconcileRequest>> mapFunc)
    {
        ArgumentNullException.ThrowIfNull(mapFunc);
        _mapFunc = (obj, _) => mapFunc(obj);
    }

    public EnqueueRequestsFromMapFunc(Func<T, CancellationToken, IEnumerable<ReconcileRequest>> mapFunc)
    {
        ArgumentNullException.ThrowIfNull(mapFunc);
        _mapFunc = mapFunc;
    }

    public void Create(CreateEvent<T> e, IRateLimitingQueue<ReconcileRequest> queue, CancellationToken cancellationToken = default) =>
        MapAndEnqueue(e.Object, queue, cancellationToken);

    public void Update(UpdateEvent<T> e, IRateLimitingQueue<ReconcileRequest> queue, CancellationToken cancellationToken = default)
    {
        var seen = new HashSet<ReconcileRequest>();
        foreach (var obj in new[] { e.ObjectOld, e.ObjectNew })
        {
            if (obj is null) continue;
            foreach (var request in _mapFunc(obj, cancellationToken) ?? [])
                if (seen.Add(request)) queue.Add(request);
        }
    }

    public void Delete(DeleteEvent<T> e, IRateLimitingQueue<ReconcileRequest> queue, CancellationToken cancellationToken = default) =>
        MapAndEnqueue(e.Object, queue, cancellationToken);

    public void Generic(GenericEvent<T> e, IRateLimitingQueue<ReconcileRequest> queue, CancellationToken cancellationToken = default) =>
        MapAndEnqueue(e.Object, queue, cancellationToken);

    private void MapAndEnqueue(T obj, IRateLimitingQueue<ReconcileRequest> queue, CancellationToken cancellationToken)
    {
        if (obj is null)
        {
            return;
        }

        var requests = _mapFunc(obj, cancellationToken);
        if (requests is null)
        {
            return;
        }

        foreach (var req in requests)
        {
            queue.Add(req);
        }
    }
}
