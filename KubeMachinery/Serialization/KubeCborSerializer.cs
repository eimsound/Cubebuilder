using System.Collections;
using System.Formats.Cbor;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using k8s;
using k8s.Models;
using KubeMachinery.Schema;

namespace KubeMachinery.Serialization;

/// <summary>
/// Options controlling <see cref="KubeCborSerializer"/> behavior.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime/serializer/cbor</c> options.
/// </summary>
public readonly record struct KubeCborSerializerOptions(bool Strict = false);

/// <summary>
/// Kubernetes-aligned CBOR serializer built on <see cref="System.Formats.Cbor"/>.
/// Matches upstream <c>k8s.io/apimachinery/pkg/runtime/serializer/cbor</c>:
/// <list type="bullet">
///   <item>Wraps all encoded payloads in Self-Described CBOR Tag 55799 (<c>0xd9 0xd9 0xf7</c>).</item>
///   <item>Produces RFC 8949 Section 4.2.1 deterministic encoding (canonical bytewise-lexical map keys, definite lengths, shortest IEEE-754 floats).</item>
///   <item>Encodes strings and field names as CBOR byte strings; encodes <c>byte[]</c> with Tag 22 (expected base64 encoding).</item>
///   <item>Rejects duplicate map keys, bignum tags (2/3), NaN/Infinity floats, unsupported simple values, and invalid UTF-8 text strings.</item>
/// </list>
/// </summary>
public sealed class KubeCborSerializer : IKubeSerializer, IRecognizingDecoder
{
    internal const int MaxNestingDepth = 1024;
    private const CborTag SelfDescribedCborTag = (CborTag)55799; // RFC 8949 §3.4.6
    private const CborTag ExpectedBase64UrlTag = (CborTag)21;    // RFC 8949 §3.4.5.2
    private const CborTag ExpectedBase64Tag = (CborTag)22;       // RFC 8949 §3.4.5.2
    private const CborTag ExpectedBase16Tag = (CborTag)23;       // RFC 8949 §3.4.5.2
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// RFC 8949 Section 3.4.6 Self-Described CBOR tag (55799) magic prefix (<c>0xd9 0xd9 0xf7</c>).
    /// </summary>
    public static ReadOnlySpan<byte> SelfDescribedCborPrefix => [0xd9, 0xd9, 0xf7];

    private readonly Scheme _scheme;

    public KubeCborSerializerOptions Options { get; }
    public bool IsStrict => Options.Strict;
    public string Identifier { get; }

    public KubeCborSerializer(Scheme scheme, KubeCborSerializerOptions options = default)
    {
        ArgumentNullException.ThrowIfNull(scheme);
        _scheme = scheme;
        Options = options;
        Identifier = options.Strict
            ? "{\"name\":\"cbor\",\"strict\":true,\"transcode\":true}"
            : "{\"name\":\"cbor\",\"strict\":false,\"transcode\":true}";
    }

    public static SerializerInfo CreateSerializerInfo(Scheme scheme)
    {
        ArgumentNullException.ThrowIfNull(scheme);
        var standard = new KubeCborSerializer(scheme, new KubeCborSerializerOptions(Strict: false));
        var strict = new KubeCborSerializer(scheme, new KubeCborSerializerOptions(Strict: true));
        return new SerializerInfo(
            MediaType: KubeMediaTypes.Cbor,
            MediaTypeType: "application",
            MediaTypeSubType: "cbor",
            EncodesAsText: false,
            Serializer: standard,
            PrettySerializer: null,
            StrictSerializer: strict,
            StreamSerializer: new StreamSerializerInfo(
                Serializer: standard,
                Framer: KubeCborFramer.Instance,
                EncodesAsText: false,
                MediaType: KubeMediaTypes.CborSequence));
    }

    public (bool Recognized, bool Unknown) RecognizesData(ReadOnlySpan<byte> peek) =>
        (peek.StartsWith(SelfDescribedCborPrefix), false);

    public void Encode(IKubernetesObject obj, Stream destination)
    {
        ArgumentNullException.ThrowIfNull(obj);
        ArgumentNullException.ThrowIfNull(destination);

        var writer = new CborWriter(
            CborConformanceMode.Canonical,
            convertIndefiniteLengthEncodings: false,
            allowMultipleRootLevelValues: false);

        writer.WriteTag(SelfDescribedCborTag);
        WriteValue(writer, obj, obj.GetType(), depth: 0);

        var encoded = writer.Encode();
        destination.Write(encoded);
    }

