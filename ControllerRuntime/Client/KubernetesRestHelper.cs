using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using k8s;
using k8s.Models;
using KubeMachinery.Annotations;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;

namespace ControllerRuntime.Client;

/// <summary>
/// Shared REST request builder and status error parser
/// for <see cref="KubernetesApiClient"/> and <see cref="ControllerRuntime.Cache.InformerCache"/>.
/// </summary>
internal static class KubernetesRestHelper
{
    private static void ValidateSegment(string? value, string parameter)
    {
        if (string.IsNullOrWhiteSpace(value) || value is "." or ".." || value.Contains('/'))
            throw new ArgumentException("Invalid Kubernetes path segment.", parameter);
    }

    internal static void ValidateKey(NamespacedName key, bool namespaced, string? subResource = null)
    {
        ValidateSegment(key.Name, nameof(key.Name));
        if (namespaced) ValidateSegment(key.Namespace, nameof(key.Namespace));
        if (subResource is not null) ValidateSegment(subResource, nameof(subResource));
    }

    public static string BuildResourcePath(GroupVersionResource gvr, bool namespaced, NamespacedName key, string? subResource = null)
    {
        ValidateKey(key, namespaced, subResource);
        var collection = BuildCollectionPath(gvr, namespaced ? key.Namespace : null);
        return collection + "/" + Uri.EscapeDataString(key.Name) +
            (subResource is null ? "" : "/" + Uri.EscapeDataString(subResource));
    }

    public static string BuildCollectionPath(GroupVersionResource gvr, string? ns, bool requireNamespace = false)
    {
        var sb = new StringBuilder();
        if (string.IsNullOrEmpty(gvr.Group))
        {
            sb.Append("/api/").Append(Uri.EscapeDataString(gvr.Version));
        }
        else
        {
            sb.Append("/apis/")
              .Append(Uri.EscapeDataString(gvr.Group))
              .Append('/')
              .Append(Uri.EscapeDataString(gvr.Version));
        }

        if (requireNamespace || !string.IsNullOrEmpty(ns))
        {
            ValidateSegment(ns, nameof(ns));
            sb.Append("/namespaces/").Append(Uri.EscapeDataString(ns!));
        }

        sb.Append('/').Append(Uri.EscapeDataString(gvr.Resource));

        return sb.ToString();
    }

    public static Uri BuildRequestUri(
        Uri baseUri,
        string relativePath,
        IEnumerable<KeyValuePair<string, string>>? queryParams = null)
    {
        var baseText = baseUri.AbsoluteUri.TrimEnd('/');
        var path = relativePath.StartsWith('/') ? relativePath : "/" + relativePath;
        var sb = new StringBuilder(baseText).Append(path);

        if (queryParams is not null)
        {
            var first = !path.Contains('?');
            foreach (var (key, value) in queryParams)
            {
                if (string.IsNullOrEmpty(key) || value is null)
                {
                    continue;
                }

                sb.Append(first ? '?' : '&');
                first = false;
                sb.Append(Uri.EscapeDataString(key))
                  .Append('=')
                  .Append(Uri.EscapeDataString(value));
            }
        }

        return new Uri(sb.ToString(), UriKind.Absolute);
    }

    public static async Task<HttpResponseMessage> SendAsync(
        KubeHttpTransport transport,
        HttpMethod method,
        string relativePath,
        IEnumerable<KeyValuePair<string, string>>? queryParams = null,
        RestResource? resource = null,
        IKubernetesObject? body = null,
        byte[]? patch = null,
        string? patchType = null,
        HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead,
        CancellationToken cancellationToken = default)
    {
        var config = transport.Media.ForResource(resource);
        var (bytes, contentType) = body is null ? (patch, patchType) : transport.Media.Encode(body, config.ContentType);
        var result = await SendCoreAsync(transport, method, relativePath, queryParams, config.Accept, bytes, contentType,
            completionOption, cancellationToken).ConfigureAwait(false);
        return result.Message;
    }

