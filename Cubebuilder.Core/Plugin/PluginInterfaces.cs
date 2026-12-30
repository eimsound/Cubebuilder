using Cubebuilder.Core.Config;

namespace Cubebuilder.Core.Plugin;

/// <summary>
/// Common base interface for all Cubebuilder plugins.
/// </summary>
public interface IPlugin
{
    string Name { get; }

    PluginVersion Version { get; }

    IReadOnlyList<ProjectVersion> SupportedProjectVersions { get; }
}

/// <summary>
/// Optional interface for plugins that supply a short description for CLI help output.
/// </summary>
public interface IDescribablePlugin : IPlugin
{
    string Description { get; }
}

/// <summary>
/// Optional interface for plugins that are deprecated and emit a warning when used.
/// </summary>
public interface IDeprecatedPlugin : IPlugin
{
    string DeprecationWarning { get; }
}

/// <summary>
/// Composes multiple plugins under a single plugin key.
/// </summary>
public interface IBundle : IPlugin
{
    /// <summary>
    /// Returns the flattened list of member plugins (never containing nested bundles).
    /// </summary>
    IReadOnlyList<IPlugin> Plugins { get; }
}

public interface IInitPlugin : IPlugin
{
    IInitSubcommand GetInitSubcommand();
}

public interface ICreateApiPlugin : IPlugin
{
    ICreateApiSubcommand GetCreateApiSubcommand();
}

public interface ICreateWebhookPlugin : IPlugin
{
    ICreateWebhookSubcommand GetCreateWebhookSubcommand();
}

public interface IEditPlugin : IPlugin
{
    IEditSubcommand GetEditSubcommand();
}

/// <summary>
/// Convenience contract for plugins implementing all four primary lifecycle subcommands.
/// </summary>
public interface IFullPlugin : IInitPlugin, ICreateApiPlugin, ICreateWebhookPlugin, IEditPlugin
{
}

/// <summary>
/// Optional contract for subcommands that need the active resolved plugin chain (e.g., external plugins).
/// </summary>
public interface IPluginChainAware
{
    void SetPluginChain(IEnumerable<string>? chain);
}

/// <summary>
/// Optional contract for subcommands that report non-fatal warnings to the CLI error stream.
/// </summary>
public interface IWarningAware
{
    void SetWarningWriter(Action<string>? warn);
}
