using Cubebuilder.Core.Model;
using KubeMachinery.Validation;
using Xunit;

namespace Cubebuilder.Core.Tests;

public sealed class ModelTests
{
    [Fact]
    public void Stage_ParseCompareValidateAndToString_BehavesCorrectly()
    {
        Assert.Equal(Stage.Stable, Stage.Parse(""));
        Assert.Equal(Stage.Stable, Stage.Parse(null));
        Assert.Equal(Stage.Alpha, Stage.Parse("alpha"));
        Assert.Equal(Stage.Beta, Stage.Parse("beta"));

        Assert.True(Stage.Stable.IsStable);
        Assert.False(Stage.Beta.IsStable);
        Assert.False(Stage.Alpha.IsStable);

        Assert.Equal("", Stage.Stable.ToString());
        Assert.Equal("beta", Stage.Beta.ToString());
        Assert.Equal("alpha", Stage.Alpha.ToString());

        Assert.True(Stage.Alpha < Stage.Beta);
        Assert.True(Stage.Beta < Stage.Stable);
        Assert.True(Stage.Alpha < Stage.Stable);
        Assert.Equal(0, Stage.Beta.CompareTo(Stage.Beta));
        Assert.Equal(1, Stage.Stable.CompareTo(Stage.Alpha));
        Assert.Equal(-1, Stage.Alpha.CompareTo(Stage.Beta));

        Stage.Stable.Validate();
        Stage.Beta.Validate();
        Stage.Alpha.Validate();

        Assert.Throws<FormatException>(() => Stage.Parse("gamma"));
        Assert.Throws<InvalidOperationException>(() => new Stage((StageKind)99).Validate());
    }

    [Fact]
    public void Gvk_QualifiedGroupAndValidation_BehavesCorrectly()
    {
        var full = new Gvk("cache", "my.domain", "v1alpha1", "Memcached");
        Assert.Equal("cache.my.domain", full.QualifiedGroup());
        Assert.Equal("cache.my.domain/v1alpha1, Kind=Memcached", full.ToString());
        full.Validate();

        var groupOnly = new Gvk("apps", "", "v1", "Deployment");
        Assert.Equal("apps", groupOnly.QualifiedGroup());
        groupOnly.Validate();

        var domainOnly = new Gvk("", "my.domain", "v1", "Widget");
        Assert.Equal("my.domain", domainOnly.QualifiedGroup());
        domainOnly.Validate();

        var internalVer = new Gvk("apps", "my.domain", Gvk.InternalVersion, "Widget");
        internalVer.Validate();

        var k8sGvk = full.ToGroupVersionKind();
        Assert.Equal("cache.my.domain", k8sGvk.Group);
        Assert.Equal("v1alpha1", k8sGvk.Version);
        Assert.Equal("Memcached", k8sGvk.Kind);

        Assert.True(full.IsEqualTo(new Gvk("cache", "my.domain", "v1alpha1", "Memcached")));
        Assert.False(full.IsEqualTo(new Gvk("cache", "my.domain", "v1", "Memcached")));

        // Invalid cases
        Assert.Throws<InvalidOperationException>(() => new Gvk("BAD_GROUP", "my.domain", "v1", "Kind").Validate());
        Assert.Throws<InvalidOperationException>(() => new Gvk("apps", "my.domain", "", "Kind").Validate());
        Assert.Throws<InvalidOperationException>(() => new Gvk("apps", "my.domain", "V1", "Kind").Validate());
        Assert.Throws<InvalidOperationException>(() => new Gvk("apps", "my.domain", "v1", "").Validate());
        Assert.Throws<InvalidOperationException>(() => new Gvk("apps", "my.domain", "v1", "lowercase").Validate());
        Assert.Throws<InvalidOperationException>(() => new Gvk("apps", "my.domain", "v1", "Bad_Kind").Validate());
    }

