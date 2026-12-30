using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using k8s;
using k8s.Models;
using Microsoft.AspNetCore.Http;

namespace ControllerRuntime.Webhook;

/// <summary>
/// Wire model for Kubernetes <c>admission.k8s.io/v1</c> AdmissionReview.
/// </summary>
public sealed class V1AdmissionReview
{
    [JsonPropertyName("apiVersion")]
    public string ApiVersion { get; set; } = "admission.k8s.io/v1";

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "AdmissionReview";

    [JsonPropertyName("request")]
    public V1AdmissionRequest? Request { get; set; }

    [JsonPropertyName("response")]
    public V1AdmissionResponse? Response { get; set; }
}

/// <summary>
/// Wire model for Kubernetes <c>admission.k8s.io/v1</c> AdmissionRequest.
/// </summary>
public sealed class V1AdmissionRequest
{
    [JsonPropertyName("uid")]
    public string Uid { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public AdmissionGroupVersionKind? Kind { get; set; }

    [JsonPropertyName("resource")]
    public AdmissionGroupVersionResource? Resource { get; set; }

    [JsonPropertyName("subResource")]
    public string? SubResource { get; set; }

    [JsonPropertyName("requestKind")]
    public AdmissionGroupVersionKind? RequestKind { get; set; }

    [JsonPropertyName("requestResource")]
    public AdmissionGroupVersionResource? RequestResource { get; set; }

    [JsonPropertyName("requestSubResource")]
    public string? RequestSubResource { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("namespace")]
    public string? Namespace { get; set; }

    [JsonPropertyName("operation")]
    public string Operation { get; set; } = string.Empty;

    [JsonPropertyName("userInfo")]
    public AdmissionUserInfo? UserInfo { get; set; }

    [JsonPropertyName("object")]
    public JsonNode? Object { get; set; }

    [JsonPropertyName("oldObject")]
    public JsonNode? OldObject { get; set; }

    [JsonPropertyName("dryRun")]
    public bool? DryRun { get; set; }

    [JsonPropertyName("options")]
    public JsonNode? Options { get; set; }
}

/// <summary>
/// Wire model for Kubernetes <c>admission.k8s.io/v1</c> AdmissionResponse.
/// </summary>
public sealed class V1AdmissionResponse
{
    [JsonPropertyName("uid")]
    public string Uid { get; set; } = string.Empty;

    [JsonPropertyName("allowed")]
    public bool Allowed { get; set; }

    [JsonPropertyName("status")]
    public V1Status? Status { get; set; }

    [JsonPropertyName("patch")]
    public string? Patch { get; set; }

    [JsonPropertyName("patchType")]
    public string? PatchType { get; set; }

    [JsonPropertyName("auditAnnotations")]
    public IDictionary<string, string>? AuditAnnotations { get; set; }

    [JsonPropertyName("warnings")]
    public IList<string>? Warnings { get; set; }
}

public sealed class AdmissionGroupVersionKind
{
    [JsonPropertyName("group")]
    public string Group { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;
}

public sealed class AdmissionGroupVersionResource
{
    [JsonPropertyName("group")]
    public string Group { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("resource")]
    public string Resource { get; set; } = string.Empty;
}

public sealed class AdmissionUserInfo
{
    [JsonPropertyName("username")]
    public string? Username { get; set; }

    [JsonPropertyName("uid")]
    public string? Uid { get; set; }

    [JsonPropertyName("groups")]
    public IList<string>? Groups { get; set; }

    [JsonPropertyName("extra")]
    public IDictionary<string, IList<string>>? Extra { get; set; }
}

/// <summary>
/// HTTP handler registered on an <see cref="IWebhookServer"/>.
/// </summary>
public interface IWebhookHandler
{
    Task HandleAsync(HttpContext context);
}

/// <summary>
/// Mutating webhook contract for setting default values on a Kubernetes resource.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/webhook/admission.Defaulter.
/// </summary>
public interface ICustomDefaulter<in T>
    where T : class, IKubernetesObject<V1ObjectMeta>
{
    Task DefaultAsync(T obj, CancellationToken cancellationToken = default);
}

/// <summary>
/// Validating webhook contract for validating Create, Update, and Delete operations.
/// Return optional warnings; throw an exception to deny the admission request.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/webhook/admission.Validator.
/// </summary>
public interface ICustomValidator<in T>
    where T : class, IKubernetesObject<V1ObjectMeta>
{
    Task<IReadOnlyList<string>?> ValidateCreateAsync(T obj, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>?> ValidateUpdateAsync(T oldObj, T newObj, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>?> ValidateDeleteAsync(T obj, CancellationToken cancellationToken = default);
}

/// <summary>The admission request associated with the current asynchronous callback.</summary>
public static class AdmissionContext
{
    private static readonly AsyncLocal<V1AdmissionRequest?> Request = new();
    public static V1AdmissionRequest? Current => Request.Value;

    internal sealed class AdmissionRequestContext : IDisposable
    {
        private readonly V1AdmissionRequest? _previous = Current;
        internal AdmissionRequestContext(V1AdmissionRequest request) => Request.Value = request;
        public void Dispose() => Request.Value = _previous;
    }
}
