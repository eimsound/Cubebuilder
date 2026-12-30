using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;
using KubeMachinery.Serialization;

namespace Cubebuilder.Core.Config;

/// <summary>
/// Kubebuilder PROJECT v3 configuration model with full YAML/JSON round-trip compatibility,
/// including legacy fields and arbitrary plugin configuration objects.
/// </summary>
public sealed class ConfigV3 : IConfig
{
    private readonly List<string> _pluginChain = [];
    private readonly List<Resource> _resources = [];
    private readonly Dictionary<string, JsonNode?> _plugins = new(StringComparer.Ordinal);
    private readonly HashSet<string> _deserializedPluginKeys = new(StringComparer.Ordinal);
    private bool _multiGroup;
    private bool _namespaced;

    public ProjectVersion Version { get; private set; } = ProjectVersion.V3;

    public string CliVersion { get; set; } = string.Empty;

    public string Domain { get; set; } = string.Empty;

    public string Repository { get; set; } = string.Empty;

    public string ProjectName { get; set; } = string.Empty;

    public IReadOnlyList<string> PluginChain => _pluginChain.AsReadOnly();

    public IReadOnlyDictionary<string, JsonNode?> Plugins
    {
        get
        {
            var copy = new Dictionary<string, JsonNode?>(_plugins.Count, StringComparer.Ordinal);
            foreach (var (key, value) in _plugins)
            {
                copy[key] = value?.DeepClone();
            }

            return copy;
        }
    }

    public void CopyMissingPluginConfigsFrom(ConfigV3 source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source._plugins.Count == 0)
        {
            return;
        }

        var preExistingTargetKeys = _plugins.Count > 0
            ? new HashSet<string>(_plugins.Keys, StringComparer.Ordinal)
            : null;

