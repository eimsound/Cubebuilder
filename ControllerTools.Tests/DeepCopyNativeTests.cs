using System.Diagnostics;
using ControllerTools.Cli;
using KubeMachinery.FileSystem;
using Xunit;

namespace ControllerTools.Tests;

public sealed class DeepCopyNativeTests
{
    [Fact]
    public async Task CliModesSerializeTypedAndPolymorphicModelsAndDeepCopyUnderNativeAot()
    {
        var directory = Directory.CreateTempSubdirectory("ControllerTools-Aot-");
        try
        {
            var machinery = Path.GetFullPath("../../../../KubeMachinery/KubeMachinery.csproj", AppContext.BaseDirectory);
            var runtime = Path.GetFullPath("../../../../ControllerRuntime/ControllerRuntime.csproj", AppContext.BaseDirectory);
            File.WriteAllText(Path.Combine(directory.FullName, "Probe.csproj"), $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net11.0</TargetFramework>
                    <Nullable>enable</Nullable>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <PublishAot>true</PublishAot>
                    <TrimmerSingleWarn>false</TrimmerSingleWarn>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="{{machinery}}" />
                    <ProjectReference Include="{{runtime}}" />
                  </ItemGroup>
                </Project>
                """);

            File.WriteAllText(Path.Combine(directory.FullName, "Utility.cs"), DeepCopySafetyTests.WorkloadUtilities);
            foreach (var mode in new[] { "full", "metadata" })
            {
                var fs = new InMemoryFileSystem("/repo");
                fs.WriteAllText("Workloads/Utility.cs", DeepCopySafetyTests.WorkloadUtilities);
                var source = $$"""
                    using System;
                    using System.Collections.Generic;
                    using System.Text.Json;
                    using System.Text.Json.Nodes;
                    using System.Text.Json.Serialization;
                    using KubeMachinery.Schema;
                    namespace {{mode}}Api;

                    {{DeepCopySafetyTests.UnrelatedCollections}}
                    {{DeepCopySafetyTests.ManualModels}}
                    {{DeepCopySafetyTests.ExtensionModels}}

                    public partial class RequiredPolicy(string name, List<int> items, List<int> values)
                    {
                        public required string Name { get; init; } = name;
                        public required List<int> Items { get; init; } = items;
                        public required List<int> Values { get; set; } = values;
                    }

                    public partial class Widget : CustomResource<WidgetSpec> { }
                    public partial class WidgetSpec
                    {
                        public partial class Item
                        {
                            public int X { get; set; } = 42;
                            [JsonIgnore] public int Secret { get; set; }
                        }

                        public List<Item> Items { get; set; } = [new()];
                        public WireItem Direct { get; set; } = new(23);
                        public Box<List<Item>> GenericBox { get; set; } = new() { Value = [new() { X = 77, Secret = 88 }] };
                        public ActionBase? Action { get; set; }
                        public Manual Manual { get; set; } = new();
                        [JsonIgnore] public ManualRecord? Record { get; set; }
                        public ManualClass? Plain { get; set; }
                        public ManualPrimary? Primary { get; set; }
                        public RequiredPolicy? Required { get; set; }
                        public Policy Policy { get; set; } = new("policy");
                        public Named Named { get; set; } = new("named");
                        public Stamp Stamp { get; set; } = new("stamp");
                        [JsonInclude] internal int? Replicas { get; set; } = 3;
                        [JsonConverter(typeof(ScalarListConverter))]
                        public List<object>? Scalars { get; set; }
                        [JsonConverter(typeof(RowListConverter))]
                        public List<object[]>? Rows { get; set; }
                        public IAction? PrimaryAction { get; set; }
                        public IAction? SecondaryAction { get; set; }
                        public JsonElement RawElement { get; set; }
                        public JsonNode? RawNode { get; set; }
                        public JsonObject? RawObject { get; set; }
                        public UnstructuredObject? RawResource { get; set; }
                        [JsonExtensionData] public Dictionary<string, object?>? Extra { get; set; }
                        public Bag Bag { get; set; } = new();
                        public Envelope Envelope { get; set; } = new();
                        public Seeded Numbers { get; set; } = new();
                        public SeededMap Map { get; set; } = new();
                        public Wrapper Callback { get; set; } = new(17);
                        public BeforeWrite Before { get; set; } = new();
                        public ItemsQueue? Queue { get; set; }
                        public ItemsStack? Stack { get; set; }
                        public Holder? RecordHolder { get; set; }
                        [JsonIgnore] public Action? OnNotify { get; set; }
                        [JsonIgnore] public IDeepCopyable? CustomCopyable { get; set; }
                        [JsonIgnore] public (string Tag, Item Entry) TupleState { get; set; } = ("t1", new() { X = 9, Secret = 10 });
                        private List<int> numbers = [];
                        public int Count => numbers.Count;
                        private State Inner { get; } = new Derived();
                        public int Value => ((Derived)Inner).N;
                        public void Change() { numbers.Add(12); ((Derived)Inner).N++; }
                        public partial class State { public int X { get; set; } }
                        public partial class Derived : State { public int N { get; set; } }
                    }

                    [JsonPolymorphic, JsonDerivedType(typeof(CachedAction), "cached")]
                    public abstract partial class ActionBase { public string Name { get; set; } = ""; }
                    public class CachedAction : ActionBase
                    {
                        [JsonIgnore] public List<int> Cache { get; set; } = [];
                    }

                    public partial class Manual
                    {
                        [JsonIgnore] public object? Cache { get; set; }
                        public void DeepCopyInto(Manual target) =>
                            target.Cache = Cache is List<int> values ? new List<int>(values) : null;
                    }

                    public partial record Policy(string Name)
                    {
                        [JsonIgnore] public object? Cache { get; set; } = new List<int>();
                        public void DeepCopyInto(Policy target)
                        {
                            var dest = (List<int>)target.Cache!;
                            dest.Clear();
                            if (Cache is List<int> values) dest.AddRange(values);
                        }
                    }

                    public partial class Named
                    {
                        public Named(string name) => Name = name;
                        public string Name { get; }
                        [JsonIgnore] public int Count { get; set; }
                        public void DeepCopyInto(Named target) => target.Count = Count;
                    }

                    public partial record struct Stamp(string Name)
                    {
                        [JsonIgnore] public List<int> Cache { get; set; } = [];
                        public void DeepCopyInto(Stamp target) => target.Cache.Add(7);
                    }

                    public sealed class ScalarListConverter : JsonConverter<List<object>>
                    {
                        public override List<object> Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
                        {
                            var values = new List<object>();
                            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                                values.Add(reader.TokenType == JsonTokenType.Number ? reader.GetInt32() : reader.GetString()!);
                            return values;
                        }

                        public override void Write(Utf8JsonWriter writer, List<object> values, JsonSerializerOptions options)
                        {
                            writer.WriteStartArray();
                            foreach (var value in values)
                            {
                                if (value is int number) writer.WriteNumberValue(number);
                                else if (value is string[] names) writer.WriteStringValue(names[0]);
                                else if (value is string[][] matrix) writer.WriteStringValue(matrix[0][1]);
                                else if (value is int[] numbers) writer.WriteNumberValue(numbers[0]);
                                else if (value is List<string> labels) writer.WriteStringValue(labels[0]);
                                else if (value is Dictionary<string, int> map) writer.WriteNumberValue(map["KEY"]);
                                else if (value is Dictionary<string, string[]> strArrMap) writer.WriteStringValue(strArrMap["ARR"][1]);
                                else if (value.GetType() == typeof(object[])) writer.WriteStringValue(((string[])((object[])value)[0])[1]);
                                else writer.WriteStringValue((string)value);
                            }
                            writer.WriteEndArray();
                        }
                    }

                    public sealed class RowListConverter : JsonConverter<List<object[]>>
                    {
                        public override List<object[]> Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
                        {
                            var rows = new List<object[]>();
                            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                                rows.Add(new string[] { reader.GetString()! });
                            return rows;
                        }

                        public override void Write(Utf8JsonWriter writer, List<object[]> rows, JsonSerializerOptions options)
                        {
                            writer.WriteStartArray();
                            foreach (var row in rows)
                            {
                                var typedRow = (string[])row;
                                writer.WriteStringValue(typedRow[0]);
                            }
                            writer.WriteEndArray();
                        }
                    }

                    public partial class Box<T> { public T? Value { get; set; } }
                    public partial class WireItem(int id) { public int Id { get; set; } = id; }
                    public partial record Holder(List<int> Values);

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

                    public sealed class ExternalCopyable : IDeepCopyable
                    {
                        public List<string> Tags { get; set; } = [];
                        public object DeepCopyObject() => new ExternalCopyable { Tags = [.. Tags] };
                    }

                    public sealed class MutableNonCopyable { public int Value { get; set; } }

                    public class Bag : System.Collections.ObjectModel.Collection<int>
                    {
                        public Bag() : this(new List<int>()) { }
                        private Bag(IList<int> list) : base(list) { }
                    }

                    public class Envelope
                    {
                        public Stack<int> Stack { get; set; } = new(new[] { 1, 2, 3 });
                        public Packet Packet { get; set; } = new(new(new[] { 4, 5, 6 }));
                    }

                    public record Packet(System.Collections.Concurrent.ConcurrentStack<int> Values);

                    public class Seeded : List<int>
                    {
                        public Seeded() { base.Add(123); }
                        [System.Diagnostics.CodeAnalysis.RequiresDynamicCode("hidden")]
                        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("hidden")]
                        public new void Clear() { }
                        [System.Diagnostics.CodeAnalysis.RequiresDynamicCode("hidden")]
                        public new void Add(int value) => throw new InvalidOperationException();
                        public List<int> Extra { get; set; } = [];
                    }

                    public class SeededMap : Dictionary<string, List<int>>
                    {
                        public SeededMap() { Add("seed", [123]); }
                    }

                    public class Wrapper(int x) : IJsonOnDeserialized
                    {
                        public int X { get; set; } = x;
                        public void OnDeserialized() => X++;
                    }

                    public class BeforeWrite : IJsonOnSerializing
                    {
                        public int X { get; set; }
                        public void OnSerializing() => X++;
                    }

                    public class ItemsQueue : Queue<int> { }
                    public class ItemsStack : System.Collections.Concurrent.ConcurrentStack<int> { }
                    """;
                fs.WriteAllText("Types.cs", source);
                Assert.Equal(0, ControllerGenCli.Run([$"object:mode={mode}", "paths=./..."], fs, TextWriter.Null, TextWriter.Null));
                File.WriteAllText(Path.Combine(directory.FullName, $"{mode}.cs"), source);
                File.WriteAllText(Path.Combine(directory.FullName, $"{mode}.g.cs"), fs.ReadAllText("DeepCopy.g.cs"));
            }

            var roots = new InMemoryFileSystem("/repo");
            const string rootSource = """
                // +kubebuilder:object:generate=false

                namespace Roots;
                // +kubebuilder:object:root=true
                public partial class Modern { }
                // +k8s:deepcopy-gen:interfaces=k8s.io/apimachinery/pkg/runtime.Object
                public partial class Legacy { }
                """;
            roots.WriteAllText("Roots.cs", rootSource);
            Assert.Equal(0, ControllerGenCli.Run(["object:year=\"a,b\"", "paths={./...}"], roots, TextWriter.Null, TextWriter.Null));
            File.WriteAllText(Path.Combine(directory.FullName, "Roots.cs"), rootSource);
            File.WriteAllText(Path.Combine(directory.FullName, "Roots.g.cs"), roots.ReadAllText("DeepCopy.g.cs"));

            File.WriteAllText(Path.Combine(directory.FullName, "Program.cs"), """"
                using System.Text.Json;
                using System.Text.Json.Nodes;
                using System.Text.Json.Serialization;
                using ControllerRuntime.Client;
                using fullApi;
                using KubeMachinery.Schema;
                using KubeMachinery.Serialization;

                KubeJsonSerializer.RegisterTypeInfoResolver(ApplyContext.Default);
                var gvk = new GroupVersionKind("test.io", "v1", "Converted");
                var client = new InMemoryFakeClient(new Scheme().AddKnownType<Converted>(gvk));
                var target = UnstructuredObject.FromJson("""
                    {"apiVersion":"test.io/v1","kind":"Converted","metadata":{"name":"a","namespace":"ns"}}
                    """);
                await client.PatchAsync(target, new ApplyPatch("""{"spec":{"config":{"x":1}}}""") { FieldManager = "writer" });
                if (target.Content.ContainsKey("mode") || target.Content.ContainsKey("options") || target.GetNestedInt64("spec", "config", "x") != 1)
                    throw new Exception("Apply injected a converter-owned default or lost configuration");

                await client.PatchAsync(target, new ApplyPatch("""{"options":{"wrapped":{"kind":"manual"}}}""") { FieldManager = "writer" });
                if ((await client.GetAsync<Converted>(new("ns", "a"))).Options.Kind != "manual")
                    throw new Exception("Property converter failed to delegate through ordinary Mode metadata");

                var manualRecord = new ManualRecord("a") { Items = [1], Cache = new List<int> { 2 } };
                var manualDerivedRecord = new ManualDerivedRecord("ar") { Items = [11], Cache = new List<int> { 22 }, Id = 7 };
                var plain = new ManualClass { Items = [3] };
                var derivedPlain = new ManualDerived { Items = [5], Id = 9 };
                var primary = new ManualPrimary("b") { Items = [4] };
                var recordCopy = manualRecord.DeepCopy();
                var derivedRecordCopy = manualDerivedRecord.DeepCopy();
                var plainCopy = plain.DeepCopy();
                var derivedPlainCopy = derivedPlain.DeepCopy();
                var primaryCopy = primary.DeepCopy();
                if (manualRecord.Items is not [1] || manualRecord.Cache is not List<int> cache || !cache.SequenceEqual([2]) ||
                    manualDerivedRecord.Items is not [11] || manualDerivedRecord.Cache is not List<int> dCache || !dCache.SequenceEqual([22]) ||
                    plain.Items is not [3] || derivedPlain.Items is not [5] || primary.Items is not [4])
                    throw new Exception("Handwritten DeepCopyInto mutated the source");
                manualRecord.Items.Clear();
                cache.Clear();
                manualDerivedRecord.Items.Clear();
                dCache.Clear();
                plain.Items.Clear();
                derivedPlain.Items.Clear();
                primary.Items.Clear();
                if (recordCopy.Items is not [1] || recordCopy.Cache is not List<int> copied || !copied.SequenceEqual([2]) ||
                    derivedRecordCopy.Items is not [11] || derivedRecordCopy.Cache is not List<int> dCopied || !dCopied.SequenceEqual([22]) || derivedRecordCopy.Id != 7 ||
                    plainCopy.Items is not [3] || derivedPlainCopy.Items is not [5] || derivedPlainCopy.Id != 9 ||
                    primaryCopy.Items is not [4] || primaryCopy.Name != "b")
                    throw new Exception("Required storage shared after DeepCopyInto");

                if (Workloads.Utility.Capture("abc123") != "123")
                    throw new Exception("GeneratedRegex did not capture the expected group");
                foreach (JsonSerializerContext context in new JsonSerializerContext[]
                    { FullApiJsonSerializerContext.Default, metadataApi.MetadataApiJsonSerializerContext.Default })
                {
                    foreach (var shape in new Type[] { typeof(Dictionary<string, string[]>), typeof(Dictionary<string, int[]>),
                        typeof(Dictionary<string, List<string>>), typeof(List<string[]>), typeof(string[][]),
                        typeof(Dictionary<string, List<long[]>>), typeof(Dictionary<string, object>),
                        typeof(List<object>), typeof(List<string>), typeof(Dictionary<string, string>) })
                        if (context.GetTypeInfo(shape) is null) throw new Exception($"Missing {shape} in {context}");
                    if (context.GetTypeInfo(typeof(List<Action>)) is not null ||
                        context.GetTypeInfo(typeof(List<System.IO.Stream>)) is not null ||
                        context.GetTypeInfo(typeof(System.Text.RegularExpressions.GroupCollection)) is not null ||
                        context.GetTypeInfo(typeof(System.Security.Cryptography.X509Certificates.X509Certificate2Collection)) is not null ||
                        context.GetTypeInfo(typeof(IEnumerable<System.Diagnostics.Metrics.Measurement<long>>)) is not null ||
                        context.GetTypeInfo(typeof(Workloads.MemberTier[])) is not null)
                        throw new Exception("Unrelated collection leaked into generated metadata");
                }

                var extended = new Extended();
                var metadataExtended = new metadataApi.Extended();
                foreach (var extra in new[] { extended.Spec.Extra, metadataExtended.Spec.Extra })
                {
                    extra["external"] = new Dictionary<string, int[]> { ["n"] = [42] };
                    extra["matrix"] = new string[][] { ["cell"] };
                    extra["rows"] = new List<string[]> { new[] { "row" } };
                    extra["lists"] = new Dictionary<string, List<string>> { ["s"] = ["abc"] };
                }
                var isolated = extended.DeepCopy();
                ((Dictionary<string, string[]>)extended.Spec.Extra["ext"]!)["k"][0] = "changed";
                foreach (var model in new object[] { isolated, metadataExtended })
                {
                    var json = KubeJsonSerializer.Serialize(model);
                    using var data = JsonDocument.Parse(json);
                    var wireSpec = data.RootElement.GetProperty("spec");
                    if (wireSpec.GetProperty("ext").GetProperty("k")[0].GetString() != "v" ||
                        wireSpec.GetProperty("custom").GetProperty("k")[0][0].GetInt32() != 17 ||
                        wireSpec.GetProperty("nestedMaps")[0].GetProperty("value").GetInt32() != 42 ||
                        wireSpec.GetProperty("external").GetProperty("n")[0].GetInt32() != 42 ||
                        wireSpec.GetProperty("matrix")[0][0].GetString() != "cell" ||
                        wireSpec.GetProperty("rows")[0][0].GetString() != "row" ||
                        wireSpec.GetProperty("lists").GetProperty("s")[0].GetString() != "abc" ||
                        KubeJsonSerializer.Deserialize(json, model.GetType()) is null)
                        throw new Exception(json);
                }

                var spec = new WidgetSpec();
                var seeds = new List<int> { 13 };
                spec.Required = new RequiredPolicy("name", seeds, seeds) { Name = "name", Items = seeds, Values = seeds };
                spec.Change();
                spec.Items[0].Secret = 123;
                spec.Numbers.Extra.Add(31);
                spec.Map["seed"].Add(456);
                spec.RecordHolder = new Holder([10, 20]);

                using var doc = JsonDocument.Parse("{\"nested\":[1,2]}");
                spec.RawElement = doc.RootElement.Clone();
                spec.RawNode = JsonNode.Parse("[\"x\",\"y\"]");
                spec.RawObject = new JsonObject { ["k"] = "v" };
                spec.RawResource = new UnstructuredObject { ApiVersion = "v1", Kind = "ConfigMap", Name = "cm-aot" };

                var partialAction = new PartialAction { Name = "deploy", Args = ["--fast"], Secret = 55 };
                var plainAction = new PlainAction { Name = "expose", Ports = [8080] };
                spec.PrimaryAction = partialAction;
                spec.SecondaryAction = plainAction;

                var extCopyable = new ExternalCopyable { Tags = ["orig"] };
                spec.CustomCopyable = extCopyable;
                var notifyCount = 0;
                spec.OnNotify = () => notifyCount++;

                var nestedExt = new Dictionary<string, object?> { ["list"] = new List<object?> { "a", 7 } };
                spec.Extra = new Dictionary<string, object?>
                {
                    ["text"] = "hello",
                    ["elem"] = doc.RootElement.Clone(),
                    ["node"] = new JsonObject { ["inner"] = "ok" },
                    ["copyable"] = new ExternalCopyable { Tags = ["ext"] },
                    ["nested"] = nestedExt
                };

                _ = new Roots.Modern().DeepCopy();
                _ = new Roots.Legacy().DeepCopyObject();
                var action = new CachedAction { Name = "run", Cache = [42] };
                var manual = new List<int> { 17 };
                var policySourceCache = new List<int> { 17 };
                spec.Action = action;
                spec.Manual.Cache = manual;
                spec.Policy.Cache = policySourceCache;
                spec.Named.Count = 19;
                spec.Scalars = [42, "x", nestedExt, extCopyable, spec.RawNode!, spec.RawElement];
                var direct = (CachedAction)action.DeepCopyObject();
                var copy = spec.DeepCopy();
                seeds.Clear();
                if (copy.Required is not { Name: "name", Items: [13], Values: [13] } ||
                    KubeJsonSerializer.Deserialize<RequiredPolicy>(KubeJsonSerializer.Serialize(copy.Required))?.Items is not [13])
                    throw new Exception("Required constructor members were shared or lost");
                if (policySourceCache is not [17] || ReferenceEquals(copy.Policy.Cache, policySourceCache))
                    throw new Exception("Positional record DeepCopyInto corrupted or aliased source Cache");
                action.Cache.Clear();
                manual.Clear();
                policySourceCache.Clear();
                if (copy.Policy.Name != "policy" || copy.Policy.Cache is not List<int> { Count: 1 } cached || cached[0] != 17 ||
                    copy.Named.Name != "named" || copy.Named.Count != 19 ||
                    copy.Stamp.Name != "stamp" || copy.Stamp.Cache is not [7] || spec.Stamp.Cache.Count != 0)
                    throw new Exception("Handwritten copy failed on a parameterized target");

                string[] names = ["a", "b"];
                string[][] matrix = [["m0", "m1"], ["m2"]];
                int[] numbers = [1];
                var labels = new List<string> { "tag" };
                var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["key"] = 2 };
                var strArrMap = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase) { ["arr"] = ["s0", "s1"] };
                object[] array = [names];
                string[] covariantRow = ["row0", "row1"];
                var typed = new WidgetSpec
                {
                    RawElement = doc.RootElement,
                    Scalars = [names, matrix, numbers, labels, counts, strArrMap, array],
                    Rows = [covariantRow]
                }.DeepCopy();
                names[0] = names[1] = "changed";
                matrix[0][1] = "changed";
                numbers[0] = 0;
                labels.Clear();
                counts.Clear();
                strArrMap["arr"][1] = "changed";
                array[0] = "changed";
                covariantRow[0] = "changed";
                if (typed.Rows![0].GetType() != typeof(string[]))
                    throw new Exception($"Covariant array type lost: {typed.Rows[0].GetType()}");
                var serialized = KubeJsonSerializer.Serialize(typed);
                if (!serialized.Contains("\"scalars\":[\"a\",\"m1\",1,\"tag\",2,\"s1\",\"b\"]") ||
                    !serialized.Contains("\"rows\":[\"row0\"]") ||
                    !serialized.Contains("\"replicas\":3"))
                    throw new Exception(serialized);

