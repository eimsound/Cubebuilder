using Cubebuilder.Core.Config;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;
using Cubebuilder.Plugins.External;
using KubeMachinery.FileSystem;
using Xunit;

namespace Cubebuilder.Plugins.Tests;

public sealed class ExternalPluginTests
{
    [Fact]
    public void Discovery_FindsExecutablePluginsAndIgnoresNonExecutablesAndInvalidDirs()
    {
        var fs = new InMemoryFileSystem("/workspace");
        var pluginsRoot = "/plugins";

        // Valid exact-name executable
        fs.WriteAllText($"{pluginsRoot}/sample.external.io/v1-alpha/sample.external.io", "#!/bin/sh\n");
        fs.SetExecutable($"{pluginsRoot}/sample.external.io/v1-alpha/sample.external.io");

        // Valid extension-based executable (myplugin.sh matching dir myplugin)
        fs.WriteAllText($"{pluginsRoot}/myplugin/v2/myplugin.sh", "#!/bin/sh\n");
        fs.SetExecutable($"{pluginsRoot}/myplugin/v2/myplugin.sh");

        // Non-executable matching file -> ignored
        fs.WriteAllText($"{pluginsRoot}/notexec/v1/notexec", "not executable");

        // Invalid version directory -> ignored
        fs.WriteAllText($"{pluginsRoot}/badver/not-a-version/badver", "#!/bin/sh\n");
        fs.SetExecutable($"{pluginsRoot}/badver/not-a-version/badver");

        // Non-matching helper file -> ignored
        fs.WriteAllText($"{pluginsRoot}/myplugin/v2/README.md", "docs");

        var discovered = ExternalPluginDiscovery.DiscoverPlugins(fs, pluginsRoot);

        Assert.Equal(2, discovered.Count);
        Assert.Equal("myplugin", discovered[0].Name);
        Assert.Equal(new PluginVersion(2), discovered[0].Version);
        Assert.Equal("/plugins/myplugin/v2/myplugin.sh", discovered[0].ExecutablePath);

        Assert.Equal("sample.external.io", discovered[1].Name);
        Assert.Equal(new PluginVersion(1, Stage.Alpha), discovered[1].Version);
        Assert.Equal("/plugins/sample.external.io/v1-alpha/sample.external.io", discovered[1].ExecutablePath);
    }

    [Fact]
    public void Discovery_MissingRootDirectory_ReturnsEmptyList()
    {
        var fs = new InMemoryFileSystem("/workspace");
        var discovered = ExternalPluginDiscovery.DiscoverPlugins(fs, "/does-not-exist");
        Assert.Empty(discovered);
    }

    [Fact]
    public void ResolvePluginsRoot_ExplicitPathTakesPrecedence()
    {
        Assert.Equal("/custom/plugins", ExternalPluginDiscovery.ResolvePluginsRoot("/custom/plugins"));
    }

