using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ControllerRuntime.Webhook;
using k8s;
using k8s.Models;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using Microsoft.AspNetCore.Http;

namespace ControllerRuntime.Conversion;

/// <summary>
/// Marks a Kubernetes resource version as the Hub version for multi-version CRD conversion.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/conversion.Hub.
/// </summary>
public interface IHub : IKubernetesObject<V1ObjectMeta>
{
    void Hub();
}

/// <summary>
/// Implemented by spoke versions of a multi-version CRD to convert to and from the <see cref="IHub"/> version.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/conversion.Convertible.
/// </summary>
public interface IConvertible : IKubernetesObject<V1ObjectMeta>
{
    void ConvertTo(IHub dst);
    void ConvertFrom(IHub src);
}

/// <summary>
/// Wire model for Kubernetes <c>apiextensions.k8s.io/v1</c> ConversionReview.
/// </summary>
public sealed class ConversionReview
{
    [JsonPropertyName("apiVersion")]
    public string ApiVersion { get; set; } = "apiextensions.k8s.io/v1";

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "ConversionReview";

    [JsonPropertyName("request")]
    public ConversionRequest? Request { get; set; }

    [JsonPropertyName("response")]
    public ConversionResponse? Response { get; set; }
}

/// <summary>
/// Wire model for Kubernetes <c>apiextensions.k8s.io/v1</c> ConversionRequest.
/// </summary>
public sealed class ConversionRequest
{
    [JsonPropertyName("uid")]
    public string Uid { get; set; } = string.Empty;

    [JsonPropertyName("desiredAPIVersion")]
    public string DesiredApiVersion { get; set; } = string.Empty;

    [JsonPropertyName("objects")]
    public IList<JsonObject>? Objects { get; set; } = [];
}

/// <summary>
/// Wire model for Kubernetes <c>apiextensions.k8s.io/v1</c> ConversionResponse.
/// </summary>
public sealed class ConversionResponse
{
    [JsonPropertyName("uid")]
    public string Uid { get; set; } = string.Empty;

    [JsonPropertyName("convertedObjects")]
    public IList<JsonObject>? ConvertedObjects { get; set; }

    [JsonPropertyName("result")]
    public V1Status Result { get; set; } = new() { Status = "Success" };
}

/// <summary>
/// HTTP and programmatic handler for Kubernetes <c>apiextensions.k8s.io/v1</c> CRD ConversionReview webhooks.
/// Converts objects between spoke and hub versions registered in <see cref="Scheme"/>.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/webhook/conversion.
/// </summary>
public sealed class ConversionWebhookHandler : IWebhookHandler
{
    private readonly Scheme _scheme;

    public ConversionWebhookHandler(Scheme scheme)
    {
        ArgumentNullException.ThrowIfNull(scheme);
        _scheme = scheme;
    }

    public async Task HandleAsync(HttpContext context)
    {
        if (context.Request.ContentType is null ||
            !context.Request.ContentType.Contains("application/json", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("Expected Content-Type: application/json", context.RequestAborted).ConfigureAwait(false);
            return;
        }

        var (readOk, body) = await WebhookBodyReader.TryReadBodyAsync(
            context,
            WebhookBodyReader.MaxConversionBodyBytes,
            context.RequestAborted).ConfigureAwait(false);
        if (!readOk || body is null)
        {
            return;
        }

        ConversionReview? review;
        try
        {
            review = KubeJsonSerializer.Deserialize<ConversionReview>(body);
        }
        catch (Exception ex)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync($"Failed to decode ConversionReview: {ex.Message}", context.RequestAborted).ConfigureAwait(false);
            return;
        }

        if (review?.Request is null)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("ConversionReview.request must not be null.", context.RequestAborted).ConfigureAwait(false);
            return;
        }

