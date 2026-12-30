using System.Text;
using System.Text.Json;
using k8s;
using k8s.Models;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;

namespace ControllerRuntime.Client;

internal readonly record struct RestResource(GroupVersionKind Gvk, Type ClrType);

/// <summary>Shared negotiation policy for typed, dynamic and discovery requests.</summary>
internal sealed class RestMedia
{
    private static readonly CodecFactory Codecs = new(Scheme.CreateDefault());
    private readonly string? _contentType;
    private readonly string? _accept;
    private readonly bool _disableProtobuf;
    private readonly bool _allowCbor;
    private volatile bool _cborRejected;

    public RestMedia(KubeTransportOptions? options)
    {
        _contentType = string.IsNullOrEmpty(options?.ContentType) ? null : Serializer(options.ContentType).MediaType;
        _accept = options?.AcceptContentTypes;
        _disableProtobuf = options?.DisableProtobuf ?? false;
        _allowCbor = _contentType == KubeMediaTypes.Cbor || _accept?.Split(',').Any(value =>
            MediaTypeNegotiator.ParseMediaType(value).MediaType == KubeMediaTypes.Cbor) == true;
    }

    public (string ContentType, string Accept) ForResource(RestResource? resource)
    {
        if (resource is not { } target)
            return (KubeMediaTypes.Json, KubeMediaTypes.Json);

        var isDynamic = target.ClrType == typeof(UnstructuredObject);
        var contentType = _contentType ??
            (!_disableProtobuf && PrefersProtobuf(target) ? KubeMediaTypes.Protobuf : KubeMediaTypes.Json);

        if ((isDynamic && contentType == KubeMediaTypes.Protobuf) ||
            (_cborRejected && contentType == KubeMediaTypes.Cbor))
            contentType = KubeMediaTypes.Json;

        var accept = _accept;
        if (string.IsNullOrEmpty(accept))
            accept = isDynamic ? contentType : contentType + ", */*";
        return (contentType, accept);
    }

    // apiutil.createRestConfig uses client-go's scheme. The machinery additionally
    // registers extension and aggregation APIs which do not belong to that scheme.
    private static bool PrefersProtobuf(RestResource target) =>
        target.Gvk.Group is not ("apiextensions.k8s.io" or "apiregistration.k8s.io") &&
        Codecs.Scheme.TryGetType(target.Gvk, out var builtin) && builtin == target.ClrType &&
        KubeProtobufSerializer.IsSupported(target.Gvk);

    public void UnsupportedMediaType(string? requestType)
    {
        if (requestType == KubeMediaTypes.Cbor) _cborRejected = true;
    }

    private static SerializerInfo Serializer(string mediaType, bool watch = false)
    {
        if (!Codecs.TryGetSerializer(mediaType, out var info, matchStreamMediaType: watch) ||
            info.MediaType is not (KubeMediaTypes.Protobuf or KubeMediaTypes.Cbor or KubeMediaTypes.Json))
            throw new MediaTypeNegotiationException(mediaType, watch);
        return info;
    }

    public (byte[] Bytes, string MediaType) Encode(IKubernetesObject body, string contentType)
    {
        // A subresource body can have a different GVK and serializer from its parent.
        if (contentType == KubeMediaTypes.Protobuf &&
            (body is UnstructuredObject || (_contentType is null &&
                !KubeProtobufSerializer.IsSupported(body.ApiVersion, body.Kind))))
            contentType = KubeMediaTypes.Json;

        if (contentType == KubeMediaTypes.Json && body is IKubernetesObject<V1ObjectMeta> resource)
        {
            var json = resource is UnstructuredObject u ? u.ToJson() : ResourceJson.Snapshot(resource).ToJsonString();
            return (Encoding.UTF8.GetBytes(json), contentType);
        }
        return (Serializer(contentType).Serializer.EncodeToBytes(body), contentType);
    }

    // Leave ordinary JSON (including responses without a declared media type) on the
    // streaming JSON path. Binary responses use the same wire metadata restoration.
    public SerializerInfo ResponseSerializer(HttpContent content, bool watch = false)
    {
        var mediaType = content.Headers.ContentType?.MediaType;
        if (mediaType is null or "text/plain" or "application/octet-stream")
            mediaType = KubeMediaTypes.Json;
        var info = Serializer(mediaType, watch);
        if (info.MediaType == KubeMediaTypes.Cbor && (!_allowCbor ||
            (watch && !string.Equals(mediaType, KubeMediaTypes.CborSequence, StringComparison.OrdinalIgnoreCase))))
            throw new MediaTypeNegotiationException(mediaType, watch);
        return info;
    }

    public async Task<byte[]> ReadJsonAsync(HttpContent content, CancellationToken token)
    {
        var bytes = await content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        if (bytes.Length == 0) return bytes;
        return ResponseSerializer(content).MediaType switch
        {
            KubeMediaTypes.Protobuf => KubeProtobufSerializer.DecodeToJson(bytes).JsonUtf8,
            KubeMediaTypes.Cbor => KubeCborSerializer.DecodeToJson(bytes),
            _ => bytes
        };
    }

    public async Task<string> ReadErrorAsync(HttpContent content, CancellationToken token)
    {
        try
        {
            return Encoding.UTF8.GetString(await ReadJsonAsync(content, token).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or NotSupportedException or JsonException)
        {
            // An undecodable proxy response must not hide HTTP status or Retry-After.
            return await content.ReadAsStringAsync(token).ConfigureAwait(false);
        }
    }
}
