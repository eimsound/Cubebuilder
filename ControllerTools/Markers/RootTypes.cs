using Microsoft.CodeAnalysis;

namespace ControllerTools.Markers;

/// <summary>
/// The shared definition of a root API type, used identically for CRD manifests, DeepCopy, and serializer metadata.
/// </summary>
internal static class RootTypes
{
    /// <summary>
    /// A root type is a concrete, non-generic class marked <c>[KubebuilderObject(Root = true)]</c> or <c>[KubebuilderResource]</c>,
    /// or derived from <c>CustomResource</c>. An explicit <c>Root = false</c> always wins.
    /// </summary>
    public static bool IsRoot(INamedTypeSymbol type, TypeMarkerMetadata metadata, string? resolutionHint = null)
    {
        if (type.TypeKind != TypeKind.Class || type.IsAbstract || type.IsStatic || type.IsGenericType || metadata.Object?.Root == false)
        {
            return false;
        }

        return metadata.Object?.Root == true || metadata.Resource is not null || InheritsFromCustomResource(type, resolutionHint);
    }

    private static bool InheritsFromCustomResource(INamedTypeSymbol type, string? resolutionHint)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current is IErrorTypeSymbol || current.TypeKind == TypeKind.Error)
            {
                // When a non-API package (e.g. ControllerRuntime) is not restored yet, Roslyn places the first
                // unresolved interface in `: IReconciler` into BaseType because it cannot distinguish classes from interfaces.
                if (IsProbableInterfaceName(current.Name))
                {
                    continue;
                }

                UnresolvedTypes.ThrowIfUnresolved(current, type.ToDisplayString(), type, resolutionHint);
            }

            if (current.Name != "CustomResource")
            {
                continue;
            }

            // An unresolved base or type argument would otherwise silently demote the CRD to an ordinary class.
            UnresolvedTypes.ThrowIfUnresolved(current, type.ToDisplayString(), type, resolutionHint);
            if (current.ContainingNamespace?.ToDisplayString() == "KubeMachinery.Schema")
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsProbableInterfaceName(string name) =>
        name.Length >= 2 && name[0] == 'I' && char.IsUpper(name[1]);
}

/// <summary>
/// Reports API types that Roslyn could not resolve instead of generating output from partial information.
/// </summary>
internal static class UnresolvedTypes
{
    public static void ThrowIfUnresolved(ITypeSymbol type, string path, ISymbol declaration, string? resolutionHint)
    {
        if (TypeShapes.FindUnresolved(type) is { } unresolved)
        {
            throw new InvalidOperationException(
                $"{SourceLocations.Of(declaration)}: type '{unresolved.ToDisplayString()}' referenced by '{path}' could not be resolved. " +
                (resolutionHint ?? "Add the missing using directive or reference (references=<dll-or-dir>)."));
        }
    }

    /// <summary>Checks the whole base type chain of <paramref name="type"/>, including the type arguments of each base.</summary>
    public static void ThrowIfBaseUnresolved(INamedTypeSymbol type, string? resolutionHint)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            ThrowIfUnresolved(current, type.ToDisplayString(), type, resolutionHint);
        }
    }
}
