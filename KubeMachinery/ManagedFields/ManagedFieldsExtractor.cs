using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using k8s;
using k8s.Models;
using KubeMachinery.Apply;
using KubeMachinery.Apply.Builtins;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using KubeMachinery.StructuredMergeDiff;

namespace KubeMachinery.ManagedFields;

public static class ManagedFieldsExtractor
{
    public static TApply ExtractInto<TApply>(UnstructuredObject obj, ParseableType objectType,
        string fieldManager, TApply applyConfiguration, string subresource = "") where TApply : class =>
        ExtractInto((IKubernetesObject<V1ObjectMeta>)obj, objectType, fieldManager, applyConfiguration, subresource);

    public static TApply ExtractInto<TApply>(IKubernetesObject<V1ObjectMeta> obj, ParseableType objectType,
        string fieldManager, TApply applyConfiguration, string subresource = "") where TApply : class
    {
        ArgumentNullException.ThrowIfNull(obj);
        ArgumentNullException.ThrowIfNull(objectType);
        ArgumentNullException.ThrowIfNull(fieldManager);
        ArgumentNullException.ThrowIfNull(applyConfiguration);
        var extracted = Extract(obj, obj.GetType(), objectType, fieldManager, subresource);
        if (extracted == null) return applyConfiguration;
        object target = applyConfiguration is UnstructuredApplyConfiguration wrapper
            ? wrapper.Unstructured.Content : applyConfiguration;
        if (target is UnstructuredObject dynamicTarget) dynamicTarget.Content = extracted;
        else if (target is JsonObject map)
        {
            map.Clear();
            foreach (var (key, child) in extracted) map.Add(key, child?.DeepClone());
        }
        else KubeJsonSerializer.CopyProperties(Decode(extracted, target.GetType()), target);
        return applyConfiguration;
    }

    public static object ExtractInto(object obj, Type objectClrType, ParseableType objectType,
        string fieldManager, Type applyConfigType, string subresource = "")
    {
        ArgumentNullException.ThrowIfNull(obj);
        ArgumentNullException.ThrowIfNull(objectClrType);
        ArgumentNullException.ThrowIfNull(objectType);
        ArgumentNullException.ThrowIfNull(fieldManager);
        ArgumentNullException.ThrowIfNull(applyConfigType);
        if (obj is not IKubernetesObject<V1ObjectMeta> resource || !objectClrType.IsInstanceOfType(obj))
            throw new ArgumentException("Expected a Kubernetes root resource of the supplied CLR type.", nameof(obj));
        return Decode(Extract(resource, objectClrType, objectType, fieldManager, subresource) ?? new(), applyConfigType);
    }

    private static object Decode(JsonObject data, Type type)
    {
        // A type token alone does not construct the first built-in apply builder.
        if (!KubeJsonSerializer.TryGetTypeInfo(type, out _) &&
            BuiltinApplyJsonContext.Default.GetTypeInfo(type)?.CreateObject is { } create)
        {
            // Construction initializes the builder's own JSON context.
            var target = create();
            if (data.Count == 0) return target;
        }
        return KubeJsonSerializer.Deserialize(data.ToJsonString(), type)
            ?? throw new JsonException($"Cannot populate {type}.");
    }

    private static JsonObject? Extract(IKubernetesObject<V1ObjectMeta> obj, Type type, ParseableType schema,
        string manager, string subresource)
    {
        var entry = obj.Metadata?.ManagedFields?.FirstOrDefault(e => e.Manager == manager &&
            e.Operation == "Apply" && (e.Subresource ?? "") == subresource);
        if (entry == null) return null;

        var fields = SmdUpdater.ReadFields(entry);
        var data = obj is UnstructuredObject dynamicObject ? dynamicObject.Content.DeepClone().AsObject()
            : JsonNode.Parse(KubeJsonSerializer.Serialize(obj, type))!.AsObject();
        // ManagedFields describes ownership, and isn't itself an applied field.
        // In particular raw byte[] and string FieldsV1 are not map-shaped on serialization.
        if (data["metadata"] is JsonObject meta) meta.Remove("managedFields");
        var typed = schema.FromUnstructured(data);
        var result = typed.ExtractItems(fields.Leaves()).Value as JsonObject ?? new();
        var entity = type.GetCustomAttribute<KubernetesEntityAttribute>();
        var kind = Scheme.FirstNonBlank(obj.Kind, entity?.Kind);
        var version = Scheme.FirstNonBlank(obj.ApiVersion, entity?.ApiVersion is { Length: > 0 } api
            ? new GroupVersion(entity.Group ?? "", api).ApiVersion : null);
        if (!result.ContainsKey("kind") && kind.Length > 0) result.Add("kind", kind);
        if (!result.ContainsKey("apiVersion") && version.Length > 0) result.Add("apiVersion", version);
        return result;
    }
}
