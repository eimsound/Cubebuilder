using System.Collections.Concurrent;
using System.Text;

namespace KubeMachinery.FileSystem;

/// <summary>
/// Virtual filesystem abstraction (C# equivalent of spf13/afero.Fs) supporting both OS disk and in-memory testing.
/// </summary>
public interface IFileSystem
{
    bool FileExists(string path);
    bool DirectoryExists(string path);
    string ReadAllText(string path);
    byte[] ReadAllBytes(string path);
    void WriteAllText(string path, string content);
    void WriteAllBytes(string path, byte[] bytes);
    void CreateDirectory(string path);
    void DeleteFile(string path);
    void DeleteDirectory(string path, bool recursive = false);
    IEnumerable<string> EnumerateFiles(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly);
    IEnumerable<string> EnumerateDirectories(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly);
    string GetFullPath(string path);
    string GetCurrentDirectory();
    void SetExecutable(string path);
    bool IsExecutable(string path);
    string CreateTempDirectory(string prefix = "cubebuilder-");
}

/// <summary>
/// Shared path safety and normalization utilities to prevent path traversal outside a workspace root.
/// </summary>
public static class FileSystemPathGuard
{
    /// <summary>
    /// Normalizes a workspace-relative path to forward-slash canonical form and rejects rooted paths or escaping '..' segments.
    /// </summary>
    public static string NormalizeRelativePath(string path, string paramName = "path")
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Path must be non-empty.", paramName);
        }

        var replaced = path.Trim().Replace('\\', '/');

        // Reject Unix rooted paths, UNC paths, and Windows drive-rooted paths (e.g. C:/foo or C:foo)
        if (replaced.StartsWith('/') ||
            (replaced.Length >= 2 && char.IsLetter(replaced[0]) && replaced[1] == ':'))
        {
            throw new InvalidOperationException($"Path '{path}' must be relative to the workspace root.");
        }

        var parts = replaced.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (stack.Count == 0)
                {
                    throw new InvalidOperationException($"Path '{path}' escapes the workspace root.");
                }

                stack.RemoveAt(stack.Count - 1);
            }
            else
            {
                stack.Add(part);
            }
        }

        if (stack.Count == 0)
        {
            throw new ArgumentException($"Path '{path}' must point to a file or subdirectory within the workspace.", paramName);
        }

        return string.Join('/', stack);
    }

    /// <summary>
    /// Validates that <paramref name="candidateFullPath"/> resides inside (or equals) <paramref name="rootFullPath"/>.
    /// </summary>
    public static void EnsureContainedInRoot(string rootFullPath, string candidateFullPath, string originalPath)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var normalizedRoot = TrimTrailingSeparatorsPreservingRoot(Path.GetFullPath(rootFullPath));
        var normalizedCandidate = TrimTrailingSeparatorsPreservingRoot(Path.GetFullPath(candidateFullPath));

        if (string.Equals(normalizedCandidate, normalizedRoot, comparison))
        {
            return;
        }

        var rootPrefix = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;

        if (!normalizedCandidate.StartsWith(rootPrefix, comparison))
        {
            throw new InvalidOperationException($"Path '{originalPath}' escapes workspace root '{normalizedRoot}'.");
        }
    }

    public static void EnsurePhysicalPathContainedInRoot(string rootFullPath, string candidateFullPath, string originalPath) =>
        EnsurePhysicalPathContainedInRoot(rootFullPath, candidateFullPath, originalPath, null);

    internal static void EnsurePhysicalPathContainedInRoot(string rootFullPath, string candidateFullPath, string originalPath,
        string? physicalRoot)
    {
        EnsureContainedInRoot(rootFullPath, candidateFullPath, originalPath);
        var root = ResolvePhysicalPath(rootFullPath);
        if (physicalRoot is not null) EnsureContainedInRoot(physicalRoot, root, originalPath);
        var relative = Path.GetRelativePath(rootFullPath, candidateFullPath);
        var current = root;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".") continue;
            current = ResolveComponent(Path.Combine(current, segment), 0);
            EnsureContainedInRoot(root, current, originalPath);
        }
    }

    internal static string ResolvePhysicalPath(string path) => ResolveComponents(Path.GetFullPath(path), 0);

    // A link target may itself contain a link in an intermediate directory or be dangling.
    private static string ResolveComponents(string fullPath, int depth)
    {
        var current = Path.GetPathRoot(fullPath)!;
        foreach (var segment in fullPath[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = ResolveComponent(Path.Combine(current, segment), depth);
        }
        return current;
    }

    private static string ResolveComponent(string path, int depth)
    {
        if (depth > 40) throw new IOException($"Too many symbolic links in '{path}'.");
        FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        if (info.LinkTarget is null) return path;
        var target = info.ResolveLinkTarget(returnFinalTarget: true)
            ?? throw new IOException($"Unable to resolve symbolic link '{path}'.");
        return ResolveComponents(target.FullName, depth + 1);
    }

    internal static string TempName(string prefix)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        if (prefix.AsSpan().ContainsAny('/', '\\', ':'))
        {
            throw new ArgumentException("Temporary directory prefix must be a filename prefix.", nameof(prefix));
        }
        return $"{prefix}{Guid.NewGuid():N}";
    }

    public static string TrimTrailingSeparatorsPreservingRoot(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath))
        {
            return fullPath;
        }

        var root = Path.GetPathRoot(fullPath) ?? string.Empty;
        if (fullPath.Length <= root.Length)
        {
            return fullPath;
        }

        return fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}

