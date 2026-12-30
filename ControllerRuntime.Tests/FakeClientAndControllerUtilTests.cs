using ControllerRuntime.Client;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed class FakeClientAndControllerUtilTests
{
    [Fact]
    public async Task FakeClient_CrudOptimisticConcurrencyGenerationAndStatusSubresource()
    {
        var scheme = TestSchemeFactory.Create();
        var client = InMemoryFakeClient.Builder()
            .WithScheme(scheme)
            .WithStatusSubresources(typeof(WidgetV1))
            .Build();

        var widget = new WidgetV1
        {
            Metadata = new V1ObjectMeta
            {
                Name = "demo",
                NamespaceProperty = "default",
                Labels = new Dictionary<string, string> { ["app"] = "demo" }
            },
            Spec = new WidgetSpec { Image = "nginx:1.25", Replicas = 2 },
            Status = new WidgetStatus { ReadyReplicas = 0, Phase = "Pending" }
        };

        await client.CreateAsync(widget);
        Assert.False(string.IsNullOrEmpty(widget.Metadata.Uid));
        Assert.False(string.IsNullOrEmpty(widget.Metadata.ResourceVersion));
        Assert.Equal(1, widget.Metadata.Generation);

        // Duplicate create throws AlreadyExists
        var dupEx = await Assert.ThrowsAsync<KubeApiException>(() => client.CreateAsync(new WidgetV1
        {
            Metadata = new V1ObjectMeta { Name = "demo", NamespaceProperty = "default" }
        }));
        Assert.True(KubeErrorHelper.IsAlreadyExists(dupEx));

        // Update status via Status() subresource -> does NOT overwrite spec and does NOT increment generation
        var statusObj = await client.GetAsync<WidgetV1>(new NamespacedName("default", "demo"));
        statusObj.Spec.Replicas = 999; // should be ignored by status subresource update
        statusObj.Status ??= new();
        statusObj.Status.ReadyReplicas = 2;
        statusObj.Status.Phase = "Running";
        await client.Status().UpdateAsync(statusObj);

        var afterStatus = await client.GetAsync<WidgetV1>(new NamespacedName("default", "demo"));
        Assert.Equal(2, afterStatus.Spec.Replicas);
        Assert.Equal(2, afterStatus.Status!.ReadyReplicas);
        Assert.Equal("Running", afterStatus.Status!.Phase);
        Assert.Equal(1, afterStatus.Metadata.Generation);

        // Stale resourceVersion update throws 409 Conflict
        widget.Spec.Replicas = 5;
        var conflictEx = await Assert.ThrowsAsync<KubeApiException>(() => client.UpdateAsync(widget));
        Assert.True(KubeErrorHelper.IsConflict(conflictEx));

        // Spec update increments generation AND preserves existing status subresource
        afterStatus.Spec.Replicas = 4;
        afterStatus.Status!.Phase = "ShouldBeIgnoredByMainUpdate";
        await client.UpdateAsync(afterStatus);

        var afterSpecUpdate = await client.GetAsync<WidgetV1>(new NamespacedName("default", "demo"));
        Assert.Equal(4, afterSpecUpdate.Spec.Replicas);
        Assert.Equal(2, afterSpecUpdate.Metadata.Generation);
        Assert.Equal("Running", afterSpecUpdate.Status!.Phase);

        // Metadata-only update does NOT increment generation
        afterSpecUpdate.Metadata.Annotations = new Dictionary<string, string> { ["note"] = "hello" };
        await client.UpdateAsync(afterSpecUpdate);
        var afterMetaUpdate = await client.GetAsync<WidgetV1>(new NamespacedName("default", "demo"));
        Assert.Equal(2, afterMetaUpdate.Metadata.Generation);

        // Delete removes object when no finalizers exist
        await client.DeleteAsync(afterMetaUpdate);
        var notFoundEx = await Assert.ThrowsAsync<KubeApiException>(() =>
            client.GetAsync<WidgetV1>(new NamespacedName("default", "demo")));
        Assert.True(KubeErrorHelper.IsNotFound(notFoundEx));
    }

    [Fact]
    public async Task FakeClient_FinalizerDeletionSemantics()
    {
        var scheme = TestSchemeFactory.Create();
        var client = InMemoryFakeClient.Builder().WithScheme(scheme).Build();
        var events = new List<FakeWatchEventType>();
        using var sub = client.Subscribe(e => events.Add(e.Type));

        var cm = new V1ConfigMap
        {
            Metadata = new V1ObjectMeta
            {
                Name = "finalized-cm",
                NamespaceProperty = "default",
                Finalizers = ["example.io/cleanup"]
            },
            Data = new Dictionary<string, string> { ["k"] = "v" }
        };

        await client.CreateAsync(cm);
        await client.DeleteAsync(cm);

        // Still exists with DeletionTimestamp set!
        var fetched = await client.GetAsync<V1ConfigMap>(new NamespacedName("default", "finalized-cm"));
        Assert.NotNull(fetched.Metadata.DeletionTimestamp);
        Assert.Contains("example.io/cleanup", fetched.Metadata.Finalizers);

        // Remove finalizer -> immediately deleted from store!
        Assert.True(ControllerUtil.RemoveFinalizer(fetched, "example.io/cleanup"));
        await client.UpdateAsync(fetched);

        var ex = await Assert.ThrowsAsync<KubeApiException>(() =>
            client.GetAsync<V1ConfigMap>(new NamespacedName("default", "finalized-cm")));
        Assert.True(KubeErrorHelper.IsNotFound(ex));
        Assert.Equal([FakeWatchEventType.Added, FakeWatchEventType.Modified, FakeWatchEventType.Deleted], events);
    }

    [Fact]
    public async Task FakeClient_MergePatchJsonPatchAndApplyPatch()
    {
        var scheme = TestSchemeFactory.Create();
        var client = InMemoryFakeClient.Builder().WithScheme(scheme).Build();

        var widget = new WidgetV1
        {
            Metadata = new V1ObjectMeta { Name = "patchable", NamespaceProperty = "default" },
            Spec = new WidgetSpec { Image = "v1", Replicas = 1, Tier = "basic" }
        };
        await client.CreateAsync(widget);

        // MergeFromPatch
        var patch = new MergeFromPatch(widget);
        widget.Spec.Replicas = 3;
        await client.PatchAsync(widget, patch);

        var afterMerge = await client.GetAsync<WidgetV1>(new NamespacedName("default", "patchable"));
        Assert.Equal(3, afterMerge.Spec.Replicas);
        Assert.Equal("v1", afterMerge.Spec.Image);

        // JsonPatch (RFC 6902)
        var jsonPatch = new RawPatch(
            PatchType.JsonPatch,
            """[{"op":"replace","path":"/spec/image","value":"v2"},{"op":"remove","path":"/spec/tier"}]""");
        await client.PatchAsync(afterMerge, jsonPatch);

        var afterJsonPatch = await client.GetAsync<WidgetV1>(new NamespacedName("default", "patchable"));
        Assert.Equal("v2", afterJsonPatch.Spec.Image);
        Assert.Null(afterJsonPatch.Spec.Tier);

        // ApplyPatch creating new object via SSA
        var ssaObj = new WidgetV1
        {
            Metadata = new V1ObjectMeta { Name = "ssa-new", NamespaceProperty = "default" },
            Spec = new WidgetSpec { Image = "ssa:1", Replicas = 2 }
        };
        await client.PatchAsync(ssaObj, new ApplyPatch(), new PatchOptions { FieldManager = "test-ctrl", Force = true });
        var fetchedSsa = await client.GetAsync<WidgetV1>(new NamespacedName("default", "ssa-new"));
        Assert.Equal("ssa:1", fetchedSsa.Spec.Image);
    }

    [Fact]
    public async Task FakeClient_LabelSelectorsFieldIndexesAndDeleteAllOf()
    {
        var scheme = TestSchemeFactory.Create();
        var client = InMemoryFakeClient.Builder()
            .WithScheme(scheme)
            .WithIndex<WidgetV1>("spec.tier", w => string.IsNullOrEmpty(w.Spec.Tier) ? [] : [w.Spec.Tier])
            .WithObjects(
                new WidgetV1
                {
                    Metadata = new V1ObjectMeta { Name = "w1", NamespaceProperty = "ns-a", Labels = new Dictionary<string, string> { ["env"] = "prod" } },
                    Spec = new WidgetSpec { Tier = "gold" }
                },
                new WidgetV1
                {
                    Metadata = new V1ObjectMeta { Name = "w2", NamespaceProperty = "ns-a", Labels = new Dictionary<string, string> { ["env"] = "dev" } },
                    Spec = new WidgetSpec { Tier = "silver" }
                },
                new WidgetV1
                {
                    Metadata = new V1ObjectMeta { Name = "w3", NamespaceProperty = "ns-b", Labels = new Dictionary<string, string> { ["env"] = "prod" } },
                    Spec = new WidgetSpec { Tier = "gold" }
                })
            .Build();

        var goldInNsA = await client.ListAsync<WidgetV1>(new ListOptions
        {
            Namespace = "ns-a",
            FieldSelector = "spec.tier=gold"
        });
        Assert.Single(goldInNsA);
        Assert.Equal("w1", goldInNsA[0].Metadata.Name);

        var allProd = await client.ListAsync<WidgetV1>(new ListOptions
        {
            LabelSelector = "env=prod"
        });
        Assert.Equal(2, allProd.Count);

        await client.DeleteAllOfAsync<WidgetV1>(new DeleteAllOfOptions
        {
            Namespace = "ns-a",
            LabelSelector = "env=dev"
        });
        var remaining = await client.ListAsync<WidgetV1>();
        Assert.Equal(2, remaining.Count);
    }

    [Fact]
    public async Task DelegatingClient_UsesCacheForCachedTypesAndBypassesForUncachedTypes()
    {
        var scheme = TestSchemeFactory.Create();
        // Use TWO distinct backing stores with DIFFERENT values to prove which backing store served each read!
        var directClient = InMemoryFakeClient.Builder()
            .WithScheme(scheme)
            .WithObjects(
                new V1ConfigMap
                {
                    Metadata = new V1ObjectMeta { Name = "c1", NamespaceProperty = "default" },
                    Data = new Dictionary<string, string> { ["source"] = "direct-api" }
                },
                new V1Secret
                {
                    Metadata = new V1ObjectMeta { Name = "s1", NamespaceProperty = "default" },
                    StringData = new Dictionary<string, string> { ["source"] = "direct-api" }
                })
            .Build();

        var cacheBackingClient = InMemoryFakeClient.Builder()
            .WithScheme(scheme)
            .WithObjects(
                new V1ConfigMap
                {
                    Metadata = new V1ObjectMeta { Name = "c1", NamespaceProperty = "default" },
                    Data = new Dictionary<string, string> { ["source"] = "cache" }
                },
                new V1Secret
                {
                    Metadata = new V1ObjectMeta { Name = "s1", NamespaceProperty = "default" },
                    StringData = new Dictionary<string, string> { ["source"] = "cache" }
                })
            .Build();

        using var fakeCache = cacheBackingClient.CreateCache();
        var delegating = new DelegatingClient(directClient, fakeCache, uncachedTypes: [typeof(V1Secret)]);

        // Cached type (ConfigMap) MUST be served from fakeCache, NOT directClient
        var cachedCm = await delegating.GetAsync<V1ConfigMap>(new NamespacedName("default", "c1"));
        Assert.Equal("cache", cachedCm.Data["source"]);
        var cachedList = await delegating.ListAsync<V1ConfigMap>();
        Assert.Single(cachedList);
        Assert.Equal("cache", cachedList[0].Data["source"]);

        // Uncached type (Secret) MUST bypass cache and be served from directClient
        var uncachedSecret = await delegating.GetAsync<V1Secret>(new NamespacedName("default", "s1"));
        Assert.Equal("direct-api", uncachedSecret.StringData["source"]);
        var uncachedList = await delegating.ListAsync<V1Secret>();
        Assert.Single(uncachedList);
        Assert.Equal("direct-api", uncachedList[0].StringData["source"]);
    }

    [Fact]
    public async Task FakeClient_StatusDropOnCreate_OptimisticConcurrencyOnUpdateAndStatusPatch_DeletionTimestampProtection_AndUnstructured()
    {
        var scheme = TestSchemeFactory.Create();
        var client = InMemoryFakeClient.Builder()
            .WithScheme(scheme)
            .WithStatusSubresources(typeof(WidgetV1))
            .Build();

        // 1. CreateAsync drops .status when status subresource is registered
        var widget = new WidgetV1
        {
            Metadata = new V1ObjectMeta { Name = "w-drop", NamespaceProperty = "default" },
            Spec = new WidgetSpec { Image = "nginx", Replicas = 1 },
            Status = new WidgetStatus { Phase = "ShouldBeDropped", ReadyReplicas = 99 }
        };
        await client.CreateAsync(widget);
        var fetched = await client.GetAsync<WidgetV1>(new NamespacedName("default", "w-drop"));
        Assert.Null(fetched.Status?.Phase);
        Assert.Equal(0, fetched.Status?.ReadyReplicas ?? 0);

        // 2. UpdateAsync rejects missing/empty resourceVersion
        var missingRv = new WidgetV1
        {
            Metadata = new V1ObjectMeta { Name = "w-drop", NamespaceProperty = "default", ResourceVersion = "" },
            Spec = new WidgetSpec { Image = "nginx", Replicas = 2 }
        };
        var invalidEx = await Assert.ThrowsAsync<KubeApiException>(() => client.UpdateAsync(missingRv));
        Assert.True(KubeErrorHelper.IsInvalid(invalidEx));

        // 3. PatchSubResourceAsync enforces optimistic concurrency when resourceVersion is included
        var staleStatusPatch = new RawPatch(
            PatchType.MergePatch,
            """{"metadata":{"resourceVersion":"stale-rv"},"status":{"phase":"Ready"}}""");
        var conflictEx = await Assert.ThrowsAsync<KubeApiException>(() => client.Status().PatchAsync(fetched, staleStatusPatch));
        Assert.True(KubeErrorHelper.IsConflict(conflictEx));

        // 4. PatchAsync cannot forge deletionTimestamp
        var forgeDeletionPatch = new RawPatch(
            PatchType.MergePatch,
            """{"metadata":{"deletionTimestamp":"2026-01-01T00:00:00Z"}}""");
        var forged = await Assert.ThrowsAsync<KubeApiException>(() => client.PatchAsync(fetched, forgeDeletionPatch));
        Assert.True(KubeErrorHelper.IsInvalid(forged));
        var afterForge = await client.GetAsync<WidgetV1>(new NamespacedName("default", "w-drop"));
        Assert.Null(afterForge.Metadata.DeletionTimestamp);

        // 5. UnstructuredObject GetAsync(key, target) and ListAsync(gvk)
        var u = new UnstructuredObject { GroupVersionKind = new GroupVersionKind("apps.example.io", "v1", "Widget") };
        await client.GetAsync(new NamespacedName("default", "w-drop"), u);
        Assert.Equal("nginx", u.GetNestedString("spec", "image"));

        var uList = await client.ListAsync(new GroupVersionKind("apps.example.io", "v1", "Widget"), new ListOptions { Namespace = "default" });
        Assert.Single(uList);
        Assert.Equal("w-drop", uList[0].Name);
    }

    [Fact]
    public async Task ControllerUtil_RejectsKeyMutationOnCreateBranch()
    {
        var scheme = TestSchemeFactory.Create();
        var client = InMemoryFakeClient.Builder().WithScheme(scheme).Build();

        var cm1 = new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "orig-1", NamespaceProperty = "default" } };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ControllerUtil.CreateOrUpdateAsync(client, cm1, () => cm1.Metadata.Name = "mutated-1"));

        var cm2 = new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "orig-2", NamespaceProperty = "default" } };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ControllerUtil.CreateOrPatchAsync(client, cm2, () => cm2.Metadata.NamespaceProperty = "other-ns"));
    }

    [Fact]
    public async Task ControllerUtil_CreateOrUpdate_CreateOrPatch_AndOwnerRefs()
    {
        var scheme = TestSchemeFactory.Create();
        var client = InMemoryFakeClient.Builder().WithScheme(scheme).Build();

        var owner = new WidgetV1
        {
            Metadata = new V1ObjectMeta { Name = "parent", NamespaceProperty = "default" },
            Spec = new WidgetSpec { Image = "app:1" }
        };
        await client.CreateAsync(owner);

        var child = new V1ConfigMap
        {
            Metadata = new V1ObjectMeta { Name = "child-cm", NamespaceProperty = "default" }
        };

        // 1. Created
        var r1 = await ControllerUtil.CreateOrUpdateAsync(client, child, () =>
        {
            child.Data = new Dictionary<string, string> { ["k"] = "v1" };
            ControllerUtil.SetControllerReference(owner, child, scheme);
            ControllerUtil.AddFinalizer(child, "example.io/f1");
        });
        Assert.Equal(OperationResult.Created, r1);
        Assert.True(ControllerUtil.ContainsFinalizer(child, "example.io/f1"));
        Assert.Single(child.Metadata.OwnerReferences);
        Assert.True(child.Metadata.OwnerReferences[0].Controller);

        // 2. No-op -> None
        var r2 = await ControllerUtil.CreateOrUpdateAsync(client, child, () =>
        {
            child.Data = new Dictionary<string, string> { ["k"] = "v1" };
        });
        Assert.Equal(OperationResult.None, r2);

        // 3. Mutate -> Updated
        var r3 = await ControllerUtil.CreateOrUpdateAsync(client, child, () =>
        {
            child.Data["k"] = "v2";
        });
        Assert.Equal(OperationResult.Updated, r3);

        // 4. CreateOrPatchAsync -> Updated then None
        var r4 = await ControllerUtil.CreateOrPatchAsync(client, child, () =>
        {
            child.Data["k"] = "v3";
        });
        Assert.Equal(OperationResult.Updated, r4);

        var r5 = await ControllerUtil.CreateOrPatchAsync(client, child, () => { });
        Assert.Equal(OperationResult.None, r5);

        Assert.True(ControllerUtil.RemoveOwnerReference(owner, child));
        Assert.Empty(child.Metadata.OwnerReferences);
    }

    [Fact]
    public async Task CreateOrPatch_SplitsMainAndStatusChangesAndHandlesRemoval()
    {
        var client = new InMemoryFakeClient(TestSchemeFactory.Create());
        var widget = new WidgetV1 { Metadata = new() { Name = "a", NamespaceProperty = "prod" } };
        await client.CreateAsync(widget);
        var events = new List<FakeClientWatchEvent>();
        client.OnEvent += events.Add;
        var result = await ControllerUtil.CreateOrPatchAsync(client, widget, () =>
        {
            widget.Spec.Replicas = 4;
            widget.Status = new() { Phase = "Ready" };
        });
        Assert.Equal(OperationResult.UpdatedStatus, result);
        Assert.Equal(2, events.Count);
        Assert.Null(events[0].NewObjectJson["status"]);
        Assert.Equal("Ready", widget.Status!.Phase);
        Assert.Equal(4, widget.Spec.Replicas);
        Assert.Equal(OperationResult.UpdatedStatusOnly,
            await ControllerUtil.CreateOrPatchAsync(client, widget, () => widget.Status = null));
        Assert.Null(widget.Status);
        Assert.Equal(OperationResult.None, await ControllerUtil.CreateOrPatchAsync(client, widget, () => { }));
        Assert.Equal(3, events.Count);
    }

    [Fact]
    public async Task FakeServer_EnforcesIdentityStatusVersionAndFinalizers()
    {
        var seeded = new V1ConfigMap { Metadata = new() { Name = "seed", NamespaceProperty = "ns", ResourceVersion = "99999" } };
        var client = InMemoryFakeClient.Builder().WithObjects(seeded).Build();
        var pod = new V1Pod
        {
            Metadata = new() { Name = "pod", NamespaceProperty = "ns", Uid = "forged", Finalizers = ["keep"] },
            Status = new() { Phase = "Running" }
        };
        Assert.Throws<InvalidOperationException>(() => new MergeFromPatch(pod, optimisticLock: true).Data(pod));
        await client.CreateAsync(pod);
        Assert.NotEqual("forged", pod.Metadata.Uid);
        Assert.True(long.Parse(pod.Metadata.ResourceVersion) > 99999);
        Assert.Null(pod.Status);
        var patch = new RawPatch(PatchType.MergePatch, "{}");
        Assert.True(KubeErrorHelper.IsNotFound(await Assert.ThrowsAsync<KubeApiException>(() => client.Status().UpdateAsync(seeded))));
        Assert.True(KubeErrorHelper.IsNotFound(await Assert.ThrowsAsync<KubeApiException>(() => client.Status().PatchAsync(seeded, patch))));
        foreach (var payload in new[] { """{"metadata":{"name":"other"}}""", """{"metadata":{"namespace":null}}""" })
            await Assert.ThrowsAsync<KubeApiException>(() => client.PatchAsync(pod, new RawPatch(PatchType.MergePatch, payload)));

        await client.DeleteAsync(pod);
        pod.Metadata.Finalizers.Add("too-late");
        await Assert.ThrowsAsync<KubeApiException>(() => client.UpdateAsync(pod));
        await Assert.ThrowsAsync<KubeApiException>(() => client.PatchAsync(pod, new RawPatch(PatchType.MergePatch,
            """{"metadata":{"finalizers":["keep","late"]}}""")));
        var applied = new V1Pod { Metadata = new() { Name = "apply", NamespaceProperty = "ns" }, Status = new() { Phase = "Running" } };
        await client.PatchAsync(applied, new ApplyPatch(), new PatchOptions { FieldManager = "apply-mgr" });
        Assert.Equal("Pod", applied.Kind);
        Assert.Null(applied.Status.Phase);
    }

    [Fact]
    public async Task FakeSubresources_ProjectScaleAndHonorEvictionDryRun()
    {
        var client = new InMemoryFakeClient();
        var dep = new V1Deployment { Metadata = new() { Name = "app", NamespaceProperty = "ns" }, Spec = new() { Replicas = 4 } };
        await client.CreateAsync(dep);
        var scale = client.SubResource("scale");
        var value = await scale.GetAsync<V1Deployment, V1Scale>(dep);
        Assert.Equal(4, value.Spec.Replicas);
        value.Spec.Replicas = 9;
        await scale.UpdateAsync(dep, value);
        Assert.Equal(9, Assert.Single(await client.ListAsync<V1Deployment>()).Spec.Replicas);
        await scale.PatchAsync(dep, value, new RawPatch(PatchType.MergePatch, """{"spec":{"replicas":2}}"""));
        Assert.Equal(2, value.Spec.Replicas);
        var pod = new V1Pod { Metadata = new() { Name = "pod", NamespaceProperty = "ns" } };
        await client.CreateAsync(pod);
        await client.SubResource("eviction").CreateAsync(pod, new V1Eviction(), new() { DryRun = ["All"] });
        Assert.Single(await client.ListAsync<V1Pod>());
        await client.SubResource("eviction").CreateAsync(pod, new V1Eviction());
        Assert.Empty(await client.ListAsync<V1Pod>());
    }

    [Fact]
    public async Task FakeCollectionDelete_PublishesAfterWholeSelectionAndHonorsDryRun()
    {
        var client = new InMemoryFakeClient();
        foreach (var name in new[] { "first", "second" })
            await client.CreateAsync(new V1ConfigMap { Metadata = new() { NamespaceProperty = "ns", Name = name } });
        await client.DeleteAllOfAsync<V1ConfigMap>(new() { Namespace = "ns", DryRun = ["All"] });
        Assert.Equal(2, (await client.ListAsync<V1ConfigMap>()).Count);
        var snapshots = new List<Task<IReadOnlyList<V1ConfigMap>>>();
        client.OnEvent += _ => snapshots.Add(client.ListAsync<V1ConfigMap>());
        await client.DeleteAllOfAsync<V1ConfigMap>(new() { Namespace = "ns" });
        Assert.Equal(2, snapshots.Count);
        foreach (var snapshot in snapshots) Assert.Empty(await snapshot);
    }

    [Fact]
    public async Task ControllerUtil_SupportsUnstructuredAndInformerCacheRejectsReadsBeforeStart()
    {
        var client = new InMemoryFakeClient();
        var obj = new KubeMachinery.Schema.UnstructuredObject
        {
            ApiVersion = "v1",
            Kind = "ConfigMap",
            Metadata = new V1ObjectMeta { Name = "cm-u", NamespaceProperty = "ns" }
        };

        var created = await ControllerUtil.CreateOrUpdateAsync(client, obj, () =>
        {
            obj.SetNestedValue("v1", "data", "k");
        });
        Assert.Equal(OperationResult.Created, created);

        var patched = await ControllerUtil.CreateOrPatchAsync(client, obj, () =>
        {
            obj.SetNestedValue("v2", "data", "k");
        });
        Assert.Equal(OperationResult.Updated, patched);

        var fetched = await client.GetAsync(new KubeMachinery.Schema.NamespacedName("ns", "cm-u"),
            new KubeMachinery.Schema.UnstructuredObject { ApiVersion = "v1", Kind = "ConfigMap" });
        Assert.Equal("v2", fetched.GetNestedString("data", "k"));

        using var http = new HttpClient();
        using var unstartedCache = new Cache.InformerCache(http, new Uri("http://127.0.0.1:1"));
        await Assert.ThrowsAsync<Cache.CacheNotStartedException>(() =>
            unstartedCache.GetAsync<V1ConfigMap>(new KubeMachinery.Schema.NamespacedName("ns", "cm-u")));
        await Assert.ThrowsAsync<Cache.CacheNotStartedException>(() =>
            unstartedCache.ListAsync<V1ConfigMap>());

        // Unregistered CRD GVK via UnstructuredObject splits /status into a separate status subresource PATCH
        var patchedPaths = new List<string>();
        using var mockHttp = new HttpClient(new UnregisteredCrdHandler(patchedPaths));
        using var apiClient = new KubernetesApiClient(mockHttp, new Uri("http://localhost"), KubeMachinery.Schema.Scheme.CreateDefault());
        var unregisteredCrd = new KubeMachinery.Schema.UnstructuredObject
        {
            ApiVersion = "custom.example.io/v1",
            Kind = "DynamicWidget",
            Metadata = new V1ObjectMeta { Name = "dw-1", NamespaceProperty = "ns" }
        };
        var crdRes = await ControllerUtil.CreateOrPatchAsync(apiClient, unregisteredCrd, () =>
        {
            unregisteredCrd.SetNestedValue(3, "spec", "replicas");
            unregisteredCrd.SetNestedValue("Ready", "status", "phase");
        });
        Assert.Equal(OperationResult.UpdatedStatus, crdRes);
        Assert.Equal(
            [
                "/apis/custom.example.io/v1/namespaces/ns/dynamicwidgets/dw-1",
                "/apis/custom.example.io/v1/namespaces/ns/dynamicwidgets/dw-1/status"
            ],
            patchedPaths);
    }

    private sealed class UnregisteredCrdHandler(List<string> patchedPaths) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                var json = path switch
                {
                    "/apis" => """
                        {"kind":"APIGroupList","groups":[{"name":"custom.example.io",
                          "versions":[{"groupVersion":"custom.example.io/v1","version":"v1"}]}]}
                        """,
                    "/apis/custom.example.io/v1" => """
                        {"kind":"APIResourceList","groupVersion":"custom.example.io/v1","resources":[
                          {"name":"dynamicwidgets","kind":"DynamicWidget","namespaced":true},
                          {"name":"dynamicwidgets/status","kind":"DynamicWidget","namespaced":true}]}
                        """,
                    "/apis/custom.example.io/v1/namespaces/ns/dynamicwidgets/dw-1" =>
                        """{"apiVersion":"custom.example.io/v1","kind":"DynamicWidget","metadata":{"name":"dw-1","namespace":"ns","resourceVersion":"1"},"spec":{"replicas":1}}""",
                    _ => throw new InvalidOperationException($"Unexpected GET {path}")
                };
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                };
            }

            patchedPaths.Add(path);
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            if (!path.EndsWith("/status", StringComparison.Ordinal))
            {
                Assert.DoesNotContain("\"status\"", body, StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains("\"phase\":\"Ready\"", body, StringComparison.Ordinal);
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"apiVersion":"custom.example.io/v1","kind":"DynamicWidget","metadata":{"name":"dw-1","namespace":"ns","resourceVersion":"2"},"spec":{"replicas":3},"status":{"phase":"Ready"}}""",
                    System.Text.Encoding.UTF8,
                    "application/json")
            };
        }
    }
}
