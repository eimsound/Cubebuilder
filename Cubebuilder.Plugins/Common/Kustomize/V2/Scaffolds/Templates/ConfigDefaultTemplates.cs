using Cubebuilder.Core.Machinery;
using Cubebuilder.Core.Model;

namespace Cubebuilder.Plugins.Common.Kustomize.V2.Scaffolds.Templates;

internal sealed class DefaultKustomizationTemplate : TemplateBase
{
    public bool Force { get; init; }

    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/default/kustomization.yaml";
        }

        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.Error;
        TemplateBody = """
            # Adds namespace to all resources.
            namespace: {{ project_name }}-system

            # Value of this field is prepended to the
            # names of all resources, e.g. a deployment named
            # "wordpress" becomes "alices-wordpress".
            # Note that it should also match with the prefix (text before '-') of the namespace
            # field above.
            namePrefix: {{ project_name }}-

            # Labels to add to all resources and selectors.
            #labels:
            #- includeSelectors: true
            #  pairs:
            #    someName: someValue

            resources:
            #- ../crd
            - ../rbac
            - ../manager
            # [WEBHOOK] To enable webhook, uncomment all the sections with [WEBHOOK] prefix including the one in
            # crd/kustomization.yaml
            #- ../webhook
            # [CERTMANAGER] To enable cert-manager, uncomment all sections with 'CERTMANAGER'. 'WEBHOOK' components are required.
            #- ../certmanager
            # [PROMETHEUS] To enable prometheus monitor, uncomment all sections with 'PROMETHEUS'.
            #- ../prometheus
            # [METRICS] Expose the controller manager metrics service.
            - metrics_service.yaml
            # [NETWORK POLICY] Control ingress to metrics and webhook ports.
            # Allow metrics traffic from pods in namespaces labeled 'metrics: enabled'.
            # Allow webhook traffic from all sources.
            #- ../network-policy

            # [WEBHOOK-HA] After enabling WEBHOOK and CERTMANAGER, uncomment both lines
            # for two replicas, rolling updates, graceful draining and disruption protection.
            #components:
            #- ../components/webhook-ha

            # Uncomment the patches line if you enable Metrics
            patches:
            # [METRICS] The following patch will enable the metrics endpoint using HTTPS and the port :8443.
            # More info: https://book.kubebuilder.io/reference/metrics
            - path: manager_metrics_patch.yaml
              target:
                kind: Deployment

            # Uncomment the patches line if you enable Metrics and CertManager
            # [METRICS-WITH-CERTS] To enable metrics protected with certManager, uncomment the following line.
            # This patch will protect the metrics with certManager self-signed certs.
            #- path: cert_metrics_manager_patch.yaml
            #  target:
            #    kind: Deployment

            # [WEBHOOK] To enable webhook, uncomment all the sections with [WEBHOOK] prefix including the one in
            # crd/kustomization.yaml
            #- path: manager_webhook_patch.yaml
            #  target:
            #    kind: Deployment

            # [CERTMANAGER] To enable cert-manager, uncomment all sections with 'CERTMANAGER' prefix.
            # Uncomment the following replacements to add the cert-manager CA injection annotations
            #replacements:
            # - source: # Uncomment the following block to enable certificates for metrics
            #     kind: Service
            #     version: v1
            #     name: controller-manager-metrics-service
            #     fieldPath: metadata.name
            #   targets:
            #     - select:
            #         kind: Certificate
            #         group: cert-manager.io
            #         version: v1
            #         name: metrics-certs
            #       fieldPaths:
            #         - spec.dnsNames.0
            #         - spec.dnsNames.1
            #       options:
            #         delimiter: '.'
            #         index: 0
            #         create: true
            #     - select: # Uncomment the following to set the Service name for TLS config in Prometheus ServiceMonitor
            #         kind: ServiceMonitor
            #         group: monitoring.coreos.com
            #         version: v1
            #         name: controller-manager-metrics-monitor
            #       fieldPaths:
            #         - spec.endpoints.0.tlsConfig.serverName
            #       options:
            #         delimiter: '.'
            #         index: 0
            #         create: true

            # - source:
            #     kind: Service
            #     version: v1
            #     name: controller-manager-metrics-service
            #     fieldPath: metadata.namespace
            #   targets:
            #     - select:
            #         kind: Certificate
            #         group: cert-manager.io
            #         version: v1
            #         name: metrics-certs
            #       fieldPaths:
            #         - spec.dnsNames.0
            #         - spec.dnsNames.1
            #       options:
            #         delimiter: '.'
            #         index: 1
            #         create: true
            #     - select: # Uncomment the following to set the Service namespace for TLS in Prometheus ServiceMonitor
            #         kind: ServiceMonitor
            #         group: monitoring.coreos.com
            #         version: v1
            #         name: controller-manager-metrics-monitor
            #       fieldPaths:
            #         - spec.endpoints.0.tlsConfig.serverName
            #       options:
            #         delimiter: '.'
            #         index: 1
            #         create: true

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

            # - source: # Uncomment the following block if you have a ConversionWebhook (--conversion)
            #     kind: Certificate
            #     group: cert-manager.io
            #     version: v1
            #     name: serving-cert
            #     fieldPath: .metadata.namespace # Namespace of the certificate CR
            #   targets: # Do not remove or uncomment the following scaffold marker; required to generate code for target CRD.
            # +kubebuilder:scaffold:crdkustomizecainjectionns
            # - source:
            #     kind: Certificate
            #     group: cert-manager.io
            #     version: v1
            #     name: serving-cert
            #     fieldPath: .metadata.name
            #   targets: # Do not remove or uncomment the following scaffold marker; required to generate code for target CRD.
            # +kubebuilder:scaffold:crdkustomizecainjectionname

            """;
    }
}

