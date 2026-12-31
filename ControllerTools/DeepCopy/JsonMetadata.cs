using System.Text.Json.Serialization;
using ControllerTools.Markers;
using Microsoft.CodeAnalysis;

namespace ControllerTools.DeepCopy;

/// <summary>
/// Decides which types the generated <c>JsonSerializerContext</c> registers, mirroring what the System.Text.Json source generator accepts.
/// </summary>
internal sealed class JsonMetadata(Compilation compilation, DeepCopyTypes types)
{
    private readonly INamedTypeSymbol? _listDefinition = compilation.GetTypeByMetadataName("KubeMachinery.Schema.CustomResourceList`1");
    public void ValidateSymbolAttributes(ISymbol symbol) => types.ValidateSymbolAttributes(symbol);

    /// <summary>
    /// The types to list in a context: everything reachable from <paramref name="apiTypes"/> plus the types that generated code copies
    /// through JSON, ordered by name.
    /// </summary>
    public List<ITypeSymbol> Collect(IEnumerable<INamedTypeSymbol> apiTypes, IEnumerable<ITypeSymbol> fallbackTypes)
    {
        var collected = new Dictionary<string, ITypeSymbol>(StringComparer.Ordinal);
        var visited = new HashSet<ITypeSymbol>(NullabilityAwareTypeComparer.Instance);
        var queue = new Queue<ITypeSymbol>();

        foreach (var type in apiTypes)
        {
            Enqueue(type);
            if (_listDefinition is not null && HasObjectMeta(type) && CanRegister(type))
            {
                Enqueue(_listDefinition.Construct(type));
            }
        }

        foreach (var type in fallbackTypes)
        {
            Enqueue(type);

            // Framework types are normally picked up as members of other types, but here they are roots of their own.
            if (CanRegister(type) || ExtensionCollections.Contains(type) || IsExtensionContainer(type))
            {
                collected.TryAdd(CSharpNames.TypeOf(type), type.WithNullableAnnotation(NullableAnnotation.NotAnnotated));
            }
        }

        while (queue.TryDequeue(out var current))
        {
            if ((CanRegister(current) || IsExtensionContainer(current)) && !IsFrameworkLeaf(current))
            {
                collected.TryAdd(CSharpNames.TypeOf(current), current);
            }

            foreach (var concrete in GetConcreteCollections(current))
            {
                Enqueue(concrete);
            }

            foreach (var part in TraversalParts(current))
            {
                Enqueue(part);
            }

            if (current is not INamedTypeSymbol named)
            {
                continue;
            }

            // Attribute registrations also apply to bases declared in referenced assemblies.
            foreach (var derived in TypeShapes.GetJsonDerivedTypes(named))
            {
                Enqueue(derived);
            }

            if (IsTraversable(named))
            {
                foreach (var argument in DeepCopyTypes.Bases(named).SelectMany(TypeShapes.TypeArgumentParts))
                {
                    Enqueue(argument);
                }

                foreach (var member in SerializedMembers(named))
                {
                    if (!SerializableMembers.HasJsonExtensionData(member.Symbol))
                    {
                        Enqueue(member.Type);
                    }
                }

                // DeepCopyObject() on an unsealed type copies derived instances through their own metadata.
                foreach (var derived in types.Implementers(named).Where(d => !d.IsGenericType))
                {
                    Enqueue(derived);
                }
            }
        }

        return collected.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Value).ToList();

