using System.Text.Json.Nodes;
using KubeMachinery.StructuredMergeDiff;
using Xunit;

namespace KubeMachinery.Tests.StructuredMergeDiff;

public sealed class SmdUpdaterTests
{
    private readonly SmdUpdater updater = new();
    private static readonly ParseableType Deployment = BuiltInSmdSchema.Parser.GetType("io.k8s.api.apps.v1.Deployment");
    private static TypedValue Parse(string json) => Deployment.FromUnstructured(JsonNode.Parse(json));

    [Fact]
    public void AssociativeMapManagersConflictOnlyOnTheSameKey()
    {
        var type = TypedParser.FromYaml("""
            types:
            - name: Labels
              map: {elementRelationship: associative, elementType: {scalar: string}}
            """).GetType("Labels");
        TypedValue Labels(string json) => type.FromUnstructured(JsonNode.Parse(json));
        var first = updater.Apply(Labels("{}"), Labels("""{"a":"one"}"""), "v1", [], "first");
        var second = updater.Apply(first.Object, Labels("""{"b":"two"}"""), "v1", first.ManagedFields, "second");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"a":"one","b":"two"}"""), second.Object.Value));
        var conflict = Assert.Throws<SmdConflictException>(() =>
            updater.Apply(second.Object, Labels("""{"a":"other"}"""), "v1", second.ManagedFields, "second"));
        Assert.Equal(new SmdConflict("first", FieldPath.Of("a")), Assert.Single(conflict.Conflicts));
        var pruned = updater.Apply(second.Object, Labels("{}"), "v1", second.ManagedFields, "first");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"b":"two"}"""), pruned.Object.Value));
        Assert.Equal(FieldPath.Of("b"), Assert.Single(SmdUpdater.ReadFields(Assert.Single(pruned.ManagedFields))));
    }

    [Fact]
    public void ConflictsAreTransactionalAndForceTransfersOnlyChangedFields()
    {
        var first = updater.Apply(Parse("{}"), Parse("""{"spec":{"replicas":1,"paused":true}}"""), "apps/v1", [], "first");
        var second = Parse("""{"spec":{"replicas":2}}""");
        var error = Assert.Throws<SmdConflictException>(() =>
            updater.Apply(first.Object, second, "apps/v1", first.ManagedFields, "second"));
        Assert.Equal(new SmdConflict("first", FieldPath.Of("spec", "replicas")), Assert.Single(error.Conflicts));
        var forced = updater.Apply(first.Object, second, "apps/v1", first.ManagedFields, "second", force: true);
        Assert.Equal(2, forced.Object.Value!["spec"]!["replicas"]!.GetValue<int>());
        Assert.Equal(1, first.Object.Value!["spec"]!["replicas"]!.GetValue<int>());
        Assert.True(SmdUpdater.ReadFields(first.ManagedFields.Single()).Has(FieldPath.Of("spec", "replicas")));
        Assert.True(SmdUpdater.ReadFields(forced.ManagedFields.Single(e => e.Manager == "first"))
            .Equals(new(FieldPath.Of("spec", "paused"))));
        Assert.True(SmdUpdater.ReadFields(forced.ManagedFields.Single(e => e.Manager == "second"))
            .Equals(second.ToFieldSet()));
    }

    [Fact]
    public void PruneRetainsSharedFieldsAndDefaultsAndDropsLastOwner()
    {
        var first = updater.Apply(Parse("""{"metadata":{"name":"demo"}}"""),
            Parse("""{"spec":{"replicas":3,"paused":true}}"""), "apps/v1", [], "a");
        var shared = updater.Apply(first.Object, Parse("""{"spec":{"replicas":3}}"""), "apps/v1", first.ManagedFields, "b");
        var pruned = updater.Apply(shared.Object, Parse("{}"), "apps/v1", shared.ManagedFields, "a");
        Assert.Equal("b", Assert.Single(pruned.ManagedFields).Manager);
        Assert.True(JsonNode.DeepEquals(pruned.Object.Value, JsonNode.Parse("""{"spec":{"replicas":3},"metadata":{"name":"demo"}}""")));
        var final = updater.Apply(pruned.Object, Parse("{}"), "apps/v1", pruned.ManagedFields, "b");
        Assert.Empty(final.ManagedFields);
        Assert.True(JsonNode.DeepEquals(final.Object.Value, JsonNode.Parse("""{"metadata":{"name":"demo"}}""")));
    }

    [Fact]
    public void SharedListItemKeepsKeyAndOtherManagersFields()
    {
        var pod = BuiltInSmdSchema.Parser.GetType("io.k8s.api.core.v1.Pod");
        TypedValue Pod(string json) => pod.FromUnstructured(JsonNode.Parse(json));
        var first = updater.Apply(Pod("{}"), Pod("""{"spec":{"containers":[{"name":"a","image":"image"},{"name":"b"}]}}"""),
            "v1", [], "a");
        var second = updater.Apply(first.Object, Pod("""{"spec":{"containers":[{"name":"a","stdin":true}]}}"""),
            "v1", first.ManagedFields, "b");
        var result = updater.Apply(second.Object, Pod("{}"), "v1", second.ManagedFields, "a");
        Assert.True(JsonNode.DeepEquals(result.Object.Value, JsonNode.Parse("""{"spec":{"containers":[{"name":"a","stdin":true}]}}""")));
    }

    [Theory]
    [InlineData("status")]
    [InlineData("scale")]
    public void UpdateTakesOwnershipAndSubresourcesAreIsolated(string subresource)
    {
        var initial = updater.Apply(Parse("{}"), Parse("""{"spec":{"replicas":1}}"""), "apps/v1", [], "a");
        var other = updater.Apply(initial.Object, Parse("""{"spec":{"replicas":2}}"""), "apps/v1",
            initial.ManagedFields, "a", subresource: subresource);
        Assert.Equal(2, other.ManagedFields.Count);
        var update = updater.Update(other.Object, Parse("""{"spec":{"replicas":4}}"""), "apps/v1", other.ManagedFields, "b");
        Assert.Equal("a", update.ManagedFields.Single(e => e.Subresource == subresource).Manager);
        var entry = update.ManagedFields.Single(e => e.Subresource == null);
        Assert.Equal("Update", entry.Operation);
        Assert.Equal("b", entry.Manager);
        Assert.Equal("FieldsV1", entry.FieldsType);
        Assert.Throws<SmdConflictException>(() =>
            updater.Apply(update.Object, Parse("""{"spec":{"replicas":1}}"""), "apps/v1", update.ManagedFields, "a"));
        var removed = updater.Update(update.Object, Parse("{}"), "apps/v1", update.ManagedFields, "c");
        Assert.Equal(subresource, Assert.Single(removed.ManagedFields).Subresource);
    }
}
