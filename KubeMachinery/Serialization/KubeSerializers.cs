using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace KubeMachinery.Serialization;

/// <summary>
/// Kubernetes-aligned JSON serializer using System.Text.Json (honors [JsonPropertyName] and omits nulls).
/// </summary>
public static class KubeJsonSerializer
{
    private sealed record OptionsSnapshot(JsonSerializerOptions Default, JsonSerializerOptions Indented);

    private static readonly Lock RegistrationLock = new();
    private static volatile OptionsSnapshot _options = CreateOptions([KubeJsonContext.Default]);

    public static JsonSerializerOptions DefaultOptions => _options.Default;
    public static JsonSerializerOptions IndentedOptions => _options.Indented;

    public static void RegisterTypeInfoResolver(IJsonTypeInfoResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        lock (RegistrationLock)
        {
            var chain = DefaultOptions.TypeInfoResolverChain;
            if (chain.Any(existing => resolver is JsonSerializerContext
                    ? existing.GetType() == resolver.GetType()
                    : ReferenceEquals(existing, resolver)))
            {
                return;
            }

            _options = CreateOptions([resolver, .. chain]);
        }
    }

    private static OptionsSnapshot CreateOptions(IJsonTypeInfoResolver[] resolvers)
    {
        var options = new JsonSerializerOptions(KubeJsonContext.Default.Options);
        options.TypeInfoResolverChain.Clear();
        foreach (var resolver in resolvers)
        {
            options.TypeInfoResolverChain.Add(resolver);
        }

        var indented = new JsonSerializerOptions(options) { WriteIndented = true };
        options.MakeReadOnly();
        indented.MakeReadOnly();
        return new(options, indented);
    }

    public static JsonTypeInfo<T> GetTypeInfo<T>() => (JsonTypeInfo<T>)GetTypeInfo(typeof(T));

    public static JsonTypeInfo GetTypeInfo(Type type) => GetTypeInfo(type, false);

    public static bool TryGetTypeInfo(Type type, [NotNullWhen(true)] out JsonTypeInfo? typeInfo) =>
        DefaultOptions.TryGetTypeInfo(type, out typeInfo);

    private static JsonTypeInfo GetTypeInfo(Type type, bool indented)
    {
        var options = indented ? IndentedOptions : DefaultOptions;
        if (options.TryGetTypeInfo(type, out var info)) return info;

        // A type token alone need not run the module initializer that registers its context.
        RuntimeHelpers.RunModuleConstructor(type.Module.ModuleHandle);
        options = indented ? IndentedOptions : DefaultOptions;
        return options.TryGetTypeInfo(type, out info) ? info : throw new NotSupportedException(
            $"No JSON metadata for '{type.FullName}'. Register a JsonSerializerContext for this type " +
            "via KubeJsonSerializer.RegisterTypeInfoResolver(...).");
    }

    public static string Serialize<T>(T value, bool indented = false) =>
        Serialize(value, typeof(T), indented);

    public static string Serialize(object? value, Type inputType, bool indented = false)
    {
        if (value is null && inputType == typeof(object)) return "null";
        if (value is not null && inputType.IsInstanceOfType(value))
        {
            // JsonValue uses private runtime implementations behind its public DOM contract.
            inputType = value is JsonValue ? typeof(JsonValue) : value.GetType();
        }
        return JsonSerializer.Serialize(value, GetTypeInfo(inputType, indented));
    }

    public static string Serialize<T>(T value, JsonTypeInfo<T> typeInfo) =>
        JsonSerializer.Serialize(value, typeInfo);

    public static T? Deserialize<T>(string json) =>
        JsonSerializer.Deserialize(json, GetTypeInfo<T>());

    public static object? Deserialize(string json, Type returnType) =>
        JsonSerializer.Deserialize(json, GetTypeInfo(returnType));

    public static T? Deserialize<T>(string json, JsonTypeInfo<T> typeInfo) =>
        JsonSerializer.Deserialize(json, typeInfo);

    public static void CopyProperties(object source, object target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        if (!source.GetType().IsInstanceOfType(target))
        {
            throw new ArgumentException($"Target must be an instance of '{source.GetType()}'.", nameof(target));
        }

        var typeInfo = GetTypeInfo(source.GetType());
        if (typeInfo.Kind != JsonTypeInfoKind.Object)
        {
            throw new NotSupportedException($"Copying properties requires JSON object metadata for '{typeInfo.Type}'.");
        }

        foreach (var property in typeInfo.Properties)
        {
            if (property.Get is { } get && property.Set is { } set)
            {
                set(target, get(source));
            }
        }
    }
}

