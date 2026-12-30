using System.Text.RegularExpressions;
using System.Text.Json.Serialization;
using KubeMachinery.Schema;
using KubeMachinery.Validation;

namespace Cubebuilder.Core.Model;

/// <summary>
/// Stores the Group - Domain - Version - Kind tuple that uniquely identifies a Kubebuilder resource.
/// </summary>
public sealed partial class Gvk : IEquatable<Gvk>
{
    public const string InternalVersion = "__internal";

    [JsonIgnore]
    public string Group { get; set; } = string.Empty;

    [JsonInclude]
    [JsonPropertyName("group")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string? GroupWire
    {
        get => string.IsNullOrEmpty(Group) ? null : Group;
        set => Group = value ?? string.Empty;
    }

    [JsonIgnore]
    public string Domain { get; set; } = string.Empty;

    [JsonInclude]
    [JsonPropertyName("domain")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string? DomainWire
    {
        get => string.IsNullOrEmpty(Domain) ? null : Domain;
        set => Domain = value ?? string.Empty;
    }

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    public Gvk()
    {
    }

    public Gvk(string group, string domain, string version, string kind)
    {
        Group = group ?? string.Empty;
        Domain = domain ?? string.Empty;
        Version = version ?? string.Empty;
        Kind = kind ?? string.Empty;
    }

    /// <summary>
    /// Returns the fully qualified Kubebuilder resource group (e.g. "cache.my.domain", "my.domain", "networking.k8s.io", or "apps").
    /// Avoids duplicating <c>.k8s.io</c> when <see cref="Group"/> is already qualified and <see cref="Domain"/> is <c>"k8s.io"</c>.
    /// </summary>
    public string QualifiedGroup()
    {
        if (string.IsNullOrEmpty(Domain))
        {
            return Group;
        }

        if (string.IsNullOrEmpty(Group))
        {
            return Domain;
        }

        if (string.Equals(Domain, KubeBuiltInGroups.K8sIoDomain, StringComparison.OrdinalIgnoreCase) &&
            Group.EndsWith("." + KubeBuiltInGroups.K8sIoDomain, StringComparison.OrdinalIgnoreCase))
        {
            return KubeBuiltInGroups.ResolveApiGroup(Group, Domain);
        }

        return $"{Group}.{Domain}";
    }

    /// <summary>
    /// Returns the canonical Kubernetes wire API group via <see cref="KubeBuiltInGroups.ResolveApiGroup"/>
    /// (mapping built-in <c>"core"</c> with empty domain to <c>""</c>, built-in <c>k8s.io</c> short groups
    /// such as <c>"networking"</c> to <c>"networking.k8s.io"</c>, and custom groups to <c>"{Group}.{Domain}"</c>).
    /// </summary>
    public string ResolveApiGroup() => KubeBuiltInGroups.ResolveApiGroup(Group, Domain);

    /// <summary>
    /// Determines whether this <see cref="Gvk"/>'s <see cref="Group"/> and <see cref="Domain"/> identify a built-in Kubernetes API group.
    /// </summary>
    [JsonIgnore]
    public bool IsBuiltInGroup =>
        KubeBuiltInGroups.IsBuiltInGroup(Group, string.IsNullOrEmpty(Domain) ? null : Domain);

    /// <summary>
    /// Resolves the canonical domain for <paramref name="group"/> using <see cref="KubeBuiltInGroups"/> as the single source of truth:
    /// built-in <c>k8s.io</c> groups (e.g. <c>"networking"</c>, <c>"rbac.authorization"</c>) resolve to <c>"k8s.io"</c>,
    /// domainless built-in groups (e.g. <c>"apps"</c>, <c>"core"</c>) resolve to <c>""</c>,
    /// and custom groups fall back to <paramref name="projectDomain"/>.
    /// </summary>
    public static string ResolveDomainForGroup(
        string? group,
        string? projectDomain,
        bool allowEmptyCoreGroup = false)
    {
        var trimmedGroup = group?.Trim() ?? string.Empty;
        var fallbackDomain = projectDomain?.Trim() ?? string.Empty;

        if (trimmedGroup.Length == 0)
        {
            return allowEmptyCoreGroup ? string.Empty : fallbackDomain;
        }

        return KubeBuiltInGroups.TryGetBuiltInDomain(trimmedGroup, out var builtInDomain)
            ? builtInDomain
            : fallbackDomain;
    }

    /// <summary>
    /// Returns a normalized <see cref="Gvk"/> whose <see cref="Domain"/> (when unset) is populated from
    /// <see cref="KubeBuiltInGroups"/> for built-in Kubernetes groups (<c>"k8s.io"</c> for <c>"networking"</c>,
    /// <c>""</c> for <c>"apps"</c> or <c>"core"</c>) and falls back to <paramref name="projectDomain"/> for custom groups.
    /// Also normalizes already-qualified <c>*.k8s.io</c> group names into <c>(shortGroup, "k8s.io")</c>.
    /// </summary>
    public Gvk WithBuiltInDomainFallback(string? projectDomain, bool allowEmptyCoreGroup = false)
    {
        var trimmedGroup = Group?.Trim() ?? string.Empty;
        var trimmedDomain = Domain?.Trim() ?? string.Empty;

        if (trimmedDomain.Length > 0)
        {
            if (string.Equals(trimmedDomain, KubeBuiltInGroups.K8sIoDomain, StringComparison.OrdinalIgnoreCase) &&
                trimmedGroup.Length > 0 &&
                KubeBuiltInGroups.TryNormalizeBuiltInGroup(trimmedGroup, out var normalizedShort, out var normalizedDom) &&
                string.Equals(normalizedDom, KubeBuiltInGroups.K8sIoDomain, StringComparison.Ordinal))
            {
                return new Gvk(normalizedShort, KubeBuiltInGroups.K8sIoDomain, Version, Kind);
            }

            return Copy();
        }

        if (trimmedGroup.Length == 0)
        {
            var resolvedEmptyGroupDomain = allowEmptyCoreGroup
                ? string.Empty
                : (projectDomain?.Trim() ?? string.Empty);
            return new Gvk(string.Empty, resolvedEmptyGroupDomain, Version, Kind);
        }

        if (KubeBuiltInGroups.TryNormalizeBuiltInGroup(trimmedGroup, out var shortGroup, out var builtInDomain))
        {
            return new Gvk(shortGroup, builtInDomain, Version, Kind);
        }

        return new Gvk(trimmedGroup, projectDomain?.Trim() ?? string.Empty, Version, Kind);
    }

    /// <summary>
    /// Attempts to normalize this <see cref="Gvk"/>'s <see cref="Group"/> as a built-in Kubernetes API group
    /// (ignoring any tentative project <see cref="Domain"/>), outputting the canonical <c>(shortGroup, builtInDomain)</c> <see cref="Gvk"/>.
    /// </summary>
    public bool TryResolveBuiltIn(out Gvk builtInGvk)
    {
        var trimmedGroup = Group?.Trim() ?? string.Empty;
        if (KubeBuiltInGroups.TryNormalizeBuiltInGroup(trimmedGroup, out var shortGroup, out var builtInDomain))
        {
            builtInGvk = new Gvk(shortGroup, builtInDomain, Version, Kind);
            return true;
        }

        builtInGvk = new Gvk();
        return false;
    }

    [GeneratedRegex(@"\A[A-Z][A-Za-z0-9]{0,62}\z")]
    private static partial Regex KindPattern();

    [GeneratedRegex(@"\Av[1-9][0-9]*((alpha|beta)[1-9][0-9]*)?\z")]
    private static partial Regex VersionPattern();

    private bool IsCoreGroup => string.IsNullOrEmpty(Domain)
        && (string.IsNullOrEmpty(Group) || string.Equals(Group, "core", StringComparison.OrdinalIgnoreCase));

    public void Validate()
    {
        if (!IsCoreGroup)
        {
            var groupErrors = KubeValidation.IsDns1123Subdomain(QualifiedGroup());
            if (groupErrors.Count > 0)
            {
                throw new InvalidOperationException($"Either Group or Domain is invalid: {string.Join("; ", groupErrors)}");
            }
        }

        if (string.IsNullOrEmpty(Version) || (Version != InternalVersion && !VersionPattern().IsMatch(Version)))
        {
            throw new InvalidOperationException($"Invalid API version '{Version}'. Expected v1, v1alpha1 or v1beta1 format.");
        }

        if (string.IsNullOrEmpty(Kind) || !KindPattern().IsMatch(Kind))
        {
            throw new InvalidOperationException($"Invalid Kind '{Kind}': expected 1-63 ASCII letters or digits starting with an uppercase letter.");
        }
    }

    public bool IsEqualTo(Gvk? other)
    {
        if (other is null)
        {
            return false;
        }

        return string.Equals(Group, other.Group, StringComparison.Ordinal)
               && string.Equals(Domain, other.Domain, StringComparison.Ordinal)
               && string.Equals(Version, other.Version, StringComparison.Ordinal)
               && string.Equals(Kind, other.Kind, StringComparison.Ordinal);
    }

    public Gvk Copy() => new(Group, Domain, Version, Kind);

    public GroupVersionKind ToGroupVersionKind() => new(ResolveApiGroup(), Version, Kind);

    public bool Equals(Gvk? other) => IsEqualTo(other);

    public override bool Equals(object? obj) => obj is Gvk other && IsEqualTo(other);

    public override int GetHashCode() => HashCode.Combine(Group, Domain, Version, Kind);

    public static bool operator ==(Gvk? left, Gvk? right) =>
        ReferenceEquals(left, right) || (left is not null && left.IsEqualTo(right));

    public static bool operator !=(Gvk? left, Gvk? right) => !(left == right);

    public override string ToString() => $"{QualifiedGroup()}/{Version}, Kind={Kind}";
}
