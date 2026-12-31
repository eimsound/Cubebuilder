using System.Runtime.Loader;
using ControllerTools.ApplyConfiguration;
using ControllerTools.Cli;
using KubeMachinery.FileSystem;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace ControllerTools.Tests;

public sealed class ApplyConfigurationExtractTests
{
    private const string Source = """
        using System.ComponentModel;
        using System.Text.Json;
        using System.Text.Json.Nodes;
        using System.Text.Json.Serialization;
        using k8s.Models;
        using KubeMachinery.Annotations;
        using KubeMachinery.Schema;

        namespace Demo
        {
            // +kubebuilder:ac:generate=true
            [KubebuilderResource(Group = "demo.io", Version = "v1")]
            [KubebuilderSubresourceStatus]
            [KubebuilderSubresourceScale(SpecReplicasPath = ".spec.replicas", StatusReplicasPath = ".status.replicas")]
            public partial class Widget : CustomResource<WidgetSpec, WidgetStatus>
            {
                public string? Extract { get; set; }
                public string? ExtractValue { get; set; }
                public int? ExtractFrom { get; set; }
                public int? ExtractStatus { get; set; }
                public int? ExtractScale { get; set; }
            }

            // +kubebuilder:ac:generate=true
            [KubebuilderResource(Group = "demo.io", Version = "v1", Scope = ResourceScope.Cluster)]
            public partial class Global : CustomResource<Pair> {}

            public partial class WidgetSpec
            {
                public int Replicas { get; set; }
                // +listType=map
                // +listMapKey=port
                // +listMapKey=protocol
                // +listMapKey=priority
                public List<Port>? Ports { get; set; }
                [KubebuilderValidation(ListType = "set")]
                public string[]? Tags { get; set; }
                // +listType=atomic
                public List<string>? Items { get; set; }
                public List<int>? Numbers { get; set; }
                public Pair? Granular { get; set; }
                // +structType=atomic
                public Pair? Atomic { get; set; }
                public Block? Block { get; set; }
                [KubebuilderValidation(StructType = "granular")]
                public Block? Split { get; set; }
                [KubebuilderValidation(MapType = "atomic")]
                public Dictionary<string, string>? Locked { get; set; }
                public Dictionary<string, string>? Values { get; set; }
                public V1LabelSelector? Selector { get; set; }
                public V1PodTemplateSpec? Template { get; set; }
                public IntOrString? Target { get; set; }
                public ResourceQuantity? Size { get; set; }
                // +kubebuilder:pruning:PreserveUnknownFields
                public Structured? Open { get; set; }
                public Structured? Closed { get; set; }
                public Choice? Choice { get; set; }
                public External.Data? External { get; set; }
                // +kubebuilder:validation:Schemaless
                public JsonElement? Raw { get; set; }
                // +kubebuilder:pruning:PreserveUnknownFields
                public JsonObject? Bag { get; set; }
                [JsonExtensionData]
                public Dictionary<string, JsonElement>? Extra { get; set; }
            }

            public partial class Structured
            {
                // +listType=map
                // +listMapKey=name
                public List<Port>? Entries { get; set; }
            }

            // +union
            public partial class Choice
            {
                // +unionDiscriminator
                public string? Mode { get; set; }
                [JsonPropertyName("localPath")]
                public string? Local { get; set; }
                public string? Remote { get; set; }
            }

            public partial class Pair
            {
                public string? A { get; set; }
                public string? B { get; set; }
            }

            // +structType=atomic
            public partial class Block : Pair {}

            public partial class Port
            {
                [JsonPropertyName("port")]
                public int PortNumber { get; set; }
                // +kubebuilder:default="TCP"
                public string? Protocol { get; set; }
                [DefaultValue(42)]
                public int? Priority { get; set; }
                public string? Name { get; set; }
            }

            public partial class WidgetStatus
            {
                public int Replicas { get; set; }
                public List<V1Condition>? Conditions { get; set; }
                public MapOnly? ByType { get; set; }
                public KeyOnly? ByReason { get; set; }
                public AtomicList? Together { get; set; }
                public ObjectOverride? AsObject { get; set; }
                public ConvertedList? Converted { get; set; }
            }

            public partial class MapOnly
            {
                // +listType=map
                public V1Condition[]? Conditions { get; set; }
            }

            public partial class KeyOnly
            {
                // +listMapKey=reason
                [JsonPropertyName("conditions")]
                public List<V1Condition>? State { get; set; }
            }

            public partial class AtomicList
            {
                [KubebuilderValidation(ListType = "atomic")]
                public List<V1Condition>? Conditions { get; set; }
            }

            public partial class ObjectOverride
            {
                [KubebuilderValidation(Type = "object")]
                public List<V1Condition>? Conditions { get; set; }
            }

            public partial class ConvertedList
            {
                [JsonConverter(typeof(ConditionsConverter))]
                public List<V1Condition>? Conditions { get; set; }
            }

            public sealed class ConditionsConverter : JsonConverter<List<V1Condition>>
            {
                public override List<V1Condition>? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => null;
                public override void Write(Utf8JsonWriter writer, List<V1Condition> value, JsonSerializerOptions options) => writer.WriteNullValue();
            }
        }

        namespace External
        {
            public partial class Data { public string? Text { get; set; } }
        }

        namespace Imported
        {
            public class DataApplyConfiguration { public string? Text { get; set; } }
        }
        """;

