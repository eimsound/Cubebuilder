using Cubebuilder.Core.Plugin;
using KubeMachinery.FileSystem;

namespace Cubebuilder.Plugins.CSharp;

internal sealed class MakeGeneration
{
    private bool _runGenerate = true;
    private string? _workingDirectory;

    public void BindFlags(PluginFlagSet flags) => flags.AddBool(
        "make",
        defaultValue: true,
        description: "Run 'make generate' after scaffolding (use --make=false to disable)",
        onSet: value => _runGenerate = value);

    public void SetWorkingDirectory(IFileSystem fileSystem) =>
        _workingDirectory = fileSystem is OsFileSystem ? fileSystem.GetCurrentDirectory() : null;

    public void Run(bool manifests = false)
    {
        if (_workingDirectory is null)
        {
            return;
        }

        if (_runGenerate) RunTarget("generate");
        if (manifests) RunTarget("manifests");
    }

    private void RunTarget(string target)
    {
        var result = PluginUtil.RunCommandAsync("make", [target], _workingDirectory)
            .GetAwaiter()
            .GetResult();
        if (!result.Succeeded)
        {
            throw new InvalidOperationException(
                $"Running 'make {target}' failed (exit code {result.ExitCode}): {result.StandardOutput} {result.StandardError.Trim()}");
        }
    }
}
