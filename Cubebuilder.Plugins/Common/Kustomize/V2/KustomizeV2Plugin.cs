using Cubebuilder.Core.Config;
using Cubebuilder.Core.Machinery;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;
using Cubebuilder.Plugins.CSharp;
using Cubebuilder.Plugins.Common.Kustomize.V2.Scaffolds;
using Cubebuilder.Plugins.Common.Kustomize.V2.Scaffolds.Templates;
using KubeMachinery.FileSystem;
using KubeMachinery.Validation;

namespace Cubebuilder.Plugins.Common.Kustomize.V2;

/// <summary>
/// Common Kustomize v2 plugin scaffolding base Kustomize manifests for init, edit, API creation, and webhook creation.
/// </summary>
public sealed class KustomizeV2Plugin :
    IFullPlugin,
    IDescribablePlugin
{
    public const string PluginName = "kustomize.common.cubebuilder.io";
    public const string KustomizeVersion = "v5.8.3";

    private static readonly PluginVersion PluginVer = new(2);
    private static readonly IReadOnlyList<ProjectVersion> SupportedVersions = [ProjectVersion.V3];

    public string Name => PluginName;

    public PluginVersion Version => PluginVer;

    public IReadOnlyList<ProjectVersion> SupportedProjectVersions => SupportedVersions;

    public string Description => "Scaffolds base Kustomize configuration";

    public IInitSubcommand GetInitSubcommand() => new KustomizeInitSubcommand();

    public IEditSubcommand GetEditSubcommand() => new KustomizeEditSubcommand();

    public ICreateApiSubcommand GetCreateApiSubcommand() => new KustomizeCreateApiSubcommand();

    public ICreateWebhookSubcommand GetCreateWebhookSubcommand() => new KustomizeCreateWebhookSubcommand();
}

internal sealed class KustomizeInitSubcommand : IInitSubcommand, IRequiresValidationSubcommand
{
    private IConfig? _config;
    private string _domain = "my.domain";
    private string _projectName = string.Empty;
    private bool _namespaced;

    public void UpdateMetadata(CommandMetadata cliMeta, SubcommandMetadata subcmdMeta)
    {
        subcmdMeta.Description = """
            Initialize a common project including the following files:
              - a "PROJECT" file that stores project configuration
              - several YAML files for project deployment under the "config" directory

            NOTE: This plugin requires kustomize version v5 and kubectl >= 1.22.
            """;

        var pluginKey = PluginKey.Key(KustomizeV2Plugin.PluginName, new PluginVersion(2));
        subcmdMeta.Examples = $"""
              # Initialize a common project with your domain and project name
              {cliMeta.CommandName} init --plugins {pluginKey} --domain example.org

              # Initialize a namespace-scoped project
              {cliMeta.CommandName} init --plugins {pluginKey} --namespaced
            """;
    }

    public void BindFlags(PluginFlagSet flags)
    {
        flags.AddString(
            "domain",
            defaultValue: "my.domain",
            description: "Domain for your APIs (e.g., example.org creates crew.example.org for API groups). Defaults to my.domain if unset",
            onSet: v => _domain = v);

        flags.AddString(
            "project-name",
            defaultValue: string.Empty,
            description: "Name of this project (e.g., my-project); auto-detected from current directory if not provided",
            onSet: v => _projectName = v);

        flags.AddBool(
            "namespaced",
            defaultValue: false,
            description: "If set, scaffold the operator with namespace-scoped RBAC and WATCH_NAMESPACE",
            onSet: v => _namespaced = v);
    }

    public void Validate()
    {
        var domainErrors = KubeValidation.IsDns1123Subdomain(_domain);
        if (domainErrors.Count > 0)
        {
            throw new ArgumentException($"Domain '{_domain}' is invalid: {string.Join("; ", domainErrors)}");
        }

        if (!string.IsNullOrEmpty(_projectName))
        {
            ValidateProjectName(_projectName);
        }
    }

    public void InjectConfig(IConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));

        var domainErrors = KubeValidation.IsDns1123Subdomain(_domain);
        if (domainErrors.Count > 0)
        {
            throw new ArgumentException($"Domain '{_domain}' is invalid: {string.Join("; ", domainErrors)}");
        }

        _config.Domain = _domain;

        var resolvedName = !string.IsNullOrEmpty(_projectName)
            ? _projectName
            : _config.ProjectName;

        if (!string.IsNullOrEmpty(resolvedName))
        {
            ValidateProjectName(resolvedName);
            _config.ProjectName = resolvedName;
        }

        if (_namespaced)
        {
            _config.SetNamespaced();
        }
    }

    public void PreScaffold(IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        EnsureProjectName(fileSystem);
    }

    public void Scaffold(IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        if (_config is null)
        {
            throw new InvalidOperationException("Configuration must be injected before scaffolding.");
        }

        EnsureProjectName(fileSystem);

        var scaffolder = new InitScaffolder(_config);
        scaffolder.Scaffold(fileSystem);
    }

    private void EnsureProjectName(IFileSystem fileSystem)
    {
        if (_config is null)
        {
            return;
        }

        if (string.IsNullOrEmpty(_config.ProjectName))
        {
            var dirName = Path.GetFileName(fileSystem.GetCurrentDirectory().TrimEnd('/', '\\')).ToLowerInvariant();
            if (string.IsNullOrEmpty(dirName))
            {
                dirName = "project";
            }

            ValidateProjectName(dirName);
            _config.ProjectName = dirName;
        }
        else
        {
            ValidateProjectName(_config.ProjectName);
        }
    }

    private static void ValidateProjectName(string name)
    {
        var errors = KubeValidation.IsDns1123Label(name);
        if (errors.Count == 0)
        {
            errors = KubeValidation.IsDns1123Label($"{name}-system");
        }
        if (errors.Count > 0)
        {
            throw new ArgumentException($"Project name '{name}' is invalid: {string.Join("; ", errors)}");
        }
    }
}