    // Compile this against the generated API, exercising the same public contracts as an operator.
    private const string Probe = """"
        using System.Text.Json;
        using System.Text.Json.Nodes;
        using Demo;
        using Demo.ApplyConfiguration;
        using KubeMachinery.Schema;
        using KubeMachinery.Serialization;
        using KubeMachinery.StructuredMergeDiff;
        using AC = Demo.ApplyConfiguration.WidgetApplyConfiguration;

        public static class Probe
        {
            private static void Check(bool ok, string subject)
            {
                if (!ok) throw new InvalidOperationException(subject);
            }

            private static void RejectNull(Action call, string parameter)
            {
                try { call(); }
                catch (ArgumentNullException e) when (e.ParamName == parameter) { return; }
                throw new InvalidOperationException("Missing null check for " + parameter);
            }

            public static void Run()
            {
                const string version = "demo.io/v1";
                var parser = DemoApplyConfigurationInternal.Parser;
                var type = parser.GetType("Demo.Widget");
                TypedValue Parse(string json) => type.FromUnstructured(JsonNode.Parse(json));
                var spec = parser.Resolve(parser.GetType("Demo.WidgetSpec").TypeRef).Map!;
                TypeRef Field(string name) => spec.FindField(name)!.Type;
                TypeRef Conditions(string owner) =>
                    parser.Resolve(parser.GetType("Demo." + owner).TypeRef).Map!.FindField("conditions")!.Type;
                foreach (var owner in new[] { "WidgetStatus", "MapOnly" })
                    Check(Conditions(owner).List is { ElementRelationship: ElementRelationship.Associative, Keys: ["type"] }, owner);
                Check(Conditions("KeyOnly").List is { ElementRelationship: ElementRelationship.Associative, Keys: ["reason"] }, "key override");
                Check(Conditions("AtomicList").List is { ElementRelationship: ElementRelationship.Atomic, Keys.Length: 0 }, "atomic conditions");
                foreach (var owner in new[] { "ObjectOverride", "ConvertedList" })
                    Check(Conditions(owner).List == null, owner);
                var choice = parser.Resolve(Field("choice")).Map!.Unions.Single();
                Check(choice.Discriminator == "mode" && choice.Fields[0].FieldName == "localPath" &&
                      choice.Fields[0].DiscriminatorValue == "Local", "union discriminator");
                Check(Field("template").NamedType == "io.k8s.api.core.v1.PodTemplateSpec", "built-in template");
                Check(Field("selector").NamedType == "io.k8s.apimachinery.pkg.apis.meta.v1.LabelSelector", "selector");
                Check(Field("target").Scalar == Scalar.Untyped && Field("size").NamedType ==
                      "io.k8s.apimachinery.pkg.api.resource.Quantity" &&
                      parser.Resolve(Field("size")).Scalar == Scalar.Untyped, "wire scalars");
                var open = parser.Resolve(Field("open")).Map!;
                Check(open.ElementType?.NamedType == "__untyped_deduced_" &&
                      parser.Resolve(Field("closed")).Map!.ElementType == null, "property-local preservation");
                Check(open.FindField("entries")?.Type.List is
                      { ElementRelationship: ElementRelationship.Associative, Keys: ["name"] }, "open list keys");
                Parse("""{"spec":{"target":"http"}}""");
                Parse("""{"spec":{"target":8080}}""");
                Check(Field("ports").List!.Keys.SequenceEqual(["port", "protocol", "priority"]), "composite keys");
                var port = parser.Resolve(Field("ports").List!.ElementType).Map!;
                Check(port.FindField("priority")!.Default!.GetValue<int>() == 42, "attribute default");
                Check(Field("tags").List is { ElementRelationship: ElementRelationship.Associative, Keys.Length: 0 }, "set");
                foreach (var name in new[] { "numbers", "items" })
                    Check(Field(name).List!.ElementRelationship == ElementRelationship.Atomic, name);
                foreach (var name in new[] { "atomic", "block", "locked" })
                    Check(parser.Resolve(Field(name)).Map!.ElementRelationship == ElementRelationship.Atomic, name);
                foreach (var name in new[] { "granular", "split", "values" })
                    Check(parser.Resolve(Field(name)).Map!.ElementRelationship == ElementRelationship.Granular, name);

                var updater = new SmdUpdater();
                var result = updater.Apply(Parse("{}"), Parse("""
                    {"extract":"ok","metadata":{"labels":{"a":"one"},"finalizers":["demo.io/test"],
                    "ownerReferences":[{"apiVersion":"v1","kind":"Pod","name":"pod","uid":"u"}]},
                    "spec":{"ports":[{"port":80,"name":"web"}],"tags":["red"],"items":["x","y"],
                    "granular":{"a":"one"},"atomic":{"b":"whole"},"split":{"a":"first"},
                    "locked":{"x":"y"},"values":{"a":"1"},"selector":{"matchLabels":{"tier":"web"}},
                    "template":{"spec":{"containers":[{"name":"web","image":"v1"}]}},
                    "open":{"entries":[{"name":"a","port":80}],"unknown":{"value":true}},
                    "target":8080,"size":"2Gi","external":{"text":"external"},
                    "raw":{"a":[1,2]},"bag":{"x":1},"other":{"enabled":true}}}
                    """), version, null, "alpha");
                var explicitKey = Parse("""{"spec":{"ports":[{"port":80,"protocol":"TCP","priority":42,"name":"web"}]}}""");
                Check(result.Object.Merge(explicitKey).Value!["spec"]!["ports"]!.AsArray().Count == 1, "default key");
                void Apply(string json, string manager, string subresource = "")
                {
                    result = updater.Apply(result.Object, Parse(json), version, result.ManagedFields,
                        manager, subresource: subresource);
                }
                Apply("""
                    {"metadata":{"labels":{"b":"two"}},"spec":{"tags":["blue"],"values":{"b":"2"},
                    "open":{"entries":[{"name":"b","port":81}]},
                    "granular":{"b":"two"},"split":{"b":"second"},"bag":{"y":2},
                    "ports":[{"port":80,"protocol":"UDP","name":"dns"}]}}
                    """, "beta");
                const string ready = """{"type":"Ready","reason":"Started","message":"","status":"True","lastTransitionTime":"2026-01-01T00:00:00Z"}""";
                const string other = """{"type":"Other","reason":"Pending","message":"","status":"False","lastTransitionTime":"2026-01-01T00:00:00Z"}""";
                const string pending = """{"type":"Ready","reason":"Pending","message":"","status":"False","lastTransitionTime":"2026-01-01T00:00:00Z"}""";
                Apply($$$$"""
                    {"status":{"replicas":3,"conditions":[{{{{ready}}}}],
                    "byType":{"conditions":[{{{{ready}}}}]},
                    "byReason":{"conditions":[{{{{ready}}}}]},
                    "together":{"conditions":[{{{{ready}}}},{{{{other}}}}]}}}
                    """, "alpha", "status");
                Apply($$$$"""
                    {"status":{"conditions":[{{{{other}}}}],
                    "byType":{"conditions":[{{{{other}}}}]},
                    "byReason":{"conditions":[{{{{pending}}}}]}}}
                    """, "beta", "status");
                Apply("""{"spec":{"replicas":4}}""", "alpha", "scale");

                var live = new UnstructuredObject(result.Object.Value!.AsObject()) { Name = "one", Namespace = "ns" };
                var typed = live.ToObject<Widget>();
                typed.Metadata.ManagedFields = result.ManagedFields;
                RejectNull(() => AC.Extract((Widget)null!, "alpha"), "resource");
                RejectNull(() => AC.Extract(live, null!), "fieldManager");
                RejectNull(() => AC.ExtractFrom(typed, "alpha", null!), "subresource");
                var extracted = AC.Extract(typed, "alpha");
                Check(extracted.Kind == "Widget" && extracted.ApiVersion == version &&
                      extracted.GetName() == "one" && extracted.GetNamespace() == "ns", "identity");
                Check(extracted.Metadata!.Labels!.Count == 1 && extracted.Metadata.Finalizers!.Single() == "demo.io/test" &&
                      extracted.Metadata.OwnerReferences!.Single().Uid == "u", "metadata");
                Check(extracted.ExtractValue_2 == "ok" && extracted.Status == null, "collision and status isolation");
                var owned = extracted.Spec!;
                Check(owned.Replicas == null && owned.Ports!.Single().Name == "web" && owned.Tags!.Single() == "red", "lists");
                Check(owned.Granular!.B == null && owned.Split!.B == null && owned.Values!.Count == 1, "map isolation");
                Check(owned.External!.Text == "external" && owned.Raw!.Value.GetProperty("a").GetArrayLength() == 2 &&
                      owned.Bag!.Count == 1 && owned.Extra!["other"].GetProperty("enabled").GetBoolean(), "external and DOM");
                Check(owned.Template!.Spec.Containers.Single().Image == "v1" &&
                      owned.Selector!.MatchLabels!["tier"] == "web", "Kubernetes models");
                var status = AC.ExtractStatus(typed, "alpha").Status!;
                Check(status.Conditions!.Single().Type == "Ready", "typed status");
                Check(status.ByType!.Conditions!.Single().Type == "Ready", "map-only status");
                Check(status.ByReason!.State!.Single().Reason == "Started", "key-only status");
                Check(status.Together!.Conditions!.Count() == 2, "atomic status");
                Check(AC.ExtractStatus(typed, "beta").Status!.ByReason!.State!.Single().Reason == "Pending", "second reason");
                Check(AC.ExtractScale(typed, "alpha").Spec!.Replicas == 4, "typed scale");
                Check(AC.ExtractFrom(typed, "beta", "").Spec!.Tags!.Single() == "blue", "typed beta");
                var missing = AC.Extract(typed, "missing");
                Check(KubeJsonSerializer.Serialize(missing) == KubeJsonSerializer.Serialize(AC.Create("one", "ns")), "identity only");
                Check(AC.Extract(new Widget { Metadata = null! }, "missing").Metadata == null, "null metadata");

                foreach (var entry in result.ManagedFields)
                    entry.FieldsV1 = JsonElement.Parse(SmdUpdater.ReadFields(entry).ToFieldsV1Json());
                Check(AC.Extract(typed, "alpha").Spec!.Ports!.Single().Name == "web", "JsonElement FieldsV1");
                live.Metadata.ManagedFields = result.ManagedFields;
                var dynamicSpec = AC.Extract(live, "alpha").Spec!;
                Check(dynamicSpec.Tags!.Single() == "red", "dynamic alpha");
                Check(dynamicSpec.Open!.Entries!.Single().Name == "a" &&
                      AC.Extract(live, "beta").Spec!.Open!.Entries!.Single().Name == "b", "open list ownership");
                Check(new k8s.Models.ResourceQuantity("2Gi").Equals(dynamicSpec.Size), "string quantity");
                var numeric = new UnstructuredObject(live.Content.DeepClone().AsObject());
                numeric.Content["spec"]!["size"] = 1024;
                Check(new k8s.Models.ResourceQuantity("1024").Equals(AC.Extract(numeric, "alpha").Spec!.Size),
                      "numeric quantity");
                Check(AC.ExtractFrom(live, "beta", "").Spec!.Ports!.Single().Name == "dns", "dynamic beta");
                Check(AC.ExtractStatus(live, "alpha").Status!.Replicas == 3, "dynamic status");
                Check(AC.ExtractScale(live, "alpha").Spec!.Replicas == 4, "dynamic scale");
                Check(AC.Extract(live, "missing").GetNamespace() == "ns", "dynamic identity");
                Check(AC.Extract(new UnstructuredObject(), "missing").Metadata == null, "empty identity");
                var global = new Global { Metadata = new() { Name = "g", NamespaceProperty = "ignored" } };
                Check(GlobalApplyConfiguration.Extract(global, "missing").GetNamespace() == null &&
                      GlobalApplyConfiguration.Extract(live, "missing").GetNamespace() == null, "cluster scope");

                owned.WithTags("green").WithExternal(new Imported.DataApplyConfiguration { Text = "updated" });
                Apply(KubeJsonSerializer.Serialize(extracted), "alpha");
                var merged = result.Object.Value!["spec"]!;
                Check(merged["tags"]!.AsArray().Count == 3 && merged["values"]!["b"]!.GetValue<string>() == "2" &&
                      merged["external"]!["text"]!.GetValue<string>() == "updated", "reapply");
            }
        }
        """";

