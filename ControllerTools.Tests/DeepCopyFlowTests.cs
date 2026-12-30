using System.Text.Json;
using System.Text.Json.Nodes;
using ControllerTools.Crd;
using ControllerTools.DeepCopy;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using Xunit;

namespace ControllerTools.Tests;

public sealed class DeepCopyFlowTests
{
    private const string Preamble = """
        using System;
        using System.Collections;
        using System.Collections.Generic;
        using System.Text.Json;
        using System.Text.Json.Nodes;
        using System.Text.Json.Serialization;
        using KubeMachinery.Annotations;
        using KubeMachinery.Schema;
        namespace T;

        """;

    private static string WrapRoot(string specBody, string extra = "") => Preamble + $$"""
        [KubebuilderObject(Root = true)]
        [KubebuilderResource(Group = "example.com", Version = "v1")]
        public partial class Widget : CustomResource<WidgetSpec> { }
        public partial class WidgetSpec
        {
            {{specBody}}
        }
        {{extra}}
        """;

    private static void RejectAllPipelines(string source)
    {
        var loaded = GeneratedCode.Load(source);
        Assert.Throws<InvalidOperationException>(() => new CrdGenerator().Generate(loaded));
        Assert.Throws<InvalidOperationException>(() => new DeepCopyGenerator(new() { Mode = GenerationMode.Metadata }).Generate(loaded));
        Assert.Throws<InvalidOperationException>(() => new DeepCopyGenerator(new() { Mode = GenerationMode.Full }).Generate(loaded));
    }

    [Theory]
    [InlineData("public object? Data { get; set; }")]
    [InlineData("public object Data { get; set; } = string.Empty;")]
    [InlineData("public dynamic? Data { get; set; }")]
    [InlineData("public ArrayList? Items { get; set; }")]
    [InlineData("public Hashtable? Table { get; set; }")]
    [InlineData("public IList? RawList { get; set; }")]
    [InlineData("public IDictionary? RawDict { get; set; }")]
    [InlineData("public ICollection? RawCol { get; set; }")]
    [InlineData("public IEnumerable? RawSeq { get; set; }")]
    [InlineData("public Queue? RawQueue { get; set; }")]
    [InlineData("public Stack? RawStack { get; set; }")]
    [InlineData("public SortedList? RawSorted { get; set; }")]
    [InlineData("public List<object>? Items { get; set; }")]
    [InlineData("public Dictionary<string, object?>? Map { get; set; }")]
    [InlineData("public object?[]? Array { get; set; }")]
    [InlineData("public (string Name, object Value) Pair { get; set; }")]
    [InlineData("public Box<object>? Wrapped { get; set; }", "public partial class Box<T> { public T? Value { get; set; } }")]
    [InlineData("public Box<ArrayList>? Wrapped { get; set; }", "public partial class Box<T> { public T? Value { get; set; } }")]
    [InlineData("public CustomBag? Bag { get; set; }", "public class CustomBag : ArrayList { }")]
    [InlineData("public IPlain? Plugin { get; set; }", "public interface IPlain { string Name { get; set; } }")]
    [InlineData("public PlainBase? Base { get; set; }", "public abstract class PlainBase { public string Name { get; set; } = \"\"; }")]
    public void UntypedAndUnannotatedWireTypesAreRejectedAcrossCrdMetadataAndFull(string member, string extra = "") =>
        RejectAllPipelines(WrapRoot(member, extra));

    [Theory]
    [InlineData("public object? Data { get; set; }")]
    [InlineData("public dynamic? Data { get; set; }")]
    [InlineData("public ArrayList? Items { get; set; }")]
    [InlineData("public Hashtable? Table { get; set; }")]
    [InlineData("public IList? RawList { get; set; }")]
    [InlineData("public IDictionary? RawDict { get; set; }")]
    [InlineData("public List<object>? Items { get; set; }")]
    [InlineData("public Dictionary<string, object?>? Map { get; set; }")]
    [InlineData("public (string, object) Pair { get; set; }")]
    [InlineData("public Box<object>? Wrapped { get; set; }", "public partial class Box<T> { public T? Value { get; set; } }")]
    [InlineData("public IPlain? Plugin { get; set; }", "public interface IPlain { string Name { get; set; } }")]
    [InlineData("public PlainBase? Base { get; set; }", "public abstract class PlainBase { public string Name { get; set; } = \"\"; }")]
    public void IgnoredUntypedAndUnannotatedMembersAreRejectedInFullModeWithoutHandwrittenDeepCopy(string member, string extra = "")
    {
        var source = WrapRoot("[JsonIgnore] " + member, extra);
        var loaded = GeneratedCode.Load(source);
        // Wire pipelines (CRD + metadata) ignore [JsonIgnore] members cleanly.
        Assert.Single(new CrdGenerator().Generate(loaded));
        Assert.Single(new DeepCopyGenerator(new() { Mode = GenerationMode.Metadata }).Generate(loaded));
        // Full mode requires deterministic copyability without symbolic execution.
        Assert.Throws<InvalidOperationException>(() => new DeepCopyGenerator(new() { Mode = GenerationMode.Full }).Generate(loaded));
    }

