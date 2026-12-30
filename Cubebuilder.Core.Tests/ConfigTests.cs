using Cubebuilder.Core.Config;
using Cubebuilder.Core.Model;
using KubeMachinery.FileSystem;
using Xunit;

namespace Cubebuilder.Core.Tests;

public sealed class ConfigTests
{
    internal sealed class SamplePluginConfig
    {
        public string ChartPath { get; set; } = string.Empty;
        public bool Enabled { get; set; }
        public List<string> Tags { get; set; } = [];
    }

    internal sealed class HelmWirePluginConfig
    {
        public string Manifests { get; set; } = string.Empty;
        public string Output { get; set; } = string.Empty;
    }

    internal sealed class EmptyPluginConfig;

    [Fact]
    public void ProjectVersion_ParseValidateCompareAndToString_BehavesCorrectly()
    {
        Assert.Equal(ProjectVersion.V3, ProjectVersion.Parse("3"));
        Assert.Equal(new ProjectVersion(3, Stage.Alpha), ProjectVersion.Parse("3-alpha"));
        Assert.Equal(new ProjectVersion(3, Stage.Beta), ProjectVersion.Parse("3-beta"));
        Assert.Equal("3", ProjectVersion.V3.ToString());
        Assert.Equal("3-alpha", new ProjectVersion(3, Stage.Alpha).ToString());
        Assert.True(ProjectVersion.V3.IsStable);
        Assert.False(new ProjectVersion(3, Stage.Alpha).IsStable);

        Assert.True(new ProjectVersion(3, Stage.Alpha) < new ProjectVersion(3, Stage.Beta));
        Assert.True(new ProjectVersion(3, Stage.Beta) < ProjectVersion.V3);
        Assert.True(ProjectVersion.V3 < new ProjectVersion(4));

        Assert.Throws<FormatException>(() => ProjectVersion.Parse(""));
        Assert.Throws<FormatException>(() => ProjectVersion.Parse("0"));
        Assert.Throws<FormatException>(() => ProjectVersion.Parse("-3"));
        Assert.Throws<FormatException>(() => ProjectVersion.Parse("3-invalid"));
        Assert.Throws<InvalidOperationException>(() => new ProjectVersion(0).Validate());
    }

    [Fact]
    public void ConfigV3_ResourcesAndPluginConfigRoundTrip_PreservesCompatibility()
    {
        var cfg = new ConfigV3
        {
            Domain = "example.com",
            Repository = "github.com/myorg/my-operator",
            ProjectName = "my-operator",
            CliVersion = "0.1.0"
        };
        cfg.SetPluginChain(["csharp.cubebuilder.io/v1", "kustomize.common.kubebuilder.io/v2"]);
        cfg.SetMultiGroup();
        cfg.SetNamespaced();

        var gvk = new Gvk("cache", "example.com", "v1alpha1", "Memcached");
        cfg.AddResource(new Resource
        {
            Gvk = gvk,
            Plural = Resource.RegularPlural("Memcached"),
            Path = "MyOperator.Api.Cache.V1Alpha1",
            Api = new ResourceApi { CrdVersion = "v1", Namespaced = true },
            Controllers = new ResourceControllers(["memcached"]),
            Webhooks = new ResourceWebhooks { WebhookVersion = "v1", Defaulting = true, Validation = true }
        });

        cfg.EncodePluginConfig("helm.kubebuilder.io/v2-alpha", new SamplePluginConfig
        {
            ChartPath = "dist/chart",
            Enabled = true,
            Tags = ["k8s", "operator"]
        });

        Assert.Equal(1, cfg.ResourcesLength());
        Assert.True(cfg.HasResource(gvk));
        Assert.True(cfg.HasGroup("CACHE"));
        Assert.False(cfg.HasGroup("batch"));
        Assert.Equal(["v1"], cfg.ListCrdVersions());
        Assert.Equal(["v1"], cfg.ListWebhookVersions());

        var loadedRes = cfg.GetResource(gvk);
        Assert.Equal("memcacheds", loadedRes.Plural);
        Assert.Throws<ResourceNotFoundException>(() => cfg.GetResource(new Gvk("x", "y", "v1", "Missing")));

        var yaml = cfg.SerializeYaml();
        Assert.Contains("version: \"3\"", yaml.Replace('\'', '"'));
        Assert.Contains("domain: example.com", yaml);
        Assert.Contains("projectName: my-operator", yaml);
        Assert.Contains("multigroup: true", yaml);
        Assert.Contains("namespaced: true", yaml);
        Assert.DoesNotContain("plural: memcacheds", yaml); // regular plural omitted

        var roundTripped = new ConfigV3();
        roundTripped.DeserializeYaml(yaml);

        Assert.Equal(ProjectVersion.V3, roundTripped.Version);
        Assert.Equal("example.com", roundTripped.Domain);
        Assert.Equal("github.com/myorg/my-operator", roundTripped.Repository);
        Assert.Equal("my-operator", roundTripped.ProjectName);
        Assert.Equal("0.1.0", roundTripped.CliVersion);
        Assert.Equal(["csharp.cubebuilder.io/v1", "kustomize.common.kubebuilder.io/v2"], roundTripped.PluginChain);
        Assert.True(roundTripped.IsMultiGroup());
        Assert.True(roundTripped.IsNamespaced());
        Assert.Equal(1, roundTripped.ResourcesLength());

        var rtRes = roundTripped.GetResource(gvk);
        Assert.Equal("memcacheds", rtRes.Plural);
        Assert.True(rtRes.HasApi());
        Assert.True(rtRes.HasControllerWithName("memcached"));
        Assert.True(rtRes.HasDefaultingWebhook());
        Assert.True(rtRes.HasValidationWebhook());

        var decodedPlugin = roundTripped.DecodePluginConfig<SamplePluginConfig>("helm.kubebuilder.io/v2-alpha");
        Assert.Equal("dist/chart", decodedPlugin.ChartPath);
        Assert.True(decodedPlugin.Enabled);
        Assert.Equal(["k8s", "operator"], decodedPlugin.Tags);
        Assert.Throws<PluginKeyNotFoundException>(() => roundTripped.DecodePluginConfig<SamplePluginConfig>("missing.plugin/v1"));
    }

