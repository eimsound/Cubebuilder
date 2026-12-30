using System.Text.Json.Nodes;
using ControllerRuntime.Client;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed class FakeManagedFieldsTests
{
    private static V1Deployment Deployment(int? replicas = null) => new()
    {
        Metadata = new() { Name = "web", NamespaceProperty = "ns" },
        Spec = new() { Replicas = replicas }
    };

    private static ApplyPatch Apply(string manager, string json) => new(json) { FieldManager = manager };

    private static async Task Conflict(Func<Task> action) =>
        Assert.Equal("Conflict", (await Assert.ThrowsAsync<KubeApiException>(action)).Reason);

    [Theory]
    [InlineData(true, """{"Spec":{"replicas":2}}""")]
    [InlineData(true, """{"spec":{"Replicas":2}}""")]
    [InlineData(false, """{"Spec":{"replicas":2}}""")]
    [InlineData(false, """{"spec":{"Replicas":2}}""")]
    public async Task WrongCaseReplicasAreIgnoredWhenDecodingApply(bool viaScale, string json)
    {
        var parent = Deployment();
        var client = InMemoryFakeClient.Builder().WithObjects(parent).Build();
        var scale = client.SubResource("scale");
        await scale.PatchAsync(parent, Apply("a", """{"spec":{"replicas":7}}"""));
        var patch = Apply("b", json);
        if (viaScale) await scale.PatchAsync(parent, patch);
        else await client.PatchAsync(parent, patch);
        var stored = await client.GetAsync<V1Deployment>(new("ns", "web"));
        Assert.Equal(viaScale ? 0 : 7, stored.Spec.Replicas);
        Assert.Equal(viaScale ? "b" : "a", Assert.Single(stored.Metadata.ManagedFields, e => e.Operation == "Update").Manager);
        await Conflict(() => client.PatchAsync(parent, Apply("other", """{"spec":{"replicas":2}}""")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitScaleDefaultClaimsAbsentParentField(bool apply)
    {
        var parent = Deployment();
        var client = InMemoryFakeClient.Builder().WithObjects(parent).Build();
        var scale = client.SubResource("scale");
        var body = await scale.GetAsync<V1Deployment, V1Scale>(parent);
        Assert.Equal(1, body.Spec.Replicas);
        if (apply) await scale.PatchAsync(parent, body, new ApplyPatch { FieldManager = "a" });
        else await scale.UpdateAsync(parent, body, new() { FieldManager = "a" });
        await Conflict(() => client.PatchAsync(parent, Apply("b", """{"spec":{"replicas":2}}""")));
        var stored = await client.GetAsync<V1Deployment>(new("ns", "web"));
        Assert.Equal(1, stored.Spec.Replicas);
        var owner = Assert.Single(stored.Metadata.ManagedFields);
        Assert.Equal("a", owner.Manager);
        Assert.Equal("Update", owner.Operation);
        Assert.Null(owner.Subresource);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyExplicitEmptyMainUpdateResetsOwnership(bool viaScale)
    {
        var parent = Deployment();
        var client = InMemoryFakeClient.Builder().WithObjects(parent).Build();
        var scale = client.SubResource("scale");
        var first = Apply("a", """{"spec":{"replicas":7}}""");
        if (viaScale) await scale.PatchAsync(parent, first);
        else await client.PatchAsync(parent, first);
        var stored = await client.GetAsync<V1Deployment>(new("ns", "web"));
        var second = Apply("b", """{"spec":{"replicas":9}}""");
        await client.UpdateAsync(stored);
        await Conflict(() => client.PatchAsync(stored, second));
        stored.Metadata.ManagedFields = null;
        await client.UpdateAsync(stored);
        await Conflict(() => client.PatchAsync(stored, second));
        stored.Metadata.ManagedFields = [];
        await client.Status().UpdateAsync(stored);
        await Conflict(() => client.PatchAsync(stored, second));
        stored.Metadata.ManagedFields = [];
        await client.UpdateAsync(stored);
        Assert.Empty(stored.Metadata.ManagedFields);
        await Conflict(() => client.PatchAsync(stored, second));
        await scale.PatchAsync(stored, second);
        Assert.Equal(9, stored.Spec.Replicas);
    }

    [Fact]
    public async Task EqualApplyCoOwnsEverySuppliedFieldAndOnlyLastOmissionPrunes()
    {
        var parent = Deployment();
        var client = InMemoryFakeClient.Builder().WithObjects(parent).Build();
        var scale = client.SubResource("scale");
        const string config = """
            {"metadata":{"labels":{"App":"blue","app":"green"}},"spec":{"replicas":1,"minReadySeconds":4}}
            """;
        await client.PatchAsync(parent, Apply("a", config));
        await client.PatchAsync(parent, Apply("b", config));
        await scale.PatchAsync(parent, Apply("c", """{"spec":{"replicas":1}}"""));
        // An unchanged scale Update does not add an owner.
        Assert.Equal(["a", "b"], parent.Metadata.ManagedFields.Select(e => e.Manager));
        await client.PatchAsync(parent, Apply("a", "{}"));
        Assert.Equal(1, parent.Spec.Replicas);
        Assert.Equal("blue", parent.Metadata.Labels["App"]);
        Assert.Equal("green", parent.Metadata.Labels["app"]);
        await Conflict(() => client.PatchAsync(parent, Apply("a", """{"spec":{"minReadySeconds":5}}""")));
        await Conflict(() => client.PatchAsync(parent, Apply("a", """{"metadata":{"labels":{"App":"red"}}}""")));
        await client.PatchAsync(parent, Apply("b", "{}"));
        Assert.Null(parent.Spec.MinReadySeconds);
        Assert.Null(parent.Metadata.Labels);
        Assert.Null(parent.Spec.Replicas);
        // Both main-resource updates still supply the required selector and template.
        Assert.Equal(["a", "b"], parent.Metadata.ManagedFields.Select(e => e.Manager));
        foreach (var entry in parent.Metadata.ManagedFields)
        {
            var spec = JsonNode.Parse(entry.FieldsV1.ToString()!)!["f:spec"]!;
            Assert.NotNull(spec["f:selector"]);
            Assert.NotNull(spec["f:template"]);
            Assert.Null(spec["f:replicas"]);
        }
    }

    [Fact]
    public async Task CustomReplicaPathSharesOwnershipAcrossParentScaleAndRecreation()
    {
        var parent = UnstructuredObject.FromJson("""
            {"apiVersion":"example.org/v1","kind":"Widget","metadata":{"name":"web","namespace":"ns"},"spec":{}}
            """);
        var scheme = new Scheme().AddKnownType<FakeClientValidationTests.ScalableWidget>(parent.GroupVersionKind);
        var client = InMemoryFakeClient.Builder().WithScheme(scheme).WithObjects(parent).Build();
        var scale = client.SubResource("scale");
        await scale.PatchAsync(parent, new RawPatch(PatchType.MergePatch, """{"spec":{"replicas":1}}"""),
            new() { FieldManager = "manual" });
        var entry = Assert.Single(parent.GetNestedArray("metadata", "managedFields")!);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"f:spec":{"f:count":{}}}"""), entry!["fieldsV1"]));
        var main = Apply("workload", """{"spec":{"count":2,"containerImage":"web"}}""");
        await Conflict(() => client.PatchAsync(parent, main));
        await client.PatchAsync(parent, main, new() { Force = true });
        var change = Apply("scaler", """{"spec":{"replicas":5}}""");
        await scale.PatchAsync(parent, change);
        await client.UpdateAsync(parent);
        await Conflict(() => client.PatchAsync(parent, main));
        await Conflict(() => client.PatchAsync(parent, Apply("other", """{"spec":{"containerImage":"new"}}""")));
        await client.PatchAsync(parent, Apply("other", """{"spec":{"Count":9}}"""));
        Assert.Equal(5, parent.GetNestedInt64("spec", "count"));
        Assert.Null(parent.GetNestedNode("spec", "Count"));
        await client.DeleteAsync(parent);
        await client.CreateAsync(parent);
        await Conflict(() => client.PatchAsync(parent, main));
        await client.PatchAsync(parent, main, new() { Force = true });
        Assert.Equal(2, parent.GetNestedInt64("spec", "count"));
    }

    [Fact]
    public async Task StatusApplyIsIndependentAndCannotResetParentOwnership()
    {
        var parent = Deployment();
        var client = InMemoryFakeClient.Builder().WithObjects(parent).Build();
        await client.PatchAsync(parent, Apply("a", """{"spec":{"replicas":3}}"""));
        var status = client.Status();
        await status.PatchAsync(parent, Apply("a", """{"status":{"replicas":1},"spec":{"replicas":9}}"""));
        await Conflict(() => status.PatchAsync(parent, Apply("b", """{"status":{"replicas":2}}""")));
        await status.PatchAsync(parent, new RawPatch(PatchType.MergePatch, """{"metadata":{"managedFields":[]}}"""));
        await Conflict(() => client.PatchAsync(parent, Apply("b", """{"spec":{"replicas":4}}""")));
        Assert.Equal(3, parent.Spec.Replicas);
        Assert.Equal(1, parent.Status.Replicas);
        Assert.Equal(2, parent.Metadata.ManagedFields.Count);
    }

    [Theory]
    [InlineData("status", PatchType.ApplyPatch, """{"status":{"Replicas":2}}""")]
    [InlineData("status", PatchType.MergePatch, """{"Status":{"replicas":2}}""")]
    [InlineData("status", PatchType.JsonPatch, """[{"op":"add","path":"/Status","value":{"replicas":2}}]""")]
    [InlineData("scale", PatchType.JsonPatch, """[{"op":"add","path":"/spec/Replicas","value":2}]""")]
    [InlineData("scale", PatchType.StrategicMergePatch, """{"Spec":{"replicas":2}}""")]
    [InlineData("", PatchType.JsonPatch, """[{"op":"add","path":"/Spec","value":{"replicas":2}}]""")]
    [InlineData("", PatchType.MergePatch, """{"spec":{"replicas":1,"Replicas":2}}""")]
    [InlineData("", PatchType.ApplyPatch, """{"spec":{"template":{"spec":{"containers":[{"Name":"web"}]}}}}""")]
    public async Task TypedPatchIgnoresWrongCaseAndKeepsCanonicalFields(string resource, PatchType type, string json)
    {
        var parent = Deployment(7);
        var client = InMemoryFakeClient.Builder().WithObjects(parent).Build();
        var patch = new RawPatch(type, json);
        var options = new PatchOptions { FieldManager = "test" };
        if (resource == "") await client.PatchAsync(parent, patch, options);
        else await client.SubResource(resource).PatchAsync(parent, patch, options);
        var stored = await client.GetAsync<V1Deployment>(new("ns", "web"));
        Assert.Equal(resource == "" && type == PatchType.MergePatch ? 1 : 7, stored.Spec.Replicas);
        Assert.NotEqual(2, stored.Status?.Replicas);
        if (resource == "" && type == PatchType.ApplyPatch)
            Assert.Equal("", Assert.Single(stored.Spec.Template.Spec.Containers).Name);
    }

    [Fact]
    public async Task WrongCaseOnRawUpdateAndApplyCreateCannotBindToTypedFields()
    {
        var parent = Deployment();
        var client = new InMemoryFakeClient();
        var patch = Apply("a", """{"spec":{"Replicas":2}}""");
        await Assert.ThrowsAsync<KubeApiException>(() => client.PatchAsync(parent, patch));
        Assert.Empty(await client.ListAsync<V1Deployment>());
        await client.CreateAsync(parent);
        var raw = Assert.Single(await client.ListAsync(new GroupVersionKind("apps", "v1", "Deployment")));
        raw.SetNestedValue(3, "spec", "Replicas");
        await client.UpdateAsync(raw);
        Assert.Null(raw.GetNestedNode("spec", "Replicas"));
        Assert.Null(raw.GetNestedNode("spec", "replicas"));
        var scale = UnstructuredObject.FromJson("""{"spec":{"Replicas":2}}""");
        await client.SubResource("scale").UpdateAsync(raw, scale);
        var status = UnstructuredObject.FromJson("""{"status":{"Replicas":2}}""");
        status.Metadata.ResourceVersion = raw.Metadata.ResourceVersion;
        await client.SubResource("status").UpdateAsync(raw, status);
        var stored = await client.GetAsync<V1Deployment>(new("ns", "web"));
        Assert.Equal(0, stored.Spec.Replicas);
        Assert.Null(stored.Status.Replicas);
    }
}
