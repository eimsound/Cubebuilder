using System.Text.Json;
using k8s;
using k8s.Models;
using KubeMachinery.Schema;

namespace ControllerRuntime.Client;

// A deserialized POCO can have non-empty constructor defaults even when the server
// omitted both fields. Only top-level values from the response override the fallback.
internal readonly record struct WireTypeMeta(bool HasApiVersion, bool HasKind)
{
    public void RestoreMissing(IKubernetesObject<V1ObjectMeta> item, string apiVersion, string kind)
    {
        if (!HasApiVersion && !string.IsNullOrWhiteSpace(apiVersion)) item.ApiVersion = apiVersion;
        if (!HasKind && !string.IsNullOrWhiteSpace(kind)) item.Kind = kind;
    }

    public static T Deserialize<T>(JsonElement json, GroupVersionKind fallback, Type? runtimeType = null)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var type = runtimeType ?? typeof(T);
        var item = json.Deserialize(ResourceJson.ReadTypeInfo(type)) as T
            ?? throw new InvalidOperationException($"Failed to deserialize {type.Name}.");
        // ScaleSpec.replicas is a Go int32. Default only decoded responses, never patch inputs.
        if (item is V1Scale scale)
            (scale.Spec ??= new()).Replicas ??= 0;
        var fields = new WireTypeMeta(HasValue(json, "apiVersion"), HasValue(json, "kind"));
        fields.RestoreMissing(item, fallback.ApiVersion, fallback.Kind);
        return item;
    }

    private static bool HasValue(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(value.GetString());
}
