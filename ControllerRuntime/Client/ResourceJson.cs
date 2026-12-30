using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using k8s;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using KubeMachinery.StructuredMergeDiff;

namespace ControllerRuntime.Client;

internal static partial class ResourceJson
{
    // Keep the source-generated converters and resolver chain, but bind wire fields ordinally.
    // Registering another context publishes a new options snapshot in KubeMachinery.
    private static readonly ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions> ReadOptions = new();

    internal static JsonTypeInfo ReadTypeInfo(Type type)
    {
        var source = KubeJsonSerializer.GetTypeInfo(type).Options;
        return ReadOptions.GetValue(source, static options =>
        {
            var ordinal = new JsonSerializerOptions(options) { PropertyNameCaseInsensitive = false };
            ordinal.MakeReadOnly();
            return ordinal;
        }).GetTypeInfo(type);
    }

    internal static JsonTypeInfo<T> ReadTypeInfo<T>() => (JsonTypeInfo<T>)ReadTypeInfo(typeof(T));

    private static readonly ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions> ValidationOptions = new();

    internal static void ValidateDocument(JsonObject document, Type type)
    {
        if (type == typeof(UnstructuredObject) || !KubeJsonSerializer.TryGetTypeInfo(type, out _)) return;
        var options = ValidationOptions.GetValue(ReadTypeInfo(type).Options, static source =>
        {
            var validation = new JsonSerializerOptions(source);
            validation.Converters.Insert(0, new ValidationQuantityConverter());
            validation.MakeReadOnly();
            return validation;
        });
        _ = document.Deserialize(options.GetTypeInfo(type));
    }

    // Only the canonical DOM is stored. Avoid expanding a valid exponent into
    // a Fraction for the discarded CLR object. Typed reads keep the real converter.
    private sealed class ValidationQuantityConverter : JsonConverter<ResourceQuantity>
    {
        public override ResourceQuantity Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            _ = QuantityWireFormat.Canonical(JsonNode.Parse(ref reader)!);
            return new ResourceQuantity("0");
        }