    [Fact]
    public void HandwrittenDeepCopyAllowsCustomIgnoredUntypedMembers()
    {
        var source = WrapRoot("""
            public string Name { get; set; } = "";
            [JsonIgnore] public object? CustomCache { get; set; }
            public WidgetSpec DeepCopy() => new() { Name = Name, CustomCache = CustomCache };
            """);

        using var code = GeneratedCode.Build(source);
        dynamic spec = code.New("T.WidgetSpec");
        spec.Name = "alpha";
        spec.CustomCache = "cached";
        dynamic copy = spec.DeepCopy();
        Assert.Equal("alpha", (string)copy.Name);
        Assert.Equal("cached", (string)copy.CustomCache);
    }

    [Fact]
    public void IgnoredDelegatesAndDeepCopyableInterfacesWorkInFullMode()
    {
        var source = WrapRoot("""
            public string Name { get; set; } = "";
            [JsonIgnore] public Action? OnReconcile { get; set; }
            [JsonIgnore] public IDeepCopyable? Copyable { get; set; }
            [JsonIgnore] public AbstractState? State { get; set; }
            """, """
            public abstract partial class AbstractState { public string Label { get; set; } = ""; }
            public partial class ConcreteState : AbstractState { public List<int> Items { get; set; } = []; }
            public sealed class CustomCopyable : IDeepCopyable
            {
                public List<string> Tags { get; set; } = [];
                public object DeepCopyObject() => new CustomCopyable { Tags = [.. Tags] };
            }
            """);

        using var code = GeneratedCode.Build(source);
        dynamic spec = code.New("T.WidgetSpec");
        var calls = 0;
        spec.OnReconcile = (Action)(() => calls++);
        dynamic copyable = code.New("T.CustomCopyable");
        copyable.Tags.Add("v1");
        spec.Copyable = copyable;
        dynamic state = code.New("T.ConcreteState");
        state.Label = "s1";
        state.Items.Add(7);
        spec.State = state;

        dynamic copy = spec.DeepCopy();
        copyable.Tags[0] = "mutated";
        state.Items[0] = 99;
        copy.OnReconcile();

        Assert.Equal(1, calls);
        Assert.Equal("v1", (string)copy.Copyable.Tags[0]);
        Assert.Equal(7, (int)copy.State.Items[0]);
    }

    [Fact]
    public void ExtensionDataDeepCopiesJsonAndDeepCopyableValuesAndRejectsUnsupportedMutableObjects()
    {
        var source = WrapRoot("""
            public string Name { get; set; } = "";
            [JsonExtensionData] public Dictionary<string, object?>? Extra { get; set; }
            [JsonExtensionData] public Dictionary<string, JsonElement>? ElemExtra => null;
            """, """
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class CopyablePayload { public List<int> Numbers { get; set; } = []; }
            public sealed class MutableNonCopyable { public int Value { get; set; } }
            """).Replace("[JsonExtensionData] public Dictionary<string, JsonElement>? ElemExtra => null;", string.Empty);

        using var code = GeneratedCode.Build(source);
        dynamic spec = code.New("T.WidgetSpec");
        dynamic payload = code.New("T.CopyablePayload");
        payload.Numbers.Add(11);
        using var doc = JsonDocument.Parse("""{"nested":[1,2]}""");
        var node = new JsonObject { ["k"] = "v" };
        var nestedDict = new Dictionary<string, object?> { ["inner"] = new List<object?> { "a", 42 } };
        spec.Extra = new Dictionary<string, object?>
        {
            ["str"] = "hello",
            ["num"] = 123,
            ["nil"] = null,
            ["elem"] = doc.RootElement.Clone(),
            ["node"] = node,
            ["copyable"] = payload,
            ["nested"] = nestedDict
        };

        dynamic copy = spec.DeepCopy();
        payload.Numbers[0] = 999;
        node["k"] = "mutated";
        ((List<object?>)nestedDict["inner"]!)[0] = "mutated";

        var copiedExtra = (Dictionary<string, object?>)copy.Extra!;
        Assert.Equal("hello", copiedExtra["str"]);
        Assert.Equal(123, copiedExtra["num"]);
        Assert.Null(copiedExtra["nil"]);
        Assert.Equal(1, ((JsonElement)copiedExtra["elem"]!).GetProperty("nested")[0].GetInt32());
        Assert.Equal("v", ((JsonObject)copiedExtra["node"]!)["k"]!.GetValue<string>());
        Assert.Equal(11, (int)((dynamic)copiedExtra["copyable"]!).Numbers[0]);
        Assert.Equal("a", ((List<object?>)((Dictionary<string, object?>)copiedExtra["nested"]!)["inner"]!)[0]);

        // Stuffing an arbitrary non-IDeepCopyable mutable object into [JsonExtensionData] throws at runtime.
        spec.Extra["bad"] = code.New("T.MutableNonCopyable");
        Assert.Throws<InvalidOperationException>(() => { spec.DeepCopy(); });
    }

