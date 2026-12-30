using ControllerRuntime.Event;
using k8s;
using k8s.Models;

namespace ControllerRuntime.Predicate;

/// <summary>
/// Filters watch events before they are passed to event handlers and enqueued for reconciliation.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/predicate.TypedPredicate.
/// </summary>
public interface IPredicate<T>
{
    bool Create(CreateEvent<T> e);
    bool Delete(DeleteEvent<T> e);
    bool Update(UpdateEvent<T> e);
    bool Generic(GenericEvent<T> e);
}

/// <summary>
/// Delegate-based predicate implementation; unset delegates default to <c>true</c>.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/predicate.TypedFuncs.
/// </summary>
public sealed class PredicateFuncs<T> : IPredicate<T>
{
    public Func<CreateEvent<T>, bool>? CreateFunc { get; init; }
    public Func<DeleteEvent<T>, bool>? DeleteFunc { get; init; }
    public Func<UpdateEvent<T>, bool>? UpdateFunc { get; init; }
    public Func<GenericEvent<T>, bool>? GenericFunc { get; init; }

    public bool Create(CreateEvent<T> e) => CreateFunc?.Invoke(e) ?? true;
    public bool Delete(DeleteEvent<T> e) => DeleteFunc?.Invoke(e) ?? true;
    public bool Update(UpdateEvent<T> e) => UpdateFunc?.Invoke(e) ?? true;
    public bool Generic(GenericEvent<T> e) => GenericFunc?.Invoke(e) ?? true;
}

/// <summary>
/// Passes Update events only when <c>metadata.generation</c> has changed (spec changes).
/// Create, Delete, and Generic events always pass.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/predicate.TypedGenerationChangedPredicate.
/// </summary>
public sealed class GenerationChangedPredicate<T> : IPredicate<T>
    where T : IKubernetesObject<V1ObjectMeta>
{
    public bool Create(CreateEvent<T> e) => true;
    public bool Delete(DeleteEvent<T> e) => true;
    public bool Generic(GenericEvent<T> e) => true;

    public bool Update(UpdateEvent<T> e)
    {
        if (e.ObjectOld is null || e.ObjectNew is null)
        {
            return false;
        }

        return e.ObjectOld.Metadata?.Generation != e.ObjectNew.Metadata?.Generation;
    }
}

/// <summary>
/// Passes Update events only when <c>metadata.resourceVersion</c> has changed.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/predicate.TypedResourceVersionChangedPredicate.
/// </summary>
public sealed class ResourceVersionChangedPredicate<T> : IPredicate<T>
    where T : IKubernetesObject<V1ObjectMeta>
{
    public bool Create(CreateEvent<T> e) => true;
    public bool Delete(DeleteEvent<T> e) => true;
    public bool Generic(GenericEvent<T> e) => true;

    public bool Update(UpdateEvent<T> e)
    {
        if (e.ObjectOld is null || e.ObjectNew is null)
        {
            return false;
        }

        return !string.Equals(
            e.ObjectOld.Metadata?.ResourceVersion,
            e.ObjectNew.Metadata?.ResourceVersion,
            StringComparison.Ordinal);
    }
}

/// <summary>
/// Passes Update events only when <c>metadata.annotations</c> has changed.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/predicate.TypedAnnotationChangedPredicate.
/// </summary>
public sealed class AnnotationChangedPredicate<T> : IPredicate<T>
    where T : IKubernetesObject<V1ObjectMeta>
{
    public bool Create(CreateEvent<T> e) => true;
    public bool Delete(DeleteEvent<T> e) => true;
    public bool Generic(GenericEvent<T> e) => true;

    public bool Update(UpdateEvent<T> e)
    {
        if (e.ObjectOld is null || e.ObjectNew is null)
        {
            return false;
        }

        return !DictionaryEquals(e.ObjectOld.Metadata?.Annotations, e.ObjectNew.Metadata?.Annotations);
    }

    internal static bool DictionaryEquals(IDictionary<string, string>? left, IDictionary<string, string>? right)
    {
        var leftCount = left?.Count ?? 0;
        var rightCount = right?.Count ?? 0;
        if (leftCount != rightCount)
        {
            return false;
        }

        if (leftCount == 0)
        {
            return true;
        }

        foreach (var (k, v) in left!)
        {
            if (!right!.TryGetValue(k, out var rv) || !string.Equals(v, rv, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Passes Update events only when <c>metadata.labels</c> has changed.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/predicate.TypedLabelChangedPredicate.
/// </summary>
public sealed class LabelChangedPredicate<T> : IPredicate<T>
    where T : IKubernetesObject<V1ObjectMeta>
{
    public bool Create(CreateEvent<T> e) => true;
    public bool Delete(DeleteEvent<T> e) => true;
    public bool Generic(GenericEvent<T> e) => true;

    public bool Update(UpdateEvent<T> e)
    {
        if (e.ObjectOld is null || e.ObjectNew is null)
        {
            return false;
        }

        return !AnnotationChangedPredicate<T>.DictionaryEquals(
            e.ObjectOld.Metadata?.Labels,
            e.ObjectNew.Metadata?.Labels);
    }
}

/// <summary>
/// Logical AND combinator across multiple predicates.
/// </summary>
public sealed class AndPredicate<T> : IPredicate<T>
{
    private readonly IPredicate<T>[] _predicates;

    public AndPredicate(params IPredicate<T>[] predicates)
    {
        ArgumentNullException.ThrowIfNull(predicates);
        _predicates = predicates;
    }

    public bool Create(CreateEvent<T> e) => _predicates.All(p => p.Create(e));
    public bool Delete(DeleteEvent<T> e) => _predicates.All(p => p.Delete(e));
    public bool Update(UpdateEvent<T> e) => _predicates.All(p => p.Update(e));
    public bool Generic(GenericEvent<T> e) => _predicates.All(p => p.Generic(e));
}

/// <summary>
/// Logical OR combinator across multiple predicates.
/// </summary>
public sealed class OrPredicate<T> : IPredicate<T>
{
    private readonly IPredicate<T>[] _predicates;

    public OrPredicate(params IPredicate<T>[] predicates)
    {
        ArgumentNullException.ThrowIfNull(predicates);
        _predicates = predicates;
    }

    public bool Create(CreateEvent<T> e) => _predicates.Any(p => p.Create(e));
    public bool Delete(DeleteEvent<T> e) => _predicates.Any(p => p.Delete(e));
    public bool Update(UpdateEvent<T> e) => _predicates.Any(p => p.Update(e));
    public bool Generic(GenericEvent<T> e) => _predicates.Any(p => p.Generic(e));
}

/// <summary>
/// Logical NOT combinator inverting an inner predicate.
/// </summary>
public sealed class NotPredicate<T> : IPredicate<T>
{
    private readonly IPredicate<T> _inner;

    public NotPredicate(IPredicate<T> inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
    }

    public bool Create(CreateEvent<T> e) => !_inner.Create(e);
    public bool Delete(DeleteEvent<T> e) => !_inner.Delete(e);
    public bool Update(UpdateEvent<T> e) => !_inner.Update(e);
    public bool Generic(GenericEvent<T> e) => !_inner.Generic(e);
}
