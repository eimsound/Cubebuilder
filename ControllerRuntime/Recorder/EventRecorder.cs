using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using ControllerRuntime.Client;
using k8s;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using KubeMachinery.Validation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ControllerRuntime.Recorder;

/// <summary>
/// Standard Kubernetes Event types.
/// </summary>
public static class EventType
{
    public const string Normal = "Normal";
    public const string Warning = "Warning";
}

/// <summary>
/// Recorded Kubernetes event entry captured by <see cref="FakeEventRecorder"/>.
/// </summary>
public sealed record RecordedEvent(
    NamespacedName ObjectKey,
    string ApiVersion,
    string Kind,
    string EventType,
    string Reason,
    string Message,
    DateTimeOffset Timestamp);

/// <summary>
/// Client-side correlation, deduplication, and token-bucket spam filtering options for <see cref="KubeEventRecorder"/>.
/// Mirrors <c>k8s.io/client-go/tools/record.CorrelatorOptions</c>.
/// </summary>
public sealed class EventRecorderOptions
{
    /// <summary>
    /// Maximum burst of events allowed per involved object and event type before spam filtering drops events.
    /// Mirrors <c>client-go</c> <c>defaultSpamBurst</c> (25). Set &lt;= 0 to disable spam throttling.
    /// </summary>
    public int Burst { get; set; } = 25;

    /// <summary>
    /// Token refill rate in events per second per involved object and event type.
    /// Mirrors <c>client-go</c> <c>defaultSpamQPS</c> (1 / 300s).
    /// </summary>
    public double Qps { get; set; } = 1.0 / 300.0;

    /// <summary>
    /// Maximum gap between similar events before the distinct-message set is reset.
    /// Correlated counts and first timestamps persist until their LRU entries are evicted.
    /// Set &lt;= <see cref="TimeSpan.Zero"/> to disable deduplication and reason aggregation.
    /// </summary>
    public TimeSpan AggregationWindow { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Number of distinct messages sharing the same <c>(source, involvedObject, eventType, reason)</c> within
    /// <see cref="AggregationWindow"/> at which events are combined under <c>"(combined from similar events): &lt;message&gt;"</c>.
    /// Mirrors <c>client-go</c> <c>defaultAggregateMaxEvents</c> (10). Set &lt;= 0 to disable reason-based aggregation.
    /// </summary>
    public int MaxSimilarEvents { get; set; } = 10;

    /// <summary>
    /// Maximum number of distinct correlation, aggregation, and spam keys cached in memory (LRU evicted).
    /// Mirrors <c>client-go</c> <c>maxLruCacheEntries</c> (4096).
    /// </summary>
    public int MaxCacheEntries { get; set; } = 4096;

    /// <summary>
    /// Delivery queue capacity. <see cref="KubeEventRecorder.Event"/> drops submissions when full,
    /// while <see cref="KubeEventRecorder.EventAsync"/> waits for space.
    /// Mirrors <c>client-go</c> <c>maxQueuedEvents</c> (1000).
    /// </summary>
    public int MaxQueuedEvents { get; set; } = 1000;

    /// <summary>
    /// Optional <see cref="System.TimeProvider"/> for deterministic testing.
    /// </summary>
    public TimeProvider? TimeProvider { get; set; }
}

/// <summary>
/// Emits Kubernetes Events associated with reconciled objects.
/// Mirrors k8s.io/client-go/tools/record.EventRecorder.
/// </summary>
public interface IEventRecorder
{
    void Event(IKubernetesObject<V1ObjectMeta> obj, string eventType, string reason, string message);
    void Eventf(IKubernetesObject<V1ObjectMeta> obj, string eventType, string reason, string messageFormat, params object[] args);
    Task EventAsync(IKubernetesObject<V1ObjectMeta> obj, string eventType, string reason, string message, CancellationToken cancellationToken = default);
}

/// <summary>
/// Emits <see cref="Corev1Event"/> objects to the Kubernetes API server via <see cref="IKubeClient"/>
/// with client-side <c>EventCorrelator</c> deduplication, reason-based aggregation, token-bucket spam filtering,
/// and a bounded background delivery queue.
/// </summary>
public sealed class KubeEventRecorder : IEventRecorder, IDisposable
{
    public const string CombinedSimilarEventsPrefix = "(combined from similar events): ";

