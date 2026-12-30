using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Cubebuilder.Core.Config;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;
using KubeMachinery.FileSystem;
using KubeMachinery.Serialization;

namespace Cubebuilder.Plugins.External;

/// <summary>
/// Wraps an external plugin executable communicating via Kubebuilder's JSON stdin/stdout v1alpha1 protocol.
/// </summary>
public sealed class ExternalPlugin :
    IFullPlugin,
    IDescribablePlugin
{
    private static readonly IReadOnlyList<ProjectVersion> DefaultSupportedVersions = [ProjectVersion.V3];

    public string Name { get; }

    public PluginVersion Version { get; }

    public IReadOnlyList<ProjectVersion> SupportedProjectVersions { get; }

    public string Description { get; }

    public string ExecutablePath { get; }

    public IReadOnlyList<string> Args { get; }

    public IExternalProcessRunner ProcessRunner { get; }

    public ExternalPlugin(
        string name,
        PluginVersion version,
        string executablePath,
        IReadOnlyList<string>? args = null,
        IReadOnlyList<ProjectVersion>? supportedProjectVersions = null,
        IExternalProcessRunner? processRunner = null,
        string? description = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);

        Name = name;
        Version = version;
        ExecutablePath = executablePath;
        Args = args is not null ? [.. args] : [];
        SupportedProjectVersions = supportedProjectVersions is { Count: > 0 }
            ? [.. supportedProjectVersions]
            : DefaultSupportedVersions;
        ProcessRunner = processRunner ?? DefaultExternalProcessRunner.Instance;
        Description = string.IsNullOrWhiteSpace(description)
            ? $"External plugin '{name}' ({version})"
            : description;
    }

    public IInitSubcommand GetInitSubcommand() =>
        new ExternalInitSubcommand(ExecutablePath, Args, ProcessRunner);

    public ICreateApiSubcommand GetCreateApiSubcommand() =>
        new ExternalCreateApiSubcommand(ExecutablePath, Args, ProcessRunner);

    public ICreateWebhookSubcommand GetCreateWebhookSubcommand() =>
        new ExternalCreateWebhookSubcommand(ExecutablePath, Args, ProcessRunner);

    public IEditSubcommand GetEditSubcommand() =>
        new ExternalEditSubcommand(ExecutablePath, Args, ProcessRunner);
}

public interface IExternalSubcommand
{
    string? WorkingDirectory { get; set; }
    IReadOnlyList<string> AdditionalArgs { get; set; }
}

