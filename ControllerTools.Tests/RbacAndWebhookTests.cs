using ControllerTools.Loader;
using ControllerTools.Rbac;
using ControllerTools.Webhook;
using KubeMachinery.Schema;
using Xunit;

namespace ControllerTools.Tests;

public sealed class RbacAndWebhookTests
{
    [Fact]
    public void RbacGenerator_MergesDeduplicatesNormalizesCoreAndSplitsClusterAndNamespacedRoles()
    {
        const string source = """
            using KubeMachinery.Annotations;

            // File-level non-resource URL rule
            // +kubebuilder:rbac:urls=/metrics;/healthz,verbs=get

            namespace Sample.Controllers;

            // +kubebuilder:rbac:groups=apps,resources=deployments,verbs=get;list;watch
            // +kubebuilder:rbac:groups=apps,resources=deployments,verbs=create;update;watch
            // +kubebuilder:rbac:groups=core,resources=pods,verbs=get;list
            // +kubebuilder:rbac:groups="",resources=services,verbs=get;list
            // +kubebuilder:rbac:groups="",namespace=kube-system,resources=configmaps,resourceNames=my-cm,verbs=get;update
            [KubebuilderRbac(Groups = new[] { "batch.tutorial.kubebuilder.io" }, Resources = new[] { "cronjobs" }, Verbs = new[] { "get", "list", "watch", "create", "update", "patch", "delete" })]
            [KubebuilderRbac(Groups = new[] { "batch.tutorial.kubebuilder.io" }, Resources = new[] { "cronjobs/status" }, Verbs = new[] { "get", "update", "patch" })]
            public sealed class CronJobReconciler
            {
                [KubebuilderRbac(Groups = new[] { "core" }, Resources = new[] { "events" }, Verbs = new[] { "create", "patch" })]
                public void Reconcile() { }
            }
            """;

        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Controllers/CronJobReconciler.cs"] = source
        });

        var gen = new RbacGenerator(new RbacGeneratorOptions { RoleName = "manager-role" });
        var result = gen.Generate(loaded);

        Assert.NotNull(result);
        Assert.Equal("role.yaml", result.FileName);

        var docs = UnstructuredObject.FromYamlDocuments(result.YamlContent);
        Assert.Equal(2, docs.Count); // 1 ClusterRole + 1 Role (kube-system)

        var clusterRole = docs[0];
        Assert.Equal("rbac.authorization.k8s.io/v1", clusterRole.ApiVersion);
        Assert.Equal("ClusterRole", clusterRole.Kind);
        Assert.Equal("manager-role", clusterRole.Name);

        var rules = clusterRole.GetNestedArray("rules")!;
        // Verify core -> "" and pods+services merged because both have group "" and verbs [get, list]!
        var coreGetList = rules.FirstOrDefault(r =>
        {
            var obj = r!.AsObject();
            var groups = obj["apiGroups"]?.AsArray().Select(x => x!.GetValue<string>()).ToList() ?? [];
            var res = obj["resources"]?.AsArray().Select(x => x!.GetValue<string>()).ToList() ?? [];
            return groups.SequenceEqual([""]) && res.Contains("pods");
        })?.AsObject();

        Assert.NotNull(coreGetList);
        Assert.Equal(["pods", "services"], coreGetList["resources"]!.AsArray().Select(x => x!.GetValue<string>()).ToList());
        Assert.Equal(["get", "list"], coreGetList["verbs"]!.AsArray().Select(x => x!.GetValue<string>()).ToList());

        // Verify apps/deployments verbs merged & deduplicated (watch appears once)
        var appsRule = rules.FirstOrDefault(r =>
            r!.AsObject()["apiGroups"]?.AsArray().Any(x => x!.GetValue<string>() == "apps") == true)?.AsObject();
        Assert.NotNull(appsRule);
        Assert.Equal(
            ["create", "get", "list", "update", "watch"],
            appsRule["verbs"]!.AsArray().Select(x => x!.GetValue<string>()).ToList());

        // Verify nonResourceURLs rule
        var urlRule = rules.FirstOrDefault(r => r!.AsObject().ContainsKey("nonResourceURLs"))?.AsObject();
        Assert.NotNull(urlRule);
        Assert.Equal(["/healthz", "/metrics"], urlRule["nonResourceURLs"]!.AsArray().Select(x => x!.GetValue<string>()).ToList());

        // Verify namespaced Role
        var role = docs[1];
        Assert.Equal("Role", role.Kind);
        Assert.Equal("manager-role", role.Name);
        Assert.Equal("kube-system", role.Namespace);
        var roleRules = role.GetNestedArray("rules")!;
        Assert.Single(roleRules);
        Assert.Equal(["my-cm"], roleRules[0]!.AsObject()["resourceNames"]!.AsArray().Select(x => x!.GetValue<string>()).ToList());
    }

    [Fact]
    public void WebhookGenerator_GeneratesMutatingAndValidatingConfigurations()
    {
        const string source = """
            using KubeMachinery.Annotations;

            namespace Sample.Webhooks;

            // +kubebuilder:webhook:path=/mutate-batch-v1-cronjob,mutating=true,failurePolicy=fail,sideEffects=None,groups=batch.tutorial.kubebuilder.io,resources=cronjobs,verbs=create;update,versions=v1,name=mcronjob.kb.io,admissionReviewVersions=v1,reinvocationPolicy=IfNeeded,timeoutSeconds=15
            // +kubebuilder:webhook:path=/validate-batch-v1-cronjob-extra,mutating=false,failurePolicy=fail,sideEffects=None,groups=batch.tutorial.kubebuilder.io,resources=cronjobs,verbs=delete,versions=v1,name=vcronjob-extra.kb.io,admissionReviewVersions=v1,timeoutSeconds=5
            [KubebuilderWebhook(
                Path = "/validate-batch-v1-cronjob",
                Mutating = false,
                FailurePolicy = "ignore",
                SideEffects = "NoneOnDryRun",
                Groups = new[] { "batch.tutorial.kubebuilder.io" },
                Resources = new[] { "cronjobs" },
                Verbs = new[] { "create", "update", "delete" },
                Versions = new[] { "v1" },
                Name = "vcronjob.kb.io",
                AdmissionReviewVersions = new[] { "v1" },
                MatchPolicy = "Exact")]
            public sealed class CronJobWebhook
            {
            }
            """;

        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Webhooks/CronJobWebhook.cs"] = source
        });

        var gen = new WebhookGenerator();
        var result = gen.Generate(loaded);

        Assert.NotNull(result);
        Assert.Equal("manifests.yaml", result.FileName);

        var docs = UnstructuredObject.FromYamlDocuments(result.YamlContent);
        Assert.Equal(2, docs.Count);

        var mutating = docs[0];
        Assert.Equal("admissionregistration.k8s.io/v1", mutating.ApiVersion);
        Assert.Equal("MutatingWebhookConfiguration", mutating.Kind);
        Assert.Equal("mutating-webhook-configuration", mutating.Name);

        var mWh = mutating.GetNestedArray("webhooks")![0]!.AsObject();
        Assert.Equal("mcronjob.kb.io", mWh["name"]!.GetValue<string>());
        Assert.Equal("Fail", mWh["failurePolicy"]!.GetValue<string>());
        Assert.Equal("None", mWh["sideEffects"]!.GetValue<string>());
        Assert.Equal("IfNeeded", mWh["reinvocationPolicy"]!.GetValue<string>());
        Assert.Equal(15, mWh["timeoutSeconds"]!.GetValue<long>());
        Assert.Equal("/mutate-batch-v1-cronjob", mWh["clientConfig"]!.AsObject()["service"]!.AsObject()["path"]!.GetValue<string>());
        Assert.Equal(
            ["CREATE", "UPDATE"],
            mWh["rules"]!.AsArray()[0]!.AsObject()["operations"]!.AsArray().Select(x => x!.GetValue<string>()).ToList());

        var validating = docs[1];
        Assert.Equal("admissionregistration.k8s.io/v1", validating.ApiVersion);
        Assert.Equal("ValidatingWebhookConfiguration", validating.Kind);
        Assert.Equal("validating-webhook-configuration", validating.Name);

        var vWebhooks = validating.GetNestedArray("webhooks")!;
        Assert.Equal(2, vWebhooks.Count);

        var vExtra = vWebhooks[0]!.AsObject();
        Assert.Equal("vcronjob-extra.kb.io", vExtra["name"]!.GetValue<string>());
        Assert.Equal(5, vExtra["timeoutSeconds"]!.GetValue<long>());

        var vWh = vWebhooks[1]!.AsObject();
        Assert.Equal("vcronjob.kb.io", vWh["name"]!.GetValue<string>());
        Assert.Equal("Ignore", vWh["failurePolicy"]!.GetValue<string>());
        Assert.Equal("NoneOnDryRun", vWh["sideEffects"]!.GetValue<string>());
        Assert.Equal("Exact", vWh["matchPolicy"]!.GetValue<string>());
        Assert.Equal(
            ["CREATE", "DELETE", "UPDATE"],
            vWh["rules"]!.AsArray()[0]!.AsObject()["operations"]!.AsArray().Select(x => x!.GetValue<string>()).ToList());
    }

    [Fact]
    public void WebhookGenerator_SupportsCustomConfigNameExternalUrlAndJsonPatch()
    {
        const string source = """
            namespace Sample.Webhooks;

            // +kubebuilder:webhookconfiguration:mutating=true,name=custom-mutating-cfg
            // +kubebuilder:webhook:url="https://ext.example.com:8443/mutate",mutating=true,failurePolicy=fail,sideEffects=None,groups=core,resources=pods,verbs=create,versions=v1,name=mpod.kb.io,admissionReviewVersions=v1,patch=`{"namespaceSelector":{"matchLabels":{"webhook":"enabled"}}}`
            public sealed class ExternalPodWebhook
            {
            }
            """;

        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Webhooks/ExternalPodWebhook.cs"] = source
        });

        var result = new WebhookGenerator().Generate(loaded);
        Assert.NotNull(result);

        var doc = UnstructuredObject.FromYaml(result.YamlContent);
        Assert.Equal("MutatingWebhookConfiguration", doc.Kind);
        Assert.Equal("custom-mutating-cfg", doc.Name);

        var wh = doc.GetNestedArray("webhooks")![0]!.AsObject();
        Assert.Equal("https://ext.example.com:8443/mutate", wh["clientConfig"]!.AsObject()["url"]!.GetValue<string>());
        Assert.Equal("enabled", wh["namespaceSelector"]!.AsObject()["matchLabels"]!.AsObject()["webhook"]!.GetValue<string>());
        Assert.Equal([""], wh["rules"]!.AsArray()[0]!.AsObject()["apiGroups"]!.AsArray().Select(x => x!.GetValue<string>()).ToList());
    }

    [Fact]
    public void RbacGenerator_SupportsRoleNameAttributeCoreDefaultAndValidatesNonResourceUrlsAndVerbs()
    {
        // RoleName attribute + omitted Groups defaults to core [""]
        const string validSource = """
            using KubeMachinery.Annotations;

            namespace Sample.Controllers;

            [KubebuilderRbac(RoleName = "reader-role", Resources = new[] { "pods" }, Verbs = new[] { "get", "list" })]
            public sealed class PodReader { }
            """;

        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/w/PodReader.cs"] = validSource
        });

        var result = new RbacGenerator().Generate(loaded);
        Assert.NotNull(result);
        var doc = UnstructuredObject.FromYaml(result.YamlContent);
        Assert.Equal("ClusterRole", doc.Kind);
        Assert.Equal("reader-role", doc.Name);
        var rule = doc.GetNestedArray("rules")![0]!.AsObject();
        Assert.Equal([""], rule["apiGroups"]!.AsArray().Select(x => x!.GetValue<string>()).ToList());

        // Reject nonResourceURLs on namespaced Role
        var badUrlOnRole = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/w/BadRole.cs"] = """
                // +kubebuilder:rbac:urls=/metrics,verbs=get,namespace=default
                public sealed class BadRole { }
                """
        });
        Assert.Throws<InvalidOperationException>(() => new RbacGenerator().Generate(badUrlOnRole));

        // Reject empty verbs
        var emptyVerbs = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/w/EmptyVerbs.cs"] = """
                // +kubebuilder:rbac:groups=apps,resources=deployments
                public sealed class EmptyVerbs { }
                """
        });
        Assert.Throws<InvalidOperationException>(() => new RbacGenerator().Generate(emptyVerbs));
    }

    [Fact]
    public void WebhookGenerator_ExtractsNewSsotAttributePropertiesAndValidatesConstraints()
    {
        const string validSource = """
            using KubeMachinery.Annotations;

            namespace Sample.Webhooks;

            [KubebuilderWebhook(
                Path = "/validate-v1-pod",
                ServiceName = "custom-wh-svc",
                ServiceNamespace = "wh-ns",
                ServicePort = 9443,
                TimeoutSeconds = 10,
                Mutating = false,
                FailurePolicy = "fail",
                SideEffects = "None",
                Groups = new[] { "core" },
                Resources = new[] { "pods" },
                Verbs = new[] { "create" },
                Versions = new[] { "v1" },
                Name = "vpod.kb.io")]
            [KubebuilderWebhook(
                Url = "https://wh.example.com/mutate",
                TimeoutSeconds = 12,
                Mutating = true,
                SideEffects = "NoneOnDryRun",
                Groups = new[] { "apps" },
                Resources = new[] { "deployments" },
                Verbs = new[] { "update" },
                Versions = new[] { "v1" },
                Name = "mdeploy.kb.io",
                Patch = "{\"namespaceSelector\":{\"matchLabels\":{\"env\":\"prod\"}}}")]
            public sealed class SsotWebhook { }
            """;

        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/w/SsotWebhook.cs"] = validSource
        });

        var result = new WebhookGenerator().Generate(loaded);
        Assert.NotNull(result);
        var docs = UnstructuredObject.FromYamlDocuments(result.YamlContent);
        Assert.Equal(2, docs.Count);

        var mutatingWh = docs[0].GetNestedArray("webhooks")![0]!.AsObject();
        Assert.Equal("https://wh.example.com/mutate", mutatingWh["clientConfig"]!.AsObject()["url"]!.GetValue<string>());
        Assert.Equal(12, mutatingWh["timeoutSeconds"]!.GetValue<long>());
        Assert.Equal("prod", mutatingWh["namespaceSelector"]!.AsObject()["matchLabels"]!.AsObject()["env"]!.GetValue<string>());

        var validatingWh = docs[1].GetNestedArray("webhooks")![0]!.AsObject();
        Assert.Equal(10, validatingWh["timeoutSeconds"]!.GetValue<long>());
        var svc = validatingWh["clientConfig"]!.AsObject()["service"]!.AsObject();
        Assert.Equal("custom-wh-svc", svc["name"]!.GetValue<string>());
        Assert.Equal("wh-ns", svc["namespace"]!.GetValue<string>());
        Assert.Equal(9443, svc["port"]!.GetValue<long>());

        // Validation errors:
        // 1. Both path and url
        var bothPathAndUrl = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/w/B.cs"] = """
                // +kubebuilder:webhook:path=/p,url=https://u,groups=apps,resources=deployments,verbs=create,versions=v1,name=a.kb.io,mutating=false,failurePolicy=fail,sideEffects=none,admissionReviewVersions=v1
                public class B {}
                """
        });
        Assert.Contains("cannot specify both", Assert.Throws<InvalidOperationException>(() => new WebhookGenerator().Generate(bothPathAndUrl)).Message);

        // 2. Neither path nor url
        var neitherPathNorUrl = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/w/B.cs"] = """
                // +kubebuilder:webhook:groups=apps,resources=deployments,verbs=create,versions=v1,name=a.kb.io,mutating=false,failurePolicy=fail,sideEffects=none,admissionReviewVersions=v1
                public class B {}
                """
        });
        Assert.Contains("path", Assert.Throws<InvalidOperationException>(() => new WebhookGenerator().Generate(neitherPathNorUrl)).Message);

        // 3. Invalid sideEffects for v1 (Some)
        var badSideEffects = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/w/B.cs"] = """
                // +kubebuilder:webhook:path=/p,sideEffects=Some,groups=apps,resources=deployments,verbs=create,versions=v1,name=a.kb.io,mutating=false,failurePolicy=fail,admissionReviewVersions=v1
                public class B {}
                """
        });
        Assert.Contains("sideEffects", Assert.Throws<InvalidOperationException>(() => new WebhookGenerator().Generate(badSideEffects)).Message);

        // 4. Out-of-range timeoutSeconds
        var badTimeout = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/w/B.cs"] = """
                // +kubebuilder:webhook:path=/p,timeoutSeconds=31,groups=apps,resources=deployments,verbs=create,versions=v1,name=a.kb.io,mutating=false,failurePolicy=fail,sideEffects=none,admissionReviewVersions=v1
                public class B {}
                """
        });
        Assert.Contains("timeoutSeconds", Assert.Throws<InvalidOperationException>(() => new WebhookGenerator().Generate(badTimeout)).Message);

        // 5. Duplicate webhook name
        var dupName = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/w/B.cs"] = """
                // +kubebuilder:webhook:path=/p1,groups=apps,resources=deployments,verbs=create,versions=v1,name=dup.kb.io,mutating=false,failurePolicy=fail,sideEffects=none,admissionReviewVersions=v1
                // +kubebuilder:webhook:path=/p2,groups=apps,resources=pods,verbs=create,versions=v1,name=dup.kb.io,mutating=false,failurePolicy=fail,sideEffects=none,admissionReviewVersions=v1
                public class B {}
                """
        });
        Assert.Contains("dup.kb.io", Assert.Throws<InvalidOperationException>(() => new WebhookGenerator().Generate(dupName)).Message);
    }

    [Fact]
    public void RbacGenerator_SplitsMultiResourceMarkersBeforeFourPassMerge()
    {
        // Marker 1 has resources=deployments;statefulsets with get;list.
        // Marker 2 adds watch ONLY to deployments.
        // Marker 3 has deployments in extensions with get;list;watch.
        // Without pre-merge per-resource splitting, deployments;statefulsets would fail to merge with deployments!
        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/w/Controller.cs"] = """
                // +kubebuilder:rbac:groups=apps,resources=deployments;statefulsets,verbs=get;list
                // +kubebuilder:rbac:groups=apps,resources=deployments,verbs=watch
                // +kubebuilder:rbac:groups=extensions,resources=deployments,verbs=get;list;watch
                public class Controller {}
                """
        });

        var result = new RbacGenerator().Generate(loaded);
        Assert.NotNull(result);
        var doc = KubeMachinery.Schema.UnstructuredObject.FromYaml(result.YamlContent);
        var rules = doc.GetNestedArray("rules")!;
        Assert.Equal(2, rules.Count);

        // Rule 0: apps/statefulsets -> get, list
        var rule0 = rules[0]!.AsObject();
        Assert.Equal(["apps"], rule0["apiGroups"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal(["statefulsets"], rule0["resources"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal(["get", "list"], rule0["verbs"]!.AsArray().Select(x => x!.GetValue<string>()));

        // Rule 1: apps + extensions / deployments -> get, list, watch
        var rule1 = rules[1]!.AsObject();
        Assert.Equal(["apps", "extensions"], rule1["apiGroups"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal(["deployments"], rule1["resources"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal(["get", "list", "watch"], rule1["verbs"]!.AsArray().Select(x => x!.GetValue<string>()));
    }

    [Fact]
    public void WebhookGenerator_SupportsWebhookConfigurationAndAssemblyStructTargetsAndRejectsDuplicates()
    {
        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/w/Hooks.cs"] = """
                using KubeMachinery.Annotations;

                [assembly: KubebuilderWebhookConfiguration(Name = "custom-mutating-cfg", Mutating = true)]
                [assembly: KubebuilderWebhook(
                    Path = "/mutate-v1-pod",
                    Mutating = true,
                    FailurePolicy = "fail",
                    SideEffects = "None",
                    Groups = new[] { "" },
                    Resources = new[] { "pods" },
                    Verbs = new[] { "create" },
                    Versions = new[] { "v1" },
                    Name = "mpod.kb.io",
                    AdmissionReviewVersions = new[] { "v1" })]

                namespace Hooks;

                // +kubebuilder:webhookconfiguration:name=custom-validating-cfg,mutating=false
                [KubebuilderWebhook(
                    Path = "/validate-v1-pod",
                    Mutating = false,
                    FailurePolicy = "fail",
                    SideEffects = "None",
                    Groups = new[] { "" },
                    Resources = new[] { "pods" },
                    Verbs = new[] { "create" },
                    Versions = new[] { "v1" },
                    Name = "vpod.kb.io",
                    AdmissionReviewVersions = new[] { "v1" })]
                public struct StructWebhookHolder
                {
                }
                """
        });

        var result = new WebhookGenerator().Generate(loaded);
        Assert.NotNull(result);
        var docs = KubeMachinery.Schema.UnstructuredObject.FromYamlDocuments(result.YamlContent);
        Assert.Equal(2, docs.Count);
        Assert.Equal("MutatingWebhookConfiguration", docs[0].Kind);
        Assert.Equal("custom-mutating-cfg", docs[0].Name);
        Assert.Equal("ValidatingWebhookConfiguration", docs[1].Kind);
        Assert.Equal("custom-validating-cfg", docs[1].Name);

        // Duplicate webhookconfiguration for the same mutating=true kind is rejected
        var dupConfig = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/w/Dup.cs"] = """
                // +kubebuilder:webhookconfiguration:name=cfg-one,mutating=true
                // +kubebuilder:webhookconfiguration:name=cfg-two,mutating=true
                // +kubebuilder:webhook:path=/m,mutating=true,failurePolicy=fail,sideEffects=None,groups="",resources=pods,verbs=create,versions=v1,name=m.kb.io,admissionReviewVersions=v1
                public class Dup {}
                """
        });
        var err = Assert.Throws<InvalidOperationException>(() => new WebhookGenerator().Generate(dupConfig)).Message;
        Assert.Contains("duplicate mutating kubebuilder:webhookconfiguration", err, StringComparison.OrdinalIgnoreCase);

        // Duplicate webhookconfiguration for the same mutating=false kind is also rejected
        var dupValidatingConfig = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/w/DupVal.cs"] = """
                // +kubebuilder:webhookconfiguration:name=vcfg-one,mutating=false
                // +kubebuilder:webhookconfiguration:name=vcfg-two,mutating=false
                // +kubebuilder:webhook:path=/v,mutating=false,failurePolicy=fail,sideEffects=None,groups="",resources=pods,verbs=create,versions=v1,name=v.kb.io,admissionReviewVersions=v1
                public class DupVal {}
                """
        });
        var valErr = Assert.Throws<InvalidOperationException>(() => new WebhookGenerator().Generate(dupValidatingConfig)).Message;
        Assert.Contains("duplicate validating kubebuilder:webhookconfiguration", valErr, StringComparison.OrdinalIgnoreCase);
    }
}
