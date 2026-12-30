using System.Runtime.InteropServices;
using ControllerRuntime.Builder;
using ControllerRuntime.Cluster;
using ControllerRuntime.Manager;
using k8s;
using k8s.Models;
using Microsoft.Extensions.Hosting;

namespace ControllerRuntime;

/// <summary>
/// No-op <see cref="IHostLifetime"/> preventing embedded Kestrel hosts (Healthz, Metrics, Webhooks) from installing
/// <c>ConsoleLifetime</c> POSIX signal handlers that would intercept <c>SIGTERM</c>/<c>SIGINT</c> outside the Manager.
/// </summary>
internal sealed class NullHostLifetime : IHostLifetime
{
    public static NullHostLifetime Instance { get; } = new();

    public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Owns the <c>SIGINT</c>/<c>SIGTERM</c> registrations created by <see cref="Ctrl.SetupSignalHandler"/>.
/// Cancels <see cref="Token"/> on the first signal for graceful Manager shutdown and exits with code 1 on a second signal.
/// </summary>
public sealed class SignalHandlerContext : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly List<PosixSignalRegistration> _posixRegistrations = [];
    private readonly ConsoleCancelEventHandler? _cancelKeyHandler;
    private readonly Action<int> _exitHandler;
    private int _signalCount;
    private int _disposed;

    public CancellationToken Token => _cts.Token;

    internal SignalHandlerContext(Action<int>? exitHandler)
    {
        _exitHandler = exitHandler ?? Environment.Exit;

        if (!OperatingSystem.IsWindows())
        {
            _posixRegistrations.Add(PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnPosixSignal));
            _posixRegistrations.Add(PosixSignalRegistration.Create(PosixSignal.SIGINT, OnPosixSignal));
        }
        else
        {
            _cancelKeyHandler = (_, e) =>
            {
                e.Cancel = true;
                HandleSignal();
            };
            Console.CancelKeyPress += _cancelKeyHandler;
        }
    }

    private void OnPosixSignal(PosixSignalContext context)
    {
        context.Cancel = true;
        HandleSignal();
    }

    internal void HandleSignal()
    {
        if (Interlocked.Increment(ref _signalCount) > 1)
        {
            _exitHandler(1);
            return;
        }

        if (Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public static implicit operator CancellationToken(SignalHandlerContext context) => context.Token;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var registration in _posixRegistrations)
        {
            registration.Dispose();
        }

        _posixRegistrations.Clear();

        if (_cancelKeyHandler is not null)
        {
            Console.CancelKeyPress -= _cancelKeyHandler;
        }

        _cts.Dispose();
    }
}

/// <summary>
/// Top-level convenience entry point mirroring <c>sigs.k8s.io/controller-runtime</c> (<c>ctrl</c>).
/// </summary>
public static class Ctrl
{
    private static int _signalHandlerRegistered;

    /// <summary>
    /// Registers a signal handler for <c>SIGTERM</c> and <c>SIGINT</c>, mirroring <c>ctrl.SetupSignalHandler()</c>.
    /// A cancellation token is cancelled on the first signal; if a second signal arrives, the process exits with code 1.
    /// </summary>
    public static SignalHandlerContext SetupSignalHandler(Action<int>? exitHandler = null)
    {
        // Only enforce single registration for process-wide default SetupSignalHandler() calls; test hooks with custom exitHandler may construct multiple contexts if disposed.
        if (exitHandler is null && Interlocked.CompareExchange(ref _signalHandlerRegistered, 1, 0) != 0)
        {
            throw new InvalidOperationException("SetupSignalHandler can only be called once per process.");
        }

        return new SignalHandlerContext(exitHandler);
    }

    public static ICluster NewCluster(KubernetesClientConfiguration? config = null, ClusterOptions? options = null) =>
        new Cluster.Cluster(config, options);

    public static IManager NewManager(KubernetesClientConfiguration? config = null, ManagerOptions? options = null) =>
        new Manager.Manager(config, options);

    public static ControllerBuilder NewControllerManagedBy(IManager manager) =>
        new(manager);

    public static WebhookBuilder NewWebhookManagedBy(IManager manager) =>
        new(manager);

    public static WebhookBuilder<T> NewWebhookManagedBy<T>(IManager manager)
        where T : class, IKubernetesObject<V1ObjectMeta> =>
        new(manager);

    public static KubernetesClientConfiguration GetConfig()
    {
        var explicitConfig = Environment.GetEnvironmentVariable("KUBECONFIG");
        if (string.IsNullOrWhiteSpace(explicitConfig) && KubernetesClientConfiguration.IsInCluster())
        {
            return KubernetesClientConfiguration.InClusterConfig();
        }

        return KubeConfigLoader.Load(explicitConfig,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    }

    public static KubernetesClientConfiguration GetConfigOrDie()
    {
        try
        {
            return GetConfig();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Unable to load Kubernetes client configuration: {ex.Message}");
            Environment.Exit(1);
            throw;
        }
    }
}
