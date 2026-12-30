using System.Text;
using System.Text.Json.Nodes;
using ControllerTools.Crd;
using ControllerTools.Loader;
using KubeMachinery.FileSystem;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using YamlDotNet.Core;

namespace ControllerTools.SchemaPatch;

public sealed class SchemaPatchGeneratorOptions
{
    public string ManifestsPath { get; set; } = string.Empty;
    public int? MaxDescLen { get; set; }
    public bool GenerateEmbeddedObjectMeta { get; set; }
}

public sealed record PatchedManifest(string FileName, string YamlContent);

/// <summary>Refreshes schemas in existing v1 CRDs without deriving a new CRD or selecting a storage version.</summary>
public sealed class SchemaPatchGenerator(SchemaPatchGeneratorOptions options)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public List<PatchedManifest> Generate(LoadedCompilation loaded, IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(loaded);
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ManifestsPath);
        var roots = CrdGenerator.DiscoverVersions(loaded);
        if (roots.Count == 0) return [];
        if (!fileSystem.DirectoryExists(options.ManifestsPath))
        {
            throw new DirectoryNotFoundException($"Manifest directory '{options.ManifestsPath}' not found.");
        }

        var types = roots.ToLookup(v => new GroupVersionKind(v.Group, v.Version, v.Kind));
        var builder = new SchemaBuilder(new SchemaBuilderOptions
        {
            MaxDescLen = options.MaxDescLen,
            GenerateEmbeddedObjectMeta = options.GenerateEmbeddedObjectMeta
        }, loaded);

        // Build only versions present in the input. Other versions may still be under development.
        var schemas = new Dictionary<GroupVersionKind, JsonObject>();
        JsonObject? SchemaFor(GroupVersionKind gvk)
        {
            if (schemas.TryGetValue(gvk, out var cached)) return cached;
            var matches = types[gvk].ToList();
            if (matches.Count == 0) return null;
            if (matches.Count > 1)
            {
                throw new InvalidOperationException($"CRD '{gvk.Group}/{gvk.Kind}' defines duplicate version '{gvk.Version}'.");
            }

            var type = matches[0];
            var schema = builder.BuildRootSchema(type.TypeSymbol, type.Meta);
            return schemas[gvk] = UnstructuredObject.FromYamlDocuments(KubeYamlSerializer.Serialize(schema)).Single().Content;
        }

        var result = new List<PatchedManifest>();
        foreach (var path in fileSystem.EnumerateFiles(options.ManifestsPath).Order(StringComparer.Ordinal))
        {
            if (Path.GetExtension(path) != ".yaml") continue;
            try
            {
                // Preserve a UTF-8 BOM and reject undecodable input before writing anything.
                var source = Utf8.GetString(fileSystem.ReadAllBytes(path));
                var content = source.StartsWith('\uFEFF')
                    ? Patch(source[1..], SchemaFor)?.Insert(0, "\uFEFF")
                    : Patch(source, SchemaFor);
                if (content is not null) result.Add(new(Path.GetFileName(path), content));
            }
            catch (Exception ex) when (ex is InvalidOperationException or YamlException or DecoderFallbackException)
            {
                throw new InvalidOperationException($"schemapatch: load '{path}': {ex.Message}", ex);
            }
        }
        return result;
    }

    private static string? Patch(string yaml, Func<GroupVersionKind, JsonObject?> schemaFor)
    {
        var documents = UnstructuredObject.FromYamlDocuments(yaml);
        var hasCrd = false;
        ManifestEdits? edits = null;
        for (var i = 0; i < documents.Count; i++)
        {
            var crd = documents[i];
            if (crd.Kind != "CustomResourceDefinition" || crd.ApiVersion.Length == 0) continue;
            if (crd.ApiVersion != "apiextensions.k8s.io/v1")
            {
                throw new InvalidOperationException($"apiVersion \"{crd.ApiVersion}\" not supported");
            }

            hasCrd = true;
            var groupKind = new GroupKind(crd.GetNestedString("spec", "group") ?? "",
                crd.GetNestedString("spec", "names", "kind") ?? "");
            var versions = crd.GetNestedArray("spec", "versions")
                ?? throw new InvalidOperationException($"{groupKind}: expected a sequence at spec.versions.");
            for (var j = 0; j < versions.Count; j++)
            {
                if (versions[j] is not JsonObject version || version["name"] is not JsonValue value ||
                    !value.TryGetValue<string>(out var name) || string.IsNullOrEmpty(name))
                {
                    throw new InvalidOperationException($"{groupKind}: expected a non-empty string at spec.versions[{j}].name.");
                }

                if (schemaFor(groupKind.WithVersion(name)) is not { } schema) continue;
                if (crd.RemoveNestedField("spec", "validation"))
                {
                    (edits ??= new ManifestEdits(yaml)).RemoveValidation(i);
                }
                if (!version.ContainsKey("schema")) version["schema"] = new JsonObject();
                if (version["schema"] is not JsonObject target)
                {
                    throw new InvalidOperationException($"{groupKind}: expected a mapping at spec.versions[{j}].schema.");
                }
                if (JsonNode.DeepEquals(target["openAPIV3Schema"], schema)) continue;
                target["openAPIV3Schema"] = schema.DeepClone();
                (edits ??= new ManifestEdits(yaml)).SetSchema(i, j, schema);
            }
        }

        if (edits is null) return hasCrd ? yaml : null;
        var output = edits.Apply();
        // Verify the lossless edits against the intended DOM before allowing any in-place writes.
        var actual = UnstructuredObject.FromYamlDocuments(output);
        if (actual.Count != documents.Count || !actual.Zip(documents).All(pair => JsonNode.DeepEquals(pair.First.Content, pair.Second.Content)))
        {
            throw new InvalidOperationException("Unable to patch schemas without changing other manifest fields.");
        }
        return output;
    }
}