                if (direct.Cache is not [42] || copy.Action is not CachedAction { Name: "run", Cache: [42] } ||
                    copy.Manual.Cache is not List<int> { Count: 1 } values || values[0] != 17)
                    throw new Exception("Lost ignored state in inherited or handwritten copy");
                if (copy.Scalars is not [42, "x", Dictionary<string, object?> map, ExternalCopyable custom, JsonNode node, JsonElement element] ||
                    ReferenceEquals(map["list"], nestedExt["list"]) || ReferenceEquals(custom.Tags, extCopyable.Tags) ||
                    ReferenceEquals(node, spec.RawNode) || element.GetProperty("nested")[0].GetInt32() != 1)
                    throw new Exception("Converter-backed values were shared or lost");
                spec.Change();
                spec.Items[0].Secret = 0;
                spec.GenericBox.Value![0].Secret = 0;
                spec.TupleState.Entry.Secret = 0;
                spec.RecordHolder.Values.Clear();
                spec.RawObject["k"] = "mutated";
                spec.RawResource.Name = "mutated";
                partialAction.Args[0] = "mutated";
                partialAction.Secret = 0;
                plainAction.Ports[0] = 0;
                extCopyable.Tags[0] = "mutated";
                ((List<object?>)nestedExt["list"]!)[0] = "mutated";
                spec.Map.Clear();
                ((ICollection<int>)spec.Numbers).Clear();
                spec.Envelope.Stack.Pop();
                spec.Envelope.Packet.Values.Clear();

