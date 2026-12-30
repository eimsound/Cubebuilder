using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KubeMachinery.FileSystem;
using KubeMachinery.Serialization;

namespace Cubebuilder.Plugins.Optional.Helm.V2Alpha;

internal static partial class KustomizeManifestBundler
{
    private static IEnumerable<JsonObject> ReadReplacements(IFileSystem fs, string dir, JsonArray replacements)
    {
        foreach (var item in replacements)
        {
            if (item is not JsonObject replacement) throw new InvalidOperationException("Invalid replacement.");
            if (replacement["path"] is not JsonValue path)
            {
                yield return replacement;
                continue;
            }

            if (replacement.ContainsKey("source") || replacement.ContainsKey("targets"))
                throw new InvalidOperationException("Cannot specify both path and inline replacement.");
            var yaml = fs.ReadAllText(ResolvePath(dir, path.GetValue<string>()));
            switch (JsonNode.Parse(KubeYamlSerializer.YamlToJson(yaml)))
            {
                case JsonObject single: yield return single; break;
                case JsonArray list:
                    foreach (var entry in list)
                        yield return entry?.AsObject() ?? throw new InvalidOperationException($"Empty replacement in '{path}'.");
                    break;
                default: throw new InvalidOperationException($"Invalid replacement file '{path}'.");
            }
        }
    }

    private static void ApplyReplacements(IEnumerable<JsonObject> replacements, List<BundledResource> resources)
    {
        foreach (var replacement in replacements)
        {
            if (replacement["targets"] is not JsonArray targets)
                throw new InvalidOperationException("Missing replacement targets.");
            var source = ReplacementSource(replacement, resources);
            foreach (var node in targets)
            {
                if (node is not JsonObject target || target["select"] is not JsonObject selector)
                    throw new InvalidOperationException("Missing replacement target selector.");
                var select = CompileTarget(selector);
                var rejects = Entries(target, "reject").Select(r => CompileTarget(r!.AsObject())).ToArray();
                var paths = Entries(target, "fieldPaths").Select(p => p!.GetValue<string>())
                    .DefaultIfEmpty("metadata.name").ToArray();
                var options = target["options"];
                var create = options?["create"]?.GetValue<bool>() == true;
                foreach (var res in resources.Where(r => select(r) && !rejects.Any(reject => reject(r))))
                {
                    var name = res.Object.Name;
                    foreach (var path in paths)
                    {
                        var fields = Fields(res.Object.Content, ParseKustomizeFieldPath(path), create).ToList();
                        if (fields.Count == 0)
                            throw new InvalidOperationException($"Missing replacement target field '{path}' on {name}.");
                        foreach (var field in fields)
                            field.Set(ReplacementValue(field.Value, source, options));
                    }
                    if (name != res.Object.Name) res.PreviousNames.Add(name);
                }
            }
        }
    }

    private static JsonNode ReplacementSource(JsonObject replacement, List<BundledResource> resources)
    {
        if (replacement["sourceValue"] is { } literal && replacement["source"] is null)
            return literal.DeepClone();
        if (replacement["source"] is not JsonObject source || replacement["sourceValue"] is not null)
            throw new InvalidOperationException("Expected one replacement source.");
        var sources = resources.Where(CompileTarget(source, literal: true)).ToList();
        if (sources.Count != 1)
            throw new InvalidOperationException($"Expected one replacement source for {source}, found {sources.Count}.");
        var path = source["fieldPath"]?.GetValue<string>() ?? "metadata.name";
        var obj = sources[0].Object;
        var value = Fields(obj.Content, ParseKustomizeFieldPath(path)).SingleOrDefault()?.Value
            ?? throw new InvalidOperationException($"Missing replacement source field '{path}' on {obj.Name}.");
        if (source["options"]?["delimiter"]?.GetValue<string>() is not { Length: > 0 } delimiter)
            return value.DeepClone();
        if (value is not JsonValue)
            throw new InvalidOperationException("delimiter option can only be used with scalar nodes");
        var parts = value.ToString().Split(delimiter);
        var index = source["options"]?["index"]?.GetValue<int>() ?? 0;
        if (index < 0 || index >= parts.Length)
            throw new InvalidOperationException($"options.index {index} is out of bounds for value {value}");
        return JsonValue.Create(parts[index]);
    }

