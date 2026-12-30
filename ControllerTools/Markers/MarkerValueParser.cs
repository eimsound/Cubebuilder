using System.Globalization;
using System.Text.Json;

namespace ControllerTools.Markers;

/// <summary>
/// Parses marker literals in upstream controller-tools syntax (<c>{"a","b"}</c>, <c>{replicas: 1}</c>, bare scalars)
/// and in JSON syntax (<c>["a"]</c>, <c>{"a": 1}</c>) into plain CLR values.
/// </summary>
internal sealed class MarkerValueParser
{
    private const int MaxDepth = 64;

    private readonly string _text;
    private int _position;

    private MarkerValueParser(string text) => _text = text;

    /// <summary>Parses the literal, throwing <see cref="FormatException"/> when braces, quotes, or separators are malformed.</summary>
    public static object? Parse(string raw)
    {
        var text = raw.Trim();
        if (text.Length == 0)
        {
            return string.Empty;
        }

        if (text[0] is not ('{' or '['))
        {
            return MarkerText.IsSingleQuotedLiteral(text) ? ParsedMarker.Unquote(text) : ParseBareScalar(text);
        }

        if (TryParseJson(text, out var json))
        {
            return json;
        }

        var parser = new MarkerValueParser(text);
        var value = parser.ParseValue(0);
        parser.SkipWhitespace();
        return parser._position == text.Length
            ? value
            : throw parser.Error($"unexpected '{text[parser._position]}' after the closing bracket");
    }

    /// <summary>Converts a JSON element into the plain CLR shape used by generated manifests.</summary>
    public static object? ConvertJson(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject()
            .ToDictionary(p => p.Name, p => ConvertJson(p.Value), StringComparer.Ordinal),
        JsonValueKind.Array => element.EnumerateArray().Select(ConvertJson).ToList(),
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.TryGetInt64(out var integer) ? (object)integer : element.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null
    };

    private static bool TryParseJson(string text, out object? value)
    {
        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { AllowDuplicateProperties = false });
            value = ConvertJson(document.RootElement);
            return true;
        }
        catch (JsonException)
        {
            value = null;
            return false;
        }
    }

    public static object? ParseBareScalar(string text)
    {
        switch (text)
        {
            case "null":
                return null;
            case "true":
                return true;
            case "false":
                return false;
        }

        if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
        {
            return integer;
        }

        const NumberStyles style = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent;
        return double.TryParse(text, style, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
            ? number
            : text;
    }

    private object? ParseValue(int depth)
    {
        if (depth > MaxDepth)
        {
            throw Error($"nesting exceeds {MaxDepth} levels");
        }

        SkipWhitespace();
        return Peek() switch
        {
            '{' => ParseBraces(depth),
            '[' => ParseList(']', depth),
            _ => ParseScalar(stopAtColon: false, out var text, out var quoted) && !quoted ? ParseBareScalar(text) : text
        };
    }

    // `{...}` is a map when its first element is followed by ':', and a list otherwise. `{}` is an empty map.
    private object ParseBraces(int depth)
    {
        var start = _position;
        _position++;
        SkipWhitespace();
        if (Peek() == '}')
        {
            _position++;
            return new Dictionary<string, object?>(StringComparer.Ordinal);
        }

        var isMap = Peek() is not ('{' or '[') && ParseScalar(stopAtColon: true, out _, out _) && Peek() == ':';
        _position = start;
        return isMap ? ParseMap(depth) : ParseList('}', depth);
    }

    private Dictionary<string, object?> ParseMap(int depth)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        _position++;
        while (true)
        {
            SkipWhitespace();
            ParseScalar(stopAtColon: true, out var key, out _);
            if (Peek() != ':')
            {
                throw Error($"expected ':' after key '{key}'");
            }

            _position++;
            if (!map.TryAdd(key, ParseValue(depth + 1)))
            {
                throw Error($"duplicate key '{key}'");
            }

            if (!ConsumeSeparator('}'))
            {
                return map;
            }
        }
    }

    private List<object?> ParseList(char close, int depth)
    {
        var list = new List<object?>();
        _position++;
        SkipWhitespace();
        if (Peek() == close)
        {
            _position++;
            return list;
        }

        while (true)
        {
            list.Add(ParseValue(depth + 1));
            if (!ConsumeSeparator(close))
            {
                return list;
            }
        }
    }

    /// <summary>Consumes ',' (true) or the closing bracket (false).</summary>
    private bool ConsumeSeparator(char close)
    {
        SkipWhitespace();
        var c = Peek();
        if (c == close)
        {
            _position++;
            return false;
        }

        if (c != ',')
        {
            throw Error($"expected ',' or '{close}'");
        }

        _position++;
        return true;
    }

    private bool ParseScalar(bool stopAtColon, out string text, out bool quoted)
    {
        SkipWhitespace();
        var start = _position;
        if (Peek() is '"' or '`')
        {
            var close = MarkerText.FindClosingQuote(_text, start);
            if (close < 0)
            {
                throw Error("unterminated quoted string");
            }

            _position = close + 1;
            text = ParsedMarker.Unquote(_text[start.._position]);
            quoted = true;
            SkipWhitespace();
            return true;
        }

        while (_position < _text.Length && _text[_position] is not (',' or ';' or '}' or ']') &&
               !(stopAtColon && _text[_position] == ':'))
        {
            _position++;
        }

        text = _text[start.._position].TrimEnd();
        quoted = false;
        return text.Length > 0 ? true : throw Error("expected a value");
    }

    private char Peek() => _position < _text.Length ? _text[_position] : '\0';

    private void SkipWhitespace()
    {
        while (_position < _text.Length && char.IsWhiteSpace(_text[_position]))
        {
            _position++;
        }
    }

    private FormatException Error(string message) =>
        new($"Invalid marker literal '{_text}': {message} at offset {_position}.");
}
