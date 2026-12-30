using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using KubeMachinery.Schema;

namespace KubeMachinery.Serialization;

/// <summary>
/// Writes length-delimited frames (4-byte big-endian <see cref="uint"/> length prefix followed by frame payload),
/// matching <c>k8s.io/apimachinery/pkg/util/framer.NewLengthDelimitedFrameWriter</c>.
/// </summary>
public static class KubeProtobufFrameWriter
{
    /// <summary>
    /// Writes a single length-delimited frame synchronously to <paramref name="stream"/>.
    /// </summary>
    public static void WriteFrame(Stream stream, ReadOnlySpan<byte> frame)
    {
        ArgumentNullException.ThrowIfNull(stream);
        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(header, checked((uint)frame.Length));
        stream.Write(header);
        if (!frame.IsEmpty)
        {
            stream.Write(frame);
        }
    }

    /// <summary>
    /// Writes a single length-delimited frame asynchronously to <paramref name="stream"/>.
    /// </summary>
    public static async ValueTask WriteFrameAsync(
        Stream stream,
        ReadOnlyMemory<byte> frame,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var header = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(header, checked((uint)frame.Length));
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        if (!frame.IsEmpty)
        {
            await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Reads 4-byte big-endian length-delimited frames from a <see cref="Stream"/>,
/// matching <c>k8s.io/apimachinery/pkg/util/framer.NewLengthDelimitedFrameReader</c>
/// and <c>k8s.io/apimachinery/pkg/runtime/serializer/streaming.NewDecoder</c>.
/// </summary>
public sealed class KubeProtobufFrameReader : IKubeFrameReader, IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly int _maxFrameBytes;
    private readonly bool _leaveOpen;
    private bool _disposed;

    // Standalone readers can resume after an oversized frame. Negotiated watches
    // discard the connection on decode errors, so never wait for an oversized body.
    internal bool DrainOversizedFrames { get; init; } = true;

    public KubeProtobufFrameReader(
        Stream stream,
        int maxFrameBytes = KubeProtobufSerializer.DefaultMaxStreamFrameBytes,
        bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxFrameBytes, 0);
        _stream = stream;
        _maxFrameBytes = maxFrameBytes;
        _leaveOpen = leaveOpen;
    }

    /// <summary>
    /// Reads the next length-delimited frame synchronously.
    /// Returns <see langword="null"/> on clean EOF before the 4-byte length header.
    /// Throws <see cref="EndOfStreamException"/> on a truncated header or body,
    /// and <see cref="InvalidDataException"/> if the frame exceeds <see cref="_maxFrameBytes"/> (draining the oversized frame first).
    /// </summary>
    public byte[]? ReadFrame()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Span<byte> header = stackalloc byte[4];
        var headerRead = ReadExactOrEofSync(_stream, header);
        if (headerRead == 0)
        {
            return null;
        }

        if (headerRead < 4)
        {
            throw new EndOfStreamException($"Truncated protobuf frame length header ({headerRead} of 4 bytes read).");
        }

        var frameLength = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (frameLength > (uint)_maxFrameBytes)
        {
            if (DrainOversizedFrames) DrainExactSync(_stream, frameLength);
            throw new InvalidDataException(
                $"Protobuf stream frame length {frameLength} exceeds maximum allowed size {_maxFrameBytes}.");
        }

        if (frameLength == 0)
        {
            return [];
        }

        var payload = new byte[(int)frameLength];
        _stream.ReadExactly(payload);
        return payload;
    }

    /// <summary>
    /// Reads the next length-delimited frame asynchronously.
    /// Returns <see langword="null"/> on clean EOF before the 4-byte length header.
    /// Throws <see cref="EndOfStreamException"/> on a truncated header or body,
    /// and <see cref="InvalidDataException"/> if the frame exceeds <see cref="_maxFrameBytes"/> (draining the oversized frame first).
    /// </summary>
    public async ValueTask<byte[]?> ReadFrameAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var header = new byte[4];
        var headerRead = await ReadExactOrEofAsync(_stream, header, cancellationToken).ConfigureAwait(false);
        if (headerRead == 0)
        {
            return null;
        }