    [Fact]
    public void ExtensionDataPreservesTypedCollectionsAndDetachesElements()
    {
        using var code = GeneratedCode.Build(WrapRoot("""
            [JsonExtensionData] public Dictionary<string, object?>? Extra { get; set; }
            """));
        dynamic spec = code.New("T.WidgetSpec");
        var node = new JsonObject { ["value"] = 1 };
        using var doc = JsonDocument.Parse("42");
        var payload = new CopyableValue { Values = [5] };

        void Check<T>(T item, Action<T>? check = null)
        {
            var data = new Dictionary<string, object?>
            {
                ["array"] = new T[] { item },
                ["list"] = new List<T> { item },
                ["set"] = new HashSet<T> { item },
                ["map"] = new Dictionary<string, T> { ["k"] = item }
            };
            spec.Extra = data;
            var copy = (Dictionary<string, object?>)spec.DeepCopy().Extra;
            foreach (var (key, value) in data)
            {
                Assert.NotSame(value, copy[key]);
                Assert.Equal(value!.GetType(), copy[key]!.GetType());
                var element = copy[key] is Dictionary<string, T> map ? map["k"] : Assert.Single((IEnumerable<T>)copy[key]!);
                if (check is null) Assert.Equal(item, element);
                else check(element);
            }
        }

        Check("text");
        Check(true);
        Check((byte)1);
        Check((sbyte)-1);
        Check((short)-2);
        Check((ushort)2);
        Check(-3);
        Check(3u);
        Check(-4L);
        Check(4UL);
        Check((nint)5);
        Check((nuint)6);
        Check(1.5f);
        Check(1.5d);
        Check(1.5m);
        Check('x');
        Check(Guid.Empty);
        Check(DateTime.UnixEpoch);
        Check(DateTimeOffset.UnixEpoch);
        Check(TimeSpan.Zero);
        Check(new Uri("https://example.org"));
        Check<string?>(null);
        Check(doc.RootElement, e => Assert.Equal(42, e.GetInt32()));
        Check<JsonNode>(node, n => Assert.NotSame(node, n));
        Check<IDeepCopyable>(payload, v => Assert.NotSame(payload.Values, Assert.IsType<CopyableValue>(v).Values));
    }

    private sealed class CopyableValue : IDeepCopyable
    {
        public List<int> Values { get; init; } = [];
        public object DeepCopyObject() => new CopyableValue { Values = [.. Values] };
    }

    [Fact]
    public void CustomConverterOnObjectMemberCopiesSupportedValuesAndRejectsUnsupportedMutableObjects()
    {
        var source = WrapRoot("""
            [JsonConverter(typeof(ScalarObjectConverter))]
            public object? Value { get; set; }
            """, """
            public sealed class ScalarObjectConverter : JsonConverter<object>
            {
                public override object? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
                    reader.TokenType == JsonTokenType.Number ? reader.GetInt32() : reader.GetString();
                public override void Write(Utf8JsonWriter writer, object value, JsonSerializerOptions options)
                {
                    if (value is int n) writer.WriteNumberValue(n);
                    else writer.WriteStringValue(value.ToString());
                }
            }
            public sealed class MutableBad { public int X { get; set; } }
            """);

        using var code = GeneratedCode.Build(source);
        dynamic spec = code.New("T.WidgetSpec");
        spec.Value = 42;
        dynamic copy = spec.DeepCopy();
        Assert.Equal(42, (int)copy.Value);

        var json = KubeJsonSerializer.Serialize((object)copy, code.Type("T.WidgetSpec"));
        dynamic roundTripped = KubeJsonSerializer.Deserialize(json, code.Type("T.WidgetSpec"))!;
        Assert.Equal(42, (int)roundTripped.Value);

        spec.Value = code.New("T.MutableBad");
        Assert.Throws<InvalidOperationException>(() => { spec.DeepCopy(); });
    }

