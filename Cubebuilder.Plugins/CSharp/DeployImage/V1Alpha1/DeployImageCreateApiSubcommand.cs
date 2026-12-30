using System.Globalization;
using System.Text.RegularExpressions;
using Cubebuilder.Core.Config;
using Cubebuilder.Core.Machinery;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;
using Cubebuilder.Plugins.Common.Kustomize.V2.Scaffolds;
using Cubebuilder.Plugins.CSharp.DeployImage.V1Alpha1.Scaffolds;
using Cubebuilder.Plugins.CSharp.V1.Scaffolds;
using KubeMachinery.FileSystem;
using KubeMachinery.Validation;

namespace Cubebuilder.Plugins.CSharp.DeployImage.V1Alpha1;

/// <summary>
/// <c>create api</c> subcommand for <see cref="DeployImageV1Alpha1Plugin"/> (<c>deploy-image.csharp.cubebuilder.io/v1-alpha</c>).
/// </summary>
public sealed partial class DeployImageCreateApiSubcommand : ICreateApiSubcommand
{
    [GeneratedRegex("^[a-zA-Z0-9_][a-zA-Z0-9._-]{0,127}$", RegexOptions.Compiled)]
    private static partial Regex ImageTagRegex();

    [GeneratedRegex("^[a-z0-9]+(?:[+._-][a-z0-9]+)*:[a-zA-Z0-9=_-]+$", RegexOptions.Compiled)]
    private static partial Regex ImageDigestRegex();

    [GeneratedRegex(@"\A(?:(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]*[a-zA-Z0-9])?\.)*[a-zA-Z0-9](?:[a-zA-Z0-9-]*[a-zA-Z0-9])?(?::[0-9]+)?/)?[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*(?:/[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*)*\z", RegexOptions.NonBacktracking)]
    private static partial Regex ImageRepositoryRegex();

    private readonly CSharpResourceOptions _options = new()
    {
        DoApi = true,
        DoController = true,
        Namespaced = true
    };

    private readonly MakeGeneration _generation = new();
    private IConfig? _config;
    private Resource? _resource;

    private string _image = string.Empty;
    private string _imageContainerCommand = string.Empty;
    private string _imageContainerPort = string.Empty;
    private string _runAsUser = string.Empty;
    private bool _force;
    private bool _runManifests = true;

    private int? _parsedPort;
    private long? _parsedRunAsUser;

    public void UpdateMetadata(CommandMetadata cliMeta, SubcommandMetadata subcmdMeta)
    {
        var cmd = string.IsNullOrWhiteSpace(cliMeta.CommandName) ? "cubebuilder" : cliMeta.CommandName;
        subcmdMeta.Description =
            "Scaffold a C# CustomResource API and Deployment-managing controller to deploy and manage an operand container image.";
        subcmdMeta.Examples =
            $"  # Create a Memcached API and controller deploying memcached:1.6.15-alpine\n" +
            $"  {cmd} create api --group cache --version v1alpha1 --kind Memcached \\\n" +
            $"    --image=memcached:1.6.15-alpine \\\n" +
            $"    --image-container-command=\"memcached,--memory-limit=64,-o,modern,-v\" \\\n" +
            $"    --image-container-port=11211 --run-as-user=1001 \\\n" +
            $"    --plugins=\"{DeployImageV1Alpha1Plugin.CanonicalPluginKey}\"";
    }

    public void BindFlags(PluginFlagSet flags)
    {
        ArgumentNullException.ThrowIfNull(flags);
        _generation.BindFlags(flags);
        flags.AddBool(
            "manifests",
            defaultValue: true,
            description: "Run 'make manifests' after scaffolding (use --manifests=false to disable)",
            onSet: value => _runManifests = value);

        flags.AddString(
            "image",
            defaultValue: string.Empty,
            description: "Operand container image name (required, e.g., memcached:1.6.15-alpine)",
            onSet: v => _image = v);

        flags.AddString(
            "image-container-command",
            defaultValue: string.Empty,
            description: "Optional comma-separated container command arguments",
            onSet: v => _imageContainerCommand = v);

        flags.AddString(
            "image-container-port",
            defaultValue: string.Empty,
            description: "Optional container port number (1-65535)",
            onSet: v => _imageContainerPort = v);

        flags.AddString(
            "run-as-user",
            defaultValue: string.Empty,
            description: "Optional non-negative Linux user ID for container securityContext.runAsUser",
            onSet: v => _runAsUser = v);

        flags.AddBool(
            "namespaced",
            defaultValue: true,
            description: "Resource is namespaced by default; pass --namespaced=false for cluster-scoped",
            onSet: v => _options.Namespaced = v);

        flags.AddString(
            "plural",
            defaultValue: string.Empty,
            description: "Irregular plural name for the resource; auto-detected if omitted",
            onSet: v => _options.Plural = v);

        flags.AddBool(
            "force",
            defaultValue: false,
            description: "Allow overwriting an API/controller previously scaffolded by deploy-image",
            onSet: v => _force = v);
    }

