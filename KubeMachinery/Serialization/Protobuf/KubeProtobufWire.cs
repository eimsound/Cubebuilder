using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace KubeMachinery.Serialization;

internal static class ProtoWireType
{
    public const int Varint = 0;
    public const int Fixed64 = 1;
    public const int LengthDelimited = 2;
    public const int StartGroup = 3;
    public const int EndGroup = 4;
    public const int Fixed32 = 5;
}

internal ref struct ProtoWireReader
{
    public const int MaxDepth = 64;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly ReadOnlySpan<byte> _data;
    private int _pos;

    public ProtoWireReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _pos = 0;
    }

    public bool IsEnd => _pos >= _data.Length;

    public bool TryReadTag(out uint fieldNumber, out int wireType)
    {
        if (_pos >= _data.Length)
        {
            fieldNumber = 0;
            wireType = 0;
            return false;
        }

        var tag = ReadVarint64();
        var num = tag >> 3;
        wireType = (int)(tag & 0x7);
        if (num == 0 || num > 0x1FFF_FFFF)
        {
            throw new InvalidDataException($"Invalid protobuf field number {num}.");
        }

        if (wireType == ProtoWireType.EndGroup)
        {
            throw new InvalidDataException("Unexpected protobuf end-group wire type outside group.");
        }

        if (wireType is > ProtoWireType.Fixed32)
        {
            throw new InvalidDataException($"Invalid protobuf wire type {wireType}.");
        }

        fieldNumber = (uint)num;
        return true;
    }

    public ulong ReadVarint64()
    {
        ulong result = 0;
        var shift = 0;
        while (true)
        {
            if (_pos >= _data.Length)
            {
                throw new InvalidDataException("Unexpected end of protobuf data while reading varint.");
            }

            var b = _data[_pos++];
            if (shift == 63 && b > 1)
            {
                throw new InvalidDataException("Protobuf varint overflow.");
            }

            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }

            shift += 7;
            if (shift >= 70)
            {
                throw new InvalidDataException("Protobuf varint exceeds 10 bytes.");
            }
        }
    }

    public int ReadInt32() => unchecked((int)(long)ReadVarint64());

    public long ReadInt64() => unchecked((long)ReadVarint64());

    public bool ReadBool() => ReadVarint64() != 0;

    public double ReadDouble()
    {
        if (_data.Length - _pos < 8)
        {
            throw new InvalidDataException("Unexpected end of protobuf data while reading fixed64.");
        }

        var value = BinaryPrimitives.ReadDoubleLittleEndian(_data.Slice(_pos, 8));
        _pos += 8;
        return value;
    }

    public ReadOnlySpan<byte> ReadLengthDelimited()
    {
        var rawLen = ReadVarint64();
        if (rawLen > int.MaxValue)
        {
            throw new InvalidDataException($"Invalid protobuf length-delimited size {rawLen}.");
        }

        var len = (int)rawLen;
        if (len > _data.Length - _pos)
        {
            throw new InvalidDataException($"Protobuf length-delimited field length {len} exceeds remaining {_data.Length - _pos} bytes.");
        }

        var slice = _data.Slice(_pos, len);
        _pos += len;
        return slice;
    }

    public string ReadString()
    {
        var bytes = ReadLengthDelimited();
        if (bytes.IsEmpty)
        {
            return string.Empty;
        }

        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("Protobuf string field contains invalid UTF-8.", ex);
        }
    }

    public void SkipField(uint fieldNumber, int wireType, int depth)
    {
        if (depth >= MaxDepth)
        {
            throw new InvalidDataException($"Protobuf nesting depth exceeds maximum of {MaxDepth}.");
        }

        switch (wireType)
        {
            case ProtoWireType.Varint:
                _ = ReadVarint64();
                break;

            case ProtoWireType.Fixed64:
                if (_data.Length - _pos < 8)
                {
                    throw new InvalidDataException("Unexpected end of protobuf data while skipping fixed64.");
                }

                _pos += 8;
                break;

            case ProtoWireType.LengthDelimited:
                _ = ReadLengthDelimited();
                break;

            case ProtoWireType.StartGroup:
                SkipGroup(fieldNumber, depth + 1);
                break;

            case ProtoWireType.Fixed32:
                if (_data.Length - _pos < 4)
                {
                    throw new InvalidDataException("Unexpected end of protobuf data while skipping fixed32.");
                }

                _pos += 4;
                break;

            default:
                throw new InvalidDataException($"Invalid protobuf wire type {wireType}.");
        }
    }

    private void SkipGroup(uint startFieldNumber, int depth)
    {
        while (true)
        {
            if (_pos >= _data.Length)
            {
                throw new InvalidDataException("Unexpected end of protobuf data inside group.");
            }

            var tag = ReadVarint64();
            var num = tag >> 3;
            var wt = (int)(tag & 0x7);
            if (num == 0 || num > 0x1FFF_FFFF)
            {
                throw new InvalidDataException($"Invalid protobuf field number {num} inside group.");
            }

            if (wt == ProtoWireType.EndGroup)
            {
                if (num != startFieldNumber)
                {
                    throw new InvalidDataException($"Mismatched protobuf end-group tag {num} (expected {startFieldNumber}).");
                }

                return;
            }

            SkipField((uint)num, wt, depth);
        }
    }
}

