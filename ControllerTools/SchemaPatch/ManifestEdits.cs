using System.Text;
using System.Text.Json.Nodes;
using KubeMachinery.Serialization;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace ControllerTools.SchemaPatch;

/// <summary>
/// Uses YamlDotNet source positions for the two edits made by schemapatch. Re-emitting the
/// entire DOM would drop comments, quoting, directives and unrelated documents.
/// </summary>
internal sealed class ManifestEdits
{
    private readonly string _source;
    private readonly string _newline;
    private readonly YamlMappingNode[] _documents;
    private readonly Dictionary<int, int> _ends = [];
    private readonly List<(int Start, int End, string Text)> _changes = [];

    public ManifestEdits(string yaml)
    {
        _source = yaml;
        _newline = yaml.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var stream = new YamlStream();
        using var reader = new StringReader(yaml);
        stream.Load(new SourceParser(new Parser(reader), _ends));
        // Same projection as UnstructuredObject.FromYamlDocuments.
        _documents = stream.Documents.Select(d => d.RootNode).OfType<YamlMappingNode>().Where(m => m.Children.Count > 0).ToArray();
    }

    private YamlMappingNode Spec(int document) => (YamlMappingNode)_documents[document]["spec"];
    private static int Start(YamlNode node) => checked((int)node.Start.Index);

    private int End(YamlNode node)
    {
        // Literal and folded scalars can include the line break before the next key.
        var start = Start(node);
        var end = _ends[start];
        while (end > start && _source[end - 1] is '\r' or '\n' or ' ' or '\t') end--;
        return end;
    }

    public void RemoveValidation(int document)
    {
        var spec = Spec(document);
        var keys = spec.Children.Keys.ToList();
        var index = keys.FindIndex(k => k is YamlScalarNode { Value: "validation" });
        var start = Start(keys[index]);
        var end = End(spec[keys[index]]);
        if (spec.Style == MappingStyle.Flow)
        {
            // Include exactly one comma.
            if (index + 1 < keys.Count) end = Start(keys[index + 1]);
            else start = End(spec[keys[index - 1]]);
        }
        else
        {
            start -= (int)keys[index].Start.Column - 1;
            if (_source.AsSpan(end).StartsWith(_newline)) end += _newline.Length;
        }
        _changes.Add((start, end, ""));
    }

    public void SetSchema(int document, int index, JsonObject schema)
    {
        var versions = (YamlSequenceNode)Spec(document)["versions"];
        var version = (YamlMappingNode)versions[index];
        if (!version.Children.TryGetValue("schema", out var container))
        {
            Insert(version, "schema", new JsonObject { ["openAPIV3Schema"] = schema.DeepClone() });
            return;
        }

        var mapping = (YamlMappingNode)container;
        if (!mapping.Children.TryGetValue("openAPIV3Schema", out var old))
        {
            Insert(mapping, "openAPIV3Schema", schema);
            return;
        }

        var start = Start(old);
        var end = End(old);
        var replacement = old is YamlMappingNode { Style: MappingStyle.Block }
            ? Block(schema, (int)old.Start.Column - 1).TrimStart()
            : schema.ToJsonString();
        if (start == end) replacement = " " + replacement;
        _changes.Add((start, end, replacement));
    }

    private void Insert(YamlMappingNode mapping, string key, JsonObject value)
    {
        if (mapping.Style == MappingStyle.Flow)
        {
            var pos = Start(mapping) + 1;
            var separator = mapping.Children.Count == 0 ? "" : ", ";
            _changes.Add((pos, pos, $"\"{key}\": {value.ToJsonString()}{separator}"));
            return;
        }

        var indent = (int)mapping.Children.Keys.First().Start.Column - 1;
        var end = _source.IndexOf('\n', End(mapping));
        if (end < 0) end = _source.Length;
        if (end > 0 && _source[end - 1] == '\r') end--;
        _changes.Add((end, end, _newline + new string(' ', indent) + key + ":" + _newline + Block(value, indent + 2)));
    }

    private string Block(JsonObject value, int indent)
    {
        var padding = new string(' ', indent);
        return padding + KubeYamlSerializer.Serialize(value).TrimEnd('\r', '\n').ReplaceLineEndings(_newline + padding);
    }

    public string Apply()
    {
        var result = new StringBuilder(_source);
        foreach (var (start, end, text) in _changes.OrderByDescending(c => c.Start))
        {
            result.Remove(start, end - start).Insert(start, text);
        }
        return result.ToString();
    }

    // YamlNode.End describes only the opening event of a collection. Track its last
    // token as the DOM loads, excluding comments and whitespace before the next key.
    private sealed class SourceParser(IParser parser, Dictionary<int, int> ends) : IParser
    {
        private readonly Stack<NodeEvent> _collections = new();
        private int _last;

        public ParsingEvent? Current => parser.Current;

        public bool MoveNext()
        {
            if (!parser.MoveNext()) return false;
            var item = parser.Current!;
            switch (item)
            {
                case MappingStart or SequenceStart:
                    _collections.Push((NodeEvent)item);
                    break;
                case MappingEnd or SequenceEnd:
                    var open = _collections.Pop();
                    if (open is MappingStart { Style: MappingStyle.Flow } or SequenceStart { Style: SequenceStyle.Flow })
                    {
                        _last = checked((int)item.Start.Index + 1);
                    }
                    ends[(int)open.Start.Index] = _last;
                    break;
                case Scalar or AnchorAlias:
                    _last = checked((int)item.End.Index);
                    ends[(int)item.Start.Index] = _last;
                    break;
            }
            return true;
        }
    }
}
