using System.Net;
using ControllerRuntime.Client;
using ControllerRuntime.EnvTest;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed partial class ProductionHardeningTests
{
    [EnvTestFact]
    public async Task EnvTest_ScalePreconditionsAndEvictionReservations()
    {
        // EnvTest has no controller manager to provision service accounts or compute PDB status.
        var manifest = Path.GetTempFileName();
        await using var environment = new EnvTestEnvironment(new()
        {
            CrdDirectoryPaths = [manifest],
            ApiServerExtraArgs = new Dictionary<string, string> { ["disable-admission-plugins"] = "ServiceAccount" }
        });
        k8s.KubernetesClientConfiguration config;
        try
        {
            await File.WriteAllTextAsync(manifest, FakeSubresourceTests.WidgetCrd);
            config = await environment.StartAsync();
        }
        finally { File.Delete(manifest); }
        using var transport = new KubeHttpTransport(config,
            options: new() { DisableProtobuf = true, MaxThrottleRetries = 0 });
        using var client = new KubernetesApiClient(transport);
        await VerifyCustomScaleAsync(client);
        var labels = new Dictionary<string, string> { ["app"] = "web" };
        var deployment = new V1Deployment
        {
            Metadata = new() { Name = "web", NamespaceProperty = "default" },
            Spec = new()
            {
                Replicas = 1, Selector = new() { MatchLabels = labels },
                Template = new()
                {
                    Metadata = new() { Labels = labels },
                    Spec = new() { Containers = [new() { Name = "web", Image = "example.invalid/web:1" }] }
                }
            }
        };
        await client.CreateAsync(deployment);
        var scale = client.SubResource("scale");
        var stale = await scale.GetAsync<V1Deployment, V1Scale>(deployment);
        await scale.UpdateAsync(deployment, new V1Scale { Spec = new() { Replicas = 2 } });
        var current = await client.GetAsync<V1Deployment>(new("default", "web"));
        stale.Spec.Replicas = 3;
        var conflict = await Assert.ThrowsAsync<KubeApiException>(() => scale.UpdateAsync(current, stale));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        var fresh = await scale.GetAsync<V1Deployment, V1Scale>(current);
        fresh.Spec.Replicas = 4;
        await scale.UpdateAsync(deployment, fresh);
        Assert.Equal(4, (await client.GetAsync<V1Deployment>(new("default", "web"))).Spec.Replicas);

        var pod = new V1Pod
        {
            Metadata = new() { Name = "web", NamespaceProperty = "default", Labels = labels },
            Spec = new() { NodeName = "test-node", Containers = deployment.Spec.Template.Spec.Containers }
        };
        await client.CreateAsync(pod);
        pod.Status = new() { Phase = "Running", Conditions = [new() { Type = "Ready", Status = "True" }] };
        await client.Status().UpdateAsync(pod);
        var budget = new V1PodDisruptionBudget
        {
            Metadata = new() { Name = "web", NamespaceProperty = "default" },
            Spec = new() { MinAvailable = 0, Selector = new() { MatchLabels = labels } }
        };
        await client.CreateAsync(budget);
        budget.Status = new() { ObservedGeneration = budget.Metadata.Generation, ExpectedPods = 1, CurrentHealthy = 1 };
        await client.Status().UpdateAsync(budget);
        var eviction = client.SubResource("eviction");
        var denied = await Assert.ThrowsAsync<KubeApiException>(() => eviction.CreateAsync(pod, new V1Eviction()));
        Assert.Equal(HttpStatusCode.TooManyRequests, denied.StatusCode);
        budget.Status.DisruptionsAllowed = 1;
        await client.Status().UpdateAsync(budget);
        var precondition = new V1Eviction { DeleteOptions = new() { Preconditions = new() { Uid = "stale" } } };
        var failed = await Assert.ThrowsAsync<KubeApiException>(() => eviction.CreateAsync(pod, precondition));
        Assert.Equal(HttpStatusCode.Conflict, failed.StatusCode);
        var reserved = await client.GetAsync<V1PodDisruptionBudget>(new("default", "web"));
        Assert.Equal(0, reserved.Status.DisruptionsAllowed);
        Assert.Contains("web", reserved.Status.DisruptedPods.Keys);
    }

    private static async Task VerifyCustomScaleAsync(KubernetesApiClient client)
    {
        var widget = UnstructuredObject.FromJson("""
            {"apiVersion":"example.org/v1","kind":"Widget","metadata":{"name":"w","namespace":"default"},
             "spec":{"pool":{"size":4},"image":"web"},"status":{"ready":3,"selector":"app=web"}}
            """);
        await client.CreateAsync(widget);
        var scale = client.SubResource("scale");
        var stale = await scale.GetAsync<UnstructuredObject, V1Scale>(widget);
        Assert.Equal(4, stale.Spec.Replicas);
        Assert.Equal(3, stale.Status.Replicas);
        Assert.Equal("app=web", stale.Status.Selector);

        // A separate Scale body works even without CLR scale attributes.
        await scale.UpdateAsync(widget, new V1Scale { Spec = new() { Replicas = 6 } });
        var current = await client.GetAsync(new("default", "w"), widget);
        Assert.Equal(6, current.GetNestedInt64("spec", "pool", "size"));
        Assert.Equal("web", current.GetNestedString("spec", "image"));
        Assert.Null(current.GetNestedNode("spec", "replicas"));
        var conflict = await Assert.ThrowsAsync<KubeApiException>(() => scale.UpdateAsync(current, stale));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        stale.Metadata.ResourceVersion = null;
        stale.Metadata.Uid = Guid.NewGuid().ToString();
        var replaced = await Assert.ThrowsAsync<KubeApiException>(() => scale.UpdateAsync(current, stale));
        Assert.Equal(HttpStatusCode.Conflict, replaced.StatusCode);
    }
}
