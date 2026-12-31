using System.Globalization;
using System.Text.RegularExpressions;
using ControllerTools.DeepCopy;
using ControllerTools.Loader;
using ControllerTools.Markers;
using KubeMachinery.Schema;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ControllerTools.ApplyConfiguration;

/// <summary>
/// Options for <see cref="ApplyConfigurationGenerator"/>.
/// Mirrors <c>sigs.k8s.io/controller-tools/pkg/applyconfiguration.Generator</c>.
/// </summary>
public sealed class ApplyConfigurationGeneratorOptions
{
    public const string DefaultOutputPackage = "applyconfiguration";

    /// <summary>
    /// Mappings in the form <c>&lt;package&gt;.&lt;TypeName&gt;@&lt;applyconfiguration-package&gt;</c>.
    /// </summary>
    public List<string> ExternalApplyConfigurations { get; } = [];

    /// <summary>
    /// When <see langword="true"/>, omits the tool version from the generated file header comment.
    /// </summary>
    public bool OmitToolVersion { get; set; }

    public string ToolVersion { get; set; } = GeneratorVersion.Current;

    /// <summary>Optional boilerplate. Each literal <c>YEAR</c> expands to the current UTC year.</summary>
    public string? HeaderText { get; set; }
}

/// <summary>
/// Represents a single generated C# ApplyConfiguration file.
/// </summary>
public sealed record GeneratedApplyConfigurationFile(
    string DirectoryPath,
    string FileName,
    string FullOutputPath,
    string Content,
    IReadOnlyList<string> GeneratedTypeNames);

/// <summary>
/// Generates AOT-compatible C# fluent Server-Side Apply configuration builders
/// (<c>&lt;Kind&gt;ApplyConfiguration</c>, nested type builders, and <c>JsonSerializerContext</c>)
/// for Kubernetes CustomResource types opted in via <c>+kubebuilder:ac:generate=true</c>
/// (at package/directory or type scope).
/// Mirrors <c>sigs.k8s.io/controller-tools/pkg/applyconfiguration</c>.
/// </summary>
public sealed partial class ApplyConfigurationGenerator
{
    private readonly ApplyConfigurationGeneratorOptions _options;

    public ApplyConfigurationGenerator(ApplyConfigurationGeneratorOptions? options = null)
    {
        _options = options ?? new ApplyConfigurationGeneratorOptions();
    }

    public static void ValidateExternalApplyConfigurations(IEnumerable<string> entries) =>
        _ = ApplyConfigurationRefGraph.ParseExternalMappings(entries);

