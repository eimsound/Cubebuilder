using Cubebuilder.Core.Config;
using Cubebuilder.Core.Machinery;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;
using Cubebuilder.Plugins.Common.Kustomize.V2;
using KubeMachinery.FileSystem;
using KubeMachinery.Schema;
using Xunit;

namespace Cubebuilder.Plugins.Tests;

public sealed class KustomizePluginTests
{
    [Fact]
    public void PluginMetadata_MatchesExpectedContract()
    {
        var plugin = new KustomizeV2Plugin();

        Assert.Equal("kustomize.common.cubebuilder.io", plugin.Name);
        Assert.Equal(new PluginVersion(2), plugin.Version);
        Assert.Equal("kustomize.common.cubebuilder.io/v2", PluginKey.KeyFor(plugin));
        Assert.Equal([ProjectVersion.V3], plugin.SupportedProjectVersions);
        Assert.False(string.IsNullOrWhiteSpace(plugin.Description));
    }

    [Fact]
    public void Init_ClusterScoped_ScaffoldsAllExpectedKustomizeManifests()
    {
        var fs = new InMemoryFileSystem("/workspace/my-operator");
        var store = new YamlConfigStore(fs);
        store.New(ProjectVersion.V3);
        var config = store.Config!;

        var plugin = new KustomizeV2Plugin();
        var subcmd = plugin.GetInitSubcommand();

        var flags = new PluginFlagSet();
        subcmd.BindFlags(flags);
        flags.SetValue("domain", "example.org");
        flags.SetValue("project-name", "demo-operator");

        var subMeta = new SubcommandMetadata();
        subcmd.UpdateMetadata(new CommandMetadata("cubebuilder"), subMeta);
        Assert.Contains("config", subMeta.Description);
        Assert.Contains("kustomize.common.cubebuilder.io/v2", subMeta.Examples);

        ((IRequiresValidationSubcommand)subcmd).Validate();
        subcmd.InjectConfig(config);
        subcmd.PreScaffold(fs);
        subcmd.Scaffold(fs);
        store.Save();

        Assert.Equal("example.org", config.Domain);
        Assert.Equal("demo-operator", config.ProjectName);
        Assert.False(config.IsNamespaced());

        string[] expectedFiles =
        [
            "config/default/kustomization.yaml",
            "config/default/manager_metrics_patch.yaml",
            "config/default/cert_metrics_manager_patch.yaml",
            "config/default/metrics_service.yaml",
            "config/manager/kustomization.yaml",
            "config/manager/manager.yaml",
            "config/rbac/kustomization.yaml",
            "config/rbac/service_account.yaml",
            "config/rbac/role.yaml",
            "config/rbac/role_binding.yaml",
            "config/rbac/leader_election_role.yaml",
            "config/rbac/leader_election_role_binding.yaml",
            "config/rbac/metrics_auth_role.yaml",
            "config/rbac/metrics_auth_role_binding.yaml",
            "config/rbac/metrics_reader_role.yaml",
            "config/prometheus/kustomization.yaml",
            "config/prometheus/monitor.yaml",
            "config/prometheus/monitor_tls_patch.yaml",
            "config/network-policy/kustomization.yaml",
            "config/network-policy/allow-metrics-traffic.yaml",
            "config/network-policy/allow-webhook-traffic.yaml",
            "config/certmanager/kustomization.yaml",
            "config/certmanager/issuer.yaml",
            "config/certmanager/certificate-metrics.yaml",
            "config/certmanager/certificate-webhook.yaml",
            "config/certmanager/kustomizeconfig.yaml"
        ];

        foreach (var path in expectedFiles)
        {
            Assert.True(fs.FileExists(path), $"Expected scaffolded file '{path}' to exist.");
        }

        // Verify manager.yaml parses as valid Kubernetes YAML documents and targets the Native AOT /manager binary
        var managerYaml = fs.ReadAllText("config/manager/manager.yaml");
        var managerDocs = UnstructuredObject.FromYamlDocuments(managerYaml);
        Assert.Equal(2, managerDocs.Count);
        Assert.Equal("Namespace", managerDocs[0].Kind);
        Assert.Equal("Deployment", managerDocs[1].Kind);
        Assert.Equal("kustomize", managerDocs[1].Labels["app.kubernetes.io/managed-by"]);
        Assert.True(managerDocs[1].GetNestedBool("spec", "template", "spec", "securityContext", "runAsNonRoot"));
        Assert.Contains("command:\n        - /manager", managerYaml);
        Assert.DoesNotContain("WATCH_NAMESPACE", managerYaml);
        Assert.Contains("/healthz", managerYaml);
        Assert.Contains("/readyz", managerYaml);

        // Cluster-scoped RBAC
        var roleObj = UnstructuredObject.FromYaml(fs.ReadAllText("config/rbac/role.yaml"));
        var bindingObj = UnstructuredObject.FromYaml(fs.ReadAllText("config/rbac/role_binding.yaml"));
        Assert.Equal("ClusterRole", roleObj.Kind);
        Assert.Equal("ClusterRoleBinding", bindingObj.Kind);
    }

