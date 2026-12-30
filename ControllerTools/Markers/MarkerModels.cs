using System.Text.Json.Serialization;
using KubeMachinery.Schema;

namespace ControllerTools.Markers;

public sealed class ObjectMarkerInfo
{
    public bool? Root { get; set; }
    public bool? GenerateDeepCopy { get; set; }
    internal bool? LegacyGenerateDeepCopy { get; set; }
    internal bool? LegacyIsObject { get; set; }
}

public sealed class GenClientMarkerInfo
{
    public bool GenerateClient { get; set; }
    public bool NonNamespaced { get; set; }
    public bool NoStatus { get; set; }
    public bool NoVerbs { get; set; }
    public bool ReadOnly { get; set; }
    public List<string> OnlyVerbs { get; } = [];
    public List<string> SkipVerbs { get; } = [];
}

public sealed class ResourceMarkerInfo
{
    public string? Group { get; set; }
    public string? Version { get; set; }
    public string? Kind { get; set; }
    /// <summary>The explicit <c>plural</c>, kept separate from <see cref="Path"/> so both feed the shared plural resolution.</summary>
    public string? Plural { get; set; }
    public string? Singular { get; set; }
    public ResourceScope? Scope { get; set; }
    public List<string> ShortNames { get; } = [];
    public List<string> Categories { get; } = [];
    public string? Path { get; set; }
}

public sealed class ScaleSubresourceInfo
{
    public string SpecReplicasPath { get; set; } = string.Empty;
    public string StatusReplicasPath { get; set; } = string.Empty;
    public string? LabelSelectorPath { get; set; }
}

public sealed record PrintColumnInfo
{
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string JsonPath { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? Format { get; set; }
    public int Priority { get; set; }
}

public sealed record XValidationRuleInfo
{
    public string Rule { get; set; } = string.Empty;
    public string? Message { get; set; }
    public string? MessageExpression { get; set; }
    public string? Reason { get; set; }
    public string? FieldPath { get; set; }
    public bool? OptionalOldSelf { get; set; }
}

public sealed class ValidationMarkerInfo
{
    public double? Minimum { get; set; }
    public double? Maximum { get; set; }
    public bool? ExclusiveMinimum { get; set; }
    public bool? ExclusiveMaximum { get; set; }
    public double? MultipleOf { get; set; }
    public int? MinLength { get; set; }
    public int? MaxLength { get; set; }
    public string? Pattern { get; set; }
    public int? MinItems { get; set; }
    public int? MaxItems { get; set; }
    public bool? UniqueItems { get; set; }
    public int? MinProperties { get; set; }
    public int? MaxProperties { get; set; }
    public string? Format { get; set; }
    public string? Type { get; set; }
    public bool? Optional { get; set; }
    public bool? Required { get; set; }
    public bool MarkedOptional { get; set; }
    public bool MarkedRequired { get; set; }
    public bool IsK8sRequired { get; set; }
    public bool IsImmutable { get; set; }
    public bool? Nullable { get; set; }
    public bool? PreserveUnknownFields { get; set; }
    public bool? EmbeddedResource { get; set; }
    public bool? IntOrString { get; set; }
    public bool? Schemaless { get; set; }
    public string? ListType { get; set; }
    public List<string> ListMapKeys { get; } = [];
    public string? MapType { get; set; }
    public string? StructType { get; set; }
    public List<object?>? EnumValues { get; set; }
    public bool HasDefault { get; set; }
    public bool HasKubebuilderDefault { get; set; }
    public object? DefaultValue { get; set; }
    public List<XValidationRuleInfo> XValidations { get; } = [];
    public string? Title { get; set; }
    public bool HasExample { get; set; }
    public object? ExampleValue { get; set; }
    public ExternalDocsInfo? ExternalDocs { get; set; }
    public List<List<string>> AtMostOneOf { get; } = [];
    public List<List<string>> ExactlyOneOf { get; } = [];
    public List<List<string>> AtLeastOneOf { get; } = [];

