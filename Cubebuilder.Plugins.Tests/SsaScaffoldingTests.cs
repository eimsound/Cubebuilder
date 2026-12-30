using Cubebuilder.Core.Config;
using Cubebuilder.Core.Machinery;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;
using Cubebuilder.Plugins.CSharp;
using Cubebuilder.Plugins.CSharp.DeployImage.V1Alpha1;
using Cubebuilder.Plugins.CSharp.DeployImage.V1Alpha1.Scaffolds;
using Cubebuilder.Plugins.CSharp.V1;
using Cubebuilder.Plugins.CSharp.V1.Scaffolds;
using KubeMachinery.FileSystem;
using Xunit;

namespace Cubebuilder.Plugins.Tests;

public sealed class SsaScaffoldingTests
{
    private static (InMemoryFileSystem Fs, ConfigV3 Config) InitProject(
        bool multiGroup = false,
        string license = "apache2")
    {
        var fs = new InMemoryFileSystem();
        var config = new ConfigV3();
        var init = new CSharpV1Plugin().GetInitSubcommand();
        var flags = new PluginFlagSet();
        init.BindFlags(flags);
        flags.SetValue("domain", "test.io");
        flags.SetValue("project-name", "ssa-operator");
        flags.SetValue("multigroup", multiGroup);
        flags.SetValue("license", license);
        flags.SetValue("skip-dotnet-version-check", true);
        flags.SetValue("fetch-deps", false);

        init.InjectConfig(config);
        init.PreScaffold(fs);
        init.Scaffold(fs);
        return (fs, config);
    }

    private static Resource SsaResource(
        string kind,
        bool ssa,
        string group = "crew",
        string version = "v1",
        bool namespaced = true,
        string? plural = null) =>
        new()
        {
            Gvk = new Gvk(group, "test.io", version, kind),
            Plural = plural ?? Resource.RegularPlural(kind),
            Api = new ResourceApi { CrdVersion = "v1", Namespaced = namespaced, Ssa = ssa }
        };

    private static List<string> RunCreateApi(
        IFileSystem fs,
        IConfig config,
        string kind,
        string group = "crew",
        string version = "v1",
        bool doApi = true,
        bool doController = true,
        bool namespaced = true,
        bool? ssa = null,
        bool force = false,
        string plural = "",
        string controllerName = "")
    {
        var warnings = new List<string>();
        var subcmd = (CSharpV1CreateApiSubcommand)new CSharpV1Plugin().GetCreateApiSubcommand();
        subcmd.SetWarningWriter(warnings.Add);

        var flags = new PluginFlagSet();
        subcmd.BindFlags(flags);
        flags.SetValue("resource", doApi);
        flags.SetValue("controller", doController);
        flags.SetValue("namespaced", namespaced);
        flags.SetValue("force", force);
        flags.SetValue("make", false);
        if (!string.IsNullOrEmpty(plural))
        {
            flags.SetValue("plural", plural);
        }

        if (!string.IsNullOrEmpty(controllerName))
        {
            flags.SetValue("controller-name", controllerName);
        }

        if (ssa.HasValue)
        {
            flags.SetValue("ssa", ssa.Value, isExplicit: true);
        }

        var resource = new Resource
        {
            Gvk = new Gvk(group, config.Domain, version, kind),
            Plural = string.IsNullOrEmpty(plural) ? Resource.RegularPlural(kind) : plural,
            Api = new ResourceApi(),
            Webhooks = new ResourceWebhooks()
        };

        subcmd.InjectConfig(config);
        subcmd.InjectResource(resource);
        subcmd.PreScaffold(fs);
        subcmd.Scaffold(fs);
        return warnings;
    }

    // --- Flag binding & InjectResource validation ---

    [Fact]
    public void CreateApi_Metadata_DocumentsSsaExample()
    {
        var subcmd = new CSharpV1Plugin().GetCreateApiSubcommand();
        var meta = new SubcommandMetadata();
        subcmd.UpdateMetadata(new CommandMetadata("cubebuilder"), meta);

        Assert.Contains("--ssa", meta.Examples);
    }