    public List<GeneratedApplyConfigurationFile> Generate(LoadedCompilation loaded, Func<string?>? readHeader = null)
    {
        ArgumentNullException.ThrowIfNull(loaded);
        loaded.EnsureMarkersValid();

        var externalMappings = ApplyConfigurationRefGraph.ParseExternalMappings(_options.ExternalApplyConfigurations);
        var discoveredByUnit = new List<(LoadedCompilation Unit, List<DiscoveredApplyRoot> Roots)>();
        var totalRoots = 0;

        foreach (var unit in loaded.GetProjectUnits())
        {
            var roots = DiscoverRoots(unit);
            if (roots.Count > 0)
            {
                discoveredByUnit.Add((unit, roots));
                totalRoots += roots.Count;
            }
        }

        if (totalRoots == 0)
        {
            return [];
        }

        // Read header lazily only after discovering at least one applyconfiguration target (mirrors upstream gen.go).
        // gengo.GoBoilerplate replaces every literal YEAR with the current UTC year.
        var headerText = (readHeader?.Invoke() ?? _options.HeaderText)?.Replace(
            "YEAR", DateTime.UtcNow.Year.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

        var results = new List<GeneratedApplyConfigurationFile>();
        var usedContextPrefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (unit, roots) in discoveredByUnit)
        {
            var groups = roots
                .GroupBy(
                    r => (
                        OutputDir: ResolveOutputDirectory(r.SourceDirectory, r.OutputPackage),
                        OutputNamespace: ResolveOutputNamespace(CSharpNames.Namespace(r.Type), r.OutputPackage)),
                    EqualityComparer<(string OutputDir, string OutputNamespace)>.Default)
                .OrderBy(g => g.Key.OutputDir, StringComparer.Ordinal)
                .ThenBy(g => g.Key.OutputNamespace, StringComparer.Ordinal);

            foreach (var group in groups)
            {
                var orderedRoots = group
                    .OrderBy(r => r.Type.ToDisplayString(), StringComparer.Ordinal)
                    .ToList();

                var graph = new ApplyConfigurationRefGraph(unit, group.Key.OutputNamespace, externalMappings);
                graph.Build(orderedRoots);
                if (graph.Types.Count == 0)
                {
                    continue;
                }

                var prefix = AllocateContextPrefix(group.Key.OutputNamespace, usedContextPrefixes);
                var emitter = new ApplyConfigurationEmitter(
                    graph,
                    prefix,
                    headerText,
                    _options.OmitToolVersion,
                    _options.ToolVersion);

                var builders = new List<SyntaxTree>();
                var parseOptions = (CSharpParseOptions)unit.Compilation.SyntaxTrees.First().Options;
                foreach (var typeInfo in graph.Types.OrderBy(t => t.ApplyTypeName, StringComparer.Ordinal))
                {
                    var fileName = $"{typeInfo.ApplyTypeName}.g.cs";
                    var fullPath = CombineOutputPath(group.Key.OutputDir, fileName);
                    var content = emitter.EmitType(typeInfo);
                    builders.Add(CSharpSyntaxTree.ParseText(content, parseOptions, fullPath));
                    results.Add(new GeneratedApplyConfigurationFile(
                        group.Key.OutputDir,
                        fileName,
                        fullPath,
                        content,
                        [FormatQualifiedName(group.Key.OutputNamespace, typeInfo.ApplyTypeName)]));
                }

                const string contextFileName = "ApplyConfigurationContext.g.cs";
                var contextPath = CombineOutputPath(group.Key.OutputDir, contextFileName);
                var contextContent = emitter.EmitJsonContext(group.Key.OutputNamespace, graph.Types,
                    unit.Compilation.AddSyntaxTrees(builders));
                results.Add(new GeneratedApplyConfigurationFile(
                    group.Key.OutputDir,
                    contextFileName,
                    contextPath,
                    contextContent,
                    graph.Types
                        .OrderBy(t => t.ApplyTypeName, StringComparer.Ordinal)
                        .Select(t => FormatQualifiedName(group.Key.OutputNamespace, t.ApplyTypeName))
                        .ToList()));
            }
        }

        return results
            .OrderBy(r => r.FullOutputPath, StringComparer.Ordinal)
            .ToList();
    }

    private static List<DiscoveredApplyRoot> DiscoverRoots(LoadedCompilation unit)
    {
        var roots = new List<DiscoveredApplyRoot>();

        foreach (var type in unit.DeclaredTypes)
        {
            if (type.TypeKind != TypeKind.Class || type.IsAbstract || type.IsStatic || type.IsGenericType)
            {
                continue;
            }

            var meta = MarkerExtractor.ExtractTypeMetadata(type);
            var dirMarkers = unit.GetDirectoryMarkersForType(type);
            var packageEnabled = dirMarkers?.GenerateApplyConfiguration == true;

            if (!IsEnabledForType(type, meta, packageEnabled, unit.ResolutionHint))
            {
                continue;
            }

            UnresolvedTypes.ThrowIfBaseUnresolved(type, unit.ResolutionHint);

            var (group, version, kind) = ResolveIdentity(type, meta, dirMarkers);
            if (string.IsNullOrWhiteSpace(group))
            {
                throw new InvalidOperationException(
                    $"{SourceLocations.Of(type)}: could not infer groupVersion for '{type.ToDisplayString()}' - " +
                    "is the '// +groupName' marker or '[KubebuilderResource(Group = ...)]' set?");
            }

            var isClusterScoped = meta.Resource?.Scope == ResourceScope.Cluster ||
                                  meta.GenClient?.NonNamespaced == true;
            var sourceDir = unit.GetPrimaryDirectoryForType(type) ?? ".";
            var outputPackage = FirstNonBlank(
                meta.ApplyConfigOutputPackage,
                dirMarkers?.ApplyConfigurationOutputPackage,
                ApplyConfigurationGeneratorOptions.DefaultOutputPackage)!;

            roots.Add(new DiscoveredApplyRoot(
                type,
                meta,
                group,
                version,
                kind,
                isClusterScoped,
                sourceDir,
                outputPackage));
        }

        return roots;
    }

