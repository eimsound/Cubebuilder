using System.Text.RegularExpressions;
using ControllerTools.Loader;
using ControllerTools.Markers;
using KubeMachinery.Inflection;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using KubeMachinery.Validation;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ControllerTools.Crd;

/// <summary>
/// Options for <see cref="CrdGenerator"/>.
/// </summary>
public sealed class CrdGeneratorOptions
{
    public List<string> CrdVersions { get; } = ["v1"];
    public int? MaxDescLen { get; set; }
    public bool IgnoreUnexportedFields { get; set; }
    public bool AllowDangerousTypes { get; set; }
    public bool GenerateEmbeddedObjectMeta { get; set; }
    public bool? DeprecatedV1beta1CompatibilityPreserveUnknownFields { get; set; }
    public bool OmitToolVersion { get; set; }
    public string ToolVersion { get; set; } = GeneratorVersion.Current;
    public string? HeaderText { get; set; }
}

/// <summary>
/// A generated CustomResourceDefinition manifest file.
/// </summary>
public sealed record GeneratedCrd(
    string FileName,
    string Group,
    string Kind,
    string Plural,
    string YamlContent,
    Dictionary<string, object?> Document);

/// <summary>
/// Generates Kubernetes <c>apiextensions.k8s.io/v1</c> <c>CustomResourceDefinition</c> YAML manifests
/// from Roslyn-loaded C# CustomResource types, grouping multiple versions of the same (Group, Kind)
/// into a single multi-version CRD manifest.
/// </summary>
public sealed partial class CrdGenerator
{
    private const string SupportedCrdVersion = "v1";
    private static readonly string[] PrintColumnTypes = ["integer", "number", "string", "boolean", "date"];

    private readonly CrdGeneratorOptions _options;

    public CrdGenerator(CrdGeneratorOptions? options = null)
    {
        _options = options ?? new CrdGeneratorOptions();
    }

    public List<GeneratedCrd> Generate(LoadedCompilation loaded, Func<string?>? readHeader = null)
    {
        ArgumentNullException.ThrowIfNull(loaded);

        if (_options.CrdVersions is not [SupportedCrdVersion])
        {
            throw new InvalidOperationException(
                $"Unsupported crdVersions '{string.Join(';', _options.CrdVersions)}'. Only '{SupportedCrdVersion}' exists since Kubernetes 1.22.");
        }

        var discovered = DiscoverVersions(loaded);
        if (discovered.Count == 0)
        {
            return [];
        }

        // Like controller-gen, read once after discovering kinds and before building their schemas.
        var headerText = readHeader?.Invoke() ?? _options.HeaderText;

        // Group multiple versions of the same (Group, Kind)
        var groups = discovered
            .GroupBy(d => (Group: d.Group.ToLowerInvariant(), Kind: d.Kind),
                EqualityComparer<(string Group, string Kind)>.Default)
            .OrderBy(g => g.Key.Group, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Kind, StringComparer.Ordinal);

        var schemaBuilder = new SchemaBuilder(new SchemaBuilderOptions
        {
            MaxDescLen = _options.MaxDescLen,
            IgnoreUnexportedFields = _options.IgnoreUnexportedFields,
            AllowDangerousTypes = _options.AllowDangerousTypes,
            GenerateEmbeddedObjectMeta = _options.GenerateEmbeddedObjectMeta
        }, loaded);

        var results = new List<GeneratedCrd>();

        foreach (var group in groups)
        {
            var versions = group
                .OrderBy(v => v.Version, KubeVersionComparer.Instance)
                .ToList();

            var crd = BuildMultiVersionCrd(versions, schemaBuilder, headerText);
            results.Add(crd);
        }

        // Two kinds that resolve to the same plural would silently overwrite each other's manifest.
        if (results.GroupBy(c => (c.Group, c.Plural)).FirstOrDefault(g => g.Count() > 1) is { } collision)
        {
            throw new InvalidOperationException(
                $"CRDs {string.Join(" and ", collision.Select(c => $"'{c.Kind}'"))} both resolve to '{collision.Key.Plural}.{collision.Key.Group}'. " +
                "Set a distinct plural on one of them.");
        }

        return results;
    }

