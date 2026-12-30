using System.Globalization;
using System.Text;

namespace ControllerTools.Markers;

/// <summary>
/// Represents a single parsed Kubebuilder / Kubernetes marker comment
/// (e.g. <c>+kubebuilder:rbac:groups=apps,resources=deployments,verbs=get;list;watch</c>
/// or <c>+kubebuilder:validation:Minimum=1</c>).
/// Typed accessors return <see langword="null"/> only when the value is absent; a malformed value throws with its source location.
/// </summary>
public sealed record ParsedMarker(
    string Name,
    string? PositionalValue,
    IReadOnlyDictionary<string, string> Arguments,
    string RawText,
    string? FilePath = null,
    int LineNumber = 0,
    int TriviaSpanStart = -1)
{
    public bool HasArguments => Arguments.Count > 0;

    /// <summary>Source position in <c>file:line</c> form.</summary>
    public string Location => SourceLocations.Format(FilePath, LineNumber);

    /// <summary>Creates the exception reported for an invalid marker, including the marker text and its source position.</summary>
    public InvalidOperationException Error(string message) =>
        new($"{Location}: marker '{RawText}' is invalid: {message}");

    public string? GetString(string key) =>
        Arguments.TryGetValue(key, out var value) ? value : null;

    public bool? GetBool(string key) =>
        Arguments.TryGetValue(key, out var raw) ? ParseBool(raw, $"argument '{key}'") : null;

    public bool? GetPositionalBool() =>
        PositionalValue is null ? null : ParseBool(PositionalValue, "value");

    public int? GetInt(string key) =>
        Arguments.TryGetValue(key, out var raw) ? ParseInt(raw, $"argument '{key}'") : null;

    public int? GetPositionalInt() =>
        PositionalValue is null ? null : ParseInt(PositionalValue, "value");

    public double? GetDouble(string key) =>
        Arguments.TryGetValue(key, out var raw) ? ParseDouble(raw, $"argument '{key}'") : null;

    public double? GetPositionalDouble() =>
        PositionalValue is null ? null : ParseDouble(PositionalValue, "value");

    public string? GetPositionalString() =>
        PositionalValue is null ? null : Unquote(PositionalValue);

    /// <summary>Parses the positional value as a literal (scalar, list, or map).</summary>
    public object? GetPositionalLiteral()
    {
        if (PositionalValue is null)
        {
            return null;
        }

        try
        {
            return MarkerValueParser.Parse(PositionalValue);
        }
        catch (FormatException ex)
        {
            throw Error(ex.Message);
        }
    }

    public List<string>? GetStringList(string key) =>
        Arguments.TryGetValue(key, out var raw) ? SplitSemicolonList(raw) : null;

    public List<string>? GetPositionalList() =>
        PositionalValue is null ? null : SplitSemicolonList(PositionalValue);

    private bool ParseBool(string raw, string subject) => raw.Trim() switch
    {
        "true" => true,
        "false" => false,
        _ => throw Error($"{subject} must be 'true' or 'false', got '{raw}'.")
    };

    private int ParseInt(string raw, string subject) =>
        int.TryParse(raw.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw Error($"{subject} must be an integer, got '{raw}'.");

    private double ParseDouble(string raw, string subject) =>
        double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value
            : throw Error($"{subject} must be a finite number, got '{raw}'.");

    // A missing group name denotes the core API group. CLI options instead
    // treat an empty list as zero entries.
    public static List<string> SplitSemicolonList(string raw) =>
        string.IsNullOrWhiteSpace(raw) ? [string.Empty] : ParseStringList(raw);

    public static List<string> ParseStringList(string raw)
    {
        var text = raw.Trim();
        var braced = text.StartsWith('{');
        if (braced)
        {
            if (!text.EndsWith('}')) throw new FormatException("Missing closing brace in list.");
            text = text[1..^1].Trim();
        }

        var values = new List<string>();
        var start = 0;
        while (start < text.Length)
        {
            var next = MarkerText.IndexOfUnquoted(text, braced ? "," : ";", start);
            var end = next < 0 ? text.Length : next;
            values.Add(ParseScalarString(text[start..end].Trim()));
            start = end + 1;
        }
        return values;
    }

    /// <summary>Parses a scalar, brace list, brace map, or JSON literal. Throws <see cref="FormatException"/> on malformed input.</summary>
    public static object? ParseLiteralValue(string raw) => MarkerValueParser.Parse(raw);

    // Brace lists are recognized only at the start of a slice argument.
    // Scalar strings end at an unquoted comma, semicolon or closing brace.
    public static IEnumerable<string> SplitArguments(string input, Func<string, bool> isList)
    {
        var start = 0;
        while (true)
        {
            var next = MarkerText.IndexOfUnquoted(input, "=,", start);
            if (next >= 0 && input[next] == '=')
            {
                var value = next + 1;
                while (value < input.Length && char.IsWhiteSpace(input[value])) value++;
                if (value < input.Length && input[value] == '{' && isList(input[start..next].Trim()))
                {
                    var end = MarkerText.IndexOfUnquoted(input, "}", value + 1);
                    if (end < 0) throw new FormatException("Missing closing brace in list.");
                    value = end + 1;
                }
                next = MarkerText.IndexOfUnquoted(input, ",", value);
            }

            if (next < 0)
            {
                yield return input[start..];
                yield break;
            }
            yield return input[start..next];
            start = next + 1;
        }
    }

    public static bool IsSingleQuotedLiteral(string value) => MarkerText.IsSingleQuotedLiteral(value);

    public static string ParseScalarString(string value)
    {
        if (MarkerText.IndexOfUnquoted(value, ",;}", 0) >= 0)
            throw new FormatException($"Unexpected delimiter in '{value}'.");
        return Unquote(value);
    }

    /// <summary>
    /// Validates any embedded double-quoted or backtick-quoted tokens inside an unquoted string value,
    /// matching upstream Go <c>text/scanner</c> (<c>pkg/markers/parse.go:418-433</c>).
    /// </summary>
    public static void ValidateEmbeddedQuotes(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c is not ('"' or '`'))
            {
                continue;
            }

            var close = MarkerText.FindClosingQuote(value, i);
            if (close < 0)
            {
                throw new FormatException($"Invalid quoted string '{value}'.");
            }

            if (c == '"')
            {
                _ = Unquote(value[i..(close + 1)]);
            }

            i = close;
        }
    }

    public static string Unquote(string value)
    {
        if (value.Length == 0) return value;
        if (value[0] is not ('"' or '`'))
        {
            ValidateEmbeddedQuotes(value);
            return value;
        }
        FormatException Invalid() => new($"Invalid quoted string '{value}'.");
        if (!IsSingleQuotedLiteral(value)) throw Invalid();
        var inner = value[1..^1];
        if (value[0] == '`') return inner.Replace("\r", "", StringComparison.Ordinal);

        // Go octal and hex escapes encode bytes. Decode adjacent byte escapes
        // together so a multi-byte UTF-8 scalar survives unquoting.
        var result = new StringBuilder(inner.Length);
        var bytes = new List<byte>();
        void Flush()
        {
            if (bytes.Count == 0) return;
            result.Append(Encoding.UTF8.GetString(bytes.ToArray()));
            bytes.Clear();
        }

        for (var i = 0; i < inner.Length; i++)
        {
            var c = inner[i];
            if (c == '\n') throw Invalid();
            if (c != '\\')
            {
                Flush();
                result.Append(c);
                continue;
            }
            if (++i >= inner.Length) throw Invalid();
            var code = inner[i];
            if (code is 'x' or 'u' or 'U' or >= '0' and <= '7')
            {
                var octal = code is >= '0' and <= '7';
                var count = code switch { 'x' => 2, 'u' => 4, 'U' => 8, _ => 3 };
                if (octal) i--;
                var scalar = 0;
                for (var digit = 0; digit < count; digit++)
                {
                    if (++i >= inner.Length) throw Invalid();
                    var number = inner[i] switch
                    {
                        >= '0' and <= '9' => inner[i] - '0',
                        >= 'a' and <= 'f' => inner[i] - 'a' + 10,
                        >= 'A' and <= 'F' => inner[i] - 'A' + 10,
                        _ => throw Invalid()
                    };
                    if (octal && number >= 8) throw Invalid();
                    scalar = scalar * (octal ? 8 : 16) + number;
                    if (scalar > 0x10ffff) throw Invalid();
                }
                if (octal || code == 'x')
                {
                    if (scalar > byte.MaxValue) throw Invalid();
                    bytes.Add((byte)scalar);
                    continue;
                }
                if (!Rune.IsValid(scalar)) throw Invalid();
                Flush();
                result.Append(char.ConvertFromUtf32(scalar));
                continue;
            }
            Flush();
            result.Append(code switch
            {
                'a' => '\a', 'b' => '\b', 'f' => '\f', 'n' => '\n',
                'r' => '\r', 't' => '\t', 'v' => '\v', '\\' => '\\',
                _ when code == value[0] => code,
                _ => throw Invalid()
            });
        }
        Flush();
        return result.ToString();
    }
}
