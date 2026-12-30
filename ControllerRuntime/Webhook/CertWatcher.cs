using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ControllerRuntime.Manager;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ControllerRuntime.Webhook;

/// <summary>
/// Watches TLS certificate and private key PEM files on disk and hot-reloads the <see cref="X509Certificate2"/>
/// whenever files are updated (including atomic Kubernetes Secret volume rotations).
/// Mirrors sigs.k8s.io/controller-runtime/pkg/certwatcher.CertWatcher.
/// </summary>
public sealed class CertWatcher : IRunnable, IDisposable
{
    private readonly string _certPath;
    private readonly string _keyPath;
    private readonly ILogger _logger;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _debounceDelay;
    private readonly Lock _reloadLock = new();
    private readonly Lock _certLock = new();
    private readonly Lock _watcherLock = new();
    private readonly List<X509Certificate2> _retiredCerts = [];
    private readonly List<FileSystemWatcher> _watchers = [];

    private X509Certificate2? _currentCert;
    private (DateTime CertWriteUtc, DateTime KeyWriteUtc, string? CertTarget, string? KeyTarget) _lastObservedFingerprint;
    private Timer? _debounceTimer;
    private int _disposed;

    public event Action<X509Certificate2>? OnCertificateReloaded;

    public CertWatcher(
        string certPath,
        string keyPath,
        ILogger? logger = null,
        TimeSpan? pollInterval = null,
        TimeSpan? debounceDelay = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(certPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyPath);
        _certPath = Path.GetFullPath(certPath);
        _keyPath = Path.GetFullPath(keyPath);
        _logger = logger ?? NullLogger.Instance;
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(10);
        _debounceDelay = debounceDelay ?? TimeSpan.FromMilliseconds(100);
    }

    public X509Certificate2? GetCertificate()
    {
        lock (_certLock)
        {
            return _currentCert;
        }
    }

    public void Reload()
    {
        lock (_reloadLock) ReloadCore();
    }

    private void ReloadCore()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (!File.Exists(_certPath) || !File.Exists(_keyPath))
        {
            throw new FileNotFoundException($"TLS certificate or key not found at '{_certPath}' / '{_keyPath}'.");
        }

        var fingerprint = CaptureFingerprint();

        // Load PEM certificate + key (using PKCS#12 re-import on Windows so SChannel never fails on ephemeral PEM private keys)
        var loaded = LoadPemCertificate(_certPath, _keyPath);

        lock (_certLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                loaded.Dispose();
                return;
            }

            if (_currentCert is not null)
            {
                if (_currentCert.RawDataMemory.Span.SequenceEqual(loaded.RawDataMemory.Span))
                {
                    _lastObservedFingerprint = fingerprint;
                    loaded.Dispose();
                    return;
                }
                // Allow in-flight handshakes to finish across rotations.
                if (_retiredCerts.Count >= 8)
                {
                    _retiredCerts[0].Dispose();
                    _retiredCerts.RemoveAt(0);
                }
                _retiredCerts.Add(_currentCert);
            }