    [Fact]
    public void ResourceApi_ValidateUpdateCopyAndIsEmpty_BehavesCorrectly()
    {
        var empty = new ResourceApi();
        Assert.True(empty.IsEmpty());
        Assert.Throws<InvalidOperationException>(() => empty.Validate());

        var v1 = new ResourceApi { CrdVersion = "v1", Namespaced = true };
        Assert.False(v1.IsEmpty());
        v1.Validate();

        var target = new ResourceApi();
        target.Update(v1);
        Assert.Equal("v1", target.CrdVersion);
        Assert.True(target.Namespaced);

        var copy = target.Copy();
        copy.Namespaced = false;
        Assert.True(target.Namespaced);

        Assert.Throws<InvalidOperationException>(() => target.Update(new ResourceApi { CrdVersion = "v1beta1" }));
    }

    [Fact]
    public void ResourceControllers_MultiControllerHelpersAndValidation_BehavesCorrectly()
    {
        var controllers = new ResourceControllers();
        Assert.True(controllers.IsEmpty());

        controllers.AddController("memcached");
        controllers.AddController("memcached-backup");
        Assert.False(controllers.IsEmpty());
        Assert.True(controllers.HasController("memcached"));
        Assert.True(controllers.HasController("memcached-backup"));
        Assert.False(controllers.HasController("other"));
        Assert.Equal(["memcached", "memcached-backup"], controllers.Names);
        controllers.Validate();

        // Duplicate & invalid names
        Assert.Throws<InvalidOperationException>(() => controllers.AddController("memcached"));
        Assert.Throws<InvalidOperationException>(() => controllers.AddController("Invalid_Name"));
        Assert.Throws<InvalidOperationException>(() => controllers.AddController(""));

        // Normalization helpers
        Assert.Equal("memcached", ResourceControllers.DefaultControllerName("Memcached"));
        Assert.Equal("captain_backup", ResourceControllers.NormalizeFileName("captain-backup"));
        Assert.Equal("MemcachedReconciler", ResourceControllers.NormalizeReconcilerName("", "Memcached"));
        Assert.Equal("MemcachedReconciler", ResourceControllers.NormalizeReconcilerName("memcached", "Memcached"));
        Assert.Equal("CaptainBackupReconciler", ResourceControllers.NormalizeReconcilerName("captain-backup", "Captain"));
        Assert.Equal("crew-captain", ResourceControllers.GetControllerName("captain", "Captain", "crew", multiGroup: true));
        Assert.Equal("captain", ResourceControllers.GetControllerName("captain", "Captain", "crew", multiGroup: false));

        // Update & Copy
        var other = new ResourceControllers(["memcached", "memcached-restore"]);
        var copy = controllers.Copy();
        copy.Update(other);
        Assert.Equal(["memcached", "memcached-backup", "memcached-restore"], copy.Names);
        Assert.Equal(2, controllers.Count);
    }

    [Fact]
    public void ResourceWebhooks_ValidateUpdateCopyAndSpokes_BehavesCorrectly()
    {
        var empty = new ResourceWebhooks();
        Assert.True(empty.IsEmpty());

        var wh = new ResourceWebhooks
        {
            WebhookVersion = "v1",
            Defaulting = true,
            DefaultingPath = "/mutate-custom"
        };
        wh.AddSpoke("v1alpha1");
        wh.AddSpoke("v1alpha1"); // idempotent
        wh.Validate();
        Assert.Single(wh.Spoke!);

        var other = new ResourceWebhooks
        {
            WebhookVersion = "v1",
            Validation = true,
            Conversion = true,
            ValidationPath = "/validate-custom",
            Spoke = ["v1alpha1", "v1beta1"]
        };

        var copy = wh.Copy();
        copy.Update(other);
        Assert.True(copy.Defaulting);
        Assert.True(copy.Validation);
        Assert.True(copy.Conversion);
        Assert.Equal("/mutate-custom", copy.DefaultingPath);
        Assert.Equal("/validate-custom", copy.ValidationPath);
        Assert.Equal(["v1alpha1", "v1beta1"], copy.Spoke);
        Assert.Single(wh.Spoke!);

        // Duplicate spoke rejected by Validate
        var invalid = new ResourceWebhooks { WebhookVersion = "v1", Spoke = ["v1alpha1", "v1alpha1"] };
        Assert.Throws<InvalidOperationException>(() => invalid.Validate());

        // Mismatched version rejected by Update
        Assert.Throws<InvalidOperationException>(() => copy.Update(new ResourceWebhooks { WebhookVersion = "v1beta1" }));
    }

