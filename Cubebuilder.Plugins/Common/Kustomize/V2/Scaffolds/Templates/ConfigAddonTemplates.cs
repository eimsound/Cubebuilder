using Cubebuilder.Core.Machinery;

namespace Cubebuilder.Plugins.Common.Kustomize.V2.Scaffolds.Templates;

internal sealed class PrometheusKustomizationTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/prometheus/kustomization.yaml";
        }

        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
            resources:
            - monitor.yaml

            # [PROMETHEUS-WITH-CERTS] The following patch configures the ServiceMonitor in ../prometheus
            # to securely reference certificates created and managed by cert-manager.
            # Additionally, ensure that you uncomment the [METRICS WITH CERTMANAGER] patch under config/default/kustomization.yaml
            # to mount the "metrics-server-cert" secret in the Manager Deployment.
            #patches:
            #  - path: monitor_tls_patch.yaml
            #    target:
            #      kind: ServiceMonitor

            """;
    }
}

internal sealed class PrometheusMonitorTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/prometheus/monitor.yaml";
        }

        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
            # Prometheus Monitor Service (Metrics)
            apiVersion: monitoring.coreos.com/v1
            kind: ServiceMonitor
            metadata:
              labels:
                control-plane: controller-manager
                app.kubernetes.io/name: "{{ project_name }}"
                app.kubernetes.io/managed-by: kustomize
              name: controller-manager-metrics-monitor
              namespace: system
            spec:
              endpoints:
                - path: /metrics
                  port: https # Ensure this is the name of the port that exposes HTTPS metrics
                  scheme: https
                  bearerTokenFile: /var/run/secrets/kubernetes.io/serviceaccount/token
                  tlsConfig:
                    insecureSkipVerify: true
              selector:
                matchLabels:
                  control-plane: controller-manager
                  app.kubernetes.io/name: "{{ project_name }}"

            """;
    }
}

internal sealed class PrometheusMonitorTlsPatchTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/prometheus/monitor_tls_patch.yaml";
        }

        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
            # Patch for Prometheus ServiceMonitor to enable secure TLS configuration
            # using certificates managed by cert-manager
            - op: replace
              path: /spec/endpoints/0/tlsConfig
              value:
                # SERVICE_NAME and SERVICE_NAMESPACE will be substituted by kustomize
                serverName: SERVICE_NAME.SERVICE_NAMESPACE.svc
                insecureSkipVerify: false
                ca:
                  secret:
                    name: metrics-server-cert
                    key: ca.crt
                cert:
                  secret:
                    name: metrics-server-cert
                    key: tls.crt
                keySecret:
                  name: metrics-server-cert
                  key: tls.key

            """;
    }
}

internal sealed class NetworkPolicyKustomizationTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/network-policy/kustomization.yaml";
        }

        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
            resources:
            - allow-metrics-traffic.yaml

            """;
    }
}

internal sealed class AllowMetricsTrafficTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/network-policy/allow-metrics-traffic.yaml";
        }

        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
            # Allow metrics traffic from pods in namespaces labeled 'metrics: enabled'.
            # Add this label to namespaces whose pods should scrape metrics.
            apiVersion: networking.k8s.io/v1
            kind: NetworkPolicy
            metadata:
              labels:
                app.kubernetes.io/name: "{{ project_name }}"
                app.kubernetes.io/managed-by: kustomize
              name: allow-metrics-traffic
              namespace: system
            spec:
              podSelector:
                matchLabels:
                  control-plane: controller-manager
                  app.kubernetes.io/name: "{{ project_name }}"
              policyTypes:
                - Ingress
              ingress:
                # Allow pods in namespaces labeled 'metrics: enabled' to scrape metrics.
                - from:
                  - namespaceSelector:
                      matchLabels:
                        metrics: enabled  # Only from namespaces with this label
                  ports:
                    - port: 8443
                      protocol: TCP

            """;
    }
}

internal sealed class AllowWebhookTrafficTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/network-policy/allow-webhook-traffic.yaml";
        }

        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
            # Allow ingress to the webhook server's pod port (9443) from all sources.
            # The webhook Service exposes port 443 and forwards traffic to the pod port.
            # The Kubernetes API server uses the Service to reach admission and CRD conversion webhooks.
            apiVersion: networking.k8s.io/v1
            kind: NetworkPolicy
            metadata:
              labels:
                app.kubernetes.io/name: "{{ project_name }}"
                app.kubernetes.io/managed-by: kustomize
              name: allow-webhook-traffic
              namespace: system
            spec:
              podSelector:
                matchLabels:
                  control-plane: controller-manager
                  app.kubernetes.io/name: "{{ project_name }}"
              policyTypes:
                - Ingress
              ingress:
                - ports:
                    - port: 9443
                      protocol: TCP

            """;
    }
}

