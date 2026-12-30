using ControllerTools.DeepCopy;
using System.Text.Json.Nodes;
using ControllerTools.Crd;
using KubeMachinery.Serialization;
using Microsoft.CodeAnalysis;
using Xunit;

namespace ControllerTools.Tests;

public sealed class WireContractTests
{
    private static string Source(string members, string declarations = "") => $$"""
        using System.ComponentModel.DataAnnotations;
        using System.Diagnostics.CodeAnalysis;
        using System.Text.Json;
        using System.Text.Json.Nodes;
        using System.Text.Json.Serialization;
        using KubeMachinery.Annotations;
        using KubeMachinery.Schema;
        namespace T;
        [KubebuilderResource(Group = "example.io", Version = "v1")]
        public partial class Widget : CustomResource
        {
            public WidgetSpec? Spec { get; set; }
        }
        public partial class WidgetSpec
        {
            {{members}}
        }
        {{declarations}}
        """;

    private static string Crd(string source, CrdGeneratorOptions? options = null) =>
        Assert.Single(new CrdGenerator(options).Generate(GeneratedCode.Load(source))).YamlContent;

    private static void RejectBoth(string source, string diagnostic)
    {
        var loaded = GeneratedCode.Load(source);
        Assert.DoesNotContain(loaded.Compilation.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(diagnostic, Assert.Throws<InvalidOperationException>(() => new CrdGenerator().Generate(loaded)).Message);
        Assert.Contains(diagnostic, Assert.Throws<InvalidOperationException>(() => GeneratedCode.Build(source)).Message);
    }

    private static JsonNode SpecSchema(string source, CrdGeneratorOptions? options = null) =>
        KubeYamlSerializer.Deserialize<JsonObject>(Crd(source, options))!["spec"]!["versions"]![0]!
            ["schema"]!["openAPIV3Schema"]!["properties"]!["spec"]!;

    [Fact]
    public void CollectionConvertersIgnoreAttributedParameterizedOverloads()
    {
        var loaded = GeneratedCode.Load(Source("public Payload? Data { get; set; }", """
            public class Payload : List<int>
            {
                public Payload() { }
                [JsonConstructor, RequiresDynamicCode("unused")] public Payload(int capacity) : base(capacity) { }
            }
            """));
        Assert.Single(new CrdGenerator().Generate(loaded));
        foreach (var mode in new[] { GenerationMode.Full, GenerationMode.Metadata })
        {
            Assert.Single(new DeepCopyGenerator(new() { Mode = mode }).Generate(loaded));
        }
    }

    [Theory]
    [InlineData("List<int>", "RequiresDynamicCode")]
    [InlineData("Dictionary<string, int>", "RequiresUnreferencedCode")]
    public void CollectionsValidateTheConstructorUsedByTheConverter(string collection, string attribute)
    {
        var loaded = GeneratedCode.Load(Source("public Payload? Data { get; set; }", $$"""
            public class Payload : {{collection}}
            {
                [{{attribute}}("unsafe")] public Payload() { }
                [JsonConstructor] public Payload(int capacity) : base(capacity) { }
            }
            """));
        Assert.Contains(attribute, Assert.Throws<InvalidOperationException>(() => new CrdGenerator().Generate(loaded)).Message);
        foreach (var mode in new[] { GenerationMode.Full, GenerationMode.Metadata })
        {
            Assert.Contains(attribute, Assert.Throws<InvalidOperationException>(() =>
                new DeepCopyGenerator(new() { Mode = mode }).Generate(loaded)).Message);
        }
    }

    [Theory]
    [InlineData("[RequiresDynamicCode(\"unsafe\")] public Payload() { }")]
    [InlineData("[RequiresUnreferencedCode(\"unsafe\")] public Payload(int value) => Value = value; public int Value { get; }")]
    [InlineData("public Payload() { } [JsonConstructor, RequiresDynamicCode(\"unsafe\")] internal Payload(int value) => Value = value; public int Value { get; }")]
    [InlineData("public int Value { [RequiresDynamicCode(\"unsafe\")] get; set; }")]
    [InlineData("public int Value { get; [RequiresUnreferencedCode(\"unsafe\")] set; }")]
    [InlineData("", "[RequiresDynamicCode(\"unsafe\")]")]
    [InlineData("", "", "[RequiresUnreferencedCode(\"unsafe\")]")]
    public void UnsafeWireCallsFailBeforeGeneration(string members, string onType = "", string onContainer = "")
    {
        var loaded = GeneratedCode.Load(Source("public Outer.Payload? Data { get; set; }",
            $"{onContainer} public partial class Outer {{ {onType} public partial class Payload {{ {members} }} }}"));
        Assert.DoesNotContain(loaded.Compilation.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains("Native AOT", Assert.Throws<InvalidOperationException>(() => new CrdGenerator().Generate(loaded)).Message);
        foreach (var mode in new[] { GenerationMode.Full, GenerationMode.Metadata })
        {
            var error = Assert.Throws<InvalidOperationException>(() =>
                new DeepCopyGenerator(new() { Mode = mode }).Generate(loaded));
            Assert.Contains("Native AOT", error.Message);
            Assert.Contains("Outer", error.Message);
            Assert.Contains("Requires", error.Message);
        }
    }

    [Theory]
    [InlineData("private get; set;")]
    [InlineData("set { }")]
    public void PublicSetterParticipatesInWireAndConverterValidation(string accessors)
    {
        RejectBoth(Source($"[JsonRequired, JsonIgnore] public int Count {{ {accessors} }}"), "JsonIgnoreCondition.Always");
        RejectBoth(Source($"[JsonConverter(typeof(JsonStringEnumConverter))] public Mode Mode {{ {accessors} }}",
            "public enum Mode { Fast, Slow }"), "JsonStringEnumConverter<TEnum>");
    }

    [Theory]
    [InlineData("[JsonRequired] public int Count { private get; set; }")]
    [InlineData("public required int Count { private get; init; }")]
    [InlineData("[JsonRequired] public int Count { set { } }")]
    [InlineData("[JsonInclude, JsonRequired] public int Count { set { } }")]
    [InlineData("public required int Count { set { } }")]
    [InlineData("[Required] public int Count { private get; set; }")]
    [InlineData("[KubebuilderValidation(Required = true)] public int Count { private get; set; }")]
    [InlineData("// +kubebuilder:validation:Required\npublic int Count { private get; set; }")]
    [InlineData("// +k8s:required\npublic int Count { private get; set; }")]
    public void RequiredMemberNeedsSerializationGetter(string members) =>
        RejectBoth(Source(members), "public getter");

    [Theory]
    [InlineData("public required int Count;")]
    [InlineData("[JsonRequired] public int Count;")]
    [InlineData("[Required] public int Count;")]
    [InlineData("// +kubebuilder:validation:Required\npublic int Count;")]
    [InlineData("// +k8s:required\npublic int Count;")]
    public void RequiredFieldMustBeIncluded(string members) =>
        RejectBoth(Source(members), "must have [JsonInclude]");

    [Theory]
    [InlineData("public int Count;", "must have [JsonInclude]")]
    [InlineData("public int Count { private get; set; }", "public getter")]
    public void ResolvedKubebuilderRequiredAttributeEnforcesVisibility(string member, string diagnostic)
    {
        // This checkout ships KubebuilderValidation(Required = true). Exercise the standalone
        // attribute when supplied by an input compilation under the annotations namespace.
        var source = Source("[KubebuilderRequired] " + member)
            .Replace("namespace T;", "namespace T {", StringComparison.Ordinal) + """
            }
            namespace KubeMachinery.Annotations
            {
                public sealed class KubebuilderRequiredAttribute : System.Attribute { }
            }
            """;
        RejectBoth(source, diagnostic);
    }

    [Theory]
    [InlineData("[JsonInclude, JsonRequired] internal int Count = 0;")]
    [InlineData("[JsonInclude] internal required int Count;")]
    [InlineData("[JsonInclude, JsonRequired] protected internal int Count = 0;")]
    [InlineData("[JsonInclude, JsonRequired] protected int Count = 0;")]
    [InlineData("[JsonInclude, JsonRequired] private int Count = 0;")]
    [InlineData("[JsonInclude, JsonRequired] private int Count { get; set; }")]
    [InlineData("[JsonInclude, JsonRequired] protected int Count { get; set; }")]
    public void RequiredNonPublicIncludedMembersRoundTripAndRespectSchemaVisibility(string declaration)
    {
        // The required modifier must be at least as visible as its containing type.
        var source = Source(declaration).Replace("public partial class", "internal partial class", StringComparison.Ordinal);
        foreach (var input in new[] { source, Schemaless(source) })
        {
            Assert.Contains("ignoreUnexportedFields=true", Assert.Throws<InvalidOperationException>(() => Crd(input, new CrdGeneratorOptions { IgnoreUnexportedFields = true })).Message);
        }

        var schema = SpecSchema(source);
        Assert.Equal("integer", (string?)schema["properties"]!["count"]!["type"]);
        Assert.Equal("count", (string?)schema["required"]![0]);

        using var code = GeneratedCode.Build(source);
        var type = code.Type("T.Widget");
        var widget = KubeJsonSerializer.Deserialize("""{"spec":{"count":10}}""", type)!;
        Assert.Contains("\"count\":10", KubeJsonSerializer.Serialize(widget, type));
        Assert.Throws<System.Text.Json.JsonException>(() => KubeJsonSerializer.Deserialize("""{"spec":{}}""", type));
    }

    [Fact]
    public void OptionalNonPublicIncludedFieldsRoundTripWithSourceGeneratedMetadata()
    {
        using var code = GeneratedCode.Build(Source("""
            [JsonInclude] private int Count = 0;
            [JsonInclude] internal int Size;
            """));
        var type = code.Type("T.Widget");
        const string input = """{"spec":{"count":42,"size":7}}""";
        var widget = KubeJsonSerializer.Deserialize(input, type)!;
        var written = KubeJsonSerializer.Serialize(widget, type);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(input)!["spec"], JsonNode.Parse(written)!["spec"]));
    }

