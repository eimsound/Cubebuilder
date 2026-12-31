using System.Text.Json.Serialization;
using Microsoft.CodeAnalysis;

namespace ControllerTools.Markers;

internal enum EnumWireFormat { String, Number, Custom }

/// <summary>
/// Classifies CLR types by the JSON shape System.Text.Json gives them.
/// </summary>
internal static class TypeShapes
{
    private const string StringEnumConverter = "System.Text.Json.Serialization.JsonStringEnumConverter<TEnum>";
    private const string NumberEnumConverter = "System.Text.Json.Serialization.JsonNumberEnumConverter<TEnum>";
    private static readonly string JsonConverterName = typeof(JsonConverterAttribute).FullName!;
    private static readonly string JsonPolymorphicName = typeof(JsonPolymorphicAttribute).FullName!;
    private static readonly string JsonDerivedTypeName = typeof(JsonDerivedTypeAttribute).FullName!;
    private static readonly string FlagsName = typeof(FlagsAttribute).FullName!;

    private static readonly HashSet<string> SupportedFrameworkCollectionInterfaces = new(StringComparer.Ordinal)
    {
        "System.Collections.Generic.IEnumerable<T>",
        "System.Collections.Generic.ICollection<T>",
        "System.Collections.Generic.IList<T>",
        "System.Collections.Generic.IReadOnlyCollection<T>",
        "System.Collections.Generic.IReadOnlyList<T>",
        "System.Collections.Generic.ISet<T>",
        "System.Collections.Generic.IReadOnlySet<T>",
        "System.Collections.Generic.IDictionary<TKey, TValue>",
        "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>",
        "System.Collections.Immutable.IImmutableList<T>",
        "System.Collections.Immutable.IImmutableSet<T>",
        "System.Collections.Immutable.IImmutableQueue<T>",
        "System.Collections.Immutable.IImmutableStack<T>",
        "System.Collections.Immutable.IImmutableDictionary<TKey, TValue>"
    };
    public static string FullName(ITypeSymbol symbol) =>
        symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
            .Replace("global::", string.Empty, StringComparison.Ordinal);

    public static bool IsCondition(ITypeSymbol type) =>
        type.Name == "V1Condition" && FullName(type) == "k8s.Models.V1Condition";

