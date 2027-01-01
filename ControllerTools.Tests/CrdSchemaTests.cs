using System.Text.Json.Nodes;
using ControllerTools.Crd;
using ControllerTools.Loader;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using Xunit;

namespace ControllerTools.Tests;

public sealed class CrdSchemaTests
{
    private const string Preserve = "x-kubernetes-preserve-unknown-fields";

    private const string Usings = """
        using System.ComponentModel.DataAnnotations;
        using System.Runtime.Serialization;
        using System.Text.Json;
        using System.Text.Json.Nodes;
        using System.Text.Json.Serialization;
        using k8s.Models;
        using KubeMachinery.Annotations;
        using KubeMachinery.Schema;

        """;

    private static GeneratedCrd Crd(string source, CrdGeneratorOptions? options = null) =>
        Assert.Single(new CrdGenerator(options).Generate(GeneratedCode.Load(Usings + source)));

    private static JsonObject Version(GeneratedCrd crd) =>
        KubeYamlSerializer.Deserialize<JsonObject>(crd.YamlContent)!["spec"]!["versions"]![0]!.AsObject();

    private static JsonObject Schema(string source, CrdGeneratorOptions? options = null) =>
        Version(Crd(source, options))["schema"]!["openAPIV3Schema"]!.AsObject();

    /// <summary>The schema of <c>spec</c> for a WidgetSpec with the given members, plus further declarations.</summary>
    private static JsonObject Spec(string members, string declarations = "", string specAttributes = "", CrdGeneratorOptions? options = null) =>
        Schema(Source(members, declarations, specAttributes), options)["properties"]!["spec"]!.AsObject();

    private static JsonObject Property(string member, string declarations = "", CrdGeneratorOptions? options = null) =>
        Assert.Single(Spec(member, declarations, options: options)["properties"]!.AsObject()).Value!.AsObject();

    private static string Rejects(string members, string declarations = "", string specAttributes = "") =>
        Assert.Throws<InvalidOperationException>(() => Crd(Source(members, declarations, specAttributes))).Message;

    private static string Source(string members, string declarations, string specAttributes) => $$"""
        namespace T;
        [KubebuilderResource(Group = "example.io", Version = "v1")]
        public class Widget : CustomResource<WidgetSpec> { }
        {{specAttributes}}
        public class WidgetSpec
        {
            {{members}}
        }
        {{declarations}}
        """;

    private static JsonObject Status(string members, string declarations = "") =>
        Schema($$"""
            namespace T;
            [KubebuilderResource(Group = "example.io", Version = "v1")]
            [KubebuilderSubresourceStatus]
            public class Widget : CustomResource<WidgetSpec, WidgetStatus> { }
            public class WidgetSpec { }
            public class WidgetStatus
            {
                {{members}}
            }
            {{declarations}}
            """)["properties"]!["status"]!.AsObject();

    [Fact]
    public void V1ConditionRequiresExactlyTheKubernetesFields()
    {
        var status = Status("""
            [KubebuilderValidation(ListType = "map", ListMapKeys = ["type"], MaxItems = 32)]
            public List<V1Condition>? Conditions { get; set; }
            """);
        Assert.Null(status["required"]);
        var list = status["properties"]!["conditions"]!;
        var item = list["items"]!;
        Assert.Equal(["lastTransitionTime", "message", "reason", "status", "type"],
            item["required"]!.AsArray().Select(n => (string)n!));
        Assert.Equal("date-time", (string)item["properties"]!["lastTransitionTime"]!["format"]!);
        Assert.Equal("int64", (string)item["properties"]!["observedGeneration"]!["format"]!);
        Assert.Equal(32, (int)list["maxItems"]!);
        Assert.Equal("map", (string)list["x-kubernetes-list-type"]!);
        Assert.Equal("type", (string)Assert.Single(list["x-kubernetes-list-map-keys"]!.AsArray())!);
    }

    [Fact]
    public void PartialStatusDoesNotImposeInferredRequirementsOrWeakenSharedSpecAndListItems()
    {
        var root = Schema("""
            namespace T;
            [KubebuilderResource(Group = "example.io", Version = "v1")]
            [KubebuilderSubresourceStatus]
            public class Widget : CustomResource<Shared, Shared> { }
            public class Shared
            {
                public int Count { get; set; }
                public List<V1Condition> Conditions { get; set; } = [];
                [KubebuilderValidation(ListType = "map", ListMapKeys = ["name"])]
                public List<Member>? Members { get; set; }
            }
            public class Member { public string Name { get; set; } = ""; }
            """);
        var properties = root["properties"]!;
        Assert.Null(properties["status"]!["required"]);
        Assert.Equal(["conditions", "count"], properties["spec"]!["required"]!.AsArray().Select(n => (string)n!));
        var members = properties["status"]!["properties"]!["members"]!;
        Assert.Equal("name", (string)Assert.Single(members["items"]!["required"]!.AsArray())!);
    }

    [Fact]
    public void PartialStatusPreservesExplicitRequiredContracts()
    {
        var status = Status("""
            public int Count { get; set; }
            public required string Phase { get; set; }
            [Required] public int Active { get; set; }
            [JsonRequired] public bool Ready { get; set; }
            // +kubebuilder:validation:Required
            public long ObservedGeneration { get; set; }
            [KubebuilderValidation(Required = true)]
            public List<V1Condition> Conditions { get; set; } = [];
            """);
        Assert.Equal(["active", "conditions", "observedGeneration", "phase", "ready"],
            status["required"]!.AsArray().Select(n => (string)n!));
    }

    [Theory]
    [InlineData("", "List<V1Condition>", "map", "type")]
    [InlineData("// +listType=map", "V1Condition[]", "map", "type")]
    [InlineData("// +listMapKey=reason", "IList<V1Condition>", "map", "reason")]
    [InlineData("[KubebuilderValidation(ListType = \"map\", ListMapKeys = [\"reason\"])]", "List<V1Condition>", "map", "reason")]
    [InlineData("// +listType=atomic", "List<V1Condition>", "atomic", null)]
    public void ConditionsDefaultToMapByTypeAndRespectOverrides(string markers, string type, string topology, string? key)
    {
        var status = Status($$"""
            {{markers}}
            [JsonPropertyName("conditions")]
            public {{type}} State { get; set; } = [];
            public {{type}} History { get; set; } = [];
            """);
        var properties = status["properties"]!;
        var list = properties["conditions"]!;
        Assert.Equal(topology, (string?)list["x-kubernetes-list-type"]);
        var keys = list["x-kubernetes-list-map-keys"];
        Assert.Equal(key, keys is null ? null : (string?)Assert.Single(keys.AsArray()));
        Assert.Null(properties["history"]!["x-kubernetes-list-type"]);
        Assert.Null(properties["history"]!["x-kubernetes-list-map-keys"]);
    }

    [Theory]
    [InlineData("[KubebuilderValidation(Type = \"object\")]", "object")]
    [InlineData("[JsonConverter(typeof(ConditionsConverter))]", null)]
    public void ConditionsRequireArrayItemsForDefaultTopology(string attributes, string? wireType)
    {
        var list = Property($$"""
            {{attributes}}
            public List<V1Condition>? Conditions { get; set; }
            """, """
            public sealed class ConditionsConverter : JsonConverter<List<V1Condition>>
            {
                public override List<V1Condition>? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => null;
                public override void Write(Utf8JsonWriter writer, List<V1Condition> value, JsonSerializerOptions options) => writer.WriteNullValue();
            }
            """);
        Assert.Equal(wireType, (string?)list["type"]);
        Assert.Null(list["items"]);
        Assert.Null(list["x-kubernetes-list-type"]);
        Assert.Null(list["x-kubernetes-list-map-keys"]);
    }

    [Fact]
    public void UnrelatedConditionTypesKeepTheirOwnSchema()
    {
        var status = Status("public List<V1Condition>? Conditions { get; set; }",
            "public class V1Condition { public string? Type { get; set; } }");
        var list = status["properties"]!["conditions"]!;
        Assert.Null(list["x-kubernetes-list-type"]);
        Assert.Null(list["items"]!["required"]);
    }

    // --- C1: unresolved types ---

    [Theory]
    [InlineData("public Missing? A { get; set; }", "", "WidgetSpec.A")]
    [InlineData("public Dictionary<string, List<Missing>>? A { get; set; }", "", "WidgetSpec.A")]
    [InlineData("public Child? A { get; set; }", "public class Child { public Missing? B { get; set; } }", "B")]
    [InlineData("public Child? A { get; set; }", "public class Child : Missing { }", "Child")]
    [InlineData("[JsonExtensionData] public Dictionary<string, Missing>? A { get; set; }", "", "WidgetSpec.A")]
    [InlineData("[KubebuilderValidation(Schemaless = true)] public Missing? A { get; set; }", "", "WidgetSpec.A")]
    [InlineData("[KubebuilderValidation(IntOrString = true)] public Missing? A { get; set; }", "", "WidgetSpec.A")]
    [InlineData("public Outer<Missing>.Inner? A { get; set; }", "public class Outer<T> { public class Inner { } }", "WidgetSpec.A")]
    public void UnresolvedTypeIsRejectedWithPathAndLocation(string members, string declarations, string path)
    {
        var message = Rejects(members, declarations);
        Assert.Contains("'Missing'", message);
        Assert.Contains(path.Split('.')[^1], message);
        Assert.Matches(@"Types\.cs:\d+", message);
    }

