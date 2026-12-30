using System.Text.Json;
using System.Text.Json.Nodes;

namespace KubeMachinery.StructuredMergeDiff;

public sealed class SmdValidationException(FieldPath path, string detail)
    : ArgumentException($"{path}: {detail}")
{
    public FieldPath Path { get; } = path;
}

/// <summary>Schema-bound JSON. Inputs and returned DOMs are isolated from the owned snapshot.</summary>
public sealed partial class TypedValue
{
    private readonly JsonNode? value;
    public ParseableType Type { get; }
    public JsonNode? Value => value?.DeepClone();

    internal TypedValue(ParseableType type, JsonNode? value) => (Type, this.value) = (type, value);

    private Atom Resolve(TypeRef reference) => Type.Parser.Resolve(reference);

    public void Validate(ValidationOptions options = ValidationOptions.None) =>
        Validate(value, Type.TypeRef, new(), options);

    private void Validate(JsonNode? node, TypeRef reference, FieldPath path, ValidationOptions options)
    {
        var atom = Resolve(reference);
        if (atom is { Scalar: null, Map: null, List: null })
            throw new SmdValidationException(path, "invalid atom");
        switch (node)
        {
            case null:
                return;
            case JsonObject obj when atom.Map is { } map:
                foreach (var (key, child) in obj)
                {
                    var field = path.Append(PathElement.Field(key));
                    var type = map.Child(key) ?? throw new SmdValidationException(field, "field not declared in schema");
                    Validate(child, type, field, options);
                }
                foreach (var union in map.Unions) ValidateUnion(obj, union, path);
                return;
            case JsonArray items when atom.List is { } list:
                var seen = new HashSet<PathElement>();
                for (int i = 0; i < items.Count; i++)
                {
                    var part = list.ElementRelationship == ElementRelationship.Associative
                        ? Selector(list, items[i], path.Append(PathElement.Index(i))) : PathElement.Index(i);
                    if (!options.HasFlag(ValidationOptions.AllowDuplicates) && !seen.Add(part))
                        throw new SmdValidationException(path, $"duplicate entries for key {part}");
                    Validate(items[i], list.ElementType, path.Append(part), options);
                }
                return;
            case JsonValue scalar when atom.Scalar is { } kind:
                if (kind == Scalar.Untyped || kind == Scalar.String && scalar.GetValueKind() == JsonValueKind.String ||
                    kind == Scalar.Numeric && scalar.GetValueKind() == JsonValueKind.Number ||
                    kind == Scalar.Boolean && scalar.GetValueKind() is JsonValueKind.True or JsonValueKind.False) return;
                break;
        }
        throw new SmdValidationException(path,
            $"expected {atom.Scalar?.ToString() ?? (atom.Map != null ? "map" : "list")}, got {node.GetValueKind()}");
    }

    private static void ValidateUnion(JsonObject obj, Union union, FieldPath path)
    {
        UnionField? selected = null;
        foreach (var field in union.Fields)
        {
            if (obj[field.FieldName] is null) continue;
            if (selected != null) throw new SmdValidationException(path,
                $"fields {selected.FieldName} and {field.FieldName} are mutually exclusive");
            selected = field;
        }
        if (union.Discriminator is not { } name || obj[name] is not { } discriminator) return;
        if (discriminator.GetValueKind() != JsonValueKind.String)
            throw new SmdValidationException(path, $"discriminator {name} must be a string");
        if (selected != null && discriminator.GetValue<string>() != selected.DiscriminatorValue && !union.DeduceInvalidDiscriminator)
            throw new SmdValidationException(path, $"discriminator {name} does not match {selected.FieldName}");
    }

