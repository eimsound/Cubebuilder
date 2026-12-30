using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ControllerRuntime.Client;
using k8s;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ControllerRuntime.EnvTest;

/// <summary>
/// Configuration for <see cref="EnvTestEnvironment"/>.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/envtest.Environment.
/// </summary>
public sealed class EnvTestOptions
{
    public string? BinaryAssetsDirectory { get; set; }
    public IList<string> CrdDirectoryPaths { get; set; } = [];
    public bool ErrorIfCrdPathMissing { get; set; } = true;
    public TimeSpan ControlPlaneStartTimeout { get; set; } = TimeSpan.FromSeconds(60);
    public TimeSpan ControlPlaneStopTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public bool AttachControlPlaneOutput { get; set; }
    public IDictionary<string, string> ApiServerExtraArgs { get; set; } = new Dictionary<string, string>();
    public ILogger? Logger { get; set; }
}

/// <summary>
/// Manages a local Kubernetes control plane (<c>etcd</c> + <c>kube-apiserver</c>) from <c>KUBEBUILDER_ASSETS</c>
/// for real integration testing of controllers and CRDs without a full cluster.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/envtest.Environment.
/// </summary>
public sealed class EnvTestEnvironment : IAsyncDisposable
{
    private readonly SemaphoreSlim _lifecycle = new(1);
    private readonly EnvTestOptions _options;
    private readonly ILogger _logger;
    private Process? _etcdProcess;
    private Process? _apiServerProcess;
    private X509Certificate2? _caCert;
    private string? _workDir;

    public KubernetesClientConfiguration? Config { get; private set; }
    public string? AssetsDirectory { get; private set; }
    public bool IsRunning => _apiServerProcess is { HasExited: false };

    public EnvTestEnvironment(EnvTestOptions? options = null)
    {
        _options = options ?? new EnvTestOptions();
        _logger = _options.Logger ?? NullLogger.Instance;
    }

    public string ResolveAssetsDirectory()
    {
        var dir = _options.BinaryAssetsDirectory;
        if (string.IsNullOrWhiteSpace(dir))
        {
            dir = Environment.GetEnvironmentVariable("KUBEBUILDER_ASSETS");
        }

        if (string.IsNullOrWhiteSpace(dir))
        {
            dir = "/usr/local/kubebuilder/bin";
        }

        return dir;
    }

