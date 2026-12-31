using System.Net;
using System.Text.Json.Nodes;
using ControllerRuntime.Cache;
using ControllerRuntime.Client;
using k8s;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed partial class ProductionHardeningTests
{
    [Fact]
    public async Task UnstructuredScale_RestoresScaleOnGetAndWriteAndKeepsParentIdentity()
    {
        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(Json("""
            {"metadata":{"name":"web","namespace":"ns"},"spec":{"replicas":3}}
            """)));
        using var http = new HttpClient(handler);
        using var client = new KubernetesApiClient(http, new Uri("https://kube.mock"));
        var deploymentGvk = new GroupVersionKind("apps", "v1", "Deployment");
        var scaleGvk = new GroupVersionKind("autoscaling", "v1", "Scale");
        var deployment = new UnstructuredObject { GroupVersionKind = deploymentGvk, Name = "web", Namespace = "ns" };
        var scales = client.SubResource("scale");
        var scale = await scales.GetAsync<UnstructuredObject, UnstructuredObject>(deployment);
        Assert.Equal(scaleGvk, scale.GroupVersionKind);
        await scales.UpdateAsync(deployment, scale);
        Assert.Equal(scaleGvk, scale.GroupVersionKind);
        await scales.PatchAsync(deployment, scale, new ApplyPatch { FieldManager = "ctrl" });
        Assert.Equal(scaleGvk, scale.GroupVersionKind);
        await scales.UpdateAsync(deployment);
        Assert.Equal(deploymentGvk, deployment.GroupVersionKind);

        var writes = handler.Calls.Where(c => c.Body != null);
        Assert.Equal([scaleGvk, scaleGvk, scaleGvk],
            writes.Select(c => new UnstructuredObject(JsonNode.Parse(c.Body!)!.AsObject()).GroupVersionKind));
        Assert.All(handler.Calls, c => Assert.Equal("/apis/apps/v1/namespaces/ns/deployments/web/scale", c.Uri.AbsolutePath));
    }

    [Fact]
    public async Task SameClrType_SubresourcesHonorExplicitBodyAndOnlyStatusDefaultsToParent()
    {
        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(Json("{}")));
        using var http = new HttpClient(handler);
        using var client = new KubernetesApiClient(http, new Uri("https://kube.mock"));
        var pod = new UnstructuredObject { ApiVersion = "v1", Kind = "Pod", Name = "web", Namespace = "ns" };
        var eviction = new UnstructuredObject { ApiVersion = "policy/v1", Kind = "Eviction" };
        await client.SubResource("eviction").CreateAsync(pod, eviction);
        Assert.Equal(new GroupVersionKind("policy", "v1", "Eviction"), eviction.GroupVersionKind);
        var status = new UnstructuredObject { Kind = "Alternate" };
        await client.SubResource("status").UpdateAsync(pod, status);
        Assert.Equal(new GroupVersionKind("", "v1", "Alternate"), status.GroupVersionKind);
        Assert.True((await client.SubResource("custom").GetAsync(pod)).GroupVersionKind.IsEmpty);
    }

    [Fact]
    public async Task FakeEviction_RequiresResolvedPodAndEvictionAndHonorsUnstructuredOptions()
    {
        static V1ObjectMeta Metadata() => new() { Name = "foo", NamespaceProperty = "ns" };
        var pod = new V1Pod { Metadata = Metadata() };
        var secret = new V1Secret { Metadata = Metadata() };
        var client = InMemoryFakeClient.Builder().WithObjects(pod, secret).Build();
        var evictions = client.SubResource("eviction");
        var wrongParent = new V1Pod { Kind = "Secret", Metadata = Metadata() };
        var error = await Assert.ThrowsAsync<KubeApiException>(() => evictions.CreateAsync(wrongParent, new V1Eviction()));
        Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
        await AssertInvalidIdentityAsync(() => evictions.CreateAsync(pod, new V1Eviction { Kind = "Secret" }));
        await AssertInvalidIdentityAsync(() => evictions.CreateAsync(pod, new UnstructuredObject()));
        Assert.Equal(secret.Metadata.ResourceVersion, Assert.Single(await client.ListAsync<V1Secret>()).Metadata.ResourceVersion);
        Assert.Equal(pod.Metadata.ResourceVersion, Assert.Single(await client.ListAsync<V1Pod>()).Metadata.ResourceVersion);

        await evictions.CreateAsync(pod, new V1Eviction());
        Assert.Empty(await client.ListAsync<V1Pod>());
        var target = new UnstructuredObject { ApiVersion = "v1", Kind = "Pod", Metadata = Metadata() };
        await client.CreateAsync(target);
        var eviction = new UnstructuredObject { ApiVersion = "policy/v1", Kind = "Eviction" };
        eviction.Content["deleteOptions"] = JsonNode.Parse("""{"preconditions":{"uid":"other"}}""");
        var conflict = await Assert.ThrowsAsync<KubeApiException>(() => evictions.CreateAsync(target, eviction));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        eviction.Content["deleteOptions"] = JsonNode.Parse("""{"dryRun":["All"]}""");
        await evictions.CreateAsync(target, eviction);
        Assert.Single(await client.ListAsync<V1Pod>());
        eviction.Content.Remove("deleteOptions");
        await evictions.CreateAsync(target, eviction);
        Assert.Empty(await client.ListAsync<V1Pod>());
        Assert.Single(await client.ListAsync<V1Secret>());
    }

    private static async Task AssertInvalidIdentityAsync(Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<KubeApiException>(action);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, error.StatusCode);
        Assert.Equal("Invalid", error.Reason);
    }

    [Theory]
    [InlineData(PatchType.MergePatch, """{"kind":"Secret"}""")]
    [InlineData(PatchType.JsonPatch, """[{"op":"replace","path":"/apiVersion","value":"apps/v1"}]""")]
    [InlineData(PatchType.ApplyPatch, """{"kind":"Secret"}""")]
    [InlineData(PatchType.MergePatch, """{"apiVersion":"a/b/c"}""")]
    [InlineData(PatchType.MergePatch, """{"kind":42}""")]
    [InlineData(PatchType.MergePatch, """{"Kind":"Secret"}""")]
    [InlineData(PatchType.MergePatch, """{"ApiVersion":"apps/v1"}""")]
    [InlineData(PatchType.MergePatch, """{"Metadata":{"Name":"other","Namespace":"ns"}}""")]
    [InlineData(PatchType.MergePatch, """{"metadata":{"Namespace":"other"}}""")]
    [InlineData(PatchType.MergePatch, """{"Kind":"Secret","kind":"ConfigMap"}""")]
    [InlineData(PatchType.StrategicMergePatch, """{"Kind":"Secret"}""")]
    [InlineData(PatchType.StrategicMergePatch, """{"ApiVersion":"apps/v1"}""")]
    [InlineData(PatchType.StrategicMergePatch, """{"Metadata":{"Name":"other","Namespace":"ns"}}""")]
    [InlineData(PatchType.JsonPatch, """[{"op":"add","path":"/Kind","value":"Secret"}]""")]
    [InlineData(PatchType.JsonPatch, """[{"op":"replace","path":"/ApiVersion","value":"apps/v1"}]""")]
    [InlineData(PatchType.JsonPatch, """[{"op":"add","path":"/Metadata","value":{"Name":"other","Namespace":"ns"}}]""")]
    [InlineData(PatchType.JsonPatch, """[{"op":"replace","path":"/Metadata/Name","value":"other"}]""")]
    [InlineData(PatchType.JsonPatch, """[{"op":"add","path":"/metadata/Name","value":"other"}]""")]
    [InlineData(PatchType.ApplyPatch, """{"Kind":"Secret"}""")]
    [InlineData(PatchType.ApplyPatch, """{"ApiVersion":"apps/v1"}""")]
    [InlineData(PatchType.ApplyPatch, """{"Metadata":{"Name":"other","Namespace":"ns"}}""")]
    public async Task FakePatch_RejectsIdentityChangesWithoutChangingCallerOrStore(PatchType type, string json)
    {
        static V1ObjectMeta Metadata() => new() { Name = "foo", NamespaceProperty = "ns" };
        var config = new V1ConfigMap { Metadata = Metadata() };
        var secret = new V1Secret { Metadata = Metadata() };
        var client = InMemoryFakeClient.Builder().WithObjects(config, secret).Build();
        var version = config.Metadata.ResourceVersion;
        IPatch patch = type == PatchType.ApplyPatch ? new ApplyPatch(json) { FieldManager = "ctrl" } : new RawPatch(type, json);
        await AssertInvalidIdentityAsync(() => client.PatchAsync(config, patch));
        Assert.Equal(("v1", "ConfigMap", version), (config.ApiVersion, config.Kind, config.Metadata.ResourceVersion));
        var stored = Assert.Single(await client.ListAsync<V1ConfigMap>());
        Assert.Equal(("v1", "ConfigMap", version), (stored.ApiVersion, stored.Kind, stored.Metadata.ResourceVersion));
        Assert.Equal(("foo", "ns"), (config.Metadata.Name, config.Metadata.NamespaceProperty));
        Assert.Equal(("foo", "ns"), (stored.Metadata.Name, stored.Metadata.NamespaceProperty));
        await client.DeleteAsync(config);
        Assert.Empty(await client.ListAsync<V1ConfigMap>());
        Assert.Equal(secret.Metadata.ResourceVersion, Assert.Single(await client.ListAsync<V1Secret>()).Metadata.ResourceVersion);
    }

    [Fact]
    public async Task FakeApply_ValidatesCreationAndRestoresRemovedTypeFields()
    {
        var client = new InMemoryFakeClient();
        var target = new V1ConfigMap { Metadata = new() { Name = "foo", NamespaceProperty = "ns" } };
        var before = (target.ApiVersion, target.Kind);
        await AssertInvalidIdentityAsync(() => client.PatchAsync(target,
            new ApplyPatch("""{"apiVersion":"apps/v1"}""") { FieldManager = "ctrl" }));
        Assert.Equal(before, (target.ApiVersion, target.Kind));
        Assert.Empty(await client.ListAsync<V1ConfigMap>());
        await client.PatchAsync(target, new ApplyPatch { FieldManager = "ctrl" });
        await client.PatchAsync(target, new RawPatch(PatchType.MergePatch, """{"kind":null,"apiVersion":null}"""));
        Assert.Equal(("v1", "ConfigMap"), (target.ApiVersion, target.Kind));
        var stored = Assert.Single(await client.ListAsync<V1ConfigMap>());
        Assert.Equal(("v1", "ConfigMap"), (stored.ApiVersion, stored.Kind));
    }

    [Theory]
    [InlineData("status")]
    [InlineData("scale")]
    public async Task FakeSubresource_ValidatesUpdateAndPatchBeforeChangingParent(string resource)
    {
        var deployment = new V1Deployment { Metadata = new() { Name = "web", NamespaceProperty = "ns" } };
        var client = InMemoryFakeClient.Builder().WithObjects(deployment).Build();
        var sub = client.SubResource(resource);
        var body = await sub.GetAsync<V1Deployment, UnstructuredObject>(deployment);
        var version = body.Metadata.ResourceVersion;
        var original = body.GroupVersionKind;
        await AssertInvalidIdentityAsync(() => sub.PatchAsync(deployment, body,
            new RawPatch(PatchType.MergePatch, """{"kind":"Secret"}""")));
        await AssertInvalidIdentityAsync(() => sub.PatchAsync(deployment, body,
            new RawPatch(PatchType.MergePatch, """{"Kind":"Secret"}""")));
        await AssertInvalidIdentityAsync(() => sub.PatchAsync(deployment, body,
            new RawPatch(PatchType.MergePatch, """{"Metadata":{"Name":"other"}}""")));
        var stale = await Assert.ThrowsAsync<KubeApiException>(() => sub.PatchAsync(deployment, body,
            new RawPatch(PatchType.MergePatch, """{"metadata":{"resourceVersion":"wrong"}}""")));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(original, body.GroupVersionKind);
        body.ApiVersion = "wrong/v1";
        await AssertInvalidIdentityAsync(() => sub.UpdateAsync(deployment, body));
        Assert.Equal("wrong/v1", body.ApiVersion);
        Assert.Equal(version, Assert.Single(await client.ListAsync<V1Deployment>()).Metadata.ResourceVersion);
    }

    [Fact]
    public async Task ClusterScope_UsesResolvedGvkAndIgnoresNamespaceAcrossClientOperations()
    {
        var fake = InMemoryFakeClient.Builder().WithObjects(new V1Node { Metadata = new() { Name = "web" } }).Build();
        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(Json("""
            {"apiVersion":"v1","kind":"Node","metadata":{"name":"web","resourceVersion":"1"}}
            """)));
        using var http = new HttpClient(handler);
        using var live = new KubernetesApiClient(http, new Uri("https://kube.mock"));
        static V1ConfigMap Target() => new() { Kind = "Node", Metadata = new() { Name = "web", NamespaceProperty = "prod" } };
        var key = new NamespacedName("prod", "web");
        foreach (var client in new IKubeClient[] { live, fake })
        {
            var node = await client.GetAsync<V1Node>(key);
            var update = Target();
            update.Metadata.ResourceVersion = node.Metadata.ResourceVersion;
            update.Metadata.Labels = new Dictionary<string, string> { ["updated"] = "yes" };
            await client.UpdateAsync(update);
            await client.PatchAsync(Target(), new RawPatch(PatchType.MergePatch, """{"metadata":{"labels":{"patched":"yes"}}}"""));
            await client.Status().PatchAsync(Target(), new RawPatch(PatchType.MergePatch, """{"status":{"phase":"Running"}}"""));
            var status = await client.SubResource("status").GetAsync<V1ConfigMap, V1Node>(Target());
            if (client == fake)
            {
                Assert.Equal("yes", status.Metadata.Labels["updated"]);
                Assert.Equal("yes", status.Metadata.Labels["patched"]);
                Assert.Equal("Running", status.Status.Phase);
                Assert.Null(status.Metadata.NamespaceProperty);
            }
            await client.DeleteAsync(Target());
        }
        const string path = "/api/v1/nodes/web";
        Assert.Equal([path, path, path, path + "/status", path + "/status", path], handler.Calls.Select(c => c.Uri.AbsolutePath));
        Assert.Empty(await fake.ListAsync<V1Node>());
        await fake.CreateAsync(Target());
        Assert.Single(await fake.ListAsync<V1Node>(new() { Namespace = "other" }));
        await fake.DeleteAllOfAsync<V1Node>(new() { Namespace = "other" });
        Assert.Empty(await fake.ListAsync<V1Node>());
        await fake.PatchAsync(Target(), new ApplyPatch { FieldManager = "ctrl" });
        var item = await fake.GetAsync(key, new UnstructuredObject { Kind = "Node", ApiVersion = "v1" });
        Assert.True(string.IsNullOrEmpty(item.Namespace));
        await Assert.ThrowsAsync<ArgumentException>(() => fake.GetAsync<V1Node>(new("prod", "../web")));
    }

    [Theory]
    [InlineData("""{"Kind":"Secret"}""")]
    [InlineData("""{"ApiVersion":"apps/v1"}""")]
    [InlineData("""{"Metadata":{"Name":"other","Namespace":"ns"}}""")]
    public async Task FakeApply_CreateRejectsCaseVariantIdentity(string json)
    {
        var client = new InMemoryFakeClient();
        var target = new V1ConfigMap { Metadata = new() { Name = "foo", NamespaceProperty = "ns" } };
        var before = (target.ApiVersion, target.Kind, target.Metadata.Name);
        await AssertInvalidIdentityAsync(() => client.PatchAsync(target, new ApplyPatch(json) { FieldManager = "ctrl" }));
        Assert.Equal(before, (target.ApiVersion, target.Kind, target.Metadata.Name));
        Assert.Empty(await client.ListAsync<V1ConfigMap>());
    }

    [Fact]
    public async Task FakeWrites_KeepMetadataFieldsAndUserKeysCaseSensitive()
    {
        var client = new InMemoryFakeClient();
        var pod = new UnstructuredObject { ApiVersion = "v1", Kind = "Pod", Name = "web", Namespace = "ns" };
        pod.Content["Kind"] = "Secret";
        await AssertInvalidIdentityAsync(() => client.CreateAsync(pod));
        Assert.Empty(await client.ListAsync<V1Pod>());
        pod.Content["Kind"] = "Pod";
        pod.Content["Status"] = JsonNode.Parse("""{"phase":"Failed"}""");
        await client.CreateAsync(pod);
        Assert.False(pod.Content.ContainsKey("Kind"));
        Assert.False(pod.Content.ContainsKey("Status"));
        var uid = pod.Uid;
        var created = pod.Content["metadata"]!["creationTimestamp"]!.ToString();
        pod.Content["Metadata"] = JsonNode.Parse("""{"Name":"other"}""");
        await AssertInvalidIdentityAsync(() => client.UpdateAsync(pod));
        pod.Content.Remove("Metadata");
        var stale = await Assert.ThrowsAsync<KubeApiException>(() => client.PatchAsync(pod,
            new RawPatch(PatchType.MergePatch, """{"metadata":{"resourceVersion":"wrong"}}""")));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        await AssertInvalidIdentityAsync(() => client.PatchAsync(pod,
            new RawPatch(PatchType.MergePatch, """{"metadata":{"deletionTimestamp":"2000-01-02T00:00:00Z"}}""")));
        await client.PatchAsync(pod, new RawPatch(PatchType.MergePatch, """
            {"ApiVersion":"v1","Kind":"Pod","metadata":{"Name":"web"},"Metadata":{"Uid":"bad","Generation":7,
            "CreationTimestamp":"2000-01-01T00:00:00Z",
            "Finalizers":["hold"],"labels":{"Name":"a","name":"b"}},"Status":{"phase":"Failed"}}
            """));
        Assert.Equal(uid, pod.Uid);
        Assert.Equal(created, pod.Content["metadata"]!["creationTimestamp"]!.ToString());
        Assert.False(pod.Content.ContainsKey("Metadata"));
        var stored = await client.GetAsync<V1Pod>(new("ns", "web"));
        Assert.Null(stored.Metadata.DeletionTimestamp);
        Assert.Equal(1, stored.Metadata.Generation);
        Assert.Null(stored.Metadata.Finalizers);
        Assert.Equal("a", stored.Metadata.Labels["Name"]);
        Assert.Equal("b", stored.Metadata.Labels["name"]);
        Assert.Null(stored.Status);
        await client.PatchAsync(stored, new RawPatch(PatchType.MergePatch, """{"metadata":{"finalizers":["hold"]}}"""));
        await client.DeleteAsync(stored);
        await AssertInvalidIdentityAsync(() => client.PatchAsync(stored,
            new RawPatch(PatchType.MergePatch, """{"metadata":{"finalizers":["hold","new"]}}""")));
    }

    [Theory]
    [InlineData("policy/v1", true)]
    [InlineData("policy/v1beta1", true)]
    [InlineData("example.io/v2", false)]
    public async Task FakeEviction_RestrictsPolicyVersions(string version, bool allowed)
    {
        var pod = new V1Pod { Metadata = new() { Name = "web", NamespaceProperty = "ns" } };
        var client = InMemoryFakeClient.Builder().WithObjects(pod).Build();
        var eviction = new UnstructuredObject { ApiVersion = version, Kind = "Eviction" };
        Task Evict() => client.SubResource("eviction").CreateAsync(pod, eviction);
        if (allowed)
        {
            await Evict();
            Assert.Empty(await client.ListAsync<V1Pod>());
        }
        else
        {
            await AssertInvalidIdentityAsync(Evict);
            Assert.Equal(pod.Metadata.Uid, Assert.Single(await client.ListAsync<V1Pod>()).Metadata.Uid);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SingleObjectScaleApplyUsesScaleIdentityAndReplicaSpec(bool explicitJson)
    {
        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(Json("""
            {"apiVersion":"autoscaling/v1","kind":"Scale","metadata":{"name":"web","namespace":"ns"},"spec":{"replicas":3}}
            """)));
        using var http = new HttpClient(handler);
        using var api = new KubernetesApiClient(http, new Uri("https://kube.mock"));
        var fake = new InMemoryFakeClient();
        foreach (var client in new IKubeClient[] { api, fake })
        {
            var deployment = new V1Deployment
            {
                ApiVersion = "apps/v1", Kind = "Deployment", Metadata = new() { Name = "web", NamespaceProperty = "ns" },
                Spec = new() { Replicas = 1, MinReadySeconds = 10 }
            };
            if (client == fake) await fake.CreateAsync(deployment);
            if (!explicitJson) deployment.Spec.Replicas = 3;
            var patch = explicitJson ? new ApplyPatch("""{"spec":{"replicas":3}}""") { FieldManager = "x" }
                                     : new ApplyPatch { FieldManager = "x" };
            await client.SubResource("scale").PatchAsync(deployment, patch, new() { Force = true });
            Assert.Equal(("apps/v1", "Deployment"), (deployment.ApiVersion, deployment.Kind));
            Assert.Equal(3, deployment.Spec.Replicas);
        }
        var stored = await fake.GetAsync<V1Deployment>(new("ns", "web"));
        Assert.Equal(3, stored.Spec.Replicas);
        Assert.Equal(10, stored.Spec.MinReadySeconds);
        var call = Assert.Single(handler.Calls);
        Assert.Equal("/apis/apps/v1/namespaces/ns/deployments/web/scale", call.Uri.AbsolutePath);
        var body = UnstructuredObject.FromJson(call.Body!);
        Assert.Equal(new GroupVersionKind("autoscaling", "v1", "Scale"), body.GroupVersionKind);
        Assert.Equal(3, body.GetNestedInt64("spec", "replicas"));
        Assert.Null(body.GetNestedNode("spec", "minReadySeconds"));
        if (!explicitJson) Assert.Equal(("ns", "web"), (body.Namespace, body.Name));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SingleObjectScaleApplyOmitsUnspecifiedReplicas(bool omitSpec)
    {
        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(Json("""
            {"apiVersion":"autoscaling/v1","kind":"Scale","spec":{"replicas":8}}
            """)));
        using var http = new HttpClient(handler);
        using var api = new KubernetesApiClient(http, new Uri("https://kube.mock"));
        var fake = new InMemoryFakeClient();
        await fake.CreateAsync(new V1Deployment
        {
            Metadata = new() { Name = "web", NamespaceProperty = "ns" },
            Spec = new() { Replicas = 8 }
        });
        foreach (var client in new IKubeClient[] { api, fake })
        {
            var deployment = new V1Deployment
            {
                Metadata = new() { Name = "web", NamespaceProperty = "ns" },
                Spec = omitSpec ? null : new() { MinReadySeconds = 10 }
            };
            await client.SubResource("scale").PatchAsync(deployment, new ApplyPatch { FieldManager = "ctrl" });
            Assert.NotNull(deployment.Spec);
            Assert.Equal(client == fake ? 0 : 8, deployment.Spec.Replicas);
            Assert.Equal("web", deployment.Metadata.Name);
            if (!omitSpec) Assert.Equal(10, deployment.Spec.MinReadySeconds);
        }
        Assert.Equal(0, (await fake.GetAsync<V1Deployment>(new("ns", "web"))).Spec.Replicas);
        Assert.False(JsonNode.Parse(Assert.Single(handler.Calls).Body!)!.AsObject().ContainsKey("spec"));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(null)]
    public async Task SingleObjectScalePutProjectsDeploymentAndDecodesOmittedZero(int? replicas)
    {
        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(Json("""
            {"apiVersion":"autoscaling/v1","kind":"Scale","metadata":{"resourceVersion":"17"},
             "spec":{},"status":{"replicas":0}}
            """)));
        using var http = new HttpClient(handler);
        // This assertion checks an explicit JSON zero. Protobuf omits zero-valued ScaleSpec fields.
        using var transport = new KubeHttpTransport(http, new Uri("https://kube.mock"),
            new KubeTransportOptions { ContentType = KubeMachinery.Serialization.KubeMediaTypes.Json });
        using var api = new KubernetesApiClient(transport);
        var deployment = new V1Deployment
        {
            Metadata = new() { Name = "web", NamespaceProperty = "ns", ResourceVersion = "16", Uid = "original" },
            Spec = new() { Replicas = replicas, MinReadySeconds = 10, Template = new() },
            Status = new() { Replicas = 7 }
        };
        await api.SubResource("scale").UpdateAsync(deployment);

        var call = Assert.Single(handler.Calls);
        Assert.Equal(HttpMethod.Put, call.Method);
        Assert.Equal("/apis/apps/v1/namespaces/ns/deployments/web/scale", call.Uri.AbsolutePath);
        var body = UnstructuredObject.FromJson(call.Body!);
        Assert.Equal(new GroupVersionKind("autoscaling", "v1", "Scale"), body.GroupVersionKind);
        Assert.Equal(("ns", "web", "16"), (body.Namespace, body.Name, body.ResourceVersion));
        Assert.Equal("original", body.Uid);
        Assert.Equal(replicas ?? 0, body.GetNestedInt64("spec", "replicas"));
        Assert.Single(body.GetNestedObject("spec")!);
        Assert.Null(body.GetNestedNode("status"));
        Assert.Equal(("apps/v1", "Deployment"), (deployment.ApiVersion, deployment.Kind));
        Assert.Equal("17", deployment.Metadata.ResourceVersion);
        Assert.Equal(0, deployment.Spec.Replicas);
        Assert.Equal(0, deployment.Status.Replicas);
        Assert.Equal(10, deployment.Spec.MinReadySeconds);
        Assert.NotNull(deployment.Spec.Template);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SingleObjectScaleMergeFromDiffsProjectedSnapshots(bool optimisticLock)
    {
        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(Json("""
            {"apiVersion":"autoscaling/v1","kind":"Scale","spec":{"replicas":11}}
            """)));
        using var http = new HttpClient(handler);
        var gvk = new GroupVersionKind("example.org", "v1", "Widget");
        var scheme = new Scheme().AddKnownType<FakeClientValidationTests.ScalableWidget>(gvk);
        using var api = new KubernetesApiClient(http, new Uri("https://kube.mock"), scheme);
        var fake = InMemoryFakeClient.Builder().WithScheme(scheme).Build();
        foreach (var client in new IKubeClient[] { api, fake })
        {
            var parent = UnstructuredObject.FromJson("""
                {"apiVersion":"example.org/v1","kind":"Widget","metadata":{"name":"web","namespace":"ns"},
                 "spec":{"count":8,"containerImage":"old"}}
                """);
            if (client == fake) await fake.CreateAsync(parent);
            else parent.ResourceVersion = "16";
            var patch = new MergeFromPatch(parent, optimisticLock);
            parent.SetNestedValue(11, "spec", "count");
            parent.SetNestedValue("local", "spec", "containerImage");
            await client.SubResource("scale").PatchAsync(parent, patch);
            Assert.Equal(11, parent.GetNestedInt64("spec", "count"));
            Assert.Equal("local", parent.GetNestedString("spec", "containerImage"));
            Assert.Null(parent.GetNestedNode("spec", "replicas"));
        }

        var call = Assert.Single(handler.Calls);
        Assert.Equal(HttpMethod.Patch, call.Method);
        Assert.Equal("application/merge-patch+json", call.ContentType);
        var expected = optimisticLock
            ? """{"metadata":{"resourceVersion":"16"},"spec":{"replicas":11}}"""
            : """{"spec":{"replicas":11}}""";
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(call.Body!)), call.Body);
        var stored = Assert.Single(await fake.ListAsync(gvk));
        Assert.Equal(11, stored.GetNestedInt64("spec", "count"));
        Assert.Equal("old", stored.GetNestedString("spec", "containerImage"));
    }

    [Fact]
    public async Task ScaleMergeFromUsesResolvedSelectorFormatWhenBaselineOmitsKind()
    {
        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(Json("""
            {"apiVersion":"autoscaling/v1","kind":"Scale","spec":{"replicas":2}}
            """)));
        using var http = new HttpClient(handler);
        using var api = new KubernetesApiClient(http, new Uri("https://kube.mock"));
        var parent = new V1ReplicationController
        {
            Metadata = new() { Name = "web", NamespaceProperty = "ns" },
            Spec = new() { Replicas = 1, Selector = new Dictionary<string, string> { ["app"] = "web" } }
        };
        var patch = new MergeFromPatch(parent);
        parent.Spec.Replicas = 2;
        await api.SubResource("scale").PatchAsync(parent, patch);

        var body = JsonNode.Parse(Assert.Single(handler.Calls).Body!);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"spec":{"replicas":2}}"""), body));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RepeatedSingleObjectScaleWritesKeepCustomParentFields(bool live)
    {
        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(Json("""
            {"apiVersion":"autoscaling/v1","kind":"Scale","metadata":{"resourceVersion":"17"},
             "spec":{"replicas":8},"status":{"replicas":6,"selector":"app=web"}}
            """)));
        using var http = new HttpClient(handler);
        var parent = UnstructuredObject.FromJson("""
            {"apiVersion":"example.org/v1","kind":"Widget","metadata":{"name":"web","namespace":"ns","labels":{"app":"web"}},
             "spec":{"count":8,"containerImage":"image"},"status":{"readyReplicas":4,"phase":"Running","pods":"app=old"}}
            """);
        var gvk = parent.GroupVersionKind;
        var scheme = new Scheme().AddKnownType<FakeClientValidationTests.ScalableWidget>(gvk);
        using var api = new KubernetesApiClient(http, new Uri("https://kube.mock"), scheme);
        IKubeClient client = live ? api : InMemoryFakeClient.Builder().WithScheme(scheme).WithObjects(parent).Build();
        var scale = client.SubResource("scale");
        parent.SetNestedValue("local", "spec", "containerImage");
        parent.SetNestedValue("local", "metadata", "labels", "app");
        for (var i = 0; i < 2; i++)
        {
            await scale.PatchAsync(parent, new ApplyPatch { FieldManager = "ctrl" });
            AssertParent(parent);
            await scale.UpdateAsync(parent);
            AssertParent(parent);
        }
        if (live)
        {
            Assert.Equal(4, handler.Calls.Count);
            Assert.All(handler.Calls, call =>
            {
                var payload = UnstructuredObject.FromJson(call.Body!);
                Assert.Equal("Scale", payload.Kind);
                Assert.Equal(8, payload.GetNestedInt64("spec", "replicas"));
                Assert.Null(payload.GetNestedNode("spec", "containerImage"));
            });
        }
        else
        {
            AssertParent(Assert.Single(await client.ListAsync(gvk)), stored: true);
            Assert.Equal("app=old", (await scale.GetAsync<UnstructuredObject, V1Scale>(parent)).Status.Selector);
        }

        void AssertParent(UnstructuredObject value, bool stored = false)
        {
            Assert.Equal(gvk, value.GroupVersionKind);
            Assert.Equal(("ns", "web"), (value.Namespace, value.Name));
            Assert.Equal(stored ? "web" : "local", value.Labels["app"]);
            if (live) Assert.Equal("17", value.ResourceVersion);
            Assert.Equal(8, value.GetNestedInt64("spec", "count"));
            Assert.Equal(stored ? "image" : "local", value.GetNestedString("spec", "containerImage"));
            Assert.Equal(live ? 6 : 4, value.GetNestedInt64("status", "readyReplicas"));
            Assert.Equal(live ? "app=web" : "app=old", value.GetNestedString("status", "pods"));
            Assert.Equal("Running", value.GetNestedString("status", "phase"));
            Assert.Null(value.GetNestedNode("spec", "replicas"));
            Assert.Null(value.GetNestedNode("status", "replicas"));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SingleObjectScaleWrites_RetainDeploymentIdentity(bool live)
    {
        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(Json("""
            {"apiVersion":"autoscaling/v1","kind":"Scale","metadata":{"name":"web","namespace":"ns"},"spec":{"replicas":3}}
            """)));
        using var http = new HttpClient(handler);
        using var api = new KubernetesApiClient(http, new Uri("https://kube.mock"));

        async Task Exercise<T>(T deployment) where T : class, IKubernetesObject<V1ObjectMeta>
        {
            IKubeClient client = live ? api : InMemoryFakeClient.Builder().WithObjects(deployment).Build();
            var scale = client.SubResource("scale");
            await scale.PatchAsync(deployment, new RawPatch(PatchType.MergePatch, """{"spec":{"replicas":3}}"""));
            AssertDeployment();
            await scale.UpdateAsync(deployment);
            AssertDeployment();
            if (live)
            {
                await scale.CreateAsync(deployment, deployment);
                var body = UnstructuredObject.FromJson(handler.Calls.Last().Body!);
                Assert.Equal(new GroupVersionKind("autoscaling", "v1", "Scale"), body.GroupVersionKind);
                Assert.Equal(3, body.GetNestedInt64("spec", "replicas"));
            }
            else
            {
                var error = await Assert.ThrowsAsync<KubeApiException>(() => scale.CreateAsync(deployment, deployment));
                Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
            }
            AssertDeployment();

            void AssertDeployment()
            {
                Assert.Equal(("apps/v1", "Deployment"), (deployment.ApiVersion, deployment.Kind));
                if (deployment is UnstructuredObject raw)
                {
                    Assert.Equal("apps/v1", raw.Content["apiVersion"]!.ToString());
                    Assert.Equal("Deployment", raw.Content["kind"]!.ToString());
                    Assert.Equal(3, raw.GetNestedInt64("spec", "replicas"));
                }
                else Assert.Equal(3, Assert.IsType<V1Deployment>(deployment).Spec.Replicas);
            }
        }

        await Exercise(new V1Deployment { Metadata = new() { Name = "web", NamespaceProperty = "ns" } });
        await Exercise(new UnstructuredObject { ApiVersion = "apps/v1", Kind = "Deployment", Name = "web", Namespace = "ns" });
        Assert.All(handler.Calls, call => Assert.Equal("/apis/apps/v1/namespaces/ns/deployments/web/scale", call.Uri.AbsolutePath));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task SubresourceWrites_DefaultOnlyMissingBodyMetadata(bool live, bool explicitMetadata)
    {
        using var handler = new MockApiServerHandler((request, _, _) => Task.FromResult(request.Method == HttpMethod.Post
            ? Json("""{"apiVersion":"v1","kind":"Status","status":"Success"}""")
            : Json("""{"apiVersion":"autoscaling/v1","kind":"Scale","spec":{"replicas":3}}""")));
        using var http = new HttpClient(handler);
        using var api = new KubernetesApiClient(http, new Uri("https://kube.mock"));
        var expectedName = explicitMetadata ? "custom" : "web";
        var expectedNamespace = explicitMetadata ? "custom-ns" : "ns";

        async Task Exercise<TPod, TEviction, TDeployment, TScale>(TPod pod, TEviction eviction, TDeployment deployment, TScale scale)
            where TPod : class, IKubernetesObject<V1ObjectMeta>
            where TEviction : class, IKubernetesObject<V1ObjectMeta>
            where TDeployment : class, IKubernetesObject<V1ObjectMeta>
            where TScale : class, IKubernetesObject<V1ObjectMeta>
        {
            pod.Metadata = new() { Name = "web", NamespaceProperty = "ns" };
            deployment.Metadata = new() { Name = "web", NamespaceProperty = "ns" };
            if (explicitMetadata)
            {
                eviction.Metadata = new() { Name = expectedName, NamespaceProperty = expectedNamespace };
                scale.Metadata = new() { Name = expectedName, NamespaceProperty = expectedNamespace };
            }
            IKubeClient client = live ? api : InMemoryFakeClient.Builder().WithObjects(pod, deployment).Build();
            var parentIdentity = (deployment.ApiVersion, deployment.Kind);
            await client.SubResource("eviction").CreateAsync(pod, eviction);
            Assert.Equal(expectedName, eviction.Metadata.Name);
            Assert.Equal(explicitMetadata ? expectedNamespace : null, eviction.Metadata.NamespaceProperty);
            await client.SubResource("scale").UpdateAsync(deployment, scale);
            Assert.Equal((expectedName, expectedNamespace), (scale.Metadata.Name, scale.Metadata.NamespaceProperty));
            Assert.Equal(("autoscaling/v1", "Scale"), (scale.ApiVersion, scale.Kind));
            Assert.Equal(parentIdentity, (deployment.ApiVersion, deployment.Kind));
            if (!live)
                Assert.Equal(3, (await client.GetAsync<V1Deployment>(new("ns", "web"))).Spec.Replicas);
        }

        await Exercise(new V1Pod(), new V1Eviction(), new V1Deployment(), new V1Scale { Spec = new() { Replicas = 3 } });
        var rawScale = new UnstructuredObject { ApiVersion = "autoscaling/v1", Kind = "Scale" };
        rawScale.SetNestedValue(3, "spec", "replicas");
        await Exercise(new UnstructuredObject { ApiVersion = "v1", Kind = "Pod" },
            new UnstructuredObject { ApiVersion = "policy/v1", Kind = "Eviction" },
            new UnstructuredObject { ApiVersion = "apps/v1", Kind = "Deployment" }, rawScale);
        Assert.All(handler.Calls, call =>
        {
            var metadata = JsonNode.Parse(call.Body!)!["metadata"]!;
            Assert.Equal(expectedName, metadata["name"]!.ToString());
            Assert.Equal(call.Method == HttpMethod.Post && !explicitMetadata ? null : expectedNamespace,
                metadata["namespace"]?.ToString());
        });
    }

    [Fact]
    public async Task StatusUpdate_DefaultsSeparateBodyKeyAndPreservesParent()
    {
        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(Json("""{"status":{"phase":"Running"}}""")));
        using var http = new HttpClient(handler);
        using var live = new KubernetesApiClient(http, new Uri("https://kube.mock"));
        var pod = new V1Pod { Metadata = new() { Name = "web", NamespaceProperty = "ns" } };
        var fake = InMemoryFakeClient.Builder().WithObjects(pod).Build();
        foreach (var client in new IKubeClient[] { live, fake })
        {
            var body = new V1Pod
            {
                Metadata = new() { ResourceVersion = pod.Metadata.ResourceVersion },
                Status = new() { Phase = "Running" }
            };
            await client.SubResource("status").UpdateAsync(pod, body);
            Assert.Equal(("web", "ns"), (body.Metadata.Name, body.Metadata.NamespaceProperty));
            Assert.Equal("Running", body.Status.Phase);
            Assert.Null(pod.Status);
        }
        var metadata = JsonNode.Parse(Assert.Single(handler.Calls).Body!)!["metadata"]!;
        Assert.Equal("web", metadata["name"]!.ToString());
        Assert.Equal("ns", metadata["namespace"]!.ToString());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Cache_ClusterScopedGetIgnoresCallerNamespace(bool registered, bool restricted)
    {
        using var handler = new MockApiServerHandler(async (request, _, token) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1")
                return Json("""
                    {"kind":"APIResourceList","groupVersion":"v1","resources":[{"name":"nodes","kind":"Node","namespaced":false}]}
                    """);
            if (request.RequestUri.Query.Contains("watch=true")) await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Json("""
                {"metadata":{"resourceVersion":"1"},"items":[{"apiVersion":"v1","kind":"Node","metadata":{"name":"web"}}]}
                """);
        });
        using var http = new HttpClient(handler);
        using var cache = new InformerCache(http, new Uri("https://kube.mock"),
            registered ? Scheme.CreateDefault() : new Scheme(), new CacheOptions
            {
                DefaultNamespaces = restricted ? new Dictionary<string, CacheNamespaceConfig> { ["watched"] = new() } : null
            });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = cache.StartAsync(timeout.Token);
        try
        {
            var key = new NamespacedName("prod", "web");
            var target = new UnstructuredObject { ApiVersion = "v1", Kind = "Node" };
            Assert.Equal("web", (await cache.GetAsync<V1Node>(key, timeout.Token)).Metadata.Name);
            Assert.Equal("web", (await cache.GetAsync(key, target, timeout.Token)).Name);
            // Upstream CacheReader.List still applies a supplied namespace index.
            Assert.Empty(await cache.ListAsync<V1Node>(new() { Namespace = "prod" }, timeout.Token));
            Assert.Single(await cache.ListAsync<V1Node>(cancellationToken: timeout.Token));
        }
        finally
        {
            await timeout.CancelAsync();
            await run;
        }
    }
}
