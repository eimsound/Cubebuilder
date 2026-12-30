using Cubebuilder.Core.Config;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;

namespace Cubebuilder.Plugins.CSharp.DeployImage.V1Alpha1;

/// <summary>
/// C# deploy-image scaffolding plugin (<c>deploy-image.csharp.cubebuilder.io/v1-alpha</c>),
/// C# equivalent of <c>deploy-image.go.kubebuilder.io/v1-alpha</c>.
/// </summary>
public sealed class DeployImageV1Alpha1Plugin : ICreateApiPlugin, IDescribablePlugin
{
    public const string PluginName = "deploy-image." + CSharpPluginConstants.DefaultNameQualifier;

    public static readonly PluginVersion PluginVersion = new(1, Stage.Alpha);

    public static readonly string CanonicalPluginKey = PluginKey.Key(PluginName, PluginVersion);

    private static readonly ProjectVersion[] SupportedVersions = [ProjectVersion.V3];

    public string Name => PluginName;

    public PluginVersion Version => PluginVersion;

    public IReadOnlyList<ProjectVersion> SupportedProjectVersions => SupportedVersions;

    public string Description =>
        "Scaffolds a C# CRD and Deployment-managing controller for an image-based operand (deploy-image/v1-alpha)";

    public ICreateApiSubcommand GetCreateApiSubcommand() => new DeployImageCreateApiSubcommand();
}
