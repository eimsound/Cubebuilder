using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using k8s;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using Xunit;
using YamlDotNet.Core;

namespace KubeMachinery.Tests;

internal sealed record LazyModel(int Id);

[JsonSerializable(typeof(LazyModel))]
internal partial class LazyJsonContext : JsonSerializerContext;

public partial class KubeMachineryTests
{
    [Fact]
    public void AdditionalWireTypesHaveGeneratedMetadata()
    {
        Assert.False(JsonSerializer.IsReflectionEnabledByDefault);
        Type[] types = [
            typeof(V1Scale), typeof(V1ScaleSpec), typeof(V1ScaleStatus), typeof(V1TokenReview), typeof(V1TokenReviewSpec),
            typeof(V1TokenReviewStatus), typeof(V1UserInfo), typeof(V1SubjectAccessReview), typeof(V1SubjectAccessReviewSpec),
            typeof(V1SubjectAccessReviewStatus), typeof(V1NonResourceAttributes), typeof(V1ResourceAttributes),
            typeof(V1EndpointSlice), typeof(V1Eviction), typeof(Guid), typeof(byte[]), typeof(UnstructuredObject),
            typeof(List<UnstructuredObject>), typeof(V1PodList), typeof(V1ServiceList), typeof(V1ConfigMapList),
            typeof(V1SecretList), typeof(V1ServiceAccountList), typeof(V1PersistentVolumeClaimList), typeof(V1EndpointsList),
            typeof(Corev1EventList), typeof(Eventsv1EventList), typeof(V1ReplicationControllerList), typeof(V1LimitRangeList),
            typeof(V1ResourceQuotaList), typeof(V1NamespaceList), typeof(V1NodeList), typeof(V1PersistentVolumeList),
            typeof(V1DeploymentList), typeof(V1ReplicaSetList), typeof(V1StatefulSetList), typeof(V1DaemonSetList),
            typeof(V1JobList), typeof(V1CronJobList), typeof(V1IngressList), typeof(V1NetworkPolicyList),
            typeof(V1IngressClassList), typeof(V1RoleList), typeof(V1RoleBindingList), typeof(V1ClusterRoleList),
            typeof(V1ClusterRoleBindingList), typeof(V1LeaseList), typeof(V1PodDisruptionBudgetList),
            typeof(V2HorizontalPodAutoscalerList), typeof(V1StorageClassList), typeof(V1CustomResourceDefinitionList),
            typeof(V1MutatingWebhookConfigurationList), typeof(V1ValidatingWebhookConfigurationList), typeof(V1EndpointSliceList)
        ];
        Assert.All(types, type => Assert.NotNull(KubeJsonContext.Default.GetTypeInfo(type)));
        var list = KubeJsonSerializer.Deserialize<V1PodList>("""{"items":[{"metadata":{"name":"web"}}]}""");
        Assert.Equal("web", Assert.Single(list!.Items).Metadata.Name);
    }

