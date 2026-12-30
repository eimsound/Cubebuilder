using Cubebuilder.Core.Plugin;

namespace Cubebuilder.Cli;

/// <summary>
/// Abstraction for running <c>git</c> commands during <c>cubebuilder alpha update</c>,
/// enabling deterministic testing without spawning real git processes.
/// </summary>
public interface IGitCommandRunner
{
    CommandResult Run(string workingDirectory, params string[] args);
}

/// <summary>
/// Default <see cref="IGitCommandRunner"/> backed by the system <c>git</c> executable.
/// </summary>
public sealed class ProcessGitCommandRunner : IGitCommandRunner
{
    public static ProcessGitCommandRunner Instance { get; } = new();

    public CommandResult Run(string workingDirectory, params string[] args)
    {
        return PluginUtil.RunCommandAsync("git", args, workingDirectory)
            .GetAwaiter()
            .GetResult();
    }
}