    [Fact]
    public void ExternalPlugin_FullProtocol_HandlesMetadataFlagsInitApiWebhookEditAndConfigSync()
    {
        var fs = new InMemoryFileSystem("/workspace/demo");
        fs.WriteAllText("README.md", "Initial readme\n");

        var store = new YamlConfigStore(fs);
        store.New(ProjectVersion.V3);
        var config = store.Config!;
        config.Domain = "example.org";
        config.ProjectName = "demo";
        config.SetPluginChain(["myext.io/v1-alpha"]);
        store.Save();

        var seenRequests = new List<PluginRequest>();
        var runner = new DelegateExternalProcessRunner((_, stdin, _, _) =>
        {
            var req = ExternalPluginProtocol.DeserializeRequest(stdin);
            seenRequests.Add(req);

            PluginResponse resp = req.Command switch
            {
                "metadata" => new PluginResponse
                {
                    Command = "metadata",
                    Metadata = new SubcommandMetadata("External custom description", "cubebuilder init --plugins myext.io/v1-alpha")
                },
                "flags" => new PluginResponse
                {
                    Command = "flags",
                    Flags =
                    [
                        new ExternalPluginFlag { Name = "greeting", Type = "string", Default = "hello", Usage = "Greeting text" },
                        new ExternalPluginFlag { Name = "verbose", Type = "bool", Default = "false", Usage = "Verbose output" },
                        new ExternalPluginFlag { Name = "group", Type = "string", Default = "", Usage = "Reserved flag should be ignored" }
                    ]
                },
                "init" => new PluginResponse
                {
                    Command = "init",
                    Universe = new PluginUniverse
                    {
                        ["generated/init.txt"] = $"args={string.Join(',', req.Args)};readme={req.Universe["README.md"].Trim()}",
                        ["PROJECT"] = req.Universe["PROJECT"]!.Replace("domain: example.org", "domain: updated.example.org", StringComparison.Ordinal)
                    }
                },
                "create api" => new PluginResponse
                {
                    Command = "create api",
                    Universe = new PluginUniverse
                    {
                        ["generated/api.txt"] = string.Join(' ', req.Args)
                    }
                },
                "create webhook" => new PluginResponse
                {
                    Command = "create webhook",
                    Universe = new PluginUniverse
                    {
                        ["generated/webhook.txt"] = string.Join(' ', req.Args)
                    }
                },
                "edit" => new PluginResponse
                {
                    Command = "edit",
                    Universe = new PluginUniverse
                    {
                        ["generated/edit.txt"] = "edited"
                    }
                },
                _ => new PluginResponse { Error = true, ErrorMsgs = [$"Unexpected command: {req.Command}"] }
            };

            return new ExternalProcessResult(0, ExternalPluginProtocol.SerializeResponse(resp), string.Empty);
        });

        var plugin = new ExternalPlugin(
            "myext.io",
            new PluginVersion(1, Stage.Alpha),
            "/plugins/myext.io/v1-alpha/myext.io",
            processRunner: runner);

        // 1. Init with metadata + flags + config sync
        var initSubcmd = plugin.GetInitSubcommand();
        var subMeta = new SubcommandMetadata();
        initSubcmd.UpdateMetadata(new CommandMetadata("cubebuilder"), subMeta);
        Assert.Equal("External custom description", subMeta.Description);
        Assert.Contains("myext.io/v1-alpha", subMeta.Examples);

        var flags = new PluginFlagSet();
        initSubcmd.BindFlags(flags);
        Assert.True(flags.Contains("greeting"));
        Assert.True(flags.Contains("verbose"));
        Assert.False(flags.Contains("group")); // reserved flag filtered

        flags.SetValue("greeting", "hi");
        flags.SetValue("verbose", true);
        initSubcmd.InjectConfig(config);
        initSubcmd.Scaffold(fs);

        Assert.True(fs.FileExists("generated/init.txt"));
        Assert.Equal("args=--greeting,hi,--verbose;readme=Initial readme", fs.ReadAllText("generated/init.txt"));
        Assert.Equal("updated.example.org", config.Domain);

        var initReq = seenRequests.Single(r => r.Command == "init");
        Assert.NotNull(initReq.Config);
        Assert.Equal(["myext.io/v1-alpha"], initReq.PluginChain);

        // 2. Create API
        var resource = new Resource
        {
            Gvk = new Gvk("apps", "updated.example.org", "v1", "Widget"),
            Plural = "widgets"
        };
        var apiSubcmd = plugin.GetCreateApiSubcommand();
        apiSubcmd.InjectConfig(config);
        apiSubcmd.InjectResource(resource);
        apiSubcmd.Scaffold(fs);
        Assert.Equal("--group apps --version v1 --kind Widget", fs.ReadAllText("generated/api.txt"));

        // 3. Create Webhook
        var webhookSubcmd = plugin.GetCreateWebhookSubcommand();
        webhookSubcmd.InjectConfig(config);
        webhookSubcmd.InjectResource(resource);
        webhookSubcmd.Scaffold(fs);
        Assert.Equal("--group apps --version v1 --kind Widget", fs.ReadAllText("generated/webhook.txt"));

        // 4. Edit
        var editSubcmd = plugin.GetEditSubcommand();
        editSubcmd.InjectConfig(config);
        editSubcmd.Scaffold(fs);
        Assert.Equal("edited", fs.ReadAllText("generated/edit.txt"));
    }

