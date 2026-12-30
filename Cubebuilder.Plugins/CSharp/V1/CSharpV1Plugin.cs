using Cubebuilder.Core.Config;
using Cubebuilder.Core.Plugin;
using Cubebuilder.Plugins.Common.Kustomize.V2;

namespace Cubebuilder.Plugins.CSharp.V1;

/// <summary>
/// C#/.NET operator scaffolding plugin (<c>csharp.cubebuilder.io/v1</c>), C# equivalent of <c>go.kubebuilder.io/v4</c>.
/// </summary>
public sealed class CSharpV1Plugin : IFullPlugin, IDescribablePlugin
{
    public const string PluginName = CSharpPluginConstants.DefaultNameQualifier;

    public static readonly PluginVersion PluginVersion = new(1);

    private static readonly ProjectVersion[] SupportedVersions = [ProjectVersion.V3];

    public static PluginBundle CreateDefaultBundle() =>
        new(PluginName, PluginVersion, [new KustomizeV2Plugin(), new BaseCSharpV1Plugin()],
            "Default scaffold (csharp/v1 + kustomize/v2)");

    public string Name => PluginName;

    public PluginVersion Version => PluginVersion;

    public IReadOnlyList<ProjectVersion> SupportedProjectVersions => SupportedVersions;

    public string Description => "C#/.NET operator scaffold (csharp/v1)";

    public IInitSubcommand GetInitSubcommand() => new CSharpV1InitSubcommand();

    public ICreateApiSubcommand GetCreateApiSubcommand() => new CSharpV1CreateApiSubcommand();

    public ICreateWebhookSubcommand GetCreateWebhookSubcommand() => new CSharpV1CreateWebhookSubcommand();

    public IEditSubcommand GetEditSubcommand() => new CSharpV1EditSubcommand();
}