    private static long _eventSequence;

    private readonly IKubeClient _client;
    private readonly string _componentName;
    private readonly EventRecorderOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly Channel<QueuedEvent> _channel;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Task _deliveryTask;
    private readonly Lock _flushLock = new();

    // The single delivery worker owns all correlation, aggregation and spam state.
    private readonly Dictionary<EventSpamKey, SpamBucketEntry> _spamBuckets = new();
    private readonly LinkedList<EventSpamKey> _spamLru = new();
    private readonly Dictionary<EventAggregationKey, ReasonAggregationEntry> _aggregations = new();
    private readonly LinkedList<EventAggregationKey> _aggregationLru = new();
    private readonly Dictionary<EventCorrelationKey, CorrelatedEventState> _correlations = new();
    private readonly LinkedList<EventCorrelationKey> _correlationLru = new();
    private TaskCompletionSource _drainedTcs = CreateCompletedTcs();
    private int _pendingOps;
    private int _disposed;

    public KubeEventRecorder(IKubeClient client, string componentName, ILogger? logger = null)
        : this(client, componentName, options: null, logger: logger)
    {
    }

    public KubeEventRecorder(
        IKubeClient client,
        string componentName,
        EventRecorderOptions? options,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(componentName);
        var effectiveOptions = options ?? new EventRecorderOptions();
        if (double.IsNaN(effectiveOptions.Qps) || effectiveOptions.Qps < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "EventRecorderOptions.Qps must be non-negative.");
        }

        if (effectiveOptions.MaxCacheEntries < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "EventRecorderOptions.MaxCacheEntries must be at least 1.");
        }

