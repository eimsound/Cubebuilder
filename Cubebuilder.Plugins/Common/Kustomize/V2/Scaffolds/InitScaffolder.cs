using Cubebuilder.Core.Config;
using Cubebuilder.Core.Machinery;
using Cubebuilder.Plugins.Common.Kustomize.V2.Scaffolds.Templates;
using KubeMachinery.FileSystem;

namespace Cubebuilder.Plugins.Common.Kustomize.V2.Scaffolds;

internal sealed class InitScaffolder(IConfig config)
{
    private const string DefaultImageName = "controller:latest";

    private readonly IConfig _config = config ?? throw new ArgumentNullException(nameof(config));

    public void Scaffold(IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);

        var engine = new ScaffoldEngine(fileSystem, _config);
        var builders = new List<IBuilder>
        {
            new RbacKustomizationTemplate(),
            new MetricsServiceTemplate(),
            new MetricsAuthRoleTemplate(),
            new MetricsAuthRoleBindingTemplate(),
            new MetricsReaderRoleTemplate(),
            new LeaderElectionRoleTemplate(),
            new LeaderElectionRoleBindingTemplate(),
            new ServiceAccountTemplate(),
            new ManagerKustomizationTemplate(),
            new ManagerMetricsPatchTemplate(),
            new CertManagerMetricsPatchTemplate(),
            new ManagerConfigTemplate { Image = DefaultImageName },
            new DefaultKustomizationTemplate(),
            new WebhookHaComponentTemplate(),
            new WebhookHaPatchTemplate(),
            new WebhookHaBudgetTemplate(),
            new NetworkPolicyKustomizationTemplate(),
            new AllowMetricsTrafficTemplate(),
            new AllowWebhookTrafficTemplate(),
            new PrometheusKustomizationTemplate(),
            new PrometheusMonitorTemplate(),
            new PrometheusMonitorTlsPatchTemplate(),
            new CertManagerKustomizationTemplate(),
            new CertManagerIssuerTemplate(),
            new CertManagerMetricsCertificateTemplate(),
            new CertManagerWebhookCertificateTemplate(),
            new CertManagerKustomizeConfigTemplate()
        };

        if (_config.IsNamespaced())
        {
            builders.Add(new NamespacedRoleBindingTemplate());
            builders.Add(new NamespacedRoleTemplate());
        }
        else
        {
            builders.Add(new ClusterRoleBindingTemplate());
            builders.Add(new ClusterRoleTemplate());
        }

        engine.Execute(builders);
    }
}
