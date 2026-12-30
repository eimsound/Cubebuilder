using Cubebuilder.Core.Config;

namespace Cubebuilder.Core.Plugin;

/// <summary>
/// Composite plugin bundle that flattens nested <see cref="IBundle"/> instances
/// and computes the intersection of <see cref="IPlugin.SupportedProjectVersions"/>.
/// </summary>
public sealed class PluginBundle : IBundle, IDescribablePlugin, IDeprecatedPlugin
{
    public string Name { get; }

    public PluginVersion Version { get; }

    public IReadOnlyList<IPlugin> Plugins { get; }

    public IReadOnlyList<ProjectVersion> SupportedProjectVersions { get; }

    public string Description { get; }

    public string DeprecationWarning { get; }

    public PluginBundle(
        string name,
        PluginVersion version,
        IEnumerable<IPlugin> plugins,
        string description = "",
        string deprecationWarning = "")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        PluginKey.ValidateName(name);
        version.Validate();
        ArgumentNullException.ThrowIfNull(plugins);

        var flattened = new List<IPlugin>();
        var activeBundles = new HashSet<IBundle>(ReferenceEqualityComparer.Instance);
        FlattenPlugins(plugins, flattened, activeBundles);

        if (flattened.Count == 0)
        {
            throw new ArgumentException("A plugin bundle must contain at least one plugin.", nameof(plugins));
        }

        var commonVersions = PluginKey.CommonSupportedProjectVersions(flattened);
        if (commonVersions.Count == 0)
        {
            throw new InvalidOperationException(
                "In order to bundle plugins, they must all support at least one common project version.");
        }

        Name = name;
        Version = version;
        Plugins = flattened.ToArray();
        SupportedProjectVersions = commonVersions;
        Description = description ?? string.Empty;
        DeprecationWarning = deprecationWarning ?? string.Empty;
    }

    private static void FlattenPlugins(
        IEnumerable<IPlugin> source,
        List<IPlugin> target,
        HashSet<IBundle> activeBundles)
    {
        foreach (var plugin in source)
        {
            if (plugin is null)
            {
                throw new ArgumentException("Plugin bundle cannot contain null plugins.", "plugins");
            }

            if (plugin is IBundle nestedBundle)
            {
                if (!activeBundles.Add(nestedBundle))
                {
                    throw new InvalidOperationException(
                        $"Cyclic plugin bundle reference detected involving '{nestedBundle.Name}'.");
                }

                try
                {
                    if (nestedBundle.Plugins is null)
                    {
                        throw new ArgumentException("Nested plugin bundle cannot have null Plugins.", "plugins");
                    }

                    FlattenPlugins(nestedBundle.Plugins, target, activeBundles);
                }
                finally
                {
                    activeBundles.Remove(nestedBundle);
                }
            }
            else
            {
                target.Add(plugin);
            }
        }
    }
}
