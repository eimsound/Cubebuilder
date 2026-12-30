using System.Text.Json.Nodes;
using ControllerTools.Cli;
using ControllerTools.GenAll;
using KubeMachinery.FileSystem;
using KubeMachinery.Schema;
using Xunit;

namespace ControllerTools.Tests;

public sealed class SchemaPatchTests
{
    private const string Worker = """
        using KubeMachinery.Annotations;
        using KubeMachinery.Schema;
        namespace Api.V1;

        [KubebuilderObject(Root = true)]
        [KubebuilderResource(Group = "cache.example.io", Version = "v1")]
        public partial class Worker : CustomResource<WorkerSpec> {}

        public class WorkerSpec
        {
            /// <summary>Desired count. May be zero.</summary>
            [KubebuilderValidation(Minimum = 0)]
            public int? Replicas { get; set; }
            public k8s.Models.V1ObjectMeta? Template { get; set; }
        }
        """;

    private const string Crd = """
        # keep owner
        apiVersion: apiextensions.k8s.io/v1
        kind: CustomResourceDefinition
        metadata:
          name: workers.cache.example.io
          annotations: {owner: '001'} # keep quotes
        spec:
          group: cache.example.io
          names: {kind: Worker, plural: workers}
          scope: Cluster
          versions:
          - name: v1
            served: false
            storage: false
            schema:
              openAPIV3Schema: # replace contents
                type: object
                properties: {old: {type: string}}
            subresources: {status: {}}
          - name: v0 # keep prior version
            storage: true
            schema: {openAPIV3Schema: {description: 'old schema', type: object}}
        """;

    private static InMemoryFileSystem Project(string input = Crd)
    {
        var fs = new InMemoryFileSystem("/repo");
        fs.WriteAllText("Api/Worker.cs", Worker);
        fs.WriteAllText("in/custom.yaml", input);
        return fs;
    }

    private static string Run(InMemoryFileSystem fs, params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Assert.True(ControllerGenCli.Run(args, fs, stdout, stderr) == 0, stderr.ToString());
        return stdout.ToString();
    }

    private static JsonNode Schema(string yaml) =>
        UnstructuredObject.FromYamlDocuments(yaml).First(d => d.Kind == "CustomResourceDefinition")
            .Content["spec"]!["versions"]![0]!["schema"]!["openAPIV3Schema"]!;

    [Fact]
    public void GenAll_SelectsOnlyRequestedVersionsAndPreservesSurroundingText()
    {
        const string prefix = "\uFEFF---\n{}\n---\nkind: ConfigMap\ndata: {foo: bar}\n---\n";
        const string suffix = "\n---\n# untouched\nkind: Service\nmetadata: {name: worker}\n";
        var input = (prefix + Crd + suffix).ReplaceLineEndings("\r\n");
        var fs = Project(input);
        // No storage marker. The missing v2 schema would also fail generation if built.
        fs.WriteAllText("Api/V2/Worker.cs", Worker.Replace("Api.V1", "Api.V2").Replace("v1", "v2").Replace("int?", "double?"));
        var options = new GenAllOptions { GenerateSchemaPatch = true };
        options.Paths.Add("Api/...");
        options.SchemaPatchOptions.ManifestsPath = "in";
        options.SchemaPatchOptions.MaxDescLen = 16;
        options.SchemaPatchOptions.GenerateEmbeddedObjectMeta = true;
        var result = new GenAllRunner(fs).Run(options);
        Assert.Equal("config/schemapatch/custom.yaml", Assert.Single(result.WrittenFiles));
        var output = Assert.Single(result.PatchedManifests).YamlContent;
        Assert.Equal(output, fs.ReadAllText(result.WrittenFiles[0]));
        Assert.Equal(input, fs.ReadAllText("in/custom.yaml"));
        Assert.StartsWith(input[..input.IndexOf("        type: object", StringComparison.Ordinal)], output);
        Assert.EndsWith(input[input.IndexOf("    subresources", StringComparison.Ordinal)..], output);
        Assert.DoesNotContain("\n", output.Replace("\r\n", ""));
        var properties = Schema(output)["properties"]!;
        Assert.Null(properties["old"]);
        Assert.Null(properties["metadata"]!["properties"]);
        var fields = properties["spec"]!["properties"]!;
        Assert.NotNull(fields["template"]!["properties"]!["labels"]);
        Assert.Equal("Desired count.", (string?)fields["replicas"]!["description"]);
        Assert.Equal("int32", (string?)fields["replicas"]!["format"]);
        Assert.Equal(0L, (long)fields["replicas"]!["minimum"]!);
    }

