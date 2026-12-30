using Microsoft.CodeAnalysis;

namespace ControllerTools.Markers;

/// <summary>
/// Compares <see cref="ITypeSymbol"/>s including every nested generic type argument's exact
/// <see cref="NullableAnnotation"/> (<c>None</c>, <c>NotAnnotated</c>, <c>Annotated</c>).
/// </summary>
internal sealed class NullabilityAwareTypeComparer : IEqualityComparer<ITypeSymbol>
{
    public static readonly NullabilityAwareTypeComparer Instance = new();

    public bool Equals(ITypeSymbol? x, ITypeSymbol? y)
    {
        if (ReferenceEquals(x, y))
        {
            return true;
        }

        if (x is null || y is null || x.NullableAnnotation != y.NullableAnnotation)
        {
            return false;
        }

        if (!SymbolEqualityComparer.IncludeNullability.Equals(x, y))
        {
            return false;
        }

        if (x is IArrayTypeSymbol ax && y is IArrayTypeSymbol ay)
        {
            return ax.Rank == ay.Rank &&
                   ax.ElementNullableAnnotation == ay.ElementNullableAnnotation &&
                   Equals(ax.ElementType, ay.ElementType);
        }

        if (x is INamedTypeSymbol nx && y is INamedTypeSymbol ny)
        {
            if (!Equals(nx.ContainingType, ny.ContainingType) ||
                nx.TypeArguments.Length != ny.TypeArguments.Length)
            {
                return false;
            }

            for (var i = 0; i < nx.TypeArguments.Length; i++)
            {
                if (nx.TypeArgumentNullableAnnotations[i] != ny.TypeArgumentNullableAnnotations[i] ||
                    !Equals(nx.TypeArguments[i], ny.TypeArguments[i]))
                {
                    return false;
                }
            }
        }

        return true;
    }

    public int GetHashCode(ITypeSymbol obj)
    {
        var hash = new HashCode();
        AddHash(ref hash, obj);
        return hash.ToHashCode();
    }

    private static void AddHash(ref HashCode hash, ITypeSymbol type)
    {
        hash.Add(SymbolEqualityComparer.Default.GetHashCode(type.OriginalDefinition));
        hash.Add(type.NullableAnnotation);
        if (type is IArrayTypeSymbol array)
        {
            hash.Add(array.Rank);
            hash.Add(array.ElementNullableAnnotation);
            AddHash(ref hash, array.ElementType);
        }
        else if (type is INamedTypeSymbol named)
        {
            if (named.ContainingType is { } containing)
            {
                AddHash(ref hash, containing);
            }

            for (var i = 0; i < named.TypeArguments.Length; i++)
            {
                hash.Add(named.TypeArgumentNullableAnnotations[i]);
                AddHash(ref hash, named.TypeArguments[i]);
            }
        }
    }
}
