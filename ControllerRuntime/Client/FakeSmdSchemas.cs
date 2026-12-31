using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using k8s.Models;
using KubeMachinery.Annotations;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using KubeMachinery.StructuredMergeDiff;

namespace ControllerRuntime.Client;

// Owned by a single fake client. All access after construction is under the
// store lock so a write observes one snapshot of the installed CRDs.
internal sealed class FakeSmdSchemas
{
    private const string MetaPrefix = "io.k8s.apimachinery.pkg.apis.meta.v1.";
    private static TypedParser BuiltIns => BuiltInSmdSchema.Parser;
    private static TypeRef Deduced => ParseableType.Deduced.TypeRef;
    private readonly Dictionary<JsonTypeInfo, ParseableType> _custom = [];
    private readonly Dictionary<GroupVersionKind, VersionSchema> _registered = [];
    private readonly Dictionary<GroupVersionKind, (string Name, VersionSchema Schema)> _installed = [];

    internal sealed record VersionSchema(GroupVersionKind Gvk, ParseableType? Type, bool Status, ScaleSubresource? Scale);

    internal void Register(JsonObject crd)
    {
        foreach (var schema in ConvertCrd(crd)) _registered[schema.Gvk] = schema;
    }

    internal static bool IsCrd(GroupVersionKind gvk) =>
        gvk is ("apiextensions.k8s.io", "v1", "CustomResourceDefinition");

    internal void Replace(string name, VersionSchema[] versions)
    {
        foreach (var gvk in _installed.Where(pair => pair.Value.Name == name).Select(pair => pair.Key).ToArray())
            _installed.Remove(gvk);
        foreach (var version in versions) _installed[version.Gvk] = (name, version);
    }

    private VersionSchema? Find(GroupVersionKind gvk) =>
        _installed.TryGetValue(gvk, out var entry) ? entry.Schema : _registered.GetValueOrDefault(gvk);

    internal ScaleSubresource? Scale(GroupVersionKind gvk) => Find(gvk)?.Scale;

    internal bool HasStatus(GroupVersionKind gvk) => Find(gvk)?.Status == true;

    internal bool AllowsStatus(GroupVersionKind gvk) =>
        Find(gvk)?.Type?.TypeRef.Map is not { ElementType: null } root || root.FindField("status") is not null;

    internal (ParseableType Type, bool DeducedMapMembership) Resolve(GroupVersionKind gvk, ApplySchema schema)
    {
        if (Find(gvk)?.Type is { } registered) return (registered, false);
        // The wire model carries the exact Go package name even for groups
        // such as rbac.authorization.k8s.io and internal.apiserver.k8s.io.
        var name = gvk.Group switch
        {
            "apiextensions.k8s.io" => $"io.k8s.apiextensions-apiserver.pkg.apis.apiextensions.{gvk.Version}.{gvk.Kind}",
            "apiregistration.k8s.io" => $"io.k8s.kube-aggregator.pkg.apis.apiregistration.{gvk.Version}.{gvk.Kind}",
            _ when (schema.Wire.Model ?? schema.Wire.ConversionModel) is { } model => "io.k8s.api." + model,
            _ => null
        };
        if (name is not null && BuiltIns.TryGetType(name, out var builtin)) return (builtin, false);
        if (schema.Info is not { } info) return (ParseableType.Deduced, false);
        if (!_custom.TryGetValue(info, out var type)) _custom[info] = type = FromContract(info);
        return (type, schema.IsTypedCustom);
    }

    // Use the wire form for both V1JSONSchemaProps and YAML. Items,
    // additionalProperties and defaults are polymorphic in the CLR model.
    internal static VersionSchema[] ConvertCrd(JsonObject crd)
    {
        if (crd["spec"] is not JsonObject spec || spec["versions"] is not JsonArray versions ||
            spec["group"]?.ToString() is not { Length: > 0 } group ||
            spec["names"]?["kind"]?.ToString() is not { Length: > 0 } kind) return [];
        var result = new List<VersionSchema>();
        foreach (var version in versions.OfType<JsonObject>())
        {
            if (version["name"]?.ToString() is not { Length: > 0 } name) continue;
            var subresources = version["subresources"];
            var scale = subresources?["scale"] is JsonObject paths
                ? ScaleSubresource.FromPaths(ReadString(paths["specReplicasPath"], "specReplicasPath"),
                    ReadString(paths["statusReplicasPath"], "statusReplicasPath"),
                    paths["labelSelectorPath"] is { } selector ? ReadString(selector, "labelSelectorPath") : null)
                : null;
            var root = version["schema"]?["openAPIV3Schema"] as JsonObject;
            if (root is null && scale is null) continue;
            // Subresource paths alone must not displace the CLR merge contract.
            var type = root is null ? null : new ParseableType(BuiltIns, OpenApi(root, root: true));
            result.Add(new(new(group, name, kind), type, subresources?["status"] is not null, scale));
        }
        return [.. result];
    }