    [Fact]
    public void ConfigV3_ReadsKubebuilderProjectFileWithLegacyLayoutControllerAndUnknownPlugins()
    {
        const string kubebuilderProjectYaml = """
            domain: tutorial.kubebuilder.io
            layout: go.kubebuilder.io/v4
            plugins:
              manifests.sdk.operatorframework.io/v2: {}
              custom.example.io/v1:
                nested:
                  flag: true
                  count: 42
            projectName: cronjob-operator
            repo: tutorial.kubebuilder.io/project
            resources:
            - api:
                crdVersion: v1
                namespaced: true
              controller: true
              domain: tutorial.kubebuilder.io
              group: batch
              kind: CronJob
              module: github.com/example/ext@v1.0.0
              path: tutorial.kubebuilder.io/project/api/v1
              version: v1
            version: "3"
            unknownFutureField: ignored-gracefully
            """;

        var cfg = new ConfigV3();
        cfg.DeserializeYaml(kubebuilderProjectYaml);

        Assert.Equal(["go.kubebuilder.io/v4"], cfg.PluginChain);
        Assert.True(cfg.HasPluginConfig("manifests.sdk.operatorframework.io/v2"));
        Assert.True(cfg.HasPluginConfig("custom.example.io/v1"));

        var gvk = new Gvk("batch", "tutorial.kubebuilder.io", "v1", "CronJob");
        var res = cfg.GetResource(gvk);
        Assert.True(res.HasController());
        Assert.True(res.HasControllerWithName("cronjob"));
        Assert.Equal("github.com/example/ext@v1.0.0", res.Package);

        // Re-serializing migrates legacy controller: true -> controllers: [{name: cronjob}] and preserves unknown plugins
        var reserialized = cfg.SerializeYaml();
        Assert.Contains("controllers:", reserialized);
        Assert.Contains("name: cronjob", reserialized);
        Assert.Contains("custom.example.io/v1:", reserialized);
        Assert.Contains("count: 42", reserialized);
    }

    [Fact]
    public void YamlConfigStore_NewSaveLoadAndErrorCases_BehavesCorrectly()
    {
        var fs = new InMemoryFileSystem();
        var store = new YamlConfigStore(fs);

        // Saving before initialization fails
        Assert.Throws<ConfigSaveException>(() => store.Save());

        store.New(ProjectVersion.V3);
        Assert.NotNull(store.Config);
        store.Config!.Domain = "acme.io";
        store.Config.ProjectName = "acme-operator";
        store.Save();

        Assert.True(fs.FileExists(YamlConfigStore.DefaultFileName));
        var raw = fs.ReadAllText(YamlConfigStore.DefaultFileName);
        Assert.StartsWith("# Code generated by tool. DO NOT EDIT.", raw);

        // Creating a new config and trying to overwrite an existing PROJECT fails
        var store2 = new YamlConfigStore(fs);
        store2.New(ProjectVersion.V3);
        Assert.Throws<ConfigSaveException>(() => store2.Save());

        // Loading and updating succeeds
        store2.Load();
        Assert.Equal("acme.io", store2.Config!.Domain);
        Assert.Equal("acme-operator", store2.Config.ProjectName);
        store2.Config.SetMultiGroup();
        store2.Save();

        var store3 = new YamlConfigStore(fs);
        store3.LoadFrom(YamlConfigStore.DefaultFileName);
        Assert.True(store3.Config!.IsMultiGroup());

        // Loading missing file fails with ConfigLoadException
        Assert.Throws<ConfigLoadException>(() => store3.LoadFrom("NON_EXISTENT"));

        // Unsupported version fails
        Assert.Throws<UnsupportedVersionException>(() => ConfigRegistry.Default.Create(new ProjectVersion(99)));
    }

    [Fact]
    public void ConfigV3_UpdateResource_MergesExistingAndAddsNew()
    {
        var cfg = new ConfigV3 { Domain = "example.com" };
        var gvk = new Gvk("cache", "example.com", "v1", "Redis");

        cfg.UpdateResource(new Resource
        {
            Gvk = gvk.Copy(),
            Plural = Resource.RegularPlural("Redis"),
            Api = new ResourceApi { CrdVersion = "v1", Namespaced = true }
        });
        Assert.Equal(1, cfg.ResourcesLength());

        cfg.UpdateResource(new Resource
        {
            Gvk = gvk.Copy(),
            Plural = Resource.RegularPlural("Redis"),
            Controllers = new ResourceControllers(["redis", "redis-backup"]),
            Webhooks = new ResourceWebhooks { WebhookVersion = "v1", Validation = true }
        });
        Assert.Equal(1, cfg.ResourcesLength());

        var merged = cfg.GetResource(gvk);
        Assert.True(merged.HasApi());
        Assert.True(merged.HasControllerWithName("redis"));
        Assert.True(merged.HasControllerWithName("redis-backup"));
        Assert.True(merged.HasValidationWebhook());
    }

    [Fact]
    public void ConfigV3_ModuleFieldRoundTripAndNoEmptyStringPollution()
    {
        var cfg = new ConfigV3
        {
            Domain = "example.com",
            ProjectName = "demo"
        };

        var gvk = new Gvk("batch", "example.com", "v1", "CronJob");
        cfg.AddResource(new Resource
        {
            Gvk = gvk,
            Plural = Resource.RegularPlural("CronJob"),
            Path = "github.com/example/ext/api/v1",
            External = true,
            Package = "github.com/example/ext@v1.2.3",
            Api = new ResourceApi { CrdVersion = "v1", Namespaced = true },
            Webhooks = new ResourceWebhooks { WebhookVersion = "v1", Defaulting = true }
        });

        var yaml = cfg.SerializeYaml();
        Assert.Contains("module: github.com/example/ext@v1.2.3", yaml.Replace("\"", string.Empty, StringComparison.Ordinal));
        Assert.DoesNotContain("package:", yaml);
        Assert.DoesNotContain("defaultingPath:", yaml);
        Assert.DoesNotContain("validationPath:", yaml);

        // Round-trip module field
        var reloaded = new ConfigV3();
        reloaded.DeserializeYaml(yaml);
        Assert.Equal("github.com/example/ext@v1.2.3", reloaded.GetResource(gvk).Package);

        // Legacy 'package:' field is still accepted on load
        const string legacyPackageYaml = """
            domain: example.com
            resources:
            - domain: example.com
              group: batch
              kind: CronJob
              package: github.com/legacy/pkg@v0.9.0
              version: v1
            version: "3"
            """;
        var legacyCfg = new ConfigV3();
        legacyCfg.DeserializeYaml(legacyPackageYaml);
        Assert.Equal("github.com/legacy/pkg@v0.9.0", legacyCfg.GetResource(gvk).Package);
        Assert.Contains("module: github.com/legacy/pkg@v0.9.0", legacyCfg.SerializeYaml().Replace("\"", string.Empty, StringComparison.Ordinal));
    }

    [Fact]
    public void ConfigV3_UpdateResource_HandlesExplicitRegularPluralFromProjectFile()
    {
        const string projectWithExplicitRegularPlural = """
            domain: example.com
            resources:
            - api:
                crdVersion: v1
                namespaced: true
              domain: example.com
              group: batch
              kind: CronJob
              plural: cronjobs
              version: v1
            version: "3"
            """;

        var cfg = new ConfigV3();
        cfg.DeserializeYaml(projectWithExplicitRegularPlural);

        var gvk = new Gvk("batch", "example.com", "v1", "CronJob");
        cfg.UpdateResource(new Resource
        {
            Gvk = gvk,
            Plural = Resource.RegularPlural("CronJob"),
            Webhooks = new ResourceWebhooks { WebhookVersion = "v1", Validation = true }
        });

        var updated = cfg.GetResource(gvk);
        Assert.Equal("cronjobs", updated.Plural);
        Assert.True(updated.HasApi());
        Assert.True(updated.HasValidationWebhook());
        Assert.DoesNotContain("plural: cronjobs", cfg.SerializeYaml());
    }

