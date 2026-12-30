using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using k8s;
using k8s.Models;
using KubeMachinery.Schema;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace KubeMachinery.Serialization;

/// <summary>
/// Options controlling <see cref="KubeJsonYamlSerializer"/> behavior.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime/serializer/json.SerializerOptions</c>.
/// </summary>
public readonly record struct KubeJsonSerializerOptions(
    bool Yaml = false,
    bool Pretty = false,
    bool Strict = false);

/// <summary>
/// Kubernetes-aligned JSON and YAML serializer reusing <see cref="KubeJsonSerializer"/> and
/// <see cref="KubeYamlSerializer"/>, with upstream GVK resolution, strict decoding, and format recognition.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime/serializer/json.Serializer</c>.
/// </summary>
public sealed class KubeJsonYamlSerializer : IKubeSerializer, IRecognizingDecoder
{
    private readonly Scheme _scheme;

    public KubeJsonSerializerOptions Options { get; }
    public bool IsStrict => Options.Strict;
    public string Identifier { get; }

    public KubeJsonYamlSerializer(Scheme scheme, KubeJsonSerializerOptions options = default)
    {
        ArgumentNullException.ThrowIfNull(scheme);
        _scheme = scheme;
        Options = options;
        Identifier = BuildIdentifier(options);
    }

    public (bool Recognized, bool Unknown) RecognizesData(ReadOnlySpan<byte> peek)
    {
        if (Options.Yaml)
        {
            return (false, true);
        }

        return (IsJsonBuffer(peek), false);
    }

    public void Encode(IKubernetesObject obj, Stream destination)
    {
        ArgumentNullException.ThrowIfNull(obj);
        ArgumentNullException.ThrowIfNull(destination);

        if (Options.Yaml)
        {
            var yaml = KubeYamlSerializer.Serialize(obj, obj.GetType());
            var bytes = Encoding.UTF8.GetBytes(yaml);
            destination.Write(bytes);
            return;
        }

        var json = KubeJsonSerializer.Serialize(obj, obj.GetType(), indented: Options.Pretty);
        var jsonBytes = Encoding.UTF8.GetBytes(json);
        destination.Write(jsonBytes);
        if (!Options.Pretty)
        {
            destination.WriteByte((byte)'\n');
        }
    }

    public DecodeResult Decode(
        ReadOnlySpan<byte> data,
        GroupVersionKind? defaultGvk = null,
        IKubernetesObject? into = null)
    {
        List<string>? strictErrors = null;
        byte[] jsonBytes;

        if (IsWhitespaceOnly(data))
        {
            jsonBytes = "{}"u8.ToArray();
        }
        else if (Options.Yaml)
        {
            var yamlText = Encoding.UTF8.GetString(data);
            var (node, yamlDuplicates) = ParseYamlDocument(yamlText, collectDuplicates: Options.Strict);
            if (yamlDuplicates is { Count: > 0 })
            {
                strictErrors = yamlDuplicates;
            }

            jsonBytes = node is null
                ? "{}"u8.ToArray()
                : Encoding.UTF8.GetBytes(node.ToJsonString());
        }
        else
        {
            jsonBytes = data.ToArray();
        }

        var actual = InterpretJsonGvk(jsonBytes);
        if (defaultGvk is { } defaults)
        {
            actual = GvkWithDefaults(actual, defaults);
        }

        if (into is not null)
        {
            if (into is UnstructuredObject unstructuredInto)
            {
                var errs = UnmarshalInto(unstructuredInto, jsonBytes, Options.Strict, checkJsonDuplicates: !Options.Yaml);
                strictErrors = MergeErrors(strictErrors, errs);

                actual = unstructuredInto.GroupVersionKind;
                if (string.IsNullOrEmpty(actual.Kind))
                {
                    throw new MissingKindException(Encoding.UTF8.GetString(data));
                }

                if (strictErrors is { Count: > 0 })
                {
                    throw new StrictDecodingException(strictErrors, unstructuredInto, actual);
                }

                return new DecodeResult(unstructuredInto, actual);
            }

            IReadOnlyList<GroupVersionKind>? intoKinds = null;
            var registered = true;
            try
            {
                (intoKinds, _) = _scheme.ObjectKinds(into);
            }
            catch (SchemeNotRegisteredException)
            {
                registered = false;
            }

            if (!registered)
            {
                var errs = UnmarshalInto(into, jsonBytes, Options.Strict, checkJsonDuplicates: !Options.Yaml);
                strictErrors = MergeErrors(strictErrors, errs);
                if (strictErrors is { Count: > 0 })
                {
                    throw new StrictDecodingException(strictErrors, into, actual);
                }

                return new DecodeResult(into, actual);
            }

            actual = GvkWithDefaults(actual, intoKinds![0]);
        }

        if (string.IsNullOrEmpty(actual.Kind))
        {
            throw new MissingKindException(Encoding.UTF8.GetString(data));
        }

        if (string.IsNullOrEmpty(actual.Version))
        {
            throw new MissingVersionException(Encoding.UTF8.GetString(data));
        }

        var targetObj = UseOrCreateObject(_scheme, actual, into);
        var unmarshalStrictErrors = UnmarshalInto(targetObj, jsonBytes, Options.Strict, checkJsonDuplicates: !Options.Yaml);
        strictErrors = MergeErrors(strictErrors, unmarshalStrictErrors);

        if (strictErrors is { Count: > 0 })
        {
            throw new StrictDecodingException(strictErrors, targetObj, actual);
        }

        return new DecodeResult(targetObj, actual);
    }

