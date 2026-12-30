using Cubebuilder.Core.Plugin;
using KubeMachinery.FileSystem;
using KubeMachinery.Validation;

namespace Cubebuilder.Plugins.External;

/// <summary>
/// Discovers external Cubebuilder plugins under <c>$CUBEBUILDER_PLUGINS_PATH</c>,
/// <c>$XDG_CONFIG_HOME/cubebuilder/plugins</c>, or <c>~/.config/cubebuilder/plugins</c>
/// following the <c>&lt;name&gt;/&lt;version&gt;/&lt;name&gt;</c> directory convention.
/// </summary>
public static class ExternalPluginDiscovery
{
    public const string PluginsPathEnvVar = "CUBEBUILDER_PLUGINS_PATH";
    public const string LegacyExternalPluginsPathEnvVar = "EXTERNAL_PLUGINS_PATH";
    public const string XdgConfigHomeEnvVar = "XDG_CONFIG_HOME";

    /// <summary>
    /// Resolves the root directory where external plugins are searched.
    /// </summary>
    public static string ResolvePluginsRoot(string? pluginsPath = null) =>
        ResolvePluginsRoot(
            pluginsPath,
            Environment.GetEnvironmentVariable,
            OperatingSystem.IsMacOS(),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    internal static string ResolvePluginsRoot(
        string? pluginsPath,
        Func<string, string?> getEnvVar,
        bool isMacOs,
        string homeDir)
    {
        if (!string.IsNullOrWhiteSpace(pluginsPath))
        {
            return pluginsPath;
        }

        var envPluginsPath = getEnvVar(PluginsPathEnvVar);
        if (!string.IsNullOrWhiteSpace(envPluginsPath))
        {
            return envPluginsPath;
        }

        var legacyPluginsPath = getEnvVar(LegacyExternalPluginsPathEnvVar);
        if (!string.IsNullOrWhiteSpace(legacyPluginsPath))
        {
            return legacyPluginsPath;
        }

        var xdgConfigHome = getEnvVar(XdgConfigHomeEnvVar);
        if (!string.IsNullOrWhiteSpace(xdgConfigHome))
        {
            return Path.Combine(xdgConfigHome, "cubebuilder", "plugins");
        }

        if (isMacOs)
        {
            return Path.Combine(homeDir, "Library", "Application Support", "cubebuilder", "plugins");
        }

        return Path.Combine(homeDir, ".config", "cubebuilder", "plugins");
    }

    /// <summary>
    /// Scans the external plugins root directory for executable plugins laid out as
    /// <c>&lt;root&gt;/&lt;name&gt;/&lt;version&gt;/&lt;name&gt;[.ext]</c>.
    /// </summary>
    public static IReadOnlyList<ExternalPlugin> DiscoverPlugins(
        IFileSystem fs,
        string? pluginsPath = null,
        IExternalProcessRunner? processRunner = null)
    {
        ArgumentNullException.ThrowIfNull(fs);

        var root = ResolvePluginsRoot(pluginsPath);
        if (string.IsNullOrWhiteSpace(root) || !fs.DirectoryExists(root))
        {
            return [];
        }

        var discovered = new List<ExternalPlugin>();

        foreach (var pluginDir in fs.EnumerateDirectories(root))
        {
            var pluginName = GetDirectorySegmentName(pluginDir);
            if (string.IsNullOrEmpty(pluginName) || KubeValidation.IsDns1123Subdomain(pluginName).Count > 0)
            {
                continue;
            }

            foreach (var versionDir in fs.EnumerateDirectories(pluginDir))
            {
                var versionName = GetDirectorySegmentName(versionDir);
                if (!PluginVersion.TryParse(versionName, out var pluginVersion))
                {
                    continue;
                }

                foreach (var candidateFile in fs.EnumerateFiles(versionDir))
                {
                    var fileName = Path.GetFileName(candidateFile);
                    if (string.IsNullOrEmpty(fileName))
                    {
                        continue;
                    }

                    var matchesName = string.Equals(fileName, pluginName, StringComparison.Ordinal)
                                      || string.Equals(Path.GetFileNameWithoutExtension(fileName), pluginName, StringComparison.Ordinal);
                    if (!matchesName)
                    {
                        continue;
                    }

                    if (!fs.IsExecutable(candidateFile))
                    {
                        continue;
                    }

                    discovered.Add(new ExternalPlugin(
                        pluginName,
                        pluginVersion,
                        fs.GetFullPath(candidateFile),
                        processRunner: processRunner));
                    break;
                }
            }
        }

        return discovered
            .OrderBy(p => PluginKey.KeyFor(p), StringComparer.Ordinal)
            .ToArray();
    }

    private static string GetDirectorySegmentName(string path)
    {
        var trimmed = path.TrimEnd('/', '\\');
        return Path.GetFileName(trimmed);
    }
}
