using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using k8s;
using k8s.Models;
using KubeMachinery.Schema;

namespace ControllerRuntime.Client;

/// <summary>
/// Supported Kubernetes patch content types.
/// </summary>
public enum PatchType
{
    MergePatch,
    StrategicMergePatch,
    JsonPatch,
    ApplyPatch
}

/// <summary>
/// Represents a patch payload that can be applied to a Kubernetes object.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/client.Patch.
/// </summary>
public interface IPatch
{
    PatchType Type { get; }
    byte[] Data(IKubernetesObject<V1ObjectMeta> obj);
}

/// <summary>
/// Raw pre-encoded patch payload.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/client.RawPatch.
/// </summary>
public sealed class RawPatch : IPatch
{
    private readonly byte[] _data;

    public PatchType Type { get; }

    public RawPatch(PatchType type, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        Type = type;
        _data = (byte[])data.Clone();
    }

    public RawPatch(PatchType type, string jsonPayload)
    {
        ArgumentNullException.ThrowIfNull(jsonPayload);
        Type = type;
        _data = Encoding.UTF8.GetBytes(jsonPayload);
    }

    public byte[] Data(IKubernetesObject<V1ObjectMeta> obj) => (byte[])_data.Clone();
}

/// <summary>
/// Computes an RFC 7396 JSON Merge Patch between a captured base object snapshot and the modified object.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/client.MergeFrom.
/// </summary>
public sealed class MergeFromPatch : IPatch
{
    private readonly JsonObject _originalSnapshot;
    private readonly bool _optimisticLock;

    public PatchType Type => PatchType.MergePatch;

    public MergeFromPatch(IKubernetesObject<V1ObjectMeta> original, bool optimisticLock = false)
    {
        ArgumentNullException.ThrowIfNull(original);
        _optimisticLock = optimisticLock;
        _originalSnapshot = ResourceJson.Snapshot(original);
    }

    public byte[] Data(IKubernetesObject<V1ObjectMeta> obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        return Data(ResourceJson.Snapshot(obj));
    }

    internal byte[] Data(JsonObject modified) => ComputeData(_originalSnapshot, modified);

    internal byte[] ScaleData(ScaleSubresource scale, JsonObject modified) =>
        ComputeData(scale.Project(_originalSnapshot, defaultReplicas: false),
            scale.Project(modified, defaultReplicas: false));

    private byte[] ComputeData(JsonObject original, JsonObject modified)
    {
        var patchNode = JsonPatchHelper.ComputeMergePatch(original, modified) as JsonObject ?? new JsonObject();

        if (_optimisticLock)
        {
            if (original["metadata"]?["resourceVersion"] is not JsonValue rv ||
                string.IsNullOrWhiteSpace(rv.GetValue<string>()))
                throw new InvalidOperationException("Optimistic locking requires metadata.resourceVersion.");
            if (patchNode["metadata"] is not JsonObject patchMeta)
            {
                patchMeta = new JsonObject();
                patchNode["metadata"] = patchMeta;
            }

            patchMeta["resourceVersion"] = rv.DeepClone();
        }

        return Encoding.UTF8.GetBytes(patchNode.ToJsonString());
    }

    internal static JsonObject SerializeToJsonObject(IKubernetesObject<V1ObjectMeta> obj)
    {
        if (obj is UnstructuredObject unstructured)
        {
            return (JsonObject)unstructured.Content.DeepClone();
        }

        return ResourceJson.Snapshot(obj);
    }
}

/// <summary>
/// Server-Side Apply patch (<c>application/apply-patch+yaml</c>).
/// Mirrors sigs.k8s.io/controller-runtime/pkg/client.Apply.
/// </summary>
public sealed class ApplyPatch : IPatch
{
    private readonly JsonElement? _explicitData;

    public PatchType Type => PatchType.ApplyPatch;

    /// <summary>Default field manager when the request options do not specify one.</summary>
    public string? FieldManager { get; init; }

    public ApplyPatch() { }

    public ApplyPatch(string jsonPayload)
    {
        ArgumentNullException.ThrowIfNull(jsonPayload);
        _explicitData = JsonElement.Parse(jsonPayload);
    }

    public byte[] Data(IKubernetesObject<V1ObjectMeta> obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        if (_explicitData is { ValueKind: not JsonValueKind.Object } raw)
            return Encoding.UTF8.GetBytes(raw.GetRawText());

        // Each request may target a different kind. Keep explicit preconditions intact.
        var root = _explicitData is { } data ? JsonObject.Create(data)! : MergeFromPatch.SerializeToJsonObject(obj);
        if (root["metadata"] is JsonObject metadata)
        {
            if (metadata.ContainsKey("managedFields")) ResourceJson.ValidateMetadataTypes(root);
            if (_explicitData is not null) ResourceJson.ValidateManagedFields(metadata);
            metadata.Remove("managedFields");
        }

        FillTypeMeta(root, obj);
        return Encoding.UTF8.GetBytes(root.ToJsonString());
    }

    private static void FillTypeMeta(JsonObject root, IKubernetesObject<V1ObjectMeta> obj)
    {
        var resolved = KubernetesRestHelper.TryInferGvk(obj.GetType(), obj, out var gvk);
        var apiVersion = resolved ? gvk.ApiVersion : obj.ApiVersion;
        var kind = resolved ? gvk.Kind : obj.Kind;
        if (string.IsNullOrWhiteSpace(root["apiVersion"]?.ToString()) && !string.IsNullOrWhiteSpace(apiVersion))
            root["apiVersion"] = apiVersion;
        if (string.IsNullOrWhiteSpace(root["kind"]?.ToString()) && !string.IsNullOrWhiteSpace(kind))
            root["kind"] = kind;
    }
}

internal static class PatchTypeExtensions
{
    public static string? GetEffectiveFieldManager(this IPatch patch, PatchOptions? options) =>
        patch is ApplyPatch apply && string.IsNullOrEmpty(options?.FieldManager)
            ? apply.FieldManager
            : options?.FieldManager;

    public static string ToContentType(this PatchType patchType) => patchType switch
    {
        PatchType.MergePatch => "application/merge-patch+json",
        PatchType.StrategicMergePatch => "application/strategic-merge-patch+json",
        PatchType.JsonPatch => "application/json-patch+json",
        PatchType.ApplyPatch => "application/apply-patch+yaml",
        _ => throw new ArgumentOutOfRangeException(nameof(patchType), patchType, "Unsupported patch type.")
    };
}
