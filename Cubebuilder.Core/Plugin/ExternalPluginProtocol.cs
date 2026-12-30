using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using KubeMachinery.FileSystem;
using KubeMachinery.Serialization;

namespace Cubebuilder.Core.Plugin;

/// <summary>
/// File universe map passed over Kubebuilder's external plugin JSON stdin/stdout protocol (<c>path -&gt; content</c>).
/// </summary>
[JsonConverter(typeof(PluginUniverseJsonConverter))]
public sealed class PluginUniverse : Dictionary<string, string>
{
    public PluginUniverse()
        : base(StringComparer.Ordinal)
    {
    }

    public PluginUniverse(IDictionary<string, string> files)
        : base(files, StringComparer.Ordinal)
    {
    }

    public static PluginUniverse LoadFrom(IFileSystem fs, IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(fs);
        ArgumentNullException.ThrowIfNull(paths);

        var universe = new PluginUniverse();
        foreach (var path in paths)
        {
            if (fs.FileExists(path))
            {
                universe[path] = fs.ReadAllText(path);
            }
        }

        return universe;
    }

    public void ApplyTo(IFileSystem fs)
    {
        ArgumentNullException.ThrowIfNull(fs);

        fs = WorkspacePaths.Confine(fs);
        var validated = new List<(string Path, string Content)>(Count);
        foreach (var (path, content) in this)
        {
            var normalizedPath = FileSystemPathGuard.NormalizeRelativePath(path, nameof(path));
            WorkspacePaths.EnsureContained(fs, normalizedPath);
            validated.Add((normalizedPath, content));
        }

        foreach (var (normalizedPath, content) in validated)
        {
            WorkspacePaths.EnsureContained(fs, normalizedPath);
            fs.WriteAllText(normalizedPath, content);
        }
    }
}

/// <summary>
/// Structured error detail returned by an external plugin.
/// </summary>
public sealed class PluginError
{
    private string _code = string.Empty;
    private string _message = string.Empty;

    [JsonIgnore]
    public string Code
    {
        get => _code;
        set => _code = value ?? string.Empty;
    }

