using System.Net;
using System.Text.Json.Nodes;
using ControllerRuntime.Client;
using k8s.Models;
using KubeMachinery.Annotations;
using KubeMachinery.Apply;
using KubeMachinery.Apply.Builtins.Apps.V1;
using KubeMachinery.Apply.Builtins.Core.V1;
using KubeMachinery.ManagedFields;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using KubeMachinery.StructuredMergeDiff;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed class FakeClientSmdParityTests
{
    private static async Task Conflict(Func<Task> write)
    {
        var error = await Assert.ThrowsAsync<KubeApiException>(write);
        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
    }

    [Fact]
    public async Task ExtractEditReapplyKeepsOtherManagersAndStatusIndependent()
    {
        var client = new InMemoryFakeClient();
        var schema = BuiltInSmdSchema.Parser.GetType("io.k8s.api.apps.v1.Deployment");
        static DeploymentApplyConfiguration Target() => DeploymentApplyConfiguration.Create("web", "ns");
        Task<V1Deployment> Read() => client.GetAsync<V1Deployment>(new("ns", "web"));
        var desired = Target().WithLabels(new Dictionary<string, string>
            { ["managed-by"] = "operator", ["shared"] = "yes", ["obsolete"] = "remove" })
            .WithSpec(new() { Template = new() { Spec = new() { Containers = [new() { Name = "app", Image = "v1" }] } } });
        await client.ApplyAsync(desired, new() { FieldManager = "operator" });
        await client.ApplyAsync(Target().WithSpec(new() { Replicas = 3 })
            .WithLabels(new Dictionary<string, string> { ["shared"] = "yes" }), new() { FieldManager = "hpa" });
        var live = await Read();
        live.Metadata.Labels["team"] = "ops";
        await client.UpdateAsync(live, new() { FieldManager = "ops" });
        var edit = ManagedFieldsExtractor.ExtractInto(await Read(), schema, "operator", new DeploymentApplyConfiguration());
        Assert.Null(edit.Spec!.Replicas);
        Assert.False(edit.Metadata!.Labels!.ContainsKey("team"));
        edit.WithName("web").WithNamespace("ns");
        edit.Metadata.Labels.Remove("shared");
        edit.Metadata.Labels.Remove("obsolete");
        Assert.Single(edit.Spec.Template!.Spec!.Containers!).Image = "v2";
        await client.ApplyAsync(edit, new() { FieldManager = "operator" });
        live = await Read();
        Assert.Equal("v2", Assert.Single(live.Spec.Template.Spec.Containers).Image);
        Assert.Equal("ops", live.Metadata.Labels["team"]);
        Assert.Equal("yes", live.Metadata.Labels["shared"]);
        Assert.False(live.Metadata.Labels.ContainsKey("obsolete"));
        Assert.Equal(3, live.Spec.Replicas);
        var scale = Target().WithSpec(new() { Replicas = 7 });
        await Conflict(() => client.ApplyAsync(scale, new() { FieldManager = "manual", Force = false }));
        await client.ApplyAsync(scale, new() { FieldManager = "manual", Force = true });
        await Conflict(() => client.ApplyAsync(Target().WithSpec(new() { Replicas = 3 }), new() { FieldManager = "hpa" }));
        await client.Status().ApplyAsync(Target().WithStatus(new() { ReadyReplicas = 5 }).WithSpec(new() { Replicas = 99 }),
            new() { FieldManager = "operator" });
        live = await Read();
        Assert.Equal(7, live.Spec.Replicas);
        var status = ManagedFieldsExtractor.ExtractInto(live, schema, "operator", new DeploymentApplyConfiguration(), "status");
        Assert.Null(status.Spec);
        Assert.Equal(5, status.Status!.ReadyReplicas);
        Assert.Contains(live.Metadata.ManagedFields, e => e.Manager == "ops" && e.Operation == "Update");
    }

    private const string Manifest = """
        apiVersion: apiextensions.k8s.io/v1
        kind: CustomResourceDefinition
        metadata:
          name: widgets.demo.io
        spec:
          group: demo.io
          names: {kind: Widget, plural: widgets}
          scope: Namespaced
          versions:
          - name: v1
            served: true
            storage: true
            subresources: {status: {}}
            schema:
              openAPIV3Schema:
                type: object
                properties:
                  status:
                    type: object
                    x-kubernetes-preserve-unknown-fields: true
                  spec:
                    type: object
                    properties:
                      endpoints:
                        type: array
                        x-kubernetes-list-type: map
                        x-kubernetes-list-map-keys: [name, protocol]
                        items:
                          type: object
                          properties:
                            name: {type: string}
                            protocol: {type: string, default: TCP}
                            port: {type: integer}
                      tags:
                        type: array
                        x-kubernetes-list-type: set
                        items: {type: string}
                      settings:
                        type: object
                        x-kubernetes-map-type: granular
                        additionalProperties: {type: string}
                      source:
                        type: object
                        properties:
                          type: {type: string}
                          secretKeyRef: {type: string}
                          configMapKeyRef: {type: string}
                        oneOf:
                        - required: [type, secretKeyRef]
                          properties: {type: {enum: [Secret]}}
                        - required: [type, configMapKeyRef]
                          properties: {type: {enum: [ConfigMap]}}
        """;

    private static V1CustomResourceDefinition Crd(string map = "granular") =>
        KubeYamlSerializer.Deserialize<V1CustomResourceDefinition>(Manifest.Replace("granular", map))!;

    private static UnstructuredObject Widget(string version = "v1") => UnstructuredObject.FromJson($$$"""
        {"apiVersion":"demo.io/{{{version}}}","kind":"Widget","metadata":{"name":"sample","namespace":"ns"}}
        """);

    private static async Task<UnstructuredObject> Apply(InMemoryFakeClient client, string owner, string spec,
        bool force = false, string version = "v1")
    {
        var obj = Widget(version);
        obj.Content["spec"] = JsonNode.Parse(spec);
        await client.ApplyAsync(ApplyConfiguration.FromUnstructured(obj), new() { FieldManager = owner, Force = force });
        return obj;
    }

    [Fact]
    public async Task VersionsSelectTheirOwnListMapAndStatusRules()
    {
        var client = InMemoryFakeClient.Builder().WithCrdYaml(Manifest + "\n" + """
              - name: v1alpha1
                served: true
                storage: false
                schema:
                  openAPIV3Schema:
                    type: object
                    properties:
                      status: {type: object}
                      spec:
                        type: object
                        properties:
                          tags: {type: array, x-kubernetes-list-type: atomic, items: {type: string}}
                          settings: {type: object, x-kubernetes-map-type: atomic, additionalProperties: {type: string}}
            """).Build();
        const string initial = """{"tags":["one"],"settings":{"a":"first"}}""";
        const string tags = """{"tags":["two"]}""";
        const string settings = """{"settings":{"b":"second"}}""";
        await Apply(client, "a", initial, version: "v1alpha1");
        await Apply(client, "a", initial);
        await Conflict(() => Apply(client, "b", tags, version: "v1alpha1"));
        await Conflict(() => Apply(client, "b", settings, version: "v1alpha1"));
        var result = await Apply(client, "b", """{"tags":["two"],"settings":{"b":"second"}}""");
        Assert.Equal(2, result.GetNestedArray("spec", "tags")!.Count);
        Assert.Equal("first", result.GetNestedString("spec", "settings", "a"));

        async Task<UnstructuredObject> WriteStatus(string version)
        {
            var obj = Widget(version);
            obj.Content["status"] = new JsonObject { ["ready"] = true };
            await client.ApplyAsync(ApplyConfiguration.FromUnstructured(obj), new() { FieldManager = "writer" });
            return obj;
        }
        Assert.True((await WriteStatus("v1alpha1")).GetNestedBool("status", "ready"));
        var stable = await WriteStatus("v1");
        Assert.True(stable.Content.ContainsKey("status"));
        Assert.Null(stable.Content["status"]);
    }

    [KubebuilderResource(Group = "demo.io", Version = "v1", Kind = "Tree")]
    public sealed class Tree : CustomResource<TreeNode>;

    public sealed class TreeNode
    {
        public string? Name { get; set; }
        public string? Value { get; set; }
        [KubebuilderValidation(ListType = "map", ListMapKeys = ["name"])]
        public List<TreeNode>? Children { get; set; }
    }

    [Fact]
    public async Task RecursiveContractMergesConflictsAndPrunesNestedChildren()
    {
        var client = new InMemoryFakeClient(new Scheme().AddKnownType<Tree>());
        var tree = new Tree { Metadata = new() { Name = "tree", NamespaceProperty = "ns" } };
        Task Write(string manager, string children) => client.PatchAsync(tree, new ApplyPatch($$$"""
            {"spec":{"children":[{"name":"branch","children":{{{children}}}}]}}
            """) { FieldManager = manager });
        List<TreeNode> Leaves() => Assert.Single(tree.Spec.Children!).Children!;
        await Write("a", """[{"name":"left","value":"a"}]""");
        await Write("b", """[{"name":"right","value":"b"}]""");
        Assert.Equal(["left", "right"], Leaves().Select(n => n.Name));
        await Conflict(() => Write("b", """[{"name":"left","value":"other"}]"""));
        await Write("a", "[]");
        Assert.Equal("right", Assert.Single(Leaves()).Name);
        Assert.Equal("b", Assert.Single(Leaves()).Value);
    }

    [Theory]
    [InlineData("{x-kubernetes-int-or-string: true, anyOf: [{type: integer}, {type: string}]}")]
    [InlineData("{type: string, x-kubernetes-int-or-string: true}")]
    [InlineData("{type: string, format: int-or-string}")]
    public async Task IntOrStringIsOneScalarWithTransferableOwnership(string schema)
    {
        var manifest = Manifest.Replace("port: {type: integer}", "port: " + schema);
        var client = InMemoryFakeClient.Builder().WithCrdYaml(manifest).Build();
        Task<UnstructuredObject> Port(string manager, string port, bool force = false) =>
            Apply(client, manager, $$"""{"endpoints":[{"name":"web","port":{{port}}}]}""", force);
        await Port("a", "80");
        await Conflict(() => Port("b", "\"http\""));
        var result = await Port("b", "\"http\"", true);
        Assert.Equal("http", Assert.Single(result.GetNestedArray("spec", "endpoints")!)!["port"]!.GetValue<string>());
        await Conflict(() => Port("a", "80"));
        foreach (var invalid in new[] { "{}", "[]" })
        {
            var error = await Assert.ThrowsAsync<KubeApiException>(() => Port("a", invalid, true));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, error.StatusCode);
        }
    }

    [Theory]
    [InlineData("x-kubernetes-preserve-unknown-fields: true", "x-kubernetes-preserve-unknown-fields: bad")]
    [InlineData("port: {type: integer}", "port: {x-kubernetes-int-or-string: 1}")]
    [InlineData("additionalProperties: {type: string}", "additionalProperties: wrong")]
    [InlineData("x-kubernetes-list-type: set", "x-kubernetes-list-type: 123")]
    [InlineData("x-kubernetes-list-map-keys: [name, protocol]", "x-kubernetes-list-map-keys: [1]")]
    [InlineData("x-kubernetes-map-type: granular", "x-kubernetes-map-type: false")]
    [InlineData("x-kubernetes-map-type: granular", "x-kubernetes-unions: [{discriminator: 1, fields-to-discriminateBy: {a: A}}]")]
    [InlineData("x-kubernetes-map-type: granular", "x-kubernetes-unions: [{fields-to-discriminateBy: {a: 1}}]")]
    [InlineData("required: [type, secretKeyRef]", "required: [type, null]")]
    [InlineData("enum: [ConfigMap]", "enum: [Secret]")]
    public void MalformedSchemaIsInvalid(string original, string replacement)
    {
        var error = Assert.Throws<KubeApiException>(() =>
            InMemoryFakeClient.Builder().WithCrdYaml(Manifest.Replace(original, replacement)).Build());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, error.StatusCode);
    }

    [Fact]
    public async Task DryRunCrdWritesDoNotInstallReplaceOrRemoveSchemas()
    {
        var client = new InMemoryFakeClient();
        await client.CreateAsync(Crd(), new() { DryRun = ["All"] });
        const string first = """{"tags":["one"]}""";
        const string second = """{"tags":["two"]}""";
        await Apply(client, "a", first);
        await Conflict(() => Apply(client, "b", second));
        var crd = Crd();
        await client.CreateAsync(crd);
        await client.PatchAsync(crd, new RawPatch(PatchType.JsonPatch, """
            [{"op":"replace","path":"/spec/versions/0/schema/openAPIV3Schema/properties/spec/properties/tags/x-kubernetes-list-type","value":"atomic"}]
            """), new() { DryRun = ["All"] });
        Assert.Equal("atomic", crd.Spec.Versions[0].Schema.OpenAPIV3Schema.Properties["spec"].Properties["tags"].XKubernetesListType);
        await Apply(client, "a", first);
        Assert.Equal(2, (await Apply(client, "b", second)).GetNestedArray("spec", "tags")!.Count);
        await client.DeleteAsync(crd, new() { DryRun = ["All"] });
        var result = await Apply(client, "c", """{"tags":["three"]}""");
        Assert.Equal(3, result.GetNestedArray("spec", "tags")!.Count);
    }

    [Fact]
    public async Task TypedAssociativeListsOwnEntriesWithoutListMembership()
    {
        var gvk = new GroupVersionKind("example.io", "v1", "ListWidget");
        var client = new InMemoryFakeClient(new Scheme().AddKnownType<FakeApplyTests.ListWidget>(gvk));
        var obj = new FakeApplyTests.ListWidget { Metadata = new() { Name = "w", NamespaceProperty = "ns" } };
        await client.PatchAsync(obj, new ApplyPatch("""
            {"spec":{"items":[{"id":"x","value":"first"}],"tags":["one"]}}
            """) { FieldManager = "owner" });
        var fields = SmdUpdater.ReadFields(Assert.Single(obj.Metadata.ManagedFields)).ToJsonObject()["f:spec"]!;
        Assert.NotNull(fields["."]);
        Assert.Equal("""k:{"id":"x"}""", Assert.Single(fields["f:items"]!.AsObject()).Key);
        Assert.Equal("v:\"one\"", Assert.Single(fields["f:tags"]!.AsObject()).Key);
    }

    [Fact]
    public async Task StatusSubresourceDoesNotInjectUndeclaredStatusOnMainApply()
    {
        var crd = Crd();
        crd.Spec.Versions[0].Schema.OpenAPIV3Schema.Properties.Remove("status");
        var client = InMemoryFakeClient.Builder().WithCrdSchemas(crd).Build();
        var created = await Apply(client, "owner", """{"tags":["first"]}""");
        Assert.False(created.Content.ContainsKey("status"));
        var updated = Widget();
        updated.Content["spec"] = JsonNode.Parse("""{"tags":["second"]}""");
        updated.Content["status"] = new JsonObject { ["ready"] = true };
        await client.ApplyAsync(ApplyConfiguration.FromUnstructured(updated), new() { FieldManager = "owner" });
        Assert.False(updated.Content.ContainsKey("status"));
        Assert.Equal("second", Assert.Single(updated.GetNestedArray("spec", "tags")!)!.ToString());
    }

    [Theory]
    [InlineData("yaml")]
    [InlineData("object")]
    [InlineData("seed")]
    [InlineData("list")]
    [InlineData("create")]
    public async Task MapKeysUseElementDefaultsAndSetsRetainSharedValues(string source)
    {
        var builder = InMemoryFakeClient.Builder();
        var client = source switch
        {
            "yaml" => builder.WithCrdYaml(Manifest).Build(),
            "object" => builder.WithCrdSchemas(Crd()).Build(),
            "seed" => builder.WithObjects(Crd()).Build(),
            "list" => builder.WithLists(new V1CustomResourceDefinitionList { Items = [Crd()] }).Build(),
            _ => builder.Build()
        };
        if (source == "create") await client.CreateAsync(Crd());
        await Apply(client, "a", """{"endpoints":[{"name":"web","port":80}],"tags":["left","shared"]}""");
        var result = await Apply(client, "b", """{"endpoints":[{"name":"api","port":42}],"tags":["right","shared"]}""");
        Assert.Equal(2, result.GetNestedArray("spec", "endpoints")!.Count);
        Assert.Equal(3, result.GetNestedArray("spec", "tags")!.Count);
        await Conflict(() => Apply(client, "b", """{"endpoints":[{"name":"web","protocol":"TCP","port":81}]}"""));
        result = await Apply(client, "a", "{}");
        Assert.Equal("api", Assert.Single(result.GetNestedArray("spec", "endpoints")!)!["name"]!.ToString());
        Assert.Equal(["right", "shared"], result.GetNestedArray("spec", "tags")!.Select(t => t!.ToString()));
    }

    [Fact]
    public async Task CommittedCrdUpdateReconcilesGranularOwnersAndDeletionRestoresDeducedLists()
    {
        var client = InMemoryFakeClient.Builder().WithObjects(Crd()).Build();
        await Apply(client, "a", """{"settings":{"a":"one"}}""");
        var crd = await client.GetAsync<V1CustomResourceDefinition>(new("", "widgets.demo.io"));
        crd.Spec = Crd("atomic").Spec;
        var version = crd.Metadata.ResourceVersion;
        await client.UpdateAsync(crd, new() { DryRun = ["All"] });
        var result = await Apply(client, "b", """{"settings":{"b":"two"}}""");
        Assert.Equal("one", result.GetNestedString("spec", "settings", "a"));
        crd.Metadata.ResourceVersion = version;
        await client.UpdateAsync(crd);
        const string replacement = """{"settings":{"c":"three"}}""";
        await Conflict(() => Apply(client, "c", replacement));
        result = await Apply(client, "c", replacement, true);
        Assert.Single(result.Content["spec"]!["settings"]!.AsObject());
        await client.DeleteAsync(crd);
        await Apply(client, "c", """{"tags":["a"]}""");
        await Conflict(() => Apply(client, "d", """{"tags":["b"]}"""));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscriminatorChangeDropsTheOldMemberAndRequiresOwnership(bool useExtension)
    {
        var manifest = useExtension ? Manifest[..Manifest.IndexOf("oneOf:", StringComparison.Ordinal)] +
            "x-kubernetes-unions: [{discriminator: type, fields-to-discriminateBy: {secretKeyRef: Secret, configMapKeyRef: ConfigMap}}]"
            : Manifest;
        var client = InMemoryFakeClient.Builder().WithCrdYaml(manifest).Build();
        const string secret = """{"source":{"type":"Secret","secretKeyRef":"secret"}}""";
        const string config = """{"source":{"type":"ConfigMap","configMapKeyRef":"cfg"}}""";
        await Apply(client, "a", secret);
        var result = await Apply(client, "a", config);
        Assert.Null(result.GetNestedNode("spec", "source", "secretKeyRef"));
        Assert.Equal("cfg", result.GetNestedString("spec", "source", "configMapKeyRef"));
        await Conflict(() => Apply(client, "b", secret));
        result = await Apply(client, "b", secret, true);
        Assert.Null(result.GetNestedNode("spec", "source", "configMapKeyRef"));
        Assert.Equal("secret", result.GetNestedString("spec", "source", "secretKeyRef"));
    }

    [Fact]
    public async Task CrdStatusPreservesOpenContentAndCannotClaimSpec()
    {
        var client = InMemoryFakeClient.Builder().WithCrdSchemas(Crd()).Build();
        await Apply(client, "owner", """{"settings":{"x":"first"}}""");
        async Task<UnstructuredObject> Status(string owner, string payload)
        {
            var obj = UnstructuredObject.FromJson("""
                {"apiVersion":"demo.io/v1","kind":"Widget","metadata":{"name":"sample","namespace":"ns"},
                 "spec":{"settings":{"x":"ignored"}}}
                """);
            obj.Content["status"] = JsonNode.Parse(payload);
            await client.Status().ApplyAsync(ApplyConfiguration.FromUnstructured(obj), new() { FieldManager = owner });
            return obj;
        }
        await Status("a", """{"details":{"count":3}}""");
        await Conflict(() => Status("b", """{"details":{"count":4}}"""));
        var result = await Status("b", """{"details":{"ready":true}}""");
        Assert.Equal(3, result.GetNestedInt64("status", "details", "count"));
        Assert.Equal("first", result.GetNestedString("spec", "settings", "x"));
        Assert.All(result.Metadata.ManagedFields.Where(e => e.Subresource == "status"), entry =>
            Assert.All(SmdUpdater.ReadFields(entry), path => Assert.Equal("status", path[0].FieldName)));
    }

    [Theory]
    [InlineData("""{"endpoints":[{"port":"invalid"}]}""")]
    [InlineData("""{"endpoints":[{"name":"x"},{"name":"x","protocol":"TCP"}]}""")]
    [InlineData("""{"tags":["a","a"]}""")]
    [InlineData("""{"source":{"secretKeyRef":"a","configMapKeyRef":"b"}}""")]
    public async Task InvalidCrdIntentCannotCommitOrTransferOwnership(string invalid)
    {
        var client = InMemoryFakeClient.Builder().WithCrdYaml(Manifest).Build();
        var before = await Apply(client, "owner", """{"settings":{"key":"value"}}""");
        var error = await Assert.ThrowsAsync<KubeApiException>(() => Apply(client, "other", invalid, true));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, error.StatusCode);
        var after = Assert.Single(await client.ListAsync(before.GroupVersionKind));
        Assert.Equal(before.ResourceVersion, after.ResourceVersion);
        Assert.Equal("owner", Assert.Single(after.Metadata.ManagedFields).Manager);
    }

    [Fact]
    public async Task TypedAtomicStructAndDictionaryAreReplacedAsWholeFields()
    {
        var gvk = new GroupVersionKind("example.io", "v1", "ListWidget");
        var client = new InMemoryFakeClient(new Scheme().AddKnownType<FakeApplyTests.ListWidget>(gvk));
        var obj = new FakeApplyTests.ListWidget { Metadata = new() { NamespaceProperty = "ns", Name = "w" } };
        const string initial = """{"spec":{"choice":{"id":"x"},"settings":{"a":"1"}}}""";
        const string change = """{"spec":{"choice":{"value":"v"},"settings":{"b":"2"}}}""";
        await client.PatchAsync(obj, new ApplyPatch(initial) { FieldManager = "a" });
        await Conflict(() => client.PatchAsync(obj, new ApplyPatch(change) { FieldManager = "b" }));
        await client.PatchAsync(obj, new ApplyPatch(change) { FieldManager = "b" }, new() { Force = true });
        Assert.Null(obj.Spec.Choice!.Id);
        Assert.Equal("b", Assert.Single(obj.Spec.Settings!).Key);
        var owner = Assert.Single(obj.Metadata.ManagedFields, e => e.Manager == "b");
        var fields = SmdUpdater.ReadFields(owner).ToJsonObject()["f:spec"]!;
        Assert.Empty(fields["f:choice"]!.AsObject());
        Assert.Empty(fields["f:settings"]!.AsObject());
    }

    [Fact]
    public async Task ExplicitCrdOverridesTypedListMarkerOnlyForTheRegisteredClient()
    {
        var gvk = new GroupVersionKind("example.io", "v1", "ListWidget");
        var scheme = new Scheme().AddKnownType<FakeApplyTests.ListWidget>(gvk);
        var client = InMemoryFakeClient.Builder().WithScheme(scheme).WithCrdYaml("""
            apiVersion: apiextensions.k8s.io/v1
            kind: CustomResourceDefinition
            spec:
              group: example.io
              names: {kind: ListWidget}
              versions:
              - name: v1
                schema:
                  openAPIV3Schema:
                    type: object
                    properties:
                      spec:
                        type: object
                        properties:
                          tags: {type: array, x-kubernetes-list-type: atomic, items: {type: string}}
            """).Build();
        static FakeApplyTests.ListWidget Target() => new() { Metadata = new() { Name = "w", NamespaceProperty = "ns" } };
        var initial = new ApplyPatch("""{"spec":{"tags":["one"]}}""") { FieldManager = "a" };
        var additional = new ApplyPatch("""{"spec":{"tags":["two"]}}""") { FieldManager = "b" };
        await client.PatchAsync(Target(), initial);
        await Conflict(() => client.PatchAsync(Target(), additional));
        var other = new InMemoryFakeClient(scheme);
        var obj = Target();
        await other.PatchAsync(obj, initial);
        await other.PatchAsync(obj, additional);
        Assert.Equal(["one", "two"], obj.Spec.Tags);
    }

    [Fact]
    public async Task CrdRootUsesObjectMetaSetOwnershipAndStripsServerFields()
    {
        var client = InMemoryFakeClient.Builder().WithCrdYaml(Manifest).Build();
        async Task<UnstructuredObject> FinalizeAs(string owner)
        {
            var obj = UnstructuredObject.FromJson("""
                {"apiVersion":"demo.io/v1","kind":"Widget","metadata":{"name":"sample","namespace":"ns"}}
                """);
            obj.Content["metadata"]!["finalizers"] = new JsonArray("demo.io/" + owner);
            await client.ApplyAsync(ApplyConfiguration.FromUnstructured(obj), new() { FieldManager = owner });
            return obj;
        }

        await FinalizeAs("a");
        var result = await FinalizeAs("b");
        Assert.Equal(["demo.io/a", "demo.io/b"], result.Metadata.Finalizers);
        Assert.Equal(2, result.Metadata.ManagedFields.Count);
        foreach (var entry in result.Metadata.ManagedFields)
        {
            var meta = SmdUpdater.ReadFields(entry).ToJsonObject()["f:metadata"]!.AsObject();
            Assert.Equal("f:finalizers", Assert.Single(meta).Key);
        }
    }
}
