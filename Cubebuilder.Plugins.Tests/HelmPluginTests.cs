using Cubebuilder.Core.Config;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;
using Cubebuilder.Plugins.Optional.Helm.V2Alpha;
using KubeMachinery.FileSystem;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using Xunit;

namespace Cubebuilder.Plugins.Tests;

public sealed class HelmPluginTests
{
    private const string SampleInstallYaml = """
        apiVersion: v1
        kind: Namespace
        metadata:
          name: demo-op-system
        ---
        apiVersion: apiextensions.k8s.io/v1
        kind: CustomResourceDefinition
        metadata:
          name: widgets.apps.acme.io
          annotations:
            cert-manager.io/inject-ca-from: demo-op-system/demo-op-serving-cert
        spec:
          group: apps.acme.io
          names:
            kind: Widget
            plural: widgets
          scope: Namespaced
          conversion:
            strategy: Webhook
            webhook:
              clientConfig:
                service:
                  name: demo-op-webhook-service
                  namespace: demo-op-system
                  path: /convert
        ---
        apiVersion: v1
        kind: ServiceAccount
        metadata:
          name: demo-op-controller-manager
          namespace: demo-op-system
        ---
        apiVersion: rbac.authorization.k8s.io/v1
        kind: ClusterRole
        metadata:
          name: demo-op-manager-role
        rules:
        - apiGroups: ["apps.acme.io"]
          resources: ["widgets"]
          verbs: ["get", "list", "watch"]
        ---
        apiVersion: rbac.authorization.k8s.io/v1
        kind: ClusterRoleBinding
        metadata:
          name: demo-op-manager-rolebinding
        roleRef:
          apiGroup: rbac.authorization.k8s.io
          kind: ClusterRole
          name: demo-op-manager-role
        subjects:
        - kind: ServiceAccount
          name: demo-op-controller-manager
          namespace: demo-op-system
        ---
        apiVersion: apps/v1
        kind: Deployment
        metadata:
          name: demo-op-controller-manager
          namespace: demo-op-system
          labels:
            control-plane: controller-manager
        spec:
          replicas: 2
          selector:
            matchLabels:
              control-plane: controller-manager
          template:
            metadata:
              labels:
                control-plane: controller-manager
            spec:
              serviceAccountName: demo-op-controller-manager
              securityContext:
                runAsNonRoot: true
              containers:
              - name: manager
                image: ghcr.io/acme/demo-op:v1.2.3
                imagePullPolicy: Always
                args:
                - --leader-elect
                - --metrics-bind-address=:8443
                - --health-probe-bind-address=:8081
                env:
                - name: LOG_LEVEL
                  value: debug
                resources:
                  limits:
                    cpu: 500m
                    memory: 256Mi
                  requests:
                    cpu: 50m
                    memory: 64Mi
                securityContext:
                  allowPrivilegeEscalation: false
                  readOnlyRootFilesystem: true
        ---
        apiVersion: v1
        kind: Service
        metadata:
          name: demo-op-controller-manager-metrics-service
          namespace: demo-op-system
        spec:
          ports:
          - name: https
            port: 8443
            targetPort: 8443
        ---
        apiVersion: v1
        kind: Service
        metadata:
          name: demo-op-webhook-service
          namespace: demo-op-system
        spec:
          ports:
          - port: 443
            targetPort: 9443
        ---
        apiVersion: admissionregistration.k8s.io/v1
        kind: ValidatingWebhookConfiguration
        metadata:
          name: demo-op-validating-webhook-configuration
          annotations:
            cert-manager.io/inject-ca-from: demo-op-system/demo-op-serving-cert
        webhooks:
        - name: vwidget.kb.io
          clientConfig:
            service:
              name: demo-op-webhook-service
              namespace: demo-op-system
              path: /validate
        ---
        apiVersion: cert-manager.io/v1
        kind: Issuer
        metadata:
          name: demo-op-selfsigned-issuer
          namespace: demo-op-system
        spec:
          selfSigned: {}
        ---
        apiVersion: cert-manager.io/v1
        kind: Certificate
        metadata:
          name: demo-op-serving-cert
          namespace: demo-op-system
        spec:
          dnsNames:
          - demo-op-webhook-service.demo-op-system.svc
          - demo-op-webhook-service.demo-op-system.svc.cluster.local
          secretName: webhook-server-cert
        ---
        apiVersion: monitoring.coreos.com/v1
        kind: ServiceMonitor
        metadata:
          name: demo-op-controller-manager-metrics-monitor
          namespace: demo-op-system
        spec:
          endpoints:
          - path: /metrics
            port: https
            tlsConfig:
              serverName: demo-op-controller-manager-metrics-service.demo-op-system.svc
        ---
        apiVersion: networking.k8s.io/v1
        kind: NetworkPolicy
        metadata:
          name: demo-op-allow-metrics-traffic
          namespace: demo-op-system
        spec:
          policyTypes:
          - Ingress
        """;

    [Fact]
    public void PluginMetadata_MatchesExpectedContract()
    {
        var plugin = new HelmV2AlphaPlugin();

        Assert.Equal("helm.cubebuilder.io", plugin.Name);
        Assert.Equal(new PluginVersion(2, Stage.Alpha), plugin.Version);
        Assert.Equal("helm.cubebuilder.io/v2-alpha", PluginKey.KeyFor(plugin));
        Assert.Equal([ProjectVersion.V3], plugin.SupportedProjectVersions);
        Assert.False(string.IsNullOrWhiteSpace(plugin.Description));
    }

    [Fact]
    public void Edit_GeneratesCompleteHelmChartAndPersistsPluginConfig()
    {
        var fs = new InMemoryFileSystem("/workspace/demo-op");
        fs.WriteAllText("dist/install.yaml", SampleInstallYaml);

        var store = new YamlConfigStore(fs);
        store.New(ProjectVersion.V3);
        var config = store.Config!;
        config.Domain = "acme.io";
        config.ProjectName = "demo-op";

        var plugin = new HelmV2AlphaPlugin();
        var subcmd = plugin.GetEditSubcommand();
        var flags = new PluginFlagSet();
        subcmd.BindFlags(flags);
        subcmd.InjectConfig(config);
        subcmd.Scaffold(fs);
        store.Save();

        // Core chart files & supporting artifacts
        Assert.True(fs.FileExists("dist/chart/Chart.yaml"));
        Assert.True(fs.FileExists("dist/chart/.helmignore"));
        Assert.True(fs.FileExists("dist/chart/values.yaml"));
        Assert.True(fs.FileExists("dist/chart/templates/_helpers.tpl"));
        Assert.True(fs.FileExists("dist/chart/templates/NOTES.txt"));
        Assert.True(fs.FileExists(".github/workflows/test-chart.yml"));

        var notesTxt = fs.ReadAllText("dist/chart/templates/NOTES.txt");
        Assert.Contains("{{ .Chart.Name }}", notesTxt);
        Assert.Contains("{{ .Release.Namespace }}", notesTxt);

        var workflowYaml = fs.ReadAllText(".github/workflows/test-chart.yml");
        Assert.Contains("cluster_name: kind", workflowYaml);
        Assert.Contains("kind load docker-image \"$IMG\" --name kind", workflowYaml);
        Assert.Contains("helm lint ./dist/chart", workflowYaml);
        Assert.Contains("CERT_MANAGER_VERSION: v1.22.0", workflowYaml);
        Assert.Contains("uses: helm/kind-action@ea822c7bf1874f08e5a491df991c228edffc3376 # v1.15.2", workflowYaml);
        Assert.Contains("version: v0.33.0", workflowYaml);
        Assert.Contains("uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1", workflowYaml);
        const string setup = "uses: actions/setup-dotnet@0f4a354dd5547a28c70b7853dbd95d5b67886e73 # v6.1.0";
        Assert.Contains(setup, workflowYaml);
        Assert.Contains("dotnet-version: '11.0.x'", workflowYaml);
        var install = workflowYaml.IndexOf("make controller-gen CONTROLLER_GEN=\"$PWD/bin/controller-gen\"", StringComparison.Ordinal);
        var addPath = workflowYaml.IndexOf("$GITHUB_PATH", StringComparison.Ordinal);
        var build = workflowYaml.IndexOf("make docker-build", StringComparison.Ordinal);
        Assert.True(install > workflowYaml.IndexOf(setup, StringComparison.Ordinal)
                    && addPath > install && build > addPath);

        // Categorized resource template directories
        Assert.Single(fs.EnumerateFiles("dist/chart/templates/crd"));
        Assert.Single(fs.EnumerateFiles("dist/chart/templates/manager"));
        Assert.Equal(3, fs.EnumerateFiles("dist/chart/templates/rbac").Count());
        Assert.Equal(2, fs.EnumerateFiles("dist/chart/templates/webhook").Count());
        Assert.Equal(2, fs.EnumerateFiles("dist/chart/templates/cert-manager").Count());
        Assert.Single(fs.EnumerateFiles("dist/chart/templates/metrics"));
        Assert.Single(fs.EnumerateFiles("dist/chart/templates/prometheus"));
        Assert.Single(fs.EnumerateFiles("dist/chart/templates/network-policy"));

        // Chart.yaml content
        var chartYaml = fs.ReadAllText("dist/chart/Chart.yaml");
        Assert.Contains("name: demo-op", chartYaml);
        Assert.Contains("appVersion: \"v1.2.3\"", chartYaml);

        // _helpers.tpl preserves Helm {{ ... }} syntax untouched
        var helpersTpl = fs.ReadAllText("dist/chart/templates/_helpers.tpl");
        Assert.Contains("{{- define \"demo-op.fullname\" -}}", helpersTpl);
        Assert.Contains("{{- .Release.Namespace }}", helpersTpl);

        // values.yaml reflects extracted deployment & feature detection and parses as valid YAML
        var valuesYaml = fs.ReadAllText("dist/chart/values.yaml");
        var valuesJson = KubeYamlSerializer.YamlToJson(valuesYaml);
        Assert.NotEqual("null", valuesJson);
        Assert.Contains("replicas: 2", valuesYaml);
        Assert.Contains("repository: \"ghcr.io/acme/demo-op\"", valuesYaml);
        Assert.Contains("tag: \"v1.2.3\"", valuesYaml);
        Assert.Contains("pullPolicy: \"Always\"", valuesYaml);
        Assert.Contains("--leader-elect", valuesYaml);
        Assert.Contains("LOG_LEVEL", valuesYaml);
        Assert.Contains("cpu: 500m", valuesYaml);
        Assert.Contains("runAsNonRoot: true", valuesYaml);
        Assert.Contains("allowPrivilegeEscalation: false", valuesYaml);
        Assert.Contains("crd:\n  enabled: true", valuesYaml);
        Assert.Contains("webhook:\n  enabled: true", valuesYaml);
        Assert.Contains("certManager:\n  enabled: true", valuesYaml);
        Assert.Contains("  secretName: \"\"", valuesYaml);
        Assert.Contains("  caBundle: \"\"", valuesYaml);
        Assert.Contains("metrics:\n  enabled: true", valuesYaml);
        Assert.Contains("prometheus:\n  enabled: true", valuesYaml);
        Assert.Contains("networkPolicy:\n  enabled: true", valuesYaml);

        // Manager deployment template uses Helm Go template expressions and resourceName helper
        var managerFile = fs.EnumerateFiles("dist/chart/templates/manager").Single();
        var managerTpl = fs.ReadAllText(managerFile);
        Assert.Contains("{{- if .Values.manager.enabled }}", managerTpl);
        Assert.Contains("{{ include \"demo-op.resourceName\" (dict \"suffix\" \"controller-manager\" \"context\" $) }}", managerTpl);
        Assert.Contains("{{ .Release.Namespace }}", managerTpl);
        Assert.Contains("replicas: {{ .Values.manager.replicas }}", managerTpl);
        Assert.Contains("{{ .Values.manager.image.repository }}:{{ .Values.manager.image.tag | default .Chart.AppVersion }}", managerTpl);

        // CRD template includes helm.sh/resource-policy keep guard and templated CA/conversion names & namespaces
        var crdFile = fs.EnumerateFiles("dist/chart/templates/crd").Single();
        var crdTpl = fs.ReadAllText(crdFile);
        Assert.Contains("{{- if .Values.crd.enabled }}", crdTpl);
        Assert.Contains("{{- if .Values.crd.keep }}", crdTpl);
        Assert.Contains("\"helm.sh/resource-policy\": keep", crdTpl);
        Assert.Contains("name: widgets.apps.acme.io", crdTpl);
        Assert.Contains("{{ .Release.Namespace }}/{{ include \"demo-op.resourceName\" (dict \"suffix\" \"serving-cert\" \"context\" $) }}", crdTpl);
        Assert.Contains("name: {{ include \"demo-op.resourceName\" (dict \"suffix\" \"webhook-service\" \"context\" $) }}", crdTpl);
        Assert.Contains("namespace: {{ .Release.Namespace }}", crdTpl);

        // ServiceAccount, ClusterRole, and ClusterRoleBinding template names & subjects properly
        var rbacFiles = fs.EnumerateFiles("dist/chart/templates/rbac").ToList();
        var saTpl = rbacFiles.Select(fs.ReadAllText).Single(t => t.Contains("apiVersion: v1\nkind: ServiceAccount"));
        Assert.Contains("name: {{ include \"demo-op.serviceAccountName\" . }}", saTpl);
        var crTpl = rbacFiles.Select(fs.ReadAllText).Single(t => t.Contains("apiVersion: rbac.authorization.k8s.io/v1\nkind: ClusterRole\n"));
        Assert.Contains("name: {{ include \"demo-op.resourceName\" (dict \"suffix\" \"manager-role\" \"context\" $) }}", crTpl);
        Assert.DoesNotContain("namespace:", crTpl);
        var crbTpl = rbacFiles.Select(fs.ReadAllText).Single(t => t.Contains("kind: ClusterRoleBinding"));
        Assert.Contains("name: {{ include \"demo-op.resourceName\" (dict \"suffix\" \"manager-rolebinding\" \"context\" $) }}", crbTpl);
        Assert.Contains("name: {{ include \"demo-op.resourceName\" (dict \"suffix\" \"manager-role\" \"context\" $) }}", crbTpl);
        Assert.Contains("name: {{ include \"demo-op.serviceAccountName\" . }}", crbTpl);

        // Certificate issuerRef, secretName, dnsNames, WebhookConfiguration cert-manager annotation, and ServiceMonitor serverName
        var certTpl = fs.EnumerateFiles("dist/chart/templates/cert-manager")
            .Select(fs.ReadAllText)
            .Single(t => t.Contains("kind: Certificate"));
        Assert.Contains("name: {{ include \"demo-op.resourceName\" (dict \"suffix\" \"serving-cert\" \"context\" $) }}", certTpl);
        Assert.Contains("secretName: {{ include \"demo-op.resourceName\" (dict \"suffix\" \"webhook-server-cert\" \"context\" $) }}", certTpl);
        Assert.Contains("{{ include \"demo-op.resourceName\" (dict \"suffix\" \"webhook-service\" \"context\" $) }}.{{ .Release.Namespace }}.svc", certTpl);
        Assert.Contains("{{ include \"demo-op.resourceName\" (dict \"suffix\" \"webhook-service\" \"context\" $) }}.{{ .Release.Namespace }}.svc.cluster.local", certTpl);

        var webhookTpl = fs.EnumerateFiles("dist/chart/templates/webhook")
            .Select(fs.ReadAllText)
            .Single(t => t.Contains("kind: ValidatingWebhookConfiguration"));
        Assert.Contains("name: {{ include \"demo-op.resourceName\" (dict \"suffix\" \"validating-webhook-configuration\" \"context\" $) }}", webhookTpl);
        Assert.Contains("name: {{ include \"demo-op.resourceName\" (dict \"suffix\" \"webhook-service\" \"context\" $) }}", webhookTpl);
        Assert.Contains("{{ .Release.Namespace }}/{{ include \"demo-op.resourceName\" (dict \"suffix\" \"serving-cert\" \"context\" $) }}", webhookTpl);

        var webhookSvcTpl = fs.EnumerateFiles("dist/chart/templates/webhook")
            .Select(fs.ReadAllText)
            .Single(t => t.Contains("kind: Service"));
        Assert.Contains("name: {{ include \"demo-op.resourceName\" (dict \"suffix\" \"webhook-service\" \"context\" $) }}", webhookSvcTpl);
        Assert.Contains("targetPort: {{ .Values.webhook.port }}", webhookSvcTpl);

        var metricsSvcTpl = fs.EnumerateFiles("dist/chart/templates/metrics").Select(fs.ReadAllText).Single();
        Assert.Contains("name: {{ include \"demo-op.resourceName\" (dict \"suffix\" \"controller-manager-metrics-service\" \"context\" $) }}", metricsSvcTpl);
        Assert.Contains("port: {{ .Values.metrics.port }}", metricsSvcTpl);
        Assert.Contains("targetPort: {{ .Values.metrics.port }}", metricsSvcTpl);

        var monitorTpl = fs.EnumerateFiles("dist/chart/templates/prometheus").Select(fs.ReadAllText).Single();
        Assert.Contains("name: {{ include \"demo-op.resourceName\" (dict \"suffix\" \"controller-manager-metrics-monitor\" \"context\" $) }}", monitorTpl);
        Assert.Contains("{{ include \"demo-op.resourceName\" (dict \"suffix\" \"controller-manager-metrics-service\" \"context\" $) }}.{{ .Release.Namespace }}.svc", monitorTpl);

        // Persisted plugin config round-trips through YamlConfigStore
        var reloadedStore = new YamlConfigStore(fs);
        reloadedStore.Load();
        Assert.True(reloadedStore.Config!.HasPluginConfig("helm.cubebuilder.io/v2-alpha"));
        var helmCfg = reloadedStore.Config.DecodePluginConfig<HelmPluginConfig>("helm.cubebuilder.io/v2-alpha");
        Assert.Equal("dist/install.yaml", helmCfg.ManifestsFile);
        Assert.Equal("dist", helmCfg.OutputDir);
    }

