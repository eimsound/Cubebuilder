using ControllerTools.Markers;
using Microsoft.CodeAnalysis;

namespace ControllerTools.DeepCopy;

/// <summary>
/// Builds C# expressions that deep-copy a value of a given static type.
/// </summary>
internal sealed partial class CopyExpressions(DeepCopyTypes types, JsonMetadata json)
{
    private const string Linq = "global::System.Linq.Enumerable";
    private const string Generic = "global::System.Collections.Generic";
    private const string Immutable = "global::System.Collections.Immutable";
    private const string Json = "global::KubeMachinery.Serialization.KubeJsonSerializer";

    /// <summary>KubernetesClient types that <c>KubeDeepCopyHelper</c> copies without a JSON round trip.</summary>
    public static readonly IReadOnlyList<string> KubeDeepCopyHelperTypes =
    [
        "k8s.Models.V1ObjectMeta",
        "k8s.Models.V1Condition",
        "k8s.Models.V1OwnerReference",
        "k8s.Models.V1ManagedFieldsEntry",
        "k8s.Models.V1LabelSelector",
        "k8s.Models.V1LabelSelectorRequirement",
        "k8s.Models.V1LocalObjectReference",
        "k8s.Models.V1ObjectReference",
        "k8s.Models.V1TypedLocalObjectReference",
        "k8s.Models.V1TypedObjectReference",
        "k8s.Models.V1ResourceRequirements",
        "k8s.Models.Corev1ResourceClaim",
        "k8s.Models.V1EnvVar",
        "k8s.Models.V1EnvVarSource",
        "k8s.Models.V1ObjectFieldSelector",
        "k8s.Models.V1ResourceFieldSelector",
        "k8s.Models.V1ConfigMapKeySelector",
        "k8s.Models.V1SecretKeySelector",
        "k8s.Models.V1FileKeySelector",
        "k8s.Models.IntOrString",
        "k8s.Models.ResourceQuantity"
    ];

    /// <summary>Types that have to be registered with the serializer because generated code copies them through JSON.</summary>
    public HashSet<ITypeSymbol> JsonFallbackTypes { get; } = new(NullabilityAwareTypeComparer.Instance);

    /// <summary>Closed BCL collection interface type arguments that <c>__DeepCopyGeneric&lt;T&gt;</c> may encounter as compiler-generated wrappers.</summary>
    public HashSet<INamedTypeSymbol> InterfaceCollectionArguments { get; } = new(SymbolEqualityComparer.Default);