        if (headerRead < 4)
        {
            throw new EndOfStreamException($"Truncated protobuf frame length header ({headerRead} of 4 bytes read).");
        }

        var frameLength = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (frameLength > (uint)_maxFrameBytes)
        {
            if (DrainOversizedFrames)
                await DrainExactAsync(_stream, frameLength, cancellationToken).ConfigureAwait(false);
            throw new InvalidDataException(
                $"Protobuf stream frame length {frameLength} exceeds maximum allowed size {_maxFrameBytes}.");
        }

        if (frameLength == 0)
        {
            return [];
        }

        var payload = new byte[(int)frameLength];
        await _stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        return payload;
    }

    private static int ReadExactOrEofSync(Stream stream, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = stream.Read(buffer[total..]);
            if (n == 0)
            {
                return total;
            }

            total += n;
        }

        return total;
    }

    private static async ValueTask<int> ReadExactOrEofAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer[total..], cancellationToken).ConfigureAwait(false);
            if (n == 0)
            {
                return total;
            }

            total += n;
        }

        return total;
    }

    private static void DrainExactSync(Stream stream, uint count)
    {
        var scratch = ArrayPool<byte>.Shared.Rent(Math.Min(8192, (int)Math.Min(count, 8192U)));
        try
        {
            var remaining = (long)count;
            while (remaining > 0)
            {
                var toRead = (int)Math.Min(remaining, scratch.Length);
                var n = stream.Read(scratch, 0, toRead);
                if (n == 0)
                {
                    throw new EndOfStreamException(
                        $"Truncated oversized protobuf frame while draining ({remaining} bytes remaining).");
                }

                remaining -= n;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    private static async ValueTask DrainExactAsync(Stream stream, uint count, CancellationToken cancellationToken)
    {
        var scratch = ArrayPool<byte>.Shared.Rent(Math.Min(8192, (int)Math.Min(count, 8192U)));
        try
        {
            var remaining = (long)count;
            while (remaining > 0)
            {
                var toRead = (int)Math.Min(remaining, scratch.Length);
                var n = await stream.ReadAsync(scratch.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                if (n == 0)
                {
                    throw new EndOfStreamException(
                        $"Truncated oversized protobuf frame while draining ({remaining} bytes remaining).");
                }

                remaining -= n;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (!_leaveOpen)
        {
            _stream.Dispose();
        }
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        return _leaveOpen ? ValueTask.CompletedTask : _stream.DisposeAsync();
    }
}

/// <summary>
/// Writes length-delimited Kubernetes Protobuf <c>meta/v1.WatchEvent</c> frames to a stream,
/// matching <c>k8s.io/client-go/rest/watch.Encoder</c> with <c>protobuf.LengthDelimitedFramer</c>.
/// </summary>
public sealed class KubeProtobufWatchWriter
{
    private readonly Stream _stream;

    public KubeProtobufWatchWriter(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _stream = stream;
    }

    public void WriteEvent(string eventType, ReadOnlySpan<byte> objectJsonUtf8, GroupVersionKind? defaultObjectGvk = null)
    {
        var frame = KubeProtobufSerializer.EncodeWatchEvent(eventType, objectJsonUtf8, defaultObjectGvk);
        KubeProtobufFrameWriter.WriteFrame(_stream, frame);
    }

    public ValueTask WriteEventAsync(
        string eventType,
        ReadOnlyMemory<byte> objectJsonUtf8,
        GroupVersionKind? defaultObjectGvk = null,
        CancellationToken cancellationToken = default)
    {
        var frame = KubeProtobufSerializer.EncodeWatchEvent(eventType, objectJsonUtf8.Span, defaultObjectGvk);
        return KubeProtobufFrameWriter.WriteFrameAsync(_stream, frame, cancellationToken);
    }

    public void WriteEventRaw(string eventType, ReadOnlySpan<byte> rawObjectBytes)
    {
        var frame = KubeProtobufSerializer.EncodeWatchEventRaw(eventType, rawObjectBytes);
        KubeProtobufFrameWriter.WriteFrame(_stream, frame);
    }

    public ValueTask WriteEventRawAsync(
        string eventType,
        ReadOnlyMemory<byte> rawObjectBytes,
        CancellationToken cancellationToken = default)
    {
        var frame = KubeProtobufSerializer.EncodeWatchEventRaw(eventType, rawObjectBytes.Span);
        return KubeProtobufFrameWriter.WriteFrameAsync(_stream, frame, cancellationToken);
    }

    public ValueTask WriteObjectAsync<T>(
        string eventType,
        T value,
        GroupVersionKind? defaultObjectGvk = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(value);
        var jsonUtf8 = JsonSerializer.SerializeToUtf8Bytes(value, KubeJsonSerializer.GetTypeInfo<T>());
        return WriteEventAsync(eventType, (ReadOnlyMemory<byte>)jsonUtf8, defaultObjectGvk, cancellationToken);
    }

    public ValueTask WriteObjectAsync<T>(
        string eventType,
        T value,
        JsonTypeInfo<T> typeInfo,
        GroupVersionKind? defaultObjectGvk = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(typeInfo);
        var jsonUtf8 = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        return WriteEventAsync(eventType, (ReadOnlyMemory<byte>)jsonUtf8, defaultObjectGvk, cancellationToken);
    }
}

/// <summary>
/// Reads length-delimited Kubernetes Protobuf <c>meta/v1.WatchEvent</c> frames from a stream
/// and decodes each event's nested object, matching <c>k8s.io/client-go/rest/watch.Decoder</c>.
/// </summary>
public sealed class KubeProtobufWatchReader : IDisposable, IAsyncDisposable
{
    private readonly KubeProtobufFrameReader _frameReader;

    public KubeProtobufWatchReader(
        Stream stream,
        int maxFrameBytes = KubeProtobufSerializer.DefaultMaxStreamFrameBytes,
        bool leaveOpen = false)
    {
        _frameReader = new KubeProtobufFrameReader(stream, maxFrameBytes, leaveOpen);
    }

    /// <summary>
    /// Reads and decodes the next watch event synchronously, returning <see langword="null"/> on clean EOF.
    /// </summary>
    public KubeProtobufWatchEvent? ReadNext(GroupVersionKind? defaultObjectGvk = null)
    {
        var frame = _frameReader.ReadFrame();
        if (frame is null)
        {
            return null;
        }

        return KubeProtobufSerializer.DecodeWatchEvent(frame, defaultObjectGvk);
    }

    /// <summary>
    /// Reads and decodes the next watch event asynchronously, returning <see langword="null"/> on clean EOF.
    /// </summary>
    public async ValueTask<KubeProtobufWatchEvent?> ReadNextAsync(
        GroupVersionKind? defaultObjectGvk = null,
        CancellationToken cancellationToken = default)
    {
        var frame = await _frameReader.ReadFrameAsync(cancellationToken).ConfigureAwait(false);
        if (frame is null)
        {
            return null;
        }

        return KubeProtobufSerializer.DecodeWatchEvent(frame, defaultObjectGvk);
    }

    /// <summary>
    /// Streams all watch events until clean EOF.
    /// </summary>
    public async IAsyncEnumerable<KubeProtobufWatchEvent> ReadAllAsync(
        GroupVersionKind? defaultObjectGvk = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (await ReadNextAsync(defaultObjectGvk, cancellationToken).ConfigureAwait(false) is { } ev)
        {
            yield return ev;
        }
    }

    public void Dispose() => _frameReader.Dispose();

    public ValueTask DisposeAsync() => _frameReader.DisposeAsync();
}