    [Fact]
    public void ConfigV3_DeserializeYaml_RejectsMissingOrMismatchedVersionAtomically()
    {
        var cfg = new ConfigV3
        {
            Domain = "original.io",
            ProjectName = "original"
        };

        const string missingVersionYaml = """
            domain: mutated.io
            projectName: mutated
            """;
        Assert.Throws<ConfigUnmarshalException>(() => cfg.DeserializeYaml(missingVersionYaml));
        Assert.Equal("original.io", cfg.Domain);
        Assert.Equal("original", cfg.ProjectName);

        const string wrongVersionYaml = """
            domain: mutated.io
            version: "4"
            """;
        var ex = Assert.Throws<UnsupportedVersionException>(() => cfg.DeserializeYaml(wrongVersionYaml));
        Assert.Equal(new ProjectVersion(4), ex.Version);
        Assert.Equal("original.io", cfg.Domain);
    }

    [Fact]
    public void ConfigV3_PluginsDefensiveCopyAndEmptyLayoutStringAndNullControllers()
    {
        const string yaml = """
            domain: example.com
            layout: ""
            plugins:
              custom.io/v1:
                nested:
                  flag: true
            resources:
            - domain: example.com
              group: batch
              kind: CronJob
              version: v1
              controllers:
              - null
              - name: cronjob
            version: "3"
            """;

        var cfg = new ConfigV3();
        cfg.DeserializeYaml(yaml);

        Assert.Empty(cfg.PluginChain);

        var res = cfg.GetResource(new Gvk("batch", "example.com", "v1", "CronJob"));
        Assert.Equal(["cronjob"], res.GetControllerNames());

        // Mutating snapshot returned by Plugins does not mutate internal state
        var snapshot = cfg.Plugins;
        snapshot["custom.io/v1"]!["nested"]!["flag"] = false;
        Assert.True(cfg.Plugins["custom.io/v1"]!["nested"]!["flag"]!.GetValue<bool>());
    }

    [Fact]
    public void YamlConfigStore_FailedLoadPreservesMustNotExistAndWrapsFileNotFound()
    {
        var fs = new InMemoryFileSystem();
        fs.WriteAllText(YamlConfigStore.DefaultFileName, "version: \"3\"\ndomain: existing.io\n");

        var store = new YamlConfigStore(fs);
        store.New(ProjectVersion.V3);
        store.Config!.Domain = "new.io";

        // Failed LoadFrom on a missing file must wrap FileNotFoundException and preserve _mustNotExist
        var loadEx = Assert.Throws<ConfigLoadException>(() => store.LoadFrom("DOES_NOT_EXIST"));
        Assert.IsType<FileNotFoundException>(loadEx.InnerException);

        // Because LoadFrom failed, _mustNotExist is still true, so Save() refuses to overwrite existing PROJECT
        Assert.Throws<ConfigSaveException>(() => store.Save());
        Assert.Contains("domain: existing.io", fs.ReadAllText(YamlConfigStore.DefaultFileName));
    }

    [Theory]
    [InlineData("\"0\"")]
    [InlineData("\"-3\"")]
    [InlineData("\"3-invalid\"")]
    [InlineData("\"\"")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("true")]
    public void ProjectVersionJsonConverter_ThrowsJsonExceptionOnInvalidTokens(string invalidJsonToken)
    {
        Assert.Throws<System.Text.Json.JsonException>(
            () => KubeMachinery.Serialization.KubeJsonSerializer.Deserialize<ProjectVersion>(invalidJsonToken));
    }

    [Fact]
    public void CubebuilderCoreJsonContext_AutoRegisteredAndRoundTripsConfigAndPluginProtocol()
    {
        // Triggering Cubebuilder.Core automatically registers CubebuilderCoreJsonContext via [ModuleInitializer].
        Assert.True(KubeMachinery.Serialization.KubeJsonSerializer.TryGetTypeInfo(typeof(Gvk), out _));
        Assert.True(KubeMachinery.Serialization.KubeJsonSerializer.TryGetTypeInfo(typeof(Resource), out _));
        Assert.True(KubeMachinery.Serialization.KubeJsonSerializer.TryGetTypeInfo(typeof(ResourceApi), out _));
        Assert.True(KubeMachinery.Serialization.KubeJsonSerializer.TryGetTypeInfo(typeof(ResourceWebhooks), out _));
        Assert.True(KubeMachinery.Serialization.KubeJsonSerializer.TryGetTypeInfo(typeof(ProjectVersion), out _));
        Assert.True(KubeMachinery.Serialization.KubeJsonSerializer.TryGetTypeInfo(typeof(Cubebuilder.Core.Plugin.PluginRequest), out _));
        Assert.True(KubeMachinery.Serialization.KubeJsonSerializer.TryGetTypeInfo(typeof(Cubebuilder.Core.Plugin.PluginResponse), out _));

        // Full ConfigV3 YAML + YamlConfigStore round-trip
        var fs = new InMemoryFileSystem();
        var store = new YamlConfigStore(fs);
        store.New(ProjectVersion.V3);
        store.Config!.Domain = "aot.example.io";
        store.Config.ProjectName = "aot-operator";
        store.Config.Repository = "github.com/example/aot-operator";
        store.Config.SetPluginChain(["csharp.cubebuilder.io/v1", "kustomize.common.kubebuilder.io/v2"]);
        store.Config.SetMultiGroup();
        store.Config.AddResource(new Resource
        {
            Gvk = new Gvk("apps", "aot.example.io", "v1", "Widget"),
            Plural = "widgets",
            Api = new ResourceApi { CrdVersion = "v1", Namespaced = true, Ssa = true },
            Controllers = new ResourceControllers(["widget"]),
            Webhooks = new ResourceWebhooks
            {
                WebhookVersion = "v1",
                Defaulting = true,
                Validation = true,
                Conversion = true,
                Spoke = ["v1alpha1"],
                DefaultingPath = "/mutate-widget",
                ValidationPath = "/validate-widget"
            }
        });
        store.Config.EncodePluginConfig("sample.plugin/v1", new SamplePluginConfig
        {
            ChartPath = "charts/aot",
            Enabled = true,
            Tags = ["aot", "zero-reflection"]
        });
        store.Save();

        var reloadedStore = new YamlConfigStore(fs);
        reloadedStore.Load();
        Assert.Equal("aot.example.io", reloadedStore.Config!.Domain);
        var loadedWidget = reloadedStore.Config.GetResource(new Gvk("apps", "aot.example.io", "v1", "Widget"));
        Assert.True(loadedWidget.Api!.Ssa);
        Assert.Equal("/mutate-widget", loadedWidget.Webhooks!.DefaultingPath);
        Assert.Equal("/validate-widget", loadedWidget.Webhooks.ValidationPath);
        Assert.Equal(["v1alpha1"], loadedWidget.Webhooks.Spoke);

        var decoded = reloadedStore.Config.DecodePluginConfig<SamplePluginConfig>("sample.plugin/v1");
        Assert.Equal("charts/aot", decoded.ChartPath);
        Assert.Equal(["aot", "zero-reflection"], decoded.Tags);
    }

