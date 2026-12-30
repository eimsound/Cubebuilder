using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using k8s;
using k8s.Models;
using KubeMachinery.Serialization;

namespace KubeMachinery.Schema;

/// <summary>
/// Dynamic representation of any Kubernetes resource backed by a JSON DOM.
/// Mirrors k8s.io/apimachinery/pkg/apis/meta/v1/unstructured.Unstructured.
/// </summary>
[JsonConverter(typeof(UnstructuredObjectJsonConverter))]
public sealed class UnstructuredObject : IKubernetesObject<V1ObjectMeta>, IDeepCopyable<UnstructuredObject>
{
    private JsonObject _content;
    private V1ObjectMeta? _cachedMetadata;
    private JsonObject? _typedBaseline;
    private JsonNode? _rawBaseline;

    public JsonObject Content
    {
        get
        {
            SyncMetadataToContent();
            return _content;
        }
        set
        {
            _content = value ?? new JsonObject();
            _cachedMetadata = null;
            _typedBaseline = null;
            _rawBaseline = null;
        }
    }

    public UnstructuredObject()
    {
        _content = new JsonObject();
    }

    public UnstructuredObject(JsonObject content)
    {
        _content = content ?? new JsonObject();
    }

    private void SyncMetadataToContent()
    {
        if (_cachedMetadata is null)
        {
            return;
        }

        var raw = _content["metadata"];
        var typed = Snapshot(_cachedMetadata);
        var rawChanged = !JsonNode.DeepEquals(raw, _rawBaseline);
        var typedChanged = !JsonNode.DeepEquals(typed, _typedBaseline);
        if (!rawChanged && !typedChanged) return;

        // Apply only typed edits. Changes made through a retained DOM reference win conflicts.
        if (typedChanged && (raw is JsonObject || !rawChanged))
        {
            var target = raw as JsonObject ?? new JsonObject();
            MergeChanges(target, _rawBaseline as JsonObject, _typedBaseline!, typed);
            if (raw != target) _content["metadata"] = target;
        }

        if (rawChanged)
        {
            KubeJsonSerializer.CopyProperties(ReadMetadata(), _cachedMetadata);
            typed = Snapshot(_cachedMetadata);
        }
        _typedBaseline = typed;
        _rawBaseline = _content["metadata"]?.DeepClone();
    }

    private static void MergeChanges(JsonObject target, JsonObject? original, JsonObject before, JsonObject after)
    {
        foreach (var key in before.Select(p => p.Key).Union(after.Select(p => p.Key)))
        {
            if (JsonNode.DeepEquals(before[key], after[key]) && before.ContainsKey(key) == after.ContainsKey(key)) continue;
            if (target[key] is JsonObject current && before[key] is JsonObject previous && after[key] is JsonObject next)
            {
                MergeChanges(current, original?[key] as JsonObject, previous, next);
            }
            else if (JsonNode.DeepEquals(target[key], original?[key]) &&
                     target.ContainsKey(key) == (original?.ContainsKey(key) ?? false))
            {
                if (after.ContainsKey(key)) target[key] = after[key]?.DeepClone();
                else target.Remove(key);
            }
        }
    }

    private static JsonObject Snapshot(V1ObjectMeta metadata) =>
        JsonSerializer.SerializeToNode(metadata, KubeJsonSerializer.GetTypeInfo<V1ObjectMeta>())!.AsObject();

    private V1ObjectMeta ReadMetadata() => _content["metadata"] is JsonObject obj
        ? obj.Deserialize(KubeJsonSerializer.GetTypeInfo<V1ObjectMeta>()) ?? new()
        : new();

    public string ApiVersion
    {
        get => GetNestedString("apiVersion") ?? string.Empty;
        set => Content["apiVersion"] = value;
    }

    public string Kind
    {
        get => GetNestedString("kind") ?? string.Empty;
        set => Content["kind"] = value;
    }

    public GroupVersionKind GroupVersionKind
    {
        get => GroupVersion.TryParse(ApiVersion, out var gv) ? gv.WithKind(Kind) : default;
        set
        {
            ApiVersion = value.ApiVersion;
            Kind = value.Kind;
        }
    }

