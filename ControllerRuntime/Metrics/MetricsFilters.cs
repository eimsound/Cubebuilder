using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using ControllerRuntime.Client;
using k8s.Models;
using KubeMachinery.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace ControllerRuntime.Metrics;

public static class MetricsFilters
{
    public static Func<HttpContext, Func<Task>, Task> WithAuthenticationAndAuthorization(
        IKubeClient client, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 4096 });
        return async (context, next) =>
        {
            var request = context.Request;
            if (!AuthenticationHeaderValue.TryParse(request.Headers.Authorization, out var header) ||
                !header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(header.Parameter) || header.Parameter.Any(char.IsWhiteSpace) || header.Parameter.Contains(','))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(header.Parameter)));
                if (!cache.TryGetValue(digest, out V1TokenReviewStatus? identity))
                {
                    var review = new V1TokenReview { Spec = new() { Token = header.Parameter } };
                    await client.CreateAsync(review, cancellationToken: timeout.Token).ConfigureAwait(false);
                    identity = review.Status;
                    cache.Set(digest, identity, Entry(TimeSpan.FromMinutes(1)));
                }

                if (identity?.Authenticated != true || identity.User is not { Username.Length: > 0 } user)
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }

                var access = new V1SubjectAccessReview
                {
                    Spec = new()
                    {
                        User = user.Username, Uid = user.Uid, Groups = user.Groups, Extra = user.Extra,
                        NonResourceAttributes = new() { Path = request.Path, Verb = request.Method.ToLowerInvariant() }
                    }
                };
                var key = KubeJsonSerializer.Serialize(access);
                if (!cache.TryGetValue(key, out bool allowed))
                {
                    await client.CreateAsync(access, cancellationToken: timeout.Token).ConfigureAwait(false);
                    allowed = access.Status is { Allowed: true, Denied: not true };
                    cache.Set(key, allowed, Entry(allowed ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(30)));
                }

                if (!allowed)
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
            }
            catch (Exception ex) when (!context.RequestAborted.IsCancellationRequested)
            {
                logger?.LogError(ex, "Kubernetes metrics access review failed.");
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                return;
            }

            await next().ConfigureAwait(false);
        };

        static MemoryCacheEntryOptions Entry(TimeSpan ttl) => new() { Size = 1, AbsoluteExpirationRelativeToNow = ttl };
    }
}