    public DecodeResult Decode(
        ReadOnlySpan<byte> data,
        GroupVersionKind? defaultGvk = null,
        IKubernetesObject? into = null)
    {
        if (data.IsEmpty)
        {
            throw new FormatException("CBOR input is empty.");
        }

        var rootNode = DecodeCborToJsonNode(data);

        // Unstructured target path (matches upstream cbor.go: requires both Kind and Version).
        if (into is UnstructuredObject unstructuredInto)
        {
            if (rootNode is not JsonObject rootObj)
            {
                throw new FormatException("Expected a CBOR map when decoding into UnstructuredObject.");
            }

            unstructuredInto.Content = rootObj;
            var actualUnstructured = unstructuredInto.GroupVersionKind;
            if (string.IsNullOrEmpty(actualUnstructured.Kind))
            {
                throw new MissingKindException(Convert.ToHexStringLower(data));
            }
            if (string.IsNullOrEmpty(actualUnstructured.Version))
            {
                throw new MissingVersionException(Convert.ToHexStringLower(data));
            }

            return new DecodeResult(unstructuredInto, actualUnstructured);
        }

        var actual = InterpretCborGvk(rootNode);
        if (defaultGvk is { } defaults)
        {
            actual = KubeJsonYamlSerializer.GvkWithDefaults(actual, defaults);
        }

        if (into is not null)
        {
            // Upstream cbor.go requires `into` (when non-unstructured) to be recognized by ObjectTyper.
            var (intoKinds, _) = _scheme.ObjectKinds(into);
            actual = KubeJsonYamlSerializer.GvkWithDefaults(actual, intoKinds[0]);
        }

        if (string.IsNullOrEmpty(actual.Kind))
        {
            throw new MissingKindException(Convert.ToHexStringLower(data));
        }
        if (string.IsNullOrEmpty(actual.Version))
        {
            throw new MissingVersionException(Convert.ToHexStringLower(data));
        }

        var targetObj = KubeJsonYamlSerializer.UseOrCreateObject(_scheme, actual, into);
        var targetType = targetObj.GetType();

        // Serialize validated JSON DOM once for strict check and AOT-safe deserialization.
        var jsonForStrict = rootNode is null ? "{}" : rootNode.ToJsonString();
        var utf8ForStrict = Encoding.UTF8.GetBytes(jsonForStrict);

        List<string>? strictErrors = null;
        if (Options.Strict)
        {
            var errs = StrictJsonValidator.Validate(
                utf8ForStrict,
                targetType,
                checkDuplicateKeys: false, // Duplicate CBOR map keys are already rejected as fatal errors.
                checkUnknownFields: true);
            if (errs.Count > 0)
            {
                strictErrors = errs;
            }
        }

        // Enforce upstream case-sensitive field matching (FieldNameMatchingCaseSensitive) even in lax mode.
        var filteredNode = rootNode is JsonObject mapObj
            ? FilterCaseSensitiveFields(mapObj, StrictJsonValidator.ResolveObjectTypeInfo(targetType))
            : rootNode;
        var deserializeJson = filteredNode is null ? "{}" : filteredNode.ToJsonString();

        var typeInfo = KubeJsonSerializer.GetTypeInfo(targetType);
        var deserialized = JsonSerializer.Deserialize(deserializeJson, typeInfo) as IKubernetesObject
            ?? throw new FormatException($"Failed to deserialize CBOR payload into '{targetType.FullName}'.");
        KubeJsonYamlSerializer.CopyDecodedIntoTarget(deserialized, targetObj);

        if (strictErrors is { Count: > 0 })
        {
            throw new StrictDecodingException(strictErrors, targetObj, actual);
        }

        return new DecodeResult(targetObj, actual);
    }

    // -------------------------------------------------------------------------
    // AOT-Safe Canonical CBOR Encoding
    // -------------------------------------------------------------------------

    private static void WriteValue(CborWriter writer, object? value, Type? declaredType, int depth)
    {
        if (depth > MaxNestingDepth)
        {
            throw new FormatException($"CBOR encoding exceeded maximum nesting depth of {MaxNestingDepth}.");
        }

        switch (value)
        {
            case null:
                writer.WriteNull();
                return;
            case bool flag:
                writer.WriteBoolean(flag);
                return;
            case string text:
                writer.WriteByteString(Encoding.UTF8.GetBytes(text));
                return;
            case byte[] bytes:
                writer.WriteTag(ExpectedBase64Tag);
                writer.WriteByteString(bytes);
                return;
            case ReadOnlyMemory<byte> memory:
                writer.WriteTag(ExpectedBase64Tag);
                writer.WriteByteString(memory.Span);
                return;
            case sbyte i8:
                writer.WriteInt64(i8);
                return;
            case byte u8:
                writer.WriteInt64(u8);
                return;
            case short i16:
                writer.WriteInt64(i16);
                return;
            case ushort u16:
                writer.WriteInt64(u16);
                return;
            case int i32:
                writer.WriteInt64(i32);
                return;
            case uint u32:
                writer.WriteInt64(u32);
                return;
            case long i64:
                writer.WriteInt64(i64);
                return;
            case ulong u64:
                writer.WriteUInt64(u64);
                return;
            case float f32:
                WriteShortestFloat(writer, f32);
                return;
            case double f64:
                WriteShortestFloat(writer, f64);
                return;
            case decimal dec:
                if (decimal.Truncate(dec) == dec && dec is >= long.MinValue and <= long.MaxValue)
                {
                    writer.WriteInt64((long)dec);
                }
                else
                {
                    WriteShortestFloat(writer, (double)dec);
                }
                return;
            case UnstructuredObject unstructured:
                WriteJsonNode(writer, unstructured.Content, depth + 1);
                return;
            case JsonNode jsonNode:
                WriteJsonNode(writer, jsonNode, depth + 1);
                return;
            case JsonElement jsonElement:
                WriteJsonElement(writer, jsonElement, depth + 1);
                return;
            case V1Status status:
                WriteTypedObject(writer, new StatusWire(
                    status.ApiVersion, status.Kind, status.Metadata, status.Status,
                    status.Message, status.Reason, status.Details, status.Code),
                    StatusJsonContext.Default.StatusWire, depth + 1);
                return;
        }

        var runtimeType = value.GetType();
        JsonTypeInfo typeInfo;
        if (KubeJsonSerializer.TryGetTypeInfo(runtimeType, out var runtimeInfo))
        {
            typeInfo = runtimeInfo;
        }
        else if (declaredType is not null && KubeJsonSerializer.TryGetTypeInfo(declaredType, out var declaredInfo))
        {
            typeInfo = declaredInfo;
        }
        else
        {
            typeInfo = KubeJsonSerializer.GetTypeInfo(runtimeType);
        }
        switch (typeInfo.Kind)
        {
            case JsonTypeInfoKind.Object:
                WriteTypedObject(writer, value, typeInfo, depth + 1);
                return;

            case JsonTypeInfoKind.Dictionary:
                WriteDictionary(writer, value, typeInfo, depth + 1);
                return;

            case JsonTypeInfoKind.Enumerable:
                WriteEnumerable(writer, (IEnumerable)value, typeInfo.ElementType, depth + 1);
                return;

            default:
                var element = JsonSerializer.SerializeToElement(value, typeInfo);
                WriteJsonElement(writer, element, depth + 1);
                return;
        }
    }

