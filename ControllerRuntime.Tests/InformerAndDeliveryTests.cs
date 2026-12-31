using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ControllerRuntime.Cache;
using ControllerRuntime.Client;
using ControllerRuntime.Recorder;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed partial class ProductionHardeningTests
{
    [Fact]
    public async Task Informer_CancelsPendingSyncWhenStoppedBeforeFirstList()
    {
        using var http = new HttpClient(new MockApiServerHandler((_, _, _) => throw new InvalidOperationException()));
        using var cache = new InformerCache(http, new Uri("https://kube.mock"));
        var informer = await cache.GetInformerAsync<V1ConfigMap>();
        var sync = informer.WaitForSyncAsync();
        await cache.StartAsync(new CancellationToken(canceled: true));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sync.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cache_RejectsUnwatchedReadsBeforeStartingOrWaitingForList(bool registered)
    {
        var listing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new MockApiServerHandler(async (request, _, token) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1")
                return Json("""
                    {"kind":"APIResourceList","groupVersion":"v1","resources":[
                      {"name":"configmaps","kind":"ConfigMap","namespaced":true}]}
                    """);
            listing.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Json("{}");
        });
        using var http = new HttpClient(handler);
        using var cache = new InformerCache(http, new Uri("https://kube.mock"),
            registered ? Scheme.CreateDefault() : new Scheme(), new CacheOptions
            {
                DefaultNamespaces = new Dictionary<string, CacheNamespaceConfig> { ["watched"] = new() }
            });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = cache.StartAsync(timeout.Token);
        var key = new NamespacedName("outside", "abc");
        var options = new ListOptions { Namespace = key.Namespace };
        var target = new UnstructuredObject { GroupVersionKind = new GroupVersionKind("", "v1", "ConfigMap") };
        async Task AssertRejectedAsync()
        {
            foreach (var read in new Task[] { cache.GetAsync<V1ConfigMap>(key), cache.ListAsync<V1ConfigMap>(options),
                cache.GetAsync(key, target), cache.ListAsync(target.GroupVersionKind, options) })
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => read.WaitAsync(timeout.Token));
                Assert.Contains("unknown namespace", error.Message);
            }
        }

        try
        {
            await AssertRejectedAsync();
            Assert.False(listing.Task.IsCompleted);
            Assert.Equal(registered ? 0 : 1, handler.Calls.Count);
            var pending = cache.ListAsync<V1ConfigMap>();
            await listing.Task.WaitAsync(timeout.Token);
            await AssertRejectedAsync();
            Assert.False(pending.IsCompleted);
            await timeout.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        finally
        {
            await timeout.CancelAsync();
            await run;
        }
    }

    private sealed class ConfigMapAliasMapper(IRestMapper inner) : IRestMapper
    {
        public ValueTask<RestMapping?> TryMapAsync(GroupVersionKind gvk, CancellationToken cancellationToken = default) =>
            inner.TryMapAsync(gvk.Kind == "ConfigMapAlias" ? gvk.GroupVersion.WithKind("ConfigMap") : gvk, cancellationToken);

        public ValueTask<RestMapping?> TryMapAsync(GroupVersionResource gvr, CancellationToken cancellationToken = default) =>
            inner.TryMapAsync(gvr, cancellationToken);

        public void Reset() => inner.Reset();
    }

    [KubeMachinery.Annotations.KubebuilderResource(Version = "v1", Kind = "ConfigMapAlias")]
    internal sealed class ConfigMapAlias : CustomResource;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Discovery_TypedInformerUsesMappedOptionsForListAndWatch(bool preRegister)
    {
        var watch = new Pipe();
        using var handler = new MockApiServerHandler((request, _, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1")
                return Task.FromResult(Json("""
                    {"kind":"APIResourceList","groupVersion":"v1","resources":[
                      {"name":"configmaps","kind":"ConfigMap","namespaced":true}]}
                    """));
            if (request.RequestUri.Query.Contains("watch=true", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage { Content = new StreamContent(watch.Reader.AsStream()) });
            return Task.FromResult(Json("""
                {"metadata":{"resourceVersion":"1"},"items":[{"apiVersion":"v1","kind":"ConfigMap",
                  "metadata":{"name":"cm","namespace":"ns","resourceVersion":"1","managedFields":[{"manager":"foo"}]}}]}
                """));
        });
        using var http = new HttpClient(handler);
        using var transport = new KubeHttpTransport(http, new Uri("https://kube.mock"));
        using var cache = new InformerCache(transport, new Scheme(), new CacheOptions
        {
            RestMapper = new ConfigMapAliasMapper(new DynamicRestMapper(transport)),
            ByObject = new Dictionary<Type, CacheObjectOptions>
            {
                [typeof(V1ConfigMap)] = new() { Transform = CacheTransforms.StripManagedFields, UnsafeDisableDeepCopy = true }
            }
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        if (preRegister)
            await cache.GetInformerAsync<ConfigMapAlias>(timeout.Token);
        var run = cache.StartAsync(timeout.Token);
        try
        {
            async Task AssertCachedAsync(string version)
            {
                var found = await cache.GetAsync<ConfigMapAlias>(new("ns", "cm"), timeout.Token);
                Assert.Equal(version, found.Metadata.ResourceVersion);
                Assert.Null(found.Metadata.ManagedFields);
                Assert.Same(found, Assert.Single(await cache.ListAsync<ConfigMapAlias>(cancellationToken: timeout.Token)));
            }

            await AssertCachedAsync("1");
            var informer = await cache.GetInformerAsync<ConfigMapAlias>(timeout.Token);
            var updated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = informer.AddEventHandler(onUpdate: (_, _) => updated.TrySetResult());
            await watch.Writer.WriteAsync(Encoding.UTF8.GetBytes("""
                {"type":"MODIFIED","object":{"apiVersion":"v1","kind":"ConfigMap","metadata":{"name":"cm","namespace":"ns","resourceVersion":"2","managedFields":[{"manager":"foo"}]}}}
                """ + "\n"), timeout.Token);
            await updated.Task.WaitAsync(timeout.Token);
            await AssertCachedAsync("2");
        }
        finally
        {
            await timeout.CancelAsync();
            await watch.Writer.CompleteAsync();
            await run;
        }
    }

    [Fact]
    public async Task InformerCache_UnstructuredInformersAreSharedOnlyWithinTheSameGvk()
    {
        using var http = new HttpClient(new MockApiServerHandler((_, _, _) => throw new InvalidOperationException()));
        var scheme = TestSchemeFactory.Create();
        using var cache = new InformerCache(http, new Uri("https://kube.mock"), scheme);
        var current = scheme.GetGvk<WidgetV1>();
        var alpha = scheme.GetGvk<WidgetV1Alpha1>();
        var informer = await cache.GetInformerAsync(current);
        Assert.Same(informer, await cache.GetInformerAsync(current));
        Assert.NotSame(informer, await cache.GetInformerAsync(alpha));
        Assert.NotSame(informer, await cache.GetInformerAsync<WidgetV1>());
    }

    [Theory]
    [InlineData("ConfigMap")]
    [InlineData("ConfigMapAlias")]
    public async Task Discovery_UnstructuredReadsAndWatchUseTypedByObjectOptions(string kind)
    {
        var watching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new MockApiServerHandler(async (request, _, token) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1")
                return Json("""
                    {"kind":"APIResourceList","groupVersion":"v1","resources":[
                      {"name":"configmaps","kind":"ConfigMap","namespaced":true}]}
                    """);
            if (request.RequestUri.Query.Contains("watch=true", StringComparison.Ordinal))
            {
                watching.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            return Json("""
                {"metadata":{"resourceVersion":"42"},"items":[{
                  "metadata":{"name":"cm","namespace":"watched","labels":{"app":"test"},"managedFields":[{"manager":"foo"}]}}]}
                """);
        });
        using var http = new HttpClient(handler);
        using var transport = new KubeHttpTransport(http, new Uri("https://kube.mock"));
        using var cache = new InformerCache(transport, new Scheme(), new CacheOptions
        {
            RestMapper = new ConfigMapAliasMapper(new DynamicRestMapper(transport)),
            ByObject = new Dictionary<Type, CacheObjectOptions>
            {
                [typeof(V1ConfigMap)] = new()
                {
                    Namespaces = new Dictionary<string, CacheNamespaceConfig> { ["watched"] = new() },
                    LabelSelector = "app=test",
                    FieldSelector = "metadata.name=cm",
                    Transform = CacheTransforms.StripManagedFields,
                    UnsafeDisableDeepCopy = true
                }
            }
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = cache.StartAsync(timeout.Token);
        var gvk = new GroupVersionKind("", "v1", kind);
        var target = new UnstructuredObject { GroupVersionKind = gvk };
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                cache.GetAsync(new("outside", "cm"), target, timeout.Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                cache.ListAsync(gvk, new() { Namespace = "outside" }, timeout.Token));
            Assert.Equal("/api/v1", Assert.Single(handler.Calls).Uri.AbsolutePath);

            var found = await cache.GetAsync(new("watched", "cm"), target, timeout.Token);
            var listed = Assert.Single(await cache.ListAsync(gvk, cancellationToken: timeout.Token));
            Assert.Equal(new GroupVersionKind("", "v1", "ConfigMap"), found.GroupVersionKind);
            Assert.Null(found.Content["metadata"]!["managedFields"]);
            Assert.Same(found.Content, listed.Content);
            var informer = await cache.GetInformerAsync(gvk, timeout.Token);
            Assert.Same(listed, Assert.Single(informer.List()));
            await watching.Task.WaitAsync(timeout.Token);
            var calls = handler.Calls.Skip(1).ToArray();
            Assert.Equal(2, calls.Length);
            Assert.All(calls, call =>
            {
                Assert.Equal("/api/v1/namespaces/watched/configmaps", call.Uri.AbsolutePath);
                var query = Uri.UnescapeDataString(call.Uri.Query);
                Assert.Contains("labelSelector=app=test", query);
                Assert.Contains("fieldSelector=metadata.name=cm", query);
            });
        }
        finally
        {
            await timeout.CancelAsync();
            await run;
        }
    }

    [Fact]
    public void Cache_RejectsConflictingByObjectEntriesForSameGvk()
    {
        var scheme = new Scheme().AddKnownType<WidgetV1>(new GroupVersionKind("", "v1", "ConfigMap"));
        using var http = new HttpClient();
        var options = new CacheOptions
        {
            ByObject = new Dictionary<Type, CacheObjectOptions>
            {
                [typeof(WidgetV1)] = new() { LabelSelector = "app=first" },
                [typeof(V1ConfigMap)] = new() { LabelSelector = "app=second" }
            }
        };
        var error = Assert.Throws<CacheConfigurationException>(() =>
            new InformerCache(http, new Uri("https://kube.mock"), scheme, options));
        Assert.Contains("ConfigMap", error.Message);
    }

    [Fact]
    public void Informer_TransformsAllIncomingNotifications()
    {
        var informer = new SharedInformer<V1ConfigMap>(transform: CacheTransforms.StripManagedFields);
        var item = new V1ConfigMap
        {
            Metadata = new V1ObjectMeta
            {
                Name = "cm",
                NamespaceProperty = "default",
                ManagedFields = [new V1ManagedFieldsEntry { Manager = "test" }]
            }
        };
        var notifications = new List<V1ConfigMap>();
        using var registration = informer.AddEventHandler(notifications.Add, (_, current) => notifications.Add(current), notifications.Add);
        informer.ApplyAdded(item);
        informer.ApplyModified(item);
        informer.ApplyDeleted(item);
        Assert.Equal(3, notifications.Count);
        Assert.All(notifications, received => Assert.Null(received.Metadata.ManagedFields));
        Assert.Single(item.Metadata.ManagedFields);
    }

    [Fact]
    public async Task Discovery_HttpOkStatusIsNotANegativeCacheEntry()
    {
        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(Json(
            """{"kind":"Status","status":"Failure","code":404,"reason":"NotFound","message":"discovery failed"}""")));
        using var http = new HttpClient(handler);
        using var client = new KubernetesApiClient(http, new Uri("https://kube.mock"));
        var gvk = new GroupVersionKind("test.example.io", "v1", "Policy");
        for (var i = 0; i < 2; i++)
        {
            var error = await Assert.ThrowsAsync<KubeApiException>(() => client.ListAsync(gvk));
            Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
        }

        Assert.Equal(2, handler.Calls.Count);
        Assert.All(handler.Calls, call => Assert.Equal("/apis", call.Uri.AbsolutePath));
    }

    [Theory]
    [InlineData("""{"kind":"PodList","groupVersion":"v1","resources":[]}""")]
    [InlineData("""{"kind":"APIResourceList","groupVersion":"v1"}""")]
    [InlineData("""{"kind":"APIResourceList","groupVersion":"v2","resources":[]}""")]
    [InlineData("""{"kind":"APIResourceList","groupVersion":1,"resources":[]}""")]
    [InlineData("""{"kind":"APIResourceList","groupVersion":"v1","resources":[{}]}""")]
    [InlineData("""{"kind":"APIResourceList","groupVersion":"v1","resources":[{"name":"pods","kind":"Pod"}]}""")]
    [InlineData("""{"kind":"APIResourceList","groupVersion":"v1","resources":[{"name":"pods","kind":"Pod","namespaced":"false"}]}""")]
    [InlineData("""{"kind":"APIResourceList","groupVersion":"v1","resources":[{"name":1,"kind":"Pod","namespaced":true}]}""")]
    public async Task Discovery_InvalidResourceListIsRetriedImmediately(string json)
    {
        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(Json(json)));
        using var http = new HttpClient(handler);
        using var transport = new KubeHttpTransport(http, new Uri("https://kube.mock"));
        var mapper = new DynamicRestMapper(transport);
        for (var i = 0; i < 2; i++)
            await Assert.ThrowsAsync<InvalidDataException>(() => mapper.TryMapAsync(new GroupVersionKind("", "v1", "Pod")).AsTask());
        Assert.Equal(2, handler.Calls.Count);
    }

    [Theory]
    [InlineData("""{"name":"demo.example.io","versions":[{"version":1}]}""")]
    [InlineData("""{"name":"demo.example.io","versions":[{"groupVersion":"demo.example.io/v1","version":"v2"}]}""")]
    [InlineData("""{"name":"demo.example.io","versions":[{"groupVersion":"other.example.io/v1","version":"v1"}]}""")]
    [InlineData("""
        {"name":"demo.example.io","versions":[{"groupVersion":"demo.example.io/v1","version":"v1"}],
         "preferredVersion":{"groupVersion":"demo.example.io/v1","version":"v2"}}
        """)]
    public async Task Discovery_InvalidGroupVersionIsRetriedImmediately(string group)
    {
        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(Json(
            $$"""{"kind":"APIGroupList","groups":[{{group}}]}""")));
        using var http = new HttpClient(handler);
        using var transport = new KubeHttpTransport(http, new Uri("https://kube.mock"));
        var mapper = new DynamicRestMapper(transport);
        var gvk = new GroupVersionKind("demo.example.io", "v1", "Widget");
        for (var i = 0; i < 2; i++)
            await Assert.ThrowsAsync<InvalidDataException>(() => mapper.TryMapAsync(gvk).AsTask());
        Assert.Equal(2, handler.Calls.Count);
        Assert.All(handler.Calls, call => Assert.Equal("/apis", call.Uri.AbsolutePath));
    }

    [Theory]
    [InlineData("", "/api/v1")]
    [InlineData("demo.example.io", "/apis/demo.example.io/v1")]
    public async Task Discovery_MismatchedResourceGroupVersionRetriesAndRecovers(string group, string path)
    {
        var gv = new GroupVersion(group, "v1");
        var attempts = 0;
        using var handler = new MockApiServerHandler((request, _, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/apis")
                return Task.FromResult(Json("""
                    {"kind":"APIGroupList","groups":[{"name":"demo.example.io",
                      "versions":[{"groupVersion":"demo.example.io/v1","version":"v1"}]}]}
                    """));

            Assert.Equal(path, request.RequestUri.AbsolutePath);
            var version = ++attempts == 1 ? "other.example.io/v1" : gv.ToString();
            return Task.FromResult(Json($$"""
                {"kind":"APIResourceList","groupVersion":"{{version}}","resources":[
                  {"name":"widgets","kind":"Widget","namespaced":true}]}
                """));
        });
        using var http = new HttpClient(handler);
        using var transport = new KubeHttpTransport(http, new Uri("https://kube.mock"));
        var mapper = new DynamicRestMapper(transport);
        var gvk = gv.WithKind("Widget");
        await Assert.ThrowsAsync<InvalidDataException>(() => mapper.TryMapAsync(gvk).AsTask());
        Assert.Equal(gv.WithResource("widgets"), (await mapper.TryMapAsync(gvk))?.Gvr);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task Informer_RetriesTransportArgumentErrorsAndHonorsSixtyDayRetryAfter()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        using var handler = new MockApiServerHandler(async (_, attempt, token) =>
        {
            if (attempt == 1)
                throw new ArgumentOutOfRangeException(nameof(attempt));
            if (attempt == 2)
            {
                var response = Json("{}", HttpStatusCode.TooManyRequests);
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromDays(60));
                return response;
            }

            if (attempt > 3)
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Json("""{"items":[]}""");
        });
        using var http = new HttpClient(handler);
        using var transport = new KubeHttpTransport(http, new Uri("https://kube.mock"),
            new KubeTransportOptions { TimeProvider = clock, Qps = 0 });
        using var cache = new InformerCache(transport);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var informer = await cache.GetInformerAsync<V1ConfigMap>();
        var run = cache.StartAsync(timeout.Token);
        await clock.WaitForActiveTimersAsync();
        clock.Advance(TimeSpan.FromDays(59));
        await clock.WaitForActiveTimersAsync();
        Assert.False(informer.HasSynced);
        Assert.Equal(2, handler.Calls.Count);
        clock.Advance(TimeSpan.FromDays(1));
        Assert.True(await cache.WaitForCacheSyncAsync(timeout.Token));
        await timeout.CancelAsync();
        await run;
    }

    [KubeMachinery.Annotations.KubebuilderResource(Group = "mesh.example.io", Version = "v1", Kind = "Route")]
    private sealed class MeshRoute : CustomResource;

    [KubeMachinery.Annotations.KubebuilderResource(Kind = "Route")]
    private sealed class KindOnlyRoute : CustomResource;

    [KubeMachinery.Annotations.KubebuilderResource(Group = "demo.example.io", Version = "v2")]
    internal sealed class VersionedRoute : CustomResource;

    private sealed class UnknownResource : CustomResource;

    [Fact]
    public async Task EventRecorder_DistinguishesUnregisteredKindsWithoutTypeMetaOrUid()
    {
        var client = new InMemoryFakeClient();
        using var recorder = new KubeEventRecorder(client, "test");
        var fake = new FakeEventRecorder();
        foreach (var obj in new CustomResource[] { new TrafficPolicy(), new MeshRoute() })
        {
            obj.Metadata = new V1ObjectMeta { Name = "shared", NamespaceProperty = "ns" };
            await recorder.EventAsync(obj, EventType.Normal, "Synced", "done");
            fake.Event(obj, EventType.Normal, "Synced", "done");
        }

        var events = await client.ListAsync<Corev1Event>();
        Assert.Equal(["Route", "TrafficPolicy"], events.Select(e => e.InvolvedObject.Kind).Order());
        Assert.All(events, e =>
        {
            Assert.Equal("mesh.example.io/v1", e.InvolvedObject.ApiVersion);
            Assert.Equal(1, e.Count);
        });
        Assert.Equal(["TrafficPolicy", "Route"], fake.Events.Select(e => e.Kind));
    }

    [Theory]
    [InlineData("demo.example.io/v2", "demo.example.io/v2")]
    [InlineData("", "mesh.example.io/v1")]
    public async Task EventRecorder_UsesExplicitTypeMetaBeforeAttributesForUnregisteredObjects(
        string apiVersion, string expectedApiVersion)
    {
        var obj = new MeshRoute { ApiVersion = apiVersion, Kind = "Path", Metadata = new() { Name = "route" } };
        await AssertRecordedTypeMetaAsync(new InMemoryFakeClient(), obj, expectedApiVersion, "Path");
    }

    [Fact]
    public async Task EventRecorder_CombinesExplicitApiVersionWithKindOnlyAttribute()
    {
        var obj = new KindOnlyRoute { ApiVersion = "demo.example.io/v2", Metadata = new() { Name = "route" } };
        await AssertRecordedTypeMetaAsync(new InMemoryFakeClient(), obj, "demo.example.io/v2", "Route");
    }

    [Theory]
    [InlineData("Path", "Path")]
    [InlineData("", nameof(VersionedRoute))]
    public async Task EventRecorder_UsesAttributedGroupVersionWithExplicitOrInferredKind(string kind, string expectedKind)
    {
        var obj = new VersionedRoute { Kind = kind, Metadata = new() { Name = "route" } };
        await AssertRecordedTypeMetaAsync(new InMemoryFakeClient(), obj, "demo.example.io/v2", expectedKind);
    }

    [Fact]
    public void EventRecorder_RejectsKindOnlyAttributeWithoutApiVersion()
    {
        using var recorder = new KubeEventRecorder(new InMemoryFakeClient(), "test");
        var fake = new FakeEventRecorder();
        var obj = new KindOnlyRoute { Metadata = new() { Name = "route" } };
        Assert.Throws<ArgumentException>(() => recorder.Event(obj, EventType.Normal, "Synced", "done"));
        Assert.Throws<ArgumentException>(() => fake.Event(obj, EventType.Normal, "Synced", "done"));
        Assert.Empty(fake.Events);
    }

    private static InMemoryFakeClient CreateRouteClient() =>
        new(Scheme.CreateDefault().AddKnownType<UnknownResource>(new GroupVersionKind("mesh.example.io", "v1", "Route")));

    [Fact]
    public async Task EventRecorder_DistinguishesExplicitKindsForSameRegisteredTypeWithoutUid()
    {
        var client = CreateRouteClient();
        using var recorder = new KubeEventRecorder(client, "test");
        var fake = new FakeEventRecorder();
        foreach (var kind in new[] { "Route", "Path" })
        {
            var obj = new UnknownResource
            {
                ApiVersion = "mesh.example.io/v1",
                Kind = kind,
                Metadata = new() { NamespaceProperty = "ns", Name = "shared" }
            };
            await recorder.EventAsync(obj, EventType.Normal, "Synced", "done");
            fake.Event(obj, EventType.Normal, "Synced", "done");
        }

        var events = await client.ListAsync<Corev1Event>();
        Assert.Equal(["Path", "Route"], events.Select(e => e.InvolvedObject.Kind).Order());
        Assert.All(events, e =>
        {
            Assert.Equal("mesh.example.io/v1", e.InvolvedObject.ApiVersion);
            Assert.Equal(1, e.Count);
        });
        Assert.Equal(["Route", "Path"], fake.Events.Select(e => e.Kind));
    }

    [Theory]
    [InlineData("", "Path", "mesh.example.io/v1", "Path")]
    [InlineData("demo.example.io/v2", "", "demo.example.io/v2", "Route")]
    [InlineData("", "", "mesh.example.io/v1", "Route")]
    public async Task EventRecorder_UsesSchemeOnlyForMissingTypeMeta(
        string apiVersion, string kind, string expectedApiVersion, string expectedKind)
    {
        var obj = new UnknownResource { ApiVersion = apiVersion, Kind = kind, Metadata = new() { Name = "route" } };
        await AssertRecordedTypeMetaAsync(CreateRouteClient(), obj, expectedApiVersion, expectedKind);
    }

    private static async Task AssertRecordedTypeMetaAsync(
        InMemoryFakeClient client, k8s.IKubernetesObject<V1ObjectMeta> obj, string expectedApiVersion, string expectedKind)
    {
        using var recorder = new KubeEventRecorder(client, "test");
        var fake = new FakeEventRecorder(client.Scheme);
        await recorder.EventAsync(obj, EventType.Normal, "Synced", "done");
        fake.Event(obj, EventType.Normal, "Synced", "done");
        var reference = Assert.Single(await client.ListAsync<Corev1Event>()).InvolvedObject;
        Assert.Equal(expectedApiVersion, reference.ApiVersion);
        Assert.Equal(expectedKind, reference.Kind);
        var recorded = Assert.Single(fake.Events);
        Assert.Equal(expectedApiVersion, recorded.ApiVersion);
        Assert.Equal(expectedKind, recorded.Kind);
    }

    [Theory]
    [InlineData("", "Path")]
    [InlineData("mesh.example.io/v2", "")]
    [InlineData("", "")]
    public void FakeEventRecorder_EmptySchemeRejectsIncompleteUnattributedObjects(string apiVersion, string kind)
    {
        var fake = new FakeEventRecorder(new Scheme());
        var obj = new UnknownResource { ApiVersion = apiVersion, Kind = kind, Metadata = new() { Name = "route" } };
        Assert.Throws<ArgumentException>(() => fake.Event(obj, EventType.Normal, "Synced", "done"));
        Assert.Empty(fake.Events);
    }

    [Fact]
    public void EventRecorder_RejectsExplicitBlankVersionEvenWithFallback()
    {
        using var recorder = new KubeEventRecorder(CreateRouteClient(), "test");
        var fake = new FakeEventRecorder();
        var obj = new UnknownResource { ApiVersion = "/", Metadata = new() { Name = "route" } };
        Assert.Throws<ArgumentException>(() => recorder.Event(obj, EventType.Normal, "Synced", "done"));
        var attributed = new MeshRoute { ApiVersion = "/", Metadata = new() { Name = "route" } };
        Assert.Throws<ArgumentException>(() => fake.Event(attributed, EventType.Normal, "Synced", "done"));
    }

    [Fact]
    public void EventRecorder_RejectsUnresolvedObjectBeforeEnqueue()
    {
        using var recorder = new KubeEventRecorder(new InMemoryFakeClient(), "test");
        var fake = new FakeEventRecorder();
        var obj = new UnknownResource { Metadata = new() { Name = "unknown" } };
        Assert.Throws<ArgumentException>(() => recorder.Event(obj, EventType.Normal, "Synced", "done"));
        Assert.Throws<ArgumentException>(() => fake.Event(obj, EventType.Normal, "Synced", "done"));
        Assert.Empty(fake.Events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdenticalEvent_AfterAggregationWindowPatchesOrRecreatesWithOriginalFirstTimestamp(bool deleted)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var store = new InMemoryFakeClient();
        var patches = 0;
        var client = new FaultInjectingEventClient(store, () => { patches++; return false; });
        using var recorder = new KubeEventRecorder(client, "test", new EventRecorderOptions { TimeProvider = clock });
        var obj = new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "cm", NamespaceProperty = "ns" } };
        var first = clock.GetUtcNow().UtcDateTime;
        await recorder.EventAsync(obj, EventType.Normal, "Synced", "done");
        var original = Assert.Single(await store.ListAsync<Corev1Event>());
        if (deleted)
            await store.DeleteAsync(original);

        clock.Advance(TimeSpan.FromMinutes(11));
        await recorder.EventAsync(obj, EventType.Normal, "Synced", "done");
        var current = Assert.Single(await store.ListAsync<Corev1Event>());
        Assert.Equal(1, patches);
        Assert.Equal(2, current.Count);
        Assert.Equal(first, current.FirstTimestamp);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, current.LastTimestamp);
        if (!deleted)
            Assert.Equal(original.Metadata.Name, current.Metadata.Name);
    }

    [Fact]
    public async Task SimilarEvents_AfterTenMinuteGapStartNewDistinctMessageSet()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var client = new InMemoryFakeClient();
        using var recorder = new KubeEventRecorder(client, "test",
            new EventRecorderOptions { TimeProvider = clock, MaxSimilarEvents = 2 });
        var obj = new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "cm", NamespaceProperty = "ns" } };
        await recorder.EventAsync(obj, EventType.Normal, "Synced", "old");
        clock.Advance(TimeSpan.FromMinutes(11));
        await recorder.EventAsync(obj, EventType.Normal, "Synced", "new");
        clock.Advance(TimeSpan.FromSeconds(1));
        await recorder.EventAsync(obj, EventType.Normal, "Synced", "another");

        var events = await client.ListAsync<Corev1Event>();
        Assert.Equal(3, events.Count);
        Assert.Contains(events, e => e.Message == "new");
        Assert.Contains(events, e => e.Message == KubeEventRecorder.CombinedSimilarEventsPrefix + "another");
    }

    [Fact]
    public async Task MixedEvents_PreserveSubmissionOrderAndMonotonicTimestampsAcrossClockRollback()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new MockApiServerHandler(async (request, attempt, token) =>
        {
            if (attempt == 1)
            {
                blocked.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            return Json(await WireFixture.ReadJsonAsync(request.Content!, token));
        });
        using var http = new HttpClient(handler);
        using var client = new KubernetesApiClient(http, new Uri("https://kube.mock"));
        using var recorder = new KubeEventRecorder(client, "test", new EventRecorderOptions { TimeProvider = clock });
        var obj = new V1ConfigMap { Metadata = new() { Name = "cm", NamespaceProperty = "ns" } };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        recorder.Event(obj, EventType.Normal, "Blocking", "first");
        await blocked.Task.WaitAsync(timeout.Token);
        clock.Advance(TimeSpan.FromSeconds(1));
        var first = clock.GetUtcNow().UtcDateTime;
        recorder.Event(obj, EventType.Normal, "Synced", "done");
        clock.Advance(TimeSpan.FromSeconds(1));
        var last = clock.GetUtcNow().UtcDateTime;
        var pending = recorder.EventAsync(obj, EventType.Normal, "Synced", "done", timeout.Token);
        Assert.Single(handler.Calls);
        Assert.False(pending.IsCompleted);
        release.SetResult();
        await pending.WaitAsync(timeout.Token);

        clock.Advance(TimeSpan.FromSeconds(-2));
        await recorder.EventAsync(obj, EventType.Normal, "Synced", "done", timeout.Token);
        await recorder.FlushAsync(timeout.Token);
        var calls = handler.Calls.ToArray();
        Assert.Equal([HttpMethod.Post, HttpMethod.Post, HttpMethod.Patch, HttpMethod.Patch], calls.Select(c => c.Method));
        var created = JsonNode.Parse(calls[1].Body!)!;
        Assert.Equal("Synced", created["reason"]!.GetValue<string>());
        Assert.Equal(first, created["firstTimestamp"]!.GetValue<DateTime>());
        Assert.Equal(first, created["lastTimestamp"]!.GetValue<DateTime>());
        for (var i = 2; i <= 3; i++)
        {
            var patch = JsonNode.Parse(calls[i].Body!)!;
            Assert.Equal(i, patch["count"]!.GetValue<int>());
            Assert.Equal(last, patch["lastTimestamp"]!.GetValue<DateTime>());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EventAsync_CancelsQueuedAndInFlightWorkAndDrainsOnFlush(bool dispose)
    {
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new MockApiServerHandler(async (request, attempt, token) =>
        {
            if (attempt == 1)
            {
                blocked.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            return Json(await WireFixture.ReadJsonAsync(request.Content!, token));
        });
        using var http = new HttpClient(handler);
        using var client = new KubernetesApiClient(http, new Uri("https://kube.mock"));
        using var recorder = new KubeEventRecorder(client, "test", new EventRecorderOptions { MaxQueuedEvents = 1 });
        var obj = new V1ConfigMap { Metadata = new() { Name = "cm", NamespaceProperty = "ns" } };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var activeCaller = new CancellationTokenSource();
        using var waitingCaller = new CancellationTokenSource();
        var active = recorder.EventAsync(obj, EventType.Normal, "Synced", "active", activeCaller.Token);
        await blocked.Task.WaitAsync(timeout.Token);
        var queued = recorder.EventAsync(obj, EventType.Normal, "Synced", "queued", waitingCaller.Token);
        var waiting = recorder.EventAsync(obj, EventType.Normal, "Synced", "waiting", waitingCaller.Token);
        var flush = recorder.FlushAsync(timeout.Token);

        if (dispose)
        {
            recorder.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => waiting.WaitAsync(timeout.Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(timeout.Token));
        }
        else
        {
            await waitingCaller.CancelAsync();
            foreach (var task in new[] { queued, waiting })
            {
                var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(timeout.Token));
                Assert.Equal(waitingCaller.Token, ex.CancellationToken);
            }
            Assert.False(flush.IsCompleted);
            await activeCaller.CancelAsync();
        }

        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active.WaitAsync(timeout.Token));
        await flush;
        Assert.Single(handler.Calls);
        if (!dispose)
        {
            Assert.Equal(activeCaller.Token, canceled.CancellationToken);
            await recorder.EventAsync(obj, EventType.Normal, "Synced", "next", timeout.Token);
            Assert.Equal(2, handler.Calls.Count);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(503)]
    [InlineData(403)]
    public async Task BackgroundEvent_FlushWaitsForTransientRetriesOnly(int status)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        using var handler = new MockApiServerHandler(async (request, attempt, token) =>
        {
            if (attempt == 1)
            {
                if (status == 0)
                    throw new HttpRequestException("connection lost");
                return Json("{}", (HttpStatusCode)status);
            }
            return Json(await WireFixture.ReadJsonAsync(request.Content!, token), HttpStatusCode.Created);
        });
        using var http = new HttpClient(handler);
        using var client = new KubernetesApiClient(http, new Uri("https://kube.mock"));
        using var recorder = new KubeEventRecorder(client, "test", new EventRecorderOptions { TimeProvider = clock });
        var obj = new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "cm", NamespaceProperty = "ns" } };
        recorder.Event(obj, EventType.Normal, "Synced", "done");
        var flush = recorder.FlushAsync();
        if (status != 403)
        {
            await clock.WaitForActiveTimersAsync();
            Assert.False(flush.IsCompleted);
            clock.Advance(TimeSpan.FromSeconds(10));
        }
        await flush.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(status == 403 ? 1 : 2, handler.Calls.Count);
        Assert.All(handler.Calls, call => Assert.Equal(handler.Calls.First().Body, call.Body));
    }

    public sealed class StreamingWidget : CustomResource<WidgetSpec, WidgetStatus>, IJsonOnDeserialized
    {
        internal static readonly AsyncLocal<TaskCompletionSource<string>?> Decoded = new();
        void IJsonOnDeserialized.OnDeserialized() => Decoded.Value?.TrySetResult(Metadata.Name);
    }

    [Fact]
    public async Task Informer_DecodesBeforeEofAndCommitsOnlyAfterTrailingMetadataAndFinalPage()
    {
        var pipe = new Pipe();
        var decoded = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        StreamingWidget.Decoded.Value = decoded;
        var watch = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new MockApiServerHandler(async (request, attempt, token) =>
        {
            if (attempt == 1)
                return new HttpResponseMessage { Content = new StreamContent(pipe.Reader.AsStream()) };
            if (attempt == 2)
                return Json("""{"metadata":{"resourceVersion":"123"},"items":[{"metadata":{"name":"second"}}]}""");
            watch.TrySetResult(request.RequestUri!.Query);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Json("");
        });
        using var http = new HttpClient(handler);
        var scheme = new Scheme().AddKnownType<StreamingWidget>(new GroupVersionKind("test.io", "v1", "Widget"));
        using var cache = new InformerCache(http, new Uri("https://kube.mock"), scheme);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var informer = await cache.GetInformerAsync<StreamingWidget>();
        var run = cache.StartAsync(timeout.Token);
        try
        {
            var prefix = $$$"""{"items":[{"metadata":{"name":"first"},"spec":{"image":"{{{new string('x', 12000)}}}"}}""";
            await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(prefix), timeout.Token);
            Assert.Equal("first", await decoded.Task.WaitAsync(timeout.Token));
            Assert.False(informer.HasSynced);
            Assert.Empty(informer.List());
            await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("""],"metadata":{"resourceVersion":"42","continue":"next"}}"""), timeout.Token);
            await pipe.Writer.CompleteAsync();
            Assert.Contains("resourceVersion=42", await watch.Task.WaitAsync(timeout.Token));
            Assert.Contains("continue=next", handler.Calls.ElementAt(1).Uri.Query);
            Assert.Equal(2, informer.List().Count);
        }
        finally
        {
            StreamingWidget.Decoded.Value = null;
            await timeout.CancelAsync();
            await run;
        }
    }
}
