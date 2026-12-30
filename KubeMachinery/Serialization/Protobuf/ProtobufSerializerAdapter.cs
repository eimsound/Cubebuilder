using System.Text.Json;
using k8s;
using KubeMachinery.Schema;

namespace KubeMachinery.Serialization;

// Use the same scheme binding (including DecodeInto) as JSON after decoding the wire message.
// The stream serializer deals in raw messages, without a runtime.Unknown envelope.
internal sealed class ProtobufSerializerAdapter(Scheme scheme, bool raw = false) : IKubeSerializer, IRecognizingDecoder
{
    private readonly KubeJsonYamlSerializer _json = new(scheme);

    public string Identifier => raw ? "raw-protobuf" : "protobuf";

    public (bool Recognized, bool Unknown) RecognizesData(ReadOnlySpan<byte> peek) =>
        raw ? (false, true) : (KubeProtobufSerializer.RecognizesData(peek), false);

    public void Encode(IKubernetesObject obj, Stream destination)
    {
        ArgumentNullException.ThrowIfNull(obj);
        ArgumentNullException.ThrowIfNull(destination);
        scheme.TryGetGvk(obj.GetType(), out var fallback);
        var json = JsonSerializer.SerializeToUtf8Bytes(obj, KubeJsonSerializer.GetTypeInfo(obj.GetType()));
        if (!raw)
        {
            destination.Write(KubeProtobufSerializer.EncodeFromJson(json, fallback));
            return;
        }

        using var doc = JsonDocument.Parse(json);
        var gvk = KubeProtobufCodec.ExtractGvkFromJson(doc.RootElement, fallback);
        destination.Write(KubeProtobufSerializer.EncodeRawFromJson(json, gvk));
    }

    public DecodeResult Decode(ReadOnlySpan<byte> data, GroupVersionKind? defaultGvk = null, IKubernetesObject? into = null)
    {
        if (defaultGvk is null && into is not null && scheme.TryGetGvk(into.GetType(), out var target))
            defaultGvk = target;

        if (raw)
        {
            var gvk = defaultGvk ?? throw new InvalidDataException("A raw Protobuf message requires a target GVK.");
            return _json.Decode(KubeProtobufSerializer.DecodeRawToJson(data, gvk), gvk, into);
        }

        var decoded = KubeProtobufSerializer.DecodeToJson(data, defaultGvk);
        return _json.Decode(decoded.JsonUtf8, decoded.GroupVersionKind, into);
    }
}

internal sealed class ProtobufFramer : IKubeFramer
{
    public static ProtobufFramer Instance { get; } = new();

    public IKubeFrameReader CreateFrameReader(Stream stream, bool leaveOpen = false) =>
        new KubeProtobufFrameReader(stream, leaveOpen: leaveOpen) { DrainOversizedFrames = false };

    public IKubeFrameWriter CreateFrameWriter(Stream stream, bool leaveOpen = false) =>
        new Writer(stream, leaveOpen);

    private sealed class Writer(Stream stream, bool leaveOpen) : IKubeFrameWriter
    {
        public void WriteFrame(ReadOnlySpan<byte> frame) => KubeProtobufFrameWriter.WriteFrame(stream, frame);

        public ValueTask WriteFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken = default) =>
            KubeProtobufFrameWriter.WriteFrameAsync(stream, frame, cancellationToken);

        public void Dispose()
        {
            if (!leaveOpen) stream.Dispose();
        }
    }
}
