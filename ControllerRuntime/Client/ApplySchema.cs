using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;

namespace ControllerRuntime.Client;

internal enum EmptyValue { None, String, Boolean, Number, List, Map, Time }

// Each edge carries its child model (the element model for collections).
// A missing Zero means Go omits the field. The JSON literal "null" is a
// retained nil value, e.g. PodSpec.containers.
internal readonly partial record struct BuiltInApplySchema(
    string? Model = null, string? Zero = null, bool Map = false, string? ElementZero = null,
    EmptyValue Omit = EmptyValue.None, string? ConversionModel = null, bool DefaultTyped = true,
    WireKind Kind = WireKind.Raw)
{
    private static bool IsZeroTime(JsonNode value) =>
        value is JsonValue scalar && scalar.TryGetValue<string>(out var text) &&
        text is "0001-01-01T00:00:00Z" or "0001-01-01T00:00:00.000000Z";

    private bool IsEmpty(JsonNode value) => Omit switch
    {
        EmptyValue.String => value is JsonValue text && text.TryGetValue<string>(out var s) && s.Length == 0,
        EmptyValue.Boolean => value.GetValueKind() == JsonValueKind.False,
        EmptyValue.Number => value is JsonValue number && number.TryGetValue<double>(out var n) && n == 0,
        EmptyValue.List => value is JsonArray { Count: 0 },
        EmptyValue.Time => IsZeroTime(value),
        EmptyValue.Map => value is JsonObject { Count: 0 },
        _ => false
    };

    // A struct's JSON zero includes its required members and all embedded value
    // structs. Ordinary writes retain the supplied shape of optional fields.
    internal void Normalize(JsonObject obj, WireConversion mode = WireConversion.ApplyCreate)
    {
        if ((ConversionModel ?? Model) is not { } model || !Fields.TryGetValue(model, out var fields)) return;
        for (int i = obj.Count - 1; i >= 0; i--)
        {
            var (name, value) = obj.GetAt(i);
            if (!fields.TryGetValue(name, out var field))
            {
                if (mode == WireConversion.ClrSnapshot) continue;
                // Apply-create enters SMD unstructured. On update, conversion
                // discards unknown members before SMD sees the configuration.
                if (mode == WireConversion.ApplyCreate)
                    throw KubeApiException.Invalid($"Unknown field '{name}' on {model}.");
                obj.RemoveAt(i);
                continue;
            }
            if (value is null) continue;
            // The CLR codec already emits wire scalars except for the precision
            // of Kubernetes timestamps. Raw JSON is validated on fake writes.
            if (mode == WireConversion.ClrSnapshot && field.Kind is not (WireKind.Object or WireKind.Time or WireKind.MicroTime))
                continue;
            var normalized = field.ConvertField(value, mode, name);
            if (!ReferenceEquals(value, normalized)) obj[name] = normalized;
        }
        if (mode == WireConversion.ClrSnapshot) return;
        foreach (var (name, field) in fields)
        {
            if (mode == WireConversion.Validate)
            {
                // Required scalar fields such as Container.name also supply list keys.
                if (field.Zero is { } required && field.Kind != WireKind.Object && required != "null" && !obj.ContainsKey(name))
                    obj[name] = JsonNode.Parse(required);
                continue;
            }
            if (obj[name] is not { } value)
            {
                if (field.Zero is { } zero) obj[name] = JsonNode.Parse(zero);
                else obj.Remove(name);
            }
            else if (field.IsEmpty(value)) obj.Remove(name);
            else if (field.Kind is WireKind.Time or WireKind.MicroTime && IsZeroTime(value))
                obj[name] = null;
        }
    }

    private JsonNode ConvertField(JsonNode value, WireConversion mode, string name)
    {
        if (ElementZero is null) return ConvertValue(value, mode, name);
        if (Map && value is JsonObject map)
        {
            for (var i = 0; i < map.Count; i++)
            {
                var (key, entry) = map.GetAt(i);
                var item = ConvertElement(entry, mode, name);
                if (!ReferenceEquals(entry, item)) map[key] = item;
            }
        }
        else if (!Map && value is JsonArray list)
        {
            for (var i = 0; i < list.Count; i++)
            {
                var item = ConvertElement(list[i], mode, name);
                if (!ReferenceEquals(list[i], item)) list[i] = item;
            }
        }
        else throw new JsonException($"Expected {(Map ? "object" : "array")} for '{name}'.");
        return value;
    }

    private JsonNode? ConvertElement(JsonNode? value, WireConversion mode, string name) =>
        value is not null ? ConvertValue(value, mode, name)
            : mode is WireConversion.Validate or WireConversion.ClrSnapshot ? null : JsonNode.Parse(ElementZero!);

    private JsonNode ConvertValue(JsonNode value, WireConversion mode, string name)
    {
        if (Kind is WireKind.Time or WireKind.MicroTime)
            return JsonValue.Create(WireScalar.CanonicalTime(value, Kind, mode, name));
        if (Kind == WireKind.Bytes)
        {
            // On apply-create SMD validates the unstructured string before Go decodes []byte.
            if (mode == WireConversion.ApplyCreate && value is JsonArray)
                throw KubeApiException.Invalid($"Expected a string for '{name}'.");
            return JsonValue.Create(WireScalar.CanonicalBytes(value, name));
        }
        if (Kind == WireKind.Quantity) return JsonValue.Create(QuantityWireFormat.Canonical(value));
        if (Kind == WireKind.Object && value is JsonObject child)
        {
            Normalize(child, mode);
            return child;
        }
        if (!WireScalar.IsValid(Kind, value)) throw new JsonException($"Expected {Kind} for '{name}'.");
        return value;
    }
}

