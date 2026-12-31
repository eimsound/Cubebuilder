using System.Threading.Channels;
using ControllerRuntime.Cache;
using ControllerRuntime.Event;
using ControllerRuntime.Handler;
using ControllerRuntime.Predicate;
using ControllerRuntime.Reconcile;
using ControllerRuntime.WorkQueue;
using k8s;
using k8s.Models;
using KubeMachinery.Schema;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ControllerRuntime.Source;

/// <summary>
/// Produces events and feeds <see cref="ReconcileRequest"/> items into a controller's work queue.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/source.Source.
/// </summary>
public interface ISource
{
    Task StartAsync(IRateLimitingQueue<ReconcileRequest> queue, CancellationToken cancellationToken);
}

/// <summary>
/// Optional extension for cache-backed sources that support eager informer registration
/// prior to cache start and an explicit cache-sync timeout distinct from the controller lifetime token.
/// </summary>
internal interface ISyncingSource : ISource
{
    void Prepare();

    Task StartAsync(
        IRateLimitingQueue<ReconcileRequest> queue,
        CancellationToken lifetimeToken,
        CancellationToken syncToken);
}

/// <summary>
/// Watches a Kubernetes resource kind from an <see cref="ICache"/>, applies predicates,
/// and invokes an <see cref="IEventHandler{T}"/> to enqueue reconcile requests.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/source.Kind.
/// </summary>
public sealed class KindSource<T> : ISyncingSource
    where T : class, IKubernetesObject<V1ObjectMeta>
{
    private readonly Func<CancellationToken, Task<IInformer<T>>> _getInformer;
    private readonly IEventHandler<T> _handler;
    private readonly IPredicate<T>[] _predicates;

    public KindSource(
        ICache cache,
        IEventHandler<T> handler,
        params IPredicate<T>[] predicates)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(handler);
        _getInformer = cache.GetInformerAsync<T>;
        _handler = handler;
        _predicates = predicates ?? [];
    }

    /// <summary>Watches a specific GVK using <see cref="UnstructuredObject"/>.</summary>
    public KindSource(
        ICache cache,
        GroupVersionKind gvk,
        IEventHandler<T> handler,
        params IPredicate<T>[] predicates)
        : this(cache, handler, predicates)
    {
        if (typeof(T) != typeof(UnstructuredObject))
            throw new ArgumentException("An explicit GroupVersionKind requires UnstructuredObject.", nameof(gvk));
        if (string.IsNullOrWhiteSpace(gvk.Version) || string.IsNullOrWhiteSpace(gvk.Kind))
            throw new ArgumentException("An unstructured watch requires a version and kind.", nameof(gvk));

        _getInformer = async token => (IInformer<T>)await cache.GetInformerAsync(gvk, token).ConfigureAwait(false);
    }

    public void Prepare()
    {
        // Trigger informer creation synchronously before Cache.StartAsync so WaitForCacheSyncAsync waits for it.
        _ = _getInformer(CancellationToken.None);
    }

    public Task StartAsync(IRateLimitingQueue<ReconcileRequest> queue, CancellationToken cancellationToken) =>
        StartAsync(queue, cancellationToken, cancellationToken);

    public async Task StartAsync(
        IRateLimitingQueue<ReconcileRequest> queue,
        CancellationToken lifetimeToken,
        CancellationToken syncToken)
    {
        ArgumentNullException.ThrowIfNull(queue);
        var informer = await _getInformer(syncToken).ConfigureAwait(false);
        if (!informer.HasSynced)
        {
            var synced = await informer.WaitForSyncAsync(syncToken).ConfigureAwait(false);
            if (!synced)
            {
                throw new InvalidOperationException($"Informer for '{typeof(T).Name}' failed to sync.");
            }
        }

        var registration = informer.AddEventHandler(
            onAdd: obj =>
            {
                var evt = new CreateEvent<T>(obj);
                if (MatchesCreate(evt))
                {
                    _handler.Create(evt, queue, lifetimeToken);
                }
            },
            onUpdate: (oldObj, newObj) =>
            {
                var evt = new UpdateEvent<T>(oldObj, newObj);
                if (MatchesUpdate(evt))
                {
                    _handler.Update(evt, queue, lifetimeToken);
                }
            },
            onDelete: obj =>
            {
                var evt = new DeleteEvent<T>(obj);
                if (MatchesDelete(evt))
                {
                    _handler.Delete(evt, queue, lifetimeToken);
                }
            });

        lifetimeToken.Register(registration.Dispose);
    }

    private bool MatchesCreate(CreateEvent<T> e)
    {
        foreach (var predicate in _predicates)
        {
            if (!predicate.Create(e))
            {
                return false;
            }
        }

        return true;
    }

    private bool MatchesUpdate(UpdateEvent<T> e)
    {
        foreach (var predicate in _predicates)
        {
            if (!predicate.Update(e))
            {
                return false;
            }
        }

        return true;
    }

    private bool MatchesDelete(DeleteEvent<T> e)
    {
        foreach (var predicate in _predicates)
        {
            if (!predicate.Delete(e))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Consumes <see cref="GenericEvent{T}"/> items from a <see cref="ChannelReader{T}"/>,
/// evaluates predicates, and dispatches them to an <see cref="IEventHandler{T}"/>.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/source.Channel.
/// </summary>
public sealed class ChannelSource<T> : ISource
{
    private readonly ChannelReader<GenericEvent<T>> _channelReader;
    private readonly IEventHandler<T> _handler;
    private readonly IPredicate<T>[] _predicates;
    private readonly ILogger _logger;

    public ChannelSource(
        ChannelReader<GenericEvent<T>> channelReader,
        IEventHandler<T> handler,
        params IPredicate<T>[] predicates)
        : this(channelReader, handler, null, predicates)
    {
    }

    public ChannelSource(
        ChannelReader<GenericEvent<T>> channelReader,
        IEventHandler<T> handler,
        ILogger? logger,
        params IPredicate<T>[] predicates)
    {
        ArgumentNullException.ThrowIfNull(channelReader);
        ArgumentNullException.ThrowIfNull(handler);
        _channelReader = channelReader;
        _handler = handler;
        _logger = logger ?? NullLogger.Instance;
        _predicates = predicates ?? [];
    }

    public Task StartAsync(IRateLimitingQueue<ReconcileRequest> queue, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(queue);
        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (var evt in _channelReader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                {
                    try
                    {
                        if (MatchesGeneric(evt))
                        {
                            _handler.Generic(evt, queue, cancellationToken);
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "ChannelSource predicate or handler threw an unhandled exception for {Type}.", typeof(T).Name);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "ChannelSource reader loop terminated unexpectedly for {Type}.", typeof(T).Name);
            }
        }, CancellationToken.None);

        return Task.CompletedTask;
    }

    private bool MatchesGeneric(GenericEvent<T> e)
    {
        foreach (var predicate in _predicates)
        {
            if (!predicate.Generic(e))
            {
                return false;
            }
        }

        return true;
    }
}
