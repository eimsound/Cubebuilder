using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Cubebuilder.Cli;
using KubeMachinery.FileSystem;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;

namespace Cubebuilder.Tests;

/// <summary>
/// Shared fixture that packs <c>KubeMachinery</c> and <c>ControllerRuntime</c> once per test host
/// into an isolated temporary NuGet feed for full-stack operator E2E tests.
/// </summary>
internal sealed class LocalNuGetFeedFixture : IDisposable
{
    private static Lazy<LocalNuGetFeedFixture> _shared = new(Create);

    private static LocalNuGetFeedFixture Create()
    {
        var fixture = new LocalNuGetFeedFixture();
        try
        {
            fixture.PackFeed();
        }
        catch
        {
            fixture.Dispose();
            throw;
        }

        return fixture;
    }

    internal static void DisposeShared()
    {
        var feed = Interlocked.Exchange(ref _shared, new Lazy<LocalNuGetFeedFixture>(Create));
        if (feed.IsValueCreated) feed.Value.Dispose();
    }

    /// <summary>Shared feed built once per test-host process so independent E2E classes run concurrently.</summary>
    public static LocalNuGetFeedFixture Shared => _shared.Value;

    private static readonly int FeedPackNodes = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

    public string RepoRoot { get; }
    public string TempRoot { get; }
    public string LocalFeedDir { get; }
    public string TempPackagesDir { get; }

    private LocalNuGetFeedFixture()
    {
        RepoRoot = FindRepoRoot();
        TempRoot = Path.Combine(Path.GetTempPath(), $"cubebuilder-e2e-{Guid.NewGuid():N}");
        LocalFeedDir = Path.Combine(TempRoot, "local-nuget");
        TempPackagesDir = Path.Combine(TempRoot, "nuget-packages");
    }

    private void PackFeed()
    {
        Directory.CreateDirectory(LocalFeedDir);
        Directory.CreateDirectory(TempPackagesDir);

        foreach (var project in new[] { "KubeMachinery", "ControllerRuntime", "ControllerTools.Cli" })
        {
            var projectDir = Path.Combine(RepoRoot, project);
            var csproj = Path.Combine(projectDir, $"{project}.csproj");
            // Isolate both bin and obj so an earlier Release build cannot supply stale DLLs.
            EndToEndOperatorTests.RunProcessOrThrow(
                "dotnet",
                ["pack", csproj, "-c", "Release", "--artifacts-path", Path.Combine(TempRoot, "pack"),
                 $"-p:Version={CubebuilderVersion.Current.CliVersion}",
                 "-o", LocalFeedDir, $"-m:{FeedPackNodes}", "-nr:false", "--disable-build-servers", "-warnaserror"],
                RepoRoot,
                timeoutSeconds: 120);
        }

        PackExternalApiPackage();

        // Only the packed .nupkg files in LocalFeedDir are needed once packing succeeds.
        EndToEndOperatorTests.TryDeleteDirectory(Path.Combine(TempRoot, "pack"));
        EndToEndOperatorTests.TryDeleteDirectory(Path.Combine(TempRoot, "pack-external"));
        EndToEndOperatorTests.TryDeleteDirectory(Path.Combine(TempRoot, "external-api-src"));
    }

    private void PackExternalApiPackage()
    {
        var extDir = Path.Combine(TempRoot, "external-api-src");
        Directory.CreateDirectory(extDir);
        WriteNuGetConfig(extDir);

        File.WriteAllText(Path.Combine(extDir, "Acme.ExternalApi.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <IsAotCompatible>true</IsAotCompatible>
                <PackageId>Acme.ExternalApi</PackageId>
                <Version>1.0.0-test</Version>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Cubebuilder.KubeMachinery" Version="{CubebuilderVersion.Current.CliVersion}" />
                <PackageReference Include="KubernetesClient" Version="21.0.41" />
              </ItemGroup>
            </Project>
            """, Encoding.UTF8);

        File.WriteAllText(Path.Combine(extDir, "AcmeWidget.cs"), """
            using System.Text.Json.Serialization;
            using k8s.Models;
            using KubeMachinery.Schema;

            namespace Acme.Platform.V1;

            public sealed class WidgetSpec
            {
                [JsonPropertyName("message")]
                public string? Message { get; set; }
            }

            public sealed class WidgetStatus
            {
                [JsonPropertyName("conditions")]
                public List<V1Condition> Conditions { get; set; } = [];
            }

            public sealed class Widget : CustomResource<WidgetSpec, WidgetStatus>
            {
                public Widget()
                {
                    ApiVersion = "platform.acme.io/v1";
                    Kind = "Widget";
                }
            }
            """, Encoding.UTF8);

        File.WriteAllText(Path.Combine(extDir, "PartnerWidget.cs"), """
            using System.Text.Json.Serialization;
            using k8s.Models;
            using KubeMachinery.Schema;

            namespace Partner.Platform.V1;

            public sealed class WidgetSpec
            {
                [JsonPropertyName("tier")]
                public string? Tier { get; set; }
            }

            public sealed class WidgetStatus
            {
                [JsonPropertyName("conditions")]
                public List<V1Condition> Conditions { get; set; } = [];
            }

            public sealed class Widget : CustomResource<WidgetSpec, WidgetStatus>
            {
                public Widget()
                {
                    ApiVersion = "platform.partner.io/v1";
                    Kind = "Widget";
                }
            }
            """, Encoding.UTF8);

        EndToEndOperatorTests.RunProcessOrThrow(
            "dotnet",
            ["pack", Path.Combine(extDir, "Acme.ExternalApi.csproj"), "-c", "Release",
             "--artifacts-path", Path.Combine(TempRoot, "pack-external"),
             "-o", LocalFeedDir, $"-m:{FeedPackNodes}", "-nr:false", "--disable-build-servers", "-warnaserror"],
            extDir,
            timeoutSeconds: 120,
            environment: CreateBuildEnvironment());
    }

    public void WriteNuGetConfig(string operatorDir)
    {
        var userNugetCache = ResolveUserNuGetCache();
        // The solution restore may not have downloaded the host's Native AOT packs.
        // Always resolve the workspace packages from this run, even if the cache has the same version.
        var nugetConfig = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <config>
                <add key="globalPackagesFolder" value="{EscapeXml(TempPackagesDir)}" />
              </config>
              <packageSources>
                <clear />
                <add key="local-cubebuilder" value="{EscapeXml(LocalFeedDir)}" />
                <add key="local-nuget-cache" value="{EscapeXml(userNugetCache)}" />
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
              </packageSources>
              <packageSourceMapping>
                <packageSource key="local-cubebuilder">
                  <package pattern="Cubebuilder.*" />
                  <package pattern="Acme.ExternalApi" />
                </packageSource>
                <packageSource key="local-nuget-cache"><package pattern="*" /></packageSource>
                <packageSource key="nuget.org"><package pattern="*" /></packageSource>
              </packageSourceMapping>
            </configuration>
            """;
        File.WriteAllText(Path.Combine(operatorDir, "nuget.config"), nugetConfig, Encoding.UTF8);
    }

    public Dictionary<string, string?> CreateBuildEnvironment() => new()
    {
        ["NUGET_PACKAGES"] = TempPackagesDir,
        ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
        ["DOTNET_CLI_UI_LANGUAGE"] = "en",
        ["VSLANG"] = "1033",
        ["LANG"] = "C.UTF-8",
        ["LC_ALL"] = "C.UTF-8",
        ["UseSharedCompilation"] = "false",
        ["MSBUILDDISABLENODEREUSE"] = "1"
    };

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(TempRoot))
            {
                Directory.Delete(TempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of temp directory.
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Cubebuilder.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing Cubebuilder.slnx.");
    }

    private static string ResolveUserNuGetCache()
    {
        var env = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env))
        {
            return env;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".nuget", "packages");
    }

    private static string EscapeXml(string value) =>
        value.Replace("&", "&amp;", StringComparison.Ordinal)
             .Replace("\"", "&quot;", StringComparison.Ordinal)
             .Replace("<", "&lt;", StringComparison.Ordinal)
             .Replace(">", "&gt;", StringComparison.Ordinal);
}

/// <summary>
/// FR7 Full-Stack End-to-End Integration Tests:
/// Scaffolds real C# Kubernetes operators on disk using <see cref="CubebuilderCli"/>,
/// runs <c>controller-gen</c> via <c>make generate</c> and <c>make manifests</c> to generate CRDs, RBAC, Webhooks, and DeepCopy code,
/// validates parsed Kubernetes manifests via <see cref="UnstructuredObject"/>,
/// builds and tests against locally packed <c>KubeMachinery</c> and <c>ControllerRuntime</c>
/// packages, then publishes and runs each Native AOT manager.
/// </summary>
public sealed partial class EndToEndOperatorTests(ITestOutputHelper output)
{
    [GeneratedRegex(@"\bIL[23]\d{3}\b")]
    private static partial Regex AotDiagnosticRegex();

    private static readonly int BuildNodes = Math.Clamp(Environment.ProcessorCount / 4, 1, 2);
    // Bound the entire scenario: make, restore, generated builds and tests also spawn processes.
    // On small runners (including CI with DOTNET_PROCESSOR_COUNT=2) run one at a time.
    private static readonly int ScenarioCount =
        Environment.ProcessorCount >= 8 && GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >= 12L * 1024 * 1024 * 1024 ? 2 : 1;
    private static readonly SemaphoreSlim ScenarioGate = new(ScenarioCount, ScenarioCount);

    internal static async Task RunScenarioAsync(Func<Task> scenario)
    {
        await ScenarioGate.WaitAsync();
        try
        {
            await scenario();
        }
        finally
        {
            ScenarioGate.Release();
        }
    }

    private LocalNuGetFeedFixture _feed => LocalNuGetFeedFixture.Shared;

    [Fact]
    public Task FullStackOperator_Init_Api_Webhook_ControllerGen_Build_And_Test() =>
        RunScenarioAsync(RunFullStackOperatorTestAsync);

    private async Task RunFullStackOperatorTestAsync()
    {
        var operatorDir = Path.Combine(_feed.TempRoot, $"demo-operator-{Guid.NewGuid():N}");
        Directory.CreateDirectory(operatorDir);
        try
        {
            await RunFullStackOperatorAsync(operatorDir);
        }
        finally
        {
            TryDeleteDirectory(operatorDir);
        }
    }

