using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using KubeMachinery.Schema;

namespace KubeMachinery.Serialization;

internal static class KubeProtobufCodec
{
    private const long MinUnixSeconds = -62135596800L; // 0001-01-01T00:00:00Z
    private const long MaxUnixSeconds = 253402300799L; // 9999-12-31T23:59:59Z

    // =========================================================================
    // Envelope (k8s\0 + runtime.Unknown)
    // =========================================================================

    public static KubeProtobufEnvelope DecodeEnvelope(ReadOnlySpan<byte> data)
    {
        var prefix = KubeProtobufSerializer.MagicPrefix;
        if (data.IsEmpty)
        {
            throw new InvalidDataException("Empty protobuf data.");
        }

        if (data.Length < prefix.Length || !data[..prefix.Length].SequenceEqual(prefix))
        {
            throw new InvalidDataException(
                "Provided data does not appear to be a Kubernetes protobuf message (expected k8s\\0 magic prefix).");
        }

        if (data.Length == prefix.Length)
        {
            throw new InvalidDataException("Empty protobuf body after k8s\\0 magic prefix.");
        }

        var body = data[prefix.Length..];
        var reader = new ProtoWireReader(body);
        var apiVersion = string.Empty;
        var kind = string.Empty;
        byte[] raw = [];
        var contentEncoding = string.Empty;
        var contentType = string.Empty;

        while (reader.TryReadTag(out var fieldNum, out var wireType))
        {
            switch (fieldNum)
            {
                case 1:
                    EnsureWireType(wireType, ProtoWireType.LengthDelimited, "Unknown.typeMeta");
                    ReadTypeMeta(reader.ReadLengthDelimited(), ref apiVersion, ref kind);
                    break;
                case 2:
                    EnsureWireType(wireType, ProtoWireType.LengthDelimited, "Unknown.raw");
                    var slice = reader.ReadLengthDelimited();
                    raw = slice.IsEmpty ? [] : slice.ToArray();
                    break;
                case 3:
                    EnsureWireType(wireType, ProtoWireType.LengthDelimited, "Unknown.contentEncoding");
                    contentEncoding = reader.ReadString();
                    break;
                case 4:
                    EnsureWireType(wireType, ProtoWireType.LengthDelimited, "Unknown.contentType");
                    contentType = reader.ReadString();
                    break;
                default:
                    reader.SkipField(fieldNum, wireType, 0);
                    break;
            }
        }

        return new KubeProtobufEnvelope(apiVersion, kind, raw, contentEncoding, contentType);
    }

    public static void EncodeEnvelope(KubeProtobufEnvelope envelope, IBufferWriter<byte> output)
    {
        var writer = new ProtoWireWriter(output);
        writer.WriteRawBytes(KubeProtobufSerializer.MagicPrefix);

        var typeMetaBuf = new ArrayBufferWriter<byte>(64);
        var tmWriter = new ProtoWireWriter(typeMetaBuf);
        if (!string.IsNullOrEmpty(envelope.ApiVersion))
        {
            tmWriter.WriteStringField(1, envelope.ApiVersion);
        }

        if (!string.IsNullOrEmpty(envelope.Kind))
        {
            tmWriter.WriteStringField(2, envelope.Kind);
        }

        writer.WriteBytesField(1, typeMetaBuf.WrittenSpan);
        writer.WriteBytesField(2, envelope.Raw.Span);
        if (!string.IsNullOrEmpty(envelope.ContentEncoding))
        {
            writer.WriteStringField(3, envelope.ContentEncoding);
        }

        if (!string.IsNullOrEmpty(envelope.ContentType))
        {
            writer.WriteStringField(4, envelope.ContentType);
        }
    }

    private static void ReadTypeMeta(ReadOnlySpan<byte> data, ref string apiVersion, ref string kind)
    {
        var reader = new ProtoWireReader(data);
        while (reader.TryReadTag(out var fieldNum, out var wireType))
        {
            switch (fieldNum)
            {
                case 1:
                    EnsureWireType(wireType, ProtoWireType.LengthDelimited, "TypeMeta.apiVersion");
                    apiVersion = reader.ReadString();
                    break;
                case 2:
                    EnsureWireType(wireType, ProtoWireType.LengthDelimited, "TypeMeta.kind");
                    kind = reader.ReadString();
                    break;
                default:
                    reader.SkipField(fieldNum, wireType, 1);
                    break;
            }
        }
    }

    // =========================================================================
    // WatchEvent (raw metav1.WatchEvent)
    // =========================================================================

    public static (string Type, byte[] RawObject) DecodeRawWatchEvent(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            throw new InvalidDataException("Empty protobuf WatchEvent data.");
        }

        var reader = new ProtoWireReader(data);
        var eventType = string.Empty;
        byte[]? rawObject = null;

        while (reader.TryReadTag(out var fieldNum, out var wireType))
        {
            switch (fieldNum)
            {
                case 1:
                    EnsureWireType(wireType, ProtoWireType.LengthDelimited, "WatchEvent.type");
                    eventType = reader.ReadString();
                    break;
                case 2:
                    EnsureWireType(wireType, ProtoWireType.LengthDelimited, "WatchEvent.object");
                    rawObject = ReadRawExtensionBytes(reader.ReadLengthDelimited());
                    break;
                default:
                    reader.SkipField(fieldNum, wireType, 0);
                    break;
            }
        }

        ValidateWatchEventType(eventType);
        if (rawObject is null || rawObject.Length == 0)
        {
            throw new InvalidDataException("WatchEvent is missing nested object payload.");
        }

