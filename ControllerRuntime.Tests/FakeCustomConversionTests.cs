using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ControllerRuntime.Client;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed class FakeCustomConversionTests
{
    public sealed class Widget : CustomResource<SpecModel>;

    public sealed class SchemalessConfigWidget : CustomResource<SchemalessConfigSpec>;

    public sealed class SchemalessConfigSpec
    {
        public JsonElement Config { get; set; }
        public int? Replicas { get; set; }
        [JsonIgnore]
        public string? LocalCache { get; set; }
    }

    public sealed class ConvertedWidget : CustomResource<SchemalessConfigSpec>
    {
        [JsonConverter(typeof(ModeConverter))]
        public Mode Mode { get; set; } = new();
        [JsonConverter(typeof(ObjectModeConverter))]
        public Mode Options { get; set; } = new();
        public List<ReadOnlyConfig> Items { get; set; } = [new(default)];
        public Dictionary<string, ReadOnlyConfig> Templates { get; set; } = new() { ["default"] = new(default) };
    }

    public class WrappedWidget : CustomResource<SchemalessConfigSpec>
    {
        [JsonConverter(typeof(WrappingModeConverter))]
        public Mode Mode { get; set; } = new() { Value = "auto" };
        public JsonElement? Optional { get; init; } = default(JsonElement);
        public JsonElement ReadOnly => default;
        public Settings Settings { get; set; }
    }

    public struct Settings { public JsonElement Config { get; init; } }

    public sealed class WrappedCollectionWidget : WrappedWidget
    {
        public List<JsonElement> Values { get; set; } = [default];
    }

    public sealed class WrappingModeConverter : JsonConverter<Mode>
    {
        public override Mode Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            return (Mode)doc.RootElement.GetProperty("wrapped").Deserialize(options.GetTypeInfo(typeof(Mode)))!;
        }

        public override void Write(Utf8JsonWriter writer, Mode value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WritePropertyName("wrapped");
            JsonSerializer.Serialize(writer, value, options.GetTypeInfo(typeof(Mode)));
            writer.WriteEndObject();
        }
    }

    public sealed class ReadOnlyConfig(JsonElement config)
    {
        public JsonElement Config { get; } = config;
        [JsonConverter(typeof(ModeConverter))]
        public Mode Mode { get; set; } = new();
        [JsonConverter(typeof(ObjectModeConverter))]
        public Mode? Options { get; set; }
    }

    public sealed class Mode
    {
        public string? Value { get; set; }
        public JsonElement Raw { get; set; }
    }

    public sealed class ModeConverter : JsonConverter<Mode>
    {
        public override Mode Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.String ? new() { Value = reader.GetString() } : throw new JsonException();

        public override void Write(Utf8JsonWriter writer, Mode value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.Value ?? "auto");
    }

    public sealed class ObjectModeConverter : JsonConverter<Mode>
    {
        public override Mode Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            return new() { Value = doc.RootElement.TryGetProperty("VALUE", out var value) ? value.GetString() : null };
        }

        public override void Write(Utf8JsonWriter writer, Mode value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            if (value.Value is not null) writer.WriteString("VALUE", value.Value);
            writer.WriteEndObject();
        }
    }

    public sealed class SpecModel
    {
        public int? Replicas { get; set; }
        [JsonIgnore]
        public string? LocalOnly { get; set; }
        [JsonPropertyName("image-ref")]
        public string? Image { get; set; }
        public List<WidgetSpec>? Items { get; set; }
        public Dictionary<string, WidgetSpec>? Templates { get; set; }
        public Dictionary<string, JsonElement>? Settings { get; set; }
        public JsonObject? Payload { get; set; }
        public JsonNode? Node { get; set; }
        public JsonElement? Element { get; set; }
        public UnstructuredObject? Embedded { get; set; }
        public OpenModel? Open { get; set; }
    }

    public sealed class OpenModel
    {
        public int? Count { get; set; }
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Extra { get; set; }
    }

    private static readonly GroupVersionKind Gvk = new("test.io", "v1", "Widget");

    private static UnstructuredObject Target() => UnstructuredObject.FromJson("""
        {"apiVersion":"test.io/v1","kind":"Widget","metadata":{"name":"a","namespace":"ns"}}
        """);

    private static InMemoryFakeClient Client() => new(new Scheme().AddKnownType<Widget>(Gvk));

    private static async Task Write(InMemoryFakeClient client, string operation, string json)
    {
        var target = Target();
        if (operation is not ("create" or "apply-create")) await client.CreateAsync(target);
        switch (operation)
        {
            case "apply-create" or "apply-update":
                await client.PatchAsync(target, new ApplyPatch(json) { FieldManager = "writer" });
                break;
            case "patch":
                await client.PatchAsync(target, new RawPatch(PatchType.MergePatch, json), new() { FieldManager = "writer" });
                break;
            case "create" or "update":
                var input = JsonNode.Parse(json)!.AsObject();
                var metadata = (input["metadata"] ??= new JsonObject()).AsObject();
                metadata["name"] = "a";
                metadata["namespace"] = "ns";
                input["apiVersion"] = Gvk.ApiVersion;
                input["kind"] = Gvk.Kind;
                if (operation == "create")
                    await client.CreateAsync(new UnstructuredObject(input), new() { FieldManager = "writer" });
                else
                {
                    metadata["resourceVersion"] = target.ResourceVersion;
                    await client.UpdateAsync(new UnstructuredObject(input), new() { FieldManager = "writer" });
                }
                break;
            default: throw new ArgumentOutOfRangeException(nameof(operation));
        }
    }

    private static JsonObject Fields(UnstructuredObject obj) =>
        obj.GetNestedArray("metadata", "managedFields")!.Single(e => e!["manager"]!.ToString() == "writer")!["fieldsV1"]!.AsObject();

    [Theory]
    [InlineData("apply-create")]
    [InlineData("apply-update")]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("patch")]
    public async Task RegisteredWritesConvertBeforeOwnershipExceptOnApplyCreate(string operation)
    {
        var client = Client();
        await Write(client, operation, """
            {"metadata":{"Labels":{"BAD":"x"},"labels":{"Name":"a","name":"b"}},
             "spec":{"newField":"x","image-ref":"ok","Replicas":"bad","replicas":3}}
            """);

        var stored = Assert.Single(await client.ListAsync(Gvk));
        Assert.Null(stored.Content["metadata"]!["Labels"]);
        Assert.Equal("a", stored.GetNestedString("metadata", "labels", "Name"));
        Assert.Equal("b", stored.GetNestedString("metadata", "labels", "name"));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"image-ref":"ok","replicas":3}"""), stored.Content["spec"]));
        var fields = Fields(stored);
        Assert.NotNull(fields["f:metadata"]!["f:labels"]!["f:Name"]);
        Assert.NotNull(fields["f:metadata"]!["f:labels"]!["f:name"]);
        Assert.NotNull(fields["f:spec"]!["f:image-ref"]);
        Assert.NotNull(fields["f:spec"]!["f:replicas"]);
        Assert.Equal(operation == "apply-create", fields["f:metadata"]!["f:Labels"]?["f:BAD"] is not null);
        Assert.Equal(operation == "apply-create", fields["f:spec"]!["f:newField"] is not null);
        Assert.Equal(operation == "apply-create", fields["f:spec"]!["f:Replicas"] is not null);
        Assert.Equal(operation.StartsWith("apply", StringComparison.Ordinal), fields["f:spec"]!["."] is not null);

        await client.PatchAsync(stored, new ApplyPatch("""{"spec":{"newField":"another"}}""") { FieldManager = "other" });
        Assert.Null(stored.Content["spec"]!["newField"]);
        Assert.Equal("ok", stored.GetNestedString("spec", "image-ref"));
    }

    [Theory]
    [InlineData("apply-create")]
    [InlineData("apply-update")]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("patch")]
    public async Task RegisteredWritesPreserveOpenContentAndConvertTypedCollectionElements(string operation)
    {
        var client = Client();
        await Write(client, operation, """
            {"spec":{"items":[{"Replicas":9,"newField":2,"replicas":1}],
                     "templates":{"Spec":{"Replicas":9,"replicas":2},"spec":{"newField":3}},
                     "settings":{"Name":{"Unknown":true},"name":false},
                     "payload":{"Labels":{"X":1}},"node":[{"Spec":2}],"element":{"Replicas":"opaque"},
                     "embedded":{"Data":{"Key":4}},"open":{"count":1,"Count":"raw","newField":{"X":5}}}}
            """);
        var stored = Assert.Single(await client.ListAsync(Gvk));
        var spec = stored.Content["spec"]!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""[{"replicas":1}]"""), spec["items"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"Spec":{"replicas":2},"spec":{}}"""), spec["templates"]));
        Assert.True(spec["settings"]!["Name"]!["Unknown"]!.GetValue<bool>());
        Assert.False(spec["settings"]!["name"]!.GetValue<bool>());
        Assert.Equal(1, spec["payload"]!["Labels"]!["X"]!.GetValue<int>());
        Assert.Equal(2, spec["node"]![0]!["Spec"]!.GetValue<int>());
        Assert.Equal("opaque", spec["element"]!["Replicas"]!.GetValue<string>());
        Assert.Equal(4, spec["embedded"]!["Data"]!["Key"]!.GetValue<int>());
        var typed = await client.GetAsync<Widget>(new("ns", "a"));
        Assert.Equal(1, typed.Spec.Open!.Count);
        Assert.Equal("raw", typed.Spec.Open.Extra!["Count"].GetString());
        Assert.Equal(5, typed.Spec.Open.Extra["newField"].GetProperty("X").GetInt32());
        Assert.NotNull(Fields(stored)["f:spec"]!["f:open"]!["f:newField"]!["f:X"]);
    }

    [Theory]
    [InlineData("apply-create")]
    [InlineData("apply-update")]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("patch")]
    public async Task InvalidTypedValuesFailWithoutCommitting(string operation)
    {
        foreach (var json in new[]
        {
            """{"spec":{"replicas":"bad"}}""", """{"spec":{"items":{}}}""",
            """{"spec":{"templates":{"Key":{"replicas":[]}}}}""", """{"spec":{"items":[{"image":2}]}}"""
        })
        {
            var client = Client();
            await Assert.ThrowsAsync<JsonException>(() => Write(client, operation, json));
            var objects = await client.ListAsync(Gvk);
            if (operation is "create" or "apply-create") Assert.Empty(objects);
            else Assert.Null(Assert.Single(objects).Content["metadata"]!["managedFields"]);
        }
        await Assert.ThrowsAsync<KubeApiException>(() => Write(Client(), operation, """{"metadata":{"labels":{"key":2}}}"""));
    }

    [Fact]
    public async Task ReapplyingReleasesClaimsDiscardedOnTypedConversion()
    {
        var client = Client();
        var target = Target();
        var apply = new ApplyPatch("""
            {"metadata":{"Labels":{"key":"value"}},"spec":{"newField":"x","replicas":2}}
            """) { FieldManager = "writer" };
        await client.PatchAsync(target, apply);
        Assert.NotNull(Fields(target)["f:spec"]!["f:newField"]);
        Assert.NotNull(Fields(target)["f:metadata"]!["f:Labels"]);
        await client.PatchAsync(target, apply);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"f:spec":{".":{},"f:replicas":{}}}"""), Fields(target)));
    }

    [Fact]
    public async Task ApplyUpdateDoesNotClaimUndeclaredFieldsOrConflictWithAnotherManager()
    {
        var client = Client();
        await client.CreateAsync(new Widget { Metadata = new() { Name = "a", NamespaceProperty = "ns" } });
        var target = Target();
        await client.PatchAsync(target, new ApplyPatch("""{"spec":{"newField":1,"replicas":3}}""") { FieldManager = "writer" });
        await client.PatchAsync(target, new ApplyPatch("""{"spec":{"newField":2}}""") { FieldManager = "other" });
        Assert.Null(Fields(target)["f:spec"]!["f:newField"]);
        Assert.Null(target.Content["spec"]!["newField"]);
        Assert.Equal(3, target.GetNestedInt64("spec", "replicas"));
        var error = await Assert.ThrowsAsync<KubeApiException>(() => client.PatchAsync(target,
            new ApplyPatch("""{"spec":{"replicas":4}}""") { FieldManager = "other" }));
        Assert.Equal("Conflict", error.Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyRejectsConflictingIdentityBeforeConversion(bool exists)
    {
        var client = Client();
        var target = Target();
        if (exists) await client.CreateAsync(target);
        await Assert.ThrowsAsync<KubeApiException>(() => client.PatchAsync(target,
            new ApplyPatch("""{"metadata":{"name":"a","Name":"b"}}""") { FieldManager = "writer" }));
        Assert.Equal(exists ? 1 : 0, (await client.ListAsync(Gvk)).Count);
    }

    [Fact]
    public async Task SchemalessCustomResourceWithNonNullableJsonElementSucceedsOnCreateAndApply()
    {
        var configGvk = new GroupVersionKind("test.io", "v1", "SchemalessConfigWidget");
        var client = new InMemoryFakeClient(new Scheme().AddKnownType<SchemalessConfigWidget>(configGvk));

        using var doc = JsonDocument.Parse("""{"mode":"active","ports":[8080,8443]}""");
        var created = new SchemalessConfigWidget
        {
            Metadata = new() { Name = "cfg-1", NamespaceProperty = "ns" },
            Spec = new() { Config = doc.RootElement.Clone(), Replicas = 2, LocalCache = "transient" }
        };
        await client.CreateAsync(created, new() { FieldManager = "creator" });

        var target = UnstructuredObject.FromJson("""
            {"apiVersion":"test.io/v1","kind":"SchemalessConfigWidget","metadata":{"name":"cfg-1","namespace":"ns"}}
            """);
        await client.PatchAsync(target,
            new ApplyPatch("""{"spec":{"config":{"mode":"updated","ports":[9090]}}}""") { FieldManager = "applier" },
            new() { Force = true });

        var fetched = await client.GetAsync<SchemalessConfigWidget>(new("ns", "cfg-1"));
        Assert.Equal("updated", fetched.Spec.Config.GetProperty("mode").GetString());
        Assert.Equal(9090, fetched.Spec.Config.GetProperty("ports")[0].GetInt32());
        Assert.Equal(2, fetched.Spec.Replicas);

        var target2 = UnstructuredObject.FromJson("""
            {"apiVersion":"test.io/v1","kind":"SchemalessConfigWidget","metadata":{"name":"cfg-2","namespace":"ns"}}
            """);
        await client.PatchAsync(target2,
            new ApplyPatch("""{"spec":{"config":{"enabled":true},"replicas":1}}""") { FieldManager = "applier" });
        var fetched2 = await client.GetAsync<SchemalessConfigWidget>(new("ns", "cfg-2"));
        Assert.True(fetched2.Spec.Config.GetProperty("enabled").GetBoolean());
        Assert.Equal(1, fetched2.Spec.Replicas);
    }

    [Theory]
    [InlineData("apply-create")]
    [InlineData("apply-update")]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("patch")]
    public async Task PropertyConvertersOwnScalarAndObjectWireShapes(string operation)
    {
        var client = new InMemoryFakeClient(new Scheme().AddKnownType<ConvertedWidget>(Gvk));
        await Write(client, operation, """
            {"spec":{"config":{"x":1}},"mode":"manual","options":{"VALUE":"fast","unknown":{"X":3}},
             "items":[{"config":true,"mode":"nested","options":{"VALUE":"item"}}],
             "templates":{"a":{"config":2,"mode":"map","options":{"VALUE":"template"}}}}
            """);
        var stored = Assert.Single(await client.ListAsync(Gvk));
        Assert.Equal("manual", stored.GetNestedString("mode"));
        Assert.Equal("fast", stored.GetNestedString("options", "VALUE"));
        Assert.Equal(3, stored.GetNestedInt64("options", "unknown", "X"));
        Assert.NotNull(Fields(stored)["f:options"]!["f:VALUE"]);
        var typed = await client.GetAsync<ConvertedWidget>(new("ns", "a"));
        Assert.Equal("fast", typed.Options.Value);
        Assert.Equal("nested", typed.Items.Single().Mode.Value);
        Assert.True(typed.Items.Single().Config.GetBoolean());
        Assert.Equal("item", typed.Items.Single().Options!.Value);
        Assert.Equal("map", typed.Templates["a"].Mode.Value);
        Assert.Equal("template", typed.Templates["a"].Options!.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PropertyConverterCanDelegateToOrdinaryTypeMetadata(bool undefinedCollection)
    {
        var scheme = new Scheme();
        if (undefinedCollection) scheme.AddKnownType<WrappedCollectionWidget>(Gvk);
        else scheme.AddKnownType<WrappedWidget>(Gvk);
        var client = new InMemoryFakeClient(scheme);
        var target = Target();
        target.Content["mode"] = JsonNode.Parse("""{"wrapped":{"value":"auto"}}""");
        target.Content["spec"] = JsonNode.Parse("""{"config":{"x":1}}""");
        await client.CreateAsync(target);
        await client.PatchAsync(target, new ApplyPatch("""{"spec":{"replicas":2}}""") { FieldManager = "writer" });
        var before = target.GetNestedArray("metadata", "managedFields")!
            .Single(e => e!["manager"]!.ToString() == "before-first-apply")!["fieldsV1"]!;
        Assert.Null(before["f:mode"]);
        Assert.Equal("auto", target.GetNestedString("mode", "wrapped", "value"));
        Assert.Equal(2, target.GetNestedInt64("spec", "replicas"));

        var sparse = Target();
        sparse.Name = "b";
        await client.PatchAsync(sparse, new ApplyPatch("""{"spec":{"config":true}}""") { FieldManager = "writer" });
        Assert.False(sparse.Content.ContainsKey("mode"));
        Assert.False(sparse.Content.ContainsKey("optional"));
    }

    [Fact]
    public async Task SparseApplyDoesNotInjectConverterOwnedDefaults()
    {
        var client = new InMemoryFakeClient(new Scheme().AddKnownType<ConvertedWidget>(Gvk));
        var target = Target();
        var patch = new ApplyPatch("""{"spec":{"config":{"x":1}}}""") { FieldManager = "writer" };
        await client.PatchAsync(target, patch);
        await client.PatchAsync(target, patch);
        Assert.False(target.Content.ContainsKey("mode"));
        Assert.False(target.Content.ContainsKey("options"));
        Assert.Null(Fields(target)["f:options"]);
        Assert.Equal(1, target.GetNestedInt64("spec", "config", "x"));
    }

    [Fact]
    public async Task FirstApplyComparesLiveValuesWithConvertedDefaults()
    {
        var client = new InMemoryFakeClient(new Scheme().AddKnownType<ConvertedWidget>(Gvk));
        var target = Target();
        target.Content["mode"] = "auto";
        target.Content["items"] = JsonNode.Parse("""[{"mode":"auto"}]""");
        target.Content["templates"] = JsonNode.Parse("""{"default":{"mode":"auto"}}""");
        target.Content["spec"] = JsonNode.Parse("""{"config":{"x":1}}""");
        await client.CreateAsync(target);
        await client.PatchAsync(target, new ApplyPatch("""{"mode":"manual"}""") { FieldManager = "writer" });
        var before = target.GetNestedArray("metadata", "managedFields")!
            .Single(e => e!["manager"]!.ToString() == "before-first-apply")!["fieldsV1"]!;
        Assert.NotNull(before["f:spec"]!["f:config"]);
        Assert.Null(before["f:mode"]);
        Assert.Null(before["f:items"]);
        Assert.Null(before["f:templates"]);
        Assert.Equal("manual", target.GetNestedString("mode"));
    }

    [Fact]
    public void FieldNameValidationStopsAtPropertyConverterBoundary()
    {
        ResourceJson.ValidateFieldNames(JsonNode.Parse("""{"options":{"VALUE":"ok"}}"""), typeof(ConvertedWidget));
        Assert.Throws<KubeApiException>(() => ResourceJson.ValidateFieldNames(
            JsonNode.Parse("""{"Options":{"VALUE":"ok"}}"""), typeof(ConvertedWidget)));
    }

    [Fact]
    public async Task JsonIgnoredPropertiesDoNotAcquireSsaOwnershipOrTriggerCaseRejection()
    {
        var client = Client();
        await client.CreateAsync(new Widget { Metadata = new() { Name = "a", NamespaceProperty = "ns" } });
        var target = Target();

        await client.PatchAsync(target,
            new ApplyPatch("""{"spec":{"localOnly":"m1","LocalOnly":"m1-upper","replicas":2}}""") { FieldManager = "manager-a" });
        await client.PatchAsync(target,
            new ApplyPatch("""{"spec":{"localOnly":"m2","LocalOnly":"m2-upper","image-ref":"v1"}}""") { FieldManager = "manager-b" });

        var stored = Assert.Single(await client.ListAsync(Gvk));
        Assert.Null(stored.Content["spec"]!["localOnly"]);
        Assert.Null(stored.Content["spec"]!["LocalOnly"]);
        Assert.Equal(2, stored.GetNestedInt64("spec", "replicas"));
        Assert.Equal("v1", stored.GetNestedString("spec", "image-ref"));

        foreach (var entry in stored.GetNestedArray("metadata", "managedFields")!)
        {
            var specFields = entry!["fieldsV1"]?["f:spec"];
            Assert.Null(specFields?["f:localOnly"]);
            Assert.Null(specFields?["f:LocalOnly"]);
        }
    }
}