    [Fact]
    public void Edit_CustomPathsAndForceSemantics_PreservesChartYamlAndRespectsForce()
    {
        var fs = new InMemoryFileSystem("/workspace/demo-op");
        fs.WriteAllText("manifests/all.yaml", SampleInstallYaml);

        var config = new ConfigV3 { Domain = "acme.io", ProjectName = "demo-op" };
        var plugin = new HelmV2AlphaPlugin();

        // First run to custom output dir
        var subcmd1 = plugin.GetEditSubcommand();
        var flags1 = new PluginFlagSet();
        subcmd1.BindFlags(flags1);
        flags1.SetValue("manifests", "manifests/all.yaml");
        flags1.SetValue("output-dir", "charts");
        subcmd1.InjectConfig(config);
        subcmd1.Scaffold(fs);

        Assert.True(fs.FileExists("charts/chart/Chart.yaml"));
        Assert.True(fs.FileExists("charts/chart/values.yaml"));

        // Customize user-editable chart metadata/value files, a derived template, and add a stale derived template
        fs.WriteAllText("charts/chart/Chart.yaml", "apiVersion: v2\nname: custom-user-chart\nversion: 9.9.9\n");
        fs.WriteAllText("charts/chart/values.yaml", "# custom user values\n");
        fs.WriteAllText("charts/chart/templates/_helpers.tpl", "# custom helpers\n");
        fs.WriteAllText("charts/chart/.helmignore", "# custom helmignore\n");
        fs.WriteAllText("charts/chart/templates/NOTES.txt", "# custom notes\n");
        fs.WriteAllText(".github/workflows/test-chart.yml", "# custom workflow\n");
        var managerTplPath = fs.EnumerateFiles("charts/chart/templates/manager").Single();
        fs.WriteAllText(managerTplPath, "# stale manager template\n");
        fs.WriteAllText("charts/chart/templates/crd/stale-old-crd.yaml", "# stale crd\n");

        // Second run WITHOUT --force preserves user-editable files, regenerates derived templates, and cleans stale files
        var subcmd2 = plugin.GetEditSubcommand();
        var flags2 = new PluginFlagSet();
        subcmd2.BindFlags(flags2);
        flags2.SetValue("manifests", "manifests/all.yaml");
        flags2.SetValue("output-dir", "charts");
        subcmd2.InjectConfig(config);
        subcmd2.Scaffold(fs);

        Assert.Contains("version: 9.9.9", fs.ReadAllText("charts/chart/Chart.yaml"));
        Assert.Equal("# custom user values\n", fs.ReadAllText("charts/chart/values.yaml"));
        Assert.Equal("# custom helpers\n", fs.ReadAllText("charts/chart/templates/_helpers.tpl"));
        Assert.Equal("# custom helmignore\n", fs.ReadAllText("charts/chart/.helmignore"));
        Assert.Equal("# custom notes\n", fs.ReadAllText("charts/chart/templates/NOTES.txt"));
        Assert.Equal("# custom workflow\n", fs.ReadAllText(".github/workflows/test-chart.yml"));
        Assert.Contains("kind: Deployment", fs.ReadAllText(managerTplPath));
        Assert.False(fs.FileExists("charts/chart/templates/crd/stale-old-crd.yaml"));

        // Third run WITH --force overwrites values.yaml, helpers, notes, workflow, and templates but STILL preserves Chart.yaml
        var subcmd3 = plugin.GetEditSubcommand();
        var flags3 = new PluginFlagSet();
        subcmd3.BindFlags(flags3);
        flags3.SetValue("manifests", "manifests/all.yaml");
        flags3.SetValue("output-dir", "charts");
        flags3.SetValue("force", true);
        subcmd3.InjectConfig(config);
        subcmd3.Scaffold(fs);

        Assert.Contains("version: 9.9.9", fs.ReadAllText("charts/chart/Chart.yaml"));
        Assert.Contains("repository: \"ghcr.io/acme/demo-op\"", fs.ReadAllText("charts/chart/values.yaml"));
        Assert.Contains("demo-op.resourceName", fs.ReadAllText("charts/chart/templates/_helpers.tpl"));
        Assert.Contains("Thank you for installing", fs.ReadAllText("charts/chart/templates/NOTES.txt"));
        Assert.Contains("helm lint ./charts/chart", fs.ReadAllText(".github/workflows/test-chart.yml"));
        Assert.Contains("kind: Deployment", fs.ReadAllText(managerTplPath));
    }

    [Fact]
    public void Edit_MissingManifestsFile_ThrowsFileNotFoundException()
    {
        var fs = new InMemoryFileSystem("/workspace/demo-op");
        var config = new ConfigV3 { Domain = "acme.io", ProjectName = "demo-op" };
        var subcmd = new HelmV2AlphaPlugin().GetEditSubcommand();
        subcmd.InjectConfig(config);

        Assert.Throws<FileNotFoundException>(() => subcmd.Scaffold(fs));
    }

    [Fact]
    public void Edit_MinimalManifestWithoutOptionalFeatures_DisablesOptionalFeatureFlags()
    {
        var fs = new InMemoryFileSystem("/workspace/min-op");
        fs.WriteAllText("dist/install.yaml", """
            apiVersion: apps/v1
            kind: Deployment
            metadata:
              name: min-op-controller-manager
              namespace: min-op-system
            spec:
              replicas: 1
              template:
                spec:
                  containers:
                  - name: manager
                    image: controller:latest
            """);

        var config = new ConfigV3 { Domain = "acme.io", ProjectName = "min-op" };
        var subcmd = new HelmV2AlphaPlugin().GetEditSubcommand();
        subcmd.InjectConfig(config);
        subcmd.Scaffold(fs);

        var valuesYaml = fs.ReadAllText("dist/chart/values.yaml");
        Assert.Contains("repository: \"controller\"", valuesYaml);
        Assert.Contains("tag: \"latest\"", valuesYaml);
        Assert.Contains("crd:\n  enabled: false", valuesYaml);
        Assert.Contains("webhook:\n  enabled: false", valuesYaml);
        Assert.Contains("certManager:\n  enabled: false", valuesYaml);
        Assert.Contains("prometheus:\n  enabled: false", valuesYaml);
        Assert.Contains("networkPolicy:\n  enabled: false", valuesYaml);
        Assert.False(fs.DirectoryExists("dist/chart/templates/crd"));
        Assert.False(fs.DirectoryExists("dist/chart/templates/webhook"));
    }

