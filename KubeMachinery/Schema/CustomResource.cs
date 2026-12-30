using System.Text.Json.Serialization;
using k8s;
using k8s.Models;
using KubeMachinery.Serialization;

namespace KubeMachinery.Schema;

/// <summary>
/// Non-generic deep-copy contract mirroring Kubernetes runtime.Object DeepCopyObject.
/// </summary>
public interface IDeepCopyable
{
    object DeepCopyObject();
}

/// <summary>
/// Strongly-typed deep-copy contract for Kubernetes resources and sub-structs.
/// </summary>
public interface IDeepCopyable<out T> : IDeepCopyable where T : class
{
    T DeepCopy();
}

/// <summary>
/// Marker interface for Kubernetes custom resources interoperable with KubernetesClient.
/// </summary>
public interface ICustomResource : IKubernetesObject<V1ObjectMeta>, IDeepCopyable
{
}

/// <summary>
/// Base class for Kubernetes Custom Resources without typed Spec/Status.
/// </summary>
public abstract class CustomResource : ICustomResource
{
    [JsonPropertyName("apiVersion")]
    public string ApiVersion { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("metadata")]
    public V1ObjectMeta Metadata { get; set; } = new();

    public virtual object DeepCopyObject()
    {
        var json = KubeJsonSerializer.Serialize(this, GetType());
        return KubeJsonSerializer.Deserialize(json, GetType())
               ?? throw new InvalidOperationException($"Failed to deep copy {GetType().FullName}.");
    }
}

/// <summary>
/// Base class for Kubernetes Custom Resources with a typed Spec.
/// </summary>
public abstract class CustomResource<TSpec> : CustomResource where TSpec : new()
{
    [JsonPropertyName("spec")]
    public TSpec Spec { get; set; } = new();
}

/// <summary>
/// Base class for Kubernetes Custom Resources with typed Spec and Status subresource.
/// </summary>
public abstract class CustomResource<TSpec, TStatus> : CustomResource<TSpec>
    where TSpec : new()
{
    [JsonPropertyName("status")]
    public TStatus? Status { get; set; }
}

/// <summary>
/// List wrapper for Kubernetes Custom Resources.
/// </summary>
public class CustomResourceList<TItem> : IKubernetesObject<V1ListMeta>, IItems<TItem>
    where TItem : IKubernetesObject<V1ObjectMeta>
{
    [JsonPropertyName("apiVersion")]
    public string ApiVersion { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("metadata")]
    public V1ListMeta Metadata { get; set; } = new();

    [JsonPropertyName("items")]
    public IList<TItem> Items { get; set; } = [];
}
