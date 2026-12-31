using Cubebuilder.Core.Config;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;
using Cubebuilder.Plugins.Common.Kustomize.V2;
using Cubebuilder.Plugins.CSharp.DeployImage.V1Alpha1;
using Cubebuilder.Plugins.CSharp.V1;
using KubeMachinery.FileSystem;
using KubeMachinery.Schema;
using Xunit;

namespace Cubebuilder.Plugins.Tests;

[Collection("Generated operator builds")]
public sealed class DeployImagePluginTests
{
    private static (InMemoryFileSystem Fs, ConfigV3 Config) InitProject(
        string projectName = "memcached-operator",
        string domain = "example.org",
        bool multiGroup = false)
    {
        var fs = new InMemoryFileSystem("/workspace");
        var config = new ConfigV3();
        config.SetPluginChain([PluginKey.KeyFor(new CSharpV1Plugin())]);

        var init = new CSharpV1Plugin().GetInitSubcommand();
        var flags = new PluginFlagSet();
        init.BindFlags(flags);
        flags.SetValue("domain", domain);
        flags.SetValue("project-name", projectName);
        flags.SetValue("multigroup", multiGroup);
        flags.SetValue("skip-dotnet-version-check", true);

        init.InjectConfig(config);
        init.PreScaffold(fs);
        init.Scaffold(fs);
        return (fs, config);
    }

