using Cubebuilder.Core.Model;

namespace Cubebuilder.Core.Config;

/// <summary>
/// C# equivalent of Kubebuilder's <c>pkg/config.Config</c> interface representing a project's <c>PROJECT</c> file.
/// </summary>
public interface IConfig
{
    ProjectVersion Version { get; }

    string CliVersion { get; set; }

    string Domain { get; set; }

    string Repository { get; set; }

    string ProjectName { get; set; }

    IReadOnlyList<string> PluginChain { get; }

    void SetPluginChain(IEnumerable<string> pluginChain);

    bool HasPluginInChain(string key);

    bool IsMultiGroup();

    void SetMultiGroup();

    void ClearMultiGroup();

    bool IsNamespaced();

    void SetNamespaced();

    void ClearNamespaced();

    int ResourcesLength();

    bool HasResource(Gvk gvk);

    Resource GetResource(Gvk gvk);

    IReadOnlyList<Resource> GetResources();

    /// <summary>Adds a resource. Throws <see cref="InvalidOperationException"/> for a duplicate GVK.</summary>
    void AddResource(Resource resource);

    /// <summary>Merges a resource into the existing GVK or adds it when absent.</summary>
    void UpdateResource(Resource resource);

    bool HasGroup(string group);

    IReadOnlyList<string> ListCrdVersions();

    IReadOnlyList<string> ListWebhookVersions();

    bool HasPluginConfig(string key);

    T DecodePluginConfig<T>(string key);

    bool TryDecodePluginConfig<T>(string key, out T? configObj);

    void EncodePluginConfig<T>(string key, T configObj);

    string SerializeYaml();

    void DeserializeYaml(string yaml);
}