    public V1ObjectMeta Metadata
    {
        get
        {
            if (_cachedMetadata is null)
            {
                _cachedMetadata = ReadMetadata();
                _typedBaseline = Snapshot(_cachedMetadata);
                _rawBaseline = _content["metadata"]?.DeepClone();
            }
            else
            {
                SyncMetadataToContent();
            }
            return _cachedMetadata;
        }
        set
        {
            _cachedMetadata = value ?? new();
            _typedBaseline = Snapshot(_cachedMetadata);
            _content["metadata"] = _typedBaseline.DeepClone();
            _rawBaseline = _typedBaseline;
        }
    }

    public string Name
    {
        get => GetNestedString("metadata", "name") ?? string.Empty;
        set => SetMetadataString("name", value);
    }

    public string Namespace
    {
        get => GetNestedString("metadata", "namespace") ?? string.Empty;
        set => SetMetadataString("namespace", value);
    }

    public string ResourceVersion
    {
        get => GetNestedString("metadata", "resourceVersion") ?? string.Empty;
        set => SetMetadataString("resourceVersion", value);
    }

    public string Uid
    {
        get => GetNestedString("metadata", "uid") ?? string.Empty;
        set => SetMetadataString("uid", value);
    }

    private void SetMetadataString(string field, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            RemoveNestedField("metadata", field);
            return;
        }

