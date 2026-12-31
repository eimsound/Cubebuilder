using System.Text.Json.Nodes;
using ControllerRuntime.Client;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed partial class ProductionHardeningTests
{
    [Theory]
    [InlineData("""{"apiVersion":"autoscaling/v1","kind":"Scale","spec":{},"status":{"replicas":0}}""")]
    [InlineData("""{"apiVersion":"autoscaling/v1","kind":"Scale","status":{"replicas":0}}""")]
    public async Task ScaleParityResponsesDefaultTypedReplicasOnlyAfterSending(string response)
    {
        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(Json(response)));
        using var http = new HttpClient(handler);
        using var api = new KubernetesApiClient(http, new Uri("https://kube.mock"));
        var parent = new V1Deployment { Metadata = new() { Name = "web", NamespaceProperty = "ns" } };
        var scale = api.SubResource("scale");
        var body = await scale.GetAsync<V1Deployment, V1Scale>(parent);
        Assert.Equal(0, body.Spec?.Replicas);
        Assert.Equal(0, (await scale.GetAsync(parent)).Spec?.Replicas);
        var raw = await scale.GetAsync<V1Deployment, UnstructuredObject>(parent);
        Assert.Null(raw.GetNestedNode("spec", "replicas"));
        body.Spec = null;
        await scale.UpdateAsync(parent, body);
        Assert.Equal(0, body.Spec?.Replicas);
        body.Spec = null;
        await scale.CreateAsync(parent, body);
        Assert.Equal(0, body.Spec?.Replicas);

        foreach (var patch in new IPatch[] { new ApplyPatch { FieldManager = "ctrl" },
                     new MergeFromPatch(new V1Scale()), new RawPatch(PatchType.MergePatch, """{"spec":{}}"""),
                     new RawPatch(PatchType.JsonPatch, "[]") })
        {
            body = new V1Scale();
            await scale.PatchAsync(parent, body, patch);
            Assert.Equal(0, body.Spec?.Replicas);
            Assert.DoesNotContain("replicas", handler.Calls.Last().Body!);
        }
        await scale.PatchAsync(parent, new RawPatch(PatchType.MergePatch, "{}"));
        Assert.Equal(0, parent.Spec?.Replicas);
    }
}

public sealed class ScaleParityTests
{
    private static V1Deployment Deployment() => new()
    {
        Metadata = new() { Name = "a", NamespaceProperty = "ns" }, Spec = new() { Replicas = 8 }
    };

    private static async Task Conflict(Func<Task> operation) =>
        Assert.Equal("Conflict", (await Assert.ThrowsAsync<KubeApiException>(operation)).Reason);

    private sealed class UnexpectedPatch : IPatch
    {
        public PatchType Type => PatchType.MergePatch;
        public byte[] Data(k8s.IKubernetesObject<V1ObjectMeta> obj) =>
            throw new InvalidOperationException("Invalid body reached patch callback.");
    }

    [Fact]
    public async Task ScaleRejectsWrongBodyKindBeforeCallingCustomPatch()
    {
        var parent = Deployment();
        var client = InMemoryFakeClient.Builder().WithObjects(parent).Build();
        var wrong = UnstructuredObject.FromJson("""{"apiVersion":"v1","kind":"Pod"}""");
        var error = await Assert.ThrowsAsync<KubeApiException>(() =>
            client.SubResource("scale").PatchAsync(parent, wrong, new UnexpectedPatch()));
        Assert.Equal("Invalid", error.Reason);
    }