    private async Task RunFullStackOperatorAsync(string operatorDir)
    {
        _feed.WriteNuGetConfig(operatorDir);

        // 1. Run REAL CubebuilderCli: init -> create api -> create webhook
        var fs = new OsFileSystem(operatorDir);
        var cliStdout = new StringWriter();
        var cliStderr = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, cliStdout, cliStderr, discoverExternalPlugins: false);

        var initCode = cli.Run([
            "init",
            "--domain", "example.io",
            "--repo", "example.io/demo-operator",
            "--project-name", "demo-operator"
        ]);
        Assert.True(initCode == 0, $"init failed ({initCode}): {cliStderr}");

        var apiCode = cli.Run([
            "create", "api",
            "--group", "cache",
            "--version", "v1alpha1",
            "--kind", "Memcached",
            "--resource",
            "--controller"
        ]);
        Assert.True(apiCode == 0, $"create api failed ({apiCode}): {cliStderr}");

        AssertGeneratedContext(operatorDir, "V1alpha1", "Memcached");
        Assert.False(fs.FileExists("config/crd/bases/cache.example.io_memcacheds.yaml"));

        var webhookCode = cli.Run([
            "create", "webhook",
            "--group", "cache",
            "--version", "v1alpha1",
            "--kind", "Memcached",
            "--defaulting",
            "--programmatic-validation"
        ]);
        Assert.True(webhookCode == 0, $"create webhook failed ({webhookCode}): {cliStderr}");

        // 2. Verify Makefile output paths for RBAC and webhooks.
        var makefilePath = Path.Combine(operatorDir, "Makefile");
        Assert.True(File.Exists(makefilePath), $"Expected Makefile at {makefilePath}");
        var makefile = File.ReadAllText(makefilePath);
        Assert.Contains("output:rbac:artifacts:config=config/rbac", makefile, StringComparison.Ordinal);
        Assert.Contains("output:webhook:artifacts:config=config/webhook", makefile, StringComparison.Ordinal);

        // 3. Generate manifests once the API and admission webhooks are ready.
        MakeManifests(operatorDir);

        // 4. Parse generated CRD YAML via UnstructuredObject.FromYaml and assert full structure
        var crdPath = Path.Combine(operatorDir, "config", "crd", "bases", "cache.example.io_memcacheds.yaml");
        Assert.True(File.Exists(crdPath), $"Expected CRD file at {crdPath}");
        var crd = UnstructuredObject.FromYaml(File.ReadAllText(crdPath));

        Assert.Equal("apiextensions.k8s.io/v1", crd.GetNestedString("apiVersion"));
        Assert.Equal("CustomResourceDefinition", crd.GetNestedString("kind"));
        Assert.Equal("memcacheds.cache.example.io", crd.GetNestedString("metadata", "name"));
        Assert.Equal("cache.example.io", crd.GetNestedString("spec", "group"));
        Assert.Equal("Namespaced", crd.GetNestedString("spec", "scope"));
        Assert.Equal("memcacheds", crd.GetNestedString("spec", "names", "plural"));
        Assert.Equal("Memcached", crd.GetNestedString("spec", "names", "kind"));

        var crdVersions = crd.GetNestedArray("spec", "versions");
        Assert.NotNull(crdVersions);
        Assert.Single(crdVersions!);
        var v0 = Assert.IsType<JsonObject>(crdVersions[0]);
        Assert.Equal("v1alpha1", v0["name"]?.GetValue<string>());
        Assert.True(v0["storage"]?.GetValue<bool>());
        Assert.True(v0["served"]?.GetValue<bool>());

        var openApiProps = v0["schema"]?["openAPIV3Schema"]?["properties"] as JsonObject;
        Assert.NotNull(openApiProps);
        Assert.Equal("object", openApiProps!["spec"]?["type"]?.GetValue<string>());
        Assert.Equal("object", openApiProps["status"]?["type"]?.GetValue<string>());
        var specProps = openApiProps["spec"]?["properties"] as JsonObject;
        Assert.NotNull(specProps);
        Assert.NotEmpty(specProps!);

        var statusSubresource = v0["subresources"]?["status"] as JsonObject;
        Assert.NotNull(statusSubresource);

        // 5. Parse generated RBAC YAML via UnstructuredObject.FromYamlDocuments and assert rules
        var rbacPath = Path.Combine(operatorDir, "config", "rbac", "role.yaml");
        Assert.True(File.Exists(rbacPath), $"Expected RBAC file at {rbacPath}");
        var rbacDocs = UnstructuredObject.FromYamlDocuments(File.ReadAllText(rbacPath));
        var clusterRole = Assert.Single(rbacDocs, d => d.GetNestedString("kind") == "ClusterRole");
        Assert.Equal("manager-role", clusterRole.GetNestedString("metadata", "name"));
        var rules = clusterRole.GetNestedArray("rules");
        Assert.NotNull(rules);
        Assert.NotEmpty(rules!);

        var hasMemcachedRule = rules!.OfType<JsonObject>().Any(rule =>
        {
            var apiGroups = (rule["apiGroups"] as JsonArray)?.Select(n => n?.GetValue<string>()).ToList() ?? [];
            var resources = (rule["resources"] as JsonArray)?.Select(n => n?.GetValue<string>()).ToList() ?? [];
            var verbs = (rule["verbs"] as JsonArray)?.Select(n => n?.GetValue<string>()).ToList() ?? [];
            return apiGroups.Contains("cache.example.io")
                   && resources.Contains("memcacheds")
                   && verbs.Contains("get")
                   && verbs.Contains("list")
                   && verbs.Contains("watch");
        });
        Assert.True(hasMemcachedRule, "Expected ClusterRole rules to grant access to cache.example.io/memcacheds.");

        // 6. Parse generated Webhook YAML via UnstructuredObject.FromYamlDocuments and assert structured webhook fields
        var webhookManifestPath = Path.Combine(operatorDir, "config", "webhook", "manifests.yaml");
        Assert.True(File.Exists(webhookManifestPath), $"Expected webhook manifests at {webhookManifestPath}");
        var webhookDocs = UnstructuredObject.FromYamlDocuments(File.ReadAllText(webhookManifestPath));

        var mutatingDoc = Assert.Single(webhookDocs, d => d.GetNestedString("kind") == "MutatingWebhookConfiguration");
        var mutatingWebhooks = mutatingDoc.GetNestedArray("webhooks");
        Assert.NotNull(mutatingWebhooks);
        var mutatingEntry = Assert.IsType<JsonObject>(Assert.Single(mutatingWebhooks!));
        AssertWebhookIdentity(
            mutatingEntry,
            expectedName: "mmemcached-v1alpha1.cache.example.io",
            expectedPath: "/mutate-cache-example-io-v1alpha1-memcached",
            expectedGroup: "cache.example.io",
            expectedVersion: "v1alpha1",
            expectedResource: "memcacheds");

        var validatingDoc = Assert.Single(webhookDocs, d => d.GetNestedString("kind") == "ValidatingWebhookConfiguration");
        var validatingWebhooks = validatingDoc.GetNestedArray("webhooks");
        Assert.NotNull(validatingWebhooks);
        var validatingEntry = Assert.IsType<JsonObject>(Assert.Single(validatingWebhooks!));
        AssertWebhookIdentity(
            validatingEntry,
            expectedName: "vmemcached-v1alpha1.cache.example.io",
            expectedPath: "/validate-cache-example-io-v1alpha1-memcached",
            expectedGroup: "cache.example.io",
            expectedVersion: "v1alpha1",
            expectedResource: "memcacheds");

