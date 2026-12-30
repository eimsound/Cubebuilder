using Microsoft.Extensions.Logging;
using Cubebuilder.Core.Config;
using Cubebuilder.Core.Plugin;
using Cubebuilder.Plugins.Common.Kustomize.V2;
using Cubebuilder.Plugins.CSharp.DeployImage.V1Alpha1;
using Cubebuilder.Plugins.CSharp.V1;
using Cubebuilder.Plugins.External;
using Cubebuilder.Plugins.Optional.AutoUpdate.V1Alpha;
using Cubebuilder.Plugins.Optional.Grafana.V1Alpha;
using Cubebuilder.Plugins.Optional.Helm.V2Alpha;
using KubeMachinery.FileSystem;

namespace Cubebuilder.Cli;

/// <summary>
/// Immutable configuration snapshot for <see cref="CubebuilderCli"/>.
/// </summary>
public sealed class CubebuilderCliOptions
{
    public string CommandName { get; init; } = "cubebuilder";

    public string Description { get; init; } =
        "CLI tool for building Kubernetes extensions and operators in C#/.NET.";

    public string Version { get; init; } = CubebuilderVersion.Current.FormatVersion();

    public string CliVersion { get; init; } = CubebuilderVersion.Current.CliVersion;

    public IReadOnlyDictionary<string, IPlugin> Plugins { get; init; } =
        new Dictionary<string, IPlugin>(StringComparer.Ordinal);

    public IReadOnlyDictionary<ProjectVersion, IReadOnlyList<string>> DefaultPlugins { get; init; } =
        new Dictionary<ProjectVersion, IReadOnlyList<string>>();

    public ProjectVersion DefaultProjectVersion { get; init; } = ProjectVersion.V3;

    public IFileSystem FileSystem { get; init; } = new OsFileSystem();

    private readonly IFileSystem? _pluginDiscoveryFileSystem;
    public IFileSystem PluginDiscoveryFileSystem
    {
        get => _pluginDiscoveryFileSystem ?? FileSystem;
        init => _pluginDiscoveryFileSystem = value;
    }

    public ILogger? Logger { get; init; }

    public TextWriter Stdout { get; init; } = Console.Out;

    public TextWriter Stderr { get; init; } = Console.Error;

    public bool EnableCompletion { get; init; } = true;

    public IGitCommandRunner GitRunner { get; init; } = ProcessGitCommandRunner.Instance;

    public bool DiscoverExternalPlugins { get; init; } = true;

    public string? ExternalPluginsPath { get; init; }

    public IExternalProcessRunner? ExternalProcessRunner { get; init; }

    /// <summary>
    /// Optional versioned scaffold hook invoked by <c>alpha update</c> to regenerate a project
    /// at a specific target CLI version (<c>(targetVersion, fileSystem) =&gt; exitCode</c>).
    /// </summary>
    public Func<string, IFileSystem, int>? VersionedScaffoldRunner { get; init; }

    /// <summary>
    /// Optional post-scaffold manifest/code regeneration hook invoked by <c>alpha update</c>
    /// (e.g., running <c>controller-gen</c> for CRDs, RBAC, webhooks, and DeepCopy) on each
    /// regenerated branch before the 3-way merge (<c>(fileSystem) =&gt; exitCode</c>).
    /// </summary>
    public Func<IFileSystem, int>? PostGenerateRunner { get; init; }

    internal IReadOnlyList<IPlugin> CollectAvailablePlugins()
    {
        var plugins = new Dictionary<string, IPlugin>(Plugins, StringComparer.Ordinal);

        if (DiscoverExternalPlugins)
        {
            try
            {
                var discovered = ExternalPluginDiscovery.DiscoverPlugins(
                    PluginDiscoveryFileSystem,
                    ExternalPluginsPath,
                    ExternalProcessRunner);

                foreach (var ext in discovered)
                {
                    plugins.TryAdd(PluginKey.KeyFor(ext), ext);
                }
            }
            catch (Exception ex)
            {
                Stderr.WriteLine($"Warning: failed to discover external plugins: {ex.Message}");
            }
        }

        return plugins.Values.ToArray();
    }

