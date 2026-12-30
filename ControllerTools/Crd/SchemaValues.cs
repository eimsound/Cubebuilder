using System.Globalization;
using ControllerTools.Markers;

namespace ControllerTools.Crd;

/// <summary>
/// Checks marker literals (defaults, examples, enum values) against a schema and converts them to the matching JSON shape.
/// </summary>
internal static class SchemaValues
{
    /// <summary>
    /// Returns <paramref name="value"/> in the shape required by <paramref name="schema"/>, or throws when it does not match.
    /// A <see langword="null"/> literal is only accepted for nullable schemas.
    /// </summary>
    public static object? Coerce(object? value, Dictionary<string, object?> schema, SchemaSite site, string subject)
    {
        if (value is null)
        {
            return schema.GetValueOrDefault("nullable") is true
                ? null
                : throw site.Error($"{subject} is null, but the field is not nullable.");
        }

        var result = CoerceType(value, schema, site, subject);
        if (schema.GetValueOrDefault("enum") is List<object?> allowed && !allowed.Contains(result))
        {
            throw site.Error($"{subject} '{result}' is not one of the allowed values: {string.Join(", ", allowed)}.");
        }

        return result;
    }

    private static object? CoerceType(object value, Dictionary<string, object?> schema, SchemaSite site, string subject)
    {
        value = NormalizeScalar(value);
        if (schema.ContainsKey("x-kubernetes-int-or-string"))
        {
            return value is string or long ? value : throw Mismatch("an integer or string");
        }

        switch (schema.GetValueOrDefault("type") as string)
        {
            case "string":
                return value is string ? value : throw Mismatch("a string", $" Quote it: \"{Describe(value)}\".");
            case "boolean":
                return value is bool ? value : throw Mismatch("a boolean");
            case "number":
                return value is long or ulong or double ? value : throw Mismatch("a number");
            case "integer":
                return IsInteger(value, schema.GetValueOrDefault("format") as string) ? value : throw Mismatch("an integer");
            case "array":
                var items = schema.GetValueOrDefault("items") as Dictionary<string, object?> ?? [];
                return AsList(value)?.Select((item, i) => Coerce(item, items, site, $"{subject}[{i}]")).ToList()
                       ?? throw Mismatch("a list", " Use {\"a\",\"b\"} or [\"a\",\"b\"].");
            case "object":
                return AsMap(value) is { } map
                    ? CoerceObject(map, schema, site, subject)
                    : throw Mismatch("an object", " Use {key: value}.");
            default:
                return value;
        }

        InvalidOperationException Mismatch(string expected, string hint = "") =>
            site.Error($"{subject} '{Describe(value)}' does not match the schema type; expected {expected}.{hint}");
    }

    private static Dictionary<string, object?> CoerceObject(
        Dictionary<string, object?> map,
        Dictionary<string, object?> schema,
        SchemaSite site,
        string subject)
    {
        var properties = schema.GetValueOrDefault("properties") as Dictionary<string, object?>;
        var additional = schema.GetValueOrDefault("additionalProperties") as Dictionary<string, object?>;
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, item) in map)
        {
            if ((properties?.GetValueOrDefault(key) as Dictionary<string, object?> ?? additional) is { } itemSchema)
            {
                result[key] = Coerce(item, itemSchema, site, $"{subject}.{key}");
            }
            else if (schema.GetValueOrDefault("x-kubernetes-preserve-unknown-fields") is true)
            {
                result[key] = item;
            }
            else
            {
                throw site.Error($"{subject} sets unknown field '{key}'.");
            }
        }

        return result;
    }

    // Upstream also accepts the legacy `a;b` list form, and treats `{}` on an array as an empty list.
    private static List<object?>? AsList(object value) => value switch
    {
        List<object?> list => list,
        Dictionary<string, object?> { Count: 0 } => [],
        string text when text.StartsWith('[') || text.StartsWith('{') => TryParse(text) is { } parsed ? AsList(parsed) : null,
        string text when text.Contains(';') => MarkerText.SplitTopLevel(text, ';').Select(i => TryParse(i.Trim())).ToList(),
        _ => null
    };

    private static Dictionary<string, object?>? AsMap(object value) => value switch
    {
        Dictionary<string, object?> map => map,
        string text when text.StartsWith('{') => TryParse(text) as Dictionary<string, object?>,
        _ => null
    };

    private static object? TryParse(string text)
    {
        try
        {
            return MarkerValueParser.Parse(text);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static bool IsInteger(object value, string? format) => value switch
    {
        long number => format != "int32" || number is >= int.MinValue and <= int.MaxValue,
        ulong => format is null,
        _ => false
    };

    internal static object NormalizeScalar(object value) => value switch
    {
        char c => c.ToString(),
        sbyte or byte or short or ushort or int or uint => Convert.ToInt64(value, CultureInfo.InvariantCulture),
        ulong and <= long.MaxValue => Convert.ToInt64(value, CultureInfo.InvariantCulture),
        float f => NormalizeNumber(double.Parse(f.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)),
        double d => NormalizeNumber(d),
        _ => value
    };

    /// <summary>Represents integral values as <see cref="long"/> so that manifests show <c>1</c> instead of <c>1.0</c>.</summary>
    public static object NormalizeNumber(double value) =>
        double.IsInteger(value) && value is >= long.MinValue and < long.MaxValue ? (object)(long)value : value;

    private static string Describe(object value) => value switch
    {
        bool b => b ? "true" : "false",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        List<object?> => "<list>",
        Dictionary<string, object?> => "<object>",
        _ => value.ToString() ?? string.Empty
    };
}
