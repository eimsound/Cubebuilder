using Cubebuilder.Core.Machinery;
using Cubebuilder.Core.Model;
using Cubebuilder.Plugins.Common.Kustomize.V2.Scaffolds.Templates;
using Cubebuilder.Plugins.CSharp.DeployImage.V1Alpha1;
using Cubebuilder.Plugins.CSharp.DeployImage.V1Alpha1.Scaffolds;
using Cubebuilder.Plugins.CSharp.V1.Scaffolds;
using Cubebuilder.Plugins.Optional.AutoUpdate.V1Alpha;
using Cubebuilder.Plugins.Optional.AutoUpdate.V1Alpha.Templates;
using Cubebuilder.Plugins.Optional.Grafana.V1Alpha;
using Cubebuilder.Plugins.Optional.Grafana.V1Alpha.Templates;
using Cubebuilder.Plugins.Optional.Helm.V2Alpha;
using Cubebuilder.Plugins.Optional.Helm.V2Alpha.Templates;
using Cubebuilder.Plugins.Serialization;
using KubeMachinery.Serialization;
using Xunit;

namespace Cubebuilder.Plugins.Tests;

public sealed class AotCompatibilityTests
{
    [Fact]
    public void PluginsJsonContext_RegistersAllPluginConfigAndDtoTypes()
    {
        var context = CubebuilderPluginsJsonContext.Default;

        Assert.NotNull(context.GetTypeInfo(typeof(CSharp.CSharpProjectSettings)));
        Assert.NotNull(context.GetTypeInfo(typeof(DeployImagePluginConfig)));
        Assert.NotNull(context.GetTypeInfo(typeof(DeployImageResourceConfig)));
        Assert.NotNull(context.GetTypeInfo(typeof(List<DeployImageResourceConfig>)));
        Assert.NotNull(context.GetTypeInfo(typeof(DeployImageResourceOptions)));
        Assert.NotNull(context.GetTypeInfo(typeof(HelmPluginConfig)));
        Assert.NotNull(context.GetTypeInfo(typeof(GrafanaPluginConfig)));
        Assert.NotNull(context.GetTypeInfo(typeof(AutoUpdatePluginConfig)));
        Assert.NotNull(context.GetTypeInfo(typeof(CustomMetricsConfig)));
        Assert.NotNull(context.GetTypeInfo(typeof(CustomMetricItem)));
        Assert.NotNull(context.GetTypeInfo(typeof(List<CustomMetricItem>)));
    }

    [Fact]
    public void PluginConfigs_RoundTripThroughKubeJsonAndKubeYamlSerializers()
    {
        var deployCfg = new DeployImagePluginConfig
        {
            Resources =
            [
                new DeployImageResourceConfig
                {
                    Group = "cache",
                    Domain = "example.org",
                    Version = "v1alpha1",
                    Kind = "Memcached",
                    Options = new DeployImageResourceOptions
                    {
                        Image = "memcached:1.6.15-alpine",
                        ContainerPort = "11211",
                        RunAsUser = "1001"
                    }
                }
            ]
        };

        var deployYaml = KubeYamlSerializer.Serialize(deployCfg);
        var deployRoundTrip = KubeYamlSerializer.Deserialize<DeployImagePluginConfig>(deployYaml);
        Assert.NotNull(deployRoundTrip);
        Assert.Equal("memcached:1.6.15-alpine", Assert.Single(deployRoundTrip.Resources).Options.Image);

        var helmCfg = new HelmPluginConfig { ManifestsFile = "dist/install.yaml", OutputDir = "dist" };
        var helmRoundTrip = KubeJsonSerializer.Deserialize<HelmPluginConfig>(KubeJsonSerializer.Serialize(helmCfg));
        Assert.NotNull(helmRoundTrip);
        Assert.Equal("dist/install.yaml", helmRoundTrip.ManifestsFile);
        Assert.Equal("dist", helmRoundTrip.OutputDir);

        var autoUpdateCfg = new AutoUpdatePluginConfig { UseGhModels = true };
        var autoUpdateRoundTrip = KubeJsonSerializer.Deserialize<AutoUpdatePluginConfig>(KubeJsonSerializer.Serialize(autoUpdateCfg));
        Assert.NotNull(autoUpdateRoundTrip);
        Assert.True(autoUpdateRoundTrip.UseGhModels);

        var grafanaCfg = new GrafanaPluginConfig();
        Assert.NotNull(KubeJsonSerializer.Deserialize<GrafanaPluginConfig>(KubeJsonSerializer.Serialize(grafanaCfg)));

        var metricsCfg = KubeYamlSerializer.Deserialize<CustomMetricsConfig>(
            "customMetrics:\n  - metric: demo_requests_total\n    type: counter\n");
        Assert.NotNull(metricsCfg);
        var metric = Assert.Single(metricsCfg.CustomMetrics);
        Assert.Equal("demo_requests_total", metric.Metric);
        Assert.Equal("counter", metric.Type);
    }

