using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Cubebuilder.Core.Config;
using Cubebuilder.Core.Model;
using KubeMachinery.FileSystem;
using KubeMachinery.Schema;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Cubebuilder.Tests;

public sealed partial class EndToEndOperatorTests
{
    private const string CacheApi = "Api/Cache/V1";
    private const string Builders = CacheApi + "/applyconfiguration";
    private const string CacheCrd = "cache.example.io_caches.yaml";

    private static void AssertCacheOptIn(OsFileSystem fs)
    {
        var store = new YamlConfigStore(fs);
        store.Load();
        Assert.True(store.Config!.GetResource(new Gvk("cache", "example.io", "v1", "Cache")).Api!.Ssa);
        Assert.False(store.Config.GetResource(new Gvk("cache", "example.io", "v1", "Memcached")).Api!.Ssa);
        Assert.Contains("// +kubebuilder:ac:generate=true", fs.ReadAllText($"{CacheApi}/GroupVersionInfo.cs"));
        Assert.Contains("// +genclient", fs.ReadAllText($"{CacheApi}/Cache.cs"));
        Assert.Contains("// +kubebuilder:ac:generate=false", fs.ReadAllText($"{CacheApi}/Memcached.cs"));
        Assert.Contains("crd webhook applyconfiguration", fs.ReadAllText("Makefile"));
    }

    private static void ExtendCacheSpec(OsFileSystem fs)
    {
        const string file = CacheApi + "/Cache.cs";
        fs.WriteAllText(file, fs.ReadAllText(file) + """

            public sealed partial class CacheSpec
            {
                [JsonPropertyName("replicas")]
                public int? Replicas { get; set; }

                [JsonPropertyName("settings")]
                public CacheSettings? Settings { get; set; }

                [KubebuilderValidation(ListType = "map", ListMapKeys = new[] { "name" })]
                [JsonPropertyName("ports")]
                public List<CachePort>? Ports { get; set; }

                [KubebuilderValidation(ListType = "set")]
                [JsonPropertyName("tags")]
                public List<string>? Tags { get; set; }

                [JsonPropertyName("memoryLimit")]
                public k8s.Models.ResourceQuantity? MemoryLimit { get; set; }
            }

            public sealed partial class CachePort
            {
                [JsonPropertyName("name")]
                public string Name { get; set; } = "";

                [JsonPropertyName("port")]
                public int? Port { get; set; }

                [JsonPropertyName("protocol")]
                public string? Protocol { get; set; }
            }

            public sealed partial class CacheSettings
            {
                [JsonPropertyName("paused")]
                public bool? Paused { get; set; }
            }
            """);
    }

