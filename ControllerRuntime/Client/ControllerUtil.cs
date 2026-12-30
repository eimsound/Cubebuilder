using System.Text.Json;
using System.Text.Json.Nodes;
using k8s;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;

namespace ControllerRuntime.Client;

/// <summary>
/// Result of <see cref="ControllerUtil.CreateOrUpdateAsync{T}"/> or <see cref="ControllerUtil.CreateOrPatchAsync{T}"/>.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/controller/controllerutil.OperationResult.
/// </summary>
public enum OperationResult
{
    None = 0,
    Created = 1,
    Updated = 2,
    UpdatedStatus = 3,
    UpdatedStatusOnly = 4
}

/// <summary>
/// Utility methods for common Kubernetes controller reconciliation patterns:
/// OwnerReferences, Finalizers, CreateOrUpdate, and CreateOrPatch.
/// Delegates metadata primitives directly to <see cref="OwnerReferenceHelper"/> and <see cref="FinalizerHelper"/>.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/controller/controllerutil.
/// </summary>
public static class ControllerUtil
{
    public static void SetControllerReference(
        IKubernetesObject<V1ObjectMeta> owner,
        IKubernetesObject<V1ObjectMeta> controlled,
        Scheme scheme,
        bool blockOwnerDeletion = true) =>
        OwnerReferenceHelper.SetControllerReference(owner, controlled, scheme, blockOwnerDeletion);

    public static void SetOwnerReference(
        IKubernetesObject<V1ObjectMeta> owner,
        IKubernetesObject<V1ObjectMeta> owned,
        Scheme scheme,
        bool blockOwnerDeletion = false) =>
        OwnerReferenceHelper.SetOwnerReference(owner, owned, scheme, blockOwnerDeletion);

    public static bool RemoveOwnerReference(
        IKubernetesObject<V1ObjectMeta> owner,
        IKubernetesObject<V1ObjectMeta> owned) =>
        OwnerReferenceHelper.RemoveOwnerReference(owner, owned);

    public static bool AddFinalizer(IKubernetesObject<V1ObjectMeta> obj, string finalizer) =>
        FinalizerHelper.AddFinalizer(obj, finalizer);

    public static bool RemoveFinalizer(IKubernetesObject<V1ObjectMeta> obj, string finalizer) =>
        FinalizerHelper.RemoveFinalizer(obj, finalizer);

    public static bool ContainsFinalizer(IKubernetesObject<V1ObjectMeta> obj, string finalizer) =>
        FinalizerHelper.ContainsFinalizer(obj, finalizer);

    public static Task<OperationResult> CreateOrUpdateAsync<T>(
        IKubeClient client,
        T obj,
        Action mutate,
        CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        ArgumentNullException.ThrowIfNull(mutate);
        return CreateOrUpdateAsync(client, obj, () =>
        {
            mutate();
            return Task.CompletedTask;
        }, cancellationToken);
    }

