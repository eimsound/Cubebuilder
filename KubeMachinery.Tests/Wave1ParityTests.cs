using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using k8s.Models;
using KubeMachinery.Annotations;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using Xunit;

[assembly: KubebuilderWebhookConfiguration(Mutating = true, Name = "assembly-mutating-cfg")]
[assembly: KubebuilderWebhookConfiguration(Mutating = false)]
[assembly: KubebuilderWebhook(
    Name = "assembly.webhook.kb.io",
    Path = "/validate-assembly",
    Mutating = false,
    Groups = ["cache.example.io"],
    Resources = ["memcacheds"],
    Verbs = ["create"],
    Versions = ["v1"])]

namespace KubeMachinery.Tests;

internal sealed record UnstructuredEnvelope(string Name, UnstructuredObject Resource, List<UnstructuredObject> Items);

[JsonSerializable(typeof(UnstructuredObject))]
[JsonSerializable(typeof(List<UnstructuredObject>))]
[JsonSerializable(typeof(UnstructuredEnvelope))]
internal partial class StandaloneUnstructuredJsonContext : JsonSerializerContext;

public sealed class Wave1ParityTests
{
    [Theory]
    [InlineData("", "")]
    [InlineData("core", "")]
    [InlineData("CORE", "")]
    [InlineData("apps", "apps")]
    [InlineData("batch", "batch")]
    [InlineData("autoscaling", "autoscaling")]
    [InlineData("policy", "policy")]
    [InlineData("extensions", "extensions")]
    public void KubeBuiltInGroups_DomainlessCoreGroups_ResolveCleanly(string group, string expectedApiGroup)
    {
        Assert.True(KubeBuiltInGroups.TryGetBuiltInDomain(group, out var domain));
        Assert.Equal(string.Empty, domain);

        Assert.True(KubeBuiltInGroups.IsBuiltInGroup(group));
        Assert.True(KubeBuiltInGroups.IsBuiltInGroup(group, string.Empty));
        Assert.False(KubeBuiltInGroups.IsBuiltInGroup(group, "k8s.io"));
        Assert.False(KubeBuiltInGroups.IsBuiltInGroup(group, "example.io"));

        Assert.Equal(expectedApiGroup, KubeBuiltInGroups.ResolveApiGroup(group, null));
        Assert.Equal(expectedApiGroup, KubeBuiltInGroups.ResolveApiGroup(group, string.Empty));

        var expectedCustom = string.IsNullOrEmpty(group) ? "example.io" : $"{group.Trim()}.example.io";
        Assert.Equal(expectedCustom, KubeBuiltInGroups.ResolveApiGroup(group, "example.io"));
    }

    [Theory]
    [InlineData("admission")]
    [InlineData("admissionregistration")]
    [InlineData("apiextensions")]
    [InlineData("apiregistration")]
    [InlineData("auditregistration")]
    [InlineData("authentication")]
    [InlineData("authorization")]
    [InlineData("certificates")]
    [InlineData("coordination")]
    [InlineData("discovery")]
    [InlineData("events")]
    [InlineData("flowcontrol.apiserver")]
    [InlineData("imagepolicy")]
    [InlineData("internal.apiserver")]
    [InlineData("metrics")]
    [InlineData("networking")]
    [InlineData("node")]
    [InlineData("rbac.authorization")]
    [InlineData("resource")]
    [InlineData("scheduling")]
    [InlineData("setting")]
    [InlineData("storage")]
    public void KubeBuiltInGroups_K8sIoGroups_And_AlreadyQualifiedGroups_ResolveWithoutDuplicatingDomain(string shortGroup)
    {
        var qualified = $"{shortGroup}.k8s.io";

        Assert.True(KubeBuiltInGroups.TryGetBuiltInDomain(shortGroup, out var domain));
        Assert.Equal("k8s.io", domain);
        Assert.True(KubeBuiltInGroups.TryGetBuiltInDomain(qualified, out var qualifiedDomain));
        Assert.Equal("k8s.io", qualifiedDomain);
        Assert.True(KubeBuiltInGroups.TryNormalizeBuiltInGroup(qualified.ToUpperInvariant(), out var normalizedShort, out var normalizedDomain));
        Assert.Equal(shortGroup, normalizedShort);
        Assert.Equal("k8s.io", normalizedDomain);

        Assert.True(KubeBuiltInGroups.IsBuiltInGroup(shortGroup));
        Assert.True(KubeBuiltInGroups.IsBuiltInGroup(shortGroup, "k8s.io"));
        Assert.False(KubeBuiltInGroups.IsBuiltInGroup(shortGroup, string.Empty));
        Assert.False(KubeBuiltInGroups.IsBuiltInGroup(shortGroup, "example.io"));

        Assert.True(KubeBuiltInGroups.IsBuiltInGroup(qualified));
        Assert.True(KubeBuiltInGroups.IsBuiltInGroup(qualified, string.Empty));
        Assert.True(KubeBuiltInGroups.IsBuiltInGroup(qualified, "k8s.io"));
        Assert.False(KubeBuiltInGroups.IsBuiltInGroup(qualified, "example.io"));

        Assert.Equal(qualified, KubeBuiltInGroups.ResolveApiGroup(shortGroup, null));
        Assert.Equal(qualified, KubeBuiltInGroups.ResolveApiGroup(shortGroup, string.Empty));
        Assert.Equal(qualified, KubeBuiltInGroups.ResolveApiGroup(shortGroup, "k8s.io"));
        Assert.Equal(qualified, KubeBuiltInGroups.ResolveApiGroup(qualified, null));
        Assert.Equal(qualified, KubeBuiltInGroups.ResolveApiGroup(qualified, string.Empty));
        Assert.Equal(qualified, KubeBuiltInGroups.ResolveApiGroup(qualified, "k8s.io"));
        Assert.Equal($"{shortGroup}.example.io", KubeBuiltInGroups.ResolveApiGroup(shortGroup, "example.io"));
    }