    public async Task<KubernetesClientConfiguration> StartAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Config is not null) return Config;
            AssetsDirectory = ResolveAssetsDirectory();
            var etcdBin = Path.Combine(AssetsDirectory, OperatingSystem.IsWindows() ? "etcd.exe" : "etcd");
            var apiServerBin = Path.Combine(AssetsDirectory, OperatingSystem.IsWindows() ? "kube-apiserver.exe" : "kube-apiserver");

            if (!File.Exists(etcdBin) || !File.Exists(apiServerBin))
            {
                throw new FileNotFoundException(
                    $"EnvTest binaries not found in '{AssetsDirectory}'. Set KUBEBUILDER_ASSETS or EnvTestOptions.BinaryAssetsDirectory to a directory containing 'etcd' and 'kube-apiserver'.");
            }

            _workDir = Path.Combine(Path.GetTempPath(), $"cubebuilder-envtest-{Guid.NewGuid():N}");
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(_workDir);
            else Directory.CreateDirectory(_workDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var etcdDataDir = Path.Combine(_workDir, "etcd-data");
            Directory.CreateDirectory(etcdDataDir);

            var certPaths = GenerateControlPlaneCerts(_workDir);
            // Hold reservations simultaneously so port selection cannot reuse an earlier port.
            using var client = ReserveLoopbackPort();
            using var peer = ReserveLoopbackPort();
            using var api = ReserveLoopbackPort();
            var etcdClientPort = ((IPEndPoint)client.LocalEndpoint).Port;
            var etcdPeerPort = ((IPEndPoint)peer.LocalEndpoint).Port;
            var apiServerPort = ((IPEndPoint)api.LocalEndpoint).Port;
            client.Stop();
            peer.Stop();
            StartEtcd(etcdBin, etcdDataDir, etcdClientPort, etcdPeerPort);
            await WaitForTcpPortAsync(etcdClientPort, _options.ControlPlaneStartTimeout, cancellationToken).ConfigureAwait(false);

            api.Stop();
            StartApiServer(apiServerBin, etcdClientPort, apiServerPort, certPaths);

            _caCert = X509CertificateLoader.LoadCertificateFromFile(certPaths.CaCertPath);
            var config = new KubernetesClientConfiguration
            {
                Host = $"https://127.0.0.1:{apiServerPort}",
                SkipTlsVerify = false,
                ClientCertificateFilePath = certPaths.AdminCertPath,
                ClientKeyFilePath = certPaths.AdminKeyPath,
                SslCaCerts = [_caCert]
            };

            await WaitForApiServerReadyAsync(config, _options.ControlPlaneStartTimeout, cancellationToken).ConfigureAwait(false);
            using var kube = new KubernetesApiClient(config);
            await WaitForDefaultNamespaceAsync(kube, TimeProvider.System, cancellationToken).ConfigureAwait(false);
            Config = config;

            if (_options.CrdDirectoryPaths.Count > 0)
            {
                await InstallCrdsAsync(kube, cancellationToken).ConfigureAwait(false);
            }

            return config;
        }
        catch
        {
            await StopCoreAsync().ConfigureAwait(false);
            throw;
        }
        finally { _lifecycle.Release(); }
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try { await StopCoreAsync().ConfigureAwait(false); }
        finally { _lifecycle.Release(); }
    }

    private async Task StopCoreAsync()
    {
        await TerminateProcessAsync(_apiServerProcess, "kube-apiserver").ConfigureAwait(false);
        _apiServerProcess = null;

        await TerminateProcessAsync(_etcdProcess, "etcd").ConfigureAwait(false);
        _etcdProcess = null;

        _caCert?.Dispose();
        _caCert = null;

        Config = null;

        if (!string.IsNullOrEmpty(_workDir) && Directory.Exists(_workDir))
        {
            try
            {
                Directory.Delete(_workDir, recursive: true);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to remove temporary envtest directory {WorkDir}.", _workDir);
            }

            _workDir = null;
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    public static List<V1CustomResourceDefinition> LoadCrdsFromPaths(
        IEnumerable<string> paths,
        bool errorIfMissing = true)
    {
        var crds = new List<V1CustomResourceDefinition>();
        foreach (var path in paths)
        {
            if (File.Exists(path))
            {
                LoadCrdsFromFile(path, crds);
            }
            else if (Directory.Exists(path))
            {
                foreach (var file in Directory.EnumerateFiles(path, "*.yaml", SearchOption.AllDirectories)
                             .Concat(Directory.EnumerateFiles(path, "*.yml", SearchOption.AllDirectories)))
                {
                    LoadCrdsFromFile(file, crds);
                }
            }
            else if (errorIfMissing)
            {
                throw new DirectoryNotFoundException($"CRD path '{path}' does not exist.");
            }
        }

        return crds;
    }

    private static void LoadCrdsFromFile(string filePath, List<V1CustomResourceDefinition> target)
    {
        var yaml = File.ReadAllText(filePath);
        foreach (var obj in UnstructuredObject.FromYamlDocuments(yaml))
        {
            if (string.Equals(obj.Kind, "CustomResourceDefinition", StringComparison.Ordinal))
            {
                target.Add(obj.ToObject<V1CustomResourceDefinition>());
            }
        }
    }

    // A fresh API server can answer /version before it has created the default namespace.
    internal static async Task WaitForDefaultNamespaceAsync(
        IReader reader, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        var key = new NamespacedName(string.Empty, "default");
        var timeout = TimeSpan.FromSeconds(5);
        using var deadline = new CancellationTokenSource(timeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(50), timeProvider);
        Exception? lastError = null;
        while (!linked.IsCancellationRequested)
        {
            try
            {
                await reader.GetAsync<V1Namespace>(key, linked.Token).ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
                return;
            }
            catch (Exception ex)
            {
                // Like envtest, retry any failed namespace read until the deadline.
                lastError = ex;
            }

            try
            {
                await poll.WaitForNextTickAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                break;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new TimeoutException($"Timed out waiting for the default namespace after {timeout}.", lastError);
    }

    private async Task InstallCrdsAsync(IKubeClient kube, CancellationToken cancellationToken)
    {
        var crds = LoadCrdsFromPaths(_options.CrdDirectoryPaths, _options.ErrorIfCrdPathMissing);
        if (crds.Count == 0)
        {
            return;
        }

        foreach (var crd in crds)
        {
            try
            {
                await kube.CreateAsync(crd, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (KubeErrorHelper.IsAlreadyExists(ex))
            {
                var existing = await kube.GetAsync<V1CustomResourceDefinition>(
                    new NamespacedName(string.Empty, crd.Metadata.Name), cancellationToken).ConfigureAwait(false);
                crd.Metadata.ResourceVersion = existing.Metadata.ResourceVersion;
                await kube.UpdateAsync(crd, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }

        // Wait until all CRDs report Established=True
        var deadline = DateTimeOffset.UtcNow + _options.ControlPlaneStartTimeout;
        foreach (var crd in crds)
        {
            var established = false;
            while (DateTimeOffset.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var current = await kube.GetAsync<V1CustomResourceDefinition>(
                    new NamespacedName(string.Empty, crd.Metadata.Name), cancellationToken).ConfigureAwait(false);
                var isEstablished = current.Status?.Conditions?.Any(c =>
                    string.Equals(c.Type, "Established", StringComparison.Ordinal) &&
                    string.Equals(c.Status, "True", StringComparison.Ordinal)) == true;
                if (isEstablished)
                {
                    established = true;
                    break;
                }

                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }

            if (!established)
            {
                throw new TimeoutException(
                    $"Timed out waiting for CRD '{crd.Metadata.Name}' to become Established after {_options.ControlPlaneStartTimeout}.");
            }
        }
    }

    private void StartEtcd(string etcdBin, string dataDir, int clientPort, int peerPort)
    {
        var psi = new ProcessStartInfo(etcdBin)
        {
            UseShellExecute = false,
            RedirectStandardOutput = !_options.AttachControlPlaneOutput,
            RedirectStandardError = !_options.AttachControlPlaneOutput
        };
        psi.ArgumentList.Add($"--data-dir={dataDir}");
        psi.ArgumentList.Add($"--listen-client-urls=http://127.0.0.1:{clientPort}");
        psi.ArgumentList.Add($"--advertise-client-urls=http://127.0.0.1:{clientPort}");
        psi.ArgumentList.Add($"--listen-peer-urls=http://127.0.0.1:{peerPort}");

        _etcdProcess = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start etcd process.");
        AttachOutputDrain(_etcdProcess, "etcd");
    }

    private void StartApiServer(string apiServerBin, int etcdClientPort, int apiServerPort, CertBundle certs)
    {
        var psi = new ProcessStartInfo(apiServerBin)
        {
            UseShellExecute = false,
            RedirectStandardOutput = !_options.AttachControlPlaneOutput,
            RedirectStandardError = !_options.AttachControlPlaneOutput
        };
        psi.ArgumentList.Add($"--etcd-servers=http://127.0.0.1:{etcdClientPort}");
        psi.ArgumentList.Add("--bind-address=127.0.0.1");
        psi.ArgumentList.Add($"--secure-port={apiServerPort}");
        psi.ArgumentList.Add("--service-cluster-ip-range=10.0.0.0/24");
        psi.ArgumentList.Add($"--tls-cert-file={certs.ServerCertPath}");
        psi.ArgumentList.Add($"--tls-private-key-file={certs.ServerKeyPath}");
        psi.ArgumentList.Add($"--client-ca-file={certs.CaCertPath}");
        psi.ArgumentList.Add($"--service-account-key-file={certs.SaKeyPath}");
        psi.ArgumentList.Add($"--service-account-signing-key-file={certs.SaKeyPath}");
        psi.ArgumentList.Add("--service-account-issuer=https://kubernetes.default.svc");
        psi.ArgumentList.Add("--authorization-mode=AlwaysAllow");

        foreach (var (key, value) in _options.ApiServerExtraArgs)
        {
            psi.ArgumentList.Add(string.IsNullOrEmpty(value) ? $"--{key}" : $"--{key}={value}");
        }

        _apiServerProcess = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start kube-apiserver process.");
        AttachOutputDrain(_apiServerProcess, "kube-apiserver");
    }

    private void AttachOutputDrain(Process process, string name)
    {
        if (_options.AttachControlPlaneOutput)
        {
            return;
        }

        process.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                _logger.LogTrace("[{Process}] {Line}", name, e.Data);
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                _logger.LogDebug("[{Process}] {Line}", name, e.Data);
            }
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
    }

    private async Task WaitForTcpPortAsync(int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_etcdProcess is { HasExited: true })
            {
                throw new InvalidOperationException($"etcd exited prematurely with code {_etcdProcess.ExitCode}.");
            }

            try
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(IPAddress.Loopback, port, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (SocketException)
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new TimeoutException($"Timed out waiting for etcd on 127.0.0.1:{port}.");
    }

    private async Task WaitForApiServerReadyAsync(
        KubernetesClientConfiguration config,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        using var kube = new KubeHttpTransport(config);

        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_apiServerProcess is { HasExited: true })
            {
                throw new InvalidOperationException($"kube-apiserver exited prematurely with code {_apiServerProcess.ExitCode}.");
            }

            try
            {
                using var response = await KubernetesRestHelper.SendAsync(
                    kube, HttpMethod.Get, "/version", cancellationToken: cancellationToken).ConfigureAwait(false);
                return;
            }
            catch
            {
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new TimeoutException($"Timed out waiting for kube-apiserver at {config.Host}.");
    }

    private async Task TerminateProcessAsync(Process? process, string name)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                using var cts = new CancellationTokenSource(_options.ControlPlaneStopTimeout);
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error stopping {ProcessName}.", name);
        }
        finally
        {
            process.Dispose();
        }
    }

    private static TcpListener ReserveLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            listener.Start();
            return listener;
        }
        catch
        {
            listener.Dispose();
            throw;
        }
    }

    private sealed record CertBundle(
        string CaCertPath,
        string ServerCertPath,
        string ServerKeyPath,
        string AdminCertPath,
        string AdminKeyPath,
        string SaKeyPath);

    internal static void WritePrivateKey(string path, string pem)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var writer = new StreamWriter(path, options);
        writer.Write(pem);
    }

    private static CertBundle GenerateControlPlaneCerts(string dir)
    {
        var now = DateTimeOffset.UtcNow;

        using var caKey = RSA.Create(2048);
        var caReq = new CertificateRequest("CN=envtest-ca", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        using var caCert = caReq.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));

        var caCertPath = Path.Combine(dir, "ca.crt");
        File.WriteAllText(caCertPath, caCert.ExportCertificatePem());

        // API server TLS cert
        using var serverKey = RSA.Create(2048);
        var serverReq = new CertificateRequest("CN=kube-apiserver", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var sanBuilder = new SubjectAlternativeNameBuilder();
        sanBuilder.AddIpAddress(IPAddress.Loopback);
        sanBuilder.AddDnsName("localhost");
        serverReq.CertificateExtensions.Add(sanBuilder.Build());
        serverReq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var serverCert = serverReq.Create(caCert, now.AddMinutes(-5), now.AddDays(1), RandomNumberGenerator.GetBytes(16));

        var serverCertPath = Path.Combine(dir, "apiserver.crt");
        var serverKeyPath = Path.Combine(dir, "apiserver.key");
        File.WriteAllText(serverCertPath, serverCert.ExportCertificatePem());
        WritePrivateKey(serverKeyPath, serverKey.ExportPkcs8PrivateKeyPem());

        // Admin client cert
        using var adminKey = RSA.Create(2048);
        var adminReq = new CertificateRequest("CN=admin, O=system:masters", adminKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        adminReq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2")], false));
        using var adminCert = adminReq.Create(caCert, now.AddMinutes(-5), now.AddDays(1), RandomNumberGenerator.GetBytes(16));

        var adminCertPath = Path.Combine(dir, "admin.crt");
        var adminKeyPath = Path.Combine(dir, "admin.key");
        File.WriteAllText(adminCertPath, adminCert.ExportCertificatePem());
        WritePrivateKey(adminKeyPath, adminKey.ExportPkcs8PrivateKeyPem());

        // Service account signing key
        using var saKey = RSA.Create(2048);
        var saKeyPath = Path.Combine(dir, "sa.key");
        WritePrivateKey(saKeyPath, saKey.ExportPkcs8PrivateKeyPem());

        return new CertBundle(caCertPath, serverCertPath, serverKeyPath, adminCertPath, adminKeyPath, saKeyPath);
    }
}
