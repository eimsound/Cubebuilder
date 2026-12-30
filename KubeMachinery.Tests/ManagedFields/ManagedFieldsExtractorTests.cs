using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using k8s.Models;
using KubeMachinery.Apply;
using KubeMachinery.Apply.Builtins.Apps.V1;
using KubeMachinery.Apply.Builtins.Core.V1;
using KubeMachinery.ManagedFields;
using KubeMachinery.Schema;
using KubeMachinery.StructuredMergeDiff;
using Xunit;

namespace KubeMachinery.Tests.ManagedFields;

public sealed class ManagedFieldsExtractorTests
{
    private const string Fields = """{"f:spec":{"f:replicas":{}}}""";
    private static ParseableType Deployment => BuiltInSmdSchema.Parser.GetType("io.k8s.api.apps.v1.Deployment");

    private static V1Deployment Resource(object fields) => new()
    {
        Metadata = new V1ObjectMeta
        {
            Name = "demo",
            ManagedFields =
            [
                new() { Manager = "owner", Operation = "Update", FieldsV1 = "invalid" },
                new() { Manager = "owner", Operation = "Apply", Subresource = "status",
                    FieldsV1 = JsonNode.Parse("""{"f:status":{"f:readyReplicas":{}}}""") },
                new() { Manager = "owner", Operation = "Apply", FieldsV1 = fields }
            ]
        },
        Spec = new() { Replicas = 4, Paused = true },
        Status = new() { ReadyReplicas = 2 }
    };

    [Theory]
    [InlineData("element")]
    [InlineData("object")]
    [InlineData("string")]
    [InlineData("bytes")]
    public void DeploymentSelectsApplyEntryAndFillsTypeMetaFromAttribute(string shape)
    {
        using var document = JsonDocument.Parse(Fields);
        object fields = shape switch
        {
            "element" => document.RootElement,
            "object" => JsonNode.Parse(Fields)!.AsObject(),
            "string" => Fields,
            "bytes" => Encoding.UTF8.GetBytes(Fields),
            _ => throw new ArgumentException(shape)
        };
        var obj = Resource(fields);
        var target = new DeploymentApplyConfiguration();
        var result = ManagedFieldsExtractor.ExtractInto(obj, Deployment, "owner", target);
        Assert.Same(target, result);
        Assert.Equal("Deployment", result.Kind);
        Assert.Equal("apps/v1", result.ApiVersion);
        Assert.Equal(4, result.Spec!.Replicas);
        Assert.Null(result.Spec.Paused);
        Assert.Null(result.Status);
        Assert.Null(result.Metadata);
        Assert.Same(fields, obj.Metadata.ManagedFields.Last().FieldsV1);
    }

    [Fact]
    public void RuntimeTypesSelectStatusAndReturnEmptyConfigurationForMissingManager()
    {
        var obj = Resource(Fields);
        var result = Assert.IsType<DeploymentApplyConfiguration>(ManagedFieldsExtractor.ExtractInto(
            obj, typeof(V1Deployment), Deployment, "owner", typeof(DeploymentApplyConfiguration), "status"));
        Assert.Null(result.Spec);
        Assert.Equal(2, result.Status!.ReadyReplicas);
        var empty = Assert.IsType<DeploymentApplyConfiguration>(ManagedFieldsExtractor.ExtractInto(
            obj, typeof(V1Deployment), Deployment, "missing", typeof(DeploymentApplyConfiguration)));
        Assert.Null(empty.Kind);
        var unchanged = DeploymentApplyConfiguration.Create("keep", "default");
        Assert.Same(unchanged, ManagedFieldsExtractor.ExtractInto(obj, Deployment, "owner", unchanged, "scale"));
        Assert.Equal("keep", unchanged.Name);
    }

