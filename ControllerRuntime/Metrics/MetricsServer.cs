using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ControllerRuntime.Healthz;
using ControllerRuntime.Manager;
using ControllerRuntime.Webhook;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ControllerRuntime.Metrics;

/// <summary>
/// Configuration options for <see cref="MetricsServer"/>, including optional HTTPS/TLS serving
/// with hot-reloaded certificates via <see cref="CertWatcher"/>.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/metrics/server.Options.
/// </summary>
public sealed class MetricsServerOptions
{
    public string BindAddress { get; set; } = ":8080";
    public bool SecureServing { get; set; }
    public string? CertDir { get; set; }
    public string CertName { get; set; } = "tls.crt";
    public string KeyName { get; set; } = "tls.key";
    public string? CertPath { get; set; }
    public string? KeyPath { get; set; }
    public X509Certificate2? Certificate { get; set; }
    public bool EnableHttp2 { get; set; } = false;
    public Func<HttpContext, Func<Task>, Task>? Filter { get; set; }
    public bool EnableAuthenticationAndAuthorization { get; set; }
    public MetricsRegistry? Registry { get; set; }
}

/// <summary>
/// ASP.NET Core Kestrel HTTP(S) server exposing Prometheus metrics on <c>/metrics</c>.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/metrics/server.
/// </summary>
public sealed class MetricsServer : ILeaderElectionRunnable, IAsyncDisposable
{
    private readonly MetricsServerOptions _options;
    private readonly MetricsRegistry _registry;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;
    private readonly TaskCompletionSource _startedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WebApplication? _app;
    private X509Certificate2? _generated;
    private CertWatcher? _certWatcher;
    private Task? _certWatcherTask;
    private CancellationTokenSource? _certWatcherCts;

    public bool NeedLeaderElection => false;
    public int BoundPort { get; private set; }
    public string BaseUrl { get; private set; } = string.Empty;
    public Task Started => _startedTcs.Task;

    public MetricsServer(
        string bindAddress = ":8080",
        MetricsRegistry? registry = null,
        ILogger? logger = null)
    {
        _options = new MetricsServerOptions
        {
            BindAddress = string.IsNullOrWhiteSpace(bindAddress) ? ":8080" : bindAddress,
            Registry = registry
        };
        _registry = registry ?? MetricsRegistry.Default;
        _loggerFactory = NullLoggerFactory.Instance;
        _logger = logger ?? NullLogger.Instance;
    }

    public MetricsServer(MetricsServerOptions options, ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _registry = options.Registry ?? MetricsRegistry.Default;
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _logger = _loggerFactory.CreateLogger<MetricsServer>();
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var useTls = _options.SecureServing ||
                     _options.Certificate is not null ||
                     !string.IsNullOrWhiteSpace(_options.CertDir) ||
                     !string.IsNullOrWhiteSpace(_options.CertPath) || !string.IsNullOrWhiteSpace(_options.KeyPath);

        try
        {
            if (_options.EnableAuthenticationAndAuthorization && _options.Filter is null)
                throw new InvalidOperationException("Authenticated metrics require a Manager or an explicit metrics filter.");
            if (useTls && _options.Certificate is null)
            {
                var defaultDirectory = string.IsNullOrWhiteSpace(_options.CertDir);
                var directory = defaultDirectory ? Path.Combine(Path.GetTempPath(), "k8s-metrics-server", "serving-certs") : _options.CertDir!;
                var cert = _options.CertPath ?? Path.Combine(directory, _options.CertName);
                var key = _options.KeyPath ?? Path.Combine(directory, _options.KeyName);
                if (File.Exists(cert) && File.Exists(key))
                {
                    _certWatcher = new CertWatcher(cert, key, _loggerFactory.CreateLogger<CertWatcher>());
                    _certWatcher.Reload();
                    _certWatcherCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    _certWatcherTask = _certWatcher.StartAsync(_certWatcherCts.Token);
                }
                else if (_options.CertPath is not null || _options.KeyPath is not null)
                {
                    throw new FileNotFoundException("Metrics TLS certificate or key missing.", File.Exists(cert) ? key : cert);
                }
                else
                {
                    _logger.LogWarning("Metrics TLS certificate or key not found in '{CertDir}'; falling back to an ephemeral self-signed certificate.", directory);
                    _generated = GenerateCertificate();
                }
            }

            var bindAddress = string.IsNullOrWhiteSpace(_options.BindAddress) ? ":8080" : _options.BindAddress;
            var (explicitIp, port) = HealthzServer.ParseBindEndpoint(bindAddress);
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton<Microsoft.Extensions.Hosting.IHostLifetime>(NullHostLifetime.Instance);
            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                void ConfigureListen(ListenOptions listenOptions)
                {
                    listenOptions.Protocols = useTls && !_options.EnableHttp2
                        ? HttpProtocols.Http1
                        : HttpProtocols.Http1AndHttp2;

                    if (useTls)
                    {
                        listenOptions.UseHttps(httpsOptions =>
                        {
                            if ((_options.Certificate ?? _generated) is { } certificate)
                            {
                                httpsOptions.ServerCertificate = certificate;
                            }
                            else if (_certWatcher is not null)
                            {
                                httpsOptions.ServerCertificateSelector = (_, _) => _certWatcher?.GetCertificate();
                            }
                        });
                    }
                }

                if (explicitIp is null)
                {
                    kestrel.ListenAnyIP(port, ConfigureListen);
                }
                else
                {
                    kestrel.Listen(explicitIp, port, ConfigureListen);
                }
            });

