using k8s.Models;
using KubeMachinery.Annotations;
using KubeMachinery.FileSystem;
using KubeMachinery.Inflection;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using KubeMachinery.Validation;
using Xunit;

namespace KubeMachinery.Tests;

[KubebuilderObject(Root = true)]
[KubebuilderResource(Group = "cache.example.io", Version = "v1alpha1", Kind = "Memcached", Plural = "memcacheds", Scope = ResourceScope.Namespaced)]
public sealed class Memcached : CustomResource<MemcachedSpec, MemcachedStatus>
{
    public Memcached()
    {
        ApiVersion = "cache.example.io/v1alpha1";
        Kind = "Memcached";
    }
}

public sealed class MemcachedSpec
{
    public int Size { get; set; }
    public string? Image { get; set; }
}

public sealed class MemcachedStatus
{
    public List<V1Condition> Conditions { get; set; } = [];
}

public partial class KubeMachineryTests
{
    static KubeMachineryTests() => KubeJsonSerializer.RegisterTypeInfoResolver(TestJsonContext.Default);

    [Fact]
    public void GroupVersion_Parse_And_Format_Works()
    {
        var core = GroupVersion.Parse("v1");
        Assert.Equal("", core.Group);
        Assert.Equal("v1", core.Version);
        Assert.Equal("v1", core.ApiVersion);

        var apps = GroupVersion.Parse("apps/v1");
        Assert.Equal("apps", apps.Group);
        Assert.Equal("v1", apps.Version);
        Assert.Equal("apps/v1", apps.ApiVersion);

        var gvk = apps.WithKind("Deployment");
        Assert.Equal("apps/v1, Kind=Deployment", gvk.ToString());
        Assert.Equal(gvk, GroupVersionKind.FromApiVersionAndKind("apps/v1", "Deployment"));
    }

    [Fact]
    public void Scheme_Registers_BuiltIns_And_CustomResources()
    {
        var scheme = Scheme.CreateDefault();
        Assert.True(scheme.TryGetGvk(typeof(V1Deployment), out var depGvk));
        Assert.Equal("apps", depGvk.Group);
        Assert.Equal("v1", depGvk.Version);
        Assert.Equal("Deployment", depGvk.Kind);
        Assert.True(scheme.IsNamespaced<V1Deployment>());
        Assert.False(scheme.IsNamespaced<V1Namespace>());

        var builder = new SchemeBuilder(new GroupVersion("cache.example.io", "v1alpha1"))
            .Register<Memcached>();
        builder.AddToScheme(scheme);

        Assert.Equal("memcacheds", scheme.GetGvr<Memcached>().Resource);
        Assert.True(scheme.TryGetType(new GroupVersionKind("cache.example.io", "v1alpha1", "Memcached"), out var clrType));
        Assert.Equal(typeof(Memcached), clrType);
    }

    [Fact]
    public void UnstructuredObject_RoundTrips_MultiDoc_Yaml_And_Nested_Fields()
    {
        const string yaml = """
            apiVersion: apps/v1
            kind: Deployment
            metadata:
              name: controller-manager
              namespace: system
              labels:
                control-plane: controller-manager
            spec:
              replicas: 2
              paused: false
            ---
            apiVersion: v1
            kind: Service
            metadata:
              name: metrics-service
              namespace: system
            spec:
              ports:
                - port: 8443
                  name: https
            """;

        var docs = UnstructuredObject.FromYamlDocuments(yaml);
        Assert.Equal(2, docs.Count);
        Assert.Equal("Deployment", docs[0].Kind);
        Assert.Equal("controller-manager", docs[0].Name);
        Assert.Equal(2, docs[0].GetNestedInt64("spec", "replicas"));
        Assert.False(docs[0].GetNestedBool("spec", "paused"));

        docs[0].SetNestedValue(3, "spec", "replicas");
        var serialized = UnstructuredObject.ToYamlDocuments(docs);
        var reparsed = UnstructuredObject.FromYamlDocuments(serialized);
        Assert.Equal(3, reparsed[0].GetNestedInt64("spec", "replicas"));
        Assert.Equal("Service", reparsed[1].Kind);
    }