    [Fact]
    public void Edit_DigestImage_PreservesDigestWithAtSeparator()
    {
        var fs = new InMemoryFileSystem("/workspace/digest-op");
        const string digest = "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        fs.WriteAllText("dist/install.yaml", $"""
            apiVersion: apps/v1
            kind: Deployment
            metadata:
              name: digest-op-controller-manager
              namespace: digest-op-system
            spec:
              replicas: 1
              template:
                spec:
                  containers:
                  - name: manager
                    image: ghcr.io/acme/digest-op@{digest}
            """);

        var config = new ConfigV3 { Domain = "acme.io", ProjectName = "digest-op" };
        var subcmd = new HelmV2AlphaPlugin().GetEditSubcommand();
        subcmd.InjectConfig(config);
        subcmd.Scaffold(fs);

        var valuesYaml = fs.ReadAllText("dist/chart/values.yaml");
        Assert.Contains("repository: \"ghcr.io/acme/digest-op\"", valuesYaml);
        Assert.Contains($"digest: \"{digest}\"", valuesYaml);

        var managerTpl = fs.ReadAllText(fs.EnumerateFiles("dist/chart/templates/manager").Single());
        Assert.Contains("{{- if .Values.manager.image.digest }}", managerTpl);
        Assert.Contains("{{ .Values.manager.image.repository }}@{{ .Values.manager.image.digest }}", managerTpl);
    }

    [Theory]
    [InlineData("webhook-certs", "/certs", true)]
    [InlineData("webhook-server-certs", "/tmp/k8s-webhook-server/serving-certs", false)]
    public void ManagerFirstArgs_AndConditionalReferences_RenderAsAValidChart(string volumeName, string certPath, bool explicitPath)
    {
        var manifest = SampleInstallYaml.Replace("- name: manager", $"""
            - args:
                    - --webhook-port=9443
                    {(explicitPath ? "- --webhook-cert-path=" + certPath : "")}
                    - --metrics-bind-address=:8443
                    - --leader-elect
                    name: manager
                    ports:
                    - name: webhook-server
                      containerPort: 9443
                    - name: metrics
                      containerPort: 8443
                    volumeMounts:
                    - name: {volumeName}
                      mountPath: {certPath}
            """).Replace("        args:\n        - --leader-elect\n        - --metrics-bind-address=:8443\n        - --health-probe-bind-address=:8081\n", "")
            .Replace("      containers:", $"      volumes:\n      - name: {volumeName}\n        secret:\n          secretName: webhook-server-cert\n      containers:")
            .Replace("value: debug", "value: \"one\\ntwo\\tthree\"")
            .Replace("  scope: Namespaced", "  scope: Namespaced\n  description: 'literal {{ missing.call }}'")
            .Replace("subjects:\n", "subjects:\n- kind: ServiceAccount\n  name: external\n  namespace: outside\n");
        var fs = new InMemoryFileSystem();
        fs.WriteAllText("dist/install.yaml", manifest);
        var cmd = new HelmV2AlphaPlugin().GetEditSubcommand();
        cmd.InjectConfig(new ConfigV3 { ProjectName = "demo-op", Domain = "acme.io" });
        cmd.Scaffold(fs);
        var manager = fs.ReadAllText(Assert.Single(fs.EnumerateFiles("dist/chart/templates/manager")));
        Assert.Contains("- args:", manager);
        Assert.Contains("--webhook-port={{ if", manager);
        Assert.Contains("{{ else }}-1{{ end }}", manager);
        Assert.Contains("containerPort: {{ .Values.webhook.port }}", manager);
        Assert.Contains("containerPort: {{ .Values.metrics.port }}", manager);
        Assert.Contains("namespace: outside", fs.ReadAllText(fs.EnumerateFiles("dist/chart/templates/rbac")
            .Single(p => p.Contains("rolebinding", StringComparison.Ordinal))));
        var crd = fs.ReadAllText(Assert.Single(fs.EnumerateFiles("dist/chart/templates/crd")));
        Assert.DoesNotContain("{{ missing.call }}", crd);
        var values = System.Text.Json.Nodes.JsonNode.Parse(KubeYamlSerializer.YamlToJson(fs.ReadAllText("dist/chart/values.yaml")));
        Assert.Equal("one\ntwo\tthree", values!["manager"]!["env"]![0]!["value"]!.GetValue<string>());

        if (Environment.GetEnvironmentVariable("CUBEBUILDER_HELM") is not { Length: > 0 } helm) return;
        var dir = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        var disk = new OsFileSystem(dir, confineToBasePath: true);
        try
        {
            foreach (var file in fs.EnumerateFiles("dist/chart", "*", SearchOption.AllDirectories))
            {
                disk.WriteAllText(Path.GetRelativePath(fs.GetCurrentDirectory(), fs.GetFullPath(file)), fs.ReadAllText(file));
            }

            var renderer = new External.DefaultExternalProcessRunner();
            var lintResult = renderer.Run(helm, "", ["lint", "dist/chart"], dir);
            Assert.True(lintResult.Succeeded, lintResult.StandardOutput + "\n" + lintResult.StandardError);

            var external = renderer.Run(helm, "", ["template", "demo", "dist/chart", "--set",
                "certManager.enabled=false,webhook.secretName=provided-tls,webhook.caBundle=Y2E="], dir);
            Assert.True(external.Succeeded, external.StandardError);
            var externalDocuments = UnstructuredObject.FromYamlDocuments(external.StandardOutput);
            Assert.DoesNotContain(externalDocuments, d => d.Kind is "Issuer" or "Certificate" or "Secret");
            var deployment = externalDocuments.Single(d => d.Kind == "Deployment");
            var managerContainer = ManifestAnalyzer.FindManagerContainer(deployment)!;
            Assert.Contains("--webhook-cert-path=" + certPath, external.StandardOutput);
            var mount = Assert.Single(managerContainer["volumeMounts"]!.AsArray())!;
            Assert.Equal(certPath, mount["mountPath"]!.ToString());
            Assert.Equal(volumeName, mount["name"]!.ToString());
            Assert.True(mount["readOnly"]!.GetValue<bool>());
            var volume = Assert.Single(deployment.GetNestedArray("spec", "template", "spec", "volumes")!);
            Assert.Equal(volumeName, volume!["name"]!.ToString());
            Assert.Equal("provided-tls", volume!["secret"]!["secretName"]!.ToString());

            foreach (var flags in new[] { "webhook.port=9444,metrics.port=8444", "webhook.enabled=false", "certManager.enabled=false", "metrics.enabled=false" })
            {
                var result = renderer.Run(helm, "", ["template", "demo", "dist/chart", "--set", flags], dir);
                Assert.True(result.Succeeded, result.StandardError);
                var rendered = result.StandardOutput;
                var documents = KubeMachinery.Schema.UnstructuredObject.FromYamlDocuments(rendered);
                var container = ManifestAnalyzer.FindManagerContainer(documents.Single(d => d.Kind == "Deployment"));
                Assert.Equal("manager", container!["name"]!.GetValue<string>());
                Assert.Contains("literal {{ missing.call }}", rendered);
                if (flags is "webhook.enabled=false" or "certManager.enabled=false")
                {
                    Assert.Contains("--webhook-port=-1", rendered);
                    Assert.DoesNotContain(volumeName, rendered);
                    Assert.DoesNotContain(certPath, rendered);
                    Assert.DoesNotContain(documents, d => d.Kind is "Certificate" or "Secret");
                    if (flags == "certManager.enabled=false")
                    {
                        Assert.DoesNotContain(documents, d => d.Kind == "Issuer");
                    }
                    else
                    {
                        Assert.Contains(documents, d => d.Kind == "Issuer");
                    }
                    Assert.DoesNotContain("conversion:", rendered);
                    Assert.DoesNotContain("kind: ValidatingWebhookConfiguration", rendered);
                }
                else if (flags == "metrics.enabled=false")
                {
                    Assert.Contains("--metrics-bind-address=0", rendered);
                    Assert.DoesNotContain("containerPort: 8443", rendered);
                    Assert.DoesNotContain("kind: ServiceMonitor", rendered);
                }
                else
                {
                    var managedMount = Assert.Single(container!["volumeMounts"]!.AsArray())!;
                    Assert.Equal(volumeName, managedMount["name"]!.ToString());
                    Assert.Equal(certPath, managedMount["mountPath"]!.ToString());
                    var managedVolume = Assert.Single(documents.Single(d => d.Kind == "Deployment")
                        .GetNestedArray("spec", "template", "spec", "volumes")!)!;
                    Assert.Equal(volumeName, managedVolume["name"]!.ToString());
                    Assert.Equal(documents.Single(d => d.Kind == "Certificate").GetNestedString("spec", "secretName"),
                        managedVolume["secret"]!["secretName"]!.ToString());
                    Assert.Contains("--webhook-port=9444", rendered);
                    Assert.Contains("containerPort: 9444", rendered);
                    Assert.Contains("targetPort: 9444", rendered);
                    Assert.Contains("--metrics-bind-address=:8444", rendered);
                    Assert.Contains("containerPort: 8444", rendered);
                }
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void WebhookTls_RenderedChartSwitchesAllClientsAndManagerTogether()
    {
        // No webhook volume or cert-path in the input. Exercise the external-only fallback.
        var manifest = SampleInstallYaml + "\n---\n" + """
            apiVersion: admissionregistration.k8s.io/v1
            kind: MutatingWebhookConfiguration
            metadata:
              name: demo-op-mutating-webhook-configuration
              annotations:
                cert-manager.io/inject-ca-from: demo-op-system/demo-op-serving-cert
                example.org/keep: retained
            webhooks:
            - name: first.example.org
              clientConfig:
                service: {name: demo-op-webhook-service, namespace: demo-op-system, path: /one}
                caBundle: b2xk
            - name: second.example.org
              clientConfig:
                service: {name: demo-op-webhook-service, namespace: demo-op-system, path: /two}
            - name: remote.example.org
              clientConfig: {url: "https://remote.example.org", caBundle: cmVtb3Rl}
            ---
            apiVersion: networking.k8s.io/v1
            kind: NetworkPolicy
            metadata: {name: demo-op-allow-webhook-traffic, namespace: demo-op-system}
            spec:
              ingress:
              - ports: [{port: 9443, protocol: TCP}]
            """;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var fs = new OsFileSystem(dir.FullName, confineToBasePath: true);
            fs.WriteAllText("dist/install.yaml", manifest);
            ScaffoldChart(fs);
            var helper = fs.ReadAllText("dist/chart/templates/_cubebuilder-webhook.tpl");
            Assert.Contains("webhook.secretName", helper);
            Assert.Contains("webhook.caBundle", helper);
            var manager = fs.ReadAllText(Assert.Single(fs.EnumerateFiles("dist/chart/templates/manager")));
            Assert.Contains("{{ .Values.webhook.secretName | quote }}", manager);
            var crd = fs.ReadAllText(Assert.Single(fs.EnumerateFiles("dist/chart/templates/crd")));
            Assert.Contains("caBundle: {{ .Values.webhook.caBundle | quote }}", crd);

            if (Environment.GetEnvironmentVariable("CUBEBUILDER_HELM") is not { Length: > 0 } helm) return;
            var runner = new External.DefaultExternalProcessRunner();
            string Render(string flags, string? error = null)
            {
                var result = runner.Run(helm, "", ["template", "demo", "dist/chart", "--namespace", "prod", "--set", flags], dir.FullName);
                if (error is null) Assert.True(result.Succeeded, result.StandardError);
                else
                {
                    Assert.False(result.Succeeded);
                    Assert.Contains(error, result.StandardError);
                }
                return result.StandardOutput;
            }

            const string tls = "webhook.secretName=existing-tls,webhook.caBundle=Y2E=";
            const string external = "certManager.enabled=false," + tls;
            var output = Render(external + ",webhook.port=9555");
            var docs = UnstructuredObject.FromYamlDocuments(output);
            UnstructuredObject Resource(string kind) => docs.Single(d => d.Kind == kind);
            Assert.DoesNotContain(docs, d => d.Kind is "Issuer" or "Certificate" or "Secret");
            Assert.DoesNotContain("cert-manager.io/inject-", output);
            Assert.Contains("--webhook-port=9555", output);
            Assert.Contains("containerPort: 9555", output);
            Assert.Contains("--webhook-cert-path=/tmp/k8s-webhook-server/serving-certs", output);
            var pod = Resource("Deployment").GetNestedObject("spec", "template", "spec")!;
            var mount = ManifestAnalyzer.FindManagerContainer(Resource("Deployment"))!["volumeMounts"]![0]!;
            Assert.Equal("/tmp/k8s-webhook-server/serving-certs", mount["mountPath"]!.ToString());
            Assert.True(mount["readOnly"]!.GetValue<bool>());
            Assert.Equal(mount["name"]!.ToString(), pod["volumes"]![0]!["name"]!.ToString());
            Assert.Equal("existing-tls", pod["volumes"]![0]!["secret"]!["secretName"]!.ToString());
            var service = docs.Single(d => d.Kind == "Service" && d.Name.EndsWith("-webhook-service", StringComparison.Ordinal));
            Assert.Equal("9555", service.GetNestedArray("spec", "ports")![0]!["targetPort"]!.ToString());
            Assert.Contains(docs, d => d.Kind == "NetworkPolicy" && d.Name.EndsWith("allow-webhook-traffic", StringComparison.Ordinal));
            var mutating = Resource("MutatingWebhookConfiguration");
            Assert.Equal("retained", mutating.Annotations["example.org/keep"]);
            var entries = mutating.GetNestedArray("webhooks")!;
            Assert.Equal("cmVtb3Rl", entries[2]!["clientConfig"]!["caBundle"]!.ToString());
            foreach (var client in new System.Text.Json.Nodes.JsonNode?[]
            {
                entries[0]!["clientConfig"], entries[1]!["clientConfig"],
                Resource("ValidatingWebhookConfiguration").GetNestedArray("webhooks")![0]!["clientConfig"],
                Resource("CustomResourceDefinition").GetNestedObject("spec", "conversion", "webhook", "clientConfig")
            })
            {
                Assert.Equal("Y2E=", client!["caBundle"]!.ToString());
                Assert.Equal(service.Name, client["service"]!["name"]!.ToString());
                Assert.Equal("prod", client["service"]!["namespace"]!.ToString());
            }

            var managed = Render(tls);
            Assert.Contains("kind: Certificate", managed);
            Assert.Contains("kind: Issuer", managed);
            Assert.Contains("caBundle: b2xk", managed);
            Assert.DoesNotContain("Y2E=", managed);
            Assert.DoesNotContain("existing-tls", managed);
            var managedDocs = UnstructuredObject.FromYamlDocuments(managed);
            var certificate = managedDocs.Single(d => d.Kind == "Certificate");
            foreach (var kind in new[] { "MutatingWebhookConfiguration", "ValidatingWebhookConfiguration", "CustomResourceDefinition" })
                Assert.Equal("prod/" + certificate.Name, managedDocs.Single(d => d.Kind == kind).Annotations["cert-manager.io/inject-ca-from"]);

            foreach (var flags in new[] { "certManager.enabled=false", external + ",webhook.enabled=false" })
            {
                var disabled = Render(flags);
                Assert.Contains("--webhook-port=-1", disabled);
                Assert.Contains("kind: CustomResourceDefinition", disabled);
                Assert.Contains("allow-metrics-traffic", disabled);
                foreach (var removed in new[] { "webhook-service", "allow-webhook-traffic", "WebhookConfiguration",
                             "conversion:", "inject-ca", "webhook-certs", "--webhook-cert-", "containerPort: 9443", "existing-tls", "Y2E=" })
                    Assert.DoesNotContain(removed, disabled);
            }

            Render("certManager.enabled=false,webhook.secretName=only-secret", "webhook.caBundle");
            Render("certManager.enabled=false,webhook.caBundle=Y2E=", "webhook.secretName");
            Render(external + ",webhook.secretName=Invalid_Name", "webhook.secretName");
            Render(external + ",webhook.caBundle=bad!", "webhook.caBundle");

            // Simulate an upgrade that preserves a values file predating external TLS.
            const string valuesPath = "dist/chart/values.yaml";
            var legacy = fs.ReadAllText(valuesPath).ReplaceLineEndings("\n")
                .Replace("  secretName: \"\"", "")
                .Replace("  caBundle: \"\"", "");
            fs.WriteAllText(valuesPath, legacy);
            ScaffoldChart(fs);
            Assert.Equal(legacy, fs.ReadAllText(valuesPath));
            Assert.Contains("--webhook-port=-1", Render("certManager.enabled=false"));
            Assert.Contains("kind: Certificate", Render("certManager.enabled=true"));
            Assert.Contains("existing-tls", Render(external));
            Render("certManager.enabled=false,webhook.secretName=only-secret", "webhook.caBundle");

            foreach (var key in new[] { "secretName", "caBundle" })
            {
                foreach (var value in new[] { "false", "0", "[]", "{}" })
                {
                    fs.WriteAllText(valuesPath, legacy.Replace("webhook:\n", $"webhook:\n  {key}: {value}\n"));
                    Render("certManager.enabled=false", "must be strings");
                }
            }
            // Managed and explicitly disabled modes ignore invalid external values.
            fs.WriteAllText(valuesPath, legacy.Replace("webhook:\n", "webhook:\n  secretName: false\n  caBundle: []\n"));
            Assert.Contains("--webhook-port=-1", Render("webhook.enabled=false,certManager.enabled=false"));
            Assert.Contains("kind: Certificate", Render("certManager.enabled=true"));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void Edit_AutoBundlesFromConfigDefault_RefreshesOnCrdAndWebhookAdditions_AndUpdatesMakefileIdempotently()
    {
        var fs = new InMemoryFileSystem("/workspace/demo-op");
        var config = new ConfigV3 { Domain = "acme.io", ProjectName = "demo-op" };

        // Scaffold baseline C# + Kustomize project (NO pre-existing dist/install.yaml)
        var csharpInit = new Cubebuilder.Plugins.CSharp.V1.CSharpV1Plugin().GetInitSubcommand();
        var csFlags = new PluginFlagSet();
        csharpInit.BindFlags(csFlags);
        csFlags.SetValue("domain", "acme.io");
        csFlags.SetValue("project-name", "demo-op");
        csFlags.SetValue("skip-dotnet-version-check", true);
        csharpInit.InjectConfig(config);
        csharpInit.PreScaffold(fs);
        csharpInit.Scaffold(fs);

        var kustInit = new Cubebuilder.Plugins.Common.Kustomize.V2.KustomizeV2Plugin().GetInitSubcommand();
        var kFlags = new PluginFlagSet();
        kustInit.BindFlags(kFlags);
        kFlags.SetValue("domain", "acme.io");
        kFlags.SetValue("project-name", "demo-op");
        kustInit.InjectConfig(config);
        kustInit.PreScaffold(fs);
        kustInit.Scaffold(fs);

        Assert.False(fs.FileExists("dist/install.yaml"));

        // First Helm edit auto-bundles dist/install.yaml from config/default/
        var helm1 = new HelmV2AlphaPlugin().GetEditSubcommand();
        helm1.InjectConfig(config);
        helm1.Scaffold(fs);

        Assert.True(fs.FileExists("dist/install.yaml"));
        Assert.True(fs.FileExists("dist/chart/Chart.yaml"));
        Assert.True(fs.FileExists("dist/chart/templates/NOTES.txt"));
        Assert.Single(fs.EnumerateFiles("dist/chart/templates/manager"));
        Assert.Single(fs.EnumerateFiles("dist/chart/templates/metrics"));
        Assert.False(fs.DirectoryExists("dist/chart/templates/crd"));
        Assert.False(fs.DirectoryExists("dist/chart/templates/webhook"));

        // Verify Makefile received Helm targets
        var makefile1 = fs.ReadAllText("Makefile");
        Assert.Contains("##@ Helm Deployment", makefile1);
        Assert.Contains(".PHONY: helm-lint", makefile1);
        Assert.Contains("\n\t$(HELM) lint $(HELM_CHART_DIR)", makefile1);
        Assert.Contains("\n\t\t--create-namespace", makefile1);
        Assert.Contains(".PHONY: helm-template", makefile1);
        Assert.Contains(".PHONY: helm-deploy", makefile1);
        Assert.Contains(".PHONY: helm-uninstall", makefile1);

        // Now add a CRD + admission webhook and re-run helm/v2-alpha
        var resource = new Resource
        {
            Gvk = new Gvk("apps", "acme.io", "v1alpha1", "Widget"),
            Plural = "widgets",
            Api = new ResourceApi { CrdVersion = "v1", Namespaced = true },
            Webhooks = new ResourceWebhooks { Defaulting = true, Validation = true, WebhookVersion = "v1" }
        };
        var kustApi = new Cubebuilder.Plugins.Common.Kustomize.V2.KustomizeV2Plugin().GetCreateApiSubcommand();
        kustApi.InjectConfig(config);
        kustApi.InjectResource(resource);
        kustApi.Scaffold(fs);

        fs.WriteAllText("config/crd/bases/apps.acme.io_widgets.yaml", """
            apiVersion: apiextensions.k8s.io/v1
            kind: CustomResourceDefinition
            metadata:
              name: widgets.apps.acme.io
            spec:
              group: apps.acme.io
              names:
                kind: Widget
                plural: widgets
              scope: Namespaced
            """);

        var kustWebhook = new Cubebuilder.Plugins.Common.Kustomize.V2.KustomizeV2Plugin().GetCreateWebhookSubcommand();
        kustWebhook.InjectConfig(config);
        kustWebhook.InjectResource(resource);
        kustWebhook.Scaffold(fs);

        fs.WriteAllText("config/webhook/manifests.yaml", """
            apiVersion: admissionregistration.k8s.io/v1
            kind: ValidatingWebhookConfiguration
            metadata:
              name: validating-webhook-configuration
            webhooks:
            - name: vwidget.kb.io
              clientConfig:
                service:
                  name: webhook-service
                  namespace: system
                  path: /validate-apps-acme-io-v1alpha1-widget
            """);

        var helm2 = new HelmV2AlphaPlugin().GetEditSubcommand();
        helm2.InjectConfig(config);
        helm2.Scaffold(fs);

        // Bundled dist/install.yaml and derived chart templates now include CRD, Webhook, and cert-manager
        var bundledInstall = fs.ReadAllText("dist/install.yaml");
        Assert.Contains("name: demo-op-controller-manager", bundledInstall);
        Assert.Contains("namespace: demo-op-system", bundledInstall);
        Assert.Contains("cert-manager.io/inject-ca-from: demo-op-system/demo-op-serving-cert", bundledInstall);
        Assert.Contains("demo-op-webhook-service.demo-op-system.svc", bundledInstall);
        Assert.Contains("--webhook-port=9443", bundledInstall);

        Assert.Single(fs.EnumerateFiles("dist/chart/templates/crd"));
        Assert.Equal(2, fs.EnumerateFiles("dist/chart/templates/webhook").Count());
        Assert.Equal(3, fs.EnumerateFiles("dist/chart/templates/cert-manager").Count());

        // Verify Certificate secretName matches manager Deployment volume secretName
        var webhookCertTpl = fs.EnumerateFiles("dist/chart/templates/cert-manager")
            .Select(fs.ReadAllText)
            .Single(t => t.Contains("kind: Certificate") && t.Contains("webhook-server-cert"));
        var managerTpl = fs.ReadAllText(fs.EnumerateFiles("dist/chart/templates/manager").Single());
        const string expectedSecretExpr = "secretName: {{ include \"demo-op.resourceName\" (dict \"suffix\" \"webhook-server-cert\" \"context\" $) }}";
        Assert.Contains(expectedSecretExpr, webhookCertTpl);
        Assert.Contains(expectedSecretExpr, managerTpl);
        Assert.Contains("name: {{ include \"demo-op.resourceName\" (dict \"suffix\" \"selfsigned-issuer\" \"context\" $) }}", webhookCertTpl);

        // Verify Makefile Helm targets were NOT duplicated on second run
        var makefile2 = fs.ReadAllText("Makefile");
        Assert.Equal(1, makefile2.Split(".PHONY: helm-deploy").Length - 1);
        Assert.Equal(1, makefile2.Split("##@ Helm Deployment").Length - 1);

        // If helm is available, lint and render the auto-bundled chart (with --force values updated to enable webhooks)
        if (Environment.GetEnvironmentVariable("CUBEBUILDER_HELM") is { Length: > 0 } helm)
        {
            var helmForce = new HelmV2AlphaPlugin().GetEditSubcommand();
            var fFlags = new PluginFlagSet();
            helmForce.BindFlags(fFlags);
            fFlags.SetValue("force", true);
            helmForce.InjectConfig(config);
            helmForce.Scaffold(fs);

            var dir = Path.Combine(Path.GetTempPath(), $"cubebuilder-helm-bundle-{Guid.NewGuid():N}");
            var disk = new OsFileSystem(dir, confineToBasePath: true);
            try
            {
                foreach (var file in fs.EnumerateFiles("dist/chart", "*", SearchOption.AllDirectories))
                {
                    disk.WriteAllText(Path.GetRelativePath(fs.GetCurrentDirectory(), fs.GetFullPath(file)), fs.ReadAllText(file));
                }

                var runner = new External.DefaultExternalProcessRunner();
                var lint = runner.Run(helm, "", ["lint", "dist/chart"], dir);
                Assert.True(lint.Succeeded, lint.StandardOutput + "\n" + lint.StandardError);
                var rendered = runner.Run(helm, "", ["template", "myrel", "dist/chart", "--namespace", "prod-ns"], dir);
                Assert.True(rendered.Succeeded, rendered.StandardOutput + "\n" + rendered.StandardError);
                var docs = KubeMachinery.Schema.UnstructuredObject.FromYamlDocuments(rendered.StandardOutput);
                Assert.Contains(docs, d => d.Kind == "Deployment" && d.Namespace == "prod-ns");
                Assert.Contains(docs, d => d.Kind == "CustomResourceDefinition" && string.IsNullOrEmpty(d.Namespace));
                Assert.Contains(docs, d => d.Kind == "ValidatingWebhookConfiguration" && string.IsNullOrEmpty(d.Namespace));
                Assert.Contains(docs, d => d.Kind == "Certificate" && d.Namespace == "prod-ns");
            }
            finally
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void DeletedCertManagerConfiguration_PreventsRefresh()
    {
        var fs = new InMemoryFileSystem();
        fs.WriteAllText("config/default/kustomization.yaml", "resources: [../certmanager]");
        fs.WriteAllText("config/certmanager/kustomization.yaml",
            "resources: [cert.yaml]\nconfigurations: [kustomizeconfig.yaml]");
        fs.WriteAllText("config/certmanager/cert.yaml", SampleInstallYaml);
        fs.WriteAllText("config/certmanager/kustomizeconfig.yaml",
            "nameReference: [{kind: Issuer, fieldSpecs: [{kind: Certificate, path: spec/issuerRef/name}]}]");
        ScaffoldChart(fs);
        fs.DeleteFile("config/certmanager/kustomizeconfig.yaml");
        AssertRefreshFails<FileNotFoundException>(fs);
    }

    private static void ScaffoldChart(IFileSystem fs)
    {
        var edit = new HelmV2AlphaPlugin().GetEditSubcommand();
        edit.InjectConfig(new ConfigV3 { ProjectName = "demo-op", Domain = "acme.io" });
        edit.Scaffold(fs);
    }

    [Theory]
    [InlineData("")]
    [InlineData("demo-op-")]
    public void ReferencesUseTheSameNamesAsTheirTargetsAndLiteralDataSurvives(string prefix)
    {
        var manifest = SampleInstallYaml
            .Replace("demo-op-selfsigned-issuer", prefix + "selfsigned-issuer")
            .Replace("demo-op-webhook-service", prefix + "webhook-service")
            .Replace("demo-op-manager-role", prefix + "manager-role")
            .Replace("  secretName: webhook-server-cert",
                $"  issuerRef: {{name: {prefix}selfsigned-issuer}}\n  secretName: {prefix}server-cert")
            .Replace("      containers:", $"      volumes:\n      - name: tls\n        secret: {{secretName: {prefix}server-cert}}\n      containers:")
            .Replace("      serverName:", $"      ca: {{secret: {{name: {prefix}server-cert, key: ca.crt}}}}\n" +
                $"      cert: {{secret: {{name: {prefix}server-cert, key: tls.crt}}}}\n" +
                $"      keySecret: {{name: {prefix}server-cert, key: tls.key}}\n      serverName:");
        manifest += "\n---\n" + $$"""
            apiVersion: v1
            kind: Secret
            metadata:
              name: {{prefix}}server-cert
              namespace: demo-op-system
            ---
            apiVersion: v1
            kind: ConfigMap
            metadata:
              name: demo-op-config
              namespace: demo-op-system
            data:
              sample: __HELM_TOK_0__
              namespace: __HELM_RELEASE_NAMESPACE__
              ports: __HELM_WEBHOOK_PORT__
              conditional: __HELM_ITEM_0__
              account: __HELM_SERVICE_ACCOUNT_NAME__
            """;

        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var fs = new OsFileSystem(dir.FullName, confineToBasePath: true);
            fs.WriteAllText("dist/install.yaml", manifest);
            ScaffoldChart(fs);
            string Template(string category, string kind) => fs.EnumerateFiles($"dist/chart/templates/{category}")
                .Select(fs.ReadAllText).Single(text => text.Contains($"kind: {kind}\n", StringComparison.Ordinal));
            var issuerName = Template("cert-manager", "Issuer").Split('\n')
                .Single(line => line.StartsWith("  name:", StringComparison.Ordinal)).Trim();
            if (prefix.Length == 0) Assert.Equal("name: selfsigned-issuer", issuerName);
            else Assert.Contains("demo-op.resourceName", issuerName);
            Assert.Contains("issuerRef:\n    " + issuerName, Template("cert-manager", "Certificate"));
            var config = Template("extras", "ConfigMap");
            foreach (var token in new[] { "__HELM_TOK_0__", "__HELM_RELEASE_NAMESPACE__", "__HELM_WEBHOOK_PORT__",
                         "__HELM_ITEM_0__", "__HELM_SERVICE_ACCOUNT_NAME__" })
                Assert.Contains(token, config);

            if (Environment.GetEnvironmentVariable("CUBEBUILDER_HELM") is not { Length: > 0 } helm) return;
            var runner = new External.DefaultExternalProcessRunner();
            var rendered = runner.Run(helm, "", ["template", "myrelease", "dist/chart", "--namespace", "prod"], dir.FullName);
            Assert.True(rendered.Succeeded, rendered.StandardError);
            var documents = UnstructuredObject.FromYamlDocuments(rendered.StandardOutput);
            UnstructuredObject Resource(string kind) => documents.Single(d => d.Kind == kind);
            var certificate = Resource("Certificate");
            Assert.Equal(Resource("Issuer").Name, certificate.GetNestedString("spec", "issuerRef", "name"));
            var secret = Resource("Secret").Name;
            Assert.Equal(secret, certificate.GetNestedString("spec", "secretName"));
            var pod = Resource("Deployment").GetNestedObject("spec", "template", "spec")!;
            Assert.Equal(secret, pod["volumes"]![0]!["secret"]!["secretName"]!.ToString());
            var account = Resource("ServiceAccount").Name;
            Assert.Equal(account, pod["serviceAccountName"]!.ToString());
            var binding = Resource("ClusterRoleBinding");
            Assert.Equal(Resource("ClusterRole").Name, binding.GetNestedString("roleRef", "name"));
            Assert.Equal(account, binding.GetNestedArray("subjects")![0]!["name"]!.ToString());
            var webhook = Resource("ValidatingWebhookConfiguration");
            var services = documents.Where(d => d.Kind == "Service").ToList();
            var webhookService = services.Single(d => d.Name.EndsWith("webhook-service", StringComparison.Ordinal));
            Assert.Equal(webhookService.Name, webhook.GetNestedArray("webhooks")![0]!["clientConfig"]!["service"]!["name"]!.ToString());
            Assert.Equal("prod/" + certificate.Name, webhook.Annotations["cert-manager.io/inject-ca-from"]);
            Assert.Equal(webhookService.Name + ".prod.svc", certificate.GetNestedArray("spec", "dnsNames")![0]!.ToString());
            var tls = Resource("ServiceMonitor").GetNestedArray("spec", "endpoints")![0]!["tlsConfig"]!;
            Assert.Equal(secret, tls["ca"]!["secret"]!["name"]!.ToString());
            Assert.Equal(secret, tls["cert"]!["secret"]!["name"]!.ToString());
            Assert.Equal(secret, tls["keySecret"]!["name"]!.ToString());
            var metrics = services.Single(d => d.Name.EndsWith("metrics-service", StringComparison.Ordinal));
            Assert.Equal(metrics.Name + ".prod.svc", tls["serverName"]!.ToString());
            Assert.Equal("__HELM_TOK_0__", Resource("ConfigMap").GetNestedString("data", "sample"));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Theory]
    [InlineData("config/crd/bases/widgets.yaml")]
    [InlineData("config/crd/kustomization.yaml")]
    [InlineData("config/default/manager.yaml")]
    [InlineData("config/default/patch.yaml")]
    [InlineData("config/crd/patch.yaml")]
    [InlineData("config/crd")]
    public void MissingInput_PreservesEntireExistingBundleAndChart(string missing)
    {
        var fs = new InMemoryFileSystem();
        fs.WriteAllText("config/default/kustomization.yaml", """
            resources: [manager.yaml, ../crd]
            patches:
            - path: patch.yaml
            """);
        fs.WriteAllText("config/default/manager.yaml", SampleInstallYaml);
        fs.WriteAllText("config/default/patch.yaml", "apiVersion: apps/v1\nkind: Deployment\nmetadata: {name: demo-op-controller-manager, namespace: demo-op-system}\nspec: {replicas: 3}");
        fs.WriteAllText("config/crd/kustomization.yaml", """
            resources: [bases/widgets.yaml]
            patchesStrategicMerge: [patch.yaml]
            """);
        fs.WriteAllText("config/crd/bases/widgets.yaml", """
            apiVersion: apiextensions.k8s.io/v1
            kind: CustomResourceDefinition
            metadata: {name: others.apps.acme.io}
            """);
        fs.WriteAllText("config/crd/patch.yaml", "apiVersion: apiextensions.k8s.io/v1\nkind: CustomResourceDefinition\nmetadata: {name: others.apps.acme.io}\nspec: {scope: Namespaced}");
        ScaffoldChart(fs);
        fs.WriteAllText("dist/chart/templates/crd/other.yaml", "user content");
        var before = fs.EnumerateFiles("dist", "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, fs.ReadAllBytes);
        fs.WriteAllText("config/default/manager.yaml", SampleInstallYaml.Replace("replicas: 2", "replicas: 9"));
        if (fs.DirectoryExists(missing)) fs.DeleteDirectory(missing, recursive: true);
        else fs.DeleteFile(missing);

        var error = Assert.Throws<FileNotFoundException>(() => ScaffoldChart(fs));
        Assert.Contains(missing.Replace("/kustomization.yaml", ""), error.Message);
        Assert.Equal(before.Keys.Order(), fs.EnumerateFiles("dist", "*", SearchOption.AllDirectories).Order());
        foreach (var (path, bytes) in before) Assert.Equal(bytes, fs.ReadAllBytes(path));
    }

    [Fact]
    public void WorkspaceControllerGen_RunsBeforeBundlingAndFailurePreservesChart()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var fs = new OsFileSystem(dir.FullName, confineToBasePath: true);
            fs.WriteAllText("config/default/kustomization.yaml", "resources: [generated.yaml]");
            fs.WriteAllText("bin/controller-gen", """
                #!/bin/sh
                set -eu
                printf '%s\n' "$@" > arguments
                echo 'apiVersion: v1
                kind: ConfigMap
                metadata: {name: generated}' > config/default/generated.yaml
                """);
            fs.SetExecutable("bin/controller-gen");
            ScaffoldChart(fs);
            var args = fs.ReadAllText("arguments").Split('\n');
            foreach (var arg in new[] { "crd", "rbac:roleName=manager-role", "webhook", "paths=./..." })
                Assert.Contains(arg, args);
            var bundle = fs.ReadAllText("dist/install.yaml");
            Assert.Contains("name: generated", bundle);
            var template = Assert.Single(fs.EnumerateFiles("dist/chart/templates/extras"));
            var content = fs.ReadAllText(template);
            fs.WriteAllText("bin/controller-gen", "#!/bin/sh\necho 'generation failed' >&2\nexit 1\n");
            fs.SetExecutable("bin/controller-gen");
            Assert.Contains("generation failed", Assert.Throws<InvalidOperationException>(() => ScaffoldChart(fs)).Message);
            Assert.Equal(bundle, fs.ReadAllText("dist/install.yaml"));
            Assert.Equal(content, fs.ReadAllText(template));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void ExternalKustomize_CannotMaskAMissingNestedPatch()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var fs = new OsFileSystem(dir.FullName, confineToBasePath: true);
            fs.WriteAllText("config/default/kustomization.yaml", "resources: [../base]");
            fs.WriteAllText("config/base/kustomization.yaml", "resources: [map.yaml]\npatches: [{path: patch.yaml}]");
            fs.WriteAllText("config/base/map.yaml", "apiVersion: v1\nkind: ConfigMap\nmetadata: {name: local}");
            fs.WriteAllText("config/base/patch.yaml", "kind: ConfigMap\nmetadata: {name: local}");
            fs.WriteAllText("bin/controller-gen", "#!/bin/sh\nexit 0\n");
            fs.SetExecutable("bin/controller-gen");
            fs.WriteAllText("bin/kustomize", """
                #!/bin/sh
                set -eu
                test "$1" = build
                test "$2" = config/default
                echo 'apiVersion: v1
                kind: ConfigMap
                metadata: {name: external}'
                """);
            fs.SetExecutable("bin/kustomize");
            ScaffoldChart(fs);
            var bundle = fs.ReadAllText("dist/install.yaml");
            Assert.Contains("name: external", bundle);
            var template = Assert.Single(fs.EnumerateFiles("dist/chart/templates/extras"));
            var content = fs.ReadAllText(template);
            fs.DeleteFile("config/base/patch.yaml");
            Assert.Throws<FileNotFoundException>(() => ScaffoldChart(fs));
            Assert.Equal(bundle, fs.ReadAllText("dist/install.yaml"));
            Assert.Equal(content, fs.ReadAllText(template));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void StrategicMerge_MergesPodListsAndHonorsReplaceAndDelete()
    {
        var fs = new InMemoryFileSystem();
        fs.WriteAllText("config/default/kustomization.yaml", """
            resources: [manager.yaml]
            patches: [{path: patch.yaml}]
            """);
        fs.WriteAllText("config/default/manager.yaml", """
            apiVersion: apps/v1
            kind: Deployment
            metadata:
              name: demo-op-controller-manager
              annotations: {old: stale}
              labels: {remove: obsolete, keep: retained}
            spec:
              template:
                spec:
                  imagePullSecrets: [{name: existing}]
                  hostAliases: [{ip: 127.0.0.1, hostnames: [old]}]
                  initContainers: [{name: init, image: init:v1}]
                  ephemeralContainers: [{name: debug, image: debug:v1}]
                  volumes:
                  - {name: shared, emptyDir: {}}
                  - {name: remove, emptyDir: {}}
                  containers:
                  - name: manager
                    image: controller:v1
                    command: [/manager]
                    args: [--old]
                    livenessProbe: {tcpSocket: {port: 8081}}
                    resources: {limits: {cpu: 500m}}
                    env: [{name: KEEP, value: retained}, {name: CHANGE, value: old}, {name: REMOVE, value: stale}]
                    ports: [{containerPort: 9090, name: tcp}, {containerPort: 9090, protocol: UDP, name: udp}]
                    volumeMounts: [{name: shared, mountPath: /tmp, readOnly: true}]
                    volumeDevices: [{name: device, devicePath: /dev/test}]
                  - {name: sidecar, image: sidecar:v1}
                  - {name: remove, image: old:v1}
            """);
        fs.WriteAllText("config/default/patch.yaml", """
            apiVersion: apps/v1
            kind: Deployment
            metadata:
              name: demo-op-controller-manager
              annotations: {$patch: replace, new: current}
              labels: {remove: {$patch: delete}}
            spec:
              template:
                spec:
                  imagePullSecrets: [{name: added}]
                  hostAliases: [{ip: 127.0.0.1, hostnames: [current]}]
                  initContainers: [{name: init, args: [--setup]}]
                  ephemeralContainers: [{name: debug, args: [--debug]}]
                  volumes:
                  - {name: remove, $patch: delete}
                  - {name: added, emptyDir: {}}
                  containers:
                  - name: manager
                    args: [{$patch: replace}, --new]
                    env:
                    - {name: CHANGE, value: current}
                    - {name: REMOVE, $patch: delete}
                    - {name: DEMO, value: example}
                    ports: [{containerPort: 9090, protocol: TCP, name: updated}]
                    volumeMounts: [{name: added, mountPath: /tmp}, {name: shared, mountPath: /shared}]
                    volumeDevices: [{name: other, devicePath: /dev/test}]
                  - {name: remove, $patch: delete}
            """);
        ScaffoldChart(fs);
        var yaml = fs.ReadAllText("dist/install.yaml");
        Assert.DoesNotContain("$patch", yaml);
        var deployment = Assert.Single(UnstructuredObject.FromYamlDocuments(yaml));
        Assert.Equal("current", Assert.Single(deployment.Annotations).Value);
        Assert.Equal("retained", Assert.Single(deployment.Labels).Value);
        var pod = deployment.GetNestedObject("spec", "template", "spec")!;
        Assert.Equal(2, pod["imagePullSecrets"]!.AsArray().Count);
        Assert.Equal("current", Assert.Single(pod["hostAliases"]!.AsArray())!["hostnames"]![0]!.ToString());
        Assert.Equal("init:v1", Assert.Single(pod["initContainers"]!.AsArray())!["image"]!.ToString());
        Assert.Equal("debug:v1", Assert.Single(pod["ephemeralContainers"]!.AsArray())!["image"]!.ToString());
        Assert.Equal(["shared", "added"], pod["volumes"]!.AsArray().Select(v => v!["name"]!.ToString()));
        Assert.Equal(2, pod["containers"]!.AsArray().Count);
        Assert.Equal("sidecar:v1", pod["containers"]![1]!["image"]!.ToString());
        var manager = ManifestAnalyzer.FindManagerContainer(deployment)!;
        Assert.Equal("controller:v1", manager["image"]!.ToString());
        Assert.Equal("/manager", manager["command"]![0]!.ToString());
        Assert.Equal("8081", manager["livenessProbe"]!["tcpSocket"]!["port"]!.ToString());
        Assert.Equal("500m", manager["resources"]!["limits"]!["cpu"]!.ToString());
        Assert.Equal("--new", Assert.Single(manager["args"]!.AsArray())!.ToString());
        Assert.Equal(["KEEP=retained", "CHANGE=current", "DEMO=example"],
            manager["env"]!.AsArray().Select(v => $"{v!["name"]}={v["value"]}"));
        Assert.Equal(["updated", "udp"], manager["ports"]!.AsArray().Select(v => v!["name"]!.ToString()));
        Assert.Equal("other", Assert.Single(manager["volumeDevices"]!.AsArray())!["name"]!.ToString());
        Assert.Equal(2, manager["volumeMounts"]!.AsArray().Count);
        Assert.True(manager["volumeMounts"]![0]!["readOnly"]!.GetValue<bool>());
        Assert.Equal("added", manager["volumeMounts"]![0]!["name"]!.ToString());

        fs.WriteAllText("config/default/patch.yaml", """
            apiVersion: apps/v1
            kind: Deployment
            metadata: {name: demo-op-controller-manager}
            spec:
              template:
                spec:
                  containers:
                  - $patch: replace
                  - {name: manager, image: replacement:v2}
            """);
        ScaffoldChart(fs);
        var replaced = Assert.Single(UnstructuredObject.FromYamlDocuments(fs.ReadAllText("dist/install.yaml")));
        var only = Assert.Single(replaced.GetNestedArray("spec", "template", "spec", "containers")!);
        Assert.Equal("replacement:v2", only!["image"]!.ToString());
        Assert.Null(only["env"]);
    }

    [Fact]
    public void Edit_CustomMissingManifestsPath_ThrowsEvenWhenConfigDefaultExists()
    {
        var fs = new InMemoryFileSystem("/workspace/demo-op");
        var config = new ConfigV3 { Domain = "acme.io", ProjectName = "demo-op" };
        var kustInit = new Cubebuilder.Plugins.Common.Kustomize.V2.KustomizeV2Plugin().GetInitSubcommand();
        var kFlags = new PluginFlagSet();
        kustInit.BindFlags(kFlags);
        kFlags.SetValue("domain", "acme.io");
        kFlags.SetValue("project-name", "demo-op");
        kustInit.InjectConfig(config);
        kustInit.Scaffold(fs);

        var helm = new HelmV2AlphaPlugin().GetEditSubcommand();
        var flags = new PluginFlagSet();
        helm.BindFlags(flags);
        flags.SetValue("manifests", "custom/does-not-exist.yaml");
        helm.InjectConfig(config);

        Assert.Throws<FileNotFoundException>(() => helm.Scaffold(fs));
    }

    [Fact]
    public void Edit_OsFileSystem_AutoBundlesWithoutKustomizeOnPath()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cubebuilder-helm-os-{Guid.NewGuid():N}");
        try
        {
            var fs = new OsFileSystem(tempDir, confineToBasePath: true);
            var config = new ConfigV3 { Domain = "acme.io", ProjectName = "os-op" };
            var kustInit = new Cubebuilder.Plugins.Common.Kustomize.V2.KustomizeV2Plugin().GetInitSubcommand();
            var kFlags = new PluginFlagSet();
            kustInit.BindFlags(kFlags);
            kFlags.SetValue("domain", "acme.io");
            kFlags.SetValue("project-name", "os-op");
            kustInit.InjectConfig(config);
            kustInit.Scaffold(fs);

            var helm = new HelmV2AlphaPlugin().GetEditSubcommand();
            helm.InjectConfig(config);
            helm.Scaffold(fs);

            Assert.True(fs.FileExists("dist/install.yaml"));
            Assert.True(fs.FileExists("dist/chart/Chart.yaml"));
            Assert.True(fs.FileExists("dist/chart/templates/NOTES.txt"));
            Assert.Single(fs.EnumerateFiles("dist/chart/templates/manager"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void HelmDeploy_PreservesRegistryPort()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var fs = new OsFileSystem(dir.FullName, confineToBasePath: true);
            fs.WriteAllText("Makefile", "IMG ?= controller:latest\n");
            fs.WriteAllText("dist/install.yaml", SampleInstallYaml);
            ScaffoldChart(fs);
            var result = new External.DefaultExternalProcessRunner().Run("make", "",
                ["helm-deploy", "IMG=registry.example:5000/team/controller:v2", "HELM=echo"], dir.FullName);
            Assert.True(result.Succeeded, result.StandardError);
            var output = result.StandardOutput.Trim().Split('\n')[^1].Split(' ');
            Assert.Contains("manager.image.repository=registry.example:5000/team/controller", output);
            Assert.Contains("manager.image.tag=v2", output);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    private static T AssertRefreshFails<T>(IFileSystem fs) where T : Exception
    {
        fs.WriteAllText("dist/chart/templates/extras/custom.yaml", "preserve me");
        var before = fs.EnumerateFiles("dist", "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, fs.ReadAllBytes);
        var exception = Assert.Throws<T>(() => ScaffoldChart(fs));
        Assert.Equal(before.Keys.Order(), fs.EnumerateFiles("dist", "*", SearchOption.AllDirectories).Order());
        foreach (var (path, bytes) in before) Assert.Equal(bytes, fs.ReadAllBytes(path));
        return exception;
    }

    [Theory]
    [InlineData("helmCharts: [{name: demo, valuesFile: missing}]")]
    [InlineData("helmCharts: [{name: demo, additionalValuesFiles: [missing]}]")]
    [InlineData("helmChartInflationGenerator: [{name: demo, values: missing}]")]
    [InlineData("bases: [missing]")]
    [InlineData("components: [missing]")]
    [InlineData("configurations: [missing]")]
    [InlineData("crds: [missing]")]
    [InlineData("generators: [missing]")]
    [InlineData("transformers: [missing]")]
    [InlineData("validators: [missing]")]
    [InlineData("openapi: {path: missing}")]
    [InlineData("patchesJson6902: [{path: missing, target: {kind: ConfigMap}}]")]
    [InlineData("configMapGenerator: [{name: map, files: [key=missing]}]")]
    [InlineData("configMapGenerator: [{name: map, envs: [missing]}]")]
    [InlineData("configMapGenerator: [{name: map, env: missing}]")]
    [InlineData("secretGenerator: [{name: data, files: [missing]}]")]
    [InlineData("secretGenerator: [{name: data, envs: [missing]}]")]
    [InlineData("secretGenerator: [{name: data, env: missing}]")]
    [InlineData("replacements: [{path: missing}]")]
    public void MissingDependency_PreventsRefresh(string directive)
    {
        var fs = new InMemoryFileSystem();
        fs.WriteAllText("config/default/kustomization.yaml", "resources: [../certmanager]");
        fs.WriteAllText("config/certmanager/kustomization.yaml", "resources: [cert.yaml]");
        fs.WriteAllText("config/certmanager/cert.yaml", SampleInstallYaml);
        ScaffoldChart(fs);
        fs.WriteAllText("config/certmanager/kustomization.yaml", "resources: [cert.yaml]\n" + directive);
        var error = AssertRefreshFails<FileNotFoundException>(fs);
        Assert.Contains("config/certmanager/missing", error.Message);
    }

    [Theory]
    [InlineData("components: [../component]")]
    [InlineData("generators: [plugin.yaml]")]
    [InlineData("transformers: [plugin.yaml]")]
    [InlineData("transformers: [../component]")]
    [InlineData("transformers: ['{apiVersion: builtin, kind: LabelTransformer, metadata: {name: labels}}']")]
    [InlineData("validators: [plugin.yaml]")]
    public void EmptyComponentOrUnsupportedDirective_PreventsRefresh(string directive)
    {
        var fs = new InMemoryFileSystem();
        fs.WriteAllText("config/default/kustomization.yaml", "resources: [manager.yaml]");
        fs.WriteAllText("config/default/manager.yaml", SampleInstallYaml);
        fs.WriteAllText("config/default/plugin.yaml", "kind: Plugin");
        fs.WriteAllText("config/component/kustomization.yaml", "kind: Component");
        ScaffoldChart(fs);
        fs.WriteAllText("config/default/kustomization.yaml", "resources: [manager.yaml]\n" + directive);
        AssertRefreshFails<InvalidOperationException>(fs);
    }

    [Fact]
    public void PatchSelectors_IntersectAndRespectTransformerOrder()
    {
        var fs = new InMemoryFileSystem();
        fs.WriteAllText("config/default/kustomization.yaml", """
            bases: [../base]
            labels: [{pairs: {layer: overlay}}]
            patchesStrategicMerge:
            - |
              apiVersion: v1
              kind: ConfigMap
              metadata: {name: map-a.one, namespace: team-0}
              data: {inline: applied}
            patches:
            - target:
                kind: Config(Map|List)
                version: v[12]
                name: 'map-[ab]\.one'
                namespace: team-.*
                labelSelector: 'app=a,app==a,app!=c,app in (a, b),tier notin (old, test),tier,!layer'
                annotationSelector: 'owner=ops,!disabled'
              patch: |
                data: {selected: applied}
            - target: {kind: ConfigMap, labelSelector: layer=overlay}
              patch: |
                data: {early: applied}
            patchesJson6902:
            - target: {kind: ConfigMap, labelSelector: layer=overlay}
              patch: |
                - {op: add, path: /data/late, value: applied}
            """);
        fs.WriteAllText("config/base/kustomization.yaml", "resources: [maps.yaml]");
        var names = new[] { "map-a.one", "map-b.one", "xmap-a.one", "map-a.onex", "map-aXone", "map-b.one", "map-a.one" };
        fs.WriteAllText("config/base/maps.yaml", string.Join("\n---\n", names.Select((name, i) =>
            $"apiVersion: v1\nkind: ConfigMap\nmetadata:\n  name: {name}\n  namespace: {(i == 6 ? "other" : "team-" + i)}\n" +
            $"  labels: {{app: {(i == 1 ? "b" : "a")}, tier: new}}\n  annotations: {{owner: {(i == 5 ? "dev" : "ops")}}}\ndata: {{}}")));
        ScaffoldChart(fs);
        var docs = UnstructuredObject.FromYamlDocuments(fs.ReadAllText("dist/install.yaml")).ToList();
        Assert.Equal(names.Length, docs.Count);
        Assert.Equal("applied", docs[0].GetNestedString("data", "inline"));
        Assert.Equal("team-0", Assert.Single(docs, d => d.GetNestedString("data", "selected") == "applied").Namespace);
        Assert.All(docs, d =>
        {
            Assert.Null(d.GetNestedString("data", "early"));
            Assert.Equal("applied", d.GetNestedString("data", "late"));
        });
    }

    [Theory]
    [InlineData("patchesJson6902: [{target: {kind: ConfigMap, name: settings}, path: patch.yaml}]", "op: add\npath: /data/bad\nvalue: bad")]
    [InlineData("patches: [{path: patch.yaml}]", "apiVersion: v1\nkind: ConfigMap\nmetadata: {name: missing}")]
    [InlineData("patchesStrategicMerge: [patch.yaml]", "apiVersion: v1\nkind: ConfigMap\nmetadata: {name: settings, namespace: other}")]
    [InlineData("replacements: [{source: {kind: Secret, name: missing}, targets: [{select: {kind: ConfigMap}}]}]", "")]
    [InlineData("replacements: [{source: {kind: ConfigMap, fieldPath: data.missing}, targets: [{select: {kind: ConfigMap}}]}]", "")]
    public void InvalidTransformer_PreservesBundleAndChart(string config, string patch)
    {
        var fs = PatchWorkspace(patch);
        fs.WriteAllText("config/default/kustomization.yaml", "resources: [map.yaml]\n" + config);
        AssertRefreshFails<InvalidOperationException>(fs);
    }

    [Theory]
    [InlineData("", "settings")]
    [InlineData(", options: {allowNameChange: false}", "settings")]
    [InlineData(", options: {allowNameChange: true}", "renamed")]
    public void MergePatch_OnlyRenamesWithPermission(string options, string name)
    {
        var fs = PatchWorkspace("apiVersion: v1\nkind: ConfigMap\nmetadata: {name: renamed}\ndata: {key: patched}");
        fs.WriteAllText("config/default/kustomization.yaml",
            "resources: [map.yaml]\npatches: [{target: {kind: ConfigMap}, path: patch.yaml" + options + "}]");
        ScaffoldChart(fs);
        var obj = UnstructuredObject.FromYaml(fs.ReadAllText("dist/install.yaml"));
        Assert.Equal(name, obj.Name);
        Assert.Equal("patched", obj.GetNestedString("data", "key"));
    }

    [Fact]
    public void ImagesAndLabels_UpdateEveryContainerWithoutChangingSelectors()
    {
        var fs = new InMemoryFileSystem();
        fs.WriteAllText("config/default/kustomization.yaml", """
            resources: [workloads.yaml]
            images: [{name: worker, newTag: v2}]
            labels: [{pairs: {team: ops}, includeTemplates: true}]
            """);
        const string pod = "{containers: [{image: worker:v1}], initContainers: [{image: worker:v1}], ephemeralContainers: [{image: worker:v1}]}";
        fs.WriteAllText("config/default/workloads.yaml", """
            apiVersion: apps/v1
            kind: Deployment
            metadata: {name: demo-op-worker}
            spec:
              template:
                spec: POD
            ---
            apiVersion: batch/v1
            kind: CronJob
            metadata: {name: demo-op-job}
            spec:
              jobTemplate:
                spec:
                  template:
                    spec: POD
            """.Replace("POD", pod));
        ScaffoldChart(fs);
        foreach (var obj in UnstructuredObject.FromYamlDocuments(fs.ReadAllText("dist/install.yaml")))
        {
            var spec = obj.Kind == "CronJob" ? obj.GetNestedObject("spec", "jobTemplate", "spec")! : obj.GetNestedObject("spec")!;
            Assert.Null(spec["selector"]);
            Assert.Equal("ops", spec["template"]!["metadata"]!["labels"]!["team"]!.ToString());
            foreach (var field in new[] { "containers", "initContainers", "ephemeralContainers" })
                Assert.Equal("worker:v2", spec["template"]!["spec"]![field]![0]!["image"]!.ToString());
        }
    }

    [Fact]
    public void MetricsCertificateWithoutWebhooks_InstallsCertManagerInCi()
    {
        var fs = new InMemoryFileSystem();
        fs.WriteAllText("dist/install.yaml", """
            apiVersion: cert-manager.io/v1
            kind: Certificate
            metadata: {name: demo-op-metrics-certs, namespace: demo-op-system}
            spec: {secretName: metrics-certs, issuerRef: {name: issuer}}
            """);
        ScaffoldChart(fs);
        Assert.Contains("certManager:\n  enabled: true", fs.ReadAllText("dist/chart/values.yaml"));
        Assert.Contains("helm install cert-manager", fs.ReadAllText(".github/workflows/test-chart.yml"));
    }

    [Fact]
    public void PodReferences_IgnoreResourcesOutsideWorkloadNamespace()
    {
        var fs = new InMemoryFileSystem();
        fs.WriteAllText("dist/install.yaml", """
            apiVersion: v1
            kind: ConfigMap
            metadata: {name: demo-op-settings, namespace: other}
            ---
            apiVersion: v1
            kind: Secret
            metadata: {name: demo-op-auth, namespace: other}
            ---
            apiVersion: apps/v1
            kind: Deployment
            metadata: {name: demo-op-controller-manager, namespace: demo-op-system}
            spec:
              template:
                spec:
                  volumes:
                  - {name: config, configMap: {name: demo-op-settings}}
                  - {name: auth, secret: {secretName: demo-op-auth}}
                  containers:
                  - name: manager
                    image: controller:latest
                    envFrom: [{secretRef: {name: demo-op-auth}}]
                    env: [{name: SETTING, valueFrom: {configMapKeyRef: {name: demo-op-settings, key: setting}}}]
            """);
        ScaffoldChart(fs);
        var manager = fs.ReadAllText(Assert.Single(fs.EnumerateFiles("dist/chart/templates/manager")));
        Assert.Contains("name: demo-op-settings", manager);
        Assert.Contains("secretName: demo-op-auth", manager);
        Assert.DoesNotContain("configMapKeyRef := dict", manager);
        Assert.DoesNotContain("secretKeyRef := dict", manager);
    }

    private static InMemoryFileSystem PatchWorkspace(string patch, string target = "kind: ConfigMap")
    {
        var fs = new InMemoryFileSystem();
        fs.WriteAllText("config/default/kustomization.yaml", "resources: [map.yaml]");
        fs.WriteAllText("config/default/map.yaml", """
            apiVersion: v1
            kind: ConfigMap
            metadata: {name: settings}
            data: {nested: {a: 1, b: [two, three]}, empty: null}
            """);
        ScaffoldChart(fs);
        fs.WriteAllText("config/default/kustomization.yaml",
            $"resources: [map.yaml]\npatches: [{{target: {{{target}}}, path: patch.yaml}}]");
        fs.WriteAllText("config/default/patch.yaml", patch);
        return fs;
    }

    [Theory]
    [InlineData("labelSelector: 'app in (a,b'")]
    [InlineData("annotationSelector: 'team===ops'")]
    [InlineData("labelSelector: 'app=a,,tier'")]
    [InlineData("labelSelector: '!!key'")]
    [InlineData("namespace: '['")]
    [InlineData("name: '('")]
    public void MalformedTarget_PreventsRefresh(string target)
    {
        var fs = PatchWorkspace("data: {modified: value}", target);
        AssertRefreshFails<InvalidOperationException>(fs);
    }

    [Theory]
    [InlineData("op: test, path: /data/nested, value: {b: [three, two], a: 1}")]
    [InlineData("op: test, path: /missing, value: null")]
    [InlineData("op: test, path: /data/empty")]
    [InlineData("op: add, path: /missing/key, value: item")]
    [InlineData("op: add, path: /data/nested/b/3, value: item")]
    [InlineData("op: remove, path: /data/nested/b/-")]
    [InlineData("op: remove, path: /data/nested/b/01")]
    [InlineData("op: remove, path: /data/missing")]
    [InlineData("op: replace, path: /data/missing, value: item")]
    [InlineData("op: replace, path: /data/nested/b/2, value: item")]
    [InlineData("op: copy, from: /missing, path: /data/new")]
    [InlineData("op: move, from: /missing, path: /data/new")]
    [InlineData("op: move, from: /data, path: /data/new")]
    [InlineData("op: copy, from: /data, path: /missing/new")]
    [InlineData("op: add, path: data, value: item")]
    [InlineData("op: add, path: /data/~2, value: item")]
    [InlineData("op: invalid, path: /data")]
    [InlineData("op: add, path: /data/missing")]
    [InlineData("op: move, path: /data/key")]
    [InlineData("op: copy, from: /data/key")]
    [InlineData("op: remove, path: ''")]
    [InlineData("op: replace, path: /data/nested/b/-, value: item")]
    public void InvalidJsonPatch_AbortsBeforeWriting(string operation)
    {
        var fs = PatchWorkspace($"- {{{operation}}}\n- {{op: add, path: /data/later, value: changed}}");
        AssertRefreshFails<InvalidOperationException>(fs);
    }

    [Fact]
    public void JsonPatch_UsesStructuralTestsAndSequentialPointerOperations()
    {
        var fs = PatchWorkspace("""
            - {op: test, path: /data/nested, value: {b: [two, three], a: 1}}
            - {op: test, path: /data/empty, value: null}
            - {op: copy, from: /data/nested, path: /data/a~1b~0c}
            - {op: move, from: /data/nested/b/0, path: /data/nested/b/-}
            - {op: add, path: /data/nested/b/1, value: middle}
            - {op: replace, path: /data/nested/b/0, value: first}
            - {op: remove, path: /data/empty}
            - {op: test, path: /data/nested/b, value: [first, middle, two]}
            """);
        ScaffoldChart(fs);
        var data = Assert.Single(UnstructuredObject.FromYamlDocuments(fs.ReadAllText("dist/install.yaml"))).GetNestedObject("data")!;
        Assert.False(data.ContainsKey("empty"));
        Assert.Equal("two", data["a/b~c"]!["b"]![0]!.ToString());
        Assert.Equal("first", data["nested"]!["b"]![0]!.ToString());
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("demo-op-", "")]
    [InlineData("demo-op-", "-prod")]
    public void PodReferences_FollowTargetsInBundleAndHelm(string prefix, string suffix)
    {
        const string container = """
            {name: manager, image: controller:v1, envFrom: [{configMapRef: {name: settings}}, {secretRef: {name: credentials}}], env: [{name: SETTING, valueFrom: {configMapKeyRef: {name: settings, key: key}}}, {name: PASSWORD, valueFrom: {secretKeyRef: {name: credentials, key: key}}}]}
            """;
        var pod = $$$"""
            {serviceAccountName: worker, serviceAccount: worker,
             imagePullSecrets: [{name: credentials}, {name: external}],
             volumes: [{name: config, configMap: {name: settings}}, {name: auth, secret: {secretName: credentials}},
                       {name: projected, projected: {sources: [{secret: {name: credentials}}, {configMap: {name: settings}}]}}],
             containers: [{{{container}}}], initContainers: [{{{container}}}], ephemeralContainers: [{{{container}}}]}
            """.ReplaceLineEndings(" ");
        var manifests = new List<string>
        {
            "apiVersion: v1\nkind: ConfigMap\nmetadata: {name: settings}",
            "apiVersion: v1\nkind: Secret\nmetadata: {name: credentials}",
            "apiVersion: v1\nkind: ServiceAccount\nmetadata: {name: worker}"
        };
        string[] kinds = ["Deployment", "StatefulSet", "DaemonSet", "Job", "CronJob", "Pod"];
        foreach (var kind in kinds)
        {
            var api = kind switch { "Pod" => "v1", "Job" or "CronJob" => "batch/v1", _ => "apps/v1" };
            var spec = kind switch
            {
                "Pod" => pod,
                "CronJob" => "{jobTemplate: {spec: {template: {spec: " + pod + "}}}}",
                _ => "{template: {spec: " + pod + "}}"
            };
            manifests.Add($"apiVersion: {api}\nkind: {kind}\nmetadata: {{name: controller-manager}}\nspec: {spec}");
        }

        void Verify(string yaml, string expectedPrefix)
        {
            var docs = UnstructuredObject.FromYamlDocuments(yaml).ToList();
            string Name(string kind) => Assert.Single(docs, d => d.Kind == kind).Name;
            var map = Name("ConfigMap");
            var secret = Name("Secret");
            var account = Name("ServiceAccount");
            Assert.Equal(expectedPrefix + "settings" + suffix, map);
            Assert.Equal(expectedPrefix + "credentials" + suffix, secret);
            foreach (var kind in kinds)
            {
                var obj = Assert.Single(docs, d => d.Kind == kind);
                var spec = kind switch
                {
                    "Pod" => obj.GetNestedObject("spec")!,
                    "CronJob" => obj.GetNestedObject("spec", "jobTemplate", "spec", "template", "spec")!,
                    _ => obj.GetNestedObject("spec", "template", "spec")!
                };
                Assert.Equal(account, spec["serviceAccount"]!.ToString());
                Assert.Equal(account, spec["serviceAccountName"]!.ToString());
                Assert.Equal(secret, spec["imagePullSecrets"]![0]!["name"]!.ToString());
                Assert.Equal("external", spec["imagePullSecrets"]![1]!["name"]!.ToString());
                var volumes = spec["volumes"]!;
                Assert.Equal(map, volumes[0]!["configMap"]!["name"]!.ToString());
                Assert.Equal(secret, volumes[1]!["secret"]!["secretName"]!.ToString());
                var sources = volumes[2]!["projected"]!["sources"]!;
                Assert.Equal(secret, sources[0]!["secret"]!["name"]!.ToString());
                Assert.Equal(map, sources[1]!["configMap"]!["name"]!.ToString());
                foreach (var list in new[] { "containers", "initContainers", "ephemeralContainers" })
                {
                    var item = spec[list]![0]!;
                    Assert.Equal(map, item["envFrom"]![0]!["configMapRef"]!["name"]!.ToString());
                    Assert.Equal(secret, item["envFrom"]![1]!["secretRef"]!["name"]!.ToString());
                    Assert.Equal(map, item["env"]![0]!["valueFrom"]!["configMapKeyRef"]!["name"]!.ToString());
                    Assert.Equal(secret, item["env"]![1]!["valueFrom"]!["secretKeyRef"]!["name"]!.ToString());
                }
            }
        }

        var fs = new InMemoryFileSystem();
        fs.WriteAllText("config/default/kustomization.yaml",
            $"resources: [pods.yaml]\nnamePrefix: '{prefix}'\nnameSuffix: '{suffix}'");
        fs.WriteAllText("config/default/pods.yaml", string.Join("\n---\n", manifests));
        ScaffoldChart(fs);
        Verify(fs.ReadAllText("dist/install.yaml"), prefix);
        if (Environment.GetEnvironmentVariable("CUBEBUILDER_HELM") is not { Length: > 0 } helm) return;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var disk = new OsFileSystem(dir.FullName, confineToBasePath: true);
            foreach (var file in fs.EnumerateFiles("dist/chart", "*", SearchOption.AllDirectories))
                disk.WriteAllText(Path.GetRelativePath(fs.GetCurrentDirectory(), fs.GetFullPath(file)), fs.ReadAllText(file));
            var rendered = new External.DefaultExternalProcessRunner().Run(helm, "", ["template", "other", "dist/chart"], dir.FullName);
            Assert.True(rendered.Succeeded, rendered.StandardError);
            Verify(rendered.StandardOutput, prefix.Length == 0 ? "" : "other-demo-op-");
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void Cli_DeletedConfiguration_PreservesRenderedProject()
    {
        if (Environment.GetEnvironmentVariable("CUBEBUILDER_CLI") is not { Length: > 0 } cli ||
            Environment.GetEnvironmentVariable("CUBEBUILDER_HELM") is not { Length: > 0 } helm) return;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var runner = new External.DefaultExternalProcessRunner();
            var fs = new OsFileSystem(dir.FullName, confineToBasePath: true);
            var init = runner.Run(cli, "", ["init", "--project-name", "demo", "--domain", "acme.io",
                "--skip-dotnet-version-check", "--fetch-deps=false"], dir.FullName);
            Assert.True(init.Succeeded, init.StandardError);
            const string overlay = "config/default/kustomization.yaml";
            fs.WriteAllText(overlay, fs.ReadAllText(overlay)
                .Replace("#- ../certmanager", "- ../certmanager\n- settings.yaml") + """

                - target: {group: apps, version: v1, kind: Deployment, labelSelector: control-plane=controller-manager}
                  patch: |
                    - {op: test, path: /spec/replicas, value: 1}
                    - {op: add, path: /spec/template/spec/volumes/-, value: {name: config, configMap: {name: settings}}}
                """);
            fs.WriteAllText("config/default/settings.yaml", "apiVersion: v1\nkind: ConfigMap\nmetadata: {name: settings}");
            External.ExternalProcessResult Edit() => runner.Run(cli, "", ["edit", "--plugins=helm/v2-alpha"], dir.FullName);
            var edit = Edit();
            Assert.True(edit.Succeeded, edit.StandardError);
            var render = runner.Run(helm, "", ["template", "other", "dist/chart"], dir.FullName);
            Assert.True(render.Succeeded, render.StandardError);
            var docs = UnstructuredObject.FromYamlDocuments(render.StandardOutput);
            Assert.Equal("other-demo-settings", Assert.Single(docs, d => d.Kind == "ConfigMap").Name);
            Assert.Equal("other-demo-settings", Assert.Single(docs, d => d.Kind == "Deployment")
                .GetNestedArray("spec", "template", "spec", "volumes")![0]!["configMap"]!["name"]!.ToString());

            var before = fs.EnumerateFiles("dist", "*", SearchOption.AllDirectories).ToDictionary(p => p, fs.ReadAllBytes);
            fs.DeleteFile("config/certmanager/kustomizeconfig.yaml");
            var failed = Edit();
            Assert.False(failed.Succeeded);
            Assert.Contains("kustomizeconfig.yaml", failed.StandardError);
            Assert.Equal(before.Keys.Order(), fs.EnumerateFiles("dist", "*", SearchOption.AllDirectories).Order());
            foreach (var (path, bytes) in before) Assert.Equal(bytes, fs.ReadAllBytes(path));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Theory]
    [InlineData("group: apps", true)]
    [InlineData("group: app", false)]
    [InlineData("version: v1beta1", false)]
    [InlineData("kind: Deploy", false)]
    [InlineData("namespace: default", true)]
    [InlineData("namespace: default-x", false)]
    [InlineData("name: 'child-work.*'", true)]
    [InlineData("name: worker", true)]
    [InlineData("labelSelector: 'app in (a, c)'", true)]
    [InlineData("labelSelector: 'app notin (a, c)'", false)]
    [InlineData("labelSelector: '!app'", false)]
    [InlineData("annotationSelector: 'team!=ops'", false)]
    [InlineData("annotationSelector: 'team,absent!=value'", true)]
    [InlineData("annotationSelector: 'team==ops,!absent'", true)]
    public void PatchTarget_FiltersOriginalAndCurrentResourceIdentity(string target, bool selected)
    {
        var fs = new InMemoryFileSystem();
        fs.WriteAllText("config/default/kustomization.yaml",
            $"resources: [../base]\npatches:\n- target: {{{target}}}\n  patch: |\n    - {{op: add, path: /spec/replicas, value: 2}}");
        fs.WriteAllText("config/base/kustomization.yaml",
            "resources: [work.yaml]\nnamePrefix: child-\ncommonLabels: {app: a}\ncommonAnnotations: {team: ops}");
        fs.WriteAllText("config/base/work.yaml",
            "apiVersion: apps/v1\nkind: Deployment\nmetadata: {name: worker}\nspec: {replicas: 1}");
        ScaffoldChart(fs);
        var resource = Assert.Single(UnstructuredObject.FromYamlDocuments(fs.ReadAllText("dist/install.yaml")));
        Assert.Equal(selected ? "2" : "1", resource.GetNestedObject("spec")!["replicas"]!.ToString());
    }

    [Fact]
    public void LegacyPatch_ResolvesReferencesAfterNestedNameTransforms()
    {
        var fs = new InMemoryFileSystem();
        fs.WriteAllText("config/default/kustomization.yaml", """
            resources: [../base]
            nameSuffix: -prod
            patchesJson6902:
            - target: {kind: Pod, name: demo-pod-prod}
              patch: |
                - op: add
                  path: /spec/volumes
                  value:
                  - {name: first, configMap: {name: settings}}
                  - {name: second, configMap: {name: demo-settings}}
            """);
        fs.WriteAllText("config/base/kustomization.yaml", "resources: [pod.yaml]\nnamePrefix: demo-");
        fs.WriteAllText("config/base/pod.yaml", """
            apiVersion: v1
            kind: Pod
            metadata: {name: pod}
            spec: {containers: [{name: app, image: app:v1}]}
            ---
            apiVersion: v1
            kind: ConfigMap
            metadata: {name: settings}
            """);
        ScaffoldChart(fs);
        var docs = UnstructuredObject.FromYamlDocuments(fs.ReadAllText("dist/install.yaml"));
        var volumes = Assert.Single(docs, d => d.Kind == "Pod").GetNestedArray("spec", "volumes")!;
        Assert.Equal(2, volumes.Count);
        Assert.All(volumes, volume => Assert.Equal("demo-settings-prod", volume!["configMap"]!["name"]!.ToString()));
    }
}
