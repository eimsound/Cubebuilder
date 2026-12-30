using System.Text.Json.Serialization;
using Cubebuilder.Core.Config;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;
using Cubebuilder.Plugins.Optional.Helm.V2Alpha.Scaffolds;
using KubeMachinery.FileSystem;

namespace Cubebuilder.Plugins.Optional.Helm.V2Alpha;

/// <summary>
/// Persisted configuration for <see cref="HelmV2AlphaPlugin"/> stored under <c>plugins</c> in the <c>PROJECT</c> file.
/// </summary>
public sealed class HelmPluginConfig
{
    [JsonPropertyName("manifests")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string ManifestsFile { get; set; } = string.Empty;

    [JsonPropertyName("output")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string OutputDir { get; set; } = string.Empty;
}

/// <summary>
/// Optional Helm v2-alpha plugin that converts multi-document Kubernetes manifests into a templated Helm chart.
/// </summary>
public sealed class HelmV2AlphaPlugin : IEditPlugin, IDescribablePlugin
{
    public const string PluginName = "helm.cubebuilder.io";
    public const string DefaultManifestsFile = "dist/install.yaml";
    public const string DefaultOutputDir = "dist";

    private static readonly PluginVersion PluginVer = new(2, Stage.Alpha);
    private static readonly IReadOnlyList<ProjectVersion> SupportedVersions = [ProjectVersion.V3];

    public string Name => PluginName;

    public PluginVersion Version => PluginVer;

    public IReadOnlyList<ProjectVersion> SupportedProjectVersions => SupportedVersions;

    public string Description => "Generates a Helm chart for project distribution";

    public IEditSubcommand GetEditSubcommand() => new HelmEditSubcommand(this);
}

internal sealed class HelmEditSubcommand(HelmV2AlphaPlugin plugin) : IEditSubcommand
{
    private readonly HelmV2AlphaPlugin _plugin = plugin;
    private IConfig? _config;
    private string _manifestsFile = HelmV2AlphaPlugin.DefaultManifestsFile;
    private string _outputDir = HelmV2AlphaPlugin.DefaultOutputDir;
    private bool _force;

    public void UpdateMetadata(CommandMetadata cliMeta, SubcommandMetadata subcmdMeta)
    {
        var pluginKey = PluginKey.KeyFor(_plugin);
        subcmdMeta.Description = "Generate a Helm chart from your project's Kustomize output manifests.";
        subcmdMeta.Examples = $"""
              # Generate Helm chart from default manifests ({HelmV2AlphaPlugin.DefaultManifestsFile}) to {HelmV2AlphaPlugin.DefaultOutputDir}/chart/
              {cliMeta.CommandName} edit --plugins={pluginKey}

              # Generate Helm chart from a custom manifests file into a custom output directory
              {cliMeta.CommandName} edit --plugins={pluginKey} --manifests=path/to/install.yaml --output-dir=charts --force
            """;
    }

    public void BindFlags(PluginFlagSet flags)
    {
        flags.AddString(
            "manifests",
            defaultValue: HelmV2AlphaPlugin.DefaultManifestsFile,
            description: "Path to the YAML file containing Kubernetes manifests from kustomize output",
            onSet: v => _manifestsFile = string.IsNullOrWhiteSpace(v) ? HelmV2AlphaPlugin.DefaultManifestsFile : v);

        flags.AddString(
            "output-dir",
            defaultValue: HelmV2AlphaPlugin.DefaultOutputDir,
            description: "Output directory for the generated Helm chart",
            onSet: v => _outputDir = string.IsNullOrWhiteSpace(v) ? HelmV2AlphaPlugin.DefaultOutputDir : v);

        flags.AddBool(
            "force",
            defaultValue: false,
            description: "If set, regenerate all chart files except Chart.yaml",
            onSet: v => _force = v);
    }

    public void InjectConfig(IConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    public void Scaffold(IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        if (_config is null)
        {
            throw new InvalidOperationException("Configuration must be injected before scaffolding.");
        }

        var scaffolder = new HelmChartScaffolder(_config, _manifestsFile, _outputDir, _force);
        scaffolder.Scaffold(fileSystem);

        var key = PluginKey.GetPluginKeyForConfig(_config.PluginChain, _plugin);
        var pluginCfg = new HelmPluginConfig
        {
            ManifestsFile = _manifestsFile,
            OutputDir = _outputDir
        };
        _config.EncodePluginConfig(key, pluginCfg);
    }
}
