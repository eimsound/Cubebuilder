using System.Net;
using System.Text.Json.Nodes;
using ControllerRuntime.Client;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed class FakeTypedApplyTests
{
    private static ApplyPatch Apply(string manager, string json) => new(json) { FieldManager = manager };
    private static UnstructuredObject Priority() => UnstructuredObject.FromJson("""
        {"apiVersion":"scheduling.k8s.io/v1","kind":"PriorityClass","metadata":{"name":"p"}}
        """);

    private static V1Pod Pod() => new() { Metadata = new() { Name = "p", NamespaceProperty = "ns" } };

    [Fact]
    public async Task UpdateMaterializesRequiredScalarBeforeComparingOwners()
    {
        var client = new InMemoryFakeClient();
        var raw = Priority();
        await client.PatchAsync(raw, Apply("a", """{"value":10}"""));
        var change = Apply("b", """{"description":"test"}""");
        var error = await Assert.ThrowsAsync<KubeApiException>(() => client.PatchAsync(raw, change));
        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
        await client.PatchAsync(raw, change, new() { Force = true });
        Assert.Equal(0, raw.GetNestedInt64("value"));
    }

    [Fact]
    public async Task CreateStoresValueStructsWithoutClaimingOmittedChildrenUntilUpdate()
    {
        var raw = UnstructuredObject.FromJson("""
            {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"web","namespace":"ns"}}
            """);
        var client = new InMemoryFakeClient();
        await client.PatchAsync(raw, Apply("a", """{"spec":{"selector":{"matchLabels":{"app":"web"}}}}"""));
        var template = raw.GetNestedNode("spec", "template");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"metadata":{},"spec":{"containers":null}}"""), template));
        Assert.Null(raw.GetNestedArray("metadata", "managedFields")![0]!["fieldsV1"]!["f:spec"]!["f:template"]);
        var error = await Assert.ThrowsAsync<KubeApiException>(() => client.PatchAsync(raw, Apply("b", "{}")));
        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
        Assert.Contains("selector", error.Message);
    }

    [Fact]
    public async Task EmptyStringAndFalseDoNotReplaceOwnedValues()
    {
        var client = InMemoryFakeClient.Builder().Build();
        var raw = Priority();
        await client.PatchAsync(raw, Apply("a", """{"value":10,"description":"yes","globalDefault":true}"""));
        await client.PatchAsync(raw, Apply("b", """{"value":10,"description":"","globalDefault":false}"""));
        Assert.Equal("yes", raw.GetNestedString("description"));
        Assert.True(raw.GetNestedNode("globalDefault")!.GetValue<bool>());
    }

    [Fact]
    public async Task OmitEmptyAppliesInsideAssociativeItemsWithoutClrMetadata()
    {
        var raw = UnstructuredObject.FromJson("""
            {"apiVersion":"v1","kind":"PodTemplate","metadata":{"name":"web","namespace":"ns"}}
            """);
        var client = InMemoryFakeClient.Builder().Build();
        await client.PatchAsync(raw, Apply("a", """
            {"template":{"spec":{"containers":[{"name":"c","image":"yes","command":["run"]}]}}}
            """));
        await client.PatchAsync(raw, Apply("b", """
            {"template":{"spec":{"containers":[{"name":"c","image":"","command":[]}]}}}
            """));
        var item = Assert.Single(raw.GetNestedArray("template", "spec", "containers")!)!;
        Assert.Equal("yes", item["image"]!.ToString());
        Assert.Equal("run", item["command"]![0]!.ToString());
    }

    [Fact]
    public async Task EmptyMapAndZeroAreOmittedButPointerFalseIsRetained()
    {
        var client = new InMemoryFakeClient();
        var pod = Pod();
        await client.PatchAsync(pod, Apply("a", """
            {"spec":{"nodeSelector":{"app":"yes"},"containers":[{"name":"one","ports":[{"containerPort":80,"hostPort":8080}]}]}}
            """));
        await client.PatchAsync(pod, Apply("b", """
            {"spec":{"nodeSelector":{},"automountServiceAccountToken":false,"containers":[{"name":"one","ports":[{"containerPort":80,"hostPort":0}]}]}}
            """));
        Assert.Equal("yes", pod.Spec.NodeSelector["app"]);
        Assert.False(pod.Spec.AutomountServiceAccountToken);
        Assert.Equal(8080, pod.Spec.Containers[0].Ports[0].HostPort);
    }

    [Fact]
    public async Task CreateTracksNullKeysBeforeTypedConversionAndUsesDefaultsOnlyForAbsentKeys()
    {
        var client = new InMemoryFakeClient();
        var pod = Pod();
        await client.PatchAsync(pod, Apply("a", """
            {"spec":{"containers":[{"name":"one","ports":[{"containerPort":null},{"containerPort":80,"protocol":null}]}]}}
            """));
        Assert.Equal(0, pod.Spec.Containers[0].Ports[0].ContainerPort);
        var raw = Assert.Single(await client.ListAsync(new GroupVersionKind("", "v1", "Pod")));
        var ports = raw.GetNestedArray("metadata", "managedFields")![0]!["fieldsV1"]!["f:spec"]!["f:containers"]!
            ["""k:{"name":"one"}"""]!["f:ports"]!;
        Assert.NotNull(ports["""k:{"containerPort":null,"protocol":"TCP"}"""]);
        Assert.NotNull(ports["""k:{"containerPort":80,"protocol":null}"""]);
    }

    [Fact]
    public async Task NullNameIsAPresentKey()
    {
        var client = new InMemoryFakeClient();
        var pod = Pod();
        await client.PatchAsync(pod, Apply("a", """{"spec":{"containers":[{"name":null,"image":"i"}]}}"""));
        Assert.Equal("", Assert.Single(pod.Spec.Containers).Name);
        var raw = Assert.Single(await client.ListAsync(new GroupVersionKind("", "v1", "Pod")));
        var containers = raw.GetNestedArray("metadata", "managedFields")![0]!["fieldsV1"]!["f:spec"]!["f:containers"]!;
        Assert.NotNull(containers["""k:{"name":null}"""]);
    }

    [Fact]
    public async Task UnregisteredBuiltInUsesRawValuesAndAnEmptyUnstructuredBaseline()
    {
        var client = InMemoryFakeClient.Builder().WithScheme(new()).Build();
        var raw = Priority();
        await client.PatchAsync(raw, Apply("a", """{"value":10,"description":"yes"}"""));
        await client.PatchAsync(raw, Apply("b", """{"globalDefault":true}"""));
        Assert.Equal(10, raw.GetNestedInt64("value"));
        var error = await Assert.ThrowsAsync<KubeApiException>(() =>
            client.PatchAsync(raw, Apply("b", """{"description":""}""")));
        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);

        var seed = Priority();
        seed.Content["value"] = 0;
        var seeded = InMemoryFakeClient.Builder().WithScheme(new()).WithObjects(seed).Build();
        error = await Assert.ThrowsAsync<KubeApiException>(() =>
            seeded.PatchAsync(seed, Apply("a", """{"value":10}""")));
        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
        Assert.Contains("before-first-apply", error.Message);
    }

    [Fact]
    public async Task UnstructuredRegistrationPreservesRawNullsAndAssociativeMerging()
    {
        var raw = UnstructuredObject.FromJson("""
            {"apiVersion":"v1","kind":"Pod","metadata":{"name":"p","namespace":"ns"}}
            """);
        var scheme = new Scheme().AddKnownType<UnstructuredObject>(raw.GroupVersionKind);
        var client = InMemoryFakeClient.Builder().WithScheme(scheme).Build();
        await client.PatchAsync(raw, Apply("a", """
            {"spec":{"containers":[{"name":"one","ports":[{"containerPort":null}]}]}}
            """));
        await client.PatchAsync(raw, Apply("b", """{"spec":{"containers":[{"name":"two","image":""}]}}"""));
        var items = raw.GetNestedArray("spec", "containers")!;
        Assert.Equal(2, items.Count);
        var port = items[0]!["ports"]![0]!.AsObject();
        Assert.True(port.ContainsKey("containerPort"));
        Assert.Null(port["containerPort"]);
        Assert.Equal("", items[1]!["image"]!.ToString());
    }

    [Fact]
    public async Task MissingKeyWithoutDefaultIsInvalidButExplicitNullHasASelector()
    {
        var raw = UnstructuredObject.FromJson("""
            {"apiVersion":"v1","kind":"ServiceAccount","metadata":{"name":"s","namespace":"ns"}}
            """);
        var client = new InMemoryFakeClient();
        var error = await Assert.ThrowsAsync<KubeApiException>(() => client.PatchAsync(raw, Apply("a", """{"secrets":[{}]}""")));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, error.StatusCode);
        await client.PatchAsync(raw, Apply("a", """{"secrets":[{"name":null}]}"""));
        var fields = raw.GetNestedArray("metadata", "managedFields")![0]!["fieldsV1"]!;
        Assert.NotNull(fields["f:secrets"]!["""k:{"name":null}"""]);
        Assert.Empty(Assert.Single(raw.GetNestedArray("secrets")!)!.AsObject());
    }

    [Fact]
    public async Task GoTimeValuesMarshalAsNullExceptWhenTaggedOmitZero()
    {
        var client = new InMemoryFakeClient();
        var template = UnstructuredObject.FromJson("""
            {"apiVersion":"v1","kind":"PodTemplate","metadata":{"name":"t","namespace":"ns"}}
            """);
        await client.PatchAsync(template, Apply("a", """
            {"template":{"metadata":{"creationTimestamp":"0001-01-01T00:00:00Z"}}}
            """));
        Assert.Empty(template.GetNestedNode("template", "metadata")!.AsObject());
        var evt = UnstructuredObject.FromJson("""
            {"apiVersion":"v1","kind":"Event","metadata":{"name":"e","namespace":"ns"}}
            """);
        await client.PatchAsync(evt, Apply("a", "{}"));
        foreach (var name in new[] { "eventTime", "firstTimestamp", "lastTimestamp" })
        {
            Assert.True(evt.Content.ContainsKey(name));
            Assert.Null(evt.Content[name]);
        }
    }

    [Fact]
    public async Task ScalarValidationStillRejectsWrongTypesAndMisspelledFields()
    {
        var client = new InMemoryFakeClient();
        var pod = Pod();
        const string invalid = """{"spec":{"containers":[{"name":"one","ports":[{"containerPort":"abc"}]}]}}""";
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => client.PatchAsync(pod, Apply("a", invalid)));
        foreach (var name in new[] { "ContainerPort", "unknownPort" })
        {
            var error = await Assert.ThrowsAsync<KubeApiException>(() =>
                client.PatchAsync(pod, Apply("a", invalid.Replace("containerPort", name))));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, error.StatusCode);
        }
        Assert.Empty(await client.ListAsync<V1Pod>());
    }
}
