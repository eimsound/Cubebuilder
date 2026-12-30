using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;

namespace ControllerRuntime.Metrics;

/// <summary>
/// Built-in <see cref="Meter"/> and standard Prometheus-aligned instruments for controller-runtime.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/internal/controller/metrics.
/// </summary>
public static class ControllerMetrics
{
    public const string MeterName = "ControllerRuntime";

    /// <summary>
    /// Upstream <c>controller_runtime_reconcile_time_seconds</c> histogram bucket boundaries
    /// (<c>pkg/internal/controller/metrics/metrics.go</c>).
    /// </summary>
    public static readonly IReadOnlyList<double> ReconcileTimeBuckets =
    [
        0.005, 0.01, 0.025, 0.05, 0.1, 0.15, 0.2, 0.25, 0.3, 0.35, 0.4, 0.45, 0.5, 0.6, 0.7, 0.8, 0.9, 1.0,
        1.25, 1.5, 1.75, 2.0, 2.5, 3.0, 3.5, 4.0, 4.5, 5.0, 6.0, 7.0, 8.0, 9.0, 10.0, 15.0, 20.0, 25.0, 30.0, 40.0, 50.0, 60.0
    ];

    /// <summary>
    /// Upstream <c>prometheus.ExponentialBuckets(10e-9, 10, 12)</c> histogram bucket boundaries
    /// used by workqueue and webhook latency histograms.
    /// </summary>
    public static readonly IReadOnlyList<double> ExponentialLatencyBuckets =
    [
        1e-8, 1e-7, 1e-6, 1e-5, 1e-4, 1e-3, 1e-2, 1e-1, 1.0, 10.0, 100.0, 1000.0
    ];

    public static readonly Meter Meter = new(MeterName, "0.1.0");

    public static readonly Counter<long> ReconcileTotal = Meter.CreateCounter<long>(
        "controller_runtime_reconcile_total",
        description: "Total number of reconciliations per controller");

    public static readonly Counter<long> ReconcileErrorsTotal = Meter.CreateCounter<long>(
        "controller_runtime_reconcile_errors_total",
        description: "Total number of reconciliation errors per controller");

    public static readonly Counter<long> TerminalReconcileErrorsTotal = Meter.CreateCounter<long>(
        "controller_runtime_terminal_reconcile_errors_total",
        description: "Total number of terminal reconciliation errors per controller");

    public static readonly Counter<long> ReconcilePanicsTotal = Meter.CreateCounter<long>(
        "controller_runtime_reconcile_panics_total",
        description: "Total number of reconciliation panics per controller");

    public static readonly Counter<long> ReconcileTimeoutsTotal = Meter.CreateCounter<long>(
        "controller_runtime_reconcile_timeouts_total",
        description: "Total number of reconciliation timeouts per controller");