    [Fact]
    public void KubeBuiltInGroups_HandlesUnknownAndNullGroupsCleanly()
    {
        Assert.False(KubeBuiltInGroups.TryGetBuiltInDomain(null, out var d1));
        Assert.Equal(string.Empty, d1);
        Assert.False(KubeBuiltInGroups.TryGetBuiltInDomain("   ", out var d2));
        Assert.Equal(string.Empty, d2);
        Assert.False(KubeBuiltInGroups.IsBuiltInGroup(null));
        Assert.False(KubeBuiltInGroups.IsBuiltInGroup("cache"));
        Assert.False(KubeBuiltInGroups.IsBuiltInGroup("apps.k8s.io"));
        Assert.False(KubeBuiltInGroups.IsBuiltInGroup("gateway.networking.k8s.io"));

        Assert.Equal(string.Empty, KubeBuiltInGroups.ResolveApiGroup(null, null));
        Assert.Equal("cache.example.io", KubeBuiltInGroups.ResolveApiGroup("cache", "example.io"));
        Assert.Equal("gateway.networking.k8s.io", KubeBuiltInGroups.ResolveApiGroup("gateway.networking.k8s.io", "k8s.io"));
    }

    [KubebuilderResource(Group = "test.io", Version = "v1", Kind = "Node")]
    private sealed class CustomNode : CustomResource;

    [KubebuilderResource(Group = "cluster.test.io", Version = "v1", Kind = "Node", Scope = ResourceScope.Cluster)]
    private sealed class ExplicitClusterCustomNode : CustomResource;

    [KubebuilderResource(Group = "test.io", Version = "v1", Kind = "PriorityClass")]
    private sealed class CustomPriorityClass : CustomResource;

    [KubebuilderResource(Group = "test.io", Version = "v1", Kind = "FlowSchema")]
    private sealed class CustomFlowSchema : CustomResource;

    [KubebuilderResource(Group = "rbac.example.io", Version = "v1", Kind = "ClusterRole")]
    private sealed class CustomClusterRole : CustomResource;