    [Fact]
    public void Cli_RoutesOnlyTopLevelYamlCrdsAndCopiesUnmatchedCrds()
    {
        var fs = Project();
        fs.WriteAllText("in/sub/nested.yaml", Crd);
        fs.WriteAllText("in/ignored.yml", Crd);
        fs.WriteAllText("in/ignored.YAML", Crd);
        fs.WriteAllText("in/other.yaml", "kind: ConfigMap\napiVersion: v1");
        fs.WriteAllText("in/unknown.yaml", Crd.Replace("cache.example.io", "other.io"));
        fs.WriteAllText("in/kind.yaml", Crd.Replace("Worker", "Helper"));
        fs.WriteAllText("in/version.yaml", Crd.Replace("name: v1", "name: v2"));
        Run(fs, "paths=Api/...", "schemapatch:manifests=in,maxDescLen=0", "output:dir=other", "output:schemapatch:dir=out");
        Assert.False(fs.DirectoryExists("other"));
        Assert.Equal(["custom.yaml", "kind.yaml", "unknown.yaml", "version.yaml"],
            fs.EnumerateFiles("out", "*", SearchOption.AllDirectories).Select(Path.GetFileName));
        foreach (var file in new[] { "kind.yaml", "unknown.yaml", "version.yaml" })
        {
            Assert.Equal(fs.ReadAllText($"in/{file}"), fs.ReadAllText($"out/{file}"));
        }
        Assert.Equal(Crd, fs.ReadAllText("in/custom.yaml"));
        var output = fs.ReadAllText("out/custom.yaml");
        Assert.DoesNotContain("description", Schema(output).ToJsonString());
        Assert.Null(Schema(output)["properties"]!["spec"]!["properties"]!["template"]!["properties"]);
    }

    [Theory]
    [InlineData("- name: v1 # final comment")]
    [InlineData("- {name: v1, schema: {}}")]
    [InlineData("- {name: v1}")]
    [InlineData("- name: v1\n    schema:\n      openAPIV3Schema: {type: string}")]
    [InlineData("- name: v1\n    schema:\n      openAPIV3Schema:\n        description: |\n          Old text.\n    storage: true")]
    public void Cli_InPlaceIsStableAndAddsMissingSchema(string entry)
    {
        var fs = Project(Crd[..Crd.IndexOf("- name: v1", StringComparison.Ordinal)] + entry + "\n  validation: {}\n");
        string[] args = ["paths=Api/...", "schemapatch:manifests=in,generateEmbeddedObjectMeta=true", "output:dir=in"];
        Run(fs, args);
        var output = fs.ReadAllText("in/custom.yaml");
        Assert.DoesNotContain("validation:", output);
        Assert.NotNull(Schema(output)["properties"]!["spec"]!["properties"]!["template"]!["properties"]!["annotations"]);
        Run(fs, args);
        Assert.Equal(output, fs.ReadAllText("in/custom.yaml"));
    }

    [Theory]
    [InlineData("apiextensions.k8s.io/v1", "apiextensions.k8s.io/v1beta1", "not supported")]
    [InlineData("name: v1", "name: 1", "spec.versions[0].name")]
    [InlineData("name: v1", "name: ''", "spec.versions[0].name")]
    [InlineData("schema:\n      openAPIV3Schema:", "schema: false\n    x:", "spec.versions[0].schema")]
    [InlineData("versions:", "bad:", "spec.versions")]
    [InlineData("versions:", "versions: [", "z.yaml")]
    public void Cli_InvalidLaterFilePreventsAllInPlaceWrites(string find, string replace, string message)
    {
        var fs = Project();
        var bad = Crd.Replace(find, replace);
        fs.WriteAllText("in/z.yaml", bad);
        using var stderr = new StringWriter();
        Assert.Equal(1, ControllerGenCli.Run(["paths=Api/...", "schemapatch:manifests=in", "output:dir=in"], fs, TextWriter.Null, stderr));
        Assert.Contains(message, stderr.ToString());
        Assert.Contains("z.yaml", stderr.ToString());
        Assert.Equal(Crd, fs.ReadAllText("in/custom.yaml"));
        Assert.Equal(bad, fs.ReadAllText("in/z.yaml"));
    }

