using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using k8s.Models;
using KubeMachinery.Serialization;

namespace KubeMachinery.Meta;

public static class KubeDeepCopyHelper
{
    [return: NotNullIfNotNull(nameof(source))]
    public static V1ObjectMeta? DeepCopy(V1ObjectMeta? source) => source is null ? null : new()
    {
        Annotations = source.Annotations is null ? null : new Dictionary<string, string>(source.Annotations),
        CreationTimestamp = source.CreationTimestamp,
        DeletionGracePeriodSeconds = source.DeletionGracePeriodSeconds,
        DeletionTimestamp = source.DeletionTimestamp,
        Finalizers = source.Finalizers?.ToList(),
        GenerateName = source.GenerateName,
        Generation = source.Generation,
        Labels = source.Labels is null ? null : new Dictionary<string, string>(source.Labels),
        ManagedFields = source.ManagedFields?.Select(entry => DeepCopy(entry)).ToList(),
        Name = source.Name,
        NamespaceProperty = source.NamespaceProperty,
        OwnerReferences = source.OwnerReferences?.Select(owner => DeepCopy(owner)).ToList(),
        ResourceVersion = source.ResourceVersion,
        SelfLink = source.SelfLink,
        Uid = source.Uid
    };

    [return: NotNullIfNotNull(nameof(source))]
    public static V1Condition? DeepCopy(V1Condition? source) => source is null ? null : new()
    {
        LastTransitionTime = source.LastTransitionTime,
        Message = source.Message,
        ObservedGeneration = source.ObservedGeneration,
        Reason = source.Reason,
        Status = source.Status,
        Type = source.Type
    };

    [return: NotNullIfNotNull(nameof(source))]
    public static V1OwnerReference? DeepCopy(V1OwnerReference? source) => source is null ? null : new()
    {
        ApiVersion = source.ApiVersion,
        BlockOwnerDeletion = source.BlockOwnerDeletion,
        Controller = source.Controller,
        Kind = source.Kind,
        Name = source.Name,
        Uid = source.Uid
    };

    [return: NotNullIfNotNull(nameof(source))]
    public static V1ManagedFieldsEntry? DeepCopy(V1ManagedFieldsEntry? source) => source is null ? null : new()
    {
        ApiVersion = source.ApiVersion,
        FieldsType = source.FieldsType,
        FieldsV1 = CopyFields(source.FieldsV1),
        Manager = source.Manager,
        Operation = source.Operation,
        Subresource = source.Subresource,
        Time = source.Time
    };

    // FieldsV1 is an untyped JSON subtree. Clients may supply a DOM or a plain object graph.
    private static object? CopyFields(object? value, int depth = 0)
    {
        if (depth > 64) throw new JsonException("Managed fields exceed the maximum depth of 64.");
        switch (value)
        {
            case null or string or bool or byte or sbyte or short or ushort or int or uint or long or ulong
                or decimal or float or double or DateTime or DateTimeOffset or TimeSpan or Guid:
                return value;
            case JsonElement element:
                return element.Clone();
            case JsonObject obj:
                var clone = new JsonObject(obj.Options);
                foreach (var (key, child) in obj) clone[key] = (JsonNode?)CopyFields(child, depth + 1);
                return clone;
            case JsonArray array:
                var items = new JsonArray(array.Options);
                foreach (var child in array) items.Add((JsonNode?)CopyFields(child, depth + 1));
                return items;
            case JsonValue scalar:
                return scalar.DeepClone();
            case IEnumerable<KeyValuePair<string, object?>> map:
                return map.ToDictionary(p => p.Key, p => CopyFields(p.Value, depth + 1));
            case IDictionary map:
                var result = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (DictionaryEntry pair in map)
                {
                    var key = Convert.ToString(pair.Key, CultureInfo.InvariantCulture)
                        ?? throw new JsonException("Invalid managed field key.");
                    result.Add(key, CopyFields(pair.Value, depth + 1));
                }
                return result;
            case IEnumerable sequence:
                return sequence.Cast<object?>().Select(item => CopyFields(item, depth + 1)).ToList();
            default:
                return JsonSerializer.SerializeToElement(value, KubeJsonSerializer.GetTypeInfo(value.GetType()));
        }
    }

    [return: NotNullIfNotNull(nameof(source))]
    public static V1LabelSelector? DeepCopy(V1LabelSelector? source) => source is null ? null : new()
    {
        MatchExpressions = source.MatchExpressions?.Select(expr => DeepCopy(expr)).ToList(),
        MatchLabels = source.MatchLabels is null ? null : new Dictionary<string, string>(source.MatchLabels)
    };

    [return: NotNullIfNotNull(nameof(source))]
    public static V1LabelSelectorRequirement? DeepCopy(V1LabelSelectorRequirement? source) => source is null ? null : new()
    {
        Key = source.Key,
        OperatorProperty = source.OperatorProperty,
        Values = source.Values?.ToList()
    };

