using ControllerRuntime.Reconcile;
using ControllerRuntime.WorkQueue;
using Microsoft.Extensions.Logging;

namespace ControllerRuntime.Controller;

/// <summary>
/// Options controlling <see cref="Controller"/> concurrency, retry rate limiting, timeouts, and leader election.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/controller.Options.
/// </summary>
public sealed class ControllerOptions
{
    public int MaxConcurrentReconciles { get; set; } = 1;
    public bool RecoverPanic { get; set; } = true;
    public TimeSpan CacheSyncTimeout { get; set; } = TimeSpan.FromMinutes(2);
    public TimeSpan? ReconciliationTimeout { get; set; }
    public IRateLimiter<ReconcileRequest>? RateLimiter { get; set; }
    public bool? NeedLeaderElection { get; set; }
    public ILogger? Logger { get; set; }
}
