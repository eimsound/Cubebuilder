using System.Text;
using System.Text.Json.Nodes;
using ControllerRuntime.Client;
using k8s;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Serialization;
using Microsoft.AspNetCore.Http;

namespace ControllerRuntime.Webhook;

internal static class WebhookBodyReader
{
    public const int MaxAdmissionBodyBytes = 7 * 1024 * 1024; // 7 MB
    public const int MaxConversionBodyBytes = 4 * 1024 * 1024; // 4 MB

    public static async Task<(bool Success, string? Body)> TryReadBodyAsync(
        HttpContext context,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        if (context.Request.ContentLength is { } contentLength && contentLength > maxBytes)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            await context.Response.WriteAsync(
                $"Request body exceeds maximum allowed size of {maxBytes} bytes.",
                cancellationToken).ConfigureAwait(false);
            return (false, null);
        }

        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        long totalRead = 0;

        while (true)
        {
            var read = await context.Request.Body.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
            if (totalRead > maxBytes)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                await context.Response.WriteAsync(
                    $"Request body exceeds maximum allowed size of {maxBytes} bytes.",
                    cancellationToken).ConfigureAwait(false);
                return (false, null);
            }

            ms.Write(buffer, 0, read);
        }

        var text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        return (true, text);
    }
}

/// <summary>
/// Handles mutating <see cref="V1AdmissionReview"/> requests by invoking <see cref="ICustomDefaulter{T}"/>
/// and computing an RFC 6902 JSON Patch diff between the original and defaulted object while preserving
/// unknown fields (including inside arrays).
/// Mirrors sigs.k8s.io/controller-runtime/pkg/webhook/admission.WithDefaulter.
/// </summary>
public sealed class DefaulterWebhookHandler<T> : IWebhookHandler
    where T : class, IKubernetesObject<V1ObjectMeta>
{
    private readonly ICustomDefaulter<T> _defaulter;

    public DefaulterWebhookHandler(ICustomDefaulter<T> defaulter)
    {
        ArgumentNullException.ThrowIfNull(defaulter);
        _defaulter = defaulter;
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
            WebhookBodyReader.MaxAdmissionBodyBytes,
            context.RequestAborted).ConfigureAwait(false);
        if (!readOk || body is null)
        {
            return;
        }

        V1AdmissionReview? review;
        try
        {
            review = KubeJsonSerializer.Deserialize<V1AdmissionReview>(body);
        }
        catch (Exception ex)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync($"Failed to decode AdmissionReview: {ex.Message}", context.RequestAborted).ConfigureAwait(false);
            return;
        }

        if (review?.Request is null)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("AdmissionReview.request must not be null.", context.RequestAborted).ConfigureAwait(false);
            return;
        }

        var responseReview = await HandleReviewAsync(review, context.RequestAborted).ConfigureAwait(false);
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(KubeJsonSerializer.Serialize(responseReview), context.RequestAborted).ConfigureAwait(false);
    }

    public async Task<V1AdmissionReview> HandleReviewAsync(V1AdmissionReview review, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (review.Request is null)
        {
            throw new ArgumentException("AdmissionReview.Request cannot be null.", nameof(review));
        }

        var req = review.Request;
        var apiVersion = string.IsNullOrEmpty(review.ApiVersion) ? "admission.k8s.io/v1" : review.ApiVersion;
        var kind = string.IsNullOrEmpty(review.Kind) ? "AdmissionReview" : review.Kind;
        if (string.IsNullOrWhiteSpace(req.Uid) || string.IsNullOrWhiteSpace(req.Operation))
            return BuildErrorResponse(apiVersion, kind, req.Uid ?? "", StatusCodes.Status400BadRequest, "BadRequest",
                "AdmissionRequest.uid and operation are required.");
        using var scope = new AdmissionContext.AdmissionRequestContext(req);


        // Always allow DELETE operations without mutating
        if (string.Equals(req.Operation, "DELETE", StringComparison.OrdinalIgnoreCase))
        {
            return new V1AdmissionReview
            {
                ApiVersion = apiVersion,
                Kind = kind,
                Response = new V1AdmissionResponse
                {
                    Uid = req.Uid,
                    Allowed = true,
                    Status = new V1Status { Code = StatusCodes.Status200OK }
                }
            };
        }

        if (req.Object is null)
        {
            return BuildErrorResponse(apiVersion, kind, req.Uid, StatusCodes.Status400BadRequest, "BadRequest", "AdmissionRequest.object is required for defaulting.");
        }

        T obj;
        JsonObject baselineNode;
        try
        {
            var rawJson = req.Object.ToJsonString();
            obj = KubeJsonSerializer.Deserialize<T>(rawJson)
                  ?? throw new InvalidOperationException($"Failed to deserialize object into {typeof(T).Name}.");

            baselineNode = JsonNode.Parse(KubeJsonSerializer.Serialize(obj, obj.GetType())) as JsonObject ?? new JsonObject();
        }
        catch (Exception ex)
        {
            return BuildErrorResponse(apiVersion, kind, req.Uid, StatusCodes.Status400BadRequest, "BadRequest", $"Failed to decode object: {ex.Message}");
        }

        try
        {
            await _defaulter.DefaultAsync(obj, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var code = KubeErrorHelper.GetStatusCode(ex) is { } statusCode
                ? (int)statusCode
                : StatusCodes.Status403Forbidden;
            var reason = KubeErrorHelper.GetReason(ex) ?? MapReason(code);
            return BuildErrorResponse(apiVersion, kind, req.Uid, code, reason, ex.Message);
        }

        var defaultedNode = JsonNode.Parse(KubeJsonSerializer.Serialize(obj, obj.GetType())) as JsonObject ?? new JsonObject();
        var merged = ApplyDefaulterDelta(req.Object, baselineNode, defaultedNode);
        var patchOps = JsonPatchHelper.ComputeJsonPatch(req.Object, merged);

        var response = new V1AdmissionResponse
        {
            Uid = req.Uid,
            Allowed = true
        };

        if (patchOps.Count > 0)
        {
            var patchBytes = Encoding.UTF8.GetBytes(patchOps.ToJsonString());
            response.Patch = Convert.ToBase64String(patchBytes);
            response.PatchType = "JSONPatch";
        }

        return new V1AdmissionReview
        {
            ApiVersion = apiVersion,
            Kind = kind,
            Response = response
        };
    }

    // Replay only typed changes. Unknown extension fields belong to the original element,
    // even when the defaulter has inserted, removed or reordered its siblings.
    private static JsonNode? ApplyDefaulterDelta(JsonNode? original, JsonNode? before, JsonNode? after)
    {
        if (JsonNode.DeepEquals(before, after)) return original?.DeepClone();
        if (before is JsonObject oldObj && after is JsonObject newObj)
        {
            var result = original?.DeepClone() as JsonObject ?? new JsonObject();
            foreach (var (key, _) in oldObj)
                if (!newObj.ContainsKey(key)) result.Remove(key);
            foreach (var (key, value) in newObj)
            {
                if (!oldObj.TryGetPropertyValue(key, out var prior))
                    result[key] = value?.DeepClone();
                else if (!JsonNode.DeepEquals(prior, value))
                    result[key] = ApplyDefaulterDelta(result[key], prior, value);
            }
            return result;
        }
        if (original is JsonArray raw && before is JsonArray oldItems && after is JsonArray newItems)
        {
            var remaining = Enumerable.Range(0, Math.Min(raw.Count, oldItems.Count)).ToList();
            var result = new JsonArray();
            foreach (var item in newItems)
            {
                var position = remaining.FindIndex(i => JsonNode.DeepEquals(oldItems[i], item));
                if (position < 0 && item is JsonObject obj)
                {
                    foreach (var key in new[] { "name", "key", "id", "uid", "containerPort", "port", "type" })
                    {
                        if (obj[key] is not JsonValue identity) continue;
                        position = remaining.FindIndex(i => oldItems[i] is JsonObject prior && JsonNode.DeepEquals(prior[key], identity));
                        break;
                    }
                }
                if (position < 0)
                {
                    result.Add(item?.DeepClone());
                    continue;
                }
                var index = remaining[position];
                remaining.RemoveAt(position);
                result.Add(ApplyDefaulterDelta(raw[index], oldItems[index], item));
            }
            return result;
        }
        return after?.DeepClone();
    }

    private static string MapReason(int statusCode) => statusCode switch
    {
        StatusCodes.Status400BadRequest => "BadRequest",
        StatusCodes.Status401Unauthorized => "Unauthorized",
        StatusCodes.Status403Forbidden => "Forbidden",
        StatusCodes.Status404NotFound => "NotFound",
        StatusCodes.Status409Conflict => "Conflict",
        StatusCodes.Status422UnprocessableEntity => "Invalid",
        _ => "InternalError"
    };

    private static V1AdmissionReview BuildErrorResponse(
        string apiVersion,
        string kind,
        string uid,
        int statusCode,
        string reason,
        string message) =>
        new()
        {
            ApiVersion = apiVersion,
            Kind = kind,
            Response = new V1AdmissionResponse
            {
                Uid = uid,
                Allowed = false,
                Status = new V1Status
                {
                    Status = "Failure",
                    Reason = reason,
                    Code = statusCode,
                    Message = message
                }
            }
        };
}