    [Fact]
    public void ProjectVersion_RejectsLeadingZerosAndDistinguishesUnset()
    {
        Assert.False(default(ProjectVersion).IsSet);
        Assert.True(ProjectVersion.V3.IsSet);
        Assert.Throws<FormatException>(() => ProjectVersion.Parse("03"));
        Assert.Throws<FormatException>(() => ProjectVersion.Parse("3-alpha01"));
    }

    [Fact]
    public void ConfigV3_ScalarFieldsAndExplicitPluginNullsRoundTrip()
    {
        var cfg = new ConfigV3();
        cfg.DeserializeYaml("""
            version: 3
            cliVersion: 4.1
            projectName: true
            repo: 42
            resources:
            - group: false
              kind: Test
              version: 3
              module: 7.5
            plugins:
              custom.io/v1:
                nullableOption: null
                enabled: true
              empty.io/v1: null
            """);

        var yaml = cfg.SerializeYaml();
        Assert.Contains("nullableOption: null", yaml);
        var restored = new ConfigV3();
        restored.DeserializeYaml(yaml);
        foreach (var project in new[] { cfg, restored })
        {
            Assert.Equal(ProjectVersion.V3, project.Version);
            Assert.Equal("4.1", project.CliVersion);
            Assert.Equal("true", project.ProjectName);
            Assert.Equal("42", project.Repository);
            var resource = Assert.Single(project.GetResources());
            Assert.Equal("false", resource.Group);
            Assert.Equal("3", resource.Version);
            Assert.Equal("7.5", resource.Package);
            var plugin = project.Plugins["custom.io/v1"]!.AsObject();
            Assert.True(plugin.ContainsKey("nullableOption"));
            Assert.Null(plugin["nullableOption"]);
            Assert.True(plugin["enabled"]!.GetValue<bool>());
            Assert.Null(project.Plugins["empty.io/v1"]);
        }

        Assert.Throws<ConfigUnmarshalException>(() => cfg.DeserializeYaml("version: 3\ncliVersion: [1, 2]"));
    }

    [Fact]
    public void ConfigV3_DecodeRejectsNullAndTryDecodeHandlesInvalidOrUnregisteredTypes()
    {
        var cfg = new ConfigV3();
        cfg.DeserializeYaml("""
            version: 3
            plugins:
              empty: null
              malformed:
                enabled: broken
              valid:
                enabled: true
            """);
        Assert.Throws<ConfigUnmarshalException>(() => cfg.DecodePluginConfig<SamplePluginConfig>("empty"));
        foreach (var key in new[] { "empty", "missing", "malformed" })
        {
            Assert.False(cfg.TryDecodePluginConfig<SamplePluginConfig>(key, out var failed));
            Assert.Null(failed);
        }

        Assert.False(cfg.TryDecodePluginConfig<ConfigTests>("valid", out var unsupported));
        Assert.Null(unsupported);
        Assert.True(cfg.TryDecodePluginConfig<SamplePluginConfig>("valid", out var valid));
        Assert.True(valid!.Enabled);
    }

    [Fact]
    public void ConfigV3_DuplicateAddFailsAndWebhookKeysFollowProjectOrder()
    {
        var cfg = new ConfigV3();
        var resource = new Resource
        {
            Gvk = new Gvk("apps", "example.org", "v1", "Widget"),
            Plural = "gadgets",
            Webhooks = new ResourceWebhooks
            {
                Defaulting = true, Conversion = true, Validation = true, DefaultingPath = "/mutate",
                ValidationPath = "/validate", Spoke = ["v2"], WebhookVersion = "v1"
            }
        };
        cfg.AddResource(resource);
        Assert.Throws<InvalidOperationException>(() => cfg.AddResource(resource.Copy()));
        cfg.UpdateResource(new Resource { Gvk = resource.Gvk.Copy() });
        Assert.Equal("gadgets", Assert.Single(cfg.GetResources()).Plural);
        var yaml = cfg.SerializeYaml();
        var keys = new[] { "conversion:", "defaulting:", "defaultingPath:", "spoke:", "validation:", "validationPath:", "webhookVersion:" };
        var index = -1;
        foreach (var key in keys)
        {
            var next = yaml.IndexOf(key, StringComparison.Ordinal);
            Assert.True(next > index, yaml);
            index = next;
        }
    }

    [Fact]
    public void ConfigV3_And_YamlConfigStore_UpstreamKubebuilderPluginAliasesLookupAndMigrateToCanonicalKeys()
    {
        const string upstreamProjectYaml = """
            domain: testproject.org
            layout:
            - go.kubebuilder.io/v4
            - helm.kubebuilder.io/v2-alpha
            - grafana.kubebuilder.io/v1-alpha
            plugins:
              grafana.kubebuilder.io/v1-alpha: {}
              helm.kubebuilder.io/v2-alpha:
                manifests: dist/install.yaml
                output: dist
              autoupdate.kubebuilder.io/1-alpha: {}
            projectName: upstream-operator
            repo: github.com/example/upstream-operator
            version: "3"
            """;

        var fs = new InMemoryFileSystem();
        fs.WriteAllText(YamlConfigStore.DefaultFileName, upstreamProjectYaml);

        var store = new YamlConfigStore(fs);
        store.Load();
        var cfg = Assert.IsType<ConfigV3>(store.Config);

        // PluginChain alias-aware check succeeds for both upstream and canonical keys
        Assert.True(cfg.HasPluginInChain("helm.cubebuilder.io/v2-alpha"));
        Assert.True(cfg.HasPluginInChain("grafana.cubebuilder.io/v1-alpha"));
        Assert.True(cfg.HasPluginInChain("helm.kubebuilder.io/2-alpha"));
        Assert.False(cfg.HasPluginInChain("deploy-image.csharp.cubebuilder.io/v1-alpha"));

        // Lookups with *.cubebuilder.io canonical keys resolve upstream *.kubebuilder.io (including "1-alpha") entries
        Assert.True(cfg.HasPluginConfig("helm.cubebuilder.io/v2-alpha"));
        Assert.True(cfg.HasPluginConfig("grafana.cubebuilder.io/v1-alpha"));
        Assert.True(cfg.HasPluginConfig("autoupdate.cubebuilder.io/v1-alpha"));
        Assert.False(cfg.HasPluginConfig("deploy-image.csharp.cubebuilder.io/v1-alpha"));

        Assert.True(cfg.TryDecodePluginConfig<HelmWirePluginConfig>("helm.cubebuilder.io/v2-alpha", out var helmCfg));
        Assert.NotNull(helmCfg);
        Assert.Equal("dist/install.yaml", helmCfg!.Manifests);
        Assert.Equal("dist", helmCfg.Output);

        var decodedHelm = cfg.DecodePluginConfig<HelmWirePluginConfig>("helm.cubebuilder.io/v2-alpha");
        Assert.Equal("dist/install.yaml", decodedHelm.Manifests);
        Assert.True(cfg.TryDecodePluginConfig<EmptyPluginConfig>("grafana.cubebuilder.io/v1-alpha", out var grafanaCfg));
        Assert.NotNull(grafanaCfg);

        // Re-encoding with canonical *.cubebuilder.io keys migrates in-place without leaving duplicate *.kubebuilder.io keys
        cfg.EncodePluginConfig("helm.cubebuilder.io/v2-alpha", new HelmWirePluginConfig
        {
            Manifests = "dist/custom.yaml",
            Output = "charts"
        });
        cfg.EncodePluginConfig("grafana.cubebuilder.io/v1-alpha", new EmptyPluginConfig());
        cfg.EncodePluginConfig("autoupdate.cubebuilder.io/v1-alpha", new EmptyPluginConfig());
        store.Save();

        var savedYaml = fs.ReadAllText(YamlConfigStore.DefaultFileName);
        Assert.Contains("helm.cubebuilder.io/v2-alpha:", savedYaml);
        Assert.Contains("grafana.cubebuilder.io/v1-alpha:", savedYaml);
        Assert.Contains("autoupdate.cubebuilder.io/v1-alpha:", savedYaml);
        Assert.DoesNotContain("helm.kubebuilder.io/v2-alpha:", savedYaml);
        Assert.DoesNotContain("grafana.kubebuilder.io/v1-alpha:", savedYaml);
        Assert.DoesNotContain("autoupdate.kubebuilder.io/1-alpha:", savedYaml);

        var reloadedStore = new YamlConfigStore(fs);
        reloadedStore.Load();
        var reloadedCfg = Assert.IsType<ConfigV3>(reloadedStore.Config);
        Assert.Equal(
            ["autoupdate.cubebuilder.io/v1-alpha", "grafana.cubebuilder.io/v1-alpha", "helm.cubebuilder.io/v2-alpha"],
            reloadedCfg.Plugins.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray());

        var reloadedHelm = reloadedCfg.DecodePluginConfig<HelmWirePluginConfig>("helm.cubebuilder.io/v2-alpha");
        Assert.Equal("dist/custom.yaml", reloadedHelm.Manifests);
        Assert.Equal("charts", reloadedHelm.Output);
    }