    [Fact]
    public void KubeValidation_Validates_Dns_And_Names()
    {
        Assert.Empty(KubeValidation.IsDns1123Subdomain("my.domain.example.io"));
        Assert.NotEmpty(KubeValidation.IsDns1123Subdomain("My_Invalid_Domain"));
        Assert.Empty(KubeValidation.IsDns1123Label("my-operator-1"));
        Assert.NotEmpty(KubeValidation.IsDns1123Label("-starts-with-dash"));
        Assert.Empty(KubeValidation.IsDns1035Label("memcacheds"));
        Assert.NotEmpty(KubeValidation.IsDns1035Label("1starts-with-digit"));
        Assert.Empty(KubeValidation.IsQualifiedName("example.io/my-label"));
        Assert.Empty(KubeValidation.IsValidPortNum(8080));
        Assert.NotEmpty(KubeValidation.IsValidPortNum(70000));
    }

    [Fact]
    public void KubeInflector_Pluralizes_And_Transforms_Identifiers()
    {
        Assert.Equal("memcacheds", KubeInflector.Pluralize("memcached"));
        Assert.Equal("ingresses", KubeInflector.Pluralize("ingress"));
        Assert.Equal("networkpolicies", KubeInflector.Pluralize("networkpolicy"));
        Assert.Equal("statuses", KubeInflector.Pluralize("status"));
        Assert.Equal("dnses", KubeInflector.Pluralize("dns"));
        Assert.Equal("policy", KubeInflector.Singularize("policies"));
        Assert.Equal("CronJob", KubeInflector.Pascalize("cron_job"));
        Assert.Equal("cronJob", KubeInflector.Camelize("cron-job"));
        Assert.Equal("cron_job", KubeInflector.Underscore("CronJob"));
        Assert.Equal("cron-job", KubeInflector.Dasherize("CronJob"));
    }

    [Fact]
    public void LabelSelector_FieldSelector_Conditions_Finalizers_OwnerRefs_Work()
    {
        var labels = new Dictionary<string, string> { ["app"] = "demo", ["env"] = "prod" };
        Assert.True(LabelSelectorMatcher.Matches("app=demo,env in (prod,staging),!canary", labels));
        Assert.False(LabelSelectorMatcher.Matches("app=other", labels));

        var fieldReqs = FieldSelectorMatcher.Parse("metadata.name=demo,spec.node!=node2");
        Assert.True(FieldSelectorMatcher.Matches(fieldReqs, f => f == "metadata.name" ? ["demo"] : ["node1"]));

        var conditions = new List<V1Condition>();
        Assert.True(StatusConditions.SetStatusCondition(conditions, new V1Condition
        {
            Type = "Available",
            Status = "True",
            Reason = "Ready",
            Message = "All good"
        }));
        Assert.True(StatusConditions.IsStatusConditionTrue(conditions, "Available"));
        Assert.False(StatusConditions.SetStatusCondition(conditions, new V1Condition
        {
            Type = "Available",
            Status = "True",
            Reason = "Ready",
            Message = "All good"
        }));

        var scheme = Scheme.CreateDefault();
        scheme.AddKnownType<Memcached>();
        var owner = new Memcached { Metadata = new V1ObjectMeta { Name = "mc1", NamespaceProperty = "default", Uid = "uid-1" } };
        var child = new V1Deployment { Metadata = new V1ObjectMeta { Name = "mc1-dep", NamespaceProperty = "default" } };

        Assert.True(FinalizerHelper.AddFinalizer(owner, "cache.example.io/finalizer"));
        Assert.True(FinalizerHelper.ContainsFinalizer(owner, "cache.example.io/finalizer"));
        Assert.True(FinalizerHelper.RemoveFinalizer(owner, "cache.example.io/finalizer"));

        OwnerReferenceHelper.SetControllerReference(owner, child, scheme);
        Assert.True(OwnerReferenceHelper.IsControlledBy(child, owner));
        Assert.True(KubeErrorHelper.IsNotFound(KubeApiException.NotFound("memcacheds", "mc1")));
        Assert.Null(KubeErrorHelper.IgnoreNotFound(KubeApiException.NotFound("memcacheds", "mc1")));
    }

    [Fact]
    public void InMemoryFileSystem_Supports_Files_Directories_And_ExecutableBit()
    {
        var fs = new InMemoryFileSystem("/proj");
        fs.WriteAllText("config/default/kustomization.yaml", "resources: []\n");
        fs.WriteAllText("bin/plugin.sh", "#!/bin/sh\necho hi\n");
        fs.SetExecutable("bin/plugin.sh");

        Assert.True(fs.FileExists("config/default/kustomization.yaml"));
        Assert.True(fs.DirectoryExists("config/default"));
        Assert.True(fs.IsExecutable("bin/plugin.sh"));
        Assert.Contains("config/default/kustomization.yaml", fs.EnumerateFiles(".", "*.yaml", SearchOption.AllDirectories));

        fs.DeleteDirectory("config", recursive: true);
        Assert.False(fs.DirectoryExists("config"));
    }