    private static void WriteTypedObject(CborWriter writer, object value, JsonTypeInfo typeInfo, int depth)
    {
        var entries = new List<(byte[] KeyBytes, object? Value, Type ValueType)>(typeInfo.Properties.Count);
        var props = typeInfo.Properties;
        for (var i = 0; i < props.Count; i++)
        {
            var prop = props[i];
            if (prop.Get is null)
            {
                continue;
            }

            var propValue = prop.Get(value);
            if (propValue is null)
            {
                continue;
            }

            if (prop.ShouldSerialize is { } shouldSerialize && !shouldSerialize(value, propValue))
            {
                continue;
            }

            entries.Add((Encoding.UTF8.GetBytes(prop.Name), propValue, prop.PropertyType));
        }

        entries.Sort(static (a, b) => CompareByteStringKeys(a.KeyBytes, b.KeyBytes));

        writer.WriteStartMap(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            writer.WriteByteString(entry.KeyBytes);
            WriteValue(writer, entry.Value, entry.ValueType, depth);
        }
        writer.WriteEndMap();
    }

    private static void WriteDictionary(CborWriter writer, object value, JsonTypeInfo typeInfo, int depth)
    {
        var entries = new List<(byte[] KeyBytes, object? Value)>();
        if (value is IDictionary dict)
        {
            foreach (DictionaryEntry pair in dict)
            {
                var key = Convert.ToString(pair.Key, CultureInfo.InvariantCulture) ?? string.Empty;
                entries.Add((Encoding.UTF8.GetBytes(key), pair.Value));
            }
        }
        else if (value is IEnumerable<KeyValuePair<string, string>> strMap)
        {
            foreach (var (k, v) in strMap)
            {
                entries.Add((Encoding.UTF8.GetBytes(k), v));
            }
        }
        else if (value is IEnumerable<KeyValuePair<string, byte[]>> binMap)
        {
            foreach (var (k, v) in binMap)
            {
                entries.Add((Encoding.UTF8.GetBytes(k), v));
            }
        }
        else if (value is IEnumerable<KeyValuePair<string, object?>> objMap)
        {
            foreach (var (k, v) in objMap)
            {
                entries.Add((Encoding.UTF8.GetBytes(k), v));
            }
        }
        else
        {
            var element = JsonSerializer.SerializeToElement(value, typeInfo);
            WriteJsonElement(writer, element, depth);
            return;
        }

        entries.Sort(static (a, b) => CompareByteStringKeys(a.KeyBytes, b.KeyBytes));
        var valueType = typeInfo.ElementType;

        writer.WriteStartMap(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            writer.WriteByteString(entries[i].KeyBytes);
            WriteValue(writer, entries[i].Value, valueType, depth);
        }
        writer.WriteEndMap();
    }

    private static void WriteEnumerable(CborWriter writer, IEnumerable items, Type? elementType, int depth)
    {
        var list = new List<object?>();
        foreach (var item in items)
        {
            list.Add(item);
        }

        writer.WriteStartArray(list.Count);
        for (var i = 0; i < list.Count; i++)
        {
            WriteValue(writer, list[i], elementType, depth);
        }
        writer.WriteEndArray();
    }

