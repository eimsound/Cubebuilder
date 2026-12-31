using System.Collections.ObjectModel;
using System.Text.Json;
using ControllerTools.Cli;
using ControllerTools.DeepCopy;
using k8s.Models;
using KubeMachinery.FileSystem;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using Xunit;

namespace ControllerTools.Tests;

public sealed class DeepCopySafetyTests
{
    private const string Usings = """
        using System.Collections.Concurrent;
        using System.Collections.Immutable;
        using System.Collections.ObjectModel;
        using System.Text.Json;
        using System.Text.Json.Nodes;
        using System.Text.Json.Serialization;
        using k8s.Models;
        using KubeMachinery.Annotations;
        using KubeMachinery.Schema;

        """;

    private static string Rejects(string source) =>
        Assert.Throws<InvalidOperationException>(() => GeneratedCode.Generate(Usings + source)).Message;

    internal const string WorkloadUtilities = """
        using System.Diagnostics.Metrics;
        using System.Security.Cryptography.X509Certificates;
        using System.Text.RegularExpressions;
        namespace Workloads;

        public enum MemberTier { Core, Reader }
        public static partial class Utility
        {
            [GeneratedRegex("([0-9]+)")]
            private static partial Regex Pattern();
            public static string Capture(string input) => Pattern().Match(input).Groups[1].Value;
            public static X509Certificate2Collection Certificates() => new();
            public static IEnumerable<Measurement<long>> Counts() => [new(42)];
            public static MemberTier[] Tiers() => Enum.GetValues<MemberTier>();
            public static IReadOnlyDictionary<MemberTier, string> Labels() => new Dictionary<MemberTier, string>();
            public static bool[] Flags() => [true];
        }
        """;