    public static readonly Histogram<double> ReconcileTimeSeconds = Meter.CreateHistogram<double>(
        "controller_runtime_reconcile_time_seconds",
        unit: "s",
        description: "Length of time per reconciliation per controller",
        tags: null,
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = ReconcileTimeBuckets });

    public static readonly UpDownCounter<long> ActiveWorkers = Meter.CreateUpDownCounter<long>(
        "controller_runtime_active_workers",
        description: "Number of currently used workers per controller");

    public static readonly Gauge<long> MaxConcurrentReconciles = Meter.CreateGauge<long>(
        "controller_runtime_max_concurrent_reconciles",
        description: "Maximum number of concurrent reconciles per controller");

    public static readonly Gauge<double> LeaderElectionMasterStatus = Meter.CreateGauge<double>(
        "leader_election_master_status",
        description: "Gauge of if the reporting system is master of the relevant lease, 0 indicates backup, 1 indicates master");

    public static readonly UpDownCounter<long> WorkQueueDepth = Meter.CreateUpDownCounter<long>(
        "workqueue_depth",
        description: "Current depth of workqueue by workqueue and priority");

    public static readonly Counter<long> WorkQueueAddsTotal = Meter.CreateCounter<long>(
        "workqueue_adds_total",
        description: "Total number of adds handled by workqueue");

    public static readonly Counter<long> WorkQueueRetriesTotal = Meter.CreateCounter<long>(
        "workqueue_retries_total",
        description: "Total number of items added to the workqueue with a non-zero delay (rate-limited requeues, explicit RequeueAfter or AddAfter calls)");

    public static readonly Histogram<double> WorkQueueQueueDurationSeconds = Meter.CreateHistogram<double>(
        "workqueue_queue_duration_seconds",
        unit: "s",
        description: "How long in seconds an item stays in workqueue before being requested",
        tags: null,
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = ExponentialLatencyBuckets });

    public static readonly Histogram<double> WorkQueueWorkDurationSeconds = Meter.CreateHistogram<double>(
        "workqueue_work_duration_seconds",
        unit: "s",
        description: "How long in seconds processing an item from workqueue takes",
        tags: null,
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = ExponentialLatencyBuckets });

    private static readonly ConcurrentDictionary<long, WeakReference<IWorkQueueMetricsSource>> ActiveWorkQueues = new();
    private static long _nextWorkQueueId;

    public static readonly ObservableGauge<double> WorkQueueUnfinishedWorkSeconds = Meter.CreateObservableGauge(
        "workqueue_unfinished_work_seconds",
        observeValues: ObserveUnfinishedWorkSeconds,
        unit: "s",
        description: "How many seconds of work has been done that is in progress and hasn't been observed by work_duration");

    public static readonly ObservableGauge<double> WorkQueueLongestRunningProcessorSeconds = Meter.CreateObservableGauge(
        "workqueue_longest_running_processor_seconds",
        observeValues: ObserveLongestRunningProcessorSeconds,
        unit: "s",
        description: "How many seconds has the longest running processor for workqueue been running");

    public static readonly Counter<long> WebhookRequestsTotal = Meter.CreateCounter<long>(
        "controller_runtime_webhook_requests_total",
        description: "Total number of admission requests by HTTP status code");

    public static readonly UpDownCounter<long> WebhookRequestsInFlight = Meter.CreateUpDownCounter<long>(
        "controller_runtime_webhook_requests_in_flight",
        description: "Current number of admission requests being served");

    public static readonly Histogram<double> WebhookLatencySeconds = Meter.CreateHistogram<double>(
        "controller_runtime_webhook_latency_seconds",
        unit: "s",
        description: "Histogram of the latency of processing admission requests",
        tags: null,
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = ExponentialLatencyBuckets });

    public static readonly Counter<long> RestClientRequestsTotal = Meter.CreateCounter<long>(
        "rest_client_requests_total",
        description: "Number of HTTP requests, partitioned by status code, method, and host");

    public static readonly ObservableCounter<double> ProcessCpuSecondsTotal = Meter.CreateObservableCounter(
        "process_cpu_seconds_total",
        observeValue: static () =>
        {
            using var proc = Process.GetCurrentProcess();
            return proc.TotalProcessorTime.TotalSeconds;
        },
        unit: "s",
        description: "Total user and system CPU time spent in seconds");

    public static readonly ObservableGauge<long> ProcessResidentMemoryBytes = Meter.CreateObservableGauge(
        "process_resident_memory_bytes",
        observeValue: static () =>
        {
            using var proc = Process.GetCurrentProcess();
            return proc.WorkingSet64;
        },
        unit: "bytes",
        description: "Resident memory size in bytes");

    public static readonly ObservableGauge<long>? ProcessOpenFds = OperatingSystem.IsLinux()
        ? Meter.CreateObservableGauge(
            "process_open_fds",
            observeValue: static () =>
            {
                try
                {
                    return Directory.Exists("/proc/self/fd")
                        ? Directory.EnumerateFileSystemEntries("/proc/self/fd").LongCount()
                        : 0L;
                }
                catch
                {
                    return 0L;
                }
            },
            description: "Number of open file descriptors")
        : null;

    internal static void InitializeController(string name, int maxConcurrentReconciles)
    {
        var controller = new KeyValuePair<string, object?>("controller", name);
        foreach (var result in new[] { "error", "requeue_after", "requeue", "success" })
            ReconcileTotal.Add(0, controller, new KeyValuePair<string, object?>("result", result));

        ReconcileErrorsTotal.Add(0, controller);
        TerminalReconcileErrorsTotal.Add(0, controller);
        ReconcilePanicsTotal.Add(0, controller);
        ReconcileTimeoutsTotal.Add(0, controller);
        ActiveWorkers.Add(0, controller);
        RecordMaxConcurrentReconciles(name, maxConcurrentReconciles);
    }

    public static void RecordReconcileTimeout(string controllerName) =>
        ReconcileTimeoutsTotal.Add(1, new KeyValuePair<string, object?>("controller", controllerName));

    public static void RecordReconcileResult(string controllerName, string result, double durationSeconds)
    {
        ReconcileTotal.Add(1, new KeyValuePair<string, object?>("controller", controllerName), new KeyValuePair<string, object?>("result", result));
        ReconcileTimeSeconds.Record(durationSeconds, new KeyValuePair<string, object?>("controller", controllerName));
    }

    public static void RecordReconcileError(string controllerName, bool isTerminal = false)
    {
        ReconcileErrorsTotal.Add(1, new KeyValuePair<string, object?>("controller", controllerName));
        if (isTerminal)
        {
            TerminalReconcileErrorsTotal.Add(1, new KeyValuePair<string, object?>("controller", controllerName));
        }
    }

    public static void RecordReconcilePanic(string controllerName) =>
        ReconcilePanicsTotal.Add(1, new KeyValuePair<string, object?>("controller", controllerName));

    public static void RecordActiveWorkersDelta(string controllerName, long delta) =>
        ActiveWorkers.Add(delta, new KeyValuePair<string, object?>("controller", controllerName));

    public static void RecordMaxConcurrentReconciles(string controllerName, long maxConcurrentReconciles) =>
        MaxConcurrentReconciles.Record(maxConcurrentReconciles, new KeyValuePair<string, object?>("controller", controllerName));

    public static void RecordLeaderElectionMasterStatus(string leaseName, bool isLeader) =>
        LeaderElectionMasterStatus.Record(isLeader ? 1.0 : 0.0, new KeyValuePair<string, object?>("name", leaseName));

    public static void RecordWorkQueueDepthDelta(string queueName, long delta, string priority = "") =>
        WorkQueueDepth.Add(
            delta,
            new KeyValuePair<string, object?>("controller", queueName),
            new KeyValuePair<string, object?>("name", queueName),
            new KeyValuePair<string, object?>("priority", priority));

    public static void RecordWorkQueueAdd(string queueName) =>
        WorkQueueAddsTotal.Add(
            1,
            new KeyValuePair<string, object?>("controller", queueName),
            new KeyValuePair<string, object?>("name", queueName));

    public static void RecordWorkQueueRetry(string queueName) =>
        WorkQueueRetriesTotal.Add(
            1,
            new KeyValuePair<string, object?>("controller", queueName),
            new KeyValuePair<string, object?>("name", queueName));

    public static void RecordWorkQueueQueueDuration(string queueName, double durationSeconds) =>
        WorkQueueQueueDurationSeconds.Record(
            durationSeconds,
            new KeyValuePair<string, object?>("controller", queueName),
            new KeyValuePair<string, object?>("name", queueName));

    public static void RecordWorkQueueWorkDuration(string queueName, double durationSeconds) =>
        WorkQueueWorkDurationSeconds.Record(
            durationSeconds,
            new KeyValuePair<string, object?>("controller", queueName),
            new KeyValuePair<string, object?>("name", queueName));

    public static void RecordWebhookRequestsInFlightDelta(string webhookPath, long delta) =>
        WebhookRequestsInFlight.Add(delta, new KeyValuePair<string, object?>("webhook", webhookPath));

    public static void RecordWebhookRequest(string webhookPath, string code, double latencySeconds)
    {
        WebhookRequestsTotal.Add(
            1,
            new KeyValuePair<string, object?>("webhook", webhookPath),
            new KeyValuePair<string, object?>("code", code));
        WebhookLatencySeconds.Record(latencySeconds, new KeyValuePair<string, object?>("webhook", webhookPath));
    }

    public static void RecordRestClientRequest(string code, string method, string host) =>
        RestClientRequestsTotal.Add(
            1,
            new KeyValuePair<string, object?>("code", code),
            new KeyValuePair<string, object?>("method", method),
            new KeyValuePair<string, object?>("host", string.IsNullOrEmpty(host) ? "none" : host));

    internal static long RegisterWorkQueue(IWorkQueueMetricsSource source)
    {
        var id = Interlocked.Increment(ref _nextWorkQueueId);
        ActiveWorkQueues[id] = new WeakReference<IWorkQueueMetricsSource>(source);
        return id;
    }

    internal static void UnregisterWorkQueue(long id) => ActiveWorkQueues.TryRemove(id, out _);

    private static IEnumerable<Measurement<double>> ObserveUnfinishedWorkSeconds()
    {
        var totals = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (id, weakRef) in ActiveWorkQueues)
        {
            if (!weakRef.TryGetTarget(out var queue))
            {
                ActiveWorkQueues.TryRemove(id, out _);
                continue;
            }

            var (unfinished, _) = queue.ObserveProcessingWork();
            totals[queue.Name] = totals.GetValueOrDefault(queue.Name) + unfinished;
        }

        var measurements = new List<Measurement<double>>(totals.Count);
        foreach (var (name, value) in totals)
        {
            measurements.Add(new Measurement<double>(
                value,
                new KeyValuePair<string, object?>("controller", name),
                new KeyValuePair<string, object?>("name", name)));
        }

        return measurements;
    }

    private static IEnumerable<Measurement<double>> ObserveLongestRunningProcessorSeconds()
    {
        var maxByQueue = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (id, weakRef) in ActiveWorkQueues)
        {
            if (!weakRef.TryGetTarget(out var queue))
            {
                ActiveWorkQueues.TryRemove(id, out _);
                continue;
            }

            var (_, longest) = queue.ObserveProcessingWork();
            if (!maxByQueue.TryGetValue(queue.Name, out var current) || longest > current)
            {
                maxByQueue[queue.Name] = longest;
            }
        }

        var measurements = new List<Measurement<double>>(maxByQueue.Count);
        foreach (var (name, value) in maxByQueue)
        {
            measurements.Add(new Measurement<double>(
                value,
                new KeyValuePair<string, object?>("controller", name),
                new KeyValuePair<string, object?>("name", name)));
        }

        return measurements;
    }
}

