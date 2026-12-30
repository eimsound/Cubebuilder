using KubeMachinery.FileSystem;
using Xunit;

namespace KubeMachinery.Tests;

public sealed class FileSystemTests : IDisposable
{
    private readonly string _workspace = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(_workspace, true);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t")]
    public void AllPathOperationsRejectBlankPaths(string? input)
    {
        var path = input!;
        var os = new OsFileSystem(_workspace);
        var mem = new InMemoryFileSystem();
        IFileSystem[] systems = [os, mem, new ScopedFileSystem(os, "."), new ScopedFileSystem(mem, ".")];
        foreach (var fs in systems)
        {
            Assert.True(fs.DirectoryExists("."));
            Assert.ThrowsAny<ArgumentException>(() => fs.FileExists(path));
            Assert.ThrowsAny<ArgumentException>(() => fs.DirectoryExists(path));
            Assert.ThrowsAny<ArgumentException>(() => fs.ReadAllText(path));
            Assert.ThrowsAny<ArgumentException>(() => fs.ReadAllBytes(path));
            Assert.ThrowsAny<ArgumentException>(() => fs.WriteAllText(path, ""));
            Assert.ThrowsAny<ArgumentException>(() => fs.WriteAllBytes(path, []));
            Assert.ThrowsAny<ArgumentException>(() => fs.CreateDirectory(path));
            Assert.ThrowsAny<ArgumentException>(() => fs.DeleteDirectory(path));
            Assert.ThrowsAny<ArgumentException>(() => fs.DeleteFile(path));
            Assert.ThrowsAny<ArgumentException>(() => fs.EnumerateFiles(path));
            Assert.ThrowsAny<ArgumentException>(() => fs.EnumerateDirectories(path));
            Assert.ThrowsAny<ArgumentException>(() => fs.GetFullPath(path));
            Assert.ThrowsAny<ArgumentException>(() => fs.SetExecutable(path));
            Assert.ThrowsAny<ArgumentException>(() => fs.IsExecutable(path));
        }
    }

    [Fact]
    public void MemoryFilesAndDirectoriesAreMutuallyExclusive()
    {
        var fs = new InMemoryFileSystem();
        fs.WriteAllText("dir/item", "text");
        Assert.Throws<IOException>(() => fs.WriteAllText("dir", "text"));
        Assert.Throws<IOException>(() => fs.WriteAllBytes("dir/item/sub/file", []));
        Assert.Throws<IOException>(() => fs.CreateDirectory("dir/item"));
        Assert.Throws<IOException>(() => fs.CreateDirectory("dir/item/sub/dir"));
        Assert.False(fs.DirectoryExists("dir/item/sub"));
        Assert.Throws<FileNotFoundException>(() => fs.SetExecutable("missing"));
        Assert.Equal("text", fs.ReadAllText("dir/item"));
    }

    [Fact]
    public void ScopedPathsAreRelativeOrderedAndConfined()
    {
        IFileSystem[] systems = [new ScopedFileSystem(new InMemoryFileSystem(), "sub"),
            new ScopedFileSystem(new OsFileSystem(_workspace), "sub"),
            new OsFileSystem(Path.Combine(_workspace, "confined"), true)];
        foreach (var fs in systems)
        {
            fs.WriteAllText("z/z", "z");
            fs.WriteAllText("A/b", "b");
            fs.WriteAllBytes("A/a", [1, 2]);
            Assert.Equal(["A", "z"], fs.EnumerateDirectories("."));
            Assert.Equal(["A/a", "A/b", "z/z"], fs.EnumerateFiles(".", "*", SearchOption.AllDirectories)
                .Select(path => path.Replace('\\', '/')));
            Assert.Equal("b", fs.ReadAllText(fs.GetFullPath("A/b")));
            Assert.Throws<InvalidOperationException>(() => fs.FileExists("../outside"));
            Assert.Throws<InvalidOperationException>(() => fs.CreateDirectory(Path.GetFullPath("/outside")));
            Assert.Throws<ArgumentException>(() => fs.CreateTempDirectory("../"));
            var tmp = fs.CreateTempDirectory("test-");
            Assert.True(fs.DirectoryExists(tmp));
            Assert.Equal(fs.GetCurrentDirectory(), Path.GetDirectoryName(tmp));
            fs.DeleteDirectory(tmp);
            Assert.False(fs.DirectoryExists(tmp));
        }
    }

    [Fact]
    public void ConfinedOsViewsRejectFileDirectoryAndDanglingLinkEscapes()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Directory.CreateDirectory(Path.Combine(_workspace, "root")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(_workspace, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "private"), "private");
        Directory.CreateSymbolicLink(Path.Combine(root, "escape"), "../outside");
        File.CreateSymbolicLink(Path.Combine(root, "file"), Path.Combine(outside, "private"));
        File.CreateSymbolicLink(Path.Combine(root, "dangling"), Path.Combine(outside, "missing"));
        Directory.CreateSymbolicLink(Path.Combine(root, "chain"), "escape");
        Directory.CreateDirectory(Path.Combine(root, "local"));
        Directory.CreateSymbolicLink(Path.Combine(root, "safe"), "local");
        IFileSystem[] systems = [new OsFileSystem(root, true), new ScopedFileSystem(new OsFileSystem(_workspace), "root")];
        foreach (var fs in systems)
        {
            Assert.Throws<InvalidOperationException>(() => fs.ReadAllText("file"));
            Assert.Throws<InvalidOperationException>(() => fs.GetFullPath("escape/private"));
            Assert.Throws<InvalidOperationException>(() => fs.WriteAllText("chain/new", "bad"));
            Assert.Throws<InvalidOperationException>(() => fs.WriteAllBytes("dangling", [1]));
            Assert.Throws<InvalidOperationException>(() => fs.EnumerateFiles("escape"));
            Assert.Throws<ArgumentException>(() => fs.EnumerateFiles(".", "../outside/*"));
            fs.WriteAllText("safe/test", "ok");
            Assert.Equal("ok", fs.ReadAllText("local/test"));
            Assert.Equal(["local/test"], fs.EnumerateFiles(".", "*", SearchOption.AllDirectories));
        }
        Directory.Move(root, Path.Combine(_workspace, "moved"));
        Directory.CreateSymbolicLink(root, "outside");
        Assert.All(systems, fs => Assert.Throws<InvalidOperationException>(() => fs.ReadAllText("private")));
        Assert.Equal(["private"], Directory.EnumerateFiles(outside).Select(Path.GetFileName));
    }
}
