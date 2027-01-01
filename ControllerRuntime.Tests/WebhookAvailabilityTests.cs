using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using ControllerRuntime.Client;
using ControllerRuntime.Healthz;
using ControllerRuntime.LeaderElection;
using ControllerRuntime.Manager;
using ControllerRuntime.Webhook;
using KubeMachinery.Serialization;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed class WebhookAvailabilityTests
{
    [Theory]
    [InlineData("0.0.0.0", true)]
    [InlineData("127.0.0.1", false)]
    public async Task StandaloneChecker_ProbesActualListenerEvenWithoutRoutes(string host, bool tls)
    {
        using var certificate = Certificate("localhost");
        await using var server = new KestrelWebhookServer(new()
        {
            Host = host, Port = 0, EnableTls = tls, Certificate = certificate
        });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var check = server.StartedChecker();
        Assert.False(server.HasHandlers);
        await AssertNotServing(check);

        var run = server.StartAsync(stop.Token);
        await server.Started.WaitAsync(stop.Token);
        await check(null, stop.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check(null, new CancellationToken(true)));

        stop.Cancel();
        await run;
        await AssertNotServing(check);
    }

    [Fact]
    public async Task StandaloneChecker_ProbesIPv6WildcardAndAvailableLoopback()
    {
        await StandaloneChecker_ProbesActualListenerEvenWithoutRoutes("[::]", true);
        // IPv6 can be disabled on the loopback interface independently of dual-stack wildcard support.
        if (NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Any(u => u.Address.Equals(IPAddress.IPv6Loopback)))
        {
            await StandaloneChecker_ProbesActualListenerEvenWithoutRoutes("[::1]", true);
        }
    }

    [Fact]
    public async Task WatchedCertificate_RemainsAvailableToLateTlsConnections()
    {
        using var certificate = Certificate("localhost");
        using var key = certificate.GetECDsaPrivateKey();
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "tls.crt"), certificate.ExportCertificatePem());
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "tls.key"), key!.ExportPkcs8PrivateKeyPem());
            await using var server = new KestrelWebhookServer(new()
            {
                Host = "127.0.0.1", Port = 0, CertDir = dir.FullName, DrainDelay = TimeSpan.FromMilliseconds(300)
            });
            server.Register("/ping", ctx => ctx.Response.WriteAsync("ok"));
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var run = server.StartAsync(stop.Token);
            await server.Started.WaitAsync(stop.Token);
            await server.StartedChecker()(null, stop.Token);
            stop.Cancel();
            await AssertNotServing(server.StartedChecker());
            using var late = Client();
            Assert.Equal("ok", await late.GetStringAsync(server.BaseUrl + "/ping"));
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public async Task DisabledServer_DoesNotRequireCertificatesOrAListener()
    {
        await using var server = new KestrelWebhookServer(new() { Port = -1, ClientCAName = "missing.pem" });
        await server.StartedChecker()(null, CancellationToken.None);
        await server.StartAsync(CancellationToken.None);
        Assert.Equal(0, server.BoundPort);
        await server.StartedChecker()(null, CancellationToken.None);
    }

    [Fact]
    public void ShutdownOptions_ValidateBudgets()
    {
        Assert.Equal(TimeSpan.FromMinutes(1), new WebhookServerOptions().ShutdownTimeout);
        Assert.Equal(TimeSpan.Zero, new WebhookServerOptions().DrainDelay);
        Assert.Throws<ArgumentOutOfRangeException>(() => new KestrelWebhookServer(new() { DrainDelay = TimeSpan.FromTicks(-1) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new KestrelWebhookServer(new() { ShutdownTimeout = TimeSpan.FromTicks(-1) }));
    }

    [Fact]
    public async Task ExplicitDispose_SkipsDrainDelay()
    {
        await using var server = new KestrelWebhookServer(new()
        {
            Port = 0, EnableTls = false, DrainDelay = TimeSpan.FromMinutes(1)
        });
        var run = server.StartAsync(CancellationToken.None);
        await server.Started.WaitAsync(TimeSpan.FromSeconds(5));
        await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await run;
        await AssertNotServing(server.StartedChecker());
    }

    [Fact]
    public async Task ShutdownTimeout_AbortsOverdueRequest()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stop = new CancellationTokenSource();
        await using var server = new KestrelWebhookServer(new()
        {
            Host = "127.0.0.1", Port = 0, EnableTls = false, ShutdownTimeout = TimeSpan.FromMilliseconds(100)
        });
        var webhook = new HangingWebhook(deadline.Token);
        server.Register("/slow", webhook.HandleAsync);
        var run = server.StartAsync(stop.Token);
        await server.Started.WaitAsync(deadline.Token);
        using var client = Client();
        var request = client.PostAsync(server.BaseUrl + "/slow", null, deadline.Token);
        await webhook.Entered.WaitAsync(deadline.Token);
        stop.Cancel();
        await Task.WhenAll(run, webhook.AssertAbortedAsync(request)).WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public async Task ExplicitDispose_AbortsInFlightRequestForAllCallers(int callers)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new KestrelWebhookServer(LongShutdownOptions());
        var webhook = new HangingWebhook(deadline.Token);
        server.Register("/slow", webhook.HandleAsync);
        var run = server.StartAsync(CancellationToken.None);
        await server.Started.WaitAsync(deadline.Token);
        using var client = Client();
        var request = client.PostAsync(server.BaseUrl + "/slow", null, deadline.Token);
        await webhook.Entered.WaitAsync(deadline.Token);

        var disposed = Task.WhenAll(Enumerable.Range(0, callers).Select(_ => server.DisposeAsync().AsTask()));
        await Task.WhenAll(disposed, run, webhook.AssertAbortedAsync(request)).WaitAsync(TimeSpan.FromSeconds(1));
        await AssertNotServing(server.StartedChecker());
    }

    [Fact]
    public async Task DisposeBeforeStart_IsIdempotentAndPreventsStartup()
    {
        var server = new KestrelWebhookServer();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => server.DisposeAsync().AsTask()))
            .WaitAsync(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => server.StartAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(100, false)]
    [InlineData(30000, true)]
    public async Task ManagerDispose_AbortsInFlightRequestAfterEarlyExit(int graceMilliseconds, bool loseLease)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var http = Client();
        var client = new InMemoryFakeClient();
        var webhook = new HangingWebhook(deadline.Token);
        Task<HttpResponseMessage> request;
        var elapsed = new Stopwatch();
        await using (var manager = Ctrl.NewManager(options: new()
        {
            Client = client,
            WebhookServerOptions = LongShutdownOptions(),
            GracefulShutdownTimeout = TimeSpan.FromMilliseconds(graceMilliseconds),
            LeaderElection = new()
            {
                Enabled = loseLease, LeaseNamespace = "ns", LeaseName = "operator", Identity = "local",
                RetryPeriod = TimeSpan.FromMilliseconds(20), RenewDeadline = TimeSpan.FromMilliseconds(250)
            }
        }))
        {
            manager.WebhookServer.Register("/slow", webhook.HandleAsync);
            var run = manager.StartAsync(stop.Token);
            await manager.Elected.WaitAsync(deadline.Token);
            request = http.PostAsync(manager.WebhookServer.BaseUrl + "/slow", null, deadline.Token);
            await webhook.Entered.WaitAsync(deadline.Token);

            if (loseLease)
            {
                await StealLeaseAsync(client, deadline.Token);
                await Assert.ThrowsAsync<LeaderElectionLostException>(() => run.WaitAsync(deadline.Token));
            }
            else
            {
                stop.Cancel();
                if (graceMilliseconds == 0) await run.WaitAsync(deadline.Token);
                else await Assert.ThrowsAsync<TimeoutException>(() => run.WaitAsync(deadline.Token));
            }

            Assert.False(request.IsCompleted);
            elapsed.Start();
        }
        await webhook.AssertAbortedAsync(request).WaitAsync(deadline.Token);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(1), $"Disposal took {elapsed.Elapsed}.");
    }

    private static async Task StealLeaseAsync(InMemoryFakeClient client, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var lease = await client.GetAsync<k8s.Models.V1Lease>(new("ns", "operator"), token);
            lease.Spec.HolderIdentity = "other";
            try
            {
                await client.UpdateAsync(lease, cancellationToken: token);
                return;
            }
            catch (Exception ex) when (KubeMachinery.Meta.KubeErrorHelper.IsConflict(ex))
            {
                // Renewal won the race. Retry with the current resource version.
            }
        }
    }

    private static WebhookServerOptions LongShutdownOptions() => new()
    {
        Host = "127.0.0.1", Port = 0, EnableTls = false, ShutdownTimeout = TimeSpan.FromSeconds(20)
    };

    private sealed class HangingWebhook(CancellationToken deadline)
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _aborted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Entered => _entered.Task;

        public async Task HandleAsync(HttpContext context)
        {
            using var registration = context.RequestAborted.Register(() => _aborted.SetResult());
            _entered.SetResult();
            await _aborted.Task.WaitAsync(deadline);
        }

        public async Task AssertAbortedAsync(Task<HttpResponseMessage> request)
        {
            await _aborted.Task.WaitAsync(deadline);
            await Assert.ThrowsAsync<HttpRequestException>(() => request);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a certificate")]
    [InlineData("-----BEGIN CERTIFICATE-----\nAAAA\n-----END CERTIFICATE-----")]
    public async Task InvalidClientCA_FailsStartup(string? pem)
    {
        using var certificate = Certificate("localhost");
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            if (pem is not null) await File.WriteAllTextAsync(Path.Combine(dir.FullName, "ca.pem"), pem);
            await using var server = new KestrelWebhookServer(new()
            {
                Port = 0, Certificate = certificate, CertDir = dir.FullName, ClientCAName = "ca.pem"
            });
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => server.StartAsync(deadline.Token));
            Assert.Contains("ca.pem", error.Message);
            Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(() => server.Started));
            await AssertNotServing(server.StartedChecker());
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Theory]
    [InlineData(SslProtocols.None)]
    [InlineData(SslProtocols.Tls12)]
    public async Task MutualTls_RequiresTrustedClientAndAllowsStartedProbe(SslProtocols protocols)
    {
        using var certificate = Certificate("localhost");
        using var root = Certificate("client-ca", ca: true);
        using var other = Certificate("other-ca", ca: true);
        using var wrong = Certificate("untrusted-ca", ca: true);
        using var trustedClient = Certificate("client", issuer: root);
        using var unknownClient = Certificate("client", issuer: wrong);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "clients.pem"),
                other.ExportCertificatePem() + "\n" + root.ExportCertificatePem());
            var configured = false;
            await using var server = new KestrelWebhookServer(new()
            {
                Port = 0, Certificate = certificate, CertDir = dir.FullName, ClientCAName = "clients.pem",
                ConfigureHttps = https =>
                {
                    Assert.Same(certificate, https.ServerCertificate);
                    Assert.Equal(ClientCertificateMode.RequireCertificate, https.ClientCertificateMode);
                    Assert.NotNull(https.ClientCertificateValidation);
                    if (protocols != SslProtocols.None) https.SslProtocols = protocols;
                    configured = true;
                }
            });
            server.Register("/test", ctx => ctx.Response.WriteAsync("ok"));
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var run = server.StartAsync(stop.Token);
            await server.Started.WaitAsync(stop.Token);
            Assert.True(configured);
            using var authorized = Client(trustedClient);
            using var unauthorized = Client(unknownClient);
            using var anonymous = Client();
            using var tls13 = Client(trustedClient, SslProtocols.Tls13);
            var url = server.BaseUrl + "/test";
            using var response = await authorized.GetAsync(url, stop.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("ok", await response.Content.ReadAsStringAsync(stop.Token));
            await Assert.ThrowsAsync<HttpRequestException>(() => unauthorized.GetAsync(url, stop.Token));
            await Assert.ThrowsAsync<HttpRequestException>(() => anonymous.GetAsync(url, stop.Token));
            if (protocols == SslProtocols.None)
            {
                using var modern = await tls13.GetAsync(url, stop.Token);
                Assert.Equal(HttpStatusCode.OK, modern.StatusCode);
            }
            else
            {
                await Assert.ThrowsAsync<HttpRequestException>(() => tls13.GetAsync(url, stop.Token));
            }

            // Kestrel can complete TLS negotiation before rejecting a missing certificate.
            // This checks reachability only. Anonymous HTTP requests above still fail.
            await server.StartedChecker()(null, stop.Token);
            stop.Cancel();
            await run;
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public async Task NoHandlers_ManagerSkipsListenerAndRemainsLiveWhileDrainingAfterFatalError()
    {
        await using var manager = Ctrl.NewManager(options: new()
        {
            Client = new InMemoryFakeClient(), HealthProbeBindAddress = "127.0.0.1:0",
            MetricsBindAddress = "127.0.0.1:0"
        });
        if (manager.WebhookServer.HasHandlers)
            manager.AddReadyzCheck("webhook", manager.WebhookServer.StartedChecker());

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var fail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var draining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Add(new RunnableFunc(async ct =>
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally
            {
                draining.SetResult();
                await release.Task.WaitAsync(deadline.Token);
            }
        }));
        manager.Add(new RunnableFunc(_ => fail.Task));
        var run = manager.StartAsync(deadline.Token);
        var probes = Assert.IsType<HealthzServer>(manager.HealthzServer);
        await probes.Started.WaitAsync(deadline.Token);
        await manager.MetricsServer!.Started.WaitAsync(deadline.Token);
        await manager.Elected.WaitAsync(deadline.Token);
        using var http = Client();
        await AssertNotServing(manager.WebhookServer.StartedChecker());
        Assert.Equal("ok", await http.GetStringAsync(probes.BaseUrl + "/readyz", deadline.Token));
        fail.SetException(new InvalidDataException("fatal"));
        await draining.Task.WaitAsync(deadline.Token);
        await AssertShutdown(http, probes.BaseUrl + "/readyz", deadline.Token);
        Assert.Equal("ok", await http.GetStringAsync(probes.BaseUrl + "/healthz", deadline.Token));
        using var metrics = await http.GetAsync(manager.MetricsServer.BaseUrl + "/metrics", deadline.Token);
        Assert.Equal(HttpStatusCode.OK, metrics.StatusCode);
        release.SetResult();
        await Assert.ThrowsAsync<InvalidDataException>(() => run);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DrainDelay_RetiresIdleInflightAndLateHttpsConnections(bool http2)
    {
        using var certificate = Certificate("localhost");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        using var stop = new CancellationTokenSource();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await using var server = new KestrelWebhookServer(new()
        {
            Host = "127.0.0.1", Port = 0, Certificate = certificate,
            EnableHttp2 = http2, DrainDelay = TimeSpan.FromSeconds(1), TimeProvider = clock
        });
        var idleClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var untouchedClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Register("/validate", async context =>
        {
            if (context.Request.Query.ContainsKey("idle"))
            {
                context.Features.GetRequiredFeature<IConnectionLifetimeFeature>().ConnectionClosed.Register(idleClosed.SetResult);
            }
            if (context.Request.Query.ContainsKey("untouched"))
            {
                context.Features.GetRequiredFeature<IConnectionLifetimeFeature>().ConnectionClosed.Register(untouchedClosed.SetResult);
            }
            if (context.Request.Query.ContainsKey("hold"))
            {
                entered.SetResult(context.Connection.Id);
                await release.Task.WaitAsync(token);
            }
            await context.Response.WriteAsync(context.Connection.Id, token);
        });
        var run = server.StartAsync(stop.Token);
        await server.Started.WaitAsync(token);
        var version = http2 ? HttpVersion.Version20 : HttpVersion.Version11;

        async Task<string> Post(HttpClient client, string query, bool draining)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, server.BaseUrl + "/validate" + query)
            {
                Version = version, VersionPolicy = HttpVersionPolicy.RequestVersionExact
            };
            using var response = await client.SendAsync(request, token);
            Assert.Equal(version, response.Version);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(draining && !http2, response.Headers.ConnectionClose == true);
            return await response.Content.ReadAsStringAsync(token);
        }

        using var idle = Client();
        using var untouched = http2 ? null : Client();
        using var active = Client();
        var first = await Post(idle, "?idle", false);
        Assert.Equal(first, await Post(idle, "", false));
        if (untouched is not null) Assert.NotEqual(first, await Post(untouched, "?untouched", false));
        var pending = Post(active, "?hold", true);
        var busy = await entered.Task.WaitAsync(token);
        stop.Cancel();
        if (http2)
        {
            await idleClosed.Task.WaitAsync(token);
            // Streams opened while GOAWAY is in transit can still reach the original
            // connection. Verify migration while its first stream is still running.
            string next;
            do { next = await Post(active, "", true); } while (next == busy);
        }
        else
        {
            Assert.False(idleClosed.Task.IsCompleted);
            Assert.Equal(first, await Post(idle, "", true));
            await idleClosed.Task.WaitAsync(token);
        }
        release.SetResult();
        Assert.Equal(busy, await pending);
        Assert.NotEqual(first, await Post(idle, "", true));
        Assert.NotEqual(busy, await Post(active, "", true));
        if (!http2)
        {
            using var missing = await idle.PostAsync(server.BaseUrl + "/missing", null, token);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.True(missing.Headers.ConnectionClose);
            Assert.False(untouchedClosed.Task.IsCompleted);
        }
        Assert.False(run.IsCompleted);
        await clock.WaitForActiveTimersAsync();
        clock.Advance(TimeSpan.FromMilliseconds(999));
        Assert.False(run.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await run.WaitAsync(token);
        if (!http2) await untouchedClosed.Task.WaitAsync(token);
    }

    [Fact]
    public async Task DrainDelay_IdleHttp11PostSurvivesDelayedEof()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        using var stop = new CancellationTokenSource();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await using var server = new KestrelWebhookServer(new()
        {
            Host = "127.0.0.1", Port = 0, EnableTls = false, EnableHttp2 = false,
            DrainDelay = TimeSpan.FromSeconds(1), TimeProvider = clock
        });
        server.Register("/validate", async context =>
        {
            await context.Request.Body.CopyToAsync(Stream.Null, token);
            await context.Response.WriteAsync(context.Connection.Id, token);
        });
        var run = server.StartAsync(stop.Token);
        await server.Started.WaitAsync(token);
        var delayEof = false;
        using var client = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectCallback = async (_, cancellationToken) =>
            {
                var socket = await ConnectAsync(server.BoundPort, cancellationToken);
                return new DelayedEofStream(socket, () => Volatile.Read(ref delayEof));
            }
        });

        var url = server.BaseUrl + "/validate";
        using var first = await client.PostAsync(url, new StringContent("{}"), token);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.False(first.Headers.ConnectionClose == true);
        var id = await first.Content.ReadAsStringAsync(token);

        // Let the connection sit idle, then reuse it before a FIN could reach the pool.
        await Task.Delay(30, token);
        Volatile.Write(ref delayEof, true);
        stop.Cancel();
        await clock.WaitForActiveTimersAsync();
        using var second = await client.PostAsync(url, new StringContent("{}"), token);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(HttpVersion.Version11, second.Version);
        Assert.True(second.Headers.ConnectionClose);
        Assert.Equal(id, await second.Content.ReadAsStringAsync(token));
        clock.Advance(TimeSpan.FromSeconds(1));
        await run.WaitAsync(token);
    }

    private sealed class DelayedEofStream(Socket socket, Func<bool> delayEof) : NetworkStream(socket, ownsSocket: true)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = await base.ReadAsync(buffer, cancellationToken);
            if (count == 0 && delayEof()) await Task.Delay(15, cancellationToken);
            return count;
        }
    }

    private static async Task<Socket> ConnectAsync(int port, CancellationToken token)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, port, token);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    // Hold a non-idempotent POST after the pool picked its connection but before the
    // buffered HTTP/1.1 headers and body hit the wire, spanning the old listener's FIN.
    private sealed class DelayedPost(TaskCompletionSource started, Task stopped, CancellationToken token) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = 2;
            return true;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            started.SetResult();
            await stopped.WaitAsync(token);
            await stream.WriteAsync("{}"u8.ToArray(), token);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RollingUpgrade_RetiresStickyConnectionsAcrossEndpointCutover(bool http2)
    {
        using var certificate = Certificate("localhost");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        using var stopA = new CancellationTokenSource();
        const int workers = 12;
        var drainDelay = TimeSpan.FromSeconds(3);
        var clockA = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = 0;

        KestrelWebhookServer Pod(string name, TimeProvider clock)
        {
            var server = new KestrelWebhookServer(new()
            {
                Host = "127.0.0.1", Port = 0, Certificate = certificate, EnableHttp2 = http2,
                DrainDelay = drainDelay, TimeProvider = clock
            });
            server.Register("/validate", async context =>
            {
                await context.Request.Body.CopyToAsync(Stream.Null, token);
                if (context.Request.Query.ContainsKey("hold"))
                {
                    if (Interlocked.Increment(ref waiting) == workers) entered.SetResult();
                    await release.Task.WaitAsync(token);
                }
                await context.Response.WriteAsync(name, token);
            });
            return server;
        }

        await using var a = Pod("A", clockA);
        await using var b = Pod("B", TimeProvider.System);
        var runA = a.StartAsync(stopA.Token);
        var runB = b.StartAsync(token);
        await Task.WhenAll(a.Started, b.Started).WaitAsync(token);

        // Only new TCP connections see endpoint changes. Keep a separate HTTP/1.1
        // pool idle so the active workers cannot take its socket before cutover.
        var lagConnections = 0;
        var cutover = false;
        var version = http2 ? HttpVersion.Version20 : HttpVersion.Version11;
        HttpClient CreateClient() => new(new SocketsHttpHandler
        {
            UseProxy = false,
            SslOptions = { RemoteCertificateValidationCallback = static (_, _, _, _) => true },
            ConnectCallback = async (_, cancellationToken) =>
            {
                var port = Volatile.Read(ref cutover) ||
                    (stopA.IsCancellationRequested && Interlocked.Increment(ref lagConnections) % 2 == 0)
                    ? b.BoundPort : a.BoundPort;
                return new NetworkStream(await ConnectAsync(port, cancellationToken), ownsSocket: true);
            }
        })
        {
            BaseAddress = new Uri("https://127.0.0.1:443"),
            DefaultRequestVersion = version, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
        };

        using var client = CreateClient();
        using var idle = http2 ? null : CreateClient();
        if (idle is not null)
        {
            using var first = await idle.PostAsync("/validate", null, token);
            Assert.Equal("A", await first.Content.ReadAsStringAsync(token));
            Assert.False(first.Headers.ConnectionClose == true);
        }

        var postStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var migrated = 0;
        var allMigrated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var servedBWhileDraining = 0;
        var readyForCutover = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task SendLoad(int worker)
        {
            const int holdAt = 9;
            var onB = false;
            var delayed = false;
            for (var i = 0; ; i++)
            {
                var stopped = runA.IsCompleted;
                var afterCutover = Volatile.Read(ref cutover);
                var delay = !http2 && worker == 0 && allMigrated.Task.IsCompleted && !delayed;
                delayed |= delay;
                using HttpContent body = delay ? new DelayedPost(postStarted, runA, token) : new StringContent("{}");
                using var response = await client.PostAsync(i == holdAt ? "/validate?hold" : "/validate", body, token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(version, response.Version);
                var pod = await response.Content.ReadAsStringAsync(token);
                if (i <= holdAt) Assert.Equal("A", pod);
                if (stopped)
                {
                    Assert.Equal("B", pod);
                    return;
                }
                if (pod == "B" && !runA.IsCompleted)
                {
                    if (afterCutover && !onB)
                    {
                        onB = true;
                        if (Interlocked.Increment(ref migrated) == workers) allMigrated.SetResult();
                    }
                    Interlocked.Increment(ref servedBWhileDraining);
                    if (Volatile.Read(ref lagConnections) >= 2 && Volatile.Read(ref servedBWhileDraining) > 0)
                        readyForCutover.TrySetResult();
                }
            }
        }

        var load = Task.WhenAll(Enumerable.Range(0, workers).Select(SendLoad));
        try
        {
            await entered.Task.WaitAsync(token);
            stopA.Cancel();
            release.SetResult();
            await readyForCutover.Task.WaitAsync(drainDelay - TimeSpan.FromSeconds(1), token);
            Volatile.Write(ref cutover, true);
            if (idle is not null)
            {
                // Every new connection now targets B. Only the pooled socket can still reach A.
                using var last = await idle.PostAsync("/validate", null, token);
                Assert.Equal(HttpStatusCode.OK, last.StatusCode);
                Assert.Equal("A", await last.Content.ReadAsStringAsync(token));
                Assert.True(last.Headers.ConnectionClose);
                using var next = await idle.PostAsync("/validate", null, token);
                Assert.Equal(HttpStatusCode.OK, next.StatusCode);
                Assert.Equal("B", await next.Content.ReadAsStringAsync(token));
            }
            // A worker may still be opening a connection to A chosen before cutover.
            // Let each finish a post-cutover request on B before expiring A's drain timer.
            await allMigrated.Task.WaitAsync(token);
            if (!http2) await postStarted.Task.WaitAsync(token);
            await clockA.WaitForActiveTimersAsync();
            Assert.False(runA.IsCompleted);
            clockA.Advance(drainDelay);
            await load.WaitAsync(token);
            await runA;
            Assert.True(lagConnections >= 2);
            Assert.True(servedBWhileDraining > 0);
        }
        finally
        {
            release.TrySetResult();
            await b.DisposeAsync();
            await runB;
        }
    }

    [Fact]
    public async Task RollingUpgrade_DrainsLateAndInflightAdmissionsUnderContinuousHttpsLoad()
    {
        using var certificate = Certificate("localhost");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        using var stopA = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var stopB = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var http = Client();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drainDelay = TimeSpan.FromMilliseconds(300);

        IManager Pod()
        {
            var pod = Ctrl.NewManager(options: new()
            {
                Client = new InMemoryFakeClient(), HealthProbeBindAddress = "127.0.0.1:0",
                WebhookServerOptions = new()
                {
                    Host = "127.0.0.1", Port = 0, Certificate = certificate, DrainDelay = drainDelay
                }
            });
            var handler = new ValidatorWebhookHandler<WidgetV1>(new WidgetValidator());
            pod.WebhookServer.Register("/validate", async context =>
            {
                if (context.Request.Query.ContainsKey("hold"))
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(token);
                }
                await Task.Delay(8, context.RequestAborted);
                await handler.HandleAsync(context);
            });
            pod.AddReadyzCheck("webhook", pod.WebhookServer.StartedChecker());
            pod.AddHealthzCheck("ping", HealthzChecks.Ping);
            return pod;
        }

        async Task Ready(IManager pod)
        {
            var probes = Assert.IsType<HealthzServer>(pod.HealthzServer);
            await probes.Started.WaitAsync(token);
            await pod.WebhookServer.Started.WaitAsync(token);
            Assert.Equal("ok", await http.GetStringAsync(probes.BaseUrl + "/readyz", token));
        }

        async Task Admit(HttpClient client, IManager pod, string query = "")
        {
            const string body = """
                {"apiVersion":"admission.k8s.io/v1","kind":"AdmissionReview","request":{
                  "uid":"rollout","operation":"CREATE","object":{"apiVersion":"apps.example.io/v1",
                  "kind":"Widget","metadata":{"name":"test"},"spec":{"replicas":2}}}}
                """;
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await client.PostAsync(pod.WebhookServer.BaseUrl + "/validate" + query, content, token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var review = KubeJsonSerializer.Deserialize<V1AdmissionReview>(await response.Content.ReadAsStringAsync(token));
            Assert.Equal("rollout", review!.Response!.Uid);
            Assert.True(review.Response.Allowed);
        }

        await using var a = Pod();
        await using var b = Pod();
        var runA = a.StartAsync(stopA.Token);
        await Ready(a);

        var target = a;
        var servedA = 0;
        var servedB = 0;
        var warmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task SendLoad()
        {
            while (!finished.Task.IsCompleted)
            {
                var pod = Volatile.Read(ref target);
                await Admit(http, pod);
                if (pod == a)
                {
                    if (Interlocked.Increment(ref servedA) == 120) warmed.TrySetResult();
                }
                else
                {
                    Interlocked.Increment(ref servedB);
                }
            }
        }

        var load = Task.WhenAll(Enumerable.Range(0, 12).Select(_ => SendLoad()));
        Task? runB = null;
        try
        {
            var first = await Task.WhenAny(warmed.Task, load).WaitAsync(token);
            await first;
            runB = b.StartAsync(stopB.Token);
            await Ready(b);
            var inFlight = Admit(http, a, "?hold");
            await entered.Task.WaitAsync(token);

            stopA.Cancel();
            await AssertNotServing(a.WebhookServer.StartedChecker());
            var probes = a.HealthzServer!.BaseUrl;
            await AssertShutdown(http, probes + "/readyz", token);
            Volatile.Write(ref target, b);
            using var lateClient = Client();
            var late = Admit(lateClient, a);
            await AssertShutdown(http, probes + "/readyz/webhook?exclude=shutdown", token);
            Assert.Equal("ok", await http.GetStringAsync(probes + "/healthz", token));
            Assert.Equal("ok", await http.GetStringAsync(probes + "/healthz/ping", token));
            await late;

            // Keep a request open beyond the point where Kestrel stops accepting new connections.
            // Exercise the default system clock and wait for the actual listener shutdown.
            await Task.Delay(drainDelay, token);
            while (true)
            {
                try
                {
                    using var socket = await ConnectAsync(a.WebhookServer.BoundPort, token);
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
                {
                    break;
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
                {
                    // Linux can reset an in-progress handshake as Kestrel closes the listener.
                    // Probe again until a fresh connection is refused.
                }
                await Task.Delay(10, token);
            }
            Assert.False(runA.IsCompleted);
            Assert.Equal("ok", await http.GetStringAsync(probes + "/healthz", token));
            release.SetResult();
            await inFlight;
            await runA.WaitAsync(token);
            await AssertNotServing(a.WebhookServer.StartedChecker());
            while (Volatile.Read(ref servedB) < 240 && !load.IsCompleted) await Task.Delay(10, token);
        }
        finally
        {
            release.TrySetResult();
            finished.SetResult();
            try
            {
                await load.WaitAsync(token);
            }
            finally
            {
                stopA.Cancel();
                stopB.Cancel();
                await runA.WaitAsync(token);
                if (runB is not null) await runB.WaitAsync(token);
            }
        }

        Assert.True(servedA >= 120);
        Assert.True(servedB >= 240);
    }

    private static async Task AssertShutdown(HttpClient client, string url, CancellationToken token)
    {
        using var response = await client.GetAsync(url, token);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("[-]shutdown failed\nhealthz check failed", await response.Content.ReadAsStringAsync(token));
    }

    private static async Task AssertNotServing(HealthCheck check)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => check(null, CancellationToken.None));
        Assert.Equal("Webhook server is not serving.", error.Message);
    }

    private static HttpClient Client(X509Certificate2? certificate = null, SslProtocols protocols = SslProtocols.None)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            SslOptions =
            {
                RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                EnabledSslProtocols = protocols
            }
        };
        if (certificate is not null) handler.SslOptions.ClientCertificates = [certificate];
        return new HttpClient(handler);
    }

    private static X509Certificate2 Certificate(string name, bool ca = false, X509Certificate2? issuer = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(ca, false, 0, true));
        var now = DateTimeOffset.UtcNow;
        if (issuer is null) return request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));
        using var leaf = request.Create(issuer, now.AddMinutes(-1), now.AddHours(1), RandomNumberGenerator.GetBytes(16));
        return leaf.CopyWithPrivateKey(key);
    }
}