    [Fact]
    public void PolymorphicHierarchyWithPartialAndNonPartialDerivedTypesDeepCopiesWithoutFlowAnalysis()
    {
        var source = WrapRoot("""
            public IAction? Primary { get; set; }
            public IAction? Secondary { get; set; }
            """, """
            [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
            [JsonDerivedType(typeof(PartialAction), "partial")]
            [JsonDerivedType(typeof(PlainAction), "plain")]
            public interface IAction { string Name { get; set; } }

            public partial class PartialAction : IAction
            {
                public string Name { get; set; } = "";
                public List<string> Args { get; set; } = [];
                [JsonIgnore] public int Secret { get; set; }
            }

            public class PlainAction : IAction
            {
                public string Name { get; set; } = "";
                public List<int> Ports { get; set; } = [];
            }
            """);

        using var code = GeneratedCode.Build(source);
        dynamic spec = code.New("T.WidgetSpec");
        dynamic p = code.New("T.PartialAction");
        p.Name = "run";
        p.Args.Add("--flag");
        p.Secret = 77;
        dynamic plain = code.New("T.PlainAction");
        plain.Name = "open";
        plain.Ports.Add(8080);
        spec.Primary = p;
        spec.Secondary = plain;

        dynamic copy = spec.DeepCopy();
        p.Args[0] = "mutated";
        p.Secret = 0;
        plain.Ports[0] = 0;

        Assert.Equal("--flag", (string)copy.Primary.Args[0]);
        Assert.Equal(77, (int)copy.Primary.Secret);
        Assert.Equal(8080, (int)copy.Secondary.Ports[0]);

        var json = KubeJsonSerializer.Serialize((object)copy, code.Type("T.WidgetSpec"));
        dynamic roundTripped = KubeJsonSerializer.Deserialize(json, code.Type("T.WidgetSpec"))!;
        Assert.Equal("run", (string)roundTripped.Primary.Name);
        Assert.Equal(8080, (int)roundTripped.Secondary.Ports[0]);
    }

    [Fact]
    public void JsonDomAndUnstructuredTypesRoundTripAndDeepCopy()
    {
        var source = WrapRoot("""
            public JsonElement RawElement { get; set; }
            public JsonNode? RawNode { get; set; }
            public JsonObject? RawObject { get; set; }
            public UnstructuredObject? RawResource { get; set; }
            """);

        var crds = new CrdGenerator().Generate(GeneratedCode.Load(source));
        Assert.Single(crds);

        using var code = GeneratedCode.Build(source);
        dynamic spec = code.New("T.WidgetSpec");
        using var doc = JsonDocument.Parse("""{"a":1}""");
        spec.RawElement = doc.RootElement.Clone();
        spec.RawNode = JsonNode.Parse("""["x","y"]""");
        spec.RawObject = new JsonObject { ["key"] = "val" };
        spec.RawResource = new UnstructuredObject { ApiVersion = "v1", Kind = "ConfigMap", Name = "cm-1" };

        dynamic copy = spec.DeepCopy();
        spec.RawObject["key"] = "mutated";
        spec.RawResource.Name = "mutated";

        Assert.Equal(1, ((JsonElement)copy.RawElement).GetProperty("a").GetInt32());
        Assert.Equal("x", ((JsonNode)copy.RawNode)[0]!.GetValue<string>());
        Assert.Equal("val", ((JsonObject)copy.RawObject)["key"]!.GetValue<string>());
        Assert.Equal("cm-1", ((UnstructuredObject)copy.RawResource).Name);

        var json = KubeJsonSerializer.Serialize((object)copy, code.Type("T.WidgetSpec"));
        dynamic roundTripped = KubeJsonSerializer.Deserialize(json, code.Type("T.WidgetSpec"))!;
        Assert.Equal("val", ((JsonObject)roundTripped.RawObject)["key"]!.GetValue<string>());
        Assert.Equal("cm-1", ((UnstructuredObject)roundTripped.RawResource).Name);
    }
}
