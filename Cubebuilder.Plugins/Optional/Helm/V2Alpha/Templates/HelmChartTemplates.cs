using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Cubebuilder.Core.Machinery;
using Cubebuilder.Plugins.Common;
using KubeMachinery.Serialization;

namespace Cubebuilder.Plugins.Optional.Helm.V2Alpha.Templates;

internal sealed class ChartYamlTemplate : TemplateBase
{
    public string OutputDir { get; set; } = HelmV2AlphaPlugin.DefaultOutputDir;
    public string ChartName { get; set; } = string.Empty;
    public string AppVersion { get; set; } = "0.1.0";

    public override void SetTemplateDefaults()
    {
        var dir = string.IsNullOrWhiteSpace(OutputDir) ? HelmV2AlphaPlugin.DefaultOutputDir : OutputDir;
        if (string.IsNullOrEmpty(Path))
        {
            Path = $"{dir.TrimEnd('/')}/chart/Chart.yaml";
        }

        if (string.IsNullOrEmpty(ChartName))
        {
            ChartName = string.IsNullOrEmpty(ProjectName) ? "chart" : ProjectName;
        }

        if (string.IsNullOrEmpty(AppVersion))
        {
            AppVersion = "0.1.0";
        }

        // Chart.yaml is never overwritten because it contains user-managed version metadata.
        IfExistsAction = IfExistsAction.SkipFile;
        SetDelimiters("[[", "]]");
        TemplateBody = """
            apiVersion: v2
            name: [[ chart_name ]]
            description: A Helm chart to distribute [[ project_name ]]
            type: application

            version: 0.1.0
            appVersion: "[[ app_version ]]"

            keywords:
              - kubernetes
              - operator

            annotations:
              cubebuilder.io/generated-by: cubebuilder

            """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["OutputDir"] = OutputDir;
        variables["ChartName"] = ChartName;
        variables["AppVersion"] = AppVersion;
    }
}

internal sealed class HelmIgnoreTemplate : TemplateBase
{
    public string OutputDir { get; set; } = HelmV2AlphaPlugin.DefaultOutputDir;
    public bool Force { get; set; }

    public override void SetTemplateDefaults()
    {
        var dir = string.IsNullOrWhiteSpace(OutputDir) ? HelmV2AlphaPlugin.DefaultOutputDir : OutputDir;
        if (string.IsNullOrEmpty(Path))
        {
            Path = $"{dir.TrimEnd('/')}/chart/.helmignore";
        }

        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        SetDelimiters("[[", "]]");
        TemplateBody = """
            # Patterns to ignore when building Helm packages.
            .DS_Store

            # Version control directories
            .git/
            .gitignore
            .bzr/
            .hg/
            .hgignore
            .svn/

            # Backup and temporary files
            *.swp
            *.tmp
            *.bak
            *.orig
            *~

            # IDE and editor-related files
            .idea/
            .vscode/

            # Helm chart artifacts
            dist/chart/*.tgz

            """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["OutputDir"] = OutputDir;
        variables["Force"] = Force;
    }
}

internal sealed class HelpersTplTemplate : TemplateBase
{
    public string OutputDir { get; set; } = HelmV2AlphaPlugin.DefaultOutputDir;
    public string ChartName { get; set; } = string.Empty;
    public bool Force { get; set; }

