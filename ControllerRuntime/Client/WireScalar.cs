using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ControllerRuntime.Client;

internal enum WireConversion { Validate, ClrSnapshot, ApplyCreate, ApplyUpdate }

internal enum WireKind
{
    Raw, Object, String, Bool, Bytes, Strings, IntOrString, Quantity, Time, MicroTime, Duration,
    Int8, Int16, Int32, Int64, Uint8, Uint16, Uint32, Uint64, Float32, Float64
}

internal static class WireScalar
{
    internal static bool IsValid(WireKind kind, JsonNode value)
    {
        if (kind == WireKind.Raw) return true;
        if (kind == WireKind.Strings)
            return value is JsonArray list && list.All(item => item is null || item.GetValueKind() == JsonValueKind.String);
        if (value is not JsonValue scalar) return false;
        var text = scalar.GetValueKind() == JsonValueKind.String ? scalar.GetValue<string>() : null;
        if (text is not null)
        {
            return kind switch
            {
                WireKind.String or WireKind.IntOrString => true,
                WireKind.Duration => IsDuration(text),
                _ => false
            };
        }
        if (kind == WireKind.Bool) return scalar.GetValueKind() is JsonValueKind.True or JsonValueKind.False;
        if (scalar.GetValueKind() != JsonValueKind.Number) return false;
        // Programmatically constructed JSON numbers can have a different
        // CLR width from the Go field. Check the actual JSON representation.
        var number = scalar.ToJsonString();
        const NumberStyles integer = NumberStyles.AllowLeadingSign;
        var culture = CultureInfo.InvariantCulture;
        return kind switch
        {
            WireKind.Int8 => sbyte.TryParse(number, integer, culture, out _),
            WireKind.Int16 => short.TryParse(number, integer, culture, out _),
            WireKind.Int32 or WireKind.IntOrString => int.TryParse(number, integer, culture, out _),
            WireKind.Int64 => long.TryParse(number, integer, culture, out _),
            WireKind.Uint8 => byte.TryParse(number, NumberStyles.None, culture, out _),
            WireKind.Uint16 => ushort.TryParse(number, NumberStyles.None, culture, out _),
            WireKind.Uint32 => uint.TryParse(number, NumberStyles.None, culture, out _),
            WireKind.Uint64 => ulong.TryParse(number, NumberStyles.None, culture, out _),
            WireKind.Float32 => float.TryParse(number, NumberStyles.Float, culture, out var f) && float.IsFinite(f),
            WireKind.Float64 => double.TryParse(number, NumberStyles.Float, culture, out var d) && double.IsFinite(d),
            _ => false
        };
    }

    internal static string CanonicalBytes(JsonNode value, string name)
    {
        if (value is JsonArray array)
        {
            var bytes = new byte[array.Count];
            for (var i = 0; i < array.Count; i++)
            {
                if (array[i] is not JsonValue item || item.GetValueKind() != JsonValueKind.Number ||
                    !byte.TryParse(item.ToJsonString(), NumberStyles.None, CultureInfo.InvariantCulture, out bytes[i]))
                    throw new JsonException($"Expected a byte for '{name}[{i}]'.");
            }
            return Convert.ToBase64String(bytes);
        }

        // Convert also skips spaces and tabs, whereas Go ignores only CR and LF.
        if (value is JsonValue scalar && scalar.TryGetValue<string>(out var text) &&
            !text.AsSpan().ContainsAny(' ', '\t'))
        {
            var bytes = new byte[text.Length / 4 * 3];
            if (Convert.TryFromBase64String(text, bytes, out var written))
                return Convert.ToBase64String(bytes, 0, written);
        }
        throw new JsonException($"Expected base64 or a byte array for '{name}'.");
    }

    internal static string CanonicalTime(JsonNode value, WireKind kind, WireConversion mode, string name)
    {
        if (value is not JsonValue scalar || !scalar.TryGetValue<string>(out var text) ||
            !ResourceJson.TryParseTimestamp(text, out var utc))
            throw new JsonException($"Expected {kind} for '{name}'.");

        // metav1.MicroTime.UnmarshalJSON uses the fixed RFC3339Micro layout.
        // CLR snapshots instead represent typed values with variable precision.
        if (kind == WireKind.MicroTime && mode != WireConversion.ClrSnapshot &&
            (text.Length < 27 || text[19] != '.' || text[26] is not ('Z' or '+' or '-')))
            throw new JsonException($"Expected MicroTime for '{name}'.");

        var format = kind == WireKind.MicroTime ? "yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'" : "yyyy-MM-dd'T'HH:mm:ss'Z'";
        return utc.ToString(format, CultureInfo.InvariantCulture);
    }

    // Go time.ParseDuration accepts a sequence of signed-as-a-whole
    // decimal components. Each component truncates fractional nanoseconds.
    private static bool IsDuration(ReadOnlySpan<char> text)
    {
        var negative = text.StartsWith("-");
        if (negative || text.StartsWith("+")) text = text[1..];
        if (text.IsEmpty || text is "0") return !text.IsEmpty;
        decimal remaining = negative ? 9223372036854775808m : long.MaxValue;
        while (!text.IsEmpty)
        {
            var end = 0;
            while (end < text.Length && char.IsAsciiDigit(text[end])) end++;
            if (end < text.Length && text[end] == '.')
            {
                end++;
                while (end < text.Length && char.IsAsciiDigit(text[end])) end++;
            }
            if (!decimal.TryParse(text[..end], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var magnitude))
                return false;
            text = text[end..];
            var length = 0;
            while (length < text.Length && !char.IsAsciiDigit(text[length]) && text[length] != '.') length++;
            var unit = text[..length] switch
            {
                "ns" => 1L, "us" or "µs" or "μs" => 1000L, "ms" => 1000000L,
                "s" => 1000000000L, "m" => 60000000000L, "h" => 3600000000000L,
                _ => 0L
            };
            if (unit == 0 || magnitude > 9223372036854775808m) return false;
            if (decimal.Truncate(magnitude) > 9223372036854775808m / unit) return false;
            remaining -= decimal.Truncate(magnitude * unit);
            if (remaining < 0) return false;
            text = text[length..];
        }
        return true;
    }
}
