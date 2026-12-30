using System.Diagnostics.CodeAnalysis;
using KubeMachinery.Schema;

namespace Cubebuilder.Plugins.CSharp;

/// <summary>
/// Resolved metadata for a built-in Kubernetes API type in the default scheme.
/// </summary>
public sealed record ResolvedBuiltInType(
    string ShortGroup,
    string Domain,
    string ApiGroup,
    string Version,
    string Kind,
    string Plural,
    string ClrTypeFullName,
    string? ListClrTypeFullName,
    ResourceScope Scope);

/// <summary>
/// Native AOT-safe resolver mapping all built-in Kubernetes API groups (using
/// <see cref="KubeBuiltInGroups"/> as the single source of truth) to their exact
/// CLR types, plurals, and scopes.
/// </summary>
public static class BuiltInKubernetesTypes
{
    private static readonly Scheme DefaultScheme = Scheme.CreateDefault();

    /// <summary>
    /// Normalizes a built-in Kubernetes group (short name, CLI alias such as <c>rbac</c> or <c>flowcontrol</c>,
    /// or already <c>*.k8s.io</c>-qualified name) into its canonical <c>(shortGroup, domain)</c>.
    /// </summary>
    public static bool TryNormalizeGroup(string? group, out string shortGroup, out string domain)
    {
        // CLI aliases only. KubeMachinery owns the canonical groups and their domains.
        var canonical = group?.Trim().ToLowerInvariant() switch
        {
            "rbac" => "rbac.authorization",
            "flowcontrol" => "flowcontrol.apiserver",
            "apiserverinternal" => "internal.apiserver",
            _ => group
        };
        return KubeBuiltInGroups.TryNormalizeBuiltInGroup(canonical, out shortGroup, out domain);
    }

    /// <summary>
    /// Reports whether <paramref name="group"/> is explicitly qualified with <c>.k8s.io</c>
    /// and corresponds to a known built-in Kubernetes API group.
    /// </summary>
    public static bool IsQualifiedK8sIoGroup(string? group) =>
        !string.IsNullOrWhiteSpace(group) &&
        group.Trim().EndsWith("." + KubeBuiltInGroups.K8sIoDomain, StringComparison.OrdinalIgnoreCase) &&
        TryNormalizeGroup(group, out _, out var domain) &&
        string.Equals(domain, KubeBuiltInGroups.K8sIoDomain, StringComparison.Ordinal);

    /// <summary>
    /// Attempts to resolve a built-in Kubernetes API type by group, domain, project domain, version, and kind.
    /// Never overrides an explicit non-built-in custom domain.
    /// </summary>
    public static bool TryResolve(
        string? group,
        string? domain,
        string? projectDomain,
        string version,
        string kind,
        [NotNullWhen(true)] out ResolvedBuiltInType? resolved)
    {
        resolved = null;
        if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(kind))
        {
            return false;
        }

        if (!TryNormalizeGroup(group, out var shortGroup, out var builtInDomain))
        {
            return false;
        }

        var trimmedDomain = domain?.Trim() ?? string.Empty;
        var trimmedProjectDomain = projectDomain?.Trim() ?? string.Empty;

        // Allow built-in resolution only when domain is empty, equals the built-in domain,
        // or still holds the default project domain fallback.
        var domainAllowed = trimmedDomain.Length == 0
            || string.Equals(trimmedDomain, builtInDomain, StringComparison.OrdinalIgnoreCase)
            || (trimmedProjectDomain.Length > 0 && string.Equals(trimmedDomain, trimmedProjectDomain, StringComparison.OrdinalIgnoreCase));

        if (!domainAllowed)
        {
            return false;
        }

        var apiGroup = KubeBuiltInGroups.ResolveApiGroup(shortGroup, builtInDomain);
        var wireGvk = new GroupVersionKind(apiGroup, version.Trim(), kind.Trim());

        if (!DefaultScheme.TryGetEntry(wireGvk, out var entry))
        {
            return false;
        }

        resolved = new ResolvedBuiltInType(
            ShortGroup: shortGroup,
            Domain: builtInDomain,
            ApiGroup: apiGroup,
            Version: entry.Gvk.Version,
            Kind: entry.Gvk.Kind,
            Plural: entry.Gvr.Resource,
            ClrTypeFullName: entry.ClrType.FullName!,
            ListClrTypeFullName: entry.ListType?.FullName,
            Scope: entry.Scope);
        return true;
    }

    /// <summary>
    /// Reports whether the given Kubernetes wire <see cref="GroupVersionKind"/> is already registered in
    /// <see cref="Scheme.CreateDefault()"/>.
    /// </summary>
    public static bool IsInDefaultScheme(GroupVersionKind gvk) => DefaultScheme.TryGetEntry(gvk, out _);
}