    [Fact]
    public void KubeYamlSerializer_Respects_JsonPropertyName_On_K8s_Models()
    {
        var cr = new Memcached
        {
            Metadata = new V1ObjectMeta { Name = "sample", NamespaceProperty = "default" },
            Spec = new MemcachedSpec { Size = 3, Image = "memcached:1.6" }
        };

        var yaml = KubeYamlSerializer.Serialize(cr);
        Assert.Contains("apiVersion: cache.example.io/v1alpha1", yaml);
        Assert.Contains("namespace: default", yaml);
        Assert.Contains("size: 3", yaml);

        var roundTrip = KubeYamlSerializer.Deserialize<Memcached>(yaml);
        Assert.NotNull(roundTrip);
        Assert.Equal("sample", roundTrip!.Metadata.Name);
        Assert.Equal("default", roundTrip.Metadata.NamespaceProperty);
        Assert.Equal(3, roundTrip.Spec.Size);
    }

    [Fact]
    public void UnstructuredObject_Metadata_Mutations_Persist_To_Content_And_Json()
    {
        var obj = UnstructuredObject.FromYaml("""
            apiVersion: cache.example.io/v1alpha1
            kind: Memcached
            metadata:
              name: demo
              namespace: default
            """);

        Assert.True(FinalizerHelper.AddFinalizer(obj, "cache.example.io/finalizer"));
        Assert.True(FinalizerHelper.ContainsFinalizer(obj, "cache.example.io/finalizer"));

        var finalizers = obj.GetNestedStringSlice("metadata", "finalizers");
        Assert.Single(finalizers);
        Assert.Equal("cache.example.io/finalizer", finalizers[0]);
        Assert.Contains("cache.example.io/finalizer", obj.ToJson());

        // SetNestedValue on metadata refreshes Metadata view
        obj.SetNestedValue("renamed", "metadata", "name");
        Assert.Equal("renamed", obj.Metadata.Name);
        Assert.Contains("cache.example.io/finalizer", obj.Metadata.Finalizers);
    }

    [Fact]
    public void KubeInflector_DoesNotMangle_Sandbox_Box_Human_Indie()
    {
        Assert.Equal("sandboxes", KubeInflector.Pluralize("sandbox"));
        Assert.Equal("boxes", KubeInflector.Pluralize("box"));
        Assert.Equal("inboxes", KubeInflector.Pluralize("inbox"));
        Assert.Equal("humans", KubeInflector.Pluralize("human"));
        Assert.Equal("indies", KubeInflector.Pluralize("indie"));
        Assert.Equal("networkpolicies", KubeInflector.Pluralize("networkpolicy"));
        Assert.Equal("kubeproxies", KubeInflector.Pluralize("kubeproxy"));
    }

    [Fact]
    public void KubeErrorHelper_Handles_KubernetesException_And_Reason_Distinction()
    {
        var goneEx = new k8s.KubernetesException(new V1Status { Code = 410, Reason = "Expired", Message = "too old resource version" });
        Assert.True(KubeErrorHelper.IsGone(goneEx));

        var alreadyExists = KubeApiException.AlreadyExists("pods", "p1");
        Assert.True(KubeErrorHelper.IsAlreadyExists(alreadyExists));
        Assert.False(KubeErrorHelper.IsConflict(alreadyExists));

        var conflict = KubeApiException.Conflict("pods", "p1");
        Assert.True(KubeErrorHelper.IsConflict(conflict));
        Assert.False(KubeErrorHelper.IsAlreadyExists(conflict));
    }

    [Fact]
    public void OwnerReferenceHelper_Matches_By_GroupKindName_And_Guards_Empty_Uid()
    {
        var scheme = Scheme.CreateDefault();
        scheme.AddKnownType<Memcached>();

        var ownerNoUid = new Memcached { Metadata = new V1ObjectMeta { Name = "mc1", NamespaceProperty = "default" } };
        var child = new V1Deployment
        {
            Metadata = new V1ObjectMeta
            {
                Name = "mc1-dep",
                NamespaceProperty = "default",
                OwnerReferences =
                [
                    new V1OwnerReference
                    {
                        ApiVersion = "cache.example.io/v1beta1",
                        Kind = "Memcached",
                        Name = "mc1",
                        Uid = "uid-1",
                        Controller = true
                    }
                ]
            }
        };

        Assert.False(OwnerReferenceHelper.HasOwnerReference(child, ownerNoUid));
        Assert.False(OwnerReferenceHelper.RemoveOwnerReference(ownerNoUid, child));

        var ownerV1 = new Memcached { Metadata = new V1ObjectMeta { Name = "mc1", NamespaceProperty = "default", Uid = "uid-1" } };
        OwnerReferenceHelper.SetControllerReference(ownerV1, child, scheme);
        Assert.Single(child.Metadata.OwnerReferences);
        Assert.Equal("cache.example.io/v1alpha1", child.Metadata.OwnerReferences[0].ApiVersion);

        // SetOwnerReference preserves existing Controller=true on same owner
        OwnerReferenceHelper.SetOwnerReference(ownerV1, child, scheme);
        Assert.True(child.Metadata.OwnerReferences[0].Controller);
    }

