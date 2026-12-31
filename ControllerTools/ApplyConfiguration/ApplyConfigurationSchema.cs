using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ControllerTools.Crd;
using ControllerTools.Markers;
using KubeMachinery.Serialization;
using KubeMachinery.StructuredMergeDiff;
using Microsoft.CodeAnalysis;

namespace ControllerTools.ApplyConfiguration;

/// <summary>
/// Builds the unflattened schema used for managed fields. References follow source wire
/// contracts even when an external package supplies the corresponding apply builder.
/// </summary>
internal sealed class ApplyConfigurationSchema
{
    private static readonly ApplySchemaJsonContext JsonContext = new(new JsonSerializerOptions(ApplySchemaJsonContext.Default.Options)
    {
        Converters =
        {
            new JsonStringEnumConverter<Scalar>(JsonNamingPolicy.CamelCase),
            new JsonStringEnumConverter<ElementRelationship>(JsonNamingPolicy.CamelCase)
        }
    });
    private static readonly SchemaBuilder KnownTypes = new(new() { AllowDangerousTypes = true });
    private static readonly Dictionary<string, string> BuiltIns = IndexBuiltIns();
    private readonly List<TypeDef> _definitions = [];
    private readonly HashSet<string> _visited = new(StringComparer.Ordinal);
    private readonly HashSet<string> _roots = new(StringComparer.Ordinal);

