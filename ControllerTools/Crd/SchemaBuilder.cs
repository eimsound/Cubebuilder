using System.Text;
using System.Text.Json.Serialization;
using ControllerTools.Loader;
using ControllerTools.Markers;
using Microsoft.CodeAnalysis;

namespace ControllerTools.Crd;

/// <summary>
/// Options controlling OpenAPI v3.0 schema generation.
/// </summary>
public sealed class SchemaBuilderOptions
{
    /// <summary>
    /// Optional maximum description length. <c>0</c> drops all descriptions; <see langword="null"/> or negative means unlimited.
    /// </summary>
    public int? MaxDescLen { get; set; }

    /// <summary>
    /// If true, skips non-public members included by [JsonInclude] (default false).
    /// </summary>
    public bool IgnoreUnexportedFields { get; set; }

    /// <summary>
    /// Allows IEEE-754 floating-point types (<c>float</c>, <c>double</c>, <c>Half</c>) in CRD schemas (default false).
    /// </summary>
    public bool AllowDangerousTypes { get; set; }

    /// <summary>
    /// Emits upstream's allow-listed <c>name</c>, <c>namespace</c>, <c>labels</c>, <c>annotations</c>, <c>finalizers</c>
    /// schema for nested <c>V1ObjectMeta</c> fields when true (default false).
    /// </summary>
    public bool GenerateEmbeddedObjectMeta { get; set; }
}

/// <summary>
/// Generates Kubernetes-compatible OpenAPI v3.0 structural schemas from Roslyn <see cref="ITypeSymbol"/>s,
/// honoring C# attributes, <c>System.ComponentModel.DataAnnotations</c>, <c>System.Text.Json</c>,
/// XML doc <c>&lt;summary&gt;</c> comments, and <c>+kubebuilder:validation:*</c> marker comments.
/// </summary>
public sealed class SchemaBuilder
{
    private const string PreserveUnknownFields = "x-kubernetes-preserve-unknown-fields";
    private const string IntOrString = "x-kubernetes-int-or-string";

    private enum ObjectLocation { Root, Status, Nested }

    /// <summary>Bounds schema nesting for types that never repeat, such as <c>Node&lt;T&gt;</c> containing <c>Node&lt;List&lt;T&gt;&gt;</c>.</summary>
    private const int MaxDepth = 64;

    /// <summary>
    /// Bounds how often one generic definition may contain itself with different type arguments. Such types can branch at every level,
    /// so <see cref="MaxDepth"/> alone would still allow exponential growth.
    /// </summary>
    private const int MaxGenericNesting = 8;

    private const string DefaultApiVersionDescription =
        "APIVersion defines the versioned schema of this representation of an object.";

    private const string DefaultKindDescription =
        "Kind is a string value representing the REST resource this object represents.";

    private const string ResourceQuantityPattern =
        @"^(\+|-)?(([0-9]+(\.[0-9]*)?)|(\.[0-9]+))(([KMGTPE]i)|[numkMGTPE]|([eE](\+|-)?(([0-9]+(\.[0-9]*)?)|(\.[0-9]+))))?$";

    private static readonly Dictionary<string, string> RootFieldDescriptions = new(StringComparer.Ordinal)
    {
        ["apiVersion"] = DefaultApiVersionDescription,
        ["kind"] = DefaultKindDescription
    };

    private readonly SchemaBuilderOptions _options;
    private readonly LoadedCompilation? _loaded;

    /// <param name="options">Generation options.</param>
    /// <param name="loaded">Supplies directory-level field defaults and the hint shown for unresolved types.</param>
    public SchemaBuilder(SchemaBuilderOptions? options = null, LoadedCompilation? loaded = null)
    {
        _options = options ?? new SchemaBuilderOptions();
        _loaded = loaded;
    }

    /// <summary>
    /// Builds the OpenAPI v3.0 root schema dictionary for a Kubernetes CustomResource type.
    /// </summary>
    public Dictionary<string, object?> BuildRootSchema(INamedTypeSymbol rootType, TypeMarkerMetadata typeMeta)
    {
        ArgumentNullException.ThrowIfNull(rootType);
        ArgumentNullException.ThrowIfNull(typeMeta);
        NativeAot.CheckWireType(rootType, _loaded?.Compilation);

        foreach (var level in SerializableMembers.EnumerateHierarchy(rootType))
        {
            _loaded?.ValidateSymbolAttributes(level);
        }

        var walk = new TypeWalk(rootType);
        if (!TypeShapes.IsKnownBuiltInConvertedType(rootType) &&
            TypeShapes.GetJsonConverterError(rootType, rootType, walk.HostAssembly) is { } rootConverterError)
        {
            throw walk.Site.Error($"{rootConverterError}.");
        }

        if (TypeShapes.HasJsonConverter(rootType))
        {
            throw walk.Site.Error("A CRD root cannot use [JsonConverter]. It must serialize as a Kubernetes object with apiVersion, kind and metadata.");
        }

        walk.Visited.Add(rootType.WithNullableAnnotation(NullableAnnotation.NotAnnotated));

        var schema = Schema(("type", "object"));
        if (TypeShapes.HasJsonPolymorphic(rootType))
        {
            ValidateDerivedSchemas(rootType, walk);
            schema[PreserveUnknownFields] = true;
        }

        ApplyDescription(schema, typeMeta.Description);
        AddMembers(schema, rootType, walk, ObjectLocation.Root);

        // The API server requires these on every custom resource, whether or not the CLR type declares them.
        var properties = (Dictionary<string, object?>)schema["properties"]!;
        foreach (var name in RootFieldDescriptions.Keys)
        {
            properties.TryAdd(name, Schema(("type", "string")));
        }

        properties.TryAdd("metadata", Schema(("type", "object")));
        foreach (var (name, description) in RootFieldDescriptions)
        {
            if (properties[name] is Dictionary<string, object?> field && !field.ContainsKey("description"))
            {
                ApplyDescription(field, description);
            }
        }

        SchemaConstraints.Apply(schema, typeMeta.Validation, walk.Site);
        return (Dictionary<string, object?>)SortKeys(schema)!;
    }