    [Fact]
    public void ExternalPlugin_ErrorResponseOrNonZeroExit_ThrowsInvalidOperationException()
    {
        var fs = new InMemoryFileSystem("/workspace/demo");

        var errorRespRunner = new DelegateExternalProcessRunner((_, _, _, _) =>
        {
            var resp = new PluginResponse
            {
                Command = "init",
                Error = true,
                ErrorMsgs = ["validation failed"],
                Errors = [new PluginError { Code = "E001", Message = "missing required flag" }]
            };
            return new ExternalProcessResult(0, ExternalPluginProtocol.SerializeResponse(resp), string.Empty);
        });

        var plugin1 = new ExternalPlugin("err.io", new PluginVersion(1), "/plugins/err", processRunner: errorRespRunner);
        var ex1 = Assert.Throws<InvalidOperationException>(() => plugin1.GetInitSubcommand().Scaffold(fs));
        Assert.Contains("validation failed", ex1.Message);
        Assert.Contains("[E001] missing required flag", ex1.Message);

        var crashRunner = new DelegateExternalProcessRunner((_, _, _, _) =>
            new ExternalProcessResult(2, string.Empty, "fatal crash"));

        var plugin2 = new ExternalPlugin("crash.io", new PluginVersion(1), "/plugins/crash", processRunner: crashRunner);
        var ex2 = Assert.Throws<InvalidOperationException>(() => plugin2.GetInitSubcommand().Scaffold(fs));
        Assert.Contains("exit code 2", ex2.Message);
        Assert.Contains("fatal crash", ex2.Message);
    }

