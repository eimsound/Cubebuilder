using System.Globalization;
using Cubebuilder.Core.Model;

namespace Cubebuilder.Core.Plugin;

/// <summary>
/// Represents a plugin version with a non-negative major number and stability <see cref="Stage"/> (e.g. "v1", "v2-alpha").
/// </summary>
public readonly record struct PluginVersion(int Number, Stage Stage = default) : IComparable<PluginVersion>
{
    public bool IsStable => Number > 0 && Stage.IsStable;

    /// <summary>
    /// Parses a plugin version string adhering to format <c>(v)?(0|[1-9][0-9]*)(-(alpha|beta))?</c>.
    /// </summary>
    public static PluginVersion Parse(string? value)
    {
        if (TryParse(value, out var version, out var error))
        {
            return version;
        }

        throw new FormatException(error);
    }

    public static bool TryParse(string? value, out PluginVersion version) =>
        TryParse(value, out version, out _);

    private static bool TryParse(string? value, out PluginVersion version, out string error)
    {
        version = default;
        if (string.IsNullOrEmpty(value))
        {
            error = "Plugin version is empty.";
            return false;
        }

        var trimmed = value.StartsWith('v') ? value[1..] : value;
        if (string.IsNullOrEmpty(trimmed))
        {
            error = "Plugin version is empty.";
            return false;
        }

        var parts = trimmed.Split('-', 2);
        if ((parts[0].Length > 1 && parts[0][0] == '0')
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var signed) && signed < 0)
            {
                error = "Plugin version number must be non-negative.";
                return false;
            }

            error = $"Failed to parse plugin version number from '{value}'.";
            return false;
        }

        var stage = Stage.Stable;
        if (parts.Length > 1)
        {
            if (string.IsNullOrEmpty(parts[1]) || !Stage.TryParse(parts[1], out stage))
            {
                error = $"Failed to parse plugin version stage '{parts[1]}'.";
                return false;
            }
        }

        version = new PluginVersion(number, stage);
        error = string.Empty;
        return true;
    }

    public void Validate()
    {
        if (Number < 0)
        {
            throw new InvalidOperationException("Plugin version number must be non-negative.");
        }

        Stage.Validate();
    }

    public int CompareTo(PluginVersion other)
    {
        var numCmp = Number.CompareTo(other.Number);
        return numCmp != 0 ? numCmp : Stage.CompareTo(other.Stage);
    }

    /// <summary>
    /// Reports whether this plugin version is backwards-compatible with <paramref name="other"/>.
    /// Versions with different major numbers or unstable stages are incompatible unless equal.
    /// </summary>
    public bool CompatibleWith(PluginVersion other) => Number == other.Number && Stage == other.Stage;

    public override string ToString()
    {
        var stageStr = Stage.ToString();
        return string.IsNullOrEmpty(stageStr)
            ? $"v{Number.ToString(CultureInfo.InvariantCulture)}"
            : $"v{Number.ToString(CultureInfo.InvariantCulture)}-{stageStr}";
    }

    public static bool operator <(PluginVersion left, PluginVersion right) => left.CompareTo(right) < 0;
    public static bool operator <=(PluginVersion left, PluginVersion right) => left.CompareTo(right) <= 0;
    public static bool operator >(PluginVersion left, PluginVersion right) => left.CompareTo(right) > 0;
    public static bool operator >=(PluginVersion left, PluginVersion right) => left.CompareTo(right) >= 0;
}