    [Fact]
    public void Init_Namespaced_ScaffoldsNamespacedRoleAndWatchNamespaceEnv()
    {
        var fs = new InMemoryFileSystem("/workspace/ns-op");
        var config = new ConfigV3();

        var plugin = new KustomizeV2Plugin();
        var subcmd = plugin.GetInitSubcommand();
        var flags = new PluginFlagSet();
        subcmd.BindFlags(flags);
        flags.SetValue("domain", "ns.example.io");
        flags.SetValue("namespaced", true);

        subcmd.InjectConfig(config);
        subcmd.Scaffold(fs);

        Assert.True(config.IsNamespaced());
        Assert.Equal("ns-op", config.ProjectName);

        var managerYaml = fs.ReadAllText("config/manager/manager.yaml");
        var docs = UnstructuredObject.FromYamlDocuments(managerYaml);
        Assert.Equal(2, docs.Count);
        Assert.Contains("WATCH_NAMESPACE", managerYaml);

        var roleObj = UnstructuredObject.FromYaml(fs.ReadAllText("config/rbac/role.yaml"));
        var bindingObj = UnstructuredObject.FromYaml(fs.ReadAllText("config/rbac/role_binding.yaml"));
        Assert.Equal("Role", roleObj.Kind);
        Assert.Equal("RoleBinding", bindingObj.Kind);
    }

    [Theory]
    [InlineData("Invalid_Domain", "valid-name")]
    [InlineData("example.org", "Invalid_Project")]
    public void Init_InvalidDomainOrProjectName_ThrowsArgumentException(string domain, string projectName)
    {
        var config = new ConfigV3();
        var subcmd = new KustomizeV2Plugin().GetInitSubcommand();
        var flags = new PluginFlagSet();
        subcmd.BindFlags(flags);
        flags.SetValue("domain", domain);
        flags.SetValue("project-name", projectName);

        Assert.Throws<ArgumentException>(() => ((IRequiresValidationSubcommand)subcmd).Validate());
        Assert.Throws<ArgumentException>(() => subcmd.InjectConfig(config));
    }

    [Fact]
    public void CreateApi_ScaffoldsCrdSamplesRbacAndUpdatesKustomizations()
    {
        var (fs, config) = InitProject("demo-app", "acme.io");

        var resource1 = new Resource
        {
            Gvk = new Gvk("cache", "acme.io", "v1alpha1", "Memcached"),
            Plural = "memcacheds",
            Api = new ResourceApi { CrdVersion = "v1", Namespaced = true }
        };

        var plugin = new KustomizeV2Plugin();
        var apiSubcmd = plugin.GetCreateApiSubcommand();
        var flags = new PluginFlagSet();
        apiSubcmd.BindFlags(flags);
        apiSubcmd.InjectConfig(config);
        apiSubcmd.InjectResource(resource1);
        apiSubcmd.Scaffold(fs);

        Assert.True(fs.FileExists("config/crd/kustomization.yaml"));
        Assert.True(fs.FileExists("config/crd/kustomizeconfig.yaml"));
        Assert.True(fs.FileExists("config/samples/kustomization.yaml"));
        Assert.True(fs.FileExists("config/samples/cache_v1alpha1_memcached.yaml"));
        Assert.True(fs.FileExists("config/rbac/memcached_admin_role.yaml"));
        Assert.True(fs.FileExists("config/rbac/memcached_editor_role.yaml"));
        Assert.True(fs.FileExists("config/rbac/memcached_viewer_role.yaml"));

        var crdKust = fs.ReadAllText("config/crd/kustomization.yaml");
        Assert.Contains("- bases/cache.acme.io_memcacheds.yaml", crdKust);

        var samplesKust = fs.ReadAllText("config/samples/kustomization.yaml");
        Assert.Contains("- cache_v1alpha1_memcached.yaml", samplesKust);

        var defaultKust = fs.ReadAllText("config/default/kustomization.yaml");
        Assert.Contains("\n- ../crd\n", defaultKust);
        Assert.DoesNotContain("#- ../crd", defaultKust);

        var rbacKust = fs.ReadAllText("config/rbac/kustomization.yaml");
        Assert.Contains("- memcached_admin_role.yaml", rbacKust);
        Assert.Contains("- memcached_editor_role.yaml", rbacKust);
        Assert.Contains("- memcached_viewer_role.yaml", rbacKust);
        Assert.EndsWith("\n", rbacKust);

        // Second API resource appends idempotently via markers
        var resource2 = new Resource
        {
            Gvk = new Gvk("cache", "acme.io", "v1alpha1", "Redis"),
            Plural = "redis",
            Api = new ResourceApi { CrdVersion = "v1", Namespaced = true }
        };
        var apiSubcmd2 = plugin.GetCreateApiSubcommand();
        apiSubcmd2.InjectConfig(config);
        apiSubcmd2.InjectResource(resource2);
        apiSubcmd2.Scaffold(fs);

        crdKust = fs.ReadAllText("config/crd/kustomization.yaml");
        Assert.Contains("- bases/cache.acme.io_memcacheds.yaml", crdKust);
        Assert.Contains("- bases/cache.acme.io_redis.yaml", crdKust);

        // Re-running same resource without --force fails on existing sample, with --force succeeds
        var apiNoForce = plugin.GetCreateApiSubcommand();
        apiNoForce.InjectConfig(config);
        apiNoForce.InjectResource(resource1);
        Assert.Throws<FileAlreadyExistsException>(() => apiNoForce.Scaffold(fs));

        var apiWithForce = plugin.GetCreateApiSubcommand();
        var forceFlags = new PluginFlagSet();
        apiWithForce.BindFlags(forceFlags);
        forceFlags.SetValue("force", true);
        apiWithForce.InjectConfig(config);
        apiWithForce.InjectResource(resource1);
        apiWithForce.Scaffold(fs);
    }

