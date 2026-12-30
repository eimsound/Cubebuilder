using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using KubeMachinery.FileSystem;

namespace ControllerTools.Loader;

/// <summary>
/// A <c>&lt;Using&gt;</c> item from an evaluated project.
/// </summary>
internal sealed record GlobalUsing(string Namespace, string? Alias = null, bool IsStatic = false)
{
    /// <summary>The usings that <c>Microsoft.NET.Sdk</c> adds for <c>ImplicitUsings</c>.</summary>
    public static IReadOnlyList<GlobalUsing> SdkDefaults { get; } =
    [
        new("System"), new("System.Collections.Generic"), new("System.IO"), new("System.Linq"),
        new("System.Net.Http"), new("System.Threading"), new("System.Threading.Tasks")
    ];

    /// <summary>Additional implicit global usings added by <c>Microsoft.NET.Sdk.Web</c>.</summary>
    public static IReadOnlyList<GlobalUsing> WebSdkDefaults { get; } =
    [
        new("System.Net.Http.Json"),
        new("Microsoft.AspNetCore.Builder"),
        new("Microsoft.AspNetCore.Hosting"),
        new("Microsoft.AspNetCore.Http"),
        new("Microsoft.AspNetCore.Routing"),
        new("Microsoft.Extensions.Configuration"),
        new("Microsoft.Extensions.DependencyInjection"),
        new("Microsoft.Extensions.Hosting"),
        new("Microsoft.Extensions.Logging")
    ];

    public override string ToString() =>
        Alias is not null ? $"global using {Alias} = global::{Namespace};"
        : IsStatic ? $"global using static global::{Namespace};"
        : $"global using global::{Namespace};";
}

/// <summary>
/// A lightweight static evaluation of a <c>.csproj</c> and its <c>Directory.Build.props</c>, covering the parts that affect
/// which sources a project compiles and how their symbols resolve. It never runs targets or property functions.
/// </summary>
internal sealed partial class MsBuildProject
{
    private const string DirectoryBuildProps = "Directory.Build.props";

    private readonly IFileSystem _fileSystem;
    private readonly Dictionary<string, string> _properties = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(XElement Item, string FileDirectory)> _items = [];
    private readonly HashSet<string> _imported = new(StringComparer.Ordinal);
    private readonly List<(bool Include, Regex Pattern)> _compileOperations = [];
    private readonly List<Regex> _defaultExcludes = [];
    private readonly bool _hasPinnedInnerTargetFramework;
    private bool _hasExplicitSingleTargetFramework;

    public string FilePath { get; }
    public string Directory { get; }
    public string AssemblyName => Property("AssemblyName") ?? Path.GetFileNameWithoutExtension(FilePath);
    public string? TargetFramework =>
        _hasExplicitSingleTargetFramework
            ? Property("TargetFramework")
            : SelectBestTargetFramework(Property("TargetFrameworks")) ?? Property("TargetFramework");

    public List<GlobalUsing> GlobalUsings { get; } = [];
    public List<string> PackageReferences { get; } = [];
    public List<string> ProjectReferences { get; } = [];
    public List<string> FrameworkReferences { get; } = [];
    public List<string> InternalsVisibleTo { get; } = [];

    /// <summary>Source files linked from outside the project directory via <c>&lt;Compile Include="../..." /&gt;</c>.</summary>
    public List<string> LinkedSources { get; } = [];

    private bool _usesWebSdk;

    private MsBuildProject(IFileSystem fileSystem, string filePath, string? pinnedInnerTargetFramework = null, bool explicitSingleTfm = false)
    {
        _fileSystem = fileSystem;
        FilePath = filePath;
        Directory = CSharpSourceLoader.NormalizeDirectory(filePath);
        _properties["MSBuildProjectDirectory"] = Directory;
        _properties["MSBuildProjectName"] = Path.GetFileNameWithoutExtension(filePath);
        _properties["MSBuildProjectFullPath"] = filePath;
        _properties["Configuration"] = "Debug";
        _properties["Platform"] = "AnyCPU";
        if (!string.IsNullOrWhiteSpace(pinnedInnerTargetFramework))
        {
            _properties["TargetFramework"] = pinnedInnerTargetFramework;
            _hasPinnedInnerTargetFramework = true;
            _hasExplicitSingleTargetFramework = true;
        }
        else
        {
            _hasExplicitSingleTargetFramework = explicitSingleTfm;
        }
    }