    [Theory]
    [InlineData("public WidgetSpec(int other) { }", "parameter 'other'")]
    [InlineData("public WidgetSpec(long count) { }", "parameter 'count'")]
    [InlineData("[JsonConstructor] public WidgetSpec(int count, string other) => Count = count;", "parameter 'other'")]
    [InlineData("[JsonConstructor] public WidgetSpec(int count, int COUNT) { }", "multiple deserialization constructor parameters")]
    [InlineData("[JsonConstructor] public WidgetSpec() { } [JsonConstructor] private WidgetSpec(int count) { }", "multiple [JsonConstructor]")]
    [InlineData("[JsonConstructor] static WidgetSpec() { }", "static constructor")]
    public void EverySelectedConstructorParameterMustBind(string constructors, string diagnostic) =>
        RejectBoth(Source("[JsonRequired] public int Count { get; } " + constructors), diagnostic);

    [Theory]
    [InlineData("public int Count { get; set; } public WidgetSpec(int other) { }")]
    [InlineData("[JsonPropertyName(\"total\")] public int Count { get; set; } public WidgetSpec(int total) { }")]
    [InlineData("public int Count; public WidgetSpec(int count) { }")]
    [InlineData("public int Count { get; set; } [JsonPropertyName(\"other\")] public int COUNT { get; set; } public WidgetSpec(int count) { }")]
    public void ConstructorMustBindEvenWithoutRequiredMembers(string members) =>
        RejectBoth(Source(members), "must bind to exactly one");

    [Theory]
    [InlineData("[JsonRequired] public int Count { private get; set; }", "public getter")]
    [InlineData("public required int Count;", "must have [JsonInclude]")]
    [InlineData("public Data(int count, int extra) { } public int Count { get; }", "parameter 'extra'")]
    public void SchemalessTypesValidateTheSameContract(string members, string diagnostic) =>
        RejectBoth(Source("[KubebuilderValidation(Schemaless = true)] public Data? Data { get; set; }",
            $"public partial class Data {{ {members} }}"), diagnostic);

    private static string Schemaless(string source) => source.Replace("public WidgetSpec? Spec",
        "[KubebuilderValidation(Schemaless = true)] public WidgetSpec? Spec", StringComparison.Ordinal);

    [Fact]
    public void OptionalConstructorBoundGettersSurviveSchemaPruningAndRoundTrip()
    {
        var source = Source("""
            [JsonRequired] public int Count { get; }
            public string? Label { get; }
            [JsonPropertyName("max")] public int Limit { get; }
            public int Computed => Count + 1;
            [JsonConstructor] private WidgetSpec(int count, string? label, int limit = 7) =>
                (Count, Label, Limit) = (count, label, limit);
            public WidgetSpec DeepCopy() => new(Count, Label, Limit);
            """);
        var schema = SpecSchema(source);
        Assert.Equal(["count"], schema["required"]!.AsArray().Select(n => (string?)n));
        Assert.Equal("string", (string?)schema["properties"]!["label"]!["type"]);
        Assert.Equal("integer", (string?)schema["properties"]!["max"]!["type"]);
        Assert.Null(schema["properties"]!["computed"]);

        using var code = GeneratedCode.Build(source);
        var type = code.Type("T.Widget");
        var widget = KubeJsonSerializer.Deserialize("""{"spec":{"count":4,"label":"abc","max":9}}""", type)!;
        var written = KubeJsonSerializer.Serialize(widget, type);
        dynamic read = KubeJsonSerializer.Deserialize(written, type)!;
        Assert.Equal("abc", (string)read.Spec.Label);
        Assert.Equal(9, (int)read.Spec.Limit);
        dynamic defaults = KubeJsonSerializer.Deserialize("""{"spec":{"count":4}}""", type)!;
        Assert.Null((string?)defaults.Spec.Label);
        Assert.Equal(7, (int)defaults.Spec.Limit);
    }

    [Theory]
    [InlineData(true, "$type")]
    [InlineData(false, "$type")]
    [InlineData(true, "kind")]
    [InlineData(false, "kind")]
    [InlineData(true, "Kind")]
    [InlineData(false, "Kind")]
    public void PolymorphicDiscriminatorsCannotShadowBaseOrDerivedMembers(bool onBase, string wireName)
    {
        var attribute = wireName == "$type" ? "" : """[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]""";
        var member = $$"""[JsonPropertyName("{{wireName}}")] public string? Value { get; set; }""";
        var source = Source("public Pet? Pet { get; set; }", $$"""
            {{attribute}}
            [JsonDerivedType(typeof(Cat), "cat")]
            public partial class Pet { {{(onBase ? member : "")}} }
            public partial class Cat : Pet { {{(onBase ? "" : member)}} }
            """);
        RejectBoth(source, "collides with JSON property");
        RejectBoth(Schemaless(source), "collides with JSON property");
    }

    [Theory]
    [InlineData("abstract class")]
    [InlineData("interface")]
    public void PolymorphicDiscriminatorsCheckIncludedDerivedFields(string kind)
    {
        var source = Source("public Pet? Pet { get; set; }", $$"""
            [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind"), JsonDerivedType(typeof(Cat), "cat")]
            public {{kind}} Pet { }
            public partial class Cat : Pet { [JsonInclude] internal int Kind = 0; }
            """);
        RejectBoth(source, "collides with JSON property");
    }

