namespace KubeMachinery.FileSystem;

/// <summary>A filesystem view confined to a directory of the underlying filesystem.</summary>
public sealed class ScopedFileSystem : IFileSystem
{
    private readonly IFileSystem _inner;
    private readonly string _root;

    public ScopedFileSystem(IFileSystem inner, string rootDirectory)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        _root = FileSystemPathGuard.TrimTrailingSeparatorsPreservingRoot(inner.GetFullPath(rootDirectory));
        // Use the same confined OS traversal rules for recursive enumeration.
        _inner = inner is OsFileSystem or ScopedFileSystem { _inner: OsFileSystem }
            ? new OsFileSystem(_root, confineToBasePath: true)
            : inner;
    }

    private string Resolve(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var normalized = path.Replace('\\', '/');
        if (!OperatingSystem.IsWindows() && normalized.Length >= 2 && normalized[1] == ':')
        {
            throw new InvalidOperationException($"Path '{path}' must be within the scoped root.");
        }

        var full = _inner.GetFullPath(Path.Combine(_root, normalized));
        if (_inner is not OsFileSystem)
        {
            FileSystemPathGuard.EnsureContainedInRoot(_root, full, path);
        }
        return full;
    }

    public bool FileExists(string path) => _inner.FileExists(Resolve(path));
    public bool DirectoryExists(string path) => _inner.DirectoryExists(Resolve(path));
    public string ReadAllText(string path) => _inner.ReadAllText(Resolve(path));
    public byte[] ReadAllBytes(string path) => _inner.ReadAllBytes(Resolve(path));
    public void WriteAllText(string path, string content) => _inner.WriteAllText(Resolve(path), content);
    public void WriteAllBytes(string path, byte[] bytes) => _inner.WriteAllBytes(Resolve(path), bytes);
    public void CreateDirectory(string path) => _inner.CreateDirectory(Resolve(path));
    public void DeleteFile(string path) => _inner.DeleteFile(Resolve(path));
    public void DeleteDirectory(string path, bool recursive = false) => _inner.DeleteDirectory(Resolve(path), recursive);

    public IEnumerable<string> EnumerateFiles(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly) =>
        Project(path, _inner.EnumerateFiles(Resolve(path), searchPattern, searchOption));

    public IEnumerable<string> EnumerateDirectories(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly) =>
        Project(path, _inner.EnumerateDirectories(Resolve(path), searchPattern, searchOption));

    private IEnumerable<string> Project(string path, IEnumerable<string> entries)
    {
        var absolute = Path.IsPathRooted(path.Replace('\\', '/'));
        foreach (var entry in entries)
        {
            var full = Resolve(entry);
            yield return absolute ? full : Path.GetRelativePath(_root, full).Replace('\\', '/');
        }
    }

    public string GetFullPath(string path) => Resolve(path);
    public string GetCurrentDirectory() => _root;
    public void SetExecutable(string path) => _inner.SetExecutable(Resolve(path));
    public bool IsExecutable(string path) => _inner.IsExecutable(Resolve(path));

    public string CreateTempDirectory(string prefix = "cubebuilder-")
    {
        var full = Resolve(FileSystemPathGuard.TempName(prefix));
        _inner.CreateDirectory(full);
        return full;
    }
}
