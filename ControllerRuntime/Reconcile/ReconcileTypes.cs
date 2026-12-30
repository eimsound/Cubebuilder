using KubeMachinery.Schema;

namespace ControllerRuntime.Reconcile;

/// <summary>
/// Contains the information necessary to reconcile a Kubernetes object.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/reconcile.Request.
/// </summary>
public readonly record struct ReconcileRequest(NamespacedName NamespacedName)
{
    public ReconcileRequest(string @namespace, string name)
        : this(new NamespacedName(@namespace, name))
    {
    }

    public string Namespace => NamespacedName.Namespace;
    public string Name => NamespacedName.Name;

    public override string ToString() => NamespacedName.ToString();
}

/// <summary>
/// Result of a Reconcile invocation controlling whether and when the request should be requeued.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/reconcile.Result.
/// </summary>
public readonly record struct ReconcileResult(bool Requeue = false, TimeSpan RequeueAfter = default)
{
    public static ReconcileResult Empty => default;

    public bool IsZero => !Requeue && RequeueAfter <= TimeSpan.Zero;

    public static ReconcileResult RequeueNow() => new(Requeue: true);

    public static ReconcileResult After(TimeSpan delay) => new(Requeue: false, RequeueAfter: delay);
}

/// <summary>
/// Implements a Kubernetes reconciliation loop for a particular API type.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/reconcile.Reconciler.
/// </summary>
public interface IReconciler
{
    Task<ReconcileResult> ReconcileAsync(ReconcileRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Delegate adapter allowing functions or lambdas to implement <see cref="IReconciler"/>.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/reconcile.Func.
/// </summary>
public sealed class ReconcileFunc : IReconciler
{
    private readonly Func<ReconcileRequest, CancellationToken, Task<ReconcileResult>> _func;

    public ReconcileFunc(Func<ReconcileRequest, CancellationToken, Task<ReconcileResult>> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        _func = func;
    }

    public ReconcileFunc(Func<ReconcileRequest, Task<ReconcileResult>> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        _func = (req, _) => func(req);
    }

    public Task<ReconcileResult> ReconcileAsync(ReconcileRequest request, CancellationToken cancellationToken = default) =>
        _func(request, cancellationToken);
}

/// <summary>
/// Exception wrapper signaling a permanent reconciliation error that must NOT be requeued by the controller.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/reconcile.TerminalError.
/// </summary>
public sealed class TerminalError : Exception
{
    public TerminalError(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }

    public TerminalError(Exception innerException)
        : base($"Terminal error: {innerException?.Message}", innerException)
    {
        ArgumentNullException.ThrowIfNull(innerException);
    }

    public static bool IsTerminal(Exception? exception)
    {
        var current = exception;
        while (current is not null)
        {
            if (current is TerminalError)
            {
                return true;
            }

            current = current.InnerException;
        }

        return false;
    }
}
