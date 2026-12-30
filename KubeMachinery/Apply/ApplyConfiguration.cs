using System.Text.Json.Serialization;
using KubeMachinery.Schema;

namespace KubeMachinery.Apply;

/// <summary>
/// Represents a declarative Server-Side Apply configuration carrying sparse desired fields.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime.ApplyConfiguration</c> together with Kubernetes
/// identity accessors so runtime clients can target resources without reflection under Native AOT.
/// </summary>
public interface IApplyConfiguration
{
    string? ApiVersion { get; }
    string? Kind { get; }
    string? Name { get; }
    string? Namespace { get; }
}

/// <summary>
/// Factory helpers for creating apply configurations.
/// </summary>
public static class ApplyConfiguration
{
    /// <summary>
    /// Wraps an <see cref="UnstructuredObject"/> as an <see cref="IApplyConfiguration"/>.
    /// Mirrors <c>sigs.k8s.io/controller-runtime/pkg/client.ApplyConfigurationFromUnstructured</c>.
    /// </summary>
    public static UnstructuredApplyConfiguration FromUnstructured(UnstructuredObject unstructured) =>
        new(unstructured);

    /// <summary>
    /// Ensures the built-in apply configuration types are registered with <see cref="KubeMachinery.Serialization.KubeJsonSerializer"/>.
    /// </summary>
    public static void RegisterJsonContext() => KubeApplyJsonContext.EnsureRegistered();
}

/// <summary>
/// Wraps a sparse <see cref="UnstructuredObject"/> for use with Server-Side Apply.
/// </summary>
public sealed class UnstructuredApplyConfiguration : IApplyConfiguration
{
    public UnstructuredObject Unstructured { get; }

    public UnstructuredApplyConfiguration(UnstructuredObject unstructured)
    {
        ArgumentNullException.ThrowIfNull(unstructured);
        Unstructured = unstructured;
    }

    public string? ApiVersion => string.IsNullOrEmpty(Unstructured.ApiVersion) ? null : Unstructured.ApiVersion;
    public string? Kind => string.IsNullOrEmpty(Unstructured.Kind) ? null : Unstructured.Kind;
    public string? Name => string.IsNullOrEmpty(Unstructured.Name) ? null : Unstructured.Name;
    public string? Namespace => string.IsNullOrEmpty(Unstructured.Namespace) ? null : Unstructured.Namespace;
}

/// <summary>
/// Represents a declarative configuration of Kubernetes <c>TypeMeta</c> for use with apply.
/// Mirrors <c>k8s.io/client-go/applyconfigurations/meta/v1.TypeMetaApplyConfiguration</c>.
/// </summary>
public class TypeMetaApplyConfiguration
{
    static TypeMetaApplyConfiguration() => KubeApplyJsonContext.EnsureRegistered();

    [JsonPropertyName("apiVersion")]
    public string? ApiVersion { get; set; }

    [JsonPropertyName("kind")]
    public string? Kind { get; set; }

    public static TypeMetaApplyConfiguration Create() => new();

    public TypeMetaApplyConfiguration WithApiVersion(string? value)
    {
        ApiVersion = value;
        return this;
    }

    public TypeMetaApplyConfiguration WithKind(string? value)
    {
        Kind = value;
        return this;
    }

    public string? GetApiVersion() => ApiVersion;
    public string? GetKind() => Kind;
}

