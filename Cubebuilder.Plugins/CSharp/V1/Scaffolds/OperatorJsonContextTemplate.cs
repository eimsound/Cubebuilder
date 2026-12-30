using Cubebuilder.Core.Machinery;
using Cubebuilder.Core.Model;
using KubeMachinery.Schema;

namespace Cubebuilder.Plugins.CSharp.V1.Scaffolds;

internal sealed class OperatorJsonContextTemplate : TemplateBase
{
    internal const string ContextPath = "Serialization/OperatorJsonContext.cs";
    internal const string GenerationOptions = """
        [JsonSourceGenerationOptions(
            PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            UseStringEnumConverter = true)]
        """;

    public bool Force { get; init; }

    public override void SetTemplateDefaults()
    {
        Path = ContextPath;
        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        TemplateBody = $$"""
            using System.Runtime.CompilerServices;
            using System.Text.Json.Serialization;
            using KubeMachinery.Serialization;

            {{GenerationOptions}}
            [JsonSerializable(typeof(k8s.Models.V1ObjectMeta))]
            internal partial class OperatorJsonContext : JsonSerializerContext
            {
                [ModuleInitializer]
                internal static void Initialize()
                {
                    KubeJsonSerializer.RegisterTypeInfoResolver(Default);
                    // +kubebuilder:scaffold:resolvers
                }
            }

            // +kubebuilder:scaffold:json
            """;
    }
}

/// <summary>Share the external type, list and scheme registration for API and webhook scaffolds.</summary>
internal sealed class OperatorJsonContextUpdater : InserterBase
{
    public OperatorJsonContextUpdater() => Path = OperatorJsonContextTemplate.ContextPath;

    public override IReadOnlyList<Marker> GetMarkers() => [Marker.For(Path, "json"), Marker.For(Path, "resolvers")];

    public override CodeFragmentsMap GetCodeFragments()
    {
        var resource = Resource ?? throw new InvalidOperationException("A resource is required.");
        var type = CSharpNaming.ExternalType(resource);
        var listType = $"KubeMachinery.Schema.CustomResourceList<{type}>";

        // Transitive types (e.g. IList<Widget>) also share short names across API versions.
        // Keep each graph in a separate context. Escape underscores before joining segments
        // with '_' followed by an identifier start (which cannot be a digit).
        var identifier = type.Replace("global::", "").Replace("@", "").Replace("_", "_0").Replace('.', '_');
        var context = $"OperatorJsonContext_{identifier}";
        return new CodeFragmentsMap
        {
            { Marker.For(Path, "json"), $$"""
                {{OperatorJsonContextTemplate.GenerationOptions}}
                [JsonSerializable(typeof({{type}}))]
                [JsonSerializable(typeof({{listType}}))]
                internal partial class {{context}} : JsonSerializerContext { }
                """ },
            { Marker.For(Path, "resolvers"), $"KubeJsonSerializer.RegisterTypeInfoResolver({context}.Default);" }
        };
    }

    internal static void RegisterScheme(CodeFragmentsMap map, Resource resource, bool namespaced)
    {
        var gvk = resource.Gvk.ToGroupVersionKind();
        var type = CSharpNaming.ExternalType(resource);
        var scope = namespaced ? ResourceScope.Namespaced : ResourceScope.Cluster;
        map.Add(Marker.For(CSharpPluginConstants.ProgramPath, "scheme"),
            $"scheme.AddKnownType<{type}>(new GroupVersionKind(\"{gvk.Group}\", \"{gvk.Version}\", \"{gvk.Kind}\"), \"{resource.Plural}\", ResourceScope.{scope});");
    }
}
