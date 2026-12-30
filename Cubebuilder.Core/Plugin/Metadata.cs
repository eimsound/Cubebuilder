using System.Text.Json.Serialization;

namespace Cubebuilder.Core.Plugin;

/// <summary>
/// Runtime CLI metadata passed to plugins when updating subcommand descriptions and examples.
/// </summary>
public sealed class CommandMetadata
{
    public string CommandName { get; set; } = string.Empty;

    public CommandMetadata()
    {
    }

    public CommandMetadata(string commandName)
    {
        CommandName = commandName ?? string.Empty;
    }
}

/// <summary>
/// Help metadata for a CLI subcommand.
/// </summary>
public sealed class SubcommandMetadata
{
    private string _description = string.Empty;
    private string _examples = string.Empty;

    [JsonPropertyName("description")]
    public string Description
    {
        get => _description;
        set => _description = value ?? string.Empty;
    }

    [JsonPropertyName("examples")]
    public string Examples
    {
        get => _examples;
        set => _examples = value ?? string.Empty;
    }

    public SubcommandMetadata()
    {
    }

    public SubcommandMetadata(string description, string examples = "")
    {
        Description = description;
        Examples = examples;
    }
}