    [Fact]
    public void ExpandedBuiltInScheme_And_KubeJsonContext_CoverAllNewResourcesListsAndDiscoveryTypes()
    {
        Assert.False(JsonSerializer.IsReflectionEnabledByDefault);
        var scheme = Scheme.CreateDefault();

        VerifyBuiltIn<V1HorizontalPodAutoscaler, V1HorizontalPodAutoscalerList>(
            "autoscaling", "v1", "HorizontalPodAutoscaler", "horizontalpodautoscalers", ResourceScope.Namespaced, true);
        VerifyBuiltIn<V1PriorityClass, V1PriorityClassList>(
            "scheduling.k8s.io", "v1", "PriorityClass", "priorityclasses", ResourceScope.Cluster, false);
        VerifyBuiltIn<V1RuntimeClass, V1RuntimeClassList>(
            "node.k8s.io", "v1", "RuntimeClass", "runtimeclasses", ResourceScope.Cluster, false);
        VerifyBuiltIn<V1CertificateSigningRequest, V1CertificateSigningRequestList>(
            "certificates.k8s.io", "v1", "CertificateSigningRequest", "certificatesigningrequests", ResourceScope.Cluster, true);
        VerifyBuiltIn<V1CSIDriver, V1CSIDriverList>(
            "storage.k8s.io", "v1", "CSIDriver", "csidrivers", ResourceScope.Cluster, false);
        VerifyBuiltIn<V1CSINode, V1CSINodeList>(
            "storage.k8s.io", "v1", "CSINode", "csinodes", ResourceScope.Cluster, true);
        VerifyBuiltIn<V1VolumeAttachment, V1VolumeAttachmentList>(
            "storage.k8s.io", "v1", "VolumeAttachment", "volumeattachments", ResourceScope.Cluster, true);
        VerifyBuiltIn<V1CSIStorageCapacity, V1CSIStorageCapacityList>(
            "storage.k8s.io", "v1", "CSIStorageCapacity", "csistoragecapacities", ResourceScope.Namespaced, false);
        VerifyBuiltIn<V1ValidatingAdmissionPolicy, V1ValidatingAdmissionPolicyList>(
            "admissionregistration.k8s.io", "v1", "ValidatingAdmissionPolicy", "validatingadmissionpolicies", ResourceScope.Cluster, true);
        VerifyBuiltIn<V1ValidatingAdmissionPolicyBinding, V1ValidatingAdmissionPolicyBindingList>(
            "admissionregistration.k8s.io", "v1", "ValidatingAdmissionPolicyBinding", "validatingadmissionpolicybindings", ResourceScope.Cluster, false);
        VerifyBuiltIn<V1APIService, V1APIServiceList>(
            "apiregistration.k8s.io", "v1", "APIService", "apiservices", ResourceScope.Cluster, true);
        VerifyBuiltIn<V1FlowSchema, V1FlowSchemaList>(
            "flowcontrol.apiserver.k8s.io", "v1", "FlowSchema", "flowschemas", ResourceScope.Cluster, true);
        VerifyBuiltIn<V1PriorityLevelConfiguration, V1PriorityLevelConfigurationList>(
            "flowcontrol.apiserver.k8s.io", "v1", "PriorityLevelConfiguration", "prioritylevelconfigurations", ResourceScope.Cluster, true);

        // Verify InferDefaultScope recognizes canonical built-in (group, kind) pairs as Cluster-scoped,
        // while custom API groups sharing built-in Kind names default to Namespaced unless explicitly overridden.
        var builtInInferredScheme = new Scheme()
            .AddKnownType<V1Namespace>()
            .AddKnownType<V1Node>()
            .AddKnownType<V1PersistentVolume>()
            .AddKnownType<V1ClusterRole>()
            .AddKnownType<V1PriorityClass>()
            .AddKnownType<V1RuntimeClass>()
            .AddKnownType<V1CSINode>()
            .AddKnownType<V1FlowSchema>()
            .AddKnownType<V1ValidatingAdmissionPolicy>()
            .AddKnownType<V1APIService>();
        Assert.False(builtInInferredScheme.IsNamespaced<V1Namespace>());
        Assert.False(builtInInferredScheme.IsNamespaced<V1Node>());
        Assert.False(builtInInferredScheme.IsNamespaced<V1PersistentVolume>());
        Assert.False(builtInInferredScheme.IsNamespaced<V1ClusterRole>());
        Assert.False(builtInInferredScheme.IsNamespaced<V1PriorityClass>());
        Assert.False(builtInInferredScheme.IsNamespaced<V1RuntimeClass>());
        Assert.False(builtInInferredScheme.IsNamespaced<V1CSINode>());
        Assert.False(builtInInferredScheme.IsNamespaced<V1FlowSchema>());
        Assert.False(builtInInferredScheme.IsNamespaced<V1ValidatingAdmissionPolicy>());
        Assert.False(builtInInferredScheme.IsNamespaced<V1APIService>());

        var customInferredScheme = new Scheme()
            .AddKnownType<CustomNode>()
            .AddKnownType<ExplicitClusterCustomNode>()
            .AddKnownType<CustomPriorityClass>()
            .AddKnownType<CustomFlowSchema>()
            .AddKnownType<CustomClusterRole>();
        Assert.True(customInferredScheme.IsNamespaced<CustomNode>());
        Assert.False(customInferredScheme.IsNamespaced<ExplicitClusterCustomNode>());
        Assert.True(customInferredScheme.IsNamespaced<CustomPriorityClass>());
        Assert.True(customInferredScheme.IsNamespaced<CustomFlowSchema>());
        Assert.True(customInferredScheme.IsNamespaced<CustomClusterRole>());

        // Verify discovery wire models round-trip without reflection
        var groupList = new V1APIGroupList
        {
            ApiVersion = "v1",
            Kind = "APIGroupList",
            Groups =
            [
                new V1APIGroup
                {
                    Name = "apps",
                    PreferredVersion = new V1GroupVersionForDiscovery { GroupVersion = "apps/v1", Version = "v1" },
                    Versions = [new V1GroupVersionForDiscovery { GroupVersion = "apps/v1", Version = "v1" }],
                    ServerAddressByClientCIDRs =
                    [
                        new V1ServerAddressByClientCIDR { ClientCIDR = "0.0.0.0/0", ServerAddress = "10.0.0.1:6443" }
                    ]
                }
            ]
        };
        var groupListJson = KubeJsonSerializer.Serialize(groupList);
        var groupListRoundTrip = KubeJsonSerializer.Deserialize<V1APIGroupList>(groupListJson)!;
        Assert.Equal("apps/v1", Assert.Single(groupListRoundTrip.Groups).PreferredVersion.GroupVersion);
        Assert.Equal("10.0.0.1:6443", Assert.Single(groupListRoundTrip.Groups[0].ServerAddressByClientCIDRs).ServerAddress);

        var apiVersions = new V1APIVersions
        {
            ApiVersion = "v1",
            Kind = "APIVersions",
            Versions = ["v1"],
            ServerAddressByClientCIDRs =
            [
                new V1ServerAddressByClientCIDR { ClientCIDR = "0.0.0.0/0", ServerAddress = "10.0.0.1:6443" }
            ]
        };
        var apiVersionsRoundTrip = KubeJsonSerializer.Deserialize<V1APIVersions>(KubeJsonSerializer.Serialize(apiVersions))!;
        Assert.Equal(["v1"], apiVersionsRoundTrip.Versions);

        // Verify Dictionary<string, object?> and List<object?> in KubeJsonContext
        Assert.NotNull(KubeJsonContext.Default.GetTypeInfo(typeof(Dictionary<string, object?>)));
        Assert.NotNull(KubeJsonContext.Default.GetTypeInfo(typeof(List<object?>)));
        var untypedMap = new Dictionary<string, object?>
        {
            ["name"] = "demo",
            ["count"] = 3,
            ["items"] = new List<object?> { "a", 2, true }
        };
        var mapJson = KubeJsonSerializer.Serialize(untypedMap);
        var deserializedMap = KubeJsonSerializer.Deserialize<Dictionary<string, object?>>(mapJson)!;
        Assert.Equal("demo", ((JsonElement)deserializedMap["name"]!).GetString());
        var deserializedList = KubeJsonSerializer.Deserialize<List<object?>>("""["x",7,false]""")!;
        Assert.Equal(3, deserializedList.Count);

        void VerifyBuiltIn<T, TList>(
            string group,
            string version,
            string kind,
            string plural,
            ResourceScope expectedScope,
            bool expectedStatus)
            where T : k8s.IKubernetesObject<V1ObjectMeta>, new()
            where TList : new()
        {
            var gvk = new GroupVersionKind(group, version, kind);
            Assert.True(scheme.TryGetEntry(typeof(T), out var entry));
            Assert.Equal(gvk, entry.Gvk);
            Assert.Equal(new GroupVersionResource(group, version, plural), entry.Gvr);
            Assert.Equal(expectedScope, entry.Scope);
            Assert.Equal(expectedStatus, entry.HasStatusSubresource);
            Assert.Equal(typeof(TList), entry.ListType);

            var list = new TList();
            var listJson = KubeJsonSerializer.Serialize(list);
            Assert.NotNull(KubeJsonSerializer.Deserialize<TList>(listJson));
        }
    }