    /// <summary>
    /// Builds an OpenAPI v3.0 schema dictionary for any Roslyn <see cref="ITypeSymbol"/>.
    /// </summary>
    public Dictionary<string, object?> BuildTypeSchema(ITypeSymbol typeSymbol)
    {
        ArgumentNullException.ThrowIfNull(typeSymbol);
        return (Dictionary<string, object?>)SortKeys(BuildTypeSchema(typeSymbol, new TypeWalk(typeSymbol)))!;
    }

    private Dictionary<string, object?> BuildTypeSchema(ITypeSymbol typeSymbol, TypeWalk walk, ObjectLocation location = ObjectLocation.Nested)
    {
        var type = TypeShapes.UnwrapNullable(typeSymbol).WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        UnresolvedTypes.ThrowIfUnresolved(type, walk.Site.Path, walk.Site.Declaration, _loaded?.ResolutionHint);
        NativeAot.CheckWireType(type, _loaded?.Compilation);
        // The single root status object has different field defaults even if its CLR type also appears in spec.
        if (location != ObjectLocation.Status && walk.SchemaCache.TryGetValue(type, out var cached))
        {
            return CloneSchema(cached);
        }

        if (TypeShapes.GetUnsupportedReason(type) is { } reason)
        {
            throw walk.Site.Error($"type '{type.ToDisplayString()}' is not supported in a CRD schema: {reason}.");
        }

        if (TypeShapes.FindUntypedReason(type) is { } untypedReason)
        {
            throw walk.Site.Error($"type '{type.ToDisplayString()}' is not supported in a CRD schema: {untypedReason}.");
        }

        var cutoffsBefore = walk.Cutoffs;
        if (BuildKnownTypeSchema(type, walk.Site) is { } known)
        {
            walk.SchemaCache[type] = CloneSchema(known);
            return known;
        }

        // Recursion must be stopped before looking at dictionaries and sequences: `class Tree : Dictionary<string, Tree>` is both.
        var definition = type.OriginalDefinition;
        var isUserType = type is INamedTypeSymbol && !IsFrameworkCollection(type);
        var nesting = walk.GenericNesting.GetValueOrDefault(definition);
        if (walk.Depth >= MaxDepth || nesting >= MaxGenericNesting || (isUserType && !walk.Visited.Add(type)))
        {
            walk.Cutoffs++;
            return BuildOpaqueSchema(type);
        }

        walk.Depth++;
        if (isUserType)
        {
            walk.GenericNesting[definition] = nesting + 1;
        }

        try
        {
            var built = isUserType
                ? BuildUserTypeSchema((INamedTypeSymbol)type, walk, location)
                : BuildCollectionSchema(type, walk) ?? BuildOpaqueSchema(type);
            if (location != ObjectLocation.Status && walk.Cutoffs == cutoffsBefore)
            {
                walk.SchemaCache[type] = CloneSchema(built);
            }

            return built;
        }
        finally
        {
            walk.Depth--;
            if (isUserType)
            {
                walk.GenericNesting[definition] = nesting;
                walk.Visited.Remove(type);
            }
        }
    }