    [Fact]
    public void RawSourceGeneratedMetadataChecksDiscriminatorSpellingExactly()
    {
        using var code = GeneratedCode.Build(Source("", """
            [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind"), JsonDerivedType(typeof(Cat), "cat")]
            public class Pet { }
            public class Cat : Pet { [JsonPropertyName("kind")] public int Kind { get; set; } }
            [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind"), JsonDerivedType(typeof(Dog), "dog")]
            public class Animal { }
            public class Dog : Animal { public int Kind { get; set; } }
            [JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata, PropertyNameCaseInsensitive = true)]
            [JsonSerializable(typeof(Pet)), JsonSerializable(typeof(Animal))]
            internal partial class RawContext : JsonSerializerContext { }
            public class Probe
            {
                public string Exact() => JsonSerializer.Serialize(new Cat(), RawContext.Default.Pet);
                public int DifferentCase()
                {
                    var json = JsonSerializer.Serialize(new Dog { Kind = 7 }, RawContext.Default.Animal);
                    return ((Dog)JsonSerializer.Deserialize(json, RawContext.Default.Animal)!).Kind;
                }
            }
            """));
        dynamic probe = code.New("T.Probe");
        Assert.Contains("conflicts", Assert.Throws<InvalidOperationException>(() => { probe.Exact(); }).Message);
        Assert.Equal(7, (int)probe.DifferentCase());
    }

    [Theory]
    [InlineData("[JsonPolymorphic]", "requires at least one")]
    [InlineData("[JsonDerivedType(typeof(string), \"cat\")]", "does not implement or inherit")]
    [InlineData("[JsonDerivedType(typeof(Cat), \"cat\"), JsonDerivedType(typeof(Pet), \"cat\")]", "duplicate typeDiscriminator")]
    [InlineData("[JsonPolymorphic(TypeDiscriminatorPropertyName = \"$id\"), JsonDerivedType(typeof(Cat), \"cat\")]", "reserved")]
    public void ConcretePolymorphicContractsAreValidated(string attributes, string diagnostic)
    {
        var source = Source("public Pet? Pet { get; set; }", $$"""
            {{attributes}}
            public partial class Pet { }
            public partial class Cat : Pet { }
            """);
        RejectBoth(source, diagnostic);
        RejectBoth(Schemaless(source), diagnostic);
    }

    [Fact]
    public void ConcretePolymorphicContractsValidateDerivedWireMembers()
    {
        var source = Source("public Pet? Pet { get; set; }", """
            [JsonDerivedType(typeof(Cat), "cat")]
            public partial class Pet { }
            public partial class Cat : Pet { [JsonRequired] public int Lives; }
            """);
        RejectBoth(source, "must have [JsonInclude]");
        RejectBoth(Schemaless(source), "must have [JsonInclude]");
    }

    [Theory]
    [InlineData("", "$type")]
    [InlineData("[JsonPolymorphic(TypeDiscriminatorPropertyName = \"type\"), JsonDerivedType(typeof(Pet), \"pet\")]", "type")]
    [InlineData("[JsonPolymorphic(TypeDiscriminatorPropertyName = null)]", "$type")]
    [InlineData("[JsonPolymorphic(TypeDiscriminatorPropertyName = \"\")]", "")]
    [InlineData("[JsonPolymorphic(TypeDiscriminatorPropertyName = \"  \")]", "  ")]
    public void ConcretePolymorphicBasesPreserveDerivedData(string attributes, string discriminator)
    {
        var source = Source("public Pet? Pet { get; set; }", $$"""
            {{attributes}}
            [JsonDerivedType(typeof(Cat), "cat")]
            public partial class Pet { public string? Name { get; set; } }
            public partial class Cat : Pet
            {
                [JsonIgnore] public string? Type { get; set; }
                public int Lives { get; set; }
            }
            """);
        var schema = SpecSchema(source)["properties"]!["pet"]!;
        Assert.Equal("object", (string?)schema["type"]);
        Assert.True((bool)schema["x-kubernetes-preserve-unknown-fields"]!);
        Assert.Equal("string", (string?)schema["properties"]!["name"]!["type"]);

        using var code = GeneratedCode.Build(source);
        Assert.Contains("JsonSerializable(typeof(global::T.Cat)", code.Content);
        dynamic spec = code.New("T.WidgetSpec");
        spec.Pet = code.New("T.Cat");
        spec.Pet.Name = "Misty";
        spec.Pet.Lives = 9;
        var type = code.Type("T.WidgetSpec");
        var json = KubeJsonSerializer.Serialize((object)spec, type);
        Assert.Equal("cat", (string?)JsonNode.Parse(json)!["pet"]![discriminator]);
        dynamic read = KubeJsonSerializer.Deserialize(json, type)!;
        Assert.Equal(code.Type("T.Cat"), (Type)read.Pet.GetType());
        Assert.Equal("Misty", (string)read.Pet.Name);
        Assert.Equal(9, (int)read.Pet.Lives);
    }

    [Fact]
    public void RawSourceGeneratedMetadataRejectsRequiredExtensionDataAndCaseCollisions()
    {
        using var code = GeneratedCode.Build(Source("", """
            public class RequiredExtension
            {
                [JsonRequired, JsonExtensionData] public JsonObject Extra { get; set; } = new();
            }
            public class RequiredKeyword
            {
                [JsonExtensionData] public required JsonObject Extra { get; set; }
            }
            public class Collision
            {
                public int Foo { get; set; }
                [JsonPropertyName("FOO")] public int Other { get; set; }
            }
            [JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata, PropertyNameCaseInsensitive = true)]
            [JsonSerializable(typeof(RequiredExtension)), JsonSerializable(typeof(RequiredKeyword)), JsonSerializable(typeof(Collision))]
            internal partial class RawContext : JsonSerializerContext { }
            public class Probe
            {
                public void ReadAttribute() => JsonSerializer.Deserialize("{}", RawContext.Default.RequiredExtension);
                public void ReadKeyword() => JsonSerializer.Deserialize("{}", RawContext.Default.RequiredKeyword);
                public void ReadCollision() => JsonSerializer.Deserialize("{}", RawContext.Default.Collision);
            }
            """));
        dynamic probe = code.New("T.Probe");
        Assert.Contains("extension data", Assert.Throws<InvalidOperationException>(() => { probe.ReadAttribute(); }).Message);
        Assert.Contains("extension data", Assert.Throws<InvalidOperationException>(() => { probe.ReadKeyword(); }).Message);
        Assert.Contains("collides", Assert.Throws<InvalidOperationException>(() => { probe.ReadCollision(); }).Message);
    }

    [Theory]
    [InlineData("[JsonRequired, JsonExtensionData] public")]
    [InlineData("[JsonExtensionData] public required")]
    [InlineData("[Required, JsonExtensionData] public")]
    [InlineData("[KubebuilderValidation(Required = true), JsonExtensionData] public")]
    [InlineData("// +kubebuilder:validation:Required\n[JsonExtensionData] public")]
    [InlineData("// +k8s:required\n[JsonExtensionData] public")]
    public void ExtensionDataCannotBeRequired(string declaration)
    {
        var source = Source($"{declaration} JsonObject Extra {{ get; set; }} = new();");
        RejectBoth(source, "cannot be required");
        RejectBoth(Schemaless(source), "cannot be required");
    }