    internal static GroupVersionKind GvkWithDefaults(GroupVersionKind actual, GroupVersionKind defaults)
    {
        var group = actual.Group;
        var version = actual.Version;
        var kind = actual.Kind;

        if (string.IsNullOrEmpty(kind))
        {
            kind = defaults.Kind;
        }

        if (string.IsNullOrEmpty(version) && string.IsNullOrEmpty(group))
        {
            group = defaults.Group;
            version = defaults.Version;
        }
        else if (string.IsNullOrEmpty(version) && string.Equals(group, defaults.Group, StringComparison.Ordinal))
        {
            version = defaults.Version;
        }

        return new GroupVersionKind(group, version, kind);
    }

    internal static IKubernetesObject UseOrCreateObject(Scheme scheme, GroupVersionKind gvk, IKubernetesObject? into)
    {
        if (into is not null)
        {
            var (kinds, _) = scheme.ObjectKinds(into);
            for (var i = 0; i < kinds.Count; i++)
            {
                if (kinds[i] == gvk)
                {
                    return into;
                }
            }
        }

        return scheme.New(gvk);
    }

    internal static void CopyDecodedIntoTarget(IKubernetesObject decoded, IKubernetesObject target)
    {
        if (ReferenceEquals(decoded, target))
        {
            return;
        }

        if (decoded is UnstructuredObject uSrc && target is UnstructuredObject uDst)
        {
            uDst.Content = uSrc.Content;
            return;
        }

        if (decoded is V1Status statusSrc && target is V1Status statusDst)
        {
            statusDst.ApiVersion = statusSrc.ApiVersion;
            statusDst.Kind = statusSrc.Kind;
            statusDst.Metadata = statusSrc.Metadata;
            statusDst.Status = statusSrc.Status;
            statusDst.Message = statusSrc.Message;
            statusDst.Reason = statusSrc.Reason;
            statusDst.Details = statusSrc.Details;
            statusDst.Code = statusSrc.Code;
            return;
        }

        var typeInfo = KubeJsonSerializer.GetTypeInfo(target.GetType());
        if (typeInfo.Kind != JsonTypeInfoKind.Object)
        {
            throw new NotSupportedException(
                $"Decoding into an existing instance of '{target.GetType().FullName}' requires JSON object metadata.");
        }

        KubeJsonSerializer.CopyProperties(decoded, target);
    }

    private static List<string>? UnmarshalInto(
        IKubernetesObject target,
        ReadOnlySpan<byte> jsonBytes,
        bool strict,
        bool checkJsonDuplicates)
    {
        List<string>? strictErrors = null;
        if (strict)
        {
            var errs = StrictJsonValidator.Validate(
                jsonBytes,
                target.GetType(),
                checkDuplicateKeys: checkJsonDuplicates,
                checkUnknownFields: target is not UnstructuredObject);
            if (errs.Count > 0)
            {
                strictErrors = errs;
            }
        }

        if (target is UnstructuredObject unstructured)
        {
            var node = JsonNode.Parse(jsonBytes);
            if (node is not JsonObject obj)
            {
                throw new JsonException("Expected a JSON object for UnstructuredObject.");
            }

            unstructured.Content = obj;
            return strictErrors;
        }

        var typeInfo = KubeJsonSerializer.GetTypeInfo(target.GetType());
        var deserialized = JsonSerializer.Deserialize(jsonBytes, typeInfo) as IKubernetesObject
            ?? throw new JsonException($"Failed to deserialize JSON into '{target.GetType().FullName}'.");
        CopyDecodedIntoTarget(deserialized, target);
        return strictErrors;
    }

