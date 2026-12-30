using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Reflection;
using k8s;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using Xunit;

namespace KubeMachinery.Tests;

internal sealed record ExtraModel(string Text);

[JsonSerializable(typeof(ExtraModel))]
internal partial class ExtraJsonContext : JsonSerializerContext;

public partial class KubeMachineryTests
{
    [Fact]
    public void BuiltInsHaveFactoriesAndGeneratedJsonMetadata()
    {
        var scheme = Scheme.CreateDefault();
        var entries = scheme.AllEntries;
        var known = scheme.AllKnownTypes;
        var entities = typeof(V1Pod).Assembly.GetExportedTypes()
            .Where(t => t.Namespace == "k8s.Models" && t.IsDefined(typeof(KubernetesEntityAttribute))).ToArray();
        Assert.Equal(105, entities.Count(t => typeof(IKubernetesObject<V1ObjectMeta>).IsAssignableFrom(t)));
        Assert.Equal(97, entities.Count(t => t.Name.EndsWith("List", StringComparison.Ordinal)));
        foreach (var type in entities)
        {
            var attr = type.GetCustomAttribute<KubernetesEntityAttribute>()!;
            var gvk = new GroupVersionKind(attr.Group ?? "", attr.ApiVersion, attr.Kind);
            Assert.Equal(type, known[gvk]);
            if (typeof(IKubernetesObject<V1ObjectMeta>).IsAssignableFrom(type))
                Assert.Equal(gvk, scheme.GetGvk(type));
        }
        foreach (var (gvk, type) in known)
        {
            Assert.IsType(type, scheme.New(gvk));
            Assert.NotNull(KubeJsonContext.Default.GetTypeInfo(type));
            if (gvk.Kind is "PartialObjectMetadata" or "PartialObjectMetadataList")
                Assert.Equal("", type.GetCustomAttribute<KubernetesEntityAttribute>()!.PluralName);
        }
        Assert.Equal(176, entries.Count);
        foreach (var entry in entries)
        {
            var instance = entry.CreateInstance();
            Assert.IsType(entry.ClrType, instance);
            Assert.NotSame(instance, entry.CreateInstance());
            Assert.NotNull(KubeJsonContext.Default.GetTypeInfo(entry.ClrType));
            var json = KubeJsonSerializer.Serialize(instance, entry.ClrType);
            Assert.IsType(entry.ClrType, KubeJsonSerializer.Deserialize(json, entry.ClrType));
            if (entry.ListType is not null)
            {
                Assert.NotNull(KubeJsonContext.Default.GetTypeInfo(entry.ListType));
            }
        }
    }

    [Fact]
    public void SchemeUsesExplicitFactoriesAndReportsMissingFactories()
    {
        var gv = new GroupVersion("example.io", "v1");
        var scheme = new Scheme().AddKnownType<Memcached>();
        Assert.IsType<Memcached>(Assert.Single(scheme.AllEntries).CreateInstance());

        var custom = new Memcached();
        new SchemeBuilder(gv).Register(factory: () => custom).AddToScheme(scheme);
        Assert.Same(custom, Assert.Single(scheme.AllEntries).CreateInstance());
        scheme.AddKnownType(typeof(Memcached), gv.WithKind("Memcached"));
        var entry = Assert.Single(scheme.AllEntries);
        Assert.Contains(nameof(Memcached), Assert.Throws<InvalidOperationException>(() => entry.CreateInstance()).Message);
        scheme.AddKnownType(typeof(Memcached), entry.Gvk, factory: () => custom);
        Assert.Same(custom, Assert.Single(scheme.AllEntries).CreateInstance());
    }

    [Fact]
    public void SchemeRejectsFactoryReturningAnUnrelatedType()
    {
        var scheme = new Scheme().AddKnownType(typeof(V1Pod), new("", "v1", "Pod"), factory: () => new V1Service());
        var entry = Assert.Single(scheme.AllEntries);
        var error = Assert.Throws<InvalidOperationException>(() => entry.CreateInstance());
        Assert.Contains(nameof(V1Pod), error.Message);
        Assert.Contains(nameof(V1Service), error.Message);
    }