    [Fact]
    public void Resource_ValidationCollisionsUpdateAndPathTemplate_BehavesCorrectly()
    {
        Assert.Equal("memcacheds", Resource.RegularPlural("Memcached"));
        Assert.Equal("policies", Resource.RegularPlural("Policy"));
        Assert.Equal("ingresses", Resource.RegularPlural("Ingress"));

        var res = new Resource
        {
            Gvk = new Gvk("cache-ops", "my.domain", "v1alpha1", "Memcached"),
            Plural = Resource.RegularPlural("Memcached"),
            Path = "MyOrg.Operator.Api.V1Alpha1",
            Api = new ResourceApi { CrdVersion = "v1", Namespaced = true },
            Controllers = new ResourceControllers(["memcached", "memcached-sync"]),
            Webhooks = new ResourceWebhooks { WebhookVersion = "v1", Defaulting = true, Validation = true, Conversion = false }
        };

        res.Validate();
        Assert.True(res.HasApi());
        Assert.True(res.HasController());
        Assert.True(res.HasControllerWithName("memcached"));
        Assert.True(res.HasControllerWithName("memcached-sync"));
        Assert.False(res.HasControllerWithName("missing"));
        Assert.Equal(["memcached", "memcached-sync"], res.GetControllerNames());
        Assert.True(res.HasDefaultingWebhook());
        Assert.True(res.HasValidationWebhook());
        Assert.False(res.HasConversionWebhook());
        Assert.True(res.IsRegularPlural());
        Assert.Equal("cacheops", res.PackageName());
        Assert.Equal("CacheOps", res.NamespaceName());

        // Path template replacement
        var renderedPath = res.ApplyPathTemplate("api/%[group]/%[version]/%[kind]_%[plural]_%[package-name].cs");
        Assert.Equal("api/cache-ops/v1alpha1/memcached_memcacheds_cacheops.cs", renderedPath);

        // Controller collision detection
        var otherSameGroup = new Resource
        {
            Gvk = new Gvk("cache-ops", "my.domain", "v1", "CacheNode"),
            Plural = "cachenodes"
        };
        var otherDiffGroup = new Resource
        {
            Gvk = new Gvk("batch", "my.domain", "v1", "CacheNode"),
            Plural = "cachenodes"
        };

        Assert.True(res.ControllerCollides("memcached-sync", otherSameGroup, "memcached-sync", multiGroup: true));
        Assert.False(res.ControllerCollides("memcached-sync", otherDiffGroup, "memcached-sync", multiGroup: true));
        Assert.True(res.ControllerCollides("memcached-sync", otherDiffGroup, "memcached-sync", multiGroup: false));

        // Reconciler name collision within same resource ("my-app" vs default "myapp" for Kind "MyApp")
        var colliding = new Resource
        {
            Gvk = new Gvk("apps", "my.domain", "v1", "MyApp"),
            Plural = "myapps",
            Controllers = new ResourceControllers(["myapp", "my-app"])
        };
        Assert.Throws<InvalidOperationException>(() => colliding.Validate());

        // Atomic Update merges cleanly and rolls back on mismatch
        var incoming = new Resource
        {
            Gvk = res.Gvk.Copy(),
            Plural = res.Plural,
            Controllers = new ResourceControllers(["memcached-gc"]),
            Webhooks = new ResourceWebhooks { WebhookVersion = "v1", Conversion = true }
        };
        res.Update(incoming);
        Assert.True(res.HasConversionWebhook());
        Assert.True(res.HasControllerWithName("memcached-gc"));

        var badUpdate = new Resource
        {
            Gvk = res.Gvk.Copy(),
            Plural = res.Plural,
            Api = new ResourceApi { CrdVersion = "v1beta1" },
            Controllers = new ResourceControllers(["should-not-stick"])
        };
        Assert.Throws<InvalidOperationException>(() => res.Update(badUpdate));
        Assert.False(res.HasControllerWithName("should-not-stick"));
    }

