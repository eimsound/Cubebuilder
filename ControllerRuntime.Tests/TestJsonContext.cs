using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using KubeMachinery.Serialization;

namespace ControllerRuntime.Tests;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(WidgetV1))]
[JsonSerializable(typeof(k8s.Models.Resourcev1ResourceClaim))]
[JsonSerializable(typeof(FakeApplyTests.ListWidget))]
[JsonSerializable(typeof(FakeClientSmdParityTests.Tree))]
[JsonSerializable(typeof(FakeCustomConversionTests.Widget))]
[JsonSerializable(typeof(FakeCustomConversionTests.ConvertedWidget))]
[JsonSerializable(typeof(FakeCustomConversionTests.WrappedWidget))]
[JsonSerializable(typeof(FakeCustomConversionTests.WrappedCollectionWidget))]
[JsonSerializable(typeof(FakeCustomConversionTests.Mode))]
[JsonSerializable(typeof(FakeCustomConversionTests.SchemalessConfigWidget))]
[JsonSerializable(typeof(FakeClientValidationTests.ScalableWidget))]
[JsonSerializable(typeof(ProductionHardeningTests.StreamingWidget))]
[JsonSerializable(typeof(ProductionHardeningTests.VersionedRoute))]
[JsonSerializable(typeof(ProductionHardeningTests.TrafficPolicy))]
[JsonSerializable(typeof(ProductionHardeningTests.ConfigMapAlias))]
[JsonSerializable(typeof(WebhooksAndConversionTests.MetadataSpoke))]
[JsonSerializable(typeof(WebhooksAndConversionTests.AnnotatingSpoke))]
[JsonSerializable(typeof(KubernetesApiClientAndInformerCacheTests.RequiredWidget))]
[JsonSerializable(typeof(WidgetV1Alpha1))]
[JsonSerializable(typeof(WebhooksAndConversionTests.ArrayWidget))]
[JsonSerializable(typeof(WebhooksAndConversionTests.WidgetV2Hub))]
internal partial class TestJsonContext : JsonSerializerContext
{
    [ModuleInitializer]
    internal static void Register() => KubeJsonSerializer.RegisterTypeInfoResolver(Default);
}