    [Fact]
    public void UnstructuredObject_SerializesCleanlyWithStandaloneUserJsonSerializerContext()
    {
        Assert.Equal(JsonTypeInfoKind.None, StandaloneUnstructuredJsonContext.Default.UnstructuredObject.Kind);
        Assert.DoesNotContain(KubeJsonContext.Default.Options.Converters, c => c is UnstructuredObjectJsonConverter);

        var resource = UnstructuredObject.FromJson(
            """{"apiVersion":"cache.example.io/v1","kind":"Memcached","metadata":{"name":"mc-1","namespace":"default"},"spec":{"size":3}}""");
        var envelope = new UnstructuredEnvelope("bundle", resource, [resource.DeepCopy()]);

        var json = JsonSerializer.Serialize(envelope, StandaloneUnstructuredJsonContext.Default.UnstructuredEnvelope);
        Assert.DoesNotContain("\"Content\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"GroupVersionKind\"", json, StringComparison.OrdinalIgnoreCase);

        var parsed = JsonNode.Parse(json)!.AsObject();
        Assert.Equal("mc-1", parsed["Resource"]!["metadata"]!["name"]!.GetValue<string>());
        Assert.Equal(3, parsed["Resource"]!["spec"]!["size"]!.GetValue<int>());

        var roundTrip = JsonSerializer.Deserialize(json, StandaloneUnstructuredJsonContext.Default.UnstructuredEnvelope)!;
        Assert.Equal("bundle", roundTrip.Name);
        Assert.Equal("Memcached", roundTrip.Resource.Kind);
        Assert.Equal("mc-1", roundTrip.Resource.Name);
        Assert.Equal(3, roundTrip.Resource.GetNestedInt64("spec", "size"));
        Assert.Single(roundTrip.Items);
        Assert.Equal("mc-1", roundTrip.Items[0].Name);
    }