    public static MsBuildProject Load(IFileSystem fileSystem, string filePath)
    {
        // Outer pass: evaluate properties/imports to determine the effective TargetFramework (including expanded variables such as
        // <TargetFrameworks>$(SupportedFrameworks)</TargetFrameworks>), then run the inner pass with $(TargetFramework) pinned as
        // an immutable global property before Directory.Build.props, mirroring MSBuild's outer-to-inner multi-target dispatch.
        var probe = EvaluateCore(fileSystem, filePath, seededTargetFramework: null, explicitSingleTfm: false);
        return probe.TargetFramework is { } selectedTfm
            ? EvaluateCore(fileSystem, filePath, selectedTfm, probe._hasExplicitSingleTargetFramework)
            : probe;
    }

    private static MsBuildProject EvaluateCore(
        IFileSystem fileSystem,
        string filePath,
        string? seededTargetFramework,
        bool explicitSingleTfm)
    {
        var project = new MsBuildProject(fileSystem, filePath, seededTargetFramework, explicitSingleTfm);

        // MSBuild evaluates all properties and imports first, and items afterwards.
        if (project.FindFileAbove(DirectoryBuildProps, project.Directory) is { } props)
        {
            project.EvaluateFile(props);
        }

        project.EvaluateFile(filePath);
        project.EvaluateItems();
        return project;
    }

    public string? Property(string name) =>
        _properties.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    /// <summary>The directory holding <c>project.assets.json</c>.</summary>
    public string IntermediateDirectory =>
        ResolvePath(Property("MSBuildProjectExtensionsPath") ?? Property("BaseIntermediateOutputPath") ?? "obj");

