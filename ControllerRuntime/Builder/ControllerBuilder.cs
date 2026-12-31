using ControllerRuntime.Controller;
using ControllerRuntime.Event;
using ControllerRuntime.Handler;
using ControllerRuntime.Manager;
using ControllerRuntime.Predicate;
using ControllerRuntime.Reconcile;
using ControllerRuntime.Source;
using k8s;
using k8s.Models;
using KubeMachinery.Schema;
using Microsoft.Extensions.Logging;

namespace ControllerRuntime.Builder;

/// <summary>
/// Fluent builder for creating and wiring a <see cref="IController"/> managed by an <see cref="IManager"/>.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/builder.Builder.
/// </summary>
public sealed class ControllerBuilder
{
    private readonly IManager _manager;
    private readonly List<Func<IManager, Type?, List<IPredicate<IKubernetesObject<V1ObjectMeta>>>, ISource>> _sourceFactories = [];
    private readonly List<IPredicate<IKubernetesObject<V1ObjectMeta>>> _globalPredicates = [];

    private Type? _forType;
    private string? _name;
    private ControllerOptions _options = new();

    public ControllerBuilder(IManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        _manager = manager;
    }

    /// <summary>
    /// Defines the primary Kubernetes resource type reconciled by this controller.
    /// </summary>
    public ControllerBuilder For<T>(params IPredicate<T>[] predicates)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        if (_forType is not null)
        {
            throw new InvalidOperationException("For<T>() can only be called once on a ControllerBuilder.");
        }

