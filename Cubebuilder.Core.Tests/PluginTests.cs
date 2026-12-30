using System.Text.Json;
using System.Text.Json.Nodes;
using Cubebuilder.Core.Config;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;
using KubeMachinery.FileSystem;
using KubeMachinery.Serialization;
using Xunit;

namespace Cubebuilder.Core.Tests;

public sealed class PluginTests
{
    private sealed class DummyPlugin(string name, PluginVersion version, params ProjectVersion[] supported) : IPlugin
    {
        public string Name { get; } = name;
        public PluginVersion Version { get; } = version;
        public IReadOnlyList<ProjectVersion> SupportedProjectVersions { get; } = supported;
    }

    [Fact]
    public void PluginVersion_ParseCompareCompatibilityAndValidate_BehavesCorrectly()
    {
        var v1 = PluginVersion.Parse("v1");
        var v1NoPrefix = PluginVersion.Parse("1");
        var v1Alpha = PluginVersion.Parse("v1-alpha");
        var v1Beta = PluginVersion.Parse("v1-beta");
        var v0 = PluginVersion.Parse("v0");
        var v2 = PluginVersion.Parse("v2");

        Assert.Equal(v1, v1NoPrefix);
        Assert.Equal("v1", v1.ToString());
        Assert.Equal("v1-alpha", v1Alpha.ToString());
        Assert.Equal("v1-beta", v1Beta.ToString());

        Assert.True(v1.IsStable);
        Assert.False(v0.IsStable);
        Assert.False(v1Alpha.IsStable);
        Assert.False(v1Beta.IsStable);

        Assert.True(v1Alpha < v1Beta);
        Assert.True(v1Beta < v1);
        Assert.True(v1 < v2);

        Assert.True(v1.CompatibleWith(v1NoPrefix));
        Assert.False(v1.CompatibleWith(v2));
        Assert.False(v1.CompatibleWith(v1Beta));
        Assert.True(v1Alpha.CompatibleWith(PluginVersion.Parse("v1-alpha")));

        v1.Validate();
        v0.Validate();

        Assert.Throws<FormatException>(() => PluginVersion.Parse(""));
        Assert.Throws<FormatException>(() => PluginVersion.Parse("v"));
        Assert.Throws<FormatException>(() => PluginVersion.Parse("-1"));
        Assert.Throws<FormatException>(() => PluginVersion.Parse("v1-delta"));
        Assert.Throws<InvalidOperationException>(() => new PluginVersion(-1).Validate());
    }

    [Fact]
    public void PluginKey_FormattingSplittingValidationAndShortName_BehavesCorrectly()
    {
        var p = new DummyPlugin("deploy-image.go.kubebuilder.io", PluginVersion.Parse("v1-alpha"), ProjectVersion.V3);
        Assert.Equal("deploy-image.go.kubebuilder.io/v1-alpha", PluginKey.KeyFor(p));
        Assert.Equal("csharp.cubebuilder.io/v1", PluginKey.Key("csharp.cubebuilder.io", PluginVersion.Parse("v1")));

        var (name, ver) = PluginKey.SplitKey("csharp.cubebuilder.io/v1");
        Assert.Equal("csharp.cubebuilder.io", name);
        Assert.Equal("v1", ver);

        var (nameOnly, emptyVer) = PluginKey.SplitKey("csharp");
        Assert.Equal("csharp", nameOnly);
        Assert.Equal("", emptyVer);

        Assert.Equal("deploy-image", PluginKey.GetShortName("deploy-image.go.kubebuilder.io/v1-alpha"));
        Assert.Equal("csharp", PluginKey.GetShortName("csharp.cubebuilder.io"));
        Assert.Equal("kustomize", PluginKey.GetShortName("kustomize"));

        PluginKey.ValidateName("csharp.cubebuilder.io");
        PluginKey.ValidateKey("csharp.cubebuilder.io/v1");
        PluginKey.ValidateKey("csharp.cubebuilder.io");
        PluginKey.Validate(p);

        Assert.Throws<ArgumentException>(() => PluginKey.ValidateName("BAD_NAME"));
        Assert.Throws<FormatException>(() => PluginKey.ValidateKey("csharp.cubebuilder.io/v-bad"));

        // Bundle key lookup for config
        var chain = new[] { "deploy-image.my-domain/v1-alpha", "kustomize.common.kubebuilder.io/v2" };
        Assert.Equal("deploy-image.my-domain/v1-alpha", PluginKey.GetPluginKeyForConfig(chain, p));
    }

    [Fact]
    public void PluginBundle_FlattensNestedBundlesAndIntersectsProjectVersions()
    {
        var v2 = new ProjectVersion(2);
        var v3 = ProjectVersion.V3;
        var v4 = new ProjectVersion(4);

        var p1 = new DummyPlugin("a.kubebuilder.io", PluginVersion.Parse("v1"), v2, v3);
        var p2 = new DummyPlugin("b.kubebuilder.io", PluginVersion.Parse("v1"), v3, v4);
        var p3 = new DummyPlugin("c.kubebuilder.io", PluginVersion.Parse("v1"), v3);

        var inner = new PluginBundle("inner.kubebuilder.io", PluginVersion.Parse("v1"), [p1, p2], "Inner bundle");
        Assert.Equal([v3], inner.SupportedProjectVersions);
        Assert.Equal(2, inner.Plugins.Count);

        var outer = new PluginBundle(
            "outer.kubebuilder.io",
            PluginVersion.Parse("v1"),
            [inner, p3],
            description: "Outer bundle",
            deprecationWarning: "Use v2");

        Assert.Equal(3, outer.Plugins.Count);
        Assert.DoesNotContain(outer.Plugins, pl => pl is IBundle);
        Assert.Equal([v3], outer.SupportedProjectVersions);
        Assert.Equal("Outer bundle", outer.Description);
        Assert.Equal("Use v2", outer.DeprecationWarning);

        // No common project version fails
        var incompatible = new DummyPlugin("d.kubebuilder.io", PluginVersion.Parse("v1"), new ProjectVersion(5));
        Assert.Throws<InvalidOperationException>(() =>
            new PluginBundle("bad.kubebuilder.io", PluginVersion.Parse("v1"), [p1, incompatible]));
    }