                if (!copy.Envelope.Stack.SequenceEqual([3, 2, 1]) ||
                    !copy.Envelope.Packet.Values.SequenceEqual([6, 5, 4]))
                    throw new Exception("Stack order or isolation lost");

                var empty = spec.DeepCopy();
                if (empty.Numbers.Count != 0 || empty.Map.Count != 0 || copy.Numbers.Single() != 123 ||
                    copy.Numbers.Extra.Single() != 31 || copy.Map["seed"].Last() != 456 || copy.Callback.X != 17 ||
                    copy.Before.X != 0 || spec.Before.X != 0)
                    throw new Exception("DeepCopy ran callbacks, duplicated seeds, or lost mutable state");

                if (copy.Value != 1 || copy.Count != 1 || copy.Items[0].Secret != 123 ||
                    copy.GenericBox.Value![0].Secret != 88 || copy.TupleState.Entry.Secret != 10 ||
                    !copy.RecordHolder!.Values.SequenceEqual([10, 20]))
                    throw new Exception("DeepCopy lost or shared typed state");

                if (copy.RawElement.GetProperty("nested")[0].GetInt32() != 1 ||
                    copy.RawNode![0]!.GetValue<string>() != "x" ||
                    copy.RawObject!["k"]!.GetValue<string>() != "v" ||
                    copy.RawResource!.Name != "cm-aot")
                    throw new Exception("JSON DOM or UnstructuredObject lost isolation");

