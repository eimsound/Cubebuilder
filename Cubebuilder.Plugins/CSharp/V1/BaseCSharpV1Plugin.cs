using Cubebuilder.Core.Config;
using Cubebuilder.Core.Plugin;

namespace Cubebuilder.Plugins.CSharp.V1;

/// <summary>
/// Standalone C#/.NET scaffolding plugin wrapper registered under <c>base.csharp.cubebuilder.io/v1</c>
/// (without Kustomize manifests), avoiding key collision with the default <c>csharp.cubebuilder.io/v1</c> bundle.
/// </summary>
public sealed class BaseCSharpV1Plugin : IFullPlugin, IDescribablePlugin
{
    public const string PluginName = "base." + CSharpV1Plugin.PluginName;

    private readonly CSharpV1Plugin _inner = new();

    public string Name => PluginName;

    public PluginVersion Version => _inner.Version;

    public IReadOnlyList<ProjectVersion> SupportedProjectVersions => _inner.SupportedProjectVersions;

    public string Description => "C#/.NET operator scaffold without Kustomize manifests (base.csharp/v1)";

    public IInitSubcommand GetInitSubcommand() => _inner.GetInitSubcommand();

    public ICreateApiSubcommand GetCreateApiSubcommand() => _inner.GetCreateApiSubcommand();

    public ICreateWebhookSubcommand GetCreateWebhookSubcommand() => _inner.GetCreateWebhookSubcommand();

    public IEditSubcommand GetEditSubcommand() => _inner.GetEditSubcommand();
}
