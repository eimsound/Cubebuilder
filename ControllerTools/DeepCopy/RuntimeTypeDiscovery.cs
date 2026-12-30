using ControllerTools.Loader;
using ControllerTools.Markers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ControllerTools.DeepCopy;

/// <summary>Discovers closed runtime types statically from the model type graph before emitting any directory in a project.</summary>
internal sealed class RuntimeTypeDiscovery(DeepCopyTypes types, JsonMetadata json)
{
    private readonly HashSet<ITypeSymbol> _runtimeValues = new(SymbolEqualityComparer.Default);
    private readonly HashSet<ITypeSymbol> _models = new(SymbolEqualityComparer.Default);
    private readonly Queue<ITypeSymbol> _pending = new();
    private bool _hasExtensionValues;

    public CopyExpressions Expressions { get; } = new(types, json);
    public HashSet<INamedTypeSymbol> DirectCopies { get; } = new(SymbolEqualityComparer.Default);
    public HashSet<ITypeSymbol> HelperTypes { get; } = new(SymbolEqualityComparer.Default);
    public HashSet<ITypeSymbol> JsonFallbackTypes { get; } = new(SymbolEqualityComparer.Default);

    public void Collect(LoadedCompilation unit, GenerationMode mode)
    {
        if (mode == GenerationMode.Full)
        {
            CollectGraph(metadataOnly: false);
            // Only wire sinks require STJ constructibility. Ignored state may
            // still need a generated copy, with no JSON representation at all.
            var wire = new RuntimeTypeDiscovery(types, json);
            wire.CollectGraph(metadataOnly: true);
            JsonFallbackTypes.UnionWith(wire.JsonFallbackTypes);
        }
        else
        {
            CollectGraph(metadataOnly: true);
        }

        CollectClosedCollectionTypesFromSyntax(unit, mode);
    }