internal abstract class ExternalSubcommandBase(
    string executablePath,
    IReadOnlyList<string> initialArgs,
    IExternalProcessRunner processRunner) : ISubcommand, IPluginChainAware, IExternalSubcommand
{
    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        "bin",
        "obj",
        "TestResults",
        "node_modules"
    };

    private static readonly HashSet<string> ReservedFlags = new(StringComparer.Ordinal)
    {
        "group",
        "version",
        "kind",
        "help"
    };

    private readonly string _executablePath = executablePath;
    private readonly List<string> _initialArgs = [.. initialArgs];
    private readonly IExternalProcessRunner _processRunner = processRunner;
    private readonly List<PluginFlag> _boundFlags = [];
    private List<string>? _pluginChain;
    private IConfig? _config;

    public string? WorkingDirectory { get; set; }
    public IReadOnlyList<string> AdditionalArgs { get; set; } = [];

    protected abstract string CommandName { get; }

    protected abstract string MetadataSubcommandArg { get; }

    protected Resource? Resource { get; set; }

    public void InjectConfig(IConfig config)
    {
        _config = config;
        if (config is not null && config.PluginChain.Count > 0)
        {
            _pluginChain = [.. config.PluginChain];
        }
    }

    public void SetPluginChain(IEnumerable<string>? chain)
    {
        _pluginChain = chain is null ? null : [.. chain];
    }

    public void UpdateMetadata(CommandMetadata cliMeta, SubcommandMetadata subcmdMeta)
    {
        var pluginName = Path.GetFileNameWithoutExtension(_executablePath);
        subcmdMeta.Description =
            $"{pluginName} is an external plugin for scaffolding files to help with your Operator development.";

        try
        {
            var req = new PluginRequest
            {
                ApiVersion = ExternalPluginProtocol.ApiVersionV1Alpha1,
                Command = "metadata",
                Args = [MetadataSubcommandArg],
                Universe = new PluginUniverse()
            };

            var res = ExecutePlugin(req, WorkingDirectory);
            if (res.Metadata is not null)
            {
                if (!string.IsNullOrEmpty(res.Metadata.Description))
                {
                    subcmdMeta.Description = res.Metadata.Description;
                }

                if (!string.IsNullOrEmpty(res.Metadata.Examples))
                {
                    subcmdMeta.Examples = res.Metadata.Examples;
                }
            }
        }
        catch
        {
            // Metadata discovery is best-effort; retain default metadata on failure.
        }
    }

    public void BindFlags(PluginFlagSet flags)
    {
        ArgumentNullException.ThrowIfNull(flags);

        try
        {
            var req = new PluginRequest
            {
                ApiVersion = ExternalPluginProtocol.ApiVersionV1Alpha1,
                Command = "flags",
                Args = [MetadataSubcommandArg],
                Universe = new PluginUniverse()
            };

            var res = ExecutePlugin(req, WorkingDirectory);
            if (res.Flags is null)
            {
                return;
            }

            foreach (var extFlag in res.Flags)
            {
                if (string.IsNullOrWhiteSpace(extFlag.Name)
                    || ReservedFlags.Contains(extFlag.Name)
                    || (extFlag.Name is "domain" or "plural" && CommandName.StartsWith("create ", StringComparison.Ordinal))
                    || flags.Contains(extFlag.Name))
                {
                    continue;
                }

                PluginFlag added = (extFlag.Type ?? "string").ToLowerInvariant() switch
                {
                    "bool" => flags.AddBool(
                        extFlag.Name,
                        bool.TryParse(extFlag.Default, out var b) && b,
                        extFlag.Usage),
                    "int" => flags.AddInt(
                        extFlag.Name,
                        int.TryParse(extFlag.Default, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : 0,
                        extFlag.Usage),
                    "float" or "float64" or "double" => flags.AddFloat(
                        extFlag.Name,
                        double.TryParse(extFlag.Default, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0.0,
                        extFlag.Usage),
                    "stringarray" => flags.AddStringArray(
                        extFlag.Name,
                        string.IsNullOrEmpty(extFlag.Default) ? null : [extFlag.Default],
                        extFlag.Usage),
                    "stringslice" => flags.AddStringSlice(
                        extFlag.Name,
                        string.IsNullOrEmpty(extFlag.Default)
                            ? null
                            : extFlag.Default.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                        extFlag.Usage),
                    _ => flags.AddString(
                        extFlag.Name,
                        extFlag.Default ?? string.Empty,
                        extFlag.Usage)
                };

                _boundFlags.Add(added);
            }
        }
        catch
        {
            // Flag discovery is best-effort; external plugins may not implement the 'flags' command.
        }
    }

    public void Scaffold(IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);

        var universe = CaptureUniverse(fileSystem);
        Dictionary<string, JsonNode?>? configMap = null;

        if (_config is not null)
        {
            var configYaml = _config.SerializeYaml();
            var configJson = KubeYamlSerializer.YamlToJson(configYaml);
            if (JsonNode.Parse(configJson) is JsonObject configObj)
            {
                configMap = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
                foreach (var kv in configObj)
                {
                    configMap[kv.Key] = kv.Value?.DeepClone();
                }
            }

            var header = universe.TryGetValue(YamlConfigStore.DefaultFileName, out var existingProject)
                ? ExtractHeaderComments(existingProject)
                : YamlConfigStore.HeaderComment;

            universe[YamlConfigStore.DefaultFileName] = header + configYaml;
        }

        var request = new PluginRequest
        {
            ApiVersion = ExternalPluginProtocol.ApiVersionV1Alpha1,
            Command = CommandName,
            Args = BuildEffectiveArgs(),
            Universe = universe,
            PluginChain = _pluginChain,
            Config = configMap
        };

        var response = ExecutePlugin(request, fileSystem.GetCurrentDirectory());

        var outputs = new PluginUniverse();
        foreach (var (path, content) in response.Universe)
        {
            var relative = FileSystemPathGuard.NormalizeRelativePath(path);
            if (content is null || !outputs.TryAdd(relative, content))
            {
                throw new InvalidOperationException($"Invalid or duplicate plugin output '{path}'.");
            }
            if (fileSystem is not InMemoryFileSystem)
            {
                FileSystemPathGuard.EnsurePhysicalPathContainedInRoot(
                    fileSystem.GetCurrentDirectory(), fileSystem.GetFullPath(relative), path);
            }
        }

        if (outputs.TryGetValue(YamlConfigStore.DefaultFileName, out var project))
        {
            new ConfigV3().DeserializeYaml(project);
            // The CLI owns PROJECT creation. Return config changes through the injected instance.
            if (_config is not null && CommandName == "init") outputs.Remove(YamlConfigStore.DefaultFileName);
        }

        outputs.ApplyTo(fileSystem);
        if (project is not null) _config?.DeserializeYaml(project);
    }

    private List<string> BuildEffectiveArgs()
    {
        var args = new List<string>(_initialArgs);

        if (Resource is not null)
        {
            AppendIfMissing(args, "--group", Resource.Group);
            AppendIfMissing(args, "--version", Resource.Version);
            AppendIfMissing(args, "--kind", Resource.Kind);
        }

        foreach (var flag in _boundFlags)
        {
            if (!flag.IsSet)
            {
                continue;
            }

            var flagName = $"--{flag.Name}";
            if (flag.Type == PluginFlagType.Bool)
            {
                if (flag.Value is true)
                {
                    args.Add(flagName);
                }
                else
                {
                    args.Add($"{flagName}=false");
                }
            }
            else if (flag.Value is string[] arr)
            {
                foreach (var item in arr)
                {
                    args.Add(flagName);
                    args.Add(item);
                }
            }
            else
            {
                args.Add(flagName);
                args.Add(Convert.ToString(flag.Value, CultureInfo.InvariantCulture) ?? string.Empty);
            }
        }

        args.AddRange(AdditionalArgs);
        return args;
    }

    private static void AppendIfMissing(List<string> args, string flagName, string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        if (args.Any(a => string.Equals(a, flagName, StringComparison.Ordinal)
                          || a.StartsWith($"{flagName}=", StringComparison.Ordinal)))
        {
            return;
        }

        args.Add(flagName);
        args.Add(value);
    }

    private PluginResponse ExecutePlugin(PluginRequest request, string? workingDirectory)
    {
        var requestJson = ExternalPluginProtocol.SerializeRequest(request);
        var result = _processRunner.Run(_executablePath, requestJson, workingDirectory: workingDirectory);

        if (!result.Succeeded)
        {
            var detail = !string.IsNullOrWhiteSpace(result.StandardError)
                ? result.StandardError.Trim()
                : result.StandardOutput.Trim();
            throw new InvalidOperationException(
                $"External plugin '{_executablePath}' failed with exit code {result.ExitCode}: {detail}");
        }

        using var document = System.Text.Json.JsonDocument.Parse(result.StandardOutput);
        if (!document.RootElement.TryGetProperty("apiVersion", out var version) ||
            version.ValueKind != System.Text.Json.JsonValueKind.String || version.GetString() != request.ApiVersion)
        {
            throw new InvalidOperationException($"Invalid external plugin protocol version. Expected {request.ApiVersion}.");
        }

        if (document.RootElement.TryGetProperty("universe", out var universeElement) &&
            universeElement.ValueKind is not (System.Text.Json.JsonValueKind.Object or System.Text.Json.JsonValueKind.Null))
        {
            throw new System.Text.Json.JsonException(
                $"Expected JSON object or null for 'universe', got {universeElement.ValueKind}.");
        }

        var response = ExternalPluginProtocol.DeserializeResponse(result.StandardOutput);
        if (response.ApiVersion != request.ApiVersion)
        {
            throw new InvalidOperationException($"Invalid external plugin response: expected apiVersion '{request.ApiVersion}'.");
        }

        response.Universe ??= new PluginUniverse();

        if (response.Error)
        {
            var messages = new List<string>();
            if (response.ErrorMsgs is { Count: > 0 })
            {
                messages.AddRange(response.ErrorMsgs);
            }

            if (response.Errors is { Count: > 0 })
            {
                messages.AddRange(response.Errors.Select(e =>
                    string.IsNullOrEmpty(e.Code) ? e.Message : $"[{e.Code}] {e.Message}"));
            }

            var combined = messages.Count > 0 ? string.Join("; ", messages) : "Unknown external plugin error.";
            throw new InvalidOperationException($"External plugin '{_executablePath}' returned an error: {combined}");
        }

        return response;
    }

    internal static PluginUniverse CaptureUniverse(IFileSystem fs)
    {
        var universe = new PluginUniverse();
        var rootDir = fs.GetCurrentDirectory();

        if (fs is OsFileSystem) fs = new OsFileSystem(rootDir, confineToBasePath: true);
        foreach (var file in fs.EnumerateFiles(".", "*", SearchOption.AllDirectories))
        {
            var relative = Path.IsPathRooted(file)
                ? Path.GetRelativePath(rootDir, file)
                : file;

            var normalized = relative.Replace('\\', '/').TrimStart('/');
            while (normalized.StartsWith("./", StringComparison.Ordinal))
            {
                normalized = normalized[2..];
            }

            if (string.IsNullOrEmpty(normalized)
                || normalized.StartsWith("..", StringComparison.Ordinal)
                || IsExcludedPath(normalized))
            {
                continue;
            }

            byte[] bytes;
            try
            {
                if (fs is not InMemoryFileSystem)
                {
                    FileSystemPathGuard.EnsurePhysicalPathContainedInRoot(rootDir, fs.GetFullPath(file), file);
                }
                bytes = fs.ReadAllBytes(file);
            }
            catch
            {
                continue;
            }

            if (!TryDecodeUtf8Text(bytes, out var text))
            {
                continue;
            }

            universe[normalized] = text;
        }

        return universe;
    }

    private static bool IsExcludedPath(string normalizedRelativePath)
    {
        var segments = normalizedRelativePath.Split('/');
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (ExcludedDirectories.Contains(segments[i]))
            {
                return true;
            }
        }

        var name = segments[^1];
        return name.Equals(".env", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase)
            || name.Contains("kubeconfig", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".key", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".pem", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryDecodeUtf8Text(byte[] bytes, out string text)
    {
        if (Array.IndexOf(bytes, (byte)0) >= 0)
        {
            text = string.Empty;
            return false;
        }

        try
        {
            var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            text = strictUtf8.GetString(bytes);
            if (text.Length > 0 && text[0] == '\uFEFF')
            {
                text = text[1..];
            }

            return true;
        }
        catch (DecoderFallbackException)
        {
            text = string.Empty;
            return false;
        }
    }

    private static string ExtractHeaderComments(string content)
    {
        var sb = new StringBuilder();
        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (!line.StartsWith('#'))
            {
                break;
            }

            sb.Append(line).Append('\n');
        }

        return sb.ToString();
    }
}