    private static GroupVersionKind InterpretJsonGvk(ReadOnlySpan<byte> jsonBytes)
    {
        string? apiVersion = null;
        string? kind = null;

        var reader = new Utf8JsonReader(jsonBytes, new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Disallow,
            AllowTrailingCommas = false
        });

        if (!reader.Read())
        {
            return default;
        }

        if (reader.TokenType == JsonTokenType.Null)
        {
            return default;
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new FormatException($"Couldn't get version/kind; expected JSON object, got {reader.TokenType}.");
        }

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            var name = reader.GetString();
            if (!reader.Read())
            {
                break;
            }

            if (string.Equals(name, "apiVersion", StringComparison.OrdinalIgnoreCase))
            {
                apiVersion = reader.TokenType == JsonTokenType.Null
                    ? null
                    : reader.TokenType == JsonTokenType.String
                        ? reader.GetString()
                        : throw new FormatException("Couldn't get version/kind; 'apiVersion' must be a string.");
            }
            else if (string.Equals(name, "kind", StringComparison.OrdinalIgnoreCase))
            {
                kind = reader.TokenType == JsonTokenType.Null
                    ? null
                    : reader.TokenType == JsonTokenType.String
                        ? reader.GetString()
                        : throw new FormatException("Couldn't get version/kind; 'kind' must be a string.");
            }
            else
            {
                reader.Skip();
            }
        }

        // Validate trailing tokens after root object.
        if (reader.Read())
        {
            throw new JsonException("Trailing data after JSON root object.");
        }

        var gv = GroupVersion.Parse(apiVersion ?? string.Empty);
        return new GroupVersionKind(gv.Group, gv.Version, kind ?? string.Empty);
    }

    private static bool IsJsonBuffer(ReadOnlySpan<byte> data)
    {
        var span = StripUtf8Bom(data);
        for (var i = 0; i < span.Length; i++)
        {
            var b = span[i];
            if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                continue;
            }

            return b == (byte)'{';
        }

        return false;
    }

    private static bool IsWhitespaceOnly(ReadOnlySpan<byte> data)
    {
        var span = StripUtf8Bom(data);
        for (var i = 0; i < span.Length; i++)
        {
            if (span[i] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
            {
                return false;
            }
        }

        return true;
    }

    private static ReadOnlySpan<byte> StripUtf8Bom(ReadOnlySpan<byte> data) =>
        data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF
            ? data[3..]
            : data;

    private static List<string>? MergeErrors(List<string>? first, List<string>? second)
    {
        if (first is null || first.Count == 0)
        {
            return second;
        }

        if (second is null || second.Count == 0)
        {
            return first;
        }

        first.AddRange(second);
        return first;
    }

    private static string BuildIdentifier(KubeJsonSerializerOptions options)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("name", "json");
            writer.WriteString("pretty", options.Pretty ? "true" : "false");
            writer.WriteString("strict", options.Strict ? "true" : "false");
            writer.WriteString("yaml", options.Yaml ? "true" : "false");
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    // Parses the first non-empty YAML document into a JsonNode while tracking duplicate keys
    // (last key wins in non-strict mode; duplicate paths are recorded in strict mode) and resolving anchors/aliases.
    private static (JsonNode? Node, List<string>? DuplicateErrors) ParseYamlDocument(string yaml, bool collectDuplicates)
    {
        using var stringReader = new StringReader(yaml);
        var parser = new Parser(stringReader);
        if (!parser.MoveNext() || parser.Current is not StreamStart)
        {
            return (null, null);
        }

        List<string>? duplicates = null;
        while (parser.MoveNext())
        {
            if (parser.Current is StreamEnd)
            {
                break;
            }

            if (parser.Current is not DocumentStart)
            {
                continue;
            }

            if (!parser.MoveNext())
            {
                break;
            }

            if (parser.Current is DocumentEnd)
            {
                continue;
            }

            // Skip empty plain scalar documents (e.g. "---\n---\n").
            if (parser.Current is Scalar { Style: ScalarStyle.Plain, Value: "" or null } emptyScalar &&
                emptyScalar.Tag.IsEmpty)
            {
                if (parser.MoveNext() && parser.Current is DocumentEnd)
                {
                    continue;
                }
            }

            var anchors = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            var activeAnchors = new HashSet<string>(StringComparer.Ordinal);
            var node = ReadYamlNode(parser, anchors, activeAnchors, string.Empty, 0, collectDuplicates, ref duplicates);
            return (node, duplicates);
        }

        return (null, duplicates);
    }

    private static JsonNode? ReadYamlNode(
        IParser parser,
        Dictionary<string, JsonNode?> anchors,
        HashSet<string> activeAnchors,
        string path,
        int depth,
        bool collectDuplicates,
        ref List<string>? duplicates)
    {
        if (depth >= 64)
        {
            throw new YamlException(parser.Current!.Start, parser.Current.End,
                "YAML alias cycle or nesting deeper than 64 nodes.");
        }

        switch (parser.Current)
        {
            case Scalar scalar:
                var scalarNode = new YamlScalarNode(scalar.Value)
                {
                    Style = scalar.Style,
                    Tag = scalar.Tag
                };
                var converted = KubeYamlSerializer.ConvertYamlScalar(scalarNode);
                RecordAnchor(scalar.Anchor, converted, anchors);
                return converted;

            case AnchorAlias alias:
                var aliasName = alias.Value.Value;
                if (activeAnchors.Contains(aliasName))
                {
                    throw new YamlException(alias.Start, alias.End,
                        $"YAML alias cycle detected for anchor '{aliasName}'.");
                }
                if (!anchors.TryGetValue(aliasName, out var target))
                {
                    throw new YamlException(alias.Start, alias.End,
                        $"Unknown YAML anchor '{aliasName}'.");
                }
                return target?.DeepClone();

            case MappingStart mapping:
                var mapAnchor = mapping.Anchor.IsEmpty ? null : mapping.Anchor.Value;
                if (mapAnchor is not null)
                {
                    activeAnchors.Add(mapAnchor);
                }

                var obj = new JsonObject();
                var seenKeys = new HashSet<string>(StringComparer.Ordinal);
                while (parser.MoveNext() && parser.Current is not MappingEnd)
                {
                    if (parser.Current is not Scalar keyScalar)
                    {
                        throw new YamlException(parser.Current!.Start, parser.Current.End,
                            "Expected a scalar mapping key.");
                    }

                    var key = keyScalar.Value;
                    var keyPath = path.Length == 0 ? key : $"{path}.{key}";
                    if (!seenKeys.Add(key) && collectDuplicates)
                    {
                        duplicates ??= [];
                        duplicates.Add($"duplicate field \"{keyPath}\"");
                    }

                    if (!parser.MoveNext())
                    {
                        throw new YamlException("Unexpected end of YAML mapping.");
                    }

                    var value = ReadYamlNode(parser, anchors, activeAnchors, keyPath, depth + 1, collectDuplicates, ref duplicates);
                    obj[key] = value;
                }

                if (mapAnchor is not null)
                {
                    activeAnchors.Remove(mapAnchor);
                    anchors[mapAnchor] = obj.DeepClone();
                }

                return obj;

            case SequenceStart sequence:
                var seqAnchor = sequence.Anchor.IsEmpty ? null : sequence.Anchor.Value;
                if (seqAnchor is not null)
                {
                    activeAnchors.Add(seqAnchor);
                }

                var arr = new JsonArray();
                var index = 0;
                while (parser.MoveNext() && parser.Current is not SequenceEnd)
                {
                    var itemPath = path.Length == 0 ? $"[{index}]" : $"{path}[{index}]";
                    var item = ReadYamlNode(parser, anchors, activeAnchors, itemPath, depth + 1, collectDuplicates, ref duplicates);
                    arr.Add(item);
                    index++;
                }

                if (seqAnchor is not null)
                {
                    activeAnchors.Remove(seqAnchor);
                    anchors[seqAnchor] = arr.DeepClone();
                }

                return arr;

            default:
                return null;
        }
    }

    private static void RecordAnchor(AnchorName anchor, JsonNode? value, Dictionary<string, JsonNode?> anchors)
    {
        if (!anchor.IsEmpty)
        {
            anchors[anchor.Value] = value?.DeepClone();
        }
    }
}