    private void CollectGraph(bool metadataOnly)
    {
        foreach (var type in metadataOnly ? types.Roots : types.Eligible.Concat(types.Roots))
        {
            Enqueue(type);
        }

        while (_pending.Count > 0)
        {
            while (_pending.TryDequeue(out var type))
            {
                VisitModel(type, metadataOnly);
            }

            if (!metadataOnly)
            {
                types.IncludeRuntimeTypes(_runtimeValues);
                foreach (var candidate in types.Eligible)
                {
                    Enqueue(candidate);
                }
            }
        }

        if (!metadataOnly)
        {
            types.ComputeCopyIntoCoverage();
            foreach (var type in _models)
            {
                AddRecursive(type);
            }
        }
        else if (_hasExtensionValues)
        {
            JsonFallbackTypes.UnionWith(json.ExtensionCollections);
        }

        var expressions = Expressions;
        foreach (var value in _runtimeValues)
        {
            if (metadataOnly && value is IArrayTypeSymbol or INamedTypeSymbol { IsAbstract: false })
            {
                json.EnsureSerializable(value);
            }

            if (value is not IArrayTypeSymbol &&
                (value is not INamedTypeSymbol { SpecialType: SpecialType.None, IsTupleType: false } named ||
                 (!metadataOnly && JsonMetadata.IsFramework(named) && !named.IsGenericType)))
            {
                continue;
            }

            var register = json.CanRegister(value);
            if (register)
            {
                JsonFallbackTypes.Add(value);
            }

            if (!metadataOnly && value is INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct, IsAbstract: false } concrete &&
                !JsonMetadata.IsFramework(concrete) && !types.IsEligible(concrete) &&
                !HasIndependentObjectCopy(concrete))
            {
                if (CopyExpressions.HasPublicDeepCopy(concrete) || expressions.IsImmutable(concrete))
                {
                    DirectCopies.Add(concrete);
                    continue;
                }

                if (!register)
                {
                    json.EnsureSerializable(concrete);
                }

                if (!expressions.TryConstruct(concrete))
                {
                    json.EnsureLosslessFallback(concrete);
                }
            }
        }
    }

    private bool HasIndependentObjectCopy(INamedTypeSymbol concrete)
    {
        if (!DeepCopyTypes.ImplementsDeepCopyable(concrete)) return false;

        // A base can already declare IDeepCopyable before the generator adds
        // its virtual method. Subclasses inheriting that method still need an arm.
        foreach (var level in DeepCopyTypes.Bases(concrete).Prepend(concrete))
        {
            if (DeepCopyTypes.FindHandWritten(level, DeepCopyTypes.DeepCopyObject) is not null ||
                level.GetMembers().OfType<IMethodSymbol>().Any(m => m.ExplicitInterfaceImplementations.Any(i =>
                    i.Name == DeepCopyTypes.DeepCopyObject && DeepCopyTypes.ImplementsDeepCopyable(i.ContainingType))))
                return true;
            if (types.IsEligible(level)) return false;
        }
        return true;
    }

    private void IncludeRuntimeValue(ITypeSymbol value)
    {
        if (TypeShapes.ExceedsTypeArgumentDepth(value) || JsonMetadata.IsOpen(value) ||
            !json.IsAccessible(value) || !_runtimeValues.Add(value))
        {
            return;
        }

        Enqueue(value);
        foreach (var part in TypeShapes.TypeArgumentParts(value))
        {
            IncludeRuntimeValue(part);
        }
    }

    private void Enqueue(ITypeSymbol type)
    {
        if (type is not IErrorTypeSymbol and not ITypeParameterSymbol &&
            !TypeShapes.ExceedsTypeArgumentDepth(type) && _models.Add(type))
        {
            _pending.Enqueue(type);
        }
    }

    private void VisitModel(ITypeSymbol type, bool metadataOnly)
    {
        foreach (var part in TypeShapes.TypeArgumentParts(type))
        {
            Enqueue(part);
        }

        if (metadataOnly && TypeShapes.HasJsonConverter(type) && ContainsObject(type))
            _hasExtensionValues = true;

        if (type is not INamedTypeSymbol named || JsonMetadata.IsFramework(named) ||
            named.TypeKind is not (TypeKind.Class or TypeKind.Struct or TypeKind.Interface))
        {
            return;
        }

        if (!metadataOnly)
        {
            DeepCopyTypes.EnsureAotSafe(named);
        }

        foreach (var derived in TypeShapes.GetJsonDerivedTypes(named))
        {
            if (!metadataOnly && !types.IsEligible(derived))
            {
                json.EnsureDispatchAccessible(derived, named);
            }
            IncludeRuntimeValue(derived);
        }

        if (!metadataOnly)
        {
            foreach (var derived in types.Implementers(named))
            {
                IncludeRuntimeValue(derived);
            }

            if (types.IsEligible(named))
            {
                foreach (var argument in TypeShapes.TypeArgumentParts(named))
                {
                    IncludeRuntimeValue(argument);
                }
            }
        }

        if (!SymbolEqualityComparer.Default.Equals(named.ContainingAssembly, types.Assembly))
        {
            return;
        }

        foreach (var parent in DeepCopyTypes.Bases(named))
        {
            Enqueue(parent);
        }

        if (metadataOnly)
        {
            foreach (var member in SerializableMembers.Enumerate(named))
            {
                if (SerializableMembers.IsAlwaysIgnored(member.Symbol)) continue;
                if (SerializableMembers.HasJsonExtensionData(member.Symbol))
                    _hasExtensionValues = true;
                else if (TypeShapes.HasJsonConverter(member.Symbol))
                    _hasExtensionValues |= ContainsObject(member.Type);
                else
                    Enqueue(member.Type);
            }
        }
        else
        {
            foreach (var member in CopyMembers.ForDiscovery(named))
            {
                if (!SerializableMembers.HasJsonExtensionData(member.Symbol))
                {
                    Enqueue(member.Type);
                }
            }
        }
    }

    private static bool ContainsObject(ITypeSymbol type) =>
        type.SpecialType == SpecialType.System_Object || TypeShapes.TypeArgumentParts(type).Any(ContainsObject);

    private void AddRecursive(ITypeSymbol type)
    {
        if (TypeShapes.ExceedsTypeArgumentDepth(type))
        {
            return;
        }

        if (type is INamedTypeSymbol namedType)
        {
            type = namedType.TupleUnderlyingType ?? namedType;
        }

        var normalized = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        if (!RuntimeHelpers.IsUsableTypeArgument(normalized) || !HelperTypes.Add(normalized))
        {
            return;
        }

        foreach (var part in TypeShapes.TypeArgumentParts(normalized))
        {
            AddRecursive(part);
        }

        if (normalized is INamedTypeSymbol named)
        {
            foreach (var baseType in DeepCopyTypes.Bases(named))
            {
                AddRecursive(baseType);
            }

            // Only the constructed symbol exposes the substituted member types. DeepCopy
            // also copies [JsonIgnore] state, which is absent from serializer metadata.
            if (named.IsGenericType && types.IsEligible(named))
            {
                // Validate substituted arguments too, e.g. Outer<T> containing Box<List<T>>.
                foreach (var argument in TypeShapes.TypeArgumentParts(named))
                {
                    json.EnsureDispatchAccessible(argument, named);
                }

                foreach (var member in CopyMembers.ForDiscovery(named))
                {
                    // The same declaration may lead to several distinct closed substitutions.
                    // The visited set stops cycles and the type-argument bound stops unbounded growth.
                    AddRecursive(member.Type);
                }
            }

            if (named.SpecialType != SpecialType.System_String)
            {
                foreach (var iface in named.AllInterfaces)
                {
                    if (TypeShapes.IsSupportedFrameworkCollectionInterface(iface))
                    {
                        AddRecursive(iface);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Registers closed framework collection, dictionary, tuple, and array types referenced in the compilation
    /// (for example inside custom <c>JsonConverter</c> implementations) so runtime helpers preserve concrete types under Native AOT.
    /// </summary>
    private void CollectClosedCollectionTypesFromSyntax(LoadedCompilation unit, GenerationMode mode)
    {
        var seen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var tree in unit.Compilation.SyntaxTrees)
        {
            var model = unit.Compilation.GetSemanticModel(tree);
            foreach (var node in tree.GetRoot().DescendantNodes())
            {
                if (node is not (TypeSyntax or BaseObjectCreationExpressionSyntax or ArrayCreationExpressionSyntax
                        or ImplicitArrayCreationExpressionSyntax or CollectionExpressionSyntax))
                {
                    continue;
                }

                var info = model.GetTypeInfo(node);
                TryAddClosedSyntaxCollection(info.Type);
                TryAddClosedSyntaxCollection(info.ConvertedType);
            }
        }

        void TryAddClosedSyntaxCollection(ITypeSymbol? candidate)
        {
            if (candidate is null || !seen.Add(candidate) ||
                !RuntimeHelpers.IsUsableTypeArgument(candidate) || !json.IsAccessible(candidate))
            {
                return;
            }

            var collection = TypeShapes.TryGetSequenceElementType(candidate, out _) ||
                             TypeShapes.TryGetDictionaryTypes(candidate, out _, out _);
            if (!collection && candidate is not INamedTypeSymbol { IsTupleType: true }) return;
            if (!JsonMetadata.CanReferenceFromSyntax(candidate) || !UsesKnownOrExtensionLeaves(candidate)) return;

            if (mode == GenerationMode.Full) AddRecursive(candidate);
            if (collection && json.CanRegisterDiscoveredCollection(candidate)) JsonFallbackTypes.Add(candidate);
        }

        bool UsesKnownOrExtensionLeaves(ITypeSymbol symbol)
        {
            var unwrapped = TypeShapes.UnwrapNullable(symbol);
            if (unwrapped is IArrayTypeSymbol array)
            {
                return UsesKnownOrExtensionLeaves(array.ElementType);
            }

            if (unwrapped is not INamedTypeSymbol named)
            {
                return true;
            }

            if (named.IsTupleType || JsonMetadata.IsFramework(named))
            {
                return TypeShapes.TypeArgumentParts(named).All(UsesKnownOrExtensionLeaves);
            }

            return (named.TypeKind == TypeKind.Enum ||
                    TypeShapes.FullName(named) == "KubeMachinery.Schema.UnstructuredObject" ||
                    DeepCopyTypes.ImplementsDeepCopyable(named) ||
                    _models.Contains(named) ||
                    _models.Contains(named.OriginalDefinition)) &&
                   TypeShapes.TypeArgumentParts(named).All(UsesKnownOrExtensionLeaves);
        }
    }
}
