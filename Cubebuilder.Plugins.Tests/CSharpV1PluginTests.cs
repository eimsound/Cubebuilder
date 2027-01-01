using System.Reflection;
using Cubebuilder.Cli;
using Cubebuilder.Core.Config;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;
using Cubebuilder.Plugins.Common;
using Cubebuilder.Plugins.Common.Kustomize.V2;
using Cubebuilder.Plugins.CSharp;
using Cubebuilder.Plugins.CSharp.V1;
using Cubebuilder.Plugins.External;
using KubeMachinery.FileSystem;
using KubeMachinery.Schema;
using Xunit;

namespace Cubebuilder.Plugins.Tests;

[Collection("Generated operator builds")]
public sealed class CSharpV1PluginTests
{
    private static (InMemoryFileSystem Fs, ConfigV3 Config) InitProject(
        string projectName = "my-operator",
        string domain = "example.org",
        string repo = "github.com/acme/my-operator",
        string owner = "Acme Corp",
        string license = "apache2",
        bool namespaced = false,
        bool multiGroup = false,
        string runtimeVersion = "0.1.0")
    {
        var fs = new InMemoryFileSystem("/workspace");
        var config = new ConfigV3();
        config.SetPluginChain([PluginKey.KeyFor(new CSharpV1Plugin())]);

        var plugin = new CSharpV1Plugin();
        var init = plugin.GetInitSubcommand();
        var flags = new PluginFlagSet();
        init.BindFlags(flags);
        flags.SetValue("domain", domain);
        flags.SetValue("repo", repo);
        flags.SetValue("project-name", projectName);
        flags.SetValue("owner", owner);
        flags.SetValue("license", license);
        flags.SetValue("namespaced", namespaced);
        flags.SetValue("multigroup", multiGroup);
        flags.SetValue("skip-dotnet-version-check", true);
        flags.SetValue("runtime-version", runtimeVersion);

        init.InjectConfig(config);
        init.PreScaffold(fs);
        init.Scaffold(fs);
        return (fs, config);
    }

    private static Resource CreateApi(
        IFileSystem fs,
        IConfig config,
        string group,
        string version,
        string kind,
        bool doResource = true,
        bool doController = true,
        bool namespaced = true,
        string controllerName = "",
        bool force = false)
    {
        var plugin = new CSharpV1Plugin();
        var subcmd = plugin.GetCreateApiSubcommand();
        var flags = new PluginFlagSet();
        subcmd.BindFlags(flags);
        flags.SetValue("resource", doResource);
        flags.SetValue("controller", doController);
        flags.SetValue("namespaced", namespaced);
        flags.SetValue("controller-name", controllerName);
        flags.SetValue("force", force);

        var resource = new Resource
        {
            Gvk = new Gvk(group, config.Domain, version, kind)
        };

        subcmd.InjectConfig(config);
        subcmd.InjectResource(resource);
        subcmd.PreScaffold(fs);
        subcmd.Scaffold(fs);
        return resource;
    }

    private static Resource CreateWebhook(
        IFileSystem fs,
        IConfig config,
        string group,
        string version,
        string kind,
        bool defaulting = false,
        bool validation = false,
        bool conversion = false,
        string[]? spoke = null,
        string defaultingPath = "",
        string validationPath = "",
        bool force = false)
    {
        var plugin = new CSharpV1Plugin();
        var subcmd = plugin.GetCreateWebhookSubcommand();
        var flags = new PluginFlagSet();
        subcmd.BindFlags(flags);
        flags.SetValue("defaulting", defaulting);
        flags.SetValue("programmatic-validation", validation);
        flags.SetValue("conversion", conversion);
        if (spoke is not null)
        {
            flags.SetValue("spoke", spoke);
        }

        if (!string.IsNullOrEmpty(defaultingPath))
        {
            flags.SetValue("defaulting-path", defaultingPath);
        }

        if (!string.IsNullOrEmpty(validationPath))
        {
            flags.SetValue("validation-path", validationPath);
        }

        flags.SetValue("force", force);

        var resource = new Resource
        {
            Gvk = new Gvk(group, config.Domain, version, kind)
        };

        subcmd.InjectConfig(config);
        subcmd.InjectResource(resource);
        subcmd.PreScaffold(fs);
        subcmd.Scaffold(fs);
        return resource;
    }

    [Fact]
    public void PluginMetadata_MatchesExpectedContract()
    {
        var plugin = new CSharpV1Plugin();

        Assert.Equal("csharp.cubebuilder.io", plugin.Name);
        Assert.Equal(new PluginVersion(1), plugin.Version);
        Assert.Equal("csharp.cubebuilder.io/v1", PluginKey.KeyFor(plugin));
        Assert.Equal([ProjectVersion.V3], plugin.SupportedProjectVersions);
        Assert.Equal("C#/.NET operator scaffold (csharp/v1)", plugin.Description);
    }

    [Fact]
    public void Naming_ComputesValidCSharpIdentifiers()
    {
        Assert.Equal("MyOperator", CSharpNaming.GetRootNamespace("my-operator"));
        Assert.Equal("Acme.CloudOps", CSharpNaming.GetRootNamespace("acme.cloud-ops"));
        Assert.Equal("_123App", CSharpNaming.GetRootNamespace("123-app"));
        Assert.Equal("namespaceOperator", CSharpNaming.SanitizeIdentifier("namespace"));
        Assert.Equal("Namespace", CSharpNaming.GetRootNamespace("namespace"));
    }

    [Fact]
    public void Init_ScaffoldsCompleteBuildableCSharpProject()
    {
        var (fs, config) = InitProject(
            projectName: "demo-operator",
            domain: "example.org",
            owner: "Demo Team",
            runtimeVersion: "0.2.0");

        Assert.Equal("example.org", config.Domain);
        Assert.Equal("demo-operator", config.ProjectName);
        Assert.False(config.IsNamespaced());

        Assert.True(fs.FileExists("hack/boilerplate.cs.txt"));
        Assert.True(fs.FileExists("DemoOperator.csproj"));
        Assert.True(fs.FileExists("Tests/DemoOperator.Tests.csproj"));
        Assert.True(fs.FileExists("DemoOperator.slnx"));
        Assert.True(fs.FileExists("Program.cs"));
        Assert.True(fs.FileExists("Makefile"));
        Assert.True(fs.FileExists("Dockerfile"));
        Assert.True(fs.FileExists(".gitignore"));
        Assert.True(fs.FileExists(".dockerignore"));
        Assert.True(fs.FileExists("README.md"));

        var boilerplate = fs.ReadAllText("hack/boilerplate.cs.txt");
        Assert.Contains("Copyright YEAR Demo Team.", boilerplate);
        Assert.Contains("Apache License, Version 2.0", boilerplate);

        var csproj = fs.ReadAllText("DemoOperator.csproj");
        Assert.Contains("<TargetFramework>net11.0</TargetFramework>", csproj);
        Assert.Contains("<Nullable>enable</Nullable>", csproj);
        Assert.Contains("<ImplicitUsings>enable</ImplicitUsings>", csproj);
        Assert.Contains("<PublishAot>true</PublishAot>", csproj);
        Assert.Contains("<InvariantGlobalization>true</InvariantGlobalization>", csproj);
        Assert.Contains("<PackageReference Include=\"Cubebuilder.KubeMachinery\" Version=\"0.2.0\" />", csproj);
        Assert.Contains("<PackageReference Include=\"Cubebuilder.ControllerRuntime\" Version=\"0.2.0\" />", csproj);
        Assert.Contains("<PackageReference Include=\"KubernetesClient\" Version=\"21.0.41\" />", csproj);
        Assert.Contains("<DefaultItemExcludes>$(DefaultItemExcludes);Tests/**</DefaultItemExcludes>", csproj);

        var testCsproj = fs.ReadAllText("Tests/DemoOperator.Tests.csproj");
        Assert.Contains("<ProjectReference Include=\"../DemoOperator.csproj\" />", testCsproj);
        Assert.Contains("<PackageReference Include=\"xunit\"", testCsproj);
        Assert.Contains("<PackageReference Include=\"Microsoft.NET.Test.Sdk\"", testCsproj);
        Assert.DoesNotContain("<PublishAot>", testCsproj);

        var slnx = fs.ReadAllText("DemoOperator.slnx");
        Assert.Contains("<Project Path=\"DemoOperator.csproj\" />", slnx);
        Assert.Contains("<Project Path=\"Tests/DemoOperator.Tests.csproj\" />", slnx);

        var program = fs.ReadAllText("Program.cs");
        Assert.Contains("using ControllerRuntime.Metrics;", program);
        Assert.Contains("Ctrl.NewManager", program);
        Assert.Contains("HealthzChecks.Ping", program);
        Assert.Contains("using var signalHandler = Ctrl.SetupSignalHandler();", program);
        Assert.Contains("await mgr.StartAsync(signalHandler.Token);", program);
        Assert.Contains("string? leaderElectionNamespace = null;", program);
        Assert.DoesNotContain("string leaderElectionNamespace = \"default\";", program);
        Assert.Contains("--metrics-bind-address", program);
        Assert.Contains("--metrics-secure", program);
        Assert.Contains("--metrics-cert-path", program);
        Assert.Contains("--metrics-cert-name", program);
        Assert.Contains("--metrics-cert-key", program);
        Assert.Contains("MetricsServerOptions = new MetricsServerOptions", program);
        Assert.Contains("--health-probe-bind-address", program);
        Assert.Contains("--leader-elect", program);
        Assert.Contains("--webhook-port", program);
        Assert.Contains("Port = webhookPort", program);
        Assert.Contains("--webhook-cert-path", program);
        Assert.Contains("if (args is [\"--help\" or \"-h\"])", program);
        Assert.True(
            program.IndexOf("if (args is [\"--help\" or \"-h\"])", StringComparison.Ordinal)
            < program.IndexOf("for (var i = 0; i < args.Length; i++)", StringComparison.Ordinal),
            "Expected --help / -h handling before entering the option-value parsing loop.");
        Assert.Contains("PrintUsage();", program);
        Assert.Contains("Usage: demo-operator [options]", program);
        Assert.Contains("// +kubebuilder:scaffold:imports", program);
        Assert.Contains("// +kubebuilder:scaffold:scheme", program);
        Assert.Contains("// +kubebuilder:scaffold:builder", program);
        Assert.Contains("// +kubebuilder:scaffold:webhooks", program);

        var makefile = fs.ReadAllText("Makefile");
        Assert.Contains("manifests:", makefile);
        Assert.Contains("output:crd:artifacts:config=config/crd/bases", makefile);
        Assert.Contains("output:rbac:artifacts:config=config/rbac", makefile);
        Assert.Contains("output:webhook:artifacts:config=config/webhook", makefile);
        Assert.Contains("build-installer:", makefile);
        Assert.Contains("$(KUSTOMIZE) build config/default > dist/install.yaml", makefile);
        Assert.Contains("generate: ## Generate DeepCopy code and Native AOT serialization metadata", makefile);
        Assert.Contains("build:", makefile);
        Assert.Contains("publish:", makefile);
        Assert.Contains("$(DOTNET) publish DemoOperator.csproj -c Release -o bin/publish -warnaserror", makefile);
        Assert.Contains("test:", makefile);
        Assert.Contains("run:", makefile);
        Assert.Contains("docker-build: manifests generate", makefile);
        Assert.Contains("install:", makefile);
        Assert.Contains("uninstall:", makefile);
        Assert.Contains("deploy:", makefile);
        Assert.Contains("undeploy:", makefile);
        Assert.Contains("$(CONTROLLER_GEN)", makefile);

        var dockerfile = fs.ReadAllText("Dockerfile");
        Assert.Contains("ARG BASE_IMAGE=mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled", dockerfile);
        Assert.Contains("FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS build", dockerfile);
        Assert.Contains("ARG TARGETOS=linux", dockerfile);
        Assert.Contains("ARG TARGETARCH", dockerfile);
        Assert.Contains("ARG BUILDPLATFORM", dockerfile);
        Assert.Contains("clang zlib1g-dev", dockerfile);
        Assert.Contains("gcc-aarch64-linux-gnu", dockerfile);
        Assert.Contains("libc6-dev-arm64-cross", dockerfile);
        Assert.Contains("gcc-x86-64-linux-gnu", dockerfile);
        Assert.Contains("COPY [\"DemoOperator.csproj\", \"*NuGet.Confi[g]\", \"*nuget.confi[g]\", \"Directory.Build.prop[s]\", \"Directory.Packages.prop[s]\", \"./\"]", dockerfile);
        Assert.Contains("-p:PublishAot=true --no-restore", dockerfile);
        Assert.DoesNotContain("/p:UseAppHost=false", dockerfile);
        Assert.Contains("FROM ${BASE_IMAGE} AS runtime", dockerfile);
        Assert.Contains("COPY --from=build /app/publish/DemoOperator /manager", dockerfile);
        Assert.Contains("USER 65532:65532", dockerfile);
        Assert.Contains("ENTRYPOINT [\"/manager\"]", dockerfile);

        Assert.True(fs.FileExists("Tests/EnvTestSuiteTests.cs"));
        Assert.True(fs.FileExists("Tests/E2eTests.cs"));
        Assert.True(fs.FileExists(".github/workflows/test.yml"));
        Assert.True(fs.FileExists(".github/workflows/lint.yml"));
        Assert.True(fs.FileExists(".github/workflows/test-e2e.yml"));

        var readme = fs.ReadAllText("README.md");
        Assert.Contains("<PublishAot>true</PublishAot>", readme);
        Assert.Contains("make publish", readme);
        Assert.Contains("runtime-deps:11.0-resolute-chiseled", readme);
        Assert.Contains("/manager", readme);
    }

