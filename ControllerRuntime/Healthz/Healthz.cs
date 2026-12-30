using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ControllerRuntime.Manager;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ControllerRuntime.Healthz;

/// <summary>
/// Delegate representing a liveness or readiness probe check. Throw an exception to report unhealthy.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/healthz.Checker.
/// </summary>
public delegate Task HealthCheck(HttpRequest? request, CancellationToken cancellationToken);

/// <summary>
/// Built-in standard health checks.
/// </summary>
public static class HealthzChecks
{
    public static HealthCheck Ping => (_, _) => Task.CompletedTask;
}

/// <summary>
/// HTTP server serving <c>/healthz</c> and <c>/readyz</c> probe endpoints.
/// </summary>
public interface IHealthzServer : ILeaderElectionRunnable
{
    void AddHealthzCheck(string name, HealthCheck check);
    void AddReadyzCheck(string name, HealthCheck check);
    /// <summary>Fail readiness immediately while continuing to serve liveness checks.</summary>
    void BeginShutdown();
    int BoundPort { get; }
    string BaseUrl { get; }
}

/// <summary>
/// ASP.NET Core Kestrel HTTP server exposing <c>/healthz</c>, <c>/readyz</c>,
/// and per-check <c>/healthz/{name}</c> / <c>/readyz/{name}</c> endpoints.
/// </summary>
public sealed class HealthzServer : IHealthzServer, IAsyncDisposable
{
    private readonly string _bindAddress;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, HealthCheck> _healthzChecks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, HealthCheck> _readyzChecks = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource _startedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WebApplication? _app;
    private volatile bool _shuttingDown;

    public bool NeedLeaderElection => false;
    public int BoundPort { get; private set; }
    public string BaseUrl { get; private set; } = string.Empty;
    public Task Started => _startedTcs.Task;

    public HealthzServer(string bindAddress = ":8081", ILogger? logger = null)
    {
        _bindAddress = string.IsNullOrWhiteSpace(bindAddress) ? ":8081" : bindAddress;
        _logger = logger ?? NullLogger.Instance;
    }

