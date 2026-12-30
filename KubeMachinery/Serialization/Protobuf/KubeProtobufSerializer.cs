using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using KubeMachinery.Schema;

namespace KubeMachinery.Serialization;

/// <summary>
/// Represents the decoded Kubernetes Protobuf top-level envelope (<c>k8s.io.apimachinery.pkg.runtime.Unknown</c>)
/// immediately following the 4-byte <c>k8s\0</c> magic prefix.
/// </summary>
public readonly record struct KubeProtobufEnvelope(
    string ApiVersion,
    string Kind,
    ReadOnlyMemory<byte> Raw,
    string ContentEncoding = "",
    string ContentType = "")
{
    /// <summary>
    /// Parses <see cref="ApiVersion"/> and <see cref="Kind"/> into a <see cref="GroupVersionKind"/>,
    /// returning <see langword="default"/> if <see cref="ApiVersion"/> is malformed.
    /// </summary>
    public GroupVersionKind GroupVersionKind =>
        GroupVersion.TryParse(ApiVersion, out var gv)
            ? new GroupVersionKind(gv.Group, gv.Version, Kind ?? string.Empty)
            : default;

    /// <summary>
    /// Creates an envelope from a <see cref="GroupVersionKind"/> and raw payload bytes.
    /// </summary>
    public static KubeProtobufEnvelope FromGroupVersionKind(
        GroupVersionKind gvk,
        ReadOnlyMemory<byte> raw,
        string contentEncoding = "",
        string contentType = "") =>
        new(gvk.ApiVersion, gvk.Kind, raw, contentEncoding, contentType);
}

/// <summary>
/// Result of decoding a Kubernetes Protobuf message into UTF-8 JSON bytes and its resolved <see cref="GroupVersionKind"/>.
/// </summary>
public readonly record struct KubeProtobufDecodeResult(
    GroupVersionKind GroupVersionKind,
    byte[] JsonUtf8,
    string ContentEncoding = "",
    string ContentType = "")
{
    /// <summary>
    /// Returns the decoded UTF-8 JSON payload as a managed <see cref="string"/>.
    /// </summary>
    public string GetJsonString() => Encoding.UTF8.GetString(JsonUtf8);
}

/// <summary>
/// Represents a decoded Kubernetes <c>meta/v1.WatchEvent</c> from a protobuf watch frame,
/// including its decoded nested object as UTF-8 JSON and original raw object bytes.
/// </summary>
public readonly record struct KubeProtobufWatchEvent(
    string Type,
    GroupVersionKind ObjectGroupVersionKind,
    byte[] ObjectJsonUtf8,
    ReadOnlyMemory<byte> RawObjectBytes)
{
    /// <summary>
    /// Returns the decoded nested object JSON as a managed <see cref="string"/>.
    /// </summary>
    public string GetObjectJsonString() => Encoding.UTF8.GetString(ObjectJsonUtf8);
}

/// <summary>
/// Native AOT-compatible Kubernetes Protobuf wire codec aligned with
/// <c>k8s.io/apimachinery/pkg/runtime/serializer/protobuf</c>, <c>serializer/streaming</c>,
/// and <c>k8s.io/client-go/rest/watch</c>.
/// </summary>
/// <remarks>
/// Supports built-in Kubernetes v0.38.0 API types (core, apps, batch, networking, rbac, coordination,
/// policy, autoscaling, scheduling, node, certificates, storage, discovery, events, flowcontrol,
/// admission, admissionregistration, authentication, authorization, resource, storagemigration,
/// apidiscovery, imagepolicy, apiextensions, and meta/v1). Custom Resources and non-protobuf APIs
/// (such as <c>meta.k8s.io/v1 Table</c> or aggregated APIs like <c>apiregistration.k8s.io/v1 APIService</c>)
/// are reported as unsupported by <see cref="IsSupported(GroupVersionKind)"/>.
/// </remarks>
public static class KubeProtobufSerializer
{
    /// <summary>
    /// Official Kubernetes Protobuf media type (<c>application/vnd.kubernetes.protobuf</c>).
    /// </summary>
    public const string ContentType = KubeMediaTypes.Protobuf;

    /// <summary>
    /// Default maximum frame size for length-delimited protobuf streams (16 MiB, matching upstream <c>streaming.NewDecoder</c>).
    /// </summary>
    public const int DefaultMaxStreamFrameBytes = IKubeFramer.DefaultMaxFrameBytes;

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// The 4-byte Kubernetes Protobuf wire magic prefix: <c>0x6b 0x38 0x73 0x00</c> (<c>"k8s\0"</c>).
    /// </summary>
    public static ReadOnlySpan<byte> MagicPrefix => [0x6b, 0x38, 0x73, 0x00];

