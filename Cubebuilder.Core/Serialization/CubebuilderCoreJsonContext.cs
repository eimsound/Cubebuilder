using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Cubebuilder.Core.Config;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;
using KubeMachinery.Serialization;

namespace Cubebuilder.Core.Serialization;

/// <summary>
/// Source-generated System.Text.Json context for all <c>Cubebuilder.Core</c> configuration,
/// resource model, and external plugin protocol wire types (Native AOT compatible).
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(ConfigV3.ConfigV3WireDto))]
[JsonSerializable(typeof(ConfigV3.ResourceWireDto))]
[JsonSerializable(typeof(YamlConfigStore.VersionProbe))]
[JsonSerializable(typeof(ProjectVersion))]
[JsonSerializable(typeof(Resource))]
[JsonSerializable(typeof(Gvk))]
[JsonSerializable(typeof(ResourceApi))]
[JsonSerializable(typeof(ResourceWebhooks))]
[JsonSerializable(typeof(ControllerEntry))]
[JsonSerializable(typeof(List<ControllerEntry>))]
[JsonSerializable(typeof(Stage))]
[JsonSerializable(typeof(StageKind))]
[JsonSerializable(typeof(PluginRequest))]
[JsonSerializable(typeof(PluginResponse))]
[JsonSerializable(typeof(PluginUniverse))]
[JsonSerializable(typeof(PluginError))]
[JsonSerializable(typeof(List<PluginError>))]
[JsonSerializable(typeof(ExternalPluginFlag))]
[JsonSerializable(typeof(List<ExternalPluginFlag>))]
[JsonSerializable(typeof(SubcommandMetadata))]
[JsonSerializable(typeof(CommandMetadata))]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonArray))]
[JsonSerializable(typeof(JsonValue))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, JsonNode?>))]
[JsonSerializable(typeof(List<string>))]
internal partial class CubebuilderCoreJsonContext : JsonSerializerContext;

internal static class CubebuilderCoreJsonRegistration
{
    [ModuleInitializer]
    [SuppressMessage(
        "Usage",
        "CA2255:The 'ModuleInitializer' attribute should not be used in libraries",
        Justification = "Automatically registers CubebuilderCoreJsonContext with KubeJsonSerializer for Native AOT compatibility.")]
    internal static void Register()
    {
        KubeJsonSerializer.RegisterTypeInfoResolver(CubebuilderCoreJsonContext.Default);
    }
}