    [Fact]
    public void AllPluginTemplates_PopulateTemplateVariablesWithoutReflection()
    {
        var resource = new Resource
        {
            Gvk = new Gvk("cache", "example.org", "v1", "Memcached"),
            Plural = "memcacheds",
            Api = new ResourceApi { CrdVersion = "v1", Namespaced = true },
            Webhooks = new ResourceWebhooks { WebhookVersion = "v1", Defaulting = true, Validation = true, Conversion = true }
        };

        TemplateBase[] templates =
        [
            new CsprojTemplate { ProjectName = "demo-op", Domain = "example.org" },
            new TestCsprojTemplate { ProjectName = "demo-op" },
            new SlnxTemplate { ProjectName = "demo-op" },
            new ProgramTemplate { ProjectName = "demo-op", Domain = "example.org" },
            new MakefileTemplate { ProjectName = "demo-op" },
            new DockerfileTemplate { ProjectName = "demo-op" },
            new EnvTestSuiteTemplate { ProjectName = "demo-op" },
            new E2eTestTemplate { ProjectName = "demo-op" },
            new TestWorkflowTemplate(),
            new LintWorkflowTemplate(),
            new TestE2eWorkflowTemplate(),
            new ReadmeTemplate { ProjectName = "demo-op" },
            new GroupVersionInfoTemplate { ProjectName = "demo-op", Resource = resource },
            new ApiTypesTemplate { ProjectName = "demo-op", Resource = resource },
            new ControllerTemplate { ProjectName = "demo-op", Resource = resource },
            new ControllerTestTemplate { ProjectName = "demo-op", Resource = resource },
            new WebhookTemplate { ProjectName = "demo-op", Resource = resource },
            new WebhookTestTemplate { ProjectName = "demo-op", Resource = resource },
            new ConversionHubTemplate { ProjectName = "demo-op", Resource = resource },
            new ConversionSpokeTemplate { ProjectName = "demo-op", Resource = resource, Spoke = new Resource { Gvk = new Gvk("cache", "example.org", "v2", "Memcached") } },
            new ConversionTestTemplate { ProjectName = "demo-op", Resource = resource, Spoke = new Resource { Gvk = new Gvk("cache", "example.org", "v2", "Memcached") } },
            new DeployImageApiTemplate { ProjectName = "demo-op", Resource = resource },
            new DeployImageControllerTemplate { ProjectName = "demo-op", Resource = resource, Image = "busybox:1.36" },
            new DeployImageControllerTestTemplate { ProjectName = "demo-op", Resource = resource, Image = "busybox:1.36" },
            new ManagerConfigTemplate { ProjectName = "demo-op", Image = "controller:latest" },
            new WebhookHaComponentTemplate(),
            new WebhookHaPatchTemplate(),
            new WebhookHaBudgetTemplate(),
            new EnableWebhookPatchTemplate { ProjectName = "demo-op", Resource = resource },
            new CrdSampleTemplate { ProjectName = "demo-op", Resource = resource },
            new CrdAdminRoleTemplate { ProjectName = "demo-op", Resource = resource },
            new WebhookKustomizationTemplate { ProjectName = "demo-op", Resource = resource },
            new AutoUpdateWorkflowTemplate { UseGhModels = true },
            new CustomMetricsDashboardTemplate { Items = [new CustomMetricItem { Metric = "m", Type = "counter", Expr = "m", Unit = "none" }] },
            new ChartYamlTemplate { ProjectName = "demo-op", ChartName = "demo-op", AppVersion = "1.0.0" },
            new HelpersTplTemplate { ProjectName = "demo-op", ChartName = "demo-op" },
            new ValuesYamlTemplate { ProjectName = "demo-op" },
            new HelmResourceFileTemplate { RenderedManifest = "kind: ConfigMap\n" }
        ];

        foreach (var template in templates)
        {
            var fs = new KubeMachinery.FileSystem.InMemoryFileSystem();
            var config = new Cubebuilder.Core.Config.ConfigV3 { ProjectName = "demo-op", Domain = "example.org" };
            if (template is HelmResourceFileTemplate) template.Path = "resource.yaml";
            new ScaffoldEngine(fs, config, resource: resource).Execute(template);
            Assert.True(fs.FileExists(template.Path), template.GetType().Name);
            var vars = new Dictionary<string, object?>(StringComparer.Ordinal);
            template.PopulateTemplateVariables(vars);
            Assert.True(vars.ContainsKey("ProjectName"), $"{template.GetType().Name} must call base.PopulateTemplateVariables.");

            // Verify no raw custom plugin DTOs are exposed directly to Scriban
            foreach (var (_, value) in vars)
            {
                Assert.IsNotType<CustomMetricItem>(value);
                Assert.IsNotType<ManifestAnalysisResult>(value);
            }
        }
    }
}