    [Theory]
    [InlineData("object")]
    [InlineData("object:mode=metadata")]
    public void OnlyReachableCollectionsAffectObjectGeneration(string generator)
    {
        var fs = new InMemoryFileSystem("/repo");
        fs.WriteAllText("Probe.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
            </Project>
            """);
        fs.WriteAllText("Api/Types.cs", Usings + """
            namespace Api;
            public partial class Widget : CustomResource<Spec> { }
            public partial class Spec
            {
                public IReadOnlyList<Shared.Phase>? Phases { get; set; }
                [JsonConverter(typeof(Shared.PayloadConverter))]
                public object? Payload { get; set; }
            }
            """ + "\n" + ExtensionModels);
        fs.WriteAllText("Shared/Types.cs", Usings + """
            namespace Shared;
            public enum Phase { Ready, Pending }
            public sealed class PayloadConverter : JsonConverter<object>
            {
                public override object Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
                    JsonSerializer.Deserialize(ref reader, options.GetTypeInfo(typeof(List<short[]>)))!;
                public override void Write(Utf8JsonWriter writer, object value, JsonSerializerOptions options) =>
                    JsonSerializer.Serialize(writer, value, options.GetTypeInfo(typeof(List<short[]>)));
            }
            """);

        var expected = Generate("./Api/...");
        var registrations = string.Join('\n', expected.Split('\n').Where(line => line.Contains("JsonSerializable(")));
        Assert.Contains("typeof(global::Shared.Phase[])", registrations);
        Assert.Contains("List<global::Shared.Phase>", registrations);
        Assert.Contains("List<short[]>", registrations);
        Assert.Contains("List<long[]>", registrations);

        fs.WriteAllText("Workloads/Utility.cs", WorkloadUtilities);
        var actual = Generate("./Api/...");
        foreach (var name in new[] { "GroupCollection", "X509Certificate", "Measurement", "MemberTier" })
            Assert.DoesNotContain(name, actual);
        // bool[] is also a built-in copy helper argument, independent of serializer roots.
        Assert.DoesNotContain("JsonSerializable(typeof(bool[])", actual);
        Assert.Equal(expected, actual);
        Assert.Equal(actual, Generate("./Api/..."));
        Assert.Equal(actual, Generate("./..."));

        string Generate(string paths)
        {
            using var errors = new StringWriter();
            Assert.True(ControllerGenCli.Run([generator, $"paths={paths}"], fs, TextWriter.Null, errors) == 0, errors.ToString());
            return fs.ReadAllText("Api/DeepCopy.g.cs");
        }
    }

    internal const string UnrelatedCollections = """
        [Obsolete("old", true)]
        public class Removed { public static object Entries() => new Removed[1]; }
        public class UnrelatedBase { public int Value { get; set; } }
        [Obsolete("gone", true)]
        public class RemovedDerived : UnrelatedBase { }
        public static class ObsoleteDerivedFactory { public static object Entries() => new List<UnrelatedBase>(); }
        [Obsolete("warn", false)]
        public class Deprecated
        {
            public class Entry { }
            public static object Entries() => new List<Entry[]>();
        }
        [System.Diagnostics.CodeAnalysis.Experimental("EXP001")]
        public class Preview { public static object Entries() => new Dictionary<string, Preview[]>(); }
        [System.Diagnostics.CodeAnalysis.RequiresDynamicCode("dynamic")]
        public class DynamicOnly { public static object Entries() => new DynamicOnly[1]; }
        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("trim")]
        public class TrimUnsafe { public static object Entries() => new List<TrimUnsafe>(); }
        public class NonWire { public Action? Callback { get; set; } }
        file class Local { }
        public interface IFactory { static abstract int Create(); }
        public static class Unrelated
        {
            public static List<Action> Callbacks { get; } = [];
            public static List<System.IO.Stream> Streams { get; } = [];
            public static List<System.IO.MemoryStream> Buffers { get; } = [];
            public static Dictionary<string, List<NonWire[]>> Other { get; } = [];
            public static object Anonymous() => new[] { new { X = 1 } };
            public static object Mixed() => new List<object> { new { X = 1 } };
            public static object Map()
            {
                var map = System.Linq.Enumerable.ToDictionary(new[] { new { X = 1 } }, x => x.X);
                return map;
            }
            public static object Tuple() => new[] { (1, new { X = 1 }) };
            public static object Locals() => new List<Local[]> { new Local[1] };
            public static object LocalList() => new List<Local>();
            public static object Dynamic() => new dynamic[1];
            public static object DynamicList() => new List<dynamic>();
            public static object Nested() => new List<Dictionary<string, dynamic[]>>();
            public static object Factories() => new List<IFactory[]>();
            public static object Open<T>() => new List<T[]>();
        }
        """;

    [Fact]
    public void UnrelatedCollectionsCannotIntroduceInvalidHelperArguments()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            public partial class Widget : CustomResource<Spec> { }
            public partial class Spec
            {
                [JsonExtensionData] public Dictionary<string, object?>? Extra { get; set; }
                [JsonIgnore] public (int, List<int>) Pair { get; set; } = (1, [2]);
            }

            """ + UnrelatedCollections);
        foreach (var name in new[] { "Removed", "Deprecated", "Preview", "DynamicOnly", "TrimUnsafe" })
            Assert.DoesNotContain("global::T." + name, code.Content);
        Assert.DoesNotContain("anonymous type", code.Content);
        Assert.DoesNotContain("global::T.Local", code.Content);
        Assert.DoesNotContain("global::T.IFactory", code.Content);
        Assert.DoesNotContain("Dictionary<string, object[]>", code.Content);
        dynamic spec = code.New("T.Spec");
        dynamic copy = spec.DeepCopy();
        spec.Pair.Item2.Clear();
        Assert.Equal(2, (int)copy.Pair.Item2[0]);
    }

    internal const string ManualModels = """
        public partial record ManualRecord(string Name)
        {
            public required List<int> Items { get; set; } = [];
            [JsonIgnore] public required object? Cache { get; set; } = new List<int>();
            public void DeepCopyInto(ManualRecord target)
            {
                target.Items.Clear();
                target.Items.AddRange(Items);
                var cache = (List<int>)target.Cache!;
                cache.Clear();
                cache.AddRange((List<int>)Cache!);
            }
        }
        public partial class ManualClass
        {
            public required List<int> Items { get; set; } = [];
            public void DeepCopyInto(ManualClass target)
            {
                target.Items.Clear();
                target.Items.AddRange(Items);
            }
        }
        public partial class ManualDerived : ManualClass
        {
            public int Id { get; set; }
        }
        public partial record ManualDerivedRecord(string Name) : ManualRecord(Name)
        {
            public int Id { get; set; }
        }
        public partial class ManualPrimary(string name)
        {
            public string Name { get; } = name;
            public required List<int> Items { get; set; } = [];
            public void DeepCopyInto(ManualPrimary target)
            {
                target.Items.Clear();
                target.Items.AddRange(Items);
            }
        }
        """;

    [Fact]
    public void HandwrittenCopyIntoReceivesIndependentRequiredStorage()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            public partial class Widget : CustomResource<Spec> { }
            public partial class Spec
            {
                [JsonIgnore] public ManualRecord? Record { get; set; }
                [JsonIgnore] public ManualDerivedRecord? DerivedRecord { get; set; }
                public ManualClass? Plain { get; set; }
                public ManualDerived? Derived { get; set; }
                public ManualPrimary? Primary { get; set; }
            }

            """ + ManualModels);
        foreach (dynamic model in new object[]
                 {
                     code.New("T.ManualRecord", "a"),
                     code.New("T.ManualDerivedRecord", "ar"),
                     code.New("T.ManualClass"),
                     code.New("T.ManualDerived"),
                     code.New("T.ManualPrimary", "b")
                 })
        {
            model.Items.Add(12);
            var hasCache = model.GetType().Name is "ManualRecord" or "ManualDerivedRecord";
            if (hasCache) model.Cache.Add(34);
            dynamic copy = model.DeepCopy();
            Assert.Equal(12, Assert.Single((List<int>)model.Items));
            Assert.False(ReferenceEquals(model.Items, copy.Items));
            model.Items.Clear();
            Assert.Equal(12, Assert.Single((List<int>)copy.Items));
            if (hasCache)
            {
                Assert.Equal(34, Assert.Single((List<int>)model.Cache));
                Assert.False(ReferenceEquals(model.Cache, copy.Cache));
                model.Cache.Clear();
                Assert.Equal(34, Assert.Single((List<int>)copy.Cache));
            }
        }
    }

    internal const string ExtensionModels = """
        public partial class Extended : CustomResource<ExtensionSpec> { }
        public partial class ExtensionSpec
        {
            [JsonExtensionData] public Dictionary<string, object?> Extra { get; set; } = new()
            {
                ["ext"] = new Dictionary<string, string[]> { ["k"] = ["v"] },
                ["custom"] = new Dictionary<string, List<long[]>> { ["k"] = [[17]] },
                ["nestedMaps"] = new List<Dictionary<string, object?>> { new() { ["value"] = 42 } }
            };
        }
        """;

    [Theory]
    [InlineData(GenerationMode.Full)]
    [InlineData(GenerationMode.Metadata)]
    public void ExtensionCollectionsHaveWireMetadata(GenerationMode mode)
    {
        using var code = GeneratedCode.Build(Usings + "namespace T;\n" + ExtensionModels + "\n" + UnrelatedCollections, mode: mode);
        var registrations = code.Content.Split('\n').Where(line => line.Contains("JsonSerializable(")).ToArray();
        foreach (var name in new[] { "Action", "Stream", "NonWire", "UnrelatedBase", "RemovedDerived" })
            Assert.DoesNotContain(registrations, line => line.Contains(name));
        Assert.Contains(registrations, line => line.Contains("List<long[]>"));
        Assert.Contains(registrations, line => line.Contains("List<global::System.Collections.Generic.Dictionary<string, object>>"));
        dynamic model = code.New("T.Extended");
        var extra = (Dictionary<string, object?>)model.Spec.Extra;
        extra["arrays"] = new Dictionary<string, int[]> { ["n"] = [42] };
        extra["lists"] = new Dictionary<string, List<string>> { ["s"] = ["abc"] };
        extra["rows"] = new List<string[]> { new[] { "row" } };
        extra["matrix"] = new string[][] { ["cell"] };
        object value = mode == GenerationMode.Full ? model.DeepCopy() : model;
        if (!ReferenceEquals(value, model)) ((Dictionary<string, string[]>)extra["ext"]!)["k"][0] = "changed";
        var json = KubeJsonSerializer.Serialize(value);
        using var doc = JsonDocument.Parse(json);
        var spec = doc.RootElement.GetProperty("spec");
        Assert.Equal("v", spec.GetProperty("ext").GetProperty("k")[0].GetString());
        Assert.Equal(17, spec.GetProperty("custom").GetProperty("k")[0][0].GetInt32());
        Assert.Equal(42, spec.GetProperty("nestedMaps")[0].GetProperty("value").GetInt32());
        Assert.Equal(42, spec.GetProperty("arrays").GetProperty("n")[0].GetInt32());
        Assert.Equal("abc", spec.GetProperty("lists").GetProperty("s")[0].GetString());
        Assert.Equal("row", spec.GetProperty("rows")[0][0].GetString());
        Assert.Equal("cell", spec.GetProperty("matrix")[0][0].GetString());
        Assert.NotNull(KubeJsonSerializer.Deserialize(json, value.GetType()));
    }

    [Theory]
    [InlineData(GenerationMode.Full)]
    [InlineData(GenerationMode.Metadata)]
    public void ConverterAloneRegistersExternalCollectionShapes(GenerationMode mode)
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            public partial class Widget : CustomResource<Spec> { }
            public partial class Spec
            {
                [JsonConverter(typeof(PayloadConverter))]
                public List<object> Payload { get; set; } = [];
            }
            public sealed class PayloadConverter : JsonConverter<List<object>>
            {
                public override List<object> Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
                    [JsonElement.ParseValue(ref reader)];
                public override void Write(Utf8JsonWriter writer, List<object> values, JsonSerializerOptions options) =>
                    JsonSerializer.Serialize(writer, values[0], options.GetTypeInfo(values[0].GetType()));
            }
            """, mode: mode);
        Assert.Contains("Dictionary<string, int[]>", string.Join('\n', code.Content.Split('\n').Where(l => l.Contains("JsonSerializable("))));
        dynamic model = code.New("T.Spec");
        model.Payload.Add(new Dictionary<string, int[]> { ["ext"] = [3] });
        object value = mode == GenerationMode.Full ? model.DeepCopy() : model;
        var json = KubeJsonSerializer.Serialize(value);
        Assert.Equal("""{"payload":{"ext":[3]}}""", json);
        dynamic decoded = KubeJsonSerializer.Deserialize(json, value.GetType())!;
        Assert.Equal(3, ((JsonElement)decoded.Payload[0]).GetProperty("ext")[0].GetInt32());
    }

    [Fact]
    public void RequiredConstructorBindingsCopyOnceAndPreserveOtherInitializers()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            public partial class Widget : CustomResource<Spec> { }
            public partial class Spec
            {
                public Policy? Policy { get; set; }
                public Trusted? Trusted { get; set; }
                public Position? Position { get; set; }
                public Counted? Counted { get; set; }
            }
            public sealed class Value
            {
                public int Copies { get; set; }
                public Value DeepCopy() { Copies++; return new(); }
            }
            public partial class Counted(Value first, Value second)
            {
                public required Value First { get; init; } = first;
                public required Value Second { get; set; } = second;
            }
            public partial class Policy(string name, string label, List<int> items, List<int> values, List<int> numbers, string title)
            {
                public required string Name { get; init; } = name;
                public required string Label { get; set; } = label;
                public required List<int> Items { get; init; } = items;
                public required List<int> Values { get; set; } = values;
                [JsonInclude] public required List<int> Numbers = numbers;
                [JsonInclude] public required string Title = title;
                public List<int> Other { get; set; } = [];
            }
            [method: System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
            public partial class Trusted(List<int> items)
            {
                public required List<int> Items { get; init; } = items;
                public List<int> Other { get; init; } = [9];
            }
            public partial record Position(string Name)
            {
                public void DeepCopyInto(Position target) { }
            }
            """);
        dynamic first = code.New("T.Value");
        dynamic second = code.New("T.Value");
        dynamic counted = code.New("T.Counted", first, second);
        dynamic countedCopy = counted.DeepCopy();
        Assert.Equal(1, (int)first.Copies);
        Assert.Equal(1, (int)second.Copies);
        counted.DeepCopyInto(countedCopy);
        Assert.Equal(2, (int)second.Copies);

        var values = new List<int> { 7 };
        dynamic policy = code.New("T.Policy", "a", "b", values, values, values, "c");
        policy.Other.Add(8);
        dynamic copy = policy.DeepCopy();
        dynamic trusted = code.New("T.Trusted", values);
        trusted.Other.Add(10);
        dynamic trustedCopy = trusted.DeepCopy();
        values.Clear();
        policy.Other.Clear();
        trusted.Other.Clear();
        Assert.Equal("a", (string)copy.Name);
        Assert.Equal("b", (string)copy.Label);
        Assert.Equal("c", (string)copy.Title);
        Assert.Equal(7, (int)copy.Items[0]);
        Assert.Equal(7, (int)copy.Values[0]);
        Assert.Equal(7, (int)copy.Numbers[0]);
        Assert.Equal(8, (int)copy.Other[0]);
        Assert.Equal(7, (int)trustedCopy.Items[0]);
        Assert.Equal(10, (int)trustedCopy.Other[1]);
        Assert.Contains("new Position(this.Name);", code.Content);
        Assert.DoesNotContain("Items =", code.Content.Split("new Trusted(")[1].Split("};")[0]);
    }

    // --- H2 / H3: root detection, serializer metadata, fail-fast ---

    [Theory]
    [InlineData("[KubebuilderObject(Root = true)]", "Widget : CustomResource<WidgetSpec>")]
    [InlineData("[KubebuilderResource]", "Widget : CustomResource<WidgetSpec>")]
    [InlineData("", "Widget : CustomResource<WidgetSpec>")]
    public void EveryRootFormGetsDeepCopyAndSerializerMetadata(string attribute, string declaration)
    {
        using var code = GeneratedCode.Build(Usings + $$"""
            namespace T;
            {{attribute}}
            public partial class {{declaration}} { }
            public partial class WidgetSpec { public List<string> Names { get; set; } = []; }
            """);

        dynamic widget = code.New("T.Widget");
        widget.Spec.Names.Add("a");
        dynamic copy = widget.DeepCopy();
        copy.Spec.Names[0] = "b";

        Assert.Equal("a", (string)widget.Spec.Names[0]);
        Assert.True(KubeJsonSerializer.TryGetTypeInfo(code.Type("T.Widget"), out _));
        Assert.True(KubeJsonSerializer.TryGetTypeInfo(typeof(CustomResourceList<>).MakeGenericType(code.Type("T.Widget")), out _));
    }

    [Theory]
    [InlineData("", "[KubebuilderObject(Root = true, GenerateDeepCopy = false)]")]
    [InlineData("// +kubebuilder:object:generate=false\n\n", "")]
    public void DisablingDeepCopyKeepsSerializerMetadata(string fileMarker, string attribute)
    {
        using var code = GeneratedCode.Build(fileMarker + Usings + $$"""
            namespace T;
            {{attribute}}
            public class Widget : CustomResource<WidgetSpec> { }
            public class WidgetSpec { public int Size { get; set; } }
            """);

        Assert.DoesNotContain("DeepCopy()", code.Content);
        dynamic widget = code.New("T.Widget");
        widget.Spec.Size = 3;
        Assert.Contains("\"size\":3", KubeJsonSerializer.Serialize((object)widget, code.Type("T.Widget")));
    }

    [Fact]
    public void RootThatCannotBeCopiedIsRejected()
    {
        var notPartial = Rejects("namespace T; public class Widget : CustomResource { }");
        Assert.Contains("T.Widget", notPartial);
        Assert.Contains("partial", notPartial);
        Assert.Contains("Types.cs:", notPartial);

        Assert.Contains("parameterless constructor", Rejects(
            "namespace T; public partial class Widget : CustomResource { public Widget(string name) { } }"));
        Assert.Contains("ref struct", Rejects(
            "namespace T; [KubebuilderObject(Root = false, GenerateDeepCopy = true)] public ref partial struct Widget { }"));
        Assert.Contains("'Outer' is not declared partial", Rejects(
            "namespace T; public class Outer { public partial class Widget : CustomResource { } }"));
    }

    [Theory]
    [InlineData("int[,]", "multi-dimensional")]
    [InlineData("List<int[,]>", "multi-dimensional")]
    [InlineData("dynamic", "dynamic")]
    [InlineData("List<dynamic>", "dynamic")]
    [InlineData("Action", "delegates")]
    [InlineData("unsafe int*", "pointers")]
    [InlineData("nint", "native integers")]
    public void UnserializablePropertyOfRootIsRejectedWithItsPath(string type, string reason)
    {
        var modifier = type.StartsWith("unsafe", StringComparison.Ordinal) ? "unsafe " : "";
        var message = Rejects($$"""
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec { public Inner? Nested { get; set; } }
            public partial class Inner { public {{modifier}}{{type.Replace("unsafe ", "")}} Bad { get; set; } }
            """);

        Assert.Contains("Widget.Spec.Nested.Bad", message);
        Assert.Contains(reason, message);
        Assert.Contains("Types.cs:", message);
    }

    [Fact]
    public void IgnoredOrConvertedPropertiesMayHaveUnserializableTypes()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec
            {
                [JsonIgnore] public int[,]? Grid { get; set; }
                [JsonIgnore] public Action? Callback { get; set; }
            }
            """);

        dynamic widget = code.New("T.Widget");
        widget.Spec.Grid = new[,] { { 1, 2 } };
        dynamic copy = widget.DeepCopy();
        copy.Spec.Grid[0, 0] = 9;
        Assert.Equal(1, (int)widget.Spec.Grid[0, 0]);
    }

    [Fact]
    public void UnresolvedTypesAreRejectedWithTheirPath()
    {
        var property = Rejects("""
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec { public List<MissingType> Items { get; set; } = []; }
            """);
        Assert.Contains("MissingType", property);
        Assert.Contains("Items", property);
        Assert.Contains("Types.cs:", property);

        Assert.Contains("MissingBase", Rejects(
            "namespace T; [KubebuilderObject(Root = true)] public partial class Widget : MissingBase { }"));
        Assert.Contains("MissingSpec", Rejects("namespace T; public partial class Widget : CustomResource<MissingSpec> { }"));
    }

    [Fact]
    public void EndlesslyExpandingGenericIsRejectedInsteadOfHanging()
    {
        Assert.Contains("without end", Rejects("""
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec { public Node<int>? Root { get; set; } }
            public partial class Node<T> { public Node<List<T>>? Next { get; set; } }
            """));
    }

    [Fact]
    public void IgnoredExpandingMemberBoundsRuntimeTypeDiscovery()
    {
        var generated = GeneratedCode.Generate(Usings + """
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec { public Node<int>? Root { get; set; } }
            public partial class Node<T>
            {
                [JsonIgnore] public Node<(T, T)>? Next { get; set; }
                public T Value { get; set; } = default!;
            }
            """);
        Assert.Contains("value is global::System.ValueTuple<int, int>", generated);
        Assert.InRange(generated.Split("value is global::System.ValueTuple<").Length - 1, 2, 12);
    }

    [Fact]
    public void FiniteGenericSubstitutionsReachIgnoredGrandchildTuple()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec { public Node<int, string> Root { get; set; } = new(); }
            public partial class Node<T, U>
            {
                [JsonIgnore] public Node<U, Item>? Next { get; set; }
                public Box<(string, T)>? Data { get; set; }
                public void AddNext() => Next = new();
                public void SetData(T value) => Data = new() { Value = ("key", value) };
            }
            public partial class Box<T> { public T Value { get; set; } = default!; }
            public partial class Item { public int Count { get; set; } }
            """);
        dynamic widget = code.New("T.Widget");
        dynamic node = widget.Spec.Root;
        node.AddNext();
        node.Next.AddNext();
        dynamic item = code.New("T.Item");
        item.Count = 42;
        node.Next.Next.SetData(item);

        dynamic copy = widget.DeepCopy();
        copy.Spec.Root.Next.Next.Data.Value.Item2.Count = 7;
        Assert.Equal(42, (int)item.Count);
        Assert.Equal(7, (int)copy.Spec.Root.Next.Next.Data.Value.Item2.Count);
    }

    // --- H4: data safety ---

    [Fact]
    public void CopiesPrivateSettersGetterOnlyCollectionsAndJsonIncludeFields()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Holder
            {
                public string Secret { get; private set; } = "";
                public List<string>? Hidden { get; internal set; }
                public List<string> Items { get; } = [];
                public IList<Child> Children { get; } = new List<Child>();
                public Dictionary<string, Child> Map { get; } = new();
                public IDictionary<string, int> Counts { get; } = new Dictionary<string, int>();
                public HashSet<int> Set { get; } = [];
                public ISet<int> ISet { get; } = new HashSet<int>();
                public Stack<int> Stack { get; } = new();
                public Child Nested { get; } = new();
                public string Computed => Secret + "!";
                [JsonInclude] public List<int> Field = [];
                public List<string> Combined => Items.Concat(["x"]).ToList();
                public Holder Fill(string secret) { Secret = secret; Hidden = ["h"]; return this; }
            }
            public partial class Child { public int Value { get; set; } }
            """);

        dynamic holder = code.New("T.Holder");
        holder.Fill("s");
        holder.Items.Add("a");
        dynamic child = code.New("T.Child");
        child.Value = 1;
        holder.Children.Add(child);
        holder.Map["k"] = child;
        holder.Counts["c"] = 5;
        holder.Set.Add(7);
        holder.ISet.Add(8);
        holder.Stack.Push(1);
        holder.Stack.Push(2);
        holder.Nested.Value = 4;
        holder.Field.Add(6);

        dynamic copy = holder.DeepCopy();
        Assert.Equal("s", (string)copy.Secret);
        Assert.Equal("a", (string)copy.Items[0]);
        Assert.Equal(1, (int)copy.Children[0].Value);
        Assert.Equal(1, (int)copy.Map["k"].Value);
        Assert.Equal(5, (int)copy.Counts["c"]);
        Assert.Contains(7, (HashSet<int>)copy.Set);
        Assert.Contains(8, (ISet<int>)copy.ISet);
        Assert.Equal([2, 1], (Stack<int>)copy.Stack);
        Assert.Equal(4, (int)copy.Nested.Value);
        Assert.Equal([6], (List<int>)copy.Field);

        copy.Children[0].Value = 100;
        copy.Map["k"].Value = 100;
        copy.Nested.Value = 100;
        copy.Field.Add(1);
        copy.Items.Clear();
        Assert.Equal(1, (int)child.Value);
        Assert.Equal(4, (int)holder.Nested.Value);
        Assert.Single((List<int>)holder.Field);
        Assert.Single((List<string>)holder.Items);

        // Copying onto itself must not clear the collections first.
        holder.DeepCopyInto(holder);
        Assert.Single((List<string>)holder.Items);
    }

    [Fact]
    public void OrdinaryClassesCopyPrivateAutoPropertiesAndTheirContents()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class Item { public int Value { get; set; } }
            public partial class WidgetSpec
            {
                private List<string> Tags { get; set; } = [];
                private Dictionary<string, Item> Map { get; init; } = new();
                private List<string> ReadOnlyList { get; } = [];
                public void Add(string tag)
                {
                    Tags.Add(tag);
                    Map.Add(tag, new Item { Value = Tags.Count });
                    ReadOnlyList.Add(tag);
                }
                public void Update() => Map["a"].Value++;
                public string Snapshot() => $"{Tags.Count}/{Map.Count}/{Map["a"].Value}/{ReadOnlyList.Count}";
            }
            """);
        dynamic widget = code.New("T.Widget");
        widget.Spec.Add("a");
        dynamic copy = widget.DeepCopy();
        Assert.Equal("1/1/1/1", (string)copy.Spec.Snapshot());
        copy.Spec.Add("b");
        copy.Spec.Update();
        Assert.Equal("2/2/2/2", (string)copy.Spec.Snapshot());
        Assert.Equal("1/1/1/1", (string)widget.Spec.Snapshot());
    }

    [Fact]
    public void BaseAndDerivedCopyTheirOwnPrivateCollections()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            public partial class Base
            {
                private List<string> Tags { get; set; } = [];
                private List<int> Sizes { get; } = [];
                private Dictionary<string, int> Map { get; } = new();
                public void AddBase(string tag) { Tags.Add(tag); Sizes.Add(tag.Length); Map.Add(tag, tag.Length); }
                public string BaseState() => $"{Tags.Count}/{Sizes.Count}/{Map.Count}";
            }
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Derived : Base
            {
                private List<string> Tags { get; set; } = [];
                public void Add(string tag) => Tags.Add(tag);
                public int Count => Tags.Count;
            }
            """);
        Assert.Contains("base.CopyFieldsInto(target);", code.Content);
        dynamic original = code.New("T.Derived");
        original.AddBase("base");
        original.Add("derived");
        dynamic copy = original.DeepCopy();
        Assert.Equal("1/1/1", (string)copy.BaseState());
        Assert.Equal(1, (int)copy.Count);
        copy.AddBase("another");
        copy.Add("another");
        Assert.Equal("2/2/2", (string)copy.BaseState());
        Assert.Equal(2, (int)copy.Count);
        Assert.Equal("1/1/1", (string)original.BaseState());
        Assert.Equal(1, (int)original.Count);
    }

    [Theory]
    [InlineData("private List<string> Tags = [];", "cannot be assigned")]
    [InlineData("private List<string> Tags { get; set; } = [];", "cannot be assigned")]
    [InlineData("private List<string> Tags { get; init; } = [];", "cannot be assigned")]
    [InlineData("private List<string> Tags { get; } = [];", "no setter")]
    [InlineData("public List<string> Tags { private get; set; } = [];", "cannot be assigned")]
    public void InaccessibleMutableBaseStateFailsGeneration(string property, string diagnostic)
    {
        var message = Rejects($$"""
            namespace T;
            public class Base { {{property}} }
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Derived : Base { public int Value { get; set; } }
            """);
        Assert.Contains("Tags", message);
        Assert.Contains(diagnostic, message);
    }

    [Theory]
    [InlineData("", "private int Secret { get; set; } = 1;", "cannot be assigned")]
    [InlineData("", "private Guid Secret { get; init; } = Guid.NewGuid();", "init-only")]
    [InlineData("partial", "private Guid Secret { get; init; } = Guid.NewGuid();", "init-only")]
    [InlineData("partial", "private List<int> Secret { get; init; } = [];", "init-only")]
    public void InaccessibleBaseSlotsCannotBeResetByConstruction(string modifier, string member, string diagnostic)
    {
        var message = Rejects($$"""
            namespace T;
            public {{modifier}} class Base { {{member}} }
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Derived : Base { }
            """);
        Assert.Contains("Base.Secret", message);
        Assert.Contains(diagnostic, message);
    }

    [Theory]
    [InlineData("abstract", "private")]
    [InlineData("abstract", "protected")]
    [InlineData("", "private")]
    [InlineData("", "protected")]
    public void BaseCopyIntoCannotPreserveGetterOnlyIdentity(string modifier, string visibility)
    {
        var error = Rejects($$"""
            namespace T;
            public {{modifier}} partial class Base
            {
                private int Counter { get; set; }
                {{visibility}} Guid Id { get; } = Guid.NewGuid();
            }
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Derived : Base { }
            """);
        Assert.Contains("Base.Id", error);
        Assert.Contains("no setter", error);
    }

    [Theory]
    [InlineData("public Guid Id { get; init; } = Guid.NewGuid();", "")]
    [InlineData("", "public Guid Id { get; init; } = Guid.NewGuid();")]
    public void GetterOnlyObjectRequiresCompleteCopyInto(string own, string inherited)
    {
        var source = $$"""
            namespace T;
            public partial class Base { {{inherited}} }
            public partial class State : Base
            {
                {{own}}
                public int Count { get; set; }
            }
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Holder { private State Inner { get; } = new(); }
            """;
        Assert.Contains("Holder.Inner", Rejects(source));
        using var code = GeneratedCode.Build(Usings + source.Replace("private State Inner { get; }", "public State Inner { get; set; }"));
        dynamic holder = code.New("T.Holder");
        holder.Inner.Count = 42;
        dynamic copy = holder.DeepCopy();
        Assert.Equal((Guid)holder.Inner.Id, (Guid)copy.Inner.Id);
        Assert.Equal(42, (int)copy.Inner.Count);
    }

    [Theory]
    [InlineData("partial class Derived : State { public Guid Id { get; init; } = Guid.NewGuid(); }")]
    [InlineData("class Derived : State { public int N { get; set; } }")]
    public void GetterOnlyBaseRequiresAllDerivedStateToBePopulatable(string derived)
    {
        Assert.Contains("Holder.Inner", Rejects($$"""
            namespace T;
            public partial class State { public int X { get; set; } }
            public {{derived}}
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Holder { private State Inner { get; } = new Derived(); }
            """));
    }

    [Fact]
    public void AbstractGetterRequiresKnownConcreteInitializerAndDispatchesThroughBase()
    {
        const string source = """
            namespace T;
            public abstract partial class State { public int X { get; set; } }
            public partial class Middle : State { private int n; public void Change() => n++; public int N => n; }
            public sealed partial class Derived : Middle { public int Y { get; set; } }
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Holder { public State Inner { get; } = new Derived(); }
            """;
        Assert.Contains("Holder.Inner", Rejects(source.Replace("new Derived()", "null!")));
        using var code = GeneratedCode.Build(Usings + source);
        dynamic original = code.New("T.Holder");
        original.Inner.Change();
        original.Inner.X = 2;
        original.Inner.Y = 3;
        dynamic copy = original.DeepCopy();
        Assert.Equal(1, (int)copy.Inner.N);
        Assert.Equal(2, (int)copy.Inner.X);
        Assert.Equal(3, (int)copy.Inner.Y);
        dynamic middle = code.New("T.Middle");
        Assert.Throws<InvalidOperationException>(() => { middle.DeepCopyInto(original.Inner); });
    }

    [Theory]
    [InlineData("Item")]
    [InlineData("Box<Item>")]
    [InlineData("Box<List<Item>>")]
    [InlineData("Wrapper")]
    public void DirectAndGenericFallbacksCheckNestedJsonState(string type)
    {
        Assert.Contains("Item.X", Rejects($$"""
            namespace T;
            public partial class Widget : CustomResource<Spec> { }
            public partial class Spec { public {{type}}? Data { get; set; } }
            public partial class Box<T> { public T? Value { get; set; } }
            public class Wrapper { public List<Item> Items { get; set; } = []; }
            public class Item { public Item() => Ready = true; public bool Ready { get; set; } [JsonIgnore] public int X { get; set; } }
            """));
    }

    [Fact]
    public void GetterOnlyObjectCanPopulateNestedCollectionsAndConstantState()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Holder { public State Inner { get; } = new(); }
            public partial class State
            {
                public int Count { get; set; }
                public int Version { get; } = 1;
                public Child Nested { get; } = new();
            }
            public partial class Child { public List<int> Values { get; } = []; }
            """);
        dynamic holder = code.New("T.Holder");
        holder.Inner.Count = 10;
        holder.Inner.Nested.Values.Add(42);
        dynamic copy = holder.DeepCopy();
        Assert.Equal(10, (int)copy.Inner.Count);
        Assert.Equal(42, (int)copy.Inner.Nested.Values[0]);
        Assert.NotSame((object)holder.Inner.Nested.Values, (object)copy.Inner.Nested.Values);
    }

    [Fact]
    public void HiddenInitOnlyBaseSlotCannotBeInitialized()
    {
        var error = Rejects("""
            namespace T;
            public abstract partial class Base
            {
                protected Guid Value { get; init; } = Guid.NewGuid();
                private int Counter { get; set; }
                public Guid ReadId() => Value;
            }
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Derived : Base { public new int Value { get; set; } }
            """);
        Assert.Contains("Base.Value", error);
        Assert.Contains("hidden", error);
    }

    [Theory]
    [InlineData("partial", "private", "")]
    [InlineData("partial", "protected", "new")]
    [InlineData("", "public", "new")]
    public void HiddenWritableSlotsAreCopiedIndependently(string modifier, string visibility, string hiding)
    {
        using var code = GeneratedCode.Build(Usings + $$"""
            namespace T;
            public {{modifier}} class Base
            {
                {{visibility}} int Value { get; set; }
                public void SetBase(int value) => Value = value;
                public int ReadBase() => Value;
            }
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Derived : Base { public {{hiding}} string Value { get; set; } = ""; }
            """);
        dynamic original = code.New("T.Derived");
        original.SetBase(42);
        original.Value = "derived";
        dynamic copy = original.DeepCopy();
        Assert.Equal(42, (int)copy.ReadBase());
        Assert.Equal("derived", (string)copy.Value);
    }

    [Fact]
    public void HiddenGetterOnlyCollectionIsRefilledThroughTheBaseReceiver()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            public class Base
            {
                public List<int> Value { get; } = [];
                public List<int> ReadBase() => Value;
            }
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Derived : Base { public new int Value { get; set; } }
            """);
        dynamic original = code.New("T.Derived");
        original.ReadBase().Add(42);
        original.Value = 11;
        dynamic copy = original.DeepCopy();
        Assert.Equal(42, (int)copy.ReadBase()[0]);
        Assert.Equal(11, (int)copy.Value);
    }

    [Fact]
    public void HiddenProtectedSetterCannotBeAccessedThroughABaseReceiver()
    {
        Assert.Contains("Base.Value", Rejects("""
            namespace T;
            public class Base { protected int Value { get; set; } }
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Derived : Base { public new int Value { get; set; } }
            """));
    }

    [Fact]
    public void OverriddenSetterRunsOnlyOnce()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            public partial class Base<T> { public virtual int Value { get; set; } }
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Derived : Base<int>
            {
                private int calls;
                public int Calls() => calls;
                public override int Value { get => base.Value; set { calls++; base.Value = value; } }
            }
            """);
        dynamic original = code.New("T.Derived");
        original.Value = 42;
        dynamic copy = original.DeepCopy();
        Assert.Equal(42, (int)copy.Value);
        Assert.Equal(1, (int)copy.Calls());
    }

    [Fact]
    public void BaseCopyIntoLeavesAccessibleInitOnlyStateForDerivedConstruction()
    {
        const string source = """
            namespace T;
            public abstract partial class Base
            {
                private int Counter { get; set; }
                protected Guid Id { get; init; } = Guid.NewGuid();
                public string Tag { get; } = "fixed-v1";
                public Guid ReadId() => Id;
            }
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Derived : Base { }
            """;
        Assert.Contains("init-only", Rejects(source.Replace("protected Guid", "private Guid", StringComparison.Ordinal)));
        using var code = GeneratedCode.Build(Usings + source);
        dynamic original = code.New("T.Derived");
        dynamic copy = original.DeepCopy();
        Assert.Equal((Guid)original.ReadId(), (Guid)copy.ReadId());
        Assert.Equal("fixed-v1", (string)copy.Tag);
    }

    [Fact]
    public void InheritedCopyIntoPreservesPrivateScalarSlotsEvenWithoutDerivedMembers()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            public partial class Base
            {
                private int Secret { get; set; } = 1;
                private Guid MutableId { get; set; } = Guid.NewGuid();
                public void Change() { Secret++; MutableId = Guid.NewGuid(); }
                public string State() => $"{Secret}/{MutableId}";
            }
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Derived : Base { }
            """);
        dynamic original = code.New("T.Derived");
        original.Change();
        dynamic copy = original.DeepCopy();
        Assert.StartsWith("2/", (string)copy.State());
        Assert.Equal((string)original.State(), (string)copy.State());
    }

    [Fact]
    public void RecordClonePreservesPrivateBaseInitializer()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            public partial record Base
            {
                private Guid Id { get; init; } = Guid.NewGuid();
                public Guid ReadId() => Id;
            }
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial record Derived : Base;
            """);
        dynamic original = code.New("T.Derived");
        Assert.Equal((Guid)original.ReadId(), (Guid)original.DeepCopy().ReadId());
    }

    [Theory]
    [InlineData("private", "Item")]
    [InlineData("private", "List<Item>")]
    [InlineData("protected", "List<Item>")]
    [InlineData("private protected", "List<Item>")]
    public void GenericDispatchRejectsInaccessibleArguments(string visibility, string argument)
    {
        var error = Rejects($$"""
            namespace T;
            public partial class Box<T> { public T? Data { get; set; } }
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec
            {
                {{visibility}} partial class Item { }
                private Box<{{argument}}> Cache { get; set; } = new();
            }
            """);
        Assert.Contains("WidgetSpec.Item", error);
        Assert.Contains("generic DeepCopy", error);
        Assert.Contains("internal or public", error);
    }

    [Fact]
    public void GenericDispatchChecksArgumentsAfterSubstitution()
    {
        var error = Rejects("""
            namespace T;
            public partial class Box<T> { public T? Data { get; set; } }
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec { private Outer<int> Cache { get; set; } = new(); }
            public partial class Outer<T>
            {
                private partial class Item { }
                private Box<List<Item>> Values { get; set; } = new();
            }
            """);
        Assert.Contains("Outer<int>.Item", error);
        Assert.Contains("internal or public", error);
    }

    [Theory]
    [InlineData("[new()]")]
    [InlineData("new List<Item> { new Item() }")]
    public void PrivateInlineCollectionsAndInternalGenericArgumentsAreCopiedIndependently(string initializer)
    {
        using var code = GeneratedCode.Build(Usings + $$"""
            namespace T;
            public partial class Box<T> { public T? Data { get; set; } }
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec
            {
                private partial class Item { public int Value { get; set; } }
                internal partial class InternalItem { public int Value { get; set; } }
                private List<Item> DirectList { get; set; } = {{initializer}};
                private Box<List<InternalItem>> Cache { get; set; } = new() { Data = [new()] };
                public void Change() { DirectList[0].Value++; Cache.Data![0].Value++; }
                public string State() => $"{DirectList[0].Value}/{Cache.Data![0].Value}";
            }
            """);
        dynamic source = code.New("T.WidgetSpec");
        source.Change();
        dynamic copy = source.DeepCopy();
        copy.Change();
        Assert.Equal("2/2", (string)copy.State());
        Assert.Equal("1/1", (string)source.State());
    }

    [Fact]
    public void PrivateNestedStateStaysInsideTheDeclaringType()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            public partial class Gateway : CustomResource<GatewaySpec> { }
            public partial class GatewaySpec
            {
                [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
                private partial class PrivateNested { public List<string> Values { get; set; } = []; }
                private PrivateNested? Nested { get; set; }
                [JsonExtensionData]
                public Dictionary<string, object?>? Extra { get; set; }
                public void Add(string value) => (Nested ??= new()).Values.Add(value);
                public int Count => Nested?.Values.Count ?? 0;
            }
            """);
        Assert.Contains("this.Nested?.DeepCopy()", code.Content);
        var helpers = code.Content.IndexOf("file static class __DeepCopyHelpers", StringComparison.Ordinal);
        Assert.True(helpers > 0);
        Assert.DoesNotContain("PrivateNested", code.Content[helpers..]);
        Assert.DoesNotContain(code.Content.Split('\n'), line =>
            line.Contains("JsonSerializable(") && line.Contains("PrivateNested"));
        dynamic gateway = code.New("T.Gateway");
        gateway.Spec.Add("original");
        dynamic copy = gateway.DeepCopy();
        Assert.Equal(1, (int)copy.Spec.Count);
        copy.Spec.Add("copy");
        Assert.Equal(2, (int)copy.Spec.Count);
        Assert.Equal(1, (int)gateway.Spec.Count);
    }

    [Fact]
    public void InheritedPrivateStateIsCopiedByTheBaseType()
    {
        const string source = """
            namespace T;
            public {0} class Base
            {
                public string Token { get; private set; } = "";
                public void SetToken(string value) => Token = value;
            }
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Derived : Base { public List<string> Tags { get; set; } = []; }
            """;

        using var code = GeneratedCode.Build(Usings + source.Replace("{0}", "partial"));
        dynamic derived = code.New("T.Derived");
        derived.SetToken("t");
        Assert.Equal("t", (string)derived.DeepCopy().Token);

        var message = Rejects(source.Replace("{0}", ""));
        Assert.Contains("Token", message);
        Assert.Contains("partial", message);
    }

    [Fact]
    public void DerivedInstancesAreNotSliced()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec
            {
                public Shape? Shape { get; set; }
                public List<Shape> Shapes { get; set; } = [];
                public Plain? Plain { get; set; }
            }
            public partial class Shape { public string Name { get; set; } = ""; }
            public partial class Circle : Shape { public List<int> Radii { get; set; } = []; }
            public class Square : Shape { public List<int> Sides { get; set; } = []; }
            public class Plain { public int A { get; set; } }
            public class PlainChild : Plain { public int B { get; set; } }
            """);

        dynamic widget = code.New("T.Widget");
        dynamic circle = code.New("T.Circle");
        circle.Radii.Add(1);
        dynamic square = code.New("T.Square");
        square.Sides.Add(2);
        dynamic plain = code.New("T.PlainChild");
        plain.B = 3;
        widget.Spec.Shape = circle;
        widget.Spec.Shapes.Add(square);
        widget.Spec.Plain = plain;

        dynamic copy = widget.DeepCopy();
        Assert.Equal("Circle", ((object)copy.Spec.Shape).GetType().Name);
        Assert.Equal("Square", ((object)copy.Spec.Shapes[0]).GetType().Name);
        Assert.Equal("PlainChild", ((object)copy.Spec.Plain).GetType().Name);
        Assert.Equal(3, (int)copy.Spec.Plain.B);
        copy.Spec.Shape.Radii[0] = 9;
        copy.Spec.Shapes[0].Sides[0] = 9;
        Assert.Equal(1, (int)circle.Radii[0]);
        Assert.Equal(2, (int)square.Sides[0]);
    }

    [Fact]
    public void PolymorphicInterfaceAbstractAndStructPropertiesAreNotAliased()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Holder
            {
                public IPlugin? Plugin { get; set; }
                public Animal? Animal { get; set; }
                public Point Point { get; set; }
                public Point? MaybePoint { get; set; }
                public JsonElement Element { get; set; }
                public JsonNode? Node { get; set; }
                [JsonExtensionData] public Dictionary<string, object?> Bag { get; set; } = new();
            }
            [JsonPolymorphic, JsonDerivedType(typeof(Plugin), "plugin")]
            public interface IPlugin { }
            public class Plugin : IPlugin { public List<int> Values { get; set; } = []; }
            public abstract partial class Animal { public string Name { get; set; } = ""; }
            public partial class Dog : Animal { public List<int> Toys { get; set; } = []; }
            public struct Point { public List<int> Coordinates { get; set; } }
            """);

        dynamic holder = code.New("T.Holder");
        dynamic plugin = code.New("T.Plugin");
        plugin.Values.Add(1);
        dynamic dog = code.New("T.Dog");
        dog.Toys.Add(1);
        dog.Name = "rex";
        object point = code.New("T.Point");
        code.Type("T.Point").GetProperty("Coordinates")!.SetValue(point, new List<int> { 1 });
        holder.Plugin = plugin;
        holder.Animal = dog;
        code.Type("T.Holder").GetProperty("Point")!.SetValue((object)holder, point);
        code.Type("T.Holder").GetProperty("MaybePoint")!.SetValue((object)holder, point);
        holder.Bag["list"] = new List<object?> { new Dictionary<string, object?> { ["k"] = "v" }, null, 1L };

        // A default JsonElement has no document, and cloning it would throw.
        dynamic copy = holder.DeepCopy();
        Assert.Equal(JsonValueKind.Undefined, ((JsonElement)copy.Element).ValueKind);
        copy.Plugin.Values[0] = 9;
        copy.Animal.Toys[0] = 9;
        ((List<int>)code.Type("T.Point").GetProperty("Coordinates")!.GetValue((object)copy.Point)!)[0] = 9;
        ((List<int>)code.Type("T.Point").GetProperty("Coordinates")!.GetValue((object)copy.MaybePoint)!)[0] = 9;
        ((Dictionary<string, object?>)copy.Bag["list"][0])["k"] = "changed";

        Assert.Equal(1, (int)plugin.Values[0]);
        Assert.Equal(1, (int)dog.Toys[0]);
        Assert.Equal("rex", (string)copy.Animal.Name);
        Assert.Equal([1], (List<int>)code.Type("T.Point").GetProperty("Coordinates")!.GetValue(point)!);
        Assert.Equal("v", ((Dictionary<string, object?>)((List<object?>)holder.Bag["list"])[0]!)["k"]);
    }

    [Fact]
    public void RecordThatWouldShareAGetterOnlyCollectionIsConstructedOrRejected()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial record Tagged { public string Name { get; init; } = ""; public List<string> Tags { get; } = []; }
            """);
        dynamic tagged = code.New("T.Tagged");
        tagged.Tags.Add("a");
        dynamic copy = tagged.DeepCopy();
        copy.Tags.Add("b");
        Assert.Single((List<string>)tagged.Tags);

        Assert.Contains("Tags", Rejects("""
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial record Tagged(string Name) { public List<string> Tags { get; } = []; }
            """));
        Assert.Contains("Tags", Rejects("""
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial struct Tagged { public Tagged() { } public List<string> Tags { get; } = []; }
            """));
    }

    // --- M4 / M5: hand-written methods and no-op DeepCopyInto ---

    [Fact]
    public void HandWrittenMethodsAreNotDuplicated()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class HasCopy { public int A { get; set; } public HasCopy DeepCopy() => new() { A = 42 }; }
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class HasInto { public int A { get; set; } public void DeepCopyInto(HasInto target) => target.A = 43; }
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class HasObject { public int A { get; set; } public object DeepCopyObject() => "mine"; }
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class NoConstructor
            {
                public NoConstructor(int a) => A = a;
                public int A { get; set; }
                public NoConstructor DeepCopy() => new(A);
            }
            """);

        Assert.Equal(42, (int)code.New("T.HasCopy").DeepCopy().A);
        Assert.Equal(42, (int)((dynamic)((IDeepCopyable)code.New("T.HasCopy")).DeepCopyObject()).A);
        Assert.Equal(43, (int)code.New("T.HasInto").DeepCopy().A);
        Assert.Equal("mine", (string)code.New("T.HasObject").DeepCopyObject());
        Assert.Equal(5, (int)code.New("T.NoConstructor", 5).DeepCopy().A);
    }

    [Fact]
    public void DeepCopyIntoIsOnlyGeneratedWhenItCanCopySomething()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class InitOnly { public List<string> Tags { get; init; } = []; }
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial record Positional(List<string> Tags);
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Mixed { public required string Name { get; set; } public List<string> Tags { get; init; } = []; }
            """);

        Assert.Null(code.Type("T.InitOnly").GetMethod("DeepCopyInto"));
        Assert.Null(code.Type("T.Positional").GetMethod("DeepCopyInto"));
        Assert.NotNull(code.Type("T.Mixed").GetMethod("DeepCopyInto"));

        dynamic original = code.New("T.InitOnly");
        original.Tags.Add("a");
        dynamic copy = original.DeepCopy();
        copy.Tags.Add("b");
        Assert.Single((List<string>)original.Tags);
    }

    // --- M6: collections ---

    [Theory]
    [InlineData("set")]
    [InlineData("init")]
    public void CollectionsKeepOrderComparerAndIsolation(string accessor)
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Bag
            {
                public Stack<Item>? Stack { get; set; }
                public Queue<Item>? Queue { get; set; }
                public LinkedList<Item>? Linked { get; set; }
                public Collection<Item>? Collection { get; set; }
                public ReadOnlyCollection<Item>? ReadOnly { get; set; }
                public ReadOnlyDictionary<string, Item>? ReadOnlyMap { get; set; }
                public Dictionary<string, Item>? Map { get; set; }
                public HashSet<string>? Names { get; set; }
                public SortedDictionary<string, Item>? SortedMap { get; set; }
                public SortedList<string, Item>? SortedList { get; set; }
                public SortedSet<string>? SortedNames { get; set; }
                public ConcurrentDictionary<string, Item>? Concurrent { get; set; }
                public ConcurrentStack<Item>? ConcurrentStack { get; set; }
                public ImmutableArray<Item> ImmutableArray { get; set; }
                public ImmutableList<Item>? ImmutableList { get; set; }
                public ImmutableDictionary<string, Item>? ImmutableMap { get; set; }
                public KeyValuePair<string, Item>? Pair { get; set; }
                public (string Name, Item Item) Tuple { get; set; }
            }
            public partial class Item { public int Value { get; set; } }
            """.Replace("get; set; }", $"get; {accessor}; }}").Replace($"int Value {{ get; {accessor}; }}", "int Value { get; set; }"));

        var bagType = code.Type("T.Bag");
        var itemType = code.Type("T.Item");
        object Item(int value)
        {
            dynamic item = Activator.CreateInstance(itemType)!;
            item.Value = value;
            return item;
        }

        dynamic bag = Activator.CreateInstance(bagType)!;
        void Set(string name, object value) => bagType.GetProperty(name)!.SetValue((object)bag, value);
        dynamic Make(Type definition, params object[] args) => Activator.CreateInstance(
            definition.MakeGenericType(definition.GetGenericArguments().Length == 1 ? [itemType] : [typeof(string), itemType]), args)!;

        dynamic stack = Make(typeof(Stack<>));
        stack.Push((dynamic)Item(1));
        stack.Push((dynamic)Item(2));
        Set("Stack", stack);
        dynamic queue = Make(typeof(Queue<>));
        queue.Enqueue((dynamic)Item(1));
        queue.Enqueue((dynamic)Item(2));
        Set("Queue", queue);
        dynamic list = Make(typeof(List<>));
        list.Add((dynamic)Item(1));
        Set("ReadOnly", Make(typeof(ReadOnlyCollection<>), (object)list));
        dynamic map = Make(typeof(Dictionary<,>), StringComparer.OrdinalIgnoreCase);
        map["Key"] = (dynamic)Item(1);
        Set("Map", map);
        Set("ReadOnlyMap", Make(typeof(ReadOnlyDictionary<,>), (object)map));
        Set("Names", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Name" });
        Set("SortedNames", new SortedSet<string>(StringComparer.OrdinalIgnoreCase) { "Name" });

        dynamic copy = bag.DeepCopy();
        Assert.Equal(2, (int)copy.Stack.Peek().Value);
        Assert.Equal(1, (int)copy.Queue.Peek().Value);
        Assert.True((bool)copy.Map.ContainsKey("KEY"));
        Assert.Contains("NAME", (HashSet<string>)copy.Names);
        Assert.Contains("NAME", (SortedSet<string>)copy.SortedNames);
        copy.Stack.Peek().Value = 9;
        copy.ReadOnly[0].Value = 9;
        copy.ReadOnlyMap["Key"].Value = 9;
        Assert.Equal(2, (int)stack.Peek().Value);
        Assert.Equal(1, (int)list[0].Value);
        Assert.Equal(1, (int)map["Key"].Value);
    }

    [Fact]
    public void UserDefinedCollectionTypesCopyTheirElements()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Holder { public Tree Tree { get; set; } = new(); public Names Names { get; } = new(); public Plain Plain { get; set; } = new(); }
            public partial class Tree : Dictionary<string, Tree> { }
            public partial class Names : List<string> { }
            public class Plain : List<string> { }
            """);

        dynamic holder = code.New("T.Holder");
        dynamic child = code.New("T.Tree");
        holder.Tree["child"] = child;
        holder.Names.Add("a");
        holder.Plain.Add("p");
        dynamic copy = holder.DeepCopy();
        copy.Tree["child"]["grandchild"] = code.New("T.Tree");
        Assert.Equal(0, (int)child.Count);
        Assert.Equal("a", (string)copy.Names[0]);
        Assert.Equal("p", (string)copy.Plain[0]);
    }

    // --- M7: serializer property names ---

    [Fact]
    public void UserTypeMayShareItsNameWithATransitiveKubernetesType()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T
            {
                public partial class Widget : CustomResource<WidgetSpec> { }
                public partial class WidgetSpec
                {
                    public k8s.Models.V1PodSpec? Pod { get; set; }
                    public Mine.V1Volume? Volume { get; set; }
                    public List<Mine.V1Volume> Volumes { get; set; } = [];
                }
            }
            namespace Mine { public partial class V1Volume { public string Custom { get; set; } = ""; } }
            """);

        dynamic widget = code.New("T.Widget");
        dynamic volume = code.New("Mine.V1Volume");
        volume.Custom = "c";
        widget.Spec.Volume = volume;
        widget.Spec.Pod = new V1PodSpec { Containers = [], Volumes = [new V1Volume { Name = "data" }] };
        dynamic copy = widget.DeepCopy();
        Assert.Equal("data", (string)copy.Spec.Pod.Volumes[0].Name);
        Assert.Equal("c", (string)copy.Spec.Volume.Custom);
        var json = KubeJsonSerializer.Serialize((object)widget, code.Type("T.Widget"));
        Assert.Contains("\"custom\":\"c\"", json);
        Assert.Contains("\"name\":\"data\"", json);
    }

    // --- L4 / L5 ---

    [Fact]
    public void KeywordIdentifiersAreEscaped()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T.@namespace.V1;
            public partial class Widget : CustomResource<@class> { }
            public partial class @class
            {
                public List<string> @event { get; set; } = [];
                public Box<@struct>? @object { get; set; }
                public @checked? @lock { get; set; }
            }
            public partial record @struct(List<string> @in);
            public partial class @checked { public required List<string> @params { get; set; } }
            public partial class Box<@out> { public @out? @ref { get; set; } }
            """);

        dynamic spec = Activator.CreateInstance(code.Type("T.namespace.V1.class"))!;
        spec.@event.Add("a");
        dynamic copy = spec.DeepCopy();
        copy.@event[0] = "b";
        Assert.Equal("a", (string)spec.@event[0]);
    }

    [Fact]
    public void MultiDimensionalArraysAreDeepCopiedEverywhere()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial record Grid(Cell[,] Cells) { public Cell[,,]? Cube { get; init; } }
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Holder { public Cell[,]? Init { get; init; } public Cell[,]? Set { get; set; } public List<Cell[,]>? Nested { get; set; } }
            public partial class Cell { public int Value { get; set; } }
            """);

        Array Cells(params int[] lengths)
        {
            var array = Array.CreateInstance(code.Type("T.Cell"), lengths);
            var last = lengths.Select(l => l - 1).ToArray();
            dynamic cell = code.New("T.Cell");
            cell.Value = 1;
            array.SetValue((object)cell, last);
            return array;
        }

        var cells = Cells(2, 3);
        dynamic grid = code.New("T.Grid", cells);
        dynamic copy = grid.DeepCopy();
        copy.Cells[1, 2].Value = 9;
        Assert.Equal(1, (int)((dynamic)cells.GetValue(1, 2)!).Value);
        Assert.Null(copy.Cells[0, 0]);

        dynamic holder = code.New("T.Holder");
        holder.Set = (dynamic)cells;
        Assert.NotSame(cells.GetValue(1, 2), ((Array)holder.DeepCopy().Set).GetValue(1, 2));
        holder.Set = (dynamic)Cells(1, 1);
        code.Type("T.Holder").GetProperty("Init")!.SetValue((object)holder, Array.CreateInstance(code.Type("T.Cell"), 0, 3));
        Assert.Empty((Array)holder.DeepCopy().Init);
    }

    [Fact]
    public void JsonIgnoreConditionsOtherThanAlwaysKeepTheProperty()
    {
        Assert.Contains("multi-dimensional", Rejects("""
            namespace T;
            public partial class Widget : CustomResource
            {
                [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int[,]? Grid { get; set; }
            }
            """));

        Assert.NotEmpty(GeneratedCode.Generate(Usings + """
            namespace T;
            public partial class Widget : CustomResource
            {
                [JsonIgnore(Condition = JsonIgnoreCondition.Always)] public int[,]? Grid { get; set; }
            }
            """));
    }

    [Fact]
    public void ReadOnlyCollectionInterfacesAreCopied()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Holder
            {
                public IReadOnlyList<string>? List { get; set; }
                public IReadOnlyDictionary<string, List<int>>? Map { get; set; }
                public IReadOnlySet<string>? Set { get; set; }
            }
            """);
        dynamic holder = code.New("T.Holder");
        var values = new List<int> { 1 };
        code.Type("T.Holder").GetProperty("Map")!.SetValue(
            (object)holder, new ReadOnlyDictionary<string, List<int>>(new Dictionary<string, List<int>> { ["k"] = values }));
        var copy = (IReadOnlyDictionary<string, List<int>>)code.Type("T.Holder").GetProperty("Map")!.GetValue((object)holder.DeepCopy())!;
        copy["k"][0] = 2;
        Assert.Equal(1, values[0]);
    }

    // --- Cross-model re-check regressions ---

    private static byte[] CompileExternalLibrary(string assemblyName, string source)
    {
        using var stream = new MemoryStream();
        var result = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            assemblyName,
            [
                ControllerTools.Loader.CSharpSourceLoader.GetImplicitGlobalUsingsSyntaxTree(),
                Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source)
            ],
            ControllerTools.Loader.CSharpSourceLoader.GetDefaultReferences(),
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary))
            .Emit(stream);
        Assert.True(result.Success, string.Join('\n', result.Diagnostics));
        return stream.ToArray();
    }

    [Fact]
    public void EndlesslyExpandingContainingGenericTypeIsRejectedInsteadOfStackOverflowing()
    {
        Assert.Contains("without end", Rejects("""
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec { public Outer<int>.Node? Root { get; set; } }
            public partial class Outer<T>
            {
                public partial class Node
                {
                    public Outer<List<T>>.Node? Next { get; set; }
                }
            }
            """));

        // Short type name (< 80 chars) also formats cleanly without ArgumentOutOfRangeException
        Assert.Contains("without end", Rejects("""
            namespace T;
            public partial class W : CustomResource<S> { }
            public partial class S { public A<int>? N { get; set; } }
            public partial class A<T> { public A<A<T>>? X { get; set; } }
            """));
    }

    [Fact]
    public void ReferencedAssemblyWithUnsupportedStjGraphIsRejected()
    {
        var extBytes = CompileExternalLibrary("ExtBad", """
            namespace Ext;
            public class BadDto
            {
                public int[,] Grid { get; set; } = new int[1, 1];
            }
            """);
        var extRef = Microsoft.CodeAnalysis.MetadataReference.CreateFromImage(extBytes);

        var message = Assert.Throws<InvalidOperationException>(() => GeneratedCode.Generate(Usings + """
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec { public Ext.BadDto? Dto { get; set; } }
            """, [extRef])).Message;
        Assert.Contains("Widget.Spec.Dto.Grid", message);
        Assert.Contains("multi-dimensional", message);
    }

    [Fact]
    public void TransitiveExternalTypesWithCollidingNamesCompileCleanlyWithStj()
    {
        var pkgA = CompileExternalLibrary("PkgA", """
            namespace PkgA;
            public class BranchA { public SharedLeaf? Leaf { get; set; } }
            public class SharedLeaf { public string FromA { get; set; } = ""; }
            """);
        var pkgB = CompileExternalLibrary("PkgB", """
            namespace PkgB;
            public class BranchB { public SharedLeaf? Leaf { get; set; } }
            public class SharedLeaf { public int FromB { get; set; } }
            """);

        using var code = GeneratedCode.Build(
            Usings + """
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec
            {
                public PkgA.BranchA? A { get; set; }
                public PkgB.BranchB? B { get; set; }
            }
            """,
            extraReferences:
            [
                Microsoft.CodeAnalysis.MetadataReference.CreateFromImage(pkgA),
                Microsoft.CodeAnalysis.MetadataReference.CreateFromImage(pkgB)
            ],
            runtimeAssemblies: [pkgA, pkgB]);

        dynamic widget = code.New("T.Widget");
        var json = KubeJsonSerializer.Serialize((object)widget, code.Type("T.Widget"));
        Assert.NotEmpty(json);
    }

    [Fact]
    public void MemoryAndArraySegmentBuffersAreDeepCopiedWithoutSharingBackingArray()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class BufferHolder
            {
                public Memory<byte> Mem { get; set; }
                public ReadOnlyMemory<byte> RoMem { get; set; }
                public ArraySegment<byte> Seg { get; set; }
                public ArraySegment<byte> DefaultSeg { get; set; }
                public Memory<Item> ItemMem { get; set; }
                public Box<Memory<byte>>? BoxedMem { get; set; }
            }
            public partial class Box<T> { public T Value { get; set; } = default!; }
            public partial class Item { public int Value { get; set; } }
            """);

        var rawMem = new byte[] { 1, 2, 3 };
        var rawRo = new byte[] { 4, 5, 6 };
        var rawSeg = new byte[] { 10, 20, 30, 40 };
        var rawBoxed = new byte[] { 7, 8 };

        dynamic holder = code.New("T.BufferHolder");
        holder.Mem = new Memory<byte>(rawMem);
        holder.RoMem = new ReadOnlyMemory<byte>(rawRo);
        holder.Seg = new ArraySegment<byte>(rawSeg, 1, 2);
        dynamic box = Activator.CreateInstance(code.Type("T.Box`1").MakeGenericType(typeof(Memory<byte>)))!;
        box.Value = new Memory<byte>(rawBoxed);
        holder.BoxedMem = box;

        var items = Array.CreateInstance(code.Type("T.Item"), 1);
        dynamic item = code.New("T.Item");
        item.Value = 42;
        items.SetValue((object)item, 0);
        var memCtor = typeof(Memory<>).MakeGenericType(code.Type("T.Item")).GetConstructor([items.GetType()])!;
        code.Type("T.BufferHolder").GetProperty("ItemMem")!.SetValue((object)holder, memCtor.Invoke([items]));

        dynamic copy = holder.DeepCopy();
        rawMem[0] = 99;
        rawRo[0] = 99;
        rawSeg[1] = 99;
        rawBoxed[0] = 99;
        item.Value = 999;

        Assert.Equal((byte)1, ((Memory<byte>)copy.Mem).Span[0]);
        Assert.Equal((byte)4, ((ReadOnlyMemory<byte>)copy.RoMem).Span[0]);
        Assert.Equal([20, 30], ((ArraySegment<byte>)copy.Seg).ToArray());
        Assert.Null(((ArraySegment<byte>)copy.DefaultSeg).Array);
        Assert.Equal((byte)7, ((Memory<byte>)copy.BoxedMem.Value).Span[0]);

        var copiedItemMem = code.Type("T.BufferHolder").GetProperty("ItemMem")!.GetValue((object)copy)!;
        var copiedItems = (Array)copiedItemMem.GetType().GetMethod("ToArray")!.Invoke(copiedItemMem, null)!;
        Assert.Equal(42, (int)((dynamic)copiedItems.GetValue(0)!).Value);
    }

    [Theory]
    [InlineData("public partial class C { public int[] Data { get; } = [1, 2]; }")]
    [InlineData("public partial class C { public ReadOnlyCollection<string> Data { get; } = new([\"a\"]); }")]
    [InlineData("public partial class C { public Memory<byte> Data { get; } }")]
    [InlineData("public partial class C { public C() { } public C(string id) => Id = id; public string Id { get; } = \"\"; }")]
    [InlineData("public partial record R { public int[] Data { get; } = [1, 2]; }")]
    [InlineData("public partial record R(string Name) { public int[] Data { get; } = [1, 2]; }")]
    [InlineData("public partial record R { public ReadOnlyCollection<string> Data { get; } = new([\"a\"]); }")]
    [InlineData("public partial struct S { public S() { } public int[] Data { get; } = [1, 2]; }")]
    public void GetterOnlyUnpopulatableMembersAreRejectedInsteadOfLosingOrAliasingState(string declaration)
    {
        var message = Rejects($"""
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            {declaration}
            """);
        Assert.Contains("no setter", message);
    }

    [Fact]
    public void DirectBaseDeepCopyCallDoesNotSliceDerivedInstances()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec { public Shape? S { get; set; } }
            public partial class Shape { public string Name { get; set; } = ""; }
            public partial class Circle : Shape { public List<int> Radii { get; set; } = []; }
            public class Square : Shape { public List<int> Sides { get; set; } = []; }
            """);

        var shapeDeepCopy = code.Type("T.Shape").GetMethod("DeepCopy", Type.EmptyTypes)!;

        dynamic circle = code.New("T.Circle");
        circle.Name = "c";
        circle.Radii.Add(5);
        dynamic copiedCircle = shapeDeepCopy.Invoke((object)circle, null)!;
        Assert.Equal("Circle", ((object)copiedCircle).GetType().Name);
        copiedCircle.Radii[0] = 99;
        Assert.Equal(5, (int)circle.Radii[0]);

        dynamic square = code.New("T.Square");
        square.Name = "sq";
        square.Sides.Add(7);
        dynamic copiedSquare = shapeDeepCopy.Invoke((object)square, null)!;
        Assert.Equal("Square", ((object)copiedSquare).GetType().Name);
        copiedSquare.Sides[0] = 99;
        Assert.Equal(7, (int)square.Sides[0]);
    }

    [Fact]
    public void HandWrittenRefOverloadDoesNotSuppressByValueDeepCopyIntoAndInvalidSignaturesAreRejected()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class WithRefOverload
            {
                public List<string> Tags { get; set; } = [];
                public void DeepCopyInto(ref WithRefOverload target) => target = this;
            }
            """);

        dynamic item = code.New("T.WithRefOverload");
        item.Tags.Add("one");
        dynamic copy = item.DeepCopy();
        copy.Tags[0] = "two";
        Assert.Equal("one", (string)item.Tags[0]);

        Assert.Contains("incompatible signature or accessibility", Rejects("""
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Bad1 { private Bad1 DeepCopy() => this; }
            """));
        Assert.Contains("incompatible signature or accessibility", Rejects("""
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Bad2 { public void DeepCopy() { } }
            """));
        Assert.Contains("incompatible signature or accessibility", Rejects("""
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Bad3 { private void DeepCopyInto(Bad3 target) { } }
            """));
        Assert.Contains("incompatible signature or accessibility", Rejects("""
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Bad4 { public int DeepCopyObject() => 0; }
            """));
        Assert.Contains("incompatible signature or accessibility", Rejects("""
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class BadStatic { public static BadStatic DeepCopy() => new(); }
            """));
    }

    [Fact]
    public void SelfReferentialExternalMetadataStructDoesNotStackOverflow()
    {
        var ext = CompileExternalLibrary("SelfStructLib", """
            namespace Ext;
            public readonly struct RecursiveStruct
            {
                public int Value { get; init; }
                public RecursiveStruct Self => this;
            }
            """);
        using var code = GeneratedCode.Build(
            Usings + """
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec { public Ext.RecursiveStruct Item { get; set; } }
            """,
            extraReferences: [Microsoft.CodeAnalysis.MetadataReference.CreateFromImage(ext)],
            runtimeAssemblies: [ext]);

        dynamic widget = code.New("T.Widget");
        dynamic copy = widget.DeepCopy();
        Assert.NotNull((object)copy);

        // Generic external struct with expanding mutable property signature `struct S<T> { public S<T[]> Next => default; }`
        // terminates cleanly with a controlled diagnostic instead of StackOverflowException.
        var genericExt = CompileExternalLibrary("ExpandingStructLib", """
            namespace Ext;
            public readonly struct ExpandingStruct<T>
            {
                public int Value { get; init; }
                public ExpandingStruct<T[]> Next => default;
            }
            public readonly struct ImmutableExpanding<T>
            {
                public int Value { get; init; }
                public ImmutableExpanding<(T, int)> Next => default;
            }
            public static class ExternalOuter<T>
            {
                public struct Entry
                {
                    public T? Payload { get; set; }
                }
            }
            """);
        var genericRef = Microsoft.CodeAnalysis.MetadataReference.CreateFromImage(genericExt);
        Assert.Contains("System.Text.Json", Assert.Throws<InvalidOperationException>(() => GeneratedCode.Generate(Usings + """
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class NonRootStructHolder
            {
                public Ext.ExpandingStruct<int> Item { get; set; }
            }
            """, [genericRef])).Message);

        using var immutableExpandingCode = GeneratedCode.Build(
            Usings + """
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class ImmutableExpandingHolder
            {
                public Ext.ImmutableExpanding<int> Item { get; set; }
                public Ext.ExternalOuter<List<string>>.Entry Nested { get; set; }
            }
            """,
            extraReferences: [genericRef],
            runtimeAssemblies: [genericExt]);
        dynamic nonRoot = immutableExpandingCode.New("T.ImmutableExpandingHolder");
        var listPayload = new List<string> { "orig" };
        var nestedProp = immutableExpandingCode.Type("T.ImmutableExpandingHolder").GetProperty("Nested")!;
        var entryType = nestedProp.PropertyType;
        var entry = Activator.CreateInstance(entryType)!;
        entryType.GetProperty("Payload")!.SetValue(entry, listPayload);
        nestedProp.SetValue((object)nonRoot, entry);
        dynamic copiedNonRoot = nonRoot.DeepCopy();
        listPayload[0] = "mutated";
        var copiedEntry = nestedProp.GetValue((object)copiedNonRoot)!;
        var copiedPayload = (List<string>)entryType.GetProperty("Payload")!.GetValue(copiedEntry)!;
        Assert.Equal("orig", copiedPayload[0]);
    }

    [Fact]
    public void NonConstantGetterOnlyInitializerIsRejectedWhileConstantIsAllowed()
    {
        Assert.Contains("no setter", Rejects("""
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class WithGuid
            {
                public System.Guid Id { get; } = System.Guid.NewGuid();
            }
            """));

        Assert.Contains("no setter", Rejects("""
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class WithBackedGuid
            {
                private readonly System.Guid _id = System.Guid.NewGuid();
                public System.Guid Id => _id;
            }
            """));

        Assert.Contains("no setter", Rejects("""
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class WithForgivenBackedGuid
            {
                private readonly string? _id = System.Guid.NewGuid().ToString();
                public string Id => _id!;
            }
            """));

        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class WithConst
            {
                private readonly List<string> _backedItems = new();
                public string ApiTag { get; } = "fixed-v1";
                public List<string> Items { get; } = [];
                public List<string> BackedItems => _backedItems;
            }
            """);
        dynamic c = code.New("T.WithConst");
        c.Items.Add("x");
        c.BackedItems.Add("y");
        dynamic copy = c.DeepCopy();
        c.BackedItems[0] = "mutated";
        Assert.Equal("fixed-v1", (string)copy.ApiTag);
        Assert.Equal(["x"], (List<string>)copy.Items);
        Assert.Equal(["y"], (List<string>)copy.BackedItems);
    }

    [Fact]
    public void GetterOnlyDictionaryDeepCopiesMutableKeys()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class MutableKey
            {
                public string Name { get; set; } = "";
                public override int GetHashCode() => 1;
                public override bool Equals(object? obj) => obj is MutableKey other && ReferenceEquals(this, other);
            }

            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class DictHolder
            {
                public Dictionary<MutableKey, int> ByKey { get; } = new();
            }
            """);

        Assert.DoesNotContain(
            code.Assembly.GetReferencedAssemblies(),
            a => string.Equals(a.Name, "Microsoft.CSharp", StringComparison.OrdinalIgnoreCase));

        dynamic holder = code.New("T.DictHolder");
        dynamic key = code.New("T.MutableKey");
        key.Name = "orig";
        holder.ByKey.Add(key, 7);

        dynamic copy = holder.DeepCopy();
        key.Name = "mutated";

        var copiedKeys = ((System.Collections.IDictionary)copy.ByKey).Keys.Cast<dynamic>().ToList();
        Assert.Single(copiedKeys);
        Assert.Equal("orig", (string)copiedKeys[0].Name);
    }

    [Fact]
    public void ReferencedCollectionSubclassesAreValidatedAndDisambiguated()
    {
        var badLib = CompileExternalLibrary("BadListLib", """
            namespace Ext;
            public class BadDto { public int[,] Grid { get; set; } = new int[1, 1]; }
            public class BadList : List<BadDto> { }
            """);
        var badRef = Microsoft.CodeAnalysis.MetadataReference.CreateFromImage(badLib);
        var msg = Assert.Throws<InvalidOperationException>(() => GeneratedCode.Generate(Usings + """
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec { public Ext.BadList? Items { get; set; } }
            """, [badRef])).Message;
        Assert.Contains("Grid", msg);
        Assert.Contains("multi-dimensional", msg);

        // Duplicate [JsonExtensionData] on a non-root JSON fallback DTO is also rejected
        var dupExtMsg = Rejects("""
            namespace T;
            public class BadFallbackDto
            {
                [JsonExtensionData] public JsonObject? Extra1 { get; set; }
                [JsonExtensionData] public JsonObject? Extra2 { get; set; }
            }
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Holder { public BadFallbackDto? Dto { get; set; } }
            """);
        Assert.Contains("BadFallbackDto", dupExtMsg);

        // Custom collection subclass without a parameterless constructor is rejected for JSON deserialization
        var noCtorCol = CompileExternalLibrary("NoCtorListLib", """
            namespace Ext;
            public class SizedNames : List<string>
            {
                public SizedNames(int capacity) : base(capacity) { }
            }
            """);
        var noCtorRef = Microsoft.CodeAnalysis.MetadataReference.CreateFromImage(noCtorCol);
        Assert.Contains("parameterless constructor", Assert.Throws<InvalidOperationException>(() => GeneratedCode.Generate(Usings + """
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec { public Ext.SizedNames? Names { get; set; } }
            """, [noCtorRef])).Message);
        Assert.Contains("SizedNames", Assert.Throws<InvalidOperationException>(() => GeneratedCode.Generate(Usings + """
            namespace T;
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class Holder { public Ext.SizedNames? Names { get; set; } }
            """, [noCtorRef])).Message);

        // Non-public [JsonConstructor] (private or internal) on a custom collection cannot be used by STJ's collection converter
        Assert.Contains("public parameterless constructor", Rejects("""
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec { public SecretList? Names { get; set; } }
            public class SecretList : List<string>
            {
                [JsonConstructor]
                internal SecretList() { }
                public SecretList(int capacity) : base(capacity) { }
            }
            """));
    }

    // --- Wave 2 Parity: Private Struct/Record Fields, 3-Level CS0506, C# 12 Collection Expressions, Wave 1 Helpers & Polymorphism ---

    [Fact]
    public void PrivateMutableFieldsOnPartialStructAndPartialRecordAreDeepCopied()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            [KubebuilderObject(GenerateDeepCopy = true)]
            public partial struct BagStruct
            {
                private List<string>? _tags;
                private int[]? _scores;
                public int Version { get; set; }

                public void Init(string tag, int score)
                {
                    _tags = [tag];
                    _scores = [score];
                }

                public void Mutate(string tag, int score)
                {
                    _tags![0] = tag;
                    _scores![0] = score;
                }

                public string FirstTag => _tags![0];
                public int FirstScore => _scores![0];
            }

            [KubebuilderObject(GenerateDeepCopy = true)]
            public partial record BagRecord(string Title)
            {
                private List<string> _secrets = [];
                private byte[] _buffer = [1, 2, 3];

                public void AddSecret(string s) => _secrets.Add(s);
                public void MutateSecret(int idx, string s, byte b)
                {
                    _secrets[idx] = s;
                    _buffer[0] = b;
                }

                public string GetSecret(int idx) => _secrets[idx];
                public byte FirstByte => _buffer[0];
            }
            """);

        dynamic bagStruct = code.New("T.BagStruct");
        bagStruct.Version = 1;
        bagStruct.Init("orig-tag", 10);
        dynamic structCopy = bagStruct.DeepCopy();
        bagStruct.Mutate("mutated-tag", 99);
        Assert.Equal("orig-tag", (string)structCopy.FirstTag);
        Assert.Equal(10, (int)structCopy.FirstScore);

        dynamic bagRecord = code.New("T.BagRecord", "my-bag");
        bagRecord.AddSecret("top-secret");
        dynamic recordCopy = bagRecord.DeepCopy();
        bagRecord.MutateSecret(0, "leaked", (byte)255);
        Assert.Equal("my-bag", (string)recordCopy.Title);
        Assert.Equal("top-secret", (string)recordCopy.GetSecret(0));
        Assert.Equal((byte)1, (byte)recordCopy.FirstByte);
    }

    [Fact]
    public void ThreeLevelInheritanceHidingNonVirtualDeepCopyObjectCompilesWithoutCs0506()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            public class LegacyBase
            {
                public string BaseName { get; set; } = "";
                public object DeepCopyObject() => MemberwiseClone();
            }

            [KubebuilderObject(GenerateDeepCopy = true)]
            public partial class MiddleNode : LegacyBase
            {
                public List<string> MidTags { get; set; } = [];
            }

            [KubebuilderObject(GenerateDeepCopy = true)]
            public partial class LeafNode : MiddleNode
            {
                public List<int> LeafCounts { get; set; } = [];
            }

            [KubebuilderObject(GenerateDeepCopy = true)]
            public sealed partial class SealedMiddleNode : LegacyBase
            {
                public List<string> SealedTags { get; set; } = [];
            }
            """);

        Assert.Contains("public virtual new object DeepCopyObject()", code.Content);
        Assert.Contains("public override object DeepCopyObject()", code.Content);
        Assert.Contains("public new object DeepCopyObject()", code.Content);

        dynamic leaf = code.New("T.LeafNode");
        leaf.BaseName = "root";
        leaf.MidTags.Add("mid");
        leaf.LeafCounts.Add(42);

        // Polymorphic dispatch through MiddleNode variable must invoke LeafNode.DeepCopyObject() without slicing!
        var midCopyMethod = code.Type("T.MiddleNode").GetMethod("DeepCopy")!;
        dynamic copyViaBase = midCopyMethod.Invoke((object)leaf, null)!;
        Assert.Equal("LeafNode", ((object)copyViaBase).GetType().Name);
        leaf.MidTags[0] = "changed";
        leaf.LeafCounts[0] = 999;
        Assert.Equal("mid", (string)copyViaBase.MidTags[0]);
        Assert.Equal(42, (int)copyViaBase.LeafCounts[0]);
    }

    [Fact]
    public void CollectionExpressionsAndArraysBehindGenericInterfacePropertiesDeepCopyCleanly()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }

            public partial class WidgetSpec
            {
                public Box<IReadOnlyList<Item>>? SingleExprBox { get; set; }
                public Box<IReadOnlyList<Item>>? MultiExprBox { get; set; }
                public Box<IEnumerable<Item>>? ArrayBox { get; set; }
                public Box<IList<string>>? StringArrayBox { get; set; }
                public IReadOnlyList<Item>? DirectSingleExpr { get; set; }
            }

            public partial class Box<T>
            {
                public T? Value { get; set; }
            }

            public partial class Item
            {
                public string Name { get; set; } = "";
            }

            public static class Factory
            {
                public static Widget CreateSample()
                {
                    var a = new Item { Name = "alpha" };
                    var b = new Item { Name = "beta" };
                    var c = new Item { Name = "gamma" };
                    var d = new Item { Name = "delta" };
                    var e = new Item { Name = "epsilon" };
                    return new Widget
                    {
                        // [a] compiles to <>z__ReadOnlySingleElementList<Item>; [b, c] compiles to <>z__ReadOnlyArray<Item>
                        Spec = new WidgetSpec
                        {
                            SingleExprBox = new Box<IReadOnlyList<Item>> { Value = [a] },
                            MultiExprBox = new Box<IReadOnlyList<Item>> { Value = [b, c] },
                            ArrayBox = new Box<IEnumerable<Item>> { Value = new[] { d } },
                            StringArrayBox = new Box<IList<string>> { Value = new[] { "s1", "s2" } },
                            DirectSingleExpr = [e]
                        }
                    };
                }
            }
            """);

        // Concrete array type Item[] is registered alongside List<Item> in JsonSerializerContext (even without Box<...>)
        Assert.Contains("typeof(global::T.Item[])", code.Content);
        Assert.Contains("typeof(global::System.Collections.Generic.List<global::T.Item>)", code.Content);

        var directOnlyCode = GeneratedCode.Generate(Usings + """
            namespace T;
            public partial class DirectWidget : CustomResource<DirectSpec> { }
            public partial class DirectSpec { public IReadOnlyList<DirectItem>? Items { get; set; } }
            public partial class DirectItem { public string Name { get; set; } = ""; }
            """);
        Assert.Contains("typeof(global::T.DirectItem[])", directOnlyCode);
        Assert.Contains("typeof(global::System.Collections.Generic.List<global::T.DirectItem>)", directOnlyCode);

        var create = code.Type("T.Factory").GetMethod("CreateSample")!;
        dynamic original = create.Invoke(null, null)!;
        dynamic copy = original.DeepCopy();

        // Mutate every original Item to prove deep isolation across all compiler-private collection expression wrappers
        ((System.Collections.IEnumerable)original.Spec.SingleExprBox.Value).Cast<dynamic>().Single().Name = "MUTATED";
        ((System.Collections.IEnumerable)original.Spec.MultiExprBox.Value).Cast<dynamic>().First().Name = "MUTATED";
        ((System.Collections.IEnumerable)original.Spec.ArrayBox.Value).Cast<dynamic>().Single().Name = "MUTATED";
        ((System.Collections.IEnumerable)original.Spec.DirectSingleExpr).Cast<dynamic>().Single().Name = "MUTATED";

        Assert.Equal("alpha", (string)((System.Collections.IEnumerable)copy.Spec.SingleExprBox.Value).Cast<dynamic>().Single().Name);
        Assert.Equal("beta", (string)((System.Collections.IEnumerable)copy.Spec.MultiExprBox.Value).Cast<dynamic>().First().Name);
        Assert.Equal("gamma", (string)((System.Collections.IEnumerable)copy.Spec.MultiExprBox.Value).Cast<dynamic>().Last().Name);
        Assert.Equal("delta", (string)((System.Collections.IEnumerable)copy.Spec.ArrayBox.Value).Cast<dynamic>().Single().Name);
        Assert.Equal("epsilon", (string)((System.Collections.IEnumerable)copy.Spec.DirectSingleExpr).Cast<dynamic>().Single().Name);
        Assert.Equal(2, ((System.Collections.ICollection)copy.Spec.StringArrayBox.Value).Count);
    }

    [Fact]
    public void Wave1KubeDeepCopyHelpersAndMetadataGenerationModeEmitAndExecute()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            public partial class Workload : CustomResource<WorkloadSpec> { }

            public partial class WorkloadSpec
            {
                public V1LabelSelector? Selector { get; set; }
                public V1LabelSelectorRequirement? Requirement { get; set; }
                public V1LocalObjectReference? LocalRef { get; set; }
                public V1ObjectReference? ObjRef { get; set; }
                public V1TypedLocalObjectReference? TypedLocalRef { get; set; }
                public V1TypedObjectReference? TypedObjRef { get; set; }
                public V1ResourceRequirements? Resources { get; set; }
                public Corev1ResourceClaim? Claim { get; set; }
                public V1EnvVar? Env { get; set; }
                public V1EnvVarSource? EnvSource { get; set; }
                public V1ObjectFieldSelector? FieldSel { get; set; }
                public V1ResourceFieldSelector? ResFieldSel { get; set; }
                public V1ConfigMapKeySelector? CmKeySel { get; set; }
                public V1SecretKeySelector? SecretKeySel { get; set; }
                public V1FileKeySelector? FileKeySel { get; set; }
            }
            """);

        Assert.Contains("GenerationMode = global::System.Text.Json.Serialization.JsonSourceGenerationMode.Metadata", code.Content);
        foreach (var prop in new[]
                 {
                     "Selector", "Requirement", "LocalRef", "ObjRef", "TypedLocalRef", "TypedObjRef",
                     "Resources", "Claim", "Env", "EnvSource", "FieldSel", "ResFieldSel",
                     "CmKeySel", "SecretKeySel", "FileKeySel"
                 })
        {
            Assert.Contains($"global::KubeMachinery.Meta.KubeDeepCopyHelper.DeepCopy(this.{prop})", code.Content);
        }

        Assert.DoesNotContain("KubeJsonSerializer.Deserialize<global::k8s.Models.", code.Content);

        dynamic workload = code.New("T.Workload");
        workload.Spec.Selector = new V1LabelSelector { MatchLabels = new Dictionary<string, string> { ["app"] = "demo" } };
        workload.Spec.Resources = new V1ResourceRequirements { Limits = new Dictionary<string, ResourceQuantity> { ["cpu"] = new("500m") } };
        workload.Spec.Env = new V1EnvVar { Name = "MODE", ValueFrom = new V1EnvVarSource { SecretKeyRef = new V1SecretKeySelector { Name = "sec", Key = "k" } } };

        dynamic copy = workload.DeepCopy();
        workload.Spec.Selector.MatchLabels["app"] = "changed";
        workload.Spec.Env.ValueFrom.SecretKeyRef.Name = "changed";
        Assert.Equal("demo", (string)copy.Spec.Selector.MatchLabels["app"]);
        Assert.Equal("sec", (string)copy.Spec.Env.ValueFrom.SecretKeyRef.Name);

        var json = KubeJsonSerializer.Serialize((object)copy, code.Type("T.Workload"));
        Assert.Contains("\"demo\"", json);
    }

    [Fact]
    public void JsonMetadataEnforcesPolymorphicContractsDictionaryKeysAndFiltersUnsupportedInterfaces()
    {
        // 1. Root types referencing unannotated interface, abstract class, empty [JsonPolymorphic], or non-string/non-enum map keys fail fast
        Assert.Contains("interface", Rejects("""
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec { public IPlugin? Plugin { get; set; } }
            public interface IPlugin { string Name { get; set; } }
            """));
        Assert.Contains("abstract", Rejects("""
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec { public BasePlugin? Plugin { get; set; } }
            public abstract class BasePlugin { public string Name { get; set; } = ""; }
            """));
        Assert.Contains("JsonDerivedType", Rejects("""
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec { public IEmptyPoly? Plugin { get; set; } }
            [JsonPolymorphic] public interface IEmptyPoly { string Name { get; set; } }
            """));
        Assert.Contains("dictionary key type 'int'", Rejects("""
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec { public Dictionary<int, string>? Map { get; set; } }
            """));

        // Non-root types with unannotated interfaces or abstract bases are also rejected in mode=full.
        Assert.Contains("interface", Rejects("""
            namespace T;
            public interface IPlainUnannotated { string PlainName { get; } }
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class NonRootWithBadInterface { public IPlainUnannotated? Holder { get; set; } }
            """));
        Assert.Contains("interface", Rejects("""
            namespace T;
            public interface ICustomUserList : IList<string> { }
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class NonRootWithCustomList { public ICustomUserList? CustomList { get; set; } }
            """));
        Assert.Contains("abstract", Rejects("""
            namespace T;
            public abstract class PlainAbstractBase { public string BaseId { get; set; } = ""; }
            [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
            public partial class NonRootWithAbstract { public PlainAbstractBase? AbstractHolder { get; set; } }
            """));

        // 2. [JsonPolymorphic] + [JsonDerivedType] on root CRD compiles, deep-copies, and round-trips JSON!
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            public partial class Zoo : CustomResource<ZooSpec> { }
            public partial class ZooSpec
            {
                public IPet? Favorite { get; set; }
                public List<AnimalBase> Animals { get; set; } = [];
            }

            [JsonPolymorphic(TypeDiscriminatorPropertyName = "$kind")]
            [JsonDerivedType(typeof(Cat), "cat")]
            public interface IPet
            {
                string Nickname { get; set; }
            }

            public partial class Cat : IPet
            {
                public string Nickname { get; set; } = "";
                public List<string> Toys { get; set; } = [];
            }

            [JsonPolymorphic(TypeDiscriminatorPropertyName = "$species")]
            [JsonDerivedType(typeof(Parrot), "parrot")]
            public abstract partial class AnimalBase
            {
                public string Habitat { get; set; } = "";
            }

            public partial class Parrot : AnimalBase
            {
                public List<string> Words { get; set; } = [];
            }
            """);

        Assert.Contains("typeof(global::T.IPet)", code.Content);
        Assert.Contains("typeof(global::T.AnimalBase)", code.Content);

        dynamic zoo = code.New("T.Zoo");
        dynamic cat = code.New("T.Cat");
        cat.Nickname = "Mittens";
        cat.Toys.Add("yarn");
        dynamic parrot = code.New("T.Parrot");
        parrot.Habitat = "tropics";
        parrot.Words.Add("hello");
        zoo.Spec.Favorite = cat;
        zoo.Spec.Animals.Add(parrot);

        dynamic copy = zoo.DeepCopy();
        cat.Toys[0] = "changed";
        parrot.Words[0] = "changed";
        Assert.Equal("yarn", (string)((dynamic)copy.Spec.Favorite).Toys[0]);
        Assert.Equal("hello", (string)((dynamic)copy.Spec.Animals[0]).Words[0]);

        var json = KubeJsonSerializer.Serialize((object)copy, code.Type("T.Zoo"));
        dynamic roundTripped = KubeJsonSerializer.Deserialize(json, code.Type("T.Zoo"))!;
        Assert.Equal("Mittens", (string)roundTripped.Spec.Favorite.Nickname);
        Assert.Equal("hello", (string)((dynamic)roundTripped.Spec.Animals[0]).Words[0]);
    }

    [Fact]
    public void PrivateAutoPropertiesOnPartialRecordAndPartialStructAreDeepCopied()
    {
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            [KubebuilderObject(GenerateDeepCopy = true)]
            public partial record SecretRecord(string Label)
            {
                private List<string> PrivateAutoTags { get; set; } = [];
                private Dictionary<string, int> PrivateAutoScores { get; init; } = new();

                public void Seed(string tag, string key, int score)
                {
                    PrivateAutoTags.Add(tag);
                    PrivateAutoScores[key] = score;
                }

                public void Mutate(string tag, string key, int score)
                {
                    PrivateAutoTags[0] = tag;
                    PrivateAutoScores[key] = score;
                }

                public string FirstTag => PrivateAutoTags[0];
                public int GetScore(string key) => PrivateAutoScores[key];
            }

            [KubebuilderObject(GenerateDeepCopy = true)]
            public partial struct SecretStruct
            {
                private List<string>? PrivateAutoList { get; set; }
                private int[]? PrivateAutoNumbers { get; init; }

                public static SecretStruct Create(string item, int number) => new()
                {
                    PrivateAutoList = [item],
                    PrivateAutoNumbers = [number]
                };

                public void Mutate(string item, int number)
                {
                    PrivateAutoList![0] = item;
                    PrivateAutoNumbers![0] = number;
                }

                public string FirstItem => PrivateAutoList![0];
                public int FirstNumber => PrivateAutoNumbers![0];
            }
            """);

        dynamic rec = code.New("T.SecretRecord", "rec-1");
        rec.Seed("alpha", "k", 10);
        dynamic recCopy = rec.DeepCopy();
        rec.Mutate("mutated", "k", 99);
        Assert.Equal("alpha", (string)recCopy.FirstTag);
        Assert.Equal(10, (int)recCopy.GetScore("k"));

        var createStruct = code.Type("T.SecretStruct").GetMethod("Create")!;
        dynamic st = createStruct.Invoke(null, ["orig", 42])!;
        dynamic stCopy = st.DeepCopy();
        st.Mutate("changed", 999);
        Assert.Equal("orig", (string)stCopy.FirstItem);
        Assert.Equal(42, (int)stCopy.FirstNumber);
    }

    [Fact]
    public void CrossDirectoryGenericBoxAndListPreserveJsonIgnoreStateOnElements()
    {
        const string boxSource = """
            using KubeMachinery.Annotations;

            namespace Common;

            [KubebuilderObject(GenerateDeepCopy = true)]
            public partial class Box<T>
            {
                public T? Value { get; set; }
            }
            """;

        const string apiSource = """
            using System.Collections.Generic;
            using System.Text.Json.Serialization;
            using Common;
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;

            namespace App.Api.V1;

            public partial class Workload : CustomResource<WorkloadSpec> { }

            public partial class WorkloadSpec
            {
                public Box<IReadOnlyList<Item>>? ReadOnlyBox { get; set; }
                public Box<List<Item>>? ListBox { get; set; }
                public Box<Dictionary<string, Item>>? MapBox { get; set; }
            }

            public partial class Item
            {
                public string Name { get; set; } = "";

                [JsonIgnore]
                public string TransientToken { get; set; } = "";
            }

            public static class WorkloadFactory
            {
                public static Workload Create() => new()
                {
                    Spec = new WorkloadSpec
                    {
                        ReadOnlyBox = new Box<IReadOnlyList<Item>>
                        {
                            Value = [new Item { Name = "ro", TransientToken = "tok-ro" }]
                        },
                        ListBox = new Box<List<Item>>
                        {
                            Value = [new Item { Name = "list", TransientToken = "tok-list" }]
                        },
                        MapBox = new Box<Dictionary<string, Item>>
                        {
                            Value = new Dictionary<string, Item>
                            {
                                ["k"] = new Item { Name = "map", TransientToken = "tok-map" }
                            }
                        }
                    }
                };
            }
            """;

        var loaded = ControllerTools.Loader.CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Common/Box.cs"] = boxSource,
            ["/workspace/Api/V1/Workload.cs"] = apiSource
        });

        var generatedFiles = new ControllerTools.DeepCopy.DeepCopyGenerator().Generate(loaded);
        Assert.Equal(2, generatedFiles.Count);

        var parseOpts = Microsoft.CodeAnalysis.CSharp.CSharpParseOptions.Default
            .WithLanguageVersion(Microsoft.CodeAnalysis.CSharp.LanguageVersion.Latest);
        var trees = new List<Microsoft.CodeAnalysis.SyntaxTree>
        {
            Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(boxSource, parseOpts, "/workspace/Common/Box.cs"),
            Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(apiSource, parseOpts, "/workspace/Api/V1/Workload.cs")
        };
        trees.AddRange(generatedFiles.Select(f =>
            Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(f.Content, parseOpts, f.FullOutputPath)));

        using var pe = GeneratedCode.CompileWithStjGenerator(
            "CrossDirBox_" + Guid.NewGuid().ToString("N"),
            trees,
            includeImplicitGlobalUsings: true);

        var alc = new System.Runtime.Loader.AssemblyLoadContext("CrossDirBoxAlc", isCollectible: true);
        try
        {
            var asm = alc.LoadFromStream(pe);
            dynamic original = asm.GetType("App.Api.V1.WorkloadFactory")!.GetMethod("Create")!.Invoke(null, null)!;
            dynamic copy = original.DeepCopy();

            var origRo = ((System.Collections.IEnumerable)original.Spec.ReadOnlyBox.Value).Cast<dynamic>().Single();
            var origList = ((System.Collections.IEnumerable)original.Spec.ListBox.Value).Cast<dynamic>().Single();
            var origMap = original.Spec.MapBox.Value["k"];
            origRo.TransientToken = "CHANGED";
            origList.TransientToken = "CHANGED";
            origMap.TransientToken = "CHANGED";

            var copyRo = ((System.Collections.IEnumerable)copy.Spec.ReadOnlyBox.Value).Cast<dynamic>().Single();
            var copyList = ((System.Collections.IEnumerable)copy.Spec.ListBox.Value).Cast<dynamic>().Single();
            var copyMap = copy.Spec.MapBox.Value["k"];

            Assert.Equal("tok-ro", (string)copyRo.TransientToken);
            Assert.Equal("tok-list", (string)copyList.TransientToken);
            Assert.Equal("tok-map", (string)copyMap.TransientToken);
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void CustomDictionaryKeyConverterAndJsonDerivedTypeWithoutJsonPolymorphicRoundTripAtRuntime()
    {
        // Reject key converter missing ReadAsPropertyName / WriteAsPropertyName
        Assert.Contains("ReadAsPropertyName", Rejects("""
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec { public Dictionary<BadKey, string>? Map { get; set; } }
            [JsonConverter(typeof(BadKeyConverter))]
            public readonly record struct BadKey(string Id);
            public sealed class BadKeyConverter : JsonConverter<BadKey>
            {
                public override BadKey Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => new(r.GetString()!);
                public override void Write(Utf8JsonWriter w, BadKey v, JsonSerializerOptions o) => w.WriteStringValue(v.Id);
            }
            """));

        // Reject [JsonDerivedType] without discriminator on interface or abstract class
        Assert.Contains("typeDiscriminator", Rejects("""
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec { public IPet? Pet { get; set; } }
            [JsonDerivedType(typeof(Cat))]
            public interface IPet { string Name { get; set; } }
            public partial class Cat : IPet { public string Name { get; set; } = ""; }
            """));

        Assert.Contains("typeDiscriminator", Rejects("""
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec { public BasePet? Pet { get; set; } }
            [JsonDerivedType(typeof(Cat))]
            public abstract partial class BasePet { public string Name { get; set; } = ""; }
            public partial class Cat : BasePet { }
            """));

        // Positive round-trip: custom key converter with ReadAsPropertyName + WriteAsPropertyName
        // AND [JsonDerivedType(typeof(Cat), "cat")] without [JsonPolymorphic]
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            public partial class Shelter : CustomResource<ShelterSpec> { }
            public partial class ShelterSpec
            {
                public Dictionary<TagKey, string> Tags { get; set; } = new();
                public IPet? Featured { get; set; }
            }

            [JsonConverter(typeof(TagKeyConverter))]
            public readonly record struct TagKey(string Value);

            public sealed class TagKeyConverter : JsonConverter<TagKey>
            {
                public override TagKey Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => new(r.GetString()!);
                public override void Write(Utf8JsonWriter w, TagKey v, JsonSerializerOptions o) => w.WriteStringValue(v.Value);
                public override TagKey ReadAsPropertyName(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => new(r.GetString()!);
                public override void WriteAsPropertyName(Utf8JsonWriter w, TagKey v, JsonSerializerOptions o) => w.WritePropertyName(v.Value);
            }

            [JsonDerivedType(typeof(Cat), "cat")]
            public interface IPet
            {
                string Name { get; set; }
            }

            public partial class Cat : IPet
            {
                public string Name { get; set; } = "";
                public int Lives { get; set; } = 9;
            }

            public static class ShelterHelper
            {
                public static Shelter Create()
                {
                    var s = new Shelter();
                    s.Spec.Tags[new TagKey("zone")] = "north";
                    s.Spec.Featured = new Cat { Name = "Luna", Lives = 9 };
                    return s;
                }

                public static string GetZone(Shelter s) => s.Spec.Tags[new TagKey("zone")];
            }
            """);

        var helper = code.Type("T.ShelterHelper");
        var shelterType = code.Type("T.Shelter");
        object shelter = helper.GetMethod("Create")!.Invoke(null, null)!;
        var json = KubeJsonSerializer.Serialize(shelter, shelterType);
        Assert.Contains("\"$type\":\"cat\"", json);
        Assert.Contains("\"zone\":\"north\"", json);

        dynamic roundTripped = KubeJsonSerializer.Deserialize(json, shelterType)!;
        Assert.Equal("north", (string)helper.GetMethod("GetZone")!.Invoke(null, [(object)roundTripped])!);
        Assert.Equal("Luna", (string)roundTripped.Spec.Featured.Name);
        Assert.Equal(9, (int)roundTripped.Spec.Featured.Lives);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[JsonIgnore]")]
    public void SubstitutedTupleInGenericMemberPreservesIgnoredState(string attribute)
    {
        using var code = GeneratedCode.Build(Usings + $$"""
            namespace T;
            public partial class Box<T> { public T Value { get; set; } = default!; }
            public partial class Container<T>
            {
                {{attribute}} public Box<(string, T)>? Inner { get; set; } = new();
            }
            public partial class Item { [JsonIgnore] public int State { get; set; } }
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec
            {
                public Container<Item> Data { get; set; } = new();
                public bool Verify()
                {
                    var item = new Item { State = 42 };
                    Data.Inner!.Value = ("Name", item);
                    var copy = DeepCopy().Data.Inner!.Value;
                    return copy.Item1 == "Name" && copy.Item2?.State == 42 && !ReferenceEquals(copy.Item2, item);
                }
            }
            """);
        Assert.True((bool)code.New("T.WidgetSpec").Verify());
    }

    [Theory]
    [InlineData("string, Item", "\"Name\", item", "Item1", "Item2")]
    [InlineData("string Label, Item Payload", "\"Name\", item", "Label", "Payload")]
    [InlineData("string, int, int, int, int, int, int, Item", "\"Name\", 2, 3, 4, 5, 6, 7, item", "Item1", "Item8")]
    [InlineData("string Label, int, int, int, int, int, int, int, Item Payload", "\"Name\", 2, 3, 4, 5, 6, 7, 8, item", "Label", "Payload")]
    public void GenericTupleCopyPreservesIgnoredState(string elements, string values, string label, string payload)
    {
        using var code = GeneratedCode.Build(Usings + $$"""
            namespace T;
            public partial class Box<T> { public T Value { get; set; } = default!; }
            public partial class Item { [JsonIgnore] public int State { get; set; } }
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec
            {
                public Box<({{elements}})> Data { get; set; } = new();
                public bool Verify()
                {
                    var item = new Item { State = 42 };
                    Data.Value = ({{values}});
                    var copy = DeepCopy().Data.Value;
                    return copy.{{label}} == "Name" && copy.{{payload}}?.State == 42 &&
                           !ReferenceEquals(copy.{{payload}}, item);
                }
            }
            """);
        Assert.True((bool)code.New("T.WidgetSpec").Verify());
    }

    // --- Round 3 Parity: Generic DeepCopy across all collection families, WhenWritingNull value types, Nullable Required round-trip, Converter checks ---

    [Fact]
    public void GenericBoxDeepCopiesEveryCollectionAndDictionaryFamilyPreservingJsonIgnoreComparersAndOrder()
    {
        const string boxSource = """
            using KubeMachinery.Annotations;

            namespace Common;

            [KubebuilderObject(GenerateDeepCopy = true)]
            public partial class Box<T>
            {
                public T? Value { get; set; }
            }
            """;

        const string apiSource = """
            using System;
            using System.Collections.Concurrent;
            using System.Collections.Generic;
            using System.Collections.Immutable;
            using System.Collections.ObjectModel;
            using System.Linq;
            using System.Text.Json.Serialization;
            using Common;
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;

            namespace App.Api.V1;

            public partial class Suite : CustomResource<SuiteSpec> { }

            public partial class SuiteSpec
            {
                public Box<SortedDictionary<string, Item>>? SortedDictBox { get; set; }
                public Box<SortedList<string, Item>>? SortedListBox { get; set; }
                public Box<SortedSet<Item>>? SortedSetBox { get; set; }
                public Box<HashSet<Item>>? HashSetBox { get; set; }
                public Box<Queue<Item>>? QueueBox { get; set; }
                public Box<Stack<Item>>? StackBox { get; set; }
                public Box<LinkedList<Item>>? LinkedListBox { get; set; }
                public Box<Collection<Item>>? CollectionBox { get; set; }
                public Box<ObservableCollection<Item>>? ObservableBox { get; set; }
                public Box<ReadOnlyCollection<Item>>? ReadOnlyColBox { get; set; }
                public Box<ReadOnlySet<Item>>? ReadOnlySetBox { get; set; }
                public Box<ReadOnlyDictionary<string, Item>>? ReadOnlyDictBox { get; set; }
                public Box<ConcurrentDictionary<string, Item>>? ConcurrentDictBox { get; set; }
                public Box<ConcurrentQueue<Item>>? ConcurrentQueueBox { get; set; }
                public Box<ConcurrentStack<Item>>? ConcurrentStackBox { get; set; }
                public Box<ConcurrentBag<Item>>? ConcurrentBagBox { get; set; }
                public Box<ImmutableArray<Item>>? ImmutableArrayBox { get; set; }
                public Box<ImmutableArray<Item>>? DefaultImmutableArrayBox { get; set; }
                public Box<ImmutableList<Item>>? ImmutableListBox { get; set; }
                public Box<ImmutableHashSet<Item>>? ImmutableHashSetBox { get; set; }
                public Box<ImmutableSortedSet<Item>>? ImmutableSortedSetBox { get; set; }
                public Box<ImmutableDictionary<string, Item>>? ImmutableDictBox { get; set; }
                public Box<ImmutableSortedDictionary<string, Item>>? ImmutableSortedDictBox { get; set; }
                public Box<ImmutableQueue<Item>>? ImmutableQueueBox { get; set; }
                public Box<ImmutableStack<Item>>? ImmutableStackBox { get; set; }
                public Box<IDictionary<string, Item>>? IDictBox { get; set; }
                public Box<IReadOnlyDictionary<string, Item>>? IRoDictBox { get; set; }
                public Box<ISet<Item>>? ISetBox { get; set; }
                public Box<IReadOnlySet<Item>>? IRoSetBox { get; set; }
                public Box<IImmutableList<Item>>? IImmListBox { get; set; }
                public Box<IImmutableSet<Item>>? IImmSetBox { get; set; }
                public Box<IImmutableQueue<Item>>? IImmQueueBox { get; set; }
                public Box<IImmutableStack<Item>>? IImmStackBox { get; set; }
                public Box<IImmutableDictionary<string, Item>>? IImmDictBox { get; set; }
                public Box<KeyValuePair<string, Item>>? KvpBox { get; set; }
                public Box<(string Tag, Item Payload)>? TupleBox { get; set; }
                public Box<Memory<Item>>? MemoryBox { get; set; }
                public Box<ReadOnlyMemory<Item>>? RoMemoryBox { get; set; }
                public Box<ArraySegment<Item>>? SegmentBox { get; set; }
            }

            public partial class Item
            {
                public string Name { get; set; } = "";

                [JsonIgnore]
                public string Secret { get; set; } = "";
            }

            public sealed class CaseInsensitiveItemComparer : IComparer<Item>, IEqualityComparer<Item>
            {
                public static readonly CaseInsensitiveItemComparer Instance = new();
                public int Compare(Item? x, Item? y) => StringComparer.OrdinalIgnoreCase.Compare(x?.Name, y?.Name);
                public bool Equals(Item? x, Item? y) => StringComparer.OrdinalIgnoreCase.Equals(x?.Name, y?.Name);
                public int GetHashCode(Item obj) => StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name);
            }

            public static class SuiteVerifier
            {
                private static Item Make(string name) => new() { Name = name, Secret = "sec-" + name };

                public static Suite CreateAndVerify()
                {
                    var allOriginals = new List<Item>();
                    Item Track(string name)
                    {
                        var it = Make(name);
                        allOriginals.Add(it);
                        return it;
                    }

                    var sortedDict = new SortedDictionary<string, Item>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Beta"] = Track("sd-b"),
                        ["alpha"] = Track("sd-a")
                    };
                    var sortedList = new SortedList<string, Item>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Beta"] = Track("sl-b"),
                        ["alpha"] = Track("sl-a")
                    };
                    var sortedSet = new SortedSet<Item>(CaseInsensitiveItemComparer.Instance) { Track("ss-B"), Track("ss-a") };
                    var hashSet = new HashSet<Item>(CaseInsensitiveItemComparer.Instance) { Track("hs-A") };

                    var queue = new Queue<Item>();
                    queue.Enqueue(Track("q-1"));
                    queue.Enqueue(Track("q-2"));

                    var stack = new Stack<Item>();
                    stack.Push(Track("stk-1"));
                    stack.Push(Track("stk-2"));

                    var linked = new LinkedList<Item>();
                    linked.AddLast(Track("ll-1"));
                    linked.AddLast(Track("ll-2"));

                    var col = new Collection<Item> { Track("col-1"), Track("col-2") };
                    var obs = new ObservableCollection<Item> { Track("obs-1"), Track("obs-2") };
                    var roCol = new ReadOnlyCollection<Item>([Track("roc-1"), Track("roc-2")]);
                    var roSet = new ReadOnlySet<Item>(new HashSet<Item> { Track("ros-1") });
                    var roDict = new ReadOnlyDictionary<string, Item>(new Dictionary<string, Item>
                    {
                        ["k"] = Track("rod-1")
                    });

                    var cDict = new ConcurrentDictionary<string, Item>(StringComparer.OrdinalIgnoreCase);
                    cDict["Key"] = Track("cd-1");

                    var cQueue = new ConcurrentQueue<Item>();
                    cQueue.Enqueue(Track("cq-1"));
                    cQueue.Enqueue(Track("cq-2"));

                    var cStack = new ConcurrentStack<Item>();
                    cStack.Push(Track("cs-1"));
                    cStack.Push(Track("cs-2"));

                    var cBag = new ConcurrentBag<Item> { Track("cb-1") };

                    var immArr = ImmutableArray.Create(Track("ia-1"), Track("ia-2"));
                    var immList = ImmutableList.Create(Track("il-1"), Track("il-2"));
                    var immSet = ImmutableHashSet.Create(CaseInsensitiveItemComparer.Instance, Track("ihs-A"));
                    var immSortedSet = ImmutableSortedSet.Create(CaseInsensitiveItemComparer.Instance, Track("iss-B"), Track("iss-a"));
                    var immDict = ImmutableDictionary.CreateRange(
                        StringComparer.OrdinalIgnoreCase,
                        [new KeyValuePair<string, Item>("Key", Track("id-1"))]);
                    var immSortedDict = ImmutableSortedDictionary.CreateRange(
                        StringComparer.OrdinalIgnoreCase,
                        [
                            new KeyValuePair<string, Item>("Beta", Track("isd-b")),
                            new KeyValuePair<string, Item>("alpha", Track("isd-a"))
                        ]);
                    var immQueue = ImmutableQueue<Item>.Empty.Enqueue(Track("iq-1")).Enqueue(Track("iq-2"));
                    var immStack = ImmutableStack<Item>.Empty.Push(Track("is-1")).Push(Track("is-2"));

                    var suite = new Suite
                    {
                        Spec = new SuiteSpec
                        {
                            SortedDictBox = new() { Value = sortedDict },
                            SortedListBox = new() { Value = sortedList },
                            SortedSetBox = new() { Value = sortedSet },
                            HashSetBox = new() { Value = hashSet },
                            QueueBox = new() { Value = queue },
                            StackBox = new() { Value = stack },
                            LinkedListBox = new() { Value = linked },
                            CollectionBox = new() { Value = col },
                            ObservableBox = new() { Value = obs },
                            ReadOnlyColBox = new() { Value = roCol },
                            ReadOnlySetBox = new() { Value = roSet },
                            ReadOnlyDictBox = new() { Value = roDict },
                            ConcurrentDictBox = new() { Value = cDict },
                            ConcurrentQueueBox = new() { Value = cQueue },
                            ConcurrentStackBox = new() { Value = cStack },
                            ConcurrentBagBox = new() { Value = cBag },
                            ImmutableArrayBox = new() { Value = immArr },
                            DefaultImmutableArrayBox = new() { Value = default },
                            ImmutableListBox = new() { Value = immList },
                            ImmutableHashSetBox = new() { Value = immSet },
                            ImmutableSortedSetBox = new() { Value = immSortedSet },
                            ImmutableDictBox = new() { Value = immDict },
                            ImmutableSortedDictBox = new() { Value = immSortedDict },
                            ImmutableQueueBox = new() { Value = immQueue },
                            ImmutableStackBox = new() { Value = immStack },
                            IDictBox = new() { Value = new SortedDictionary<string, Item>(StringComparer.OrdinalIgnoreCase) { ["Mix"] = Track("idict-1") } },
                            IRoDictBox = new() { Value = new ReadOnlyDictionary<string, Item>(new Dictionary<string, Item> { ["ro"] = Track("irod-1") }) },
                            ISetBox = new() { Value = new SortedSet<Item>(CaseInsensitiveItemComparer.Instance) { Track("iset-A") } },
                            IRoSetBox = new() { Value = new HashSet<Item>(CaseInsensitiveItemComparer.Instance) { Track("iroset-A") } },
                            IImmListBox = new() { Value = ImmutableList.Create(Track("iil-1")) },
                            IImmSetBox = new() { Value = ImmutableHashSet.Create(CaseInsensitiveItemComparer.Instance, Track("iis-A")) },
                            IImmQueueBox = new() { Value = ImmutableQueue<Item>.Empty.Enqueue(Track("iiq-1")).Enqueue(Track("iiq-2")) },
                            IImmStackBox = new() { Value = ImmutableStack<Item>.Empty.Push(Track("iist-1")).Push(Track("iist-2")) },
                            IImmDictBox = new() { Value = ImmutableDictionary.CreateRange(StringComparer.OrdinalIgnoreCase, [new KeyValuePair<string, Item>("Key", Track("iid-1"))]) },
                            KvpBox = new() { Value = new KeyValuePair<string, Item>("kv", Track("kvp-1")) },
                            TupleBox = new() { Value = ("tag", Track("tup-1")) },
                            MemoryBox = new() { Value = new Memory<Item>([Track("mem-1")]) },
                            RoMemoryBox = new() { Value = new ReadOnlyMemory<Item>([Track("romem-1")]) },
                            SegmentBox = new() { Value = new ArraySegment<Item>([Track("seg-0"), Track("seg-1")], 1, 1) }
                        }
                    };

                    var copy = suite.DeepCopy();

                    // Mutate EVERY original Item's serialized Name and [JsonIgnore] Secret to prove complete isolation
                    foreach (var orig in allOriginals)
                    {
                        orig.Name = "MUTATED";
                        orig.Secret = "LOST";
                    }

                    var cs = copy.Spec;
                    void Check(Item item, string expectedName)
                    {
                        if (item.Name != expectedName || item.Secret != "sec-" + expectedName)
                        {
                            throw new InvalidOperationException($"Expected ({expectedName}, sec-{expectedName}), got ({item.Name}, {item.Secret})");
                        }
                    }

                    // Dictionary & Set comparers + ordering + [JsonIgnore] state
                    if (!cs.SortedDictBox!.Value!.ContainsKey("ALPHA")) throw new InvalidOperationException("SortedDictionary comparer lost");
                    if (!cs.SortedDictBox.Value.Keys.SequenceEqual(["alpha", "Beta"])) throw new InvalidOperationException("SortedDictionary order lost");
                    Check(cs.SortedDictBox.Value["ALPHA"], "sd-a");
                    Check(cs.SortedDictBox.Value["BETA"], "sd-b");

                    if (!cs.SortedListBox!.Value!.ContainsKey("ALPHA")) throw new InvalidOperationException("SortedList comparer lost");
                    if (!cs.SortedListBox.Value.Keys.SequenceEqual(["alpha", "Beta"])) throw new InvalidOperationException("SortedList order lost");
                    Check(cs.SortedListBox.Value["ALPHA"], "sl-a");
                    Check(cs.SortedListBox.Value["BETA"], "sl-b");

                    if (!cs.SortedSetBox!.Value!.Contains(new Item { Name = "SS-A" })) throw new InvalidOperationException("SortedSet comparer lost");
                    Check(cs.SortedSetBox.Value.First(), "ss-a");
                    Check(cs.SortedSetBox.Value.Last(), "ss-B");

                    if (!cs.HashSetBox!.Value!.Contains(new Item { Name = "hs-a" })) throw new InvalidOperationException("HashSet comparer lost");
                    Check(cs.HashSetBox.Value.Single(), "hs-A");

                    // FIFO / LIFO / LinkedList / Wrapper ordering + [JsonIgnore] state
                    Check(cs.QueueBox!.Value!.Dequeue(), "q-1");
                    Check(cs.QueueBox.Value.Dequeue(), "q-2");

                    Check(cs.StackBox!.Value!.Pop(), "stk-2");
                    Check(cs.StackBox.Value.Pop(), "stk-1");

                    Check(cs.LinkedListBox!.Value!.First!.Value, "ll-1");
                    Check(cs.LinkedListBox.Value.Last!.Value, "ll-2");

                    Check(cs.CollectionBox!.Value![0], "col-1");
                    Check(cs.CollectionBox.Value[1], "col-2");
                    Check(cs.ObservableBox!.Value![0], "obs-1");
                    Check(cs.ObservableBox.Value[1], "obs-2");
                    Check(cs.ReadOnlyColBox!.Value![0], "roc-1");
                    Check(cs.ReadOnlyColBox.Value[1], "roc-2");
                    Check(cs.ReadOnlySetBox!.Value!.Single(), "ros-1");
                    Check(cs.ReadOnlyDictBox!.Value!["k"], "rod-1");

                    if (!cs.ConcurrentDictBox!.Value!.ContainsKey("KEY")) throw new InvalidOperationException("ConcurrentDictionary comparer lost");
                    Check(cs.ConcurrentDictBox.Value["KEY"], "cd-1");

                    cs.ConcurrentQueueBox!.Value!.TryDequeue(out var cq1);
                    cs.ConcurrentQueueBox.Value.TryDequeue(out var cq2);
                    Check(cq1!, "cq-1");
                    Check(cq2!, "cq-2");

                    cs.ConcurrentStackBox!.Value!.TryPop(out var cs2);
                    cs.ConcurrentStackBox.Value.TryPop(out var cs1);
                    Check(cs2!, "cs-2");
                    Check(cs1!, "cs-1");

                    Check(cs.ConcurrentBagBox!.Value!.Single(), "cb-1");

                    // Immutable families
                    if (!cs.DefaultImmutableArrayBox!.Value.IsDefault) throw new InvalidOperationException("Default ImmutableArray was materialized");
                    Check(cs.ImmutableArrayBox!.Value[0], "ia-1");
                    Check(cs.ImmutableArrayBox.Value[1], "ia-2");
                    Check(cs.ImmutableListBox!.Value![0], "il-1");
                    Check(cs.ImmutableListBox.Value[1], "il-2");

                    if (!cs.ImmutableHashSetBox!.Value!.Contains(new Item { Name = "ihs-a" })) throw new InvalidOperationException("ImmutableHashSet comparer lost");
                    Check(cs.ImmutableHashSetBox.Value.Single(), "ihs-A");

                    if (!cs.ImmutableSortedSetBox!.Value!.Contains(new Item { Name = "ISS-A" })) throw new InvalidOperationException("ImmutableSortedSet comparer lost");
                    Check(cs.ImmutableSortedSetBox.Value[0], "iss-a");
                    Check(cs.ImmutableSortedSetBox.Value[1], "iss-B");

                    if (!cs.ImmutableDictBox!.Value!.ContainsKey("KEY")) throw new InvalidOperationException("ImmutableDictionary comparer lost");
                    Check(cs.ImmutableDictBox.Value["KEY"], "id-1");

                    if (!cs.ImmutableSortedDictBox!.Value!.ContainsKey("ALPHA")) throw new InvalidOperationException("ImmutableSortedDictionary comparer lost");
                    if (!cs.ImmutableSortedDictBox.Value.Keys.SequenceEqual(["alpha", "Beta"])) throw new InvalidOperationException("ImmutableSortedDictionary order lost");
                    Check(cs.ImmutableSortedDictBox.Value["ALPHA"], "isd-a");
                    Check(cs.ImmutableSortedDictBox.Value["BETA"], "isd-b");

                    var iq = cs.ImmutableQueueBox!.Value!.Dequeue(out var iq1);
                    iq.Dequeue(out var iq2);
                    Check(iq1, "iq-1");
                    Check(iq2, "iq-2");

                    var ist = cs.ImmutableStackBox!.Value!.Pop(out var is2);
                    ist.Pop(out var is1);
                    Check(is2, "is-2");
                    Check(is1, "is-1");

                    // Interface boxes
                    if (!cs.IDictBox!.Value!.ContainsKey("MIX")) throw new InvalidOperationException("IDictionary SortedDictionary comparer lost");
                    Check(cs.IDictBox.Value["MIX"], "idict-1");
                    Check(cs.IRoDictBox!.Value!["ro"], "irod-1");
                    if (!cs.ISetBox!.Value!.Contains(new Item { Name = "iset-a" })) throw new InvalidOperationException("ISet SortedSet comparer lost");
                    Check(cs.ISetBox.Value.Single(), "iset-A");
                    if (!cs.IRoSetBox!.Value!.Contains(new Item { Name = "iroset-a" })) throw new InvalidOperationException("IReadOnlySet HashSet comparer lost");
                    Check(cs.IRoSetBox.Value.Single(), "iroset-A");
                    Check(cs.IImmListBox!.Value![0], "iil-1");
                    if (!cs.IImmSetBox!.Value!.Contains(new Item { Name = "iis-a" })) throw new InvalidOperationException("IImmutableSet comparer lost");
                    Check(cs.IImmSetBox.Value.Single(), "iis-A");
                    var iiq = cs.IImmQueueBox!.Value!.Dequeue(out var iiq1);
                    iiq.Dequeue(out var iiq2);
                    Check(iiq1, "iiq-1");
                    Check(iiq2, "iiq-2");
                    var iist = cs.IImmStackBox!.Value!.Pop(out var iist2);
                    iist.Pop(out var iist1);
                    Check(iist2, "iist-2");
                    Check(iist1, "iist-1");
                    if (!cs.IImmDictBox!.Value!.ContainsKey("KEY")) throw new InvalidOperationException("IImmutableDictionary comparer lost");
                    Check(cs.IImmDictBox.Value["KEY"], "iid-1");

                    // KVP, Tuple, Memory, ReadOnlyMemory, ArraySegment
                    Check(cs.KvpBox!.Value.Value, "kvp-1");
                    Check(cs.TupleBox!.Value.Payload, "tup-1");
                    Check(cs.MemoryBox!.Value.Span[0], "mem-1");
                    Check(cs.RoMemoryBox!.Value.Span[0], "romem-1");
                    Check(cs.SegmentBox!.Value.Single(), "seg-1");

                    return copy;
                }
            }
            """;

        var loaded = ControllerTools.Loader.CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Common/Box.cs"] = boxSource,
            ["/workspace/Api/V1/Suite.cs"] = apiSource
        });

        var generatedFiles = new ControllerTools.DeepCopy.DeepCopyGenerator().Generate(loaded);
        var parseOpts = Microsoft.CodeAnalysis.CSharp.CSharpParseOptions.Default
            .WithLanguageVersion(Microsoft.CodeAnalysis.CSharp.LanguageVersion.Latest);
        var trees = new List<Microsoft.CodeAnalysis.SyntaxTree>
        {
            Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(boxSource, parseOpts, "/workspace/Common/Box.cs"),
            Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(apiSource, parseOpts, "/workspace/Api/V1/Suite.cs")
        };
        trees.AddRange(generatedFiles.Select(f =>
            Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(f.Content, parseOpts, f.FullOutputPath)));

        using var pe = GeneratedCode.CompileWithStjGenerator(
            "CrossDirAllCollections_" + Guid.NewGuid().ToString("N"),
            trees,
            includeImplicitGlobalUsings: true);

        var alc = new System.Runtime.Loader.AssemblyLoadContext("CrossDirAllCollectionsAlc", isCollectible: true);
        try
        {
            var asm = alc.LoadFromStream(pe);
            var copied = asm.GetType("App.Api.V1.SuiteVerifier")!.GetMethod("CreateAndVerify")!.Invoke(null, null);
            Assert.NotNull(copied);
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void DeepCopyAndJsonMetadataValidateWhenWritingNullNullableRequiredAndConverters()
    {
        // Finding 2: [JsonIgnore(Condition = WhenWritingNull)] on non-nullable value types rejected
        Assert.Contains("WhenWritingNull", Rejects("""
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec
            {
                [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
                public int Bad { get; set; }
            }
            """));

        Assert.Contains("WhenWritingNull", Rejects("""
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec
            {
                [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
                public Mode Bad { get; set; }
            }
            public enum Mode { Fast, Slow }
            """));

        // Finding 3 (negative): nullable [JsonRequired] / C# required without JsonIgnoreCondition.Never rejected
        Assert.Contains("JsonIgnoreCondition.Never", Rejects("""
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec
            {
                [JsonRequired]
                public string? Req { get; set; }
            }
            """));

        Assert.Contains("JsonIgnoreCondition.Never", Rejects("""
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec
            {
                public required int? ReqCount { get; set; }
            }
            """));

        // Finding 5 (negative): non-instantiable / inaccessible converters rejected before STJ codegen
        Assert.Contains("public parameterless constructor", Rejects("""
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec { public Dictionary<BadKey, string>? Map { get; set; } }
            [JsonConverter(typeof(ParamKeyConverter))]
            public readonly struct BadKey { }
            public sealed class ParamKeyConverter : JsonConverter<BadKey>
            {
                public ParamKeyConverter(int x) { }
                public override BadKey Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => default;
                public override void Write(Utf8JsonWriter w, BadKey v, JsonSerializerOptions o) => w.WriteStringValue("");
                public override BadKey ReadAsPropertyName(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => default;
                public override void WriteAsPropertyName(Utf8JsonWriter w, BadKey v, JsonSerializerOptions o) => w.WritePropertyName("");
            }
            """));

        Assert.Contains("public parameterless constructor", Rejects("""
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec
            {
                [JsonConverter(typeof(PrivateCtorConverter))]
                public string Tag { get; set; } = "";
            }
            public sealed class PrivateCtorConverter : JsonConverter<string>
            {
                private PrivateCtorConverter() { }
                public override string? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => "";
                public override void Write(Utf8JsonWriter w, string v, JsonSerializerOptions o) => w.WriteStringValue(v);
            }
            """));

        Assert.Contains("non-instantiable", Rejects("""
            namespace T;
            public partial class Widget : CustomResource<WidgetSpec> { }
            public partial class WidgetSpec
            {
                [JsonConverter(typeof(AbstractTagConverter))]
                public string Tag { get; set; } = "";
            }
            public abstract class AbstractTagConverter : JsonConverter<string> { }
            """));

        // Finding 2 & 3 (positive): Nullable<T> with WhenWritingNull AND nullable [JsonRequired] / required with JsonIgnoreCondition.Never round-trip null cleanly!
        using var code = GeneratedCode.Build(Usings + """
            namespace T;
            public partial class ContractCr : CustomResource<ContractSpec> { }
            public partial class ContractSpec
            {
                [JsonRequired]
                [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
                public string? Req { get; set; }

                public ContractChild? Child { get; set; }

                [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
                public int? OptionalCount { get; set; }
            }

            public partial class ContractChild
            {
                [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
                public required int? ReqCount { get; set; }
            }

            public static class ContractHelper
            {
                public static ContractCr CreateWithNulls() => new()
                {
                    Spec = new ContractSpec
                    {
                        Req = null,
                        Child = new ContractChild { ReqCount = null },
                        OptionalCount = null
                    }
                };
            }
            """);

        var crType = code.Type("T.ContractCr");
        object cr = code.Type("T.ContractHelper").GetMethod("CreateWithNulls")!.Invoke(null, null)!;
        var json = KubeJsonSerializer.Serialize(cr, crType);
        Assert.Contains("\"req\":null", json);
        Assert.Contains("\"reqCount\":null", json);
        Assert.DoesNotContain("optionalCount", json);

        dynamic deserialized = KubeJsonSerializer.Deserialize(json, crType)!;
        Assert.Null((string?)deserialized.Spec.Req);
        Assert.Null((int?)deserialized.Spec.Child.ReqCount);
        Assert.Null((int?)deserialized.Spec.OptionalCount);

        // Missing required property on the wire still throws JsonException as expected
        Assert.Throws<JsonException>(() => KubeJsonSerializer.Deserialize("{\"spec\":{}}", crType));
        Assert.Throws<JsonException>(() => KubeJsonSerializer.Deserialize("{\"spec\":{\"req\":null,\"child\":{}}}", crType));
    }
}