internal sealed class ManagerMetricsPatchTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/default/manager_metrics_patch.yaml";
        }

        IfExistsAction = IfExistsAction.Error;
        TemplateBody = """
            # This patch adds the args to allow exposing the metrics endpoint using HTTPS
            - op: add
              path: /spec/template/spec/containers/0/args/0
              value: --metrics-bind-address=:8443

            """;
    }
}

internal sealed class CertManagerMetricsPatchTemplate : TemplateBase
{
    public bool Force { get; set; }

    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/default/cert_metrics_manager_patch.yaml";
        }

        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        TemplateBody = """
            # This patch adds the args, volumes, and ports to allow the manager to use the metrics-server certs.

            # Add the volumeMount for the metrics-server certs
            - op: add
              path: /spec/template/spec/containers/0/volumeMounts/-
              value:
                mountPath: /tmp/k8s-metrics-server/metrics-certs
                name: metrics-certs
                readOnly: true

            # Add the --metrics-cert-path argument for the metrics server
            - op: add
              path: /spec/template/spec/containers/0/args/-
              value: --metrics-cert-path=/tmp/k8s-metrics-server/metrics-certs

            # Add the metrics-server certs volume configuration
            - op: add
              path: /spec/template/spec/volumes/-
              value:
                name: metrics-certs
                secret:
                  secretName: metrics-server-cert
                  optional: false
                  items:
                    - key: ca.crt
                      path: ca.crt
                    - key: tls.crt
                      path: tls.crt
                    - key: tls.key
                      path: tls.key

            """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["Force"] = Force;
    }
}

internal sealed class MetricsServiceTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/default/metrics_service.yaml";
        }

        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
            apiVersion: v1
            kind: Service
            metadata:
              labels:
                control-plane: controller-manager
                app.kubernetes.io/name: "{{ project_name }}"
                app.kubernetes.io/managed-by: kustomize
              name: controller-manager-metrics-service
              namespace: system
            spec:
              ports:
              - name: https
                port: 8443
                protocol: TCP
                targetPort: 8443
              selector:
                control-plane: controller-manager
                app.kubernetes.io/name: "{{ project_name }}"

            """;
    }
}

internal sealed class ManagerWebhookPatchTemplate : TemplateBase
{
    public bool Force { get; set; }

    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/default/manager_webhook_patch.yaml";
        }

        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        TemplateBody = """
            # This patch ensures the webhook certificates are properly mounted in the manager container.
            # It configures the necessary arguments, volumes, volume mounts, and container ports.

            # Add the --webhook-cert-path argument for configuring the webhook certificate path
            - op: add
              path: /spec/template/spec/containers/0/args/-
              value: --webhook-cert-path=/tmp/k8s-webhook-server/serving-certs

            # Add the --webhook-port argument to match the webhook Service target port
            - op: add
              path: /spec/template/spec/containers/0/args/-
              value: --webhook-port=9443

            # Add the volumeMount for the webhook certificates
            - op: add
              path: /spec/template/spec/containers/0/volumeMounts/-
              value:
                mountPath: /tmp/k8s-webhook-server/serving-certs
                name: webhook-certs
                readOnly: true

            # Add the port configuration for the webhook server
            - op: add
              path: /spec/template/spec/containers/0/ports/-
              value:
                containerPort: 9443
                name: webhook-server
                protocol: TCP

            # Add the volume configuration for the webhook certificates
            - op: add
              path: /spec/template/spec/volumes/-
              value:
                name: webhook-certs
                secret:
                  secretName: webhook-server-cert

            """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["Force"] = Force;
    }
}

internal sealed class KustomizationCaConversionUpdater : InserterBase
{
    public const string CaNamespaceMarker = "crdkustomizecainjectionns";
    public const string CaNameMarker = "crdkustomizecainjectionname";

    private readonly string _defaults;

    public KustomizationCaConversionUpdater(string defaults)
    {
        _defaults = defaults.ReplaceLineEndings("\n");
        Path = "config/default/kustomization.yaml";
        IfNotExistsAction = IfNotExistsAction.IgnoreFile;
    }

    public override IReadOnlyList<Marker> GetMarkers() =>
    [
        Marker.For(Path, CaNamespaceMarker),
        Marker.For(Path, CaNameMarker)
    ];

    public override CodeFragmentsMap GetCodeFragments()
    {
        var fragments = new CodeFragmentsMap();
        if (Resource is null || !Resource.HasConversionWebhook())
        {
            return fragments;
        }

        var crdName = $"{Resource.Plural}.{Resource.Gvk.QualifiedGroup()}";

        var caInjectionNamespace = $"""
            #     - select:
            #         kind: CustomResourceDefinition
            #         name: {crdName}
            #       fieldPaths:
            #         - .metadata.annotations.[cert-manager.io/inject-ca-from]
            #       options:
            #         delimiter: '/'
            #         index: 0
            #         create: true

            """;

        var caInjectionName = $"""
            #     - select:
            #         kind: CustomResourceDefinition
            #         name: {crdName}
            #       fieldPaths:
            #         - .metadata.annotations.[cert-manager.io/inject-ca-from]
            #       options:
            #         delimiter: '/'
            #         index: 1
            #         create: true

            """;

        AddMissingTarget(CaNamespaceMarker, caInjectionNamespace);
        AddMissingTarget(CaNameMarker, caInjectionName);

        void AddMissingTarget(string marker, string target)
        {
            var active = target.ReplaceLineEndings("\n").Replace("#", "", StringComparison.Ordinal).Trim();
            if (!_defaults.Contains(active, StringComparison.Ordinal))
            {
                fragments.Add(Marker.For(Path, marker), target);
            }
        }
        return fragments;
    }
}