    [Fact]
    public void CreateWebhook_ScaffoldsWebhookPatchesAndUncommentsDefaultAndCrdKustomizations()
    {
        var (fs, config) = InitProject("demo-app", "acme.io");

        var resource = new Resource
        {
            Gvk = new Gvk("batch", "acme.io", "v1", "CronJob"),
            Plural = "cronjobs",
            Api = new ResourceApi { CrdVersion = "v1", Namespaced = true },
            Webhooks = new ResourceWebhooks
            {
                WebhookVersion = "v1",
                Defaulting = true,
                Validation = true,
                Conversion = true
            }
        };

        var plugin = new KustomizeV2Plugin();
        var apiSubcmd = plugin.GetCreateApiSubcommand();
        apiSubcmd.InjectConfig(config);
        apiSubcmd.InjectResource(resource);
        apiSubcmd.Scaffold(fs);

        var webhookSubcmd = plugin.GetCreateWebhookSubcommand();
        var flags = new PluginFlagSet();
        webhookSubcmd.BindFlags(flags);
        webhookSubcmd.InjectConfig(config);
        webhookSubcmd.InjectResource(resource);
        webhookSubcmd.Scaffold(fs);

        Assert.True(fs.FileExists("config/default/manager_webhook_patch.yaml"));
        Assert.True(fs.FileExists("config/webhook/kustomization.yaml"));
        Assert.True(fs.FileExists("config/webhook/service.yaml"));
        Assert.False(fs.FileExists("config/webhook/kustomizeconfig.yaml"));
        Assert.True(fs.FileExists("config/crd/patches/webhook_in_cronjobs.yaml"));
        Assert.False(fs.FileExists("config/crd/patches/cainjection_in_cronjobs.yaml"));

        var webhookKust = fs.ReadAllText("config/webhook/kustomization.yaml");
        Assert.Contains("- manifests.yaml", webhookKust);
        Assert.Contains("- service.yaml", webhookKust);
        Assert.DoesNotContain("kustomizeconfig.yaml", webhookKust);

        var defaultKust = fs.ReadAllText("config/default/kustomization.yaml");
        Assert.Contains("\n- ../webhook\n", defaultKust);
        Assert.Contains("\n- ../certmanager\n", defaultKust);
        Assert.Contains("\n- path: manager_webhook_patch.yaml\n", defaultKust);
        Assert.Contains("\nreplacements:\n", defaultKust);
        Assert.Contains("        kind: ValidatingWebhookConfiguration", defaultKust);
        Assert.Contains("        kind: MutatingWebhookConfiguration", defaultKust);
        Assert.Contains("        name: cronjobs.batch.acme.io", defaultKust);
        flags.SetValue("force", true);
        webhookSubcmd.Scaffold(fs);
        Assert.Equal(defaultKust, fs.ReadAllText("config/default/kustomization.yaml"));

        var crdKust = fs.ReadAllText("config/crd/kustomization.yaml");
        Assert.Contains("- path: patches/webhook_in_cronjobs.yaml", crdKust);
        Assert.DoesNotContain("cainjection_in_", crdKust);
        Assert.Contains("\nconfigurations:\n- kustomizeconfig.yaml", crdKust);

        var netPolKust = fs.ReadAllText("config/network-policy/kustomization.yaml");
        Assert.Contains("- allow-webhook-traffic.yaml", netPolKust);
    }

