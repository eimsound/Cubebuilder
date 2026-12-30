using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace KubeMachinery.StructuredMergeDiff;

/// <summary>A selector with immutable, canonical FieldsV1 wire identity.</summary>
public sealed record PathElement : IComparable<PathElement>
{
    public string Wire { get; }
    public string? FieldName => Wire[0] == 'f' ? Wire[2..] : null;
    private PathElement(string wire) => Wire = wire;

    public static PathElement Field(string name) => new("f:" + name);
    public static PathElement Index(long index) => new("i:" + index.ToString(CultureInfo.InvariantCulture));
    public static PathElement Value(JsonNode? value) => ParseJson("v:" + (value?.ToJsonString() ?? "null"));
    public static PathElement Key(JsonObject fields) => ParseJson("k:" + fields.ToJsonString());

    public static PathElement Parse(string wire)
    {
        if (wire.Length < 2 || wire[1] != ':') throw new FormatException($"Invalid selector '{wire}'.");
        return wire[0] switch
        {
            'f' => new(wire),
            'k' or 'v' => ParseJson(wire),
            'i' => Index(long.Parse(wire.AsSpan(2), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture)),
            _ => throw new FormatException($"Unknown selector '{wire}'.")
        };
    }

    private static PathElement ParseJson(string wire)
    {
        using var doc = JsonDocument.Parse(wire[2..]);
        var value = doc.RootElement;
        if (wire[0] == 'v') return new("v:" + Canonical(value));
        if (value.ValueKind == JsonValueKind.Null) return new("k:{}");
        if (value.ValueKind != JsonValueKind.Object) throw new JsonException("Expected key object.");
        return new("k:" + Canonical(value, keepDuplicateKeys: true));
    }

