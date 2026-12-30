using System.Text.Json.Serialization;
using Cubebuilder.Core.Config;
using Cubebuilder.Core.Machinery;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;
using Cubebuilder.Plugins.Optional.AutoUpdate.V1Alpha.Templates;
using KubeMachinery.FileSystem;

namespace Cubebuilder.Plugins.Optional.AutoUpdate.V1Alpha;

/// <summary>
/// Persisted configuration for <see cref="AutoUpdateV1AlphaPlugin"/> stored in the <c>PROJECT</c> file.
/// </summary>
public sealed class AutoUpdatePluginConfig
{
    [JsonPropertyName("useGhModels")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool UseGhModels { get; set; }
}

/// <summary>
/// Optional AutoUpdate v1-alpha plugin that scaffolds a GitHub Actions workflow running <c>cubebuilder alpha update</c>.
/// </summary>
public sealed class AutoUpdateV1AlphaPlugin : IInitPlugin, IEditPlugin, IDescribablePlugin
{
    public const string PluginName = "autoupdate.cubebuilder.io";

    private static readonly PluginVersion PluginVer = new(1, Stage.Alpha);
    private static readonly IReadOnlyList<ProjectVersion> SupportedVersions = [ProjectVersion.V3];

    public string Name => PluginName;

    public PluginVersion Version => PluginVer;

    public IReadOnlyList<ProjectVersion> SupportedProjectVersions => SupportedVersions;

    public string Description => "Proposes Cubebuilder scaffold updates via GitHub Actions";

    public IInitSubcommand GetInitSubcommand() => new AutoUpdateInitSubcommand(this);

    public IEditSubcommand GetEditSubcommand() => new AutoUpdateEditSubcommand(this);
}

internal abstract class AutoUpdateSubcommandBase(AutoUpdateV1AlphaPlugin plugin) : ISubcommand
{
    protected AutoUpdateV1AlphaPlugin Plugin { get; } = plugin;
    protected IConfig? Config { get; private set; }
    private bool _useGhModels;

    public void BindFlags(PluginFlagSet flags)
    {
        flags.AddBool(
            "use-gh-models",
            defaultValue: false,
            description: "Include --use-gh-models flag and models: read permission in the auto-update workflow",
            onSet: v => _useGhModels = v);
    }

    public void InjectConfig(IConfig config)
    {
        Config = config ?? throw new ArgumentNullException(nameof(config));
    }

    public virtual void UpdateMetadata(CommandMetadata cliMeta, SubcommandMetadata subcmdMeta)
    {
        subcmdMeta.Description = "Scaffolds a GitHub Actions workflow (.github/workflows/auto_update.yml) that runs 'cubebuilder alpha update' on a schedule.";
    }

    public void Scaffold(IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);

        if (Config is not null)
        {
            var key = PluginKey.GetPluginKeyForConfig(Config.PluginChain, Plugin);
            Config.EncodePluginConfig(key, new AutoUpdatePluginConfig { UseGhModels = _useGhModels });
        }

        var engine = new ScaffoldEngine(fileSystem, Config);
        engine.Execute(new AutoUpdateWorkflowTemplate { UseGhModels = _useGhModels });
    }
}

internal sealed class AutoUpdateInitSubcommand(AutoUpdateV1AlphaPlugin plugin) : AutoUpdateSubcommandBase(plugin), IInitSubcommand
{
    public override void UpdateMetadata(CommandMetadata cliMeta, SubcommandMetadata subcmdMeta)
    {
        base.UpdateMetadata(cliMeta, subcmdMeta);
        var key = PluginKey.KeyFor(Plugin);
        subcmdMeta.Examples = $"""
              # Initialize a project with the AutoUpdate GitHub Actions workflow
              {cliMeta.CommandName} init --plugins=csharp/v1,{key} --use-gh-models
            """;
    }
}

internal sealed class AutoUpdateEditSubcommand(AutoUpdateV1AlphaPlugin plugin) : AutoUpdateSubcommandBase(plugin), IEditSubcommand
{
    public override void UpdateMetadata(CommandMetadata cliMeta, SubcommandMetadata subcmdMeta)
    {
        base.UpdateMetadata(cliMeta, subcmdMeta);
        var key = PluginKey.KeyFor(Plugin);
        subcmdMeta.Examples = $"""
              # Add or update the AutoUpdate GitHub Actions workflow
              {cliMeta.CommandName} edit --plugins={key} --use-gh-models
            """;
    }
}