    [Fact]
    public void CreateApiAndWebhook_MultiGroup_UsesGroupPrefixedRoleAndPatchFilenames()
    {
        var (fs, config) = InitProject("multi-app", "acme.io");
        config.SetMultiGroup();

        var resource = new Resource
        {
            Gvk = new Gvk("crew", "acme.io", "v1", "Captain"),
            Plural = "captains",
            Api = new ResourceApi { CrdVersion = "v1", Namespaced = true },
            Webhooks = new ResourceWebhooks { WebhookVersion = "v1", Conversion = true }
        };

        var plugin = new KustomizeV2Plugin();
        var api = plugin.GetCreateApiSubcommand();
        api.InjectConfig(config);
        api.InjectResource(resource);
        api.Scaffold(fs);

        Assert.True(fs.FileExists("config/rbac/crew_captain_admin_role.yaml"));
        Assert.True(fs.FileExists("config/rbac/crew_captain_editor_role.yaml"));
        Assert.True(fs.FileExists("config/rbac/crew_captain_viewer_role.yaml"));

        var webhook = plugin.GetCreateWebhookSubcommand();
        webhook.InjectConfig(config);
        webhook.InjectResource(resource);
        webhook.Scaffold(fs);

        Assert.True(fs.FileExists("config/crd/patches/webhook_in_crew_captains.yaml"));
        Assert.False(fs.FileExists("config/crd/patches/cainjection_in_crew_captains.yaml"));

        var crdKust = fs.ReadAllText("config/crd/kustomization.yaml");
        Assert.Contains("- path: patches/webhook_in_crew_captains.yaml", crdKust);
        Assert.DoesNotContain("cainjection_in_", crdKust);
    }

    [Fact]
    public void CreateWebhook_SecondConversionWebhook_UncommentsTargetAndOmitsManifestsForConversionOnly()
    {
        var (fs, config) = InitProject("conv-app", "acme.io");
        var plugin = new KustomizeV2Plugin();

        var r1 = new Resource
        {
            Gvk = new Gvk("batch", "acme.io", "v1", "CronJob"),
            Plural = "cronjobs",
            Api = new ResourceApi { CrdVersion = "v1", Namespaced = true },
            Webhooks = new ResourceWebhooks { WebhookVersion = "v1", Conversion = true }
        };
        var r2 = new Resource
        {
            Gvk = new Gvk("batch", "acme.io", "v1", "Workflow"),
            Plural = "workflows",
            Api = new ResourceApi { CrdVersion = "v1", Namespaced = true },
            Webhooks = new ResourceWebhooks { WebhookVersion = "v1", Conversion = true }
        };

        foreach (var r in new[] { r1, r2 })
        {
            var api = plugin.GetCreateApiSubcommand();
            api.InjectConfig(config);
            api.InjectResource(r);
            api.Scaffold(fs);

            var wh = plugin.GetCreateWebhookSubcommand();
            wh.InjectConfig(config);
            wh.InjectResource(r);
            wh.Scaffold(fs);
        }

        // Conversion-only webhook should not reference missing manifests.yaml
        var webhookKust = fs.ReadAllText("config/webhook/kustomization.yaml");
        Assert.DoesNotContain("manifests.yaml", webhookKust);
        Assert.Contains("- service.yaml", webhookKust);

        // Both 1st AND 2nd conversion webhook targets must be UNCOMMENTED in config/default/kustomization.yaml
        var defaultKust = fs.ReadAllText("config/default/kustomization.yaml");
        Assert.Contains("\n         name: cronjobs.batch.acme.io\n", defaultKust);
        Assert.Contains("\n         name: workflows.batch.acme.io\n", defaultKust);
        Assert.DoesNotContain("#         name: workflows.batch.acme.io", defaultKust);

        // Adding a validating webhook afterwards inserts - manifests.yaml into config/webhook/kustomization.yaml
        var r3 = new Resource
        {
            Gvk = new Gvk("batch", "acme.io", "v1", "CronJob"),
            Plural = "cronjobs",
            Api = new ResourceApi { CrdVersion = "v1", Namespaced = true },
            Webhooks = new ResourceWebhooks { WebhookVersion = "v1", Conversion = true, Validation = true }
        };
        var wh3 = plugin.GetCreateWebhookSubcommand();
        wh3.InjectConfig(config);
        wh3.InjectResource(r3);
        wh3.Scaffold(fs);

        Assert.Contains("- manifests.yaml", fs.ReadAllText("config/webhook/kustomization.yaml"));
    }

