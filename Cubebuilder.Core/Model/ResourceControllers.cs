using System.Collections;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using KubeMachinery.Validation;

namespace Cubebuilder.Core.Model;

/// <summary>
/// Represents a single named controller associated with a resource.
/// </summary>
public sealed class ControllerEntry
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    public ControllerEntry()
    {
    }

    public ControllerEntry(string name)
    {
        Name = name ?? string.Empty;
    }

    public void Validate()
    {
        if (string.IsNullOrEmpty(Name))
        {
            throw new InvalidOperationException("Controller name cannot be empty.");
        }

        var errors = KubeValidation.IsDns1035Label(Name);
        if (errors.Count > 0)
        {
            throw new InvalidOperationException($"Invalid controller name '{Name}': {string.Join(", ", errors)}");
        }
    }

    public ControllerEntry Copy() => new(Name);
}

/// <summary>
/// Holds a collection of named controllers for a single resource (Kubebuilder v4 multi-controller support).
/// </summary>
public sealed class ResourceControllers : IEnumerable<ControllerEntry>
{
    private readonly List<ControllerEntry> _entries = [];

    public ResourceControllers()
    {
    }

    public ResourceControllers(IEnumerable<ControllerEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        foreach (var entry in entries)
        {
            _entries.Add(entry.Copy());
        }
    }

    public ResourceControllers(IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        foreach (var name in names)
        {
            _entries.Add(new ControllerEntry(name));
        }
    }

    public IReadOnlyList<ControllerEntry> Entries => _entries;

    public IReadOnlyList<string> Names => _entries.Select(e => e.Name).ToArray();

    public int Count => _entries.Count;

    public bool IsEmpty() => _entries.Count == 0;

    public bool HasController(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        return _entries.Any(e => string.Equals(e.Name, name, StringComparison.Ordinal));
    }

    public void AddController(string name)
    {
        var entry = new ControllerEntry(name);
        entry.Validate();

        if (HasController(name))
        {
            throw new InvalidOperationException($"Controller with name '{name}' already exists.");
        }

        _entries.Add(entry);
    }

    public void Validate()
    {
        if (IsEmpty())
        {
            return;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in _entries)
        {
            entry.Validate();
            if (!seen.Add(entry.Name))
            {
                throw new InvalidOperationException($"Duplicate controller name '{entry.Name}'.");
            }
        }
    }

    public void Update(ResourceControllers? other)
    {
        if (other is null || other.IsEmpty())
        {
            return;
        }

        foreach (var entry in other._entries)
        {
            if (!HasController(entry.Name))
            {
                _entries.Add(entry.Copy());
            }
        }
    }

    public ResourceControllers Copy() => new(_entries);

    /// <summary>
    /// Returns the default controller name for a resource kind (lowercase kind).
    /// </summary>
    public static string DefaultControllerName(string kind) => (kind ?? string.Empty).ToLowerInvariant();

    /// <summary>
    /// Normalizes a controller name into a filename stem by replacing hyphens with underscores.
    /// </summary>
    public static string NormalizeFileName(string controllerName) =>
        (controllerName ?? string.Empty).Replace('-', '_');

    /// <summary>
    /// Converts a controller name into a PascalCase reconciler type name.
    /// Returns "{Kind}Reconciler" when the controller name is empty or matches the default controller name.
    /// </summary>
    public static string NormalizeReconcilerName(string? controllerName, string kind)
    {
        if (string.IsNullOrEmpty(controllerName) ||
            string.Equals(controllerName, DefaultControllerName(kind), StringComparison.Ordinal))
        {
            return $"{kind}Reconciler";
        }

        var parts = controllerName.Split('-', StringSplitOptions.RemoveEmptyEntries);
        var sb = new StringBuilder();
        foreach (var part in parts)
        {
            sb.Append(char.ToUpperInvariant(part[0]));
            if (part.Length > 1)
            {
                sb.Append(part[1..]);
            }
        }

        sb.Append("Reconciler");
        return sb.ToString();
    }

    private const int ShortenedNameHashBytes = 4; // 8 lowercase hex chars

    /// <summary>
    /// Sanitizes a group name into a DNS-1123 safe lowercase dasherized prefix
    /// (e.g. <c>"rbac.authorization"</c> -&gt; <c>"rbac-authorization"</c>,
    /// <c>"networking.k8s.io"</c> -&gt; <c>"networking-k8s-io"</c>,
    /// <c>"audit+log/api"</c> -&gt; <c>"audit-log-api"</c>,
    /// <c>"a--b"</c> -&gt; <c>"a--b"</c>).
    /// Preserves valid lowercase ASCII alphanumerics and existing hyphens verbatim without collapsing
    /// consecutive hyphens, replaces each non-<c>[a-z0-9-]</c> character with <c>'-'</c>, and trims
    /// leading/trailing <c>'-'</c>.
    /// </summary>
    public static string NormalizeGroupPrefix(string? group)
    {
        if (string.IsNullOrWhiteSpace(group))
        {
            return string.Empty;
        }

        var trimmed = group.AsSpan().Trim();
        var buffer = trimmed.Length <= 256 ? stackalloc char[trimmed.Length] : new char[trimmed.Length];

        for (var i = 0; i < trimmed.Length; i++)
        {
            var raw = trimmed[i];
            var ch = raw is >= 'A' and <= 'Z' ? (char)(raw + ('a' - 'A')) : raw;
            buffer[i] = ch is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'
                ? ch
                : '-';
        }

        var sanitized = ((ReadOnlySpan<char>)buffer).Trim('-');
        return sanitized.IsEmpty ? string.Empty : new string(sanitized);
    }

    /// <summary>
    /// Returns the runtime controller name, prefixed with the DNS-safe dasherized lowercase group in multigroup projects,
    /// validating explicit user-provided controller names and deterministically shortening generated runtime names
    /// exceeding <see cref="KubeValidation.Dns1123LabelMaxLength"/> (63 characters).
    /// </summary>
    public static string GetControllerName(string? controllerName, string kind, string group, bool multiGroup)
    {
        string name;
        if (!string.IsNullOrEmpty(controllerName))
        {
            new ControllerEntry(controllerName).Validate();
            name = controllerName;
        }
        else
        {
            name = NormalizeGroupPrefix(DefaultControllerName(kind));
        }

        if (multiGroup && !string.IsNullOrEmpty(group))
        {
            var groupPrefix = NormalizeGroupPrefix(group);
            if (!string.IsNullOrEmpty(groupPrefix))
            {
                var combined = string.IsNullOrEmpty(name) ? groupPrefix : $"{groupPrefix}-{name}";
                var hashSource = $"{group.Trim().ToLowerInvariant()}/{name}";
                return EnsureDns1123LabelMaxLength(combined, hashSource);
            }
        }

        return EnsureDns1123LabelMaxLength(name, name);
    }

    private static string EnsureDns1123LabelMaxLength(string label, string hashSource)
    {
        if (string.IsNullOrEmpty(label) || label.Length <= KubeValidation.Dns1123LabelMaxLength)
        {
            return label;
        }

        const int hashHexLength = ShortenedNameHashBytes * 2;
        var maxPrefixLength = KubeValidation.Dns1123LabelMaxLength - 1 - hashHexLength;

        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(hashSource), digest);
        var hashSuffix = Convert.ToHexStringLower(digest[..ShortenedNameHashBytes]);

        var prefix = label.AsSpan(0, maxPrefixLength).TrimEnd('-');
        return $"{prefix}-{hashSuffix}";
    }

    public IEnumerator<ControllerEntry> GetEnumerator() => _entries.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