    private static bool IsFrameworkCollection(ITypeSymbol type) =>
        TypeShapes.IsSupportedFrameworkCollectionInterface(type) ||
        (type.ContainingNamespace?.ToDisplayString() is { } ns &&
         (ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal)) &&
         !(type.TypeKind == TypeKind.Interface || type.IsAbstract) &&
         (TypeShapes.TryGetDictionaryValueType(type, out _) || TypeShapes.TryGetSequenceElementType(type, out _)));

    /// <summary>Accepts any content while keeping the JSON kind (array or object) that the type serializes to.</summary>
    private static Dictionary<string, object?> BuildOpaqueSchema(ITypeSymbol type) =>
        !TypeShapes.TryGetDictionaryValueType(type, out _) && TypeShapes.TryGetSequenceElementType(type, out _)
            ? Schema(("items", Schema((PreserveUnknownFields, true))), ("type", "array"))
            : Schema(("type", "object"), (PreserveUnknownFields, true));

    private Dictionary<string, object?>? BuildCollectionSchema(ITypeSymbol type, TypeWalk walk)
    {
        if (TypeShapes.TryGetDictionaryTypes(type, out var keyType, out var valueType))
        {
            UnresolvedTypes.ThrowIfUnresolved(keyType, walk.Site.Path, walk.Site.Declaration, _loaded?.ResolutionHint);
            if (TypeShapes.GetDictionaryKeyError(keyType, walk.HostAssembly) is { } keyError)
            {
                throw walk.Site.Error($"{keyError}.");
            }

            return Schema(("additionalProperties", BuildTypeSchema(valueType, walk)), ("type", "object"));
        }

        return TypeShapes.TryGetSequenceElementType(type, out var elementType)
            ? Schema(("items", BuildTypeSchema(elementType, walk)), ("type", "array"))
            : null;
    }

    private IReadOnlyList<ITypeSymbol> ValidatedDerivedTypes(INamedTypeSymbol type, SchemaSite site)
    {
        var derivedTypes = TypeShapes.GetJsonDerivedTypes(type);
        foreach (var derived in derivedTypes)
        {
            UnresolvedTypes.ThrowIfUnresolved(derived, site.Path, site.Declaration, _loaded?.ResolutionHint);
        }

        if (TypeShapes.ValidatePolymorphicContract(type) is { } error)
        {
            throw site.Error($"{error}.");
        }

        return derivedTypes;
    }

    private void ValidateDerivedSchemas(INamedTypeSymbol type, TypeWalk walk)
    {
        foreach (var derived in ValidatedDerivedTypes(type, walk.Site))
        {
            // A concrete base can register itself to give base instances their own discriminator.
            if (!SymbolEqualityComparer.Default.Equals(derived, type))
            {
                _ = BuildTypeSchema(derived, walk);
            }
        }
    }

    private Dictionary<string, object?> BuildUserTypeSchema(INamedTypeSymbol type, TypeWalk walk, ObjectLocation location)
    {
        UnresolvedTypes.ThrowIfBaseUnresolved(type, _loaded?.ResolutionHint);
        foreach (var level in SerializableMembers.EnumerateHierarchy(type))
        {
            _loaded?.ValidateSymbolAttributes(level);
        }

        if (!TypeShapes.IsKnownBuiltInConvertedType(type) &&
            TypeShapes.GetJsonConverterError(type, type, walk.HostAssembly) is { } typeConverterError)
        {
            throw walk.Site.Error($"{typeConverterError}.");
        }

        var metadata = MarkerExtractor.ExtractTypeMetadata(type);
        var typeSite = new SchemaSite(type, walk.Site.Path);
        Dictionary<string, object?> schema;
        if (type.TypeKind == TypeKind.Enum)
        {
            schema = BuildEnumSchema(type, metadata.Validation, typeSite);
        }
        else if (TypeShapes.HasJsonConverter(type) && !TypeShapes.IsKnownBuiltInConvertedType(type))
        {
            schema = ConvertedSchema(metadata.Validation);
        }
        else if (TypeShapes.RequiresPolymorphicContract(type))
        {
            ValidateDerivedSchemas(type, walk);
            if (metadata.Validation.Schemaless == true)
            {
                schema = Schema((PreserveUnknownFields, true));
            }
            else if (metadata.Validation.IntOrString == true)
            {
                schema = SchemaConstraints.IntOrStringSchema();
            }
            else
            {
                schema = Schema(("type", "object"), (PreserveUnknownFields, true));
                AddMembers(schema, type, walk, location);
            }
        }
        else if (metadata.Validation.Schemaless == true || metadata.Validation.IntOrString == true)
        {
            ValidateWireSerializable(type, walk.Site, walk);
            schema = metadata.Validation.Schemaless == true
                ? Schema((PreserveUnknownFields, true))
                : SchemaConstraints.IntOrStringSchema();
        }
        else if (BuildCollectionSchema(type, walk) is { } collection)
        {
            schema = collection;
        }
        else
        {
            schema = Schema(("type", "object"));
            AddMembers(schema, type, walk, location);
        }

        ApplyDescription(schema, metadata.Description);
        SchemaConstraints.Apply(schema, metadata.Validation, typeSite);
        return schema;
    }

    // A custom converter controls the entire wire value. CLR members say nothing about
    // its JSON shape, so only an explicit schema contract can narrow the accepted values.
    private static Dictionary<string, object?> ConvertedSchema(ValidationMarkerInfo validation, ValidationMarkerInfo? member = null)
    {
        if (member?.IntOrString == true || validation.IntOrString == true)
        {
            return SchemaConstraints.IntOrStringSchema();
        }

        var explicitType = member?.Type ?? validation.Type;
        return string.IsNullOrEmpty(explicitType)
            ? Schema((PreserveUnknownFields, true))
            : Schema(("type", explicitType));
    }

    private static Dictionary<string, object?> BuildEnumSchema(
        INamedTypeSymbol type, ValidationMarkerInfo validation, SchemaSite site,
        ISymbol? member = null, ValidationMarkerInfo? memberValidation = null)
    {
        if (validation.Schemaless == true || memberValidation?.Schemaless == true)
        {
            return Schema((PreserveUnknownFields, true));
        }

        var format = TypeShapes.GetEnumWireFormat(type, member);
        var explicitType = memberValidation?.Type ?? validation.Type;
        if (format == EnumWireFormat.Custom && string.IsNullOrEmpty(explicitType) &&
            validation.EnumValues is not { Count: > 0 } && memberValidation?.EnumValues is not { Count: > 0 })
        {
            throw site.Error($"custom enum converter for '{type.ToDisplayString()}' requires an explicit " +
                "+kubebuilder:validation:Enum, Type or Schemaless contract.");
        }

        if (validation.IntOrString == true || memberValidation?.IntOrString == true)
        {
            return SchemaConstraints.IntOrStringSchema();
        }

        if (!string.IsNullOrEmpty(explicitType) || format == EnumWireFormat.Custom)
        {
            return Schema(("type", explicitType ?? "string"));
        }

        var numeric = format == EnumWireFormat.Number;
        var schema = Schema(("type", numeric ? "integer" : "string"));
        // A list of individual flags would reject combinations, including numeric bitmasks.
        if (TypeShapes.IsFlagsEnum(type))
        {
            return schema;
        }

        if (numeric)
        {
            // Unsigned 32-bit values need int64. OpenAPI has no signed format covering all ulong values.
            if (type.EnumUnderlyingType?.SpecialType is { } underlying && underlying != SpecialType.System_UInt64)
            {
                schema["format"] = underlying is SpecialType.System_Int64 or SpecialType.System_UInt32 ? "int64" : "int32";
            }
        }

        var values = type.GetMembers().OfType<IFieldSymbol>()
            .Where(f => f.HasConstantValue)
            .Select(f => numeric ? SchemaValues.NormalizeScalar(f.ConstantValue!) : MarkerExtractor.GetEnumMemberName(f))
            .Distinct()
            .ToList();
        if (values.Count > 0)
        {
            schema["enum"] = values;
        }

        return schema;
    }

    private void AddMembers(Dictionary<string, object?> schema, INamedTypeSymbol type, TypeWalk walk, ObjectLocation location)
    {
        var properties = new Dictionary<string, object?>(StringComparer.Ordinal);
        var required = new List<string>();
        var immutableFields = new List<string>();

        foreach (var member in ValidatedMembers(type, walk.Site))
        {
            _loaded?.ValidateSymbolAttributes(member.Symbol);
            var memberSite = new SchemaSite(member.Symbol, $"{walk.Site.Path}.{member.Name}");
            ValidateStjMember(member, memberSite, walk.HostAssembly);
            if (!IsIncluded(member, memberSite))
            {
                continue;
            }

            var metadata = member.Metadata;
            if (metadata.JsonIgnored)
            {
                continue;
            }

            var parent = walk.Site;
            walk.Site = memberSite;
            UnresolvedTypes.ThrowIfUnresolved(member.Type, walk.Site.Path, member.Symbol, _loaded?.ResolutionHint);
            ValidateOptionalityContract(member, metadata, walk.Site);

            if (metadata.IsExtensionData)
            {
                // System.Text.Json flattens the dictionary into the enclosing object, so the property itself never appears.
                schema[PreserveUnknownFields] = true;
            }
            else
            {
                var jsonName = member.JsonName;
                properties.Add(jsonName, BuildMemberSchema(member, metadata, walk, location == ObjectLocation.Root, jsonName));

                if (IsRequired(member, metadata, location))
                {
                    required.Add(jsonName);
                }

                if (metadata.Validation.IsImmutable)
                {
                    immutableFields.Add(jsonName);
                }
            }

            walk.Site = parent;
        }

        if (properties.Count > 0 || location == ObjectLocation.Root)
        {
            schema["properties"] = properties;
        }

        if (required.Count > 0)
        {
            required.Sort(StringComparer.Ordinal);
            schema["required"] = required;
        }

        // Optional immutable fields also need a parent-level CEL rule preventing deletion once set (ref/controller-tools/pkg/crd/schema.go:703-714).
        foreach (var fieldName in immutableFields)
        {
            if (required.Contains(fieldName, StringComparer.Ordinal))
            {
                continue;
            }

            SchemaConstraints.AddValidationRule(schema, new XValidationRuleInfo
            {
                Rule = $"!has(oldSelf.{fieldName}) || has(self.{fieldName})",
                Message = $"field {fieldName} is immutable once set"
            });
        }
    }

    private Dictionary<string, object?> BuildMemberSchema(
        SerializableMember member,
        PropertyMarkerMetadata metadata,
        TypeWalk walk,
        bool isRootLevel,
        string jsonName)
    {
        if (!metadata.HasJsonConverter && isRootLevel && jsonName == "metadata" &&
            TypeShapes.FullName(TypeShapes.UnwrapNullable(member.Type)) == "k8s.Models.V1ObjectMeta")
        {
            // Root-level metadata MUST be strictly { type: object } in Kubernetes CRDs
            return Schema(("type", "object"));
        }

        var unwrappedMemberType = TypeShapes.UnwrapNullable(member.Type);
        var location = isRootLevel && jsonName == "status" ? ObjectLocation.Status : ObjectLocation.Nested;
        var hasConverter = metadata.HasJsonConverter || TypeShapes.HasJsonConverter(unwrappedMemberType);
        var isAbstractOrInterface = IsAbstractOrInterfaceNonCollection(unwrappedMemberType);
        Dictionary<string, object?> schema;
        if (metadata.HasJsonConverter && unwrappedMemberType.TypeKind != TypeKind.Enum)
        {
            // The member converter defines its own wire shape, even for Kubernetes built-ins.
            schema = ConvertedSchema(metadata.Validation);
        }
        else if (hasConverter && !TypeShapes.IsKnownBuiltInConvertedType(unwrappedMemberType))
        {
            // A property converter takes precedence over the type converter. Keep this
            // schema outside the type cache shared by other members of the same type.
            if (unwrappedMemberType is INamedTypeSymbol named)
            {
                _loaded?.ValidateSymbolAttributes(named);
                var typeMeta = MarkerExtractor.ExtractTypeMetadata(named);
                schema = named.TypeKind == TypeKind.Enum
                    ? BuildEnumSchema(named, typeMeta.Validation, walk.Site, member.Symbol, metadata.Validation)
                    : ConvertedSchema(typeMeta.Validation, metadata.Validation);
                ApplyDescription(schema, typeMeta.Description);
                SchemaConstraints.Apply(schema, typeMeta.Validation, new SchemaSite(named, walk.Site.Path));
            }
            else
            {
                schema = ConvertedSchema(metadata.Validation);
            }
        }
        else if (isAbstractOrInterface)
        {
            schema = BuildTypeSchema(member.Type, walk, location);
            if (metadata.Validation.Schemaless == true)
            {
                schema = Schema((PreserveUnknownFields, true));
            }
            else if (metadata.Validation.IntOrString == true)
            {
                schema = SchemaConstraints.IntOrStringSchema();
            }
        }
        else if (metadata.Validation.Schemaless == true)
        {
            if (!hasConverter)
            {
                ValidateWireSerializable(member.Type, walk.Site, walk);
            }

            schema = Schema((PreserveUnknownFields, true));
        }
        else if (metadata.Validation.IntOrString == true)
        {
            if (!hasConverter)
            {
                ValidateWireSerializable(member.Type, walk.Site, walk);
            }

            schema = SchemaConstraints.IntOrStringSchema();
        }
        else if (!string.IsNullOrEmpty(metadata.Validation.Type) && hasConverter)
        {
            schema = Schema(("type", metadata.Validation.Type));
        }
        else
        {
            schema = BuildTypeSchema(member.Type, walk, location);
        }

        // The property description overrides the type description when present.
        ApplyDescription(schema, metadata.Description);
        if (metadata.IsNullableAnnotation &&
            metadata.JsonIgnoreCondition == JsonIgnoreCondition.Never &&
            metadata.Validation.Nullable is null)
        {
            schema["nullable"] = true;
        }

        SchemaConstraints.Apply(schema, metadata.Validation, walk.Site, member);
        return schema;
    }

    private static bool IsAbstractOrInterfaceNonCollection(ITypeSymbol memberType)
    {
        var unwrapped = TypeShapes.UnwrapNullable(memberType);
        return (unwrapped.TypeKind == TypeKind.Interface || unwrapped.IsAbstract) &&
               !IsFrameworkCollection(unwrapped) &&
               TypeShapes.FullName(unwrapped) is not ("System.Text.Json.Nodes.JsonNode" or "System.Text.Json.Nodes.JsonValue");
    }

    private static IReadOnlyCollection<SerializableMember> ValidatedMembers(INamedTypeSymbol type, SchemaSite site)
    {
        if (SerializableMembers.GetWireContractError(type, out var members) is { } error)
        {
            var path = error.Symbol is INamedTypeSymbol ? site.Path : $"{site.Path}.{error.Symbol.Name}";
            throw new SchemaSite(error.Symbol, path).Error($"{error.Message}.");
        }

        return members;
    }

    private static void ValidateStjMember(SerializableMember member, SchemaSite site, IAssemblySymbol? hostAssembly)
    {
        if (!SerializableMembers.IsAlwaysIgnored(member.Symbol) &&
            TypeShapes.GetMemberConverterError(member, hostAssembly) is { } converterError)
        {
            throw site.Error($"{converterError}.");
        }
    }

    private bool IsIncluded(SerializableMember member, SchemaSite site)
    {
        // Extension data describes the enclosing JSON object and never adds a named property.
        if (member.Metadata.IsExtensionData)
        {
            return true;
        }

        if (_options.IgnoreUnexportedFields && member.Symbol.DeclaredAccessibility != Accessibility.Public)
        {
            if (SerializableMembers.HasJsonInclude(member.Symbol) && member.IsExplicitlyRequired)
            {
                throw site.Error($"Required non-public [JsonInclude] member '{member.Name}' is mandatory on the JSON wire " +
                    "and cannot be omitted under ignoreUnexportedFields=true. Make the member public or set crd:ignoreUnexportedFields=false.");
            }

            return false;
        }

        if (SerializableMembers.HasJsonInclude(member.Symbol))
        {
            return true;
        }

        // Other getter-only properties are computed state that clients cannot set.
        return member.Symbol is not IPropertySymbol { SetMethod: null } ||
               (member.IsConstructorBound && SerializableMembers.HasJsonGetter(member.Symbol));
    }

    private static void ValidateOptionalityContract(SerializableMember member, PropertyMarkerMetadata metadata, SchemaSite site)
    {
        var val = metadata.Validation;
        var isExplicitlyOptional = val.MarkedOptional;
        if (isExplicitlyOptional && member.IsExplicitlyRequired)
        {
            throw site.Error(
                "conflicting optionality declarations: cannot combine optional markers (+optional / Optional = true / Required = false) " +
                "with required declarations (C# 'required', [JsonRequired], [Required], +required, +k8s:required, or Required = true).");
        }

        if ((metadata.HasJsonRequired || metadata.IsRequiredModifier) &&
            metadata.IsNullableAnnotation &&
            metadata.JsonIgnoreCondition == JsonIgnoreCondition.Never &&
            val.Nullable == false)
        {
            throw site.Error(
                $"conflicting wire contract on '{member.Name}': nullable required member with [JsonIgnore(Condition = JsonIgnoreCondition.Never)] " +
                "emits null on the wire and cannot specify Nullable = false.");
        }
    }

    private bool IsRequired(SerializableMember member, PropertyMarkerMetadata metadata, ObjectLocation location)
    {
        // KubernetesClient's reference annotations do not encode metav1.Condition's wire requirements.
        if (TypeShapes.IsCondition(member.Owner))
        {
            return member.JsonName is "lastTransitionTime" or "message" or "reason" or "status" or "type";
        }

        var validation = metadata.Validation;
        if (validation.MarkedOptional)
        {
            return false;
        }

        if (member.IsExplicitlyRequired)
        {
            return true;
        }

        // Standard Kubernetes root fields (apiVersion, kind, metadata, spec, status) are optional unless explicitly marked required.
        if (location == ObjectLocation.Root)
        {
            return false;
        }

        if (!SerializableMembers.HasJsonGetter(member.Symbol))
        {
            return false;
        }

        // Server-defaulted fields and fields omitted on the wire by [JsonIgnore(Condition = ...)] are optional unless explicitly marked required.
        if (validation.HasDefault || member.ConstructorParameter?.HasExplicitDefaultValue == true ||
            SerializableMembers.OmitsValueByIgnoreCondition(metadata.JsonIgnoreCondition, member.Type))
        {
            return false;
        }

        var dirMarkers = _loaded?.GetDirectoryMarkersForType(member.Symbol.ContainingType);
        if (dirMarkers?.FieldsOptional == true)
        {
            return false;
        }

        if (dirMarkers?.FieldsRequired == true)
        {
            return true;
        }

        // Independent SSA managers may populate different fields of status. Nested values
        // (including associative list items) still use the normal requiredness rules.
        return location != ObjectLocation.Status && !metadata.IsNullableAnnotation;
    }

    internal Dictionary<string, object?>? BuildKnownTypeSchema(ITypeSymbol type, SchemaSite site)
    {
        switch (type.SpecialType)
        {
            case SpecialType.System_String:
            case SpecialType.System_Char:
                return Schema(("type", "string"));

            case SpecialType.System_Boolean:
                return Schema(("type", "boolean"));

            case SpecialType.System_SByte:
            case SpecialType.System_Byte:
            case SpecialType.System_Int16:
            case SpecialType.System_UInt16:
            case SpecialType.System_Int32:
                return Schema(("format", "int32"), ("type", "integer"));

            case SpecialType.System_Int64:
                return Schema(("format", "int64"), ("type", "integer"));

            case SpecialType.System_UInt32:
            case SpecialType.System_UInt64:
                // OpenAPI int32/int64 formats are signed and would overflow for unsigned max values.
                return Schema(("type", "integer"));

            case SpecialType.System_Single:
            case SpecialType.System_Double:
                return BuildFloatingPointSchema(type, site);

            case SpecialType.System_Decimal:
                return Schema(("type", "number"));

            case SpecialType.System_DateTime:
                return Schema(("format", "date-time"), ("type", "string"));
        }

        if (TypeShapes.IsByteArray(type))
        {
            return Schema(("format", "byte"), ("type", "string"));
        }

        switch (TypeShapes.FullName(type))
        {
            case "System.DateTimeOffset":
                return Schema(("format", "date-time"), ("type", "string"));

            case "System.DateOnly":
                return Schema(("format", "date"), ("type", "string"));

            case "System.TimeOnly":
            case "System.TimeSpan":
            case "System.Version":
                return Schema(("type", "string"));

            case "System.Guid":
                return Schema(("format", "uuid"), ("type", "string"));

            case "System.Uri":
                return Schema(("format", "uri"), ("type", "string"));

            case "System.Memory<byte>":
            case "System.ReadOnlyMemory<byte>":
                return Schema(("format", "byte"), ("type", "string"));

            case "System.Half":
                return BuildFloatingPointSchema(type, site);

            case "System.Int128":
            case "System.UInt128":
                return Schema(("type", "integer"));

            case "System.Text.Json.JsonElement":
            case "System.Text.Json.JsonDocument":
            case "System.Text.Json.Nodes.JsonNode":
            case "System.Text.Json.Nodes.JsonValue":
                return Schema((PreserveUnknownFields, true));

            case "k8s.Models.V1ObjectMeta":
                return _options.GenerateEmbeddedObjectMeta
                    ? BuildEmbeddedObjectMetaSchema()
                    : Schema(("type", "object"), (PreserveUnknownFields, true));

            case "System.Text.Json.Nodes.JsonObject":
            case "KubeMachinery.Schema.UnstructuredObject":
                return Schema(("type", "object"), (PreserveUnknownFields, true));

            case "k8s.Models.IntOrString":
            case "k8s.Models.IntstrIntOrString":
            case "IntstrIntOrString":
                return SchemaConstraints.IntOrStringSchema();

            case "k8s.Models.ResourceQuantity":
                var quantity = SchemaConstraints.IntOrStringSchema();
                quantity["pattern"] = ResourceQuantityPattern;
                return quantity;

            default:
                return null;
        }
    }

    private Dictionary<string, object?> BuildFloatingPointSchema(ITypeSymbol type, SchemaSite site) =>
        _options.AllowDangerousTypes
            ? Schema(("type", "number"))
            : throw site.Error(
                $"found floating-point type '{type.ToDisplayString()}', the usage of which is highly discouraged in Kubernetes CRDs " +
                "because support for them varies across languages. Serialize it as a string or ResourceQuantity instead, " +
                "or re-run with crd:allowDangerousTypes=true.");

    private static Dictionary<string, object?> BuildEmbeddedObjectMetaSchema() => Schema(
        ("properties", Schema(
            ("annotations", Schema(("additionalProperties", Schema(("type", "string"))), ("type", "object"))),
            ("finalizers", Schema(("items", Schema(("type", "string"))), ("type", "array"))),
            ("labels", Schema(("additionalProperties", Schema(("type", "string"))), ("type", "object"))),
            ("name", Schema(("type", "string"))),
            ("namespace", Schema(("type", "string"))))),
        ("type", "object"));

    private static Dictionary<string, object?> CloneSchema(Dictionary<string, object?> source)
    {
        var copy = new Dictionary<string, object?>(source.Count, StringComparer.Ordinal);
        foreach (var (key, value) in source)
        {
            copy[key] = CloneSchemaValue(value);
        }

        return copy;
    }

    private static object? CloneSchemaValue(object? value) => value switch
    {
        Dictionary<string, object?> map => CloneSchema(map),
        List<object?> list => list.Select(CloneSchemaValue).ToList(),
        _ => value
    };

    private static Dictionary<string, object?> Schema(params ReadOnlySpan<(string Key, object? Value)> entries)
    {
        var schema = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in entries)
        {
            schema[key] = value;
        }

        return schema;
    }

    /// <summary>Orders all object keys alphabetically, which is how upstream controller-gen writes manifests.</summary>
    private static object? SortKeys(object? value) => value switch
    {
        Dictionary<string, object?> map => map
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .ToDictionary(kv => kv.Key, kv => SortKeys(kv.Value), StringComparer.Ordinal),
        List<object?> list => list.Select(SortKeys).ToList(),
        _ => value
    };

    private void ApplyDescription(Dictionary<string, object?> schema, string? description)
    {
        if (_options.MaxDescLen == 0)
        {
            schema.Remove("description");
            return;
        }

        if (TruncateDescription(description) is { Length: > 0 } text)
        {
            schema["description"] = text;
        }
    }

    /// <summary>
    /// Ensures a type whose OpenAPI schema was overridden by <c>Schemaless</c> or <c>IntOrString</c> (without a member/type
    /// <c>[JsonConverter]</c>) can still be serialized and deserialized by System.Text.Json at run time.
    /// </summary>
    private void ValidateWireSerializable(ITypeSymbol typeSymbol, SchemaSite site, TypeWalk walk, int depth = 0)
    {
        var type = TypeShapes.UnwrapNullable(typeSymbol).WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        UnresolvedTypes.ThrowIfUnresolved(type, site.Path, site.Declaration, _loaded?.ResolutionHint);
        NativeAot.CheckWireType(type, _loaded?.Compilation);
        if (depth > MaxDepth || TypeShapes.ExceedsTypeArgumentDepth(type))
        {
            var display = type.ToDisplayString();
            if (display.Length > 80)
            {
                display = display[..80] + "...";
            }

            throw site.Error(
                $"type '{display}' nests type arguments without end; a generic type must not contain itself with " +
                "larger type arguments, because System.Text.Json cannot generate serializer metadata for it.");
        }

        if (!TypeShapes.IsKnownBuiltInConvertedType(type) &&
            TypeShapes.GetJsonConverterError(type, type, walk.HostAssembly) is { } typeConverterError)
        {
            throw site.Error($"{typeConverterError}.");
        }

        if (TypeShapes.HasJsonConverter(type) || !walk.WireVisited.Add(type))
        {
            return;
        }

        if (TypeShapes.GetUnsupportedReason(type) is { } reason)
        {
            throw site.Error($"type '{type.ToDisplayString()}' is not supported in a CRD schema: {reason}.");
        }

        if (TypeShapes.FindUntypedReason(type) is { } untypedReason)
        {
            throw site.Error($"type '{type.ToDisplayString()}' is not supported in a CRD schema: {untypedReason}.");
        }

        if (IsKnownWireScalarOrPayload(type))
        {
            return;
        }

        if (type is INamedTypeSymbol namedContainer)
        {
            UnresolvedTypes.ThrowIfBaseUnresolved(namedContainer, _loaded?.ResolutionHint);
            foreach (var level in SerializableMembers.EnumerateHierarchy(namedContainer))
            {
                _loaded?.ValidateSymbolAttributes(level);
            }

            if (TypeShapes.RequiresPolymorphicContract(namedContainer) &&
                !TypeShapes.IsSupportedFrameworkCollectionInterface(namedContainer))
            {
                foreach (var derived in ValidatedDerivedTypes(namedContainer, site))
                {
                    ValidateWireSerializable(derived, site, walk, depth + 1);
                }

                ValidateWireMembers(namedContainer, site, walk, depth);
                return;
            }
        }

        if (TypeShapes.TryGetDictionaryTypes(type, out var keyType, out var valueType))
        {
            UnresolvedTypes.ThrowIfUnresolved(keyType, site.Path, site.Declaration, _loaded?.ResolutionHint);
            if (TypeShapes.GetDictionaryKeyError(keyType, walk.HostAssembly) is { } keyError)
            {
                throw site.Error($"{keyError}.");
            }

            ValidateWireSerializable(valueType, site, walk, depth + 1);
            return;
        }

        if (TypeShapes.TryGetSequenceElementType(type, out var elementType))
        {
            ValidateWireSerializable(elementType, site, walk, depth + 1);
            return;
        }

        if (type is not INamedTypeSymbol named || named.TypeKind == TypeKind.Enum || IsSystemNamespace(named))
        {
            return;
        }

        ValidateWireMembers(named, site, walk, depth);
    }

    private void ValidateWireMembers(INamedTypeSymbol named, SchemaSite site, TypeWalk walk, int depth)
    {
        foreach (var member in ValidatedMembers(named, site))
        {
            _loaded?.ValidateSymbolAttributes(member.Symbol);
            var memberSite = new SchemaSite(member.Symbol, $"{site.Path}.{member.Name}");
            ValidateStjMember(member, memberSite, walk.HostAssembly);
            if (!IsIncluded(member, memberSite))
            {
                continue;
            }

            var memberMeta = member.Metadata;
            if (memberMeta.JsonIgnored)
            {
                continue;
            }

            UnresolvedTypes.ThrowIfUnresolved(member.Type, memberSite.Path, member.Symbol, _loaded?.ResolutionHint);
            ValidateOptionalityContract(member, memberMeta, memberSite);
            if (!memberMeta.IsExtensionData && !memberMeta.HasJsonConverter)
            {
                ValidateWireSerializable(member.Type, memberSite, walk, depth + 1);
            }
        }
    }

    private static bool IsSystemNamespace(INamedTypeSymbol type) =>
        type.ContainingNamespace?.ToDisplayString() is { } ns &&
        (ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal));

    private static bool IsKnownWireScalarOrPayload(ITypeSymbol type)
    {
        if (type.SpecialType is (>= SpecialType.System_Boolean and <= SpecialType.System_String)
                or SpecialType.System_DateTime ||
            TypeShapes.IsByteArray(type))
        {
            return true;
        }

        return TypeShapes.FullName(type) is
            "System.DateTimeOffset" or "System.DateOnly" or "System.TimeOnly" or "System.TimeSpan" or "System.Version"
            or "System.Guid" or "System.Uri" or "System.Memory<byte>" or "System.ReadOnlyMemory<byte>"
            or "System.Half" or "System.Int128" or "System.UInt128"
            or "System.Text.Json.JsonElement" or "System.Text.Json.JsonDocument"
            or "System.Text.Json.Nodes.JsonNode" or "System.Text.Json.Nodes.JsonValue" or "System.Text.Json.Nodes.JsonObject"
            or "k8s.Models.V1ObjectMeta" or "KubeMachinery.Schema.UnstructuredObject"
            or "k8s.Models.IntOrString" or "k8s.Models.IntstrIntOrString" or "IntstrIntOrString"
            or "k8s.Models.ResourceQuantity";
    }

    /// <summary>Mutable state of one depth-first walk over a type graph.</summary>
    private sealed class TypeWalk(ISymbol root)
    {
        // A cached schema includes converter accessibility checks for this root's serializer context.
        public IAssemblySymbol? HostAssembly { get; } = root.ContainingAssembly;
        public Dictionary<ITypeSymbol, Dictionary<string, object?>> SchemaCache { get; } = new(NullabilityAwareTypeComparer.Instance);
        public HashSet<ITypeSymbol> WireVisited { get; } = new(NullabilityAwareTypeComparer.Instance);
        public HashSet<ITypeSymbol> Visited { get; } = new(NullabilityAwareTypeComparer.Instance);
        public Dictionary<ITypeSymbol, int> GenericNesting { get; } = new(SymbolEqualityComparer.Default);
        public int Depth { get; set; }
        public int Cutoffs { get; set; }
        public SchemaSite Site { get; set; } = new(root, root.Name);
    }

    private string? TruncateDescription(string? description) =>
        TruncateDescription(description, _options.MaxDescLen);

    /// <summary>
    /// Truncates <paramref name="description"/> matching upstream <c>pkg/crd/desc_visitor.go</c>:
    /// negative or <see langword="null"/> <paramref name="maxDescLen"/> leaves descriptions untouched;
    /// <c>0</c> drops descriptions; positive values measure UTF-8 byte length while preserving complete UTF-8 rune boundaries,
    /// chopping at the last Unicode <c>Sentence_Terminal</c> (<c>STerm</c>) after index 0, otherwise at the last Unicode
    /// <c>White_Space</c> after index 0 plus <c>"..."</c>, otherwise at the UTF-8 byte boundary plus <c>"..."</c>.
    /// </summary>
    internal static string? TruncateDescription(string? description, int? maxDescLen)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return null;
        }

        if (maxDescLen is null or < 0)
        {
            return description;
        }

        var maxLen = maxDescLen.Value;
        if (maxLen == 0)
        {
            return string.Empty;
        }

        if (Encoding.UTF8.GetByteCount(description) <= maxLen)
        {
            return description;
        }

        var charOffset = 0;
        var byteOffset = 0;
        var lastSentenceTerminalEnd = -1;
        var lastWhiteSpaceStart = -1;

        foreach (var rune in description.EnumerateRunes())
        {
            var runeBytes = rune.Utf8SequenceLength;
            if (byteOffset + runeBytes > maxLen)
            {
                break;
            }

            var runeChars = rune.Utf16SequenceLength;
            if (byteOffset > 0)
            {
                if (IsSentenceTerminal(rune))
                {
                    lastSentenceTerminalEnd = charOffset + runeChars;
                }

                if (Rune.IsWhiteSpace(rune))
                {
                    lastWhiteSpaceStart = charOffset;
                }
            }

            byteOffset += runeBytes;
            charOffset += runeChars;
        }

        if (lastSentenceTerminalEnd > 0)
        {
            return description[..lastSentenceTerminalEnd];
        }

        if (lastWhiteSpaceStart > 0)
        {
            return description[..lastWhiteSpaceStart] + "...";
        }

        return description[..charOffset] + "...";
    }

    /// <summary>Unicode <c>Sentence_Terminal</c> (<c>STerm</c>) property from Unicode <c>PropList.txt</c>, matching Go's <c>unicode.STerm</c>.</summary>
    private static bool IsSentenceTerminal(Rune rune) => rune.Value switch
    {
        0x0021 or 0x002E or 0x003F => true, // '!', '.', '?'
        0x0589 or >= 0x061D and <= 0x061F or 0x06D4 or >= 0x0700 and <= 0x0702 or 0x07F9 => true,
        0x0837 or 0x0839 or 0x083D or 0x083E or 0x0964 or 0x0965 => true,
        0x104A or 0x104B or 0x1362 or 0x1367 or 0x1368 or 0x166E or 0x1735 or 0x1736 => true,
        0x1803 or 0x1809 or 0x1944 or 0x1945 or >= 0x1AA8 and <= 0x1AAB => true,
        0x1B5A or 0x1B5B or 0x1B5E or 0x1B5F or 0x1B7D or 0x1B7E or 0x1C3B or 0x1C3C or 0x1C7E or 0x1C7F => true,
        0x203C or 0x203D or >= 0x2047 and <= 0x2049 or 0x2E2E or 0x2E3C or 0x2E53 or 0x2E54 => true,
        0x3002 or 0xA4FF or 0xA60E or 0xA60F or 0xA6F3 or 0xA6F7 or 0xA876 or 0xA877 or 0xA8CE or 0xA8CF => true,
        0xA92F or 0xA9C8 or 0xA9C9 or >= 0xAA5D and <= 0xAA5F or 0xAAF0 or 0xAAF1 or 0xABEB => true,
        0xFE52 or 0xFE56 or 0xFE57 or 0xFF01 or 0xFF0E or 0xFF1F or 0xFF61 => true,
        0x10A56 or 0x10A57 or >= 0x10F55 and <= 0x10F59 or >= 0x10F86 and <= 0x10F89 => true,
        0x11047 or 0x11048 or >= 0x110BE and <= 0x110C1 or >= 0x11141 and <= 0x11143 => true,
        0x111C5 or 0x111C6 or 0x111CD or 0x111DE or 0x111DF or 0x11238 or 0x11239 or 0x1123B or 0x1123C or 0x112A9 => true,
        0x1144B or 0x1144C or 0x115C2 or 0x115C3 or >= 0x115C9 and <= 0x115D7 => true,
        0x11641 or 0x11642 or >= 0x1173C and <= 0x1173E or 0x11944 or 0x11946 => true,
        0x11A42 or 0x11A43 or 0x11A9B or 0x11A9C or 0x11C41 or 0x11C42 or 0x11EF7 or 0x11EF8 or 0x11F43 or 0x11F44 => true,
        0x16A6E or 0x16A6F or 0x16AF5 or 0x16B37 or 0x16B38 or 0x16B44 or 0x16E98 or 0x1BC9F or 0x1DA88 => true,
        _ => false
    };
}