    private static Resource RunDeployImage(
        IFileSystem fs,
        IConfig config,
        string group,
        string version,
        string kind,
        string image,
        string command = "",
        string port = "",
        string runAsUser = "",
        bool namespaced = true,
        bool force = false)
    {
        var plugin = new DeployImageV1Alpha1Plugin();
        var subcmd = plugin.GetCreateApiSubcommand();
        var flags = new PluginFlagSet();
        subcmd.BindFlags(flags);
        flags.SetValue("image", image);
        flags.SetValue("image-container-command", command);
        flags.SetValue("image-container-port", port);
        flags.SetValue("run-as-user", runAsUser);
        flags.SetValue("namespaced", namespaced);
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExistingSample_OnlyReplacedWithForce(bool force)
    {
        var (fs, config) = InitProject();
        const string path = "config/samples/cache_v1_redis.yaml";
        const string sample = "apiVersion: cache.example.org/v1\nkind: Redis\nspec: {size: 3}\n";
        fs.WriteAllText(path, sample);
        RunDeployImage(fs, config, "cache", "v1", "Redis", "redis:7", force: force);
        Assert.True(fs.FileExists("config/crd/kustomization.yaml"));
        if (force) Assert.Contains("size: 1", fs.ReadAllText(path));
        else Assert.Equal(sample, fs.ReadAllText(path));
    }

    [Fact]
    public void PluginMetadata_MatchesExpectedContract()
    {
        var plugin = new DeployImageV1Alpha1Plugin();

        Assert.Equal("deploy-image.csharp.cubebuilder.io", plugin.Name);
        Assert.Equal(new PluginVersion(1, Stage.Alpha), plugin.Version);
        Assert.Equal("deploy-image.csharp.cubebuilder.io/v1-alpha", PluginKey.KeyFor(plugin));
        Assert.Equal([ProjectVersion.V3], plugin.SupportedProjectVersions);
        Assert.False(string.IsNullOrWhiteSpace(plugin.Description));
    }

    [Fact]
    public void Scaffold_WithAllOptions_GeneratesDeploymentOperatorTestsAndPersistsPluginConfig()
    {
        var (fs, config) = InitProject();

        RunDeployImage(
            fs,
            config,
            group: "cache",
            version: "v1alpha1",
            kind: "Memcached",
            image: "memcached:1.6.15-alpine",
            command: "memcached,--memory-limit=64,-o,modern,-v",
            port: "11211",
            runAsUser: "1001");

        Assert.True(fs.FileExists("Api/V1alpha1/GroupVersionInfo.cs"));
        Assert.True(fs.FileExists("Api/V1alpha1/Memcached.cs"));
        Assert.True(fs.FileExists("Controllers/MemcachedReconciler.cs"));
        Assert.True(fs.FileExists("Tests/Controllers/MemcachedReconcilerTests.cs"));

        var api = fs.ReadAllText("Api/V1alpha1/Memcached.cs");
        Assert.Contains("*/\n\nusing ", api);
        Assert.Contains("public sealed partial class MemcachedSpec", api);
        Assert.Contains("public sealed partial class MemcachedStatus", api);
        Assert.Contains("[KubebuilderValidation(Minimum = 1, Maximum = 5)]", api);
        Assert.Contains("public int Size { get; set; } = 1;", api);
        Assert.Contains("public int ContainerPort { get; set; } = 11211;", api);
        Assert.Contains("public List<V1Condition> Conditions { get; set; } = [];", api);
        Assert.Contains("[KubebuilderSubresourceStatus]", api);

        var controller = fs.ReadAllText("Controllers/MemcachedReconciler.cs");
        Assert.Contains("*/\n\nusing ", controller);
        Assert.Contains("Resources = [\"deployments\"]", controller);
        Assert.Contains("Groups = [\"apps\"]", controller);
        Assert.Contains("Groups = [\"\"], Resources = [\"events\"]", controller);
        Assert.Contains("Groups = [\"\"], Resources = [\"pods\"]", controller);
        Assert.DoesNotContain("DefaultImage", controller);
        Assert.DoesNotContain("memcached:1.6.15-alpine", controller);
        Assert.Contains("_getEnvironmentVariable(ImageEnvVar)", controller);
        Assert.Contains("Command = [\"memcached\", \"--memory-limit=64\", \"-o\", \"modern\", \"-v\"]", controller);
        Assert.Contains("ContainerPort = resource.Spec.ContainerPort", controller);
        Assert.Contains("RunAsUser = 1001L", controller);
        Assert.Contains("ControllerUtil.SetControllerReference(resource, deployment, _scheme);", controller);
        Assert.Contains("StatusConditions.SetStatusCondition", controller);
        Assert.Contains("FinalizerHelper.AddFinalizer", controller);
        Assert.Contains("FinalizerHelper.RemoveFinalizer", controller);
        Assert.Contains(".Owns<V1Deployment>()", controller);
        Assert.Contains("string.IsNullOrEmpty(resource.Metadata?.NamespaceProperty)", controller);
        Assert.Contains("resource.Status ??= new global::MemcachedOperator.Api.V1alpha1.MemcachedStatus();", controller);
        Assert.True(
            controller.IndexOf("DeletionTimestamp is not null", StringComparison.Ordinal)
            < controller.IndexOf("resource.Status ??=", StringComparison.Ordinal),
            "DeletionTimestamp check should happen before initializing status conditions.");

        var test = fs.ReadAllText("Tests/Controllers/MemcachedReconcilerTests.cs");
        Assert.Contains("*/\n\nusing ", test);
        Assert.Contains("FakeClientBuilder", test);
        Assert.Contains("OwnerReferenceHelper.IsControlledBy", test);
        Assert.Contains("FinalizerHelper.ContainsFinalizer", test);
        Assert.Contains("StatusConditions.IsStatusConditionTrue", test);
        Assert.Contains("DeleteAsync", test);

        // Verify valid concrete sample YAML was scaffolded
        var sample = fs.ReadAllText("config/samples/cache_v1alpha1_memcached.yaml");
        Assert.Contains("size: 1", sample);
        Assert.Contains("containerPort: 11211", sample);
        Assert.DoesNotContain("# TODO(user): Add fields here", sample);

        var program = fs.ReadAllText("Program.cs");
        Assert.Contains("using CacheV1alpha1 = MemcachedOperator.Api.V1alpha1;", program);
        Assert.Contains("CacheV1alpha1.GroupVersionInfo.AddToScheme(scheme);", program);
        Assert.Contains("new MemcachedReconciler(", program);
        Assert.Contains("// +kubebuilder:scaffold:builder", program);

        // Verify PROJECT plugin config persistence & YAML round-trip
        Assert.True(config.HasPluginConfig(DeployImageV1Alpha1Plugin.CanonicalPluginKey));
        var yaml = config.SerializeYaml();
        Assert.Contains("deploy-image.csharp.cubebuilder.io/v1-alpha", yaml);

        var reloaded = new ConfigV3();
        reloaded.DeserializeYaml(yaml);
        var pluginCfg = reloaded.DecodePluginConfig<DeployImagePluginConfig>(DeployImageV1Alpha1Plugin.CanonicalPluginKey);
        var entry = Assert.Single(pluginCfg.Resources);
        Assert.Equal("cache", entry.Group);
        Assert.Equal("example.org", entry.Domain);
        Assert.Equal("v1alpha1", entry.Version);
        Assert.Equal("Memcached", entry.Kind);
        Assert.Equal("memcached:1.6.15-alpine", entry.Options.Image);
        Assert.Equal("memcached,--memory-limit=64,-o,modern,-v", entry.Options.ContainerCommand);
        Assert.Equal("11211", entry.Options.ContainerPort);
        Assert.Equal("1001", entry.Options.RunAsUser);
    }

    [Theory]
    [InlineData(false, "ops", "Monitor", "V1")]
    [InlineData(true, "cache", "Cache", "Cache.V1")]
    public void Scaffold_AliasesKindInsideControllerAndTestNamespaces(
        bool multiGroup, string group, string kind, string apiSuffix)
    {
        var (fs, config) = InitProject(projectName: "demo", multiGroup: multiGroup);
        RunDeployImage(fs, config, group, "v1", kind, "redis:7");

        var directory = multiGroup ? "Controllers/Cache" : "Controllers";
        var controller = fs.ReadAllText($"{directory}/{kind}Reconciler.cs");
        var tests = fs.ReadAllText($"Tests/{directory}/{kind}ReconcilerTests.cs");
        var api = $"global::Demo.Api.{apiSuffix}";
        foreach (var source in new[] { controller, tests })
        {
            var ns = source.IndexOf("namespace Demo.", StringComparison.Ordinal);
            Assert.True(ns >= 0);
            Assert.Contains($"using {kind} = {api}.{kind};", source[ns..]);
        }

        Assert.Contains($"resource.Status ??= new {api}.{kind}Status();", controller);
        Assert.Contains($"{api}.GroupVersionInfo.AddToScheme(scheme);", tests);
        Assert.Contains($"Spec = new {api}.{kind}Spec", tests);
    }

    [Fact]
    public void Scaffold_MinimalImageOnly_OmitsOptionalContainerBlocks()
    {
        var (fs, config) = InitProject(projectName: "busybox-op", multiGroup: true);

        RunDeployImage(
            fs,
            config,
            group: "workloads",
            version: "v1",
            kind: "Worker",
            image: "busybox:1.36");

        Assert.True(fs.FileExists("Api/Workloads/V1/Worker.cs"));
        Assert.True(fs.FileExists("Controllers/Workloads/WorkerReconciler.cs"));
        Assert.True(fs.FileExists("Tests/Controllers/Workloads/WorkerReconcilerTests.cs"));

        var api = fs.ReadAllText("Api/Workloads/V1/Worker.cs");
        Assert.DoesNotContain("ContainerPort", api);

        var controller = fs.ReadAllText("Controllers/Workloads/WorkerReconciler.cs");
        Assert.Contains("WORKLOADS_WORKER_IMAGE", controller);
        Assert.DoesNotContain("Command = [", controller);
        Assert.DoesNotContain("new V1ContainerPort", controller);
        Assert.DoesNotContain("RunAsUser =", controller);

        var test = fs.ReadAllText("Tests/Controllers/Workloads/WorkerReconcilerTests.cs");
        Assert.DoesNotContain("ContainerPort", test);

        var sample = fs.ReadAllText("config/samples/workloads_v1_worker.yaml");
        Assert.Contains("size: 1", sample);
        Assert.DoesNotContain("containerPort:", sample);
        Assert.DoesNotContain("# TODO(user): Add fields here", sample);
    }

    [Fact]
    public void Scaffold_DuplicateResourceRejectedWithoutForceAndAllowedWithForce()
    {
        var (fs, config) = InitProject();

        RunDeployImage(fs, config, group: "cache", version: "v1alpha1", kind: "Memcached", image: "memcached:1.6.15-alpine");

        Assert.Throws<InvalidOperationException>(() =>
            RunDeployImage(fs, config, group: "cache", version: "v1alpha1", kind: "Memcached", image: "memcached:1.6.20-alpine"));

        RunDeployImage(fs, config, group: "cache", version: "v1alpha1", kind: "Memcached", image: "memcached:1.6.20-alpine", force: true);

        var controller = fs.ReadAllText("Controllers/MemcachedReconciler.cs");
        Assert.DoesNotContain("memcached:1.6.20-alpine", controller);

        var pluginCfg = config.DecodePluginConfig<DeployImagePluginConfig>(DeployImageV1Alpha1Plugin.CanonicalPluginKey);
        var entry = Assert.Single(pluginCfg.Resources);
        Assert.Equal("memcached:1.6.20-alpine", entry.Options.Image);
    }

    [Fact]
    public void Validation_RejectsInvalidImagePortAndRunAsUser()
    {
        var (fs, config) = InitProject();

        Assert.Throws<InvalidOperationException>(() =>
            RunDeployImage(fs, config, group: "cache", version: "v1alpha1", kind: "Memcached", image: ""));

        Assert.Throws<ArgumentException>(() =>
            RunDeployImage(fs, config, group: "cache", version: "v1alpha1", kind: "Memcached", image: " memcached:1.6 "));

        Assert.Throws<ArgumentException>(() =>
            RunDeployImage(fs, config, group: "cache", version: "v1alpha1", kind: "Memcached", image: "memcached:-invalid"));

        Assert.Throws<ArgumentException>(() =>
            RunDeployImage(fs, config, group: "cache", version: "v1alpha1", kind: "Memcached", image: "memcached@sha256:short"));

        Assert.Throws<ArgumentException>(() =>
            RunDeployImage(fs, config, group: "cache", version: "v1alpha1", kind: "Memcached", image: "memcached:1.6", port: "70000"));

        Assert.Throws<ArgumentException>(() =>
            RunDeployImage(fs, config, group: "cache", version: "v1alpha1", kind: "Memcached", image: "memcached:1.6", runAsUser: "-1"));
    }

    [Fact]
    public void Scaffold_ScaffoldsKustomizeManifestsAndInjectsImageEnvIntoManagerDeployment()
    {
        var (fs, config) = InitProject(projectName: "memcached-operator", domain: "example.org");

        // Also initialize Kustomize manifests
        var kustomizeInit = new KustomizeV2Plugin().GetInitSubcommand();
        var kFlags = new PluginFlagSet();
        kustomizeInit.BindFlags(kFlags);
        kFlags.SetValue("domain", "example.org");
        kFlags.SetValue("project-name", "memcached-operator");
        kustomizeInit.InjectConfig(config);
        kustomizeInit.PreScaffold(fs);
        kustomizeInit.Scaffold(fs);

        RunDeployImage(
            fs,
            config,
            group: "cache",
            version: "v1alpha1",
            kind: "Memcached",
            image: "memcached:1.6.15-alpine",
            port: "11211");

        // Kustomize CRD/samples/RBAC scaffolded with concrete deploy-image spec values
        Assert.True(fs.FileExists("config/crd/kustomization.yaml"));
        Assert.True(fs.FileExists("config/samples/cache_v1alpha1_memcached.yaml"));
        Assert.True(fs.FileExists("config/rbac/memcached_admin_role.yaml"));
        Assert.Contains("- bases/cache.example.org_memcacheds.yaml", fs.ReadAllText("config/crd/kustomization.yaml"));
        Assert.Contains("\n- ../crd\n", fs.ReadAllText("config/default/kustomization.yaml"));
        var sampleYaml = fs.ReadAllText("config/samples/cache_v1alpha1_memcached.yaml");
        Assert.Contains("size: 1", sampleYaml);
        Assert.Contains("containerPort: 11211", sampleYaml);
        Assert.DoesNotContain("# TODO(user): Add fields here", sampleYaml);
        var sampleObj = UnstructuredObject.FromYamlDocuments(sampleYaml);
        Assert.Single(sampleObj);
        Assert.Equal(1, sampleObj[0].GetNestedInt64("spec", "size"));
        Assert.Equal(11211, sampleObj[0].GetNestedInt64("spec", "containerPort"));

        // MEMCACHED_IMAGE env injected into manager.yaml and parses as valid YAML
        var managerYaml = fs.ReadAllText("config/manager/manager.yaml");
        Assert.Contains("name: MEMCACHED_IMAGE", managerYaml);
        Assert.Contains("value: \"memcached:1.6.15-alpine\"", managerYaml);
        var docs = UnstructuredObject.FromYamlDocuments(managerYaml);
        Assert.Equal(2, docs.Count);
        var deployment = docs.Single(doc => doc.Kind == "Deployment");
        var manager = deployment.GetNestedArray("spec", "template", "spec", "containers")!
            .Single(c => c!["name"]!.ToString() == "manager");
        var image = manager!["env"]!.AsArray().Single(env => env!["name"]!.ToString() == "MEMCACHED_IMAGE");
        Assert.Equal("memcached:1.6.15-alpine", image!["value"]!.ToString());
    }

    [Fact]
    public void Scaffold_ExistingCSharpV1Resource_BlockedWithoutForce()
    {
        var (fs, config) = InitProject();

        // First scaffold via standard csharp/v1
        var csharpApi = new CSharpV1Plugin().GetCreateApiSubcommand();
        var flags = new PluginFlagSet();
        csharpApi.BindFlags(flags);
        flags.SetValue("resource", true);
        flags.SetValue("controller", true);
        var resource = new Resource { Gvk = new Gvk("cache", config.Domain, "v1alpha1", "Memcached") };
        csharpApi.InjectConfig(config);
        csharpApi.InjectResource(resource);
        csharpApi.PreScaffold(fs);
        csharpApi.Scaffold(fs);

        var originalApi = fs.ReadAllText("Api/V1alpha1/Memcached.cs");

        // Running deploy-image on the same GVK without --force must reject and NOT overwrite files
        Assert.Throws<InvalidOperationException>(() =>
            RunDeployImage(fs, config, group: "cache", version: "v1alpha1", kind: "Memcached", image: "memcached:1.6.15-alpine"));
        Assert.Equal(originalApi, fs.ReadAllText("Api/V1alpha1/Memcached.cs"));

        // With --force, deploy-image overwrites cleanly
        RunDeployImage(fs, config, group: "cache", version: "v1alpha1", kind: "Memcached", image: "memcached:1.6.15-alpine", force: true);
        Assert.Contains("public int Size", fs.ReadAllText("Api/V1alpha1/Memcached.cs"));
    }

    [Theory]
    [InlineData(":latest")]
    [InlineData("repo/:v1")]
    [InlineData("registry//repo:tag")]
    [InlineData("image with space")]
    [InlineData("@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void InvalidRepositoryAndRootUid_AreRejectedBeforeConfigMutation(string image)
    {
        var (fs, config) = InitProject();
        Assert.Throws<ArgumentException>(() => RunDeployImage(fs, config, "cache", "v1", "Redis", image));
        Assert.Throws<ArgumentException>(() => RunDeployImage(fs, config, "cache", "v1", "Redis", "redis", runAsUser: "0"));
        Assert.Equal(0, config.ResourcesLength());
    }

    [Fact]
    public void Controller_ProtectsUnrelatedWorkloadsAndReconcilesOwnedFieldsWithoutCacheRereads()
    {
        var (fs, config) = InitProject(multiGroup: true);
        const string kind = "LongContainerName";
        RunDeployImage(fs, config, "my-cache", "v1", kind, "localhost:5000/demo:v1", port: "8000");
        var source = fs.ReadAllText("Controllers/MyCache/LongContainerNameReconciler.cs");
        Assert.Contains("MY_CACHE_LONGCONTAINERNAME_IMAGE", source);
        Assert.Contains("Name = \"longcontainerna\"", source);
        Assert.Contains("if (!OwnerReferenceHelper.IsControlledBy(found, resource))", source);
        Assert.Contains("Reason = \"DeploymentCollision\"", source);
        Assert.True(source.IndexOf("throw new InvalidOperationException(message)", StringComparison.Ordinal) <
                    source.IndexOf("ApplyWorkload(found, workload)", StringComparison.Ordinal));
        Assert.Contains("DeploymentNotObserved", source);
        Assert.Contains("NewReplicaSetAvailable", source);
        Assert.Contains("progress?.Status", source);
        Assert.Contains("public const string TypeProgressing = \"Progressing\";", source);
        Assert.Contains("Reason = \"ImageNotFound\"", source);
        Assert.Contains("EventType.Warning, \"ImageNotFound\"", source);
        Assert.Contains("SelectorLabelsFor(", source);
        Assert.Contains("FormatInstanceLabel(", source);
        // Initial fetch + single re-fetch after empty status conditions initialization
        Assert.Equal(3, source.Split("_client.GetAsync<LongContainerName>").Length);
        foreach (var field in new[] { "Image", "Command", "Ports", "SecurityContext" })
            Assert.Contains($"current.{field} = container.{field}", source);
        var tests = fs.ReadAllText("Tests/Controllers/MyCache/LongContainerNameReconcilerTests.cs");
        Assert.Contains("Assert.False(StatusConditions.IsStatusConditionTrue", tests);
        Assert.Contains("AvailableReplicas = 4", tests);
    }

    [Fact]
    public async Task ScaffoldedProject_CompilesCleanlyAndGeneratedControllerTestsPass()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cubebuilder-deploy-image-compile-{Guid.NewGuid():N}");
        try
        {
            var fs = new OsFileSystem(tempDir, confineToBasePath: true);
            var config = new ConfigV3();
            config.SetPluginChain([PluginKey.KeyFor(new CSharpV1Plugin())]);

            var init = new CSharpV1Plugin().GetInitSubcommand();
            var initFlags = new PluginFlagSet();
            init.BindFlags(initFlags);
            initFlags.SetValue("domain", "example.org");
            initFlags.SetValue("project-name", "memcached-operator");
            initFlags.SetValue("skip-dotnet-version-check", true);
            init.InjectConfig(config);
            init.PreScaffold(fs);
            init.Scaffold(fs);

            var kustInit = new KustomizeV2Plugin().GetInitSubcommand();
            var kFlags = new PluginFlagSet();
            kustInit.BindFlags(kFlags);
            kFlags.SetValue("domain", "example.org");
            kFlags.SetValue("project-name", "memcached-operator");
            kustInit.InjectConfig(config);
            kustInit.PreScaffold(fs);
            kustInit.Scaffold(fs);

            RunDeployImage(
                fs,
                config,
                group: "cache",
                version: "v1alpha1",
                kind: "Memcached",
                image: "memcached:1.6.15-alpine",
                command: "memcached,--memory-limit=64,-o,modern,-v",
                port: "11211",
                runAsUser: "1001");

            GeneratedOperator.UseLocalProjects(fs, "MemcachedOperator.csproj");

            // Simulate 'controller-gen object' source-generated AOT JSON context registration for the scaffolded CRD.
            fs.WriteAllText("Api/V1alpha1/zz_generated.jsoncontext.cs", """
                using System.Runtime.CompilerServices;
                using System.Text.Json.Serialization;
                using KubeMachinery.Schema;
                using KubeMachinery.Serialization;

                namespace MemcachedOperator.Api.V1alpha1;

                [JsonSourceGenerationOptions(
                    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
                    PropertyNameCaseInsensitive = true,
                    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
                [JsonSerializable(typeof(Memcached))]
                [JsonSerializable(typeof(CustomResourceList<Memcached>))]
                internal partial class MemcachedJsonContext : JsonSerializerContext;

                internal static class MemcachedJsonRegistration
                {
                    [ModuleInitializer]
                    internal static void Register() =>
                        KubeJsonSerializer.RegisterTypeInfoResolver(MemcachedJsonContext.Default);
                }
                """);

            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "dotnet",
                WorkingDirectory = tempDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            psi.ArgumentList.Add("test");
            psi.ArgumentList.Add("Tests/MemcachedOperator.Tests.csproj");
            psi.ArgumentList.Add("-m:4");
            psi.ArgumentList.Add("-nr:false");
            psi.ArgumentList.Add("-warnaserror");
            psi.ArgumentList.Add("--verbosity");
            psi.ArgumentList.Add("normal");

            using var proc = System.Diagnostics.Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to start dotnet test process.");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;

            Assert.True(
                proc.ExitCode == 0,
                $"Scaffolded deploy-image project failed to build/test (exit {proc.ExitCode}).\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
            Assert.Contains("ReconcileAsync_ReflectsDeploymentProgress", stdout);
            Assert.Contains("ReconcileAsync_CreatesDeployment_Scales_SetsConditions_AndFinalizes", stdout);
            Assert.Contains("ReconcileAsync_MissingImage_SetsDegradedAndRecordsWarningWithoutCreatingDeployment", stdout);
            Assert.Contains("BuildDeployment_UsesMinimalImmutableSelectorAndTruncatesLongLabelsTo63Chars", stdout);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