    [Fact]
    public void RegistrationPublishesImmutableSnapshotsAndDeduplicatesContexts()
    {
        var original = KubeJsonSerializer.DefaultOptions;
        var originalIndented = KubeJsonSerializer.IndentedOptions;
        Parallel.For(0, 16, _ => KubeJsonSerializer.RegisterTypeInfoResolver(new ExtraJsonContext()));

        var current = KubeJsonSerializer.DefaultOptions;
        var indented = KubeJsonSerializer.IndentedOptions;
        Assert.NotSame(original, current);
        Assert.NotSame(originalIndented, indented);
        Assert.False(original.TryGetTypeInfo(typeof(ExtraModel), out _));
        Assert.False(originalIndented.TryGetTypeInfo(typeof(ExtraModel), out _));
        foreach (var options in new[] { current, indented })
        {
            Assert.True(options.IsReadOnly);
            Assert.Single(options.TypeInfoResolverChain.OfType<ExtraJsonContext>());
            Assert.Same(KubeJsonContext.Default, options.TypeInfoResolverChain.Last());
            Assert.Throws<InvalidOperationException>(() => options.TypeInfoResolverChain.Clear());
        }

        KubeJsonSerializer.RegisterTypeInfoResolver(ExtraJsonContext.Default);
        Assert.Same(current, KubeJsonSerializer.DefaultOptions);
        Assert.True(KubeJsonSerializer.TryGetTypeInfo(typeof(ExtraModel), out var info));
        Assert.Same(KubeJsonSerializer.GetTypeInfo<ExtraModel>(), info);
        var model = new ExtraModel("demo");
        Assert.Equal("{\"text\":\"demo\"}", KubeJsonSerializer.Serialize(model));
        Assert.Contains("\n", KubeJsonSerializer.Serialize(model, indented: true));
        var json = KubeJsonSerializer.Serialize(model, ExtraJsonContext.Default.ExtraModel);
        Assert.Equal(model, KubeJsonSerializer.Deserialize(json, ExtraJsonContext.Default.ExtraModel));
    }

    private sealed class UnregisteredModel;

    [Fact]
    public void MissingMetadataExplainsHowToRegisterAContext()
    {
        Assert.False(KubeJsonSerializer.TryGetTypeInfo(typeof(UnregisteredModel), out var info));
        Assert.Null(info);
        var error = Assert.Throws<NotSupportedException>(() => KubeJsonSerializer.Serialize(new UnregisteredModel()));
        Assert.Contains(nameof(UnregisteredModel), error.Message);
        Assert.Contains("KubeJsonSerializer.RegisterTypeInfoResolver", error.Message);
        Assert.Throws<NotSupportedException>(() => KubeJsonSerializer.Deserialize<UnregisteredModel>("{}"));
        var boxed = Assert.Throws<NotSupportedException>(() => KubeJsonSerializer.Serialize<object>(new UnregisteredModel()));
        Assert.Contains("KubeJsonSerializer.RegisterTypeInfoResolver", boxed.Message);
    }

    [Fact]
    public void CopyPropertiesUsesGeneratedAccessorsAndCopiesNulls()
    {
        var source = new MemcachedSpec { Size = 9 };
        var target = new MemcachedSpec { Size = 1, Image = "old" };
        KubeJsonSerializer.CopyProperties(source, target);
        Assert.Equal(9, target.Size);
        Assert.Null(target.Image);
        Assert.Throws<ArgumentNullException>(() => KubeJsonSerializer.CopyProperties(null!, target));
        Assert.Throws<ArgumentNullException>(() => KubeJsonSerializer.CopyProperties(source, null!));
        Assert.Throws<ArgumentException>(() => KubeJsonSerializer.CopyProperties(source, new V1Pod()));
    }