        void Enqueue(ITypeSymbol type)
        {
            if (TypeShapes.ExceedsTypeArgumentDepth(type))
            {
                return;
            }

            var normalized = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
            if (visited.Add(normalized))
            {
                queue.Enqueue(normalized);
            }
        }
    }

    private readonly IAssemblySymbol _assembly = compilation.Assembly;

    /// <summary>
    /// Every type for which the System.Text.Json source generator will create metadata when given <paramref name="registered"/>,
    /// including types that are only reachable through referenced assemblies.
    /// </summary>
    public static List<ITypeSymbol> ExpandReachable(IEnumerable<ITypeSymbol> registered)
    {
        var reachable = new Dictionary<string, ITypeSymbol>(StringComparer.Ordinal);
        var queue = new Queue<ITypeSymbol>(registered.Select(t => t.WithNullableAnnotation(NullableAnnotation.NotAnnotated)));
        while (queue.TryDequeue(out var rawType))
        {
            var type = rawType.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
            if (IsOpen(type) || !reachable.TryAdd(CSharpNames.TypeOf(type), type))
            {
                continue;
            }

            EnsureFinite(type);
            var members = type is INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct or TypeKind.Interface } named &&
                          !IsFramework(named) && !IsCollection(named) && !TypeShapes.HasJsonConverter(named)
                ? SerializedMembers(named)
                    .Where(m => !TypeShapes.HasJsonConverter(m.Symbol) && !SerializableMembers.HasJsonExtensionData(m.Symbol))
                    .Select(m => m.Type)
                    .Concat(TypeShapes.GetJsonDerivedTypes(named))
                : [];
            foreach (var next in TraversalParts(type).Concat(members))
            {
                queue.Enqueue(next);
            }
        }

        return reachable.Values.ToList();
    }

    /// <summary>
    /// Fails when a root type cannot be serialized: without metadata every API call would throw "No JSON metadata" at run time.
    /// </summary>
    public void EnsureSerializable(ITypeSymbol root) =>
        EnsureSerializable(root, root.Name, root, new HashSet<ITypeSymbol>(NullabilityAwareTypeComparer.Instance));

    private void EnsureSerializable(ITypeSymbol type, string path, ISymbol declaration, HashSet<ITypeSymbol> visited)
    {
        UnresolvedTypes.ThrowIfUnresolved(type, path, declaration, types.ResolutionHint);
        EnsureFinite(type);
        var unwrapped = TypeShapes.UnwrapNullable(type);
        NativeAot.CheckWireType(unwrapped, compilation);
        if (!TypeShapes.IsKnownBuiltInConvertedType(unwrapped) &&
            TypeShapes.GetJsonConverterError(unwrapped, unwrapped, _assembly) is { } typeConverterError)
        {
            throw Error(typeConverterError);
        }

        if (TypeShapes.HasJsonConverter(unwrapped) || !visited.Add(type))
        {
            return;
        }

        if (TypeShapes.GetUnsupportedReason(unwrapped) is { } reason)
        {
            throw Error(reason);
        }

        if (TypeShapes.TryGetDictionaryTypes(unwrapped, out var dictKey, out _))
        {
            UnresolvedTypes.ThrowIfUnresolved(dictKey, path, declaration, types.ResolutionHint);
            if (TypeShapes.GetDictionaryKeyError(dictKey, _assembly) is { } keyError)
            {
                throw Error(keyError);
            }
        }

        foreach (var part in TraversalParts(type))
        {
            EnsureSerializable(part, path, declaration, visited);
        }

        if (unwrapped is not INamedTypeSymbol named || named.TypeKind == TypeKind.Enum)
        {
            return;
        }

        if (IsFramework(named))
        {
            if ((named.TypeKind == TypeKind.Interface || named.IsAbstract) &&
                !TypeShapes.IsSupportedFrameworkCollectionInterface(named) &&
                TypeShapes.FullName(named) is not ("System.Text.Json.Nodes.JsonNode" or "System.Text.Json.Nodes.JsonValue"))
            {
                throw Error("interface and abstract types require [JsonPolymorphic] or [JsonConverter]");
            }

            return;
        }

        foreach (var level in SerializableMembers.EnumerateHierarchy(named))
        {
            types.ValidateSymbolAttributes(level);
        }

        if (!IsAccessible(named))
        {
            throw Error("the type is not accessible from the generated JsonSerializerContext; make it internal or public");
        }

        if (TypeShapes.RequiresPolymorphicContract(named))
        {
            var derivedTypes = TypeShapes.GetJsonDerivedTypes(named);
            foreach (var derived in derivedTypes)
            {
                UnresolvedTypes.ThrowIfUnresolved(derived, path, declaration, types.ResolutionHint);
            }

            if (TypeShapes.ValidatePolymorphicContract(named) is { } polyError)
            {
                throw Error(polyError);
            }

            foreach (var derived in derivedTypes)
            {
                EnsureSerializable(derived, path, declaration, visited);
            }
        }
        else if (IsCollection(named))
        {
            return;
        }

        if (SerializableMembers.GetWireContractError(named, out var members) is { } error)
        {
            var location = error.Symbol is IPropertySymbol or IFieldSymbol ? $"{path}.{error.Symbol.Name}" : path;
            throw new InvalidOperationException($"{SourceLocations.Of(error.Symbol)}: '{location}': {error.Message}.");
        }

        foreach (var member in members)
        {
            types.ValidateSymbolAttributes(member.Symbol);
            if (SerializableMembers.IsAlwaysIgnored(member.Symbol))
            {
                continue;
            }

            if (TypeShapes.GetMemberConverterError(member, _assembly) is { } memberConverterError)
            {
                throw new InvalidOperationException(
                    $"{SourceLocations.Of(member.Symbol)}: '{path}.{member.Name}' of type '{member.Type.ToDisplayString()}' cannot be serialized: {memberConverterError}.");
            }

            // KubernetesClient declares this raw JSON subtree as object.
            if (member.Name == "FieldsV1" && TypeShapes.FullName(member.Symbol.ContainingType) == "k8s.Models.V1ManagedFieldsEntry")
            {
                continue;
            }

            if (SerializableMembers.HasJsonExtensionData(member.Symbol))
            {
                continue;
            }

            if (!TypeShapes.HasJsonConverter(member.Symbol))
            {
                EnsureSerializable(member.Type, $"{path}.{member.Name}", member.Symbol, visited);
            }
        }

        InvalidOperationException Error(string message) =>
            new($"{SourceLocations.Of(declaration)}: '{path}' of type '{type.ToDisplayString()}' cannot be serialized: {message}.");
    }

    internal static bool HasSerializationCallbacks(INamedTypeSymbol type) =>
        type.AllInterfaces.Any(i => TypeShapes.FullName(i) is
            "System.Text.Json.Serialization.IJsonOnSerializing" or "System.Text.Json.Serialization.IJsonOnSerialized" or
            "System.Text.Json.Serialization.IJsonOnDeserializing" or "System.Text.Json.Serialization.IJsonOnDeserialized");

    private readonly HashSet<ITypeSymbol> _checkedFallbacks = new(SymbolEqualityComparer.Default);

    // A valid wire contract can still omit state. Once a value goes through JSON, even
    // its nested members are copied by STJ, regardless of their own DeepCopy methods.
    public void EnsureLosslessFallback(ITypeSymbol type) => EnsureLosslessFallback(type, type);

    private void EnsureLosslessFallback(ITypeSymbol type, ISymbol site)
    {
        // Check at every depth, before the framework leaf shortcut. An object in
        // List<object> is just as lossy as a direct property of type object.
        if (type.SpecialType == SpecialType.System_Object || type.TypeKind == TypeKind.Dynamic ||
            type is INamedTypeSymbol { IsTupleType: true } ||
            TypeShapes.FullName(type) is "System.Text.Json.Nodes.JsonNode" or "System.Text.Json.Nodes.JsonValue"
                or "System.Text.Json.Nodes.JsonObject" or "System.Text.Json.Nodes.JsonArray")
        {
            throw Lossy(site, "System.Text.Json cannot restore the original runtime value");
        }

        if (IsOpen(type) || !_checkedFallbacks.Add(type))
        {
            return;
        }

        EnsureFinite(type);
        if (type is IArrayTypeSymbol array)
        {
            EnsureLosslessFallback(array.ElementType, site);
            return;
        }

        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct or TypeKind.Interface } named)
        {
            return;
        }

        if (HasSerializationCallbacks(named))
        {
            throw Lossy(site, "JSON serialization callbacks can change state");
        }

        if (TypeShapes.HasJsonConverter(type))
        {
            return;
        }
        if (SerializableMembers.EnumerateHierarchy(named).Any(level => TypeShapes.FullName(level.OriginalDefinition) is
            "System.Collections.Generic.Stack<T>" or "System.Collections.Concurrent.ConcurrentStack<T>" or
            "System.Collections.Stack"))
        {
            throw Lossy(site, "System.Text.Json reverses stack order on deserialization");
        }
        var collection = IsCollection(named);
        if (collection && !MemberInitializers.HasEmptyConstructorChain(named))
        {
            throw Lossy(site, "the collection constructor may add items before deserialization");
        }
        if (collection || IsFramework(named))
        {
            foreach (var part in TraversalParts(named))
            {
                EnsureLosslessFallback(part, site);
            }
        }

        if (IsFramework(named))
        {
            return;
        }

        CopyMembers.ValidateOverrides(named);
        foreach (var derived in TypeShapes.GetJsonDerivedTypes(named))
        {
            EnsureLosslessFallback(derived, site);
        }

        if (SerializableMembers.GetWireContractError(named, out var wire) is { } error)
        {
            throw Lossy(error.Symbol, error.Message);
        }

        var backingFields = new Dictionary<ISymbol, SerializableMember>(SymbolEqualityComparer.Default);
        if (wire.FirstOrDefault(m => m.IsConstructorBound) is { } bound)
        {
            var constructor = (IMethodSymbol)bound.ConstructorParameter!.ContainingSymbol;
            if (!types.Initializers.ForwardsParameters(constructor, wire, backingFields))
            {
                throw Lossy(bound.Symbol, "the deserialization constructor must forward each parameter unchanged to its bound member");
            }
            if (wire.FirstOrDefault(m => !m.IsConstructorBound && !SerializableMembers.IsAlwaysIgnored(m.Symbol) &&
                SerializableMembers.HasJsonGetter(m.Symbol) && !SerializableMembers.HasJsonSetter(m.Symbol)) is { } readOnly)
            {
                throw Lossy(readOnly.Symbol, "the unbound member has no usable System.Text.Json setter");
            }
        }

        foreach (var state in CopyMembers.Enumerate(named))
        {
            var member = backingFields.GetValueOrDefault(state.Symbol.OriginalDefinition) ??
                wire.FirstOrDefault(m => SymbolEqualityComparer.Default.Equals(m.Symbol, state.Symbol));
            var condition = SerializableMembers.GetJsonIgnoreCondition(member?.Symbol ?? state.Symbol);
            if (collection || member is null || !SerializableMembers.HasJsonGetter(member.Symbol) ||
                (!SerializableMembers.HasJsonSetter(state.Symbol) && !member.IsConstructorBound) ||
                condition is JsonIgnoreCondition.Always or JsonIgnoreCondition.WhenWriting or
                    JsonIgnoreCondition.WhenReading ||
                (condition == JsonIgnoreCondition.WhenWritingDefault && state.Symbol.DeclaringSyntaxReferences.IsEmpty))
            {
                throw Lossy(state.Symbol, "the member is not both serialized and deserialized by System.Text.Json");
            }

            var canOmit = condition != JsonIgnoreCondition.Never &&
                (condition == JsonIgnoreCondition.WhenWritingDefault || SerializableMembers.IsNullableMember(member.Symbol));
            if (canOmit && types.Initializers.ChangesOmittedValue(named, member))
            {
                throw Lossy(state.Symbol, "construction can restore a different value when JSON omits null or default");
            }

            // KubernetesClient declares this raw JSON subtree as object.
            if (state.Name == "FieldsV1" && TypeShapes.FullName(state.DeclaringType) == "k8s.Models.V1ManagedFieldsEntry")
            {
                continue;
            }

            if (!TypeShapes.HasJsonConverter(state.Symbol))
            {
                EnsureLosslessFallback(state.Type, state.Symbol);
            }
        }

        InvalidOperationException Lossy(ISymbol symbol, string reason) => new(
            $"{SourceLocations.Of(symbol)}: JSON fallback for '{type.ToDisplayString()}' would lose state at " +
            $"'{symbol.ToDisplayString()}': {reason}. Make the type partial for generated DeepCopy or implement DeepCopy().");
    }

    // External callers can supply these values without mentioning them in the
    // model compilation. Only these explicit extension roots may contain object.
    public IReadOnlySet<ITypeSymbol> ExtensionCollections { get; } = CreateExtensionCollections(compilation);

    private static HashSet<ITypeSymbol> CreateExtensionCollections(Compilation compilation)
    {
        var list = compilation.GetTypeByMetadataName("System.Collections.Generic.List`1")!;
        var dictionary = compilation.GetTypeByMetadataName("System.Collections.Generic.Dictionary`2")!;
        var text = compilation.GetSpecialType(SpecialType.System_String);
        var obj = compilation.GetSpecialType(SpecialType.System_Object);
        var strings = compilation.CreateArrayTypeSymbol(text);
        var integers = compilation.CreateArrayTypeSymbol(compilation.GetSpecialType(SpecialType.System_Int32));
        var objMap = dictionary.Construct(text, obj);
        return new(SymbolEqualityComparer.Default)
        {
            objMap, list.Construct(obj),
            list.Construct(objMap), dictionary.Construct(text, objMap),
            dictionary.Construct(text, text), list.Construct(text),
            dictionary.Construct(text, strings), dictionary.Construct(text, integers),
            dictionary.Construct(text, list.Construct(text)), list.Construct(strings),
            compilation.CreateArrayTypeSymbol(strings)
        };
    }

    public bool IsExtensionContainer(ITypeSymbol type)
    {
        if (IsOpen(type) || TypeShapes.ExceedsTypeArgumentDepth(type) || !IsAccessible(type) || !CanReferenceFromSyntax(type))
        {
            return false;
        }

        if (type is IArrayTypeSymbol { Rank: 1 } array)
        {
            return IsExtensionElement(array.ElementType);
        }

        if (type is not INamedTypeSymbol named || !IsFramework(named) || !IsRegistrable(named))
        {
            return false;
        }

        if (TypeShapes.TryGetDictionaryTypes(named, out var key, out var val))
        {
            return IsValidStjDictionaryKey(key) && IsExtensionElement(key) && IsExtensionElement(val);
        }

        return !TypeShapes.TryGetDictionaryValueType(named, out _) &&
               TypeShapes.TryGetSequenceElementType(named, out var elem) &&
               IsExtensionElement(elem);
    }

    internal bool IsExtensionElement(ITypeSymbol element)
    {
        var unwrapped = TypeShapes.UnwrapNullable(element);
        if (unwrapped.SpecialType == SpecialType.System_Object)
        {
            return true;
        }

        if (unwrapped.SpecialType is (>= SpecialType.System_Boolean and <= SpecialType.System_String)
                and not (SpecialType.System_IntPtr or SpecialType.System_UIntPtr))
        {
            return true;
        }

        if (unwrapped.TypeKind == TypeKind.Enum)
        {
            return IsAccessible(unwrapped) && CanReferenceFromSyntax(unwrapped);
        }

        if (TypeShapes.FullName(unwrapped) is "System.Guid" or "System.Uri" or "System.Version"
                or "System.DateTimeOffset" or "System.DateOnly" or "System.TimeOnly" or "System.TimeSpan"
                or "System.Half" or "System.Int128" or "System.UInt128"
                or "System.Text.Json.JsonElement" or "System.Text.Json.JsonDocument"
                or "System.Text.Json.Nodes.JsonNode" or "System.Text.Json.Nodes.JsonObject"
                or "System.Text.Json.Nodes.JsonArray" or "System.Text.Json.Nodes.JsonValue"
                or "KubeMachinery.Schema.UnstructuredObject")
        {
            return true;
        }

        return IsExtensionContainer(unwrapped);
    }

    // Only opportunistic references can be discarded. Members of actual models
    // continue through the ordinary copy and wire contract checks.
    public static bool CanReferenceFromSyntax(ITypeSymbol type)
    {
        for (var current = type as INamedTypeSymbol; current is not null; current = current.ContainingType)
        {
            if (current.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() is
                "System.ObsoleteAttribute" or "System.Diagnostics.CodeAnalysis.ExperimentalAttribute" or
                "System.Diagnostics.CodeAnalysis.RequiresDynamicCodeAttribute" or
                "System.Diagnostics.CodeAnalysis.RequiresUnreferencedCodeAttribute"))
                return false;
        }
        return TypeShapes.TypeArgumentParts(type).All(CanReferenceFromSyntax);
    }

    public bool CanRegisterDiscoveredCollection(ITypeSymbol type)
    {
        if (IsExtensionContainer(type))
        {
            return true;
        }

        try
        {
            // A container can be nameable even when an element, inherited key,
            // derived implementer, or nested member would introduce invalid generated metadata.
            if (!CanRegister(type)) return false;
            EnsureSerializable(type);
            foreach (var part in ExpandReachable([type]))
            {
                if (!CanReferenceFromSyntax(part) || !CanRegister(part)) return false;
                if (part is INamedTypeSymbol named)
                {
                    if (DeepCopyTypes.Bases(named).Any(b => TypeShapes.FullName(b) == "System.IO.Stream"))
                        return false;
                    if (IsTraversable(named) && types.Implementers(named).Where(d => !d.IsGenericType)
                            .Any(d => !CanReferenceFromSyntax(d) || !CanRegister(d)))
                        return false;
                }
            }
            return true;
        }
        catch (InvalidOperationException)
        {
            // A rejected opportunistic root must not invalidate the model.
            return false;
        }
    }

    /// <summary>True when the context can list the type without errors or warnings from the source generator.</summary>
    public bool CanRegister(ITypeSymbol type) =>
        !IsOpen(type) && IsAccessible(type) &&
        (type is IArrayTypeSymbol ||
         (type is INamedTypeSymbol named && IsRegistrable(named))) &&
        !IsUnsupported(type, new HashSet<ITypeSymbol>(NullabilityAwareTypeComparer.Instance));

    private static bool IsRegistrable(INamedTypeSymbol type)
    {
        if ((type.TypeKind == TypeKind.Interface || type.IsAbstract) &&
            !type.IsStatic &&
            (TypeShapes.HasJsonConverter(type) || TypeShapes.ValidatePolymorphicContract(type) is null))
        {
            return true;
        }

        if (IsCollection(type))
        {
            return type.TypeKind == TypeKind.Interface
                ? TypeShapes.IsSupportedFrameworkCollectionInterface(type)
                : !type.IsAbstract && !type.IsStatic;
        }

        return type.TypeKind is TypeKind.Class or TypeKind.Struct or TypeKind.Enum &&
               !type.IsStatic && !type.IsAbstract &&
               type.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum
                   or SpecialType.System_Array or SpecialType.System_Void);
    }

    /// <summary>A framework type that the source generator adds on its own when a member uses it.</summary>
    private static bool IsFrameworkLeaf(ITypeSymbol type) => type switch
    {
        INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable => IsFrameworkLeaf(nullable.TypeArguments[0]),
        INamedTypeSymbol named => IsFramework(named) && !IsCollection(named),
        _ => false
    };

    /// <summary>True for types that mention an unbound type parameter.</summary>
    public static bool IsOpen(ITypeSymbol type) => type switch
    {
        ITypeParameterSymbol => true,
        IArrayTypeSymbol array => IsOpen(array.ElementType),
        INamedTypeSymbol named => named.IsUnboundGenericType || named.TypeArguments.Any(IsOpen) ||
                                  (named.ContainingType is { } container && IsOpen(container)),
        _ => false
    };

    public void EnsureDispatchAccessible(ITypeSymbol argument, ISymbol site)
    {
        // A type parameter may be substituted later, but a private nested type stays
        // inaccessible even when it belongs to an open generic containing type.
        if (!IsAccessible(argument, allowTypeParameters: true))
        {
            throw new InvalidOperationException(
                $"{SourceLocations.Of(site)}: generic DeepCopy runtime type '{argument.ToDisplayString()}' on " +
                $"'{site.ToDisplayString()}' cannot be referenced by the file-level runtime helper. " +
                "Generic DeepCopy cannot reference private or protected nested types. Make the nested type internal or public.");
        }
    }

    /// <summary>True when a top-level type of the compilation can name the type.</summary>
    public bool IsAccessible(ITypeSymbol type) => IsAccessible(type, allowTypeParameters: false);

    private bool IsAccessible(ITypeSymbol type, bool allowTypeParameters)
    {
        if (type.TypeKind == TypeKind.Dynamic || (allowTypeParameters && type is ITypeParameterSymbol))
        {
            return true;
        }

        if (type is IArrayTypeSymbol array)
        {
            return IsAccessible(array.ElementType, allowTypeParameters);
        }

        for (var current = type as INamedTypeSymbol; current is not null; current = current.ContainingType)
        {
            var isVisible = current.DeclaredAccessibility == Accessibility.Public ||
                            (current.DeclaredAccessibility is Accessibility.Internal or Accessibility.ProtectedOrInternal && HasInternalAccess(current));
            if (!isVisible || current.IsFileLocal || (current.IsAnonymousType && !current.IsTupleType) ||
                !current.TypeArguments.All(t => IsAccessible(t, allowTypeParameters)))
            {
                return false;
            }
        }

        return type is INamedTypeSymbol;
    }

    /// <summary>
    /// Concrete collection types that DeepCopy or runtime wrappers may instantiate for a collection interface.
    /// Both <c>List&lt;T&gt;</c> and <c>T[]</c> are registered for sequence interfaces.
    /// </summary>
    public IEnumerable<ITypeSymbol> GetConcreteCollections(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Interface, TypeArguments.Length: > 0 } named)
        {
            yield break;
        }

        switch (TypeShapes.FullName(named.OriginalDefinition))
        {
            case "System.Collections.Generic.IList<T>":
            case "System.Collections.Generic.ICollection<T>":
            case "System.Collections.Generic.IEnumerable<T>":
            case "System.Collections.Generic.IReadOnlyList<T>":
            case "System.Collections.Generic.IReadOnlyCollection<T>":
                if (compilation.GetTypeByMetadataName("System.Collections.Generic.List`1") is { } listDef)
                {
                    yield return listDef.Construct(named.TypeArguments[0]);
                }

                yield return compilation.CreateArrayTypeSymbol(named.TypeArguments[0]);
                break;

            case "System.Collections.Generic.ISet<T>":
            case "System.Collections.Generic.IReadOnlySet<T>":
                if (compilation.GetTypeByMetadataName("System.Collections.Generic.HashSet`1") is { } setDef)
                {
                    yield return setDef.Construct(named.TypeArguments[0]);
                }

                break;

            case "System.Collections.Generic.IDictionary<TKey, TValue>":
            case "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>":
                if (compilation.GetTypeByMetadataName("System.Collections.Generic.Dictionary`2") is { } dictDef)
                {
                    yield return dictDef.Construct(named.TypeArguments[0], named.TypeArguments[1]);
                }

                break;

            case "System.Collections.Immutable.IImmutableList<T>":
                if (compilation.GetTypeByMetadataName("System.Collections.Immutable.ImmutableList`1") is { } immListDef)
                {
                    yield return immListDef.Construct(named.TypeArguments[0]);
                }

                break;

            case "System.Collections.Immutable.IImmutableSet<T>":
                if (compilation.GetTypeByMetadataName("System.Collections.Immutable.ImmutableHashSet`1") is { } immSetDef)
                {
                    yield return immSetDef.Construct(named.TypeArguments[0]);
                }

                break;

            case "System.Collections.Immutable.IImmutableQueue<T>":
                if (compilation.GetTypeByMetadataName("System.Collections.Immutable.ImmutableQueue`1") is { } immQueueDef)
                {
                    yield return immQueueDef.Construct(named.TypeArguments[0]);
                }

                break;

            case "System.Collections.Immutable.IImmutableStack<T>":
                if (compilation.GetTypeByMetadataName("System.Collections.Immutable.ImmutableStack`1") is { } immStackDef)
                {
                    yield return immStackDef.Construct(named.TypeArguments[0]);
                }

                break;

            case "System.Collections.Immutable.IImmutableDictionary<TKey, TValue>":
                if (compilation.GetTypeByMetadataName("System.Collections.Immutable.ImmutableDictionary`2") is { } immDictDef)
                {
                    yield return immDictDef.Construct(named.TypeArguments[0], named.TypeArguments[1]);
                }

                break;
        }
    }

    /// <summary>
    /// All nested type components, including inherited base type arguments and collection element/key-value types of non-generic
    /// collection subclasses such as <c>class MyList : List&lt;Dto&gt;</c>. Only call after cycle detection.
    /// </summary>
    private static IEnumerable<ITypeSymbol> TraversalParts(ITypeSymbol type)
    {
        foreach (var part in TypeShapes.TypeArgumentParts(type))
        {
            yield return part;
        }

        if (type is not INamedTypeSymbol named || !IsCollection(named))
        {
            yield break;
        }

        foreach (var iface in named.AllInterfaces.Prepend(named))
        {
            if (iface.TypeArguments.Length == 2 &&
                TypeShapes.FullName(iface.OriginalDefinition) is "System.Collections.Generic.IDictionary<TKey, TValue>" or
                    "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>")
            {
                yield return iface.TypeArguments[0];
                yield return iface.TypeArguments[1];
            }
            else if (iface.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)
            {
                yield return iface.TypeArguments[0];
            }
        }
    }

    /// <summary>Members that System.Text.Json serializes: public ones and <c>[JsonInclude]</c> ones, unless always ignored.</summary>
    private static IEnumerable<SerializableMember> SerializedMembers(INamedTypeSymbol type) =>
        SerializableMembers.Enumerate(type).Where(m => !SerializableMembers.IsAlwaysIgnored(m.Symbol));

    private bool IsUnsupported(ITypeSymbol type, HashSet<ITypeSymbol> visited)
    {
        var unwrapped = TypeShapes.UnwrapNullable(type);
        if (type is IErrorTypeSymbol or ITypeParameterSymbol ||
            TypeShapes.ExceedsTypeArgumentDepth(type) ||
            TypeShapes.GetUnsupportedReason(unwrapped) is not null)
        {
            return true;
        }

        NativeAot.CheckWireType(unwrapped, compilation);
        if (!TypeShapes.IsKnownBuiltInConvertedType(unwrapped) &&
            TypeShapes.GetJsonConverterError(unwrapped, unwrapped, _assembly) is not null)
        {
            return true;
        }

        if (TypeShapes.HasJsonConverter(unwrapped) || !visited.Add(type))
        {
            return false;
        }

        if (TypeShapes.TryGetDictionaryTypes(unwrapped, out var dictKey, out _) && !IsValidStjDictionaryKey(dictKey))
        {
            return true;
        }

        if (TraversalParts(type).Any(p => IsUnsupported(p, visited)))
        {
            return true;
        }

        if (unwrapped is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct or TypeKind.Interface } named)
        {
            return false;
        }

        if (IsFramework(named))
        {
            return (named.TypeKind == TypeKind.Interface || named.IsAbstract) &&
                   !TypeShapes.IsSupportedFrameworkCollectionInterface(named) &&
                   TypeShapes.FullName(named) is not ("System.Text.Json.Nodes.JsonNode" or "System.Text.Json.Nodes.JsonValue");
        }

        foreach (var level in SerializableMembers.EnumerateHierarchy(named))
        {
            types.ValidateSymbolAttributes(level);
        }

        if (TypeShapes.RequiresPolymorphicContract(named))
        {
            if (TypeShapes.ValidatePolymorphicContract(named) is not null)
            {
                return true;
            }
        }
        else if (IsCollection(named))
        {
            return false; // CheckWireType already validated the collection constructor.
        }

        if (TypeShapes.GetJsonDerivedTypes(named).Any(d => IsUnsupported(d, visited)))
        {
            return true;
        }

        if (SerializableMembers.GetWireContractError(named, out var members) is not null)
        {
            return true;
        }

        foreach (var member in members)
        {
            if (SerializableMembers.IsAlwaysIgnored(member.Symbol))
            {
                continue;
            }

            if (member.Name == "FieldsV1" && TypeShapes.FullName(member.Symbol.ContainingType) == "k8s.Models.V1ManagedFieldsEntry")
            {
                continue;
            }

            if (SerializableMembers.HasJsonExtensionData(member.Symbol))
            {
                continue;
            }

            if (TypeShapes.GetMemberConverterError(member, _assembly) is not null ||
                (!TypeShapes.HasJsonConverter(member.Symbol) && IsUnsupported(member.Type, visited)))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsValidStjDictionaryKey(ITypeSymbol keyType)
    {
        var unwrapped = TypeShapes.UnwrapNullable(keyType);
        if (TypeShapes.IsValidDictionaryKeyType(unwrapped, _assembly))
        {
            return true;
        }

        if (TypeShapes.HasJsonConverter(unwrapped))
        {
            return false;
        }

        return unwrapped.SpecialType is (>= SpecialType.System_Boolean and <= SpecialType.System_Double) or SpecialType.System_DateTime ||
               TypeShapes.FullName(unwrapped) is "System.Guid" or "System.Uri" or "System.Version" or "System.DateTimeOffset"
                   or "System.DateOnly" or "System.TimeOnly" or "System.TimeSpan" or "System.Half" or "System.Int128" or "System.UInt128";
    }

    // Members of the user's types matter, and so do members of generic wrappers, whose types depend on the user's type arguments.
    private bool IsTraversable(INamedTypeSymbol type) =>
        type.TypeKind is TypeKind.Class or TypeKind.Struct or TypeKind.Interface &&
        (HasInternalAccess(type) || (type.IsGenericType && !IsOpen(type) && !IsCollection(type) && !IsFramework(type)));

    private bool HasInternalAccess(ISymbol symbol) =>
        SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, _assembly) ||
        symbol.ContainingAssembly.GivesAccessTo(_assembly);

    public static bool IsFramework(INamedTypeSymbol type) =>
        CSharpNames.Namespace(type) is var ns && (ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal));

    private static bool IsCollection(INamedTypeSymbol type) =>
        type.SpecialType != SpecialType.System_String &&
        (SerializableMembers.UsesCollectionConstructor(type) || TypeShapes.TryGetDictionaryValueType(type, out _) ||
         TypeShapes.TryGetSequenceElementType(type, out _));

    private static bool HasObjectMeta(INamedTypeSymbol type) => type.AllInterfaces.Any(i =>
        i.MetadataName == "IKubernetesObject`1" && CSharpNames.Namespace(i) == "k8s" &&
        TypeShapes.FullName(i.TypeArguments[0]) == "k8s.Models.V1ObjectMeta");

    private static void EnsureFinite(ITypeSymbol type)
    {
        if (TypeShapes.ExceedsTypeArgumentDepth(type))
        {
            var display = type.ToDisplayString();
            if (display.Length > 80)
            {
                display = display[..80] + "...";
            }

            throw new InvalidOperationException(
                $"Type '{display}' nests type arguments without end. A generic type must not contain itself with " +
                "larger type arguments, because no serializer metadata can be generated for it.");
        }
    }
}