    /// <summary>Constraints from <c>+kubebuilder:validation:items:*</c>, applied to the array item schema.</summary>
    public ValidationMarkerInfo? Items { get; set; }
}

public sealed record ExternalDocsInfo(string Url, string? Description);

public sealed class RbacRuleInfo
{
    /// <summary>Source position of the declaring marker or attribute, in <c>file:line</c> form.</summary>
    public string Location { get; init; } = string.Empty;
    public List<string> Groups { get; } = [];
    public List<string> Resources { get; } = [];
    public List<string> Verbs { get; } = [];
    public List<string> ResourceNames { get; } = [];
    public List<string> Urls { get; } = [];
    public string? Namespace { get; set; }
    public string? RoleName { get; set; }
}

public sealed class WebhookMarkerInfo
{
    /// <summary>Source position of the declaring marker or attribute, in <c>file:line</c> form.</summary>
    public string Location { get; init; } = string.Empty;
    public string? Path { get; set; }
    public string? Url { get; set; }
    public bool Mutating { get; set; }
    public string FailurePolicy { get; set; } = "Fail";
    public string SideEffects { get; set; } = "None";
    public List<string> Groups { get; } = [];
    public List<string> Resources { get; } = [];
    public List<string> Verbs { get; } = [];
    public List<string> Versions { get; } = [];
    public string Name { get; set; } = string.Empty;
    public List<string> AdmissionReviewVersions { get; } = [];
    public string? MatchPolicy { get; set; }
    public string? ReinvocationPolicy { get; set; }
    public int? TimeoutSeconds { get; set; }
    public string? ServiceName { get; set; }
    public string? ServiceNamespace { get; set; }
    public int? ServicePort { get; set; }
    public List<string> WebhookVersions { get; } = [];
    public string? Patch { get; set; }
}

public sealed class WebhookConfigurationMarkerInfo
{
    public string Location { get; init; } = string.Empty;
    public bool Mutating { get; set; }
    public string? Name { get; set; }
}

public sealed class TypeMarkerMetadata
{
    public ObjectMarkerInfo? Object { get; set; }
    public ResourceMarkerInfo? Resource { get; set; }
    public bool? ApplyConfigGenerate { get; set; }
    public string? ApplyConfigOutputPackage { get; set; }
    public GenClientMarkerInfo? GenClient { get; set; }

    /// <summary>Values from KubernetesClient's <c>[KubernetesEntity]</c>, used as fallbacks exactly as <c>Scheme</c> does.</summary>
    public ResourceMarkerInfo? Entity { get; set; }
    public bool IsStorageVersion { get; set; }
    public bool IsSkipVersion { get; set; }
    public bool IsUnservedVersion { get; set; }
    public bool IsDeprecated { get; set; }
    public string? DeprecationWarning { get; set; }
    public bool HasStatusSubresource { get; set; }
    public ScaleSubresourceInfo? ScaleSubresource { get; set; }
    public List<PrintColumnInfo> PrintColumns { get; } = [];
    public List<string> SelectableFields { get; } = [];
    public Dictionary<string, string> Annotations { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Labels { get; } = new(StringComparer.Ordinal);
    public ValidationMarkerInfo Validation { get; } = new();
    public List<RbacRuleInfo> RbacRules { get; } = [];
    public List<WebhookMarkerInfo> Webhooks { get; } = [];
    public string? Description { get; set; }
}

public sealed class PropertyMarkerMetadata
{
    public string? JsonName { get; set; }
    public bool JsonIgnored { get; set; }
    public JsonIgnoreCondition? JsonIgnoreCondition { get; set; }
    public bool HasJsonRequired { get; set; }
    public bool HasJsonConverter { get; set; }
    public bool IsExtensionData { get; set; }
    public string? Description { get; set; }
    public ValidationMarkerInfo Validation { get; } = new();
    public bool IsRequiredModifier { get; set; }
    public bool IsNullableAnnotation { get; set; }
}