internal readonly record struct ApplySchema(JsonTypeInfo? Info, BuiltInApplySchema Wire, bool Typed = false)
{
    internal static ApplySchema Root(Type type, BuiltInApplySchema wire, bool typed)
    {
        if (wire.Model is not null || type == typeof(UnstructuredObject) || type.Assembly == typeof(V1Pod).Assembly)
            return new(null, wire, typed);
        return Custom(type) with { Typed = typed };
    }

    internal bool IsTypedCustom => Typed && Info is not null;

    // before-first-apply compares the live object against scheme.New(gvk).
    internal JsonObject EmptyObject()
    {
        if (IsTypedCustom && Info!.CreateObject is { } create)
            return SerializeEmptyObject(create(), Info);
        return Typed && Wire.Zero is { } json ? JsonNode.Parse(json)!.AsObject() : new();
    }

    private static readonly ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions> EmptyObjectOptions = new();

    // An uninitialized JsonElement has no JSON representation. Omit just those
    // properties while retaining the generated contract and property converters.
    private static JsonSerializerOptions CreateEmptyObjectOptions(JsonSerializerOptions source)
    {
        var options = new JsonSerializerOptions(source)
        {
            TypeInfoResolver = source.TypeInfoResolver!.WithAddedModifier(static info =>
            {
                foreach (var property in info.Properties)
                {
                    if (property.PropertyType != typeof(JsonElement) && property.PropertyType != typeof(JsonElement?))
                        continue;
                    var previous = property.ShouldSerialize;
                    // Setting ShouldSerialize overrides the options' default null handling.
                    var omitNull = info.Options.DefaultIgnoreCondition is JsonIgnoreCondition.WhenWritingNull or JsonIgnoreCondition.WhenWritingDefault;
                    property.ShouldSerialize = (owner, value) =>
                        value is not JsonElement { ValueKind: JsonValueKind.Undefined } &&
                        (previous?.Invoke(owner, value) ?? (value is not null || !omitNull));
                }
            })
        };
        options.MakeReadOnly();
        return options;
    }

    private static JsonObject SerializeEmptyObject(object instance, JsonTypeInfo info)
    {
        try
        {
            var options = EmptyObjectOptions.GetValue(info.Options, CreateEmptyObjectOptions);
            return JsonSerializer.SerializeToNode(instance, options.GetTypeInfo(info.Type))!.AsObject();
        }
        catch (InvalidOperationException)
        {
            // Collection elements have no ShouldSerialize hook.
            return SerializeEmptyObjectFallback(instance, info);
        }
    }

    // A property can use a different converter from every other occurrence of its type.
    // Keep its source-generated resolver chain and scope the override to this property.
    private static readonly ConditionalWeakTable<JsonPropertyInfo, JsonTypeInfo> ConvertedProperties = new();

    private static JsonObject SerializeEmptyObjectFallback(object instance, JsonTypeInfo info)
    {
        var result = new JsonObject();
        if (info.Kind != JsonTypeInfoKind.Object)
            return result;

        var defaultIgnore = info.Options.DefaultIgnoreCondition;
        foreach (var prop in info.Properties)
        {
            if (!ResourceJson.IsWireProperty(prop) || prop.Get is null) continue;
            var propVal = prop.Get(instance);
            if (prop.ShouldSerialize is { } should && !should(instance, propVal)) continue;

            var propIgnore = prop.AttributeProvider is MemberInfo member &&
                member.GetCustomAttribute<JsonIgnoreAttribute>(inherit: true) is { } attr &&
                attr.Condition != JsonIgnoreCondition.Never
                    ? attr.Condition
                    : defaultIgnore;
            if (propVal is null && propIgnore is JsonIgnoreCondition.WhenWritingNull or JsonIgnoreCondition.WhenWritingDefault)
                continue;

            KubeJsonSerializer.TryGetTypeInfo(prop.PropertyType, out var childInfo);
            childInfo ??= info.Options.TryGetTypeInfo(prop.PropertyType, out var optInfo) ? optInfo : null;
            if (propVal is not null && propIgnore == JsonIgnoreCondition.WhenWritingDefault && IsDefaultValue(propVal, childInfo))
                continue;
            if (prop.CustomConverter is not null)
            {
                var ownerType = info.Type;
                var converted = ConvertedProperties.GetValue(prop, property =>
                {
                    var baseOptions = EmptyObjectOptions.GetValue(property.Options, CreateEmptyObjectOptions);
                    var options = new JsonSerializerOptions(baseOptions)
                    {
                        TypeInfoResolver = baseOptions.TypeInfoResolver!.WithAddedModifier(contract =>
                        {
                            if (contract.Type != ownerType) return;
                            foreach (var sibling in contract.Properties)
                                if (sibling.Name != property.Name) sibling.ShouldSerialize = static (_, _) => false;
                        })
                    };
                    options.MakeReadOnly();
                    return options.GetTypeInfo(ownerType);
                });
                var wrapper = JsonSerializer.SerializeToNode(instance, converted)!.AsObject();
                if (wrapper.Remove(prop.Name, out var node)) result[prop.Name] = node;
                continue;
            }
            if (!TrySerializeEmptyNode(propVal, childInfo, out var childNode))
                continue;
            if (childNode is null && propIgnore is JsonIgnoreCondition.WhenWritingNull or JsonIgnoreCondition.WhenWritingDefault)
                continue;
            result[prop.Name] = childNode;
        }
        return result;
    }

    private static bool IsDefaultValue(object value, JsonTypeInfo? info)
    {
        if (!value.GetType().IsValueType)
            return false;
        if (info?.CreateObject is { } create)
            return Equals(value, create());
        return value switch
        {
            bool b => !b,
            byte n => n == 0,
            sbyte n => n == 0,
            short n => n == 0,
            ushort n => n == 0,
            int n => n == 0,
            uint n => n == 0,
            long n => n == 0,
            ulong n => n == 0,
            nint n => n == 0,
            nuint n => n == 0,
            float n => n == 0f,
            double n => n == 0d,
            decimal n => n == 0m,
            char c => c == '\0',
            DateTime dt => dt == default,
            DateTimeOffset dto => dto == default,
            TimeSpan ts => ts == default,
            DateOnly d => d == default,
            TimeOnly t => t == default,
            Guid g => g == default,
            Enum e => Convert.ToInt64(e, System.Globalization.CultureInfo.InvariantCulture) == 0,
            _ => false
        };
    }

    private static bool TrySerializeEmptyNode(object? value, JsonTypeInfo? info, out JsonNode? node)
    {
        if (value is null)
        {
            node = null;
            return true;
        }
        if (value is JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Undefined)
            {
                node = null;
                return false;
            }
            node = JsonNode.Parse(element.GetRawText());
            return true;
        }
        if (value is JsonNode dom)
        {
            node = dom.DeepClone();
            return true;
        }
        if (info?.Kind == JsonTypeInfoKind.Object)
        {
            node = SerializeEmptyObject(value, info);
            return true;
        }
        if (info?.Kind == JsonTypeInfoKind.Enumerable && value is IEnumerable seq and not string)
        {
            KubeJsonSerializer.TryGetTypeInfo(info.ElementType!, out var elemInfo);
            elemInfo ??= info.Options.TryGetTypeInfo(info.ElementType!, out var optElem) ? optElem : null;
            var arr = new JsonArray();
            foreach (var item in seq)
            {
                if (TrySerializeEmptyNode(item, elemInfo, out var itemNode))
                    arr.Add(itemNode);
            }
            node = arr;
            return true;
        }
        if (info?.Kind == JsonTypeInfoKind.Dictionary && value is IDictionary dict)
        {
            KubeJsonSerializer.TryGetTypeInfo(info.ElementType!, out var valInfo);
            valInfo ??= info.Options.TryGetTypeInfo(info.ElementType!, out var optVal) ? optVal : null;
            var map = new JsonObject();
            foreach (DictionaryEntry entry in dict)
            {
                if (entry.Key is not null && TrySerializeEmptyNode(entry.Value, valInfo, out var valNode))
                    map[entry.Key.ToString()!] = valNode;
            }
            node = map;
            return true;
        }
        if (info is null)
        {
            node = null;
            return false;
        }
        node = JsonSerializer.SerializeToNode(value, info);
        return true;
    }

    private static ApplySchema Custom(Type? type)
    {
        if (type is null) return default;
        if (type == typeof(V1ObjectMeta)) return new(null, new("apis.meta.v1.ObjectMeta"));
        KubeJsonSerializer.TryGetTypeInfo(type, out var info);
        return new(info, default);
    }

    private ApplySchema Child(string name, out JsonPropertyInfo? property)
    {
        property = Info?.Kind == JsonTypeInfoKind.Object
            ? Info.Properties.FirstOrDefault(p => ResourceJson.IsWireProperty(p) && p.Name == name)
            : null;
        if (property?.CustomConverter is not null) return default;
        return Custom(property?.PropertyType ?? Info?.ElementType);
    }

    // Project only supplied fields. A CLR round trip would inject constructor
    // defaults into a sparse apply configuration and claim them for the writer.
    internal void NormalizeCustom(JsonNode node, WireConversion mode)
    {
        if (Wire.Model is not null && node is JsonObject metadata)
        {
            Wire.Normalize(metadata, mode);
            return;
        }
        if (Info?.Kind == JsonTypeInfoKind.Enumerable && node is JsonArray list)
        {
            var element = Custom(Info.ElementType);
            foreach (var item in list)
                if (item is not null) element.NormalizeCustom(item, mode);
            return;
        }
        // Converter-owned values (including the JSON DOM and UnstructuredObject)
        // have no declared member names. Leave their contents to the converter.
        if (node is not JsonObject obj || Info?.Kind is not (JsonTypeInfoKind.Dictionary or JsonTypeInfoKind.Object))
            return;

        // An initialized empty spec, like a Go value struct, is present even
        // when the wire input omits it. Never add default scalar values.
        if (IsTypedCustom)
            foreach (var (name, value) in EmptyObject())
                if (value is JsonObject { Count: 0 } &&
                    !Info.Properties.Any(p => p.Name == name && p.CustomConverter is not null))
                    obj.TryAdd(name, new JsonObject());

        var dictionary = Info.Kind == JsonTypeInfoKind.Dictionary;
        for (var i = obj.Count - 1; i >= 0; i--)
        {
            var (name, value) = obj.GetAt(i);
            var child = Child(name, out var property);
            if (!dictionary && property is null)
            {
                if (!Info.Properties.Any(p => p.IsExtensionData)) obj.RemoveAt(i);
                continue;
            }
            if (value is not null) child.NormalizeCustom(value, mode);
            else if (mode == WireConversion.ApplyUpdate)
            {
                if (!dictionary) obj.RemoveAt(i);
                else if (Info.ElementType == typeof(string)) obj[name] = "";
            }
        }
    }
}