    private static Dictionary<string, string> IndexBuiltIns()
    {
        // KubernetesClient uses V1PodSpec for unique names and Corev1Event,
        // Eventsv1Event, etc. when the version and kind alone are ambiguous.
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in BuiltInSmdSchema.Parser.TypeNames)
        {
            if (!name.StartsWith("io.k8s.", StringComparison.Ordinal)) continue;
            var parts = name.Split('.');
            var shortName = parts[^2] + parts[^1];
            if (!names.TryAdd(shortName, name)) ambiguous.Add(shortName);
            names[parts[^3] + shortName] = name;
        }
        foreach (var key in ambiguous) names.Remove(key);
        return names;
    }

    public string Build(IReadOnlyList<GeneratedApplyTypeInfo> types)
    {
        var roots = types.Where(t => t.IsRoot).Select(t => t.SourceType).ToList();
        foreach (var root in roots) _roots.Add(TypeShapes.FullName(root));
        foreach (var root in roots) Define(root, MarkerExtractor.ExtractTypeMetadata(root).Validation);

        var schema = new SmdSchema
        {
            Types = [.. _definitions.OrderBy(d => d.Name, StringComparer.Ordinal),
                     .. ParseableType.Deduced.Parser.Schema.Types]
        };
        return JsonSerializer.Serialize(schema, JsonContext.SmdSchema);
    }

    private string Define(INamedTypeSymbol type, ValidationMarkerInfo validation, bool preserveUnknown = false)
    {
        var fullName = TypeShapes.FullName(type);
        // A property can open a normally closed type. Give that variant its own
        // reference so recursive edges terminate and sibling properties stay closed.
        var name = preserveUnknown && validation.PreserveUnknownFields != true ? fullName + "#open" : fullName;
        if (!_visited.Add(name)) return name;

        var fields = new List<StructField>();
        var open = preserveUnknown || validation.PreserveUnknownFields == true;
        var isRoot = _roots.Contains(fullName);
        if (isRoot)
        {
            fields.Add(new() { Name = "apiVersion", Type = new() { Scalar = Scalar.String } });
            fields.Add(new() { Name = "kind", Type = new() { Scalar = Scalar.String } });
            fields.Add(new() { Name = "metadata", Type = BuiltIn("V1ObjectMeta") });
        }

        var members = new List<SerializableMember>();
        foreach (var member in SerializableMembers.Enumerate(type))
        {
            if (!SerializableMembers.HasJsonGetter(member.Symbol) ||
                member.Metadata.JsonIgnoreCondition is JsonIgnoreCondition.Always or JsonIgnoreCondition.WhenWriting)
                continue;
            if (member.Metadata.IsExtensionData)
            {
                open = true;
                continue;
            }
            if (isRoot && member.JsonName is "apiVersion" or "kind" or "metadata") continue;

            members.Add(member);
            fields.Add(new()
            {
                Name = member.JsonName,
                Type = Reference(member.Type, member.Metadata.Validation, member),
                Default = DefaultValue(member)
            });
        }

        _definitions.Add(new TypeDef
        {
            Name = name,
            Map = new Map
            {
                Fields = [.. fields],
                Unions = Unions(type, members),
                ElementType = open || fields.Count == 0 ? Untyped() : null,
                ElementRelationship = Relationship(validation) ?? ElementRelationship.Granular
            }
        });
        return name;
    }

    // kube-openapi uses the serialized field name for lookup and the declared
    // member name as its discriminator value.
    private static ImmutableArray<Union> Unions(INamedTypeSymbol type,
        IReadOnlyCollection<SerializableMember> members)
    {
        var wholeType = MarkerExtractor.GetSymbolCommentMarkers(type).Any(m => m.Name == "union");
        string? discriminator = null;
        var choices = new List<UnionField>();
        foreach (var member in members)
        {
            var markers = MarkerExtractor.GetSymbolCommentMarkers(member.Symbol);
            var tag = markers.FirstOrDefault(m => m.Name == "unionDiscriminator");
            if (!wholeType && tag == null && !markers.Any(m => m.Name == "unionMember")) continue;
            if (tag != null)
            {
                if (discriminator != null) throw tag.Error("multiple union discriminators");
                discriminator = member.JsonName;
            }
            else
            {
                choices.Add(new() { FieldName = member.JsonName, DiscriminatorValue = member.Name });
            }
        }
        if (choices.Count == 0) return [];
        return [new Union
        {
            Discriminator = discriminator,
            Fields = [.. choices.OrderBy(f => f.FieldName, StringComparer.Ordinal)]
        }];
    }

    private static JsonNode? DefaultValue(SerializableMember member)
    {
        var validation = member.Metadata.Validation;
        var value = validation.DefaultValue;
        if (!validation.HasDefault && member.Symbol.GetAttributes().FirstOrDefault(a =>
                a.AttributeClass?.ToDisplayString() == "System.ComponentModel.DefaultValueAttribute")
            is { ConstructorArguments: [var argument] })
        {
            value = MarkerExtractor.ExtractTypedConstantValue(argument, member.Symbol);
        }
        if (value is null) return null;
        return value is ulong number ? JsonValue.Create(number)
            : JsonNode.Parse(KubeJsonSerializer.Serialize(SchemaValues.NormalizeScalar(value)));
    }

    private static ElementRelationship? Relationship(ValidationMarkerInfo? validation) =>
        (validation?.StructType ?? validation?.MapType) switch
        {
            "atomic" => ElementRelationship.Atomic,
            "granular" => ElementRelationship.Granular,
            null => null,
            var value => throw new InvalidOperationException($"unknown map type '{value}'")
        };

    private static TypeRef Untyped(ElementRelationship? relationship = null) =>
        new() { NamedType = relationship == ElementRelationship.Atomic ? "__untyped_atomic_" : "__untyped_deduced_" };

    private static TypeRef BuiltIn(string model, ElementRelationship? relationship = null)
    {
        var name = BuiltIns[model];
        if (!BuiltInSmdSchema.Parser.TryGetType(name, out _))
            throw new InvalidOperationException($"No built-in SMD definition for '{model}'.");
        return new() { NamedType = name, ElementRelationship = relationship };
    }

    private TypeRef Reference(ITypeSymbol source, ValidationMarkerInfo? property = null, SerializableMember? member = null)
    {
        var type = TypeShapes.UnwrapNullable(source);
        if (TypeShapes.ExceedsTypeArgumentDepth(type)) return Untyped();
        var fullName = TypeShapes.FullName(type);
        var named = type as INamedTypeSymbol;
        var validation = named is null ? null : MarkerExtractor.ExtractTypeMetadata(named).Validation;
        var relationship = Relationship(property);
        var topology = relationship ?? Relationship(validation);

        if (property?.Schemaless == true || validation?.Schemaless == true ||
            type.SpecialType == SpecialType.System_Object || type.TypeKind == TypeKind.Dynamic ||
            fullName is "System.Text.Json.JsonElement" or "System.Text.Json.JsonDocument" or
                "System.Text.Json.Nodes.JsonNode" or "System.Text.Json.Nodes.JsonObject" or
                "System.Text.Json.Nodes.JsonArray" or "System.Text.Json.Nodes.JsonValue" or
                "KubeMachinery.Schema.UnstructuredObject")
            return Untyped(topology);

        if (property?.IntOrString == true || validation?.IntOrString == true ||
            fullName is "k8s.Models.IntOrString" or "k8s.Models.IntstrIntOrString")
            return new() { Scalar = Scalar.Untyped };
        if (named?.ContainingNamespace.ToDisplayString() == "k8s.Models" && BuiltIns.ContainsKey(named.Name))
            return BuiltIn(named.Name, relationship);

        var known = KnownTypes.BuildKnownTypeSchema(type, new SchemaSite(type, fullName));
        switch (property?.Type ?? validation?.Type ?? known?.GetValueOrDefault("type"))
        {
            case "boolean": return new() { Scalar = Scalar.Boolean };
            case "integer" or "number": return new() { Scalar = Scalar.Numeric };
            case "string": return new() { Scalar = Scalar.String };
        }
        if (named is { TypeKind: TypeKind.Enum })
            return new() { Scalar = TypeShapes.GetEnumWireFormat(named, member?.Symbol) == EnumWireFormat.Number
                ? Scalar.Numeric : Scalar.String };
        if (member?.Metadata.HasJsonConverter == true || TypeShapes.HasJsonConverter(type) ||
            TypeShapes.HasJsonPolymorphic(type))
            return Untyped(topology);

        if (TypeShapes.TryGetDictionaryValueType(type, out var value))
        {
            return new()
            {
                Map = new Map
                {
                    ElementType = Reference(value),
                    ElementRelationship = topology ?? ElementRelationship.Granular
                }
            };
        }
        if (TypeShapes.TryGetSequenceElementType(type, out var element))
        {
            if ((property?.Type ?? validation?.Type) == "object") return Untyped(topology);
            var (listType, keys) = ListTopology.Resolve(member, property, validation?.ListType, validation?.ListMapKeys);
            if (listType == "map" && keys is not { Count: > 0 })
                throw new SchemaSite(member?.Symbol ?? type, member?.Name ?? fullName)
                    .Error("missing map keys for listType=map. Specify at least one listMapKey.");
            return new()
            {
                List = new KubeMachinery.StructuredMergeDiff.List
                {
                    ElementType = Reference(element, property?.Items ?? validation?.Items),
                    ElementRelationship = listType switch
                    {
                        "set" or "map" => ElementRelationship.Associative,
                        null or "atomic" => ElementRelationship.Atomic,
                        _ => throw new InvalidOperationException($"unknown list type '{listType}'")
                    },
                    Keys = listType == "map" && keys != null ? [.. keys.Distinct(StringComparer.Ordinal)] : []
                }
            };
        }

        if (named is null) return Untyped(topology);
        var name = Define(named, validation!, property?.PreserveUnknownFields == true);
        return new() { NamedType = name, ElementRelationship = relationship };
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(SmdSchema))]
internal sealed partial class ApplySchemaJsonContext : JsonSerializerContext;
