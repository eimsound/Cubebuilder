using Cubebuilder.Core.Config;
using Cubebuilder.Core.Machinery;
using Cubebuilder.Plugins.Optional.Helm.V2Alpha.Templates;
using KubeMachinery.FileSystem;

namespace Cubebuilder.Plugins.Optional.Helm.V2Alpha.Scaffolds;

internal sealed class HelmChartScaffolder(IConfig config, string manifestsFile, string outputDir, bool force)
{
    private static readonly string[] DerivedTemplateCategories =
    [
        "crd",
        "rbac",
        "manager",
        "metrics",
        "webhook",
        "cert-manager",
        "prometheus",
        "network-policy",
        "extras"
    ];

    private readonly IConfig _config = config ?? throw new ArgumentNullException(nameof(config));
    private readonly string _manifestsFile = string.IsNullOrWhiteSpace(manifestsFile)
        ? HelmV2AlphaPlugin.DefaultManifestsFile
        : manifestsFile;
    private readonly string _outputDir = string.IsNullOrWhiteSpace(outputDir)
        ? HelmV2AlphaPlugin.DefaultOutputDir
        : outputDir;
    private readonly bool _force = force;

    public ManifestAnalysisResult Scaffold(IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);

        EnsureManifestsPrepared(fileSystem);

        if (!fileSystem.FileExists(_manifestsFile))
        {
            throw new FileNotFoundException(
                $"Manifests file '{_manifestsFile}' does not exist. Generate manifests before running the Helm plugin.",
                _manifestsFile);
        }

        var yaml = fileSystem.ReadAllText(_manifestsFile);
        var projectName = string.IsNullOrWhiteSpace(_config.ProjectName) ? "chart" : _config.ProjectName;
        var analysis = ManifestAnalyzer.Analyze(yaml, projectName);

        var trimmedOutput = _outputDir.TrimEnd('/');
        var builders = new List<IBuilder>
        {
            new ChartYamlTemplate
            {
                OutputDir = trimmedOutput,
                ChartName = analysis.ChartName,
                AppVersion = analysis.AppVersion
            },
            new HelmIgnoreTemplate
            {
                OutputDir = trimmedOutput,
                Force = _force
            },
            new ValuesYamlTemplate
            {
                OutputDir = trimmedOutput,
                Analysis = analysis,
                Force = _force
            },
            new HelpersTplTemplate
            {
                OutputDir = trimmedOutput,
                ChartName = analysis.ChartName,
                Force = _force
            },
            new HelmResourceFileTemplate
            {
                Path = $"{trimmedOutput}/chart/templates/_cubebuilder-webhook.tpl",
                RenderedManifest = WebhookTlsTemplate.Render(analysis.ChartName)
            },
            new NotesTxtTemplate
            {
                OutputDir = trimmedOutput,
                Force = _force
            },
            new HelmChartCiWorkflowTemplate
            {
                OutputDir = trimmedOutput,
                InstallCertManager = analysis.Features.HasCertManager || analysis.Features.HasWebhook,
                Force = _force
            }
        };