    private PathElement Selector(List list, JsonNode? item, FieldPath path)
    {
        if (list.Keys.IsEmpty)
        {
            if (item is not JsonValue) throw new SmdValidationException(path, "expected non-null scalar set element");
            return PathElement.Value(item);
        }
        if (item is not JsonObject obj) throw new SmdValidationException(path, "expected associative list map element");
        var map = Resolve(list.ElementType).Map;
        var key = new JsonObject();
        foreach (var name in list.Keys)
        {
            if (obj.TryGetPropertyValue(name, out var field)) key.Add(name, field?.DeepClone());
            else if (map?.FindField(name)?.Default is { } fallback) key.Add(name, fallback.DeepClone());
        }
        // Partial keys are distinct from complete keys in v7.
        if (key.Count == 0) throw new SmdValidationException(path, $"missing all list keys ({string.Join(", ", list.Keys)})");
        return PathElement.Key(key);
    }

    private ILookup<PathElement, JsonNode?> Group(List list, JsonArray items, FieldPath path) =>
        items.ToLookup(item => Selector(list, item, path));

    public FieldSet ToFieldSet()
    {
        var set = new FieldSet();
        Collect(value, Type.TypeRef, new(), set);
        return set;
    }

    private void Collect(JsonNode? node, TypeRef reference, FieldPath path, FieldSet output)
    {
        var atom = Resolve(reference);
        if (node is JsonObject obj && atom.Map is { ElementRelationship: not ElementRelationship.Atomic } map)
        {
            foreach (var (key, child) in obj)
            {
                var field = map.FindField(key);
                var nested = path.Append(PathElement.Field(key));
                if (child is null or JsonObject { Count: 0 } || field == null) output.Insert(nested);
                Collect(child, field?.Type ?? map.ElementType!, nested, output);
            }
        }
        else if (node is JsonArray items && atom.List is { ElementRelationship: ElementRelationship.Associative } list)
        {
            foreach (var group in Group(list, items, path))
            {
                var nested = path.Append(group.Key);
                output.Insert(nested);
                // Repeated keys are a single indivisible field on the live object.
                if (group.Count() == 1) Collect(group.Single(), list.ElementType, nested, output);
            }
        }
        else output.Insert(path);
    }

    public FieldSet ReconcileFieldSetWithSchema(FieldSet fields) => fields.Transform(Type, collapseAtomic: true);
    public TypedValue RemoveItems(FieldSet items) => new(Type, Select(value, Type.TypeRef, items.Root, false));
    public TypedValue ExtractItems(FieldSet items) => new(Type, Select(value, Type.TypeRef, items.Root, true));

    private JsonNode? Select(JsonNode? node, TypeRef reference, FieldSet.Node fields, bool extract)
    {
        if (node is null or JsonValue) return node?.DeepClone();
        var atom = Resolve(reference);
        if (node is JsonObject { Count: > 0 } obj && atom.Map is { ElementRelationship: not ElementRelationship.Atomic } map)
        {
            var result = new JsonObject();
            foreach (var (key, child) in obj)
            {
                if (!fields.Children.TryGetValue(PathElement.Field(key), out var subset))
                {
                    if (!extract) result.Add(key, child?.DeepClone());
                    continue;
                }
                if (!extract && subset.Member) continue;
                result.Add(key, Select(child, map.Child(key)!, subset, extract));
            }
            return result.Count == 0 ? null : result;
        }
        if (node is JsonArray { Count: > 0 } items && atom.List is { ElementRelationship: ElementRelationship.Associative } list)
        {
            var result = new JsonArray();
            foreach (var child in items)
            {
                var key = Selector(list, child, new());
                if (!fields.Children.TryGetValue(key, out var subset))
                {
                    if (!extract) result.Add(child?.DeepClone());
                    continue;
                }
                if (!extract && subset.Member) continue;
                var selected = subset.Children.Count == 0 ? child?.DeepClone() :
                    Select(child, list.ElementType, subset, extract);
                if (extract && selected is JsonObject entry && child is JsonObject source)
                {
                    foreach (var name in list.Keys)
                        if (!entry.ContainsKey(name) && source.TryGetPropertyValue(name, out var field))
                            entry.Add(name, field?.DeepClone());
                }
                result.Add(selected);
            }
            return result.Count == 0 ? null : result;
        }
        // Empty collections and atomic containers keep their original shape on extraction.
        return extract ? node.DeepClone() : null;
    }
}