    [Fact]
    public void Init_NamespacedAndLicenseNone_ConfiguresCacheAndOmitsBoilerplate()
    {
        var (fs, config) = InitProject(
            projectName: "scoped-op",
            license: "none",
            namespaced: true);

        Assert.True(config.IsNamespaced());
        Assert.False(fs.FileExists("hack/boilerplate.cs.txt"));

        var program = fs.ReadAllText("Program.cs");
        Assert.StartsWith("using System.Globalization;", program);
        Assert.Contains("WATCH_NAMESPACE", program);
        Assert.Contains("Environment.ExitCode = 1;", program);
        Assert.Contains("CacheOptions", program);
        Assert.DoesNotContain("Apache License", program);

        var makefile = fs.ReadAllText("Makefile");
        Assert.DoesNotContain("headerFile=\"hack/boilerplate.cs.txt\"", makefile);
        Assert.Contains("$(CONTROLLER_GEN) object paths=\"./...\"", makefile);
    }

    [Fact]
    public void ScaffoldedSources_SeparateBoilerplateFromFirstUsing()
    {
        var (fs, config) = InitProject();
        CreateApi(fs, config, "cache", "v1", "Widget");
        CreateWebhook(fs, config, "cache", "v1", "Widget", defaulting: true);

        var template = fs.ReadAllText(CSharpPluginConstants.BoilerplatePath);
        Assert.EndsWith("*/\n", template);
        var year = DateTime.Now.Year.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var prefix = template.Replace("YEAR", year, StringComparison.Ordinal) + "\nusing ";
        foreach (var path in new[]
        {
            "Program.cs", "Tests/EnvTestSuiteTests.cs", "Tests/E2eTests.cs",
            "Api/V1/GroupVersionInfo.cs", "Api/V1/Widget.cs",
            "Controllers/WidgetReconciler.cs", "Tests/Controllers/WidgetReconcilerTests.cs",
            "Webhooks/V1/WidgetWebhook.cs", "Tests/Webhooks/V1/WidgetWebhookTests.cs"
        })
        {
            Assert.StartsWith(prefix, fs.ReadAllText(path));
        }
    }

    [Fact]
    public void Init_InvalidLicense_Throws()
    {
        Assert.Throws<ArgumentException>(() => InitProject(license: "gpl3"));
    }

    [Fact]
    public void CreateApi_SingleGroup_ScaffoldsApiControllerTestsAndUpdatesProgram()
    {
        var (fs, config) = InitProject(projectName: "cache-operator", domain: "example.org");

        CreateApi(fs, config, group: "cache", version: "v1", kind: "Memcached");

        Assert.True(fs.FileExists("Api/V1/GroupVersionInfo.cs"));
        Assert.True(fs.FileExists("Api/V1/Memcached.cs"));
        Assert.True(fs.FileExists("Controllers/MemcachedReconciler.cs"));
        Assert.True(fs.FileExists("Tests/Controllers/MemcachedReconcilerTests.cs"));

        var gvi = fs.ReadAllText("Api/V1/GroupVersionInfo.cs");
        Assert.Contains("namespace CacheOperator.Api.V1;", gvi);
        Assert.Contains("public static partial class GroupVersionInfo", gvi);
        Assert.Contains("new(\"cache.example.org\", \"v1\")", gvi);
        Assert.Contains(".Register<Memcached>()", gvi);
        Assert.Contains("// +kubebuilder:scaffold:scheme-types", gvi);

        var api = fs.ReadAllText("Api/V1/Memcached.cs");
        Assert.Contains("public sealed partial class MemcachedSpec", api);
        Assert.Contains("public sealed partial class MemcachedStatus", api);
        Assert.Contains("[KubebuilderObject(Root = true)]", api);
        Assert.Contains("Group = \"cache.example.org\"", api);
        Assert.Contains("Version = \"v1\"", api);
        Assert.Contains("Kind = \"Memcached\"", api);
        Assert.Contains("Plural = \"memcacheds\"", api);
        Assert.Contains("Scope = ResourceScope.Namespaced", api);
        Assert.Contains("[KubebuilderSubresourceStatus]", api);
        Assert.Contains("public partial class Memcached : CustomResource<MemcachedSpec, MemcachedStatus>", api);

        var controller = fs.ReadAllText("Controllers/MemcachedReconciler.cs");
        Assert.Contains("namespace CacheOperator.Controllers;", controller);
        Assert.Contains("[KubebuilderRbac(Groups = [\"cache.example.org\"], Resources = [\"memcacheds\"]", controller);
        Assert.Contains("Resources = [\"memcacheds/status\"]", controller);
        Assert.Contains("Resources = [\"memcacheds/finalizers\"]", controller);
        Assert.Contains("public sealed class MemcachedReconciler : IReconciler", controller);
        Assert.Contains(".For<Memcached>()", controller);
        Assert.Contains(".Named(\"memcached\")", controller);

        var test = fs.ReadAllText("Tests/Controllers/MemcachedReconcilerTests.cs");
        Assert.Contains("FakeClientBuilder", test);
        Assert.Contains("WithStatusSubresource<Memcached>()", test);
        Assert.Contains("ReconcileAsync", test);

        var program = fs.ReadAllText("Program.cs");
        Assert.Contains("using CacheV1 = CacheOperator.Api.V1;", program);
        Assert.Contains("using CacheOperator.Controllers;", program);
        Assert.Contains("CacheV1.GroupVersionInfo.AddToScheme(scheme);", program);
        Assert.Contains("new MemcachedReconciler(", program);
        Assert.Contains("// +kubebuilder:scaffold:imports", program);
        Assert.Contains("// +kubebuilder:scaffold:scheme", program);
        Assert.Contains("// +kubebuilder:scaffold:builder", program);
    }

    [Fact]
    public void CreateApi_MultipleResourcesInSameGroupVersion_DoesNotDuplicateImportsOrLoseMarkers()
    {
        var (fs, config) = InitProject(projectName: "cache-operator", domain: "example.org");

        CreateApi(fs, config, group: "cache", version: "v1", kind: "Memcached");
        CreateApi(fs, config, group: "cache", version: "v1", kind: "Redis");

        var gvi = fs.ReadAllText("Api/V1/GroupVersionInfo.cs");
        Assert.Contains(".Register<Memcached>()", gvi);
        Assert.Contains(".Register<Redis>()", gvi);
        Assert.Contains("// +kubebuilder:scaffold:scheme-types", gvi);

        var program = fs.ReadAllText("Program.cs");
        Assert.Equal(1, CountOccurrences(program, "using CacheV1 = CacheOperator.Api.V1;"));
        Assert.Equal(1, CountOccurrences(program, "using CacheOperator.Controllers;"));
        Assert.Equal(1, CountOccurrences(program, "CacheV1.GroupVersionInfo.AddToScheme(scheme);"));
        Assert.Equal(1, CountOccurrences(program, "new MemcachedReconciler("));
        Assert.Equal(1, CountOccurrences(program, "new RedisReconciler("));
        Assert.Contains("// +kubebuilder:scaffold:imports", program);
        Assert.Contains("// +kubebuilder:scaffold:scheme", program);
        Assert.Contains("// +kubebuilder:scaffold:builder", program);
    }