/// <summary>
/// Represents a declarative configuration of Kubernetes <c>ObjectMeta</c> for use with apply.
/// Omits blocklisted server-managed fields (<c>managedFields</c>, <c>selfLink</c>),
/// mirroring <c>k8s.io/client-go/applyconfigurations/meta/v1.ObjectMetaApplyConfiguration</c>.
/// </summary>
public sealed class ObjectMetaApplyConfiguration
{
    static ObjectMetaApplyConfiguration() => KubeApplyJsonContext.EnsureRegistered();

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("generateName")]
    public string? GenerateName { get; set; }

    [JsonPropertyName("namespace")]
    public string? Namespace { get; set; }

    [JsonPropertyName("uid")]
    public string? Uid { get; set; }

    [JsonPropertyName("resourceVersion")]
    public string? ResourceVersion { get; set; }

    [JsonPropertyName("generation")]
    public long? Generation { get; set; }

    [JsonPropertyName("creationTimestamp")]
    public DateTime? CreationTimestamp { get; set; }

    [JsonPropertyName("deletionTimestamp")]
    public DateTime? DeletionTimestamp { get; set; }

    [JsonPropertyName("deletionGracePeriodSeconds")]
    public long? DeletionGracePeriodSeconds { get; set; }

    [JsonPropertyName("labels")]
    public Dictionary<string, string>? Labels { get; set; }

    [JsonPropertyName("annotations")]
    public Dictionary<string, string>? Annotations { get; set; }

    [JsonPropertyName("ownerReferences")]
    public List<OwnerReferenceApplyConfiguration>? OwnerReferences { get; set; }

    [JsonPropertyName("finalizers")]
    public List<string>? Finalizers { get; set; }

    public static ObjectMetaApplyConfiguration Create() => new();

    public ObjectMetaApplyConfiguration WithName(string? value)
    {
        Name = value;
        return this;
    }

    public ObjectMetaApplyConfiguration WithGenerateName(string? value)
    {
        GenerateName = value;
        return this;
    }

    public ObjectMetaApplyConfiguration WithNamespace(string? value)
    {
        Namespace = value;
        return this;
    }

    public ObjectMetaApplyConfiguration WithUid(string? value)
    {
        Uid = value;
        return this;
    }

    public ObjectMetaApplyConfiguration WithResourceVersion(string? value)
    {
        ResourceVersion = value;
        return this;
    }

    public ObjectMetaApplyConfiguration WithGeneration(long? value)
    {
        Generation = value;
        return this;
    }

    public ObjectMetaApplyConfiguration WithCreationTimestamp(DateTime? value)
    {
        CreationTimestamp = value;
        return this;
    }

    public ObjectMetaApplyConfiguration WithDeletionTimestamp(DateTime? value)
    {
        DeletionTimestamp = value;
        return this;
    }

    public ObjectMetaApplyConfiguration WithDeletionGracePeriodSeconds(long? value)
    {
        DeletionGracePeriodSeconds = value;
        return this;
    }

    public ObjectMetaApplyConfiguration WithLabels(IEnumerable<KeyValuePair<string, string>>? entries)
    {
        if (entries is null)
        {
            return this;
        }

        foreach (var (key, value) in entries)
        {
            Labels ??= new Dictionary<string, string>(StringComparer.Ordinal);
            Labels[key] = value;
        }

        return this;
    }

    public ObjectMetaApplyConfiguration WithAnnotations(IEnumerable<KeyValuePair<string, string>>? entries)
    {
        if (entries is null)
        {
            return this;
        }

        foreach (var (key, value) in entries)
        {
            Annotations ??= new Dictionary<string, string>(StringComparer.Ordinal);
            Annotations[key] = value;
        }

        return this;
    }

    public ObjectMetaApplyConfiguration WithOwnerReferences(params OwnerReferenceApplyConfiguration[] values)
    {
        if (values is null || values.Length == 0)
        {
            return this;
        }

        OwnerReferences ??= new List<OwnerReferenceApplyConfiguration>(values.Length);
        foreach (var value in values)
        {
            ArgumentNullException.ThrowIfNull(value);
            OwnerReferences.Add(value);
        }

        return this;
    }

    public ObjectMetaApplyConfiguration WithFinalizers(params string[] values)
    {
        if (values is null || values.Length == 0)
        {
            return this;
        }

        Finalizers ??= new List<string>(values.Length);
        foreach (var value in values)
        {
            ArgumentNullException.ThrowIfNull(value);
            Finalizers.Add(value);
        }

        return this;
    }

    public string? GetName() => Name;
    public string? GetNamespace() => Namespace;
}

/// <summary>
/// Represents a declarative configuration of Kubernetes <c>OwnerReference</c> for use with apply.
/// Mirrors <c>k8s.io/client-go/applyconfigurations/meta/v1.OwnerReferenceApplyConfiguration</c>.
/// </summary>
public sealed class OwnerReferenceApplyConfiguration
{
    static OwnerReferenceApplyConfiguration() => KubeApplyJsonContext.EnsureRegistered();

    [JsonPropertyName("apiVersion")]
    public string? ApiVersion { get; set; }

    [JsonPropertyName("kind")]
    public string? Kind { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("uid")]
    public string? Uid { get; set; }

    [JsonPropertyName("controller")]
    public bool? Controller { get; set; }

    [JsonPropertyName("blockOwnerDeletion")]
    public bool? BlockOwnerDeletion { get; set; }

    public static OwnerReferenceApplyConfiguration Create() => new();

    public OwnerReferenceApplyConfiguration WithApiVersion(string? value)
    {
        ApiVersion = value;
        return this;
    }

    public OwnerReferenceApplyConfiguration WithKind(string? value)
    {
        Kind = value;
        return this;
    }

    public OwnerReferenceApplyConfiguration WithName(string? value)
    {
        Name = value;
        return this;
    }

    public OwnerReferenceApplyConfiguration WithUid(string? value)
    {
        Uid = value;
        return this;
    }

