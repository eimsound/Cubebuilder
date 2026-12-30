using k8s.Models;
using KubeMachinery.Annotations;
using KubeMachinery.Inflection;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using KubeMachinery.Validation;
using Xunit;

namespace KubeMachinery.Tests;

public partial class KubeMachineryTests
{
    [KubebuilderResource(Group = " ", Version = "", Kind = " ", Plural = "\t")]
    [KubernetesEntity(Group = "test.io", ApiVersion = "v1", Kind = "Node", PluralName = "workers")]
    [KubebuilderSubresourceStatus]
    private sealed class Worker : CustomResource;

    [KubebuilderResource(Version = "v2", Path = "specials")]
    private sealed class Special : CustomResource;

    [Fact]
    public void StatusIsOptionalAndScopeDistinguishesOmittedFromExplicit()
    {
        var resource = new Memcached();
        Assert.Null(resource.Status);
        Assert.DoesNotContain("\"status\"", KubeJsonSerializer.Serialize(resource));
        Assert.DoesNotContain("status:", KubeYamlSerializer.Serialize(resource));
        resource.Status = new();
        Assert.Contains("\"status\"", KubeJsonSerializer.Serialize(resource));
        var marker = new KubebuilderResourceAttribute();
        Assert.Null(marker.ScopeValue);
        Assert.Equal(ResourceScope.Namespaced, marker.Scope);
        marker.Scope = ResourceScope.Namespaced;
        Assert.Equal(ResourceScope.Namespaced, marker.ScopeValue);
    }

    [Fact]
    public void RegistrationHonorsMarkersOverridesAndFallbacks()
    {
        var scheme = new Scheme().AddKnownType<Worker>();
        var entry = Assert.Single(scheme.AllEntries);
        Assert.Equal(new("test.io", "v1", "Node"), entry.Gvk);
        Assert.Equal("workers", entry.Gvr.Resource);
        Assert.Equal(ResourceScope.Namespaced, entry.Scope);
        Assert.True(entry.HasStatusSubresource);
        Assert.False(new Scheme().AddKnownType<V1Node>().IsNamespaced<V1Node>());
        scheme.AddKnownType<Worker>(hasStatusSubresource: false);
        Assert.False(Assert.Single(scheme.AllEntries).HasStatusSubresource);
        var gv = new GroupVersion("group.io", "v1");
        var builder = new SchemeBuilder(gv).Register<Special>(scope: ResourceScope.Cluster, hasStatusSubresource: true)
            .Register<Memcached>(scope: ResourceScope.Cluster).Register<Worker>(hasStatusSubresource: false);
        scheme = builder.AddToScheme(new());
        Assert.True(scheme.IsNamespaced<Memcached>());
        Assert.False(scheme.IsNamespaced<Special>());
        Assert.Equal("specials", scheme.GetGvr<Special>().Resource);
        Assert.True(scheme.TryGetEntry(typeof(Special), out entry) && entry.HasStatusSubresource);
        Assert.True(scheme.TryGetEntry(typeof(Worker), out entry) && !entry.HasStatusSubresource);
        scheme.AddKnownTypes(gv, typeof(Worker), typeof(Special));
        Assert.True(scheme.TryGetEntry(typeof(Worker), out entry) && entry.HasStatusSubresource);
        Assert.Equal("specials", scheme.GetGvr<Special>().Resource);
        Assert.Equal("chosen", KubeInflector.ResolveResourcePlural(" X ", "chosen", "ignored"));
        Assert.Equal("path", KubeInflector.ResolveResourcePlural(" X ", "\t", "path"));
        Assert.Equal("redises", KubeInflector.ResolveResourcePlural(" Redis ", " ", ""));
    }

