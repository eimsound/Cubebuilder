using System.Security.Cryptography;
using System.Text;
using System.Text.Unicode;
using System.Text.Json.Nodes;
using KubeMachinery.FileSystem;
using KubeMachinery.Schema;

namespace Cubebuilder.Plugins.Optional.Helm.V2Alpha;

internal static partial class KustomizeManifestBundler
{
    private static void CopyFields(JsonObject from, JsonObject to)
    {
        foreach (var (key, value) in from)
            to[key] = value?.DeepClone();
    }

    private static void GenerateResources(IFileSystem fs, string dir, JsonObject kust,
        List<BundledResource> resources, string file)
    {
        var defaults = kust["generatorOptions"] as JsonObject;
        foreach (var kind in new[] { "ConfigMap", "Secret" })
        foreach (var entry in Entries(kust, kind == "Secret" ? "secretGenerator" : "configMapGenerator"))
        {
            var generator = entry!.AsObject();
            var name = generator["name"]?.GetValue<string>();
            if (string.IsNullOrEmpty(name)) throw new InvalidOperationException($"{kind} generator requires a name.");
            var ns = generator["namespace"]?.GetValue<string>() ?? "";
            var behavior = generator["behavior"]?.GetValue<string>() ?? "create";
            if (behavior is not ("create" or "merge" or "replace"))
                throw new InvalidOperationException($"Invalid generator behavior '{behavior}'.");

            var matches = resources.Where(r => r.Object.Kind == kind && r.Object.ApiVersion == "v1" &&
                r.MatchesName(name) && (EffectiveNamespace(kind, r.Object.Namespace) == EffectiveNamespace(kind, ns) ||
                                        EffectiveNamespace(kind, r.OriginalNamespace) == EffectiveNamespace(kind, ns))).ToList();
            if (matches.Count != (behavior == "create" ? 0 : 1))
                throw new InvalidOperationException($"Cannot {behavior} {kind} '{name}' in '{dir}', found {matches.Count} existing resources.");

            var old = matches.FirstOrDefault();
            var metadata = new JsonObject { ["name"] = old?.Object.Name ?? name };
            if ((old?.Object.Namespace ?? ns) is { Length: > 0 } targetNamespace)
                metadata["namespace"] = targetNamespace;
            var content = new JsonObject { ["apiVersion"] = "v1", ["kind"] = kind, ["metadata"] = metadata };
            var local = generator["options"] as JsonObject;
            // Upstream booleans cannot distinguish false from an omitted option.
            bool Enabled(string key) => defaults?[key]?.GetValue<bool>() == true || local?[key]?.GetValue<bool>() == true;
            if (Enabled("immutable")) content["immutable"] = true;
            foreach (var key in new[] { "labels", "annotations" })
            {
                foreach (var source in new[] { old?.Object.Content["metadata"], defaults, local })
                    if (source?[key] is JsonObject { Count: > 0 } map)
                        CopyFields(map, EnsureNestedObject(metadata, key));
            }

            if (kind == "Secret")
            {
                content["type"] = generator["type"]?.ToString() is { Length: > 0 } type ? type : "Opaque";
                content["data"] = new JsonObject();
            }
            if (behavior == "merge")
                foreach (var field in new[] { "data", "binaryData" })
                    if (old!.Object.Content[field] is JsonObject prior)
                        content[field] = prior.DeepClone();

            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (key, bytes) in ReadGeneratorInputs(fs, dir, generator))
            {
                if (!keys.Add(key)) throw new InvalidOperationException($"{kind} '{name}' repeats key '{key}'.");
                if (kind == "Secret")
                    content["data"]![key] = EncodeBinary(bytes);
                else if (Utf8.IsValid(bytes))
                    EnsureNestedObject(content, "data")[key] = Encoding.UTF8.GetString(bytes);
                else
                    EnsureNestedObject(content, "binaryData")[key] = EncodeBinary(bytes);
            }

            if (behavior == "merge" && content["data"] is JsonObject { Count: 0 })
                content.Remove("data");
            var resource = old ?? new BundledResource(new UnstructuredObject(content), name, ns);
            if (old is null) resources.Add(resource);
            else resource.Object.Content = content;
            // A merge or replace inherits the previous build annotations. A loaded
            // resource has no hash request, and a later generator can disable one.
            resource.NeedsHash = (old?.NeedsHash ?? true) && !Enabled("disableNameSuffixHash");
            if (behavior != "merge" || resource.Origin is null)
                resource.Origin = ConfiguredBy(file, kind + "Generator");
        }
    }

    private static IEnumerable<(string Key, byte[] Value)> ReadGeneratorInputs(IFileSystem fs, string dir, JsonObject generator)
    {
        var envs = Entries(generator, "envs").Select(e => e!.GetValue<string>());
        if (generator["env"] is JsonValue env) envs = envs.Append(env.GetValue<string>());
        foreach (var path in envs)
        {
            var bytes = fs.ReadAllBytes(ResolvePath(dir, path));
            if (!Utf8.IsValid(bytes)) throw new InvalidOperationException($"Invalid UTF-8 in '{path}'.");
            using var lines = new StringReader(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'));
            while (lines.ReadLine() is { } line)
            {
                line = line.TrimStart();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                var pair = line.Split('=', 2);
                if (pair[0].Length > 0)
                    yield return (pair[0], Encoding.UTF8.GetBytes(pair.Length == 2 ? pair[1] : ""));
            }
        }

        foreach (var literal in Entries(generator, "literals"))
        {
            var pair = literal!.GetValue<string>().Split('=', 2);
            if (pair.Length != 2 || pair[0].Length == 0)
                throw new InvalidOperationException("Generator literals must have the form key=value.");
            var value = pair[1];
            if (value.Length >= 2 && value[0] is '"' or '\'' && value[0] == value[^1])
                value = value[1..^1];
            yield return (pair[0], Encoding.UTF8.GetBytes(value));
        }

        foreach (var file in Entries(generator, "files"))
        {
            var pair = file!.GetValue<string>().Split('=');
            if (pair.Length > 2 || pair.Any(string.IsNullOrEmpty))
                throw new InvalidOperationException($"Invalid generator file '{file}'.");
            yield return (pair.Length == 2 ? pair[0] : Path.GetFileName(pair[0]), fs.ReadAllBytes(ResolvePath(dir, pair[^1])));
        }
    }

    // kyaml wraps long binary values before hashing, including the final LF.
    private static string EncodeBinary(byte[] bytes)
    {
        const int width = 70;
        var text = Convert.ToBase64String(bytes);
        if (text.Length < width) return text;
        var wrapped = new StringBuilder();
        for (var i = 0; i < text.Length; i += width)
            wrapped.Append(text, i, Math.Min(width, text.Length - i)).Append('\n');
        return wrapped.ToString();
    }

    private static string ContentHash(UnstructuredObject obj)
    {
        // api/hasher in v5.8.1 calls yaml.Lookup("metadata/name") with a single
        // key, so the canonical name is empty even on prefixed resources.
        var fields = new JsonObject
        {
            ["data"] = obj.Content["data"]?.DeepClone() ?? JsonValue.Create(""),
            ["kind"] = obj.Kind,
            ["name"] = ""
        };
        var extra = obj.Kind == "Secret" ? "stringData" : "binaryData";
        if (obj.Content[extra] is JsonObject map) fields[extra] = map.DeepClone();
        if (obj.Kind == "Secret") fields["type"] = obj.Content["type"]?.ToString() ?? "";

        var json = new StringBuilder();
        WriteCanonicalJson(json, fields);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(json.ToString()));
        return Convert.ToHexStringLower(digest.AsSpan(0, 5))
            .Replace('0', 'g').Replace('1', 'h').Replace('3', 'k').Replace('a', 'm').Replace('e', 't');
    }

    // Match Go encoding/json's key order and escaping, including HTML characters
    // and line separators. The hashed fields contain maps and scalar values only.
    private static void WriteCanonicalJson(StringBuilder output, JsonNode? node)
    {
        if (node is JsonObject map)
        {
            output.Append('{');
            var first = true;
            foreach (var (key, value) in map.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (!first) output.Append(',');
                first = false;
                WriteCanonicalString(output, key);
                output.Append(':');
                WriteCanonicalJson(output, value);
            }
            output.Append('}');
        }
        else if (node is JsonValue scalar && scalar.TryGetValue<string>(out var text))
            WriteCanonicalString(output, text);
        else
            output.Append(node?.ToJsonString() ?? "null");
    }

    private static void WriteCanonicalString(StringBuilder output, string text)
    {
        output.Append('"');
        foreach (var ch in text)
        {
            switch (ch)
            {
                case '"': output.Append("\\\""); break;
                case '\\': output.Append("\\\\"); break;
                case '\b': output.Append("\\b"); break;
                case '\f': output.Append("\\f"); break;
                case '\n': output.Append("\\n"); break;
                case '\r': output.Append("\\r"); break;
                case '\t': output.Append("\\t"); break;
                case < ' ' or '<' or '>' or '&' or '\u2028' or '\u2029':
                    output.Append("\\u").Append(((int)ch).ToString("x4"));
                    break;
                default: output.Append(ch); break;
            }
        }
        output.Append('"');
    }
}
