using System.ComponentModel.DataAnnotations;
using System.Reflection.Metadata;
using System.Runtime.InteropServices;
using System.Text.Json;
using ControllerTools.Markers;
using k8s.Models;
using KubeMachinery.Annotations;
using KubeMachinery.FileSystem;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ControllerTools.Loader;

/// <summary>
/// Represents a single loaded C# source file and its parsed syntax tree and comment markers.
/// </summary>
public sealed record LoadedSourceFile(
    string FilePath,
    string DirectoryPath,
    SyntaxTree SyntaxTree,
    IReadOnlyList<ParsedMarker> AllCommentMarkers,
    IReadOnlyList<ParsedMarker> FileLevelMarkers,
    IReadOnlyList<(ParsedMarker Marker, MarkerTarget Target)>? TargetedCommentMarkers = null);

/// <summary>
/// Directory-level metadata aggregated from file-level markers (e.g. <c>+groupName</c>,
/// <c>+versionName</c>, <c>+kubebuilder:object:generate</c>) analogous to Go's <c>groupversion_info.go</c>.
/// </summary>
public sealed class DirectoryMarkerInfo
{
    public string DirectoryPath { get; init; } = string.Empty;
    public string? GroupName { get; set; }
    public string? VersionName { get; set; }
    public bool? GenerateDeepCopy { get; set; }
    internal bool? LegacyGenerateDeepCopy { get; set; }
    internal bool? EffectiveGenerateDeepCopy => GenerateDeepCopy ?? LegacyGenerateDeepCopy;

    public bool? GenerateApplyConfiguration { get; set; }
    public string? ApplyConfigurationOutputPackage { get; set; }

    /// <summary>True when <c>+kubebuilder:skip</c> excludes the directory from CRD generation.</summary>
    public bool Skip { get; set; }

    /// <summary>True when <c>+kubebuilder:validation:Optional</c> makes the directory's fields optional unless marked otherwise.</summary>
    public bool FieldsOptional { get; set; }

    /// <summary>True when <c>+kubebuilder:validation:Required</c> makes the directory's fields required unless marked otherwise.</summary>
    public bool FieldsRequired { get; set; }
}

/// <summary>
/// Holds the Roslyn <see cref="CSharpCompilation"/>(s) and extracted types, semantic models,
/// and comment markers for all loaded C# source files.
/// </summary>
public sealed class LoadedCompilation
{
    public CSharpCompilation Compilation { get; }
    public IReadOnlyList<CSharpCompilation> Compilations { get; }
    public IReadOnlyList<LoadedSourceFile> SourceFiles { get; }
    public IReadOnlyDictionary<SyntaxTree, SemanticModel> SemanticModels { get; }
    public IReadOnlyList<INamedTypeSymbol> DeclaredTypes { get; }
    public IReadOnlyDictionary<string, DirectoryMarkerInfo> DirectoryMarkers { get; }
    public IReadOnlyList<ParsedMarker> AllCommentMarkers { get; }
    public IReadOnlyList<Diagnostic> Diagnostics => _diagnostics.Value;

    /// <summary>Explains why symbols may be unresolved (e.g. missing <c>dotnet restore</c>), or <see langword="null"/>.</summary>
    public string? ResolutionHint { get; }

    private readonly IReadOnlyList<LoadedCompilation>? _projectUnits;
    private readonly Lazy<IReadOnlyList<Diagnostic>> _diagnostics;
    private readonly HashSet<ISymbol> _validatedSymbols = new(SymbolEqualityComparer.Default);
    private readonly bool _validateAttributes;
    private bool _markersValidated;

    public LoadedCompilation(
        CSharpCompilation compilation,
        IReadOnlyList<LoadedSourceFile> sourceFiles,
        IReadOnlyDictionary<SyntaxTree, SemanticModel> semanticModels,
        IReadOnlyList<INamedTypeSymbol> declaredTypes,
        IReadOnlyDictionary<string, DirectoryMarkerInfo> directoryMarkers,
        IReadOnlyList<ParsedMarker> allCommentMarkers,
        string? resolutionHint = null,
        bool validateAttributes = true)
    {
        Compilation = compilation;
        Compilations = [compilation];
        SourceFiles = sourceFiles;
        SemanticModels = semanticModels;
        DeclaredTypes = declaredTypes;
        DirectoryMarkers = directoryMarkers;
        AllCommentMarkers = allCommentMarkers;
        ResolutionHint = resolutionHint;
        _validateAttributes = validateAttributes;
        _diagnostics = new Lazy<IReadOnlyList<Diagnostic>>(() => compilation.GetDiagnostics());
    }

    internal LoadedCompilation(IReadOnlyList<LoadedCompilation> projectUnits)
    {
        _projectUnits = projectUnits;
        Compilation = projectUnits[0].Compilation;
        Compilations = projectUnits.SelectMany(u => u.Compilations).ToList();
        SourceFiles = projectUnits.SelectMany(u => u.SourceFiles).ToList();
        SemanticModels = projectUnits
            .SelectMany(u => u.SemanticModels)
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        DeclaredTypes = projectUnits.SelectMany(u => u.DeclaredTypes).ToList();
        AllCommentMarkers = projectUnits.SelectMany(u => u.AllCommentMarkers).ToList();

        var mergedDirs = new Dictionary<string, DirectoryMarkerInfo>(StringComparer.Ordinal);
        foreach (var (dir, info) in projectUnits.SelectMany(u => u.DirectoryMarkers))
        {
            mergedDirs[dir] = info;
        }

        DirectoryMarkers = mergedDirs;
        var hints = projectUnits.Select(u => u.ResolutionHint).Where(h => !string.IsNullOrWhiteSpace(h)).Distinct().ToList();
        ResolutionHint = hints.Count == 0 ? null : string.Join(" ", hints);
        _validateAttributes = projectUnits.Any(u => u._validateAttributes);
        _diagnostics = new Lazy<IReadOnlyList<Diagnostic>>(() =>
            Compilations.SelectMany(c => c.GetDiagnostics()).ToList());
    }

