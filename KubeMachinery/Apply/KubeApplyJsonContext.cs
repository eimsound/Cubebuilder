using System.Text.Json.Serialization;
using KubeMachinery.Serialization;

namespace KubeMachinery.Apply;

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(TypeMetaApplyConfiguration))]
[JsonSerializable(typeof(ObjectMetaApplyConfiguration))]
[JsonSerializable(typeof(OwnerReferenceApplyConfiguration))]
[JsonSerializable(typeof(ConditionApplyConfiguration))]
[JsonSerializable(typeof(LabelSelectorApplyConfiguration))]
[JsonSerializable(typeof(LabelSelectorRequirementApplyConfiguration))]
internal sealed partial class KubeApplyJsonContext : JsonSerializerContext
{
    private static int _registered;

    internal static void EnsureRegistered()
    {
        if (Volatile.Read(ref _registered) != 0)
        {
            return;
        }

        KubeJsonSerializer.RegisterTypeInfoResolver(Default);
        Volatile.Write(ref _registered, 1);
    }
}
