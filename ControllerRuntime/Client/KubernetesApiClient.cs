using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using k8s;
using k8s.Models;
using KubeMachinery.Apply;
using KubeMachinery.Meta;
using KubeMachinery.Schema;

namespace ControllerRuntime.Client;

/// <summary>
/// Live Kubernetes REST client for core resources, named API groups, CRDs and subresources.
/// </summary>
public sealed class KubernetesApiClient : IKubeClient, IDisposable
{
    private readonly KubeHttpTransport _transport;
    private readonly bool _ownsTransport;
    private int _disposed;

    public Scheme Scheme { get; }
    public IRestMapper RestMapper { get; }

    public KubernetesApiClient(KubeHttpTransport transport, Scheme? scheme = null, IRestMapper? restMapper = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _transport = transport;
        Scheme = scheme ?? Scheme.CreateDefault();
        RestMapper = restMapper ?? new DynamicRestMapper(transport);
    }

    public KubernetesApiClient(KubernetesClientConfiguration config, Scheme? scheme = null, IRestMapper? restMapper = null)
        : this(new KubeHttpTransport(config), scheme, restMapper) => _ownsTransport = true;

    public KubernetesApiClient(HttpClient client, Uri baseUri, Scheme? scheme = null, IRestMapper? restMapper = null)
        : this(new KubeHttpTransport(client, baseUri), scheme, restMapper) { }

    public KubernetesApiClient(IKubernetes kubernetes, Scheme? scheme = null, IRestMapper? restMapper = null)
        : this(new KubeHttpTransport(kubernetes), scheme, restMapper) { }

