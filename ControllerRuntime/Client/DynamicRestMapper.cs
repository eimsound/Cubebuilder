using System.Text.Json;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;

namespace ControllerRuntime.Client;

/// <summary>
/// Resolved Kubernetes REST mapping between a <see cref="GroupVersionKind"/>,
/// its plural <see cref="GroupVersionResource"/> endpoint, and its <see cref="ResourceScope"/>.
/// Mirrors <c>k8s.io/apimachinery/pkg/api/meta.RESTMapping</c>.
/// </summary>
public readonly record struct RestMapping(
    GroupVersionKind Gvk,
    GroupVersionResource Gvr,
    ResourceScope Scope,
    bool HasStatusSubresource = false)
{
    public bool IsNamespaced => Scope == ResourceScope.Namespaced;
}

/// <summary>
/// Maps Kubernetes <see cref="GroupVersionKind"/> and <see cref="GroupVersionResource"/> descriptors
/// to their server resource endpoints and scopes.
/// Mirrors <c>k8s.io/apimachinery/pkg/api/meta.RESTMapper</c>.
/// </summary>
public interface IRestMapper
{
    ValueTask<RestMapping?> TryMapAsync(GroupVersionKind gvk, CancellationToken cancellationToken = default);
    ValueTask<RestMapping?> TryMapAsync(GroupVersionResource gvr, CancellationToken cancellationToken = default);
    void Reset();
}

/// <summary>
/// AOT-safe dynamic discovery RESTMapper querying <c>/api/v1</c> and <c>/apis</c> -&gt; <c>/apis/{group}/{version}</c>.
/// Thread-safely caches <see cref="GroupVersionKind"/> &lt;-&gt; <see cref="GroupVersionResource"/> mappings and lazily
/// refreshes on cache misses with rate-limited discovery throttling.
/// Mirrors <c>sigs.k8s.io/controller-runtime/pkg/client/apiutil.NewDynamicRESTMapper</c>.
/// </summary>
public sealed class DynamicRestMapper : IRestMapper
{
    private readonly KubeHttpTransport _transport;
    private readonly TimeSpan _minRefreshInterval;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _discoveryLock = new(1, 1);
    private readonly Dictionary<GroupVersion, List<RestMapping>> _resourcesByGv = new();
    private readonly Dictionary<string, HashSet<string>> _knownGroupVersions = new(StringComparer.Ordinal);
    private readonly Dictionary<GroupVersion, long> _lastGroupVersionRefreshTs = new();
    private volatile MapperSnapshot _snapshot = MapperSnapshot.Empty;
    private long? _lastGroupsRefreshTs;

    private sealed record MapperSnapshot(
        Dictionary<GroupVersionKind, RestMapping> ByGvk,
        Dictionary<GroupVersionResource, RestMapping> ByGvr)
    {
        public static readonly MapperSnapshot Empty = new([], []);
    }

    public DynamicRestMapper(
        KubeHttpTransport transport,
        TimeSpan? minRefreshInterval = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        var refresh = minRefreshInterval ?? TimeSpan.FromSeconds(5);
        if (refresh < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(minRefreshInterval), "Refresh interval must be non-negative.");
        }