    [Fact]
    public void KubeDeepCopyHelper_NewOverloads_AreNullSafeAndIsolateMutations()
    {
        Assert.Null(KubeDeepCopyHelper.DeepCopy((V1LabelSelector?)null));
        Assert.Null(KubeDeepCopyHelper.DeepCopy((V1LabelSelectorRequirement?)null));
        Assert.Null(KubeDeepCopyHelper.DeepCopy((V1LocalObjectReference?)null));
        Assert.Null(KubeDeepCopyHelper.DeepCopy((V1ObjectReference?)null));
        Assert.Null(KubeDeepCopyHelper.DeepCopy((V1TypedLocalObjectReference?)null));
        Assert.Null(KubeDeepCopyHelper.DeepCopy((V1TypedObjectReference?)null));
        Assert.Null(KubeDeepCopyHelper.DeepCopy((V1ResourceRequirements?)null));
        Assert.Null(KubeDeepCopyHelper.DeepCopy((Corev1ResourceClaim?)null));
        Assert.Null(KubeDeepCopyHelper.DeepCopy((V1EnvVar?)null));
        Assert.Null(KubeDeepCopyHelper.DeepCopy((V1EnvVarSource?)null));
        Assert.Null(KubeDeepCopyHelper.DeepCopy((V1ObjectFieldSelector?)null));
        Assert.Null(KubeDeepCopyHelper.DeepCopy((V1ResourceFieldSelector?)null));
        Assert.Null(KubeDeepCopyHelper.DeepCopy((V1ConfigMapKeySelector?)null));
        Assert.Null(KubeDeepCopyHelper.DeepCopy((V1SecretKeySelector?)null));
        Assert.Null(KubeDeepCopyHelper.DeepCopy((V1FileKeySelector?)null));

        var selector = new V1LabelSelector
        {
            MatchLabels = new Dictionary<string, string> { ["app"] = "demo" },
            MatchExpressions =
            [
                new V1LabelSelectorRequirement { Key = "tier", OperatorProperty = "In", Values = ["web", "api"] }
            ]
        };
        var selectorCopy = KubeDeepCopyHelper.DeepCopy(selector);
        Assert.Equal(KubeJsonSerializer.Serialize(selector), KubeJsonSerializer.Serialize(selectorCopy));
        selectorCopy.MatchLabels["app"] = "mutated";
        selectorCopy.MatchExpressions[0].Key = "mutated";
        selectorCopy.MatchExpressions[0].Values[0] = "mutated";
        Assert.Equal("demo", selector.MatchLabels["app"]);
        Assert.Equal("tier", selector.MatchExpressions[0].Key);
        Assert.Equal("web", selector.MatchExpressions[0].Values[0]);

        var localRef = new V1LocalObjectReference { Name = "pull-secret" };
        var localRefCopy = KubeDeepCopyHelper.DeepCopy(localRef);
        localRefCopy.Name = "changed";
        Assert.Equal("pull-secret", localRef.Name);

        var objRef = new V1ObjectReference
        {
            ApiVersion = "v1",
            Kind = "Secret",
            Name = "db-creds",
            NamespaceProperty = "prod",
            Uid = "uid-1",
            ResourceVersion = "42",
            FieldPath = "data.password"
        };
        var objRefCopy = KubeDeepCopyHelper.DeepCopy(objRef);
        Assert.Equal(KubeJsonSerializer.Serialize(objRef), KubeJsonSerializer.Serialize(objRefCopy));
        objRefCopy.Name = "changed";
        objRefCopy.NamespaceProperty = "other";
        Assert.Equal("db-creds", objRef.Name);
        Assert.Equal("prod", objRef.NamespaceProperty);

        var typedLocalRef = new V1TypedLocalObjectReference
        {
            ApiGroup = "storage.example.io",
            Kind = "BackupSnapshot",
            Name = "snap-1"
        };
        var typedLocalCopy = KubeDeepCopyHelper.DeepCopy(typedLocalRef);
        Assert.Equal(KubeJsonSerializer.Serialize(typedLocalRef), KubeJsonSerializer.Serialize(typedLocalCopy));
        typedLocalCopy.Name = "changed";
        Assert.Equal("snap-1", typedLocalRef.Name);

        var typedObjRef = new V1TypedObjectReference
        {
            ApiGroup = "storage.example.io",
            Kind = "BackupSnapshot",
            Name = "snap-2",
            NamespaceProperty = "backups"
        };
        var typedObjCopy = KubeDeepCopyHelper.DeepCopy(typedObjRef);
        Assert.Equal(KubeJsonSerializer.Serialize(typedObjRef), KubeJsonSerializer.Serialize(typedObjCopy));
        typedObjCopy.NamespaceProperty = "changed";
        Assert.Equal("backups", typedObjRef.NamespaceProperty);

        var resources = new V1ResourceRequirements
        {
            Limits = new Dictionary<string, ResourceQuantity> { ["cpu"] = new("500m"), ["memory"] = new("256Mi") },
            Requests = new Dictionary<string, ResourceQuantity> { ["cpu"] = new("250m") },
            Claims = [new Corev1ResourceClaim { Name = "gpu", Request = "gpu-req" }]
        };
        var resourcesCopy = KubeDeepCopyHelper.DeepCopy(resources);
        Assert.Equal(KubeJsonSerializer.Serialize(resources), KubeJsonSerializer.Serialize(resourcesCopy));
        Assert.NotSame(resources.Limits["cpu"], resourcesCopy.Limits["cpu"]);
        resourcesCopy.Limits["cpu"] = new ResourceQuantity("2");
        resourcesCopy.Requests.Clear();
        resourcesCopy.Claims[0].Name = "mutated";
        resourcesCopy.Claims[0].Request = "mutated";
        Assert.Equal(new ResourceQuantity("500m"), resources.Limits["cpu"]);
        Assert.Single(resources.Requests);
        Assert.Equal("gpu", resources.Claims[0].Name);
        Assert.Equal("gpu-req", resources.Claims[0].Request);

        var env = new V1EnvVar
        {
            Name = "APP_SECRET",
            Value = "fallback",
            ValueFrom = new V1EnvVarSource
            {
                ConfigMapKeyRef = new V1ConfigMapKeySelector { Name = "cm", Key = "cm-key", Optional = true },
                SecretKeyRef = new V1SecretKeySelector { Name = "sec", Key = "sec-key", Optional = false },
                FieldRef = new V1ObjectFieldSelector { ApiVersion = "v1", FieldPath = "metadata.name" },
                ResourceFieldRef = new V1ResourceFieldSelector
                {
                    ContainerName = "manager",
                    Resource = "limits.memory",
                    Divisor = new ResourceQuantity("1Mi")
                },
                FileKeyRef = new V1FileKeySelector
                {
                    VolumeName = "env-vol",
                    Path = "config.env",
                    Key = "FILE_KEY",
                    Optional = false
                }
            }
        };
        var envCopy = KubeDeepCopyHelper.DeepCopy(env);
        Assert.Equal(KubeJsonSerializer.Serialize(env), KubeJsonSerializer.Serialize(envCopy));
        Assert.NotSame(env.ValueFrom.ResourceFieldRef.Divisor, envCopy.ValueFrom.ResourceFieldRef.Divisor);
        envCopy.Name = "CHANGED";
        envCopy.ValueFrom.ConfigMapKeyRef.Name = "other-cm";
        envCopy.ValueFrom.SecretKeyRef.Key = "other-key";
        envCopy.ValueFrom.FieldRef.FieldPath = "metadata.uid";
        envCopy.ValueFrom.ResourceFieldRef.Divisor = new ResourceQuantity("1Gi");
        envCopy.ValueFrom.FileKeyRef.Key = "OTHER_FILE_KEY";
        Assert.Equal("APP_SECRET", env.Name);
        Assert.Equal("cm", env.ValueFrom.ConfigMapKeyRef.Name);
        Assert.Equal("sec-key", env.ValueFrom.SecretKeyRef.Key);
        Assert.Equal("metadata.name", env.ValueFrom.FieldRef.FieldPath);
        Assert.Equal(new ResourceQuantity("1Mi"), env.ValueFrom.ResourceFieldRef.Divisor);
        Assert.Equal("FILE_KEY", env.ValueFrom.FileKeyRef.Key);
    }

