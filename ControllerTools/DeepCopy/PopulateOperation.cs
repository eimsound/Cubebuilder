using ControllerTools.Markers;
using Microsoft.CodeAnalysis;

namespace ControllerTools.DeepCopy;

/// <summary>
/// How to refill an existing mutable collection instance.
/// </summary>
/// <param name="ElementType">The element type, or the value type of a dictionary.</param>
/// <param name="IsDictionary">Entries are assigned through the indexer.</param>
/// <param name="AddMethod">The method that appends one element.</param>
/// <param name="Reversed">Enumeration order is the opposite of insertion order (stacks).</param>
/// <param name="ReceiverType">The interface or framework base declaring the mutation contract.</param>
/// <param name="MayBeReadOnly">The declared type also admits read-only instances, which have to be skipped.</param>
internal sealed record PopulateOperation(
    ITypeSymbol ElementType,
    bool IsDictionary,
    string AddMethod,
    bool Reversed = false,
    ITypeSymbol? ReceiverType = null,
    bool MayBeReadOnly = false,
    ITypeSymbol? KeyType = null)
{
    /// <summary>The operation for a value of the given type, or <see langword="null"/> when it is not a mutable collection.</summary>
    public static PopulateOperation? For(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol named || type.IsValueType)
        {
            return null;
        }

        foreach (var level in DeepCopyTypes.Bases(named).Prepend(named))
        {
            if (ForFrameworkType(level) is { } operation)
            {
                // Bind enumeration and mutation to the known framework contract.
                // A derived type can hide any of these methods with "new".
                return SymbolEqualityComparer.Default.Equals(level, named)
                    ? operation : operation with { ReceiverType = level };
            }
        }

        // Read-only framework wrappers also implement these interfaces, but throw from the mutating members.
        var isKnownMutable = TypeShapes.FullName(named) is "System.Text.Json.Nodes.JsonObject" or "System.Text.Json.Nodes.JsonArray";
        if (named.TypeKind != TypeKind.Class || (IsFramework(named) && !isKnownMutable))
        {
            return null;
        }

        return named.AllInterfaces.Select(i => ForFrameworkType(i) is { } o ? o with { ReceiverType = i } : null)
            .OrderByDescending(o => o?.IsDictionary)
            .ThenByDescending(o => o?.ReceiverType is INamedTypeSymbol { IsGenericType: true })
            .FirstOrDefault(o => o is not null);
    }

    private static bool IsFramework(ITypeSymbol type) =>
        type.ContainingNamespace?.ToDisplayString() is { } ns && (ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal));

    private static PopulateOperation? ForFrameworkType(INamedTypeSymbol type)
    {
        switch (TypeShapes.FullName(type.OriginalDefinition))
        {
            case "System.Collections.IList":
            case "System.Collections.IDictionary":
                var indexer = type.GetMembers().OfType<IPropertySymbol>().Single(p => p.IsIndexer);
                var dictionary = indexer.Parameters[0].Type.SpecialType == SpecialType.System_Object;
                return new PopulateOperation(indexer.Type, dictionary, "Add", MayBeReadOnly: true,
                    KeyType: dictionary ? indexer.Parameters[0].Type : null);

            case "System.Collections.Generic.List<T>":
            case "System.Collections.Generic.HashSet<T>":
            case "System.Collections.Generic.SortedSet<T>":
            case "System.Collections.ObjectModel.Collection<T>":
            case "System.Collections.Concurrent.ConcurrentBag<T>":
                return new PopulateOperation(type.TypeArguments[0], false, "Add");

            case "System.Collections.Generic.IList<T>":
            case "System.Collections.Generic.ICollection<T>":
            case "System.Collections.Generic.ISet<T>":
                return new PopulateOperation(type.TypeArguments[0], false, "Add", MayBeReadOnly: true);

            case "System.Collections.Generic.Queue<T>":
            case "System.Collections.Concurrent.ConcurrentQueue<T>":
                return new PopulateOperation(type.TypeArguments[0], false, "Enqueue");

            case "System.Collections.Generic.Stack<T>":
            case "System.Collections.Concurrent.ConcurrentStack<T>":
                return new PopulateOperation(type.TypeArguments[0], false, "Push", Reversed: true);

            case "System.Collections.Generic.LinkedList<T>":
                return new PopulateOperation(type.TypeArguments[0], false, "AddLast");

            case "System.Collections.Generic.Dictionary<TKey, TValue>":
            case "System.Collections.Generic.SortedDictionary<TKey, TValue>":
            case "System.Collections.Generic.SortedList<TKey, TValue>":
            case "System.Collections.Concurrent.ConcurrentDictionary<TKey, TValue>":
                return new PopulateOperation(type.TypeArguments[1], true, string.Empty, KeyType: type.TypeArguments[0]);

            case "System.Collections.Generic.IDictionary<TKey, TValue>":
                return new PopulateOperation(type.TypeArguments[1], true, string.Empty, MayBeReadOnly: true, KeyType: type.TypeArguments[0]);

            default:
                return null;
        }
    }
}