    private void VerifyCacheGeneration(OsFileSystem original, OsFileSystem replay)
    {
        const string spec = Builders + "/CacheSpecApplyConfiguration.g.cs";
        var initial = original.ReadAllText(spec);
        Assert.Contains("WithFoo(", initial);
        Assert.DoesNotContain("WithReplicas(", initial);
        Assert.Contains("WithReplicas(", replay.ReadAllText(spec));
        foreach (var fs in new[] { original, replay })
        {
            Assert.Contains("CacheApplyConfiguration Create(string name, string @namespace)",
                fs.ReadAllText($"{Builders}/CacheApplyConfiguration.g.cs"));
            Assert.Empty(fs.EnumerateFiles(Builders, "Memcached*.cs"));
        }

        // Patch the original, now stale CRD. A user annotation must survive schema replacement.
        const string crd = "config/crd/bases/" + CacheCrd;
        var stale = UnstructuredObject.FromYaml(original.ReadAllText(crd));
        stale.Content["metadata"]!["annotations"]!["example.io/owner"] = "user";
        replay.WriteAllText($"custom/{CacheCrd}", stale.ToYaml());
        replay.DeleteFile(spec);
        var tool = Path.Combine("bin", OperatingSystem.IsWindows() ? "controller-gen.exe" : "controller-gen");
        RunProcessOrThrow(replay.FileExists(tool) ? replay.GetFullPath(tool) : "controller-gen",
            ["applyconfiguration", "schemapatch:manifests=custom", "paths=./...", "output:schemapatch:dir=patched"],
            replay.GetCurrentDirectory(), 120, _feed.CreateBuildEnvironment());
        Assert.Contains("WithReplicas(", replay.ReadAllText(spec));
        var patched = UnstructuredObject.FromYaml(replay.ReadAllText($"patched/{CacheCrd}"));
        var fresh = UnstructuredObject.FromYaml(replay.ReadAllText(crd));
        var version = Assert.Single(fresh.GetNestedArray("spec", "versions")!)!;
        Assert.NotNull(version["subresources"]!["status"]);
        var fields = version["schema"]!["openAPIV3Schema"]!["properties"]!["spec"]!["properties"]!;
        Assert.Equal("map", fields["ports"]!["x-kubernetes-list-type"]!.ToString());
        Assert.Equal("name", Assert.Single(fields["ports"]!["x-kubernetes-list-map-keys"]!.AsArray())!.ToString());
        Assert.Equal("set", fields["tags"]!["x-kubernetes-list-type"]!.ToString());
        Assert.True(fields["memoryLimit"]!["x-kubernetes-int-or-string"]!.GetValue<bool>());
        Assert.Equal("user", patched.GetNestedString("metadata", "annotations", "example.io/owner"));
        Assert.False(JsonNode.DeepEquals(stale.Content["spec"], fresh.Content["spec"]));
        Assert.True(JsonNode.DeepEquals(fresh.Content["spec"], patched.Content["spec"]), patched.ToYaml());
    }