        _forType = typeof(T);
        var localPredicates = predicates ?? [];
        _sourceFactories.Add((mgr, _, globals) =>
        {
            var allPredicates = CombinePredicates(localPredicates, globals);
            return new KindSource<T>(mgr.Cache, new EnqueueRequestForObject<T>(), allPredicates);
        });
        return this;
    }

    /// <summary>
    /// Watches a secondary resource type owned (controlled) by the primary <c>For&lt;T&gt;</c> resource.
    /// </summary>
    public ControllerBuilder Owns<TChild>(params IPredicate<TChild>[] predicates)
        where TChild : class, IKubernetesObject<V1ObjectMeta> =>
        WatchKind(null, OwnerHandler<TChild>, predicates);

    /// <summary>Watches <see cref="UnstructuredObject"/> children of the specified GVK controlled by the primary resource.</summary>
    public ControllerBuilder Owns<TChild>(GroupVersionKind gvk, params IPredicate<TChild>[] predicates)
        where TChild : class, IKubernetesObject<V1ObjectMeta> =>
        WatchKind(gvk, OwnerHandler<TChild>, predicates);

    private static IEventHandler<TChild> OwnerHandler<TChild>(IManager manager, Type? ownerType)
        where TChild : class, IKubernetesObject<V1ObjectMeta>
    {
        if (ownerType is null)
            throw new InvalidOperationException("Owns<TChild>() requires For<T>() to specify the owner type.");

        return new EnqueueRequestForOwner<TChild>(manager.Scheme, ownerType, isController: true);
    }

    /// <summary>
    /// Watches an arbitrary Kubernetes resource type using a custom <see cref="IEventHandler{T}"/>.
    /// </summary>
    public ControllerBuilder Watches<TOther>(IEventHandler<TOther> handler, params IPredicate<TOther>[] predicates)
        where TOther : class, IKubernetesObject<V1ObjectMeta>
    {
        ArgumentNullException.ThrowIfNull(handler);
        return WatchKind(null, (_, _) => handler, predicates);
    }

    /// <summary>Watches <see cref="UnstructuredObject"/> events for the specified GVK using a custom handler.</summary>
    public ControllerBuilder Watches<TOther>(
        GroupVersionKind gvk,
        IEventHandler<TOther> handler,
        params IPredicate<TOther>[] predicates)
        where TOther : class, IKubernetesObject<V1ObjectMeta>
    {
        ArgumentNullException.ThrowIfNull(handler);
        return WatchKind(gvk, (_, _) => handler, predicates);
    }

    /// <summary>
    /// Watches an arbitrary Kubernetes resource type using a mapping delegate.
    /// </summary>
    public ControllerBuilder Watches<TOther>(
        Func<TOther, IEnumerable<ReconcileRequest>> mapFunc,
        params IPredicate<TOther>[] predicates)
        where TOther : class, IKubernetesObject<V1ObjectMeta> =>
        Watches(new EnqueueRequestsFromMapFunc<TOther>(mapFunc), predicates);

    /// <summary>Maps <see cref="UnstructuredObject"/> events for the specified GVK to reconcile requests.</summary>
    public ControllerBuilder Watches<TOther>(
        GroupVersionKind gvk,
        Func<TOther, IEnumerable<ReconcileRequest>> mapFunc,
        params IPredicate<TOther>[] predicates)
        where TOther : class, IKubernetesObject<V1ObjectMeta> =>
        Watches(gvk, new EnqueueRequestsFromMapFunc<TOther>(mapFunc), predicates);

    private ControllerBuilder WatchKind<T>(
        GroupVersionKind? gvk,
        Func<IManager, Type?, IEventHandler<T>> createHandler,
        IPredicate<T>[] predicates)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        _sourceFactories.Add((mgr, ownerType, globals) =>
        {
            var handler = createHandler(mgr, ownerType);
            var allPredicates = CombinePredicates(predicates ?? [], globals);
            return gvk is { } kind
                ? new KindSource<T>(mgr.Cache, kind, handler, allPredicates)
                : new KindSource<T>(mgr.Cache, handler, allPredicates);
        });
        return this;
    }

    /// <summary>
    /// Watches a custom <see cref="ISource"/> directly (e.g. <see cref="ChannelSource{T}"/>).
    /// </summary>
    public ControllerBuilder WatchesRawSource(ISource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _sourceFactories.Add((_, _, _) => source);
        return this;
    }

    /// <summary>
    /// Applies <see cref="ControllerOptions"/> to the constructed controller.
    /// </summary>
    public ControllerBuilder WithOptions(ControllerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        return this;
    }

    /// <summary>
    /// Registers a global event filter predicate applied to all watched resource types.
    /// </summary>
    public ControllerBuilder WithEventFilter(IPredicate<IKubernetesObject<V1ObjectMeta>> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        _globalPredicates.Add(predicate);
        return this;
    }

    /// <summary>
    /// Sets the explicit controller name (defaults to the lowercase Kind of <c>For&lt;T&gt;</c>).
    /// </summary>
    public ControllerBuilder Named(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _name = name;
        return this;
    }

    /// <summary>
    /// Builds the controller, wires all event sources, registers it with the <see cref="IManager"/>,
    /// and returns the resulting <see cref="IController"/>.
    /// </summary>
    public IController Build(IReconciler reconciler)
    {
        ArgumentNullException.ThrowIfNull(reconciler);

        var name = ResolveControllerName();
        var effectiveOptions = new ControllerOptions
        {
            MaxConcurrentReconciles = _options.MaxConcurrentReconciles,
            RecoverPanic = _options.RecoverPanic,
            CacheSyncTimeout = _options.CacheSyncTimeout,
            ReconciliationTimeout = _options.ReconciliationTimeout,
            RateLimiter = _options.RateLimiter,
            NeedLeaderElection = _options.NeedLeaderElection,
            Logger = _options.Logger ?? _manager.LoggerFactory.CreateLogger($"Controller.{name}")
        };

        var controller = new Controller.Controller(name, reconciler, effectiveOptions);
        foreach (var factory in _sourceFactories)
        {
            var source = factory(_manager, _forType, _globalPredicates);
            controller.Watch(source);
        }

        _manager.Add(controller);
        return controller;
    }

    /// <summary>
    /// Builds the controller using a delegate reconciler and returns the resulting <see cref="IController"/>.
    /// </summary>
    public IController Build(Func<ReconcileRequest, CancellationToken, Task<ReconcileResult>> reconcileFunc) =>
        Build(new ReconcileFunc(reconcileFunc));

    /// <summary>
    /// Builds and registers the controller with the <see cref="IManager"/>.
    /// </summary>
    public void Complete(IReconciler reconciler) => _ = Build(reconciler);

    /// <summary>
    /// Builds and registers the controller with the <see cref="IManager"/> using a delegate reconciler.
    /// </summary>
    public void Complete(Func<ReconcileRequest, CancellationToken, Task<ReconcileResult>> reconcileFunc) =>
        _ = Build(new ReconcileFunc(reconcileFunc));

    private string ResolveControllerName()
    {
        if (!string.IsNullOrWhiteSpace(_name))
        {
            return _name;
        }

        if (_forType is not null)
        {
            if (_manager.Scheme.TryGetGvk(_forType, out var gvk) && !string.IsNullOrEmpty(gvk.Kind))
            {
                return gvk.Kind.ToLowerInvariant();
            }

            return _forType.Name.ToLowerInvariant();
        }

        throw new InvalidOperationException("Controller name could not be inferred. Call For<T>() or Named(string).");
    }

    private static IPredicate<T>[] CombinePredicates<T>(
        IPredicate<T>[] localPredicates,
        List<IPredicate<IKubernetesObject<V1ObjectMeta>>> globalPredicates)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        if (globalPredicates.Count == 0)
        {
            return localPredicates;
        }

        var combined = new List<IPredicate<T>>(localPredicates.Length + globalPredicates.Count);
        combined.AddRange(localPredicates);
        foreach (var gp in globalPredicates)
        {
            combined.Add(new GlobalPredicateAdapter<T>(gp));
        }

        return combined.ToArray();
    }

    private sealed class GlobalPredicateAdapter<T>(IPredicate<IKubernetesObject<V1ObjectMeta>> inner) : IPredicate<T>
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        public bool Create(CreateEvent<T> e) => inner.Create(new CreateEvent<IKubernetesObject<V1ObjectMeta>>(e.Object));
        public bool Delete(DeleteEvent<T> e) => inner.Delete(new DeleteEvent<IKubernetesObject<V1ObjectMeta>>(e.Object, e.DeleteStateUnknown));
        public bool Update(UpdateEvent<T> e) => inner.Update(new UpdateEvent<IKubernetesObject<V1ObjectMeta>>(e.ObjectOld, e.ObjectNew));
        public bool Generic(GenericEvent<T> e) => inner.Generic(new GenericEvent<IKubernetesObject<V1ObjectMeta>>(e.Object));
    }
}
