using Cubebuilder.Core.Config;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;
using Cubebuilder.Plugins.Optional.Grafana.V1Alpha.Scaffolds;
using KubeMachinery.FileSystem;

namespace Cubebuilder.Plugins.Optional.Grafana.V1Alpha;

/// <summary>
/// Persisted configuration marker for <see cref="GrafanaV1AlphaPlugin"/> stored in the <c>PROJECT</c> file.
/// </summary>
public sealed class GrafanaPluginConfig
{
}

/// <summary>
/// Optional Grafana v1-alpha plugin that scaffolds Prometheus-backed Grafana dashboards for controller metrics.
/// </summary>
public sealed class GrafanaV1AlphaPlugin : IInitPlugin, IEditPlugin, IDescribablePlugin
{
    public const string PluginName = "grafana.cubebuilder.io";

    private static readonly PluginVersion PluginVer = new(1, Stage.Alpha);
    private static readonly IReadOnlyList<ProjectVersion> SupportedVersions = [ProjectVersion.V3];

    public string Name => PluginName;

    public PluginVersion Version => PluginVer;

    public IReadOnlyList<ProjectVersion> SupportedProjectVersions => SupportedVersions;

    public string Description => "Generates Grafana Dashboards for metrics";

    public IInitSubcommand GetInitSubcommand() => new GrafanaInitSubcommand(this);

    public IEditSubcommand GetEditSubcommand() => new GrafanaEditSubcommand(this);
}

internal abstract class GrafanaSubcommandBase(GrafanaV1AlphaPlugin plugin) : ISubcommand
{
    protected GrafanaV1AlphaPlugin Plugin { get; } = plugin;
    protected IConfig? Config { get; private set; }

    public void InjectConfig(IConfig config)
    {
        Config = config ?? throw new ArgumentNullException(nameof(config));
    }

    public virtual void UpdateMetadata(CommandMetadata cliMeta, SubcommandMetadata subcmdMeta)
    {
        subcmdMeta.Description = "Generate Grafana dashboards to visualize controller-runtime, resource, and custom metrics.";
    }

    public void Scaffold(IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);

        if (Config is not null)
        {
            var key = PluginKey.GetPluginKeyForConfig(Config.PluginChain, Plugin);
            Config.EncodePluginConfig(key, new GrafanaPluginConfig());
        }

        var scaffolder = new GrafanaScaffolder();
        scaffolder.Scaffold(fileSystem);
    }
}

internal sealed class GrafanaInitSubcommand(GrafanaV1AlphaPlugin plugin) : GrafanaSubcommandBase(plugin), IInitSubcommand
{
    public override void UpdateMetadata(CommandMetadata cliMeta, SubcommandMetadata subcmdMeta)
    {
        base.UpdateMetadata(cliMeta, subcmdMeta);
        var key = PluginKey.KeyFor(Plugin);
        subcmdMeta.Examples = $"""
              # Initialize a project with Grafana dashboards
              {cliMeta.CommandName} init --plugins=csharp/v1,{key}
            """;
    }
}

internal sealed class GrafanaEditSubcommand(GrafanaV1AlphaPlugin plugin) : GrafanaSubcommandBase(plugin), IEditSubcommand
{
    public override void UpdateMetadata(CommandMetadata cliMeta, SubcommandMetadata subcmdMeta)
    {
        base.UpdateMetadata(cliMeta, subcmdMeta);
        var key = PluginKey.KeyFor(Plugin);
        subcmdMeta.Examples = $"""
              # Add or regenerate Grafana dashboards (including custom metrics panels)
              {cliMeta.CommandName} edit --plugins={key}
            """;
    }
}