    public OwnerReferenceApplyConfiguration WithController(bool? value)
    {
        Controller = value;
        return this;
    }

    public OwnerReferenceApplyConfiguration WithBlockOwnerDeletion(bool? value)
    {
        BlockOwnerDeletion = value;
        return this;
    }
}

/// <summary>
/// Represents a declarative configuration of Kubernetes <c>Condition</c> (<c>metav1.Condition</c>) for use with apply.
/// Mirrors <c>k8s.io/client-go/applyconfigurations/meta/v1.ConditionApplyConfiguration</c>.
/// </summary>
public sealed class ConditionApplyConfiguration
{
    static ConditionApplyConfiguration() => KubeApplyJsonContext.EnsureRegistered();

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("observedGeneration")]
    public long? ObservedGeneration { get; set; }

    [JsonPropertyName("lastTransitionTime")]
    public DateTime? LastTransitionTime { get; set; }

    [JsonPropertyName("reason")]
    public string? Reason { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    public static ConditionApplyConfiguration Create() => new();

    public ConditionApplyConfiguration WithType(string? value)
    {
        Type = value;
        return this;
    }

    public ConditionApplyConfiguration WithStatus(string? value)
    {
        Status = value;
        return this;
    }

    public ConditionApplyConfiguration WithObservedGeneration(long? value)
    {
        ObservedGeneration = value;
        return this;
    }

    public ConditionApplyConfiguration WithLastTransitionTime(DateTime? value)
    {
        LastTransitionTime = value;
        return this;
    }

    public ConditionApplyConfiguration WithReason(string? value)
    {
        Reason = value;
        return this;
    }

    public ConditionApplyConfiguration WithMessage(string? value)
    {
        Message = value;
        return this;
    }
}

/// <summary>
/// Represents a declarative configuration of Kubernetes <c>LabelSelector</c> for use with apply.
/// Mirrors <c>k8s.io/client-go/applyconfigurations/meta/v1.LabelSelectorApplyConfiguration</c>.
/// </summary>
public sealed class LabelSelectorApplyConfiguration
{
    static LabelSelectorApplyConfiguration() => KubeApplyJsonContext.EnsureRegistered();

    [JsonPropertyName("matchLabels")]
    public Dictionary<string, string>? MatchLabels { get; set; }

    [JsonPropertyName("matchExpressions")]
    public List<LabelSelectorRequirementApplyConfiguration>? MatchExpressions { get; set; }

    public static LabelSelectorApplyConfiguration Create() => new();

    public LabelSelectorApplyConfiguration WithMatchLabels(IEnumerable<KeyValuePair<string, string>>? entries)
    {
        if (entries is null)
        {
            return this;
        }

        foreach (var (key, value) in entries)
        {
            MatchLabels ??= new Dictionary<string, string>(StringComparer.Ordinal);
            MatchLabels[key] = value;
        }

        return this;
    }

    public LabelSelectorApplyConfiguration WithMatchExpressions(params LabelSelectorRequirementApplyConfiguration[] values)
    {
        if (values is null || values.Length == 0)
        {
            return this;
        }

        MatchExpressions ??= new List<LabelSelectorRequirementApplyConfiguration>(values.Length);
        foreach (var value in values)
        {
            ArgumentNullException.ThrowIfNull(value);
            MatchExpressions.Add(value);
        }

        return this;
    }
}

/// <summary>
/// Represents a declarative configuration of Kubernetes <c>LabelSelectorRequirement</c> for use with apply.
/// Mirrors <c>k8s.io/client-go/applyconfigurations/meta/v1.LabelSelectorRequirementApplyConfiguration</c>.
/// </summary>
public sealed class LabelSelectorRequirementApplyConfiguration
{
    static LabelSelectorRequirementApplyConfiguration() => KubeApplyJsonContext.EnsureRegistered();

    [JsonPropertyName("key")]
    public string? Key { get; set; }

    [JsonPropertyName("operator")]
    public string? Operator { get; set; }

    [JsonPropertyName("values")]
    public List<string>? Values { get; set; }

    public static LabelSelectorRequirementApplyConfiguration Create() => new();

    public LabelSelectorRequirementApplyConfiguration WithKey(string? value)
    {
        Key = value;
        return this;
    }

    public LabelSelectorRequirementApplyConfiguration WithOperator(string? value)
    {
        Operator = value;
        return this;
    }

    public LabelSelectorRequirementApplyConfiguration WithValues(params string[] values)
    {
        if (values is null || values.Length == 0)
        {
            return this;
        }

        Values ??= new List<string>(values.Length);
        foreach (var value in values)
        {
            ArgumentNullException.ThrowIfNull(value);
            Values.Add(value);
        }

        return this;
    }
}
