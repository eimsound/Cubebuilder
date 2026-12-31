using Cubebuilder.Core.Config;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;
using Cubebuilder.Plugins.Common;
using Cubebuilder.Plugins.CSharp;
using Cubebuilder.Plugins.Optional.AutoUpdate.V1Alpha;
using KubeMachinery.FileSystem;
using Xunit;

namespace Cubebuilder.Plugins.Tests;

public sealed class AutoUpdatePluginTests
{
    [Fact]
    public void PluginMetadata_MatchesExpectedContract()
    {
        var plugin = new AutoUpdateV1AlphaPlugin();

        Assert.Equal("autoupdate.cubebuilder.io", plugin.Name);
        Assert.Equal(new PluginVersion(1, Stage.Alpha), plugin.Version);
        Assert.Equal("autoupdate.cubebuilder.io/v1-alpha", PluginKey.KeyFor(plugin));
        Assert.Equal([ProjectVersion.V3], plugin.SupportedProjectVersions);
        Assert.False(string.IsNullOrWhiteSpace(plugin.Description));
    }

    [Fact]
    public void Init_DefaultFlags_ScaffoldsWorkflowWithoutGhModelsAndPersistsConfig()
    {
        var fs = new InMemoryFileSystem("/workspace/demo");
        var store = new YamlConfigStore(fs);
        store.New(ProjectVersion.V3);
        var config = store.Config!;
        config.Domain = "example.org";
        config.ProjectName = "demo";

        var plugin = new AutoUpdateV1AlphaPlugin();
        var subcmd = plugin.GetInitSubcommand();
        var flags = new PluginFlagSet();
        subcmd.BindFlags(flags);
        subcmd.InjectConfig(config);
        subcmd.Scaffold(fs);
        store.Save();

        Assert.True(fs.FileExists(".github/workflows/auto_update.yml"));
        var workflow = fs.ReadAllText(".github/workflows/auto_update.yml");
        Assert.Contains("cubebuilder alpha update", workflow);
        Assert.Contains("${{ secrets.GITHUB_TOKEN }}", workflow);
        Assert.Contains("--open-gh-issue", workflow);
        Assert.Contains("persist-credentials: true", workflow);
        Assert.Contains($"uses: {WorkflowDependencies.Checkout}", workflow);
        Assert.Contains($"uses: {WorkflowDependencies.SetupDotNet}", workflow);
        Assert.Equal(CSharpPluginConstants.DefaultRuntimeVersion.Contains('-'), workflow.Contains("--prerelease", StringComparison.Ordinal));
        Assert.True(workflow.IndexOf("GH_TOKEN:", StringComparison.Ordinal) > workflow.IndexOf("- name: Run cubebuilder", StringComparison.Ordinal));
        Assert.DoesNotContain("--use-gh-models", workflow);
        Assert.DoesNotContain("models: read", workflow);

        var reloaded = new YamlConfigStore(fs);
        reloaded.Load();
        Assert.True(reloaded.Config!.HasPluginConfig("autoupdate.cubebuilder.io/v1-alpha"));
        var persisted = reloaded.Config.DecodePluginConfig<AutoUpdatePluginConfig>("autoupdate.cubebuilder.io/v1-alpha");
        Assert.False(persisted.UseGhModels);
    }

    [Fact]
    public void Edit_WithUseGhModelsFlag_IncludesModelsPermissionAndFlagAndPersistsConfig()
    {
        var fs = new InMemoryFileSystem("/workspace/demo");
        var store = new YamlConfigStore(fs);
        store.New(ProjectVersion.V3);
        var config = store.Config!;
        config.Domain = "example.org";
        config.ProjectName = "demo";

        var plugin = new AutoUpdateV1AlphaPlugin();
        var subcmd = plugin.GetEditSubcommand();
        var flags = new PluginFlagSet();
        subcmd.BindFlags(flags);
        flags.SetValue("use-gh-models", true);

        var subMeta = new SubcommandMetadata();
        subcmd.UpdateMetadata(new CommandMetadata("cubebuilder"), subMeta);
        Assert.Contains("autoupdate.cubebuilder.io/v1-alpha", subMeta.Examples);

        subcmd.InjectConfig(config);
        subcmd.Scaffold(fs);
        store.Save();

        var workflow = fs.ReadAllText(".github/workflows/auto_update.yml");
        Assert.Contains("models: read", workflow);
        Assert.Contains("--use-gh-models", workflow);
        Assert.Contains("cubebuilder alpha update", workflow);

        var reloaded = new YamlConfigStore(fs);
        reloaded.Load();
        var persisted = reloaded.Config!.DecodePluginConfig<AutoUpdatePluginConfig>("autoupdate.cubebuilder.io/v1-alpha");
        Assert.True(persisted.UseGhModels);
    }
}