    [return: NotNullIfNotNull(nameof(source))]
    public static V1LocalObjectReference? DeepCopy(V1LocalObjectReference? source) => source is null ? null : new()
    {
        Name = source.Name
    };

    [return: NotNullIfNotNull(nameof(source))]
    public static V1ObjectReference? DeepCopy(V1ObjectReference? source) => source is null ? null : new()
    {
        ApiVersion = source.ApiVersion,
        FieldPath = source.FieldPath,
        Kind = source.Kind,
        Name = source.Name,
        NamespaceProperty = source.NamespaceProperty,
        ResourceVersion = source.ResourceVersion,
        Uid = source.Uid
    };

    [return: NotNullIfNotNull(nameof(source))]
    public static V1TypedLocalObjectReference? DeepCopy(V1TypedLocalObjectReference? source) => source is null ? null : new()
    {
        ApiGroup = source.ApiGroup,
        Kind = source.Kind,
        Name = source.Name
    };

    [return: NotNullIfNotNull(nameof(source))]
    public static V1TypedObjectReference? DeepCopy(V1TypedObjectReference? source) => source is null ? null : new()
    {
        ApiGroup = source.ApiGroup,
        Kind = source.Kind,
        Name = source.Name,
        NamespaceProperty = source.NamespaceProperty
    };

    [return: NotNullIfNotNull(nameof(source))]
    public static V1ResourceRequirements? DeepCopy(V1ResourceRequirements? source) => source is null ? null : new()
    {
        Claims = source.Claims?.Select(claim => DeepCopy(claim)).ToList(),
        Limits = source.Limits?.ToDictionary(kv => kv.Key, kv => DeepCopy(kv.Value)!),
        Requests = source.Requests?.ToDictionary(kv => kv.Key, kv => DeepCopy(kv.Value)!)
    };

    [return: NotNullIfNotNull(nameof(source))]
    public static Corev1ResourceClaim? DeepCopy(Corev1ResourceClaim? source) => source is null ? null : new()
    {
        Name = source.Name,
        Request = source.Request
    };

    [return: NotNullIfNotNull(nameof(source))]
    public static V1EnvVar? DeepCopy(V1EnvVar? source) => source is null ? null : new()
    {
        Name = source.Name,
        Value = source.Value,
        ValueFrom = DeepCopy(source.ValueFrom)
    };

    [return: NotNullIfNotNull(nameof(source))]
    public static V1EnvVarSource? DeepCopy(V1EnvVarSource? source) => source is null ? null : new()
    {
        ConfigMapKeyRef = DeepCopy(source.ConfigMapKeyRef),
        FieldRef = DeepCopy(source.FieldRef),
        FileKeyRef = DeepCopy(source.FileKeyRef),
        ResourceFieldRef = DeepCopy(source.ResourceFieldRef),
        SecretKeyRef = DeepCopy(source.SecretKeyRef)
    };

    [return: NotNullIfNotNull(nameof(source))]
    public static V1ObjectFieldSelector? DeepCopy(V1ObjectFieldSelector? source) => source is null ? null : new()
    {
        ApiVersion = source.ApiVersion,
        FieldPath = source.FieldPath
    };

    [return: NotNullIfNotNull(nameof(source))]
    public static V1ResourceFieldSelector? DeepCopy(V1ResourceFieldSelector? source) => source is null ? null : new()
    {
        ContainerName = source.ContainerName,
        Divisor = DeepCopy(source.Divisor),
        Resource = source.Resource
    };

    [return: NotNullIfNotNull(nameof(source))]
    public static V1ConfigMapKeySelector? DeepCopy(V1ConfigMapKeySelector? source) => source is null ? null : new()
    {
        Key = source.Key,
        Name = source.Name,
        Optional = source.Optional
    };

    [return: NotNullIfNotNull(nameof(source))]
    public static V1SecretKeySelector? DeepCopy(V1SecretKeySelector? source) => source is null ? null : new()
    {
        Key = source.Key,
        Name = source.Name,
        Optional = source.Optional
    };

    [return: NotNullIfNotNull(nameof(source))]
    public static V1FileKeySelector? DeepCopy(V1FileKeySelector? source) => source is null ? null : new()
    {
        Key = source.Key,
        Optional = source.Optional,
        Path = source.Path,
        VolumeName = source.VolumeName
    };

    [return: NotNullIfNotNull(nameof(source))]
    public static IntOrString? DeepCopy(IntOrString? source) =>
        source is null ? null : source.Value is null ? new IntOrString() : (IntOrString)source.Value;

    [return: NotNullIfNotNull(nameof(source))]
    public static ResourceQuantity? DeepCopy(ResourceQuantity? source)
    {
        if (source is null)
        {
            return null;
        }

        // The canonical string handles values beyond decimal's range, but can omit a suffix.
        var text = source.ToString();
        if (string.IsNullOrEmpty(text)) return new ResourceQuantity("0");
        var copy = new ResourceQuantity(text);
        return copy.Format == source.Format ? copy : new ResourceQuantity(source.ToDecimal(), 0, source.Format);
    }
}
