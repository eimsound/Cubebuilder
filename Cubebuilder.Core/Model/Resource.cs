using System.Text.RegularExpressions;
using KubeMachinery.Inflection;
using KubeMachinery.Validation;

namespace Cubebuilder.Core.Model;

/// <summary>
/// Represents all metadata required to scaffold APIs, controllers, and webhooks for a Kubernetes resource.
/// </summary>
public sealed partial class Resource
{
    [GeneratedRegex(@"%\[(group|version|kind|plural|package-name)\]", RegexOptions.Compiled)]
    private static partial Regex PathTokenRegex();

    private Gvk _gvk = new();

    public Gvk Gvk
    {
        get => _gvk;
        set => _gvk = value ?? new Gvk();
    }

    public string Group
    {
        get => _gvk.Group;
        set => _gvk.Group = value ?? string.Empty;
    }

    public string Domain
    {
        get => _gvk.Domain;
        set => _gvk.Domain = value ?? string.Empty;
    }

    public string Version
    {
        get => _gvk.Version;
        set => _gvk.Version = value ?? string.Empty;
    }

    public string Kind
    {
        get => _gvk.Kind;
        set => _gvk.Kind = value ?? string.Empty;
    }

    public string Plural { get; set; } = string.Empty;

    public string Path { get; set; } = string.Empty;

    public ResourceApi? Api { get; set; }

    /// <summary>
    /// Legacy single-controller flag retained for backward compatibility with older PROJECT files.
    /// Prefer <see cref="Controllers"/>.
    /// </summary>
    public bool Controller { get; set; }

    public ResourceControllers? Controllers { get; set; }

    public ResourceWebhooks? Webhooks { get; set; }

    public bool External { get; set; }

    /// <summary>
    /// External package or module identifier (e.g. NuGet package ID or Go module path with optional @version).
    /// </summary>
    public string Package { get; set; } = string.Empty;

    public bool Core { get; set; }

    public void Validate()
    {
        Gvk.Validate();

        var pluralErrors = KubeValidation.IsDns1035Label(Plural);
        if (pluralErrors.Count > 0)
        {
            throw new InvalidOperationException($"Invalid Plural '{Plural}': {string.Join("; ", pluralErrors)}");
        }

        if (!Core && !External && Plural == Kind.ToLowerInvariant() && !IsRegularPlural())
        {
            throw new InvalidOperationException($"Invalid Plural '{Plural}': expected a plural resource name for '{Kind}'.");
        }

        if (External)
        {
            ValidateExternalPath(Path);
        }
        else if (!string.IsNullOrEmpty(Path))
        {
            ValidatePathFormat(Path, requireQualified: false);
        }

        if (Api is not null && !Api.IsEmpty())
        {
            Api.Validate();
        }

        if (Webhooks is not null && !Webhooks.IsEmpty())
        {
            Webhooks.Validate();
        }

        ValidateControllers();
    }