        AssertGeneratedContext(operatorDir, "V1alpha1", "Memcached");
        await BuildTestAndPublishOperator(operatorDir, "DemoOperator", ["Memcached"], enableMetrics: true,
            watches: ["cache.example.io/v1alpha1/memcacheds"],
            verifyWebhook: VerifyAdmissionAsync,
            expectedTestSuffixes:
            [
                ".Webhooks.V1alpha1.MemcachedWebhookTests.DefaultAsync_AppliesDefaults",
                ".Webhooks.V1alpha1.MemcachedWebhookTests.ValidateCreateAsync_ValidObject_AllowsCreation",
                ".Webhooks.V1alpha1.MemcachedWebhookTests.ValidateUpdateAsync_ValidObject_AllowsUpdate",
                ".Webhooks.V1alpha1.MemcachedWebhookTests.ValidateDeleteAsync_ValidObject_AllowsDeletion"
            ]);
    }

    internal async Task RunMultiGroupOperatorTestAsync()
    {
        var sourceDir = Path.Combine(_feed.TempRoot, $"multi-operator-{Guid.NewGuid():N}");
        var replayDir = sourceDir + "-replay";
        try
        {
            await RunMultiGroupOperatorAsync(sourceDir, replayDir);
        }
        finally
        {
            TryDeleteDirectory(sourceDir);
            TryDeleteDirectory(replayDir);
        }
    }

    private async Task RunMultiGroupOperatorAsync(string sourceDir, string operatorDir)
    {
        Directory.CreateDirectory(sourceDir);
        _feed.WriteNuGetConfig(sourceDir);

        var fs = new OsFileSystem(sourceDir);
        var cliStdout = new StringWriter();
        var cliStderr = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, cliStdout, cliStderr, discoverExternalPlugins: false);

        // 1. init + edit --multigroup
        Assert.True(
            cli.Run(["init", "--domain", "example.io", "--repo", "example.io/multi-operator", "--project-name", "multi-operator"]) == 0,
            $"init failed: {cliStderr}");
        Assert.True(
            cli.Run(["edit", "--multigroup"]) == 0,
            $"edit --multigroup failed: {cliStderr}");

        // 2. Scaffold Hub (v1) and Spoke (v1beta1) in group 'cache', plus a second group 'batch'
        Assert.True(
            cli.Run(["create", "api", "--group", "cache", "--version", "v1", "--kind", "Memcached", "--resource", "--controller"]) == 0,
            $"create api v1 failed: {cliStderr}");
        Assert.True(
            cli.Run(["create", "api", "--group", "cache", "--version", "v1beta1", "--kind", "Memcached", "--resource", "--controller=false"]) == 0,
            $"create api v1beta1 failed: {cliStderr}");
        Assert.True(
            cli.Run(["create", "api", "--group", "batch", "--version", "v1", "--kind", "CronJob", "--resource", "--controller"]) == 0,
            $"create api batch/CronJob failed: {cliStderr}");

        // The group namespace Cache must not shadow the local Cache kind in any C# template.
        Assert.True(cli.Run(["create", "api", "--group", "cache", "--version", "v1", "--kind", "Cache", "--ssa"]) == 0,
            $"create api Cache failed: {cliStderr}");
        Assert.True(cli.Run(["create", "webhook", "--group", "cache", "--version", "v1", "--kind", "Cache",
            "--defaulting", "--programmatic-validation"]) == 0, $"create webhook Cache failed: {cliStderr}");

        // 3. Scaffold conversion webhook (Hub=v1, Spoke=v1beta1) and fill in user Spec/Status conversion logic
        Assert.True(
            cli.Run([
                "create", "webhook",
                "--group", "cache",
                "--version", "v1",
                "--kind", "Memcached",
                "--conversion",
                "--spoke", "v1beta1"
            ]) == 0,
            $"create conversion webhook failed: {cliStderr}");

        // Exercise the default generated source, then compile and run the replay with user edits.
        MakeManifests(sourceDir);
        AssertCacheOptIn(fs);
        BuildOperatorSolution(sourceDir, "MultiOperator", _feed.CreateBuildEnvironment());

        Directory.CreateDirectory(operatorDir);
        _feed.WriteNuGetConfig(operatorDir);
        Assert.True(cli.Run(["alpha", "generate", "--output-dir", operatorDir]) == 0, $"replay failed: {cliStderr}");
        var replay = new OsFileSystem(operatorDir);
        AssertCacheOptIn(replay);
        ExtendCacheSpec(replay);

        var spokeConversionPath = Path.Combine(operatorDir, "Api", "Cache", "V1beta1", "MemcachedConversion.cs");
        var spokeConversionCode = File.ReadAllText(spokeConversionPath)
            .Replace(
                "// TODO(user): Implement conversion logic from v1beta1 to v1",
                "hub.Spec = new() { Foo = Spec?.Foo };\n        hub.Status = Status is null ? null : new() { Conditions = Status.Conditions.Select(c => KubeDeepCopyHelper.DeepCopy(c)).ToList() };",
                StringComparison.Ordinal)
            .Replace(
                "// TODO(user): Implement conversion logic from v1 to v1beta1",
                "Spec = new() { Foo = hub.Spec?.Foo };\n        Status = hub.Status is null ? null : new() { Conditions = hub.Status.Conditions.Select(c => KubeDeepCopyHelper.DeepCopy(c)).ToList() };",
                StringComparison.Ordinal);
        File.WriteAllText(spokeConversionPath, spokeConversionCode);

        // 4. Regenerate the edited API and compare schemapatch against a fresh CRD.
        RunProcessOrThrow("make", ["generate", "manifests"], operatorDir, 120, _feed.CreateBuildEnvironment());
        VerifyCacheGeneration(fs, replay);
        AddCacheApplyProbe(replay);

        // 5. Verify multi-version CRD has EXACTLY 1 storage: true on the Hub version (v1)
        var memcachedCrdPath = Path.Combine(operatorDir, "config", "crd", "bases", "cache.example.io_memcacheds.yaml");
        Assert.True(File.Exists(memcachedCrdPath), $"Expected Memcached CRD at {memcachedCrdPath}");
        var memcachedCrd = UnstructuredObject.FromYaml(File.ReadAllText(memcachedCrdPath));
        Assert.Equal("apiextensions.k8s.io/v1", memcachedCrd.GetNestedString("apiVersion"));
        Assert.Equal("cache.example.io", memcachedCrd.GetNestedString("spec", "group"));

        var versions = memcachedCrd.GetNestedArray("spec", "versions");
        Assert.NotNull(versions);
        Assert.Equal(2, versions!.Count);

        var versionObjects = versions.OfType<JsonObject>().ToList();
        var storageVersions = versionObjects.Where(v => v["storage"]?.GetValue<bool>() == true).ToList();
        var hubVersion = Assert.Single(storageVersions);
        Assert.Equal("v1", hubVersion["name"]?.GetValue<string>());

        var spokeVersion = Assert.Single(versionObjects, v => v["name"]?.GetValue<string>() == "v1beta1");
        Assert.False(spokeVersion["storage"]?.GetValue<bool>() ?? true);

        // Verify second group CRD was also generated cleanly
        var cronJobCrdPath = Path.Combine(operatorDir, "config", "crd", "bases", "batch.example.io_cronjobs.yaml");
        Assert.True(File.Exists(cronJobCrdPath), $"Expected CronJob CRD at {cronJobCrdPath}");
        var cronJobCrd = UnstructuredObject.FromYaml(File.ReadAllText(cronJobCrdPath));
        Assert.Equal("batch.example.io", cronJobCrd.GetNestedString("spec", "group"));

        AssertGeneratedContext(operatorDir, "Cache/V1", "Memcached");
        AssertGeneratedContext(operatorDir, "Cache/V1beta1", "Memcached");
        AssertGeneratedContext(operatorDir, "Batch/V1", "CronJob");
        var requests = new ConcurrentQueue<ApplyRequest>();
        await BuildTestAndPublishOperator(operatorDir, "MultiOperator", ["Memcached", "CronJob", "Cache"], enableMetrics: false,
            configureApi: app => MapCacheApply(app, requests),
            watches: ["cache.example.io/v1/memcacheds", "batch.example.io/v1/cronjobs", "cache.example.io/v1/caches"],
            verifyWebhook: VerifyConversionAsync,
            expectedTestSuffixes:
            [
                ".Api.Cache.V1beta1.MemcachedConversionTests.ConvertToAndFromHub_PreservesMetadataWithoutSharingState",
                ".Api.Cache.V1beta1.MemcachedConversionTests.ConversionWebhookHandler_RoundTripsConversionReviews",
                ".Webhooks.Cache.V1.CacheWebhookTests.DefaultAsync_AppliesDefaults",
                ".Webhooks.Cache.V1.CacheWebhookTests.ValidateCreateAsync_ValidObject_AllowsCreation",
                ".Webhooks.Cache.V1.CacheWebhookTests.ValidateUpdateAsync_ValidObject_AllowsUpdate",
                ".Webhooks.Cache.V1.CacheWebhookTests.ValidateDeleteAsync_ValidObject_AllowsDeletion",
                ".CacheApplyTests.AppliesSpecAndStatus",
                ".CacheApplyTests.ExtractsAndReappliesOwnedFields",
                ".CacheApplyTests.ExtractsDeploymentAndScale",
                ".CacheApplyTests.ExtractsGeneratedIngress"
            ]);
        AssertCacheRequests(requests);
    }

    internal async Task RunDeployImageRedisTestAsync()
    {
        var operatorDir = Directory.CreateDirectory(Path.Combine(_feed.TempRoot, "redis-operator")).FullName;
        try
        {
            await RunDeployImageRedisAsync(operatorDir);
        }
        finally
        {
            TryDeleteDirectory(operatorDir);
        }
    }

    private async Task RunDeployImageRedisAsync(string operatorDir)
    {
        _feed.WriteNuGetConfig(operatorDir);
        var fs = new OsFileSystem(operatorDir);
        var stderr = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, TextWriter.Null, stderr, discoverExternalPlugins: false);
        Assert.True(cli.Run(["init", "--domain", "example.io", "--repo", "example.io/redis-operator",
            "--project-name", "redis-operator"]) == 0, stderr.ToString());
        Assert.True(cli.Run(["create", "api", "--plugins", "deploy-image/v1-alpha", "--group", "cache",
            "--version", "v1alpha1", "--kind", "Redis", "--image=redis:7.2-alpine", "--run-as-user=1001"]) == 0,
            stderr.ToString());

        // DeployImage create api runs genuine controller-gen via 'make generate' then 'make manifests'.
        const string path = "config/crd/bases/cache.example.io_redises.yaml";
        Assert.True(fs.FileExists(path));
        var crd = UnstructuredObject.FromYaml(fs.ReadAllText(path));
        Assert.Equal("redises", crd.GetNestedString("spec", "names", "plural"));
        Assert.Equal("redis", crd.GetNestedString("spec", "names", "singular"));
        AssertGeneratedContext(operatorDir, "V1alpha1", "Redis");

        await BuildTestAndPublishOperator(operatorDir, "RedisOperator", ["Redis"],
            watches: ["cache.example.io/v1alpha1/redises", "apps/v1/deployments"], enableMetrics: true);
        Assert.Empty(Directory.EnumerateFiles(operatorDir, "tls.*", SearchOption.AllDirectories));

        // Adding a v1 Hub + conversion spoke on top of deploy-image/v1-alpha (which has Size/ContainerPort, NOT Foo!)
        // must compile and pass generated conversion unit tests out of the box without manual edits.
        Assert.True(cli.Run(["create", "api", "--group", "cache", "--version", "v1", "--kind", "Redis",
            "--resource", "--controller=false"]) == 0, stderr.ToString());
        Assert.True(cli.Run(["create", "webhook", "--group", "cache", "--version", "v1", "--kind", "Redis",
            "--conversion", "--spoke", "v1alpha1"]) == 0, stderr.ToString());
        AssertGeneratedContext(operatorDir, "V1", "Redis");
        MakeManifests(operatorDir);
        var versions = UnstructuredObject.FromYaml(fs.ReadAllText(path)).GetNestedArray("spec", "versions");
        Assert.NotNull(versions);
        Assert.Equal(2, versions.Count);
        var hub = Assert.Single(versions.OfType<JsonObject>(), v => v["storage"]?.GetValue<bool>() == true);
        Assert.Equal("v1", hub["name"]?.GetValue<string>());

        const string conversionTest = "RedisOperator.Tests.Api.V1alpha1.RedisConversionTests.ConvertToAndFromHub_PreservesMetadataWithoutSharingState";
        var resultsDir = Path.Combine(operatorDir, "TestResults", Guid.NewGuid().ToString("N"));
        RunProcessOrThrow(
            "dotnet",
            ["test", Path.Combine(operatorDir, "Tests", "RedisOperator.Tests.csproj"), $"-m:{BuildNodes}", "-nr:false",
             "--disable-build-servers", "-warnaserror", "--filter", $"FullyQualifiedName={conversionTest}",
             "--logger", "trx;LogFileName=conversion.trx", "--results-directory", resultsDir],
            operatorDir,
            timeoutSeconds: 120,
            environment: _feed.CreateBuildEnvironment());
        var results = XDocument.Load(Path.Combine(resultsDir, "conversion.trx"));
        var test = Assert.Single(results.Descendants(results.Root!.Name.Namespace + "UnitTestResult"));
        Assert.Equal(conversionTest, (string?)test.Attribute("testName"));
        Assert.Equal("Passed", (string?)test.Attribute("outcome"));

        // Worker shares both API directories with Redis but has no storage version yet.
        Assert.True(cli.Run(["create", "api", "--group", "cache", "--version", "v1", "--kind", "Worker"]) == 0,
            stderr.ToString());
        Assert.True(cli.Run(["create", "api", "--group", "cache", "--version", "v1alpha1", "--kind", "Worker",
            "--controller=false"]) == 0, stderr.ToString());
        AssertGeneratedContext(operatorDir, "V1", "Worker");
        AssertGeneratedContext(operatorDir, "V1alpha1", "Worker");
        Assert.False(fs.FileExists("config/crd/bases/cache.example.io_workers.yaml"));
    }

    internal async Task RunNamespaceScopedOperatorTestAsync()
    {
        var operatorDir = Directory.CreateDirectory(
            Path.Combine(_feed.TempRoot, $"scoped-operator-{Guid.NewGuid():N}")).FullName;
        try
        {
            await RunNamespaceScopedOperatorAsync(operatorDir);
        }
        finally
        {
            TryDeleteDirectory(operatorDir);
        }
    }

    private async Task RunNamespaceScopedOperatorAsync(string operatorDir)
    {
        _feed.WriteNuGetConfig(operatorDir);

        var fs = new OsFileSystem(operatorDir);
        var cliStdout = new StringWriter();
        var cliStderr = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, cliStdout, cliStderr, discoverExternalPlugins: false);

        // 1. Namespace-scoped project init
        Assert.True(cli.Run([
            "init",
            "--domain", "example.io",
            "--repo", "example.io/scoped-operator",
            "--project-name", "scoped-operator",
            "--namespaced"
        ]) == 0, $"init failed: {cliStderr}");

        // 2. Built-in Kubernetes core/v1 ConfigMap controller + defaulting/validating webhooks
        Assert.True(cli.Run([
            "create", "api",
            "--group", "core",
            "--version", "v1",
            "--kind", "ConfigMap",
            "--resource=false",
            "--controller"
        ]) == 0, $"create api core/ConfigMap failed: {cliStderr}");
        Assert.True(cli.Run([
            "create", "webhook",
            "--group", "core",
            "--version", "v1",
            "--kind", "ConfigMap",
            "--defaulting",
            "--programmatic-validation"
        ]) == 0, $"create webhook core/ConfigMap failed: {cliStderr}");

        // 3. External API #1 (platform.acme.io/v1/Widget) via local NuGet package: controller + webhooks
        Assert.True(cli.Run([
            "create", "api",
            "--group", "platform",
            "--version", "v1",
            "--kind", "Widget",
            "--resource=false",
            "--controller",
            "--external-api-path", "Acme.Platform.V1",
            "--external-api-domain", "acme.io",
            "--external-api-module", "Acme.ExternalApi@1.0.0-test"
        ]) == 0, $"create api external acme Widget failed: {cliStderr}");
        Assert.True(cli.Run([
            "create", "webhook",
            "--group", "platform",
            "--version", "v1",
            "--kind", "Widget",
            "--defaulting",
            "--programmatic-validation",
            "--external-api-domain", "acme.io"
        ]) == 0, $"create webhook external acme Widget failed: {cliStderr}");

        // 4. External API #2 (platform.partner.io/v1/Widget) sharing group/version/kind in a second domain: webhooks
        Assert.True(cli.Run([
            "create", "webhook",
            "--group", "platform",
            "--version", "v1",
            "--kind", "Widget",
            "--defaulting",
            "--programmatic-validation",
            "--external-api-path", "Partner.Platform.V1",
            "--external-api-domain", "partner.io",
            "--external-api-module", "Acme.ExternalApi@1.0.0-test"
        ]) == 0, $"create webhook external partner Widget failed: {cliStderr}");

        // 5. Generate manifests for all three imports and verify the scaffolded wiring.
        MakeManifests(operatorDir);
        var csprojText = File.ReadAllText(Path.Combine(operatorDir, "ScopedOperator.csproj"));
        Assert.Contains("""<PackageReference Include="Acme.ExternalApi" Version="1.0.0-test" />""", csprojText, StringComparison.Ordinal);

        var jsonContext = File.ReadAllText(Path.Combine(operatorDir, "Serialization", "OperatorJsonContext.cs"));
        Assert.DoesNotContain("V1ConfigMap", jsonContext, StringComparison.Ordinal);
        Assert.Contains("OperatorJsonContext_Acme_Platform_V1_Widget", jsonContext, StringComparison.Ordinal);
        Assert.Contains("OperatorJsonContext_Partner_Platform_V1_Widget", jsonContext, StringComparison.Ordinal);

        var managerYaml = File.ReadAllText(Path.Combine(operatorDir, "config", "manager", "manager.yaml"));
        Assert.Contains("WATCH_NAMESPACE", managerYaml, StringComparison.Ordinal);

        // No local CRDs should be generated for built-in/external-only imports.
        var crdBasesDir = Path.Combine(operatorDir, "config", "crd", "bases");
        Assert.True(!Directory.Exists(crdBasesDir) || !Directory.EnumerateFiles(crdBasesDir, "*.yaml").Any(),
            "Did not expect local CRD manifests when only built-in and external APIs are imported.");

        // Namespace-scoped RBAC must emit a Role in scoped-operator-system (not ClusterRole) covering both resources.
        var rbacPath = Path.Combine(operatorDir, "config", "rbac", "role.yaml");
        Assert.True(File.Exists(rbacPath), $"Expected RBAC manifest at {rbacPath}");
        var rbacDocs = UnstructuredObject.FromYamlDocuments(File.ReadAllText(rbacPath));
        Assert.DoesNotContain(rbacDocs, d => d.GetNestedString("kind") == "ClusterRole");
        var role = Assert.Single(rbacDocs, d => d.GetNestedString("kind") == "Role");
        Assert.Equal("manager-role", role.GetNestedString("metadata", "name"));
        Assert.Equal("scoped-operator-system", role.GetNestedString("metadata", "namespace"));
        var rules = role.GetNestedArray("rules");
        Assert.NotNull(rules);
        Assert.True(HasRbacRule(rules!, "", "configmaps"), "Expected Role rule for core ConfigMaps.");
        Assert.True(HasRbacRule(rules!, "platform.acme.io", "widgets"), "Expected Role rule for platform.acme.io Widgets.");

        // Webhook manifests must preserve all 6 distinct webhook identities (built-in + 2 external domains).
        var webhookManifestPath = Path.Combine(operatorDir, "config", "webhook", "manifests.yaml");
        Assert.True(File.Exists(webhookManifestPath), $"Expected webhook manifests at {webhookManifestPath}");
        var webhookDocs = UnstructuredObject.FromYamlDocuments(File.ReadAllText(webhookManifestPath));

        var mutatingDoc = Assert.Single(webhookDocs, d => d.GetNestedString("kind") == "MutatingWebhookConfiguration");
        var mutatingEntries = mutatingDoc.GetNestedArray("webhooks")!.OfType<JsonObject>().ToArray();
        Assert.Equal(3, mutatingEntries.Length);
        AssertWebhookIdentity(
            Assert.Single(mutatingEntries, e => e["name"]?.GetValue<string>() == "mconfigmap-v1.core"),
            "mconfigmap-v1.core", "/mutate--v1-configmap", "", "v1", "configmaps");
        AssertWebhookIdentity(
            Assert.Single(mutatingEntries, e => e["name"]?.GetValue<string>() == "mwidget-v1.platform.acme.io"),
            "mwidget-v1.platform.acme.io", "/mutate-platform-acme-io-v1-widget", "platform.acme.io", "v1", "widgets");
        AssertWebhookIdentity(
            Assert.Single(mutatingEntries, e => e["name"]?.GetValue<string>() == "mwidget-v1.platform.partner.io"),
            "mwidget-v1.platform.partner.io", "/mutate-platform-partner-io-v1-widget", "platform.partner.io", "v1", "widgets");

        var validatingDoc = Assert.Single(webhookDocs, d => d.GetNestedString("kind") == "ValidatingWebhookConfiguration");
        var validatingEntries = validatingDoc.GetNestedArray("webhooks")!.OfType<JsonObject>().ToArray();
        Assert.Equal(3, validatingEntries.Length);
        AssertWebhookIdentity(
            Assert.Single(validatingEntries, e => e["name"]?.GetValue<string>() == "vconfigmap-v1.core"),
            "vconfigmap-v1.core", "/validate--v1-configmap", "", "v1", "configmaps");
        AssertWebhookIdentity(
            Assert.Single(validatingEntries, e => e["name"]?.GetValue<string>() == "vwidget-v1.platform.acme.io"),
            "vwidget-v1.platform.acme.io", "/validate-platform-acme-io-v1-widget", "platform.acme.io", "v1", "widgets");
        AssertWebhookIdentity(
            Assert.Single(validatingEntries, e => e["name"]?.GetValue<string>() == "vwidget-v1.platform.partner.io"),
            "vwidget-v1.platform.partner.io", "/validate-platform-partner-io-v1-widget", "platform.partner.io", "v1", "widgets");

        // 6. Build, publish Native AOT (0 IL2xxx/IL3xxx warnings), verify WATCH_NAMESPACE enforcement,
        //    scoped LIST/WATCH isolation, all 6 live HTTPS webhooks, generated unit tests, and SIGTERM shutdown.
        await BuildTestAndPublishOperator(
            operatorDir,
            "ScopedOperator",
            controllers: ["ConfigMap", "Widget"],
            watches:
            [
                "v1/namespaces/team-a/configmaps",
                "v1/namespaces/team-b/configmaps",
                "platform.acme.io/v1/namespaces/team-a/widgets",
                "platform.acme.io/v1/namespaces/team-b/widgets"
            ],
            enableMetrics: false,
            verifyWebhook: VerifyBuiltInAndExternalAdmissionAsync,
            expectedTestSuffixes:
            [
                ".Webhooks.V1.ConfigMapWebhookTests.DefaultAsync_AppliesDefaults",
                ".Webhooks.V1.ConfigMapWebhookTests.ValidateCreateAsync_ValidObject_AllowsCreation",
                ".Webhooks.External_platform_acme_io.V1.WidgetWebhookTests.DefaultAsync_AppliesDefaults",
                ".Webhooks.External_platform_acme_io.V1.WidgetWebhookTests.ValidateCreateAsync_ValidObject_AllowsCreation",
                ".Webhooks.External_platform_partner_io.V1.WidgetWebhookTests.DefaultAsync_AppliesDefaults",
                ".Webhooks.External_platform_partner_io.V1.WidgetWebhookTests.ValidateCreateAsync_ValidObject_AllowsCreation"
            ],
            watchNamespaces: "team-a,team-b",
            forbiddenWatches: ["v1/configmaps", "platform.acme.io/v1/widgets"]);
    }

    internal Task RunCubebuilderCliNativeAotTest()
    {
        var cliDir = Path.Combine(_feed.TempRoot, "cli");
        var cliBuildDir = Path.Combine(_feed.TempRoot, "cli-build");
        var workspace = Directory.CreateDirectory(Path.Combine(_feed.TempRoot, "plugins")).FullName;
        try
        {
            var project = Path.Combine(_feed.RepoRoot, "Cubebuilder", "Cubebuilder.csproj");
            var binary = PublishNative(project, "cubebuilder", _feed.RepoRoot, cliDir,
                artifactsPath: cliBuildDir);
            _feed.WriteNuGetConfig(workspace);
            var env = _feed.CreateBuildEnvironment();
            void Run(params string[] args) => RunProcessOrThrow(binary, args, workspace, timeoutSeconds: 120, environment: env);

            Run("init", "--domain", "example.io", "--repo", "example.io/demo-operator", "--project-name", "demo-operator");
            Run("create", "api", "--group", "cache", "--version", "v1alpha1", "--kind", "Memcached", "--resource", "--controller");
            Assert.True(File.Exists(Path.Combine(workspace, "Api/V1alpha1/Memcached.cs")));
            Run("edit", "--plugins=grafana/v1-alpha");
            Assert.True(File.Exists(Path.Combine(workspace, "grafana/controller-runtime-metrics.json")));
            Run("edit", "--plugins=autoupdate/v1-alpha");
            Assert.True(File.Exists(Path.Combine(workspace, ".github/workflows/auto_update.yml")));

            // Helm reads dist/install.yaml. Use the actual generated Namespace and Deployment.
            Directory.CreateDirectory(Path.Combine(workspace, "dist"));
            File.Copy(Path.Combine(workspace, "config/manager/manager.yaml"), Path.Combine(workspace, "dist/install.yaml"));
            Run("edit", "--plugins=helm/v2-alpha");
            Assert.True(File.Exists(Path.Combine(workspace, "dist/chart/Chart.yaml")));
        }
        finally
        {
            TryDeleteDirectory(cliDir);
            TryDeleteDirectory(cliBuildDir);
            TryDeleteDirectory(workspace);
        }
        return Task.CompletedTask;
    }

    internal static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of temp directory.
        }
    }

    private static async Task VerifyBuiltInAndExternalAdmissionAsync(HttpClient client, string url)
    {
        var cases = new[]
        {
            (Group: "", ApiVersion: "v1", Version: "v1", Kind: "ConfigMap", Plural: "configmaps",
             MutatePath: "/mutate--v1-configmap", ValidatePath: "/validate--v1-configmap",
             Body: """{"apiVersion":"v1","kind":"ConfigMap","metadata":{"name":"cm-1","namespace":"team-a"},"data":{"k":"v"}}"""),
            (Group: "platform.acme.io", ApiVersion: "platform.acme.io/v1", Version: "v1", Kind: "Widget", Plural: "widgets",
             MutatePath: "/mutate-platform-acme-io-v1-widget", ValidatePath: "/validate-platform-acme-io-v1-widget",
             Body: """{"apiVersion":"platform.acme.io/v1","kind":"Widget","metadata":{"name":"w-acme","namespace":"team-a"},"spec":{"message":"hello"}}"""),
            (Group: "platform.partner.io", ApiVersion: "platform.partner.io/v1", Version: "v1", Kind: "Widget", Plural: "widgets",
             MutatePath: "/mutate-platform-partner-io-v1-widget", ValidatePath: "/validate-platform-partner-io-v1-widget",
             Body: """{"apiVersion":"platform.partner.io/v1","kind":"Widget","metadata":{"name":"w-partner","namespace":"team-b"},"spec":{"tier":"gold"}}""")
        };

        foreach (var item in cases)
        {
            foreach (var (path, operation) in new[]
            {
                (item.MutatePath, "CREATE"),
                (item.ValidatePath, "CREATE"),
                (item.ValidatePath, "DELETE")
            })
            {
                var request = new JsonObject
                {
                    ["kind"] = new JsonObject { ["group"] = item.Group, ["version"] = item.Version, ["kind"] = item.Kind },
                    ["resource"] = new JsonObject { ["group"] = item.Group, ["version"] = item.Version, ["resource"] = item.Plural },
                    ["name"] = "sample",
                    ["namespace"] = "team-a",
                    ["operation"] = operation,
                    ["userInfo"] = new JsonObject { ["username"] = "tester" },
                    [operation == "DELETE" ? "oldObject" : "object"] = JsonNode.Parse(item.Body)
                };
                var response = await PostReviewAsync(client, url + path, "admission.k8s.io/v1", "AdmissionReview", request);
                Assert.True(response["allowed"]?.GetValue<bool>(), $"{path} ({operation}) denied: {response.ToJsonString()}");
            }
        }
    }

    private static void AssertWebhookIdentity(
        JsonObject webhookEntry,
        string expectedName,
        string expectedPath,
        string expectedGroup,
        string expectedVersion,
        string expectedResource)
    {
        Assert.Equal(expectedName, webhookEntry["name"]?.GetValue<string>());
        Assert.Equal(expectedPath, webhookEntry["clientConfig"]?["service"]?["path"]?.GetValue<string>());
        Assert.Equal("None", webhookEntry["sideEffects"]?.GetValue<string>());

        var reviewVersions = (webhookEntry["admissionReviewVersions"] as JsonArray)?
            .Select(n => n?.GetValue<string>())
            .ToList();
        Assert.NotNull(reviewVersions);
        Assert.Contains("v1", reviewVersions!);

        var rules = webhookEntry["rules"] as JsonArray;
        Assert.NotNull(rules);
        var rule = Assert.IsType<JsonObject>(Assert.Single(rules!));
        var apiGroups = (rule["apiGroups"] as JsonArray)?.Select(n => n?.GetValue<string>()).ToList() ?? [];
        var apiVersions = (rule["apiVersions"] as JsonArray)?.Select(n => n?.GetValue<string>()).ToList() ?? [];
        var resources = (rule["resources"] as JsonArray)?.Select(n => n?.GetValue<string>()).ToList() ?? [];
        Assert.Contains(expectedGroup, apiGroups);
        Assert.Contains(expectedVersion, apiVersions);
        Assert.Contains(expectedResource, resources);
    }

    private static bool HasRbacRule(JsonArray rules, string expectedGroup, string expectedResource) =>
        rules.OfType<JsonObject>().Any(rule =>
        {
            var apiGroups = (rule["apiGroups"] as JsonArray)?.Select(n => n?.GetValue<string>()).ToList() ?? [];
            var resources = (rule["resources"] as JsonArray)?.Select(n => n?.GetValue<string>()).ToList() ?? [];
            var verbs = (rule["verbs"] as JsonArray)?.Select(n => n?.GetValue<string>()).ToList() ?? [];
            return apiGroups.Contains(expectedGroup)
                   && resources.Contains(expectedResource)
                   && verbs.Contains("get")
                   && verbs.Contains("list")
                   && verbs.Contains("watch");
        });

    private static async Task VerifyAdmissionAsync(HttpClient client, string url)
    {
        foreach (var (route, operation) in new[] { ("mutate", "CREATE"), ("validate", "CREATE"), ("validate", "DELETE") })
        {
            var request = JsonNode.Parse("""
                {
                  "kind": {"group":"cache.example.io","version":"v1alpha1","kind":"Memcached"},
                  "resource": {"group":"cache.example.io","version":"v1alpha1","resource":"memcacheds"},
                  "name":"mc-1","namespace":"default","userInfo":{"username":"tester"}
                }
                """)!.AsObject();
            request["operation"] = operation;
            request[operation == "DELETE" ? "oldObject" : "object"] = JsonNode.Parse("""
                {"apiVersion":"cache.example.io/v1alpha1","kind":"Memcached",
                 "metadata":{"name":"mc-1","namespace":"default"},"spec":{}}
                """);
            var response = await PostReviewAsync(client, $"{url}/{route}-cache-example-io-v1alpha1-memcached",
                "admission.k8s.io/v1", "AdmissionReview", request);
            Assert.True(response["allowed"]?.GetValue<bool>(), response.ToJsonString());
        }
    }

    private static async Task VerifyConversionAsync(HttpClient client, string url)
    {
        var resource = JsonNode.Parse("""
            {
              "apiVersion":"cache.example.io/v1beta1","kind":"Memcached",
              "metadata":{"name":"mc-1","namespace":"default","uid":"uid-conv-1"},
              "spec":{"foo":"hello-conversion"},
              "status":{"conditions":[{"type":"Available","status":"True","reason":"Ready",
                "message":"ok","lastTransitionTime":"2026-01-01T00:00:00Z"}]}
            }
            """)!;
        foreach (var version in new[] { "cache.example.io/v1", "cache.example.io/v1beta1" })
        {
            var response = await PostReviewAsync(client, $"{url}/convert", "apiextensions.k8s.io/v1",
                "ConversionReview", new JsonObject
                {
                    ["desiredAPIVersion"] = version,
                    ["objects"] = new JsonArray(resource.DeepClone())
                });
            Assert.Equal("Success", response["result"]?["status"]?.GetValue<string>());
            resource = Assert.Single(response["convertedObjects"]!.AsArray())!;
            Assert.Equal(version, resource["apiVersion"]?.GetValue<string>());
            Assert.Equal("Memcached", resource["kind"]?.GetValue<string>());
            Assert.Equal("uid-conv-1", resource["metadata"]?["uid"]?.GetValue<string>());
            Assert.Equal("hello-conversion", resource["spec"]?["foo"]?.GetValue<string>());
            Assert.Equal("Available", resource["status"]?["conditions"]?[0]?["type"]?.GetValue<string>());
        }
    }

    private static async Task<JsonObject> PostReviewAsync(HttpClient client, string url, string version,
        string kind, JsonObject request)
    {
        var uid = Guid.NewGuid().ToString();
        request["uid"] = uid;
        var review = new JsonObject { ["apiVersion"] = version, ["kind"] = kind, ["request"] = request };
        using var content = new StringContent(review.ToJsonString(), Encoding.UTF8, "application/json");
        using var result = await client.PostAsync(url, content);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        var response = JsonNode.Parse(await result.Content.ReadAsStringAsync())!["response"]!.AsObject();
        Assert.Equal(uid, response["uid"]?.GetValue<string>());
        return response;
    }

    private static async Task VerifyMetricsAsync(HttpClient client, string address)
    {
        foreach (var (token, status) in new[]
        {
            (null, HttpStatusCode.Unauthorized), ("invalid-token", HttpStatusCode.Unauthorized),
            ("unpriv-token", HttpStatusCode.Forbidden), ("valid-token", HttpStatusCode.OK)
        })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{address}/metrics");
            if (token != null) request.Headers.Authorization = new("Bearer", token);
            using var response = await client.SendAsync(request);
            Assert.Equal(status, response.StatusCode);
            if (status == HttpStatusCode.OK)
                Assert.Matches(@"(?m)^(process_resident_memory_bytes|workqueue_depth)[{ ]", await response.Content.ReadAsStringAsync());
        }
    }

    [Theory]
    [InlineData(KubeMediaTypes.Json)]
    [InlineData(KubeMediaTypes.Protobuf)]
    public async Task MetricsReviews_AcceptKubernetesWireFormats(string mediaType)
    {
        await using var api = CreateApiServer(new());
        await api.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(api.Urls.Single()) };

        async Task<JsonNode> PostReviewAsync(string path, string json)
        {
            var bytes = mediaType == KubeMediaTypes.Protobuf
                ? KubeProtobufSerializer.EncodeFromJson(json)
                : Encoding.UTF8.GetBytes(json);
            using var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new(mediaType);
            using var response = await client.PostAsync(path, content);
            response.EnsureSuccessStatusCode();
            return JsonNode.Parse(await response.Content.ReadAsStringAsync())!["status"]!;
        }

        var token = await PostReviewAsync("/apis/authentication.k8s.io/v1/tokenreviews", """
            {"apiVersion":"authentication.k8s.io/v1","kind":"TokenReview","spec":{"token":"valid-token"}}
            """);
        Assert.True(token["authenticated"]!.GetValue<bool>());
        var user = token["user"]!["username"]!.GetValue<string>();
        var access = await PostReviewAsync("/apis/authorization.k8s.io/v1/subjectaccessreviews", $$"""
            {
              "apiVersion":"authorization.k8s.io/v1","kind":"SubjectAccessReview",
              "spec":{
                "user":"{{user}}",
                "nonResourceAttributes":{"verb":"get","path":"/metrics"}
              }
            }
            """);
        Assert.True(access["allowed"]!.GetValue<bool>());
    }

    private static WebApplication CreateApiServer(ConcurrentDictionary<string, bool> watches)
    {
        const string prometheus = "system:serviceaccount:monitoring:prometheus";
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        async Task HandleCollectionAsync(HttpContext context, string apiVersion, string? ns, string? plural)
        {
            var kind = plural switch
            {
                "memcacheds" => "MemcachedList",
                "caches" => "CacheList",
                "cronjobs" => "CronJobList",
                "redises" => "RedisList",
                "deployments" => "DeploymentList",
                "configmaps" => "ConfigMapList",
                "widgets" => "WidgetList",
                "rolloutguards" => "RolloutGuardList",
                "resourceclaims" => "ResourceClaimList",
                "ingresses" => "IngressList",
                _ => null
            };
            if (kind == null)
            {
                context.Response.StatusCode = 404;
                return;
            }

            var key = string.IsNullOrEmpty(ns)
                ? $"{apiVersion}/{plural}"
                : $"{apiVersion}/namespaces/{ns}/{plural}";
            if (context.Request.Query["watch"] == "true")
            {
                context.Response.ContentType = "application/json";
                await context.Response.Body.FlushAsync(context.RequestAborted);
                if (context.Request.Query["resourceVersion"] == "1")
                    watches.TryAdd(key, true);
                await Task.Delay(Timeout.Infinite, context.RequestAborted);
                return;
            }
            await context.Response.WriteAsJsonAsync(new
            {
                apiVersion, kind, metadata = new { resourceVersion = "1" }, items = Array.Empty<object>()
            }, context.RequestAborted);
        }

        app.MapGet("/api/{version}/{plural}", context =>
            HandleCollectionAsync(
                context,
                context.Request.RouteValues["version"]!.ToString()!,
                ns: null,
                context.Request.RouteValues["plural"]?.ToString()));
        app.MapGet("/api/{version}/namespaces/{ns}/{plural}", context =>
            HandleCollectionAsync(
                context,
                context.Request.RouteValues["version"]!.ToString()!,
                context.Request.RouteValues["ns"]?.ToString(),
                context.Request.RouteValues["plural"]?.ToString()));
        app.MapGet("/apis/{group}/{version}/{plural}", context =>
            HandleCollectionAsync(
                context,
                $"{context.Request.RouteValues["group"]}/{context.Request.RouteValues["version"]}",
                ns: null,
                context.Request.RouteValues["plural"]?.ToString()));
        app.MapGet("/apis/{group}/{version}/namespaces/{ns}/{plural}", context =>
            HandleCollectionAsync(
                context,
                $"{context.Request.RouteValues["group"]}/{context.Request.RouteValues["version"]}",
                context.Request.RouteValues["ns"]?.ToString(),
                context.Request.RouteValues["plural"]?.ToString()));

        static async Task<JsonNode?> ReadReviewAsync(HttpContext context)
        {
            var mediaType = context.Request.GetTypedHeaders().ContentType?.MediaType.Value;
            if (!string.Equals(mediaType, KubeMediaTypes.Protobuf, StringComparison.OrdinalIgnoreCase))
                return await JsonNode.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);

            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body, context.RequestAborted);
            return JsonNode.Parse(KubeProtobufSerializer.DecodeToJson(body.ToArray()).JsonUtf8);
        }

        app.MapPost("/apis/authentication.k8s.io/v1/tokenreviews", async context =>
        {
            var review = await ReadReviewAsync(context);
            var username = review?["spec"]?["token"]?.GetValue<string>() switch
            {
                "valid-token" => prometheus,
                "unpriv-token" => "unpriv",
                _ => null
            };
            await context.Response.WriteAsJsonAsync(new
            {
                apiVersion = "authentication.k8s.io/v1", kind = "TokenReview",
                status = new { authenticated = username != null, user = username == null ? null : new { username } }
            }, context.RequestAborted);
        });
        app.MapPost("/apis/authorization.k8s.io/v1/subjectaccessreviews", async context =>
        {
            var review = await ReadReviewAsync(context);
            var spec = review?["spec"];
            var attributes = spec?["nonResourceAttributes"];
            var allowed = spec?["user"]?.GetValue<string>() == prometheus &&
                attributes?["verb"]?.GetValue<string>() == "get" && attributes?["path"]?.GetValue<string>() == "/metrics";
            await context.Response.WriteAsJsonAsync(new
            {
                apiVersion = "authorization.k8s.io/v1", kind = "SubjectAccessReview", status = new { allowed }
            }, context.RequestAborted);
        });
        return app;
    }

    private static void WriteWebhookCertificate(string directory)
    {
        Directory.CreateDirectory(directory);
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        var now = DateTimeOffset.UtcNow;
        using var cert = request.CreateSelfSigned(now.AddMinutes(-1), now.AddHours(1));
        File.WriteAllText(Path.Combine(directory, "tls.crt"), cert.ExportCertificatePem());
        File.WriteAllText(Path.Combine(directory, "tls.key"), key.ExportPkcs8PrivateKeyPem());
    }

    private static TcpListener ReservePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static string WriteKubeconfig(string operatorDir, WebApplication api)
    {
        var kubeconfig = Path.Combine(operatorDir, "kubeconfig");
        File.WriteAllText(kubeconfig, $"""
            apiVersion: v1
            kind: Config
            current-context: test
            contexts:
            - name: test
              context:
                cluster: test
            clusters:
            - name: test
              cluster:
                server: {api.Urls.Single()}
            """);
        return kubeconfig;
    }

    private async Task VerifyManagerAsync(string binary, string operatorDir, string rootNamespace, string[] controllers,
        string[] watches, bool enableMetrics, Func<HttpClient, string, Task>? verifyWebhook,
        string[]? expectedTestSuffixes = null, string? watchNamespaces = null, string[]? forbiddenWatches = null,
        Action<WebApplication>? configureApi = null)
    {
        var observed = new ConcurrentDictionary<string, bool>();
        await using var api = CreateApiServer(observed);
        configureApi?.Invoke(api);
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await api.StartAsync(startup.Token);
        var kubeconfig = WriteKubeconfig(operatorDir, api);

        if (watchNamespaces is not null)
        {
            // Namespace-scoped managers must refuse startup when WATCH_NAMESPACE is missing.
            var missingWatchNs = RunProcessOrThrow(
                binary,
                ["--health-probe-bind-address=127.0.0.1:0", "--metrics-bind-address=0", "--webhook-port=-1"],
                operatorDir,
                timeoutSeconds: 15,
                environment: new Dictionary<string, string?>
                {
                    ["KUBECONFIG"] = kubeconfig,
                    ["WATCH_NAMESPACE"] = null
                },
                expectedExitCode: 1);
            Assert.Contains("WATCH_NAMESPACE", missingWatchNs.Stderr, StringComparison.Ordinal);
        }

        // Keep reservations distinct until the manager is ready to bind.
        using var probe = ReservePort();
        using var metrics = enableMetrics ? ReservePort() : null;
        using var webhook = verifyWebhook != null ? ReservePort() : null;
        var probeUrl = $"http://{probe.LocalEndpoint}";
        var metricsAddress = metrics?.LocalEndpoint.ToString() ?? "0";
        var webhookUrl = webhook == null ? null : $"https://{webhook.LocalEndpoint}";
        List<string> args = [$"--health-probe-bind-address={probe.LocalEndpoint}", $"--metrics-bind-address={metricsAddress}"];
        if (enableMetrics) args.Add("--metrics-secure=true");
        if (webhook != null)
        {
            var directory = Path.Combine(operatorDir, "certs");
            WriteWebhookCertificate(directory);
            args.Add($"--webhook-port={((IPEndPoint)webhook.LocalEndpoint).Port}");
            args.Add($"--webhook-cert-path={directory}");
        }

        // Both default serving-certs paths use the process temp directory.
        var temp = Directory.CreateDirectory(Path.Combine(operatorDir, "tmp")).FullName;
        var managerEnv = new Dictionary<string, string?>
        {
            ["KUBECONFIG"] = kubeconfig, ["TMPDIR"] = temp, ["TEMP"] = temp, ["TMP"] = temp,
            ["NO_PROXY"] = "127.0.0.1", ["no_proxy"] = "127.0.0.1"
        };
        if (watchNamespaces is not null)
        {
            managerEnv["WATCH_NAMESPACE"] = watchNamespaces;
        }

        var info = StartInfo(binary, [.. args], operatorDir, managerEnv);
        using var client = new HttpClient(new HttpClientHandler
        {
            UseProxy = false,
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        }) { Timeout = TimeSpan.FromSeconds(5) };

        probe.Stop();
        metrics?.Stop();
        webhook?.Stop();
        using var manager = Process.Start(info)!;
        var stdout = manager.StandardOutput.ReadToEndAsync();
        var stderr = manager.StandardError.ReadToEndAsync();
        try
        {
            foreach (var path in new[] { "/healthz", "/readyz" })
            {
                while (!manager.HasExited)
                {
                    try
                    {
                        using var response = await client.GetAsync(probeUrl + path, startup.Token);
                        if (response.StatusCode == HttpStatusCode.OK) break;
                    }
                    catch (HttpRequestException) { /* Probe socket is still starting. */ }
                    await Task.Delay(100, startup.Token);
                }
                Assert.False(manager.HasExited, $"Manager exited before {path} was ready.");
            }

            // The scaffold's ping checks can pass before the cache or TLS servers are up.
            foreach (var watch in watches)
            {
                while (!observed.ContainsKey(watch) && !manager.HasExited && !startup.IsCancellationRequested)
                    await Task.Delay(100);
                Assert.True(observed.ContainsKey(watch), $"No watch after LIST for {watch}.");
            }

            if (forbiddenWatches is not null)
            {
                foreach (var forbidden in forbiddenWatches)
                {
                    Assert.False(observed.ContainsKey(forbidden),
                        $"Namespace-scoped manager unexpectedly watched cluster-wide endpoint '{forbidden}'.");
                }
            }

            if (enableMetrics) await VerifyMetricsAsync(client, metricsAddress);
            if (verifyWebhook != null) await verifyWebhook(client, webhookUrl!);
            RunGeneratedTests(operatorDir, rootNamespace, controllers, webhookUrl, expectedTestSuffixes);
            Assert.False(manager.HasExited, "Manager exited unexpectedly.");

            // Verify real SIGTERM triggers graceful Manager shutdown with exit code 0!
            GracefulStopWithSigTerm(manager);
        }
        catch (Exception ex)
        {
            StopProcess(manager);
            var output = await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(5));
            throw new InvalidOperationException(
                $"{binary} failed: {ex.Message}\nSTDOUT:\n{output[0]}\nSTDERR:\n{output[1]}", ex);
        }
        finally
        {
            StopProcess(manager);
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await api.StopAsync(shutdown.Token);
        }
    }

    private static void GracefulStopWithSigTerm(Process process)
    {
        if (OperatingSystem.IsWindows())
        {
            StopProcess(process);
            return;
        }

        SendSigTerm(process);
        Assert.True(process.WaitForExit(15_000), $"Operator process {process.Id} did not exit within 15s of SIGTERM.");
        Assert.Equal(0, process.ExitCode);
    }

    private static void SendSigTerm(Process process)
    {
        using var kill = Process.Start(new ProcessStartInfo("kill", ["-s", "TERM", process.Id.ToString()])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        })!;
        Assert.True(kill.WaitForExit(5000) && kill.ExitCode == 0, $"Failed to send SIGTERM to {process.Id}");
    }

    private static void StopProcess(Process process)
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
        if (!process.WaitForExit(5000)) throw new TimeoutException($"Failed to stop process {process.Id}.");
    }

    private void MakeManifests(string operatorDir) =>
        RunProcessOrThrow("make", ["manifests"], operatorDir, timeoutSeconds: 120, environment: _feed.CreateBuildEnvironment());

    private static void AssertGeneratedContext(string operatorDir, string apiDirectory, string kind)
    {
        var code = File.ReadAllText(Path.Combine(operatorDir, "Api", apiDirectory, "DeepCopy.g.cs"));
        Assert.Contains("DeepCopy", code, StringComparison.Ordinal);
        Assert.Contains(kind, code, StringComparison.Ordinal);
        Assert.Contains("System.Text.Json.Serialization.JsonSerializerContext", code, StringComparison.Ordinal);
        Assert.Contains("[global::System.Runtime.CompilerServices.ModuleInitializer]", code, StringComparison.Ordinal);
        Assert.Contains("KubeJsonSerializer.RegisterTypeInfoResolver(", code, StringComparison.Ordinal);
    }

    private static void AssertNativeAotScaffold(string operatorDir, string rootNamespace, string csprojPath)
    {
        var assets = File.ReadAllText(Path.Combine(operatorDir, "obj", "project.assets.json"));
        Assert.DoesNotContain("Microsoft.CodeAnalysis", assets, StringComparison.OrdinalIgnoreCase);
        var csprojText = File.ReadAllText(csprojPath);
        Assert.Contains($"""<PackageReference Include="Cubebuilder.KubeMachinery" Version="{CubebuilderVersion.Current.CliVersion}" />""", csprojText, StringComparison.Ordinal);
        Assert.Contains($"""<PackageReference Include="Cubebuilder.ControllerRuntime" Version="{CubebuilderVersion.Current.CliVersion}" />""", csprojText, StringComparison.Ordinal);
        Assert.Contains("<PublishAot>true</PublishAot>", csprojText, StringComparison.Ordinal);
        Assert.Contains("<InvariantGlobalization>true</InvariantGlobalization>", csprojText, StringComparison.Ordinal);

        var makefile = File.ReadAllText(Path.Combine(operatorDir, "Makefile"));
        Assert.Contains("docker-build: manifests generate", makefile, StringComparison.Ordinal);

        var dockerfile = File.ReadAllText(Path.Combine(operatorDir, "Dockerfile"));
        Assert.Contains(
            $"""COPY ["{rootNamespace}.csproj", "*NuGet.Confi[g]", "*nuget.confi[g]", "Directory.Build.prop[s]", "Directory.Packages.prop[s]", "./"]""",
            dockerfile,
            StringComparison.Ordinal);
        Assert.Contains("ARG BASE_IMAGE=mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled", dockerfile, StringComparison.Ordinal);
        Assert.Contains("FROM ${BASE_IMAGE} AS runtime", dockerfile, StringComparison.Ordinal);
        Assert.Contains($"COPY --from=build /app/publish/{rootNamespace} /manager", dockerfile, StringComparison.Ordinal);
        Assert.Contains("""ENTRYPOINT ["/manager"]""", dockerfile, StringComparison.Ordinal);
        Assert.DoesNotContain("UseAppHost=false", dockerfile, StringComparison.OrdinalIgnoreCase);

        var manifest = File.ReadAllText(Path.Combine(operatorDir, "config", "manager", "manager.yaml"));
        var deployment = Assert.Single(UnstructuredObject.FromYamlDocuments(manifest), d => d.GetNestedString("kind") == "Deployment");
        var containers = deployment.GetNestedArray("spec", "template", "spec", "containers");
        Assert.NotNull(containers);
        var manager = Assert.Single(containers, c => c?["name"]?.GetValue<string>() == "manager");
        var command = Assert.IsType<JsonArray>(manager?["command"]);
        Assert.Equal("/manager", Assert.Single(command)?.GetValue<string>());
    }

    private static void BuildOperatorSolution(string operatorDir, string rootNamespace, Dictionary<string, string?> env)
    {
        var slnxPath = Path.Combine(operatorDir, $"{rootNamespace}.slnx");
        Assert.True(File.Exists(slnxPath), $"Expected solution file at {slnxPath}");
        RunProcessOrThrow(
            "dotnet",
            ["build", slnxPath, $"-m:{BuildNodes}", "-nr:false", "--disable-build-servers", "-warnaserror", "-v", "minimal"],
            operatorDir,
            timeoutSeconds: 180,
            environment: env);
        AssertNativeAotScaffold(operatorDir, rootNamespace, Path.Combine(operatorDir, $"{rootNamespace}.csproj"));
    }

    private async Task BuildTestAndPublishOperator(string operatorDir, string rootNamespace, string[] controllers,
        string[] watches, bool enableMetrics, Func<HttpClient, string, Task>? verifyWebhook = null,
        string[]? expectedTestSuffixes = null, string? watchNamespaces = null, string[]? forbiddenWatches = null,
        Action<WebApplication>? configureApi = null)
    {
        var csprojPath = Path.Combine(operatorDir, $"{rootNamespace}.csproj");

        var env = _feed.CreateBuildEnvironment();
        BuildOperatorSolution(operatorDir, rootNamespace, env);

        var publishDir = Path.Combine(operatorDir, "bin", "publish");
        var binary = PublishNative(csprojPath, rootNamespace, operatorDir, publishDir, env);
        var help = RunProcessOrThrow(binary, ["--help"], operatorDir, timeoutSeconds: 30, environment: env);
        Assert.Contains("Usage:", help.Stdout, StringComparison.Ordinal);
        Assert.Matches(@"(?m)^\s*--leader-elect(?:\[|\s|$)", help.Stdout);
        Assert.Contains("--metrics-bind-address", help.Stdout, StringComparison.Ordinal);
        Assert.Contains("--health-probe-bind-address", help.Stdout, StringComparison.Ordinal);
        // Help is a standalone command. It cannot supply a missing bind address.
        var missingValue = RunProcessOrThrow(binary, ["--metrics-bind-address", "--help"], operatorDir, 10, expectedExitCode: 2);
        Assert.Contains("--metrics-bind-address", missingValue.Stderr, StringComparison.Ordinal);
        var invalid = RunProcessOrThrow(binary, ["--unknown-flag"], operatorDir, 10, expectedExitCode: 2);
        Assert.Contains("--unknown-flag", invalid.Stderr, StringComparison.Ordinal);

        await VerifyManagerAsync(binary, operatorDir, rootNamespace, controllers, watches, enableMetrics,
            verifyWebhook, expectedTestSuffixes, watchNamespaces, forbiddenWatches, configureApi);
    }

    private static string PublishNative(string project, string name, string workingDir, string publishDir,
        Dictionary<string, string?>? environment = null, string? artifactsPath = null)
    {
        List<string> args = ["publish", project, "-c", "Release", "-o", publishDir, $"-m:{BuildNodes}", "-nr:false",
            "--disable-build-servers", "-p:PublishAot=true", "-p:TrimmerSingleWarn=false",
            "-warnaserror"];
        if (artifactsPath != null) args.AddRange(["--artifacts-path", artifactsPath]);
        // MSBuild's -m does not limit the Native AOT compiler's own worker threads.
        var publishEnv = new Dictionary<string, string?>(environment ?? [])
        {
            ["DOTNET_PROCESSOR_COUNT"] = (Environment.ProcessorCount / ScenarioCount).ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        var publish = RunProcessOrThrow("dotnet", [.. args], workingDir, timeoutSeconds: 300, publishEnv);
        Assert.DoesNotMatch(AotDiagnosticRegex(), publish.Stdout);
        Assert.DoesNotMatch(AotDiagnosticRegex(), publish.Stderr);
        var binary = Path.Combine(publishDir, OperatingSystem.IsWindows() ? $"{name}.exe" : name);
        Assert.True(File.Exists(binary), $"Expected native executable at {binary}");
        Assert.False(File.Exists(Path.Combine(publishDir, $"{name}.dll")), "Expected a native executable, found a managed assembly.");
        return binary;
    }

    private void RunGeneratedTests(string operatorDir, string rootNamespace, string[] controllers, string? webhookUrl,
        string[]? expectedTestSuffixes = null)
    {
        var env = _feed.CreateBuildEnvironment();
        env["CUBEBUILDER_WEBHOOK_URL"] = webhookUrl;
        // Run the scaffold's opt-in live conversion test with trust scoped to this child.
        if (webhookUrl != null)
        {
            env["SSL_CERT_FILE"] = Path.Combine(operatorDir, "certs", "tls.crt");
            env["NO_PROXY"] = env["no_proxy"] = "127.0.0.1";
        }
        var slnxPath = Path.Combine(operatorDir, $"{rootNamespace}.slnx");
        RunProcessOrThrow(
            "dotnet",
            ["test", slnxPath, "--no-build", $"-m:{BuildNodes}", "-nr:false", "--disable-build-servers",
             "--logger", "trx;LogFileName=operator.trx",
             "--results-directory", Path.Combine(operatorDir, "TestResults")],
            operatorDir,
            timeoutSeconds: 180,
            environment: env);

        var envTestEnabled = !string.IsNullOrWhiteSpace(EffectiveEnvironmentVariable(env, "KUBEBUILDER_ASSETS"));
        var kindE2eEnabled = string.Equals(
            EffectiveEnvironmentVariable(env, "CUBEBUILDER_E2E"), "true", StringComparison.OrdinalIgnoreCase);
        AssertGeneratedTestsPassed(operatorDir, rootNamespace, controllers, expectedTestSuffixes, envTestEnabled, kindE2eEnabled);
    }

    private static string? EffectiveEnvironmentVariable(Dictionary<string, string?> overrides, string name) =>
        overrides.TryGetValue(name, out var value) ? value : Environment.GetEnvironmentVariable(name);

    private static void AssertGeneratedTestsPassed(
        string operatorDir,
        string rootNamespace,
        string[] controllers,
        string[]? expectedTestSuffixes,
        bool envTestEnabled,
        bool kindE2eEnabled)
    {
        // Explicitly distinguish the two generated opt-in tests (EnvTest and Kind E2E) when their
        // environment gates are unset, while requiring every enabled and expected test to pass.
        var results = XDocument.Load(Path.Combine(operatorDir, "TestResults", "operator.trx"));
        var ns = results.Root!.Name.Namespace;
        var tests = results.Descendants(ns + "UnitTestResult").ToArray();
        Assert.NotEmpty(tests);

        var envTestName = $"{rootNamespace}.Tests.EnvTestSuiteTests.EnvTestEnvironment_StartsLocalControlPlane";
        var kindE2eName = $"{rootNamespace}.Tests.E2eTests.KindCluster_IsReachableForEndToEndTesting";

        void AssertOptInTest(string fullName, bool enabled, string expectedSkipMessage)
        {
            var entry = Assert.Single(tests, t => string.Equals((string?)t.Attribute("testName"), fullName, StringComparison.Ordinal));
            var outcome = (string?)entry.Attribute("outcome");
            if (enabled)
            {
                Assert.Equal("Passed", outcome);
            }
            else
            {
                Assert.Equal("NotExecuted", outcome);
                var message = entry.Element(ns + "Output")?.Element(ns + "ErrorInfo")?.Element(ns + "Message")?.Value;
                Assert.Equal(expectedSkipMessage, message);
            }
        }

        AssertOptInTest(envTestName, envTestEnabled, "Set KUBEBUILDER_ASSETS to run EnvTest integration tests.");
        AssertOptInTest(kindE2eName, kindE2eEnabled, "Set CUBEBUILDER_E2E=true to run Kind E2E tests.");

        var mandatoryTests = tests
            .Where(t =>
            {
                var name = (string?)t.Attribute("testName");
                return !string.Equals(name, envTestName, StringComparison.Ordinal)
                       && !string.Equals(name, kindE2eName, StringComparison.Ordinal);
            })
            .ToArray();
        Assert.NotEmpty(mandatoryTests);
        Assert.All(mandatoryTests, test => Assert.Equal("Passed", (string?)test.Attribute("outcome")));

        foreach (var controller in controllers)
        {
            string[] methods = controller == "Redis"
                ? ["CreatesDeployment_Scales_SetsConditions_AndFinalizes", "UnrelatedDeployment_IsNeverModified"]
                : ["ExistingResource_ReturnsEmptyResult", "MissingResource_IgnoresNotFound"];
            foreach (var method in methods)
                Assert.Contains(mandatoryTests, test => ((string?)test.Attribute("testName"))?.EndsWith(
                    $".{controller}ReconcilerTests.ReconcileAsync_{method}", StringComparison.Ordinal) == true);
        }

        if (expectedTestSuffixes is not null)
        {
            foreach (var suffix in expectedTestSuffixes)
            {
                Assert.Contains(mandatoryTests, test =>
                    ((string?)test.Attribute("testName"))?.EndsWith(suffix, StringComparison.Ordinal) == true);
            }
        }
    }

    internal static (int ExitCode, string Stdout, string Stderr) RunProcessOrThrow(
        string fileName,
        string[] args,
        string workingDirectory,
        int timeoutSeconds,
        Dictionary<string, string?>? environment = null,
        int expectedExitCode = 0)
    {
        using var process = Process.Start(StartInfo(fileName, args, workingDirectory, environment))!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        var timedOut = !process.WaitForExit(timeoutSeconds * 1000);
        if (timedOut) StopProcess(process);
        var output = Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        var result = (process.ExitCode, Stdout: output[0], Stderr: output[1]);
        if (timedOut)
            throw new TimeoutException(
                $"Command '{fileName} {string.Join(' ', args)}' timed out after {timeoutSeconds}s.\nSTDOUT:\n{result.Stdout}\nSTDERR:\n{result.Stderr}");
        if (result.ExitCode != expectedExitCode)
        {
            throw new InvalidOperationException(
                $"Command '{fileName} {string.Join(' ', args)}' exited with code {result.ExitCode}, expected {expectedExitCode}.\nSTDOUT:\n{result.Stdout}\nSTDERR:\n{result.Stderr}");
        }

        return result;
    }

    private static ProcessStartInfo StartInfo(string fileName, string[] args, string workingDirectory,
        Dictionary<string, string?>? environment)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        if (environment is not null)
        {
            foreach (var (k, v) in environment)
            {
                if (v is null)
                {
                    psi.Environment.Remove(k);
                }
                else
                {
                    psi.Environment[k] = v;
                }
            }
        }

        return psi;
    }
}

