using System.Net;
using ControllerRuntime.Client;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed class FakeSubresourceTests
{
    private static UnstructuredObject Widget() => UnstructuredObject.FromJson("""
        {"apiVersion":"example.org/v1","kind":"Widget","metadata":{"namespace":"ns","name":"w"},
         "spec":{"pool":{"size":4},"image":"web"},"status":{"ready":3,"selector":"app=web"}}
        """);

    internal const string WidgetCrd = """
        apiVersion: apiextensions.k8s.io/v1
        kind: CustomResourceDefinition
        metadata:
          name: widgets.example.org
        spec:
          group: example.org
          scope: Namespaced
          names: {kind: Widget, plural: widgets}
          versions:
          - name: v1
            served: true
            storage: true
            schema:
              openAPIV3Schema:
                type: object
                x-kubernetes-preserve-unknown-fields: true
            subresources:
              scale:
                specReplicasPath: .spec.pool.size
                statusReplicasPath: .status.ready
                labelSelectorPath: .status.selector
        """;

    [Theory]
    [InlineData("yaml")]
    [InlineData("object")]
    [InlineData("installed")]
    [InlineData("explicit")]
    public async Task CommentOnlyScaleUsesGeneratedCrdOrExplicitPaths(string source)
    {
        var widget = Widget();
        var builder = InMemoryFakeClient.Builder().WithObjects(widget);
        var crd = Assert.Single(UnstructuredObject.FromYamlDocuments(WidgetCrd)).ToObject<V1CustomResourceDefinition>();
        switch (source)
        {
            case "yaml": builder.WithCrdYaml(WidgetCrd); break;
            case "object": builder.WithCrdSchemas(crd); break;
            case "explicit":
                builder.WithScaleSubresource(widget.GroupVersionKind, ".spec.pool.size", ".status.ready", ".status.selector");
                break;
        }

        var client = builder.Build();
        if (source == "installed") await client.CreateAsync(crd);
        var scale = client.SubResource("scale");
        var body = await scale.GetAsync<UnstructuredObject, V1Scale>(widget);
        Assert.Equal(4, body.Spec.Replicas);
        Assert.Equal(3, body.Status.Replicas);
        Assert.Equal("app=web", body.Status.Selector);
        var patch = new MergeFromPatch(widget, optimisticLock: true);
        widget.SetNestedValue(6, "spec", "pool", "size");
        await scale.PatchAsync(widget, patch);
        var stored = Assert.Single(await client.ListAsync(widget.GroupVersionKind));
        Assert.Equal(6, stored.GetNestedInt64("spec", "pool", "size"));
        Assert.Null(stored.GetNestedNode("spec", "replicas"));
        Assert.Equal("web", stored.GetNestedString("spec", "image"));
        var stale = await Assert.ThrowsAsync<KubeApiException>(() => scale.UpdateAsync(widget, body));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        if (source == "installed")
        {
            await client.DeleteAsync(crd);
            var error = await Assert.ThrowsAsync<KubeApiException>(() => scale.GetAsync(widget));
            Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
        }
    }

    [Fact]
    public async Task TypedScaleUsesCrdPathsWithoutRuntimeMarker()
    {
        var widget = new WidgetV1Alpha1
        {
            Metadata = new() { Name = "w", NamespaceProperty = "ns" },
            Spec = new() { Count = 4, ContainerImage = "web" },
            Status = new() { ReadyReplicas = 2 }
        };
        var client = InMemoryFakeClient.Builder().WithScheme(new Scheme().AddKnownType<WidgetV1Alpha1>())
            .WithCrdYaml("""
                apiVersion: apiextensions.k8s.io/v1
                kind: CustomResourceDefinition
                spec:
                  group: apps.example.io
                  names: {kind: Widget}
                  versions:
                  - name: v1alpha1
                    subresources:
                      scale:
                        specReplicasPath: .spec.count
                        statusReplicasPath: .status.readyReplicas
                        labelSelectorPath: null
                """).WithObjects(widget).Build();
        var scale = client.SubResource("scale");
        var body = await scale.GetAsync<WidgetV1Alpha1, V1Scale>(widget);
        Assert.Equal(4, body.Spec.Replicas);
        Assert.Equal(2, body.Status.Replicas);
        Assert.True(string.IsNullOrEmpty(body.Status.Selector));
        widget.Spec.Count = 7;
        widget.Spec.ContainerImage = "local";
        await scale.UpdateAsync(widget);
        var stored = await client.GetAsync<WidgetV1Alpha1>(new("ns", "w"));
        Assert.Equal(7, stored.Spec.Count);
        Assert.Equal("web", stored.Spec.ContainerImage);
    }

    [Fact]
    public async Task TypedScaleUsesClrMarkerUntilCrdSuppliesPaths()
    {
        var gvk = new GroupVersionKind("example.org", "v1", "Widget");
        var widget = new FakeClientValidationTests.ScalableWidget
        {
            Metadata = new() { Name = "w", NamespaceProperty = "ns" },
            Spec = new() { Count = 4 },
            Status = new() { ReadyReplicas = 2, Pods = "app=old", Phase = "app=new" }
        };
        var scheme = new Scheme().AddKnownType<FakeClientValidationTests.ScalableWidget>(gvk);
        var client = InMemoryFakeClient.Builder().WithScheme(scheme).WithObjects(widget).Build();
        var scale = client.SubResource("scale");
        var body = await scale.GetAsync<FakeClientValidationTests.ScalableWidget, V1Scale>(widget);
        Assert.Equal(4, body.Spec.Replicas);
        Assert.Equal(2, body.Status.Replicas);
        Assert.Equal("app=old", body.Status.Selector);

        var crd = WidgetCrd.Replace(".spec.pool.size", ".spec.count")
            .Replace(".status.ready", ".status.readyReplicas").Replace(".status.selector", ".status.phase");
        var configured = InMemoryFakeClient.Builder().WithScheme(scheme).WithCrdYaml(crd).WithObjects(widget).Build();
        body = await configured.SubResource("scale").GetAsync<FakeClientValidationTests.ScalableWidget, V1Scale>(widget);
        Assert.Equal("app=new", body.Status.Selector);
    }

    [Fact]
    public async Task ScaleOnlyCrdPreservesClrSetMerging()
    {
        var client = InMemoryFakeClient.Builder().WithScheme(new Scheme().AddKnownType<FakeApplyTests.ListWidget>())
            .WithCrdYaml("""
                apiVersion: apiextensions.k8s.io/v1
                kind: CustomResourceDefinition
                spec:
                  group: example.io
                  names: {kind: ListWidget}
                  versions:
                  - name: v1
                    subresources:
                      scale: {specReplicasPath: .spec.size, statusReplicasPath: .status.ready}
                """).Build();
        var obj = new FakeApplyTests.ListWidget { Metadata = new() { Name = "w", NamespaceProperty = "ns" } };
        await client.PatchAsync(obj, new ApplyPatch("""{"spec":{"tags":["one"]}}""") { FieldManager = "a" });
        await client.PatchAsync(obj, new ApplyPatch("""{"spec":{"tags":["two"]}}""") { FieldManager = "b" });
        Assert.Equal(["one", "two"], obj.Spec.Tags);
    }

    [Fact]
    public async Task ScalePathsUseLiteralObjectKeysAndExplicitPathsOverrideCrd()
    {
        var widget = Widget();
        widget.SetNestedValue(9, "spec", "pool size[*]");
        var client = InMemoryFakeClient.Builder().WithCrdYaml(WidgetCrd)
            .WithScaleSubresource(widget.GroupVersionKind, ".spec.pool size[*]", ".status.ready")
            .WithObjects(widget).Build();
        var body = await client.SubResource("scale").GetAsync<UnstructuredObject, V1Scale>(widget);
        Assert.Equal(9, body.Spec.Replicas);
    }

    [Fact]
    public async Task NullDesiredReplicasCannotBeReadAsOne()
    {
        var widget = Widget();
        widget.SetNestedValue(null, "spec", "pool", "size");
        var client = InMemoryFakeClient.Builder().WithCrdYaml(WidgetCrd).WithObjects(widget).Build();
        var error = await Assert.ThrowsAsync<KubeApiException>(() => client.SubResource("scale").GetAsync(widget));
        Assert.Equal(HttpStatusCode.InternalServerError, error.StatusCode);
    }

    [Fact]
    public async Task ScaleRegistrationIsScopedAndRequiresSpecReplicasOnRead()
    {
        var widget = Widget();
        var gvk = widget.GroupVersionKind;
        var client = InMemoryFakeClient.Builder().WithScaleSubresource(gvk, ".spec.missing", ".status.ready")
            .WithObjects(widget).Build();
        var error = await Assert.ThrowsAsync<KubeApiException>(() => client.SubResource("scale").GetAsync(widget));
        Assert.Equal(HttpStatusCode.InternalServerError, error.StatusCode);
        var other = InMemoryFakeClient.Builder().WithObjects(Widget()).Build();
        var missing = await Assert.ThrowsAsync<KubeApiException>(() => other.SubResource("scale").GetAsync(widget));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Throws<KubeApiException>(() => InMemoryFakeClient.Builder()
            .WithScaleSubresource(gvk, ".spec.size", ".status.ready", ".metadata.labels"));
    }

    [Fact]
    public async Task AutoscalingV2SeparatesStatusByDefault()
    {
        var hpa = new V2HorizontalPodAutoscaler
        {
            Metadata = new() { Name = "web", NamespaceProperty = "ns" },
            Spec = new() { MaxReplicas = 6 }, Status = new() { DesiredReplicas = 5 }
        };
        var client = new InMemoryFakeClient();
        await client.CreateAsync(hpa);
        Assert.Null(hpa.Status);
        hpa.Status = new() { DesiredReplicas = 3 };
        hpa.Spec.MaxReplicas = 10;
        await client.Status().UpdateAsync(hpa);
        Assert.Equal(6, hpa.Spec.MaxReplicas);
        hpa.Status.DesiredReplicas = 4;
        await client.UpdateAsync(hpa);
        Assert.Equal(3, hpa.Status.DesiredReplicas);
    }

    private static V1Pod Pod(string name = "web") => new()
    {
        Metadata = new() { Name = name, NamespaceProperty = "ns", Labels = new Dictionary<string, string> { ["app"] = "web" } },
        Status = new() { Phase = "Running", Conditions = [new() { Type = "Ready", Status = "True" }] }
    };

    private static V1PodDisruptionBudget Budget(int allowed, string name = "web") => new()
    {
        Metadata = new() { Name = name, NamespaceProperty = "ns" },
        Spec = new() { Selector = new() { MatchExpressions = [new() { Key = "app", OperatorProperty = "In", Values = ["web"] }] } },
        Status = new() { ObservedGeneration = 1, DisruptionsAllowed = allowed, DesiredHealthy = 1, CurrentHealthy = 2 }
    };

    [Fact]
    public async Task EvictionUsesStoredPodAndConsumesOnlyOneReservationIncludingWatchEvents()
    {
        var first = Pod();
        var second = Pod("second");
        var budget = Budget(1);
        var elsewhere = Budget(0);
        elsewhere.Metadata.NamespaceProperty = "other";
        var none = Budget(0, "none");
        none.Spec.Selector = null;
        var client = InMemoryFakeClient.Builder().WithObjects(first, second, budget, elsewhere, none).Build();
        var events = new List<FakeClientWatchEvent>();
        client.OnEvent += events.Add;
        var eviction = client.SubResource("eviction");
        first.Metadata.Labels.Clear();
        first.Status.Phase = "Pending";
        await eviction.CreateAsync(first, new V1Eviction { DeleteOptions = new() { DryRun = ["All"] } });
        await eviction.CreateAsync(first, new V1Eviction(), new() { DryRun = ["All"] });
        Assert.Empty(events);
        await eviction.CreateAsync(first, new V1Eviction());
        var stored = await client.GetAsync<V1PodDisruptionBudget>(new("ns", "web"));
        Assert.Equal(0, stored.Status.DisruptionsAllowed);
        Assert.NotEqual(budget.Metadata.ResourceVersion, stored.Metadata.ResourceVersion);
        Assert.Equal(budget.Metadata.Generation, stored.Metadata.Generation);
        Assert.Contains("web", stored.Status.DisruptedPods.Keys);
        Assert.Equal("InsufficientPods", Assert.Single(stored.Status.Conditions).Reason);
        var error = await Assert.ThrowsAsync<KubeApiException>(() => eviction.CreateAsync(second, new V1Eviction()));
        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.Equal("DisruptionBudget", Assert.Single(error.Status!.Details.Causes).Reason);
        Assert.Equal("second", Assert.Single(await client.ListAsync<V1Pod>()).Metadata.Name);
        Assert.Collection(events,
            e => Assert.Equal((FakeWatchEventType.Modified, "PodDisruptionBudget"), (e.Type, e.Gvk.Kind)),
            e => Assert.Equal((FakeWatchEventType.Deleted, "Pod"), (e.Type, e.Gvk.Kind)));
    }

    [Theory]
    [InlineData("Pending", true, null, 0, true)]
    [InlineData("Failed", true, null, 0, true)]
    [InlineData("Succeeded", true, null, 0, true)]
    [InlineData("Running", false, "AlwaysAllow", 0, true)]
    [InlineData("Running", true, "AlwaysAllow", 0, false)]
    [InlineData("Running", false, null, 1, true)]
    [InlineData("Running", false, "IfHealthyBudget", 0, false)]
    public async Task EvictionBypassesBudgetOnlyForEligiblePods(string phase, bool ready, string? policy, int healthy, bool allowed)
    {
        var pod = Pod();
        pod.Status.Phase = phase;
        if (!ready) pod.Status.Conditions.Clear();
        var budget = Budget(0);
        budget.Spec.UnhealthyPodEvictionPolicy = policy;
        budget.Status.CurrentHealthy = healthy;
        var client = InMemoryFakeClient.Builder().WithObjects(pod, budget).Build();
        Task Evict() => client.SubResource("eviction").CreateAsync(pod, new V1Eviction());
        if (allowed) await Evict();
        else Assert.Equal("TooManyRequests", (await Assert.ThrowsAsync<KubeApiException>(Evict)).Reason);
        Assert.Equal(budget.Metadata.ResourceVersion, Assert.Single(await client.ListAsync<V1PodDisruptionBudget>()).Metadata.ResourceVersion);
    }

    [Theory]
    [InlineData(0, 1, false, HttpStatusCode.TooManyRequests)]
    [InlineData(1, -1, false, HttpStatusCode.Forbidden)]
    [InlineData(1, 1, true, HttpStatusCode.InternalServerError)]
    public async Task DryRunStillChecksBudget(long observed, int allowed, bool overlap, HttpStatusCode expected)
    {
        var pod = Pod();
        var budget = Budget(allowed);
        budget.Status.ObservedGeneration = observed;
        budget.Spec.Selector = new();
        var builder = InMemoryFakeClient.Builder().WithObjects(pod, budget);
        if (overlap) builder.WithObjects(Budget(1, "other"));
        var client = builder.Build();
        var error = await Assert.ThrowsAsync<KubeApiException>(() =>
            client.SubResource("eviction").CreateAsync(pod, new V1Eviction(), new() { DryRun = ["All"] }));
        Assert.Equal(expected, error.StatusCode);
        if (observed == 0) Assert.Equal(10, error.Status!.Details.RetryAfterSeconds);
        Assert.Single(await client.ListAsync<V1Pod>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("IfHealthyBudget")]
    public async Task UnreadyShortcutPrecedesGenerationCheck(string? policy)
    {
        var pod = Pod();
        pod.Status.Conditions.Clear();
        var budget = Budget(0);
        budget.Status.ObservedGeneration = 0;
        budget.Status.CurrentHealthy = budget.Status.DesiredHealthy;
        budget.Spec.UnhealthyPodEvictionPolicy = policy;
        var client = InMemoryFakeClient.Builder().WithObjects(pod, budget).Build();
        await client.SubResource("eviction").CreateAsync(pod, new V1Eviction());
        Assert.Empty(await client.ListAsync<V1Pod>());
        Assert.Equal(budget.Metadata.ResourceVersion,
            Assert.Single(await client.ListAsync<V1PodDisruptionBudget>()).Metadata.ResourceVersion);
    }

    [Fact]
    public async Task FailedBudgetSyncExplainsDenialBeforeHealthCounts()
    {
        var pod = Pod();
        var budget = Budget(0);
        budget.Status.CurrentHealthy = 0;
        budget.Status.Conditions = [new()
        {
            LastTransitionTime = DateTime.UnixEpoch,
            Type = "DisruptionAllowed", Status = "False", Reason = "SyncFailed", Message = "unknown owner"
        }];
        var client = InMemoryFakeClient.Builder().WithObjects(pod, budget).Build();
        var error = await Assert.ThrowsAsync<KubeApiException>(() =>
            client.SubResource("eviction").CreateAsync(pod, new V1Eviction()));
        Assert.Contains("unknown owner", Assert.Single(error.Status!.Details.Causes).Message);
    }

    [Fact]
    public async Task NullOrInvalidSelectorDoesNotMatch()
    {
        var pod = Pod();
        var absent = Budget(0);
        absent.Spec.Selector = null;
        var invalid = Budget(0, "invalid");
        invalid.Spec.Selector.MatchExpressions = [null!];
        var client = InMemoryFakeClient.Builder().WithObjects(pod, absent, invalid).Build();
        await client.SubResource("eviction").CreateAsync(pod, new V1Eviction());
        Assert.Empty(await client.ListAsync<V1Pod>());
    }

    [Theory]
    [InlineData(2000)]
    [InlineData(2001)]
    public async Task PendingDisruptionLimitIsStrictlyGreaterThanTwoThousand(int count)
    {
        var pod = Pod();
        var budget = Budget(1);
        budget.Status.DisruptedPods = Enumerable.Range(0, count)
            .ToDictionary(i => $"pod-{i}", _ => (DateTime?)DateTime.UnixEpoch);
        var client = InMemoryFakeClient.Builder().WithObjects(pod, budget).Build();
        Task Evict() => client.SubResource("eviction").CreateAsync(pod, new V1Eviction(), new() { DryRun = ["All"] });
        if (count == 2000) await Evict();
        else Assert.Equal(HttpStatusCode.Forbidden, (await Assert.ThrowsAsync<KubeApiException>(Evict)).StatusCode);
        Assert.Equal(1, Assert.Single(await client.ListAsync<V1PodDisruptionBudget>()).Status.DisruptionsAllowed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeleteConflictDoesNotRollBackBudgetReservation(bool throwingObserver)
    {
        var pod = Pod();
        var client = InMemoryFakeClient.Builder().WithObjects(pod, Budget(1)).Build();
        var events = new List<FakeClientWatchEvent>();
        client.OnEvent += events.Add;
        if (throwingObserver) client.OnEvent += _ => throw new InvalidOperationException("observer failed");
        var eviction = new V1Eviction { DeleteOptions = new() { Preconditions = new() { Uid = "stale" } } };
        var error = await Assert.ThrowsAsync<KubeApiException>(() => client.SubResource("eviction").CreateAsync(pod, eviction));
        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
        Assert.Equal("PodDisruptionBudget", Assert.Single(events).Gvk.Kind);
        if (throwingObserver) Assert.IsType<InvalidOperationException>(error.Data["OnEvent"]);
        Assert.Single(await client.ListAsync<V1Pod>());
        Assert.Equal(0, Assert.Single(await client.ListAsync<V1PodDisruptionBudget>()).Status.DisruptionsAllowed);
    }
}