    public static ITypeSymbol UnwrapNullable(ITypeSymbol type) =>
        type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments.Length: 1 } nullable
            ? nullable.TypeArguments[0]
            : type;

    // Bound expanding substitutions such as Node<T> -> Node<List<T>> without limiting
    // how many distinct closed types a finite graph may visit at the same nesting depth.
    private const int MaxTypeArgumentDepth = 12;

    public static bool ExceedsTypeArgumentDepth(ITypeSymbol type) => ExceedsDepth(type, MaxTypeArgumentDepth);

    private static bool ExceedsDepth(ITypeSymbol type, int remaining) =>
        remaining < 0 || TypeArgumentParts(type).Any(part => ExceedsDepth(part, remaining - 1));

    /// <summary>Array elements and type arguments, including those of enclosing generic types.</summary>
    public static IEnumerable<ITypeSymbol> TypeArgumentParts(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol array)
        {
            yield return array.ElementType;
        }

        for (var current = type as INamedTypeSymbol; current is not null; current = current.ContainingType)
        {
            foreach (var argument in current.TypeArguments)
            {
                yield return argument;
            }
        }
    }

    public static bool IsByteArray(ITypeSymbol type) =>
        type is IArrayTypeSymbol { Rank: 1, ElementType.SpecialType: SpecialType.System_Byte };

    /// <summary>JSON objects with homogeneous values: every type that exposes a generic dictionary interface.</summary>
    public static bool TryGetDictionaryTypes(ITypeSymbol type, out ITypeSymbol keyType, out ITypeSymbol valueType)
    {
        foreach (var candidate in SelfAndInterfaces(type))
        {
            if (candidate.TypeArguments.Length == 2 &&
                FullName(candidate.OriginalDefinition) is "System.Collections.Generic.IDictionary<TKey, TValue>" or
                    "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>")
            {
                keyType = candidate.TypeArguments[0];
                valueType = candidate.TypeArguments[1];
                return true;
            }
        }

        keyType = null!;
        valueType = null!;
        return false;
    }

    public static bool TryGetDictionaryValueType(ITypeSymbol type, out ITypeSymbol valueType) =>
        TryGetDictionaryTypes(type, out _, out valueType);

    /// <summary>
    /// True when <paramref name="keyType"/> serializes as a valid Kubernetes/OpenAPI map property name
    /// (<c>string</c>, <c>enum</c>, or custom <c>[JsonConverter]</c> supporting property-name serialization,
    /// matching upstream <c>pkg/crd/schema.go:539-572</c> and System.Text.Json runtime requirements).
    /// </summary>
    public static bool IsValidDictionaryKeyType(ITypeSymbol keyType, IAssemblySymbol? compilationAssembly = null) =>
        GetDictionaryKeyError(keyType, compilationAssembly) is null;

    /// <summary>
    /// Explains why <paramref name="keyType"/> cannot be serialized as a Kubernetes/System.Text.Json map key,
    /// or returns <see langword="null"/> when valid.
    /// </summary>
    public static string? GetDictionaryKeyError(ITypeSymbol keyType, IAssemblySymbol? compilationAssembly = null)
    {
        var unwrapped = UnwrapNullable(keyType);
        if (FindJsonConverterAttribute(unwrapped) is null)
        {
            if (unwrapped.SpecialType == SpecialType.System_String || unwrapped.TypeKind == TypeKind.Enum)
            {
                return null;
            }

            return $"dictionary key type '{unwrapped.ToDisplayString()}' is not supported; " +
                   "map keys must be strings, enums, or have a [JsonConverter] that overrides ReadAsPropertyName and WriteAsPropertyName";
        }

        return GetJsonConverterError(
            unwrapped,
            unwrapped,
            compilationAssembly,
            requireDictionaryKeySupport: true,
            subjectDescription: $"dictionary key type '{unwrapped.ToDisplayString()}'");
    }

    // Tuple element names are absent from the converter's typeof argument.
    // Compare CLR identities even when the tuple is nested inside a collection.
    private static bool SameConverterTarget(ITypeSymbol? left, ITypeSymbol? right)
    {
        if (SymbolEqualityComparer.Default.Equals(left, right)) return true;
        if (left is IArrayTypeSymbol a && right is IArrayTypeSymbol b)
            return a.Rank == b.Rank && a.IsSZArray == b.IsSZArray && SameConverterTarget(a.ElementType, b.ElementType);

        if (left is not INamedTypeSymbol x || right is not INamedTypeSymbol y) return false;
        x = x.TupleUnderlyingType ?? x;
        y = y.TupleUnderlyingType ?? y;
        return SymbolEqualityComparer.Default.Equals(x.OriginalDefinition, y.OriginalDefinition) &&
            SameConverterTarget(x.ContainingType, y.ContainingType) &&
            x.TypeArguments.Zip(y.TypeArguments).All(pair => SameConverterTarget(pair.First, pair.Second));
    }

    /// <summary>Check both converter sites before treating a member as an opaque wire value.</summary>
    public static string? GetMemberConverterError(SerializableMember member, IAssemblySymbol? hostAssembly)
    {
        var type = UnwrapNullable(member.Type);
        return GetJsonConverterError(member.Symbol, member.Type, hostAssembly) ??
               (IsKnownBuiltInConvertedType(type) ? null : GetJsonConverterError(type, type, hostAssembly));
    }

    /// <summary>
    /// Validates any <c>[JsonConverter(typeof(...))]</c> attribute placed on <paramref name="symbol"/> (type, property, field, or dictionary key),
    /// ensuring the converter is a concrete (non-abstract, non-interface, non-open-generic) class derived from <see cref="JsonConverter"/>,
    /// accessible from the generated <c>JsonSerializerContext</c>, compatible with <paramref name="targetType"/>, and declares a
    /// <c>public</c> parameterless instance constructor. Returns <see langword="null"/> when valid or when no <c>[JsonConverter]</c> attribute is present.
    /// </summary>
    public static string? GetJsonConverterError(
        ISymbol symbol,
        ITypeSymbol targetType,
        IAssemblySymbol? compilationAssembly = null,
        bool requireDictionaryKeySupport = false,
        string? subjectDescription = null)
    {
        var converterAttr = FindJsonConverterAttribute(symbol);
        if (converterAttr is null)
        {
            return null;
        }

        // STJ requires a metadata-aware converter on the base as well as every derived type.
        if (symbol is INamedTypeSymbol named && HasJsonPolymorphic(named))
        {
            return $"Polymorphic type '{named.ToDisplayString()}' cannot combine [JsonConverter] with " +
                   "[JsonPolymorphic] or [JsonDerivedType] because the converter cannot handle discriminator metadata";
        }

        var subject = subjectDescription ?? (symbol is ITypeSymbol ts
            ? $"type '{ts.ToDisplayString()}'"
            : $"member '{symbol.ContainingType.ToDisplayString()}.{symbol.Name}'");
        var unwrappedTarget = UnwrapNullable(targetType);

        if (converterAttr.ConstructorArguments is not [{ Kind: TypedConstantKind.Type, Value: ITypeSymbol rawConverterType }, ..] ||
            rawConverterType is not INamedTypeSymbol converterType)
        {
            return $"{subject} has an invalid [JsonConverter] attribute";
        }

        if (converterType is IErrorTypeSymbol)
        {
            return $"{subject} references an unresolved [JsonConverter] type '{converterType.ToDisplayString()}'";
        }

        if (converterType.TypeKind != TypeKind.Class ||
            converterType.IsAbstract ||
            converterType.IsStatic ||
            IsOpenOrUnboundGeneric(converterType))
        {
            return $"{subject} uses non-instantiable [JsonConverter(typeof({converterType.ToDisplayString()}))]; " +
                   "the converter must be a concrete non-abstract closed class";
        }

        if (FindUnresolved(converterType) is not null)
        {
            return $"{subject} references an unresolved [JsonConverter] type '{converterType.ToDisplayString()}'";
        }

        var hostAssembly = compilationAssembly ?? symbol.ContainingAssembly;
        if (!IsAccessibleFromAssembly(converterType, hostAssembly))
        {
            return $"{subject} uses inaccessible [JsonConverter(typeof({converterType.ToDisplayString()}))]; " +
                   "the converter type must be public or internal to the project";
        }

        var constructor = converterType.InstanceConstructors.FirstOrDefault(c =>
            c.DeclaredAccessibility == Accessibility.Public && c.Parameters.Length == 0);
        if (constructor is null)
        {
            return $"{subject} uses non-instantiable [JsonConverter(typeof({converterType.ToDisplayString()}))]; " +
                   "the converter must declare a public parameterless constructor";
        }

        bool derivesFromJsonConverter = false;
        for (var current = converterType; current is not null; current = current.BaseType)
        {
            // Both enum converters derive directly from JsonConverterFactory. Check their
            // contracts before reaching the factory, including for user-defined subclasses.
            var definition = FullName(current.OriginalDefinition);
            if (definition == "System.Text.Json.Serialization.JsonStringEnumConverter")
            {
                return $"{subject} uses '{converterType.ToDisplayString()}', which requires dynamic code. " +
                       "Use JsonStringEnumConverter<TEnum> for Native AOT";
            }

            if (definition is StringEnumConverter or NumberEnumConverter &&
                !SymbolEqualityComparer.Default.Equals(current.TypeArguments[0], unwrappedTarget))
            {
                return $"{subject} uses incompatible [JsonConverter(typeof({converterType.ToDisplayString()}))] " +
                       $"for '{targetType.ToDisplayString()}'";
            }

            if (definition == "System.Text.Json.Serialization.JsonConverterFactory")
            {
                derivesFromJsonConverter = true;
                break;
            }

            if (definition == "System.Text.Json.Serialization.JsonConverter<T>")
            {
                var convertedType = current.TypeArguments[0];
                if (!SameConverterTarget(convertedType, targetType) && !SameConverterTarget(convertedType, unwrappedTarget))
                {
                    return $"{subject} uses incompatible [JsonConverter(typeof({converterType.ToDisplayString()}))]";
                }

                if (requireDictionaryKeySupport)
                {
                    bool hasReadAsPropertyName = false, hasWriteAsPropertyName = false;
                    for (var sub = converterType; sub is not null && !SymbolEqualityComparer.Default.Equals(sub, current); sub = sub.BaseType)
                    {
                        foreach (var method in sub.GetMembers().OfType<IMethodSymbol>())
                        {
                            if (!method.IsOverride || method.IsStatic || method.Parameters.Length != 3)
                            {
                                continue;
                            }

                            if (method.Name == "ReadAsPropertyName")
                            {
                                hasReadAsPropertyName = true;
                            }
                            else if (method.Name == "WriteAsPropertyName")
                            {
                                hasWriteAsPropertyName = true;
                            }
                        }
                    }

                    if (!hasReadAsPropertyName || !hasWriteAsPropertyName)
                    {
                        return $"{subject} uses [JsonConverter(typeof({converterType.ToDisplayString()}))], " +
                               "which must override both ReadAsPropertyName and WriteAsPropertyName to serialize dictionary keys";
                    }
                }

                derivesFromJsonConverter = true;
                break;
            }
        }

        if (!derivesFromJsonConverter)
        {
            return $"{subject} uses '{converterType.ToDisplayString()}', " +
                   "which does not derive from JsonConverter<T> or JsonConverterFactory";
        }

        foreach (var attribute in converterType.GetAttributes().Concat(constructor.GetAttributes()))
        {
            if (attribute.AttributeClass is { } annotation && FullName(annotation) is
                "System.Diagnostics.CodeAnalysis.RequiresDynamicCodeAttribute" or
                "System.Diagnostics.CodeAnalysis.RequiresUnreferencedCodeAttribute")
            {
                return $"{subject} uses [JsonConverter(typeof({converterType.ToDisplayString()}))] whose type or " +
                       $"parameterless constructor has [{annotation.Name}]. Use a Native AOT compatible converter";
            }
        }

        return null;
    }

    public static bool IsKnownBuiltInConvertedType(ITypeSymbol typeSymbol) =>
        FullName(UnwrapNullable(typeSymbol)) is
            "k8s.Models.IntOrString" or
            "k8s.Models.ResourceQuantity" or
            "k8s.Models.V1Status" or
            "KubeMachinery.Schema.UnstructuredObject";

    public static bool HasJsonConverter(ISymbol symbol) =>
        FindJsonConverterAttribute(symbol) is not null ||
        (symbol is ITypeSymbol typeSymbol && IsKnownBuiltInConvertedType(typeSymbol));

    // Only the exact built-in converters have a predictable wire format. A subclass can
    // change naming policy or supply a different converter, even for the same enum.
    public static EnumWireFormat GetEnumWireFormat(INamedTypeSymbol type, ISymbol? member = null)
    {
        var attribute = (member is null ? null : FindJsonConverterAttribute(member)) ?? FindJsonConverterAttribute(type);
        if (attribute?.ConstructorArguments is not [{ Value: INamedTypeSymbol converter }, ..])
        {
            return EnumWireFormat.String;
        }

        return FullName(converter.OriginalDefinition) switch
        {
            StringEnumConverter => EnumWireFormat.String,
            NumberEnumConverter => EnumWireFormat.Number,
            _ => EnumWireFormat.Custom
        };
    }

    private static AttributeData? FindJsonConverterAttribute(ISymbol symbol) =>
        symbol.GetAttributes()
            .FirstOrDefault(a => a.AttributeClass is { } attrType && FullName(attrType) == JsonConverterName);

    private static bool IsOpenOrUnboundGeneric(ITypeSymbol type) => type switch
    {
        ITypeParameterSymbol => true,
        IArrayTypeSymbol array => IsOpenOrUnboundGeneric(array.ElementType),
        INamedTypeSymbol named => named.IsUnboundGenericType ||
                                  named.TypeArguments.Any(IsOpenOrUnboundGeneric) ||
                                  (named.ContainingType is { } parent && IsOpenOrUnboundGeneric(parent)),
        _ => false
    };

    private static bool IsAccessibleFromAssembly(ITypeSymbol type, IAssemblySymbol? hostAssembly)
    {
        if (type is IArrayTypeSymbol array)
        {
            return IsAccessibleFromAssembly(array.ElementType, hostAssembly);
        }

        for (var current = type as INamedTypeSymbol; current is not null; current = current.ContainingType)
        {
            var isVisible = current.DeclaredAccessibility == Accessibility.Public ||
                            (hostAssembly is not null &&
                             current.DeclaredAccessibility is Accessibility.Internal or Accessibility.ProtectedOrInternal &&
                             (SymbolEqualityComparer.Default.Equals(current.ContainingAssembly, hostAssembly) ||
                              current.ContainingAssembly.GivesAccessTo(hostAssembly)));
            if (!isVisible || current.IsFileLocal || !current.TypeArguments.All(a => IsAccessibleFromAssembly(a, hostAssembly)))
            {
                return false;
            }
        }

        return type is INamedTypeSymbol;
    }

    public static bool HasJsonPolymorphic(ITypeSymbol type) =>
        type.GetAttributes().Any(a => a.AttributeClass is { } attrType &&
            (FullName(attrType) == JsonPolymorphicName || FullName(attrType) == JsonDerivedTypeName));

    public static bool RequiresPolymorphicContract(INamedTypeSymbol type) =>
        type.TypeKind == TypeKind.Interface || type.IsAbstract || HasJsonPolymorphic(type);

    /// <summary>Validates discriminator metadata for a round-trippable polymorphic contract.</summary>
    public static string? ValidatePolymorphicContract(INamedTypeSymbol type)
    {
        var kind = type.TypeKind == TypeKind.Interface ? "interface" : type.IsAbstract ? "abstract class" : "class";
        var attributes = type.GetAttributes();
        var derivedAttrs = attributes
            .Where(a => a.AttributeClass is { } attrType && FullName(attrType) == JsonDerivedTypeName)
            .ToList();

        var polymorphic = attributes.FirstOrDefault(a => a.AttributeClass is { } attrType && FullName(attrType) == JsonPolymorphicName);
        if (derivedAttrs.Count == 0)
        {
            return polymorphic is not null
                ? $"[JsonPolymorphic] on '{type.ToDisplayString()}' requires at least one [JsonDerivedType]"
                : $"type '{type.ToDisplayString()}' is an {kind} and is not supported without [JsonDerivedType] (with a typeDiscriminator) or [JsonConverter]";
        }

        var propertyName = polymorphic?.NamedArguments
            .FirstOrDefault(pair => pair.Key == nameof(JsonPolymorphicAttribute.TypeDiscriminatorPropertyName)).Value.Value as string ?? "$type";
        if (propertyName is "$id" or "$ref" or "$values")
        {
            return $"type discriminator property name '{propertyName}' on '{type.ToDisplayString()}' is reserved by System.Text.Json";
        }

        if (DiscriminatorCollision(type, propertyName) is { } baseError)
        {
            return baseError;
        }

        var seenTypes = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var seenDiscriminators = new HashSet<object>();

        foreach (var attr in derivedAttrs)
        {
            if (attr.ConstructorArguments.Length == 0 || attr.ConstructorArguments[0].Value is not ITypeSymbol derivedType)
            {
                return $"[JsonDerivedType] on '{type.ToDisplayString()}' must specify a valid derived type";
            }

            if (attr.ConstructorArguments.Length < 2 ||
                attr.ConstructorArguments[1].IsNull ||
                attr.ConstructorArguments[1].Value is not (string or int))
            {
                return $"[JsonDerivedType(typeof({derivedType.ToDisplayString()}))] on {kind} '{type.ToDisplayString()}' " +
                       "must specify a non-null string or integer typeDiscriminator to round-trip the concrete type";
            }

            if (derivedType is not IErrorTypeSymbol)
            {
                if (derivedType.TypeKind == TypeKind.Interface ||
                    derivedType.IsAbstract ||
                    (derivedType is INamedTypeSymbol derivedNamed && derivedNamed.IsUnboundGenericType))
                {
                    return $"[JsonDerivedType(typeof({derivedType.ToDisplayString()}))] on '{type.ToDisplayString()}' must reference a concrete non-abstract type";
                }

                if (!IsAssignableTo(derivedType, type))
                {
                    return $"[JsonDerivedType(typeof({derivedType.ToDisplayString()}))] on '{type.ToDisplayString()}' does not implement or inherit from '{type.ToDisplayString()}'";
                }

                if (FindJsonConverterAttribute(derivedType) is not null)
                {
                    return $"[JsonDerivedType(typeof({derivedType.ToDisplayString()}))] on '{type.ToDisplayString()}' " +
                           "cannot use a target with [JsonConverter]; the converter cannot handle discriminator metadata";
                }

                if (derivedType is INamedTypeSymbol concrete &&
                    !SymbolEqualityComparer.Default.Equals(concrete, type) &&
                    DiscriminatorCollision(concrete, propertyName) is { } derivedError)
                {
                    return derivedError;
                }

                if (!seenTypes.Add(derivedType.WithNullableAnnotation(NullableAnnotation.NotAnnotated)))
                {
                    return $"duplicate [JsonDerivedType(typeof({derivedType.ToDisplayString()}))] on '{type.ToDisplayString()}'";
                }
            }

            var discriminator = attr.ConstructorArguments[1].Value!;
            if (!seenDiscriminators.Add(discriminator))
            {
                return $"duplicate typeDiscriminator '{discriminator}' in [JsonDerivedType] on '{type.ToDisplayString()}'";
            }
        }

        return null;
    }

    private static string? DiscriminatorCollision(INamedTypeSymbol type, string propertyName)
    {
        // Apply the same case-insensitive uniqueness rule as for ordinary wire properties.
        foreach (var member in SerializableMembers.Enumerate(type))
        {
            if (!member.Metadata.JsonIgnored && !member.Metadata.IsExtensionData &&
                StringComparer.OrdinalIgnoreCase.Equals(member.JsonName, propertyName))
            {
                return $"type discriminator '{propertyName}' collides with JSON property '{member.JsonName}' " +
                       $"on '{member.Symbol.ToDisplayString()}' under case-insensitive matching";
            }
        }

        return null;
    }

    public static IReadOnlyList<ITypeSymbol> GetJsonDerivedTypes(INamedTypeSymbol type) =>
        type.GetAttributes()
            .Where(a => a.AttributeClass is { } attrType && FullName(attrType) == JsonDerivedTypeName &&
                        a.ConstructorArguments is [{ Kind: TypedConstantKind.Type, Value: ITypeSymbol }, ..])
            .Select(a => (ITypeSymbol)a.ConstructorArguments[0].Value!)
            .ToList();

    public static bool IsFlagsEnum(INamedTypeSymbol type) =>
        type.TypeKind == TypeKind.Enum &&
        type.GetAttributes().Any(a => a.AttributeClass is { } attrType && FullName(attrType) == FlagsName);

    /// <summary>True for standard BCL collection interfaces that System.Text.Json instantiates natively.</summary>
    public static bool IsSupportedFrameworkCollectionInterface(ITypeSymbol type) =>
        type is INamedTypeSymbol { TypeKind: TypeKind.Interface } named &&
        SupportedFrameworkCollectionInterfaces.Contains(FullName(named.OriginalDefinition));

    /// <summary>JSON arrays: CLR arrays and every type that exposes <see cref="IEnumerable{T}"/>, except strings.</summary>
    public static bool TryGetSequenceElementType(ITypeSymbol type, out ITypeSymbol elementType)
    {
        if (type is IArrayTypeSymbol array)
        {
            elementType = array.ElementType;
            return true;
        }

        if (type.SpecialType != SpecialType.System_String)
        {
            foreach (var candidate in SelfAndInterfaces(type))
            {
                if (candidate.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)
                {
                    elementType = candidate.TypeArguments[0];
                    return true;
                }
            }
        }

        elementType = null!;
        return false;
    }

    /// <summary>
    /// The first part of <paramref name="type"/> that did not resolve, searching array elements, type arguments, and containing types.
    /// </summary>
    public static ITypeSymbol? FindUnresolved(ITypeSymbol type) => type switch
    {
        IErrorTypeSymbol => type,
        IArrayTypeSymbol array => FindUnresolved(array.ElementType),
        IPointerTypeSymbol pointer => FindUnresolved(pointer.PointedAtType),
        INamedTypeSymbol named => (named.ContainingType is { } container ? FindUnresolved(container) : null) ??
                                  named.TypeArguments.Select(FindUnresolved).FirstOrDefault(t => t is not null),
        _ => null
    };

    /// <summary>
    /// True when System.Text.Json accepts <paramref name="type"/> on a <c>[JsonExtensionData]</c> property or field.
    /// </summary>
    public static bool IsValidExtensionDataType(ITypeSymbol type)
    {
        var unwrapped = UnwrapNullable(type);
        if (FullName(unwrapped) == "System.Text.Json.Nodes.JsonObject")
        {
            return true;
        }

        // A custom interface or a dictionary without a public default constructor cannot
        // be instantiated by the source-generated deserializer for an unknown key.
        if (type is not INamedTypeSymbol named ||
            !(FullName(named.OriginalDefinition) == "System.Collections.Generic.IDictionary<TKey, TValue>" ||
              (named.TypeKind == TypeKind.Class && !named.IsAbstract &&
               named.InstanceConstructors.Any(c => c.DeclaredAccessibility == Accessibility.Public && c.Parameters.IsEmpty))))
        {
            return false;
        }

        return SelfAndInterfaces(named).Any(candidate =>
            candidate.TypeArguments.Length == 2 &&
            FullName(candidate.OriginalDefinition) == "System.Collections.Generic.IDictionary<TKey, TValue>" &&
            candidate.TypeArguments[0].SpecialType == SpecialType.System_String &&
            (candidate.TypeArguments[1].SpecialType == SpecialType.System_Object ||
             FullName(candidate.TypeArguments[1]) == "System.Text.Json.JsonElement"));
    }

    private static readonly HashSet<string> UntypedNonGenericCollectionTypes = new(StringComparer.Ordinal)
    {
        "System.Collections.ArrayList",
        "System.Collections.Hashtable",
        "System.Collections.IList",
        "System.Collections.IDictionary",
        "System.Collections.ICollection",
        "System.Collections.IEnumerable",
        "System.Collections.Queue",
        "System.Collections.Stack",
        "System.Collections.SortedList",
        "System.Collections.CollectionBase",
        "System.Collections.ReadOnlyCollectionBase",
        "System.Collections.DictionaryBase",
        "System.Collections.BitArray",
        "System.Collections.Specialized.OrderedDictionary",
        "System.Collections.Specialized.ListDictionary",
        "System.Collections.Specialized.HybridDictionary",
        "System.Collections.Specialized.NameValueCollection",
        "System.Collections.Specialized.StringDictionary",
        "System.Collections.Specialized.StringCollection"
    };

    /// <summary>
    /// True when <paramref name="type"/> is a non-generic untyped collection (such as <c>ArrayList</c>, <c>Hashtable</c>,
    /// non-generic <c>IList</c>/<c>IDictionary</c>/<c>ICollection</c>/<c>IEnumerable</c>/<c>Queue</c>/<c>Stack</c>,
    /// or a user type implementing only non-generic <c>IEnumerable</c> without a generic element contract).
    /// </summary>
    public static bool IsUntypedNonGenericCollection(ITypeSymbol type)
    {
        var unwrapped = UnwrapNullable(type);
        if (unwrapped is IArrayTypeSymbol || unwrapped.SpecialType == SpecialType.System_String)
        {
            return false;
        }

        if (unwrapped.SpecialType == SpecialType.System_Array)
        {
            return true;
        }

        if (unwrapped is not INamedTypeSymbol named)
        {
            return false;
        }

        if (UntypedNonGenericCollectionTypes.Contains(FullName(named.OriginalDefinition)))
        {
            return true;
        }

        if (HasJsonConverter(named))
        {
            return false;
        }

        var implementsNonGenericEnumerable = false;
        foreach (var candidate in SelfAndInterfaces(named))
        {
            if (candidate.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T ||
                FullName(candidate.OriginalDefinition) is
                    "System.Collections.Generic.IDictionary<TKey, TValue>" or
                    "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>")
            {
                return false;
            }

            if (candidate.SpecialType == SpecialType.System_Collections_IEnumerable)
            {
                implementsNonGenericEnumerable = true;
            }
        }

        return implementsNonGenericEnumerable;
    }

    /// <summary>
    /// Describes why <paramref name="type"/> itself is an untyped/dynamic/non-generic container rejected by CRD schemas
    /// and Native AOT codegen, or returns <see langword="null"/>.
    /// </summary>
    public static string? GetUntypedReason(ITypeSymbol type)
    {
        if (type.SpecialType == SpecialType.System_Object)
        {
            return "bare 'object' is not supported; use an explicit type, [JsonPolymorphic] with [JsonDerivedType], " +
                   "JsonElement, JsonNode, JsonObject, UnstructuredObject, [JsonExtensionData], or an explicit [JsonConverter]";
        }

        if (type.TypeKind == TypeKind.Dynamic)
        {
            return "dynamic types are not supported; use an explicit type, [JsonPolymorphic] with [JsonDerivedType], " +
                   "JsonElement, JsonNode, JsonObject, UnstructuredObject, or an explicit [JsonConverter]";
        }

        if (IsUntypedNonGenericCollection(type))
        {
            return $"non-generic untyped collection '{type.ToDisplayString()}' is not supported; " +
                   "use a strongly-typed generic collection (such as List<T> or Dictionary<string, T>), JsonArray, JsonObject, or an explicit [JsonConverter]";
        }

        return null;
    }

    /// <summary>
    /// Searches <paramref name="type"/>, its array elements, tuple elements, and generic type arguments for an untyped/dynamic/non-generic container.
    /// </summary>
    public static string? FindUntypedReason(ITypeSymbol type) => FindUntypedReason(type, 0);

    private static string? FindUntypedReason(ITypeSymbol type, int depth)
    {
        if (depth > MaxTypeArgumentDepth)
        {
            return null;
        }

        var unwrapped = UnwrapNullable(type);
        if (HasJsonConverter(unwrapped))
        {
            return null;
        }

        if (GetUntypedReason(unwrapped) is { } direct)
        {
            return direct;
        }

        foreach (var part in TypeArgumentParts(unwrapped))
        {
            if (FindUntypedReason(part, depth + 1) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    /// <summary>
    /// Describes why System.Text.Json cannot serialize <paramref name="type"/> itself, or returns <see langword="null"/>.
    /// Element types and type arguments are not inspected.
    /// </summary>
    public static string? GetUnsupportedReason(ITypeSymbol type) =>
        GetUntypedReason(type) ?? type switch
        {
            IArrayTypeSymbol { Rank: > 1 } => "multi-dimensional arrays cannot be serialized; use a jagged array or a list of lists",
            { TypeKind: TypeKind.Pointer or TypeKind.FunctionPointer } => "pointers cannot be serialized",
            { TypeKind: TypeKind.Delegate } => "delegates cannot be serialized",
            INamedTypeSymbol exception when SerializableMembers.EnumerateHierarchy(exception).Any(t => FullName(t) == "System.Exception")
                => "Exception.TargetSite requires unreferenced code and cannot be serialized under Native AOT",
            { SpecialType: SpecialType.System_IntPtr or SpecialType.System_UIntPtr } => "native integers cannot be serialized",
            { IsRefLikeType: true } => "ref structs cannot be serialized",
            INamedTypeSymbol named when FullName(named) is "System.Type" or "System.Reflection.TypeInfo" or
                "System.Runtime.Serialization.SerializationInfo" or "System.Threading.CancellationToken" => "the type has no JSON representation",
            _ => null
        };

    private static bool IsAssignableTo(ITypeSymbol candidate, ITypeSymbol target)
    {
        var normalizedCandidate = UnwrapNullable(candidate).WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        var normalizedTarget = UnwrapNullable(target).WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        if (SymbolEqualityComparer.Default.Equals(normalizedCandidate, normalizedTarget))
        {
            return true;
        }

        if (normalizedTarget.TypeKind == TypeKind.Interface)
        {
            return normalizedCandidate.AllInterfaces.Any(i =>
                SymbolEqualityComparer.Default.Equals(
                    i.WithNullableAnnotation(NullableAnnotation.NotAnnotated),
                    normalizedTarget));
        }

        for (var baseType = normalizedCandidate.BaseType; baseType is not null; baseType = baseType.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(
                    baseType.WithNullableAnnotation(NullableAnnotation.NotAnnotated),
                    normalizedTarget))
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<INamedTypeSymbol> SelfAndInterfaces(ITypeSymbol type) =>
        type is INamedTypeSymbol named ? named.AllInterfaces.Prepend(named) : type.AllInterfaces;
}
