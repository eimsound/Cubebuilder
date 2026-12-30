using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Cubebuilder.Plugins.CSharp;
using Cubebuilder.Plugins.CSharp.DeployImage.V1Alpha1;
using Cubebuilder.Plugins.Optional.AutoUpdate.V1Alpha;
using Cubebuilder.Plugins.Optional.Grafana.V1Alpha;
using Cubebuilder.Plugins.Optional.Helm.V2Alpha;
using KubeMachinery.Serialization;

namespace Cubebuilder.Plugins.Serialization;

/// <summary>
/// Source-generated System.Text.Json context for all <c>Cubebuilder.Plugins</c>
/// persisted plugin configuration and custom YAML/JSON DTO types (Native AOT compatible).
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(CSharpProjectSettings))]
[JsonSerializable(typeof(DeployImagePluginConfig))]
[JsonSerializable(typeof(DeployImageResourceConfig))]
[JsonSerializable(typeof(List<DeployImageResourceConfig>))]
[JsonSerializable(typeof(DeployImageResourceOptions))]
[JsonSerializable(typeof(HelmPluginConfig))]
[JsonSerializable(typeof(GrafanaPluginConfig))]
[JsonSerializable(typeof(AutoUpdatePluginConfig))]
[JsonSerializable(typeof(CustomMetricsConfig))]
[JsonSerializable(typeof(CustomMetricItem))]
[JsonSerializable(typeof(List<CustomMetricItem>))]
internal partial class CubebuilderPluginsJsonContext : JsonSerializerContext;

internal static class CubebuilderPluginsJsonRegistration
{
    [ModuleInitializer]
    [SuppressMessage(
        "Usage",
        "CA2255:The 'ModuleInitializer' attribute should not be used in libraries",
        Justification = "Automatically registers CubebuilderPluginsJsonContext with KubeJsonSerializer for Native AOT compatibility.")]
    internal static void Register()
    {
        KubeJsonSerializer.RegisterTypeInfoResolver(CubebuilderPluginsJsonContext.Default);
    }
}
