using System.Text.Json.Serialization;

namespace Cubebuilder.Core.Model;

/// <summary>
/// Contains metadata about scaffolded Kubernetes CRD APIs for a resource.
/// </summary>
public sealed class ResourceApi
{
    public const string DefaultCrdVersion = "v1";

    [JsonIgnore]
    public string CrdVersion { get; set; } = string.Empty;

    [JsonInclude]
    [JsonPropertyName("crdVersion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string? CrdVersionWire
    {
        get => string.IsNullOrEmpty(CrdVersion) ? null : CrdVersion;
        set => CrdVersion = value ?? string.Empty;
    }

    [JsonPropertyName("namespaced")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Namespaced { get; set; }

    [JsonPropertyName("ssa")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Ssa { get; set; }

    public void Validate()
    {
        ValidateApiVersion(CrdVersion, "CRD");
    }

    public bool IsEmpty() => string.IsNullOrEmpty(CrdVersion) && !Namespaced && !Ssa;

    public void Update(ResourceApi? other)
    {
        if (other is null || other.IsEmpty())
        {
            return;
        }

        if (!string.IsNullOrEmpty(other.CrdVersion))
        {
            if (string.IsNullOrEmpty(CrdVersion))
            {
                CrdVersion = other.CrdVersion;
            }
            else if (!string.Equals(CrdVersion, other.CrdVersion, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"CRD versions do not match ('{CrdVersion}' vs '{other.CrdVersion}').");
            }
        }

        Namespaced = other.Namespaced;
        Ssa = Ssa || other.Ssa;
    }

    public ResourceApi Copy() => new()
    {
        CrdVersion = CrdVersion,
        Namespaced = Namespaced,
        Ssa = Ssa
    };

    internal static void ValidateApiVersion(string? version, string componentName)
    {
        if (!string.Equals(version, "v1", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Invalid {componentName} version '{version}': API version must be 'v1'.");
        }
    }
}