    [Theory]
    [InlineData("[JsonExtensionData] public JsonObject? Extra;", "must have [JsonInclude]")]
    [InlineData("[JsonInclude, JsonExtensionData] public readonly JsonObject Extra = new();", "readable and writable")]
    [InlineData("[JsonExtensionData] public JsonObject Extra { get; } = new();", "readable and writable")]
    [InlineData("[JsonExtensionData] public Dictionary<string, JsonElement> Extra { get; } = new();", "readable and writable")]
    [InlineData("[JsonExtensionData] public JsonObject? Extra { get; private set; }", "readable and writable")]
    [InlineData("[JsonExtensionData] public JsonObject? Extra { private get; set; }", "readable and writable")]
    [InlineData("[JsonPropertyName(\"extra\")] [JsonExtensionData] public JsonObject? Extra { get; set; }", "cannot use [JsonPropertyName]")]
    [InlineData("[JsonExtensionData] public Dictionary<string, int>? Extra { get; set; }", "IDictionary<string, JsonElement>")]
    [InlineData("[JsonExtensionData] public Dictionary<int, object>? Extra { get; set; }", "IDictionary<string, JsonElement>")]
    [InlineData("[JsonExtensionData] public Dictionary<string, JsonElement?>? Extra { get; set; }", "IDictionary<string, JsonElement>")]
    [InlineData("[JsonExtensionData] public IReadOnlyDictionary<string, object>? Extra { get; set; }", "IDictionary<string, JsonElement>")]
    [InlineData("[JsonExtensionData] public JsonObject? Extra { get; set; } [JsonInclude, JsonExtensionData] internal JsonObject? Other { get; set; }", "multiple [JsonExtensionData]")]
    public void InvalidExtensionDataFailsBeforeSchemaFiltering(string members, string diagnostic)
    {
        var source = Source(members);
        RejectBoth(source, diagnostic);
        RejectBoth(Schemaless(source), diagnostic);
    }

    [Theory]
    [InlineData("public interface Extras : IDictionary<string, object> { }")]
    [InlineData("public class Extras : Dictionary<string, JsonElement> { public Extras(int size) : base(size) { } }")]
    public void ExtensionDictionaryMustBeConstructibleForUnknownKeys(string declaration) =>
        RejectBoth(Source("[JsonExtensionData] public Extras? Extra { get; set; }", declaration), "public parameterless constructor");

    [Fact]
    public void EvenHiddenExtensionDataDeclarationsConflictAcrossTheHierarchy()
    {
        var source = Source("[JsonExtensionData] public new JsonObject? Extra { get; set; }",
            "public partial class Base { [JsonExtensionData] public JsonObject? Extra { get; set; } }")
            .Replace("class WidgetSpec", "class WidgetSpec : Base", StringComparison.Ordinal);
        RejectBoth(source, "multiple [JsonExtensionData]");
    }