    [Fact]
    public void GeneratedBuildersExtractOwnedFieldsAndReapplyChanges()
    {
        var fs = new InMemoryFileSystem("/repo");
        fs.WriteAllText("Api/Types.cs", Source);
        void Generate(params string[] args)
        {
            using var error = new StringWriter();
            var exit = ControllerGenCli.Run([.. args, "paths=./..."], fs, TextWriter.Null, error);
            Assert.True(exit == 0, error.ToString());
        }

        Generate("applyconfiguration:externalApplyConfigurations=External.Data@Imported");
        Generate("object", "crd", "output:crd:artifacts:config=config");
        Assert.True(fs.FileExists("config/demo.io_widgets.yaml"));
        Assert.True(fs.FileExists("config/demo.io_globals.yaml"));
        Assert.DoesNotContain("ApplyConfiguration", fs.ReadAllText("Api/DeepCopy.g.cs"));
        var global = fs.ReadAllText("Api/applyconfiguration/GlobalApplyConfiguration.g.cs");
        Assert.DoesNotContain("ExtractScale(", global);
        Assert.DoesNotContain("ExtractStatus(", global);

        RunProbe(fs.EnumerateFiles("Api", "*.cs", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(file => CSharpSyntaxTree.ParseText(fs.ReadAllText(file), path: file)), Probe);
    }

    [Fact]
    public void ContextDisambiguatesTransitiveMetadataAndReferencedAssemblyTypes()
    {
        using var external = GeneratedCode.CompileWithStjGenerator("Library_" + Guid.NewGuid().ToString("N"),
            [CSharpSyntaxTree.ParseText("""
                namespace Library;
                public class Envelope { public Item? Child { get; set; } }
                public class Item { public string? Text { get; set; } }
                """)]);
        const string source = """
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;
            namespace Demo;
            // +kubebuilder:ac:generate=true
            [KubebuilderResource(Group = "demo.io", Version = "v1")]
            public class Example : CustomResource
            {
                public V1OwnerReference? Owner { get; set; }
                public Item? Local { get; set; }
                public Library.Envelope? External { get; set; }
            }
            public class V1OwnerReference { public int Number { get; set; } }
            public class Item { public int Count { get; set; } }
            """;
        var reference = MetadataReference.CreateFromImage(external.ToArray());
        var files = new ApplyConfigurationGenerator().Generate(GeneratedCode.Load(source, [reference]));
        RunProbe(files.Select(f => CSharpSyntaxTree.ParseText(f.Content, path: f.FileName))
            .Prepend(CSharpSyntaxTree.ParseText(source)), """"
            using Demo;
            using KubeMachinery.Serialization;
            public static class Probe
            {
                public static void Run()
                {
                    var model = KubeJsonSerializer.Deserialize<Example>("""
                        {"owner":{"number":1},"local":{"count":2},"external":{"child":{"text":"external"}},
                         "metadata":{"ownerReferences":[{"kind":"Pod","name":"example","apiVersion":"v1","uid":"u"}]}}
                        """)!;
                    if (model.Owner?.Number != 1 || model.Local?.Count != 2 ||
                        model.External?.Child?.Text != "external" || model.Metadata.OwnerReferences.Single().Uid != "u")
                        throw new InvalidOperationException("Incorrect transitive metadata");
                }
            }
            """", reference, external);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ApplyContextPreservesRequiredConstructorBinding(bool generateObject)
    {
        var fs = new InMemoryFileSystem("/repo");
        fs.WriteAllText("Api/Types.cs", """
            // +kubebuilder:ac:output:package=ssa
            using System.Text.Json.Serialization;
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;
            namespace Demo;
            // +kubebuilder:ac:generate=true
            [KubebuilderResource(Group = "demo.io", Version = "v1")]
            public partial class Example : CustomResource { public Settings? Spec { get; set; } }
            public partial class Settings(int count)
            {
                [JsonRequired] public int Count { get; } = count;
                public Settings DeepCopy() => new(Count);
            }
            """);
        using var error = new StringWriter();
        string[] args = generateObject ? ["object", "applyconfiguration"] : ["applyconfiguration"];
        var exit = ControllerGenCli.Run([.. args, "paths=./..."], fs, TextWriter.Null, error);
        Assert.True(exit == 0, error.ToString());
        Assert.Equal(generateObject, fs.FileExists("Api/DeepCopy.g.cs"));
        Assert.True(fs.FileExists("Api/ssa/ApplyConfigurationContext.g.cs"));
        RunProbe(fs.EnumerateFiles("Api", "*.cs", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(file => CSharpSyntaxTree.ParseText(fs.ReadAllText(file), path: file)), """"
            using Demo;
            using KubeMachinery.Serialization;
            public static class Probe
            {
                public static void Run()
                {
                    var model = KubeJsonSerializer.Deserialize<Example>("""{"spec":{"count":7}}""")!;
                    if (model.Spec?.Count != 7) throw new InvalidOperationException("Constructor binding");
                    try { KubeJsonSerializer.Deserialize<Example>("""{"spec":{}}"""); }
                    catch (System.Text.Json.JsonException) { return; }
                    throw new InvalidOperationException("Missing required value accepted");
                }
            }
            """");
    }

    [Fact]
    public void TypedExtractRespectsEnclosingAccessibility()
    {
        const string source = """
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;
            namespace Demo;
            internal class Container
            {
                public class Nested
                {
                    // +kubebuilder:ac:generate=true
                    [KubebuilderResource(Group = "demo.io", Version = "v1")]
                    [KubebuilderSubresourceStatus]
                    public class Example : CustomResource {}
                }
            }
            """;
        var files = new ApplyConfigurationGenerator().Generate(GeneratedCode.Load(source));
        RunProbe(files.Select(f => CSharpSyntaxTree.ParseText(f.Content, path: f.FileName))
            .Prepend(CSharpSyntaxTree.ParseText(source)), """
            using Demo.ApplyConfiguration;
            public static class Probe
            {
                public static void Run()
                {
                    var model = new Demo.Container.Nested.Example { Metadata = new() { Name = "nested" } };
                    if (ExampleApplyConfiguration.Extract(model, "m").GetName() != "nested" ||
                        ExampleApplyConfiguration.ExtractStatus(model, "m").GetName() != "nested")
                        throw new InvalidOperationException("Nested root identity");
                }
            }
            """);
    }

    private static void RunProbe(IEnumerable<SyntaxTree> trees, string probe,
        MetadataReference? reference = null, MemoryStream? external = null)
    {
        using var pe = GeneratedCode.CompileWithStjGenerator("Extract_" + Guid.NewGuid().ToString("N"),
            trees.Append(CSharpSyntaxTree.ParseText(probe, path: "Probe.cs")), includeImplicitGlobalUsings: true,
            extraReferences: reference is null ? [] : [reference]);
        var context = new AssemblyLoadContext("Extraction", isCollectible: true);
        try
        {
            if (external != null) context.LoadFromStream(external);
            var assembly = context.LoadFromStream(pe);
            assembly.GetType("Probe", throwOnError: true)!.GetMethod("Run")!.CreateDelegate<Action>()();
        }
        finally
        {
            context.Unload();
        }
    }

    [Fact]
    public void RejectsMapListWithoutKeys()
    {
        var loaded = GeneratedCode.Load("""
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;
            namespace Demo;
            // +kubebuilder:ac:generate=true
            [KubebuilderResource(Group = "demo.io", Version = "v1")]
            public class Example : CustomResource
            {
                // +listType=map
                public List<string>? Broken { get; set; }
            }
            """);
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ApplyConfigurationGenerator().Generate(loaded));
        Assert.Contains("missing map keys", error.Message);
    }

    [Theory]
    [InlineData("// +genclient", true, false)]
    [InlineData("// +genclient:noStatus", false, false)]
    [InlineData("// +kubebuilder:subresource:scale:specpath=.spec.count,statuspath=.status.count", true, true)]
    public void SubresourcesRespectGenclientAndWireStatus(string marker, bool status, bool scale)
    {
        var loaded = GeneratedCode.Load($$"""
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;
            namespace Demo;
            // +kubebuilder:ac:generate=true
            {{marker}}
            [KubebuilderResource(Group = "demo.io", Version = "v1")]
            public class Example : CustomResource<Counts, Counts> {}
            public class Counts { public int Count { get; set; } }
            """);
        var files = new ApplyConfigurationGenerator().Generate(loaded);
        var source = files.Single(f => f.FileName == "ExampleApplyConfiguration.g.cs").Content;
        Assert.Equal(status, source.Contains("ExtractStatus("));
        Assert.Equal(scale, source.Contains("ExtractScale("));
    }
}