                if (((PartialAction)copy.PrimaryAction!).Args[0] != "--fast" ||
                    ((PartialAction)copy.PrimaryAction!).Secret != 55 ||
                    ((PlainAction)copy.SecondaryAction!).Ports[0] != 8080 ||
                    ((ExternalCopyable)copy.CustomCopyable!).Tags[0] != "orig")
                    throw new Exception("Polymorphic or IDeepCopyable state lost isolation");

                copy.OnNotify!();
                if (notifyCount != 1)
                    throw new Exception("Delegate copy failed");

                if ((string)copy.Extra!["text"]! != "hello" ||
                    ((JsonObject)copy.Extra["node"]!)["inner"]!.GetValue<string>() != "ok" ||
                    ((ExternalCopyable)copy.Extra["copyable"]!).Tags[0] != "ext" ||
                    (string)((List<object?>)((Dictionary<string, object?>)copy.Extra["nested"]!)["list"]!)[0]! != "a")
                    throw new Exception("ExtensionData copy failed");

                // Stuffing an unsupported mutable object into [JsonExtensionData] must fail cleanly at runtime.
                spec.Extra["bad"] = new MutableNonCopyable { Value = 1 };
                try
                {
                    _ = spec.DeepCopy();
                    throw new Exception("Unsupported mutable object in ExtensionData should have thrown");
                }
                catch (InvalidOperationException) { }

