using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Serialization;

namespace KubeMachinery.StructuredMergeDiff;

public sealed record SmdConflict(string Manager, FieldPath Path);

public sealed class SmdConflictException(IReadOnlyList<SmdConflict> conflicts)
    : InvalidOperationException(string.Join(", ", conflicts.Select(c => $"conflict with {c.Manager} at {c.Path}")))
{
    public IReadOnlyList<SmdConflict> Conflicts { get; } = conflicts;
}

public sealed record SmdUpdateResult(TypedValue Object, IList<V1ManagedFieldsEntry> ManagedFields);

/// <summary>
/// Computes ownership on values in the same schema. Callers supply the appropriate
/// version and subresource projection and persist the returned entries separately.
/// </summary>
public sealed class SmdUpdater
{
    public static FieldSet ReadFields(V1ManagedFieldsEntry entry)
    {
        if (entry.FieldsType is not (null or "" or "FieldsV1"))
            throw new NotSupportedException($"Unknown field encoding '{entry.FieldsType}'.");
        return entry.FieldsV1 switch
        {
            null => new(),
            JsonObject obj => FieldSet.FromJsonObject(obj),
            JsonValue scalar when scalar.TryGetValue<string>(out var text) => FieldSet.FromFieldsV1Json(text),
            JsonNode node => FieldSet.FromFieldsV1Json(node.ToJsonString()),
            JsonElement { ValueKind: JsonValueKind.String } element => FieldSet.FromFieldsV1Json(element.GetString()!),
            JsonElement element => FieldSet.FromFieldsV1Json(element.GetRawText()),
            string text => FieldSet.FromFieldsV1Json(text),
            byte[] bytes => FieldSet.FromFieldsV1Json(Encoding.UTF8.GetString(bytes)),
            var value => FieldSet.FromFieldsV1Json(KubeJsonSerializer.Serialize(value))
        };
    }

    public static V1ManagedFieldsEntry WriteEntry(string manager, string operation, string apiVersion,
        FieldSet fields, string subresource = "") => new()
    {
        Manager = manager,
        Operation = operation,
        ApiVersion = apiVersion,
        Subresource = subresource.Length == 0 ? null : subresource,
        FieldsType = "FieldsV1",
        FieldsV1 = fields.ToJsonObject()
    };

    public SmdUpdateResult Apply(TypedValue liveObject, TypedValue configObject, string apiVersion,
        IEnumerable<V1ManagedFieldsEntry>? managedFields, string manager, bool force = false, string subresource = "") =>
        Change(liveObject, configObject, apiVersion, managedFields, manager, subresource, apply: true, force);

    public SmdUpdateResult Update(TypedValue liveObject, TypedValue newObject, string apiVersion,
        IEnumerable<V1ManagedFieldsEntry>? managedFields, string manager, string subresource = "") =>
        Change(liveObject, newObject, apiVersion, managedFields, manager, subresource, apply: false, force: true);

    private static SmdUpdateResult Change(TypedValue live, TypedValue incoming, string version,
        IEnumerable<V1ManagedFieldsEntry>? entries, string manager, string subresource, bool apply, bool force)
    {
        string operation = apply ? "Apply" : "Update";
        var output = new List<V1ManagedFieldsEntry>();
        var others = new List<(V1ManagedFieldsEntry Entry, FieldSet Fields)>();
        var previous = new FieldSet();
        V1ManagedFieldsEntry? existing = null;
        foreach (var entry in entries ?? [])
        {
            if ((entry.Subresource ?? "") != subresource)
            {
                output.Add(KubeDeepCopyHelper.DeepCopy(entry));
                continue;
            }
            var fields = live.ReconcileFieldSetWithSchema(ReadFields(entry));
            // Apply identity spans versions. Update identity also includes the API version.
            if (entry.Manager == manager && entry.Operation == operation && (apply || entry.ApiVersion == version))
            {
                previous = previous.Union(fields);
                existing = entry;
            }
            else others.Add((entry, fields));
        }

        var current = incoming;
        var owned = previous;
        if (apply)
        {
            current = live.Merge(incoming);
            owned = incoming.ToFieldSet();
            if (!previous.IsEmpty)
            {
                var managed = others.Aggregate(owned, (set, other) => set.Union(other.Fields));
                current = Prune(current, previous, managed);
            }
        }

        var diff = live.Compare(current);
        var changed = diff.Added.Union(diff.Modified);
        var conflicts = new List<SmdConflict>();
        foreach (var (entry, fields) in others)
        {
            if (!force)
                conflicts.AddRange(fields.Intersection(changed).Select(p => new SmdConflict(entry.Manager, p)));
            var retained = fields.Difference(changed).Difference(diff.Removed);
            if (retained.IsEmpty) continue;
            var updated = WriteEntry(entry.Manager, entry.Operation, entry.ApiVersion, retained, subresource);
            updated.Time = entry.Time;
            output.Add(updated);
        }
        if (conflicts.Count > 0) throw new SmdConflictException(conflicts);
        if (!apply) owned = owned.Difference(diff.Removed).Union(changed);
        if (!owned.IsEmpty)
        {
            var updated = WriteEntry(manager, operation, version, owned, subresource);
            if (previous.Equals(owned) && diff.Same) updated.Time = existing?.Time;
            output.Add(updated);
        }
        return new(current, output);
    }

    // Rebuild from the merged snapshot twice, as in addBackOwnedItems and
    // addBackDanglingItems. This retains list ordering and unowned defaults.
    private static TypedValue Prune(TypedValue merged, FieldSet previous, FieldSet managed)
    {
        FieldSet Expand(FieldSet set) => set.EnsureNamedFieldsAreMembers(merged.Type);
        var last = Expand(previous);
        var all = Expand(merged.ToFieldSet());
        var pruned = merged.RemoveItems(last);
        var retained = Expand(pruned.ToFieldSet()).Union(Expand(managed));
        pruned = merged.RemoveItems(all.Difference(retained));
        return merged.RemoveItems(all.Difference(Expand(pruned.ToFieldSet())).Intersection(last));
    }
}