    [KubebuilderTitle("Sample Resource")]
    [KubebuilderExternalDocs(Url = "https://example.io/docs", Description = "Reference docs")]
    [KubebuilderSelectableField(JsonPath = ".spec.mode")]
    [KubebuilderSelectableField(JsonPath = ".status.phase")]
    [KubebuilderMetadata(Annotations = ["cert-manager.io/inject-ca-from-secret=system/ca"], Labels = ["app=demo"])]
    [KubebuilderMetadata(Labels = ["tier=control-plane"])]
    [KubebuilderWebhookConfiguration(Mutating = false, Name = "class-webhook-cfg")]
    [KubebuilderWebhookConfiguration(Mutating = true)]
    private sealed class AnnotatedClassSample
    {
        [KubebuilderImmutable]
        [KubebuilderExample("ha")]
        [KubebuilderTitle("Deployment Mode")]
        [KubebuilderExternalDocs(Url = "https://example.io/mode")]
        public string Mode { get; set; } = "ha";

        [KubebuilderWebhook(
            Name = "method.webhook.kb.io",
            Path = "/mutate-method",
            Mutating = true,
            Groups = ["cache.example.io"],
            Resources = ["memcacheds"],
            Verbs = ["create"],
            Versions = ["v1"])]
        public static void Handle()
        {
        }
    }

    [KubebuilderTitle("Struct Title")]
    [KubebuilderExternalDocs(Url = "https://example.io/struct")]
    [KubebuilderWebhookConfiguration(Mutating = false, Name = "struct-webhook-cfg")]
    [KubebuilderWebhook(
        Name = "struct.webhook.kb.io",
        Path = "/validate-struct",
        Mutating = false,
        Groups = ["cache.example.io"],
        Resources = ["memcacheds"],
        Verbs = ["update"],
        Versions = ["v1"])]
    private readonly struct AnnotatedStructSample;

    [Fact]
    public void MarkerAttributes_HaveExpectedTargetsMultiplicityAndNullableBackingValues()
    {
        VerifyUsage<KubebuilderImmutableAttribute>(
            AttributeTargets.Property, allowMultiple: false);
        VerifyUsage<KubebuilderExampleAttribute>(
            AttributeTargets.Property, allowMultiple: false);
        VerifyUsage<KubebuilderTitleAttribute>(
            AttributeTargets.Property | AttributeTargets.Class | AttributeTargets.Struct, allowMultiple: false);
        VerifyUsage<KubebuilderExternalDocsAttribute>(
            AttributeTargets.Property | AttributeTargets.Class | AttributeTargets.Struct, allowMultiple: false);
        VerifyUsage<KubebuilderSelectableFieldAttribute>(
            AttributeTargets.Class, allowMultiple: true);
        VerifyUsage<KubebuilderMetadataAttribute>(
            AttributeTargets.Class, allowMultiple: true);
        VerifyUsage<KubebuilderWebhookConfigurationAttribute>(
            AttributeTargets.Assembly | AttributeTargets.Class | AttributeTargets.Struct, allowMultiple: true);
        VerifyUsage<KubebuilderWebhookAttribute>(
            AttributeTargets.Assembly | AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method, allowMultiple: true);

        Assert.Empty(typeof(KubebuilderImmutableAttribute)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly));
        Assert.Single(typeof(KubebuilderImmutableAttribute).GetConstructors());

        Assert.Equal("Sample Resource", typeof(AnnotatedClassSample).GetCustomAttribute<KubebuilderTitleAttribute>()!.Title);
        var classDocs = typeof(AnnotatedClassSample).GetCustomAttribute<KubebuilderExternalDocsAttribute>()!;
        Assert.Equal("https://example.io/docs", classDocs.Url);
        Assert.Equal("Reference docs", classDocs.Description);

        var prop = typeof(AnnotatedClassSample).GetProperty(nameof(AnnotatedClassSample.Mode))!;
        Assert.NotNull(prop.GetCustomAttribute<KubebuilderImmutableAttribute>());
        Assert.Equal("ha", prop.GetCustomAttribute<KubebuilderExampleAttribute>()!.Value);
        Assert.Equal("Deployment Mode", prop.GetCustomAttribute<KubebuilderTitleAttribute>()!.Title);
        var propDocs = prop.GetCustomAttribute<KubebuilderExternalDocsAttribute>()!;
        Assert.Equal("https://example.io/mode", propDocs.Url);
        Assert.Null(propDocs.Description);