/// <summary>
/// Operating system filesystem implementation with optional base root directory.
/// </summary>
public sealed class OsFileSystem : IFileSystem
{
    private readonly string? _basePath;
    private readonly string? _physicalRoot;

    public OsFileSystem(string? basePath = null, bool confineToBasePath = false)
    {
        if (basePath is not null) ArgumentException.ThrowIfNullOrWhiteSpace(basePath);
        _basePath = basePath is null && !confineToBasePath ? null : Path.GetFullPath(basePath ?? ".");
        // Pin the original boundary even when the base directory is later replaced by a link.
        if (confineToBasePath) _physicalRoot = FileSystemPathGuard.ResolvePhysicalPath(_basePath!);
    }

    private string Resolve(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (_basePath is null)
        {
            return Path.GetFullPath(path);
        }

        string resolved;
        if (Path.IsPathRooted(path))
        {
            resolved = Path.GetFullPath(path);
        }
        else
        {
            resolved = Path.GetFullPath(Path.Combine(_basePath, path));
        }

        if (_physicalRoot is not null)
        {
            FileSystemPathGuard.EnsurePhysicalPathContainedInRoot(_basePath, resolved, path, _physicalRoot);
        }

        return resolved;
    }

    public bool FileExists(string path) => File.Exists(Resolve(path));

    public bool DirectoryExists(string path) => Directory.Exists(Resolve(path));

    public string ReadAllText(string path) => File.ReadAllText(Resolve(path), Encoding.UTF8);

    public byte[] ReadAllBytes(string path) => File.ReadAllBytes(Resolve(path));

