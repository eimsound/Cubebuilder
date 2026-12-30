using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using KubeMachinery.Serialization;

namespace KubeMachinery.StructuredMergeDiff;

public sealed record SmdSchema
{
    public required ImmutableArray<TypeDef> Types { get; init; }
}

public record Atom
{
    public Scalar? Scalar { get; init; }
    public List? List { get; init; }
    public Map? Map { get; init; }
}

public sealed record TypeDef : Atom
{
    public required string Name { get; init; }
}

public sealed record TypeRef : Atom
{
    public string? NamedType { get; init; }
    public ElementRelationship? ElementRelationship { get; init; }
    public bool Nullable { get; init; }

    // The wire format flattens inline atoms into their enclosing type reference.
    [JsonIgnore]
    public Atom Inlined
    {
        get => new() { Scalar = Scalar, Map = Map, List = List };
        init => (Scalar, Map, List) = (value.Scalar, value.Map, value.List);
    }
}

public enum Scalar { Numeric, String, Boolean, Untyped }

public enum ElementRelationship
{
    [JsonStringEnumMemberName("separable")] Granular,
    Atomic,
    Associative
}

public sealed record List
{
    public required TypeRef ElementType { get; init; }
    public required ElementRelationship ElementRelationship { get; init; }
    public ImmutableArray<string> Keys { get; init; } = [];
}

public sealed record Map
{
    public ElementRelationship ElementRelationship { get; init; }
    private readonly FrozenDictionary<string, StructField> byName = FrozenDictionary<string, StructField>.Empty;
    public ImmutableArray<StructField> Fields
    {
        get;
        init
        {
            field = value;
            byName = value.ToDictionary(f => f.Name, StringComparer.Ordinal).ToFrozenDictionary(StringComparer.Ordinal);
        }
    } = [];
    public ImmutableArray<Union> Unions { get; init; } = [];
    public TypeRef? ElementType { get; init; }

    public StructField? FindField(string name) => byName.GetValueOrDefault(name);
    internal TypeRef? Child(string name) => FindField(name)?.Type ?? ElementType;
}

public sealed record StructField
{
    public required string Name { get; init; }
    public required TypeRef Type { get; init; }
    public JsonNode? Default { get => field?.DeepClone(); init => field = value?.DeepClone(); }
}

public sealed record Union
{
    public string? Discriminator { get; init; }
    public bool DeduceInvalidDiscriminator { get; init; }
    public required ImmutableArray<UnionField> Fields { get; init; }
}

public sealed record UnionField
{
    public required string FieldName { get; init; }
    public string? DiscriminatorValue { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(SmdSchema))]
internal sealed partial class SmdJsonContext : JsonSerializerContext;

public sealed class TypedParser
{
    private readonly FrozenDictionary<string, TypeDef> definitions;
    public SmdSchema Schema { get; }
    public IReadOnlyList<string> TypeNames { get; }

    public TypedParser(SmdSchema schema)
    {
        Schema = schema;
        TypeNames = schema.Types.Select(t => t.Name).ToImmutableArray();
        definitions = schema.Types.ToDictionary(t => t.Name, StringComparer.Ordinal).ToFrozenDictionary(StringComparer.Ordinal);
    }

    public static TypedParser FromYaml(string yaml) => FromJson(KubeYamlSerializer.YamlToJson(yaml));
    public static TypedParser FromJson(string json) =>
        new(JsonSerializer.Deserialize(json, SmdJsonContext.Default.SmdSchema) ?? throw new JsonException("Missing SMD schema."));

    public TypedParser WithFallback(TypedParser fallback) => new(new SmdSchema
    {
        Types = [.. Schema.Types, .. fallback.Schema.Types.Where(t => !definitions.ContainsKey(t.Name))]
    });

    public ParseableType GetType(string name) => TryGetType(name, out var type)
        ? type : throw new KeyNotFoundException($"No SMD type named '{name}'.");

    public bool TryGetType(string name, [NotNullWhen(true)] out ParseableType? type)
    {
        type = definitions.ContainsKey(name) ? new(this, new TypeRef { NamedType = name }) : null;
        return type != null;
    }

    public Atom Resolve(TypeRef reference)
    {
        Atom atom = reference.NamedType is not { } name ? reference :
            definitions.TryGetValue(name, out var definition) ? definition :
            throw new InvalidOperationException($"Unresolved SMD type '{name}'.");
        if (reference.ElementRelationship is not { } relationship) return atom;
        if (atom.Map is { } map) return atom with { Map = map with { ElementRelationship = relationship } };
        if (atom.List is { } list) return atom with { List = list with { ElementRelationship = relationship } };
        throw new InvalidOperationException("A scalar cannot override elementRelationship.");
    }
}

[Flags]
public enum ValidationOptions { None = 0, AllowDuplicates = 1 }

public sealed record ParseableType(TypedParser Parser, TypeRef TypeRef)
{
    public static ParseableType Deduced { get; } = TypedParser.FromYaml("""
        types:
        - name: __untyped_atomic_
          scalar: untyped
          list: {elementType: {namedType: __untyped_atomic_}, elementRelationship: atomic}
          map: {elementType: {namedType: __untyped_atomic_}, elementRelationship: atomic}
        - name: __untyped_deduced_
          scalar: untyped
          list: {elementType: {namedType: __untyped_atomic_}, elementRelationship: atomic}
          map: {elementType: {namedType: __untyped_deduced_}, elementRelationship: separable}
        """).GetType("__untyped_deduced_");

    public TypedValue FromUnstructured(JsonNode? value, ValidationOptions options = ValidationOptions.None)
    {
        var result = new TypedValue(this, value?.DeepClone());
        result.Validate(options);
        return result;
    }

    public TypedValue FromStructured<T>(T value, ValidationOptions options = ValidationOptions.None) =>
        FromStructured(value!, typeof(T), options);

    public TypedValue FromStructured(object value, Type type, ValidationOptions options = ValidationOptions.None) =>
        FromUnstructured(JsonNode.Parse(KubeJsonSerializer.Serialize(value, type)), options);
}
