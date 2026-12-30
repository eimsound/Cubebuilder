using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using KubeMachinery.Serialization;

namespace Cubebuilder.Core.Tests;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(ConfigTests.SamplePluginConfig))]
[JsonSerializable(typeof(ConfigTests.HelmWirePluginConfig))]
[JsonSerializable(typeof(ConfigTests.EmptyPluginConfig))]
internal partial class CubebuilderCoreTestJsonContext : JsonSerializerContext;

internal static class CubebuilderCoreTestJsonRegistration
{
    [ModuleInitializer]
    [SuppressMessage(
        "Usage",
        "CA2255:The 'ModuleInitializer' attribute should not be used in libraries",
        Justification = "Registers test-only plugin config DTOs with KubeJsonSerializer for AOT-compatible serialization.")]
    internal static void Register()
    {
        KubeJsonSerializer.RegisterTypeInfoResolver(CubebuilderCoreTestJsonContext.Default);
    }
}