    private static void AddCacheApplyProbe(OsFileSystem fs)
    {
        // Run the same typed writes via the generated manager's real client and a local fake.
        const string marker = "// +kubebuilder:scaffold:builder";
        fs.WriteAllText("Program.cs", fs.ReadAllText("Program.cs").Replace(marker,
            "await CacheApplyProbe.RunAsync(mgr.Client, mgr.ApiReader);", StringComparison.Ordinal));
        fs.WriteAllText("CacheApplyProbe.cs", """"
            using ControllerRuntime.Client;
            using KubeMachinery.Apply;
            using KubeMachinery.Apply.Builtins.Apps.V1;
            using KubeMachinery.Schema;
            using KubeMachinery.Serialization;
            using MultiOperator.Api.Cache.V1;
            using MultiOperator.Api.Cache.V1.ApplyConfiguration;

            public static class CacheApplyProbe
            {
                public static async Task RunAsync(IKubeClient client, IReader reader)
                {
                    static CacheApplyConfiguration Intent() => CacheApplyConfiguration.Create("sample", "default");
                    var owner = new ApplyOptions { FieldManager = "primary" };
                    var desired = Intent().WithSpec(CacheSpecApplyConfiguration.Create().WithReplicas(0)
                        .WithSettings(CacheSettingsApplyConfiguration.Create().WithPaused(false)));
                    await client.ApplyAsync(desired, owner);
                    if (desired.Metadata?.ResourceVersion is not { Length: > 0 } ||
                        desired.Spec is not { Replicas: 0, Settings.Paused: false })
                        throw new InvalidOperationException("Apply response lost explicit zero or false.");

                    var updated = Intent().WithSpec(CacheSpecApplyConfiguration.Create().WithFoo("active"));
                    await client.ApplyAsync(updated, owner);
                    if (updated.Spec is not { Foo: "active", Replicas: null, Settings: null })
                        throw new InvalidOperationException("Omitted fields were retained.");

                    var condition = ConditionApplyConfiguration.Create().WithType("Ready").WithStatus("True")
                        .WithReason("Reconciled").WithMessage("ok").WithLastTransitionTime(DateTime.UnixEpoch);
                    var status = Intent().WithStatus(CacheStatusApplyConfiguration.Create().WithConditions(condition));
                    await client.Status().ApplyAsync(status, new ApplyOptions { FieldManager = "reporter" });
                    if (status.Status?.Conditions is not [{ Type: "Ready", Status: "True" }])
                        throw new InvalidOperationException("Missing applied status.");

                    var saved = await reader.GetAsync<Cache>(new NamespacedName("default", "sample"));
                    var specOwner = CacheApplyConfiguration.Extract(saved, "primary");
                    var reporter = CacheApplyConfiguration.ExtractStatus(saved, "reporter");
                    if (specOwner.Spec?.Foo != "active" || specOwner.Status != null || reporter.Spec != null ||
                        reporter.Status?.Conditions is not [{ Type: "Ready", Message: "ok" }])
                        throw new InvalidOperationException("Failed to extract Cache ownership.");

                    var deployment = KubeJsonSerializer.Deserialize<k8s.Models.V1Deployment>("""
                        {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"web","namespace":"default",
                        "managedFields":[{"manager":"app","operation":"Apply","apiVersion":"apps/v1",
                        "fieldsType":"FieldsV1","fieldsV1":{"f:spec":{"f:replicas":{}}}}]},
                        "spec":{"replicas":2,"paused":true}}
                        """)!;
                    if (DeploymentApplyConfiguration.Extract(deployment, "app").Spec is not { Replicas: 2, Paused: null })
                        throw new InvalidOperationException("Failed to extract Deployment ownership.");
                }
            }
            """");
        fs.WriteAllText("Tests/CacheApplyTests.cs", """
            using System.Net;
            using ControllerRuntime.Client;
            using KubeMachinery.Apply;
            using KubeMachinery.Apply.Builtins.Apps.V1;
            using KubeMachinery.Apply.Builtins.Autoscaling.V1;
            using KubeMachinery.Apply.Builtins.Networking.V1beta1;
            using KubeMachinery.Models.Builtins.Networking.V1beta1;
            using MultiOperator.Api.Cache.V1.ApplyConfiguration;
            using KubeMachinery.Meta;
            using KubeMachinery.Schema;
            using MultiOperator.Api.Cache.V1;
            using Xunit;

            namespace MultiOperator.Tests;

            public sealed class CacheApplyTests
            {
                private static IKubeClient CacheClient()
                {
                    var scheme = GroupVersionInfo.AddToScheme(Scheme.CreateDefault());
                    var crdYaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
                        "../../../../config/crd/bases/cache.example.io_caches.yaml"));
                    return new FakeClientBuilder().WithScheme(scheme).WithCrdYaml(crdYaml).Build();
                }

                [Fact]
                public async Task AppliesSpecAndStatus()
                {
                    var client = CacheClient();
                    await CacheApplyProbe.RunAsync(client, client);
                    var saved = await client.GetAsync<Cache>(new NamespacedName("default", "sample"));
                    Assert.Equal("active", saved.Spec.Foo);
                    Assert.Null(saved.Spec.Replicas);
                    Assert.Null(saved.Spec.Settings);
                    Assert.Equal("True", Assert.Single(saved.Status!.Conditions).Status);
                }

                [Fact]
                public async Task ExtractsAndReappliesOwnedFields()
                {
                    var client = CacheClient();
                    var key = new NamespacedName("default", "shared");
                    var a = new ApplyOptions { FieldManager = "manager-a" };
                    var b = new ApplyOptions { FieldManager = "manager-b", Force = false };
                    static CacheApplyConfiguration Intent() => CacheApplyConfiguration.Create("shared", "default");
                    static CacheSpecApplyConfiguration Metrics() => CacheSpecApplyConfiguration.Create()
                        .WithSettings(CacheSettingsApplyConfiguration.Create().WithPaused(false))
                        .WithPorts(CachePortApplyConfiguration.Create().WithName("metrics").WithPort(9090).WithProtocol("TCP"))
                        .WithTags("beta", "gamma");
                    static CacheApplyConfiguration TakePort() => Intent().WithSpec(Metrics()
                        .WithPorts(CachePortApplyConfiguration.Create().WithName("http").WithPort(8081)));

                    await client.ApplyAsync(Intent().WithSpec(CacheSpecApplyConfiguration.Create().WithReplicas(2)
                        .WithPorts(CachePortApplyConfiguration.Create().WithName("http").WithPort(8080).WithProtocol("TCP"))
                        .WithTags("alpha", "beta").WithMemoryLimit(new k8s.Models.ResourceQuantity("512Mi"))), a);
                    await client.ApplyAsync(Intent().WithSpec(Metrics()), b);
                    CheckMerged(await client.GetAsync<Cache>(key), 2, 8080, "alpha", "beta", "gamma");

                    var conflict = await Assert.ThrowsAsync<KubeApiException>(() => client.ApplyAsync(TakePort(), b));
                    Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
                    CheckMerged(await client.GetAsync<Cache>(key), 2, 8080, "alpha", "beta", "gamma");
                    await client.ApplyAsync(TakePort(), new ApplyOptions { FieldManager = "manager-b", Force = true });
                    var saved = await client.GetAsync<Cache>(key);
                    var owned = CacheApplyConfiguration.Extract(saved, "manager-b");
                    Assert.Equal(8081, Assert.Single(owned.Spec!.Ports!, p => p.Name == "http").Port);
                    var extracted = CacheApplyConfiguration.Extract(saved, "manager-a");
                    var unstructuredSaved = UnstructuredObject.FromObject(saved);
                    foreach (var intent in new[] { extracted, CacheApplyConfiguration.Extract(unstructuredSaved, "manager-a") })
                    {
                        Assert.Equal("shared", intent.Metadata!.Name);
                        Assert.Null(intent.Status);
                        Assert.Null(intent.Spec!.Settings);
                        Assert.Equal(2, intent.Spec.Replicas);
                        Assert.Equal("512Mi", intent.Spec.MemoryLimit!.ToString());
                        Assert.Equal(new[] { "alpha", "beta" }, intent.Spec.Tags!.Order());
                        var http = Assert.Single(intent.Spec.Ports!);
                        Assert.Equal("http", http.Name);
                        Assert.Equal("TCP", http.Protocol);
                        Assert.Null(http.Port);
                    }

                    extracted.Spec!.WithReplicas(3);
                    Assert.True(extracted.Spec.Tags!.Remove("alpha"));
                    await client.ApplyAsync(extracted, a);
                    CheckMerged(await client.GetAsync<Cache>(key), 3, 8081, "beta", "gamma");

                    var reporter = new ApplyOptions { FieldManager = "status-reporter" };
                    var condition = ConditionApplyConfiguration.Create().WithType("Ready").WithStatus("True")
                        .WithReason("Reconciled").WithMessage("first").WithLastTransitionTime(DateTime.UnixEpoch);
                    await client.Status().ApplyAsync(Intent().WithSpec(CacheSpecApplyConfiguration.Create().WithReplicas(99))
                        .WithStatus(CacheStatusApplyConfiguration.Create().WithConditions(condition)), reporter);
                    var savedWithStatus = await client.GetAsync<Cache>(key);
                    Assert.Null(CacheApplyConfiguration.Extract(savedWithStatus, "status-reporter").Status);
                    Assert.Null(CacheApplyConfiguration.Extract(savedWithStatus, "manager-a").Status);
                    var status = CacheApplyConfiguration.ExtractStatus(savedWithStatus, "status-reporter");
                    Assert.Null(status.Spec);
                    var ready = Assert.Single(status.Status!.Conditions!);
                    Assert.Equal("Ready", ready.Type);
                    Assert.Equal("first", ready.Message);
                    ready.WithMessage("second");
                    await client.Status().ApplyAsync(status, reporter);
                    var final = await client.GetAsync<Cache>(key);
                    Assert.Equal("second", Assert.Single(final.Status!.Conditions).Message);
                    CheckMerged(final, 3, 8081, "beta", "gamma");
                }

                private static void CheckMerged(Cache cache, int replicas, int port, params string[] tags)
                {
                    Assert.Equal(replicas, cache.Spec.Replicas);
                    Assert.Equal("512Mi", cache.Spec.MemoryLimit!.ToString());
                    Assert.False(cache.Spec.Settings!.Paused);
                    Assert.Equal(tags, cache.Spec.Tags!.Order());
                    Assert.Collection(cache.Spec.Ports!.OrderBy(p => p.Name),
                        http => Assert.Equal(("http", (int?)port, "TCP"), (http.Name, http.Port, http.Protocol)),
                        metrics => Assert.Equal(("metrics", (int?)9090, "TCP"), (metrics.Name, metrics.Port, metrics.Protocol)));
                }

                [Fact]
                public async Task ExtractsDeploymentAndScale()
                {
                    // The fake projects scale writes to a parent Update. Seed a server Apply entry for ExtractScale.
                    var seed = new k8s.Models.V1Deployment
                    {
                        ApiVersion = "apps/v1", Kind = "Deployment", Spec = new() { Replicas = 4 },
                        Metadata = new()
                        {
                            Name = "web", NamespaceProperty = "default",
                            ManagedFields = [new()
                            {
                                Manager = "hpa", Operation = "Apply", ApiVersion = "apps/v1", Subresource = "scale",
                                FieldsType = "FieldsV1",
                                FieldsV1 = System.Text.Json.Nodes.JsonNode.Parse("{\"f:spec\":{\"f:replicas\":{}}}")
                            }]
                        }
                    };
                    IKubeClient client = new FakeClientBuilder().WithScheme(Scheme.CreateDefault()).WithObjects(seed).Build();
                    var deployment = DeploymentApplyConfiguration.Create("web", "default")
                        .WithSpec(DeploymentSpecApplyConfiguration.Create().WithPaused(true));
                    await client.ApplyAsync(deployment, new ApplyOptions { FieldManager = "app" });
                    await client.ApplyAsync(DeploymentApplyConfiguration.Create("web", "default")
                        .WithSpec(DeploymentSpecApplyConfiguration.Create().WithMinReadySeconds(5)),
                        new ApplyOptions { FieldManager = "rollout" });
                    var key = new NamespacedName("default", "web");
                    var live = await client.GetAsync<k8s.Models.V1Deployment>(key);
                    Assert.Equal(5, DeploymentApplyConfiguration.Extract(live, "rollout").Spec!.MinReadySeconds);
                    var app = DeploymentApplyConfiguration.Extract(live, "app");
                    Assert.True(app.Spec!.Paused);
                    Assert.Null(app.Spec.Replicas);
                    Assert.Null(app.Spec.MinReadySeconds);
                    var hpa = DeploymentApplyConfiguration.ExtractScale(live, "hpa");
                    Assert.Equal(4, hpa.Spec!.Replicas);
                    Assert.Null(hpa.Spec.Paused);
                    Assert.Null(DeploymentApplyConfiguration.Extract(live, "hpa").Spec);
                    var scale = ScaleApplyConfiguration.Create().WithSpec(ScaleSpecApplyConfiguration.Create().WithReplicas(7));
                    await client.SubResource("scale").ApplyAsync(deployment, scale, new ApplyOptions { FieldManager = "scaler" });
                    var scaled = await client.GetAsync<k8s.Models.V1Deployment>(key);
                    Assert.Equal(7, scaled.Spec.Replicas);
                    Assert.Null(DeploymentApplyConfiguration.ExtractScale(scaled, "scaler").Spec);
                }

                [Fact]
                public async Task ExtractsGeneratedIngress()
                {
                    IKubeClient client = new FakeClientBuilder().WithScheme(Scheme.CreateDefault()).Build();
                    await client.ApplyAsync(IngressApplyConfiguration.Create("edge", "default")
                        .WithSpec(IngressSpecApplyConfiguration.Create().WithIngressClassName("public")),
                        new ApplyOptions { FieldManager = "routing" });
                    await client.ApplyAsync(IngressApplyConfiguration.Create("edge", "default")
                        .WithLabels(new Dictionary<string, string> { ["team"] = "ops" }),
                        new ApplyOptions { FieldManager = "labels" });
                    var ingress = await client.GetAsync<Ingress>(new NamespacedName("default", "edge"));
                    var routing = IngressApplyConfiguration.Extract(ingress, "routing");
                    Assert.Equal("public", routing.Spec!.IngressClassName);
                    Assert.Null(routing.Metadata!.Labels);
                    var labels = IngressApplyConfiguration.Extract(ingress, "labels");
                    Assert.Equal("ops", labels.Metadata!.Labels!["team"]);
                    Assert.Null(labels.Spec);
                }
            }
            """);
    }

