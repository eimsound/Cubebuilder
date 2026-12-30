using Cubebuilder.Core.Config;
using KubeMachinery.Validation;

namespace Cubebuilder.Core.Plugin;

/// <summary>
/// Helper utilities for constructing, parsing, validating, and matching Kubebuilder plugin keys (<c>name/version</c>).
/// </summary>
public static class PluginKey
{
    public const string KubebuilderDomain = "kubebuilder.io";
    public const string CubebuilderDomain = "cubebuilder.io";

    private const string KubebuilderDomainSuffix = "." + KubebuilderDomain;
    private const string CubebuilderDomainSuffix = "." + CubebuilderDomain;

    private static readonly string[][] CrossToolAliasGroups =
    [
        [
            "deploy-image.csharp.cubebuilder.io",
            "deploy-image.csharp.kubebuilder.io",
            "deploy-image.go.kubebuilder.io",
            "deploy-image.go.cubebuilder.io",
            "deploy-image.cubebuilder.io",
            "deploy-image.kubebuilder.io"
        ],
        [
            "base.csharp.cubebuilder.io",
            "base.csharp.kubebuilder.io",
            "base.cubebuilder.io",
            "base.kubebuilder.io",
            "base.go.kubebuilder.io",
            "base.go.cubebuilder.io"
        ]
    ];

