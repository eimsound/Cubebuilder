using KubeMachinery.FileSystem;

namespace ControllerTools.GenAll;

/// <summary>
/// Controls where generated artifacts (YAML manifests or generated C# code) are written.
/// Mirrors <c>sigs.k8s.io/controller-tools/pkg/genall.OutputRule</c>.
/// </summary>
public interface IOutputRule
{
    /// <summary>
    /// Writes a single generated artifact.
    /// When <paramref name="sourceDirectory"/> is <see langword="null"/>, the artifact is configuration (CRD/RBAC/Webhook).
    /// When non-null, the artifact is generated source code associated with that directory (DeepCopy).
    /// Returns the written destination path, or <see langword="null"/> when written to stdout/discarded.
    /// </summary>
    string? WriteArtifact(
        IFileSystem fileSystem,
        TextWriter stdout,
        string? sourceDirectory,
        string fileName,
        string content);
}

/// <summary>
/// Writes all artifacts into a single target directory regardless of whether they are config or code.
/// </summary>
public sealed class OutputToDirectory : IOutputRule
{
    public string Directory { get; }

    public OutputToDirectory(string directory)
    {
        Directory = string.IsNullOrWhiteSpace(directory) ? "." : directory;
    }

    public string? WriteArtifact(
        IFileSystem fileSystem,
        TextWriter stdout,
        string? sourceDirectory,
        string fileName,
        string content)
    {
        var targetDir = sourceDirectory is null
            ? Directory
            : ResolveCodeTargetDirectory(fileSystem, Directory, sourceDirectory);
        var path = CombinePath(targetDir, fileName);
        fileSystem.WriteAllText(path, content);
        return path;
    }

    internal static string ResolveCodeTargetDirectory(
        IFileSystem fileSystem,
        string baseOutputDir,
        string sourceDirectory)
    {
        var rel = GetSafeRelativeSubdirectory(fileSystem, sourceDirectory);
        if (string.IsNullOrEmpty(rel) || rel == ".")
        {
            return baseOutputDir;
        }

        return CombinePath(baseOutputDir, rel);
    }

    private static string GetSafeRelativeSubdirectory(IFileSystem fileSystem, string sourceDirectory)
    {
        var normSource = sourceDirectory.Replace('\\', '/').TrimEnd('/');
        if (string.IsNullOrEmpty(normSource) || normSource == ".")
        {
            return string.Empty;
        }

        if (!normSource.StartsWith('/') && !(normSource.Length >= 2 && normSource[1] == ':'))
        {
            var cleaned = normSource;
            while (cleaned.StartsWith("./", StringComparison.Ordinal))
            {
                cleaned = cleaned[2..];
            }
            return cleaned == "." ? string.Empty : cleaned;
        }

        var cwd = fileSystem.GetCurrentDirectory().Replace('\\', '/').TrimEnd('/');
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(normSource, cwd, comparison))
        {
            return string.Empty;
        }

        var cwdPrefix = cwd + "/";
        if (normSource.StartsWith(cwdPrefix, comparison))
        {
            return normSource[cwdPrefix.Length..];
        }

        // Source directory outside cwd: strip root/drive so it stays contained inside baseOutputDir
        var trimmed = normSource.TrimStart('/');
        if (trimmed.Length >= 2 && trimmed[1] == ':')
        {
            trimmed = trimmed[2..].TrimStart('/');
        }
        return trimmed;
    }

    internal static string CombinePath(string dir, string fileName)
    {
        var cleanDir = dir.Replace('\\', '/').TrimEnd('/');
        if (string.IsNullOrEmpty(cleanDir) || cleanDir == ".")
        {
            return fileName;
        }

        return $"{cleanDir}/{fileName}";
    }
}

/// <summary>
/// Writes all artifacts to standard output.
/// </summary>
public sealed class OutputToStdout : IOutputRule
{
    public static OutputToStdout Instance { get; } = new();