    [Fact]
    public void ExternalPlugin_RealExecutableScript_RoundTripsJsonOverStdinStdout()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var osFs = new OsFileSystem();
        var tempDir = osFs.CreateTempDirectory("cubebuilder-ext-test-");
        try
        {
            var workspaceDir = Path.Combine(tempDir, "work");
            var pluginsRoot = Path.Combine(tempDir, "plugins");
            var pluginPath = Path.Combine(pluginsRoot, "echoplugin", "v1", "echoplugin");

            osFs.CreateDirectory(workspaceDir);
            osFs.WriteAllText(pluginPath, """
                #!/bin/sh
                cat > /dev/null
                printf '{"apiVersion":"v1alpha1","command":"init","universe":{"hello.txt":"from-real-script"}}\n'
                """);
            osFs.SetExecutable(pluginPath);

            var workFs = new OsFileSystem(workspaceDir);
            var discovered = ExternalPluginDiscovery.DiscoverPlugins(osFs, pluginsRoot);
            var ext = Assert.Single(discovered);
            Assert.Equal("echoplugin", ext.Name);

            ext.GetInitSubcommand().Scaffold(workFs);

            Assert.True(workFs.FileExists("hello.txt"));
            Assert.Equal("from-real-script", workFs.ReadAllText("hello.txt"));
        }
        finally
        {
            osFs.DeleteDirectory(tempDir, recursive: true);
        }
    }

    [Fact]
    public void Discovery_DiscoversDnsQualifiedScriptWithExtensionAndHonorsExternalPluginsPathAndMacOs()
    {
        var fs = new InMemoryFileSystem("/workspace");
        var pluginsRoot = "/plugins";

        // DNS-qualified plugin with script extension (sample.example.com.sh)
        fs.WriteAllText($"{pluginsRoot}/sample.example.com/v1/sample.example.com.sh", "#!/bin/sh\n");
        fs.SetExecutable($"{pluginsRoot}/sample.example.com/v1/sample.example.com.sh");

        var discovered = ExternalPluginDiscovery.DiscoverPlugins(fs, pluginsRoot);
        var ext = Assert.Single(discovered);
        Assert.Equal("sample.example.com", ext.Name);
        Assert.Equal(new PluginVersion(1), ext.Version);
        Assert.Equal("/plugins/sample.example.com/v1/sample.example.com.sh", ext.ExecutablePath);

        // Env var resolution priority: CUBEBUILDER_PLUGINS_PATH > EXTERNAL_PLUGINS_PATH > XDG_CONFIG_HOME > OS fallback
        Assert.Equal(
            "/from-cubebuilder",
            ExternalPluginDiscovery.ResolvePluginsRoot(
                null,
                name => name switch
                {
                    ExternalPluginDiscovery.PluginsPathEnvVar => "/from-cubebuilder",
                    ExternalPluginDiscovery.LegacyExternalPluginsPathEnvVar => "/from-legacy",
                    _ => null
                },
                isMacOs: false,
                homeDir: "/home/tester"));

        Assert.Equal(
            "/from-legacy",
            ExternalPluginDiscovery.ResolvePluginsRoot(
                null,
                name => name == ExternalPluginDiscovery.LegacyExternalPluginsPathEnvVar ? "/from-legacy" : null,
                isMacOs: false,
                homeDir: "/home/tester"));

        Assert.Equal(
            Path.Combine("/home/tester", "Library", "Application Support", "cubebuilder", "plugins"),
            ExternalPluginDiscovery.ResolvePluginsRoot(null, _ => null, isMacOs: true, homeDir: "/home/tester"));
    }

    [Fact]
    public void CaptureUniverse_DefaultOsFileSystem_UsesRelativePathsExcludesBuildDirsAndSkipsBinaries()
    {
        var rootFs = new OsFileSystem();
        var tempDir = rootFs.CreateTempDirectory("cubebuilder-universe-test-");
        var originalCwd = Directory.GetCurrentDirectory();
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "README.md"), "hello world\n");
            Directory.CreateDirectory(Path.Combine(tempDir, "src"));
            File.WriteAllText(Path.Combine(tempDir, "src", "App.cs"), "class App {}\n");

            // Excluded directories
            foreach (var excluded in new[] { ".git", "bin", "obj", "TestResults", "node_modules" })
            {
                Directory.CreateDirectory(Path.Combine(tempDir, excluded));
                File.WriteAllText(Path.Combine(tempDir, excluded, "ignored.txt"), "should not be captured");
            }

            // Binary file with NUL bytes
            File.WriteAllBytes(Path.Combine(tempDir, "logo.bin"), [0x89, 0x50, 0x4E, 0x47, 0x00, 0x01, 0x02]);

            // Test with default OsFileSystem() where _basePath == null
            Directory.SetCurrentDirectory(tempDir);
            var defaultOsFs = new OsFileSystem();
            var universe = ExternalSubcommandBase.CaptureUniverse(defaultOsFs);

            Assert.Equal(2, universe.Count);
            Assert.True(universe.ContainsKey("README.md"));
            Assert.True(universe.ContainsKey("src/App.cs"));
            Assert.Equal("hello world\n", universe["README.md"]);
            Assert.DoesNotContain(universe.Keys, k => k.StartsWith('/') || k.Contains("bin/") || k.Contains("obj/") || k.Contains(".git/") || k.Contains("TestResults/") || k.Contains("node_modules/"));
            Assert.False(universe.ContainsKey("logo.bin"));
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
            rootFs.DeleteDirectory(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ExternalPlugin_BindFlags_SupportsFloatAndStringArray()
    {
        var seenArgs = new List<string>();
        var runner = new DelegateExternalProcessRunner((_, stdin, _, _) =>
        {
            var req = ExternalPluginProtocol.DeserializeRequest(stdin);
            if (req.Command == "flags")
            {
                return new ExternalProcessResult(
                    0,
                    ExternalPluginProtocol.SerializeResponse(new PluginResponse
                    {
                        Command = "flags",
                        Flags =
                        [
                            new ExternalPluginFlag { Name = "ratio", Type = "float", Default = "0.5", Usage = "Ratio" },
                            new ExternalPluginFlag { Name = "tags", Type = "stringArray", Default = "a,b", Usage = "Tags" },
                            new ExternalPluginFlag { Name = "labels", Type = "stringSlice", Default = "", Usage = "Labels" }
                        ]
                    }),
                    string.Empty);
            }

            seenArgs.AddRange(req.Args);
            return new ExternalProcessResult(
                0,
                ExternalPluginProtocol.SerializeResponse(new PluginResponse { Command = req.Command }),
                string.Empty);
        });

        var plugin = new ExternalPlugin("types.io", new PluginVersion(1), "/plugins/types", processRunner: runner);
        var init = plugin.GetInitSubcommand();
        var flags = new PluginFlagSet();
        init.BindFlags(flags);

        Assert.Equal(PluginFlagType.Float, flags.Find("ratio")!.Type);
        Assert.Equal(PluginFlagType.StringArray, flags.Find("tags")!.Type);
        Assert.Equal(PluginFlagType.StringSlice, flags.Find("labels")!.Type);

        flags.SetValue("ratio", "1.75");
        flags.SetValue("tags", new[] { "x", "y" });
        flags.SetValue("labels", new[] { "env=prod" });

        init.Scaffold(new InMemoryFileSystem("/workspace"));

        Assert.Equal(["--ratio", "1.75", "--tags", "x", "--tags", "y", "--labels", "env=prod"], seenArgs);
    }

    [Fact]
    public void DefaultExternalProcessRunner_HandlesEarlyExitBrokenPipeAndTimeout()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var osFs = new OsFileSystem();
        var tempDir = osFs.CreateTempDirectory("cubebuilder-runner-test-");
        try
        {
            // 1. Script that exits immediately without reading stdin (broken pipe on large stdin)
            var earlyExitScript = Path.Combine(tempDir, "early-exit.sh");
            osFs.WriteAllText(earlyExitScript, "#!/bin/sh\nprintf 'ok'\nexit 0\n");
            osFs.SetExecutable(earlyExitScript);

            var runner = new DefaultExternalProcessRunner(TimeSpan.FromSeconds(5));
            var largeInput = new string('x', 512 * 1024);
            var earlyResult = runner.Run(earlyExitScript, largeInput);
            Assert.True(earlyResult.Succeeded);
            Assert.Equal("ok", earlyResult.StandardOutput);

            // 2. Script that sleeps past timeout -> killed and throws TimeoutException
            var hangScript = Path.Combine(tempDir, "hang.sh");
            osFs.WriteAllText(hangScript, "#!/bin/sh\nsleep 10\n");
            osFs.SetExecutable(hangScript);

            var shortRunner = new DefaultExternalProcessRunner(TimeSpan.FromMilliseconds(200));
            Assert.Throws<TimeoutException>(() => shortRunner.Run(hangScript, "{}"));
        }
        finally
        {
            osFs.DeleteDirectory(tempDir, recursive: true);
        }
    }

    [Fact]
    public void WorkspaceCapture_ExcludesSecretsAndEscapingLinks()
    {
        var fs = new InMemoryFileSystem();
        foreach (var name in new[] { ".env", ".env.local", "a/myKubeConfig.yaml", "b/secret.KEY", "tls.pem", "bundle.pfx" })
            fs.WriteAllText(name, "secret");
        fs.WriteAllText("config.yml", "ok");
        Assert.Equal("config.yml", Assert.Single(ExternalSubcommandBase.CaptureUniverse(fs)).Key);

        if (OperatingSystem.IsWindows()) return;
        var dir = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        var root = Path.Combine(dir, "workspace");
        Directory.CreateDirectory(root);
        try
        {
            var secret = Path.Combine(dir, "outside");
            File.WriteAllText(secret, "outside");
            File.CreateSymbolicLink(Path.Combine(root, "link"), secret);
            Directory.CreateSymbolicLink(Path.Combine(root, "loop"), dir);
            var os = new OsFileSystem(root);
            Assert.Empty(ExternalSubcommandBase.CaptureUniverse(os));
            var response = new PluginResponse { Universe = new() { ["first"] = "new", ["link"] = "must not write" } };
            Assert.Throws<InvalidOperationException>(() => RunResponse(os, ExternalPluginProtocol.SerializeResponse(response)));
            Assert.False(os.FileExists("first"));
            Assert.Equal("outside", File.ReadAllText(secret));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("{\"apiVersion\":\"v1alpha1\",\"universe\":null}")]
    [InlineData("{\"apiVersion\":\"v1alpha1\"}")]
    [InlineData("{\"apiVersion\":\"v1alpha1\",\"command\":\"edit\"}")]
    public void ValidResponse_NullOrOmittedUniverse_SucceedsWithoutModifyingFiles(string response)
    {
        var fs = new InMemoryFileSystem();
        fs.WriteAllText("first", "original");
        RunResponse(fs, response);
        Assert.Equal("original", fs.ReadAllText("first"));
        Assert.False(fs.FileExists("PROJECT"));
    }

    [Theory]
    [InlineData("{\"universe\":{\"first\":\"new\"}}")]
    [InlineData("{\"apiVersion\":\"other\",\"universe\":{\"first\":\"new\"}}")]
    [InlineData("{\"apiVersion\":\"v1alpha1\",\"universe\":[]}")]
    [InlineData("{\"apiVersion\":\"v1alpha1\",\"universe\":\"bad\"}")]
    [InlineData("{\"apiVersion\":\"v1alpha1\",\"universe\":{\"first\":\"new\",\"second\":null}}")]
    [InlineData("{\"apiVersion\":\"v1alpha1\",\"universe\":{\"first\":\"new\",\"./PROJECT\":\"invalid: [\"}}")]
    [InlineData("{\"apiVersion\":\"v1alpha1\",\"universe\":{\"first\":\"new\",\"../outside\":\"bad\"}}")]
    public void InvalidResponse_NeverWritesEarlierFiles(string response)
    {
        var fs = new InMemoryFileSystem();
        fs.WriteAllText("first", "original");
        Assert.NotNull(Record.Exception(() => RunResponse(fs, response)));
        Assert.Equal("original", fs.ReadAllText("first"));
        Assert.False(fs.FileExists("PROJECT"));
    }

    private static void RunResponse(IFileSystem fs, string json)
    {
        var runner = new DelegateExternalProcessRunner((_, _, _, _) => new ExternalProcessResult(0, json, ""));
        new ExternalPlugin("test", new PluginVersion(1), "test", processRunner: runner).GetEditSubcommand().Scaffold(fs);
    }

    [Fact]
    public void ProcessDeadline_CoversBlockedInputInheritedPipesAndCancellation()
    {
        if (OperatingSystem.IsWindows()) return;
        var runner = new DefaultExternalProcessRunner(TimeSpan.FromMilliseconds(150));
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Throws<TimeoutException>(() => runner.Run("/bin/sh", new string('x', 1024 * 1024), ["-c", "sleep 8"]));
        Assert.Throws<TimeoutException>(() => runner.Run("/bin/sh", "", ["-c", "sleep 8 & exit 0"]));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        Assert.ThrowsAny<OperationCanceledException>(() => new DefaultExternalProcessRunner().Run(
            "/bin/sh", "", ["-c", "sleep 8"], cancellationToken: cts.Token));
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void ProcessOutput_IsBounded()
    {
        if (!OperatingSystem.IsLinux()) return;
        var runner = new DefaultExternalProcessRunner(TimeSpan.FromSeconds(5));
        Assert.Throws<InvalidDataException>(() => runner.Run("/bin/sh", "", ["-c", "head -c 17000000 /dev/zero >&2"]));
    }
}