    private void ValidateControllers()
    {
        Controllers?.Validate();

        var names = GetControllerNames();
        var reconcilers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            var reconciler = ResourceControllers.NormalizeReconcilerName(name, Kind);
            if (reconcilers.TryGetValue(reconciler, out var existing))
            {
                throw new InvalidOperationException(
                    $"Invalid Controllers: controller name '{name}' conflicts with '{existing}': both generate {reconciler}.");
            }

            reconcilers[reconciler] = name;
        }
    }

    /// <summary>
    /// Migrates legacy fields (such as <see cref="Controller"/>) into the current format atomically.
    /// </summary>
    public void Migrate()
    {
        var migrated = Copy();

        if (migrated.Controller)
        {
            if (string.IsNullOrEmpty(migrated.Kind))
            {
                throw new InvalidOperationException("Cannot migrate legacy controller: Kind cannot be empty.");
            }

            migrated.Controllers ??= new ResourceControllers();
            var defaultName = ResourceControllers.DefaultControllerName(migrated.Kind);
            if (!migrated.Controllers.HasController(defaultName))
            {
                migrated.Controllers.AddController(defaultName);
            }

            migrated.Controller = false;
        }

        migrated.ValidateControllers();
        ApplyFrom(migrated);
    }

    public bool HasApi() => Api is not null && !string.IsNullOrEmpty(Api.CrdVersion);

    public bool HasController() => Controller || (Controllers is not null && !Controllers.IsEmpty());

    public bool HasControllerWithName(string name) =>
        GetControllerNames().Contains(name, StringComparer.Ordinal);

    public IReadOnlyList<string> GetControllerNames()
    {
        var list = new List<string>();
        if (Controllers is not null && !Controllers.IsEmpty())
        {
            list.AddRange(Controllers.Names);
        }

        if (Controller)
        {
            var defaultName = ResourceControllers.DefaultControllerName(Kind);
            if (!list.Contains(defaultName, StringComparer.Ordinal))
            {
                list.Add(defaultName);
            }
        }

        return list;
    }

    public bool HasDefaultingWebhook() => Webhooks is not null && Webhooks.Defaulting;

    public bool HasValidationWebhook() => Webhooks is not null && Webhooks.Validation;

    public bool HasConversionWebhook() => Webhooks is not null && Webhooks.Conversion;

    public bool IsRegularPlural() => string.Equals(Plural, RegularPlural(Kind), StringComparison.Ordinal);

    /// <summary>
    /// Returns a copy of this <see cref="Resource"/> with <see cref="Gvk"/> normalized via
    /// <see cref="Gvk.WithBuiltInDomainFallback"/> using <see cref="KubeMachinery.Schema.KubeBuiltInGroups"/>.
    /// </summary>
    public Resource WithBuiltInDomainFallback(string? projectDomain, bool allowEmptyCoreGroup = false)
    {
        var copy = Copy();
        copy.Gvk = Gvk.WithBuiltInDomainFallback(projectDomain, allowEmptyCoreGroup);
        return copy;
    }

    /// <summary>
    /// Returns the DNS-safe runtime controller name for this resource using <see cref="ResourceControllers.GetControllerName"/>.
    /// </summary>
    public string GetRuntimeControllerName(string? controllerName, bool multiGroup) =>
        ResourceControllers.GetControllerName(controllerName, Kind, Group, multiGroup);

    /// <summary>
    /// Returns a safe lowercase package identifier derived from <see cref="Group"/> (or <see cref="Domain"/> when Group is empty).
    /// </summary>
    public string PackageName()
    {
        var raw = string.IsNullOrEmpty(Group) ? Domain : Group;
        return raw.Replace("-", string.Empty, StringComparison.Ordinal)
                  .Replace(".", string.Empty, StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns a C# PascalCase namespace segment derived from <see cref="Group"/> (or <see cref="Domain"/> when Group is empty).
    /// </summary>
    public string NamespaceName()
    {
        var raw = string.IsNullOrEmpty(Group) ? Domain : Group;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var segments = raw.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var formatted = segments.Select(KubeInflector.Pascalize).Where(s => !string.IsNullOrEmpty(s));
        return string.Join('.', formatted);
    }

    /// <summary>
    /// Reports whether the controller <paramref name="name"/> on this resource collides with
    /// <paramref name="otherName"/> on <paramref name="other"/> (same filename stem or reconciler type name).
    /// </summary>
    public bool ControllerCollides(string name, Resource other, string otherName, bool multiGroup)
    {
        ArgumentNullException.ThrowIfNull(other);

        if (multiGroup && !string.Equals(Group, other.Group, StringComparison.Ordinal))
        {
            return false;
        }

        return string.Equals(
                   ResourceControllers.NormalizeFileName(name),
                   ResourceControllers.NormalizeFileName(otherName),
                   StringComparison.Ordinal)
               || string.Equals(
                   ResourceControllers.NormalizeReconcilerName(name, Kind),
                   ResourceControllers.NormalizeReconcilerName(otherName, other.Kind),
                   StringComparison.Ordinal);
    }

    public Resource Copy() => new()
    {
        Gvk = Gvk.Copy(),
        Plural = Plural,
        Path = Path,
        Api = Api?.Copy(),
        Controller = Controller,
        Controllers = Controllers?.Copy(),
        Webhooks = Webhooks?.Copy(),
        External = External,
        Package = Package,
        Core = Core
    };

    /// <summary>
    /// Atomically merges another resource with matching GVK and Plural into this resource.
    /// Leaves this instance unchanged if validation or merging fails.
    /// </summary>
    public void Update(Resource other)
    {
        ArgumentNullException.ThrowIfNull(other);

        if (!Gvk.IsEqualTo(other.Gvk))
        {
            throw new InvalidOperationException(
                $"Cannot update resource (GVK '{Gvk}') with non-matching GVK '{other.Gvk}'.");
        }

        if (!string.IsNullOrEmpty(other.Plural) && !string.Equals(Plural, other.Plural, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Cannot update resource (Plural '{Plural}') with non-matching Plural '{other.Plural}'.");
        }

        var merged = Copy();

        if (!string.IsNullOrEmpty(other.Path) && !string.Equals(merged.Path, other.Path, StringComparison.Ordinal))
        {
            if (string.IsNullOrEmpty(merged.Path))
            {
                merged.Path = other.Path;
            }
            else
            {
                throw new InvalidOperationException(
                    $"Cannot update resource (Path '{Path}') with non-matching Path '{other.Path}'.");
            }
        }

        if (other.Api is not null && !other.Api.IsEmpty())
        {
            merged.Api ??= new ResourceApi();
            merged.Api.Update(other.Api);
        }

        merged.Migrate();
        var incoming = other.Copy();
        incoming.Migrate();
        if (incoming.Controllers is not null && !incoming.Controllers.IsEmpty())
        {
            merged.Controllers ??= new ResourceControllers();
            merged.Controllers.Update(incoming.Controllers);
        }

        merged.ValidateControllers();

        if (other.Webhooks is not null && !other.Webhooks.IsEmpty())
        {
            merged.Webhooks ??= new ResourceWebhooks();
            merged.Webhooks.Update(other.Webhooks);
        }

        if (string.IsNullOrEmpty(merged.Package) && !string.IsNullOrEmpty(other.Package))
        {
            merged.Package = other.Package;
        }

        merged.External = merged.External || other.External;
        merged.Core = merged.Core || other.Core;

        if (merged.External)
        {
            ValidateExternalPath(merged.Path);
        }
        else if (!string.IsNullOrEmpty(merged.Path))
        {
            ValidatePathFormat(merged.Path, requireQualified: false);
        }

        ApplyFrom(merged);
    }

    /// <summary>
    /// Replaces resource path placeholders (<c>%[group]</c>, <c>%[version]</c>, <c>%[kind]</c>, <c>%[plural]</c>, <c>%[package-name]</c>)
    /// in a single pass.
    /// </summary>
    public string ApplyPathTemplate(string template)
    {
        ArgumentNullException.ThrowIfNull(template);

        return PathTokenRegex().Replace(template, match => match.Groups[1].Value switch
        {
            "group" => Group,
            "version" => Version,
            "kind" => Kind.ToLowerInvariant(),
            "plural" => Plural.ToLowerInvariant(),
            "package-name" => PackageName(),
            _ => match.Value
        });
    }

    /// <summary>
    /// Computes the regular lowercase plural form of a Kubernetes Kind via <see cref="KubeInflector.ResolveResourcePlural"/>.
    /// </summary>
    public static string RegularPlural(string kind) =>
        KubeInflector.ResolveResourcePlural(kind);

    private void ApplyFrom(Resource source)
    {
        Gvk = source.Gvk;
        Plural = source.Plural;
        Path = source.Path;
        Api = source.Api;
        Controller = source.Controller;
        Controllers = source.Controllers;
        Webhooks = source.Webhooks;
        External = source.External;
        Package = source.Package;
        Core = source.Core;
    }

    private static void ValidateExternalPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("Invalid Path: external resources must specify a path.");
        }

        if (path.Contains('@', StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Invalid Path: version specifiers belong in the Package field, not Path.");
        }

        ValidatePathFormat(path, requireQualified: true);
    }

    private static void ValidatePathFormat(string path, bool requireQualified)
    {
        if (path.Any(char.IsWhiteSpace))
        {
            throw new InvalidOperationException($"Invalid Path '{path}': must not contain whitespace.");
        }

        if (path.StartsWith('/') || path.EndsWith('/') || path.Contains("//", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Invalid Path '{path}': must not have leading, trailing, or empty path segments.");
        }

        if (path.Split(['/', '\\']).Any(static segment => segment == ".."))
        {
            throw new InvalidOperationException($"Invalid Path '{path}': must not contain '..' path traversal segments.");
        }

        if (requireQualified)
        {
            var slashIdx = path.IndexOf('/');
            if (slashIdx <= 0 || slashIdx == path.Length - 1)
            {
                // Allow either Go-style fully qualified import path (domain.tld/org/pkg) or C# dotted namespace (Org.Product.Api.V1)
                if (!path.Contains('.', StringComparison.Ordinal) || path.StartsWith('.') || path.EndsWith('.'))
                {
                    throw new InvalidOperationException(
                        $"Invalid Path '{path}': external resource path must be a qualified namespace or package path.");
                }
            }
            else
            {
                var firstSegment = path[..slashIdx];
                if (!firstSegment.Contains('.', StringComparison.Ordinal) || firstSegment.StartsWith('.'))
                {
                    throw new InvalidOperationException(
                        $"Invalid Path '{path}': external path must start with a qualified domain/root segment.");
                }
            }
        }
    }
}
