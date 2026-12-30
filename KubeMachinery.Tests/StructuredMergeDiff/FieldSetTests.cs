using System.Text.Json;
using System.Text.Json.Nodes;
using KubeMachinery.StructuredMergeDiff;
using Xunit;

namespace KubeMachinery.Tests.StructuredMergeDiff;

public sealed class FieldSetTests
{
    [Fact]
    public void CompactWirePreservesMembershipAndCanonicalizesSelectors()
    {
        var original = FieldSet.FromFieldsV1Json("""
            {"i:10":{},"i:2":{},"f:a:/b~<雪>":{".":{},"f:.":{}},
             "k:{\"z\":2,\"a\":\"a:b\"}":{"f:child":{".":{}}},
             "v:\"quote\\\"x\"":{},"v:10":null,"v:3":{},"x:future":{}}
            """);
        Assert.Equal("""
            {"f:a:/b~<雪>":{".":{},"f:.":{}},"k:{\"a\":\"a:b\",\"z\":2}":{"f:child":{}},"v:3":{},"v:10":{},"v:\"quote\\\"x\"":{},"i:2":{},"i:10":{}}
            """, original.ToFieldsV1Json());
        Assert.True(original.Has(FieldPath.Of("a:/b~<雪>")));
        Assert.False(original.Leaves().Has(FieldPath.Of("a:/b~<雪>")));
        Assert.True(original.Has(new(PathElement.Key(new() { ["a"] = "a:b", ["z"] = 2 }), PathElement.Field("child"))));
        Assert.True(original.Equals(FieldSet.FromJsonObject(original.ToJsonObject())));
        Assert.True(FieldSet.FromFieldsV1Json("null").IsEmpty);
    }

    [Fact]
    public void UnicodeAndNestedEscapesRemainLiteralInBothWireLayers()
    {
        const string json = """{"f:spec🚀":{"k:{\"name\":\"app-💻\"}":{"f:\\n":{}},"k:{\"name\":\"app-🚀\"}":{}}}""";
        Assert.Equal(json, FieldSet.FromFieldsV1Json(json).ToFieldsV1Json());
    }

    [Theory]
    [InlineData("v:0.000001", "v:0.000001")]
    [InlineData("v:0.00000001", "v:1e-8")]
    [InlineData("v:1e20", "v:100000000000000000000")]
    [InlineData("v:1.000", "v:1")]
    [InlineData("k:null", "k:{}")]
    [InlineData("""k:{"a":1,"a":2}""", """k:{"a":1,"a":2}""")]
    [InlineData("""v:{"a":1,"a":2}""", """v:{"a":2}""")]
    public void NormalizesSelectors(string wire, string expected) =>
        Assert.Equal(expected, PathElement.Parse(wire).Wire);

    [Theory]
    [InlineData("""{"f:a":1}""")]
    [InlineData("""{"bad":{}}""")]
    [InlineData("""{"k:[]":{}}""")]
    [InlineData("""{"v:":{}}""")]
    [InlineData("""{"i:NaN":{}}""")]
    public void InvalidWireFails(string json) =>
        Assert.True(Record.Exception(() => FieldSet.FromFieldsV1Json(json)) is FormatException or JsonException);

    [Fact]
    public void AlgebraSeparatesMembershipFromDescendants()
    {
        var a = FieldPath.Of("a");
        var b = FieldPath.Of("a", "b");
        var c = FieldPath.Of("c");
        var left = new FieldSet(a, b);
        var right = new FieldSet(a, c);
        Assert.True(left.Intersection(right).Equals(new(a)));
        Assert.True(left.Difference(right).Equals(new(b)));
        Assert.True(left.RecursiveDifference(right).IsEmpty);
        Assert.True(left.Union(right).Leaves().Equals(new(b, c)));
        Assert.True(right.Filter(p => p[0].FieldName == "c").Equals(new(c)));
        Assert.False(left.Has(c));
        left.Insert(new());
        Assert.True(left.Equals(new(b, a)));
    }
}
