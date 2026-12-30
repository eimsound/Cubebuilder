using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.CodeAnalysis;

namespace ControllerTools.Markers;

/// <summary>
/// A candidate member of the JSON contract, including required members that must be checked for visibility.
/// </summary>
internal sealed record SerializableMember(INamedTypeSymbol Owner, ISymbol Symbol, ITypeSymbol Type)
{
    public string Name => Symbol.Name;
    public PropertyMarkerMetadata Metadata => field ??= MarkerExtractor.ExtractPropertyMetadata(Symbol);
    public string JsonName => field ??= Metadata.JsonName ?? JsonNamingPolicy.CamelCase.ConvertName(Name);
    public bool IsExplicitlyRequired => Metadata.HasJsonRequired || Metadata.IsRequiredModifier || Metadata.Validation.MarkedRequired;
    public IParameterSymbol? ConstructorParameter { get; set; }
    public bool IsConstructorBound => ConstructorParameter is not null;
}

/// <summary>
/// Enumerates the members System.Text.Json sees on a type. CRD schemas and generated serializer metadata share this view.
/// </summary>
internal static class SerializableMembers
{
    private static readonly string JsonConstructorName = typeof(JsonConstructorAttribute).FullName!;
    private static readonly string JsonIncludeName = typeof(JsonIncludeAttribute).FullName!;
    private static readonly string JsonIgnoreName = typeof(JsonIgnoreAttribute).FullName!;
    private static readonly string JsonExtensionDataName = typeof(JsonExtensionDataAttribute).FullName!;
    private static readonly string JsonPropertyName = typeof(JsonPropertyNameAttribute).FullName!;
    private static readonly string JsonRequiredName = typeof(JsonRequiredAttribute).FullName!;

    /// <summary>
    /// Returns the most-derived instance properties with a public accessor or <c>[JsonInclude]</c> and <c>[JsonInclude]</c> fields, base types first.
    /// Also includes explicitly required members so that a missing <c>[JsonInclude]</c> cannot bypass validation.
    /// </summary>
    public static IReadOnlyCollection<SerializableMember> Enumerate(INamedTypeSymbol type) => Enumerate(type, null);

    private static IReadOnlyCollection<SerializableMember> Enumerate(INamedTypeSymbol type, List<SerializableMember>? extensions)
    {
        var members = new List<SerializableMember>();
        var clrNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var level in EnumerateHierarchy(type))
        {
            foreach (var symbol in level.GetMembers())
            {
                var memberType = symbol switch
                {
                    IPropertySymbol { IsStatic: false, IsIndexer: false, IsImplicitlyDeclared: false } property => property.Type,
                    IFieldSymbol { IsStatic: false, IsConst: false, IsImplicitlyDeclared: false } field => field.Type,
                    _ => null
                };
                if (memberType is null)
                {
                    continue;
                }

                var member = new SerializableMember(type, symbol, memberType);
                // The STJ generator checks extension declarations even on ignored and hidden members.
                var extension = HasJsonExtensionData(symbol);
                if (extension)
                {
                    extensions?.Add(member);
                }

                var visible = symbol is IPropertySymbol { GetMethod.DeclaredAccessibility: Accessibility.Public }
                    or IPropertySymbol { SetMethod.DeclaredAccessibility: Accessibility.Public } ||
                    HasJsonInclude(symbol);
                if (!visible && !member.IsExplicitlyRequired)
                {
                    continue;
                }

                // A hidden base property with a different JSON name still participates in the STJ contract.
                if (!clrNames.Add(member.Name))
                {
                    var previous = members.FindIndex(m => m.Name == member.Name &&
                        string.Equals(m.JsonName, member.JsonName, StringComparison.OrdinalIgnoreCase));
                    if (previous >= 0)
                    {
                        members[previous] = member;
                        continue;
                    }
                }

                members.Add(member);
            }
        }

