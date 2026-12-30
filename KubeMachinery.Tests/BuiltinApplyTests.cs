using System.Reflection;
using System.Text.Json.Nodes;
using k8s.Models;
using KubeMachinery.Apply;
using KubeMachinery.Apply.Builtins.Apps.V1;
using KubeMachinery.Apply.Builtins.Batch.V1;
using KubeMachinery.Apply.Builtins.Coordination.V1;
using KubeMachinery.Apply.Builtins.Core.V1;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using Xunit;
using AutoscalingV1 = KubeMachinery.Apply.Builtins.Autoscaling.V1;
using AutoscalingV2 = KubeMachinery.Apply.Builtins.Autoscaling.V2;
using EventsV1 = KubeMachinery.Apply.Builtins.Events.V1;

namespace KubeMachinery.Tests;

public sealed class BuiltinApplyTests
{
    [Fact]
    public void PublicFactoriesMatchSchemeIdentityScopeAndJsonContracts()
    {
        var expected = Scheme.CreateDefault().AllEntries
            .Where(e => e.Gvk.Group is not ("authentication.k8s.io" or "authorization.k8s.io" or "apidiscovery.k8s.io")
                && e.Gvk.Kind != "Binding" && e.Gvk != new GroupVersionKind("apps", "v1beta1", "Scale"))
            .ToDictionary(e => (e.Gvk.GroupVersion.ApiVersion, e.Gvk.Kind));

        Assert.Equal(157, expected.Count);
        var nested = 0;
        var scales = 0;
        foreach (var type in typeof(IApplyConfiguration).Assembly.GetExportedTypes().Where(t =>
            t.IsSealed && t.Namespace?.StartsWith("KubeMachinery.Apply.Builtins.", StringComparison.Ordinal) == true))
        {
            var create = type.GetMethod("Create", BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)!;
            var instance = create.Invoke(null, new object[] { "sample", "ns" }[..create.GetParameters().Length]);
            var json = KubeJsonSerializer.Serialize(instance, type);
            Assert.IsType(type, KubeJsonSerializer.Deserialize(json, type));
            if (instance is not IApplyConfiguration root)
            {
                nested++;
                Assert.Equal("{}", json);
                continue;
            }

            if (root.Kind == "DeleteOptions")
            {
                Assert.Equal("meta.k8s.io/v1", root.ApiVersion);
                Assert.Null(root.Name);
                Assert.Null(root.Namespace);
                continue;
            }

            Assert.True(expected.Remove((root.ApiVersion!, root.Kind!), out var entry), type.FullName);
            Assert.Equal(entry.Gvk.Kind + "ApplyConfiguration", type.Name);
            if (entry.Gvk.Kind == "Scale")
            {
                Assert.Null(type.GetMethod("Extract"));
                Assert.Null(root.Name);
                Assert.False(JsonNode.Parse(json)!.AsObject().ContainsKey("metadata"));
                continue;
            }

            foreach (var model in new[] { entry.ClrType, typeof(UnstructuredObject) })
            {
                var method = type.GetMethod("Extract", [model, typeof(string)]);
                Assert.NotNull(method);
                var resource = model == entry.ClrType ? entry.CreateInstance() : new UnstructuredObject();
                var extracted = Assert.IsAssignableFrom<IApplyConfiguration>(method.Invoke(null, [resource, "unused"]));
                Assert.Equal(root.Kind, extracted.Kind);
                Assert.Equal(root.ApiVersion, extracted.ApiVersion);
                Assert.NotNull(type.GetMethod("ExtractFrom", [model, typeof(string), typeof(string)]));
                Assert.Equal(entry.HasStatusSubresource, type.GetMethod("ExtractStatus", [model, typeof(string)]) != null);
                if (type.GetMethod("ExtractScale", [model, typeof(string)]) != null) scales++;
            }
            Assert.Equal("sample", root.Name);
            Assert.Equal(entry.Scope == ResourceScope.Namespaced ? "ns" : null, root.Namespace);
        }
        Assert.Empty(expected);
        Assert.Equal(837, nested);
        Assert.Equal(7 * 2, scales);
    }

    [Fact]
    public void SameKindAcrossGroupsAndVersionsRetainsItsOwnWireFields()
    {
        CheckJson(EventApplyConfiguration.Create("e", "ns").WithMessage("started"), """
            {"apiVersion":"v1","kind":"Event","metadata":{"name":"e","namespace":"ns"},"message":"started"}
            """);
        CheckJson(EventsV1.EventApplyConfiguration.Create("e", "ns").WithNote("started"), """
            {"apiVersion":"events.k8s.io/v1","kind":"Event","metadata":{"name":"e","namespace":"ns"},"note":"started"}
            """);
        CheckJson(AutoscalingV1.HorizontalPodAutoscalerApplyConfiguration.Create("hpa", "ns")
            .WithSpec(AutoscalingV1.HorizontalPodAutoscalerSpecApplyConfiguration.Create().WithTargetCPUUtilizationPercentage(80)), """
            {"apiVersion":"autoscaling/v1","kind":"HorizontalPodAutoscaler","metadata":{"name":"hpa","namespace":"ns"},
             "spec":{"targetCPUUtilizationPercentage":80}}
            """);
        CheckJson(AutoscalingV2.HorizontalPodAutoscalerApplyConfiguration.Create("hpa", "ns")
            .WithSpec(AutoscalingV2.HorizontalPodAutoscalerSpecApplyConfiguration.Create()
                .WithMetrics(AutoscalingV2.MetricSpecApplyConfiguration.Create().WithType("Resource"))), """
            {"apiVersion":"autoscaling/v2","kind":"HorizontalPodAutoscaler","metadata":{"name":"hpa","namespace":"ns"},
             "spec":{"metrics":[{"type":"Resource"}]}}
            """);
    }

