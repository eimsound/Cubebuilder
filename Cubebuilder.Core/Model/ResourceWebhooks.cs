using System.Text.Json.Serialization;

namespace Cubebuilder.Core.Model;

/// <summary>
/// Contains metadata about scaffolded admission and conversion webhooks for a resource.
/// </summary>
public sealed class ResourceWebhooks
{
    public const string DefaultWebhookVersion = "v1";

    [JsonPropertyName("conversion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Conversion { get; set; }

    [JsonPropertyName("defaulting")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Defaulting { get; set; }

    [JsonIgnore]
    public string DefaultingPath { get; set; } = string.Empty;

    [JsonInclude]
    [JsonPropertyName("defaultingPath")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string? DefaultingPathWire
    {
        get => string.IsNullOrEmpty(DefaultingPath) ? null : DefaultingPath;
        set => DefaultingPath = value ?? string.Empty;
    }

    [JsonPropertyName("spoke")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Spoke { get; set; }

    [JsonPropertyName("validation")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Validation { get; set; }

    [JsonIgnore]
    public string ValidationPath { get; set; } = string.Empty;

    [JsonInclude]
    [JsonPropertyName("validationPath")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string? ValidationPathWire
    {
        get => string.IsNullOrEmpty(ValidationPath) ? null : ValidationPath;
        set => ValidationPath = value ?? string.Empty;
    }

    [JsonIgnore]
    public string WebhookVersion { get; set; } = string.Empty;

    [JsonInclude]
    [JsonPropertyName("webhookVersion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string? WebhookVersionWire
    {
        get => string.IsNullOrEmpty(WebhookVersion) ? null : WebhookVersion;
        set => WebhookVersion = value ?? string.Empty;
    }

    public void Validate()
    {
        ResourceApi.ValidateApiVersion(WebhookVersion, "Webhook");

        if (Spoke is { Count: > 0 })
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var version in Spoke)
            {
                if (!seen.Add(version))
                {
                    throw new InvalidOperationException($"Duplicate spoke version '{version}'.");
                }
            }
        }
    }

    public bool IsEmpty() =>
        string.IsNullOrEmpty(WebhookVersion)
        && !Defaulting
        && !Validation
        && !Conversion
        && (Spoke is null || Spoke.Count == 0)
        && string.IsNullOrEmpty(DefaultingPath)
        && string.IsNullOrEmpty(ValidationPath);

    public void AddSpoke(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            throw new ArgumentException("Spoke version cannot be empty.", nameof(version));
        }

        Spoke ??= [];
        if (!Spoke.Contains(version, StringComparer.Ordinal))
        {
            Spoke.Add(version);
        }
    }

    public void Update(ResourceWebhooks? other)
    {
        if (other is null)
        {
            return;
        }

        if (!string.IsNullOrEmpty(other.WebhookVersion))
        {
            if (string.IsNullOrEmpty(WebhookVersion))
            {
                WebhookVersion = other.WebhookVersion;
            }
            else if (!string.Equals(WebhookVersion, other.WebhookVersion, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Webhook versions do not match ('{WebhookVersion}' vs '{other.WebhookVersion}').");
            }
        }

        Defaulting = Defaulting || other.Defaulting;
        Validation = Validation || other.Validation;
        Conversion = Conversion || other.Conversion;

        if (other.Spoke is { Count: > 0 })
        {
            Spoke = [.. (Spoke ?? []).Union(other.Spoke, StringComparer.Ordinal)];
        }

        if (!string.IsNullOrEmpty(other.DefaultingPath))
        {
            DefaultingPath = other.DefaultingPath;
        }

        if (!string.IsNullOrEmpty(other.ValidationPath))
        {
            ValidationPath = other.ValidationPath;
        }
    }

    public ResourceWebhooks Copy() => new()
    {
        WebhookVersion = WebhookVersion,
        Defaulting = Defaulting,
        Validation = Validation,
        Conversion = Conversion,
        Spoke = Spoke is { Count: > 0 } ? [.. Spoke] : null,
        DefaultingPath = DefaultingPath,
        ValidationPath = ValidationPath
    };
}