    public static async Task<OperationResult> CreateOrUpdateAsync<T>(
        IKubeClient client,
        T obj,
        Func<Task> mutate,
        CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(obj);
        ArgumentNullException.ThrowIfNull(mutate);

        var key = NamespacedName.FromObject(obj);
        T? existing = null;
        try
        {
            existing = await GetExistingAsync(client, key, obj, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (KubeErrorHelper.IsNotFound(ex))
        {
            await mutate().ConfigureAwait(false);
            ValidateKeyUnchanged(key, obj);
            await client.CreateAsync(obj, cancellationToken: cancellationToken).ConfigureAwait(false);
            return OperationResult.Created;
        }

        CopyObjectState(existing, obj);
        var before = MergeFromPatch.SerializeToJsonObject(obj);

        await mutate().ConfigureAwait(false);
        ValidateKeyUnchanged(key, obj);

        var after = MergeFromPatch.SerializeToJsonObject(obj);
        if (JsonNode.DeepEquals(before, after))
        {
            return OperationResult.None;
        }

        await client.UpdateAsync(obj, cancellationToken: cancellationToken).ConfigureAwait(false);
        return OperationResult.Updated;
    }

    public static Task<OperationResult> CreateOrPatchAsync<T>(
        IKubeClient client,
        T obj,
        Action mutate,
        CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        ArgumentNullException.ThrowIfNull(mutate);
        return CreateOrPatchAsync(client, obj, () =>
        {
            mutate();
            return Task.CompletedTask;
        }, cancellationToken);
    }

    public static async Task<OperationResult> CreateOrPatchAsync<T>(
        IKubeClient client,
        T obj,
        Func<Task> mutate,
        CancellationToken cancellationToken = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(obj);
        ArgumentNullException.ThrowIfNull(mutate);

        var key = NamespacedName.FromObject(obj);
        T? existing = null;
        try
        {
            existing = await GetExistingAsync(client, key, obj, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (KubeErrorHelper.IsNotFound(ex))
        {
            await mutate().ConfigureAwait(false);
            ValidateKeyUnchanged(key, obj);
            await client.CreateAsync(obj, cancellationToken: cancellationToken).ConfigureAwait(false);
            return OperationResult.Created;
        }

        CopyObjectState(existing, obj);
        var before = MergeFromPatch.SerializeToJsonObject(obj);

        await mutate().ConfigureAwait(false);
        ValidateKeyUnchanged(key, obj);

        var after = MergeFromPatch.SerializeToJsonObject(obj);
        if (JsonNode.DeepEquals(before, after))
        {
            return OperationResult.None;
        }

        var delta = (JsonObject)JsonPatchHelper.ComputeMergePatch(before, after)!;
        var split = HasStatusSubresource(client, obj);
        JsonNode? status = null;
        var statusChanged = split && delta.Remove("status", out status);
        if (delta.Count != 0)
        {
            await client.PatchAsync(obj, new RawPatch(PatchType.MergePatch, delta.ToJsonString()),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (statusChanged)
            {
                // Preserve the server response (especially resourceVersion) and restore the desired status.
                var response = MergeFromPatch.SerializeToJsonObject(obj);
                if (after["status"] is { } desired) response["status"] = desired.DeepClone();
                else response.Remove("status");
                PopulateFromJson(obj, response);
            }
        }

        if (!statusChanged) return OperationResult.Updated;
        var statusPatch = new JsonObject { ["status"] = status };
        await client.Status().PatchAsync(obj, new RawPatch(PatchType.MergePatch, statusPatch.ToJsonString()),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return delta.Count == 0 ? OperationResult.UpdatedStatusOnly : OperationResult.UpdatedStatus;
    }

    private static async Task<T> GetExistingAsync<T>(
        IKubeClient client,
        NamespacedName key,
        T obj,
        CancellationToken cancellationToken)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        if (obj is UnstructuredObject unstructured)
        {
            var probe = unstructured.DeepCopy();
            await client.GetAsync(key, probe, cancellationToken).ConfigureAwait(false);
            return (T)(object)probe;
        }

        return await client.GetAsync<T>(key, cancellationToken).ConfigureAwait(false);
    }

    private static bool HasStatusSubresource<T>(IKubeClient client, T obj)
        where T : class, IKubernetesObject<V1ObjectMeta> =>
        obj is UnstructuredObject unstructured
            ? !client.Scheme.TryGetEntry(unstructured.GroupVersionKind, out var uEntry) || uEntry is { HasStatusSubresource: true }
            : !client.Scheme.TryGetEntry(typeof(T), out var entry) || entry is { HasStatusSubresource: true };

    private static void ValidateKeyUnchanged<T>(NamespacedName originalKey, T obj)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var currentKey = NamespacedName.FromObject(obj);
        if (currentKey != originalKey)
        {
            throw new InvalidOperationException(
                $"MutateFn cannot mutate object name or namespace (was '{originalKey}', now '{currentKey}').");
        }
    }

    internal static void CopyObjectState<T>(T source, T target)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        if (ReferenceEquals(source, target))
        {
            return;
        }

        if (source is UnstructuredObject srcU && target is UnstructuredObject dstU)
        {
            dstU.Content = (JsonObject)srcU.Content.DeepClone();
            return;
        }

        KubeJsonSerializer.CopyProperties(source, target);
    }

    internal static void PopulateFromJson<T>(T target, JsonObject json)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        if (target is UnstructuredObject dstU)
        {
            dstU.Content = (JsonObject)json.DeepClone();
            return;
        }

        var deserialized = json.Deserialize(ResourceJson.ReadTypeInfo(target.GetType())) as T
                           ?? throw new InvalidOperationException($"Failed to deserialize {target.GetType().Name}.");
        CopyObjectState(deserialized, target);
    }
}
