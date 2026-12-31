using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using ControllerRuntime.Cache;
using k8s;
using k8s.Models;
using KubeMachinery.Apply;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;

namespace ControllerRuntime.Client;

/// <summary>
/// Type of watch event emitted by <see cref="InMemoryFakeClient"/>.
/// </summary>
public enum FakeWatchEventType
{
    Added,
    Modified,
    Deleted
}

/// <summary>
/// Event payload emitted whenever <see cref="InMemoryFakeClient"/> mutates an object.
/// </summary>
public sealed record FakeClientWatchEvent(
    FakeWatchEventType Type,
    GroupVersionKind Gvk,
    NamespacedName Key,
    JsonObject? OldObjectJson,
    JsonObject NewObjectJson);

/// <summary>
/// Fluent builder for creating a pre-populated <see cref="InMemoryFakeClient"/>.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/client/fake.ClientBuilder.
/// </summary>
public sealed class FakeClientBuilder
{
    private Scheme? _scheme;
    private readonly List<JsonObject> _schemas = [];
    private readonly List<IKubernetesObject<V1ObjectMeta>> _initialObjects = [];
    private readonly HashSet<Type> _statusSubresourceTypes = [];
    private readonly List<Action<InMemoryFakeClient>> _registrations = [];

    /// <summary>Register CRD merge schemas and subresources without seeding CRD objects.</summary>
    public FakeClientBuilder WithCrdSchemas(params V1CustomResourceDefinition[] crds)
    {
        ArgumentNullException.ThrowIfNull(crds);
        _schemas.AddRange(crds.Select(ResourceJson.CanonicalSnapshot));
        return this;
    }

    /// <summary>Register merge schemas and subresources from one or more multi-document CRD manifests.</summary>
    public FakeClientBuilder WithCrdYaml(params string[] crdYamlDocuments)
    {
        ArgumentNullException.ThrowIfNull(crdYamlDocuments);
        foreach (var yaml in crdYamlDocuments)
            foreach (var crd in UnstructuredObject.FromYamlDocuments(yaml))
                _schemas.Add(crd.Content);
        return this;
    }

    /// <summary>Seed the items of Kubernetes lists, including CRD definitions.</summary>
    public FakeClientBuilder WithLists<T>(params IItems<T>[] lists) where T : class, IKubernetesObject<V1ObjectMeta>
    {
        ArgumentNullException.ThrowIfNull(lists);
        foreach (var list in lists) WithObjects(list.Items);
        return this;
    }

    public FakeClientBuilder WithScheme(Scheme scheme)
    {
        ArgumentNullException.ThrowIfNull(scheme);
        _scheme = scheme;
        return this;
    }

    public FakeClientBuilder WithObjects(params IKubernetesObject<V1ObjectMeta>[] objects)
    {
        ArgumentNullException.ThrowIfNull(objects);
        _initialObjects.AddRange(objects);
        return this;
    }

    public FakeClientBuilder WithObjects(IEnumerable<IKubernetesObject<V1ObjectMeta>> objects)
    {
        ArgumentNullException.ThrowIfNull(objects);
        _initialObjects.AddRange(objects);
        return this;
    }

    public FakeClientBuilder WithStatusSubresources(params Type[] types)
    {
        ArgumentNullException.ThrowIfNull(types);
        foreach (var type in types)
        {
            _statusSubresourceTypes.Add(type);
        }

        return this;
    }

    public FakeClientBuilder WithStatusSubresource<T>() where T : class, IKubernetesObject<V1ObjectMeta>
    {
        _statusSubresourceTypes.Add(typeof(T));
        return this;
    }

    /// <summary>Configure CRD scale paths by GVK when source markers are unavailable at runtime.</summary>
    public FakeClientBuilder WithScaleSubresource(GroupVersionKind gvk, string specReplicasPath,
        string statusReplicasPath, string? labelSelectorPath = null)
    {
        var scale = ScaleSubresource.FromPaths(specReplicasPath, statusReplicasPath, labelSelectorPath);
        _registrations.Add(client => client.RegisterScale(gvk, scale));
        return this;
    }

    public FakeClientBuilder WithIndex<T>(string field, Func<T, IEnumerable<string>> extractor)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        ArgumentNullException.ThrowIfNull(extractor);
        _registrations.Add(client => client.IndexField(field, extractor));
        return this;
    }

    public InMemoryFakeClient Build()
    {
        var client = new InMemoryFakeClient(_scheme, _statusSubresourceTypes);

        foreach (var schema in _schemas) client.RegisterSchema(schema);
        foreach (var reg in _registrations)
        {
            reg(client);
        }

        foreach (var obj in _initialObjects)
        {
            client.SeedObject(obj);
        }

        return client;
    }
}

/// <summary>
/// Complete thread-safe in-memory Kubernetes API server implementation for operator unit tests.
/// Supports Scheme GVK mapping, ResourceVersion optimistic concurrency, Generation tracking,
/// Status subresource separation, FieldIndexes, Label/Field selectors, Finalizer deletion semantics,
/// MergePatch/JsonPatch/ApplyPatch, and live watch event subscriptions for <see cref="FakeCache"/>.
/// </summary>
public sealed partial class InMemoryFakeClient : IKubeClient
{
    private readonly Dictionary<GroupVersionKind, ScaleSubresource> _scales = [];
    private readonly FakeSmdSchemas _schemas = new();
    private readonly bool _defaultScheme;
    private static readonly Scheme BuiltIns = Scheme.CreateDefault();
    private readonly ConcurrentDictionary<GroupVersionKind, Type> _observedTypes = new();
    private readonly Lock _lock = new();
    private readonly Dictionary<(GroupVersionKind Gvk, NamespacedName Key), JsonObject> _store = new();
    private readonly HashSet<GroupVersionKind> _statusSubresourceGvks = [];
    private readonly Dictionary<(GroupVersionKind Gvk, string Field), Func<JsonObject, IEnumerable<string>>> _fieldExtractors = new();
    private readonly ConcurrentDictionary<Guid, (GroupVersionKind? FilterGvk, Action<FakeClientWatchEvent> Callback)> _subscribers = new();
    private long _resourceVersionCounter = 1000;

    public Scheme Scheme { get; }

    public event Action<FakeClientWatchEvent>? OnEvent;

    public InMemoryFakeClient(Scheme? scheme = null, IEnumerable<Type>? statusSubresourceTypes = null)
    {
        _defaultScheme = scheme is null;
        Scheme = scheme ?? Scheme.CreateDefault();
        if (statusSubresourceTypes is not null)
        {
            foreach (var type in statusSubresourceTypes)
            {
                if (Scheme.TryGetGvk(type, out var gvk))
                {
                    _statusSubresourceGvks.Add(gvk);
                }
            }
        }
    }

    public static FakeClientBuilder Builder() => new();

    /// <summary>
    /// Creates a <see cref="FakeCache"/> wired to receive live create/update/delete events from this fake client.
    /// </summary>
    public FakeCache CreateCache() => new(this);

    /// <summary>
    /// Subscribes to mutation events emitted by this fake client (optionally filtered to a specific GVK).
    /// </summary>
    public IDisposable Subscribe(Action<FakeClientWatchEvent> listener, GroupVersionKind? filterGvk = null)
    {
        ArgumentNullException.ThrowIfNull(listener);
        var id = Guid.NewGuid();
        _subscribers[id] = (filterGvk, listener);
        return new Subscription(() => _subscribers.TryRemove(id, out _));
    }