    public void InjectConfig(IConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    public void InjectResource(Resource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        var config = _config ?? throw new InvalidOperationException("InjectConfig must be called before InjectResource.");

        // Reject Server-Side Apply before mutating state or scaffolding any plugin.
        // Rewriting an SSA API would drop its markers while PROJECT keeps ssa: true.
        if (config.HasResource(resource.Gvk) && config.GetResource(resource.Gvk).Api?.Ssa == true)
        {
            throw new InvalidOperationException(
                $"Unable to scaffold the API {resource.Group}/{resource.Version}, Kind={resource.Kind} with the {DeployImageV1Alpha1Plugin.CanonicalPluginKey} plugin: " +
                "it uses Server-Side Apply, which this plugin does not support.");
        }

        // In a chain such as csharp/v1,deploy-image/v1-alpha, csharp/v1 binds --ssa.
        if (resource.Api?.Ssa == true)
        {
            throw new InvalidOperationException(
                $"'--ssa' is not supported by the {DeployImageV1Alpha1Plugin.CanonicalPluginKey} plugin: " +
                "Server-Side Apply is only supported by the csharp/v1 plugin.");
        }

        _resource = resource;

        if (config.IsNamespaced() && !_options.Namespaced)
        {
            throw new InvalidOperationException("A namespace-scoped project cannot manage cluster-scoped resources.");
        }

        _options.DoApi = true;
        _options.DoController = true;
        _options.UpdateResource(_resource, config);
        _resource.Validate();

        if (!config.IsMultiGroup() && config.ResourcesLength() > 0 && !config.HasGroup(_resource.Group))
        {
            throw new InvalidOperationException(
                $"Multiple API groups are not allowed in single-group layout (existing group differs from '{_resource.Group}'). " +
                "Run 'edit --multigroup' to enable multi-group layout.");
        }

        _options.ValidateControllerName(_resource, config);

        if (!_force && WasScaffoldedBefore(config, _resource))
        {
            throw new InvalidOperationException(
                $"The deploy-image plugin already scaffolded '{_resource.Group}/{_resource.Version}/{_resource.Kind}'. Use --force to overwrite.");
        }

        // Validate deploy-image flags before mutating PROJECT config so invalid invocations never pollute config.
        ValidateImage(_image);
        _parsedPort = ValidatePort(_imageContainerPort);
        _parsedRunAsUser = ValidateRunAsUser(_runAsUser);
    }

    public void PreScaffold(IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);

        ValidateImage(_image);
        _parsedPort = ValidatePort(_imageContainerPort);
        _parsedRunAsUser = ValidateRunAsUser(_runAsUser);

        if (!fileSystem.FileExists(CSharpPluginConstants.ProgramPath))
        {
            throw new FileNotFoundException(
                $"'{CSharpPluginConstants.ProgramPath}' must exist in the project root. Run 'init' first.",
                CSharpPluginConstants.ProgramPath);
        }
    }

    public void Scaffold(IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        var config = _config ?? throw new InvalidOperationException("InjectConfig must be called before Scaffold.");
        var resource = _resource ?? throw new InvalidOperationException("InjectResource must be called before Scaffold.");

        // Ensure validations ran even if a test invokes Scaffold directly without PreScaffold.
        ValidateImage(_image);
        _parsedPort ??= ValidatePort(_imageContainerPort);
        _parsedRunAsUser ??= ValidateRunAsUser(_runAsUser);

        var boilerplate = BoilerplateHelper.ReadBoilerplate(fileSystem);
        var defaultPort = _parsedPort ?? 80;
        var skipApplyConfig = SsaScaffolding.HasSsaInPackage(config, resource);

        config.UpdateResource(resource);

        var engine = new ScaffoldEngine(fileSystem, config, boilerplate, resource);
        var imageEnv = DeployImageControllerTemplate.GetImageEnvironmentVariable(resource,
            config.IsMultiGroup() || config.GetResources().Any(r => r.Kind == resource.Kind && r.Group != resource.Group));
        engine.Execute(
            new GroupVersionInfoTemplate(),
            new GroupVersionInfoUpdater(),
            new DeployImageApiTemplate
            {
                Force = _force,
                SkipApplyConfig = skipApplyConfig,
                DefaultContainerPort = defaultPort,
                HasExplicitPort = _parsedPort.HasValue
            },
            new DeployImageControllerTemplate
            {
                Force = _force,
                Image = _image,
                ImageEnvironmentVariable = imageEnv,
                ImageContainerCommand = _imageContainerCommand,
                ImageContainerPort = _parsedPort,
                RunAsUser = _parsedRunAsUser
            },
            new DeployImageControllerTestTemplate
            {
                Force = _force,
                Image = _image,
                ImageContainerPort = _parsedPort
            },
            new ProgramApiUpdater
            {
                WireResource = true,
                WireController = true
            });

        new ApiScaffolder(config, resource, new DeployImageCrdSampleTemplate
        {
            Force = _force,
            ImageContainerPort = _parsedPort
        }).Scaffold(fileSystem);
        InjectImageEnvIntoManagerManifest(fileSystem, imageEnv, _image, _force);

        PersistPluginConfig(config, resource);
        _generation.SetWorkingDirectory(fileSystem);
    }

