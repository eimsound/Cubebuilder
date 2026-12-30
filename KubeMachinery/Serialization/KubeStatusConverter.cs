using System.Text.Json;
using System.Text.Json.Serialization;
using k8s.Models;

namespace KubeMachinery.Serialization;

// V1Status also exposes the client-only HasObject flag. Keep the wire contract explicit.
internal sealed class KubeStatusConverter : JsonConverter<V1Status>
{
    public override V1Status? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var status = JsonSerializer.Deserialize(ref reader, StatusJsonContext.Default.StatusWire);
        return status is null ? null : new V1Status
        {
            ApiVersion = status.ApiVersion,
            Kind = status.Kind,
            Metadata = status.Metadata,
            Status = status.Status,
            Message = status.Message,
            Reason = status.Reason,
            Details = status.Details,
            Code = status.Code
        };
    }

    public override void Write(Utf8JsonWriter writer, V1Status value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, new StatusWire(value.ApiVersion, value.Kind, value.Metadata,
            value.Status, value.Message, value.Reason, value.Details, value.Code), StatusJsonContext.Default.StatusWire);
}

internal sealed record StatusWire(string? ApiVersion, string? Kind, V1ListMeta? Metadata,
    string? Status, string? Message, string? Reason, V1StatusDetails? Details, int? Code);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(StatusWire))]
internal partial class StatusJsonContext : JsonSerializerContext;
