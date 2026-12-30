using System.Text;
using k8s;
using KubeMachinery.Schema;

namespace KubeMachinery.Serialization;

/// <summary>
/// Canonical Kubernetes wire media types.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime.ContentType*</c>.
/// </summary>
public static class KubeMediaTypes
{
    public const string Json = "application/json";
    public const string Yaml = "application/yaml";
    public const string Cbor = "application/cbor";
    public const string CborSequence = "application/cbor-seq";
    public const string Protobuf = "application/vnd.kubernetes.protobuf";
}

/// <summary>
/// Result of decoding a Kubernetes object along with its resolved wire <see cref="GroupVersionKind"/>.
/// </summary>
public readonly record struct DecodeResult(
    IKubernetesObject Object,
    GroupVersionKind ActualGvk);

/// <summary>
/// Encodes a Kubernetes object to a wire stream.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime.Encoder</c>.
/// </summary>
public interface IKubeEncoder
{
    string Identifier { get; }
    void Encode(IKubernetesObject obj, Stream destination);
}

/// <summary>
/// Decodes a Kubernetes object from raw wire bytes.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime.Decoder</c>.
/// </summary>
public interface IKubeDecoder
{
    DecodeResult Decode(
        ReadOnlySpan<byte> data,
        GroupVersionKind? defaultGvk = null,
        IKubernetesObject? into = null);
}

/// <summary>
/// Combined encoder and decoder for a Kubernetes wire format.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime.Serializer</c> and <c>runtime.Codec</c>.
/// </summary>
public interface IKubeSerializer : IKubeEncoder, IKubeDecoder;

/// <summary>
/// Decoder capable of inspecting leading wire bytes to recognize its format.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime/serializer/recognizer.RecognizingDecoder</c>.
/// </summary>
public interface IRecognizingDecoder : IKubeDecoder
{
    (bool Recognized, bool Unknown) RecognizesData(ReadOnlySpan<byte> peek);
}

/// <summary>
/// Optional contract implemented by objects containing nested objects or raw extensions
/// that participate in versioned encoding. Mirrors <c>runtime.NestedObjectEncoder</c>.
/// </summary>
public interface INestedObjectEncoder
{
    void EncodeNestedObjects(IKubeEncoder encoder);
}

/// <summary>
/// Optional contract implemented by objects containing nested objects or raw extensions
/// that participate in versioned decoding. Mirrors <c>runtime.NestedObjectDecoder</c>.
/// </summary>
public interface INestedObjectDecoder
{
    void DecodeNestedObjects(IKubeDecoder decoder);
}

/// <summary>
/// Reads discrete framed payloads from a stream (such as JSON watch objects, YAML documents,
/// CBOR sequences, or length-delimited frames).
/// </summary>
public interface IKubeFrameReader : IDisposable
{
    /// <summary>
    /// Reads the next complete frame from the underlying stream, or returns <see langword="null"/> at EOF.
    /// </summary>
    byte[]? ReadFrame();

    /// <summary>
    /// Asynchronously reads the next complete frame from the underlying stream, or returns <see langword="null"/> at EOF.
    /// </summary>
    ValueTask<byte[]?> ReadFrameAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Writes discrete framed payloads to a stream.
/// </summary>
public interface IKubeFrameWriter : IDisposable
{
    void WriteFrame(ReadOnlySpan<byte> frame);
    ValueTask WriteFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken = default);
}

/// <summary>
/// Factory for stream frame readers and writers for a serialization format.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime.Framer</c>.
/// </summary>
public interface IKubeFramer
{
    const int DefaultMaxFrameBytes = 16 * 1024 * 1024;

    IKubeFrameReader CreateFrameReader(Stream stream, bool leaveOpen = false);
    IKubeFrameWriter CreateFrameWriter(Stream stream, bool leaveOpen = false);
}

/// <summary>
/// Describes the streaming wire representation for a media type.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime.StreamSerializerInfo</c>.
/// </summary>
public sealed record StreamSerializerInfo(
    IKubeSerializer Serializer,
    IKubeFramer Framer,
    bool EncodesAsText = false,
    string? MediaType = null);