    private static bool IsEnabledForType(
        INamedTypeSymbol type,
        TypeMarkerMetadata meta,
        bool packageEnabled,
        string? resolutionHint)
    {
        // Explicit type-level +kubebuilder:ac:generate=true|false always wins (both opt-in and negative opt-out).
        if (meta.ApplyConfigGenerate.HasValue)
        {
            return meta.ApplyConfigGenerate.Value;
        }

        if (!packageEnabled)
        {
            return false;
        }

        if (IsListType(type))
        {
            return false;
        }

        // Package-level +kubebuilder:ac:generate=true enables CRD types (kubebuilder:resource, CustomResource, or +genclient).
        return meta.Resource is not null ||
               meta.GenClient?.GenerateClient == true ||
               InheritsFromCustomResource(type, resolutionHint);
    }

    private static bool IsListType(INamedTypeSymbol type)
    {
        for (var cur = type.BaseType; cur is not null; cur = cur.BaseType)
        {
            if (cur.Name == "CustomResourceList" && cur.ContainingNamespace?.ToDisplayString() == "KubeMachinery.Schema")
            {
                return true;
            }
        }

        return type.AllInterfaces.Any(i =>
            TypeShapes.FullName(i.OriginalDefinition) == "k8s.IItems<T>" ||
            (TypeShapes.FullName(i.OriginalDefinition) == "k8s.IKubernetesObject<T>" &&
             i.TypeArguments.Length == 1 &&
             TypeShapes.FullName(i.TypeArguments[0]) == "k8s.Models.V1ListMeta"));
    }

