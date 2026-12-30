using System.Text;
using System.Text.Json;
using k8s;
using KubeMachinery.Schema;

namespace KubeMachinery.Serialization;

/// <summary>
/// Version-aware codec wrapping an underlying wire encoder and decoder with defaulting,
/// target-version conversion, and nested object encode/decode hooks.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime/serializer/versioning</c>.
/// </summary>
public sealed class VersioningCodec : IKubeSerializer
{
    private readonly Scheme _scheme;
    private readonly IKubeEncoder? _encoder;
    private readonly IKubeDecoder? _decoder;
    private readonly IGroupVersioner? _encodeVersion;
    private readonly IGroupVersioner _decodeVersion;

    public string Identifier { get; }

    public VersioningCodec(
        Scheme scheme,
        IKubeEncoder? encoder,
        IKubeDecoder? decoder,
        IGroupVersioner? encodeVersion,
        IGroupVersioner? decodeVersion)
    {
        ArgumentNullException.ThrowIfNull(scheme);
        _scheme = scheme;
        _encoder = encoder;
        _decoder = decoder;
        _encodeVersion = encodeVersion;
        _decodeVersion = decodeVersion ?? GroupVersioners.Internal;
        Identifier = BuildIdentifier(encodeVersion, encoder);
    }

    public DecodeResult Decode(
        ReadOnlySpan<byte> data,
        GroupVersionKind? defaultGvk = null,
        IKubernetesObject? into = null)
    {
        if (_decoder is null)
        {
            throw new NotSupportedException("Decoding is not allowed for this codec.");
        }

        // If `into` is an UnstructuredObject with a requested GroupVersion, decode into a fresh
        // instance so conversion to `into` is always exercised (matches upstream versioning.go).
        var decodeInto = into;
        if (into is UnstructuredObject unstructuredInto &&
            !unstructuredInto.GroupVersionKind.GroupVersion.IsEmpty)
        {
            decodeInto = new UnstructuredObject();
        }

        List<string>? strictErrors = null;
        IKubernetesObject decodedObj;
        GroupVersionKind actualGvk;
        try
        {
            var result = _decoder.Decode(data, defaultGvk, decodeInto);
            decodedObj = result.Object;
            actualGvk = result.ActualGvk;
        }
        catch (StrictDecodingException strictEx) when (strictEx.DecodedObject is not null)
        {
            decodedObj = strictEx.DecodedObject;
            actualGvk = strictEx.ActualGvk ?? default;
            strictErrors = [.. strictEx.Errors];
        }

        if (decodedObj is INestedObjectDecoder nestedDecoder)
        {
            try
            {
                nestedDecoder.DecodeNestedObjects(new WithoutVersionDecoder(_decoder));
            }
            catch (StrictDecodingException strictEx)
            {
                strictErrors ??= [];
                strictErrors.AddRange(strictEx.Errors);
            }
        }

        // Defaulting runs on the decoded object prior to target conversion.
        _scheme.Default(decodedObj);

        IKubernetesObject finalObj;
        if (into is not null)
        {
            if (ReferenceEquals(into, decodedObj))
            {
                finalObj = into;
            }
            else
            {
                _scheme.Convert(decodedObj, into, _decodeVersion);
                finalObj = into;
            }
        }
        else
        {
            finalObj = _scheme.UnsafeConvertToVersion(decodedObj, _decodeVersion);
        }

        if (strictErrors is { Count: > 0 })
        {
            throw new StrictDecodingException(strictErrors, finalObj, actualGvk);
        }

        return new DecodeResult(finalObj, actualGvk);
    }