    /// <summary>
    /// All built-in Kubernetes <see cref="GroupVersionKind"/>s supported by this protobuf wire codec.
    /// </summary>
    public static IReadOnlyCollection<GroupVersionKind> SupportedGroupVersionKinds =>
        KubeProtobufSchema.SupportedGroupVersionKinds;

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="gvk"/> has a compiled built-in Kubernetes Protobuf schema.
    /// </summary>
    public static bool IsSupported(GroupVersionKind gvk) =>
        KubeProtobufSchema.TryGetMessageId(gvk, out _);

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="apiVersion"/> and <paramref name="kind"/> identify
    /// a built-in Kubernetes type supported by this protobuf wire codec.
    /// </summary>
    public static bool IsSupported(string? apiVersion, string? kind)
    {
        if (string.IsNullOrWhiteSpace(apiVersion) || string.IsNullOrWhiteSpace(kind))
        {
            return false;
        }

        return GroupVersion.TryParse(apiVersion, out var gv) &&
               KubeProtobufSchema.TryGetMessageId(new GroupVersionKind(gv.Group, gv.Version, kind), out _);
    }

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="data"/> starts with the 4-byte <c>k8s\0</c> protobuf magic prefix.
    /// Mirrors upstream <c>protobuf.Serializer.RecognizesData</c>.
    /// </summary>
    public static bool RecognizesData(ReadOnlySpan<byte> data) =>
        data.StartsWith(MagicPrefix);

    // =========================================================================
    // Envelope (k8s\0 + runtime.Unknown)
    // =========================================================================

    /// <summary>
    /// Decodes the <c>k8s\0</c> magic prefix and <c>runtime.Unknown</c> envelope without decoding <see cref="KubeProtobufEnvelope.Raw"/>.
    /// The returned <see cref="KubeProtobufEnvelope.Raw"/> is copied and does not alias <paramref name="data"/>.
    /// </summary>
    public static KubeProtobufEnvelope DecodeEnvelope(ReadOnlySpan<byte> data) =>
        KubeProtobufCodec.DecodeEnvelope(data);