    public string? WriteArtifact(
        IFileSystem fileSystem,
        TextWriter stdout,
        string? sourceDirectory,
        string fileName,
        string content)
    {
        stdout.Write(content);
        if (!content.EndsWith('\n'))
        {
            stdout.WriteLine();
        }
        return null;
    }
}

/// <summary>
/// Routes configuration artifacts (CRD/RBAC/Webhook) to <see cref="ConfigDirectory"/>
/// and code artifacts (DeepCopy) to <see cref="CodeDirectory"/> (or their source directory if unset).
/// </summary>
public sealed class OutputToArtifactConfig : IOutputRule
{
    public string ConfigDirectory { get; }
    public string? CodeDirectory { get; }

    public OutputToArtifactConfig(string configDirectory, string? codeDirectory = null)
    {
        ConfigDirectory = string.IsNullOrWhiteSpace(configDirectory) ? "config" : configDirectory;
        CodeDirectory = string.IsNullOrWhiteSpace(codeDirectory) ? null : codeDirectory;
    }

    public string? WriteArtifact(
        IFileSystem fileSystem,
        TextWriter stdout,
        string? sourceDirectory,
        string fileName,
        string content)
    {
        string targetDir;
        if (sourceDirectory is null)
        {
            targetDir = ConfigDirectory;
        }
        else if (CodeDirectory is not null)
        {
            targetDir = OutputToDirectory.ResolveCodeTargetDirectory(fileSystem, CodeDirectory, sourceDirectory);
        }
        else
        {
            targetDir = sourceDirectory;
        }

        var path = OutputToDirectory.CombinePath(targetDir, fileName);
        fileSystem.WriteAllText(path, content);
        return path;
    }
}

/// <summary>
/// Discards all generated output (dry-run / validation mode).
/// </summary>
public sealed class OutputToNone : IOutputRule
{
    public static OutputToNone Instance { get; } = new();

    public string? WriteArtifact(
        IFileSystem fileSystem,
        TextWriter stdout,
        string? sourceDirectory,
        string fileName,
        string content) => null;
}

/// <summary>
/// Maps generator names (<c>"crd"</c>, <c>"rbac"</c>, <c>"webhook"</c>, <c>"object"</c>) to output rules.
/// When no global <see cref="Default"/> rule is explicitly configured, defaults to <see cref="DirectoryPerGenerator"/>
/// (<c>config/crd</c>, <c>config/rbac</c>, <c>config/webhook</c>, and in-place source directories for <c>object</c>),
/// matching upstream <c>sigs.k8s.io/controller-tools/pkg/genall/options.go:149</c>.
/// </summary>
public sealed class OutputRuleSet
{
    private const string DefaultBaseDirectory = "config";
    private IOutputRule? _explicitDefault;

    public IOutputRule Default
    {
        get => _explicitDefault ?? new OutputToArtifactConfig(DefaultBaseDirectory);
        set => _explicitDefault = value ?? throw new ArgumentNullException(nameof(value));
    }

    public bool HasExplicitDefault => _explicitDefault is not null;

    public Dictionary<string, IOutputRule> ByGenerator { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static OutputRuleSet DirectoryPerGenerator(string baseDirectory = DefaultBaseDirectory)
    {
        var cleanBase = string.IsNullOrWhiteSpace(baseDirectory)
            ? DefaultBaseDirectory
            : baseDirectory.Replace('\\', '/').TrimEnd('/');
        var rules = new OutputRuleSet();
        foreach (var generator in (string[])["crd", "rbac", "webhook", "object", "applyconfiguration", "schemapatch"])
        {
            rules.ByGenerator[generator] = new OutputToArtifactConfig($"{cleanBase}/{generator}");
        }

        return rules;
    }

    public IOutputRule ForGenerator(string generatorName)
    {
        if (ByGenerator.TryGetValue(generatorName, out var rule))
        {
            return rule;
        }

        if (_explicitDefault is not null)
        {
            return _explicitDefault;
        }

        return new OutputToArtifactConfig($"{DefaultBaseDirectory}/{generatorName.ToLowerInvariant()}");
    }
}
