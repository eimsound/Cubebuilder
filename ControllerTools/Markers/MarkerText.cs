namespace ControllerTools.Markers;

/// <summary>
/// The single quote- and bracket-aware scanner shared by every marker text operation (splitting, delimiter search, unquoting).
/// </summary>
internal static class MarkerText
{
    /// <summary>
    /// If a quoted literal opens at <paramref name="index"/>, returns the index of its closing quote; otherwise -1.
    /// Go's marker scanner recognizes interpreted and raw strings. Apostrophes are bare text.
    /// </summary>
    public static int FindClosingQuote(string input, int index)
    {
        var quote = input[index];
        if (quote is not ('"' or '`'))
        {
            return -1;
        }

        for (var i = index + 1; i < input.Length; i++)
        {
            if (quote == '"' && input[i] == '\\')
            {
                i++;
            }
            else if (input[i] == quote)
            {
                return i;
            }
        }

        return -1;
    }

    public static int IndexOfUnquoted(string input, string delimiters, int start)
    {
        for (var i = start; i < input.Length; i++)
        {
            var close = FindClosingQuote(input, i);
            if (close >= 0) i = close;
            else if (delimiters.Contains(input[i])) return i;
        }
        return -1;
    }

    /// <summary>Finds the first <paramref name="target"/> outside quotes, braces, and brackets, or -1.</summary>
    public static int IndexOfTopLevel(string input, char target, int start = 0)
    {
        var braces = 0;
        var brackets = 0;
        for (var i = start; i < input.Length; i++)
        {
            var close = FindClosingQuote(input, i);
            if (close > 0)
            {
                i = close;
                continue;
            }

            var c = input[i];
            if (c == target && braces == 0 && brackets == 0)
            {
                return i;
            }

            if (c == '{') braces++;
            else if (c == '}' && braces > 0) braces--;
            else if (c == '[') brackets++;
            else if (c == ']' && brackets > 0) brackets--;
        }

        return -1;
    }

    public static List<string> SplitTopLevel(string input, char separator)
    {
        var parts = new List<string>();
        var start = 0;
        while (true)
        {
            var next = IndexOfTopLevel(input, separator, start);
            if (next < 0)
            {
                parts.Add(input[start..]);
                return parts;
            }

            parts.Add(input[start..next]);
            start = next + 1;
        }
    }

    /// <summary>True when the entire value is one quoted literal (not <c>"a";"b"</c>).</summary>
    public static bool IsSingleQuotedLiteral(string value) =>
        value.Length >= 2 && FindClosingQuote(value, 0) == value.Length - 1;
}