        var categorized = analysis.Resources.CategorizeByFunction();
        var templater = new HelmResourceTemplater(analysis, categorized.Values.SelectMany(items => items), yaml);
        var usedNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (category, items) in categorized.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            foreach (var item in items)
            {
                var fileName = HelmResourceTemplater.GetTemplateFileName(category, item, usedNames);
                var rendered = templater.RenderResourceTemplate(category, item);

                builders.Add(new HelmResourceFileTemplate
                {
                    Path = $"{trimmedOutput}/chart/templates/{category}/{fileName}",
                    RenderedManifest = rendered
                });
            }
        }

        // Clean stale derived templates after manifest parsing & rendering succeed,
        // preserving user-editable chart metadata and custom templates outside derived subdirectories.
        CleanStaleDerivedTemplateDirectories(fileSystem, trimmedOutput);

        var engine = new ScaffoldEngine(fileSystem, _config);
        engine.Execute(builders);

        AppendHelmMakefileTargetsIfPresent(fileSystem, analysis.ChartName, analysis.ManagerNamespace, trimmedOutput);

        return analysis;
    }

    private void EnsureManifestsPrepared(IFileSystem fileSystem)
    {
        if (!IsDefaultManifestsPath(_manifestsFile))
        {
            return;
        }

        if (!KustomizeManifestBundler.HasDefaultKustomization(fileSystem))
        {
            return;
        }

        var bundledYaml = KustomizeManifestBundler.Build(fileSystem);
        fileSystem.WriteAllText(_manifestsFile, bundledYaml);
    }

    private static bool IsDefaultManifestsPath(string path)
    {
        var normalized = path.Replace('\\', '/').Trim();
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return string.Equals(normalized, HelmV2AlphaPlugin.DefaultManifestsFile, StringComparison.Ordinal);
    }

    private static void CleanStaleDerivedTemplateDirectories(IFileSystem fileSystem, string trimmedOutput)
    {
        foreach (var category in DerivedTemplateCategories)
        {
            var dir = $"{trimmedOutput}/chart/templates/{category}";
            if (fileSystem.DirectoryExists(dir))
            {
                fileSystem.DeleteDirectory(dir, recursive: true);
            }
        }
    }

    private static void AppendHelmMakefileTargetsIfPresent(
        IFileSystem fileSystem,
        string releaseName,
        string managerNamespace,
        string trimmedOutput)
    {
        const string makefilePath = "Makefile";
        if (!fileSystem.FileExists(makefilePath))
        {
            return;
        }

        var existing = fileSystem.ReadAllText(makefilePath);
        if (existing.Contains("##@ Helm Deployment", StringComparison.Ordinal)
            || existing.Contains(".PHONY: helm-deploy", StringComparison.Ordinal))
        {
            return;
        }

        var ns = string.IsNullOrWhiteSpace(managerNamespace) ? $"{releaseName}-system" : managerNamespace;
        var chartDir = $"{trimmedOutput}/chart";
        const char recipeTab = '\t';
        var helmSection = $$"""

            ##@ Helm Deployment

            HELM ?= helm
            HELM_NAMESPACE ?= {{ns}}
            HELM_RELEASE ?= {{releaseName}}
            HELM_CHART_DIR ?= {{chartDir}}
            HELM_EXTRA_ARGS ?=

            .PHONY: helm-lint
            helm-lint: ## Lint the generated Helm chart.
            {{recipeTab}}$(HELM) lint $(HELM_CHART_DIR)

            .PHONY: helm-template
            helm-template: ## Render Helm chart templates locally.
            {{recipeTab}}$(HELM) template $(HELM_RELEASE) $(HELM_CHART_DIR) --namespace $(HELM_NAMESPACE) $(HELM_EXTRA_ARGS)

            .PHONY: helm-deploy
            helm-deploy: ## Deploy manager to the K8s cluster via Helm. Specify an image with IMG.
            {{recipeTab}}IMG="$(IMG)"; $(HELM) upgrade --install $(HELM_RELEASE) $(HELM_CHART_DIR) \
            {{recipeTab}}{{recipeTab}}--namespace $(HELM_NAMESPACE) \
            {{recipeTab}}{{recipeTab}}--create-namespace \
            {{recipeTab}}{{recipeTab}}--set manager.image.repository=$${IMG%:*} \
            {{recipeTab}}{{recipeTab}}--set manager.image.tag=$${IMG##*:} \
            {{recipeTab}}{{recipeTab}}--wait \
            {{recipeTab}}{{recipeTab}}--timeout 5m \
            {{recipeTab}}{{recipeTab}}$(HELM_EXTRA_ARGS)

            .PHONY: helm-uninstall
            helm-uninstall: ## Uninstall the Helm release from the K8s cluster.
            {{recipeTab}}$(HELM) uninstall $(HELM_RELEASE) --namespace $(HELM_NAMESPACE)

            .PHONY: helm-status
            helm-status: ## Show Helm release status.
            {{recipeTab}}$(HELM) status $(HELM_RELEASE) --namespace $(HELM_NAMESPACE)

            .PHONY: helm-history
            helm-history: ## Show Helm release history.
            {{recipeTab}}$(HELM) history $(HELM_RELEASE) --namespace $(HELM_NAMESPACE)

            .PHONY: helm-rollback
            helm-rollback: ## Rollback to previous Helm release.
            {{recipeTab}}$(HELM) rollback $(HELM_RELEASE) --namespace $(HELM_NAMESPACE)

            """;

        var separator = existing.Length > 0 && !existing.EndsWith('\n') ? "\n" : string.Empty;
        fileSystem.WriteAllText(makefilePath, existing + separator + helmSection);
    }
}