internal interface IWorkQueueMetricsSource
{
    string Name { get; }
    (double UnfinishedWorkSeconds, double LongestRunningProcessorSeconds) ObserveProcessingWork();
}

/// <summary>
/// Collects measurements from <see cref="ControllerMetrics.Meter"/> (and any custom registered meters)
/// using <see cref="MeterListener"/> and exports them in Prometheus text exposition format (0.0.4).
/// Mirrors sigs.k8s.io/controller-runtime/pkg/metrics.Registry.
/// </summary>
public sealed class MetricsRegistry : IDisposable
{
    private static readonly double[] DefaultHistogramBuckets =
        [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1.0, 2.5, 5.0, 10.0];

    private readonly HashSet<string> _meterNames = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private readonly ConcurrentDictionary<string, MetricFamily> _families = new(StringComparer.Ordinal);
    private readonly AsyncLocal<ConcurrentDictionary<string, MetricFamily>?> _observed = new();
    private readonly List<MeterListener> _listeners = [];
    private int _disposed;

    public static MetricsRegistry Default { get; } = new(ControllerMetrics.MeterName);

    public MetricsRegistry(params string[] meterNames)
    {
        var initialMeters = new HashSet<string>(StringComparer.Ordinal);
        if (meterNames.Length == 0)
        {
            initialMeters.Add(ControllerMetrics.MeterName);
        }
        else
        {
            foreach (var name in meterNames)
            {
                initialMeters.Add(name);
            }
        }

        lock (_lock)
        {
            foreach (var name in initialMeters)
            {
                _meterNames.Add(name);
            }

            var listener = CreateListener(meterName => initialMeters.Contains(meterName));
            _listeners.Add(listener);
            listener.Start();
        }
    }