internal sealed class CertManagerKustomizationTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/certmanager/kustomization.yaml";
        }

        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
            resources:
            - issuer.yaml
            - certificate-webhook.yaml
            - certificate-metrics.yaml

            configurations:
            - kustomizeconfig.yaml

            """;
    }
}

internal sealed class CertManagerIssuerTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/certmanager/issuer.yaml";
        }

        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
            # The following manifest contains a self-signed issuer CR.
            # More information can be found at https://docs.cert-manager.io
            apiVersion: cert-manager.io/v1
            kind: Issuer
            metadata:
              labels:
                app.kubernetes.io/name: "{{ project_name }}"
                app.kubernetes.io/managed-by: kustomize
              name: selfsigned-issuer
              namespace: system
            spec:
              selfSigned: {}

            """;
    }
}

internal sealed class CertManagerMetricsCertificateTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/certmanager/certificate-metrics.yaml";
        }

        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
            # The following manifests contain a metrics certificate CR.
            # More document can be found at https://docs.cert-manager.io
            apiVersion: cert-manager.io/v1
            kind: Certificate
            metadata:
              labels:
                app.kubernetes.io/name: "{{ project_name }}"
                app.kubernetes.io/managed-by: kustomize
              name: metrics-certs  # this name should match the one appeared in kustomizeconfig.yaml
              namespace: system
            spec:
              dnsNames:
              # SERVICE_NAME and SERVICE_NAMESPACE will be substituted by kustomize
              # replacements in the config/default/kustomization.yaml file.
              - SERVICE_NAME.SERVICE_NAMESPACE.svc
              - SERVICE_NAME.SERVICE_NAMESPACE.svc.cluster.local
              issuerRef:
                kind: Issuer
                name: selfsigned-issuer
              secretName: metrics-server-cert

            """;
    }
}

internal sealed class CertManagerWebhookCertificateTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/certmanager/certificate-webhook.yaml";
        }

        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
            # The following manifests contain a webhook serving certificate CR.
            # More document can be found at https://docs.cert-manager.io
            apiVersion: cert-manager.io/v1
            kind: Certificate
            metadata:
              labels:
                app.kubernetes.io/name: "{{ project_name }}"
                app.kubernetes.io/managed-by: kustomize
              name: serving-cert  # this name should match the one appeared in kustomizeconfig.yaml
              namespace: system
            spec:
              # SERVICE_NAME and SERVICE_NAMESPACE will be substituted by kustomize
              # replacements in the config/default/kustomization.yaml file.
              dnsNames:
              - SERVICE_NAME.SERVICE_NAMESPACE.svc
              - SERVICE_NAME.SERVICE_NAMESPACE.svc.cluster.local
              issuerRef:
                kind: Issuer
                name: selfsigned-issuer
              secretName: webhook-server-cert

            """;
    }
}

internal sealed class CertManagerKustomizeConfigTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/certmanager/kustomizeconfig.yaml";
        }

        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
            # This configuration is for teaching kustomize how to update name ref substitution
            nameReference:
            - kind: Issuer
              group: cert-manager.io
              fieldSpecs:
              - kind: Certificate
                group: cert-manager.io
                path: spec/issuerRef/name

            """;
    }
}