internal abstract class KustomizeCreateSubcommandBase : ISubcommand, IUsesResource
{
    protected IConfig? Config { get; private set; }

    protected Resource? Resource { get; private set; }

    protected bool Force { get; private set; }

    public virtual void BindFlags(PluginFlagSet flags)
    {
        flags.AddBool(
            "force",
            defaultValue: false,
            description: "If set, overwrite existing files",
            onSet: v => Force = v);
    }

    public void InjectConfig(IConfig config)
    {
        Config = config ?? throw new ArgumentNullException(nameof(config));
    }

    public void InjectResource(Resource resource)
    {
        Resource = resource ?? throw new ArgumentNullException(nameof(resource));
    }

    public abstract void Scaffold(IFileSystem fileSystem);
}

internal sealed class KustomizeCreateApiSubcommand : KustomizeCreateSubcommandBase, ICreateApiSubcommand
{
    public override void Scaffold(IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        if (Config is null)
        {
            throw new InvalidOperationException("Configuration must be injected before scaffolding.");
        }

        if (Resource is null)
        {
            throw new InvalidOperationException("Resource must be injected before scaffolding.");
        }

        var scaffolder = new ApiScaffolder(Config, Resource, new CrdSampleTemplate { Force = Force });
        scaffolder.Scaffold(fileSystem);
    }
}

internal sealed class KustomizeCreateWebhookSubcommand : KustomizeCreateSubcommandBase, ICreateWebhookSubcommand
{
    public override void Scaffold(IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        if (Config is null)
        {
            throw new InvalidOperationException("Configuration must be injected before scaffolding.");
        }

        if (Resource is null)
        {
            throw new InvalidOperationException("Resource must be injected before scaffolding.");
        }

        var scaffolder = new WebhookScaffolder(Config, Resource, Force);
        scaffolder.Scaffold(fileSystem);
    }
}

internal sealed class KustomizeEditSubcommand : IEditSubcommand
{
    private const string ManagerManifestPath = "config/manager/manager.yaml";

    private IConfig? _config;
    private PluginFlagSet? _flags;
    private bool _namespaced;
    private bool _multiGroup;
    private bool _force;

    public void UpdateMetadata(CommandMetadata cliMeta, SubcommandMetadata subcmdMeta)
    {
        var cmd = string.IsNullOrWhiteSpace(cliMeta.CommandName) ? "cubebuilder" : cliMeta.CommandName;
        subcmdMeta.Description = "Edit Kustomize configuration to toggle namespace-scoped RBAC and WATCH_NAMESPACE or multi-group layout.";
        subcmdMeta.Examples = $"""
              # Switch Kustomize RBAC and manager deployment to namespace-scoped mode
              {cmd} edit --namespaced

              # Switch back to cluster-scoped mode
              {cmd} edit --namespaced=false
            """;
    }

    public void BindFlags(PluginFlagSet flags)
    {
        _flags = flags ?? throw new ArgumentNullException(nameof(flags));

        flags.AddBool(
            "namespaced",
            defaultValue: false,
            description: "Enable or disable namespace-scoped RBAC and WATCH_NAMESPACE",
            onSet: v => _namespaced = v);

        flags.AddBool(
            "multigroup",
            defaultValue: false,
            description: "Enable or disable multi-group layout",
            onSet: v => _multiGroup = v);

        flags.AddBool(
            "force",
            defaultValue: false,
            description: "If set, overwrite scaffolded files to apply changes",
            onSet: v => _force = v);
    }

    public void InjectConfig(IConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        if (_namespaced) CSharpProjectSettings.ValidateNamespacedEdit(config);
    }