// Separate xUnit classes share LocalNuGetFeedFixture.Shared and run concurrently; the EndToEndOperatorTests
// class-name prefix keeps CI and CONTRIBUTING.md test filters unchanged.
public sealed class EndToEndOperatorTests_MultiGroup(ITestOutputHelper output)
{
    [Fact]
    public Task MultiGroupOperator_WithConversionWebhook_HubAndSpoke_ControllerGen_Build_And_Test() =>
        EndToEndOperatorTests.RunScenarioAsync(new EndToEndOperatorTests(output).RunMultiGroupOperatorTestAsync);
}

public sealed class EndToEndOperatorTests_DeployImage(ITestOutputHelper output)
{
    [Fact]
    public Task ControllerOnlyOperator_DeployImage_Redis_StartsWithoutWebhookCerts_And_PublishesNativeAot() =>
        EndToEndOperatorTests.RunScenarioAsync(new EndToEndOperatorTests(output).RunDeployImageRedisTestAsync);
}

public sealed class EndToEndOperatorTests_NamespaceScoped(ITestOutputHelper output)
{
    [Fact]
    public Task NamespaceScopedOperator_BuiltIn_ExternalApi_And_Webhooks_Build_Test_And_PublishNativeAot() =>
        EndToEndOperatorTests.RunScenarioAsync(new EndToEndOperatorTests(output).RunNamespaceScopedOperatorTestAsync);
}

public sealed class EndToEndOperatorTests_WebhookHa(ITestOutputHelper output)
{
    [Fact]
    public Task WebhookHa_NativeManagers_ServeMutualTlsAdmissionThroughoutRollingUpgrade() =>
        EndToEndOperatorTests.RunScenarioAsync(new EndToEndOperatorTests(output).RunWebhookHaTestAsync);
}

public sealed class EndToEndOperatorTests_Cli(ITestOutputHelper output)
{
    [Fact]
    public Task CubebuilderCli_NativeAotPublish_ExecutesOptionalPluginsCleanly() =>
        EndToEndOperatorTests.RunScenarioAsync(new EndToEndOperatorTests(output).RunCubebuilderCliNativeAotTest);
}
