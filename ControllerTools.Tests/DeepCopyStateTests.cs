using ControllerTools.DeepCopy;
using Xunit;

namespace ControllerTools.Tests;

public sealed class DeepCopyStateTests
{
    private const string Root = """
        using System.Text.Json.Serialization;
        using System.Text.Json.Nodes;
        using KubeMachinery.Schema;
        namespace T;
        public partial class Widget : CustomResource<Spec> { }

        """;

    private static string Generate(string source, GenerationMode mode) =>
        string.Join('\n', new DeepCopyGenerator(new() { Mode = mode })
            .Generate(GeneratedCode.Load(Root + source)).Select(f => f.Content));

    [Theory]
    [InlineData("private State? Inner { get; } public Spec() { } public Spec(int n) => Inner = new Derived { N = n };")]
    [InlineData("private State Inner { get; } = new(); public Spec() { } public Spec(int n) { this.Inner = new Derived { N = n }; }")]
    [InlineData("private readonly State? Inner; public Spec() { if (DateTime.Now.Day == 2) Inner = new(); }")]
    [InlineData("private readonly State Inner = new(); public Spec(int n) => Inner = new Derived(); public Spec() { }")]
    [InlineData("private List<int>? Inner { get; } public Spec() { } public Spec(int n) => Inner = [n];")]
    [InlineData("private State Inner { get; } = Create(); private static State Create() => new Derived();")]
    [InlineData("private readonly List<int>? Inner; public Spec() { } public Spec(int n) { ref var slot = ref Inner; slot = [n]; }")]
    [InlineData("private readonly List<int>? Inner; public Spec() { List<int>? x = null; ref var slot = ref x; slot = ref Inner; slot = [7]; }")]
    [InlineData("private readonly List<int>? Inner; public Spec() => Set(out Inner); static void Set(out List<int>? x) => x = [7];")]
    [InlineData("private readonly List<int>? Inner; public Spec() => Set(ref Inner); static void Set(ref List<int>? x) => x = [7];")]
    public void ReadOnlyTargetsRequireStableConstruction(string declaration)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Generate($$"""
            public partial class Spec { {{declaration}} }
            public partial class State { public int X { get; set; } }
            public partial class Derived : State { public int N { get; set; } }
            """, GenerationMode.Full));
        Assert.Contains("Inner", error.Message);
    }

    [Fact]
    public void ConstructorInitializedStateIsIndependentAndMissingTargetThrows()
    {
        using var code = GeneratedCode.Build(Root + """
            public partial class Spec
            {
                public Spec() { Inner = new State(); }
                public State? Inner { get; }
                public State? Empty { get; }
            }
            public partial class State { public int N { get; set; } }
            """);
        dynamic source = code.New("T.Spec");
        source.Inner.N = 42;
        dynamic copy = source.DeepCopy();
        source.Inner.N++;
        Assert.Equal(42, (int)copy.Inner.N);
        Assert.Null((object?)copy.Empty);
        var empty = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(code.Type("T.Spec"));
        Assert.Throws<InvalidOperationException>(() => { source.DeepCopyInto((dynamic)empty); });
    }

    [Theory]
    [InlineData("List<(int N, string Value)?>")]
    [InlineData("List<JsonObject>")]
    [InlineData("JsonArray")]
    [InlineData("JsonNode")]
    [InlineData("List<Dictionary<string, Child[]>>")]
    public void FallbackValidatesTransitiveState(string memberType)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Generate($$"""
            public partial class Spec { public Wrapper Data { get; set; } = new(); }
            public class Wrapper { public Wrapper() => Next = null; public Wrapper? Next { get; set; } public {{memberType}}? Items { get; set; } }
            public class Child { [JsonIgnore] public int Secret { get; set; } }
            """, GenerationMode.Full));
        Assert.Contains("would lose state", error.Message);
    }

    [Theory]
    [InlineData("struct")]
    [InlineData("record")]
    public void MemberwiseCopiesPreserveExplicitInitValuesAndDetachWritableLists(string kind)
    {
        using var code = GeneratedCode.Build(Root + $$"""
            public interface IState { int Version { get; init; } List<int> Items { get; set; } }
            public partial {{kind}} Spec : IState
            {
                public Spec() { }
                int IState.Version { get; init; } = 3;
                List<int> IState.Items { get; set; } = [42];
                public int Version => ((IState)this).Version;
                public List<int> Items => ((IState)this).Items;
            }
            """);
        dynamic source = code.New("T.Spec");
        dynamic copy = source.DeepCopy();
        source.Items.Clear();
        Assert.Equal(3, (int)copy.Version);
        Assert.Equal(42, (int)copy.Items[0]);
    }

    [Theory]
    [InlineData("public partial class Spec : IA, IB")]
    [InlineData("public partial class Spec : Base { } public class Base : IA, IB")]
    public void ExplicitInterfaceSlotsAreCopiedSeparately(string declaration)
    {
        using var code = GeneratedCode.Build(Root + $$"""
            public interface IA { int Value { get; set; } List<int> Items { get; } }
            public interface IB { int Value { get; set; } }
            {{declaration}}
            {
                int IA.Value { get; set; }
                int IB.Value { get; set; }
                List<int> IA.Items { get; } = [];
                public void Change(int n) { ((IA)this).Value = n; ((IB)this).Value = n + 1; ((IA)this).Items.Add(n); }
                public string Read() => $"{((IA)this).Value}/{((IB)this).Value}/{((IA)this).Items.Count}";
            }
            """);
        dynamic source = code.New("T.Spec");
        source.Change(42);
        dynamic copy = source.DeepCopy();
        source.Change(0);
        Assert.Equal("42/43/1", (string)copy.Read());
    }

    [Theory]
    [InlineData("class", "int")]
    [InlineData("record", "List<int>")]
    [InlineData("struct", "List<int>")]
    public void ExplicitInitStateMustBeRestorable(string kind, string type)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Generate($$"""
            public interface IState { {{type}} Value { get; init; } }
            public partial {{kind}} Spec : IState { {{type}} IState.Value { get; init; } }
            """, GenerationMode.Full));
        Assert.Contains("explicit interface", error.Message);
    }

    [Theory]
    [InlineData("RequiresDynamicCode", "public Payload DeepCopy() => new();", false)]
    [InlineData("RequiresUnreferencedCode", "public Payload DeepCopy() => new();", false)]
    [InlineData("RequiresDynamicCode", "public void DeepCopyInto(Payload target) { }", false)]
    [InlineData("RequiresUnreferencedCode", "public object DeepCopyObject() => new Payload();", false)]
    [InlineData("RequiresDynamicCode", "public Payload DeepCopy() => new();", true)]
    [InlineData("RequiresUnreferencedCode", "object IDeepCopyable.DeepCopyObject() => new Payload();", false)]
    public void RejectsUnsafeCopyMethodsBeforeEmission(string attribute, string method, bool onType)
    {
        var annotation = $"[System.Diagnostics.CodeAnalysis.{attribute}(\"unsafe\")]";
        var contract = method.Contains("DeepCopyObject", StringComparison.Ordinal) ? ": IDeepCopyable" : "";
        var error = Assert.Throws<InvalidOperationException>(() => Generate($$"""
            public partial class Spec { public Payload Data { get; set; } = new Payload(); }
            {{(onType ? annotation : "")}}
            public class Payload {{contract}} { {{(onType ? "" : annotation)}} {{method}} }
            """, GenerationMode.Full));
        Assert.Contains("Native AOT", error.Message);
        Assert.Contains(attribute, error.Message);
        Assert.Contains("Payload", error.Message);
    }

    [Theory]
    [InlineData("public Wrapper() { Text = \"default\"; }")]
    [InlineData("public Wrapper() => Setup(); void Setup() => Text = \"default\";")]
    [InlineData("public Wrapper() : this(1) { } private Wrapper(int n) => Text = n.ToString();")]
    [InlineData("[JsonConstructor] public Wrapper(string? text) => Text = text ?? \"default\";")]
    [InlineData("[JsonConstructor] public Wrapper(string? text) { text ??= \"default\"; Text = text; }")]
    [InlineData("[JsonConstructor] public Wrapper(string? text) { text += \"!\"; Text = text; }")]
    [InlineData("[JsonConstructor] public Wrapper(string? text) { Text = text; text = \"!\"; }")]
    [InlineData("[JsonConstructor] public Wrapper(string? text) { ref var alias = ref text; alias = \"!\"; Text = text; }")]
    [InlineData("[JsonConstructor] public Wrapper(string? text) { Set(out text); Text = text; } static void Set(out string? x) => x = \"!\";")]
    [InlineData("[JsonConstructor] public Wrapper(string? text) { if (text != null) Text = text; }")]
    [InlineData("[JsonConstructor] public Wrapper(string? text) { Text = text; Text = null; }")]
    public void JsonFallbackRejectsConstructorValuesRestoredForOmittedNulls(string constructor)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Generate($$"""
            public partial class Spec { public Wrapper? Data { get; set; } }
            public class Wrapper { public string? Text { get; set; } {{constructor}} }
            """, GenerationMode.Full));
        Assert.Contains("Wrapper.Text", error.Message);
        Assert.Contains("would lose state", error.Message);
    }

    [Theory]
    [InlineData("[JsonInclude] public string? Text; public Wrapper() => Fill(out Text); static void Fill(out string? v) => v = \"x\";")]
    [InlineData("[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int Text { get; set; } public Wrapper() => Text = 42;")]
    [InlineData("public int Text { get; } [JsonConstructor] public Wrapper(int text) { text++; Text = text; }")]
    [InlineData("public int Text { get; } [JsonConstructor] public Wrapper(int text) { Change(ref text); Text = text; } static void Change(ref int v) => v--;")]
    public void FallbackValuesMustSurviveConstructorWrites(string state)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Generate($$"""
            public partial class Spec { public Wrapper? Data { get; set; } }
            public class Wrapper { {{state}} }
            """, GenerationMode.Full));
        Assert.Contains("Wrapper.Text", error.Message);
        Assert.Contains("would lose state", error.Message);
    }

    [Theory]
    [InlineData("class Wrapper { public int Text { get; set; } [JsonConstructor] public Wrapper(int text) { } }")]
    [InlineData("class Wrapper(int text) { public int Text { get; set; } = text + 1; }")]
    [InlineData("class Wrapper { public List<int> Items { get; set; } [JsonConstructor] public Wrapper(List<int> items) { items.Clear(); Items = items; } }")]
    [InlineData("class Wrapper { public int X { get; set; } public int Y { get; set; } public Wrapper(int x, int y) { X = y; Y = x; } }")]
    [InlineData("class Wrapper(int text) { public int Text { get; set; } = text; public int Other { get; set; } = text + 1; }")]
    public void JsonConstructorMustForwardEveryBoundValue(string declaration)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Generate($$"""
            public partial class Spec { public Wrapper? Value { get; set; } }
            public {{declaration}}
            """, GenerationMode.Full));
        Assert.Contains("would lose state", error.Message);
    }

    [Theory]
    [InlineData("Append(data)")]
    [InlineData("data[0]")]
    [InlineData("data.Count + 1")]
    public void PrimarySeedsCannotBePassedToOtherExpressions(string expression)
    {
        var source = $$"""
            public partial class Spec { public Holder? H { get; set; } }
            public partial class Holder(List<int> data)
            {
                public List<int> Data { get; set; } = data;
                public int Other { get; set; } = {{expression}};
                static int Append(List<int> value) { value.Add(1); return value.Count; }
            }
            """;
        Assert.Throws<InvalidOperationException>(() => Generate(source, GenerationMode.Full));
    }

    [Theory]
    [InlineData("class Wrapper(int text) { [JsonPropertyName(\"label\")] public int Text { get; set; } = text; }")]
    [InlineData("class Wrapper { readonly int _text; public int Text => _text; public Wrapper(int text) => _text = text; }")]
    [InlineData("class Wrapper(int text) { public int Text { get; set; } = text; public string? Other { get; set; } = \"default\"; }")]
    [InlineData("class Wrapper(int text) { public int Text { get; set; } = text; public int Other => Text + 1; }")]
    [InlineData("record Wrapper(int Text);")]
    public void DirectConstructorForwardingIsLossless(string declaration) =>
        Generate("public partial class Spec { public Wrapper? Value { get; set; } } public " + declaration, GenerationMode.Full);

    [Fact]
    public void FallbackAcceptsUnmodifiedForwardedParameters()
    {
        Generate("""
            public partial class Spec { public Wrapper? Data { get; set; } }
            public class Wrapper
            {
                [JsonConstructor] public Wrapper(string? text) => Text = text;
                public string? Text { get; set; }
            }
            """, GenerationMode.Full);
    }

    [Fact]
    public void OnlyTheDeserializationConstructorDeterminesOmittedValues()
    {
        Generate("""
            public partial class Spec { public Wrapper? Data { get; set; } }
            public class Wrapper
            {
                public Wrapper() { Count = 0; }
                public Wrapper(string value) { Text = value; }
                public string? Text { get; set; }
                [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int Count { get; set; }
            }
            """, GenerationMode.Full);
    }

    [Theory]
    [InlineData("public override int Version { get; set; }")]
    [InlineData("private int version; public override int Version { get => version; set => version = value; }")]
    [InlineData("private int version; public override int Version { get => base.Version; set => version = value; }")]
    public void RejectsOverridesThatHideVirtualAutoPropertyStorage(string declaration)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Generate($$"""
            public partial class Spec { public Other? Value { get; set; } }
            public partial class Parent { public virtual int Version { get; set; } }
            public partial class Other : Parent
            {
                {{declaration}}
                public int BaseVersion { get => base.Version; set => base.Version = value; }
            }
            """, GenerationMode.Full));
        Assert.Contains("Parent.Version", error.Message);
        Assert.Contains("without reflection", error.Message);
    }

    [Theory]
    [InlineData("[JsonIgnore] public int Hidden { [System.Diagnostics.CodeAnalysis.RequiresDynamicCode(\"unsafe\")] get; set; }")]
    [InlineData("[System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(\"unsafe\")] private Spec() { } [JsonConstructor] public Spec(int n) => N = n; public int N { get; set; }")]
    public void UnsafeCopyOnlyCallsAreRejectedInFullMode(string members)
    {
        var source = $"public partial class Spec {{ {members} }}";
        Generate(source, GenerationMode.Metadata);
        Assert.Contains("Native AOT", Assert.Throws<InvalidOperationException>(() => Generate(source, GenerationMode.Full)).Message);
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("")]
    public void IntermediateOverrideCannotHideBaseStorage(string modifier)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Generate($$"""
            public class Parent { public virtual int Version { get; set; } }
            public class Middle : Parent
            {
                public override int Version { get; set; }
                public void Set(int n) => base.Version = n;
                public int Read() => base.Version;
            }
            public {{modifier}} class Spec : Middle { }
            """, GenerationMode.Full));
        Assert.Contains("Parent.Version", error.Message);
        Assert.Contains("Middle.Version", error.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData(": IDeepCopyable")]
    public void InheritedObjectCopyPreservesIgnoredDerivedState(string contract)
    {
        using var code = GeneratedCode.Build(Root + $$"""
            public partial class Spec { public Base? Value { get; set; } }
            [JsonPolymorphic, JsonDerivedType(typeof(Derived), "d")]
            public abstract partial class Base {{contract}} { public int N { get; set; } }
            public class Derived : Base { [JsonIgnore] public List<int> Cache { get; set; } = []; }
            """);
        dynamic source = code.New("T.Derived");
        source.N = 17;
        source.Cache.Add(42);
        dynamic holder = code.New("T.Spec");
        holder.Value = source;
        dynamic direct = source.DeepCopyObject();
        dynamic nested = holder.DeepCopy().Value;
        source.Cache.Clear();
        Assert.Equal(17, (int)direct.N);
        Assert.Equal([42], (List<int>)direct.Cache);
        Assert.Equal([42], (List<int>)nested.Cache);
    }

    [Theory]
    [InlineData("record Policy(string Name)", "")]
    [InlineData("class Policy(string name)", "public string Name { get; } = name;")]
    [InlineData("class Policy", "public Policy(string name) => Name = name; public string Name { get; }")]
    public void HandwrittenIntoConstructsParameterizedTarget(string declaration, string members)
    {
        using var code = GeneratedCode.Build(Root + $$"""
            public partial class Spec { public Policy? Policy { get; set; } }
            public partial {{declaration}}
            {
                {{members}}
                [JsonIgnore] public object? Cache { get; set; } = new List<int>();
                public void DeepCopyInto(Policy target)
                {
                    var dest = (List<int>)target.Cache!;
                    dest.Clear();
                    dest.AddRange((List<int>)Cache!);
                }
            }
            """);
        dynamic source = code.New("T.Policy", "policy");
        source.Cache = new List<int> { 42 };
        dynamic copy = source.DeepCopy();
        Assert.Equal([42], (List<int>)source.Cache);
        Assert.Equal([42], (List<int>)copy.Cache);
        Assert.False(ReferenceEquals(source.Cache, copy.Cache));
        source.Cache.Clear();
        Assert.Equal("policy", (string)copy.Name);
        Assert.Equal([42], (List<int>)copy.Cache);
    }

    [Fact]
    public void HandwrittenIntoRunsOnIndependentRecordStructTarget()
    {
        using var code = GeneratedCode.Build(Root + """
            public partial record struct Spec(string Name)
            {
                [JsonIgnore] public object? Cache { get; set; } = new List<int>();
                public void DeepCopyInto(Spec target) => ((List<int>)target.Cache!).Add(17);
            }
            """);
        dynamic source = code.New("T.Spec", "policy");
        source.Cache.Add(42);
        dynamic copy = source.DeepCopy();
        Assert.Equal("policy", (string)copy.Name);
        Assert.Equal([42], (List<int>)source.Cache);
        Assert.Equal([42, 17], (List<int>)copy.Cache);
    }

    [Theory]
    [InlineData("public void DeepCopyInto(Spec target) => target.Cache = new List<int>((List<int>)Cache!);")]
    [InlineData("public Spec DeepCopy() => new() { Cache = new List<int>((List<int>)Cache!) };")]
    public void HandwrittenCopyOwnsIgnoredObjectState(string method)
    {
        using var code = GeneratedCode.Build(Root + $$"""
            public partial class Spec
            {
                [JsonIgnore] public object? Cache { get; set; }
                {{method}}
            }
            """);
        dynamic source = code.New("T.Spec");
        source.Cache = new List<int> { 42 };
        dynamic copy = source.DeepCopyObject();
        source.Cache.Clear();
        Assert.Equal([42], (List<int>)copy.Cache);
    }

    [Theory]
    [InlineData("kubebuilder:object:generate")]
    [InlineData("k8s:deepcopy-gen")]
    public void ExplicitRootEnablesCopyDespitePackageOptOut(string package)
    {
        using var code = GeneratedCode.Build($$"""
            // +{{package}}=false

            using KubeMachinery.Annotations;
            namespace T;
            // +kubebuilder:object:root=true
            public partial class Modern { }
            // +k8s:deepcopy-gen:interfaces=k8s.io/apimachinery/pkg/runtime.Object
            public partial class Legacy { }
            [KubebuilderObject(Root = true)]
            public partial class AttributeRoot { }
            // +kubebuilder:object:root=true
            // +k8s:deepcopy-gen=false
            public partial class Disabled { }
            // +kubebuilder:object:root=true
            // +k8s:deepcopy-gen=true
            // +kubebuilder:object:generate=false
            public partial class ModernDisabled { }
            """);
        Assert.NotNull(code.Type("T.Modern").GetMethod("DeepCopy"));
        Assert.NotNull(code.Type("T.Legacy").GetMethod("DeepCopy"));
        Assert.NotNull(code.Type("T.AttributeRoot").GetMethod("DeepCopy"));
        Assert.Null(code.Type("T.Disabled").GetMethod("DeepCopy"));
        Assert.Null(code.Type("T.ModernDisabled").GetMethod("DeepCopy"));
    }

    [Fact]
    public void ConvertedObjectSlotsKeepNestedValuesIndependent()
    {
        using var code = GeneratedCode.Build(Root + """
            public partial class Spec
            {
                [JsonConverter(typeof(Converter<List<object>>))]
                public List<object>? Items { get; set; }
                [JsonConverter(typeof(Converter<List<object[]>>))]
                public List<object[]>? Rows { get; set; }
                [JsonConverter(typeof(Converter<Dictionary<string, (object, object[])>>))]
                public Dictionary<string, (object Value, object[] Others)>? Map { get; set; }
            }
            public class Converter<T> : JsonConverter<T>
            {
                public override T Read(ref System.Text.Json.Utf8JsonReader reader, Type type, System.Text.Json.JsonSerializerOptions options) => throw new NotSupportedException();
                public override void Write(System.Text.Json.Utf8JsonWriter writer, T value, System.Text.Json.JsonSerializerOptions options) => throw new NotSupportedException();
            }
            """);
        dynamic source = code.New("T.Spec");
        var nested = new List<object> { 42 };
        var names = new[] { "a", "b" };
        var numbers = new[] { 1, 2 };
        var labels = new List<string> { "label" };
        var mapValues = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["key"] = 3 };
        var mapArrays = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase) { ["arr"] = ["x", "y"] };
        string[][] jagged = [["j1", "j2"], ["j3"]];
        var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "tag" };
        object[] values = [names, numbers, labels, mapValues, new object[] { labels }, tags, mapArrays, jagged];
        source.Items = new List<object> { names, mapArrays, jagged };
        var firstCopy = source.DeepCopy();
        Assert.IsType<string[]>((object)firstCopy.Items[0]);
        Assert.IsType<Dictionary<string, string[]>>((object)firstCopy.Items[1]);
        Assert.IsType<string[][]>((object)firstCopy.Items[2]);

        string[] covariantRow = ["r1", "r2"];
        source.Rows = new List<object[]> { covariantRow };
        source.Items = new List<object> { nested, "x", values };
        source.Map = new Dictionary<string, (object, object[])> { ["key"] = (nested, [nested]) };
        dynamic copy = source.DeepCopy();
        nested.Clear();
        covariantRow[0] = "mutated";
        mapArrays["arr"][0] = "mutated";
        jagged[0][0] = "mutated";

        var copiedRow = Assert.IsType<string[]>((object)copy.Rows[0]);
        Assert.Equal(["r1", "r2"], copiedRow);
        Assert.Equal(42, (int)copy.Items[0][0]);
        Assert.Equal("x", (string)copy.Items[1]);
        var cloned = Assert.IsType<object[]>((object)copy.Items[2]);
        Assert.NotSame(values, cloned);
        for (var i = 0; i < values.Length; i++)
        {
            Assert.Equal(values[i].GetType(), cloned[i].GetType());
            Assert.NotSame(values[i], cloned[i]);
        }
        Assert.Equal(3, ((Dictionary<string, int>)cloned[3])["KEY"]);
        Assert.NotSame(labels, ((object[])cloned[4])[0]);
        Assert.Same(tags.Comparer, ((HashSet<string>)cloned[5]).Comparer);
        Assert.Equal(["x", "y"], ((Dictionary<string, string[]>)cloned[6])["ARR"]);
        Assert.Equal("j1", ((string[][])cloned[7])[0][0]);
        var map = (Dictionary<string, (object Value, object[] Others)>)copy.Map;
        Assert.Equal([42], (List<object>)map["key"].Value);
        Assert.Equal([42], (List<object>)map["key"].Others[0]);
    }

    [Fact]
    public void InheritedObjectCopyRejectsUnreachableIgnoredState()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Generate("""
            public partial class Spec { public Base? Value { get; set; } }
            [JsonPolymorphic, JsonDerivedType(typeof(Derived), "d")]
            public abstract partial class Base { }
            public class Derived : Base { [JsonIgnore] public List<int> Cache { get; private set; } = []; }
            """, GenerationMode.Full));
        Assert.Contains("would lose state", error.Message);
        Assert.Contains("Cache", error.Message);
    }
}
