using ControllerTools.Loader;
using ControllerTools.Markers;
using KubeMachinery.Serialization;
using Microsoft.CodeAnalysis;

namespace ControllerTools.Rbac;

/// <summary>
/// Options for <see cref="RbacGenerator"/>.
/// </summary>
public sealed class RbacGeneratorOptions
{
    public string RoleName { get; set; } = "manager-role";
    public string FileName { get; set; } = "role.yaml";
    public string? HeaderText { get; set; }
}

/// <summary>
/// Output of <see cref="RbacGenerator"/>.
/// </summary>
public sealed record GeneratedRbacResult(
    string FileName,
    string YamlContent,
    IReadOnlyList<Dictionary<string, object?>> Manifests);

/// <summary>
/// Generates Kubernetes <c>rbac.authorization.k8s.io/v1</c> <c>ClusterRole</c> and <c>Role</c> manifests
/// from <c>[KubebuilderRbac]</c> attributes and <c>// +kubebuilder:rbac:...</c> comments.
/// </summary>
public sealed class RbacGenerator
{
    private readonly RbacGeneratorOptions _options;

    public RbacGenerator(RbacGeneratorOptions? options = null)
    {
        _options = options ?? new RbacGeneratorOptions();
    }

    public GeneratedRbacResult? Generate(LoadedCompilation loaded)
    {
        ArgumentNullException.ThrowIfNull(loaded);

        loaded.EnsureMarkersValid();
        var collected = CollectRules(loaded);
        if (collected.Count == 0)
        {
            return null;
        }

        // Group by (Namespace, EffectiveRoleName)
        var groups = collected
            .GroupBy(
                r => (Namespace: r.Namespace ?? string.Empty,
                      RoleName: string.IsNullOrWhiteSpace(r.RoleName) ? _options.RoleName : r.RoleName!),
                EqualityComparer<(string Namespace, string RoleName)>.Default)
            .OrderBy(g => string.IsNullOrEmpty(g.Key.Namespace) ? 0 : 1)
            .ThenBy(g => g.Key.Namespace, StringComparer.Ordinal)
            .ThenBy(g => g.Key.RoleName, StringComparer.Ordinal);

        var manifests = new List<Dictionary<string, object?>>();
        var yamlDocs = new List<string>();

        foreach (var group in groups)
        {
            var isClusterRole = string.IsNullOrEmpty(group.Key.Namespace);
            var mergedRules = MergeAndSortRules(group, isClusterRole, group.Key.Namespace, group.Key.RoleName);

            var metadata = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["name"] = group.Key.RoleName
            };
            if (!isClusterRole)
            {
                metadata["namespace"] = group.Key.Namespace;
            }

            var policyRules = mergedRules.Select(ToPolicyRuleDict).ToList();

            var manifest = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["apiVersion"] = "rbac.authorization.k8s.io/v1",
                ["kind"] = isClusterRole ? "ClusterRole" : "Role",
                ["metadata"] = metadata,
                ["rules"] = policyRules
            };

