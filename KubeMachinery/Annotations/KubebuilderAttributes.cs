using KubeMachinery.Schema;

namespace KubeMachinery.Annotations;

/// <summary>
/// Marks a type for Kubernetes object code generation (equivalent to +kubebuilder:object:root=true / +kubebuilder:object:generate=true).
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class KubebuilderObjectAttribute : Attribute
{
    public bool Root { get; set; } = true;
    public bool GenerateDeepCopy { get; set; } = true;
}

/// <summary>
/// Configures CRD metadata for a Kubernetes CustomResource (equivalent to +kubebuilder:resource:...).
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class KubebuilderResourceAttribute : Attribute
{
    public string? Group { get; set; }
    public string? Version { get; set; }
    public string? Kind { get; set; }
    public string? Plural { get; set; }
    public string? Singular { get; set; }
    private ResourceScope? _scope;
    public ResourceScope Scope { get => _scope ?? ResourceScope.Namespaced; set => _scope = value; }
    public ResourceScope? ScopeValue => _scope;
    public string[]? ShortNames { get; set; }
    public string[]? Categories { get; set; }
    public string? Path { get; set; }
}

/// <summary>
/// Marks this CRD version as the storage version (equivalent to +kubebuilder:storageversion).
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class KubebuilderStorageVersionAttribute : Attribute
{
}

/// <summary>
/// Marks a CRD version as unserved (equivalent to +kubebuilder:unservedversion).
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class KubebuilderUnservedVersionAttribute : Attribute
{
}

/// <summary>
/// Marks a CRD version as deprecated (equivalent to +kubebuilder:deprecatedversion).
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class KubebuilderDeprecatedVersionAttribute : Attribute
{
    public string? Warning { get; set; }
}

/// <summary>
/// Marks a CRD as skipping generation (equivalent to +kubebuilder:skipversion).
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class KubebuilderSkipVersionAttribute : Attribute
{
}

/// <summary>
/// Enables the /status subresource on the CRD (equivalent to +kubebuilder:subresource:status).
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class KubebuilderSubresourceStatusAttribute : Attribute
{
}

/// <summary>
/// Enables the /scale subresource on the CRD (equivalent to +kubebuilder:subresource:scale:...).
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class KubebuilderSubresourceScaleAttribute : Attribute
{
    public required string SpecReplicasPath { get; set; }
    public required string StatusReplicasPath { get; set; }
    public string? LabelSelectorPath { get; set; }
}

/// <summary>
/// Adds an additional printer column to the CRD (equivalent to +kubebuilder:printcolumn:...).
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class KubebuilderPrintColumnAttribute : Attribute
{
    public required string Name { get; set; }
    public required string Type { get; set; }
    public required string JsonPath { get; set; }
    public string? Description { get; set; }
    public string? Format { get; set; }
    public int Priority { get; set; }
}

/// <summary>
/// OpenAPI v3 validation constraints for a CRD property or type (equivalent to +kubebuilder:validation:*).
/// Uses nullable backing properties so unset values are explicit rather than sentinel numbers.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class KubebuilderValidationAttribute : Attribute
{
    public double Minimum { get => _minimum ?? 0; set => _minimum = value; }
    public double Maximum { get => _maximum ?? 0; set => _maximum = value; }
    public bool ExclusiveMinimum { get => _exclusiveMinimum ?? false; set => _exclusiveMinimum = value; }
    public bool ExclusiveMaximum { get => _exclusiveMaximum ?? false; set => _exclusiveMaximum = value; }
    public double MultipleOf { get => _multipleOf ?? 0; set => _multipleOf = value; }
    public int MinLength { get => _minLength ?? 0; set => _minLength = value; }
    public int MaxLength { get => _maxLength ?? 0; set => _maxLength = value; }
    public string? Pattern { get; set; }
    public int MinItems { get => _minItems ?? 0; set => _minItems = value; }
    public int MaxItems { get => _maxItems ?? 0; set => _maxItems = value; }
    public bool UniqueItems { get => _uniqueItems ?? false; set => _uniqueItems = value; }
    public int MinProperties { get => _minProperties ?? 0; set => _minProperties = value; }
    public int MaxProperties { get => _maxProperties ?? 0; set => _maxProperties = value; }
    public string? Format { get; set; }
    public string? Type { get; set; }
    public bool Optional { get => _optional ?? false; set => _optional = value; }
    public bool Required { get => _required ?? false; set => _required = value; }
    public bool Nullable { get => _nullable ?? false; set => _nullable = value; }
    public bool PreserveUnknownFields { get => _preserveUnknownFields ?? false; set => _preserveUnknownFields = value; }
    public bool EmbeddedResource { get => _embeddedResource ?? false; set => _embeddedResource = value; }
    public bool IntOrString { get => _intOrString ?? false; set => _intOrString = value; }
    public bool Schemaless { get => _schemaless ?? false; set => _schemaless = value; }
    public string? ListType { get; set; }
    public string[]? ListMapKeys { get; set; }
    public string? MapType { get; set; }
    public string? StructType { get; set; }
    public object[]? EnumValues { get; set; }

    private double? _minimum;
    private double? _maximum;
    private bool? _exclusiveMinimum;
    private bool? _exclusiveMaximum;
    private double? _multipleOf;
    private int? _minLength;
    private int? _maxLength;
    private int? _minItems;
    private int? _maxItems;
    private bool? _uniqueItems;
    private int? _minProperties;
    private int? _maxProperties;
    private bool? _optional;
    private bool? _required;
    private bool? _nullable;
    private bool? _preserveUnknownFields;
    private bool? _embeddedResource;
    private bool? _intOrString;
    private bool? _schemaless;

    public double? MinimumValue => _minimum;
    public double? MaximumValue => _maximum;
    public bool? ExclusiveMinimumValue => _exclusiveMinimum;
    public bool? ExclusiveMaximumValue => _exclusiveMaximum;
    public double? MultipleOfValue => _multipleOf;
    public int? MinLengthValue => _minLength;
    public int? MaxLengthValue => _maxLength;
    public int? MinItemsValue => _minItems;
    public int? MaxItemsValue => _maxItems;
    public bool? UniqueItemsValue => _uniqueItems;
    public int? MinPropertiesValue => _minProperties;
    public int? MaxPropertiesValue => _maxProperties;
    public bool? OptionalValue => _optional;
    public bool? RequiredValue => _required;
    public bool? NullableValue => _nullable;
    public bool? PreserveUnknownFieldsValue => _preserveUnknownFields;
    public bool? EmbeddedResourceValue => _embeddedResource;
    public bool? IntOrStringValue => _intOrString;
    public bool? SchemalessValue => _schemaless;
}