    [Fact]
    public void CreateApi_ClusterScopedAndCustomControllerName_ScaffoldsExpectedArtifacts()
    {
        var (fs, config) = InitProject(projectName: "fleet-op", domain: "fleet.io");

        CreateApi(
            fs,
            config,
            group: "ships",
            version: "v1",
            kind: "Frigate",
            namespaced: false,
            controllerName: "frigate-sync");

        var api = fs.ReadAllText("Api/V1/Frigate.cs");
        Assert.Contains("Scope = ResourceScope.Cluster", api);

        Assert.True(fs.FileExists("Controllers/FrigateSyncReconciler.cs"));
        Assert.True(fs.FileExists("Tests/Controllers/FrigateSyncReconcilerTests.cs"));
        var controller = fs.ReadAllText("Controllers/FrigateSyncReconciler.cs");
        Assert.Contains("public sealed class FrigateSyncReconciler : IReconciler", controller);
        Assert.Contains(".Named(\"frigate-sync\")", controller);

        // Add a second named controller for the same resource without recreating API
        CreateApi(
            fs,
            config,
            group: "ships",
            version: "v1",
            kind: "Frigate",
            doResource: false,
            doController: true,
            controllerName: "frigate-audit");

        Assert.True(fs.FileExists("Controllers/FrigateAuditReconciler.cs"));
        var program = fs.ReadAllText("Program.cs");
        Assert.Contains("new FrigateSyncReconciler(", program);
        Assert.Contains("new FrigateAuditReconciler(", program);
    }

    [Fact]
    public void MultiGroup_KindMatchingGroup_AliasesResourceInsideEachNamespace()
    {
        var (fs, config) = InitProject(projectName: "multi-op", multiGroup: true);
        CreateApi(fs, config, "cache", "v1", "Cache");
        CreateWebhook(fs, config, "cache", "v1", "Cache", defaulting: true, validation: true);

        foreach (var file in new[]
        {
            "Controllers/Cache/CacheReconciler.cs",
            "Tests/Controllers/Cache/CacheReconcilerTests.cs",
            "Webhooks/Cache/V1/CacheWebhook.cs",
            "Tests/Webhooks/Cache/V1/CacheWebhookTests.cs"
        })
        {
            var source = fs.ReadAllText(file);
            var ns = source.IndexOf("namespace MultiOp.", StringComparison.Ordinal);
            Assert.True(ns >= 0, file);
            Assert.Contains("using Cache = global::MultiOp.Api.Cache.V1.Cache;", source[ns..]);
        }
    }

    [Fact]
    public void EditMultiGroup_AllowsMultipleGroupsAndScaffoldsGroupedDirectories()
    {
        var (fs, config) = InitProject(projectName: "multi-op", domain: "example.org");
        CreateApi(fs, config, group: "cache", version: "v1", kind: "Memcached");

        // Second group blocked before edit --multigroup
        Assert.Throws<InvalidOperationException>(() =>
            CreateApi(fs, config, group: "apps", version: "v1", kind: "Frontend"));

        // Enable multigroup via edit subcommand
        var plugin = new CSharpV1Plugin();
        var edit = plugin.GetEditSubcommand();
        var editFlags = new PluginFlagSet();
        edit.BindFlags(editFlags);
        editFlags.SetValue("multigroup", true);
        edit.InjectConfig(config);
        edit.Scaffold(fs);

        Assert.True(config.IsMultiGroup());

        CreateApi(fs, config, group: "apps", version: "v1", kind: "Frontend");

        Assert.True(fs.FileExists("Api/Apps/V1/GroupVersionInfo.cs"));
        Assert.True(fs.FileExists("Api/Apps/V1/Frontend.cs"));
        Assert.True(fs.FileExists("Controllers/Apps/FrontendReconciler.cs"));
        Assert.True(fs.FileExists("Tests/Controllers/Apps/FrontendReconcilerTests.cs"));

        var controller = fs.ReadAllText("Controllers/Apps/FrontendReconciler.cs");
        Assert.Contains("namespace MultiOp.Controllers.Apps;", controller);
        Assert.Contains(".Named(\"apps-frontend\")", controller);

        var program = fs.ReadAllText("Program.cs");
        Assert.Contains("using AppsV1Grouped = MultiOp.Api.Apps.V1;", program);
        Assert.Contains("using AppsControllers = MultiOp.Controllers.Apps;", program);
        Assert.Contains("AppsV1Grouped.GroupVersionInfo.AddToScheme(scheme);", program);
        Assert.Contains("new AppsControllers.FrontendReconciler(", program);

        // Disable multigroup via edit --multigroup=false
        var editDisable = plugin.GetEditSubcommand();
        var disableFlags = new PluginFlagSet();
        editDisable.BindFlags(disableFlags);
        disableFlags.SetValue("multigroup", false);
        editDisable.InjectConfig(config);
        editDisable.Scaffold(fs);

        Assert.False(config.IsMultiGroup());
    }

    [Fact]
    public void CreateWebhook_DefaultingValidationAndCustomPaths_ScaffoldsAndWiresProgram()
    {
        var (fs, config) = InitProject(projectName: "ship-op", domain: "example.org");
        CreateApi(fs, config, group: "crew", version: "v1", kind: "Captain");

        CreateWebhook(
            fs,
            config,
            group: "crew",
            version: "v1",
            kind: "Captain",
            defaulting: true,
            validation: true,
            defaultingPath: "/custom-mutate-captain",
            validationPath: "/custom-validate-captain");

        Assert.True(fs.FileExists("Webhooks/V1/CaptainWebhook.cs"));
        Assert.True(fs.FileExists("Tests/Webhooks/V1/CaptainWebhookTests.cs"));

        var webhook = fs.ReadAllText("Webhooks/V1/CaptainWebhook.cs");
        Assert.Contains("namespace ShipOp.Webhooks.V1;", webhook);
        Assert.Contains("Path = \"/custom-mutate-captain\"", webhook);
        Assert.Contains("Mutating = true", webhook);
        Assert.Contains("Path = \"/custom-validate-captain\"", webhook);
        Assert.Contains("Mutating = false", webhook);
        Assert.Contains("public sealed partial class CaptainWebhook : ICustomDefaulter<Captain>, ICustomValidator<Captain>", webhook);
        Assert.Contains("builder.WithDefaulter(webhook);", webhook);
        Assert.Contains("builder.WithDefaulterCustomPath(\"/custom-mutate-captain\");", webhook);
        Assert.Contains("builder.WithValidator(webhook);", webhook);
        Assert.Contains("builder.WithValidatorCustomPath(\"/custom-validate-captain\");", webhook);
        Assert.Contains("builder.Complete();", webhook);

        var webhookTests = fs.ReadAllText("Tests/Webhooks/V1/CaptainWebhookTests.cs");
        Assert.Contains("DefaultAsync_AppliesDefaults", webhookTests);
        Assert.Contains("ValidateCreateAsync_ValidObject_AllowsCreation", webhookTests);
        Assert.Contains("ValidateUpdateAsync_ValidObject_AllowsUpdate", webhookTests);
        Assert.Contains("ValidateDeleteAsync_ValidObject_AllowsDeletion", webhookTests);

        var program = fs.ReadAllText("Program.cs");
        Assert.Contains("using CrewV1Webhooks = ShipOp.Webhooks.V1;", program);
        Assert.Contains("CrewV1Webhooks.CaptainWebhook.SetupWebhookWithManager(mgr);", program);
        Assert.Contains("// +kubebuilder:scaffold:webhooks", program);
    }

    [Fact]
    public void CreateWebhook_ConversionWithSpoke_ScaffoldsHubAndSpokePartialClasses()
    {
        var (fs, config) = InitProject(projectName: "conv-op", domain: "example.org", multiGroup: true);
        CreateApi(fs, config, group: "batch", version: "v1", kind: "CronJob");
        CreateApi(fs, config, group: "batch", version: "v2", kind: "CronJob", doController: false);

        CreateWebhook(
            fs,
            config,
            group: "batch",
            version: "v1",
            kind: "CronJob",
            conversion: true,
            spoke: ["v2"]);

        Assert.True(fs.FileExists("Api/Batch/V1/CronJobConversion.cs"));
        Assert.True(fs.FileExists("Api/Batch/V2/CronJobConversion.cs"));
        Assert.True(fs.FileExists("Webhooks/Batch/V1/CronJobWebhook.cs"));

        var hub = fs.ReadAllText("Api/Batch/V1/CronJobConversion.cs");
        Assert.Contains("namespace ConvOp.Api.Batch.V1;", hub);
        Assert.Contains("using KubeMachinery.Annotations;", hub);
        Assert.Contains("[KubebuilderStorageVersion]", hub);
        Assert.Contains("public partial class CronJob : IHub", hub);
        Assert.Contains("public void Hub()", hub);

        var spoke = fs.ReadAllText("Api/Batch/V2/CronJobConversion.cs");
        Assert.Contains("namespace ConvOp.Api.Batch.V2;", spoke);
        Assert.Contains("public partial class CronJob : ControllerRuntime.Conversion.IConvertible", spoke);
        Assert.Contains("public void ConvertTo(IHub dst)", spoke);
        Assert.Contains("public void ConvertFrom(IHub src)", spoke);
        Assert.Contains("ConvOp.Api.Batch.V1.CronJob", spoke);

        var program = fs.ReadAllText("Program.cs");
        Assert.Contains("BatchV1WebhooksGrouped.CronJobWebhook.SetupWebhookWithManager(mgr);", program);
    }

    [Fact]
    public void CreateWebhook_ValidatesFlagCombinationsAndExistingApi()
    {
        var (fs, config) = InitProject(projectName: "val-op", domain: "example.org");

        // No API yet
        Assert.Throws<InvalidOperationException>(() =>
            CreateWebhook(fs, config, group: "cache", version: "v1", kind: "Memcached", defaulting: true));

        CreateApi(fs, config, group: "cache", version: "v1", kind: "Memcached");

        // No webhook flags enabled
        Assert.Throws<InvalidOperationException>(() =>
            CreateWebhook(fs, config, group: "cache", version: "v1", kind: "Memcached"));

        // Custom path without corresponding flag
        Assert.Throws<InvalidOperationException>(() =>
            CreateWebhook(fs, config, group: "cache", version: "v1", kind: "Memcached", validation: true, defaultingPath: "/bad"));

        Assert.Throws<InvalidOperationException>(() =>
            CreateWebhook(fs, config, group: "cache", version: "v1", kind: "Memcached", defaulting: true, validationPath: "/bad"));

        // Invalid custom path syntax
        Assert.Throws<ArgumentException>(() =>
            CreateWebhook(fs, config, group: "cache", version: "v1", kind: "Memcached", defaulting: true, defaultingPath: "no-leading-slash"));

        // Incremental merge: defaulting first, then validation
        CreateWebhook(fs, config, group: "cache", version: "v1", kind: "Memcached", defaulting: true);
        CreateWebhook(fs, config, group: "cache", version: "v1", kind: "Memcached", validation: true);

        var merged = fs.ReadAllText("Webhooks/V1/MemcachedWebhook.cs");
        Assert.Contains("ICustomDefaulter<Memcached>", merged);
        Assert.Contains("ICustomValidator<Memcached>", merged);

        var program = fs.ReadAllText("Program.cs");
        Assert.Equal(1, CountOccurrences(program, "CacheV1Webhooks.MemcachedWebhook.SetupWebhookWithManager(mgr);"));
    }