    public void Scaffold(IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        if (_config is null)
        {
            throw new InvalidOperationException("Configuration must be injected before scaffolding.");
        }

        var multiGroupFlag = _flags?.Find("multigroup");
        if (multiGroupFlag is not null && multiGroupFlag.IsSet)
        {
            if (_multiGroup)
            {
                _config.SetMultiGroup();
            }
            else
            {
                _config.ClearMultiGroup();
            }
        }

        var namespacedFlag = _flags?.Find("namespaced");
        if (namespacedFlag is not null && namespacedFlag.IsSet)
        {
            if (_namespaced)
            {
                _config.SetNamespaced();
            }
            else
            {
                _config.ClearNamespaced();
            }

            UpdateRbacForScope(fileSystem, _config);
            UpdateManagerWatchNamespace(fileSystem, _namespaced);
        }

        if (_force)
        {
            var engine = new ScaffoldEngine(fileSystem, _config);
            engine.Execute(new ManagerConfigTemplate { Force = true }, new DefaultKustomizationTemplate { Force = true });
            foreach (var resource in _config.GetResources())
            {
                if (resource.HasApi()) ApiScaffolder.EnableCrdDefaults(fileSystem);
                if (resource.Webhooks is { } hooks && !hooks.IsEmpty())
                {
                    new WebhookScaffolder(_config, resource, false).UpdateDefaults(fileSystem);
                }
            }
        }
    }

    private static void UpdateRbacForScope(IFileSystem fileSystem, IConfig config)
    {
        if (!fileSystem.DirectoryExists("config/rbac")
            && !fileSystem.FileExists("config/rbac/role.yaml")
            && !fileSystem.FileExists("config/rbac/role_binding.yaml"))
        {
            return;
        }

        var engine = new ScaffoldEngine(fileSystem, config);
        if (config.IsNamespaced())
        {
            engine.Execute(new NamespacedRoleTemplate(), new NamespacedRoleBindingTemplate());
        }
        else
        {
            engine.Execute(new ClusterRoleTemplate(), new ClusterRoleBindingTemplate());
        }

        foreach (var resource in config.GetResources())
        {
            if (!resource.HasApi())
            {
                continue;
            }

            var roleEngine = new ScaffoldEngine(fileSystem, config, resource: resource);
            var builders = new List<IBuilder>();
            var prefix = config.IsMultiGroup() && !string.IsNullOrEmpty(resource.Group)
                ? $"{resource.Group.ToLowerInvariant()}_{resource.Kind.ToLowerInvariant()}"
                : resource.Kind.ToLowerInvariant();

            if (fileSystem.FileExists($"config/rbac/{prefix}_admin_role.yaml"))
            {
                builders.Add(new CrdAdminRoleTemplate());
            }

            if (fileSystem.FileExists($"config/rbac/{prefix}_editor_role.yaml"))
            {
                builders.Add(new CrdEditorRoleTemplate());
            }

            if (fileSystem.FileExists($"config/rbac/{prefix}_viewer_role.yaml"))
            {
                builders.Add(new CrdViewerRoleTemplate());
            }

            if (builders.Count > 0)
            {
                roleEngine.Execute(builders);
            }
        }
    }

    internal static void UpdateManagerWatchNamespace(IFileSystem fileSystem, bool namespaced)
    {
        if (!fileSystem.FileExists(ManagerManifestPath))
        {
            return;
        }

        var content = fileSystem.ReadAllText(ManagerManifestPath);
        var usesCrLf = content.Contains("\r\n", StringComparison.Ordinal);
        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal);

        const string watchNamespaceEntry = """
                    - name: WATCH_NAMESPACE
                      valueFrom:
                        fieldRef:
                          fieldPath: metadata.namespace
            """;

        if (namespaced)
        {
            if (normalized.Contains("name: WATCH_NAMESPACE", StringComparison.Ordinal))
            {
                return;
            }

            if (normalized.Contains("        env:\n", StringComparison.Ordinal))
            {
                normalized = normalized.Replace(
                    "        env:\n",
                    $"        env:\n{watchNamespaceEntry}\n",
                    StringComparison.Ordinal);
            }
            else if (normalized.Contains("        name: manager\n", StringComparison.Ordinal))
            {
                normalized = normalized.Replace(
                    "        name: manager\n",
                    $"        name: manager\n        env:\n{watchNamespaceEntry}\n",
                    StringComparison.Ordinal);
            }
            else
            {
                return;
            }
        }
        else
        {
            if (!normalized.Contains("name: WATCH_NAMESPACE", StringComparison.Ordinal))
            {
                return;
            }

            var blockWithEnv = $"        env:\n{watchNamespaceEntry}\n";
            var entryOnly = $"{watchNamespaceEntry}\n";

            // Only remove the `env:` header if WATCH_NAMESPACE was the sole env entry (next line is not another `- name:`).
            var blockIdx = normalized.IndexOf(blockWithEnv, StringComparison.Ordinal);
            if (blockIdx >= 0)
            {
                var afterBlock = normalized[(blockIdx + blockWithEnv.Length)..];
                if (!afterBlock.StartsWith("        - ", StringComparison.Ordinal))
                {
                    normalized = normalized[..blockIdx] + afterBlock;
                }
                else
                {
                    normalized = normalized.Replace(entryOnly, string.Empty, StringComparison.Ordinal);
                }
            }
            else
            {
                normalized = normalized.Replace(entryOnly, string.Empty, StringComparison.Ordinal);
            }
        }

        var finalContent = usesCrLf ? normalized.Replace("\n", "\r\n", StringComparison.Ordinal) : normalized;
        fileSystem.WriteAllText(ManagerManifestPath, finalContent);
    }
}
