using System.Diagnostics.Metrics;
using System.Net;
using ControllerRuntime.Cache;
using ControllerRuntime.Client;
using ControllerRuntime.LeaderElection;
using ControllerRuntime.Manager;
using ControllerRuntime.Metrics;
using ControllerRuntime.Webhook;
using k8s.Models;
using KubeMachinery.Schema;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed class RuntimeSupervisionTests
{
    private static LeaderElectionOptions Election() => new()
    {
        Enabled = true, LeaseName = "operator", LeaseNamespace = "ns", Identity = "local",
        RetryPeriod = TimeSpan.FromMilliseconds(20), RenewDeadline = TimeSpan.FromMilliseconds(250),
        LeaseDuration = TimeSpan.FromSeconds(5)
    };

    [Fact]
    public async Task LeaderLoss_NotifiesBeforeLeadingTaskFinishesAndFailsManager()
    {
        var client = new InMemoryFakeClient();
        var options = Election();
        options.RetryPeriod = TimeSpan.Zero;
        Assert.Throws<ArgumentOutOfRangeException>(() => new LeaseLeaderElector(client, options));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var elector = new LeaseLeaderElector(client, Election());
        var leading = elector.RunAsync(async ct =>
        {
            await StealLease(client);
            await stopped.Task.WaitAsync(deadline.Token);
            Assert.True(ct.IsCancellationRequested);
        }, () => stopped.SetResult(), cancellationToken: deadline.Token);
        await Assert.ThrowsAsync<LeaderElectionLostException>(() => leading);
        Assert.True(stopped.Task.IsCompletedSuccessfully);
        Assert.False(elector.IsLeader);

        client = new InMemoryFakeClient();
        var le = Election();
        le.ReleaseOnCancel = true;
        await using var manager = Ctrl.NewManager(options: new() { Client = client, LeaderElection = le });
        manager.Add(new RunnableFunc(async ct =>
        {
            await StealLease(client);
            await Task.Delay(Timeout.Infinite, ct);
        }));
        await Assert.ThrowsAsync<LeaderElectionLostException>(() => manager.StartAsync(deadline.Token));

        static async Task StealLease(InMemoryFakeClient client)
        {
            while (true)
            {
                var lease = await client.GetAsync<V1Lease>(new("ns", "operator"));
                lease.Spec.HolderIdentity = "other";
                try
                {
                    await client.UpdateAsync(lease);
                    return;
                }
                catch (Exception ex) when (KubeMachinery.Meta.KubeErrorHelper.IsConflict(ex))
                {
                }
            }
        }
    }

    [Fact]
    public async Task FirstLeaderFault_CancelsSiblingAndReleasesLease()
    {
        var client = new InMemoryFakeClient();
        var le = Election();
        le.ReleaseOnCancel = true;
        await using var manager = Ctrl.NewManager(options: new() { Client = client, LeaderElection = le });
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Add(new RunnableFunc(async ct =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { stopped.SetResult(); }
        }));
        manager.Add(new RunnableFunc(_ => Task.FromException(new InvalidDataException("controller failed"))));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.StartAsync(timeout.Token));
        await stopped.Task.WaitAsync(timeout.Token);
        Assert.Empty((await client.GetAsync<V1Lease>(new("ns", "operator"))).Spec.HolderIdentity);
    }

    [Fact]
    public async Task FirstLeaderFault_WhenSiblingIgnoresCancellation_BoundsWaitPropagatesRootFaultAndKeepsLease()
    {
        var client = new InMemoryFakeClient();
        var le = Election();
        le.ReleaseOnCancel = true;
        await using var manager = Ctrl.NewManager(options: new()
        {
            Client = client,
            LeaderElection = le,
            GracefulShutdownTimeout = TimeSpan.FromMilliseconds(180)
        });
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var siblingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Add(new RunnableFunc(async _ =>
        {
            siblingStarted.TrySetResult();
            await unblock.Task;
        }));
        manager.Add(new RunnableFunc(async _ =>
        {
            await siblingStarted.Task;
            throw new InvalidDataException("primary controller boom");
        }));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => manager.StartAsync(timeout.Token));
        Assert.Contains("primary controller boom", ex.Message);

        // Because the sibling ignored cancellation and never drained, the lease MUST NOT be voluntarily released!
        var lease = await client.GetAsync<V1Lease>(new("ns", "operator"));
        Assert.Equal("local", lease.Spec.HolderIdentity);
        unblock.TrySetResult();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LeaseLoss_BeforeOrDuringShutdown_SkipsLongGracefulShutdownWithUnresponsiveRunnables(bool cancelBeforeLeaseLoss)
    {
        var client = new InMemoryFakeClient();
        await using var manager = Ctrl.NewManager(options: new()
        {
            Client = client,
            LeaderElection = Election(),
            GracefulShutdownTimeout = TimeSpan.FromSeconds(30)
        });

        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bothRunning = new CountdownEvent(2);
        manager.Add(new NonLeaderHungRunnable(bothRunning, unblock.Task));
        manager.Add(new RunnableFunc(async _ =>
        {
            bothRunning.Signal();
            await unblock.Task;
        }));

        using var managerCts = new CancellationTokenSource();
        var startTask = manager.StartAsync(managerCts.Token);
        await manager.Elected.WaitAsync(TimeSpan.FromSeconds(3));
        while (bothRunning.CurrentCount > 0)
        {
            await Task.Delay(10);
        }

        if (cancelBeforeLeaseLoss)
        {
            await managerCts.CancelAsync();
            await Task.Delay(25);
        }

        while (true)
        {
            var lease = await client.GetAsync<V1Lease>(new("ns", "operator"));
            lease.Spec.HolderIdentity = "stolen-by-other";
            try
            {
                await client.UpdateAsync(lease);
                break;
            }
            catch (Exception ex) when (KubeMachinery.Meta.KubeErrorHelper.IsConflict(ex))
            {
            }
        }

        // Must exit far below the 30-second GracefulShutdownTimeout!
        if (cancelBeforeLeaseLoss)
        {
            await startTask.WaitAsync(TimeSpan.FromSeconds(3));
        }
        else
        {
            await Assert.ThrowsAsync<LeaderElectionLostException>(() => startTask.WaitAsync(TimeSpan.FromSeconds(3)));
        }

        unblock.TrySetResult();
    }

    private sealed class NonLeaderHungRunnable(CountdownEvent started, Task blocker) : IRunnable, ILeaderElectionRunnable
    {
        public bool NeedLeaderElection => false;

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            started.Signal();
            await blocker;
        }
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(9443, false)]
    public async Task DisabledOrEmptyWebhook_DoesNotLoadCertificates(int port, bool register)
    {
        var options = new WebhookServerOptions { Port = port, CertDir = Path.GetRandomFileName() };
        await using var manager = Ctrl.NewManager(options: new()
        {
            Client = new InMemoryFakeClient(), WebhookServerOptions = options, WebhookServer = new KestrelWebhookServer(options)
        });
        if (register) manager.WebhookServer.Register("/test", _ => Task.CompletedTask);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = manager.StartAsync(timeout.Token);
        await manager.Elected.WaitAsync(timeout.Token);
        Assert.False(manager.WebhookServer.Started.IsCompleted);
        await timeout.CancelAsync();
        await run;
    }

    private sealed class BadList : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CacheStartup_DetectsServerFailureAndListTimeout(bool serverFailure)
    {
        using var http = new HttpClient(new BadList());
        using var cache = new InformerCache(http, new Uri("http://localhost"));
        await cache.GetInformerAsync<V1Pod>();
        await using var manager = Ctrl.NewManager(options: new()
        {
            Client = new InMemoryFakeClient(), Cache = cache, CacheSyncTimeout = TimeSpan.FromMilliseconds(150),
            MetricsBindAddress = serverFailure ? "bad-address" : "0"
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        if (serverFailure) await Assert.ThrowsAsync<FormatException>(() => manager.StartAsync(deadline.Token));
        else await Assert.ThrowsAsync<TimeoutException>(() => manager.StartAsync(deadline.Token));
        Assert.False(manager.Elected.IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManagerMetrics_ServesEphemeralTlsWithAutomaticOrCustomFilter(bool custom)
    {
        await using var manager = Ctrl.NewManager(options: new()
        {
            Client = new InMemoryFakeClient(),
            MetricsServerOptions = new()
            {
                SecureServing = true, BindAddress = "127.0.0.1:0", EnableAuthenticationAndAuthorization = true,
                Filter = custom ? (ctx, _) => { ctx.Response.StatusCode = 418; return Task.CompletedTask; } : null
            }
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = manager.StartAsync(deadline.Token);
        var server = manager.MetricsServer!;
        await server.Started.WaitAsync(deadline.Token);
        using var http = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
                cert?.Subject == "CN=localhost" && !errors.HasFlag(System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch)
        });
        Assert.StartsWith("https://", server.BaseUrl);
        using var response = await http.GetAsync(server.BaseUrl + "/metrics", deadline.Token);
        Assert.Equal(custom ? 418 : 401, (int)response.StatusCode);
        await deadline.CancelAsync();
        await run;
    }

    [Fact]
    public async Task ExplicitMissingKey_DoesNotFallBackToSelfSigned()
    {
        await using var server = new MetricsServer(new MetricsServerOptions { KeyPath = Path.GetRandomFileName() });
        await Assert.ThrowsAsync<FileNotFoundException>(() => server.StartAsync(default));
    }

    [Fact]
    public void ObservableSeries_DisappearBetweenScrapesAndHelpIsEscaped()
    {
        using var meter = new Meter(Guid.NewGuid().ToString());
        using var registry = new MetricsRegistry(meter.Name);
        var label = "before";
        meter.CreateObservableGauge("current", () => new Measurement<int>(2, new KeyValuePair<string, object?>("phase", label)),
            description: "a\\b\nnext");
        var counter = meter.CreateCounter<int>("custom_total", description: "one\ntwo\r\nthree\rfour");
        counter.Add(1, new KeyValuePair<string, object?>("detail", "one\"two\r\nthree\rfour"));
        var before = registry.ScrapePrometheusText();
        Assert.DoesNotContain('\r', before);
        Assert.Contains("# HELP custom_total one\\ntwo\\nthree\\nfour\n", before);
        Assert.Contains("custom_total{detail=\"one\\\"two\\nthree\\nfour\"} 1\n", before);
        Assert.Contains("# HELP current a\\\\b\\nnext", before);
        Assert.Contains("before", before);
        label = "after";
        var after = registry.ScrapePrometheusText();
        Assert.DoesNotContain("before", after);
        Assert.Contains("after", after);
    }
}
