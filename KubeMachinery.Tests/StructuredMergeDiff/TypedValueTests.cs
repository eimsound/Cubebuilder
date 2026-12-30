using System.Text.Json.Nodes;
using k8s.Models;
using KubeMachinery.StructuredMergeDiff;
using Xunit;

namespace KubeMachinery.Tests.StructuredMergeDiff;

public sealed class TypedValueTests
{
    private static readonly ParseableType Root = TypedParser.FromYaml("""
        types:
        - name: Root
          map:
            fields:
            - name: ports
              type:
                list:
                  elementRelationship: associative
                  keys: [protocol, port]
                  elementType:
                    map:
                      fields:
                      - {name: port, type: {scalar: numeric}}
                      - {name: protocol, type: {scalar: string}, default: TCP}
                      - {name: label, type: {scalar: string}}
                      - {name: flag, type: {scalar: boolean}}
            - name: tags
              type: {list: {elementRelationship: associative, elementType: {scalar: string}}}
            - name: labels
              type: {namedType: Strings}
            - name: blob
              type: {namedType: Strings, elementRelationship: atomic}
            - name: mode
              type: {scalar: string}
            - name: alpha
              type: {scalar: boolean}
            - name: beta
              type: {scalar: numeric}
            unions:
            - discriminator: mode
              fields:
              - {fieldName: alpha, discriminatorValue: A}
              - {fieldName: beta, discriminatorValue: B}
        - name: Strings
          map: {elementType: {scalar: string}, elementRelationship: separable}
        """).GetType("Root");

    private static TypedValue Parse(string json, ValidationOptions options = ValidationOptions.None) =>
        Root.FromUnstructured(JsonNode.Parse(json), options);

