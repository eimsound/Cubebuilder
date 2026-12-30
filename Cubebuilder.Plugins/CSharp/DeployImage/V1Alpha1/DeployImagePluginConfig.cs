using System.Text.Json.Serialization;

namespace Cubebuilder.Plugins.CSharp.DeployImage.V1Alpha1;

/// <summary>
/// Persisted configuration stored in <c>PROJECT</c> under
/// <c>plugins["deploy-image.csharp.cubebuilder.io/v1-alpha"]</c>.
/// </summary>
public sealed class DeployImagePluginConfig
{
    [JsonPropertyName("resources")]
    public List<DeployImageResourceConfig> Resources { get; set; } = [];
}

/// <summary>
/// Per-resource configuration record persisted by the deploy-image plugin.
/// </summary>
public sealed class DeployImageResourceConfig
{
    [JsonPropertyName("group")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string Group { get; set; } = string.Empty;

    [JsonPropertyName("domain")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string Domain { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("options")]
    public DeployImageResourceOptions Options { get; set; } = new();
}

/// <summary>
/// Container operand options persisted for a deploy-image resource.
/// </summary>
public sealed class DeployImageResourceOptions
{
    [JsonPropertyName("image")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string Image { get; set; } = string.Empty;

    [JsonPropertyName("containerCommand")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string ContainerCommand { get; set; } = string.Empty;

    [JsonPropertyName("containerPort")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string ContainerPort { get; set; } = string.Empty;

    [JsonPropertyName("runAsUser")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string RunAsUser { get; set; } = string.Empty;
}