    [Fact]
    public void Init_WithoutProjectNameOrRepo_AllowsDirectoryNameAutoDetection()
    {
        var fs = new InMemoryFileSystem("/workspace/auto-detected-op");
        var config = new ConfigV3();

        var init = new CSharpV1Plugin().GetInitSubcommand();
        var flags = new PluginFlagSet();
        init.BindFlags(flags);
        flags.SetValue("skip-dotnet-version-check", true);

        // InjectConfig should NOT clobber empty ProjectName with "operator" before PreScaffold
        init.InjectConfig(config);
        Assert.Equal(string.Empty, config.ProjectName);

        init.PreScaffold(fs);
        init.Scaffold(fs);

        Assert.Equal("auto-detected-op", config.ProjectName);
        Assert.True(fs.FileExists("AutoDetectedOp.csproj"));
    }

    [Fact]
    public void EditNamespaced_TogglesWatchNamespaceInProgramWithoutClobberingControllers()
    {
        var (fs, config) = InitProject(projectName: "scope-op", domain: "example.org", namespaced: false);
        CreateApi(fs, config, group: "cache", version: "v1", kind: "Memcached");

        Assert.DoesNotContain("WATCH_NAMESPACE", fs.ReadAllText("Program.cs"));

        // Enable --namespaced
        var editOn = new CSharpV1Plugin().GetEditSubcommand();
        var onFlags = new PluginFlagSet();
        editOn.BindFlags(onFlags);
        onFlags.SetValue("namespaced", true);
        editOn.InjectConfig(config);
        editOn.Scaffold(fs);

        Assert.True(config.IsNamespaced());
        Assert.Equal(3, CountOccurrences(fs.ReadAllText("Controllers/MemcachedReconciler.cs"), "Namespace = \"scope-op-system\""));
        var programNamespaced = fs.ReadAllText("Program.cs");
        Assert.Contains("using ControllerRuntime.Cache;", programNamespaced);
        Assert.Contains("WATCH_NAMESPACE", programNamespaced);
        Assert.Contains("CacheOptions = cacheOptions,", programNamespaced);
        Assert.Contains("new MemcachedReconciler(", programNamespaced);

        // Disable --namespaced=false
        var editOff = new CSharpV1Plugin().GetEditSubcommand();
        var offFlags = new PluginFlagSet();
        editOff.BindFlags(offFlags);
        offFlags.SetValue("namespaced", false);
        editOff.InjectConfig(config);
        editOff.Scaffold(fs);
        Assert.DoesNotContain("Namespace =", fs.ReadAllText("Controllers/MemcachedReconciler.cs"));

        Assert.False(config.IsNamespaced());
        var programCluster = fs.ReadAllText("Program.cs");
        Assert.DoesNotContain("using ControllerRuntime.Cache;", programCluster);
        Assert.DoesNotContain("WATCH_NAMESPACE", programCluster);
        Assert.DoesNotContain("CacheOptions = cacheOptions,", programCluster);
        Assert.Contains("new MemcachedReconciler(", programCluster);
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var idx = 0;
        while ((idx = text.IndexOf(value, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += value.Length;
        }

        return count;
    }

    [Fact]
    public void DefaultBundle_OrdersManifestAndBasePlugins()
    {
        var bundle = CSharpV1Plugin.CreateDefaultBundle();
        Assert.Equal("csharp.cubebuilder.io/v1", PluginKey.KeyFor(bundle));
        Assert.Equal(["kustomize.common.cubebuilder.io/v2", "base.csharp.cubebuilder.io/v1"],
            bundle.Plugins.Select(p => PluginKey.KeyFor(p)));
    }

    [Fact]
    public void Init_PortAndMetricsFlagsAreValidatedBeforeStartingTheManager()
    {
        var (fs, _) = InitProject(new string('a', 56));
        var program = fs.ReadAllText("Program.cs");
        Assert.Contains("string metricsAddr = \"0\";", program);
        Assert.Contains("bool secureMetrics = true;", program);
        Assert.Contains("EnableAuthenticationAndAuthorization = secureMetrics", program);
        Assert.Contains("parsedWebhookPort is -1 or (>= 1 and <= 65535)", program);
        Assert.Contains("!argv[index + 1].StartsWith(\"--\"", program);
        Assert.Contains("Console.Error.WriteLine", program);
        Assert.Contains("Environment.ExitCode = 2;", program);
        Assert.Throws<ArgumentException>(() => InitProject(new string('a', 57)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SequentialWebhooks_PreserveEditsThenMergeForceOverrides(bool defaultFirst)
    {
        var (fs, config) = InitProject();
        CreateApi(fs, config, "cache", "v1", "Redis");
        CreateApi(fs, config, "cache", "v2", "Redis", doController: false);
        CreateWebhook(fs, config, "cache", "v1", "Redis", defaulting: defaultFirst, validation: !defaultFirst,
            defaultingPath: defaultFirst ? "/old" : "", validationPath: defaultFirst ? "" : "/check");
        const string path = "Webhooks/V1/RedisWebhook.cs";
        const string tests = "Tests/Webhooks/V1/RedisWebhookTests.cs";
        fs.WriteAllText(path, fs.ReadAllText(path).Replace("ArgumentNullException.ThrowIfNull(obj);", "Console.WriteLine(obj);"));
        fs.WriteAllText(tests, fs.ReadAllText(tests) + "\n// custom tests\n");
        CreateWebhook(fs, config, "cache", "v1", "Redis", defaulting: !defaultFirst, validation: defaultFirst,
            defaultingPath: defaultFirst ? "" : "/old", validationPath: defaultFirst ? "/check" : "");
        var code = fs.ReadAllText(path);
        var testCode = fs.ReadAllText(tests);
        Assert.Contains("Console.WriteLine(obj);", code);
        Assert.Contains("// custom tests", testCode);
        Assert.Contains("ValidateDeleteAsync_", testCode);
        Assert.Contains("DefaultAsync_", testCode);
        Assert.Contains("Verbs = [\"create\", \"update\", \"delete\"]", code);
        Assert.Contains("builder.WithValidatorCustomPath(\"/check\")", code);
        Assert.Contains("builder.WithDefaulterCustomPath(\"/old\")", code);
        Assert.Equal(1, CountOccurrences(code, "builder.Complete();"));
        Assert.Equal(1, CountOccurrences(code, "namespace MyOperator.Webhooks.V1;"));
        CreateWebhook(fs, config, "cache", "v1", "Redis", conversion: true);
        Assert.Equal(code, fs.ReadAllText(path));
        Assert.Equal(testCode, fs.ReadAllText(tests));
        CreateWebhook(fs, config, "cache", "v1", "Redis", defaulting: true, defaultingPath: "/new", force: true);
        var updated = config.GetResource(new Gvk("cache", config.Domain, "v1", "Redis"));
        Assert.True(updated.HasConversionWebhook());
        Assert.Equal("redises", updated.Plural);
        Assert.Equal("/check", updated.Webhooks!.ValidationPath);
        Assert.Equal("/new", updated.Webhooks.DefaultingPath);
        Assert.Contains("/new", fs.ReadAllText(path));
        Assert.Contains("/check", fs.ReadAllText(path));
    }

    [Fact]
    public void Webhooks_RejectReservedOrConflictingPaths()
    {
        var (fs, config) = InitProject();
        CreateApi(fs, config, "cache", "v1", "Redis");
        CreateApi(fs, config, "cache", "v1", "Store");
        CreateWebhook(fs, config, "cache", "v1", "Redis", defaulting: true, validation: true, validationPath: "/validate");
        foreach (var path in new[] { "/convert", "/mutate-cache-example-org-v1-redis", "/validate" })
        {
            Assert.Throws<InvalidOperationException>(() =>
                CreateWebhook(fs, config, "cache", "v1", "Store", defaulting: true, defaultingPath: path));
        }
        Assert.Throws<InvalidOperationException>(() => CreateWebhook(fs, config, "cache", "v1", "Store",
            defaulting: true, validation: true, defaultingPath: "/same", validationPath: "/same"));
    }

    [Fact]
    public void Conversion_RejectsInvalidVersionsMismatchedScopeAndMultipleHubs()
    {
        var (fs, config) = InitProject();
        CreateApi(fs, config, "cache", "v1", "Store");
        Assert.Throws<InvalidOperationException>(() => CreateWebhook(fs, config, "cache", "v1", "Store", conversion: true));
        CreateApi(fs, config, "cache", "v2", "Store", doController: false, namespaced: false);
        CreateApi(fs, config, "cache", "v3", "Store", doController: false);
        config.UpdateResource(new Resource { Gvk = new Gvk("cache", config.Domain, "v4", "Store") });
        foreach (var version in new[] { "v1", "v2", "v4", "v5" })
        {
            Assert.Throws<InvalidOperationException>(() =>
                CreateWebhook(fs, config, "cache", "v1", "Store", conversion: true, spoke: [version]));
        }
        CreateWebhook(fs, config, "cache", "v1", "Store", conversion: true, spoke: ["v3"]);
        Assert.Throws<InvalidOperationException>(() =>
            CreateWebhook(fs, config, "cache", "v3", "Store", conversion: true, spoke: ["v1"], force: true));
    }

    [Fact]
    public void MultiGroup_UsesPersistedSpokeAndDisambiguatesAliases()
    {
        var (fs, config) = InitProject();
        CreateApi(fs, config, "cache", "v1", "Store");
        CreateWebhook(fs, config, "cache", "v1", "Store", validation: true);
        config.SetMultiGroup();
        CreateApi(fs, config, "cache", "v1", "Redis");
        CreateWebhook(fs, config, "cache", "v1", "Redis", defaulting: true);
        CreateApi(fs, config, "cache", "v2", "Store", doController: false);
        CreateWebhook(fs, config, "cache", "v2", "Store", conversion: true);
        var program = fs.ReadAllText("Program.cs");
        Assert.Contains("Ctrl.SetupSignalHandler()", program);
        Assert.Contains("using CacheV1 = MyOperator.Api.V1;", program);
        Assert.Contains("using CacheV1Grouped = MyOperator.Api.Cache.V1;", program);
        Assert.Contains("using CacheV1WebhooksGrouped = MyOperator.Webhooks.Cache.V1;", program);
        var conversion = fs.ReadAllText("Api/V1/StoreConversion.cs");
        Assert.Contains("namespace MyOperator.Api.V1;", conversion);
        Assert.Contains("KubeDeepCopyHelper.DeepCopy(Metadata)", conversion);
        Assert.Contains("TODO(user): Implement conversion logic", conversion);
        Assert.DoesNotContain(".Foo", conversion);
        var test = fs.ReadAllText("Tests/Api/V1/StoreConversionTests.cs");
        Assert.Contains("result.ConvertFrom(hub)", test);
        Assert.Contains("ConversionWebhookHandler_RoundTripsConversionReviews", test);
        Assert.Contains("client.PostAsync(\"/convert\", body)", test);
        Assert.Contains("await ConvertAsync(converted, spoke.ApiVersion)", test);
        Assert.DoesNotContain(".Foo", test);

        // Built-in core ConfigMap webhook test must NOT reference non-existent obj.Spec
        var cm = new Resource { Core = true, Gvk = new Gvk("core", "", "v1", "ConfigMap"), Path = "k8s.Models.V1ConfigMap" };
        var whSub = new CSharpV1CreateWebhookSubcommand();
        var whFlags = new PluginFlagSet();
        whSub.BindFlags(whFlags);
        whFlags.SetValue("defaulting", true);
        whFlags.SetValue("programmatic-validation", true);
        whSub.InjectConfig(config);
        whSub.InjectResource(cm);
        whSub.Scaffold(fs);
        var cmWebhookTests = fs.ReadAllText("Tests/Webhooks/Core/V1/ConfigMapWebhookTests.cs");
        Assert.DoesNotContain("obj.Spec", cmWebhookTests);
        Assert.Contains("Assert.NotNull(obj.Metadata);", cmWebhookTests);
    }

    [Fact]
    public void CreateApi_RequiresResolvableTypeAndCompatibleScope()
    {
        var (fs, config) = InitProject(namespaced: true);
        Assert.Throws<InvalidOperationException>(() => CreateApi(fs, config, "cache", "v1", "Store", namespaced: false));
        Assert.Throws<InvalidOperationException>(() => CreateApi(fs, config, "cache", "v1", "Store", doResource: false));
        var api = new CSharpV1CreateApiSubcommand();
        var flags = new PluginFlagSet();
        api.BindFlags(flags);
        flags.SetValue("resource", false);
        api.InjectConfig(config);
        api.InjectResource(new Resource { Core = true, Gvk = new Gvk("core", "", "v1", "Pod") });
        api.Scaffold(fs);
        Assert.Contains("using Pod = k8s.Models.V1Pod;", fs.ReadAllText("Controllers/PodReconciler.cs"));
        Assert.DoesNotContain("GroupVersionInfo.", fs.ReadAllText("Tests/Controllers/PodReconcilerTests.cs"));
        var deployment = CreateApi(fs, config, "apps", "v1", "Deployment", doResource: false);
        Assert.True(deployment.Core);
        Assert.Equal("apps", deployment.Gvk.QualifiedGroup());
        Assert.Contains("using Deployment = k8s.Models.V1Deployment;", fs.ReadAllText("Controllers/DeploymentReconciler.cs"));
    }

    [Theory]
    [InlineData("core", "v1", "Pod", "core", "", "", "k8s.Models.V1Pod")]
    [InlineData("", "v1", "ConfigMap", "", "", "", "k8s.Models.V1ConfigMap")]
    [InlineData("apps", "v1", "StatefulSet", "apps", "", "apps", "k8s.Models.V1StatefulSet")]
    [InlineData("batch", "v1", "CronJob", "batch", "", "batch", "k8s.Models.V1CronJob")]
    [InlineData("autoscaling", "v2", "HorizontalPodAutoscaler", "autoscaling", "", "autoscaling", "k8s.Models.V2HorizontalPodAutoscaler")]
    [InlineData("policy", "v1", "PodDisruptionBudget", "policy", "", "policy", "k8s.Models.V1PodDisruptionBudget")]
    [InlineData("networking", "v1", "Ingress", "networking", "k8s.io", "networking.k8s.io", "k8s.Models.V1Ingress")]
    [InlineData("networking.k8s.io", "v1", "NetworkPolicy", "networking", "k8s.io", "networking.k8s.io", "k8s.Models.V1NetworkPolicy")]
    [InlineData("rbac", "v1", "ClusterRole", "rbac.authorization", "k8s.io", "rbac.authorization.k8s.io", "k8s.Models.V1ClusterRole")]
    [InlineData("rbac.authorization.k8s.io", "v1", "Role", "rbac.authorization", "k8s.io", "rbac.authorization.k8s.io", "k8s.Models.V1Role")]
    [InlineData("storage", "v1", "StorageClass", "storage", "k8s.io", "storage.k8s.io", "k8s.Models.V1StorageClass")]
    [InlineData("admissionregistration", "v1", "ValidatingWebhookConfiguration", "admissionregistration", "k8s.io", "admissionregistration.k8s.io", "k8s.Models.V1ValidatingWebhookConfiguration")]
    [InlineData("apiextensions", "v1", "CustomResourceDefinition", "apiextensions", "k8s.io", "apiextensions.k8s.io", "k8s.Models.V1CustomResourceDefinition")]
    [InlineData("apiserverinternal", "v1alpha1", "StorageVersion", "internal.apiserver", "k8s.io", "internal.apiserver.k8s.io", "k8s.Models.V1alpha1StorageVersion")]
    [InlineData("authentication", "v1", "TokenReview", "authentication", "k8s.io", "authentication.k8s.io", "k8s.Models.V1TokenReview")]
    [InlineData("authorization", "v1", "SubjectAccessReview", "authorization", "k8s.io", "authorization.k8s.io", "k8s.Models.V1SubjectAccessReview")]
    [InlineData("certificates", "v1", "CertificateSigningRequest", "certificates", "k8s.io", "certificates.k8s.io", "k8s.Models.V1CertificateSigningRequest")]
    [InlineData("coordination", "v1", "Lease", "coordination", "k8s.io", "coordination.k8s.io", "k8s.Models.V1Lease")]
    [InlineData("discovery", "v1", "EndpointSlice", "discovery", "k8s.io", "discovery.k8s.io", "k8s.Models.V1EndpointSlice")]
    [InlineData("events", "v1", "Event", "events", "k8s.io", "events.k8s.io", "k8s.Models.Eventsv1Event")]
    [InlineData("flowcontrol", "v1", "FlowSchema", "flowcontrol.apiserver", "k8s.io", "flowcontrol.apiserver.k8s.io", "k8s.Models.V1FlowSchema")]
    [InlineData("node", "v1", "RuntimeClass", "node", "k8s.io", "node.k8s.io", "k8s.Models.V1RuntimeClass")]
    [InlineData("resource", "v1", "ResourceClaim", "resource", "k8s.io", "resource.k8s.io", "k8s.Models.Resourcev1ResourceClaim")]
    [InlineData("scheduling", "v1", "PriorityClass", "scheduling", "k8s.io", "scheduling.k8s.io", "k8s.Models.V1PriorityClass")]
    [InlineData("storagemigration", "v1", "StorageVersionMigration", "storagemigration", "k8s.io", "storagemigration.k8s.io", "k8s.Models.V1StorageVersionMigration")]
    public void BuiltInKubernetesGroups_CreateApiAndWebhook_ResolvesExactClrTypeAndWireApiGroup(
        string inputGroup,
        string version,
        string kind,
        string expectedGroup,
        string expectedDomain,
        string expectedWireGroup,
        string expectedClrType)
    {
        var (fs, config) = InitProject(projectName: "builtin-op", domain: "example.org");

        var resource = CreateApi(fs, config, inputGroup, version, kind, doResource: false, doController: true);

        Assert.Equal("example.org", config.Domain);
        Assert.True(resource.Core);
        Assert.False(resource.HasApi());
        Assert.Equal(expectedGroup, resource.Group);
        Assert.Equal(expectedDomain, resource.Domain);
        Assert.Equal(expectedClrType, resource.Path);

        var controller = fs.ReadAllText($"Controllers/{kind}Reconciler.cs");
        Assert.Contains($"using {kind} = {expectedClrType};", controller);
        Assert.Contains($"Groups = [\"{expectedWireGroup}\"]", controller);

        var webhookRes = CreateWebhook(fs, config, inputGroup, version, kind, defaulting: true);
        Assert.True(webhookRes.Core);
        var webhook = fs.ReadAllText($"Webhooks/{CSharpNaming.GetVersionSegment(version)}/{kind}Webhook.cs");
        Assert.Contains($"using {kind} = {expectedClrType};", webhook);
        Assert.Contains($"Groups = [\"{expectedWireGroup}\"]", webhook);
    }

    [Fact]
    public void ExternalCrd_CreateApiAndWebhook_WiresProgramCsprojAndValidatesFlags()
    {
        var (fs, config) = InitProject(projectName: "ext-op", domain: "example.org");

        // Reject --external-api-path with --resource=true
        Assert.Throws<InvalidOperationException>(() =>
        {
            var sub = new CSharpV1CreateApiSubcommand();
            var f = new PluginFlagSet();
            sub.BindFlags(f);
            f.SetValue("resource", true);
            f.SetValue("external-api-path", "CertManager.Api.V1");
            sub.InjectConfig(config);
            sub.InjectResource(new Resource { Gvk = new Gvk("cert-manager", config.Domain, "v1", "Certificate") });
        });

        // Reject --external-api-module without --external-api-path
        Assert.Throws<InvalidOperationException>(() =>
        {
            var sub = new CSharpV1CreateApiSubcommand();
            var f = new PluginFlagSet();
            sub.BindFlags(f);
            f.SetValue("resource", false);
            f.SetValue("external-api-module", "CertManager.Api@1.14.0");
            sub.InjectConfig(config);
            sub.InjectResource(new Resource { Gvk = new Gvk("cert-manager", config.Domain, "v1", "Certificate") });
        });

        // Reject --external-api-domain without --external-api-path when not already recorded
        Assert.Throws<InvalidOperationException>(() =>
        {
            var sub = new CSharpV1CreateApiSubcommand();
            var f = new PluginFlagSet();
            sub.BindFlags(f);
            f.SetValue("resource", false);
            f.SetValue("external-api-domain", "io");
            sub.InjectConfig(config);
            sub.InjectResource(new Resource { Gvk = new Gvk("cert-manager", config.Domain, "v1", "Certificate") });
        });

        // Valid external API controller
        var apiSub = new CSharpV1CreateApiSubcommand();
        var apiFlags = new PluginFlagSet();
        apiSub.BindFlags(apiFlags);
        apiFlags.SetValue("resource", false);
        apiFlags.SetValue("controller", true);
        apiFlags.SetValue("external-api-path", "CertManager.Api.V1");
        apiFlags.SetValue("external-api-domain", "io");
        apiFlags.SetValue("external-api-module", "CertManager.Api@1.14.0");
        var res = new Resource { Gvk = new Gvk("cert-manager", config.Domain, "v1", "Certificate") };
        apiSub.InjectConfig(config);
        apiSub.InjectResource(res);
        apiSub.PreScaffold(fs);
        apiSub.Scaffold(fs);

        Assert.True(res.External);
        Assert.False(res.HasApi());
        Assert.Equal("CertManager.Api.V1", res.Path);
        Assert.Equal("io", res.Domain);
        Assert.Equal("CertManager.Api@1.14.0", res.Package);
        var serializedYaml = config.SerializeYaml();
        Assert.Contains("module:", serializedYaml);
        Assert.Contains("CertManager.Api@1.14.0", serializedYaml);
        var roundTripped = new ConfigV3();
        roundTripped.DeserializeYaml(serializedYaml);
        Assert.Equal("CertManager.Api@1.14.0", roundTripped.GetResource(res.Gvk).Package);

        var program = fs.ReadAllText("Program.cs");
        Assert.Contains("scheme.AddKnownType<global::CertManager.Api.V1.Certificate>(new GroupVersionKind(\"cert-manager.io\", \"v1\", \"Certificate\"), \"certificates\", ResourceScope.Namespaced);", program);
        Assert.Contains("new CertificateReconciler(", program);

        var csproj = fs.ReadAllText("ExtOp.csproj");
        Assert.Contains("<PackageReference Include=\"CertManager.Api\" Version=\"1.14.0\" />", csproj);

        var controller = fs.ReadAllText("Controllers/CertificateReconciler.cs");
        Assert.Contains("using Certificate = global::CertManager.Api.V1.Certificate;", controller);
        Assert.Contains("Groups = [\"cert-manager.io\"]", controller);

        var controllerTest = fs.ReadAllText("Tests/Controllers/CertificateReconcilerTests.cs");
        Assert.Contains("scheme.AddKnownType<Certificate>", controllerTest);
        Assert.DoesNotContain("GroupVersionInfo.AddToScheme", controllerTest);

        // External webhook
        var whSub = new CSharpV1CreateWebhookSubcommand();
        var whFlags = new PluginFlagSet();
        whSub.BindFlags(whFlags);
        whFlags.SetValue("defaulting", true);
        whFlags.SetValue("external-api-path", "CertManager.Api.V1");
        whFlags.SetValue("external-api-domain", "io");
        whFlags.SetValue("external-api-module", "CertManager.Api@1.14.0");
        var whRes = new Resource { Gvk = new Gvk("cert-manager", config.Domain, "v1", "Certificate") };
        whSub.InjectConfig(config);
        whSub.InjectResource(whRes);
        whSub.PreScaffold(fs);
        whSub.Scaffold(fs);

        var webhook = fs.ReadAllText(CSharpNaming.GetWebhookDirectory(whRes, false) + "/CertificateWebhook.cs");
        Assert.Contains("using Certificate = global::CertManager.Api.V1.Certificate;", webhook);
        Assert.Contains("Groups = [\"cert-manager.io\"]", webhook);
        var webhookTest = fs.ReadAllText(CSharpNaming.GetWebhookTestDirectory(whRes, false) + "/CertificateWebhookTests.cs");
        Assert.Contains("Assert.NotNull(obj.Metadata);", webhookTest);
        Assert.DoesNotContain("obj.Spec", webhookTest);
        // PackageReference must not be duplicated
        Assert.Equal(1, CountOccurrences(fs.ReadAllText("ExtOp.csproj"), "Include=\"CertManager.Api\""));
    }

    [Fact]
    public void Init_RejectsPreExistingFilesWithoutForce_AndSupportsLicenseFileAndFetchDeps()
    {
        var fs = new InMemoryFileSystem("/workspace");
        fs.WriteAllText("Program.cs", "// pre-existing\n");

        var config1 = new ConfigV3();
        var init1 = new CSharpV1Plugin().GetInitSubcommand();
        var flags1 = new PluginFlagSet();
        init1.BindFlags(flags1);
        flags1.SetValue("project-name", "pre-op");
        flags1.SetValue("skip-dotnet-version-check", true);
        init1.InjectConfig(config1);
        Assert.Throws<InvalidOperationException>(() => init1.PreScaffold(fs));

        // With --force and custom --license-file and --fetch-deps=false -> succeeds
        fs.WriteAllText("my-header.txt", "/*\nCustom License Header YEAR.\n*/\n");
        var config2 = new ConfigV3();
        var init2 = new CSharpV1Plugin().GetInitSubcommand();
        var flags2 = new PluginFlagSet();
        init2.BindFlags(flags2);
        flags2.SetValue("project-name", "pre-op");
        flags2.SetValue("license", "none");
        flags2.SetValue("license-file", "my-header.txt");
        flags2.SetValue("fetch-deps", false);
        flags2.SetValue("force", true);
        flags2.SetValue("skip-dotnet-version-check", true);
        init2.InjectConfig(config2);
        init2.PreScaffold(fs);
        init2.Scaffold(fs);
        init2.PostScaffold();

        Assert.True(fs.FileExists("hack/boilerplate.cs.txt"));
        Assert.Equal(fs.ReadAllText("my-header.txt"), fs.ReadAllText("hack/boilerplate.cs.txt"));
        var year = DateTime.Now.Year.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.StartsWith($"/*\nCustom License Header {year}.\n*/\n\nusing ", fs.ReadAllText("Program.cs"));

        // Invalid license file content (not /* ... */) rejected
        fs.WriteAllText("bad-header.txt", "// line comment not block comment\n");
        var init3 = new CSharpV1Plugin().GetInitSubcommand();
        var flags3 = new PluginFlagSet();
        init3.BindFlags(flags3);
        flags3.SetValue("project-name", "pre-op");
        flags3.SetValue("license-file", "bad-header.txt");
        flags3.SetValue("force", true);
        flags3.SetValue("skip-dotnet-version-check", true);
        init3.InjectConfig(new ConfigV3());
        Assert.Throws<ArgumentException>(() => init3.PreScaffold(fs));
    }

    [Fact]
    public void Edit_SupportsLicenseLicenseFileOwnerAndForceFlags()
    {
        var (fs, config) = InitProject(projectName: "edit-op", domain: "example.org");
        Assert.True(fs.FileExists("hack/boilerplate.cs.txt"));

        // 1. edit --license none deletes boilerplate and updates Makefile
        var editNone = new CSharpV1Plugin().GetEditSubcommand();
        var noneFlags = new PluginFlagSet();
        editNone.BindFlags(noneFlags);
        noneFlags.SetValue("license", "none");
        noneFlags.SetValue("force", true);
        editNone.InjectConfig(config);
        editNone.PreScaffold(fs);
        editNone.Scaffold(fs);

        Assert.False(fs.FileExists("hack/boilerplate.cs.txt"));
        Assert.DoesNotContain("headerFile=\"hack/boilerplate.cs.txt\"", fs.ReadAllText("Makefile"));

        // 2. edit --license apache2 --owner "New Owner" restores boilerplate and Makefile headerFile
        var editApache = new CSharpV1Plugin().GetEditSubcommand();
        var apacheFlags = new PluginFlagSet();
        editApache.BindFlags(apacheFlags);
        apacheFlags.SetValue("license", "apache2");
        apacheFlags.SetValue("owner", "New Owner");
        editApache.InjectConfig(config);
        editApache.PreScaffold(fs);
        editApache.Scaffold(fs);

        Assert.True(fs.FileExists("hack/boilerplate.cs.txt"));
        Assert.Contains("Copyright YEAR New Owner.", fs.ReadAllText("hack/boilerplate.cs.txt"));
        Assert.Contains("headerFile=\"hack/boilerplate.cs.txt\",year=$(YEAR)", fs.ReadAllText("Makefile"));

        // 3. edit --license-file replaces boilerplate with custom header
        fs.WriteAllText("custom-license.txt", "/*\nProprietary YEAR.\n*/\n");
        var editFile = new CSharpV1Plugin().GetEditSubcommand();
        var fileFlags = new PluginFlagSet();
        editFile.BindFlags(fileFlags);
        fileFlags.SetValue("license-file", "custom-license.txt");
        editFile.InjectConfig(config);
        editFile.PreScaffold(fs);
        editFile.Scaffold(fs);

        var customHeader = fs.ReadAllText("hack/boilerplate.cs.txt");
        Assert.Contains("Proprietary YEAR.", customHeader);

        var forceOnly = new CSharpV1EditSubcommand();
        var forceFlags = new PluginFlagSet();
        forceOnly.BindFlags(forceFlags);
        forceFlags.SetValue("force", true);
        forceOnly.InjectConfig(config);
        forceOnly.PreScaffold(fs);
        forceOnly.Scaffold(fs);
        Assert.Equal(customHeader, fs.ReadAllText("hack/boilerplate.cs.txt"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EditNamespaced_StandalonePluginsRejectClusterControllerBeforeAnyMutation(bool kustomize)
    {
        var (fs, config) = InitProject();
        CreateApi(fs, config, "cache", "v1", "Widget", namespaced: false);
        var before = config.SerializeYaml();
        var edit = kustomize ? new KustomizeV2Plugin().GetEditSubcommand() : new CSharpV1Plugin().GetEditSubcommand();
        var flags = new PluginFlagSet();
        edit.BindFlags(flags);
        flags.SetValue("namespaced", true);
        flags.SetValue("multigroup", true);
        var error = Assert.Throws<InvalidOperationException>(() =>
        {
            edit.InjectConfig(config);
            edit.PreScaffold(fs);
            edit.Scaffold(fs);
        });
        Assert.Contains("cluster-scoped", error.Message);
        Assert.Equal(before, config.SerializeYaml());
    }

    [Fact]
    public void ScaffoldedProgramMakefileTestsAndCiWorkflows_MatchUpstreamHardening()
    {
        var (fs, _) = InitProject(projectName: "hardened-op", domain: "example.org");

        var program = fs.ReadAllText("Program.cs");
        Assert.Contains("bool enableHttp2 = false;", program);
        Assert.Contains("--enable-http2", program);
        Assert.Equal(2, CountOccurrences(program, "EnableHttp2 = enableHttp2"));
        Assert.Contains("\"--webhook-cert-path\", out var certPathVal, allowEmpty: true", program);
        Assert.Contains("\"--metrics-cert-path\", out var metricsCertPathVal, allowEmpty: true", program);

        var makefile = fs.ReadAllText("Makefile");
        Assert.Contains("SHELL = /usr/bin/env bash -o pipefail", makefile);
        Assert.Contains(".SHELLFLAGS = -ec", makefile);
        Assert.Contains("YEAR ?= $(shell date +%Y)", makefile);
        Assert.Contains("year=$(YEAR)", makefile);
        Assert.Contains("LOCALBIN ?= $(shell pwd)/bin", makefile);
        Assert.Contains("ENVTEST ?= $(LOCALBIN)/setup-envtest", makefile);
        Assert.Contains("fmt:", makefile);
        Assert.Contains("dotnet format", makefile);
        Assert.Contains("lint:", makefile);
        Assert.Contains("--verify-no-changes", makefile);
        Assert.Contains("$(DOTNET) build HardenedOp.slnx -warnaserror", makefile);
        Assert.Contains("$(RUN_ARGS)", makefile);
        Assert.Contains("docker-buildx:", makefile);
        Assert.Contains("test-e2e:", makefile);
        Assert.Contains("--ignore-not-found=$(ignore-not-found)", makefile);

        var envTest = fs.ReadAllText("Tests/EnvTestSuiteTests.cs");
        Assert.Contains("EnvTestEnvironment", envTest);
        Assert.Contains("KUBEBUILDER_ASSETS", envTest);

        var e2eTest = fs.ReadAllText("Tests/E2eTests.cs");
        Assert.Contains("CUBEBUILDER_E2E", e2eTest);

        Assert.Contains("make test", fs.ReadAllText(".github/workflows/test.yml"));
        Assert.Contains("make lint", fs.ReadAllText(".github/workflows/lint.yml"));
        var e2eWorkflow = fs.ReadAllText(".github/workflows/test-e2e.yml");
        Assert.Contains("make test-e2e", e2eWorkflow);
        Assert.Contains("https://kind.sigs.k8s.io/dl/v0.33.0/kind-linux-amd64", e2eWorkflow);
        foreach (var name in new[] { "test", "lint", "test-e2e" })
        {
            var workflow = fs.ReadAllText($".github/workflows/{name}.yml");
            Assert.Contains($"uses: {WorkflowDependencies.Checkout}", workflow);
            Assert.Contains($"uses: {WorkflowDependencies.SetupDotNet}", workflow);
        }
    }

    [Theory]
    [InlineData("none")]
    [InlineData("admission")]
    [InlineData("conversion")]
    public void GeneratedManager_ParsesWebhookOptionsAndChecksServingAfterRegistration(string mode)
    {
        var (fs, config) = InitProject();
        if (mode == "admission")
        {
            CreateApi(fs, config, "networking", "v1beta1", "Ingress", doResource: false);
            CreateWebhook(fs, config, "networking", "v1beta1", "Ingress", validation: true);
        }
        else if (mode == "conversion")
        {
            CreateApi(fs, config, "cache", "v1", "Widget", doController: false);
            CreateApi(fs, config, "cache", "v2", "Widget", doController: false);
            CreateWebhook(fs, config, "cache", "v1", "Widget", conversion: true, spoke: ["v2"]);
        }

        var program = fs.ReadAllText("Program.cs");
        Assert.Contains("mgr.AddReadyzCheck(\"webhook\", mgr.WebhookServer.StartedChecker());", program);
        // Exercise real handler registration and inspect public options without contacting a cluster.
        fs.WriteAllText("Program.cs", program
            .Replace("Ctrl.GetConfig()", """new k8s.KubernetesClientConfiguration { Host = "https://localhost" }""")
            .Replace("await mgr.StartAsync(signalHandler.Token);", """
                Console.WriteLine($"{webhookServerOptions.ClientCAName}|{webhookServerOptions.DrainDelay.TotalMilliseconds}|{managerOptions.GracefulShutdownTimeout.TotalSeconds}");
                if (args.Length == 1)
                {
                    var health = (HealthzServer)mgr.HealthzServer!;
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    var running = health.StartAsync(timeout.Token);
                    await health.Started;
                    using var client = new HttpClient { BaseAddress = new Uri(health.BaseUrl) };
                    using var response = await client.GetAsync("/readyz", timeout.Token);
                    Console.WriteLine($"ready={(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
                    await timeout.CancelAsync();
                    await running;
                }
                """));
        GeneratedOperator.UseLocalProjects(fs, "MyOperator.csproj");
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var disk = new OsFileSystem(dir.FullName);
            foreach (var path in fs.EnumerateFiles(".", "*", SearchOption.AllDirectories))
                disk.WriteAllBytes(path, fs.ReadAllBytes(path));
            var runner = new DefaultExternalProcessRunner(TimeSpan.FromMinutes(3));
            var build = runner.Run("dotnet", "", ["build", "MyOperator.csproj", "-m:4", "-nr:false", "-warnaserror"], dir.FullName);
            Assert.True(build.Succeeded, build.StandardOutput + build.StandardError);
            var appHost = Path.Combine(dir.FullName, "bin", "Debug", "net11.0", OperatingSystem.IsWindows() ? "MyOperator.exe" : "MyOperator");
            ExternalProcessResult Run(params string[] args) =>
                File.Exists(appHost)
                    ? runner.Run(appHost, "", [.. args], dir.FullName)
                    : runner.Run("dotnet", "", ["bin/Debug/net11.0/MyOperator.dll", .. args], dir.FullName);
            var probe = Run("--health-probe-bind-address=127.0.0.1:0");
            Assert.True(probe.Succeeded, probe.StandardOutput + probe.StandardError);
            Assert.Contains(mode == "none" ? "ready=200 ok" : "ready=500 [-]webhook failed", probe.StandardOutput);
            if (mode != "admission") return;

            var help = Run("--help");
            Assert.Contains("--webhook-drain-delay", help.StandardOutput);
            Assert.Contains("--webhook-client-ca-name", help.StandardOutput);
            var cases = new List<Action>
            {
                () =>
                {
                    var separate = Run("--webhook-client-ca-name=ca.pem", "--webhook-drain-delay", "15s");
                    Assert.True(separate.Succeeded, separate.StandardError);
                    Assert.Contains("ca.pem|15000|30", separate.StandardOutput);
                },
                () => Assert.Equal(2, Run("--webhook-client-ca-name").ExitCode)
            };
            foreach (var (duration, expected) in new[]
                     {
                         ("5s", "5000|30"), ("500ms", "500|30"), ("1m", "60000|75"),
                         ("0", "0|30"), ("0s", "0|30"), ("00:00:16", "16000|31")
                     })
            {
                cases.Add(() =>
                {
                    var parsed = Run("--webhook-client-ca-name", "ca.pem", "--webhook-drain-delay=" + duration);
                    Assert.True(parsed.Succeeded, parsed.StandardError);
                    Assert.Contains("ca.pem|" + expected, parsed.StandardOutput);
                });
            }
            foreach (var invalid in new[] { "-1s", "-00:00:05", "1", "ms", "1x", "1:bad", "9999999999m", "" })
            {
                cases.Add(() => Assert.Equal(2, Run("--webhook-drain-delay", invalid).ExitCode));
            }
            Parallel.ForEach(cases, new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 4)
            }, action => action());
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void BuiltInCatalog_MatchesEveryAttributedObjectAndItsList()
    {
        var models = typeof(k8s.Models.V1Pod).Assembly.GetExportedTypes()
            .Select(type => (Type: type, Entity: type.GetCustomAttribute<k8s.Models.KubernetesEntityAttribute>()))
            .Where(pair => pair.Entity is not null)
            .ToArray();
        var resources = models.Where(pair => typeof(k8s.IKubernetesObject<k8s.Models.V1ObjectMeta>).IsAssignableFrom(pair.Type)
            && !pair.Type.Name.EndsWith("List", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(resources);
        foreach (var (type, entity) in resources)
        {
            var group = entity!.Group ?? "";
            Assert.True(BuiltInKubernetesTypes.TryResolve(group, "", "", entity.ApiVersion, entity.Kind, out var resolved), type.FullName);
            Assert.Equal(group, resolved.ApiGroup);
            Assert.Equal(type.FullName, resolved.ClrTypeFullName);
            Assert.Equal(string.IsNullOrEmpty(entity.PluralName) ? Resource.RegularPlural(entity.Kind) : entity.PluralName, resolved.Plural);
            var list = models.SingleOrDefault(pair => pair.Entity!.Group == entity.Group &&
                pair.Entity.ApiVersion == entity.ApiVersion && pair.Entity.Kind == entity.Kind + "List");
            Assert.Equal(list.Type?.FullName, resolved.ListClrTypeFullName);
        }
    }

    [Fact]
    public void BuiltInCatalog_ResolvesEveryDefaultRestEntry()
    {
        var entries = Scheme.CreateDefault().AllEntries;
        Assert.Equal(176, entries.Count);
        foreach (var entry in entries)
        {
            var gvk = entry.Gvk;
            Assert.True(BuiltInKubernetesTypes.TryResolve(gvk.Group, "", "", gvk.Version, gvk.Kind, out var resolved), gvk.ToString());
            Assert.True(BuiltInKubernetesTypes.IsInDefaultScheme(gvk));
            Assert.Equal(gvk.Group, resolved.ApiGroup);
            Assert.Equal(entry.ClrType.FullName, resolved.ClrTypeFullName);
            Assert.Equal(entry.ListType?.FullName, resolved.ListClrTypeFullName);
            Assert.Equal(entry.Gvr.Resource, resolved.Plural);
            Assert.Equal(entry.Scope, resolved.Scope);
        }
    }

    [Theory]
    [InlineData("networking.k8s.io", "v1", "IPAddress")]
    [InlineData("resource", "v1", "ResourceClaim")]
    [InlineData("admissionregistration", "v1", "MutatingAdmissionPolicyBinding")]
    [InlineData("apps", "v1", "ControllerRevision")]
    [InlineData("networking.k8s.io", "v1beta1", "Ingress")]
    [InlineData("extensions", "v1beta1", "Ingress")]
    [InlineData("imagepolicy", "v1alpha1", "ImageReview")]
    public void BuiltInImports_UseDefaultContextAndScheme(string group, string version, string kind)
    {
        var (fs, config) = InitProject();
        const string path = "Serialization/OperatorJsonContext.cs";
        var original = fs.ReadAllText(path);
        CreateWebhook(fs, config, group, version, kind, defaulting: true);
        var imported = CreateApi(fs, config, group, version, kind, doResource: false);
        Assert.True(imported.Core);
        Assert.Equal(original, fs.ReadAllText(path));
        Assert.DoesNotContain("scheme.AddKnownType", fs.ReadAllText("Program.cs"));
        Assert.DoesNotContain("scheme.AddKnownType", fs.ReadAllText($"Tests/Controllers/{kind}ReconcilerTests.cs"));
        var alias = $"using {kind} = {imported.Path};";
        Assert.Contains(alias, fs.ReadAllText($"Controllers/{kind}Reconciler.cs"));
        Assert.Contains(alias, fs.ReadAllText($"Webhooks/{CSharpNaming.GetVersionSegment(version)}/{kind}Webhook.cs"));
    }

    [Fact]
    public void ImportedTypes_RegisterOnlyExternalContextAndSchemeOnceAcrossProjectReplay()
    {
        var fs = new InMemoryFileSystem("/workspace");
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);
        void Run(params string[] args) => Assert.True(cli.Run(args) == 0, errors.ToString());

        Run("init", "--domain", "example.org", "--project-name", "imports");
        foreach (var (group, version, kind) in new[]
                 {
                     ("networking.k8s.io", "v1beta1", "Ingress"),
                     ("resource", "v1", "ResourceClaim"),
                     ("remote", "v1", "Tenant")
                 })
        {
            string[] gvk = ["--group", group, "--version", version, "--kind", kind];
            string[] external = kind == "Tenant"
                ? ["--external-api-path", "Acme.Api.V1", "--external-api-module", "Acme.Api@1.0.0", "--namespaced=false"]
                : [];
            Run(["create", "api", .. gvk, "--resource=false", .. external]);
            Run(["create", "webhook", .. gvk, "--defaulting"]);
        }

        void Verify()
        {
            var program = fs.ReadAllText("Program.cs");
            Assert.Equal(1, CountOccurrences(program, "scheme.AddKnownType<"));
            Assert.Contains("scheme.AddKnownType<global::Acme.Api.V1.Tenant>", program);
            Assert.Contains("ResourceScope.Cluster", program);
            Assert.Equal(1, CountOccurrences(fs.ReadAllText("Imports.csproj"), "Include=\"Acme.Api\""));
            var context = fs.ReadAllText("Serialization/OperatorJsonContext.cs");
            Assert.Equal(1, CountOccurrences(context, "class OperatorJsonContext_"));
            Assert.Equal(1, CountOccurrences(context, "RegisterTypeInfoResolver(OperatorJsonContext_Acme_Api_V1_Tenant.Default)"));
            Assert.Equal(1, CountOccurrences(context, "[JsonSerializable(typeof(global::Acme.Api.V1.Tenant))]"));
            Assert.Equal(1, CountOccurrences(context, "[JsonSerializable(typeof(KubeMachinery.Schema.CustomResourceList<global::Acme.Api.V1.Tenant>))]"));
            foreach (var type in new[] { "KubeMachinery.Models.Builtins.Networking.V1beta1.Ingress",
                         "k8s.Models.Resourcev1ResourceClaim", "global::Acme.Api.V1.Tenant" })
            {
                foreach (var folder in new[] { "Controllers", "Webhooks" })
                {
                    var sources = fs.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories).Select(fs.ReadAllText);
                    Assert.Contains(sources, source => source.Contains($" = {type};", StringComparison.Ordinal));
                }
            }
        }

        Verify();
        Run("alpha", "generate", "--output-dir", ".");
        Verify();
    }

    [Theory]
    [InlineData("Cert-Manager.Api.V1")]
    [InlineData("9Acme.V1")]
    [InlineData("Acme.2V")]
    [InlineData("Acme..V1")]
    [InlineData("Acme.V1.")]
    [InlineData(".Acme.V1")]
    [InlineData("Acme.V 1")]
    [InlineData("Acme.class")]
    [InlineData("Acme.@1Api")]
    [InlineData("Acme.V1 ")]
    public void ExternalApi_RejectsInvalidNamespaces(string path)
    {
        var options = new CSharpResourceOptions { ExternalApiPath = path };
        var error = Assert.Throws<InvalidOperationException>(() => options.UpdateResource(
            new Resource { Gvk = new Gvk("remote", "acme.io", "v1", "Tenant") }, new ConfigV3()));
        Assert.Contains("--external-api-path", error.Message);
    }

    [Theory]
    [InlineData("Acme", "Acme")]
    [InlineData("@class", "@class")]
    [InlineData("_Org.Api2.@event", "_Org.Api2.@event")]
    public void ExternalApi_ValidNamespacesRoundTrip(string input, string expected)
    {
        var options = new CSharpResourceOptions { ExternalApiPath = input };
        var resource = new Resource { Gvk = new Gvk("remote", "acme.io", "v1", "Tenant") };
        options.UpdateResource(resource, new ConfigV3());
        resource.Validate();
        Assert.Equal(expected, CSharpNaming.GetApiNamespace("Demo", resource, false));
    }

    [Fact]
    public void EditNamespaced_DisablesInitScopeAndReenablesItAfterWhitespaceChanges()
    {
        var (fs, config) = InitProject(namespaced: true);
        var source = fs.ReadAllText("Program.cs").Replace("var watchNamespace =", "var watchNamespace  =")
            .ReplaceLineEndings("\r\n");
        fs.WriteAllText("Program.cs", source);
        foreach (var enabled in new[] { false, true, true, false })
        {
            var edit = new CSharpV1EditSubcommand();
            var flags = new PluginFlagSet();
            edit.BindFlags(flags);
            flags.SetValue("namespaced", enabled);
            edit.InjectConfig(config);
            edit.Scaffold(fs);
            var updated = fs.ReadAllText("Program.cs");
            Assert.Contains("\r\n", updated);
            Assert.Equal(enabled ? 1 : 0, CountOccurrences(updated, "using ControllerRuntime.Cache;"));
            Assert.Equal(enabled ? 1 : 0, CountOccurrences(updated, "new CacheOptions"));
            Assert.Equal(enabled ? 1 : 0, CountOccurrences(updated, "CacheOptions = cacheOptions"));
            Assert.Equal(enabled, updated.Contains("WATCH_NAMESPACE", StringComparison.Ordinal));
            Assert.DoesNotContain("+kubebuilder:scope", updated);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public void Init_RestoresByDefaultAndHonorsOptOutWithoutNuGetConfig(bool? fetchDeps)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var fs = new OsFileSystem(dir.FullName);
            var init = new CSharpV1InitSubcommand();
            var flags = new PluginFlagSet();
            init.BindFlags(flags);
            flags.SetValue("project-name", "restore-op");
            if (fetchDeps.HasValue) flags.SetValue("fetch-deps", fetchDeps.Value);
            flags.SetValue("skip-dotnet-version-check", true);
            init.InjectConfig(new ConfigV3());
            init.PreScaffold(fs);
            init.Scaffold(fs);
            fs.WriteAllText("RestoreOp.csproj", "<Project><InvalidXml></Project>");
            if (fetchDeps == false)
            {
                init.PostScaffold();
                return;
            }
            var error = Assert.Throws<InvalidOperationException>(init.PostScaffold);
            Assert.Contains("dotnet restore failed", error.Message);
            Assert.Contains("RestoreOp.csproj", error.Message);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public async Task GeneratedMakefile_EnforcesOwnershipAndPropagatesFailures()
    {
        if (OperatingSystem.IsWindows()) return;
        var (fs, _) = InitProject();
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var files = new OsFileSystem(dir.FullName);
            files.WriteAllText("Makefile", fs.ReadAllText("Makefile"));
            files.WriteAllText("tool", """
                #!/bin/bash
                echo "$*" >> calls
                case "$1 $2" in
                  "get clusters") echo "$EXISTING" ;;
                  "buildx build") exit 17 ;;
                  "tool install") cp tool bin/controller-gen ;;
                  "test "*) exit "$RESULT" ;;
                esac
                """);
            File.SetUnixFileMode(Path.Join(dir.FullName, "tool"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
            async Task<string> Run(bool success, params string[] args)
            {
                files.WriteAllText("calls", "");
                var result = await PluginUtil.RunCommandAsync("make",
                    ["-j1", "DOTNET=./tool", "KIND=./tool", "KIND_CLUSTER=demo", "CONTAINER_TOOL=./tool", "RESULT=0", .. args],
                    dir.FullName, new Dictionary<string, string?> { ["PATH"] = "/usr/bin:/bin" });
                Assert.True(success == result.Succeeded, result.StandardOutput + result.StandardError);
                return files.ReadAllText("calls");
            }

            var calls = await Run(true);
            Assert.Contains("build MyOperator.slnx", calls);
            Assert.Contains("tool install Cubebuilder.ControllerTools.Cli", calls);
            Assert.Contains("publish MyOperator.csproj -c Release -o bin/publish -warnaserror", await Run(true, "publish"));
            Assert.DoesNotContain("tool install", await Run(true, "test"));
            Assert.DoesNotContain("delete cluster", await Run(false, "test-e2e", "EXISTING=demo", "RESULT=1"));
            foreach (var result in new[] { 0, 1 })
            {
                calls = await Run(result == 0, "test-e2e", "EXISTING=demo-other", $"RESULT={result}");
                Assert.Contains("create cluster --name demo", calls);
                Assert.Contains("delete cluster --name demo", calls);
            }

            Assert.Contains("buildx rm", await Run(false, "docker-buildx"));
            await Run(true, "install", "uninstall", "KUSTOMIZE=false", "KUBECTL=false");
            files.WriteAllText("config/crd/bases/test.yaml", "---");
            foreach (var target in new[] { "install", "uninstall" })
            {
                await Run(false, target, "KUSTOMIZE=false", "KUBECTL=true");
                await Run(false, target, "KUSTOMIZE=true", "KUBECTL=false");
            }

            var e2e = fs.ReadAllText("Tests/E2eTests.cs");
            Assert.Contains("GetEnvironmentVariable(\"KIND_CLUSTER\") ?? \"my-operator-test-e2e\"", e2e);
            Assert.Contains("\"--context\", $\"kind-{kindCluster}\", \"cluster-info\"", e2e);
        }
        finally
        {
            dir.Delete(true);
        }
    }
}
