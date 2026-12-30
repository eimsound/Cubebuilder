using System.Text.Json.Nodes;

namespace KubeMachinery.StructuredMergeDiff;

public sealed class Comparison
{
    public FieldSet Added { get; } = new();
    public FieldSet Modified { get; } = new();
    public FieldSet Removed { get; } = new();
    public bool Same => Added.IsEmpty && Modified.IsEmpty && Removed.IsEmpty;
}

public sealed partial class TypedValue
{
    private void RequireSameType(TypedValue other)
    {
        if (Type != other.Type) throw new ArgumentException("Expected values of the same type and schema.", nameof(other));
    }

    public TypedValue Merge(TypedValue pso)
    {
        RequireSameType(pso);
        pso.Validate();
        return new(Type, Merge(value, pso.value, Type.TypeRef, new()));
    }

    private JsonNode? Merge(JsonNode? left, JsonNode? right, TypeRef reference, FieldPath path)
    {
        var atom = Resolve(reference);
        if (atom.Map is { ElementRelationship: not ElementRelationship.Atomic } map && right is JsonObject or null)
        {
            var lhs = left as JsonObject;
            if (right is not JsonObject rhs) return lhs is { Count: > 0 } ? lhs.DeepClone() : null;
            var result = lhs?.DeepClone().AsObject() ?? new JsonObject();
            foreach (var (key, child) in rhs)
                result[key] = Merge(lhs?[key], child, map.Child(key)!, path.Append(PathElement.Field(key)));
            foreach (var union in map.Unions) MergeUnion(result, lhs, rhs, union, path);
            return result;
        }
        if (atom.List is { ElementRelationship: ElementRelationship.Associative } list && left is JsonArray { Count: > 0 } items)
        {
            if (right is null) return items.DeepClone();
            if (right is JsonArray patch) return MergeList(items, patch, list, path);
        }
        return right?.DeepClone();
    }

    // schema.Union gives an explicit discriminator change precedence over
    // siblings inherited from the live object. Otherwise ambiguity is an error.
    private static void MergeUnion(JsonObject result, JsonObject? live, JsonObject patch, Union union, FieldPath path)
    {
        var discriminator = union.Discriminator;
        if (discriminator != null && patch[discriminator] is { } updated)
        {
            var supplied = updated.GetValue<string>();
            var selected = union.DeduceInvalidDiscriminator
                ? union.Fields.FirstOrDefault(f => patch[f.FieldName] != null)?.DiscriminatorValue ?? supplied
                : supplied;
            if (selected != supplied || !JsonNode.DeepEquals(updated, live?[discriminator]))
            {
                result[discriminator] = selected;
                foreach (var field in union.Fields)
                    if (field.DiscriminatorValue != selected) result.Remove(field.FieldName);
                return;
            }
        }

        UnionField? remaining = null;
        foreach (var field in union.Fields)
        {
            if (result[field.FieldName] == null) continue;
            if (remaining != null) throw new SmdValidationException(path,
                $"fields {remaining.FieldName} and {field.FieldName} are mutually exclusive");
            remaining = field;
        }
        if (discriminator != null && remaining?.DiscriminatorValue is { } inferred)
            result[discriminator] = inferred;
    }

