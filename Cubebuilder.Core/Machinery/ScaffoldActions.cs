namespace Cubebuilder.Core.Machinery;

/// <summary>
/// Determines what <see cref="ScaffoldEngine"/> does when a target file already exists.
/// </summary>
public enum IfExistsAction
{
    SkipFile = 0,
    OverwriteFile = 1,
    Error = 2
}

/// <summary>
/// Determines what <see cref="ScaffoldEngine"/> does when an inserter's target file does not exist.
/// </summary>
public enum IfNotExistsAction
{
    Error = 0,
    IgnoreFile = 1,
    CreateFile = 2
}

/// <summary>
/// Represents an in-memory scaffolded file awaiting persistence.
/// </summary>
public sealed class ScaffoldFile
{
    public string Path { get; set; } = string.Empty;

    public string Contents { get; set; } = string.Empty;

    public IfExistsAction IfExistsAction { get; set; } = IfExistsAction.SkipFile;

    public IfNotExistsAction IfNotExistsAction { get; set; } = IfNotExistsAction.Error;

    public ScaffoldFile()
    {
    }

    public ScaffoldFile(
        string path,
        string contents,
        IfExistsAction ifExistsAction = IfExistsAction.SkipFile,
        IfNotExistsAction ifNotExistsAction = IfNotExistsAction.Error)
    {
        Path = path ?? string.Empty;
        Contents = contents ?? string.Empty;
        IfExistsAction = ifExistsAction;
        IfNotExistsAction = ifNotExistsAction;
    }
}
