using Cubebuilder.Core.Config;

namespace Cubebuilder.Core.Plugin;

/// <summary>
/// Filtering and resolution helpers matching plugin keys and project versions against registered plugins.
/// </summary>
public static class PluginFilter
{
    private const string UnstablePluginHint =
        " (plugin version is unstable; there may be an upgrade available)";

    public static void ValidateKey(string key) => PluginKey.ValidateKey(key);

    public static IReadOnlyList<IPlugin> FilterPluginsByProjectVersion(
        IEnumerable<IPlugin> plugins,
        ProjectVersion projectVersion)
    {
        ArgumentNullException.ThrowIfNull(plugins);
        return plugins
            .Where(p => PluginKey.SupportsVersion(p, projectVersion))
            .ToArray();
    }

    /// <summary>
    /// Determines whether <paramref name="plugin"/> matches <paramref name="key"/> by exact name,
    /// dot-delimited prefix, or (when <paramref name="includeAliases"/> is <see langword="true"/>)
    /// upstream <c>*.kubebuilder.io</c> &lt;-&gt; <c>*.cubebuilder.io</c> / cross-tool alias equivalence.
    /// </summary>
    public static bool MatchesKey(IPlugin plugin, string key, bool includeAliases = true)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        ValidateKey(key);

        var (name, versionStr) = PluginKey.SplitKey(key);
        if (!string.IsNullOrEmpty(versionStr) && plugin.Version.CompareTo(PluginVersion.Parse(versionStr)) != 0)
        {
            return false;
        }

        if (MatchesNameOrDotPrefix(plugin.Name, name))
        {
            return true;
        }

        return includeAliases && MatchesAlias(plugin.Name, PluginKey.GetAliasNames(name));
    }

    public static IReadOnlyList<IPlugin> FilterPluginsByKey(
        IEnumerable<IPlugin> plugins,
        string key) =>
        FilterPluginsByKey(plugins, key, includeAliases: true);

    public static IReadOnlyList<IPlugin> FilterPluginsByKey(
        IEnumerable<IPlugin> plugins,
        string key,
        bool includeAliases)
    {
        ArgumentNullException.ThrowIfNull(plugins);
        ValidateKey(key);

        var pool = plugins as IReadOnlyList<IPlugin> ?? plugins.ToList();
        var (name, versionStr) = PluginKey.SplitKey(key);
        var hasVersion = !string.IsNullOrEmpty(versionStr);
        var targetVersion = hasVersion ? PluginVersion.Parse(versionStr) : default;

        bool MatchesVersion(IPlugin plugin) => !hasVersion || plugin.Version.CompareTo(targetVersion) == 0;

        var directMatches = pool
            .Where(plugin => MatchesNameOrDotPrefix(plugin.Name, name) && MatchesVersion(plugin))
            .ToArray();
        if (directMatches.Length > 0 || !includeAliases)
        {
            return directMatches;
        }

        var aliasNames = PluginKey.GetAliasNames(name);
        var seen = new HashSet<IPlugin>(ReferenceEqualityComparer.Instance);
        var aliasMatches = new List<IPlugin>();
        foreach (var plugin in pool)
        {
            if (MatchesAlias(plugin.Name, aliasNames) && MatchesVersion(plugin) && seen.Add(plugin))
            {
                aliasMatches.Add(plugin);
            }
        }

        return aliasMatches;
    }

    /// <summary>
    /// Resolves an ordered list of plugin keys against <paramref name="availablePlugins"/>,
    /// optionally constrained by <paramref name="projectVersion"/>.
    /// Each key must resolve unambiguously to exactly one plugin, preferring direct matches over
    /// <c>*.kubebuilder.io</c> &lt;-&gt; <c>*.cubebuilder.io</c> aliases while returning the registered
    /// plugin instances so canonical plugin keys are preserved when writing <c>PROJECT</c>.
    /// </summary>
    public static IReadOnlyList<IPlugin> ResolvePlugins(
        IEnumerable<IPlugin> availablePlugins,
        IEnumerable<string> keys,
        ProjectVersion? projectVersion = null) =>
        ResolvePlugins(availablePlugins, keys, projectVersion, includeAliases: true);

    public static IReadOnlyList<IPlugin> ResolvePlugins(
        IEnumerable<IPlugin> availablePlugins,
        IEnumerable<string> keys,
        ProjectVersion? projectVersion,
        bool includeAliases)
    {
        ArgumentNullException.ThrowIfNull(availablePlugins);
        ArgumentNullException.ThrowIfNull(keys);

        var pool = availablePlugins as IReadOnlyList<IPlugin> ?? availablePlugins.ToList();
        var hasProjectVersion = projectVersion.HasValue;
        if (hasProjectVersion)
        {
            projectVersion!.Value.Validate();
        }

        var candidatePool = hasProjectVersion
            ? FilterPluginsByProjectVersion(pool, projectVersion!.Value)
            : pool;

        var resolved = new List<IPlugin>();
        foreach (var key in keys)
        {
            ValidateKey(key);

            var candidates = FilterPluginsByKey(candidatePool, key, includeAliases);
            var extraMsg = hasProjectVersion
                ? $" for project version '{projectVersion!.Value}'"
                : string.Empty;

            var (_, verStr) = PluginKey.SplitKey(key);
            if (!string.IsNullOrEmpty(verStr))
            {
                var parsed = PluginVersion.Parse(verStr);
                if (!parsed.IsStable)
                {
                    extraMsg += UnstablePluginHint;
                }
            }

            switch (candidates.Count)
            {
                case 1:
                    resolved.Add(candidates[0]);
                    break;
                case 0:
                    throw new InvalidOperationException($"No plugin could be resolved with key '{key}'{extraMsg}.");
                default:
                    var matches = string.Join(", ", candidates.Select(PluginKey.KeyFor));
                    throw new InvalidOperationException(
                        $"Ambiguous plugin key '{key}'{extraMsg}; matched: {matches}.");
            }
        }

        if (!hasProjectVersion && resolved.Count > 0)
        {
            var common = PluginKey.CommonSupportedProjectVersions(resolved);
            if (common.Count == 0)
            {
                throw new InvalidOperationException("No project version is supported by all resolved plugins.");
            }
        }

        return resolved;
    }

    private static bool MatchesAlias(string pluginName, IReadOnlyList<string> aliasNames)
    {
        // The first name is the requested name, already checked for direct matches.
        for (var i = 1; i < aliasNames.Count; i++)
        {
            if (MatchesNameOrDotPrefix(pluginName, aliasNames[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesNameOrDotPrefix(string pluginName, string targetName) =>
        string.Equals(pluginName, targetName, StringComparison.Ordinal)
        || (pluginName.Length > targetName.Length
            && pluginName.StartsWith(targetName, StringComparison.Ordinal)
            && pluginName[targetName.Length] == '.');
}
