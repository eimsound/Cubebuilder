using System.Text.Json;
using System.Text.Json.Nodes;

namespace ControllerRuntime.Client;

/// <summary>
/// RFC 7396 (JSON Merge Patch) and RFC 6902 (JSON Patch) diff and apply utilities.
/// Shared by Client patching (<see cref="MergeFromPatch"/>, <see cref="InMemoryFakeClient"/>)
/// and mutating admission webhooks (<see cref="ControllerRuntime.Webhook.DefaulterWebhookHandler{T}"/>).
/// </summary>
public static class JsonPatchHelper
{
    /// <summary>
    /// Computes an RFC 7396 JSON Merge Patch transforming <paramref name="original"/> into <paramref name="modified"/>.
    /// </summary>
    public static JsonNode? ComputeMergePatch(JsonNode? original, JsonNode? modified)
    {
        if (original is JsonObject origObj && modified is JsonObject modObj)
        {
            var patch = new JsonObject();
            foreach (var (key, origVal) in origObj)
            {
                if (!modObj.TryGetPropertyValue(key, out var modVal))
                {
                    patch[key] = null;
                }
                else if (!JsonNode.DeepEquals(origVal, modVal))
                {
                    patch[key] = ComputeMergePatch(origVal, modVal);
                }
            }

            foreach (var (key, modVal) in modObj)
            {
                if (!origObj.ContainsKey(key))
                {
                    patch[key] = modVal?.DeepClone();
                }
            }

            return patch;
        }

        return modified?.DeepClone();
    }

    /// <summary>
    /// Applies an RFC 7396 JSON Merge Patch to <paramref name="target"/> and returns the merged node.
    /// </summary>
    public static JsonNode? ApplyMergePatch(JsonNode? target, JsonNode? patch)
    {
        if (patch is not JsonObject patchObj)
        {
            return patch?.DeepClone();
        }

        var result = target is JsonObject targetObj ? (JsonObject)targetObj.DeepClone() : new JsonObject();
        foreach (var (key, value) in patchObj)
        {
            if (value is null)
            {
                result.Remove(key);
            }
            else if (result.TryGetPropertyValue(key, out var existing))
            {
                result[key] = ApplyMergePatch(existing, value);
            }
            else
            {
                result[key] = ApplyMergePatch(new JsonObject(), value);
            }
        }

        return result;
    }

    /// <summary>
    /// Computes an RFC 6902 JSON Patch operation array transforming <paramref name="original"/> into <paramref name="modified"/>.
    /// </summary>
    public static JsonArray ComputeJsonPatch(JsonNode? original, JsonNode? modified)
    {
        var ops = new JsonArray();
        DiffJsonPatch(original, modified, string.Empty, ops);
        return ops;
    }

    /// <summary>
    /// Applies an RFC 6902 JSON Patch operation array to <paramref name="target"/> and returns the patched node.
    /// </summary>
    public static JsonNode? ApplyJsonPatch(JsonNode? target, JsonArray operations)
    {
        var root = target?.DeepClone();
        foreach (var opNode in operations)
        {
            if (opNode is not JsonObject opObj)
            {
                throw new InvalidOperationException("JSON Patch entry must be a JSON object.");
            }

            var op = opObj["op"]?.GetValue<string>()
                     ?? throw new InvalidOperationException("JSON Patch operation missing 'op'.");
            var path = opObj["path"]?.GetValue<string>()
                       ?? throw new InvalidOperationException("JSON Patch operation missing 'path'.");

            switch (op)
            {
                case "add":
                    root = ApplyAdd(root, path, opObj["value"]?.DeepClone());
                    break;
                case "replace":
                    root = ApplyReplace(root, path, opObj["value"]?.DeepClone());
                    break;
                case "remove":
                    root = ApplyRemove(root, path);
                    break;
                case "move":
                {
                    var from = opObj["from"]?.GetValue<string>()
                               ?? throw new InvalidOperationException("JSON Patch 'move' missing 'from'.");
                    var value = GetAtPath(root, from)?.DeepClone();
                    root = ApplyRemove(root, from);
                    root = ApplyAdd(root, path, value);
                    break;
                }
                case "copy":
                {
                    var from = opObj["from"]?.GetValue<string>()
                               ?? throw new InvalidOperationException("JSON Patch 'copy' missing 'from'.");
                    var value = GetAtPath(root, from)?.DeepClone();
                    root = ApplyAdd(root, path, value);
                    break;
                }
                case "test":
                {
                    var actual = GetAtPath(root, path);
                    var expected = opObj["value"];
                    if (!JsonNode.DeepEquals(actual, expected))
                    {
                        throw new InvalidOperationException($"JSON Patch 'test' operation failed at path '{path}'.");
                    }

                    break;
                }
                default:
                    throw new NotSupportedException($"Unsupported JSON Patch op '{op}'.");
            }
        }

        return root;
    }