    internal IReadOnlyList<LoadedCompilation> GetProjectUnits() => _projectUnits ?? [this];

    /// <summary>
    /// Validates marker and serialization attributes on a reachable symbol declared in support sources outside <c>paths=</c>.
    /// </summary>
    internal void ValidateSymbolAttributes(ISymbol symbol)
    {
        if (!_validateAttributes)
        {
            return;
        }

        ValidateSingleSymbolAttributes(symbol);
        if (symbol.OriginalDefinition is INamedTypeSymbol namedType)
        {
            foreach (var member in namedType.GetMembers())
            {
                if (member is not INamedTypeSymbol)
                {
                    ValidateSingleSymbolAttributes(member);
                }
            }
        }
    }

    private void ValidateSingleSymbolAttributes(ISymbol symbol)
    {
        if (!_validatedSymbols.Add(symbol.OriginalDefinition))
        {
            return;
        }

        foreach (var reference in symbol.OriginalDefinition.DeclaringSyntaxReferences)
        {
            var model = SemanticModels.TryGetValue(reference.SyntaxTree, out var cached)
                ? cached
                : Compilations.FirstOrDefault(c => c.ContainsSyntaxTree(reference.SyntaxTree))?.GetSemanticModel(reference.SyntaxTree);
            if (model is not null)
            {
                CSharpSourceLoader.ValidateDeclarationAttributes(reference.GetSyntax(), model, ResolutionHint);
            }
        }
    }

    /// <summary>
    /// Rejects unknown <c>+kubebuilder:*</c> markers, malformed marker arguments, misplaced marker targets,
    /// and conflicting directory-level optionality defaults in the loaded sources.
    /// Every generator calls this before producing output.
    /// </summary>
    internal void EnsureMarkersValid()
    {
        if (_markersValidated)
        {
            return;
        }

        foreach (var file in SourceFiles)
        {
            var targeted = file.TargetedCommentMarkers
                           ?? CSharpSourceLoader.BuildTargetedCommentMarkers(file.SyntaxTree, file.AllCommentMarkers, file.FileLevelMarkers);
            foreach (var (marker, target) in targeted)
            {
                MarkerRegistry.Validate(marker, target);
            }
        }

        foreach (var dir in DirectoryMarkers.Values)
        {
            if (dir.FieldsOptional && dir.FieldsRequired)
            {
                throw new InvalidOperationException(
                    $"Directory '{dir.DirectoryPath}' specifies both '+kubebuilder:validation:Optional' and '+kubebuilder:validation:Required' at package/file scope.");
            }
        }

        if (_projectUnits is not null)
        {
            foreach (var unit in _projectUnits)
            {
                unit._markersValidated = true;
            }
        }

        _markersValidated = true;
    }

    public DirectoryMarkerInfo? GetDirectoryMarkersForType(INamedTypeSymbol typeSymbol) =>
        GetPrimaryDirectoryForType(typeSymbol) is { } directory ? DirectoryMarkers.GetValueOrDefault(directory) : null;

    /// <summary>Returns the directory of the type's first declaration within the loaded sources.</summary>
    public string? GetPrimaryDirectoryForType(INamedTypeSymbol typeSymbol) =>
        typeSymbol.DeclaringSyntaxReferences
            .Where(r => SemanticModels.ContainsKey(r.SyntaxTree) && !string.IsNullOrEmpty(r.SyntaxTree.FilePath))
            .Select(r => CSharpSourceLoader.NormalizeDirectory(r.SyntaxTree.FilePath))
            .FirstOrDefault();
}

