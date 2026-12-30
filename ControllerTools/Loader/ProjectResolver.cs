using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using KubeMachinery.FileSystem;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace ControllerTools.Loader;

/// <summary>
/// Everything an enclosing project contributes to one compilation unit beyond the files selected by <c>paths=</c>.
/// </summary>
internal sealed record ProjectContext(
    string AssemblyName,
    IReadOnlyCollection<string> SourceFiles,
    IReadOnlyList<GlobalUsing>? GlobalUsings,
    IReadOnlyDictionary<string, CSharpParseOptions> ParseOptionsByFile,
    IReadOnlyDictionary<string, string> SupportSources,
    IReadOnlyList<MetadataReference> References,
    bool NeedsAspNetCore,
    string? ResolutionHint)
{
    /// <summary>The context for sources without a project: SDK default usings and no extra references.</summary>
    public static ProjectContext WithoutProject(
        IReadOnlyCollection<string> sourceFiles,
        string assemblyName = "ControllerToolsAnalysis") => new(
        assemblyName,
        sourceFiles,
        null,
        new Dictionary<string, CSharpParseOptions>(),
        new Dictionary<string, string>(),
        [],
        NeedsAspNetCore: false,
        ResolutionHint: null);
}

/// <summary>
/// Finds the projects that own the loaded sources and resolves their global usings, preprocessor symbols, remaining sources,
/// project references, shared framework references, and restored NuGet packages without invoking MSBuild.
/// Each owning <c>.csproj</c> produces an isolated <see cref="ProjectContext"/> so conflicting <c>GlobalUsings</c> or
/// <c>internal</c> symbols never pollute unrelated projects during multi-project <c>paths=./...</c> runs.
/// </summary>
internal sealed class ProjectResolver
{
    private readonly IFileSystem _fileSystem;
    private readonly Dictionary<string, MsBuildProject> _projects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _projectByDirectory = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (MetadataReference? Reference, bool NeedsAspNetCore, List<string> Problems)> _compiledProjectCache =
        new(StringComparer.Ordinal);

    public ProjectResolver(IFileSystem fileSystem)
    {
        _fileSystem = fileSystem;
    }

    /// <summary>Returns the nearest project enclosing <paramref name="directory"/>, if any.</summary>
    public MsBuildProject? FindOwner(string directory)
    {
        if (!_projectByDirectory.TryGetValue(directory, out var path))
        {
            path = FindProjectFile(directory);
            _projectByDirectory[directory] = path;
        }

        return path is null ? null : LoadProject(path);
    }

    /// <summary>
    /// Partitions <paramref name="files"/> by their owning <c>.csproj</c> and builds one isolated <see cref="ProjectContext"/> per project.
    /// </summary>
    public IReadOnlyList<ProjectContext> ResolveUnits(IReadOnlyCollection<string> files, IReadOnlySet<string>? excludedFileNames)
    {
        var byOwner = files
            .Select(f => (File: f, Project: FindOwner(CSharpSourceLoader.NormalizeDirectory(f))))
            .ToList();

        var ownedGroups = byOwner
            .Where(x => x.Project is not null)
            .GroupBy(x => x.Project!, x => x.File)
            .OrderBy(g => g.Key.FilePath, StringComparer.Ordinal)
            .ToList();
        var unownedFiles = byOwner
            .Where(x => x.Project is null)
            .Select(x => x.File)
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

        if (ownedGroups.Count == 0)
        {
            return [ProjectContext.WithoutProject(files)];
        }

        var units = new List<ProjectContext>(ownedGroups.Count + (unownedFiles.Count > 0 ? 1 : 0));
        foreach (var group in ownedGroups)
        {
            units.Add(ResolveSingleProject(group.Key, group.OrderBy(f => f, StringComparer.Ordinal).ToList(), excludedFileNames));
        }

        if (unownedFiles.Count > 0)
        {
            units.Add(ProjectContext.WithoutProject(unownedFiles));
        }

        return units;
    }