    internal static List<DiscoveredCrdVersion> DiscoverVersions(LoadedCompilation loaded)
    {
        loaded.EnsureMarkersValid();

        var discovered = new List<DiscoveredCrdVersion>();
        foreach (var type in loaded.DeclaredTypes)
        {
            var meta = MarkerExtractor.ExtractTypeMetadata(type);
            var dirMarkers = loaded.GetDirectoryMarkersForType(type);
            if (meta.IsSkipVersion || dirMarkers?.Skip == true || !RootTypes.IsRoot(type, meta, loaded.ResolutionHint))
            {
                continue;
            }

            UnresolvedTypes.ThrowIfBaseUnresolved(type, loaded.ResolutionHint);
            discovered.Add(ResolveCrdVersion(type, meta, dirMarkers));
        }

        return discovered;
    }

    private GeneratedCrd BuildMultiVersionCrd(List<DiscoveredCrdVersion> versions, SchemaBuilder schemaBuilder, string? headerText)
    {
        var kind = versions[0].Kind;
        var group = versions[0].Group;

        if (string.IsNullOrWhiteSpace(group))
        {
            throw new InvalidOperationException(
                $"CRD '{kind}' must specify a non-empty API group (via [KubebuilderResource(Group = ...)], +kubebuilder:resource:group=..., or +groupName=...).");
        }

        // Check for duplicate version names
        var duplicateVersion = versions
            .GroupBy(v => v.Version, StringComparer.Ordinal)
            .FirstOrDefault(g => g.Count() > 1);
        if (duplicateVersion is not null)
        {
            throw new InvalidOperationException(
                $"CRD '{group}/{kind}' defines duplicate version '{duplicateVersion.Key}'.");
        }

        // Enforce at least one served version
        if (versions.All(v => v.Meta.IsUnservedVersion))
        {
            throw new InvalidOperationException(
                $"CRD '{group}/{kind}' has no served versions. At least one version must be served.");
        }

        // Enforce consistent scope across versions
        var explicitScopes = versions
            .Where(v => v.Meta.Resource?.Scope is not null)
            .Select(v => v.Meta.Resource!.Scope!.Value)
            .Distinct()
            .ToList();
        if (explicitScopes.Count > 1)
        {
            throw new InvalidOperationException(
                $"CRD '{group}/{kind}' has conflicting scopes across versions ({string.Join(", ", explicitScopes)}). All versions must share the same scope.");
        }

        // Enforce exactly 1 storage version (single-version CRD defaults to storage: true)
        var storageVersions = versions.Where(v => v.Meta.IsStorageVersion).ToList();
        if (storageVersions.Count > 1)
        {
            throw new InvalidOperationException(
                $"CRD '{group}/{kind}' has multiple storage versions ({string.Join(", ", storageVersions.Select(v => v.Version))}). Exactly one version must be marked as the storage version.");
        }

        if (storageVersions.Count == 0 && versions.Count > 1)
        {
            throw new InvalidOperationException(
                $"Multi-version CRD '{group}/{kind}' ({string.Join(", ", versions.Select(v => v.Version))}) has no storage version. Mark exactly one version with [KubebuilderStorageVersion] or +kubebuilder:storageversion.");
        }

        // Primary version is the storage version (or the sole version for single-version CRDs)
        var primary = storageVersions.Count == 1 ? storageVersions[0] : versions[0];

        // A name on the primary version wins; otherwise any version may supply it. Resolution itself is shared with the runtime Scheme.
        var named = versions.Prepend(primary).FirstOrDefault(v => v.ExplicitPlural is not null || v.ExplicitPath is not null) ?? primary;
        var plural = KubeInflector.ResolveResourcePlural(kind, named.ExplicitPlural, named.ExplicitPath);
        var singular = versions.Prepend(primary).Select(v => v.ExplicitSingular).FirstOrDefault(s => s is not null)
                       ?? kind.ToLowerInvariant();
        var listKind = $"{kind}List";

        var scope = explicitScopes.Count == 1 && explicitScopes[0] == ResourceScope.Cluster
            ? "Cluster"
            : "Namespaced";

        var shortNames = versions
            .SelectMany(v => v.Meta.Resource?.ShortNames ?? [])
            .Distinct(StringComparer.Ordinal)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();

        var categories = versions
            .SelectMany(v => v.Meta.Resource?.Categories ?? [])
            .Distinct(StringComparer.Ordinal)
            .OrderBy(c => c, StringComparer.Ordinal)
            .ToList();

        ValidateNames(primary, versions, plural, singular, shortNames, categories);

        var versionEntries = new List<object?>();
        for (var i = 0; i < versions.Count; i++)
        {
            var v = versions[i];
            var isStorage = ReferenceEquals(v, primary);
            var isServed = !v.Meta.IsUnservedVersion;

            ValidateColumns(v);

            var versionObj = new Dictionary<string, object?>(StringComparer.Ordinal);

            if (v.Meta.PrintColumns.Count > 0)
            {
                var columns = new List<object?>();
                foreach (var col in v.Meta.PrintColumns)
                {
                    var colDict = new Dictionary<string, object?>(StringComparer.Ordinal);
                    if (!string.IsNullOrEmpty(col.Description)) colDict["description"] = col.Description;
                    if (!string.IsNullOrEmpty(col.Format)) colDict["format"] = col.Format;
                    colDict["jsonPath"] = col.JsonPath;
                    colDict["name"] = col.Name;
                    if (col.Priority != 0) colDict["priority"] = col.Priority;
                    colDict["type"] = col.Type;
                    columns.Add(colDict);
                }

                versionObj["additionalPrinterColumns"] = columns;
            }

            if (v.Meta.IsDeprecated)
            {
                versionObj["deprecated"] = true;
                if (!string.IsNullOrEmpty(v.Meta.DeprecationWarning))
                {
                    versionObj["deprecationWarning"] = v.Meta.DeprecationWarning;
                }
            }

            versionObj["name"] = v.Version;
            versionObj["schema"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["openAPIV3Schema"] = schemaBuilder.BuildRootSchema(v.TypeSymbol, v.Meta)
            };
            if (v.Meta.SelectableFields.Count > 0)
            {
                foreach (var selectablePath in v.Meta.SelectableFields)
                {
                    if (string.IsNullOrWhiteSpace(selectablePath))
                    {
                        throw v.Error("selectableField requires a non-empty JSONPath.");
                    }
                }

                versionObj["selectableFields"] = v.Meta.SelectableFields
                    .Select(path => (object?)new Dictionary<string, object?>(StringComparer.Ordinal) { ["jsonPath"] = path })
                    .ToList();
            }

            versionObj["served"] = isServed;
            versionObj["storage"] = isStorage;

            var subresources = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (v.Meta.ScaleSubresource is { } scale)
            {
                if (string.IsNullOrWhiteSpace(scale.SpecReplicasPath) || string.IsNullOrWhiteSpace(scale.StatusReplicasPath))
                {
                    throw v.Error("the scale subresource requires both SpecReplicasPath and StatusReplicasPath.");
                }

                var scaleDict = new Dictionary<string, object?>(StringComparer.Ordinal);
                if (!string.IsNullOrEmpty(scale.LabelSelectorPath))
                {
                    scaleDict["labelSelectorPath"] = scale.LabelSelectorPath;
                }
                scaleDict["specReplicasPath"] = scale.SpecReplicasPath;
                scaleDict["statusReplicasPath"] = scale.StatusReplicasPath;
                subresources["scale"] = scaleDict;
            }

            if (v.Meta.HasStatusSubresource)
            {
                subresources["status"] = new Dictionary<string, object?>(StringComparer.Ordinal);
            }

            if (subresources.Count > 0)
            {
                versionObj["subresources"] = subresources;
            }

            versionEntries.Add(versionObj);
        }

        var annotations = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        var labels = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        foreach (var v in versions)
        {
            foreach (var (key, value) in v.Meta.Annotations) annotations[key] = value;
            foreach (var (key, value) in v.Meta.Labels) labels[key] = value;
        }

        if (!_options.OmitToolVersion)
        {
            annotations["controller-gen.kubebuilder.io/version"] = _options.ToolVersion;
        }

        var metadata = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (annotations.Count > 0) metadata["annotations"] = annotations.ToDictionary(StringComparer.Ordinal);
        if (labels.Count > 0) metadata["labels"] = labels.ToDictionary(StringComparer.Ordinal);
        metadata["name"] = $"{plural}.{group}";

        var names = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (categories.Count > 0) names["categories"] = categories;
        names["kind"] = kind;
        names["listKind"] = listKind;
        names["plural"] = plural;
        if (shortNames.Count > 0) names["shortNames"] = shortNames;
        names["singular"] = singular;

        var spec = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["group"] = group,
            ["names"] = names
        };
        if (_options.DeprecatedV1beta1CompatibilityPreserveUnknownFields is { } preserve)
        {
            spec["preserveUnknownFields"] = preserve;
        }
        spec["scope"] = scope;
        spec["versions"] = versionEntries;

