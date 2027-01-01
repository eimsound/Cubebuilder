using ControllerRuntime.Cache;
using ControllerRuntime.Client;
using ControllerRuntime.Cluster;
using ControllerRuntime.Manager;
using ControllerRuntime.Recorder;
using k8s;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed class ClusterTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(8);
    private static KubernetesClientConfiguration Config() => new() { Host = "https://second.test" };

    private sealed class Api : HttpMessageHandler
    {
        public TaskCompletionSource Listing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseList { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Watching { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Recording { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseEvent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool WatchStopped { get; private set; }
        public bool EventSent { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            static HttpResponseMessage Json(string body) => new() { Content = new StringContent(body) };
            var uri = request.RequestUri!;
            Assert.Equal("second.test", uri.Host);
            if (uri.Query.Contains("watch=true", StringComparison.Ordinal))
            {
                Watching.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, ct); }
                finally { WatchStopped = true; }
            }

            switch (uri.AbsolutePath)
            {
                case "/api/v1/configmaps":
                    Listing.TrySetResult();
                    await ReleaseList.Task.WaitAsync(ct);
                    return Json("""
                        {"apiVersion":"v1","kind":"ConfigMapList","metadata":{"resourceVersion":"1"},"items":[
                          {"apiVersion":"v1","kind":"ConfigMap","metadata":{"name":"item","namespace":"ns","resourceVersion":"1"},
                           "data":{"value":"cached"}}]}
                        """);
                case "/api/v1/namespaces/ns/configmaps/item":
                    return Json("""
                        {"apiVersion":"v1","kind":"ConfigMap","metadata":{"name":"item","namespace":"ns","resourceVersion":"2"},
                         "data":{"value":"live"}}
                        """);
                case "/api/v1/namespaces/ns/events":
                    Assert.Equal(HttpMethod.Post, request.Method);
                    Recording.TrySetResult();
                    await ReleaseEvent.Task.WaitAsync(ct);
                    var body = await request.Content!.ReadAsStringAsync(ct);
                    EventSent = true;
                    return Json(body);
                case "/api/v1":
                    return Json("""
                        {"kind":"APIResourceList","groupVersion":"v1","resources":[
                          {"name":"configmaps","kind":"ConfigMap","namespaced":true}]}
                        """);
                default:
                    throw new InvalidOperationException(uri.ToString());
            }
        }
    }

    [Fact]
    public async Task Standalone_SharesHttpForDiscoveryCacheAndDirectReads_AndFlushesBeforeReturning()
    {
        using var api = new Api();
        using var http = new HttpClient(api);
        var config = Config();
        using var stop = new CancellationTokenSource(Deadline);
        await using (var cluster = Ctrl.NewCluster(config, new() { HttpClient = http }))
        {
            Assert.Same(config, cluster.Config);
            Assert.Same(http, cluster.HttpClient);
            Assert.Same(cluster.Cache, cluster.FieldIndexer);
            Assert.Same(cluster.Scheme, cluster.Client.Scheme);
            Assert.Same(cluster.RestMapper, Assert.IsType<KubernetesApiClient>(cluster.ApiReader).RestMapper);
            var mapping = await cluster.RestMapper!.TryMapAsync(new GroupVersionKind("", "v1", "ConfigMap"), stop.Token);
            Assert.Equal("configmaps", mapping?.Gvr.Resource);

            await cluster.FieldIndexer.IndexFieldAsync<V1ConfigMap>("value", m => [m.Data["value"]]);
            api.ReleaseList.SetResult();
            var run = cluster.StartAsync(stop.Token);
            Assert.True(await cluster.Cache.WaitForCacheSyncAsync(stop.Token));
            await api.Watching.Task.WaitAsync(stop.Token);
            var cached = await cluster.Client.GetAsync<V1ConfigMap>(new("ns", "item"), stop.Token);
            Assert.Equal("cached", cached.Data["value"]);
            Assert.Single(await cluster.Client.ListAsync<V1ConfigMap>(new() { FieldSelector = "value=cached" }, stop.Token));
            Assert.Empty(await cluster.Client.ListAsync<V1ConfigMap>(new() { FieldSelector = "value=live" }, stop.Token));
            var direct = await cluster.ApiReader.GetAsync<V1ConfigMap>(new("ns", "item"), stop.Token);
            Assert.Equal("live", direct.Data["value"]);

            var recorder = cluster.GetEventRecorderFor("source");
            Assert.Same(recorder, cluster.GetEventRecorderFor("source"));
            recorder.Event(cached, EventType.Normal, "Synced", "Ready");
            await api.Recording.Task.WaitAsync(stop.Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => cluster.StartAsync(stop.Token).WaitAsync(Deadline));
            await stop.CancelAsync();
            Assert.False(run.IsCompleted);
            api.ReleaseEvent.SetResult();
            await run.WaitAsync(Deadline);
            Assert.True(api.WatchStopped);
            Assert.True(api.EventSent);
        }

        using var response = await http.GetAsync("https://second.test/api/v1");
        Assert.True(response.IsSuccessStatusCode);
    }

    [Fact]
    public async Task Manager_BlocksBothRunnableGroupsUntilSecondCacheSyncs_AndDrainsShutdownEvents()
    {
        var fake = new InMemoryFakeClient();
        using var api = new Api();
        using var http = new HttpClient(api);
        await using ICluster second = Ctrl.NewCluster(Config(), new() { HttpClient = http });
        var informer = await second.Cache.GetInformerAsync<V1ConfigMap>();
        using var stop = new CancellationTokenSource(Deadline);
        await using (var manager = Ctrl.NewManager(options: new() { Client = fake }))
        {
            Assert.Null(manager.Config);
            Assert.Null(manager.HttpClient);
            Assert.Same(fake.Scheme, manager.Scheme);
            Assert.Same(fake, manager.ApiReader);
            await manager.Client.CreateAsync(new V1ConfigMap
            {
                Metadata = new() { Name = "item", NamespaceProperty = "ns" },
                Data = new Dictionary<string, string> { ["value"] = "primary" }
            });

            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.Add(new RunnableFunc(async token =>
            {
                started.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, token); }
                finally
                {
                    second.GetEventRecorderFor("controller").Event(
                        Assert.Single(informer.List()), EventType.Normal, "Stopped", "Exiting");
                }
            }, needLeaderElection: false));
            manager.Add(second);
            var run = manager.StartAsync(stop.Token);
            await api.Listing.Task.WaitAsync(stop.Token);
            Assert.False(started.Task.IsCompleted);
            Assert.False(manager.Elected.IsCompleted);
            api.ReleaseList.SetResult();
            await manager.Elected.WaitAsync(stop.Token);
            await api.Watching.Task.WaitAsync(stop.Token);
            Assert.True(started.Task.IsCompleted);
            Assert.True(informer.HasSynced);
            Assert.Equal("primary", (await manager.Client.GetAsync<V1ConfigMap>(new("ns", "item"))).Data["value"]);
            Assert.Equal("cached", (await second.Client.GetAsync<V1ConfigMap>(new("ns", "item"))).Data["value"]);

            await stop.CancelAsync();
            await api.Recording.Task.WaitAsync(Deadline);
            Assert.False(run.IsCompleted);
            api.ReleaseEvent.SetResult();
            await run.WaitAsync(Deadline);
            Assert.True(api.EventSent);
            Assert.True(api.WatchStopped);
            Assert.Empty(await fake.ListAsync<Corev1Event>());
        }

        // Add transfers start/stop supervision only.
        Assert.Equal("live", (await second.ApiReader.GetAsync<V1ConfigMap>(new("ns", "item"))).Data["value"]);
        Assert.Same(second.GetEventRecorderFor("controller"), second.GetEventRecorderFor("controller"));
    }

    [Fact]
    public async Task OwnedAndBorrowedResources_HaveSeparateLifetimes()
    {
        using var cache = new InMemoryFakeClient().CreateCache();
        var fake = new InMemoryFakeClient();
        using var recorder = new KubeEventRecorder(fake, "borrowed");
        await using (var manager = Ctrl.NewManager(options: new() { Client = fake, Cache = cache, EventRecorder = recorder }))
        {
            Assert.Same(recorder, manager.GetEventRecorderFor("ignored"));
        }
        await cache.GetInformerAsync<V1ConfigMap>();
        await recorder.EventAsync(new V1ConfigMap { Metadata = new() { Name = "item" } }, EventType.Normal, "Ok", "Ready");
        Assert.Single(await fake.ListAsync<Corev1Event>());

        var cluster = Ctrl.NewCluster(options: new() { Client = fake });
        await cluster.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => cluster.Cache.GetInformerAsync<V1ConfigMap>());

        var live = Ctrl.NewManager(Config());
        var owned = Assert.IsType<HttpClient>(live.HttpClient);
        await live.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => owned.GetAsync("/api/v1"));
    }

    [Fact]
    public void TransportOptions_AreAppliedToSuppliedHttpClient()
    {
        using var http = new HttpClient();
        Assert.Throws<ArgumentOutOfRangeException>(() => Ctrl.NewCluster(Config(), new()
        {
            HttpClient = http, TransportOptions = new() { Qps = 1, Burst = 0 }
        }));
    }

    private sealed class ControlledCache : ICache
    {
        public TaskCompletionSource<bool> Sync { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Lifetime { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Stopped { get; private set; }

        public async Task StartAsync(CancellationToken ct)
        {
            try { await Lifetime.Task.WaitAsync(ct); }
            finally { Stopped = true; }
        }

        public Task<bool> WaitForCacheSyncAsync(CancellationToken ct) => Sync.Task.WaitAsync(ct);
        public Task<T> GetAsync<T>(NamespacedName key, CancellationToken ct)
            where T : class, IKubernetesObject<V1ObjectMeta> => throw new NotSupportedException();
        public Task<ListPage<T>> ListAsync<T>(ListOptions? options, CancellationToken ct)
            where T : class, IKubernetesObject<V1ObjectMeta> => throw new NotSupportedException();
        public Task<IInformer<T>> GetInformerAsync<T>(CancellationToken ct)
            where T : class, IKubernetesObject<V1ObjectMeta> => throw new NotSupportedException();
        public Task IndexFieldAsync<T>(string field, Func<T, IEnumerable<string>> extractor, CancellationToken ct)
            where T : class, IKubernetesObject<V1ObjectMeta> => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manager_CancelsAllCachesWhenSecondSyncFailsOrCallerStopsDuringSync(bool callerStops)
    {
        var primary = new ControlledCache();
        var secondary = new ControlledCache();
        await using var manager = Ctrl.NewManager(options: new() { Client = new InMemoryFakeClient(), Cache = primary });
        await using var second = Ctrl.NewCluster(options: new() { Client = new InMemoryFakeClient(), Cache = secondary });
        manager.Add(second);
        using var stop = new CancellationTokenSource(Deadline);
        var run = manager.StartAsync(stop.Token);
        if (callerStops)
        {
            await stop.CancelAsync();
            await run.WaitAsync(Deadline);
        }
        else
        {
            // A failed secondary sync must interrupt a still-pending primary sync.
            secondary.Sync.SetResult(false);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => run.WaitAsync(Deadline));
            Assert.Contains("sync", error.Message);
        }
        Assert.False(manager.Elected.IsCompleted);
        Assert.True(primary.Stopped);
        Assert.True(secondary.Stopped);
    }

    [Fact]
    public async Task Manager_PropagatesSecondaryCacheFaultAfterElection()
    {
        var secondary = new ControlledCache();
        secondary.Sync.SetResult(true);
        await using var manager = Ctrl.NewManager(options: new() { Client = new InMemoryFakeClient() });
        await using var second = Ctrl.NewCluster(options: new()
        {
            Client = new InMemoryFakeClient(), Cache = secondary, UncachedTypes = [typeof(V1ConfigMap)]
        });
        manager.Add(second);
        using var stop = new CancellationTokenSource(Deadline);
        var run = manager.StartAsync(stop.Token);
        await manager.Elected.WaitAsync(stop.Token);
        await second.Client.CreateAsync(new V1ConfigMap { Metadata = new() { Name = "item", NamespaceProperty = "ns" } });
        Assert.Single(await second.Client.ListAsync<V1ConfigMap>());
        Assert.Empty(await manager.Client.ListAsync<V1ConfigMap>());
        var failure = new InvalidDataException("secondary cache failed");
        secondary.Lifetime.SetException(failure);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidDataException>(() => run.WaitAsync(Deadline)));
    }
}
