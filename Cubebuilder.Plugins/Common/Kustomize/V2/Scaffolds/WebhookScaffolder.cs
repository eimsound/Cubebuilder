using Cubebuilder.Core.Config;
using Cubebuilder.Core.Machinery;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;
using Cubebuilder.Plugins.Common.Kustomize.V2.Scaffolds.Templates;
using KubeMachinery.FileSystem;

namespace Cubebuilder.Plugins.Common.Kustomize.V2.Scaffolds;

internal sealed class WebhookScaffolder(IConfig config, Resource resource, bool force)
{
    private const string DefaultKustomizationPath = "config/default/kustomization.yaml";
    private const string CrdKustomizationPath = "config/crd/kustomization.yaml";
    private const string WebhookKustomizationPath = "config/webhook/kustomization.yaml";
    private const string NetworkPolicyKustomizationPath = "config/network-policy/kustomization.yaml";

    private readonly IConfig _config = config ?? throw new ArgumentNullException(nameof(config));
    private readonly Resource _resource = resource ?? throw new ArgumentNullException(nameof(resource));
    private readonly bool _force = force;

    public void Scaffold(IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);

        _config.UpdateResource(_resource);

        var hasAdmissionWebhooks = _resource.HasDefaultingWebhook()
                                   || _resource.HasValidationWebhook()
                                   || _config.GetResources().Any(r => r.HasDefaultingWebhook() || r.HasValidationWebhook());

        var webhookKustomization = new WebhookKustomizationTemplate
        {
            Force = _force,
            IncludeManifests = hasAdmissionWebhooks
        };

        var engine = new ScaffoldEngine(fileSystem, _config, resource: _resource);
        var builders = new List<IBuilder>
        {
            new ManagerWebhookPatchTemplate { Force = _force },
            webhookKustomization,
            new WebhookServiceTemplate(),
            new CertManagerWebhookCertificateTemplate(),
            new CertManagerIssuerTemplate(),
            new CertManagerMetricsCertificateTemplate(),
            new CertManagerKustomizationTemplate(),
            new CertManagerKustomizeConfigTemplate(),
            new AllowWebhookTrafficTemplate()
        };

        if (_resource.HasConversionWebhook())
        {
            builders.Add(new EnableWebhookPatchTemplate());
        }

        if (!_resource.External && !_resource.Core)
        {
            builders.Add(new CrdKustomizationTemplate());
        }

        engine.Execute(builders);

        if (hasAdmissionWebhooks && fileSystem.FileExists(WebhookKustomizationPath))
        {
            var version = _resource.Webhooks?.WebhookVersion;
            var manifestsFileName = string.IsNullOrEmpty(version) || string.Equals(version, "v1", StringComparison.Ordinal)
                ? "manifests.yaml"
                : $"manifests.{version}.yaml";
            PluginUtil.InsertCodeIfNotExist(
                fileSystem,
                WebhookKustomizationPath,
                "resources:",
                $"\n- {manifestsFileName}");
        }

        if (fileSystem.FileExists(NetworkPolicyKustomizationPath))
        {
            PluginUtil.InsertCodeIfNotExist(
                fileSystem,
                NetworkPolicyKustomizationPath,
                "resources:",
                "\n- allow-webhook-traffic.yaml");
        }

