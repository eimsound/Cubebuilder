using Cubebuilder.Core.Machinery;

namespace Cubebuilder.Plugins.Common.Kustomize.V2.Scaffolds.Templates;

internal sealed class WebhookHaComponentTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        Path = "config/components/webhook-ha/kustomization.yaml";
        IfExistsAction = IfExistsAction.Error;
        TemplateBody = """
            apiVersion: kustomize.config.k8s.io/v1alpha1
            kind: Component
            resources:
            - pdb.yaml
            patches:
            - path: manager_webhook_ha_patch.yaml
              target:
                kind: Deployment
                name: controller-manager

            """;
    }
}

internal sealed class WebhookHaPatchTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        Path = "config/components/webhook-ha/manager_webhook_ha_patch.yaml";
        IfExistsAction = IfExistsAction.Error;
        TemplateBody = """
            - op: add
              path: /spec/replicas
              value: 2
            - op: add
              path: /spec/minReadySeconds
              value: 5
            - op: add
              path: /spec/strategy
              value:
                type: RollingUpdate
                rollingUpdate:
                  maxUnavailable: 0
                  maxSurge: 1
            - op: add
              path: /spec/template/spec/terminationGracePeriodSeconds
              value: 30
            - op: add
              path: /spec/template/spec/containers/0/args/-
              value: --webhook-drain-delay=5s
            - op: add
              path: /spec/template/spec/topologySpreadConstraints
              value:
              - maxSkew: 1
                topologyKey: kubernetes.io/hostname
                whenUnsatisfiable: ScheduleAnyway
                labelSelector:
                  matchLabels:
                    control-plane: controller-manager
                    app.kubernetes.io/name: "{{ project_name }}"

            """;
    }
}

internal sealed class WebhookHaBudgetTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        Path = "config/components/webhook-ha/pdb.yaml";
        IfExistsAction = IfExistsAction.Error;
        TemplateBody = """
            apiVersion: policy/v1
            kind: PodDisruptionBudget
            metadata:
              name: controller-manager-pdb
              namespace: system
            spec:
              minAvailable: 1
              selector:
                matchLabels:
                  control-plane: controller-manager
                  app.kubernetes.io/name: "{{ project_name }}"

            """;
    }
}