    private static void Check(string expected, TypedValue actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual.Value), actual.Value?.ToJsonString());

    [Fact]
    public void BuiltinsAreClosedAndComposable()
    {
        var parser = BuiltInSmdSchema.Parser;
        Assert.Equal(1034, parser.TypeNames.Count());
        foreach (var type in parser.Schema.Types)
        {
            Assert.True(parser.TryGetType(type.Name, out var parsed));
            Assert.Same(type, parser.Resolve(parsed.TypeRef));
            Visit(type);
        }
        void Visit(Atom atom)
        {
            if (atom is TypeRef { NamedType: { } name }) { Assert.True(parser.TryGetType(name, out _), name); return; }
            Assert.True(atom.Map != null || atom.List != null || atom.Scalar != null);
            if (atom.List != null) Visit(atom.List.ElementType);
            if (atom.Map?.ElementType != null) Visit(atom.Map.ElementType);
            if (atom.Map != null) foreach (var field in atom.Map.Fields) Visit(field.Type);
        }
        Assert.False(parser.TryGetType("Widget", out _));
        var custom = TypedParser.FromJson("""
            {"types":[{"name":"Widget","map":{"fields":[{"name":"spec","type":{"namedType":"io.k8s.api.core.v1.PodSpec"}}]}}]}
            """).WithFallback(parser);
        custom.GetType("Widget").FromUnstructured(JsonNode.Parse("""{"spec":{"containers":[{"name":"web"}]}}"""));
        parser.GetType("io.k8s.apiextensions-apiserver.pkg.apis.apiextensions.v1.CustomResourceDefinition");
        parser.GetType("io.k8s.kube-aggregator.pkg.apis.apiregistration.v1.APIService")
            .FromStructured(new V1APIService { Spec = new() { Group = "test" } });
        parser.GetType("io.k8s.api.core.v1.Pod").FromStructured(new V1Pod(), typeof(V1Pod));
    }

    [Theory]
    [InlineData("""{"unknown":1}""")]
    [InlineData("""{"alpha":"false"}""")]
    [InlineData("""{"labels":[]}""")]
    [InlineData("""{"ports":{}}""")]
    [InlineData("""{"ports":[null]}""")]
    [InlineData("""{"ports":[{"port":"80"}]}""")]
    [InlineData("""{"ports":[{"port":80},{"port":80,"protocol":"TCP"}]}""")]
    [InlineData("""{"tags":["x","x"]}""")]
    [InlineData("""{"tags":[null]}""")]
    [InlineData("""{"alpha":false,"beta":0}""")]
    [InlineData("""{"mode":"A","beta":3}""")]
    public void RejectsInvalidValues(string json) => Assert.Throws<SmdValidationException>(() => Parse(json));

    [Theory]
    [InlineData("null")]
    [InlineData("42")]
    public void EmptyAtomIsASchemaError(string json)
    {
        var type = TypedParser.FromYaml("types: [{name: Empty}]").GetType("Empty");
        var error = Assert.Throws<SmdValidationException>(() => type.FromUnstructured(JsonNode.Parse(json)));
        Assert.Contains("invalid atom", error.Message);
    }

    [Fact]
    public void UnionDeducesVariantEvenWhenPatchRepeatsStaleDiscriminator()
    {
        var type = TypedParser.FromYaml("""
            types:
            - name: Choice
              map:
                fields:
                - {name: mode, type: {scalar: string}}
                - {name: alpha, type: {scalar: boolean}}
                - {name: beta, type: {scalar: numeric}}
                unions:
                - discriminator: mode
                  deduceInvalidDiscriminator: true
                  fields:
                  - {fieldName: alpha, discriminatorValue: A}
                  - {fieldName: beta, discriminatorValue: B}
            """).GetType("Choice");
        var live = type.FromUnstructured(JsonNode.Parse("""{"mode":"A","alpha":true}"""));
        var patch = type.FromUnstructured(JsonNode.Parse("""{"mode":"A","beta":2}"""));
        Check("""{"mode":"B","beta":2}""", live.Merge(patch));
        Check("""{"mode":"A","alpha":true}""", live);
        Check("""{"mode":"A","beta":2}""", patch);
    }

    [Fact]
    public void UnionSwitchClearsSiblingAndDeducesDiscriminator()
    {
        var value = Parse("""{"mode":"A","alpha":true}""");
        Check("""{"mode":"B","beta":2}""", value.Merge(Parse("""{"mode":"B","beta":2}""")));
        Check("""{"mode":"B","beta":2}""", Parse("{}").Merge(Parse("""{"beta":2}""")));
        Assert.Throws<SmdValidationException>(() => value.Merge(Parse("""{"beta":2}""")));
        Check("""{"mode":"B"}""", value.Merge(Parse("""{"mode":"B"}""")));
        Check("""{"mode":"A","alpha":true}""", value);
    }

    [Fact]
    public void MapOverridesAndEvolutionAreLocal()
    {
        var value = Parse("""{"blob":{"a":"x"},"labels":{"a":"x"}}""");
        var change = Parse("""{"blob":{"b":"y"},"labels":{"b":"y"}}""");
        var merged = value.Merge(change);
        Check("""{"blob":{"b":"y"},"labels":{"a":"x","b":"y"}}""", merged);
        var comparison = value.Compare(merged);
        Assert.True(comparison.Modified.Equals(new(FieldPath.Of("blob"))));
        Assert.True(comparison.Added.Equals(new(FieldPath.Of("labels", "b"))));
        Assert.True(merged.Compare(value).Removed.Equals(comparison.Added));
        var before = new FieldSet(FieldPath.Of("blob", "a"), FieldPath.Of("labels", "a"));
        Assert.True(value.ReconcileFieldSetWithSchema(before).Equals(value.ToFieldSet()));
        Assert.True(value.ToFieldSet().EnsureNamedFieldsAreMembers(Root).Has(FieldPath.Of("labels")));
        Check("""{"labels":{"a":"x"}}""", value.RemoveItems(new(FieldPath.Of("blob"))));
    }

    [Fact]
    public void AssociativeMapTracksIndividualEntries()
    {
        var type = TypedParser.FromYaml("""
            types:
            - name: Root
              map:
                fields:
                - name: labels
                  type:
                    map: {elementRelationship: associative, elementType: {scalar: string}}
            """).GetType("Root");
        var live = type.FromUnstructured(JsonNode.Parse("""{"labels":{"a":"old","b":"keep"}}"""));
        var patch = type.FromUnstructured(JsonNode.Parse("""{"labels":{"a":"new","c":"add"}}"""));
        var a = FieldPath.Of("labels", "a");
        var b = FieldPath.Of("labels", "b");
        var c = FieldPath.Of("labels", "c");
        Assert.True(live.ToFieldSet().Equals(new(a, b)));
        Check("""{"labels":{"a":"new","b":"keep","c":"add"}}""", live.Merge(patch));
        var diff = live.Compare(patch);
        Assert.Equal(a, Assert.Single(diff.Modified));
        Assert.Equal(b, Assert.Single(diff.Removed));
        Assert.Equal(c, Assert.Single(diff.Added));
        Check("""{"labels":{"b":"keep"}}""", live.RemoveItems(new(a)));
        Check("""{"labels":{"a":"old"}}""", live.ExtractItems(new(a)));
    }

    [Theory]
    [InlineData("""{"b":{}}""", """["b"]""", ".a.b", """.a[="b"]""", false)]
    [InlineData("""{"b":{}}""", "1", ".a.b", null, true)]
    [InlineData("""["b"]""", "1", """.a[="b"]""", null, true)]
    [InlineData("""{"b":{}}""", "{}", ".a.b", null, false)]
    [InlineData("""["b"]""", "[]", """.a[="b"]""", null, false)]
    [InlineData("""{"b":{}}""", "[]", ".a.b", null, true)]
    [InlineData("""["b"]""", "{}", """.a[="b"]""", null, true)]
    [InlineData("""{"b":{}}""", "null", ".a.b", null, false)]
    [InlineData("""["b"]""", "null", """.a[="b"]""", null, true)]
    [InlineData("{}", "[]", null, null, true)]
    [InlineData("{}", "null", null, null, true)]
    [InlineData("[]", "null", null, null, true)]
    public void SeparableComparisonResolvesEachSide(string left, string right, string? removed, string? added, bool modified)
    {
        var type = TypedParser.FromYaml("""
            types:
            - name: __untyped_separable_
              scalar: untyped
              map: {elementRelationship: separable, elementType: {namedType: __untyped_separable_}}
              list: {elementRelationship: associative, elementType: {namedType: __untyped_separable_}}
            """).GetType("__untyped_separable_");
        TypedValue Wrap(string json) => type.FromUnstructured(new JsonObject { ["a"] = JsonNode.Parse(json) });
        var lhs = Wrap(left);
        var rhs = Wrap(right);
        var diff = lhs.Compare(rhs);
        Assert.Equal(removed, diff.Removed.SingleOrDefault()?.ToString());
        Assert.Equal(added, diff.Added.SingleOrDefault()?.ToString());
        Assert.Equal(modified ? ".a" : null, diff.Modified.SingleOrDefault()?.ToString());
        var reverse = rhs.Compare(lhs);
        Assert.True(diff.Removed.Equals(reverse.Added));
        Assert.True(diff.Added.Equals(reverse.Removed));
        Assert.True(diff.Modified.Equals(reverse.Modified));
    }

    [Fact]
    public void ExtractionPreservesActualKeysAndOmitsImplicitDefaults()
    {
        var value = Parse("""{"ports":[{"port":80,"label":"a","flag":true},{"port":90}]}""");
        var field = new FieldPath(PathElement.Field("ports"), PathElement.Parse("""k:{"protocol":"TCP","port":80}"""),
            PathElement.Field("label"));
        Assert.True(value.ToFieldSet().Has(field));
        Check("""{"ports":[{"port":80,"label":"a"}]}""", value.ExtractItems(new(field)));
        Check("""{"ports":[{"port":80,"flag":true},{"port":90}]}""", value.RemoveItems(new(field)));
        Check("""{"ports":[{"port":80,"label":"a","flag":true},{"port":90}]}""", value.ExtractItems(value.ToFieldSet().Leaves()));
    }

    [Fact]
    public void LiveDuplicatesAreAtomicAndReplacedOnlyWhenTargeted()
    {
        var live = Parse("""{"ports":[{"port":80,"label":"a"},{"port":80,"label":"b"},{"port":81}]}""",
            ValidationOptions.AllowDuplicates);
        Assert.Throws<SmdValidationException>(() => live.Validate());
        var duplicate = new FieldPath(PathElement.Field("ports"), PathElement.Parse("""k:{"port":80,"protocol":"TCP"}"""));
        Assert.True(live.ToFieldSet().Leaves().Has(duplicate));
        Check("""{"ports":[{"port":80,"label":"a"},{"port":80,"label":"b"},{"port":81,"flag":true}]}""",
            live.Merge(Parse("""{"ports":[{"port":81,"flag":true}]}""")));
        var result = live.Merge(Parse("""{"ports":[{"port":80,"flag":true}]}"""));
        Check("""{"ports":[{"port":80,"flag":true},{"port":81}]}""", result);
        Assert.True(live.Compare(result).Removed.Has(duplicate));
        Assert.True(live.Compare(result).Added.Has(duplicate.Append(PathElement.Field("flag"))));
    }

    [Fact]
    public void AssociativeOrderUsesSharedAnchorsAndComparisonIgnoresReorder()
    {
        var live = Parse("""{"tags":["a","b","c","d","e"]}""");
        var merged = live.Merge(Parse("""{"tags":["d","f","b"]}"""));
        Check("""{"tags":["a","c","d","e","f","b"]}""", merged);
        Assert.True(live.Compare(Parse("""{"tags":["b","e","a","d","c"]}""")).Same);
        Assert.True(live.Compare(merged).Added.Equals(new(new FieldPath(PathElement.Field("tags"), PathElement.Value("f")))));
    }

    [Fact]
    public void ExplicitNullAndEmptyCollectionsSurviveExtraction()
    {
        var live = Parse("""{"tags":[],"labels":{},"beta":null,"alpha":false}""");
        Check("""{"tags":[],"labels":{},"beta":null}""", live.ExtractItems(new(
            FieldPath.Of("tags"), FieldPath.Of("labels"), FieldPath.Of("beta"))));
        Assert.False(live.ToFieldSet().Has(FieldPath.Of("tags")));
        Assert.True(live.Compare(Parse("{}")).Removed.Has(FieldPath.Of("beta")));
        Assert.Null(live.ExtractItems(new()).Value);
    }

    [Fact]
    public void DeducedMapsRecurseAndListsReplace()
    {
        var schema = ParseableType.Deduced;
        var source = JsonNode.Parse("""{"spec":{"a":1,"b":[1,2]}}""")!;
        var value = schema.FromUnstructured(source);
        source["spec"] = null;
        Assert.True(value.ToFieldSet().Has(FieldPath.Of("spec")));
        Assert.True(value.ToFieldSet().Has(FieldPath.Of("spec", "b")));
        Check("""{"spec":{"a":1,"b":[3],"c":true}}""",
            value.Merge(schema.FromUnstructured(JsonNode.Parse("""{"spec":{"b":[3],"c":true}}"""))));
    }
}