    [Fact]
    public void ConfigV3_ExactPluginKeysTakePrecedenceAndCopyMissingSkipsMigratedAliases()
    {
        const string dualRegistrationYaml = """
            domain: example.io
            plugins:
              helm.kubebuilder.io/v2-alpha:
                manifests: dist/upstream.yaml
                output: dist-upstream
              helm.cubebuilder.io/v2-alpha:
                manifests: dist/canonical.yaml
                output: dist-canonical
              helm.vendor-a.io/v2-alpha:
                manifests: dist/vendor-a.yaml
                output: dist-a
            version: "3"
            """;

        var cfg = new ConfigV3();
        cfg.DeserializeYaml(dualRegistrationYaml);

        // Exact key match wins for both distinct registrations and custom third-party bundles
        Assert.Equal("dist/upstream.yaml", cfg.DecodePluginConfig<HelmWirePluginConfig>("helm.kubebuilder.io/v2-alpha").Manifests);
        Assert.Equal("dist/canonical.yaml", cfg.DecodePluginConfig<HelmWirePluginConfig>("helm.cubebuilder.io/v2-alpha").Manifests);
        Assert.Equal("dist/vendor-a.yaml", cfg.DecodePluginConfig<HelmWirePluginConfig>("helm.vendor-a.io/v2-alpha").Manifests);

        // Updating an already-present exact key leaves the separately stored distinct entry untouched
        cfg.EncodePluginConfig("helm.cubebuilder.io/v2-alpha", new HelmWirePluginConfig
        {
            Manifests = "dist/canonical-v2.yaml",
            Output = "dist-canonical"
        });
        Assert.Equal("dist/canonical-v2.yaml", cfg.DecodePluginConfig<HelmWirePluginConfig>("helm.cubebuilder.io/v2-alpha").Manifests);
        Assert.Equal("dist/upstream.yaml", cfg.DecodePluginConfig<HelmWirePluginConfig>("helm.kubebuilder.io/v2-alpha").Manifests);

        // CopyMissingPluginConfigsFrom does not re-add an upstream alias when canonical key is already present
        var source = new ConfigV3();
        source.DeserializeYaml("""
            domain: example.io
            plugins:
              grafana.kubebuilder.io/v1-alpha: {}
              custom.thirdparty.io/v1:
                manifests: dist/thirdparty.yaml
                output: out
            version: "3"
            """);

        var regenerated = new ConfigV3();
        regenerated.EncodePluginConfig("grafana.cubebuilder.io/v1-alpha", new EmptyPluginConfig());
        regenerated.CopyMissingPluginConfigsFrom(source);

        Assert.True(regenerated.Plugins.ContainsKey("grafana.cubebuilder.io/v1-alpha"));
        Assert.False(regenerated.Plugins.ContainsKey("grafana.kubebuilder.io/v1-alpha"));
        Assert.True(regenerated.Plugins.ContainsKey("custom.thirdparty.io/v1"));
    }

    [Fact]
    public void ConfigV3_AmbiguousAliasesRejectLookupAndPreserveLegacyKeyOnCopy()
    {
        const string legacy = "deploy-image.go.kubebuilder.io/v1-alpha";
        const string csharp = "deploy-image.csharp.cubebuilder.io/v1-alpha";
        const string generic = "deploy-image.cubebuilder.io/v1-alpha";
        var target = new ConfigV3();
        target.EncodePluginConfig(csharp, new SamplePluginConfig { ChartPath = "csharp" });
        target.EncodePluginConfig(generic, new SamplePluginConfig { ChartPath = "generic" });

        Assert.False(target.HasPluginConfig(legacy));
        Assert.False(target.TryDecodePluginConfig<SamplePluginConfig>(legacy, out var missing));
        Assert.Null(missing);
        Assert.Throws<PluginKeyNotFoundException>(() => target.DecodePluginConfig<SamplePluginConfig>(legacy));

        var source = new ConfigV3();
        source.DeserializeYaml("""
            version: "3"
            plugins:
              deploy-image.go.kubebuilder.io/v1-alpha:
                chartPath: legacy
            """);
        target.CopyMissingPluginConfigsFrom(source);

        Assert.Contains(legacy, target.Plugins.Keys);
        Assert.True(target.HasPluginConfig(legacy));
        Assert.True(target.TryDecodePluginConfig<SamplePluginConfig>(legacy, out var copied));
        Assert.Equal("legacy", copied!.ChartPath);
        Assert.Equal("legacy", target.DecodePluginConfig<SamplePluginConfig>("deploy-image.go.kubebuilder.io/1-alpha").ChartPath);
        Assert.Equal("csharp", target.DecodePluginConfig<SamplePluginConfig>(csharp).ChartPath);
        Assert.Equal("generic", target.DecodePluginConfig<SamplePluginConfig>(generic).ChartPath);
    }

