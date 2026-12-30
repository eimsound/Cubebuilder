using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using ControllerRuntime.Metrics;
using k8s;
using k8s.Authentication;

namespace ControllerRuntime.Client;

/// <summary>
/// Client-side rate-limiting and retry configuration for <see cref="KubeHttpTransport"/>.
/// By default, relies on Kubernetes API Priority and Fairness like <c>controller-runtime</c>.
/// </summary>
public sealed class KubeTransportOptions
{
    /// <summary>Request encoding. Unset prefers Protobuf for typed Kubernetes resources.
    /// Set to application/cbor to opt in to CBOR, or application/json to force JSON.</summary>
    public string? ContentType { get; set; }

    /// <summary>Explicit Accept header, independent of request and patch encoding.</summary>
    public string? AcceptContentTypes { get; set; }

    /// <summary>Disable automatic Protobuf selection when ContentType is unset.</summary>
    public bool DisableProtobuf { get; set; }

    /// <summary>
    /// Sustained client-side queries per second. Set &lt;= 0 or <see cref="double.PositiveInfinity"/> to disable throttling.
    /// Defaults to -1 (disabled). Set a positive finite value and a positive <see cref="Burst"/> to enable throttling.
    /// </summary>
    public double Qps { get; set; } = -1;

    /// <summary>
    /// Maximum client-side token-bucket burst size. Defaults to 30.
    /// </summary>
    public int Burst { get; set; } = 30;

    /// <summary>
    /// Maximum automatic retries on HTTP 429 or 503 with a Retry-After header or status retry delay. Defaults to 3.
    /// </summary>
    public int MaxThrottleRetries { get; set; } = 3;

    /// <summary>
    /// Optional <see cref="System.TimeProvider"/> used for rate-limit and Retry-After waits.
    /// </summary>
    public TimeProvider? TimeProvider { get; set; }
}

/// <summary>HTTP connection shared by API clients and list/watch caches.</summary>
public sealed class KubeHttpTransport : IDisposable
{
    private readonly HttpClient _client;
    private readonly bool _ownsClient;
    private readonly X509Certificate2? _ownedCertificate;
    private readonly ITokenProvider? _tokenProvider;
    private readonly Lock _certificateLock = new();
    private X509Certificate2? _execCertificate;
    private string? _execCertificatePem;
    private readonly ServiceClientCredentials? _credentials;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _rateLimitGate = new(1, 1);
    private double _tokens;
    private long _lastTokenTimestamp;

    internal RestMedia Media { get; }
    public Uri BaseUri { get; }
    /// <summary>The underlying connection. Ownership remains with the transport or its caller.</summary>
    public HttpClient HttpClient => _client;
    /// <summary>HTTP timeout per attempt, including the body for non-watch requests.</summary>
    public TimeSpan RequestTimeout => _client.Timeout;
    public double Qps { get; }
    public int Burst { get; }
    public int MaxThrottleRetries { get; }
    internal TimeProvider TimeProvider => _timeProvider;

    /// <summary>Creates a connection. A supplied client certificate remains owned by the caller.</summary>
    public KubeHttpTransport(
        KubernetesClientConfiguration config,
        X509Certificate2? clientCertificate = null,
        KubeTransportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        (Qps, Burst, MaxThrottleRetries, _timeProvider) = ValidateOptions(options);
        Media = new RestMedia(options);
        _tokens = Burst;
        _lastTokenTimestamp = _timeProvider.GetTimestamp();
        BaseUri = new Uri(config.Host, UriKind.Absolute);
        _tokenProvider = config.TokenProvider;

        var handler = new SocketsHttpHandler { UseCookies = false };
        try
        {
            if (!string.IsNullOrWhiteSpace(config.TlsServerName))
                handler.SslOptions.TargetHost = config.TlsServerName;
            if (config.SkipTlsVerify)
            {
                handler.SslOptions.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
            }
            else if (config.SslCaCerts is { Count: > 0 } roots)
            {
                var policy = new X509ChainPolicy
                {
                    TrustMode = X509ChainTrustMode.CustomRootTrust,
                    RevocationMode = X509RevocationMode.NoCheck
                };
                policy.CustomTrustStore.AddRange(roots);
                handler.SslOptions.CertificateChainPolicy = policy;
            }

            if (clientCertificate is null)
            {
                _ownedCertificate = LoadClientCertificate(config);
                clientCertificate = _ownedCertificate;
            }

            if (clientCertificate is not null)
            {
                if (!clientCertificate.HasPrivateKey)
                {
                    throw new ArgumentException("The client certificate must include a private key.", nameof(clientCertificate));
                }
                handler.SslOptions.ClientCertificates = [clientCertificate];
            }

            if (_tokenProvider is ExecCredentialProvider)
            {
                // A refreshed client identity must not reuse a previous TLS session.
                handler.PooledConnectionLifetime = TimeSpan.Zero;
                handler.SslOptions.LocalCertificateSelectionCallback = (_, _, _, _, _) =>
                {
                    lock (_certificateLock) return _execCertificate!;
                };
            }

            config.FirstMessageHandlerSetup?.Invoke(handler);
            _client = new HttpClient(handler) { BaseAddress = BaseUri, Timeout = config.HttpClientTimeout };
            _ownsClient = true;
            var headers = _client.DefaultRequestHeaders;
            if (!string.IsNullOrEmpty(config.UserAgent))
            {
                headers.UserAgent.ParseAdd(config.UserAgent);
            }
            if (!string.IsNullOrEmpty(config.TlsServerName))
            {
                headers.Host = config.TlsServerName;
            }
            if (!string.IsNullOrEmpty(config.AccessToken))
            {
                headers.Authorization = new AuthenticationHeaderValue("Bearer", config.AccessToken);
            }
            else if (!string.IsNullOrEmpty(config.Username))
            {
                var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{config.Username}:{config.Password}"));
                headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            }
        }
        catch
        {
            handler.Dispose();
            _ownedCertificate?.Dispose();
            throw;
        }
    }

