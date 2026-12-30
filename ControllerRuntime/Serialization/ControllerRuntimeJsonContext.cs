using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using ControllerRuntime.Conversion;
using ControllerRuntime.Webhook;
using KubeMachinery.Serialization;

namespace ControllerRuntime.Serialization;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(ExecCredential))]
[JsonSerializable(typeof(V1AdmissionReview))]
[JsonSerializable(typeof(V1AdmissionRequest))]
[JsonSerializable(typeof(V1AdmissionResponse))]
[JsonSerializable(typeof(AdmissionGroupVersionKind))]
[JsonSerializable(typeof(AdmissionGroupVersionResource))]
[JsonSerializable(typeof(AdmissionUserInfo))]
[JsonSerializable(typeof(ConversionReview))]
[JsonSerializable(typeof(ConversionRequest))]
[JsonSerializable(typeof(ConversionResponse))]
internal partial class ControllerRuntimeJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255 // Register wire metadata before any runtime entry point can serialize a review.
    [ModuleInitializer]
    internal static void Register() => KubeJsonSerializer.RegisterTypeInfoResolver(Default);
#pragma warning restore CA2255
}