/// <summary>
/// Stream framer for self-delimiting JSON object streams (including newline-delimited JSON watch streams).
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime/serializer/json.Framer</c>.
/// </summary>
public sealed class KubeJsonFramer : IKubeFramer
{
    public static KubeJsonFramer Instance { get; } = new();

    private KubeJsonFramer()
    {
    }

    public IKubeFrameReader CreateFrameReader(Stream stream, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return new JsonFrameReader(stream, leaveOpen);
    }

    public IKubeFrameWriter CreateFrameWriter(Stream stream, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return new JsonFrameWriter(stream, leaveOpen);
    }

    private sealed class JsonFrameWriter(Stream stream, bool leaveOpen) : IKubeFrameWriter
    {
        public void WriteFrame(ReadOnlySpan<byte> frame)
        {
            stream.Write(frame);
            if (frame.Length == 0 || frame[^1] != (byte)'\n')
            {
                stream.WriteByte((byte)'\n');
            }
        }

        public async ValueTask WriteFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken = default)
        {
            await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
            if (frame.Length == 0 || frame.Span[^1] != (byte)'\n')
            {
                await stream.WriteAsync(Newline, cancellationToken).ConfigureAwait(false);
            }
        }

        private static readonly ReadOnlyMemory<byte> Newline = new([(byte)'\n']);

