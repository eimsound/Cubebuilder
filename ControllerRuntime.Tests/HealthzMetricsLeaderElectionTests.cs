using System.Net;
using ControllerRuntime.Client;
using ControllerRuntime.EnvTest;
using ControllerRuntime.Healthz;
using ControllerRuntime.LeaderElection;
using ControllerRuntime.Metrics;
using k8s.Models;
using KubeMachinery.Schema;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed class HealthzMetricsLeaderElectionTests
{
    [Fact]
    public async Task HealthzServer_ServesHealthzAndReadyz_AndReportsFailures()
    {
        await using var server = new HealthzServer("127.0.0.1:0");
        var ready = false;
        server.AddHealthzCheck("ping", HealthzChecks.Ping);
        server.AddReadyzCheck("cache-sync", (_, _) =>
            ready ? Task.CompletedTask : Task.FromException(new InvalidOperationException("cache not synced")));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var task = server.StartAsync(cts.Token);
        await server.Started.WaitAsync(cts.Token);

        using var http = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };

        // /healthz passes
        using var healthResp = await http.GetAsync("/healthz", cts.Token);
        Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);
        Assert.Equal("ok", await healthResp.Content.ReadAsStringAsync(cts.Token));

        // /healthz?verbose includes individual check names
        using var verboseResp = await http.GetAsync("/healthz?verbose", cts.Token);
        Assert.Equal(HttpStatusCode.OK, verboseResp.StatusCode);
        var verboseBody = await verboseResp.Content.ReadAsStringAsync(cts.Token);
        Assert.Contains("[+]ping ok", verboseBody);

        // /readyz fails until ready == true
        using var readyFail = await http.GetAsync("/readyz", cts.Token);
        Assert.Equal(HttpStatusCode.InternalServerError, readyFail.StatusCode);
        Assert.DoesNotContain("cache not synced", await readyFail.Content.ReadAsStringAsync(cts.Token));
        using var single = await http.GetAsync("/readyz/cache-sync", cts.Token);
        Assert.Equal(HttpStatusCode.InternalServerError, single.StatusCode);
        Assert.DoesNotContain("cache not synced", await single.Content.ReadAsStringAsync(cts.Token));

        ready = true;
        using var readyOk = await http.GetAsync("/readyz", cts.Token);
        Assert.Equal(HttpStatusCode.OK, readyOk.StatusCode);

        await cts.CancelAsync();
        await task;
    }

    [Fact]
    public async Task MetricsServer_ExportsPrometheusTextExpositionFormat()
    {
        using var registry = new MetricsRegistry(ControllerMetrics.MeterName);
        await using var server = new MetricsServer("127.0.0.1:0", registry);

        ControllerMetrics.RecordReconcileResult("prom-test-ctrl", "success", 0.042);
        ControllerMetrics.RecordReconcileError("prom-test-ctrl");
        ControllerMetrics.RecordWorkQueueAdd("prom-test-queue");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var task = server.StartAsync(cts.Token);
        await server.Started.WaitAsync(cts.Token);

        using var http = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
        using var resp = await http.GetAsync("/metrics", cts.Token);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync(cts.Token);

        Assert.Contains("# TYPE controller_runtime_reconcile_total counter", body);
        Assert.Contains("controller_runtime_reconcile_total{controller=\"prom-test-ctrl\",result=\"success\"}", body);
        Assert.Contains("# TYPE controller_runtime_reconcile_time_seconds histogram", body);
        Assert.Contains("controller_runtime_reconcile_time_seconds_bucket{controller=\"prom-test-ctrl\",le=\"+Inf\"}", body);
        Assert.Contains("controller_runtime_reconcile_time_seconds_count{controller=\"prom-test-ctrl\"}", body);
        Assert.Contains("workqueue_adds_total{controller=\"prom-test-queue\",name=\"prom-test-queue\"}", body);

        await cts.CancelAsync();
        await task;
    }

    [Fact]
    public async Task LeaseLeaderElector_AcquiresRenewsHandlesConflictAndHandsOverOnRelease()
    {
        var scheme = TestSchemeFactory.Create();
        var client = InMemoryFakeClient.Builder().WithScheme(scheme).Build();

        var elector1 = new LeaseLeaderElector(client, new LeaderElectionOptions
        {
            Enabled = true,
            LeaseName = "op-lock",
            LeaseNamespace = "kube-system",
            Identity = "replica-1",
            LeaseDuration = TimeSpan.FromSeconds(5),
            RenewDeadline = TimeSpan.FromSeconds(3),
            RetryPeriod = TimeSpan.FromMilliseconds(40),
            ReleaseOnCancel = true
        });

        var elector2 = new LeaseLeaderElector(client, new LeaderElectionOptions
        {
            Enabled = true,
            LeaseName = "op-lock",
            LeaseNamespace = "kube-system",
            Identity = "replica-2",
            LeaseDuration = TimeSpan.FromSeconds(5),
            RenewDeadline = TimeSpan.FromSeconds(3),
            RetryPeriod = TimeSpan.FromMilliseconds(40),
            ReleaseOnCancel = true
        });

        var r1Leading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r2Leading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r2ObservedLeader = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var t1 = elector1.RunAsync(
            async ct =>
            {
                r1Leading.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            },
            cancellationToken: cts1.Token);

        await r1Leading.Task.WaitAsync(cts1.Token);
        Assert.True(elector1.IsLeader);

        var lease1 = await client.GetAsync<V1Lease>(new NamespacedName("kube-system", "op-lock"));
        Assert.Equal("replica-1", lease1.Spec.HolderIdentity);

        // Start replica 2 -> must NOT acquire while replica 1 holds active lease
        var t2 = elector2.RunAsync(
            async ct =>
            {
                r2Leading.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            },
            onNewLeader: leader => r2ObservedLeader.TrySetResult(leader),
            cancellationToken: cts2.Token);

        var observed = await r2ObservedLeader.Task.WaitAsync(cts2.Token);
        Assert.Equal("replica-1", observed);
        await Task.Delay(120);
        Assert.False(elector2.IsLeader);

        // Replica 1 cancels and releases lease -> replica 2 acquires leadership!
        await cts1.CancelAsync();
        await t1;
        Assert.False(elector1.IsLeader);

        await r2Leading.Task.WaitAsync(cts2.Token);
        Assert.True(elector2.IsLeader);

        var lease2 = await client.GetAsync<V1Lease>(new NamespacedName("kube-system", "op-lock"));
        Assert.Equal("replica-2", lease2.Spec.HolderIdentity);

        await cts2.CancelAsync();
        await t2;
    }

    [Fact]
    public async Task EnvTestEnvironment_ParsesCrdYamlAndReportsMissingBinariesClearly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"envtest-unit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var crdPath = Path.Combine(tempDir, "widget_crd.yaml");
            await File.WriteAllTextAsync(crdPath, """
                apiVersion: apiextensions.k8s.io/v1
                kind: CustomResourceDefinition
                metadata:
                  name: widgets.apps.example.io
                spec:
                  group: apps.example.io
                  scope: Namespaced
                  names:
                    plural: widgets
                    singular: widget
                    kind: Widget
                  versions:
                    - name: v1
                      served: true
                      storage: true
                """);

            var crds = EnvTestEnvironment.LoadCrdsFromPaths([tempDir]);
            Assert.Single(crds);
            Assert.Equal("widgets.apps.example.io", crds[0].Metadata.Name);
            Assert.Equal("apps.example.io", crds[0].Spec.Group);

            await using var env = new EnvTestEnvironment(new EnvTestOptions
            {
                BinaryAssetsDirectory = tempDir
            });
            Assert.Equal(tempDir, env.ResolveAssetsDirectory());
            await Assert.ThrowsAsync<FileNotFoundException>(() => env.StartAsync());
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void MetricsRegistry_AddMeterSubscribesExistingMeter_ObservableCounterDoesNotDoubleCount_AndSanitizesLabelsAndInf()
    {
        var meterName = $"CustomMeter.{Guid.NewGuid():N}";
        using var customMeter = new System.Diagnostics.Metrics.Meter(meterName);

        var counterValue = 42L;
        var upDownValue = 7L;
        _ = customMeter.CreateObservableCounter("custom_obs_total", () => counterValue);
        _ = customMeter.CreateObservableUpDownCounter("custom_obs_updown", () => upDownValue);
        var gauge = customMeter.CreateGauge<double>("custom_special_gauge");

        // Registry created BEFORE AddMeter -> AddMeter MUST pick up the already-existing meter!
        using var registry = new MetricsRegistry(ControllerMetrics.MeterName);
        registry.AddMeter(meterName);

        gauge.Record(double.PositiveInfinity, new KeyValuePair<string, object?>("bad:label", "pos"));
        gauge.Record(double.NegativeInfinity, new KeyValuePair<string, object?>("bad:label", "neg"));

        var scrape1 = registry.ScrapePrometheusText();
        Assert.DoesNotContain('\r', scrape1);
        var scrape2 = registry.ScrapePrometheusText();
        var scrape3 = registry.ScrapePrometheusText();

        // Repeated scrapes MUST NOT accumulate ObservableCounter or ObservableUpDownCounter!
        Assert.Contains("custom_obs_total 42", scrape1);
        Assert.Contains("custom_obs_total 42", scrape2);
        Assert.Contains("custom_obs_total 42", scrape3);
        Assert.DoesNotContain("custom_obs_total 84", scrape2);
        Assert.DoesNotContain("custom_obs_total 126", scrape3);

        Assert.Contains("# TYPE custom_obs_updown gauge", scrape2);
        Assert.Contains("custom_obs_updown 7", scrape2);
        Assert.DoesNotContain("custom_obs_updown 14", scrape2);

        // Label name ':' sanitized to '_' and infinities formatted as +Inf / -Inf
        Assert.Contains("custom_special_gauge{bad_label=\"pos\"} +Inf", scrape1);
        Assert.Contains("custom_special_gauge{bad_label=\"neg\"} -Inf", scrape1);

        // Process metrics exported on ControllerMetrics.Meter
        Assert.Contains("process_cpu_seconds_total", scrape1);
        Assert.Contains("process_resident_memory_bytes", scrape1);
    }

    [Fact]
    public async Task MetricsServer_SupportsTlsServing_AndFaultsStartedTaskOnStartupFailure()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"metrics-tls-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var rsa = System.Security.Cryptography.RSA.Create(2048);
            var req = new System.Security.Cryptography.X509Certificates.CertificateRequest(
                "CN=127.0.0.1",
                rsa,
                System.Security.Cryptography.HashAlgorithmName.SHA256,
                System.Security.Cryptography.RSASignaturePadding.Pkcs1);
            using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
            await File.WriteAllTextAsync(Path.Combine(tempDir, "tls.crt"), cert.ExportCertificatePem());
            await File.WriteAllTextAsync(Path.Combine(tempDir, "tls.key"), rsa.ExportPkcs8PrivateKeyPem());

            using var registry = new MetricsRegistry(ControllerMetrics.MeterName);
            await using var tlsServer = new MetricsServer(new MetricsServerOptions
            {
                BindAddress = "127.0.0.1:0",
                SecureServing = true,
                CertDir = tempDir,
                Registry = registry
            });

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var runTask = tlsServer.StartAsync(cts.Token);
            await tlsServer.Started.WaitAsync(cts.Token);
            Assert.StartsWith("https://", tlsServer.BaseUrl);

            using var httpHandler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            };
            using var http = new HttpClient(httpHandler) { BaseAddress = new Uri(tlsServer.BaseUrl) };
            using var resp = await http.GetAsync("/metrics", cts.Token);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var body = await resp.Content.ReadAsStringAsync(cts.Token);
            Assert.Contains("process_resident_memory_bytes", body);

            await cts.CancelAsync();
            await runTask;

            // Missing cert directory falls back to an ephemeral self-signed certificate (upstream parity).
            await using var fallbackServer = new MetricsServer(new MetricsServerOptions
            {
                BindAddress = "127.0.0.1:0",
                SecureServing = true,
                CertDir = Path.Combine(tempDir, "nonexistent")
            });
            using var fallbackCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var fallbackRun = fallbackServer.StartAsync(fallbackCts.Token);
            await fallbackServer.Started.WaitAsync(fallbackCts.Token);
            Assert.StartsWith("https://", fallbackServer.BaseUrl, StringComparison.Ordinal);
            await fallbackCts.CancelAsync();
            await fallbackRun;

            // Corrupt certificate files that exist on disk must fault .Started instead of hanging forever!
            var corruptDir = Directory.CreateDirectory(Path.Combine(tempDir, "corrupt")).FullName;
            await File.WriteAllTextAsync(Path.Combine(corruptDir, "tls.crt"), "not-a-pem", CancellationToken.None);
            await File.WriteAllTextAsync(Path.Combine(corruptDir, "tls.key"), "not-a-key", CancellationToken.None);
            await using var brokenServer = new MetricsServer(new MetricsServerOptions
            {
                BindAddress = "127.0.0.1:0",
                SecureServing = true,
                CertDir = corruptDir
            });
            await Assert.ThrowsAnyAsync<Exception>(() => brokenServer.StartAsync(CancellationToken.None));
            await Assert.ThrowsAnyAsync<Exception>(() => brokenServer.Started);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task LeaderElection_ContinuesRenewingBeyond5SecondsWhileDrainingAndSkipsReleaseOnTimeout()
    {
        Assert.False(new LeaderElectionOptions().ReleaseOnCancel);

        var scheme = TestSchemeFactory.Create();
        var client = InMemoryFakeClient.Builder().WithScheme(scheme).Build();
        var fakeTime = new StepTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var options = new LeaderElectionOptions
        {
            Enabled = true,
            LeaseName = "drain-lease",
            LeaseNamespace = "default",
            Identity = "pod-drain",
            LeaseDuration = TimeSpan.FromSeconds(4),
            RenewDeadline = TimeSpan.FromSeconds(3),
            RetryPeriod = TimeSpan.FromSeconds(1),
            ReleaseOnCancel = true,
            ShutdownTimeout = TimeSpan.FromSeconds(30)
        };

        var elector = new LeaseLeaderElector(client, options, timeProvider: fakeTime);
        using var cts = new CancellationTokenSource();
        var enteredLeading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishDrain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var runTask = elector.RunAsync(
            async leaderToken =>
            {
                enteredLeading.TrySetResult();
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var reg = leaderToken.Register(() => tcs.TrySetResult());
                await tcs.Task;
                // Simulate a long 8-second reconcile draining after cancellation (> old 5s hardcoded limit)
                await finishDrain.Task;
            },
            cancellationToken: cts.Token);

        await enteredLeading.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var initialLease = await client.GetAsync<V1Lease>(new NamespacedName("default", "drain-lease"));
        var initialRenew = initialLease.Spec.RenewTime;

        // Cancel and advance simulated time by 8 seconds in 1-second steps while drain is still in-flight
        await cts.CancelAsync();
        await Task.Delay(30);
        for (var sec = 0; sec < 8; sec++)
        {
            fakeTime.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(15);
        }

        // Lease MUST still be held by pod-drain and renewed (NOT released early!)
        var midDrainLease = await client.GetAsync<V1Lease>(new NamespacedName("default", "drain-lease"));
        Assert.Equal("pod-drain", midDrainLease.Spec.HolderIdentity);
        Assert.True(midDrainLease.Spec.RenewTime > initialRenew);
        Assert.False(runTask.IsCompleted);

        // Once the reconcile finishes draining, lease is voluntarily released and RunAsync completes without error
        finishDrain.TrySetResult();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        var releasedLease = await client.GetAsync<V1Lease>(new NamespacedName("default", "drain-lease"));
        Assert.Equal(string.Empty, releasedLease.Spec.HolderIdentity);

        // Second check: when drain exceeds ShutdownTimeout, lease MUST NOT be voluntarily released and TimeoutException is thrown
        var hangClient = InMemoryFakeClient.Builder().WithScheme(scheme).Build();
        var hangTime = new StepTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var hangElector = new LeaseLeaderElector(hangClient, new LeaderElectionOptions
        {
            Enabled = true,
            LeaseName = "hang-lease",
            LeaseNamespace = "default",
            Identity = "pod-hang",
            LeaseDuration = TimeSpan.FromSeconds(10),
            RenewDeadline = TimeSpan.FromSeconds(6),
            RetryPeriod = TimeSpan.FromSeconds(1),
            ReleaseOnCancel = true,
            ShutdownTimeout = TimeSpan.FromSeconds(2)
        }, timeProvider: hangTime);

        using var hangCts = new CancellationTokenSource();
        var hangStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unblockHang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hangTask = hangElector.RunAsync(
            async _ =>
            {
                hangStarted.TrySetResult();
                await unblockHang.Task;
            },
            cancellationToken: hangCts.Token);

        await hangStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await hangCts.CancelAsync();
        await Task.Delay(30);
        hangTime.Advance(TimeSpan.FromSeconds(3));

        await Assert.ThrowsAsync<TimeoutException>(() => hangTask.WaitAsync(TimeSpan.FromSeconds(5)));
        var unReleased = await hangClient.GetAsync<V1Lease>(new NamespacedName("default", "hang-lease"));
        Assert.Equal("pod-hang", unReleased.Spec.HolderIdentity);
        unblockHang.TrySetResult();
    }

    [Fact]
    public void SetupSignalHandler_CancelsOnFirstSignalAndExitsOnSecondSignal()
    {
        int? exitCode = null;
        using var handler = Ctrl.SetupSignalHandler(code => exitCode = code);
        Assert.False(handler.Token.IsCancellationRequested);

        handler.HandleSignal();
        Assert.True(handler.Token.IsCancellationRequested);
        Assert.Null(exitCode);

        handler.HandleSignal();
        Assert.Equal(1, exitCode);
    }

    [Fact]
    public async Task LeaseLeaderElector_OnStartedLeadingCrashReleasesLeaseAndInvokesOnStoppedLeading()
    {
        var scheme = TestSchemeFactory.Create();
        var client = InMemoryFakeClient.Builder().WithScheme(scheme).Build();
        var stoppedCalled = false;

        var elector = new LeaseLeaderElector(client, new LeaderElectionOptions
        {
            Enabled = true,
            LeaseName = "crash-lock",
            LeaseNamespace = "default",
            Identity = "crasher-1",
            LeaseDuration = TimeSpan.FromSeconds(5),
            RenewDeadline = TimeSpan.FromSeconds(3),
            RetryPeriod = TimeSpan.FromMilliseconds(30),
            ReleaseOnCancel = true
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            elector.RunAsync(
                onStartedLeading: async _ =>
                {
                    await Task.Delay(20);
                    throw new InvalidOperationException("leader-body-failed");
                },
                onStoppedLeading: () => stoppedCalled = true,
                cancellationToken: cts.Token));

        Assert.Equal("leader-body-failed", ex.Message);
        Assert.False(elector.IsLeader);
        Assert.True(stoppedCalled);

        // Lease was released so another replica can take over immediately
        var lease = await client.GetAsync<V1Lease>(new NamespacedName("default", "crash-lock"));
        Assert.Equal(string.Empty, lease.Spec.HolderIdentity);
    }

    [Fact]
    public async Task LeaseLeaderElector_MonotonicExpiryIgnoresRemoteClockSkew_AndDetectsInClusterNamespace()
    {
        var scheme = TestSchemeFactory.Create();
        var client = InMemoryFakeClient.Builder().WithScheme(scheme).Build();
        var timeProvider = new StepTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

        // Seed a lease whose remote RenewTime is 1 HOUR IN THE FUTURE (severe clock skew!)
        await client.CreateAsync(new V1Lease
        {
            Metadata = new V1ObjectMeta { Name = "skew-lock", NamespaceProperty = "default" },
            Spec = new V1LeaseSpec
            {
                HolderIdentity = "skewed-peer",
                LeaseDurationSeconds = 2,
                AcquireTime = timeProvider.GetUtcNow().UtcDateTime.AddHours(1),
                RenewTime = timeProvider.GetUtcNow().UtcDateTime.AddHours(1),
                LeaseTransitions = 0
            }
        });

        var elector = new LeaseLeaderElector(client, new LeaderElectionOptions
        {
            Enabled = true,
            LeaseName = "skew-lock",
            LeaseNamespace = "default",
            Identity = "replica-local",
            LeaseDuration = TimeSpan.FromSeconds(2),
            RenewDeadline = TimeSpan.FromSeconds(1),
            RetryPeriod = TimeSpan.FromMilliseconds(50),
            ReleaseOnCancel = true
        }, timeProvider: timeProvider);

        var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var runTask = elector.RunAsync(
            async ct =>
            {
                acquired.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            },
            cancellationToken: cts.Token);

        // First observation records the peer lease at T=0; advance less than 2s -> still not expired
        await Task.Delay(30);
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await Task.Delay(30);
        Assert.False(acquired.Task.IsCompleted);

        // Advance past LeaseDuration (2s monotonic) -> MUST acquire despite peer's RenewTime being +1h in the future!
        timeProvider.Advance(TimeSpan.FromSeconds(2));
        await acquired.Task.WaitAsync(cts.Token);
        Assert.True(elector.IsLeader);

        await cts.CancelAsync();
        await runTask;

        // Verify in-cluster namespace auto-detection
        var nsFile = Path.Combine(Path.GetTempPath(), $"ns-detect-{Guid.NewGuid():N}");
        try
        {
            await File.WriteAllTextAsync(nsFile, "operator-system\n");
            Assert.Equal("operator-system", LeaseLeaderElector.ResolveLeaseNamespace("", nsFile));
            Assert.Equal("explicit-ns", LeaseLeaderElector.ResolveLeaseNamespace("explicit-ns", nsFile));
        }
        finally
        {
            File.Delete(nsFile);
        }
    }

    [Fact]
    public async Task KubeConfigLoader_MergesMultipleFilesWithFirstWinsPrecedence()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"kubeconfig-merge-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var file1 = Path.Combine(tempDir, "cfg1");
            var file2 = Path.Combine(tempDir, "cfg2");

            await File.WriteAllTextAsync(file1, """
                apiVersion: v1
                kind: Config
                current-context: ctx-a
                clusters:
                  - name: cluster-a
                    cluster:
                      server: https://cluster-a.local:6443
                contexts:
                  - name: ctx-a
                    context:
                      cluster: cluster-a
                      user: user-a
                users:
                  - name: user-a
                    user:
                      token: tok-a
                """);

            await File.WriteAllTextAsync(file2, """
                apiVersion: v1
                kind: Config
                current-context: ctx-b
                clusters:
                  - name: cluster-a
                    cluster:
                      server: https://should-not-override.local:6443
                  - name: cluster-b
                    cluster:
                      server: https://cluster-b.local:6443
                contexts:
                  - name: ctx-b
                    context:
                      cluster: cluster-b
                      user: user-b
                users:
                  - name: user-b
                    user:
                      token: tok-b
                """);

            var merged = KubeConfigLoader.Merge([file1, file2]);
            Assert.Equal("ctx-a", merged.CurrentContext);
            Assert.Equal(["cluster-a", "cluster-b"], merged.Clusters.Keys);
            Assert.Equal("https://cluster-a.local:6443", merged.Build().Host);
            Assert.Equal(["ctx-a", "ctx-b"], merged.Contexts.Keys);
            Assert.Equal(["user-a", "user-b"], merged.Users.Keys);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class StepTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = startUtc;
        private long _timestampTicks;
        private readonly Lock _lock = new();
        private readonly List<StepTimer> _timers = [];

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock)
            {
                return _utcNow;
            }
        }

        public override long GetTimestamp()
        {
            lock (_lock)
            {
                return _timestampTicks;
            }
        }

        public void Advance(TimeSpan delta)
        {
            List<StepTimer> due = [];
            lock (_lock)
            {
                _utcNow += delta;
                _timestampTicks += delta.Ticks;
                for (var i = _timers.Count - 1; i >= 0; i--)
                {
                    if (_timers[i].DueTicks <= _timestampTicks)
                    {
                        due.Add(_timers[i]);
                        _timers.RemoveAt(i);
                    }
                }
            }

            foreach (var timer in due)
            {
                timer.Fire();
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new StepTimer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        private void Register(StepTimer timer)
        {
            bool fireImmediately;
            lock (_lock)
            {
                _timers.Remove(timer);
                fireImmediately = timer.DueTicks <= _timestampTicks;
                if (!fireImmediately && timer.DueTicks != long.MaxValue)
                {
                    _timers.Add(timer);
                }
            }

            if (fireImmediately)
            {
                Task.Run(timer.Fire);
            }
        }

        private void Unregister(StepTimer timer)
        {
            lock (_lock)
            {
                _timers.Remove(timer);
            }
        }

        private sealed class StepTimer(StepTimeProvider provider, TimerCallback callback, object? state) : ITimer
        {
            private int _disposed;
            public long DueTicks { get; private set; } = long.MaxValue;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return false;
                }

                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    DueTicks = long.MaxValue;
                    provider.Unregister(this);
                    return true;
                }

                DueTicks = provider.GetTimestamp() + Math.Max(0, dueTime.Ticks);
                provider.Register(this);
                return true;
            }

            public void Fire()
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    callback(state);
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    provider.Unregister(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
