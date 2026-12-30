using System.Collections.Frozen;

namespace KubeMachinery.Schema;

/// <summary>
/// Single source of truth for built-in Kubernetes API groups and their domain mappings.
/// Aligns with upstream Kubebuilder's <c>coreGroups</c> (<c>pkg/plugins/golang/options.go</c>)
/// and standard Kubernetes in-tree API groups.
/// </summary>
public static class KubeBuiltInGroups
{
    public const string K8sIoDomain = "k8s.io";
    private const string K8sIoSuffix = ".k8s.io";

    private static readonly FrozenDictionary<string, string> ShortGroupToDomain =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // Empty / domainless built-in groups -> domain ""
            [""] = string.Empty,
            ["core"] = string.Empty,
            ["apps"] = string.Empty,
            ["batch"] = string.Empty,
            ["autoscaling"] = string.Empty,
            ["policy"] = string.Empty,
            ["extensions"] = string.Empty,

            // k8s.io built-in short groups -> domain "k8s.io"
            ["admission"] = K8sIoDomain,
            ["admissionregistration"] = K8sIoDomain,
            ["apidiscovery"] = K8sIoDomain,
            ["lifecycle"] = K8sIoDomain,
            ["meta"] = K8sIoDomain,
            ["storagemigration"] = K8sIoDomain,
            ["apiextensions"] = K8sIoDomain,
            ["apiregistration"] = K8sIoDomain,
            ["auditregistration"] = K8sIoDomain,
            ["authentication"] = K8sIoDomain,
            ["authorization"] = K8sIoDomain,
            ["certificates"] = K8sIoDomain,
            ["coordination"] = K8sIoDomain,
            ["discovery"] = K8sIoDomain,
            ["events"] = K8sIoDomain,
            ["flowcontrol.apiserver"] = K8sIoDomain,
            ["imagepolicy"] = K8sIoDomain,
            ["internal.apiserver"] = K8sIoDomain,
            ["metrics"] = K8sIoDomain,
            ["networking"] = K8sIoDomain,
            ["node"] = K8sIoDomain,
            ["rbac.authorization"] = K8sIoDomain,
            ["resource"] = K8sIoDomain,
            ["scheduling"] = K8sIoDomain,
            ["setting"] = K8sIoDomain,
            ["storage"] = K8sIoDomain
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Read-only mapping from built-in short group names to their canonical domain (<c>""</c> or <c>"k8s.io"</c>).
    /// </summary>
    public static IReadOnlyDictionary<string, string> GroupDomains => ShortGroupToDomain;

    /// <summary>
    /// Looks up the built-in Kubernetes domain (<c>""</c> or <c>"k8s.io"</c>) for a short or already-qualified group name.
    /// </summary>
    public static bool TryGetBuiltInDomain(string? group, out string domain) =>
        TryNormalizeBuiltInGroup(group, out _, out domain);

    /// <summary>
    /// Normalizes a built-in Kubernetes group (short or already <c>*.k8s.io</c>-qualified) into its canonical
    /// short group name and domain (<c>""</c> or <c>"k8s.io"</c>).
    /// </summary>
    public static bool TryNormalizeBuiltInGroup(string? group, out string shortGroup, out string domain)
    {
        if (group is null)
        {
            shortGroup = string.Empty;
            domain = string.Empty;
            return false;
        }

        if (group.Length == 0)
        {
            shortGroup = string.Empty;
            domain = string.Empty;
            return true;
        }

        if (string.IsNullOrWhiteSpace(group))
        {
            shortGroup = string.Empty;
            domain = string.Empty;
            return false;
        }

        var trimmed = group.Trim();
        if (ShortGroupToDomain.TryGetValue(trimmed, out var mappedDomain))
        {
            shortGroup = trimmed.ToLowerInvariant();
            domain = mappedDomain;
            return true;
        }

        if (TryStripK8sIoSuffix(trimmed, out var prefix) &&
            ShortGroupToDomain.TryGetValue(prefix, out mappedDomain) &&
            string.Equals(mappedDomain, K8sIoDomain, StringComparison.Ordinal))
        {
            shortGroup = prefix.ToLowerInvariant();
            domain = K8sIoDomain;
            return true;
        }

        shortGroup = string.Empty;
        domain = string.Empty;
        return false;
    }

    /// <summary>
    /// Determines whether <paramref name="group"/> (and optional <paramref name="domain"/>) identifies a built-in Kubernetes API group.
    /// </summary>
    public static bool IsBuiltInGroup(string? group, string? domain = null)
    {
        if (!TryGetBuiltInDomain(group, out var expectedDomain))
        {
            return false;
        }

        if (domain is null)
        {
            return true;
        }

        var trimmedDomain = domain.Trim();
        if (group!.Trim().EndsWith(K8sIoSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return trimmedDomain.Length == 0 ||
                   string.Equals(trimmedDomain, K8sIoDomain, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(trimmedDomain, expectedDomain, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Resolves the canonical Kubernetes wire API group from a <paramref name="group"/> and optional <paramref name="domain"/>.
    /// Maps <c>"core"</c> (with no custom domain) to <c>""</c>, appends <c>"k8s.io"</c> for built-in short groups when
    /// no custom domain is supplied, and never duplicates <c>".k8s.io"</c> on already-qualified group names.
    /// </summary>
    public static string ResolveApiGroup(string? group, string? domain = null)
    {
        var trimmedGroup = group?.Trim() ?? string.Empty;
        var trimmedDomain = domain?.Trim() ?? string.Empty;

        if (trimmedDomain.Length > 0)
        {
            if (trimmedGroup.Length == 0)
            {
                return trimmedDomain;
            }

            if (string.Equals(trimmedDomain, K8sIoDomain, StringComparison.OrdinalIgnoreCase))
            {
                if (TryStripK8sIoSuffix(trimmedGroup, out _))
                {
                    return TryNormalizeBuiltInGroup(trimmedGroup, out var sg, out _)
                        ? $"{sg}.{K8sIoDomain}"
                        : trimmedGroup;
                }

                if (TryNormalizeBuiltInGroup(trimmedGroup, out var shortBuiltIn, out var builtInDom) &&
                    string.Equals(builtInDom, K8sIoDomain, StringComparison.Ordinal))
                {
                    return $"{shortBuiltIn}.{K8sIoDomain}";
                }
            }

            return $"{trimmedGroup}.{trimmedDomain}";
        }

        if (trimmedGroup.Length == 0 || string.Equals(trimmedGroup, "core", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        if (TryNormalizeBuiltInGroup(trimmedGroup, out var normalizedShort, out var normalizedDomain))
        {
            return string.IsNullOrEmpty(normalizedDomain)
                ? normalizedShort
                : $"{normalizedShort}.{normalizedDomain}";
        }

        return trimmedGroup;
    }

    private static bool TryStripK8sIoSuffix(string group, out string prefix)
    {
        if (group.Length > K8sIoSuffix.Length &&
            group.EndsWith(K8sIoSuffix, StringComparison.OrdinalIgnoreCase))
        {
            prefix = group[..^K8sIoSuffix.Length];
            return true;
        }

        prefix = string.Empty;
        return false;
    }
}
