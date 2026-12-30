using System.Runtime.CompilerServices;
using System.Threading.Channels;
using ControllerRuntime.Cache;
using ControllerRuntime.Client;
using ControllerRuntime.Event;
using ControllerRuntime.Handler;
using ControllerRuntime.Predicate;
using ControllerRuntime.Reconcile;
using ControllerRuntime.Source;
using ControllerRuntime.WorkQueue;
using k8s;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed class EventsPredicatesHandlersSourcesTests
{
    [Fact]
    public void Predicates_AllBuiltInAndCombinators_EvaluateAccurately()
    {
        var oldObj = new WidgetV1
        {
            Metadata = new V1ObjectMeta
            {
                Name = "w1",
                Generation = 1,
                ResourceVersion = "10",
                Labels = new Dictionary<string, string> { ["a"] = "1" },
                Annotations = new Dictionary<string, string> { ["x"] = "1" }
            }
        };

        var sameGenNewRv = new WidgetV1
        {
            Metadata = new V1ObjectMeta
            {
                Name = "w1",
                Generation = 1,
                ResourceVersion = "11",
                Labels = new Dictionary<string, string> { ["a"] = "1" },
                Annotations = new Dictionary<string, string> { ["x"] = "2" }
            }
        };

        var newGenNewLabel = new WidgetV1
        {
            Metadata = new V1ObjectMeta
            {
                Name = "w1",
                Generation = 2,
                ResourceVersion = "12",
                Labels = new Dictionary<string, string> { ["a"] = "2" },
                Annotations = new Dictionary<string, string> { ["x"] = "1" }
            }
        };

        var genPred = new GenerationChangedPredicate<WidgetV1>();
        var rvPred = new ResourceVersionChangedPredicate<WidgetV1>();
        var annPred = new AnnotationChangedPredicate<WidgetV1>();
        var lblPred = new LabelChangedPredicate<WidgetV1>();

        Assert.False(genPred.Update(new UpdateEvent<WidgetV1>(oldObj, sameGenNewRv)));
        Assert.True(genPred.Update(new UpdateEvent<WidgetV1>(oldObj, newGenNewLabel)));

        Assert.True(rvPred.Update(new UpdateEvent<WidgetV1>(oldObj, sameGenNewRv)));
        Assert.False(rvPred.Update(new UpdateEvent<WidgetV1>(oldObj, oldObj)));

        Assert.True(annPred.Update(new UpdateEvent<WidgetV1>(oldObj, sameGenNewRv)));
        Assert.False(annPred.Update(new UpdateEvent<WidgetV1>(oldObj, newGenNewLabel)));

        Assert.False(lblPred.Update(new UpdateEvent<WidgetV1>(oldObj, sameGenNewRv)));
        Assert.True(lblPred.Update(new UpdateEvent<WidgetV1>(oldObj, newGenNewLabel)));

        var orPred = new OrPredicate<WidgetV1>(genPred, annPred);
        Assert.True(orPred.Update(new UpdateEvent<WidgetV1>(oldObj, sameGenNewRv)));

        var andPred = new AndPredicate<WidgetV1>(genPred, lblPred);
        Assert.True(andPred.Update(new UpdateEvent<WidgetV1>(oldObj, newGenNewLabel)));
        Assert.False(andPred.Update(new UpdateEvent<WidgetV1>(oldObj, sameGenNewRv)));

        var notPred = new NotPredicate<WidgetV1>(genPred);
        Assert.True(notPred.Update(new UpdateEvent<WidgetV1>(oldObj, sameGenNewRv)));
    }

    [Fact]
    public async Task Handlers_ObjectOwnerAndMapFunc_EnqueueExpectedRequests()
    {
        var scheme = TestSchemeFactory.Create();
        using var queue = new RateLimitingQueue<ReconcileRequest>(name: "handlers-test");

        var cm = new V1ConfigMap
        {
            Metadata = new V1ObjectMeta
            {
                Name = "child-1",
                NamespaceProperty = "prod",
                OwnerReferences =
                [
                    new V1OwnerReference
                    {
                        ApiVersion = "apps.example.io/v1",
                        Kind = "Widget",
                        Name = "owner-widget",
                        Uid = "uid-1",
                        Controller = true
                    },
                    new V1OwnerReference
                    {
                        ApiVersion = "apps.example.io/v1",
                        Kind = "Widget",
                        Name = "non-controller-owner",
                        Uid = "uid-2",
                        Controller = false
                    }
                ]
            }
        };

        // EnqueueRequestForObject
        var objHandler = new EnqueueRequestForObject<V1ConfigMap>();
        objHandler.Create(new CreateEvent<V1ConfigMap>(cm), queue);
        var (req1, _) = await queue.GetAsync();
        Assert.Equal(new NamespacedName("prod", "child-1"), req1.NamespacedName);
        queue.Done(req1);

        // EnqueueRequestForOwner (IsController = true)
        var ctrlOwnerHandler = new EnqueueRequestForOwner<V1ConfigMap>(scheme, typeof(WidgetV1), isController: true);
        ctrlOwnerHandler.Create(new CreateEvent<V1ConfigMap>(cm), queue);
        Assert.Equal(1, queue.Len);
        var (req2, _) = await queue.GetAsync();
        Assert.Equal(new NamespacedName("prod", "owner-widget"), req2.NamespacedName);
        queue.Done(req2);

        // EnqueueRequestsFromMapFunc
        var mapHandler = new EnqueueRequestsFromMapFunc<V1ConfigMap>(obj =>
        [
            new ReconcileRequest("prod", obj.Metadata.Name + "-mapped-a"),
            new ReconcileRequest("prod", obj.Metadata.Name + "-mapped-b")
        ]);
        mapHandler.Generic(new GenericEvent<V1ConfigMap>(cm), queue);
        Assert.Equal(2, queue.Len);
    }

    [Fact]
    public async Task ChannelSource_DispatchesMatchingGenericEvents()
    {
        var channel = Channel.CreateUnbounded<GenericEvent<WidgetV1>>();
        using var queue = new RateLimitingQueue<ReconcileRequest>(name: "channel-test");

        var predicate = new PredicateFuncs<WidgetV1>
        {
            GenericFunc = e => e.Object.Metadata.Name != "skip-me"
        };
        var source = new ChannelSource<WidgetV1>(channel.Reader, new EnqueueRequestForObject<WidgetV1>(), predicate);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await source.StartAsync(queue, cts.Token);

        await channel.Writer.WriteAsync(new GenericEvent<WidgetV1>(new WidgetV1
        {
            Metadata = new V1ObjectMeta { Name = "skip-me", NamespaceProperty = "default" }
        }), cts.Token);
        await channel.Writer.WriteAsync(new GenericEvent<WidgetV1>(new WidgetV1
        {
            Metadata = new V1ObjectMeta { Name = "accept-me", NamespaceProperty = "default" }
        }), cts.Token);
        channel.Writer.Complete();

        var (req, shutdown) = await queue.GetAsync(cts.Token);
        Assert.False(shutdown);
        Assert.Equal("accept-me", req.Name);
        queue.Done(req);
    }

    [Fact]
    public async Task SharedInformer_RelistsOn410Gone_AndSupportsSecondaryFieldIndex()
    {
        var listWatcher = new SimulatedGoneListWatcher();
        var informer = new SharedInformer<WidgetV1>(listWatcher);
        informer.AddIndex("spec.tier", w => string.IsNullOrEmpty(w.Spec.Tier) ? [] : [w.Spec.Tier]);

        var updatedTcs = new TaskCompletionSource<WidgetV1>(TaskCreationOptions.RunContinuationsAsynchronously);
        informer.AddEventHandler(onUpdate: (_, newObj) =>
        {
            if (newObj.Spec.Replicas == 5)
            {
                updatedTcs.TrySetResult(newObj);
            }
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var runTask = informer.StartAsync(cts.Token);

        Assert.True(await informer.WaitForSyncAsync(cts.Token));
        var updated = await updatedTcs.Task.WaitAsync(cts.Token);
        Assert.Equal(5, updated.Spec.Replicas);
        Assert.True(listWatcher.ListCount >= 2); // relisted after 410 Gone

        var goldItems = informer.List(new ListOptions { FieldSelector = "spec.tier=gold" });
        Assert.Single(goldItems);
        Assert.Equal("w-rel", goldItems[0].Metadata.Name);

        await cts.CancelAsync();
        await runTask;
    }

    [Fact]
    public async Task ChannelSource_SurvivesPredicateAndHandlerExceptions()
    {
        var channel = Channel.CreateUnbounded<GenericEvent<WidgetV1>>();
        using var queue = new RateLimitingQueue<ReconcileRequest>(name: "channel-resilience");

        var predicate = new PredicateFuncs<WidgetV1>
        {
            GenericFunc = e =>
            {
                if (e.Object.Metadata.Name == "bad-pred")
                {
                    throw new InvalidOperationException("predicate boom");
                }

                return true;
            }
        };

        var handler = new EnqueueRequestsFromMapFunc<WidgetV1>(obj =>
        {
            if (obj.Metadata.Name == "bad-handler")
            {
                throw new InvalidOperationException("handler boom");
            }

            return [new ReconcileRequest(obj.Metadata.NamespaceProperty ?? "default", obj.Metadata.Name)];
        });

        var source = new ChannelSource<WidgetV1>(channel.Reader, handler, predicate);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await source.StartAsync(queue, cts.Token);

        await channel.Writer.WriteAsync(new GenericEvent<WidgetV1>(new WidgetV1 { Metadata = new V1ObjectMeta { Name = "bad-pred", NamespaceProperty = "default" } }), cts.Token);
        await channel.Writer.WriteAsync(new GenericEvent<WidgetV1>(new WidgetV1 { Metadata = new V1ObjectMeta { Name = "bad-handler", NamespaceProperty = "default" } }), cts.Token);
        await channel.Writer.WriteAsync(new GenericEvent<WidgetV1>(new WidgetV1 { Metadata = new V1ObjectMeta { Name = "good-after-errors", NamespaceProperty = "default" } }), cts.Token);
        channel.Writer.Complete();

        var (req, shutdown) = await queue.GetAsync(cts.Token);
        Assert.False(shutdown);
        Assert.Equal("good-after-errors", req.Name);
        queue.Done(req);
    }

    [Fact]
    public async Task SharedInformer_ResumesWatchOnNormalEof_ResyncsLocally_IgnoresMissingDelete_AndOrdersReplayBeforeLiveUpdate()
    {
        var watcher = new EofResumingListWatcher();
        var informer = new SharedInformer<WidgetV1>(watcher, syncPeriod: TimeSpan.FromMilliseconds(60));
        var resyncCount = 0;
        var deleteCount = 0;

        informer.AddEventHandler(
            onUpdate: (oldObj, newObj) =>
            {
                if (oldObj.Metadata.ResourceVersion == newObj.Metadata.ResourceVersion)
                {
                    Interlocked.Increment(ref resyncCount);
                }
            },
            onDelete: _ => Interlocked.Increment(ref deleteCount));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var startTask = informer.StartAsync(cts.Token);

        Assert.True(await informer.WaitForSyncAsync(cts.Token));
        await watcher.SecondWatchStarted.Task.WaitAsync(cts.Token);

        // Normal EOF resumed WatchAsync(101) without issuing a second ListAsync!
        Assert.Equal(1, watcher.ListCount);
        Assert.Equal(["100", "101"], watcher.WatchRvs);

        // Wait for at least one local SyncPeriod resync OnUpdate(obj, obj)
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(2);
        while (Volatile.Read(ref resyncCount) == 0 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(20, cts.Token);
        }
        Assert.True(Volatile.Read(ref resyncCount) >= 1);

        // ApplyDeleted for nonexistent key MUST NOT invoke OnDelete
        informer.ApplyDeleted(new WidgetV1 { Metadata = new V1ObjectMeta { Name = "does-not-exist", NamespaceProperty = "default" } });
        Assert.Equal(0, Volatile.Read(ref deleteCount));

        // AddEventHandler replay must complete BEFORE live update arrives for that handler
        var events = new List<string>();
        var replayStarted = new ManualResetEventSlim(false);
        var allowReplayContinue = new ManualResetEventSlim(false);
        var updateReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var addHandlerTask = Task.Run(() =>
        {
            informer.AddEventHandler(
                onAdd: obj =>
                {
                    replayStarted.Set();
                    allowReplayContinue.Wait(TimeSpan.FromSeconds(2));
                    lock (events)
                    {
                        events.Add($"ADD:{obj.Metadata.ResourceVersion}");
                    }
                },
                onUpdate: (_, newObj) =>
                {
                    if (newObj.Metadata.ResourceVersion == "102")
                    {
                        lock (events)
                        {
                            events.Add($"UPD:{newObj.Metadata.ResourceVersion}");
                        }

                        updateReceived.TrySetResult();
                    }
                });
        });

        Assert.True(replayStarted.Wait(TimeSpan.FromSeconds(2)));
        // Fire live update while initial replay is paused
        informer.ApplyModified(new WidgetV1
        {
            Metadata = new V1ObjectMeta { Name = "w-eof", NamespaceProperty = "default", ResourceVersion = "102" },
            Spec = new WidgetSpec { Replicas = 9 }
        });
        allowReplayContinue.Set();
        await addHandlerTask;
        await updateReceived.Task.WaitAsync(cts.Token);

        lock (events)
        {
            Assert.True(events.Count >= 2);
            Assert.StartsWith("ADD:", events[0]);
            Assert.Equal("UPD:102", events[1]);
        }

        await cts.CancelAsync();
        await startTask;
    }

    private sealed class EofResumingListWatcher : IListWatcher<WidgetV1>
    {
        public int ListCount { get; private set; }
        public List<string> WatchRvs { get; } = [];
        public TaskCompletionSource SecondWatchStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ListResult<WidgetV1>> ListAsync(CancellationToken cancellationToken)
        {
            ListCount++;
            var item = new WidgetV1
            {
                Metadata = new V1ObjectMeta { Name = "w-eof", NamespaceProperty = "default", ResourceVersion = "100" },
                Spec = new WidgetSpec { Replicas = 1 }
            };
            return Task.FromResult(new ListResult<WidgetV1>([item], "100"));
        }

        public async IAsyncEnumerable<WatchNotification<WidgetV1>> WatchAsync(
            string resourceVersion,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            WatchRvs.Add(resourceVersion);
            if (WatchRvs.Count == 1)
            {
                yield return new WatchNotification<WidgetV1>(WatchEventType.Bookmark, new WidgetV1
                {
                    Metadata = new V1ObjectMeta { ResourceVersion = "101" }
                });
                yield break; // Normal EOF
            }

            SecondWatchStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private sealed class SimulatedGoneListWatcher : IListWatcher<WidgetV1>
    {
        public int ListCount { get; private set; }

        public Task<ListResult<WidgetV1>> ListAsync(CancellationToken cancellationToken)
        {
            ListCount++;
            var replicas = ListCount == 1 ? 1 : 5;
            var rv = ListCount == 1 ? "100" : "200";
            var item = new WidgetV1
            {
                Metadata = new V1ObjectMeta { Name = "w-rel", NamespaceProperty = "default", ResourceVersion = rv },
                Spec = new WidgetSpec { Replicas = replicas, Tier = "gold" }
            };
            return Task.FromResult(new ListResult<WidgetV1>([item], rv));
        }

        public async IAsyncEnumerable<WatchNotification<WidgetV1>> WatchAsync(
            string resourceVersion,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (resourceVersion == "100")
            {
                await Task.Yield();
                throw KubeApiException.Gone("too old resource version: 100");
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            yield break;
        }
    }
}
