using System.Runtime.ExceptionServices;
using ControllerRuntime.Client;
using ControllerRuntime.Metrics;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ControllerRuntime.LeaderElection;

public sealed class LeaderElectionLostException : Exception
{
    public LeaderElectionLostException() : base("Leader election renewal deadline exceeded.") { }
}

/// <summary>
/// Configuration for Kubernetes Lease-based leader election.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/leaderelection.Options.
/// </summary>
public sealed class LeaderElectionOptions
{
    public bool Enabled { get; set; }
    public string LeaseName { get; set; } = string.Empty;
    public string LeaseNamespace { get; set; } = string.Empty;
    public string Identity { get; set; } = $"{Environment.MachineName}-{Guid.NewGuid().ToString("N")[..8]}";
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(15);
    public TimeSpan RenewDeadline { get; set; } = TimeSpan.FromSeconds(10);
    public TimeSpan RetryPeriod { get; set; } = TimeSpan.FromSeconds(2);
    public bool ReleaseOnCancel { get; set; }
    public TimeSpan? ShutdownTimeout { get; set; }
}

/// <summary>
/// Coordinates active/standby leader election among controller manager replicas.
/// </summary>
public interface ILeaderElector
{
    bool IsLeader { get; }
    string Identity { get; }

    Task RunAsync(
        Func<CancellationToken, Task> onStartedLeading,
        Action? onStoppedLeading = null,
        Action<string>? onNewLeader = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Kubernetes <see cref="V1Lease"/> (<c>coordination.k8s.io/v1</c>) leader elector using
/// optimistic concurrency (<c>resourceVersion</c>) via <see cref="IKubeClient"/>
/// and monotonic local observation timestamps immune to cross-node clock skew.
/// Mirrors k8s.io/client-go/tools/leaderelection.LeaderElector.
/// </summary>
public sealed class LeaseLeaderElector : ILeaderElector
{
    private const string InClusterNamespaceFile = "/var/run/secrets/kubernetes.io/serviceaccount/namespace";

    private readonly IKubeClient _client;
    private readonly LeaderElectionOptions _options;
    private readonly string _leaseNamespace;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private volatile bool _isLeader;
    private string _observedLeader = string.Empty;
    private ObservedLeaseRecord? _observedRecord;
    private long _observedTimestamp;

    public bool IsLeader => _isLeader;
    public string Identity => _options.Identity;
    public string LeaseNamespace => _leaseNamespace;

    public LeaseLeaderElector(
        IKubeClient client,
        LeaderElectionOptions options,
        ILogger? logger = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.LeaseName))
        {
            throw new ArgumentException("LeaderElectionOptions.LeaseName must be non-empty.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.Identity))
        {
            throw new ArgumentException("LeaderElectionOptions.Identity must be non-empty.", nameof(options));
        }

        if (options.LeaseDuration <= options.RenewDeadline)
        {
            throw new ArgumentException("LeaseDuration must be greater than RenewDeadline.", nameof(options));
        }

        if (options.RetryPeriod <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "RetryPeriod must be positive.");

        if (options.RenewDeadline <= options.RetryPeriod)
        {
            throw new ArgumentException("RenewDeadline must be greater than RetryPeriod.", nameof(options));
        }

        _client = client;
        _options = options;
        _leaseNamespace = ResolveLeaseNamespace(options.LeaseNamespace);
        _logger = logger ?? NullLogger.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task RunAsync(
        Func<CancellationToken, Task> onStartedLeading,
        Action? onStoppedLeading = null,
        Action<string>? onNewLeader = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onStartedLeading);
        ControllerMetrics.RecordLeaderElectionMasterStatus(_options.LeaseName, isLeader: false);

        var acquired = await AcquireAsync(onNewLeader, cancellationToken).ConfigureAwait(false);
        if (!acquired)
        {
            return;
        }

        _isLeader = true;
        ControllerMetrics.RecordLeaderElectionMasterStatus(_options.LeaseName, isLeader: true);
        using var leaderCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var renewCts = new CancellationTokenSource();
        var leaderToken = leaderCts.Token;
        var leadingTask = Task.Run(() => onStartedLeading(leaderToken), CancellationToken.None);
        var renewTask = RenewLoopAsync(onNewLeader, renewCts.Token);
        var cancelTask = WaitForCancellationAsync(cancellationToken);
        Exception? leadingFault = null;
        var lost = false;
        var drained = false;

        var first = await Task.WhenAny(leadingTask, renewTask, cancelTask).ConfigureAwait(false);
        if (first == renewTask)
        {
            // Lease renewal failed past RenewDeadline while leading.
            lost = true;
            _isLeader = false;
            ControllerMetrics.RecordLeaderElectionMasterStatus(_options.LeaseName, isLeader: false);
            var stopAll = Task.WhenAll(leaderCts.CancelAsync(), renewCts.CancelAsync());
            onStoppedLeading?.Invoke();
            try
            {
                await Task.WhenAll(stopAll, leadingTask, renewTask).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch
            {
            }

            throw new LeaderElectionLostException();
        }

        if (first == leadingTask)
        {
            // onStartedLeading completed or faulted on its own; all leader work inside it has already exited.
            drained = true;
            try
            {
                await leadingTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (leaderCts.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                leadingFault = ex;
            }
        }
        else
        {
            // Graceful cancellation requested: keep renewing the lease while leadingTask drains!
            await leaderCts.CancelAsync().ConfigureAwait(false);
            var drainBound = _options.ShutdownTimeout is { } timeout && timeout >= TimeSpan.Zero
                ? Task.Delay(timeout, _timeProvider, CancellationToken.None)
                : Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None);
            var drainWinner = await Task.WhenAny(leadingTask, renewTask, drainBound).ConfigureAwait(false);

            if (drainWinner == renewTask)
            {
                lost = true;
                _isLeader = false;
                ControllerMetrics.RecordLeaderElectionMasterStatus(_options.LeaseName, isLeader: false);
                await renewCts.CancelAsync().ConfigureAwait(false);
                onStoppedLeading?.Invoke();
                throw new LeaderElectionLostException();
            }

            if (drainWinner == leadingTask)
            {
                drained = true;
                try
                {
                    await leadingTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (leaderCts.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    leadingFault = ex;
                }
            }
            else
            {
                leadingFault = new TimeoutException(
                    $"Timed out after {_options.ShutdownTimeout} waiting for leader tasks to drain; skipping voluntary lease release.");
            }
        }

        _isLeader = false;
        ControllerMetrics.RecordLeaderElectionMasterStatus(_options.LeaseName, isLeader: false);
        await renewCts.CancelAsync().ConfigureAwait(false);
        try
        {
            await renewTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        // Never voluntarily release the lease if leader tasks have not finished draining!
        if (!lost && drained && _options.ReleaseOnCancel && (cancellationToken.IsCancellationRequested || leadingFault is not null))
        {
            await TryReleaseAsync().ConfigureAwait(false);
        }

        onStoppedLeading?.Invoke();
        if (leadingFault is not null)
        {
            ExceptionDispatchInfo.Capture(leadingFault).Throw();
        }
    }

    private static Task WaitForCancellationAsync(CancellationToken token)
    {
        if (token.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        token.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), tcs);
        return tcs.Task;
    }

    private async Task<bool> AcquireAsync(Action<string>? onNewLeader, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var acquired = await TryAcquireOrRenewWithTimeoutAsync(onNewLeader, _options.RenewDeadline, cancellationToken).ConfigureAwait(false);
            if (acquired)
            {
                _logger.LogInformation("Successfully acquired lease {Namespace}/{Name} as {Identity}",
                    _leaseNamespace, _options.LeaseName, _options.Identity);
                return true;
            }

            try
            {
                await Task.Delay(_options.RetryPeriod, _timeProvider, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        return false;
    }

    private async Task RenewLoopAsync(Action<string>? onNewLeader, CancellationToken cancellationToken)
    {
        var lastSuccessTimestamp = _timeProvider.GetTimestamp();

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var budget = _options.RenewDeadline - _timeProvider.GetElapsedTime(lastSuccessTimestamp);
                if (budget <= TimeSpan.Zero) return;
                var delay = budget < _options.RetryPeriod ? budget : _options.RetryPeriod;
                await Task.Delay(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var elapsed = _timeProvider.GetElapsedTime(lastSuccessTimestamp);
            var remaining = _options.RenewDeadline - elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                _logger.LogWarning("Failed to renew lease {Namespace}/{Name} within deadline ({Deadline}); stepping down.",
                    _leaseNamespace, _options.LeaseName, _options.RenewDeadline);
                return;
            }

            var renewed = await TryAcquireOrRenewWithTimeoutAsync(onNewLeader, remaining, cancellationToken).ConfigureAwait(false);
            if (renewed)
            {
                lastSuccessTimestamp = _timeProvider.GetTimestamp();
                continue;
            }

            if (_timeProvider.GetElapsedTime(lastSuccessTimestamp) >= _options.RenewDeadline)
            {
                _logger.LogWarning("Failed to renew lease {Namespace}/{Name} within deadline ({Deadline}); stepping down.",
                    _leaseNamespace, _options.LeaseName, _options.RenewDeadline);
                return;
            }
        }
    }

    private async Task<bool> TryAcquireOrRenewWithTimeoutAsync(
        Action<string>? onNewLeader,
        TimeSpan attemptTimeout,
        CancellationToken cancellationToken)
    {
        if (attemptTimeout <= TimeSpan.Zero)
        {
            return false;
        }

        using var timeoutCts = new CancellationTokenSource(attemptTimeout, _timeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            return await TryAcquireOrRenewAsync(onNewLeader, linkedCts.Token).WaitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Lease acquire/renew attempt timed out after {Timeout} for {Namespace}/{Name}.",
                attemptTimeout, _leaseNamespace, _options.LeaseName);
            return false;
        }
    }

    private async Task<bool> TryAcquireOrRenewAsync(Action<string>? onNewLeader, CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var key = new NamespacedName(_leaseNamespace, _options.LeaseName);
        var durationSeconds = Math.Max(1, (int)Math.Ceiling(_options.LeaseDuration.TotalSeconds));

        V1Lease? existing = null;
        try
        {
            existing = await _client.GetAsync<V1Lease>(key, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (KubeErrorHelper.IsNotFound(ex))
        {
            // Lease does not exist yet: try to create it
            var lease = new V1Lease
            {
                ApiVersion = "coordination.k8s.io/v1",
                Kind = "Lease",
                Metadata = new V1ObjectMeta
                {
                    Name = _options.LeaseName,
                    NamespaceProperty = _leaseNamespace
                },
                Spec = new V1LeaseSpec
                {
                    HolderIdentity = _options.Identity,
                    LeaseDurationSeconds = durationSeconds,
                    AcquireTime = now,
                    RenewTime = now,
                    LeaseTransitions = 0
                }
            };

            try
            {
                await _client.CreateAsync(lease, cancellationToken: cancellationToken).ConfigureAwait(false);
                RecordObservedSpec(lease.Spec);
                NotifyLeaderIfChanged(_options.Identity, onNewLeader);
                return true;
            }
            catch (Exception createEx) when (KubeErrorHelper.IsAlreadyExists(createEx) || KubeErrorHelper.IsConflict(createEx))
            {
                return false;
            }
            catch (Exception createEx)
            {
                _logger.LogWarning(createEx, "Error creating lease {Namespace}/{Name}.", _leaseNamespace, _options.LeaseName);
                return false;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error reading lease {Namespace}/{Name}.", _leaseNamespace, _options.LeaseName);
            return false;
        }

        existing.Spec ??= new V1LeaseSpec();
        var currentHolder = existing.Spec.HolderIdentity ?? string.Empty;
        NotifyLeaderIfChanged(currentHolder, onNewLeader);

        var observed = ObservedLeaseRecord.FromSpec(existing.Spec);
        if (_observedRecord is null || _observedRecord != observed)
        {
            _observedRecord = observed;
            _observedTimestamp = _timeProvider.GetTimestamp();
        }

        var isSelf = string.Equals(currentHolder, _options.Identity, StringComparison.Ordinal);
        var isEmpty = string.IsNullOrEmpty(currentHolder);
        var leaseDuration = TimeSpan.FromSeconds(Math.Max(1, existing.Spec.LeaseDurationSeconds ?? durationSeconds));
        var isExpired = _timeProvider.GetElapsedTime(_observedTimestamp) >= leaseDuration;

        if (!isSelf && !isEmpty && !isExpired)
        {
            return false;
        }

        if (!isSelf)
        {
            existing.Spec.AcquireTime = now;
            existing.Spec.LeaseTransitions = (existing.Spec.LeaseTransitions ?? 0) + (isEmpty ? 0 : 1);
        }

        existing.Spec.HolderIdentity = _options.Identity;
        existing.Spec.LeaseDurationSeconds = durationSeconds;
        existing.Spec.RenewTime = now;

        try
        {
            await _client.UpdateAsync(existing, cancellationToken: cancellationToken).ConfigureAwait(false);
            RecordObservedSpec(existing.Spec);
            NotifyLeaderIfChanged(_options.Identity, onNewLeader);
            return true;
        }
        catch (Exception ex) when (KubeErrorHelper.IsConflict(ex))
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error updating lease {Namespace}/{Name}.", _leaseNamespace, _options.LeaseName);
            return false;
        }
    }

    private async Task TryReleaseAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5), _timeProvider);
        try
        {
            var key = new NamespacedName(_leaseNamespace, _options.LeaseName);
            var existing = await _client.GetAsync<V1Lease>(key, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
            if (existing.Spec is null || !string.Equals(existing.Spec.HolderIdentity, _options.Identity, StringComparison.Ordinal))
            {
                return;
            }

            var now = _timeProvider.GetUtcNow().UtcDateTime;
            existing.Spec.HolderIdentity = string.Empty;
            existing.Spec.LeaseDurationSeconds = 1;
            existing.Spec.RenewTime = now;
            await _client.UpdateAsync(existing, cancellationToken: timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
            _logger.LogInformation("Released lease {Namespace}/{Name} for {Identity}",
                _leaseNamespace, _options.LeaseName, _options.Identity);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to release lease {Namespace}/{Name}.", _leaseNamespace, _options.LeaseName);
        }
    }

    private void RecordObservedSpec(V1LeaseSpec spec)
    {
        _observedRecord = ObservedLeaseRecord.FromSpec(spec);
        _observedTimestamp = _timeProvider.GetTimestamp();
    }

    private void NotifyLeaderIfChanged(string holder, Action<string>? onNewLeader)
    {
        if (string.IsNullOrEmpty(holder))
        {
            return;
        }

        if (!string.Equals(_observedLeader, holder, StringComparison.Ordinal))
        {
            _observedLeader = holder;
            onNewLeader?.Invoke(holder);
        }
    }

    internal static string ResolveLeaseNamespace(string? configuredNamespace, string? namespaceFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredNamespace))
        {
            return configuredNamespace.Trim();
        }

        var path = namespaceFilePath ?? InClusterNamespaceFile;
        try
        {
            if (File.Exists(path))
            {
                var detected = File.ReadAllText(path).Trim();
                if (!string.IsNullOrEmpty(detected))
                {
                    return detected;
                }
            }
        }
        catch
        {
        }

        return "default";
    }

    private sealed record ObservedLeaseRecord(
        string HolderIdentity,
        int? LeaseDurationSeconds,
        DateTime? AcquireTime,
        DateTime? RenewTime,
        int? LeaseTransitions)
    {
        public static ObservedLeaseRecord FromSpec(V1LeaseSpec spec) => new(
            spec.HolderIdentity ?? string.Empty,
            spec.LeaseDurationSeconds,
            spec.AcquireTime,
            spec.RenewTime,
            spec.LeaseTransitions);
    }
}
