using System.Text.Json;
using System.Text.Json.Nodes;
using KubeMachinery.Apply;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;

namespace ControllerRuntime.Client;

/// <summary>
/// Adapts typed and unstructured <see cref="IApplyConfiguration"/> instances onto the shared
/// <see cref="ApplyPatch"/> / <see cref="UnstructuredObject"/> Server-Side Apply pipeline
/// without reflection or transport changes.
/// </summary>
internal static class ApplyConfigurationAdapter
{
    internal readonly record struct PreparedApply(
        UnstructuredObject Envelope,
        ApplyPatch Patch,
        PatchOptions? PatchOptions);

    public static PreparedApply Prepare(IApplyConfiguration applyConfiguration, ApplyOptions? options)
    {
        ArgumentNullException.ThrowIfNull(applyConfiguration);
        ApplyConfiguration.RegisterJsonContext();

        var gvk = ResolveGvk(applyConfiguration);
        var payload = SerializeSparsePayload(applyConfiguration);
        var envelope = CreateEnvelope(gvk, applyConfiguration.Name, applyConfiguration.Namespace);
        var patch = new ApplyPatch(payload) { FieldManager = options?.FieldManager };
        return new PreparedApply(envelope, patch, options?.ToPatchOptions());
    }

    public static (UnstructuredObject ParentEnvelope, UnstructuredObject BodyEnvelope, ApplyPatch Patch, PatchOptions? PatchOptions)
        PrepareSubResource(
            IApplyConfiguration parent,
            IApplyConfiguration body,
            ApplyOptions? options)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(body);
        ApplyConfiguration.RegisterJsonContext();

        var parentGvk = ResolveGvk(parent);
        var parentEnvelope = CreateEnvelope(parentGvk, parent.Name, parent.Namespace);
        var bodyPayload = SerializeSparsePayload(body);

        UnstructuredObject bodyEnvelope;
        if (ReferenceEquals(parent, body))
        {
            bodyEnvelope = parentEnvelope;
        }
        else
        {
            var bodyGvk = ResolveGvk(body);
            bodyEnvelope = CreateEnvelope(
                bodyGvk,
                string.IsNullOrEmpty(body.Name) ? parent.Name : body.Name,
                string.IsNullOrEmpty(body.Namespace) ? parent.Namespace : body.Namespace);
        }

        var patch = new ApplyPatch(bodyPayload) { FieldManager = options?.FieldManager };
        return (parentEnvelope, bodyEnvelope, patch, options?.ToPatchOptions());
    }

    public static void PopulateFromEnvelope(IApplyConfiguration target, UnstructuredObject responseEnvelope)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(responseEnvelope);

        if (target is UnstructuredApplyConfiguration unstructured)
        {
            unstructured.Unstructured.Content = (JsonObject)responseEnvelope.Content.DeepClone();
            return;
        }

        var deserialized = responseEnvelope.Content.Deserialize(ResourceJson.ReadTypeInfo(target.GetType()))
            ?? throw new InvalidOperationException(
                $"Failed to deserialize apply response into '{target.GetType().FullName}'.");
        KubeJsonSerializer.CopyProperties(deserialized, target);
    }

    private static GroupVersionKind ResolveGvk(IApplyConfiguration applyConfiguration)
    {
        var apiVersion = applyConfiguration.ApiVersion;
        var kind = applyConfiguration.Kind;
        if (string.IsNullOrWhiteSpace(apiVersion) ||
            string.IsNullOrWhiteSpace(kind) ||
            !GroupVersion.TryParse(apiVersion, out var gv) ||
            string.IsNullOrWhiteSpace(gv.Version))
        {
            throw new InvalidOperationException(
                $"ApplyConfiguration '{applyConfiguration.GetType().Name}' must specify a valid apiVersion and kind.");
        }

        return gv.WithKind(kind.Trim());
    }

    private static string SerializeSparsePayload(IApplyConfiguration applyConfiguration)
    {
        if (applyConfiguration is UnstructuredApplyConfiguration unstructured)
        {
            return unstructured.Unstructured.ToJson();
        }

        return KubeJsonSerializer.Serialize(applyConfiguration, applyConfiguration.GetType());
    }

    private static UnstructuredObject CreateEnvelope(GroupVersionKind gvk, string? name, string? @namespace)
    {
        var envelope = new UnstructuredObject { GroupVersionKind = gvk };
        if (!string.IsNullOrEmpty(name))
        {
            envelope.Name = name;
        }

        if (!string.IsNullOrEmpty(@namespace))
        {
            envelope.Namespace = @namespace;
        }

        return envelope;
    }
}