    public void WriteAllText(string path, string content)
    {
        var full = Resolve(path);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(full, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    public void WriteAllBytes(string path, byte[] bytes)
    {
        var full = Resolve(path);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllBytes(full, bytes);
    }

    public void CreateDirectory(string path) => Directory.CreateDirectory(Resolve(path));

    public void DeleteFile(string path)
    {
        var full = Resolve(path);
        if (File.Exists(full))
        {
            File.Delete(full);
        }
    }

    public void DeleteDirectory(string path, bool recursive = false)
    {
        var full = Resolve(path);
        if (Directory.Exists(full))
        {
            Directory.Delete(full, recursive);
        }
    }

    public IEnumerable<string> EnumerateFiles(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly) =>
        Enumerate(path, searchPattern, searchOption, directories: false);

    public IEnumerable<string> EnumerateDirectories(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly) =>
        Enumerate(path, searchPattern, searchOption, directories: true);

    private IEnumerable<string> Enumerate(string path, string pattern, SearchOption search, bool directories)
    {
        var full = Resolve(path);
        if (_physicalRoot is not null && pattern.AsSpan().ContainsAny('/', '\\', ':'))
        {
            throw new ArgumentException("Search pattern must be a filename pattern.", nameof(pattern));
        }
        if (!Directory.Exists(full)) return [];

        // Never recurse through an unchecked directory link, including cycles.
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = search == SearchOption.AllDirectories,
            AttributesToSkip = _physicalRoot is not null ? FileAttributes.ReparsePoint : 0,
            IgnoreInaccessible = false,
            MatchType = MatchType.Win32
        };
        var paths = directories ? Directory.EnumerateDirectories(full, pattern, options)
                                : Directory.EnumerateFiles(full, pattern, options);
        return paths.Select(item => _basePath is null ? item : Path.GetRelativePath(_basePath, item))
            .Order(StringComparer.Ordinal);
    }

    public string GetFullPath(string path) => Resolve(path);

    public string GetCurrentDirectory() => _basePath ?? Directory.GetCurrentDirectory();

    public void SetExecutable(string path)
    {
        var full = Resolve(path);
        if (OperatingSystem.IsWindows()) return;
        var mode = File.GetUnixFileMode(full);
        File.SetUnixFileMode(full, mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
    }

    public bool IsExecutable(string path)
    {
        var full = Resolve(path);
        if (!File.Exists(full))
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            return full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                   || full.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                   || full.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
        }

        var mode = File.GetUnixFileMode(full);
        return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
    }

    public string CreateTempDirectory(string prefix = "cubebuilder-")
    {
        var name = FileSystemPathGuard.TempName(prefix);
        var dir = _physicalRoot is not null ? Resolve(name) : Path.Combine(Path.GetTempPath(), name);
        Directory.CreateDirectory(dir);
        return dir;
    }
}

/// <summary>
/// Thread-safe in-memory virtual filesystem for fast deterministic scaffolding and unit tests.
/// </summary>
public sealed class InMemoryFileSystem : IFileSystem
{
    private sealed record FileEntry(byte[] Bytes, bool Executable);

    private readonly ConcurrentDictionary<string, FileEntry> _files = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _directories = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly string _workingDirectory;

    public InMemoryFileSystem(string workingDirectory = "/workspace")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        _workingDirectory = NormalizePath(workingDirectory);
        EnsureParentDirectories(_workingDirectory);
        _directories[_workingDirectory] = 0;
        _directories["/"] = 0;
    }

