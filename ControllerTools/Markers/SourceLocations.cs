using Microsoft.CodeAnalysis;

namespace ControllerTools.Markers;

/// <summary>
/// Formats Roslyn and marker positions as <c>file:line</c> for diagnostics.
/// </summary>
internal static class SourceLocations
{
    public static string Format(string? filePath, int line)
    {
        var file = string.IsNullOrEmpty(filePath) ? "<source>" : filePath;
        return line > 0 ? $"{file}:{line}" : file;
    }

    public static string Of(Location location)
    {
        var span = location.GetLineSpan();
        return Format(span.Path, span.StartLinePosition.Line + 1);
    }

    public static string Of(SyntaxNode node) => Of(node.GetLocation());

    public static string Of(ISymbol symbol) =>
        symbol.Locations.FirstOrDefault(l => l.IsInSource) is { } location ? Of(location) : symbol.ToDisplayString();

    public static string Of(AttributeData attribute) =>
        attribute.ApplicationSyntaxReference is { } reference
            ? Of(Location.Create(reference.SyntaxTree, reference.Span))
            : attribute.AttributeClass?.Name ?? "<attribute>";
}