        UpdateDefaults(fileSystem);
    }

    internal void UpdateDefaults(IFileSystem fileSystem)
    {
        if (_resource.HasConversionWebhook())
        {
            var defaults = fileSystem.FileExists(DefaultKustomizationPath)
                ? fileSystem.ReadAllText(DefaultKustomizationPath) : string.Empty;
            new ScaffoldEngine(fileSystem, _config, resource: _resource).Execute(new KustomizationCaConversionUpdater(defaults));
        }

        EnableWebhookDefaults(fileSystem);

        if (_resource.HasValidationWebhook())
        {
            UncommentValidationWebhooks(fileSystem);
        }

        if (_resource.HasDefaultingWebhook())
        {
            UncommentDefaultWebhooks(fileSystem);
        }

        if (_resource.HasConversionWebhook())
        {
            UncommentConversionWebhooks(fileSystem, _resource);
        }
    }

    private static void EnableWebhookDefaults(IFileSystem fs)
    {
        TryUncomment(fs, DefaultKustomizationPath, "#- ../webhook", "#");
        TryUncomment(fs, DefaultKustomizationPath, "#patches:", "#");
        TryUncomment(fs, DefaultKustomizationPath,
            """
            #- path: manager_webhook_patch.yaml
            #  target:
            #    kind: Deployment
            """, "#");
        TryUncomment(fs, DefaultKustomizationPath, "#- ../certmanager", "#");
        TryUncomment(fs, DefaultKustomizationPath, "#replacements:", "#");
        TryUncomment(fs, DefaultKustomizationPath,
            """
            # - source: # Uncomment the following block if you have any webhook
            #     kind: Service
            #     version: v1
            #     name: webhook-service
            #     fieldPath: .metadata.name # Name of the service
            #   targets:
            #     - select:
            #         kind: Certificate
            #         group: cert-manager.io
            #         version: v1
            #         name: serving-cert
            #       fieldPaths:
            #         - .spec.dnsNames.0
            #         - .spec.dnsNames.1
            #       options:
            #         delimiter: '.'
            #         index: 0
            #         create: true
            # - source:
            #     kind: Service
            #     version: v1
            #     name: webhook-service
            #     fieldPath: .metadata.namespace # Namespace of the service
            #   targets:
            #     - select:
            #         kind: Certificate
            #         group: cert-manager.io
            #         version: v1
            #         name: serving-cert
            #       fieldPaths:
            #         - .spec.dnsNames.0
            #         - .spec.dnsNames.1
            #       options:
            #         delimiter: '.'
            #         index: 1
            #         create: true
            """, "#");
    }

    private static void UncommentValidationWebhooks(IFileSystem fs)
    {
        TryUncomment(fs, DefaultKustomizationPath,
            """
            # - source: # Uncomment the following block if you have a ValidatingWebhook (--programmatic-validation)
            #     kind: Certificate
            #     group: cert-manager.io
            #     version: v1
            #     name: serving-cert # This name should match the one in certificate.yaml
            #     fieldPath: .metadata.namespace # Namespace of the certificate CR
            #   targets:
            #     - select:
            #         kind: ValidatingWebhookConfiguration
            #       fieldPaths:
            #         - .metadata.annotations.[cert-manager.io/inject-ca-from]
            #       options:
            #         delimiter: '/'
            #         index: 0
            #         create: true
            # - source:
            #     kind: Certificate
            #     group: cert-manager.io
            #     version: v1
            #     name: serving-cert
            #     fieldPath: .metadata.name
            #   targets:
            #     - select:
            #         kind: ValidatingWebhookConfiguration
            #       fieldPaths:
            #         - .metadata.annotations.[cert-manager.io/inject-ca-from]
            #       options:
            #         delimiter: '/'
            #         index: 1
            #         create: true
            """, "#");
    }

    private static void UncommentDefaultWebhooks(IFileSystem fs)
    {
        TryUncomment(fs, DefaultKustomizationPath,
            """
            # - source: # Uncomment the following block if you have a DefaultingWebhook (--defaulting )
            #     kind: Certificate
            #     group: cert-manager.io
            #     version: v1
            #     name: serving-cert
            #     fieldPath: .metadata.namespace # Namespace of the certificate CR
            #   targets:
            #     - select:
            #         kind: MutatingWebhookConfiguration
            #       fieldPaths:
            #         - .metadata.annotations.[cert-manager.io/inject-ca-from]
            #       options:
            #         delimiter: '/'
            #         index: 0
            #         create: true
            # - source:
            #     kind: Certificate
            #     group: cert-manager.io
            #     version: v1
            #     name: serving-cert
            #     fieldPath: .metadata.name
            #   targets:
            #     - select:
            #         kind: MutatingWebhookConfiguration
            #       fieldPaths:
            #         - .metadata.annotations.[cert-manager.io/inject-ca-from]
            #       options:
            #         delimiter: '/'
            #         index: 1
            #         create: true
            """, "#");
    }

    private static void UncommentConversionWebhooks(IFileSystem fs, Resource resource)
    {
        var crdName = $"{resource.Plural}.{resource.Gvk.QualifiedGroup()}";

        // Uncomment the conversion replacement source/targets headers if still commented (first conversion webhook).
        TryUncomment(fs, DefaultKustomizationPath,
            """
            # - source: # Uncomment the following block if you have a ConversionWebhook (--conversion)
            #     kind: Certificate
            #     group: cert-manager.io
            #     version: v1
            #     name: serving-cert
            #     fieldPath: .metadata.namespace # Namespace of the certificate CR
            #   targets: # Do not remove or uncomment the following scaffold marker; required to generate code for target CRD.
            """, "#");

        TryUncomment(fs, DefaultKustomizationPath,
            """
            # - source:
            #     kind: Certificate
            #     group: cert-manager.io
            #     version: v1
            #     name: serving-cert
            #     fieldPath: .metadata.name
            #   targets: # Do not remove or uncomment the following scaffold marker; required to generate code for target CRD.
            """, "#");

        // Uncomment the per-CRD target blocks independently so 2nd and Nth conversion webhooks are also uncommented.
        TryUncomment(fs, DefaultKustomizationPath,
            $"""
            #     - select:
            #         kind: CustomResourceDefinition
            #         name: {crdName}
            #       fieldPaths:
            #         - .metadata.annotations.[cert-manager.io/inject-ca-from]
            #       options:
            #         delimiter: '/'
            #         index: 0
            #         create: true
            """, "#");

        TryUncomment(fs, DefaultKustomizationPath,
            $"""
            #     - select:
            #         kind: CustomResourceDefinition
            #         name: {crdName}
            #       fieldPaths:
            #         - .metadata.annotations.[cert-manager.io/inject-ca-from]
            #       options:
            #         delimiter: '/'
            #         index: 1
            #         create: true
            """, "#");

        TryUncomment(fs, CrdKustomizationPath,
            """
            #configurations:
            #- kustomizeconfig.yaml
            """, "#");
    }

    private static void TryUncomment(IFileSystem fs, string path, string target, string prefix)
    {
        if (!fs.FileExists(path))
        {
            return;
        }

        if (PluginUtil.HasFileContentWith(fs, path, target))
        {
            PluginUtil.UncommentCode(fs, path, target, prefix);
        }
    }
}