    [Fact]
    public void CopyPropertiesRejectsTypesWithCustomConverters()
    {
        var error = Assert.Throws<NotSupportedException>(() =>
            KubeJsonSerializer.CopyProperties(new V1Status { Code = 404 }, new V1Status()));
        Assert.Contains(nameof(V1Status), error.Message);
    }

    [Fact]
    public void StatusRoundTripsNestedFieldsWithoutClientProperties()
    {
        const string json = """
            {"apiVersion":"v1","kind":"Status","metadata":{"resourceVersion":"7"},"status":"Failure",
             "message":"denied","reason":"Forbidden","code":403,"details":{"name":"sample","kind":"pods",
             "causes":[{"field":"spec","message":"invalid"}],"retryAfterSeconds":2}}
            """;
        var status = KubeJsonSerializer.Deserialize<V1Status>(json)!;
        Assert.Equal("spec", status.Details.Causes[0].Field);
        Assert.Equal("7", status.Metadata.ResourceVersion);
        var output = KubeJsonSerializer.Serialize(status);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(output)), output);
        Assert.Equal(output, KubeJsonSerializer.Serialize(status, KubeJsonContext.Default.V1Status));
        Assert.Equal("{\"code\":404}", KubeJsonSerializer.Serialize(
            KubeJsonSerializer.Deserialize<V1Status>("""{"CODE":404,"hasObject":true}""")));
    }

    [Fact]
    public void MetadataDeepCopyIsolatesNestedCollectionsAndManagedFields()
    {
        var fields = new JsonObject { ["f:spec"] = new JsonObject() };
        var source = new V1ObjectMeta
        {
            Name = "sample", Uid = "123", NamespaceProperty = "default", Generation = 3,
            Labels = new Dictionary<string, string> { ["app"] = "demo" },
            Annotations = new Dictionary<string, string> { ["key"] = "value" },
            Finalizers = ["finalizer"],
            OwnerReferences = [new V1OwnerReference { Name = "parent", Controller = true }],
            ManagedFields = [new V1ManagedFieldsEntry { FieldsV1 = fields, Manager = "test" }]
        };

        var copy = KubeDeepCopyHelper.DeepCopy(source);
        Assert.Equal(KubeJsonSerializer.Serialize(source), KubeJsonSerializer.Serialize(copy));
        copy.Labels.Clear();
        copy.Annotations.Clear();
        copy.Finalizers.Clear();
        copy.OwnerReferences[0].Name = "other";
        copy.ManagedFields[0].Manager = "other";
        ((JsonObject)copy.ManagedFields[0].FieldsV1)["f:spec"]!["changed"] = true;
        Assert.Single(source.Labels);
        Assert.Single(source.Annotations);
        Assert.Single(source.Finalizers);
        Assert.Equal("parent", source.OwnerReferences[0].Name);
        Assert.Equal("test", source.ManagedFields[0].Manager);
        Assert.Empty(fields["f:spec"]!.AsObject());
        Assert.Null(KubeDeepCopyHelper.DeepCopy((V1ObjectMeta?)null));
    }

    [Fact]
    public void DeepCopyPreservesConditionsPortsAndQuantities()
    {
        var condition = new V1Condition { Type = "Ready", Status = "True", ObservedGeneration = 3, LastTransitionTime = DateTime.UnixEpoch };
        var copy = KubeDeepCopyHelper.DeepCopy(condition);
        Assert.NotSame(condition, copy);
        Assert.Equal(KubeJsonSerializer.Serialize(condition), KubeJsonSerializer.Serialize(copy));
        foreach (IntOrString port in new IntOrString[] { 8080, "web" })
        {
            var portCopy = KubeDeepCopyHelper.DeepCopy(port);
            Assert.NotSame(port, portCopy);
            Assert.Equal(port.Value, portCopy.Value);
        }

        foreach (var text in new[] { "250m", "1Gi", "1.2e3", "1.23e30" })
        {
            var quantity = new ResourceQuantity(text);
            var quantityCopy = KubeDeepCopyHelper.DeepCopy(quantity);
            Assert.NotSame(quantity, quantityCopy);
            Assert.Equal(quantity, quantityCopy);
            Assert.Equal(quantity.Format, quantityCopy.Format);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void YamlPreservesStringTypesAndSpecialCharacters(bool quoteNecessaryStrings)
    {
        string[] strings = ["true", "FALSE", "Yes", "no", "on", "OFF", "null", "~", "3", "-1.2e4",
            "01", "", " before", "after ", "a: b", "#", "{}", "[]", ",", "&", "*", "!", "|", ">",
            "'", "\"", "%", "@", "`", "line1\nline2\n", "windows\r\nlines", "---", "..."];
        var yaml = KubeYamlSerializer.Serialize(strings, quoteNecessaryStrings);
        Assert.Equal(strings, KubeYamlSerializer.Deserialize<string[]>(yaml));
        Assert.Contains("\"3\"", KubeYamlSerializer.JsonToYaml("""{"version":"3"}""", true));
    }

    [Fact]
    public void YamlWritesNonFiniteNumbersAsPlainScalars()
    {
        object[] numbers = [double.NaN, double.PositiveInfinity, double.NegativeInfinity,
            float.NaN, float.PositiveInfinity, float.NegativeInfinity];
        Assert.Equal("- .nan\n- .inf\n- -.inf\n- .nan\n- .inf\n- -.inf",
            KubeYamlSerializer.Serialize(numbers).Trim().ReplaceLineEndings("\n"));
    }

    private sealed class StringMap(Dictionary<string, string> values) : IReadOnlyDictionary<string, string>
    {
        public int Count => values.Count;
        public IEnumerable<string> Keys => values.Keys;
        public IEnumerable<string> Values => values.Values;
        public string this[string key] => values[key];
        public bool ContainsKey(string key) => values.ContainsKey(key);
        public bool TryGetValue(string key, out string value) => values.TryGetValue(key, out value!);
        public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => values.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void YamlWritesReadOnlyStringMapsAndConvertsNonStringKeys()
    {
        var graph = new Dictionary<decimal, StringMap> { [1.5m] = new(new() { ["label"] = "true" }) };
        var yaml = KubeYamlSerializer.Serialize(graph);
        var expected = JsonNode.Parse("""{"1.5":{"label":"true"}}""");
        Assert.True(JsonNode.DeepEquals(expected, KubeYamlSerializer.Deserialize<JsonNode>(yaml)), yaml);
    }

    [Fact]
    public void YamlRejectsCyclicPlainGraphs()
    {
        var graph = new List<object>();
        graph.Add(graph);
        Assert.Throws<JsonException>(() => KubeYamlSerializer.Serialize(graph));
    }

    [Fact]
    public void YamlWritesPlainGraphsAndJsonNodesWithoutRegisteredDictionaryMetadata()
    {
        var graph = new Dictionary<string, object?>
        {
            ["apiVersion"] = "v1", ["omit"] = null,
            ["items"] = new object?[] { 3, false, null, new JsonObject { ["port"] = 8080 },
                new Dictionary<string, string> { ["true"] = "yes" } }
        };
        var yaml = KubeYamlSerializer.Serialize(graph, typeof(object));
        Assert.Equal(yaml, KubeYamlSerializer.Serialize(graph));
        Assert.DoesNotContain("omit", yaml);
        var expected = JsonNode.Parse("""{"apiVersion":"v1","items":[3,false,null,{"port":8080},{"true":"yes"}]}""");
        Assert.True(JsonNode.DeepEquals(expected, KubeYamlSerializer.Deserialize<JsonNode>(yaml)));
        Assert.Equal(yaml, KubeYamlSerializer.Serialize(expected));
    }
}