    private static void WriteJsonNode(CborWriter writer, JsonNode? node, int depth)
    {
        if (depth > MaxNestingDepth)
        {
            throw new FormatException($"CBOR encoding exceeded maximum nesting depth of {MaxNestingDepth}.");
        }

        switch (node)
        {
            case null:
                writer.WriteNull();
                return;

            case JsonObject obj:
                var entries = new List<(byte[] KeyBytes, JsonNode? Value)>(obj.Count);
                foreach (var (k, v) in obj)
                {
                    entries.Add((Encoding.UTF8.GetBytes(k), v));
                }

                entries.Sort(static (a, b) => CompareByteStringKeys(a.KeyBytes, b.KeyBytes));
                writer.WriteStartMap(entries.Count);
                for (var i = 0; i < entries.Count; i++)
                {
                    writer.WriteByteString(entries[i].KeyBytes);
                    WriteJsonNode(writer, entries[i].Value, depth + 1);
                }
                writer.WriteEndMap();
                return;

            case JsonArray arr:
                writer.WriteStartArray(arr.Count);
                for (var i = 0; i < arr.Count; i++)
                {
                    WriteJsonNode(writer, arr[i], depth + 1);
                }
                writer.WriteEndArray();
                return;

            case JsonValue val:
                if (val.TryGetValue<JsonElement>(out var el))
                {
                    WriteJsonElement(writer, el, depth + 1);
                    return;
                }

                switch (val.GetValueKind())
                {
                    case JsonValueKind.Null:
                        writer.WriteNull();
                        return;
                    case JsonValueKind.True:
                        writer.WriteBoolean(true);
                        return;
                    case JsonValueKind.False:
                        writer.WriteBoolean(false);
                        return;
                    case JsonValueKind.String:
                        var s = val.TryGetValue<string>(out var str)
                            ? str
                            : JsonSerializer.Deserialize(val.ToJsonString(), KubeJsonContext.Default.String)!;
                        writer.WriteByteString(Encoding.UTF8.GetBytes(s));
                        return;
                    case JsonValueKind.Number:
                        if (val.TryGetValue<long>(out var i64))
                        {
                            writer.WriteInt64(i64);
                            return;
                        }
                        if (val.TryGetValue<int>(out var i32))
                        {
                            writer.WriteInt64(i32);
                            return;
                        }
                        if (val.TryGetValue<ulong>(out var u64))
                        {
                            writer.WriteUInt64(u64);
                            return;
                        }
                        if (val.TryGetValue<decimal>(out var dec) &&
                            decimal.Truncate(dec) == dec &&
                            dec is >= long.MinValue and <= long.MaxValue)
                        {
                            writer.WriteInt64((long)dec);
                            return;
                        }
                        if (val.TryGetValue<double>(out var f64))
                        {
                            WriteShortestFloat(writer, f64);
                            return;
                        }
                        if (val.TryGetValue<float>(out var f32))
                        {
                            WriteShortestFloat(writer, f32);
                            return;
                        }
                        using (var doc = JsonDocument.Parse(val.ToJsonString()))
                        {
                            WriteJsonElement(writer, doc.RootElement, depth + 1);
                        }
                        return;
                    default:
                        using (var doc = JsonDocument.Parse(val.ToJsonString()))
                        {
                            WriteJsonElement(writer, doc.RootElement, depth + 1);
                        }
                        return;
                }
        }
    }

    private static void WriteJsonElement(CborWriter writer, JsonElement element, int depth)
    {
        if (depth > MaxNestingDepth)
        {
            throw new FormatException($"CBOR encoding exceeded maximum nesting depth of {MaxNestingDepth}.");
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Null or JsonValueKind.Undefined:
                writer.WriteNull();
                return;
            case JsonValueKind.True:
                writer.WriteBoolean(true);
                return;
            case JsonValueKind.False:
                writer.WriteBoolean(false);
                return;
            case JsonValueKind.String:
                writer.WriteByteString(Encoding.UTF8.GetBytes(element.GetString() ?? string.Empty));
                return;
            case JsonValueKind.Number:
                if (element.TryGetInt64(out var i64))
                {
                    writer.WriteInt64(i64);
                    return;
                }
                if (element.TryGetUInt64(out var u64))
                {
                    writer.WriteUInt64(u64);
                    return;
                }
                WriteShortestFloat(writer, element.GetDouble());
                return;
            case JsonValueKind.Array:
                writer.WriteStartArray(element.GetArrayLength());
                foreach (var item in element.EnumerateArray())
                {
                    WriteJsonElement(writer, item, depth + 1);
                }
                writer.WriteEndArray();
                return;
            case JsonValueKind.Object:
                var entries = new List<(byte[] KeyBytes, JsonElement Value)>();
                foreach (var prop in element.EnumerateObject())
                {
                    entries.Add((Encoding.UTF8.GetBytes(prop.Name), prop.Value));
                }

                entries.Sort(static (a, b) => CompareByteStringKeys(a.KeyBytes, b.KeyBytes));
                writer.WriteStartMap(entries.Count);
                for (var i = 0; i < entries.Count; i++)
                {
                    writer.WriteByteString(entries[i].KeyBytes);
                    WriteJsonElement(writer, entries[i].Value, depth + 1);
                }
                writer.WriteEndMap();
                return;
        }
    }

    /// <summary>
    /// RFC 8949 Section 4.2.1 Core Deterministic Encoding key order for CBOR byte strings:
    /// since the CBOR major-type-2 header encodes length monotonically, shorter byte strings
    /// always precede longer ones, with unsigned bytewise comparison for equal lengths.
    /// </summary>
    private static int CompareByteStringKeys(byte[] a, byte[] b)
    {
        var lenCmp = a.Length.CompareTo(b.Length);
        return lenCmp != 0 ? lenCmp : a.AsSpan().SequenceCompareTo(b.AsSpan());
    }

    private static void WriteShortestFloat(CborWriter writer, double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new FormatException($"Non-finite floating-point value '{value}' cannot be encoded in Kubernetes CBOR.");
        }

        var valueBits = BitConverter.DoubleToInt64Bits(value);
        var half = (Half)value;
        var halfAsDouble = (double)half;
        if (!double.IsNaN(halfAsDouble) && BitConverter.DoubleToInt64Bits(halfAsDouble) == valueBits)
        {
            writer.WriteHalf(half);
            return;
        }

