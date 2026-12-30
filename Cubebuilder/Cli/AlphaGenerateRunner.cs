using Cubebuilder.Core.Config;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;
using Cubebuilder.Plugins.CSharp;
using Cubebuilder.Plugins.CSharp.DeployImage.V1Alpha1;
using Cubebuilder.Plugins.External;
using Cubebuilder.Plugins.Optional.AutoUpdate.V1Alpha;
using Cubebuilder.Plugins.Optional.Grafana.V1Alpha;
using Cubebuilder.Plugins.Optional.Grafana.V1Alpha.Templates;
using Cubebuilder.Plugins.Optional.Helm.V2Alpha;
using KubeMachinery.FileSystem;

namespace Cubebuilder.Cli;

/// <summary>
/// Implements <c>cubebuilder alpha generate</c> by reading an existing <c>PROJECT</c> file
/// and replaying <c>init</c>, <c>edit</c>, <c>create api</c> (including <c>deploy-image</c>),
/// <c>create webhook</c>, and optional plugins (<c>grafana</c>, <c>autoupdate</c>, <c>helm</c>)
/// into the target output directory.
/// </summary>
internal sealed class AlphaGenerateRunner(CubebuilderCliOptions options)
{
    private readonly CubebuilderCliOptions _options = options ?? throw new ArgumentNullException(nameof(options));

    public void Run(string? inputDir, string? outputDir)
    {
        var baseFs = _options.FileSystem;
        var resolvedInputDir = string.IsNullOrWhiteSpace(inputDir)
            ? baseFs.GetCurrentDirectory()
            : baseFs.GetFullPath(inputDir);

        var inputFs = new ScopedFileSystem(baseFs, resolvedInputDir);
        if (!inputFs.FileExists(YamlConfigStore.DefaultFileName))
        {
            throw new FileNotFoundException(
                $"No '{YamlConfigStore.DefaultFileName}' file found in input directory '{resolvedInputDir}'.",
                YamlConfigStore.DefaultFileName);
        }

        var store = new YamlConfigStore(inputFs);
        store.Load();
        var sourceConfig = store.Config
                           ?? throw new InvalidOperationException("Failed to load project configuration.");

        // Validate PROJECT config, plugin resolvability, and controller uniqueness BEFORE cleaning or writing anything!
        var resolvedInitPlugins = ValidateBeforeClean(sourceConfig);

        var resolvedOutputDir = string.IsNullOrWhiteSpace(outputDir)
            ? resolvedInputDir
            : baseFs.GetFullPath(outputDir);

        var inPlace = string.Equals(
            NormalizeDirPath(resolvedOutputDir),
            NormalizeDirPath(resolvedInputDir),
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);

        if (!inPlace)
        {
            baseFs.CreateDirectory(resolvedOutputDir);
            Replay(inputFs, new ScopedFileSystem(baseFs, resolvedOutputDir), sourceConfig, resolvedInitPlugins);
            return;
        }

        // A confined filesystem can place temporary directories inside the input itself.
        // Finish reading and remove staging before touching the original workspace.
        var staging = baseFs.CreateTempDirectory("cubebuilder-generate-");
        WorkspaceSnapshot generated;
        try
        {
            var stagedFs = new ScopedFileSystem(baseFs, staging);
            Replay(inputFs, stagedFs, sourceConfig, resolvedInitPlugins);
            generated = new WorkspaceSnapshot(stagedFs);
        }
        finally
        {
            baseFs.DeleteDirectory(staging, recursive: true);
        }

        WorkspaceSnapshot.RunTransaction(inputFs, () => generated.Restore(inputFs));
    }