    // Port of typed/merge.go visitListItems. A shared key anchors the live-only
    // elements before it. Shared keys themselves follow the patch's order.
    private JsonArray MergeList(JsonArray live, JsonArray patch, List list, FieldPath path)
    {
        var left = live.Select(child => Selector(list, child, path)).ToArray();
        var right = patch.Select(child => Selector(list, child, path)).ToArray();
        var groups = Enumerable.Range(0, left.Length).ToLookup(i => left[i]);
        var incoming = right.ToHashSet();
        var shared = new Queue<PathElement>(right.Where(groups.Contains));
        var merged = new HashSet<PathElement>();
        var result = new JsonArray();
        int i = 0, j = 0;
        while (i < left.Length || j < right.Length)
        {
            if (i < left.Length)
            {
                var key = left[i];
                if (j < right.Length && key == right[j]) i++;
                else if (!incoming.Contains(key))
                {
                    result.Add(live[i++]?.DeepClone());
                    continue;
                }
                else if (j < right.Length && shared.TryPeek(out var next) && key != next)
                {
                    i++;
                    continue;
                }
                else if (merged.Contains(key)) i++;
            }
            if (j == right.Length) continue;
            var selector = right[j];
            var matches = groups[selector];
            var old = matches.Count() == 1 ? live[matches.Single()] : null;
            result.Add(Merge(old, patch[j++], list.ElementType, path.Append(selector)));
            merged.Add(selector);
            if (shared.TryPeek(out var anchor) && anchor == selector) shared.Dequeue();
        }
        return result;
    }

    public Comparison Compare(TypedValue rhs)
    {
        RequireSameType(rhs);
        var result = new Comparison();
        Compare(value, true, rhs.value, true, Type.TypeRef, new(), result);
        return result;
    }

    // Absence and JSON null have different ownership semantics.
    private void Compare(JsonNode? left, bool hasLeft, JsonNode? right, bool hasRight,
        TypeRef reference, FieldPath path, Comparison result)
    {
        if (hasLeft && hasRight && JsonNode.DeepEquals(left, right)) return;
        if (!hasLeft) result.Added.Insert(path);
        if (!hasRight) result.Removed.Insert(path);

        var atom = Resolve(reference);
        bool mapLeaf = true, listLeaf = true;
        if (atom.Map is { ElementRelationship: not ElementRelationship.Atomic } map &&
            (left is JsonObject { Count: > 0 } || right is JsonObject { Count: > 0 }))
        {
            mapLeaf = false;
            var lhs = left as JsonObject ?? new JsonObject();
            var rhs = right as JsonObject ?? new JsonObject();
            foreach (var key in lhs.Select(p => p.Key).Union(rhs.Select(p => p.Key)))
            {
                bool l = lhs.TryGetPropertyValue(key, out var old);
                bool r = rhs.TryGetPropertyValue(key, out var current);
                Compare(old, l, current, r, map.Child(key)!, path.Append(PathElement.Field(key)), result);
            }
        }
        if (atom.List is { ElementRelationship: ElementRelationship.Associative } list &&
            (left is JsonArray { Count: > 0 } || right is JsonArray { Count: > 0 }))
        {
            listLeaf = false;
            var lhs = Group(list, left as JsonArray ?? new JsonArray(), path);
            var rhs = Group(list, right as JsonArray ?? new JsonArray(), path);
            foreach (var key in lhs.Select(g => g.Key).Union(rhs.Select(g => g.Key)))
            {
                var old = lhs[key];
                var current = rhs[key];
                var child = path.Append(key);
                int l = old.Count(), r = current.Count();
                if (l > 1 && r > 1)
                {
                    if (l != r || old.Zip(current).Any(pair => !JsonNode.DeepEquals(pair.First, pair.Second)))
                        result.Modified.Insert(child);
                    continue;
                }
                if (l > 1) result.Removed.Insert(child);
                if (r > 1) result.Added.Insert(child);
                if (l == 1 || r == 1)
                    Compare(l == 1 ? old.Single() : null, l == 1, r == 1 ? current.Single() : null, r == 1,
                        list.ElementType, child, result);
            }
        }

        // Each side can resolve to a different atom. JSON null retains the full
        // atom, so typed.handleAtom chooses map, then scalar, then list.
        bool IsLeaf(JsonNode? node) => node switch
        {
            JsonObject => mapLeaf,
            JsonArray => listLeaf,
            null when atom.Map != null => mapLeaf,
            null when atom.Scalar == null => listLeaf,
            _ => true
        };
        if (hasLeft && hasRight && (IsLeaf(left) || IsLeaf(right))) result.Modified.Insert(path);
    }
}