        if (effectiveOptions.MaxQueuedEvents < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "EventRecorderOptions.MaxQueuedEvents must be at least 1.");
        }

        _client = client;
        _componentName = componentName;
        _options = effectiveOptions;
        _timeProvider = effectiveOptions.TimeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger.Instance;
        _channel = Channel.CreateBounded<QueuedEvent>(new BoundedChannelOptions(effectiveOptions.MaxQueuedEvents)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
        _deliveryTask = Task.Run(ProcessQueueAsync);
    }

    public void Event(IKubernetesObject<V1ObjectMeta> obj, string eventType, string reason, string message)
    {
        ArgumentNullException.ThrowIfNull(obj);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var snapshot = CaptureSnapshot(obj);
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var nowTs = _timeProvider.GetTimestamp();
        var item = new QueuedEvent(snapshot, eventType, reason, message, nowUtc, nowTs);

        bool accepted;
        lock (_flushLock)
        {
            accepted = Volatile.Read(ref _disposed) == 0 && _channel.Writer.TryWrite(item);
            if (accepted)
            {
                BeginPendingOpLocked();
            }
        }

        if (!accepted)
        {
            _logger.LogWarning(
                "Unable to record Kubernetes Event ({Type} {Reason}) for {Namespace}/{Name}: too many queued events (max {MaxQueuedEvents}), dropped event.",
                eventType,
                reason,
                snapshot.EventNamespace,
                snapshot.ObjectName,
                _options.MaxQueuedEvents);
        }
    }

    public void Eventf(IKubernetesObject<V1ObjectMeta> obj, string eventType, string reason, string messageFormat, params object[] args)
    {
        var message = string.Format(CultureInfo.InvariantCulture, messageFormat, args);
        Event(obj, eventType, reason, message);
    }

    public Task FlushAsync(CancellationToken cancellationToken = default)
    {
        Task waitTask;
        lock (_flushLock)
        {
            waitTask = _pendingOps == 0 ? Task.CompletedTask : _drainedTcs.Task;
        }

        return waitTask.IsCompleted ? Task.CompletedTask : waitTask.WaitAsync(cancellationToken);
    }

    public async Task EventAsync(
        IKubernetesObject<V1ObjectMeta> obj,
        string eventType,
        string reason,
        string message,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(obj);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = new QueuedEvent(CaptureSnapshot(obj), eventType, reason, message,
            _timeProvider.GetUtcNow().UtcDateTime, _timeProvider.GetTimestamp(), completion, cancellationToken);

        // Flush must also wait for submissions blocked on queue capacity. Once accepted,
        // only the worker decrements the count, even if the caller cancels while queued.
        lock (_flushLock)
        {
            BeginPendingOpLocked();
        }

        try
        {
            await _channel.Writer.WriteAsync(item, cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            CompletePendingOp();
            throw new ObjectDisposedException(nameof(KubeEventRecorder));
        }
        catch
        {
            CompletePendingOp();
            throw;
        }

        using var registration = cancellationToken.UnsafeRegister(
            static (state, token) => ((TaskCompletionSource)state!).TrySetCanceled(token), completion);
        await completion.Task.ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _channel.Writer.TryComplete();
        try
        {
            _shutdownCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static TaskCompletionSource CreateCompletedTcs()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.TrySetResult();
        return tcs;
    }

    private void BeginPendingOpLocked()
    {
        if (_pendingOps++ == 0)
        {
            _drainedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private void CompletePendingOp()
    {
        TaskCompletionSource? completed = null;
        lock (_flushLock)
        {
            if (--_pendingOps == 0)
            {
                completed = _drainedTcs;
            }
        }

        completed?.TrySetResult();
    }

    private async Task ProcessQueueAsync()
    {
        try
        {
            await foreach (var item in _channel.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
            {
                try
                {
                    using var linked = item.CancellationToken.CanBeCanceled
                        ? CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token, item.CancellationToken)
                        : null;
                    var token = linked?.Token ?? _shutdownCts.Token;
                    token.ThrowIfCancellationRequested();
                    await DeliverEventAsync(item, token, retry: item.Completion is null).ConfigureAwait(false);
                    item.Completion?.TrySetResult();
                }
                catch (OperationCanceledException) when (item.CancellationToken.IsCancellationRequested || _shutdownCts.IsCancellationRequested)
                {
                    item.Completion?.TrySetCanceled(item.CancellationToken.IsCancellationRequested
                        ? item.CancellationToken : _shutdownCts.Token);
                }
                catch (Exception ex) when (item.Completion is not null)
                {
                    item.Completion.TrySetException(ex);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Failed to record Kubernetes Event ({Type} {Reason}) for {Name}.",
                        item.EventType,
                        item.Reason,
                        item.Snapshot.ObjectName);
                }
                finally
                {
                    CompletePendingOp();
                }
            }
        }
        finally
        {
            _shutdownCts.Dispose();
        }
    }

    private async Task DeliverEventAsync(QueuedEvent item, CancellationToken cancellationToken, bool retry)
    {
        if (!TryCorrelateAndFilter(
                item.Snapshot,
                item.EventType,
                item.Reason,
                item.Message,
                item.SubmittedUtc,
                item.SubmittedTimestamp,
                out var correlationState,
                out var effectiveMessage))
        {
            _logger.LogDebug(
                "Dropping throttled Kubernetes Event ({Type} {Reason}) for {Namespace}/{Name}.",
                item.EventType,
                item.Reason,
                item.Snapshot.EventNamespace,
                item.Snapshot.ObjectName);
            return;
        }

        await RecordCorrelatedAsync(
            item.Snapshot,
            correlationState,
            item.EventType,
            item.Reason,
            effectiveMessage,
            item.SubmittedUtc,
            retry,
            cancellationToken).ConfigureAwait(false);
    }

    internal static GroupVersionKind ResolveInvolvedObjectGvk(IKubernetesObject<V1ObjectMeta> obj, Scheme scheme)
    {
        if (!KubernetesRestHelper.TryInferGvk(obj.GetType(), obj, out var gvk, scheme))
            throw new ArgumentException($"Cannot resolve apiVersion and kind for event object of type {obj.GetType().Name}.", nameof(obj));

        return gvk;
    }

    private InvolvedObjectSnapshot CaptureSnapshot(IKubernetesObject<V1ObjectMeta> obj)
    {
        var rawNamespace = obj.Metadata?.NamespaceProperty;
        var eventNamespace = string.IsNullOrEmpty(rawNamespace) ? "default" : rawNamespace;
        var objName = obj.Metadata?.Name ?? "unknown";
        var gvk = ResolveInvolvedObjectGvk(obj, _client.Scheme);

        return new InvolvedObjectSnapshot(
            gvk,
            rawNamespace,
            eventNamespace,
            objName,
            obj.Metadata?.Uid,
            obj.Metadata?.ResourceVersion);
    }

    private bool TryCorrelateAndFilter(
        InvolvedObjectSnapshot snapshot,
        string eventType,
        string reason,
        string message,
        DateTime nowUtc,
        long nowTs,
        out CorrelatedEventState? correlationState,
        out string effectiveMessage)
    {
        // Match k8s.io/client-go/tools/record.EventCorrelator.EventObserve:
        // 1. Reason-based aggregation (EventAggregator)
        // 2. Local correlation observation & count increment (EventLogger.EventObserve)
        // 3. Token-bucket spam evaluation (EventSourceObjectSpamFilter)
        var isReasonAggregated = false;
        effectiveMessage = message;
        correlationState = null;

        if (_options.AggregationWindow > TimeSpan.Zero)
        {
            if (_options.MaxSimilarEvents > 0)
            {
                var aggKey = new EventAggregationKey(
                    _componentName,
                    snapshot.Gvk,
                    snapshot.RawNamespace ?? string.Empty,
                    snapshot.ObjectName,
                    snapshot.Uid ?? string.Empty,
                    eventType,
                    reason);

                if (!_aggregations.TryGetValue(aggKey, out var aggEntry))
                {
                    var node = _aggregationLru.AddFirst(aggKey);
                    aggEntry = new ReasonAggregationEntry(nowUtc, node);
                    _aggregations[aggKey] = aggEntry;
                    TrimAggregationCache();
                }
                else
                {
                    _aggregationLru.Remove(aggEntry.LruNode);
                    _aggregationLru.AddFirst(aggEntry.LruNode);
                    if (nowUtc - aggEntry.LastTimestampUtc > _options.AggregationWindow)
                    {
                        aggEntry.LocalMessages.Clear();
                    }

                    aggEntry.LastTimestampUtc = nowUtc;
                }

                aggEntry.LocalMessages.Add(message);
                if (aggEntry.LocalMessages.Count >= _options.MaxSimilarEvents)
                {
                    // Keep the distinct message set bounded at MaxSimilarEvents - 1 and route all
                    // overflowing messages in this window into the shared reason-aggregated Event.
                    aggEntry.LocalMessages.Remove(message);
                    isReasonAggregated = true;
                    effectiveMessage = CombinedSimilarEventsPrefix + message;
                }
            }

            var corrKey = new EventCorrelationKey(
                _componentName,
                snapshot.Gvk,
                snapshot.RawNamespace ?? string.Empty,
                snapshot.ObjectName,
                snapshot.Uid ?? string.Empty,
                eventType,
                reason,
                isReasonAggregated,
                isReasonAggregated ? string.Empty : message);

            if (!_correlations.TryGetValue(corrKey, out var state))
            {
                var node = _correlationLru.AddFirst(corrKey);
                state = new CorrelatedEventState(node, nowUtc);
                _correlations[corrKey] = state;
                TrimCorrelationCache();
            }
            else
            {
                _correlationLru.Remove(state.LruNode);
                _correlationLru.AddFirst(state.LruNode);
            }

            state.ObservedCount++;
            if (nowUtc > state.ObservedLastTimestampUtc)
                state.ObservedLastTimestampUtc = nowUtc;
            correlationState = state;
        }

        if (_options.Burst > 0 && !TryConsumeSpamToken(snapshot, eventType, nowTs))
        {
            return false;
        }

        return true;
    }

    private bool TryConsumeSpamToken(
        InvolvedObjectSnapshot snapshot,
        string eventType,
        long nowTs)
    {
        var spamKey = new EventSpamKey(
            _componentName,
            snapshot.Gvk,
            snapshot.RawNamespace ?? string.Empty,
            snapshot.ObjectName,
            snapshot.Uid ?? string.Empty,
            eventType);

        if (!_spamBuckets.TryGetValue(spamKey, out var bucket))
        {
            var node = _spamLru.AddFirst(spamKey);
            bucket = new SpamBucketEntry(_options.Burst, nowTs, node);
            _spamBuckets[spamKey] = bucket;
            TrimSpamCache();
        }
        else
        {
            _spamLru.Remove(bucket.LruNode);
            _spamLru.AddFirst(bucket.LruNode);
            var elapsedSeconds = _timeProvider.GetElapsedTime(bucket.LastTimestamp, nowTs).TotalSeconds;
            if (elapsedSeconds > 0)
            {
                if (_options.Qps > 0)
                {
                    bucket.Tokens = double.IsPositiveInfinity(_options.Qps)
                        ? _options.Burst
                        : Math.Min(_options.Burst, bucket.Tokens + (elapsedSeconds * _options.Qps));
                }

                bucket.LastTimestamp = nowTs;
            }
        }

        if (bucket.Tokens < 1.0)
        {
            return false;
        }

        bucket.Tokens -= 1.0;
        return true;
    }

    private void TrimSpamCache()
    {
        while (_spamBuckets.Count > _options.MaxCacheEntries && _spamLru.Last is { } oldest)
        {
            _spamLru.RemoveLast();
            _spamBuckets.Remove(oldest.Value);
        }
    }

    private void TrimAggregationCache()
    {
        while (_aggregations.Count > _options.MaxCacheEntries && _aggregationLru.Last is { } oldest)
        {
            _aggregationLru.RemoveLast();
            _aggregations.Remove(oldest.Value);
        }
    }

    private void TrimCorrelationCache()
    {
        while (_correlations.Count > _options.MaxCacheEntries && _correlationLru.Last is { } oldest)
        {
            _correlationLru.RemoveLast();
            _correlations.Remove(oldest.Value);
        }
    }

    private static bool IsTransient(Exception error) => error switch
    {
        KubeApiException api => (int)api.StatusCode is 429 or >= 500 and < 600,
        HttpRequestException http => http.StatusCode is null || (int)http.StatusCode is 429 or >= 500 and < 600,
        IOException or TimeoutException or OperationCanceledException => true,
        _ => false
    };

    // Retry the same write, keeping its name, count and timestamps stable across attempts.
    private async Task WriteAsync(Func<Task> write, bool retry, CancellationToken cancellationToken)
    {
        const int maxAttempts = 12;
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await write().ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (retry && attempt < maxAttempts &&
                !cancellationToken.IsCancellationRequested && IsTransient(ex))
            {
                var delay = attempt == 1
                    ? TimeSpan.FromMilliseconds(Random.Shared.Next(1, 10_000))
                    : TimeSpan.FromSeconds(10);
                await Task.Delay(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task RecordCorrelatedAsync(
        InvolvedObjectSnapshot snapshot,
        CorrelatedEventState? state,
        string eventType,
        string reason,
        string message,
        DateTime nowUtc,
        bool retry,
        CancellationToken cancellationToken)
    {
        if (state is null)
        {
            var standalone = BuildEvent(snapshot, eventType, reason, message, nowUtc, nowUtc, count: 1);
            await WriteAsync(() => _client.CreateAsync(standalone, cancellationToken: cancellationToken),
                retry, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!string.IsNullOrEmpty(state.ServerEventName))
        {
            var patchTarget = new Corev1Event
            {
                ApiVersion = "v1",
                Kind = "Event",
                Metadata = new V1ObjectMeta
                {
                    Name = state.ServerEventName,
                    NamespaceProperty = state.ServerEventNamespace
                }
            };

            var patchNode = new JsonObject
            {
                ["count"] = state.ObservedCount,
                ["lastTimestamp"] = JsonSerializer.SerializeToNode(state.ObservedLastTimestampUtc, KubeJsonSerializer.GetTypeInfo<DateTime>()),
                ["message"] = message
            };

            try
            {
                var patch = new RawPatch(PatchType.MergePatch, patchNode.ToJsonString());
                await WriteAsync(() => _client.PatchAsync(patchTarget, patch, cancellationToken: cancellationToken),
                    retry, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (KubeErrorHelper.IsNotFound(ex))
            {
                // Existing Event was deleted/expired on the API server; fall back to CreateAsync.
                state.ServerEventName = string.Empty;
            }
        }

        var freshEvent = BuildEvent(snapshot, eventType, reason, message,
            state.ObservedFirstTimestampUtc, state.ObservedLastTimestampUtc, state.ObservedCount);
        await WriteAsync(() => _client.CreateAsync(freshEvent, cancellationToken: cancellationToken),
            retry, cancellationToken).ConfigureAwait(false);
        state.ServerEventName = freshEvent.Metadata?.Name ?? string.Empty;
        state.ServerEventNamespace = freshEvent.Metadata?.NamespaceProperty ?? snapshot.EventNamespace;
    }

    private Corev1Event BuildEvent(
        InvolvedObjectSnapshot snapshot,
        string eventType,
        string reason,
        string message,
        DateTime firstTimestampUtc,
        DateTime lastTimestampUtc,
        int count) => new()
    {
        ApiVersion = "v1",
        Kind = "Event",
        Metadata = new V1ObjectMeta
        {
            Name = BuildSafeEventName(snapshot.ObjectName, lastTimestampUtc),
            NamespaceProperty = snapshot.EventNamespace
        },
        InvolvedObject = new V1ObjectReference
        {
            ApiVersion = snapshot.Gvk.ApiVersion,
            Kind = snapshot.Gvk.Kind,
            Name = snapshot.ObjectName,
            NamespaceProperty = snapshot.RawNamespace,
            Uid = snapshot.Uid,
            ResourceVersion = snapshot.ResourceVersion
        },
        Type = eventType,
        Reason = reason,
        Message = message,
        FirstTimestamp = firstTimestampUtc,
        LastTimestamp = lastTimestampUtc,
        Count = count,
        Source = new V1EventSource { Component = _componentName },
        ReportingComponent = _componentName,
        ReportingInstance = Environment.MachineName
    };

    internal static string BuildSafeEventName(string objName, DateTime utcNow)
    {
        var seq = Interlocked.Increment(ref _eventSequence);
        var suffix = $".{utcNow.Ticks:x}.{seq:x}";
        var maxPrefixLen = KubeValidation.Dns1123SubdomainMaxLength - suffix.Length;

        var sanitized = SanitizeDns1123Prefix(objName);
        if (sanitized.Length > maxPrefixLen)
        {
            sanitized = sanitized[..maxPrefixLen].TrimEnd('-', '.');
        }

        if (string.IsNullOrEmpty(sanitized))
        {
            sanitized = "event";
        }

        var name = sanitized + suffix;
        return KubeValidation.IsDns1123Subdomain(name).Count == 0 ? name : "event" + suffix;
    }

    private static string SanitizeDns1123Prefix(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "event";
        }

        var sb = new StringBuilder(raw.Length);
        var prevDot = false;
        foreach (var ch in raw.ToLowerInvariant())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '-')
            {
                sb.Append(ch);
                prevDot = false;
            }
            else if (ch == '.')
            {
                if (!prevDot && sb.Length > 0)
                {
                    sb.Append('.');
                    prevDot = true;
                }
            }
            else
            {
                sb.Append('-');
                prevDot = false;
            }
        }

        return sb.ToString().Trim('-', '.');
    }

    private readonly record struct InvolvedObjectSnapshot(
        GroupVersionKind Gvk,
        string? RawNamespace,
        string EventNamespace,
        string ObjectName,
        string? Uid,
        string? ResourceVersion);

    private readonly record struct QueuedEvent(
        InvolvedObjectSnapshot Snapshot,
        string EventType,
        string Reason,
        string Message,
        DateTime SubmittedUtc,
        long SubmittedTimestamp,
        TaskCompletionSource? Completion = null,
        CancellationToken CancellationToken = default);

    private readonly record struct EventSpamKey(
        string Component,
        GroupVersionKind Gvk,
        string Namespace,
        string Name,
        string Uid,
        string EventType);

    private readonly record struct EventAggregationKey(
        string Component,
        GroupVersionKind Gvk,
        string Namespace,
        string Name,
        string Uid,
        string EventType,
        string Reason);

    private readonly record struct EventCorrelationKey(
        string Component,
        GroupVersionKind Gvk,
        string Namespace,
        string Name,
        string Uid,
        string EventType,
        string Reason,
        bool IsAggregated,
        string Message);

    private sealed class SpamBucketEntry(double tokens, long lastTimestamp, LinkedListNode<EventSpamKey> lruNode)
    {
        public double Tokens { get; set; } = tokens;
        public long LastTimestamp { get; set; } = lastTimestamp;
        public LinkedListNode<EventSpamKey> LruNode { get; set; } = lruNode;
    }

    private sealed class ReasonAggregationEntry(DateTime lastTimestampUtc, LinkedListNode<EventAggregationKey> lruNode)
    {
        public HashSet<string> LocalMessages { get; } = new(StringComparer.Ordinal);
        public DateTime LastTimestampUtc { get; set; } = lastTimestampUtc;
        public LinkedListNode<EventAggregationKey> LruNode { get; set; } = lruNode;
    }

    private sealed class CorrelatedEventState(LinkedListNode<EventCorrelationKey> lruNode, DateTime firstTimestampUtc)
    {
        public LinkedListNode<EventCorrelationKey> LruNode { get; set; } = lruNode;
        public DateTime ObservedFirstTimestampUtc { get; } = firstTimestampUtc;
        public DateTime ObservedLastTimestampUtc { get; set; } = firstTimestampUtc;
        public int ObservedCount { get; set; }
        public string ServerEventName { get; set; } = string.Empty;
        public string ServerEventNamespace { get; set; } = string.Empty;
    }
}

/// <summary>
/// Thread-safe in-memory <see cref="IEventRecorder"/> for asserting emitted events in operator unit tests.
/// Mirrors k8s.io/client-go/tools/record.FakeRecorder.
/// </summary>
public sealed class FakeEventRecorder : IEventRecorder
{
    private readonly Scheme _scheme;
    private readonly ConcurrentQueue<RecordedEvent> _events = new();

    public FakeEventRecorder(Scheme? scheme = null)
    {
        _scheme = scheme ?? Scheme.CreateDefault();
    }

    public IReadOnlyList<RecordedEvent> Events => _events.ToArray();

    public void Event(IKubernetesObject<V1ObjectMeta> obj, string eventType, string reason, string message)
    {
        ArgumentNullException.ThrowIfNull(obj);
        var key = NamespacedName.FromObject(obj);
        var gvk = KubeEventRecorder.ResolveInvolvedObjectGvk(obj, _scheme);
        _events.Enqueue(new RecordedEvent(key, gvk.ApiVersion, gvk.Kind, eventType, reason, message, DateTimeOffset.UtcNow));
    }

    public void Eventf(IKubernetesObject<V1ObjectMeta> obj, string eventType, string reason, string messageFormat, params object[] args)
    {
        var message = string.Format(CultureInfo.InvariantCulture, messageFormat, args);
        Event(obj, eventType, reason, message);
    }

    public Task EventAsync(
        IKubernetesObject<V1ObjectMeta> obj,
        string eventType,
        string reason,
        string message,
        CancellationToken cancellationToken = default)
    {
        Event(obj, eventType, reason, message);
        return Task.CompletedTask;
    }

    public void Clear()
    {
        while (_events.TryDequeue(out _))
        {
        }
    }
}