    /// <summary>User-defined constants plus the ones the .NET SDK derives from the target framework.</summary>
    public IReadOnlyList<string> PreprocessorSymbols
    {
        get
        {
            var symbols = new SortedSet<string>(StringComparer.Ordinal) { "TRACE", "DEBUG" };
            var match = TargetFrameworkRegex().Match(TargetFramework ?? string.Empty);
            if (match.Success && int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) is >= 5 and var major)
            {
                symbols.UnionWith(["NET", "NETCOREAPP", $"NET{major}_{match.Groups[2].Value}"]);
                for (var version = 5; version <= major; version++)
                {
                    symbols.Add($"NET{version}_0_OR_GREATER");
                }
            }

            symbols.UnionWith((Property("DefineConstants") ?? string.Empty)
                .Split([';', ',', ' '], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
            return [.. symbols];
        }
    }

    /// <summary>
    /// Applies <c>DefaultItemExcludes</c>, <c>EnableDefaultCompileItems</c>, and <c>Compile</c> items to a source file.
    /// Exclusions that cover the whole <paramref name="scanRoot"/> are ignored, because the user asked for that directory explicitly.
    /// </summary>
    public bool IsCompileItem(string filePath, string scanRoot)
    {
        var probe = scanRoot.TrimEnd('/') + "/_.cs";
        bool Excludes(Regex pattern) => pattern.IsMatch(filePath) && !pattern.IsMatch(probe);

        var included = !IsFalse(Property("EnableDefaultCompileItems")) && !IsFalse(Property("EnableDefaultItems")) &&
                       !_defaultExcludes.Any(Excludes);
        foreach (var (include, pattern) in _compileOperations)
        {
            if (include ? pattern.IsMatch(filePath) : Excludes(pattern))
            {
                included = include;
            }
        }

        return included;
    }

    public string ResolvePath(string path) =>
        path.StartsWith('/') || Path.IsPathRooted(path) ? Collapse(path) : Collapse($"{Directory}/{path}");

    private void EvaluateFile(string filePath)
    {
        if (!_imported.Add(filePath))
        {
            return;
        }

        XElement root;
        try
        {
            root = XDocument.Parse(_fileSystem.ReadAllText(filePath)).Root!;
        }
        catch (XmlException ex)
        {
            throw new InvalidOperationException($"{filePath}: invalid MSBuild project file: {ex.Message}", ex);
        }

        var fileDirectory = CSharpSourceLoader.NormalizeDirectory(filePath);
        InspectSdkAttribute((string?)root.Attribute("Sdk"));
        foreach (var element in root.Elements())
        {
            _properties["MSBuildThisFileDirectory"] = fileDirectory.TrimEnd('/') + "/";
            if (!EvaluateCondition(element))
            {
                continue;
            }

            switch (element.Name.LocalName)
            {
                case "Sdk":
                    InspectSdkAttribute((string?)element.Attribute("Name"));
                    break;
                case "PropertyGroup":
                    foreach (var property in element.Elements().Where(EvaluateCondition))
                    {
                        var propName = property.Name.LocalName;
                        var expandedValue = Expand(property.Value.Trim());
                        if (_hasPinnedInnerTargetFramework && propName.Equals("TargetFramework", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        _properties[propName] = expandedValue;
                        if (_hasPinnedInnerTargetFramework)
                        {
                            continue;
                        }

                        if (propName.Equals("TargetFramework", StringComparison.OrdinalIgnoreCase))
                        {
                            _hasExplicitSingleTargetFramework = !string.IsNullOrWhiteSpace(expandedValue);
                        }
                        else if (propName.Equals("TargetFrameworks", StringComparison.OrdinalIgnoreCase) &&
                                 !_hasExplicitSingleTargetFramework &&
                                 SelectBestTargetFramework(expandedValue) is { } selectedTfm)
                        {
                            _properties["TargetFramework"] = selectedTfm;
                        }
                    }
                    break;
                case "ItemGroup":
                    _items.AddRange(element.Elements().Select(item => (item, fileDirectory)));
                    break;
                case "Import":
                    if (ResolveImport((string?)element.Attribute("Project") ?? string.Empty, fileDirectory) is { } import)
                    {
                        EvaluateFile(import);
                    }
                    break;
            }
        }
    }

    // Supports plain paths and the documented idiom for chaining Directory.Build.props files.
    private string? ResolveImport(string project, string fileDirectory)
    {
        if (project.Contains("GetPathOfFileAbove", StringComparison.Ordinal))
        {
            return project.Contains(DirectoryBuildProps, StringComparison.OrdinalIgnoreCase) && fileDirectory != "/"
                ? FindFileAbove(DirectoryBuildProps, CSharpSourceLoader.NormalizeDirectory(fileDirectory))
                : null;
        }

        var expanded = Expand(project).Replace('\\', '/');
        if (expanded.Length == 0 || expanded.Contains("$(", StringComparison.Ordinal) || expanded.Contains('*'))
        {
            return null;
        }

        var path = Path.IsPathRooted(expanded) ? Collapse(expanded) : Collapse($"{fileDirectory}/{expanded}");
        return ProjectFiles.Exists(_fileSystem, path) ? path : null;
    }

    private string? FindFileAbove(string fileName, string directory)
    {
        foreach (var candidate in ProjectFiles.SelfAndParents(directory))
        {
            var path = $"{candidate.TrimEnd('/')}/{fileName}";
            if (ProjectFiles.Exists(_fileSystem, path))
            {
                return path;
            }
        }

        return null;
    }

    private void InspectSdkAttribute(string? sdkValue)
    {
        if (string.IsNullOrWhiteSpace(sdkValue))
        {
            return;
        }

        foreach (var sdk in SplitList(sdkValue))
        {
            var name = sdk.Split('/')[0].Trim();
            if (name.Equals("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase))
            {
                _usesWebSdk = true;
                if (!FrameworkReferences.Contains("Microsoft.AspNetCore.App", StringComparer.OrdinalIgnoreCase))
                {
                    FrameworkReferences.Add("Microsoft.AspNetCore.App");
                }
            }
        }
    }

    private void EvaluateItems()
    {
        if (Property("ImplicitUsings")?.ToLowerInvariant() is "enable" or "true")
        {
            GlobalUsings.AddRange(GlobalUsing.SdkDefaults);
            if (_usesWebSdk)
            {
                GlobalUsings.AddRange(GlobalUsing.WebSdkDefaults);
            }
        }

        _defaultExcludes.AddRange(SplitList(Property("DefaultItemExcludes") ?? string.Empty).Select(ToRegex));

        foreach (var (item, fileDirectory) in _items)
        {
            _properties["MSBuildThisFileDirectory"] = fileDirectory.TrimEnd('/') + "/";
            if (!EvaluateCondition(item))
            {
                continue;
            }

            var includes = SplitList(Attribute(item, "Include"));
            var removes = SplitList(Attribute(item, "Remove"));
            switch (item.Name.LocalName)
            {
                case "Using":
                    GlobalUsings.RemoveAll(u => removes.Contains(u.Namespace, StringComparer.Ordinal));
                    var alias = Metadata(item, "Alias");
                    var isStatic = string.Equals(Metadata(item, "Static"), "true", StringComparison.OrdinalIgnoreCase);
                    GlobalUsings.AddRange(includes.Select(ns => new GlobalUsing(ns, alias, isStatic)));
                    break;
                case "Compile":
                    _compileOperations.AddRange(removes.Select(p => (false, ToRegex(p))));
                    _compileOperations.AddRange(includes.Select(p => (true, ToRegex(p))));
                    foreach (var include in includes)
                    {
                        AddLinkedSources(include);
                    }
                    break;
                case "PackageReference":
                    PackageReferences.RemoveAll(p => removes.Contains(p, StringComparer.OrdinalIgnoreCase));
                    PackageReferences.AddRange(includes);
                    break;
                case "FrameworkReference":
                    FrameworkReferences.RemoveAll(f => removes.Contains(f, StringComparer.OrdinalIgnoreCase));
                    FrameworkReferences.AddRange(includes);
                    break;
                case "InternalsVisibleTo":
                    InternalsVisibleTo.RemoveAll(v => removes.Contains(v, StringComparer.OrdinalIgnoreCase));
                    InternalsVisibleTo.AddRange(includes);
                    break;
                case "ProjectReference" when !IsFalse(Metadata(item, "ReferenceOutputAssembly")) &&
                                             !string.Equals(Metadata(item, "OutputItemType"), "Analyzer", StringComparison.OrdinalIgnoreCase):
                    ProjectReferences.AddRange(includes.Select(ResolvePath));
                    break;
            }
        }
    }

    private void AddLinkedSources(string include)
    {
        var path = ResolvePath(include);
        if (path.StartsWith(Directory.TrimEnd('/') + "/", StringComparison.Ordinal))
        {
            return;
        }

        var wildcard = path.IndexOfAny(['*', '?']);
        if (wildcard < 0)
        {
            if (ProjectFiles.Exists(_fileSystem, path))
            {
                LinkedSources.Add(path);
            }

            return;
        }

        var pattern = ToRegex(include);
        LinkedSources.AddRange(ProjectFiles
            .Enumerate(_fileSystem, CSharpSourceLoader.NormalizeDirectory(path[..wildcard]), "*.cs", SearchOption.AllDirectories)
            .Where(file => pattern.IsMatch(file)));
    }

    private string Attribute(XElement element, string name) => Expand(((string?)element.Attribute(name))?.Trim() ?? string.Empty);

    // Item metadata may be written as an attribute or as a child element.
    private string? Metadata(XElement item, string name)
    {
        var value = Attribute(item, name);
        if (value.Length == 0)
        {
            value = Expand(item.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim() ?? string.Empty);
        }

        return value.Length == 0 ? null : value;
    }

    /// <summary>
    /// Evaluates comparisons and <c>Exists</c> joined by <c>and</c> / <c>or</c>. Anything else counts as true,
    /// so that an unsupported condition never hides a reference.
    /// </summary>
    private bool EvaluateCondition(XElement element)
    {
        var condition = Expand(((string?)element.Attribute("Condition")) ?? string.Empty).Trim();
        return condition.Length == 0 ||
               OrRegex().Split(condition).Any(or => AndRegex().Split(or).All(EvaluateTerm));
    }

    private bool EvaluateTerm(string term)
    {
        var comparison = ComparisonRegex().Match(term);
        if (comparison.Success)
        {
            var equal = string.Equals(comparison.Groups[1].Value, comparison.Groups[3].Value, StringComparison.OrdinalIgnoreCase);
            return equal == (comparison.Groups[2].Value == "==");
        }

        var exists = ExistsRegex().Match(term);
        if (exists.Success)
        {
            var path = ResolvePath(exists.Groups[2].Value.Replace('\\', '/'));
            var found = ProjectFiles.Exists(_fileSystem, path) || ProjectFiles.DirectoryExists(_fileSystem, path);
            return found == (exists.Groups[1].Length == 0);
        }

        return true;
    }

    private string Expand(string value) =>
        PropertyRegex().Replace(value, m => _properties.GetValueOrDefault(m.Groups[1].Value, string.Empty));

    private static List<string> SplitList(string value) =>
        value.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(v => v.Replace('\\', '/'))
            .ToList();

    private static bool IsFalse(string? value) => string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);

    private Regex ToRegex(string glob)
    {
        var path = ResolvePath(glob);
        var sb = new StringBuilder("\\A");
        for (var i = 0; i < path.Length; i++)
        {
            if (path.AsSpan(i).StartsWith("**/"))
            {
                sb.Append("(?:.*/)?");
                i += 2;
            }
            else if (path.AsSpan(i).StartsWith("**"))
            {
                sb.Append(".*");
                i++;
            }
            else
            {
                sb.Append(path[i] switch
                {
                    '*' => "[^/]*",
                    '?' => "[^/]",
                    var c => Regex.Escape(c.ToString())
                });
            }
        }

        return new Regex(sb.Append("\\z").ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static string Collapse(string path)
    {
        var normalized = path.Replace('\\', '/');
        var segments = new List<string>();
        foreach (var segment in normalized.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".." && segments.Count > 0)
            {
                segments.RemoveAt(segments.Count - 1);
            }
            else if (segment is not ("." or ".."))
            {
                segments.Add(segment);
            }
        }

        return (normalized.StartsWith('/') ? "/" : string.Empty) + string.Join('/', segments);
    }

    public static string? SelectBestTargetFramework(string? rawFrameworks) =>
        rawFrameworks is null
            ? null
            : SelectBestTargetFramework(
                rawFrameworks.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

    public static string? SelectBestTargetFramework(IEnumerable<string> candidates)
    {
        var list = candidates.Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
        if (list.Count == 0)
        {
            return null;
        }

        var runtimeMajor = Environment.Version.Major;
        var runtimeMinor = Environment.Version.Minor;

        return list
            .OrderByDescending(Rank)
            .First();

        (int Tier, int Major, int Minor, int Portable) Rank(string tfm)
        {
            var match = TargetFrameworkRegex().Match(tfm);
            if (match.Success &&
                int.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out var major) &&
                int.TryParse(match.Groups[2].Value, CultureInfo.InvariantCulture, out var minor) &&
                major >= 5)
            {
                var portable = match.Length == tfm.Length ? 1 : 0;
                if (portable == 1 && major == runtimeMajor && minor == runtimeMinor)
                {
                    return (4, major, minor, portable);
                }

                return (major <= runtimeMajor ? 3 : 2, major, minor, portable);
            }

            if (tfm.StartsWith("netstandard2.", StringComparison.OrdinalIgnoreCase))
            {
                var minorStd = tfm.EndsWith(".1", StringComparison.Ordinal) ? 1 : 0;
                return (1, 2, minorStd, 1);
            }

            return (0, 0, 0, 0);
        }
    }

    [GeneratedRegex(@"\$\(([A-Za-z_][\w.-]*)\)")]
    private static partial Regex PropertyRegex();

    [GeneratedRegex(@"\Anet(\d+)\.(\d+)")]
    private static partial Regex TargetFrameworkRegex();

    [GeneratedRegex(@"\A\s*'([^']*)'\s*(==|!=)\s*'([^']*)'\s*\z")]
    private static partial Regex ComparisonRegex();

    [GeneratedRegex(@"\A\s*(!?)\s*Exists\(\s*'([^']*)'\s*\)\s*\z", RegexOptions.IgnoreCase)]
    private static partial Regex ExistsRegex();

    [GeneratedRegex(@"\s+or\s+", RegexOptions.IgnoreCase)]
    private static partial Regex OrRegex();

    [GeneratedRegex(@"\s+and\s+", RegexOptions.IgnoreCase)]
    private static partial Regex AndRegex();
}

/// <summary>
/// Probes project files that may lie above the workspace root. A confined <see cref="IFileSystem"/> rejects such paths,
/// which simply means that no project file is available there.
/// </summary>
internal static class ProjectFiles
{
    public static bool Exists(IFileSystem fileSystem, string path) => Probe(() => fileSystem.FileExists(path), false);

    public static bool DirectoryExists(IFileSystem fileSystem, string path) => Probe(() => fileSystem.DirectoryExists(path), false);

    public static IReadOnlyList<string> Enumerate(IFileSystem fileSystem, string directory, string pattern, SearchOption option) =>
        Probe(() => fileSystem.DirectoryExists(directory)
            ? fileSystem.EnumerateFiles(directory, pattern, option).Select(f => fileSystem.GetFullPath(f).Replace('\\', '/')).ToList()
            : (IReadOnlyList<string>)[], []);

    public static IEnumerable<string> SelfAndParents(string directory)
    {
        var current = directory;
        while (true)
        {
            yield return current;
            var parent = CSharpSourceLoader.NormalizeDirectory(current);
            if (parent == current || parent is "." || current == "/")
            {
                yield break;
            }

            current = parent;
        }
    }

    private static T Probe<T>(Func<T> probe, T unavailable)
    {
        try
        {
            return probe();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return unavailable;
        }
    }
}
