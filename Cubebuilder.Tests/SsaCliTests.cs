using System.Text.RegularExpressions;
using ControllerTools.Crd;
using ControllerTools.DeepCopy;
using ControllerTools.Loader;
using Cubebuilder.Cli;
using Cubebuilder.Core.Config;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;
using Cubebuilder.Plugins.CSharp.DeployImage.V1Alpha1;
using KubeMachinery.FileSystem;
using Xunit;

namespace Cubebuilder.Tests;

public sealed class SsaCliTests
{
    private static InMemoryFileSystem CreateInitializedProject(
        string domain = "test.io",
        string projectName = "ssa-demo",
        string license = "apache2",
        bool multiGroup = false,
        string? plugins = null)
    {
        var fs = new InMemoryFileSystem();
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);
        var args = new List<string>
        {
            "init",
            "--domain", domain,
            "--project-name", projectName,
            "--license", license,
            "--skip-dotnet-version-check",
            "--fetch-deps=false"
        };
        if (multiGroup)
        {
            args.Add("--multigroup");
        }

        if (!string.IsNullOrEmpty(plugins))
        {
            args.Add("--plugins");
            args.Add(plugins);
        }

        Assert.True(cli.Run(args.ToArray()) == 0, $"init failed: {errors}");
        return fs;
    }

    private static Dictionary<string, string> SnapshotFiles(IFileSystem fs) =>
        fs.EnumerateFiles(".", "*", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToDictionary(p => p, fs.ReadAllText, StringComparer.Ordinal);

    private static string CreateTempDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"cb-ssa-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDirectory(string path)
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
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public async Task CreateApiWithSsa_AndWebhook_WiresMakefileAndPassesStubbedManifests()
    {
        if (OperatingSystem.IsWindows()) return;

        var dir = CreateTempDirectory();
        try
        {
            var fs = new OsFileSystem(dir);
            var errors = new StringWriter();
            var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);

            Assert.True(cli.Run([
                "init", "--domain", "test.io", "--project-name", "ssa-demo",
                "--skip-dotnet-version-check", "--fetch-deps=false"
            ]) == 0, errors.ToString());

            Assert.True(cli.Run([
                "create", "api",
                "--group", "crew", "--version", "v1", "--kind", "Captain",
                "--resource", "--controller", "--ssa", "--make=false"
            ]) == 0, errors.ToString());

            var makefile = fs.ReadAllText("Makefile");
            Assert.Contains("rbac:roleName=manager-role crd webhook applyconfiguration:headerFile=\"hack/boilerplate.cs.txt\"", makefile);
            Assert.Contains("and ApplyConfiguration types.", makefile);

            Assert.True(cli.Run([
                "create", "webhook",
                "--group", "crew", "--version", "v1", "--kind", "Captain",
                "--defaulting", "--programmatic-validation", "--make=false"
            ]) == 0, errors.ToString());

            // Install a stub controller-gen in bin/ to verify `make manifests` passes applyconfiguration:headerFile.
            fs.WriteAllText("bin/controller-gen", """
                #!/bin/sh
                printf '%s\n' "$@" > "$(dirname "$0")/controller-gen-args.txt"
                """);
            File.SetUnixFileMode(Path.Combine(dir, "bin/controller-gen"), UnixFileMode.UserRead | UnixFileMode.UserExecute);

            var result = await PluginUtil.RunCommandAsync("make", ["manifests", $"CONTROLLER_GEN={Path.Combine(dir, "bin/controller-gen")}"], dir);
            Assert.True(result.Succeeded, $"make manifests failed: {result.StandardOutput}\n{result.StandardError}");

            var invokedArgs = fs.ReadAllText("bin/controller-gen-args.txt");
            Assert.Contains("rbac:roleName=manager-role", invokedArgs);
            Assert.Contains("crd", invokedArgs);
            Assert.Contains("webhook", invokedArgs);
            Assert.Contains("applyconfiguration:headerFile=hack/boilerplate.cs.txt", invokedArgs);
        }
        finally
        {
            TryDeleteDirectory(dir);
        }
    }

    [Fact]
    public async Task CreateApiWithSsa_LicenseNone_WiresBareApplyConfigurationWithoutHeaderFile()
    {
        if (OperatingSystem.IsWindows()) return;

        var dir = CreateTempDirectory();
        try
        {
            var fs = new OsFileSystem(dir);
            var errors = new StringWriter();
            var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);

            Assert.True(cli.Run([
                "init", "--domain", "test.io", "--project-name", "ssa-demo",
                "--license", "none", "--skip-dotnet-version-check", "--fetch-deps=false"
            ]) == 0, errors.ToString());
            Assert.False(fs.FileExists("hack/boilerplate.cs.txt"));

            Assert.True(cli.Run([
                "create", "api",
                "--group", "crew", "--version", "v1", "--kind", "Captain",
                "--resource", "--controller", "--ssa", "--make=false"
            ]) == 0, errors.ToString());

            var makefile = fs.ReadAllText("Makefile");
            Assert.Contains("crd webhook applyconfiguration paths=\"./...\"", makefile);
            Assert.DoesNotContain("headerFile", makefile);

            fs.WriteAllText("bin/controller-gen", """
                #!/bin/sh
                printf '%s\n' "$@" > "$(dirname "$0")/controller-gen-args.txt"
                """);
            File.SetUnixFileMode(Path.Combine(dir, "bin/controller-gen"), UnixFileMode.UserRead | UnixFileMode.UserExecute);

            var result = await PluginUtil.RunCommandAsync("make", ["manifests", $"CONTROLLER_GEN={Path.Combine(dir, "bin/controller-gen")}"], dir);
            Assert.True(result.Succeeded, $"make manifests failed: {result.StandardOutput}\n{result.StandardError}");

            var invokedLines = fs.ReadAllText("bin/controller-gen-args.txt")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Contains("applyconfiguration", invokedLines);
            Assert.DoesNotContain(invokedLines, line => line.Contains("headerFile", StringComparison.Ordinal));
        }
        finally
        {
            TryDeleteDirectory(dir);
        }
    }

    [Fact]
    public void CreateApiWithSsa_SplitsResourceAndControllerAcrossTwoCommands()
    {
        var fs = CreateInitializedProject();
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);

        Assert.True(cli.Run([
            "create", "api",
            "--group", "crew", "--version", "v1", "--kind", "Admiral",
            "--resource=true", "--controller=false", "--ssa", "--make=false"
        ]) == 0, errors.ToString());

        Assert.Contains("// +genclient", fs.ReadAllText("Api/V1/Admiral.cs"));
        Assert.Contains("// +kubebuilder:ac:generate=true", fs.ReadAllText("Api/V1/Admiral.cs"));
        Assert.False(fs.FileExists("Controllers/AdmiralReconciler.cs"));

        Assert.True(cli.Run([
            "create", "api",
            "--group", "crew", "--version", "v1", "--kind", "Admiral",
            "--resource=false", "--controller=true", "--make=false"
        ]) == 0, errors.ToString());

        Assert.True(fs.FileExists("Controllers/AdmiralReconciler.cs"));
        Assert.Contains("public sealed class AdmiralReconciler", fs.ReadAllText("Controllers/AdmiralReconciler.cs"));
        Assert.Contains("AdmiralReconciler", fs.ReadAllText("Program.cs"));
        Assert.Contains("// +genclient", fs.ReadAllText("Api/V1/Admiral.cs"));
        Assert.Contains("// +kubebuilder:ac:generate=true", fs.ReadAllText("Api/V1/Admiral.cs"));

        var projectText = fs.ReadAllText("PROJECT");
        Assert.DoesNotMatch(@"(?m)^[ -]*controller:", projectText);
        var store = new YamlConfigStore(fs);
        store.Load();
        var admiral = store.Config!.GetResource(new Gvk("crew", "test.io", "v1", "Admiral"));
        Assert.True(admiral.Api!.Ssa);
        Assert.Equal(["admiral"], admiral.GetControllerNames());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CreateApiWithSsa_ForcePreservesClusterScopedMarkersWithOrWithoutSsaFlag(bool includeSsa)
    {
        var fs = CreateInitializedProject();
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);

        Assert.True(cli.Run([
            "create", "api",
            "--group", "crew", "--version", "v1", "--kind", "Admiral",
            "--resource", "--controller", "--namespaced=false", "--ssa", "--make=false"
        ]) == 0, errors.ToString());

        var rerunArgs = new List<string>
        {
            "create", "api",
            "--group", "crew", "--version", "v1", "--kind", "Admiral",
            "--resource", "--controller", "--namespaced=false", "--force", "--make=false"
        };
        if (includeSsa)
        {
            rerunArgs.Add("--ssa");
        }

        Assert.True(cli.Run(rerunArgs.ToArray()) == 0, errors.ToString());

        var types = fs.ReadAllText("Api/V1/Admiral.cs");
        Assert.Contains("// +genclient\n// +genclient:nonNamespaced\n// +kubebuilder:ac:generate=true", types);
        Assert.Contains("Scope = ResourceScope.Cluster", types);
        Assert.DoesNotContain("+kubebuilder:ac:generate=false", types);
        Assert.Contains("ssa: true", fs.ReadAllText("PROJECT"));
    }

    [Fact]
    public void CreateApiWithSsa_FailsWhenMakeGenerateFails()
    {
        if (OperatingSystem.IsWindows()) return;

        var dir = CreateTempDirectory();
        try
        {
            var fs = new OsFileSystem(dir);
            var errors = new StringWriter();
            var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);

            Assert.True(cli.Run([
                "init", "--domain", "test.io", "--project-name", "ssa-demo",
                "--skip-dotnet-version-check", "--fetch-deps=false"
            ]) == 0, errors.ToString());

            // Install a stub controller-gen so Make satisfies the prerequisite immediately without fetching tools.
            fs.WriteAllText("bin/controller-gen", "#!/bin/sh\nexit 0\n");
            File.SetUnixFileMode(Path.Combine(dir, "bin/controller-gen"), UnixFileMode.UserRead | UnixFileMode.UserExecute);

            // Make the project's generate target fail immediately without touching manifests.
            var makefile = fs.ReadAllText("Makefile");
            var failing = Regex.Replace(makefile, @"(?m)^(generate: [^\n]*\n)", "$1\t@exit 1\n");
            Assert.NotEqual(makefile, failing);
            fs.WriteAllText("Makefile", failing);

            var exitCode = cli.Run([
                "create", "api",
                "--group", "crew", "--version", "v1", "--kind", "Captain",
                "--resource", "--controller", "--ssa"
            ]);

            Assert.NotEqual(0, exitCode);
            Assert.Contains("make generate", errors.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDeleteDirectory(dir);
        }
    }

    // Inject faults after the CLI's byte snapshot, independent of OS permissions and test runner privileges.
    private sealed class FaultingFileSystem(IFileSystem inner, string faultPath, bool failRead = false) : IFileSystem
    {
        public string ReadAllText(string path) =>
            failRead && GetFullPath(path) == GetFullPath(faultPath)
                ? throw new IOException("Sibling read failed")
                : inner.ReadAllText(path);

        public void WriteAllText(string path, string content)
        {
            if (!failRead && GetFullPath(path) == GetFullPath(faultPath))
                throw new UnauthorizedAccessException("Write denied");
            inner.WriteAllText(path, content);
        }

        public bool FileExists(string path) => inner.FileExists(path);
        public bool DirectoryExists(string path) => inner.DirectoryExists(path);
        public byte[] ReadAllBytes(string path) => inner.ReadAllBytes(path);
        public void WriteAllBytes(string path, byte[] bytes) => inner.WriteAllBytes(path, bytes);
        public void CreateDirectory(string path) => inner.CreateDirectory(path);
        public void DeleteFile(string path) => inner.DeleteFile(path);
        public void DeleteDirectory(string path, bool recursive = false) => inner.DeleteDirectory(path, recursive);
        public IEnumerable<string> EnumerateFiles(string path, string searchPattern, SearchOption searchOption) =>
            inner.EnumerateFiles(path, searchPattern, searchOption);
        public IEnumerable<string> EnumerateDirectories(string path, string searchPattern, SearchOption searchOption) =>
            inner.EnumerateDirectories(path, searchPattern, searchOption);
        public string GetFullPath(string path) => inner.GetFullPath(path);
        public string GetCurrentDirectory() => inner.GetCurrentDirectory();
        public void SetExecutable(string path) => inner.SetExecutable(path);
        public bool IsExecutable(string path) => inner.IsExecutable(path);
        public string CreateTempDirectory(string prefix) => inner.CreateTempDirectory(prefix);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CreateApiWithSsa_SiblingIoFailureWarnsAndContinuesWithNextKind(bool failRead)
    {
        var fs = CreateInitializedProject();
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);
        string[] create = ["create", "api", "--group", "crew", "--version", "v1", "--make=false", "--kind"];
        Assert.True(cli.Run([.. create, "Captain"]) == 0, errors.ToString());
        Assert.True(cli.Run([.. create, "Deckhand"]) == 0, errors.ToString());

        const string path = "Api/V1/Captain.cs";
        var original = fs.ReadAllText(path);
        errors.GetStringBuilder().Clear();
        cli = CubebuilderCli.CreateDefault(new FaultingFileSystem(fs, path, failRead),
            new StringWriter(), errors, discoverExternalPlugins: false);
        Assert.True(cli.Run([.. create, "Navigator", "--ssa"]) == 0, errors.ToString());

        var warning = errors.ToString();
        Assert.Contains("Warning:", warning);
        Assert.Contains(path, warning);
        Assert.Contains(failRead ? "Sibling read failed" : "Write denied", warning);
        Assert.Contains("Add '// +kubebuilder:ac:generate=false' above the kind", warning);
        Assert.Equal(original, fs.ReadAllText(path));
        Assert.Contains("// +kubebuilder:ac:generate=false", fs.ReadAllText("Api/V1/Deckhand.cs"));
        Assert.Contains("// +kubebuilder:ac:generate=true", fs.ReadAllText("Api/V1/Navigator.cs"));
        Assert.Contains("crd webhook applyconfiguration", fs.ReadAllText("Makefile"));
        var store = new YamlConfigStore(fs);
        store.Load();
        Assert.True(store.Config!.GetResource(new Gvk("crew", "test.io", "v1", "Navigator")).Api!.Ssa);
    }

    [Fact]
    public void CreateApiWithSsa_RequiredTypeWriteDeniedStillRollsBack()
    {
        var fs = CreateInitializedProject();
        var before = SnapshotFiles(fs);
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(new FaultingFileSystem(fs, "Api/V1/Navigator.cs"),
            new StringWriter(), errors, discoverExternalPlugins: false);

        Assert.NotEqual(0, cli.Run([
            "create", "api", "--group", "crew", "--version", "v1", "--kind", "Navigator", "--ssa", "--make=false"
        ]));
        Assert.Contains("Write denied", errors.ToString());
        Assert.Equal(before, SnapshotFiles(fs));
    }

    [Fact]
    public void CreateApiWithSsa_CustomizedGroupVersionInfoAndMakefile_WarnsAndContinuesWithoutPartialEdits()
    {
        var fs = CreateInitializedProject();
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);

        // Customize Makefile before first SSA API
        const string customMakefile = "manifests: ## Custom manifests help\n\tcustom-gen paths=\"./...\"\n";
        fs.WriteAllText("Makefile", customMakefile);

        // Create first SSA API -> Makefile warning emitted, file untouched, API scaffolded
        Assert.True(cli.Run([
            "create", "api",
            "--group", "crew", "--version", "v1", "--kind", "Captain",
            "--resource", "--controller", "--ssa", "--make=false"
        ]) == 0, errors.ToString());
        Assert.Equal(customMakefile, fs.ReadAllText("Makefile"));
        Assert.Contains("unable to update the Makefile", errors.ToString());

        // Customize GroupVersionInfo.cs so the standard namespace anchor is absent
        const string customGvi = "using KubeMachinery.Schema;\nnamespace SsaDemo.Api.V1 {\npublic static partial class GroupVersionInfo {\n// +kubebuilder:scaffold:scheme-types\n}\n}\n";
        fs.WriteAllText("Api/V1/GroupVersionInfo.cs", customGvi);
        errors.GetStringBuilder().Clear();

        // Create second SSA API -> GroupVersionInfo warning emitted, customized file preserved, new API & controller scaffolded
        Assert.True(cli.Run([
            "create", "api",
            "--group", "crew", "--version", "v1", "--kind", "FirstMate",
            "--resource", "--controller", "--ssa", "--make=false"
        ]) == 0, errors.ToString());

        Assert.Contains("Warning:", errors.ToString());
        Assert.Contains("+kubebuilder:ac:generate=true", errors.ToString());
        Assert.Contains("namespace SsaDemo.Api.V1 {", fs.ReadAllText("Api/V1/GroupVersionInfo.cs"));
        Assert.DoesNotContain("+kubebuilder:ac:generate=true", fs.ReadAllText("Api/V1/GroupVersionInfo.cs"));
        Assert.True(fs.FileExists("Api/V1/FirstMate.cs"));
        Assert.True(fs.FileExists("Controllers/FirstMateReconciler.cs"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DeployImageChainedAfterCSharpV1_RejectsSsaWithoutTouchingProjectFiles(bool initWithBothPlugins)
    {
        var fs = CreateInitializedProject(
            plugins: initWithBothPlugins ? "csharp/v1,deploy-image/v1-alpha" : null);
        var before = SnapshotFiles(fs);

        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);
        var args = new List<string>
        {
            "create", "api",
            "--group", "crew", "--version", "v1", "--kind", "Memcached",
            "--image=memcached:1.6.15-alpine",
            "--resource", "--controller", "--ssa", "--make=false"
        };
        if (!initWithBothPlugins)
        {
            args.Add("--plugins");
            args.Add("csharp/v1,deploy-image/v1-alpha");
        }

        var exitCode = cli.Run(args.ToArray());

        Assert.NotEqual(0, exitCode);
        Assert.Contains($"'--ssa' is not supported by the {DeployImageV1Alpha1Plugin.CanonicalPluginKey} plugin", errors.ToString());
        Assert.Equal(before, SnapshotFiles(fs));
    }

    [Fact]
    public void DeployImageStandalone_RejectsUnknownSsaFlag_AndRejectsExistingSsaResource()
    {
        var fs = CreateInitializedProject();
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);

        // Standalone deploy-image does not bind --ssa
        var beforeStandalone = SnapshotFiles(fs);
        Assert.NotEqual(0, cli.Run([
            "create", "api",
            "--plugins", "deploy-image/v1-alpha",
            "--group", "crew", "--version", "v1", "--kind", "Memcached",
            "--image=memcached:1.6.15-alpine", "--ssa", "--make=false"
        ]));
        Assert.Equal(beforeStandalone, SnapshotFiles(fs));

        // Existing SSA resource cannot be overwritten by deploy-image even with --force
        errors.GetStringBuilder().Clear();
        Assert.True(cli.Run([
            "create", "api",
            "--group", "crew", "--version", "v1", "--kind", "Captain",
            "--ssa", "--make=false"
        ]) == 0, errors.ToString());
        var beforeOverwrite = SnapshotFiles(fs);

        errors.GetStringBuilder().Clear();
        var exitCode = cli.Run([
            "create", "api",
            "--plugins", "deploy-image/v1-alpha",
            "--group", "crew", "--version", "v1", "--kind", "Captain",
            "--image=memcached:1.6.15-alpine", "--force", "--make=false", "--manifests=false"
        ]);
        Assert.NotEqual(0, exitCode);
        Assert.Contains("it uses Server-Side Apply, which this plugin does not support", errors.ToString());
        Assert.Equal(beforeOverwrite, SnapshotFiles(fs));
    }

    [Fact]
    public void CreateApiWithSsa_RejectsInvalidFlagCombinations()
    {
        var fs = CreateInitializedProject();
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);

        // --ssa=false
        Assert.NotEqual(0, cli.Run([
            "create", "api", "--group", "crew", "--version", "v1", "--kind", "Captain", "--ssa=false", "--make=false"
        ]));
        Assert.Contains("'--ssa=false' is not supported", errors.ToString());

        // --ssa with --resource=false
        errors.GetStringBuilder().Clear();
        Assert.NotEqual(0, cli.Run([
            "create", "api", "--group", "crew", "--version", "v1", "--kind", "Captain",
            "--resource=false", "--controller=true", "--ssa", "--make=false"
        ]));
        Assert.Contains("'--ssa' can only be used when creating an API resource", errors.ToString());

        // --ssa on built-in core resource
        errors.GetStringBuilder().Clear();
        Assert.NotEqual(0, cli.Run([
            "create", "api", "--group", "core", "--version", "v1", "--kind", "Pod", "--ssa", "--make=false"
        ]));
        Assert.Contains("'--ssa' can only be used when creating an API resource", errors.ToString());
    }

    [Fact]
    public void AlphaGenerate_ReplaysMixedMultiGroupMultiVersionSsaAndDeployImageProjectWithMarkersAndMakefile()
    {
        var fs = CreateInitializedProject(multiGroup: true);
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);

        // 1. crew/v1: Captain (plain), Navigator (SSA, namespaced), Admiral (SSA, cluster-scoped, multi-controller),
        //    Memcached (deploy-image, plain), Sailor (plain created after SSA)
        Assert.True(cli.Run([
            "create", "api", "--group", "crew", "--version", "v1", "--kind", "Captain", "--make=false"
        ]) == 0, errors.ToString());
        Assert.True(cli.Run([
            "create", "api", "--group", "crew", "--version", "v1", "--kind", "Navigator", "--ssa", "--make=false"
        ]) == 0, errors.ToString());
        Assert.True(cli.Run([
            "create", "api", "--group", "crew", "--version", "v1", "--kind", "Admiral",
            "--namespaced=false", "--ssa", "--controller=false", "--make=false"
        ]) == 0, errors.ToString());
        Assert.True(cli.Run([
            "create", "api", "--group", "crew", "--version", "v1", "--kind", "Admiral",
            "--resource=false", "--controller=true", "--controller-name", "admiral-primary", "--make=false"
        ]) == 0, errors.ToString());
        Assert.True(cli.Run([
            "create", "api", "--group", "crew", "--version", "v1", "--kind", "Admiral",
            "--resource=false", "--controller=true", "--controller-name", "admiral-audit", "--make=false"
        ]) == 0, errors.ToString());
        Assert.True(cli.Run([
            "create", "api", "--plugins", "deploy-image/v1-alpha",
            "--group", "crew", "--version", "v1", "--kind", "Memcached",
            "--image=memcached:1.6.15-alpine", "--make=false", "--manifests=false"
        ]) == 0, errors.ToString());
        Assert.True(cli.Run([
            "create", "api", "--group", "crew", "--version", "v1", "--kind", "Sailor", "--make=false"
        ]) == 0, errors.ToString());

        // 2. crew/v2: Deckhand (plain in different version)
        Assert.True(cli.Run([
            "create", "api", "--group", "crew", "--version", "v2", "--kind", "Deckhand", "--make=false"
        ]) == 0, errors.ToString());

        // 3. ship/v1: Frigate (plain in different group)
        Assert.True(cli.Run([
            "create", "api", "--group", "ship", "--version", "v1", "--kind", "Frigate", "--make=false"
        ]) == 0, errors.ToString());

        // Replay with a customized template that has no trailing newline.
        const string customHeader = "/* Copyright YEAR GOODYEAR */";
        fs.WriteAllText("hack/boilerplate.cs.txt", customHeader);
        errors.GetStringBuilder().Clear();
        Assert.True(cli.Run(["alpha", "generate", "--input-dir", ".", "--output-dir", "/replayed"]) == 0, errors.ToString());

        Assert.Equal(customHeader, fs.ReadAllText("/replayed/hack/boilerplate.cs.txt"));
        var year = DateTime.Now.Year.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var prefix = $"/* Copyright {year} GOODYEAR */\n\nusing ";
        Assert.StartsWith(prefix, fs.ReadAllText("/replayed/Program.cs"));
        Assert.StartsWith(prefix, fs.ReadAllText("/replayed/Api/Crew/V1/Navigator.cs"));

        // Verify Makefile updated for SSA with headerFile
        var replayedMakefile = fs.ReadAllText("/replayed/Makefile");
        Assert.Contains("$(DOTNET) publish SsaDemo.csproj -c Release -o bin/publish -warnaserror", replayedMakefile);
        Assert.Contains("rbac:roleName=manager-role crd webhook applyconfiguration:headerFile=\"hack/boilerplate.cs.txt\"", replayedMakefile);
        Assert.Contains("and ApplyConfiguration types.", replayedMakefile);

        // Verify crew/v1 GroupVersionInfo & per-kind opt-in/opt-out markers
        Assert.Contains("// +kubebuilder:ac:generate=true\nnamespace SsaDemo.Api.Crew.V1;", fs.ReadAllText("/replayed/Api/Crew/V1/GroupVersionInfo.cs"));

        var navigator = fs.ReadAllText("/replayed/Api/Crew/V1/Navigator.cs");
        Assert.Contains("// +genclient\n// +kubebuilder:ac:generate=true\n[KubebuilderObject(Root = true)]", navigator);
        Assert.DoesNotContain("+genclient:nonNamespaced", navigator);

        var admiral = fs.ReadAllText("/replayed/Api/Crew/V1/Admiral.cs");
        Assert.Contains("// +genclient\n// +genclient:nonNamespaced\n// +kubebuilder:ac:generate=true\n[KubebuilderObject(Root = true)]", admiral);
        Assert.True(fs.FileExists("/replayed/Controllers/Crew/AdmiralPrimaryReconciler.cs"));
        Assert.True(fs.FileExists("/replayed/Controllers/Crew/AdmiralAuditReconciler.cs"));

        foreach (var optedOutKind in new[] { "Captain", "Memcached", "Sailor" })
        {
            var src = fs.ReadAllText($"/replayed/Api/Crew/V1/{optedOutKind}.cs");
            Assert.Contains("// +kubebuilder:ac:generate=false\n[KubebuilderObject(Root = true)]", src);
            Assert.DoesNotContain("+genclient", src);
            Assert.DoesNotContain("+kubebuilder:ac:generate=true", src);
        }

        // Verify other version (crew/v2) and other group (ship/v1) have NO SSA markers
        Assert.DoesNotContain("+kubebuilder:ac:generate", fs.ReadAllText("/replayed/Api/Crew/V2/GroupVersionInfo.cs"));
        Assert.DoesNotContain("+kubebuilder:ac:generate", fs.ReadAllText("/replayed/Api/Crew/V2/Deckhand.cs"));
        Assert.DoesNotContain("+kubebuilder:ac:generate", fs.ReadAllText("/replayed/Api/Ship/V1/GroupVersionInfo.cs"));
        Assert.DoesNotContain("+kubebuilder:ac:generate", fs.ReadAllText("/replayed/Api/Ship/V1/Frigate.cs"));

        // Verify PROJECT persisted ssa accurately
        var store = new YamlConfigStore(fs);
        store.LoadFrom("/replayed/PROJECT");
        Assert.True(store.Config!.GetResource(new Gvk("crew", "test.io", "v1", "Navigator")).Api!.Ssa);
        Assert.True(store.Config.GetResource(new Gvk("crew", "test.io", "v1", "Admiral")).Api!.Ssa);
        Assert.False(store.Config.GetResource(new Gvk("crew", "test.io", "v1", "Captain")).Api!.Ssa);
        Assert.False(store.Config.GetResource(new Gvk("crew", "test.io", "v1", "Memcached")).Api!.Ssa);
        Assert.False(store.Config.GetResource(new Gvk("crew", "test.io", "v1", "Sailor")).Api!.Ssa);
        Assert.False(store.Config.GetResource(new Gvk("crew", "test.io", "v2", "Deckhand")).Api!.Ssa);
        Assert.False(store.Config.GetResource(new Gvk("ship", "test.io", "v1", "Frigate")).Api!.Ssa);
    }

    [Fact]
    public void AlphaGenerate_LicenseNoneWithSsa_ReplaysBareApplyConfigurationAndMarkers()
    {
        var fs = CreateInitializedProject(license: "none");
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);

        Assert.True(cli.Run([
            "create", "api", "--group", "crew", "--version", "v1", "--kind", "Captain", "--ssa", "--make=false"
        ]) == 0, errors.ToString());

        Assert.True(cli.Run(["alpha", "generate", "--input-dir", ".", "--output-dir", "/replayed"]) == 0, errors.ToString());

        Assert.False(fs.FileExists("/replayed/hack/boilerplate.cs.txt"));
        var makefile = fs.ReadAllText("/replayed/Makefile");
        Assert.Contains("rbac:roleName=manager-role crd webhook applyconfiguration paths=\"./...\"", makefile);
        Assert.DoesNotContain("headerFile", makefile);
        Assert.Contains("// +genclient\n// +kubebuilder:ac:generate=true", fs.ReadAllText("/replayed/Api/V1/Captain.cs"));
        Assert.Contains("// +kubebuilder:ac:generate=true\nnamespace SsaDemo.Api.V1;", fs.ReadAllText("/replayed/Api/V1/GroupVersionInfo.cs"));
    }

    [Fact]
    public void ScaffoldedSsaFiles_ContainOnlyLegalMarkersValidatedByControllerTools()
    {
        var fs = CreateInitializedProject();
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);

        Assert.True(cli.Run([
            "create", "api", "--group", "crew", "--version", "v1", "--kind", "Captain", "--ssa", "--make=false"
        ]) == 0, errors.ToString());
        Assert.True(cli.Run([
            "create", "api", "--group", "crew", "--version", "v1", "--kind", "Admiral",
            "--namespaced=false", "--ssa", "--make=false"
        ]) == 0, errors.ToString());
        Assert.True(cli.Run([
            "create", "api", "--group", "crew", "--version", "v1", "--kind", "Sailor", "--make=false"
        ]) == 0, errors.ToString());

        var sources = new Dictionary<string, string>
        {
            ["/workspace/Api/V1/GroupVersionInfo.cs"] = fs.ReadAllText("Api/V1/GroupVersionInfo.cs"),
            ["/workspace/Api/V1/Captain.cs"] = fs.ReadAllText("Api/V1/Captain.cs"),
            ["/workspace/Api/V1/Admiral.cs"] = fs.ReadAllText("Api/V1/Admiral.cs"),
            ["/workspace/Api/V1/Sailor.cs"] = fs.ReadAllText("Api/V1/Sailor.cs")
        };

        var loaded = CSharpSourceLoader.CompileSources(sources);
        var crds = new CrdGenerator().Generate(loaded);
        var deepCopy = new DeepCopyGenerator().Generate(loaded);

        Assert.Equal(3, crds.Count);
        Assert.NotEmpty(deepCopy);
    }
}