    private string Normalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path == ".")
        {
            return _workingDirectory;
        }

        var replaced = path.Replace('\\', '/');
        var combined = replaced.StartsWith('/') ? replaced : $"{_workingDirectory.TrimEnd('/')}/{replaced}";
        return NormalizePath(combined);
    }

    private static string NormalizePath(string path)
    {
        var parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new Stack<string>();
        foreach (var part in parts)
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (stack.Count > 0) stack.Pop();
            }
            else
            {
                stack.Push(part);
            }
        }

        return "/" + string.Join('/', stack.Reverse());
    }

    private void EnsureParentDirectories(string normalizedFilePath)
    {
        for (var idx = normalizedFilePath.IndexOf('/', 1); idx > 0; idx = normalizedFilePath.IndexOf('/', idx + 1))
        {
            var dir = normalizedFilePath[..idx];
            if (_files.ContainsKey(dir)) throw new IOException($"'{dir}' is a file.");
            _directories[dir] = 0;
        }
    }

    public bool FileExists(string path) => _files.ContainsKey(Normalize(path));

    public bool DirectoryExists(string path) => _directories.ContainsKey(Normalize(path));

    public string ReadAllText(string path) => Encoding.UTF8.GetString(ReadAllBytes(path));

    public byte[] ReadAllBytes(string path)
    {
        var norm = Normalize(path);
        if (!_files.TryGetValue(norm, out var entry))
        {
            throw new FileNotFoundException($"File not found in memory filesystem: '{path}'", path);
        }

        return entry.Bytes.ToArray();
    }

    public void WriteAllText(string path, string content) =>
        WriteAllBytes(path, Encoding.UTF8.GetBytes(content));

    public void WriteAllBytes(string path, byte[] bytes)
    {
        lock (_gate)
        {
            var norm = Normalize(path);
            if (_directories.ContainsKey(norm)) throw new IOException($"'{path}' is a directory.");
            EnsureParentDirectories(norm);
            var exec = _files.TryGetValue(norm, out var existing) && existing.Executable;
            _files[norm] = new FileEntry(bytes.ToArray(), exec);
        }
    }

    public void CreateDirectory(string path)
    {
        lock (_gate)
        {
            var norm = Normalize(path);
            if (_files.ContainsKey(norm)) throw new IOException($"'{path}' is a file.");
            EnsureParentDirectories(norm);
            _directories[norm] = 0;
        }
    }

    public void DeleteFile(string path)
    {
        lock (_gate) _files.TryRemove(Normalize(path), out _);
    }

    public void DeleteDirectory(string path, bool recursive = false)
    {
        lock (_gate)
        {
            var norm = Normalize(path);
            if (!recursive)
            {
                var prefix = norm == "/" ? "/" : norm + "/";
                if (_files.Keys.Any(k => k.StartsWith(prefix, StringComparison.Ordinal)) ||
                    _directories.Keys.Any(k => k != norm && k.StartsWith(prefix, StringComparison.Ordinal)))
                {
                    throw new IOException($"Directory '{path}' is not empty.");
                }

                _directories.TryRemove(norm, out _);
                return;
            }

            var recPrefix = norm == "/" ? "/" : norm + "/";
            foreach (var k in _files.Keys.Where(k => k.StartsWith(recPrefix, StringComparison.Ordinal)).ToList())
            {
                _files.TryRemove(k, out _);
            }

            foreach (var k in _directories.Keys.Where(k => k == norm || k.StartsWith(recPrefix, StringComparison.Ordinal)).ToList())
            {
                _directories.TryRemove(k, out _);
            }
        }
    }

    public IEnumerable<string> EnumerateFiles(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly)
    {
        return EnumerateFilesCore(path, Normalize(path), searchPattern, searchOption);
    }

    private IEnumerable<string> EnumerateFilesCore(string path, string normDir, string searchPattern, SearchOption searchOption)
    {
        var prefix = normDir == "/" ? "/" : normDir + "/";
        var isRootRelative = !Path.IsPathRooted(path.Replace('\\', '/'));

        foreach (var file in _files.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!file.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var rest = file[prefix.Length..];
            if (searchOption == SearchOption.TopDirectoryOnly && rest.Contains('/'))
            {
                continue;
            }

            var fileName = Path.GetFileName(file);
            if (!MatchesPattern(fileName, searchPattern))
            {
                continue;
            }

            yield return isRootRelative && file.StartsWith(_workingDirectory + "/", StringComparison.Ordinal)
                ? file[(_workingDirectory.Length + 1)..]
                : file;
        }
    }

    public IEnumerable<string> EnumerateDirectories(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly)
    {
        return EnumerateDirectoriesCore(path, Normalize(path), searchPattern, searchOption);
    }

    private IEnumerable<string> EnumerateDirectoriesCore(string path, string normDir, string searchPattern, SearchOption searchOption)
    {
        var prefix = normDir == "/" ? "/" : normDir + "/";
        var isRootRelative = !Path.IsPathRooted(path.Replace('\\', '/'));

        foreach (var dir in _directories.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (dir == normDir || !dir.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var rest = dir[prefix.Length..];
            if (searchOption == SearchOption.TopDirectoryOnly && rest.Contains('/'))
            {
                continue;
            }

            var dirName = Path.GetFileName(dir);
            if (!MatchesPattern(dirName, searchPattern))
            {
                continue;
            }

            yield return isRootRelative && dir.StartsWith(_workingDirectory + "/", StringComparison.Ordinal)
                ? dir[(_workingDirectory.Length + 1)..]
                : dir;
        }
    }

    public string GetFullPath(string path) => Normalize(path);

    public string GetCurrentDirectory() => _workingDirectory;

    public void SetExecutable(string path)
    {
        lock (_gate)
        {
            var norm = Normalize(path);
            if (!_files.TryGetValue(norm, out var entry)) throw new FileNotFoundException("Cannot set executable bit.", path);
            _files[norm] = entry with { Executable = true };
        }
    }

    public bool IsExecutable(string path) =>
        _files.TryGetValue(Normalize(path), out var entry) && entry.Executable;

    public string CreateTempDirectory(string prefix = "cubebuilder-")
    {
        var dir = "/tmp/" + FileSystemPathGuard.TempName(prefix);
        CreateDirectory(dir);
        return dir;
    }

    private static bool MatchesPattern(string name, string pattern)
    {
        if (pattern is "*" or "*.*")
        {
            return true;
        }

        var regex = "^" + System.Text.RegularExpressions.Regex.Escape(pattern)
            .Replace("\\*", ".*")
            .Replace("\\?", ".") + "$";
        return System.Text.RegularExpressions.Regex.IsMatch(name, regex, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }
}