    public static string Key(string name, PluginVersion version)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return $"{name}/{version}";
    }

    public static string Key(string name, string? version)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return string.IsNullOrEmpty(version) ? name : $"{name}/{version}";
    }

    public static string KeyFor(IPlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        return Key(plugin.Name, plugin.Version);
    }

    public static (string Name, string Version) SplitKey(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return (string.Empty, string.Empty);
        }

        if (!TrySplitKey(key, out var name, out var version))
        {
            throw new ArgumentException($"Invalid plugin key '{key}'. Expected name or name/version.", nameof(key));
        }

        return (name, version);
    }

    internal static bool TrySplitKey(string? key, out string name, out string version)
    {
        if (string.IsNullOrEmpty(key))
        {
            name = string.Empty;
            version = string.Empty;
            return false;
        }

        var idx = key.IndexOf('/');
        if (idx == 0 || idx == key.Length - 1 || idx != key.LastIndexOf('/'))
        {
            name = string.Empty;
            version = string.Empty;
            return false;
        }

        if (idx < 0)
        {
            name = key;
            version = string.Empty;
        }
        else
        {
            name = key[..idx];
            version = key[(idx + 1)..];
        }

        return true;
    }

    public static void ValidateName(string name)
    {
        var errors = KubeValidation.IsDns1123Subdomain(name);
        if (errors.Count > 0)
        {
            throw new ArgumentException($"Invalid plugin name '{name}': {string.Join("; ", errors)}", nameof(name));
        }
    }

    public static void ValidateKey(string key)
    {
        var (name, version) = SplitKey(key);
        ValidateName(name);

        if (!string.IsNullOrEmpty(version))
        {
            var parsed = PluginVersion.Parse(version);
            parsed.Validate();
        }
    }

    /// <summary>
    /// Swaps a plugin name or key between <c>*.kubebuilder.io</c> and <c>*.cubebuilder.io</c>
    /// (or bare <c>kubebuilder.io</c> and <c>cubebuilder.io</c>), preserving any <c>/version</c> suffix.
    /// Returns <see langword="false"/> if the plugin does not belong to either domain.
    /// </summary>
    public static bool TrySwapPluginDomain(string nameOrKey, out string swapped)
    {
        if (string.IsNullOrEmpty(nameOrKey))
        {
            swapped = string.Empty;
            return false;
        }

        var (name, version) = SplitKey(nameOrKey);
        if (!TrySwapDomainOnName(name, out var swappedName))
        {
            swapped = nameOrKey;
            return false;
        }

        swapped = Key(swappedName, version);
        return true;
    }

    /// <summary>
    /// Rewrites an upstream <c>*.kubebuilder.io</c> plugin name or key to its direct <c>*.cubebuilder.io</c>
    /// domain equivalent, leaving <c>*.cubebuilder.io</c> and third-party domains unchanged.
    /// </summary>
    public static string ToCubebuilderDomain(string nameOrKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(nameOrKey);
        var (name, version) = SplitKey(nameOrKey);

        if (string.Equals(name, KubebuilderDomain, StringComparison.Ordinal))
        {
            return Key(CubebuilderDomain, version);
        }

        if (name.EndsWith(KubebuilderDomainSuffix, StringComparison.Ordinal))
        {
            var converted = string.Concat(name.AsSpan(0, name.Length - KubebuilderDomainSuffix.Length), CubebuilderDomainSuffix);
            return Key(converted, version);
        }

        return nameOrKey;
    }

    /// <summary>
    /// Rewrites a <c>*.cubebuilder.io</c> plugin name or key to its direct <c>*.kubebuilder.io</c>
    /// domain equivalent, leaving <c>*.kubebuilder.io</c> and third-party domains unchanged.
    /// </summary>
    public static string ToKubebuilderDomain(string nameOrKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(nameOrKey);
        var (name, version) = SplitKey(nameOrKey);

        if (string.Equals(name, CubebuilderDomain, StringComparison.Ordinal))
        {
            return Key(KubebuilderDomain, version);
        }

        if (name.EndsWith(CubebuilderDomainSuffix, StringComparison.Ordinal))
        {
            var converted = string.Concat(name.AsSpan(0, name.Length - CubebuilderDomainSuffix.Length), KubebuilderDomainSuffix);
            return Key(converted, version);
        }

        return nameOrKey;
    }

    /// <summary>
    /// Returns the ordered list of equivalent plugin names (without <c>/version</c>) for <paramref name="pluginName"/>,
    /// starting with <paramref name="pluginName"/> itself, followed by its direct <c>kubebuilder.io</c>/<c>cubebuilder.io</c>
    /// domain equivalent, and finally any cross-tool built-in aliases (such as <c>deploy-image.go.kubebuilder.io</c>
    /// &lt;-&gt; <c>deploy-image.csharp.cubebuilder.io</c> and <c>base.kubebuilder.io</c> &lt;-&gt; <c>base.csharp.cubebuilder.io</c>).
    /// </summary>
    public static IReadOnlyList<string> GetAliasNames(string pluginName)
    {
        ArgumentException.ThrowIfNullOrEmpty(pluginName);
        ValidateName(pluginName);
        return GetAliasNamesCore(pluginName);
    }

    private static List<string> GetAliasNamesCore(string pluginName)
    {
        var aliases = new List<string>(6) { pluginName };

        if (TrySwapDomainOnName(pluginName, out var domainSwapped))
        {
            aliases.Add(domainSwapped);
        }

        foreach (var group in CrossToolAliasGroups)
        {
            if (!Array.Exists(group, member => string.Equals(member, pluginName, StringComparison.Ordinal)))
            {
                continue;
            }

            foreach (var member in group)
            {
                if (!aliases.Contains(member, StringComparer.Ordinal))
                {
                    aliases.Add(member);
                }
            }
        }

        return aliases;
    }

    /// <summary>
    /// Returns the ordered list of equivalent plugin keys for <paramref name="key"/>, preserving any <c>/version</c> suffix.
    /// </summary>
    public static IReadOnlyList<string> GetAliasKeys(string key)
    {
        ValidateKey(key);
        var (name, version) = SplitKey(key);
        string? normalizedVersion = string.IsNullOrEmpty(version)
            ? null
            : PluginVersion.Parse(version).ToString();

        var aliasNames = GetAliasNames(name);
        var keys = new string[aliasNames.Count];
        for (var i = 0; i < aliasNames.Count; i++)
        {
            keys[i] = Key(aliasNames[i], normalizedVersion);
        }

        return keys;
    }

    /// <summary>
    /// Determines whether two plugin names or keys refer to equivalent plugins (either identical or
    /// <c>*.kubebuilder.io</c> &lt;-&gt; <c>*.cubebuilder.io</c> / cross-tool aliases with matching plugin versions).
    /// </summary>
    public static bool AreAliases(string? leftNameOrKey, string? rightNameOrKey)
    {
        if (string.IsNullOrEmpty(leftNameOrKey) || string.IsNullOrEmpty(rightNameOrKey))
        {
            return false;
        }

        string leftName;
        string leftVersion;
        string rightName;
        string rightVersion;
        try
        {
            (leftName, leftVersion) = SplitKey(leftNameOrKey);
            (rightName, rightVersion) = SplitKey(rightNameOrKey);
            ValidateName(leftName);
            ValidateName(rightName);
        }
        catch (ArgumentException)
        {
            return false;
        }

        var leftHasVersion = !string.IsNullOrEmpty(leftVersion);
        var rightHasVersion = !string.IsNullOrEmpty(rightVersion);
        if (leftHasVersion != rightHasVersion)
        {
            return false;
        }

        if (leftHasVersion)
        {
            if (!PluginVersion.TryParse(leftVersion, out var parsedLeft) ||
                !PluginVersion.TryParse(rightVersion, out var parsedRight) ||
                parsedLeft.CompareTo(parsedRight) != 0)
            {
                return false;
            }
        }

        return AreNameAliases(leftName, rightName);
    }

    /// <summary>
    /// Resolves an existing key in a <c>PROJECT</c> <c>plugins</c> map (or plugin chain) that corresponds to
    /// <paramref name="key"/>, checking an exact key match first, same full plugin name with equivalent
    /// <see cref="PluginVersion"/> second, and known alias full plugin names (<see cref="GetAliasNames"/>)
    /// with equivalent <see cref="PluginVersion"/> third. Only a single distinct alias name can match.
    /// </summary>
    public static bool TryResolveConfigKey(
        IEnumerable<string> availableConfigKeys,
        string key,
        out string resolvedKey)
        => TryResolveConfigKeyCore(availableConfigKeys, key, out resolvedKey, pluginChain: null);

    /// <summary>
    /// Resolves an existing key in a <c>PROJECT</c> <c>plugins</c> map that corresponds to <paramref name="plugin"/>,
    /// checking exact canonical key first, same full plugin name with equivalent <see cref="PluginVersion"/> second,
    /// known alias full plugin names (<see cref="GetAliasNames"/>) with equivalent <see cref="PluginVersion"/> third
    /// (unless <paramref name="pluginChain"/> explicitly registers multiple distinct alias plugins), and falling back
    /// to a unique active short-name wrapper bundle key in <paramref name="pluginChain"/> only when none of the above matched
    /// anywhere in <paramref name="availableConfigKeys"/> or <paramref name="pluginChain"/>.
    /// </summary>
    public static bool TryResolveConfigKey(
        IEnumerable<string> availableConfigKeys,
        IPlugin plugin,
        out string resolvedKey,
        IEnumerable<string>? pluginChain = null)
    {
        ArgumentNullException.ThrowIfNull(availableConfigKeys);
        ArgumentNullException.ThrowIfNull(plugin);

        var chain = pluginChain as IReadOnlyList<string> ?? pluginChain?.ToArray();
        return TryResolveConfigKeyCore(availableConfigKeys, KeyFor(plugin), out resolvedKey, chain, allowWrappers: true);
    }

    internal static bool TryResolveConfigKeyCore(
        IEnumerable<string> availableConfigKeys,
        string key,
        out string resolvedKey,
        IReadOnlyList<string>? pluginChain,
        bool allowWrappers = false)
    {
        ArgumentNullException.ThrowIfNull(availableConfigKeys);
        var keys = availableConfigKeys as IReadOnlyCollection<string> ?? availableConfigKeys.ToArray();
        if (TryResolveSamePluginNameKey(keys, key, out resolvedKey))
        {
            return true;
        }

        if (keys.Count == 0 ||
            !TryParseValidPluginKey(key, out var name, out var hasVersion, out var version) ||
            (pluginChain is not null && ChainHasMultipleDistinctAliasPlugins(pluginChain, name, hasVersion, version)))
        {
            return false;
        }

        // An ambiguous alias must stop resolution, even if a wrapper is also active.
        string? aliasKey = null;
        foreach (var alias in GetAliasNamesCore(name).Skip(1))
        {
            if (!TryResolveForPluginName(keys, alias, hasVersion, version, out var match))
            {
                continue;
            }

            if (aliasKey is not null)
            {
                return false;
            }

            aliasKey = match;
        }

        if (aliasKey is not null)
        {
            resolvedKey = aliasKey;
            return true;
        }

        if (allowWrappers && pluginChain is not null &&
            TryGetUniqueWrapperKey(pluginChain, name, version, out var wrapperKey) &&
            TryGetUniqueWrapperKey(keys, name, version, out var storedKey, allowUnversionedAliases: false) &&
            SplitKey(wrapperKey).Name == SplitKey(storedKey).Name)
        {
            resolvedKey = storedKey;
            return true;
        }

        return false;
    }

    internal static bool TryResolveSamePluginNameKey(
        IReadOnlyCollection<string> keys,
        string key,
        out string resolvedKey)
    {
        resolvedKey = string.Empty;
        if (keys.Count == 0 || string.IsNullOrEmpty(key))
        {
            return false;
        }

        if (keys.Contains(key, StringComparer.Ordinal))
        {
            resolvedKey = key;
            return true;
        }

        return TryParseValidPluginKey(key, out var name, out var hasVersion, out var version) &&
               hasVersion && TryResolveSingleVersionKey(keys, name, version, out resolvedKey);
    }

    private static bool TryResolveForPluginName(
        IReadOnlyCollection<string> keys,
        string name,
        bool hasVersion,
        PluginVersion version,
        out string resolvedKey)
    {
        var canonical = Key(name, hasVersion ? version.ToString() : null);
        if (keys.Contains(canonical, StringComparer.Ordinal))
        {
            resolvedKey = canonical;
            return true;
        }

        resolvedKey = string.Empty;
        return hasVersion && TryResolveSingleVersionKey(keys, name, version, out resolvedKey);
    }

    internal static bool TryResolveSingleVersionKey(
        IReadOnlyCollection<string> keys,
        string name,
        PluginVersion version,
        out string resolvedKey)
    {
        resolvedKey = string.Empty;
        foreach (var key in keys)
        {
            if (TrySplitKey(key, out var existingName, out var existingVersion) &&
                existingName == name && PluginVersion.TryParse(existingVersion, out var parsed) &&
                parsed == version)
            {
                if (resolvedKey.Length > 0 && resolvedKey != key)
                {
                    resolvedKey = string.Empty;
                    return false;
                }

                resolvedKey = key;
            }
        }

        return resolvedKey.Length > 0;
    }

    internal static bool TryParseValidPluginKey(
        string key,
        out string name,
        out bool hasVersion,
        out PluginVersion parsedVersion)
    {
        parsedVersion = default;
        hasVersion = false;

        if (!TrySplitKey(key, out name, out var versionStr) ||
            KubeValidation.IsDns1123Subdomain(name).Count > 0)
        {
            name = string.Empty;
            return false;
        }

        if (string.IsNullOrEmpty(versionStr))
        {
            return true;
        }

        if (!PluginVersion.TryParse(versionStr, out parsedVersion))
        {
            name = string.Empty;
            return false;
        }

        hasVersion = true;
        return true;
    }

    /// <summary>
    /// Returns the short plugin name (segment before the first dot, ignoring any <c>/version</c> suffix).
    /// Example: <c>"deploy-image.go.kubebuilder.io/v1-alpha"</c> -&gt; <c>"deploy-image"</c>.
    /// </summary>
    public static string GetShortName(string nameOrKey)
    {
        if (string.IsNullOrEmpty(nameOrKey))
        {
            return string.Empty;
        }

        var (name, _) = SplitKey(nameOrKey);
        var dotIdx = name.IndexOf('.');
        return dotIdx < 0 ? name : name[..dotIdx];
    }

    /// <summary>
    /// Finds the key in <paramref name="pluginChain"/> to use when persisting configuration for <paramref name="plugin"/>,
    /// preserving <paramref name="plugin"/>'s canonical key whenever an exact, same-plugin-name, or known domain/cross-tool
    /// alias entry exists in <paramref name="pluginChain"/>. A short-name wrapper is used only when
    /// it is the sole matching wrapper name and there is no own or alias entry.
    /// </summary>
    public static string GetPluginKeyForConfig(IEnumerable<string> pluginChain, IPlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(pluginChain);
        ArgumentNullException.ThrowIfNull(plugin);

        return TryGetUniqueWrapperKey(pluginChain, plugin.Name, plugin.Version, out var wrapperKey)
            ? wrapperKey
            : KeyFor(plugin);
    }

    private static bool TryGetUniqueWrapperKey(
        IEnumerable<string> keys,
        string pluginName,
        PluginVersion version,
        out string wrapperKey,
        bool allowUnversionedAliases = true)
    {
        wrapperKey = string.Empty;
        var shortName = GetShortName(pluginName);
        string? wrapperName = null;
        foreach (var key in keys)
        {
            if (!TryParseValidPluginKey(key, out var name, out var hasVersion, out var parsed) ||
                (hasVersion ? parsed != version : !allowUnversionedAliases))
            {
                continue;
            }

            if (AreNameAliases(name, pluginName))
            {
                return false;
            }

            if (!hasVersion || GetShortName(name) != shortName)
            {
                continue;
            }

            if (wrapperName is not null && name != wrapperName)
            {
                return false;
            }

            if (wrapperName is null || key == Key(name, version))
            {
                wrapperName = name;
                wrapperKey = key;
            }
        }

        return wrapperName is not null;
    }

    internal static bool IsKubebuilderDomainName(string pluginName) =>
        string.Equals(pluginName, KubebuilderDomain, StringComparison.Ordinal) ||
        pluginName.EndsWith(KubebuilderDomainSuffix, StringComparison.Ordinal);

    internal static bool IsCubebuilderDomainName(string pluginName) =>
        string.Equals(pluginName, CubebuilderDomain, StringComparison.Ordinal) ||
        pluginName.EndsWith(CubebuilderDomainSuffix, StringComparison.Ordinal);

    private static bool ChainHasMultipleDistinctAliasPlugins(
        IReadOnlyList<string> pluginChain,
        string keyName,
        bool keyHasVersion,
        PluginVersion keyVersion)
    {
        if (pluginChain.Count < 2)
        {
            return false;
        }

        string? firstMatchedName = null;
        foreach (var entry in pluginChain)
        {
            if (!TryParseValidPluginKey(entry, out var entryName, out var hasVersion, out var version) ||
                (keyHasVersion && hasVersion && version != keyVersion) ||
                !AreNameAliases(entryName, keyName))
            {
                continue;
            }

            if (firstMatchedName is null)
            {
                firstMatchedName = entryName;
            }
            else if (!string.Equals(firstMatchedName, entryName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool AreNameAliases(string leftName, string rightName)
    {
        if (string.Equals(leftName, rightName, StringComparison.Ordinal))
        {
            return true;
        }

        if (TrySwapDomainOnName(leftName, out var swapped) &&
            string.Equals(swapped, rightName, StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var group in CrossToolAliasGroups)
        {
            if (Array.Exists(group, member => string.Equals(member, leftName, StringComparison.Ordinal)) &&
                Array.Exists(group, member => string.Equals(member, rightName, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TrySwapDomainOnName(string name, out string swappedName)
    {
        if (string.Equals(name, KubebuilderDomain, StringComparison.Ordinal))
        {
            swappedName = CubebuilderDomain;
            return true;
        }

        if (string.Equals(name, CubebuilderDomain, StringComparison.Ordinal))
        {
            swappedName = KubebuilderDomain;
            return true;
        }

        if (name.EndsWith(KubebuilderDomainSuffix, StringComparison.Ordinal))
        {
            swappedName = string.Concat(
                name.AsSpan(0, name.Length - KubebuilderDomainSuffix.Length),
                CubebuilderDomainSuffix);
            return true;
        }

        if (name.EndsWith(CubebuilderDomainSuffix, StringComparison.Ordinal))
        {
            swappedName = string.Concat(
                name.AsSpan(0, name.Length - CubebuilderDomainSuffix.Length),
                KubebuilderDomainSuffix);
            return true;
        }

        swappedName = name;
        return false;
    }

    public static void Validate(IPlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        ValidateName(plugin.Name);
        plugin.Version.Validate();

        if (plugin.SupportedProjectVersions is null || plugin.SupportedProjectVersions.Count == 0)
        {
            throw new InvalidOperationException($"Plugin '{KeyFor(plugin)}' must support at least one project version.");
        }

        foreach (var projectVersion in plugin.SupportedProjectVersions)
        {
            projectVersion.Validate();
        }
    }

    public static bool SupportsVersion(IPlugin plugin, ProjectVersion projectVersion)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        return plugin.SupportedProjectVersions.Any(v => v.CompareTo(projectVersion) == 0);
    }

    /// <summary>
    /// Computes the sorted intersection of <see cref="IPlugin.SupportedProjectVersions"/> across all given plugins.
    /// </summary>
    public static IReadOnlyList<ProjectVersion> CommonSupportedProjectVersions(IEnumerable<IPlugin> plugins)
    {
        ArgumentNullException.ThrowIfNull(plugins);
        var list = plugins as IReadOnlyList<IPlugin> ?? plugins.ToList();
        if (list.Count == 0)
        {
            return [];
        }

        var counts = new Dictionary<ProjectVersion, int>();
        foreach (var plugin in list)
        {
            foreach (var version in plugin.SupportedProjectVersions.Distinct())
            {
                counts[version] = counts.TryGetValue(version, out var current) ? current + 1 : 1;
            }
        }

        return counts
            .Where(kv => kv.Value == list.Count)
            .Select(kv => kv.Key)
            .OrderBy(v => v)
            .ToArray();
    }
}