    private void Replay(IFileSystem inputFs, IFileSystem outputFs, IConfig sourceConfig, IReadOnlyList<IPlugin> resolvedInitPlugins)
    {
        // Preserve user-customizable files before cleaning / scaffolding.
        var hasBoilerplateFile = inputFs.FileExists(CSharpPluginConstants.BoilerplatePath);
        var preservedBoilerplate = hasBoilerplateFile
            ? inputFs.ReadAllText(CSharpPluginConstants.BoilerplatePath)
            : null;
        var useLicenseNone = !hasBoilerplateFile || string.IsNullOrWhiteSpace(preservedBoilerplate);

        var preservedGrafanaConfig = inputFs.FileExists(CustomMetricsConfigTemplate.DefaultConfigPath)
            ? inputFs.ReadAllText(CustomMetricsConfigTemplate.DefaultConfigPath)
            : null;

        var helmConfig = TryReadHelmConfig(sourceConfig);
        string? preservedHelmManifests = null;
        string? helmManifestsPath = null;
        if (helmConfig is not null)
        {
            helmManifestsPath = string.IsNullOrWhiteSpace(helmConfig.ManifestsFile)
                ? HelmV2AlphaPlugin.DefaultManifestsFile
                : helmConfig.ManifestsFile;

            if (inputFs.FileExists(helmManifestsPath))
            {
                preservedHelmManifests = inputFs.ReadAllText(helmManifestsPath);
            }
        }

        if (!string.IsNullOrWhiteSpace(preservedBoilerplate))
        {
            outputFs.WriteAllText(CSharpPluginConstants.BoilerplatePath, preservedBoilerplate);
        }

        var targetCli = new CubebuilderCli(_options.WithFileSystemOverride(outputFs));

        // 1. Replay init
        var supportsLicenseFlag = InitPluginsAcceptLicenseFlag(resolvedInitPlugins);
        ReplayInit(targetCli, sourceConfig, useLicenseNone && supportsLicenseFlag);

        // Imported CRDs have no local API definition. Seed their scope before replaying
        // either controllers or webhook-only resources.
        var settings = CSharpProjectSettings.Read(sourceConfig);
        if (sourceConfig.HasPluginConfig(CSharpProjectSettings.Key))
        {
            var settingsStore = new YamlConfigStore(outputFs);
            settingsStore.Load();
            settingsStore.Config!.EncodePluginConfig(CSharpProjectSettings.Key, settings);
            settingsStore.Save();
        }

        // 2. Replay edit --multigroup if enabled
        if (sourceConfig.IsMultiGroup())
        {
            RunOrThrow(targetCli, ["edit", "--multigroup"], "edit --multigroup");
        }

        // 3. Identify deploy-image resources so we replay them via deploy-image instead of standard create api
        var deployImageResources = ReadDeployImageResources(sourceConfig);
        var deployImageGvks = new HashSet<string>(
            deployImageResources.Select(r => $"{r.Group}|{r.Version}|{r.Kind}"),
            StringComparer.Ordinal);

        // Track already-scaffolded controllers to handle multi-version shared controllers cleanly
        var scaffoldedControllers = new HashSet<string>(StringComparer.Ordinal);
        var multiGroup = sourceConfig.IsMultiGroup();

        // 4. Replay deploy-image resources first (since deploy-image always scaffolds its default controller),
        //    including any extra named controllers
        foreach (var diResource in deployImageResources)
        {
            ReplayDeployImageResource(targetCli, sourceConfig, diResource, settings, multiGroup, scaffoldedControllers);
        }

        // 5. Replay standard APIs & controllers (and webhook-only / external / core resources)
        foreach (var resource in sourceConfig.GetResources())
        {
            var gvkKey = $"{resource.Group}|{resource.Version}|{resource.Kind}";
            if (deployImageGvks.Contains(gvkKey))
            {
                continue;
            }

            ReplayStandardApiAndControllers(targetCli, outputFs, resource, settings, multiGroup, scaffoldedControllers);
        }

        // 6. Replay webhooks (ensuring webhook-only / external / core resources exist in target PROJECT)
        foreach (var resource in sourceConfig.GetResources())
        {
            if (resource.HasDefaultingWebhook() || resource.HasValidationWebhook() || resource.HasConversionWebhook())
            {
                EnsureResourceSeededForWebhook(targetCli, outputFs, resource, settings);
                ReplayWebhook(targetCli, resource, settings);
            }
        }

        // 7. Replay optional plugins recorded in PROJECT.plugins
        ReplayGrafanaPlugin(targetCli, sourceConfig, outputFs, preservedGrafanaConfig);
        ReplayAutoUpdatePlugin(targetCli, sourceConfig);
        ReplayHelmPlugin(targetCli, helmConfig, outputFs, helmManifestsPath, preservedHelmManifests);

        var store = new YamlConfigStore(outputFs);
        store.Load();
        var target = store.Config!;
        if (sourceConfig is ConfigV3 source && target is ConfigV3 regenerated)
        {
            regenerated.CopyMissingPluginConfigsFrom(source);
        }
        foreach (var original in sourceConfig.GetResources())
        {
            if (!target.HasResource(original.Gvk))
            {
                target.AddResource(original);
                continue;
            }
            var resource = target.GetResource(original.Gvk);
            resource.Core = !original.External && original.Core;
            resource.External = original.External;
            target.UpdateResource(resource);
        }
        store.Save();
    }