    [Fact]
    public void Resource_ExternalValidation_EnforcesQualifiedPath()
    {
        var validExternal = new Resource
        {
            Gvk = new Gvk("cert-manager", "io", "v1", "Certificate"),
            Plural = "certificates",
            External = true,
            Path = "github.com/cert-manager/cert-manager/pkg/apis/certmanager/v1",
            Package = "github.com/cert-manager/cert-manager@v1.15.0"
        };
        validExternal.Validate();

        var missingPath = validExternal.Copy();
        missingPath.Path = "";
        Assert.Throws<InvalidOperationException>(() => missingPath.Validate());

        var versionInPath = validExternal.Copy();
        versionInPath.Path = "github.com/cert-manager/cert-manager@v1.15.0";
        Assert.Throws<InvalidOperationException>(() => versionInPath.Validate());

        // Traversal '..' segments are rejected for both internal and external resources
        var traversalExternal = validExternal.Copy();
        traversalExternal.Path = "github.com/cert-manager/../evil";
        Assert.Throws<InvalidOperationException>(() => traversalExternal.Validate());

        var traversalInternal = new Resource
        {
            Gvk = new Gvk("apps", "my.domain", "v1", "Widget"),
            Plural = "widgets",
            Path = "api/../v1"
        };
        Assert.Throws<InvalidOperationException>(() => traversalInternal.Validate());

        // Resource.Update enforces external resource path invariant atomically
        var existing = new Resource
        {
            Gvk = new Gvk("cert-manager", "io", "v1", "Certificate"),
            Plural = "certificates",
            External = false,
            Path = "unqualified"
        };
        var incomingExternal = new Resource
        {
            Gvk = existing.Gvk.Copy(),
            Plural = existing.Plural,
            External = true
        };
        Assert.Throws<InvalidOperationException>(() => existing.Update(incomingExternal));
        Assert.False(existing.External);
    }

    [Fact]
    public void ModelSerialization_OmitsEmptyStringOptionalFields()
    {
        var gvkJson = KubeMachinery.Serialization.KubeJsonSerializer.Serialize(new Gvk("", "", "v1", "Pod"));
        Assert.DoesNotContain("\"group\"", gvkJson);
        Assert.DoesNotContain("\"domain\"", gvkJson);

        var apiJson = KubeMachinery.Serialization.KubeJsonSerializer.Serialize(new ResourceApi { Namespaced = true });
        Assert.DoesNotContain("\"crdVersion\"", apiJson);

        var whJson = KubeMachinery.Serialization.KubeJsonSerializer.Serialize(new ResourceWebhooks { Defaulting = true });
        Assert.DoesNotContain("\"webhookVersion\"", whJson);
        Assert.DoesNotContain("\"defaultingPath\"", whJson);
        Assert.DoesNotContain("\"validationPath\"", whJson);
    }

    [Theory]
    [InlineData("My-Widget", "v1")]
    [InlineData("class", "v1")]
    [InlineData("Widget\n", "v1")]
    [InlineData("Äpp", "v1")]
    [InlineData("Widget", "1.2.3")]
    [InlineData("Widget", "v1-alpha")]
    [InlineData("Widget", "v0")]
    [InlineData("Widget", "v01")]
    [InlineData("Widget", "v1alpha")]
    [InlineData("Widget", "v1alpha0")]
    [InlineData("Widget", "v1beta01")]
    [InlineData("Widget", "v1\n")]
    public void Gvk_RejectsInvalidKindsAndVersions(string kind, string version)
    {
        Assert.Throws<InvalidOperationException>(() => new Gvk("apps", "example.io", version, kind).Validate());
    }