        public void Dispose()
        {
            if (!leaveOpen)
            {
                stream.Dispose();
            }
        }
    }

    private sealed class JsonFrameReader(Stream stream, bool leaveOpen) : IKubeFrameReader
    {
        private readonly byte[] _readBuffer = new byte[4096];
        private int _bufferPos;
        private int _bufferLen;

        public byte[]? ReadFrame()
        {
            using var frame = new MemoryStream();
            var started = false;
            var depth = 0;
            var inString = false;
            var escaped = false;

            while (true)
            {
                var next = ReadByteSync();
                if (next < 0)
                {
                    if (!started)
                    {
                        return null;
                    }

                    if (depth == 0 && !inString)
                    {
                        return frame.ToArray();
                    }

                    throw new EndOfStreamException("Unexpected end of stream inside JSON frame.");
                }

                var b = (byte)next;
                if (!started)
                {
                    if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
                    {
                        continue;
                    }

                    if (b is not ((byte)'{' or (byte)'['))
                    {
                        throw new FormatException($"Expected JSON object or array at start of frame, got '{(char)b}'.");
                    }

                    started = true;
                }

                if (frame.Length >= IKubeFramer.DefaultMaxFrameBytes)
                    throw new InvalidDataException("JSON stream frame exceeds the maximum allowed size.");
                frame.WriteByte(b);
                if (AdvanceJsonState(b, ref depth, ref inString, ref escaped))
                {
                    return frame.ToArray();
                }
            }
        }

        public async ValueTask<byte[]?> ReadFrameAsync(CancellationToken cancellationToken = default)
        {
            using var frame = new MemoryStream();
            var started = false;
            var depth = 0;
            var inString = false;
            var escaped = false;

            while (true)
            {
                var next = await ReadByteAsync(cancellationToken).ConfigureAwait(false);
                if (next < 0)
                {
                    if (!started)
                    {
                        return null;
                    }

                    if (depth == 0 && !inString)
                    {
                        return frame.ToArray();
                    }

                    throw new EndOfStreamException("Unexpected end of stream inside JSON frame.");
                }

                var b = (byte)next;
                if (!started)
                {
                    if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
                    {
                        continue;
                    }

                    if (b is not ((byte)'{' or (byte)'['))
                    {
                        throw new FormatException($"Expected JSON object or array at start of frame, got '{(char)b}'.");
                    }

                    started = true;
                }

                if (frame.Length >= IKubeFramer.DefaultMaxFrameBytes)
                    throw new InvalidDataException("JSON stream frame exceeds the maximum allowed size.");
                frame.WriteByte(b);
                if (AdvanceJsonState(b, ref depth, ref inString, ref escaped))
                {
                    return frame.ToArray();
                }
            }
        }

        private static bool AdvanceJsonState(byte b, ref int depth, ref bool inString, ref bool escaped)
        {
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (b == (byte)'\\')
                {
                    escaped = true;
                }
                else if (b == (byte)'"')
                {
                    inString = false;
                }

                return false;
            }

            switch (b)
            {
                case (byte)'"':
                    inString = true;
                    return false;
                case (byte)'{' or (byte)'[':
                    depth++;
                    return false;
                case (byte)'}' or (byte)']':
                    depth--;
                    if (depth < 0)
                    {
                        throw new FormatException("Unbalanced JSON closing token in stream frame.");
                    }

                    return depth == 0;
                default:
                    return false;
            }
        }

        private int ReadByteSync()
        {
            if (_bufferPos >= _bufferLen)
            {
                _bufferLen = stream.Read(_readBuffer, 0, _readBuffer.Length);
                _bufferPos = 0;
                if (_bufferLen == 0)
                {
                    return -1;
                }
            }

            return _readBuffer[_bufferPos++];
        }

        private async ValueTask<int> ReadByteAsync(CancellationToken cancellationToken)
        {
            if (_bufferPos >= _bufferLen)
            {
                _bufferLen = await stream.ReadAsync(_readBuffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                _bufferPos = 0;
                if (_bufferLen == 0)
                {
                    return -1;
                }
            }

            return _readBuffer[_bufferPos++];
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

/// <summary>
/// Stream framer for multi-document YAML streams delimited by <c>---</c>.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime/serializer/json.YAMLFramer</c>.
/// </summary>
public sealed class KubeYamlFramer : IKubeFramer
{
    public static KubeYamlFramer Instance { get; } = new();

    private static readonly byte[] DocumentSeparator = "---\n"u8.ToArray();

    private KubeYamlFramer()
    {
    }

    public IKubeFrameReader CreateFrameReader(Stream stream, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return new YamlFrameReader(stream, leaveOpen);
    }

    public IKubeFrameWriter CreateFrameWriter(Stream stream, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return new YamlFrameWriter(stream, leaveOpen);
    }

    private sealed class YamlFrameWriter(Stream stream, bool leaveOpen) : IKubeFrameWriter
    {
        public void WriteFrame(ReadOnlySpan<byte> frame)
        {
            stream.Write(DocumentSeparator);
            stream.Write(frame);
            if (frame.Length > 0 && frame[^1] != (byte)'\n')
            {
                stream.WriteByte((byte)'\n');
            }
        }

        public async ValueTask WriteFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken = default)
        {
            await stream.WriteAsync(DocumentSeparator, cancellationToken).ConfigureAwait(false);
            await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
            if (frame.Length > 0 && frame.Span[^1] != (byte)'\n')
            {
                await stream.WriteAsync(Newline, cancellationToken).ConfigureAwait(false);
            }
        }

        private static readonly ReadOnlyMemory<byte> Newline = new([(byte)'\n']);

        public void Dispose()
        {
            if (!leaveOpen)
            {
                stream.Dispose();
            }
        }
    }

    private sealed class YamlFrameReader(Stream stream, bool leaveOpen) : IKubeFrameReader
    {
        private readonly StreamReader _reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: leaveOpen);

        public byte[]? ReadFrame()
        {
            var sb = new StringBuilder();
            string? line;
            while ((line = _reader.ReadLine()) is not null)
            {
                if (IsDocumentMarker(line, "---"))
                {
                    if (!IsBlank(sb))
                    {
                        return Encoding.UTF8.GetBytes(sb.ToString());
                    }

                    sb.Clear();
                    continue;
                }

                if (IsDocumentMarker(line, "..."))
                {
                    if (!IsBlank(sb))
                    {
                        return Encoding.UTF8.GetBytes(sb.ToString());
                    }

                    sb.Clear();
                    continue;
                }

                sb.AppendLine(line);
            }

            return IsBlank(sb) ? null : Encoding.UTF8.GetBytes(sb.ToString());
        }

        public async ValueTask<byte[]?> ReadFrameAsync(CancellationToken cancellationToken = default)
        {
            var sb = new StringBuilder();
            string? line;
            while ((line = await _reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)) is not null)
            {
                if (IsDocumentMarker(line, "---"))
                {
                    if (!IsBlank(sb))
                    {
                        return Encoding.UTF8.GetBytes(sb.ToString());
                    }

                    sb.Clear();
                    continue;
                }

                if (IsDocumentMarker(line, "..."))
                {
                    if (!IsBlank(sb))
                    {
                        return Encoding.UTF8.GetBytes(sb.ToString());
                    }

                    sb.Clear();
                    continue;
                }

                sb.AppendLine(line);
            }

            return IsBlank(sb) ? null : Encoding.UTF8.GetBytes(sb.ToString());
        }

        private static bool IsDocumentMarker(string line, string marker) =>
            line.Length >= 3 &&
            line.StartsWith(marker, StringComparison.Ordinal) &&
            (line.Length == 3 || line[3] is ' ' or '\t' or '\r');

        private static bool IsBlank(StringBuilder sb)
        {
            for (var i = 0; i < sb.Length; i++)
            {
                if (!char.IsWhiteSpace(sb[i]))
                {
                    return false;
                }
            }

            return true;
        }

        public void Dispose() => _reader.Dispose();
    }
}