/// <summary>
/// Loads C# source files from Kubebuilder path specifications (<c>./...</c>, <c>./Api/...</c>,
/// directories, or individual <c>.cs</c> files) via <see cref="IFileSystem"/> and builds
/// a Roslyn <see cref="CSharpCompilation"/> with all Kubernetes and runtime references.
/// </summary>
public sealed class CSharpSourceLoader
{
    internal static readonly CSharpParseOptions DefaultParseOptions =
        CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);

    internal static readonly CSharpCompilationOptions CompilationOptions = new(
        OutputKind.DynamicallyLinkedLibrary,
        nullableContextOptions: NullableContextOptions.Enable);

    private static readonly Lazy<SyntaxTree> ImplicitGlobalUsingsTree = new(() => CreateGlobalUsingsTree(GlobalUsing.SdkDefaults));

    private static readonly HashSet<string> ExcludedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin",
        "obj",
        ".git",
        ".vs",
        "node_modules",
        "TestResults",
        "Tests"
    };

    private const string TestProjectSuffix = ".Tests";

    private static readonly Lazy<IReadOnlyList<MetadataReference>> CoreFrameworkReferences = new(BuildCoreFrameworkReferences);

    private static readonly Lazy<IReadOnlySet<string>> CoreFrameworkNames = new(() => CoreFrameworkReferences.Value
        .Select(GetReferenceSimpleName)
        .Where(n => n.Length > 0)
        .ToHashSet(StringComparer.OrdinalIgnoreCase));

    private static readonly Lazy<IReadOnlyList<MetadataReference>> AspNetCoreReferences = new(BuildAspNetCoreReferences);

    private static readonly Lazy<IReadOnlyList<MetadataReference>> DefaultReferences = new(BuildDefaultReferences);

    private static readonly Lazy<IReadOnlySet<string>> DefaultNames = new(() => DefaultReferences.Value
        .Select(GetReferenceSimpleName)
        .Where(n => n.Length > 0)
        .ToHashSet(StringComparer.OrdinalIgnoreCase));

    private readonly IFileSystem _fileSystem;

    public CSharpSourceLoader(IFileSystem? fileSystem = null)
    {
        _fileSystem = fileSystem ?? new OsFileSystem();
    }

    /// <summary>
    /// Gets the default cached Roslyn metadata references (.NET BCL + fallback KubeMachinery + fallback KubernetesClient),
    /// excluding <c>controller-gen</c>'s own internal tool dependencies (<c>ControllerTools</c>, <c>Microsoft.CodeAnalysis*</c>, <c>YamlDotNet</c>).
    /// </summary>
    public static IReadOnlyList<MetadataReference> GetDefaultReferences() => DefaultReferences.Value;

    /// <summary>Simple names of core .NET BCL runtime assemblies (<c>Microsoft.NETCore.App</c>).</summary>
    internal static IReadOnlySet<string> CoreFrameworkReferenceNames => CoreFrameworkNames.Value;

    /// <summary>Simple names of <see cref="GetDefaultReferences"/> (BCL + bundled KubeMachinery/KubernetesClient fallbacks).</summary>
    internal static IReadOnlySet<string> DefaultReferenceNames => DefaultNames.Value;

    /// <summary>
    /// Merges default BCL/fallback references (and optional <c>Microsoft.AspNetCore.App</c> shared framework assemblies) with
    /// user-supplied references so explicit user NuGet packages / project references / <c>references=</c> override bundled libraries cleanly.
    /// </summary>
    internal static IReadOnlyList<MetadataReference> MergeReferences(
        bool includeAspNetCore,
        IEnumerable<MetadataReference> userReferences)
    {
        var userByName = new Dictionary<string, MetadataReference>(StringComparer.OrdinalIgnoreCase);
        var unnamedUserRefs = new List<MetadataReference>();
        foreach (var reference in userReferences)
        {
            var name = GetReferenceSimpleName(reference);
            if (name.Length == 0)
            {
                unnamedUserRefs.Add(reference);
            }
            else
            {
                userByName[name] = reference;
            }
        }

        var merged = new Dictionary<string, MetadataReference>(StringComparer.OrdinalIgnoreCase);
        foreach (var reference in DefaultReferences.Value)
        {
            var name = GetReferenceSimpleName(reference);
            if (!userByName.ContainsKey(name))
            {
                merged[name] = reference;
            }
        }

        if (includeAspNetCore)
        {
            foreach (var reference in AspNetCoreReferences.Value)
            {
                var name = GetReferenceSimpleName(reference);
                if (!userByName.ContainsKey(name))
                {
                    merged.TryAdd(name, reference);
                }
            }
        }

        foreach (var (name, reference) in userByName)
        {
            merged[name] = reference;
        }

        return merged.Values.Concat(unnamedUserRefs).ToList();
    }

    internal static SyntaxTree CreateGlobalUsingsTree(IEnumerable<GlobalUsing> usings) =>
        CSharpSyntaxTree.ParseText(
            "// <auto-generated/>\n" + string.Join('\n', usings.Distinct()),
            DefaultParseOptions,
            path: string.Empty);

    /// <summary>
    /// Gets the synthetic syntax tree containing standard .NET SDK implicit global usings.
    /// </summary>
    public static SyntaxTree GetImplicitGlobalUsingsSyntaxTree() => ImplicitGlobalUsingsTree.Value;

    /// <summary>
    /// Loads all matching <c>.cs</c> files for the given path specifications and compiles them with Roslyn.
    /// Symbols are resolved against the enclosing projects (global usings, remaining sources, project references, and restored packages)
    /// and against <paramref name="referencePaths"/> (assemblies or directories of assemblies).
    /// </summary>
    public LoadedCompilation Load(
        IEnumerable<string> pathSpecs,
        IEnumerable<MetadataReference>? extraReferences = null,
        IEnumerable<string>? excludedFileNames = null,
        IEnumerable<string>? referencePaths = null)
    {
        var specs = pathSpecs
            .SelectMany(p => p.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList();

        if (specs.Count == 0)
        {
            specs.Add("./...");
        }

        HashSet<string>? excludedNamesSet = null;
        if (excludedFileNames is not null)
        {
            excludedNamesSet = new HashSet<string>(
                excludedFileNames
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Select(n => Path.GetFileName(n.Replace('\\', '/'))),
                StringComparer.OrdinalIgnoreCase);
        }

        var resolver = new ProjectResolver(_fileSystem);
        var discoveredFiles = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var spec in specs)
        {
            CollectFilesForSpec(spec, discoveredFiles, excludedNamesSet, resolver);
        }

        var sources = discoveredFiles.ToDictionary(f => f, _fileSystem.ReadAllText, StringComparer.Ordinal);
        var units = resolver.ResolveUnits(discoveredFiles, excludedNamesSet);
        var explicitReferences = AssemblyReferences.LoadExplicit(_fileSystem, referencePaths ?? []);
        var extraList = (extraReferences ?? []).ToList();

        if (units.Count == 1)
        {
            var unit = units[0];
            return Compile(
                sources,
                unit,
                unit.References.Concat(explicitReferences).Concat(extraList),
                unit.AssemblyName,
                throwOnErrors: true);
        }

        var compiledUnits = units
            .Select(unit =>
            {
                var unitSources = unit.SourceFiles.ToDictionary(f => f, f => sources[f], StringComparer.Ordinal);
                return Compile(
                    unitSources,
                    unit,
                    unit.References.Concat(explicitReferences).Concat(extraList),
                    unit.AssemblyName,
                    throwOnErrors: true);
            })
            .ToList();
        return new LoadedCompilation(compiledUnits);
    }

    /// <summary>
    /// Compiles an in-memory map of <c>filePath -&gt; C# source text</c> directly with Roslyn.
    /// </summary>
    public static LoadedCompilation CompileSources(
        IReadOnlyDictionary<string, string> sources,
        IEnumerable<MetadataReference>? extraReferences = null,
        string assemblyName = "ControllerToolsAnalysis",
        bool throwOnSyntaxErrors = true) =>
        Compile(sources, ProjectContext.WithoutProject(sources.Keys.ToList(), assemblyName), extraReferences ?? [], assemblyName, throwOnSyntaxErrors);

    private static LoadedCompilation Compile(
        IReadOnlyDictionary<string, string> sources,
        ProjectContext context,
        IEnumerable<MetadataReference> extraReferences,
        string assemblyName,
        bool throwOnErrors)
    {
        var loadedFiles = new List<LoadedSourceFile>(sources.Count);
        var syntaxTrees = new List<SyntaxTree>(sources.Count + context.SupportSources.Count + 1)
        {
            context.GlobalUsings is null ? ImplicitGlobalUsingsTree.Value : CreateGlobalUsingsTree(context.GlobalUsings)
        };
        var syntaxErrors = new List<Diagnostic>();

        // Support sources only contribute symbols: they are neither scanned for markers nor checked for errors.
        foreach (var (filePath, content) in context.SupportSources.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            syntaxTrees.Add(CSharpSyntaxTree.ParseText(
                content, context.ParseOptionsByFile.GetValueOrDefault(filePath, DefaultParseOptions), filePath));
        }

        foreach (var (filePath, content) in sources.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var tree = CSharpSyntaxTree.ParseText(
                content, context.ParseOptionsByFile.GetValueOrDefault(filePath, DefaultParseOptions), filePath);
            syntaxTrees.Add(tree);

            foreach (var diag in tree.GetDiagnostics())
            {
                if (diag.Severity == DiagnosticSeverity.Error)
                {
                    syntaxErrors.Add(diag);
                }
            }

            var allMarkers = MarkerCommentParser.ParseSyntaxTreeComments(tree);
            var fileLevelMarkers = ExtractFileLevelMarkers(tree);
            var targetedMarkers = BuildTargetedCommentMarkers(tree, allMarkers, fileLevelMarkers);
            var dirPath = NormalizeDirectory(filePath);

            loadedFiles.Add(new LoadedSourceFile(filePath, dirPath, tree, allMarkers, fileLevelMarkers, targetedMarkers));
        }

        if (throwOnErrors && syntaxErrors.Count > 0)
        {
            var formatted = string.Join(Environment.NewLine, syntaxErrors.Select(d => d.ToString()));
            throw new InvalidOperationException($"C# syntax error(s) encountered while loading sources:{Environment.NewLine}{formatted}");
        }

        var compilation = CSharpCompilation.Create(
            assemblyName,
            syntaxTrees,
            MergeReferences(context.NeedsAspNetCore, extraReferences),
            CompilationOptions);

        var semanticModels = new Dictionary<SyntaxTree, SemanticModel>(loadedFiles.Count);
        var declaredTypes = new List<INamedTypeSymbol>();
        var seenTypes = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        var directoryMarkers = new Dictionary<string, DirectoryMarkerInfo>(StringComparer.Ordinal);
        var allCommentMarkers = new List<ParsedMarker>();

        foreach (var file in loadedFiles)
        {
            var model = compilation.GetSemanticModel(file.SyntaxTree);
            semanticModels[file.SyntaxTree] = model;
            allCommentMarkers.AddRange(file.AllCommentMarkers);

            // Aggregate directory-level markers (+groupName, +versionName, +kubebuilder:object:generate)
            if (!directoryMarkers.TryGetValue(file.DirectoryPath, out var dirInfo))
            {
                dirInfo = new DirectoryMarkerInfo { DirectoryPath = file.DirectoryPath };
                directoryMarkers[file.DirectoryPath] = dirInfo;
            }

            foreach (var marker in file.FileLevelMarkers)
            {
                ApplyFileLevelMarker(dirInfo, marker);
            }

            // Collect all declared types (classes, structs, records, enums) in deterministic syntax order
            var root = file.SyntaxTree.GetRoot();
            foreach (var typeDecl in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
            {
                if (model.GetDeclaredSymbol(typeDecl) is INamedTypeSymbol symbol && seenTypes.Add(symbol))
                {
                    declaredTypes.Add(symbol);
                }
            }
        }

        if (throwOnErrors)
        {
            foreach (var file in loadedFiles)
            {
                ValidateMarkerAttributes(file.SyntaxTree, semanticModels[file.SyntaxTree], context.ResolutionHint);
            }
        }

        return new LoadedCompilation(
            compilation,
            loadedFiles,
            semanticModels,
            declaredTypes,
            directoryMarkers,
            allCommentMarkers,
            context.ResolutionHint,
            validateAttributes: throwOnErrors);
    }

    /// <summary>
    /// Fails when an attribute that affects generated output does not resolve or does not compile. Roslyn would otherwise drop it
    /// silently and the generated manifests would miss the corresponding markers. Errors in other code are ignored on purpose,
    /// as upstream does for references that API types never use.
    /// </summary>
    private static void ValidateMarkerAttributes(SyntaxTree tree, SemanticModel model, string? resolutionHint) =>
        ValidateAttributes(tree.GetRoot().DescendantNodes().OfType<AttributeSyntax>(), model, resolutionHint);

    internal static void ValidateDeclarationAttributes(SyntaxNode declaration, SemanticModel model, string? resolutionHint)
    {
        var lists = declaration switch
        {
            TypeDeclarationSyntax typeDecl => typeDecl.AttributeLists.Concat(
                typeDecl.ParameterList?.Parameters.SelectMany(p => p.AttributeLists) ?? []),
            BaseTypeDeclarationSyntax baseType => baseType.AttributeLists,
            MemberDeclarationSyntax member => member.AttributeLists,
            VariableDeclaratorSyntax { Parent.Parent: FieldDeclarationSyntax field } => field.AttributeLists,
            ParameterSyntax parameter => parameter.AttributeLists,
            _ => SyntaxFactory.List<AttributeListSyntax>()
        };
        ValidateAttributes(lists.SelectMany(l => l.Attributes), model, resolutionHint);
    }

    private static void ValidateAttributes(IEnumerable<AttributeSyntax> attributes, SemanticModel model, string? resolutionHint)
    {
        foreach (var attribute in attributes)
        {
            var type = model.GetTypeInfo(attribute).Type;
            if (!IsConsumedOrKubebuilderAttribute(attribute, model, type))
            {
                continue;
            }

            if (type is null or IErrorTypeSymbol)
            {
                throw new InvalidOperationException(
                    $"{SourceLocations.Of(attribute)}: marker attribute '[{attribute.Name}]' could not be resolved. " +
                    (resolutionHint ?? "Add the missing using directive or reference (references=<dll-or-dir>)."));
            }

            if (model.GetDiagnostics(attribute.Span).FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error) is { } error)
            {
                throw new InvalidOperationException(
                    $"{SourceLocations.Of(attribute)}: marker attribute '[{attribute.Name}]' is invalid: {error.GetMessage()}" +
                    (resolutionHint is null ? string.Empty : $" {resolutionHint}"));
            }
        }
    }

    private static bool IsConsumedOrKubebuilderAttribute(AttributeSyntax attribute, SemanticModel model, ITypeSymbol? resolvedType)
    {
        if (IsConsumedSimpleName(SimpleName(attribute.Name)) || IsConsumedSymbolType(resolvedType))
        {
            return true;
        }

        var symbolInfo = model.GetSymbolInfo(attribute);
        if (IsConsumedSymbolType(symbolInfo.Symbol?.ContainingType) ||
            symbolInfo.CandidateSymbols.Any(s => IsConsumedSymbolType(s.ContainingType ?? s as ITypeSymbol)))
        {
            return true;
        }

        if (ResolveAliasTarget(attribute.Name, model) is { } aliasSymbol)
        {
            if (IsConsumedSymbolType(aliasSymbol.Target as ITypeSymbol))
            {
                return true;
            }

            foreach (var syntaxRef in aliasSymbol.DeclaringSyntaxReferences)
            {
                if (syntaxRef.GetSyntax() is UsingDirectiveSyntax { NamespaceOrType: NameSyntax targetName } &&
                    IsConsumedSimpleName(SimpleName(targetName)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsConsumedSimpleName(string simpleName) =>
        simpleName.Contains("Kubebuilder", StringComparison.Ordinal) ||
        MarkerExtractor.ConsumedAttributeNames.Contains(simpleName);

    private static bool IsConsumedSymbolType(ITypeSymbol? symbol) =>
        symbol is not null &&
        (symbol.Name.Contains("Kubebuilder", StringComparison.Ordinal) ||
         MarkerExtractor.ConsumedAttributeFullNames.Contains(TypeShapes.FullName(symbol)) ||
         MarkerExtractor.ConsumedAttributeNames.Contains(StripAttributeSuffix(symbol.Name)));

    private static IAliasSymbol? ResolveAliasTarget(NameSyntax name, SemanticModel model) => name switch
    {
        QualifiedNameSyntax qualified => model.GetAliasInfo(qualified.Left) ?? model.GetAliasInfo(qualified),
        AliasQualifiedNameSyntax aliased => model.GetAliasInfo(aliased.Name),
        _ => model.GetAliasInfo(name)
    };

    private static string StripAttributeSuffix(string text)
    {
        const string suffix = "Attribute";
        return text.Length > suffix.Length && text.EndsWith(suffix, StringComparison.Ordinal) ? text[..^suffix.Length] : text;
    }

    private static string SimpleName(NameSyntax name)
    {
        var text = name switch
        {
            QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
            AliasQualifiedNameSyntax aliased => aliased.Name.Identifier.ValueText,
            SimpleNameSyntax simple => simple.Identifier.ValueText,
            _ => name.ToString()
        };
        return StripAttributeSuffix(text);
    }

    private void CollectFilesForSpec(
        string spec,
        SortedSet<string> results,
        IReadOnlySet<string>? excludedFileNames,
        ProjectResolver resolver)
    {
        var normalized = spec.Replace('\\', '/').Trim();
        var recursive = false;
        string targetPath;

        if (normalized == "..." || normalized == "./...")
        {
            recursive = true;
            targetPath = ".";
        }
        else if (normalized.EndsWith("/...", StringComparison.Ordinal))
        {
            recursive = true;
            targetPath = normalized[..^4];
            if (string.IsNullOrEmpty(targetPath))
            {
                targetPath = ".";
            }
        }
        else
        {
            targetPath = normalized;
        }

        if (_fileSystem.FileExists(targetPath))
        {
            var full = _fileSystem.GetFullPath(targetPath);
            var parentDir = NormalizeDirectory(full);
            if (!IsEligibleCSharpFile(full, parentDir, excludedFileNames))
            {
                throw NoSourceFiles(spec);
            }

            results.Add(full);
            return;
        }

        if (!_fileSystem.DirectoryExists(targetPath))
        {
            throw new DirectoryNotFoundException($"Path '{spec}' does not exist.");
        }

        var rootFull = _fileSystem.GetFullPath(targetPath);
        var searchOption = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        var found = false;
        foreach (var file in _fileSystem.EnumerateFiles(targetPath, "*.cs", searchOption))
        {
            var full = _fileSystem.GetFullPath(file);
            if (IsEligibleCSharpFile(full, rootFull, excludedFileNames) &&
                resolver.FindOwner(NormalizeDirectory(full))?.IsCompileItem(full.Replace('\\', '/'), rootFull.Replace('\\', '/')) != false)
            {
                results.Add(full);
                found = true;
            }
        }

        if (!found)
        {
            throw NoSourceFiles(spec);
        }
    }

    private static InvalidOperationException NoSourceFiles(string spec) =>
        new($"Path '{spec}' does not contain any C# source files to load.");

    public static bool IsEligibleCSharpFile(
        string filePath,
        string? scanRoot = null,
        IReadOnlySet<string>? additionalExcludedFileNames = null,
        bool includeGeneratedDeepCopy = false)
    {
        var normalized = filePath.Replace('\\', '/');
        if (!normalized.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var fileName = Path.GetFileName(normalized);
        if (!includeGeneratedDeepCopy &&
            (fileName.Equals("DeepCopy.g.cs", StringComparison.OrdinalIgnoreCase) ||
             fileName.Equals("zz_generated.deepcopy.cs", StringComparison.OrdinalIgnoreCase) ||
             fileName.EndsWith("ApplyConfiguration.g.cs", StringComparison.OrdinalIgnoreCase) ||
             fileName.Equals("ApplyConfigurationContext.g.cs", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (additionalExcludedFileNames is not null && additionalExcludedFileNames.Contains(fileName))
        {
            return false;
        }

        var pathToCheck = normalized;
        if (!string.IsNullOrWhiteSpace(scanRoot))
        {
            var normalizedRoot = scanRoot.Replace('\\', '/').TrimEnd('/');
            if (normalizedRoot.Length == 0)
            {
                pathToCheck = normalized.TrimStart('/');
            }
            else if (normalized.StartsWith(normalizedRoot + "/", StringComparison.Ordinal))
            {
                pathToCheck = normalized[(normalizedRoot.Length + 1)..];
            }
            else if (OperatingSystem.IsWindows() &&
                     normalized.StartsWith(normalizedRoot + "/", StringComparison.OrdinalIgnoreCase))
            {
                pathToCheck = normalized[(normalizedRoot.Length + 1)..];
            }
        }

        var segments = pathToCheck.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // Check directory segments only (exclude the file name itself)
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (ExcludedDirectoryNames.Contains(segments[i]) ||
                segments[i].EndsWith(TestProjectSuffix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    internal static string NormalizeDirectory(string filePath)
    {
        var normalized = filePath.Replace('\\', '/');
        var lastSlash = normalized.LastIndexOf('/');
        return lastSlash < 0 ? "." : (lastSlash == 0 ? "/" : normalized[..lastSlash]);
    }

    private static List<ParsedMarker> ExtractFileLevelMarkers(SyntaxTree tree)
    {
        var markers = new List<ParsedMarker>();
        var root = tree.GetCompilationUnitRoot();
        var visitedSpans = new HashSet<int>();

        void AddFromTrivia(IEnumerable<SyntaxTrivia> triviaList, bool groupVersionOnly = false)
        {
            foreach (var trivia in triviaList)
            {
                if (!visitedSpans.Add(trivia.SpanStart))
                {
                    continue;
                }

                foreach (var parsed in MarkerCommentParser.ParseTrivia([trivia]))
                {
                    if (!groupVersionOnly ||
                        parsed.Name.Equals("groupName", StringComparison.OrdinalIgnoreCase) ||
                        parsed.Name.Equals("versionName", StringComparison.OrdinalIgnoreCase))
                    {
                        markers.Add(parsed);
                    }
                }
            }
        }

        // 1. Leading trivia of usings and assembly/module attribute lists are always file-level
        foreach (var u in root.Usings)
        {
            AddFromTrivia(u.GetLeadingTrivia());
        }
        foreach (var attr in root.AttributeLists)
        {
            AddFromTrivia(attr.GetLeadingTrivia());
        }

        // 2. Inspect top-level members and namespace declarations (never descend into method bodies)
        void ProcessMemberList(SyntaxList<MemberDeclarationSyntax> members)
        {
            foreach (var member in members)
            {
                if (member is BaseNamespaceDeclarationSyntax ns)
                {
                    AddFromTrivia(ns.GetLeadingTrivia());
                    foreach (var nsUsing in ns.Usings)
                    {
                        AddFromTrivia(nsUsing.GetLeadingTrivia());
                    }

                    ProcessMemberList(ns.Members);

                    if (ns is NamespaceDeclarationSyntax blockNs)
                    {
                        AddFromTrivia(blockNs.CloseBraceToken.LeadingTrivia);
                    }
                }
                else
                {
                    var leading = member.GetLeadingTrivia();
                    // Trivia separated by a blank line from the type/member is file/namespace-level
                    var detached = MarkerCommentParser.GetDetachedLeadingTrivia(leading);
                    AddFromTrivia(detached);

                    // Contiguous leading trivia on top-level/namespace types may still declare +groupName/+versionName,
                    // but must NOT leak type-level +kubebuilder:object:generate=false into directory defaults.
                    var attached = MarkerCommentParser.GetAttachedLeadingTrivia(leading);
                    AddFromTrivia(attached, groupVersionOnly: true);
                }
            }
        }

        ProcessMemberList(root.Members);

        // 3. EndOfFileToken leading trivia captures comment-only files (e.g. GroupVersionInfo.cs) and trailing comments
        AddFromTrivia(root.EndOfFileToken.LeadingTrivia);

        return markers;
    }

    internal static IReadOnlyList<(ParsedMarker Marker, MarkerTarget Target)> BuildTargetedCommentMarkers(
        SyntaxTree tree,
        IReadOnlyList<ParsedMarker> allMarkers,
        IReadOnlyList<ParsedMarker> fileLevelMarkers)
    {
        var targetsBySite = new Dictionary<(int SpanStart, int Line, string Raw), MarkerTarget>(allMarkers.Count);
        void Record(IEnumerable<ParsedMarker> markers, MarkerTarget target)
        {
            foreach (var m in markers)
            {
                targetsBySite[(m.TriviaSpanStart, m.LineNumber, m.RawText)] = target;
            }
        }

        Record(fileLevelMarkers, MarkerTarget.Package);

        var root = tree.GetRoot();
        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case BaseTypeDeclarationSyntax typeDecl:
                    Record(MarkerCommentParser.CollectLeadingCommentMarkers(typeDecl, excludeDetachedFileGenerate: true), MarkerTarget.Type);
                    if (typeDecl is TypeDeclarationSyntax { ParameterList: { } primaryCtor })
                    {
                        foreach (var param in primaryCtor.Parameters)
                        {
                            Record(MarkerCommentParser.CollectLeadingCommentMarkers(param), MarkerTarget.Field);
                        }
                    }

                    break;

                case PropertyDeclarationSyntax or BaseFieldDeclarationSyntax or EnumMemberDeclarationSyntax:
                    Record(MarkerCommentParser.CollectLeadingCommentMarkers(node), MarkerTarget.Field);
                    break;

                case BaseMethodDeclarationSyntax:
                    Record(MarkerCommentParser.CollectLeadingCommentMarkers(node), MarkerTarget.Method);
                    break;
            }
        }

        return allMarkers
            .Select(m => (m, targetsBySite.GetValueOrDefault((m.TriviaSpanStart, m.LineNumber, m.RawText), MarkerTarget.None)))
            .ToList();
    }

    private static void ApplyFileLevelMarker(DirectoryMarkerInfo dirInfo, ParsedMarker marker)
    {
        if (marker.Name.Equals("groupName", StringComparison.OrdinalIgnoreCase) && marker.PositionalValue is not null)
        {
            dirInfo.GroupName = ParsedMarker.Unquote(marker.PositionalValue);
        }
        else if (marker.Name.Equals("versionName", StringComparison.OrdinalIgnoreCase) && marker.PositionalValue is not null)
        {
            dirInfo.VersionName = ParsedMarker.Unquote(marker.PositionalValue);
        }
        else if (marker.Name.Equals("kubebuilder:object:generate", StringComparison.OrdinalIgnoreCase))
        {
            dirInfo.GenerateDeepCopy = marker.GetPositionalBool();
        }
        else if (marker.Name.Equals("kubebuilder:ac:generate", StringComparison.OrdinalIgnoreCase))
        {
            dirInfo.GenerateApplyConfiguration = marker.GetPositionalBool();
        }
        else if (marker.Name.Equals("kubebuilder:ac:output:package", StringComparison.OrdinalIgnoreCase))
        {
            dirInfo.ApplyConfigurationOutputPackage = ParsedMarker.ParseScalarString(marker.PositionalValue ?? string.Empty);
        }
        else if (marker.Name.Equals("k8s:deepcopy-gen", StringComparison.OrdinalIgnoreCase))
        {
            var raw = (marker.PositionalValue ?? string.Empty).Trim();
            var comma = raw.IndexOf(',');
            var firstArg = comma < 0 ? raw : raw[..comma];
            dirInfo.LegacyGenerateDeepCopy = string.Equals(firstArg, "package", StringComparison.Ordinal);
        }
        else if (MarkerRegistry.Is(marker, "kubebuilder:skip"))
        {
            dirInfo.Skip = true;
        }
        else if (marker.Name.Equals("kubebuilder:validation:Optional", StringComparison.OrdinalIgnoreCase))
        {
            dirInfo.FieldsOptional = true;
        }
        else if (marker.Name.Equals("kubebuilder:validation:Required", StringComparison.OrdinalIgnoreCase))
        {
            dirInfo.FieldsRequired = true;
        }
    }

    private static string GetReferenceSimpleName(MetadataReference reference)
    {
        switch (reference)
        {
            case PortableExecutableReference pe when !string.IsNullOrEmpty(pe.FilePath):
                return Path.GetFileNameWithoutExtension(pe.FilePath);
            case PortableExecutableReference pe:
                if (pe.GetMetadata() is AssemblyMetadata asmMeta && asmMeta.GetModules().FirstOrDefault() is { } module)
                {
                    var reader = module.GetMetadataReader();
                    if (reader.IsAssembly)
                    {
                        return reader.GetString(reader.GetAssemblyDefinition().Name);
                    }

                    if (!string.IsNullOrEmpty(module.Name))
                    {
                        return Path.GetFileNameWithoutExtension(module.Name);
                    }
                }

                return string.Empty;
            case CompilationReference cr:
                return cr.Compilation.AssemblyName ?? string.Empty;
            default:
                return !string.IsNullOrEmpty(reference.Display) && !reference.Display.StartsWith('<')
                    ? Path.GetFileNameWithoutExtension(reference.Display)
                    : string.Empty;
        }
    }

    private static bool IsExcludedToolAssemblyName(string simpleName) =>
        simpleName.Equals("ControllerTools", StringComparison.OrdinalIgnoreCase) ||
        simpleName.Equals("controller-gen", StringComparison.OrdinalIgnoreCase) ||
        simpleName.Equals("YamlDotNet", StringComparison.OrdinalIgnoreCase) ||
        simpleName.StartsWith("Microsoft.CodeAnalysis", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<MetadataReference> BuildCoreFrameworkReferences()
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var runtimeDir = Path.GetFullPath(RuntimeEnvironment.GetRuntimeDirectory())
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string tpa)
        {
            foreach (var path in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var full = Path.GetFullPath(path);
                var name = Path.GetFileNameWithoutExtension(full);
                if (full.StartsWith(runtimeDir, comparison) && !IsExcludedToolAssemblyName(name) && File.Exists(full))
                {
                    paths.Add(full);
                }
            }
        }

        // Ensure core BCL assemblies are always present even under custom hosts.
        foreach (var type in (Type[])[typeof(object), typeof(Enumerable), typeof(JsonSerializer), typeof(RequiredAttribute)])
        {
            var loc = type.Assembly.Location;
            if (!string.IsNullOrEmpty(loc) && File.Exists(loc))
            {
                paths.Add(Path.GetFullPath(loc));
            }
        }

        return paths
            .OrderBy(p => p, StringComparer.Ordinal)
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToList();
    }

    private static IReadOnlyList<MetadataReference> BuildDefaultReferences()
    {
        var byName = new Dictionary<string, MetadataReference>(StringComparer.OrdinalIgnoreCase);
        foreach (var coreRef in CoreFrameworkReferences.Value)
        {
            byName[GetReferenceSimpleName(coreRef)] = coreRef;
        }

        // Bundled Kubernetes/Cubebuilder API model assemblies act as overridable defaults when compiling standalone sources.
        foreach (var type in (Type[])[typeof(KubebuilderObjectAttribute), typeof(V1ObjectMeta), typeof(k8s.IKubernetesObject)])
        {
            var loc = type.Assembly.Location;
            if (!string.IsNullOrEmpty(loc) && File.Exists(loc))
            {
                var name = Path.GetFileNameWithoutExtension(loc);
                if (!IsExcludedToolAssemblyName(name))
                {
                    byName.TryAdd(name, MetadataReference.CreateFromFile(loc));
                }
            }
        }

        return byName.Values
            .OrderBy(GetReferenceSimpleName, StringComparer.Ordinal)
            .ToList();
    }

    private static IReadOnlyList<MetadataReference> BuildAspNetCoreReferences()
    {
        var netCoreDir = Path.GetFullPath(RuntimeEnvironment.GetRuntimeDirectory())
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var runtimeVersion = Path.GetFileName(netCoreDir);
        var sharedRoot = Path.GetDirectoryName(Path.GetDirectoryName(netCoreDir));
        if (string.IsNullOrEmpty(sharedRoot))
        {
            return [];
        }

        var aspNetRoot = Path.Combine(sharedRoot, "Microsoft.AspNetCore.App");
        if (!Directory.Exists(aspNetRoot))
        {
            return [];
        }

        var exactDir = Path.Combine(aspNetRoot, runtimeVersion);
        string? selectedDir = Directory.Exists(exactDir)
            ? exactDir
            : Directory.EnumerateDirectories(aspNetRoot)
                .OrderByDescending(d => Version.TryParse(Path.GetFileName(d).Split('-')[0], out var v)
                    ? (v.Major == Environment.Version.Major ? 1 : 0, v)
                    : (0, new Version(0, 0)))
                .FirstOrDefault();

        if (selectedDir is null)
        {
            return [];
        }

        return Directory.EnumerateFiles(selectedDir, "*.dll", SearchOption.TopDirectoryOnly)
            .OrderBy(f => f, StringComparer.Ordinal)
            .Where(f => !CoreFrameworkNames.Value.Contains(Path.GetFileNameWithoutExtension(f)) &&
                        !IsExcludedToolAssemblyName(Path.GetFileNameWithoutExtension(f)) &&
                        AssemblyReferences.IsManagedHostFile(f))
            .Select(f => (MetadataReference)MetadataReference.CreateFromFile(f))
            .ToList();
    }
}