    public override void SetTemplateDefaults()
    {
        var dir = string.IsNullOrWhiteSpace(OutputDir) ? HelmV2AlphaPlugin.DefaultOutputDir : OutputDir;
        if (string.IsNullOrEmpty(Path))
        {
            Path = $"{dir.TrimEnd('/')}/chart/templates/_helpers.tpl";
        }

        if (string.IsNullOrEmpty(ChartName))
        {
            ChartName = string.IsNullOrEmpty(ProjectName) ? "chart" : ProjectName;
        }

        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        SetDelimiters("[[", "]]");
        TemplateBody = """
            {{/*
            Chart name: nameOverride if set, otherwise the name in Chart.yaml. Truncated to 63 characters.
            */}}
            {{- define "[[ chart_name ]].name" -}}
            {{- default .Chart.Name .Values.nameOverride | trunc 63 | trimSuffix "-" }}
            {{- end }}

            {{/*
            Create a default fully qualified app name.
            */}}
            {{- define "[[ chart_name ]].fullname" -}}
            {{- if .Values.fullnameOverride }}
            {{- .Values.fullnameOverride | trunc 63 | trimSuffix "-" }}
            {{- else }}
            {{- $chartName := default .Chart.Name .Values.nameOverride }}
            {{- if contains $chartName .Release.Name }}
            {{- .Release.Name | trunc 63 | trimSuffix "-" }}
            {{- else }}
            {{- printf "%s-%s" .Release.Name $chartName | trunc 63 | trimSuffix "-" }}
            {{- end }}
            {{- end }}
            {{- end }}

            {{/*
            Release namespace.
            */}}
            {{- define "[[ chart_name ]].namespaceName" -}}
            {{- .Release.Namespace }}
            {{- end }}

            {{/*
            Resource name combining fullname and suffix, truncated to 63 characters.
            */}}
            {{- define "[[ chart_name ]].resourceName" -}}
            {{- $fullname := include "[[ chart_name ]].fullname" .context }}
            {{- $suffix := .suffix }}
            {{- $maxFullnameLength := sub 62 (len $suffix) | int }}
            {{- if gt (len $fullname) $maxFullnameLength }}
            {{- $fullname = trunc $maxFullnameLength $fullname | trimSuffix "-" }}
            {{- end }}
            {{- printf "%s-%s" $fullname $suffix | trunc 63 | trimSuffix "-" }}
            {{- end }}

            {{/*
            ServiceAccount name used by the controller manager.
            */}}
            {{- define "[[ chart_name ]].serviceAccountName" -}}
            {{- if .Values.serviceAccount.enabled }}
            {{- include "[[ chart_name ]].resourceName" (dict "suffix" "controller-manager" "context" .) }}
            {{- else }}
            {{- required "serviceAccount.name is required when serviceAccount.enabled is false" .Values.serviceAccount.name }}
            {{- end }}
            {{- end }}

            """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["OutputDir"] = OutputDir;
        variables["ChartName"] = ChartName;
        variables["Force"] = Force;
    }
}

// Regenerate with the resource templates even when the user keeps an older _helpers.tpl.
internal static class WebhookTlsTemplate
{
    public static string Render(string chartName) => $$$"""
        {{/* An empty result is false in Helm conditionals. */}}
        {{- define "{{{chartName}}}.webhookEnabled" -}}
        {{- if .Values.webhook.enabled -}}
          {{- if .Values.certManager.enabled -}}
            true
          {{- else -}}
            {{- /* get returns "" for keys absent from older values files. */ -}}
            {{- $secret := get .Values.webhook "secretName" -}}
            {{- $ca := get .Values.webhook "caBundle" -}}
            {{- /* json.Number also has string kind. Require actual strings. */ -}}
            {{- if not (and (typeIs "string" $secret) (typeIs "string" $ca)) -}}
              {{- fail "webhook.secretName and webhook.caBundle must be strings" -}}
            {{- else if ne (empty $secret) (empty $ca) -}}
              {{- fail "External webhook TLS requires both webhook.secretName and webhook.caBundle as non-empty strings" -}}
            {{- else if eq $secret "" -}}
              {{- /* Both strings are empty. Leave webhooks disabled. */ -}}
            {{- else if or (gt (len $secret) 253) (not (regexMatch "^[a-z0-9]([-a-z0-9]*[a-z0-9])?([.][a-z0-9]([-a-z0-9]*[a-z0-9])?)*$" $secret)) -}}
              {{- fail "webhook.secretName must be a valid Secret name" -}}
            {{- else if ne ($ca | b64dec | b64enc) $ca -}}
              {{- fail "webhook.caBundle must contain the PEM CA bundle encoded as single-line base64" -}}
            {{- else -}}
              true
            {{- end -}}
          {{- end -}}
        {{- end -}}
        {{- end -}}
        """;
}

internal sealed class ValuesYamlTemplate : TemplateBase
{
    public string OutputDir { get; set; } = HelmV2AlphaPlugin.DefaultOutputDir;
    public ManifestAnalysisResult? Analysis { get; set; }
    public bool Force { get; set; }

    public string GeneratedValues => BuildValuesYaml();

    public override void SetTemplateDefaults()
    {
        var dir = string.IsNullOrWhiteSpace(OutputDir) ? HelmV2AlphaPlugin.DefaultOutputDir : OutputDir;
        if (string.IsNullOrEmpty(Path))
        {
            Path = $"{dir.TrimEnd('/')}/chart/values.yaml";
        }

        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        SetDelimiters("[[", "]]");
        TemplateBody = "[[ generated_values ]]";
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["OutputDir"] = OutputDir;
        variables["Force"] = Force;
        variables["GeneratedValues"] = GeneratedValues;
    }

