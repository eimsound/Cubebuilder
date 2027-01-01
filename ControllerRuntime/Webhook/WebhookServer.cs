using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ControllerRuntime.Healthz;
using ControllerRuntime.Manager;
using ControllerRuntime.Metrics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ControllerRuntime.Webhook;

/// <summary>
/// Configuration options for <see cref="KestrelWebhookServer"/>.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/webhook.Options.
/// </summary>
public sealed class WebhookServerOptions
{
    public string Host { get; set; } = "0.0.0.0";
    public int Port { get; set; } = 9443;
    public string CertDir { get; set; } = Path.Combine(Path.GetTempPath(), "k8s-webhook-server", "serving-certs");
    public string CertName { get; set; } = "tls.crt";
    public string KeyName { get; set; } = "tls.key";
    public bool EnableTls { get; set; } = true;
    public bool EnableHttp2 { get; set; } = false;
    public X509Certificate2? Certificate { get; set; }

    /// <summary>PEM trust bundle relative to CertDir. When set, HTTPS requires a trusted client certificate.</summary>
    public string? ClientCAName { get; set; }

    /// <summary>Customize Kestrel HTTPS after the server certificate and client authentication defaults are set.</summary>
    public Action<HttpsConnectionAdapterOptions>? ConfigureHttps { get; set; }

    /// <summary>Time allowed for in-flight requests to finish after the listener stops accepting connections.</summary>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Keep accepting requests for this long after readiness fails, within the manager's shutdown budget.</summary>
    public TimeSpan DrainDelay { get; set; } = TimeSpan.Zero;

    /// <summary>Optional <see cref="System.TimeProvider"/> used for drain-delay waits.</summary>
    public TimeProvider? TimeProvider { get; set; }
}

/// <summary>
/// HTTP(S) server hosting Kubernetes admission and conversion webhooks.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/webhook.Server.
/// </summary>
public interface IWebhookServer : ILeaderElectionRunnable
{
    void Register(string path, IWebhookHandler handler);
    void Register(string path, RequestDelegate handler);
    bool IsRegistered(string path);
    int BoundPort { get; }
    string BaseUrl { get; }
    bool HasHandlers { get; }
    Task Started => Task.CompletedTask;

    /// <summary>
    /// Checks the listener even when no handlers are registered. Managers only start servers with handlers,
    /// so register this readiness check after webhook setup and only when <see cref="HasHandlers"/> is true.
    /// </summary>
    HealthCheck StartedChecker();
}

/// <summary>
/// ASP.NET Core Kestrel-based <see cref="IWebhookServer"/> supporting hot-reloaded TLS via <see cref="CertWatcher"/>
/// or plain HTTP for local testing.
/// </summary>
public sealed class KestrelWebhookServer : IWebhookServer, IAsyncDisposable
{
    private readonly WebhookServerOptions _options;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, RequestDelegate> _routes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<IConnectionLifetimeNotificationFeature, byte> _connections = new();
    private readonly TaskCompletionSource _startedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _disposeCts = new();
    private const int NotStarted = 0, StartCalled = 1, DisposeCalled = 2;
    private int _lifecycle;
    private IPAddress _probeAddress = IPAddress.Loopback;

    public bool NeedLeaderElection => false;
    public int BoundPort { get; private set; }
    public string BaseUrl { get; private set; } = string.Empty;
    public bool HasHandlers => !_routes.IsEmpty;
    public Task Started => _startedTcs.Task;