        var single = (float)value;
        var singleAsDouble = (double)single;
        if (!double.IsNaN(singleAsDouble) && BitConverter.DoubleToInt64Bits(singleAsDouble) == valueBits)
        {
            writer.WriteSingle(single);
            return;
        }

        writer.WriteDouble(value);
    }

    // -------------------------------------------------------------------------
    // Upstream-Parity CBOR Decoding
    // -------------------------------------------------------------------------

    /// <summary>Transcodes one CBOR item, including a watch envelope without type metadata.</summary>
    public static byte[] DecodeToJson(ReadOnlySpan<byte> data) =>
        JsonSerializer.SerializeToUtf8Bytes(DecodeCborToJsonNode(data), KubeJsonSerializer.GetTypeInfo<JsonNode?>());

    private static JsonNode? DecodeCborToJsonNode(ReadOnlySpan<byte> data)
    {
        try
        {
            var reader = new CborReader(
                data.ToArray(),
                CborConformanceMode.Lax,
                allowMultipleRootLevelValues: false);

            var node = ReadCborNode(reader, depth: 0);
            if (reader.BytesRemaining != 0)
            {
                throw new FormatException($"Extraneous trailing data ({reader.BytesRemaining} bytes) after CBOR item.");
            }

            return node;
        }
        catch (CborContentException ex)
        {
            throw new FormatException($"Invalid CBOR payload: {ex.Message}", ex);
        }
        catch (DecoderFallbackException ex)
        {
            throw new FormatException($"Invalid UTF-8 in CBOR string: {ex.Message}", ex);
        }
        catch (OverflowException ex)
        {
            throw new FormatException($"CBOR integer overflows signed 64-bit integer: {ex.Message}", ex);
        }
    }

    private static JsonNode? ReadCborNode(CborReader reader, int depth)
    {
        if (depth > MaxNestingDepth)
        {
            throw new FormatException($"CBOR nesting exceeds maximum depth of {MaxNestingDepth}.");
        }

        // Unwrap tags while enforcing Kubernetes CBOR tag semantics.
        while (reader.PeekState() == CborReaderState.Tag)
        {
            var tag = reader.ReadTag();
            switch (tag)
            {
                case SelfDescribedCborTag:
                    continue;

                case CborTag.UnsignedBigNum or CborTag.NegativeBigNum:
                    throw new FormatException($"CBOR bignum tag {(ulong)tag} is forbidden in Kubernetes CBOR.");

                case CborTag.DateTimeString:
                    return JsonValue.Create(ReadStringFromTextOrByteString(reader));

                case CborTag.UnixTimeSeconds:
                    return JsonValue.Create(ReadUnixEpochTagAsRfc3339(reader));

                case ExpectedBase64UrlTag:
                    if (IsByteStringState(reader.PeekState()))
                    {
                        var raw = ReadAnyByteString(reader);
                        var b64Url = Convert.ToBase64String(raw).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                        return JsonValue.Create(b64Url);
                    }
                    continue;

                case ExpectedBase64Tag:
                    if (IsByteStringState(reader.PeekState()))
                    {
                        var raw = ReadAnyByteString(reader);
                        return JsonValue.Create(Convert.ToBase64String(raw));
                    }
                    continue;

                case ExpectedBase16Tag:
                    if (IsByteStringState(reader.PeekState()))
                    {
                        var raw = ReadAnyByteString(reader);
                        return JsonValue.Create(Convert.ToHexStringLower(raw));
                    }
                    continue;

                default:
                    // UnrecognizedTagContentToAny: unwrap tag and decode enclosed content.
                    continue;
            }
        }

        switch (reader.PeekState())
        {
            case CborReaderState.UnsignedInteger:
                var unsigned = reader.ReadUInt64();
                if (unsigned > long.MaxValue)
                {
                    throw new FormatException(
                        $"CBOR unsigned integer {unsigned} overflows signed 64-bit integer.");
                }
                return JsonValue.Create((long)unsigned);

            case CborReaderState.NegativeInteger:
                return JsonValue.Create(reader.ReadInt64());

            case CborReaderState.HalfPrecisionFloat:
                var halfVal = (double)reader.ReadHalf();
                EnsureFiniteFloat(halfVal);
                return JsonValue.Create(halfVal);

            case CborReaderState.SinglePrecisionFloat:
                var singleVal = (double)reader.ReadSingle();
                EnsureFiniteFloat(singleVal);
                return JsonValue.Create(singleVal);

            case CborReaderState.DoublePrecisionFloat:
                var doubleVal = reader.ReadDouble();
                EnsureFiniteFloat(doubleVal);
                return JsonValue.Create(doubleVal);

            case CborReaderState.Boolean:
                return JsonValue.Create(reader.ReadBoolean());

            case CborReaderState.Null:
                reader.ReadNull();
                return null;

            case CborReaderState.SimpleValue:
                var sv = reader.ReadSimpleValue();
                throw new FormatException($"CBOR simple value {(byte)sv} is forbidden in Kubernetes CBOR.");

            case CborReaderState.TextString or CborReaderState.StartIndefiniteLengthTextString:
                return JsonValue.Create(ReadAnyTextString(reader));

            case CborReaderState.ByteString or CborReaderState.StartIndefiniteLengthByteString:
                var bytes = ReadAnyByteString(reader);
                return JsonValue.Create(StrictUtf8.GetString(bytes));

            case CborReaderState.StartArray:
                var arrayLen = reader.ReadStartArray();
                var arr = new JsonArray();
                if (arrayLen is { } definiteArrayLen)
                {
                    for (var i = 0; i < definiteArrayLen; i++)
                    {
                        arr.Add(ReadCborNode(reader, depth + 1));
                    }
                }
                else
                {
                    while (reader.PeekState() != CborReaderState.EndArray)
                    {
                        arr.Add(ReadCborNode(reader, depth + 1));
                    }
                }
                reader.ReadEndArray();
                return arr;

            case CborReaderState.StartMap:
                var mapLen = reader.ReadStartMap();
                var map = new JsonObject();
                var seenKeys = new HashSet<string>(StringComparer.Ordinal);
                if (mapLen is { } definiteMapLen)
                {
                    for (var i = 0; i < definiteMapLen; i++)
                    {
                        ReadMapEntry(reader, map, seenKeys, depth + 1);
                    }
                }
                else
                {
                    while (reader.PeekState() != CborReaderState.EndMap)
                    {
                        ReadMapEntry(reader, map, seenKeys, depth + 1);
                    }
                }
                reader.ReadEndMap();
                return map;

            default:
                throw new FormatException($"Unexpected CBOR reader state: {reader.PeekState()}.");
        }
    }

    private static void ReadMapEntry(CborReader reader, JsonObject map, HashSet<string> seenKeys, int depth)
    {
        var key = ReadStringFromTextOrByteString(reader);
        if (!seenKeys.Add(key))
        {
            throw new FormatException($"Duplicate CBOR map key \"{key}\".");
        }

        map[key] = ReadCborNode(reader, depth);
    }

    private static bool IsByteStringState(CborReaderState state) =>
        state is CborReaderState.ByteString or CborReaderState.StartIndefiniteLengthByteString;

    private static string ReadStringFromTextOrByteString(CborReader reader)
    {
        return reader.PeekState() switch
        {
            CborReaderState.TextString or CborReaderState.StartIndefiniteLengthTextString => ReadAnyTextString(reader),
            CborReaderState.ByteString or CborReaderState.StartIndefiniteLengthByteString => StrictUtf8.GetString(ReadAnyByteString(reader)),
            var other => throw new FormatException($"Expected CBOR text or byte string, got {other}.")
        };
    }

    private static string ReadAnyTextString(CborReader reader)
    {
        if (reader.PeekState() == CborReaderState.TextString)
        {
            return StrictUtf8.GetString(reader.ReadDefiniteLengthTextStringBytes().Span);
        }

        reader.ReadStartIndefiniteLengthTextString();
        var sb = new StringBuilder();
        while (reader.PeekState() != CborReaderState.EndIndefiniteLengthTextString)
        {
            sb.Append(StrictUtf8.GetString(reader.ReadDefiniteLengthTextStringBytes().Span));
        }
        reader.ReadEndIndefiniteLengthTextString();
        return sb.ToString();
    }

    private static byte[] ReadAnyByteString(CborReader reader)
    {
        if (reader.PeekState() == CborReaderState.ByteString)
        {
            return reader.ReadByteString();
        }

        reader.ReadStartIndefiniteLengthByteString();
        using var ms = new MemoryStream();
        while (reader.PeekState() != CborReaderState.EndIndefiniteLengthByteString)
        {
            var chunk = reader.ReadByteString();
            ms.Write(chunk);
        }
        reader.ReadEndIndefiniteLengthByteString();
        return ms.ToArray();
    }

    private static string ReadUnixEpochTagAsRfc3339(CborReader reader)
    {
        DateTimeOffset dto;
        switch (reader.PeekState())
        {
            case CborReaderState.UnsignedInteger:
                var u = reader.ReadUInt64();
                if (u > long.MaxValue)
                {
                    throw new FormatException($"CBOR epoch timestamp {u} overflows signed 64-bit integer.");
                }
                dto = DateTimeOffset.FromUnixTimeSeconds((long)u);
                break;

            case CborReaderState.NegativeInteger:
                dto = DateTimeOffset.FromUnixTimeSeconds(reader.ReadInt64());
                break;

            case CborReaderState.HalfPrecisionFloat:
                dto = FromUnixSecondsDouble((double)reader.ReadHalf());
                break;

            case CborReaderState.SinglePrecisionFloat:
                dto = FromUnixSecondsDouble(reader.ReadSingle());
                break;

            case CborReaderState.DoublePrecisionFloat:
                dto = FromUnixSecondsDouble(reader.ReadDouble());
                break;

            default:
                throw new FormatException($"CBOR tag 1 (epoch time) expects numeric content, got {reader.PeekState()}.");
        }

        return dto.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);
    }

    private static DateTimeOffset FromUnixSecondsDouble(double seconds)
    {
        EnsureFiniteFloat(seconds);
        var wholeSeconds = (long)Math.Floor(seconds);
        var fractionalTicks = (long)Math.Round((seconds - wholeSeconds) * TimeSpan.TicksPerSecond);
        return DateTimeOffset.FromUnixTimeSeconds(wholeSeconds).AddTicks(fractionalTicks);
    }

    private static void EnsureFiniteFloat(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new FormatException($"Non-finite floating-point value '{value}' is forbidden in Kubernetes CBOR.");
        }
    }

    private static GroupVersionKind InterpretCborGvk(JsonNode? rootNode)
    {
        if (rootNode is null)
        {
            return default;
        }

        if (rootNode is not JsonObject obj)
        {
            throw new FormatException("Unable to determine group/version/kind: expected CBOR map.");
        }

        string? apiVersion = null;
        string? kind = null;

        if (obj.TryGetPropertyValue("apiVersion", out var avNode) && avNode is not null)
        {
            if (avNode is JsonValue avVal && avVal.TryGetValue<string>(out var avStr))
            {
                apiVersion = avStr;
            }
            else
            {
                throw new FormatException("Unable to determine group/version/kind: 'apiVersion' must be a string.");
            }
        }

        if (obj.TryGetPropertyValue("kind", out var kindNode) && kindNode is not null)
        {
            if (kindNode is JsonValue kindVal && kindVal.TryGetValue<string>(out var kindStr))
            {
                kind = kindStr;
            }
            else
            {
                throw new FormatException("Unable to determine group/version/kind: 'kind' must be a string.");
            }
        }

        var gv = GroupVersion.Parse(apiVersion ?? string.Empty);
        return new GroupVersionKind(gv.Group, gv.Version, kind ?? string.Empty);
    }

    private static JsonNode? FilterCaseSensitiveFields(JsonNode? node, JsonTypeInfo? typeInfo)
    {
        if (node is null || typeInfo is null)
        {
            return node;
        }

        switch (node)
        {
            case JsonObject obj when typeInfo.Kind == JsonTypeInfoKind.Object:
                var filtered = new JsonObject();
                foreach (var (key, child) in obj)
                {
                    var prop = StrictJsonValidator.FindExactProperty(typeInfo, key);
                    if (prop is null)
                    {
                        continue;
                    }

                    var childInfo = StrictJsonValidator.ResolveObjectTypeInfo(prop.PropertyType);
                    filtered[key] = FilterCaseSensitiveFields(child?.DeepClone(), childInfo);
                }
                return filtered;

            case JsonObject obj when typeInfo.Kind == JsonTypeInfoKind.Dictionary:
                var valInfo = StrictJsonValidator.ResolveObjectTypeInfo(typeInfo.ElementType);
                if (valInfo is null)
                {
                    return obj;
                }

                var filteredDict = new JsonObject();
                foreach (var (key, child) in obj)
                {
                    filteredDict[key] = FilterCaseSensitiveFields(child?.DeepClone(), valInfo);
                }
                return filteredDict;

            case JsonArray arr when typeInfo.Kind == JsonTypeInfoKind.Enumerable:
                var elemInfo = StrictJsonValidator.ResolveObjectTypeInfo(typeInfo.ElementType);
                if (elemInfo is null)
                {
                    return arr;
                }

                var filteredArr = new JsonArray();
                for (var i = 0; i < arr.Count; i++)
                {
                    filteredArr.Add(FilterCaseSensitiveFields(arr[i]?.DeepClone(), elemInfo));
                }
                return filteredArr;

            default:
                return node;
        }
    }
}

