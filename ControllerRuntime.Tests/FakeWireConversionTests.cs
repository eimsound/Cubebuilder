using System.Text.Json;
using System.Text.Json.Nodes;
using ControllerRuntime.Client;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed class FakeWireConversionTests
{
    private static UnstructuredObject Resource(string kind = "Pod") => UnstructuredObject.FromJson($$$"""
        {"apiVersion":"v1","kind":"{{{kind}}}","metadata":{"name":"p","namespace":"ns"}}
        """);

    private static ApplyPatch Apply(string manager, string json) => new(json) { FieldManager = manager };

    private static async Task AssertInvalidAsync(Func<Task> write) =>
        Assert.Equal("Invalid", (await Assert.ThrowsAsync<KubeApiException>(write)).Reason);

    private static JsonObject Fields(UnstructuredObject obj, string manager) =>
        obj.GetNestedArray("metadata", "managedFields")!.Single(e => e!["manager"]!.ToString() == manager)!["fieldsV1"]!.AsObject();

    [Theory]
    [InlineData(null)]
    [InlineData("""{"spec":{"replicas":0}}""")]
    [InlineData("""{"spec":{}}""")]
    [InlineData("{}")]
    public async Task ScaleApplyWritesZeroForExplicitAndOmittedReplicas(string? json)
    {
        var parent = new V1Deployment { Metadata = new() { Name = "p", NamespaceProperty = "ns" }, Spec = new() { Replicas = 8 } };
        var client = InMemoryFakeClient.Builder().WithObjects(parent).Build();
        var scale = client.SubResource("scale");
        var body = new V1Scale { Spec = new() { Replicas = 0 } };
        await scale.PatchAsync(parent, body, json is null ? new ApplyPatch() : new ApplyPatch(json),
            new() { FieldManager = "scaler" });
        Assert.Equal(0, body.Spec.Replicas);
        Assert.Equal(0, parent.Spec.Replicas);
        Assert.Equal("Update", Assert.Single(parent.Metadata.ManagedFields).Operation);
        await scale.PatchAsync(parent, body, Apply("sparse", "{}"));
        var stored = Assert.Single(await client.ListAsync(new GroupVersionKind("apps", "v1", "Deployment")));
        Assert.Equal(0, stored.GetNestedInt64("spec", "replicas"));
        var entry = Assert.Single(stored.GetNestedArray("metadata", "managedFields")!)!;
        Assert.Equal("Update", entry["operation"]!.ToString());
        Assert.Null(entry["subresource"]);
        var conflict = await Assert.ThrowsAsync<KubeApiException>(() =>
            client.PatchAsync(parent, Apply("main", """{"spec":{"replicas":1}}""")));
        Assert.Equal("Conflict", conflict.Reason);
        Assert.NotNull(Fields(stored, "scaler")["f:spec"]!["f:replicas"]);
    }

    private const string WrongCaseMetadata = """
        {"apiVersion":"v1","kind":"ConfigMap","metadata":{"name":"p","namespace":"ns",
         "Labels":{"p":"1"},"Annotations":{"note":"v"},"Finalizers":["hold"]},"data":{"k":"v"}}
        """;

    [Fact]
    public async Task ApplyCreateRejectsWrongCaseMetadataBeforeStoring()
    {
        var client = new InMemoryFakeClient();
        var target = Resource("ConfigMap");
        var error = await Assert.ThrowsAsync<KubeApiException>(() =>
            client.PatchAsync(target, Apply("writer", WrongCaseMetadata)));
        Assert.Equal("Invalid", error.Reason);
        Assert.Empty(await client.ListAsync<V1ConfigMap>());
    }

    [Theory]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("merge")]
    [InlineData("apply")]
    [InlineData("json")]
    public async Task TypedWritesDiscardWrongCaseMetadataBeforeTrackingOwnership(string operation)
    {
        var client = new InMemoryFakeClient();
        var target = Resource("ConfigMap");
        if (operation != "create") await client.PatchAsync(target, Apply("seed", "{}"));
        var input = UnstructuredObject.FromJson(WrongCaseMetadata);
        switch (operation)
        {
            case "create":
                await client.CreateAsync(input, new() { FieldManager = "writer" });
                break;
            case "update":
                input.SetNestedValue(target.ResourceVersion, "metadata", "resourceVersion");
                await client.UpdateAsync(input, new() { FieldManager = "writer" });
                break;
            case "merge":
                await client.PatchAsync(target, new RawPatch(PatchType.MergePatch, WrongCaseMetadata),
                    new() { FieldManager = "writer" });
                break;
            case "apply":
                await client.PatchAsync(target, Apply("writer", WrongCaseMetadata));
                break;
            case "json":
                await client.PatchAsync(target, new RawPatch(PatchType.JsonPatch, """
                    [{"op":"add","path":"/metadata/Labels","value":{"p":"1"}},
                     {"op":"add","path":"/data","value":{"k":"v"}}]
                    """), new() { FieldManager = "writer" });
                break;
        }

        var stored = Assert.Single(await client.ListAsync(target.GroupVersionKind));
        Assert.Equal("v", stored.GetNestedString("data", "k"));
        var metadata = stored.Content["metadata"]!.AsObject();
        foreach (var field in new[] { "labels", "Labels", "annotations", "Annotations", "finalizers", "Finalizers" })
            Assert.False(metadata.ContainsKey(field), field);
        var fields = Fields(stored, "writer");
        Assert.NotNull(fields["f:data"]!["f:k"]);
        Assert.Null(fields["f:metadata"]);
    }

    [Fact]
    public async Task ApplyUpdateIgnoresWrongCasePreconditionsAndPreservesCanonicalMapKeys()
    {
        var client = new InMemoryFakeClient();
        var target = new V1ConfigMap { Metadata = new() { Name = "p", NamespaceProperty = "ns" } };
        await client.PatchAsync(target, Apply("seed", """{"metadata":{"labels":{"p":"original"}}}"""));
        await client.PatchAsync(target, Apply("writer", """
            {"metadata":{"Labels":{"p":"changed"},"labels":{"P":"new"},"Uid":"wrong","ResourceVersion":"stale",
             "ManagedFields":true,"DeletionTimestamp":"invalid","Finalizers":123,"OwnerReferences":false}}
            """));
        var stored = Assert.Single(await client.ListAsync(new GroupVersionKind("", "v1", "ConfigMap")));
        Assert.Equal("original", stored.GetNestedString("metadata", "labels", "p"));
        Assert.Equal("new", stored.GetNestedString("metadata", "labels", "P"));
        var labels = Fields(stored, "writer")["f:metadata"]!["f:labels"]!;
        Assert.NotNull(labels["f:P"]);
        Assert.Null(labels["f:p"]);
        Assert.NotNull(Fields(stored, "seed")["f:metadata"]!["f:labels"]!["f:p"]);
    }

    private static string Cpu(string json) =>
        """{"spec":{"containers":[{"name":"one","resources":{"limits":{"cpu":VALUE}}}]}}""".Replace("VALUE", json);

    [Fact]
    public async Task QuantityCanonicalizationPrecedesOwnershipComparison()
    {
        var client = new InMemoryFakeClient();
        var pod = Resource();
        await client.PatchAsync(pod, Apply("a", Cpu("\"1\"")));
        await client.PatchAsync(pod, Apply("b", Cpu("\"1000m\"")));
        await client.PatchAsync(pod, Apply("c", Cpu("1")));
        foreach (var owner in new[] { "a", "b", "c" })
            Assert.NotNull(Fields(pod, owner)["f:spec"]!["f:containers"]!["""k:{"name":"one"}"""]!["f:resources"]!["f:limits"]!["f:cpu"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PodTemplateValidatesPortWithoutClrMetadata(bool update)
    {
        var client = InMemoryFakeClient.Builder().WithScheme(new Scheme()).Build();
        var obj = Resource("PodTemplate");
        if (update) await client.PatchAsync(obj, Apply("a", "{}"));
        await AssertInvalidAsync(() => client.PatchAsync(obj, Apply("a", """
            {"template":{"spec":{"containers":[{"name":"one","ports":[{"containerPort":"bad"}]}]}}}
            """)));
    }

    [Theory]
    [InlineData("v1", "PodTemplate", """{"template":{"spec":{"containers":[{"name":"one","ports":[{"containerPort":"bad"}]}]}}}""")]
    [InlineData("events.k8s.io/v1beta1", "Event", """{"eventTime":"2026-01-01T00:00:00Z"}""")]
    public async Task DefaultSchemeReportsJsonErrorsForRegisteredWireTypes(string version, string kind, string invalid)
    {
        var client = new InMemoryFakeClient();
        var obj = Resource(kind);
        obj.ApiVersion = version;
        await Assert.ThrowsAsync<JsonException>(() => client.PatchAsync(obj, Apply("a", invalid)));
        Assert.Empty(await client.ListAsync(obj.GroupVersionKind));
        await client.PatchAsync(obj, Apply("a", "{}"));
        await Assert.ThrowsAsync<JsonException>(() => client.PatchAsync(obj, Apply("a", invalid)));
    }

    [Fact]
    public async Task UnknownFieldsAreRejectedBeforeCreateAndDroppedBeforeTypedUpdate()
    {
        var client = new InMemoryFakeClient();
        var pod = Resource();
        var patch = Apply("b", """{"spec":{"unknownField":"bad"}}""");
        await Assert.ThrowsAsync<KubeApiException>(() => client.PatchAsync(pod, patch));
        await client.PatchAsync(pod, Apply("a", "{}"));
        await client.PatchAsync(pod, patch);
        Assert.False(pod.Content["spec"]!.AsObject().ContainsKey("unknownField"));
        Assert.Null(Fields(pod, "b")["f:spec"]!["f:unknownField"]);
    }

    [Fact]
    public async Task EmptyAssociativeListClaimsOnlyStatusUntilTypedUpdateSuppliesNull()
    {
        var client = new InMemoryFakeClient();
        var pod = Resource();
        await client.PatchAsync(pod, Apply("a", """{"spec":{"containers":[]}}"""));
        Assert.Empty(pod.GetNestedArray("spec", "containers")!);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"f:status":{}}"""), Fields(pod, "a")));
        await client.PatchAsync(pod, Apply("b", "{}"));
        Assert.Equal(2, pod.GetNestedArray("metadata", "managedFields")!.Count);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"f:status":{},"f:spec":{"f:containers":{}}}"""), Fields(pod, "b")));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"containers":null}"""), pod.Content["spec"]));
        Assert.Empty(pod.Content["status"]!.AsObject());
    }

    // Expected JSON strings from resource.MustParse(...).MarshalJSON().
    [Theory]
    [InlineData("1000m", "1")]
    [InlineData("500m", "500m")]
    [InlineData("0.5", "500m")]
    [InlineData("1000", "1k")]
    [InlineData("1024", "1024")]
    [InlineData("1Ki", "1Ki")]
    [InlineData("0m", "0")]
    [InlineData("1000000m", "1k")]
    [InlineData("1e3", "1e3")]
    [InlineData("1e+3", "1e+3")]
    [InlineData("1e4", "10e3")]
    [InlineData("1e-10", "1e-9")]
    [InlineData("-1.2", "-1200m")]
    [InlineData("-0.0000000001", "-1n")]
    [InlineData("1.5Gi", "1536Mi")]
    [InlineData("1.1Ki", "1126400m")]
    [InlineData("1024Ki", "1Mi")]
    [InlineData("0.5Ki", "512")]
    [InlineData("100Ei", "9223372036854775807")]
    [InlineData("1000E", "1e21")]
    [InlineData("1e2147483647", "10e2147483646")]
    [InlineData("0e-2147483648", "0")]
    public async Task QuantityWireValuesMatchGo(string input, string expected)
    {
        var client = new InMemoryFakeClient();
        var cpu = Cpu(JsonValue.Create(input)!.ToJsonString());
        foreach (var kind in new[] { "PodTemplate", "Pod" })
        {
            var obj = Resource(kind);
            await client.PatchAsync(obj, Apply("a", kind == "Pod" ? cpu : """{"template":""" + cpu + "}"));
            Check(obj);
            Check(Assert.Single(await client.ListAsync(obj.GroupVersionKind)));
        }

        void Check(UnstructuredObject resource)
        {
            var pod = resource.Kind == "Pod" ? resource.Content : resource.Content["template"]!;
            var container = Assert.Single(pod["spec"]!["containers"]!.AsArray())!;
            Assert.Equal(expected, container["resources"]!["limits"]!["cpu"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData("\"bad\"")]
    [InlineData("\"1K\"")]
    [InlineData("\"1.2.3\"")]
    [InlineData("\"1e+\"")]
    [InlineData("\"1e2147483648\"")]
    [InlineData("\"\"")]
    [InlineData("true")]
    [InlineData("{}")]
    public async Task InvalidQuantityNeverCommits(string value)
    {
        var client = new InMemoryFakeClient();
        var pod = Resource();
        var patch = Apply("a", Cpu(value));
        Assert.Equal("Invalid", (await Assert.ThrowsAsync<KubeApiException>(() => client.PatchAsync(pod, patch))).Reason);
        await client.PatchAsync(pod, Apply("a", Cpu("1")));
        Assert.Equal("Invalid", (await Assert.ThrowsAsync<KubeApiException>(() => client.PatchAsync(pod, patch))).Reason);
    }

    [Fact]
    public async Task QuantityPointerAndResourceMapAreCanonicalOnOrdinaryWrites()
    {
        var client = new InMemoryFakeClient();
        var pod = Resource();
        pod.Content["spec"] = JsonNode.Parse("""
            {"volumes":[{"name":"tmp","emptyDir":{"sizeLimit":"1.5Gi"}}],"containers":[{"name":"one","resources":{"limits":{"cpu":0.5}}}]}
            """);
        await client.CreateAsync(pod);
        Assert.Equal("1536Mi", pod.Content["spec"]!["volumes"]![0]!["emptyDir"]!["sizeLimit"]!.ToString());
        Assert.Equal("500m", pod.Content["spec"]!["containers"]![0]!["resources"]!["limits"]!["cpu"]!.ToString());
        var stored = Assert.Single(await client.ListAsync<V1Pod>());
        Assert.Equal("500m", Assert.Single(stored.Spec.Containers).Resources.Limits["cpu"].ToString());
        await client.PatchAsync(pod, Apply("a", Cpu("\"500m\"")));
        await client.PatchAsync(pod, Apply("a", Cpu("\"1Ki\"")), new() { Force = true });
        Assert.Equal("Conflict", (await Assert.ThrowsAsync<KubeApiException>(() =>
            client.PatchAsync(pod, Apply("b", Cpu("\"1024\""))))).Reason);
    }

    [Theory]
    [InlineData("""{"spec":{"containers":[{"name":"one","ports":[{"containerPort":2147483648}]}]}}""")]
    [InlineData("""{"spec":{"containers":[{"name":123}]}}""")]
    [InlineData("""{"spec":{"containers":[{"name":"c","command":[1]}]}}""")]
    [InlineData("""{"spec":{"containers":[{"name":"c","livenessProbe":{"httpGet":{"port":false}}}]}}""")]
    [InlineData("""{"spec":{"terminationGracePeriodSeconds":9223372036854775808}}""")]
    [InlineData("""{"spec":{"hostNetwork":1}}""")]
    [InlineData("""{"spec":{"containers":{}}}""")]
    [InlineData("""{"spec":{"nodeSelector":{"k":false}}}""")]
    [InlineData("""{"spec":{"nodeSelector":[]}}""")]
    [InlineData("""{"spec":[]}""")]
    [InlineData("""{"metadata":{"creationTimestamp":"2026-04-01"}}""")]
    public async Task OrdinaryWritesWithoutClrMetadataValidateBeforeCommit(string invalid)
    {
        var client = InMemoryFakeClient.Builder().WithScheme(new Scheme()).Build();
        var obj = Resource("PodTemplate");
        obj.Content["template"] = JsonNode.Parse(invalid);
        await AssertInvalidAsync(() => client.CreateAsync(obj));
        obj.Content.Remove("template");
        await client.CreateAsync(obj);
        var version = obj.Metadata.ResourceVersion;
        obj.Content["template"] = JsonNode.Parse(invalid);
        await AssertInvalidAsync(() => client.UpdateAsync(obj));
        await AssertInvalidAsync(() => client.PatchAsync(obj,
            new RawPatch(PatchType.MergePatch, """{"template":""" + invalid + "}")));
        Assert.Equal(version, Assert.Single(await client.ListAsync(obj.GroupVersionKind)).Metadata.ResourceVersion);
    }

    [Fact]
    public async Task ByteSliceAndMicroTimeRequireTheGoWireFormat()
    {
        var client = InMemoryFakeClient.Builder().WithScheme(new Scheme()).Build();
        var range = Resource("RangeAllocation");
        await AssertInvalidAsync(() => client.PatchAsync(range, Apply("a", """{"data":"!!"}""")));
        await client.PatchAsync(range, Apply("a", """{"data":"AQI="}"""));

        var evt = Resource("Event");
        evt.ApiVersion = "events.k8s.io/v1beta1";
        await AssertInvalidAsync(() =>
            client.PatchAsync(evt, Apply("a", """{"eventTime":"2026-01-01T00:00:00Z"}""")));
        await client.PatchAsync(evt, Apply("a", """{"eventTime":"2026-01-01T00:00:00.123456Z"}"""));
        await AssertInvalidAsync(() =>
            client.PatchAsync(evt, Apply("a", """{"deprecatedLastTimestamp":"2026-01-01T00:00:00"}""")));
    }

    [Fact]
    public async Task DefaultStatusOwnershipFollowsFakeClientResourceList()
    {
        var client = new InMemoryFakeClient();
        var quota = Resource("ResourceQuota");
        await client.PatchAsync(quota, Apply("a", "{}"));
        Assert.Null(quota.GetNestedArray("metadata", "managedFields"));

        var pod = Resource();
        await client.PatchAsync(pod, Apply("a", """{"status":{"phase":"Pending"}}"""));
        await client.PatchAsync(pod, Apply("b", """{"status":{"phase":"Running"}}"""));
        Assert.Empty(pod.Content["status"]!.AsObject());
        Assert.Empty(Fields(pod, "a")["f:status"]!.AsObject());
        Assert.Empty(Fields(pod, "b")["f:status"]!.AsObject());
    }

    [Fact]
    public async Task NestedUnknownMembersAreDiscardedWithoutFoldingCaseOrFilteringMapKeys()
    {
        var client = new InMemoryFakeClient();
        var template = Resource("PodTemplate");
        await client.PatchAsync(template, Apply("a", "{}"));
        await client.PatchAsync(template, Apply("b", """
            {"template":{"spec":{"nodeSelector":{"Unknown":"yes"},"containers":[{"name":"one","unknown":"bad"}]}}}
            """));
        var spec = template.Content["template"]!["spec"]!;
        Assert.Equal("yes", spec["nodeSelector"]!["Unknown"]!.ToString());
        Assert.False(spec["containers"]![0]!.AsObject().ContainsKey("unknown"));
        var patch = Apply("b", """{"template":{"spec":{"containers":[{"Name":"one"}]}}}""");
        var error = await Assert.ThrowsAsync<KubeApiException>(() => new InMemoryFakeClient().PatchAsync(template, patch));
        Assert.Equal("Invalid", error.Reason);
        await client.PatchAsync(template, patch);
        var container = Assert.Single(template.GetNestedArray("template", "spec", "containers")!)!;
        Assert.Equal("", container["name"]!.GetValue<string>());
        Assert.Null(container["Name"]);
        Assert.NotNull(Fields(template, "b")["f:template"]!["f:spec"]!["f:containers"]!["""k:{"name":""}"""]);
    }

    [Theory]
    [InlineData(0, "2026-01-01T00:00:00.000000Z")]
    [InlineData(1234569, "2026-01-01T00:00:00.123456Z")]
    public async Task TypedLeasePreservesMicrosecondWirePrecision(int ticks, string expected)
    {
        var lease = new V1Lease
        {
            Metadata = new() { Name = "p", NamespaceProperty = "ns" },
            Spec = new() { RenewTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks(ticks) }
        };
        var client = new InMemoryFakeClient();
        var patch = new ApplyPatch { FieldManager = "a" };
        Assert.Equal(expected, JsonNode.Parse(patch.Data(lease))!["spec"]!["renewTime"]!.GetValue<string>());
        await client.PatchAsync(lease, patch);
        await client.PatchAsync(lease, patch);
        var stored = Assert.Single(await client.ListAsync(new GroupVersionKind("coordination.k8s.io", "v1", "Lease")));
        Assert.Equal(expected, stored.GetNestedString("spec", "renewTime"));
        Assert.NotNull(Fields(stored, "a")["f:spec"]!["f:renewTime"]);
    }

    [Fact]
    public async Task EquivalentMicroTimesShareOwnership()
    {
        var client = new InMemoryFakeClient();
        var lease = Resource("Lease");
        lease.ApiVersion = "coordination.k8s.io/v1";
        await client.PatchAsync(lease, Apply("a", """{"spec":{"renewTime":"2026-01-01T00:00:00.123456Z"}}"""));
        await client.PatchAsync(lease, Apply("b", """{"spec":{"renewTime":"2026-01-01T01:00:00.123456+01:00"}}"""));
        Assert.Equal("2026-01-01T00:00:00.123456Z", lease.GetNestedString("spec", "renewTime"));
        foreach (var owner in new[] { "a", "b" })
            Assert.NotNull(Fields(lease, owner)["f:spec"]!["f:renewTime"]);
    }

    [Fact]
    public async Task TimeUsesUtcSecondsAcrossWritesAndOwnershipComparisons()
    {
        var client = new InMemoryFakeClient();
        var evt = Resource("Event");
        evt.Content["firstTimestamp"] = "2026-01-01T01:00:00.999999999+01:00";
        await client.CreateAsync(evt);
        Assert.Equal("2026-01-01T00:00:00Z", evt.Content["firstTimestamp"]!.ToString());
        await client.PatchAsync(evt, Apply("a", """{"firstTimestamp":"2025-12-31T22:00:00-02:00"}"""));
        await client.PatchAsync(evt, Apply("b", """{"firstTimestamp":"2026-01-01T00:00:00.1Z"}"""));
        foreach (var owner in new[] { "a", "b" })
            Assert.NotNull(Fields(evt, owner)["f:firstTimestamp"]);
    }

    [Theory]
    [InlineData("Secret", "data")]
    [InlineData("ConfigMap", "binaryData")]
    public async Task ByteSlicesCompareByDecodedValue(string kind, string field)
    {
        var client = new InMemoryFakeClient();
        var obj = Resource(kind);
        Task Write(string owner, string value) =>
            client.PatchAsync(obj, Apply(owner, $$$"""{"{{{field}}}":{"k":{{{value}}}}}"""));
        await Write("a", "\"AQI=\"");
        await Write("b", "[1,2]");
        await Write("c", "\"A\\rQI=\\n\"");
        Assert.Equal("AQI=", obj.GetNestedString(field, "k"));
        foreach (var owner in new[] { "a", "b", "c" })
            Assert.NotNull(Fields(obj, owner)["f:" + field]!["f:k"]);
    }

    [Fact]
    public async Task OrdinaryWritesDecodeByteArraysBeforeClrMaterialization()
    {
        var client = new InMemoryFakeClient();
        var secret = Resource("Secret");
        var array = Apply("a", """{"data":{"k":[0,255]}}""");
        var error = await Assert.ThrowsAsync<KubeApiException>(() => client.PatchAsync(secret, array));
        Assert.Equal("Invalid", error.Reason);
        secret.Content["data"] = JsonNode.Parse("""{"k":[0,255]}""");
        await client.CreateAsync(secret);
        Assert.Equal("AP8=", secret.GetNestedString("data", "k"));
        secret.Content["data"]!["k"] = new JsonArray();
        await client.UpdateAsync(secret);
        Assert.Equal("", secret.GetNestedString("data", "k"));
        await client.PatchAsync(secret, new RawPatch(PatchType.MergePatch, """{"data":{"k":[1,2]}}"""));
        Assert.Equal("AQI=", secret.GetNestedString("data", "k"));
        Assert.Equal(new byte[] { 1, 2 }, Assert.Single(await client.ListAsync<V1Secret>()).Data["k"]);
    }

    [Theory]
    [InlineData("\"AQI\"")]
    [InlineData("\"AQI==\"")]
    [InlineData("\"AQ I=\"")]
    [InlineData("\"AQ\\tI=\"")]
    [InlineData("\"A!I=\"")]
    [InlineData("[-1]")]
    [InlineData("[256]")]
    [InlineData("[1.5]")]
    [InlineData("[\"1\"]")]
    public async Task MalformedBytesCannotChangeOwnershipOrStorage(string value)
    {
        var client = new InMemoryFakeClient();
        var secret = Resource("Secret");
        await client.PatchAsync(secret, Apply("a", """{"data":{"k":"AQI="}}"""));
        var before = secret.Content.DeepClone();
        await Assert.ThrowsAsync<JsonException>(() => client.PatchAsync(secret,
            Apply("b", $$$"""{"data":{"k":{{{value}}}}}"""), new() { Force = true }));
        Assert.True(JsonNode.DeepEquals(before, Assert.Single(await client.ListAsync(secret.GroupVersionKind)).Content));
    }

    [Fact]
    public async Task OrdinaryWritesDropUnknownCaseBeforeIndexingContainers()
    {
        var client = new InMemoryFakeClient();
        var obj = Resource("PodTemplate");
        const string spec = """{"spec":{"containers":[{"Name":"one"}]}}""";
        obj.Content["template"] = JsonNode.Parse(spec);
        await client.CreateAsync(obj, new() { FieldManager = "writer" });
        Check();
        obj.Content["template"] = JsonNode.Parse(spec);
        await client.UpdateAsync(obj);
        Check();
        await client.PatchAsync(obj, new RawPatch(PatchType.MergePatch, """{"template":""" + spec + "}"));
        Check();

        void Check()
        {
            var container = Assert.Single(obj.GetNestedArray("template", "spec", "containers")!)!;
            Assert.Null(container["Name"]);
            Assert.Equal("", container["name"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData("2026-01-01T00:00:00Z")]
    [InlineData("2026-01-01T00:00:00.123456789Z")]
    [InlineData("2026-01-01T00:00:00.123456")]
    public async Task RawLeaseRequiresGoRfc3339MicroLayout(string value)
    {
        var client = new InMemoryFakeClient();
        var lease = Resource("Lease");
        lease.ApiVersion = "coordination.k8s.io/v1";
        var patch = Apply("a", $$$"""{"spec":{"renewTime":"{{{value}}}"}}""");
        await Assert.ThrowsAsync<JsonException>(() => client.PatchAsync(lease, patch));
        await client.PatchAsync(lease, Apply("a", "{}"));
        await Assert.ThrowsAsync<JsonException>(() => client.PatchAsync(lease, patch));
    }
}

public sealed partial class ProductionHardeningTests
{
    [Fact]
    public async Task TypedLeaseRequestsAlwaysUseGoMicroTimePrecision()
    {
        const string response = """
            {"apiVersion":"coordination.k8s.io/v1","kind":"Lease","metadata":{"name":"p","namespace":"ns","resourceVersion":"1"},
             "spec":{"renewTime":"2026-01-01T00:00:00.000000Z"}}
            """;
        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(Json(response)));
        using var http = new HttpClient(handler);
        using var client = new KubernetesApiClient(http, new Uri("https://kube.mock"));
        var lease = new V1Lease
        {
            Metadata = new() { Name = "p", NamespaceProperty = "ns" },
            Spec = new() { RenewTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) }
        };
        await client.CreateAsync(lease);
        await client.UpdateAsync(lease);
        await client.PatchAsync(lease, new ApplyPatch { FieldManager = "a" });
        var merge = new MergeFromPatch(lease);
        lease.Spec.RenewTime = lease.Spec.RenewTime.Value.AddSeconds(1);
        await client.PatchAsync(lease, merge);
        Assert.Equal(["2026-01-01T00:00:00.000000Z", "2026-01-01T00:00:00.000000Z",
            "2026-01-01T00:00:00.000000Z", "2026-01-01T00:00:01.000000Z"],
            handler.Calls.Select(call => JsonNode.Parse(call.Body!)!["spec"]!["renewTime"]!.GetValue<string>()));
    }
}