internal struct ProtoWireWriter
{
    private readonly IBufferWriter<byte> _output;

    public ProtoWireWriter(IBufferWriter<byte> output)
    {
        _output = output;
    }

    public void WriteRawBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return;
        }

        var span = _output.GetSpan(bytes.Length);
        bytes.CopyTo(span);
        _output.Advance(bytes.Length);
    }

    public void WriteTag(uint fieldNumber, int wireType) =>
        WriteVarint64(((ulong)fieldNumber << 3) | (uint)wireType);

    public void WriteVarint64(ulong value)
    {
        Span<byte> buf = stackalloc byte[10];
        var i = 0;
        while (value >= 0x80)
        {
            buf[i++] = (byte)((value & 0x7F) | 0x80);
            value >>= 7;
        }

        buf[i++] = (byte)value;
        WriteRawBytes(buf[..i]);
    }

    public void WriteInt32Field(uint fieldNumber, int value)
    {
        WriteTag(fieldNumber, ProtoWireType.Varint);
        // Protobuf encodes negative int32 as sign-extended 64-bit two's complement varint.
        WriteVarint64(unchecked((ulong)(long)value));
    }

    public void WriteInt64Field(uint fieldNumber, long value)
    {
        WriteTag(fieldNumber, ProtoWireType.Varint);
        WriteVarint64(unchecked((ulong)value));
    }

    public void WriteBoolField(uint fieldNumber, bool value)
    {
        WriteTag(fieldNumber, ProtoWireType.Varint);
        WriteVarint64(value ? 1UL : 0UL);
    }

    public void WriteDoubleField(uint fieldNumber, double value)
    {
        WriteTag(fieldNumber, ProtoWireType.Fixed64);
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleLittleEndian(buf, value);
        WriteRawBytes(buf);
    }

    public void WriteBytesField(uint fieldNumber, ReadOnlySpan<byte> value)
    {
        WriteTag(fieldNumber, ProtoWireType.LengthDelimited);
        WriteVarint64((ulong)value.Length);
        WriteRawBytes(value);
    }

    public void WriteStringField(uint fieldNumber, string value)
    {
        var byteCount = Encoding.UTF8.GetByteCount(value);
        WriteTag(fieldNumber, ProtoWireType.LengthDelimited);
        WriteVarint64((ulong)byteCount);
        if (byteCount == 0)
        {
            return;
        }

        var span = _output.GetSpan(byteCount);
        Encoding.UTF8.GetBytes(value, span);
        _output.Advance(byteCount);
    }
}