    internal IDisposable SubscribeWithSnapshot<T>(GroupVersionKind gvk, Action<IReadOnlyList<T>> seed, Action<FakeClientWatchEvent> listener)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        lock (_lock)
        {
            seed(ListCore<T>(gvk, null));
            return Subscribe(listener, gvk);
        }
    }

    public void EnableStatusSubresource<T>() where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var gvk = ResolveGvk(typeof(T), null);
        lock (_lock)
        {
            _statusSubresourceGvks.Add(gvk);
        }
    }

    public void IndexField<T>(string field, Func<T, IEnumerable<string>> extractor)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        ArgumentNullException.ThrowIfNull(extractor);

        var gvk = ResolveGvk(typeof(T), null);
        lock (_lock)
        {
            _fieldExtractors[(gvk, field)] = json =>
            {
                var typed = DeserializeObject<T>(json);
                return extractor(typed) ?? [];
            };
        }
    }

    internal void RegisterScale(GroupVersionKind gvk, ScaleSubresource scale) => _scales[gvk] = scale;

    internal void RegisterSchema(JsonObject crd) => _schemas.Register(crd);

    internal void SeedObject(IKubernetesObject<V1ObjectMeta> obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        var (gvk, json) = ResolveDocument(obj);
        var meta = NormalizeMetadata(gvk, json);
        ResourceJson.ValidateManagedFields(meta);
        var key = NormalizeKey(gvk, DocumentKey(json));

        if (string.IsNullOrEmpty(GetMetaString(meta, "uid")))
        {
            meta["uid"] = Guid.NewGuid().ToString();
        }

        if (meta["generation"] is null)
        {
            meta["generation"] = 1L;
        }

        if (meta["creationTimestamp"] is null)
        {
            meta["creationTimestamp"] = DateTime.UtcNow.ToString("O");
        }

        lock (_lock)
        {
            if (string.IsNullOrEmpty(GetMetaString(meta, "resourceVersion")))
                meta["resourceVersion"] = PendingResourceVersionLocked();
            ValidateCandidate(gvk, key, json, obj.GetType());
            var versions = FakeSmdSchemas.IsCrd(gvk) ? FakeSmdSchemas.ConvertCrd(json) : null;
            ControllerUtil.PopulateFromJson(obj, json);
            if (versions is not null) _schemas.Replace(key.Name, versions);
            if (long.TryParse(GetMetaString(meta, "resourceVersion"), out var seeded))
                _resourceVersionCounter = Math.Max(_resourceVersionCounter, seeded);
            _store[(gvk, key)] = json;
        }
    }

    public Task<T> GetAsync<T>(NamespacedName key, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        cancellationToken.ThrowIfCancellationRequested();
        var gvk = ResolveGvk(typeof(T), null);

        key = NormalizeKey(gvk, key);
        JsonObject? stored;
        lock (_lock)
        {
            _store.TryGetValue((gvk, key), out stored);
            stored = stored?.DeepClone() as JsonObject;
        }

        if (stored is null)
        {
            throw KubeApiException.NotFound(gvk.Kind, key.ToString());
        }

        return Task.FromResult(DeserializeObject<T>(stored));
    }

    public Task<UnstructuredObject> GetAsync(
        NamespacedName key,
        UnstructuredObject target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        cancellationToken.ThrowIfCancellationRequested();
        var (gvk, _) = ResolveDocument(target);

        key = NormalizeKey(gvk, key);
        JsonObject? stored;
        lock (_lock)
        {
            _store.TryGetValue((gvk, key), out stored);
            stored = stored?.DeepClone() as JsonObject;
        }

        if (stored is null)
        {
            throw KubeApiException.NotFound(gvk.Kind, key.ToString());
        }

        target.Content = stored;
        return Task.FromResult(target);
    }

    public Task<IReadOnlyList<T>> ListAsync<T>(ListOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        cancellationToken.ThrowIfCancellationRequested();
        var gvk = ResolveGvk(typeof(T), null);
        return Task.FromResult(ListCore<T>(gvk, options));
    }

    public Task<IReadOnlyList<UnstructuredObject>> ListAsync(
        GroupVersionKind gvk,
        ListOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (gvk.IsEmpty)
        {
            throw new ArgumentException("GroupVersionKind must specify version and kind.", nameof(gvk));
        }

        return Task.FromResult(ListCore<UnstructuredObject>(gvk, options));
    }

    private IReadOnlyList<T> ListCore<T>(GroupVersionKind gvk, ListOptions? options)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var ns = IsClusterScoped(gvk) ? null : options?.Namespace;
        var labelSelector = options?.GetEffectiveLabelSelector();
        var fieldReqs = options?.GetFieldRequirements() ?? [];

        List<JsonObject> matches = [];
        lock (_lock)
        {
            foreach (var ((storedGvk, key), storedJson) in _store)
            {
                if (storedGvk != gvk)
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(ns) && !string.Equals(key.Namespace, ns, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(labelSelector))
                {
                    var labels = ExtractLabels(storedJson);
                    if (!LabelSelectorMatcher.Matches(labelSelector, labels))
                    {
                        continue;
                    }
                }

                if (fieldReqs.Count > 0)
                {
                    if (!FieldSelectorMatcher.Matches(fieldReqs, field => ResolveFieldValuesLocked(gvk, storedJson, field)))
                    {
                        continue;
                    }
                }

                matches.Add((JsonObject)storedJson.DeepClone());
            }
        }

        if (options?.Limit is > 0 && matches.Count > options.Limit.Value)
        {
            matches = matches.Take(options.Limit.Value).ToList();
        }

        return matches.Select(DeserializeObject<T>).ToList();
    }

    public Task CreateAsync<T>(T obj, CreateOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        ArgumentNullException.ThrowIfNull(obj);
        FieldManager.Validate(options?.FieldManager);
        cancellationToken.ThrowIfCancellationRequested();

        var (gvk, json) = ResolveDocument(obj);
        var meta = NormalizeMetadata(gvk, json);

        var name = GetMetaString(meta, "name");
        var generateName = GetMetaString(meta, "generateName");
        if (string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(generateName))
        {
            name = generateName + Guid.NewGuid().ToString("N")[..6];
            meta["name"] = name;
        }

        if (string.IsNullOrEmpty(name))
        {
            throw KubeApiException.Invalid("metadata.name is required.");
        }

        var ns = GetMetaString(meta, "namespace");
        var key = NormalizeKey(gvk, new NamespacedName(ns, name));

        FakeClientWatchEvent? watchEvent;

        lock (_lock)
        {
            if (_store.ContainsKey((gvk, key)))
            {
                throw KubeApiException.AlreadyExists(gvk.Kind, key.ToString());
            }

            meta.Remove("deletionTimestamp");
            meta["uid"] = Guid.NewGuid().ToString();
            meta["generation"] = 1L;
            if (meta["creationTimestamp"] is null)
            {
                meta["creationTimestamp"] = DateTime.UtcNow.ToString("O");
            }

            ValidateIncoming(gvk, json, obj.GetType());
            // Drop status on Create when status subresource is enabled (mirrors Kubernetes API server behavior)
            if (HasStatusSubresourceLocked(gvk))
            {
                json.Remove("status");
            }

            ReconcileLocked(gvk, key, null, json, options?.FieldManager);
            watchEvent = WriteLocked(obj, gvk, key, null, json, options?.IsDryRun == true);
        }

        EmitEvent(watchEvent);
        return Task.CompletedTask;
    }

    public Task UpdateAsync<T>(T obj, UpdateOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        ArgumentNullException.ThrowIfNull(obj);
        FieldManager.Validate(options?.FieldManager);
        cancellationToken.ThrowIfCancellationRequested();

        var (gvk, incoming) = ResolveDocument(obj);
        var key = NormalizeKey(gvk, DocumentKey(incoming));
        FakeClientWatchEvent? watchEvent;
        lock (_lock)
        {
            if (!_store.TryGetValue((gvk, key), out var existing))
                throw KubeApiException.NotFound(gvk.Kind, key.ToString());

            watchEvent = UpdateLocked(obj, gvk, key, existing, incoming, options?.IsDryRun == true,
                requireVersion: true, options?.FieldManager);
        }

        EmitEvent(watchEvent);
        return Task.CompletedTask;
    }

    private FakeClientWatchEvent? UpdateLocked(IKubernetesObject<V1ObjectMeta> obj, GroupVersionKind gvk,
        NamespacedName key, JsonObject existing, JsonObject updated, bool dryRun, bool requireVersion, string? manager,
        JsonObject? apply = null, bool force = false)
    {
        ValidateIncoming(gvk, updated, obj.GetType());
        var previous = EnsureMetadataNode(existing);
        var metadata = NormalizeMetadata(gvk, updated);
        ValidateMetadata(previous, metadata);
        ValidateOptimisticConcurrency(gvk, key, existing, updated, requireVersion);

        metadata["uid"] = previous["uid"]?.DeepClone();
        metadata["creationTimestamp"] = previous["creationTimestamp"]?.DeepClone();
        if (previous["deletionTimestamp"] is { } timestamp)
            metadata["deletionTimestamp"] = timestamp.DeepClone();
        else
            metadata.Remove("deletionTimestamp");

        var separateStatus = HasStatusSubresourceLocked(gvk);
        if (separateStatus && apply is null)
        {
            if (existing.TryGetPropertyValue("status", out var status)) updated["status"] = status?.DeepClone();
            else updated.Remove("status");
        }

        ReconcileLocked(gvk, key, existing, updated, manager, apply, force, separateStatus);
        metadata["generation"] = GetGeneration(previous) + (HasSpecChanged(existing, updated) ? 1 : 0);
        return WriteLocked(obj, gvk, key, existing, updated, dryRun);
    }

    private FakeClientWatchEvent? WriteLocked(IKubernetesObject<V1ObjectMeta> obj, GroupVersionKind gvk,
        NamespacedName key, JsonObject? existing, JsonObject updated, bool dryRun)
    {
        // PopulateFromJson deserializes into a temporary instance before copying to the caller.
        // Both the stored type and the response must be valid before a write can finalize deletion.
        var metadata = EnsureMetadataNode(updated);
        metadata["resourceVersion"] = PendingResourceVersionLocked();
        ValidateCandidate(gvk, key, updated, obj.GetType());
        var versions = FakeSmdSchemas.IsCrd(gvk) ? FakeSmdSchemas.ConvertCrd(updated) : null;
        ControllerUtil.PopulateFromJson(obj, updated);
        if (dryRun) return null;

        _resourceVersionCounter++;
        var type = existing is null ? FakeWatchEventType.Added : FakeWatchEventType.Modified;
        if (existing is not null && ShouldFinalizeDeletion(metadata))
        {
            _store.Remove((gvk, key));
            type = FakeWatchEventType.Deleted;
        }
        else _store[(gvk, key)] = updated;
        if (versions is not null) _schemas.Replace(key.Name, type == FakeWatchEventType.Deleted ? [] : versions);

        return new FakeClientWatchEvent(type, gvk, key, existing?.DeepClone().AsObject(), updated.DeepClone().AsObject());
    }

    public Task DeleteAsync<T>(T obj, DeleteOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        ArgumentNullException.ThrowIfNull(obj);
        cancellationToken.ThrowIfCancellationRequested();

        var (gvk, document) = ResolveDocument(obj);
        var key = NormalizeKey(gvk, DocumentKey(document));
        FakeClientWatchEvent? change;
        lock (_lock) change = DeleteLocked(gvk, key, obj, options);
        EmitEvent(change);
        return Task.CompletedTask;
    }

    private FakeClientWatchEvent? DeleteLocked<T>(GroupVersionKind gvk, NamespacedName key, T obj, DeleteOptions? options)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        if (!_store.TryGetValue((gvk, key), out var existing))
        {
            throw KubeApiException.NotFound(gvk.Kind, key.ToString());
        }

        var existingMeta = EnsureMetadataNode(existing);

        if (!string.IsNullOrEmpty(options?.PreconditionsUid) &&
            !string.Equals(GetMetaString(existingMeta, "uid"), options.PreconditionsUid, StringComparison.Ordinal))
        {
            throw KubeApiException.Conflict(gvk.Kind, key.ToString(), "UID precondition failed.");
        }

        if (!string.IsNullOrEmpty(options?.PreconditionsResourceVersion) &&
            !string.Equals(GetMetaString(existingMeta, "resourceVersion"), options.PreconditionsResourceVersion, StringComparison.Ordinal))
        {
            throw KubeApiException.Conflict(gvk.Kind, key.ToString(), "ResourceVersion precondition failed.");
        }

        if (HasFinalizers(existingMeta))
        {
            var updated = (JsonObject)existing.DeepClone();
            var updatedMeta = EnsureMetadataNode(updated);
            if (updatedMeta["deletionTimestamp"] is null)
            {
                updatedMeta["deletionTimestamp"] = JsonSerializer.SerializeToNode(DateTime.UtcNow, KubeJsonSerializer.GetTypeInfo<DateTime>());
            }

            return WriteLocked(obj, gvk, key, existing, updated, options?.IsDryRun == true);
        }

        if (options?.IsDryRun == true) return null;
        var oldSnapshot = (JsonObject)existing.DeepClone();
        _store.Remove((gvk, key));
        if (FakeSmdSchemas.IsCrd(gvk)) _schemas.Replace(key.Name, []);
        return new FakeClientWatchEvent(FakeWatchEventType.Deleted, gvk, key, oldSnapshot, oldSnapshot);
    }

    public Task DeleteAllOfAsync<T>(DeleteAllOfOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entry = Scheme.TryGetEntry(typeof(T), out var found) && found is not null ? found :
            throw new KeyNotFoundException($"Type '{typeof(T).Name}' is not registered in Scheme.");
        var namespaced = entry.Scope == ResourceScope.Namespaced;
        var list = options?.ToListOptions() ?? new ListOptions();
        if (!namespaced) list.Namespace = null;
        KubernetesRestHelper.BuildCollectionPath(entry.Gvr, list.Namespace, namespaced);
        var delete = options?.ToDeleteOptions();
        List<FakeClientWatchEvent?> changes = [];
        lock (_lock)
        {
            foreach (var item in ListCore<T>(entry.Gvk, list))
                changes.Add(DeleteLocked(entry.Gvk, NormalizeKey(entry.Gvk, NamespacedName.FromObject(item)), item, delete));
        }
        foreach (var change in changes) EmitEvent(change);
        return Task.CompletedTask;
    }

    public Task PatchAsync<T>(T obj, IPatch patch, PatchOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        ArgumentNullException.ThrowIfNull(obj);
        ArgumentNullException.ThrowIfNull(patch);
        cancellationToken.ThrowIfCancellationRequested();

        var (gvk, document) = ResolveDocument(obj);
        var key = NormalizeKey(gvk, DocumentKey(document));
        var manager = patch.GetEffectiveFieldManager(options);
        FieldManager.Validate(manager);
        if (patch.Type == PatchType.ApplyPatch && string.IsNullOrEmpty(manager))
        {
            throw KubeApiException.Invalid("fieldManager is required for Server-Side Apply");
        }

        var patchBytes = GetPatchData(patch, obj, document);
        var patchNode = ParsePatch(patchBytes, gvk, obj);
        FakeClientWatchEvent? watchEvent;

        lock (_lock)
        {
            _store.TryGetValue((gvk, key), out var existing);
            // copyStatusFrom normally tracks an explicit null on apply-create.
            // A closed CRD schema may enable /status without declaring the field.
            if (patch.Type == PatchType.ApplyPatch && patchNode is JsonObject config && HasStatusSubresourceLocked(gvk))
            {
                if (existing?["status"] is { } status) config["status"] = status.DeepClone();
                else if (_schemas.AllowsStatus(gvk)) config["status"] = null;
                else config.Remove("status");
            }
            if (existing is not null)
            {
                var patched = ApplyPatchToNode(existing, patch.Type, patchNode, gvk, obj.GetType());
                watchEvent = UpdateLocked(obj, gvk, key, existing, patched, options?.IsDryRun == true,
                    requireVersion: false, manager, patch.Type == PatchType.ApplyPatch ? patchNode.AsObject() : null,
                    options?.Force == true);
            }
            else if (patch.Type == PatchType.ApplyPatch)
            {
                var applyDoc = patchNode as JsonObject
                               ?? throw KubeApiException.Invalid("ApplyPatch payload must be a JSON object.");
                EnsureIdentity(applyDoc, gvk);
                ResourceJson.ValidateMetadataConflicts(applyDoc, document);
                ValidateIncoming(gvk, applyDoc, obj.GetType(), applyCreate: true);
                var meta = NormalizeMetadata(gvk, applyDoc);
                if (GetMetaString(meta, "uid") is { Length: > 0 } uid)
                    throw KubeApiException.Conflict(gvk.Kind, key.ToString(),
                        $"uid mismatch: the provided object specified uid {uid}, and no existing object was found");
                if (meta["managedFields"] is not null) throw KubeApiException.Invalid("metadata.managedFields must be nil on apply.");
                if ((meta.ContainsKey("name") && GetMetaString(meta, "name") != key.Name) ||
                    (meta.ContainsKey("namespace") && GetMetaString(meta, "namespace") != key.Namespace))
                    throw KubeApiException.Invalid("Cannot patch resource identity.");
                meta["name"] = key.Name;
                if (!string.IsNullOrEmpty(key.Namespace)) meta["namespace"] = key.Namespace;
                meta["uid"] = Guid.NewGuid().ToString();
                meta["generation"] = 1L;
                meta["creationTimestamp"] = DateTime.UtcNow.ToString("O");
                // On creation the tracker records the original configuration
                // before converting the result to the scheme's Go wire shape.
                var schema = GetApplySchema(gvk);
                ReconcileLocked(gvk, key, null, applyDoc, manager, applyDoc);
                if (schema.Typed) schema.Wire.Normalize(applyDoc);
                watchEvent = WriteLocked(obj, gvk, key, null, applyDoc, options?.IsDryRun == true);
            }
            else throw KubeApiException.NotFound(gvk.Kind, key.ToString());
        }

        EmitEvent(watchEvent);
        return Task.CompletedTask;
    }

    public async Task ApplyAsync(IApplyConfiguration applyConfiguration, ApplyOptions? options = null, CancellationToken cancellationToken = default)
    {
        var prepared = ApplyConfigurationAdapter.Prepare(applyConfiguration, options);
        await PatchAsync(prepared.Envelope, prepared.Patch, prepared.PatchOptions, cancellationToken).ConfigureAwait(false);
        ApplyConfigurationAdapter.PopulateFromEnvelope(applyConfiguration, prepared.Envelope);
    }

    public IStatusWriter Status() => new FakeSubResourceClient(this, "status");

    public ISubResourceClient SubResource(string subResource)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subResource);
        return new FakeSubResourceClient(this, subResource);
    }

    private static byte[] GetPatchData(IPatch patch, IKubernetesObject<V1ObjectMeta> obj, JsonObject document)
    {
        if (patch is RawPatch) return patch.Data(obj);
        // Apply and merge must use the normalized snapshot. A CLR round trip
        // would serialize whole-second MicroTime values without their fraction.
        if (patch is MergeFromPatch merge) return merge.Data(document);
        if (obj is UnstructuredObject || patch is ApplyPatch) return patch.Data(new UnstructuredObject(document));

        // Give patch implementations an isolated snapshot, including scheme defaults.
        var copy = document.Deserialize(KubeJsonSerializer.GetTypeInfo(obj.GetType())) as IKubernetesObject<V1ObjectMeta>
            ?? throw KubeApiException.Invalid("Invalid patch target.");
        return patch.Data(copy);
    }

    private (GroupVersionKind Gvk, JsonObject Document) ResolveDocument(IKubernetesObject<V1ObjectMeta> obj)
    {
        var document = Snapshot(obj);
        var gvk = ResolveGvk(obj.GetType(), obj is UnstructuredObject ? new UnstructuredObject(document) : obj);
        EnsureIdentity(document, gvk);
        ValidateFieldNames(gvk, document, obj.GetType());
        return (gvk, document);
    }

    private JsonObject Snapshot(IKubernetesObject<V1ObjectMeta> obj)
    {
        JsonObject document;
        if (obj is UnstructuredObject)
        {
            document = ResourceJson.CanonicalSnapshot(obj);
            var typedCustom = KubernetesRestHelper.TryInferGvk(obj.GetType(), new UnstructuredObject(document), out var gvk, Scheme)
                && GetApplySchema(gvk).IsTypedCustom;
            ResourceJson.ValidateMetadataConflicts(document, identityOnly: typedCustom);
        }
        else document = ResourceJson.Snapshot(obj, Scheme);
        ResourceJson.ValidateMetadataTypes(document);
        return document;
    }

    private void ValidateFieldNames(GroupVersionKind gvk, JsonNode document, Type fallback)
    {
        // For registered Kubernetes types the Go wire schema handles unknown
        // fields, including case variants, at the appropriate conversion stage.
        var schema = GetApplySchema(gvk, fallback);
        if (schema.Typed && (schema.Info is not null || (schema.Wire.Model ?? schema.Wire.ConversionModel) is not null)) return;
        ResourceJson.ValidateFieldNames(document, ResourceType(gvk, fallback));
    }

    // Like dryPatch, decode the request before server-owned metadata or status can hide bad fields.
    private void ValidateIncoming(GroupVersionKind gvk, JsonObject document, Type targetType, bool applyCreate = false)
    {
        ValidateFieldNames(gvk, document, targetType);
        ResourceJson.ValidateMetadataTypes(document);
        document = ValidationDocument(gvk, document, applyCreate);
        ResourceJson.ValidateDocument(document, ResourceType(gvk, targetType));
    }

    private void ValidateCandidate(GroupVersionKind gvk, NamespacedName key, JsonObject document, Type? responseType)
    {
        CanonicalizeResource(document, gvk);
        ValidateFieldNames(gvk, document, responseType ?? typeof(UnstructuredObject));
        ResourceJson.ValidateMetadataTypes(document);
        if (DocumentKey(document) != key)
            throw KubeApiException.Invalid("Cannot change resource identity.");

        // An unstructured response or a scale projection can hide errors in the stored parent.
        var type = ResourceType(gvk, responseType);
        var validated = ValidationDocument(gvk, document);
        if (type != responseType) ResourceJson.ValidateDocument(validated, type);
    }

    private JsonObject ValidationDocument(GroupVersionKind gvk, JsonObject document, bool applyCreate = false)
    {
        // Validate a typed copy when the original must stay unstructured for
        // field ownership (create) or storage (unregistered built-in).
        var schema = GetApplySchema(gvk);
        if (schema.IsTypedCustom)
        {
            var projected = applyCreate ? document.DeepClone().AsObject() : document;
            schema.NormalizeCustom(projected, WireConversion.Validate);
            return projected;
        }
        if ((schema.Wire.Model ?? schema.Wire.ConversionModel) is null) return document;
        var copy = applyCreate || !schema.Typed;
        var input = copy ? document.DeepClone().AsObject() : document;
        NormalizeWire(gvk, schema.Wire, input, copy ? WireConversion.ApplyCreate : WireConversion.Validate);
        return input;
    }

    private void NormalizeWire(GroupVersionKind gvk, BuiltInApplySchema wire, JsonObject input, WireConversion mode)
    {
        try
        {
            wire.Normalize(input, mode);
        }
        catch (JsonException error) when (ResourceType(gvk) == typeof(UnstructuredObject) ||
            !KubeJsonSerializer.TryGetTypeInfo(ResourceType(gvk), out _))
        {
            throw KubeApiException.Invalid(error.Message);
        }
    }

    private static void CanonicalizeResource(JsonObject document, GroupVersionKind expected)
    {
        ResourceJson.Canonicalize(document);
        EnsureIdentity(document, expected);
    }

    private static void EnsureIdentity(JsonObject document, GroupVersionKind expected)
    {
        var version = GetMetaString(document, "apiVersion");
        var kind = GetMetaString(document, "kind");
        if ((version.Length != 0 && version != expected.ApiVersion) || (kind.Length != 0 && kind != expected.Kind))
            throw KubeApiException.Invalid("Cannot patch resource identity.");
        document["apiVersion"] = expected.ApiVersion;
        document["kind"] = expected.Kind;
    }

    private static void ValidateMetadata(JsonObject existing, JsonObject incoming)
    {
        if (GetMetaString(existing, "name") != GetMetaString(incoming, "name") ||
            GetMetaString(existing, "namespace") != GetMetaString(incoming, "namespace"))
            throw KubeApiException.Invalid("Cannot patch resource identity.");

        // Compare instants so a typed round trip can change the timestamp's spelling.
        var previous = existing["deletionTimestamp"];
        var nextTimestamp = incoming["deletionTimestamp"];
        if (!JsonNode.DeepEquals(previous, nextTimestamp) &&
            previous?.Deserialize(KubeJsonSerializer.GetTypeInfo<DateTimeOffset>()) !=
            nextTimestamp?.Deserialize(KubeJsonSerializer.GetTypeInfo<DateTimeOffset>()))
            throw KubeApiException.Invalid("metadata.deletionTimestamp field is immutable");

        if (previous is not null && incoming["finalizers"] is JsonArray next &&
            next.Any(item => existing["finalizers"] is not JsonArray old || !old.Any(f => JsonNode.DeepEquals(item, f))))
            throw KubeApiException.Invalid("Cannot add finalizers during deletion.");
    }

    private JsonNode ParsePatch(byte[] payload, GroupVersionKind expected, IKubernetesObject<V1ObjectMeta> target)
    {
        var patch = JsonNode.Parse(payload) ?? throw KubeApiException.Invalid("Patch payload cannot be null.");
        if (patch is JsonObject fields)
        {
            // Resolve identity aliases before merging. The status field, like
            // spec, is decoded ordinally by the registered resource schema.
            ResourceJson.Canonicalize(fields, foldStatus: false);
            ValidateFieldNames(expected, fields, target.GetType());
        }
        return patch;
    }

    private JsonObject ApplyPatchToNode(JsonObject existing, PatchType patchType, JsonNode patchNode,
        GroupVersionKind expected, Type targetType)
    {
        if (patchType == PatchType.JsonPatch)
        {
            if (patchNode is not JsonArray operations)
                throw KubeApiException.Invalid("JSON Patch payload must be a JSON array.");
            foreach (var operation in operations.OfType<JsonObject>())
            {
                var allowAliases = targetType == typeof(UnstructuredObject);
                ResourceJson.CanonicalizePointer(operation, "path", allowAliases);
                ResourceJson.CanonicalizePointer(operation, "from", allowAliases);
            }

            var result = JsonPatchHelper.ApplyJsonPatch(existing, operations) as JsonObject
                ?? throw KubeApiException.Invalid("Patched resource must be a JSON object.");
            if (targetType != typeof(UnstructuredObject)) ValidateFieldNames(expected, result, targetType);
            ResourceJson.ValidateMetadataConflicts(result, existing);
            EnsureIdentity(result, expected);
            return result;
        }

        if (patchType is not (PatchType.MergePatch or PatchType.StrategicMergePatch or PatchType.ApplyPatch))
            throw new NotSupportedException($"Unsupported patch type '{patchType}'.");
        if (patchNode is not JsonObject patch)
            throw KubeApiException.Invalid("Patched resource must be a JSON object.");

        EnsureIdentity(patch, expected);
        ResourceJson.ValidateMetadataConflicts(patch, existing);
        if (patchType == PatchType.ApplyPatch && patch["metadata"] is JsonObject metadata)
        {
            ResourceJson.ValidateMetadataTypes(patch);
            if (GetMetaString(metadata, "uid") is { Length: > 0 } uid && uid != GetNestedString(existing, "metadata", "uid"))
                throw KubeApiException.Conflict(expected.Kind, DocumentKey(existing).ToString(),
                    $"uid mismatch: the provided object specified uid {uid}, which differs from the existing object");
            // SSA updates ignore timestamp edits. Apply-create is handled separately.
            metadata.Remove("deletionTimestamp");
            if (metadata["managedFields"] is not null) throw KubeApiException.Invalid("metadata.managedFields must be nil on apply.");
        }
        if (expected == KubernetesRestHelper.ScaleGvk && patchType == PatchType.StrategicMergePatch &&
            patch["spec"] is JsonObject spec && spec.Remove("$patch", out var directive))
        {
            // ScaleSpec has one scalar field. Replacement must discard its old value.
            switch (directive?.ToString())
            {
                case "delete": patch["spec"] = null; break;
                case "replace": spec.TryAdd("replicas", null); break;
                default: throw KubeApiException.Invalid("Invalid strategic merge directive for Scale spec.");
            }
        }
        JsonObject merged;
        if (patchType == PatchType.ApplyPatch)
        {
            // updateObject converts a recognized object before upstream.Apply.
            // SMD's built-in list schema is independent of the client's scheme.
            var schema = GetApplySchema(expected, targetType);
            if (schema.IsTypedCustom) schema.NormalizeCustom(patch, WireConversion.ApplyUpdate);
            else if (schema.Typed) NormalizeWire(expected, schema.Wire, patch, WireConversion.ApplyUpdate);
            // Supply the envelope needed for identity and concurrency checks.
            // ReconcileLocked performs the actual SSA merge after validation.
            merged = patch.DeepClone().AsObject();
            var envelope = EnsureMetadataNode(merged);
            foreach (var (name, value) in EnsureMetadataNode(existing))
                if (!envelope.ContainsKey(name)) envelope[name] = value?.DeepClone();
        }
        else merged = JsonPatchHelper.ApplyMergePatch(existing, patch)!.AsObject();
        EnsureIdentity(merged, expected);
        return merged;
    }

    private IEnumerable<string> ResolveFieldValuesLocked(GroupVersionKind gvk, JsonObject objJson, string field)
    {
        if (_fieldExtractors.TryGetValue((gvk, field), out var extractor))
        {
            return extractor(objJson);
        }

        // Built-in metadata field selectors
        if (field == "metadata.name")
        {
            return [GetNestedString(objJson, "metadata", "name")];
        }

        if (field == "metadata.namespace")
        {
            return [GetNestedString(objJson, "metadata", "namespace")];
        }

        // Generic dotted JSON path fallback (e.g. status.phase, spec.nodeName)
        var segments = field.Split('.');
        JsonNode? current = objJson;
        foreach (var segment in segments)
        {
            if (current is JsonObject obj && obj.TryGetPropertyValue(segment, out var next))
            {
                current = next;
            }
            else
            {
                return [];
            }
        }

        if (current is JsonValue val)
        {
            return [val.TryGetValue<string>(out var s) ? s : val.ToJsonString()];
        }

        return [];
    }

    private void ReconcileLocked(GroupVersionKind gvk, NamespacedName key, JsonObject? live, JsonObject candidate,
        string? manager, JsonObject? apply = null, bool force = false, bool separateStatus = false, string subresource = "")
    {
        var schema = GetApplySchema(gvk);
        FakeManagedFields.Reconcile(schema, _schemas, gvk, key, live, candidate,
            manager, apply, force, separateStatus, subresource);
    }

    private ApplySchema GetApplySchema(GroupVersionKind gvk, Type? fallback = null)
    {
        var wire = BuiltInApplySchema.Root(gvk);
        // The default client-go scheme covers more types than the CLR registry.
        // An explicit scheme controls conversion, even for a known built-in GVK.
        var typed = Scheme.TryGetEntry(gvk, out var entry)
            ? entry.ClrType != typeof(UnstructuredObject)
            : _defaultScheme && wire.DefaultTyped;
        return ApplySchema.Root(ResourceType(gvk, fallback), wire, typed);
    }

    private SchemeEntry? ResourceEntry(GroupVersionKind gvk)
    {
        if (Scheme.TryGetEntry(gvk, out var entry) && entry.ClrType != typeof(UnstructuredObject)) return entry;
        return BuiltIns.TryGetEntry(gvk, out var builtIn) ? builtIn : entry;
    }

    private bool HasStatusSubresourceLocked(GroupVersionKind gvk) =>
        _schemas.HasStatus(gvk) || _statusSubresourceGvks.Contains(gvk) ||
        (Scheme.TryGetEntry(gvk, out var entry) && entry.HasStatusSubresource &&
            (!_defaultScheme || !BuiltIns.TryGetEntry(gvk, out _))) ||
        // Include autoscaling/v2 alongside controller-runtime's v1 entry.
        // Both serve status on the API server regardless of the fake client scheme.
        gvk is ("", "v1", "Namespace" or "Node" or "PersistentVolumeClaim" or "PersistentVolume" or "Pod" or "ReplicationController" or "Service")
            or ("apps", "v1", "Deployment" or "DaemonSet" or "ReplicaSet" or "StatefulSet")
            or ("autoscaling", "v1" or "v2", "HorizontalPodAutoscaler")
            or ("batch", "v1", "CronJob" or "Job")
            or ("certificates.k8s.io", "v1", "CertificateSigningRequest")
            or ("networking.k8s.io", "v1", "Ingress" or "NetworkPolicy")
            or ("policy", "v1", "PodDisruptionBudget")
            or ("storage.k8s.io", "v1", "VolumeAttachment")
            or ("apiextensions.k8s.io", "v1", "CustomResourceDefinition")
            or ("flowcontrol.apiserver.k8s.io", "v1beta2" or "v1", "FlowSchema" or "PriorityLevelConfiguration");

    private bool IsClusterScoped(GroupVersionKind gvk) => ResourceEntry(gvk)?.Scope == ResourceScope.Cluster;

    private NamespacedName NormalizeKey(GroupVersionKind gvk, NamespacedName key, string? subResource = null)
    {
        var entry = ResourceEntry(gvk);
        KubernetesRestHelper.ValidateKey(key, entry?.Scope == ResourceScope.Namespaced, subResource);
        return entry?.Scope == ResourceScope.Cluster ? new NamespacedName(string.Empty, key.Name) : key;
    }

    private JsonObject NormalizeMetadata(GroupVersionKind gvk, JsonObject document)
    {
        var metadata = EnsureMetadataNode(document);
        if (IsClusterScoped(gvk)) metadata.Remove("namespace");
        return metadata;
    }

    private GroupVersionKind ResolveGvk(Type clrType, IKubernetesObject<V1ObjectMeta>? instance)
    {
        if (!KubernetesRestHelper.TryInferGvk(clrType, instance, out var gvk, Scheme))
            throw new KeyNotFoundException($"Type '{clrType.FullName}' is not registered in Scheme.");
        if (clrType != typeof(UnstructuredObject))
            _observedTypes.TryAdd(gvk, clrType);
        return gvk;
    }

    private Type ResourceType(GroupVersionKind gvk, Type? fallback = null)
    {
        // Built-in REST scope still applies to an unregistered GVK, but it
        // does not authorize CLR decoding of the unstructured wire document.
        if (Scheme.TryGetEntry(gvk, out var entry) && entry.ClrType != typeof(UnstructuredObject)) return entry.ClrType;
        return _observedTypes.GetValueOrDefault(gvk) ?? fallback ?? typeof(UnstructuredObject);
    }

    internal static T DeserializeObject<T>(JsonObject json)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        if (typeof(T) == typeof(UnstructuredObject))
        {
            return (T)(object)new UnstructuredObject((JsonObject)json.DeepClone());
        }

        return json.Deserialize(ResourceJson.ReadTypeInfo<T>())
               ?? throw new InvalidOperationException($"Failed to deserialize object into {typeof(T).Name}.");
    }

    private void EmitEvent(FakeClientWatchEvent? watchEvent)
    {
        if (watchEvent is null)
        {
            return;
        }

        OnEvent?.Invoke(watchEvent);
        foreach (var (_, (filterGvk, callback)) in _subscribers)
        {
            if (filterGvk is null || filterGvk.Value == watchEvent.Gvk)
            {
                callback(watchEvent);
            }
        }
    }

    // Advance only after the candidate and response have both passed validation.
    private string PendingResourceVersionLocked() => (_resourceVersionCounter + 1).ToString();

    private static void ValidateOptimisticConcurrency(GroupVersionKind gvk, NamespacedName key, JsonObject existing, JsonObject incoming, bool required = true)
    {
        var existingRv = GetNestedString(existing, "metadata", "resourceVersion");
        var incomingRv = GetNestedString(incoming, "metadata", "resourceVersion");
        if (incoming["metadata"] is JsonObject metadata && metadata["resourceVersion"] is { } version &&
            (version is not JsonValue scalar || !scalar.TryGetValue<string>(out _)))
            throw KubeApiException.Invalid("metadata.resourceVersion must be a string.");
        if (required && string.IsNullOrEmpty(incomingRv) && !string.IsNullOrEmpty(existingRv))
        {
            throw KubeApiException.Invalid(
                $"metadata.resourceVersion: Invalid value: \"\": must be specified for an update on {gvk.Kind} \"{key}\".");
        }

        if (!string.IsNullOrEmpty(incomingRv) && !string.Equals(incomingRv, existingRv, StringComparison.Ordinal))
        {
            throw KubeApiException.Conflict(gvk.Kind, key.ToString());
        }
    }

    private static bool HasSpecChanged(JsonObject existing, JsonObject updated)
    {
        existing.TryGetPropertyValue("spec", out var oldSpec);
        updated.TryGetPropertyValue("spec", out var newSpec);
        if (oldSpec is not null || newSpec is not null)
        {
            return !JsonNode.DeepEquals(oldSpec, newSpec);
        }

        // For resources without a spec (e.g. ConfigMap/Secret), compare non-metadata/non-status top-level fields
        var existingCopy = StripMetaAndStatus(existing);
        var updatedCopy = StripMetaAndStatus(updated);
        return !JsonNode.DeepEquals(existingCopy, updatedCopy);
    }

    private static JsonObject StripMetaAndStatus(JsonObject source)
    {
        var copy = (JsonObject)source.DeepClone();
        copy.Remove("metadata");
        copy.Remove("status");
        return copy;
    }

    private static long GetGeneration(JsonObject meta)
    {
        if (meta["generation"] is JsonValue val && val.TryGetValue<long>(out var g))
        {
            return g;
        }

        return 1L;
    }

    private static bool HasFinalizers(JsonObject meta) =>
        meta["finalizers"] is JsonArray arr && arr.Count > 0;

    private static bool ShouldFinalizeDeletion(JsonObject meta) =>
        meta["deletionTimestamp"] is not null && !HasFinalizers(meta);

    private static JsonObject EnsureMetadataNode(JsonObject obj)
    {
        if (obj["metadata"] is JsonObject meta)
        {
            return meta;
        }

        meta = new JsonObject();
        obj["metadata"] = meta;
        return meta;
    }

    private static string GetMetaString(JsonObject meta, string property) =>
        meta[property] is JsonValue val && val.TryGetValue<string>(out var s) ? s : string.Empty;

    private static NamespacedName DocumentKey(JsonObject document) =>
        new(GetNestedString(document, "metadata", "namespace"), GetNestedString(document, "metadata", "name"));

    private static string GetNestedString(JsonObject obj, string parent, string child) =>
        obj[parent] is JsonObject p ? GetMetaString(p, child) : string.Empty;

    private static Dictionary<string, string> ExtractLabels(JsonObject obj)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (obj["metadata"] is JsonObject meta && meta["labels"] is JsonObject labels)
        {
            foreach (var (k, v) in labels)
            {
                if (v is JsonValue val && val.TryGetValue<string>(out var s))
                {
                    result[k] = s;
                }
            }
        }

        return result;
    }

    private sealed class Subscription(Action unsubscribe) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                unsubscribe();
            }
        }
    }

    private sealed class FakeSubResourceClient(InMemoryFakeClient client, string resource) : ISubResourceClient
    {
        private JsonObject Read(GroupVersionKind gvk, NamespacedName key)
        {
            if ((resource == "status" && !client.HasStatusSubresourceLocked(gvk)) ||
                !client._store.TryGetValue((gvk, key), out var parent))
                throw KubeApiException.NotFound(gvk.Kind, key.ToString());
            return parent;
        }

        private (GroupVersionKind Gvk, NamespacedName Key, JsonObject Document) ResolveParent(
            IKubernetesObject<V1ObjectMeta> obj, bool create = false)
        {
            if (create ? resource != "eviction" : resource is not ("status" or "scale"))
                throw KubeApiException.NotFound("subresource", resource);
            var (gvk, document) = client.ResolveDocument(obj);
            var key = client.NormalizeKey(gvk, DocumentKey(document), resource);
            return (gvk, key, document);
        }

        private ScaleSubresource? ResolveScaleLocked(GroupVersionKind gvk, NamespacedName key) =>
            resource != "scale" ? null :
            client._scales.GetValueOrDefault(gvk) ?? client._schemas.Scale(gvk) ??
            ScaleSubresource.Resolve(client.Scheme, gvk) ?? throw KubeApiException.NotFound($"{gvk.Kind}/scale", key.ToString());

        public Task<TSub> GetAsync<TParent, TSub>(TParent obj, CancellationToken cancellationToken = default)
            where TParent : class, IKubernetesObject<V1ObjectMeta>
            where TSub : class, IKubernetesObject<V1ObjectMeta>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (gvk, key, document) = ResolveParent(obj);
            lock (client._lock)
            {
                var scale = ResolveScaleLocked(gvk, key);
                var parent = Read(gvk, key);
                if (scale is null) return Task.FromResult(DeserializeObject<TSub>(parent));

                var response = scale.ReadScale(parent);
                if (typeof(TSub) == obj.GetType() && obj is not UnstructuredObject)
                {
                    scale.MergeResponse(document, response);
                    response = document;
                }
                var result = DeserializeObject<TSub>(response);
                // The Go fake fetches the parent into obj before extracting Scale.
                ControllerUtil.PopulateFromJson(obj, parent);
                return Task.FromResult(result);
            }
        }

        public Task CreateAsync<TParent, TSub>(TParent obj, TSub subResource, CreateOptions? options = null, CancellationToken cancellationToken = default)
            where TParent : class, IKubernetesObject<V1ObjectMeta>
            where TSub : class, IKubernetesObject<V1ObjectMeta>
        {
            FieldManager.Validate(options?.FieldManager);
            cancellationToken.ThrowIfCancellationRequested();
            GroupVersionKind parentGvk, subGvk;
            NamespacedName key;
            JsonObject document;
            try
            {
                (parentGvk, key, _) = ResolveParent(obj, create: true);
                (subGvk, document) = client.ResolveDocument(subResource);
            }
            catch (KeyNotFoundException)
            {
                throw KubeApiException.Invalid("Eviction requires a Pod target and an Eviction body.");
            }
            if (parentGvk != new GroupVersionKind("", "v1", "Pod"))
                throw KubeApiException.NotFound($"{parentGvk.Kind}/eviction", key.ToString());
            if (subGvk != new GroupVersionKind("policy", "v1", "Eviction") &&
                subGvk != new GroupVersionKind("policy", "v1beta1", "Eviction"))
                throw KubeApiException.Invalid("Expected a policy/v1 or policy/v1beta1 Eviction body.");

            var metadata = EnsureMetadataNode(document);
            if (string.IsNullOrEmpty(GetMetaString(metadata, "name"))) metadata["name"] = key.Name;
            ResourceJson.ValidateFieldNames(document, typeof(V1Eviction));
            var delete = document.Deserialize(KubeJsonSerializer.GetTypeInfo<V1Eviction>())?.DeleteOptions;
            var response = document.Deserialize(KubeJsonSerializer.GetTypeInfo(subResource.GetType())) as TSub
                ?? throw KubeApiException.Invalid("Invalid eviction body.");
            var deletion = new DeleteOptions
            {
                DryRun = options?.DryRun is { Count: > 0 } requested ? requested : delete?.DryRun,
                PreconditionsUid = delete?.Preconditions?.Uid,
                PreconditionsResourceVersion = delete?.Preconditions?.ResourceVersion
            };
            FakeClientWatchEvent? change;
            FakeClientWatchEvent? budgetChange = null;
            try
            {
                lock (client._lock)
                {
                    var pod = Read(parentGvk, key);
                    budgetChange = client.ReserveDisruptionLocked(key, pod, deletion.IsDryRun);
                    change = client.DeleteLocked(parentGvk, key, obj, deletion);
                }
            }
            catch (Exception deletionError) when (budgetChange is not null)
            {
                // The API server persists the reservation before checking delete preconditions.
                // Preserve the delete error if an observer of that reservation also fails.
                try { client.EmitEvent(budgetChange); }
                catch (Exception observerError) { deletionError.Data["OnEvent"] = observerError; }
                throw;
            }
            client.EmitEvent(budgetChange);
            ControllerUtil.CopyObjectState(response, subResource);
            client.EmitEvent(change);
            return Task.CompletedTask;
        }

        public Task UpdateAsync<TParent, TSub>(TParent obj, TSub subResource, UpdateOptions? options = null, CancellationToken cancellationToken = default)
            where TParent : class, IKubernetesObject<V1ObjectMeta>
            where TSub : class, IKubernetesObject<V1ObjectMeta> =>
            Write(obj, subResource, null, options?.FieldManager, false, options?.IsDryRun == true, cancellationToken);

        public Task PatchAsync<TParent, TSub>(TParent obj, TSub subResource, IPatch patch, PatchOptions? options = null, CancellationToken cancellationToken = default)
            where TParent : class, IKubernetesObject<V1ObjectMeta>
            where TSub : class, IKubernetesObject<V1ObjectMeta>
        {
            ArgumentNullException.ThrowIfNull(obj);
            ArgumentNullException.ThrowIfNull(subResource);
            ArgumentNullException.ThrowIfNull(patch);
            // A raw apply patch follows fakeSubResourceClient.Patch, which
            // delegates to the ordinary patch handler for the supplied object.
            if (resource == "scale" && patch.Type == PatchType.ApplyPatch && patch is not ApplyPatch)
                return client.PatchAsync(subResource, patch, options, cancellationToken);
            return Write(obj, subResource, patch, patch.GetEffectiveFieldManager(options), options?.Force == true,
                options?.IsDryRun == true, cancellationToken);
        }

        public async Task ApplyAsync(
            IApplyConfiguration applyConfiguration,
            IApplyConfiguration subResourceBody,
            ApplyOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var (parentEnvelope, bodyEnvelope, patch, patchOptions) =
                ApplyConfigurationAdapter.PrepareSubResource(applyConfiguration, subResourceBody, options);
            await PatchAsync(parentEnvelope, bodyEnvelope, patch, patchOptions, cancellationToken).ConfigureAwait(false);
            ApplyConfigurationAdapter.PopulateFromEnvelope(subResourceBody, bodyEnvelope);
        }

        private Task Write<TParent, TSub>(TParent obj, TSub subResource, IPatch? patch, string? manager,
            bool force, bool dryRun, CancellationToken token)
            where TParent : class, IKubernetesObject<V1ObjectMeta>
            where TSub : class, IKubernetesObject<V1ObjectMeta>
        {
            token.ThrowIfCancellationRequested();
            var (gvk, key, parent) = ResolveParent(obj);
            var aliasesParent = ReferenceEquals(obj, subResource);
            var body = aliasesParent ? parent : client.Snapshot(subResource);
            var expected = resource == "scale" ? KubernetesRestHelper.ScaleGvk : gvk;
            if (!aliasesParent) EnsureIdentity(body, expected);
            FieldManager.Validate(manager);
            if (patch is { Type: PatchType.ApplyPatch } && string.IsNullOrEmpty(manager))
            {
                throw KubeApiException.Invalid("fieldManager is required for Server-Side Apply");
            }

            // Call user-provided patch code outside the lock. Project built-in patches
            // against the same CRD version used to update the stored parent.
            var customPayload = patch is not (null or ApplyPatch or MergeFromPatch or RawPatch)
                ? GetPatchData(patch, subResource, body) : null;
            FakeClientWatchEvent? change = null;
            lock (client._lock)
            {
                var scale = ResolveScaleLocked(gvk, key);
                var payload = patch switch
                {
                    null => null,
                    ApplyPatch when aliasesParent && scale is not null => patch.Data(scale.WriteBody(parent, sparse: true)),
                    MergeFromPatch merge when aliasesParent && scale is not null => merge.ScaleData(scale, parent),
                    _ => customPayload ?? GetPatchData(patch, subResource, body)
                };
                var existing = Read(gvk, key);
                var input = aliasesParent && scale is not null && patch is null
                    ? scale.Project(parent, defaultReplicas: false)
                    : body;
                var current = scale?.Project(existing) ?? existing;
                JsonNode? patchNode = null;
                if (patch is not null)
                {
                    patchNode = client.ParsePatch(payload!, expected, subResource);
                    if (scale is not null && patch is ApplyPatch)
                    {
                        // Apply decodes Scale and copies only replicas onto a freshly fetched parent.
                        // An omitted ScaleSpec.replicas decodes to the Go int32 zero.
                        input = patchNode as JsonObject ?? throw KubeApiException.Invalid("Expected a Scale object.");
                        EnsureIdentity(input, expected);
                        BuiltInApplySchema.Root(expected).Normalize(input, WireConversion.Validate);
                    }
                    else
                    {
                        input = client.ApplyPatchToNode(current, patch.Type, patchNode, expected, subResource.GetType());
                        ResourceJson.ValidateMetadataTypes(input);
                        ValidateMetadata(EnsureMetadataNode(current), client.NormalizeMetadata(gvk, input));
                    }
                }
                if (input["metadata"] is JsonObject inputMeta) ResourceJson.ValidateManagedFields(inputMeta);
                if (scale is null)
                    client.ValidateIncoming(expected, input, subResource.GetType());
                var updated = (JsonObject)existing.DeepClone();
                if (scale is not null)
                {
                    // The parent identifies the URL. Only the Scale sent on the wire
                    // supplies preconditions, including on CRD scale updates.
                    ValidateOptimisticConcurrency(gvk, key, existing, input, required: false);
                    if (GetNestedString(input, "metadata", "uid") is { Length: > 0 } uid &&
                        uid != GetNestedString(existing, "metadata", "uid"))
                        throw KubeApiException.Conflict(gvk.Kind, key.ToString(), "UID precondition failed.");
                    scale.ApplyTo(updated, input, patchNode);
                }
                else
                {
                    ValidateOptimisticConcurrency(gvk, key, existing, input);
                    if (input["status"] is { } status) updated["status"] = status.DeepClone();
                    else updated.Remove("status");
                }

                // fakeSubResourceClient.Apply on scale calls update on the parent.
                // Only status has an independent subresource ownership record.
                client.ReconcileLocked(gvk, key, existing, updated, manager,
                    scale is null && patch?.Type == PatchType.ApplyPatch ? patchNode!.AsObject() : null, force,
                    subresource: scale is null ? resource : "");
                if (scale is not null && HasSpecChanged(existing, updated))
                    updated["metadata"]!["generation"] = GetGeneration(EnsureMetadataNode(existing)) + 1;
                EnsureMetadataNode(updated)["resourceVersion"] = client.PendingResourceVersionLocked();
                client.ValidateCandidate(gvk, key, updated, scale is null ? subResource.GetType() : null);

                // Refresh the caller's parent on Update and Apply before applying body-specific metadata.
                // Decode both responses successfully before mutating either object.
                TParent? refreshed = null;
                var response = scale?.Project(updated, defaultReplicas: !aliasesParent) ?? updated;
                if (scale is not null && (aliasesParent || patch is null))
                {
                    // A later parent update must not replay an obsolete list of managers.
                    var metadata = EnsureMetadataNode(parent);
                    if (updated["metadata"]?["managedFields"] is { } fields)
                        metadata["managedFields"] = fields.DeepClone();
                    else metadata.Remove("managedFields");
                }
                if (aliasesParent && scale is not null)
                {
                    scale.MergeResponse(parent, response, sparse: patch is not null);
                    response = parent;
                }
                else if (scale is not null && patch is ApplyPatch && !dryRun)
                {
                    refreshed = (TParent)updated.Deserialize(ResourceJson.ReadTypeInfo(obj.GetType()))!;
                }
                else if (!aliasesParent && patch is null)
                {
                    if (scale is not null && !dryRun)
                    {
                        scale.MergeResponse(parent, response);
                        refreshed = (TParent)parent.Deserialize(ResourceJson.ReadTypeInfo(obj.GetType()))!;
                    }
                    var bodyKey = KubernetesRestHelper.SubResourceKey(key, DocumentKey(body), update: true);
                    if (ReferenceEquals(response, updated)) response = (JsonObject)updated.DeepClone();
                    var metadata = EnsureMetadataNode(response);
                    metadata["name"] = bodyKey.Name;
                    if (string.IsNullOrEmpty(bodyKey.Namespace)) metadata.Remove("namespace");
                    else metadata["namespace"] = bodyKey.Namespace;
                }
                ControllerUtil.PopulateFromJson(subResource, response);
                if (refreshed is not null) ControllerUtil.CopyObjectState(refreshed, obj);
                if (!dryRun)
                {
                    client._resourceVersionCounter++;
                    client._store[(gvk, key)] = updated;
                    change = new FakeClientWatchEvent(FakeWatchEventType.Modified, gvk, key,
                        (JsonObject)existing.DeepClone(), (JsonObject)updated.DeepClone());
                }
            }
            client.EmitEvent(change);
            return Task.CompletedTask;
        }
    }
}