        var responseReview = HandleReview(review);
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/json";
        var responseJson = KubeJsonSerializer.Serialize(responseReview);
        await context.Response.WriteAsync(responseJson, context.RequestAborted).ConfigureAwait(false);
    }

    public ConversionReview HandleReview(ConversionReview review)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (review.Request is null)
        {
            throw new ArgumentException("ConversionReview.Request cannot be null.", nameof(review));
        }

        var req = review.Request;

        try
        {
            if (req.Objects is null)
            {
                throw new InvalidOperationException("ConversionRequest.objects must not be null.");
            }

            var desiredGv = GroupVersion.Parse(req.DesiredApiVersion);
            if (string.IsNullOrEmpty(desiredGv.Version))
            {
                throw new InvalidOperationException($"Invalid desiredAPIVersion '{req.DesiredApiVersion}'.");
            }

            var converted = new List<JsonObject>(req.Objects.Count);
            foreach (var rawObj in req.Objects)
            {
                if (rawObj is null)
                {
                    throw new InvalidOperationException("ConversionRequest.objects contains a null entry.");
                }

                var convertedObj = ConvertSingleObject(rawObj, desiredGv);
                converted.Add(convertedObj);
            }

            return new ConversionReview
            {
                ApiVersion = string.IsNullOrEmpty(review.ApiVersion) ? "apiextensions.k8s.io/v1" : review.ApiVersion,
                Kind = string.IsNullOrEmpty(review.Kind) ? "ConversionReview" : review.Kind,
                Response = new ConversionResponse
                {
                    Uid = req.Uid,
                    ConvertedObjects = converted,
                    Result = new V1Status { Status = "Success" }
                }
            };
        }
        catch (Exception ex)
        {
            return new ConversionReview
            {
                ApiVersion = string.IsNullOrEmpty(review.ApiVersion) ? "apiextensions.k8s.io/v1" : review.ApiVersion,
                Kind = string.IsNullOrEmpty(review.Kind) ? "ConversionReview" : review.Kind,
                Response = new ConversionResponse
                {
                    Uid = req.Uid,
                    Result = new V1Status
                    {
                        Status = "Failure",
                        Message = ex.Message,
                        Code = StatusCodes.Status500InternalServerError
                    }
                }
            };
        }
    }

    private JsonObject ConvertSingleObject(JsonObject rawObj, GroupVersion desiredGv)
    {
        var apiVersion = rawObj["apiVersion"]?.GetValue<string>() ?? string.Empty;
        var kind = rawObj["kind"]?.GetValue<string>() ?? string.Empty;
        if (string.IsNullOrEmpty(apiVersion) || string.IsNullOrEmpty(kind))
        {
            throw new InvalidOperationException("Source object must specify both apiVersion and kind.");
        }

        var srcGvk = GroupVersionKind.FromApiVersionAndKind(apiVersion, kind);

        if (!string.Equals(srcGvk.Group, desiredGv.Group, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Cross-group conversion is not allowed: source group '{srcGvk.Group}' does not match desired group '{desiredGv.Group}'.");
        }

        var dstGvk = desiredGv.WithKind(kind);

        if (!_scheme.TryGetType(srcGvk, out var srcType) || srcType is null)
        {
            throw new InvalidOperationException($"Source GVK '{srcGvk}' is not registered in Scheme.");
        }

        if (srcGvk == dstGvk)
        {
            return (JsonObject)rawObj.DeepClone();
        }

        if (!_scheme.TryGetEntry(dstGvk, out var dstEntry) || dstEntry is null)
        {
            throw new InvalidOperationException($"Destination GVK '{dstGvk}' is not registered in Scheme.");
        }

        // Validate that at most one IHub is registered for this group/kind (rejects ambiguous registrations).
        var dstType = dstEntry.ClrType;
        var hubEntry = FindUniqueHub(srcGvk.Group, srcGvk.Kind);

        var srcInstance = KubeJsonSerializer.Deserialize(rawObj.ToJsonString(), srcType) as IKubernetesObject<V1ObjectMeta>
                          ?? throw new InvalidOperationException($"Failed to deserialize source object of type {srcType.Name}.");

        var dstInstance = dstEntry.CreateInstance();

        if (srcInstance is IConvertible srcConvertible && dstInstance is IHub dstHub)
        {
            srcConvertible.ConvertTo(dstHub);
        }
        else if (srcInstance is IHub srcHub && dstInstance is IConvertible dstConvertible)
        {
            dstConvertible.ConvertFrom(srcHub);
        }
        else if (srcInstance is IConvertible spokeA && dstInstance is IConvertible spokeB)
        {
            // Spoke -> Hub -> Spoke
            if (hubEntry is null)
            {
                throw new InvalidOperationException($"No Hub type implementing IHub found for {srcGvk.Group}/{srcGvk.Kind}.");
            }

            var hub = (IHub)hubEntry.CreateInstance();
            spokeA.ConvertTo(hub);
            spokeB.ConvertFrom(hub);
        }
        else
        {
            throw new InvalidOperationException(
                $"Cannot convert from '{srcType.Name}' to '{dstType.Name}': types must implement IHub / IConvertible.");
        }

        // Read the original wire metadata because converters can alias or mutate the source.
        var original = rawObj["metadata"] as JsonObject;
        var origMeta = original is not null ? KubeJsonSerializer.Deserialize<V1ObjectMeta>(original.ToJsonString()) : null;
        var destination = dstInstance.Metadata;
        if (!string.IsNullOrEmpty(destination?.Uid) && !string.Equals(destination.Uid, origMeta?.Uid, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Conversion cannot change metadata.uid.");
        }

        if (destination is null)
        {
            dstInstance.Metadata = origMeta ?? new V1ObjectMeta();
        }
        else if (origMeta is not null)
        {
            var metadataWasUntouched = string.IsNullOrEmpty(destination.Name) &&
                                       string.IsNullOrEmpty(destination.GenerateName) &&
                                       string.IsNullOrEmpty(destination.Uid) &&
                                       string.IsNullOrEmpty(destination.NamespaceProperty) &&
                                       destination.Labels is null &&
                                       destination.Annotations is null &&
                                       destination.Finalizers is null;

            // Backfill missing identity fields from the wire object without resurrecting labels/annotations intentionally removed by a converter.
            if (string.IsNullOrEmpty(destination.Uid)) destination.Uid = origMeta.Uid;
            if (string.IsNullOrEmpty(destination.Name)) destination.Name = origMeta.Name;
            if (string.IsNullOrEmpty(destination.NamespaceProperty)) destination.NamespaceProperty = origMeta.NamespaceProperty;
            if (string.IsNullOrEmpty(destination.GenerateName)) destination.GenerateName = origMeta.GenerateName;
            if (string.IsNullOrEmpty(destination.ResourceVersion)) destination.ResourceVersion = origMeta.ResourceVersion;
            destination.Generation ??= origMeta.Generation;
            destination.CreationTimestamp ??= origMeta.CreationTimestamp;
            destination.DeletionTimestamp ??= origMeta.DeletionTimestamp;
            destination.DeletionGracePeriodSeconds ??= origMeta.DeletionGracePeriodSeconds;

            if (metadataWasUntouched)
            {
                destination.Labels = origMeta.Labels;
                destination.Annotations = origMeta.Annotations;
                destination.Finalizers = origMeta.Finalizers;
                destination.OwnerReferences = origMeta.OwnerReferences;
                destination.ManagedFields = origMeta.ManagedFields;
            }
        }

        dstInstance.ApiVersion = dstGvk.ApiVersion;
        dstInstance.Kind = dstGvk.Kind;

        var dstJson = KubeJsonSerializer.Serialize(dstInstance, dstType);
        return JsonNode.Parse(dstJson) as JsonObject
               ?? throw new InvalidOperationException($"Failed to serialize converted object of type {dstType.Name}.");
    }

    private SchemeEntry? FindUniqueHub(string group, string kind)
    {
        var matches = new List<SchemeEntry>();
        foreach (var entry in _scheme.AllEntries)
        {
            if (string.Equals(entry.Gvk.Group, group, StringComparison.Ordinal) &&
                string.Equals(entry.Gvk.Kind, kind, StringComparison.Ordinal) &&
                typeof(IHub).IsAssignableFrom(entry.ClrType))
            {
                matches.Add(entry);
            }
        }

        if (matches.Count > 1)
        {
            throw new InvalidOperationException(
                $"Ambiguous conversion hub: multiple IHub types registered for '{group}/{kind}' ({string.Join(", ", matches.Select(t => t.ClrType.Name))}).");
        }

        return matches.Count == 1 ? matches[0] : null;
    }

    public static bool IsConvertibleType(Scheme scheme, Type type)
    {
        if (typeof(IConvertible).IsAssignableFrom(type))
        {
            return true;
        }

        if (typeof(IHub).IsAssignableFrom(type) && scheme.TryGetGvk(type, out var gvk))
        {
            return scheme.AllEntries.Any(e =>
                string.Equals(e.Gvk.Group, gvk.Group, StringComparison.Ordinal) &&
                string.Equals(e.Gvk.Kind, gvk.Kind, StringComparison.Ordinal) &&
                typeof(IConvertible).IsAssignableFrom(e.ClrType));
        }

        return false;
    }
}