    [Fact]
    public void Gvk_CoreAliasesAndCustomGroupAreDistinctOnTheWire()
    {
        foreach (var alias in new[] { "", "core", "Core" })
        {
            var core = new Gvk(alias, "", "v1", "Pod");
            core.Validate();
            Assert.Equal("", core.ToGroupVersionKind().Group);
        }

        var custom = new Gvk("core", "example.io", "v12beta23", "A" + new string('1', 62));
        custom.Validate();
        Assert.Equal("core.example.io", custom.ToGroupVersionKind().Group);
        custom.Kind += "X";
        Assert.Throws<InvalidOperationException>(custom.Validate);
    }

    [Fact]
    public void Resource_PluralValidationUsesKubernetesInflectionAndDnsLabels()
    {
        var resource = new Resource { Gvk = new Gvk("cache", "example.io", "v1", "Redis"), Plural = "redis" };
        Assert.Equal("redises", Resource.RegularPlural(resource.Kind));
        Assert.Throws<InvalidOperationException>(resource.Validate);
        resource.Plural = "Redis_Bad";
        Assert.Throws<InvalidOperationException>(resource.Validate);
        resource.Plural = "redises";
        resource.Validate();
        resource.Kind = "Fish";
        resource.Plural = "fish";
        resource.Validate();
        resource.Kind = "Widget";
        resource.Plural = "widget";
        resource.External = true;
        resource.Path = "Vendor.Api";
        resource.Validate();
    }

    [Fact]
    public void Resource_UpdatePreservesOmittedFieldsAndMergesRealMetadata()
    {
        var resource = new Resource { Gvk = new Gvk("apps", "", "v1", "Widget"), Plural = "gadgets", Core = true };
        var patch = new Resource
        {
            Gvk = resource.Gvk.Copy(), Api = new(), Webhooks = new(), External = true, Path = "Vendor.Api"
        };
        resource.Update(patch);
        Assert.Equal("gadgets", resource.Plural);
        Assert.Null(resource.Api);
        Assert.Null(resource.Webhooks);
        Assert.True(resource.Core);
        Assert.True(resource.External);
        patch.External = false;
        patch.Api = new ResourceApi { CrdVersion = "v1", Namespaced = true };
        patch.Webhooks = new ResourceWebhooks
        {
            WebhookVersion = "v1", Spoke = ["v2"], DefaultingPath = "/old", ValidationPath = "/old"
        };
        resource.Update(patch);
        resource.Api!.Update(new ResourceApi());
        Assert.True(resource.Api.Namespaced);
        patch.Api.Namespaced = false;
        patch.Webhooks.Spoke = ["v3", "v2", "v3", "v4"];
        patch.Webhooks.DefaultingPath = "/mutate";
        patch.Webhooks.ValidationPath = "/validate";
        resource.Update(patch);
        Assert.False(resource.Api.Namespaced);
        Assert.True(resource.External);
        Assert.Equal(["v2", "v3", "v4"], resource.Webhooks!.Spoke);
        Assert.Equal("/mutate", resource.Webhooks.DefaultingPath);
        Assert.Equal("/validate", resource.Webhooks.ValidationPath);
        patch.Plural = "different";
        Assert.Throws<InvalidOperationException>(() => resource.Update(patch));
    }

