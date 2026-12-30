using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using ControllerRuntime.Client;
using k8s.Models;
using KubeMachinery.Apply.Builtins.Apps.V1;
using KubeMachinery.Apply.Builtins.Autoscaling.V1;
using KubeMachinery.Apply.Builtins.Core.V1;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed class BuiltinApplyClientTests
{
    [Fact]
    public async Task FieldOwnershipConflictTransferAndPruningHydrateTheCaller()
    {
        IKubeClient client = InMemoryFakeClient.Builder().WithScheme(Scheme.CreateDefault()).Build();
        var cfg = ConfigMapApplyConfiguration.Create("cfg", "ns")
            .WithData(new Dictionary<string, string> { ["key"] = "one" });
        await client.ApplyAsync(cfg, new ApplyOptions { FieldManager = "app" });
        Assert.NotNull(cfg.Metadata?.Uid);
        Assert.NotNull(cfg.Metadata.ResourceVersion);

        var patch = ConfigMapApplyConfiguration.Create("cfg", "ns")
            .WithData(new Dictionary<string, string> { ["key"] = "two" });
        var error = await Assert.ThrowsAsync<KubeApiException>(() =>
            client.ApplyAsync(patch, new ApplyOptions { FieldManager = "ops" }));
        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
        Assert.Null(patch.Metadata?.Uid);

        await client.ApplyAsync(patch, new ApplyOptions { FieldManager = "ops", Force = true });
        Assert.Equal(cfg.Metadata.Uid, patch.Metadata?.Uid);
        Assert.Equal("two", patch.Data?["key"]);

        var prune = ConfigMapApplyConfiguration.Create("cfg", "ns");
        await client.ApplyAsync(prune, new ApplyOptions { FieldManager = "ops" });
        Assert.False(prune.Data?.ContainsKey("key") ?? false);
    }

    [Fact]
    public async Task DeploymentStatusAndScaleUseTheParentResource()
    {
        IKubeClient client = InMemoryFakeClient.Builder().WithScheme(Scheme.CreateDefault()).Build();
        var deployment = DeploymentApplyConfiguration.Create("web", "ns")
            .WithSpec(DeploymentSpecApplyConfiguration.Create().WithReplicas(1).WithPaused(false));
        await client.ApplyAsync(deployment, new ApplyOptions { FieldManager = "app" });

        var status = DeploymentApplyConfiguration.Create("web", "ns")
            .WithStatus(DeploymentStatusApplyConfiguration.Create().WithReadyReplicas(0).WithConditions(
                DeploymentConditionApplyConfiguration.Create().WithType("Available").WithStatus("False")));
        await client.Status().ApplyAsync(status, new ApplyOptions { FieldManager = "status" });
        // The Kubernetes wire types omit zero readyReplicas and false paused on read.
        Assert.Null(status.Status?.ReadyReplicas);
        Assert.Equal("Available", Assert.Single(status.Status!.Conditions!).Type);
        Assert.NotNull(status.Spec);
        Assert.Equal(1, status.Spec.Replicas);
        Assert.Null(status.Spec.Paused);

        var scale = ScaleApplyConfiguration.Create().WithSpec(ScaleSpecApplyConfiguration.Create().WithReplicas(4));
        await client.SubResource("scale").ApplyAsync(deployment, scale, new ApplyOptions { FieldManager = "hpa", Force = true });
        var live = await client.GetAsync<V1Deployment>(new NamespacedName("ns", "web"));
        Assert.Equal(4, live.Spec.Replicas);
    }

    [Fact]
    public async Task HttpApplySendsSparsePatchAndReplacesFieldsFromResponse()
    {
        using var http = new HttpClient(new DeploymentHandler());
        using var api = new KubernetesApiClient(http, new Uri("https://kube.local"), Scheme.CreateDefault());
        IKubeClient client = api;
        var deployment = DeploymentApplyConfiguration.Create("web", "ns")
            .WithSpec(DeploymentSpecApplyConfiguration.Create().WithReplicas(0).WithPaused(false))
            .WithStatus(DeploymentStatusApplyConfiguration.Create().WithReadyReplicas(1));
        await client.ApplyAsync(deployment, new ApplyOptions { FieldManager = "app", Force = true });
        Assert.Equal("42", deployment.Metadata?.ResourceVersion);
        Assert.Equal(0, deployment.Spec?.Replicas);
        Assert.Null(deployment.Status);
        Assert.Equal("nginx", Assert.Single(deployment.Spec!.Template!.Spec!.Containers!).Image);
    }

    private sealed class DeploymentHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Patch, request.Method);
            Assert.Equal("/apis/apps/v1/namespaces/ns/deployments/web?fieldManager=app&force=true", request.RequestUri!.PathAndQuery);
            Assert.Equal("application/apply-patch+yaml", request.Content!.Headers.ContentType?.MediaType);
            var payload = JsonNode.Parse(await request.Content.ReadAsStringAsync(token));
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"replicas":0,"paused":false}"""), payload!["spec"]));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"web","namespace":"ns","resourceVersion":"42",
                    "managedFields":[{"manager":"app"}]},"spec":{"replicas":0,"template":{"spec":{"containers":[{"name":"main","image":"nginx"}]}}}}
                    """, Encoding.UTF8, "application/json")
            };
        }
    }
}