    [Theory]
    [InlineData("""{"spec":null}""")]
    [InlineData("""{"spec":{"replicas":null}}""")]
    public async Task ScaleUpdateDecodesExplicitNullAsZero(string json)
    {
        var parent = Deployment();
        var client = InMemoryFakeClient.Builder().WithObjects(parent).Build();
        await client.SubResource("scale").UpdateAsync(parent, UnstructuredObject.FromJson(json));
        Assert.Equal(0, (await client.GetAsync<V1Deployment>(new("ns", "a"))).Spec.Replicas);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScaleChecksWirePreconditionsOnUpdateAndPatch(bool rawBody)
    {
        var parent = Deployment();
        var client = InMemoryFakeClient.Builder().WithObjects(parent).Build();
        var stale = await client.GetAsync<V1Deployment>(new("ns", "a"));
        var scale = client.SubResource("scale");
        await scale.UpdateAsync(parent, new V1Scale { Spec = new() { Replicas = 14 } });
        var current = await client.GetAsync<V1Deployment>(new("ns", "a"));
        Assert.Equal(14, parent.Spec.Replicas);
        Assert.Equal(current.Metadata.ResourceVersion, parent.Metadata.ResourceVersion);
        var body = new V1Scale { Spec = new() { Replicas = 10 } };
        var raw = UnstructuredObject.FromJson("""{"spec":{"replicas":10}}""");
        Task Update(V1Deployment target) => rawBody ? scale.UpdateAsync(target, raw) : scale.UpdateAsync(target, body);
        var staleVersion = stale.Metadata.ResourceVersion;
        var events = new List<FakeClientWatchEvent>();
        client.OnEvent += events.Add;
        body.Metadata = new() { ResourceVersion = staleVersion };
        raw.SetNestedValue(staleVersion, "metadata", "resourceVersion");
        await Conflict(() => Update(current));
        await Conflict(() => scale.UpdateAsync(stale));
        await Conflict(() => scale.PatchAsync(current, body, new MergeFromPatch(body, optimisticLock: true)));
        await Conflict(() => scale.PatchAsync(current, body, new ApplyPatch { FieldManager = "ctrl" }, new() { Force = true }));
        await Conflict(() => scale.UpdateAsync(current, new V1Scale { Metadata = new() { Uid = "old" } }));
        Assert.Empty(events);
        Assert.Equal(14, (await client.GetAsync<V1Deployment>(new("ns", "a"))).Spec.Replicas);
        Assert.Equal(staleVersion, body.Metadata.ResourceVersion);
        Assert.Equal(staleVersion, raw.ResourceVersion);

        body.Metadata.ResourceVersion = current.Metadata.ResourceVersion;
        raw.SetNestedValue(current.Metadata.ResourceVersion, "metadata", "resourceVersion");
        await Update(stale);
        Assert.Equal(10, stale.Spec.Replicas);
        await scale.UpdateAsync(current, new V1Scale { Spec = new() { Replicas = 11 } });
        Assert.Equal(11, current.Spec.Replicas);
        await scale.PatchAsync(stale, body, new RawPatch(PatchType.MergePatch, """{"spec":{"replicas":6}}"""));
        await Conflict(() => scale.PatchAsync(parent, body, new RawPatch(PatchType.MergePatch,
            """{"metadata":{"resourceVersion":"stale"}}""")));
        await scale.PatchAsync(parent, body, new RawPatch(PatchType.MergePatch,
            """{"metadata":{"resourceVersion":null}}"""));
        Assert.Equal(6, body.Spec.Replicas);
    }

    [Theory]
    [InlineData(PatchType.MergePatch, """{"spec":{"replicas":null}}""")]
    [InlineData(PatchType.StrategicMergePatch, """{"spec":null}""")]
    [InlineData(PatchType.StrategicMergePatch, """{"spec":{"$patch":"replace"}}""")]
    [InlineData(PatchType.StrategicMergePatch, """{"spec":{"$patch":"delete"}}""")]
    [InlineData(PatchType.JsonPatch, """[{"op":"remove","path":"/spec/replicas"}]""")]
    [InlineData(PatchType.MergePatch, """{"spec":{"replicas":0}}""")]
    public async Task RemovingReplicasDecodesFullScaleForBuiltInAndCustomPaths(PatchType type, string json)
    {
        foreach (var custom in new[] { false, true })
        {
            var parent = UnstructuredObject.FromJson(custom
                ? """{"apiVersion":"example.org/v1","kind":"Widget","metadata":{"name":"a","namespace":"ns"},"spec":{"count":8}}"""
                : """{"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"a","namespace":"ns"},"spec":{"replicas":8}}""");
            var scheme = Scheme.CreateDefault();
            if (custom) scheme.AddKnownType<FakeClientValidationTests.ScalableWidget>(parent.GroupVersionKind);
            var client = InMemoryFakeClient.Builder().WithScheme(scheme).WithObjects(parent).Build();
            var scale = client.SubResource("scale");
            var body = new V1Scale();
            await scale.PatchAsync(parent, body, new RawPatch(type, json));
            Assert.Equal(0, body.Spec.Replicas);
            var stored = Assert.Single(await client.ListAsync(parent.GroupVersionKind));
            Assert.Equal(0, stored.GetNestedInt64("spec", custom ? "count" : "replicas"));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task MergeFromClearsReplicasOnParentAndSeparateBody(int? desired)
    {
        foreach (var separate in new[] { true, false })
        {
            var parent = Deployment();
            var client = InMemoryFakeClient.Builder().WithObjects(parent).Build();
            var scale = client.SubResource("scale");
            if (separate)
            {
                var body = await scale.GetAsync<V1Deployment, V1Scale>(parent);
                var patch = new MergeFromPatch(body);
                body.Spec.Replicas = desired;
                await scale.PatchAsync(parent, body, patch);
                Assert.Equal(0, body.Spec.Replicas);
            }
            else
            {
                var patch = new MergeFromPatch(parent);
                parent.Spec.Replicas = desired;
                await scale.PatchAsync(parent, patch);
                Assert.Equal(0, parent.Spec.Replicas);
            }
            Assert.Equal(0, (await client.GetAsync<V1Deployment>(new("ns", "a"))).Spec.Replicas);
        }
    }

    [Theory]
    [InlineData(PatchType.MergePatch)]
    [InlineData(PatchType.JsonPatch)]
    [InlineData(null)]
    public async Task MetadataOnlyPatchesPreserveLiveScale(PatchType? type)
    {
        var parent = Deployment();
        var client = InMemoryFakeClient.Builder().WithObjects(parent).Build();
        var body = new V1Scale();
        IPatch patch = type switch
        {
            PatchType.MergePatch => new RawPatch(PatchType.MergePatch, """{"metadata":{"labels":{"a":"b"}}}"""),
            PatchType.JsonPatch => new RawPatch(PatchType.JsonPatch,
                """[{"op":"add","path":"/metadata/labels","value":{"a":"b"}}]"""),
            _ => new MergeFromPatch(body)
        };
        body.Metadata = new() { Labels = new Dictionary<string, string> { ["a"] = "b" } };
        await client.SubResource("scale").PatchAsync(parent, body, patch);
        Assert.Equal(8, body.Spec.Replicas);
        Assert.Equal(8, (await client.GetAsync<V1Deployment>(new("ns", "a"))).Spec.Replicas);
    }

    [Fact]
    public async Task ApplyUpdatesParentWhileRawApplyPatchUsesParentSsa()
    {
        var parent = Deployment();
        var client = InMemoryFakeClient.Builder().WithObjects(parent).Build();
        var scale = client.SubResource("scale");
        var raw = new RawPatch(PatchType.ApplyPatch, """
            {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"a","namespace":"ns"},"spec":{"replicas":4}}
            """);
        await Conflict(() => scale.PatchAsync(parent, raw, new() { FieldManager = "patch" }));
        var body = new V1Scale();
        await scale.PatchAsync(parent, body, new ApplyPatch("""{"spec":{"replicas":7}}""") { FieldManager = "a" });
        await scale.PatchAsync(parent, body, new ApplyPatch("""{"spec":{"replicas":6}}""") { FieldManager = "b" });
        await scale.PatchAsync(parent, body, new ApplyPatch("{}") { FieldManager = "b" });
        Assert.Equal(0, body.Spec.Replicas);
        var stored = await client.GetAsync<V1Deployment>(new("ns", "a"));
        Assert.Equal(0, stored.Spec.Replicas);
        var entry = Assert.Single(stored.Metadata.ManagedFields);
        Assert.Equal(("b", "Update"), (entry.Manager, entry.Operation));
        Assert.Null(entry.Subresource);
        await Conflict(() => scale.PatchAsync(parent, raw, new() { FieldManager = "patch" }));
        await scale.PatchAsync(parent, raw, new() { FieldManager = "patch", Force = true });
        Assert.Equal(4, parent.Spec.Replicas);
        Assert.Equal("Apply", Assert.Single(parent.Metadata.ManagedFields).Operation);
    }

    [Theory]
    [InlineData("2026-03-31T01:00:00")]
    [InlineData("2026-03-31 01:00:00Z")]
    [InlineData("2026-03-31T01:00:00+01")]
    [InlineData("2026-03-31T01:00:00+01:60")]
    [InlineData("2026-03-31T01:00:00+24:00")]
    [InlineData("2026-02-29T01:00:00Z")]
    public async Task ApplyValidatesTimestampsBeforeIgnoringServerFields(string timestamp)
    {
        var pod = new V1Pod { Metadata = new() { Name = "a", NamespaceProperty = "ns" } };
        var client = InMemoryFakeClient.Builder().WithObjects(pod).Build();
        foreach (var field in new[] { "deletionTimestamp", "creationTimestamp" })
        {
            var patch = new ApplyPatch(new JsonObject { ["metadata"] = new JsonObject { [field] = timestamp } }.ToJsonString());
            var error = await Assert.ThrowsAsync<KubeApiException>(() =>
                client.PatchAsync(pod, patch, new() { FieldManager = "ctrl" }));
            Assert.Equal("Invalid", error.Reason);
        }
    }

    [Theory]
    [InlineData("2026-03-31T01:00:00Z")]
    [InlineData("2026-03-31T01:00:00.123456789-07:30")]
    [InlineData("2026-03-31T01:00:00+08:00")]
    public async Task ApplyAcceptsZonedTimesAndNanoseconds(string timestamp)
    {
        var pod = new V1Pod { Metadata = new() { Name = "a", NamespaceProperty = "ns" } };
        var client = InMemoryFakeClient.Builder().WithObjects(pod).Build();
        var patch = new ApplyPatch($$$"""{"metadata":{"deletionTimestamp":"{{{timestamp}}}"}}""");
        await client.PatchAsync(pod, patch, new() { FieldManager = "ctrl" });
        Assert.Null(pod.Metadata.DeletionTimestamp);
    }

    [Fact]
    public async Task RejectsUnzonedManagedFieldTimesBeforeApplyStripsThem()
    {
        var pod = new V1Pod { Metadata = new() { Name = "a", NamespaceProperty = "ns" } };
        var client = InMemoryFakeClient.Builder().WithObjects(pod).Build();
        var patch = new ApplyPatch("""{"metadata":{"managedFields":[{"time":"2026-03-31T01:00:00"}]}}""");
        var error = await Assert.ThrowsAsync<KubeApiException>(() =>
            client.PatchAsync(pod, patch, new() { FieldManager = "ctrl" }));
        Assert.Equal("Invalid", error.Reason);
    }

    [Fact]
    public async Task ScaleRejectsBadPathsAndTypesWithoutCommitting()
    {
        var parent = Deployment();
        var client = InMemoryFakeClient.Builder().WithObjects(parent).Build();
        var scale = client.SubResource("scale");
        var before = parent.Metadata.ResourceVersion;
        await Assert.ThrowsAsync<KeyNotFoundException>(() => scale.PatchAsync(parent,
            new RawPatch(PatchType.JsonPatch, """[{"op":"remove","path":"/spec/missing"}]""")));
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => scale.PatchAsync(parent,
            new RawPatch(PatchType.MergePatch, """{"spec":{"replicas":2147483648}}""")));
        Assert.Equal(before, (await client.GetAsync<V1Deployment>(new("ns", "a"))).Metadata.ResourceVersion);
    }

    [Fact]
    public async Task ScaleDryRunCannotTransferParentOwnership()
    {
        var parent = Deployment();
        var client = new InMemoryFakeClient();
        await client.PatchAsync(parent, new ApplyPatch { FieldManager = "workload" });
        var scale = client.SubResource("scale");
        var change = new ApplyPatch("""{"spec":{"replicas":4}}""") { FieldManager = "scaler" };
        await scale.PatchAsync(parent, new V1Scale(), change, new() { Force = true, DryRun = ["All"] });
        await Conflict(() => client.PatchAsync(parent, change));
        Assert.Equal(8, (await client.GetAsync<V1Deployment>(new("ns", "a"))).Spec.Replicas);
        await scale.PatchAsync(parent, change);
        Assert.Equal(4, parent.Spec.Replicas);
        await Conflict(() => client.PatchAsync(parent,
            new ApplyPatch("""{"spec":{"replicas":8}}""") { FieldManager = "workload" }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScaleApplyTransfersExistingReplicaOwnershipWithoutForce(bool seeded)
    {
        var parent = UnstructuredObject.FromJson("""
            {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"a","namespace":"ns"},
             "spec":{"replicas":8}}
            """);
        InMemoryFakeClient client;
        if (seeded)
        {
            parent.SetNestedValue(JsonNode.Parse("""
                [{"manager":"workload","operation":"Apply","apiVersion":"apps/v1","fieldsType":"FieldsV1",
                  "fieldsV1":{"f:spec":{"f:replicas":{}}}}]
                """), "metadata", "managedFields");
            client = InMemoryFakeClient.Builder().WithObjects(parent).Build();
        }
        else
        {
            client = new InMemoryFakeClient();
            await client.CreateAsync(parent, new() { FieldManager = "workload" });
        }
        var scale = client.SubResource("scale");
        var change = new ApplyPatch("""{"spec":{"replicas":4}}""") { FieldManager = "scaler" };
        await scale.PatchAsync(parent, change);
        await scale.UpdateAsync(parent, new V1Scale { Spec = new() { Replicas = 6 } }, new() { FieldManager = "manual" });
        await Conflict(() => client.PatchAsync(parent, change));
        await scale.PatchAsync(parent, change);
        Assert.Equal(4, parent.GetNestedInt64("spec", "replicas"));
    }

    [Fact]
    public async Task CustomScaleUsesOptionalScaleVersionForUpdate()
    {
        var parent = UnstructuredObject.FromJson("""
            {"apiVersion":"example.org/v1","kind":"Widget","metadata":{"name":"a","namespace":"ns"},"spec":{"count":8}}
            """);
        var scheme = new Scheme().AddKnownType<FakeClientValidationTests.ScalableWidget>(parent.GroupVersionKind);
        var client = InMemoryFakeClient.Builder().WithScheme(scheme).WithObjects(parent).Build();
        var scale = client.SubResource("scale");
        var body = await scale.GetAsync<UnstructuredObject, V1Scale>(parent);
        parent.RemoveNestedField("metadata", "resourceVersion");
        var stale = body.Metadata.ResourceVersion;
        await scale.UpdateAsync(parent, body);
        body.Metadata.ResourceVersion = stale;
        await Conflict(() => scale.UpdateAsync(parent, body));
        body.Metadata.ResourceVersion = null;
        await scale.UpdateAsync(parent, body);
        await scale.PatchAsync(parent, body, new RawPatch(PatchType.MergePatch, """{"metadata":{"resourceVersion":null}}"""));
        Assert.Equal(8, body.Spec.Replicas);
    }

    [Fact]
    public async Task ReplicationControllerSortsRenderedPairs()
    {
        var parent = UnstructuredObject.FromJson("""
            {"apiVersion":"v1","kind":"ReplicationController","metadata":{"name":"a","namespace":"ns"},
             "spec":{"selector":{"app":"web","app.kubernetes.io/name":"api"}}}
            """);
        var client = InMemoryFakeClient.Builder().WithObjects(parent).Build();
        var scale = await client.SubResource("scale").GetAsync<UnstructuredObject, V1Scale>(parent);
        Assert.Equal("app.kubernetes.io/name=api,app=web", scale.Status.Selector);
    }
}
