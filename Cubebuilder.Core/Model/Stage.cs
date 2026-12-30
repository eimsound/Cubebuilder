namespace Cubebuilder.Core.Model;

/// <summary>
/// Stability stage of a project or plugin version.
/// Ordered in decreasing stability so <see cref="Stable"/> is the default value (0).
/// </summary>
public enum StageKind : byte
{
    Stable = 0,
    Beta = 1,
    Alpha = 2
}

/// <summary>
/// Represents the stability stage of a project or plugin version (<see cref="Stable"/>, <see cref="Beta"/>, or <see cref="Alpha"/>).
/// </summary>
public readonly record struct Stage(StageKind Kind) : IComparable<Stage>
{
    public static readonly Stage Stable = new(StageKind.Stable);
    public static readonly Stage Beta = new(StageKind.Beta);
    public static readonly Stage Alpha = new(StageKind.Alpha);

    public bool IsStable => Kind == StageKind.Stable;

    public static Stage Parse(string? value)
    {
        if (TryParse(value, out var stage))
        {
            return stage;
        }

        throw new FormatException($"Invalid version stage '{value}'. Expected empty string, 'alpha', or 'beta'.");
    }

    public static bool TryParse(string? value, out Stage stage)
    {
        switch (value ?? string.Empty)
        {
            case "":
                stage = Stable;
                return true;
            case "beta":
                stage = Beta;
                return true;
            case "alpha":
                stage = Alpha;
                return true;
            default:
                stage = default;
                return false;
        }
    }

    public void Validate()
    {
        if (Kind is not (StageKind.Stable or StageKind.Beta or StageKind.Alpha))
        {
            throw new InvalidOperationException($"Invalid version stage value '{(int)Kind}'.");
        }
    }

    /// <summary>
    /// Compares stability order: Alpha &lt; Beta &lt; Stable.
    /// </summary>
    public int CompareTo(Stage other)
    {
        if (Kind == other.Kind)
        {
            return 0;
        }

        // Stable = 0, Beta = 1, Alpha = 2, so smaller enum value means more stable (greater).
        return ((int)other.Kind).CompareTo((int)Kind);
    }

    public override string ToString() => Kind switch
    {
        StageKind.Stable => string.Empty,
        StageKind.Beta => "beta",
        StageKind.Alpha => "alpha",
        _ => throw new InvalidOperationException($"Invalid version stage value '{(int)Kind}'.")
    };

    public static bool operator <(Stage left, Stage right) => left.CompareTo(right) < 0;
    public static bool operator <=(Stage left, Stage right) => left.CompareTo(right) <= 0;
    public static bool operator >(Stage left, Stage right) => left.CompareTo(right) > 0;
    public static bool operator >=(Stage left, Stage right) => left.CompareTo(right) >= 0;
}