            var app = builder.Build();
            if (_options.Filter is not null) app.Use(_options.Filter);
            app.MapGet("/metrics", async ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                ctx.Response.ContentType = "text/plain; version=0.0.4; charset=utf-8";
                var payload = _registry.ScrapePrometheusText();
                await ctx.Response.WriteAsync(payload, ctx.RequestAborted).ConfigureAwait(false);
            });

            _app = app;
            await app.StartAsync(cancellationToken).ConfigureAwait(false);

            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
            (BoundPort, BaseUrl) = HealthzServer.ResolveBoundEndpoint(addresses, useTls ? "https" : "http", explicitIp, port);

            _logger.LogInformation("Metrics server listening on {BaseUrl}/metrics", BaseUrl);
            _startedTcs.TrySetResult();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _startedTcs.TrySetCanceled(cancellationToken);
            await StopInternalAsync().ConfigureAwait(false);
            return;
        }
        catch (Exception ex)
        {
            _startedTcs.TrySetException(ex);
            await StopInternalAsync().ConfigureAwait(false);
            throw;
        }

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            await StopInternalAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopInternalAsync().ConfigureAwait(false);
    }

    private async Task StopInternalAsync()
    {
        var watcherCts = Interlocked.Exchange(ref _certWatcherCts, null);
        var watcherTask = Interlocked.Exchange(ref _certWatcherTask, null);
        if (watcherCts is not null)
        {
            try
            {
                await watcherCts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }

            if (watcherTask is not null)
            {
                try
                {
                    await watcherTask.ConfigureAwait(false);
                }
                catch
                {
                }
            }

            watcherCts.Dispose();
        }

        var app = Interlocked.Exchange(ref _app, null);
        if (app is not null)
        {
            try
            {
                using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await app.StopAsync(stopCts.Token).ConfigureAwait(false);
            }
            catch
            {
            }

            await app.DisposeAsync().ConfigureAwait(false);
        }

        var watcher = Interlocked.Exchange(ref _certWatcher, null);
        watcher?.Dispose();
        Interlocked.Exchange(ref _generated, null)?.Dispose();
    }

    private static X509Certificate2 GenerateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        var now = DateTimeOffset.UtcNow;
        var cert = request.CreateSelfSigned(now.AddMinutes(-1), now.AddYears(1));
        if (!OperatingSystem.IsWindows()) return cert;
        using (cert)
        {
            var bundle = cert.Export(X509ContentType.Pkcs12);
            try { return X509CertificateLoader.LoadPkcs12(bundle, null); }
            finally { CryptographicOperations.ZeroMemory(bundle); }
        }
    }
}