    [Fact]
    public void Gvk_And_Resource_BuiltInDomainFallbackAndWireNormalization_UseKubeBuiltInGroups()
    {
        const string projectDomain = "acme.example.io";

        // Built-in k8s.io domain groups resolve domain "k8s.io"
        var networking = new Gvk("networking", "", "v1", "Ingress").WithBuiltInDomainFallback(projectDomain);
        Assert.Equal("networking", networking.Group);
        Assert.Equal("k8s.io", networking.Domain);
        Assert.Equal("networking.k8s.io", networking.QualifiedGroup());
        Assert.Equal("networking.k8s.io", networking.ToGroupVersionKind().Group);
        Assert.True(networking.IsBuiltInGroup);
        networking.Validate();

        // Already-qualified *.k8s.io group normalizes cleanly without duplicating .k8s.io
        var alreadyQualified = new Gvk("networking.k8s.io", "", "v1", "Ingress").WithBuiltInDomainFallback(projectDomain);
        Assert.Equal(new Gvk("networking", "k8s.io", "v1", "Ingress"), alreadyQualified);
        Assert.Equal("networking.k8s.io", new Gvk("networking.k8s.io", "k8s.io", "v1", "Ingress").QualifiedGroup());
        Assert.Equal("networking.k8s.io", new Gvk("networking", "", "v1", "Ingress").ToGroupVersionKind().Group);

        // Dotted built-in k8s.io groups
        var rbac = new Gvk("rbac.authorization", "", "v1", "Role").WithBuiltInDomainFallback(projectDomain);
        Assert.Equal("rbac.authorization", rbac.Group);
        Assert.Equal("k8s.io", rbac.Domain);
        Assert.Equal("rbac.authorization.k8s.io", rbac.QualifiedGroup());
        Assert.Equal("rbac.authorization.k8s.io", rbac.ToGroupVersionKind().Group);

        // Domainless built-in groups resolve domain ""
        var apps = new Gvk("apps", "", "v1", "Deployment").WithBuiltInDomainFallback(projectDomain);
        Assert.Equal("apps", apps.Group);
        Assert.Equal(string.Empty, apps.Domain);
        Assert.Equal("apps", apps.QualifiedGroup());
        Assert.Equal("apps", apps.ToGroupVersionKind().Group);
        Assert.True(apps.IsBuiltInGroup);

        var core = new Gvk("core", "", "v1", "Pod").WithBuiltInDomainFallback(projectDomain);
        Assert.Equal("core", core.Group);
        Assert.Equal(string.Empty, core.Domain);
        Assert.Equal(string.Empty, core.ResolveApiGroup());
        Assert.Equal(string.Empty, core.ToGroupVersionKind().Group);
        Assert.True(core.IsBuiltInGroup);

        // Custom groups fall back to projectDomain
        var custom = new Gvk("cache", "", "v1alpha1", "Memcached").WithBuiltInDomainFallback(projectDomain);
        Assert.Equal("cache", custom.Group);
        Assert.Equal(projectDomain, custom.Domain);
        Assert.Equal($"cache.{projectDomain}", custom.QualifiedGroup());
        Assert.False(custom.IsBuiltInGroup);

        // Empty group defaults to projectDomain for custom root-domain CRDs, or "" when allowEmptyCoreGroup is set
        Assert.Equal(projectDomain, new Gvk("", "", "v1", "Widget").WithBuiltInDomainFallback(projectDomain).Domain);
        Assert.Equal(string.Empty, new Gvk("", "", "v1", "Pod").WithBuiltInDomainFallback(projectDomain, allowEmptyCoreGroup: true).Domain);

        // Explicit custom domain on Gvk is preserved even if group name shares a built-in short name
        var customNetworking = new Gvk("networking", "custom.org", "v1", "Gateway").WithBuiltInDomainFallback(projectDomain);
        Assert.Equal("custom.org", customNetworking.Domain);
        Assert.Equal("networking.custom.org", customNetworking.QualifiedGroup());
        Assert.False(customNetworking.IsBuiltInGroup);

        // TryResolveBuiltIn normalizes even when tentative project domain was attached
        var tentative = new Gvk("networking", projectDomain, "v1", "Ingress");
        Assert.True(tentative.TryResolveBuiltIn(out var resolvedBuiltIn));
        Assert.Equal(new Gvk("networking", "k8s.io", "v1", "Ingress"), resolvedBuiltIn);
        Assert.False(new Gvk("cache", projectDomain, "v1", "Memcached").TryResolveBuiltIn(out _));

        // Resource wrapper helper and static Gvk.ResolveDomainForGroup
        Assert.Equal("k8s.io", Gvk.ResolveDomainForGroup("networking", projectDomain));
        Assert.Equal(string.Empty, Gvk.ResolveDomainForGroup("apps", projectDomain));
        Assert.Equal(projectDomain, Gvk.ResolveDomainForGroup("cache", projectDomain));

        var res = new Resource
        {
            Gvk = new Gvk("flowcontrol.apiserver", "", "v1", "FlowSchema"),
            Plural = "flowschemas",
            Core = true
        }.WithBuiltInDomainFallback(projectDomain);
        Assert.Equal("flowcontrol.apiserver", res.Group);
        Assert.Equal("k8s.io", res.Domain);
        Assert.Equal("flowcontrol.apiserver.k8s.io", res.Gvk.QualifiedGroup());
    }