    // Reference payloads marshalled with client-go applyconfigurations.
    [Fact]
    public void DeploymentPreservesSparseValuesAndAccumulatesContainers()
    {
        var labels = new Dictionary<string, string> { ["app"] = "web" };
        var container = ContainerApplyConfiguration.Create().WithName("main").WithImage("test")
            .WithArgs("a").WithArgs("b", "c")
            .WithResources(ResourceRequirementsApplyConfiguration.Create()
                .WithRequests(new() { ["memory"] = new ResourceQuantity("1Gi") })
                .WithRequests(new() { ["cpu"] = new ResourceQuantity("125m") }));
        var deployment = DeploymentApplyConfiguration.Create("web", "ns")
            .WithLabels(labels).WithLabels(new Dictionary<string, string> { ["app"] = "frontend", ["tier"] = "www" })
            .WithSpec(DeploymentSpecApplyConfiguration.Create().WithReplicas(2).WithReplicas(0).WithPaused(false)
                .WithSelector(LabelSelectorApplyConfiguration.Create().WithMatchLabels(labels))
                .WithTemplate(PodTemplateSpecApplyConfiguration.Create().WithLabels(labels)
                    .WithSpec(PodSpecApplyConfiguration.Create().WithContainers(container)
                        .WithContainers(ContainerApplyConfiguration.Create().WithName("proxy")))));
        CheckJson(deployment, """
            {"kind":"Deployment","apiVersion":"apps/v1","metadata":{"name":"web","namespace":"ns","labels":{"app":"frontend","tier":"www"}},
             "spec":{"replicas":0,"selector":{"matchLabels":{"app":"web"}},"template":{"metadata":{"labels":{"app":"web"}},
             "spec":{"containers":[{"name":"main","image":"test","args":["a","b","c"],"resources":{"requests":{"cpu":"125m"}}},
             {"name":"proxy"}]}},"paused":false}}
            """);
        Assert.Throws<ArgumentNullException>(() => PodSpecApplyConfiguration.Create().WithContainers([null!]));
    }

    [Fact]
    public void ServiceSupportsBothIntOrStringFormsAndSharedStatusConditions()
    {
        var service = ServiceApplyConfiguration.Create("web", "ns").WithSpec(ServiceSpecApplyConfiguration.Create()
            .WithPorts(ServicePortApplyConfiguration.Create().WithTargetPort("http"),
                ServicePortApplyConfiguration.Create().WithTargetPort(8080)));
        CheckJson(service, """
            {"kind":"Service","apiVersion":"v1","metadata":{"name":"web","namespace":"ns"},"spec":{"ports":[{"targetPort":"http"},{"targetPort":8080}]}}
            """);
        CheckJson(service.WithSpec(null).WithStatus(ServiceStatusApplyConfiguration.Create()
            .WithConditions(ConditionApplyConfiguration.Create().WithType("Available").WithStatus("False"))), """
            {"kind":"Service","apiVersion":"v1","metadata":{"name":"web","namespace":"ns"},"status":{"conditions":[{"type":"Available","status":"False"}]}}
            """);
    }

    [Fact]
    public void MapsMergeWithoutEmittingEmptyCallsAndBytesUseBase64()
    {
        CheckJson(ConfigMapApplyConfiguration.Create("cfg", "ns")
            .WithData(new Dictionary<string, string> { ["k"] = "old", ["v"] = "1" })
            .WithData(new Dictionary<string, string> { ["k"] = "new" })
            .WithBinaryData(new Dictionary<string, byte[]> { ["raw"] = [0, 255] }).WithImmutable(false), """
            {"kind":"ConfigMap","apiVersion":"v1","metadata":{"name":"cfg","namespace":"ns"},"immutable":false,"data":{"k":"new","v":"1"},"binaryData":{"raw":"AP8="}}
            """);
        CheckJson(SecretApplyConfiguration.Create("s", "ns").WithStringData([]).WithFinalizers()
            .WithData(new Dictionary<string, byte[]> { ["token"] = [1, 2, 3] }), """
            {"kind":"Secret","apiVersion":"v1","metadata":{"name":"s","namespace":"ns"},"data":{"token":"AQID"}}
            """);
    }

    [Fact]
    public void ClusterScopeAndPartialLeaseAndJobDoNotAcquireDefaults()
    {
        CheckJson(NamespaceApplyConfiguration.Create("ns"), """
            {"apiVersion":"v1","kind":"Namespace","metadata":{"name":"ns"}}
            """);
        CheckJson(LeaseApplyConfiguration.Create("lock", "ns")
            .WithSpec(LeaseSpecApplyConfiguration.Create().WithHolderIdentity("me").WithLeaseTransitions(0)
                .WithRenewTime(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc))), """
            {"apiVersion":"coordination.k8s.io/v1","kind":"Lease","metadata":{"name":"lock","namespace":"ns"},"spec":{"holderIdentity":"me","leaseTransitions":0,"renewTime":"2026-01-02T03:04:05.000000Z"}}
            """);
        CheckJson(JobApplyConfiguration.Create("run", "ns").WithSpec(JobSpecApplyConfiguration.Create()
            .WithSuspend(false).WithParallelism(0)), """
            {"apiVersion":"batch/v1","kind":"Job","metadata":{"name":"run","namespace":"ns"},"spec":{"parallelism":0,"suspend":false}}
            """);
    }

    private static void CheckJson<T>(T builder, string expected)
    {
        var json = KubeJsonSerializer.Serialize(builder);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(json)), json);
        Assert.Equal(json, KubeJsonSerializer.Serialize(KubeJsonSerializer.Deserialize<T>(json)));
    }
}
