using Cubebuilder.Core.Machinery;
using Cubebuilder.Plugins.Optional.Grafana.V1Alpha.Templates;
using KubeMachinery.FileSystem;
using KubeMachinery.Serialization;

namespace Cubebuilder.Plugins.Optional.Grafana.V1Alpha.Scaffolds;

internal sealed class GrafanaScaffolder
{
    public void Scaffold(IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);

        var builders = new List<IBuilder>
        {
            new RuntimeMetricsDashboardTemplate(),
            new ResourcesMetricsDashboardTemplate(),
            new CustomMetricsConfigTemplate()
        };

        var customItems = LoadCustomMetrics(fileSystem, CustomMetricsConfigTemplate.DefaultConfigPath);
        if (customItems.Count > 0)
        {
            builders.Add(new CustomMetricsDashboardTemplate { Items = customItems });
        }

        var engine = new ScaffoldEngine(fileSystem);
        engine.Execute(builders);
    }

    private static List<CustomMetricItem> LoadCustomMetrics(IFileSystem fileSystem, string configPath)
    {
        if (!fileSystem.FileExists(configPath))
        {
            return [];
        }

        var yaml = fileSystem.ReadAllText(configPath);
        if (string.IsNullOrWhiteSpace(yaml))
        {
            return [];
        }

        var cfg = KubeYamlSerializer.Deserialize<CustomMetricsConfig>(yaml);
        return CustomMetricsValidator.ValidateAndNormalize(cfg?.CustomMetrics);
    }
}
