using System.Globalization;
using System.Text.Json.Nodes;

namespace Cubebuilder.Plugins.Optional.Helm.V2Alpha;

internal sealed class Json6902Patch
{
    private sealed record Operation(string Op, string[] Path, string[]? From, JsonNode? Value);
    private readonly List<Operation> _operations = [];

    public Json6902Patch(JsonArray operations)
    {
        foreach (var node in operations)
        {
            if (node is not JsonObject item) throw new InvalidOperationException("Expected a JSON patch operation.");
            var op = item["op"]?.GetValue<string>();
            if (op is not ("test" or "add" or "replace" or "remove" or "move" or "copy"))
                throw new InvalidOperationException($"Unknown JSON patch operation '{op}'.");
            if (op is "test" or "add" or "replace" && !item.ContainsKey("value"))
                throw new InvalidOperationException($"JSON patch '{op}' requires a value.");

            var path = ParsePointer(item["path"]);
            var from = op is "move" or "copy" ? ParsePointer(item["from"]) : null;
            if (op == "move" && path.Length > from!.Length && path.AsSpan().StartsWith(from))
                throw new InvalidOperationException("Cannot move a value into its own descendant.");
            _operations.Add(new(op, path, from, item["value"]));
        }
    }

    public JsonObject Apply(JsonObject resource)
    {
        JsonNode? root = resource;
        foreach (var (op, path, from, value) in _operations)
        {
            if (op == "test")
            {
                if (!JsonNode.DeepEquals(Read(root, path), value))
                    throw new InvalidOperationException($"JSON patch test failed at '/{string.Join('/', path)}'.");
                continue;
            }

            var next = from is null ? value?.DeepClone() : Read(root, from)?.DeepClone();
            if (op == "move") root = Write(root, from!, null, "remove");
            root = Write(root, path, next, op is "move" or "copy" ? "add" : op);
        }
        return root as JsonObject ?? throw new InvalidOperationException("JSON patch must produce a resource object.");
    }

    private static string[] ParsePointer(JsonNode? node)
    {
        var pointer = node?.GetValue<string>();
        if (pointer == "") return [];
        if (pointer is null || !pointer.StartsWith('/'))
            throw new InvalidOperationException($"Invalid JSON pointer '{pointer}'.");
        var parts = pointer[1..].Split('/');
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            for (var j = 0; j < part.Length; j++)
            {
                if (part[j] == '~' && (++j == part.Length || part[j] is not ('0' or '1')))
                    throw new InvalidOperationException($"Invalid escape in JSON pointer '{pointer}'.");
            }
            parts[i] = part.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
        }
        return parts;
    }

    private static int Index(JsonArray array, string key, bool insert)
    {
        if (insert && key == "-") return array.Count;
        if ((key.Length > 1 && key[0] == '0') || !int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            || index > array.Count || (!insert && index == array.Count))
            throw new InvalidOperationException($"Invalid JSON patch array index '{key}' for length {array.Count}.");
        return index;
    }

    private static JsonNode? Read(JsonNode? node, ReadOnlySpan<string> path)
    {
        foreach (var key in path)
        {
            node = node switch
            {
                JsonObject obj when obj.TryGetPropertyValue(key, out var child) => child,
                JsonArray array => array[Index(array, key, false)],
                _ => throw new InvalidOperationException($"Missing JSON patch path segment '{key}'.")
            };
        }
        return node;
    }

    private static JsonNode? Write(JsonNode? root, ReadOnlySpan<string> path, JsonNode? value, string op)
    {
        if (path.IsEmpty) return value;
        var key = path[^1];
        switch (Read(root, path[..^1]))
        {
            case JsonObject obj when op == "add" || obj.ContainsKey(key):
                if (op == "remove") obj.Remove(key);
                else obj[key] = value;
                break;
            case JsonArray array:
                var index = Index(array, key, op == "add");
                if (op == "add") array.Insert(index, value);
                else if (op == "remove") array.RemoveAt(index);
                else array[index] = value;
                break;
            default:
                throw new InvalidOperationException($"Cannot {op} JSON patch path segment '{key}'.");
        }
        return root;
    }
}