    private static string ReadString(JsonNode? node, string key) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text :
            throw KubeApiException.Invalid($"Expected a string for '{key}'.");

    private static string? OptionalString(JsonObject schema, string key) =>
        schema.TryGetPropertyValue(key, out var node) ? ReadString(node, key) : null;

    private static bool ReadBoolean(JsonNode? node, string key) =>
        node is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag :
            throw KubeApiException.Invalid($"Expected a boolean for '{key}'.");

    private static JsonArray? OptionalArray(JsonObject schema, string key) =>
        !schema.TryGetPropertyValue(key, out var node) ? null :
            node as JsonArray ?? throw KubeApiException.Invalid($"Expected an array for '{key}'.");

    private static TypeRef OpenApi(JsonObject schema, bool root = false, bool preserve = false)
    {
        if (schema.TryGetPropertyValue("x-kubernetes-preserve-unknown-fields", out var unknown))
            preserve |= ReadBoolean(unknown, "x-kubernetes-preserve-unknown-fields");
        var intOrString = schema.TryGetPropertyValue("x-kubernetes-int-or-string", out var extension)
            && ReadBoolean(extension, "x-kubernetes-int-or-string");
        var shape = OptionalString(schema, "type");
        if (intOrString || shape == "string" && OptionalString(schema, "format") == "int-or-string")
            return new() { Scalar = Scalar.Untyped };
        if (shape == "array" || schema["items"] is not null)
            return Collection(schema["items"] is JsonObject item ? OpenApi(item, preserve: preserve) : Deduced,
                OptionalString(schema, "x-kubernetes-list-type"),
                OptionalArray(schema, "x-kubernetes-list-map-keys")?.Select(k => ReadString(k, "x-kubernetes-list-map-keys")).ToArray());
        var properties = schema["properties"] as JsonObject;
        if (!root && shape != "object" && properties is null && schema["additionalProperties"] is null)
            return shape switch
            {
                "string" => new() { Scalar = Scalar.String },
                "number" or "integer" => new() { Scalar = Scalar.Numeric },
                "boolean" => new() { Scalar = Scalar.Boolean },
                _ => Deduced
            };

        var fields = new List<StructField>();
        foreach (var (name, value) in properties ?? [])
        {
            if (root && name == "metadata" || value is not JsonObject child) continue;
            fields.Add(new() { Name = name, Type = OpenApi(child, preserve: preserve), Default = child["default"] });
        }
        if (root) fields.Add(new() { Name = "metadata", Type = new() { NamedType = MetaPrefix + "ObjectMeta" } });
        var additional = schema["additionalProperties"] switch
        {
            JsonObject element => OpenApi(element, preserve: preserve),
            null when preserve || properties is null or { Count: 0 } => Deduced,
            null => null,
            var flag => ReadBoolean(flag, "additionalProperties") ? Deduced : null
        };
        var unions = Unions(schema).ToArray();
        // A discriminator-free choice occupying an entire object is one
        // replaceable value. A discriminated choice uses SMD sibling clearing.
        var relationship = OptionalString(schema, "x-kubernetes-map-type") switch
        {
            "atomic" => ElementRelationship.Atomic,
            "granular" => ElementRelationship.Granular,
            null when unions is [{ Discriminator: null } choice] && additional is null &&
                fields.All(f => choice.Fields.Any(u => u.FieldName == f.Name)) => ElementRelationship.Atomic,
            null => ElementRelationship.Granular,
            _ => throw KubeApiException.Invalid("Invalid x-kubernetes-map-type.")
        };
        return new()
        {
            Map = new()
            {
                Fields = [.. fields], ElementType = additional,
                ElementRelationship = relationship, Unions = [.. unions]
            }
        };
    }