        SetNestedValue(value, "metadata", field);
    }

    [AllowNull]
    public Dictionary<string, string> Labels
    {
        get => GetNestedStringMap("metadata", "labels");
        set => SetMetadataMap("labels", value);
    }

    [AllowNull]
    public Dictionary<string, string> Annotations
    {
        get => GetNestedStringMap("metadata", "annotations");
        set => SetMetadataMap("annotations", value);
    }

    private void SetMetadataMap(string field, Dictionary<string, string>? value)
    {
        if (value is null)
        {
            RemoveNestedField("metadata", field);
            return;
        }

        var obj = new JsonObject();
        foreach (var (key, item) in value) obj[key] = item;
        SetNestedValue(obj, "metadata", field);
    }

    public JsonNode? GetNestedNode(params string[] fields)
    {
        if (fields.Length == 0 || string.Equals(fields[0], "metadata", StringComparison.Ordinal))
        {
            SyncMetadataToContent();
        }

        JsonNode? current = _content;
        foreach (var field in fields)
        {
            if (current is JsonObject obj && obj.TryGetPropertyValue(field, out var next))
            {
                current = next;
            }
            else
            {
                return null;
            }
        }

        return current;
    }

    public string? GetNestedString(params string[] fields)
    {
        var node = GetNestedNode(fields);
        if (node is JsonValue val && val.TryGetValue<string>(out var str))
        {
            return str;
        }

        return null;
    }

    public bool? GetNestedBool(params string[] fields)
    {
        var node = GetNestedNode(fields);
        if (node is JsonValue val && val.TryGetValue<bool>(out var b))
        {
            return b;
        }

        return null;
    }

    public long? GetNestedInt64(params string[] fields)
    {
        var node = GetNestedNode(fields);
        if (node is JsonValue val)
        {
            if (val.TryGetValue<long>(out var l)) return l;
            if (val.TryGetValue<int>(out var i)) return i;
            if (val.TryGetValue<uint>(out var ui)) return ui;
            if (val.TryGetValue<short>(out var sh)) return sh;
            if (val.TryGetValue<ushort>(out var us)) return us;
            if (val.TryGetValue<byte>(out var b)) return b;
            if (val.TryGetValue<sbyte>(out var sb)) return sb;
            if (val.TryGetValue<JsonElement>(out var element) && element.ValueKind == JsonValueKind.Number &&
                element.TryGetInt64(out l)) return l;
        }

        return null;
    }

    public JsonObject? GetNestedObject(params string[] fields) => GetNestedNode(fields) as JsonObject;

    public JsonArray? GetNestedArray(params string[] fields) => GetNestedNode(fields) as JsonArray;

    public Dictionary<string, string> GetNestedStringMap(params string[] fields)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (GetNestedObject(fields) is not { } obj)
        {
            return result;
        }

        foreach (var kv in obj)
        {
            if (kv.Value is JsonValue val)
            {
                result[kv.Key] = val.TryGetValue<string>(out var s) ? s : val.ToJsonString();
            }
        }

        return result;
    }

    public List<string> GetNestedStringSlice(params string[] fields)
    {
        var result = new List<string>();
        if (GetNestedArray(fields) is not { } arr)
        {
            return result;
        }

        foreach (var item in arr)
        {
            if (item is JsonValue val && val.TryGetValue<string>(out var s))
            {
                result.Add(s);
            }
        }

        return result;
    }

    public void SetNestedValue(JsonNode? value, params string[] fields)
    {
        if (fields.Length == 0)
        {
            throw new ArgumentException("At least one field name is required.", nameof(fields));
        }

        var touchesMetadata = string.Equals(fields[0], "metadata", StringComparison.Ordinal);
        if (touchesMetadata)
        {
            SyncMetadataToContent();
        }

        var current = _content;
        for (var i = 0; i < fields.Length - 1; i++)
        {
            var segment = fields[i];
            if (current.TryGetPropertyValue(segment, out var existing))
            {
                if (existing is not JsonObject nextObj)
                {
                    var path = string.Join('.', fields[..(i + 1)]);
                    throw new InvalidOperationException(
                        $"Cannot set nested field '{string.Join('.', fields)}' because '{path}' is not a JSON object.");
                }

                current = nextObj;
            }
            else
            {
                var next = new JsonObject();
                current[segment] = next;
                current = next;
            }
        }

        current[fields[^1]] = value?.DeepClone();
    }

    public bool RemoveNestedField(params string[] fields)
    {
        if (fields.Length == 0)
        {
            return false;
        }

        var touchesMetadata = string.Equals(fields[0], "metadata", StringComparison.Ordinal);
        if (touchesMetadata)
        {
            SyncMetadataToContent();
        }

        var parent = fields.Length == 1 ? _content : GetNestedObject(fields[..^1]);
        return parent is not null && parent.Remove(fields[^1]);
    }

    public UnstructuredObject DeepCopy() => new(Content.DeepClone().AsObject());

    public object DeepCopyObject() => DeepCopy();

    public string ToJson(bool indented = false) =>
        Content.ToJsonString(indented ? KubeJsonSerializer.IndentedOptions : KubeJsonSerializer.DefaultOptions);

    public string ToYaml() => KubeYamlSerializer.Serialize(Content);

    public static UnstructuredObject FromJson(string json)
    {
        var node = JsonNode.Parse(json) as JsonObject
                   ?? throw new FormatException("JSON root must be an object for UnstructuredObject.");
        return new UnstructuredObject(node);
    }

    public static UnstructuredObject FromYaml(string yaml)
    {
        var json = KubeYamlSerializer.YamlToJson(yaml);
        return FromJson(json);
    }

    public static List<UnstructuredObject> FromYamlDocuments(string multiDocYaml) =>
        KubeYamlSerializer.ReadDocuments(multiDocYaml).OfType<JsonObject>()
            .Where(obj => obj.Count > 0).Select(obj => new UnstructuredObject(obj)).ToList();

    public static string ToYamlDocuments(IEnumerable<UnstructuredObject> objects)
    {
        var docs = objects.Select(o => o.ToYaml());
        return KubeYamlSerializer.JoinYamlDocuments(docs);
    }

    public T ToObject<T>() =>
        KubeJsonSerializer.Deserialize<T>(Content.ToJsonString())
        ?? throw new InvalidOperationException($"Failed to deserialize UnstructuredObject into {typeof(T).Name}.");

    public static UnstructuredObject FromObject<T>(T obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        var json = KubeJsonSerializer.Serialize(obj, obj.GetType());
        return FromJson(json);
    }
}
