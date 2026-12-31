using System.CommandLine;
using System.Text;
using Cubebuilder.Cli;
using Cubebuilder.Core.Config;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;
using Cubebuilder.Plugins.CSharp;
using Cubebuilder.Plugins.CSharp.DeployImage.V1Alpha1;
using Cubebuilder.Plugins.External;
using Cubebuilder.Plugins.Optional.AutoUpdate.V1Alpha;
using Cubebuilder.Plugins.Optional.Grafana.V1Alpha;
using Cubebuilder.Plugins.Optional.Helm.V2Alpha;
using KubeMachinery.FileSystem;
using Xunit;

namespace Cubebuilder.Tests;

public sealed class CliCommandsTests
{
    private const string SampleInstallYaml = """
        apiVersion: v1
        kind: Namespace
        metadata:
          name: demo-operator-system
        ---
        apiVersion: v1
        kind: ServiceAccount
        metadata:
          name: demo-operator-controller-manager
          namespace: demo-operator-system
        ---
        apiVersion: apps/v1
        kind: Deployment
        metadata:
          name: demo-operator-controller-manager
          namespace: demo-operator-system
        spec:
          replicas: 1
          selector:
            matchLabels:
              control-plane: controller-manager
          template:
            metadata:
              labels:
                control-plane: controller-manager
            spec:
              serviceAccountName: demo-operator-controller-manager
              containers:
              - name: manager
                image: controller:latest
        """;

    [Fact]
    public void VersionCommand_PrintsStructuredVersion()
    {
        var fs = new InMemoryFileSystem();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, stdout, stderr, discoverExternalPlugins: false);