    [JsonInclude]
    [JsonPropertyName("code")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string? CodeWire
    {
        get => string.IsNullOrEmpty(Code) ? null : Code;
        set => Code = value ?? string.Empty;
    }

    [JsonPropertyName("message")]
    public string Message
    {
        get => _message;
        set => _message = value ?? string.Empty;
    }

    [JsonPropertyName("detail")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Detail { get; set; }
}

/// <summary>
/// Flag declaration returned by an external plugin when queried for supported flags.
/// </summary>
public sealed class ExternalPluginFlag
{
    private string _name = string.Empty;
    private string _type = "string";
    private string _default = string.Empty;
    private string _usage = string.Empty;

    [JsonPropertyName("name")]
    public string Name
    {
        get => _name;
        set => _name = value ?? string.Empty;
    }

    [JsonPropertyName("type")]
    public string Type
    {
        get => _type;
        set => _type = value ?? "string";
    }

    [JsonPropertyName("default")]
    public string Default
    {
        get => _default;
        set => _default = value ?? string.Empty;
    }

    [JsonPropertyName("usage")]
    public string Usage
    {
        get => _usage;
        set => _usage = value ?? string.Empty;
    }
}

/// <summary>
/// Request payload sent to an external plugin over stdin in Kubebuilder's external plugin v1 JSON protocol.
/// </summary>
public sealed class PluginRequest
{
    private string _apiVersion = ExternalPluginProtocol.ApiVersionV1Alpha1;
    private List<string> _args = [];
    private string _command = string.Empty;
    private PluginUniverse _universe = new();

    [JsonPropertyName("apiVersion")]
    public string ApiVersion
    {
        get => _apiVersion;
        set => _apiVersion = value ?? string.Empty;
    }

    [JsonPropertyName("args")]
    [JsonConverter(typeof(NonNullStringListJsonConverter))]
    public List<string> Args
    {
        get => _args;
        set => _args = value ?? [];
    }

    [JsonPropertyName("command")]
    public string Command
    {
        get => _command;
        set => _command = value ?? string.Empty;
    }

    [JsonPropertyName("universe")]
    public PluginUniverse Universe
    {
        get => _universe;
        set => _universe = value ?? new PluginUniverse();
    }

    [JsonPropertyName("pluginChain")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(NullableStrictStringListJsonConverter))]
    public List<string>? PluginChain { get; set; }

    [JsonPropertyName("config")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, JsonNode?>? Config { get; set; }
}

/// <summary>
/// Response payload returned by an external plugin over stdout in Kubebuilder's external plugin v1 JSON protocol.
/// </summary>
public sealed class PluginResponse
{
    private string _apiVersion = ExternalPluginProtocol.ApiVersionV1Alpha1;
    private string _command = string.Empty;
    private PluginUniverse _universe = new();

    [JsonPropertyName("apiVersion")]
    public string ApiVersion
    {
        get => _apiVersion;
        set => _apiVersion = value ?? string.Empty;
    }

    [JsonPropertyName("command")]
    public string Command
    {
        get => _command;
        set => _command = value ?? string.Empty;
    }

    [JsonPropertyName("metadata")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SubcommandMetadata? Metadata { get; set; }

    [JsonPropertyName("universe")]
    public PluginUniverse Universe
    {
        get => _universe;
        set => _universe = value ?? new PluginUniverse();
    }

    [JsonPropertyName("error")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Error { get; set; }

    [JsonPropertyName("errorMsgs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(NullableStrictStringListJsonConverter))]
    public List<string>? ErrorMsgs { get; set; }

    [JsonPropertyName("errors")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(NullablePluginErrorListJsonConverter))]
    public List<PluginError>? Errors { get; set; }

    [JsonPropertyName("flags")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(NullableExternalPluginFlagListJsonConverter))]
    public List<ExternalPluginFlag>? Flags { get; set; }
}

/// <summary>
/// Serialization helpers and protocol constants for Kubebuilder external plugin v1 JSON stdin/stdout protocol.
/// </summary>
public static class ExternalPluginProtocol
{
    public const string ApiVersionV1Alpha1 = "v1alpha1";

    public static string SerializeRequest(PluginRequest request, bool indented = false)
    {
        ArgumentNullException.ThrowIfNull(request);
        return KubeJsonSerializer.Serialize(request, indented);
    }

    public static PluginRequest DeserializeRequest(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return KubeJsonSerializer.Deserialize<PluginRequest>(json)
               ?? throw new JsonException("Failed to deserialize PluginRequest: JSON root cannot be null.");
    }

    public static string SerializeResponse(PluginResponse response, bool indented = false)
    {
        ArgumentNullException.ThrowIfNull(response);
        return KubeJsonSerializer.Serialize(response, indented);
    }

    public static PluginResponse DeserializeResponse(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return KubeJsonSerializer.Deserialize<PluginResponse>(json)
               ?? throw new JsonException("Failed to deserialize PluginResponse: JSON root cannot be null.");
    }
}

/// <summary>
/// AOT-safe JSON converter for <see cref="PluginUniverse"/> that accepts Go's <c>"universe": null</c>
/// (serialized from a <c>nil</c> <c>map[string]string</c>) as an empty <see cref="PluginUniverse"/>,
/// while strictly rejecting non-object tokens and non-string map values.
/// </summary>
internal sealed class PluginUniverseJsonConverter : JsonConverter<PluginUniverse>
{
    public override bool HandleNull => true;

    public override PluginUniverse Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return new PluginUniverse();
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException($"Expected JSON object or null for 'universe', got {reader.TokenType}.");
        }

        var universe = new PluginUniverse();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return universe;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException($"Expected property name in 'universe', got {reader.TokenType}.");
            }

            var key = reader.GetString()
                      ?? throw new JsonException("Universe entry key cannot be null.");

            if (!reader.Read())
            {
                throw new JsonException($"Unexpected end of JSON while reading 'universe' entry '{key}'.");
            }

            if (reader.TokenType != JsonTokenType.String)
            {
                throw new JsonException(
                    $"Expected string value for 'universe' entry '{key}', got {reader.TokenType}.");
            }

            universe[key] = reader.GetString()!;
        }

        throw new JsonException("Unexpected end of JSON while reading 'universe' object.");
    }

    public override void Write(Utf8JsonWriter writer, PluginUniverse? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteStartObject();
            writer.WriteEndObject();
            return;
        }

        writer.WriteStartObject();
        foreach (var (key, content) in value)
        {
            if (content is null)
            {
                throw new JsonException($"Universe entry '{key}' cannot have a null string value.");
            }

            writer.WriteString(key, content);
        }

        writer.WriteEndObject();
    }
}

/// <summary>
/// AOT-safe JSON converter for non-nullable <see cref="List{T}"/> of <see cref="string"/> fields
/// (such as <see cref="PluginRequest.Args"/>) where Go serializes a <c>nil</c> slice as <c>null</c>.
/// </summary>
internal sealed class NonNullStringListJsonConverter : JsonConverter<List<string>>
{
    public override bool HandleNull => true;