    private string BuildValuesYaml()
    {
        var a = Analysis ?? new ManifestAnalysisResult();
        var mgr = a.Manager;
        var feat = a.Features;
        var sb = new StringBuilder(2048);

        sb.AppendLine("# Default values for the Helm chart.");
        sb.AppendLine("# nameOverride: \"\"");
        sb.AppendLine("# fullnameOverride: \"\"");
        sb.AppendLine();
        sb.AppendLine("manager:");
        sb.AppendLine("  enabled: true");
        sb.Append("  replicas: ").AppendLine(mgr.Replicas.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine("  image:");
        sb.Append("    repository: ").AppendLine(Quote(mgr.ImageRepository));
        sb.Append("    tag: ").AppendLine(Quote(mgr.ImageTag));
        sb.Append("    digest: ").AppendLine(Quote(mgr.ImageDigest));
        sb.Append("    pullPolicy: ").AppendLine(Quote(mgr.ImagePullPolicy));

        var args = HelmResourceTemplater.AdditionalArgs(mgr.Args).ToArray();
        if (args.Length > 0)
        {
            sb.AppendLine("  args:");
            foreach (var arg in args)
            {
                sb.Append("    - ").AppendLine(Quote(arg));
            }
        }
        else
        {
            sb.AppendLine("  args: []");
        }

        if (mgr.Env.Count > 0)
        {
            sb.AppendLine("  env:");
            foreach (var env in mgr.Env)
            {
                sb.Append("    - name: ").AppendLine(Quote(env.Name));
                if (env.Value is not null)
                {
                    sb.Append("      value: ").AppendLine(Quote(env.Value));
                }
                else if (env.ValueFrom is not null)
                {
                    sb.AppendLine("      valueFrom:");
                    AppendIndentedJsonObject(sb, env.ValueFrom, 8);
                }
            }
        }
        else
        {
            sb.AppendLine("  env: []");
        }

        if (mgr.PodSecurityContext is not null)
        {
            sb.AppendLine("  podSecurityContext:");
            AppendIndentedJsonObject(sb, mgr.PodSecurityContext, 4);
        }
        else
        {
            sb.AppendLine("  podSecurityContext: {}");
        }

        if (mgr.SecurityContext is not null)
        {
            sb.AppendLine("  securityContext:");
            AppendIndentedJsonObject(sb, mgr.SecurityContext, 4);
        }
        else
        {
            sb.AppendLine("  securityContext: {}");
        }

        if (mgr.Resources is not null)
        {
            sb.AppendLine("  resources:");
            AppendIndentedJsonObject(sb, mgr.Resources, 4);
        }
        else
        {
            sb.AppendLine("  resources: {}");
        }

        sb.AppendLine();
        sb.AppendLine("rbac:");
        sb.AppendLine("  enabled: true");
        sb.AppendLine();
        sb.AppendLine("serviceAccount:");
        sb.AppendLine("  enabled: true");
        sb.AppendLine("  name: \"\"");
        sb.AppendLine();
        sb.AppendLine("crd:");
        sb.Append("  enabled: ").AppendLine(feat.HasCrd ? "true" : "false");
        sb.AppendLine("  keep: true");
        sb.AppendLine();
        sb.AppendLine("metrics:");
        sb.Append("  enabled: ").AppendLine(feat.HasMetrics ? "true" : "false");
        sb.Append("  port: ").AppendLine(feat.MetricsPort.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine();
        sb.AppendLine("webhook:");
        sb.Append("  enabled: ").AppendLine(feat.HasWebhook ? "true" : "false");
        sb.Append("  port: ").AppendLine(feat.WebhookPort.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine("  # With certManager.enabled=false, set both values to use external TLS.");
        sb.AppendLine("  # Leave both empty to disable webhooks.");
        sb.AppendLine("  secretName: \"\" # Existing TLS Secret in the release namespace");
        sb.AppendLine("  caBundle: \"\" # Base64-encoded PEM CA bundle for the API server");
        sb.AppendLine();
        sb.AppendLine("certManager:");
        sb.Append("  enabled: ").AppendLine((feat.HasCertManager || feat.HasWebhook) ? "true" : "false");
        sb.AppendLine();
        sb.AppendLine("prometheus:");
        sb.Append("  enabled: ").AppendLine(feat.HasPrometheus ? "true" : "false");
        sb.AppendLine();
        sb.AppendLine("networkPolicy:");
        sb.Append("  enabled: ").AppendLine(feat.HasNetworkPolicy ? "true" : "false");

        return sb.ToString();
    }

    private static void AppendIndentedJsonObject(StringBuilder sb, JsonObject obj, int spaces)
    {
        var yaml = KubeYamlSerializer.JsonToYaml(obj.ToJsonString(), quoteNecessaryStrings: true);
        var indent = new string(' ', spaces);
        foreach (var line in yaml.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (line.Length > 0)
            {
                sb.Append(indent).AppendLine(line);
            }
        }
    }

    // JSON double-quoted scalars are also valid YAML, including escaped controls and line breaks.
    private static string Quote(string value) => JsonValue.Create(value)!.ToJsonString();
}

internal sealed class NotesTxtTemplate : TemplateBase
{
    public string OutputDir { get; set; } = HelmV2AlphaPlugin.DefaultOutputDir;
    public bool Force { get; set; }

    public override void SetTemplateDefaults()
    {
        var dir = string.IsNullOrWhiteSpace(OutputDir) ? HelmV2AlphaPlugin.DefaultOutputDir : OutputDir;
        if (string.IsNullOrEmpty(Path))
        {
            Path = $"{dir.TrimEnd('/')}/chart/templates/NOTES.txt";
        }

        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        SetDelimiters("[[", "]]");
        TemplateBody = """
            Thank you for installing {{ .Chart.Name }}.

            Your release is named {{ .Release.Name }}.

            The controller and CRDs have been installed in namespace {{ .Release.Namespace }}.

            To verify the installation:

              kubectl get pods -n {{ .Release.Namespace }}
              kubectl get customresourcedefinitions

            To learn more about the release, try:

              $ helm status {{ .Release.Name }} -n {{ .Release.Namespace }}
              $ helm get all {{ .Release.Name }} -n {{ .Release.Namespace }}

            """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["OutputDir"] = OutputDir;
        variables["Force"] = Force;
    }
}

internal sealed class HelmChartCiWorkflowTemplate : TemplateBase
{
    public string OutputDir { get; set; } = HelmV2AlphaPlugin.DefaultOutputDir;
    public bool InstallCertManager { get; set; }
    public bool Force { get; set; }

    public string ChartDir => $"{(string.IsNullOrWhiteSpace(OutputDir) ? HelmV2AlphaPlugin.DefaultOutputDir : OutputDir).TrimEnd('/')}/chart";

    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = ".github/workflows/test-chart.yml";
        }

        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        SetDelimiters("[[", "]]");
        TemplateBody = $$"""
            name: Test Chart

            on:
              push:
              pull_request:

            permissions: {}

            jobs:
              test-e2e:
                permissions:
                  contents: read
                name: Run on Ubuntu
                runs-on: ubuntu-latest
                env:
                  IMG: controller:latest
                  CERT_MANAGER_VERSION: v1.22.0
                steps:
                  - name: Clone the code
                    uses: {{WorkflowDependencies.Checkout}}
                    with:
                      persist-credentials: false

                  - name: Setup .NET
                    uses: {{WorkflowDependencies.SetupDotNet}}
                    with:
                      dotnet-version: '11.0.x'

                  - name: Install controller-gen
                    run: |
                      make controller-gen CONTROLLER_GEN="$PWD/bin/controller-gen"
                      echo "$PWD/bin" >> "$GITHUB_PATH"

                  - name: Install kind
                    uses: helm/kind-action@ea822c7bf1874f08e5a491df991c228edffc3376 # v1.15.2
                    with:
                      version: {{WorkflowDependencies.KindVersion}}
                      cluster_name: kind

                  - name: Build and load operator image
                    run: |
                      controller-gen --help
                      make docker-build
                      kind load docker-image "$IMG" --name kind

                  - name: Lint Helm Chart
                    run: helm lint ./[[ chart_dir ]]
            [[- if install_cert_manager ]]

                  - name: Install cert-manager via Helm
                    run: |
                      helm repo add jetstack https://charts.jetstack.io
                      helm repo update
                      helm install cert-manager jetstack/cert-manager \
                        --version "${CERT_MANAGER_VERSION}" \
                        --namespace cert-manager \
                        --create-namespace \
                        --set crds.enabled=true \
                        --wait \
                        --timeout 300s
            [[- end ]]

                  - name: Deploy manager via Helm
                    run: |
                      make helm-deploy

                  - name: Check Helm release status
                    run: |
                      make helm-status

            """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["OutputDir"] = OutputDir;
        variables["ChartDir"] = ChartDir;
        variables["InstallCertManager"] = InstallCertManager;
        variables["Force"] = Force;
    }
}

internal sealed class HelmResourceFileTemplate : TemplateBase
{
    public string RenderedManifest { get; set; } = string.Empty;

    public override void SetTemplateDefaults()
    {
        // Kustomize-derived templates always regenerate so added/removed resources stay synchronized.
        IfExistsAction = IfExistsAction.OverwriteFile;
        SetDelimiters("[[", "]]");
        TemplateBody = "[[ rendered_manifest ]]";
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["RenderedManifest"] = RenderedManifest;
    }
}
