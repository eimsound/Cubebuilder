using System.Text.Json;
using KubeMachinery.Schema;

namespace KubeMachinery.Serialization;

/// <summary>Decodes the wire envelope and the embedded raw object of a single watch frame.</summary>
public static class WatchEventDecoder
{
    public static (string Type, JsonElement Object) DecodeWatchEvent(
        this StreamSerializerInfo serializer, ReadOnlySpan<byte> frame, GroupVersionKind? defaultObjectGvk = null)
    {
        if (serializer.MediaType == KubeMediaTypes.Protobuf)
        {
            var evt = KubeProtobufSerializer.DecodeWatchEvent(frame, defaultObjectGvk);
            return (evt.Type, JsonElement.Parse(evt.ObjectJsonUtf8));
        }

        var root = serializer.MediaType switch
        {
            KubeMediaTypes.Json => JsonElement.Parse(frame),
            KubeMediaTypes.CborSequence => JsonElement.Parse(KubeCborSerializer.DecodeToJson(frame)),
            _ => throw new MediaTypeNegotiationException(serializer.MediaType ?? "", isStream: true)
        };
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("object", out var obj) || obj.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Expected a watch event with a type and an object.");
        return (type.GetString()!, obj);
    }
}
