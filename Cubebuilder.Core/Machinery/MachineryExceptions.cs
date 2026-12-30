namespace Cubebuilder.Core.Machinery;

public sealed class ScaffoldValidationException(string message, Exception? inner = null)
    : InvalidOperationException(message, inner);

public sealed class SetTemplateDefaultsException(string message, Exception? inner = null)
    : InvalidOperationException(message, inner);

public sealed class ModelAlreadyExistsException(string path)
    : InvalidOperationException($"Failed to create '{path}': model already exists.")
{
    public string Path { get; } = path;
}

public sealed class FileAlreadyExistsException(string path)
    : IOException($"Failed to create '{path}': file already exists.")
{
    public string Path { get; } = path;
}

public sealed class UnknownIfExistsActionException(string path, IfExistsAction action)
    : InvalidOperationException($"Unknown IfExistsAction ({action}) for '{path}'.")
{
    public string Path { get; } = path;
    public IfExistsAction Action { get; } = action;
}

public sealed class TemplateRenderException(string path, string message, Exception? inner = null)
    : InvalidOperationException($"Failed to render template '{path}': {message}", inner)
{
    public string Path { get; } = path;
}