        _transport = transport;
        _minRefreshInterval = refresh;
        _timeProvider = timeProvider ?? transport.TimeProvider;
    }

    public ValueTask<RestMapping?> TryMapAsync(GroupVersionKind gvk, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(gvk.Version) || string.IsNullOrWhiteSpace(gvk.Kind))
        {
            return ValueTask.FromResult<RestMapping?>(null);
        }

        if (_snapshot.ByGvk.TryGetValue(gvk, out var cached))
        {
            return ValueTask.FromResult<RestMapping?>(cached);
        }

        return DiscoverAndMapByGvkAsync(gvk, cancellationToken);
    }

    public ValueTask<RestMapping?> TryMapAsync(GroupVersionResource gvr, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(gvr.Version) || string.IsNullOrWhiteSpace(gvr.Resource))
        {
            return ValueTask.FromResult<RestMapping?>(null);
        }

        if (_snapshot.ByGvr.TryGetValue(gvr, out var cached))
        {
            return ValueTask.FromResult<RestMapping?>(cached);
        }

        return DiscoverAndMapByGvrAsync(gvr, cancellationToken);
    }

    public void Reset()
    {
        _discoveryLock.Wait();
        try
        {
            _resourcesByGv.Clear();
            _knownGroupVersions.Clear();
            _lastGroupVersionRefreshTs.Clear();
            _lastGroupsRefreshTs = null;
            _snapshot = MapperSnapshot.Empty;
        }
        finally
        {
            _discoveryLock.Release();
        }
    }

    private async ValueTask<RestMapping?> DiscoverAndMapByGvkAsync(GroupVersionKind gvk, CancellationToken cancellationToken)
    {
        await _discoveryLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_snapshot.ByGvk.TryGetValue(gvk, out var cached))
            {
                return cached;
            }

            await RefreshGroupVersionLockedAsync(gvk.GroupVersion, cancellationToken).ConfigureAwait(false);
            return _snapshot.ByGvk.TryGetValue(gvk, out var discovered) ? discovered : null;
        }
        finally
        {
            _discoveryLock.Release();
        }
    }

    private async ValueTask<RestMapping?> DiscoverAndMapByGvrAsync(GroupVersionResource gvr, CancellationToken cancellationToken)
    {
        await _discoveryLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_snapshot.ByGvr.TryGetValue(gvr, out var cached))
            {
                return cached;
            }

            await RefreshGroupVersionLockedAsync(gvr.GroupVersion, cancellationToken).ConfigureAwait(false);
            return _snapshot.ByGvr.TryGetValue(gvr, out var discovered) ? discovered : null;
        }
        finally
        {
            _discoveryLock.Release();
        }
    }

    private async Task RefreshGroupVersionLockedAsync(GroupVersion gv, CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetTimestamp();
        if (_lastGroupVersionRefreshTs.TryGetValue(gv, out var lastGvTs) &&
            _timeProvider.GetElapsedTime(lastGvTs, now) < _minRefreshInterval)
        {
            return;
        }

        if (string.IsNullOrEmpty(gv.Group))
        {
            var coreList = await FetchResourceListAsync(gv, cancellationToken).ConfigureAwait(false);
            _lastGroupVersionRefreshTs[gv] = _timeProvider.GetTimestamp();

            if (coreList is null)
            {
                if (_resourcesByGv.Remove(gv))
                {
                    RebuildSnapshotLocked();
                }

                return;
            }

            ReplaceGroupVersionMappingsLocked(gv, coreList);

            return;
        }

        if (!IsGroupVersionKnownLocked(gv))
        {
            if (_lastGroupsRefreshTs is { } lastGroupsTs &&
                _timeProvider.GetElapsedTime(lastGroupsTs, now) < _minRefreshInterval)
            {
                return;
            }

            var groupList = await FetchDiscoveryAsync<V1APIGroupList>(
                "/apis", "APIGroupList", "groups", IsGroup, cancellationToken).ConfigureAwait(false);
            _lastGroupsRefreshTs = _timeProvider.GetTimestamp();

            if (groupList is null)
            {
                _knownGroupVersions.Clear();
                if (PurgeNonCoreGroupVersionsLocked())
                {
                    RebuildSnapshotLocked();
                }

                return;
            }

            UpdateKnownGroupsAndPurgeStaleLocked(groupList);

            if (!IsGroupVersionKnownLocked(gv))
            {
                return;
            }
        }

        var resourceList = await FetchResourceListAsync(gv, cancellationToken).ConfigureAwait(false);
        _lastGroupVersionRefreshTs[gv] = _timeProvider.GetTimestamp();

        if (resourceList is null)
        {
            RemoveKnownGroupVersionLocked(gv);
            _lastGroupsRefreshTs = null;
            if (_resourcesByGv.Remove(gv))
            {
                RebuildSnapshotLocked();
            }

            return;
        }

        ReplaceGroupVersionMappingsLocked(gv, resourceList);
    }

    private bool IsGroupVersionKnownLocked(GroupVersion gv) =>
        _knownGroupVersions.TryGetValue(gv.Group, out var versions) && versions.Contains(gv.Version);

    private void RemoveKnownGroupVersionLocked(GroupVersion gv)
    {
        if (_knownGroupVersions.TryGetValue(gv.Group, out var versions))
        {
            versions.Remove(gv.Version);
            if (versions.Count == 0)
            {
                _knownGroupVersions.Remove(gv.Group);
            }
        }
    }

    private bool PurgeNonCoreGroupVersionsLocked()
    {
        var removedAny = false;
        foreach (var existingGv in _resourcesByGv.Keys.ToArray())
        {
            if (!string.IsNullOrEmpty(existingGv.Group))
            {
                _resourcesByGv.Remove(existingGv);
                _lastGroupVersionRefreshTs.Remove(existingGv);
                removedAny = true;
            }
        }

        return removedAny;
    }

    private void UpdateKnownGroupsAndPurgeStaleLocked(V1APIGroupList groupList)
    {
        _knownGroupVersions.Clear();
        foreach (var group in groupList.Groups)
        {
            if (string.IsNullOrEmpty(group?.Name))
            {
                continue;
            }

            if (!_knownGroupVersions.TryGetValue(group.Name, out var versions))
            {
                versions = new HashSet<string>(StringComparer.Ordinal);
                _knownGroupVersions[group.Name] = versions;
            }

            if (group.Versions is not null)
            {
                foreach (var v in group.Versions)
                {
                    if (!string.IsNullOrEmpty(v?.Version))
                    {
                        versions.Add(v.Version);
                    }
                }
            }

            if (!string.IsNullOrEmpty(group.PreferredVersion?.Version))
            {
                versions.Add(group.PreferredVersion.Version);
            }
        }

        var removedAny = false;
        foreach (var existingGv in _resourcesByGv.Keys.ToArray())
        {
            if (!string.IsNullOrEmpty(existingGv.Group) && !IsGroupVersionKnownLocked(existingGv))
            {
                _resourcesByGv.Remove(existingGv);
                _lastGroupVersionRefreshTs.Remove(existingGv);
                removedAny = true;
            }
        }

        if (removedAny)
        {
            RebuildSnapshotLocked();
        }
    }

    private async Task<V1APIResourceList?> FetchResourceListAsync(GroupVersion gv, CancellationToken cancellationToken)
    {
        var version = Uri.EscapeDataString(gv.Version);
        var path = string.IsNullOrEmpty(gv.Group)
            ? $"/api/{version}"
            : $"/apis/{Uri.EscapeDataString(gv.Group)}/{version}";
        var list = await FetchDiscoveryAsync<V1APIResourceList>(
            path, "APIResourceList", "resources", IsResource, cancellationToken).ConfigureAwait(false);
        if (list is not null && list.GroupVersion != gv.ToString())
            throw new InvalidDataException($"Expected groupVersion '{gv}' in discovery response from {path}.");
        return list;
    }

    private async Task<T?> FetchDiscoveryAsync<T>(
        string path, string expectedKind, string collection, Func<JsonElement, bool> isValidEntry,
        CancellationToken cancellationToken) where T : class
    {
        try
        {
            JsonDocument doc;
            try
            {
                doc = await KubernetesRestHelper.GetStreamedAsync(_transport, path, null,
                    static (stream, token) => JsonDocument.ParseAsync(stream, cancellationToken: token),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (KubeApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                // Only an HTTP 404 is authoritative negative discovery.
                return null;
            }

            using var ownedDocument = doc;
            var root = doc.RootElement;
            var kind = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("kind", out var value)
                && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (kind == "Status")
                throw KubernetesRestHelper.ParseStatusElement(root);
            if (kind != expectedKind || !root.TryGetProperty(collection, out var entries) ||
                entries.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException($"Expected {expectedKind} with a {collection} array from {path}.");

            // Validate before deserialization. Missing non-nullable booleans otherwise become false.
            foreach (var entry in entries.EnumerateArray())
            {
                if (!HasString(entry, "name") || !isValidEntry(entry))
                    throw new InvalidDataException($"Invalid entry in {expectedKind} from {path}.");
            }

            return root.Deserialize(KubeJsonSerializer.GetTypeInfo<T>())
                ?? throw new InvalidDataException($"Invalid {expectedKind} from {path}.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Invalid {expectedKind} from {path}.", ex);
        }
    }

    private static bool HasString(JsonElement entry, string property) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString());

    private static bool IsResource(JsonElement entry) =>
        HasString(entry, "kind") && entry.TryGetProperty("namespaced", out var scope) &&
        scope.ValueKind is JsonValueKind.True or JsonValueKind.False;

    private static bool IsGroup(JsonElement entry)
    {
        var group = entry.GetProperty("name").GetString()!;
        return entry.TryGetProperty("versions", out var versions) && versions.ValueKind == JsonValueKind.Array &&
            versions.GetArrayLength() > 0 && versions.EnumerateArray().All(v => IsGroupVersion(group, v)) &&
            (!entry.TryGetProperty("preferredVersion", out var preferred) || IsGroupVersion(group, preferred));
    }

    private static bool IsGroupVersion(string group, JsonElement entry)
    {
        if (!HasString(entry, "version") || !HasString(entry, "groupVersion"))
            return false;

        var version = entry.GetProperty("version").GetString()!;
        return entry.GetProperty("groupVersion").ValueEquals(new GroupVersion(group, version).ApiVersion);
    }

    private void ReplaceGroupVersionMappingsLocked(GroupVersion gv, V1APIResourceList list)
    {
        if (list.Resources is null)
        {
            return;
        }

        var statusParents = new HashSet<string>(StringComparer.Ordinal);
        foreach (var resource in list.Resources)
        {
            if (string.IsNullOrWhiteSpace(resource?.Name))
            {
                continue;
            }

            var slash = resource.Name.IndexOf('/');
            if (slash > 0 && string.Equals(resource.Name[(slash + 1)..], "status", StringComparison.Ordinal))
            {
                statusParents.Add(resource.Name[..slash]);
            }
        }

        var mappings = new List<RestMapping>();
        foreach (var resource in list.Resources)
        {
            if (resource is null ||
                string.IsNullOrWhiteSpace(resource.Name) ||
                resource.Name.Contains('/') ||
                string.IsNullOrWhiteSpace(resource.Kind))
            {
                continue;
            }

            var gvk = gv.WithKind(resource.Kind);
            var gvr = gv.WithResource(resource.Name);
            var scope = resource.Namespaced ? ResourceScope.Namespaced : ResourceScope.Cluster;
            mappings.Add(new RestMapping(gvk, gvr, scope, statusParents.Contains(resource.Name)));
        }

        _resourcesByGv[gv] = mappings;
        RebuildSnapshotLocked();
    }

    private void RebuildSnapshotLocked()
    {
        var byGvk = new Dictionary<GroupVersionKind, RestMapping>();
        var byGvr = new Dictionary<GroupVersionResource, RestMapping>();

        foreach (var mappings in _resourcesByGv.Values)
        {
            foreach (var mapping in mappings)
            {
                byGvr[mapping.Gvr] = mapping;
                byGvk.TryAdd(mapping.Gvk, mapping);
            }
        }

        _snapshot = new MapperSnapshot(byGvk, byGvr);
    }
}