    [Theory]
    [InlineData("int[,]")]
    [InlineData("Action")]
    [InlineData("List<nint>")]
    public void UnserializableTypeIsRejected(string type) =>
        Assert.Contains("Widget.Spec.Bad", Rejects($"public {type}? Bad {{ get; set; }}"));

    // --- H1: recursion ---

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void NestedGenericObjectsRetainTheirLeafSchema(int depth)
    {
        var type = "int";
        for (var i = 0; i < depth; i++) type = $"Box<{type}>";
        JsonNode node = Property($"public {type}? Root {{ get; set; }}",
            "public class Box<T> { public T Value { get; set; } }");
        for (var i = 0; i < depth; i++)
        {
            Assert.Null(node[Preserve]);
            node = node["properties"]!["value"]!;
        }
        Assert.Equal("integer", (string)node["type"]!);
        Assert.Equal("int32", (string)node["format"]!);
    }

    [Fact]
    public void SelfReferentialCollectionsTerminateWithTheRightShape()
    {
        var spec = Spec(
            """
            public Tree? Tree { get; set; }
            public Nd? Nd { get; set; }
            public Node<int>? Node { get; set; }
            public Branch<int>? Branch { get; set; }
            public Person? Person { get; set; }
            """,
            """
            public class Tree : Dictionary<string, Tree> { }
            public class Nd : List<Nd> { }
            public class Node<T> { public T? Value { get; set; } public Node<List<T>>? Next { get; set; } }
            public class Branch<T> { public Branch<List<T>>? Left { get; set; } public Branch<T[]>? Right { get; set; } public List<Branch<Dictionary<string, T>>>? More { get; set; } }
            public class Person { public List<Person>? Friends { get; set; } public Dictionary<string, Person>? ByName { get; set; } }
            """)["properties"]!;

        Assert.Equal("object", (string)spec["tree"]!["additionalProperties"]!["type"]!);
        Assert.True((bool)spec["tree"]!["additionalProperties"]![Preserve]!);
        Assert.Equal("array", (string)spec["nd"]!["items"]!["type"]!);
        Assert.True((bool)spec["nd"]!["items"]!["items"]![Preserve]!);
        Assert.Equal("object", (string)spec["node"]!["properties"]!["next"]!["type"]!);
        AssertBranch(spec["branch"]!, 8);
        Assert.Equal("array", (string)spec["person"]!["properties"]!["friends"]!["type"]!);
        Assert.True((bool)spec["person"]!["properties"]!["byName"]!["additionalProperties"]![Preserve]!);

        static void AssertBranch(JsonNode node, int remaining)
        {
            Assert.Equal("object", (string)node["type"]!);
            if (remaining == 0)
            {
                Assert.True((bool)node[Preserve]!);
                Assert.Null(node["properties"]);
                return;
            }

            Assert.Null(node[Preserve]);
            var fields = node["properties"]!;
            AssertBranch(fields["left"]!, remaining - 1);
            AssertBranch(fields["right"]!, remaining - 1);
            Assert.Equal("array", (string)fields["more"]!["type"]!);
            AssertBranch(fields["more"]!["items"]!, remaining - 1);
        }
    }

    // --- H5: upstream markers ---

    [Fact]
    public void UpstreamMarkerAliasesAreHonored()
    {
        Assert.True((bool)Property("// +kubebuilder:validation:XIntOrString\npublic string? P { get; set; }")["x-kubernetes-int-or-string"]!);
        Assert.True((bool)Property("// +kubebuilder:validation:XPreserveUnknownFields\npublic Child? P { get; set; }", "public class Child { }")[Preserve]!);
        Assert.True((bool)Property("// +kubebuilder:pruning:PreserveUnknownFields\npublic Child? P { get; set; }", "public class Child { }")[Preserve]!);
        Assert.True((bool)Property("// +kubebuilder:validation:XEmbeddedResource\npublic Child? P { get; set; }", "public class Child { }")["x-kubernetes-embedded-resource"]!);

        var schemaless = Property("// +kubebuilder:validation:Schemaless\n// +kubebuilder:validation:Type=object\npublic Child? P { get; set; }", "public class Child { public int A { get; set; } }");
        Assert.False(schemaless.ContainsKey("properties"));
        Assert.Equal("object", (string)schemaless["type"]!);
    }

    [Fact]
    public void ItemMarkersApplyToTheItemSchema()
    {
        var list = Property("""
            // +kubebuilder:validation:MaxItems=3
            // +kubebuilder:validation:items:MinLength=2
            // +kubebuilder:validation:items:Pattern=^[a-z]+$
            // +kubebuilder:validation:items:Enum=aa;bb
            public List<string>? P { get; set; }
            """);
        Assert.Equal(3, (long)list["maxItems"]!);
        Assert.False(list.ContainsKey("minLength"));
        Assert.Equal(2, (long)list["items"]!["minLength"]!);
        Assert.Equal("^[a-z]+$", (string)list["items"]!["pattern"]!);
        Assert.Equal(["aa", "bb"], list["items"]!["enum"]!.AsArray().Select(v => (string)v!));

        Assert.Contains("array", Rejects("// +kubebuilder:validation:items:MinLength=2\npublic string? P { get; set; }"));
    }

    [Fact]
    public void DocumentationMarkersAreEmitted()
    {
        var property = Property("""
            // +kubebuilder:title=Port number
            // +kubebuilder:example=8080
            // +kubebuilder:externalDocs:url="https://example.io/docs",description="More"
            public int? P { get; set; }
            """);
        Assert.Equal("Port number", (string)property["title"]!);
        Assert.Equal(8080, (long)property["example"]!);
        Assert.Equal("https://example.io/docs", (string)property["externalDocs"]!["url"]!);
        Assert.Equal("More", (string)property["externalDocs"]!["description"]!);
    }

    [Fact]
    public void OneOfMarkersBecomeUpstreamCelRules()
    {
        const string members = "public string? A { get; set; }\npublic string? B { get; set; }";
        var rules = Spec(members, "", """
            // +kubebuilder:validation:AtLeastOneOf=a;b
            // +kubebuilder:validation:ExactlyOneOf=a;b
            // +kubebuilder:validation:AtMostOneOf=a;b
            """)["x-kubernetes-validations"]!.AsArray();

        Assert.Equal(
            ["(has(self.a)?1:0)+(has(self.b)?1:0) <= 1", "(has(self.a)?1:0)+(has(self.b)?1:0) == 1", "has(self.a)||has(self.b)"],
            rules.Select(r => (string)r!["rule"]!));
        Assert.Equal(
            [
                "at most one of the fields in [a b] may be set",
                "exactly one of the fields in [a b] must be set",
                "at least one of the fields in [a b] must be set"
            ],
            rules.Select(r => (string)r!["message"]!));

        Assert.Contains("'c'", Rejects(members, "", "// +kubebuilder:validation:ExactlyOneOf=a;c"));
        Assert.Contains("cannot be required", Rejects(
            "public string A { get; set; } = \"\"; public string? B { get; set; }", "", "// +kubebuilder:validation:ExactlyOneOf=a;b"));
    }

    // --- H6: defaults ---