        public override void Write(Utf8JsonWriter writer, ResourceQuantity value, JsonSerializerOptions options) =>
            throw new NotSupportedException();
    }

    internal static JsonObject CanonicalSnapshot(IKubernetesObject<V1ObjectMeta> obj)
    {
        // Reparse into an independent, ordinal DOM even when the caller used case-insensitive keys.
        var document = JsonNode.Parse(KubeJsonSerializer.Serialize(obj, obj.GetType()))!.AsObject();
        Canonicalize(document);
        return document;
    }

    internal static JsonObject Snapshot(IKubernetesObject<V1ObjectMeta> obj, Scheme? scheme = null)
    {
        var document = CanonicalSnapshot(obj);
        if (obj is UnstructuredObject) ValidateMetadataConflicts(document);
        else if (KubernetesRestHelper.TryInferGvk(obj.GetType(), obj, out var gvk, scheme))
            BuiltInApplySchema.Root(gvk).Normalize(document, WireConversion.ClrSnapshot);
        return document;
    }

    // Match the typed codec only for Kubernetes envelope fields. User map keys (e.g. labels and data)
    // and arbitrary custom resource fields must retain their original spelling.
    private static readonly HashSet<string> ResourceFields = new(StringComparer.OrdinalIgnoreCase)
        { "apiVersion", "kind", "metadata", "status" };
    private static readonly HashSet<string> MetadataFields = KubeJsonSerializer.GetTypeInfo<V1ObjectMeta>()
        .Properties.Select(property => property.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

    // Reject ambiguous snapshots and attempts to retarget a patch without rewriting
    // any wire names. Non-identity patch fields are decoded by the resource schema.
    internal static void ValidateMetadataConflicts(JsonObject document, JsonObject? existing = null, bool identityOnly = false)
    {
        if (document["metadata"] is not JsonObject metadata) return;
        foreach (var (name, value) in metadata)
        {
            if (!MetadataFields.TryGetValue(name, out var canonical) || name == canonical) continue;
            if (existing is null && !metadata.ContainsKey(canonical)) continue;
            if ((identityOnly || existing is not null) && canonical is not ("name" or "namespace")) continue;
            if (!JsonNode.DeepEquals(value, (existing ?? document)["metadata"]?[canonical]))
                throw KubeApiException.Invalid($"Conflicting values for '{canonical}'.");
        }
    }

    internal static void Canonicalize(JsonObject document, bool foldStatus = true)
    {
        foreach (var (key, value) in document.ToArray())
        {
            if (!ResourceFields.TryGetValue(key, out var field) || !foldStatus && field == "status") continue;
            if (field == "metadata" && value is not (null or JsonObject))
                throw KubeApiException.Invalid("metadata must be an object.");
            if (field is "kind" or "apiVersion" && value is not null &&
                (value is not JsonValue scalar || !scalar.TryGetValue<string>(out _)))
                throw KubeApiException.Invalid($"{field} must be a string.");

            if (field == "metadata" && key != field && value is JsonObject metadata && document[field] is JsonObject target)
            {
                // Merge split envelopes without changing the spelling of ObjectMeta members.
                foreach (var (name, item) in metadata.ToArray())
                    FoldField(metadata, name, name, item, target);
                document.Remove(key);
                continue;
            }
            if (key != field) FoldField(document, key, field, value);
        }
    }

    private static void FoldField(JsonObject obj, string key, string canonical, JsonNode? value, JsonObject? target = null)
    {
        target ??= obj;
        obj.Remove(key);
        if (target.TryGetPropertyValue(canonical, out var previous) && !JsonNode.DeepEquals(previous, value))
            throw KubeApiException.Invalid($"Conflicting values for '{canonical}'.");
        target[canonical] = value;
    }

    internal static bool IsWireProperty(JsonPropertyInfo property) =>
        !property.IsExtensionData &&
        !(property.Get is null && property.Set is null && property.AssociatedParameter is null) &&
        !(property.AttributeProvider is MemberInfo member &&
          member.GetCustomAttribute<JsonIgnoreAttribute>(inherit: true) is { Condition: JsonIgnoreCondition.Always });

    // The shared codec accepts case variants. Reject ambiguous typed input before it can
    // bind to a property that the ordinal patch and FieldsV1 paths did not address.
    internal static void ValidateFieldNames(JsonNode? node, Type type)
    {
        if (node is not (JsonObject or JsonArray) || !KubeJsonSerializer.TryGetTypeInfo(type, out var info)) return;
        switch (info.Kind)
        {
            case JsonTypeInfoKind.Object when node is JsonObject obj:
                foreach (var (name, value) in obj)
                {
                    var property = info.Properties.FirstOrDefault(p =>
                        IsWireProperty(p) && p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (property is null) continue;
                    if (property.Name != name)
                        throw KubeApiException.Invalid($"Field '{name}' must be spelled '{property.Name}'.");
                    if (property.CustomConverter is null) ValidateFieldNames(value, property.PropertyType);
                }
                break;
            case JsonTypeInfoKind.Enumerable when node is JsonArray list:
                foreach (var value in list) ValidateFieldNames(value, info.ElementType!);
                break;
            case JsonTypeInfoKind.Dictionary when node is JsonObject map:
                // A map key is user data, even if it happens to match a property name.
                foreach (var (_, value) in map) ValidateFieldNames(value, info.ElementType!);
                break;
        }
    }

    // The Kubernetes .NET time converter also accepts local times. metav1.Time requires a zone.
    [GeneratedRegex(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,9})?(?:Z|[+-](?:[01][0-9]|2[0-3]):[0-5][0-9])\z")]
    private static partial Regex TimestampFormat();

    internal static bool TryParseTimestamp(string text, out DateTime utc)
    {
        utc = default;
        if (!TimestampFormat().IsMatch(text) ||
            !DateTime.TryParseExact(text.AsSpan(0, 19), "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var time)) return false;

        // Parse the zone separately because RFC3339 permits offsets beyond DateTimeOffset's range.
        var zone = text.EndsWith('Z') ? text.Length - 1 : text.Length - 6;
        if (text[zone] != 'Z')
        {
            var minutes = int.Parse(text.AsSpan(zone + 1, 2), CultureInfo.InvariantCulture) * 60 +
                int.Parse(text.AsSpan(zone + 4, 2), CultureInfo.InvariantCulture);
            var ticks = time.Ticks + (text[zone] == '+' ? -minutes : minutes) * TimeSpan.TicksPerMinute;
            if (ticks < 0 || ticks > DateTime.MaxValue.Ticks) return false;
            time = new DateTime(ticks);
        }
        // Truncate, never round into the next second or microsecond.
        long place = TimeSpan.TicksPerSecond / 10;
        for (var i = 20; i < zone && place > 0; i++, place /= 10)
            time = time.AddTicks((text[i] - '0') * place);
        utc = DateTime.SpecifyKind(time, DateTimeKind.Utc);
        return true;
    }

    private static void ValidateTimestamp(JsonNode? value, string field)
    {
        if (value is null) return;
        if (value is not JsonValue scalar || !scalar.TryGetValue<string>(out var text) ||
            !TryParseTimestamp(text, out _))
            throw KubeApiException.Invalid($"metadata.{field} must be an RFC3339 timestamp with a timezone.");
    }

    internal static void ValidateMetadataTypes(JsonObject document)
    {
        if (document["metadata"] is not JsonObject metadata) return;
        ValidateTimestamp(metadata["creationTimestamp"], "creationTimestamp");
        ValidateTimestamp(metadata["deletionTimestamp"], "deletionTimestamp");
        if (metadata["managedFields"] is JsonArray entries)
        {
            foreach (var entry in entries.OfType<JsonObject>())
                ValidateTimestamp(entry["time"], "managedFields.time");
        }
        try
        {
            var typed = metadata.Deserialize(ReadTypeInfo<V1ObjectMeta>())!;
            if (typed.Finalizers?.Any(item => item is null) == true ||
                typed.Labels?.Values.Any(item => item is null) == true ||
                typed.Annotations?.Values.Any(item => item is null) == true ||
                typed.OwnerReferences?.Any(item => item is null) == true ||
                typed.ManagedFields?.Any(item => item is null) == true)
                throw KubeApiException.Invalid("Metadata collections cannot contain null entries.");
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            throw KubeApiException.Invalid($"Invalid metadata: {ex.Message}");
        }
    }

    internal static void ValidateManagedFields(JsonObject metadata, bool allowReset = false)
    {
        if (metadata["managedFields"] is not JsonArray entries) return;
        if (allowReset && entries is [JsonObject { Count: 0 }]) return;
        foreach (var item in entries)
        {
            if (item is not JsonObject entry || entry["apiVersion"]?.ToString() is not { Length: > 0 } ||
                entry["operation"]?.ToString() is not ("Apply" or "Update") ||
                entry["manager"]?.ToString() is not { Length: > 0 } manager ||
                entry["fieldsType"]?.ToString() != "FieldsV1" ||
                entry["fieldsV1"] is not (null or JsonObject))
                throw KubeApiException.Invalid("invalid managedFields: expected manager, apiVersion, Apply or Update and a FieldsV1 field set.");
            FieldManager.Validate(manager);
            if (entry["fieldsV1"] is JsonObject fields)
            {
                try
                {
                    entry["fieldsV1"] = FieldSet.FromJsonObject(fields).ToJsonObject();
                }
                catch (Exception error) when (error is JsonException or FormatException or OverflowException or ArgumentException)
                {
                    throw KubeApiException.Invalid($"Invalid FieldsV1: {error.Message}");
                }
            }
        }
    }

    internal static void CanonicalizePointer(JsonObject operation, string property, bool allowAliases)
    {
        if (operation[property] is not JsonValue pointer || !pointer.TryGetValue<string>(out var path) ||
            !path.StartsWith('/')) return;

        var parts = path.Split('/');
        if (!ResourceFields.TryGetValue(parts[1], out var field) || !allowAliases && field == "status") return;
        parts[1] = field;
        var canonical = string.Join('/', parts);
        if (!allowAliases && canonical != path)
            throw KubeApiException.Invalid($"JSON pointer '{path}' must be spelled '{canonical}'.");
        operation[property] = canonical;
    }
}