    public override List<string> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return [];
        }

        return NullableStrictStringListJsonConverter.ReadStringArray(ref reader);
    }

    public override void Write(Utf8JsonWriter writer, List<string>? value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        if (value is not null)
        {
            foreach (var item in value)
            {
                if (item is null)
                {
                    throw new JsonException("String list element cannot be null.");
                }

                writer.WriteStringValue(item);
            }
        }

        writer.WriteEndArray();
    }
}

/// <summary>
/// AOT-safe JSON converter for nullable <c>List&lt;string&gt;?</c> fields that preserves JSON <c>null</c>
/// while rejecting non-array tokens and non-string array elements.
/// </summary>
internal sealed class NullableStrictStringListJsonConverter : JsonConverter<List<string>?>
{
    public override List<string>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        return ReadStringArray(ref reader);
    }

    internal static List<string> ReadStringArray(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException($"Expected JSON array or null for string list, got {reader.TokenType}.");
        }

        var list = new List<string>();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                return list;
            }

            if (reader.TokenType != JsonTokenType.String)
            {
                throw new JsonException($"Expected string element in array, got {reader.TokenType}.");
            }

            list.Add(reader.GetString()!);
        }

        throw new JsonException("Unexpected end of JSON while reading string array.");
    }

    public override void Write(Utf8JsonWriter writer, List<string>? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartArray();
        foreach (var item in value)
        {
            if (item is null)
            {
                throw new JsonException("String list element cannot be null.");
            }

            writer.WriteStringValue(item);
        }

        writer.WriteEndArray();
    }
}

/// <summary>
/// AOT-safe JSON converter for <see cref="PluginResponse.Flags"/> that handles JSON <c>null</c> gracefully
/// while rejecting non-array tokens and <c>null</c> flag entries.
/// </summary>
internal sealed class NullableExternalPluginFlagListJsonConverter : JsonConverter<List<ExternalPluginFlag>?>
{
    public override List<ExternalPluginFlag>? Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException($"Expected JSON array or null for 'flags', got {reader.TokenType}.");
        }

        var itemTypeInfo = (JsonTypeInfo<ExternalPluginFlag>)options.GetTypeInfo(typeof(ExternalPluginFlag));
        var list = new List<ExternalPluginFlag>();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                return list;
            }

            if (reader.TokenType != JsonTokenType.StartObject)
            {
                throw new JsonException($"Expected JSON object element in 'flags', got {reader.TokenType}.");
            }

            var flag = JsonSerializer.Deserialize(ref reader, itemTypeInfo)
                       ?? throw new JsonException("Flag entry in 'flags' cannot be null.");
            list.Add(flag);
        }

        throw new JsonException("Unexpected end of JSON while reading 'flags' array.");
    }

    public override void Write(
        Utf8JsonWriter writer,
        List<ExternalPluginFlag>? value,
        JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        var itemTypeInfo = (JsonTypeInfo<ExternalPluginFlag>)options.GetTypeInfo(typeof(ExternalPluginFlag));
        writer.WriteStartArray();
        foreach (var item in value)
        {
            if (item is null)
            {
                throw new JsonException("Flag entry in 'flags' cannot be null.");
            }

            JsonSerializer.Serialize(writer, item, itemTypeInfo);
        }

        writer.WriteEndArray();
    }
}

/// <summary>
/// AOT-safe JSON converter for <see cref="PluginResponse.Errors"/> that handles JSON <c>null</c> gracefully
/// while rejecting non-array tokens and <c>null</c> error entries.
/// </summary>
internal sealed class NullablePluginErrorListJsonConverter : JsonConverter<List<PluginError>?>
{
    public override List<PluginError>? Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException($"Expected JSON array or null for 'errors', got {reader.TokenType}.");
        }

        var itemTypeInfo = (JsonTypeInfo<PluginError>)options.GetTypeInfo(typeof(PluginError));
        var list = new List<PluginError>();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                return list;
            }

            if (reader.TokenType != JsonTokenType.StartObject)
            {
                throw new JsonException($"Expected JSON object element in 'errors', got {reader.TokenType}.");
            }

            var err = JsonSerializer.Deserialize(ref reader, itemTypeInfo)
                      ?? throw new JsonException("Error entry in 'errors' cannot be null.");
            list.Add(err);
        }

        throw new JsonException("Unexpected end of JSON while reading 'errors' array.");
    }

    public override void Write(
        Utf8JsonWriter writer,
        List<PluginError>? value,
        JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        var itemTypeInfo = (JsonTypeInfo<PluginError>)options.GetTypeInfo(typeof(PluginError));
        writer.WriteStartArray();
        foreach (var item in value)
        {
            if (item is null)
            {
                throw new JsonException("Error entry in 'errors' cannot be null.");
            }

            JsonSerializer.Serialize(writer, item, itemTypeInfo);
        }

        writer.WriteEndArray();
    }
}
