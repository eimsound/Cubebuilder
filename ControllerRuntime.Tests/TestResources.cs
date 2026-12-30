using System.Text.Json.Serialization;
using ControllerRuntime.Conversion;
using ControllerRuntime.Webhook;
using k8s.Models;
using KubeMachinery.Annotations;
using KubeMachinery.Schema;

namespace ControllerRuntime.Tests;

[KubebuilderObject(Root = true)]
[KubebuilderResource(Group = "apps.example.io", Version = "v1", Kind = "Widget", Plural = "widgets")]
[KubebuilderSubresourceStatus]
public sealed class WidgetV1 : CustomResource<WidgetSpec, WidgetStatus>, IHub
{
    public WidgetV1()
    {
        ApiVersion = "apps.example.io/v1";
        Kind = "Widget";
    }

    public void Hub()
    {
    }
}

public sealed class WidgetSpec
{
    [JsonPropertyName("image")]
    public string? Image { get; set; }

    [JsonPropertyName("replicas")]
    public int? Replicas { get; set; }

    [JsonPropertyName("tier")]
    public string? Tier { get; set; }
}

public sealed class WidgetStatus
{
    [JsonPropertyName("readyReplicas")]
    public int ReadyReplicas { get; set; }

    [JsonPropertyName("phase")]
    public string? Phase { get; set; }
}

[KubebuilderObject(Root = true)]
[KubebuilderResource(Group = "apps.example.io", Version = "v1alpha1", Kind = "Widget", Plural = "widgets")]
[KubebuilderSubresourceStatus]
public sealed class WidgetV1Alpha1 : CustomResource<WidgetAlphaSpec, WidgetStatus>, Conversion.IConvertible
{
    public WidgetV1Alpha1()
    {
        ApiVersion = "apps.example.io/v1alpha1";
        Kind = "Widget";
    }

    public void ConvertTo(IHub dst)
    {
        if (dst is not WidgetV1 hub)
        {
            throw new InvalidOperationException($"Unsupported hub type {dst.GetType().Name}.");
        }

        hub.Metadata = Metadata;
        hub.Spec = new WidgetSpec
        {
            Image = Spec.ContainerImage,
            Replicas = Spec.Count,
            Tier = "alpha-converted"
        };
        hub.Status = Status;
    }

    public void ConvertFrom(IHub src)
    {
        if (src is not WidgetV1 hub)
        {
            throw new InvalidOperationException($"Unsupported hub type {src.GetType().Name}.");
        }

        Metadata = hub.Metadata;
        Spec = new WidgetAlphaSpec
        {
            ContainerImage = hub.Spec.Image,
            Count = hub.Spec.Replicas
        };
        Status = hub.Status;
    }
}

public sealed class WidgetAlphaSpec
{
    [JsonPropertyName("containerImage")]
    public string? ContainerImage { get; set; }

    [JsonPropertyName("count")]
    public int? Count { get; set; }
}

public sealed class WidgetDefaulter : ICustomDefaulter<WidgetV1>
{
    public Task DefaultAsync(WidgetV1 obj, CancellationToken cancellationToken = default)
    {
        obj.Spec ??= new WidgetSpec();
        obj.Spec.Replicas ??= 3;
        obj.Spec.Tier ??= "standard";
        return Task.CompletedTask;
    }
}

public sealed class WidgetValidator : ICustomValidator<WidgetV1>
{
    public Task<IReadOnlyList<string>?> ValidateCreateAsync(WidgetV1 obj, CancellationToken cancellationToken = default)
    {
        if (obj.Spec.Replicas is < 0)
        {
            throw new InvalidOperationException("spec.replicas must be non-negative");
        }

        var warnings = obj.Spec.Tier == "legacy" ? new[] { "tier 'legacy' is deprecated" } : null;
        return Task.FromResult<IReadOnlyList<string>?>(warnings);
    }

    public Task<IReadOnlyList<string>?> ValidateUpdateAsync(WidgetV1 oldObj, WidgetV1 newObj, CancellationToken cancellationToken = default)
    {
        if (newObj.Spec.Replicas is > 100)
        {
            throw new InvalidOperationException("spec.replicas cannot exceed 100");
        }

        return Task.FromResult<IReadOnlyList<string>?>(null);
    }

    public Task<IReadOnlyList<string>?> ValidateDeleteAsync(WidgetV1 obj, CancellationToken cancellationToken = default)
    {
        if (obj.Metadata.Annotations?.TryGetValue("protect-delete", out var v) == true && v == "true")
        {
            throw new InvalidOperationException("object is protected from deletion");
        }

        return Task.FromResult<IReadOnlyList<string>?>(null);
    }
}

public static class TestSchemeFactory
{
    public static Scheme Create()
    {
        var scheme = Scheme.CreateDefault();
        scheme.AddKnownType<WidgetV1>();
        scheme.AddKnownType<WidgetV1Alpha1>();
        return scheme;
    }
}