    [Fact]
    public void KubeJsonSerializer_Serializes_IntOrString_And_ResourceQuantity()
    {
        var svc = new V1Service
        {
            ApiVersion = "v1",
            Kind = "Service",
            Metadata = new V1ObjectMeta { Name = "web", NamespaceProperty = "default" },
            Spec = new V1ServiceSpec
            {
                Ports = [new V1ServicePort { Port = 80, TargetPort = 8080 }]
            }
        };

        var json = KubeJsonSerializer.Serialize(svc);
        Assert.Contains("\"targetPort\":8080", json);
        var roundTrip = KubeJsonSerializer.Deserialize<V1Service>(json);
        Assert.Equal("8080", roundTrip!.Spec.Ports[0].TargetPort.Value);

        var qty = new ResourceQuantity("250m");
        var qtyJson = KubeJsonSerializer.Serialize(qty);
        Assert.Equal("\"250m\"", qtyJson);
        Assert.Equal(qty, KubeJsonSerializer.Deserialize<ResourceQuantity>(qtyJson));

        var status = new V1Status { Status = "Failure", Code = 403, Reason = "Forbidden", Message = "denied" };
        var statusJson = KubeJsonSerializer.Serialize(status);
        Assert.Contains("\"code\":403", statusJson);
        var statusRoundTrip = KubeJsonSerializer.Deserialize<V1Status>(statusJson);
        Assert.Equal("Forbidden", statusRoundTrip!.Reason);
    }

    [Fact]
    public void LabelSelector_Supports_In_Without_Space_Before_Paren()
    {
        var labels = new Dictionary<string, string> { ["env"] = "prod", ["tier"] = "web" };
        Assert.True(LabelSelectorMatcher.Matches("env in(prod,staging),tier notin(db,cache)", labels));
        Assert.False(LabelSelectorMatcher.Matches("env in(dev,qa)", labels));
    }

    [Fact]
    public void FileSystemPathGuard_Normalizes_And_Blocks_Traversal()
    {
        Assert.Equal("api/v1/types.cs", FileSystemPathGuard.NormalizeRelativePath("./api\\v1/../v1/types.cs"));
        Assert.Throws<InvalidOperationException>(() => FileSystemPathGuard.NormalizeRelativePath("../outside.txt"));
        Assert.Throws<InvalidOperationException>(() => FileSystemPathGuard.NormalizeRelativePath("/etc/passwd"));
        Assert.Throws<InvalidOperationException>(() => FileSystemPathGuard.NormalizeRelativePath("a/../../escape.txt"));
    }

    [KubebuilderWebhook(
        Path = "/validate-test",
        Name = "vtest.kb.io",
        Mutating = false,
        Groups = ["cache.example.io"],
        Resources = ["memcacheds"],
        Verbs = ["create"],
        Versions = ["v1alpha1"],
        TimeoutSeconds = 10)]
    [KubebuilderRbac(Groups = ["cache.example.io"], Resources = ["memcacheds"], Verbs = ["get"], RoleName = "custom-role")]
    private sealed class WebhookAttributeCompileCheck;

    [Fact]
    public void KubebuilderWebhookAttribute_Allows_TimeoutSeconds_And_RoleName_CompileTime()
    {
        var webhookAttr = (KubebuilderWebhookAttribute)Attribute.GetCustomAttribute(
            typeof(WebhookAttributeCompileCheck), typeof(KubebuilderWebhookAttribute))!;
        Assert.Equal(10, webhookAttr.TimeoutSecondsValue);

        var rbacAttr = (KubebuilderRbacAttribute)Attribute.GetCustomAttribute(
            typeof(WebhookAttributeCompileCheck), typeof(KubebuilderRbacAttribute))!;
        Assert.Equal("custom-role", rbacAttr.RoleName);
    }
}
