namespace ControllerRuntime.Manager;

/// <summary>
/// A component managed by <see cref="IManager"/> that runs until its cancellation token is signaled.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/manager.Runnable.
/// </summary>
public interface IRunnable
{
    Task StartAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Allows a runnable to specify whether it requires leader election before starting.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/manager.LeaderElectionRunnable.
/// </summary>
public interface ILeaderElectionRunnable : IRunnable
{
    bool NeedLeaderElection { get; }
}

/// <summary>
/// Delegate adapter implementing <see cref="ILeaderElectionRunnable"/>.
/// </summary>
public sealed class RunnableFunc : ILeaderElectionRunnable
{
    private readonly Func<CancellationToken, Task> _startFunc;

    public bool NeedLeaderElection { get; }

    public RunnableFunc(Func<CancellationToken, Task> startFunc, bool needLeaderElection = true)
    {
        ArgumentNullException.ThrowIfNull(startFunc);
        _startFunc = startFunc;
        NeedLeaderElection = needLeaderElection;
    }

    public Task StartAsync(CancellationToken cancellationToken) => _startFunc(cancellationToken);
}