    public void PostScaffold()
    {
        if (_resource?.HasApi() == true)
        {
            _generation.Run(_runManifests);
        }
    }

    internal static void InjectImageEnvIntoManagerManifest(
        IFileSystem fileSystem,
        string envVarName,
        string image,
        bool force)
    {
        const string managerManifestPath = "config/manager/manager.yaml";
        if (!fileSystem.FileExists(managerManifestPath))
        {
            return;
        }

        var content = fileSystem.ReadAllText(managerManifestPath);
        var usesCrLf = content.Contains("\r\n", StringComparison.Ordinal);
        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal);
        var escapedImage = image.Replace("\\", "\\\\", StringComparison.Ordinal)
                                .Replace("\"", "\\\"", StringComparison.Ordinal);

        var envLineMarker = $"        - name: {envVarName}\n";
        var existingIdx = normalized.IndexOf(envLineMarker, StringComparison.Ordinal);
        if (existingIdx >= 0)
        {
            if (!force)
            {
                return;
            }

            var valueStart = existingIdx + envLineMarker.Length;
            var valueEnd = normalized.IndexOf('\n', valueStart);
            if (valueEnd > valueStart && normalized[valueStart..valueEnd].TrimStart().StartsWith("value:", StringComparison.Ordinal))
            {
                var updated = normalized[..valueStart] + $"          value: \"{escapedImage}\"" + normalized[valueEnd..];
                fileSystem.WriteAllText(
                    managerManifestPath,
                    usesCrLf ? updated.Replace("\n", "\r\n", StringComparison.Ordinal) : updated);
            }

            return;
        }

        var entry = $"        - name: {envVarName}\n          value: \"{escapedImage}\"\n";
        if (normalized.Contains("        env:\n", StringComparison.Ordinal))
        {
            normalized = normalized.Replace(
                "        env:\n",
                $"        env:\n{entry}",
                StringComparison.Ordinal);
        }
        else if (normalized.Contains("        name: manager\n", StringComparison.Ordinal))
        {
            normalized = normalized.Replace(
                "        name: manager\n",
                $"        name: manager\n        env:\n{entry}",
                StringComparison.Ordinal);
        }
        else
        {
            return;
        }