/// <summary>
/// Specifies an OpenAPI v3 default value (equivalent to +kubebuilder:default:=...).
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
public sealed class KubebuilderDefaultAttribute(object? value) : Attribute
{
    public object? Value { get; } = value;
}

/// <summary>
/// Specifies a CEL x-kubernetes-validations rule (equivalent to +kubebuilder:validation:XValidation:...).
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Property, AllowMultiple = true, Inherited = false)]
public sealed class KubebuilderXValidationAttribute : Attribute
{
    public required string Rule { get; set; }
    public string? Message { get; set; }
    public string? MessageExpression { get; set; }
    public string? Reason { get; set; }
    public string? FieldPath { get; set; }
    public bool OptionalOldSelf { get; set; }
}

/// <summary>
/// Declares RBAC permissions required by a controller or component (equivalent to +kubebuilder:rbac:...).
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method | AttributeTargets.Struct | AttributeTargets.Assembly, AllowMultiple = true, Inherited = false)]
public sealed class KubebuilderRbacAttribute : Attribute
{
    public string[] Groups { get; set; } = [];
    public string[] Resources { get; set; } = [];
    public string[] Verbs { get; set; } = [];
    public string[]? ResourceNames { get; set; }
    public string[]? Urls { get; set; }
    public string? Namespace { get; set; }
    public string? RoleName { get; set; }
}

/// <summary>
/// Marks a CRD field as immutable via CEL validation (equivalent to +k8s:immutable).
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
public sealed class KubebuilderImmutableAttribute : Attribute
{
}

/// <summary>
/// Specifies an OpenAPI v3 example value (equivalent to +kubebuilder:example=...).
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
public sealed class KubebuilderExampleAttribute(object? value) : Attribute
{
    public object? Value { get; } = value;
}

/// <summary>
/// Specifies an OpenAPI v3 schema title (equivalent to +kubebuilder:title=...).
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class KubebuilderTitleAttribute(string title) : Attribute
{
    public string Title { get; } = title;
}

/// <summary>
/// Specifies OpenAPI v3 external documentation metadata (equivalent to +kubebuilder:externalDocs:...).
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class KubebuilderExternalDocsAttribute : Attribute
{
    public required string Url { get; set; }
    public string? Description { get; set; }
}

/// <summary>
/// Adds a field path that may be used with Kubernetes field selectors on the CRD (equivalent to +kubebuilder:selectablefield:JSONPath=...).
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class KubebuilderSelectableFieldAttribute : Attribute
{
    public required string JsonPath { get; set; }
}

/// <summary>
/// Configures additional metadata annotations or labels on the generated CRD (equivalent to +kubebuilder:metadata:...).
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class KubebuilderMetadataAttribute : Attribute
{
    public string[]? Annotations { get; set; }
    public string[]? Labels { get; set; }
}

/// <summary>
/// Configures a generated MutatingWebhookConfiguration or ValidatingWebhookConfiguration object (equivalent to +kubebuilder:webhookconfiguration:...).
/// </summary>
[AttributeUsage(AttributeTargets.Assembly | AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = true, Inherited = false)]
public sealed class KubebuilderWebhookConfigurationAttribute : Attribute
{
    public required bool Mutating { get; set; }
    public string? Name { get; set; }
}

/// <summary>
/// Declares an admission webhook configuration (equivalent to +kubebuilder:webhook:...).
/// </summary>
[AttributeUsage(AttributeTargets.Assembly | AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
public sealed class KubebuilderWebhookAttribute : Attribute
{
    private int? _timeoutSeconds;
    private int? _servicePort;

    public string? Path { get; set; }
    public string? Url { get; set; }
    public string? ServiceName { get; set; }
    public string? ServiceNamespace { get; set; }
    public int ServicePort { get => _servicePort ?? 0; set => _servicePort = value; }
    public int? ServicePortValue => _servicePort;
    public bool Mutating { get; set; }
    public string FailurePolicy { get; set; } = "fail";
    public string SideEffects { get; set; } = "None";
    public string[] Groups { get; set; } = [];
    public string[] Resources { get; set; } = [];
    public string[] Verbs { get; set; } = [];
    public string[] Versions { get; set; } = [];
    public required string Name { get; set; }
    public string[] AdmissionReviewVersions { get; set; } = ["v1"];
    public string[]? WebhookVersions { get; set; }
    public string? MatchPolicy { get; set; }
    public string? ReinvocationPolicy { get; set; }
    public int TimeoutSeconds { get => _timeoutSeconds ?? 0; set => _timeoutSeconds = value; }
    public int? TimeoutSecondsValue => _timeoutSeconds;
    public string? Patch { get; set; }
}
