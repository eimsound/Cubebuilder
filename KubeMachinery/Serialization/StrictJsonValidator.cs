using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using k8s.Models;
using KubeMachinery.Schema;

namespace KubeMachinery.Serialization;

/// <summary>
/// AOT-safe strict JSON validator using <see cref="Utf8JsonReader"/> and source-generated
/// <see cref="JsonTypeInfo"/> metadata to detect duplicate object keys and unknown (or wrong-case) fields.
/// </summary>
internal static class StrictJsonValidator
{
    public static List<string> Validate(
        ReadOnlySpan<byte> utf8Json,
        Type? targetType,
        bool checkDuplicateKeys = true,
        bool checkUnknownFields = true)
    {
        var errors = new List<string>();
        var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Disallow,
            AllowTrailingCommas = false
        });

        if (!reader.Read())
        {
            return errors;
        }

        var rootInfo = ResolveObjectTypeInfo(targetType);
        ValidateValue(ref reader, rootInfo, string.Empty, checkDuplicateKeys, checkUnknownFields, errors);
        return errors;
    }

    internal static JsonTypeInfo? ResolveObjectTypeInfo(Type? type)
    {
        if (type is null ||
            type == typeof(object) ||
            type == typeof(UnstructuredObject) ||
            typeof(JsonNode).IsAssignableFrom(type) ||
            type == typeof(JsonElement))
        {
            return null;
        }

        if (type == typeof(V1Status))
        {
            return StatusJsonContext.Default.StatusWire;
        }

        return KubeJsonSerializer.TryGetTypeInfo(type, out var info) ? info : null;
    }

    private static void ValidateValue(
        ref Utf8JsonReader reader,
        JsonTypeInfo? typeInfo,
        string path,
        bool checkDuplicateKeys,
        bool checkUnknownFields,
        List<string> errors)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
                ValidateObject(ref reader, typeInfo, path, checkDuplicateKeys, checkUnknownFields, errors);
                break;

            case JsonTokenType.StartArray:
                var elementInfo = typeInfo is { Kind: JsonTypeInfoKind.Enumerable, ElementType: not null }
                    ? ResolveObjectTypeInfo(typeInfo.ElementType)
                    : null;
                var index = 0;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    var itemPath = path.Length == 0 ? $"[{index}]" : $"{path}[{index}]";
                    ValidateValue(ref reader, elementInfo, itemPath, checkDuplicateKeys, checkUnknownFields, errors);
                    index++;
                }
                break;

            default:
                // Primitive token already consumed.
                break;
        }
    }

    private static void ValidateObject(
        ref Utf8JsonReader reader,
        JsonTypeInfo? typeInfo,
        string path,
        bool checkDuplicateKeys,
        bool checkUnknownFields,
        List<string> errors)
    {
        var seen = checkDuplicateKeys ? new HashSet<string>(StringComparer.Ordinal) : null;
        var isTypedObject = typeInfo is { Kind: JsonTypeInfoKind.Object };
        var isDictionary = typeInfo is { Kind: JsonTypeInfoKind.Dictionary };
        var dictionaryValueInfo = isDictionary && typeInfo!.ElementType is not null
            ? ResolveObjectTypeInfo(typeInfo.ElementType)
            : null;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            var propName = reader.GetString() ?? string.Empty;
            var propPath = path.Length == 0 ? propName : $"{path}.{propName}";

            if (seen is not null && !seen.Add(propName))
            {
                errors.Add($"duplicate field \"{propPath}\"");
            }

            JsonTypeInfo? childInfo = null;
            if (isTypedObject)
            {
                var prop = FindExactProperty(typeInfo!, propName);
                if (prop is null)
                {
                    if (checkUnknownFields)
                    {
                        errors.Add($"unknown field \"{propPath}\"");
                    }
                }
                else
                {
                    childInfo = ResolveObjectTypeInfo(prop.PropertyType);
                }
            }
            else if (isDictionary)
            {
                childInfo = dictionaryValueInfo;
            }

            if (!reader.Read())
            {
                break;
            }

            ValidateValue(ref reader, childInfo, propPath, checkDuplicateKeys, checkUnknownFields, errors);
        }
    }

    internal static JsonPropertyInfo? FindExactProperty(JsonTypeInfo typeInfo, string wireName)
    {
        var props = typeInfo.Properties;
        for (var i = 0; i < props.Count; i++)
        {
            if (string.Equals(props[i].Name, wireName, StringComparison.Ordinal))
            {
                return props[i];
            }
        }

        return null;
    }
}