        Assert.Equal("Struct Title", typeof(AnnotatedStructSample).GetCustomAttribute<KubebuilderTitleAttribute>()!.Title);
        Assert.Equal("https://example.io/struct", typeof(AnnotatedStructSample).GetCustomAttribute<KubebuilderExternalDocsAttribute>()!.Url);
        Assert.NotNull(typeof(AnnotatedStructSample).GetCustomAttribute<KubebuilderWebhookAttribute>());

        var selectable = typeof(AnnotatedClassSample).GetCustomAttributes<KubebuilderSelectableFieldAttribute>().ToArray();
        Assert.Equal([".spec.mode", ".status.phase"], selectable.Select(s => s.JsonPath));

        var metadata = typeof(AnnotatedClassSample).GetCustomAttributes<KubebuilderMetadataAttribute>().ToArray();
        Assert.Equal(2, metadata.Length);
        Assert.Equal(["cert-manager.io/inject-ca-from-secret=system/ca"], metadata[0].Annotations!);
        Assert.Equal(["app=demo"], metadata[0].Labels!);
        Assert.Null(metadata[1].Annotations);
        Assert.Equal(["tier=control-plane"], metadata[1].Labels!);

        var structWebhookCfg = typeof(AnnotatedStructSample).GetCustomAttribute<KubebuilderWebhookConfigurationAttribute>()!;
        Assert.Equal("struct-webhook-cfg", structWebhookCfg.Name);
        Assert.False(structWebhookCfg.Mutating);

        var classWebhookCfgs = typeof(AnnotatedClassSample).GetCustomAttributes<KubebuilderWebhookConfigurationAttribute>().ToArray();
        Assert.Equal(2, classWebhookCfgs.Length);
        Assert.Equal("class-webhook-cfg", classWebhookCfgs.Single(c => !c.Mutating).Name);
        Assert.Null(classWebhookCfgs.Single(c => c.Mutating).Name);

        var asmWebhookCfgs = typeof(Wave1ParityTests).Assembly.GetCustomAttributes<KubebuilderWebhookConfigurationAttribute>().ToArray();
        Assert.Contains(asmWebhookCfgs, c => c.Mutating && c.Name == "assembly-mutating-cfg");
        Assert.Contains(asmWebhookCfgs, c => !c.Mutating && c.Name is null);
        Assert.Contains(
            typeof(Wave1ParityTests).Assembly.GetCustomAttributes<KubebuilderWebhookAttribute>(),
            w => w.Name == "assembly.webhook.kb.io");