internal sealed class ExternalInitSubcommand(
    string executablePath,
    IReadOnlyList<string> args,
    IExternalProcessRunner processRunner)
    : ExternalSubcommandBase(executablePath, args, processRunner), IInitSubcommand
{
    protected override string CommandName => "init";
    protected override string MetadataSubcommandArg => "--init";
}

internal sealed class ExternalCreateApiSubcommand(
    string executablePath,
    IReadOnlyList<string> args,
    IExternalProcessRunner processRunner)
    : ExternalSubcommandBase(executablePath, args, processRunner), ICreateApiSubcommand
{
    protected override string CommandName => "create api";
    protected override string MetadataSubcommandArg => "--api";

    public void InjectResource(Resource resource) => Resource = resource;
}

internal sealed class ExternalCreateWebhookSubcommand(
    string executablePath,
    IReadOnlyList<string> args,
    IExternalProcessRunner processRunner)
    : ExternalSubcommandBase(executablePath, args, processRunner), ICreateWebhookSubcommand
{
    protected override string CommandName => "create webhook";
    protected override string MetadataSubcommandArg => "--webhook";

    public void InjectResource(Resource resource) => Resource = resource;
}

internal sealed class ExternalEditSubcommand(
    string executablePath,
    IReadOnlyList<string> args,
    IExternalProcessRunner processRunner)
    : ExternalSubcommandBase(executablePath, args, processRunner), IEditSubcommand
{
    protected override string CommandName => "edit";
    protected override string MetadataSubcommandArg => "--edit";
}
