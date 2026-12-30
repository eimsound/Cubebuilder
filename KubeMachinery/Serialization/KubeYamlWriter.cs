using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace KubeMachinery.Serialization;

internal sealed partial class KubeYamlWriter(IEmitter emitter, bool quoteNecessaryStrings)
{
    private int _depth;

    public static string Write(object? value, Type inputType, bool quoteNecessaryStrings)
    {
        if (value is null)
        {
            return string.Empty;
        }

        using var output = new StringWriter(CultureInfo.InvariantCulture);
        var emitter = new Emitter(output);
        emitter.Emit(new StreamStart());
        emitter.Emit(new DocumentStart());
        new KubeYamlWriter(emitter, quoteNecessaryStrings).WriteValue(value, inputType);
        emitter.Emit(new DocumentEnd(true));
        emitter.Emit(new StreamEnd());
        return output.ToString();
    }

    private void WriteValue(object? value, Type? inputType = null)
    {
        // Match the default JSON depth limit for graphs that bypass System.Text.Json.
        if (++_depth > 64)
        {
            throw new JsonException("The YAML object graph contains a cycle or exceeds the maximum depth of 64.");
        }

        switch (value)
        {
            case null:
                WriteScalar("null");
                break;
            case string text:
                WriteString(text);
                break;
            case bool flag:
                WriteScalar(flag ? "true" : "false");
                break;
            case double.NaN or float.NaN:
                WriteScalar(".nan");
                break;
            case double.PositiveInfinity or float.PositiveInfinity:
                WriteScalar(".inf");
                break;
            case double.NegativeInfinity or float.NegativeInfinity:
                WriteScalar("-.inf");
                break;
            case byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal:
                WriteScalar(Convert.ToString(value, CultureInfo.InvariantCulture)!);
                break;
            case JsonValue scalar:
                if (scalar.GetValueKind() == JsonValueKind.String)
                {
                    WriteString(scalar.TryGetValue<string>(out var s) ? s :
                        JsonSerializer.Deserialize(scalar.ToJsonString(), KubeJsonContext.Default.String)!);
                }
                else
                {
                    WriteScalar(scalar.ToJsonString());
                }
                break;
            case JsonObject obj:
                emitter.Emit(new MappingStart());
                foreach (var (key, item) in obj)
                {
                    WriteString(key, allowBlockLiteral: false);
                    WriteValue(item);
                }
                emitter.Emit(new MappingEnd());
                break;
            case byte[] bytes:
                WriteString(Convert.ToBase64String(bytes));
                break;
            case IEnumerable<KeyValuePair<string, object?>> dictionary:
                WriteMapping(dictionary);
                break;
            case IEnumerable<KeyValuePair<string, string>> dictionary:
                WriteMapping(dictionary);
                break;
            case IEnumerable<KeyValuePair<string, JsonNode?>> dictionary:
                WriteMapping(dictionary);
                break;
            case IDictionary dictionary:
                emitter.Emit(new MappingStart());
                foreach (DictionaryEntry entry in dictionary)
                {
                    WriteEntry(Convert.ToString(entry.Key, CultureInfo.InvariantCulture)!, entry.Value);
                }
                emitter.Emit(new MappingEnd());
                break;
            case IEnumerable items when KubeJsonSerializer.TryGetTypeInfo(items.GetType(), out var mapInfo) &&
                                        mapInfo.Kind == System.Text.Json.Serialization.Metadata.JsonTypeInfoKind.Dictionary:
                WriteValue(JsonSerializer.SerializeToNode(items, mapInfo));
                break;
            case IEnumerable items:
                emitter.Emit(new SequenceStart(null, null, true, SequenceStyle.Block));
                foreach (var item in items)
                {
                    WriteValue(item);
                }
                emitter.Emit(new SequenceEnd());
                break;
            default:
                var info = KubeJsonSerializer.GetTypeInfo(
                    inputType is null || inputType.IsInstanceOfType(value) ? value.GetType() : inputType);
                WriteValue(JsonSerializer.SerializeToNode(value, info));
                break;
        }

        _depth--;
    }

    private void WriteMapping<T>(IEnumerable<KeyValuePair<string, T>> entries)
    {
        emitter.Emit(new MappingStart());
        foreach (var (key, value) in entries)
        {
            WriteEntry(key, value);
        }
        emitter.Emit(new MappingEnd());
    }

    private void WriteEntry(string key, object? value)
    {
        if (value is null or JsonElement { ValueKind: JsonValueKind.Null })
        {
            return;
        }

        WriteString(key, allowBlockLiteral: false);
        WriteValue(value);
    }

    private void WriteString(string value, bool allowBlockLiteral = true)
    {
        ScalarStyle style;
        if (HasDisallowedControlOrSurrogateChars(value))
        {
            style = ScalarStyle.DoubleQuoted;
        }
        else if (value.Contains('\n'))
        {
            style = allowBlockLiteral && CanEmitLosslessLiteral(value)
                ? ScalarStyle.Literal
                : ScalarStyle.DoubleQuoted;
        }
        else if (NeedsQuotes(value))
        {
            style = quoteNecessaryStrings ? ScalarStyle.DoubleQuoted : ScalarStyle.SingleQuoted;
        }
        else
        {
            style = ScalarStyle.Plain;
        }

        WriteScalar(value, style);
    }

    private static bool HasDisallowedControlOrSurrogateChars(ReadOnlySpan<char> value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c != '\n' &&
                c is < ' ' or (>= '\x7f' and <= '\u009f') or '\u2028' or '\u2029' or '\ufeff' or '\ufffe' or '\uffff')
            {
                return true;
            }

            if (char.IsSurrogate(c))
            {
                if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    i++;
                    continue;
                }

                return true;
            }
        }

        return false;
    }

    private static bool CanEmitLosslessLiteral(ReadOnlySpan<char> value)
    {
        if (value is "\n" || value.EndsWith("\n\n", StringComparison.Ordinal))
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\n' && i > 0 && value[i - 1] != '\n' && char.IsWhiteSpace(value[i - 1]))
            {
                return false;
            }
        }

        if (value[^1] != '\n' && char.IsWhiteSpace(value[^1]))
        {
            return false;
        }

        return true;
    }

    private static bool NeedsQuotes(string value) =>
        value.Length == 0 || char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]) ||
        value.AsSpan().ContainsAny(":#{}[],&*!|>'\"%@`") ||
        value[0] is '-' or '?' || value == "..." || LooksTyped().IsMatch(value) ||
        value.ToLowerInvariant() is "y" or "n" or "true" or "false" or "yes" or "no" or "on" or "off" or "null" or "~"
            or ".nan" or ".inf" or "-.inf" or "+.inf" ||
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    [GeneratedRegex(@"\A(?:\d{4}-\d{2}-\d{2}|[+-]?0[xXoObB]|[+-]?\d[\d.]*_\d)")]
    private static partial Regex LooksTyped();

    private void WriteScalar(string text, ScalarStyle style = ScalarStyle.Plain) =>
        emitter.Emit(new Scalar(null, null, text, style, true, true));
}
