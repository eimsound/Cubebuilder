using KubeMachinery.FileSystem;

namespace Cubebuilder.Cli;

/// <summary>Snapshot of scaffold-managed workspace files, executable bits and empty directories, excluding Git and build output directories.</summary>
internal sealed class WorkspaceSnapshot
{
    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        "bin",
        "obj",
        ".vs",
        "TestResults",
        "node_modules"
    };

    private readonly Dictionary<string, (byte[] Bytes, bool Executable)> _files = new(StringComparer.Ordinal);
    private readonly HashSet<string> _directories = new(StringComparer.Ordinal);

    public WorkspaceSnapshot(ScopedFileSystem workspace) => Capture(workspace, ".");

    private static bool IsExcludedDirectory(string path) =>
        ExcludedDirectories.Contains(Path.GetFileName(path.TrimEnd('/', '\\')));

    private void Capture(IFileSystem fs, string directory)
    {
        foreach (var path in fs.EnumerateFiles(directory))
        {
            if (Path.GetFileName(path) != ".git") _files.Add(path, (fs.ReadAllBytes(path), fs.IsExecutable(path)));
        }
        foreach (var child in fs.EnumerateDirectories(directory))
        {
            if (IsExcludedDirectory(child)) continue;
            _directories.Add(child);
            Capture(fs, child);
        }
    }

    public void Restore(ScopedFileSystem workspace)
    {
        RemoveExtraEntries(workspace, ".");
        foreach (var directory in _directories) workspace.CreateDirectory(directory);
        foreach (var (path, file) in _files)
        {
            if (workspace.FileExists(path))
            {
                if (workspace.IsExecutable(path) == file.Executable &&
                    workspace.ReadAllBytes(path).AsSpan().SequenceEqual(file.Bytes)) continue;
                if (!file.Executable && workspace.IsExecutable(path)) workspace.DeleteFile(path);
            }
            workspace.WriteAllBytes(path, file.Bytes);
            if (file.Executable) workspace.SetExecutable(path);
        }
    }

    private void RemoveExtraEntries(IFileSystem fs, string directory)
    {
        foreach (var path in fs.EnumerateFiles(directory).ToArray())
        {
            if (Path.GetFileName(path) != ".git" && !_files.ContainsKey(path)) fs.DeleteFile(path);
        }
        foreach (var child in fs.EnumerateDirectories(directory).ToArray())
        {
            if (IsExcludedDirectory(child)) continue;
            if (_directories.Contains(child)) RemoveExtraEntries(fs, child);
            else fs.DeleteDirectory(child, recursive: true);
        }
    }

    public static void RunTransaction(ScopedFileSystem workspace, Action action)
    {
        var before = new WorkspaceSnapshot(workspace);
        try
        {
            action();
        }
        catch (Exception failure)
        {
            try { before.Restore(workspace); }
            catch (Exception rollback) { throw new AggregateException(failure, rollback); }
            throw;
        }
    }
}