        return (eventType, rawObject);
    }

    public static void EncodeRawWatchEvent(string eventType, ReadOnlySpan<byte> rawObject, IBufferWriter<byte> output)
    {
        ValidateWatchEventType(eventType);
        if (rawObject.IsEmpty)
        {
            throw new ArgumentException("WatchEvent object payload cannot be empty.", nameof(rawObject));
        }

        var writer = new ProtoWireWriter(output);
        writer.WriteStringField(1, eventType);

        var rawExtBuf = new ArrayBufferWriter<byte>(rawObject.Length + 16);
        var extWriter = new ProtoWireWriter(rawExtBuf);
        extWriter.WriteBytesField(1, rawObject);
        writer.WriteBytesField(2, rawExtBuf.WrittenSpan);
    }

    public static void ValidateWatchEventType(string? eventType)
    {
        if (eventType is not ("ADDED" or "MODIFIED" or "DELETED" or "ERROR" or "BOOKMARK"))
        {
            throw new InvalidDataException($"Invalid Kubernetes watch event type '{eventType}'.");
        }
    }

    // =========================================================================
    // GVK defaulting (exact upstream copyKindDefaults semantics)
    // =========================================================================

    public static GroupVersionKind ApplyKindDefaults(GroupVersionKind actual, GroupVersionKind? defaults)
    {
        if (defaults is not { } def)
        {
            return actual;
        }

        var group = actual.Group;
        var version = actual.Version;
        var kind = actual.Kind;

        if (string.IsNullOrEmpty(kind))
        {
            kind = def.Kind;
        }

        if (string.IsNullOrEmpty(version) && !string.IsNullOrEmpty(def.Version))
        {
            group = def.Group;
            version = def.Version;
        }

        return new GroupVersionKind(group, version, kind);
    }

    public static GroupVersionKind ExtractGvkFromJson(JsonElement root, GroupVersionKind? defaultGvk)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException($"Expected JSON object for Kubernetes resource, got {root.ValueKind}.");
        }

        var apiVersion = string.Empty;
        var kind = string.Empty;
        if (root.TryGetProperty("apiVersion", out var avProp) && avProp.ValueKind == JsonValueKind.String)
        {
            apiVersion = avProp.GetString() ?? string.Empty;
        }

        if (root.TryGetProperty("kind", out var kindProp) && kindProp.ValueKind == JsonValueKind.String)
        {
            kind = kindProp.GetString() ?? string.Empty;
        }

        var parsed = GroupVersion.Parse(apiVersion);
        return ApplyKindDefaults(new GroupVersionKind(parsed.Group, parsed.Version, kind), defaultGvk);
    }

    // =========================================================================
    // JSON -> Protobuf
    // =========================================================================

    public static void EncodeMessageFromJson(JsonElement element, ushort messageId, IBufferWriter<byte> output, int depth)
    {
        if (depth >= ProtoWireReader.MaxDepth)
        {
            throw new InvalidDataException($"Message nesting depth exceeds maximum of {ProtoWireReader.MaxDepth}.");
        }

        ref readonly var msg = ref KubeProtobufSchema.Messages[messageId];
        var writer = new ProtoWireWriter(output);
        if (msg.Special != ProtoSpecialKind.None)
        {
            EncodeSpecialFromJson(element, messageId, msg.Special, ref writer, depth);
            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException($"Expected JSON object for protobuf message #{messageId}, got {element.ValueKind}.");
        }

        EncodeObjectFieldsFromJson(element, msg, ref writer, depth);
    }

    private static void EncodeObjectFieldsFromJson(JsonElement obj, in ProtoMessageDef msg, ref ProtoWireWriter writer, int depth)
    {
        var fields = msg.GetFields();
        for (var i = 0; i < fields.Length; i++)
        {
            ref readonly var field = ref fields[i];
            if (field.IsInline)
            {
                if (HasAnyInlineProperty(obj, field.TargetMessageId))
                {
                    var childBuf = new ArrayBufferWriter<byte>();
                    EncodeMessageFromJson(obj, field.TargetMessageId, childBuf, depth + 1);
                    writer.WriteBytesField(field.Number, childBuf.WrittenSpan);
                }

                continue;
            }

            if (!obj.TryGetProperty(field.JsonName, out var propVal) || propVal.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            if (field.IsMap)
            {
                EncodeMapFieldFromJson(field, propVal, ref writer, depth);
            }
            else if (field.IsRepeated)
            {
                EncodeRepeatedFieldFromJson(field, propVal, ref writer, depth);
            }
            else
            {
                EncodeSingularFieldFromJson(field, propVal, ref writer, depth);
            }
        }
    }

    private static bool HasAnyInlineProperty(JsonElement obj, ushort targetMessageId)
    {
        ref readonly var target = ref KubeProtobufSchema.Messages[targetMessageId];
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Null && target.ContainsJsonProperty(prop.Name))
            {
                return true;
            }
        }

        return false;
    }

    private static void EncodeSingularFieldFromJson(in ProtoFieldDef field, JsonElement value, ref ProtoWireWriter writer, int depth)
    {
        switch (field.Kind)
        {
            case ProtoFieldKind.String:
                if (value.ValueKind != JsonValueKind.String)
                {
                    throw new FormatException($"Expected JSON string for field '{field.JsonName}', got {value.ValueKind}.");
                }

                writer.WriteStringField(field.Number, value.GetString()!);
                break;

            case ProtoFieldKind.Bytes:
                if (value.ValueKind != JsonValueKind.String)
                {
                    throw new FormatException($"Expected base64 JSON string for bytes field '{field.JsonName}', got {value.ValueKind}.");
                }

                writer.WriteBytesField(field.Number, value.GetBytesFromBase64());
                break;

            case ProtoFieldKind.Bool:
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    throw new FormatException($"Expected JSON boolean for field '{field.JsonName}', got {value.ValueKind}.");
                }

                writer.WriteBoolField(field.Number, value.GetBoolean());
                break;

            case ProtoFieldKind.Int32:
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var i32))
                {
                    throw new FormatException($"Expected 32-bit JSON integer for field '{field.JsonName}'.");
                }

                writer.WriteInt32Field(field.Number, i32);
                break;

            case ProtoFieldKind.Int64:
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var i64))
                {
                    throw new FormatException($"Expected 64-bit JSON integer for field '{field.JsonName}'.");
                }

                writer.WriteInt64Field(field.Number, i64);
                break;

            case ProtoFieldKind.Double:
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var dbl) ||
                    double.IsNaN(dbl) || double.IsInfinity(dbl))
                {
                    throw new FormatException($"Expected finite JSON number for field '{field.JsonName}'.");
                }

                writer.WriteDoubleField(field.Number, dbl);
                break;

            case ProtoFieldKind.Message:
                var childBuf = new ArrayBufferWriter<byte>();
                EncodeMessageFromJson(value, field.TargetMessageId, childBuf, depth + 1);
                writer.WriteBytesField(field.Number, childBuf.WrittenSpan);
                break;

            default:
                throw new InvalidOperationException($"Unexpected singular field kind {field.Kind}.");
        }
    }

    private static void EncodeRepeatedFieldFromJson(in ProtoFieldDef field, JsonElement value, ref ProtoWireWriter writer, int depth)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new FormatException($"Expected JSON array for repeated field '{field.JsonName}', got {value.ValueKind}.");
        }

        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Null)
            {
                if (field.Kind == ProtoFieldKind.Message)
                {
                    writer.WriteBytesField(field.Number, ReadOnlySpan<byte>.Empty);
                }

                continue;
            }

            EncodeSingularFieldFromJson(field, item, ref writer, depth);
        }
    }

    private static void EncodeMapFieldFromJson(in ProtoFieldDef field, JsonElement value, ref ProtoWireWriter writer, int depth)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException($"Expected JSON object for map field '{field.JsonName}', got {value.ValueKind}.");
        }

        var entries = new List<(string Key, JsonElement Value)>();
        foreach (var prop in value.EnumerateObject())
        {
            entries.Add((prop.Name, prop.Value));
        }

        if (entries.Count == 0)
        {
            return;
        }

        // Deterministic ordinal key sort matches upstream gogo/protobuf generated marshalers.
        entries.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));

        var entryBuf = new ArrayBufferWriter<byte>();
        var valBuf = field.Kind == ProtoFieldKind.MapStringMessage ? new ArrayBufferWriter<byte>() : null;

        foreach (var (k, v) in entries)
        {
            entryBuf.Clear();
            var entryWriter = new ProtoWireWriter(entryBuf);
            entryWriter.WriteStringField(1, k);

            if (v.ValueKind != JsonValueKind.Null)
            {
                switch (field.Kind)
                {
                    case ProtoFieldKind.MapStringString:
                        if (v.ValueKind != JsonValueKind.String)
                        {
                            throw new FormatException($"Expected JSON string value in map '{field.JsonName}[{k}]', got {v.ValueKind}.");
                        }

                        entryWriter.WriteStringField(2, v.GetString()!);
                        break;

                    case ProtoFieldKind.MapStringBytes:
                        if (v.ValueKind != JsonValueKind.String)
                        {
                            throw new FormatException($"Expected base64 JSON string value in map '{field.JsonName}[{k}]', got {v.ValueKind}.");
                        }

                        entryWriter.WriteBytesField(2, v.GetBytesFromBase64());
                        break;

                    case ProtoFieldKind.MapStringMessage:
                        valBuf!.Clear();
                        EncodeMessageFromJson(v, field.TargetMessageId, valBuf, depth + 1);
                        entryWriter.WriteBytesField(2, valBuf.WrittenSpan);
                        break;
                }
            }

            writer.WriteBytesField(field.Number, entryBuf.WrittenSpan);
        }
    }

    private static void EncodeSpecialFromJson(JsonElement element, ushort messageId, ProtoSpecialKind special, ref ProtoWireWriter writer, int depth)
    {
        switch (special)
        {
            case ProtoSpecialKind.Time:
            case ProtoSpecialKind.MicroTime:
                EncodeTimestampFromJson(element, isMicro: special == ProtoSpecialKind.MicroTime, ref writer);
                break;

            case ProtoSpecialKind.Duration:
                if (element.ValueKind != JsonValueKind.String)
                {
                    throw new FormatException($"Expected JSON string for metav1.Duration, got {element.ValueKind}.");
                }

                var nanos = ParseGoDuration(element.GetString()!);
                writer.WriteInt64Field(1, nanos);
                break;

            case ProtoSpecialKind.Quantity:
                string qText;
                if (element.ValueKind == JsonValueKind.String)
                {
                    qText = element.GetString()!;
                }
                else if (element.ValueKind == JsonValueKind.Number)
                {
                    qText = element.GetRawText();
                }
                else
                {
                    throw new FormatException($"Expected JSON string or number for resource.Quantity, got {element.ValueKind}.");
                }

                writer.WriteStringField(1, qText);
                break;

            case ProtoSpecialKind.IntOrString:
                if (element.ValueKind == JsonValueKind.Number)
                {
                    if (!element.TryGetInt32(out var iv))
                    {
                        throw new FormatException($"IntOrString integer value '{element.GetRawText()}' is outside Int32 range.");
                    }

                    writer.WriteInt64Field(1, 0);
                    writer.WriteInt32Field(2, iv);
                }
                else if (element.ValueKind == JsonValueKind.String)
                {
                    writer.WriteInt64Field(1, 1);
                    writer.WriteStringField(3, element.GetString()!);
                }
                else
                {
                    throw new FormatException($"Expected JSON integer or string for IntOrString, got {element.ValueKind}.");
                }

                break;

            case ProtoSpecialKind.FieldsV1:
            case ProtoSpecialKind.RawExtension:
            case ProtoSpecialKind.ApiExtensionsJson:
                if (element.ValueKind != JsonValueKind.Null)
                {
                    var rawUtf8 = Encoding.UTF8.GetBytes(element.GetRawText());
                    writer.WriteBytesField(1, rawUtf8);
                }

                break;

            case ProtoSpecialKind.StringListWrapper:
                if (element.ValueKind != JsonValueKind.Array)
                {
                    throw new FormatException($"Expected JSON string array for protobuf string list wrapper, got {element.ValueKind}.");
                }

                foreach (var item in element.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                    {
                        throw new FormatException($"Expected JSON string element in string list wrapper, got {item.ValueKind}.");
                    }

                    writer.WriteStringField(1, item.GetString()!);
                }

                break;

            case ProtoSpecialKind.JsonSchemaPropsOrBool:
                EncodeJsonSchemaPropsOrBoolFromJson(element, messageId, ref writer, depth);
                break;

            case ProtoSpecialKind.JsonSchemaPropsOrArray:
                EncodeJsonSchemaPropsOrArrayFromJson(element, messageId, ref writer, depth);
                break;

            case ProtoSpecialKind.JsonSchemaPropsOrStringArray:
                EncodeJsonSchemaPropsOrStringArrayFromJson(element, messageId, ref writer, depth);
                break;

            default:
                throw new InvalidOperationException($"Unsupported ProtoSpecialKind {special}.");
        }
    }

    private static void EncodeJsonSchemaPropsOrBoolFromJson(JsonElement element, ushort messageId, ref ProtoWireWriter writer, int depth)
    {
        if (element.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            writer.WriteBoolField(1, element.GetBoolean());
        }
        else if (element.ValueKind == JsonValueKind.Object)
        {
            var fields = KubeProtobufSchema.Messages[messageId].GetFields();
            var schemaId = FindTargetIdByNumber(fields, 2);
            writer.WriteBoolField(1, true);
            var buf = new ArrayBufferWriter<byte>();
            EncodeMessageFromJson(element, schemaId, buf, depth + 1);
            writer.WriteBytesField(2, buf.WrittenSpan);
        }
        else
        {
            throw new FormatException($"Expected JSON boolean or object for JSONSchemaPropsOrBool, got {element.ValueKind}.");
        }
    }

    private static void EncodeJsonSchemaPropsOrArrayFromJson(JsonElement element, ushort messageId, ref ProtoWireWriter writer, int depth)
    {
        var fields = KubeProtobufSchema.Messages[messageId].GetFields();
        if (element.ValueKind == JsonValueKind.Object)
        {
            var schemaId = FindTargetIdByNumber(fields, 1);
            var buf = new ArrayBufferWriter<byte>();
            EncodeMessageFromJson(element, schemaId, buf, depth + 1);
            writer.WriteBytesField(1, buf.WrittenSpan);
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            var schemaId = FindTargetIdByNumber(fields, 2);
            var buf = new ArrayBufferWriter<byte>();
            foreach (var item in element.EnumerateArray())
            {
                buf.Clear();
                EncodeMessageFromJson(item, schemaId, buf, depth + 1);
                writer.WriteBytesField(2, buf.WrittenSpan);
            }
        }
        else if (element.ValueKind != JsonValueKind.Null)
        {
            throw new FormatException($"Expected JSON object or array for JSONSchemaPropsOrArray, got {element.ValueKind}.");
        }
    }

    private static void EncodeJsonSchemaPropsOrStringArrayFromJson(JsonElement element, ushort messageId, ref ProtoWireWriter writer, int depth)
    {
        var fields = KubeProtobufSchema.Messages[messageId].GetFields();
        if (element.ValueKind == JsonValueKind.Object)
        {
            var schemaId = FindTargetIdByNumber(fields, 1);
            var buf = new ArrayBufferWriter<byte>();
            EncodeMessageFromJson(element, schemaId, buf, depth + 1);
            writer.WriteBytesField(1, buf.WrittenSpan);
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    throw new FormatException($"Expected JSON string in JSONSchemaPropsOrStringArray, got {item.ValueKind}.");
                }

                writer.WriteStringField(2, item.GetString()!);
            }
        }
        else if (element.ValueKind != JsonValueKind.Null)
        {
            throw new FormatException($"Expected JSON object or array for JSONSchemaPropsOrStringArray, got {element.ValueKind}.");
        }
    }

    private static ushort FindTargetIdByNumber(ReadOnlySpan<ProtoFieldDef> fields, ushort number)
    {
        for (var i = 0; i < fields.Length; i++)
        {
            if (fields[i].Number == number)
            {
                return fields[i].TargetMessageId;
            }
        }

        throw new InvalidOperationException($"Missing field #{number} on generated schema message.");
    }

    // =========================================================================
    // Protobuf -> JSON
    // =========================================================================

    public static void DecodeMessageToJson(
        ReadOnlySpan<byte> data,
        ushort messageId,
        Utf8JsonWriter json,
        int depth,
        GroupVersionKind? topLevelTypeMeta = null)
    {
        if (depth >= ProtoWireReader.MaxDepth)
        {
            throw new InvalidDataException($"Protobuf nesting depth exceeds maximum of {ProtoWireReader.MaxDepth}.");
        }

        ref readonly var msg = ref KubeProtobufSchema.Messages[messageId];
        if (msg.Special != ProtoSpecialKind.None)
        {
            DecodeSpecialToJson(data, messageId, msg.Special, json, depth);
            return;
        }

        json.WriteStartObject();
        if (topLevelTypeMeta is { } gvk)
        {
            if (!string.IsNullOrEmpty(gvk.Kind))
            {
                json.WriteString("kind", gvk.Kind);
            }

            if (!string.IsNullOrEmpty(gvk.ApiVersion))
            {
                json.WriteString("apiVersion", gvk.ApiVersion);
            }
        }

        DecodeObjectBodyPropertiesToJson(data, msg, json, depth);
        json.WriteEndObject();
    }

    private sealed class DecodedFieldAccumulator
    {
        public bool HasValue;
        public string? StringVal;
        public byte[]? BytesVal;
        public bool BoolVal;
        public int Int32Val;
        public long Int64Val;
        public double DoubleVal;
        public List<byte[]>? MessageChunks;
        public List<string>? RepeatedStrings;
        public List<byte[]>? RepeatedBytes;
        public List<bool>? RepeatedBools;
        public List<int>? RepeatedInt32s;
        public List<long>? RepeatedInt64s;
        public List<double>? RepeatedDoubles;
        public List<KeyValuePair<string, string>>? MapStringString;
        public Dictionary<string, int>? MapKeyIndex;
        public List<KeyValuePair<string, byte[]>>? MapStringBytes;
        public List<KeyValuePair<string, byte[]>>? MapStringMessage;
    }

    private static void DecodeObjectBodyPropertiesToJson(
        ReadOnlySpan<byte> data,
        in ProtoMessageDef msg,
        Utf8JsonWriter json,
        int depth)
    {
        var fields = msg.GetFields();
        if (fields.Length == 0)
        {
            return;
        }

        var slots = new DecodedFieldAccumulator?[fields.Length];
        var reader = new ProtoWireReader(data);

        while (reader.TryReadTag(out var fieldNum, out var wireType))
        {
            var idx = msg.FindFieldIndexByNumber(fieldNum);
            if (idx < 0)
            {
                reader.SkipField(fieldNum, wireType, depth);
                continue;
            }

            ref readonly var field = ref fields[idx];
            var acc = slots[idx] ??= new DecodedFieldAccumulator();
            acc.HasValue = true;

            if (field.IsMap)
            {
                EnsureWireType(wireType, ProtoWireType.LengthDelimited, field.JsonName);
                ReadMapEntry(reader.ReadLengthDelimited(), field, acc, depth + 1);
            }
            else if (field.IsRepeated)
            {
                ReadRepeatedFieldValue(ref reader, wireType, field, acc);
            }
            else
            {
                ReadSingularFieldValue(ref reader, wireType, field, acc);
            }
        }

        for (var i = 0; i < fields.Length; i++)
        {
            ref readonly var field = ref fields[i];
            var acc = slots[i];
            if (acc is null || !acc.HasValue)
            {
                if (!field.IsInline && field.IsRepeated && !field.OmitEmpty && !field.OmitZero)
                {
                    json.WriteNull(field.JsonName);
                }

                continue;
            }

            if (field.IsInline)
            {
                var merged = MergeMessageChunks(acc.MessageChunks);
                ref readonly var inlineMsg = ref KubeProtobufSchema.Messages[field.TargetMessageId];
                DecodeObjectBodyPropertiesToJson(merged, inlineMsg, json, depth + 1);
                continue;
            }

            if (field.IsMap)
            {
                WriteMapFieldToJson(field, acc, json, depth);
            }
            else if (field.IsRepeated)
            {
                WriteRepeatedFieldToJson(field, acc, json, depth);
            }
            else
            {
                WriteSingularFieldToJson(field, acc, json, depth);
            }
        }
    }

    private static void ReadSingularFieldValue(
        ref ProtoWireReader reader,
        int wireType,
        in ProtoFieldDef field,
        DecodedFieldAccumulator acc)
    {
        switch (field.Kind)
        {
            case ProtoFieldKind.String:
                EnsureWireType(wireType, ProtoWireType.LengthDelimited, field.JsonName);
                acc.StringVal = reader.ReadString();
                break;

            case ProtoFieldKind.Bytes:
                EnsureWireType(wireType, ProtoWireType.LengthDelimited, field.JsonName);
                acc.BytesVal = reader.ReadLengthDelimited().ToArray();
                break;

            case ProtoFieldKind.Bool:
                EnsureWireType(wireType, ProtoWireType.Varint, field.JsonName);
                acc.BoolVal = reader.ReadBool();
                break;

            case ProtoFieldKind.Int32:
                EnsureWireType(wireType, ProtoWireType.Varint, field.JsonName);
                acc.Int32Val = reader.ReadInt32();
                break;

            case ProtoFieldKind.Int64:
                EnsureWireType(wireType, ProtoWireType.Varint, field.JsonName);
                acc.Int64Val = reader.ReadInt64();
                break;

            case ProtoFieldKind.Double:
                EnsureWireType(wireType, ProtoWireType.Fixed64, field.JsonName);
                acc.DoubleVal = reader.ReadDouble();
                break;

            case ProtoFieldKind.Message:
                EnsureWireType(wireType, ProtoWireType.LengthDelimited, field.JsonName);
                (acc.MessageChunks ??= []).Add(reader.ReadLengthDelimited().ToArray());
                break;

            default:
                throw new InvalidOperationException($"Unexpected singular field kind {field.Kind}.");
        }
    }

    private static void ReadRepeatedFieldValue(
        ref ProtoWireReader reader,
        int wireType,
        in ProtoFieldDef field,
        DecodedFieldAccumulator acc)
    {
        switch (field.Kind)
        {
            case ProtoFieldKind.String:
                EnsureWireType(wireType, ProtoWireType.LengthDelimited, field.JsonName);
                (acc.RepeatedStrings ??= []).Add(reader.ReadString());
                break;

            case ProtoFieldKind.Bytes:
                EnsureWireType(wireType, ProtoWireType.LengthDelimited, field.JsonName);
                (acc.RepeatedBytes ??= []).Add(reader.ReadLengthDelimited().ToArray());
                break;

            case ProtoFieldKind.Bool:
                if (wireType == ProtoWireType.LengthDelimited)
                {
                    var packed = new ProtoWireReader(reader.ReadLengthDelimited());
                    var list = acc.RepeatedBools ??= [];
                    while (!packed.IsEnd)
                    {
                        list.Add(packed.ReadBool());
                    }
                }
                else
                {
                    EnsureWireType(wireType, ProtoWireType.Varint, field.JsonName);
                    (acc.RepeatedBools ??= []).Add(reader.ReadBool());
                }

                break;

            case ProtoFieldKind.Int32:
                if (wireType == ProtoWireType.LengthDelimited)
                {
                    var packed = new ProtoWireReader(reader.ReadLengthDelimited());
                    var list = acc.RepeatedInt32s ??= [];
                    while (!packed.IsEnd)
                    {
                        list.Add(packed.ReadInt32());
                    }
                }
                else
                {
                    EnsureWireType(wireType, ProtoWireType.Varint, field.JsonName);
                    (acc.RepeatedInt32s ??= []).Add(reader.ReadInt32());
                }

                break;

            case ProtoFieldKind.Int64:
                if (wireType == ProtoWireType.LengthDelimited)
                {
                    var packed = new ProtoWireReader(reader.ReadLengthDelimited());
                    var list = acc.RepeatedInt64s ??= [];
                    while (!packed.IsEnd)
                    {
                        list.Add(packed.ReadInt64());
                    }
                }
                else
                {
                    EnsureWireType(wireType, ProtoWireType.Varint, field.JsonName);
                    (acc.RepeatedInt64s ??= []).Add(reader.ReadInt64());
                }

                break;

            case ProtoFieldKind.Double:
                if (wireType == ProtoWireType.LengthDelimited)
                {
                    var packed = new ProtoWireReader(reader.ReadLengthDelimited());
                    var list = acc.RepeatedDoubles ??= [];
                    while (!packed.IsEnd)
                    {
                        list.Add(packed.ReadDouble());
                    }
                }
                else
                {
                    EnsureWireType(wireType, ProtoWireType.Fixed64, field.JsonName);
                    (acc.RepeatedDoubles ??= []).Add(reader.ReadDouble());
                }

                break;

            case ProtoFieldKind.Message:
                EnsureWireType(wireType, ProtoWireType.LengthDelimited, field.JsonName);
                (acc.MessageChunks ??= []).Add(reader.ReadLengthDelimited().ToArray());
                break;

            default:
                throw new InvalidOperationException($"Unexpected repeated field kind {field.Kind}.");
        }
    }

    private static void ReadMapEntry(
        ReadOnlySpan<byte> entryBytes,
        in ProtoFieldDef field,
        DecodedFieldAccumulator acc,
        int depth)
    {
        var reader = new ProtoWireReader(entryBytes);
        var key = string.Empty;
        var strVal = string.Empty;
        byte[] bytesVal = [];
        List<byte[]>? msgValChunks = null;

        while (reader.TryReadTag(out var num, out var wt))
        {
            switch (num)
            {
                case 1:
                    EnsureWireType(wt, ProtoWireType.LengthDelimited, $"{field.JsonName}.key");
                    key = reader.ReadString();
                    break;

                case 2:
                    EnsureWireType(wt, ProtoWireType.LengthDelimited, $"{field.JsonName}.value");
                    switch (field.Kind)
                    {
                        case ProtoFieldKind.MapStringString:
                            strVal = reader.ReadString();
                            break;
                        case ProtoFieldKind.MapStringBytes:
                            bytesVal = reader.ReadLengthDelimited().ToArray();
                            break;
                        case ProtoFieldKind.MapStringMessage:
                            (msgValChunks ??= []).Add(reader.ReadLengthDelimited().ToArray());
                            break;
                    }

                    break;

                default:
                    reader.SkipField(num, wt, depth);
                    break;
            }
        }

        acc.MapKeyIndex ??= new Dictionary<string, int>(StringComparer.Ordinal);
        switch (field.Kind)
        {
            case ProtoFieldKind.MapStringString:
                acc.MapStringString ??= [];
                if (acc.MapKeyIndex.TryGetValue(key, out var si))
                {
                    acc.MapStringString[si] = new(key, strVal);
                }
                else
                {
                    acc.MapKeyIndex[key] = acc.MapStringString.Count;
                    acc.MapStringString.Add(new(key, strVal));
                }

                break;

            case ProtoFieldKind.MapStringBytes:
                acc.MapStringBytes ??= [];
                if (acc.MapKeyIndex.TryGetValue(key, out var bi))
                {
                    acc.MapStringBytes[bi] = new(key, bytesVal);
                }
                else
                {
                    acc.MapKeyIndex[key] = acc.MapStringBytes.Count;
                    acc.MapStringBytes.Add(new(key, bytesVal));
                }

                break;

            case ProtoFieldKind.MapStringMessage:
                acc.MapStringMessage ??= [];
                var merged = MergeMessageChunks(msgValChunks);
                if (acc.MapKeyIndex.TryGetValue(key, out var mi))
                {
                    acc.MapStringMessage[mi] = new(key, merged);
                }
                else
                {
                    acc.MapKeyIndex[key] = acc.MapStringMessage.Count;
                    acc.MapStringMessage.Add(new(key, merged));
                }

                break;
        }
    }

    private static void WriteSingularFieldToJson(
        in ProtoFieldDef field,
        DecodedFieldAccumulator acc,
        Utf8JsonWriter json,
        int depth)
    {
        var omitZeroScalar = !field.IsPointer && (field.OmitEmpty || field.OmitZero);

        switch (field.Kind)
        {
            case ProtoFieldKind.String:
                var s = acc.StringVal ?? string.Empty;
                if (omitZeroScalar && s.Length == 0)
                {
                    return;
                }

                json.WriteString(field.JsonName, s);
                break;

            case ProtoFieldKind.Bytes:
                var b = acc.BytesVal ?? [];
                if (omitZeroScalar && b.Length == 0)
                {
                    return;
                }

                json.WriteBase64String(field.JsonName, b);
                break;

            case ProtoFieldKind.Bool:
                if (omitZeroScalar && !acc.BoolVal)
                {
                    return;
                }

                json.WriteBoolean(field.JsonName, acc.BoolVal);
                break;

            case ProtoFieldKind.Int32:
                if (omitZeroScalar && acc.Int32Val == 0)
                {
                    return;
                }

                json.WriteNumber(field.JsonName, acc.Int32Val);
                break;

            case ProtoFieldKind.Int64:
                if (omitZeroScalar && acc.Int64Val == 0)
                {
                    return;
                }

                json.WriteNumber(field.JsonName, acc.Int64Val);
                break;

            case ProtoFieldKind.Double:
                if (double.IsNaN(acc.DoubleVal) || double.IsInfinity(acc.DoubleVal))
                {
                    throw new InvalidDataException($"Non-finite double value in protobuf field '{field.JsonName}'.");
                }

                if (omitZeroScalar && acc.DoubleVal == 0.0)
                {
                    return;
                }

                json.WriteNumber(field.JsonName, acc.DoubleVal);
                break;

            case ProtoFieldKind.Message:
                var merged = MergeMessageChunks(acc.MessageChunks);
                ref readonly var targetMsg = ref KubeProtobufSchema.Messages[field.TargetMessageId];

                // Omit zero Time/MicroTime/Duration/FieldsV1/RawExtension/ApiExtensionsJson/StringListWrapper when Go omits them.
                if (ShouldOmitSpecialMessage(field, targetMsg.Special, merged))
                {
                    return;
                }

                if (!field.IsPointer && field.OmitZero && targetMsg.Special == ProtoSpecialKind.None)
                {
                    // Buffer child JSON to check if all properties were omitted (empty "{}").
                    var probeBuf = new ArrayBufferWriter<byte>();
                    using (var probeWriter = new Utf8JsonWriter(probeBuf))
                    {
                        DecodeMessageToJson(merged, field.TargetMessageId, probeWriter, depth + 1);
                    }

                    if (probeBuf.WrittenSpan.SequenceEqual("{}"u8))
                    {
                        return;
                    }

                    json.WritePropertyName(field.JsonName);
                    json.WriteRawValue(probeBuf.WrittenSpan, skipInputValidation: true);
                    return;
                }

                json.WritePropertyName(field.JsonName);
                DecodeMessageToJson(merged, field.TargetMessageId, json, depth + 1);
                break;
        }
    }

    private static bool ShouldOmitSpecialMessage(in ProtoFieldDef field, ProtoSpecialKind special, ReadOnlySpan<byte> merged)
    {
        if (!merged.IsEmpty)
        {
            return false;
        }

        return special switch
        {
            ProtoSpecialKind.Time or ProtoSpecialKind.MicroTime => !field.IsPointer && field.OmitZero,
            ProtoSpecialKind.FieldsV1 or ProtoSpecialKind.RawExtension or ProtoSpecialKind.ApiExtensionsJson =>
                field.OmitEmpty || field.OmitZero,
            ProtoSpecialKind.StringListWrapper => field.OmitEmpty || field.OmitZero,
            ProtoSpecialKind.Duration => !field.IsPointer && field.OmitZero,
            _ => false,
        };
    }

    private static void WriteRepeatedFieldToJson(
        in ProtoFieldDef field,
        DecodedFieldAccumulator acc,
        Utf8JsonWriter json,
        int depth)
    {
        json.WritePropertyName(field.JsonName);
        json.WriteStartArray();
        switch (field.Kind)
        {
            case ProtoFieldKind.String:
                if (acc.RepeatedStrings is not null)
                {
                    foreach (var item in acc.RepeatedStrings)
                    {
                        json.WriteStringValue(item);
                    }
                }

                break;

            case ProtoFieldKind.Bytes:
                if (acc.RepeatedBytes is not null)
                {
                    foreach (var item in acc.RepeatedBytes)
                    {
                        json.WriteBase64StringValue(item);
                    }
                }

                break;

            case ProtoFieldKind.Bool:
                if (acc.RepeatedBools is not null)
                {
                    foreach (var item in acc.RepeatedBools)
                    {
                        json.WriteBooleanValue(item);
                    }
                }

                break;

            case ProtoFieldKind.Int32:
                if (acc.RepeatedInt32s is not null)
                {
                    foreach (var item in acc.RepeatedInt32s)
                    {
                        json.WriteNumberValue(item);
                    }
                }

                break;

            case ProtoFieldKind.Int64:
                if (acc.RepeatedInt64s is not null)
                {
                    foreach (var item in acc.RepeatedInt64s)
                    {
                        json.WriteNumberValue(item);
                    }
                }

                break;

            case ProtoFieldKind.Double:
                if (acc.RepeatedDoubles is not null)
                {
                    foreach (var item in acc.RepeatedDoubles)
                    {
                        if (double.IsNaN(item) || double.IsInfinity(item))
                        {
                            throw new InvalidDataException($"Non-finite double value in repeated field '{field.JsonName}'.");
                        }

                        json.WriteNumberValue(item);
                    }
                }

                break;

            case ProtoFieldKind.Message:
                if (acc.MessageChunks is not null)
                {
                    foreach (var item in acc.MessageChunks)
                    {
                        DecodeMessageToJson(item, field.TargetMessageId, json, depth + 1);
                    }
                }

                break;
        }

        json.WriteEndArray();
    }

    private static void WriteMapFieldToJson(
        in ProtoFieldDef field,
        DecodedFieldAccumulator acc,
        Utf8JsonWriter json,
        int depth)
    {
        json.WritePropertyName(field.JsonName);
        json.WriteStartObject();
        switch (field.Kind)
        {
            case ProtoFieldKind.MapStringString:
                if (acc.MapStringString is not null)
                {
                    foreach (var kv in acc.MapStringString)
                    {
                        json.WriteString(kv.Key, kv.Value);
                    }
                }

                break;

            case ProtoFieldKind.MapStringBytes:
                if (acc.MapStringBytes is not null)
                {
                    foreach (var kv in acc.MapStringBytes)
                    {
                        json.WriteBase64String(kv.Key, kv.Value);
                    }
                }

                break;

            case ProtoFieldKind.MapStringMessage:
                if (acc.MapStringMessage is not null)
                {
                    foreach (var kv in acc.MapStringMessage)
                    {
                        json.WritePropertyName(kv.Key);
                        DecodeMessageToJson(kv.Value, field.TargetMessageId, json, depth + 1);
                    }
                }

                break;
        }

        json.WriteEndObject();
    }

    // =========================================================================
    // Special Protobuf -> JSON decoders
    // =========================================================================

    private static void DecodeSpecialToJson(
        ReadOnlySpan<byte> data,
        ushort messageId,
        ProtoSpecialKind special,
        Utf8JsonWriter json,
        int depth)
    {
        switch (special)
        {
            case ProtoSpecialKind.Time:
            case ProtoSpecialKind.MicroTime:
                DecodeTimestampToJson(data, isMicro: special == ProtoSpecialKind.MicroTime, json);
                break;

            case ProtoSpecialKind.Duration:
                DecodeDurationToJson(data, json);
                break;

            case ProtoSpecialKind.Quantity:
                DecodeQuantityToJson(data, json);
                break;

            case ProtoSpecialKind.IntOrString:
                DecodeIntOrStringToJson(data, json);
                break;

            case ProtoSpecialKind.FieldsV1:
                DecodeRawJsonBytesToJson(data, defaultJson: "{}"u8, json);
                break;

            case ProtoSpecialKind.ApiExtensionsJson:
                DecodeRawJsonBytesToJson(data, defaultJson: "null"u8, json);
                break;

            case ProtoSpecialKind.RawExtension:
                DecodeRawExtensionToJson(data, json, depth);
                break;

            case ProtoSpecialKind.StringListWrapper:
                DecodeStringListWrapperToJson(data, json);
                break;

            case ProtoSpecialKind.JsonSchemaPropsOrBool:
                DecodeJsonSchemaPropsOrBoolToJson(data, messageId, json, depth);
                break;

            case ProtoSpecialKind.JsonSchemaPropsOrArray:
                DecodeJsonSchemaPropsOrArrayToJson(data, messageId, json, depth);
                break;

            case ProtoSpecialKind.JsonSchemaPropsOrStringArray:
                DecodeJsonSchemaPropsOrStringArrayToJson(data, messageId, json, depth);
                break;

            default:
                throw new InvalidOperationException($"Unsupported ProtoSpecialKind {special}.");
        }
    }

    private static void DecodeTimestampToJson(ReadOnlySpan<byte> data, bool isMicro, Utf8JsonWriter json)
    {
        if (data.IsEmpty)
        {
            json.WriteNullValue();
            return;
        }

        var reader = new ProtoWireReader(data);
        long seconds = 0;
        var nanos = 0;
        while (reader.TryReadTag(out var num, out var wt))
        {
            switch (num)
            {
                case 1:
                    EnsureWireType(wt, ProtoWireType.Varint, "Timestamp.seconds");
                    seconds = reader.ReadInt64();
                    break;
                case 2:
                    EnsureWireType(wt, ProtoWireType.Varint, "Timestamp.nanos");
                    nanos = reader.ReadInt32();
                    break;
                default:
                    reader.SkipField(num, wt, 0);
                    break;
            }
        }

        if (seconds < MinUnixSeconds || seconds > MaxUnixSeconds)
        {
            throw new InvalidDataException($"Timestamp seconds {seconds} out of valid RFC3339 range.");
        }

        if (nanos is < 0 or > 999_999_999)
        {
            throw new InvalidDataException($"Timestamp nanos {nanos} out of valid [0, 999999999] range.");
        }

        // Upstream Time ignores nanos (second precision); MicroTime truncates to microseconds.
        var ticks = DateTimeOffset.UnixEpoch.UtcTicks
            + seconds * TimeSpan.TicksPerSecond
            + (isMicro ? (nanos / 1000) * 10L : 0L);

        var dto = new DateTimeOffset(ticks, TimeSpan.Zero);
        var formatted = isMicro
            ? dto.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture)
            : dto.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        json.WriteStringValue(formatted);
    }

    private static void EncodeTimestampFromJson(JsonElement element, bool isMicro, ref ProtoWireWriter writer)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            throw new FormatException($"Expected RFC3339 string for timestamp, got {element.ValueKind}.");
        }

        var text = element.GetString()!;
        if (text.Length == 0)
        {
            return;
        }

        if (!HasRfc3339TimeZone(text) ||
            !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
        {
            throw new FormatException($"Invalid RFC3339 timestamp '{text}'.");
        }

        if (dto == default)
        {
            return;
        }

        var totalTicks = dto.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks;
        var seconds = Math.DivRem(totalTicks, TimeSpan.TicksPerSecond, out var remTicks);
        if (remTicks < 0)
        {
            seconds--;
            remTicks += TimeSpan.TicksPerSecond;
        }

        writer.WriteInt64Field(1, seconds);
        if (isMicro)
        {
            var nanos = (int)((remTicks / 10) * 1000);
            if (nanos != 0)
            {
                writer.WriteInt32Field(2, nanos);
            }
        }
    }

    private static bool HasRfc3339TimeZone(string text)
    {
        if (text.EndsWith('Z') || text.EndsWith('z'))
        {
            return true;
        }

        // Offset suffix: ±HH:MM (6 chars)
        if (text.Length >= 6)
        {
            var sign = text[^6];
            if ((sign == '+' || sign == '-') && text[^3] == ':')
            {
                return true;
            }
        }

        return false;
    }

    private static void DecodeDurationToJson(ReadOnlySpan<byte> data, Utf8JsonWriter json)
    {
        var reader = new ProtoWireReader(data);
        long nanos = 0;
        while (reader.TryReadTag(out var num, out var wt))
        {
            if (num == 1)
            {
                EnsureWireType(wt, ProtoWireType.Varint, "Duration.duration");
                nanos = reader.ReadInt64();
            }
            else
            {
                reader.SkipField(num, wt, 0);
            }
        }

        json.WriteStringValue(FormatGoDuration(nanos));
    }

    private static void DecodeQuantityToJson(ReadOnlySpan<byte> data, Utf8JsonWriter json)
    {
        var reader = new ProtoWireReader(data);
        string? str = null;
        while (reader.TryReadTag(out var num, out var wt))
        {
            if (num == 1)
            {
                EnsureWireType(wt, ProtoWireType.LengthDelimited, "Quantity.string");
                str = reader.ReadString();
            }
            else
            {
                reader.SkipField(num, wt, 0);
            }
        }

        json.WriteStringValue(string.IsNullOrEmpty(str) ? "0" : str);
    }

    private static void DecodeIntOrStringToJson(ReadOnlySpan<byte> data, Utf8JsonWriter json)
    {
        var reader = new ProtoWireReader(data);
        long type = 0;
        var intVal = 0;
        var strVal = string.Empty;

        while (reader.TryReadTag(out var num, out var wt))
        {
            switch (num)
            {
                case 1:
                    EnsureWireType(wt, ProtoWireType.Varint, "IntOrString.type");
                    type = reader.ReadInt64();
                    break;
                case 2:
                    EnsureWireType(wt, ProtoWireType.Varint, "IntOrString.intVal");
                    intVal = reader.ReadInt32();
                    break;
                case 3:
                    EnsureWireType(wt, ProtoWireType.LengthDelimited, "IntOrString.strVal");
                    strVal = reader.ReadString();
                    break;
                default:
                    reader.SkipField(num, wt, 0);
                    break;
            }
        }

        switch (type)
        {
            case 0:
                json.WriteNumberValue(intVal);
                break;
            case 1:
                json.WriteStringValue(strVal);
                break;
            default:
                throw new InvalidDataException($"Invalid IntOrString.type value {type} (expected 0 or 1).");
        }
    }

    private static byte[] ReadRawExtensionBytes(ReadOnlySpan<byte> data)
    {
        var reader = new ProtoWireReader(data);
        byte[] raw = [];
        while (reader.TryReadTag(out var num, out var wt))
        {
            if (num == 1)
            {
                EnsureWireType(wt, ProtoWireType.LengthDelimited, "RawExtension.raw");
                var slice = reader.ReadLengthDelimited();
                raw = slice.IsEmpty ? [] : slice.ToArray();
            }
            else
            {
                reader.SkipField(num, wt, 0);
            }
        }

        return raw;
    }

    private static void DecodeRawJsonBytesToJson(ReadOnlySpan<byte> data, ReadOnlySpan<byte> defaultJson, Utf8JsonWriter json)
    {
        var raw = ReadRawExtensionBytes(data);
        if (raw.Length == 0)
        {
            json.WriteRawValue(defaultJson, skipInputValidation: true);
            return;
        }

        // Validate JSON syntax before embedding raw value.
        using (JsonDocument.Parse(raw))
        {
        }

        json.WriteRawValue(raw, skipInputValidation: true);
    }

    private static void DecodeRawExtensionToJson(ReadOnlySpan<byte> data, Utf8JsonWriter json, int depth)
    {
        if (depth >= ProtoWireReader.MaxDepth)
        {
            throw new InvalidDataException($"Protobuf nesting depth exceeds maximum of {ProtoWireReader.MaxDepth}.");
        }

        var raw = ReadRawExtensionBytes(data);
        if (raw.Length == 0)
        {
            json.WriteNullValue();
            return;
        }

        if (KubeProtobufSerializer.RecognizesData(raw))
        {
            var decoded = KubeProtobufSerializer.DecodeToJsonInternal(raw, defaultGvk: null, depth + 1);
            json.WriteRawValue(decoded.JsonUtf8, skipInputValidation: true);
            return;
        }

        using (JsonDocument.Parse(raw))
        {
        }

        json.WriteRawValue(raw, skipInputValidation: true);
    }

    private static void DecodeStringListWrapperToJson(ReadOnlySpan<byte> data, Utf8JsonWriter json)
    {
        var reader = new ProtoWireReader(data);
        json.WriteStartArray();
        while (reader.TryReadTag(out var num, out var wt))
        {
            if (num == 1)
            {
                EnsureWireType(wt, ProtoWireType.LengthDelimited, "StringListWrapper.items");
                json.WriteStringValue(reader.ReadString());
            }
            else
            {
                reader.SkipField(num, wt, 0);
            }
        }

        json.WriteEndArray();
    }

    private static void DecodeJsonSchemaPropsOrBoolToJson(ReadOnlySpan<byte> data, ushort messageId, Utf8JsonWriter json, int depth)
    {
        var reader = new ProtoWireReader(data);
        var allows = false;
        List<byte[]>? schemaChunks = null;

        while (reader.TryReadTag(out var num, out var wt))
        {
            switch (num)
            {
                case 1:
                    EnsureWireType(wt, ProtoWireType.Varint, "JSONSchemaPropsOrBool.allows");
                    allows = reader.ReadBool();
                    break;
                case 2:
                    EnsureWireType(wt, ProtoWireType.LengthDelimited, "JSONSchemaPropsOrBool.schema");
                    (schemaChunks ??= []).Add(reader.ReadLengthDelimited().ToArray());
                    break;
                default:
                    reader.SkipField(num, wt, depth);
                    break;
            }
        }

        if (schemaChunks is not null)
        {
            var schemaId = FindTargetIdByNumber(KubeProtobufSchema.Messages[messageId].GetFields(), 2);
            DecodeMessageToJson(MergeMessageChunks(schemaChunks), schemaId, json, depth + 1);
        }
        else
        {
            json.WriteBooleanValue(allows);
        }
    }

    private static void DecodeJsonSchemaPropsOrArrayToJson(ReadOnlySpan<byte> data, ushort messageId, Utf8JsonWriter json, int depth)
    {
        var reader = new ProtoWireReader(data);
        List<byte[]>? schemaChunks = null;
        List<byte[]>? arrayItems = null;

        while (reader.TryReadTag(out var num, out var wt))
        {
            switch (num)
            {
                case 1:
                    EnsureWireType(wt, ProtoWireType.LengthDelimited, "JSONSchemaPropsOrArray.schema");
                    (schemaChunks ??= []).Add(reader.ReadLengthDelimited().ToArray());
                    break;
                case 2:
                    EnsureWireType(wt, ProtoWireType.LengthDelimited, "JSONSchemaPropsOrArray.jSONSchemas");
                    (arrayItems ??= []).Add(reader.ReadLengthDelimited().ToArray());
                    break;
                default:
                    reader.SkipField(num, wt, depth);
                    break;
            }
        }

        var fields = KubeProtobufSchema.Messages[messageId].GetFields();
        if (arrayItems is { Count: > 0 })
        {
            var elemId = FindTargetIdByNumber(fields, 2);
            json.WriteStartArray();
            foreach (var item in arrayItems)
            {
                DecodeMessageToJson(item, elemId, json, depth + 1);
            }

            json.WriteEndArray();
        }
        else if (schemaChunks is not null)
        {
            var schemaId = FindTargetIdByNumber(fields, 1);
            DecodeMessageToJson(MergeMessageChunks(schemaChunks), schemaId, json, depth + 1);
        }
        else
        {
            json.WriteNullValue();
        }
    }

    private static void DecodeJsonSchemaPropsOrStringArrayToJson(ReadOnlySpan<byte> data, ushort messageId, Utf8JsonWriter json, int depth)
    {
        var reader = new ProtoWireReader(data);
        List<byte[]>? schemaChunks = null;
        List<string>? properties = null;

        while (reader.TryReadTag(out var num, out var wt))
        {
            switch (num)
            {
                case 1:
                    EnsureWireType(wt, ProtoWireType.LengthDelimited, "JSONSchemaPropsOrStringArray.schema");
                    (schemaChunks ??= []).Add(reader.ReadLengthDelimited().ToArray());
                    break;
                case 2:
                    EnsureWireType(wt, ProtoWireType.LengthDelimited, "JSONSchemaPropsOrStringArray.property");
                    (properties ??= []).Add(reader.ReadString());
                    break;
                default:
                    reader.SkipField(num, wt, depth);
                    break;
            }
        }

        if (properties is { Count: > 0 })
        {
            json.WriteStartArray();
            foreach (var p in properties)
            {
                json.WriteStringValue(p);
            }

            json.WriteEndArray();
        }
        else if (schemaChunks is not null)
        {
            var schemaId = FindTargetIdByNumber(KubeProtobufSchema.Messages[messageId].GetFields(), 1);
            DecodeMessageToJson(MergeMessageChunks(schemaChunks), schemaId, json, depth + 1);
        }
        else
        {
            json.WriteNullValue();
        }
    }

    // =========================================================================
    // Go time.Duration parsing and formatting
    // =========================================================================

    internal static long ParseGoDuration(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            throw new FormatException("Invalid Go duration: empty string.");
        }

        var s = input.AsSpan();
        var neg = false;
        if (s[0] is '+' or '-')
        {
            neg = s[0] == '-';
            s = s[1..];
        }

        if (s.SequenceEqual("0"))
        {
            return 0;
        }

        if (s.IsEmpty)
        {
            throw new FormatException($"Invalid Go duration '{input}'.");
        }

        ulong total = 0;
        while (!s.IsEmpty)
        {
            if (s[0] != '.' && s[0] is < '0' or > '9')
            {
                throw new FormatException($"Invalid Go duration '{input}'.");
            }

            var hasInt = false;
            ulong intPart = 0;
            while (!s.IsEmpty && s[0] is >= '0' and <= '9')
            {
                hasInt = true;
                var digit = (ulong)(s[0] - '0');
                if (intPart > (ulong.MaxValue - digit) / 10)
                {
                    throw new FormatException($"Go duration overflow in '{input}'.");
                }

                intPart = intPart * 10 + digit;
                s = s[1..];
            }

            var hasFrac = false;
            ulong fracPart = 0;
            double fracScale = 1.0;
            if (!s.IsEmpty && s[0] == '.')
            {
                s = s[1..];
                while (!s.IsEmpty && s[0] is >= '0' and <= '9')
                {
                    hasFrac = true;
                    if (fracPart <= (ulong.MaxValue - 9) / 10)
                    {
                        fracPart = fracPart * 10 + (ulong)(s[0] - '0');
                        fracScale *= 10.0;
                    }

                    s = s[1..];
                }
            }

            if (!hasInt && !hasFrac)
            {
                throw new FormatException($"Invalid Go duration '{input}'.");
            }

            var unitEnd = 0;
            while (unitEnd < s.Length && s[unitEnd] != '.' && s[unitEnd] is < '0' or > '9')
            {
                unitEnd++;
            }

            if (unitEnd == 0)
            {
                throw new FormatException($"Missing unit in Go duration '{input}'.");
            }

            var unitSpan = s[..unitEnd];
            s = s[unitEnd..];

            ulong unitNanos = unitSpan switch
            {
                "ns" => 1UL,
                "us" or "µs" or "μs" => 1_000UL,
                "ms" => 1_000_000UL,
                "s" => 1_000_000_000UL,
                "m" => 60_000_000_000UL,
                "h" => 3_600_000_000_000UL,
                _ => throw new FormatException($"Unknown unit '{unitSpan}' in Go duration '{input}'.")
            };

            if (intPart > (ulong)long.MaxValue / unitNanos)
            {
                throw new FormatException($"Go duration overflow in '{input}'.");
            }

            var v = intPart * unitNanos;
            if (fracPart > 0)
            {
                v += (ulong)(fracPart * (unitNanos / fracScale));
            }

            if (total > ulong.MaxValue - v)
            {
                throw new FormatException($"Go duration overflow in '{input}'.");
            }

            total += v;
        }

        if (neg)
        {
            if (total > (ulong)long.MaxValue + 1UL)
            {
                throw new FormatException($"Go duration overflow in '{input}'.");
            }

            return total == (ulong)long.MaxValue + 1UL ? long.MinValue : -(long)total;
        }

        if (total > (ulong)long.MaxValue)
        {
            throw new FormatException($"Go duration overflow in '{input}'.");
        }

        return (long)total;
    }

    internal static string FormatGoDuration(long nanos)
    {
        if (nanos == 0)
        {
            return "0s";
        }

        var neg = nanos < 0;
        var u = neg ? unchecked((ulong)(-nanos)) : (ulong)nanos;
        var sb = new StringBuilder(32);
        if (neg)
        {
            sb.Append('-');
        }

        if (u < 1_000_000_000UL)
        {
            if (u < 1_000UL)
            {
                sb.Append(u.ToString(CultureInfo.InvariantCulture)).Append("ns");
            }
            else if (u < 1_000_000UL)
            {
                AppendScaledFraction(sb, u, 1_000UL, 3);
                sb.Append("µs");
            }
            else
            {
                AppendScaledFraction(sb, u, 1_000_000UL, 6);
                sb.Append("ms");
            }

            return sb.ToString();
        }

        var totalSeconds = u / 1_000_000_000UL;
        var fracNanos = u % 1_000_000_000UL;
        var hours = totalSeconds / 3600UL;
        var minutes = (totalSeconds % 3600UL) / 60UL;
        var seconds = totalSeconds % 60UL;

        if (hours > 0)
        {
            sb.Append(hours.ToString(CultureInfo.InvariantCulture)).Append('h');
            sb.Append(minutes.ToString(CultureInfo.InvariantCulture)).Append('m');
        }
        else if (minutes > 0)
        {
            sb.Append(minutes.ToString(CultureInfo.InvariantCulture)).Append('m');
        }

        sb.Append(seconds.ToString(CultureInfo.InvariantCulture));
        if (fracNanos > 0)
        {
            var frac = fracNanos.ToString("D9", CultureInfo.InvariantCulture).TrimEnd('0');
            sb.Append('.').Append(frac);
        }

        sb.Append('s');
        return sb.ToString();
    }

    private static void AppendScaledFraction(StringBuilder sb, ulong value, ulong divisor, int digits)
    {
        var whole = value / divisor;
        var rem = value % divisor;
        sb.Append(whole.ToString(CultureInfo.InvariantCulture));
        if (rem > 0)
        {
            var frac = rem.ToString($"D{digits}", CultureInfo.InvariantCulture).TrimEnd('0');
            sb.Append('.').Append(frac);
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static byte[] MergeMessageChunks(List<byte[]>? chunks)
    {
        if (chunks is null || chunks.Count == 0)
        {
            return [];
        }

        if (chunks.Count == 1)
        {
            return chunks[0];
        }

        var total = 0;
        for (var i = 0; i < chunks.Count; i++)
        {
            total += chunks[i].Length;
        }

        var merged = new byte[total];
        var offset = 0;
        for (var i = 0; i < chunks.Count; i++)
        {
            chunks[i].CopyTo(merged, offset);
            offset += chunks[i].Length;
        }

        return merged;
    }

    private static void EnsureWireType(int actual, int expected, string fieldName)
    {
        if (actual != expected)
        {
            throw new InvalidDataException(
                $"Invalid protobuf wire type {actual} for field '{fieldName}' (expected {expected}).");
        }
    }
}