    [Fact]
    public void Cli_SharesCrdMarkersAndPublishesRequiredOptionAndRouting()
    {
        var fs = Project();
        Assert.Equal(Run(fs, "crd", "-wwww"), Run(fs, "schemapatch:manifests=in", "-wwww"));
        Assert.Contains("schemapatch:manifests=", Run(fs, "--help"));
        var markers = JsonNode.Parse(Run(fs, "-hhhh"))!.AsArray()
            .SelectMany(g => g!["markers"]!.AsArray()).ToList();
        Assert.Contains(markers, m => (string?)m!["name"] == "output:schemapatch:dir");
        var generator = Assert.Single(markers, m => (string?)m!["name"] == "schemapatch");
        var required = Assert.Single(generator!["fields"]!.AsArray(), f => !(bool)f!["optional"]!);
        Assert.Equal("manifests", (string?)required!["name"]);
    }

    [Fact]
    public void Cli_FullGenerationAndPatchUseIndependentOptionsAndRules()
    {
        var fs = Project();
        var stdout = Run(fs, "paths=Api/...", "crd:maxDescLen=0", "schemapatch:manifests=in,maxDescLen=-1",
            "output:dir=full", "output:schemapatch:stdout");
        Assert.Contains("Desired count.", stdout);
        var full = fs.ReadAllText(Assert.Single(fs.EnumerateFiles("full")));
        Assert.DoesNotContain("Desired count.", full);
        Assert.Equal(Crd, fs.ReadAllText("in/custom.yaml"));
    }

    [Fact]
    public void Cli_PatchesEachExistingVersionWithItsOwnSchema()
    {
        const string crd = """
            apiVersion: apiextensions.k8s.io/v1
            kind: CustomResourceDefinition
            spec: {group: cache.example.io, validation: {}, names: {kind: Worker}, versions: [{name: v1}, {name: v2}]}
            """;
        var fs = Project(crd);
        fs.WriteAllText("Api/V2/Worker.cs", Worker.Replace("Api.V1", "Api.V2").Replace("v1", "v2").Replace("Replicas", "Size"));
        Run(fs, "paths=Api/...", "schemapatch:manifests=in", "output:dir=in");
        var versions = UnstructuredObject.FromYaml(fs.ReadAllText("in/custom.yaml")).GetNestedArray("spec", "versions")!;
        Assert.Equal(2, versions.Count);
        Assert.Contains("replicas", versions[0]!.ToJsonString());
        Assert.Contains("size", versions[1]!.ToJsonString());
        Assert.DoesNotContain("replicas", versions[1]!.ToJsonString());
    }

    [Theory]
    [InlineData("schemapatch", "manifests")]
    [InlineData("schemapatch:manifests=", "manifests")]
    [InlineData("schemapatch:manifests=in,headerFile=license", "headerFile")]
    [InlineData("schemapatch:manifests=in,maxDescLen=x", "schemapatch:maxDescLen")]
    [InlineData("schemapatch:manifests=in,generateEmbeddedObjectMeta=yes", "schemapatch:generateEmbeddedObjectMeta")]
    [InlineData("schemapatch:manifests=missing", "missing")]
    public void Cli_RejectsInvalidOptions(string generator, string message)
    {
        using var stderr = new StringWriter();
        Assert.Equal(1, ControllerGenCli.Run([generator, "paths=Api/..."], Project(), TextWriter.Null, stderr));
        Assert.Contains(message, stderr.ToString());
    }
}