    private static JsonNode ReplacementValue(JsonNode? existing, JsonNode source, JsonNode? options)
    {
        if (options?["delimiter"]?.GetValue<string>() is { Length: > 0 } delimiter)
        {
            if (existing is JsonArray or JsonObject || source is not JsonValue)
                throw new InvalidOperationException("delimiter option can only be used with scalar nodes");
            var parts = (existing?.ToString() ?? "").Split(delimiter).ToList();
            var index = options["index"]?.GetValue<int>() ?? 0;
            if (index < 0) parts.Insert(0, source.ToString());
            else if (index >= parts.Count) parts.Add(source.ToString());
            else parts[index] = source.ToString();
            return JsonValue.Create(string.Join(delimiter, parts));
        }

        // kyaml preserves an existing scalar's tag. New and structured fields
        // receive independent copies of the complete source node.
        if (existing is JsonValue && source is JsonValue)
        {
            var text = source.ToString();
            switch (existing.GetValueKind())
            {
                case JsonValueKind.String: return JsonValue.Create(text);
                case JsonValueKind.Number when decimal.TryParse(text, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var number):
                    return JsonValue.Create(number);
                case JsonValueKind.True or JsonValueKind.False when bool.TryParse(text, out var boolean):
                    return JsonValue.Create(boolean);
            }
        }
        return source.DeepClone();
    }

    private sealed record Field(JsonNode Parent, string Key)
    {
        public JsonNode? Value => Parent is JsonArray list ? list[int.Parse(Key)] : Parent[Key];

        public void Set(JsonNode? value)
        {
            if (Parent is JsonArray list) list[int.Parse(Key)] = value;
            else Parent[Key] = value;
        }
    }

    // Replacement paths select array elements explicitly, while transformer
    // field specs implicitly visit every element of an intervening list.
    private static IEnumerable<Field> Fields(JsonNode? node, string[] path, bool create = false,
        bool implicitLists = false, int depth = 0)
    {
        if (node is null || depth >= path.Length) yield break;
        var key = path[depth];
        var last = depth == path.Length - 1;
        JsonNode NewChild() => !last && (int.TryParse(path[depth + 1], out _) || path[depth + 1].Contains('='))
            ? new JsonArray() : new JsonObject();

        if (node is JsonObject map)
        {
            if (!map.ContainsKey(key) && !create) yield break;
            if (last) yield return new Field(map, key);
            else
            {
                if (map[key] is null && create) map[key] = NewChild();
                foreach (var field in Fields(map[key], path, create, implicitLists, depth + 1))
                    yield return field;
            }
        }
        else if (node is JsonArray list)
        {
            if (implicitLists)
            {
                foreach (var child in list)
                foreach (var field in Fields(child, path, create, implicitLists, depth))
                    yield return field;
                yield break;
            }

            var indices = new List<int>();
            if (key == "*") indices.AddRange(Enumerable.Range(0, list.Count));
            else if (int.TryParse(key, out var index) && index >= 0)
            {
                if (create && index == list.Count) list.Add(last ? null : NewChild());
                if (index < list.Count) indices.Add(index);
            }
            else if (key.Split('=', 2) is [var selector, var pattern])
            {
                var regex = new Regex(pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
                for (var i = 0; i < list.Count; i++)
                    if (list[i] is JsonObject item && item[selector] is { } value && regex.IsMatch(value.ToString()))
                        indices.Add(i);
                if (create && indices.Count == 0)
                {
                    indices.Add(list.Count);
                    list.Add((JsonNode)new JsonObject { [selector] = pattern });
                }
            }
            foreach (var i in indices)
            {
                if (last) yield return new Field(list, i.ToString());
                else
                    foreach (var field in Fields(list[i], path, create, implicitLists, depth + 1))
                        yield return field;
            }
        }
    }
}