    [Fact]
    public void BuiltInStatusAndResourceMappings()
    {
        var scheme = Scheme.CreateDefault();
        string[] status = [
            "Pod", "Service", "PersistentVolumeClaim", "ReplicationController", "ResourceQuota", "Namespace", "Node",
            "PersistentVolume", "Deployment", "ReplicaSet", "StatefulSet", "DaemonSet", "Job", "CronJob", "Ingress",
            "PodDisruptionBudget", "HorizontalPodAutoscaler", "CertificateSigningRequest", "CSINode", "VolumeAttachment",
            "CustomResourceDefinition", "ValidatingAdmissionPolicy", "APIService", "FlowSchema", "PriorityLevelConfiguration",
            "CompositePodGroup", "DeviceTaintRule", "EvictionRequest", "ImageReview", "PodCertificateRequest", "PodGroup",
            "ResourceClaim", "ResourcePoolStatusRequest", "ServiceCIDR", "StorageVersion", "StorageVersionMigration"
        ];
        Assert.All(scheme.AllEntries, e => Assert.Equal(status.Contains(e.Gvk.Kind) ||
            e.Gvk is { Group: "lifecycle.k8s.io", Kind: "Eviction" }, e.HasStatusSubresource));
        Assert.True(scheme.IsUnversioned(new V1Status()));
        Assert.True(scheme.IsUnversioned(new V1APIGroup()));
        Assert.False(scheme.IsUnversioned(new V1DeleteOptions()));
        Assert.Equal(["v1alpha2", "v1beta1", "v1"], scheme.PrioritizedVersionsForGroup("coordination.k8s.io").Select(v => v.Version));
        Assert.Equal(["v1", "v1beta2", "v1beta1", "v1alpha3"], scheme.PrioritizedVersionsForGroup("resource.k8s.io").Select(v => v.Version));
        Assert.All(scheme.AllKnownTypes.Keys, gvk => Assert.True(KubeBuiltInGroups.IsBuiltInGroup(gvk.Group), gvk.Group));
        Check<V1Scale>("autoscaling", "Scale", true);
        Check<V1TokenReview>("authentication.k8s.io", "TokenReview", false);
        Check<V1SubjectAccessReview>("authorization.k8s.io", "SubjectAccessReview", false);
        Check<V1EndpointSlice>("discovery.k8s.io", "EndpointSlice", true);
        Check<V1Eviction>("policy", "Eviction", true);

        void Check<T>(string group, string kind, bool namespaced)
        {
            Assert.Equal(new(group, "v1", kind), scheme.GetGvk<T>());
            Assert.Equal(namespaced, scheme.IsNamespaced<T>());
            Assert.Equal(kind.ToLowerInvariant() + "s", scheme.GetGvr<T>().Resource);
        }
    }

    [Fact]
    public void ReRegistrationReplacesAllIndexesEvenUnderContention()
    {
        var gv = new GroupVersion("test.io", "v1");
        var scheme = new Scheme().AddKnownType<Worker>(gv.WithKind("First"));
        var oldResource = scheme.GetGvr<Worker>();
        scheme.AddKnownType<Worker>(gv.WithKind("Next"));
        Assert.False(scheme.TryGetEntry(gv.WithKind("First"), out _));
        Assert.False(scheme.TryGetEntry(oldResource, out _));
        scheme.AddKnownType<Special>(gv.WithKind("Next"), "renamed");
        Assert.False(scheme.TryGetEntry(typeof(Worker), out _));
        Assert.False(scheme.TryGetEntry(gv.WithResource("nexts"), out _));
        Parallel.For(0, 100, i => scheme.AddKnownType<Special>(gv.WithKind($"Item{i}")));
        var entry = Assert.Single(scheme.AllEntries);
        Assert.True(scheme.TryGetEntry(entry.Gvk, out var byKind));
        Assert.True(scheme.TryGetEntry(entry.Gvr, out var byResource));
        Assert.Same(entry, byKind);
        Assert.Same(entry, byResource);
        Assert.Single(Enumerable.Range(0, 100), i => scheme.TryGetEntry(gv.WithKind($"Item{i}"), out _));
    }

