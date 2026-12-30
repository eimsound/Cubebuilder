using Cubebuilder.Core.Machinery;

namespace Cubebuilder.Plugins.Common.Kustomize.V2.Scaffolds.Templates;

internal sealed class WebhookKustomizationTemplate : TemplateBase
{
    public bool Force { get; set; }

    public bool? IncludeManifests { get; set; }

    public bool HasAdmissionWebhooks =>
        IncludeManifests
        ?? (Resource is not null && (Resource.HasDefaultingWebhook() || Resource.HasValidationWebhook()));

    public string ManifestsFileName
    {
        get
        {
            var version = Resource?.Webhooks?.WebhookVersion;
            return string.IsNullOrEmpty(version) || string.Equals(version, "v1", StringComparison.Ordinal)
                ? "manifests.yaml"
                : $"manifests.{version}.yaml";
        }
    }

    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/webhook/kustomization.yaml";
        }

        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        TemplateBody = """
            resources:
            {{~ if has_admission_webhooks ~}}
            - {{ manifests_file_name }}
            {{~ end ~}}
            - service.yaml

            """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["Force"] = Force;
        variables["IncludeManifests"] = IncludeManifests;
        variables["HasAdmissionWebhooks"] = HasAdmissionWebhooks;
        variables["ManifestsFileName"] = ManifestsFileName;
    }
}

internal sealed class WebhookServiceTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/webhook/service.yaml";
        }

        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
            apiVersion: v1
            kind: Service
            metadata:
              labels:
                app.kubernetes.io/name: "{{ project_name }}"
                app.kubernetes.io/managed-by: kustomize
              name: webhook-service
              namespace: system
            spec:
              ports:
                - port: 443
                  protocol: TCP
                  targetPort: 9443
              selector:
                control-plane: controller-manager
                app.kubernetes.io/name: "{{ project_name }}"

            """;
    }
}