    [Fact]
    public void CreateApi_RejectsSsaWithoutResource()
    {
        var (fs, config) = InitProject();

        var ex = Assert.Throws<InvalidOperationException>(() =>
            RunCreateApi(fs, config, "Captain", doApi: false, doController: true, ssa: true));

        Assert.Contains("'--ssa' can only be used when creating an API resource ('--resource=true')", ex.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateApi_RejectsExplicitSsaFalse(bool? existingSsa)
    {
        var (fs, config) = InitProject();
        if (existingSsa.HasValue)
        {
            RunCreateApi(fs, config, "Captain", ssa: existingSsa.Value ? true : null);
        }

        var ex = Assert.Throws<InvalidOperationException>(() =>
            RunCreateApi(fs, config, "Captain", ssa: false, force: true));

        Assert.Contains("'--ssa=false' is not supported", ex.Message);
        if (existingSsa.HasValue)
        {
            Assert.Equal(existingSsa.Value, config.GetResource(new Gvk("crew", "test.io", "v1", "Captain")).Api!.Ssa);
        }
    }

    [Fact]
    public void CreateApi_RejectsAddingSsaToExistingNonSsaApiOnForce()
    {
        var (fs, config) = InitProject();
        RunCreateApi(fs, config, "Captain");

        var ex = Assert.Throws<InvalidOperationException>(() =>
            RunCreateApi(fs, config, "Captain", ssa: true, force: true));

        Assert.Contains("Unable to add '--ssa' to the existing API crew/v1, Kind=Captain", ex.Message);
        Assert.False(config.GetResource(new Gvk("crew", "test.io", "v1", "Captain")).Api!.Ssa);
    }

    [Theory]
    [InlineData(true, null, true)]
    [InlineData(true, true, true)]
    [InlineData(false, null, false)]
    public void CreateApi_ForcePreservesTrackedSsaSetting(bool storedSsa, bool? rerunFlag, bool expectedSsa)
    {
        var (fs, config) = InitProject();
        RunCreateApi(fs, config, "Captain", ssa: storedSsa ? true : null);

        RunCreateApi(fs, config, "Captain", ssa: rerunFlag, force: true);

        Assert.Equal(expectedSsa, config.GetResource(new Gvk("crew", "test.io", "v1", "Captain")).Api!.Ssa);
        var types = fs.ReadAllText("Api/V1/Captain.cs");
        if (expectedSsa)
        {
            Assert.Contains("// +genclient", types);
            Assert.Contains("// +kubebuilder:ac:generate=true", types);
            Assert.DoesNotContain("+kubebuilder:ac:generate=false", types);
        }
        else
        {
            Assert.DoesNotContain("+genclient", types);
            Assert.DoesNotContain("+kubebuilder:ac:generate", types);
        }
    }

    [Fact]
    public void CreateApi_NewApiDoesNotInheritSsaFromAnotherKind()
    {
        var (fs, config) = InitProject();
        RunCreateApi(fs, config, "Navigator", ssa: true);
        RunCreateApi(fs, config, "Captain");

        Assert.True(config.GetResource(new Gvk("crew", "test.io", "v1", "Navigator")).Api!.Ssa);
        Assert.False(config.GetResource(new Gvk("crew", "test.io", "v1", "Captain")).Api!.Ssa);
    }

    [Fact]
    public void CreateApi_ResourceFalsePreservesExistingSsaOnControllerCreation()
    {
        var (fs, config) = InitProject();
        RunCreateApi(fs, config, "Admiral", doApi: true, doController: false, ssa: true);
        Assert.False(fs.FileExists("Controllers/AdmiralReconciler.cs"));

        RunCreateApi(fs, config, "Admiral", doApi: false, doController: true);

        var admiral = config.GetResource(new Gvk("crew", "test.io", "v1", "Admiral"));
        Assert.True(admiral.Api!.Ssa);
        Assert.Equal(["admiral"], admiral.GetControllerNames());
        Assert.True(fs.FileExists("Controllers/AdmiralReconciler.cs"));
        Assert.Contains("// +genclient", fs.ReadAllText("Api/V1/Admiral.cs"));
        Assert.Contains("// +kubebuilder:ac:generate=true", fs.ReadAllText("Api/V1/Admiral.cs"));
    }

    // --- Package & Project boundary queries ---

    [Fact]
    public void HasSsaInPackage_RespectsGroupVersionAndDirectoryBoundaries()
    {
        var config = new ConfigV3 { Domain = "test.io", ProjectName = "ssa-operator" };
        var navigator = SsaResource("Navigator", ssa: true, group: "crew", version: "v1");
        var captain = SsaResource("Captain", ssa: false, group: "crew", version: "v1");
        var captainV2 = SsaResource("Captain", ssa: false, group: "crew", version: "v2");
        var prawn = SsaResource("Prawn", ssa: false, group: "sea-creatures", version: "v1");
        config.AddResource(navigator);
        config.AddResource(captain);
        config.AddResource(captainV2);
        config.AddResource(prawn);

        Assert.True(SsaScaffolding.HasSsaInPackage(config, captain));
        Assert.False(SsaScaffolding.HasSsaInPackage(config, navigator));
        Assert.False(SsaScaffolding.HasSsaInPackage(config, captainV2));
        Assert.False(SsaScaffolding.HasSsaInPackage(config, prawn));

        // Transitioning to multigroup keeps pre-multigroup Api/V1 separate from Api/Crew/V1.
        var migratedConfig = new ConfigV3 { Domain = "test.io", ProjectName = "ssa-operator" };
        migratedConfig.SetMultiGroup();
        var preMultiGroupNavigator = SsaResource("Navigator", ssa: true, group: "crew", version: "v1");
        preMultiGroupNavigator.Path = "SsaOperator.Api.V1";
        migratedConfig.AddResource(preMultiGroupNavigator);
        var groupedKind = SsaResource("Sailor", ssa: false, group: "crew", version: "v1");
        groupedKind.Path = "SsaOperator.Api.Crew.V1";
        Assert.False(SsaScaffolding.HasSsaInPackage(migratedConfig, groupedKind));
    }

    [Fact]
    public void IsFirstSsaApi_DetectsExistingSsaAcrossProject()
    {
        var config = new ConfigV3 { Domain = "test.io" };
        var captain = SsaResource("Captain", ssa: false);
        var navigator = SsaResource("Navigator", ssa: true);
        var prawn = SsaResource("Prawn", ssa: true, group: "ship", version: "v2");

        config.AddResource(captain);
        config.AddResource(navigator);
        Assert.True(SsaScaffolding.IsFirstSsaApi(config, navigator));

        config.AddResource(prawn);
        Assert.False(SsaScaffolding.IsFirstSsaApi(config, prawn));
    }

    // --- Template rendering ---

    [Fact]
    public void ApiTypesTemplate_EmitsExpectedSsaAndOptOutMarkers()
    {
        string Render(Resource res, bool skipApplyConfig)
        {
            var fs = new InMemoryFileSystem();
            var config = new ConfigV3 { Domain = "test.io", ProjectName = "ssa-operator" };
            var engine = new ScaffoldEngine(fs, config, "/* boilerplate */", res);
            engine.Execute(new ApiTypesTemplate { SkipApplyConfig = skipApplyConfig });
            return fs.ReadAllText($"Api/{CSharpNaming.GetVersionSegment(res.Version)}/{res.Kind}.cs");
        }

        // SSA namespaced
        var ssaNamespaced = Render(SsaResource("Navigator", ssa: true, namespaced: true), skipApplyConfig: false);
        Assert.Contains("// +genclient\n// +kubebuilder:ac:generate=true\n[KubebuilderObject(Root = true)]", ssaNamespaced);
        Assert.DoesNotContain("+genclient:nonNamespaced", ssaNamespaced);
        Assert.DoesNotContain("+kubebuilder:ac:generate=false", ssaNamespaced);

        // SSA cluster-scoped with custom plural
        var ssaCluster = Render(SsaResource("Admiral", ssa: true, namespaced: false, plural: "admirales"), skipApplyConfig: false);
        Assert.Contains("// +genclient\n// +genclient:nonNamespaced\n// +kubebuilder:ac:generate=true\n[KubebuilderObject(Root = true)]", ssaCluster);
        Assert.Contains("Plural = \"admirales\"", ssaCluster);
        Assert.Contains("Scope = ResourceScope.Cluster", ssaCluster);

        // Opt-out in SSA package
        var optedOut = Render(SsaResource("Captain", ssa: false, namespaced: false), skipApplyConfig: true);
        Assert.Contains("// +kubebuilder:ac:generate=false\n[KubebuilderObject(Root = true)]", optedOut);
        Assert.Contains("Scope = ResourceScope.Cluster", optedOut);
        Assert.DoesNotContain("+genclient", optedOut);

        // Default non-SSA
        var plain = Render(SsaResource("Captain", ssa: false), skipApplyConfig: false);
        Assert.DoesNotContain("+genclient", plain);
        Assert.DoesNotContain("+kubebuilder:ac:generate", plain);
    }

    [Fact]
    public void GroupVersionInfoTemplate_EmitsPackageMarkerOnlyWhenSsaEnabledAndPreservesSpacing()
    {
        var fs = new InMemoryFileSystem();
        var config = new ConfigV3 { Domain = "test.io", ProjectName = "ssa-operator" };

        new ScaffoldEngine(fs, config, string.Empty, SsaResource("Captain", ssa: false, version: "v1"))
            .Execute(new GroupVersionInfoTemplate());
        var plainGvi = fs.ReadAllText("Api/V1/GroupVersionInfo.cs");
        Assert.DoesNotContain("+kubebuilder:ac:generate", plainGvi);
        Assert.Contains("using KubeMachinery.Schema;\n\nnamespace SsaOperator.Api.V1;", plainGvi);

        new ScaffoldEngine(fs, config, string.Empty, SsaResource("Navigator", ssa: true, version: "v2"))
            .Execute(new GroupVersionInfoTemplate());
        var ssaGvi = fs.ReadAllText("Api/V2/GroupVersionInfo.cs");
        Assert.Contains("using KubeMachinery.Schema;\n\n// +kubebuilder:ac:generate=true\nnamespace SsaOperator.Api.V2;", ssaGvi);
    }

    // --- OptOutExistingKinds, UpdateGroupVersionInfo, WarnUntrackedKinds ---

    [Fact]
    public void MixedPackageScaffolding_OptsOutExistingAndLaterNonSsaKinds_AndRespectsManualUserOptIn()
    {
        var (fs, config) = InitProject();

        // 1. Plain Captain first -> no SSA markers anywhere
        RunCreateApi(fs, config, "Captain");
        Assert.DoesNotContain("+kubebuilder:ac:generate", fs.ReadAllText("Api/V1/Captain.cs"));
        Assert.DoesNotContain("+kubebuilder:ac:generate", fs.ReadAllText("Api/V1/GroupVersionInfo.cs"));

        // 2. First SSA kind Navigator in same package -> updates GroupVersionInfo, Makefile, and opts out Captain
        RunCreateApi(fs, config, "Navigator", ssa: true);
        Assert.Contains("// +kubebuilder:ac:generate=true\nnamespace SsaOperator.Api.V1;", fs.ReadAllText("Api/V1/GroupVersionInfo.cs"));
        Assert.Contains("// +kubebuilder:ac:generate=false\n[KubebuilderObject(Root = true)]", fs.ReadAllText("Api/V1/Captain.cs"));
        Assert.Contains("applyconfiguration:headerFile=\"hack/boilerplate.cs.txt\"", fs.ReadAllText("Makefile"));

        // 3. Plain kind created later in same package -> scaffolded with opt-out marker
        RunCreateApi(fs, config, "Boatswain");
        Assert.Contains("// +kubebuilder:ac:generate=false\n[KubebuilderObject(Root = true)]", fs.ReadAllText("Api/V1/Boatswain.cs"));
        Assert.DoesNotContain("+genclient", fs.ReadAllText("Api/V1/Boatswain.cs"));

        // 4. User manually removes opt-out marker from Captain (opting it in)
        var optedInCaptain = fs.ReadAllText("Api/V1/Captain.cs").Replace("// +kubebuilder:ac:generate=false\n", string.Empty, StringComparison.Ordinal);
        fs.WriteAllText("Api/V1/Captain.cs", optedInCaptain);

        // 5. Adding another SSA kind OR force-recreating Navigator must NOT re-add Captain's opt-out marker
        RunCreateApi(fs, config, "Sailor", ssa: true);
        Assert.Equal(optedInCaptain, fs.ReadAllText("Api/V1/Captain.cs"));

        RunCreateApi(fs, config, "Navigator", ssa: true, force: true);
        Assert.Equal(optedInCaptain, fs.ReadAllText("Api/V1/Captain.cs"));

        // 6. Plain kind in another version v2 -> untouched by v1's SSA
        RunCreateApi(fs, config, "Deckhand", version: "v2");
        Assert.DoesNotContain("+kubebuilder:ac:generate", fs.ReadAllText("Api/V2/GroupVersionInfo.cs"));
        Assert.DoesNotContain("+kubebuilder:ac:generate", fs.ReadAllText("Api/V2/Deckhand.cs"));
    }

    [Fact]
    public void OptOutExistingKinds_HandlesIdempotencyManualTrueCommentAnchorAndMissingFiles()
    {
        var fs = new InMemoryFileSystem();
        var config = new ConfigV3 { Domain = "test.io", ProjectName = "ssa-operator" };
        var captain = SsaResource("Captain", ssa: false);
        var manualTrue = SsaResource("Manual", ssa: false);
        var commentAnchor = SsaResource("Commented", ssa: false);
        var missing = SsaResource("Ghost", ssa: false);
        var otherVer = SsaResource("OtherVer", ssa: false, version: "v2");
        var navigator = SsaResource("Navigator", ssa: true);

        foreach (var r in new[] { captain, manualTrue, commentAnchor, missing, otherVer, navigator })
        {
            config.AddResource(r);
        }

        fs.WriteAllText("Api/V1/Captain.cs", "namespace SsaOperator.Api.V1;\n[KubebuilderObject(Root = true)]\npublic partial class Captain {}\n");
        var manualSrc = "namespace SsaOperator.Api.V1;\n// +kubebuilder:ac:generate=true\n[KubebuilderObject(Root = true)]\npublic partial class Manual {}\n";
        fs.WriteAllText("Api/V1/Manual.cs", manualSrc);
        fs.WriteAllText("Api/V1/Commented.cs", "namespace SsaOperator.Api.V1;\n// +kubebuilder:object:root=true\npublic partial class Commented {}\n");
        var otherVerSrc = "namespace SsaOperator.Api.V2;\n[KubebuilderObject(Root = true)]\npublic partial class OtherVer {}\n";
        fs.WriteAllText("Api/V2/OtherVer.cs", otherVerSrc);

        var warnings = new List<string>();
        SsaScaffolding.OptOutExistingKinds(fs, config, navigator, warnings.Add);
        SsaScaffolding.OptOutExistingKinds(fs, config, navigator, warnings.Add);

        var captainContent = fs.ReadAllText("Api/V1/Captain.cs");
        Assert.Contains("// +kubebuilder:ac:generate=false\n[KubebuilderObject(Root = true)]", captainContent);
        Assert.Equal(1, CountOccurrences(captainContent, "+kubebuilder:ac:generate=false"));
        Assert.Equal(manualSrc, fs.ReadAllText("Api/V1/Manual.cs"));
        Assert.Contains("// +kubebuilder:object:root=true\n// +kubebuilder:ac:generate=false", fs.ReadAllText("Api/V1/Commented.cs"));
        Assert.Equal(otherVerSrc, fs.ReadAllText("Api/V2/OtherVer.cs"));
        Assert.Contains(warnings, w => w.Contains("Ghost.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void UpdateGroupVersionInfo_WarnsWithoutEchoingContentOnCustomizedOrMissingFile()
    {
        var fs = new InMemoryFileSystem();
        var config = new ConfigV3 { Domain = "test.io", ProjectName = "ssa-operator" };
        var navigator = SsaResource("Navigator", ssa: true);
        config.AddResource(navigator);

        // Missing file
        var warnings = new List<string>();
        SsaScaffolding.UpdateGroupVersionInfo(fs, config, navigator, warnings.Add);
        Assert.Contains(warnings, w => w.Contains("file not found", StringComparison.Ordinal) && w.Contains("+kubebuilder:ac:generate=true", StringComparison.Ordinal));

        // Customized file without expected file-scoped namespace anchor
        const string customized = "// Custom file body secret-marker\nnamespace Custom.Namespace { public static class GroupVersionInfo {} }\n";
        fs.WriteAllText("Api/V1/GroupVersionInfo.cs", customized);
        warnings.Clear();
        SsaScaffolding.UpdateGroupVersionInfo(fs, config, navigator, warnings.Add);
        Assert.Single(warnings);
        Assert.Contains("+kubebuilder:ac:generate=true", warnings[0]);
        Assert.DoesNotContain("secret-marker", warnings[0]);
        Assert.Equal(customized, fs.ReadAllText("Api/V1/GroupVersionInfo.cs"));
    }

    [Fact]
    public void WarnUntrackedKinds_WarnsOnlyOnUntrackedSourceFiles()
    {
        var (fs, config) = InitProject();
        fs.WriteAllText("Api/V1/ManualApi.cs", "namespace SsaOperator.Api.V1; public partial class ManualApi {}");
        fs.WriteAllText("Api/V1/DeepCopy.g.cs", "// generated");
        fs.WriteAllText("Api/V1/zz_generated.deepcopy.cs", "// generated");

        var warnings = RunCreateApi(fs, config, "Navigator", ssa: true);

        var warning = Assert.Single(warnings, w => w.Contains("not tracked in the PROJECT file", StringComparison.Ordinal));
        Assert.Contains("Api/V1/ManualApi.cs", warning);
        Assert.DoesNotContain(warnings, w => w.Contains("DeepCopy.g.cs", StringComparison.Ordinal));
        Assert.DoesNotContain(warnings, w => w.Contains("zz_generated", StringComparison.Ordinal));
    }

    // --- Makefile manifests & headerFile updates ---

    [Fact]
    public void AddApplyConfigGenToMakefile_UpdatesWithAndWithoutBoilerplate_AndIsIdempotent()
    {
        const string manifestsHelp = "manifests: ## Generate WebhookConfiguration, ClusterRole and CustomResourceDefinition objects.";
        const string manifestsLine = "$(CONTROLLER_GEN) rbac:roleName=manager-role crd webhook paths=\"./...\" output:crd:artifacts:config=config/crd/bases";

        var fs = new InMemoryFileSystem();
        fs.WriteAllText("Makefile", manifestsHelp + "\n\t" + manifestsLine + "\n");

        Assert.True(SsaScaffolding.AddApplyConfigGenToMakefile(fs, "Makefile", CSharpPluginConstants.BoilerplatePath));
        var first = fs.ReadAllText("Makefile");
        Assert.Contains(SsaScaffolding.ManifestsGeneratorsWithSsa(CSharpPluginConstants.BoilerplatePath) + " paths=\"./...\"", first);
        Assert.Contains(SsaScaffolding.ManifestsHelpWithSsa, first);

        // Second run is a no-op
        Assert.False(SsaScaffolding.AddApplyConfigGenToMakefile(fs, "Makefile", CSharpPluginConstants.BoilerplatePath));
        Assert.Equal(first, fs.ReadAllText("Makefile"));

        // Without boilerplate -> bare applyconfiguration (no headerFile)
        fs.WriteAllText("Makefile", manifestsHelp + "\n\t" + manifestsLine + "\n");
        Assert.True(SsaScaffolding.AddApplyConfigGenToMakefile(fs, "Makefile", string.Empty));
        var noBp = fs.ReadAllText("Makefile");
        Assert.Contains("rbac:roleName=manager-role crd webhook applyconfiguration paths=\"./...\"", noBp);
        Assert.DoesNotContain("headerFile", noBp);
    }

    [Theory]
    [InlineData("$(CONTROLLER_GEN) rbac:roleName=manager-role crd webhook paths=\"./...\" # TODO: add applyconfiguration")]
    [InlineData("$(CONTROLLER_GEN) rbac:roleName=manager-role crd webhook paths=\"./...\"\n\t@echo \"generated applyconfiguration\"")]
    [InlineData("$(CONTROLLER_GEN) rbac:roleName=manager-role crd webhook paths=\"./...\"\n\t@echo controller-gen applyconfiguration")]
    public void AddApplyConfigGenToMakefile_IgnoresCommentsAndNonControllerGenCommands(string recipe)
    {
        var fs = new InMemoryFileSystem();
        var content = "# applyconfiguration comment\n" +
                      "manifests: controller-gen ## Generate WebhookConfiguration, ClusterRole and CustomResourceDefinition objects.\n\t" +
                      recipe + "\n" +
                      "applyconfigs:\n\t@echo applyconfiguration\n";
        fs.WriteAllText("Makefile", content);

        Assert.True(SsaScaffolding.AddApplyConfigGenToMakefile(fs, "Makefile", CSharpPluginConstants.BoilerplatePath));
        Assert.Contains("applyconfiguration:headerFile=\"hack/boilerplate.cs.txt\"", fs.ReadAllText("Makefile"));
    }

    [Theory]
    [InlineData("\"$(CONTROLLER_GEN)\" rbac:roleName=manager-role crd webhook paths=\"./...\"\n\t\"$(CONTROLLER_GEN)\" applyconfiguration paths=\"./...\"")]
    [InlineData("\"$(CONTROLLER_GEN)\" rbac:roleName=manager-role crd webhook \\\n\t\tapplyconfiguration paths=\"./...\"")]
    [InlineData("\"$(CONTROLLER_GEN)\" rbac:roleName=manager-role crd webhook \\\n    applyconfiguration paths=\"./...\"")]
    [InlineData("cd . && \"$(CONTROLLER_GEN)\" rbac:roleName=manager-role crd webhook applyconfiguration paths=\"./...\"")]
    [InlineData("DOTNET_CLI_HOME=/tmp \"$(CONTROLLER_GEN)\" rbac:roleName=manager-role crd webhook applyconfiguration paths=\"./...\"")]
    public void AddApplyConfigGenToMakefile_SkipsRecipeAlreadyRunningApplyConfiguration(string recipe)
    {
        var fs = new InMemoryFileSystem();
        var content = "manifests: controller-gen ## Generate WebhookConfiguration, ClusterRole and CustomResourceDefinition objects.\n\t" + recipe + "\n";
        fs.WriteAllText("Makefile", content);

        Assert.False(SsaScaffolding.AddApplyConfigGenToMakefile(fs, "Makefile", CSharpPluginConstants.BoilerplatePath));
        Assert.Equal(content, fs.ReadAllText("Makefile"));
    }

    [Fact]
    public void AddApplyConfigGenToMakefile_UpdatesOnlyManifestsTarget_AndFailsAtomicallyOnCustomizedMakefile()
    {
        const string line = "$(CONTROLLER_GEN) rbac:roleName=manager-role crd webhook paths=\"./...\"";
        var fs = new InMemoryFileSystem();

        // Only manifests target updated, not manifests-fast
        fs.WriteAllText("Makefile",
            "manifests-fast: controller-gen\n\t" + line + "\n" +
            "manifests: ## Generate WebhookConfiguration, ClusterRole and CustomResourceDefinition objects.\n\t" + line + "\n");
        Assert.True(SsaScaffolding.AddApplyConfigGenToMakefile(fs, "Makefile", CSharpPluginConstants.BoilerplatePath));
        var updated = fs.ReadAllText("Makefile");
        Assert.Equal(1, CountOccurrences(updated, "applyconfiguration:headerFile"));
        Assert.Contains("manifests-fast: controller-gen\n\t" + line, updated);

        // Customized help -> throws and leaves file untouched
        const string customHelp = "manifests: ## My custom help\n\t" + line + "\n";
        fs.WriteAllText("Makefile", customHelp);
        Assert.Throws<InvalidOperationException>(() =>
            SsaScaffolding.AddApplyConfigGenToMakefile(fs, "Makefile", CSharpPluginConstants.BoilerplatePath));
        Assert.Equal(customHelp, fs.ReadAllText("Makefile"));

        // Customized recipe -> throws and leaves file untouched
        const string customRecipe = "manifests: ## Generate WebhookConfiguration, ClusterRole and CustomResourceDefinition objects.\n\tcustom-gen paths=\"./...\"\n";
        fs.WriteAllText("Makefile", customRecipe);
        Assert.Throws<InvalidOperationException>(() =>
            SsaScaffolding.AddApplyConfigGenToMakefile(fs, "Makefile", CSharpPluginConstants.BoilerplatePath));
        Assert.Equal(customRecipe, fs.ReadAllText("Makefile"));

        // UpdateMakefile catches and warns without failing
        var warnings = new List<string>();
        SsaScaffolding.UpdateMakefile(fs, CSharpPluginConstants.BoilerplatePath, warnings.Add);
        Assert.Single(warnings);
        Assert.Contains("applyconfiguration:headerFile=\"hack/boilerplate.cs.txt\"", warnings[0]);
        Assert.Equal(customRecipe, fs.ReadAllText("Makefile"));
    }

    [Fact]
    public void SetMakefileHeaderFile_UpdatesObjectAndApplyConfigurationTogether_AndPreservesCustomHeaderFiles()
    {
        var fs = new InMemoryFileSystem();
        const string withHeader =
            "manifests: controller-gen\n" +
            "\t\"$(CONTROLLER_GEN)\" rbac:roleName=manager-role crd webhook applyconfiguration:headerFile=\"hack/boilerplate.cs.txt\" paths=\"./...\"\n" +
            "generate: controller-gen\n" +
            "\t\"$(CONTROLLER_GEN)\" object:headerFile=\"hack/boilerplate.cs.txt\",year=$(YEAR) paths=\"./...\"\n";
        const string withoutHeader =
            "manifests: controller-gen\n" +
            "\t\"$(CONTROLLER_GEN)\" rbac:roleName=manager-role crd webhook applyconfiguration paths=\"./...\"\n" +
            "generate: controller-gen\n" +
            "\t\"$(CONTROLLER_GEN)\" object paths=\"./...\"\n";

        fs.WriteAllText("Makefile", withHeader);
        Assert.True(SsaScaffolding.SetMakefileHeaderFile(fs, "Makefile", string.Empty));
        Assert.Equal(withoutHeader, fs.ReadAllText("Makefile"));
        Assert.False(SsaScaffolding.SetMakefileHeaderFile(fs, "Makefile", string.Empty));

        Assert.True(SsaScaffolding.SetMakefileHeaderFile(fs, "Makefile", CSharpPluginConstants.BoilerplatePath));
        Assert.Equal(withHeader, fs.ReadAllText("Makefile"));
        Assert.False(SsaScaffolding.SetMakefileHeaderFile(fs, "Makefile", CSharpPluginConstants.BoilerplatePath));

        // Custom headerFile, comments, and non-controller-gen commands remain untouched
        const string custom =
            "# \"$(CONTROLLER_GEN)\" object:headerFile=\"hack/boilerplate.cs.txt\",year=$(YEAR)\n" +
            "\t@echo object applyconfiguration\n" +
            "\t\"$(CONTROLLER_GEN)\" object:headerFile=\"hack/custom.txt\" applyconfiguration:headerFile=\"hack/custom.txt\" paths=\"./...\"\n";
        fs.WriteAllText("Makefile", custom);
        Assert.False(SsaScaffolding.SetMakefileHeaderFile(fs, "Makefile", string.Empty));
        Assert.False(SsaScaffolding.SetMakefileHeaderFile(fs, "Makefile", CSharpPluginConstants.BoilerplatePath));
        Assert.Equal(custom, fs.ReadAllText("Makefile"));

        // Continued line and multiple controller-gen commands on one line
        const string multiAndContinued =
            "\t\"$(CONTROLLER_GEN)\" rbac:roleName=manager-role crd webhook \\\n" +
            "\t\tapplyconfiguration paths=\"./...\" && $(CONTROLLER_GEN) object paths=\"./...\"\n";
        fs.WriteAllText("Makefile", multiAndContinued);
        Assert.True(SsaScaffolding.SetMakefileHeaderFile(fs, "Makefile", CSharpPluginConstants.BoilerplatePath));
        var updatedMulti = fs.ReadAllText("Makefile");
        Assert.Contains("applyconfiguration:headerFile=\"hack/boilerplate.cs.txt\" paths=", updatedMulti);
        Assert.Contains("object:headerFile=\"hack/boilerplate.cs.txt\",year=$(YEAR) paths=", updatedMulti);
    }

    [Fact]
    public void EditLicense_SyncsApplyConfigurationHeaderFileInMakefile()
    {
        var (fs, config) = InitProject(license: "apache2");
        RunCreateApi(fs, config, "Captain", ssa: true);
        Assert.Contains("applyconfiguration:headerFile=\"hack/boilerplate.cs.txt\"", fs.ReadAllText("Makefile"));

        var editNone = new CSharpV1Plugin().GetEditSubcommand();
        var noneFlags = new PluginFlagSet();
        editNone.BindFlags(noneFlags);
        noneFlags.SetValue("license", "none");
        editNone.InjectConfig(config);
        editNone.PreScaffold(fs);
        editNone.Scaffold(fs);

        var afterNone = fs.ReadAllText("Makefile");
        Assert.Contains("rbac:roleName=manager-role crd webhook applyconfiguration paths=", afterNone);
        Assert.DoesNotContain("headerFile=\"hack/boilerplate.cs.txt\"", afterNone);

        var editApache = new CSharpV1Plugin().GetEditSubcommand();
        var apacheFlags = new PluginFlagSet();
        editApache.BindFlags(apacheFlags);
        apacheFlags.SetValue("license", "apache2");
        editApache.InjectConfig(config);
        editApache.PreScaffold(fs);
        editApache.Scaffold(fs);

        var afterApache = fs.ReadAllText("Makefile");
        Assert.Contains("applyconfiguration:headerFile=\"hack/boilerplate.cs.txt\"", afterApache);
        Assert.Contains("object:headerFile=\"hack/boilerplate.cs.txt\",year=$(YEAR)", afterApache);
    }

    // --- Deploy-Image SSA boundaries ---

    [Fact]
    public void DeployImage_DoesNotExposeSsaFlag_AndRejectsChainedOrExistingSsaResources()
    {
        var plugin = new DeployImageV1Alpha1Plugin();
        var subcmd = plugin.GetCreateApiSubcommand();
        var flags = new PluginFlagSet();
        subcmd.BindFlags(flags);

        Assert.True(flags.Contains("image"));
        Assert.False(flags.Contains("ssa"));

        // 1. Chained resource with Api.Ssa == true rejected without mutating resource or config
        var config = new ConfigV3 { Domain = "test.io", ProjectName = "ssa-operator" };
        var chainedRes = SsaResource("Memcached", ssa: true);
        var chainedSub = plugin.GetCreateApiSubcommand();
        var chainedFlags = new PluginFlagSet();
        chainedSub.BindFlags(chainedFlags);
        chainedFlags.SetValue("image", "memcached:1.6.15-alpine");
        chainedSub.InjectConfig(config);

        var chainedEx = Assert.Throws<InvalidOperationException>(() => chainedSub.InjectResource(chainedRes));
        Assert.Contains($"'--ssa' is not supported by the {DeployImageV1Alpha1Plugin.CanonicalPluginKey} plugin", chainedEx.Message);
        Assert.True(chainedRes.Api!.Ssa);
        Assert.Equal(0, config.ResourcesLength());

        // 2. Existing SSA resource in PROJECT rejected even with --force
        var existing = SsaResource("Memcached", ssa: true);
        config.AddResource(existing);

        var overwriteSub = plugin.GetCreateApiSubcommand();
        var overwriteFlags = new PluginFlagSet();
        overwriteSub.BindFlags(overwriteFlags);
        overwriteFlags.SetValue("image", "memcached:1.6.15-alpine");
        overwriteFlags.SetValue("force", true);
        overwriteSub.InjectConfig(config);

        var incoming = new Resource
        {
            Gvk = existing.Gvk.Copy(),
            Plural = existing.Plural,
            Api = new ResourceApi(),
            Webhooks = new ResourceWebhooks()
        };
        var overwriteEx = Assert.Throws<InvalidOperationException>(() => overwriteSub.InjectResource(incoming));
        Assert.Contains("it uses Server-Side Apply, which this plugin does not support", overwriteEx.Message);
        Assert.True(config.GetResource(existing.Gvk).Api!.Ssa);
    }

    [Fact]
    public void DeployImage_OptsOutInSsaPackage_AndEmitsNoSsaMarkersOtherwise()
    {
        var (fs, config) = InitProject();

        // Package v1 has SSA enabled via Navigator
        RunCreateApi(fs, config, "Navigator", group: "crew", version: "v1", ssa: true);

        var diSub = new DeployImageV1Alpha1Plugin().GetCreateApiSubcommand();
        var diFlags = new PluginFlagSet();
        diSub.BindFlags(diFlags);
        diFlags.SetValue("image", "memcached:1.6.15-alpine");
        diFlags.SetValue("make", false);
        diFlags.SetValue("manifests", false);
        var memcached = new Resource { Gvk = new Gvk("crew", config.Domain, "v1", "Memcached") };
        diSub.InjectConfig(config);
        diSub.InjectResource(memcached);
        diSub.PreScaffold(fs);
        diSub.Scaffold(fs);

        var memcachedSrc = fs.ReadAllText("Api/V1/Memcached.cs");
        Assert.Contains("// +kubebuilder:ac:generate=false\n[KubebuilderObject(Root = true)]", memcachedSrc);
        Assert.DoesNotContain("+genclient", memcachedSrc);

        // Package v2 has NO SSA -> DeployImage emits no SSA markers
        var diV2 = new DeployImageV1Alpha1Plugin().GetCreateApiSubcommand();
        var diV2Flags = new PluginFlagSet();
        diV2.BindFlags(diV2Flags);
        diV2Flags.SetValue("image", "redis:7");
        diV2Flags.SetValue("make", false);
        diV2Flags.SetValue("manifests", false);
        var redis = new Resource { Gvk = new Gvk("crew", config.Domain, "v2", "Redis") };
        diV2.InjectConfig(config);
        diV2.InjectResource(redis);
        diV2.PreScaffold(fs);
        diV2.Scaffold(fs);

        Assert.DoesNotContain("+kubebuilder:ac:generate", fs.ReadAllText("Api/V2/Redis.cs"));
    }

    private static int CountOccurrences(string source, string value)
    {
        var count = 0;
        var idx = 0;
        while ((idx = source.IndexOf(value, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += value.Length;
        }

        return count;
    }
}