    private static bool InheritsFromCustomResource(INamedTypeSymbol type, string? resolutionHint)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.Name != "CustomResource")
            {
                continue;
            }

            UnresolvedTypes.ThrowIfUnresolved(current, type.ToDisplayString(), type, resolutionHint);
            if (current.ContainingNamespace?.ToDisplayString() == "KubeMachinery.Schema")
            {
                return true;
            }
        }

        return false;
    }

    private static (string Group, string Version, string Kind) ResolveIdentity(
        INamedTypeSymbol type,
        TypeMarkerMetadata meta,
        DirectoryMarkerInfo? dirMarkers)
    {
        var (inferredGroup, inferredVersion) = TryInferGroupVersionFromSyntax(type);
        var group = FirstNonBlank(meta.Resource?.Group, dirMarkers?.GroupName, meta.Entity?.Group, inferredGroup) ?? string.Empty;
        var version = FirstNonBlank(
            meta.Resource?.Version,
            dirMarkers?.VersionName,
            meta.Entity?.Version,
            inferredVersion,
            TryInferVersionFromNamespace(type)) ?? "v1";
        var kind = FirstNonBlank(meta.Resource?.Kind, meta.Entity?.Kind) ?? type.Name;
        return (group, version, kind);
    }

    private static (string? Group, string? Version) TryInferGroupVersionFromSyntax(INamedTypeSymbol type)
    {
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

    internal static string ResolveOutputDirectory(string sourceDirectory, string outputPackage)
    {
        var cleanBase = string.IsNullOrWhiteSpace(sourceDirectory)
            ? "."
            : sourceDirectory.Replace('\\', '/').TrimEnd('/');
        var cleanRel = outputPackage.Replace('\\', '/').Trim();
        if (string.IsNullOrEmpty(cleanRel))
        {
            cleanRel = ApplyConfigurationGeneratorOptions.DefaultOutputPackage;
        }

        if (cleanRel.StartsWith('/') || (cleanRel.Length >= 2 && cleanRel[1] == ':'))
        {
            return NormalizePathSegments(cleanRel);
        }

        var combined = cleanBase == "." ? cleanRel : $"{cleanBase}/{cleanRel}";
        return NormalizePathSegments(combined);
    }

    private static string NormalizePathSegments(string path)
    {
        var isAbsolute = path.StartsWith('/');
        string? drive = null;
        var body = path;
        if (!isAbsolute && path.Length >= 2 && path[1] == ':')
        {
            drive = path[..2];
            body = path[2..].TrimStart('/');
            isAbsolute = true;
        }

        var stack = new List<string>();
        foreach (var seg in body.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == ".")
            {
                continue;
            }

            if (seg == "..")
            {
                if (stack.Count > 0 && stack[^1] != "..")
                {
                    stack.RemoveAt(stack.Count - 1);
                }
                else if (!isAbsolute)
                {
                    stack.Add("..");
                }

                continue;
            }

            stack.Add(seg);
        }

        var joined = string.Join('/', stack);
        if (drive is not null)
        {
            return string.IsNullOrEmpty(joined) ? $"{drive}/" : $"{drive}/{joined}";
        }

        if (isAbsolute)
        {
            return "/" + joined;
        }

        return string.IsNullOrEmpty(joined) ? "." : joined;
    }

    internal static string ResolveOutputNamespace(string sourceNamespace, string outputPackage)
    {
        var segments = string.IsNullOrWhiteSpace(sourceNamespace)
            ? new List<string>()
            : sourceNamespace.Split('.', StringSplitOptions.RemoveEmptyEntries).ToList();

        var relParts = outputPackage.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in relParts)
        {
            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (segments.Count > 1)
                {
                    segments.RemoveAt(segments.Count - 1);
                }
                continue;
            }

            segments.Add(FormatNamespaceSegment(part));
        }

        return string.Join('.', segments);
    }

    private static string FormatNamespaceSegment(string raw)
    {
        if (raw.Equals("applyconfiguration", StringComparison.OrdinalIgnoreCase))
        {
            return "ApplyConfiguration";
        }

        var cleaned = ApplyConfigurationRefGraph.SanitizeIdentifier(raw);
        return char.IsLower(cleaned[0])
            ? char.ToUpperInvariant(cleaned[0]) + cleaned[1..]
            : cleaned;
    }

    private static string AllocateContextPrefix(string outputNamespace, HashSet<string> usedPrefixes)
    {
        var basePrefix = string.Concat(outputNamespace.Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(ApplyConfigurationRefGraph.SanitizeIdentifier)
            .Select(s => char.ToUpperInvariant(s[0]) + s[1..]));
        if (basePrefix.Length == 0)
        {
            basePrefix = "Global";
        }

        if (!basePrefix.EndsWith("ApplyConfiguration", StringComparison.OrdinalIgnoreCase))
        {
            basePrefix += "ApplyConfiguration";
        }

        for (var suffix = 1; ; suffix++)
        {
            var candidate = suffix == 1 ? basePrefix : $"{basePrefix}_{suffix}";
            if (usedPrefixes.Add(candidate))
            {
                return candidate;
            }
        }
    }

    private static string CombineOutputPath(string dir, string fileName)
    {
        var clean = dir.Replace('\\', '/').TrimEnd('/');
        return string.IsNullOrEmpty(clean) || clean == "." ? fileName : $"{clean}/{fileName}";
    }

    private static string FormatQualifiedName(string ns, string name) =>
        string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";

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

    [GeneratedRegex("^v(?<major>[0-9]+)(?:(?<stage>alpha|beta)(?<minor>[0-9]+))?$", RegexOptions.IgnoreCase)]
    private static partial Regex KubeVersionRegex();
}
