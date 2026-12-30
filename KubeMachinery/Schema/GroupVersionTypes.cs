using System.Text.Json;

namespace KubeMachinery.Schema;

/// <summary>
/// Refines a set of candidate <see cref="GroupVersionKind"/>s into a single desired conversion target.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime.GroupVersioner</c>.
/// </summary>
public interface IGroupVersioner
{
    bool TryGetTargetGvk(IReadOnlyList<GroupVersionKind> kinds, out GroupVersionKind target);
    string Identifier { get; }
}

/// <summary>
/// Identifies a Kubernetes API Group and Kind without forcing a version.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime/schema.GroupKind</c>.
/// </summary>
public readonly record struct GroupKind(string Group, string Kind)
{
    private readonly string? _group = Group;
    private readonly string? _kind = Kind;

    public string Group => _group ?? string.Empty;
    public string Kind => _kind ?? string.Empty;

    public bool Equals(GroupKind other) =>
        Group == other.Group && Kind == other.Kind;

    public override int GetHashCode() => HashCode.Combine(Group, Kind);

    public bool IsEmpty => string.IsNullOrEmpty(Group) && string.IsNullOrEmpty(Kind);

    public GroupVersionKind WithVersion(string version) => new(Group, version, Kind);

    public override string ToString() => string.IsNullOrEmpty(Group) ? Kind : $"{Kind}.{Group}";
}

/// <summary>
/// Identifies a Kubernetes API Group and Version (e.g. "apps/v1" or "v1" for core group).
/// </summary>
public readonly record struct GroupVersion(string Group, string Version) : IGroupVersioner
{
    /// <summary>
    /// Upstream convention for an unserialized internal API version (<c>runtime.APIVersionInternal</c>).
    /// </summary>
    public const string InternalVersion = "__internal";

    private readonly string? _group = Group;
    private readonly string? _version = Version;

    public string Group => _group ?? string.Empty;
    public string Version => _version ?? string.Empty;

    public bool Equals(GroupVersion other) =>
        Group == other.Group && Version == other.Version;

    public override int GetHashCode() => HashCode.Combine(Group, Version);

    public bool IsEmpty => string.IsNullOrEmpty(Group) && string.IsNullOrEmpty(Version);

    public string ApiVersion => string.IsNullOrEmpty(Group) ? Version : $"{Group}/{Version}";

    public string Identifier => ApiVersion;

    public bool TryGetTargetGvk(IReadOnlyList<GroupVersionKind> kinds, out GroupVersionKind target)
    {
        ArgumentNullException.ThrowIfNull(kinds);
        for (var i = 0; i < kinds.Count; i++)
        {
            var gvk = kinds[i];
            if (gvk.Group == Group && gvk.Version == Version)
            {
                target = gvk;
                return true;
            }
        }

        for (var i = 0; i < kinds.Count; i++)
        {
            var gvk = kinds[i];
            if (gvk.Group == Group)
            {
                target = WithKind(gvk.Kind);
                return true;
            }
        }

        target = default;
        return false;
    }

    public GroupVersionKind WithKind(string kind) => new(Group, Version, kind);

    public GroupVersionResource WithResource(string resource) => new(Group, Version, resource);

    public static bool TryParse(string? apiVersion, out GroupVersion result)
    {
        if (string.IsNullOrWhiteSpace(apiVersion))
        {
            result = default;
            return true;
        }

        var slashIndex = apiVersion.IndexOf('/');
        if (slashIndex < 0)
        {
            result = new GroupVersion(string.Empty, apiVersion.Trim());
            return true;
        }

        if (slashIndex != apiVersion.LastIndexOf('/'))
        {
            result = default;
            return false;
        }

        var group = apiVersion[..slashIndex].Trim();
        var version = apiVersion[(slashIndex + 1)..].Trim();
        result = new GroupVersion(group, version);
        return true;
    }

    public static GroupVersion Parse(string apiVersion)
    {
        if (!TryParse(apiVersion, out var result))
        {
            throw new FormatException($"Invalid group version '{apiVersion}'. Expected 'version' or 'group/version'.");
        }

        return result;
    }

    public override string ToString() => ApiVersion;
}

/// <summary>
/// Uniquely identifies a Kubernetes API Kind (Group, Version, Kind).
/// </summary>
public readonly record struct GroupVersionKind(string Group, string Version, string Kind)
{
    private readonly string? _group = Group;
    private readonly string? _version = Version;
    private readonly string? _kind = Kind;

    public string Group => _group ?? string.Empty;
    public string Version => _version ?? string.Empty;
    public string Kind => _kind ?? string.Empty;

    public bool Equals(GroupVersionKind other) =>
        Group == other.Group && Version == other.Version && Kind == other.Kind;

    public override int GetHashCode() => HashCode.Combine(Group, Version, Kind);

    public bool IsEmpty => string.IsNullOrEmpty(Group) && string.IsNullOrEmpty(Version) && string.IsNullOrEmpty(Kind);

    public GroupVersion GroupVersion => new(Group, Version);

    public GroupKind GroupKind => new(Group, Kind);

    public string ApiVersion => GroupVersion.ApiVersion;

    public static GroupVersionKind FromApiVersionAndKind(string apiVersion, string kind)
    {
        var gv = GroupVersion.Parse(apiVersion);
        return new GroupVersionKind(gv.Group, gv.Version, kind ?? string.Empty);
    }

    public override string ToString() => $"{Group}/{Version}, Kind={Kind}";
}