                // Verify round-trip AOT serialization for both full and metadata modes.
                const string wire = """
                    {"scalars":[42,"x"],"bag":[4],"numbers":[7],"callback":{"x":17},"queue":[3,5],"stack":[8,9],
                     "primaryAction":{"kind":"partial","name":"run","args":["a"]},
                     "secondaryAction":{"kind":"plain","name":"open","ports":[443]},
                     "rawElement":{"k":1},"rawObject":{"env":"prod"},"extraKey":"extraVal"}
                    """;
                var decoded = KubeJsonSerializer.Deserialize<WidgetSpec>(wire)!;
                var decodedMetadata = KubeJsonSerializer.Deserialize<metadataApi.WidgetSpec>(wire)!;
                if (decoded.DeepCopy().Scalars is not [42, "x"] || decodedMetadata.Scalars is not [42, "x"] ||
                    decoded.Bag.Single() != 4 || decodedMetadata.Bag.Single() != 4 ||
                    decoded.Callback.X != 18 || decodedMetadata.Callback.X != 18 ||
                    !decoded.Numbers.SequenceEqual([123, 7]) || !decodedMetadata.Numbers.SequenceEqual([123, 7]) ||
                    decoded.Queue!.Peek() != 3 || decodedMetadata.Queue!.Peek() != 3 ||
                    decoded.Stack!.First() != 9 || decodedMetadata.Stack!.First() != 9 ||
                    !decoded.DeepCopy().Stack!.SequenceEqual([9, 8]) ||
                    ((PartialAction)decoded.PrimaryAction!).Args[0] != "a" ||
                    ((metadataApi.PartialAction)decodedMetadata.PrimaryAction!).Args[0] != "a" ||
                    ((PlainAction)decoded.SecondaryAction!).Ports[0] != 443 ||
                    ((metadataApi.PlainAction)decodedMetadata.SecondaryAction!).Ports[0] != 443 ||
                    decoded.RawObject!["env"]!.GetValue<string>() != "prod" ||
                    decodedMetadata.RawObject!["env"]!.GetValue<string>() != "prod" ||
                    decoded.Extra!["extraKey"]!.ToString() != "extraVal" ||
                    decodedMetadata.Extra!["extraKey"]!.ToString() != "extraVal")
                    throw new Exception("STJ contract or polymorphic/extension round-trip failed");