        fileSystem.WriteAllText(
            managerManifestPath,
            usesCrLf ? normalized.Replace("\n", "\r\n", StringComparison.Ordinal) : normalized);
    }

    private void PersistPluginConfig(IConfig config, Resource resource)
    {
        var key = PluginKey.GetPluginKeyForConfig(config.PluginChain, new DeployImageV1Alpha1Plugin());
        var pluginConfig = LoadPluginConfig(config, key);

        pluginConfig.Resources.RemoveAll(r =>
            string.Equals(r.Group, resource.Group, StringComparison.Ordinal) &&
            string.Equals(r.Version, resource.Version, StringComparison.Ordinal) &&
            string.Equals(r.Kind, resource.Kind, StringComparison.Ordinal));

        pluginConfig.Resources.Add(new DeployImageResourceConfig
        {
            Group = resource.Group,
            Domain = resource.Domain,
            Version = resource.Version,
            Kind = resource.Kind,
            Options = new DeployImageResourceOptions
            {
                Image = _image,
                ContainerCommand = _imageContainerCommand,
                ContainerPort = _imageContainerPort,
                RunAsUser = _runAsUser
            }
        });

        config.EncodePluginConfig(key, pluginConfig);
    }

    private static DeployImagePluginConfig LoadPluginConfig(IConfig config, string key)
    {
        if (config.TryDecodePluginConfig<DeployImagePluginConfig>(key, out var cfg) && cfg is not null)
        {
            cfg.Resources ??= [];
            return cfg;
        }

        if (!string.Equals(key, DeployImageV1Alpha1Plugin.CanonicalPluginKey, StringComparison.Ordinal) &&
            config.TryDecodePluginConfig<DeployImagePluginConfig>(DeployImageV1Alpha1Plugin.CanonicalPluginKey, out var canonical) &&
            canonical is not null)
        {
            canonical.Resources ??= [];
            return canonical;
        }

        return new DeployImagePluginConfig();
    }

    private static bool WasScaffoldedBefore(IConfig config, Resource resource)
    {
        if (config.HasResource(resource.Gvk))
        {
            return true;
        }

        var keys = new[]
        {
            PluginKey.GetPluginKeyForConfig(config.PluginChain, new DeployImageV1Alpha1Plugin()),
            DeployImageV1Alpha1Plugin.CanonicalPluginKey
        };

        foreach (var key in keys.Distinct(StringComparer.Ordinal))
        {
            if (config.TryDecodePluginConfig<DeployImagePluginConfig>(key, out var cfg) && cfg?.Resources is not null)
            {
                if (cfg.Resources.Any(r =>
                        string.Equals(r.Group, resource.Group, StringComparison.Ordinal) &&
                        string.Equals(r.Version, resource.Version, StringComparison.Ordinal) &&
                        string.Equals(r.Kind, resource.Kind, StringComparison.Ordinal)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void ValidateImage(string image)
    {
        if (string.IsNullOrEmpty(image))
        {
            throw new InvalidOperationException("--image is required for the deploy-image plugin.");
        }

        if (!string.Equals(image.Trim(), image, StringComparison.Ordinal))
        {
            throw new ArgumentException($"--image must not contain leading or trailing whitespace (got '{image}').", nameof(image));
        }

        var withoutDigest = image;
        var atIdx = image.IndexOf('@');
        if (atIdx >= 0)
        {
            var digest = image[(atIdx + 1)..];
            if (!IsValidDigest(digest))
            {
                throw new ArgumentException($"Invalid digest '{digest}' in --image '{image}'.", nameof(image));
            }

            withoutDigest = image[..atIdx];
        }

        var lastSlash = withoutDigest.LastIndexOf('/');
        var namePart = lastSlash >= 0 ? withoutDigest[(lastSlash + 1)..] : withoutDigest;
        var colonIdx = namePart.IndexOf(':');
        var repository = colonIdx < 0 ? withoutDigest : withoutDigest[..(lastSlash + 1 + colonIdx)];
        if (repository.Length > 255 || !ImageRepositoryRegex().IsMatch(repository))
        {
            throw new ArgumentException($"Invalid repository in --image '{image}'.", nameof(image));
        }

        if (colonIdx >= 0)
        {
            var tag = namePart[(colonIdx + 1)..];
            if (!ImageTagRegex().IsMatch(tag))
            {
                throw new ArgumentException($"Invalid image tag '{tag}' in --image '{image}'.", nameof(image));
            }
        }
    }

    private static bool IsValidDigest(string digest)
    {
        if (!ImageDigestRegex().IsMatch(digest))
        {
            return false;
        }

        var colonIdx = digest.IndexOf(':');
        var algorithm = digest[..colonIdx];
        var value = digest[(colonIdx + 1)..];

        return algorithm switch
        {
            "sha256" => value.Length == 64 && value.All(IsLowerHex),
            "sha512" => value.Length == 128 && value.All(IsLowerHex),
            _ => true
        };
    }

    private static bool IsLowerHex(char ch) => (ch is >= '0' and <= '9') || (ch is >= 'a' and <= 'f');

    private static int? ValidatePort(string portValue)
    {
        if (string.IsNullOrWhiteSpace(portValue))
        {
            return null;
        }

        if (!int.TryParse(portValue.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port))
        {
            throw new ArgumentException($"--image-container-port must be a valid integer (got '{portValue}').", nameof(portValue));
        }

        var errors = KubeValidation.IsValidPortNum(port);
        if (errors.Count > 0)
        {
            throw new ArgumentException($"--image-container-port invalid ({port}): {string.Join("; ", errors)}", nameof(portValue));
        }

        return port;
    }

    private static long? ValidateRunAsUser(string runAsUserValue)
    {
        if (string.IsNullOrWhiteSpace(runAsUserValue))
        {
            return null;
        }

        if (!long.TryParse(runAsUserValue.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var uid) || uid <= 0)
        {
            throw new ArgumentException($"--run-as-user must be a positive 64-bit integer (got '{runAsUserValue}').", nameof(runAsUserValue));
        }

        return uid;
    }
}