    private static void DiffJsonPatch(JsonNode? original, JsonNode? modified, string path, JsonArray ops)
    {
        if (JsonNode.DeepEquals(original, modified))
        {
            return;
        }

        if (original is JsonObject origObj && modified is JsonObject modObj)
        {
            foreach (var (key, origVal) in origObj)
            {
                var childPath = $"{path}/{EscapePointer(key)}";
                if (!modObj.TryGetPropertyValue(key, out var modVal))
                {
                    ops.Add((JsonNode)new JsonObject
                    {
                        ["op"] = "remove",
                        ["path"] = childPath
                    });
                }
                else
                {
                    DiffJsonPatch(origVal, modVal, childPath, ops);
                }
            }

            foreach (var (key, modVal) in modObj)
            {
                if (!origObj.ContainsKey(key))
                {
                    var childPath = $"{path}/{EscapePointer(key)}";
                    ops.Add((JsonNode)new JsonObject
                    {
                        ["op"] = "add",
                        ["path"] = childPath,
                        ["value"] = modVal?.DeepClone()
                    });
                }
            }

            return;
        }

        if (original is JsonArray origArr && modified is JsonArray modArr)
        {
            var commonLen = Math.Min(origArr.Count, modArr.Count);
            for (var i = 0; i < commonLen; i++)
            {
                DiffJsonPatch(origArr[i], modArr[i], $"{path}/{i}", ops);
            }

            if (modArr.Count > origArr.Count)
            {
                for (var i = origArr.Count; i < modArr.Count; i++)
                {
                    ops.Add((JsonNode)new JsonObject
                    {
                        ["op"] = "add",
                        ["path"] = $"{path}/-",
                        ["value"] = modArr[i]?.DeepClone()
                    });
                }
            }
            else if (origArr.Count > modArr.Count)
            {
                for (var i = origArr.Count - 1; i >= modArr.Count; i--)
                {
                    ops.Add((JsonNode)new JsonObject
                    {
                        ["op"] = "remove",
                        ["path"] = $"{path}/{i}"
                    });
                }
            }

            return;
        }

        ops.Add((JsonNode)new JsonObject
        {
            ["op"] = "replace",
            ["path"] = path,
            ["value"] = modified?.DeepClone()
        });
    }

    private static string[] ParsePointer(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return [];
        }

        if (!path.StartsWith('/'))
        {
            throw new FormatException($"Invalid JSON Pointer '{path}'. Must start with '/'.");
        }