    public KestrelWebhookServer(WebhookServerOptions? options = null, ILoggerFactory? loggerFactory = null)
    {
        _options = options ?? new WebhookServerOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.ShutdownTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.DrainDelay, TimeSpan.Zero);
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _logger = _loggerFactory.CreateLogger<KestrelWebhookServer>();
    }

    public void Register(string path, IWebhookHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Register(path, handler.HandleAsync);
    }

    public void Register(string path, RequestDelegate handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(handler);

        var normalized = NormalizePath(path);
        if (!_routes.TryAdd(normalized, handler))
        {
            throw new InvalidOperationException($"A webhook handler is already registered at path '{normalized}'.");
        }
    }

    public bool IsRegistered(string path) => _routes.ContainsKey(NormalizePath(path));

    /// <summary>
    /// Probe the bound endpoint like controller-runtime. TLS probes skip server identity validation
    /// and send no client certificate. A TLS policy that rejects the handshake will fail the probe.
    /// </summary>
    public HealthCheck StartedChecker() => async (_, cancellationToken) =>
    {
        if (_options.Port < 0) return;
        EnsureServing();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var client = new TcpClient(_probeAddress.AddressFamily);
        await client.ConnectAsync(_probeAddress, BoundPort, timeout.Token).ConfigureAwait(false);
        if (_options.EnableTls)
        {
            using var stream = new SslStream(client.GetStream());
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = _probeAddress.ToString(),
                RemoteCertificateValidationCallback = static (_, _, _, _) => true
            }, timeout.Token).ConfigureAwait(false);
        }
        EnsureServing();
    };

    private void EnsureServing()
    {
        if (!Started.IsCompletedSuccessfully || _stopping.Task.IsCompleted)
            throw new InvalidOperationException("Webhook server is not serving.");
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _lifecycle, StartCalled, NotStarted) != NotStarted)
            throw new InvalidOperationException("Webhook server has already started or been disposed.");

        using var stopping = cancellationToken.Register(() => _stopping.TrySetResult());
        using var watcherCts = new CancellationTokenSource();
        var roots = new X509Certificate2Collection();
        CertWatcher? watcher = null;
        Task? watcherTask = null;
        WebApplication? app = null;
        try
        {
            if (_options.Port < 0)
            {
                _startedTcs.TrySetResult();
                return;
            }

            if (_options.EnableTls && !string.IsNullOrEmpty(_options.ClientCAName))
            {
                LoadClientRoots(roots, Path.Combine(_options.CertDir, _options.ClientCAName));
            }

            var explicitIp = HealthzServer.ParseOptionalHostIp(_options.Host, _options.Host);
            if (_options.EnableTls && _options.Certificate is null)
            {
                var certPath = Path.Combine(_options.CertDir, _options.CertName);
                var keyPath = Path.Combine(_options.CertDir, _options.KeyName);
                watcher = new CertWatcher(certPath, keyPath, _loggerFactory.CreateLogger<CertWatcher>());
                watcher.Reload();
                watcherTask = watcher.StartAsync(watcherCts.Token);
                if (watcherTask.IsCompleted) await watcherTask.ConfigureAwait(false);
            }

            app = BuildApplication(explicitIp, watcher, roots);
            await app.StartAsync(cancellationToken).ConfigureAwait(false);

            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
            (BoundPort, BaseUrl) = HealthzServer.ResolveBoundEndpoint(
                addresses,
                _options.EnableTls ? "https" : "http",
                explicitIp,
                _options.Port);

            _probeAddress = explicitIp ?? IPAddress.Loopback;
            _logger.LogInformation("Webhook server listening on {BaseUrl}", BaseUrl);
            _startedTcs.TrySetResult();

            if (watcherTask is not null &&
                await Task.WhenAny(_stopping.Task, watcherTask).ConfigureAwait(false) == watcherTask)
            {
                await watcherTask.ConfigureAwait(false);
                throw new InvalidOperationException("Webhook certificate watcher stopped unexpectedly.");
            }

            await _stopping.Task.ConfigureAwait(false);
            await DrainAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _disposeCts.IsCancellationRequested)
        {
            _startedTcs.TrySetCanceled(cancellationToken);
        }
        catch (Exception ex)
        {
            _startedTcs.TrySetException(ex);
            throw;
        }
        finally
        {
            _stopping.TrySetResult();
            try
            {
                if (app is not null)
                {
                    await StopAsync(app).ConfigureAwait(false);
                }
            }
            finally
            {
                await watcherCts.CancelAsync().ConfigureAwait(false);
                if (watcherTask is not null)
                {
                    // Fatal errors before shutdown propagate above. Late errors during teardown are benign.
                    await watcherTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
                watcher?.Dispose();
                foreach (var root in roots) root.Dispose();
                _stopped.TrySetResult();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        // Only the first disposer owns the cancellation source. StartAsync signals
        // _stopped after its last use of the token, unless disposal prevented startup.
        var previous = Interlocked.Exchange(ref _lifecycle, DisposeCalled);
        if (previous == DisposeCalled)
        {
            await _stopped.Task.ConfigureAwait(false);
            return;
        }

        if (previous == NotStarted)
        {
            _stopped.TrySetResult();
        }
        else
        {
            _stopping.TrySetResult();
            await _disposeCts.CancelAsync().ConfigureAwait(false);
            await _stopped.Task.ConfigureAwait(false);
        }
        _disposeCts.Dispose();
    }

    private async Task StopAsync(WebApplication app)
    {
        await using var lifetime = app.ConfigureAwait(false);
        try
        {
            await app.StopAsync(_disposeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!_disposeCts.IsCancellationRequested)
                _logger.LogWarning("Webhook shutdown exceeded {Timeout}.", _options.ShutdownTimeout);
        }
    }

    private WebApplication BuildApplication(IPAddress? explicitIp, CertWatcher? watcher, X509Certificate2Collection roots)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<Microsoft.Extensions.Hosting.IHostLifetime>(NullHostLifetime.Instance);

        // Host.StopAsync applies this timeout to Kestrel, including values above the host default.
        builder.Services.Configure<Microsoft.Extensions.Hosting.HostOptions>(o => o.ShutdownTimeout = _options.ShutdownTimeout);
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            void ConfigureListen(ListenOptions listenOptions)
            {
                listenOptions.Protocols = _options.EnableTls && !_options.EnableHttp2
                    ? HttpProtocols.Http1
                    : HttpProtocols.Http1AndHttp2;

                if (_options.EnableTls)
                {
                    listenOptions.UseHttps(httpsOptions =>
                    {
                        if (_options.Certificate is not null)
                        {
                            httpsOptions.ServerCertificate = _options.Certificate;
                        }
                        else if (watcher is not null)
                        {
                            httpsOptions.ServerCertificateSelector = (_, _) => watcher.GetCertificate();
                        }

                        if (roots.Count > 0)
                        {
                            httpsOptions.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                            httpsOptions.ClientCertificateValidation = (cert, chain, _) => ValidateClient(cert, chain, roots);
                        }
                        _options.ConfigureHttps?.Invoke(httpsOptions);
                    });
                }
            }

            if (explicitIp is null)
            {
                kestrel.ListenAnyIP(_options.Port, ConfigureListen);
            }
            else
            {
                kestrel.Listen(explicitIp, _options.Port, ConfigureListen);
            }
        });

        var app = builder.Build();
        app.Run(ServeAsync);
        return app;
    }

    private async Task DrainAsync()
    {
        // HTTP/2 can signal GOAWAY without interrupting active streams.
        foreach (var connection in _connections.Keys) connection.RequestClose();
        await Task.Delay(_options.DrainDelay, _options.TimeProvider ?? TimeProvider.System, _disposeCts.Token).ConfigureAwait(false);
    }

    private void TrackHttp2Connection(HttpContext context)
    {
        var connection = context.Features.GetRequiredFeature<IConnectionLifetimeNotificationFeature>();
        if (_connections.TryAdd(connection, 0))
        {
            var closed = context.Features.GetRequiredFeature<IConnectionLifetimeFeature>().ConnectionClosed;
            closed.UnsafeRegister(RemoveConnection, connection);
        }

        // Check after registration to cover requests racing the shutdown sweep.
        if (_stopping.Task.IsCompleted) connection.RequestClose();
    }

    private void RemoveConnection(object? state) =>
        _connections.TryRemove((IConnectionLifetimeNotificationFeature)state!, out _);

    private async Task ServeAsync(HttpContext context)
    {
        if (HttpProtocol.IsHttp2(context.Request.Protocol))
        {
            TrackHttp2Connection(context);
        }
        else if (_stopping.Task.IsCompleted)
        {
            // Retire HTTP/1.x with the response. An idle FIN can race a pooled POST.
            context.Features.Get<IConnectionLifetimeNotificationFeature>()?.RequestClose();
        }
        else
        {
            context.Response.OnStarting(() =>
            {
                if (_stopping.Task.IsCompleted)
                    context.Features.Get<IConnectionLifetimeNotificationFeature>()?.RequestClose();
                return Task.CompletedTask;
            });
        }

        var reqPath = NormalizePath(context.Request.Path.Value ?? "/");
        if (_routes.TryGetValue(reqPath, out var handler))
        {
            var startTs = Stopwatch.GetTimestamp();
            var statusCode = StatusCodes.Status200OK;
            ControllerMetrics.RecordWebhookRequestsInFlightDelta(reqPath, 1);
            try
            {
                await handler(context).ConfigureAwait(false);
                statusCode = context.Response.StatusCode;
            }
            catch
            {
                statusCode = context.Response.StatusCode >= 400
                    ? context.Response.StatusCode
                    : StatusCodes.Status500InternalServerError;
                throw;
            }
            finally
            {
                ControllerMetrics.RecordWebhookRequestsInFlightDelta(reqPath, -1);
                var elapsedSeconds = Stopwatch.GetElapsedTime(startTs).TotalSeconds;
                ControllerMetrics.RecordWebhookRequest(
                    reqPath,
                    statusCode.ToString(CultureInfo.InvariantCulture),
                    elapsedSeconds);
            }

            return;
        }

        context.Response.StatusCode = StatusCodes.Status404NotFound;
        await context.Response.WriteAsync($"No webhook registered for path '{reqPath}'.", context.RequestAborted).ConfigureAwait(false);
    }

    private static void LoadClientRoots(X509Certificate2Collection roots, string path)
    {
        try
        {
            roots.ImportFromPem(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            throw new InvalidOperationException($"Failed to load webhook client CA certificates from '{path}'.", ex);
        }
        if (roots.Count == 0)
            throw new InvalidOperationException($"No PEM client CA certificates found in '{path}'.");
    }

    private static bool ValidateClient(X509Certificate2 certificate, X509Chain? peerChain, X509Certificate2Collection roots)
    {
        using var chain = new X509Chain();
        var policy = chain.ChainPolicy;
        policy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        policy.CustomTrustStore.AddRange(roots);
        policy.RevocationMode = X509RevocationMode.NoCheck;
        policy.DisableCertificateDownloads = true;
        policy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.2")); // id-kp-clientAuth
        if (peerChain is not null)
            policy.ExtraStore.AddRange(peerChain.ChainPolicy.ExtraStore);
        return chain.Build(certificate);
    }

    private static string NormalizePath(string path)
    {
        var trimmed = path.Trim();
        if (!trimmed.StartsWith('/'))
        {
            trimmed = "/" + trimmed;
        }

        if (trimmed.Length > 1 && trimmed.EndsWith('/'))
        {
            trimmed = trimmed.TrimEnd('/');
        }

        return trimmed;
    }
}