/// <summary>
/// Uniquely identifies a Kubernetes API Resource endpoint (Group, Version, plural Resource).
/// </summary>
public readonly record struct GroupVersionResource(string Group, string Version, string Resource)
{
    private readonly string? _group = Group;
    private readonly string? _version = Version;
    private readonly string? _resource = Resource;

    public string Group => _group ?? string.Empty;
    public string Version => _version ?? string.Empty;
    public string Resource => _resource ?? string.Empty;

    public bool Equals(GroupVersionResource other) =>
        Group == other.Group && Version == other.Version && Resource == other.Resource;

    public override int GetHashCode() => HashCode.Combine(Group, Version, Resource);

    public bool IsEmpty => string.IsNullOrEmpty(Group) && string.IsNullOrEmpty(Version) && string.IsNullOrEmpty(Resource);

    public GroupVersion GroupVersion => new(Group, Version);

    public string ApiVersion => GroupVersion.ApiVersion;

    public override string ToString() => $"{Group}/{Version}, Resource={Resource}";
}

/// <summary>
/// Represents a Kubernetes object key (Namespace and Name).
/// </summary>
public readonly record struct NamespacedName(string Namespace, string Name)
{
    private readonly string? _namespace = Namespace;
    private readonly string? _name = Name;

    public string Namespace => _namespace ?? string.Empty;
    public string Name => _name ?? string.Empty;

    public bool Equals(NamespacedName other) =>
        Namespace == other.Namespace && Name == other.Name;

    public override int GetHashCode() => HashCode.Combine(Namespace, Name);

    public bool IsEmpty => string.IsNullOrEmpty(Namespace) && string.IsNullOrEmpty(Name);

    public static NamespacedName FromObject(k8s.IKubernetesObject<k8s.Models.V1ObjectMeta> obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        return new NamespacedName(obj.Metadata?.NamespaceProperty ?? string.Empty, obj.Metadata?.Name ?? string.Empty);
    }

    public static NamespacedName Parse(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return default;
        }

        var idx = value.IndexOf('/');
        return idx < 0
            ? new NamespacedName(string.Empty, value)
            : new NamespacedName(value[..idx], value[(idx + 1)..]);
    }

    public override string ToString() => string.IsNullOrEmpty(Namespace) ? Name : $"{Namespace}/{Name}";
}

/// <summary>
/// Scope of a Kubernetes API resource.
/// </summary>
public enum ResourceScope
{
    Namespaced = 0,
    Cluster = 1
}

/// <summary>
/// Ordered list of desired <see cref="GroupVersion"/> targets.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime/schema.GroupVersions</c>.
/// </summary>
public sealed class GroupVersions : IGroupVersioner
{
    public IReadOnlyList<GroupVersion> Versions { get; }
    public string Identifier { get; }

    public GroupVersions(params GroupVersion[] versions)
        : this((IEnumerable<GroupVersion>)versions)
    {
    }

    public GroupVersions(IEnumerable<GroupVersion> versions)
    {
        ArgumentNullException.ThrowIfNull(versions);
        var list = versions.ToArray();
        Versions = list;
        Identifier = $"[{string.Join(',', list.Select(v => v.ApiVersion))}]";
    }

    public bool TryGetTargetGvk(IReadOnlyList<GroupVersionKind> kinds, out GroupVersionKind target)
    {
        ArgumentNullException.ThrowIfNull(kinds);
        List<GroupVersionKind>? targets = null;
        for (var i = 0; i < Versions.Count; i++)
        {
            if (!Versions[i].TryGetTargetGvk(kinds, out var candidate))
            {
                continue;
            }

            targets ??= [];
            targets.Add(candidate);
        }

        if (targets is null || targets.Count == 0)
        {
            target = default;
            return false;
        }

        if (targets.Count == 1)
        {
            target = targets[0];
            return true;
        }

        // Prefer an exact match with one of the input kinds, otherwise pick the first target.
        for (var i = 0; i < targets.Count; i++)
        {
            for (var j = 0; j < kinds.Count; j++)
            {
                if (targets[i] == kinds[j])
                {
                    target = kinds[j];
                    return true;
                }
            }
        }

        target = targets[0];
        return true;
    }

