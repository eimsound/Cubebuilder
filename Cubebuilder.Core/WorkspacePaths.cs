using KubeMachinery.FileSystem;

namespace Cubebuilder.Core;

internal static class WorkspacePaths
{
    // Pin the OS root so every operation, including rollback, checks the physical boundary.
    public static IFileSystem Confine(IFileSystem fs) =>
        fs is OsFileSystem ? new ScopedFileSystem(fs, fs.GetCurrentDirectory()) : fs;

    public static void EnsureContained(IFileSystem fs, string path)
    {
        if (fs is InMemoryFileSystem)
        {
            return;
        }

        var fullPath = fs.GetFullPath(path);
        // ScopedFileSystem already checks OS links in GetFullPath. Other wrappers
        // can expose physical paths while enforcing only lexical containment.
        if (fs is not ScopedFileSystem && Path.IsPathFullyQualified(fs.GetCurrentDirectory()))
        {
            FileSystemPathGuard.EnsurePhysicalPathContainedInRoot(fs.GetCurrentDirectory(), fullPath, path);
        }
    }
}