        var doc = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["apiVersion"] = "apiextensions.k8s.io/v1",
            ["kind"] = "CustomResourceDefinition",
            ["metadata"] = metadata,
            ["spec"] = spec
        };

        var yaml = "---\n" + KubeYamlSerializer.Serialize(doc);
        if (!string.IsNullOrWhiteSpace(headerText))
        {
            yaml = headerText.TrimEnd() + "\n" + yaml;
        }

        var fileName = $"{group}_{plural}.yaml";
        return new GeneratedCrd(fileName, group, kind, plural, yaml, doc);
    }

    /// <summary>
    /// Applies the API server's naming rules. This also keeps separators such as <c>../</c> out of the manifest file name.
    /// </summary>
    private static void ValidateNames(
        DiscoveredCrdVersion primary,
        List<DiscoveredCrdVersion> versions,
        string plural,
        string singular,
        List<string> shortNames,
        List<string> categories)
    {
        Check("group", primary.Group, KubeValidation.IsDns1123Subdomain(primary.Group));
        Check("kind", primary.Kind, KubeValidation.IsDns1035Label(primary.Kind.ToLowerInvariant()));
        Check("plural", plural, KubeValidation.IsDns1035Label(plural));
        Check("singular", singular, KubeValidation.IsDns1035Label(singular));
        foreach (var shortName in shortNames)
        {
            Check("short name", shortName, KubeValidation.IsDns1035Label(shortName));
        }

        foreach (var category in categories)
        {
            Check("category", category, KubeValidation.IsDns1035Label(category));
        }

        if (plural == singular)
        {
            throw primary.Error($"plural and singular names must differ, but both are '{plural}'.");
        }

        foreach (var version in versions)
        {
            if (!ApiVersionRegex().IsMatch(version.Version))
            {
                throw version.Error($"invalid version '{version.Version}'. Expected a Kubernetes version such as v1, v1beta1, or v2alpha3.");
            }
        }

        void Check(string subject, string value, IReadOnlyList<string> errors)
        {
            if (errors.Count > 0)
            {
                throw primary.Error($"invalid {subject} '{value}': {string.Join("; ", errors)}");
            }
        }
    }

    private static void ValidateColumns(DiscoveredCrdVersion version)
    {
        foreach (var column in version.Meta.PrintColumns)
        {
            if (string.IsNullOrWhiteSpace(column.Name) || string.IsNullOrWhiteSpace(column.JsonPath))
            {
                throw version.Error($"print column '{column.Name}' requires both a name and a JSONPath.");
            }

            if (!PrintColumnTypes.Contains(column.Type, StringComparer.Ordinal))
            {
                throw version.Error(
                    $"print column '{column.Name}' has invalid type '{column.Type}'. Valid types: {string.Join(", ", PrintColumnTypes)}.");
            }
        }
    }

    private static DiscoveredCrdVersion ResolveCrdVersion(
        INamedTypeSymbol type,
        TypeMarkerMetadata meta,
        DirectoryMarkerInfo? dirMarkers)
    {
        var (inferredGroup, inferredVersion) = TryInferGroupVersionFromSyntax(type);
        var version = FirstNonBlank(
            meta.Resource?.Version, dirMarkers?.VersionName, meta.Entity?.Version, inferredVersion, TryInferVersionFromNamespace(type));

        return new DiscoveredCrdVersion(
            type,
            meta,
            FirstNonBlank(meta.Resource?.Group, dirMarkers?.GroupName, meta.Entity?.Group, inferredGroup) ?? string.Empty,
            version ?? "v1",
            FirstNonBlank(meta.Resource?.Kind, meta.Entity?.Kind) ?? type.Name,
            FirstNonBlank(meta.Resource?.Plural),
            FirstNonBlank(meta.Resource?.Path, meta.Entity?.Path),
            FirstNonBlank(meta.Resource?.Singular));
    }

    private static string? FirstNonBlank(params ReadOnlySpan<string?> values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    private static (string? Group, string? Version) TryInferGroupVersionFromSyntax(INamedTypeSymbol type)
    {
        // Check if the class defines a const/static Group or Version or initializes ApiVersion = "group/version"
        string? group = null;
        string? version = null;

        foreach (var field in type.GetMembers().OfType<IFieldSymbol>())
        {
            if (field.HasConstantValue && field.ConstantValue is string val)
            {
                if (field.Name.Equals("Group", StringComparison.OrdinalIgnoreCase) ||
                    field.Name.Equals("GroupName", StringComparison.OrdinalIgnoreCase))
                {
                    group ??= val;
                }
                else if (field.Name.Equals("Version", StringComparison.OrdinalIgnoreCase) ||
                         field.Name.Equals("ApiVersionName", StringComparison.OrdinalIgnoreCase))
                {
                    version ??= val;
                }
                else if (field.Name.Equals("ApiVersion", StringComparison.OrdinalIgnoreCase))
                {
                    var gv = GroupVersion.Parse(val);
                    if (!string.IsNullOrEmpty(gv.Group)) group ??= gv.Group;
                    if (!string.IsNullOrEmpty(gv.Version)) version ??= gv.Version;
                }
            }
        }

        // Inspect constructor or property initializer for ApiVersion = "group/version"
        if (group is null || version is null)
        {
            foreach (var syntaxRef in type.DeclaringSyntaxReferences)
            {
                if (syntaxRef.GetSyntax() is TypeDeclarationSyntax typeDecl)
                {
                    foreach (var propDecl in typeDecl.Members.OfType<PropertyDeclarationSyntax>())
                    {
                        if (propDecl.Identifier.Text == "ApiVersion" &&
                            propDecl.Initializer?.Value is LiteralExpressionSyntax lit &&
                            lit.Token.Value is string apiVerStr)
                        {
                            var gv = GroupVersion.Parse(apiVerStr);
                            if (!string.IsNullOrEmpty(gv.Group)) group ??= gv.Group;
                            if (!string.IsNullOrEmpty(gv.Version)) version ??= gv.Version;
                        }
                    }
                }
            }
        }

        return (group, version);
    }

    private static string? TryInferVersionFromNamespace(INamedTypeSymbol type)
    {
        var ns = type.ContainingNamespace?.ToDisplayString();
        if (string.IsNullOrWhiteSpace(ns))
        {
            return null;
        }

        foreach (var segment in ns.Split('.').Reverse())
        {
            if (KubeVersionRegex().IsMatch(segment))
            {
                return segment.ToLowerInvariant();
            }
        }

        return null;
    }

    [GeneratedRegex("^v(?<major>[0-9]+)(?:(?<stage>alpha|beta)(?<minor>[0-9]+))?$", RegexOptions.IgnoreCase)]
    private static partial Regex KubeVersionRegex();

    [GeneratedRegex(@"\Av[1-9][0-9]*((alpha|beta)[1-9][0-9]*)?\z")]
    private static partial Regex ApiVersionRegex();

    internal sealed class KubeVersionComparer : IComparer<string>
    {
        public static KubeVersionComparer Instance { get; } = new();

        public int Compare(string? x, string? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;

            var mx = KubeVersionRegex().Match(x);
            var my = KubeVersionRegex().Match(y);

            if (mx.Success && my.Success)
            {
                var majorCmp = int.Parse(mx.Groups["major"].Value, System.Globalization.CultureInfo.InvariantCulture)
                    .CompareTo(int.Parse(my.Groups["major"].Value, System.Globalization.CultureInfo.InvariantCulture));
                if (majorCmp != 0) return majorCmp;

                var stageCmp = GetStageRank(mx.Groups["stage"].Value).CompareTo(GetStageRank(my.Groups["stage"].Value));
                if (stageCmp != 0) return stageCmp;

                var minorX = mx.Groups["minor"].Success
                    ? int.Parse(mx.Groups["minor"].Value, System.Globalization.CultureInfo.InvariantCulture)
                    : 0;
                var minorY = my.Groups["minor"].Success
                    ? int.Parse(my.Groups["minor"].Value, System.Globalization.CultureInfo.InvariantCulture)
                    : 0;
                var minorCmp = minorX.CompareTo(minorY);
                if (minorCmp != 0) return minorCmp;
            }
            else if (mx.Success != my.Success)
            {
                return mx.Success ? -1 : 1;
            }

            return StringComparer.Ordinal.Compare(x, y);
        }

        private static int GetStageRank(string stage) => stage.ToLowerInvariant() switch
        {
            "alpha" => 0,
            "beta" => 1,
            _ => 2
        };
    }

    internal sealed record DiscoveredCrdVersion(
        INamedTypeSymbol TypeSymbol,
        TypeMarkerMetadata Meta,
        string Group,
        string Version,
        string Kind,
        string? ExplicitPlural,
        string? ExplicitPath,
        string? ExplicitSingular)
    {
        public InvalidOperationException Error(string message) =>
            new($"{SourceLocations.Of(TypeSymbol)}: CRD '{Group}/{Kind}': {message}");
    }
}