    public async Task<T> GetAsync<T>(NamespacedName key, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        if (typeof(T) == typeof(UnstructuredObject))
        {
            throw new InvalidOperationException(
                "Use GetAsync(NamespacedName key, UnstructuredObject target, CancellationToken) to specify the GroupVersionKind for UnstructuredObject.");
        }

        var (gvk, gvr, isNamespaced) = await ResolveResourceAsync(typeof(T), null, cancellationToken).ConfigureAwait(false);
        var path = KubernetesRestHelper.BuildResourcePath(gvr, isNamespaced, key);

        using var response = await KubernetesRestHelper.SendAsync(
            _transport,
            HttpMethod.Get,
            path,
            resource: new RestResource(gvk, typeof(T)),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var body = await _transport.Media.ReadJsonAsync(response.Content, cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        return WireTypeMeta.Deserialize<T>(doc.RootElement, gvk);
    }

    public async Task<UnstructuredObject> GetAsync(
        NamespacedName key,
        UnstructuredObject target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        var (gvk, gvr, isNamespaced) = await ResolveResourceAsync(typeof(UnstructuredObject), target, cancellationToken).ConfigureAwait(false);
        var path = KubernetesRestHelper.BuildResourcePath(gvr, isNamespaced, key);

        using var response = await KubernetesRestHelper.SendAsync(
            _transport,
            HttpMethod.Get,
            path,
            resource: new RestResource(gvk, typeof(UnstructuredObject)),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var body = await _transport.Media.ReadJsonAsync(response.Content, cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("API server returned non-object JSON for GetAsync.");
        target.Content = WireTypeMeta.Deserialize<UnstructuredObject>(doc.RootElement, gvk).Content;
        return target;
    }

    public async Task<ListPage<T>> ListAsync<T>(ListOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        if (typeof(T) == typeof(UnstructuredObject))
        {
            throw new InvalidOperationException(
                "Use ListAsync(GroupVersionKind gvk, ListOptions?, CancellationToken) or ListAsync(UnstructuredObject template, ...) for UnstructuredObject.");
        }

        var (gvk, gvr, isNamespaced) = await ResolveResourceAsync(typeof(T), null, cancellationToken).ConfigureAwait(false);
        return await ListCoreAsync<T>(gvk, gvr, isNamespaced, options, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ListPage<UnstructuredObject>> ListAsync(
        GroupVersionKind gvk,
        ListOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var (resolvedGvk, gvr, isNamespaced) = await ResolveResourceAsync(gvk, cancellationToken).ConfigureAwait(false);
        return await ListCoreAsync<UnstructuredObject>(resolvedGvk, gvr, isNamespaced, options, cancellationToken).ConfigureAwait(false);
    }

    public async Task CreateAsync<T>(T obj, CreateOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        ArgumentNullException.ThrowIfNull(obj);
        FieldManager.Validate(options?.FieldManager);
        var (gvk, gvr, isNamespaced) = await ResolveResourceAsync(obj.GetType(), obj, cancellationToken).ConfigureAwait(false);
        KubernetesRestHelper.EnsureTypeMeta(obj, gvk);
        var key = NamespacedName.FromObject(obj);

        var path = KubernetesRestHelper.BuildCollectionPath(gvr, isNamespaced ? key.Namespace : null, isNamespaced);
        var query = BuildCreateQueryParams(options);

        using var response = await KubernetesRestHelper.SendAsync(
            _transport,
            HttpMethod.Post,
            path,
            query,
            new RestResource(gvk, obj.GetType()),
            obj,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var body = await _transport.Media.ReadJsonAsync(response.Content, cancellationToken).ConfigureAwait(false);
        PopulateResponse(obj, body, gvk);
    }

    public async Task UpdateAsync<T>(T obj, UpdateOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        ArgumentNullException.ThrowIfNull(obj);
        FieldManager.Validate(options?.FieldManager);
        var (gvk, gvr, isNamespaced) = await ResolveResourceAsync(obj.GetType(), obj, cancellationToken).ConfigureAwait(false);
        KubernetesRestHelper.EnsureTypeMeta(obj, gvk);
        var key = NamespacedName.FromObject(obj);

        var path = KubernetesRestHelper.BuildResourcePath(gvr, isNamespaced, key);
        var query = BuildUpdateQueryParams(options);

        using var response = await KubernetesRestHelper.SendAsync(
            _transport,
            HttpMethod.Put,
            path,
            query,
            new RestResource(gvk, obj.GetType()),
            obj,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var body = await _transport.Media.ReadJsonAsync(response.Content, cancellationToken).ConfigureAwait(false);
        PopulateResponse(obj, body, gvk);
    }

    public async Task DeleteAsync<T>(T obj, DeleteOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        ArgumentNullException.ThrowIfNull(obj);
        var (gvk, gvr, isNamespaced) = await ResolveResourceAsync(obj.GetType(), obj, cancellationToken).ConfigureAwait(false);
        var key = NamespacedName.FromObject(obj);

        var path = KubernetesRestHelper.BuildResourcePath(gvr, isNamespaced, key);
        var query = BuildDeleteQueryParams(options);
        var k8sDeleteOpts = BuildK8sDeleteOptions(options);

        using var response = await KubernetesRestHelper.SendAsync(
            _transport,
            HttpMethod.Delete,
            path,
            query,
            new RestResource(gvk, obj.GetType()),
            k8sDeleteOpts,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAllOfAsync<T>(DeleteAllOfOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var (gvk, gvr, isNamespaced) = await ResolveResourceAsync(typeof(T), null, cancellationToken).ConfigureAwait(false);
        var path = KubernetesRestHelper.BuildCollectionPath(gvr, isNamespaced ? options?.Namespace : null, isNamespaced);
        var query = BuildListQueryParams(options?.ToListOptions());
        var delete = options?.ToDeleteOptions() ?? new DeleteOptions();
        query.AddRange(BuildDeleteQueryParams(delete));
        using var response = await KubernetesRestHelper.SendAsync(_transport, HttpMethod.Delete, path, query,
            new RestResource(gvk, typeof(T)), BuildK8sDeleteOptions(delete),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task PatchAsync<T>(T obj, IPatch patch, PatchOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        ArgumentNullException.ThrowIfNull(obj);
        ArgumentNullException.ThrowIfNull(patch);
        var query = BuildPatchQueryParams(patch, options);
        var (gvk, gvr, isNamespaced) = await ResolveResourceAsync(obj.GetType(), obj, cancellationToken).ConfigureAwait(false);
        KubernetesRestHelper.EnsureTypeMeta(obj, gvk);
        var key = NamespacedName.FromObject(obj);

        var path = KubernetesRestHelper.BuildResourcePath(gvr, isNamespaced, key);
        var payload = patch.Data(obj);

        using var response = await KubernetesRestHelper.SendAsync(
            _transport,
            HttpMethod.Patch,
            path,
            query,
            new RestResource(gvk, obj.GetType()),
            patch: payload,
            patchType: patch.Type.ToContentType(),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var body = await _transport.Media.ReadJsonAsync(response.Content, cancellationToken).ConfigureAwait(false);
        PopulateResponse(obj, body, gvk);
    }

    public async Task ApplyAsync(IApplyConfiguration applyConfiguration, ApplyOptions? options = null, CancellationToken cancellationToken = default)
    {
        var prepared = ApplyConfigurationAdapter.Prepare(applyConfiguration, options);
        await PatchAsync(prepared.Envelope, prepared.Patch, prepared.PatchOptions, cancellationToken).ConfigureAwait(false);
        ApplyConfigurationAdapter.PopulateFromEnvelope(applyConfiguration, prepared.Envelope);
    }

    public IStatusWriter Status() => new KubernetesSubResourceClient(this, "status");

    public ISubResourceClient SubResource(string subResource)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subResource);
        return new KubernetesSubResourceClient(this, subResource);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _ownsTransport)
        {
            _transport.Dispose();
        }
    }

    private async Task<ListPage<T>> ListCoreAsync<T>(
        GroupVersionKind gvk,
        GroupVersionResource gvr,
        bool isNamespaced,
        ListOptions? options,
        CancellationToken cancellationToken)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var targetNs = isNamespaced && !string.IsNullOrEmpty(options?.Namespace) ? options.Namespace : null;
        var path = KubernetesRestHelper.BuildCollectionPath(gvr, targetNs);
        var query = BuildListQueryParams(options);

        var (items, resourceVersion, continueToken) = await KubernetesRestHelper.GetStreamedAsync(_transport, path, query,
            new ListPageReader<T>(gvk).ReadAsync, cancellationToken,
            new RestResource(gvk, typeof(T))).ConfigureAwait(false);
        return new ListPage<T>(items, resourceVersion, continueToken);
    }

    private async Task<TSub> GetSubResourceAsync<TParent, TSub>(string subResource, TParent obj, CancellationToken cancellationToken)
        where TParent : class, IKubernetesObject<V1ObjectMeta>
        where TSub : class, IKubernetesObject<V1ObjectMeta>
    {
        ArgumentNullException.ThrowIfNull(obj);
        var (gvk, gvr, isNamespaced) = await ResolveResourceAsync(obj.GetType(), obj, cancellationToken).ConfigureAwait(false);
        var key = NamespacedName.FromObject(obj);
        var path = KubernetesRestHelper.BuildResourcePath(gvr, isNamespaced, key, subResource);

        using var response = await KubernetesRestHelper.SendAsync(
            _transport,
            HttpMethod.Get,
            path,
            resource: new RestResource(gvk, obj.GetType()),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var body = await _transport.Media.ReadJsonAsync(response.Content, cancellationToken).ConfigureAwait(false);
        var fallback = KubernetesRestHelper.ResolveSubResourceGvk(subResource, obj, gvk, typeof(TSub), null, Scheme);
        using var doc = JsonDocument.Parse(body);
        if (subResource == "scale" && typeof(TSub) == obj.GetType() && obj is not UnstructuredObject)
        {
            var scale = ScaleSubresource.Resolve(Scheme, gvk) ?? ScaleSubresource.Standard;
            var parent = ResourceJson.Snapshot(obj);
            scale.MergeResponse(parent, JsonObject.Create(doc.RootElement) ?? throw new JsonException("Expected a Scale response."));
            return parent.Deserialize(ResourceJson.ReadTypeInfo<TSub>())!;
        }
        return WireTypeMeta.Deserialize<TSub>(doc.RootElement, fallback);
    }

    private ScaleSubresource? ResolveParentScale(string subResource, GroupVersionKind gvk,
        IKubernetesObject<V1ObjectMeta> parent, IKubernetesObject<V1ObjectMeta> body) =>
        subResource == "scale" && ReferenceEquals(parent, body)
            ? ScaleSubresource.Resolve(Scheme, gvk) ?? ScaleSubresource.Standard
            : null;

    private async Task CreateSubResourceAsync<TParent, TSub>(
        string subResource,
        TParent obj,
        TSub subResourceObj,
        CreateOptions? options,
        CancellationToken cancellationToken)
        where TParent : class, IKubernetesObject<V1ObjectMeta>
        where TSub : class, IKubernetesObject<V1ObjectMeta>
    {
        ArgumentNullException.ThrowIfNull(obj);
        ArgumentNullException.ThrowIfNull(subResourceObj);
        FieldManager.Validate(options?.FieldManager);
        var (gvk, gvr, isNamespaced) = await ResolveResourceAsync(obj.GetType(), obj, cancellationToken).ConfigureAwait(false);
        var bodyGvk = KubernetesRestHelper.EnsureSubResourceTypeMeta(subResource, obj, gvk, subResourceObj, Scheme);
        var scale = ResolveParentScale(subResource, gvk, obj, subResourceObj);
        var key = NamespacedName.FromObject(obj);
        var path = KubernetesRestHelper.BuildResourcePath(gvr, isNamespaced, key, subResource);
        var query = BuildCreateQueryParams(options);
        KubernetesRestHelper.DefaultSubResourceMetadata(key, subResourceObj, update: false);
        IKubernetesObject payload = scale is not null
            ? scale.WriteBody(ResourceJson.Snapshot(obj))
            : subResourceObj;

        using var response = await KubernetesRestHelper.SendAsync(
            _transport,
            HttpMethod.Post,
            path,
            query,
            new RestResource(gvk, obj.GetType()),
            payload,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var body = await _transport.Media.ReadJsonAsync(response.Content, cancellationToken).ConfigureAwait(false);
        if (body.AsSpan().IndexOfAnyExcept(" \r\n\t"u8) >= 0)
            PopulateResponse(subResourceObj, body, bodyGvk, parent: obj, scale: scale, skipStatus: true);
    }

    private async Task UpdateSubResourceAsync<TParent, TSub>(
        string subResource,
        TParent obj,
        TSub subResourceObj,
        UpdateOptions? options,
        CancellationToken cancellationToken)
        where TParent : class, IKubernetesObject<V1ObjectMeta>
        where TSub : class, IKubernetesObject<V1ObjectMeta>
    {
        ArgumentNullException.ThrowIfNull(obj);
        FieldManager.Validate(options?.FieldManager);
        var (gvk, gvr, isNamespaced) = await ResolveResourceAsync(obj.GetType(), obj, cancellationToken).ConfigureAwait(false);
        var bodyGvk = KubernetesRestHelper.EnsureSubResourceTypeMeta(subResource, obj, gvk, subResourceObj, Scheme);
        var scale = ResolveParentScale(subResource, gvk, obj, subResourceObj);
        var key = NamespacedName.FromObject(obj);
        var path = KubernetesRestHelper.BuildResourcePath(gvr, isNamespaced, key, subResource);
        var query = BuildUpdateQueryParams(options);
        KubernetesRestHelper.DefaultSubResourceMetadata(key, subResourceObj, update: true);
        IKubernetesObject payload = scale is not null
            ? scale.WriteBody(ResourceJson.Snapshot(obj))
            : subResourceObj;

        using var response = await KubernetesRestHelper.SendAsync(
            _transport,
            HttpMethod.Put,
            path,
            query,
            new RestResource(gvk, obj.GetType()),
            payload,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var body = await _transport.Media.ReadJsonAsync(response.Content, cancellationToken).ConfigureAwait(false);
        PopulateResponse(subResourceObj, body, bodyGvk, parent: obj, scale: scale);
    }

    private async Task PatchSubResourceAsync<TParent, TSub>(
        string subResource,
        TParent obj,
        TSub subResourceObj,
        IPatch patch,
        PatchOptions? options,
        CancellationToken cancellationToken)
        where TParent : class, IKubernetesObject<V1ObjectMeta>
        where TSub : class, IKubernetesObject<V1ObjectMeta>
    {
        ArgumentNullException.ThrowIfNull(obj);
        ArgumentNullException.ThrowIfNull(patch);
        var query = BuildPatchQueryParams(patch, options);
        var (gvk, gvr, isNamespaced) = await ResolveResourceAsync(obj.GetType(), obj, cancellationToken).ConfigureAwait(false);
        var bodyGvk = KubernetesRestHelper.EnsureSubResourceTypeMeta(subResource, obj, gvk, subResourceObj, Scheme);
        var scale = ResolveParentScale(subResource, gvk, obj, subResourceObj);
        var key = NamespacedName.FromObject(obj);
        var path = KubernetesRestHelper.BuildResourcePath(gvr, isNamespaced, key, subResource);
        var payload = patch switch
        {
            ApplyPatch when scale is not null => patch.Data(scale.WriteBody(ResourceJson.Snapshot(obj), sparse: true)),
            MergeFromPatch merge when scale is not null => merge.ScaleData(scale, ResourceJson.Snapshot(obj)),
            _ => patch.Data(subResourceObj)
        };

        using var response = await KubernetesRestHelper.SendAsync(
            _transport,
            HttpMethod.Patch,
            path,
            query,
            new RestResource(gvk, obj.GetType()),
            patch: payload,
            patchType: patch.Type.ToContentType(),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var body = await _transport.Media.ReadJsonAsync(response.Content, cancellationToken).ConfigureAwait(false);
        PopulateResponse(subResourceObj, body, bodyGvk, parent: obj, scale: scale);
    }

    private ValueTask<(GroupVersionKind Gvk, GroupVersionResource Gvr, bool IsNamespaced)> ResolveResourceAsync(
        Type clrType,
        IKubernetesObject<V1ObjectMeta>? obj,
        CancellationToken cancellationToken)
    {
        if (!KubernetesRestHelper.TryInferGvk(clrType, obj, out var gvk, Scheme))
        {
            if (clrType == typeof(UnstructuredObject))
                throw new InvalidOperationException("UnstructuredObject must specify both apiVersion and kind.");
            throw new KeyNotFoundException($"Type '{clrType.FullName}' is not registered in Scheme.");
        }

        return ResolveResourceAsync(gvk, cancellationToken);
    }

    private async ValueTask<(GroupVersionKind Gvk, GroupVersionResource Gvr, bool IsNamespaced)> ResolveResourceAsync(
        GroupVersionKind gvk, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(gvk.Version) || string.IsNullOrWhiteSpace(gvk.Kind))
            throw new InvalidOperationException("UnstructuredObject must specify both apiVersion and kind.");

        if (Scheme.TryGetEntry(gvk, out var entry) && entry is not null)
        {
            return (entry.Gvk, entry.Gvr, entry.Scope == ResourceScope.Namespaced);
        }

        var mapping = await RestMapper.TryMapAsync(gvk, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"No REST mapping found for '{gvk}'.");
        return (mapping.Gvk, mapping.Gvr, mapping.IsNamespaced);
    }

    private static List<KeyValuePair<string, string>> BuildListQueryParams(ListOptions? options)
    {
        var query = new List<KeyValuePair<string, string>>();
        if (options is null)
        {
            return query;
        }

        var labelSelector = options.GetEffectiveLabelSelector();
        if (!string.IsNullOrWhiteSpace(labelSelector))
        {
            query.Add(new("labelSelector", labelSelector));
        }

        var fieldSelector = options.GetEffectiveFieldSelector();
        if (!string.IsNullOrWhiteSpace(fieldSelector))
        {
            query.Add(new("fieldSelector", fieldSelector));
        }

        if (options.Limit is > 0)
        {
            query.Add(new("limit", options.Limit.Value.ToString(CultureInfo.InvariantCulture)));
        }

        if (!string.IsNullOrEmpty(options.Continue))
        {
            query.Add(new("continue", options.Continue));
        }

        if (options.RawParameters is not null)
        {
            foreach (var (k, v) in options.RawParameters)
            {
                query.Add(new(k, v));
            }
        }

        return query;
    }

    private static List<KeyValuePair<string, string>> BuildCreateQueryParams(CreateOptions? options)
    {
        var query = new List<KeyValuePair<string, string>>();
        if (options is null)
        {
            return query;
        }

        AppendDryRun(query, options.DryRun);
        if (!string.IsNullOrEmpty(options.FieldManager))
        {
            query.Add(new("fieldManager", options.FieldManager));
        }

        if (!string.IsNullOrEmpty(options.FieldValidation))
        {
            query.Add(new("fieldValidation", options.FieldValidation));
        }

        return query;
    }

    private static List<KeyValuePair<string, string>> BuildUpdateQueryParams(UpdateOptions? options)
    {
        var query = new List<KeyValuePair<string, string>>();
        if (options is null)
        {
            return query;
        }

        AppendDryRun(query, options.DryRun);
        if (!string.IsNullOrEmpty(options.FieldManager))
        {
            query.Add(new("fieldManager", options.FieldManager));
        }

        if (!string.IsNullOrEmpty(options.FieldValidation))
        {
            query.Add(new("fieldValidation", options.FieldValidation));
        }

        return query;
    }

    private static List<KeyValuePair<string, string>> BuildDeleteQueryParams(DeleteOptions? options)
    {
        var query = new List<KeyValuePair<string, string>>();
        if (options is null)
        {
            return query;
        }

        AppendDryRun(query, options.DryRun);
        if (options.GracePeriodSeconds.HasValue)
        {
            query.Add(new("gracePeriodSeconds", options.GracePeriodSeconds.Value.ToString(CultureInfo.InvariantCulture)));
        }

        if (!string.IsNullOrEmpty(options.PropagationPolicy))
        {
            query.Add(new("propagationPolicy", options.PropagationPolicy));
        }

        return query;
    }

    private static List<KeyValuePair<string, string>> BuildPatchQueryParams(IPatch patch, PatchOptions? options)
    {
        var fieldManager = patch.GetEffectiveFieldManager(options);
        FieldManager.Validate(fieldManager);
        if (patch.Type == PatchType.ApplyPatch && string.IsNullOrEmpty(fieldManager))
            throw new ArgumentException("fieldManager is required for Server-Side Apply", nameof(options));

        var query = new List<KeyValuePair<string, string>>();
        AppendDryRun(query, options?.DryRun);
        if (!string.IsNullOrEmpty(fieldManager))
        {
            query.Add(new("fieldManager", fieldManager));
        }

        if (options is null) return query;

        if (!string.IsNullOrEmpty(options.FieldValidation))
        {
            query.Add(new("fieldValidation", options.FieldValidation));
        }

        if (options.Force.HasValue)
        {
            query.Add(new("force", options.Force.Value ? "true" : "false"));
        }

        return query;
    }

    private static void AppendDryRun(List<KeyValuePair<string, string>> query, IList<string>? dryRun)
    {
        if (dryRun is { Count: > 0 })
        {
            query.Add(new("dryRun", string.Join(',', dryRun)));
        }
    }

    private static void PopulateResponse<T>(T target, byte[] body, GroupVersionKind fallback,
        IKubernetesObject<V1ObjectMeta>? parent = null, ScaleSubresource? scale = null, bool skipStatus = false)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        using var doc = JsonDocument.Parse(body);
        var json = doc.RootElement;
        // Eviction returns a Status acknowledgement, not a replacement Eviction.
        if (skipStatus && json.TryGetProperty("kind", out var kind) && kind.GetString() == "Status")
            return;

        if (scale is not null)
        {
            var document = ResourceJson.Snapshot(target);
            scale.MergeResponse(document, JsonObject.Create(json) ?? throw new JsonException("Expected a Scale response."));
            ControllerUtil.PopulateFromJson(target, document);
            return;
        }

        var item = WireTypeMeta.Deserialize<T>(json, fallback, target.GetType());
        if (parent is not null)
        {
            // Sparse subresource responses can omit the metadata already present on the request.
            KubernetesRestHelper.DefaultSubResourceMetadata(NamespacedName.FromObject(target), item, update: true);
            if (ReferenceEquals(parent, target))
            {
                item.ApiVersion = fallback.ApiVersion;
                item.Kind = fallback.Kind;
            }
        }
        ControllerUtil.CopyObjectState(item, target);
    }

    private static V1DeleteOptions? BuildK8sDeleteOptions(DeleteOptions? options)
    {
        if (options is null)
        {
            return null;
        }

        return new V1DeleteOptions
        {
            ApiVersion = "v1",
            Kind = "DeleteOptions",
            GracePeriodSeconds = options.GracePeriodSeconds,
            PropagationPolicy = options.PropagationPolicy,
            DryRun = options.DryRun,
            Preconditions = (!string.IsNullOrEmpty(options.PreconditionsUid) || !string.IsNullOrEmpty(options.PreconditionsResourceVersion))
                ? new V1Preconditions
                {
                    Uid = options.PreconditionsUid,
                    ResourceVersion = options.PreconditionsResourceVersion
                }
                : null
        };
    }

    private sealed class KubernetesSubResourceClient(KubernetesApiClient client, string subResource) : ISubResourceClient
    {
        public Task<TSub> GetAsync<TParent, TSub>(TParent obj, CancellationToken cancellationToken = default)
            where TParent : class, IKubernetesObject<V1ObjectMeta>
            where TSub : class, IKubernetesObject<V1ObjectMeta> =>
            client.GetSubResourceAsync<TParent, TSub>(subResource, obj, cancellationToken);

        public Task CreateAsync<TParent, TSub>(TParent obj, TSub subResourceObj, CreateOptions? options = null, CancellationToken cancellationToken = default)
            where TParent : class, IKubernetesObject<V1ObjectMeta>
            where TSub : class, IKubernetesObject<V1ObjectMeta> =>
            client.CreateSubResourceAsync(subResource, obj, subResourceObj, options, cancellationToken);

        public Task UpdateAsync<TParent, TSub>(TParent obj, TSub subResourceObj, UpdateOptions? options = null, CancellationToken cancellationToken = default)
            where TParent : class, IKubernetesObject<V1ObjectMeta>
            where TSub : class, IKubernetesObject<V1ObjectMeta> =>
            client.UpdateSubResourceAsync(subResource, obj, subResourceObj, options, cancellationToken);

        public Task PatchAsync<TParent, TSub>(TParent obj, TSub subResourceObj, IPatch patch, PatchOptions? options = null, CancellationToken cancellationToken = default)
            where TParent : class, IKubernetesObject<V1ObjectMeta>
            where TSub : class, IKubernetesObject<V1ObjectMeta> =>
            client.PatchSubResourceAsync(subResource, obj, subResourceObj, patch, options, cancellationToken);

        public async Task ApplyAsync(
            IApplyConfiguration applyConfiguration,
            IApplyConfiguration subResourceBody,
            ApplyOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var (parentEnvelope, bodyEnvelope, patch, patchOptions) =
                ApplyConfigurationAdapter.PrepareSubResource(applyConfiguration, subResourceBody, options);
            await client.PatchSubResourceAsync(subResource, parentEnvelope, bodyEnvelope, patch, patchOptions, cancellationToken)
                .ConfigureAwait(false);
            ApplyConfigurationAdapter.PopulateFromEnvelope(subResourceBody, bodyEnvelope);
        }
    }
}