/// <summary>
/// Describes a supported wire format registered in a <see cref="CodecFactory"/>.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime.SerializerInfo</c>.
/// </summary>
public sealed record SerializerInfo(
    string MediaType,
    string MediaTypeType,
    string MediaTypeSubType,
    bool EncodesAsText,
    IKubeSerializer Serializer,
    IKubeSerializer? PrettySerializer = null,
    IKubeSerializer? StrictSerializer = null,
    StreamSerializerInfo? StreamSerializer = null);

/// <summary>
/// Provides supported media types and versioned encoders/decoders for content negotiation.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime.NegotiatedSerializer</c>.
/// </summary>
public interface INegotiatedSerializer
{
    IReadOnlyList<SerializerInfo> SupportedMediaTypes { get; }
    IKubeEncoder EncoderForVersion(IKubeEncoder serializer, IGroupVersioner? version);
    IKubeDecoder DecoderToVersion(IKubeDecoder serializer, IGroupVersioner? version);
}

/// <summary>
/// Turns an HTTP media type (and optional parameters) into a versioned encoder, decoder, or stream decoder.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime.ClientNegotiator</c>.
/// </summary>
public interface IClientNegotiator
{
    IKubeEncoder GetEncoder(string? contentType, IReadOnlyDictionary<string, string>? parameters = null);
    IKubeDecoder GetDecoder(string? contentType, IReadOnlyDictionary<string, string>? parameters = null);
    (IKubeDecoder Decoder, IKubeSerializer StreamSerializer, IKubeFramer Framer) GetStreamDecoder(
        string? contentType,
        IReadOnlyDictionary<string, string>? parameters = null);
}

/// <summary>
/// Raised when no registered serializer matches the requested media type or streaming requirement.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime.NegotiateError</c>.
/// </summary>
public sealed class MediaTypeNegotiationException : NotSupportedException
{
    public string ContentType { get; }
    public bool IsStream { get; }

    public MediaTypeNegotiationException(string contentType, bool isStream = false)
        : base(isStream
            ? $"No stream serializers registered for '{contentType}'."
            : $"No serializers registered for '{contentType}'.")
    {
        ContentType = contentType;
        IsStream = isStream;
    }
}

/// <summary>
/// Convenience helpers for <see cref="IKubeEncoder"/> and <see cref="IKubeDecoder"/>.
/// </summary>
public static class KubeCodecExtensions
{
    public static byte[] EncodeToBytes(this IKubeEncoder encoder, IKubernetesObject obj)
    {
        ArgumentNullException.ThrowIfNull(encoder);
        ArgumentNullException.ThrowIfNull(obj);
        using var stream = new MemoryStream();
        encoder.Encode(obj, stream);
        return stream.ToArray();
    }

    public static string EncodeToString(this IKubeEncoder encoder, IKubernetesObject obj) =>
        Encoding.UTF8.GetString(EncodeToBytes(encoder, obj));

    public static DecodeResult Decode(
        this IKubeDecoder decoder,
        byte[] data,
        GroupVersionKind? defaultGvk = null,
        IKubernetesObject? into = null)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        ArgumentNullException.ThrowIfNull(data);
        return decoder.Decode(data.AsSpan(), defaultGvk, into);
    }

    public static DecodeResult Decode(
        this IKubeDecoder decoder,
        string text,
        GroupVersionKind? defaultGvk = null,
        IKubernetesObject? into = null)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        ArgumentNullException.ThrowIfNull(text);
        return decoder.Decode(Encoding.UTF8.GetBytes(text).AsSpan(), defaultGvk, into);
    }

    public static T Decode<T>(
        this IKubeDecoder decoder,
        ReadOnlySpan<byte> data,
        GroupVersionKind? defaultGvk = null)
        where T : class, IKubernetesObject
    {
        ArgumentNullException.ThrowIfNull(decoder);
        var result = decoder.Decode(data, defaultGvk, into: null);
        if (result.Object is T typed)
        {
            return typed;
        }

        throw new InvalidCastException(
            $"Decoded object ({result.ActualGvk}) has type '{result.Object.GetType().FullName}', expected '{typeof(T).FullName}'.");
    }

    public static void DecodeInto(
        this IKubeDecoder decoder,
        ReadOnlySpan<byte> data,
        IKubernetesObject into,
        GroupVersionKind? defaultGvk = null)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        ArgumentNullException.ThrowIfNull(into);
        var result = decoder.Decode(data, defaultGvk, into);
        if (!ReferenceEquals(result.Object, into))
        {
            throw new InvalidOperationException(
                $"Unable to decode {result.ActualGvk} into '{into.GetType().FullName}'.");
        }
    }
}