    private static IEnumerable<Union> Unions(JsonObject schema)
    {
        if (OptionalArray(schema, "x-kubernetes-unions") is { } declarations)
        {
            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var declaration in declarations)
            {
                if (declaration is not JsonObject unionSchema || unionSchema["fields-to-discriminateBy"] is not JsonObject mapping)
                    throw KubeApiException.Invalid("Expected a union member mapping.");
                var discriminator = OptionalString(unionSchema, "discriminator");
                if (discriminator != null && !used.Add(discriminator))
                    throw KubeApiException.Invalid($"Multiple unions use '{discriminator}'.");
                var values = new HashSet<string>(StringComparer.Ordinal);
                var fields = new List<UnionField>();
                foreach (var (name, tag) in mapping.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    var value = ReadString(tag, name);
                    if (!used.Add(name) || !values.Add(value))
                        throw KubeApiException.Invalid($"Invalid union member '{name}'.");
                    fields.Add(new() { FieldName = name, DiscriminatorValue = value });
                }
                yield return new() { Discriminator = discriminator, Fields = [.. fields] };
            }
        }
        else if (OneOf(OptionalArray(schema, "oneOf")) is { } union) yield return union;
    }

    // Only mutually exclusive, individually required members describe an
    // SMD union. Other oneOf validations do not define merge semantics.
    private static Union? OneOf(JsonArray? alternatives)
    {
        if (alternatives is not { Count: > 1 }) return null;
        string? discriminator = null;
        var members = new List<UnionField>();
        foreach (var alternative in alternatives)
        {
            if (alternative is not JsonObject choice) throw KubeApiException.Invalid("Expected a oneOf schema.");
            if (OptionalArray(choice, "required") is not { } required) return null;
            string? tag = null, value = null;
            if (choice["properties"] is JsonObject properties)
                foreach (var (name, property) in properties)
                    if (property is JsonObject field && field["enum"] is JsonArray and [JsonValue literal] &&
                        literal.TryGetValue<string>(out var text))
                        (tag, value) = (name, text);
            if (members.Count != 0 && tag != discriminator) return null;
            discriminator = tag;
            if (required.Select(r => ReadString(r, "required")).Where(n => n != tag).ToArray() is not [var member])
                return null;
            if (value is not null && members.Any(m => m.DiscriminatorValue == value))
                throw KubeApiException.Invalid($"Duplicate oneOf discriminator value '{value}'.");
            if (members.Any(m => m.FieldName == member)) return null;
            members.Add(new() { FieldName = member, DiscriminatorValue = value });
        }
        return new() { Discriminator = discriminator, Fields = [.. members] };
    }

    private static TypeRef Collection(TypeRef element, string? kind, string[]? keys)
    {
        if (kind is not (null or "atomic" or "map" or "set"))
            throw KubeApiException.Invalid($"Invalid list type '{kind}'.");
        if (kind == "map" && (keys is not { Length: > 0 } || keys.Any(string.IsNullOrEmpty) ||
            keys.Distinct(StringComparer.Ordinal).Count() != keys.Length))
            throw KubeApiException.Invalid("Expected distinct, non-empty list map keys.");
        return new()
        {
            List = new()
            {
                ElementType = element,
                ElementRelationship = kind is "map" or "set" ? ElementRelationship.Associative : ElementRelationship.Atomic,
                Keys = kind == "map" ? [.. keys!] : []
            }
        };
    }

    private static ParseableType FromContract(JsonTypeInfo root)
    {
        var definitions = new List<TypeDef>();
        var models = new Dictionary<Type, string>();
        var reference = Model(root.Type);
        var parser = new TypedParser(new SmdSchema { Types = [.. definitions] }).WithFallback(BuiltIns);
        return new(parser, reference);

        TypeRef Model(Type type, KubebuilderValidationAttribute? marker = null, MemberInfo? member = null)
        {
            if (type == typeof(UnstructuredObject) || type == typeof(JsonElement) || typeof(JsonNode).IsAssignableFrom(type)
                || marker is { Schemaless: true } || !root.Options.TryGetTypeInfo(type, out var info)) return Deduced;
            var annotation = type.GetCustomAttribute<KubebuilderValidationAttribute>();
            var relationship = (marker?.StructType ?? marker?.MapType ?? annotation?.StructType ?? annotation?.MapType) switch
            {
                "atomic" => ElementRelationship.Atomic,
                "granular" => ElementRelationship.Granular,
                _ => (ElementRelationship?)null
            };
            if (info.Kind == JsonTypeInfoKind.Enumerable)
            {
                var (kind, keys) = ListMarker(member, marker ?? annotation);
                return Collection(Model(info.ElementType!), kind, keys);
            }
            if (info.Kind == JsonTypeInfoKind.Dictionary)
                return new() { Map = new() { ElementType = Model(info.ElementType!),
                    ElementRelationship = relationship ?? ElementRelationship.Granular } };
            if (info.Kind != JsonTypeInfoKind.Object)
            {
                var scalar = Nullable.GetUnderlyingType(type) ?? type;
                if (scalar == typeof(string)) return new() { Scalar = Scalar.String };
                if (scalar == typeof(bool)) return new() { Scalar = Scalar.Boolean };
                if (scalar.IsPrimitive && scalar != typeof(char) || scalar == typeof(decimal))
                    return new() { Scalar = Scalar.Numeric };
                return Deduced;
            }
            if (type.Assembly == typeof(V1Pod).Assembly && type.Name.StartsWith("V1", StringComparison.Ordinal))
            {
                var suffix = type.Name[2..];
                if (BuiltIns.TryGetType(MetaPrefix + suffix, out var meta))
                {
                    // Apply-create records unconverted custom metadata, including
                    // unknown spellings discarded by the later CLR conversion.
                    if (type == typeof(V1ObjectMeta))
                        return new() { Map = BuiltIns.Resolve(meta.TypeRef).Map! with { ElementType = Deduced } };
                    return meta.TypeRef with { ElementRelationship = relationship };
                }
                if (BuiltIns.TryGetType("io.k8s.api.core.v1." + suffix, out var core))
                    return core.TypeRef with { ElementRelationship = relationship };
            }
            if (!models.TryGetValue(type, out var name))
            {
                name = type.AssemblyQualifiedName!;
                models[type] = name;
                var fields = new List<StructField>();
                foreach (var property in info.Properties.Where(ResourceJson.IsWireProperty))
                {
                    var source = property.AttributeProvider as MemberInfo;
                    var child = property.CustomConverter is null
                        ? Model(property.PropertyType, source?.GetCustomAttribute<KubebuilderValidationAttribute>(), source)
                        : Deduced;
                    var value = source?.GetCustomAttribute<KubebuilderDefaultAttribute>()?.Value;
                    fields.Add(new() { Name = property.Name, Type = child,
                        Default = value is null ? null : JsonNode.Parse(KubeJsonSerializer.Serialize(value)) });
                }
                definitions.Add(new() { Name = name, Map = new() { Fields = [.. fields], ElementType = Deduced } });
            }
            return new() { NamedType = name, ElementRelationship = relationship };
        }
    }

    private static (string? Kind, string[]? Keys) ListMarker(MemberInfo? member, KubebuilderValidationAttribute? marker)
    {
        if (marker?.ListType is not null || member is null) return (marker?.ListType, marker?.ListMapKeys);
        foreach (var attribute in member.CustomAttributes)
        {
            if (attribute.AttributeType.Name is not ("KubebuilderListTypeAttribute" or "ListTypeAttribute")) continue;
            var args = attribute.ConstructorArguments;
            var kind = args.FirstOrDefault().Value as string;
            var keys = args.Skip(1).FirstOrDefault().Value;
            foreach (var arg in attribute.NamedArguments)
            {
                if (arg.MemberName is "ListType" or "Type") kind = arg.TypedValue.Value as string;
                if (arg.MemberName == "ListMapKeys") keys = arg.TypedValue.Value;
            }
            return (kind, (keys as IEnumerable<CustomAttributeTypedArgument>)?.Select(a => (string)a.Value!).ToArray());
        }
        return default;
    }
}