    private IReadOnlyList<IPlugin> ValidateBeforeClean(IConfig sourceConfig)
    {
        var projectVersion = sourceConfig.Version.IsSet
            ? sourceConfig.Version
            : _options.DefaultProjectVersion;
        projectVersion.Validate();

        var availablePlugins = _options.CollectAvailablePlugins();

        IReadOnlyList<string> pluginKeys;
        if (sourceConfig.PluginChain.Count > 0)
        {
            pluginKeys = sourceConfig.PluginChain;
        }
        else if (_options.DefaultPlugins.TryGetValue(projectVersion, out var defaults))
        {
            pluginKeys = defaults;
        }
        else
        {
            pluginKeys = [];
        }

        if (pluginKeys.Count == 0)
        {
            throw new InvalidOperationException(
                $"No plugins configured in PROJECT layout and no default plugins registered for project version '{projectVersion}'.");
        }

        var resolvedPlugins = PluginFilter.ResolvePlugins(availablePlugins, pluginKeys, projectVersion);

        // Also ensure optional plugins referenced in PROJECT.plugins are resolvable before modifying any files
        var deployImageResources = ReadDeployImageResources(sourceConfig);
        if (deployImageResources.Count > 0)
        {
            PluginFilter.ResolvePlugins(availablePlugins, [DeployImageV1Alpha1Plugin.CanonicalPluginKey], projectVersion);
        }

        if (HasPluginEntry(sourceConfig, new GrafanaV1AlphaPlugin()))
        {
            PluginFilter.ResolvePlugins(availablePlugins, [PluginKey.KeyFor(new GrafanaV1AlphaPlugin())], projectVersion);
        }

        if (TryDecodePluginEntry<AutoUpdatePluginConfig>(sourceConfig, new AutoUpdateV1AlphaPlugin(), out _))
        {
            PluginFilter.ResolvePlugins(availablePlugins, [PluginKey.KeyFor(new AutoUpdateV1AlphaPlugin())], projectVersion);
        }

        if (TryReadHelmConfig(sourceConfig) is not null)
        {
            PluginFilter.ResolvePlugins(availablePlugins, [PluginKey.KeyFor(new HelmV2AlphaPlugin())], projectVersion);
        }

        // Validate resources, single-group constraints, and controller uniqueness
        var resources = sourceConfig.GetResources();
        var multiGroup = sourceConfig.IsMultiGroup();
        string? singleGroupSeen = null;

        for (var i = 0; i < resources.Count; i++)
        {
            var res = resources[i];
            res.Validate();

            if (!multiGroup && res.HasApi())
            {
                if (singleGroupSeen is null)
                {
                    singleGroupSeen = res.Group;
                }
                else if (!string.Equals(singleGroupSeen, res.Group, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Multiple API groups ('{singleGroupSeen}' and '{res.Group}') are not allowed without multigroup enabled.");
                }
            }

            var namesA = res.GetControllerNames();
            for (var j = i + 1; j < resources.Count; j++)
            {
                var other = resources[j];
                var namesB = other.GetControllerNames();

                foreach (var nameA in namesA)
                {
                    foreach (var nameB in namesB)
                    {
                        if (!res.ControllerCollides(nameA, other, nameB, multiGroup))
                        {
                            continue;
                        }

                        // Multi-version shared controller: same Group + Kind, different Version, same controller name
                        var isSharedMultiVersionController =
                            string.Equals(res.Group, other.Group, StringComparison.Ordinal) &&
                            string.Equals(res.Kind, other.Kind, StringComparison.Ordinal) &&
                            !string.Equals(res.Version, other.Version, StringComparison.Ordinal) &&
                            string.Equals(nameA, nameB, StringComparison.Ordinal);

                        if (!isSharedMultiVersionController)
                        {
                            throw new InvalidOperationException(
                                $"Controller name '{nameA}' on '{res.Gvk}' collides with controller '{nameB}' on '{other.Gvk}'.");
                        }
                    }
                }
            }
        }

        return resolvedPlugins;
    }

    private static bool InitPluginsAcceptLicenseFlag(IReadOnlyList<IPlugin> resolvedPlugins)
    {
        foreach (var plugin in FlattenPlugins(resolvedPlugins))
        {
            if (plugin is not IInitPlugin initPlugin)
            {
                continue;
            }

            var flagSet = new PluginFlagSet();
            try
            {
                var command = initPlugin.GetInitSubcommand();
                if (command is IExternalSubcommand) continue;
                command.BindFlags(flagSet);
                if (flagSet.Contains("license"))
                {
                    return true;
                }
            }
            catch
            {
                // Best-effort flag probe.
            }
        }

        return false;
    }

    private static IEnumerable<IPlugin> FlattenPlugins(IEnumerable<IPlugin> plugins)
    {
        foreach (var plugin in plugins)
        {
            if (plugin is IBundle bundle)
            {
                foreach (var member in FlattenPlugins(bundle.Plugins))
                {
                    yield return member;
                }
            }
            else
            {
                yield return plugin;
            }
        }
    }

    private static void ReplayInit(CubebuilderCli cli, IConfig config, bool passLicenseNone)
    {
        var args = new List<string> { "init" };

        if (config.Version.IsSet)
        {
            args.Add("--project-version");
            args.Add(config.Version.ToString());
        }

        if (config.PluginChain.Count > 0)
        {
            args.Add("--plugins");
            args.Add(string.Join(',', config.PluginChain));
        }

        if (!string.IsNullOrWhiteSpace(config.Domain))
        {
            args.Add("--domain");
            args.Add(config.Domain);
        }

        if (!string.IsNullOrWhiteSpace(config.Repository))
        {
            args.Add("--repo");
            args.Add(config.Repository);
        }

        if (!string.IsNullOrWhiteSpace(config.ProjectName))
        {
            args.Add("--project-name");
            args.Add(config.ProjectName);
        }

        if (config.IsNamespaced())
        {
            args.Add("--namespaced");
        }

        if (passLicenseNone)
        {
            args.Add("--license");
            args.Add(BoilerplateHelper.LicenseNone);
        }

        RunOrThrow(cli, args, "init");
    }

    private static void ReplayStandardApiAndControllers(
        CubebuilderCli cli,
        IFileSystem outputFs,
        Resource resource,
        CSharpProjectSettings settings,
        bool multiGroup,
        HashSet<string> scaffoldedControllers)
    {
        var allControllerNames = resource.GetControllerNames();
        var pendingControllers = new List<string>();
        foreach (var name in allControllerNames)
        {
            var key = ControllerTrackingKey(resource, name, multiGroup);
            if (!scaffoldedControllers.Contains(key))
            {
                pendingControllers.Add(name);
            }
        }

        var defaultCtrlName = ResourceControllers.DefaultControllerName(resource.Kind);
        var singleDefaultController =
            pendingControllers.Count == 1 &&
            string.Equals(pendingControllers[0], defaultCtrlName, StringComparison.Ordinal);

        if (resource.External || resource.Core)
        {
            SeedBaseResourceInTargetProject(outputFs, resource);
        }

        if (resource.HasApi() && !resource.External && !resource.Core)
        {
            var args = BuildGvkArgs("api", resource, settings);
            args.Add("--resource=true");
            args.Add($"--namespaced={(resource.Api?.Namespaced ?? true ? "true" : "false")}");
            if (resource.Api?.Ssa == true)
            {
                args.Add("--ssa");
            }
            args.Add($"--controller={(singleDefaultController ? "true" : "false")}");

            RunOrThrow(cli, args, $"create api {resource.Gvk}");

            if (singleDefaultController)
            {
                scaffoldedControllers.Add(ControllerTrackingKey(resource, defaultCtrlName, multiGroup));
                return;
            }
        }

        foreach (var controllerName in pendingControllers)
        {
            var args = BuildGvkArgs("api", resource, settings);
            args.Add("--resource=false");
            args.Add("--controller=true");
            if (!string.Equals(controllerName, defaultCtrlName, StringComparison.Ordinal) || allControllerNames.Count > 1)
            {
                args.Add("--controller-name");
                args.Add(controllerName);
            }

            RunOrThrow(cli, args, $"create api (controller '{controllerName}') {resource.Gvk}");
            scaffoldedControllers.Add(ControllerTrackingKey(resource, controllerName, multiGroup));
        }

        // Imported types still need their package, Scheme and serializer registrations.
        // Webhook scaffolding already performs those registrations for webhook-only imports.
        if (!resource.HasApi() && allControllerNames.Count == 0 &&
            !resource.HasDefaultingWebhook() && !resource.HasValidationWebhook())
        {
            var args = BuildGvkArgs("api", resource, settings);
            args.Add("--resource=false");
            args.Add("--controller=false");
            RunOrThrow(cli, args, $"create api (metadata-only) {resource.Gvk}");
        }
    }

    private static void ReplayDeployImageResource(
        CubebuilderCli cli,
        IConfig sourceConfig,
        DeployImageResourceConfig diResource,
        CSharpProjectSettings settings,
        bool multiGroup,
        HashSet<string> scaffoldedControllers)
    {
        var args = new List<string>
        {
            "create",
            "api",
            "--plugins",
            DeployImageV1Alpha1Plugin.CanonicalPluginKey,
            "--version",
            diResource.Version,
            "--kind",
            diResource.Kind,
            "--image",
            diResource.Options.Image
        };

        if (!string.IsNullOrWhiteSpace(diResource.Group))
        {
            args.Add("--group");
            args.Add(diResource.Group);
        }

        if (!string.IsNullOrWhiteSpace(diResource.Options.ContainerCommand))
        {
            // Use '=' syntax so commands starting with '-' (e.g. "-c,echo hi") are not misparsed as CLI flags.
            args.Add($"--image-container-command={diResource.Options.ContainerCommand}");
        }

        if (!string.IsNullOrWhiteSpace(diResource.Options.ContainerPort))
        {
            args.Add("--image-container-port");
            args.Add(diResource.Options.ContainerPort);
        }

        if (!string.IsNullOrWhiteSpace(diResource.Options.RunAsUser))
        {
            args.Add("--run-as-user");
            args.Add(diResource.Options.RunAsUser);
        }

        // Preserve non-default namespaced/plural settings if present in source resources.
        var matchingRes = sourceConfig.GetResources().FirstOrDefault(r =>
            string.Equals(r.Group, diResource.Group, StringComparison.Ordinal) &&
            string.Equals(r.Version, diResource.Version, StringComparison.Ordinal) &&
            string.Equals(r.Kind, diResource.Kind, StringComparison.Ordinal));

        if (matchingRes is not null)
        {
            args.Add("--domain");
            args.Add(matchingRes.Domain);
            if (matchingRes.Api is not null && !matchingRes.Api.Namespaced)
            {
                args.Add("--namespaced=false");
            }

            if (!string.IsNullOrWhiteSpace(matchingRes.Plural) && !matchingRes.IsRegularPlural())
            {
                args.Add("--plural");
                args.Add(matchingRes.Plural);
            }
        }

        RunOrThrow(cli, args, $"create api (deploy-image) {diResource.Group}/{diResource.Version}/{diResource.Kind}");

        var defaultCtrlName = ResourceControllers.DefaultControllerName(diResource.Kind);
        var trackResource = matchingRes ?? new Resource
        {
            Gvk = new Gvk(diResource.Group, diResource.Domain, diResource.Version, diResource.Kind)
        };
        scaffoldedControllers.Add(ControllerTrackingKey(trackResource, defaultCtrlName, multiGroup));

        // Preserve any extra named controllers defined on the deploy-image resource
        if (matchingRes is not null)
        {
            foreach (var ctrlName in matchingRes.GetControllerNames())
            {
                var key = ControllerTrackingKey(matchingRes, ctrlName, multiGroup);
                if (scaffoldedControllers.Contains(key))
                {
                    continue;
                }

                var extraArgs = BuildGvkArgs("api", matchingRes, settings);
                extraArgs.Add("--resource=false");
                extraArgs.Add("--controller=true");
                extraArgs.Add("--controller-name");
                extraArgs.Add(ctrlName);

                RunOrThrow(cli, extraArgs, $"create api (deploy-image extra controller '{ctrlName}') {matchingRes.Gvk}");
                scaffoldedControllers.Add(key);
            }
        }
    }

    private static void EnsureResourceSeededForWebhook(
        CubebuilderCli cli,
        IFileSystem outputFs,
        Resource resource,
        CSharpProjectSettings settings)
    {
        var store = new YamlConfigStore(outputFs);
        store.Load();
        if (store.Config is not null && store.Config.HasResource(resource.Gvk))
        {
            return;
        }

        if (resource.External || resource.Core)
        {
            SeedBaseResourceInTargetProject(outputFs, resource);
            return;
        }

        var args = BuildGvkArgs("api", resource, settings);
        args.Add("--resource=false");
        args.Add("--controller=false");
        RunOrThrow(cli, args, $"create api (webhook target) {resource.Gvk}");
    }

    private static void SeedBaseResourceInTargetProject(IFileSystem outputFs, Resource sourceResource)
    {
        var store = new YamlConfigStore(outputFs);
        store.Load();
        var targetConfig = store.Config;
        if (targetConfig is null || targetConfig.HasResource(sourceResource.Gvk))
        {
            return;
        }

        var seed = new Resource
        {
            Gvk = sourceResource.Gvk.Copy(),
            Plural = sourceResource.Plural,
            Path = sourceResource.Path,
            External = sourceResource.External,
            Package = sourceResource.Package,
            Core = !sourceResource.External && sourceResource.Core,
            Api = sourceResource.HasApi() ? sourceResource.Api?.Copy() : null
        };

        targetConfig.UpdateResource(seed);
        store.Save();
    }

    private static string ControllerTrackingKey(Resource resource, string controllerName, bool multiGroup)
    {
        var groupScope = multiGroup ? resource.Group : string.Empty;
        var normalizedReconciler = ResourceControllers.NormalizeReconcilerName(controllerName, resource.Kind);
        return $"{groupScope}|{normalizedReconciler}";
    }

    private static void ReplayWebhook(CubebuilderCli cli, Resource resource, CSharpProjectSettings settings)
    {
        var args = BuildGvkArgs("webhook", resource, settings);

        if (resource.HasDefaultingWebhook())
        {
            args.Add("--defaulting");
            if (!string.IsNullOrWhiteSpace(resource.Webhooks?.DefaultingPath))
            {
                args.Add("--defaulting-path");
                args.Add(resource.Webhooks.DefaultingPath);
            }
        }

        if (resource.HasValidationWebhook())
        {
            args.Add("--programmatic-validation");
            if (!string.IsNullOrWhiteSpace(resource.Webhooks?.ValidationPath))
            {
                args.Add("--validation-path");
                args.Add(resource.Webhooks.ValidationPath);
            }
        }

        if (resource.HasConversionWebhook())
        {
            args.Add("--conversion");
            if (resource.Webhooks?.Spoke is { Count: > 0 } spokes)
            {
                args.Add("--spoke");
                args.Add(string.Join(',', spokes));
            }
        }

        RunOrThrow(cli, args, $"create webhook {resource.Gvk}");
    }

    private static void ReplayGrafanaPlugin(
        CubebuilderCli cli,
        IConfig sourceConfig,
        IFileSystem outputFs,
        string? preservedGrafanaConfig)
    {
        var plugin = new GrafanaV1AlphaPlugin();
        if (!HasPluginEntry(sourceConfig, plugin))
        {
            return;
        }

        var key = PluginKey.KeyFor(plugin);
        RunOrThrow(cli, ["edit", "--plugins", key], $"edit --plugins={key}");

        if (preservedGrafanaConfig is not null)
        {
            outputFs.WriteAllText(CustomMetricsConfigTemplate.DefaultConfigPath, preservedGrafanaConfig);
            RunOrThrow(cli, ["edit", "--plugins", key], $"edit --plugins={key} (custom metrics)");
        }
    }

    private static void ReplayAutoUpdatePlugin(CubebuilderCli cli, IConfig sourceConfig)
    {
        var plugin = new AutoUpdateV1AlphaPlugin();
        if (!TryDecodePluginEntry<AutoUpdatePluginConfig>(sourceConfig, plugin, out var cfg))
        {
            return;
        }

        var key = PluginKey.KeyFor(plugin);
        var args = new List<string> { "edit", "--plugins", key };
        if (cfg?.UseGhModels == true)
        {
            args.Add("--use-gh-models");
        }

        RunOrThrow(cli, args, $"edit --plugins={key}");
    }

    private void ReplayHelmPlugin(
        CubebuilderCli cli,
        HelmPluginConfig? helmConfig,
        IFileSystem outputFs,
        string? manifestsPath,
        string? preservedManifests)
    {
        if (helmConfig is null)
        {
            return;
        }

        var resolvedManifests = string.IsNullOrWhiteSpace(manifestsPath)
            ? HelmV2AlphaPlugin.DefaultManifestsFile
            : manifestsPath;
        var resolvedOutput = string.IsNullOrWhiteSpace(helmConfig.OutputDir)
            ? HelmV2AlphaPlugin.DefaultOutputDir
            : helmConfig.OutputDir;

        // Always overwrite any stale manifests file in the output directory with the preserved source manifests.
        if (preservedManifests is not null)
        {
            outputFs.WriteAllText(resolvedManifests, preservedManifests);
        }

        if (!outputFs.FileExists(resolvedManifests))
        {
            _options.Stderr.WriteLine(
                $"Warning: skipping helm plugin regeneration because manifests file '{resolvedManifests}' was not found.");
            return;
        }

        var helmPlugin = new HelmV2AlphaPlugin();
        var key = PluginKey.KeyFor(helmPlugin);
        if (preservedManifests is not null && IsDefaultHelmManifestsPath(resolvedManifests))
        {
            var replayManifests = $".cubebuilder-helm-replay-{Guid.NewGuid():N}.yaml";
            outputFs.WriteAllText(replayManifests, preservedManifests);
            try
            {
                RunOrThrow(
                    cli,
                    ["edit", "--plugins", key, "--manifests", replayManifests, "--output-dir", resolvedOutput, "--force"],
                    $"edit --plugins={key}");
            }
            finally
            {
                if (outputFs.FileExists(replayManifests))
                {
                    outputFs.DeleteFile(replayManifests);
                }
            }

            var store = new YamlConfigStore(outputFs);
            store.Load();
            var targetConfig = store.Config!;
            var configKey = PluginKey.GetPluginKeyForConfig(targetConfig.PluginChain, helmPlugin);
            targetConfig.EncodePluginConfig(configKey, new HelmPluginConfig
            {
                ManifestsFile = resolvedManifests,
                OutputDir = resolvedOutput
            });
            store.Save();
            return;
        }

        RunOrThrow(
            cli,
            ["edit", "--plugins", key, "--manifests", resolvedManifests, "--output-dir", resolvedOutput, "--force"],
            $"edit --plugins={key}");
    }

    private static bool IsDefaultHelmManifestsPath(string path)
    {
        var normalized = path.Replace('\\', '/').Trim();
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return string.Equals(normalized, HelmV2AlphaPlugin.DefaultManifestsFile, StringComparison.Ordinal);
    }

    private static HelmPluginConfig? TryReadHelmConfig(IConfig config)
    {
        return TryDecodePluginEntry<HelmPluginConfig>(config, new HelmV2AlphaPlugin(), out var cfg)
            ? cfg ?? new HelmPluginConfig()
            : null;
    }

    private static List<DeployImageResourceConfig> ReadDeployImageResources(IConfig config)
    {
        if (!TryDecodePluginEntry<DeployImagePluginConfig>(config, new DeployImageV1Alpha1Plugin(), out var cfg)
            || cfg?.Resources is null)
        {
            return [];
        }

        // Deduplicate by Group/Version/Kind keeping the last entry (matching Kubebuilder).
        var unique = new List<DeployImageResourceConfig>();
        var indexByGvk = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in cfg.Resources)
        {
            var key = $"{entry.Group}|{entry.Version}|{entry.Kind}";
            if (indexByGvk.TryGetValue(key, out var existingIdx))
            {
                unique[existingIdx] = entry;
            }
            else
            {
                indexByGvk[key] = unique.Count;
                unique.Add(entry);
            }
        }

        return unique;
    }

