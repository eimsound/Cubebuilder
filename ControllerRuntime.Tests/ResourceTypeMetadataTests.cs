using System.IO.Pipelines;
using System.Text;
using System.Text.Json.Nodes;
using ControllerRuntime.Cache;
using ControllerRuntime.Client;
using k8s;
using k8s.Models;
using KubeMachinery.Schema;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed partial class ProductionHardeningTests
{
    [Theory]
    [InlineData(false, "demo.example.io/v2")]
    [InlineData(true, "mesh.example.io/v1")]
    public async Task ExplicitKind_RoutesWritesAndSubresourcesByResolvedGvk(bool registered, string apiVersion)
    {
        var scheme = new Scheme();
        if (registered)
            scheme.AddKnownType<VersionedRoute>(new GroupVersionKind("mesh.example.io", "v1", "Route"), "routes", ResourceScope.Cluster);

        var groupVersion = GroupVersion.Parse(apiVersion);
        using var handler = new MockApiServerHandler((request, _, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/apis")
                return Task.FromResult(Json($$$"""
                    {"kind":"APIGroupList","groups":[{"name":"{{{groupVersion.Group}}}",
                     "versions":[{"groupVersion":"{{{apiVersion}}}","version":"{{{groupVersion.Version}}}"}]}]}
                    """));
            if (path == $"/apis/{apiVersion}")
                return Task.FromResult(Json($$$"""
                    {"kind":"APIResourceList","groupVersion":"{{{apiVersion}}}","resources":[
                      {"name":"versionedroutes","kind":"VersionedRoute","namespaced":true},
                      {"name":"paths","kind":"Path","namespaced":true}]}
                    """));
            return Task.FromResult(Json("{}"));
        });
        using var http = new HttpClient(handler);
        using var client = new KubernetesApiClient(http, new Uri("https://kube.mock"), scheme);
        static VersionedRoute Route() => new() { Kind = "Path", Metadata = new() { Name = "foo", NamespaceProperty = "ns" } };
        var patch = new ApplyPatch { FieldManager = "test" };
        var status = client.SubResource("status");
        await client.DeleteAsync(Route());
        await client.CreateAsync(Route());
        await client.UpdateAsync(Route());
        await client.PatchAsync(Route(), patch);
        await status.GetAsync<VersionedRoute, VersionedRoute>(Route());
        await status.CreateAsync(Route(), new VersionedRoute());
        await status.UpdateAsync(Route(), new VersionedRoute());
        await status.PatchAsync(Route(), new VersionedRoute(), patch);

        var collection = $"/apis/{apiVersion}/namespaces/ns/paths";
        var item = collection + "/foo";
        var sub = item + "/status";
        var calls = handler.Calls.Where(c => c.Uri.AbsolutePath != "/apis" && c.Uri.AbsolutePath != $"/apis/{apiVersion}").ToList();
        Assert.Equal([item, collection, item, item, sub, sub, sub, sub], calls.Select(c => c.Uri.AbsolutePath));
        Assert.All(calls.Where(c => c.Body != null), call =>
        {
            var body = JsonNode.Parse(call.Body!)!;
            Assert.Equal(apiVersion, body["apiVersion"]?.GetValue<string>());
            Assert.Equal("Path", body["kind"]?.GetValue<string>());
        });
    }

    [Fact]
    public async Task ExplicitApiVersion_UsesSchemeKindAndLooksUpResolvedGvkBeforeDiscovery()
    {
        var scheme = new Scheme()
            .AddKnownType<VersionedRoute>(new GroupVersionKind("mesh.example.io", "v1", "Route"))
            .AddKnownType<MeshRoute>(new("other.example.io", "v3", "Route"), "globalroutes", ResourceScope.Cluster);
        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(Json("{}")));
        using var http = new HttpClient(handler);
        using var client = new KubernetesApiClient(http, new Uri("https://kube.mock"), scheme);
        await client.DeleteAsync(new VersionedRoute { ApiVersion = "other.example.io/v3", Metadata = new() { Name = "foo" } });
        Assert.Equal("/apis/other.example.io/v3/globalroutes/foo", Assert.Single(handler.Calls).Uri.AbsolutePath);
    }

    [Fact]
    public void StandaloneApply_CombinesExplicitVersionWithKindOnlyAttribute()
    {
        var obj = new KindOnlyRoute { ApiVersion = "demo.example.io/v2" };
        var body = JsonNode.Parse(new ApplyPatch("{}").Data(obj))!;
        Assert.Equal(obj.ApiVersion, body["apiVersion"]?.GetValue<string>());
        Assert.Equal("Route", body["kind"]?.GetValue<string>());
        Assert.Empty(obj.Kind);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("demo.example.io/v2/extra")]
    public async Task ExplicitInvalidVersion_RejectsRequestAndApplyBeforeFallback(string apiVersion)
    {
        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(Json("{}")));
        using var http = new HttpClient(handler);
        using var client = new KubernetesApiClient(http, new Uri("https://kube.mock"));
        var obj = new V1ConfigMap { ApiVersion = apiVersion, Metadata = new() { Name = "foo", NamespaceProperty = "ns" } };
        await Assert.ThrowsAsync<ArgumentException>(() => client.DeleteAsync(obj));
        Assert.Throws<ArgumentException>(() => new ApplyPatch().Data(obj));
        await Assert.ThrowsAsync<ArgumentException>(() => new InMemoryFakeClient().DeleteAsync(obj));
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task MetadataOnlyListItems_AreReadyForTransformsCacheReadsAndRecorders()
    {
        await CheckListMetadataAsync<V1ConfigMap>(new("", "v1", "ConfigMap"));
        await CheckListMetadataAsync<StreamingWidget>(new("test.io", "v1", "Widget"));
    }

    private static async Task CheckListMetadataAsync<T>(GroupVersionKind gvk)
        where T : class, IKubernetesObject<V1ObjectMeta>, new()
    {
        using var handler = new MockApiServerHandler(async (request, _, token) =>
        {
            if (request.RequestUri!.Query.Contains("watch=true", StringComparison.Ordinal))
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Json($$$"""
                {"items":[{"metadata":{"name":"one","namespace":"default"}}],
                 "metadata":{"resourceVersion":"1"},"apiVersion":"{{{gvk.ApiVersion}}}","kind":"{{{gvk.Kind}}}List"}
                """);
        });
        using var http = new HttpClient(handler);
        var scheme = new Scheme().AddKnownType<T>(gvk);
        var uri = new Uri("https://kube.mock");
        using var client = new KubernetesApiClient(http, uri, scheme);
        var transformed = new System.Collections.Concurrent.ConcurrentQueue<(string, string)>();
        using var cache = new InformerCache(http, uri, scheme, new CacheOptions
        {
            DefaultTransform = obj =>
            {
                transformed.Enqueue((obj.ApiVersion, obj.Kind));
                return obj;
            }
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        var run = cache.StartAsync(token);
        try
        {
            var key = new NamespacedName("default", "one");
            var target = new UnstructuredObject { GroupVersionKind = gvk };
            IKubernetesObject<V1ObjectMeta>[] objects =
            [
                Assert.Single(await client.ListAsync<T>(cancellationToken: token)),
                Assert.Single(await client.ListAsync(gvk, cancellationToken: token)),
                Assert.Single(await cache.ListAsync<T>(cancellationToken: token)),
                Assert.Single(await cache.ListAsync(gvk, cancellationToken: token)),
                await cache.GetAsync<T>(key, token),
                await cache.GetAsync(key, target, token)
            ];
            Assert.Same(target, objects[^1]);
            foreach (var obj in objects)
            {
                Assert.Equal(gvk.ApiVersion, obj.ApiVersion);
                Assert.Equal(gvk.Kind, obj.Kind);
                await AssertRecordedTypeMetaAsync(new InMemoryFakeClient(), obj, gvk.ApiVersion, gvk.Kind);
            }
            Assert.Equal(2, transformed.Count);
            Assert.All(transformed, pair => Assert.Equal((gvk.ApiVersion, gvk.Kind), pair));
        }
        finally
        {
            await timeout.CancelAsync();
            await run;
        }
    }

    [Theory]
    [InlineData("alt.io/v2", "OtherList", "alt.io/v2", "Other")]
    [InlineData(null, null, "v1", "ConfigMap")]
    [InlineData("alt.io/v2", "List", "alt.io/v2", "ConfigMap")]
    public async Task ListMetadata_FillsOnlyMissingFieldsFromEnvelopeThenMapping(
        string? apiVersion, string? kind, string expectedVersion, string expectedKind)
    {
        var list = JsonNode.Parse("""
            {"items":[{"kind":"Explicit"},{"apiVersion":"custom/v3"},{"kind":" ","apiVersion":""},
                      {"kind":"Secret","apiVersion":"v1"}]}
            """)!;
        if (apiVersion != null) list["apiVersion"] = apiVersion;
        if (kind != null) list["kind"] = kind;
        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(Json(list.ToJsonString())));
        using var http = new HttpClient(handler);
        using var client = new KubernetesApiClient(http, new Uri("https://kube.mock"));
        var items = await client.ListAsync(new GroupVersionKind("", "v1", "ConfigMap"));
        Assert.Equal([(expectedVersion, "Explicit"), ("custom/v3", expectedKind), (expectedVersion, expectedKind), ("v1", "Secret")],
            items.Select(obj => (obj.ApiVersion, obj.Kind)));
    }

    private static readonly GroupVersionKind PathGvk = new("mesh.example.io", "v2", "Path");

    [Fact]
    public async Task ListAndWatch_UseWireMetadataBeforeConstructorDefaults()
    {
        var watch = new Pipe();
        using var handler = new MockApiServerHandler((request, _, _) =>
        {
            if (request.RequestUri!.Query.Contains("watch=true", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage { Content = new StreamContent(watch.Reader.AsStream()) });
            return Task.FromResult(Json("""
                {"items":[{"metadata":{"name":"foo","namespace":"ns","resourceVersion":"1"}}],
                 "metadata":{"resourceVersion":"1"},"apiVersion":"mesh.example.io/v2","kind":"PathList"}
                """));
        });
        using var http = new HttpClient(handler);
        var uri = new Uri("https://kube.mock");
        var scheme = new Scheme().AddKnownType<WidgetV1>(PathGvk, "paths");
        using var client = new KubernetesApiClient(http, uri, scheme);
        var transformed = new System.Collections.Concurrent.ConcurrentQueue<(string, string)>();
        using var cache = new InformerCache(http, uri, scheme, new CacheOptions
        {
            DefaultTransform = obj =>
            {
                transformed.Enqueue((obj.ApiVersion, obj.Kind));
                return obj;
            }
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        var run = cache.StartAsync(token);
        try
        {
            async Task CheckAsync(WidgetV1 item, string version)
            {
                Assert.Equal(version, item.Metadata.ResourceVersion);
                Assert.Equal((PathGvk.ApiVersion, PathGvk.Kind), (item.ApiVersion, item.Kind));
                await AssertRecordedTypeMetaAsync(new InMemoryFakeClient(), item, PathGvk.ApiVersion, PathGvk.Kind);
                await client.DeleteAsync(item, cancellationToken: token);
            }

            var key = new NamespacedName("ns", "foo");
            await CheckAsync(Assert.Single(await client.ListAsync<WidgetV1>(cancellationToken: token)), "1");
            await CheckAsync(Assert.Single(await cache.ListAsync<WidgetV1>(cancellationToken: token)), "1");
            await CheckAsync(await cache.GetAsync<WidgetV1>(key, token), "1");

            var informer = await cache.GetInformerAsync<WidgetV1>(token);
            var updated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = informer.AddEventHandler(onUpdate: (_, _) => updated.TrySetResult());
            await watch.Writer.WriteAsync(Encoding.UTF8.GetBytes("""
                {"type":"MODIFIED","object":{"metadata":{"name":"foo","namespace":"ns","resourceVersion":"2"}}}
                """ + "\n"), token);
            await updated.Task.WaitAsync(token);
            await CheckAsync(await cache.GetAsync<WidgetV1>(key, token), "2");
            await CheckAsync(Assert.Single(await cache.ListAsync<WidgetV1>(cancellationToken: token)), "2");
            Assert.Equal(2, transformed.Count);
            Assert.All(transformed, pair => Assert.Equal((PathGvk.ApiVersion, PathGvk.Kind), pair));
            var deletes = handler.Calls.Where(c => c.Method == HttpMethod.Delete).ToList();
            Assert.Equal(5, deletes.Count);
            Assert.All(deletes, call => Assert.Equal("/apis/mesh.example.io/v2/namespaces/ns/paths/foo", call.Uri.AbsolutePath));
        }
        finally
        {
            await timeout.CancelAsync();
            await watch.Writer.CompleteAsync();
            await run;
        }
    }

    [Fact]
    public async Task List_TracksExplicitItemFieldsIndependentlyOfDefaultsAndNestedFields()
    {
        // Force both the field name and the value to span multiple reads.
        const string page = """
            {"items":[{"metadata":{"ownerReferences":[{"kind":"Parent","apiVersion":"parent/v1"}]}},
                      {"apiVersion":"apps.example.io/v1"},{"kind":"Widget"},{"kind":" ","apiVersion":null},
                      {"apiVersion":"custom/v1","kind":"Explicit"}],
             "apiVersion":"other.io/v3","kind":"OtherList"}
            """;
        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(new HttpResponseMessage
        {
            Content = new StreamContent(new FragmentedListStream(Encoding.UTF8.GetBytes(page)))
        }));
        using var http = new HttpClient(handler);
        using var client = new KubernetesApiClient(http, new Uri("https://kube.mock"), new Scheme().AddKnownType<WidgetV1>(PathGvk));
        var items = await client.ListAsync<WidgetV1>();
        Assert.Equal([("other.io/v3", "Other"), ("apps.example.io/v1", "Other"), ("other.io/v3", "Widget"),
            ("other.io/v3", "Other"), ("custom/v1", "Explicit")], items.Select(o => (o.ApiVersion, o.Kind)));
    }

    private sealed class FragmentedListStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..1], cancellationToken);
    }

    [Fact]
    public async Task GetAndWriteResponses_RestoreResolvedMetadataWhenOmitted()
    {
        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(Json("""
            {"metadata":{"name":"foo","namespace":"ns"}}
            """)));
        using var http = new HttpClient(handler);
        using var client = new KubernetesApiClient(http, new Uri("https://kube.mock"), new Scheme().AddKnownType<WidgetV1>(PathGvk));
        static void Check(WidgetV1 item) => Assert.Equal((PathGvk.ApiVersion, PathGvk.Kind), (item.ApiVersion, item.Kind));

        var item = await client.GetAsync<WidgetV1>(new("ns", "foo"));
        Check(item);
        await client.CreateAsync(item);
        Check(item);
        await client.UpdateAsync(item);
        Check(item);
        await client.PatchAsync(item, new RawPatch(PatchType.MergePatch, "{}"));
        Check(item);
        Check(await client.SubResource("status").GetAsync(item));
        await client.Status().UpdateAsync(item);
        Check(item);
        var target = new UnstructuredObject { GroupVersionKind = PathGvk };
        Assert.Equal(PathGvk, (await client.GetAsync(new("ns", "foo"), target)).GroupVersionKind);
    }

    [Fact]
    public async Task GetAndWriteResponses_PreserveExplicitFieldsIndependently()
    {
        using var handler = new MockApiServerHandler((request, _, _) => Task.FromResult(Json(request.Method == HttpMethod.Get
            ? """{"apiVersion":"apps.example.io/v1","kind":null}"""
            : """{"apiVersion":"  ","kind":"Widget"}""")));
        using var http = new HttpClient(handler);
        using var client = new KubernetesApiClient(http, new Uri("https://kube.mock"), new Scheme().AddKnownType<WidgetV1>(PathGvk));
        var item = await client.GetAsync<WidgetV1>(new("ns", "foo"));
        Assert.Equal(("apps.example.io/v1", "Path"), (item.ApiVersion, item.Kind));
        var target = new WidgetV1 { ApiVersion = PathGvk.ApiVersion, Kind = PathGvk.Kind, Metadata = new() { Name = "foo", NamespaceProperty = "ns" } };
        await client.UpdateAsync(target);
        Assert.Equal(("mesh.example.io/v2", "Widget"), (target.ApiVersion, target.Kind));
    }

    [Fact]
    public async Task FakeAndLiveClients_UseExplicitVersionWithSchemeKind()
    {
        var scheme = Scheme.CreateDefault().AddKnownType<ConfigMapAlias>(new("mesh.example.io", "v2", "ConfigMap"), "maps");
        static V1ObjectMeta Metadata() => new() { Name = "foo", NamespaceProperty = "ns" };
        var fake = InMemoryFakeClient.Builder().WithScheme(scheme)
            .WithObjects(new V1ConfigMap { Metadata = Metadata() }, new ConfigMapAlias { Metadata = Metadata() }).Build();
        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(Json("{}")));
        using var http = new HttpClient(handler);
        using var live = new KubernetesApiClient(http, new Uri("https://kube.mock"), scheme);
        foreach (var client in new IKubeClient[] { live, fake })
            await client.DeleteAsync(new V1ConfigMap { ApiVersion = "mesh.example.io/v2", Metadata = Metadata() });

        Assert.Equal("/apis/mesh.example.io/v2/namespaces/ns/maps/foo", Assert.Single(handler.Calls).Uri.AbsolutePath);
        Assert.Single(await fake.ListAsync<V1ConfigMap>());
        Assert.Empty(await fake.ListAsync<ConfigMapAlias>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("v1")]
    public async Task FakeAndLiveClients_UseExplicitKindForCrudAndSubresources(string? apiVersion)
    {
        var key = new NamespacedName("ns", "foo");
        static V1ObjectMeta Metadata() => new() { Name = "foo", NamespaceProperty = "ns" };
        var fake = InMemoryFakeClient.Builder().WithStatusSubresource<V1Secret>()
            .WithObjects(new V1ConfigMap { Metadata = Metadata() }, new V1Secret { Metadata = Metadata() }).Build();
        var configVersion = (await fake.GetAsync<V1ConfigMap>(key)).Metadata.ResourceVersion;
        var secretVersion = (await fake.GetAsync<V1Secret>(key)).Metadata.ResourceVersion;
        V1ConfigMap Target() => new() { ApiVersion = apiVersion, Kind = "Secret", Metadata = Metadata() };

        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(Json("""
            {"apiVersion":"v1","kind":"Secret","metadata":{"name":"foo","namespace":"ns"}}
            """)));
        using var http = new HttpClient(handler);
        using var live = new KubernetesApiClient(http, new Uri("https://kube.mock"));
        foreach (var client in new IKubeClient[] { live, fake })
        {
            var update = Target();
            update.Metadata.ResourceVersion = secretVersion;
            update.Metadata.Labels = new Dictionary<string, string> { ["updated"] = "yes" };
            await client.UpdateAsync(update);
            await client.PatchAsync(Target(), new RawPatch(PatchType.MergePatch, """{"metadata":{"labels":{"patched":"yes"}}}"""));
            var status = await client.SubResource("status").GetAsync(Target());
            Assert.Equal("Secret", status.Kind);
            await client.Status().PatchAsync(Target(), new RawPatch(PatchType.MergePatch, """{"status":{"ready":true}}"""));
            if (client == fake)
            {
                var secret = await fake.GetAsync<V1Secret>(key);
                Assert.Equal("yes", secret.Metadata.Labels["updated"]);
                Assert.Equal("yes", secret.Metadata.Labels["patched"]);
                Assert.NotEqual(status.Metadata.ResourceVersion, secret.Metadata.ResourceVersion);
            }
            await client.DeleteAsync(Target());
            if (client == fake) Assert.Empty(await fake.ListAsync<V1Secret>());
            await client.CreateAsync(Target());
        }
        Assert.Equal(configVersion, (await fake.GetAsync<V1ConfigMap>(key)).Metadata.ResourceVersion);
        Assert.Single(await fake.ListAsync<V1Secret>());
        const string collection = "/api/v1/namespaces/ns/secrets";
        const string item = collection + "/foo";
        Assert.Equal([item, item, item + "/status", item + "/status", item, collection], handler.Calls.Select(c => c.Uri.AbsolutePath));
    }
}