            manifests.Add(manifest);
            yamlDocs.Add(KubeYamlSerializer.Serialize(manifest));
        }

        var combined = "---\n" + KubeYamlSerializer.JoinYamlDocuments(yamlDocs);
        if (!string.IsNullOrWhiteSpace(_options.HeaderText))
        {
            combined = _options.HeaderText.TrimEnd() + "\n" + combined;
        }

        return new GeneratedRbacResult(_options.FileName, combined, manifests);
    }

    private static List<RbacRuleInfo> CollectRules(LoadedCompilation loaded)
    {
        var rules = new List<RbacRuleInfo>();

        // 1. All comment markers across all loaded files (captures file-level, type-level, and method-level comments once)
        foreach (var marker in loaded.AllCommentMarkers)
        {
            if (marker.Name.Equals("kubebuilder:rbac", StringComparison.OrdinalIgnoreCase))
            {
                if (MarkerExtractor.ParseRbacFromMarker(marker) is { } parsed)
                {
                    rules.Add(parsed);
                }
            }
        }

        // 2. Assembly-level [KubebuilderRbac] attributes
        foreach (var compilation in loaded.Compilations)
        {
            foreach (var attr in compilation.Assembly.GetAttributes())
            {
                if (MarkerExtractor.IsRbacAttribute(attr))
                {
                    rules.Add(MarkerExtractor.ParseRbacFromAttribute(attr));
                }
            }
        }

        // 3. Type-level and member-level [KubebuilderRbac] attributes
        foreach (var type in loaded.DeclaredTypes)
        {
            foreach (var attr in type.GetAttributes())
            {
                if (MarkerExtractor.IsRbacAttribute(attr))
                {
                    rules.Add(MarkerExtractor.ParseRbacFromAttribute(attr));
                }
            }

            foreach (var member in type.GetMembers())
            {
                if (member is INamedTypeSymbol)
                {
                    continue; // Nested types are already in DeclaredTypes
                }

                foreach (var attr in member.GetAttributes())
                {
                    if (MarkerExtractor.IsRbacAttribute(attr))
                    {
                        rules.Add(MarkerExtractor.ParseRbacFromAttribute(attr));
                    }
                }
            }
        }

        return rules;
    }

    private static List<NormalizedRule> MergeAndSortRules(
        IEnumerable<RbacRuleInfo> rawRules,
        bool isClusterRole,
        string ns,
        string roleName)
    {
        // Step 1: Normalize each rule (core -> "", deduplicate, sort each field)
        var normalized = new List<NormalizedRule>();
        foreach (var r in rawRules)
        {
            var groups = r.Groups
                .Select(NormalizeGroup)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(g => g, StringComparer.Ordinal)
                .ToList();

            var resources = NonEmptySorted(r.Resources);
            var resourceNames = NonEmptySorted(r.ResourceNames);
            var verbs = NonEmptySorted(r.Verbs);
            var urls = NonEmptySorted(r.Urls);
            var role = isClusterRole ? $"ClusterRole '{roleName}'" : $"Role '{ns}/{roleName}'";

            if (verbs.Count == 0)
            {
                throw new InvalidOperationException($"{r.Location}: RBAC rule for {role} must specify at least one verb.");
            }

            if (resources.Count == 0 && urls.Count == 0)
            {
                throw new InvalidOperationException($"{r.Location}: RBAC rule for {role} must specify resources or urls.");
            }

            if (resources.Count == 0 && (groups.Count > 0 || resourceNames.Count > 0))
            {
                throw new InvalidOperationException(
                    $"{r.Location}: RBAC rule for {role} specifies groups or resourceNames without resources.");
            }

            if (urls.Count > 0 && !isClusterRole)
            {
                throw new InvalidOperationException(
                    $"{r.Location}: RBAC rule for namespaced {role} cannot specify nonResourceURLs ({string.Join(", ", urls)}). nonResourceURLs are only valid on ClusterRole.");
            }

            // The API server rejects rules that mix resources and URLs, so they become two rules.
            if (urls.Count > 0)
            {
                normalized.Add(new NormalizedRule([], [], [], FoldWildcard(verbs), urls));
            }

            if (resources.Count > 0)
            {
                // A resource PolicyRule must always emit apiGroups (defaulting to the core group [""] when omitted).
                if (groups.Count == 0)
                {
                    groups.Add(string.Empty);
                }

                // Split multi-resource markers into single-resource rules before the 4-pass merge (ref/controller-tools/pkg/rbac/parser.go:275-286).
                foreach (var resource in resources)
                {
                    normalized.Add(new NormalizedRule([.. groups], [resource], [.. resourceNames], FoldWildcard(verbs), []));
                }
            }
        }

        // Step 2: Merge rules with identical (Groups, Resources, ResourceNames, Urls) -> union Verbs
        var byTarget = new Dictionary<string, NormalizedRule>(StringComparer.Ordinal);
        foreach (var rule in normalized)
        {
            var key = $"{JoinKey(rule.Groups)}|{JoinKey(rule.Resources)}|{JoinKey(rule.ResourceNames)}|{JoinKey(rule.Urls)}";
            if (byTarget.TryGetValue(key, out var existing))
            {
                existing.Verbs = FoldWildcard(UnionSorted(existing.Verbs, rule.Verbs));
            }
            else
            {
                byTarget[key] = rule;
            }
        }

        // Step 3: Merge resource rules with identical (Groups, ResourceNames, Verbs) -> union Resources
        var byGroupVerbs = new Dictionary<string, NormalizedRule>(StringComparer.Ordinal);
        var urlRules = new List<NormalizedRule>();
        foreach (var rule in byTarget.Values)
        {
            if (rule.Urls.Count > 0)
            {
                urlRules.Add(rule);
                continue;
            }

            var key = $"{JoinKey(rule.Groups)}|{JoinKey(rule.ResourceNames)}|{JoinKey(rule.Verbs)}";
            if (byGroupVerbs.TryGetValue(key, out var existing))
            {
                existing.Resources = UnionSorted(existing.Resources, rule.Resources);
            }
            else
            {
                byGroupVerbs[key] = rule;
            }
        }

        // Step 4: Merge resource rules with identical (Resources, ResourceNames, Verbs) -> union Groups
        var byResourceVerbs = new Dictionary<string, NormalizedRule>(StringComparer.Ordinal);
        foreach (var rule in byGroupVerbs.Values)
        {
            var key = $"{JoinKey(rule.Resources)}|{JoinKey(rule.ResourceNames)}|{JoinKey(rule.Verbs)}";
            if (byResourceVerbs.TryGetValue(key, out var existing))
            {
                existing.Groups = UnionSorted(existing.Groups, rule.Groups);
            }
            else
            {
                byResourceVerbs[key] = rule;
            }
        }

        // Step 5: Merge URL rules with identical Verbs -> union Urls
        var byUrlVerbs = new Dictionary<string, NormalizedRule>(StringComparer.Ordinal);
        foreach (var rule in urlRules)
        {
            var key = JoinKey(rule.Verbs);
            if (byUrlVerbs.TryGetValue(key, out var existing))
            {
                existing.Urls = UnionSorted(existing.Urls, rule.Urls);
            }
            else
            {
                byUrlVerbs[key] = rule;
            }
        }

        var combined = byResourceVerbs.Values.Concat(byUrlVerbs.Values).ToList();
        combined.Sort(CompareRules);
        return combined;
    }

    private static Dictionary<string, object?> ToPolicyRuleDict(NormalizedRule rule)
    {
        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (rule.Groups.Count > 0) dict["apiGroups"] = rule.Groups;
        if (rule.Urls.Count > 0) dict["nonResourceURLs"] = rule.Urls;
        if (rule.ResourceNames.Count > 0) dict["resourceNames"] = rule.ResourceNames;
        if (rule.Resources.Count > 0) dict["resources"] = rule.Resources;
        if (rule.Verbs.Count > 0) dict["verbs"] = rule.Verbs;
        return dict;
    }

    private static string NormalizeGroup(string group)
    {
        var trimmed = group.Trim();
        return trimmed.Equals("core", StringComparison.OrdinalIgnoreCase) ? string.Empty : trimmed;
    }

    private static List<string> NonEmptySorted(List<string> values) =>
        values.Select(x => x.Trim())
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

    /// <summary><c>*</c> already grants every verb, so listing others next to it is redundant.</summary>
    private static List<string> FoldWildcard(List<string> verbs) => verbs.Contains("*") ? ["*"] : verbs;

    private static List<string> UnionSorted(List<string> a, List<string> b) =>
        a.Concat(b).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();

    private static string JoinKey(List<string> list) => string.Join("\u001F", list);

    private static int CompareRules(NormalizedRule a, NormalizedRule b)
    {
        var c = CompareLists(a.Groups, b.Groups);
        if (c != 0) return c;
        c = CompareLists(a.Urls, b.Urls);
        if (c != 0) return c;
        c = CompareLists(a.Resources, b.Resources);
        if (c != 0) return c;
        c = CompareLists(a.ResourceNames, b.ResourceNames);
        if (c != 0) return c;
        return CompareLists(a.Verbs, b.Verbs);
    }

    private static int CompareLists(List<string> a, List<string> b)
    {
        var min = Math.Min(a.Count, b.Count);
        for (var i = 0; i < min; i++)
        {
            var cmp = StringComparer.Ordinal.Compare(a[i], b[i]);
            if (cmp != 0) return cmp;
        }

        return a.Count.CompareTo(b.Count);
    }

    private sealed class NormalizedRule(
        List<string> groups,
        List<string> resources,
        List<string> resourceNames,
        List<string> verbs,
        List<string> urls)
    {
        public List<string> Groups { get; set; } = groups;
        public List<string> Resources { get; set; } = resources;
        public List<string> ResourceNames { get; set; } = resourceNames;
        public List<string> Verbs { get; set; } = verbs;
        public List<string> Urls { get; set; } = urls;
    }
}