    [Theory]
    [InlineData("[JsonInclude, JsonExtensionData] internal JsonObject? Extra;")]
    [InlineData("[JsonInclude, JsonExtensionData] internal JsonObject? Extra { get; set; }")]
    public void InternalExtensionDataPreservesUnknownFieldsRegardlessOfVisibilityFilter(string declaration)
    {
        var source = Source("public int Value { get; set; } " + declaration);
        foreach (var ignore in new[] { true, false })
        {
            var schema = SpecSchema(source, new CrdGeneratorOptions { IgnoreUnexportedFields = ignore });
            Assert.True((bool)schema["x-kubernetes-preserve-unknown-fields"]!);
            Assert.Null(schema["properties"]!["extra"]);
        }

        using var code = GeneratedCode.Build(source);
        var type = code.Type("T.WidgetSpec");
        const string input = """{"value":1,"foo":"x"}""";
        var written = KubeJsonSerializer.Serialize(KubeJsonSerializer.Deserialize(input, type)!, type);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(input), JsonNode.Parse(written)));
    }

    [Theory]
    [InlineData("[JsonInclude, JsonExtensionData] public JsonObject? Extra;")]
    [InlineData("[JsonExtensionData] public JsonObject? Extra { get; set; }")]
    [InlineData("[JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }")]
    [InlineData("[JsonExtensionData] public Dictionary<string, object>? Extra { get; set; }")]
    [InlineData("[JsonExtensionData] public IDictionary<string, JsonElement>? Extra { get; set; }")]
    [InlineData("[JsonExtensionData] public IDictionary<string, object>? Extra { get; set; }")]
    public void ExtensionDataRoundTripsAsFlattenedKeys(string declaration)
    {
        var source = Source(declaration);
        Assert.True((bool)SpecSchema(source)["x-kubernetes-preserve-unknown-fields"]!);
        using var code = GeneratedCode.Build(source);
        var type = code.Type("T.Widget");
        const string input = """{"spec":{"unknown":{"x":1}}}""";
        var widget = KubeJsonSerializer.Deserialize(input, type)!;
        var written = KubeJsonSerializer.Serialize(widget, type);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(input)!["spec"], JsonNode.Parse(written)!["spec"]));
    }

    [Theory]
    [InlineData("[JsonRequired]")]
    [InlineData("[Required]")]
    [InlineData("[KubebuilderValidation(Required = true)]")]
    [InlineData("// +kubebuilder:validation:Required")]
    [InlineData("// +k8s:required")]
    public void RequiredInternalPropertyCannotBeSilentlyOmitted(string marker)
    {
        var source = Source($"{marker}\n[JsonInclude] internal int Count {{ get; set; }}");
        foreach (var input in new[] { source, Schemaless(source) })
        {
            var error = Assert.Throws<InvalidOperationException>(() => Crd(input, new CrdGeneratorOptions { IgnoreUnexportedFields = true })).Message;
            Assert.Contains("ignoreUnexportedFields=true", error);
            Assert.Contains("crd:ignoreUnexportedFields=false", error);
        }

        var schema = SpecSchema(source);
        Assert.Equal("integer", (string?)schema["properties"]!["count"]!["type"]);
        Assert.Equal("count", (string?)schema["required"]![0]);
    }

    [Fact]
    public void InternalRequiredModifierIsValidatedOnInternalTypes()
    {
        var source = Source("[JsonInclude] internal required int Count { get; set; }")
            .Replace("public partial class", "internal partial class", StringComparison.Ordinal);
        Assert.Contains("ignoreUnexportedFields=true", Assert.Throws<InvalidOperationException>(() => Crd(source, new CrdGeneratorOptions { IgnoreUnexportedFields = true })).Message);
        var schema = SpecSchema(source);
        Assert.Equal("count", (string?)schema["required"]![0]);
        using var code = GeneratedCode.Build(source);
        var type = code.Type("T.Widget");
        Assert.Throws<System.Text.Json.JsonException>(() => KubeJsonSerializer.Deserialize("""{"spec":{}}""", type));
    }

    [Fact]
    public void OptionalInternalJsonIncludeStillHonorsVisibility()
    {
        var source = Source("[JsonInclude] internal int? Count { get; set; } = 3; private int backing = 1; public int Other { get => backing; set => backing = value; }");
        Assert.Null(SpecSchema(source, new CrdGeneratorOptions { IgnoreUnexportedFields = true })["properties"]!["count"]);
        var schema = SpecSchema(source);
        Assert.NotNull(schema["properties"]!["count"]);
        Assert.Null(schema["properties"]!["backing"]);
        Assert.Equal(["other"], schema["required"]!.AsArray().Select(n => (string?)n));
    }

    [Fact]
    public void InternalJsonRequiredPropertyIsMandatoryInGeneratedMetadata()
    {
        using var code = GeneratedCode.Build(Source("[JsonInclude, JsonRequired] internal int Count { get; set; }"));
        var type = code.Type("T.Widget");
        var widget = KubeJsonSerializer.Deserialize("""{"spec":{"count":42}}""", type)!;
        Assert.Contains("\"count\":42", KubeJsonSerializer.Serialize(widget, type));
        Assert.Throws<System.Text.Json.JsonException>(() => KubeJsonSerializer.Deserialize("""{"spec":{}}""", type));
    }

    [Theory]
    [InlineData("[JsonPropertyName(\"Foo\")] public int A { get; set; }", "foo")]
    [InlineData("public int Foo { get; set; }", "FOO")]
    [InlineData("[JsonInclude] internal int Foo { get; set; }", "FOO")]
    [InlineData("public int Foo => 1;", "FOO")]
    [InlineData("[JsonPropertyName(\"Å\")] public int A { get; set; }", "å")]
    public void EffectiveJsonNamesAreUniqueIgnoringCase(string first, string secondName)
    {
        var source = Source($"{first} [JsonPropertyName(\"{secondName}\")] public int Bar {{ get; set; }}");
        RejectBoth(source, "case-insensitive");
        RejectBoth(Schemaless(source), "case-insensitive");
    }

    [Fact]
    public void RenamedBasePropertyStillParticipatesInNameValidation()
    {
        var source = Source("""
            [JsonPropertyName("new")] public new int Value { get; set; }
            [JsonPropertyName("OLD")] public int Other { get; set; }
            """, """
            public partial class Base { [JsonPropertyName("old")] public int Value { get; set; } }
            """).Replace("class WidgetSpec", "class WidgetSpec : Base", StringComparison.Ordinal);
        RejectBoth(source, "case-insensitive");
    }

    [Fact]
    public void AlwaysIgnoredMembersDoNotConflictWithWireNames()
    {
        var source = Source("""
            [JsonIgnore] public int Foo { get; set; }
            [JsonPropertyName("FOO")] public int Bar { get; set; }
            """);
        Assert.Equal("FOO", Assert.Single(SpecSchema(source)["properties"]!.AsObject()).Key);
        using var code = GeneratedCode.Build(source);
        var type = code.Type("T.Widget");
        var widget = KubeJsonSerializer.Deserialize("""{"spec":{"foo":42}}""", type)!;
        Assert.Contains("\"FOO\":42", KubeJsonSerializer.Serialize(widget, type));
    }

    [Fact]
    public void PrivateConstructorBindsEveryMemberByClrName()
    {
        var source = Source("""
            [JsonRequired, JsonPropertyName("total")] public int Count { get; }
            [JsonInclude, JsonRequired] public readonly string Name;
            [JsonConstructor] private WidgetSpec(int count, string name) => (Count, Name) = (count, name);
            public WidgetSpec DeepCopy() => new(Count, Name);
            """);
        var spec = SpecSchema(source);
        Assert.Equal(["name", "total"], spec["required"]!.AsArray().Select(n => (string?)n));
        using var code = GeneratedCode.Build(source);
        var type = code.Type("T.Widget");
        const string input = """{"spec":{"total":42,"name":"widget"}}""";
        var widget = KubeJsonSerializer.Deserialize(input, type)!;
        var written = KubeJsonSerializer.Serialize(widget, type);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(input)!["spec"], JsonNode.Parse(written)!["spec"]));
        Assert.NotNull(KubeJsonSerializer.Deserialize(written, type));
        Assert.Throws<System.Text.Json.JsonException>(() => KubeJsonSerializer.Deserialize("""{"spec":{"total":42}}""", type));
    }

    [Fact]
    public void MarkerRequiredGetterOnlyPropertyIsIncludedWhenConstructorBound()
    {
        var source = Source("""
            [Required] public int Count { get; }
            public WidgetSpec(int count) => Count = count;
            public WidgetSpec DeepCopy() => new(Count);
            """);
        Assert.Equal("count", (string?)SpecSchema(source)["required"]![0]);
        using var code = GeneratedCode.Build(source);
        var type = code.Type("T.Widget");
        var widget = KubeJsonSerializer.Deserialize("""{"spec":{"count":42}}""", type)!;
        Assert.Contains("\"count\":42", KubeJsonSerializer.Serialize(widget, type));
    }

    [Theory]
    [InlineData("[JsonRequired] public int Count { get; private set; }")]
    [InlineData("[JsonRequired] public int Count { get; }")]
    [InlineData("[JsonRequired, JsonInclude] public int Count { get; }")]
    [InlineData("[JsonRequired, JsonInclude] public readonly int Count;")]
    [InlineData("[Required] public int Count { get; }")]
    [InlineData("// +k8s:required\npublic int Count { get; private set; }")]
    [InlineData("[JsonRequired] public int Count { get; } public WidgetSpec() { } public WidgetSpec(int count) { }")]
    public void RequiredMemberNeedsDeserializationPath(string members) =>
        RejectBoth(Source(members), "matching deserialization constructor parameter");

    [Fact]
    public void UnmodifiedStjMetadataRequiresSetterEvenForConstructorBoundMembers()
    {
        // Keep these types outside Widget's graph to exercise the SDK source generator directly.
        using var code = GeneratedCode.Build(Source("", """
            public class PrivateSetter { [JsonRequired] public int Count { get; private set; } }
            public class ConstructorOnly(int count) { [JsonRequired] public int Count { get; } = count; }
            public class ReadOnlyField
            {
                [JsonInclude, JsonRequired] public readonly int Count;
                [JsonConstructor] private ReadOnlyField(int count) => Count = count;
            }
            [JsonSerializable(typeof(ReadOnlyField))]
            [JsonSerializable(typeof(PrivateSetter))]
            [JsonSerializable(typeof(ConstructorOnly))]
            internal partial class RawContext : JsonSerializerContext { }
            public class Probe
            {
                public void ReadField() => JsonSerializer.Deserialize("{}", RawContext.Default.ReadOnlyField);
                public void ReadPrivateSetter() => JsonSerializer.Deserialize("{}", RawContext.Default.PrivateSetter);
                public void ReadConstructorOnly() => JsonSerializer.Deserialize("{}", RawContext.Default.ConstructorOnly);
            }
            """));
        dynamic probe = code.New("T.Probe");
        Assert.Contains("setter", Assert.Throws<InvalidOperationException>(() => { probe.ReadField(); }).Message);
        Assert.Contains("setter", Assert.Throws<InvalidOperationException>(() => { probe.ReadPrivateSetter(); }).Message);
        Assert.Contains("setter", Assert.Throws<InvalidOperationException>(() => { probe.ReadConstructorOnly(); }).Message);
    }

    [Theory]
    [InlineData("[JsonInclude, JsonRequired] public int Count { get; private set; }")]
    [InlineData("[JsonInclude, JsonRequired] public int Count { private get; set; }")]
    [InlineData("[JsonInclude] public required int Count;")]
    [InlineData("[JsonInclude, JsonRequired] public int Count;")]
    [InlineData("[JsonInclude, JsonRequired] public readonly int Count; [JsonConstructor] public WidgetSpec(int count) => Count = count; public WidgetSpec DeepCopy() => new(Count);")]
    [InlineData("[JsonRequired] public int Count { get; } [JsonConstructor] private WidgetSpec(int count) => Count = count; public WidgetSpec DeepCopy() => new(Count);")]
    [InlineData("[JsonRequired] public int Count { get; } public WidgetSpec(int count) => Count = count; public WidgetSpec DeepCopy() => new(Count);")]
    [InlineData("[JsonRequired] public int Count { get; private set; } public WidgetSpec() { } [JsonConstructor] public WidgetSpec(int count) => Count = count;")]
    public void RequiredMembersRoundTripThroughSetterOrConstructor(string members)
    {
        var source = Source(members);
        var schema = SpecSchema(source);
        Assert.Equal("count", (string?)schema["required"]![0]);
        Assert.Equal("integer", (string?)schema["properties"]!["count"]!["type"]);
        using var code = GeneratedCode.Build(source);
        var type = code.Type("T.Widget");
        var widget = KubeJsonSerializer.Deserialize("""{"spec":{"count":42}}""", type)!;
        var written = KubeJsonSerializer.Serialize(widget, type);
        Assert.Contains("\"count\":42", written);
        Assert.NotNull(KubeJsonSerializer.Deserialize(written, type));
        Assert.Throws<System.Text.Json.JsonException>(() => KubeJsonSerializer.Deserialize("""{"spec":{}}""", type));
    }

    [Theory]
    [InlineData("string", "string?")]
    [InlineData("string?", "string")]
    public void RequiredGenericMemberChecksEveryNullabilityConstruction(string first, string second)
    {
        RejectBoth(Source("""
            [KubebuilderValidation(Schemaless = true)]
            public Container Data { get; set; } = new();
            """, $$"""
            public partial class Container
            {
                public Box<{{first}}> First { get; set; } = new();
                public Box<{{second}}> Second { get; set; } = new();
            }
            public partial class Box<T>
            {
                [JsonRequired] public T Value { get; set; } = default!;
            }
            """), "nullable required member");
    }

    [Theory]
    [InlineData("[JsonRequired] public", "[JsonIgnore]", "Always")]
    [InlineData("public required", "[JsonIgnore]", "Always")]
    [InlineData("[JsonRequired] public", "[JsonIgnore(Condition = JsonIgnoreCondition.Always)]", "Always")]
    [InlineData("public required", "[JsonIgnore(Condition = JsonIgnoreCondition.Always)]", "Always")]
    [InlineData("[JsonRequired] public", "[JsonIgnore(Condition = JsonIgnoreCondition.WhenReading)]", "WhenReading")]
    [InlineData("public required", "[JsonIgnore(Condition = JsonIgnoreCondition.WhenReading)]", "WhenReading")]
    public void IgnoredOnReadMemberCannotBeRequired(string declaration, string ignore, string condition) =>
        RejectBoth(Source($"{ignore} {declaration} int Count {{ get; set; }}"), $"JsonIgnoreCondition.{condition}");

    [Fact]
    public void SchemalessMembersStillCheckIgnoredRequiredFields() =>
        RejectBoth(Source("""
            [KubebuilderValidation(Schemaless = true)]
            public Data? Value { get; set; }
            """, """
            public partial class Data
            {
                [JsonInclude, JsonRequired, JsonIgnore] public int Count;
            }
            """), "JsonIgnoreCondition.Always");

    [Theory]
    [InlineData("[JsonRequired] public")]
    [InlineData("public required")]
    [InlineData("[Required] public")]
    [InlineData("// +kubebuilder:validation:Required\npublic")]
    [InlineData("// +k8s:required\npublic")]
    [InlineData("[KubebuilderValidation(Required = true)] public")]
    public void DeserializeOnlyMemberCannotBeRequired(string declaration) =>
        RejectBoth(Source($$"""
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)]
            {{declaration}} int Count { get; set; }
            """), "JsonIgnoreCondition.WhenWriting");

    [Fact]
    public void DeserializeOnlyMemberIsOptionalAndReadable()
    {
        var source = Source("""
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)]
            public int Count { get; set; }
            """);
        var spec = SpecSchema(source);
        Assert.NotNull(spec["properties"]!["count"]);
        Assert.Null(spec["required"]);
        using var code = GeneratedCode.Build(source);
        var type = code.Type("T.Widget");
        dynamic widget = KubeJsonSerializer.Deserialize("""{"spec":{"count":42}}""", type)!;
        Assert.Equal(42, (int)widget.Spec.Count);
        Assert.DoesNotContain("\"count\"", KubeJsonSerializer.Serialize((object)widget, type));
    }

    private const string Converter = """
        public sealed class NumberConverter<T> : JsonConverter<T>
        {
            public override T Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
                (T)(object)reader.GetInt32();
            public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
                writer.WriteNumberValue((int)(object)value!);
        }
        """;

    [Theory]
    [InlineData("object", true)]
    [InlineData("object", false)]
    [InlineData("Animal", true)]
    [InlineData("Animal", false)]
    public void GenericConverterRequiresAnExactTarget(string target, bool onMember)
    {
        var attribute = $"[JsonConverter(typeof(NumberConverter<{target}>))]";
        RejectBoth(Source((onMember ? attribute : "") + " public Cat? Pet { get; set; }", $$"""
            public partial class Animal { }
            {{(onMember ? "" : attribute)}}
            public partial class Cat : Animal { }
            {{Converter}}
            """), "incompatible [JsonConverter");
    }

    [Fact]
    public void ExactAndNullableConverterTargetsRoundTrip()
    {
        var source = Source("""
            [JsonConverter(typeof(NumberConverter<object>))] public object? Value { get; set; }
            [JsonConverter(typeof(NumberConverter<int>))] public int Count { get; set; }
            [JsonConverter(typeof(NumberConverter<int>))] public int? Limit { get; set; }
            """, Converter);
        _ = SpecSchema(source);
        using var code = GeneratedCode.Build(source);
        var type = code.Type("T.WidgetSpec");
        const string input = """{"value":7,"count":8,"limit":9}""";
        var written = KubeJsonSerializer.Serialize(KubeJsonSerializer.Deserialize(input, type)!, type);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(input), JsonNode.Parse(written)));
    }

    [Fact]
    public void RawSourceGeneratedMetadataChecksConverterTargets()
    {
        using var code = GeneratedCode.Build(Source("", Converter + """
            public class Animal { }
            public class Cat : Animal { }
            public class ObjectTarget { [JsonConverter(typeof(NumberConverter<object>))] public Cat? Pet { get; set; } }
            public class BaseTarget { [JsonConverter(typeof(NumberConverter<Animal>))] public Cat? Pet { get; set; } }
            public sealed class RejectFactory : JsonConverterFactory
            {
                public override bool CanConvert(Type type) => false;
                public override JsonConverter CreateConverter(Type type, JsonSerializerOptions options) => throw new NotSupportedException();
            }
            public class FactoryTarget { [JsonConverter(typeof(RejectFactory))] public Cat? Pet { get; set; } }
            [JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
            [JsonSerializable(typeof(ObjectTarget)), JsonSerializable(typeof(BaseTarget)), JsonSerializable(typeof(FactoryTarget))]
            internal partial class RawContext : JsonSerializerContext { }
            public class Probe
            {
                public void ReadObject() => JsonSerializer.Deserialize("{}", RawContext.Default.ObjectTarget);
                public void ReadBase() => JsonSerializer.Deserialize("{}", RawContext.Default.BaseTarget);
                public void ReadFactory() => JsonSerializer.Deserialize("{}", RawContext.Default.FactoryTarget);
            }
            """));
        dynamic probe = code.New("T.Probe");
        Assert.Throws<InvalidOperationException>(() => { probe.ReadObject(); });
        Assert.Throws<InvalidOperationException>(() => { probe.ReadBase(); });
        Assert.Throws<InvalidOperationException>(() => { probe.ReadFactory(); });
    }

    [Theory]
    [InlineData("Cat")]
    [InlineData("Pet")]
    public void PolymorphicTargetsCannotUseCustomConverters(string target)
    {
        var attribute = $"[JsonConverter(typeof(NumberConverter<{target}>))]";
        RejectBoth(Source("public Pet? Value { get; set; }", $$"""
            [JsonDerivedType(typeof({{target}}), "pet")]
            {{(target == "Pet" ? attribute : "")}}
            public partial class Pet { }
            {{(target == "Cat" ? attribute : "")}}
            public partial class Cat : Pet { }
            {{Converter}}
            """), target == "Pet" ? "cannot combine [JsonConverter]" : "cannot use a target with [JsonConverter]");
    }

    [Theory]
    [InlineData("abstract class", "[JsonDerivedType(typeof(Cat), \"cat\")]")]
    [InlineData("interface", "[JsonPolymorphic]")]
    [InlineData("class", "[JsonPolymorphic, JsonDerivedType(typeof(Cat), \"cat\")]")]
    public void PolymorphicBaseCannotUseCustomConverter(string kind, string attributes)
    {
        RejectBoth(Source("public Pet? Value { get; set; }", $$"""
            {{attributes}}
            [JsonConverter(typeof(NumberConverter<Pet>))]
            public {{kind}} Pet { }
            public class Cat : Pet { }
            {{Converter}}
            """), "cannot combine [JsonConverter]");
    }

    [Theory]
    [InlineData("k8s.Models.V1Status", "new()")]
    [InlineData("k8s.Models.IntOrString", "42")]
    [InlineData("string", "\"value\"")]
    [InlineData("List<int>", "[42]")]
    public void MemberConverterOverridesBuiltInSchema(string type, string initializer)
    {
        var source = Source($$"""
            [JsonConverter(typeof(TextConverter))]
            public {{type}}? Opaque { get; set; } = {{initializer}};
            // +kubebuilder:validation:Type=string
            [JsonConverter(typeof(TextConverter))]
            public {{type}}? Result { get; set; } = {{initializer}};
            // +kubebuilder:validation:XIntOrString
            [JsonConverter(typeof(TextConverter))]
            public {{type}}? Code { get; set; } = {{initializer}};
            """, $$"""
            public sealed class TextConverter : JsonConverter<{{type}}>
            {
                public override {{type}} Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => {{initializer}};
                public override void Write(Utf8JsonWriter writer, {{type}} value, JsonSerializerOptions options) =>
                    writer.WriteStringValue("OK");
            }
            """);
        var props = SpecSchema(source)["properties"]!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"x-kubernetes-preserve-unknown-fields":true}"""), props["opaque"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"type":"string"}"""), props["result"]));
        Assert.True((bool)props["code"]!["x-kubernetes-int-or-string"]!);
        using var code = GeneratedCode.Build(source);
        var json = KubeJsonSerializer.Serialize((object)code.New("T.WidgetSpec"), code.Type("T.WidgetSpec"));
        Assert.Equal("OK", (string?)JsonNode.Parse(json)!["result"]);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void ConcreteConverterSchemaFollowsExplicitWireContract(bool onType, bool explicitType)
    {
        var attributes = (explicitType ? "// +kubebuilder:validation:Type=integer\n" : "") +
            "[JsonConverter(typeof(CatConverter))]";
        var source = Source($$"""
            {{(onType ? "" : attributes)}}
            public Cat? Pet { get; set; }
            public List<Cat>? Cats { get; set; }
            public Dictionary<string, Cat>? Map { get; set; }
            """, $$"""
            {{(onType ? attributes : "")}}
            public partial class Cat { public int Age { get; set; } }
            public sealed class CatConverter : JsonConverter<Cat>
            {
                public override Cat Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
                    new Cat { Age = reader.GetInt32() };
                public override void Write(Utf8JsonWriter writer, Cat value, JsonSerializerOptions options) =>
                    writer.WriteNumberValue(value.Age);
            }
            """);
        var props = SpecSchema(source)["properties"]!;
        var expected = JsonNode.Parse(explicitType ? """{"type":"integer"}""" : """{"x-kubernetes-preserve-unknown-fields":true}""");
        Assert.True(JsonNode.DeepEquals(expected, props["pet"]), props["pet"]!.ToJsonString());
        foreach (var nested in new[] { props["cats"]!["items"]!, props["map"]!["additionalProperties"]! })
        {
            if (onType)
            {
                Assert.True(JsonNode.DeepEquals(expected, nested), nested.ToJsonString());
            }
            else
            {
                Assert.Equal("integer", (string?)nested["properties"]!["age"]!["type"]);
            }
        }

        using var code = GeneratedCode.Build(source);
        var type = code.Type("T.WidgetSpec");
        var input = onType ? """{"pet":5,"cats":[6],"map":{"cat":7}}""" : """{"pet":5}""";
        var written = KubeJsonSerializer.Serialize(KubeJsonSerializer.Deserialize(input, type)!, type);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(input), JsonNode.Parse(written)));
    }

    [Fact]
    public void ConvertedTypesRespectMemberConstraintsWithoutChangingOtherUses()
    {
        var source = Source("""
            /// <summary>Number of lives.</summary>
            // +kubebuilder:validation:Type=integer
            // +kubebuilder:validation:Minimum=1
            public Cat? Count { get; set; }
            // +kubebuilder:validation:XIntOrString
            public Cat? Code { get; set; }
            public Cat? Other { get; set; }
            """, Converter + """
            [JsonConverter(typeof(NumberConverter<Cat>))]
            public class Cat { public int Age { get; set; } }
            """);
        var props = SpecSchema(source)["properties"]!;
        Assert.Equal("integer", (string?)props["count"]!["type"]);
        Assert.Equal("Number of lives.", (string?)props["count"]!["description"]);
        Assert.Equal(1, (int)props["count"]!["minimum"]!);
        Assert.True((bool)props["code"]!["x-kubernetes-int-or-string"]!);
        Assert.True((bool)props["other"]!["x-kubernetes-preserve-unknown-fields"]!);
    }

    [Fact]
    public void RootResourceCannotOverrideItsWireShape()
    {
        var source = Source("", Converter).Replace("public partial class Widget :", """
            [KubebuilderObject(Root = true), JsonConverter(typeof(NumberConverter<Widget>))]
            public partial class Widget :
            """, StringComparison.Ordinal);
        Assert.Contains("CRD root cannot use [JsonConverter]", Assert.Throws<InvalidOperationException>(() => Crd(source)).Message);
    }

    [Theory]
    [InlineData("JsonStringEnumConverter", "JsonStringEnumConverter<TEnum>")]
    [InlineData("BadEnumConv", "JsonStringEnumConverter<TEnum>")]
    [InlineData("DynamicConverter", "RequiresDynamicCode")]
    [InlineData("TrimConverter", "RequiresUnreferencedCode")]
    [InlineData("DynamicConstructor", "RequiresDynamicCode")]
    [InlineData("TrimConstructor", "RequiresUnreferencedCode")]
    public void ConverterMustSupportNativeAot(string converter, string diagnostic) =>
        RejectBoth(Source("public Mode Mode { get; set; }", $$"""
            [JsonConverter(typeof({{converter}}))]
            public enum Mode { Fast, Slow }
            public sealed class BadEnumConv : JsonStringEnumConverter { }
            [RequiresDynamicCode("Dynamic")]
            public sealed class DynamicConverter : JsonStringEnumConverter<Mode> { }
            [RequiresUnreferencedCode("Trim")]
            public sealed class TrimConverter : JsonStringEnumConverter<Mode> { }
            public sealed class DynamicConstructor : JsonStringEnumConverter<Mode>
            {
                [RequiresDynamicCode("Dynamic")] public DynamicConstructor() { }
            }
            public sealed class TrimConstructor : JsonStringEnumConverter<Mode>
            {
                [RequiresUnreferencedCode("Trim")] public TrimConstructor() { }
            }
            """), diagnostic);

    [Theory]
    [InlineData("[JsonConverter(typeof(JsonNumberEnumConverter<Other>))] public Mode? Value { get; set; }", "")]
    [InlineData("public Mode Value { get; set; }", "[JsonConverter(typeof(JsonNumberEnumConverter<Other>))]")]
    [InlineData("public Dictionary<Mode, int>? Values { get; set; }", "[JsonConverter(typeof(JsonNumberEnumConverter<Other>))]")]
    [InlineData("[JsonConverter(typeof(JsonStringEnumConverter<Other>))] public Mode Value { get; set; }", "")]
    [InlineData("[JsonConverter(typeof(JsonStringEnumConverter<Other>))] public Mode? Value { get; set; }", "")]
    [InlineData("[JsonConverter(typeof(OtherConverter))] public Mode? Value { get; set; }", "")]
    [InlineData("public Mode Value { get; set; }", "[JsonConverter(typeof(JsonStringEnumConverter<Other>))]")]
    [InlineData("public Dictionary<Mode, string>? Values { get; set; }", "[JsonConverter(typeof(JsonStringEnumConverter<Other>))]")]
    [InlineData("[JsonConverter(typeof(JsonStringEnumConverter<Mode>))] public Dictionary<Mode, string>? Values { get; set; }", "")]
    public void GenericEnumConverterMustMatchItsTarget(string member, string enumAttribute) =>
        RejectBoth(Source(member, $$"""
            {{enumAttribute}}
            public enum Mode { Fast, Slow }
            public enum Other { First, Second }
            public sealed class OtherConverter : JsonStringEnumConverter<Other> { }
            """), "incompatible");

    [Theory]
    [InlineData("JsonStringEnumConverter<Mode>")]
    [InlineData("GoodEnumConv")]
    public void GenericEnumConverterSupportsValuesAndKeys(string converter)
    {
        var source = Source($$"""
            public Mode Mode { get; set; }
            [JsonConverter(typeof({{converter}}))]
            public Mode? Optional { get; set; }
            public Dictionary<Mode, int> Counts { get; set; } = new();
            """, $$"""
            // +kubebuilder:validation:Type=string
            [JsonConverter(typeof({{converter}}))]
            public enum Mode { Fast, Slow }
            public sealed class GoodEnumConv : JsonStringEnumConverter<Mode> { }
            """);
        Assert.Contains("counts:", Crd(source));
        using var code = GeneratedCode.Build(source);
        var type = code.Type("T.Widget");
        var widget = KubeJsonSerializer.Deserialize("""{"spec":{"mode":"Slow","optional":"Fast","counts":{"Fast":42}}}""", type)!;
        var json = KubeJsonSerializer.Serialize(widget, type);
        Assert.Contains("\"mode\":\"Slow\"", json);
        Assert.Contains("\"optional\":\"Fast\"", json);
        Assert.Contains("\"Fast\":42", json);
    }

    [Fact]
    public void NumberEnumConvertersMatchIntegerSchemasAndMapKeySerialization()
    {
        var source = Source("""
            [KubebuilderDefault(Mode.Fast)]
            public Mode Mode { get; set; }
            [JsonConverter(typeof(JsonStringEnumConverter<Mode>))]
            public Mode Text { get; set; }
            public Dictionary<Mode, int> Counts { get; set; } = new();
            public List<Mode> Values { get; set; } = new();
            [KubebuilderExample(Level.High)]
            [JsonConverter(typeof(JsonNumberEnumConverter<Level>))]
            public Level? Number { get; set; }
            public Level Name { get; set; }
            public Permissions Bits { get; set; }
            """, """
            [JsonConverter(typeof(JsonNumberEnumConverter<Mode>))]
            public enum Mode { Slow = -1, Fast = 3, Alias = 3 }
            public enum Level : long { High = 4294967296 }
            [Flags, JsonConverter(typeof(JsonNumberEnumConverter<Permissions>))]
            public enum Permissions { Read = 1, Write = 2 }
            """);
        var properties = SpecSchema(source)["properties"]!;
        var mode = properties["mode"]!;
        Assert.Equal("integer", (string?)mode["type"]);
        Assert.Equal("int32", (string?)mode["format"]);
        Assert.Equal(3, (int)mode["default"]!);
        Assert.Equal([-1, 3], mode["enum"]!.AsArray().Select(n => (int)n!));
        Assert.Equal("integer", (string?)properties["values"]!["items"]!["type"]);
        Assert.Equal("string", (string?)properties["text"]!["type"]);
        Assert.Equal("object", (string?)properties["counts"]!["type"]);
        Assert.Equal("int64", (string?)properties["number"]!["format"]);
        Assert.Equal(4294967296L, (long)properties["number"]!["example"]!);
        Assert.Equal(4294967296L, (long)properties["number"]!["enum"]![0]!);
        Assert.Equal("High", (string?)properties["name"]!["enum"]![0]);
        Assert.Equal("integer", (string?)properties["bits"]!["type"]);
        Assert.Null(properties["bits"]!["enum"]);
        using var code = GeneratedCode.Build(source);
        var type = code.Type("T.Widget");
        const string json = """{"spec":{"mode":3,"text":"Slow","counts":{"Slow":42},"values":[-1],"number":4294967296,"name":"High","bits":3}}""";
        var widget = KubeJsonSerializer.Deserialize(json, type)!;
        var written = JsonNode.Parse(KubeJsonSerializer.Serialize(widget, type))!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json)!["spec"], written["spec"]), written.ToJsonString());
    }

    private const string CamelConverter = """
        public sealed class CamelModeConverter : JsonStringEnumConverter<Mode>
        {
            public CamelModeConverter() : base(JsonNamingPolicy.CamelCase) { }
        }
        """;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CustomEnumConverterNeedsExplicitContract(bool onMember)
    {
        const string converter = "[JsonConverter(typeof(CamelModeConverter))]";
        var source = Source((onMember ? converter : "") + " public Mode Mode { get; set; }",
            (onMember ? "" : converter) + " public enum Mode { Fast, Slow } " + CamelConverter);
        Assert.Contains("custom enum converter", Assert.Throws<InvalidOperationException>(() => Crd(source)).Message);

        using var code = GeneratedCode.Build(source);
        var type = code.Type("T.Widget");
        var widget = KubeJsonSerializer.Deserialize("""{"spec":{"mode":"fast"}}""", type)!;
        Assert.Contains("\"mode\":\"fast\"", KubeJsonSerializer.Serialize(widget, type));
    }

    [Fact]
    public void CustomEnumContractOverridesPascalCaseNames()
    {
        var source = Source("""
            // +kubebuilder:validation:Enum=fast;slow
            public Mode Mode { get; set; }
            // +kubebuilder:validation:Type=string
            public Mode Text { get; set; }
            // +kubebuilder:validation:Schemaless
            public Mode Opaque { get; set; }
            """, """
            [JsonConverter(typeof(CamelModeConverter))]
            public enum Mode { Fast, Slow }
            """ + CamelConverter);
        var properties = SpecSchema(source)["properties"]!;
        Assert.Equal(["fast", "slow"], properties["mode"]!["enum"]!.AsArray().Select(n => (string)n!));
        Assert.Equal("string", (string?)properties["text"]!["type"]);
        Assert.Null(properties["text"]!["enum"]);
        Assert.Null(properties["opaque"]!["enum"]);
        using var code = GeneratedCode.Build(source);
        var type = code.Type("T.Widget");
        var widget = KubeJsonSerializer.Deserialize("""{"spec":{"mode":"fast","text":"slow"}}""", type)!;
        var written = JsonNode.Parse(KubeJsonSerializer.Serialize(widget, type))!["spec"]!;
        Assert.Equal("fast", (string?)written["mode"]);
        Assert.Equal("slow", (string?)written["text"]);
    }

    [Theory]
    [InlineData("public Value? Data { get; set; }", "public interface Value { }")]
    [InlineData("public Value? Data { get; set; }", "public abstract class Value { }")]
    [InlineData("[KubebuilderValidation(Schemaless = true)] public Value? Data { get; set; }", "public class Value { }")]
    [InlineData("public Dictionary<Value, int>? Data { get; set; }", "public enum Value { One }")]
    public void TypeConverterIsCheckedBeforeSchemaShortcuts(string member, string declaration) =>
        RejectBoth(Source(member, $$"""
            [JsonConverter(typeof(BadConverter))]
            {{declaration}}
            public abstract class BadConverter : JsonConverter<Value> { }
            """), "non-instantiable");
}