    public static async Task<T> GetStreamedAsync<T>(
        KubeHttpTransport transport, string path, IEnumerable<KeyValuePair<string, string>>? query,
        Func<Stream, CancellationToken, Task<T>> read, CancellationToken cancellationToken, RestResource? resource = null)
    {
        var config = transport.Media.ForResource(resource);
        var result = await SendCoreAsync(transport, HttpMethod.Get, path, query, config.Accept, null, null,
            HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        using var response = result.Message;
        return await result.ReadBodyAsync(async (content, token) =>
        {
            await using var stream = transport.Media.ResponseSerializer(content).MediaType == KubeMediaTypes.Json
                ? await content.ReadAsStreamAsync(token).ConfigureAwait(false)
                : new MemoryStream(await transport.Media.ReadJsonAsync(content, token).ConfigureAwait(false), writable: false);
            return await read(stream, token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<KubeHttpTransport.Response> SendCoreAsync(
        KubeHttpTransport transport, HttpMethod method, string relativePath,
        IEnumerable<KeyValuePair<string, string>>? queryParams, string accept, byte[]? bodyBytes, string? contentType,
        HttpCompletionOption completionOption, CancellationToken cancellationToken)
    {
        var uri = BuildRequestUri(transport.BaseUri, relativePath, queryParams);
        var mediaType = bodyBytes is not null ? MediaTypeHeaderValue.Parse(contentType ?? "application/json") : null;

        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, uri);
            request.Headers.Accept.ParseAdd(accept);

            if (bodyBytes is not null)
            {
                var content = new ByteArrayContent(bodyBytes);
                content.Headers.ContentType = mediaType;
                request.Content = content;
            }

            var result = await transport.SendAsync(request, completionOption, cancellationToken).ConfigureAwait(false);
            var response = result.Message;
            if (response.IsSuccessStatusCode)
            {
                return result;
            }

            TimeSpan effectiveDelay;
            using (response)
            {
                if (response.StatusCode == HttpStatusCode.UnsupportedMediaType)
                    transport.Media.UnsupportedMediaType(mediaType?.MediaType);
                var retryDelay = TryParseRetryAfterHeader(response.Headers, transport.TimeProvider);
                var errorBody = completionOption == HttpCompletionOption.ResponseHeadersRead
                    ? await result.ReadBodyAsync(transport.Media.ReadErrorAsync, cancellationToken).ConfigureAwait(false)
                    : await transport.Media.ReadErrorAsync(response.Content, cancellationToken).ConfigureAwait(false);
                var apiException = ParseErrorResponse(response.StatusCode, errorBody);
                if (retryDelay is null &&
                    apiException.Status?.Details?.RetryAfterSeconds is int statusSeconds &&
                    statusSeconds >= 0)
                {
                    retryDelay = TimeSpan.FromSeconds(statusSeconds);
                }

                if (attempt >= transport.MaxThrottleRetries || retryDelay is null ||
                    response.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable))
                {
                    throw apiException;
                }

                effectiveDelay = retryDelay.Value;
            }

            // Retry-After may exceed the maximum supported timer interval.
            var maxInterval = TimeSpan.FromMilliseconds(int.MaxValue - 1);
            var started = transport.TimeProvider.GetTimestamp();
            var remaining = effectiveDelay;
            while (remaining > maxInterval)
            {
                await Task.Delay(maxInterval, transport.TimeProvider, cancellationToken).ConfigureAwait(false);
                remaining = effectiveDelay - transport.TimeProvider.GetElapsedTime(started);
            }

            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining, transport.TimeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static TimeSpan? TryParseRetryAfterHeader(HttpResponseHeaders headers, TimeProvider timeProvider)
    {
        if (headers.RetryAfter is { } retryAfter)
        {
            if (retryAfter.Delta is { } delta)
            {
                return delta > TimeSpan.Zero ? delta : TimeSpan.Zero;
            }

            if (retryAfter.Date is { } date)
            {
                var diff = date - timeProvider.GetUtcNow();
                return diff > TimeSpan.Zero ? diff : TimeSpan.Zero;
            }
        }

        if (headers.TryGetValues("Retry-After", out var values))
        {
            foreach (var raw in values)
            {
                var trimmed = raw.Trim();
                if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
                {
                    return seconds > 0 ? TimeSpan.FromSeconds(seconds) : TimeSpan.Zero;
                }

                if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedDate))
                {
                    var diff = parsedDate - timeProvider.GetUtcNow();
                    return diff > TimeSpan.Zero ? diff : TimeSpan.Zero;
                }
            }
        }

        return null;
    }

    public static KubeApiException ParseErrorResponse(HttpStatusCode statusCode, string? responseBody)
    {
        var reason = MapDefaultReason(statusCode);
        var message = string.IsNullOrWhiteSpace(responseBody)
            ? $"Kubernetes API request failed with HTTP {(int)statusCode} ({statusCode})."
            : responseBody;
        V1Status? parsedStatus = null;

        if (!string.IsNullOrWhiteSpace(responseBody))
        {
            try
            {
                parsedStatus = KubeJsonSerializer.Deserialize<V1Status>(responseBody);
                if (parsedStatus is not null)
                {
                    parsedStatus.ApiVersion ??= "v1";
                    parsedStatus.Kind ??= "Status";
                    parsedStatus.Code ??= (int)statusCode;
                    parsedStatus.Status ??= "Failure";
                    reason = parsedStatus.Reason ??= reason;
                    message = parsedStatus.Message ??= message;
                }
            }
            catch (JsonException)
            {
            }
        }

        return new KubeApiException(statusCode, reason, message, parsedStatus);
    }

    public static KubeApiException ParseStatusElement(JsonElement statusElement)
    {
        var code = 500;
        if (statusElement.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.Number && codeEl.TryGetInt32(out var parsedCode))
        {
            code = parsedCode;
        }

        var statusCode = Enum.IsDefined(typeof(HttpStatusCode), code) ? (HttpStatusCode)code : HttpStatusCode.InternalServerError;
        return ParseErrorResponse(statusCode, statusElement.GetRawText());
    }

    public static string MapDefaultReason(HttpStatusCode statusCode) => statusCode switch
    {
        HttpStatusCode.BadRequest => "BadRequest",
        HttpStatusCode.Unauthorized => "Unauthorized",
        HttpStatusCode.Forbidden => "Forbidden",
        HttpStatusCode.NotFound => "NotFound",
        HttpStatusCode.Conflict => "Conflict",
        HttpStatusCode.Gone => "Gone",
        HttpStatusCode.UnprocessableEntity => "Invalid",
        HttpStatusCode.TooManyRequests => "TooManyRequests",
        _ => statusCode.ToString()
    };

    internal static void EnsureTypeMeta(IKubernetesObject<V1ObjectMeta> obj, GroupVersionKind gvk)
    {
        if (string.IsNullOrWhiteSpace(obj.ApiVersion)) obj.ApiVersion = gvk.ApiVersion;
        if (string.IsNullOrWhiteSpace(obj.Kind)) obj.Kind = gvk.Kind;
    }

    internal static NamespacedName SubResourceKey(NamespacedName parent, NamespacedName body, bool update) =>
        new(update && body.Namespace.Length == 0 ? parent.Namespace : body.Namespace,
            body.Name.Length == 0 ? parent.Name : body.Name);

    internal static void DefaultSubResourceMetadata(NamespacedName parent, IKubernetesObject<V1ObjectMeta> body, bool update)
    {
        var key = SubResourceKey(parent, NamespacedName.FromObject(body), update);
        var metadata = body.Metadata ??= new V1ObjectMeta();
        if (key.Name.Length != 0) metadata.Name = key.Name;
        if (key.Namespace.Length != 0) metadata.NamespaceProperty = key.Namespace;
    }

    internal static readonly GroupVersionKind ScaleGvk = new("autoscaling", "v1", "Scale");

    internal static GroupVersionKind ResolveSubResourceGvk(string subResource, IKubernetesObject<V1ObjectMeta> parent,
        GroupVersionKind parentGvk, Type bodyType, IKubernetesObject<V1ObjectMeta>? body, Scheme scheme)
    {
        if (subResource == "status")
        {
            if (body is not null && !ReferenceEquals(body, parent) &&
                (!string.IsNullOrWhiteSpace(body.ApiVersion) || !string.IsNullOrWhiteSpace(body.Kind)) &&
                TryInferGvk(bodyType, body, out var statusGvk, scheme, parentGvk))
                return statusGvk;
            return parentGvk;
        }

        // A separate body can identify a different resource even when both objects share a CLR type.
        if (body is not null)
        {
            if (ReferenceEquals(body, parent)) return subResource == "scale" ? ScaleGvk : parentGvk;
            if (TryInferGvk(bodyType, body, out var bodyGvk, scheme)) return bodyGvk;
        }
        else if (bodyType != typeof(UnstructuredObject) && bodyType != parent.GetType() &&
                 TryInferGvk(bodyType, null, out var typeGvk, scheme))
        {
            return typeGvk;
        }

        return subResource == "scale" ? ScaleGvk : default;
    }

    internal static GroupVersionKind EnsureSubResourceTypeMeta(string subResource, IKubernetesObject<V1ObjectMeta> parent,
        GroupVersionKind parentGvk, IKubernetesObject<V1ObjectMeta> body, Scheme scheme)
    {
        ArgumentNullException.ThrowIfNull(body);
        // Single-object writes deserialize back into the parent, including on /scale.
        var gvk = ReferenceEquals(body, parent) ? parentGvk :
            ResolveSubResourceGvk(subResource, parent, parentGvk, body.GetType(), body, scheme);
        if (!gvk.IsEmpty) EnsureTypeMeta(body, gvk);
        return gvk;
    }

    internal static bool TryInferGvk(Type clrType, IKubernetesObject<V1ObjectMeta>? obj,
        out GroupVersionKind gvk, Scheme? scheme = null, GroupVersionKind fallback = default)
    {
        var apiVersion = obj?.ApiVersion;
        var kind = obj?.Kind;
        if (fallback.IsEmpty && (string.IsNullOrWhiteSpace(apiVersion) || string.IsNullOrWhiteSpace(kind)))
        {
            if (scheme is null || clrType == typeof(UnstructuredObject) || !scheme.TryGetGvk(clrType, out fallback))
                fallback = GetGvkFromAttributes(clrType);
        }

        var groupVersion = fallback.GroupVersion;
        if (!string.IsNullOrWhiteSpace(apiVersion))
        {
            try
            {
                groupVersion = GroupVersion.Parse(apiVersion);
            }
            catch (FormatException ex)
            {
                throw new ArgumentException(ex.Message, nameof(obj), ex);
            }

            if (string.IsNullOrWhiteSpace(groupVersion.Version))
                throw new ArgumentException($"Invalid apiVersion '{apiVersion}': version is required.", nameof(obj));
        }

        gvk = groupVersion.WithKind(string.IsNullOrWhiteSpace(kind) ? fallback.Kind : kind.Trim());
        return !string.IsNullOrWhiteSpace(gvk.Version) && !string.IsNullOrWhiteSpace(gvk.Kind);
    }

    private static GroupVersionKind GetGvkFromAttributes(Type clrType)
    {
        var resAttr = clrType.GetCustomAttribute<KubebuilderResourceAttribute>();
        var entityAttr = clrType.GetCustomAttribute<KubernetesEntityAttribute>();
        if (resAttr is null && entityAttr is null)
            return default;

        return new GroupVersionKind(
            FirstNonBlank(resAttr?.Group, entityAttr?.Group),
            FirstNonBlank(resAttr?.Version, entityAttr?.ApiVersion),
            FirstNonBlank(resAttr?.Kind, entityAttr?.Kind, clrType.Name));
    }

    private static string FirstNonBlank(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate;
            }
        }

        return string.Empty;
    }
}