    // Go's JSON wire format emits Unicode (including supplementary characters)
    // literally. Escaping them in the nested selector changes its identity.
    internal static string Quote(string text)
    {
        var result = new StringBuilder(text.Length + 2).Append('"');
        foreach (char c in text)
        {
            switch (c)
            {
                case '"': result.Append("\\\""); break;
                case '\\': result.Append("\\\\"); break;
                case '\b': result.Append("\\b"); break;
                case '\f': result.Append("\\f"); break;
                case '\r': result.Append("\\r"); break;
                case '\n': result.Append("\\n"); break;
                case '\t': result.Append("\\t"); break;
                case < ' ': result.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture)); break;
                default: result.Append(c); break;
            }
        }
        return result.Append('"').ToString();
    }

    private static int CompareText(string? x, string? y)
    {
        if (x is null || y is null || Ascii.IsValid(x) && Ascii.IsValid(y)) return string.CompareOrdinal(x, y);
        return Encoding.UTF8.GetBytes(x).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(y));
    }

    private static string Canonical(JsonElement node, bool keepDuplicateKeys = false)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                IEnumerable<JsonProperty> fields = node.EnumerateObject();
                if (!keepDuplicateKeys) fields = fields.GroupBy(p => p.Name).Select(g => g.Last());
                return "{" + string.Join(",", fields.OrderBy(p => p.Name, Comparer<string>.Create(CompareText))
                    .Select(p => Quote(p.Name) + ":" + Canonical(p.Value))) + "}";
            case JsonValueKind.Array:
                return "[" + string.Join(",", node.EnumerateArray().Select(item => Canonical(item))) + "]";
            case JsonValueKind.String:
                return Quote(node.GetString()!);
            case JsonValueKind.Number:
                if (node.TryGetInt64(out long integer)) return integer.ToString(CultureInfo.InvariantCulture);
                double number = node.GetDouble();
                if (!double.IsFinite(number)) throw new JsonException("Non-finite number in selector.");
                string text = number.ToString("R", CultureInfo.InvariantCulture);
                int exponent = text.IndexOf('E');
                if (exponent < 0) return text;
                int power = int.Parse(text.AsSpan(exponent + 1), CultureInfo.InvariantCulture);
                if (power is < -6 or >= 21)
                    return text[..exponent] + "e" + power.ToString("+0;-0;0", CultureInfo.InvariantCulture);
                var digits = text[..exponent].TrimStart('-').Replace(".", "");
                string sign = number < 0 ? "-" : "";
                if (power < 0) return sign + "0." + new string('0', -power - 1) + digits;
                return sign + (digits.Length > power + 1 ? digits.Insert(power + 1, ".") : digits.PadRight(power + 1, '0'));
            default:
                return node.GetRawText();
        }
    }

    public int CompareTo(PathElement? other)
    {
        if (other is null) return 1;
        if (Wire == other.Wire) return 0;
        const string order = "fkvi";
        int kind = order.IndexOf(Wire[0]).CompareTo(order.IndexOf(other.Wire[0]));
        if (kind != 0) return kind;
        if (Wire[0] == 'f') return CompareText(Wire, other.Wire);
        using var left = JsonDocument.Parse(Wire[2..]);
        using var right = JsonDocument.Parse(other.Wire[2..]);
        return Compare(left.RootElement, right.RootElement);
    }

    private static int Compare(JsonElement left, JsonElement right)
    {
        static int Rank(JsonValueKind kind) => kind switch
        {
            JsonValueKind.Number => 0, JsonValueKind.String => 1, JsonValueKind.False => 2,
            JsonValueKind.True => 3, JsonValueKind.Array => 4, JsonValueKind.Object => 5, _ => 6
        };
        int rank = Rank(left.ValueKind).CompareTo(Rank(right.ValueKind));
        if (rank != 0) return rank;
        if (left.ValueKind == JsonValueKind.Number)
            return left.TryGetDecimal(out var a) && right.TryGetDecimal(out var b)
                ? a.CompareTo(b) : left.GetDouble().CompareTo(right.GetDouble());
        if (left.ValueKind == JsonValueKind.String) return CompareText(left.GetString(), right.GetString());
        if (left.ValueKind == JsonValueKind.Object)
        {
            var r = right.EnumerateObject();
            foreach (var item in left.EnumerateObject())
            {
                if (!r.MoveNext()) return 1;
                int result = CompareText(item.Name, r.Current.Name);
                if (result == 0) result = Compare(item.Value, r.Current.Value);
                if (result != 0) return result;
            }
            return r.MoveNext() ? -1 : 0;
        }
        if (left.ValueKind == JsonValueKind.Array)
        {
            for (var i = 0; i < Math.Min(left.GetArrayLength(), right.GetArrayLength()); i++)
            {
                int c = Compare(left[i], right[i]);
                if (c != 0) return c;
            }
            return left.GetArrayLength().CompareTo(right.GetArrayLength());
        }
        return 0;
    }

    private string DescribeKey()
    {
        using var doc = JsonDocument.Parse(Wire[2..]);
        return "[" + string.Join(",", doc.RootElement.EnumerateObject().Select(p => p.Name + "=" + Canonical(p.Value))) + "]";
    }

    public override string ToString() => Wire[0] switch
    {
        'f' => "." + FieldName,
        'k' => DescribeKey(),
        'v' => "[=" + Wire[2..] + "]",
        _ => "[" + Wire[2..] + "]"
    };
}

public sealed class FieldPath(params PathElement[] elements) : IReadOnlyList<PathElement>, IEquatable<FieldPath>
{
    private readonly PathElement[] parts = [.. elements];
    public static FieldPath Of(params string[] fields) => new(fields.Select(PathElement.Field).ToArray());
    public PathElement this[int index] => parts[index];
    public int Count => parts.Length;
    public FieldPath Append(PathElement element) => new([.. parts, element]);
    public IEnumerator<PathElement> GetEnumerator() => ((IEnumerable<PathElement>)parts).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public bool Equals(FieldPath? other) => other != null && parts.AsSpan().SequenceEqual(other.parts);
    public override bool Equals(object? obj) => Equals(obj as FieldPath);
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var part in parts) hash.Add(part);
        return hash.ToHashCode();
    }
    public override string ToString() => string.Concat(parts.AsEnumerable());
}
