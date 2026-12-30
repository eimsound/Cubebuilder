using System.Collections;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace KubeMachinery.StructuredMergeDiff;

/// <summary>A prefix tree. A node may be both a member and a prefix of other members.</summary>
public sealed class FieldSet : IEnumerable<FieldPath>, IEquatable<FieldSet>
{
    internal sealed class Node
    {
        internal bool Member;
        internal readonly Dictionary<PathElement, Node> Children = [];

        internal Node Descend(PathElement key)
        {
            if (!Children.TryGetValue(key, out var child)) Children.Add(key, child = new());
            return child;
        }

        internal IEnumerable<FieldPath> Walk(FieldPath prefix, bool leaves)
        {
            if (Member && (!leaves || Children.Count == 0)) yield return prefix;
            foreach (var (key, child) in Children)
                foreach (var path in child.Walk(prefix.Append(key), leaves)) yield return path;
        }

        internal JsonObject Encode()
        {
            var result = new JsonObject();
            if (Member && Children.Count != 0) result.Add(".", new JsonObject());
            foreach (var (key, child) in Children.OrderBy(pair => pair.Key))
                result.Add(key.Wire, child.Encode());
            return result;
        }

        internal void Decode(JsonElement value, bool root = false)
        {
            if (value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
                throw new JsonException("Expected FieldsV1 object.");
            if (value.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in value.EnumerateObject())
                {
                    string key = property.Name;
                    if (key == ".") { Member = !root; continue; }
                    // Future path element kinds are explicitly ignored in v7.
                    if (key.Length >= 2 && key[1] == ':' && !"fkvi".Contains(key[0])) continue;
                    Descend(PathElement.Parse(key)).Decode(property.Value);
                }
            }
            if (!root && Children.Count == 0) Member = true;
        }
    }

    internal Node Root { get; } = new();
    public bool IsEmpty => Root.Children.Count == 0;
    public FieldSet(params FieldPath[] paths)
    {
        foreach (var path in paths) Insert(path);
    }

    public void Insert(FieldPath path)
    {
        if (path.Count == 0) return;
        var current = Root;
        foreach (var element in path) current = current.Descend(element);
        current.Member = true;
    }

    public bool Has(FieldPath path) => Contains(path, false);

    private bool Contains(FieldPath path, bool matchPrefix)
    {
        var current = Root;
        foreach (var element in path)
        {
            if (!current.Children.TryGetValue(element, out current)) return false;
            if (matchPrefix && current.Member) return true;
        }
        return current.Member;
    }

    public FieldSet Leaves() => new([.. Root.Walk(new(), true)]);
    public FieldSet Union(FieldSet other) => new([.. this, .. other]);
    public FieldSet Intersection(FieldSet other) => Filter(other.Has);
    public FieldSet Difference(FieldSet other) => Filter(p => !other.Has(p));
    public FieldSet RecursiveDifference(FieldSet other) => Filter(p => !other.Contains(p, true));
    public FieldSet Filter(Func<FieldPath, bool> include) => new([.. this.Where(include)]);

    public FieldSet EnsureNamedFieldsAreMembers(ParseableType type) => Transform(type, collapseAtomic: false);

    internal FieldSet Transform(ParseableType type, bool collapseAtomic)
    {
        var result = new FieldSet();
        Visit(Root, type.TypeRef, new());
        void Visit(Node node, TypeRef? reference, FieldPath prefix)
        {
            if (node.Member) result.Insert(prefix);
            if (node.Children.Count == 0) return;
            var atom = reference != null ? type.Parser.Resolve(reference) : null;
            if (collapseAtomic)
            {
                // A deduced map also permits atomic lists. Its descendants
                // cannot be migrated on the basis of schema alone.
                if (atom?.Map is { Fields.IsEmpty: true, ElementType: { } element } &&
                    (element.NamedType == "__untyped_deduced_" || element.Scalar == Scalar.Untyped))
                    atom = null;
                if ((atom?.Map?.ElementRelationship ?? atom?.List?.ElementRelationship) == ElementRelationship.Atomic)
                {
                    result.Insert(prefix);
                    return;
                }
            }
            foreach (var (part, child) in node.Children)
            {
                var nested = prefix.Append(part);
                if (part.FieldName is { } name)
                {
                    var field = atom?.Map?.FindField(name);
                    if (!collapseAtomic && field != null) result.Insert(nested);
                    Visit(child, field?.Type ?? atom?.Map?.ElementType, nested);
                }
                else Visit(child, atom?.List?.ElementType, nested);
            }
        }
        return result;
    }

    public IEnumerator<FieldPath> GetEnumerator() => Root.Walk(new(), false).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public bool Equals(FieldSet? other) => other != null && this.All(other.Has) && other.All(Has);
    public override bool Equals(object? obj) => Equals(obj as FieldSet);
    public override int GetHashCode() => this.Aggregate(0, (hash, path) => hash ^ path.GetHashCode());

    public static FieldSet FromFieldsV1Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        var set = new FieldSet();
        set.Root.Decode(document.RootElement, true);
        return set;
    }

    public static FieldSet FromJsonObject(JsonObject value) => FromFieldsV1Json(value.ToJsonString());
    public JsonObject ToJsonObject() => Root.Encode();
    public string ToFieldsV1Json() => Encode(ToJsonObject());

    private static string Encode(JsonObject obj) => "{" + string.Join(",", obj.Select(pair =>
        PathElement.Quote(pair.Key) + ":" + Encode(pair.Value!.AsObject()))) + "}";
}