    /// <summary>
    /// Encodes a <see cref="KubeProtobufEnvelope"/> with the <c>k8s\0</c> magic prefix and <c>runtime.Unknown</c> wrapper.
    /// </summary>
    public static byte[] EncodeEnvelope(KubeProtobufEnvelope envelope)
    {
        var buffer = new ArrayBufferWriter<byte>(envelope.Raw.Length + 64);
        EncodeEnvelope(envelope, buffer);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// Encodes a <see cref="KubeProtobufEnvelope"/> into <paramref name="writer"/>.
    /// </summary>
    public static void EncodeEnvelope(KubeProtobufEnvelope envelope, IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        KubeProtobufCodec.EncodeEnvelope(envelope, writer);
    }

    // =========================================================================
    // Raw protobuf message <-> JSON (mirrors protobuf.RawSerializer)
    // =========================================================================

    /// <summary>
    /// Encodes a Kubernetes JSON object into raw protobuf message bytes (without the <c>k8s\0</c> magic or <c>runtime.Unknown</c> wrapper).
    /// </summary>
    public static byte[] EncodeRawFromJson(ReadOnlySpan<byte> jsonUtf8, GroupVersionKind gvk)
    {
        var buffer = new ArrayBufferWriter<byte>(Math.Max(64, jsonUtf8.Length));
        EncodeRawFromJson(jsonUtf8, gvk, buffer);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// Encodes a Kubernetes JSON object into raw protobuf message bytes written to <paramref name="writer"/>.
    /// </summary>
    public static void EncodeRawFromJson(ReadOnlySpan<byte> jsonUtf8, GroupVersionKind gvk, IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var messageId = RequireMessageId(gvk);
        using var doc = ParseJsonObject(jsonUtf8);
        KubeProtobufCodec.EncodeMessageFromJson(doc.RootElement, messageId, writer, 0);
    }

    /// <summary>
    /// Decodes a raw protobuf message (without <c>k8s\0</c> magic or <c>runtime.Unknown</c> wrapper) for <paramref name="gvk"/> into UTF-8 JSON bytes.
    /// </summary>
    public static byte[] DecodeRawToJson(ReadOnlySpan<byte> rawProtobuf, GroupVersionKind gvk, bool includeTypeMeta = true)
    {
        var messageId = RequireMessageId(gvk);
        var buffer = new ArrayBufferWriter<byte>(Math.Max(64, rawProtobuf.Length * 2));
        using (var json = new Utf8JsonWriter(buffer, WriterOptions))
        {
            KubeProtobufCodec.DecodeMessageToJson(
                rawProtobuf,
                messageId,
                json,
                depth: 0,
                topLevelTypeMeta: includeTypeMeta ? gvk : null);
        }

        return buffer.WrittenSpan.ToArray();
    }

    // =========================================================================
    // Full Kubernetes Protobuf (k8s\0 + runtime.Unknown) <-> JSON
    // =========================================================================

    /// <summary>
    /// Encodes a UTF-8 Kubernetes JSON object into a complete <c>k8s\0</c>-prefixed <c>runtime.Unknown</c> protobuf payload.
    /// </summary>
    public static byte[] EncodeFromJson(ReadOnlySpan<byte> jsonUtf8, GroupVersionKind? defaultGvk = null)
    {
        var buffer = new ArrayBufferWriter<byte>(Math.Max(64, jsonUtf8.Length));
        EncodeFromJson(jsonUtf8, buffer, defaultGvk);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// Encodes a Kubernetes JSON string into a complete <c>k8s\0</c>-prefixed <c>runtime.Unknown</c> protobuf payload.
    /// </summary>
    public static byte[] EncodeFromJson(string json, GroupVersionKind? defaultGvk = null)
    {
        ArgumentNullException.ThrowIfNull(json);
        return EncodeFromJson(Encoding.UTF8.GetBytes(json), defaultGvk);
    }

    /// <summary>
    /// Encodes a UTF-8 Kubernetes JSON object into <paramref name="writer"/> as a <c>k8s\0</c>-prefixed <c>runtime.Unknown</c> protobuf payload.
    /// </summary>
    public static void EncodeFromJson(ReadOnlySpan<byte> jsonUtf8, IBufferWriter<byte> writer, GroupVersionKind? defaultGvk = null)
    {
        ArgumentNullException.ThrowIfNull(writer);
        using var doc = ParseJsonObject(jsonUtf8);
        var gvk = KubeProtobufCodec.ExtractGvkFromJson(doc.RootElement, defaultGvk);
        ValidateCompleteGvk(gvk);
        var messageId = RequireMessageId(gvk);

        var rawBuf = new ArrayBufferWriter<byte>(Math.Max(64, jsonUtf8.Length));
        KubeProtobufCodec.EncodeMessageFromJson(doc.RootElement, messageId, rawBuf, 0);

        var envelope = KubeProtobufEnvelope.FromGroupVersionKind(gvk, rawBuf.WrittenMemory);
        KubeProtobufCodec.EncodeEnvelope(envelope, writer);
    }

    /// <summary>
    /// Decodes a <c>k8s\0</c>-prefixed Kubernetes Protobuf payload into UTF-8 JSON bytes and its resolved <see cref="GroupVersionKind"/>.
    /// </summary>
    public static KubeProtobufDecodeResult DecodeToJson(ReadOnlySpan<byte> protobufData, GroupVersionKind? defaultGvk = null) =>
        DecodeToJsonInternal(protobufData, defaultGvk, depth: 0);

    /// <summary>
    /// Decodes a <c>k8s\0</c>-prefixed Kubernetes Protobuf payload into a JSON string.
    /// </summary>
    public static string DecodeToJsonString(ReadOnlySpan<byte> protobufData, GroupVersionKind? defaultGvk = null) =>
        DecodeToJson(protobufData, defaultGvk).GetJsonString();

    internal static KubeProtobufDecodeResult DecodeToJsonInternal(
        ReadOnlySpan<byte> protobufData,
        GroupVersionKind? defaultGvk,
        int depth)
    {
        var envelope = KubeProtobufCodec.DecodeEnvelope(protobufData);
        if (!string.IsNullOrEmpty(envelope.ContentEncoding))
        {
            throw new NotSupportedException(
                $"Unsupported Kubernetes protobuf contentEncoding '{envelope.ContentEncoding}'.");
        }

        if (!string.IsNullOrEmpty(envelope.ApiVersion) && !GroupVersion.TryParse(envelope.ApiVersion, out _))
        {
            throw new FormatException(
                $"Invalid apiVersion '{envelope.ApiVersion}' in Kubernetes protobuf envelope.");
        }

        var actual = KubeProtobufCodec.ApplyKindDefaults(envelope.GroupVersionKind, defaultGvk);

        if (string.Equals(envelope.ContentType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            using var doc = ParseJsonObject(envelope.Raw.Span);
            var jsonGvk = KubeProtobufCodec.ExtractGvkFromJson(doc.RootElement, actual.IsEmpty ? defaultGvk : actual);
            return new KubeProtobufDecodeResult(jsonGvk, envelope.Raw.ToArray(), envelope.ContentEncoding, envelope.ContentType);
        }

        if (!string.IsNullOrEmpty(envelope.ContentType) &&
            !string.Equals(envelope.ContentType, ContentType, StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException(
                $"Unsupported Kubernetes protobuf contentType '{envelope.ContentType}'.");
        }

        ValidateCompleteGvk(actual);
        var messageId = RequireMessageId(actual);

        var buffer = new ArrayBufferWriter<byte>(Math.Max(64, envelope.Raw.Length * 2));
        using (var json = new Utf8JsonWriter(buffer, WriterOptions))
        {
            KubeProtobufCodec.DecodeMessageToJson(
                envelope.Raw.Span,
                messageId,
                json,
                depth,
                topLevelTypeMeta: actual);
        }

        return new KubeProtobufDecodeResult(actual, buffer.WrittenSpan.ToArray(), envelope.ContentEncoding, envelope.ContentType);
    }

    // =========================================================================
    // Typed Native AOT-safe convenience API (via KubeJsonSerializer / JsonTypeInfo<T>)
    // =========================================================================

    /// <summary>
    /// Serializes a typed Kubernetes object to <c>k8s\0</c>-prefixed protobuf bytes using <see cref="KubeJsonSerializer"/> metadata.
    /// </summary>
    public static byte[] Serialize<T>(T value, GroupVersionKind? defaultGvk = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        var jsonUtf8 = JsonSerializer.SerializeToUtf8Bytes(value, KubeJsonSerializer.GetTypeInfo<T>());
        return EncodeFromJson(jsonUtf8, defaultGvk);
    }

    /// <summary>
    /// Serializes a typed Kubernetes object to <c>k8s\0</c>-prefixed protobuf bytes using an explicit AOT <see cref="JsonTypeInfo{T}"/>.
    /// </summary>
    public static byte[] Serialize<T>(T value, JsonTypeInfo<T> typeInfo, GroupVersionKind? defaultGvk = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(typeInfo);
        var jsonUtf8 = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        return EncodeFromJson(jsonUtf8, defaultGvk);
    }

    /// <summary>
    /// Deserializes a <c>k8s\0</c>-prefixed Kubernetes protobuf payload into <typeparamref name="T"/> using <see cref="KubeJsonSerializer"/> metadata.
    /// </summary>
    public static T? Deserialize<T>(ReadOnlySpan<byte> protobufData, GroupVersionKind? defaultGvk = null) =>
        Deserialize<T>(protobufData, out _, defaultGvk);

    /// <summary>
    /// Deserializes a <c>k8s\0</c>-prefixed Kubernetes protobuf payload into <typeparamref name="T"/>, returning the resolved <paramref name="actualGvk"/>.
    /// </summary>
    public static T? Deserialize<T>(ReadOnlySpan<byte> protobufData, out GroupVersionKind actualGvk, GroupVersionKind? defaultGvk = null)
    {
        var decoded = DecodeToJson(protobufData, defaultGvk);
        actualGvk = decoded.GroupVersionKind;
        return JsonSerializer.Deserialize(decoded.JsonUtf8, KubeJsonSerializer.GetTypeInfo<T>());
    }

    /// <summary>
    /// Deserializes a <c>k8s\0</c>-prefixed Kubernetes protobuf payload into <typeparamref name="T"/> using an explicit AOT <see cref="JsonTypeInfo{T}"/>.
    /// </summary>
    public static T? Deserialize<T>(ReadOnlySpan<byte> protobufData, JsonTypeInfo<T> typeInfo, GroupVersionKind? defaultGvk = null) =>
        Deserialize(protobufData, typeInfo, out _, defaultGvk);

    /// <summary>
    /// Deserializes a <c>k8s\0</c>-prefixed Kubernetes protobuf payload into <typeparamref name="T"/> using an explicit AOT <see cref="JsonTypeInfo{T}"/>,
    /// returning the resolved <paramref name="actualGvk"/>.
    /// </summary>
    public static T? Deserialize<T>(
        ReadOnlySpan<byte> protobufData,
        JsonTypeInfo<T> typeInfo,
        out GroupVersionKind actualGvk,
        GroupVersionKind? defaultGvk = null)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        var decoded = DecodeToJson(protobufData, defaultGvk);
        actualGvk = decoded.GroupVersionKind;
        return JsonSerializer.Deserialize(decoded.JsonUtf8, typeInfo);
    }

    // =========================================================================
    // WatchEvent raw frame encoding/decoding (mirrors client-go/rest/watch)
    // =========================================================================

    /// <summary>
    /// Encodes a watch event as a raw <c>meta/v1.WatchEvent</c> protobuf message (without outer <c>k8s\0</c> magic,
    /// matching upstream <c>CodecFactory</c> protobuf <c>StreamSerializer</c>) with a <c>k8s\0</c>-wrapped protobuf nested object.
    /// </summary>
    public static byte[] EncodeWatchEvent(string eventType, ReadOnlySpan<byte> objectJsonUtf8, GroupVersionKind? defaultObjectGvk = null)
    {
        KubeProtobufCodec.ValidateWatchEventType(eventType);
        var nestedPb = EncodeFromJson(objectJsonUtf8, defaultObjectGvk);
        return EncodeWatchEventRaw(eventType, nestedPb);
    }

    /// <summary>
    /// Encodes a watch event as a raw <c>meta/v1.WatchEvent</c> protobuf message containing <paramref name="rawObjectBytes"/> directly.
    /// </summary>
    public static byte[] EncodeWatchEventRaw(string eventType, ReadOnlySpan<byte> rawObjectBytes)
    {
        var buffer = new ArrayBufferWriter<byte>(rawObjectBytes.Length + 32);
        KubeProtobufCodec.EncodeRawWatchEvent(eventType, rawObjectBytes, buffer);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// Decodes a raw <c>meta/v1.WatchEvent</c> protobuf frame (without the 4-byte length prefix) and decodes its nested object
    /// (whether <c>k8s\0</c>-prefixed protobuf or embedded JSON) to UTF-8 JSON bytes.
    /// </summary>
    public static KubeProtobufWatchEvent DecodeWatchEvent(
        ReadOnlySpan<byte> rawWatchEventFrame,
        GroupVersionKind? defaultObjectGvk = null)
    {
        var (eventType, rawObject) = KubeProtobufCodec.DecodeRawWatchEvent(rawWatchEventFrame);
        if (RecognizesData(rawObject))
        {
            var decoded = DecodeToJson(rawObject, defaultObjectGvk);
            return new KubeProtobufWatchEvent(eventType, decoded.GroupVersionKind, decoded.JsonUtf8, rawObject);
        }

        // Upstream embedded decoders can also receive JSON inside WatchEvent.Object.Raw (e.g., for Status or fallback).
        if (LooksLikeJsonObject(rawObject))
        {
            using var doc = ParseJsonObject(rawObject);
            var gvk = KubeProtobufCodec.ExtractGvkFromJson(doc.RootElement, defaultObjectGvk);
            return new KubeProtobufWatchEvent(eventType, gvk, rawObject, rawObject);
        }

        throw new InvalidDataException(
            "Unable to decode WatchEvent nested object: payload is neither k8s\\0 protobuf nor JSON object.");
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static ushort RequireMessageId(GroupVersionKind gvk)
    {
        if (!KubeProtobufSchema.TryGetMessageId(gvk, out var messageId))
        {
            throw new NotSupportedException(
                $"Kubernetes Protobuf serialization is not supported for '{gvk}'. " +
                "Check KubeProtobufSerializer.IsSupported(gvk) and use JSON or CBOR for custom resources and unsupported APIs.");
        }

        return messageId;
    }

    private static void ValidateCompleteGvk(GroupVersionKind gvk)
    {
        if (string.IsNullOrEmpty(gvk.Kind))
        {
            throw new InvalidDataException($"Missing 'kind' in Kubernetes protobuf object metadata ({gvk}).");
        }

        if (string.IsNullOrEmpty(gvk.Version))
        {
            throw new InvalidDataException($"Missing 'apiVersion' version in Kubernetes protobuf object metadata ({gvk}).");
        }
    }

    private static JsonDocument ParseJsonObject(ReadOnlySpan<byte> jsonUtf8)
    {
        if (jsonUtf8.IsEmpty)
        {
            throw new FormatException("Empty JSON input.");
        }

        var reader = new Utf8JsonReader(jsonUtf8);
        var doc = JsonDocument.ParseValue(ref reader);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            var kind = doc.RootElement.ValueKind;
            doc.Dispose();
            throw new FormatException($"Expected JSON object for Kubernetes resource, got {kind}.");
        }

        return doc;
    }

    private static bool LooksLikeJsonObject(ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                continue;
            }

            return b == (byte)'{';
        }

        return false;
    }
}