    public void AddMeter(string meterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(meterName);
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(MetricsRegistry));
        }

        MeterListener? newListener = null;
        lock (_lock)
        {
            if (_meterNames.Add(meterName))
            {
                newListener = CreateListener(name => string.Equals(name, meterName, StringComparison.Ordinal));
                _listeners.Add(newListener);
            }
        }

        newListener?.Start();
    }

    public string ScrapePrometheusText()
    {
        MeterListener[] listenersSnapshot;
        lock (_lock)
        {
            listenersSnapshot = [.. _listeners];
        }

        var local = new ConcurrentDictionary<string, MetricFamily>(StringComparer.Ordinal);
        var previous = _observed.Value;
        _observed.Value = local;
        try
        {
            foreach (var listener in listenersSnapshot) listener.RecordObservableInstruments();
        }
        finally { _observed.Value = previous; }

        var sb = new StringBuilder();
        foreach (var (_, family) in _families.Concat(local).OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            family.WritePrometheus(sb);
        }

        return sb.ToString();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        MeterListener[] listenersSnapshot;
        lock (_lock)
        {
            listenersSnapshot = [.. _listeners];
            _listeners.Clear();
        }

        foreach (var listener in listenersSnapshot)
        {
            listener.Dispose();
        }
    }

    private MeterListener CreateListener(Func<string, bool> meterPredicate)
    {
        // MeterName is a constant. Initialize the instruments before the first scrape,
        // even when an idle controller has never enqueued or reconciled an object.
        if (meterPredicate(ControllerMetrics.MeterName))
            _ = ControllerMetrics.Meter;

        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, activeListener) =>
            {
                if (meterPredicate(instrument.Meter.Name))
                {
                    if (!instrument.IsObservable) RegisterInstrumentMetadata(instrument);
                    activeListener.EnableMeasurementEvents(instrument);
                }
            }
        };

        listener.SetMeasurementEventCallback<long>(OnLongMeasurement);
        listener.SetMeasurementEventCallback<int>((inst, val, tags, state) => OnLongMeasurement(inst, val, tags, state));
        listener.SetMeasurementEventCallback<double>(OnDoubleMeasurement);
        listener.SetMeasurementEventCallback<float>((inst, val, tags, state) => OnDoubleMeasurement(inst, val, tags, state));
        return listener;
    }

    private void RegisterInstrumentMetadata(Instrument instrument)
    {
        var metricName = SanitizeMetricName(instrument.Name);
        var kind = ClassifyMetricKind(instrument);
        var buckets = kind == MetricKind.Histogram ? ResolveHistogramBuckets(instrument) : DefaultHistogramBuckets;
        _families.GetOrAdd(metricName, _ => new MetricFamily(metricName, instrument.Description ?? string.Empty, kind, buckets));
    }

    private void OnLongMeasurement(Instrument instrument, long measurement, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state) =>
        Record(instrument, measurement, tags);

    private void OnDoubleMeasurement(Instrument instrument, double measurement, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state) =>
        Record(instrument, measurement, tags);

    private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var metricName = SanitizeMetricName(instrument.Name);
        var kind = ClassifyMetricKind(instrument);

        var families = instrument.IsObservable ? _observed.Value : _families;
        if (families is null) return;
        var family = families.GetOrAdd(metricName, _ => new MetricFamily(
            metricName,
            instrument.Description ?? string.Empty,
            kind,
            kind == MetricKind.Histogram ? ResolveHistogramBuckets(instrument) : DefaultHistogramBuckets));
        var labelKey = FormatLabels(tags);
        // Observable instruments (ObservableCounter, ObservableUpDownCounter, ObservableGauge) report
        // current absolute/cumulative values on each scrape, as do synchronous Gauge<T> instruments.
        var isAbsoluteValue = instrument.IsObservable ||
                              instrument is Gauge<long> or Gauge<int> or Gauge<double> or Gauge<float>;
        family.Record(labelKey, value, isAbsoluteValue);
    }

    private static double[] ResolveHistogramBuckets(Instrument instrument)
    {
        IEnumerable<double>? boundaries = instrument switch
        {
            Instrument<double> { Advice.HistogramBucketBoundaries: { } b } => b,
            Instrument<float> { Advice.HistogramBucketBoundaries: { } b } => b.Select(static x => (double)x),
            Instrument<long> { Advice.HistogramBucketBoundaries: { } b } => b.Select(static x => (double)x),
            Instrument<int> { Advice.HistogramBucketBoundaries: { } b } => b.Select(static x => (double)x),
            _ => null
        };

        return boundaries is null
            ? DefaultHistogramBuckets
            : boundaries
                .Where(static x => !double.IsNaN(x) && !double.IsPositiveInfinity(x))
                .Distinct()
                .OrderBy(static x => x)
                .ToArray();
    }

    private static MetricKind ClassifyMetricKind(Instrument instrument) => instrument switch
    {
        Histogram<double> or Histogram<float> or Histogram<long> or Histogram<int> => MetricKind.Histogram,
        UpDownCounter<long> or UpDownCounter<int> or UpDownCounter<double> or UpDownCounter<float>
            or ObservableUpDownCounter<long> or ObservableUpDownCounter<int> or ObservableUpDownCounter<double> or ObservableUpDownCounter<float>
            or Gauge<long> or Gauge<int> or Gauge<double> or Gauge<float>
            or ObservableGauge<long> or ObservableGauge<int> or ObservableGauge<double> or ObservableGauge<float> => MetricKind.Gauge,
        _ => MetricKind.Counter
    };

    private static string SanitizeMetricName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            sb.Append(char.IsLetterOrDigit(c) || c == '_' || c == ':' ? c : '_');
        }

        if (sb.Length > 0 && char.IsDigit(sb[0]))
        {
            sb.Insert(0, '_');
        }

        return sb.ToString();
    }

    private static string SanitizeLabelName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
        }

        if (sb.Length > 0 && char.IsDigit(sb[0]))
        {
            sb.Insert(0, '_');
        }

        return sb.ToString();
    }

    private static string FormatLabels(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (tags.Length == 0)
        {
            return string.Empty;
        }

        var list = new List<(string Key, string Value)>(tags.Length);
        foreach (var kv in tags)
        {
            var v = kv.Value?.ToString() ?? string.Empty;
            list.Add((SanitizeLabelName(kv.Key), EscapeLabelValue(v)));
        }

        list.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
        var sb = new StringBuilder();
        for (var i = 0; i < list.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(list[i].Key).Append("=\"").Append(list[i].Value).Append('"');
        }

        return sb.ToString();
    }

    private static string EscapeHelp(string value) =>
        value.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\\", "\\\\").Replace("\n", "\\n");

    private static string EscapeLabelValue(string value) => EscapeHelp(value).Replace("\"", "\\\"");

    private static string FormatPrometheusValue(double value)
    {
        if (double.IsPositiveInfinity(value)) return "+Inf";
        if (double.IsNegativeInfinity(value)) return "-Inf";
        if (double.IsNaN(value)) return "NaN";
        return value.ToString("g", CultureInfo.InvariantCulture);
    }

    private enum MetricKind
    {
        Counter,
        Gauge,
        Histogram
    }

    private sealed class MetricFamily(string name, string help, MetricKind kind, double[] histogramBuckets)
    {
        private readonly Lock _seriesLock = new();
        private readonly Dictionary<string, double> _scalars = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HistogramState> _histograms = new(StringComparer.Ordinal);

        public void Record(string labelKey, double value, bool isAbsoluteValue)
        {
            lock (_seriesLock)
            {
                if (kind == MetricKind.Histogram)
                {
                    if (!_histograms.TryGetValue(labelKey, out var h))
                    {
                        h = new HistogramState(histogramBuckets);
                        _histograms[labelKey] = h;
                    }

                    h.Observe(value);
                }
                else
                {
                    if (isAbsoluteValue)
                    {
                        _scalars[labelKey] = value;
                    }
                    else
                    {
                        _scalars[labelKey] = _scalars.GetValueOrDefault(labelKey) + value;
                    }
                }
            }
        }

        public void WritePrometheus(StringBuilder sb)
        {
            lock (_seriesLock)
            {
                if (kind == MetricKind.Histogram && _histograms.Count == 0)
                {
                    return;
                }

                if (kind != MetricKind.Histogram && _scalars.Count == 0)
                {
                    return;
                }

                if (!string.IsNullOrEmpty(help))
                {
                    sb.Append("# HELP ").Append(name).Append(' ').Append(EscapeHelp(help)).Append('\n');
                }

                var promType = kind switch
                {
                    MetricKind.Counter => "counter",
                    MetricKind.Gauge => "gauge",
                    MetricKind.Histogram => "histogram",
                    _ => "untyped"
                };
                sb.Append("# TYPE ").Append(name).Append(' ').Append(promType).Append('\n');

                if (kind == MetricKind.Histogram)
                {
                    foreach (var (labels, state) in _histograms.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                    {
                        for (var i = 0; i < state.Buckets.Length; i++)
                        {
                            var le = FormatPrometheusValue(state.Buckets[i]);
                            var bucketLabels = string.IsNullOrEmpty(labels) ? $"le=\"{le}\"" : $"{labels},le=\"{le}\"";
                            sb.Append(name).Append("_bucket{").Append(bucketLabels).Append("} ")
                              .Append(state.BucketCounts[i].ToString(CultureInfo.InvariantCulture)).Append('\n');
                        }

                        var infLabels = string.IsNullOrEmpty(labels) ? "le=\"+Inf\"" : $"{labels},le=\"+Inf\"";
                        sb.Append(name).Append("_bucket{").Append(infLabels).Append("} ")
                          .Append(state.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');

                        var labelSuffix = string.IsNullOrEmpty(labels) ? string.Empty : $"{{{labels}}}";
                        sb.Append(name).Append("_sum").Append(labelSuffix).Append(' ')
                          .Append(FormatPrometheusValue(state.Sum)).Append('\n');
                        sb.Append(name).Append("_count").Append(labelSuffix).Append(' ')
                          .Append(state.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
                    }
                }
                else
                {
                    foreach (var (labels, val) in _scalars.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                    {
                        var labelSuffix = string.IsNullOrEmpty(labels) ? string.Empty : $"{{{labels}}}";
                        sb.Append(name).Append(labelSuffix).Append(' ')
                          .Append(FormatPrometheusValue(val)).Append('\n');
                    }
                }
            }
        }
    }

    private sealed class HistogramState(double[] buckets)
    {
        public double[] Buckets { get; } = buckets;
        public long[] BucketCounts { get; } = new long[buckets.Length];
        public long Count { get; private set; }
        public double Sum { get; private set; }

        public void Observe(double value)
        {
            Count++;
            Sum += value;
            for (var i = 0; i < Buckets.Length; i++)
            {
                if (value <= Buckets[i])
                {
                    BucketCounts[i]++;
                }
            }
        }
    }
}