        static void VerifyUsage<TAttr>(AttributeTargets expectedTargets, bool allowMultiple) where TAttr : Attribute
        {
            var usage = typeof(TAttr).GetCustomAttribute<AttributeUsageAttribute>()!;
            Assert.Equal(expectedTargets, usage.ValidOn);
            Assert.Equal(allowMultiple, usage.AllowMultiple);
            Assert.False(usage.Inherited);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MultiLineYaml_PrefersBlockLiteralWhenFaithful_And_FallsBackToLosslessDoubleQuotedForEdgeCases(bool quoteNecessaryStrings)
    {
        var literalCases = new Dictionary<string, string>
        {
            ["script"] = "#!/bin/sh\nset -eu\necho \"hello\"\n",
            ["noTrailingNewline"] = "first line\nsecond line",
            ["paragraphs"] = "para 1\n\npara 2\n",
            ["indentedBody"] = "server {\n  listen 8080;\n}\n",
            ["leadingIndent"] = "  indented first\nnormal second",
            ["leadingNewline"] = "\nstarts after blank line\nsecond line",
            ["docMarkers"] = "---\nkey: value\n...\n",
            ["unicode"] = "你好\n世界 🚀\n"
        };

        var literalYaml = KubeYamlSerializer.Serialize(literalCases, quoteNecessaryStrings).ReplaceLineEndings("\n");
        Assert.Contains("script: |\n", literalYaml);
        Assert.Contains("noTrailingNewline: |-\n", literalYaml);
        Assert.DoesNotContain("\\n", literalYaml);
        Assert.Equal(literalCases, KubeYamlSerializer.Deserialize<Dictionary<string, string>>(literalYaml));

        var edgeCases = new Dictionary<string, string>
        {
            ["onlyNewline"] = "\n",
            ["doubleNewline"] = "\n\n",
            ["trailingBlankLines"] = "line1\nline2\n\n",
            ["trailingSpaceAtEnd"] = "line1\nline2 ",
            ["trailingSpaceBeforeNewline"] = "line1 \nline2",
            ["spaceOnlyFirstLine"] = " \nline2",
            ["spaceOnlyMiddleLine"] = "line1\n  \nline2",
            ["crlf"] = "windows\r\nline2\r\n",
            ["tab"] = "col1\tcol2\nrow2\tval2\n",
            ["nextLineControl"] = "a\u0085b\nc",
            ["c1StartControl"] = "a\u0080\nb",
            ["c1EndControl"] = "a\u009f\nb",
            ["bomControl"] = "a\ufeff\nb",
            ["nonCharFffe"] = "a\ufffe\nb",
            ["nonCharFfff"] = "a\uffff\nb",
            ["lineSeparator"] = "a\u2028b\nc",
            ["paragraphSeparator"] = "a\u2029b\nc",
            ["delControl"] = "a\u007fb\nc",
            ["multiline\nkey"] = "value1\nvalue2\n"
        };

        var edgeYaml = KubeYamlSerializer.Serialize(edgeCases, quoteNecessaryStrings);
        Assert.Contains("\"multiline\\nkey\"", edgeYaml);
        Assert.DoesNotContain("? |", edgeYaml);
        Assert.DoesNotContain("\u0080", edgeYaml, StringComparison.Ordinal);
        Assert.DoesNotContain("\u009f", edgeYaml, StringComparison.Ordinal);
        Assert.Contains("bomControl: \"", edgeYaml, StringComparison.Ordinal);
        Assert.DoesNotContain("\ufffe", edgeYaml, StringComparison.Ordinal);
        Assert.DoesNotContain("\uffff", edgeYaml, StringComparison.Ordinal);
        var roundTripEdge = KubeYamlSerializer.Deserialize<Dictionary<string, string>>(edgeYaml)!;
        Assert.Equal(edgeCases, roundTripEdge);

        // Also verify multi-document UnstructuredObject round-trip preserves all literal and edge-case strings losslessly
        var doc1 = new UnstructuredObject { ApiVersion = "v1", Kind = "ConfigMap", Name = "cm-literal" };
        foreach (var (k, v) in literalCases) doc1.SetNestedValue(v, "data", k);
        var doc2 = new UnstructuredObject { ApiVersion = "v1", Kind = "ConfigMap", Name = "cm-edge" };
        foreach (var (k, v) in edgeCases) doc2.SetNestedValue(v, "data", k);

        var multiDoc = UnstructuredObject.ToYamlDocuments([doc1, doc2]);
        var reparsedDocs = UnstructuredObject.FromYamlDocuments(multiDoc);
        Assert.Equal(2, reparsedDocs.Count);
        Assert.Equal(literalCases, reparsedDocs[0].GetNestedStringMap("data"));
        Assert.Equal(edgeCases, reparsedDocs[1].GetNestedStringMap("data"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void YamlWriter_ForcesEscapedDoubleQuotedScalars_ForSingleAndMultiLineProhibitedCodePoints(bool quoteNecessaryStrings)
    {
        foreach (var quotedCase in new[] { "a\tb", "a\t\nb", "a\ufeffb", "\ufeffa\nb" })
        {
            var quotedYaml = KubeYamlSerializer.Serialize(quotedCase, quoteNecessaryStrings).Trim();
            Assert.StartsWith("\"", quotedYaml, StringComparison.Ordinal);
            Assert.EndsWith("\"", quotedYaml, StringComparison.Ordinal);
            Assert.Equal(quotedCase, KubeYamlSerializer.Deserialize<string>(quotedYaml));
        }

        (string Input, char ForbiddenChar)[] cases =
        [
            ("a\0b", '\0'),
            ("a\u001fb", '\u001f'),
            ("a\u007fb", '\u007f'),
            ("a\u007f\nb", '\u007f'),
            ("a\u0080b", '\u0080'),
            ("a\u0080\nb", '\u0080'),
            ("a\u0085b", '\u0085'),
            ("a\u0085\nb", '\u0085'),
            ("a\u009fb", '\u009f'),
            ("a\u009f\nb", '\u009f'),
            ("a\u2028b", '\u2028'),
            ("a\u2028\nb", '\u2028'),
            ("a\u2029b", '\u2029'),
            ("a\u2029\nb", '\u2029'),
            ("a\ufffeb", '\ufffe'),
            ("a\ufffe\nb", '\ufffe'),
            ("a\uffffb", '\uffff'),
            ("a\uffff\nb", '\uffff')
        ];

        foreach (var (input, forbidden) in cases)
        {
            var yaml = KubeYamlSerializer.Serialize(input, quoteNecessaryStrings).Trim();
            Assert.StartsWith("\"", yaml);
            Assert.EndsWith("\"", yaml);
            Assert.DoesNotContain(forbidden, yaml);
            Assert.Equal(input, KubeYamlSerializer.Deserialize<string>(yaml));
        }

        // Verify unpaired surrogates are routed to DoubleQuoted rather than plain/single-quoted/literal:
        // YamlDotNet rejects orphaned high surrogates in WriteDoubleQuotedScalar and escapes orphaned low surrogates.
        foreach (var unpairedHigh in new[] { "a\ud800b", "a\ud800\nb" })
        {
            Assert.Throws<YamlDotNet.Core.SyntaxErrorException>(() =>
                KubeYamlSerializer.Serialize(unpairedHigh, quoteNecessaryStrings));
        }

        foreach (var unpairedLow in new[] { "a\udc00b", "a\udc00\nb" })
        {
            var yaml = KubeYamlSerializer.Serialize(unpairedLow, quoteNecessaryStrings).Trim();
            Assert.StartsWith("\"", yaml, StringComparison.Ordinal);
            Assert.EndsWith("\"", yaml, StringComparison.Ordinal);
            Assert.DoesNotContain('\udc00', yaml);
        }
    }
}