        var exitCode = cli.Run(["version"]);

        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, stderr.ToString());
        var output = stdout.ToString();
        Assert.Contains($"CubebuilderVersion:\"{CSharpPluginConstants.DefaultRuntimeVersion}\"", output, StringComparison.Ordinal);
        Assert.Contains("KustomizeVersion:\"v5.8.3\"", output, StringComparison.Ordinal);
        Assert.Contains("DotNetVersion:", output, StringComparison.Ordinal);
        Assert.Contains("OS:", output, StringComparison.Ordinal);
        Assert.Contains("Arch:", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("bash", "complete -F _cubebuilder_completions 'cubebuilder'")]
    [InlineData("zsh", "#compdef cubebuilder")]
    [InlineData("fish", "complete -c 'cubebuilder'")]
    [InlineData("powershell", "Register-ArgumentCompleter -Native -CommandName 'cubebuilder'")]
    public void CompletionCommand_EmitsValidScriptForEachShell(string shell, string expectedSnippet)
    {
        var fs = new InMemoryFileSystem();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, stdout, stderr, discoverExternalPlugins: false);

        var exitCode = cli.Run(["completion", shell]);

        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, stderr.ToString());
        var script = stdout.ToString();
        Assert.Contains(expectedSnippet, script, StringComparison.Ordinal);
        Assert.Contains("init", script, StringComparison.Ordinal);
        Assert.Contains("create", script, StringComparison.Ordinal);
        Assert.Contains("edit", script, StringComparison.Ordinal);
        Assert.Contains("alpha", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Init_FailsWhenProjectAlreadyExists()
    {
        var fs = new InMemoryFileSystem();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, stdout, stderr, discoverExternalPlugins: false);

        Assert.Equal(0, cli.Run(["init", "--domain", "example.io", "--project-name", "demo-operator"]));

        var secondStderr = new StringWriter();
        var cli2 = CubebuilderCli.CreateDefault(fs, new StringWriter(), secondStderr, discoverExternalPlugins: false);
        var exitCode = cli2.Run(["init", "--domain", "example.io", "--project-name", "demo-operator"]);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("already exists", secondStderr.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FullWorkflow_Init_CreateApi_CreateWebhook_EditMultigroup_CreateSecondApi()
    {
        var fs = new InMemoryFileSystem();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, stdout, stderr, discoverExternalPlugins: false);

        // 1. init
        Assert.Equal(0, cli.Run([
            "init",
            "--domain", "example.io",
            "--repo", "example.io/demo-operator",
            "--project-name", "demo-operator"
        ]));

        Assert.True(fs.FileExists("PROJECT"));
        Assert.True(fs.FileExists("DemoOperator.csproj"));
        Assert.True(fs.FileExists("DemoOperator.slnx"));
        Assert.True(fs.FileExists("Program.cs"));
        var makefile = fs.ReadAllText("Makefile");
        Assert.Contains("publish: manifests generate", makefile, StringComparison.Ordinal);
        Assert.Contains("$(DOTNET) publish DemoOperator.csproj -c Release -o bin/publish", makefile, StringComparison.Ordinal);
        Assert.True(fs.FileExists("Dockerfile"));
        Assert.True(fs.FileExists("config/default/kustomization.yaml"));
        Assert.True(fs.FileExists("config/manager/manager.yaml"));

        // 2. create api (single-group)
        Assert.Equal(0, cli.Run([
            "create", "api",
            "--group", "cache",
            "--version", "v1alpha1",
            "--kind", "Memcached",
            "--resource",
            "--controller"
        ]));

        Assert.True(fs.FileExists("Api/V1alpha1/Memcached.cs"));
        Assert.True(fs.FileExists("Api/V1alpha1/GroupVersionInfo.cs"));
        Assert.True(fs.FileExists("Controllers/MemcachedReconciler.cs"));
        Assert.True(fs.FileExists("Tests/Controllers/MemcachedReconcilerTests.cs"));
        Assert.True(fs.FileExists("config/samples/cache_v1alpha1_memcached.yaml"));
        Assert.True(fs.FileExists("config/crd/kustomization.yaml"));

        // 3. create webhook
        Assert.Equal(0, cli.Run([
            "create", "webhook",
            "--group", "cache",
            "--version", "v1alpha1",
            "--kind", "Memcached",
            "--defaulting",
            "--programmatic-validation"
        ]));

        Assert.True(fs.FileExists("Webhooks/V1alpha1/MemcachedWebhook.cs"));
        Assert.True(fs.FileExists("Tests/Webhooks/V1alpha1/MemcachedWebhookTests.cs"));
        Assert.True(fs.FileExists("config/webhook/service.yaml"));
        Assert.True(fs.FileExists("config/certmanager/certificate-webhook.yaml"));

        // 4. edit --multigroup
        Assert.Equal(0, cli.Run(["edit", "--multigroup"]));

        // 5. create api in another group (multi-group layout)
        Assert.Equal(0, cli.Run([
            "create", "api",
            "--group", "batch",
            "--version", "v1",
            "--kind", "CronJob",
            "--resource",
            "--controller"
        ]));

        Assert.True(fs.FileExists("Api/Batch/V1/CronJob.cs"));
        Assert.True(fs.FileExists("Controllers/Batch/CronJobReconciler.cs"));
        Assert.True(fs.FileExists("Tests/Controllers/Batch/CronJobReconcilerTests.cs"));
        Assert.True(fs.FileExists("config/samples/batch_v1_cronjob.yaml"));

        // Verify PROJECT state
        var store = new YamlConfigStore(fs);
        store.Load();
        var cfg = store.Config!;
        Assert.Equal("example.io", cfg.Domain);
        Assert.Equal("demo-operator", cfg.ProjectName);
        Assert.Equal("example.io/demo-operator", cfg.Repository);
        Assert.True(cfg.IsMultiGroup());
        Assert.Equal(["csharp.cubebuilder.io/v1"], cfg.PluginChain);
        Assert.Equal(2, cfg.ResourcesLength());

        var memcached = cfg.GetResource(new Gvk("cache", "example.io", "v1alpha1", "Memcached"));
        Assert.True(memcached.HasApi());
        Assert.True(memcached.HasController());
        Assert.True(memcached.HasDefaultingWebhook());
        Assert.True(memcached.HasValidationWebhook());

        var cronJob = cfg.GetResource(new Gvk("batch", "example.io", "v1", "CronJob"));
        Assert.True(cronJob.HasApi());
        Assert.True(cronJob.HasController());
        Assert.Equal(string.Empty, stderr.ToString());
    }

    [Fact]
    public void OptionalPlugins_Grafana_AutoUpdate_Helm_ViaCli()
    {
        var fs = new InMemoryFileSystem();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, stdout, stderr, discoverExternalPlugins: false);

        Assert.Equal(0, cli.Run(["init", "--domain", "example.io", "--project-name", "demo-operator"]));

        // Grafana
        Assert.Equal(0, cli.Run(["edit", "--plugins=grafana/v1-alpha"]));
        Assert.True(fs.FileExists("grafana/controller-runtime-metrics.json"));
        Assert.True(fs.FileExists("grafana/custom-metrics/config.yaml"));

        // AutoUpdate
        Assert.Equal(0, cli.Run(["edit", "--plugins=autoupdate/v1-alpha", "--use-gh-models"]));
        Assert.True(fs.FileExists(".github/workflows/auto_update.yml"));
        Assert.Contains("--use-gh-models", fs.ReadAllText(".github/workflows/auto_update.yml"), StringComparison.Ordinal);

        // Helm (requires dist/install.yaml)
        fs.WriteAllText("dist/install.yaml", SampleInstallYaml);
        Assert.Equal(0, cli.Run(["edit", "--plugins=helm/v2-alpha"]));
        Assert.True(fs.FileExists("dist/chart/Chart.yaml"));
        Assert.True(fs.FileExists("dist/chart/values.yaml"));

        // Verify plugin configs persisted in PROJECT
        var store = new YamlConfigStore(fs);
        store.Load();
        var cfg = store.Config!;
        Assert.True(cfg.HasPluginConfig(PluginKey.KeyFor(new GrafanaV1AlphaPlugin())));
        Assert.True(cfg.HasPluginConfig(PluginKey.KeyFor(new AutoUpdateV1AlphaPlugin())));
        Assert.True(cfg.HasPluginConfig(PluginKey.KeyFor(new HelmV2AlphaPlugin())));

        var autoUpdateCfg = cfg.DecodePluginConfig<AutoUpdatePluginConfig>(PluginKey.KeyFor(new AutoUpdateV1AlphaPlugin()));
        Assert.True(autoUpdateCfg.UseGhModels);

        var helmCfg = cfg.DecodePluginConfig<HelmPluginConfig>(PluginKey.KeyFor(new HelmV2AlphaPlugin()));
        Assert.Equal("dist/install.yaml", helmCfg.ManifestsFile);
        Assert.Equal("dist", helmCfg.OutputDir);
        Assert.Equal(string.Empty, stderr.ToString());
    }

    [Fact]
    public void DeployImagePlugin_CreateApiViaCli()
    {
        var fs = new InMemoryFileSystem();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, stdout, stderr, discoverExternalPlugins: false);

        Assert.Equal(0, cli.Run(["init", "--domain", "example.io", "--project-name", "demo-operator"]));

        var exitCode = cli.Run([
            "create", "api",
            "--plugins=deploy-image/v1-alpha",
            "--group", "cache",
            "--version", "v1alpha1",
            "--kind", "Memcached",
            "--image", "memcached:1.6",
            "--image-container-port", "11211"
        ]);

        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, stderr.ToString());
        Assert.True(fs.FileExists("Api/V1alpha1/Memcached.cs"));
        Assert.True(fs.FileExists("Controllers/MemcachedReconciler.cs"));
        Assert.True(fs.FileExists("Tests/Controllers/MemcachedReconcilerTests.cs"));

        var apiCode = fs.ReadAllText("Api/V1alpha1/Memcached.cs");
        Assert.Contains("11211", apiCode, StringComparison.Ordinal);

        var controllerCode = fs.ReadAllText("Controllers/MemcachedReconciler.cs");
        Assert.Contains("MEMCACHED_IMAGE", controllerCode, StringComparison.Ordinal);
        Assert.Contains("memcached:1.6", fs.ReadAllText("config/manager/manager.yaml"), StringComparison.Ordinal);
        Assert.Contains("ContainerPort", controllerCode, StringComparison.Ordinal);

        var store = new YamlConfigStore(fs);
        store.Load();
        var cfg = store.Config!;
        var diCfg = cfg.DecodePluginConfig<DeployImagePluginConfig>(DeployImageV1Alpha1Plugin.CanonicalPluginKey);
        Assert.Single(diCfg.Resources);
        Assert.Equal("Memcached", diCfg.Resources[0].Kind);
        Assert.Equal("memcached:1.6", diCfg.Resources[0].Options.Image);
        Assert.Equal("11211", diCfg.Resources[0].Options.ContainerPort);
    }

    [Fact]
    public void AlphaGenerate_RoundTripRegeneratesFullProjectIntoOutputDir()
    {
        var fs = new InMemoryFileSystem("/workspace");
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, stdout, stderr, discoverExternalPlugins: false);

        // Populate a rich source project
        Assert.Equal(0, cli.Run([
            "init",
            "--domain", "example.io",
            "--repo", "example.io/demo-operator",
            "--project-name", "demo-operator",
            "--namespaced"
        ]));
        Assert.Equal(0, cli.Run(["edit", "--multigroup"]));
        Assert.Equal(0, cli.Run([
            "create", "api",
            "--group", "apps",
            "--version", "v1",
            "--kind", "Widget",
            "--resource",
            "--controller"
        ]));
        Assert.Equal(0, cli.Run([
            "create", "webhook",
            "--group", "apps",
            "--version", "v1",
            "--kind", "Widget",
            "--defaulting",
            "--programmatic-validation"
        ]));
        Assert.Equal(0, cli.Run([
            "create", "api",
            "--plugins=deploy-image/v1-alpha",
            "--group", "cache",
            "--version", "v1alpha1",
            "--kind", "Memcached",
            "--image", "memcached:1.6",
            "--image-container-port", "11211"
        ]));
        Assert.Equal(0, cli.Run(["edit", "--plugins=grafana/v1-alpha"]));
        Assert.Equal(0, cli.Run(["edit", "--plugins=autoupdate/v1-alpha", "--use-gh-models"]));
        // The in-memory project has no controller-gen process. Supply the input bundle explicitly.
        fs.WriteAllText("fixtures/install.yaml", SampleInstallYaml);
        Assert.True(cli.Run(["edit", "--plugins=helm/v2-alpha", "--manifests=fixtures/install.yaml"]) == 0, stderr.ToString());

        // Run alpha generate into a fresh output directory
        var genCode = cli.Run(["alpha", "generate", "--input-dir", ".", "--output-dir", "/regenerated"]);
        Assert.Equal(0, genCode);
        Assert.Equal(string.Empty, stderr.ToString());

        // Verify generated files in /regenerated
        Assert.True(fs.FileExists("/regenerated/PROJECT"));
        Assert.True(fs.FileExists("/regenerated/DemoOperator.csproj"));
        Assert.True(fs.FileExists("/regenerated/DemoOperator.slnx"));
        Assert.True(fs.FileExists("/regenerated/Api/Apps/V1/Widget.cs"));
        Assert.True(fs.FileExists("/regenerated/Controllers/Apps/WidgetReconciler.cs"));
        Assert.True(fs.FileExists("/regenerated/Webhooks/Apps/V1/WidgetWebhook.cs"));
        Assert.True(fs.FileExists("/regenerated/Api/Cache/V1alpha1/Memcached.cs"));
        Assert.True(fs.FileExists("/regenerated/Controllers/Cache/MemcachedReconciler.cs"));
        Assert.True(fs.FileExists("/regenerated/config/default/kustomization.yaml"));
        Assert.True(fs.FileExists("/regenerated/grafana/controller-runtime-metrics.json"));
        Assert.True(fs.FileExists("/regenerated/.github/workflows/auto_update.yml"));
        Assert.True(fs.FileExists("/regenerated/dist/chart/Chart.yaml"));

        // Verify regenerated PROJECT matches source metadata
        var regenStore = new YamlConfigStore(fs);
        regenStore.LoadFrom("/regenerated/PROJECT");
        var regenCfg = regenStore.Config!;

        Assert.Equal("example.io", regenCfg.Domain);
        Assert.Equal("demo-operator", regenCfg.ProjectName);
        Assert.Equal("example.io/demo-operator", regenCfg.Repository);
        Assert.True(regenCfg.IsMultiGroup());
        Assert.True(regenCfg.IsNamespaced());
        Assert.Equal(2, regenCfg.ResourcesLength());

        var widget = regenCfg.GetResource(new Gvk("apps", "example.io", "v1", "Widget"));
        Assert.True(widget.HasApi());
        Assert.True(widget.HasController());
        Assert.True(widget.HasDefaultingWebhook());
        Assert.True(widget.HasValidationWebhook());

        var diCfg = regenCfg.DecodePluginConfig<DeployImagePluginConfig>(DeployImageV1Alpha1Plugin.CanonicalPluginKey);
        Assert.Single(diCfg.Resources);
        Assert.Equal("memcached:1.6", diCfg.Resources[0].Options.Image);
        Assert.True(regenCfg.HasPluginConfig(PluginKey.KeyFor(new GrafanaV1AlphaPlugin())));
        Assert.True(regenCfg.HasPluginConfig(PluginKey.KeyFor(new AutoUpdateV1AlphaPlugin())));
        Assert.True(regenCfg.HasPluginConfig(PluginKey.KeyFor(new HelmV2AlphaPlugin())));
    }

    [Fact]
    public void AlphaUpdate_CleanMerge_OrchestratesThreeWayGitMerge()
    {
        var fs = CreateInitializedInMemoryProject();
        var git = new FakeGitCommandRunner(fs, currentBranch: "main");
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, stdout, stderr, gitRunner: git, discoverExternalPlugins: false);

        var exitCode = cli.Run([
            "alpha", "update",
            "--from-version", CubebuilderVersion.Current.CliVersion,
            "--to-version", "v" + CubebuilderVersion.Current.CliVersion,
            "--from-branch", "main",
            "--output-branch", "upgrade-current"
        ]);

        Assert.Equal(0, exitCode);
        Assert.Empty(stderr.ToString());
        Assert.Contains("Update completed cleanly", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("upgrade-current", stdout.ToString(), StringComparison.Ordinal);

        Assert.Contains(git.Invocations, cmd => cmd.StartsWith("worktree remove --force ", StringComparison.Ordinal));
        Assert.Contains(git.Invocations, cmd => cmd.Contains("checkout -b tmp-ancestor-", StringComparison.Ordinal));
        Assert.Contains(git.Invocations, cmd => cmd.Contains("checkout -b tmp-original-", StringComparison.Ordinal));
        Assert.Contains(git.Invocations, cmd => cmd.EndsWith("rm -rf --ignore-unmatch .", StringComparison.Ordinal));
        Assert.Contains(git.Invocations, cmd => cmd.Contains("checkout -b tmp-upgrade-", StringComparison.Ordinal));
        Assert.Contains(git.Invocations, cmd => cmd.Contains("checkout -b tmp-merge-", StringComparison.Ordinal));
        Assert.Contains(git.Invocations, cmd => cmd.Contains("merge --no-edit --no-commit tmp-original-", StringComparison.Ordinal));
        Assert.Contains(git.Invocations, cmd => cmd.Contains("-c merge.renameLimit=999999 -c diff.renameLimit=999999 -c merge.conflictStyle=merge", StringComparison.Ordinal));
        Assert.Contains(git.Invocations, cmd => cmd == "checkout --no-overwrite-ignore -b upgrade-current main");
        Assert.Contains(git.Invocations, cmd => cmd.Contains("read-tree --reset -u tmp-merge-", StringComparison.Ordinal));
    }

    [Fact]
    public void AlphaUpdate_DryRun_DoesNotMutateGitBranches()
    {
        var fs = CreateInitializedInMemoryProject();
        var git = new FakeGitCommandRunner(fs, currentBranch: "main");
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, stdout, stderr, gitRunner: git, discoverExternalPlugins: false);

        var exitCode = cli.Run([
            "alpha", "update",
            "--from-version", "0.1.0",
            "--to-version", "0.2.0",
            "--dry-run"
        ]);

        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, stderr.ToString());
        Assert.Contains("Dry-run: alpha update plan", stdout.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(git.Invocations, cmd => cmd.StartsWith("checkout", StringComparison.Ordinal));
        Assert.DoesNotContain(git.Invocations, cmd => cmd.StartsWith("commit", StringComparison.Ordinal));
        Assert.DoesNotContain(git.Invocations, cmd => cmd.StartsWith("merge", StringComparison.Ordinal));
    }

    [Fact]
    public void AlphaUpdate_DirtyWorkingTree_IsRejected()
    {
        var fs = CreateInitializedInMemoryProject();
        var git = new FakeGitCommandRunner(fs, statusPorcelainOutput: " M Program.cs\n");
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, stdout, stderr, gitRunner: git, discoverExternalPlugins: false);

        var exitCode = cli.Run(["alpha", "update", "--from-branch", "main"]);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("uncommitted changes", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(git.Invocations, cmd => cmd.StartsWith("checkout", StringComparison.Ordinal));
    }

    [Fact]
    public void AlphaUpdate_Conflict_FailsWithoutForce_AndSucceedsWithForce()
    {
        // Without --force -> fails and reports conflicted files
        var fs1 = CreateInitializedInMemoryProject();
        var git1 = new FakeGitCommandRunner(fs1,
            mergeConflict: true,
            conflictedFiles: ["Program.cs", "Makefile"]);
        var stderr1 = new StringWriter();
        var cli1 = CubebuilderCli.CreateDefault(fs1, new StringWriter(), stderr1, gitRunner: git1, discoverExternalPlugins: false);

        var codeWithoutForce = cli1.Run(["alpha", "update", "--from-branch", "main"]);
        Assert.NotEqual(0, codeWithoutForce);
        Assert.Contains("merge conflicts detected", stderr1.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Program.cs", stderr1.ToString(), StringComparison.Ordinal);

        // With --force -> commits conflict markers and exits 0
        var fs2 = CreateInitializedInMemoryProject();
        var git2 = new FakeGitCommandRunner(fs2,
            mergeConflict: true,
            conflictedFiles: ["Program.cs", "Makefile"]);
        var stdout2 = new StringWriter();
        var stderr2 = new StringWriter();
        var cli2 = CubebuilderCli.CreateDefault(fs2, stdout2, stderr2, gitRunner: git2, discoverExternalPlugins: false);

        var codeWithForce = cli2.Run([
            "alpha", "update",
            "--from-branch", "main",
            "--output-branch", "forced-upgrade",
            "--force"
        ]);
        Assert.Equal(0, codeWithForce);
        Assert.Contains("conflicts committed (--force)", stdout2.ToString(), StringComparison.Ordinal);
        Assert.Contains(git2.Invocations, cmd => cmd == "checkout --no-overwrite-ignore -B forced-upgrade main");
        Assert.Contains(git2.Invocations, cmd => cmd.Contains("read-tree --reset -u tmp-merge-", StringComparison.Ordinal));
    }

    [Fact]
    public void ExternalPlugin_DiscoveryAndInvocationThroughCli()
    {
        var fs = new InMemoryFileSystem("/workspace");
        const string pluginDir = "/ext-plugins";
        const string pluginExe = "/ext-plugins/custom.ext.io/v1/custom.ext.io";
        fs.WriteAllText(pluginExe, "#!/bin/sh\n");
        fs.SetExecutable(pluginExe);

        var runner = new DelegateExternalProcessRunner((exe, stdinJson, _, _) =>
        {
            var req = ExternalPluginProtocol.DeserializeRequest(stdinJson);
            PluginResponse response = req.Command switch
            {
                "metadata" => new PluginResponse
                {
                    ApiVersion = ExternalPluginProtocol.ApiVersionV1Alpha1,
                    Command = "metadata",
                    Metadata = new SubcommandMetadata("Custom external plugin", "cubebuilder edit --plugins=custom.ext.io/v1")
                },
                "flags" => new PluginResponse
                {
                    ApiVersion = ExternalPluginProtocol.ApiVersionV1Alpha1,
                    Command = "flags",
                    Flags =
                    [
                        new ExternalPluginFlag
                        {
                            Name = "greeting",
                            Type = "string",
                            Default = "default-hi",
                            Usage = "Greeting text to write"
                        }
                    ]
                },
                "edit" => CreateEditResponse(req),
                _ => new PluginResponse
                {
                    ApiVersion = ExternalPluginProtocol.ApiVersionV1Alpha1,
                    Command = req.Command
                }
            };

            return new ExternalProcessResult(0, ExternalPluginProtocol.SerializeResponse(response), string.Empty);
        });

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(
            fs,
            stdout,
            stderr,
            externalPluginsPath: pluginDir,
            externalProcessRunner: runner,
            discoverExternalPlugins: true);

        Assert.Equal(0, cli.Run(["init", "--domain", "example.io", "--project-name", "demo-operator"]));

        var editCode = cli.Run(["edit", "--plugins=custom.ext.io/v1", "--greeting", "hello-from-external"]);
        Assert.Equal(0, editCode);
        Assert.Equal(string.Empty, stderr.ToString());
        Assert.True(fs.FileExists("external-greeting.txt"));
        Assert.Equal("hello-from-external", fs.ReadAllText("external-greeting.txt"));

        static PluginResponse CreateEditResponse(PluginRequest req)
        {
            var greeting = "missing";
            for (var i = 0; i < req.Args.Count; i++)
            {
                if (req.Args[i] == "--greeting" && i + 1 < req.Args.Count)
                {
                    greeting = req.Args[i + 1];
                }
            }

            var universe = new PluginUniverse
            {
                ["external-greeting.txt"] = greeting
            };
            return new PluginResponse
            {
                ApiVersion = ExternalPluginProtocol.ApiVersionV1Alpha1,
                Command = "edit",
                Universe = universe
            };
        }
    }

    [Fact]
    public void SharedFlagDeduplication_PropagatesDomainProjectNameAndNamespacedToAllBundledPlugins()
    {
        var fs = new InMemoryFileSystem();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, stdout, stderr, discoverExternalPlugins: false);

        var exitCode = cli.Run([
            "init",
            "--domain", "acme.dev",
            "--project-name", "acme-op",
            "--namespaced"
        ]);

        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, stderr.ToString());
        // CSharpV1Plugin received --project-name and --namespaced
        Assert.True(fs.FileExists("AcmeOp.csproj"));
        Assert.Contains("WATCH_NAMESPACE", fs.ReadAllText("Program.cs"), StringComparison.Ordinal);
        // KustomizeV2Plugin received --project-name and --namespaced
        Assert.True(fs.FileExists("config/manager/manager.yaml"));
        Assert.Contains("WATCH_NAMESPACE", fs.ReadAllText("config/manager/manager.yaml"), StringComparison.Ordinal);
        Assert.Contains("namePrefix: acme-op-", fs.ReadAllText("config/default/kustomization.yaml"), StringComparison.Ordinal);

        var store = new YamlConfigStore(fs);
        store.Load();
        Assert.Equal("acme.dev", store.Config!.Domain);
        Assert.Equal("acme-op", store.Config.ProjectName);
        Assert.True(store.Config.IsNamespaced());
    }

    [Fact]
    public void BaseCSharpV1Plugin_ScaffoldsWithoutKustomizeManifests()
    {
        var fs = new InMemoryFileSystem();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, stdout, stderr, discoverExternalPlugins: false);

        var exitCode = cli.Run([
            "init",
            "--plugins=base.csharp.cubebuilder.io/v1",
            "--domain", "example.io",
            "--project-name", "minimal-op"
        ]);

        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, stderr.ToString());
        Assert.True(fs.FileExists("MinimalOp.csproj"));
        Assert.True(fs.FileExists("Program.cs"));
        Assert.False(fs.FileExists("config/default/kustomization.yaml"));
    }

    [Fact]
    public void CreateApi_FailsCleanlyWithoutProjectFile()
    {
        var fs = new InMemoryFileSystem();
        var stderr = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), stderr, discoverExternalPlugins: false);

        var exitCode = cli.Run([
            "create", "api",
            "--group", "cache",
            "--version", "v1",
            "--kind", "Memcached"
        ]);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("PROJECT", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AlphaUpdate_RealGitRepo_ThreeWayMerge_PreservesEditsAndDeletions_RestoresPaths_AndSquashesCommit()
    {
        var repoDir = CreateTempGitRepo();
        try
        {
            var fs = new OsFileSystem(repoDir);
            var git = ProcessGitCommandRunner.Instance;

            // Write initial project at v0.1.0, then apply user customizations (edit + delete + add + custom CI workflow)
            WriteVersionedScaffold(fs, version: "0.1.0", programBody: "// user customized Program.cs\nConsole.WriteLine(\"custom\");\n");
            fs.DeleteFile("Dockerfile"); // User intentionally deleted Dockerfile
            fs.WriteAllText("CustomHelper.cs", "public static class CustomHelper {}\n");
            fs.WriteAllText(".github/workflows/ci.yml", "name: User Custom CI\n");

            RunRealGit(git, repoDir, "add", "-A");
            RunRealGit(git, repoDir, "commit", "-m", "initial user project");

            Func<string, IFileSystem, int> versionedRunner = (version, targetFs) =>
            {
                WriteVersionedScaffold(targetFs, version);
                return 0;
            };

            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var cli = CubebuilderCli.CreateDefault(
                fs,
                stdout,
                stderr,
                gitRunner: git,
                discoverExternalPlugins: false,
                versionedScaffoldRunner: versionedRunner);

            var exitCode = cli.Run([
                "alpha", "update",
                "--from-version", "0.1.0",
                "--to-version", "0.2.0",
                "--from-branch", "main",
                "--output-branch", "update-0.2.0",
                "--restore-path", ".github/workflows"
            ]);

            Assert.True(exitCode == 0, $"alpha update failed ({exitCode}): {stderr}\n{stdout}");
            Assert.Equal(string.Empty, stderr.ToString());
            Assert.Contains("Update completed cleanly", stdout.ToString(), StringComparison.Ordinal);

            // Verify merged tree on update-0.2.0
            Assert.Equal("update-0.2.0", RunRealGit(git, repoDir, "rev-parse", "--abbrev-ref", "HEAD").Trim());
            Assert.Contains("user customized Program.cs", fs.ReadAllText("Program.cs"), StringComparison.Ordinal);
            Assert.Contains("Scaffold v0.2.0 docs", fs.ReadAllText("README.md"), StringComparison.Ordinal);
            Assert.True(fs.FileExists("UPGRADE_NOTES.md"));
            Assert.True(fs.FileExists("CustomHelper.cs"));
            // User-deleted file MUST NOT be resurrected!
            Assert.False(fs.FileExists("Dockerfile"), "User-deleted Dockerfile was resurrected!");
            // --restore-path MUST restore .github/workflows/ci.yml from main
            Assert.Equal("name: User Custom CI\n", fs.ReadAllText(".github/workflows/ci.yml"));

            // Verify squashed into a single commit on top of main and all tmp-* branches cleaned up
            var commitCount = RunRealGit(git, repoDir, "rev-list", "--count", "main..update-0.2.0").Trim();
            Assert.Equal("1", commitCount);

            var branches = RunRealGit(git, repoDir, "branch", "--list", "tmp-*").Trim();
            Assert.Equal(string.Empty, branches);
        }
        finally
        {
            TryDeleteDirectory(repoDir);
        }
    }

    [Fact]
    public void AlphaUpdate_RealGitRepo_DetachedHead_FailsCleanly()
    {
        var repoDir = CreateTempGitRepo();
        try
        {
            var fs = new OsFileSystem(repoDir);
            var git = ProcessGitCommandRunner.Instance;

            WriteVersionedScaffold(fs, "0.1.0");
            RunRealGit(git, repoDir, "add", "-A");
            RunRealGit(git, repoDir, "commit", "-m", "initial commit");
            var sha = RunRealGit(git, repoDir, "rev-parse", "HEAD").Trim();
            RunRealGit(git, repoDir, "checkout", "--detach", sha);

            var stderr = new StringWriter();
            var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), stderr, gitRunner: git, discoverExternalPlugins: false);

            var exitCode = cli.Run(["alpha", "update", "--from-version", "0.1.0", "--to-version", "0.2.0"]);

            Assert.NotEqual(0, exitCode);
            Assert.Contains("detached HEAD", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.True(fs.FileExists("PROJECT"));
            Assert.Equal(string.Empty, RunRealGit(git, repoDir, "branch", "--list", "tmp-*").Trim());
        }
        finally
        {
            TryDeleteDirectory(repoDir);
        }
    }

    [Fact]
    public void AlphaUpdate_RealGitRepo_Conflict_WithoutForceKeepsMergeBranch_AndWithForceCommitsMarkers()
    {
        var repoDir = CreateTempGitRepo();
        try
        {
            var fs = new OsFileSystem(repoDir);
            var git = ProcessGitCommandRunner.Instance;

            // User modifies README.md (same line as v0.2.0 upgrade) -> guaranteed conflict
            WriteVersionedScaffold(fs, "0.1.0");
            fs.WriteAllText("README.md", "# User conflicting README line\n");
            RunRealGit(git, repoDir, "add", "-A");
            RunRealGit(git, repoDir, "commit", "-m", "user edit");

            Func<string, IFileSystem, int> versionedRunner = (version, targetFs) =>
            {
                WriteVersionedScaffold(targetFs, version);
                return 0;
            };

            // 1. Without --force: fails cleanly, keeps ONLY tmp-merge-*, removes ancestor/original/upgrade
            var stderr1 = new StringWriter();
            var cli1 = CubebuilderCli.CreateDefault(
                fs, new StringWriter(), stderr1, gitRunner: git, discoverExternalPlugins: false, versionedScaffoldRunner: versionedRunner);

            var exitWithoutForce = cli1.Run([
                "alpha", "update",
                "--from-version", "0.1.0",
                "--to-version", "0.2.0",
                "--from-branch", "main",
                "--output-branch", "conflict-out"
            ]);

            Assert.NotEqual(0, exitWithoutForce);
            Assert.Contains("README.md", stderr1.ToString(), StringComparison.Ordinal);
            Assert.StartsWith("tmp-merge-", RunRealGit(git, repoDir, "rev-parse", "--abbrev-ref", "HEAD").Trim(), StringComparison.Ordinal);
            Assert.Equal(string.Empty, RunRealGit(git, repoDir, "branch", "--list", "tmp-ancestor-*").Trim());
            Assert.Equal(string.Empty, RunRealGit(git, repoDir, "branch", "--list", "tmp-original-*").Trim());
            Assert.Equal(string.Empty, RunRealGit(git, repoDir, "branch", "--list", "tmp-upgrade-*").Trim());

            // Clean up manual merge branch and return to main before testing --force
            var keptMergeBranch = RunRealGit(git, repoDir, "rev-parse", "--abbrev-ref", "HEAD").Trim();
            RunRealGit(git, repoDir, "merge", "--abort");
            RunRealGit(git, repoDir, "checkout", "main");
            RunRealGit(git, repoDir, "branch", "-D", keptMergeBranch);

            // 2. With --force: commits conflict markers in a single squashed commit on output branch
            var stdout2 = new StringWriter();
            var stderr2 = new StringWriter();
            var cli2 = CubebuilderCli.CreateDefault(
                fs, stdout2, stderr2, gitRunner: git, discoverExternalPlugins: false, versionedScaffoldRunner: versionedRunner);

            var exitWithForce = cli2.Run([
                "alpha", "update",
                "--from-version", "0.1.0",
                "--to-version", "0.2.0",
                "--from-branch", "main",
                "--output-branch", "conflict-forced",
                "--force"
            ]);

            Assert.True(exitWithForce == 0, $"alpha update --force failed: {stderr2}");
            Assert.Contains("conflicts committed (--force)", stdout2.ToString(), StringComparison.Ordinal);
            Assert.Equal("conflict-forced", RunRealGit(git, repoDir, "rev-parse", "--abbrev-ref", "HEAD").Trim());
            Assert.Contains("<<<<<<<", fs.ReadAllText("README.md"), StringComparison.Ordinal);
            Assert.Equal("1", RunRealGit(git, repoDir, "rev-list", "--count", "main..conflict-forced").Trim());
            Assert.Equal(string.Empty, RunRealGit(git, repoDir, "branch", "--list", "tmp-*").Trim());
        }
        finally
        {
            TryDeleteDirectory(repoDir);
        }
    }

    [Fact]
    public void AlphaUpdate_RejectsOutputBranchEqualToFromBranch_AndFatalMergeErrorUnderForce()
    {
        // 1. output-branch == from-branch rejected
        var fs1 = CreateInitializedInMemoryProject();
        var git1 = new FakeGitCommandRunner(fs1, currentBranch: "main");
        var stderr1 = new StringWriter();
        var cli1 = CubebuilderCli.CreateDefault(fs1, new StringWriter(), stderr1, gitRunner: git1, discoverExternalPlugins: false);

        var sameBranchExit = cli1.Run(["alpha", "update", "--from-branch", "main", "--output-branch", "main"]);
        Assert.NotEqual(0, sameBranchExit);
        Assert.Contains("cannot be the same", stderr1.ToString(), StringComparison.OrdinalIgnoreCase);

        // 2. Fatal git error (exit 128) during merge MUST NOT be treated as a conflict even under --force,
        //    and MUST roll back to starting branch and delete temp branches.
        var fs2 = CreateInitializedInMemoryProject();
        var git2 = new FakeGitCommandRunner(fs2, currentBranch: "main", mergeExitCode: 128, conflictedFiles: []);
        var stderr2 = new StringWriter();
        var cli2 = CubebuilderCli.CreateDefault(fs2, new StringWriter(), stderr2, gitRunner: git2, discoverExternalPlugins: false);

        var fatalExit = cli2.Run([
            "alpha", "update",
            "--from-branch", "main",
            "--output-branch", "upgrade-out",
            "--force"
        ]);
        Assert.NotEqual(0, fatalExit);
        Assert.Contains("git merge failed", stderr2.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(git2.Invocations, cmd => cmd.StartsWith("worktree remove --force ", StringComparison.Ordinal));
        Assert.Contains(git2.Invocations, cmd => cmd.StartsWith("branch -D tmp-merge-", StringComparison.Ordinal));
        Assert.DoesNotContain(git2.Invocations, cmd => cmd.StartsWith("checkout --no-overwrite-ignore -B upgrade-out", StringComparison.Ordinal));
    }

    [Fact]
    public void AlphaUpdate_PushAndGhIssueFlags_AreAcceptedAndHandledCleanly()
    {
        var fs = CreateInitializedInMemoryProject();
        var git = new FakeGitCommandRunner(fs, currentBranch: "main");
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(
            fs,
            stdout,
            stderr,
            gitRunner: git,
            discoverExternalPlugins: false,
            versionedScaffoldRunner: (_, _) => 0);

        var exitCode = cli.Run([
            "alpha", "update",
            "--from-version", "0.1.0",
            "--to-version", "0.2.0",
            "--from-branch", "main",
            "--output-branch", "auto-update-out",
            "--force",
            "--push",
            "--restore-path", ".github/workflows",
            "--open-gh-issue",
            "--use-gh-models"
        ]);

        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, stderr.ToString());
        Assert.Contains(git.Invocations, cmd => cmd.EndsWith("push -u origin auto-update-out", StringComparison.Ordinal));
        Assert.Contains(git.Invocations, cmd => cmd == "--literal-pathspecs checkout main -- .github/workflows");
        Assert.Contains("Notice:", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void IrregularPlural_CreateWebhookWithoutPluralFlag_SucceedsAndInheritsPlural()
    {
        var fs = new InMemoryFileSystem();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, stdout, stderr, discoverExternalPlugins: false);

        Assert.Equal(0, cli.Run(["init", "--domain", "example.io", "--project-name", "demo-operator"]));
        Assert.Equal(0, cli.Run([
            "create", "api",
            "--group", "cache",
            "--version", "v1",
            "--kind", "Foo",
            "--plural", "foobars",
            "--resource",
            "--controller"
        ]));

        // Omit --plural on create webhook; CLI must inherit 'foobars' from PROJECT!
        var webhookExit = cli.Run([
            "create", "webhook",
            "--group", "cache",
            "--version", "v1",
            "--kind", "Foo",
            "--defaulting"
        ]);

        Assert.True(webhookExit == 0, $"create webhook failed: {stderr}");
        Assert.Equal(string.Empty, stderr.ToString());

        var store = new YamlConfigStore(fs);
        store.Load();
        var res = store.Config!.GetResource(new Gvk("cache", "example.io", "v1", "Foo"));
        Assert.Equal("foobars", res.Plural);
        Assert.True(res.HasDefaultingWebhook());
    }

    [Fact]
    public void MissingVersionOrKind_WithKustomizeV2Only_FailsCleanly()
    {
        var fs = new InMemoryFileSystem();
        var cliInit = CubebuilderCli.CreateDefault(fs, new StringWriter(), new StringWriter(), discoverExternalPlugins: false);
        Assert.Equal(0, cliInit.Run(["init", "--plugins=kustomize/v2", "--domain", "example.io", "--project-name", "demo-op"]));

        // Missing --version
        var stderr1 = new StringWriter();
        var cli1 = CubebuilderCli.CreateDefault(fs, new StringWriter(), stderr1, discoverExternalPlugins: false);
        Assert.NotEqual(0, cli1.Run(["create", "api", "--plugins=kustomize/v2", "--group", "cache", "--kind", "Memcached"]));
        Assert.Contains("--version", stderr1.ToString(), StringComparison.OrdinalIgnoreCase);

        // Missing --kind
        var stderr2 = new StringWriter();
        var cli2 = CubebuilderCli.CreateDefault(fs, new StringWriter(), stderr2, discoverExternalPlugins: false);
        Assert.NotEqual(0, cli2.Run(["create", "api", "--plugins=kustomize/v2", "--group", "cache", "--version", "v1"]));
        Assert.Contains("--kind", stderr2.ToString(), StringComparison.OrdinalIgnoreCase);

        // Invalid Kind (lowercase) caught by mandatory resource.Validate() even for kustomize/v2 alone
        var stderr3 = new StringWriter();
        var cli3 = CubebuilderCli.CreateDefault(fs, new StringWriter(), stderr3, discoverExternalPlugins: false);
        Assert.NotEqual(0, cli3.Run(["create", "api", "--plugins=kustomize/v2", "--group", "cache", "--version", "v1", "--kind", "lowercase"]));
        Assert.Contains("uppercase", stderr3.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UnknownPlugin_WithPluginFlags_ReportsPluginResolutionErrorNotUnrecognizedOption()
    {
        var fs = new InMemoryFileSystem();
        var stderr = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), stderr, discoverExternalPlugins: false);

        var exitCode = cli.Run(["init", "--plugins=nonexistent/v1", "--domain", "example.io"]);

        Assert.NotEqual(0, exitCode);
        var err = stderr.ToString();
        Assert.Contains("nonexistent/v1", err, StringComparison.Ordinal);
        Assert.DoesNotContain("Unrecognized command or argument '--domain'", err, StringComparison.Ordinal);
    }

    [Fact]
    public void PluginFlagBinder_SupportsFloat_RejectsTypeMismatch_AndPreservesBuiltInHelp()
    {
        // 1. Float flag support
        double? capturedFloat = null;
        var root = new RootCommand();
        var cmd = new Command("test");
        var floatSub = new DelegateInitSubcommand(flags =>
            flags.AddFloat("threshold", defaultValue: 0.5, description: "Threshold value", onSet: v => capturedFloat = v));

        var binder = new PluginFlagBinder(cmd, root.Options);
        binder.Bind(cmd, floatSub);
        var parseResult = cmd.Parse(["--threshold", "0.875"]);
        Assert.Empty(parseResult.Errors);
        binder.ApplyParsedValues(parseResult);
        Assert.Equal(0.875, capturedFloat);

        // 2. Type mismatch against pre-existing CLI option throws clear conflict error
        var cmdWithPlural = new Command("api");
        cmdWithPlural.Add(new Option<string>("--plural"));
        var conflictingSub = new DelegateInitSubcommand(flags =>
            flags.AddBool("plural", defaultValue: false, description: "Conflicting bool plural"));
        var mismatchBinder = new PluginFlagBinder(cmdWithPlural, root.Options);
        var mismatchEx = Assert.Throws<InvalidOperationException>(() => mismatchBinder.Bind(cmdWithPlural, conflictingSub));
        Assert.Contains("conflicts with existing CLI option", mismatchEx.Message, StringComparison.OrdinalIgnoreCase);

        // 3. Built-in -h / --help preservation
        var helpShadowSub = new DelegateInitSubcommand(flags =>
            flags.AddString("host", defaultValue: "localhost", description: "Host", shortAlias: "h"));
        var helpCmd = new Command("serve");
        var helpBinder = new PluginFlagBinder(helpCmd, root.Options);
        helpBinder.Bind(helpCmd, helpShadowSub);
        var hostOpt = Assert.Single(helpCmd.Options, o => o.Name == "--host");
        Assert.DoesNotContain("-h", hostOpt.Aliases);

        var helpNameConflictSub = new DelegateInitSubcommand(flags =>
            flags.AddBool("help", defaultValue: false, description: "Shadow help"));
        Assert.Throws<InvalidOperationException>(() => helpBinder.Bind(helpCmd, helpNameConflictSub));
    }

    [Fact]
    public void ScopedFileSystem_BlocksPathTraversalAndRootedPathsOutsideRoot()
    {
        var mem = new InMemoryFileSystem("/workspace");
        mem.CreateDirectory("/workspace/project");
        mem.WriteAllText("/workspace/secret.txt", "top-secret");
        mem.WriteAllText("/etc/passwd", "root:x:0:0");

        var scoped = new ScopedFileSystem(mem, "/workspace/project");
        scoped.WriteAllText("sub/ok.txt", "safe");
        Assert.Equal("safe", scoped.ReadAllText("sub/ok.txt"));

        Assert.Throws<InvalidOperationException>(() => scoped.ReadAllText("../secret.txt"));
        Assert.Throws<InvalidOperationException>(() => scoped.WriteAllText("../../escape.txt", "bad"));
        Assert.Throws<InvalidOperationException>(() => scoped.ReadAllText("/etc/passwd"));
        Assert.Throws<InvalidOperationException>(() => scoped.FileExists("/etc/passwd"));
        Assert.Throws<ArgumentNullException>(() => scoped.EnumerateFiles(null!).ToList());
        Assert.Throws<ArgumentNullException>(() => scoped.EnumerateDirectories(null!).ToList());
    }

    [Fact]
    public void CompletionGenerator_IncludesSecondLevelFlags_FixesZshFishPowerShell_AndExcludesGlobalVersion()
    {
        var fs = new InMemoryFileSystem();
        var scripts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var shell in new[] { "bash", "zsh", "fish", "powershell" })
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var cli = CubebuilderCli.CreateDefault(fs, stdout, stderr, discoverExternalPlugins: false);
            Assert.Equal(0, cli.Run(["completion", shell]));
            Assert.Equal(string.Empty, stderr.ToString());
            scripts[shell] = stdout.ToString();
        }

        // All 4 shells include 2nd-level flags (--group, --defaulting, --from-version, --push, --restore-path)
        foreach (var (shell, script) in scripts)
        {
            Assert.True(script.Contains("group", StringComparison.Ordinal), $"{shell} missing --group");
            Assert.True(script.Contains("defaulting", StringComparison.Ordinal), $"{shell} missing --defaulting");
            Assert.True(script.Contains("from-version", StringComparison.Ordinal), $"{shell} missing --from-version");
            Assert.True(script.Contains("restore-path", StringComparison.Ordinal), $"{shell} missing --restore-path");
        }

        // Zsh: compdef AFTER function definition, NO `_cubebuilder "$@"` at EOF
        var zsh = scripts["zsh"];
        Assert.StartsWith("#compdef cubebuilder", zsh, StringComparison.Ordinal);
        var fnIdx = zsh.IndexOf("_cubebuilder() {", StringComparison.Ordinal);
        var compdefIdx = zsh.IndexOf("compdef _cubebuilder 'cubebuilder'", StringComparison.Ordinal);
        Assert.True(fnIdx > 0 && compdefIdx > fnIdx, "Expected `compdef _cubebuilder 'cubebuilder'` after `_cubebuilder()`");
        Assert.DoesNotContain("_cubebuilder \"$@\"", zsh, StringComparison.Ordinal);

        // Fish: sibling guards on nested subcommands, and --version is NOT a global option
        var fish = scripts["fish"];
        Assert.Contains("not __fish_seen_subcommand_from api webhook", fish, StringComparison.Ordinal);
        Assert.Contains("not __fish_seen_subcommand_from generate update", fish, StringComparison.Ordinal);
        Assert.DoesNotContain("complete -c 'cubebuilder' -l 'version'", fish, StringComparison.Ordinal);

        // Bash: global_opts does NOT contain --version
        var bashGlobalLine = scripts["bash"]
            .Split('\n')
            .Single(l => l.Contains("local global_opts=", StringComparison.Ordinal));
        Assert.DoesNotContain("--version", bashGlobalLine, StringComparison.Ordinal);

        // PowerShell: $globalOpts does NOT contain --version and checks $wordToComplete
        var ps = scripts["powershell"];
        var psGlobalLine = ps
            .Split('\n')
            .Single(l => l.Contains("$globalOpts =", StringComparison.Ordinal));
        Assert.DoesNotContain("--version", psGlobalLine, StringComparison.Ordinal);
        Assert.Contains("[string]::IsNullOrEmpty($wordToComplete)", ps, StringComparison.Ordinal);
    }

    [Fact]
    public void AlphaGenerate_PreservesLicenseNone_AndDoesNotWipeOnValidationFailure()
    {
        // 1. Preserve --license none when hack/boilerplate.cs.txt is absent
        var fs = new InMemoryFileSystem("/workspace");
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), new StringWriter(), discoverExternalPlugins: false);
        Assert.Equal(0, cli.Run([
            "init",
            "--domain", "example.io",
            "--project-name", "no-license-op",
            "--license", "none"
        ]));
        if (fs.FileExists("hack/boilerplate.cs.txt"))
        {
            fs.DeleteFile("hack/boilerplate.cs.txt");
        }

        Assert.Equal(0, cli.Run(["alpha", "generate", "--input-dir", ".", "--output-dir", "/out"]));
        var regeneratedProgram = fs.ReadAllText("/out/Program.cs");
        Assert.DoesNotContain("Apache License", regeneratedProgram, StringComparison.OrdinalIgnoreCase);

        // 2. Failed validation MUST NOT wipe existing files on in-place alpha generate!
        var fs2 = new InMemoryFileSystem("/broken");
        fs2.WriteAllText("PROJECT", """
            domain: example.io
            layout:
            - nonexistent.plugin.io/v1
            projectName: broken-op
            version: "3"
            """);
        fs2.WriteAllText("ImportantUserFile.cs", "// must survive failed validation\n");

        var stderr2 = new StringWriter();
        var cli2 = CubebuilderCli.CreateDefault(fs2, new StringWriter(), stderr2, discoverExternalPlugins: false);
        var exitCode = cli2.Run(["alpha", "generate"]);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("nonexistent.plugin.io/v1", stderr2.ToString(), StringComparison.Ordinal);
        Assert.True(fs2.FileExists("ImportantUserFile.cs"), "alpha generate wiped user files despite validation failure!");
        Assert.True(fs2.FileExists("PROJECT"));
    }

    [Fact]
    public void AlphaGenerate_HandlesMultiVersionSharedController_AndDeployImageExtraControllerAndDashCommand()
    {
        var fs = new InMemoryFileSystem("/workspace");
        var stderr = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), stderr, discoverExternalPlugins: false);

        Assert.Equal(0, cli.Run(["init", "--domain", "example.io", "--project-name", "demo-op"]));
        Assert.Equal(0, cli.Run([
            "create", "api",
            "--plugins=deploy-image/v1-alpha",
            "--group", "cache",
            "--version", "v1alpha1",
            "--kind", "Memcached",
            "--image", "memcached:1.6",
            "--image-container-command=-m,64,-v"
        ]));
        // Add an extra named controller on the deploy-image resource
        Assert.Equal(0, cli.Run([
            "create", "api",
            "--group", "cache",
            "--version", "v1alpha1",
            "--kind", "Memcached",
            "--resource=false",
            "--controller=true",
            "--controller-name", "backup"
        ]));
        // Add a second version v1beta1 of Memcached and manually record shared controller name in PROJECT
        Assert.Equal(0, cli.Run([
            "create", "api",
            "--group", "cache",
            "--version", "v1beta1",
            "--kind", "Memcached",
            "--resource=true",
            "--controller=false"
        ]));
        var store = new YamlConfigStore(fs);
        store.Load();
        var v1beta1 = store.Config!.GetResource(new Gvk("cache", "example.io", "v1beta1", "Memcached"));
        v1beta1.Controllers = new ResourceControllers();
        v1beta1.Controllers.AddController("memcached");
        store.Config.UpdateResource(v1beta1);
        store.Save();

        var genExit = cli.Run(["alpha", "generate", "--input-dir", ".", "--output-dir", "/regen"]);
        Assert.True(genExit == 0, $"alpha generate failed: {stderr}");
        Assert.True(fs.FileExists("/regen/Api/V1alpha1/Memcached.cs"));
        Assert.True(fs.FileExists("/regen/Api/V1beta1/Memcached.cs"));
        Assert.True(fs.FileExists("/regen/Controllers/MemcachedReconciler.cs"));
        Assert.True(fs.FileExists("/regen/Controllers/BackupReconciler.cs"));
    }

    [Fact]
    public async Task BareParentCommands_PrintHelpAndReturnZero_AndRunAsyncAwaits()
    {
        var fs = new InMemoryFileSystem();
        var cases = new (string[] Args, string ExpectedSubcommand)[]
        {
            (Array.Empty<string>(), "init"),
            (["help"], "init"),
            (["create"], "api"),
            (["alpha"], "generate"),
            (["completion"], "bash")
        };

        foreach (var (args, expectedSubcommand) in cases)
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var cli = CubebuilderCli.CreateDefault(fs, stdout, stderr, discoverExternalPlugins: false);

            var exitCode = await cli.RunAsync(args);

            Assert.Equal(0, exitCode);
            Assert.Equal(string.Empty, stderr.ToString());
            Assert.Contains(expectedSubcommand, stdout.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void DeprecationWarnings_EmittedOnlyOnExecutedPluginCommands_IncludingBundleMembers()
    {
        var fs = new InMemoryFileSystem();
        var deprecatedMember = new DeprecatedTestInitPlugin("dep-member.test.io", "dep-member is deprecated!");
        var bundle = new PluginBundle("bundle.test.io", new PluginVersion(1), [deprecatedMember], "Bundle with deprecated member");

        // 1. Running `version` must NOT emit deprecation warning
        var versionStderr = new StringWriter();
        var cliVersion = new CubebuilderCliBuilder()
            .WithFileSystem(fs)
            .WithOutput(new StringWriter(), versionStderr)
            .WithDefaultProjectVersion(ProjectVersion.V3)
            .WithDefaultPlugins(ProjectVersion.V3, bundle)
            .WithExternalPlugins(enabled: false)
            .Build();
        Assert.Equal(0, cliVersion.Run(["version"]));
        Assert.Equal(string.Empty, versionStderr.ToString());

        // 2. Running `init` executes the bundle member and MUST emit the deprecation warning
        var initStderr = new StringWriter();
        var cliInit = new CubebuilderCliBuilder()
            .WithFileSystem(fs)
            .WithOutput(new StringWriter(), initStderr)
            .WithDefaultProjectVersion(ProjectVersion.V3)
            .WithDefaultPlugins(ProjectVersion.V3, bundle)
            .WithExternalPlugins(enabled: false)
            .Build();
        Assert.Equal(0, cliInit.Run(["init"]));
        Assert.Contains("dep-member is deprecated!", initStderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Lifecycle_SavesProjectBeforePostScaffold_AndExternalPluginReceivesPluginChain()
    {
        // 1. PROJECT must exist on disk BEFORE PostScaffold runs
        var fs = new InMemoryFileSystem();
        var projectExistedDuringPostScaffold = false;
        var postScaffoldPlugin = new DelegateInitPlugin(
            "order.test.io",
            onPostScaffold: () => projectExistedDuringPostScaffold = fs.FileExists("PROJECT"));

        var cliOrder = new CubebuilderCliBuilder()
            .WithFileSystem(fs)
            .WithOutput(new StringWriter(), new StringWriter())
            .WithDefaultProjectVersion(ProjectVersion.V3)
            .WithDefaultPlugins(ProjectVersion.V3, postScaffoldPlugin)
            .WithExternalPlugins(enabled: false)
            .Build();
        Assert.Equal(0, cliOrder.Run(["init"]));
        Assert.True(projectExistedDuringPostScaffold, "PROJECT was not saved before PostScaffold()!");

        // 2. External plugin receives active resolved PluginChain
        var extFs = new InMemoryFileSystem("/workspace");
        const string pluginDir = "/ext-plugins";
        const string pluginExe = "/ext-plugins/chain.ext.io/v1/chain.ext.io";
        extFs.WriteAllText(pluginExe, "#!/bin/sh\n");
        extFs.SetExecutable(pluginExe);

        List<string>? observedChain = null;
        var runner = new DelegateExternalProcessRunner((_, stdinJson, _, _) =>
        {
            var req = ExternalPluginProtocol.DeserializeRequest(stdinJson);
            if (req.Command == "edit")
            {
                observedChain = req.PluginChain;
            }

            return new ExternalProcessResult(
                0,
                ExternalPluginProtocol.SerializeResponse(new PluginResponse
                {
                    ApiVersion = ExternalPluginProtocol.ApiVersionV1Alpha1,
                    Command = req.Command
                }),
                string.Empty);
        });

        var cliExt = CubebuilderCli.CreateDefault(
            extFs, new StringWriter(), new StringWriter(), externalPluginsPath: pluginDir, externalProcessRunner: runner, discoverExternalPlugins: true);
        Assert.Equal(0, cliExt.Run(["init", "--domain", "example.io", "--project-name", "demo-op"]));
        Assert.Equal(0, cliExt.Run(["edit", "--plugins=chain.ext.io/v1"]));

        Assert.NotNull(observedChain);
        Assert.Contains("chain.ext.io/v1", observedChain!);
    }

    [Fact]
    public void GlobalOptions_BetweenCreateAndApi_DoNotConsumeTheSubcommand()
    {
        var fs = CreateInitializedInMemoryProject();
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);
        Assert.True(cli.Run(["--project-version", "3", "create", "--plugins", "deploy-image/v1-alpha", "api",
            "--group", "cache", "--version", "v1", "--kind", "Memcached", "--image", "memcached:1.6"]) == 0, errors.ToString());
        Assert.True(fs.FileExists("Api/V1/Memcached.cs"));
    }

    [Theory]
    [InlineData("Pod")]
    [InlineData("Service")]
    [InlineData("ConfigMap")]
    [InlineData("Secret")]
    [InlineData("Namespace")]
    [InlineData("Node")]
    public void CoreResource_ControllerAndWebhook_UseBuiltInModel(string kind)
    {
        var fs = CreateInitializedInMemoryProject();
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);
        string[] flags = ["--group", "core", "--version", "v1", "--kind", kind];
        Assert.True(cli.Run(["create", "api", .. flags, "--resource=false"]) == 0, errors.ToString());
        Assert.True(cli.Run(["create", "webhook", .. flags, "--domain", "", "--defaulting"]) == 0, errors.ToString());
        var store = new YamlConfigStore(fs);
        store.Load();
        var resource = Assert.Single(store.Config!.GetResources());
        Assert.True(resource.Core);
        Assert.Empty(resource.Domain);
        Assert.True(resource.HasController() && resource.HasDefaultingWebhook());
        Assert.False(resource.HasApi());
        var alias = $"using {kind} = k8s.Models.V1{kind};";
        Assert.Contains(alias, fs.ReadAllText($"Controllers/{kind}Reconciler.cs"));
        var webhook = fs.ReadAllText($"Webhooks/V1/{kind}Webhook.cs");
        Assert.Contains(alias, webhook);
        Assert.Contains("Groups = [\"\"]", webhook);
        Assert.Contains(alias, fs.ReadAllText($"Tests/Webhooks/V1/{kind}WebhookTests.cs"));
    }

    [Theory]
    [InlineData("other.io")]
    [InlineData("")]
    public void AlphaGenerate_RetainsResourceMetadataAndUnknownPlugins(string domain)
    {
        var fs = CreateInitializedInMemoryProject();
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);
        Assert.Equal(0, cli.Run(["create", "api", "--group", "cache", "--domain", domain, "--version", "v1", "--kind", "Widget"]));
        Assert.Equal(0, cli.Run(["create", "webhook", "--group", "core", "--version", "v1", "--kind", "Pod", "--defaulting"]));
        var store = new YamlConfigStore(fs);
        store.Load();
        var widget = store.Config!.GetResource(new Gvk("cache", domain, "v1", "Widget"));
        widget.Api!.Ssa = true;
        store.Config.UpdateResource(widget);
        store.Config.EncodePluginConfig("extra.io/v1", System.Text.Json.Nodes.JsonNode.Parse("""{"nested":[1,"two"]}"""));
        var external = new Resource
        {
            Gvk = new Gvk("remote", "vendor.io", "v1", "Tenant"),
            External = true, Path = "Vendor.Remote.Models", Package = "Vendor.Remote@1.2", Plural = "tenants"
        };
        store.Config.AddResource(external);
        store.Save();
        Assert.True(cli.Run(["create", "api", "--group", "remote", "--version", "v1", "--kind", "Tenant", "--resource=false"]) == 0, errors.ToString());
        Assert.True(cli.Run(["alpha", "generate", "--output-dir", "."]) == 0, errors.ToString());
        store.Load();
        Assert.Equal(3, store.Config.ResourcesLength());
        Assert.True(store.Config.GetResource(widget.Gvk).Api!.Ssa);
        Assert.True(store.Config.GetResource(new Gvk("core", "", "v1", "Pod")).Core);
        var tenant = store.Config.GetResource(external.Gvk);
        Assert.True(tenant.External);
        Assert.Equal(external.Path, tenant.Path);
        Assert.Equal(external.Package, tenant.Package);
        Assert.Contains("using Tenant = global::Vendor.Remote.Models.Tenant;", fs.ReadAllText("Controllers/TenantReconciler.cs"));
        Assert.Equal("""{"nested":[1,"two"]}""", Assert.IsType<ConfigV3>(store.Config).Plugins["extra.io/v1"]!.ToJsonString());
    }

    [Fact]
    public void ExternalPlugin_ProbesOnlyActiveCommand_AndForwardsExtraArgsAndArrayTypes()
    {
        var fs = CreateInitializedInMemoryProject();
        var calls = new List<(PluginRequest Request, string? Directory)>();
        var runner = new DelegateExternalProcessRunner((_, json, _, directory) =>
        {
            var request = ExternalPluginProtocol.DeserializeRequest(json);
            calls.Add((request, directory));
            var response = new PluginResponse { Command = request.Command };
            if (request.Command == "flags")
            {
                response.Flags =
                [
                    new ExternalPluginFlag { Name = "item", Type = "stringArray" },
                    new ExternalPluginFlag { Name = "label", Type = "stringSlice" },
                    new ExternalPluginFlag { Name = "plural", Type = "string" },
                    new ExternalPluginFlag { Name = "implicit", Type = "string", Default = "default" }
                ];
            }
            return new ExternalProcessResult(0, ExternalPluginProtocol.SerializeResponse(response), "");
        });
        var plugin = new ExternalPlugin("custom.io", new PluginVersion(1), "/host/plugin", processRunner: runner);
        var errors = new StringWriter();
        var cli = CubebuilderCliBuilder.CreateDefaultBuilder().WithPlugins(plugin).WithExternalPlugins(enabled: false)
            .WithFileSystem(fs).WithOutput(new StringWriter(), errors).Build();
        Assert.Equal(0, cli.Run(["--plugins", "custom.io/v1", "version"]));
        Assert.Empty(calls);
        Assert.True(cli.Run(["--plugins", "custom.io/v1", "create", "api", "--kind", "Mouse", "--version", "v1",
            "--group", "cache", "--plural", "mice", "--item", "a,b", "--item", "c", "--label", "x,y",
            "--unknown", "extra", "--another=value"]) == 0, errors.ToString());
        Assert.Equal(["metadata", "flags", "create api"], calls.Select(c => c.Request.Command));
        Assert.All(calls, c => Assert.Equal(fs.GetCurrentDirectory(), c.Directory));
        Assert.Equal(["--group", "cache", "--version", "v1", "--kind", "Mouse",
            "--item", "a,b", "--item", "c", "--label", "x", "--label", "y",
            "--plural", "mice", "--unknown", "extra", "--another=value"], calls[^1].Request.Args);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AlphaGenerate_ExternalDiscoverySurvivesStaging_AndReplayFailureLeavesInputUntouched(bool fail)
    {
        var fs = CreateInitializedInMemoryProject();
        var host = new InMemoryFileSystem("/host");
        const string exe = "/plugins/replay.io/v1/replay.io";
        host.WriteAllText(exe, "#!/bin/sh");
        host.SetExecutable(exe);
        var store = new YamlConfigStore(fs);
        store.Load();
        store.Config!.SetPluginChain([.. store.Config.PluginChain, "replay.io/v1"]);
        store.Save();
        var original = fs.ReadAllText("PROJECT");
        fs.WriteAllText(".git/HEAD", "ref: refs/heads/main");
        fs.WriteAllText("Program.cs", "custom contents");
        fs.WriteAllBytes("custom.bin", [0, 255]);
        var calls = new List<string>();
        var runner = new DelegateExternalProcessRunner((path, json, _, directory) =>
        {
            Assert.Equal(exe, path);
            Assert.StartsWith("/tmp/cubebuilder-generate-", directory);
            var req = ExternalPluginProtocol.DeserializeRequest(json);
            calls.Add(req.Command);
            var res = new PluginResponse { Command = req.Command };
            if (req.Command == "init")
            {
                Assert.Contains("Program.cs", req.Universe.Keys);
                if (fail) return new ExternalProcessResult(2, "", "intentional replay failure");
                res.Universe["PROJECT"] = req.Universe["PROJECT"];
                res.Universe["generated.txt"] = "success";
            }
            return new ExternalProcessResult(0, ExternalPluginProtocol.SerializeResponse(res), "");
        });
        var errors = new StringWriter();
        var cli = CubebuilderCliBuilder.CreateDefaultBuilder().WithFileSystem(fs).WithPluginDiscoveryFileSystem(host)
            .WithExternalPlugins("/plugins", runner).WithOutput(new StringWriter(), errors).Build();
        var result = cli.Run(["alpha", "generate"]);
        Assert.True(result == (fail ? 1 : 0), errors.ToString());
        Assert.Equal(["metadata", "flags", "init"], calls);
        Assert.Empty(fs.EnumerateDirectories("/tmp"));
        Assert.Equal("ref: refs/heads/main", fs.ReadAllText(".git/HEAD"));
        if (fail)
        {
            Assert.Contains("intentional replay failure", errors.ToString());
            Assert.Equal(original, fs.ReadAllText("PROJECT"));
            Assert.Equal("custom contents", fs.ReadAllText("Program.cs"));
            Assert.Equal(new byte[] { 0, 255 }, fs.ReadAllBytes("custom.bin"));
        }
        else
        {
            Assert.Equal("success", fs.ReadAllText("generated.txt"));
            Assert.False(fs.FileExists("custom.bin"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Bundle_RollsBackAllFiles_WhenSecondPluginOrSaveFails(bool saveFailure)
    {
        var fs = new InMemoryFileSystem();
        fs.WriteAllBytes("tool", [0, 255]);
        fs.SetExecutable("tool");
        fs.WriteAllText("existing", "before");
        var first = new DelegateInitPlugin("first.io", onScaffold: target =>
        {
            target.DeleteFile("tool");
            target.WriteAllText("existing", "after");
            target.WriteAllText("new/path", "partial");
        });
        var second = new DelegateInitPlugin("second.io", onScaffold: target =>
        {
            if (saveFailure) target.CreateDirectory("PROJECT");
            else throw new InvalidOperationException("second plugin failed");
        });
        var bundle = new PluginBundle("bundle.io", new PluginVersion(1), [first, second], "test");
        var errors = new StringWriter();
        var cli = new CubebuilderCliBuilder().WithFileSystem(fs).WithDefaultPlugins(ProjectVersion.V3, bundle)
            .WithOutput(new StringWriter(), errors).WithExternalPlugins(enabled: false).Build();
        Assert.Equal(1, cli.Run(["init"]));
        Assert.Contains(saveFailure ? "path is a directory" : "second plugin failed", errors.ToString());
        Assert.Equal("before", fs.ReadAllText("existing"));
        Assert.Equal(new byte[] { 0, 255 }, fs.ReadAllBytes("tool"));
        Assert.True(fs.IsExecutable("tool"));
        Assert.Empty(fs.EnumerateDirectories("."));
        Assert.False(fs.FileExists("PROJECT"));
    }

    [Fact]
    public void SharedFlags_SecondaryAliasAndImplicitDefaultsReachEveryPlugin()
    {
        var cmd = new Command("test");
        var binder = new PluginFlagBinder(cmd);
        string? observed = null;
        var first = binder.Bind(cmd, new DelegateInitSubcommand(f => f.AddString("shared", "first", shortAlias: "a")));
        var second = binder.Bind(cmd, new DelegateInitSubcommand(f => f.AddString("shared", "second", shortAlias: "b", onSet: v => observed = v)));
        binder.ApplyParsedValues(cmd.Parse(Array.Empty<string>()));
        Assert.Equal("first", observed);
        Assert.False(second.Find("shared")!.IsSet);
        var parsed = cmd.Parse(["-b", "explicit"]);
        Assert.Empty(parsed.Errors);
        binder.ApplyParsedValues(parsed);
        Assert.Equal("explicit", first.Get<string>("shared"));
        Assert.Equal("explicit", observed);
        Assert.True(second.Find("shared")!.IsSet);
    }

    [Theory]
    [InlineData("-f")]
    [InlineData("--help")]
    [InlineData("a..b")]
    [InlineData("a~b")]
    [InlineData("a^b")]
    [InlineData("a:b")]
    [InlineData("a\\b")]
    [InlineData("a b")]
    [InlineData("a\tb")]
    [InlineData("a.")]
    [InlineData("a.lock/b")]
    [InlineData("a@{b")]
    [InlineData("a//b")]
    [InlineData(".hidden")]
    [InlineData("a/*")]
    [InlineData("a/")]
    public void AlphaUpdate_RejectsUnsafeBranchNamesBeforeGitOrScaffolding(string branch)
    {
        var fs = new InMemoryFileSystem();
        var git = new FakeGitCommandRunner(fs);
        foreach (var option in new[] { "--from-branch", "--output-branch" })
        {
            var errors = new StringWriter();
            var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, gitRunner: git, discoverExternalPlugins: false);
            Assert.NotEqual(0, cli.Run(["alpha", "update", $"{option}={branch}", "--force"]));
            Assert.Contains(option, errors.ToString());
            Assert.Empty(git.Invocations);
        }
    }

    [Fact]
    public void AlphaUpdate_RealGit_InProcessScaffoldPreservesIgnoredFilesAndProtectsExistingBranch()
    {
        var dir = CreateTempGitRepo();
        try
        {
            var fs = new OsFileSystem(dir);
            var git = ProcessGitCommandRunner.Instance;
            var errors = new StringWriter();
            var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);
            Assert.Equal(0, cli.Run(["init", "--project-name", "demo", "--domain", "example.org", "--fetch-deps=false"]));
            fs.WriteAllText(".gitignore", ".env\nlocal/\n");
            fs.WriteAllText(".env", "private");
            fs.WriteAllBytes("local/user.bin", [255, 0, 1]);
            RunRealGit(git, dir, "add", "-A");
            RunRealGit(git, dir, "commit", "-m", "initial");
            RunRealGit(git, dir, "checkout", "-b", "upgrades/release");
            RunRealGit(git, dir, "commit", "--allow-empty", "-m", "precious");
            var original = RunRealGit(git, dir, "rev-parse", "HEAD");
            RunRealGit(git, dir, "checkout", "main");
            string[] args = ["alpha", "update", "--output-branch", "upgrades/release"];
            Assert.NotEqual(0, cli.Run(args));
            Assert.Contains("--force", errors.ToString());
            Assert.Contains("--output-branch", errors.ToString());
            Assert.Equal(original, RunRealGit(git, dir, "rev-parse", "upgrades/release"));
            Assert.Equal("main", RunRealGit(git, dir, "branch", "--show-current").Trim());
            Assert.True(cli.Run([.. args, "--force"]) == 0, errors.ToString());
            Assert.Equal("upgrades/release", RunRealGit(git, dir, "branch", "--show-current").Trim());
            Assert.NotEqual(original, RunRealGit(git, dir, "rev-parse", "HEAD"));
            Assert.Equal("private", fs.ReadAllText(".env"));
            Assert.Equal(new byte[] { 255, 0, 1 }, fs.ReadAllBytes("local/user.bin"));
            Assert.Single(RunRealGit(git, dir, "worktree", "list").Split('\n', StringSplitOptions.RemoveEmptyEntries));
            Assert.Empty(RunRealGit(git, dir, "status", "--porcelain"));
        }
        finally { TryDeleteDirectory(dir); }
    }

    [Fact]
    public void AlphaUpdate_RealGit_FailedScaffoldCleansWorktreeWithoutTouchingLiveFiles()
    {
        var dir = CreateTempGitRepo();
        try
        {
            var fs = new OsFileSystem(dir);
            var git = ProcessGitCommandRunner.Instance;
            WriteVersionedScaffold(fs, "0.1.0");
            fs.WriteAllText(".gitignore", ".env\n");
            fs.WriteAllText(".env", "private");
            RunRealGit(git, dir, "add", "-A");
            RunRealGit(git, dir, "commit", "-m", "initial");
            var errors = new StringWriter();
            string? staging = null;
            var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false,
                versionedScaffoldRunner: (_, target) =>
                {
                    staging = target.GetCurrentDirectory();
                    target.DeleteFile("Program.cs");
                    return 7;
                });
            Assert.NotEqual(0, cli.Run(["alpha", "update"]));
            Assert.Contains("exit code 7", errors.ToString());
            Assert.NotNull(staging);
            Assert.NotEqual(dir, staging);
            Assert.False(Directory.Exists(staging));
            Assert.Equal("private", fs.ReadAllText(".env"));
            Assert.True(fs.FileExists("Program.cs"));
            Assert.Equal("main", RunRealGit(git, dir, "branch", "--show-current").Trim());
            Assert.Empty(RunRealGit(git, dir, "branch", "--list", "tmp-*"));
            Assert.Single(RunRealGit(git, dir, "worktree", "list").Split('\n', StringSplitOptions.RemoveEmptyEntries));
        }
        finally { TryDeleteDirectory(dir); }
    }

    [Fact]
    public void CompletionGenerator_QuotesShellLiteralsAndMarksValueOptions()
    {
        var root = new RootCommand();
        var cmd = new Command("sample");
        cmd.Add(new Option<string>("--input") { Description = "Input path" });
        cmd.Add(new Option<bool>("--force") { Description = "Force" });
        root.Add(cmd);
        const string name = @"cube\builder's";
        var bash = CompletionGenerator.Generate("bash", name, root);
        Assert.Contains("""COMPREPLY+=("$word")""", bash);
        Assert.Contains("--plugins|--project-version", bash);
        Assert.Contains(@"'cube\builder'\''s'", bash);
        var fish = CompletionGenerator.Generate("fish", name, root);
        Assert.Contains(@"-c 'cube\\builder\'s'", fish);
        var ps = CompletionGenerator.Generate("powershell", name, root);
        Assert.Contains(@"-CommandName 'cube\builder''s'", ps);
        Assert.Contains("@('--plugins', '--project-version')", ps);
        var zsh = CompletionGenerator.Generate("zsh", name, root);
        Assert.Contains("'--input=[Input path]:value:'", zsh);
        Assert.Contains("'--force[Force]'", zsh);
    }

    [Fact]
    public void AlphaUpdate_RealGit_RefusesCheckoutOverIgnoredFileEvenWithForce()
    {
        var dir = CreateTempGitRepo();
        try
        {
            var fs = new OsFileSystem(dir);
            var git = ProcessGitCommandRunner.Instance;
            WriteVersionedScaffold(fs, "0.1.0");
            fs.WriteAllText(".gitignore", ".env\n");
            fs.WriteAllText(".env", "private");
            RunRealGit(git, dir, "add", "-A");
            RunRealGit(git, dir, "commit", "-m", "initial");
            RunRealGit(git, dir, "branch", "existing");
            var before = RunRealGit(git, dir, "rev-parse", "existing");
            var errors = new StringWriter();
            var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false,
                versionedScaffoldRunner: (version, target) =>
                {
                    WriteVersionedScaffold(target, version);
                    if (version == "0.2.0")
                    {
                        target.DeleteFile(".gitignore");
                        target.WriteAllText(".env", "generated");
                    }
                    return 0;
                });
            Assert.NotEqual(0, cli.Run(["alpha", "update", "--to-version", "0.2.0", "--output-branch", "existing", "--force"]));
            Assert.Contains("checkout", errors.ToString());
            Assert.Equal("private", fs.ReadAllText(".env"));
            Assert.Equal(before, RunRealGit(git, dir, "rev-parse", "existing"));
            Assert.Equal("main", RunRealGit(git, dir, "branch", "--show-current").Trim());
        }
        finally { TryDeleteDirectory(dir); }
    }

    [Fact]
    public void WorkspaceSnapshot_ExcludesBuildDirectoriesDuringCaptureAndRollback()
    {
        var backing = new InMemoryFileSystem("/workspace");
        backing.WriteAllText("PROJECT", "version: \"3\"\n");
        backing.WriteAllBytes("bin/Release/net11.0/operator", [1, 2, 3, 4]);
        backing.WriteAllBytes("obj/project.assets.json", [5, 6]);
        var scoped = new ScopedFileSystem(backing, "/workspace");

        Assert.Throws<InvalidOperationException>(() =>
            WorkspaceSnapshot.RunTransaction(scoped, () =>
            {
                scoped.WriteAllText("Api/Broken.cs", "broken");
                scoped.WriteAllBytes("bin/Release/net11.0/new.pdb", [9, 9]);
                throw new InvalidOperationException("boom");
            }));

        Assert.False(backing.FileExists("Api/Broken.cs"));
        Assert.True(backing.FileExists("bin/Release/net11.0/operator"));
        Assert.True(backing.FileExists("bin/Release/net11.0/new.pdb"));
        Assert.True(backing.FileExists("obj/project.assets.json"));
    }

    [Fact]
    public void AlphaUpdate_ExecutesExternalVersionedBinariesFromConfiguredDirectory()
    {
        if (OperatingSystem.IsWindows()) return;

        var repoDir = CreateTempGitRepo();
        var binDir = Path.Combine(Path.GetTempPath(), $"cubebuilder-bins-{Guid.NewGuid():N}");
        Directory.CreateDirectory(binDir);
        var prevEnv = Environment.GetEnvironmentVariable("CUBEBUILDER_BINARY_DIR");
        try
        {
            var fs = new OsFileSystem(repoDir);
            var git = ProcessGitCommandRunner.Instance;
            WriteVersionedScaffold(fs, "0.0.8");
            fs.WriteAllText("VERSION_STAMP.txt", "v0.0.8-ancestor\n");
            RunRealGit(git, repoDir, "add", "-A");
            RunRealGit(git, repoDir, "commit", "-m", "initial");

            foreach (var (ver, marker) in new[] { ("0.0.8", "v0.0.8-ancestor"), ("0.0.9", "v0.0.9-upgraded") })
            {
                var script = Path.Combine(binDir, $"cubebuilder-{ver}");
                File.WriteAllText(script, $"#!/usr/bin/env bash\nset -e\nprintf '{marker}\\n' > VERSION_STAMP.txt\n");
                File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            Environment.SetEnvironmentVariable("CUBEBUILDER_BINARY_DIR", binDir);
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var cli = CubebuilderCli.CreateDefault(fs, stdout, stderr, gitRunner: git, discoverExternalPlugins: false);
            var code = cli.Run(["alpha", "update", "--from-version", "v0.0.8", "--to-version", "0.0.9", "--output-branch", "upgraded"]);
            Assert.True(code == 0, $"alpha update failed ({code}): {stderr}");
            Assert.DoesNotContain("Cannot resolve", stderr.ToString());
            Assert.Equal("v0.0.9-upgraded\n", fs.ReadAllText("VERSION_STAMP.txt"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CUBEBUILDER_BINARY_DIR", prevEnv);
            TryDeleteDirectory(binDir);
            TryDeleteDirectory(repoDir);
        }
    }

    [Theory]
    [InlineData(new[] { "help", "init" }, "--domain")]
    [InlineData(new[] { "help", "create" }, "api")]
    [InlineData(new[] { "help", "create", "api" }, "--external-api-path")]
    [InlineData(new[] { "help", "create", "webhook" }, "--defaulting")]
    [InlineData(new[] { "help", "edit" }, "--multigroup")]
    [InlineData(new[] { "help", "alpha" }, "update")]
    [InlineData(new[] { "help", "alpha", "update" }, "--show-commits")]
    [InlineData(new[] { "help", "alpha", "generate" }, "--output-dir")]
    [InlineData(new[] { "help", "completion" }, "bash")]
    public void HelpSubcommand_RoutesToTargetCommandAndExitsZero(string[] args, string expectedSnippet)
    {
        var fs = new InMemoryFileSystem();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, stdout, stderr, discoverExternalPlugins: false);

        var exitCode = cli.Run(args);

        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, stderr.ToString());
        Assert.Contains(expectedSnippet, stdout.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("help nonexistent")]
    [InlineData("help create nonexistent")]
    public void HelpSubcommand_UnknownCommand_ReturnsNonZero(string commandLine)
    {
        var fs = new InMemoryFileSystem();
        var stderr = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), stderr, discoverExternalPlugins: false);

        var exitCode = cli.Run(commandLine.Split(' '));

        Assert.NotEqual(0, exitCode);
        Assert.Contains("Unknown help topic", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void GlobalFlagsBeforeCommand_PreParseCorrectly_AndUnknownBuiltInFlagsAreRejected()
    {
        var cases = new[]
        {
            new[] { "--plugins=csharp/v1", "init", "--domain", "example.com", "--project-name", "p-eq" },
            new[] { "--plugins", "csharp/v1", "init", "--domain", "example.com", "--project-name", "p-sp" },
            new[] { "--project-version=3", "init", "--domain", "example.com", "--project-name", "pv-eq" },
            new[] { "--project-version", "3", "init", "--domain", "example.com", "--project-name", "pv-sp" }
        };

        foreach (var args in cases)
        {
            var fs = new InMemoryFileSystem();
            var stderr = new StringWriter();
            var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), stderr, discoverExternalPlugins: false);
            var exitCode = cli.Run(args);
            Assert.True(exitCode == 0, $"Args [{string.Join(' ', args)}] failed: {stderr}");
            Assert.True(fs.FileExists("PROJECT"));
        }

        // Unrecognized flags on built-in plugins MUST be rejected with non-zero exit code
        var fsReject = CreateInitializedInMemoryProject();
        var err1 = new StringWriter();
        var cliReject = CubebuilderCli.CreateDefault(fsReject, new StringWriter(), err1, discoverExternalPlugins: false);
        Assert.NotEqual(0, cliReject.Run(["edit", "--totally-unknown-flag"]));
        Assert.Contains("--totally-unknown-flag", err1.ToString(), StringComparison.Ordinal);

        var err2 = new StringWriter();
        var cliReject2 = CubebuilderCli.CreateDefault(fsReject, new StringWriter(), err2, discoverExternalPlugins: false);
        Assert.NotEqual(0, cliReject2.Run(["create", "api", "--group", "cache", "--version", "v1", "--kind", "Foo", "--bogus-opt"]));
        Assert.Contains("--bogus-opt", err2.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void UpstreamKubebuilderPluginAliases_AndPluginChainOrdering_WorkAcrossCommands()
    {
        var fs = new InMemoryFileSystem("/workspace");
        var stderr = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), stderr, discoverExternalPlugins: false);

        Assert.True(cli.Run([
            "init",
            "--plugins=kustomize.common.kubebuilder.io/v2,base.csharp.cubebuilder.io/v1",
            "--domain", "example.io",
            "--project-name", "alias-op"
        ]) == 0, stderr.ToString());

        var store = new YamlConfigStore(fs);
        store.Load();
        Assert.Equal(["kustomize.common.cubebuilder.io/v2", "base.csharp.cubebuilder.io/v1"], store.Config!.PluginChain);

        Assert.True(cli.Run(["create", "api", "--group", "cache", "--version", "v1", "--kind", "Widget"]) == 0, stderr.ToString());
        Assert.True(cli.Run(["create", "webhook", "--group", "cache", "--version", "v1", "--kind", "Widget", "--defaulting"]) == 0, stderr.ToString());
        Assert.True(cli.Run(["edit", "--plugins=grafana.kubebuilder.io/v1-alpha"]) == 0, stderr.ToString());
        Assert.True(fs.FileExists("grafana/controller-runtime-metrics.json"));
        Assert.True(cli.Run(["alpha", "generate", "--output-dir", "/regen"]) == 0, stderr.ToString());
        Assert.True(fs.FileExists("/regen/Api/V1/Widget.cs"));
        Assert.True(fs.FileExists("/regen/grafana/controller-runtime-metrics.json"));
    }

    [Fact]
    public void Cli_BuiltInK8sIoGroupAndExternalCrd_SkipCrdGenerationAndWireProgram()
    {
        var fs = CreateInitializedInMemoryProject();
        var stderr = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), stderr, discoverExternalPlugins: false);

        // Built-in networking.k8s.io Ingress
        Assert.True(cli.Run([
            "create", "api",
            "--group", "networking",
            "--version", "v1",
            "--kind", "Ingress",
            "--resource=false",
            "--controller=true"
        ]) == 0, stderr.ToString());

        Assert.True(cli.Run([
            "create", "webhook",
            "--group", "networking.k8s.io",
            "--version", "v1",
            "--kind", "Ingress",
            "--defaulting"
        ]) == 0, stderr.ToString());

        Assert.False(fs.FileExists("config/crd/kustomization.yaml"));

        // External CRD
        Assert.True(cli.Run([
            "create", "api",
            "--group", "cert-manager",
            "--version", "v1",
            "--kind", "Certificate",
            "--resource=false",
            "--controller=true",
            "--external-api-path", "CertManager.Api.V1",
            "--external-api-domain", "io",
            "--external-api-module", "CertManager.Api@1.14.0"
        ]) == 0, stderr.ToString());

        var store = new YamlConfigStore(fs);
        store.Load();
        Assert.Equal("example.io", store.Config!.Domain);
        var ingress = store.Config.GetResource(new Gvk("networking", "k8s.io", "v1", "Ingress"));
        Assert.True(ingress.Core);
        Assert.False(ingress.HasApi());
        Assert.True(ingress.HasController());
        Assert.True(ingress.HasDefaultingWebhook());

        var cert = store.Config.GetResource(new Gvk("cert-manager", "io", "v1", "Certificate"));
        Assert.True(cert.External);
        Assert.Equal("CertManager.Api.V1", cert.Path);
        Assert.Equal("CertManager.Api@1.14.0", cert.Package);
        Assert.Contains("scheme.AddKnownType<global::CertManager.Api.V1.Certificate>", fs.ReadAllText("Program.cs"));
        Assert.Contains("Include=\"CertManager.Api\" Version=\"1.14.0\"", fs.ReadAllText("DemoOperator.csproj"));
    }

    [Fact]
    public void AlphaUpdate_ShowCommitsCustomMessagesGitConfigPostGenerateAndCompareUrl()
    {
        // 1. Validate --show-commits + --restore-path rejection and invalid --git-config
        var fsVal = CreateInitializedInMemoryProject();
        var gitVal = new FakeGitCommandRunner(fsVal, currentBranch: "main");
        var errVal1 = new StringWriter();
        var cliVal1 = CubebuilderCli.CreateDefault(fsVal, new StringWriter(), errVal1, gitRunner: gitVal, discoverExternalPlugins: false);
        Assert.NotEqual(0, cliVal1.Run(["alpha", "update", "--show-commits", "--restore-path", ".github/workflows"]));
        Assert.Contains("--restore-path", errVal1.ToString(), StringComparison.Ordinal);

        var errVal2 = new StringWriter();
        var cliVal2 = CubebuilderCli.CreateDefault(fsVal, new StringWriter(), errVal2, gitRunner: gitVal, discoverExternalPlugins: false);
        Assert.NotEqual(0, cliVal2.Run(["alpha", "update", "--git-config", "missing-equals"]));
        Assert.Contains("--git-config", errVal2.ToString(), StringComparison.Ordinal);

        // 2. Verify --git-config disable disables defaults
        var fsCfg = CreateInitializedInMemoryProject();
        var gitCfg = new FakeGitCommandRunner(fsCfg, currentBranch: "main");
        var cliCfg = CubebuilderCli.CreateDefault(fsCfg, new StringWriter(), new StringWriter(), gitRunner: gitCfg, discoverExternalPlugins: false,
            versionedScaffoldRunner: (_, _) => 0);
        Assert.Equal(0, cliCfg.Run([
            "alpha", "update",
            "--output-branch", "custom-cfg",
            "--git-config", "disable",
            "--git-config", "rerere.enabled=true"
        ]));
        Assert.DoesNotContain(gitCfg.Invocations, cmd => cmd.Contains("merge.renameLimit", StringComparison.Ordinal));
        Assert.Contains(gitCfg.Invocations, cmd => cmd.Contains("-c rerere.enabled=true merge ", StringComparison.Ordinal));

        // 3. Verify GitHub compare URL & resolution checklist in conflict guidance and issue body
        Assert.Equal("acme/my-op", AlphaUpdateRunner.ParseGitHubRepoFromRemoteUrl("https://github.com/acme/my-op.git"));
        Assert.Equal("acme/my-op", AlphaUpdateRunner.ParseGitHubRepoFromRemoteUrl("git@github.com:acme/my-op.git"));
        var guidance = AlphaUpdateRunner.BuildConflictGuidance(
            "acme/my-op", "v0.1.0", "v0.2.0", "main", "tmp-merge-1", ["README.md"]);
        Assert.Contains("https://github.com/acme/my-op/compare/v0.1.0...v0.2.0", guidance, StringComparison.Ordinal);
        Assert.Contains("Resolution checklist:", guidance, StringComparison.Ordinal);
        var issueBody = AlphaUpdateRunner.BuildGitHubIssueBody(
            "acme/my-op", "v0.1.0", "v0.2.0", "main", "upgrade-out", ["README.md"], useGhModels: true);
        Assert.Contains("https://github.com/acme/my-op/compare/v0.1.0...v0.2.0", issueBody, StringComparison.Ordinal);
        Assert.Contains("https://github.com/acme/my-op/compare/main...upgrade-out?expand=1", issueBody, StringComparison.Ordinal);
        Assert.Contains("make manifests generate fmt lint", issueBody, StringComparison.Ordinal);

        // 4. Real git test: --show-commits, --merge-message, --conflict-message, --git-config merge.conflictStyle=diff3, and PostGenerateRunner
        var repoDir = CreateTempGitRepo();
        try
        {
            var fs = new OsFileSystem(repoDir);
            var git = ProcessGitCommandRunner.Instance;
            RunRealGit(git, repoDir, "remote", "add", "origin", "https://github.com/acme/demo-op.git");

            WriteVersionedScaffold(fs, "0.1.0");
            fs.WriteAllText("Api/V1/Sample.cs", "namespace Demo; public partial class Sample {}\n");
            fs.WriteAllText("config/crd/bases/generated.yaml", "# generated for v0.1.0\n");
            RunRealGit(git, repoDir, "add", "-A");
            RunRealGit(git, repoDir, "commit", "-m", "initial");

            var postGenRuns = 0;
            Func<string, IFileSystem, int> versionedRunner = (version, target) =>
            {
                WriteVersionedScaffold(target, version);
                return 0;
            };
            Func<IFileSystem, int> postGenRunner = target =>
            {
                postGenRuns++;
                var marker = target.FileExists("UPGRADE_NOTES.md") ? "v0.2.0" : "v0.1.0";
                target.WriteAllText("config/crd/bases/generated.yaml", $"# generated for {marker}\n");
                return 0;
            };

            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var cli = CubebuilderCli.CreateDefault(
                fs,
                stdout,
                stderr,
                gitRunner: git,
                discoverExternalPlugins: false,
                versionedScaffoldRunner: versionedRunner,
                postGenerateRunner: postGenRunner);

            var exitCode = cli.Run([
                "alpha", "update",
                "--from-version", "0.1.0",
                "--to-version", "0.2.0",
                "--from-branch", "main",
                "--output-branch", "full-history-upgrade",
                "--show-commits",
                "--merge-message", "chore: custom clean upgrade message"
            ]);

            Assert.True(exitCode == 0, $"alpha update --show-commits failed: {stderr}");
            Assert.True(postGenRuns >= 2, $"Expected PostGenerateRunner on ancestor and upgrade branches, got {postGenRuns}.");
            Assert.True(fs.FileExists("config/crd/bases/generated.yaml"));
            Assert.Contains("v0.2.0", fs.ReadAllText("config/crd/bases/generated.yaml"));

            var historyCount = int.Parse(RunRealGit(git, repoDir, "rev-list", "--count", "main..full-history-upgrade").Trim());
            Assert.True(historyCount > 1, $"Expected --show-commits to keep full history (>1 commits), got {historyCount}.");
            Assert.Equal("chore: custom clean upgrade message", RunRealGit(git, repoDir, "log", "-1", "--pretty=%s").Trim());

            // Test conflict with --conflict-message and --git-config merge.conflictStyle=diff3
            RunRealGit(git, repoDir, "checkout", "main");
            fs.WriteAllText("README.md", "# User conflict edit\n");
            RunRealGit(git, repoDir, "add", "README.md");
            RunRealGit(git, repoDir, "commit", "-m", "conflicting user edit");

            var stdout2 = new StringWriter();
            var stderr2 = new StringWriter();
            var cli2 = CubebuilderCli.CreateDefault(
                fs,
                stdout2,
                stderr2,
                gitRunner: git,
                discoverExternalPlugins: false,
                versionedScaffoldRunner: versionedRunner);

            var conflictExit = cli2.Run([
                "alpha", "update",
                "--from-version", "0.1.0",
                "--to-version", "0.2.0",
                "--from-branch", "main",
                "--output-branch", "conflict-diff3",
                "--force",
                "--conflict-message", "chore: custom conflict message",
                "--git-config", "merge.conflictStyle=diff3"
            ]);

            Assert.True(conflictExit == 0, $"alpha update conflict failed: {stderr2}");
            Assert.Equal("chore: custom conflict message", RunRealGit(git, repoDir, "log", "-1", "--pretty=%s").Trim());
            Assert.Contains("|||||||", fs.ReadAllText("README.md"), StringComparison.Ordinal);
            Assert.Contains("https://github.com/acme/demo-op/compare/0.1.0...0.2.0", stdout2.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDirectory(repoDir);
        }
    }

    private static string CreateTempGitRepo()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"cubebuilder-git-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var git = ProcessGitCommandRunner.Instance;
        RunRealGit(git, dir, "init", "-b", "main");
        RunRealGit(git, dir, "config", "user.name", "Cubebuilder Test");
        RunRealGit(git, dir, "config", "user.email", "test@cubebuilder.io");
        RunRealGit(git, dir, "config", "commit.gpgsign", "false");
        return dir;
    }

    private static string RunRealGit(IGitCommandRunner git, string workDir, params string[] args)
    {
        var res = git.Run(workDir, args);
        if (!res.Succeeded)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({res.ExitCode}): {res.StandardError}");
        }

        return res.StandardOutput;
    }

    private static void WriteVersionedScaffold(IFileSystem fs, string version, string? programBody = null)
    {
        fs.WriteAllText("PROJECT", $"""
            cliVersion: {version}
            domain: example.io
            layout:
            - csharp.cubebuilder.io/v1
            projectName: demo-operator
            version: "3"
            """);
        fs.WriteAllText("Program.cs", programBody ?? "// default scaffold Program.cs\nConsole.WriteLine(\"default\");\n");
        fs.WriteAllText("Dockerfile", "FROM mcr.microsoft.com/dotnet/runtime:11.0\n");
        fs.WriteAllText(".github/workflows/ci.yml", $"name: Default CI {version}\n");
        if (version == "0.2.0")
        {
            fs.WriteAllText("README.md", "# Demo Operator\nScaffold v0.2.0 docs\n");
            fs.WriteAllText("UPGRADE_NOTES.md", "Upgraded to 0.2.0\n");
        }
        else
        {
            fs.WriteAllText("README.md", "# Demo Operator\nScaffold v0.1.0 docs\n");
        }
    }

    private static void TryDeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    private sealed class DelegateInitSubcommand(Action<PluginFlagSet>? onBind = null, Action? onPostScaffold = null, Action<IFileSystem>? onScaffold = null)
        : IInitSubcommand
    {
        public void BindFlags(PluginFlagSet flags) => onBind?.Invoke(flags);
        public void Scaffold(IFileSystem fileSystem) => onScaffold?.Invoke(fileSystem);
        public void PostScaffold() => onPostScaffold?.Invoke();
    }

    private sealed class DelegateInitPlugin(string name, Action? onPostScaffold = null, Action<IFileSystem>? onScaffold = null) : IInitPlugin
    {
        public string Name => name;
        public PluginVersion Version => new(1);
        public IReadOnlyList<ProjectVersion> SupportedProjectVersions => [ProjectVersion.V3];
        public IInitSubcommand GetInitSubcommand() => new DelegateInitSubcommand(onPostScaffold: onPostScaffold, onScaffold: onScaffold);
    }

    private sealed class DeprecatedTestInitPlugin(string name, string warning) : IInitPlugin, IDeprecatedPlugin
    {
        public string Name => name;
        public PluginVersion Version => new(1);
        public IReadOnlyList<ProjectVersion> SupportedProjectVersions => [ProjectVersion.V3];
        public string DeprecationWarning => warning;
        public IInitSubcommand GetInitSubcommand() => new DelegateInitSubcommand();
    }

    private static InMemoryFileSystem CreateInitializedInMemoryProject()
    {
        var fs = new InMemoryFileSystem("/workspace");
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), new StringWriter(), discoverExternalPlugins: false);
        var code = cli.Run(["init", "--domain", "example.io", "--project-name", "demo-operator"]);
        Assert.Equal(0, code);
        return fs;
    }

    private sealed class FakeGitCommandRunner(
        IFileSystem fs,
        string currentBranch = "main",
        string statusPorcelainOutput = "",
        bool mergeConflict = false,
        string[]? conflictedFiles = null,
        int? mergeExitCode = null,
        string? remoteOriginUrl = null) : IGitCommandRunner
    {
        public List<string> Invocations { get; } = [];

        public CommandResult Run(string workingDirectory, params string[] args)
        {
            var joined = string.Join(' ', args);
            Invocations.Add(joined);

            // Strip leading `-c key=value` pairs for subcommand dispatch while preserving full Invocations.
            var idx = 0;
            while (idx + 1 < args.Length && args[idx] == "-c")
            {
                idx += 2;
            }

            var subArgs = idx > 0 ? args[idx..] : args;
            var subJoined = string.Join(' ', subArgs);

            if (subArgs is ["remote", "get-url", "origin"])
            {
                return remoteOriginUrl is not null
                    ? new CommandResult(0, remoteOriginUrl + "\n", string.Empty)
                    : new CommandResult(2, string.Empty, "fatal: No such remote 'origin'");
            }

            if (subArgs is ["rev-parse", "--verify", _]) return new CommandResult(0, currentBranch, "");
            if (subArgs.Length > 0 && subArgs[0] == "show-ref") return new CommandResult(1, "", "");
            if (subArgs.Length > 0 && subArgs[0] == "show") return new CommandResult(0, fs.ReadAllText("PROJECT"), "");
            if (subArgs is ["worktree", "add", "--detach", var temp, _])
            {
                fs.WriteAllText(Path.Combine(temp, "PROJECT"), fs.ReadAllText("PROJECT"));
            }
            if (subArgs is ["worktree", "remove", "--force", var dir]) fs.DeleteDirectory(dir, recursive: true);

            if (subJoined == "rev-parse --is-inside-work-tree")
            {
                return new CommandResult(0, "true\n", string.Empty);
            }

            if (subJoined == "status --porcelain")
            {
                return new CommandResult(0, statusPorcelainOutput, string.Empty);
            }

            if (subJoined == "rev-parse --abbrev-ref HEAD")
            {
                return new CommandResult(0, currentBranch + "\n", string.Empty);
            }

            if (subArgs.Length >= 2 && subArgs[0] == "merge" && subArgs[1] != "--abort")
            {
                if (mergeExitCode.HasValue)
                {
                    return new CommandResult(mergeExitCode.Value, string.Empty, "fatal: merge failed");
                }

                return mergeConflict
                    ? new CommandResult(1, "CONFLICT (content): Merge conflict\n", "Automatic merge failed")
                    : new CommandResult(0, "Merge made cleanly\n", string.Empty);
            }

            if (subJoined == "diff --name-only --diff-filter=U")
            {
                var files = conflictedFiles is { Length: > 0 }
                    ? string.Join('\n', conflictedFiles) + "\n"
                    : string.Empty;
                return new CommandResult(0, files, string.Empty);
            }

            return new CommandResult(0, string.Empty, string.Empty);
        }
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    public void ExternalScope_FirstImportWinsAcrossCommandsAndReplay(bool webhookFirst, bool namespaced, bool explicitTrue)
    {
        var fs = new InMemoryFileSystem("/workspace");
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);
        Assert.Equal(0, cli.Run(["init", "--project-name", "demo", "--domain", "example.org",
            namespaced ? "--namespaced" : "--namespaced=false"]));
        string[] gvk = ["--group", "remote", "--version", "v1", "--kind", "Tenant"];
        string[] api = ["create", "api", .. gvk, "--resource=false"];
        string[] webhook = ["create", "webhook", .. gvk, "--defaulting"];
        string[] scope = !namespaced ? ["--namespaced=false"] : explicitTrue ? ["--namespaced=true"] : [];
        Assert.True(cli.Run([.. (webhookFirst ? webhook : api), "--external-api-domain", "acme.io",
            "--external-api-path", "Acme.Api.V1", .. scope]) == 0, errors.ToString());
        Assert.True(cli.Run([.. (webhookFirst ? api : webhook), namespaced ? "--namespaced=false" : "--namespaced=true"]) == 0,
            errors.ToString());

        void Verify()
        {
            var store = new YamlConfigStore(fs);
            store.Load();
            var settings = CSharpProjectSettings.Read(store.Config!);
            Assert.Equal(namespaced, settings.ExternalResourceNamespaced["remote.acme.io/v1/Tenant"]);
            var registration = Assert.Single(fs.ReadAllText("Program.cs").Split('\n'),
                line => line.Contains("scheme.AddKnownType<global::Acme.Api.V1.Tenant>"));
            var expected = namespaced ? "ResourceScope.Namespaced" : "ResourceScope.Cluster";
            Assert.Contains(expected, registration);
            Assert.Contains(expected, fs.ReadAllText("Tests/Controllers/TenantReconcilerTests.cs"));
            Assert.Single(fs.ReadAllText("Serialization/OperatorJsonContext.cs").Split('\n'),
                line => line.Contains("RegisterTypeInfoResolver(OperatorJsonContext_Acme_Api_V1_Tenant.Default)"));
        }

        Verify();
        Assert.True(cli.Run(["alpha", "generate", "--output-dir", "."]) == 0, errors.ToString());
        Verify();
    }

    [Fact]
    public void ExternalImports_RetainPackageSchemeAndContextWithoutControllerOrWebhook()
    {
        var fs = CreateInitializedInMemoryProject();
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);
        Assert.True(cli.Run(["create", "api", "--group", "foo", "--version", "v1", "--kind", "Widget",
            "--resource=false", "--controller=false", "--external-api-path", "Acme.V1",
            "--external-api-domain", "acme.io", "--external-api-module", "Acme@1.0.0"]) == 0, errors.ToString());
        void Verify()
        {
            var project = Assert.Single(fs.EnumerateFiles(".", "*.csproj", SearchOption.TopDirectoryOnly));
            Assert.Contains("Include=\"Acme\" Version=\"1.0.0\"", fs.ReadAllText(project));
            Assert.Contains("scheme.AddKnownType<global::Acme.V1.Widget>", fs.ReadAllText("Program.cs"));
            Assert.Contains("typeof(global::Acme.V1.Widget)", fs.ReadAllText("Serialization/OperatorJsonContext.cs"));
            Assert.False(fs.FileExists("Controllers/WidgetReconciler.cs"));
        }
        Verify();
        Assert.True(cli.Run(["alpha", "generate", "--output-dir", "."]) == 0, errors.ToString());
        Verify();
    }

    [Fact]
    public void ExternalWebhooks_SameKindInTwoDomainsSurvivesReplay()
    {
        var fs = CreateInitializedInMemoryProject();
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);
        string[] domains = ["one", "two"];
        foreach (var domain in domains)
        {
            Assert.True(cli.Run(["create", "webhook", "--group", "foo", "--version", "v1", "--kind", "Widget",
                "--defaulting", "--programmatic-validation", "--external-api-path", $"Acme.{domain}.V1",
                "--external-api-domain", $"{domain}.io"]) == 0, errors.ToString());
        }
        void Verify()
        {
            var store = new YamlConfigStore(fs);
            store.Load();
            var program = fs.ReadAllText("Program.cs");
            Assert.Equal(2, program.Split("WidgetWebhook.SetupWebhookWithManager(mgr);").Length - 1);
            foreach (var domain in domains)
            {
                var resource = store.Config!.GetResource(new Gvk("foo", $"{domain}.io", "v1", "Widget"));
                Assert.True(resource.HasDefaultingWebhook() && resource.HasValidationWebhook());
                var path = CSharpNaming.GetWebhookDirectory(resource, false) + "/WidgetWebhook.cs";
                var source = fs.ReadAllText(path);
                Assert.Contains($"global::Acme.{domain}.V1.Widget", source);
                Assert.Contains($"mwidget-v1.foo.{domain}.io", source);
                Assert.Contains($"vwidget-v1.foo.{domain}.io", source);
                Assert.Contains($"scheme.AddKnownType<global::Acme.{domain}.V1.Widget>", program);
                Assert.Contains(CSharpNaming.GetWebhookUsingAlias(resource) + ".WidgetWebhook.", program);
                Assert.True(fs.FileExists(CSharpNaming.GetWebhookTestDirectory(resource, false) + "/WidgetWebhookTests.cs"));
            }
        }
        Verify();
        Assert.True(cli.Run(["alpha", "generate", "--output-dir", "."]) == 0, errors.ToString());
        Verify();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public void CreateCommands_RunMakeByDefaultAndHonorOptOut(bool? make)
    {
        string[] args = ["--group", "foo", "--version", "v1", "--kind", "Widget",
            .. make.HasValue ? new[] { make.Value ? "--make=true" : "--make=false" } : Array.Empty<string>()];
        string[] expected = make == false ? [] : ["generate"];
        AssertMakeCalls(
            (["create", "api", .. args], expected),
            (["create", "webhook", .. args, "--defaulting"], expected));
    }

    [Fact]
    public void ImportedApi_SkipsMakeButItsWebhookRunsGenerate()
    {
        string[] args = ["--group", "networking.k8s.io", "--version", "v1", "--kind", "Ingress"];
        AssertMakeCalls(
            (["create", "api", .. args, "--resource=false"], []),
            (["create", "webhook", .. args, "--defaulting"], ["generate"]));
    }

    [Fact]
    public void CreateApi_SecondKindWithoutStorageVersion_RunsOnlyGenerate()
    {
        string[] redis = ["--group", "cache", "--kind", "Redis"];
        string[] worker = ["--group", "cache", "--kind", "Worker"];
        AssertMakeCalls(
            (["create", "api", "--plugins=deploy-image/v1-alpha", .. redis, "--version", "v1alpha1",
                "--image=redis:7.2-alpine", "--run-as-user=1001"], ["generate", "manifests"]),
            (["create", "api", .. redis, "--version", "v1", "--resource", "--controller=false"], ["generate"]),
            (["create", "webhook", .. redis, "--version", "v1", "--conversion", "--spoke", "v1alpha1"], ["generate"]),
            (["create", "api", .. worker, "--version", "v1"], ["generate"]),
            (["create", "api", .. worker, "--version", "v1alpha1", "--controller=false"], ["generate"]));
    }

    [Theory]
    [InlineData(null, null, "generate", "manifests")]
    [InlineData(true, true, "generate", "manifests")]
    [InlineData(false, null, "manifests")]
    [InlineData(null, false, "generate")]
    [InlineData(false, false)]
    public void DeployImage_RunsGenerateThenManifestsIndependently(bool? make, bool? manifests, params string[] expected)
    {
        List<string> args = ["create", "api", "--plugins=deploy-image/v1-alpha", "--group", "cache",
            "--version", "v1alpha1", "--kind", "Redis", "--image=redis:7.2-alpine", "--run-as-user=1001"];
        if (make.HasValue) args.Add(make.Value ? "--make=true" : "--make=false");
        if (manifests.HasValue) args.Add(manifests.Value ? "--manifests=true" : "--manifests=false");
        AssertMakeCalls(([.. args], expected));
    }

    private static void AssertMakeCalls(params (string[] Command, string[] Expected)[] steps)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var fs = new OsFileSystem(dir.FullName);
            var errors = new StringWriter();
            var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);
            Assert.True(cli.Run(["init", "--project-name", "demo", "--domain", "example.io", "--fetch-deps=false"]) == 0, errors.ToString());
            // MAKECMDGOALS records all targets in each invocation, exposing combined commands.
            fs.WriteAllText("Makefile", ".PHONY: manifests generate\nmanifests generate:\n\t@echo $(MAKECMDGOALS) >> calls\n");
            var calls = Path.Combine(dir.FullName, "calls");
            foreach (var (command, expected) in steps)
            {
                File.Delete(calls);
                Assert.True(cli.Run(command) == 0, errors.ToString());
                Assert.Equal(expected, File.Exists(calls) ? File.ReadAllLines(calls) : []);
            }
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void AlphaGenerate_ReplaysExternalControllerAndWebhookWithSameGvkAcrossDomains()
    {
        var fs = CreateInitializedInMemoryProject();
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);
        string[] gvk = ["--group", "foo", "--version", "v1", "--kind", "Widget"];
        Assert.True(cli.Run(["create", "api", .. gvk, "--resource=false", "--external-api-domain", "acme.io",
            "--external-api-path", "Acme.Api.V1", "--external-api-module", "Acme.Api@1.0.0"]) == 0, errors.ToString());
        Assert.True(cli.Run(["create", "webhook", .. gvk, "--defaulting", "--external-api-domain", "other.io",
            "--external-api-path", "Other.Api.V1", "--external-api-module", "Other.Api@2.0.0", "--namespaced=false"]) == 0,
            errors.ToString());
        Assert.True(cli.Run(["alpha", "generate", "--output-dir", "."]) == 0, errors.ToString());
        var store = new YamlConfigStore(fs);
        store.Load();
        var config = store.Config!;
        Assert.Equal(2, config.ResourcesLength());
        var controller = config.GetResource(new Gvk("foo", "acme.io", "v1", "Widget"));
        var webhook = config.GetResource(new Gvk("foo", "other.io", "v1", "Widget"));
        Assert.True(controller.HasController());
        Assert.False(controller.HasDefaultingWebhook());
        Assert.False(webhook.HasController());
        Assert.True(webhook.HasDefaultingWebhook());
        Assert.Equal("Acme.Api@1.0.0", controller.Package);
        Assert.Equal("Other.Api@2.0.0", webhook.Package);
        Assert.Contains("global::Acme.Api.V1.Widget", fs.ReadAllText("Controllers/WidgetReconciler.cs"));
        Assert.Contains("global::Other.Api.V1.Widget", fs.ReadAllText(CSharpNaming.GetWebhookDirectory(webhook, false) + "/WidgetWebhook.cs"));
        var lines = fs.ReadAllText("Program.cs").Split('\n');
        Assert.Contains(lines, line => line.Contains("foo.acme.io") && line.Contains("ResourceScope.Namespaced"));
        Assert.Contains(lines, line => line.Contains("foo.other.io") && line.Contains("ResourceScope.Cluster"));
    }

    [Fact]
    public void AlphaGenerate_VersionedExternalTypesHaveSeparateSerializerGraphs()
    {
        var fs = CreateInitializedInMemoryProject();
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);
        foreach (var version in new[] { 1, 2 })
        {
            Assert.True(cli.Run(["create", "api", "--group", "remote", "--version", $"v{version}", "--kind", "Widget",
                "--resource=false", "--controller-name", $"widget-v{version}", "--external-api-domain", "acme.io",
                "--external-api-path", $"Acme.Api.V{version}"]) == 0, errors.ToString());
        }

        Assert.True(cli.Run(["alpha", "generate", "--output-dir", "."]) == 0, errors.ToString());
        var source = fs.ReadAllText("Serialization/OperatorJsonContext.cs");
        var graphs = source.Split("[JsonSourceGenerationOptions(");
        foreach (var version in new[] { 1, 2 })
        {
            var type = $"global::Acme.Api.V{version}.Widget";
            var context = $"OperatorJsonContext_Acme_Api_V{version}_Widget";
            var graph = Assert.Single(graphs, block => block.Contains($"class {context} : JsonSerializerContext"));
            Assert.Contains($"[JsonSerializable(typeof({type}))]", graph);
            Assert.Contains($"[JsonSerializable(typeof(KubeMachinery.Schema.CustomResourceList<{type}>))]", graph);
            Assert.DoesNotContain($"Acme.Api.V{3 - version}.Widget", graph);
            Assert.Contains($"RegisterTypeInfoResolver({context}.Default);", source);
        }
    }

    [Fact]
    public void ExplicitExternalPath_OverridesBuiltInIdentityOnCreateAndReplay()
    {
        var fs = CreateInitializedInMemoryProject();
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);
        string[] gvk = ["--group", "networking.k8s.io", "--kind", "IPAddress", "--version", "v1"];
        Assert.True(cli.Run(["create", "api", .. gvk, "--resource=false", "--external-api-path", "Acme.Api.V1",
            "--external-api-domain", "acme.io"]) == 0, errors.ToString());
        Assert.True(cli.Run(["create", "webhook", .. gvk, "--defaulting"]) == 0, errors.ToString());

        void Verify()
        {
            var store = new YamlConfigStore(fs);
            store.Load();
            var imported = Assert.Single(store.Config!.GetResources());
            Assert.True(imported.External);
            Assert.False(imported.Core);
            Assert.Equal("networking.acme.io", imported.Gvk.ResolveApiGroup());
            Assert.Contains("scheme.AddKnownType<global::Acme.Api.V1.IPAddress>", fs.ReadAllText("Program.cs"));
            Assert.DoesNotContain("k8s.Models.V1IPAddress", fs.ReadAllText("Serialization/OperatorJsonContext.cs"));
            foreach (var file in new[] { "Controllers/IPAddressReconciler.cs", CSharpNaming.GetWebhookDirectory(imported, false) + "/IPAddressWebhook.cs" })
                Assert.Contains("using IPAddress = global::Acme.Api.V1.IPAddress;", fs.ReadAllText(file));
        }

        Verify();
        Assert.True(cli.Run(["edit", "--namespaced"]) == 0, errors.ToString());
        Assert.True(cli.Run(["alpha", "generate", "--output-dir", "."]) == 0, errors.ToString());
        Verify();
    }

    [Theory]
    [InlineData("api-only")]
    [InlineData("local")]
    [InlineData("external")]
    [InlineData("built-in")]
    public void EditNamespaced_RejectsClusterResourcesBeforeChangingProject(string source)
    {
        var fs = CreateInitializedInMemoryProject();
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);
        string[] args = source switch
        {
            "api-only" => ["--group", "remote", "--kind", "Tenant", "--namespaced=false", "--controller=false"],
            "local" => ["--group", "remote", "--kind", "Tenant", "--namespaced=false"],
            "external" => ["--group", "remote", "--kind", "Tenant", "--namespaced=false", "--resource=false",
                "--external-api-path", "Acme.Api.V1", "--external-api-domain", "acme.io"],
            _ => ["--group", "networking.k8s.io", "--kind", "IPAddress", "--resource=false"]
        };
        Assert.True(cli.Run(["create", "api", "--version", "v1", .. args]) == 0, errors.ToString());
        var before = fs.EnumerateFiles(".", "*", SearchOption.AllDirectories).ToDictionary(path => path, fs.ReadAllText);
        Assert.NotEqual(0, cli.Run(["edit", "--namespaced", "--force", "--license", "none", "--multigroup"]));
        Assert.Contains("cluster-scoped", errors.ToString());
        Assert.Equal(before, fs.EnumerateFiles(".", "*", SearchOption.AllDirectories).ToDictionary(path => path, fs.ReadAllText));
    }

    [Fact]
    public void EditForce_PreservesLicenseNoneWhenCreatingNextApi()
    {
        var fs = new InMemoryFileSystem("/workspace");
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);
        Assert.Equal(0, cli.Run(["init", "--project-name", "demo", "--domain", "example.org", "--license", "none"]));
        Assert.True(cli.Run(["edit", "--namespaced", "--force"]) == 0, errors.ToString());
        Assert.True(cli.Run(["create", "api", "--group", "remote", "--version", "v1", "--kind", "Tenant"]) == 0, errors.ToString());
        Assert.False(fs.FileExists("hack/boilerplate.cs.txt"));
        Assert.DoesNotContain("headerFile=", fs.ReadAllText("Makefile"));
        Assert.DoesNotContain("Apache License", fs.ReadAllText("Controllers/TenantReconciler.cs"));
    }

    [Theory]
    [InlineData("--from-version", "v99.88.77")]
    [InlineData("--to-version", "99.88.77")]
    public void AlphaUpdate_UnavailableVersionFailsBeforeCreatingWorktree(string flag, string version)
    {
        var fs = CreateInitializedInMemoryProject();
        var git = new FakeGitCommandRunner(fs);
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, gitRunner: git, discoverExternalPlugins: false);
        Assert.NotEqual(0, cli.Run(["alpha", "update", flag, version]));
        Assert.Contains(flag, errors.ToString());
        Assert.Contains(version, errors.ToString());
        Assert.Contains("CUBEBUILDER_BINARY_DIR", errors.ToString());
        Assert.DoesNotContain(git.Invocations, cmd => cmd.StartsWith("worktree add", StringComparison.Ordinal));
    }

    [Fact]
    public void AlphaUpdate_RealGit_UsesIgnoredWorkspaceGeneratorToRefreshMergedRbac()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = CreateTempGitRepo();
        try
        {
            var fs = new OsFileSystem(dir);
            var git = ProcessGitCommandRunner.Instance;
            var errors = new StringWriter();
            var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);
            Assert.Equal(0, cli.Run(["init", "--project-name", "demo", "--domain", "example.org", "--fetch-deps=false"]));
            Assert.Equal(0, cli.Run(["create", "api", "--group", "cache", "--kind", "Widget", "--version", "v1", "--make=false"]));
            const string controller = "Controllers/WidgetReconciler.cs";
            fs.WriteAllText(controller, fs.ReadAllText(controller).Replace("public sealed class WidgetReconciler",
                "[KubebuilderRbac(Groups = [\"custom.io\"], Resources = [\"gadgets\"], Verbs = [\"get\"])]\npublic sealed class WidgetReconciler"));
            var generator = Path.Combine(AppContext.BaseDirectory, "controller-gen");
            fs.WriteAllText("bin/controller-gen", $"""
                #!/bin/sh
                pwd >> "$(dirname "$0")/runs"
                exec "{generator}" "$@"
                """);
            File.SetUnixFileMode(Path.Combine(dir, "bin/controller-gen"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
            RunRealGit(git, dir, "add", "-A");
            RunRealGit(git, dir, "commit", "-m", "initial");
            Assert.Empty(RunRealGit(git, dir, "ls-files", "bin"));
            Assert.True(cli.Run(["alpha", "update", "--output-branch", "generated"]) == 0, errors.ToString());
            Assert.DoesNotContain("generation failed", errors.ToString());
            var runs = fs.ReadAllText("bin/runs").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(6, runs.Length);
            Assert.All(runs, path => Assert.NotEqual(dir, path));
            Assert.Contains("gadgets", fs.ReadAllText("config/rbac/role.yaml"));
            Assert.Empty(RunRealGit(git, dir, "status", "--porcelain"));
        }
        finally { TryDeleteDirectory(dir); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AlphaGenerate_ImportedScopeAndJsonMetadataSurviveReplay(bool webhookFirst)
    {
        var fs = CreateInitializedInMemoryProject();
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);
        string[] gvk = ["--group", "remote", "--version", "v1", "--kind", "Tenant"];
        string[] external = ["--external-api-path", "Acme.@class.V1", "--external-api-domain", "acme.io", "--namespaced=false"];
        if (webhookFirst)
        {
            Assert.True(cli.Run(["create", "webhook", .. gvk, .. external, "--defaulting"]) == 0, errors.ToString());
        }
        else
        {
            Assert.True(cli.Run(["create", "api", .. gvk, .. external, "--resource=false"]) == 0, errors.ToString());
            Assert.True(cli.Run(["create", "webhook", .. gvk, "--defaulting"]) == 0, errors.ToString());
        }

        Assert.True(cli.Run(["create", "webhook", "--group", "networking.k8s.io", "--kind", "IPAddress",
            "--version", "v1", "--defaulting"]) == 0, errors.ToString());
        void Verify()
        {
            var program = fs.ReadAllText("Program.cs");
            var tenant = Assert.Single(program.Split('\n'), line =>
                line.Contains("scheme.AddKnownType<global::Acme.@class.V1.Tenant>", StringComparison.Ordinal));
            Assert.Contains("ResourceScope.Cluster", tenant);
            Assert.DoesNotContain("AddKnownType<k8s.Models.V1IPAddress>", program);
            Assert.Contains("IPAddressWebhook", program);
            Assert.Contains("k8s.Models.V1IPAddress", fs.ReadAllText("Webhooks/V1/IPAddressWebhook.cs"));

            var json = fs.ReadAllText("Serialization/OperatorJsonContext.cs");
            Assert.DoesNotContain("V1IPAddress", json);
            var context = json.Split('\n');
            Assert.Single(context, l => l == "[JsonSerializable(typeof(global::Acme.@class.V1.Tenant))]");
            Assert.Single(context, l => l == "[JsonSerializable(typeof(KubeMachinery.Schema.CustomResourceList<global::Acme.@class.V1.Tenant>))]");
            Assert.Contains("using Tenant = global::Acme.@class.V1.Tenant;", fs.ReadAllText("Webhooks/External_remote_acme_io/V1/TenantWebhook.cs"));
            Assert.False(fs.FileExists("config/crd/kustomization.yaml"));
        }

        Verify();
        Assert.True(cli.Run(["alpha", "generate", "--output-dir", "."]) == 0, errors.ToString());
        Verify();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EditForce_RewritesTemplatesAndRetainsResourceWiring(bool scope)
    {
        var fs = CreateInitializedInMemoryProject();
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);
        string[] gvk = ["--group", "cache", "--version", "v1", "--kind", "Widget"];
        Assert.True(cli.Run(["create", "api", .. gvk]) == 0, errors.ToString());
        Assert.True(cli.Run(["create", "webhook", .. gvk, "--defaulting"]) == 0, errors.ToString());
        const string manager = "config/manager/manager.yaml";
        const string defaults = "config/default/kustomization.yaml";
        const string header = "hack/boilerplate.cs.txt";
        foreach (var file in new[] { manager, defaults, header }) fs.WriteAllText(file, "# user edits");
        Assert.True(cli.Run(scope ? ["edit", "--namespaced", "--force"] : ["edit", "--force"]) == 0, errors.ToString());
        Assert.Contains("- /manager", fs.ReadAllText(manager));
        Assert.Equal(scope, fs.ReadAllText(manager).Contains("WATCH_NAMESPACE", StringComparison.Ordinal));
        Assert.Contains("\n- ../crd", fs.ReadAllText(defaults));
        Assert.Contains("\n- ../webhook", fs.ReadAllText(defaults));
        Assert.Equal("# user edits", fs.ReadAllText(header));
    }

    [Theory]
    [InlineData("--preserve-path")]
    [InlineData("--restore-path")]
    public void AlphaUpdate_RestoresExplicitPathsAfterManifestRegeneration(string flag)
    {
        var repo = CreateTempGitRepo();
        try
        {
            const string path = "config/rbac/role.yaml";
            const string custom = "# custom role\nkind: Role\n";
            var fs = new OsFileSystem(repo);
            var git = ProcessGitCommandRunner.Instance;
            WriteVersionedScaffold(fs, "0.1.0");
            fs.WriteAllText(path, custom);
            fs.WriteAllText("config/rbac/other.yaml", "# regenerated 1\n");
            RunRealGit(git, repo, "add", "-A");
            RunRealGit(git, repo, "commit", "-m", "customize role");
            var errors = new StringWriter();
            var runs = 0;
            var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, gitRunner: git,
                discoverExternalPlugins: false,
                versionedScaffoldRunner: (version, target) =>
                {
                    WriteVersionedScaffold(target, version);
                    return 0;
                },
                postGenerateRunner: target =>
                {
                    target.WriteAllText(path, $"# regenerated role {++runs}\n");
                    target.WriteAllText("config/rbac/other.yaml", $"# regenerated {runs}\n");
                    return 0;
                });

            Assert.True(cli.Run(["alpha", "update", "--from-version", "0.1.0", "--to-version", "0.2.0",
                "--from-branch", "main", "--output-branch", "upgrade", flag, path]) == 0, errors.ToString());
            Assert.True(runs >= 3);
            Assert.Equal(custom, fs.ReadAllText(path));
            Assert.Equal($"# regenerated {runs}\n", fs.ReadAllText("config/rbac/other.yaml"));
            Assert.Empty(RunRealGit(git, repo, "status", "--porcelain"));
        }
        finally
        {
            TryDeleteDirectory(repo);
        }
    }

    [Fact]
    public void AlphaGenerate_DefaultHelmManifestsPath_ReplaysCapturedBundleAndPreservesOrdinaryEditErrors()
    {
        var fs = new InMemoryFileSystem("/workspace");
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);

        Assert.True(cli.Run([
            "init", "--domain", "example.io", "--repo", "example.io/worker-operator",
            "--project-name", "worker-operator", "--namespaced"
        ]) == 0, errors.ToString());
        Assert.True(cli.Run([
            "create", "api", "--plugins=deploy-image/v1-alpha",
            "--group", "cache", "--version", "v1", "--kind", "Worker",
            "--image=registry.k8s.io/pause:3.10"
        ]) == 0, errors.ToString());

        // Ordinary Helm edit must fail when config/default references a missing CRD base (no fallback).
        var directErrors = new StringWriter();
        var directCli = CubebuilderCli.CreateDefault(fs, new StringWriter(), directErrors, discoverExternalPlugins: false);
        Assert.NotEqual(0, directCli.Run(["edit", "--plugins=helm/v2-alpha"]));
        Assert.Contains("config/crd/bases/cache.example.io_workers.yaml", directErrors.ToString(), StringComparison.Ordinal);

        // Once controller-gen has produced the CRD base, default-path Helm edit bundles dist/install.yaml.
        fs.WriteAllText("config/crd/bases/cache.example.io_workers.yaml", """
            apiVersion: apiextensions.k8s.io/v1
            kind: CustomResourceDefinition
            metadata:
              name: workers.cache.example.io
            spec:
              group: cache.example.io
              names:
                kind: Worker
                listKind: WorkerList
                plural: workers
                singular: worker
              scope: Namespaced
              versions:
              - name: v1
                served: true
                storage: true
                schema:
                  openAPIV3Schema:
                    type: object
            """);
        fs.WriteAllText("config/rbac/role.yaml", """
            apiVersion: rbac.authorization.k8s.io/v1
            kind: Role
            metadata:
              name: manager-role
              namespace: worker-operator-system
            rules:
            - apiGroups: ["cache.example.io"]
              resources: ["workers"]
              verbs: ["get", "list", "watch"]
            """);

        Assert.True(cli.Run(["edit", "--plugins=helm/v2-alpha"]) == 0, errors.ToString());
        Assert.True(fs.FileExists("dist/install.yaml"));
        Assert.True(fs.FileExists("dist/chart/Chart.yaml"));

        // Replay into a fresh output directory where controller-gen has not run: must reuse captured dist/install.yaml.
        Assert.True(cli.Run(["alpha", "generate", "--input-dir", ".", "--output-dir", "/regenerated"]) == 0, errors.ToString());
        Assert.True(fs.FileExists("/regenerated/dist/install.yaml"));
        Assert.True(fs.FileExists("/regenerated/dist/chart/Chart.yaml"));
        Assert.True(fs.FileExists("/regenerated/dist/chart/templates/crd/workers.cache.example.io.yaml"));
        Assert.DoesNotContain(
            fs.EnumerateFiles("/regenerated", "*", SearchOption.AllDirectories),
            p => p.Contains(".cubebuilder-helm-replay-", StringComparison.Ordinal));

        var regenStore = new YamlConfigStore(fs);
        regenStore.LoadFrom("/regenerated/PROJECT");
        var helmCfg = regenStore.Config!.DecodePluginConfig<HelmPluginConfig>(PluginKey.KeyFor(new HelmV2AlphaPlugin()));
        Assert.Equal(HelmV2AlphaPlugin.DefaultManifestsFile, helmCfg.ManifestsFile);
        Assert.Equal(HelmV2AlphaPlugin.DefaultOutputDir, helmCfg.OutputDir);
    }
}
