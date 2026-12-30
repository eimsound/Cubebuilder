using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using KubeMachinery.Schema;

namespace KubeMachinery.Serialization;

public sealed class UnstructuredObjectJsonConverter : JsonConverter<UnstructuredObject>
{
    public override UnstructuredObject Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        JsonNode.Parse(ref reader) is JsonObject obj ? new(obj) : throw new JsonException("Expected a Kubernetes object.");

    public override void Write(Utf8JsonWriter writer, UnstructuredObject value, JsonSerializerOptions options) =>
        value.Content.WriteTo(writer, options);
}
