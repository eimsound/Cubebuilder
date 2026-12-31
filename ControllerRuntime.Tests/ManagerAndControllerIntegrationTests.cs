using System.Collections.Concurrent;
using ControllerRuntime.Client;
using ControllerRuntime.Controller;
using ControllerRuntime.Handler;
using ControllerRuntime.Manager;
using ControllerRuntime.Metrics;
using ControllerRuntime.Predicate;
using ControllerRuntime.Reconcile;
using ControllerRuntime.Recorder;
using ControllerRuntime.Source;
using ControllerRuntime.WorkQueue;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed class ManagerAndControllerIntegrationTests
{
    private sealed class MetricTestSource(params string[] names) : ISource
    {
        public Task StartAsync(IRateLimitingQueue<ReconcileRequest> queue, CancellationToken cancellationToken)
        {
            foreach (var name in names)
                queue.Add(new ReconcileRequest("ns", name));
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Controller_InitializesMetricsAndDistinguishesTimeoutFromShutdown()
    {
        using var registry = new MetricsRegistry();
        var name = Guid.NewGuid().ToString("N");
        var label = $"controller=\"{name}\"";
        var lastRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new Controller.Controller(name, new ReconcileFunc(async (request, token) =>
        {
            if (request.Name == "terminal")
                throw new TerminalError("invalid");
            if (request.Name == "shutdown")
                lastRequest.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return ReconcileResult.Empty;
        }), new ControllerOptions { ReconciliationTimeout = TimeSpan.FromMilliseconds(150) });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = controller.StartAsync(cts.Token);
        var initial = registry.ScrapePrometheusText();
        foreach (var metric in new[] { "active_workers", "reconcile_errors_total", "terminal_reconcile_errors_total",
                     "reconcile_panics_total", "reconcile_timeouts_total" })
            Assert.Contains($"controller_runtime_{metric}{{{label}}} 0\n", initial);
        foreach (var result in new[] { "error", "requeue_after", "requeue", "success" })
            Assert.Contains($"controller_runtime_reconcile_total{{{label},result=\"{result}\"}} 0\n", initial);

        await controller.WatchAsync(new MetricTestSource("terminal", "timeout", "shutdown"), cts.Token);
        await lastRequest.Task.WaitAsync(cts.Token);
        await cts.CancelAsync();
        await run;
        var final = registry.ScrapePrometheusText();
        Assert.Contains($"controller_runtime_reconcile_timeouts_total{{{label}}} 1\n", final);
        Assert.Contains($"controller_runtime_terminal_reconcile_errors_total{{{label}}} 1\n", final);
        Assert.Contains($"controller_runtime_reconcile_total{{{label},result=\"error\"}} 2\n", final);
        Assert.DoesNotContain($"{label},result=\"terminal_error\"", final);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Controller_FirstCancellationDuringReconcileDeterminesTimeoutAndRetry(bool timeoutFirst)
    {
        using var registry = new MetricsRegistry();
        using var parent = new CancellationTokenSource();
        var name = Guid.NewGuid().ToString("N");
        var limiter = new ExponentialFailureRateLimiter<ReconcileRequest>();
        var deadline = TimeSpan.FromMilliseconds(100);
        var controller = new Controller.Controller(name, new ReconcileFunc(async (_, token) =>
        {
            if (!timeoutFirst)
                parent.Cancel();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return ReconcileResult.Empty;
            }
            finally
            {
                if (timeoutFirst)
                    parent.Cancel();
                else
                    await Task.Delay(deadline * 2, CancellationToken.None);
            }
        }), new ControllerOptions { ReconciliationTimeout = deadline, RateLimiter = limiter });
        controller.Watch(new MetricTestSource("cleanup"));
        await controller.StartAsync(parent.Token).WaitAsync(TimeSpan.FromSeconds(5));

        var expected = timeoutFirst ? 1 : 0;
        var metrics = registry.ScrapePrometheusText();
        var label = $"controller=\"{name}\"";
        Assert.Contains($"controller_runtime_reconcile_timeouts_total{{{label}}} {expected}\n", metrics);
        Assert.Contains($"controller_runtime_reconcile_errors_total{{{label}}} {expected}\n", metrics);
        Assert.Contains($"controller_runtime_reconcile_total{{{label},result=\"error\"}} {expected}\n", metrics);
        Assert.Equal(expected, limiter.NumRequeues(new ReconcileRequest("ns", "cleanup")));
    }

    [Fact]
    public async Task ManagerAndController_FullReconciliationLoop_ForAndOwns()
    {
        var scheme = TestSchemeFactory.Create();
        var fakeClient = InMemoryFakeClient.Builder()
            .WithScheme(scheme)
            .WithStatusSubresources(typeof(WidgetV1))
            .Build();
        var recorder = new FakeEventRecorder();

        await using var manager = Ctrl.NewManager(options: new ManagerOptions
        {
            Scheme = scheme,
            Client = fakeClient,
            EventRecorder = recorder
        });

        var cmSyncedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ownerReconciledAfterChildDriftTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconcileCount = 0;

        Ctrl.NewControllerManagedBy(manager)
            .Named("widget-controller")
            .For<WidgetV1>()
            .Owns<V1ConfigMap>()
            .WithOptions(new ControllerOptions { MaxConcurrentReconciles = 2 })
            .Complete(async (req, ct) =>
            {
                Interlocked.Increment(ref reconcileCount);
                WidgetV1 widget;
                try
                {
                    widget = await manager.Client.GetAsync<WidgetV1>(req.NamespacedName, ct);
                }
                catch (Exception ex) when (KubeErrorHelper.IsNotFound(ex))
                {
                    return ReconcileResult.Empty;
                }

                var desiredCm = new V1ConfigMap
                {
                    Metadata = new V1ObjectMeta
                    {
                        Name = $"{widget.Metadata.Name}-cfg",
                        NamespaceProperty = widget.Metadata.NamespaceProperty
                    }
                };

                var op = await ControllerUtil.CreateOrUpdateAsync(manager.Client, desiredCm, () =>
                {
                    desiredCm.Data ??= new Dictionary<string, string>();
                    desiredCm.Data["image"] = widget.Spec.Image ?? "default";
                    ControllerUtil.SetControllerReference(widget, desiredCm, manager.Scheme);
                }, ct);

                if (op == OperationResult.Created)
                {
                    manager.GetEventRecorderFor("widget-controller")
                        .Event(widget, EventType.Normal, "CreatedConfig", "Created owned ConfigMap");
                    widget.Status ??= new();
                    widget.Status.Phase = "Ready";
                    widget.Status.ReadyReplicas = widget.Spec.Replicas ?? 1;
                    await manager.Client.Status().UpdateAsync(widget, cancellationToken: ct);
                    cmSyncedTcs.TrySetResult();
                }
                else if (op == OperationResult.Updated)
                {
                    ownerReconciledAfterChildDriftTcs.TrySetResult();
                }

                return ReconcileResult.Empty;
            });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var managerTask = manager.StartAsync(cts.Token);
        await manager.Elected.WaitAsync(cts.Token);

        // Create primary CR -> triggers controller -> creates owned ConfigMap & updates Status
        await fakeClient.CreateAsync(new WidgetV1
        {
            Metadata = new V1ObjectMeta { Name = "alpha", NamespaceProperty = "default" },
            Spec = new WidgetSpec { Image = "app:v1", Replicas = 3 }
        }, cancellationToken: cts.Token);

        await cmSyncedTcs.Task.WaitAsync(cts.Token);

        var ownedCm = await fakeClient.GetAsync<V1ConfigMap>(new NamespacedName("default", "alpha-cfg"), cts.Token);
        Assert.Equal("app:v1", ownedCm.Data["image"]);
        var updatedWidget = await fakeClient.GetAsync<WidgetV1>(new NamespacedName("default", "alpha"), cts.Token);
        Assert.Equal("Ready", updatedWidget.Status!.Phase);
        Assert.Equal(3, updatedWidget.Status!.ReadyReplicas);
        Assert.Contains(recorder.Events, e => e.Reason == "CreatedConfig");

        // Mutate owned ConfigMap out-of-band -> Owns<V1ConfigMap> wakes up Widget controller to restore drift!
        ownedCm.Data["image"] = "drifted:v0";
        await fakeClient.UpdateAsync(ownedCm, cancellationToken: cts.Token);

        await ownerReconciledAfterChildDriftTcs.Task.WaitAsync(cts.Token);

        var healedCm = await fakeClient.GetAsync<V1ConfigMap>(new NamespacedName("default", "alpha-cfg"), cts.Token);
        Assert.Equal("app:v1", healedCm.Data["image"]);

        await cts.CancelAsync();
        await managerTask;
    }

    [Fact]
    public async Task Controller_UnstructuredWatchesPrepareAndDispatchByGvkAlongsideTypedWatches()
    {
        var scheme = TestSchemeFactory.Create();
        var client = InMemoryFakeClient.Builder().WithScheme(scheme).Build();
        var order = new ConcurrentQueue<string>();
        using var cache = new OrderTrackingCache(client.CreateCache(), order);
        await using var manager = Ctrl.NewManager(options: new ManagerOptions
        {
            Scheme = scheme, Client = client, Cache = cache
        });
        var maps = scheme.GetGvk<V1ConfigMap>();
        var pods = scheme.GetGvk<V1Pod>();
        var requests = System.Threading.Channels.Channel.CreateUnbounded<ReconcileRequest>();
        var observed = new ConcurrentQueue<GroupVersionKind>();
        var predicate = new PredicateFuncs<UnstructuredObject>
        {
            CreateFunc = e =>
            {
                observed.Enqueue(e.Object.GroupVersionKind);
                return e.Object.Metadata.Name == "shared";
            }
        };

        Ctrl.NewControllerManagedBy(manager)
            .For<WidgetV1>()
            .Owns<UnstructuredObject>(maps, predicate)
            .Watches<UnstructuredObject>(pods, new EnqueueRequestForObject<UnstructuredObject>(), predicate)
            .Watches<UnstructuredObject>(pods, obj => [new("ns", $"mapped-{obj.Kind}")], predicate)
            .Watches<V1ConfigMap>(obj => [new("ns", $"typed-{obj.Metadata.Name}")])
            .Complete((request, _) =>
            {
                requests.Writer.TryWrite(request);
                return Task.FromResult(ReconcileResult.Empty);
            });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = manager.StartAsync(timeout.Token);
        try
        {
            await manager.Elected.WaitAsync(timeout.Token);
            await client.CreateAsync(new V1ConfigMap
            {
                Metadata = new()
                {
                    Name = "shared", NamespaceProperty = "ns",
                    OwnerReferences = [new()
                    {
                        ApiVersion = "apps.example.io/v1", Kind = "Widget", Name = "owner", Uid = "uid", Controller = true
                    }]
                }
            }, cancellationToken: timeout.Token);
            await client.CreateAsync(new V1Pod { Metadata = new() { Name = "shared", NamespaceProperty = "ns" } },
                cancellationToken: timeout.Token);

            var expected = new HashSet<ReconcileRequest>
            {
                new("ns", "owner"), new("ns", "shared"), new("ns", "mapped-Pod"), new("ns", "typed-shared")
            };
            while (expected.Count > 0)
                Assert.True(expected.Remove(await requests.Reader.ReadAsync(timeout.Token)));

            Assert.Equal(new[] { "ConfigMap", "Pod", "Pod" }, observed.Select(g => g.Kind).Order());
            var events = order.ToArray();
            var start = Array.IndexOf(events, "cache-start");
            Assert.True(start >= 0);
            foreach (var kind in new[] { maps, pods })
            {
                Assert.Contains(kind.ToString(), events[..start]);
                Assert.Contains(kind.ToString(), events[(start + 1)..]);
            }
        }
        finally
        {
            await timeout.CancelAsync();
            await run;
        }
    }

    [Fact]
    public async Task Controller_RejectsIncompleteOrMistypedExplicitWatchGvk()
    {
        await using var manager = Ctrl.NewManager(options: new ManagerOptions { Client = new InMemoryFakeClient() });
        foreach (var invalid in new[] { new GroupVersionKind("", "", "Pod"), new GroupVersionKind("", "v1", " ") })
        {
            Assert.Throws<ArgumentException>(() => Ctrl.NewControllerManagedBy(manager)
                .Named("invalid").Watches<UnstructuredObject>(invalid, _ => [])
                .Complete((_, _) => Task.FromResult(ReconcileResult.Empty)));
        }
        Assert.Throws<ArgumentException>(() => Ctrl.NewControllerManagedBy(manager)
            .For<V1Pod>().Owns<V1Secret>(new GroupVersionKind("", "v1", "ConfigMap"))
            .Complete((_, _) => Task.FromResult(ReconcileResult.Empty)));
    }

    [Fact]
    public async Task Controller_RetriesTransientError_AndStopsOnTerminalError()
    {
        var scheme = TestSchemeFactory.Create();
        var fakeClient = InMemoryFakeClient.Builder().WithScheme(scheme).Build();

        await using var manager = Ctrl.NewManager(options: new ManagerOptions
        {
            Scheme = scheme,
            Client = fakeClient
        });

        var attempts = new ConcurrentDictionary<string, int>();
        var transientRecoveredTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminalHitTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Ctrl.NewControllerManagedBy(manager)
            .For<WidgetV1>()
            .WithOptions(new ControllerOptions
            {
                RateLimiter = new ExponentialFailureRateLimiter<ReconcileRequest>(
                    TimeSpan.FromMilliseconds(10),
                    TimeSpan.FromMilliseconds(50))
            })
            .Complete((req, _) =>
            {
                var count = attempts.AddOrUpdate(req.Name, 1, (_, c) => c + 1);
                if (req.Name == "transient")
                {
                    if (count < 3)
                    {
                        throw new InvalidOperationException("temporary failure");
                    }

                    transientRecoveredTcs.TrySetResult();
                    return Task.FromResult(ReconcileResult.Empty);
                }

                if (req.Name == "terminal")
                {
                    terminalHitTcs.TrySetResult();
                    throw new TerminalError("permanent invalid spec");
                }

                return Task.FromResult(ReconcileResult.Empty);
            });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var managerTask = manager.StartAsync(cts.Token);
        await manager.Elected.WaitAsync(cts.Token);

        await fakeClient.CreateAsync(new WidgetV1 { Metadata = new V1ObjectMeta { Name = "transient", NamespaceProperty = "default" } }, cancellationToken: cts.Token);
        await fakeClient.CreateAsync(new WidgetV1 { Metadata = new V1ObjectMeta { Name = "terminal", NamespaceProperty = "default" } }, cancellationToken: cts.Token);

        await transientRecoveredTcs.Task.WaitAsync(cts.Token);
        await terminalHitTcs.Task.WaitAsync(cts.Token);

        // Give a brief window to confirm TerminalError is NOT requeued
        await Task.Delay(120, cts.Token);
        Assert.Equal(3, attempts["transient"]);
        Assert.Equal(1, attempts["terminal"]);

        await cts.CancelAsync();
        await managerTask;
    }

    [Fact]
    public async Task ServiceCollectionExtensions_RunsManagerInsideGenericHost()
    {
        var scheme = TestSchemeFactory.Create();
        var fakeClient = InMemoryFakeClient.Builder().WithScheme(scheme).Build();
        var reconciledTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var host = Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                services.AddControllerRuntimeManager(opts =>
                {
                    opts.Scheme = scheme;
                    opts.Client = fakeClient;
                });
            })
            .Build();

        var mgr = host.Services.GetRequiredService<IManager>();
        Ctrl.NewControllerManagedBy(mgr)
            .For<WidgetV1>()
            .Complete((req, _) =>
            {
                reconciledTcs.TrySetResult(req.Name);
                return Task.FromResult(ReconcileResult.Empty);
            });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await host.StartAsync(cts.Token);
        await mgr.Elected.WaitAsync(cts.Token);

        await fakeClient.CreateAsync(new WidgetV1
        {
            Metadata = new V1ObjectMeta { Name = "hosted-widget", NamespaceProperty = "default" }
        }, cancellationToken: cts.Token);

        var reconciledName = await reconciledTcs.Task.WaitAsync(cts.Token);
        Assert.Equal("hosted-widget", reconciledName);

        await host.StopAsync(cts.Token);
        host.Dispose();
    }

    [Fact]
    public async Task KubeEventRecorder_CreatesCorev1EventInClient()
    {
        var scheme = TestSchemeFactory.Create();
        var fakeClient = InMemoryFakeClient.Builder().WithScheme(scheme).Build();
        var recorder = new KubeEventRecorder(fakeClient, "test-controller");

        var widget = new WidgetV1
        {
            Metadata = new V1ObjectMeta { Name = "ev-widget", NamespaceProperty = "default", Uid = "uid-99" }
        };
        await recorder.EventAsync(widget, EventType.Normal, "Synced", "Widget reconciled");

        var events = await fakeClient.ListAsync<Corev1Event>(new ListOptions { Namespace = "default" });
        Assert.Single(events);
        Assert.Equal("Synced", events[0].Reason);
        Assert.Equal("ev-widget", events[0].InvolvedObject.Name);
        Assert.Equal("test-controller", events[0].Source.Component);
    }

    [Fact]
    public async Task KubeEventRecorder_SanitizesLongNamesAndGeneratesUniqueEventNames()
    {
        var scheme = TestSchemeFactory.Create();
        var fakeClient = InMemoryFakeClient.Builder().WithScheme(scheme).Build();
        var recorder = new KubeEventRecorder(fakeClient, "test-ctrl");

        var longName = new string('A', 260) + "_invalid/name";
        var widget = new WidgetV1
        {
            Metadata = new V1ObjectMeta { Name = longName, NamespaceProperty = "default" }
        };

        await recorder.EventAsync(widget, EventType.Normal, "R1", "msg1");
        await recorder.EventAsync(widget, EventType.Normal, "R2", "msg2");

        var events = await fakeClient.ListAsync<Corev1Event>(new ListOptions { Namespace = "default" });
        Assert.Equal(2, events.Count);
        Assert.NotEqual(events[0].Metadata.Name, events[1].Metadata.Name);
        foreach (var ev in events)
        {
            Assert.True(ev.Metadata.Name.Length <= 253);
            Assert.Matches("^[a-z0-9]([-a-z0-9.]*[a-z0-9])?$", ev.Metadata.Name);
        }
    }

    [Fact]
    public async Task Manager_PropagatesFatalRunnableCrash_AndRejectsAddAfterStart()
    {
        var scheme = TestSchemeFactory.Create();
        var fakeClient = InMemoryFakeClient.Builder().WithScheme(scheme).Build();

        await using var manager = Ctrl.NewManager(options: new ManagerOptions
        {
            Scheme = scheme,
            Client = fakeClient,
            GracefulShutdownTimeout = TimeSpan.FromSeconds(5)
        });

        var siblingCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Add(new RunnableFunc(async ct =>
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException)
            {
                siblingCancelled.TrySetResult();
            }
        }));

        manager.Add(new RunnableFunc(async _ =>
        {
            await Task.Delay(30);
            throw new InvalidOperationException("fatal-runnable-boom");
        }));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.StartAsync(cts.Token));
        Assert.Equal("fatal-runnable-boom", ex.Message);

        // Sibling runnable was cancelled cleanly during shutdown
        await siblingCancelled.Task.WaitAsync(cts.Token);

        // Adding a runnable after start must throw InvalidOperationException
        Assert.Throws<InvalidOperationException>(() => manager.Add(new RunnableFunc(_ => Task.CompletedTask)));
    }

    [Fact]
    public async Task Manager_StartsWebhookServerBeforeCache_AndControllerBuilderDoesNotMutateCallerOptions()
    {
        var scheme = TestSchemeFactory.Create();
        var fakeClient = InMemoryFakeClient.Builder().WithScheme(scheme).Build();
        var order = new ConcurrentQueue<string>();

        var webhookServer = new OrderTrackingWebhookServer(order);
        var trackingCache = new OrderTrackingCache(fakeClient.CreateCache(), order);

        await using var manager = Ctrl.NewManager(options: new ManagerOptions
        {
            Scheme = scheme,
            Client = fakeClient,
            Cache = trackingCache,
            WebhookServer = webhookServer
        });

        var callerOptions = new ControllerOptions { MaxConcurrentReconciles = 1, Logger = null };
        Ctrl.NewControllerManagedBy(manager)
            .For<WidgetV1>()
            .WithOptions(callerOptions)
            .Complete((_, _) => Task.FromResult(ReconcileResult.Empty));

        // Caller's ControllerOptions instance MUST NOT be mutated by ControllerBuilder.Build
        Assert.Null(callerOptions.Logger);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var task = manager.StartAsync(cts.Token);
        await manager.Elected.WaitAsync(cts.Token);

        var events = order.ToArray();
        var webhookIdx = Array.IndexOf(events, "webhook-started");
        var informerIdx = Array.IndexOf(events, "get-informer");
        var cacheStartIdx = Array.IndexOf(events, "cache-start");
        Assert.True(webhookIdx >= 0 && informerIdx > webhookIdx && cacheStartIdx > informerIdx,
            $"Unexpected startup order: {string.Join(" -> ", events)}");

        await cts.CancelAsync();
        await task;
    }

    [Fact]
    public async Task Controller_PanicRecoveryRecordsMetric_AndRecoverPanicFalseCancelsSiblingWorkersImmediately()
    {
        var scheme = TestSchemeFactory.Create();
        var fakeClient = InMemoryFakeClient.Builder().WithScheme(scheme).Build();

        // 1. RecoverPanic = true catches NullReferenceException, records panic metric, and requeues
        var ctrlName = $"panic-recover-{Guid.NewGuid():N}";
        using var registry = new ControllerRuntime.Metrics.MetricsRegistry(ControllerRuntime.Metrics.ControllerMetrics.MeterName);
        var panicAttempts = 0;
        var recoveredTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using (var mgr1 = Ctrl.NewManager(options: new ManagerOptions { Scheme = scheme, Client = fakeClient }))
        {
            Ctrl.NewControllerManagedBy(mgr1)
                .Named(ctrlName)
                .For<WidgetV1>()
                .WithOptions(new ControllerOptions
                {
                    RecoverPanic = true,
                    RateLimiter = new ExponentialFailureRateLimiter<ReconcileRequest>(TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(20))
                })
                .Complete((_, _) =>
                {
                    if (Interlocked.Increment(ref panicAttempts) == 1)
                    {
                        throw new NullReferenceException("simulated panic");
                    }

                    recoveredTcs.TrySetResult();
                    return Task.FromResult(ReconcileResult.Empty);
                });

            using var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var t1 = mgr1.StartAsync(cts1.Token);
            await mgr1.Elected.WaitAsync(cts1.Token);

            await fakeClient.CreateAsync(new WidgetV1 { Metadata = new V1ObjectMeta { Name = "w-panic", NamespaceProperty = "default" } }, cancellationToken: cts1.Token);
            await recoveredTcs.Task.WaitAsync(cts1.Token);

            var prom = registry.ScrapePrometheusText();
            Assert.Contains($"controller_runtime_reconcile_panics_total{{controller=\"{ctrlName}\"}} 1", prom);

            await cts1.CancelAsync();
            await t1;
        }

        // 2. RecoverPanic = false with MaxConcurrentReconciles = 2 cancels sibling workers and faults StartAsync immediately
        var ctrl = new ControllerRuntime.Controller.Controller(
            "fatal-panic-ctrl",
            new ReconcileFunc((_, _) => throw new NullReferenceException("fatal-nre")),
            new ControllerOptions { MaxConcurrentReconciles = 2, RecoverPanic = false });

        var channel = System.Threading.Channels.Channel.CreateUnbounded<ControllerRuntime.Event.GenericEvent<WidgetV1>>();
        ctrl.Watch(new ControllerRuntime.Source.ChannelSource<WidgetV1>(channel.Reader, new ControllerRuntime.Handler.EnqueueRequestForObject<WidgetV1>()));

        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await channel.Writer.WriteAsync(new ControllerRuntime.Event.GenericEvent<WidgetV1>(
            new WidgetV1 { Metadata = new V1ObjectMeta { Name = "boom", NamespaceProperty = "default" } }), cts2.Token);

        var ex = await Assert.ThrowsAsync<NullReferenceException>(() => ctrl.StartAsync(cts2.Token));
        Assert.Equal("fatal-nre", ex.Message);
    }

    [Fact]
    public async Task Controller_EnforcesCacheSyncTimeout()
    {
        var neverSyncedCache = new NeverSyncingCache();
        var ctrl = new ControllerRuntime.Controller.Controller(
            "timeout-ctrl",
            new ReconcileFunc((_, _) => Task.FromResult(ReconcileResult.Empty)),
            new ControllerOptions { CacheSyncTimeout = TimeSpan.FromMilliseconds(50) });

        ctrl.Watch(new ControllerRuntime.Source.KindSource<WidgetV1>(neverSyncedCache, new ControllerRuntime.Handler.EnqueueRequestForObject<WidgetV1>()));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<TimeoutException>(() => ctrl.StartAsync(cts.Token));
    }

    private sealed class OrderTrackingWebhookServer(ConcurrentQueue<string> order) : ControllerRuntime.Webhook.IWebhookServer
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool NeedLeaderElection => false;
        public int BoundPort => 0;
        public string BaseUrl => "http://127.0.0.1:0";
        public bool HasHandlers => true;
        public Task Started => _started.Task;
        public Healthz.HealthCheck StartedChecker() => (_, ct) => Started.WaitAsync(ct);
        public void Register(string path, ControllerRuntime.Webhook.IWebhookHandler handler) { }
        public void Register(string path, Microsoft.AspNetCore.Http.RequestDelegate handler) { }
        public bool IsRegistered(string path) => false;

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(15, cancellationToken);
            order.Enqueue("webhook-started");
            _started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); } catch (OperationCanceledException) { }
        }
    }

    private sealed class OrderTrackingCache(ControllerRuntime.Cache.ICache inner, ConcurrentQueue<string> order) : ControllerRuntime.Cache.ICache, IDisposable
    {
        public Task<T> GetAsync<T>(NamespacedName key, CancellationToken ct = default) where T : class, k8s.IKubernetesObject<V1ObjectMeta> => inner.GetAsync<T>(key, ct);
        public Task<IReadOnlyList<T>> ListAsync<T>(ListOptions? options = null, CancellationToken ct = default) where T : class, k8s.IKubernetesObject<V1ObjectMeta> => inner.ListAsync<T>(options, ct);
        public Task IndexFieldAsync<T>(string field, Func<T, IEnumerable<string>> extractor, CancellationToken ct = default) where T : class, k8s.IKubernetesObject<V1ObjectMeta> => inner.IndexFieldAsync(field, extractor, ct);
        public Task<ControllerRuntime.Cache.IInformer<T>> GetInformerAsync<T>(CancellationToken ct = default) where T : class, k8s.IKubernetesObject<V1ObjectMeta>
        {
            order.Enqueue("get-informer");
            return inner.GetInformerAsync<T>(ct);
        }
        public Task<ControllerRuntime.Cache.IInformer<UnstructuredObject>> GetInformerAsync(GroupVersionKind gvk, CancellationToken ct = default)
        {
            order.Enqueue(gvk.ToString());
            return inner.GetInformerAsync(gvk, ct);
        }
        public Task StartAsync(CancellationToken ct)
        {
            order.Enqueue("cache-start");
            return inner.StartAsync(ct);
        }
        public Task<bool> WaitForCacheSyncAsync(CancellationToken ct = default) => inner.WaitForCacheSyncAsync(ct);
        public void Dispose() { if (inner is IDisposable d) d.Dispose(); }
    }

    private sealed class NeverSyncingCache : ControllerRuntime.Cache.ICache
    {
        public Task<T> GetAsync<T>(NamespacedName key, CancellationToken ct = default) where T : class, k8s.IKubernetesObject<V1ObjectMeta> => throw new NotImplementedException();
        public Task<IReadOnlyList<T>> ListAsync<T>(ListOptions? options = null, CancellationToken ct = default) where T : class, k8s.IKubernetesObject<V1ObjectMeta> => throw new NotImplementedException();
        public Task IndexFieldAsync<T>(string field, Func<T, IEnumerable<string>> extractor, CancellationToken ct = default) where T : class, k8s.IKubernetesObject<V1ObjectMeta> => Task.CompletedTask;
        public async Task<ControllerRuntime.Cache.IInformer<T>> GetInformerAsync<T>(CancellationToken ct = default) where T : class, k8s.IKubernetesObject<V1ObjectMeta>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("Unreachable");
        }
        public Task StartAsync(CancellationToken ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct);
        public Task<bool> WaitForCacheSyncAsync(CancellationToken ct = default) => Task.FromResult(false);
    }
}