                foreach (var json in new[] { KubeJsonSerializer.Serialize(decoded), KubeJsonSerializer.Serialize(decodedMetadata) })
                {
                    if (!json.Contains("\"scalars\":[42,\"x\"]") || !json.Contains("\"direct\":{\"id\":23}") || !json.Contains("\"extraKey\":\"extraVal\""))
                        throw new Exception(json);
                }

                WidgetSpec.State source = new ExternalState();
                try
                {
                    source.DeepCopyInto(new ExternalState());
                    throw new Exception("Unknown subclass was silently sliced");
                }
                catch (InvalidOperationException) { }

                using var http = new HttpClient(new PodPageHandler());
                using var paginationClient = new KubernetesApiClient(http, new Uri("https://kube.mock"));
                IReader reader = paginationClient;
                var page = await reader.ListAsync<k8s.Models.V1Pod>(new() { Namespace = "ns", Limit = 16 });
                if (page.Items.Single().Metadata.Name != "pod-00" || page.ResourceVersion != "123" || page.ContinueToken != "a+/=")
                    throw new Exception("Native LIST response lost an item or page metadata");

                Console.WriteLine("verified");

                sealed class PodPageHandler : HttpMessageHandler
                {
                    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
                    {
                        if (request.RequestUri!.PathAndQuery != "/api/v1/namespaces/ns/pods?limit=16")
                            throw new Exception("Unexpected LIST request");
                        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                        {
                            Content = new StringContent("""
                                {"apiVersion":"v1","kind":"PodList","items":[{"metadata":{"name":"pod-00"}}],
                                 "metadata":{"continue":"a+/=","resourceVersion":"123"}}
                                """, System.Text.Encoding.UTF8, "application/json")
                        });
                    }
                }

                class ExternalState : WidgetSpec.State { }

                public sealed class Converted : CustomResource<ConfigSpec>
                {
                    [JsonConverter(typeof(ModeConverter))]
                    public Mode Mode { get; set; } = new();
                    [JsonConverter(typeof(WrappingModeConverter))]
                    public Mode Options { get; set; } = new();
                    public List<JsonElement> Values { get; set; } = [default];
                }
                public sealed class ConfigSpec { public JsonElement Config { get; set; } }
                public sealed class Mode
                {
                    public string Kind { get; set; } = "auto";
                    public JsonElement Raw { get; set; }
                }
                public sealed class WrappingModeConverter : JsonConverter<Mode>
                {
                    public override Mode Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
                    {
                        using var doc = JsonDocument.ParseValue(ref reader);
                        return (Mode)doc.RootElement.GetProperty("wrapped").Deserialize(options.GetTypeInfo(typeof(Mode)))!;
                    }
                    public override void Write(Utf8JsonWriter writer, Mode value, JsonSerializerOptions options)
                    {
                        writer.WriteStartObject();
                        writer.WritePropertyName("wrapped");
                        JsonSerializer.Serialize(writer, value, options.GetTypeInfo(typeof(Mode)));
                        writer.WriteEndObject();
                    }
                }
                public sealed class ModeConverter : JsonConverter<Mode>
                {
                    public override Mode Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
                        reader.TokenType == JsonTokenType.String ? new() : throw new JsonException();
                    public override void Write(Utf8JsonWriter writer, Mode value, JsonSerializerOptions options) =>
                        writer.WriteStringValue("auto");
                }
                [JsonSerializable(typeof(Converted))]
                [JsonSerializable(typeof(Mode))]
                internal partial class ApplyContext : JsonSerializerContext { }
                """");
            var log = await Run("dotnet", "publish", $"-m:{Math.Min(Environment.ProcessorCount, 2)}", "-nr:false", "--disable-build-servers",
                "-c", "Release", "-o", "native", "-warnaserror");
            Assert.DoesNotMatch(@"\bIL[23]\d{3}\b", log);
            var probe = Path.Combine(directory.FullName, "native", OperatingSystem.IsWindows() ? "Probe.exe" : "Probe");
            Assert.True(File.Exists(probe));
            Assert.False(File.Exists(Path.Combine(directory.FullName, "native", "Probe.dll")));
            Assert.Contains("verified", await Run(probe));
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        async Task<string> Run(string executable, params string[] args)
        {
            using var process = Process.Start(new ProcessStartInfo(executable, args)
            {
                WorkingDirectory = directory.FullName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            })!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw;
            }

            var log = await stdout + await stderr;
            Assert.True(process.ExitCode == 0, log);
            return log;
        }
    }
}
