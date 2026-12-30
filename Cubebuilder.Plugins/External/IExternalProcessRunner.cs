using System.Diagnostics;
using System.Text;

namespace Cubebuilder.Plugins.External;

/// <summary>
/// Result of executing an external plugin binary.
/// </summary>
public sealed record ExternalProcessResult(int ExitCode, string StandardOutput, string StandardError)
{
    public bool Succeeded => ExitCode == 0;
}

/// <summary>
/// Abstraction for executing external plugin binaries via stdin/stdout JSON protocol,
/// enabling deterministic in-memory unit testing without spawning OS processes.
/// </summary>
public interface IExternalProcessRunner
{
    ExternalProcessResult Run(
        string executablePath,
        string standardInput,
        IReadOnlyList<string>? arguments = null,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Delegate-backed <see cref="IExternalProcessRunner"/> convenience adapter.
/// </summary>
public sealed class DelegateExternalProcessRunner(
    Func<string, string, IReadOnlyList<string>?, string?, ExternalProcessResult> handler)
    : IExternalProcessRunner
{
    private readonly Func<string, string, IReadOnlyList<string>?, string?, ExternalProcessResult> _handler =
        handler ?? throw new ArgumentNullException(nameof(handler));

    public ExternalProcessResult Run(
        string executablePath,
        string standardInput,
        IReadOnlyList<string>? arguments = null,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _handler(executablePath, standardInput, arguments, workingDirectory);
    }
}

/// <summary>
/// Default OS process runner that invokes external plugin executables, piping request JSON on stdin
/// and capturing response JSON from stdout.
/// </summary>
public sealed class DefaultExternalProcessRunner : IExternalProcessRunner
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    public static DefaultExternalProcessRunner Instance { get; } = new();

    public TimeSpan Timeout { get; }

    public DefaultExternalProcessRunner(TimeSpan? timeout = null)
    {
        if (timeout.HasValue && timeout.Value != System.Threading.Timeout.InfiniteTimeSpan && timeout.Value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be positive or InfiniteTimeSpan.");
        }

        Timeout = timeout ?? DefaultTimeout;
    }

    public ExternalProcessResult Run(
        string executablePath,
        string standardInput,
        IReadOnlyList<string>? arguments = null,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);

        var psi = new ProcessStartInfo
        {
            FileName = executablePath,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory))
        {
            psi.WorkingDirectory = workingDirectory;
        }

        if (arguments is not null)
        {
            foreach (var arg in arguments)
            {
                psi.ArgumentList.Add(arg);
            }
        }

        // A separate process group also reaches descendants after the original process exits.
        var isolated = OperatingSystem.IsLinux() && File.Exists("/usr/bin/setsid") && File.Exists("/bin/kill");
        if (isolated)
        {
            psi.ArgumentList.Insert(0, executablePath);
            psi.ArgumentList.Insert(0, "--");
            psi.FileName = "/usr/bin/setsid";
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = new CancellationTokenSource(Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
        var token = linked.Token;
        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Cannot start '{executablePath}'.");
        try
        {
            var stdout = ReadBoundedAsync(process.StandardOutput, token);
            var stderr = ReadBoundedAsync(process.StandardError, token);
            var stdin = WriteInputAsync(process.StandardInput.BaseStream, standardInput, token);
            var exit = process.WaitForExitAsync(token);
            // Observe failures immediately, even when another pipe is still blocked.
            var pending = new List<Task> { stdin, stdout, stderr, exit };
            while (pending.Count > 0)
            {
                var completed = Task.WhenAny(pending).WaitAsync(token).GetAwaiter().GetResult();
                completed.GetAwaiter().GetResult();
                pending.Remove(completed);
            }

            return new ExternalProcessResult(process.ExitCode, stdout.Result, stderr.Result);
        }
        catch
        {
            linked.Cancel();
            try
            {
                if (isolated)
                {
                    using var kill = Process.Start(new ProcessStartInfo("/bin/kill")
                    {
                        ArgumentList = { "-KILL", "--", $"-{process.Id}" },
                        UseShellExecute = false,
                        RedirectStandardError = true
                    });
                    kill?.WaitForExit(1000);
                }
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { } // Exited concurrently.
            catch (System.ComponentModel.Win32Exception) { }

            cancellationToken.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested)
            {
                throw new TimeoutException($"External plugin '{executablePath}' timed out after {Timeout.TotalSeconds:0.##} seconds.");
            }

            throw;
        }
    }

    private static async Task WriteInputAsync(Stream stream, string input, CancellationToken token)
    {
        try
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(input), token).ConfigureAwait(false);
        }
        catch (IOException) { } // The plugin may exit before consuming the entire request.
        finally
        {
            stream.Dispose();
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken token)
    {
        const int limit = 16 * 1024 * 1024;
        var text = new StringBuilder();
        var buffer = new char[8192];
        while (await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false) is var count && count > 0)
        {
            if (text.Length + count > limit)
            {
                throw new InvalidDataException($"External plugin output exceeded {limit} characters.");
            }
            text.Append(buffer, 0, count);
        }
        return text.ToString();
    }
}