    [Theory]
    [InlineData("v2-alpha", "2-alpha", "bare")]
    [InlineData("2-alpha", "v2-alpha", "prefixed")]
    public void ConfigV3_CopyMissingPluginConfigsFrom_PreservesBothVersionSpellings(
        string regeneratedVersion, string missingVersion, string expectedPath)
    {
        var source = new ConfigV3();
        source.DeserializeYaml("""
            version: "3"
            plugins:
              helm.cubebuilder.io/2-alpha:
                chartPath: bare
              helm.cubebuilder.io/v2-alpha:
                chartPath: prefixed
            """);
        var regeneratedKey = $"helm.cubebuilder.io/{regeneratedVersion}";
        var missingKey = $"helm.cubebuilder.io/{missingVersion}";
        var target = new ConfigV3();
        target.EncodePluginConfig(regeneratedKey, new SamplePluginConfig { ChartPath = "regenerated" });

        target.CopyMissingPluginConfigsFrom(source);

        Assert.Equal(2, target.Plugins.Count);
        Assert.Equal("regenerated", target.DecodePluginConfig<SamplePluginConfig>(regeneratedKey).ChartPath);
        Assert.Equal(expectedPath, target.DecodePluginConfig<SamplePluginConfig>(missingKey).ChartPath);

        target.EncodePluginConfig(missingKey, new SamplePluginConfig { ChartPath = "updated" });
        Assert.Equal("updated", target.DecodePluginConfig<SamplePluginConfig>(missingKey).ChartPath);
        Assert.Equal("regenerated", target.DecodePluginConfig<SamplePluginConfig>(regeneratedKey).ChartPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConfigV3_CopyMissingPluginConfigsFrom_OnlyMigratesUnmodifiedDeserializedSpelling(bool reencoded)
    {
        const string bare = "helm.cubebuilder.io/2-alpha";
        const string canonical = "helm.cubebuilder.io/v2-alpha";
        var source = new ConfigV3();
        source.DeserializeYaml("""
            version: "3"
            plugins:
              helm.cubebuilder.io/2-alpha:
                chartPath: original
            """);
        if (reencoded)
        {
            source.EncodePluginConfig(bare, new SamplePluginConfig { ChartPath = "explicit" });
        }

        var target = new ConfigV3();
        target.EncodePluginConfig(canonical, new SamplePluginConfig { ChartPath = "regenerated" });
        target.CopyMissingPluginConfigsFrom(source);

        Assert.Equal(reencoded ? 2 : 1, target.Plugins.Count);
        Assert.Contains(canonical, target.Plugins.Keys);
        Assert.Equal("regenerated", target.DecodePluginConfig<SamplePluginConfig>(canonical).ChartPath);
        Assert.Equal(reencoded ? "explicit" : "regenerated", target.DecodePluginConfig<SamplePluginConfig>(bare).ChartPath);
    }

    [Fact]
    public void ConfigV3_EncodePluginConfig_PreservesExplicitBareVersionWhenAddingCanonicalKey()
    {
        const string bare = "helm.cubebuilder.io/2-alpha";
        const string canonical = "helm.cubebuilder.io/v2-alpha";
        var config = new ConfigV3();
        config.EncodePluginConfig(bare, new SamplePluginConfig { ChartPath = "bare" });
        config.EncodePluginConfig(canonical, new SamplePluginConfig { ChartPath = "canonical" });

        Assert.Equal("bare", config.DecodePluginConfig<SamplePluginConfig>(bare).ChartPath);
        Assert.Equal("canonical", config.DecodePluginConfig<SamplePluginConfig>(canonical).ChartPath);
    }

    [Fact]
    public void ConfigV3_CopyMissingPluginConfigsFrom_RequiresOneMigratedTargetEntry()
    {
        const string legacy = "helm.kubebuilder.io/v2-alpha";
        const string canonical = "helm.cubebuilder.io/v2-alpha";
        var source = new ConfigV3();
        source.DeserializeYaml("""
            version: "3"
            plugins:
              helm.kubebuilder.io/v2-alpha:
                chartPath: legacy
            """);

        var target = new ConfigV3();
        target.DeserializeYaml("""
            version: "3"
            plugins:
              helm.cubebuilder.io/2-alpha:
                chartPath: bare
              helm.cubebuilder.io/v2-alpha:
                chartPath: canonical
            """);

        // Reads have a deterministic spelling preference, but copying must not discard data.
        Assert.Equal("canonical", target.DecodePluginConfig<SamplePluginConfig>(legacy).ChartPath);
        target.CopyMissingPluginConfigsFrom(source);
        Assert.Equal("legacy", target.DecodePluginConfig<SamplePluginConfig>(legacy).ChartPath);
        Assert.Equal("canonical", target.DecodePluginConfig<SamplePluginConfig>(canonical).ChartPath);
        Assert.Equal("bare", target.DecodePluginConfig<SamplePluginConfig>("helm.cubebuilder.io/2-alpha").ChartPath);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConfigV3_CopyMissingPluginConfigsFrom_RespectsDistinctRegistrationsInEitherChain(bool onSource)
    {
        const string legacy = "helm.kubebuilder.io/v2-alpha";
        const string canonical = "helm.cubebuilder.io/v2-alpha";
        var source = new ConfigV3();
        source.DeserializeYaml("""
            version: "3"
            plugins:
              helm.kubebuilder.io/v2-alpha: {}
            """);
        var target = new ConfigV3();
        target.EncodePluginConfig(canonical, new EmptyPluginConfig());
        (onSource ? source : target).SetPluginChain([legacy, canonical]);

        target.CopyMissingPluginConfigsFrom(source);

        Assert.Contains(legacy, target.Plugins.Keys);
        Assert.Contains(canonical, target.Plugins.Keys);
    }

    [Fact]
    public void ConfigV3_CopyMissingPluginConfigsFrom_PreservesExplicitSourceRegistration()
    {
        const string upstream = "helm.kubebuilder.io/v2-alpha";
        const string canonical = "helm.cubebuilder.io/v2-alpha";
        var source = new ConfigV3();
        source.EncodePluginConfig(upstream, new SamplePluginConfig { ChartPath = "upstream" });
        var target = new ConfigV3();
        target.EncodePluginConfig(canonical, new SamplePluginConfig { ChartPath = "canonical" });

        target.CopyMissingPluginConfigsFrom(source);

        Assert.Contains(upstream, target.Plugins.Keys);
        Assert.Equal("upstream", target.DecodePluginConfig<SamplePluginConfig>(upstream).ChartPath);
        Assert.Equal("canonical", target.DecodePluginConfig<SamplePluginConfig>(canonical).ChartPath);
    }

    [Fact]
    public void ConfigV3_CaseA_CopyMissingPluginConfigsFrom_PreservesDistinctDualDomainRegistrationsLosslessly()
    {
        const string dualPluginYaml = """
            domain: example.io
            layout:
            - csharp.cubebuilder.io/v1
            - helm.kubebuilder.io/v2-alpha
            - helm.cubebuilder.io/v2-alpha
            plugins:
              helm.kubebuilder.io/v2-alpha:
                manifests: dist/upstream.yaml
                output: dist-upstream
              helm.cubebuilder.io/v2-alpha:
                manifests: dist/canonical.yaml
                output: dist-canonical
            projectName: dual-operator
            version: "3"
            """;

        var source = new ConfigV3();
        source.DeserializeYaml(dualPluginYaml);

        // Copying into an empty ConfigV3 must copy 100% of explicit registrations losslessly
        var copiedEmpty = new ConfigV3
        {
            Domain = source.Domain,
            ProjectName = source.ProjectName
        };
        copiedEmpty.SetPluginChain(source.PluginChain);
        copiedEmpty.CopyMissingPluginConfigsFrom(source);

        Assert.Equal(2, copiedEmpty.Plugins.Count);
        Assert.True(copiedEmpty.Plugins.ContainsKey("helm.kubebuilder.io/v2-alpha"));
        Assert.True(copiedEmpty.Plugins.ContainsKey("helm.cubebuilder.io/v2-alpha"));
        Assert.Equal("dist/upstream.yaml", copiedEmpty.DecodePluginConfig<HelmWirePluginConfig>("helm.kubebuilder.io/v2-alpha").Manifests);
        Assert.Equal("dist/canonical.yaml", copiedEmpty.DecodePluginConfig<HelmWirePluginConfig>("helm.cubebuilder.io/v2-alpha").Manifests);

        // Round-tripping through YAML preserves both distinct entries
        var roundTripped = new ConfigV3();
        roundTripped.DeserializeYaml(copiedEmpty.SerializeYaml());
        Assert.Equal(2, roundTripped.Plugins.Count);
        Assert.Equal("dist/upstream.yaml", roundTripped.DecodePluginConfig<HelmWirePluginConfig>("helm.kubebuilder.io/v2-alpha").Manifests);
        Assert.Equal("dist/canonical.yaml", roundTripped.DecodePluginConfig<HelmWirePluginConfig>("helm.cubebuilder.io/v2-alpha").Manifests);

        // Copying into a ConfigV3 that already contains an unrelated plugin also preserves both entries
        var withUnrelated = new ConfigV3();
        withUnrelated.SetPluginChain(source.PluginChain);
        withUnrelated.EncodePluginConfig("custom.other.io/v1", new EmptyPluginConfig());
        withUnrelated.CopyMissingPluginConfigsFrom(source);

        Assert.Equal(3, withUnrelated.Plugins.Count);
        Assert.Equal("dist/upstream.yaml", withUnrelated.DecodePluginConfig<HelmWirePluginConfig>("helm.kubebuilder.io/v2-alpha").Manifests);
        Assert.Equal("dist/canonical.yaml", withUnrelated.DecodePluginConfig<HelmWirePluginConfig>("helm.cubebuilder.io/v2-alpha").Manifests);

        // Copying into a regenerated ConfigV3 that already re-encoded canonical helm.cubebuilder.io/v2-alpha
        // still preserves the distinct helm.kubebuilder.io/v2-alpha registration from source
        var regenerated = new ConfigV3();
        regenerated.SetPluginChain(source.PluginChain);
        regenerated.EncodePluginConfig("helm.cubebuilder.io/v2-alpha", new HelmWirePluginConfig
        {
            Manifests = "dist/canonical-regenerated.yaml",
            Output = "dist-canonical-regen"
        });
        regenerated.CopyMissingPluginConfigsFrom(source);

        Assert.Equal(2, regenerated.Plugins.Count);
        Assert.Equal("dist/upstream.yaml", regenerated.DecodePluginConfig<HelmWirePluginConfig>("helm.kubebuilder.io/v2-alpha").Manifests);
        Assert.Equal("dist/canonical-regenerated.yaml", regenerated.DecodePluginConfig<HelmWirePluginConfig>("helm.cubebuilder.io/v2-alpha").Manifests);
    }

    [Fact]
    public void ConfigV3_CaseB_SequentialProgrammaticEncodePluginConfig_PreservesBothDomains()
    {
        // Forward order: kubebuilder.io then cubebuilder.io
        var cfg = new ConfigV3();
        cfg.EncodePluginConfig("helm.kubebuilder.io/v2-alpha", new HelmWirePluginConfig
        {
            Manifests = "dist/upstream.yaml",
            Output = "out-upstream"
        });
        cfg.EncodePluginConfig("helm.cubebuilder.io/v2-alpha", new HelmWirePluginConfig
        {
            Manifests = "dist/canonical.yaml",
            Output = "out-canonical"
        });

        Assert.Equal(2, cfg.Plugins.Count);
        Assert.True(cfg.Plugins.ContainsKey("helm.kubebuilder.io/v2-alpha"));
        Assert.True(cfg.Plugins.ContainsKey("helm.cubebuilder.io/v2-alpha"));
        Assert.Equal("dist/upstream.yaml", cfg.DecodePluginConfig<HelmWirePluginConfig>("helm.kubebuilder.io/v2-alpha").Manifests);
        Assert.Equal("dist/canonical.yaml", cfg.DecodePluginConfig<HelmWirePluginConfig>("helm.cubebuilder.io/v2-alpha").Manifests);

        // Reverse order: cubebuilder.io then kubebuilder.io
        var reverseCfg = new ConfigV3();
        reverseCfg.EncodePluginConfig("helm.cubebuilder.io/v2-alpha", new HelmWirePluginConfig
        {
            Manifests = "dist/canonical.yaml",
            Output = "out-canonical"
        });
        reverseCfg.EncodePluginConfig("helm.kubebuilder.io/v2-alpha", new HelmWirePluginConfig
        {
            Manifests = "dist/upstream.yaml",
            Output = "out-upstream"
        });

        Assert.Equal(2, reverseCfg.Plugins.Count);
        Assert.Equal("dist/upstream.yaml", reverseCfg.DecodePluginConfig<HelmWirePluginConfig>("helm.kubebuilder.io/v2-alpha").Manifests);
        Assert.Equal("dist/canonical.yaml", reverseCfg.DecodePluginConfig<HelmWirePluginConfig>("helm.cubebuilder.io/v2-alpha").Manifests);

        // Deserialized dual-domain layout where only kubebuilder.io had initial config:
        // encoding cubebuilder.io preserves kubebuilder.io because PluginChain lists both as distinct plugins
        var dualLayoutCfg = new ConfigV3();
        dualLayoutCfg.DeserializeYaml("""
            domain: example.io
            layout:
            - helm.kubebuilder.io/v2-alpha
            - helm.cubebuilder.io/v2-alpha
            plugins:
              helm.kubebuilder.io/v2-alpha:
                manifests: dist/upstream-layout.yaml
                output: out-upstream
            version: "3"
            """);
        Assert.False(dualLayoutCfg.HasPluginConfig("helm.cubebuilder.io/v2-alpha"));
        dualLayoutCfg.EncodePluginConfig("helm.cubebuilder.io/v2-alpha", new HelmWirePluginConfig
        {
            Manifests = "dist/canonical-layout.yaml",
            Output = "out-canonical"
        });
        Assert.Equal(2, dualLayoutCfg.Plugins.Count);
        Assert.Equal("dist/upstream-layout.yaml", dualLayoutCfg.DecodePluginConfig<HelmWirePluginConfig>("helm.kubebuilder.io/v2-alpha").Manifests);
        Assert.Equal("dist/canonical-layout.yaml", dualLayoutCfg.DecodePluginConfig<HelmWirePluginConfig>("helm.cubebuilder.io/v2-alpha").Manifests);
    }

    [Fact]
    public void ConfigV3_CaseC_BareVersionEncodingUpdatesOnlySameDomainAndPreservesCrossDomainEntry()
    {
        // Both registrations loaded from YAML
        var cfg = new ConfigV3();
        cfg.DeserializeYaml("""
            domain: example.io
            layout:
            - helm.kubebuilder.io/v2-alpha
            - helm.cubebuilder.io/v2-alpha
            plugins:
              helm.kubebuilder.io/v2-alpha:
                manifests: dist/upstream-v1.yaml
                output: out-upstream
              helm.cubebuilder.io/v2-alpha:
                manifests: dist/canonical-v1.yaml
                output: out-canonical
            version: "3"
            """);

        // Encoding bare "/2-alpha" on cubebuilder.io updates ONLY helm.cubebuilder.io/v2-alpha
        cfg.EncodePluginConfig("helm.cubebuilder.io/2-alpha", new HelmWirePluginConfig
        {
            Manifests = "dist/canonical-v3.yaml",
            Output = "out-canonical-v3"
        });

        Assert.Equal(2, cfg.Plugins.Count);
        Assert.True(cfg.Plugins.ContainsKey("helm.kubebuilder.io/v2-alpha"));
        Assert.True(cfg.Plugins.ContainsKey("helm.cubebuilder.io/v2-alpha"));
        Assert.False(cfg.Plugins.ContainsKey("helm.cubebuilder.io/2-alpha"));

        Assert.Equal("dist/upstream-v1.yaml", cfg.DecodePluginConfig<HelmWirePluginConfig>("helm.kubebuilder.io/v2-alpha").Manifests);
        Assert.Equal("dist/upstream-v1.yaml", cfg.DecodePluginConfig<HelmWirePluginConfig>("helm.kubebuilder.io/2-alpha").Manifests);
        Assert.Equal("dist/canonical-v3.yaml", cfg.DecodePluginConfig<HelmWirePluginConfig>("helm.cubebuilder.io/v2-alpha").Manifests);
        Assert.Equal("dist/canonical-v3.yaml", cfg.DecodePluginConfig<HelmWirePluginConfig>("helm.cubebuilder.io/2-alpha").Manifests);

        // Encoding canonical "/v2-alpha" when YAML stored bare "/2-alpha" alongside cross-domain entry
        // canonicalizes only the same-name entry without touching helm.kubebuilder.io
        var bareStoredCfg = new ConfigV3();
        bareStoredCfg.DeserializeYaml("""
            domain: example.io
            plugins:
              helm.kubebuilder.io/v2-alpha:
                manifests: dist/upstream-keep.yaml
                output: out-upstream
              helm.cubebuilder.io/2-alpha:
                manifests: dist/canonical-bare.yaml
                output: out-bare
            version: "3"
            """);

        Assert.Equal("dist/canonical-bare.yaml", bareStoredCfg.DecodePluginConfig<HelmWirePluginConfig>("helm.cubebuilder.io/v2-alpha").Manifests);
        Assert.Equal("dist/upstream-keep.yaml", bareStoredCfg.DecodePluginConfig<HelmWirePluginConfig>("helm.kubebuilder.io/v2-alpha").Manifests);

        bareStoredCfg.EncodePluginConfig("helm.cubebuilder.io/v2-alpha", new HelmWirePluginConfig
        {
            Manifests = "dist/canonical-upgraded.yaml",
            Output = "out-upgraded"
        });

        Assert.Equal(2, bareStoredCfg.Plugins.Count);
        Assert.True(bareStoredCfg.Plugins.ContainsKey("helm.kubebuilder.io/v2-alpha"));
        Assert.True(bareStoredCfg.Plugins.ContainsKey("helm.cubebuilder.io/v2-alpha"));
        Assert.False(bareStoredCfg.Plugins.ContainsKey("helm.cubebuilder.io/2-alpha"));
        Assert.Equal("dist/upstream-keep.yaml", bareStoredCfg.DecodePluginConfig<HelmWirePluginConfig>("helm.kubebuilder.io/v2-alpha").Manifests);
        Assert.Equal("dist/canonical-upgraded.yaml", bareStoredCfg.DecodePluginConfig<HelmWirePluginConfig>("helm.cubebuilder.io/v2-alpha").Manifests);

        // Programmatically stored dual entries + bare "/2-alpha" update on either domain preserves the other domain intact
        var progCfg = new ConfigV3();
        progCfg.EncodePluginConfig("helm.kubebuilder.io/v2-alpha", new HelmWirePluginConfig { Manifests = "u1.yaml", Output = "u1" });
        progCfg.EncodePluginConfig("helm.cubebuilder.io/v2-alpha", new HelmWirePluginConfig { Manifests = "c1.yaml", Output = "c1" });
        progCfg.EncodePluginConfig("helm.cubebuilder.io/2-alpha", new HelmWirePluginConfig { Manifests = "c2.yaml", Output = "c2" });
        Assert.Equal(2, progCfg.Plugins.Count);
        Assert.Equal("u1.yaml", progCfg.DecodePluginConfig<HelmWirePluginConfig>("helm.kubebuilder.io/v2-alpha").Manifests);
        Assert.Equal("c2.yaml", progCfg.DecodePluginConfig<HelmWirePluginConfig>("helm.cubebuilder.io/v2-alpha").Manifests);

        progCfg.EncodePluginConfig("helm.kubebuilder.io/2-alpha", new HelmWirePluginConfig { Manifests = "u2.yaml", Output = "u2" });
        Assert.Equal(2, progCfg.Plugins.Count);
        Assert.Equal("u2.yaml", progCfg.DecodePluginConfig<HelmWirePluginConfig>("helm.kubebuilder.io/v2-alpha").Manifests);
        Assert.Equal("c2.yaml", progCfg.DecodePluginConfig<HelmWirePluginConfig>("helm.cubebuilder.io/v2-alpha").Manifests);
    }

    [Fact]
    public void ConfigV3_SingleUpstreamYamlAlias_DecodesAndMigratesCleanlyWithoutDuplicateKeys()
    {
        var cfg = new ConfigV3();
        cfg.DeserializeYaml("""
            domain: example.io
            layout:
            - go.kubebuilder.io/v4
            - helm.kubebuilder.io/v2-alpha
            plugins:
              helm.kubebuilder.io/v2-alpha:
                manifests: dist/install.yaml
                output: dist
            projectName: single-alias-operator
            version: "3"
            """);

        var decoded = cfg.DecodePluginConfig<HelmWirePluginConfig>("helm.cubebuilder.io/v2-alpha");
        Assert.Equal("dist/install.yaml", decoded.Manifests);
        Assert.Equal("dist", decoded.Output);

        cfg.EncodePluginConfig("helm.cubebuilder.io/v2-alpha", new HelmWirePluginConfig
        {
            Manifests = "dist/updated.yaml",
            Output = "charts"
        });

        Assert.Single(cfg.Plugins);
        Assert.True(cfg.Plugins.ContainsKey("helm.cubebuilder.io/v2-alpha"));
        Assert.False(cfg.Plugins.ContainsKey("helm.kubebuilder.io/v2-alpha"));
        Assert.Equal("dist/updated.yaml", cfg.DecodePluginConfig<HelmWirePluginConfig>("helm.cubebuilder.io/v2-alpha").Manifests);
    }
}
