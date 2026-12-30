using System.Collections.Concurrent;

namespace Cubebuilder.Core.Config;

/// <summary>
/// Registry mapping <see cref="ProjectVersion"/> to <see cref="IConfig"/> factory delegates.
/// Pre-registers <see cref="ProjectVersion.V3"/> with <see cref="ConfigV3"/>.
/// </summary>
public sealed class ConfigRegistry
{
    public static ConfigRegistry Default { get; } = CreateDefault();

    private readonly ConcurrentDictionary<ProjectVersion, Func<IConfig>> _factories = new();

    public static ConfigRegistry CreateDefault()
    {
        var registry = new ConfigRegistry();
        registry.Register(ProjectVersion.V3, static () => new ConfigV3());
        return registry;
    }

    public void Register(ProjectVersion version, Func<IConfig> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        version.Validate();
        _factories[version] = factory;
    }

    public bool IsRegistered(ProjectVersion version) => _factories.ContainsKey(version);

    public IConfig Create(ProjectVersion version)
    {
        if (_factories.TryGetValue(version, out var factory))
        {
            return factory();
        }

        throw new UnsupportedVersionException(version);
    }

    public static IConfig New(ProjectVersion version) => Default.Create(version);
}