    internal CubebuilderCliOptions WithFileSystemOverride(IFileSystem fileSystem) => new()
    {
        CommandName = CommandName,
        Description = Description,
        Version = Version,
        CliVersion = CliVersion,
        Plugins = Plugins,
        DefaultPlugins = DefaultPlugins,
        DefaultProjectVersion = DefaultProjectVersion,
        FileSystem = fileSystem,
        PluginDiscoveryFileSystem = PluginDiscoveryFileSystem,
        Logger = Logger,
        Stdout = Stdout,
        Stderr = Stderr,
        EnableCompletion = EnableCompletion,
        GitRunner = GitRunner,
        DiscoverExternalPlugins = DiscoverExternalPlugins,
        ExternalPluginsPath = ExternalPluginsPath,
        ExternalProcessRunner = ExternalProcessRunner,
        VersionedScaffoldRunner = VersionedScaffoldRunner,
        PostGenerateRunner = PostGenerateRunner
    };
}

/// <summary>
/// Fluent builder for constructing a configured <see cref="CubebuilderCli"/> instance.
/// </summary>
public sealed class CubebuilderCliBuilder
{
    private string _commandName = "cubebuilder";
    private string _description = "CLI tool for building Kubernetes extensions and operators in C#/.NET.";
    private string _version = CubebuilderVersion.Current.FormatVersion();
    private string _cliVersion = CubebuilderVersion.Current.CliVersion;
    private readonly Dictionary<string, IPlugin> _plugins = new(StringComparer.Ordinal);
    private readonly Dictionary<ProjectVersion, IReadOnlyList<string>> _defaultPlugins = new();
    private ProjectVersion _defaultProjectVersion = ProjectVersion.V3;
    private IFileSystem _fileSystem = new OsFileSystem();
    private IFileSystem? _pluginDiscoveryFileSystem;
    private ILogger? _logger;
    private TextWriter _stdout = Console.Out;
    private TextWriter _stderr = Console.Error;
    private bool _enableCompletion = true;
    private IGitCommandRunner _gitRunner = ProcessGitCommandRunner.Instance;
    private bool _discoverExternalPlugins = true;
    private string? _externalPluginsPath;
    private IExternalProcessRunner? _externalProcessRunner;
    private Func<string, IFileSystem, int>? _versionedScaffoldRunner;
    private Func<IFileSystem, int>? _postGenerateRunner;

