using System.Text.Json;
using System.Text.Json.Nodes;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using KubeMachinery.StructuredMergeDiff;

namespace ControllerRuntime.Client;

// Ownership lives on the candidate until the write commits. The fake supplies
// wire conversion, the endpoint projection and Kubernetes' manager policy.
internal static class FakeManagedFields
{
    internal static void Reconcile(ApplySchema schema, FakeSmdSchemas schemas, GroupVersionKind gvk, NamespacedName key,
        JsonObject? live, JsonObject candidate, string? manager, JsonObject? apply = null, bool force = false,
        bool separateStatus = false, string subresource = "")
    {
        var metadata = candidate["metadata"]!.AsObject();
        if (apply is null && subresource == "") ResourceJson.ValidateManagedFields(metadata, allowReset: live is not null);
        var stored = live?["metadata"]?["managedFields"];
        var source = live is not null && subresource == "" && apply is null ? metadata["managedFields"] ?? stored : stored;
        var entries = source as JsonArray;
        if (entries is [JsonObject { Count: 0 }]) entries = [];
        if (entries is not { Count: > 0 } && string.IsNullOrEmpty(manager))
        {
            if (entries is null) metadata.Remove("managedFields");
            else metadata["managedFields"] = new JsonArray();
            return;
        }

        var (type, deducedMapMembership) = schemas.Resolve(gvk, schema);
        try
        {
            var updater = new SmdUpdater();
            var codec = ResourceJson.ReadTypeInfo<V1ManagedFieldsEntry>();
            IList<V1ManagedFieldsEntry> owners = entries?.Select(e => e.Deserialize(codec)!).ToList() ?? [];
            if (apply is not null && live is not null && owners.Count == 0)
            {
                // skipNonAppliedManager attributes pre-existing fields to an Update
                // against scheme.New(gvk), including after an explicit reset.
                var empty = schema.EmptyObject();
                var split = separateStatus || subresource == "status";
                owners = updater.Update(Project(empty, omitStatus: split), Project(live, omitStatus: split),
                    gvk.ApiVersion, owners, "before-first-apply").ManagedFields;
                if (split && live.ContainsKey("status"))
                    owners = updater.Update(Project(empty, statusOnly: true), Project(live, statusOnly: true),
                        gvk.ApiVersion, owners, "before-first-apply", "status").ManagedFields;
                StripMetadata(owners);
            }

            var statusOnly = subresource == "status";
            var omitStatus = separateStatus && apply is null;
            var before = live ?? (apply is null && schema.IsTypedCustom ? schema.EmptyObject() : new JsonObject());
            var current = Project(before, statusOnly, omitStatus);
            var incoming = Project(apply ?? candidate, statusOnly, omitStatus, apply is not null);
            var result = apply is null
                ? updater.Update(current, incoming, gvk.ApiVersion, owners, manager ?? "", subresource)
                : updater.Apply(current, incoming, gvk.ApiVersion, owners, manager!, force, subresource);
            if (apply is not null)
            {
                var merged = result.Object.Value as JsonObject ?? new();
                if (statusOnly)
                {
                    if (merged.Remove("status", out var status)) candidate["status"] = status;
                    else candidate.Remove("status");
                }
                else
                {
                    // Keep the server-owned metadata and preconditions already
                    // checked by UpdateLocked. Replace only the projected fields.
                    foreach (var name in candidate.Select(p => p.Key).Where(IsBody).ToArray()) candidate.Remove(name);
                    foreach (var (name, value) in merged)
                        if (IsBody(name)) candidate[name] = value?.DeepClone();
                    foreach (var name in metadata.Select(p => p.Key).Where(TrackMetadata).ToArray()) metadata.Remove(name);
                    if (merged["metadata"] is JsonObject meta)
                        foreach (var (name, value) in meta) metadata[name] = value?.DeepClone();
                }
            }

            owners = result.ManagedFields;
            // Retain deduced membership only for named map containers. SMD
            // already owns atomic leaves and the entries of associative lists.
            if (apply is not null && deducedMapMembership &&
                owners.FirstOrDefault(e => e.Manager == manager && e.Operation == "Apply" &&
                    (e.Subresource ?? "") == subresource) is { } applied)
            {
                var fields = SmdUpdater.ReadFields(applied);
                var intent = incoming.Value;
                applied.FieldsV1 = fields.EnsureNamedFieldsAreMembers(type)
                    .Filter(path => fields.Has(path) || IsMapPath(intent, path)).ToJsonObject();
            }
            StripMetadata(owners);
            if (owners.Count == 0 && entries is null) metadata.Remove("managedFields");
            else metadata["managedFields"] = new JsonArray([.. owners.Select(e => JsonSerializer.SerializeToNode(e, codec))]);
        }
        catch (SmdConflictException error)
        {
            throw KubeApiException.Conflict(gvk.Kind, key.ToString(), error.Message);
        }
        catch (SmdValidationException error)
        {
            throw KubeApiException.Invalid(error.Message);
        }

        static bool IsBody(string name) => name is not ("apiVersion" or "kind" or "metadata");

        static bool IsMapPath(JsonNode? node, FieldPath path)
        {
            // Deduced traversal ends at every list, including keyed lists.
            foreach (var part in path)
            {
                if (node is not JsonObject map || part.FieldName is not { } name) return false;
                node = map[name];
            }
            return node is JsonObject;
        }

        // deletionTimestamp is immutable after create and is restored by UpdateLocked.
        static bool TrackMetadata(string name) =>
            name is not ("name" or "namespace" or "creationTimestamp" or "deletionTimestamp" or "selfLink" or "uid" or "clusterName"
                or "generation" or "managedFields" or "resourceVersion");

        TypedValue Project(JsonObject document, bool statusOnly = false, bool omitStatus = false, bool config = false)
        {
            var data = new JsonObject();
            foreach (var (name, value) in document)
            {
                if (statusOnly && name != "status" || omitStatus && name == "status") continue;
                if (IsBody(name)) data[name] = value?.DeepClone();
                else if (name == "metadata" && value is JsonObject meta)
                {
                    var fields = new JsonObject();
                    foreach (var (field, item) in meta)
                        if (TrackMetadata(field)) fields[field] = item?.DeepClone();
                    if (fields.Count != 0) data[name] = fields;
                }
            }
            return type.FromUnstructured(data, config ? ValidationOptions.None : ValidationOptions.AllowDuplicates);
        }

        // stripMetaManager also strips membership of metadata itself. An
        // anonymous Update can relinquish fields but cannot claim them.
        static void StripMetadata(IList<V1ManagedFieldsEntry> owners)
        {
            for (var i = owners.Count - 1; i >= 0; i--)
            {
                var entry = owners[i];
                var fields = SmdUpdater.ReadFields(entry).Difference(new FieldSet(FieldPath.Of("metadata")));
                if (fields.IsEmpty || string.IsNullOrEmpty(entry.Manager)) owners.RemoveAt(i);
                else entry.FieldsV1 = fields.ToJsonObject();
            }
        }
    }
}