    /// <summary>Wraps an existing connection without taking ownership of the HTTP client.</summary>
    public KubeHttpTransport(HttpClient client, Uri baseUri, KubeTransportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(baseUri);
        (Qps, Burst, MaxThrottleRetries, _timeProvider) = ValidateOptions(options);
        Media = new RestMedia(options);
        _tokens = Burst;
        _lastTokenTimestamp = _timeProvider.GetTimestamp();
        _client = client;
        BaseUri = baseUri;
    }

    internal KubeHttpTransport(IKubernetes kubernetes, KubeTransportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(kubernetes);
        if (kubernetes is not Kubernetes concrete)
        {
            throw new NotSupportedException("Supply a k8s.Kubernetes instance or an HttpClient and base URI.");
        }

        (Qps, Burst, MaxThrottleRetries, _timeProvider) = ValidateOptions(options);
        Media = new RestMedia(options);
        _tokens = Burst;
        _lastTokenTimestamp = _timeProvider.GetTimestamp();
        _client = concrete.HttpClient;
        BaseUri = concrete.BaseUri ?? throw new InvalidOperationException("Kubernetes client BaseUri is not configured.");
        _credentials = concrete.Credentials;
    }

    private static (double Qps, int Burst, int MaxThrottleRetries, TimeProvider TimeProvider) ValidateOptions(KubeTransportOptions? options)
    {
        var opts = options ?? new KubeTransportOptions();
        if (double.IsNaN(opts.Qps))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "KubeTransportOptions.Qps cannot be NaN.");
        }

        if (opts.Qps > 0 && !double.IsPositiveInfinity(opts.Qps) && opts.Burst < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "KubeTransportOptions.Burst must be at least 1 when QPS throttling is enabled.");
        }

        if (opts.MaxThrottleRetries < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "KubeTransportOptions.MaxThrottleRetries must be non-negative.");
        }

        return (opts.Qps, opts.Burst, opts.MaxThrottleRetries, opts.TimeProvider ?? TimeProvider.System);
    }

    private async ValueTask WaitForRateLimitAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Qps <= 0 || double.IsPositiveInfinity(Qps))
        {
            return;
        }

        await _rateLimitGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (true)
            {
                var now = _timeProvider.GetTimestamp();
                var elapsedSeconds = _timeProvider.GetElapsedTime(_lastTokenTimestamp, now).TotalSeconds;
                if (elapsedSeconds > 0)
                {
                    _tokens = Math.Min(Burst, _tokens + (elapsedSeconds * Qps));
                    _lastTokenTimestamp = now;
                }

                if (_tokens + 1e-12 >= 1.0)
                {
                    _tokens = Math.Max(0.0, _tokens - 1.0);
                    return;
                }

                var deficit = 1.0 - _tokens;
                // Task.Delay truncates fractional milliseconds, so a shorter wait would spin synchronously.
                var waitMs = Math.Ceiling((deficit / Qps) * 1000);
                var waitDuration = TimeSpan.FromMilliseconds(Math.Clamp(waitMs, 1, int.MaxValue - 1));
                await Task.Delay(waitDuration, _timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _rateLimitGate.Release();
        }
    }

    internal readonly record struct Response(HttpResponseMessage Message, long Started, TimeSpan RequestTimeout)
    {
        // ResponseHeadersRead stops HttpClient's timer at the headers. Use the remaining
        // dispatch budget for the body, excluding throttling, credentials and retry delays.
        public async Task<T> ReadBodyAsync<T>(
            Func<HttpContent, CancellationToken, Task<T>> read, CancellationToken cancellationToken)
        {
            using var deadline = RequestTimeout == Timeout.InfiniteTimeSpan
                ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (deadline is not null)
            {
                var remaining = RequestTimeout - Stopwatch.GetElapsedTime(Started);
                if (remaining <= TimeSpan.Zero)
                    deadline.Cancel();
                else
                    deadline.CancelAfter(remaining);
            }

            var token = deadline?.Token ?? cancellationToken;
            try
            {
                token.ThrowIfCancellationRequested();
                // Bound even reads that ignore cancellation. The owner disposes the
                // response on exit, closing the stream and interrupting pending I/O.
                return await read(Message.Content, token).WaitAsync(token).ConfigureAwait(false);
            }
            catch (Exception ex) when (token.IsCancellationRequested &&
                ex is OperationCanceledException or HttpRequestException or IOException or ObjectDisposedException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var message = $"The request exceeded the configured HttpClient.Timeout of {RequestTimeout.TotalSeconds} seconds.";
                throw new TaskCanceledException(message, new TimeoutException(message, ex), token);
            }
        }
    }

    internal async Task<Response> SendAsync(
        HttpRequestMessage request, HttpCompletionOption completionOption, CancellationToken cancellationToken)
    {
        await WaitForRateLimitAsync(cancellationToken).ConfigureAwait(false);
        var plugin = _tokenProvider as ExecCredentialProvider;
        ExecCredentialStatus? credential = null;
        if (plugin is not null)
        {
            credential = await plugin.GetAsync(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(credential.Token))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.Token);
            lock (_certificateLock)
            {
                if (_execCertificatePem != credential.ClientCertificateData)
                {
                    var certificate = credential.ClientCertificateData is null ? null :
                        LoadPem(credential.ClientCertificateData, credential.ClientKeyData!, X509KeyStorageFlags.DefaultKeySet);
                    _execCertificate?.Dispose();
                    _execCertificate = certificate;
                    _execCertificatePem = credential.ClientCertificateData;
                }
            }
        }
        else if (_tokenProvider is not null)
        {
            request.Headers.Authorization = await _tokenProvider.GetAuthenticationHeaderAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (_credentials is not null)
        {
            await _credentials.ProcessHttpRequestAsync(request, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var host = request.RequestUri is { Authority.Length: > 0 } uri ? uri.Authority : "none";
        var method = request.Method.Method;
        var started = Stopwatch.GetTimestamp();
        HttpResponseMessage message;
        try
        {
            message = await _client.SendAsync(request, completionOption, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            ControllerMetrics.RecordRestClientRequest("<error>", method, host);
            throw;
        }

        ControllerMetrics.RecordRestClientRequest(
            ((int)message.StatusCode).ToString(CultureInfo.InvariantCulture), method, host);
        // Refresh on the next request, without replaying a potentially non-idempotent write.
        if (message.StatusCode == System.Net.HttpStatusCode.Unauthorized && credential is not null)
            plugin?.Invalidate(credential);
        return new Response(message, started, RequestTimeout);
    }

    private static X509Certificate2? LoadClientCertificate(KubernetesClientConfiguration config)
    {
        var certificate = !string.IsNullOrWhiteSpace(config.ClientCertificateData)
            ? Convert.FromBase64String(config.ClientCertificateData)
            : !string.IsNullOrWhiteSpace(config.ClientCertificateFilePath)
                ? File.ReadAllBytes(config.ClientCertificateFilePath) : null;
        var key = !string.IsNullOrWhiteSpace(config.ClientCertificateKeyData)
            ? Encoding.UTF8.GetString(Convert.FromBase64String(config.ClientCertificateKeyData))
            : !string.IsNullOrWhiteSpace(config.ClientKeyFilePath) ? File.ReadAllText(config.ClientKeyFilePath) : null;
        if (certificate is null)
        {
            if (key is not null)
            {
                throw new InvalidOperationException("A client private key requires a client certificate.");
            }
            return null;
        }

        var flags = config.ClientCertificateKeyStoreFlags ?? X509KeyStorageFlags.DefaultKeySet;
        if (key is null && certificate.AsSpan().IndexOf("-----BEGIN CERTIFICATE-----"u8) < 0)
        {
            return X509CertificateLoader.LoadPkcs12(certificate, null, flags);
        }

        var pem = Encoding.UTF8.GetString(certificate).TrimStart('\uFEFF');
        return LoadPem(pem, key ?? pem, flags);
    }

    private static X509Certificate2 LoadPem(string pem, string key, X509KeyStorageFlags flags)
    {
        var cert = X509Certificate2.CreateFromPem(pem, key);
        if (!OperatingSystem.IsWindows())
        {
            return cert;
        }

        // SChannel needs a key imported into the configured Windows key store.
        using (cert)
        {
            var pkcs12 = cert.Export(X509ContentType.Pkcs12);
            try
            {
                return X509CertificateLoader.LoadPkcs12(pkcs12, null, flags);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pkcs12);
            }
        }
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _client.Dispose();
            _execCertificate?.Dispose();
            _ownedCertificate?.Dispose();
        }
    }
}