    public CubebuilderCliBuilder WithCommandName(string commandName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandName);
        _commandName = commandName.Trim();
        return this;
    }

    public CubebuilderCliBuilder WithDescription(string description)
    {
        ArgumentNullException.ThrowIfNull(description);
        _description = description;
        return this;
    }

    public CubebuilderCliBuilder WithVersion(string version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        _version = version;
        return this;
    }

    public CubebuilderCliBuilder WithCliVersion(string cliVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cliVersion);
        _cliVersion = cliVersion.Trim();
        return this;
    }

    public CubebuilderCliBuilder WithPlugins(params IPlugin[] plugins) =>
        WithPlugins((IEnumerable<IPlugin>)plugins);

    public CubebuilderCliBuilder WithPlugins(IEnumerable<IPlugin> plugins)
    {
        ArgumentNullException.ThrowIfNull(plugins);
        foreach (var plugin in plugins)
        {
            ArgumentNullException.ThrowIfNull(plugin);
            PluginKey.Validate(plugin);

            var key = PluginKey.KeyFor(plugin);
            if (_plugins.ContainsKey(key))
            {
                throw new InvalidOperationException($"Duplicate plugin registration for key '{key}'.");
            }

            _plugins[key] = plugin;
        }

        return this;
    }

    public CubebuilderCliBuilder WithDefaultPlugins(ProjectVersion projectVersion, params IPlugin[] plugins)
    {
        ArgumentNullException.ThrowIfNull(plugins);
        projectVersion.Validate();

        if (plugins.Length == 0)
        {
            throw new ArgumentException("At least one default plugin must be specified.", nameof(plugins));
        }

        var keys = new List<string>(plugins.Length);
        foreach (var plugin in plugins)
        {
            ArgumentNullException.ThrowIfNull(plugin);
            PluginKey.Validate(plugin);

            if (!PluginKey.SupportsVersion(plugin, projectVersion))
            {
                throw new InvalidOperationException(
                    $"Default plugin '{PluginKey.KeyFor(plugin)}' does not support project version '{projectVersion}'.");
            }

            var key = PluginKey.KeyFor(plugin);
            _plugins.TryAdd(key, plugin);
            keys.Add(key);
        }

        _defaultPlugins[projectVersion] = keys.ToArray();
        return this;
    }

    public CubebuilderCliBuilder WithDefaultProjectVersion(ProjectVersion projectVersion)
    {
        projectVersion.Validate();
        _defaultProjectVersion = projectVersion;
        return this;
    }

    public CubebuilderCliBuilder WithFileSystem(IFileSystem fileSystem)
    {
        _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        return this;
    }

    public CubebuilderCliBuilder WithPluginDiscoveryFileSystem(IFileSystem fileSystem)
    {
        _pluginDiscoveryFileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        return this;
    }

    public CubebuilderCliBuilder WithLogger(ILogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        return this;
    }

    public CubebuilderCliBuilder WithOutput(TextWriter stdout, TextWriter stderr)
    {
        _stdout = stdout ?? throw new ArgumentNullException(nameof(stdout));
        _stderr = stderr ?? throw new ArgumentNullException(nameof(stderr));
        return this;
    }

    public CubebuilderCliBuilder WithCompletion(bool enabled = true)
    {
        _enableCompletion = enabled;
        return this;
    }

    public CubebuilderCliBuilder WithGitRunner(IGitCommandRunner gitRunner)
    {
        _gitRunner = gitRunner ?? throw new ArgumentNullException(nameof(gitRunner));
        return this;
    }

    public CubebuilderCliBuilder WithExternalPlugins(
        string? pluginsPath = null,
        IExternalProcessRunner? processRunner = null,
        bool enabled = true)
    {
        _externalPluginsPath = pluginsPath;
        _externalProcessRunner = processRunner;
        _discoverExternalPlugins = enabled;
        return this;
    }

    public CubebuilderCliBuilder WithVersionedScaffoldRunner(Func<string, IFileSystem, int>? runner)
    {
        _versionedScaffoldRunner = runner;
        return this;
    }

    public CubebuilderCliBuilder WithPostGenerateRunner(Func<IFileSystem, int>? runner)
    {
        _postGenerateRunner = runner;
        return this;
    }

    public CubebuilderCli Build()
    {
        var options = new CubebuilderCliOptions
        {
            CommandName = _commandName,
            Description = _description,
            Version = _version,
            CliVersion = _cliVersion,
            Plugins = new Dictionary<string, IPlugin>(_plugins, StringComparer.Ordinal),
            DefaultPlugins = new Dictionary<ProjectVersion, IReadOnlyList<string>>(_defaultPlugins),
            DefaultProjectVersion = _defaultProjectVersion,
            FileSystem = _fileSystem,
            PluginDiscoveryFileSystem = _pluginDiscoveryFileSystem ?? _fileSystem,
            Logger = _logger,
            Stdout = _stdout,
            Stderr = _stderr,
            EnableCompletion = _enableCompletion,
            GitRunner = _gitRunner,
            DiscoverExternalPlugins = _discoverExternalPlugins,
            ExternalPluginsPath = _externalPluginsPath,
            ExternalProcessRunner = _externalProcessRunner,
            VersionedScaffoldRunner = _versionedScaffoldRunner,
            PostGenerateRunner = _postGenerateRunner
        };

        return new CubebuilderCli(options);
    }

    /// <summary>
    /// Creates a builder pre-populated with all built-in Cubebuilder plugins and defaults.
    /// </summary>
    public static CubebuilderCliBuilder CreateDefaultBuilder()
    {
        var defaultBundle = CSharpV1Plugin.CreateDefaultBundle();
        return new CubebuilderCliBuilder()
            .WithCommandName("cubebuilder")
            .WithVersion(CubebuilderVersion.Current.FormatVersion())
            .WithCliVersion(CubebuilderVersion.Current.CliVersion)
            .WithDefaultProjectVersion(ProjectVersion.V3)
            .WithDefaultPlugins(ProjectVersion.V3, defaultBundle)
            .WithPlugins(
                new BaseCSharpV1Plugin(),
                new KustomizeV2Plugin(),
                new DeployImageV1Alpha1Plugin(),
                new HelmV2AlphaPlugin(),
                new GrafanaV1AlphaPlugin(),
                new AutoUpdateV1AlphaPlugin())
            .WithCompletion(true);
    }
}