    public void Encode(IKubernetesObject obj, Stream destination)
    {
        ArgumentNullException.ThrowIfNull(obj);
        ArgumentNullException.ThrowIfNull(destination);
        if (_encoder is null)
        {
            throw new NotSupportedException("Encoding is not allowed for this codec.");
        }

        if (obj is UnstructuredObject unstructured)
        {
            var objGvk = unstructured.GroupVersionKind;
            if (string.IsNullOrEmpty(objGvk.Version) || _encodeVersion is null)
            {
                _encoder.Encode(obj, destination);
                return;
            }

            if (!_encodeVersion.TryGetTargetGvk([objGvk], out var targetGvk))
            {
                throw SchemeNotRegisteredException.ForTarget(_scheme.Name, objGvk, _encodeVersion);
            }

            if (targetGvk == objGvk)
            {
                _encoder.Encode(obj, destination);
                return;
            }
        }

        var (gvks, isUnversioned) = _scheme.ObjectKinds(obj);
        var originalApiVersion = obj.ApiVersion;
        var originalKind = obj.Kind;
        try
        {
            if (_encodeVersion is null || isUnversioned)
            {
                if (obj is INestedObjectEncoder nestedEncoder)
                {
                    nestedEncoder.EncodeNestedObjects(new WithVersionEncoder(_encoder, _scheme, version: null));
                }

                StampKind(obj, gvks[0]);
                _encoder.Encode(obj, destination);
                return;
            }

            var converted = _scheme.UnsafeConvertToVersion(obj, _encodeVersion);
            if (converted is INestedObjectEncoder nestedOut)
            {
                nestedOut.EncodeNestedObjects(new WithVersionEncoder(_encoder, _scheme, _encodeVersion));
            }

            _encoder.Encode(converted, destination);
        }
        finally
        {
            obj.ApiVersion = originalApiVersion;
            obj.Kind = originalKind;
        }
    }

    internal static void StampKind(IKubernetesObject obj, GroupVersionKind gvk)
    {
        if (string.Equals(gvk.Version, GroupVersion.InternalVersion, StringComparison.Ordinal))
        {
            obj.ApiVersion = string.Empty;
            obj.Kind = string.Empty;
            return;
        }

        obj.ApiVersion = gvk.ApiVersion;
        obj.Kind = gvk.Kind;
    }

    private static string BuildIdentifier(IGroupVersioner? encodeVersion, IKubeEncoder? encoder)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            if (encodeVersion is not null && !string.IsNullOrEmpty(encodeVersion.Identifier))
            {
                writer.WriteString("encodeGV", encodeVersion.Identifier);
            }

            if (encoder is not null && !string.IsNullOrEmpty(encoder.Identifier))
            {
                writer.WriteString("encoder", encoder.Identifier);
            }

            writer.WriteString("name", "versioning");
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}

/// <summary>
/// Encoder wrapper that stamps the object's GVK from the scheme without performing conversion.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime.WithVersionEncoder</c>.
/// </summary>
public sealed class WithVersionEncoder(
    IKubeEncoder encoder,
    Scheme scheme,
    IGroupVersioner? version = null) : IKubeEncoder
{
    private readonly IKubeEncoder _encoder = encoder ?? throw new ArgumentNullException(nameof(encoder));
    private readonly Scheme _scheme = scheme ?? throw new ArgumentNullException(nameof(scheme));

    public string Identifier => _encoder.Identifier;

    public void Encode(IKubernetesObject obj, Stream destination)
    {
        ArgumentNullException.ThrowIfNull(obj);
        ArgumentNullException.ThrowIfNull(destination);

        if (obj is UnstructuredObject)
        {
            _encoder.Encode(obj, destination);
            return;
        }

        var (gvks, isUnversioned) = _scheme.ObjectKinds(obj);
        var originalApiVersion = obj.ApiVersion;
        var originalKind = obj.Kind;
        try
        {
            var chosen = gvks[0];
            if (!isUnversioned && version is not null && version.TryGetTargetGvk(gvks, out var matched))
            {
                for (var i = 0; i < gvks.Count; i++)
                {
                    if (gvks[i] == matched)
                    {
                        chosen = matched;
                        break;
                    }
                }
            }

            VersioningCodec.StampKind(obj, chosen);
            _encoder.Encode(obj, destination);
        }
        finally
        {
            obj.ApiVersion = originalApiVersion;
            obj.Kind = originalKind;
        }
    }
}

/// <summary>
/// Clears the decoded object's type metadata without conversion, preserving the reported wire GVK.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime.WithoutVersionDecoder</c>.
/// </summary>
public sealed class WithoutVersionDecoder(IKubeDecoder decoder) : IKubeDecoder
{
    private readonly IKubeDecoder _decoder = decoder ?? throw new ArgumentNullException(nameof(decoder));

    public DecodeResult Decode(
        ReadOnlySpan<byte> data,
        GroupVersionKind? defaultGvk = null,
        IKubernetesObject? into = null)
    {
        try
        {
            var result = _decoder.Decode(data, defaultGvk, into);
            ClearTypeMeta(result.Object);
            return result;
        }
        catch (StrictDecodingException error) when (error.DecodedObject is not null)
        {
            ClearTypeMeta(error.DecodedObject);
            throw;
        }
    }

    private static void ClearTypeMeta(IKubernetesObject obj)
    {
        obj.ApiVersion = string.Empty;
        obj.Kind = string.Empty;
    }
}