    private sealed class LateResolver : IJsonTypeInfoResolver
    {
        public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options)
        {
            if (type == typeof(LazyModel)) KubeJsonSerializer.RegisterTypeInfoResolver(LazyJsonContext.Default);
            return null;
        }
    }

    [Fact]
    public void CombinedResolversUseReferenceIdentityAndMissRetriesWithFreshOptions()
    {
        var first = JsonTypeInfoResolver.Combine(new LateResolver(), new LateResolver());
        var second = JsonTypeInfoResolver.Combine(new LateResolver(), new LateResolver());
        KubeJsonSerializer.RegisterTypeInfoResolver(first);
        var before = KubeJsonSerializer.DefaultOptions;
        KubeJsonSerializer.RegisterTypeInfoResolver(first);
        Assert.Same(before, KubeJsonSerializer.DefaultOptions);
        KubeJsonSerializer.RegisterTypeInfoResolver(second);
        Assert.NotSame(before, KubeJsonSerializer.DefaultOptions);
        Assert.Contains("\"id\": 7", KubeJsonSerializer.Serialize(new LazyModel(7), indented: true));
    }

    [Fact]
    public void SerializationUsesRuntimeMetadataAndHandlesBoxedNull()
    {
        IKubernetesObject<V1ObjectMeta> obj = new Memcached { Spec = new() { Size = 7 } };
        CustomResource resource = (CustomResource)obj;
        Assert.Contains("\"size\":7", KubeJsonSerializer.Serialize(obj));
        Assert.Contains("\"size\":7", KubeJsonSerializer.Serialize(resource));
        Assert.Contains("size: 7", KubeYamlSerializer.Serialize(obj));
        Assert.Contains("size: 7", KubeYamlSerializer.Serialize(resource));
        Assert.Equal("42", KubeJsonSerializer.Serialize<JsonNode>(JsonValue.Create(42)!));
        Assert.Equal("null", KubeJsonSerializer.Serialize<object?>(null));
        Assert.Equal("null", KubeJsonSerializer.Serialize(null, typeof(object)));
    }

    [Fact]
    public void MetadataIsReadOnlyUntilMutatedAndPreservesUnknownFields()
    {
        var obj = new UnstructuredObject();
        Assert.Null(obj.Metadata.Name);
        Assert.False(FinalizerHelper.ContainsFinalizer(obj, "x"));
        Assert.Equal("{}", KubeJsonSerializer.Serialize(obj));
        const string json = """{"metadata":{"name":"x","extra":{"x":null},"labels":{"a":"b"}},"spec":{"custom":42}}""";
        obj = UnstructuredObject.FromJson(json);
        var typed = obj.Metadata;
        Assert.Equal("x", typed.Name);
        Assert.Equal(json, obj.ToJson());
        typed.Labels["a"] = "typed";
        Assert.Equal("typed", obj.Content["metadata"]!["labels"]!["a"]!.GetValue<string>());
        obj.Content["metadata"]!["labels"] = new JsonObject { ["a"] = "raw" };
        Assert.Equal("raw", obj.Metadata.Labels["a"]);
        obj.SetNestedValue("next", "metadata", "name");
        Assert.Equal("next", obj.Metadata.Name);
        obj.Metadata.Labels = new Dictionary<string, string> { ["app"] = "web" };
        Assert.Equal("web", obj.Labels["app"]);
        Assert.True(obj.GetNestedObject("metadata", "extra")!.ContainsKey("x"));
        var raw = obj.Content["metadata"]!;
        typed.Name = "old";
        typed.Labels["new"] = "value";
        raw["name"] = "latest";
        raw["labels"]!["app"] = "raw";
        Assert.Equal("latest", obj.Metadata.Name);
        Assert.Equal("value", obj.Labels["new"]);
        Assert.Equal("raw", obj.Labels["app"]);
        obj.Content.Remove("metadata");
        Assert.Null(obj.Metadata.Name);
        Assert.False(obj.Content.ContainsKey("metadata"));
    }

    [Fact]
    public void UnstructuredConverterSerializesOnlyContentAndRoundTripsLists()
    {
        const string json = """[{"kind":"Demo","x":null,"metadata":{"extension":1}}]""";
        var items = KubeJsonSerializer.Deserialize<List<UnstructuredObject>>(json)!;
        var obj = Assert.Single(items);
        Assert.Equal(json, KubeJsonSerializer.Serialize(items));
        Assert.Equal(json, JsonSerializer.Serialize(items, KubeJsonContext.Default.ListUnstructuredObject));
        obj.Metadata.Name = "example";
        var roundTrip = KubeJsonSerializer.Deserialize<UnstructuredObject>(KubeJsonSerializer.Serialize(obj))!;
        Assert.Equal("example", roundTrip.Name);
        Assert.Equal(1, roundTrip.GetNestedInt64("metadata", "extension"));
        Assert.Throws<JsonException>(() => KubeJsonSerializer.Deserialize<UnstructuredObject>("[]"));
    }

    [Fact]
    public void NestedMutationsCloneAttachedValuesHandleMapRemovalAndReadIntegerTypes()
    {
        var obj = UnstructuredObject.FromJson("""{"x":{"y":7},"large":9223372036854775807}""");
        obj.SetNestedValue(obj.Content["x"], "copy");
        obj.Content["x"]!["y"] = 8;
        Assert.Equal(7, obj.GetNestedInt64("copy", "y"));
        Assert.Equal(long.MaxValue, obj.GetNestedInt64("large"));
        JsonNode[] numbers = [(long)3, 3, (uint)3, (short)3, (ushort)3, (byte)3, (sbyte)3];
        foreach (var number in numbers)
        {
            obj.SetNestedValue(number, "number");
            Assert.Equal(3, obj.GetNestedInt64("number"));
        }
        obj.Labels = null;
        Assert.False(obj.Content.ContainsKey("metadata"));
        obj.Annotations = [];
        Assert.Equal("{}", obj.GetNestedObject("metadata", "annotations")!.ToJsonString());
        obj.Labels = new() { ["x"] = "y" };
        obj.Annotations = new() { ["x"] = "y" };
        obj.Labels = [];
        obj.Annotations = null;
        Assert.Equal("{}", obj.GetNestedObject("metadata", "labels")!.ToJsonString());
        Assert.Null(obj.GetNestedNode("metadata", "annotations"));
        Assert.Empty(obj.Labels);
        Assert.Empty(obj.Annotations);
    }

    [Fact]
    public void UnstructuredObject_UpstreamParity_MetadataClearing_MalformedApiVersion_And_SetNestedCopy()
    {
        var obj = new UnstructuredObject
        {
            ApiVersion = "apps/v1",
            Kind = "Deployment",
            Name = "web",
            Namespace = "prod",
            ResourceVersion = "42",
            Uid = "uid-1",
            Labels = new Dictionary<string, string> { ["app"] = "web" },
            Annotations = new Dictionary<string, string> { ["note"] = "v1" }
        };

        // Prime cached Metadata to verify removals also propagate to Metadata view.
        Assert.Equal("web", obj.Metadata.Name);

        // Clearing Name, Namespace, ResourceVersion, Uid via "" removes JSON keys.
        obj.Name = "";
        obj.Namespace = "";
        obj.ResourceVersion = "";
        obj.Uid = "";

        var metadata = obj.GetNestedObject("metadata");
        Assert.NotNull(metadata);
        Assert.False(metadata!.ContainsKey("name"));
        Assert.False(metadata.ContainsKey("namespace"));
        Assert.False(metadata.ContainsKey("resourceVersion"));
        Assert.False(metadata.ContainsKey("uid"));
        Assert.Equal(string.Empty, obj.Name);
        Assert.Equal(string.Empty, obj.Namespace);
        Assert.Equal(string.Empty, obj.ResourceVersion);
        Assert.Equal(string.Empty, obj.Uid);
        Assert.Null(obj.Metadata.Name);
        Assert.Null(obj.Metadata.NamespaceProperty);
        Assert.Null(obj.Metadata.ResourceVersion);
        Assert.Null(obj.Metadata.Uid);

        // Empty dictionary retains {}, null removes key.
        obj.Labels = new Dictionary<string, string>();
        obj.Annotations = new Dictionary<string, string>();
        Assert.True(metadata.ContainsKey("labels"));
        Assert.True(metadata.ContainsKey("annotations"));
        Assert.Equal("{}", obj.GetNestedObject("metadata", "labels")!.ToJsonString());
        Assert.Equal("{}", obj.GetNestedObject("metadata", "annotations")!.ToJsonString());

        obj.Labels = null;
        obj.Annotations = null;
        Assert.False(metadata.ContainsKey("labels"));
        Assert.False(metadata.ContainsKey("annotations"));

        // Malformed apiVersion returns empty GVK on UnstructuredObject while GroupVersion.Parse still throws.
        obj.ApiVersion = "a/b/c";
        Assert.Equal(default, obj.GroupVersionKind);
        Assert.True(obj.GroupVersionKind.IsEmpty);
        Assert.Throws<FormatException>(() => GroupVersion.Parse("a/b/c"));

        // SetNestedValue clones unattached JsonObject / JsonArray (copy semantics).
        var detached = new JsonObject { ["k"] = "initial" };
        obj.SetNestedValue(detached, "spec", "nested");
        detached["k"] = "mutated-outside";
        Assert.Equal("initial", obj.GetNestedString("spec", "nested", "k"));

        var detachedArray = new JsonArray(JsonValue.Create("one"));
        obj.SetNestedValue(detachedArray, "spec", "list");
        detachedArray.Add(JsonValue.Create("two"));
        Assert.Equal(["one"], obj.GetNestedStringSlice("spec", "list"));

        // Descending through a scalar, array, or explicit null throws and preserves existing content.
        obj.SetNestedValue("scalar-val", "spec", "scalar");
        Assert.Throws<InvalidOperationException>(() => obj.SetNestedValue("x", "spec", "scalar", "child"));
        Assert.Equal("scalar-val", obj.GetNestedString("spec", "scalar"));

        Assert.Throws<InvalidOperationException>(() => obj.SetNestedValue("x", "spec", "list", "child"));
        Assert.Equal(["one"], obj.GetNestedStringSlice("spec", "list"));

        obj.SetNestedValue(null, "spec", "explicitNull");
        Assert.Throws<InvalidOperationException>(() => obj.SetNestedValue("x", "spec", "explicitNull", "child"));
        Assert.True(obj.GetNestedObject("spec")!.ContainsKey("explicitNull"));
        Assert.Null(obj.GetNestedNode("spec", "explicitNull"));
    }

    [Fact]
    public void YamlDocumentsSkipEmptyDocumentsAndKeepExplicitNullsAndAliases()
    {
        const string yaml = "---\n---\nkind: A\nx: null\na: &alias [1]\nb: *alias\n---\nkind: B\n";
        var docs = UnstructuredObject.FromYamlDocuments(yaml);
        Assert.Equal(["A", "B"], docs.Select(obj => obj.Kind));
        Assert.Equal(docs[0].ToJson(), KubeYamlSerializer.YamlToJson(yaml));
        Assert.True(docs[0].Content.ContainsKey("x"));
        Assert.True(JsonNode.DeepEquals(docs[0].Content["a"], docs[0].Content["b"]));
        Assert.Equal(31L, Assert.Single(UnstructuredObject.FromYamlDocuments("x: 0x1f")).GetNestedInt64("x"));
        Assert.Equal("null", KubeYamlSerializer.YamlToJson("null\n---\nkind: B"));
    }

    [Fact]
    public void YamlAliasesAndDeepTreesFailWithControlledErrors()
    {
        Assert.Throws<YamlException>(() => KubeYamlSerializer.YamlToJson("x: &x [*x]"));
        Assert.Throws<YamlException>(() => UnstructuredObject.FromYamlDocuments("x: &x {child: *x}"));
        Assert.Throws<YamlException>(() => KubeYamlSerializer.YamlToJson(new string('[', 65) + "1" + new string(']', 65)));
    }

    [Theory]
    [InlineData("0xFF", "255")]
    [InlineData("+0x10", "16")]
    [InlineData("-0x10", "-16")]
    [InlineData("0o17", "15")]
    [InlineData("+0o10", "8")]
    [InlineData("-0o10", "-8")]
    [InlineData("0o89", "\"0o89\"")]
    [InlineData("0644", "420")]
    [InlineData("+0755", "493")]
    [InlineData("-0777", "-511")]
    [InlineData("\"0644\"", "\"0644\"")]
    [InlineData("18446744073709551615", "18446744073709551615")]
    [InlineData("18446744073709551616", "18446744073709551616")]
    [InlineData("0.1234567890123456789012345678", "0.1234567890123456789012345678")]
    [InlineData("9e-29", "9E-29")]
    [InlineData("1e-100", "1E-100")]
    [InlineData("1e100", "1E+100")]
    public void YamlNumbersPreserveMagnitudeAndPrecision(string yaml, string json) =>
        Assert.Equal(json, KubeYamlSerializer.YamlToJson(yaml));

    [Theory]
    [InlineData(".nan")]
    [InlineData(".inf")]
    [InlineData("+.inf")]
    [InlineData("-.Inf")]
    public void NonFiniteNumbersCannotBeConvertedToJson(string value)
    {
        Assert.Throws<YamlException>(() => KubeYamlSerializer.YamlToJson(value));
        Assert.Equal(value, KubeYamlSerializer.Deserialize<string>("'" + value + "'"));
    }

    [Fact]
    public void YamlQuotesAmbiguousStringsAndEscapesControls()
    {
        string[] values = ["y", "N", "2026-01-31extra", "1_000", "0b10", "+0x1", "-0o1", "---", "...", "-x", "?x",
            "a\0b", "a\tb", "a\u007fb", "a\u0085b", "a\u2028b", "a\u2029b"];
        foreach (var text in values)
        {
            var yaml = KubeYamlSerializer.Serialize(text, true);
            Assert.StartsWith("\"", yaml);
            Assert.Equal(text, KubeYamlSerializer.Deserialize<string>(yaml));
        }
    }

    [Fact]
    public void YamlStringNodesUseDecodedJsonAndBytesAreBase64()
    {
        JsonNode[] nodes = [JsonValue.Create(DateTime.UnixEpoch)!, JsonValue.Create(DateTimeOffset.UnixEpoch)!,
            JsonValue.Create(Guid.NewGuid())!, JsonValue.Create(new Uri("https://example.org/"), KubeJsonContext.Default.Uri)!];
        foreach (var node in nodes)
        {
            var yaml = KubeYamlSerializer.Serialize(node);
            Assert.Equal(KubeJsonSerializer.Deserialize<string>(node.ToJsonString()), KubeYamlSerializer.Deserialize<string>(yaml));
        }
        Assert.Equal("AQID", KubeYamlSerializer.Serialize(new byte[] { 1, 2, 3 }).Trim());
    }

    [Fact]
    public void YamlMapsPreserveOnlyExplicitDomNulls()
    {
        Assert.Equal("a: null", KubeYamlSerializer.JsonToYaml("""{"a":null}""").Trim());
        Assert.Equal("{}", KubeYamlSerializer.Serialize(new Dictionary<string, object?> { ["a"] = null }).Trim());
        Assert.DoesNotContain("image:", KubeYamlSerializer.Serialize(new MemcachedSpec()));
        IEnumerable<KeyValuePair<string, int>> pairs = [new("key", 1)];
        Assert.Equal("key: 1", KubeYamlSerializer.Serialize(pairs).Trim());
        IReadOnlyDictionary<string, int> map = new Dictionary<string, int> { ["count"] = 3 };
        Assert.Equal("count: 3", KubeYamlSerializer.Serialize(map).Trim());
    }
}
