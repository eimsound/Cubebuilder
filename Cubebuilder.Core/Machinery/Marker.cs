using System.Text;

namespace Cubebuilder.Core.Machinery;

/// <summary>
/// Represents a machine-readable scaffold comment marker (e.g. <c>// +kubebuilder:scaffold:imports</c>).
/// </summary>
public readonly record struct Marker(string Prefix, string Comment, string Value, string CommentSuffix = "")
{
    public const string DefaultPrefix = "+kubebuilder:scaffold:";

    private static readonly Dictionary<string, (string Open, string Close)> CommentsByExtension =
        new(StringComparer.OrdinalIgnoreCase)
        {
            [".cs"] = ("//", ""),
            [".go"] = ("//", ""),
            [".json"] = ("//", ""),
            [".js"] = ("//", ""),
            [".ts"] = ("//", ""),
            [".yaml"] = ("#", ""),
            [".yml"] = ("#", ""),
            [".sh"] = ("#", ""),
            [".dockerfile"] = ("#", ""),
            [".slnx"] = ("<!--", "-->"),
            [".csproj"] = ("<!--", "-->"),
            [".xml"] = ("<!--", "-->"),
            [".props"] = ("<!--", "-->"),
            [".targets"] = ("<!--", "-->"),
            [".html"] = ("<!--", "-->"),
            [".md"] = ("<!--", "-->")
        };

    private static readonly Dictionary<string, (string Open, string Close)> CommentsByFileName =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["Makefile"] = ("#", ""),
            ["Dockerfile"] = ("#", "")
        };

    /// <summary>
    /// Creates a scaffold marker using the default <c>+kubebuilder:scaffold:</c> prefix for the given file path.
    /// </summary>
    public static Marker For(string path, string comment) =>
        WithPrefixFor(DefaultPrefix, path, comment);

    /// <summary>
    /// Creates a scaffold marker using a custom prefix for the given file path.
    /// </summary>
    public static Marker WithPrefixFor(string prefix, string path, string comment)
    {
        if (TryParseWithPrefixFor(prefix, path, comment, out var marker, out var error))
        {
            return marker;
        }

        throw new ArgumentException(error, IsValidPrefix(prefix) ? nameof(path) : nameof(prefix));
    }

    public static bool TryParseFor(string path, string comment, out Marker marker, out string? error) =>
        TryParseWithPrefixFor(DefaultPrefix, path, comment, out marker, out error);

    public static bool TryParseWithPrefixFor(
        string prefix,
        string path,
        string comment,
        out Marker marker,
        out string? error)
    {
        marker = default;
        if (!IsValidPrefix(prefix))
        {
            error = "Prefix must contain at least one letter or digit.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            error = "Path cannot be empty.";
            return false;
        }

        var normalizedPrefix = NormalizePrefix(prefix);
        var normalizedPath = path.Replace('\\', '/');
        var fileName = System.IO.Path.GetFileName(normalizedPath);

        if (CommentsByFileName.TryGetValue(fileName, out var byName))
        {
            marker = new Marker(normalizedPrefix, byName.Open, comment ?? string.Empty, byName.Close);
            error = null;
            return true;
        }

        // Handle Dockerfile.<variant> and Makefile.<variant>
        if (fileName.StartsWith("Dockerfile.", StringComparison.OrdinalIgnoreCase) ||
            fileName.StartsWith("Makefile.", StringComparison.OrdinalIgnoreCase))
        {
            marker = new Marker(normalizedPrefix, "#", comment ?? string.Empty, string.Empty);
            error = null;
            return true;
        }

        var ext = System.IO.Path.GetExtension(fileName);
        if (!string.IsNullOrEmpty(ext) && CommentsByExtension.TryGetValue(ext, out var byExt))
        {
            marker = new Marker(normalizedPrefix, byExt.Open, comment ?? string.Empty, byExt.Close);
            error = null;
            return true;
        }

        var supported = string.Join(", ",
            CommentsByExtension.Keys.Concat(CommentsByFileName.Keys).OrderBy(k => k, StringComparer.OrdinalIgnoreCase));

        error = string.IsNullOrEmpty(ext) || ext == "."
            ? $"Path '{path}' has no supported file name or extension. Supported: {supported}."
            : $"Path '{path}' has unsupported file extension '{ext}'. Supported: {supported}.";
        return false;
    }

    /// <summary>
    /// Checks whether a line from a source file matches this marker (ignoring surrounding whitespace).
    /// </summary>
    public bool EqualsLine(string? line)
    {
        if (string.IsNullOrEmpty(Comment) || string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        var trimmed = line.Trim();
        if (!trimmed.StartsWith(Comment, StringComparison.Ordinal))
        {
            return false;
        }

        var body = trimmed[Comment.Length..].Trim();
        if (!string.IsNullOrEmpty(CommentSuffix))
        {
            if (!body.EndsWith(CommentSuffix, StringComparison.Ordinal))
            {
                return false;
            }

            body = body[..^CommentSuffix.Length].Trim();
        }

        return string.Equals(body, Prefix + Value, StringComparison.Ordinal);
    }

    public override string ToString()
    {
        if (string.IsNullOrEmpty(Comment))
        {
            return string.Empty;
        }

        return string.IsNullOrEmpty(CommentSuffix)
            ? $"{Comment} {Prefix}{Value}"
            : $"{Comment} {Prefix}{Value} {CommentSuffix}";
    }

    private static bool IsValidPrefix(string prefix) => prefix is not null && prefix.Any(char.IsLetterOrDigit);

    private static string NormalizePrefix(string prefix)
    {
        var trimmed = (prefix ?? string.Empty).Trim();
        var sb = new StringBuilder();
        if (!trimmed.StartsWith('+'))
        {
            sb.Append('+');
        }

        sb.Append(trimmed);
        if (!trimmed.EndsWith(':'))
        {
            sb.Append(':');
        }

        return sb.ToString();
    }
}

/// <summary>
/// Maps scaffold <see cref="Marker"/> locations to ordered lists of code fragments to insert.
/// </summary>
public sealed class CodeFragmentsMap : Dictionary<Marker, List<string>>
{
    public CodeFragmentsMap()
    {
    }

    public CodeFragmentsMap(IDictionary<Marker, List<string>> dictionary)
        : base(dictionary)
    {
    }

    public void Add(Marker marker, string fragment)
    {
        ArgumentNullException.ThrowIfNull(fragment);
        if (!TryGetValue(marker, out var list))
        {
            list = [];
            this[marker] = list;
        }

        list.Add(fragment);
    }

    public void AddRange(Marker marker, IEnumerable<string> fragments)
    {
        ArgumentNullException.ThrowIfNull(fragments);
        if (!TryGetValue(marker, out var list))
        {
            list = [];
            this[marker] = list;
        }

        list.AddRange(fragments);
    }
}