        return path[1..].Split('/').Select(UnescapePointer).ToArray();
    }

    private static string EscapePointer(string token) => token.Replace("~", "~0").Replace("/", "~1");

    private static string UnescapePointer(string token) => token.Replace("~1", "/").Replace("~0", "~");

    private static JsonNode? GetAtPath(JsonNode? root, string path)
    {
        var tokens = ParsePointer(path);
        var current = root;
        foreach (var token in tokens)
        {
            if (current is JsonObject obj)
            {
                if (!obj.TryGetPropertyValue(token, out current))
                {
                    throw new KeyNotFoundException($"Path '{path}' not found at segment '{token}'.");
                }
            }
            else if (current is JsonArray arr)
            {
                if (!int.TryParse(token, out var idx) || idx < 0 || idx >= arr.Count)
                {
                    throw new IndexOutOfRangeException($"Array index '{token}' out of range in path '{path}'.");
                }

                current = arr[idx];
            }
            else
            {
                throw new InvalidOperationException($"Cannot traverse segment '{token}' in path '{path}'.");
            }
        }

        return current;
    }

    private static (JsonNode Parent, string LastToken) ResolveParent(JsonNode? root, string path)
    {
        var tokens = ParsePointer(path);
        if (tokens.Length == 0)
        {
            throw new InvalidOperationException("Cannot resolve parent of root path.");
        }

        var current = root ?? throw new InvalidOperationException($"Root is null while resolving '{path}'.");
        for (var i = 0; i < tokens.Length - 1; i++)
        {
            var token = tokens[i];
            if (current is JsonObject obj)
            {
                if (!obj.TryGetPropertyValue(token, out var next) || next is null)
                {
                    throw new KeyNotFoundException($"Parent segment '{token}' does not exist in path '{path}'.");
                }

                current = next;
            }
            else if (current is JsonArray arr)
            {
                if (!int.TryParse(token, out var idx) || idx < 0 || idx >= arr.Count || arr[idx] is null)
                {
                    throw new IndexOutOfRangeException($"Array index '{token}' out of range in path '{path}'.");
                }

                current = arr[idx]!;
            }
            else
            {
                throw new InvalidOperationException($"Cannot traverse non-container segment '{token}' in path '{path}'.");
            }
        }

        return (current, tokens[^1]);
    }

    private static JsonNode? ApplyAdd(JsonNode? root, string path, JsonNode? value)
    {
        if (string.IsNullOrEmpty(path))
        {
            return value;
        }

        var (parent, token) = ResolveParent(root, path);
        if (parent is JsonObject obj)
        {
            obj[token] = value;
            return root;
        }

        if (parent is JsonArray arr)
        {
            if (token == "-")
            {
                arr.Add(value);
            }
            else if (int.TryParse(token, out var idx) && idx >= 0 && idx <= arr.Count)
            {
                arr.Insert(idx, value);
            }
            else
            {
                throw new IndexOutOfRangeException($"Invalid array index '{token}' in add path '{path}'.");
            }

            return root;
        }

        throw new InvalidOperationException($"Target parent for add '{path}' is not an object or array.");
    }

    private static JsonNode? ApplyReplace(JsonNode? root, string path, JsonNode? value)
    {
        if (string.IsNullOrEmpty(path))
        {
            return value;
        }

        var (parent, token) = ResolveParent(root, path);
        if (parent is JsonObject obj)
        {
            if (!obj.ContainsKey(token))
            {
                throw new KeyNotFoundException($"Property '{token}' does not exist for replace at '{path}'.");
            }

            obj[token] = value;
            return root;
        }

        if (parent is JsonArray arr)
        {
            if (!int.TryParse(token, out var idx) || idx < 0 || idx >= arr.Count)
            {
                throw new IndexOutOfRangeException($"Array index '{token}' out of range in replace path '{path}'.");
            }

            arr[idx] = value;
            return root;
        }

        throw new InvalidOperationException($"Target parent for replace '{path}' is not an object or array.");
    }

    private static JsonNode? ApplyRemove(JsonNode? root, string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        var (parent, token) = ResolveParent(root, path);
        if (parent is JsonObject obj)
        {
            if (!obj.Remove(token))
            {
                throw new KeyNotFoundException($"Property '{token}' does not exist for remove at '{path}'.");
            }

            return root;
        }

        if (parent is JsonArray arr)
        {
            if (!int.TryParse(token, out var idx) || idx < 0 || idx >= arr.Count)
            {
                throw new IndexOutOfRangeException($"Array index '{token}' out of range in remove path '{path}'.");
            }

            arr.RemoveAt(idx);
            return root;
        }

        throw new InvalidOperationException($"Target parent for remove '{path}' is not an object or array.");
    }
}