    /// <summary>Closed types (concrete collections, collection interfaces, and element types) that <c>__DeepCopyGeneric&lt;T&gt;</c> dispatches without JSON.</summary>
    public HashSet<ITypeSymbol> RuntimeCollectionTypes { get; } = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// Returns an expression that copies <paramref name="source"/>. The source is evaluated more than once, so it must be free of side effects.
    /// </summary>
    /// <param name="source">The C# expression to copy.</param>
    /// <param name="type">Its static type.</param>
    /// <param name="site">The member being copied, for diagnostics.</param>
    /// <param name="depth">Lambda nesting, used to keep parameter names unique.</param>
    public string Copy(string source, ITypeSymbol type, CopyMember site, int depth = 0)
    {
        if (IsImmutable(type))
        {
            return source;
        }

        if (TypeShapes.UnwrapNullable(type) is var inner && !ReferenceEquals(inner, type) && type.IsValueType)
        {
            var nullable = $"{CSharpNames.NonNullable(inner)}?";
            return $"({source}.HasValue ? ({nullable}){Copy($"{source}.Value", inner, site, depth)} : ({nullable})null)";
        }

        if (type.TypeKind == TypeKind.Dynamic)
        {
            throw InvalidCopyType(site, type, TypeShapes.GetUntypedReason(type)!);
        }

        if (type.TypeKind == TypeKind.TypeParameter)
        {
            return CopyByRuntimeType(source);
        }

        if (type.SpecialType == SpecialType.System_Object)
        {
            if ((depth > 0 && SerializableMembers.HasJsonExtensionData(site.Symbol)) ||
                TypeShapes.HasJsonConverter(site.Symbol) || TypeShapes.HasJsonConverter(site.Type))
            {
                return $"{RuntimeHelpers.ExtensionValueCopy}({source})";
            }

            throw InvalidCopyType(site, type, TypeShapes.GetUntypedReason(type)!);
        }

        if (TypeShapes.IsUntypedNonGenericCollection(type) &&
            !(depth == 0 && (TypeShapes.HasJsonConverter(site.Symbol) || TypeShapes.HasJsonConverter(type))))
        {
            throw InvalidCopyType(site, type, TypeShapes.GetUntypedReason(type)!);
        }

        if (type is IArrayTypeSymbol array)
        {
            return IfNotNull(source, CopyArray(source, array, site, depth));
        }

        var named = (INamedTypeSymbol)type;
        var fullName = TypeShapes.FullName(type);
        if (KubeDeepCopyHelperTypes.Contains(fullName))
        {
            return $"global::KubeMachinery.Meta.KubeDeepCopyHelper.DeepCopy({source})";
        }

        switch (fullName)
        {
            case "System.Text.Json.JsonElement":
                // A default JsonElement has no document and cannot be cloned.
                return $"({source}.ValueKind == global::System.Text.Json.JsonValueKind.Undefined ? {source} : {source}.Clone())";
            case "System.Text.Json.JsonDocument":
                return IfNotNull(source, $"global::System.Text.Json.JsonDocument.Parse({source}.RootElement.GetRawText())");
            case "System.Text.Json.Nodes.JsonNode" or "System.Text.Json.Nodes.JsonObject" or
                "System.Text.Json.Nodes.JsonArray" or "System.Text.Json.Nodes.JsonValue":
                return IfNotNull(source, $"({CSharpNames.NonNullable(type)}){source}.DeepClone()");
        }

        if (CopyTuple(source, named, site, depth) is { } tuple)
        {
            return tuple;
        }

        if (CopyCollection(source, named, site, depth) is { } collection)
        {
            return type.IsValueType ? collection : IfNotNull(source, collection);
        }

        return CopyObject(source, named, site);
    }

    /// <summary>Returns the statements that refill <paramref name="target"/> with copies of the elements of <paramref name="source"/>.</summary>
    public IEnumerable<string> Populate(string source, string target, PopulateOperation operation, CopyMember site)
    {
        if (site.Type is INamedTypeSymbol concrete && !JsonMetadata.IsFramework(concrete))
        {
            NativeAot.CheckCollectionCalls(concrete, types.Compilation, copying: true,
                seeded: !MemberInitializers.HasEmptyConstructorChain(concrete));
        }
        string Receiver(string value) => operation.ReceiverType is { } contract
            ? $"(({CSharpNames.NonNullable(contract)}){value})" : value;
        var receiver = Receiver(target);
        source = Receiver(source);
        var items = operation.Reversed
            ? $"{Linq}.Reverse<{CSharpNames.Annotated(operation.ElementType)}>({source})"
            : source;
        var entry = operation.KeyType?.SpecialType == SpecialType.System_Object &&
            TypeShapes.FullName(operation.ReceiverType ?? site.Type) == "System.Collections.IDictionary"
            ? "global::System.Collections.DictionaryEntry" : "var";
        yield return $"{receiver}.Clear();";
        yield return operation.IsDictionary
            ? $"foreach ({entry} kv0 in {items}) {receiver}[{Copy("kv0.Key", operation.KeyType!, site, 1)}] = {Copy("kv0.Value", operation.ElementType, site, 1)};"
            : $"foreach (var item0 in {items}) {receiver}.{operation.AddMethod}({Copy("item0", operation.ElementType, site, 1)});";
    }