            _currentCert = loaded;
            _lastObservedFingerprint = fingerprint;
        }

        _logger.LogInformation("Loaded TLS certificate from {CertPath} (Thumbprint={Thumbprint})", _certPath, loaded.Thumbprint);
        OnCertificateReloaded?.Invoke(loaded);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (GetCertificate() is null)
        {
            Reload();
        }

        StartWatchers();

        try
        {
            if (_pollInterval > TimeSpan.Zero)
            {
                using var timer = new PeriodicTimer(_pollInterval);
                while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                {
                    PollForChanges();
                }
            }
            else
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            StopWatchers();
        }
    }

    private void StartWatchers()
    {
        var dirs = new HashSet<string>(StringComparer.Ordinal);
        var certDir = Path.GetDirectoryName(_certPath);
        if (!string.IsNullOrEmpty(certDir) && Directory.Exists(certDir))
        {
            dirs.Add(Path.GetFullPath(certDir));
        }

        var keyDir = Path.GetDirectoryName(_keyPath);
        if (!string.IsNullOrEmpty(keyDir) && Directory.Exists(keyDir))
        {
            dirs.Add(Path.GetFullPath(keyDir));
        }

        lock (_watcherLock)
        {
            foreach (var dir in dirs)
            {
                var watcher = new FileSystemWatcher(dir)
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.Size,
                    IncludeSubdirectories = false,
                    EnableRaisingEvents = true
                };

                watcher.Changed += OnFileEvent;
                watcher.Created += OnFileEvent;
                watcher.Renamed += OnRenamedEvent;
                watcher.Error += OnWatcherError;
                _watchers.Add(watcher);
            }
        }
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e) => HandlePathChange(e.FullPath);

    private void OnRenamedEvent(object sender, RenamedEventArgs e) => HandlePathChange(e.FullPath);

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        _logger.LogWarning(e.GetException(), "FileSystemWatcher error while watching TLS certificates; scheduling reload.");
        ScheduleDebouncedReload();
    }

    private void HandlePathChange(string changedPath)
    {
        var fullChanged = Path.GetFullPath(changedPath);
        var fileName = Path.GetFileName(fullChanged);

        // Kubernetes Secret volumes rotate via "..data" symlink swap in addition to direct file writes
        if (!string.Equals(fullChanged, _certPath, StringComparison.Ordinal) &&
            !string.Equals(fullChanged, _keyPath, StringComparison.Ordinal) &&
            !string.Equals(fileName, "..data", StringComparison.Ordinal))
        {
            return;
        }

        ScheduleDebouncedReload();
    }

    private void ScheduleDebouncedReload()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (_debounceDelay <= TimeSpan.Zero)
        {
            TryReloadSafe();
            return;
        }

        lock (_watcherLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (_debounceTimer is null)
            {
                _debounceTimer = new Timer(_ => TryReloadSafe(), null, _debounceDelay, Timeout.InfiniteTimeSpan);
            }
            else
            {
                _debounceTimer.Change(_debounceDelay, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void PollForChanges()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (!File.Exists(_certPath) || !File.Exists(_keyPath))
        {
            return;
        }

        var current = CaptureFingerprint();
        bool changed;
        lock (_certLock)
        {
            changed = current != _lastObservedFingerprint;
        }

        if (changed)
        {
            TryReloadSafe();
        }
    }

    private void TryReloadSafe()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            Reload();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to reload TLS certificate from {CertPath}.", _certPath);
        }
    }

    private (DateTime CertWriteUtc, DateTime KeyWriteUtc, string? CertTarget, string? KeyTarget) CaptureFingerprint()
    {
        var certInfo = new FileInfo(_certPath);
        var keyInfo = new FileInfo(_keyPath);
        var certTarget = certInfo.LinkTarget;
        var keyTarget = keyInfo.LinkTarget;
        return (certInfo.LastWriteTimeUtc, keyInfo.LastWriteTimeUtc, certTarget, keyTarget);
    }

    private void StopWatchers()
    {
        lock (_watcherLock)
        {
            _debounceTimer?.Dispose();
            _debounceTimer = null;

            foreach (var watcher in _watchers)
            {
                watcher.EnableRaisingEvents = false;
                watcher.Changed -= OnFileEvent;
                watcher.Created -= OnFileEvent;
                watcher.Renamed -= OnRenamedEvent;
                watcher.Error -= OnWatcherError;
                watcher.Dispose();
            }

            _watchers.Clear();
        }
    }

    internal static X509Certificate2 LoadPemCertificate(string certPath, string keyPath)
    {
        var cert = X509Certificate2.CreateFromPemFile(certPath, keyPath);
        if (!OperatingSystem.IsWindows())
        {
            return cert;
        }

        using (cert)
        {
            var pkcs12 = cert.Export(X509ContentType.Pkcs12);
            try
            {
                return X509CertificateLoader.LoadPkcs12(pkcs12, null, X509KeyStorageFlags.DefaultKeySet);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pkcs12);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        StopWatchers();
        lock (_reloadLock)
        lock (_certLock)
        {
            _currentCert?.Dispose();
            _currentCert = null;

            foreach (var retired in _retiredCerts)
            {
                retired.Dispose();
            }

            _retiredCerts.Clear();
        }
    }
}
