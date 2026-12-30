using System.Text.Json.Nodes;
using KubeMachinery.Apply;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using Xunit;

namespace KubeMachinery.Tests;

public sealed class ApplyConfigurationTests
{
    [Fact]
    public void ObjectMetaApplyConfiguration_PreservesExplicitZeroAndEmpty_OmitsUnsetAndBlocklisted()
    {
        var ts = new DateTime(2026, 12, 28, 8, 0, 0, DateTimeKind.Utc);
        var meta = ObjectMetaApplyConfiguration.Create()
            .WithName("demo")
            .WithNamespace("default")
            .WithGeneration(0)
            .WithDeletionGracePeriodSeconds(0)
            .WithCreationTimestamp(ts)
            .WithLabels(new Dictionary<string, string> { ["app"] = "demo" })
            .WithLabels(new Dictionary<string, string> { ["app"] = "updated", ["tier"] = "backend" })
            .WithAnnotations(new Dictionary<string, string>()) // empty call leaves Annotations unset (null)
            .WithFinalizers("a.example.io/one")
            .WithFinalizers("b.example.io/two")
            .WithOwnerReferences(
                OwnerReferenceApplyConfiguration.Create()
                    .WithApiVersion("apps/v1")
                    .WithKind("Deployment")
                    .WithName("owner")
                    .WithUid("uid-1")
                    .WithController(false)
                    .WithBlockOwnerDeletion(false));

        var json = JsonNode.Parse(KubeJsonSerializer.Serialize(meta))!.AsObject();

        Assert.Equal("demo", json["name"]!.GetValue<string>());
        Assert.Equal("default", json["namespace"]!.GetValue<string>());
        Assert.Equal(0L, json["generation"]!.GetValue<long>());
        Assert.Equal(0L, json["deletionGracePeriodSeconds"]!.GetValue<long>());
        Assert.Equal("2026-12-28T08:00:00Z", json["creationTimestamp"]!.GetValue<string>());
        Assert.False(json.ContainsKey("generateName"));
        Assert.False(json.ContainsKey("uid"));
        Assert.False(json.ContainsKey("resourceVersion"));
        Assert.False(json.ContainsKey("deletionTimestamp"));
        Assert.False(json.ContainsKey("annotations"));
        Assert.False(json.ContainsKey("managedFields"));
        Assert.False(json.ContainsKey("selfLink"));

        Assert.Equal("updated", json["labels"]!["app"]!.GetValue<string>());
        Assert.Equal("backend", json["labels"]!["tier"]!.GetValue<string>());
        Assert.Equal(["a.example.io/one", "b.example.io/two"], json["finalizers"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());

        var owner = Assert.Single(json["ownerReferences"]!.AsArray())!.AsObject();
        Assert.False(owner["controller"]!.GetValue<bool>());
        Assert.False(owner["blockOwnerDeletion"]!.GetValue<bool>());

        // Round-trip deserialization via AOT context
        var roundTrip = KubeJsonSerializer.Deserialize<ObjectMetaApplyConfiguration>(json.ToJsonString());
        Assert.NotNull(roundTrip);
        Assert.Equal("demo", roundTrip.GetName());
        Assert.Equal("default", roundTrip.GetNamespace());
        Assert.Equal(0L, roundTrip.Generation);
        Assert.False(roundTrip.OwnerReferences![0].Controller);
    }

    [Fact]
    public void ConditionAndLabelSelectorApplyConfigurations_PreserveSparseIntent()
    {
        var ts = new DateTime(2026, 12, 28, 8, 30, 0, DateTimeKind.Utc);
        var condition = ConditionApplyConfiguration.Create()
            .WithType("Available")
            .WithStatus("True")
            .WithObservedGeneration(0)
            .WithReason("Reconciled")
            .WithMessage("")
            .WithLastTransitionTime(ts);

        var condJson = JsonNode.Parse(KubeJsonSerializer.Serialize(condition))!.AsObject();
        Assert.Equal("Available", condJson["type"]!.GetValue<string>());
        Assert.Equal("True", condJson["status"]!.GetValue<string>());
        Assert.Equal(0L, condJson["observedGeneration"]!.GetValue<long>());
        Assert.Equal("", condJson["message"]!.GetValue<string>());
        Assert.Equal("2026-12-28T08:30:00Z", condJson["lastTransitionTime"]!.GetValue<string>());

        var sparseCondition = ConditionApplyConfiguration.Create().WithType("Progressing");
        var sparseJson = JsonNode.Parse(KubeJsonSerializer.Serialize(sparseCondition))!.AsObject();
        Assert.Single(sparseJson);
        Assert.Equal("Progressing", sparseJson["type"]!.GetValue<string>());

        var selector = LabelSelectorApplyConfiguration.Create()
            .WithMatchLabels(new Dictionary<string, string> { ["app"] = "web" })
            .WithMatchExpressions(LabelSelectorRequirementApplyConfiguration.Create()
                .WithKey("env")
                .WithOperator("In")
                .WithValues("prod", "staging"));

        var selJson = JsonNode.Parse(KubeJsonSerializer.Serialize(selector))!.AsObject();
        Assert.Equal("web", selJson["matchLabels"]!["app"]!.GetValue<string>());
        var req = Assert.Single(selJson["matchExpressions"]!.AsArray())!.AsObject();
        Assert.Equal("env", req["key"]!.GetValue<string>());
        Assert.Equal("In", req["operator"]!.GetValue<string>());
        Assert.Equal(["prod", "staging"], req["values"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
    }

    [Fact]
    public void ExplicitEmptyMapAndList_SerializeEmptyContainers_WhileNullOmits()
    {
        var meta = ObjectMetaApplyConfiguration.Create();
        meta.Labels = new Dictionary<string, string>();
        meta.Finalizers = [];

        var json = JsonNode.Parse(KubeJsonSerializer.Serialize(meta))!.AsObject();
        Assert.True(json.ContainsKey("labels"));
        Assert.Empty(json["labels"]!.AsObject());
        Assert.True(json.ContainsKey("finalizers"));
        Assert.Empty(json["finalizers"]!.AsArray());
        Assert.False(json.ContainsKey("annotations"));
    }

    [Fact]
    public void NullElementsInApplyConfigurationLists_ThrowArgumentNullException()
    {
        var meta = ObjectMetaApplyConfiguration.Create();
        Assert.Throws<ArgumentNullException>(() => meta.WithOwnerReferences([null!]));
        Assert.Throws<ArgumentNullException>(() => meta.WithFinalizers([null!]));

        var selector = LabelSelectorApplyConfiguration.Create();
        Assert.Throws<ArgumentNullException>(() => selector.WithMatchExpressions([null!]));
    }

    [Fact]
    public void PureGetters_DoNotMutateObject()
    {
        var meta = ObjectMetaApplyConfiguration.Create();
        Assert.Null(meta.GetName());
        Assert.Null(meta.GetNamespace());
        Assert.Equal("{}", KubeJsonSerializer.Serialize(meta));

        var typeMeta = TypeMetaApplyConfiguration.Create();
        Assert.Null(typeMeta.GetApiVersion());
        Assert.Null(typeMeta.GetKind());
        Assert.Equal("{}", KubeJsonSerializer.Serialize(typeMeta));
    }

    [Fact]
    public void ApplyConfigurationFromUnstructured_ExposesIdentityAndSparseContent()
    {
        var u = UnstructuredObject.FromJson("""
            {"apiVersion":"apps.example.io/v1","kind":"Application","metadata":{"name":"demo","namespace":"ns"},"spec":{"replicas":0}}
            """);
        var ac = ApplyConfiguration.FromUnstructured(u);

        Assert.Equal("apps.example.io/v1", ac.ApiVersion);
        Assert.Equal("Application", ac.Kind);
        Assert.Equal("demo", ac.Name);
        Assert.Equal("ns", ac.Namespace);
        Assert.Same(u, ac.Unstructured);
    }
}
