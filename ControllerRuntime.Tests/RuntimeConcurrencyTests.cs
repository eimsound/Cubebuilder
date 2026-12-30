using System.Runtime.CompilerServices;
using ControllerRuntime.Cache;
using ControllerRuntime.Client;
using ControllerRuntime.EnvTest;
using ControllerRuntime.Event;
using ControllerRuntime.Handler;
using ControllerRuntime.Reconcile;
using ControllerRuntime.Recorder;
using ControllerRuntime.Source;
using ControllerRuntime.WorkQueue;
using k8s;
using k8s.Models;
using KubeMachinery.Schema;
using KubeMachinery.Validation;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed class RuntimeConcurrencyTests
{
    private static V1ConfigMap Map(string value) => new()
    {
        Metadata = new() { Name = "item", NamespaceProperty = "ns", ResourceVersion = value },
        Data = new Dictionary<string, string> { ["value"] = value }
    };

    [Fact]
    public void IndexExtractors_GetClonesAndFailuresPreserveAllIndexesAndStore()
    {
        var informer = new SharedInformer<V1ConfigMap>();
        informer.ApplyAdded(Map("1"));
        informer.AddIndex("value", obj =>
        {
            obj.Metadata.Name = "poison";
            return [obj.Data["value"]];
        });
        informer.AddIndex("reject", obj => obj.Data["value"] == "2" ? throw new InvalidDataException() : ["ok"]);
        Assert.Throws<InvalidDataException>(() => informer.ApplyModified(Map("2")));
        Assert.Throws<InvalidDataException>(() => informer.ReplaceStore([Map("3"), Map("2")]));
        var item = Assert.Single(informer.List(new() { FieldSelector = "value=1" }));
        Assert.Equal("item", item.Metadata.Name);
        Assert.True(informer.TryGet(new("ns", "item"), out var found));
        Assert.Equal("item", found!.Metadata.Name);
        Assert.Equal("1", found.Metadata.ResourceVersion);
    }

    private sealed class Watch : IListWatcher<V1ConfigMap>
    {
        public List<string> Versions { get; } = [];
        public TaskCompletionSource Seen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ListResult<V1ConfigMap>> ListAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ListResult<V1ConfigMap>([Map("1")], "1"));
        public async IAsyncEnumerable<WatchNotification<V1ConfigMap>> WatchAsync(string resourceVersion,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Versions.Add(resourceVersion);
            if (Versions.Count == 1) yield return new(WatchEventType.Modified, Map("2"));
            if (Versions.Count == 2) yield break;
            Seen.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    [Fact]
    public async Task RejectedWatchEvent_DoesNotAdvanceVersionAndEmptyWatchBacksOff()
    {
        var watch = new Watch();
        var informer = new SharedInformer<V1ConfigMap>(watch);
        informer.AddIndex("value", obj => obj.Data["value"] == "2" ? throw new InvalidDataException() : ["ok"]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var start = Environment.TickCount64;
        var run = informer.StartAsync(timeout.Token);
        await watch.Seen.Task.WaitAsync(timeout.Token);
        await timeout.CancelAsync();
        await run;
        Assert.Equal(["1", "1", "1"], watch.Versions);
        Assert.True(Environment.TickCount64 - start >= 200);
    }

    private sealed class StalledStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    private sealed class StalledWatch : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage { Content = new StreamContent(new StalledStream()) });
    }

    [Fact]
    public async Task StalledWatch_AbortsReadBeforeCallerDeadline()
    {
        using var http = new HttpClient(new StalledWatch());
        using var transport = new KubeHttpTransport(http, new Uri("http://localhost"));
        var watcher = new InformerCache.KubernetesListWatcher<V1Pod>(transport, Scheme.CreateDefault(),
            new CacheOptions { WatchReadTimeout = TimeSpan.FromMilliseconds(50) });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        await using var stream = watcher.WatchAsync("", deadline.Token).GetAsyncEnumerator();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stream.MoveNextAsync().AsTask());
        Assert.False(deadline.IsCancellationRequested);
    }

    [Fact]
    public async Task FakeCache_SnapshotAndConcurrentUpdatesConverge()
    {
        var client = new InMemoryFakeClient();
        var map = Map("0");
        await client.CreateAsync(map);
        using var cache = client.CreateCache();
        var reads = Enumerable.Range(0, 12).Select(_ => Task.Run(() => cache.GetInformerAsync<V1ConfigMap>())).ToArray();
        for (int i = 1; i <= 25; i++)
        {
            map.Data["value"] = i.ToString();
            await client.UpdateAsync(map);
        }
        var informers = await Task.WhenAll(reads);
        Assert.All(informers, informer => Assert.Same(informers[0], informer));
        Assert.Equal("25", (await cache.GetAsync<V1ConfigMap>(new("ns", "item"))).Data["value"]);
    }

    [Fact]
    public async Task UpdateMapping_EnqueuesBothSidesAndDeduplicatesSharedKeys()
    {
        using var queue = new RateLimitingQueue<ReconcileRequest>();
        var handler = new EnqueueRequestsFromMapFunc<string>(name => [new("ns", name), new("ns", "shared")]);
        handler.Update(new("old", "new"), queue);
        Assert.Equal(3, queue.Len);
        foreach (var name in new[] { "old", "shared", "new" })
            Assert.Equal(new ReconcileRequest("ns", name), (await queue.GetAsync()).Item);
    }

    private sealed class DynamicSource : ISource
    {
        public TaskCompletionSource Canceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task StartAsync(IRateLimitingQueue<ReconcileRequest> queue, CancellationToken cancellationToken)
        {
            cancellationToken.Register(() => Canceled.TrySetResult());
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DynamicSource_RemainsLinkedAfterWatchReturns(bool cancelWatch)
    {
        var controller = new Controller.Controller("dynamic", new ReconcileFunc(_ => Task.FromResult(new ReconcileResult())));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var watch = new CancellationTokenSource();
        var run = controller.StartAsync(stop.Token);
        var source = new DynamicSource();
        await controller.WatchAsync(source, watch.Token);
        await (cancelWatch ? watch : stop).CancelAsync();
        await source.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await stop.CancelAsync();
        await run;
    }

    [Fact]
    public async Task CanceledConsumersAndOversizedDelay_DoNotBlockDelivery()
    {
        using var queue = new RateLimitingQueue<int>();
        using var stop = new CancellationTokenSource();
        var pending = Enumerable.Range(0, 100).Select(_ => queue.GetAsync(stop.Token).AsTask()).ToArray();
        await stop.CancelAsync();
        foreach (var task in pending) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        queue.AddAfter(7, TimeSpan.MaxValue);
        Assert.Equal(0, queue.Len);
        queue.AddAfter(7, TimeSpan.FromMilliseconds(10));
        Assert.Equal(7, (await queue.GetAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3))).Item);
    }

    [Fact]
    public async Task Recorder_SnapshotsIdentityAndFlushesEverySubmission()
    {
        var client = new InMemoryFakeClient();
        var recorder = new KubeEventRecorder(client, "test", new EventRecorderOptions { Burst = 0, AggregationWindow = TimeSpan.Zero });
        var map = Map("old");
        for (var i = 0; i < 32; i++) recorder.Event(map, Recorder.EventType.Normal, "Test", "ok");
        map.Metadata.Name = "changed";
        await recorder.FlushAsync();
        var events = await client.ListAsync<Corev1Event>();
        Assert.Equal(32, events.Count);
        Assert.All(events, item => Assert.Equal("item", item.InvolvedObject.Name));
        Assert.Empty(KubeValidation.IsDns1123Subdomain(KubeEventRecorder.BuildSafeEventName("bad.-.name", DateTime.UtcNow)));
    }

    [Fact]
    public async Task EnvTest_ProtectsPrivateKeysAndCleansUpAfterPartialStartup()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var key = Path.Combine(dir.FullName, "key");
            EnvTestEnvironment.WritePrivateKey(key, "test");
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(key));
            var etcd = Path.Combine(dir.FullName, "etcd");
            var marker = Path.Combine(dir.FullName, "marker");
            File.WriteAllText(etcd, "#!/bin/sh\nprintf '%s' \"$1\" > \"" + marker + "\"\n");
            File.SetUnixFileMode(etcd, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            File.WriteAllText(Path.Combine(dir.FullName, "kube-apiserver"), "");
            await using var environment = new EnvTestEnvironment(new()
            {
                BinaryAssetsDirectory = dir.FullName, ControlPlaneStartTimeout = TimeSpan.FromSeconds(5)
            });
            var run = environment.StartAsync();
            var stop = environment.StopAsync();
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => run);
            Assert.Contains("etcd exited prematurely", failure.Message);
            await stop;
            var path = File.ReadAllText(marker)["--data-dir=".Length..];
            Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
            Assert.Null(environment.Config);
            Assert.False(environment.IsRunning);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task FakeCache_UnstructuredInformersTrackOnlyTheirOwnKind()
    {
        var client = new InMemoryFakeClient();
        using var cache = client.CreateCache();
        var split = new DelegatingClient(client, cache, cacheUnstructured: true);
        var mapKind = client.Scheme.GetGvk<V1ConfigMap>();
        var podKind = client.Scheme.GetGvk<V1Pod>();
        Assert.Empty(await split.ListAsync(mapKind));
        Assert.Empty(await split.ListAsync(podKind));
        var map = Map("1");
        await client.CreateAsync(map);
        await client.CreateAsync(new V1Pod { Metadata = new() { Name = "item", NamespaceProperty = "ns" } });
        Assert.Equal("ConfigMap", (await split.GetAsync(new("ns", "item"), new UnstructuredObject { GroupVersionKind = mapKind })).Kind);
        await client.DeleteAsync(map);
        Assert.Empty(await split.ListAsync(mapKind));
        Assert.Equal("Pod", Assert.Single(await split.ListAsync(podKind)).Kind);
    }
}