/// <summary>
/// Port of sigs.k8s.io/yaml: converts YAML through JSON so CLR types only need System.Text.Json attributes
/// (compatible with all KubernetesClient V1* models and user CustomResources).
/// </summary>
public static class KubeYamlSerializer
{
    public static string Serialize<T>(T value, bool quoteNecessaryStrings = false) =>
        Serialize(value, typeof(T), quoteNecessaryStrings);

    public static string Serialize(object? value, Type inputType, bool quoteNecessaryStrings = false)
    {
        ArgumentNullException.ThrowIfNull(inputType);
        return KubeYamlWriter.Write(value, inputType, quoteNecessaryStrings);
    }

    // Preserve the value type at the call site for arbitrary read-only maps without reflection.
    [OverloadResolutionPriority(1)]
    public static string Serialize<TValue>(IEnumerable<KeyValuePair<string, TValue>> entries, bool quoteNecessaryStrings = false) =>
        entries is JsonObject or null
            ? Serialize(entries, typeof(JsonObject), quoteNecessaryStrings)
            : Serialize(entries.Select(pair => new KeyValuePair<string, object?>(pair.Key, pair.Value)),
                typeof(IEnumerable<KeyValuePair<string, object?>>), quoteNecessaryStrings);

    public static T? Deserialize<T>(string yaml)
    {
        var json = YamlToJson(yaml);
        if (string.IsNullOrWhiteSpace(json) || json == "null")
        {
            return default;
        }

        return KubeJsonSerializer.Deserialize<T>(json);
    }

    public static string YamlToJson(string yaml) =>
        ReadDocuments(yaml).FirstOrDefault()?.ToJsonString() ?? "null";