    public override string ToString() => Identifier;
}

/// <summary>
/// Standard <see cref="IGroupVersioner"/> factories mirroring <c>k8s.io/apimachinery/pkg/runtime</c>.
/// </summary>
public static class GroupVersioners
{
    /// <summary>
    /// Rejects all kinds passed to it. Mirrors <c>runtime.DisabledGroupVersioner</c>.
    /// </summary>
    public static IGroupVersioner Disabled { get; } = new DisabledGroupVersioner();

    /// <summary>
    /// Prefers <see cref="GroupVersion.InternalVersion"/> for the first matching kind.
    /// Mirrors <c>runtime.InternalGroupVersioner</c>.
    /// </summary>
    public static IGroupVersioner Internal { get; } = new InternalGroupVersioner();

    /// <summary>
    /// Returns <paramref name="target"/> for any kind matching one of <paramref name="acceptedGroupKinds"/>.
    /// An empty <see cref="GroupKind.Kind"/> matches any kind in that group.
    /// Mirrors <c>runtime.NewMultiGroupVersioner</c>.
    /// </summary>
    public static IGroupVersioner Multi(GroupVersion target, params GroupKind[] acceptedGroupKinds)
    {
        if (acceptedGroupKinds.Length == 0 ||
            (acceptedGroupKinds.Length == 1 && acceptedGroupKinds[0].Group == target.Group))
        {
            return target;
        }

        return new MultiGroupVersioner(target, acceptedGroupKinds, coerce: false);
    }

    /// <summary>
    /// Returns <paramref name="target"/> for any incoming kind, preferring those matching
    /// <paramref name="acceptedGroupKinds"/>. Mirrors <c>runtime.NewCoercingMultiGroupVersioner</c>.
    /// </summary>
    public static IGroupVersioner CoercingMulti(GroupVersion target, params GroupKind[] acceptedGroupKinds) =>
        new MultiGroupVersioner(target, acceptedGroupKinds, coerce: true);

    private sealed class DisabledGroupVersioner : IGroupVersioner
    {
        public string Identifier => "disabled";
        public bool TryGetTargetGvk(IReadOnlyList<GroupVersionKind> kinds, out GroupVersionKind target)
        {
            target = default;
            return false;
        }
        public override string ToString() => Identifier;
    }

    private sealed class InternalGroupVersioner : IGroupVersioner
    {
        public string Identifier => "internal";
        public bool TryGetTargetGvk(IReadOnlyList<GroupVersionKind> kinds, out GroupVersionKind target)
        {
            ArgumentNullException.ThrowIfNull(kinds);
            for (var i = 0; i < kinds.Count; i++)
            {
                if (kinds[i].Version == GroupVersion.InternalVersion)
                {
                    target = kinds[i];
                    return true;
                }
            }

            if (kinds.Count > 0)
            {
                target = new GroupVersionKind(kinds[0].Group, GroupVersion.InternalVersion, kinds[0].Kind);
                return true;
            }

            target = default;
            return false;
        }
        public override string ToString() => Identifier;
    }

    private sealed class MultiGroupVersioner : IGroupVersioner
    {
        private readonly GroupVersion _target;
        private readonly GroupKind[] _accepted;
        private readonly bool _coerce;

        public string Identifier { get; }

        public MultiGroupVersioner(GroupVersion target, GroupKind[] accepted, bool coerce)
        {
            _target = target;
            _accepted = [.. accepted];
            _coerce = coerce;
            Identifier = BuildIdentifier(target, _accepted, coerce);
        }

        public bool TryGetTargetGvk(IReadOnlyList<GroupVersionKind> kinds, out GroupVersionKind target)
        {
            ArgumentNullException.ThrowIfNull(kinds);
            for (var i = 0; i < kinds.Count; i++)
            {
                var src = kinds[i];
                for (var j = 0; j < _accepted.Length; j++)
                {
                    var accepted = _accepted[j];
                    if (accepted.Group != src.Group)
                    {
                        continue;
                    }
                    if (!string.IsNullOrEmpty(accepted.Kind) && accepted.Kind != src.Kind)
                    {
                        continue;
                    }

                    target = _target.WithKind(src.Kind);
                    return true;
                }
            }

            if (_coerce && kinds.Count > 0)
            {
                target = _target.WithKind(kinds[0].Kind);
                return true;
            }

            target = default;
            return false;
        }

        private static string BuildIdentifier(GroupVersion target, GroupKind[] accepted, bool coerce)
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("accepted", string.Join(',', accepted.Select(gk => gk.ToString())));
                writer.WriteString("coerce", coerce ? "true" : "false");
                writer.WriteString("name", "multi");
                writer.WriteString("target", target.ApiVersion);
                writer.WriteEndObject();
            }
            return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
        }

        public override string ToString() => Identifier;
    }
}
