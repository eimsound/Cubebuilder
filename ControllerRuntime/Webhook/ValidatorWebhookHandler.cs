using k8s;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Serialization;
using Microsoft.AspNetCore.Http;

namespace ControllerRuntime.Webhook;

/// <summary>
/// Handles validating <see cref="V1AdmissionReview"/> requests by invoking <see cref="ICustomValidator{T}"/>
/// for CREATE, UPDATE, and DELETE operations.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/webhook/admission.WithValidator.
/// </summary>
public sealed class ValidatorWebhookHandler<T> : IWebhookHandler
    where T : class, IKubernetesObject<V1ObjectMeta>
{
    private readonly ICustomValidator<T> _validator;

    public ValidatorWebhookHandler(ICustomValidator<T> validator)
    {
        ArgumentNullException.ThrowIfNull(validator);
        _validator = validator;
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
            return BuildDeniedResponse(apiVersion, kind, req.Uid ?? "", StatusCodes.Status400BadRequest, "BadRequest",
                "AdmissionRequest.uid and operation are required.", null);
        using var scope = new AdmissionContext.AdmissionRequestContext(req);


        var operation = req.Operation?.ToUpperInvariant();
        T? obj = null;
        T? oldObj = null;

        // Decode request payload(s) first so FormatException only applies to decoding, not user validator exceptions.
        try
        {
            switch (operation)
            {
                case "CONNECT":
                    break;
                case "CREATE":
                    obj = DecodeObject(req.Object, "object");
                    break;
                case "UPDATE":
                    oldObj = DecodeObject(req.OldObject, "oldObject");
                    obj = DecodeObject(req.Object, "object");
                    break;
                case "DELETE":
                    obj = DecodeObject(req.OldObject ?? req.Object, "oldObject");
                    break;
                default:
                    return BuildDeniedResponse(apiVersion, kind, req.Uid, StatusCodes.Status400BadRequest, "BadRequest", $"Unknown admission operation '{req.Operation}'.", null);
            }
        }
        catch (FormatException ex)
        {
            return BuildDeniedResponse(apiVersion, kind, req.Uid, StatusCodes.Status400BadRequest, "BadRequest", ex.Message, null);
        }

        IReadOnlyList<string>? warnings = null;
        try
        {
            warnings = operation switch
            {
                "CONNECT" => null,
                "CREATE" => await _validator.ValidateCreateAsync(obj!, cancellationToken).ConfigureAwait(false),
                "UPDATE" => await _validator.ValidateUpdateAsync(oldObj!, obj!, cancellationToken).ConfigureAwait(false),
                "DELETE" => await _validator.ValidateDeleteAsync(obj!, cancellationToken).ConfigureAwait(false),
                _ => null
            };
        }
        catch (Exception ex)
        {
            var code = KubeErrorHelper.GetStatusCode(ex) is { } statusCode
                ? (int)statusCode
                : StatusCodes.Status403Forbidden;
            var reason = KubeErrorHelper.GetReason(ex) ?? "Forbidden";
            return BuildDeniedResponse(apiVersion, kind, req.Uid, code, reason, ex.Message, warnings);
        }

        return new V1AdmissionReview
        {
            ApiVersion = apiVersion,
            Kind = kind,
            Response = new V1AdmissionResponse
            {
                Uid = req.Uid,
                Allowed = true,
                Warnings = warnings is { Count: > 0 } ? warnings.ToList() : null
            }
        };
    }

    private static T DecodeObject(System.Text.Json.Nodes.JsonNode? node, string fieldName)
    {
        if (node is null)
        {
            throw new FormatException($"AdmissionRequest.{fieldName} is required.");
        }

        try
        {
            return KubeJsonSerializer.Deserialize<T>(node.ToJsonString())
                   ?? throw new FormatException($"Failed to decode AdmissionRequest.{fieldName} into {typeof(T).Name}.");
        }
        catch (FormatException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new FormatException($"Failed to decode AdmissionRequest.{fieldName}: {ex.Message}", ex);
        }
    }

    private static V1AdmissionReview BuildDeniedResponse(
        string apiVersion,
        string kind,
        string uid,
        int statusCode,
        string reason,
        string message,
        IReadOnlyList<string>? warnings) =>
        new()
        {
            ApiVersion = apiVersion,
            Kind = kind,
            Response = new V1AdmissionResponse
            {
                Uid = uid,
                Allowed = false,
                Warnings = warnings is { Count: > 0 } ? warnings.ToList() : null,
                Status = new V1Status
                {
                    Status = "Failure",
                    Code = statusCode,
                    Reason = reason,
                    Message = message
                }
            }
        };
}