        foreach (var (sourceKey, value) in source._plugins)
        {
            if (_plugins.ContainsKey(sourceKey))
            {
                continue;
            }

            if (preExistingTargetKeys is not null &&
                ShouldSkipMigratedKeyOnCopy(source, sourceKey, preExistingTargetKeys))
            {
                continue;
            }

            _plugins.Add(sourceKey, value?.DeepClone());
            if (source._deserializedPluginKeys.Contains(sourceKey))
            {
                _deserializedPluginKeys.Add(sourceKey);
            }
        }
    }

    public void SetPluginChain(IEnumerable<string> pluginChain)
    {
        ArgumentNullException.ThrowIfNull(pluginChain);
        _pluginChain.Clear();
        _pluginChain.AddRange(pluginChain);
    }

    public bool HasPluginInChain(string key)
    {
        if (string.IsNullOrEmpty(key) || _pluginChain.Count == 0)
        {
            return false;
        }

        return _pluginChain.Contains(key, StringComparer.Ordinal)
               || PluginKey.TryResolveConfigKey(_pluginChain, key, out _);
    }

    public bool IsMultiGroup() => _multiGroup;

    public void SetMultiGroup() => _multiGroup = true;

    public void ClearMultiGroup() => _multiGroup = false;

    public bool IsNamespaced() => _namespaced;

    public void SetNamespaced() => _namespaced = true;

    public void ClearNamespaced() => _namespaced = false;

    public int ResourcesLength() => _resources.Count;

    public bool HasResource(Gvk gvk)
    {
        ArgumentNullException.ThrowIfNull(gvk);
        return _resources.Any(r => gvk.IsEqualTo(r.Gvk));
    }

    public Resource GetResource(Gvk gvk)
    {
        ArgumentNullException.ThrowIfNull(gvk);
        foreach (var res in _resources)
        {
            if (gvk.IsEqualTo(res.Gvk))
            {
                var copy = res.Copy();
                if (string.IsNullOrEmpty(copy.Plural))
                {
                    copy.Plural = Resource.RegularPlural(copy.Kind);
                }

                return copy;
            }
        }

        throw new ResourceNotFoundException(gvk);
    }

    public IReadOnlyList<Resource> GetResources()
    {
        var result = new List<Resource>(_resources.Count);
        foreach (var res in _resources)
        {
            var copy = res.Copy();
            if (string.IsNullOrEmpty(copy.Plural))
            {
                copy.Plural = Resource.RegularPlural(copy.Kind);
            }

            result.Add(copy);
        }

        return result;
    }

    public void AddResource(Resource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        var copy = resource.Copy();
        if (string.Equals(copy.Plural, Resource.RegularPlural(copy.Kind), StringComparison.Ordinal))
        {
            copy.Plural = string.Empty;
        }

        if (HasResource(copy.Gvk))
        {
            throw new InvalidOperationException($"Resource '{copy.Gvk}' already exists.");
        }

        _resources.Add(copy);
    }

    public void UpdateResource(Resource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        var copy = resource.Copy();
        if (string.Equals(copy.Plural, Resource.RegularPlural(copy.Kind), StringComparison.Ordinal))
        {
            copy.Plural = string.Empty;
        }

        for (var i = 0; i < _resources.Count; i++)
        {
            if (_resources[i].Gvk.IsEqualTo(copy.Gvk))
            {
                var existing = _resources[i].Copy();
                if (string.Equals(existing.Plural, Resource.RegularPlural(existing.Kind), StringComparison.Ordinal))
                {
                    existing.Plural = string.Empty;
                }

                existing.Update(copy);
                _resources[i] = existing;
                return;
            }
        }

        _resources.Add(copy);
    }

    public bool HasGroup(string group)
    {
        return _resources.Any(r => string.Equals(group, r.Group, StringComparison.OrdinalIgnoreCase));
    }

    public IReadOnlyList<string> ListCrdVersions()
    {
        var versions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var res in _resources)
        {
            if (res.Api is not null && !string.IsNullOrEmpty(res.Api.CrdVersion))
            {
                versions.Add(res.Api.CrdVersion);
            }
        }

        return versions.OrderBy(v => v, StringComparer.Ordinal).ToArray();
    }

    public IReadOnlyList<string> ListWebhookVersions()
    {
        var versions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var res in _resources)
        {
            if (res.Webhooks is not null && !string.IsNullOrEmpty(res.Webhooks.WebhookVersion))
            {
                versions.Add(res.Webhooks.WebhookVersion);
            }
        }

        return versions.OrderBy(v => v, StringComparer.Ordinal).ToArray();
    }

    public bool HasPluginConfig(string key) => TryGetPluginNode(key, out _, out _);

    public T DecodePluginConfig<T>(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        if (!TryGetPluginNode(key, out var actualKey, out var node))
        {
            throw new PluginKeyNotFoundException(key);
        }

        if (node is not null && KubeJsonSerializer.Deserialize<T>(node.ToJsonString()) is { } value)
        {
            return value;
        }

        throw new ConfigUnmarshalException($"Failed to decode plugin configuration for key '{actualKey}' into {typeof(T).Name}.");
    }

    public bool TryDecodePluginConfig<T>(string key, out T? configObj)
    {
        configObj = default;
        if (string.IsNullOrEmpty(key) || !TryGetPluginNode(key, out _, out var node) || node is null)
        {
            return false;
        }

        try
        {
            configObj = KubeJsonSerializer.Deserialize<T>(node.ToJsonString());
            return configObj is not null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return false;
        }
    }

    public void EncodePluginConfig<T>(string key, T configObj)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);

        JsonNode encodedNode;
        if (configObj is null)
        {
            encodedNode = new JsonObject();
        }
        else if (configObj is JsonNode existingNode)
        {
            encodedNode = existingNode.DeepClone();
        }
        else
        {
            var json = KubeJsonSerializer.Serialize(configObj);
            encodedNode = JsonNode.Parse(json) ?? new JsonObject();
        }

        // 1. Exact key match: update in place and mark as explicitly encoded.
        if (_plugins.ContainsKey(key))
        {
            _plugins[key] = encodedNode;
            _deserializedPluginKeys.Remove(key);
            return;
        }

        if (_plugins.Count > 0 &&
            PluginKey.TryParseValidPluginKey(key, out var keyName, out var hasVersion, out var parsedVersion))
        {
            // A bare spelling can update a lone canonical key in place. Only rename a
            // bare key if it came from YAML and has not been explicitly encoded since.
            if (hasVersion &&
                PluginKey.TryResolveSingleVersionKey(_plugins.Keys, keyName, parsedVersion, out var existingSameNameKey))
            {
                var canonicalSameNameKey = PluginKey.Key(keyName, parsedVersion);
                if (existingSameNameKey == canonicalSameNameKey)
                {
                    key = canonicalSameNameKey;
                }
                else if (_deserializedPluginKeys.Remove(existingSameNameKey))
                {
                    _plugins.Remove(existingSameNameKey);
                    key = canonicalSameNameKey;
                }
            }
            else if (PluginKey.IsCubebuilderDomainName(keyName) &&
                     TryGetLegacyAliasForMigration(key, out var oldAliasKey))
            {
                _plugins.Remove(oldAliasKey);
                _deserializedPluginKeys.Remove(oldAliasKey);
            }
        }

        _plugins[key] = encodedNode;
        _deserializedPluginKeys.Remove(key);
    }

    private bool TryGetPluginNode(string key, out string actualKey, out JsonNode? node)
    {
        node = null;
        return PluginKey.TryResolveConfigKeyCore(_plugins.Keys, key, out actualKey, _pluginChain) &&
               _plugins.TryGetValue(actualKey, out node);
    }

    private bool TryGetSoleAliasForMigration(string key, out string aliasKey)
    {
        // Reads prefer the canonical version spelling, but migration requires exactly one
        // stored entry, even when two keys differ only by the version prefix.
        if (TryGetPluginNode(key, out var resolved, out _) &&
            !_plugins.Keys.Any(other => other != resolved && PluginKey.AreAliases(other, key)))
        {
            aliasKey = resolved;
            return true;
        }

        aliasKey = string.Empty;
        return false;
    }

    private bool TryGetLegacyAliasForMigration(string key, out string oldAliasKey)
    {
        return TryGetSoleAliasForMigration(key, out oldAliasKey) &&
               _deserializedPluginKeys.Contains(oldAliasKey) &&
               PluginKey.TryParseValidPluginKey(oldAliasKey, out var oldName, out _, out _) &&
               PluginKey.IsKubebuilderDomainName(oldName);
    }

    private bool ShouldSkipMigratedKeyOnCopy(
        ConfigV3 source,
        string sourceKey,
        HashSet<string> preExistingTargetKeys)
    {
        if (!source._deserializedPluginKeys.Contains(sourceKey))
        {
            return false;
        }

        // An exact read would hide a second spelling in the source. Count both
        // spellings independently of any cross-domain aliases on either side.
        if (PluginKey.TryParseValidPluginKey(sourceKey, out var name, out var hasVersion, out var version) &&
            hasVersion && PluginKey.TryResolveSingleVersionKey(preExistingTargetKeys, name, version, out _))
        {
            return PluginKey.TryResolveSingleVersionKey(source._plugins.Keys, name, version, out _);
        }

        // Only omit a legacy key if it would migrate on encode and still resolves to
        // that one pre-existing registration through the target's normal read path.
        return TryGetSoleAliasForMigration(sourceKey, out var targetKey) &&
               preExistingTargetKeys.Contains(targetKey) &&
               PluginKey.TryParseValidPluginKey(targetKey, out var targetName, out _, out _) &&
               PluginKey.IsCubebuilderDomainName(targetName) &&
               source.TryGetLegacyAliasForMigration(targetKey, out var legacyKey) &&
               legacyKey == sourceKey;
    }

    public string SerializeYaml()
    {
        try
        {
            var dto = ToWireDto();
            var json = KubeJsonSerializer.Serialize(dto);
            return KubeYamlSerializer.JsonToYaml(json, quoteNecessaryStrings: true);
        }
        catch (Exception ex) when (ex is not ConfigMarshalException)
        {
            throw new ConfigMarshalException($"Error marshalling project configuration: {ex.Message}", ex);
        }
    }

    public void DeserializeYaml(string yaml)
    {
        try
        {
            var json = KubeYamlSerializer.YamlToJson(yaml);
            if (string.IsNullOrWhiteSpace(json) || json == "null")
            {
                throw new ConfigUnmarshalException("Project configuration YAML is empty.");
            }

            var dto = KubeJsonSerializer.Deserialize<ConfigV3WireDto>(json)
                      ?? throw new ConfigUnmarshalException("Failed to deserialize project configuration.");

            ApplyWireDto(dto);
        }
        catch (ConfigUnmarshalException)
        {
            throw;
        }
        catch (UnsupportedVersionException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ConfigUnmarshalException($"Error unmarshalling project configuration: {ex.Message}", ex);
        }
    }

    private ConfigV3WireDto ToWireDto()
    {
        List<ResourceWireDto>? resourceDtos = null;
        if (_resources.Count > 0)
        {
            resourceDtos = new List<ResourceWireDto>(_resources.Count);
            foreach (var original in _resources)
            {
                // Migrate on a copy so serialization leaves in-memory state unchanged.
                var res = original.Copy();
                res.Migrate();

                var api = res.Api is not null && !res.Api.IsEmpty() ? res.Api : null;
                var webhooks = res.Webhooks is not null && !res.Webhooks.IsEmpty() ? res.Webhooks : null;
                var controllers = res.Controllers is not null && !res.Controllers.IsEmpty()
                    ? res.Controllers.Entries.ToList()
                    : null;

                resourceDtos.Add(new ResourceWireDto
                {
                    Api = api,
                    Controllers = controllers,
                    Core = res.Core ? true : null,
                    Domain = NullIfEmpty(res.Domain),
                    External = res.External ? true : null,
                    Group = NullIfEmpty(res.Group),
                    Kind = NullIfEmpty(res.Kind),
                    Module = NullIfEmpty(res.Package),
                    Path = NullIfEmpty(res.Path),
                    Plural = NullIfEmpty(res.Plural),
                    Version = NullIfEmpty(res.Version),
                    Webhooks = webhooks
                });
            }
        }

        Dictionary<string, JsonNode?>? pluginsDto = null;
        if (_plugins.Count > 0)
        {
            pluginsDto = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            foreach (var (k, v) in _plugins.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                pluginsDto[k] = v?.DeepClone();
            }
        }

        return new ConfigV3WireDto
        {
            CliVersion = NullIfEmpty(CliVersion),
            Domain = NullIfEmpty(Domain),
            Layout = _pluginChain.Count > 0 ? [.. _pluginChain] : null,
            MultiGroup = _multiGroup ? true : null,
            Namespaced = _namespaced ? true : null,
            Plugins = pluginsDto,
            ProjectName = NullIfEmpty(ProjectName),
            Repo = NullIfEmpty(Repository),
            Resources = resourceDtos,
            Version = Version
        };
    }

    private void ApplyWireDto(ConfigV3WireDto dto)
    {
        if (!dto.Version.HasValue)
        {
            throw new ConfigUnmarshalException("Project configuration is missing the required 'version' field.");
        }

        var parsedVersion = dto.Version.Value;
        parsedVersion.Validate();
        if (parsedVersion != ProjectVersion.V3)
        {
            throw new UnsupportedVersionException(parsedVersion);
        }

        var newPluginChain = new List<string>();
        if (dto.Layout is { Count: > 0 })
        {
            newPluginChain.AddRange(dto.Layout);
        }

        var newResources = new List<Resource>();
        if (dto.Resources is { Count: > 0 })
        {
            foreach (var r in dto.Resources)
            {
                if (r is null)
                {
                    throw new ConfigUnmarshalException("Project configuration contains a null resource entry.");
                }

                var controllerEntries = r.Controllers?
                    .Where(static entry => entry is not null)
                    .ToList();

                var res = new Resource
                {
                    Gvk = new Gvk(
                        r.Group ?? string.Empty,
                        r.Domain ?? string.Empty,
                        r.Version ?? string.Empty,
                        r.Kind ?? string.Empty),
                    Plural = r.Plural ?? string.Empty,
                    Path = r.Path ?? string.Empty,
                    Api = r.Api?.Copy(),
                    Controller = r.Controller ?? false,
                    Controllers = controllerEntries is { Count: > 0 } ? new ResourceControllers(controllerEntries) : null,
                    Webhooks = r.Webhooks?.Copy(),
                    External = r.External ?? false,
                    Package = !string.IsNullOrEmpty(r.Module) ? r.Module : (r.Package ?? string.Empty),
                    Core = r.Core ?? false
                };
                newResources.Add(res);
            }
        }

        var newPlugins = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        if (dto.Plugins is { Count: > 0 })
        {
            foreach (var (k, v) in dto.Plugins)
            {
                newPlugins[k] = v?.DeepClone();
            }
        }

        Version = parsedVersion;
        CliVersion = dto.CliVersion ?? string.Empty;
        Domain = dto.Domain ?? string.Empty;
        Repository = dto.Repo ?? string.Empty;
        ProjectName = dto.ProjectName ?? string.Empty;
        _multiGroup = dto.MultiGroup ?? false;
        _namespaced = dto.Namespaced ?? false;

        _pluginChain.Clear();
        _pluginChain.AddRange(newPluginChain);

        _resources.Clear();
        _resources.AddRange(newResources);

        _plugins.Clear();
        _deserializedPluginKeys.Clear();
        foreach (var (k, v) in newPlugins)
        {
            _plugins[k] = v;
            _deserializedPluginKeys.Add(k);
        }
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    internal sealed class ConfigV3WireDto
    {
        [JsonPropertyName("cliVersion")]
        [JsonConverter(typeof(ScalarStringConverter))]
        public string? CliVersion { get; set; }

        [JsonPropertyName("domain")]
        [JsonConverter(typeof(ScalarStringConverter))]
        public string? Domain { get; set; }

        [JsonPropertyName("layout")]
        [JsonConverter(typeof(StringOrStringListConverter))]
        public List<string>? Layout { get; set; }

        [JsonPropertyName("multigroup")]
        public bool? MultiGroup { get; set; }

        [JsonPropertyName("namespaced")]
        public bool? Namespaced { get; set; }

        [JsonPropertyName("plugins")]
        public Dictionary<string, JsonNode?>? Plugins { get; set; }

        [JsonPropertyName("projectName")]
        [JsonConverter(typeof(ScalarStringConverter))]
        public string? ProjectName { get; set; }

        [JsonPropertyName("repo")]
        [JsonConverter(typeof(ScalarStringConverter))]
        public string? Repo { get; set; }

        [JsonPropertyName("resources")]
        public List<ResourceWireDto>? Resources { get; set; }

        [JsonPropertyName("version")]
        public ProjectVersion? Version { get; set; }
    }

    internal sealed class ResourceWireDto
    {
        [JsonPropertyName("api")]
        public ResourceApi? Api { get; set; }

        [JsonPropertyName("controller")]
        public bool? Controller { get; set; }

        [JsonPropertyName("controllers")]
        public List<ControllerEntry>? Controllers { get; set; }

        [JsonPropertyName("core")]
        public bool? Core { get; set; }

        [JsonPropertyName("domain")]
        [JsonConverter(typeof(ScalarStringConverter))]
        public string? Domain { get; set; }

        [JsonPropertyName("external")]
        public bool? External { get; set; }

        [JsonPropertyName("group")]
        [JsonConverter(typeof(ScalarStringConverter))]
        public string? Group { get; set; }

        [JsonPropertyName("kind")]
        [JsonConverter(typeof(ScalarStringConverter))]
        public string? Kind { get; set; }

        [JsonPropertyName("module")]
        [JsonConverter(typeof(ScalarStringConverter))]
        public string? Module { get; set; }

        [JsonPropertyName("package")]
        [JsonConverter(typeof(ScalarStringConverter))]
        public string? Package { get; set; }

        [JsonPropertyName("path")]
        [JsonConverter(typeof(ScalarStringConverter))]
        public string? Path { get; set; }

        [JsonPropertyName("plural")]
        [JsonConverter(typeof(ScalarStringConverter))]
        public string? Plural { get; set; }

        [JsonPropertyName("version")]
        [JsonConverter(typeof(ScalarStringConverter))]
        public string? Version { get; set; }

        [JsonPropertyName("webhooks")]
        public ResourceWebhooks? Webhooks { get; set; }
    }

    internal sealed class ScalarStringConverter : JsonConverter<string?>
    {
        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType switch
            {
                JsonTokenType.String => reader.GetString(),
                JsonTokenType.Number => JsonElement.ParseValue(ref reader).GetRawText(),
                JsonTokenType.True => "true",
                JsonTokenType.False => "false",
                _ => throw new JsonException($"Expected a scalar string, got {reader.TokenType}.")
            };

        public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value);
    }

    internal sealed class StringOrStringListConverter : JsonConverter<List<string>?>
    {
        public override List<string>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null)
            {
                return null;
            }

            if (reader.TokenType == JsonTokenType.String)
            {
                var single = reader.GetString();
                return string.IsNullOrEmpty(single) ? [] : [single];
            }

            if (reader.TokenType == JsonTokenType.StartArray)
            {
                var list = new List<string>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        var item = reader.GetString();
                        if (item is not null)
                        {
                            list.Add(item);
                        }
                    }
                    else
                    {
                        throw new JsonException($"Expected string element in layout array, got {reader.TokenType}.");
                    }
                }

                return list;
            }

            throw new JsonException($"Expected string or array for layout, got {reader.TokenType}.");
        }

        public override void Write(Utf8JsonWriter writer, List<string>? value, JsonSerializerOptions options)
        {
            if (value is null)
            {
                writer.WriteNullValue();
                return;
            }

            writer.WriteStartArray();
            foreach (var item in value)
            {
                writer.WriteStringValue(item);
            }

            writer.WriteEndArray();
        }
    }
}