    private static bool HasPluginEntry(IConfig config, IPlugin plugin)
    {
        var configKey = PluginKey.GetPluginKeyForConfig(config.PluginChain, plugin);
        var canonicalKey = PluginKey.KeyFor(plugin);
        return config.HasPluginConfig(configKey) || config.HasPluginConfig(canonicalKey);
    }

    private static bool TryDecodePluginEntry<T>(IConfig config, IPlugin plugin, out T? value)
    {
        var configKey = PluginKey.GetPluginKeyForConfig(config.PluginChain, plugin);
        if (config.TryDecodePluginConfig(configKey, out value))
        {
            return true;
        }

        var canonicalKey = PluginKey.KeyFor(plugin);
        if (!string.Equals(configKey, canonicalKey, StringComparison.Ordinal) &&
            config.TryDecodePluginConfig(canonicalKey, out value))
        {
            return true;
        }

        value = default;
        return false;
    }

    private static List<string> BuildGvkArgs(string subcmd, Resource resource, CSharpProjectSettings settings)
    {
        var args = new List<string> { "create", subcmd };
        if (resource.External && !string.IsNullOrEmpty(resource.Path))
        {
            args.AddRange(["--external-api-path", CSharpNaming.ExternalNamespace(resource.Path)]);
            if (resource.Domain.Length > 0) args.AddRange(["--external-api-domain", resource.Domain]);
            if (resource.Package.Length > 0) args.AddRange(["--external-api-module", resource.Package]);
            args.Add(settings.IsExternalNamespaced(resource) ? "--namespaced=true" : "--namespaced=false");
        }
        else
        {
            args.AddRange(["--domain", resource.Domain]);
        }

        if (!string.IsNullOrWhiteSpace(resource.Group))
        {
            args.Add("--group");
            args.Add(resource.Group);
        }

        args.Add("--version");
        args.Add(resource.Version);
        args.Add("--kind");
        args.Add(resource.Kind);

        if (!string.IsNullOrWhiteSpace(resource.Plural) && !resource.IsRegularPlural())
        {
            args.Add("--plural");
            args.Add(resource.Plural);
        }

        return args;
    }

    private static string NormalizeDirPath(string path) =>
        FileSystemPathGuard.TrimTrailingSeparatorsPreservingRoot(path).Replace('\\', '/');

    private static void RunOrThrow(CubebuilderCli cli, List<string> args, string stepDescription)
    {
        var exitCode = cli.Run(args.ToArray());
        if (exitCode != 0)
        {
            throw new InvalidOperationException(
                $"alpha generate failed during '{stepDescription}' (exit code {exitCode}).");
        }
    }
}
