using Cubebuilder.Core.Machinery;

namespace Cubebuilder.Plugins.Common.Kustomize.V2.Scaffolds.Templates;

internal sealed class ManagerKustomizationTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/manager/kustomization.yaml";
        }

        IfExistsAction = IfExistsAction.Error;
        TemplateBody = """
            resources:
            - manager.yaml

            """;
    }
}

internal sealed class ManagerConfigTemplate : TemplateBase
{
    public string Image { get; set; } = "controller:latest";

    public bool Force { get; set; }

    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/manager/manager.yaml";
        }

        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        TemplateBody = """
            apiVersion: v1
            kind: Namespace
            metadata:
              labels:
                control-plane: controller-manager
                app.kubernetes.io/name: "{{ project_name }}"
                app.kubernetes.io/managed-by: kustomize
              name: system
            ---
            apiVersion: apps/v1
            kind: Deployment
            metadata:
              name: controller-manager
              namespace: system
              labels:
                control-plane: controller-manager
                app.kubernetes.io/name: "{{ project_name }}"
                app.kubernetes.io/managed-by: kustomize
            spec:
              selector:
                matchLabels:
                  control-plane: controller-manager
                  app.kubernetes.io/name: "{{ project_name }}"
              replicas: 1
              template:
                metadata:
                  annotations:
                    kubectl.kubernetes.io/default-container: manager
                  labels:
                    control-plane: controller-manager
                    app.kubernetes.io/name: "{{ project_name }}"
                spec:
                  # TODO(user): Uncomment the following code to configure the nodeAffinity expression
                  # according to the platforms which are supported by your solution.
                  # affinity:
                  #   nodeAffinity:
                  #     requiredDuringSchedulingIgnoredDuringExecution:
                  #       nodeSelectorTerms:
                  #         - matchExpressions:
                  #           - key: kubernetes.io/arch
                  #             operator: In
                  #             values:
                  #               - amd64
                  #               - arm64
                  #           - key: kubernetes.io/os
                  #             operator: In
                  #             values:
                  #               - linux
                  securityContext:
                    # Projects are configured by default to adhere to the "restricted" Pod Security Standards.
                    runAsNonRoot: true
                    seccompProfile:
                      type: RuntimeDefault
                  containers:
                  - command:
                    - /manager
                    args:
                      - --leader-elect
                      - --health-probe-bind-address=:8081
                    image: {{ image }}
                    name: manager
            {{~ if namespaced ~}}
                    env:
                    - name: WATCH_NAMESPACE
                      valueFrom:
                        fieldRef:
                          fieldPath: metadata.namespace
            {{~ end ~}}
                    ports:
                    - containerPort: 8081
                      name: health
                      protocol: TCP
                    securityContext:
                      readOnlyRootFilesystem: true
                      allowPrivilegeEscalation: false
                      capabilities:
                        drop:
                        - "ALL"
                    livenessProbe:
                      httpGet:
                        path: /healthz
                        port: 8081
                      initialDelaySeconds: 15
                      periodSeconds: 20
                    readinessProbe:
                      httpGet:
                        path: /readyz
                        port: 8081
                      initialDelaySeconds: 5
                      periodSeconds: 10
                    resources:
                      limits:
                        cpu: 500m
                        memory: 128Mi
                      requests:
                        cpu: 10m
                        memory: 64Mi
                    volumeMounts: []
                  volumes: []
                  serviceAccountName: controller-manager
                  terminationGracePeriodSeconds: 10

            """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["Image"] = Image;
        variables["Force"] = Force;
    }
}