    private ProjectContext ResolveSingleProject(
        MsBuildProject project,
        IReadOnlyList<string> selectedFiles,
        IReadOnlySet<string>? excludedFileNames)
    {
        var selectedSet = selectedFiles.ToHashSet(StringComparer.Ordinal);
        var parseOptions = selectedFiles.ToDictionary(f => f, _ => ParseOptions(project), StringComparer.Ordinal);
        var support = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var file in EnumerateSources(project, includeGeneratedDeepCopy: false).Where(f =>
                     !selectedSet.Contains(f) && excludedFileNames?.Contains(Path.GetFileName(f)) != true))
        {
            if (support.TryAdd(file, _fileSystem.ReadAllText(file)))
            {
                parseOptions[file] = ParseOptions(project);
            }
        }

        var ancestors = new HashSet<string>(StringComparer.Ordinal) { project.FilePath };
        var scope = new ReferenceScope(this, project.FilePath);
        scope.ResolveProjectDependencies(project, ancestors);

        return new ProjectContext(
            project.AssemblyName,
            selectedFiles,
            project.GlobalUsings.Distinct().ToList(),
            parseOptions,
            support,
            scope.References.Values.ToList(),
            scope.NeedsAspNetCore,
            scope.Problems.Count == 0 ? null : string.Join(" ", scope.Problems.Distinct()));
    }

    private string? FindProjectFile(string directory)
    {
        foreach (var candidate in ProjectFiles.SelfAndParents(directory))
        {
            var found = ProjectFiles.Enumerate(_fileSystem, candidate, "*.csproj", SearchOption.TopDirectoryOnly);
            if (found.Count > 0)
            {
                var directoryName = Path.GetFileName(candidate);
                return found
                    .OrderBy(f => Path.GetFileNameWithoutExtension(f).Equals(directoryName, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(f => f, StringComparer.Ordinal)
                    .First();
            }

            if (ProjectFiles.DirectoryExists(_fileSystem, $"{candidate.TrimEnd('/')}/.git") ||
                ProjectFiles.Exists(_fileSystem, $"{candidate.TrimEnd('/')}/.git"))
            {
                return null;
            }
        }

        return null;
    }

    private MsBuildProject LoadProject(string path)
    {
        if (!_projects.TryGetValue(path, out var project))
        {
            project = MsBuildProject.Load(_fileSystem, path);
            _projects[path] = project;
        }

        return project;
    }

    private static CSharpParseOptions ParseOptions(MsBuildProject project) =>
        CSharpSourceLoader.DefaultParseOptions.WithPreprocessorSymbols(project.PreprocessorSymbols);

    private IEnumerable<string> EnumerateSources(MsBuildProject project, bool includeGeneratedDeepCopy) =>
        ProjectFiles.Enumerate(_fileSystem, project.Directory, "*.cs", SearchOption.AllDirectories)
            .Where(f => CSharpSourceLoader.IsEligibleCSharpFile(f, project.Directory, includeGeneratedDeepCopy: includeGeneratedDeepCopy) &&
                        project.IsCompileItem(f, project.Directory) &&
                        FindOwner(CSharpSourceLoader.NormalizeDirectory(f)) == project)
            .Concat(project.LinkedSources.Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.Ordinal);

    private string? SelectGeneratedAssemblyInfoFile(MsBuildProject project)
    {
        var candidates = ProjectFiles.Enumerate(_fileSystem, project.IntermediateDirectory, "*.AssemblyInfo.cs", SearchOption.AllDirectories);
        if (candidates.Count == 0)
        {
            return null;
        }

        var tfm = project.TargetFramework;
        return candidates
            .OrderBy(path => !string.IsNullOrEmpty(tfm) && path.Contains($"/{tfm}/", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(path => path.Contains("/Debug/", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(path => path, StringComparer.Ordinal)
            .First();
    }

    private (MetadataReference? Reference, bool NeedsAspNetCore, List<string> Problems, bool SkippedCycle) CompileOrLoadReferencedProject(
        string path,
        HashSet<string> ancestors)
    {
        if (_compiledProjectCache.TryGetValue(path, out var cached))
        {
            return (cached.Reference, cached.NeedsAspNetCore, cached.Problems, false);
        }

        if (!ancestors.Add(path))
        {
            return (null, false, [], true);
        }

        try
        {
            var project = LoadProject(path);
            var scope = new ReferenceScope(this, path);
            scope.ResolveProjectDependencies(project, ancestors);

            var sources = path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                ? EnumerateSources(project, includeGeneratedDeepCopy: true).ToList()
                : [];
            if (sources.Count > 0)
            {
                var options = ParseOptions(project);
                var trees = sources
                    .Select(f => CSharpSyntaxTree.ParseText(_fileSystem.ReadAllText(f), options, f))
                    .Append(CSharpSourceLoader.CreateGlobalUsingsTree(project.GlobalUsings))
                    .ToList();

                string? assemblyInfoContent = null;
                if (SelectGeneratedAssemblyInfoFile(project) is { } assemblyInfoPath)
                {
                    assemblyInfoContent = _fileSystem.ReadAllText(assemblyInfoPath);
                    trees.Add(CSharpSyntaxTree.ParseText(assemblyInfoContent, options, assemblyInfoPath));
                }

                if (BuildSyntheticInternalsVisibleTo(project.InternalsVisibleTo, assemblyInfoContent) is { } ivtSource)
                {
                    trees.Add(CSharpSyntaxTree.ParseText(ivtSource, options, path: string.Empty));
                }

                var refCompilation = CSharpCompilation.Create(
                    project.AssemblyName,
                    trees,
                    CSharpSourceLoader.MergeReferences(scope.NeedsAspNetCore, scope.References.Values),
                    CSharpSourceLoader.CompilationOptions);
                foreach (var tree in trees.Where(t => !string.IsNullOrEmpty(t.FilePath) && !t.FilePath.EndsWith(".AssemblyInfo.cs", StringComparison.OrdinalIgnoreCase)))
                {
                    var model = refCompilation.GetSemanticModel(tree);
                    foreach (var decl in tree.GetRoot().DescendantNodes())
                    {
                        CSharpSourceLoader.ValidateDeclarationAttributes(decl, model, null);
                    }
                }

                var problems = scope.Problems.Distinct(StringComparer.Ordinal).ToList();
                var compiledRef = (MetadataReference)refCompilation.ToMetadataReference();
                if (!scope.SkippedCycle)
                {
                    _compiledProjectCache[path] = (compiledRef, scope.NeedsAspNetCore, problems);
                }

                return (compiledRef, scope.NeedsAspNetCore, problems, scope.SkippedCycle);
            }

            var output = ((string[])["Debug", "Release"])
                .Select(configuration => $"{project.Directory}/bin/{configuration}/{project.TargetFramework}/{project.AssemblyName}.dll")
                .FirstOrDefault(p => ProjectFiles.Exists(_fileSystem, p));
            if (output is not null && AssemblyReferences.TryLoad(_fileSystem, output) is { } dllRef)
            {
                var problems = scope.Problems.Distinct(StringComparer.Ordinal).ToList();
                if (!scope.SkippedCycle)
                {
                    _compiledProjectCache[path] = (dllRef, scope.NeedsAspNetCore, problems);
                }

                return (dllRef, scope.NeedsAspNetCore, problems, scope.SkippedCycle);
            }

            scope.Problems.Add($"Project '{path}' has neither C# sources nor build output; run 'dotnet build' first.");
            var failedProblems = scope.Problems.Distinct(StringComparer.Ordinal).ToList();
            if (!scope.SkippedCycle)
            {
                _compiledProjectCache[path] = (null, scope.NeedsAspNetCore, failedProblems);
            }

            return (null, scope.NeedsAspNetCore, failedProblems, scope.SkippedCycle);
        }
        finally
        {
            ancestors.Remove(path);
        }
    }

    private static string? BuildSyntheticInternalsVisibleTo(List<string> friends, string? existingAssemblyInfo)
    {
        if (friends.Count == 0)
        {
            return null;
        }

        var sb = new StringBuilder();
        foreach (var friend in friends.Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.Ordinal))
        {
            if (HasExistingInternalsVisibleTo(existingAssemblyInfo, friend))
            {
                continue;
            }

            sb.AppendLine($"[assembly: global::System.Runtime.CompilerServices.InternalsVisibleTo(\"{friend.Replace("\"", "\\\"")}\")]");
        }

        return sb.Length == 0 ? null : sb.ToString();
    }

    private static bool HasExistingInternalsVisibleTo(string? assemblyInfo, string friend) =>
        !string.IsNullOrEmpty(assemblyInfo) &&
        assemblyInfo.Split('\n').Any(line =>
            line.Contains("InternalsVisibleTo", StringComparison.Ordinal) &&
            line.Contains($"\"{friend}\"", StringComparison.Ordinal));

    private sealed class ReferenceScope(ProjectResolver owner, string rootProjectPath)
    {
        public Dictionary<string, MetadataReference> References { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> CollectedProjects { get; } = new(StringComparer.Ordinal) { rootProjectPath };
        public List<string> Problems { get; } = [];
        public bool NeedsAspNetCore { get; private set; }
        public bool SkippedCycle { get; private set; }

        public void ResolveProjectDependencies(MsBuildProject project, HashSet<string> ancestors)
        {
            if (project.FrameworkReferences.Contains("Microsoft.AspNetCore.App", StringComparer.OrdinalIgnoreCase))
            {
                NeedsAspNetCore = true;
            }

            ResolvePackages(project);
            foreach (var reference in project.ProjectReferences)
            {
                ResolveProjectReference(reference, project, ancestors);
            }
        }

        private void ResolveProjectReference(string path, MsBuildProject referencedBy, HashSet<string> ancestors)
        {
            if (ancestors.Contains(path))
            {
                SkippedCycle = true;
                return;
            }

            if (!CollectedProjects.Add(path))
            {
                return;
            }

            if (!ProjectFiles.Exists(owner._fileSystem, path))
            {
                Problems.Add($"Project '{referencedBy.FilePath}' references missing project '{path}'.");
                return;
            }

            var refProject = owner.LoadProject(path);
            foreach (var transitive in refProject.ProjectReferences)
            {
                ResolveProjectReference(transitive, refProject, ancestors);
            }

            ResolvePackages(refProject);
            var (metadataRef, refNeedsAspNet, refProblems, childSkippedCycle) = owner.CompileOrLoadReferencedProject(path, ancestors);
            if (refNeedsAspNet)
            {
                NeedsAspNetCore = true;
            }

            if (childSkippedCycle)
            {
                SkippedCycle = true;
            }

            Problems.AddRange(refProblems);
            if (metadataRef is not null)
            {
                References[refProject.AssemblyName] = metadataRef;
            }
        }

        private void ResolvePackages(MsBuildProject project)
        {
            var assetsPath = $"{project.IntermediateDirectory}/project.assets.json";
            var restored = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hasAssets = ProjectFiles.Exists(owner._fileSystem, assetsPath);
            if (hasAssets)
            {
                LoadAssets(assetsPath, project.TargetFramework, restored);
            }

            var missing = project.PackageReferences
                .Where(p => !restored.Contains(p) && !References.ContainsKey(p) && !CSharpSourceLoader.DefaultReferenceNames.Contains(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (missing.Count > 0)
            {
                Problems.Add(
                    $"Project '{project.FilePath}' declares packages that are not available ({string.Join(", ", missing)}) because " +
                    (hasAssets ? $"'{assetsPath}' is out of date or the package cache is incomplete" : $"'{assetsPath}' does not exist") +
                    "; run 'dotnet restore' first.");
            }
        }

        private void LoadAssets(string assetsPath, string? targetFramework, HashSet<string> restored)
        {
            JsonDocument assets;
            try
            {
                assets = JsonDocument.Parse(owner._fileSystem.ReadAllText(assetsPath));
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"{assetsPath}: invalid NuGet assets file: {ex.Message}. Run 'dotnet restore' again.", ex);
            }

            using (assets)
            {
                var root = assets.RootElement;
                if (InspectAssetsFrameworkReferences(root))
                {
                    NeedsAspNetCore = true;
                }

                if (!root.TryGetProperty("targets", out var targets) || !root.TryGetProperty("libraries", out var libraries))
                {
                    return;
                }

                var allTargets = targets.EnumerateObject().ToList();
                if (allTargets.Count == 0)
                {
                    return;
                }

                JsonProperty target;
                if (!string.IsNullOrWhiteSpace(targetFramework))
                {
                    var exact = allTargets.FirstOrDefault(t => t.Name.Equals(targetFramework, StringComparison.OrdinalIgnoreCase));
                    var ridSpecific = allTargets.FirstOrDefault(t =>
                        t.Name.StartsWith(targetFramework + "/", StringComparison.OrdinalIgnoreCase));
                    if (exact.Value.ValueKind == JsonValueKind.Object)
                    {
                        target = exact;
                    }
                    else if (ridSpecific.Value.ValueKind == JsonValueKind.Object)
                    {
                        target = ridSpecific;
                    }
                    else
                    {
                        Problems.Add($"'{assetsPath}' has no target matching '{targetFramework}'; run 'dotnet restore' first.");
                        return;
                    }
                }
                else
                {
                    var portable = allTargets.Where(t => !t.Name.Contains('/')).ToList();
                    var pool = portable.Count > 0 ? portable : allTargets;
                    var bestName = MsBuildProject.SelectBestTargetFramework(pool.Select(t => t.Name.Split('/')[0]));
                    target = pool.FirstOrDefault(
                        t => bestName is not null &&
                             (t.Name.Equals(bestName, StringComparison.OrdinalIgnoreCase) ||
                              t.Name.StartsWith(bestName + "/", StringComparison.OrdinalIgnoreCase)),
                        pool[0]);
                }

                var folders = PackageFolders(root, assetsPath).ToList();
                foreach (var library in target.Value.EnumerateObject())
                {
                    if (library.Value.TryGetProperty("frameworkReferences", out var libFwRefs) &&
                        libFwRefs.ValueKind == JsonValueKind.Array &&
                        libFwRefs.EnumerateArray().Any(e => string.Equals(e.GetString(), "Microsoft.AspNetCore.App", StringComparison.OrdinalIgnoreCase)))
                    {
                        NeedsAspNetCore = true;
                    }

                    if (!library.Value.TryGetProperty("type", out var type) || type.GetString() != "package" ||
                        !libraries.TryGetProperty(library.Name, out var info) ||
                        !info.TryGetProperty("path", out var packagePath))
                    {
                        continue;
                    }

                    var normalizedPackagePath = NormalizeAssetSubpath(packagePath.GetString(), assetsPath, "library path");
                    var assemblies = library.Value.TryGetProperty("compile", out var compile)
                        ? compile.EnumerateObject()
                            .Select(a => a.Name)
                            .Where(a => a.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                            .Select(a => NormalizeAssetSubpath(a, assetsPath, "compile asset path"))
                            .ToList()
                        : [];
                    if (assemblies.All(a => folders.Any(f => AddPackageAssembly(f, $"{normalizedPackagePath}/{a}"))))
                    {
                        var slash = library.Name.IndexOf('/');
                        restored.Add(slash > 0 ? library.Name[..slash] : library.Name);
                    }
                }
            }
        }

        private static bool InspectAssetsFrameworkReferences(JsonElement root)
        {
            if (!root.TryGetProperty("project", out var project) ||
                !project.TryGetProperty("frameworks", out var frameworks) ||
                frameworks.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (var tfm in frameworks.EnumerateObject())
            {
                if (tfm.Value.TryGetProperty("frameworkReferences", out var fwRefs) &&
                    fwRefs.ValueKind == JsonValueKind.Object &&
                    fwRefs.EnumerateObject().Any(f => f.Name.Equals("Microsoft.AspNetCore.App", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }

            return false;
        }

        private bool AddPackageAssembly(string packageFolder, string normalizedRelativeAsset)
        {
            var candidate = $"{packageFolder}/{normalizedRelativeAsset}";
            FileSystemPathGuard.EnsureContainedInRoot(packageFolder, candidate, normalizedRelativeAsset);
            return AddAssembly(candidate);
        }

        /// <summary>
        /// Adds a user package assembly unless already loaded in this scope or superseded by the host .NET core BCL framework.
        /// User packages (such as a newer <c>KubernetesClient.dll</c>) take precedence over <c>controller-gen</c>'s bundled fallbacks.
        /// </summary>
        private bool AddAssembly(string path)
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (References.ContainsKey(name))
            {
                return true;
            }

            if (AssemblyReferences.TryLoad(owner._fileSystem, path) is not { } reference)
            {
                return false;
            }

            if (!CSharpSourceLoader.CoreFrameworkReferenceNames.Contains(name))
            {
                References[name] = reference;
            }

            return true;
        }
    }

    private static string NormalizeAssetSubpath(string? rawPath, string assetsPath, string description)
    {
        try
        {
            return FileSystemPathGuard.NormalizeRelativePath(rawPath ?? string.Empty, description);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            throw new InvalidOperationException($"{assetsPath}: invalid NuGet {description} '{rawPath}': {ex.Message}", ex);
        }
    }

    private static IEnumerable<string> PackageFolders(JsonElement root, string assetsPath)
    {
        if (root.TryGetProperty("packageFolders", out var folders))
        {
            foreach (var folder in folders.EnumerateObject())
            {
                var raw = folder.Name;
                var normalized = raw.Replace('\\', '/').TrimEnd('/');
                var hasTraversal = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries)
                    .Contains("..", StringComparer.Ordinal);
                var isUnixRooted = normalized.StartsWith('/') && !normalized.StartsWith("//", StringComparison.Ordinal);
                var isWindowsDriveRooted = normalized.Length >= 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':' &&
                                           (normalized.Length == 2 || normalized[2] == '/');
                var isWindowsUncRooted = raw.StartsWith(@"\\", StringComparison.Ordinal) ||
                                         normalized.StartsWith("//", StringComparison.Ordinal);

                if (normalized.Length == 0 || hasTraversal || (!isUnixRooted && !isWindowsDriveRooted && !isWindowsUncRooted))
                {
                    throw new InvalidOperationException(
                        $"{assetsPath}: invalid NuGet package folder '{raw}': path must be a rooted canonical directory.");
                }

                // Cross-OS assets files (e.g. Windows C:\Users\... on Linux, or Unix /home/... on Windows) cannot exist locally;
                // skip them gracefully so resolution falls back to NUGET_PACKAGES and ~/.nuget/packages.
                if (OperatingSystem.IsWindows() ? isUnixRooted : (isWindowsDriveRooted || isWindowsUncRooted))
                {
                    continue;
                }

                yield return normalized;
            }
        }

        if (Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } configured)
        {
            yield return configured.Replace('\\', '/').TrimEnd('/');
        }

        if (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } profile)
        {
            yield return Path.Combine(profile, ".nuget", "packages").Replace('\\', '/').TrimEnd('/');
        }
    }
}

/// <summary>
/// Loads managed assemblies as metadata references.
/// </summary>
internal static class AssemblyReferences
{
    /// <summary>Returns <see langword="null"/> when the file does not exist in <paramref name="fileSystem"/> or is not a managed assembly.</summary>
    public static MetadataReference? TryLoad(IFileSystem fileSystem, string path)
    {
        var bytes = ProjectFiles.Exists(fileSystem, path) ? fileSystem.ReadAllBytes(path) : null;
        return bytes is not null && IsManaged(bytes) ? MetadataReference.CreateFromImage(bytes, filePath: path) : null;
    }

    public static bool IsManagedHostFile(string hostFilePath)
    {
        try
        {
            using var stream = File.OpenRead(hostFilePath);
            using var reader = new PEReader(stream);
            return reader.HasMetadata;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// Expands the <c>references=</c> entries: each is an assembly or a directory whose managed <c>*.dll</c> files are all referenced.
    /// Explicit references override bundled non-BCL libraries such as <c>KubernetesClient.dll</c>.
    /// </summary>
    public static List<MetadataReference> LoadExplicit(IFileSystem fileSystem, IEnumerable<string> entries)
    {
        var references = new Dictionary<string, MetadataReference>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries.Select(e => e.Trim()).Where(e => e.Length > 0))
        {
            if (fileSystem.DirectoryExists(entry))
            {
                foreach (var file in fileSystem.EnumerateFiles(entry, "*.dll"))
                {
                    if (TryLoad(fileSystem, fileSystem.GetFullPath(file)) is { } reference)
                    {
                        references.TryAdd(Path.GetFileNameWithoutExtension(file), reference);
                    }
                }
            }
            else if (fileSystem.FileExists(entry))
            {
                references[Path.GetFileNameWithoutExtension(entry)] = TryLoad(fileSystem, fileSystem.GetFullPath(entry))
                    ?? throw new InvalidOperationException($"Reference '{entry}' is not a managed .NET assembly.");
            }
            else
            {
                throw new FileNotFoundException($"Reference '{entry}' does not exist.", entry);
            }
        }

        return references
            .Where(r => !CSharpSourceLoader.CoreFrameworkReferenceNames.Contains(r.Key))
            .Select(r => r.Value)
            .ToList();
    }

    private static bool IsManaged(byte[] image)
    {
        try
        {
            using var reader = new PEReader(new MemoryStream(image, writable: false));
            return reader.HasMetadata;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }
}
