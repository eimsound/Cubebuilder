using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ControllerRuntime.Client;
using k8s.Models;
using KubeMachinery.Annotations;
using KubeMachinery.Apply;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed class TypedApplyClientTests
{
    private static readonly GroupVersionKind AppGvk = new("apps.example.io", "v1", "Application");
    private static readonly GroupVersionKind ClusterPolicyGvk = new("policy.example.io", "v1", "ClusterPolicy");

    [KubebuilderObject(Root = true)]
    [KubebuilderResource(Group = "apps.example.io", Version = "v1", Kind = "Application", Plural = "applications", Scope = ResourceScope.Namespaced)]
    [KubebuilderSubresourceStatus]
    public sealed class Application : CustomResource<ApplicationSpec, ApplicationStatus>
    {
    }

    public sealed class ApplicationSpec
    {
        public int Replicas { get; set; } = 3;
        public bool Suspend { get; set; } = true;
        public string? Image { get; set; }
        [JsonPropertyName("custom_tag")]
        public string? CustomTag { get; set; }
        public Dictionary<string, string>? Env { get; set; }
    }

    public sealed class ApplicationStatus
    {
        public bool Ready { get; set; }
        public string? Phase { get; set; }

        [KubebuilderValidation(ListType = "map", ListMapKeys = ["type"])]
        public List<V1Condition>? Conditions { get; set; }
    }

    [KubebuilderObject(Root = true)]
    [KubebuilderResource(Group = "policy.example.io", Version = "v1", Kind = "ClusterPolicy", Plural = "clusterpolicies", Scope = ResourceScope.Cluster)]
    public sealed class ClusterPolicy : CustomResource<ClusterPolicySpec>
    {
    }

    public sealed class ClusterPolicySpec
    {
        public bool Enforce { get; set; } = true;
        public int Priority { get; set; } = 10;
    }

    // Mirrors the exact shape emitted by controller-gen applyconfiguration
    public sealed class ApplicationApplyConfiguration : TypeMetaApplyConfiguration, IApplyConfiguration
    {
        [JsonPropertyName("metadata")]
        public ObjectMetaApplyConfiguration? Metadata { get; set; }

        [JsonPropertyName("spec")]
        public ApplicationSpecApplyConfiguration? Spec { get; set; }

        [JsonPropertyName("status")]
        public ApplicationStatusApplyConfiguration? Status { get; set; }

        string? IApplyConfiguration.Name => Metadata?.Name;
        string? IApplyConfiguration.Namespace => Metadata?.Namespace;

        public static ApplicationApplyConfiguration Create(string name, string @namespace) =>
            new ApplicationApplyConfiguration()
                .WithName(name)
                .WithNamespace(@namespace)
                .WithKind("Application")
                .WithApiVersion("apps.example.io/v1");

        public new ApplicationApplyConfiguration WithKind(string? value) { Kind = value; return this; }
        public new ApplicationApplyConfiguration WithApiVersion(string? value) { ApiVersion = value; return this; }
        public ApplicationApplyConfiguration WithName(string? value) { EnsureMeta().Name = value; return this; }
        public ApplicationApplyConfiguration WithNamespace(string? value) { EnsureMeta().Namespace = value; return this; }
        public ApplicationApplyConfiguration WithResourceVersion(string? value) { EnsureMeta().ResourceVersion = value; return this; }
        public ApplicationApplyConfiguration WithLabels(IEnumerable<KeyValuePair<string, string>>? entries) { EnsureMeta().WithLabels(entries); return this; }
        public ApplicationApplyConfiguration WithSpec(ApplicationSpecApplyConfiguration? value) { Spec = value; return this; }
        public ApplicationApplyConfiguration WithStatus(ApplicationStatusApplyConfiguration? value) { Status = value; return this; }
        private ObjectMetaApplyConfiguration EnsureMeta() => Metadata ??= new ObjectMetaApplyConfiguration();
    }

    public sealed class ApplicationSpecApplyConfiguration
    {
        [JsonPropertyName("replicas")]
        public int? Replicas { get; set; }

        [JsonPropertyName("suspend")]
        public bool? Suspend { get; set; }

        [JsonPropertyName("image")]
        public string? Image { get; set; }

        [JsonPropertyName("custom_tag")]
        public string? CustomTag { get; set; }

        [JsonPropertyName("env")]
        public Dictionary<string, string>? Env { get; set; }

        public static ApplicationSpecApplyConfiguration Create() => new();
        public ApplicationSpecApplyConfiguration WithReplicas(int? value) { Replicas = value; return this; }
        public ApplicationSpecApplyConfiguration WithSuspend(bool? value) { Suspend = value; return this; }
        public ApplicationSpecApplyConfiguration WithImage(string? value) { Image = value; return this; }
        public ApplicationSpecApplyConfiguration WithCustomTag(string? value) { CustomTag = value; return this; }
        public ApplicationSpecApplyConfiguration WithEnv(IEnumerable<KeyValuePair<string, string>>? entries)
        {
            if (entries is null) return this;
            foreach (var (k, v) in entries)
            {
                Env ??= new Dictionary<string, string>(StringComparer.Ordinal);
                Env[k] = v;
            }
            return this;
        }
    }

    public sealed class ApplicationStatusApplyConfiguration
    {
        [JsonPropertyName("ready")]
        public bool? Ready { get; set; }

        [JsonPropertyName("phase")]
        public string? Phase { get; set; }

        [JsonPropertyName("conditions")]
        public List<ConditionApplyConfiguration>? Conditions { get; set; }

        public static ApplicationStatusApplyConfiguration Create() => new();
        public ApplicationStatusApplyConfiguration WithReady(bool? value) { Ready = value; return this; }
        public ApplicationStatusApplyConfiguration WithPhase(string? value) { Phase = value; return this; }
        public ApplicationStatusApplyConfiguration WithConditions(params ConditionApplyConfiguration[] values)
        {
            if (values is null || values.Length == 0) return this;
            Conditions ??= new List<ConditionApplyConfiguration>(values.Length);
            foreach (var v in values)
            {
                ArgumentNullException.ThrowIfNull(v);
                Conditions.Add(v);
            }
            return this;
        }
    }

    public sealed class ClusterPolicyApplyConfiguration : TypeMetaApplyConfiguration, IApplyConfiguration
    {
        [JsonPropertyName("metadata")]
        public ObjectMetaApplyConfiguration? Metadata { get; set; }

        [JsonPropertyName("spec")]
        public ClusterPolicySpecApplyConfiguration? Spec { get; set; }

        string? IApplyConfiguration.Name => Metadata?.Name;
        string? IApplyConfiguration.Namespace => Metadata?.Namespace;

        public static ClusterPolicyApplyConfiguration Create(string name) =>
            new ClusterPolicyApplyConfiguration()
                .WithName(name)
                .WithKind("ClusterPolicy")
                .WithApiVersion("policy.example.io/v1");

        public new ClusterPolicyApplyConfiguration WithKind(string? value) { Kind = value; return this; }
        public new ClusterPolicyApplyConfiguration WithApiVersion(string? value) { ApiVersion = value; return this; }
        public ClusterPolicyApplyConfiguration WithName(string? value) { (Metadata ??= new()).Name = value; return this; }
        public ClusterPolicyApplyConfiguration WithSpec(ClusterPolicySpecApplyConfiguration? value) { Spec = value; return this; }
    }

    public sealed class ClusterPolicySpecApplyConfiguration
    {
        [JsonPropertyName("enforce")]
        public bool? Enforce { get; set; }

        [JsonPropertyName("priority")]
        public int? Priority { get; set; }

        public static ClusterPolicySpecApplyConfiguration Create() => new();
        public ClusterPolicySpecApplyConfiguration WithEnforce(bool? value) { Enforce = value; return this; }
        public ClusterPolicySpecApplyConfiguration WithPriority(int? value) { Priority = value; return this; }
    }

    public sealed class ScaleApplyConfiguration : TypeMetaApplyConfiguration, IApplyConfiguration
    {
        [JsonPropertyName("metadata")]
        public ObjectMetaApplyConfiguration? Metadata { get; set; }

        [JsonPropertyName("spec")]
        public ScaleSpecApplyConfiguration? Spec { get; set; }

        string? IApplyConfiguration.Name => Metadata?.Name;
        string? IApplyConfiguration.Namespace => Metadata?.Namespace;

        public static ScaleApplyConfiguration Create(string name, string @namespace) =>
            new ScaleApplyConfiguration
            {
                ApiVersion = "autoscaling/v1",
                Kind = "Scale",
                Metadata = ObjectMetaApplyConfiguration.Create().WithName(name).WithNamespace(@namespace)
            };

        public ScaleApplyConfiguration WithSpec(ScaleSpecApplyConfiguration? value) { Spec = value; return this; }
    }

    public sealed class ScaleSpecApplyConfiguration
    {
        [JsonPropertyName("replicas")]
        public int? Replicas { get; set; }

        public static ScaleSpecApplyConfiguration Create() => new();
        public ScaleSpecApplyConfiguration WithReplicas(int? value) { Replicas = value; return this; }
    }

    private static Scheme CreateScheme() => Scheme.CreateDefault()
        .AddKnownType<Application>(AppGvk, "applications", ResourceScope.Namespaced, hasStatusSubresource: true)
        .AddKnownType<ClusterPolicy>(ClusterPolicyGvk, "clusterpolicies", ResourceScope.Cluster);

    [Fact]
    public async Task FakeClient_TypedApply_MaintainsSparseZeroFalse_FieldOwnership_Conflict_AndPruning()
    {
        IKubeClient client = InMemoryFakeClient.Builder()
            .WithScheme(CreateScheme())
            .WithStatusSubresource<Application>()
            .Build();

        // 1. Manager A applies explicit replicas=0, image, custom_tag — suspend is absent
        var desired = ApplicationApplyConfiguration.Create("demo", "default")
            .WithLabels(new Dictionary<string, string> { ["managed-by"] = "app-ctrl" })
            .WithSpec(ApplicationSpecApplyConfiguration.Create()
                .WithReplicas(0)
                .WithImage("nginx:1.27")
                .WithCustomTag("v1"));

        await client.ApplyAsync(desired, new ApplyOptions { FieldManager = "app-controller", Force = true });

        Assert.NotNull(desired.Metadata?.Uid);
        Assert.NotNull(desired.Metadata?.ResourceVersion);
        Assert.Equal(0, desired.Spec?.Replicas);
        Assert.Equal("nginx:1.27", desired.Spec?.Image);
        Assert.Equal("v1", desired.Spec?.CustomTag);
        Assert.Null(desired.Spec?.Suspend); // absent, NOT defaulted to true

        // 2. Manager B applies ONLY suspend=false — no conflict with manager A
        var ops = ApplicationApplyConfiguration.Create("demo", "default")
            .WithSpec(ApplicationSpecApplyConfiguration.Create()
                .WithSuspend(false));

        await client.ApplyAsync(ops, new ApplyOptions { FieldManager = "ops-controller" });

        Assert.Equal(0, ops.Spec?.Replicas);
        Assert.False(ops.Spec?.Suspend);
        Assert.Equal("nginx:1.27", ops.Spec?.Image);

        // 3. Manager B tries to modify replicas without Force -> 409 Conflict
        var conflict = ApplicationApplyConfiguration.Create("demo", "default")
            .WithSpec(ApplicationSpecApplyConfiguration.Create().WithReplicas(5));
        var err = await Assert.ThrowsAsync<KubeApiException>(() =>
            client.ApplyAsync(conflict, new ApplyOptions { FieldManager = "ops-controller" }));
        Assert.Equal(HttpStatusCode.Conflict, err.StatusCode);

        // 4. Manager B takes ownership of replicas with Force = true while keeping its own suspend=false
        conflict.Spec!.WithSuspend(false);
        await client.ApplyAsync(conflict, new ApplyOptions { FieldManager = "ops-controller", Force = true });
        Assert.Equal(5, conflict.Spec?.Replicas);
        Assert.False(conflict.Spec?.Suspend);

        // 5. Manager A re-applies omitting image (keeps custom_tag only) -> image is pruned, ops fields survive
        var prune = ApplicationApplyConfiguration.Create("demo", "default")
            .WithSpec(ApplicationSpecApplyConfiguration.Create().WithCustomTag("v2"));
        await client.ApplyAsync(prune, new ApplyOptions { FieldManager = "app-controller", Force = true });

        Assert.Equal(5, prune.Spec?.Replicas);
        Assert.False(prune.Spec?.Suspend);
        Assert.Null(prune.Spec?.Image);
        Assert.Equal("v2", prune.Spec?.CustomTag);
    }

    [Fact]
    public async Task FakeClient_StatusAndSubResourceApply_MatchesKubebuilderSsaWorkflow()
    {
        IKubeClient client = InMemoryFakeClient.Builder()
            .WithScheme(CreateScheme())
            .WithStatusSubresource<Application>()
            .Build();

        // Create base object with spec via main ApplyAsync
        var baseApp = ApplicationApplyConfiguration.Create("demo", "default")
            .WithSpec(ApplicationSpecApplyConfiguration.Create().WithReplicas(0));
        await client.ApplyAsync(baseApp, new ApplyOptions { FieldManager = "spec-controller", Force = true });

        // Apply status via SubResource("status").ApplyAsync (exact ref/kubebuilder SSA doc workflow)
        var ts = new DateTime(2026, 12, 28, 9, 0, 0, DateTimeKind.Utc);
        var statusAc = ApplicationApplyConfiguration.Create("demo", "default")
            .WithStatus(ApplicationStatusApplyConfiguration.Create()
                .WithReady(false)
                .WithConditions(ConditionApplyConfiguration.Create()
                    .WithType("Available")
                    .WithStatus("True")
                    .WithReason("Reconciled")
                    .WithMessage("Reconciled successfully")
                    .WithLastTransitionTime(ts)));

        await client.SubResource("status").ApplyAsync(
            statusAc,
            new ApplyOptions { FieldManager = "application-controller", Force = true });

        Assert.Equal(0, statusAc.Spec?.Replicas);
        Assert.False(statusAc.Status?.Ready);
        Assert.Single(statusAc.Status!.Conditions!);
        Assert.Equal("Available", statusAc.Status.Conditions![0].Type);
        Assert.Equal("True", statusAc.Status.Conditions![0].Status);

        // Second status manager adds a distinct condition via Status().ApplyAsync without conflict
        var probeStatus = ApplicationApplyConfiguration.Create("demo", "default")
            .WithStatus(ApplicationStatusApplyConfiguration.Create()
                .WithPhase("Running")
                .WithConditions(ConditionApplyConfiguration.Create()
                    .WithType("Progressing")
                    .WithStatus("False")
                    .WithReason("Complete")
                    .WithLastTransitionTime(ts)));

        await client.Status().ApplyAsync(
            probeStatus,
            new ApplyOptions { FieldManager = "probe-controller" });

        Assert.Equal("Running", probeStatus.Status?.Phase);
        Assert.False(probeStatus.Status?.Ready);
        Assert.Equal(2, probeStatus.Status!.Conditions!.Count);
        Assert.Contains(probeStatus.Status.Conditions, c => c.Type == "Available" && c.Status == "True");
        Assert.Contains(probeStatus.Status.Conditions, c => c.Type == "Progressing" && c.Status == "False");

        // Conflicting update to Available condition by probe-controller without Force fails with 409
        var statusConflict = ApplicationApplyConfiguration.Create("demo", "default")
            .WithStatus(ApplicationStatusApplyConfiguration.Create()
                .WithConditions(ConditionApplyConfiguration.Create()
                    .WithType("Available")
                    .WithStatus("False")));
        var conflictErr = await Assert.ThrowsAsync<KubeApiException>(() =>
            client.Status().ApplyAsync(statusConflict, new ApplyOptions { FieldManager = "probe-controller" }));
        Assert.Equal(HttpStatusCode.Conflict, conflictErr.StatusCode);
    }

    [Fact]
    public async Task FakeClient_ClusterScoped_DryRun_Unstructured_AndScaleApplyWork()
    {
        var fake = InMemoryFakeClient.Builder()
            .WithScheme(CreateScheme())
            .WithStatusSubresource<Application>()
            .Build();
        IKubeClient client = fake;

        // Cluster-scoped resource apply (no namespace)
        var policy = ClusterPolicyApplyConfiguration.Create("global-policy")
            .WithSpec(ClusterPolicySpecApplyConfiguration.Create().WithEnforce(false).WithPriority(0));
        await client.ApplyAsync(policy, new ApplyOptions { FieldManager = "policy-ctrl", Force = true });
        Assert.False(policy.Spec?.Enforce);
        Assert.Equal(0, policy.Spec?.Priority);
        Assert.Null(policy.Metadata?.Namespace);

        // DryRun does not persist
        var dryPolicy = ClusterPolicyApplyConfiguration.Create("dry-policy")
            .WithSpec(ClusterPolicySpecApplyConfiguration.Create().WithPriority(7));
        await client.ApplyAsync(dryPolicy, new ApplyOptions { FieldManager = "policy-ctrl", DryRun = ["All"] });
        Assert.Equal(7, dryPolicy.Spec?.Priority);
        await Assert.ThrowsAsync<KubeApiException>(() => client.GetAsync<ClusterPolicy>(new NamespacedName("", "dry-policy")));

        // UnstructuredApplyConfiguration via ApplyConfiguration.FromUnstructured
        var cm = UnstructuredObject.FromJson("""
            {"apiVersion":"v1","kind":"ConfigMap","metadata":{"name":"cfg","namespace":"default"},"data":{"k":"v"}}
            """);
        await client.ApplyAsync(ApplyConfiguration.FromUnstructured(cm), new ApplyOptions { FieldManager = "cm-ctrl", Force = true });
        Assert.Equal("v", cm.GetNestedString("data", "k"));
        Assert.False(string.IsNullOrEmpty(cm.ResourceVersion));

        // SubResource("scale").ApplyAsync on Deployment
        var dep = UnstructuredObject.FromJson("""
            {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"web","namespace":"default"},"spec":{"replicas":1}}
            """);
        await client.ApplyAsync(ApplyConfiguration.FromUnstructured(dep), new ApplyOptions { FieldManager = "deploy-ctrl", Force = true });
        var scaleAc = ScaleApplyConfiguration.Create("web", "default")
            .WithSpec(ScaleSpecApplyConfiguration.Create().WithReplicas(4));
        await client.SubResource("scale").ApplyAsync(
            ApplyConfiguration.FromUnstructured(dep),
            scaleAc,
            new ApplyOptions { FieldManager = "hpa-ctrl", Force = true });
        var fetchedDep = await client.GetAsync<V1Deployment>(new NamespacedName("default", "web"));
        Assert.Equal(4, fetchedDep.Spec.Replicas);
    }

    [Fact]
    public async Task DelegatingClient_RoutesApplyAndStatusApplyToWriteClient()
    {
        var fake = InMemoryFakeClient.Builder()
            .WithScheme(CreateScheme())
            .WithStatusSubresource<Application>()
            .Build();
        using var cache = fake.CreateCache();

        IKubeClient delegating = new DelegatingClient(fake, cache);

        var app = ApplicationApplyConfiguration.Create("cached-app", "default")
            .WithSpec(ApplicationSpecApplyConfiguration.Create().WithReplicas(0));
        await delegating.ApplyAsync(app, new ApplyOptions { FieldManager = "ctrl", Force = true });

        var statusAc = ApplicationApplyConfiguration.Create("cached-app", "default")
            .WithStatus(ApplicationStatusApplyConfiguration.Create().WithReady(true).WithPhase("Active"));
        await delegating.Status().ApplyAsync(statusAc, new ApplyOptions { FieldManager = "ctrl", Force = true });

        var fetched = await delegating.GetAsync<Application>(new NamespacedName("default", "cached-app"));
        Assert.Equal(0, fetched.Spec.Replicas);
        Assert.True(fetched.Status?.Ready);
        Assert.Equal("Active", fetched.Status?.Phase);
    }

    [Fact]
    public async Task KubernetesApiClient_SendsSparseApplyPatchAndSubResourceRequests_ZeroingOmittedFieldsOnResponse()
    {
        var recorded = new List<(HttpMethod Method, string PathAndQuery, string? ContentType, string Body)>();
        var handler = new RecordingHttpHandler((method, uri, contentType, body) =>
        {
            recorded.Add((method, uri.PathAndQuery, contentType, body));
            if (uri.AbsolutePath.EndsWith("/status", StringComparison.Ordinal))
            {
                return """
                    {"apiVersion":"apps.example.io/v1","kind":"Application","metadata":{"name":"demo","namespace":"default","uid":"u-1","resourceVersion":"2","managedFields":[{"manager":"status-ctrl"}]},"spec":{"replicas":0},"status":{"ready":false,"conditions":[{"type":"Available","status":"True"}]}}
                    """;
            }

            if (uri.AbsolutePath.Contains("/clusterpolicies/", StringComparison.Ordinal))
            {
                return """
                    {"apiVersion":"policy.example.io/v1","kind":"ClusterPolicy","metadata":{"name":"pol","uid":"u-2","resourceVersion":"1"},"spec":{"enforce":false}}
                    """;
            }

            // Main apply response omits status (status subresource drops it)
            return """
                {"apiVersion":"apps.example.io/v1","kind":"Application","metadata":{"name":"demo","namespace":"default","uid":"u-1","resourceVersion":"1","managedFields":[{"manager":"app-ctrl"}]},"spec":{"replicas":0}}
                """;
        });

        using var http = new HttpClient(handler);
        using var apiClient = new KubernetesApiClient(http, new Uri("https://kube.local"), CreateScheme());
        IKubeClient client = apiClient;

        // 1. Main resource apply with explicit 0 and status set on caller (server response drops status -> caller status zeroed!)
        var app = ApplicationApplyConfiguration.Create("demo", "default")
            .WithSpec(ApplicationSpecApplyConfiguration.Create().WithReplicas(0))
            .WithStatus(ApplicationStatusApplyConfiguration.Create().WithReady(true));
        await client.ApplyAsync(app, new ApplyOptions
        {
            FieldManager = "app-ctrl",
            Force = true,
            DryRun = ["All"],
            FieldValidation = "Strict"
        });

        Assert.Single(recorded);
        Assert.Equal(HttpMethod.Patch, recorded[0].Method);
        Assert.Equal(
            "/apis/apps.example.io/v1/namespaces/default/applications/demo?dryRun=All&fieldManager=app-ctrl&fieldValidation=Strict&force=true",
            recorded[0].PathAndQuery);
        Assert.Equal("application/apply-patch+yaml", recorded[0].ContentType);

        var sentMain = JsonNode.Parse(recorded[0].Body)!.AsObject();
        Assert.Equal(0, sentMain["spec"]!["replicas"]!.GetValue<int>());
        Assert.False(sentMain["spec"]!.AsObject().ContainsKey("suspend"));

        // Response populated identity and zeroed status omitted by server
        Assert.Equal("u-1", app.Metadata?.Uid);
        Assert.Equal("1", app.Metadata?.ResourceVersion);
        Assert.Null(app.Status);

        // 2. Status subresource apply
        var statusAc = ApplicationApplyConfiguration.Create("demo", "default")
            .WithStatus(ApplicationStatusApplyConfiguration.Create()
                .WithReady(false)
                .WithConditions(ConditionApplyConfiguration.Create().WithType("Available").WithStatus("True")));
        await client.SubResource("status").ApplyAsync(statusAc, new ApplyOptions { FieldManager = "status-ctrl", Force = true });

        Assert.Equal(
            "/apis/apps.example.io/v1/namespaces/default/applications/demo/status?fieldManager=status-ctrl&force=true",
            recorded[1].PathAndQuery);
        var sentStatus = JsonNode.Parse(recorded[1].Body)!.AsObject();
        Assert.False(sentStatus.ContainsKey("spec"));
        Assert.False(sentStatus["status"]!["ready"]!.GetValue<bool>());
        Assert.Equal("2", statusAc.Metadata?.ResourceVersion);
        Assert.Equal(0, statusAc.Spec?.Replicas);

        // 3. Cluster-scoped apply hits cluster path without /namespaces/
        var policy = ClusterPolicyApplyConfiguration.Create("pol")
            .WithSpec(ClusterPolicySpecApplyConfiguration.Create().WithEnforce(false));
        await client.ApplyAsync(policy, new ApplyOptions { FieldManager = "pol-ctrl" });
        Assert.Equal("/apis/policy.example.io/v1/clusterpolicies/pol?fieldManager=pol-ctrl", recorded[2].PathAndQuery);
        Assert.Equal("u-2", policy.Metadata?.Uid);

        // 4. Missing identity or FieldManager rejected cleanly
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.ApplyAsync(new ApplicationApplyConfiguration(), new ApplyOptions { FieldManager = "x" }));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.ApplyAsync(ApplicationApplyConfiguration.Create("demo", "default")));
    }

    private sealed class RecordingHttpHandler(Func<HttpMethod, Uri, string?, string, string> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            var contentType = request.Content?.Headers.ContentType?.MediaType;
            var responseJson = responder(request.Method, request.RequestUri!, contentType, body);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        }
    }
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(TypedApplyClientTests.Application))]
[JsonSerializable(typeof(TypedApplyClientTests.ClusterPolicy))]
[JsonSerializable(typeof(TypedApplyClientTests.ApplicationApplyConfiguration))]
[JsonSerializable(typeof(TypedApplyClientTests.ApplicationSpecApplyConfiguration))]
[JsonSerializable(typeof(TypedApplyClientTests.ApplicationStatusApplyConfiguration))]
[JsonSerializable(typeof(TypedApplyClientTests.ClusterPolicyApplyConfiguration))]
[JsonSerializable(typeof(TypedApplyClientTests.ClusterPolicySpecApplyConfiguration))]
[JsonSerializable(typeof(TypedApplyClientTests.ScaleApplyConfiguration))]
[JsonSerializable(typeof(TypedApplyClientTests.ScaleSpecApplyConfiguration))]
internal sealed partial class TypedApplyTestJsonContext : JsonSerializerContext
{
    [ModuleInitializer]
    internal static void Register()
    {
        ApplyConfiguration.RegisterJsonContext();
        KubeJsonSerializer.RegisterTypeInfoResolver(Default);
    }
}
