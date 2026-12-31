using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using k8s.Models;
using KubeMachinery.Annotations;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;

namespace ControllerRuntime.Client;

internal sealed class ScaleSubresource(string[] specPath, string[] statusPath, string[]? selectorPath = null)
{
    private static readonly string[] MetadataFields = ["name", "namespace", "uid", "resourceVersion", "creationTimestamp"];
    private static readonly ScaleSubresource ReplicationController = new(["spec", "replicas"], ["status", "replicas"]);
    internal static readonly ScaleSubresource Standard = new(["spec", "replicas"], ["status", "replicas"]);

    internal static ScaleSubresource? Resolve(Scheme scheme, GroupVersionKind gvk)
    {
        if (gvk is ("", "v1", "ReplicationController")) return ReplicationController;
        if (gvk is ("apps", "v1", "Deployment" or "ReplicaSet" or "StatefulSet"))
            return Standard;

        if (!scheme.TryGetEntry(gvk, out var entry)) return null;
        if (gvk.Kind is "Deployment" or "ReplicaSet" or "StatefulSet" &&
            gvk is ("apps", "v1beta1" or "v1beta2", _) or ("extensions", "v1beta1", _))
            return Standard;

        if (entry.ClrType.GetCustomAttribute<KubebuilderSubresourceScaleAttribute>() is not { } marker)
            return null;

        return FromPaths(marker.SpecReplicasPath, marker.StatusReplicasPath, marker.LabelSelectorPath);
    }

    internal static ScaleSubresource FromPaths(string specPath, string statusPath, string? selectorPath)
    {
        static string[] Parse(string path)
        {
            if (string.IsNullOrEmpty(path) || !path.StartsWith('.'))
                throw KubeApiException.Invalid($"Expected a simple dotted scale path, got '{path}'.");
            // Like apiextensions splitReplicasPath, only dots delimit keys.
            // Spaces, brackets and wildcards have no special meaning.
            var fields = path[1..].Split('.');
            if (fields.Length < 2)
                throw KubeApiException.Invalid($"Invalid scale path '{path}'.");
            return fields;
        }

        var spec = Parse(specPath);
        var status = Parse(statusPath);
        var selector = string.IsNullOrEmpty(selectorPath) ? null : Parse(selectorPath);
        if (spec[0] != "spec" || status[0] != "status" || selector is not null && selector[0] is not ("spec" or "status"))
            throw KubeApiException.Invalid("Scale replica paths must point into spec and status respectively, and the selector into either.");
        return new ScaleSubresource(spec, status, selector);
    }

    internal JsonObject ReadScale(JsonObject parent)
    {
        if (this != Standard && this != ReplicationController && Replicas(parent) is null)
            throw new KubeApiException(System.Net.HttpStatusCode.InternalServerError, "InternalError",
                $"The spec replicas field '.{string.Join('.', specPath)}' does not exist.");
        return Project(parent);
    }

    internal JsonObject Project(JsonObject parent, bool defaultReplicas = true)
    {
        var obj = new UnstructuredObject(parent);
        var status = new JsonObject { ["replicas"] = obj.GetNestedNode(statusPath)?.DeepClone() ?? 0 };
        if (selectorPath is { Length: > 0 } && obj.GetNestedString(selectorPath) is { } selector)
            status["selector"] = selector;
        else if ((this == Standard || this == ReplicationController) && obj.GetNestedNode("spec", "selector") is { } source)
            status["selector"] = FormatSelector(source, this == ReplicationController);

        // extractScale exposes only identity and version metadata from the workload.
        var metadata = new JsonObject();
        foreach (var field in MetadataFields)
            if (parent["metadata"]?[field] is { } value) metadata[field] = value.DeepClone();

        // The read default must never become a write when a patch omits replicas.
        var spec = new JsonObject();
        if (obj.GetNestedNode(specPath) is { } replicas) spec["replicas"] = replicas.DeepClone();
        else if (defaultReplicas) spec["replicas"] = 1;
        return new JsonObject
        {
            ["apiVersion"] = KubernetesRestHelper.ScaleGvk.ApiVersion,
            ["kind"] = KubernetesRestHelper.ScaleGvk.Kind,
            ["metadata"] = metadata,
            ["spec"] = spec,
            ["status"] = status
        };
    }

