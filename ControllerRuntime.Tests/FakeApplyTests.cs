using System.Net;
using System.Text.Json.Nodes;
using ControllerRuntime.Client;
using k8s.Models;
using KubeMachinery.Annotations;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed class FakeApplyTests
{
    private static V1Deployment Deployment() => new() { Metadata = new() { Name = "web", NamespaceProperty = "ns" } };
    private static ApplyPatch Apply(string manager, string json) => new(json) { FieldManager = manager };

    private static async Task Invalid(Func<Task> action) =>
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Assert.ThrowsAsync<KubeApiException>(action)).StatusCode);

    private static async Task Conflict(Func<Task> action) =>
        Assert.Equal(HttpStatusCode.Conflict, (await Assert.ThrowsAsync<KubeApiException>(action)).StatusCode);

    [Theory]
    [InlineData("""{"Spec":{"replicas":2}}""")]
    [InlineData("""{"spec":{"Replicas":2}}""")]
    public async Task EmptySchemeStillValidatesRawDeployment(string json)
    {
        var parent = Deployment();
        var client = InMemoryFakeClient.Builder().WithScheme(new()).WithObjects(parent).Build();
        await client.SubResource("scale").PatchAsync(parent, Apply("a", """{"spec":{"replicas":7}}"""));
        var raw = Assert.Single(await client.ListAsync(new GroupVersionKind("apps", "v1", "Deployment")));
        await Invalid(() => client.PatchAsync(raw, Apply("b", json)));
        Assert.Equal(7, (await client.GetAsync<V1Deployment>(new("ns", "web"))).Spec.Replicas);
    }

    [Fact]
    public async Task FirstTypedReadIgnoresWrongCaseAndRegistersSchemaForRawWrites()
    {
        var raw = UnstructuredObject.FromJson("""
            {"apiVersion":"apps.example.io/v1","kind":"Widget","metadata":{"name":"w","namespace":"ns"},
             "spec":{"replicas":7,"Replicas":2},"Spec":{"replicas":4}}
            """);
        var client = InMemoryFakeClient.Builder().WithScheme(new()).WithObjects(raw).Build();
        Assert.Equal(7, (await client.GetAsync<WidgetV1>(new("ns", "w"))).Spec.Replicas);
        Assert.Equal(7, Assert.Single(await client.ListAsync<WidgetV1>()).Spec.Replicas);
        await Invalid(() => client.UpdateAsync(raw));
    }

    [Fact]
    public async Task ContainerFieldsMergeTransferAndPruneIndependently()
    {
        var client = new InMemoryFakeClient();
        var obj = Deployment();
        Task Containers(string manager, string items, bool force = false) =>
            client.PatchAsync(obj, Apply(manager, """{"spec":{"template":{"spec":{"containers":[""" + items + "]}}}}"),
                new() { Force = force });
        V1Container Web() => obj.Spec.Template.Spec.Containers.Single(c => c.Name == "web");
        const string sidecar = """{"name":"sidecar","image":"side"}""";
        const string env = """{"name":"web","env":[{"name":"MODE","value":"dev"}]}""";
        const string changed = """{"name":"web","image":"v2"}""";
        await Containers("a", """{"name":"web","image":"v1"}""");
        await Containers("b", sidecar);
        Assert.Equal(2, obj.Spec.Template.Spec.Containers.Count);
        await Containers("b", sidecar + "," + env);
        Assert.Equal("v1", Web().Image);
        Assert.Equal("dev", Assert.Single(Web().Env).Value);
        await Conflict(() => Containers("c", changed));
        await Containers("c", changed, true);
        Assert.Equal("v2", Web().Image);
        Assert.Equal("dev", Assert.Single(Web().Env).Value);
        Assert.Equal(2, obj.Spec.Template.Spec.Containers.Count);
        await Conflict(() => Containers("a", """{"name":"web","image":"v3"}"""));
        await Containers("b", sidecar);
        Assert.Empty(Web().Env ?? []);
        await Containers("a", "");
        Assert.Equal("v2", Web().Image);
        await Containers("c", "");
        Assert.Equal("sidecar", Assert.Single(obj.Spec.Template.Spec.Containers).Name);
    }

    [Fact]
    public void SeedRejectsMissingManagedFieldsApiVersion()
    {
        var obj = Deployment();
        obj.Metadata.ManagedFields = [new() { Manager = "a", Operation = "Apply", FieldsType = "FieldsV1",
            FieldsV1 = JsonNode.Parse("""{"f:spec":{"f:replicas":{}}}""") }];
        Assert.Throws<KubeApiException>(() => InMemoryFakeClient.Builder().WithObjects(obj).Build());
    }

    [Fact]
    public async Task ApplyUidIsAPreconditionAndCreateIgnoresVersionAndStatus()
    {
        var obj = Deployment();
        var client = new InMemoryFakeClient(new Scheme());
        var mismatch = Apply("a", """{"metadata":{"uid":"123"}}""");
        await Conflict(() => client.PatchAsync(obj, mismatch));
        Assert.Empty(await client.ListAsync<V1Deployment>());
        await client.PatchAsync(obj, Apply("a", """{"metadata":{"resourceVersion":"123"},"status":{"replicas":3}}"""));
        Assert.NotEqual("123", obj.Metadata.ResourceVersion);
        Assert.Null(obj.Status);
        await Conflict(() => client.PatchAsync(obj, mismatch));
    }

    [Theory]
    [InlineData("\0")]
    [InlineData("a\tb")]
    [InlineData("a\u007f")]
    [InlineData("a\u00a0")]
    [InlineData("a\u200b")]
    public async Task InvalidManagerRejectedAcrossWrites(string name)
    {
        var obj = Deployment();
        var client = new InMemoryFakeClient();
        await Invalid(() => client.PatchAsync(obj, Apply(name, "{}")));
        await Invalid(() => client.CreateAsync(obj, new() { FieldManager = name }));
        await client.CreateAsync(obj);
        await Invalid(() => client.UpdateAsync(obj, new() { FieldManager = name }));
        await Invalid(() => client.Status().PatchAsync(obj, new RawPatch(PatchType.MergePatch, "{}"),
            new() { FieldManager = name }));
    }

    [KubebuilderResource(Group = "example.io", Version = "v1", Kind = "ListWidget")]
    public sealed class ListWidget : CustomResource<ListSpec>;

    public sealed class ListSpec
    {
        [KubebuilderValidation(ListType = "map", ListMapKeys = ["id"])]
        public List<Item>? Items { get; set; }
        [KubebuilderValidation(ListType = "set")]
        public List<string>? Tags { get; set; }
        [KubebuilderValidation(ListType = "atomic")]
        public List<string>? Atomic { get; set; }
        public List<string>? Unmarked { get; set; }
        [KubebuilderValidation(MapType = "atomic")]
        public Dictionary<string, string>? Settings { get; set; }
        [KubebuilderValidation(StructType = "atomic")]
        public Item? Choice { get; set; }
    }

    public sealed class Item
    {
        public string? Id { get; set; }
        public string? Value { get; set; }
    }

    [Fact]
    public async Task GeneratedCrdPropertiesControlListSemantics()
    {
        var obj = new ListWidget { Metadata = new() { Name = "w", NamespaceProperty = "ns" } };
        var client = new InMemoryFakeClient(new Scheme());
        await client.PatchAsync(obj, Apply("a", """
            {"spec":{"items":[{"id":"x","value":"first"}],"tags":["one","both"],"atomic":["one"],"unmarked":["a"]}}
            """));
        var raw = Assert.Single(await client.ListAsync(new GroupVersionKind("example.io", "v1", "ListWidget")));
        await client.PatchAsync(raw, Apply("b", """
            {"spec":{"items":[{"id":"y","value":"second"}],"tags":["two","both"]}}
            """));
        await Conflict(() => client.PatchAsync(raw, Apply("b", """{"spec":{"atomic":["two"]}}""")));
        await Conflict(() => client.PatchAsync(raw, Apply("b", """{"spec":{"unmarked":["b"]}}""")));
        var spec = Assert.Single(await client.ListAsync<ListWidget>()).Spec;
        Assert.Equal(["x", "y"], spec.Items!.Select(i => i.Id));
        Assert.Equal(["one", "two", "both"], spec.Tags);
        await client.PatchAsync(obj, Apply("a", "{}"));
        Assert.Equal("y", Assert.Single(obj.Spec.Items!).Id);
        Assert.Equal(["two", "both"], obj.Spec.Tags);
        await Invalid(() => client.PatchAsync(raw, Apply("b", """{"spec":{"items":[{"id":"x"},{"id":"x"}]}}""")));
    }

    [Fact]
    public async Task ServicePortsDefaultTcpAndFinalizersUseSetOwnership()
    {
        var service = new V1Service { Metadata = new() { Name = "web", NamespaceProperty = "ns" } };
        var client = new InMemoryFakeClient();
        await client.PatchAsync(service, Apply("a", """
            {"metadata":{"finalizers":["a"]},"spec":{"ports":[{"port":80,"name":"http"}]}}
            """));
        await client.PatchAsync(service, Apply("b", """
            {"metadata":{"finalizers":["b"]},"spec":{"ports":[{"port":80,"protocol":"UDP","name":"udp"}]}}
            """));
        await Conflict(() => client.PatchAsync(service, Apply("c", """
            {"spec":{"ports":[{"port":80,"protocol":"TCP","name":"other"}]}}
            """)));
        Assert.Equal(2, service.Spec.Ports.Count);
        Assert.Equal(["a", "b"], service.Metadata.Finalizers);
        var raw = Assert.Single(await client.ListAsync(new GroupVersionKind("", "v1", "Service")));
        var tree = raw.GetNestedArray("metadata", "managedFields")![0]!["fieldsV1"]!;
        Assert.NotNull(tree["f:metadata"]!["f:finalizers"]!["v:\"a\""]);
        Assert.NotNull(tree["f:spec"]!["f:ports"]!["k:{\"port\":80,\"protocol\":\"TCP\"}"]!["f:name"]);
        await client.PatchAsync(service, Apply("a", "{}"));
        Assert.Equal("udp", Assert.Single(service.Spec.Ports).Name);
        Assert.Equal("b", Assert.Single(service.Metadata.Finalizers));
    }

    [Fact]
    public async Task StatusConditionsAreKeyedByType()
    {
        var parent = Deployment();
        var client = InMemoryFakeClient.Builder().WithObjects(parent).Build();
        await client.Status().PatchAsync(parent, Apply("a", """{"status":{"conditions":[{"type":"Ready","status":"True"}]}}"""));
        await client.Status().PatchAsync(parent, Apply("b", """{"status":{"conditions":[{"type":"Other","status":"False"}]}}"""));
        Assert.Equal(2, parent.Status.Conditions.Count);
        await Conflict(() => client.Status().PatchAsync(parent, Apply("b",
            """{"status":{"conditions":[{"type":"Ready","status":"False"}]}}""")));
    }

    [Theory]
    [InlineData("operation", "\"Replace\"")]
    [InlineData("fieldsType", "\"FieldsV2\"")]
    [InlineData("apiVersion", "\"\"")]
    [InlineData("manager", "\"bad\\u0000\"")]
    [InlineData("manager", "\"\"")]
    [InlineData("fieldsV1", "42")]
    [InlineData("fieldsV1", "[]")]
    [InlineData("fieldsV1", """{"f:spec":42}""")]
    [InlineData("fieldsV1", """{"k:invalid":{}}""")]
    public async Task MalformedManagedFieldsRejectTheEntireWrite(string property, string value)
    {
        var raw = UnstructuredObject.FromJson("""
            {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"web","namespace":"ns",
             "managedFields":[{"manager":"a","operation":"Apply","apiVersion":"apps/v1","fieldsType":"FieldsV1",
             "fieldsV1":{"f:spec":{"f:replicas":{}}}}]},"spec":{"replicas":1}}
            """);
        var entries = raw.GetNestedArray("metadata", "managedFields")!;
        entries[0]![property] = JsonNode.Parse(value);
        raw.SetNestedValue(entries, "metadata", "managedFields");
        Assert.Throws<KubeApiException>(() => InMemoryFakeClient.Builder().WithObjects(raw).Build());
        var client = new InMemoryFakeClient();
        await Invalid(() => client.CreateAsync(raw));
        var obj = Deployment();
        await client.CreateAsync(obj);
        raw.Metadata.ResourceVersion = obj.Metadata.ResourceVersion;
        await Invalid(() => client.UpdateAsync(raw));
        var patch = """{"metadata":{"managedFields":""" + entries.ToJsonString() + "}}";
        await Invalid(() => client.PatchAsync(obj, new RawPatch(PatchType.MergePatch, patch)));
        await Invalid(() => client.PatchAsync(obj, Apply("b", patch)));
        Assert.Equal(obj.Metadata.ResourceVersion, Assert.Single(await client.ListAsync<V1Deployment>()).Metadata.ResourceVersion);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitManagerMigrationChangesOwnershipAndScaleCannotReplaceIt(bool patch)
    {
        var obj = Deployment();
        obj.Spec = new() { Replicas = 3 };
        var client = new InMemoryFakeClient();
        await client.CreateAsync(obj, new() { FieldManager = "initial" });
        var diff = new MergeFromPatch(obj);
        var owner = Assert.Single(obj.Metadata.ManagedFields);
        owner.Manager = "migrated";
        owner.Operation = "Apply";
        if (patch) await client.PatchAsync(obj, diff);
        else await client.UpdateAsync(obj);
        var scale = client.SubResource("scale");
        var body = await scale.GetAsync<V1Deployment, V1Scale>(obj);
        body.Metadata.ManagedFields = [new() { Manager = "sneaky", Operation = "Update", ApiVersion = "autoscaling/v1",
            FieldsType = "FieldsV1", FieldsV1 = JsonNode.Parse("""{"f:spec":{"f:replicas":{}}}""") }];
        await scale.UpdateAsync(obj, body);
        var stored = Assert.Single(await client.ListAsync<V1Deployment>());
        Assert.Equal("migrated", Assert.Single(stored.Metadata.ManagedFields).Manager);
        await Conflict(() => client.PatchAsync(obj, Apply("initial", """{"spec":{"replicas":4}}""")));
        await client.PatchAsync(obj, Apply("migrated", """{"spec":{"replicas":4}}"""));
        Assert.Equal(4, obj.Spec.Replicas);
    }

    [Fact]
    public async Task ManagerLengthCountsUtf8BytesAndAllowsPrintableSpace()
    {
        var obj = Deployment();
        var client = new InMemoryFakeClient();
        var boundary = new string('界', 42) + " x";
        await client.PatchAsync(obj, Apply(boundary, """{"spec":{"replicas":1}}"""));
        Assert.Equal(boundary, Assert.Single(obj.Metadata.ManagedFields).Manager);
        await client.PatchAsync(obj, Apply(" ", """{"spec":{"replicas":1}}"""));
        await Invalid(() => client.PatchAsync(obj, Apply(boundary + "x", "{}")));
        await Invalid(() => client.PatchAsync(obj, Apply("a", "{}"), new() { FieldManager = "\n" }));
        await Invalid(() => client.SubResource("scale").UpdateAsync(obj, new V1Scale(), new() { FieldManager = "\ud800" }));
    }

    [Fact]
    public async Task ApiClientRejectsInvalidManagerBeforeDiscovery()
    {
        using var http = new HttpClient(new NoRequests());
        using var client = new KubernetesApiClient(http, new Uri("https://kube.mock"), new Scheme());
        var obj = Deployment();
        await Invalid(() => client.CreateAsync(obj, new() { FieldManager = "\0" }));
        await Invalid(() => client.UpdateAsync(obj, new() { FieldManager = "\r" }));
        await Invalid(() => client.PatchAsync(obj, Apply(new string('x', 129), "{}")));
        await Invalid(() => client.Status().PatchAsync(obj, Apply("x", "{}"), new() { FieldManager = "\t" }));
        await Invalid(() => client.SubResource("scale").UpdateAsync(obj, new V1Scale(), new() { FieldManager = "\ue000" }));
    }

    private sealed class NoRequests : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            throw new InvalidOperationException("Unexpected HTTP request.");
    }

    [Fact]
    public async Task SeededNestedItemOwnershipSurvivesUpdatesAndOmission()
    {
        var pod = new V1Pod { Metadata = new() { Name = "web", NamespaceProperty = "ns" } };
        var original = new InMemoryFakeClient();
        await original.PatchAsync(pod, Apply("a", """
            {"spec":{"containers":[{"name":"web","env":[{"name":"A","value":"a"}],
              "ports":[{"containerPort":80,"name":"http"}]}]}}
            """));
        var client = InMemoryFakeClient.Builder().WithObjects(pod).Build();
        await client.PatchAsync(pod, Apply("b", """
            {"spec":{"containers":[{"name":"web","env":[{"name":"B","value":"b"}],
              "ports":[{"containerPort":80,"protocol":"UDP","name":"udp"}]}]}}
            """));
        var web = Assert.Single(pod.Spec.Containers);
        Assert.Equal(["a", "b"], web.Env.Select(item => item.Value));
        Assert.Equal(["http", "udp"], web.Ports.Select(item => item.Name));
        await Conflict(() => client.PatchAsync(pod, Apply("c", """
            {"spec":{"containers":[{"name":"web","ports":[{"containerPort":80,"protocol":"TCP","name":"new"}]}]}}
            """)));
        web.Env[1].Value = "updated";
        await client.UpdateAsync(pod, new() { FieldManager = "manual" });
        await Conflict(() => client.PatchAsync(pod, Apply("b", """
            {"spec":{"containers":[{"name":"web","env":[{"name":"B","value":"b"}]}]}}
            """)));
        await client.PatchAsync(pod, Apply("a", """{"spec":{"containers":[{"name":"web"}]}}"""));
        web = Assert.Single(pod.Spec.Containers);
        Assert.Equal("updated", Assert.Single(web.Env).Value);
        Assert.Equal("udp", Assert.Single(web.Ports).Name);
    }

    [Fact]
    public async Task UnstructuredBuiltInWithoutAnyTypedAccessStillUsesDefaultSchema()
    {
        var client = new InMemoryFakeClient(new Scheme());
        var raw = UnstructuredObject.FromJson("""
            {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"web","namespace":"ns"}}
            """);
        await Invalid(() => client.PatchAsync(raw, Apply("b", """{"spec":{"Replicas":2}}""")));
        await client.PatchAsync(raw, Apply("a", """{"spec":{"replicas":7}}"""));
        await Invalid(() => client.PatchAsync(raw, new RawPatch(PatchType.MergePatch, """{"Spec":{"replicas":2}}""")));
        Assert.Equal(7, Assert.Single(await client.ListAsync<V1Deployment>()).Spec.Replicas);
    }

    [Fact]
    public async Task ApplyCreatePreservesDeletionTimeAndChecksConfigMapUid()
    {
        var client = new InMemoryFakeClient();
        var obj = new V1ConfigMap { Metadata = new() { Name = "map", NamespaceProperty = "ns" } };
        var error = await Assert.ThrowsAsync<KubeApiException>(() =>
            client.PatchAsync(obj, Apply("a", """{"metadata":{"uid":"123"}}""")));
        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
        Assert.Contains("uid mismatch: the provided object specified uid 123, and no existing object was found", error.Message);
        await client.PatchAsync(obj, Apply("a", """
            {"metadata":{"deletionTimestamp":"1970-01-01T00:00:00Z","finalizers":["hold"]}}
            """));
        Assert.Equal(DateTime.UnixEpoch, obj.Metadata.DeletionTimestamp);
        var uid = obj.Metadata.Uid;
        await client.PatchAsync(obj, Apply("a", $$$"""
            {"metadata":{"uid":"{{{uid}}}","deletionTimestamp":"2000-01-01T00:00:00Z","finalizers":["hold"]}}
            """));
        Assert.Equal(DateTime.UnixEpoch, obj.Metadata.DeletionTimestamp);
        Assert.Equal(uid, Assert.Single(await client.ListAsync<V1ConfigMap>()).Metadata.Uid);
    }

    [Fact]
    public async Task SeededMapSelectorMatchesByKeyValuesRegardlessOfJsonFormatting()
    {
        var service = new V1Service
        {
            Metadata = new()
            {
                Name = "web", NamespaceProperty = "ns",
                ManagedFields = [new()
                {
                    Manager = "owner", Operation = "Apply", ApiVersion = "v1", FieldsType = "FieldsV1",
                    FieldsV1 = JsonNode.Parse("""
                        {"f:spec":{"f:ports":{"k:{\"protocol\": \"TCP\", \"port\": 80}":{"f:name":{}}}}}
                        """)
                }]
            },
            Spec = new() { Ports = [new() { Name = "http", Port = 80 }] }
        };
        var client = InMemoryFakeClient.Builder().WithObjects(service).Build();
        await Conflict(() => client.PatchAsync(service, Apply("other", """
            {"spec":{"ports":[{"port":80,"name":"other"}]}}
            """)));
    }

    private static V1Pod Pod() => new() { Metadata = new() { Name = "p", NamespaceProperty = "ns" } };

    [Fact]
    public async Task TopologySpreadMaxSkewIsOwnedWithinTheConstraint()
    {
        var pod = Pod();
        var client = new InMemoryFakeClient();
        const string config = """
            {"spec":{"topologySpreadConstraints":[{"topologyKey":"zone","whenUnsatisfiable":"DoNotSchedule","maxSkew":1}]}}
            """;
        await client.PatchAsync(pod, Apply("a", config));
        await Conflict(() => client.PatchAsync(pod, Apply("b", config.Replace(":1", ":2"))));
        await client.PatchAsync(pod, Apply("a", config.Replace(":1", ":2")));
        Assert.Equal(2, Assert.Single(pod.Spec.TopologySpreadConstraints).MaxSkew);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{".":{}}""")]
    public async Task ImportedOwnerReferenceOwnsTheEntireItem(string marker)
    {
        var pod = Pod();
        pod.Metadata.OwnerReferences = [new() { ApiVersion = "v1", Kind = "Pod", Name = "owner", Uid = "u", Controller = true }];
        pod.Metadata.ManagedFields = [new()
        {
            Manager = "a", Operation = "Apply", ApiVersion = "v1", FieldsType = "FieldsV1",
            FieldsV1 = JsonNode.Parse("""
                {"f:metadata":{"f:ownerReferences":{"k:{\"uid\":\"u\"}":MARKER}}}
                """.Replace("MARKER", marker))
        }];
        var client = InMemoryFakeClient.Builder().WithObjects(pod).Build();
        var change = Apply("b", """{"metadata":{"ownerReferences":[{"uid":"u","controller":false}]}}""");
        await Conflict(() => client.PatchAsync(pod, change));
        await client.PatchAsync(pod, change, new() { Force = true });
        var reference = Assert.Single(pod.Metadata.OwnerReferences);
        Assert.False(reference.Controller);
        Assert.Equal("", reference.Name);
        Assert.Equal("b", Assert.Single(pod.Metadata.ManagedFields).Manager);
        await client.PatchAsync(pod, Apply("b", "{}"));
        Assert.Empty(pod.Metadata.OwnerReferences ?? []);
    }

    [Fact]
    public async Task JobConditionsAreAtomic()
    {
        var job = new V1Job { Metadata = new() { Name = "job", NamespaceProperty = "ns" } };
        var client = InMemoryFakeClient.Builder().WithObjects(job).Build();
        await client.Status().PatchAsync(job, Apply("a", """{"status":{"conditions":[{"type":"Complete","status":"True"}]}}"""));
        await Conflict(() => client.Status().PatchAsync(job, Apply("b",
            """{"status":{"conditions":[{"type":"Failed","status":"True"}]}}""")));
    }

    [Fact]
    public async Task OmittedEmptyDirIsPrunedWhenVolumeSourceChanges()
    {
        var pod = Pod();
        var client = new InMemoryFakeClient();
        await client.PatchAsync(pod, Apply("a", """{"spec":{"volumes":[{"name":"data","emptyDir":{}}]}}"""));
        await client.PatchAsync(pod, Apply("a", """{"spec":{"volumes":[{"name":"data","secret":{"secretName":"mysecret"}}]}}"""));
        var volume = Assert.Single(pod.Spec.Volumes);
        Assert.Null(volume.EmptyDir);
        Assert.Equal("mysecret", volume.Secret.SecretName);
    }

    [Fact]
    public async Task ApplyObjectUidIsACreateAndUpdatePrecondition()
    {
        var cm = new V1ConfigMap { Metadata = new() { Name = "cm", NamespaceProperty = "ns", Uid = "123" } };
        var client = new InMemoryFakeClient();
        var patch = new ApplyPatch { FieldManager = "a" };
        await Conflict(() => client.PatchAsync(cm, patch));
        cm.Metadata.Uid = null;
        await client.PatchAsync(cm, patch);
        cm.Metadata.Uid = "123";
        await Conflict(() => client.PatchAsync(cm, patch));
    }

    [Fact]
    public async Task InitContainersFollowAppliedOrderAndInterleaveUnappliedItems()
    {
        var pod = Pod();
        var client = new InMemoryFakeClient();
        Task Set(string manager, params string[] names) => client.PatchAsync(pod, Apply(manager,
            """{"spec":{"initContainers":[""" + string.Join(",", names.Select(n => $$"""{"name":"{{n}}"}""")) + "]}}"));
        await Set("a", "one", "two");
        await Set("a", "two", "one");
        Assert.Equal(["two", "one"], pod.Spec.InitContainers.Select(c => c.Name));
        await Set("b", "left", "two", "middle", "one", "right");
        await Set("a", "one", "new", "two");
        Assert.Equal(["left", "middle", "one", "right", "new", "two"], pod.Spec.InitContainers.Select(c => c.Name));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData(null)]
    public async Task EmptySeedFieldSetCanAcquireOwnership(string? value)
    {
        var raw = UnstructuredObject.FromJson("""
            {"apiVersion":"v1","kind":"ConfigMap","metadata":{"name":"cm","namespace":"ns",
              "managedFields":[{"manager":"a","operation":"Apply","apiVersion":"v1","fieldsType":"FieldsV1"}]}}
            """);
        if (value is not null) raw.Content["metadata"]!["managedFields"]![0]!["fieldsV1"] = JsonNode.Parse(value);
        var client = InMemoryFakeClient.Builder().WithObjects(raw).Build();
        await client.PatchAsync(raw, Apply("a", """{"data":{"x":"1"}}"""));
        await Conflict(() => client.PatchAsync(raw, Apply("b", """{"data":{"x":"2"}}""")));
    }

    [Fact]
    public async Task AtomicCrdMapAndStructReplaceAsUnits()
    {
        var obj = new ListWidget { Metadata = new() { Name = "w", NamespaceProperty = "ns" } };
        var client = new InMemoryFakeClient();
        await client.PatchAsync(obj, Apply("a", """{"spec":{"settings":{"a":"1"},"choice":{"id":"x"}}}"""));
        await Conflict(() => client.PatchAsync(obj, Apply("b", """{"spec":{"settings":{"b":"2"}}}""")));
        await Conflict(() => client.PatchAsync(obj, Apply("b", """{"spec":{"choice":{"value":"v"}}}""")));
        await client.PatchAsync(obj, Apply("b", """{"spec":{"settings":{"b":"2"},"choice":{"value":"v"}}}"""), new() { Force = true });
        Assert.Null(obj.Spec.Choice!.Id);
        Assert.False(obj.Spec.Settings!.ContainsKey("a"));
    }

    [Fact]
    public async Task EmptyPointerStructIsSharedButEmptyCommandIsOmittedOnUpdate()
    {
        var pod = Pod();
        var client = new InMemoryFakeClient();
        const string config = """
            {"spec":{"containers":[{"name":"main","command":[]}],"volumes":[{"name":"data","emptyDir":{}}]}}
            """;
        const string keysOnly = """{"spec":{"containers":[{"name":"main"}],"volumes":[{"name":"data"}]}}""";
        await client.PatchAsync(pod, Apply("a", config));
        var raw = Assert.Single(await client.ListAsync(new GroupVersionKind("", "v1", "Pod")));
        var spec = raw.GetNestedArray("metadata", "managedFields")![0]!["fieldsV1"]!["f:spec"]!;
        var data = spec["f:volumes"]!["k:{\"name\":\"data\"}"]!;
        Assert.Empty(data["."]!.AsObject());
        Assert.Empty(data["f:emptyDir"]!.AsObject());
        Assert.Empty(spec["f:containers"]!["k:{\"name\":\"main\"}"]!["f:command"]!.AsObject());
        client = InMemoryFakeClient.Builder().WithObjects(pod).Build();
        await client.PatchAsync(pod, Apply("b", config));
        await client.PatchAsync(pod, Apply("a", keysOnly));
        Assert.NotNull(Assert.Single(pod.Spec.Volumes).EmptyDir);
        Assert.Null(Assert.Single(pod.Spec.Containers).Command);
        await client.PatchAsync(pod, Apply("a",
            """{"spec":{"containers":[{"name":"main","command":["run"]}]}}"""));
        Assert.Equal("run", Assert.Single(Assert.Single(pod.Spec.Containers).Command));
        await client.PatchAsync(pod, Apply("b", keysOnly));
        Assert.Null(Assert.Single(pod.Spec.Volumes).EmptyDir);
        Assert.Equal("run", Assert.Single(Assert.Single(pod.Spec.Containers).Command));
    }

    [Fact]
    public async Task SelectorMapsAndLabelSelectorsAreAtomicButClaimRefIsSeparable()
    {
        var parent = Deployment();
        var client = new InMemoryFakeClient();
        await client.PatchAsync(parent, Apply("a", """
            {"spec":{"selector":{"matchLabels":{"app":"web"}},"template":{"spec":{"nodeSelector":{"disk":"ssd"}}}}}
            """));
        await Conflict(() => client.PatchAsync(parent, Apply("b", """
            {"spec":{"selector":{"matchLabels":{"tier":"front"}}}}
            """)));
        await Conflict(() => client.PatchAsync(parent, Apply("b", """
            {"spec":{"template":{"spec":{"nodeSelector":{"region":"east"}}}}}
            """)));
        var pv = new V1PersistentVolume { Metadata = new() { Name = "storage" } };
        await client.PatchAsync(pv, Apply("a", """{"spec":{"claimRef":{"name":"claim"}}}"""));
        await client.PatchAsync(pv, Apply("b", """{"spec":{"claimRef":{"namespace":"ns"}}}"""));
        Assert.Equal("claim", pv.Spec.ClaimRef.Name);
        Assert.Equal("ns", pv.Spec.ClaimRef.NamespaceProperty);
    }

    [Fact]
    public async Task DeducedConditionsAndFinalizersAreAtomic()
    {
        var raw = UnstructuredObject.FromJson("""
            {"apiVersion":"example.io/v1","kind":"Unknown","metadata":{"name":"w","namespace":"ns"}}
            """);
        var client = new InMemoryFakeClient();
        await client.PatchAsync(raw, Apply("a", """
            {"metadata":{"finalizers":["a"]},"status":{"conditions":[{"type":"Ready"}]}}
            """));
        await Conflict(() => client.PatchAsync(raw, Apply("b", """{"status":{"conditions":[{"type":"Other"}]}}""")));
        await Conflict(() => client.PatchAsync(raw, Apply("b", """{"metadata":{"finalizers":["b"]}}""")));
    }

    [Fact]
    public async Task KeyDefaultsIdentifyItemsButOnlyRequiredFieldsAreMaterialized()
    {
        var raw = UnstructuredObject.FromJson("""
            {"apiVersion":"v1","kind":"Pod","metadata":{"name":"pod","namespace":"ns"}}
            """);
        var client = new InMemoryFakeClient();
        await client.PatchAsync(raw, Apply("a", """{"spec":{"containers":[{"ports":[{"name":"web"}]}]}}"""));
        var ports = raw.GetNestedArray("spec", "containers")![0]!["ports"]!.AsArray();
        var port = Assert.Single(ports)!.AsObject();
        Assert.Equal("web", port["name"]!.ToString());
        Assert.Equal(0, port["containerPort"]!.GetValue<int>());
        Assert.False(port.ContainsKey("protocol"));
        await Conflict(() => client.PatchAsync(raw, Apply("b", """
            {"spec":{"containers":[{"name":"","ports":[{"containerPort":0,"protocol":"TCP","name":"changed"}]}]}}
            """)));
        var account = new V1ServiceAccount { Metadata = new() { Name = "sa", NamespaceProperty = "ns" } };
        await Invalid(() => client.PatchAsync(account, Apply("a", """{"secrets":[{}]}""")));
    }

    [Fact]
    public async Task DeploymentSchedulingUsesWireSchemaEvenWithoutAClrProperty()
    {
        var raw = UnstructuredObject.FromJson("""
            {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"web","namespace":"ns"}}
            """);
        var client = new InMemoryFakeClient();
        await client.PatchAsync(raw, Apply("a", """{"spec":{"scheduling":{"resourceClaims":[{"name":"one"}]}}}"""));
        await client.PatchAsync(raw, Apply("b", """{"spec":{"scheduling":{"resourceClaims":[{"name":"two"}]}}}"""));
        Assert.Equal(2, raw.GetNestedArray("spec", "scheduling", "resourceClaims")!.Count);
    }

    [Fact]
    public async Task FirstApplyProtectsUntrackedFieldsAndAllowsGranularAdditions()
    {
        var pod = Pod();
        pod.Spec = new() { NodeSelector = new Dictionary<string, string> { ["disk"] = "ssd" }, ActiveDeadlineSeconds = 30 };
        pod.Metadata.Labels = new Dictionary<string, string> { ["old"] = "value" };
        var client = InMemoryFakeClient.Builder().WithObjects(pod).Build();
        var change = Apply("a", """{"spec":{"nodeSelector":{"zone":"east"}}}""");
        var error = await Assert.ThrowsAsync<KubeApiException>(() => client.PatchAsync(pod, change));
        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
        Assert.Contains("before-first-apply", error.Message);
        Assert.Null((await client.GetAsync<V1Pod>(new("ns", "p"))).Metadata.ManagedFields);

        await client.PatchAsync(pod, Apply("a", """{"metadata":{"labels":{"new":"value"}}}"""));
        Assert.Equal(2, pod.Metadata.Labels.Count);
        var initial = Assert.Single(pod.Metadata.ManagedFields, e => e.Manager == "before-first-apply");
        Assert.Equal("Update", initial.Operation);
        await Conflict(() => client.PatchAsync(pod, Apply("a", """{"spec":{"activeDeadlineSeconds":10}}""")));
        await client.PatchAsync(pod, change, new() { Force = true });
        Assert.Equal("east", Assert.Single(pod.Spec.NodeSelector).Value);
        pod.Metadata.ManagedFields = [];
        await client.UpdateAsync(pod);
        Assert.Empty(pod.Metadata.ManagedFields);
        await client.PatchAsync(pod, Apply("a", """{"spec":{"nodeSelector":{}}}"""));
        Assert.Equal("east", Assert.Single(pod.Spec.NodeSelector).Value);
        await Conflict(() => client.PatchAsync(pod, Apply("a", """{"spec":{"nodeSelector":{"zone":"west"}}}""")));
    }

    [Fact]
    public async Task PruningLastDescendantRemovesVolumeSourceEvenWithAnEmptyMapClaim()
    {
        var pod = Pod();
        var client = new InMemoryFakeClient();
        await client.PatchAsync(pod, Apply("a", """
            {"spec":{"volumes":[{"name":"v","emptyDir":{"medium":"Memory"}},{"name":"w","emptyDir":{"medium":"Memory"}}]}}
            """));
        await client.PatchAsync(pod, Apply("b", """{"spec":{"volumes":[{"name":"w","emptyDir":{}}]}}"""));
        await client.PatchAsync(pod, Apply("a", """
            {"spec":{"volumes":[{"name":"v","secret":{"secretName":"s"}},{"name":"w"}]}}
            """));
        Assert.Null(pod.Spec.Volumes[0].EmptyDir);
        Assert.Equal("s", pod.Spec.Volumes[0].Secret.SecretName);
        Assert.Null(pod.Spec.Volumes[1].EmptyDir);
    }

    [Fact]
    public async Task RegisteredResourceClaimMergesConsumersAndDevicesByTheirFullKeys()
    {
        var claim = new Resourcev1ResourceClaim { Metadata = new() { Name = "claim", NamespaceProperty = "ns" } };
        var scheme = new Scheme().AddKnownType<Resourcev1ResourceClaim>(new GroupVersionKind("resource.k8s.io", "v1", "ResourceClaim"));
        var client = InMemoryFakeClient.Builder().WithScheme(scheme).WithObjects(claim)
            .WithStatusSubresource<Resourcev1ResourceClaim>().Build();
        foreach (var id in new[] { "a", "b" })
            await client.Status().PatchAsync(claim, Apply(id, $$$"""
                {"status":{"reservedFor":[{"uid":"{{{id}}}"}],"devices":[{"driver":"d","pool":"p","device":"x","shareID":"{{{id}}}"}]}}
                """));
        Assert.Equal(["a", "b"], claim.Status.ReservedFor.Select(r => r.Uid));
        Assert.Equal(2, claim.Status.Devices.Count);
    }

    [Fact]
    public async Task DuplicateLiveEnvKeysSurviveUnrelatedApplyButCannotBeSubmitted()
    {
        var pod = Pod();
        pod.Spec = new() { Containers = [new() { Name = "c", Env = [
            new() { Name = "K", Value = "one" }, new() { Name = "J" }, new() { Name = "K", Value = "two" }] }] };
        var client = InMemoryFakeClient.Builder().WithObjects(pod).Build();
        await client.PatchAsync(pod, Apply("a", """{"spec":{"activeDeadlineSeconds":30}}"""));
        Assert.Equal(30, pod.Spec.ActiveDeadlineSeconds);
        Assert.Equal(["one", null, "two"], Assert.Single(pod.Spec.Containers).Env.Select(e => e.Value));
        await Invalid(() => client.PatchAsync(pod, Apply("a", """
            {"spec":{"containers":[{"name":"c","env":[{"name":"K"},{"name":"K"}]}]}}
            """)));
        var replace = Apply("b", """{"spec":{"containers":[{"name":"c","env":[{"name":"K"}]}]}}""");
        await Conflict(() => client.PatchAsync(pod, replace));
        await client.PatchAsync(pod, replace, new() { Force = true });
        var env = Assert.Single(pod.Spec.Containers).Env;
        Assert.Equal(["K", "J"], env.Select(e => e.Name));
        Assert.Null(env[0].Value);
    }

    [Fact]
    public async Task NullApplyFieldsAreOmittedForConflictDetectionAndPruning()
    {
        var pod = Pod();
        var client = new InMemoryFakeClient();
        await client.PatchAsync(pod, Apply("a", """
            {"spec":{"activeDeadlineSeconds":30,"containers":[{"name":"c","image":"nginx"}],"nodeSelector":{"disk":"ssd"}}}
            """));
        const string nulls = """
            {"spec":{"activeDeadlineSeconds":null,"containers":[{"name":"c","image":null}],"nodeSelector":null}}
            """;
        await client.PatchAsync(pod, Apply("b", nulls));
        Assert.Equal(30, pod.Spec.ActiveDeadlineSeconds);
        Assert.Equal("nginx", Assert.Single(pod.Spec.Containers).Image);
        Assert.Equal("ssd", pod.Spec.NodeSelector["disk"]);
        await client.PatchAsync(pod, Apply("a", nulls));
        Assert.Null(pod.Spec.ActiveDeadlineSeconds);
        Assert.Null(Assert.Single(pod.Spec.Containers).Image);
        Assert.Null(pod.Spec.NodeSelector);
    }

    [Fact]
    public async Task RegisteredWireSchemaWorksWithoutTypedJsonMetadata()
    {
        var version = UnstructuredObject.FromJson("""
            {"apiVersion":"internal.apiserver.k8s.io/v1alpha1","kind":"StorageVersion","metadata":{"name":"pods"}}
            """);
        var scheme = new Scheme().AddKnownType<V1alpha1StorageVersion>(version.GroupVersionKind,
            scope: ResourceScope.Cluster, hasStatusSubresource: true);
        var client = InMemoryFakeClient.Builder().WithScheme(scheme).WithObjects(version).Build();
        foreach (var id in new[] { "a", "b" })
            await client.Status().PatchAsync(version, Apply(id, $$$"""
                {"status":{"storageVersions":[{"apiServerID":"server","servedVersions":["{{{id}}}"]}]}}
                """));
        var server = Assert.Single(version.GetNestedArray("status", "storageVersions")!);
        Assert.Equal(["a", "b"], server!["servedVersions"]!.AsArray().Select(v => v!.ToString()));
        await Invalid(() => client.Status().PatchAsync(version, Apply("b",
            """{"status":{"storageVersions":[{"servedVersions":["x"]}]}}""")));
    }

    [Fact]
    public async Task RegisteredEvictionRequesterIsAnAtomicListItem()
    {
        var eviction = UnstructuredObject.FromJson("""
            {"apiVersion":"lifecycle.k8s.io/v1alpha1","kind":"Eviction","metadata":{"name":"e","namespace":"ns"}}
            """);
        var scheme = new Scheme().AddKnownType<V1alpha1Eviction>(eviction.GroupVersionKind, hasStatusSubresource: true);
        var client = InMemoryFakeClient.Builder().WithScheme(scheme).WithObjects(eviction).Build();
        await client.Status().PatchAsync(eviction, Apply("a",
            """{"status":{"requesters":[{"name":"r","intent":"Delete"}]}}"""));
        var change = Apply("b", """{"status":{"requesters":[{"name":"r"}]}}""");
        await Conflict(() => client.Status().PatchAsync(eviction, change));
        await client.Status().PatchAsync(eviction, change, new() { Force = true });
        Assert.Equal("", Assert.Single(eviction.GetNestedArray("status", "requesters")!)!["intent"]!.ToString());
    }

    [Fact]
    public async Task StringMapNullRetainsTheKeyWithItsZeroValue()
    {
        var cm = new V1ConfigMap { Metadata = new() { Name = "c", NamespaceProperty = "ns" } };
        var client = new InMemoryFakeClient();
        await client.PatchAsync(cm, Apply("a", """{"data":{"k":"value"}}"""));
        const string patch = """{"data":{"k":null}}""";
        await Conflict(() => client.PatchAsync(cm, Apply("b", patch)));
        await client.PatchAsync(cm, Apply("a", patch));
        Assert.Equal("", cm.Data["k"]);
    }

    [Fact]
    public async Task UnstructuredNullIsAnOwnedValueUntilOmitted()
    {
        var raw = UnstructuredObject.FromJson("""
            {"apiVersion":"example.io/v1","kind":"Unknown","metadata":{"name":"w","namespace":"ns"}}
            """);
        var client = new InMemoryFakeClient();
        await client.PatchAsync(raw, Apply("a", """{"spec":{"x":1,"y":{"z":1}}}"""));
        await Conflict(() => client.PatchAsync(raw, Apply("b", """{"spec":{"x":null}}""")));
        await client.PatchAsync(raw, Apply("b", """{"spec":{"y":null}}"""));
        Assert.Equal(1, raw.GetNestedInt64("spec", "y", "z"));
        await client.PatchAsync(raw, Apply("a", """{"spec":{"x":null}}"""));
        Assert.True(raw.GetNestedNode("spec")!.AsObject().ContainsKey("x"));
        Assert.Null(raw.GetNestedNode("spec", "x"));
        await Conflict(() => client.PatchAsync(raw, Apply("b", """{"spec":{"x":1}}""")));
        await client.PatchAsync(raw, Apply("a", "{}"));
        var spec = raw.GetNestedNode("spec")!.AsObject();
        Assert.False(spec.ContainsKey("x"));
        Assert.True(spec.ContainsKey("y"));
        Assert.Null(spec["y"]);
    }

    [Fact]
    public async Task FirstApplyComparesRequiredScalarsWithTheTypedZeroObject()
    {
        var priority = UnstructuredObject.FromJson("""
            {"apiVersion":"scheduling.k8s.io/v1","kind":"PriorityClass","metadata":{"name":"low"},"value":0}
            """);
        var scheme = new Scheme().AddKnownType<V1PriorityClass>(priority.GroupVersionKind, scope: ResourceScope.Cluster);
        var client = InMemoryFakeClient.Builder().WithScheme(scheme).WithObjects(priority).Build();
        await client.PatchAsync(priority, Apply("a", """{"value":10}"""));
        Assert.Equal(10, priority.GetNestedInt64("value"));
        Assert.Equal("a", Assert.Single(priority.GetNestedArray("metadata", "managedFields")!)!["manager"]!.ToString());
    }

    [Fact]
    public async Task PodTemplateUsesNestedWireSchemaWithoutJsonMetadata()
    {
        var raw = UnstructuredObject.FromJson("""
            {"apiVersion":"v1","kind":"PodTemplate","metadata":{"name":"web","namespace":"ns"}}
            """);
        var scheme = new Scheme().AddKnownType<V1PodTemplate>(raw.GroupVersionKind);
        var client = InMemoryFakeClient.Builder().WithScheme(scheme).Build();
        await client.PatchAsync(raw, Apply("a", """
            {"template":{"spec":{"containers":[{"name":"one"}],"nodeSelector":{"disk":"ssd"}}}}
            """));
        await client.PatchAsync(raw, Apply("b", """{"template":{"spec":{"containers":[{"name":"two"}]}}}"""));
        Assert.Equal(["one", "two"], raw.GetNestedArray("template", "spec", "containers")!.Select(c => c!["name"]!.ToString()));
        await Conflict(() => client.PatchAsync(raw, Apply("c", """{"template":{"spec":{"nodeSelector":{"zone":"east"}}}}""")));
    }

    [Fact]
    public async Task FirstApplyCannotReplaceAnUnstructuredScalarWithAMap()
    {
        var raw = UnstructuredObject.FromJson("""
            {"apiVersion":"example.io/v1","kind":"Widget","metadata":{"name":"w"},"spec":{"x":1}}
            """);
        var client = InMemoryFakeClient.Builder().WithObjects(raw).Build();
        var patch = Apply("b", """{"spec":{"x":{"y":2}}}""");
        var error = await Assert.ThrowsAsync<KubeApiException>(() => client.PatchAsync(raw, patch));
        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
        Assert.Contains("before-first-apply", error.Message);
        await client.PatchAsync(raw, patch, new() { Force = true });
        Assert.Equal(2, raw.GetNestedInt64("spec", "x", "y"));
    }

    [Theory]
    [InlineData("null", "{}")]
    [InlineData("{}", "null")]
    [InlineData("null", "[]")]
    [InlineData("[]", "null")]
    [InlineData("1", "[]")]
    [InlineData("1", "{}")]
    [InlineData("[1]", """{"y":2}""")]
    [InlineData("""{"y":2}""", "1")]
    [InlineData("""{"y":2}""", "[1]")]
    public async Task DeducedKindChangesRequireForceAndTransferOwnership(string before, string after)
    {
        var raw = UnstructuredObject.FromJson("""
            {"apiVersion":"example.io/v1","kind":"Widget","metadata":{"name":"w"}}
            """);
        var client = new InMemoryFakeClient();
        Task Set(string manager, string json, bool force = false) =>
            client.PatchAsync(raw, Apply(manager, """{"spec":{"x":""" + json + "}}"), new() { Force = force });
        await Set("a", before);
        await Conflict(() => Set("b", after));
        await Set("b", after, true);
        Assert.True(raw.Content["spec"]!.AsObject().ContainsKey("x"));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(after), raw.Content["spec"]!["x"]));
        var previous = raw.GetNestedArray("metadata", "managedFields")!.Single(e => e!["manager"]!.ToString() == "a");
        Assert.Null(previous!["fieldsV1"]!["f:spec"]!["f:x"]);
        await Conflict(() => Set("a", before));
    }

    [Fact]
    public async Task RequiredScalarNullUsesGoZeroBeforeComparingOwners()
    {
        var raw = UnstructuredObject.FromJson("""
            {"apiVersion":"scheduling.k8s.io/v1","kind":"PriorityClass","metadata":{"name":"p"},"value":10}
            """);
        var scheme = new Scheme().AddKnownType<V1PriorityClass>(raw.GroupVersionKind, scope: ResourceScope.Cluster);
        var client = InMemoryFakeClient.Builder().WithScheme(scheme).WithObjects(raw).Build();
        var patch = Apply("a", """{"value":null}""");
        await Conflict(() => client.PatchAsync(raw, patch));
        await client.PatchAsync(raw, patch, new() { Force = true });
        Assert.Equal(0, raw.GetNestedInt64("value"));
    }

    [Fact]
    public async Task DeducedNullAndNonEmptyMapMergeTheirChildren()
    {
        var raw = UnstructuredObject.FromJson("""
            {"apiVersion":"example.io/v1","kind":"Widget","metadata":{"name":"w"}}
            """);
        var client = new InMemoryFakeClient();
        await client.PatchAsync(raw, Apply("a", """{"spec":{"x":null}}"""));
        await client.PatchAsync(raw, Apply("b", """{"spec":{"x":{"y":2}}}"""));
        Assert.Equal(2, raw.GetNestedInt64("spec", "x", "y"));
        await Conflict(() => client.PatchAsync(raw, Apply("a", """{"spec":{"x":1}}""")));
    }

    [Fact]
    public async Task NestedGoZeroValuesPreserveAssociativeItemsAndOmitOptionalFields()
    {
        var raw = UnstructuredObject.FromJson("""
            {"apiVersion":"v1","kind":"PodTemplate","metadata":{"name":"w","namespace":"ns"},
             "template":{"spec":{"containers":[{"name":"one"}]}}}
            """);
        var client = InMemoryFakeClient.Builder().WithObjects(raw).Build();
        await client.PatchAsync(raw, Apply("a", """
            {"template":{"spec":{"containers":[{"name":null,"image":null,"ports":[{"containerPort":null}],"resources":null}]}}}
            """));
        var items = raw.GetNestedArray("template", "spec", "containers")!;
        Assert.Equal(2, items.Count);
        var added = items[1]!.AsObject();
        Assert.Equal("", added["name"]!.ToString());
        Assert.False(added.ContainsKey("image"));
        Assert.Empty(added["resources"]!.AsObject());
        Assert.Equal(0, added["ports"]![0]!["containerPort"]!.GetValue<int>());
        await client.PatchAsync(raw, Apply("b", """{"template":null}"""));
        Assert.Equal(2, raw.GetNestedArray("template", "spec", "containers")!.Count);
    }

    [Fact]
    public async Task RequiredScalarNullOnApplyCreateStoresZeroAndClaimsField()
    {
        var raw = UnstructuredObject.FromJson("""
            {"apiVersion":"scheduling.k8s.io/v1","kind":"PriorityClass","metadata":{"name":"p"}}
            """);
        var client = new InMemoryFakeClient();
        await client.PatchAsync(raw, Apply("a", """{"value":null}"""));
        Assert.Equal(0, raw.GetNestedInt64("value"));
        await Conflict(() => client.PatchAsync(raw, Apply("b", """{"value":1}""")));
    }

    [Fact]
    public async Task PruningSeparateVolumeFieldsRemovesOnlyTheLastEmptiedSource()
    {
        var pod = Pod();
        var client = new InMemoryFakeClient();
        const string keys = """{"spec":{"volumes":[{"name":"w"}]}}""";
        await client.PatchAsync(pod, Apply("a", """{"spec":{"volumes":[{"name":"w","emptyDir":{"medium":"Memory"}}]}}"""));
        await client.PatchAsync(pod, Apply("b", """{"spec":{"volumes":[{"name":"w","emptyDir":{"sizeLimit":"1Mi"}}]}}"""));
        var raw = Assert.Single(await client.ListAsync(new GroupVersionKind("", "v1", "Pod")));
        foreach (var entry in raw.GetNestedArray("metadata", "managedFields")!)
        {
            var source = entry!["fieldsV1"]!["f:spec"]!["f:volumes"]!["k:{\"name\":\"w\"}"]!["f:emptyDir"]!;
            Assert.False(source.AsObject().ContainsKey("."));
        }
        await client.PatchAsync(pod, Apply("a", keys));
        Assert.NotNull(Assert.Single(pod.Spec.Volumes).EmptyDir.SizeLimit);
        await client.PatchAsync(pod, Apply("b", keys));
        Assert.Null(Assert.Single(pod.Spec.Volumes).EmptyDir);
    }

    [Fact]
    public async Task RequiredStatusBooleanNullConflictsWithTrue()
    {
        var raw = UnstructuredObject.FromJson("""
            {"apiVersion":"storage.k8s.io/v1","kind":"VolumeAttachment","metadata":{"name":"disk"},
             "status":{"attached":true}}
            """);
        var scheme = new Scheme().AddKnownType<V1VolumeAttachment>(raw.GroupVersionKind,
            scope: ResourceScope.Cluster, hasStatusSubresource: true);
        var client = InMemoryFakeClient.Builder().WithScheme(scheme).WithObjects(raw).Build();
        var patch = Apply("a", """{"status":{"attached":null}}""");
        await Conflict(() => client.Status().PatchAsync(raw, patch));
        await client.Status().PatchAsync(raw, patch, new() { Force = true });
        Assert.False(raw.Content["status"]!["attached"]!.GetValue<bool>());
    }
}