    [Fact]
    public void DefaultKeysHaveEmptyNonNullComponentsAndEqualHashes()
    {
        Assert.Equal("", GroupVersion.Parse("").Group);
        Assert.Equal("", default(GroupVersionKind).Kind);
        Assert.Equal("", default(GroupVersionResource).Resource);
        Assert.Equal("", default(NamespacedName).Namespace);
        Assert.Equal("", default(NamespacedName).ToString());
        Check(new GroupVersion("", ""));
        Check(new GroupVersionKind("", "", ""));
        Check(new GroupVersionResource("", "", ""));
        Check(new NamespacedName("", ""));
        Assert.Throws<FormatException>(() => GroupVersion.Parse("apps/v1/foo"));
        Assert.Throws<FormatException>(() => GroupVersion.Parse("//"));

        static void Check<T>(T empty) where T : struct
        {
            Assert.Equal(default, empty);
            Assert.Equal(default(T).GetHashCode(), empty.GetHashCode());
        }
    }

    [Fact]
    public void WebhookPathsMatchCoreAndNonCoreConventions()
    {
        Assert.Equal("/mutate--v1-pod", KubeWebhookPaths.GenerateMutatePath(new("", "v1", "Pod")));
        Assert.Equal("/validate--v1-pod", KubeWebhookPaths.GenerateValidatePath(new("CoRe", "v1", "Pod")));
        Assert.Equal("/validate-cache-test-io-v2-redis", KubeWebhookPaths.GenerateValidatePath(new("cache.test.io", "v2", "Redis")));
        KubeWebhookPaths.ValidateCustomPath("/");
        KubeWebhookPaths.ValidateCustomPath("/test_1/a-B");
        foreach (var path in new[] { null, "", "path", "/foo/", "//", "/./", "/foo bar", "/foo\n", "/foo.bar" })
        {
            Assert.False(KubeWebhookPaths.IsValidCustomPath(path));
            Assert.Equal("custom", Assert.Throws<ArgumentException>(() => KubeWebhookPaths.ValidateCustomPath(path!, "custom")).ParamName);
        }
    }

    [Theory]
    [InlineData("redis", "redises")]
    [InlineData("Redis", "Redises")]
    [InlineData("Postgres", "Postgreses")]
    [InlineData("Prometheus", "Prometheuses")]
    [InlineData("Lens", "Lenses")]
    [InlineData("Canvas", "Canvases")]
    [InlineData("Chaos", "Chaoses")]
    [InlineData("Atlas", "Atlases")]
    [InlineData("Thanos", "Thanoses")]
    [InlineData("Jenkins", "Jenkinses")]
    [InlineData("Nexus", "Nexuses")]
    [InlineData("Nats", "Natses")]
    [InlineData("gas", "gases")]
    [InlineData("Endpoints", "Endpoints")]
    [InlineData("Ingress", "Ingresses")]
    [InlineData("NetworkPolicy", "NetworkPolicies")]
    [InlineData("StorageClass", "StorageClasses")]
    [InlineData("Series", "Series")]
    public void ResourcePlurals(string kind, string expected) => Assert.Equal(expected, KubeInflector.Pluralize(kind));

    [Fact]
    public void CompoundSingularsAndNullIdentifierTransforms()
    {
        Assert.Equal("couchbase", KubeInflector.Singularize("couchbases"));
        Assert.Equal("codebase", KubeInflector.Singularize("codebases"));
        Assert.Equal("podchild", KubeInflector.Singularize("podchildren"));
        Assert.Equal("", KubeInflector.Underscore(null));
        Assert.Equal("", KubeInflector.Dasherize(null));
        Assert.Equal("", KubeInflector.Titleize(null));
    }

    [Fact]
    public void ValidatorsRejectTrailingNewline()
    {
        Assert.NotEmpty(KubeValidation.IsDns1123Label("demo\n"));
        Assert.NotEmpty(KubeValidation.IsDns1123Subdomain("demo.io\n"));
        Assert.NotEmpty(KubeValidation.IsDns1035Label("demo\n"));
        Assert.NotEmpty(KubeValidation.IsQualifiedName("demo.io/foo\n"));
        Assert.NotEmpty(KubeValidation.IsValidLabelValue("demo\n"));
        Assert.NotEmpty(KubeValidation.IsValidPortName("demo\n"));
    }
}