    [Theory]
    [InlineData(null, "Role", "rbac.authorization", true, "rbac-authorization-role")]
    [InlineData("", "FlowSchema", "flowcontrol.apiserver", true, "flowcontrol-apiserver-flowschema")]
    [InlineData(null, "Ingress", "networking.k8s.io", true, "networking-k8s-io-ingress")]
    [InlineData("audit-sync", "Role", "rbac.authorization", true, "rbac-authorization-audit-sync")]
    [InlineData(null, "Role", "rbac.authorization", false, "role")]
    [InlineData(null, "Pod", "", true, "pod")]
    public void ResourceControllers_GetControllerName_DasherizesDottedGroupsIntoDnsSafeNames(
        string? controllerName,
        string kind,
        string group,
        bool multiGroup,
        string expected)
    {
        var actual = ResourceControllers.GetControllerName(controllerName, kind, group, multiGroup);
        Assert.Equal(expected, actual);
        Assert.Empty(KubeValidation.IsDns1035Label(actual));

        var resource = new Resource { Gvk = new Gvk(group, "k8s.io", "v1", kind) };
        Assert.Equal(expected, resource.GetRuntimeControllerName(controllerName, multiGroup));
    }

    [Fact]
    public void ResourceControllers_NormalizeGroupPrefixAndGetControllerName_SanitizePunctuationAndPreserveConsecutiveHyphens()
    {
        // Non-DNS-1123 punctuation (+, /, ., _) replaced char-for-char with '-' and leading/trailing '-' trimmed
        Assert.Equal("audit-log-api", ResourceControllers.NormalizeGroupPrefix("audit+log/api"));
        Assert.Equal("audit-log-api-role", ResourceControllers.GetControllerName(null, "Role", "audit+log/api", multiGroup: true));
        Assert.Empty(KubeValidation.IsDns1123Label(ResourceControllers.GetControllerName(null, "Role", "audit+log/api", multiGroup: true)));

        Assert.Equal("my-api--v1", ResourceControllers.NormalizeGroupPrefix("++My_API+/v1//"));
        Assert.Equal(string.Empty, ResourceControllers.NormalizeGroupPrefix("+++///---..."));
        Assert.Equal("role", ResourceControllers.GetControllerName(null, "Role", "+++///---...", multiGroup: true));

        // Consecutive valid hyphens in Kubernetes DNS groups are preserved verbatim without colliding
        var doubleHyphenPrefix = ResourceControllers.NormalizeGroupPrefix("a--b");
        var singleHyphenPrefix = ResourceControllers.NormalizeGroupPrefix("a-b");
        Assert.Equal("a--b", doubleHyphenPrefix);
        Assert.Equal("a-b", singleHyphenPrefix);

        var doubleHyphenController = ResourceControllers.GetControllerName(null, "Role", "a--b", multiGroup: true);
        var singleHyphenController = ResourceControllers.GetControllerName(null, "Role", "a-b", multiGroup: true);
        Assert.Equal("a--b-role", doubleHyphenController);
        Assert.Equal("a-b-role", singleHyphenController);
        Assert.NotEqual(doubleHyphenController, singleHyphenController);
        Assert.Empty(KubeValidation.IsDns1123Label(doubleHyphenController));
        Assert.Empty(KubeValidation.IsDns1123Label(singleHyphenController));
    }

