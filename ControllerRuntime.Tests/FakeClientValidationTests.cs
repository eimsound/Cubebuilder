using System.Text.Json;
using System.Text.Json.Nodes;
using ControllerRuntime.Client;
using k8s.Models;
using KubeMachinery.Annotations;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed class FakeClientValidationTests
{
    private static V1Pod Pod(string name = "a") => new() { Metadata = new() { Name = name, NamespaceProperty = "ns" } };
    private static UnstructuredObject Raw(string json) => new(JsonNode.Parse(json)!.AsObject());

    private static async Task Invalid(Func<Task> operation) =>
        Assert.Equal("Invalid", (await Assert.ThrowsAsync<KubeApiException>(operation)).Reason);

    [Theory]
    [InlineData("""{"apiVersion":"v1","kind":"Pod","metadata":{"name":"a","Name":"b","namespace":"ns"}}""")]
    [InlineData("""{"apiVersion":"v1","kind":"Pod","metadata":{"name":"a","namespace":"ns","Namespace":"other"}}""")]
    [InlineData("""{"apiVersion":"v1","kind":"Pod","Kind":"Secret","metadata":{"name":"a","namespace":"ns"}}""")]
    [InlineData("""{"ApiVersion":"apps/v1","apiVersion":"v1","kind":"Pod","metadata":{"name":"a","namespace":"ns"}}""")]
    [InlineData("""{"apiVersion":"v1","kind":"Pod","Metadata":{"Name":"b"},"metadata":{"name":"a","namespace":"ns"}}""")]
    [InlineData("""{"apiVersion":"v1","kind":"Pod","metadata":{"name":"a","namespace":"ns","Labels":{"a":"1"},"labels":{"a":"2"}}}""")]
    public async Task AmbiguousTargetsAreRejectedBeforeLookupOrMutation(string json)
    {
        var target = Raw(json);
        var before = target.Content.DeepClone();
        Assert.Equal("Invalid", Assert.Throws<KubeApiException>(() => InMemoryFakeClient.Builder().WithObjects(target).Build()).Reason);
        var a = Pod();
        var b = Pod("b");
        var client = InMemoryFakeClient.Builder().WithObjects(a, b).Build();
        var events = new List<FakeClientWatchEvent>();
        client.OnEvent += events.Add;
        var patch = new RawPatch(PatchType.MergePatch, "{}");
        var status = client.SubResource("status");
        await Invalid(() => client.GetAsync(new("ns", "a"), target));
        await Invalid(() => client.CreateAsync(target));
        await Invalid(() => client.UpdateAsync(target));
        await Invalid(() => client.PatchAsync(target, patch));
        await Invalid(() => client.DeleteAsync(target));
        await Invalid(() => status.GetAsync(target));
        await Invalid(() => status.UpdateAsync(target));
        await Invalid(() => client.Status().PatchAsync(target, patch));
        await Invalid(() => status.UpdateAsync(a, target));
        await Invalid(() => status.PatchAsync(a, target, patch));
        await Invalid(() => client.SubResource("eviction").CreateAsync(target, new V1Eviction()));
        await Invalid(() => client.SubResource("eviction").CreateAsync(a, target));
        Assert.True(JsonNode.DeepEquals(before, target.Content));
        Assert.Empty(events);
        Assert.Equal(a.Metadata.ResourceVersion, (await client.GetAsync<V1Pod>(new("ns", "a"))).Metadata.ResourceVersion);
        Assert.Equal(b.Metadata.ResourceVersion, (await client.GetAsync<V1Pod>(new("ns", "b"))).Metadata.ResourceVersion);
    }

    [Theory]
    [InlineData("""{"metadata":{"finalizers":"hold"}}""")]
    [InlineData("""{"metadata":{"finalizers":[null]}}""")]
    [InlineData("""{"metadata":{"finalizers":[1]}}""")]
    [InlineData("""{"metadata":{"finalizers":[],"labels":{"Env":2}}}""")]
    [InlineData("""{"metadata":{"finalizers":null,"annotations":[]}}""")]
    [InlineData("""{"metadata":{"ownerReferences":"invalid"}}""")]
    [InlineData("""{"metadata":{"finalizers":[],"managedFields":{}}}""")]
    [InlineData("""{"metadata":{"finalizers":[],"generation":[]}}""")]
    [InlineData("""{"metadata":{"finalizers":[],"uid":{}}}""")]
    [InlineData("""{"metadata":{"finalizers":[],"creationTimestamp":123}}""")]
    [InlineData("""{"metadata":{"finalizers":[],"creationTimestamp":"invalid"}}""")]
    [InlineData("""{"metadata":{"finalizers":[],"deletionTimestamp":[]}}""")]
    [InlineData("""{"metadata":{"finalizers":[],"resourceVersion":[]}}""")]
    public async Task MalformedMetadataCannotFinalizeDeletion(string payload)
    {
        var pod = Pod();
        pod.Metadata.Finalizers = ["hold"];
        var client = new InMemoryFakeClient();
        await client.CreateAsync(pod);
        await client.DeleteAsync(pod);
        var before = KubeJsonSerializer.Serialize(pod);
        var events = new List<FakeClientWatchEvent>();
        client.OnEvent += events.Add;
        var raw = Raw(before);
        var missing = Pod("missing");
        foreach (var patch in new IPatch[]
                 {
                     new RawPatch(PatchType.MergePatch, payload),
                     new RawPatch(PatchType.ApplyPatch, payload),
                     new ApplyPatch(payload)
                 })
        {
            var options = new PatchOptions { FieldManager = "ctrl" };
            await Invalid(() => client.PatchAsync(pod, patch, options));
            await Invalid(() => client.PatchAsync(raw, patch, options));
            if (patch.Type == PatchType.ApplyPatch)
                await Invalid(() => client.PatchAsync(missing, patch, options));
        }
        Assert.Single(await client.ListAsync<V1Pod>());
        Assert.Equal(before, KubeJsonSerializer.Serialize(pod));
        Assert.Equal(before, raw.Content.ToJsonString());
        Assert.Equal(before, KubeJsonSerializer.Serialize(await client.GetAsync<V1Pod>(new("ns", "a"))));
        Assert.Empty(events);
    }

    [Fact]
    public async Task CreateValidatesThenClearsDeletionTimestampBeforePersisting()
    {
        var client = new InMemoryFakeClient();
        await Invalid(() => client.CreateAsync(Raw("""
            {"apiVersion":"v1","kind":"Pod","metadata":{"name":"a","namespace":"ns","deletionTimestamp":[]}}
            """)));

        var pod = Pod();
        pod.Metadata.DeletionTimestamp = DateTime.UnixEpoch;
        pod.Metadata.DeletionGracePeriodSeconds = 5;
        await client.CreateAsync(pod);
        Assert.Null(pod.Metadata.DeletionTimestamp);
        Assert.Equal(5, pod.Metadata.DeletionGracePeriodSeconds);
        await client.PatchAsync(pod, new RawPatch(PatchType.MergePatch, """{"metadata":{"labels":{"app":"web"}}}"""));
        var stored = await client.GetAsync<V1Pod>(new("ns", "a"));
        Assert.Null(stored.Metadata.DeletionTimestamp);
        Assert.Equal("web", stored.Metadata.Labels["app"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApplyAllowsDeletionTimestampOnCreateAndIgnoresEditsOnUpdate(bool deleting)
    {
        var client = new InMemoryFakeClient();
        var pod = Pod();
        // Separate managers keep omission of a previously applied finalizer or label from pruning it.
        if (deleting)
            await client.PatchAsync(pod, new ApplyPatch("""
                {"metadata":{"finalizers":["hold"],"deletionTimestamp":"1970-01-01T00:00:00Z"}}
                """) { FieldManager = "creator" });
        else
            await client.CreateAsync(pod);

        DateTime? expected = deleting ? DateTime.UnixEpoch : null;
        Assert.Equal(expected, pod.Metadata.DeletionTimestamp);
        await client.PatchAsync(pod, new ApplyPatch("""
            {"metadata":{"deletionTimestamp":"2001-01-01T00:00:00Z","labels":{"app":"web"}}}
            """) { FieldManager = "ctrl" });
        Assert.Equal(expected, pod.Metadata.DeletionTimestamp);
        Assert.Equal("web", pod.Metadata.Labels["app"]);
        await client.PatchAsync(pod, new RawPatch(PatchType.ApplyPatch, """{"metadata":{"deletionTimestamp":null}}"""),
            new() { FieldManager = "timestamp-editor" });
        var stored = await client.GetAsync<V1Pod>(new("ns", "a"));
        Assert.Equal(expected, stored.Metadata.DeletionTimestamp);
        Assert.Equal("web", stored.Metadata.Labels["app"]);
    }

    [Theory]
    [InlineData(PatchType.MergePatch)]
    [InlineData(PatchType.StrategicMergePatch)]
    [InlineData(PatchType.JsonPatch)]
    public async Task PatchCannotForgeChangeOrClearDeletionTimestamp(PatchType type)
    {
        var client = new InMemoryFakeClient();
        var pod = Pod();
        // The applying manager must own the set item to prune it during deletion.
        await client.PatchAsync(pod, new ApplyPatch("""{"metadata":{"finalizers":["hold"]}}""") { FieldManager = "ctrl" });
        var events = new List<FakeClientWatchEvent>();
        client.OnEvent += events.Add;

        async Task Reject(string json, string operations)
        {
            var before = KubeJsonSerializer.Serialize(pod);
            var patch = new RawPatch(type, type == PatchType.JsonPatch ? operations : json);
            var error = await Assert.ThrowsAsync<KubeApiException>(() =>
                client.PatchAsync(pod, patch, new() { FieldManager = "ctrl" }));
            Assert.Equal("Invalid", error.Reason);
            Assert.Equal("metadata.deletionTimestamp field is immutable", error.Message);
            Assert.Equal(before, KubeJsonSerializer.Serialize(pod));
            Assert.Equal(before, KubeJsonSerializer.Serialize(await client.GetAsync<V1Pod>(new("ns", "a"))));
            Assert.Empty(events);
        }

        const string change = """{"metadata":{"deletionTimestamp":"2001-01-01T00:00:00Z"}}""";
        const string add = """[{"op":"add","path":"/metadata/deletionTimestamp","value":"2001-01-01T00:00:00Z"}]""";
        await Reject(change, add);
        await client.DeleteAsync(pod);
        events.Clear();
        await Reject(change, add);
        await Reject("""{"metadata":{"finalizers":[],"deletionTimestamp":null}}""", """
            [{"op":"remove","path":"/metadata/deletionTimestamp"},{"op":"replace","path":"/metadata/finalizers","value":[]}]
            """);

        await client.PatchAsync(pod, new ApplyPatch("""{"metadata":{"finalizers":[]}}""") { FieldManager = "ctrl" });
        Assert.Equal(FakeWatchEventType.Deleted, Assert.Single(events).Type);
        Assert.Empty(await client.ListAsync<V1Pod>());
    }

    [Fact]
    public async Task UpdateCannotForgeChangeOrClearDeletionTimestamp()
    {
        var client = new InMemoryFakeClient();
        var pod = Pod();
        pod.Metadata.Finalizers = ["hold"];
        await client.CreateAsync(pod);
        var copy = await client.GetAsync<V1Pod>(new("ns", "a"));
        copy.Metadata.DeletionTimestamp = DateTime.UnixEpoch;
        await Invalid(() => client.UpdateAsync(copy));
        await client.DeleteAsync(pod);
        copy = await client.GetAsync<V1Pod>(new("ns", "a"));
        copy.Metadata.Finalizers.Clear();
        copy.Metadata.DeletionTimestamp = DateTime.UnixEpoch;
        await Invalid(() => client.UpdateAsync(copy));
        copy.Metadata.DeletionTimestamp = null;
        await Invalid(() => client.UpdateAsync(copy));
        Assert.Equal(KubeJsonSerializer.Serialize(pod), KubeJsonSerializer.Serialize(await client.GetAsync<V1Pod>(new("ns", "a"))));
    }

    [Fact]
    public async Task FailedResponseDecodingPreservesCallerStoreAndWatches()
    {
        var client = new InMemoryFakeClient();
        var pod = Pod();
        var before = KubeJsonSerializer.Serialize(pod);
        var events = new List<FakeClientWatchEvent>();
        client.OnEvent += events.Add;
        var invalid = Raw("""{"apiVersion":"v1","kind":"Pod","metadata":{"name":"a","namespace":"ns"},"spec":{"containers":42}}""");
        var original = invalid.Content.DeepClone();
        await Assert.ThrowsAsync<JsonException>(() => client.CreateAsync(invalid));
        Assert.True(JsonNode.DeepEquals(original, invalid.Content));
        await Assert.ThrowsAsync<JsonException>(() => client.PatchAsync(pod,
            new ApplyPatch("""{"spec":{"containers":42}}""") { FieldManager = "test" }));
        Assert.Empty(await client.ListAsync<V1Pod>());
        Assert.Equal(before, KubeJsonSerializer.Serialize(pod));
        Assert.Empty(events);

        pod.Metadata.Finalizers = ["hold"];
        await client.CreateAsync(pod);
        await client.DeleteAsync(pod);
        events.Clear();
        before = KubeJsonSerializer.Serialize(pod);
        invalid.Metadata.ResourceVersion = pod.Metadata.ResourceVersion;
        original = invalid.Content.DeepClone();
        await Assert.ThrowsAsync<JsonException>(() => client.UpdateAsync(invalid));
        Assert.True(JsonNode.DeepEquals(original, invalid.Content));
        await Assert.ThrowsAsync<JsonException>(() => client.PatchAsync(pod, new RawPatch(PatchType.MergePatch,
            """{"metadata":{"finalizers":[]},"spec":{"containers":42}}""")));
        await Assert.ThrowsAsync<JsonException>(() => client.PatchAsync(pod, new RawPatch(PatchType.MergePatch,
            """{"metadata":{"finalizers":[]},"status":{"phase":[]}}""")));
        await Assert.ThrowsAsync<JsonException>(() => client.Status().PatchAsync(pod,
            new RawPatch(PatchType.MergePatch, """{"status":{"phase":[]}}""")));
        var body = Raw(before);
        body.Content["status"] = JsonNode.Parse("""{"phase":42}""");
        original = body.Content.DeepClone();
        await Assert.ThrowsAsync<JsonException>(() => client.SubResource("status").UpdateAsync(pod, body));
        Assert.True(JsonNode.DeepEquals(original, body.Content));
        var eviction = Raw("""{"ApiVersion":"policy/v1","Kind":"Eviction","deleteOptions":{"preconditions":{"uid":"wrong"}}}""");
        original = eviction.Content.DeepClone();
        var error = await Assert.ThrowsAsync<KubeApiException>(() => client.SubResource("eviction").CreateAsync(pod, eviction));
        Assert.Equal("Conflict", error.Reason);
        Assert.True(JsonNode.DeepEquals(original, eviction.Content));
        Assert.Equal(before, KubeJsonSerializer.Serialize(pod));
        Assert.Equal(before, KubeJsonSerializer.Serialize(await client.GetAsync<V1Pod>(new("ns", "a"))));
        Assert.Empty(events);
    }

    [Theory]
    [InlineData("apps/v1", "Deployment")]
    [InlineData("apps/v1", "ReplicaSet")]
    [InlineData("apps/v1", "StatefulSet")]
    [InlineData("v1", "ReplicationController")]
    public async Task ScaleSupportsBuiltInWorkloads(string version, string kind)
    {
        var parent = new UnstructuredObject { ApiVersion = version, Kind = kind, Name = "a", Namespace = "ns" };
        var client = InMemoryFakeClient.Builder().WithObjects(parent).Build();
        var scale = client.SubResource("scale");
        var value = await scale.GetAsync<UnstructuredObject, V1Scale>(parent);
        Assert.Equal(1, value.Spec.Replicas);
        Assert.Null(value.Status.Selector);
        value.Spec.Replicas = 7;
        await scale.UpdateAsync(parent, value);
        Assert.Equal(7, (await scale.GetAsync<UnstructuredObject, V1Scale>(parent)).Spec.Replicas);
    }

    [Theory]
    [InlineData("apps/v1", "Deployment")]
    [InlineData("apps/v1", "ReplicaSet")]
    [InlineData("apps/v1", "StatefulSet")]
    [InlineData("v1", "ReplicationController")]
    public async Task ScaleFormatsBuiltInSelectors(string version, string kind)
    {
        var parent = new UnstructuredObject { ApiVersion = version, Kind = kind, Name = "a", Namespace = "ns" };
        parent.SetNestedValue(new JsonObject(), "spec", "selector");
        var client = InMemoryFakeClient.Builder().WithObjects(parent).Build();
        var scale = client.SubResource("scale");
        var rc = kind == "ReplicationController";
        Assert.Equal(rc ? "" : "&LabelSelector{MatchLabels:map[string]string{},MatchExpressions:[]LabelSelectorRequirement{},}",
            (await scale.GetAsync<UnstructuredObject, V1Scale>(parent)).Status.Selector);
        parent.SetNestedValue(JsonNode.Parse(rc ? """{"z":"last","a":"first"}""" : """
            {"matchLabels":{"z":"last","a":"first"},"matchExpressions":[
                {"key":"zone","operator":"In","values":["b","a"]},
                {"key":"tier","operator":"NotIn","values":["x","d"]},
                {"key":"ready","operator":"Exists"},{"key":"debug","operator":"DoesNotExist"}]}
            """), "spec", "selector");
        await client.UpdateAsync(parent);
        var value = await scale.GetAsync<UnstructuredObject, V1Scale>(parent);
        const string expected = "&LabelSelector{MatchLabels:map[string]string{a: first,z: last,}," +
            "MatchExpressions:[]LabelSelectorRequirement{" +
            "LabelSelectorRequirement{Key:zone,Operator:In,Values:[b a],}," +
            "LabelSelectorRequirement{Key:tier,Operator:NotIn,Values:[x d],}," +
            "LabelSelectorRequirement{Key:ready,Operator:Exists,Values:[],}," +
            "LabelSelectorRequirement{Key:debug,Operator:DoesNotExist,Values:[],},},}";
        Assert.Equal(rc ? "a=first,z=last" : expected, value.Status.Selector);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScaleReplacementDefaultsMissingReplicasToZero(bool singleObject)
    {
        var parent = new V1Deployment
        {
            Metadata = new() { Name = "a", NamespaceProperty = "ns" },
            Spec = new() { Replicas = 8 }
        };
        var client = InMemoryFakeClient.Builder().WithObjects(parent).Build();
        var scale = client.SubResource("scale");
        if (singleObject)
        {
            parent.Spec.Replicas = null;
            await scale.UpdateAsync(parent);
            Assert.Equal(0, parent.Spec.Replicas);
        }
        else
        {
            var body = new V1Scale { Spec = new() };
            await scale.UpdateAsync(parent, body);
            Assert.Equal(0, body.Spec.Replicas);
        }
        Assert.Equal(0, (await client.GetAsync<V1Deployment>(new("ns", "a"))).Spec.Replicas);
    }

    [Fact]
    public async Task ScaleReadDefaultStaysVirtualOnMergeAndBecomesZeroOnApply()
    {
        var parent = new V1Deployment { Metadata = new() { Name = "a", NamespaceProperty = "ns" } };
        var client = InMemoryFakeClient.Builder().WithObjects(parent).Build();
        var scale = client.SubResource("scale");
        await scale.PatchAsync(parent, new RawPatch(PatchType.MergePatch, """{"spec":{}}"""));
        Assert.Null(parent.Spec);
        Assert.Null((await client.GetAsync<V1Deployment>(new("ns", "a"))).Spec);
        Assert.Equal(1, (await scale.GetAsync<V1Deployment, V1Scale>(parent)).Spec.Replicas);
        await scale.PatchAsync(parent, new ApplyPatch { FieldManager = "ctrl" });
        Assert.NotNull(parent.Spec);
        Assert.Equal(0, parent.Spec.Replicas);
    }

    [Fact]
    public async Task LegacyScaleRequiresRegisteredWorkloadGvk()
    {
        var parent = new UnstructuredObject { ApiVersion = "extensions/v1beta1", Kind = "Deployment", Name = "a", Namespace = "ns" };
        var scheme = new Scheme();
        var client = InMemoryFakeClient.Builder().WithScheme(scheme).WithObjects(parent).Build();
        var scale = client.SubResource("scale");
        Assert.Equal("NotFound", (await Assert.ThrowsAsync<KubeApiException>(() => scale.GetAsync(parent))).Reason);
        scheme.AddKnownType<V1Deployment>(parent.GroupVersionKind);
        Assert.Equal(1, (await scale.GetAsync<UnstructuredObject, V1Scale>(parent)).Spec.Replicas);
    }

    [KubebuilderSubresourceScale(SpecReplicasPath = ".spec.count", StatusReplicasPath = ".status.readyReplicas",
        LabelSelectorPath = ".status.pods")]
    public sealed class ScalableWidget : CustomResource<WidgetAlphaSpec, ScalableStatus>;

    public sealed class ScalableStatus
    {
        public int ReadyReplicas { get; set; }
        public string? Phase { get; set; }
        public string? Pods { get; set; }
    }

    [Fact]
    public async Task CustomScaleUsesRegisteredReplicaPaths()
    {
        var gvk = new GroupVersionKind("example.org", "v1", "Deployment");
        var parent = Raw("""
            {"apiVersion":"example.org/v1","kind":"Deployment","metadata":{"name":"a","namespace":"ns"},
             "spec":{"count":4},"status":{"readyReplicas":2}}
            """);
        var scheme = new Scheme().AddKnownType<WidgetV1Alpha1>(gvk);
        var client = InMemoryFakeClient.Builder().WithScheme(scheme).WithObjects(parent).Build();
        var scale = client.SubResource("scale");
        Assert.Equal("NotFound", (await Assert.ThrowsAsync<KubeApiException>(() => scale.GetAsync(parent))).Reason);
        scheme.AddKnownType<ScalableWidget>(gvk);
        var value = await scale.GetAsync<UnstructuredObject, V1Scale>(parent);
        Assert.Equal(4, value.Spec.Replicas);
        Assert.Equal(2, value.Status.Replicas);
        await scale.PatchAsync(parent, value, new RawPatch(PatchType.MergePatch, """{"spec":{"replicas":7}}"""));
        var stored = Assert.Single(await client.ListAsync(gvk));
        Assert.Equal(7, stored.GetNestedInt64("spec", "count"));
        Assert.Null(stored.GetNestedNode("spec", "replicas"));
    }

    [Fact]
    public async Task BadScalePayloadLeavesBothParentAndResponseUntouched()
    {
        var parent = new V1Deployment { Metadata = new() { Name = "a", NamespaceProperty = "ns" } };
        var client = InMemoryFakeClient.Builder().WithObjects(parent).Build();
        var scale = client.SubResource("scale");
        var body = await scale.GetAsync<V1Deployment, V1Scale>(parent);
        var beforeParent = KubeJsonSerializer.Serialize(parent);
        var beforeBody = KubeJsonSerializer.Serialize(body);
        var events = new List<FakeClientWatchEvent>();
        client.OnEvent += events.Add;
        await Assert.ThrowsAsync<JsonException>(() => scale.PatchAsync(parent, body,
            new RawPatch(PatchType.MergePatch, """{"spec":{"replicas":"wrong"}}""")));
        Assert.Equal(beforeBody, KubeJsonSerializer.Serialize(body));
        Assert.Equal(beforeParent, KubeJsonSerializer.Serialize(parent));
        Assert.Equal(beforeParent, KubeJsonSerializer.Serialize(await client.GetAsync<V1Deployment>(new("ns", "a"))));
        Assert.Empty(events);
    }

    [Fact]
    public async Task SeedDropsWrongCaseObjectMetaAndUnknownTypedFields()
    {
        var pod = Raw("""
            {"ApiVersion":"v1","Kind":"Pod","Metadata":{"Annotations":{},"CreationTimestamp":"2026-01-01T00:00:00Z",
             "DeletionGracePeriodSeconds":5,"DeletionTimestamp":"2026-01-01T01:00:00Z","Finalizers":["hold"],
             "GenerateName":"p-","Generation":17,"Labels":{},"ManagedFields":[],"name":"a","namespace":"ns",
             "OwnerReferences":[],"ResourceVersion":"7","SelfLink":"url","Uid":"uid","Extra":"custom"}}
            """);
        var client = InMemoryFakeClient.Builder().WithObjects(pod).Build();
        var stored = await client.GetAsync(new("ns", "a"), Raw("""{"APIVERSION":"v1","KIND":"Pod"}"""));
        var metadata = stored.Content["metadata"]!.AsObject();
        Assert.False(metadata.ContainsKey("Extra"));
        Assert.Equal(6, metadata.Count);
        Assert.Equal("1", metadata["generation"]!.ToString());
        Assert.NotEqual("7", metadata["resourceVersion"]!.ToString());
        Assert.NotEqual("uid", metadata["uid"]!.ToString());
        Assert.All(metadata, field => Assert.True(char.IsLower(field.Key[0]), field.Key));
        Assert.True(JsonNode.DeepEquals(pod.Content, stored.Content));
    }

    [Theory]
    [InlineData("""{"labels":{"App":null}}""")]
    [InlineData("""{"annotations":{"Note":null}}""")]
    [InlineData("""{"ownerReferences":[null]}""")]
    [InlineData("""{"managedFields":[null]}""")]
    public async Task NullMetadataEntriesAreInvalidEvenOnUnknownResources(string metadata)
    {
        var client = new InMemoryFakeClient();
        var target = Raw("""{"apiVersion":"test.io/v1","kind":"Example","metadata":{"name":"a","namespace":"ns"}}""");
        await client.CreateAsync(target);
        var before = target.Content.DeepClone();
        var patch = new RawPatch(PatchType.JsonPatch, $$"""
            [{"op":"replace","path":"/Metadata","value":{{metadata}}},
             {"op":"add","path":"/Metadata/name","value":"a"},{"op":"add","path":"/Metadata/namespace","value":"ns"}]
            """);
        await Invalid(() => client.PatchAsync(target, patch));
        Assert.True(JsonNode.DeepEquals(before, target.Content));
        Assert.True(JsonNode.DeepEquals(before, Assert.Single(await client.ListAsync(target.GroupVersionKind)).Content));
    }

    [Theory]
    [InlineData("metadata")]
    [InlineData("kind")]
    [InlineData("apiVersion")]
    [InlineData("spec")]
    [InlineData("custom")]
    [InlineData("eviction")]
    [InlineData("scale")]
    [InlineData("status")]
    public async Task UnsupportedSubresourceVerbsCannotWriteParentFields(string resource)
    {
        var pod = Pod();
        var client = InMemoryFakeClient.Builder().WithObjects(pod).Build();
        var sub = client.SubResource(resource);
        var before = KubeJsonSerializer.Serialize(pod);
        var events = new List<FakeClientWatchEvent>();
        client.OnEvent += events.Add;
        static async Task NotFound(Func<Task> operation) =>
            Assert.Equal("NotFound", (await Assert.ThrowsAsync<KubeApiException>(operation)).Reason);

        if (resource != "eviction") await NotFound(() => sub.CreateAsync(pod, pod));
        if (resource != "status")
        {
            await NotFound(() => sub.GetAsync(pod));
            await NotFound(() => sub.UpdateAsync(pod, Pod("b")));
            await NotFound(() => sub.PatchAsync(pod, new RawPatch(PatchType.MergePatch, """{"kind":"ConfigMap"}""")));
        }
        Assert.Empty(events);
        Assert.Equal(before, KubeJsonSerializer.Serialize(pod));
        Assert.Equal(before, KubeJsonSerializer.Serialize(await client.GetAsync<V1Pod>(new("ns", "a"))));
    }

    [Fact]
    public async Task MergeFromCanonicalizesBothSnapshotsWithoutMutatingTarget()
    {
        var pod = Pod();
        pod.Metadata.ResourceVersion = "42";
        var client = InMemoryFakeClient.Builder().WithObjects(pod).Build();
        var target = Raw("""
            {"ApiVersion":"v1","Kind":"Pod","Metadata":{"name":"a","namespace":"ns","resourceVersion":"42"}}
            """);
        var patch = new MergeFromPatch(target, optimisticLock: true);
        target.Content["Metadata"]!["labels"] = JsonNode.Parse("""{"Env":"prod","env":"dev"}""");
        target.Content["metadata"] = JsonNode.Parse("""{"annotations":{"Key":"A","key":"B"}}""");
        var before = target.Content.DeepClone();
        var expected = JsonNode.Parse("""
            {"metadata":{"resourceVersion":"42","labels":{"Env":"prod","env":"dev"},"annotations":{"Key":"A","key":"B"}}}
            """);
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(patch.Data(target))));
        Assert.True(JsonNode.DeepEquals(before, target.Content));
        await client.PatchAsync(target, patch);
        Assert.False(target.Content.ContainsKey("Metadata"));
        var stored = await client.GetAsync<V1Pod>(new("ns", "a"));
        Assert.Equal(("prod", "dev"), (stored.Metadata.Labels["Env"], stored.Metadata.Labels["env"]));
        Assert.Equal(("A", "B"), (stored.Metadata.Annotations["Key"], stored.Metadata.Annotations["key"]));
    }

    [Fact]
    public async Task MergeFromTypedEditsOnPascalCaseEnvelopeStayIsolatedUntilCommit()
    {
        var client = InMemoryFakeClient.Builder().WithObjects(Pod()).Build();
        var target = Raw("""{"apiVersion":"v1","kind":"Pod","Metadata":{"name":"a","namespace":"ns"},"Status":{"phase":"Running"}}""");
        var patch = new MergeFromPatch(target);
        target.Metadata.Labels = new Dictionary<string, string> { ["App"] = "web" };
        var before = target.Content.DeepClone();
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"metadata":{"labels":{"App":"web"}}}"""), JsonNode.Parse(patch.Data(target))));
        await Invalid(() => client.PatchAsync(target, new RawPatch(PatchType.MergePatch, """{"metadata":{"uid":[]}}""")));
        Assert.True(JsonNode.DeepEquals(before, target.Content));
        await client.PatchAsync(target, patch);
        Assert.Equal("web", target.Labels["App"]);
        Assert.Equal("web", (await client.GetAsync<V1Pod>(new("ns", "a"))).Metadata.Labels["App"]);
    }

    [Fact]
    public void MergeFromRejectsConflictsInEitherSnapshot()
    {
        var target = Raw("""{"apiVersion":"v1","kind":"Pod","Metadata":{"Name":"a","Namespace":"ns"}}""");
        var patch = new MergeFromPatch(target);
        target.Content["Metadata"]!["name"] = "b";
        var before = target.Content.DeepClone();
        Assert.Equal("Invalid", Assert.Throws<KubeApiException>(() => patch.Data(target)).Reason);
        Assert.Equal("Invalid", Assert.Throws<KubeApiException>(() => new MergeFromPatch(target)).Reason);
        Assert.True(JsonNode.DeepEquals(before, target.Content));
    }

    [Theory]
    [InlineData(PatchType.MergePatch)]
    [InlineData(PatchType.StrategicMergePatch)]
    [InlineData(PatchType.ApplyPatch)]
    [InlineData(PatchType.JsonPatch)]
    public async Task MetadataPatchesPreserveCaseSensitiveMapKeys(PatchType type)
    {
        var pod = Pod();
        pod.Metadata.Labels = new Dictionary<string, string> { ["existing"] = "present" };
        pod.Metadata.Annotations = new Dictionary<string, string> { ["Key"] = "original" };
        var client = InMemoryFakeClient.Builder().WithObjects(pod).Build();
        var target = Raw("""{"ApiVersion":"v1","Kind":"Pod","Metadata":{"name":"a","namespace":"ns"}}""");
        var payload = type == PatchType.JsonPatch ? """
            [{"op":"add","path":"/Metadata/labels/other","value":"added"},
             {"op":"add","path":"/Metadata/labels/Env","value":"prod"},
             {"op":"add","path":"/Metadata/labels/env","value":"dev"},
             {"op":"copy","from":"/Metadata/annotations/Key","path":"/Metadata/annotations/key"},
             {"op":"replace","path":"/Metadata/annotations/key","value":"added"}]
            """ : """
            {"Metadata":{"labels":{"other":"added","Env":"prod","env":"dev"},"annotations":{"key":"added"}}}
            """;
        await client.PatchAsync(target, new RawPatch(type, payload), new() { FieldManager = "test" });
        Assert.False(target.Content.ContainsKey("Metadata"));
        Assert.False(target.Content["metadata"]!.AsObject().ContainsKey("Labels"));
        var typed = Assert.Single(await client.ListAsync<V1Pod>(new() { LabelSelector = "existing=present,other=added,Env=prod,env=dev" }));
        Assert.Equal("present", typed.Metadata.Labels["existing"]);
        Assert.Equal("added", typed.Metadata.Labels["other"]);
        Assert.Equal("prod", typed.Metadata.Labels["Env"]);
        Assert.Equal("dev", typed.Metadata.Labels["env"]);
        Assert.Equal("original", typed.Metadata.Annotations["Key"]);
        Assert.Equal("added", typed.Metadata.Annotations["key"]);
    }
}