    /// <summary>True when sharing a value of this type between copies is safe.</summary>
    public bool IsImmutable(ITypeSymbol type) =>
        IsImmutable(type, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default), typeParametersAreImmutable: false);

    private bool IsImmutable(ITypeSymbol type, HashSet<ITypeSymbol> visitedDefinitions, bool typeParametersAreImmutable)
    {
        var value = TypeShapes.UnwrapNullable(type);
        if (value.TypeKind == TypeKind.TypeParameter)
        {
            return typeParametersAreImmutable;
        }

        if (value.TypeKind is TypeKind.Enum or TypeKind.Delegate or TypeKind.Pointer or TypeKind.FunctionPointer)
        {
            return true;
        }

        switch (value.SpecialType)
        {
            case SpecialType.System_Object:
                return false;
            case >= SpecialType.System_Boolean and <= SpecialType.System_UIntPtr or SpecialType.System_DateTime:
                return true;
        }

        if (value is not INamedTypeSymbol named)
        {
            return false;
        }

        if (!named.IsValueType)
        {
            return TypeShapes.FullName(named) is "System.Uri" or "System.Version" or "System.Type";
        }

        if (types.IsEligible(named) || DeepCopyTypes.FindHandWritten(named, DeepCopyTypes.DeepCopy) is not null)
        {
            return false;
        }

        if (!EnumerateAllTypeArguments(named).All(arg => IsImmutable(arg, visitedDefinitions, typeParametersAreImmutable)))
        {
            return false;
        }

        if (CSharpNames.Namespace(named) is var ns && (ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal)))
        {
            var originalName = TypeShapes.FullName(named.OriginalDefinition);
            return originalName is not ("System.Text.Json.JsonElement"
                       or "System.Memory<T>"
                       or "System.ReadOnlyMemory<T>"
                       or "System.ArraySegment<T>"
                       or "System.Buffers.ReadOnlySequence<T>") &&
                   !named.Name.StartsWith("ImmutableArray", StringComparison.Ordinal);
        }

        var definition = named.OriginalDefinition;
        if (!visitedDefinitions.Add(definition))
        {
            return true;
        }

        return definition.GetMembers().All(m => m switch
        {
            IFieldSymbol { IsStatic: false } field => IsImmutable(field.Type, visitedDefinitions, typeParametersAreImmutable: true),
            IPropertySymbol { IsStatic: false, IsIndexer: false } property when definition.DeclaringSyntaxReferences.Length == 0 =>
                IsImmutable(property.Type, visitedDefinitions, typeParametersAreImmutable: true),
            _ => true
        });
    }

    private static IEnumerable<ITypeSymbol> EnumerateAllTypeArguments(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.ContainingType)
        {
            foreach (var argument in current.TypeArguments)
            {
                yield return argument;
            }
        }
    }

    private static string IfNotNull(string source, string copy) => $"({source} is null ? null! : {copy})";

    // The runtime type may be registered by nobody but the user, in which case the serializer reports it by name.
    private static string CopyByRuntimeType(string source) => $"{RuntimeHelpers.GenericCopy}({source})";

    private string CopyArray(string source, IArrayTypeSymbol array, CopyMember site, int depth)
    {
        var arrayType = CSharpNames.NonNullable(array);
        if (IsImmutable(array.ElementType))
        {
            return $"({arrayType}){source}.Clone()";
        }

        var element = CSharpNames.Annotated(array.ElementType);
        var copy = $"item{depth} => {Copy($"item{depth}", array.ElementType, site, depth + 1)}";
        var canBeCovariant = !array.ElementType.IsValueType && !array.ElementType.IsSealed;
        return array.Rank == 1 && !canBeCovariant
            ? $"global::System.Array.ConvertAll<{element}, {element}>({source}, {copy})"
            : $"{RuntimeHelpers.ArrayCopy}<{arrayType}, {element}>({source}, {copy})";
    }

    private string? CopyTuple(string source, INamedTypeSymbol type, CopyMember site, int depth)
    {
        if (type.IsTupleType)
        {
            return $"({string.Join(", ", type.TupleElements.Select(e => Copy($"{source}.{CSharpNames.Identifier(e.Name)}", e.Type, site, depth)))})";
        }

        return TypeShapes.FullName(type.OriginalDefinition) == "System.Collections.Generic.KeyValuePair<TKey, TValue>"
            ? $"new {CSharpNames.NonNullable(type)}({Copy($"{source}.Key", type.TypeArguments[0], site, depth)}, " +
              $"{Copy($"{source}.Value", type.TypeArguments[1], site, depth)})"
            : null;
    }

    private string? CopyCollection(string source, INamedTypeSymbol type, CopyMember site, int depth)
    {
        var definition = TypeShapes.FullName(type.OriginalDefinition);
        return type.TypeArguments.Length switch
        {
            1 => CopySequence(source, definition, type.TypeArguments[0], site, depth),
            2 => CopyDictionary(source, definition, type.TypeArguments[0], type.TypeArguments[1], site, depth),
            _ => null
        };
    }

    private string? CopySequence(string source, string definition, ITypeSymbol elementType, CopyMember site, int depth)
    {
        var t = CSharpNames.Annotated(elementType);
        var items = IsImmutable(elementType)
            ? source
            : $"{Linq}.Select<{t}, {t}>({source}, item{depth} => {Copy($"item{depth}", elementType, site, depth + 1)})";

        // Stacks enumerate from the top, but are built from the bottom.
        var reversed = $"{Linq}.Reverse<{t}>({items})";

        switch (definition)
        {
            case "System.Memory<T>":
                return IsImmutable(elementType)
                    ? $"new global::System.Memory<{t}>({source}.ToArray())"
                    : $"new global::System.Memory<{t}>(global::System.Array.ConvertAll<{t}, {t}>({source}.ToArray(), item{depth} => {Copy($"item{depth}", elementType, site, depth + 1)}))";
            case "System.ReadOnlyMemory<T>":
                return IsImmutable(elementType)
                    ? $"new global::System.ReadOnlyMemory<{t}>({source}.ToArray())"
                    : $"new global::System.ReadOnlyMemory<{t}>(global::System.Array.ConvertAll<{t}, {t}>({source}.ToArray(), item{depth} => {Copy($"item{depth}", elementType, site, depth + 1)}))";
            case "System.ArraySegment<T>":
                var copiedSegmentArray = IsImmutable(elementType)
                    ? $"{source}.ToArray()"
                    : $"global::System.Array.ConvertAll<{t}, {t}>({source}.ToArray(), item{depth} => {Copy($"item{depth}", elementType, site, depth + 1)})";
                return $"({source}.Array is null ? default(global::System.ArraySegment<{t}>) : new global::System.ArraySegment<{t}>({copiedSegmentArray}))";
            case "System.Collections.Generic.List<T>":
            case "System.Collections.Generic.IList<T>":
            case "System.Collections.Generic.ICollection<T>":
            case "System.Collections.Generic.IEnumerable<T>":
            case "System.Collections.Generic.IReadOnlyList<T>":
            case "System.Collections.Generic.IReadOnlyCollection<T>":
                return $"new {Generic}.List<{t}>({items})";
            case "System.Collections.Generic.HashSet<T>":
                return $"new {Generic}.HashSet<{t}>({items}, {source}.Comparer)";
            case "System.Collections.Generic.ISet<T>":
            case "System.Collections.Generic.IReadOnlySet<T>":
                return $"new {Generic}.HashSet<{t}>({items}, ({source} as {Generic}.HashSet<{t}>)?.Comparer)";
            case "System.Collections.Generic.SortedSet<T>":
                return $"new {Generic}.SortedSet<{t}>({items}, {source}.Comparer)";
            case "System.Collections.Generic.Queue<T>":
                return $"new {Generic}.Queue<{t}>({items})";
            case "System.Collections.Generic.LinkedList<T>":
                return $"new {Generic}.LinkedList<{t}>({items})";
            case "System.Collections.Generic.Stack<T>":
                return $"new {Generic}.Stack<{t}>({reversed})";
            case "System.Collections.ObjectModel.Collection<T>":
            case "System.Collections.ObjectModel.ReadOnlyCollection<T>":
            case "System.Collections.ObjectModel.ObservableCollection<T>":
                var name = definition[..definition.IndexOf('<')];
                return $"new global::{name}<{t}>(new {Generic}.List<{t}>({items}))";
            case "System.Collections.ObjectModel.ReadOnlySet<T>":
                return $"new global::System.Collections.ObjectModel.ReadOnlySet<{t}>(new {Generic}.HashSet<{t}>({items}))";
            case "System.Collections.Concurrent.ConcurrentQueue<T>":
                return $"new global::System.Collections.Concurrent.ConcurrentQueue<{t}>({items})";
            case "System.Collections.Concurrent.ConcurrentStack<T>":
                return $"new global::System.Collections.Concurrent.ConcurrentStack<{t}>({reversed})";
            case "System.Collections.Concurrent.ConcurrentBag<T>":
                return $"new global::System.Collections.Concurrent.ConcurrentBag<{t}>({items})";
        }

        // Immutable collections of immutable elements can be shared.
        var isImmutable = IsImmutable(elementType);
        switch (definition)
        {
            case "System.Collections.Immutable.ImmutableArray<T>":
                return isImmutable
                    ? source
                    : $"({source}.IsDefault ? {source} : {Immutable}.ImmutableArray.CreateRange<{t}>({items}))";
            case "System.Collections.Immutable.ImmutableList<T>":
            case "System.Collections.Immutable.IImmutableList<T>":
                return isImmutable ? source : $"{Immutable}.ImmutableList.CreateRange<{t}>({items})";
            case "System.Collections.Immutable.ImmutableQueue<T>":
            case "System.Collections.Immutable.IImmutableQueue<T>":
                return isImmutable ? source : $"{Immutable}.ImmutableQueue.CreateRange<{t}>({items})";
            case "System.Collections.Immutable.ImmutableStack<T>":
            case "System.Collections.Immutable.IImmutableStack<T>":
                return isImmutable ? source : $"{Immutable}.ImmutableStack.CreateRange<{t}>({reversed})";
            case "System.Collections.Immutable.ImmutableHashSet<T>":
                return isImmutable ? source : $"{Immutable}.ImmutableHashSet.CreateRange<{t}>({source}.KeyComparer, {items})";
            case "System.Collections.Immutable.IImmutableSet<T>":
                return isImmutable ? source : $"{Immutable}.ImmutableHashSet.CreateRange<{t}>({items})";
            case "System.Collections.Immutable.ImmutableSortedSet<T>":
                return isImmutable ? source : $"{Immutable}.ImmutableSortedSet.CreateRange<{t}>({source}.KeyComparer, {items})";
            default:
                return null;
        }
    }

    private string? CopyDictionary(
        string source,
        string definition,
        ITypeSymbol keyType,
        ITypeSymbol valueType,
        CopyMember site,
        int depth)
    {
        var kv = $"{CSharpNames.Annotated(keyType)}, {CSharpNames.Annotated(valueType)}";
        var pair = $"{Generic}.KeyValuePair<{kv}>";
        var isImmutable = IsImmutable(keyType) && IsImmutable(valueType);
        var items = isImmutable
            ? source
            : $"{Linq}.Select<{pair}, {pair}>({source}, kv{depth} => new {pair}(" +
              $"{Copy($"kv{depth}.Key", keyType, site, depth + 1)}, {Copy($"kv{depth}.Value", valueType, site, depth + 1)}))";

        switch (definition)
        {
            case "System.Collections.Generic.Dictionary<TKey, TValue>":
                return $"new {Generic}.Dictionary<{kv}>({items}, {source}.Comparer)";
            case "System.Collections.Generic.IDictionary<TKey, TValue>":
            case "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>":
                return $"new {Generic}.Dictionary<{kv}>({items}, ({source} as {Generic}.Dictionary<{kv}>)?.Comparer)";
            case "System.Collections.Generic.SortedDictionary<TKey, TValue>":
                return $"new {Generic}.SortedDictionary<{kv}>(new {Generic}.Dictionary<{kv}>({items}), {source}.Comparer)";
            case "System.Collections.Generic.SortedList<TKey, TValue>":
                return $"new {Generic}.SortedList<{kv}>(new {Generic}.Dictionary<{kv}>({items}), {source}.Comparer)";
            case "System.Collections.Concurrent.ConcurrentDictionary<TKey, TValue>":
                return $"new global::System.Collections.Concurrent.ConcurrentDictionary<{kv}>({items}, {source}.Comparer)";
            case "System.Collections.ObjectModel.ReadOnlyDictionary<TKey, TValue>":
                return $"new global::System.Collections.ObjectModel.ReadOnlyDictionary<{kv}>(new {Generic}.Dictionary<{kv}>({items}))";
            case "System.Collections.Immutable.ImmutableDictionary<TKey, TValue>":
                return isImmutable
                    ? source
                    : $"{Immutable}.ImmutableDictionary.CreateRange<{kv}>({source}.KeyComparer, {source}.ValueComparer, {items})";
            case "System.Collections.Immutable.IImmutableDictionary<TKey, TValue>":
                return isImmutable ? source : $"{Immutable}.ImmutableDictionary.CreateRange<{kv}>({items})";
            case "System.Collections.Immutable.ImmutableSortedDictionary<TKey, TValue>":
                return isImmutable
                    ? source
                    : $"{Immutable}.ImmutableSortedDictionary.CreateRange<{kv}>({source}.KeyComparer, {source}.ValueComparer, {items})";
            default:
                return null;
        }
    }

    // A non-partial subclass inherits the base implementation. Use the same exact
    // construction and handwritten arms as erased values before the JSON fallback.
    public string CopyDerived(INamedTypeSymbol type)
    {
        var fallback = $"{Json}.Deserialize({Json}.Serialize(this, ((object)this).GetType()), ((object)this).GetType())!";
        return types.Implementers(type).Any(t => !types.IsEligible(t)) ||
               TypeShapes.GetJsonDerivedTypes(type).Any(t => !types.IsEligible(t))
            ? $"{RuntimeHelpers.ExactCopy}(this, out var derivedCopy) ? derivedCopy : {fallback}"
            : fallback;
    }

    private string CopyObject(string source, INamedTypeSymbol type, CopyMember site)
    {
        if (types.IsEligible(type))
        {
            RegisterTypeArguments(type);
        }

        var name = CSharpNames.NonNullable(type);
        if (type.IsValueType)
        {
            if (types.IsEligible(type) || HasPublicDeepCopy(type))
            {
                return $"{source}.DeepCopy()";
            }

            if (!TryConstruct(type))
            {
                RequireJson(type, site);
            }
            return CopyByRuntimeType(source);
        }

        // A generated DeepCopy already dispatches derived instances. Keep private nested
        // types inside the declaring class instead of routing them through a top-level helper.
        if (type.DeclaredAccessibility == Accessibility.Private && types.IsEligible(type) &&
            DeepCopyTypes.FindHandWritten(type, DeepCopyTypes.DeepCopy) is null && !type.IsAbstract)
        {
            return $"{source}?.DeepCopy()!";
        }

        // An unsealed type may hold a derived instance, which only the virtual method copies completely.
        var isDeepCopyable = types.IsEligible(type) || DeepCopyTypes.ImplementsDeepCopyable(type);
        if (isDeepCopyable && !type.IsSealed)
        {
            return IfNotNull(source, $"({name})((global::KubeMachinery.Schema.IDeepCopyable){source}).DeepCopyObject()");
        }

        if (types.IsEligible(type) || HasPublicDeepCopy(type))
        {
            return IfNotNull(source, $"{source}.DeepCopy()");
        }

        if (isDeepCopyable)
        {
            return IfNotNull(source, $"({name})((global::KubeMachinery.Schema.IDeepCopyable){source}).DeepCopyObject()");
        }

        var implementers = types.Implementers(type).ToList();
        foreach (var implementer in implementers.Where(json.CanRegister))
        {
            JsonFallbackTypes.Add(implementer);
        }

        if (type.TypeKind == TypeKind.Interface || type.IsAbstract)
        {
            if (!TypeShapes.HasJsonConverter(site.Symbol) &&
                !TypeShapes.HasJsonConverter(type) &&
                TypeShapes.ValidatePolymorphicContract(type) is not null)
            {
                throw InvalidCopyType(
                    site,
                    type,
                    $"unannotated {(type.TypeKind == TypeKind.Interface ? "interface" : "abstract type")} '{type.ToDisplayString()}' " +
                    "cannot be deep-copied safely; implement KubeMachinery.Schema.IDeepCopyable, annotate with [JsonPolymorphic] " +
                    "and [JsonDerivedType], use an explicit concrete type, or write a custom DeepCopy() method");
            }

            json.EnsureDispatchAccessible(type, site.Symbol);
            return CopyByRuntimeType(source);
        }

        if (TryConstruct(type, site))
        {
            return CopyByRuntimeType(source);
        }

        RequireJson(type, site);
        return implementers.Count > 0
            ? CopyByRuntimeType(source)
            : IfNotNull(source, $"({Json}.Deserialize<{name}>({Json}.Serialize({source})) ?? null!)");
    }

    /// <summary>
    /// Validates that <paramref name="member"/>'s static type can be deep-copied deterministically without symbolic flow analysis.
    /// </summary>
    public void ValidateMemberType(CopyMember member) =>
        ValidateCopyableType(member.Type, member, depth: 0, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default));

    private void ValidateCopyableType(ITypeSymbol type, CopyMember site, int depth, HashSet<ITypeSymbol> visited)
    {
        var unwrapped = TypeShapes.UnwrapNullable(type);
        if (unwrapped.TypeKind == TypeKind.TypeParameter || IsImmutable(unwrapped))
        {
            return;
        }

        if (depth == 0 && SerializableMembers.HasJsonExtensionData(site.Symbol))
        {
            if (!TypeShapes.IsValidExtensionDataType(unwrapped))
            {
                throw InvalidCopyType(
                    site,
                    unwrapped,
                    "invalid [JsonExtensionData] member type; use JsonObject, IDictionary<string, JsonElement>, " +
                    "IDictionary<string, object?>, or a concrete dictionary with a public parameterless constructor");
            }

            return;
        }

        if ((depth == 0 && TypeShapes.HasJsonConverter(site.Symbol)) || TypeShapes.HasJsonConverter(unwrapped))
        {
            if (unwrapped.TypeKind == TypeKind.Dynamic)
            {
                throw InvalidCopyType(site, unwrapped, TypeShapes.GetUntypedReason(unwrapped)!);
            }

            return;
        }

        if (unwrapped.SpecialType == SpecialType.System_Object)
        {
            if (depth > 0 && SerializableMembers.HasJsonExtensionData(site.Symbol))
            {
                return;
            }

            throw InvalidCopyType(site, unwrapped, TypeShapes.GetUntypedReason(unwrapped)!);
        }

        if (unwrapped.TypeKind == TypeKind.Dynamic || TypeShapes.IsUntypedNonGenericCollection(unwrapped))
        {
            throw InvalidCopyType(site, unwrapped, TypeShapes.GetUntypedReason(unwrapped)!);
        }

        if (unwrapped is IArrayTypeSymbol array)
        {
            ValidateCopyableType(array.ElementType, site, depth + 1, visited);
            return;
        }

        if (unwrapped is not INamedTypeSymbol named)
        {
            return;
        }

        var normalized = named.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        if (!visited.Add(normalized))
        {
            return;
        }

        var fullName = TypeShapes.FullName(normalized);
        if (KubeDeepCopyHelperTypes.Contains(fullName) ||
            fullName is "System.Text.Json.JsonElement" or "System.Text.Json.JsonDocument"
                or "System.Text.Json.Nodes.JsonNode" or "System.Text.Json.Nodes.JsonObject"
                or "System.Text.Json.Nodes.JsonArray" or "System.Text.Json.Nodes.JsonValue"
                or "KubeMachinery.Schema.UnstructuredObject")
        {
            return;
        }

        if (named.IsTupleType)
        {
            foreach (var element in named.TupleElements)
            {
                ValidateCopyableType(element.Type, site, depth + 1, visited);
            }

            return;
        }

        if (TypeShapes.FullName(named.OriginalDefinition) == "System.Collections.Generic.KeyValuePair<TKey, TValue>")
        {
            ValidateCopyableType(named.TypeArguments[0], site, depth + 1, visited);
            ValidateCopyableType(named.TypeArguments[1], site, depth + 1, visited);
            return;
        }

        if (TypeShapes.IsSupportedFrameworkCollectionInterface(named))
        {
            foreach (var argument in TypeShapes.TypeArgumentParts(named))
            {
                ValidateCopyableType(argument, site, depth + 1, visited);
            }

            return;
        }

        if (TypeShapes.TryGetDictionaryTypes(named, out var keyType, out var valueType))
        {
            ValidateCopyableType(keyType, site, depth + 1, visited);
            ValidateCopyableType(valueType, site, depth + 1, visited);
            if (named.TypeKind != TypeKind.Interface && !named.IsAbstract)
            {
                return;
            }
        }
        else if (TypeShapes.TryGetSequenceElementType(named, out var elementType))
        {
            ValidateCopyableType(elementType, site, depth + 1, visited);
            if (named.TypeKind != TypeKind.Interface && !named.IsAbstract)
            {
                return;
            }
        }

        if (types.IsEligible(named) || DeepCopyTypes.ImplementsDeepCopyable(named) || HasPublicDeepCopy(named))
        {
            foreach (var argument in TypeShapes.TypeArgumentParts(named))
            {
                ValidateCopyableType(argument, site, depth + 1, visited);
            }

            return;
        }

        if (named.TypeKind == TypeKind.Interface || named.IsAbstract)
        {
            if (TypeShapes.HasJsonConverter(named))
            {
                return;
            }

            if (TypeShapes.ValidatePolymorphicContract(named) is null)
            {
                foreach (var derived in TypeShapes.GetJsonDerivedTypes(named))
                {
                    ValidateCopyableType(derived, site, depth + 1, visited);
                }

                return;
            }

            throw InvalidCopyType(
                site,
                named,
                $"unannotated {(named.TypeKind == TypeKind.Interface ? "interface" : "abstract type")} '{named.ToDisplayString()}' " +
                "cannot be deep-copied safely; implement KubeMachinery.Schema.IDeepCopyable, annotate with [JsonPolymorphic] " +
                "and [JsonDerivedType], use an explicit concrete type, or write a custom DeepCopy() method");
        }

        foreach (var argument in TypeShapes.TypeArgumentParts(named))
        {
            ValidateCopyableType(argument, site, depth + 1, visited);
        }
    }

    private static InvalidOperationException InvalidCopyType(CopyMember site, ITypeSymbol type, string reason) => new(
        $"{SourceLocations.Of(site.Symbol)}: cannot deep-copy '{site.Symbol.ContainingType.ToDisplayString()}.{site.Name}' " +
        $"of type '{type.ToDisplayString()}': {reason}.");

    /// <summary>
    /// Registers the type arguments of a closed generic type, whose generated methods copy them through the runtime dispatcher.
    /// </summary>
    public void RegisterTypeArguments(INamedTypeSymbol type)
    {
        foreach (var argument in TypeShapes.TypeArgumentParts(type).Where(a => !JsonMetadata.IsOpen(a)))
        {
            json.EnsureDispatchAccessible(argument, type);
            RegisterRuntimeArgument(argument);
        }
    }

    private void RegisterRuntimeArgument(ITypeSymbol argument)
    {
        var nonNull = argument.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        JsonFallbackTypes.Add(nonNull);
        RuntimeCollectionTypes.Add(nonNull);
        foreach (var concrete in json.GetConcreteCollections(nonNull))
        {
            JsonFallbackTypes.Add(concrete);
            RuntimeCollectionTypes.Add(concrete);
        }

        if (nonNull is IArrayTypeSymbol array)
        {
            RegisterRuntimeArgument(array.ElementType);
        }
        else if (nonNull is INamedTypeSymbol named)
        {
            if (named.TypeKind == TypeKind.Interface && TypeShapes.IsSupportedFrameworkCollectionInterface(named))
            {
                InterfaceCollectionArguments.Add(named);
            }

            foreach (var nestedArg in named.TypeArguments)
            {
                RegisterRuntimeArgument(nestedArg);
            }
        }
    }

    internal static bool HasPublicDeepCopy(INamedTypeSymbol type) =>
        DeepCopyTypes.FindHandWritten(type, DeepCopyTypes.DeepCopy) is { } method &&
        DeepCopyTypes.IsValidHandWritten(type, method, DeepCopyTypes.DeepCopy);

    private void RequireJson(INamedTypeSymbol type, CopyMember site)
    {
        var fallback = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        if (JsonMetadata.IsOpen(fallback))
        {
            throw Error("because it depends on a type parameter");
        }

        if (!json.IsAccessible(fallback))
        {
            throw Error("because the type is not accessible from the generated JsonSerializerContext (it is private, protected, or file-local)");
        }

        if (!json.CanRegister(fallback))
        {
            throw Error("because the type is not supported by System.Text.Json source generation");
        }

        json.EnsureLosslessFallback(fallback);
        JsonFallbackTypes.Add(fallback);

        InvalidOperationException Error(string reason) => new(
            $"{SourceLocations.Of(site.Symbol)}: cannot copy '{site.Symbol.ContainingType.ToDisplayString()}.{site.Name}': " +
            $"type '{fallback.ToDisplayString()}' has no DeepCopy method and cannot fall back to JSON {reason}. " +
            "Make the type partial so DeepCopy is generated, or implement IDeepCopyable.");
    }
}
