using Cubebuilder.Core.Config;
using Cubebuilder.Core.Model;
using KubeMachinery.FileSystem;

namespace Cubebuilder.Core.Plugin;

/// <summary>
/// Base lifecycle contract for Cubebuilder plugin subcommands.
/// Optional hooks have no-op default implementations so plugins override only what they need.
/// </summary>
public interface ISubcommand
{
    void UpdateMetadata(CommandMetadata cliMeta, SubcommandMetadata subcmdMeta)
    {
    }

    void BindFlags(PluginFlagSet flags)
    {
    }

    void InjectConfig(IConfig config)
    {
    }

    void PreScaffold(IFileSystem fileSystem)
    {
    }

    void Scaffold(IFileSystem fileSystem);

    void PostScaffold()
    {
    }
}

/// <summary>
/// Optional interface for subcommands that require resource injection (<c>create api</c>, <c>create webhook</c>).
/// </summary>
public interface IUsesResource
{
    void InjectResource(Resource resource);
}

/// <summary>
/// Optional interface for subcommands that validate their configuration/flags before scaffolding.
/// </summary>
public interface IRequiresValidationSubcommand
{
    void Validate();
}

public interface IInitSubcommand : ISubcommand
{
}

public interface ICreateApiSubcommand : ISubcommand, IUsesResource
{
}

public interface ICreateWebhookSubcommand : ISubcommand, IUsesResource
{
}

public interface IEditSubcommand : ISubcommand
{
}

/// <summary>
/// Typed exception thrown by a plugin when it requests an early, controlled exit without running further hooks.
/// </summary>
public sealed class PluginExitException(string plugin, string reason)
    : Exception($"Plugin '{plugin}' exited early: {reason}")
{
    public string Plugin { get; } = plugin;
    public string Reason { get; } = reason;
}
