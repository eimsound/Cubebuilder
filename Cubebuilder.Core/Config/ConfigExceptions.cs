using Cubebuilder.Core.Model;

namespace Cubebuilder.Core.Config;

public sealed class UnsupportedVersionException(ProjectVersion version)
    : NotSupportedException($"Project version '{version}' is not supported.")
{
    public ProjectVersion Version { get; } = version;
}

public sealed class UnsupportedFieldException(ProjectVersion version, string field)
    : NotSupportedException($"Project version '{version}' does not support the '{field}' field.")
{
    public ProjectVersion Version { get; } = version;
    public string Field { get; } = field;
}

public sealed class ResourceNotFoundException(Gvk gvk)
    : KeyNotFoundException($"Resource '{gvk}' could not be found.")
{
    public Gvk Gvk { get; } = gvk;
}

public sealed class PluginKeyNotFoundException(string key)
    : KeyNotFoundException($"Plugin key '{key}' could not be found.")
{
    public string Key { get; } = key;
}

public sealed class ConfigMarshalException(string message, Exception? inner = null)
    : InvalidOperationException(message, inner);

public sealed class ConfigUnmarshalException(string message, Exception? inner = null)
    : InvalidOperationException(message, inner);

public sealed class ConfigLoadException(string message, Exception? inner = null)
    : IOException(message, inner);

public sealed class ConfigSaveException(string message, Exception? inner = null)
    : IOException(message, inner);