    internal static IEnumerable<JsonNode?> ReadDocuments(string yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml)) yield break;
        var stream = new YamlStream();
        using var reader = new StringReader(yaml);
        stream.Load(reader);
        foreach (var document in stream.Documents)
        {
            // YamlDotNet represents an empty document as a plain empty scalar.
            if (document.RootNode is null or YamlScalarNode { Style: ScalarStyle.Plain, Value: null or "" }) continue;
            yield return ConvertYamlNodeToJsonNode(document.RootNode, new(ReferenceEqualityComparer.Instance));
        }
    }

    public static string JsonToYaml(string json, bool quoteNecessaryStrings = false)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "null")
        {
            return string.Empty;
        }

        return Serialize(JsonNode.Parse(json), quoteNecessaryStrings);
    }

    public static List<string> SplitYamlDocuments(string multiDocYaml) =>
        ReadDocuments(multiDocYaml).OfType<JsonNode>().Select(node => Serialize(node)).ToList();

    public static string JoinYamlDocuments(IEnumerable<string> documents)
    {
        var sb = new StringBuilder();
        var first = true;
        foreach (var doc in documents)
        {
            if (string.IsNullOrWhiteSpace(doc))
            {
                continue;
            }

            if (!first)
            {
                sb.AppendLine("---");
            }

            first = false;
            sb.Append(doc.TrimEnd());
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static JsonNode? ConvertYamlNodeToJsonNode(YamlNode node, HashSet<YamlNode> ancestors)
    {
        if (ancestors.Count >= 64 || !ancestors.Add(node))
        {
            throw new YamlException(node.Start, node.End, "YAML alias cycle or nesting deeper than 64 nodes.");
        }

        var result = ConvertNode(node, ancestors);
        ancestors.Remove(node);
        return result;
    }

    private static JsonNode? ConvertNode(YamlNode node, HashSet<YamlNode> ancestors)
    {
        switch (node)
        {
            case YamlMappingNode mapping:
                var obj = new JsonObject();
                foreach (var entry in mapping.Children)
                {
                    var key = (entry.Key as YamlScalarNode)?.Value ?? throw new YamlException("Expected a scalar mapping key.");
                    obj[key] = ConvertYamlNodeToJsonNode(entry.Value, ancestors);
                }
                return obj;

            case YamlSequenceNode sequence:
                var arr = new JsonArray();
                foreach (var child in sequence.Children)
                {
                    arr.Add(ConvertYamlNodeToJsonNode(child, ancestors));
                }
                return arr;

            case YamlScalarNode scalar:
                return ConvertYamlScalar(scalar);

            default:
                return null;
        }
    }

    internal static JsonNode? ConvertYamlScalar(YamlScalarNode scalar)
    {
        var value = scalar.Value;
        if (value is null)
        {
            return null;
        }

        // Quoted or block scalars are always strings in YAML 1.2
        if (scalar.Style != ScalarStyle.Plain)
        {
            return JsonValue.Create(value);
        }

        // Explicit tags override plain scalar typing
        if (scalar.Tag == "tag:yaml.org,2002:str")
        {
            return JsonValue.Create(value);
        }

        if (value is "" or "~" or "null" or "Null" or "NULL")
        {
            return null;
        }

        if (value is "true" or "True" or "TRUE")
        {
            return JsonValue.Create(true);
        }

        if (value is "false" or "False" or "FALSE")
        {
            return JsonValue.Create(false);
        }

        if (value.ToLowerInvariant() is ".nan" or ".inf" or "+.inf" or "-.inf")
        {
            throw new YamlException(scalar.Start, scalar.End, $"Non-finite number '{value}' cannot be represented in JSON.");
        }

        var unsigned = value.AsSpan(value[0] is '+' or '-' ? 1 : 0);
        if (unsigned.Length > 2 && unsigned[0] == '0' && unsigned[1] is 'x' or 'o')
        {
            var radix = unsigned[1] == 'x' ? 16 : 8;
            decimal number = 0;
            foreach (var ch in unsigned[2..])
            {
                var digit = ch switch
                {
                    >= '0' and <= '9' => ch - '0',
                    >= 'a' and <= 'f' => ch - 'a' + 10,
                    >= 'A' and <= 'F' => ch - 'A' + 10,
                    _ => radix
                };
                if (digit >= radix || number > (decimal.MaxValue - digit) / radix) return JsonValue.Create(value);
                number = number * radix + digit;
            }
            if (value[0] == '-') number = -number;
            if (number is >= long.MinValue and <= long.MaxValue) return JsonValue.Create((long)number);
            return JsonValue.Create(number);
        }

        // Kubernetes/Go YAML (YAML 1.1) treats leading-zero octal literals such as 0644 / 0755 as base-8 integers.
        if (unsigned.Length >= 2 && unsigned[0] == '0' && IsOctalDigits(unsigned[1..]))
        {
            decimal octal = 0;
            foreach (var ch in unsigned[1..])
            {
                var digit = ch - '0';
                if (octal > (decimal.MaxValue - digit) / 8) return JsonValue.Create(value);
                octal = octal * 8 + digit;
            }

            if (value[0] == '-') octal = -octal;
            if (octal is >= long.MinValue and <= long.MaxValue) return JsonValue.Create((long)octal);
            return JsonValue.Create(octal);
        }

        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var longVal))
        {
            return JsonValue.Create(longVal);
        }

        if (ulong.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unsignedValue))
        {
            return JsonValue.Create(unsignedValue);
        }

        // Decimal.TryParse rounds instead of failing for scales beyond 28.
        if (decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var exact) &&
            HasDecimalPrecision(unsigned))
        {
            return JsonValue.Create(exact);
        }

        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var doubleVal) &&
            !double.IsNaN(doubleVal) && !double.IsInfinity(doubleVal))
        {
            return JsonValue.Create(doubleVal);
        }

        return JsonValue.Create(value);
    }

    private static bool HasDecimalPrecision(ReadOnlySpan<char> number)
    {
        var exponent = 0;
        var e = number.IndexOfAny('e', 'E');
        if (e >= 0)
        {
            if (!int.TryParse(number[(e + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out exponent)) return false;
            number = number[..e];
        }
        var point = number.IndexOf('.');
        var fractionalDigits = point < 0 ? 0 : number.Length - point - 1;
        var trailingZeros = number.Length - number.TrimEnd('0').Length;
        return (long)fractionalDigits - trailingZeros - exponent <= 28;
    }

    private static bool IsOctalDigits(ReadOnlySpan<char> span)
    {
        foreach (var ch in span)
        {
            if (ch is < '0' or > '7')
            {
                return false;
            }
        }

        return span.Length > 0;
    }

    public static object? ConvertJsonNodeToPlainObject(JsonNode? node, bool preserveNullEntries = false)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonObject obj:
                var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var kv in obj)
                {
                    if (kv.Value is not null || preserveNullEntries)
                    {
                        dict[kv.Key] = ConvertJsonNodeToPlainObject(kv.Value, preserveNullEntries);
                    }
                }
                return dict;
            case JsonArray arr:
                return arr.Select(item => ConvertJsonNodeToPlainObject(item, preserveNullEntries)).ToList();
            case JsonValue val:
                if (val.TryGetValue<bool>(out var b)) return b;
                if (val.TryGetValue<long>(out var l)) return l;
                if (val.TryGetValue<ulong>(out var ul)) return ul;
                if (val.TryGetValue<decimal>(out var dec) && decimal.Truncate(dec) != dec) return dec;
                if (val.TryGetValue<double>(out var d)) return d;
                if (val.TryGetValue<string>(out var s)) return s;
                return val.ToJsonString();
            default:
                return null;
        }
    }
}