    [Fact]
    public void PodAssociativeItemIncludesNameWhenOnlyImageWasSelected()
    {
        var obj = new V1Pod
        {
            Kind = "Pod", ApiVersion = "v1",
            Metadata = new() { ManagedFields = [new()
            {
                Manager = "images", Operation = "Apply",
                FieldsV1 = JsonNode.Parse("""
                    {"f:spec":{"f:containers":{"k:{\"name\":\"app\"}":{".":{},"f:image":{}}}}}
                    """)!.AsObject()
            }] },
            Spec = new() { Containers = [new() { Name = "app", Image = "v2", Stdin = true }, new() { Name = "sidecar" }] }
        };
        var result = ManagedFieldsExtractor.ExtractInto(obj, BuiltInSmdSchema.Parser.GetType("io.k8s.api.core.v1.Pod"),
            "images", new PodApplyConfiguration());
        var container = Assert.Single(result.Spec!.Containers!);
        Assert.Equal("app", container.Name);
        Assert.Equal("v2", container.Image);
        Assert.Null(container.Stdin);
        Assert.Equal("v1", result.ApiVersion);
    }

    [Fact]
    public void UnstructuredApplyConfigurationIsPopulatedInPlace()
    {
        var content = new JsonObject { ["stale"] = true };
        var target = new UnstructuredObject(content);
        var wrapper = ApplyConfiguration.FromUnstructured(target);
        var obj = Resource(Fields);
        Assert.Same(wrapper, ManagedFieldsExtractor.ExtractInto(obj, Deployment, "missing", wrapper));
        Assert.True(content.ContainsKey("stale"));
        Assert.Same(wrapper, ManagedFieldsExtractor.ExtractInto(obj, Deployment, "owner", wrapper));
        Assert.Same(target, wrapper.Unstructured);
        Assert.Same(content, target.Content);
        Assert.True(JsonNode.DeepEquals(content, JsonNode.Parse("""
            {"kind":"Deployment","apiVersion":"apps/v1","spec":{"replicas":4}}
            """)));
    }

    [Fact]
    public void NullArgumentsAreRejectedBeforeLookingUpOwnership()
    {
        var obj = new UnstructuredObject();
        var target = new JsonObject();
        var type = typeof(UnstructuredObject);
        Assert.Throws<ArgumentNullException>("obj", () => ManagedFieldsExtractor.ExtractInto(null!, Deployment, "m", target));
        Assert.Throws<ArgumentNullException>("objectType", () => ManagedFieldsExtractor.ExtractInto(obj, null!, "m", target));
        Assert.Throws<ArgumentNullException>("fieldManager", () => ManagedFieldsExtractor.ExtractInto(obj, Deployment, null!, target));
        Assert.Throws<ArgumentNullException>("applyConfiguration", () =>
            ManagedFieldsExtractor.ExtractInto<JsonObject>(obj, Deployment, "m", null!));
        Assert.Throws<ArgumentNullException>("obj", () => ManagedFieldsExtractor.ExtractInto(null!, type, Deployment, "m", type));
        Assert.Throws<ArgumentNullException>("objectClrType", () => ManagedFieldsExtractor.ExtractInto(obj, null!, Deployment, "m", type));
        Assert.Throws<ArgumentNullException>("objectType", () => ManagedFieldsExtractor.ExtractInto(obj, type, null!, "m", type));
        Assert.Throws<ArgumentNullException>("fieldManager", () => ManagedFieldsExtractor.ExtractInto(obj, type, Deployment, null!, type));
        Assert.Throws<ArgumentNullException>("applyConfigType", () => ManagedFieldsExtractor.ExtractInto(obj, type, Deployment, "m", null!));
    }

    [Fact]
    public void UnstructuredPreservesWireIdentityAndOnlyOwnedLeaves()
    {
        var obj = new UnstructuredObject(JsonNode.Parse("""
            {"kind":"Widget","apiVersion":"example.io/v1","metadata":{"managedFields":[
              {"operation":"Apply","manager":"owner","fieldsV1":{"f:spec":{".":{},"f:replicas":{}}}}
            ]},"spec":{"replicas":2,"other":3}}
            """)!.AsObject());
        var result = ManagedFieldsExtractor.ExtractInto(obj, ParseableType.Deduced, "owner", new UnstructuredObject());
        Assert.True(JsonNode.DeepEquals(result.Content, JsonNode.Parse("""
            {"kind":"Widget","apiVersion":"example.io/v1","spec":{"replicas":2}}
            """)));
        Assert.Equal(3, obj.Content["spec"]!["other"]!.GetValue<int>());
    }
}