        return members;
    }

    /// <summary>The type and its bases (or an interface and its parents), least derived first, excluding <see cref="object"/>.</summary>
    public static IEnumerable<INamedTypeSymbol> EnumerateHierarchy(INamedTypeSymbol type)
    {
        if (type.TypeKind == TypeKind.Interface)
        {
            return type.AllInterfaces.Append(type);
        }

        var levels = new Stack<INamedTypeSymbol>();
        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            levels.Push(current);
        }

        return levels;
    }

    public static bool HasJsonInclude(ISymbol member) => FindAttribute(member, JsonIncludeName) is not null;

    public static bool HasJsonExtensionData(ISymbol member) => FindAttribute(member, JsonExtensionDataName) is not null;

    public static bool HasJsonRequired(ISymbol member) => FindAttribute(member, JsonRequiredName) is not null;

    /// <summary>Returns the effective <see cref="JsonIgnoreCondition"/> if <c>[JsonIgnore]</c> is present, or <see langword="null"/>.</summary>
    public static JsonIgnoreCondition? GetJsonIgnoreCondition(ISymbol member)
    {
        if (FindAttribute(member, JsonIgnoreName) is not { } attribute)
        {
            return null;
        }

        foreach (var (name, value) in attribute.NamedArguments)
        {
            if (name == nameof(JsonIgnoreAttribute.Condition) && value.Value is int condition)
            {
                return (JsonIgnoreCondition)condition;
            }
        }

        return JsonIgnoreCondition.Always;
    }

    /// <summary>True when <paramref name="type"/> is a value type other than <see cref="Nullable{T}"/>.</summary>
    public static bool IsNonNullableValueType(ITypeSymbol type) =>
        type.IsValueType && type.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T;

    /// <summary>True when <paramref name="member"/> carries <c>[JsonRequired]</c> or the C# <c>required</c> modifier.</summary>
    public static bool IsStjRequired(ISymbol member) =>
        HasJsonRequired(member) ||
        member is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true };

    public static bool HasJsonGetter(ISymbol member) => member switch
    {
        IPropertySymbol { GetMethod: { } getter } => getter.DeclaredAccessibility == Accessibility.Public || HasJsonInclude(member),
        IFieldSymbol field => HasJsonInclude(field),
        _ => false
    };

    // STJ collection converters construct the container before adding items. They
    // ignore [JsonConstructor], even when it annotates a different overload.
    public static bool UsesCollectionConstructor(INamedTypeSymbol type) =>
        !type.IsAbstract && type.TypeKind is TypeKind.Class or TypeKind.Struct &&
        type.ContainingNamespace.ToDisplayString() is var ns && ns != "System" &&
        !ns.StartsWith("System.", StringComparison.Ordinal) && !TypeShapes.HasJsonConverter(type) &&
        type.AllInterfaces.Any(i => i.SpecialType == SpecialType.System_Collections_IEnumerable);

    public static IMethodSymbol? DeserializationConstructor(INamedTypeSymbol type)
    {
        var constructors = type.InstanceConstructors;
        var visible = constructors.Where(c => c.DeclaredAccessibility == Accessibility.Public).ToArray();
        if (UsesCollectionConstructor(type))
        {
            return visible.FirstOrDefault(c => c.Parameters.IsEmpty);
        }
        return constructors.FirstOrDefault(c => FindAttribute(c, JsonConstructorName) is not null) ??
            visible.FirstOrDefault(c => c.Parameters.IsEmpty) ??
            (!type.IsValueType && visible.Length == 1 ? visible[0] : null);
    }

    // .NET 11 source generation supports non-public [JsonConstructor] constructors. Otherwise
    // structs use default construction and classes prefer a public parameterless constructor.
    private static string? BindConstructor(INamedTypeSymbol type, IReadOnlyCollection<SerializableMember> members)
    {
        if (type.StaticConstructors.Any(c => FindAttribute(c, JsonConstructorName) is not null))
        {
            return $"[JsonConstructor] cannot be applied to a static constructor on '{type.ToDisplayString()}'";
        }

        var attributed = type.InstanceConstructors.Where(c => FindAttribute(c, JsonConstructorName) is not null).ToList();
        if (attributed.Count > 1)
        {
            return $"'{type.ToDisplayString()}' declares multiple [JsonConstructor] constructors";
        }

        if (type.IsAbstract || type.TypeKind == TypeKind.Interface)
        {
            return null;
        }

        var constructor = DeserializationConstructor(type);
        if (constructor is null)
        {
            return type.IsValueType ? null :
                $"'{type.ToDisplayString()}' needs a public parameterless constructor, a single public constructor, or [JsonConstructor]";
        }

        // STJ matches CLR names even when [JsonPropertyName] renames the JSON property.
        foreach (var parameter in constructor.Parameters)
        {
            if (ContainsDynamic(parameter.Type))
            {
                return $"deserialization constructor parameter '{parameter.Name}' on '{type.ToDisplayString()}' contains dynamic, " +
                       "which System.Text.Json source generation cannot bind safely";
            }
            var matches = members.Where(m =>
                string.Equals(parameter.Name, m.Name, StringComparison.OrdinalIgnoreCase) &&
                SymbolEqualityComparer.Default.Equals(parameter.Type, m.Type)).ToList();
            if (parameter.RefKind != RefKind.None || matches.Count != 1 || HasJsonExtensionData(matches[0].Symbol))
            {
                return $"deserialization constructor parameter '{parameter.Name}' on '{type.ToDisplayString()}' must bind " +
                       "to exactly one property or included field with the same CLR name and type, excluding [JsonExtensionData]";
            }

            if (matches[0].IsConstructorBound)
            {
                return $"multiple deserialization constructor parameters bind to '{type.ToDisplayString()}.{matches[0].Name}'";
            }

            matches[0].ConstructorParameter = parameter;
        }

        return null;
    }

    private static bool ContainsDynamic(ITypeSymbol type) =>
        type.TypeKind == TypeKind.Dynamic || TypeShapes.TypeArgumentParts(type).Any(ContainsDynamic);

    public static bool HasJsonSetter(ISymbol member) => member switch
    {
        IPropertySymbol { SetMethod: { } setter } => setter.DeclaredAccessibility == Accessibility.Public || HasJsonInclude(member),
        IFieldSymbol field => !field.IsReadOnly,
        _ => false
    };

    /// <summary>True when <paramref name="member"/> allows <see langword="null"/> in C# (nullable annotation, NRT-oblivious ref, or <see cref="Nullable{T}"/>).</summary>
    public static bool IsNullableMember(ISymbol member)
    {
        var (type, annotation) = member switch
        {
            IPropertySymbol p => (p.Type, p.NullableAnnotation),
            IFieldSymbol f => (f.Type, f.NullableAnnotation),
            _ => (null, NullableAnnotation.None)
        };
        if (type is null)
        {
            return false;
        }

        return annotation == NullableAnnotation.Annotated ||
               type.NullableAnnotation == NullableAnnotation.Annotated ||
               (type.IsReferenceType && annotation == NullableAnnotation.None) ||
               type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
    }

    /// <summary>True when <c>[JsonIgnore(Condition = ...)]</c> can omit the member on write on the wire.</summary>
    public static bool OmitsValueByIgnoreCondition(JsonIgnoreCondition? condition, ITypeSymbol memberType) =>
        condition is JsonIgnoreCondition.WhenWriting or JsonIgnoreCondition.WhenWritingDefault ||
        (condition == JsonIgnoreCondition.WhenWritingNull && !IsNonNullableValueType(memberType));

    public static (ISymbol Symbol, string Message)? GetWireContractError(
        INamedTypeSymbol type, out IReadOnlyCollection<SerializableMember> members)
    {
        var extensions = new List<SerializableMember>();
        members = Enumerate(type, extensions);
        if (extensions.Count > 1)
        {
            return (extensions[1].Symbol, $"'{type.ToDisplayString()}' declares multiple [JsonExtensionData] members " +
                $"('{extensions[0].Symbol.ToDisplayString()}' and '{extensions[1].Symbol.ToDisplayString()}')");
        }

        if (extensions.Count == 1 && GetExtensionDataError(extensions[0]) is { } extensionError)
        {
            return (extensions[0].Symbol, extensionError);
        }

        if (BindConstructor(type, members) is { } constructorError)
        {
            return (type, constructorError);
        }

        var names = new Dictionary<string, SerializableMember>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in members)
        {
            if (!IsAlwaysIgnored(member.Symbol))
            {
                if (ContainsDynamic(member.Type))
                {
                    return (member.Symbol, $"'{member.Symbol.ToDisplayString()}' contains dynamic types, which are not supported by System.Text.Json source generation");
                }
                NativeAot.Check(TypeShapes.UnwrapNullable(member.Type));
                if (member.Symbol is IPropertySymbol property)
                {
                    if (HasJsonGetter(property))
                    {
                        NativeAot.Check(property.GetMethod);
                    }
                    if (HasJsonSetter(property))
                    {
                        NativeAot.Check(property.SetMethod);
                    }
                }
            }

            if (GetMemberError(member) is { } message)
            {
                return (member.Symbol, message);
            }

            // Check the entire STJ contract before CRD visibility and computed-property filtering.
            if (!member.Metadata.JsonIgnored && (member.Symbol is IPropertySymbol || HasJsonInclude(member.Symbol)) &&
                !names.TryAdd(member.JsonName, member))
            {
                var previous = names[member.JsonName];
                return (member.Symbol, $"JSON property name '{member.JsonName}' on '{member.Symbol.ToDisplayString()}' " +
                    $"collides with '{previous.JsonName}' on '{previous.Symbol.ToDisplayString()}' under case-insensitive matching");
            }
        }

        return null;
    }

    private static string? GetMemberError(SerializableMember candidate)
    {
        var (_, member, memberType) = candidate;
        var required = candidate.IsExplicitlyRequired;
        var condition = candidate.Metadata.JsonIgnoreCondition;
        if (condition is JsonIgnoreCondition.Always or JsonIgnoreCondition.WhenReading && required)
        {
            return $"conflicting wire contract on '{member.Name}': JsonIgnoreCondition.{condition} prevents " +
                   "System.Text.Json from populating a required member during deserialization";
        }

        if (condition == JsonIgnoreCondition.WhenWritingNull && IsNonNullableValueType(memberType))
        {
            return $"[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] is invalid on non-nullable value-type member " +
                   $"'{member.ContainingType.ToDisplayString()}.{member.Name}' of type '{memberType.ToDisplayString()}'; " +
                   "System.Text.Json throws InvalidOperationException at runtime (use JsonIgnoreCondition.WhenWritingDefault or make the type nullable)";
        }

        if (condition == JsonIgnoreCondition.WhenWriting && required)
        {
            return $"conflicting wire contract on '{member.Name}': JsonIgnoreCondition.WhenWriting always omits the member " +
                   "on the wire and cannot be combined with required declarations";
        }

        if (required)
        {
            if (member is IFieldSymbol && !HasJsonInclude(member))
            {
                return $"required field '{candidate.Owner.ToDisplayString()}.{member.Name}' must have [JsonInclude]";
            }

            if (!HasJsonGetter(member))
            {
                return $"required member '{candidate.Owner.ToDisplayString()}.{member.Name}' needs a public getter or [JsonInclude] with a getter";
            }

            if (!HasJsonSetter(member) && !candidate.IsConstructorBound)
            {
                return $"required member '{candidate.Owner.ToDisplayString()}.{member.Name}' needs a public setter, " +
                       "[JsonInclude] with a setter, or a matching deserialization constructor parameter";
            }

            if (OmitsValueByIgnoreCondition(condition, memberType))
            {
                return $"conflicting wire contract on '{member.Name}': [JsonIgnore(Condition = JsonIgnoreCondition.{condition})] omits " +
                       "null/default values on the wire and cannot be combined with required declarations";
            }

            if (IsStjRequired(member) && IsNullableMember(member) && condition != JsonIgnoreCondition.Never)
            {
                return $"conflicting wire contract on '{member.Name}': nullable required member '{member.ContainingType.ToDisplayString()}.{member.Name}' " +
                       $"of type '{memberType.ToDisplayString()}' omits null values under DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull " +
                       "and fails round-trip deserialization; make the member non-nullable or add [JsonIgnore(Condition = JsonIgnoreCondition.Never)]";
            }
        }

        return null;
    }

    private static string? GetExtensionDataError(SerializableMember member)
    {
        var subject = $"[JsonExtensionData] member '{member.Symbol.ToDisplayString()}'";
        if (member.IsExplicitlyRequired)
        {
            return $"{subject} cannot be required because its entries are flattened into the enclosing JSON object";
        }

        if (member.Symbol is IFieldSymbol && !HasJsonInclude(member.Symbol))
        {
            return $"{subject} must have [JsonInclude] because System.Text.Json does not include fields by default";
        }

        if (!HasJsonGetter(member.Symbol) || !HasJsonSetter(member.Symbol) ||
            GetJsonIgnoreCondition(member.Symbol) is JsonIgnoreCondition.Always or JsonIgnoreCondition.WhenReading or JsonIgnoreCondition.WhenWriting)
        {
            return $"{subject} must be readable and writable by System.Text.Json to round-trip unknown properties";
        }

        if (FindAttribute(member.Symbol, JsonPropertyName) is not null)
        {
            return $"{subject} cannot use [JsonPropertyName] because it has no independent property in the generated schema";
        }

        if (TypeShapes.FindUnresolved(member.Type) is { } unresolved)
        {
            return $"{subject} references type '{unresolved.ToDisplayString()}' which could not be resolved";
        }

        return TypeShapes.IsValidExtensionDataType(member.Type) ? null :
            $"{subject} of type '{member.Type.ToDisplayString()}' is invalid; use 'JsonObject', " +
            "'IDictionary<string, JsonElement>', 'IDictionary<string, object?>', or a concrete implementation with a public parameterless constructor";
    }

    /// <summary>True for <c>[JsonIgnore]</c> without a condition or with <see cref="JsonIgnoreCondition.Always"/>.</summary>
    public static bool IsAlwaysIgnored(ISymbol member) => GetJsonIgnoreCondition(member) == JsonIgnoreCondition.Always;

    private static AttributeData? FindAttribute(ISymbol member, string fullName) =>
        member.GetAttributes().FirstOrDefault(a => a.AttributeClass is { } type && TypeShapes.FullName(type) == fullName);
}