    private static string FormatSelector(JsonNode source, bool replicationController)
    {
        if (replicationController)
        {
            // labels.Set.String sorts the rendered strings, including the '=' delimiter.
            var pairs = source.Deserialize(KubeJsonSerializer.GetTypeInfo<Dictionary<string, string>>())!;
            return string.Join(',', pairs.Select(pair => $"{pair.Key}={pair.Value}").Order(StringComparer.Ordinal));
        }

        // The apps workloads use metav1.LabelSelector.String() from generated.pb.go.
        var selector = source.Deserialize(KubeJsonSerializer.GetTypeInfo<V1LabelSelector>())!;
        var text = new StringBuilder("&LabelSelector{MatchLabels:map[string]string{");
        if (selector.MatchLabels is { } labels)
            foreach (var (key, value) in labels.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                text.Append(key).Append(": ").Append(value).Append(',');
        text.Append("},MatchExpressions:[]LabelSelectorRequirement{");
        foreach (var expression in selector.MatchExpressions ?? [])
            text.Append("LabelSelectorRequirement{Key:").Append(expression.Key)
                .Append(",Operator:").Append(expression.OperatorProperty)
                .Append(",Values:[").AppendJoin(' ', expression.Values ?? []).Append("],},");
        return text.Append("},}").ToString();
    }

    private static bool WritesReplicas(JsonNode patch) => patch switch
    {
        JsonObject obj => obj["spec"] is JsonObject spec && spec.ContainsKey("replicas"),
        JsonArray operations => operations.OfType<JsonObject>().Any(op =>
            op["op"]?.ToString() != "test" && op["path"]?.ToString() is "" or "/spec" or "/spec/replicas"),
        _ => false
    };

    private JsonNode? Replicas(JsonObject parent) => new UnstructuredObject(parent).GetNestedNode(specPath);

    internal void ApplyTo(JsonObject parent, JsonObject scale, JsonNode? patch)
    {
        // Decode the entire result. Removing replicas from a Scale resets the Go int32 to zero.
        var replicas = scale.Deserialize(ResourceJson.ReadTypeInfo<V1Scale>())!.Spec?.Replicas ?? 0;
        // Keep a virtual read default out of storage when the patch left it untouched.
        if (patch is not null && replicas == 1 && Replicas(parent) is null && !WritesReplicas(patch)) return;
        new UnstructuredObject(parent).SetNestedValue(replicas, specPath);
    }

    internal void MergeResponse(JsonObject parent, JsonObject scale, bool sparse = false)
    {
        if (!sparse || Standard.Replicas(scale) is not null)
            ApplyTo(parent, scale, patch: null);
        if (scale["metadata"] is JsonObject metadata)
        {
            var target = (parent["metadata"] ??= new JsonObject()).AsObject();
            foreach (var (name, value) in metadata) target[name] = value?.DeepClone();
        }
        var obj = new UnstructuredObject(parent);
        if (scale["status"]?["replicas"] is { } ready) obj.SetNestedValue(ready, statusPath);
        if (selectorPath is { Length: > 0 } && scale["status"]?["selector"] is { } selector)
            obj.SetNestedValue(selector, selectorPath);
    }

    // Single-object writes target the parent's URL but own only the Scale fields.
    internal V1Scale WriteBody(JsonObject parent, bool sparse = false)
    {
        var obj = new UnstructuredObject(parent);
        var replicas = obj.GetNestedNode(specPath)?.Deserialize(KubeJsonSerializer.GetTypeInfo<int>());
        return new V1Scale
        {
            ApiVersion = KubernetesRestHelper.ScaleGvk.ApiVersion,
            Kind = KubernetesRestHelper.ScaleGvk.Kind,
            Metadata = new()
            {
                Name = obj.Name, NamespaceProperty = obj.Namespace,
                Uid = obj.GetNestedString("metadata", "uid"),
                ResourceVersion = obj.GetNestedString("metadata", "resourceVersion")
            },
            Spec = sparse && replicas is null ? null : new() { Replicas = replicas ?? 0 }
        };
    }
}