    public void AddHealthzCheck(string name, HealthCheck check)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(check);
        if (!_healthzChecks.TryAdd(name, check))
        {
            throw new InvalidOperationException($"Healthz check '{name}' is already registered.");
        }
    }

    public void AddReadyzCheck(string name, HealthCheck check)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(check);
        if (!_readyzChecks.TryAdd(name, check))
        {
            throw new InvalidOperationException($"Readyz check '{name}' is already registered.");
        }
    }

    public void BeginShutdown() => _shuttingDown = true;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var (explicitIp, port) = ParseBindEndpoint(_bindAddress);
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton<Microsoft.Extensions.Hosting.IHostLifetime>(NullHostLifetime.Instance);
            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                if (explicitIp is null)
                {
                    kestrel.ListenAnyIP(port);
                }
                else
                {
                    kestrel.Listen(explicitIp, port);
                }
            });

            var app = builder.Build();

            app.MapGet("/healthz", ctx => ExecuteChecksAsync(ctx, _healthzChecks));
            app.MapGet("/healthz/{name}", ctx => ExecuteSingleCheckAsync(ctx, _healthzChecks));
            app.MapGet("/readyz", ExecuteReadinessAsync);
            app.MapGet("/readyz/{name}", ExecuteReadinessAsync);

            _app = app;
            await app.StartAsync(cancellationToken).ConfigureAwait(false);

            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
            (BoundPort, BaseUrl) = ResolveBoundEndpoint(addresses, "http", explicitIp, port);

            _logger.LogInformation("Health probe server listening on {BaseUrl}", BaseUrl);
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
    }

    private Task ExecuteReadinessAsync(HttpContext ctx)
    {
        if (_shuttingDown) return ReportShutdownAsync(ctx);
        return ctx.Request.RouteValues.ContainsKey("name")
            ? ExecuteSingleCheckAsync(ctx, _readyzChecks)
            : ExecuteChecksAsync(ctx, _readyzChecks);
    }

    private static Task ReportShutdownAsync(HttpContext ctx)
    {
        ctx.Response.ContentType = "text/plain; charset=utf-8";
        ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
        return ctx.Response.WriteAsync("[-]shutdown failed\nhealthz check failed", ctx.RequestAborted);
    }

    private async Task ExecuteChecksAsync(HttpContext ctx, ConcurrentDictionary<string, HealthCheck> checks)
    {
        var verbose = ctx.Request.Query.ContainsKey("verbose");
        var excluded = new HashSet<string>(ctx.Request.Query["exclude"].Select(v => v ?? string.Empty), StringComparer.Ordinal);
        var failed = new List<string>();
        var output = new StringBuilder();

        foreach (var (name, check) in checks.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (excluded.Contains(name))
            {
                continue;
            }

            try
            {
                await check(ctx.Request, ctx.RequestAborted).ConfigureAwait(false);
                if (verbose)
                {
                    output.AppendLine($"[+]{name} ok");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Health check {Check} failed.", name);
                failed.Add(name);
                output.AppendLine($"[-]{name} failed");
            }
        }

        ctx.Response.ContentType = "text/plain; charset=utf-8";
        if (_shuttingDown && checks == _readyzChecks)
        {
            await ReportShutdownAsync(ctx).ConfigureAwait(false);
            return;
        }
        if (failed.Count > 0)
        {
            ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
            output.AppendLine("healthz check failed");
            await ctx.Response.WriteAsync(output.ToString(), ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        ctx.Response.StatusCode = StatusCodes.Status200OK;
        if (verbose)
        {
            output.AppendLine("healthz check passed");
            await ctx.Response.WriteAsync(output.ToString(), ctx.RequestAborted).ConfigureAwait(false);
        }
        else
        {
            await ctx.Response.WriteAsync("ok", ctx.RequestAborted).ConfigureAwait(false);
        }
    }

    private async Task ExecuteSingleCheckAsync(
        HttpContext ctx,
        ConcurrentDictionary<string, HealthCheck> checks)
    {
        var name = ctx.Request.RouteValues["name"]?.ToString() ?? string.Empty;
        if (!checks.TryGetValue(name, out var check))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            await ctx.Response.WriteAsync($"check '{name}' not found", ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        ctx.Response.ContentType = "text/plain; charset=utf-8";
        try
        {
            await check(ctx.Request, ctx.RequestAborted).ConfigureAwait(false);
            if (_shuttingDown && checks == _readyzChecks)
            {
                await ReportShutdownAsync(ctx).ConfigureAwait(false);
                return;
            }
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.WriteAsync("ok", ctx.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
            _logger.LogError(ex, "Health check {Check} failed.", name);
            await ctx.Response.WriteAsync($"[-]{name} failed", ctx.RequestAborted).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Parses a Go-style <c>host:port</c> or <c>:port</c> bind address.
    /// Returns <c>ExplicitIp = null</c> when the host is wildcard/unspecified (<c>""</c>, <c>"0.0.0.0"</c>, <c>"::"</c>, <c>"[::]"</c>)
    /// so callers bind dual-stack via <c>ListenAnyIP</c>.
    /// </summary>
    internal static (IPAddress? ExplicitIp, int Port) ParseBindEndpoint(string bindAddress)
    {
        var trimmed = bindAddress.Trim();
        var lastColon = trimmed.LastIndexOf(':');
        if (lastColon < 0)
        {
            throw new FormatException($"Invalid bind address '{bindAddress}'. Expected 'host:port' or ':port'.");
        }

        var rawHost = trimmed[..lastColon];
        if (rawHost.StartsWith('[') && !rawHost.EndsWith(']'))
        {
            throw new FormatException($"Invalid bracketed IPv6 bind address '{bindAddress}'.");
        }

        var hostPart = rawHost.StartsWith('[') && rawHost.EndsWith(']') ? rawHost[1..^1] : rawHost;
        var portPart = trimmed[(lastColon + 1)..];
        if (!int.TryParse(portPart, out var port) || port < 0 || port > 65535)
        {
            throw new FormatException($"Invalid port in bind address '{bindAddress}'.");
        }

        return (ParseOptionalHostIp(hostPart, bindAddress), port);
    }

    internal static IPAddress? ParseOptionalHostIp(string? host, string originalInput)
    {
        var cleaned = host?.Trim() ?? string.Empty;
        if (cleaned.StartsWith('[') && cleaned.EndsWith(']'))
        {
            cleaned = cleaned[1..^1];
        }

        if (string.IsNullOrEmpty(cleaned) || cleaned is "0.0.0.0" or "::")
        {
            return null;
        }

        if (cleaned is "localhost" or "127.0.0.1")
        {
            return IPAddress.Loopback;
        }

        if (IPAddress.TryParse(cleaned, out var parsed))
        {
            return parsed.Equals(IPAddress.Any) || parsed.Equals(IPAddress.IPv6Any) ? null : parsed;
        }

        throw new FormatException($"Invalid bind address '{originalInput}'.");
    }

    internal static (int Port, string BaseUrl) ResolveBoundEndpoint(
        ICollection<string>? addresses,
        string fallbackScheme,
        IPAddress? explicitIp,
        int configuredPort)
    {
        var boundAddress = addresses?.FirstOrDefault();
        if (!string.IsNullOrEmpty(boundAddress) && Uri.TryCreate(boundAddress, UriKind.Absolute, out var uri))
        {
            var host = uri.Host is "0.0.0.0" or "[::]" or "::" ? "127.0.0.1" : uri.Host;
            return (uri.Port, $"{uri.Scheme}://{host}:{uri.Port}");
        }

        var fallbackHost = explicitIp is null
            ? "127.0.0.1"
            : explicitIp.AddressFamily == AddressFamily.InterNetworkV6
                ? $"[{explicitIp}]"
                : explicitIp.ToString();
        return (configuredPort, $"{fallbackScheme}://{fallbackHost}:{configuredPort}");
    }
}
