using System.Buffers;
using System.IO.Pipelines;
using System.Text.Json;
using k8s;
using k8s.Models;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;

namespace ControllerRuntime.Client;

/// <summary>Decodes a LIST page one object at a time, independent of top-level property order.</summary>
internal sealed class ListPageReader<T>(GroupVersionKind gvk) where T : class, IKubernetesObject<V1ObjectMeta>
{
    private readonly List<T> _items = [];
    private readonly List<WireTypeMeta> _itemFields = [];
    private WireTypeMeta _fields;
    private enum ItemField { None, ApiVersion, Kind }
    private ItemField _pendingField;
    private V1ListMeta? _metadata;
    private string? _apiVersion;
    private string? _kind;
    private JsonReaderState _state;
    private string? _property;
    private bool _hasItems;
    private long _scanned;
    private long? _objectStart;

    public async Task<(List<T> Items, string ResourceVersion, string? ContinueToken)> ReadAsync(
        Stream stream, CancellationToken cancellationToken)
    {
        var pipe = PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: true));
        try
        {
            while (true)
            {
                var read = await pipe.ReadAsync(cancellationToken).ConfigureAwait(false);
                var consumed = Decode(read.Buffer, read.IsCompleted);
                pipe.AdvanceTo(consumed, read.Buffer.End);
                if (read.IsCompleted)
                    break;
            }

            if (!_hasItems)
                throw new JsonException("Expected a Kubernetes list with an items array.");

            // The list type may follow items on the wire. Complete each field independently
            // before the page reaches a caller or an informer transform.
            var apiVersion = string.IsNullOrWhiteSpace(_apiVersion) ? gvk.ApiVersion : _apiVersion;
            var kind = _kind is { Length: > 4 } && _kind.EndsWith("List", StringComparison.Ordinal)
                ? _kind[..^4] : gvk.Kind;
            for (var i = 0; i < _items.Count; i++)
                _itemFields[i].RestoreMissing(_items[i], apiVersion, kind);

            return (_items, _metadata?.ResourceVersion ?? string.Empty, _metadata?.ContinueProperty);
        }
        finally
        {
            await pipe.CompleteAsync().ConfigureAwait(false);
        }
    }

    private SequencePosition Decode(ReadOnlySequence<byte> buffer, bool isFinal)
    {
        // Retain only an unfinished object or token. Resume scanning at the last complete
        // token so that even an item spanning many reads is framed in linear time.
        var reader = new Utf8JsonReader(buffer.Slice(_scanned), isFinal, _state);
        while (reader.Read())
        {
            if (reader.CurrentDepth == 1 && reader.TokenType == JsonTokenType.PropertyName)
            {
                _property = reader.GetString();
                continue;
            }

            if (reader.CurrentDepth == 1 && reader.TokenType == JsonTokenType.String)
            {
                if (_property == "apiVersion") _apiVersion = reader.GetString();
                if (_property == "kind") _kind = reader.GetString();
            }

            if (_property == "items" && reader.CurrentDepth == 1 && reader.TokenType != JsonTokenType.EndArray)
            {
                // An empty repeated field is a nil slice on the Protobuf wire.
                if (_hasItems || reader.TokenType is not (JsonTokenType.StartArray or JsonTokenType.Null))
                    throw new JsonException("Expected a single items array.");
                _hasItems = true;
                continue;
            }

            // Property and value can arrive in different pipe reads. Ignore nested
            // objects such as metadata.ownerReferences, which have their own GVK.
            if (_property == "items" && reader.CurrentDepth == 3)
            {
                if (reader.TokenType == JsonTokenType.PropertyName)
                {
                    _pendingField = reader.ValueTextEquals("apiVersion"u8) ? ItemField.ApiVersion
                        : reader.ValueTextEquals("kind"u8) ? ItemField.Kind : ItemField.None;
                }
                else if (_pendingField != ItemField.None)
                {
                    var present = reader.TokenType == JsonTokenType.String && !string.IsNullOrWhiteSpace(reader.GetString());
                    _fields = _pendingField == ItemField.ApiVersion
                        ? _fields with { HasApiVersion = present }
                        : _fields with { HasKind = present };
                    _pendingField = ItemField.None;
                }
                continue;
            }

            var isItem = _property == "items" && reader.CurrentDepth == 2;
            var isMetadata = _property == "metadata" && reader.CurrentDepth == 1;
            if (!isItem && !isMetadata)
                continue;

            if (reader.TokenType == JsonTokenType.StartObject)
            {
                _objectStart = _scanned + reader.TokenStartIndex;
            }
            else if (reader.TokenType == JsonTokenType.EndObject && _objectStart is long start)
            {
                var json = buffer.Slice(start, _scanned + reader.BytesConsumed - start);
                var value = new Utf8JsonReader(json);
                if (isItem)
                {
                    _items.Add(JsonSerializer.Deserialize(ref value, ResourceJson.ReadTypeInfo<T>())
                        ?? throw new JsonException("Expected a non-null list item."));
                    _itemFields.Add(_fields);
                    _fields = default;
                }
                else
                    _metadata = JsonSerializer.Deserialize(ref value, KubeJsonSerializer.GetTypeInfo<V1ListMeta>());
                _objectStart = null;
            }
            else if (isItem)
            {
                throw new JsonException("Expected a Kubernetes object in items.");
            }
        }

        _state = reader.CurrentState;
        _scanned += reader.BytesConsumed;
        var consumed = _objectStart ?? _scanned;
        _scanned -= consumed;
        if (_objectStart.HasValue)
            _objectStart = 0;
        return buffer.GetPosition(consumed);
    }
}