    [Fact]
    public void Edit_NamespacedToggle_UpdatesRbacKindsAndManagerWatchNamespace()
    {
        var (fs, config) = InitProject("toggle-app", "acme.io");
        var plugin = new KustomizeV2Plugin();

        // Add an API resource first so CRD helper roles exist too
        var resource = new Resource
        {
            Gvk = new Gvk("cache", "acme.io", "v1", "Memcached"),
            Plural = "memcacheds",
            Api = new ResourceApi { CrdVersion = "v1", Namespaced = true }
        };
        config.UpdateResource(resource);
        var api = plugin.GetCreateApiSubcommand();
        api.InjectConfig(config);
        api.InjectResource(resource);
        api.Scaffold(fs);

        // Toggle to namespaced
        var editOn = plugin.GetEditSubcommand();
        var onFlags = new PluginFlagSet();
        editOn.BindFlags(onFlags);
        onFlags.SetValue("namespaced", true);
        editOn.InjectConfig(config);
        editOn.Scaffold(fs);

        Assert.True(config.IsNamespaced());
        Assert.Equal("Role", UnstructuredObject.FromYaml(fs.ReadAllText("config/rbac/role.yaml")).Kind);
        Assert.Equal("RoleBinding", UnstructuredObject.FromYaml(fs.ReadAllText("config/rbac/role_binding.yaml")).Kind);
        Assert.Equal("Role", UnstructuredObject.FromYaml(fs.ReadAllText("config/rbac/memcached_editor_role.yaml")).Kind);
        var managerNamespaced = fs.ReadAllText("config/manager/manager.yaml");
        Assert.Contains("WATCH_NAMESPACE", managerNamespaced);
        Assert.Equal(2, UnstructuredObject.FromYamlDocuments(managerNamespaced).Count);

        // Toggle back to cluster-scoped
        var editOff = plugin.GetEditSubcommand();
        var offFlags = new PluginFlagSet();
        editOff.BindFlags(offFlags);
        offFlags.SetValue("namespaced", false);
        editOff.InjectConfig(config);
        editOff.Scaffold(fs);

        Assert.False(config.IsNamespaced());
        Assert.Equal("ClusterRole", UnstructuredObject.FromYaml(fs.ReadAllText("config/rbac/role.yaml")).Kind);
        Assert.Equal("ClusterRoleBinding", UnstructuredObject.FromYaml(fs.ReadAllText("config/rbac/role_binding.yaml")).Kind);
        Assert.Equal("ClusterRole", UnstructuredObject.FromYaml(fs.ReadAllText("config/rbac/memcached_editor_role.yaml")).Kind);
        var managerCluster = fs.ReadAllText("config/manager/manager.yaml");
        Assert.DoesNotContain("WATCH_NAMESPACE", managerCluster);
        Assert.Equal(2, UnstructuredObject.FromYamlDocuments(managerCluster).Count);
    }

    private static (InMemoryFileSystem Fs, ConfigV3 Config) InitProject(string projectName, string domain)
    {
        var fs = new InMemoryFileSystem($"/workspace/{projectName}");
        var config = new ConfigV3();
        var subcmd = new KustomizeV2Plugin().GetInitSubcommand();
        var flags = new PluginFlagSet();
        subcmd.BindFlags(flags);
        flags.SetValue("domain", domain);
        flags.SetValue("project-name", projectName);
        subcmd.InjectConfig(config);
        subcmd.Scaffold(fs);
        return (fs, config);
    }

    [Fact]
    public void ProjectName_LeavesRoomForSystemSuffixAndPreservesYamlStrings()
    {
        Assert.Throws<ArgumentException>(() => InitProject(new string('a', 57), "example.org"));
        var (fs, _) = InitProject("true", "example.org");
        var manifests = UnstructuredObject.FromYamlDocuments(fs.ReadAllText("config/manager/manager.yaml"));
        Assert.All(manifests, m => Assert.Equal("true", m.GetNestedString("metadata", "labels", "app.kubernetes.io/name")));
    }
}