    private sealed record ApplyRequest(string Path, string Manager, string? MediaType, JsonNode Body);

    private const string CachePath = "/apis/cache.example.io/v1/namespaces/default/caches/sample";

    private static void MapCacheApply(WebApplication app, ConcurrentQueue<ApplyRequest> requests)
    {
        app.MapGet(CachePath, () => Results.Text("""
            {"apiVersion":"cache.example.io/v1","kind":"Cache","metadata":{"name":"sample","namespace":"default",
             "managedFields":[
              {"manager":"primary","operation":"Apply","apiVersion":"cache.example.io/v1","fieldsType":"FieldsV1",
               "fieldsV1":{"f:spec":{"f:foo":{}}}},
              {"manager":"reporter","operation":"Apply","apiVersion":"cache.example.io/v1","subresource":"status",
               "fieldsType":"FieldsV1","fieldsV1":{"f:status":{"f:conditions":{
                "k:{\"type\":\"Ready\"}":{".":{},"f:type":{},"f:status":{},"f:reason":{},
                 "f:message":{},"f:lastTransitionTime":{}}}}}}]},
             "spec":{"foo":"active"},"status":{"conditions":[{"type":"Ready","status":"True","reason":"Reconciled",
             "message":"ok","lastTransitionTime":"1970-01-01T00:00:00Z"}]}}
            """, "application/json"));
        app.MapPatch(CachePath + "/{subresource?}", async context =>
        {
            var request = context.Request;
            var body = await JsonNode.ParseAsync(request.Body, cancellationToken: context.RequestAborted);
            requests.Enqueue(new ApplyRequest(request.Path.Value!, request.Query["fieldManager"].ToString(),
                request.GetTypedHeaders().ContentType?.MediaType.Value, body!.DeepClone()));
            body["metadata"]!["resourceVersion"] = requests.Count.ToString();
            await context.Response.WriteAsJsonAsync(body, context.RequestAborted);
        });
    }

    private static void AssertCacheRequests(ConcurrentQueue<ApplyRequest> requests)
    {
        Assert.Collection(requests,
            first => Check(first, CachePath, "primary", """{"spec":{"replicas":0,"settings":{"paused":false}}}"""),
            second => Check(second, CachePath, "primary", """{"spec":{"foo":"active"}}"""),
            status => Check(status, CachePath + "/status", "reporter", """
                {"status":{"conditions":[{"type":"Ready","status":"True","reason":"Reconciled",
                "message":"ok","lastTransitionTime":"1970-01-01T00:00:00Z"}]}}
                """));

        static void Check(ApplyRequest request, string path, string manager, string fields)
        {
            Assert.Equal(path, request.Path);
            Assert.Equal(manager, request.Manager);
            Assert.Equal("application/apply-patch+yaml", request.MediaType);
            var expected = JsonNode.Parse(fields)!;
            expected["apiVersion"] = "cache.example.io/v1";
            expected["kind"] = "Cache";
            expected["metadata"] = new JsonObject { ["name"] = "sample", ["namespace"] = "default" };
            Assert.True(JsonNode.DeepEquals(expected, request.Body), request.Body.ToJsonString());
        }
    }
}