    [Fact]
    public void PluginFilter_FilteringAndResolution_BehavesCorrectly()
    {
        var v2 = new ProjectVersion(2);
        var v3 = ProjectVersion.V3;

        var csharpV1 = new DummyPlugin("csharp.cubebuilder.io", PluginVersion.Parse("v1"), v3);
        var csharpV2 = new DummyPlugin("csharp.cubebuilder.io", PluginVersion.Parse("v2"), v3);
        var kustomize = new DummyPlugin("kustomize.common.kubebuilder.io", PluginVersion.Parse("v2"), v2, v3);
        var legacy = new DummyPlugin("legacy.kubebuilder.io", PluginVersion.Parse("v1"), v2);

        var all = new IPlugin[] { csharpV1, csharpV2, kustomize, legacy };

        Assert.Equal(3, PluginFilter.FilterPluginsByProjectVersion(all, v3).Count);
        Assert.Equal(2, PluginFilter.FilterPluginsByKey(all, "csharp").Count);
        Assert.Single(PluginFilter.FilterPluginsByKey(all, "csharp/v1"));

        var resolved = PluginFilter.ResolvePlugins(all, ["csharp/v1", "kustomize"], v3);
        Assert.Equal([csharpV1, kustomize], resolved);

        // Ambiguous resolution fails
        Assert.Throws<InvalidOperationException>(() => PluginFilter.ResolvePlugins(all, ["csharp"], v3));

        // Missing plugin mentions unstable hint when alpha/beta key requested
        var ex = Assert.Throws<InvalidOperationException>(() => PluginFilter.ResolvePlugins(all, ["helm/v2-alpha"], v3));
        Assert.Contains("unstable", ex.Message);

        // Incompatible project versions across resolved plugins fails when projectVersion is omitted
        Assert.Throws<InvalidOperationException>(() => PluginFilter.ResolvePlugins(all, ["csharp/v1", "legacy/v1"]));
    }

    [Fact]
    public void PluginFlagSet_SupportsAllTypesAliasesDefaultsAndCallbacks()
    {
        var flags = new PluginFlagSet();
        string? observedDomain = null;

        flags.AddString("domain", "my.domain", "Domain for groups", shortAlias: "d", onSet: v => observedDomain = v);
        flags.AddBool("namespaced", false, "Namespaced scope", shortAlias: "n");
        flags.AddInt("replicas", 1, "Replica count", shortAlias: "r");
        flags.AddStringSlice("plugins", ["csharp/v1"], "Plugin chain", shortAlias: "p");

        Assert.True(flags.TryGet<string>("domain", out var defaultDomain));
        Assert.Equal("my.domain", defaultDomain);
        Assert.False(flags.Find("domain")!.IsSet);

        flags.SetValue("d", "acme.io");
        Assert.Equal("acme.io", observedDomain);
        Assert.True(flags.Find("domain")!.IsSet);
        Assert.Equal("acme.io", flags.Get<string>("domain"));

        flags.SetValue("n", "true");
        Assert.True(flags.Get<bool>("namespaced"));

        flags.SetValue("replicas", "3");
        Assert.Equal(3, flags.Get<int>("r"));

        flags.SetValue("plugins", "csharp/v1, kustomize/v2");
        Assert.Equal(["csharp/v1", "kustomize/v2"], flags.Get<string[]>("p"));

        Assert.False(flags.TryGet<string>("unknown", out _));
        Assert.Throws<KeyNotFoundException>(() => flags.SetValue("unknown", "x"));
        Assert.Throws<ArgumentException>(() => flags.AddString("domain"));
        Assert.Throws<ArgumentException>(() => flags.AddString("other", shortAlias: "d"));
    }

    [Fact]
    public async Task PluginUtil_FileHelpersRandomNameAndCommandExecution_BehavesCorrectly()
    {
        var fs = new InMemoryFileSystem();
        fs.WriteAllText("sample.yaml", """
            resources:
            # - webhook
            # - certmanager
            name: foo
            alias: foo
            """);

        Assert.True(PluginUtil.HasFileContentWith(fs, "sample.yaml", "resources:"));
        Assert.False(PluginUtil.HasFileContentWith(fs, "sample.yaml", "missing"));

        PluginUtil.UncommentCode(fs, "sample.yaml", "# - webhook\n# - certmanager", "# ");
        Assert.Contains("- webhook\n- certmanager", fs.ReadAllText("sample.yaml"));

        PluginUtil.CommentCode(fs, "sample.yaml", "- certmanager", "# ");
        Assert.Contains("# - certmanager", fs.ReadAllText("sample.yaml"));

        PluginUtil.InsertCodeIfNotExist(fs, "sample.yaml", "- webhook", "\n- metrics");
        PluginUtil.InsertCodeIfNotExist(fs, "sample.yaml", "- webhook", "\n- metrics"); // idempotent
        var contentAfterInsert = fs.ReadAllText("sample.yaml");
        Assert.Equal(1, contentAfterInsert.Split("- metrics").Length - 1);

        PluginUtil.ReplaceOnce(fs, "sample.yaml", "foo", "bar");
        var afterReplaceOnce = fs.ReadAllText("sample.yaml");
        Assert.Contains("name: bar", afterReplaceOnce);
        Assert.Contains("alias: foo", afterReplaceOnce);

        PluginUtil.ReplaceInFile(fs, "sample.yaml", "foo", "baz");
        Assert.Contains("alias: baz", fs.ReadAllText("sample.yaml"));

        PluginUtil.AppendCodeIfNotExist(fs, "sample.yaml", "\n# footer");
        PluginUtil.AppendCodeIfNotExist(fs, "sample.yaml", "\n# footer");
        Assert.Equal(1, fs.ReadAllText("sample.yaml").Split("# footer").Length - 1);

        PluginUtil.ReplaceRegexInFile(fs, "sample.yaml", @"name:\s+\w+", "name: regex-replaced");
        Assert.Contains("name: regex-replaced", fs.ReadAllText("sample.yaml"));

        var suffix = PluginUtil.GetRandomName(6);
        Assert.Equal(6, suffix.Length);
        Assert.All(suffix, c => Assert.InRange(c, 'a', 'z'));

        var result = await PluginUtil.RunCommandAsync("echo", ["cubebuilder-core-ok"]);
        result.EnsureSuccess("echo");
        Assert.Contains("cubebuilder-core-ok", result.StandardOutput);
    }

    [Fact]
    public void ExternalPluginProtocol_JsonRoundTripAndUniverseSync_BehavesCorrectly()
    {
        var fs = new InMemoryFileSystem();
        fs.WriteAllText("PROJECT", "version: \"3\"\n");

        var request = new PluginRequest
        {
            ApiVersion = ExternalPluginProtocol.ApiVersionV1Alpha1,
            Command = "init",
            Args = ["--domain", "acme.io"],
            PluginChain = ["sample.external.io/v1"],
            Universe = PluginUniverse.LoadFrom(fs, ["PROJECT"]),
            Config = new Dictionary<string, JsonNode?>
            {
                ["domain"] = JsonValue.Create("acme.io"),
                ["version"] = JsonValue.Create("3")
            }
        };

        var reqJson = ExternalPluginProtocol.SerializeRequest(request);
        var parsedReq = ExternalPluginProtocol.DeserializeRequest(reqJson);
        Assert.Equal("v1alpha1", parsedReq.ApiVersion);
        Assert.Equal("init", parsedReq.Command);
        Assert.Equal(["--domain", "acme.io"], parsedReq.Args);
        Assert.Equal("version: \"3\"\n", parsedReq.Universe["PROJECT"]);
        Assert.Equal("acme.io", parsedReq.Config!["domain"]!.GetValue<string>());

        var response = new PluginResponse
        {
            ApiVersion = ExternalPluginProtocol.ApiVersionV1Alpha1,
            Command = "init",
            Metadata = new SubcommandMetadata("Initialize sample plugin", "cubebuilder init --plugins sample/v1"),
            Universe = new PluginUniverse { ["README.md"] = "# Hello\n" },
            Error = true,
            ErrorMsgs = ["validation warning"],
            Errors = [new PluginError { Code = "E_WARN", Message = "validation warning", Detail = "field X" }],
            Flags = [new ExternalPluginFlag { Name = "custom", Type = "string", Default = "abc", Usage = "Custom flag" }]
        };

        var respJson = ExternalPluginProtocol.SerializeResponse(response);
        var parsedResp = ExternalPluginProtocol.DeserializeResponse(respJson);

        Assert.Equal("v1alpha1", parsedResp.ApiVersion);
        Assert.Equal("init", parsedResp.Command);
        Assert.Equal("Initialize sample plugin", parsedResp.Metadata!.Description);
        Assert.Equal("# Hello\n", parsedResp.Universe["README.md"]);
        Assert.True(parsedResp.Error);
        Assert.Equal(["validation warning"], parsedResp.ErrorMsgs);
        Assert.Single(parsedResp.Errors!);
        Assert.Equal("E_WARN", parsedResp.Errors![0].Code);
        Assert.Single(parsedResp.Flags!);
        Assert.Equal("custom", parsedResp.Flags![0].Name);

        parsedResp.Universe.ApplyTo(fs);
        Assert.Equal("# Hello\n", fs.ReadAllText("README.md"));
    }

