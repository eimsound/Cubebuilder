using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cubebuilder.Core.Model;

namespace Cubebuilder.Core.Config;

/// <summary>
/// Represents a Kubebuilder PROJECT configuration schema version (e.g. "3", "3-alpha").
/// </summary>
[JsonConverter(typeof(ProjectVersionJsonConverter))]
public readonly record struct ProjectVersion(int Number, Stage Stage = default) : IComparable<ProjectVersion>
{
    public static readonly ProjectVersion V3 = new(3);

    public bool IsSet => Number > 0;

    public bool IsStable => Stage.IsStable;

    /// <summary>
    /// Parses a project version string adhering to format <c>[1-9][0-9]*(-(alpha|beta))?</c>.
    /// </summary>
    public static ProjectVersion Parse(string? value)
    {
        if (TryParse(value, out var version, out var error))
        {
            return version;
        }

        throw new FormatException(error);
    }

    public static bool TryParse(string? value, out ProjectVersion version) =>
        TryParse(value, out version, out _);

    private static bool TryParse(string? value, out ProjectVersion version, out string error)
    {
        version = default;
        if (string.IsNullOrEmpty(value))
        {
            error = "Project version is empty.";
            return false;
        }

        var parts = value.Split('-', 2);
        if ((parts[0].Length > 1 && parts[0][0] == '0')
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var signed) && signed <= 0)
            {
                error = "Project version number must be positive.";
                return false;
            }

            error = $"Failed to parse project version number from '{value}'.";
            return false;
        }

        if (number <= 0)
        {
            error = "Project version number must be positive.";
            return false;
        }

        var stage = Stage.Stable;
        if (parts.Length > 1)
        {
            if (string.IsNullOrEmpty(parts[1]) || !Stage.TryParse(parts[1], out stage))
            {
                error = $"Failed to parse project version stage '{parts[1]}'.";
                return false;
            }
        }

        version = new ProjectVersion(number, stage);
        error = string.Empty;
        return true;
    }

    public void Validate()
    {
        if (Number < 1)
        {
            throw new InvalidOperationException("Project version number must be positive.");
        }

        Stage.Validate();
    }

    public int CompareTo(ProjectVersion other)
    {
        var numCmp = Number.CompareTo(other.Number);
        return numCmp != 0 ? numCmp : Stage.CompareTo(other.Stage);
    }

    public override string ToString()
    {
        var stageStr = Stage.ToString();
        return string.IsNullOrEmpty(stageStr)
            ? Number.ToString(CultureInfo.InvariantCulture)
            : $"{Number.ToString(CultureInfo.InvariantCulture)}-{stageStr}";
    }

    public static bool operator <(ProjectVersion left, ProjectVersion right) => left.CompareTo(right) < 0;
    public static bool operator <=(ProjectVersion left, ProjectVersion right) => left.CompareTo(right) <= 0;
    public static bool operator >(ProjectVersion left, ProjectVersion right) => left.CompareTo(right) > 0;
    public static bool operator >=(ProjectVersion left, ProjectVersion right) => left.CompareTo(right) >= 0;
}

internal sealed class ProjectVersionJsonConverter : JsonConverter<ProjectVersion>
{
    public override ProjectVersion Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            var raw = reader.GetString();
            if (ProjectVersion.TryParse(raw, out var parsed))
            {
                return parsed;
            }

            throw new JsonException($"Invalid ProjectVersion value '{raw}'.");
        }

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number))
        {
            if (number < 1)
            {
                throw new JsonException($"Invalid ProjectVersion number '{number}': version number must be positive.");
            }

            return new ProjectVersion(number);
        }

        throw new JsonException($"Expected string or integer for ProjectVersion, got {reader.TokenType}.");
    }

    public override void Write(Utf8JsonWriter writer, ProjectVersion value, JsonSerializerOptions options)
    {
        value.Validate();
        writer.WriteStringValue(value.ToString());
    }
}