    [Theory]
    [InlineData("List<string>", "{\"a\",\"b\"}", "[\"a\",\"b\"]")]
    [InlineData("List<string>", "{a,b}", "[\"a\",\"b\"]")]
    [InlineData("List<string>", "[\"a\"]", "[\"a\"]")]
    [InlineData("List<string>", "a;b", "[\"a\",\"b\"]")]
    [InlineData("List<string>", "{}", "[]")]
    [InlineData("List<int>", "{1,2}", "[1,2]")]
    [InlineData("Child", "{replicas: 1}", "{\"replicas\":1}")]
    [InlineData("Child", "{\"replicas\": 1, \"names\": [\"x\"]}", "{\"replicas\":1,\"names\":[\"x\"]}")]
    [InlineData("Child", "{}", "{}")]
    [InlineData("Dictionary<string, int>", "{a: 1}", "{\"a\":1}")]
    [InlineData("string", "\"5\"", "\"5\"")]
    [InlineData("string", "plain", "\"plain\"")]
    [InlineData("int", "5", "5")]
    [InlineData("double", "1.5", "1.5")]
    [InlineData("bool", "true", "true")]
    [InlineData("IntOrString", "http", "\"http\"")]
    public void DefaultLiteralIsStructured(string type, string literal, string json)
    {
        var property = Property(
            $"// +kubebuilder:default={literal}\npublic {type}? P {{ get; set; }}",
            ChildType,
            new CrdGeneratorOptions { AllowDangerousTypes = true });
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), property["default"]), property["default"]?.ToJsonString());
    }

    private const string ChildType = "public class Child { public int? Replicas { get; set; } public List<string>? Names { get; set; } }";

    [Theory]
    [InlineData("int", "ten")]
    [InlineData("int", "1.5")]
    [InlineData("int", "99999999999")]
    [InlineData("string", "5")]
    [InlineData("bool", "yes")]
    [InlineData("List<string>", "single")]
    [InlineData("List<int>", "{a}")]
    [InlineData("Child", "{1,2}")]
    [InlineData("Child", "{replicas: many}")]
    [InlineData("Child", "{unknown: 1}")]
    [InlineData("Mode", "Medium")]
    [InlineData("string", "null")]
    [InlineData("List<string>", "{\"a\"")]
    public void DefaultThatDoesNotMatchTheSchemaIsRejected(string type, string literal)
    {
        var message = Rejects(
            $"// +kubebuilder:default={literal}\npublic {type}? P {{ get; set; }}",
            ChildType + "\npublic enum Mode { Fast, Slow }");
        Assert.Contains("Types.cs:", message);
    }

    [Fact]
    public void AttributeDefaultsAreValidatedToo()
    {
        Assert.Equal("Fast", (string)Property("[KubebuilderDefault(Mode.Fast)] public Mode P { get; set; }", "public enum Mode { Fast }")["default"]!);
        Assert.Contains("Widget.Spec.P", Rejects("[KubebuilderDefault(\"x\")] public int P { get; set; }"));
    }

    // --- H7: enum member names ---

    [Fact]
    public void OnlyJsonStringEnumMemberNameRenamesEnumMembers()
    {
        var property = Property(
            "public Mode P { get; set; }",
            """
            /// <summary>How fast to go.</summary>
            public enum Mode { [JsonStringEnumMemberName("fast-mode")] Fast, Slow }
            """);
        Assert.Equal(["fast-mode", "Slow"], property["enum"]!.AsArray().Select(v => (string)v!));
        Assert.Equal("How fast to go.", (string)property["description"]!);

        foreach (var attribute in (string[])["EnumMember(Value = \"f\")", "JsonPropertyName(\"f\")"])
        {
            // [JsonPropertyName] is not even legal on fields of an enum according to its usage, but Roslyn still exposes it.
            var message = Rejects("public Mode P { get; set; }", $"public enum Mode {{ [{attribute}] Fast }}");
            Assert.Contains("Mode.Fast", message);
            Assert.Contains("JsonStringEnumMemberName", message);
        }
    }

    // --- M3: lengths ---

    [Fact]
    public void LengthAttributesFollowTheMemberType()
    {
        var properties = Spec("""
            [MinLength(1), MaxLength(2)] public List<string>? List { get; set; }
            [Length(3, 4)] public string[]? Array { get; set; }
            [Length(5, 6)] public string? Text { get; set; }
            [MaxLength(7)] public Dictionary<string, string>? Map { get; set; }
            [Length(1, 4)] public byte[]? Bytes { get; set; }
            """)["properties"]!;

        Assert.Equal((1, 2), ((long)properties["list"]!["minItems"]!, (long)properties["list"]!["maxItems"]!));
        Assert.Null(properties["list"]!["minLength"]);
        Assert.Equal((3, 4), ((long)properties["array"]!["minItems"]!, (long)properties["array"]!["maxItems"]!));
        Assert.Equal((5, 6), ((long)properties["text"]!["minLength"]!, (long)properties["text"]!["maxLength"]!));
        Assert.Equal(7, (long)properties["map"]!["maxProperties"]!);
        Assert.Equal((4, 8), ((long)properties["bytes"]!["minLength"]!, (long)properties["bytes"]!["maxLength"]!));
    }

    [Theory]
    [InlineData("// +kubebuilder:validation:Minimum=1", "string", "numeric")]
    [InlineData("// +kubebuilder:validation:Minimum=1.5", "int", "non-integral")]
    [InlineData("// +kubebuilder:validation:Pattern=a", "int", "textual")]
    [InlineData("// +kubebuilder:validation:MaxItems=1", "string", "array")]
    [InlineData("// +kubebuilder:validation:MinProperties=1", "string", "object")]
    [InlineData("// +kubebuilder:validation:Enum=1;2", "string", "string")]
    public void ConstraintOnTheWrongTypeIsRejected(string marker, string type, string expected) =>
        Assert.Contains(expected, Rejects($"{marker}\npublic {type}? P {{ get; set; }}"));

    [Theory]
    [InlineData("Type = \"float\"")]
    [InlineData("ListType = \"bag\"")]
    [InlineData("MapType = \"loose\"")]
    public void InvalidAttributeKeywordIsRejected(string argument) =>
        Assert.Contains("Valid values", Rejects($"[KubebuilderValidation({argument})] public List<string>? P {{ get; set; }}"));

    // --- M11 / L*: extension data, dedupe, enum docs, package markers ---

    [Theory]
    [InlineData("Dictionary<string, JsonElement>", "{ get; set; }")]
    [InlineData("Dictionary<string, object>", "{ get; set; }")]
    [InlineData("JsonObject", "{ get; set; }")]
    [InlineData("IDictionary<string, object?>", "{ get; init; }")]
    public void ExtensionDataOpensTheEnclosingObject(string type, string tail)
    {
        var spec = Spec($"public int A {{ get; set; }}\n[JsonExtensionData] public {type}? Extra {tail}");
        Assert.True((bool)spec[Preserve]!);
        Assert.Equal(["a"], spec["properties"]!.AsObject().Select(p => p.Key));
    }

    [Theory]
    [InlineData("[JsonExtensionData] public string? Extra { get; set; }", "JsonObject")]
    [InlineData("[JsonExtensionData] public Dictionary<string, string>? Extra { get; set; }", "JsonObject")]
    [InlineData("[JsonExtensionData] public JsonObject? Extra1 { get; set; }\n[JsonExtensionData] public JsonObject? Extra2 { get; set; }", "multiple [JsonExtensionData]")]
    public void InvalidOrDuplicateExtensionDataIsRejected(string members, string expected)
    {
        Assert.Contains(expected, Rejects(members));
    }

    [Fact]
    public void JsonIncludeFieldsAppearInTheSchema() =>
        Assert.Equal("integer", (string)Property("[JsonInclude] public int Count;\npublic int Plain;")["type"]!);

    [Fact]
    public void AttributeAndCommentDuplicatesAreMerged()
    {
        var version = Version(Crd("""
            namespace T;
            // +kubebuilder:printcolumn:name="Age",type=date,JSONPath=`.metadata.creationTimestamp`
            // +kubebuilder:validation:XValidation:rule="self.spec.a > 0",message="positive"
            [KubebuilderPrintColumn(Name = "Age", Type = "date", JsonPath = ".metadata.creationTimestamp")]
            [KubebuilderXValidation(Rule = "self.spec.a > 0", Message = "positive")]
            [KubebuilderResource(Group = "example.io", Version = "v1")]
            public class Widget : CustomResource<WidgetSpec> { }
            public class WidgetSpec { public int A { get; set; } }
            """));
        Assert.Single(version["additionalPrinterColumns"]!.AsArray());
        Assert.Single(version["schema"]!["openAPIV3Schema"]!["x-kubernetes-validations"]!.AsArray());
    }

    [Fact]
    public void PackageMarkersSetDefaults()
    {
        const string body = """
            namespace T;
            [KubebuilderResource(Group = "example.io", Version = "v1")]
            public class Widget : CustomResource<WidgetSpec> { }
            public class WidgetSpec { public int A { get; set; } [Required] public int B { get; set; } }
            """;
        var spec = Version(Crd("\n// +kubebuilder:validation:Optional\n\n" + body))["schema"]!["openAPIV3Schema"]!["properties"]!["spec"]!;
        Assert.Equal(["b"], spec["required"]!.AsArray().Select(r => (string)r!));

        Assert.Empty(new CrdGenerator().Generate(GeneratedCode.Load("// +kubebuilder:skip\n\n" + Usings + body)));
    }

    [Fact]
    public void SelectableFieldsAndMetadataAreEmitted()
    {
        var crd = Crd("""
            namespace T;
            // +kubebuilder:selectablefield:JSONPath=`.spec.a`
            // +kubebuilder:metadata:annotations="team=core",labels={"tier=1","zone=b"}
            [KubebuilderResource(Group = "example.io", Version = "v1")]
            public class Widget : CustomResource<WidgetSpec> { }
            public class WidgetSpec { public string? A { get; set; } }
            """);
        Assert.Equal(".spec.a", (string)Version(crd)["selectableFields"]![0]!["jsonPath"]!);
        Assert.Contains("team: core", crd.YamlContent);
        Assert.Contains("zone: b", crd.YamlContent);
    }

    [Fact]
    public void KeysAreSortedAndReferencesInDescriptionsAreReadable()
    {
        var property = Property("""
            /// <summary>Port of <see cref="Child"/>, or <see langword="null"/>.</summary>
            // +kubebuilder:validation:Minimum=1
            // +kubebuilder:default=2
            public int? P { get; set; }
            """, ChildType);
        Assert.Equal("Port of Child, or null.", (string)property["description"]!);
        Assert.Equal(["default", "description", "format", "minimum", "type"], property.Select(p => p.Key));
    }

    // --- M1 / M9: names ---

    private static GeneratedCrd Named(string kind, string resource = "", string group = "example.io", string version = "v1") => Crd($$"""
        namespace T;
        [KubebuilderResource(Group = "{{group}}", Version = "{{version}}", Kind = "{{kind}}"{{resource}})]
        public class Widget : CustomResource { }
        """);

    [Theory]
    [InlineData("Redis", "", "redises")]
    [InlineData("Policy", "", "policies")]
    [InlineData("Box", ", Path = \"boxen\"", "boxen")]
    [InlineData("Box", ", Plural = \"boxy\", Path = \"boxen\"", "boxy")]
    [InlineData("Box", ", Plural = \"Boxen\"", "boxen")]
    public void PluralIsResolvedLikeTheRuntimeScheme(string kind, string resource, string plural)
    {
        var crd = Named(kind, resource);
        Assert.Equal(plural, crd.Plural);
        Assert.Equal($"example.io_{plural}.yaml", crd.FileName);
    }

    [Fact]
    public void SchemeAndCrdAgreeOnThePlural()
    {
        var crd = Assert.Single(new CrdGenerator().Generate(GeneratedCode.Load("""
            using k8s.Models;
            using KubeMachinery.Schema;
            namespace T;
            [KubernetesEntity(Group = "example.io", ApiVersion = "v1", Kind = "Redis")]
            public class RedisResource : CustomResource { }
            """)));
        Assert.Equal(KubeMachinery.Inflection.KubeInflector.ResolveResourcePlural("Redis"), crd.Plural);
        Assert.Equal("Redis", crd.Kind);
    }

    [Theory]
    [InlineData("Widget", "", "../../bad", "v1")]
    [InlineData("Widget", "", "Example.io", "v1")]
    [InlineData("Widget", "", "example.io", "1")]
    [InlineData("Widget", "", "example.io", "v1/../..")]
    [InlineData("Widget", "", "example.io", "v0")]
    [InlineData("../Bad", "", "example.io", "v1")]
    [InlineData("Widget", ", Plural = \"../x\"", "example.io", "v1")]
    [InlineData("Widget", ", Plural = \"widget\"", "example.io", "v1")]
    [InlineData("Widget", ", ShortNames = new[] { \"W!\" }", "example.io", "v1")]
    public void InvalidNamesAreRejected(string kind, string resource, string group, string version) =>
        Assert.Contains("Types.cs:", Assert.Throws<InvalidOperationException>(() => Named(kind, resource, group, version)).Message);

    [Fact]
    public void CollidingPluralsAreRejected()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new CrdGenerator().Generate(GeneratedCode.Load(Usings + """
            namespace T;
            [KubebuilderResource(Group = "example.io", Version = "v1", Plural = "things")] public class A : CustomResource { }
            [KubebuilderResource(Group = "example.io", Version = "v1", Plural = "things")] public class B : CustomResource { }
            """)));
        Assert.Contains("things.example.io", error.Message);
    }

    [Fact]
    public void OnlyV1CrdsAreSupported()
    {
        var options = new CrdGeneratorOptions();
        options.CrdVersions.Clear();
        options.CrdVersions.Add("v1beta1");
        Assert.Contains("v1beta1", Assert.Throws<InvalidOperationException>(() => Crd("namespace T;", options)).Message);
    }

    // --- Wave 2 Parity: Wire Contract, Polymorphism, Flags, Constraints, Memoization & Upstream Markers ---

    [Fact]
    public void JsonIgnoreConditionsJsonRequiredAndDefaultsAlignWithWireContract()
    {
        var spec = Spec("""
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
            public int OmittedDefaultInt { get; set; }

            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
            public bool OmittedDefaultBool { get; set; }

            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public string OmittedNullString { get; set; } = "";

            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public int? OmittedNullableInt { get; set; }

            [JsonRequired]
            [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
            public string? JsonRequiredNullable { get; set; }

            [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
            public required int? RequiredNullableInt { get; set; }

            [KubebuilderDefault(42)]
            public int DefaultedOptional { get; set; } = 42;

            // +default="fallback"
            public string K8sDefaultedOptional { get; set; } = "fallback";

            [KubebuilderDefault(7)]
            [JsonRequired]
            public int DefaultedButJsonRequired { get; set; } = 7;

            // +kubebuilder:default="must"
            // +kubebuilder:validation:Required
            public string DefaultedButMarkerRequired { get; set; } = "must";

            public int PlainRequiredInt { get; set; }
            """);

        var req = spec["required"]!.AsArray().Select(n => (string)n!).ToList();
        Assert.DoesNotContain("omittedDefaultInt", req);
        Assert.DoesNotContain("omittedDefaultBool", req);
        Assert.DoesNotContain("omittedNullString", req);
        Assert.DoesNotContain("omittedNullableInt", req);
        Assert.DoesNotContain("defaultedOptional", req);
        Assert.DoesNotContain("k8sDefaultedOptional", req);

        Assert.Contains("jsonRequiredNullable", req);
        Assert.Contains("requiredNullableInt", req);
        Assert.True((bool)spec["properties"]!["jsonRequiredNullable"]!["nullable"]!);
        Assert.True((bool)spec["properties"]!["requiredNullableInt"]!["nullable"]!);
        Assert.Contains("defaultedButJsonRequired", req);
        Assert.Contains("defaultedButMarkerRequired", req);
        Assert.Contains("plainRequiredInt", req);
    }

    [Theory]
    [InlineData("// +optional\npublic required string P { get; set; }")]
    [InlineData("// +kubebuilder:validation:Optional\n[JsonRequired]\npublic string? P { get; set; }")]
    [InlineData("[KubebuilderValidation(Optional = true)]\n[Required]\npublic string P { get; set; } = \"\";")]
    [InlineData("[KubebuilderValidation(Required = false)]\n[JsonRequired]\npublic int P { get; set; }")]
    [InlineData("// +optional\n// +kubebuilder:validation:Required\npublic string? P { get; set; }")]
    [InlineData("// +optional\n// +k8s:required\npublic string? P { get; set; }")]
    [InlineData("[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]\npublic required int P { get; set; }")]
    [InlineData("[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]\n[JsonRequired]\npublic int P { get; set; }")]
    [InlineData("[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]\n// +kubebuilder:validation:Required\npublic int P { get; set; }")]
    [InlineData("[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]\n// +k8s:required\npublic int P { get; set; }")]
    [InlineData("[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]\npublic required string? P { get; set; }")]
    [InlineData("[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]\n[JsonRequired]\npublic string P { get; set; } = \"\";")]
    [InlineData("[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]\n// +kubebuilder:validation:Required\npublic int? P { get; set; }")]
    public void ConflictingOptionalityOrWireContractIsRejected(string member)
    {
        var msg = Rejects(member);
        Assert.Contains("conflicting", msg, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void IgnoreUnexportedFieldsFalseOnlyIncludesNonPublicMembersWithJsonInclude()
    {
        var spec = Spec(
            """
            internal string InternalWithoutInclude { get; set; } = "";
            private int PrivateWithoutInclude { get; set; }

            [JsonInclude]
            internal string InternalIncludedProp { get; set; } = "";

            [JsonInclude]
            private int PrivateIncludedField;

            public string PublicProp { get; set; } = "";
            """,
            options: new CrdGeneratorOptions { IgnoreUnexportedFields = false });

        var props = spec["properties"]!.AsObject();
        Assert.True(props.ContainsKey("publicProp"));
        Assert.True(props.ContainsKey("internalIncludedProp"));
        Assert.True(props.ContainsKey("privateIncludedField"));
        Assert.False(props.ContainsKey("internalWithoutInclude"));
        Assert.False(props.ContainsKey("privateWithoutInclude"));

        // A public setter makes the property part of the public JSON contract.
        var defaultSpec = Spec("""
            [JsonInclude]
            public string NonPublicGetterWithInclude { internal get; set; } = "";
            public string NormalPublic { get; set; } = "";
            """);
        Assert.True(defaultSpec["properties"]!.AsObject().ContainsKey("nonPublicGetterWithInclude"));
    }

    [Fact]
    public void StringLengthMinimumZeroAndUnresolvedConsumedAttributeDiagnosticsWork()
    {
        var withZeroMin = Property("[StringLength(16, MinimumLength = 0)]\npublic string P { get; set; } = \"\";");
        Assert.Equal(0, (int)withZeroMin["minLength"]!);
        Assert.Equal(16, (int)withZeroMin["maxLength"]!);

        var withoutMin = Property("[StringLength(16)]\npublic string P { get; set; } = \"\";");
        Assert.False(withoutMin.ContainsKey("minLength"));
        Assert.Equal(16, (int)withoutMin["maxLength"]!);

        Assert.Contains("JsonPropertyName", Assert.Throws<InvalidOperationException>(() =>
            GeneratedCode.Load(Usings + "namespace T; public class A { [JsonPropertyName(Missing.Const)] public string P { get; set; } = \"\"; }")).Message);
        Assert.Contains("RegularExpression", Assert.Throws<InvalidOperationException>(() =>
            GeneratedCode.Load(Usings + "namespace T; public class A { [RegularExpression(Missing.Regex)] public string P { get; set; } = \"\"; }")).Message);
        Assert.Contains("JsonConverter", Assert.Throws<InvalidOperationException>(() =>
            GeneratedCode.Load(Usings + "namespace T; public class A { [JsonConverter(typeof(MissingConverter))] public string P { get; set; } = \"\"; }")).Message);
        Assert.Contains("JsonRequired", Assert.Throws<InvalidOperationException>(() =>
            GeneratedCode.Load("namespace T; public class A { [MissingNs.JsonRequired] public string P { get; set; } = \"\"; }")).Message);
    }

    [Fact]
    public void InterfacesAbstractClassesFlagsEnumsAndDictionaryKeysFollowUpstreamRules()
    {
        // Unannotated interface and abstract class (directly or as collection elements/values, or with override lacking [JsonConverter]) rejected
        Assert.Contains("interface", Rejects("public IPlain? P { get; set; }", "public interface IPlain { string X { get; set; } }"));
        Assert.Contains("interface", Rejects("public List<IPlain>? P { get; set; }", "public interface IPlain { string X { get; set; } }"));
        Assert.Contains("abstract class", Rejects("public BaseThing? P { get; set; }", "public abstract class BaseThing { public int X { get; set; } }"));
        Assert.Contains("abstract class", Rejects("public Dictionary<string, BaseThing>? P { get; set; }", "public abstract class BaseThing { public int X { get; set; } }"));
        Assert.Contains("interface", Rejects("// +kubebuilder:validation:Type=string\npublic IPlain? P { get; set; }", "public interface IPlain { string X { get; set; } }"));
        Assert.Contains("interface", Rejects("// +kubebuilder:validation:Schemaless\npublic IPlain? P { get; set; }", "public interface IPlain { string X { get; set; } }"));
        Assert.Contains("requires at least one [JsonDerivedType]", Rejects(
            "public IEmptyPoly? P { get; set; }",
            "[JsonPolymorphic] public interface IEmptyPoly { string X { get; set; } }"));

        // Polymorphic, JsonConverter, and schema overrides paired with JsonConverter accepted
        var validSpec = Spec(
            """
            public IPoly? Poly { get; set; }
            public BaseConv? ConvertedType { get; set; }
            [JsonConverter(typeof(DummyConverter<IRaw>))]
            public IRaw? ConvertedProp { get; set; }
            [JsonConverter(typeof(DummyConverter<IRaw>))]
            // +kubebuilder:validation:Schemaless
            public IRaw? SchemalessProp { get; set; }
            [JsonConverter(typeof(DummyConverter<IRaw>))]
            // +kubebuilder:validation:Type=string
            public IRaw? StringTypedProp { get; set; }
            [KubebuilderDefault(FilePerms.Read | FilePerms.Write)]
            public FilePerms Perms { get; set; }
            // +kubebuilder:validation:Enum=Read;Write
            public FilePerms RestrictedPerms { get; set; }
            public Dictionary<CustomKey, string>? CustomKeyMap { get; set; }
            """,
            """
            [JsonPolymorphic]
            [JsonDerivedType(typeof(PolyImpl), "impl")]
            public interface IPoly { string KindName { get; set; } }
            public class PolyImpl : IPoly { public string KindName { get; set; } = ""; public int Extra { get; set; } }

            [JsonConverter(typeof(DummyConverter<BaseConv>))]
            public abstract class BaseConv { }
            public interface IRaw { }

            public sealed class DummyConverter<T> : JsonConverter<T> where T : class
            {
                public override T? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => null;
                public override void Write(Utf8JsonWriter w, T v, JsonSerializerOptions o) => w.WriteNullValue();
            }

            [Flags]
            public enum FilePerms { None = 0, Read = 1, Write = 2, Execute = 4 }

            [JsonConverter(typeof(DummyKeyConverter))]
            public readonly struct CustomKey { }
            public sealed class DummyKeyConverter : JsonConverter<CustomKey>
            {
                public override CustomKey Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => default;
                public override void Write(Utf8JsonWriter w, CustomKey v, JsonSerializerOptions o) => w.WriteStringValue("");
                public override CustomKey ReadAsPropertyName(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => default;
                public override void WriteAsPropertyName(Utf8JsonWriter w, CustomKey v, JsonSerializerOptions o) => w.WritePropertyName("");
            }
            """);

        var props = validSpec["properties"]!.AsObject();
        Assert.True((bool)props["poly"]![Preserve]!);
        Assert.True(props["poly"]!["properties"]!.AsObject().ContainsKey("kindName"));
        Assert.True((bool)props["convertedType"]![Preserve]!);
        Assert.True((bool)props["convertedProp"]![Preserve]!);
        Assert.True((bool)props["schemalessProp"]![Preserve]!);
        Assert.Equal("string", (string)props["stringTypedProp"]!["type"]!);

        // [Flags] enum omits single-flag enum list unless explicit Enum=... is supplied
        Assert.Equal("string", (string)props["perms"]!["type"]!);
        Assert.False(props["perms"]!.AsObject().ContainsKey("enum"));
        Assert.Equal("Read, Write", (string)props["perms"]!["default"]!);
        Assert.Equal(["Read", "Write"], props["restrictedPerms"]!["enum"]!.AsArray().Select(x => (string)x!));

        // Dictionary with [JsonConverter] key succeeds; int or complex object key without converter fails
        Assert.Equal("object", (string)props["customKeyMap"]!["type"]!);
        Assert.Contains("dictionary key type 'int'", Rejects("public Dictionary<int, string>? Map { get; set; }"));
        Assert.Contains("dictionary key type 'T.ComplexKey'", Rejects(
            "public Dictionary<ComplexKey, string>? Map { get; set; }",
            "public class ComplexKey { public string Id { get; set; } = \"\"; }"));
    }

    [Theory]
    [InlineData("// +listType=atomic\npublic string P { get; set; } = \"\";", "listType")]
    [InlineData("// +listMapKey=name\npublic string P { get; set; } = \"\";", "listMapKey")]
    [InlineData("// +listMapKey=name\npublic List<Item>? P { get; set; }", "listType=map")]
    [InlineData("// +listType=set\n// +listMapKey=name\npublic List<Item>? P { get; set; }", "listType=map")]
    [InlineData("// +listType=map\n// +listMapKey=missing\npublic List<Item>? P { get; set; }", "missing")]
    [InlineData("// +mapType=atomic\npublic List<string>? P { get; set; }", "mapType")]
    [InlineData("// +structType=atomic\npublic string P { get; set; } = \"\";", "structType")]
    [InlineData("[KubebuilderValidation(MultipleOf = 0)]\npublic int P { get; set; }", "multipleOf")]
    [InlineData("[KubebuilderValidation(MultipleOf = -2)]\npublic int P { get; set; }", "multipleOf")]
    [InlineData("[KubebuilderValidation(MinLength = -1)]\npublic string P { get; set; } = \"\";", "minLength")]
    [InlineData("[KubebuilderValidation(MinLength = 5, MaxLength = 3)]\npublic string P { get; set; } = \"\";", "minLength")]
    [InlineData("[KubebuilderValidation(MinItems = -1)]\npublic List<string>? P { get; set; }", "minItems")]
    [InlineData("[KubebuilderValidation(MinItems = 4, MaxItems = 2)]\npublic List<string>? P { get; set; }", "minItems")]
    [InlineData("[KubebuilderValidation(MinProperties = -1)]\npublic Dictionary<string, string>? P { get; set; }", "minProperties")]
    [InlineData("[KubebuilderValidation(MinProperties = 5, MaxProperties = 2)]\npublic Dictionary<string, string>? P { get; set; }", "minProperties")]
    [InlineData("[KubebuilderValidation(ExclusiveMinimum = true)]\npublic int P { get; set; }", "exclusiveMinimum")]
    [InlineData("[KubebuilderValidation(ExclusiveMaximum = true)]\npublic int P { get; set; }", "exclusiveMaximum")]
    [InlineData("[KubebuilderValidation(Minimum = 10, Maximum = 5)]\npublic int P { get; set; }", "minimum")]
    [InlineData("[KubebuilderValidation(Minimum = 5, Maximum = 5, ExclusiveMinimum = true)]\npublic int P { get; set; }", "strictly less")]
    [InlineData("[KubebuilderValidation(Minimum = 5, Maximum = 5, ExclusiveMaximum = true)]\npublic int P { get; set; }", "strictly less")]
    public void InvalidStructuralOpenApiConstraintsAreRejected(string member, string expected)
    {
        var msg = Rejects(member, "public class Item { public string Name { get; set; } = \"\"; public int Port { get; set; } }");
        Assert.Contains(expected, msg, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidListMapKeyMemoizationIsolationAndMaxDescLenBehaveLikeUpstream()
    {
        const string source = """
            namespace T;
            /// <summary>A very long root description that exceeds twenty characters easily without any period at all</summary>
            [KubebuilderResource(Group = "example.io", Version = "v1")]
            public class Widget : CustomResource<WidgetSpec> { }

            public class WidgetSpec
            {
                /// <summary>First port endpoint with detailed documentation exceeding twenty chars</summary>
                [KubebuilderXValidation(Rule = "self.port > 0", Message = "positive")]
                public Endpoint First { get; set; } = new();

                /// <summary>Second port endpoint</summary>
                public Endpoint Second { get; set; } = new();

                // +listType=map
                // +listMapKey=name
                // +listMapKey=port
                public List<Endpoint>? Endpoints { get; set; }
            }

            /// <summary>Shared endpoint type description</summary>
            public class Endpoint
            {
                public string Name { get; set; } = "";
                public int Port { get; set; }
            }
            """;

        // Memoization isolation: First's description and XValidation must NEVER bleed into Second or Endpoints[].items
        var unlimited = Schema(source, new CrdGeneratorOptions { MaxDescLen = -1 });
        Assert.Contains("exceeds twenty characters easily without any period at all", (string)unlimited["description"]!);
        var specProps = unlimited["properties"]!["spec"]!["properties"]!.AsObject();
        Assert.Contains("First port endpoint", (string)specProps["first"]!["description"]!);
        Assert.NotNull(specProps["first"]!["x-kubernetes-validations"]);
        Assert.Equal("Second port endpoint", (string)specProps["second"]!["description"]!);
        Assert.False(specProps["second"]!.AsObject().ContainsKey("x-kubernetes-validations"));
        Assert.Equal("Shared endpoint type description", (string)specProps["endpoints"]!["items"]!["description"]!);
        Assert.Equal(["name", "port"], specProps["endpoints"]!["x-kubernetes-list-map-keys"]!.AsArray().Select(x => (string)x!));

        // MaxDescLen == 0 drops all descriptions
        var stripped = Schema(source, new CrdGeneratorOptions { MaxDescLen = 0 });
        Assert.False(stripped.ContainsKey("description"));
        Assert.False(stripped["properties"]!["spec"]!["properties"]!["first"]!.AsObject().ContainsKey("description"));
    }

    [Fact]
    public void UpstreamK8sMarkersNewAttributesDangerousTypesAndEmbeddedObjectMetaWork()
    {
        var crd = Crd(
            """
            namespace T;
            [KubebuilderResource(Group = "example.io", Version = "v1")]
            [KubebuilderSelectableField(JsonPath = ".spec.immutableReq")]
            [KubebuilderMetadata(Annotations = new[] { "org.io/team=platform" }, Labels = new[] { "tier=core" })]
            public class Widget : CustomResource<WidgetSpec> { }

            public class WidgetSpec
            {
                // +k8s:immutable # immutable required field
                public string ImmutableReq { get; set; } = "";

                [KubebuilderImmutable]
                public string? ImmutableOpt { get; set; }

                // +k8s:required # non-empty string
                public string? K8sReqText { get; set; }

                // +k8s:required # non-empty list
                public List<string>? K8sReqList { get; set; }

                // +k8s:required
                public Dictionary<string, string>? K8sReqMap { get; set; }

                // +default={"count": 3}
                public SubConfig? FallbackDefault { get; set; }

                // +default="lower-priority"
                // +kubebuilder:default="higher-priority"
                public string OverriddenDefault { get; set; } = "";

                // +default=ref(pkg.SomeConst)
                public string? IgnoredRefDefault { get; set; }

                [KubebuilderTitle("Replica Budget")]
                [KubebuilderExample(5)]
                [KubebuilderExternalDocs(Url = "https://docs.example.io/budget", Description = "Budget guide")]
                public int Budget { get; set; }

                public V1ObjectMeta? TemplateMeta { get; set; }
            }

            public class SubConfig
            {
                public int Count { get; set; }
            }
            """,
            new CrdGeneratorOptions { GenerateEmbeddedObjectMeta = true });

        var doc = KubeYamlSerializer.Deserialize<JsonObject>(crd.YamlContent)!;
        Assert.Equal("platform", (string)doc["metadata"]!["annotations"]!["org.io/team"]!);
        Assert.Equal("core", (string)doc["metadata"]!["labels"]!["tier"]!);

        var version = Version(crd);
        Assert.Equal(".spec.immutableReq", (string)version["selectableFields"]![0]!["jsonPath"]!);

        var rootProps = version["schema"]!["openAPIV3Schema"]!["properties"]!.AsObject();
        // Root metadata remains strictly { type: object } without properties
        Assert.False(rootProps["metadata"]!.AsObject().ContainsKey("properties"));

        var spec = rootProps["spec"]!.AsObject();
        var req = spec["required"]!.AsArray().Select(x => (string)x!).ToList();
        Assert.Contains("immutableReq", req);
        Assert.DoesNotContain("immutableOpt", req);
        Assert.Contains("k8sReqText", req);
        Assert.Contains("k8sReqList", req);
        Assert.Contains("k8sReqMap", req);

        // Parent-level CEL transition rule emitted ONLY for optional immutable field
        var parentRules = spec["x-kubernetes-validations"]!.AsArray();
        var onceSetRule = Assert.Single(parentRules)!.AsObject();
        Assert.Equal("!has(oldSelf.immutableOpt) || has(self.immutableOpt)", (string)onceSetRule["rule"]!);
        Assert.Equal("field immutableOpt is immutable once set", (string)onceSetRule["message"]!);

        var props = spec["properties"]!.AsObject();
        Assert.Equal("self == oldSelf", (string)props["immutableReq"]!["x-kubernetes-validations"]![0]!["rule"]!);
        Assert.Equal("field is immutable", (string)props["immutableReq"]!["x-kubernetes-validations"]![0]!["message"]!);
        Assert.Equal("self == oldSelf", (string)props["immutableOpt"]!["x-kubernetes-validations"]![0]!["rule"]!);

        // +k8s:required sets minLength / minItems / minProperties = 1
        Assert.Equal(1, (int)props["k8sReqText"]!["minLength"]!);
        Assert.Equal(1, (int)props["k8sReqList"]!["minItems"]!);
        Assert.Equal(1, (int)props["k8sReqMap"]!["minProperties"]!);

        // +default JSON fallback, precedence below +kubebuilder:default, and ref(...) ignored
        Assert.Equal(3, (int)props["fallbackDefault"]!["default"]!["count"]!);
        Assert.Equal("higher-priority", (string)props["overriddenDefault"]!["default"]!);
        Assert.False(props["ignoredRefDefault"]!.AsObject().ContainsKey("default"));

        // New documentation attributes
        Assert.Equal("Replica Budget", (string)props["budget"]!["title"]!);
        Assert.Equal(5, (int)props["budget"]!["example"]!);
        Assert.Equal("https://docs.example.io/budget", (string)props["budget"]!["externalDocs"]!["url"]!);
        Assert.Equal("Budget guide", (string)props["budget"]!["externalDocs"]!["description"]!);

        // Embedded V1ObjectMeta schema emits upstream allow-listed properties
        var embeddedProps = props["templateMeta"]!["properties"]!.AsObject();
        Assert.Equal(["annotations", "finalizers", "labels", "name", "namespace"], embeddedProps.Select(p => p.Key));

        // Floating-point types rejected by default, accepted with AllowDangerousTypes = true
        Assert.Contains("allowDangerousTypes=true", Rejects("public double Weight { get; set; }"));
        Assert.Contains("allowDangerousTypes=true", Rejects("public float Ratio { get; set; }"));
        Assert.Contains("allowDangerousTypes=true", Rejects("public Half Tiny { get; set; }"));
        var allowedFloat = Property("public float Ratio { get; set; }", options: new CrdGeneratorOptions { AllowDangerousTypes = true });
        Assert.Equal("number", (string)allowedFloat["type"]!);
    }

    [Fact]
    public void DirectoryLevelFieldsRequiredAndConflictingDirectoryOptionalityWork()
    {
        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Api/V1/GroupVersionInfo.cs"] = "// +groupName=example.io\n// +versionName=v1\n// +kubebuilder:validation:Required\n",
            ["/workspace/Api/V1/Widget.cs"] = Usings + """
                namespace T;
                [KubebuilderObject(Root = true)]
                public class Widget : CustomResource<WidgetSpec> { }
                public class WidgetSpec
                {
                    public string? NullableByCSharpButDirRequired { get; set; }
                    // +optional
                    public string? ExplicitlyOptional { get; set; }
                }
                """
        });

        var crd = Assert.Single(new CrdGenerator().Generate(loaded));
        var spec = Version(crd)["schema"]!["openAPIV3Schema"]!["properties"]!["spec"]!.AsObject();
        var req = spec["required"]!.AsArray().Select(x => (string)x!).ToList();
        Assert.Contains("nullableByCSharpButDirRequired", req);
        Assert.DoesNotContain("explicitlyOptional", req);

        // Conflicting directory-level +kubebuilder:validation:Optional and +kubebuilder:validation:Required rejected
        var conflicting = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Api/V1/GroupVersionInfo.cs"] = "// +kubebuilder:validation:Optional\n// +kubebuilder:validation:Required\n",
            ["/workspace/Api/V1/Widget.cs"] = Usings + """
                namespace T;
                [KubebuilderResource(Group = "example.io", Version = "v1")]
                public class Widget : CustomResource<WidgetSpec> { }
                public class WidgetSpec { public string? Name { get; set; } }
                """
        });
        Assert.Contains("both '+kubebuilder:validation:Optional' and '+kubebuilder:validation:Required'",
            Assert.Throws<InvalidOperationException>(() => new CrdGenerator().Generate(conflicting)).Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GenericSchemaCacheDistinguishesNullableTypeArgumentsInBothDeclarationOrders(bool nonNullFirst)
    {
        var members = nonNullFirst
            ? """
              public Box<string> RequiredBox { get; set; } = new();
              public Box<string?> OptionalBox { get; set; } = new();
              public Box<List<Inner<string>>> NestedRequired { get; set; } = new();
              public Box<List<Inner<string?>>> NestedOptional { get; set; } = new();
              """
            : """
              public Box<string?> OptionalBox { get; set; } = new();
              public Box<string> RequiredBox { get; set; } = new();
              public Box<List<Inner<string?>>> NestedOptional { get; set; } = new();
              public Box<List<Inner<string>>> NestedRequired { get; set; } = new();
              """;

        var spec = Spec(
            members,
            """
            public class Box<T> { public T Value { get; set; } = default!; }
            public class Inner<T> { public T Item { get; set; } = default!; }
            """);

        var props = spec["properties"]!.AsObject();
        Assert.Equal(["value"], props["requiredBox"]!["required"]!.AsArray().Select(x => (string)x!));
        Assert.False(props["optionalBox"]!.AsObject().ContainsKey("required"));

        var nestedReqInner = props["nestedRequired"]!["properties"]!["value"]!["items"]!.AsObject();
        var nestedOptInner = props["nestedOptional"]!["properties"]!["value"]!["items"]!.AsObject();
        Assert.Equal(["item"], nestedReqInner["required"]!.AsArray().Select(x => (string)x!));
        Assert.False(nestedOptInner.ContainsKey("required"));
    }

    [Fact]
    public void DictionaryKeyConverterRequiresPropertyNameSupportAndPolymorphicContractsRequireDiscriminators()
    {
        // Dictionary key converter lacking ReadAsPropertyName / WriteAsPropertyName is rejected
        Assert.Contains("ReadAsPropertyName", Rejects(
            "public Dictionary<ValueOnlyKey, string>? Map { get; set; }",
            """
            [JsonConverter(typeof(ValueOnlyKeyConverter))]
            public readonly struct ValueOnlyKey { }
            public sealed class ValueOnlyKeyConverter : JsonConverter<ValueOnlyKey>
            {
                public override ValueOnlyKey Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => default;
                public override void Write(Utf8JsonWriter w, ValueOnlyKey v, JsonSerializerOptions o) => w.WriteStringValue("k");
            }
            """));

        Assert.Contains("WriteAsPropertyName", Rejects(
            "public Dictionary<HalfKey, string>? Map { get; set; }",
            """
            [JsonConverter(typeof(HalfKeyConverter))]
            public readonly struct HalfKey { }
            public sealed class HalfKeyConverter : JsonConverter<HalfKey>
            {
                public override HalfKey Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => default;
                public override void Write(Utf8JsonWriter w, HalfKey v, JsonSerializerOptions o) => w.WriteStringValue("k");
                public override HalfKey ReadAsPropertyName(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => default;
            }
            """));

        // [JsonDerivedType] without discriminator on interface or abstract class is rejected
        Assert.Contains("typeDiscriminator", Rejects(
            "public IPet? Pet { get; set; }",
            """
            [JsonDerivedType(typeof(Cat))]
            public interface IPet { string Name { get; set; } }
            public class Cat : IPet { public string Name { get; set; } = ""; }
            """));

        Assert.Contains("typeDiscriminator", Rejects(
            "public BasePet? Pet { get; set; }",
            """
            [JsonPolymorphic]
            [JsonDerivedType(typeof(Cat), "cat")]
            [JsonDerivedType(typeof(Dog))]
            public abstract class BasePet { public string Name { get; set; } = ""; }
            public class Cat : BasePet { }
            public class Dog : BasePet { }
            """));

        // [JsonDerivedType(typeof(Cat), "cat")] WITHOUT [JsonPolymorphic] succeeds
        var polySpec = Spec(
            "public IPet? Pet { get; set; }",
            """
            [JsonDerivedType(typeof(Cat), "cat")]
            public interface IPet { string Name { get; set; } }
            public class Cat : IPet { public string Name { get; set; } = ""; }
            """);
        Assert.True((bool)polySpec["properties"]!["pet"]![Preserve]!);
    }

    [Fact]
    public void SchemalessAndIntOrStringOverridesStillValidateStjSerializabilityUnlessMemberHasConverter()
    {
        Assert.Contains("IPlain", Rejects(
            """
            // +kubebuilder:validation:Schemaless
            public List<IPlain> Items { get; set; } = [];
            """,
            "public interface IPlain { string Name { get; set; } }"));

        Assert.Contains("IPlain", Rejects(
            """
            // +kubebuilder:validation:IntOrString
            public List<IPlain> Items { get; set; } = [];
            """,
            "public interface IPlain { string Name { get; set; } }"));

        Assert.Contains("dictionary key type 'int'", Rejects(
            """
            // +kubebuilder:validation:Schemaless
            public Dictionary<int, string> BadMap { get; set; } = new();
            """));

        Assert.Contains("IPlain", Rejects(
            """
            // +kubebuilder:validation:Schemaless
            public NestedHolder Holder { get; set; } = new();
            """,
            """
            public interface IPlain { string Name { get; set; } }
            public class NestedHolder { public List<IPlain> Items { get; set; } = []; }
            """));

        // When the member itself carries [JsonConverter], custom serialization handles the unannotated element type
        var valid = Spec(
            """
            [JsonConverter(typeof(CustomListConverter))]
            // +kubebuilder:validation:Schemaless
            public List<IPlain>? Items { get; set; }
            """,
            """
            public interface IPlain { string Name { get; set; } }
            public sealed class CustomListConverter : JsonConverter<List<IPlain>>
            {
                public override List<IPlain>? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => [];
                public override void Write(Utf8JsonWriter w, List<IPlain> v, JsonSerializerOptions o) => w.WriteStartArray();
            }
            """);
        Assert.True((bool)valid["properties"]!["items"]![Preserve]!);
    }

    [Fact]
    public void TypeAliasedStjAndDataAnnotationsAttributesFailLoudlyOnSemanticErrors()
    {
        var stjAliasErr = Assert.Throws<InvalidOperationException>(() => CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Api/V1/Aliased.cs"] = """
                using Alias = System.Text.Json.Serialization.JsonPropertyNameAttribute;
                using KubeMachinery.Annotations;
                using KubeMachinery.Schema;

                namespace T;
                [KubebuilderResource(Group = "example.io", Version = "v1")]
                public class Widget : CustomResource<WidgetSpec> { }
                public class WidgetSpec
                {
                    [Alias(Missing.Constant)]
                    public string Name { get; set; } = "";
                }
                """
        })).Message;
        Assert.Contains("[Alias]", stjAliasErr);
        Assert.Contains("Missing", stjAliasErr);

        var dataAnnotationsAliasErr = Assert.Throws<InvalidOperationException>(() => CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Api/V1/RangeAliased.cs"] = """
                using RangeAlias = System.ComponentModel.DataAnnotations.RangeAttribute;
                using KubeMachinery.Annotations;
                using KubeMachinery.Schema;

                namespace T;
                [KubebuilderResource(Group = "example.io", Version = "v1")]
                public class Widget : CustomResource<WidgetSpec> { }
                public class WidgetSpec
                {
                    [RangeAlias(Missing.Min, 10)]
                    public int Replicas { get; set; }
                }
                """
        })).Message;
        Assert.Contains("[RangeAlias]", dataAnnotationsAliasErr);
        Assert.Contains("Missing", dataAnnotationsAliasErr);
    }

    // --- Round 3 Parity: WhenWritingNull on value types, Nullable Required round-trip, Schemaless recursion/interfaces, Converters, MaxDescLen ---

    [Theory]
    [InlineData("[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]\npublic int BadInt { get; set; }", "WhenWritingNull")]
    [InlineData("[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]\npublic bool BadBool { get; set; }", "WhenWritingNull")]
    [InlineData("[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]\npublic Mode BadEnum { get; set; }", "WhenWritingNull")]
    [InlineData("[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]\npublic CustomVal BadStruct { get; set; }", "WhenWritingNull")]
    [InlineData("[JsonInclude]\n[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]\ninternal int BadInternalIncluded { get; set; }", "WhenWritingNull")]
    [InlineData("// +kubebuilder:validation:Schemaless\npublic NestedBadWhenWritingNull Nested { get; set; } = new();", "WhenWritingNull")]
    [InlineData("[JsonRequired]\npublic string? MissingNeverRef { get; set; }", "JsonIgnoreCondition.Never")]
    [InlineData("public required string? MissingNeverRequiredRef { get; set; }", "JsonIgnoreCondition.Never")]
    [InlineData("[JsonRequired]\npublic int? MissingNeverVal { get; set; }", "JsonIgnoreCondition.Never")]
    [InlineData("public required int? MissingNeverRequiredVal { get; set; }", "JsonIgnoreCondition.Never")]
    [InlineData("public ReqBox<string?>? GenericNullableReqWithoutNever { get; set; }", "JsonIgnoreCondition.Never")]
    [InlineData("[JsonRequired]\n[JsonIgnore(Condition = JsonIgnoreCondition.Never)]\n[KubebuilderValidation(Nullable = false)]\npublic string? ConflictingNullableFalse { get; set; }", "Nullable = false")]
    public void InvalidWhenWritingNullAndNullableRequiredWithoutIgnoreNeverAreRejected(string member, string expected)
    {
        var msg = Rejects(
            member,
            """
            public enum Mode { A, B }
            public struct CustomVal { public int X { get; set; } }
            public class ReqBox<T> { [JsonRequired] public T Value { get; set; } = default!; }
            public class NestedBadWhenWritingNull
            {
                [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
                public int Count { get; set; }
            }
            """);
        Assert.Contains(expected, msg);
    }

    [Fact]
    public void SchemalessAndIntOrStringRejectExpandingGenericsAndNestedCustomCollectionInterfaces()
    {
        // Finding 4: unbounded generic expansion under Schemaless / IntOrString
        var expandingErr = Rejects(
            """
            // +kubebuilder:validation:Schemaless
            public Node<int>? Root { get; set; }
            """,
            "public class Node<T> { public Node<List<T>>? Child { get; set; } }");
        Assert.Contains("without end", expandingErr);

        var outerExpandingErr = Rejects(
            """
            // +kubebuilder:validation:IntOrString
            public Outer<int>.Node? Root { get; set; }
            """,
            "public class Outer<T> { public class Node { public Outer<T[]>.Node? Child { get; set; } } }");
        Assert.Contains("without end", outerExpandingErr);

        // Finding 6: nested custom collection/dictionary interfaces and abstract/no-ctor collection classes under Schemaless
        Assert.Contains("ICustomList", Rejects(
            """
            // +kubebuilder:validation:Schemaless
            public List<ICustomList>? NestedLists { get; set; }
            """,
            "public interface ICustomList : IList<string> { }"));

        Assert.Contains("ICustomDict", Rejects(
            """
            // +kubebuilder:validation:Schemaless
            public Dictionary<string, ICustomDict>? NestedMaps { get; set; }
            """,
            "public interface ICustomDict : IDictionary<string, int> { }"));

        Assert.Contains("AbstractCustomList", Rejects(
            """
            // +kubebuilder:validation:Schemaless
            public List<AbstractCustomList>? NestedAbstract { get; set; }
            """,
            "public abstract class AbstractCustomList : List<string> { }"));

        Assert.Contains("public parameterless constructor", Rejects(
            """
            // +kubebuilder:validation:Schemaless
            public List<SizedCustomList>? NestedNoCtor { get; set; }
            """,
            "public class SizedCustomList : List<string> { public SizedCustomList(int cap) : base(cap) { } }"));

        // Supported BCL collection/dictionary interfaces remain valid under Schemaless
        var validSchemaless = Spec("""
            // +kubebuilder:validation:Schemaless
            public List<IReadOnlyList<string>>? ValidLists { get; set; }
            // +kubebuilder:validation:Schemaless
            public Dictionary<string, IReadOnlyDictionary<string, ISet<string>>>? ValidMaps { get; set; }
            """);
        Assert.True((bool)validSchemaless["properties"]!["validLists"]![Preserve]!);
        Assert.True((bool)validSchemaless["properties"]!["validMaps"]![Preserve]!);
    }

    [Theory]
    [InlineData("public Dictionary<ParamCtorKey, string>? Map { get; set; }", "public parameterless constructor")]
    [InlineData("public Dictionary<PrivateCtorKey, string>? Map { get; set; }", "public parameterless constructor")]
    [InlineData("public Dictionary<AbstractConvKey, string>? Map { get; set; }", "non-instantiable")]
    [InlineData("[JsonConverter(typeof(ParamOnlyStringConverter))]\npublic string Prop { get; set; } = \"\";", "public parameterless constructor")]
    [InlineData("[JsonConverter(typeof(PrivateCtorStringConverter))]\npublic string Prop { get; set; } = \"\";", "public parameterless constructor")]
    [InlineData("[JsonConverter(typeof(AbstractStringConverter))]\npublic string Prop { get; set; } = \"\";", "non-instantiable")]
    [InlineData("[JsonConverter(typeof(OpenGenericConverter<>))]\npublic string Prop { get; set; } = \"\";", "non-instantiable")]
    [InlineData("[JsonConverter(typeof(FileLocalConverter))]\npublic string Prop { get; set; } = \"\";", "inaccessible")]
    [InlineData("public BadTypeConv? Prop { get; set; }", "public parameterless constructor")]
    public void NonInstantiableOrInaccessibleJsonConvertersAreRejected(string member, string expected)
    {
        var msg = Rejects(
            member,
            """
            [JsonConverter(typeof(ParamOnlyKeyConverter))]
            public readonly struct ParamCtorKey { }
            public sealed class ParamOnlyKeyConverter : JsonConverter<ParamCtorKey>
            {
                public ParamOnlyKeyConverter(int seed) { }
                public override ParamCtorKey Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => default;
                public override void Write(Utf8JsonWriter w, ParamCtorKey v, JsonSerializerOptions o) => w.WriteStringValue("");
                public override ParamCtorKey ReadAsPropertyName(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => default;
                public override void WriteAsPropertyName(Utf8JsonWriter w, ParamCtorKey v, JsonSerializerOptions o) => w.WritePropertyName("");
            }

            [JsonConverter(typeof(PrivateCtorKeyConverter))]
            public readonly struct PrivateCtorKey { }
            public sealed class PrivateCtorKeyConverter : JsonConverter<PrivateCtorKey>
            {
                private PrivateCtorKeyConverter() { }
                public override PrivateCtorKey Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => default;
                public override void Write(Utf8JsonWriter w, PrivateCtorKey v, JsonSerializerOptions o) => w.WriteStringValue("");
                public override PrivateCtorKey ReadAsPropertyName(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => default;
                public override void WriteAsPropertyName(Utf8JsonWriter w, PrivateCtorKey v, JsonSerializerOptions o) => w.WritePropertyName("");
            }

            [JsonConverter(typeof(AbstractKeyConverter))]
            public readonly struct AbstractConvKey { }
            public abstract class AbstractKeyConverter : JsonConverter<AbstractConvKey>
            {
                public override AbstractConvKey ReadAsPropertyName(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => default;
                public override void WriteAsPropertyName(Utf8JsonWriter w, AbstractConvKey v, JsonSerializerOptions o) => w.WritePropertyName("");
            }

            public sealed class ParamOnlyStringConverter : JsonConverter<string>
            {
                public ParamOnlyStringConverter(string prefix) { }
                public override string? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => "";
                public override void Write(Utf8JsonWriter w, string v, JsonSerializerOptions o) => w.WriteStringValue(v);
            }

            public sealed class PrivateCtorStringConverter : JsonConverter<string>
            {
                private PrivateCtorStringConverter() { }
                public override string? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => "";
                public override void Write(Utf8JsonWriter w, string v, JsonSerializerOptions o) => w.WriteStringValue(v);
            }

            public abstract class AbstractStringConverter : JsonConverter<string> { }

            public sealed class OpenGenericConverter<T> : JsonConverter<T>
            {
                public override T? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => default;
                public override void Write(Utf8JsonWriter w, T v, JsonSerializerOptions o) => w.WriteNullValue();
            }

            file sealed class FileLocalConverter : JsonConverter<string>
            {
                public override string? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => "";
                public override void Write(Utf8JsonWriter w, string v, JsonSerializerOptions o) => w.WriteStringValue(v);
            }

            [JsonConverter(typeof(ParamOnlyTypeConverter))]
            public class BadTypeConv { }
            public sealed class ParamOnlyTypeConverter : JsonConverter<BadTypeConv>
            {
                public ParamOnlyTypeConverter(bool flag) { }
                public override BadTypeConv? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => null;
                public override void Write(Utf8JsonWriter w, BadTypeConv v, JsonSerializerOptions o) => w.WriteNullValue();
            }
            """);
        Assert.Contains(expected, msg);
    }

    [Theory]
    [InlineData("Alpha beta gamma delta", 9, "Alpha...")]
    [InlineData("This is top level description. There is an empty schema. More to come", 64, "This is top level description. There is an empty schema.")]
    [InlineData("This is top level description of the root object", 46, "This is top level description of the root...")]
    [InlineData("Stop right here! Additional trailing commentary", 22, "Stop right here!")]
    [InlineData("Is this ready? Additional trailing commentary", 20, "Is this ready?")]
    [InlineData("Supercalifragilistic", 5, "Super...")]
    [InlineData(".leadingdotwithoutspace", 5, ".lead...")]
    [InlineData("第一句说明。第二句很长的补充说明", 25, "第一句说明。")]
    [InlineData("你好世界测试", 7, "你好...")]
    [InlineData("你好世界", 2, "...")]
    [InlineData("Cafe 🚀 launch pad", 8, "Cafe...")]
    [InlineData("Cafe 🚀 launch pad", 10, "Cafe 🚀...")]
    [InlineData("Exact fit", 9, "Exact fit")]
    public void PositiveMaxDescLenMatchesUpstreamDescVisitorUtf8AndBoundarySemantics(string description, int maxLen, string expected)
    {
        var prop = Property(
            $$"""
            /// <summary>{{description}}</summary>
            public string P { get; set; } = "";
            """,
            options: new CrdGeneratorOptions { MaxDescLen = maxLen });
        Assert.Equal(expected, (string)prop["description"]!);
    }
}