    [Theory]
    [InlineData("/etc/passwd")]
    [InlineData("../escape.txt")]
    [InlineData("sub/../../escape.txt")]
    [InlineData("C:/Windows/win.ini")]
    public void PluginUniverse_ApplyTo_RejectsPathTraversalAtomically(string maliciousPath)
    {
        var fs = new InMemoryFileSystem();
        var universe = new PluginUniverse
        {
            ["safe/file.txt"] = "ok",
            [maliciousPath] = "pwned"
        };

        Assert.Throws<InvalidOperationException>(() => universe.ApplyTo(fs));
        Assert.False(fs.FileExists("safe/file.txt"));
    }

    [Fact]
    public void PluginUniverse_ApplyTo_NormalizesValidRelativePaths()
    {
        var fs = new InMemoryFileSystem();
        var universe = new PluginUniverse
        {
            [@"./dir\nested\..\clean.txt"] = "hello"
        };

        universe.ApplyTo(fs);
        Assert.Equal("hello", fs.ReadAllText("dir/clean.txt"));
    }

    [Fact]
    public async Task PluginUtil_RunCommandAsync_HighVolumeStdoutExactOutputAndCancellation()
    {
        // High-volume output (> 128 KB) without truncation or deadlock
        const int lineCount = 4000;
        var highVol = await PluginUtil.RunCommandAsync(
            "sh",
            ["-c", $"i=0; while [ $i -lt {lineCount} ]; do printf 'line-%04d-xxxxxxxxxxxxxxxxxxxxxxxx\\n' $i; i=$((i+1)); done"]);
        highVol.EnsureSuccess("high-volume");
        var lines = highVol.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(lineCount, lines.Length);
        Assert.Equal("line-0000-xxxxxxxxxxxxxxxxxxxxxxxx", lines[0]);
        Assert.Equal($"line-{lineCount - 1:D4}-xxxxxxxxxxxxxxxxxxxxxxxx", lines[^1]);

        // Exact stdout without spurious trailing newline
        var exact = await PluginUtil.RunCommandAsync("sh", ["-c", "printf 'exact-no-nl'"]);
        exact.EnsureSuccess("printf");
        Assert.Equal("exact-no-nl", exact.StandardOutput);

        // Cancellation kills child process promptly
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PluginUtil.RunCommandAsync("sh", ["-c", "sleep 30"], cancellationToken: cts.Token));
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Cancellation took too long: {sw.Elapsed}");
    }

    [Fact]
    public void PluginUtil_RejectsEmptyTargetAndHandlesCrLfCleanly()
    {
        var fs = new InMemoryFileSystem();
        fs.WriteAllText("crlf.yaml", "resources:\r\n# - webhook\r\n# - certmanager\r\n");

        Assert.Throws<ArgumentException>(() => PluginUtil.InsertCode(fs, "crlf.yaml", "", "code"));
        Assert.Throws<ArgumentException>(() => PluginUtil.InsertCodeIfNotExist(fs, "crlf.yaml", "", "code"));

        PluginUtil.UncommentCode(fs, "crlf.yaml", "# - webhook\n# - certmanager", "# ");
        Assert.Equal("resources:\r\n- webhook\r\n- certmanager\r\n", fs.ReadAllText("crlf.yaml"));

        PluginUtil.CommentCode(fs, "crlf.yaml", "- certmanager", "# ");
        Assert.Equal("resources:\r\n- webhook\r\n# - certmanager\r\n", fs.ReadAllText("crlf.yaml"));

        PluginUtil.InsertCodeIfNotExist(fs, "crlf.yaml", "- webhook", "\n- metrics");
        PluginUtil.InsertCodeIfNotExist(fs, "crlf.yaml", "- webhook", "\n- metrics"); // idempotent on CRLF
        Assert.Equal("resources:\r\n- webhook\r\n- metrics\r\n# - certmanager\r\n", fs.ReadAllText("crlf.yaml"));
    }

    [Fact]
    public void PluginFlagSet_SupportsFloatRejectsCrossCollisionsInvalidNamesAndClonesArrays()
    {
        var flags = new PluginFlagSet();
        double? observedRatio = null;

        flags.AddFloat("ratio", 0.5, "Sampling ratio", shortAlias: "t", onSet: v => observedRatio = v);
        Assert.Equal(0.5, flags.Get<double>("ratio"));

        flags.SetValue("t", "1.75");
        Assert.Equal(1.75, observedRatio);
        Assert.Equal(1.75, flags.Get<double>("ratio"));
        Assert.Throws<FormatException>(() => flags.SetValue("ratio", "not-a-float"));

        // Reject names or aliases empty after trimming dashes
        Assert.Throws<ArgumentException>(() => flags.AddString("---"));
        Assert.Throws<ArgumentException>(() => flags.AddString("valid", shortAlias: "--"));

        // Reject cross-collisions between names and aliases
        Assert.Throws<ArgumentException>(() => flags.AddString("t")); // collides with existing alias 't'
        Assert.Throws<ArgumentException>(() => flags.AddString("other", shortAlias: "ratio")); // collides with existing name 'ratio'
        Assert.Throws<ArgumentException>(() => flags.AddString("same", shortAlias: "same")); // collides with own name

        // Defensive string[] cloning on registration, DefaultValue, Value, Get, and SetValue
        var inputDefault = new[] { "a", "b" };
        var arrFlag = flags.AddStringArray("items", inputDefault);
        inputDefault[0] = "mutated-default";
        Assert.Equal(["a", "b"], flags.Get<string[]>("items"));

        var retrievedDefault = (string[])arrFlag.DefaultValue!;
        retrievedDefault[0] = "mutated-prop";
        Assert.Equal(["a", "b"], (string[])arrFlag.DefaultValue!);

        var retrievedValue = flags.Get<string[]>("items");
        retrievedValue[0] = "mutated-val";
        Assert.Equal(["a", "b"], flags.Get<string[]>("items"));
    }

    [Fact]
    public void ExternalPluginProtocol_DeserializesUpstreamGoPascalCaseAndOmitsEmptyErrorCode()
    {
        const string upstreamGoResponseJson = """
            {
              "apiVersion": "v1alpha1",
              "command": "flags",
              "metadata": {
                "Description": "Upstream Go plugin",
                "Examples": "kubebuilder init --plugins ext/v1"
              },
              "universe": {},
              "flags": [
                {
                  "Name": "ratio",
                  "Type": "float",
                  "Default": "0.25",
                  "Usage": "Sampling ratio"
                }
              ]
            }
            """;

        var resp = ExternalPluginProtocol.DeserializeResponse(upstreamGoResponseJson);
        Assert.NotNull(resp.Metadata);
        Assert.Equal("Upstream Go plugin", resp.Metadata!.Description);
        Assert.Equal("kubebuilder init --plugins ext/v1", resp.Metadata.Examples);
        Assert.NotNull(resp.Flags);
        Assert.Single(resp.Flags!);
        Assert.Equal("ratio", resp.Flags![0].Name);
        Assert.Equal("float", resp.Flags[0].Type);
        Assert.Equal("0.25", resp.Flags[0].Default);
        Assert.Equal("Sampling ratio", resp.Flags[0].Usage);

        // PluginError omits empty Code in JSON
        var errResp = new PluginResponse
        {
            Command = "init",
            Error = true,
            Errors = [new PluginError { Code = "", Message = "failed" }]
        };
        var errJson = ExternalPluginProtocol.SerializeResponse(errResp);
        Assert.DoesNotContain("\"code\"", errJson);
    }

    [Fact]
    public void PluginFilter_EnforcesDotBoundaryValidatesZeroProjectVersionAndChecksSinglePluginVersions()
    {
        var goPlugin = new DummyPlugin("go.kubebuilder.io", PluginVersion.Parse("v4"), ProjectVersion.V3);
        var golangPlugin = new DummyPlugin("golang.example.com", PluginVersion.Parse("v4"), ProjectVersion.V3);
        var goExtraPlugin = new DummyPlugin("go-extra.kubebuilder.io", PluginVersion.Parse("v4"), ProjectVersion.V3);
        var noVersionsPlugin = new DummyPlugin("broken.example.com", PluginVersion.Parse("v1"));

        var all = new IPlugin[] { goPlugin, golangPlugin, goExtraPlugin, noVersionsPlugin };

        // Dot boundary: "go" matches only "go.kubebuilder.io", NOT "golang.example.com" or "go-extra.kubebuilder.io"
        var goMatches = PluginFilter.FilterPluginsByKey(all, "go");
        Assert.Equal([goPlugin], goMatches);

        // Invalid ProjectVersion(0) is validated and rejected instead of silently ignored
        Assert.Throws<InvalidOperationException>(() =>
            PluginFilter.ResolvePlugins(all, ["go/v4"], new ProjectVersion(0)));

        // Single resolved plugin with no supported project versions throws when projectVersion is omitted
        Assert.Throws<InvalidOperationException>(() =>
            PluginFilter.ResolvePlugins(all, ["broken.example.com/v1"]));
    }

    private sealed class CustomNestedBundle(string name, PluginVersion version, IReadOnlyList<IPlugin> plugins, params ProjectVersion[] supported) : IBundle
    {
        public string Name { get; } = name;
        public PluginVersion Version { get; } = version;
        public IReadOnlyList<IPlugin> Plugins { get; } = plugins;
        public IReadOnlyList<ProjectVersion> SupportedProjectVersions { get; } = supported;
    }

    [Fact]
    public void PluginBundle_ValidatesInputsAndRecursivelyFlattensDeepBundles()
    {
        var p1 = new DummyPlugin("a.kubebuilder.io", PluginVersion.Parse("v1"), ProjectVersion.V3);
        var p2 = new DummyPlugin("b.kubebuilder.io", PluginVersion.Parse("v1"), ProjectVersion.V3);
        var p3 = new DummyPlugin("c.kubebuilder.io", PluginVersion.Parse("v1"), ProjectVersion.V3);

        // 3-level nested custom IBundle
        var level1 = new CustomNestedBundle("l1.kubebuilder.io", PluginVersion.Parse("v1"), [p1], ProjectVersion.V3);
        var level2 = new CustomNestedBundle("l2.kubebuilder.io", PluginVersion.Parse("v1"), [level1, p2], ProjectVersion.V3);
        var outer = new PluginBundle("outer.kubebuilder.io", PluginVersion.Parse("v1"), [level2, p3]);

        Assert.Equal([p1, p2, p3], outer.Plugins);
        Assert.DoesNotContain(outer.Plugins, p => p is IBundle);

        // Rejects invalid name, invalid version, and null plugin elements
        Assert.Throws<ArgumentException>(() => new PluginBundle("BAD_NAME", PluginVersion.Parse("v1"), [p1]));
        Assert.Throws<InvalidOperationException>(() => new PluginBundle("ok.io", new PluginVersion(-1), [p1]));
        Assert.Throws<ArgumentException>(() => new PluginBundle("ok.io", PluginVersion.Parse("v1"), [p1, null!]));
    }

    [Theory]
    [InlineData("csharp.cubebuilder.io/")]
    [InlineData("/v1")]
    [InlineData("a/b/c")]
    public void PluginKey_RejectsMalformedSeparators(string key)
    {
        Assert.Throws<ArgumentException>(() => PluginKey.SplitKey(key));
        Assert.Throws<ArgumentException>(() => PluginKey.ValidateKey(key));
    }

    [Theory]
    [InlineData("v01")]
    [InlineData("01-beta")]
    [InlineData("v1-alpha01")]
    public void PluginVersion_RejectsLeadingZeros(string version)
    {
        Assert.False(PluginVersion.TryParse(version, out _));
        Assert.Throws<FormatException>(() => PluginVersion.Parse(version));
    }

    [Theory]
    [InlineData("\n", "\r\n")]
    [InlineData("\r\n", "\n")]
    public void PluginUtil_MultilineMatchesAndReplacementsPreserveFileEndings(string eol, string patternEol)
    {
        var fs = new InMemoryFileSystem();
        const string path = "source.txt";
        string Lines(params string[] lines) => string.Join(eol, lines);
        fs.WriteAllText(path, Lines("a", "b", "a", "b"));
        Assert.True(PluginUtil.HasFileContentWith(fs, path, "a" + patternEol + "b"));
        PluginUtil.ReplaceInFile(fs, path, "a" + patternEol + "b", "c" + patternEol + "d");
        Assert.Equal(Lines("c", "d", "c", "d"), fs.ReadAllText(path));
        PluginUtil.ReplaceOnce(fs, path, "c" + patternEol + "d", "x" + patternEol + "y");
        Assert.Equal(Lines("x", "y", "c", "d"), fs.ReadAllText(path));
        PluginUtil.ReplaceRegexInFile(fs, path, "(y)" + patternEol + "c", "z" + patternEol + "$1");
        Assert.Equal(Lines("x", "z", "y", "d"), fs.ReadAllText(path));
    }

    [Theory]
    [InlineData("""{"apiVersion":"v1alpha1","command":"metadata","metadata":{"Description":"Go plugin","Examples":""},"universe":null}""")]
    [InlineData("""{"apiVersion":"v1alpha1","command":"flags","universe":null,"flags":null,"errorMsgs":null,"errors":null,"extraFields":null}""")]
    [InlineData("""{"apiVersion":"v1alpha1","command":"init"}""")]
    [InlineData("""{"apiVersion":null,"command":null,"metadata":null,"flags":[{"Name":"flag1","Type":null,"Default":null,"Usage":null},{"Name":"flag2","Type":"bool","Default":"true","Usage":"Second"}],"errors":[{"code":"E1","message":null},{"message":"Second error"}],"errorMsgs":["e1","e2"],"extraFields":{"goNil":null},"universe":null}""")]
    public void ExternalPluginProtocol_HandlesNullUniverseFlagsAndExtraFieldsUnderAotJsonTypeInfo(string json)
    {
        var viaProtocol = ExternalPluginProtocol.DeserializeResponse(json);
        Assert.NotNull(viaProtocol.Universe);
        Assert.Empty(viaProtocol.Universe);
        Assert.NotNull(viaProtocol.ApiVersion);
        Assert.NotNull(viaProtocol.Command);

        // Exercise the source-generated JsonTypeInfo<PluginResponse> directly (zero reflection fallback).
        var responseTypeInfo = KubeJsonSerializer.GetTypeInfo<PluginResponse>();
        var viaAotTypeInfo = JsonSerializer.Deserialize(json, responseTypeInfo);
        Assert.NotNull(viaAotTypeInfo);
        Assert.NotNull(viaAotTypeInfo!.Universe);
        Assert.Empty(viaAotTypeInfo.Universe);

        if (viaAotTypeInfo.Flags is { Count: > 0 })
        {
            Assert.Equal("flag1", viaAotTypeInfo.Flags[0].Name);
            Assert.Equal("string", viaAotTypeInfo.Flags[0].Type);
            Assert.Equal(string.Empty, viaAotTypeInfo.Flags[0].Default);
            Assert.Equal(string.Empty, viaAotTypeInfo.Flags[0].Usage);
        }
    }

    [Fact]
    public void ExternalPluginProtocol_RequestHandlesNullUniverseArgsAndOptionalCollectionsUnderAotJsonTypeInfo()
    {
        const string goRequestJson = """
            {
              "apiVersion": "v1alpha1",
              "args": null,
              "command": "flags",
              "universe": null,
              "pluginChain": null,
              "config": null,
              "extraFields": null
            }
            """;

        var req = ExternalPluginProtocol.DeserializeRequest(goRequestJson);
        Assert.Equal("v1alpha1", req.ApiVersion);
        Assert.Equal("flags", req.Command);
        Assert.NotNull(req.Args);
        Assert.Empty(req.Args);
        Assert.NotNull(req.Universe);
        Assert.Empty(req.Universe);
        Assert.Null(req.PluginChain);
        Assert.Null(req.Config);

        var reqViaTypeInfo = JsonSerializer.Deserialize(goRequestJson, KubeJsonSerializer.GetTypeInfo<PluginRequest>());
        Assert.NotNull(reqViaTypeInfo);
        Assert.NotNull(reqViaTypeInfo!.Args);
        Assert.Empty(reqViaTypeInfo.Args);
        Assert.NotNull(reqViaTypeInfo.Universe);
        Assert.Empty(reqViaTypeInfo.Universe);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"apiVersion":"v1alpha1","command":"init","universe":[]}""")]
    [InlineData("""{"apiVersion":"v1alpha1","command":"init","universe":123}""")]
    [InlineData("""{"apiVersion":"v1alpha1","command":"init","universe":"str"}""")]
    [InlineData("""{"apiVersion":"v1alpha1","command":"init","universe":true}""")]
    [InlineData("""{"apiVersion":"v1alpha1","command":"init","universe":{"a":123}}""")]
    [InlineData("""{"apiVersion":"v1alpha1","command":"init","universe":{"a":true}}""")]
    [InlineData("""{"apiVersion":"v1alpha1","command":"init","universe":{"a":null}}""")]
    [InlineData("""{"apiVersion":"v1alpha1","command":"init","universe":{"a":[]}}""")]
    [InlineData("""{"apiVersion":"v1alpha1","command":"init","universe":{"a":{}}}""")]
    [InlineData("""{"apiVersion":"v1alpha1","command":"flags","universe":null,"flags":123}""")]
    [InlineData("""{"apiVersion":"v1alpha1","command":"flags","universe":null,"flags":{}}""")]
    [InlineData("""{"apiVersion":"v1alpha1","command":"flags","universe":null,"flags":[null]}""")]
    [InlineData("""{"apiVersion":"v1alpha1","command":"init","universe":null,"errorMsgs":[null]}""")]
    [InlineData("""{"apiVersion":"v1alpha1","command":"init","universe":null,"errors":[null]}""")]
    public void ExternalPluginProtocol_RejectsMalformedUniverseAndCollectionTokensWithJsonException(string malformedJson)
    {
        Assert.Throws<JsonException>(() => ExternalPluginProtocol.DeserializeResponse(malformedJson));

        if (malformedJson != "null")
        {
            var responseTypeInfo = KubeJsonSerializer.GetTypeInfo<PluginResponse>();
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(malformedJson, responseTypeInfo));
        }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"apiVersion":"v1alpha1","command":"init","args":123,"universe":null}""")]
    [InlineData("""{"apiVersion":"v1alpha1","command":"init","args":[123],"universe":null}""")]
    [InlineData("""{"apiVersion":"v1alpha1","command":"init","args":[null],"universe":null}""")]
    [InlineData("""{"apiVersion":"v1alpha1","command":"init","args":[],"universe":[]}""")]
    [InlineData("""{"apiVersion":"v1alpha1","command":"init","args":[],"universe":{"PROJECT":42}}""")]
    public void ExternalPluginProtocol_RequestRejectsMalformedTokensWithJsonException(string malformedRequestJson)
    {
        Assert.Throws<JsonException>(() => ExternalPluginProtocol.DeserializeRequest(malformedRequestJson));
    }

    [Fact]
    public void PluginFilter_And_PluginKey_ResolveUpstreamKubebuilderAliasesWhilePreservingCanonicalKeys()
    {
        var v3 = ProjectVersion.V3;
        var csharpBundle = new DummyPlugin("csharp.cubebuilder.io", PluginVersion.Parse("v1"), v3);
        var baseCsharp = new DummyPlugin("base.csharp.cubebuilder.io", PluginVersion.Parse("v1"), v3);
        var kustomize = new DummyPlugin("kustomize.common.cubebuilder.io", PluginVersion.Parse("v2"), v3);
        var deployImage = new DummyPlugin("deploy-image.csharp.cubebuilder.io", PluginVersion.Parse("v1-alpha"), v3);
        var helm = new DummyPlugin("helm.cubebuilder.io", PluginVersion.Parse("v2-alpha"), v3);
        var grafana = new DummyPlugin("grafana.cubebuilder.io", PluginVersion.Parse("v1-alpha"), v3);
        var autoUpdate = new DummyPlugin("autoupdate.cubebuilder.io", PluginVersion.Parse("v1-alpha"), v3);

        var registered = new IPlugin[]
        {
            csharpBundle,
            baseCsharp,
            kustomize,
            deployImage,
            helm,
            grafana,
            autoUpdate
        };

        // Upstream *.kubebuilder.io keys resolve cleanly to registered *.cubebuilder.io plugins
        Assert.Equal([kustomize], PluginFilter.ResolvePlugins(registered, ["kustomize.common.kubebuilder.io/v2"], v3));
        Assert.Equal([helm], PluginFilter.ResolvePlugins(registered, ["helm.kubebuilder.io/v2-alpha"], v3));
        Assert.Equal([grafana], PluginFilter.ResolvePlugins(registered, ["grafana.kubebuilder.io/v1-alpha"], v3));
        Assert.Equal([autoUpdate], PluginFilter.ResolvePlugins(registered, ["autoupdate.kubebuilder.io/v1-alpha"], v3));
        Assert.Equal([deployImage], PluginFilter.ResolvePlugins(registered, ["deploy-image.go.kubebuilder.io/v1-alpha"], v3));
        Assert.Equal([deployImage], PluginFilter.ResolvePlugins(registered, ["deploy-image.csharp.kubebuilder.io/v1-alpha"], v3));
        Assert.Equal([baseCsharp], PluginFilter.ResolvePlugins(registered, ["base.kubebuilder.io/v1"], v3));
        Assert.Equal([baseCsharp], PluginFilter.ResolvePlugins(registered, ["base.kubebuilder.io"], v3));
        Assert.Equal([baseCsharp], PluginFilter.ResolvePlugins(registered, ["base.csharp.kubebuilder.io/v1"], v3));

        // Canonical keys on resolved plugins remain untouched (*.cubebuilder.io) for writing layout & plugins entries
        var resolvedLayout = PluginFilter.ResolvePlugins(
            registered,
            ["kustomize.common.kubebuilder.io/v2", "base.kubebuilder.io/v1"],
            v3);
        Assert.Equal(
            ["kustomize.common.cubebuilder.io/v2", "base.csharp.cubebuilder.io/v1"],
            resolvedLayout.Select(PluginKey.KeyFor).ToArray());

        // GetPluginKeyForConfig preserves canonical key when chain contains upstream alias,
        // while still honoring third-party custom wrapper bundles.
        var upstreamChain = new[] { "kustomize.common.kubebuilder.io/v2", "grafana.kubebuilder.io/v1-alpha", "deploy-image.go.kubebuilder.io/v1-alpha" };
        Assert.Equal("grafana.cubebuilder.io/v1-alpha", PluginKey.GetPluginKeyForConfig(upstreamChain, grafana));
        Assert.Equal("deploy-image.csharp.cubebuilder.io/v1-alpha", PluginKey.GetPluginKeyForConfig(upstreamChain, deployImage));

        var customBundleChain = new[] { "grafana.acme.io/v1-alpha" };
        Assert.Equal("grafana.acme.io/v1-alpha", PluginKey.GetPluginKeyForConfig(customBundleChain, grafana));

        // When both an external *.kubebuilder.io plugin and built-in *.cubebuilder.io plugin exist, direct matches win unambiguously
        var externalHelm = new DummyPlugin("helm.kubebuilder.io", PluginVersion.Parse("v2-alpha"), v3);
        var withExternal = registered.Append(externalHelm).ToArray();
        Assert.Equal([externalHelm], PluginFilter.ResolvePlugins(withExternal, ["helm.kubebuilder.io/v2-alpha"], v3));
        Assert.Equal([helm], PluginFilter.ResolvePlugins(withExternal, ["helm.cubebuilder.io/v2-alpha"], v3));

        // Disabling alias matching restricts resolution to direct name/prefix matches
        Assert.Empty(PluginFilter.FilterPluginsByKey(registered, "helm.kubebuilder.io/v2-alpha", includeAliases: false));
        Assert.False(PluginFilter.MatchesKey(helm, "helm.kubebuilder.io/v2-alpha", includeAliases: false));
        Assert.True(PluginFilter.MatchesKey(helm, "helm.kubebuilder.io/v2-alpha", includeAliases: true));

        // Domain conversion, alias inspection, and PROJECT plugins config-key lookup helpers
        Assert.True(PluginKey.TrySwapPluginDomain("helm.kubebuilder.io/v2-alpha", out var swappedToCube));
        Assert.Equal("helm.cubebuilder.io/v2-alpha", swappedToCube);
        Assert.True(PluginKey.TrySwapPluginDomain("helm.cubebuilder.io/v2-alpha", out var swappedToKube));
        Assert.Equal("helm.kubebuilder.io/v2-alpha", swappedToKube);
        Assert.False(PluginKey.TrySwapPluginDomain("foo.notkubebuilder.io/v1", out var unchanged));
        Assert.Equal("foo.notkubebuilder.io/v1", unchanged);

        Assert.Equal("kustomize.common.cubebuilder.io/v2", PluginKey.ToCubebuilderDomain("kustomize.common.kubebuilder.io/v2"));
        Assert.Equal("kustomize.common.kubebuilder.io/v2", PluginKey.ToKubebuilderDomain("kustomize.common.cubebuilder.io/v2"));
        Assert.True(PluginKey.AreAliases("deploy-image.go.kubebuilder.io/v1-alpha", "deploy-image.csharp.cubebuilder.io/v1-alpha"));
        Assert.False(PluginKey.AreAliases("deploy-image.go.kubebuilder.io/v1-alpha", "deploy-image.csharp.cubebuilder.io/v2-alpha"));

        var upstreamConfigKeys = new[] { "helm.kubebuilder.io/v2-alpha", "deploy-image.go.kubebuilder.io/v1-alpha" };
        Assert.True(PluginKey.TryResolveConfigKey(upstreamConfigKeys, helm, out var resolvedHelmKey));
        Assert.Equal("helm.kubebuilder.io/v2-alpha", resolvedHelmKey);
        Assert.True(PluginKey.TryResolveConfigKey(upstreamConfigKeys, deployImage, out var resolvedDeployKey));
        Assert.Equal("deploy-image.go.kubebuilder.io/v1-alpha", resolvedDeployKey);
        Assert.False(PluginKey.TryResolveConfigKey(upstreamConfigKeys, autoUpdate, out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PluginFilter_RejectsAmbiguousAliasesButPrefersDirectMatches(bool genericFirst)
    {
        const string key = "deploy-image.go.kubebuilder.io/v1-alpha";
        var version = PluginVersion.Parse("v1-alpha");
        var csharp = new DummyPlugin("deploy-image.csharp.cubebuilder.io", version, ProjectVersion.V3);
        var generic = new DummyPlugin("deploy-image.cubebuilder.io", version, ProjectVersion.V3);
        IPlugin[] registered = genericFirst ? [generic, csharp] : [csharp, generic];

        Assert.Equal(registered, PluginFilter.FilterPluginsByKey(registered, key));
        var error = Assert.Throws<InvalidOperationException>(() =>
            PluginFilter.ResolvePlugins(registered, [key], ProjectVersion.V3));
        Assert.Contains($"Ambiguous plugin key '{key}'", error.Message);
        Assert.Contains(string.Join(", ", registered.Select(PluginKey.KeyFor)), error.Message);

        foreach (var plugin in registered)
        {
            var directKey = PluginKey.KeyFor(plugin);
            Assert.Equal([plugin], PluginFilter.FilterPluginsByKey(registered, directKey));
            Assert.Equal([plugin], PluginFilter.ResolvePlugins(registered, [directKey], ProjectVersion.V3));
        }
    }

    [Fact]
    public void PluginFilter_CountsRepeatedAliasInstancesOnlyOnce()
    {
        const string key = "deploy-image.go.kubebuilder.io/v1-alpha";
        var plugin = new DummyPlugin("deploy-image.csharp.cubebuilder.io", PluginVersion.Parse("v1-alpha"), ProjectVersion.V3);

        Assert.Equal([plugin], PluginFilter.ResolvePlugins([plugin, plugin], [key]));
    }

    [Fact]
    public void PluginKey_TryResolveConfigKey_AlignsWithPluginVersionEquivalenceForVPrefixedAndBareVersions()
    {
        var v3 = ProjectVersion.V3;
        var helm = new DummyPlugin("helm.cubebuilder.io", PluginVersion.Parse("v2-alpha"), v3);
        var deployImage = new DummyPlugin("deploy-image.csharp.cubebuilder.io", PluginVersion.Parse("v1-alpha"), v3);

        // Bare "2-alpha" / "1-alpha" stored keys resolve when queried with "v2-alpha" / "v1-alpha" (returning exact stored key)
        var bareVersionKeys = new[] { "helm.kubebuilder.io/2-alpha", "deploy-image.go.kubebuilder.io/1-alpha" };
        Assert.True(PluginKey.AreAliases("helm.kubebuilder.io/2-alpha", "helm.cubebuilder.io/v2-alpha"));

        Assert.True(PluginKey.TryResolveConfigKey(bareVersionKeys, "helm.cubebuilder.io/v2-alpha", out var resolvedHelmByString));
        Assert.Equal("helm.kubebuilder.io/2-alpha", resolvedHelmByString);

        Assert.True(PluginKey.TryResolveConfigKey(bareVersionKeys, helm, out var resolvedHelmByPlugin));
        Assert.Equal("helm.kubebuilder.io/2-alpha", resolvedHelmByPlugin);

        Assert.True(PluginKey.TryResolveConfigKey(bareVersionKeys, "deploy-image.csharp.cubebuilder.io/v1-alpha", out var resolvedDeployByString));
        Assert.Equal("deploy-image.go.kubebuilder.io/1-alpha", resolvedDeployByString);

        Assert.True(PluginKey.TryResolveConfigKey(bareVersionKeys, deployImage, out var resolvedDeployByPlugin));
        Assert.Equal("deploy-image.go.kubebuilder.io/1-alpha", resolvedDeployByPlugin);

        // Canonical "v2-alpha" stored key resolves when queried with bare "2-alpha" (returning exact stored key)
        var vPrefixedKeys = new[] { "helm.kubebuilder.io/v2-alpha" };
        Assert.True(PluginKey.TryResolveConfigKey(vPrefixedKeys, "helm.cubebuilder.io/2-alpha", out var resolvedFromBareQuery));
        Assert.Equal("helm.kubebuilder.io/v2-alpha", resolvedFromBareQuery);

        // Priority order: exact match first -> same full plugin name + equivalent PluginVersion second -> cross-domain alias third
        var mixedKeys = new[] { "helm.kubebuilder.io/2-alpha", "helm.kubebuilder.io/v2-alpha", "helm.cubebuilder.io/2-alpha" };
        Assert.True(PluginKey.TryResolveConfigKey(mixedKeys, "helm.kubebuilder.io/2-alpha", out var exactHit));
        Assert.Equal("helm.kubebuilder.io/2-alpha", exactHit);

        Assert.True(PluginKey.TryResolveConfigKey(mixedKeys, "helm.cubebuilder.io/v2-alpha", out var sameNameVersionHit));
        Assert.Equal("helm.cubebuilder.io/2-alpha", sameNameVersionHit);

        var aliasOnlyKeys = new[] { "helm.kubebuilder.io/2-alpha", "helm.kubebuilder.io/v2-alpha" };
        Assert.True(PluginKey.TryResolveConfigKey(aliasOnlyKeys, "helm.cubebuilder.io/v2-alpha", out var canonicalAliasHit));
        Assert.Equal("helm.kubebuilder.io/v2-alpha", canonicalAliasHit);

        // Wrapper bundle key in pluginChain also honors PluginVersion equivalence ("2-alpha" vs "v2-alpha")
        var customBundleConfigKeys = new[] { "helm.acme.io/2-alpha" };
        var customBundleChain = new[] { "helm.acme.io/v2-alpha" };
        Assert.True(PluginKey.TryResolveConfigKey(customBundleConfigKeys, helm, out var resolvedBundleKey, customBundleChain));
        Assert.Equal("helm.acme.io/2-alpha", resolvedBundleKey);
    }

    [Fact]
    public void PluginKey_TryResolveConfigKey_RejectsAmbiguousAliasesUnlessTheRequestedNameMatches()
    {
        var plugin = new DummyPlugin("deploy-image.go.kubebuilder.io", PluginVersion.Parse("v1-alpha"), ProjectVersion.V3);
        var key = PluginKey.KeyFor(plugin);
        const string bare = "deploy-image.go.kubebuilder.io/1-alpha";
        const string csharp = "deploy-image.csharp.cubebuilder.io/v1-alpha";
        const string generic = "deploy-image.cubebuilder.io/v1-alpha";
        const string wrapper = "deploy-image.acme.io/v1-alpha";

        foreach (var aliases in new[] { new[] { csharp, generic }, new[] { generic, csharp } })
        {
            Assert.False(PluginKey.TryResolveConfigKey(aliases, key, out var byKey));
            Assert.Empty(byKey);
            Assert.False(PluginKey.TryResolveConfigKey(aliases, plugin, out var byPlugin));
            Assert.Empty(byPlugin);
            Assert.False(PluginKey.TryResolveConfigKey([.. aliases, wrapper], plugin, out _, [wrapper]));

            Assert.True(PluginKey.TryResolveConfigKey([.. aliases, bare], key, out byKey));
            Assert.Equal(bare, byKey);
            Assert.True(PluginKey.TryResolveConfigKey([.. aliases, bare], plugin, out byPlugin));
            Assert.Equal(bare, byPlugin);
            Assert.True(PluginKey.TryResolveConfigKey([.. aliases, bare, key], key, out byKey));
            Assert.Equal(key, byKey);
            Assert.True(PluginKey.TryResolveConfigKey([.. aliases, bare, key], plugin, out byPlugin));
            Assert.Equal(key, byPlugin);
        }
    }

    [Fact]
    public void PluginKey_WrapperFallbackRequiresOneDistinctNameInConfigAndChain()
    {
        var plugin = new DummyPlugin("helm.cubebuilder.io", PluginVersion.Parse("v2-alpha"), ProjectVersion.V3);
        const string first = "helm.acme.io/v2-alpha";
        const string second = "helm.vendor.io/2-alpha";
        const string bare = "helm.acme.io/2-alpha";

        Assert.False(PluginKey.TryResolveConfigKey([first, second], plugin, out _, [first]));
        Assert.False(PluginKey.TryResolveConfigKey([first, second], plugin, out _, [first, second]));
        Assert.Equal(PluginKey.KeyFor(plugin), PluginKey.GetPluginKeyForConfig([first, second], plugin));
        Assert.True(PluginKey.TryResolveConfigKey([bare, first, "helm.vendor.io/v1"], plugin, out var resolved, [first]));
        Assert.Equal(first, resolved);
    }

    [Fact]
    public void PluginKey_GetPluginKeyForConfig_And_TryResolveConfigKey_MixedChainsNeverRedirectToUnrelatedVendor()
    {
        var helm = new DummyPlugin("helm.cubebuilder.io", PluginVersion.Parse("v2-alpha"), ProjectVersion.V3);

        var mixedChains = new (string[] Chain, string ExpectedStoredKey)[]
        {
            (["helm.cubebuilder.io/v2-alpha", "helm.acme.io/v2-alpha"], "helm.cubebuilder.io/v2-alpha"),
            (["helm.acme.io/v2-alpha", "helm.cubebuilder.io/v2-alpha"], "helm.cubebuilder.io/v2-alpha"),
            (["helm.cubebuilder.io/2-alpha", "helm.acme.io/v2-alpha"], "helm.cubebuilder.io/2-alpha"),
            (["helm.acme.io/v2-alpha", "helm.cubebuilder.io/2-alpha"], "helm.cubebuilder.io/2-alpha"),
            (["helm.kubebuilder.io/v2-alpha", "helm.acme.io/v2-alpha"], "helm.kubebuilder.io/v2-alpha"),
            (["helm.acme.io/v2-alpha", "helm.kubebuilder.io/v2-alpha"], "helm.kubebuilder.io/v2-alpha"),
            (["helm.kubebuilder.io/2-alpha", "helm.acme.io/v2-alpha"], "helm.kubebuilder.io/2-alpha"),
            (["helm.acme.io/v2-alpha", "helm.kubebuilder.io/2-alpha"], "helm.kubebuilder.io/2-alpha")
        };

        foreach (var (chain, expectedStoredKey) in mixedChains)
        {
            // GetPluginKeyForConfig always returns canonical key for same-name or known alias matches in mixed chains
            Assert.Equal("helm.cubebuilder.io/v2-alpha", PluginKey.GetPluginKeyForConfig(chain, helm));

            // TryResolveConfigKey resolves the matching own/alias key even when third-party vendor appears first in config keys
            var bothConfigKeys = new[] { "helm.acme.io/v2-alpha", expectedStoredKey };
            Assert.True(PluginKey.TryResolveConfigKey(bothConfigKeys, helm, out var resolvedKey, chain));
            Assert.Equal(expectedStoredKey, resolvedKey);

            // When only the unrelated vendor has stored config, TryResolveConfigKey must NOT redirect to helm.acme.io
            var vendorOnlyConfigKeys = new[] { "helm.acme.io/v2-alpha" };
            Assert.False(PluginKey.TryResolveConfigKey(vendorOnlyConfigKeys, helm, out _, chain));
        }

        // Pure wrapper chain falls back to short-name wrapper matching
        var pureWrapperChain = new[] { "helm.acme.io/v2-alpha" };
        Assert.Equal("helm.acme.io/v2-alpha", PluginKey.GetPluginKeyForConfig(pureWrapperChain, helm));
        Assert.True(PluginKey.TryResolveConfigKey(["helm.acme.io/v2-alpha"], helm, out var pureResolved, pureWrapperChain));
        Assert.Equal("helm.acme.io/v2-alpha", pureResolved);

        // Even with a pure wrapper chain, an explicit own/alias entry in availableConfigKeys still takes precedence over wrapper
        Assert.True(PluginKey.TryResolveConfigKey(["helm.acme.io/v2-alpha", "helm.cubebuilder.io/2-alpha"], helm, out var ownBeatsWrapper, pureWrapperChain));
        Assert.Equal("helm.cubebuilder.io/2-alpha", ownBeatsWrapper);
        Assert.True(PluginKey.TryResolveConfigKey(["helm.acme.io/v2-alpha", "helm.kubebuilder.io/2-alpha"], helm, out var aliasBeatsWrapper, pureWrapperChain));
        Assert.Equal("helm.kubebuilder.io/2-alpha", aliasBeatsWrapper);

        // Cross-tool alias + third-party vendor mixed chains (deploy-image)
        var deployImage = new DummyPlugin("deploy-image.csharp.cubebuilder.io", PluginVersion.Parse("v1-alpha"), ProjectVersion.V3);
        var deployMixedChain = new[] { "deploy-image.acme.io/v1-alpha", "deploy-image.go.kubebuilder.io/1-alpha" };
        Assert.Equal("deploy-image.csharp.cubebuilder.io/v1-alpha", PluginKey.GetPluginKeyForConfig(deployMixedChain, deployImage));
        Assert.True(PluginKey.TryResolveConfigKey(
            ["deploy-image.acme.io/v1-alpha", "deploy-image.go.kubebuilder.io/1-alpha"],
            deployImage,
            out var resolvedDeploy,
            deployMixedChain));
        Assert.Equal("deploy-image.go.kubebuilder.io/1-alpha", resolvedDeploy);
        Assert.False(PluginKey.TryResolveConfigKey(["deploy-image.acme.io/v1-alpha"], deployImage, out _, deployMixedChain));

        // Unversioned own/alias entry in mixed chain also preserves canonical key over unrelated vendor
        var unversionedMixedChain = new[] { "helm.acme.io/v2-alpha", "helm.cubebuilder.io" };
        Assert.Equal("helm.cubebuilder.io/v2-alpha", PluginKey.GetPluginKeyForConfig(unversionedMixedChain, helm));
        Assert.False(PluginKey.TryResolveConfigKey(["helm.acme.io/v2-alpha"], helm, out _, unversionedMixedChain));

        // Dual-domain explicit chain does not steal the other domain's config when own config is absent
        var dualDomainChain = new[] { "helm.kubebuilder.io/v2-alpha", "helm.cubebuilder.io/v2-alpha" };
        Assert.False(PluginKey.TryResolveConfigKey(["helm.kubebuilder.io/v2-alpha"], helm, out _, dualDomainChain));
        Assert.True(PluginKey.TryResolveConfigKey(
            ["helm.kubebuilder.io/v2-alpha", "helm.cubebuilder.io/2-alpha"],
            helm,
            out var dualOwnResolved,
            dualDomainChain));
        Assert.Equal("helm.cubebuilder.io/2-alpha", dualOwnResolved);
    }
}