    [Fact]
    public void ResourceControllers_GetControllerName_Enforces63CharDns1123LimitCollisionFreeAndValidatesExplicitNames()
    {
        // Boundary 63 chars: 58-char group + "-" + "role" (4) = 63 chars -> preserved verbatim
        var group58 = new string('a', 58);
        var at63 = ResourceControllers.GetControllerName(null, "Role", group58, multiGroup: true);
        Assert.Equal(63, at63.Length);
        Assert.Equal($"{group58}-role", at63);
        Assert.Empty(KubeValidation.IsDns1123Label(at63));

        // Boundary 64 chars: 59-char group + "-" + "role" (4) = 64 chars -> shortened deterministically to <= 63 chars
        var group59 = new string('a', 59);
        var from64 = ResourceControllers.GetControllerName(null, "Role", group59, multiGroup: true);
        Assert.True(from64.Length <= KubeValidation.Dns1123LabelMaxLength, $"Expected <= 63 chars, got {from64.Length}: {from64}");
        Assert.Empty(KubeValidation.IsDns1123Label(from64));
        Assert.Equal(from64, ResourceControllers.GetControllerName(null, "Role", group59, multiGroup: true)); // deterministic
        Assert.NotEqual(at63, from64);

        // > 64 chars differing only in suffix past char 65: must both pass DNS-1123 and must NOT collide
        var longGroupAlpha = new string('a', 65) + "-alpha";
        var longGroupBravo = new string('a', 65) + "-bravo";
        var shortenedAlpha = ResourceControllers.GetControllerName(null, "Role", longGroupAlpha, multiGroup: true);
        var shortenedBravo = ResourceControllers.GetControllerName(null, "Role", longGroupBravo, multiGroup: true);
        Assert.True(shortenedAlpha.Length <= KubeValidation.Dns1123LabelMaxLength);
        Assert.True(shortenedBravo.Length <= KubeValidation.Dns1123LabelMaxLength);
        Assert.Empty(KubeValidation.IsDns1123Label(shortenedAlpha));
        Assert.Empty(KubeValidation.IsDns1123Label(shortenedBravo));
        Assert.NotEqual(shortenedAlpha, shortenedBravo);

        // Hyphen falling right on truncation boundary still yields valid DNS-1123 label
        var cutPointHyphenGroup = new string('a', 53) + "-" + new string('b', 20);
        var cutPointResult = ResourceControllers.GetControllerName(null, "Role", cutPointHyphenGroup, multiGroup: true);
        Assert.True(cutPointResult.Length <= KubeValidation.Dns1123LabelMaxLength);
        Assert.Empty(KubeValidation.IsDns1123Label(cutPointResult));

        // Valid 63-char explicit controller name succeeds in single-group and shortens combined runtime name in multigroup
        var explicit63 = new string('c', 63);
        Assert.Equal(explicit63, ResourceControllers.GetControllerName(explicit63, "Role", "apps", multiGroup: false));
        var explicit63Multi = ResourceControllers.GetControllerName(explicit63, "Role", "apps", multiGroup: true);
        Assert.True(explicit63Multi.Length <= KubeValidation.Dns1123LabelMaxLength);
        Assert.Empty(KubeValidation.IsDns1123Label(explicit63Multi));

        // Invalid explicit user-provided controller names (>63 chars or invalid DNS-1035 characters) are rejected
        var explicit64 = new string('c', 64);
        Assert.Throws<InvalidOperationException>(() =>
            ResourceControllers.GetControllerName(explicit64, "Role", "apps", multiGroup: false));
        Assert.Throws<InvalidOperationException>(() =>
            ResourceControllers.GetControllerName(explicit64, "Role", "apps", multiGroup: true));
        Assert.Throws<InvalidOperationException>(() =>
            ResourceControllers.GetControllerName("Invalid_Name", "Role", "apps", multiGroup: false));
        Assert.Throws<InvalidOperationException>(() =>
            ResourceControllers.GetControllerName("audit+log", "Role", "apps", multiGroup: true));
        Assert.Throws<InvalidOperationException>(() =>
            ResourceControllers.GetControllerName("-leading", "Role", "apps", multiGroup: false));
    }
}