/// <summary>
/// RFC 8742 CBOR Sequence stream framer (<c>application/cbor-seq</c>).
/// Each frame is a single self-delimiting CBOR data item.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime/serializer/cbor.NewFramer</c>.
/// </summary>
public sealed class KubeCborFramer : IKubeFramer
{
    public static KubeCborFramer Instance { get; } = new();

    private KubeCborFramer()
    {
    }

    public IKubeFrameReader CreateFrameReader(Stream stream, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return new CborSequenceFrameReader(stream, leaveOpen);
    }

    public IKubeFrameWriter CreateFrameWriter(Stream stream, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return new CborSequenceFrameWriter(stream, leaveOpen);
    }

    private sealed class CborSequenceFrameWriter(Stream stream, bool leaveOpen) : IKubeFrameWriter
    {
        public void WriteFrame(ReadOnlySpan<byte> frame) => stream.Write(frame);

        public ValueTask WriteFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken = default) =>
            stream.WriteAsync(frame, cancellationToken);

        public void Dispose()
        {
            if (!leaveOpen)
            {
                stream.Dispose();
            }
        }
    }

    private sealed class CborSequenceFrameReader(Stream stream, bool leaveOpen) : IKubeFrameReader
    {
        private byte[] _buffer = new byte[4096];
        private int _offset;
        private int _count;

        public byte[]? ReadFrame()
        {
            while (true)
            {
                if (_count > 0 && TryExtractCompleteItem(out var frame))
                {
                    return frame;
                }

                EnsureCapacity();
                var read = stream.Read(_buffer, _offset + _count, _buffer.Length - (_offset + _count));
                if (read == 0)
                {
                    if (_count == 0)
                    {
                        return null;
                    }

                    throw new EndOfStreamException(
                        $"Truncated or invalid CBOR frame at end of stream ({_count} trailing bytes).");
                }

                _count += read;
            }
        }

        public async ValueTask<byte[]?> ReadFrameAsync(CancellationToken cancellationToken = default)
        {
            while (true)
            {
                if (_count > 0 && TryExtractCompleteItem(out var frame))
                {
                    return frame;
                }

                EnsureCapacity();
                var read = await stream.ReadAsync(
                    _buffer.AsMemory(_offset + _count, _buffer.Length - (_offset + _count)),
                    cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    if (_count == 0)
                    {
                        return null;
                    }

                    throw new EndOfStreamException(
                        $"Truncated or invalid CBOR frame at end of stream ({_count} trailing bytes).");
                }

                _count += read;
            }
        }

        private bool TryExtractCompleteItem(out byte[] frame)
        {
            var span = _buffer.AsSpan(_offset, _count);
            var pos = 0;
            if (!TryScanCborItem(span, ref pos, depth: 0))
            {
                frame = null!;
                return false;
            }

            frame = span[..pos].ToArray();
            _offset += pos;
            _count -= pos;
            if (_count == 0)
            {
                _offset = 0;
            }
            return true;
        }

        /// <summary>
        /// Deterministically scans one complete RFC 8949 CBOR data item.
        /// Returns <see langword="false"/> if more bytes are needed from the stream;
        /// throws <see cref="FormatException"/> on ill-formed CBOR headers.
        /// </summary>
        private static bool TryScanCborItem(ReadOnlySpan<byte> span, ref int pos, int depth)
        {
            if (depth > KubeCborSerializer.MaxNestingDepth)
            {
                throw new FormatException($"CBOR frame exceeded maximum nesting depth of {KubeCborSerializer.MaxNestingDepth}.");
            }

            if (pos >= span.Length)
            {
                return false;
            }

            var initial = span[pos++];
            var major = initial >> 5;
            var ai = initial & 0x1F;

            if (ai is 28 or 29 or 30)
            {
                throw new FormatException($"Invalid CBOR additional info {ai} (byte 0x{initial:X2}).");
            }

            if (ai == 31)
            {
                switch (major)
                {
                    case 2 or 3:
                        // Indefinite-length byte/text string: sequence of definite chunks of same major type until 0xFF.
                        while (true)
                        {
                            if (pos >= span.Length) return false;
                            if (span[pos] == 0xFF)
                            {
                                pos++;
                                return true;
                            }

                            var chunkMajor = span[pos] >> 5;
                            var chunkAi = span[pos] & 0x1F;
                            if (chunkMajor != major || chunkAi == 31)
                            {
                                throw new FormatException($"Invalid chunk 0x{span[pos]:X2} inside indefinite-length CBOR string.");
                            }

                            if (!TryScanCborItem(span, ref pos, depth + 1)) return false;
                        }

                    case 4:
                        while (true)
                        {
                            if (pos >= span.Length) return false;
                            if (span[pos] == 0xFF)
                            {
                                pos++;
                                return true;
                            }
                            if (!TryScanCborItem(span, ref pos, depth + 1)) return false;
                        }

                    case 5:
                        while (true)
                        {
                            if (pos >= span.Length) return false;
                            if (span[pos] == 0xFF)
                            {
                                pos++;
                                return true;
                            }
                            if (!TryScanCborItem(span, ref pos, depth + 1)) return false;
                            if (!TryScanCborItem(span, ref pos, depth + 1)) return false;
                        }

                    default:
                        // Break code 0xFF at item start or indefinite length on major 0/1/6 is ill-formed.
                        throw new FormatException($"Invalid CBOR initial byte 0x{initial:X2} in sequence stream.");
                }
            }

            ulong arg;
            if (ai < 24)
            {
                arg = (ulong)ai;
            }
            else
            {
                var argBytes = ai switch
                {
                    24 => 1,
                    25 => 2,
                    26 => 4,
                    27 => 8,
                    _ => throw new FormatException($"Invalid CBOR additional info {ai}.")
                };

                if (span.Length - pos < argBytes)
                {
                    return false;
                }

                arg = 0;
                for (var i = 0; i < argBytes; i++)
                {
                    arg = (arg << 8) | span[pos++];
                }
            }

            switch (major)
            {
                case 0 or 1 or 7:
                    return true;

                case 2 or 3:
                    if (arg > (ulong)(span.Length - pos))
                    {
                        return false;
                    }
                    pos += (int)arg;
                    return true;

                case 4:
                    for (ulong i = 0; i < arg; i++)
                    {
                        if (!TryScanCborItem(span, ref pos, depth + 1)) return false;
                    }
                    return true;

                case 5:
                    for (ulong i = 0; i < arg; i++)
                    {
                        if (!TryScanCborItem(span, ref pos, depth + 1)) return false;
                        if (!TryScanCborItem(span, ref pos, depth + 1)) return false;
                    }
                    return true;

                case 6:
                    return TryScanCborItem(span, ref pos, depth + 1);

                default:
                    throw new FormatException($"Invalid CBOR major type {major}.");
            }
        }

        private void EnsureCapacity()
        {
            if (_offset > 0 && _offset + _count == _buffer.Length)
            {
                Buffer.BlockCopy(_buffer, _offset, _buffer, 0, _count);
                _offset = 0;
            }

            if (_offset + _count == _buffer.Length)
            {
                if (_buffer.Length >= IKubeFramer.DefaultMaxFrameBytes)
                    throw new InvalidDataException("CBOR stream frame exceeds the maximum allowed size.");
                var next = new byte[_buffer.Length * 2];
                Buffer.BlockCopy(_buffer, _offset, next, 0, _count);
                _buffer = next;
                _offset = 0;
            }
        }

        public void Dispose()
        {
            if (!leaveOpen)
            {
                stream.Dispose();
            }
        }
    }
}
