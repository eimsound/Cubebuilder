using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace ControllerTools.DeepCopy;

/// <summary>
/// Renders symbols as C# source text, escaping identifiers that are keywords.
/// </summary>
internal static class CSharpNames
{
    private static readonly SymbolDisplayFormat AnnotatedFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
            SymbolDisplayMiscellaneousOptions.UseSpecialTypes |
            SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers |
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    private static readonly SymbolDisplayFormat TypeOfFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
            SymbolDisplayMiscellaneousOptions.UseSpecialTypes |
            SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

    /// <summary>The fully qualified name, including nullable annotations.</summary>
    public static string Annotated(ITypeSymbol type) => Format(type, AnnotatedFormat);

    /// <summary>The fully qualified name without an outer nullable annotation, as needed for casts and object creation.</summary>
    public static string NonNullable(ITypeSymbol type) =>
        Annotated(type.WithNullableAnnotation(NullableAnnotation.NotAnnotated));

    /// <summary>The fully qualified name without any nullable annotations or tuple element names, as needed for <c>typeof</c>.</summary>
    public static string TypeOf(ITypeSymbol type) =>
        ContainsTuple(type) ? FormatWithoutTupleNames(type) : Format(type, TypeOfFormat);

    // Roslyn preserves dynamic inside arrays, tuples and constructed types. Render the CLR
    // type in every position so inferred constructor and helper calls stay statically bound.
    private static string Format(ITypeSymbol type, SymbolDisplayFormat format) =>
        string.Concat(type.ToDisplayParts(format).Select(part =>
            part.Symbol is IDynamicTypeSymbol ? "object" : part.ToString()));

    private static bool ContainsTuple(ITypeSymbol type) => type switch
    {
        IArrayTypeSymbol array => ContainsTuple(array.ElementType),
        INamedTypeSymbol named => named.IsTupleType ||
                                  (named.ContainingType is { } parent && ContainsTuple(parent)) ||
                                  named.TypeArguments.Any(ContainsTuple),
        _ => false
    };

    private static string FormatWithoutTupleNames(ITypeSymbol type)
    {
        if (!ContainsTuple(type))
        {
            return Format(type, TypeOfFormat);
        }

        if (type is IArrayTypeSymbol array)
        {
            var ranks = new List<string>();
            ITypeSymbol current = array;
            while (current is IArrayTypeSymbol currentArray)
            {
                ranks.Add(currentArray.Rank == 1 ? "[]" : $"[{new string(',', currentArray.Rank - 1)}]");
                current = currentArray.ElementType;
            }

            return FormatWithoutTupleNames(current) + string.Concat(ranks);
        }

        if (type is INamedTypeSymbol named)
        {
            named = named.TupleUnderlyingType ?? named;

            if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            {
                return $"{FormatWithoutTupleNames(named.TypeArguments[0])}?";
            }

            string prefix;
            if (named.ContainingType is { } parent)
            {
                prefix = $"{FormatWithoutTupleNames(parent)}.{Identifier(named.Name)}";
            }
            else
            {
                var ns = Namespace(named);
                prefix = ns.Length > 0 ? $"global::{ns}.{Identifier(named.Name)}" : $"global::{Identifier(named.Name)}";
            }

            return named.TypeArguments.Length == 0
                ? prefix
                : $"{prefix}<{string.Join(", ", named.TypeArguments.Select(FormatWithoutTupleNames))}>";
        }

        return Format(type, TypeOfFormat);
    }

    public static string Identifier(string name) => IsKeyword(name) ? "@" + name : name;

    public static bool IsKeyword(string name) =>
        SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(name) != SyntaxKind.None;

    /// <summary>The type name as written in its own declaration, e.g. <c>Box&lt;T&gt;</c>.</summary>
    public static string Declaration(INamedTypeSymbol type) =>
        type.TypeParameters.Length == 0
            ? Identifier(type.Name)
            : $"{Identifier(type.Name)}<{string.Join(", ", type.TypeParameters.Select(p => Identifier(p.Name)))}>";

    public static string PartialHeader(INamedTypeSymbol type)
    {
        var modifiers = type is { TypeKind: TypeKind.Struct, IsReadOnly: true } ? "readonly partial" : "partial";
        var keyword = (type.TypeKind, type.IsRecord) switch
        {
            (TypeKind.Struct, true) => "record struct",
            (TypeKind.Struct, false) => "struct",
            (TypeKind.Interface, _) => "interface",
            (_, true) => "record class",
            _ => "class"
        };
        return $"{modifiers} {keyword} {Declaration(type)}";
    }

    /// <summary>The escaped namespace, or an empty string for the global namespace.</summary>
    public static string Namespace(ITypeSymbol type) =>
        type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : string.Empty;
}