/// <summary>
/// Media-type parsing and HTTP <c>Accept</c>/<c>Content-Type</c> negotiation helpers for <see cref="SerializerInfo"/>.
/// Mirrors <c>runtime.SerializerInfoForMediaType</c> and <c>runtime.NewClientNegotiator</c>.
/// </summary>
public static class MediaTypeNegotiator
{
    public static (string MediaType, Dictionary<string, string> Parameters) ParseMediaType(string? headerValue)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(headerValue))
        {
            return (string.Empty, parameters);
        }

        var parts = headerValue.Split(';');
        var mediaType = parts[0].Trim().ToLowerInvariant();
        for (var i = 1; i < parts.Length; i++)
        {
            var part = parts[i].Trim();
            if (part.Length == 0)
            {
                continue;
            }

            var eq = part.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = part[..eq].Trim();
            var value = part[(eq + 1)..].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            {
                value = value[1..^1];
            }

            parameters[key] = value;
        }

        return (mediaType, parameters);
    }

    /// <summary>
    /// Finds the first <see cref="SerializerInfo"/> matching <paramref name="mediaType"/>
    /// (ignoring media-type parameters and case), or matching a stream media type when
    /// <paramref name="matchStreamMediaType"/> is true.
    /// </summary>
    public static bool TryFindSerializerInfo(
        IReadOnlyList<SerializerInfo> supported,
        string? mediaType,
        out SerializerInfo info,
        bool matchStreamMediaType = false)
    {
        ArgumentNullException.ThrowIfNull(supported);
        var (normalized, _) = ParseMediaType(mediaType);

        if (normalized.Length > 0)
        {
            for (var i = 0; i < supported.Count; i++)
            {
                if (string.Equals(supported[i].MediaType, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    info = supported[i];
                    return true;
                }

                if (matchStreamMediaType &&
                    supported[i].StreamSerializer?.MediaType is { Length: > 0 } streamMediaType &&
                    string.Equals(streamMediaType, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    info = supported[i];
                    return true;
                }
            }
        }

        for (var i = 0; i < supported.Count; i++)
        {
            if (string.IsNullOrEmpty(supported[i].MediaType))
            {
                info = supported[i];
                return true;
            }
        }

        info = null!;
        return false;
    }

    /// <summary>
    /// Negotiates the best <see cref="SerializerInfo"/> for an HTTP <c>Accept</c> header value,
    /// respecting RFC 9110 quality factors (<c>q=</c>), wildcards (<c>*/*</c>, <c>application/*</c>),
    /// and media-type parameters (such as <c>pretty=1</c>).
    /// </summary>
    public static bool TryNegotiateAccept(
        IReadOnlyList<SerializerInfo> supported,
        string? acceptHeader,
        out SerializerInfo info,
        out IReadOnlyDictionary<string, string> parameters)
    {
        ArgumentNullException.ThrowIfNull(supported);
        if (supported.Count == 0)
        {
            info = null!;
            parameters = new Dictionary<string, string>();
            return false;
        }

        if (string.IsNullOrWhiteSpace(acceptHeader))
        {
            info = supported[0];
            parameters = new Dictionary<string, string>();
            return true;
        }

        var clauses = new List<(string Type, string SubType, double Quality, int Specificity, int Order, Dictionary<string, string> Params)>();
        var rawClauses = acceptHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < rawClauses.Length; i++)
        {
            var (media, parsedParams) = ParseMediaType(rawClauses[i]);
            if (string.IsNullOrEmpty(media))
            {
                continue;
            }

            var slash = media.IndexOf('/');
            if (slash <= 0 || slash == media.Length - 1)
            {
                continue;
            }

            var type = media[..slash];
            var subType = media[(slash + 1)..];
            var quality = 1.0;
            if (parsedParams.TryGetValue("q", out var qRaw))
            {
                if (!double.TryParse(qRaw, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out quality) ||
                    double.IsNaN(quality) || quality < 0 || quality > 1)
                {
                    continue;
                }
            }

            if (quality <= 0)
            {
                continue;
            }

            var specificity = type == "*" ? 0 : subType == "*" ? 1 : 2;
            clauses.Add((type, subType, quality, specificity, i, parsedParams));
        }

        clauses.Sort(static (a, b) =>
        {
            var q = b.Quality.CompareTo(a.Quality);
            if (q != 0) return q;
            var s = b.Specificity.CompareTo(a.Specificity);
            if (s != 0) return s;
            return a.Order.CompareTo(b.Order);
        });

        foreach (var clause in clauses)
        {
            for (var i = 0; i < supported.Count; i++)
            {
                var candidate = supported[i];
                var typeMatch = clause.Type == "*" ||
                    string.Equals(clause.Type, candidate.MediaTypeType, StringComparison.OrdinalIgnoreCase);
                var subTypeMatch = clause.SubType == "*" ||
                    string.Equals(clause.SubType, candidate.MediaTypeSubType, StringComparison.OrdinalIgnoreCase);
                if (typeMatch && subTypeMatch)
                {
                    info = candidate;
                    parameters = clause.Params;
                    return true;
                }
            }
        }

        info = null!;
        parameters = new Dictionary<string, string>();
        return false;
    }

    public static IClientNegotiator CreateClientNegotiator(
        INegotiatedSerializer serializer,
        IGroupVersioner? encodeVersion,
        IGroupVersioner? decodeVersion = null)
    {
        ArgumentNullException.ThrowIfNull(serializer);
        return new DefaultClientNegotiator(serializer, encodeVersion, decodeVersion);
    }

    private sealed class DefaultClientNegotiator(
        INegotiatedSerializer serializer,
        IGroupVersioner? encodeVersion,
        IGroupVersioner? decodeVersion) : IClientNegotiator
    {
        public IKubeEncoder GetEncoder(string? contentType, IReadOnlyDictionary<string, string>? parameters = null)
        {
            var (info, mergedParams) = Resolve(contentType, parameters, isStream: false);
            var raw = IsEnabled(mergedParams, "pretty") && info.PrettySerializer is not null
                ? info.PrettySerializer
                : info.Serializer;
            return serializer.EncoderForVersion(raw, encodeVersion);
        }

        public IKubeDecoder GetDecoder(string? contentType, IReadOnlyDictionary<string, string>? parameters = null)
        {
            var (info, mergedParams) = Resolve(contentType, parameters, isStream: false);
            var raw = IsEnabled(mergedParams, "strict") && info.StrictSerializer is not null
                ? info.StrictSerializer
                : info.Serializer;
            return serializer.DecoderToVersion(raw, decodeVersion);
        }

        public (IKubeDecoder Decoder, IKubeSerializer StreamSerializer, IKubeFramer Framer) GetStreamDecoder(
            string? contentType,
            IReadOnlyDictionary<string, string>? parameters = null)
        {
            var (info, _) = Resolve(contentType, parameters, isStream: true);
            if (info.StreamSerializer is null)
            {
                throw new MediaTypeNegotiationException(info.MediaType, isStream: true);
            }

            return (
                serializer.DecoderToVersion(info.Serializer, decodeVersion),
                info.StreamSerializer.Serializer,
                info.StreamSerializer.Framer);
        }

        private (SerializerInfo Info, IReadOnlyDictionary<string, string> Parameters) Resolve(
            string? contentType,
            IReadOnlyDictionary<string, string>? explicitParameters,
            bool isStream)
        {
            var (normalized, parsedParams) = ParseMediaType(contentType);
            if (explicitParameters is not null)
            {
                foreach (var (k, v) in explicitParameters)
                {
                    parsedParams[k] = v;
                }
            }

            var supported = serializer.SupportedMediaTypes;
            if (!TryFindSerializerInfo(supported, normalized, out var info, matchStreamMediaType: isStream))
            {
                if (normalized.Length != 0 || supported.Count == 0)
                {
                    throw new MediaTypeNegotiationException(normalized, isStream);
                }

                info = supported[0];
            }

            return (info, parsedParams);
        }

        private static bool IsEnabled(IReadOnlyDictionary<string, string> parameters, string key) =>
            parameters.TryGetValue(key, out var value) &&
            (string.Equals(value, "1", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(value, "true", StringComparison.OrdinalIgnoreCase));
    }
}
