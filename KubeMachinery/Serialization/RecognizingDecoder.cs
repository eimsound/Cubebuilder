using k8s;
using KubeMachinery.Schema;

namespace KubeMachinery.Serialization;

/// <summary>
/// Attempts multiple decoders by first probing <see cref="IRecognizingDecoder"/> implementations
/// and then falling back to unknown or non-recognizing decoders in registration order.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime/serializer/recognizer.NewDecoder</c>.
/// </summary>
public sealed class RecognizingDecoder : IRecognizingDecoder
{
    private readonly IKubeDecoder[] _decoders;

    public RecognizingDecoder(params IKubeDecoder[] decoders)
        : this((IEnumerable<IKubeDecoder>)decoders)
    {
    }

    public RecognizingDecoder(IEnumerable<IKubeDecoder> decoders)
    {
        ArgumentNullException.ThrowIfNull(decoders);
        _decoders = decoders.Where(static d => d is not null).ToArray();
    }

    public (bool Recognized, bool Unknown) RecognizesData(ReadOnlySpan<byte> peek)
    {
        var anyUnknown = false;
        for (var i = 0; i < _decoders.Length; i++)
        {
            if (_decoders[i] is not IRecognizingDecoder recognizer)
            {
                continue;
            }

            var (recognized, unknown) = recognizer.RecognizesData(peek);
            anyUnknown |= unknown;
            if (recognized)
            {
                return (true, false);
            }
        }

        return (false, anyUnknown);
    }

    public DecodeResult Decode(
        ReadOnlySpan<byte> data,
        GroupVersionKind? defaultGvk = null,
        IKubernetesObject? into = null)
    {
        Exception? lastError = null;
        List<IKubeDecoder>? fallback = null;

        for (var i = 0; i < _decoders.Length; i++)
        {
            var decoder = _decoders[i];
            if (decoder is IRecognizingDecoder recognizer)
            {
                var (recognized, unknown) = recognizer.RecognizesData(data);
                if (unknown)
                {
                    fallback ??= [];
                    fallback.Add(decoder);
                    continue;
                }

                if (!recognized)
                {
                    continue;
                }

                return decoder.Decode(data, defaultGvk, into);
            }

            fallback ??= [];
            fallback.Add(decoder);
        }

        if (fallback is not null)
        {
            for (var i = 0; i < fallback.Count; i++)
            {
                try
                {
                    return fallback[i].Decode(data, defaultGvk, into);
                }
                catch (StrictDecodingException strictEx) when (strictEx.DecodedObject is not null)
                {
                    // The decoder understood the format and decoded the object; surface strict errors.
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }
            }
        }

        throw lastError ?? new FormatException("No serialization format matched the provided data.");
    }
}
