using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using ControllerRuntime.Serialization;
using k8s.Authentication;

namespace ControllerRuntime;

internal sealed record ExecCredential(string? ApiVersion, string? Kind, ExecCredentialStatus? Status);
internal sealed record ExecCredentialStatus(
    string? Token, string? ClientCertificateData, string? ClientKeyData, DateTimeOffset? ExpirationTimestamp);

internal sealed class ExecCredentialProvider(JsonObject exec, string directory, KubeConfigLoader.Entry cluster) : ITokenProvider
{
    private readonly SemaphoreSlim _gate = new(1);
    private ExecCredentialStatus? _cached;

    public async Task<AuthenticationHeaderValue> GetAuthenticationHeaderAsync(CancellationToken cancellationToken)
    {
        var result = await GetAsync(cancellationToken).ConfigureAwait(false);
        return result.Token is { Length: > 0 } token ? new AuthenticationHeaderValue("Bearer", token) : null!;
    }

    internal void Invalidate(ExecCredentialStatus rejected) =>
        Interlocked.CompareExchange(ref _cached, null, rejected);

    internal async Task<ExecCredentialStatus> GetAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var cached = Volatile.Read(ref _cached);
            if (cached is not null && (cached.ExpirationTimestamp is null || cached.ExpirationTimestamp > DateTimeOffset.UtcNow))
                return cached;

            var command = exec["command"]?.ToString();
            if (string.IsNullOrWhiteSpace(command)) throw new InvalidDataException("exec.command is required.");
            if (exec["interactiveMode"]?.ToString() == "Always")
                throw new NotSupportedException("Interactive credential plugins require a terminal.");
            var version = exec["apiVersion"]?.ToString() ?? "client.authentication.k8s.io/v1beta1";
            var start = new ProcessStartInfo(command.Contains(Path.DirectorySeparatorChar) || command.Contains('/')
                ? Path.GetFullPath(command, directory) : command)
            {
                RedirectStandardOutput = true, RedirectStandardInput = true, UseShellExecute = false
            };
            if (exec["args"] is JsonArray args)
                foreach (var arg in args) start.ArgumentList.Add(arg?.ToString() ?? "");
            if (exec["env"] is JsonArray variables)
                foreach (var variable in variables)
                    start.Environment[variable?["name"]?.ToString() ?? throw new InvalidDataException("Missing exec env name.")] =
                        variable["value"]?.ToString() ?? "";

            var spec = new JsonObject { ["interactive"] = false };
            if (exec["provideClusterInfo"]?.GetValue<bool>() == true)
            {
                var info = (JsonObject)cluster.Value.DeepClone();
                if (cluster.ResolvePath("certificate-authority") is { } ca)
                {
                    info.Remove("certificate-authority");
                    info["certificate-authority-data"] = Convert.ToBase64String(await File.ReadAllBytesAsync(ca, token).ConfigureAwait(false));
                }
                spec["cluster"] = info;
            }
            start.Environment["KUBERNETES_EXEC_INFO"] = new JsonObject
            {
                ["kind"] = "ExecCredential", ["apiVersion"] = version, ["spec"] = spec
            }.ToJsonString();

            using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start credential plugin.");
            process.StandardInput.Close();
            using var registration = token.Register(() =>
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            });
            var json = await process.StandardOutput.ReadToEndAsync(token).ConfigureAwait(false);
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Credential plugin exited with code {process.ExitCode}.");
            var result = JsonSerializer.Deserialize(json, ControllerRuntimeJsonContext.Default.ExecCredential);
            if (result?.Status is not { } status || result.Kind is not (null or "ExecCredential") ||
                (result.ApiVersion is not null && result.ApiVersion != version) ||
                string.IsNullOrWhiteSpace(status.ClientCertificateData) != string.IsNullOrWhiteSpace(status.ClientKeyData) ||
                (string.IsNullOrWhiteSpace(status.Token) && string.IsNullOrWhiteSpace(status.ClientCertificateData)))
                throw new InvalidDataException("Invalid ExecCredential response.");
            return _cached = status;
        }
        finally { _gate.Release(); }
    }
}
