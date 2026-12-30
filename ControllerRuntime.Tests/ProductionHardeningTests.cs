using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using ControllerRuntime.Cache;
using ControllerRuntime.Client;
using ControllerRuntime.Controller;
using ControllerRuntime.Healthz;
using ControllerRuntime.LeaderElection;
using ControllerRuntime.Manager;
using ControllerRuntime.Metrics;
using ControllerRuntime.Reconcile;
using ControllerRuntime.Recorder;
using ControllerRuntime.Webhook;
using ControllerRuntime.WorkQueue;
using k8s;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed partial class ProductionHardeningTests
{
    private sealed record RecordedHttpCall(HttpMethod Method, Uri Uri, string? ContentType, string? Body);

    private sealed class MockApiServerHandler(
        Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        private int _callCount;
        public ConcurrentQueue<RecordedHttpCall> Calls { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var seq = Interlocked.Increment(ref _callCount);
            string? body = null;
            string? contentType = null;
            if (request.Content is not null)
            {
                contentType = request.Content.Headers.ContentType?.MediaType;
                body = await WireFixture.ReadJsonAsync(request.Content, cancellationToken);
            }

            Calls.Enqueue(new RecordedHttpCall(request.Method, request.RequestUri!, contentType, body));
            return await responder(request, seq, cancellationToken);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    [Fact]
    public async Task InformerCache_PaginatesListWithContinueTokens_PreservesInitialSnapshotResourceVersion_AndStreamsJson()
    {
        var listPagesServed = 0;
        var watchRvSeen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var handler = new MockApiServerHandler(async (req, _, ct) =>
        {
            var query = req.RequestUri!.Query;
            if (query.Contains("watch=true", StringComparison.Ordinal))
            {
                watchRvSeen.TrySetResult(query);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return Json("");
            }

            var page = Interlocked.Increment(ref listPagesServed);
            return page switch
            {
                1 => Json("""
                    {
                      "apiVersion": "v1",
                      "kind": "ConfigMapList",
                      "metadata": { "resourceVersion": "501", "continue": "tok-page-2" },
                      "items": [
                        { "apiVersion": "v1", "kind": "ConfigMap", "metadata": { "name": "cm-1", "namespace": "default", "resourceVersion": "500" } },
                        { "apiVersion": "v1", "kind": "ConfigMap", "metadata": { "name": "cm-2", "namespace": "default", "resourceVersion": "501" } }
                      ]
                    }
                    """),
                2 => Json("""
                    {
                      "apiVersion": "v1",
                      "kind": "ConfigMapList",
                      "metadata": { "resourceVersion": "502", "continue": "tok-page-3" },
                      "items": [
                        { "apiVersion": "v1", "kind": "ConfigMap", "metadata": { "name": "cm-3", "namespace": "default", "resourceVersion": "502" } }
                      ]
                    }
                    """),
                3 => Json("""
                    {
                      "apiVersion": "v1",
                      "kind": "ConfigMapList",
                      "metadata": { "resourceVersion": "505" },
                      "items": [
                        { "apiVersion": "v1", "kind": "ConfigMap", "metadata": { "name": "cm-4", "namespace": "default", "resourceVersion": "505" } }
                      ]
                    }
                    """),
                _ => throw new InvalidOperationException($"Unexpected list page {page}")
            };
        });

        using var http = new HttpClient(handler);
        using var cache = new InformerCache(
            http,
            new Uri("https://kube.mock"),
            TestSchemeFactory.Create(),
            new CacheOptions
            {
                ListPageSize = 2,
                SyncPeriod = TimeSpan.Zero
            });

        _ = await cache.GetInformerAsync<V1ConfigMap>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var cacheTask = cache.StartAsync(cts.Token);

        Assert.True(await cache.WaitForCacheSyncAsync(cts.Token));
        var watchQuery = await watchRvSeen.Task.WaitAsync(cts.Token);

        var cached = await cache.ListAsync<V1ConfigMap>(cancellationToken: cts.Token);
        Assert.Equal(4, cached.Count);
        Assert.Equal(["cm-1", "cm-2", "cm-3", "cm-4"], cached.Select(c => c.Metadata.Name).OrderBy(n => n).ToArray());

        // Watch MUST start from page 1's consistent snapshot resourceVersion (501), NOT page 3's (505),
        // matching k8s.io/client-go/tools/pager so mutations between 501 and 505 on earlier pages are not missed!
        Assert.Contains("resourceVersion=501", watchQuery);

        var listCalls = handler.Calls.Where(c => !c.Uri.Query.Contains("watch=true", StringComparison.Ordinal)).ToArray();
        Assert.Equal(3, listCalls.Length);
        Assert.Contains("limit=2", listCalls[0].Uri.Query);
        Assert.DoesNotContain("continue=", listCalls[0].Uri.Query);
        Assert.Contains("limit=2", listCalls[1].Uri.Query);
        Assert.Contains("continue=tok-page-2", listCalls[1].Uri.Query);
        Assert.Contains("limit=2", listCalls[2].Uri.Query);
        Assert.Contains("continue=tok-page-3", listCalls[2].Uri.Query);

        await cts.CancelAsync();
        await cacheTask;
    }

    [Fact]
    public async Task InformerCache_MidPagination410Gone_FallsBackToUnpaginatedRelist()
    {
        var listCallsCount = 0;
        var watchRvSeen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var handler = new MockApiServerHandler(async (req, _, ct) =>
        {
            var query = req.RequestUri!.Query;
            if (query.Contains("watch=true", StringComparison.Ordinal))
            {
                watchRvSeen.TrySetResult(query);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return Json("");
            }

            var call = Interlocked.Increment(ref listCallsCount);
            if (call == 1)
            {
                // Page 1 succeeds with a continue token
                return Json("""
                    {
                      "apiVersion": "v1",
                      "kind": "ConfigMapList",
                      "metadata": { "resourceVersion": "700", "continue": "expired-token" },
                      "items": [
                        { "apiVersion": "v1", "kind": "ConfigMap", "metadata": { "name": "stale-cm", "namespace": "default", "resourceVersion": "700" } }
                      ]
                    }
                    """);
            }

            if (call == 2)
            {
                // Page 2 returns 410 Gone (expired continue token)
                Assert.Contains("continue=expired-token", query);
                return Json("""
                    {
                      "apiVersion": "v1",
                      "kind": "Status",
                      "status": "Failure",
                      "reason": "Expired",
                      "code": 410,
                      "message": "the provided continue parameter is too old"
                    }
                    """, HttpStatusCode.Gone);
            }

            // Call 3 must be an unpaginated relist (no limit, no continue)
            Assert.DoesNotContain("limit=", query);
            Assert.DoesNotContain("continue=", query);
            return Json("""
                {
                  "apiVersion": "v1",
                  "kind": "ConfigMapList",
                  "metadata": { "resourceVersion": "800" },
                  "items": [
                    { "apiVersion": "v1", "kind": "ConfigMap", "metadata": { "name": "fresh-1", "namespace": "default", "resourceVersion": "799" } },
                    { "apiVersion": "v1", "kind": "ConfigMap", "metadata": { "name": "fresh-2", "namespace": "default", "resourceVersion": "800" } }
                  ]
                }
                """);
        });

        using var http = new HttpClient(handler);
        using var cache = new InformerCache(
            http,
            new Uri("https://kube.mock"),
            TestSchemeFactory.Create(),
            new CacheOptions { ListPageSize = 1, SyncPeriod = TimeSpan.Zero });

        _ = await cache.GetInformerAsync<V1ConfigMap>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var cacheTask = cache.StartAsync(cts.Token);

        Assert.True(await cache.WaitForCacheSyncAsync(cts.Token));
        var watchQuery = await watchRvSeen.Task.WaitAsync(cts.Token);
        Assert.Contains("resourceVersion=800", watchQuery);

        // Partial page 1 item ("stale-cm") MUST NOT remain in cache; only the consistent unpaginated fallback items exist!
        var items = await cache.ListAsync<V1ConfigMap>(cancellationToken: cts.Token);
        Assert.Equal(["fresh-1", "fresh-2"], items.Select(i => i.Metadata.Name).OrderBy(n => n).ToArray());

        await cts.CancelAsync();
        await cacheTask;
    }

    [Fact]
    public async Task CacheOptions_DefaultTransformStripManagedFields_ByObjectSelectorsNamespacesAndUnsafeDisableDeepCopy()
    {
        using var handler = new MockApiServerHandler(async (req, _, ct) =>
        {
            if (req.RequestUri!.Query.Contains("watch=true", StringComparison.Ordinal))
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return Json("");
            }

            if (req.RequestUri.AbsolutePath == "/api/v1/namespaces/secret-ns/secrets")
            {
                return Json("""
                    {
                      "apiVersion": "v1",
                      "kind": "SecretList",
                      "metadata": { "resourceVersion": "10" },
                      "items": [
                        {
                          "apiVersion": "v1",
                          "kind": "Secret",
                          "metadata": {
                            "name": "s1",
                            "namespace": "secret-ns",
                            "resourceVersion": "10",
                            "managedFields": [{ "manager": "kubectl", "operation": "Update" }]
                          },
                          "stringData": { "token": "sensitive" }
                        }
                      ]
                    }
                    """);
            }

            if (req.RequestUri.AbsolutePath == "/api/v1/namespaces/secret-fallback-ns/secrets")
            {
                return Json("""
                    {
                      "apiVersion": "v1",
                      "kind": "SecretList",
                      "metadata": { "resourceVersion": "11" },
                      "items": []
                    }
                    """);
            }

            if (req.RequestUri.AbsolutePath == "/api/v1/namespaces/default-ns/configmaps")
            {
                return Json("""
                    {
                      "apiVersion": "v1",
                      "kind": "ConfigMapList",
                      "metadata": { "resourceVersion": "20" },
                      "items": [
                        {
                          "apiVersion": "v1",
                          "kind": "ConfigMap",
                          "metadata": {
                            "name": "cm1",
                            "namespace": "default-ns",
                            "resourceVersion": "20",
                            "managedFields": [{ "manager": "helm", "operation": "Apply" }]
                          },
                          "data": { "k": "v" }
                        }
                      ]
                    }
                    """);
            }

            if (req.RequestUri.AbsolutePath == "/apis/apps.example.io/v1/namespaces/default-ns/widgets")
            {
                return Json("""
                    {
                      "apiVersion": "apps.example.io/v1",
                      "kind": "WidgetList",
                      "metadata": { "resourceVersion": "30" },
                      "items": [
                        {
                          "apiVersion": "apps.example.io/v1",
                          "kind": "Widget",
                          "metadata": {
                            "name": "w1",
                            "namespace": "default-ns",
                            "resourceVersion": "30",
                            "managedFields": [{ "manager": "ssa", "operation": "Apply" }]
                          },
                          "spec": { "image": "app:1" }
                        }
                      ]
                    }
                    """);
            }

            throw new InvalidOperationException($"Unexpected path: {req.RequestUri}");
        });

        using var http = new HttpClient(handler);
        using var cache = new InformerCache(
            http,
            new Uri("https://kube.mock"),
            TestSchemeFactory.Create(),
            new CacheOptions
            {
                ListPageSize = 0,
                SyncPeriod = TimeSpan.Zero,
                DefaultNamespaces = new Dictionary<string, CacheNamespaceConfig>
                {
                    ["default-ns"] = new()
                },
                DefaultLabelSelector = "global=true",
                DefaultTransform = CacheTransforms.StripManagedFields,
                ByObject = new Dictionary<Type, CacheObjectOptions>
                {
                    [typeof(V1Secret)] = new()
                    {
                        Namespaces = new Dictionary<string, CacheNamespaceConfig>
                        {
                            ["secret-ns"] = new() { LabelSelector = "ns-role=auth" },
                            ["secret-fallback-ns"] = new()
                        },
                        LabelSelector = "type=opaque",
                        FieldSelector = "metadata.name=s1",
                        UnsafeDisableDeepCopy = true,
                        Transform = obj =>
                        {
                            CacheTransforms.StripManagedFields(obj);
                            if (obj is V1Secret sec)
                            {
                                sec.StringData = null;
                            }

                            return obj;
                        }
                    }
                }
            });

        _ = await cache.GetInformerAsync<V1ConfigMap>();
        _ = await cache.GetInformerAsync<V1Secret>();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runTask = cache.StartAsync(cts.Token);
        Assert.True(await cache.WaitForCacheSyncAsync(cts.Token));

        // 1. DefaultTransform stripped ManagedFields on ConfigMap, and UnsafeDisableDeepCopy is false (returns clones)
        var cmRead1 = await cache.GetAsync<V1ConfigMap>(new NamespacedName("default-ns", "cm1"), cts.Token);
        var cmRead2 = await cache.GetAsync<V1ConfigMap>(new NamespacedName("default-ns", "cm1"), cts.Token);
        Assert.Null(cmRead1.Metadata.ManagedFields);
        Assert.NotSame(cmRead1, cmRead2);

        // 2. UnstructuredObject StripManagedFields removes metadata.managedFields from JSON DOM
        var uWidget = new UnstructuredObject { GroupVersionKind = new GroupVersionKind("apps.example.io", "v1", "Widget") };
        await cache.GetAsync(new NamespacedName("default-ns", "w1"), uWidget, cts.Token);
        Assert.Null(uWidget.GetNestedNode("metadata", "managedFields"));
        Assert.Null(uWidget.Metadata.ManagedFields);

        // 3. ByObject custom transform + UnsafeDisableDeepCopy = true returns identical reference without deep copy
        var secRead1 = await cache.GetAsync<V1Secret>(new NamespacedName("secret-ns", "s1"), cts.Token);
        var secRead2 = await cache.GetAsync<V1Secret>(new NamespacedName("secret-ns", "s1"), cts.Token);
        var secList = await cache.ListAsync<V1Secret>(cancellationToken: cts.Token);
        Assert.Null(secRead1.Metadata.ManagedFields);
        Assert.Null(secRead1.StringData);
        Assert.Same(secRead1, secRead2);
        Assert.Same(secRead1, Assert.Single(secList));

        var outside = new NamespacedName("outside", "missing");
        var listOutside = new ListOptions { Namespace = outside.Namespace };
        var unknown = await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetAsync<V1ConfigMap>(outside, cts.Token));
        Assert.Contains("unknown namespace", unknown.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.ListAsync<V1ConfigMap>(listOutside, cts.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetAsync(outside, uWidget, cts.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.ListAsync(uWidget.GroupVersionKind, listOutside, cts.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            cache.GetAsync<V1Secret>(new NamespacedName("default-ns", "s1"), cts.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            cache.ListAsync<V1Secret>(new ListOptions { Namespace = "default-ns" }, cts.Token));

        // 4. Verify upstream ByObject namespace & selector defaulting precedence for V1Secret
        var listReqs = handler.Calls.Where(c => !c.Uri.Query.Contains("watch=true", StringComparison.Ordinal)).ToArray();
        var secretReq = Assert.Single(listReqs, r => r.Uri.AbsolutePath == "/api/v1/namespaces/secret-ns/secrets");
        Assert.Contains("labelSelector=ns-role%3Dauth", secretReq.Uri.Query);
        Assert.DoesNotContain("type%3Dopaque", secretReq.Uri.Query);
        Assert.Contains("fieldSelector=metadata.name%3Ds1", secretReq.Uri.Query);
        Assert.DoesNotContain("limit=", secretReq.Uri.Query); // ListPageSize = 0 disabled pagination

        var secretFallbackReq = Assert.Single(listReqs, r => r.Uri.AbsolutePath == "/api/v1/namespaces/secret-fallback-ns/secrets");
        Assert.Contains("labelSelector=type%3Dopaque", secretFallbackReq.Uri.Query);
        Assert.DoesNotContain("global%3Dtrue", secretFallbackReq.Uri.Query);
        Assert.Contains("fieldSelector=metadata.name%3Ds1", secretFallbackReq.Uri.Query);

        await cts.CancelAsync();
        await runTask;
    }

    [Fact]
    public async Task KubeHttpTransport_DefaultAllowsMoreThanOneBurstWithoutClockAdvancing()
    {
        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(Json("""{"items":[]}""")));
        using var http = new HttpClient(handler);
        using var transport = new KubeHttpTransport(http, new Uri("https://kube.mock"),
            new KubeTransportOptions { TimeProvider = new ManualTimeProvider(DateTimeOffset.UnixEpoch) });
        using var client = new KubernetesApiClient(transport);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        Assert.Equal(-1, transport.Qps);
        for (var i = 0; i <= transport.Burst; i++)
            await client.ListAsync<V1ConfigMap>(cancellationToken: timeout.Token);
        Assert.Equal(transport.Burst + 1, handler.Calls.Count);
    }

    [Fact]
    public async Task KubeHttpTransport_SubMillisecondTokenWaitYieldsUntilNextMillisecond()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(Json("""{"metadata":{"name":"cm"}}""")));
        using var http = new HttpClient(handler);
        using var transport = new KubeHttpTransport(http, new Uri("https://kube.mock"),
            new KubeTransportOptions { Qps = 2000, Burst = 1, TimeProvider = clock });
        using var client = new KubernetesApiClient(transport);
        var key = new NamespacedName("default", "cm");
        await client.GetAsync<V1ConfigMap>(key);

        // Bound a synchronous spin if Task.Delay ever rounds the half-millisecond wait to zero.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var second = client.GetAsync<V1ConfigMap>(key, timeout.Token);
        Assert.False(second.IsCompleted);
        await clock.WaitForActiveTimersAsync();
        Assert.Single(handler.Calls);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await second.WaitAsync(timeout.Token);
        Assert.Equal(2, handler.Calls.Count);
    }

    [Fact]
    public async Task KubeHttpTransport_TokenBucketQpsBurstThrottlesRequests_AndRespectsCancellation()
    {
        var fakeTime = new ManualTimeProvider(new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero));
        using var handler = new MockApiServerHandler((_, _, _) =>
            Task.FromResult(Json("""{"apiVersion":"v1","kind":"ConfigMap","metadata":{"name":"cm","namespace":"default"}}""")));
        using var http = new HttpClient(handler);
        using var transport = new KubeHttpTransport(http, new Uri("https://kube.mock"), new KubeTransportOptions
        {
            Qps = 2.0, // 1 token every 500ms
            Burst = 2,
            TimeProvider = fakeTime
        });
        using var client = new KubernetesApiClient(transport);

        // First 2 requests consume Burst = 2 immediately without waiting
        await client.GetAsync<V1ConfigMap>(new NamespacedName("default", "cm"));
        await client.GetAsync<V1ConfigMap>(new NamespacedName("default", "cm"));
        Assert.Equal(2, handler.Calls.Count);

        // 3rd request must wait 500ms for token refill
        var thirdTask = client.GetAsync<V1ConfigMap>(new NamespacedName("default", "cm"));
        await fakeTime.WaitForActiveTimersAsync(1);
        Assert.False(thirdTask.IsCompleted);
        Assert.Equal(2, handler.Calls.Count);

        // 4th request starts and gets cancelled before its 1000ms slot arrives -> does not consume a token!
        using var cancelFourth = new CancellationTokenSource();
        var fourthTask = client.GetAsync<V1ConfigMap>(new NamespacedName("default", "cm"), cancelFourth.Token);
        await cancelFourth.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fourthTask);

        // Advance 500ms -> 3rd request fires and completes!
        fakeTime.Advance(TimeSpan.FromMilliseconds(500));
        await thirdTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(3, handler.Calls.Count);

        // Because 4th request did not consume a token when cancelled, a new request only needs 500ms (not 1000ms)
        var fifthTask = client.GetAsync<V1ConfigMap>(new NamespacedName("default", "cm"));
        await fakeTime.WaitForActiveTimersAsync(1);
        fakeTime.Advance(TimeSpan.FromMilliseconds(500));
        await fifthTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(4, handler.Calls.Count);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task KubernetesRestHelper_DoesNotReplay429WithoutRetryInstructions(string method)
    {
        using var handler = new MockApiServerHandler((_, attempt, _) => Task.FromResult(
            attempt == 1 ? Json("{}", HttpStatusCode.TooManyRequests) : Json("{}")));
        using var http = new HttpClient(handler);
        using var client = new KubernetesApiClient(http, new Uri("https://kube.mock"));
        var cm = new V1ConfigMap { Metadata = new() { Name = "demo", NamespaceProperty = "default" } };
        var error = await Assert.ThrowsAsync<KubeApiException>(() => method == "POST"
            ? client.CreateAsync(cm)
            : client.GetAsync<V1ConfigMap>(NamespacedName.FromObject(cm)));

        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.Equal(method, Assert.Single(handler.Calls).Method.Method);
    }

    [Fact]
    public async Task KubernetesRestHelper_Retries429WithStatusDelayOnly()
    {
        using var handler = new MockApiServerHandler((_, attempt, _) => Task.FromResult(attempt == 1
            ? Json("""{"kind":"Status","code":429,"details":{"retryAfterSeconds":0}}""", HttpStatusCode.TooManyRequests)
            : Json("""{"metadata":{"name":"demo"}}""")));
        using var http = new HttpClient(handler);
        using var client = new KubernetesApiClient(http, new Uri("https://kube.mock"));
        var cm = await client.GetAsync<V1ConfigMap>(new NamespacedName("default", "demo"));
        Assert.Equal("demo", cm.Metadata.Name);
        Assert.Equal(2, handler.Calls.Count);
    }

    [Fact]
    public async Task KubernetesRestHelper_Retries429And503WithRetryAfterHeadersAndStatusDetails_WithFreshRequestMessages()
    {
        var fakeTime = new ManualTimeProvider(new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero));
        var seenRequestInstances = new ConcurrentBag<HttpRequestMessage>();

        using var handler = new MockApiServerHandler((req, seq, _) =>
        {
            // HttpClient forbids resending the same HttpRequestMessage; assert every attempt is a distinct instance
            Assert.DoesNotContain(req, seenRequestInstances);
            seenRequestInstances.Add(req);

            switch (seq)
            {
                case 1:
                {
                    // Attempt 1: 429 with delta-seconds Retry-After header
                    var resp = Json("""{"kind":"Status","status":"Failure","reason":"TooManyRequests","code":429}""", HttpStatusCode.TooManyRequests);
                    resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
                    return Task.FromResult(resp);
                }
                case 2:
                {
                    // Attempt 2: 429 with HTTP-date Retry-After header (+5s from current fakeTime)
                    var resp = Json("""{"kind":"Status","status":"Failure","reason":"TooManyRequests","code":429}""", HttpStatusCode.TooManyRequests);
                    resp.Headers.RetryAfter = new RetryConditionHeaderValue(fakeTime.GetUtcNow().AddSeconds(5));
                    return Task.FromResult(resp);
                }
                case 3:
                {
                    // Attempt 3: 503 ServiceUnavailable with V1Status.Details.RetryAfterSeconds = 2
                    return Task.FromResult(Json("""
                        {"kind":"Status","status":"Failure","reason":"ServiceUnavailable","code":503,"details":{"retryAfterSeconds":2}}
                        """, HttpStatusCode.ServiceUnavailable));
                }
                default:
                    // Attempt 4 (within MaxThrottleRetries = 3): 200 OK
                    return Task.FromResult(Json("""
                        {"apiVersion":"v1","kind":"ConfigMap","metadata":{"name":"retried","namespace":"default","resourceVersion":"9"}}
                        """));
            }
        });

        using var http = new HttpClient(handler);
        using var transport = new KubeHttpTransport(http, new Uri("https://kube.mock"), new KubeTransportOptions
        {
            Qps = 0, // disable client QPS limiter to isolate 429 Retry-After behavior
            MaxThrottleRetries = 3,
            TimeProvider = fakeTime
        });
        using var client = new KubernetesApiClient(transport);

        var cm = new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "retried", NamespaceProperty = "default" } };
        var createTask = client.CreateAsync(cm);

        // Drive each Retry-After wait step deterministically: 3s -> 5s -> 2s
        await WaitForCallCountAsync(handler, 1);
        await fakeTime.WaitForActiveTimersAsync(1);
        fakeTime.Advance(TimeSpan.FromSeconds(3));
        await WaitForCallCountAsync(handler, 2);
        await fakeTime.WaitForActiveTimersAsync(1);
        fakeTime.Advance(TimeSpan.FromSeconds(5));
        await WaitForCallCountAsync(handler, 3);
        await fakeTime.WaitForActiveTimersAsync(1);
        fakeTime.Advance(TimeSpan.FromSeconds(2));

        await createTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("9", cm.Metadata.ResourceVersion);
        Assert.Equal(4, handler.Calls.Count);
        Assert.All(handler.Calls, c => Assert.Contains("\"retried\"", c.Body));

        // Exhausting MaxThrottleRetries throws KubeApiException (429)
        using var always429Handler = new MockApiServerHandler((_, _, _) =>
        {
            var resp = Json("""{"kind":"Status","status":"Failure","reason":"TooManyRequests","code":429}""", HttpStatusCode.TooManyRequests);
            resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
            return Task.FromResult(resp);
        });
        using var http2 = new HttpClient(always429Handler);
        using var transport2 = new KubeHttpTransport(http2, new Uri("https://kube.mock"), new KubeTransportOptions
        {
            Qps = 0,
            MaxThrottleRetries = 2,
            TimeProvider = fakeTime
        });
        using var client2 = new KubernetesApiClient(transport2);
        var ex = await Assert.ThrowsAsync<KubeApiException>(() => client2.GetAsync<V1ConfigMap>(new NamespacedName("default", "x")));
        Assert.Equal(HttpStatusCode.TooManyRequests, ex.StatusCode);
        Assert.Equal(3, always429Handler.Calls.Count); // 1 initial + 2 retries
    }

    [Theory]
    [InlineData("", "v2")]
    [InlineData("other.example.io", "v1")]
    [InlineData("other.example.io", "v2")]
    public async Task DynamicRestMapper_PrimaryResourceUsesDiscoveryGroupVersion(string group, string version)
    {
        using var handler = new MockApiServerHandler((request, _, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath == "/api/v1"
                ? Json($$"""
                    {"kind":"APIResourceList","groupVersion":"v1","resources":[
                      {"name":"configmaps","kind":"ConfigMap","namespaced":true,"group":"{{group}}","version":"{{version}}"}]}
                    """)
                : Json("{}", HttpStatusCode.NotFound)));
        using var http = new HttpClient(handler);
        using var transport = new KubeHttpTransport(http, new Uri("https://kube.mock"));
        var mapper = new DynamicRestMapper(transport);
        var core = new GroupVersion("", "v1");
        var other = new GroupVersion(group, version);
        var expected = new RestMapping(core.WithKind("ConfigMap"), core.WithResource("configmaps"), ResourceScope.Namespaced);

        Assert.Equal(expected, await mapper.TryMapAsync(expected.Gvk));
        Assert.Equal(expected, await mapper.TryMapAsync(expected.Gvr));
        Assert.Null(await mapper.TryMapAsync(other.WithKind("ConfigMap")));
        Assert.Null(await mapper.TryMapAsync(other.WithResource("configmaps")));
        Assert.Contains(handler.Calls, call => call.Uri.AbsolutePath == (group == "" ? "/api/v2" : "/apis"));
    }

    [Theory]
    [InlineData(true, "")]
    [InlineData(true, "outside")]
    [InlineData(false, "")]
    [InlineData(false, "outside")]
    public async Task Discovery_UnknownKindCannotBypassByObjectViaGuessedPlural(bool cached, string ns)
    {
        using var handler = new MockApiServerHandler((request, _, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath == "/api/v1"
                ? Json("""
                    {"kind":"APIResourceList","groupVersion":"v1","resources":[
                      {"name":"configmaps","kind":"ConfigMap","namespaced":true}]}
                    """)
                : Json("""{"metadata":{"resourceVersion":"1"},"items":[{"metadata":{"namespace":"outside","name":"cm"}}]}""")));
        using var http = new HttpClient(handler);
        using var transport = new KubeHttpTransport(http, new Uri("https://kube.mock"));
        using var client = new KubernetesApiClient(transport);
        using var cache = new InformerCache(transport, client.Scheme, new CacheOptions
        {
            ByObject = new Dictionary<Type, CacheObjectOptions>
            {
                [typeof(V1ConfigMap)] = new()
                {
                    Namespaces = new Dictionary<string, CacheNamespaceConfig> { ["watched"] = new() },
                    LabelSelector = "app=test"
                }
            }
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = cache.StartAsync(timeout.Token);
        var gvk = new GroupVersionKind("", "v1", "Configmap");
        var target = new UnstructuredObject { GroupVersionKind = gvk };
        var key = new NamespacedName(ns, "cm");
        var options = ns == "" ? null : new ListOptions { Namespace = ns };
        try
        {
            IReader reader = cached ? cache : client;
            var listError = await Assert.ThrowsAsync<KeyNotFoundException>(() => reader.ListAsync(gvk, options, timeout.Token));
            var getError = await Assert.ThrowsAsync<KeyNotFoundException>(() => reader.GetAsync(key, target, timeout.Token));
            Assert.Equal($"No REST mapping found for '{gvk}'.", listError.Message);
            Assert.Equal(listError.Message, getError.Message);
            Assert.True(await cache.WaitForCacheSyncAsync(timeout.Token));
        }
        finally
        {
            await timeout.CancelAsync();
            await run;
        }

        Assert.Equal("/api/v1", Assert.Single(handler.Calls).Uri.AbsolutePath);
    }

    [Fact]
    public async Task DynamicRestMapper_DiscoversCustomPluralsAndClusterScope_RateLimitsMisses_AndRefreshesAfterInterval()
    {
        var fakeTime = new ManualTimeProvider(new DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero));
        var installSecondCrd = false;
        var apisCalls = 0;
        var groupResourceCalls = 0;

        using var handler = new MockApiServerHandler((req, _, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/apis")
            {
                Interlocked.Increment(ref apisCalls);
                var groupsJson = installSecondCrd
                    ? """
                      {
                        "kind": "APIGroupList",
                        "apiVersion": "v1",
                        "groups": [
                          {
                            "name": "infra.example.io",
                            "versions": [{ "groupVersion": "infra.example.io/v1", "version": "v1" }],
                            "preferredVersion": { "groupVersion": "infra.example.io/v1", "version": "v1" }
                          },
                          {
                            "name": "addons.example.io",
                            "versions": [{ "groupVersion": "addons.example.io/v1beta1", "version": "v1beta1" }],
                            "preferredVersion": { "groupVersion": "addons.example.io/v1beta1", "version": "v1beta1" }
                          }
                        ]
                      }
                      """
                    : """
                      {
                        "kind": "APIGroupList",
                        "apiVersion": "v1",
                        "groups": [
                          {
                            "name": "infra.example.io",
                            "versions": [{ "groupVersion": "infra.example.io/v1", "version": "v1" }],
                            "preferredVersion": { "groupVersion": "infra.example.io/v1", "version": "v1" }
                          }
                        ]
                      }
                      """;
                return Task.FromResult(Json(groupsJson));
            }

            if (path == "/apis/infra.example.io/v1")
            {
                Interlocked.Increment(ref groupResourceCalls);
                return Task.FromResult(Json("""
                    {
                      "kind": "APIResourceList",
                      "apiVersion": "v1",
                      "groupVersion": "infra.example.io/v1",
                      "resources": [
                        { "name": "clusterdatabases", "singularName": "clusterdatabase", "namespaced": false, "kind": "ClusterDatabase", "verbs": ["get","list","watch","create","patch"] },
                        { "name": "clusterdatabases/status", "singularName": "", "namespaced": false, "kind": "ClusterDatabase", "verbs": ["get","patch","update"] },
                        { "name": "rediscaches", "singularName": "rediscache", "namespaced": true, "kind": "Redis", "verbs": ["get","list","watch"] }
                      ]
                    }
                    """));
            }

            if (path == "/apis/addons.example.io/v1beta1")
            {
                Interlocked.Increment(ref groupResourceCalls);
                return Task.FromResult(Json("""
                    {
                      "kind": "APIResourceList",
                      "apiVersion": "v1",
                      "groupVersion": "addons.example.io/v1beta1",
                      "resources": [
                        { "name": "meshgateways", "singularName": "meshgateway", "namespaced": true, "kind": "Gateway", "verbs": ["get","list"] }
                      ]
                    }
                    """));
            }

            if (path == "/apis/infra.example.io/v1/clusterdatabases/prod-db")
            {
                return Task.FromResult(Json("""
                    {"apiVersion":"infra.example.io/v1","kind":"ClusterDatabase","metadata":{"name":"prod-db","resourceVersion":"1"}}
                    """));
            }

            if (path == "/apis/infra.example.io/v1/namespaces/team-a/rediscaches")
            {
                return Task.FromResult(Json("""
                    {"apiVersion":"infra.example.io/v1","kind":"RedisList","metadata":{"resourceVersion":"2"},"items":[{"apiVersion":"infra.example.io/v1","kind":"Redis","metadata":{"name":"r1","namespace":"team-a"}}]}
                    """));
            }

            return Task.FromResult(Json("""{"kind":"Status","code":404,"reason":"NotFound"}""", HttpStatusCode.NotFound));
        });

        using var http = new HttpClient(handler);
        using var transport = new KubeHttpTransport(http, new Uri("https://kube.mock"), new KubeTransportOptions
        {
            Qps = 0,
            TimeProvider = fakeTime
        });
        var mapper = new DynamicRestMapper(transport, minRefreshInterval: TimeSpan.FromSeconds(10), timeProvider: fakeTime);
        using var client = new KubernetesApiClient(transport, Scheme.CreateDefault(), mapper);

        // 1. Cluster-scoped CRD with custom plural ("clusterdatabases") -> NO /namespaces/ segment even if key has empty namespace
        var clusterDb = new UnstructuredObject
        {
            GroupVersionKind = new GroupVersionKind("infra.example.io", "v1", "ClusterDatabase")
        };
        await client.GetAsync(new NamespacedName("", "prod-db"), clusterDb);
        Assert.Equal("prod-db", clusterDb.Name);

        // 2. Namespaced CRD with custom irregular plural ("Redis" -> "rediscaches", NOT naive "rediss" or "redises")
        // Already cached from the single /apis/infra.example.io/v1 discovery call!
        var redisItems = await client.ListAsync(
            new GroupVersionKind("infra.example.io", "v1", "Redis"),
            new ListOptions { Namespace = "team-a" });
        Assert.Single(redisItems);
        Assert.Equal(1, apisCalls);
        Assert.Equal(1, groupResourceCalls);

        // Reverse GVR -> GVK lookup also hits cache without extra HTTP requests
        var reverse = await mapper.TryMapAsync(new GroupVersionResource("infra.example.io", "v1", "clusterdatabases"));
        Assert.NotNull(reverse);
        Assert.Equal("ClusterDatabase", reverse.Value.Gvk.Kind);
        Assert.Equal(ResourceScope.Cluster, reverse.Value.Scope);
        Assert.True(reverse.Value.HasStatusSubresource);

        // 3. Repeated unknown GVK lookups within minRefreshInterval MUST NOT spam /apis!
        var unknownGvk = new GroupVersionKind("addons.example.io", "v1beta1", "Gateway");
        for (var i = 0; i < 10; i++)
        {
            Assert.Null(await mapper.TryMapAsync(unknownGvk));
        }

        // Zero additional /apis calls occurred across all 10 misses within the 10s refresh window!
        Assert.Equal(1, apisCalls);

        // 4. Install new CRD and advance past refresh interval -> cache miss refreshes discovery and finds Gateway -> meshgateways!
        installSecondCrd = true;
        fakeTime.Advance(TimeSpan.FromSeconds(11));
        var newlyDiscovered = await mapper.TryMapAsync(unknownGvk);
        Assert.NotNull(newlyDiscovered);
        Assert.Equal("meshgateways", newlyDiscovered.Value.Gvr.Resource);
        Assert.True(newlyDiscovered.Value.IsNamespaced);
        Assert.Equal(2, apisCalls);
        Assert.Equal(2, groupResourceCalls);
    }

    [Fact]
    public async Task InformerCache_UsesDynamicRestMapperForUnregisteredClusterScopedCustomPlural_AndCoreApiV1Discovery()
    {
        using var handler = new MockApiServerHandler(async (req, _, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.RequestUri.Query.Contains("watch=true", StringComparison.Ordinal))
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return Json("");
            }

            return path switch
            {
                "/api/v1" => Json("""
                    {
                      "kind": "APIResourceList",
                      "apiVersion": "v1",
                      "groupVersion": "v1",
                      "resources": [
                        { "name": "componentstatuses", "namespaced": false, "kind": "ComponentStatus", "verbs": ["get","list"] }
                      ]
                    }
                    """),
                "/apis" => Json("""
                    {
                      "kind": "APIGroupList",
                      "apiVersion": "v1",
                      "groups": [
                        {
                          "name": "security.example.io",
                          "versions": [{ "groupVersion": "security.example.io/v1", "version": "v1" }]
                        }
                      ]
                    }
                    """),
                "/apis/security.example.io/v1" => Json("""
                    {
                      "kind": "APIResourceList",
                      "apiVersion": "v1",
                      "groupVersion": "security.example.io/v1",
                      "resources": [
                        { "name": "globalfirewallrules", "namespaced": false, "kind": "Firewall", "verbs": ["get","list","watch"] }
                      ]
                    }
                    """),
                "/apis/security.example.io/v1/globalfirewallrules" => Json("""
                    {
                      "apiVersion": "security.example.io/v1",
                      "kind": "FirewallList",
                      "metadata": { "resourceVersion": "77" },
                      "items": [
                        { "apiVersion": "security.example.io/v1", "kind": "Firewall", "metadata": { "name": "edge-fw", "resourceVersion": "77" } }
                      ]
                    }
                    """),
                _ => throw new InvalidOperationException($"Unexpected path: {path}")
            };
        });

        using var http = new HttpClient(handler);
        using var transport = new KubeHttpTransport(http, new Uri("https://kube.mock"));
        var mapper = new DynamicRestMapper(transport);

        // Core /api/v1 discovery
        var coreMapping = await mapper.TryMapAsync(new GroupVersionKind("", "v1", "ComponentStatus"));
        Assert.NotNull(coreMapping);
        Assert.Equal("componentstatuses", coreMapping.Value.Gvr.Resource);
        Assert.Equal(ResourceScope.Cluster, coreMapping.Value.Scope);

        // InformerCache with DefaultNamespaces configured STILL watches cluster-scoped CRD at cluster root via DynamicRestMapper
        using var cache = new InformerCache(transport, Scheme.CreateDefault(), new CacheOptions
        {
            DefaultNamespaces = new Dictionary<string, CacheNamespaceConfig> { ["tenant-a"] = new() },
            SyncPeriod = TimeSpan.Zero,
            RestMapper = mapper
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runTask = cache.StartAsync(cts.Token);

        var firewallGvk = new GroupVersionKind("security.example.io", "v1", "Firewall");
        var list = await cache.ListAsync(firewallGvk, cancellationToken: cts.Token);
        Assert.Single(list);
        Assert.Equal("edge-fw", list[0].Name);

        var fetched = new UnstructuredObject { GroupVersionKind = firewallGvk };
        await cache.GetAsync(new NamespacedName("", "edge-fw"), fetched, cts.Token);
        Assert.Equal("edge-fw", fetched.Name);

        Assert.DoesNotContain(handler.Calls, c => c.Uri.AbsolutePath.Contains("/namespaces/", StringComparison.Ordinal));

        await cts.CancelAsync();
        await runTask;
    }

    [Fact]
    public async Task KubeHttpTransport_RateLimiterDoesNotStallActiveWatchStreamLineReads()
    {
        var fakeTime = new ManualTimeProvider(new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero));
        var ndjsonBuilder = new StringBuilder();
        for (var i = 1; i <= 20; i++)
        {
            ndjsonBuilder.AppendLine(
                $$$$"""{"type":"ADDED","object":{"apiVersion":"v1","kind":"ConfigMap","metadata":{"name":"cm-{{{{i}}}}","namespace":"default","resourceVersion":"{{{{i}}}}"}}}""");
        }

        using var handler = new MockApiServerHandler((_, _, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ndjsonBuilder.ToString(), Encoding.UTF8, "application/json")
            }));

        using var http = new HttpClient(handler);
        // Burst = 1, Qps = 0.01 (100 seconds per HTTP request!) -> fakeTime is NEVER advanced,
        // proving all 20 watch lines stream immediately without consuming per-line QPS tokens!
        using var transport = new KubeHttpTransport(http, new Uri("https://kube.mock"), new KubeTransportOptions
        {
            Qps = 0.01,
            Burst = 1,
            TimeProvider = fakeTime
        });

        var watcher = new InformerCache.KubernetesListWatcher<V1ConfigMap>(
            transport,
            Scheme.CreateDefault(),
            new CacheOptions());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var received = new List<string>();
        await foreach (var evt in watcher.WatchAsync("0", cts.Token))
        {
            received.Add(evt.Object!.Metadata.Name);
        }

        Assert.Equal(20, received.Count);
    }

    [Fact]
    public async Task Servers_BindDualStackOnWildcard_AndEnforceEnableHttp2FalseByDefaultOnTls()
    {
        // Verify wildcard hosts ("", ":8081", "0.0.0.0", "::", "[::]") select ListenAnyIP (ExplicitIp == null),
        // while explicit IPs ("127.0.0.1", "::1") select Listen(ip, port).
        Assert.Null(HealthzServer.ParseBindEndpoint(":8081").ExplicitIp);
        Assert.Null(HealthzServer.ParseBindEndpoint("0.0.0.0:8081").ExplicitIp);
        Assert.Null(HealthzServer.ParseBindEndpoint("[::]:8081").ExplicitIp);
        Assert.Null(HealthzServer.ParseOptionalHostIp("", ""));
        Assert.Null(HealthzServer.ParseOptionalHostIp("0.0.0.0", "0.0.0.0"));
        Assert.Null(HealthzServer.ParseOptionalHostIp("::", "::"));
        Assert.Null(HealthzServer.ParseOptionalHostIp("[::]", "[::]"));
        Assert.Equal(IPAddress.Loopback, HealthzServer.ParseBindEndpoint("127.0.0.1:8081").ExplicitIp);
        Assert.Equal(IPAddress.IPv6Loopback, HealthzServer.ParseBindEndpoint("[::1]:8081").ExplicitIp);
        Assert.Equal(IPAddress.IPv6Loopback, HealthzServer.ParseOptionalHostIp("::1", "::1"));

        var ipv6LoopbackAvailable = IsIpv6LoopbackAvailable();

        // 1. Wildcard bind addresses ("", ":0", "0.0.0.0", "[::]") use ListenAnyIP (dual-stack IPv6 + IPv4)
        await using var healthz = new HealthzServer(":0");
        healthz.AddHealthzCheck("ping", HealthzChecks.Ping);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var healthzTask = healthz.StartAsync(cts.Token);
        await healthz.Started.WaitAsync(cts.Token);

        using var plainHttp = new HttpClient();
        using var v4Resp = await plainHttp.GetAsync($"http://127.0.0.1:{healthz.BoundPort}/healthz", cts.Token);
        Assert.Equal(HttpStatusCode.OK, v4Resp.StatusCode);

        if (ipv6LoopbackAvailable)
        {
            using var v6Resp = await plainHttp.GetAsync($"http://[::1]:{healthz.BoundPort}/healthz", cts.Token);
            Assert.Equal(HttpStatusCode.OK, v6Resp.StatusCode);

            // Explicit IPv6 loopback bind ("[::1]:0") binds IPv6 specifically
            await using var explicitV6Healthz = new HealthzServer("[::1]:0");
            explicitV6Healthz.AddHealthzCheck("ping", HealthzChecks.Ping);
            using var v6Cts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            var v6Task = explicitV6Healthz.StartAsync(v6Cts.Token);
            try
            {
                await explicitV6Healthz.Started.WaitAsync(cts.Token);
                using var explicitResp = await plainHttp.GetAsync($"{explicitV6Healthz.BaseUrl}/healthz", cts.Token);
                Assert.Equal(HttpStatusCode.OK, explicitResp.StatusCode);
            }
            finally
            {
                await v6Cts.CancelAsync();
                await v6Task;
            }
        }

        // 2. TLS EnableHttp2 = false (default) mitigates HTTP/2 Rapid Reset by negotiating HTTP/1.1 ONLY via ALPN
        using var cert = CreateLocalhostTlsCert();

        // Verify CertWatcher.LoadPemCertificate loads PEM cert + private key cleanly
        var tempCertDir = Directory.CreateTempSubdirectory();
        try
        {
            var certFile = Path.Combine(tempCertDir.FullName, "tls.crt");
            var keyFile = Path.Combine(tempCertDir.FullName, "tls.key");
            using var rsaKey = cert.GetRSAPrivateKey()!;
            await File.WriteAllTextAsync(certFile, cert.ExportCertificatePem(), cts.Token);
            await File.WriteAllTextAsync(keyFile, rsaKey.ExportPkcs8PrivateKeyPem(), cts.Token);
            using var loadedCert = CertWatcher.LoadPemCertificate(certFile, keyFile);
            Assert.True(loadedCert.HasPrivateKey);
            Assert.Equal(cert.Thumbprint, loadedCert.Thumbprint);
        }
        finally
        {
            tempCertDir.Delete(recursive: true);
        }

        await using var webhookH1Only = new KestrelWebhookServer(new WebhookServerOptions
        {
            Host = "::",
            Port = 0,
            EnableTls = true,
            Certificate = cert // EnableHttp2 defaults to false
        });
        Assert.False(new WebhookServerOptions().EnableHttp2);
        Assert.False(new MetricsServerOptions().EnableHttp2);

        webhookH1Only.Register("/ping", ctx => ctx.Response.WriteAsync("pong", ctx.RequestAborted));
        var wh1Task = webhookH1Only.StartAsync(cts.Token);
        await webhookH1Only.Started.WaitAsync(cts.Token);

        using var tlsHandler = new SocketsHttpHandler
        {
            SslOptions = { RemoteCertificateValidationCallback = static (_, _, _, _) => true }
        };
        using var tlsClient = new HttpClient(tlsHandler);

        using (var h2OrLowerReq = new HttpRequestMessage(HttpMethod.Get, $"https://127.0.0.1:{webhookH1Only.BoundPort}/ping")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        })
        {
            using var resp = await tlsClient.SendAsync(h2OrLowerReq, cts.Token);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal(HttpVersion.Version11, resp.Version);
        }

        using (var exactH2RejectedReq = new HttpRequestMessage(HttpMethod.Get, $"https://127.0.0.1:{webhookH1Only.BoundPort}/ping")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        })
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => tlsClient.SendAsync(exactH2RejectedReq, cts.Token));
        }

        // Dual-stack wildcard "::" on WebhookServer also serves IPv6 loopback over TLS when ::1 is assigned
        if (ipv6LoopbackAvailable)
        {
            using var v6WhResp = await tlsClient.GetAsync($"https://[::1]:{webhookH1Only.BoundPort}/ping", cts.Token);
            Assert.Equal(HttpStatusCode.OK, v6WhResp.StatusCode);
        }

        // WebhookServer with EnableHttp2 = true negotiates HTTP/2 via ALPN
        await using var webhookH2 = new KestrelWebhookServer(new WebhookServerOptions
        {
            Host = "127.0.0.1",
            Port = 0,
            EnableTls = true,
            EnableHttp2 = true,
            Certificate = cert
        });
        webhookH2.Register("/ping", ctx => ctx.Response.WriteAsync("pong-h2", ctx.RequestAborted));
        var wh2Task = webhookH2.StartAsync(cts.Token);
        await webhookH2.Started.WaitAsync(cts.Token);

        using (var wh2Req = new HttpRequestMessage(HttpMethod.Get, $"{webhookH2.BaseUrl}/ping")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        })
        {
            using var wh2Resp = await tlsClient.SendAsync(wh2Req, cts.Token);
            Assert.Equal(HttpStatusCode.OK, wh2Resp.StatusCode);
            Assert.Equal(HttpVersion.Version20, wh2Resp.Version);
        }

        // 3. MetricsServer with SecureServing = true and default EnableHttp2 = false also negotiates HTTP/1.1,
        // while EnableHttp2 = true negotiates HTTP/2!
        await using var metricsH1 = new MetricsServer(new MetricsServerOptions
        {
            BindAddress = "[::]:0",
            SecureServing = true,
            Certificate = cert
        });
        var m1Task = metricsH1.StartAsync(cts.Token);
        await metricsH1.Started.WaitAsync(cts.Token);

        using (var m1Req = new HttpRequestMessage(HttpMethod.Get, $"{metricsH1.BaseUrl}/metrics")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        })
        {
            using var m1Resp = await tlsClient.SendAsync(m1Req, cts.Token);
            Assert.Equal(HttpStatusCode.OK, m1Resp.StatusCode);
            Assert.Equal(HttpVersion.Version11, m1Resp.Version);
        }

        await using var metricsH2 = new MetricsServer(new MetricsServerOptions
        {
            BindAddress = "127.0.0.1:0",
            SecureServing = true,
            Certificate = cert,
            EnableHttp2 = true
        });
        var m2Task = metricsH2.StartAsync(cts.Token);
        await metricsH2.Started.WaitAsync(cts.Token);

        using (var m2Req = new HttpRequestMessage(HttpMethod.Get, $"{metricsH2.BaseUrl}/metrics")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        })
        {
            using var m2Resp = await tlsClient.SendAsync(m2Req, cts.Token);
            Assert.Equal(HttpStatusCode.OK, m2Resp.StatusCode);
            Assert.Equal(HttpVersion.Version20, m2Resp.Version);
        }

        await cts.CancelAsync();
        await Task.WhenAll(healthzTask, wh1Task, wh2Task, m1Task, m2Task);
    }

    private static bool IsIpv6LoopbackAvailable()
    {
        if (!Socket.OSSupportsIPv6)
        {
            return false;
        }

        try
        {
            using var probe = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
            probe.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    [Fact]
    public void ApplyPatch_InfersTypeMetaFromStandaloneObject()
    {
        var pod = new V1Pod { Metadata = new() { Name = "demo" } };
        var body = JsonNode.Parse(new ApplyPatch().Data(pod))!;
        Assert.Equal("v1", body["apiVersion"]?.GetValue<string>());
        Assert.Equal("Pod", body["kind"]?.GetValue<string>());
        Assert.Equal("demo", body["metadata"]?["name"]?.GetValue<string>());
        Assert.Null(pod.ApiVersion);
        Assert.Null(pod.Kind);
    }

    [Fact]
    public void ApplyPatch_ExplicitJsonInfersTypeMetaAndRawPatchPreservesBytes()
    {
        const string json = """
            {"metadata":{"name":"w","resourceVersion":"4","uid":"abc","managedFields":[
              {"manager":"foo","apiVersion":"v1","operation":"Update","fieldsType":"FieldsV1","fieldsV1":{"f:spec":{}}}]},
             "spec":{"replicas":2,"managedFields":"user-data"}}
            """;
        var obj = new V1Pod();
        var expected = JsonNode.Parse(json)!;
        expected["apiVersion"] = "v1";
        expected["kind"] = "Pod";
        expected["metadata"]!.AsObject().Remove("managedFields");
        var patch = new ApplyPatch(json);
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(patch.Data(obj))));
        Assert.Equal(Encoding.UTF8.GetBytes(json), new RawPatch(PatchType.ApplyPatch, json).Data(obj));
    }

    [Theory]
    [InlineData("example.io/v2", "Widget", "example.io/v2", "Widget")]
    [InlineData(" ", "Widget", "v1", "Widget")]
    [InlineData("example.io/v2", null, "example.io/v2", "Pod")]
    public void ApplyPatch_OnlyFillsBlankTypeMeta(string apiVersion, string? kind, string expectedVersion, string expectedKind)
    {
        var json = new JsonObject { ["apiVersion"] = apiVersion, ["kind"] = kind };
        var body = JsonNode.Parse(new ApplyPatch(json.ToJsonString()).Data(new V1Pod()))!;
        Assert.Equal(expectedVersion, body["apiVersion"]?.GetValue<string>());
        Assert.Equal(expectedKind, body["kind"]?.GetValue<string>());
    }

    [Fact]
    public async Task ApplyPatch_RejectsMissingFieldManagerBeforeDiscovery()
    {
        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(Json("{}", HttpStatusCode.Forbidden)));
        using var http = new HttpClient(handler);
        using var client = new KubernetesApiClient(http, new Uri("https://kube.mock"), new Scheme());
        var widget = new UnstructuredObject
        {
            ApiVersion = "example.io/v1", Kind = "Widget", Namespace = "ns", Name = "w"
        };

        var error = await Assert.ThrowsAsync<ArgumentException>(() => client.PatchAsync(widget, new ApplyPatch()));
        Assert.Contains("fieldManager", error.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => client.Status().PatchAsync(widget, new ApplyPatch()));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.SubResource("scale").PatchAsync(widget, new V1Scale(), new ApplyPatch(), new() { FieldManager = "" }));
        Assert.Empty(handler.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyPatch_DiscoverySuppliesTypeMetaForParentStatusAndScale(bool explicitJson)
    {
        using var handler = new MockApiServerHandler((request, _, _) => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/api/v1" => Json("""
                {"kind":"APIResourceList","groupVersion":"v1","resources":[
                  {"name":"configmaps","kind":"ConfigMap","namespaced":true}]}
                """),
            "/apis" => Json("""
                {"kind":"APIGroupList","groups":[{"name":"apps","versions":[{"groupVersion":"apps/v1","version":"v1"}]}]}
                """),
            "/apis/apps/v1" => Json("""
                {"kind":"APIResourceList","groupVersion":"apps/v1","resources":[
                  {"name":"deployments","kind":"Deployment","namespaced":true}]}
                """),
            _ => Json("{}")
        }));
        using var http = new HttpClient(handler);
        using var client = new KubernetesApiClient(http, new Uri("https://kube.mock"), new Scheme());
        var patch = explicitJson
            ? new ApplyPatch("""
                {"metadata":{"name":"foo","namespace":"default","resourceVersion":"4","uid":"abc","managedFields":[]}}
                """) { FieldManager = "ctrl" }
            : new ApplyPatch { FieldManager = "ctrl" };
        static V1ObjectMeta Metadata() => new() { Name = "foo", NamespaceProperty = "default" };

        await client.PatchAsync(new V1ConfigMap { Metadata = Metadata() }, patch);
        await client.Status().PatchAsync(new V1Deployment { Metadata = Metadata() }, patch);
        await client.SubResource("scale").PatchAsync(new V1Deployment { Metadata = Metadata() },
            new V1Scale { Metadata = Metadata(), Spec = new() { Replicas = 2 } }, patch);

        void AssertBody(RecordedHttpCall call, string path, string apiVersion, string kind)
        {
            Assert.Equal(path, call.Uri.AbsolutePath);
            var body = JsonNode.Parse(call.Body!)!;
            Assert.Equal(apiVersion, body["apiVersion"]?.GetValue<string>());
            Assert.Equal(kind, body["kind"]?.GetValue<string>());
            if (explicitJson)
            {
                var metadata = body["metadata"]!.AsObject();
                Assert.Equal("4", metadata["resourceVersion"]?.GetValue<string>());
                Assert.Equal("abc", metadata["uid"]?.GetValue<string>());
                Assert.False(metadata.ContainsKey("managedFields"));
            }
        }

        Assert.Collection(handler.Calls.Where(call => call.Method == HttpMethod.Patch),
            call => AssertBody(call, "/api/v1/namespaces/default/configmaps/foo", "v1", "ConfigMap"),
            call => AssertBody(call, "/apis/apps/v1/namespaces/default/deployments/foo/status", "apps/v1", "Deployment"),
            call => AssertBody(call, "/apis/apps/v1/namespaces/default/deployments/foo/scale", "autoscaling/v1", "Scale"));
    }

    [Fact]
    public async Task ApplyPatch_UsesPatchFieldManagerUnlessOverriddenByRequest()
    {
        using var handler = new MockApiServerHandler((_, _, _) => Task.FromResult(Json("""
            {"apiVersion":"v1","kind":"Pod","metadata":{"name":"pod","namespace":"ns"}}
            """)));
        using var http = new HttpClient(handler);
        using var client = new KubernetesApiClient(http, new Uri("https://kube.mock"));
        var pod = new V1Pod { Metadata = new() { Name = "pod", NamespaceProperty = "ns" } };
        var patch = new ApplyPatch { FieldManager = "default-owner" };

        await client.PatchAsync(pod, patch);
        await client.Status().PatchAsync(pod, patch, new() { FieldManager = "status-owner" });
        Assert.Collection(handler.Calls,
            call => Assert.Equal("?fieldManager=default-owner", call.Uri.Query),
            call => Assert.Equal("?fieldManager=status-owner", call.Uri.Query));
    }

    [Fact]
    public async Task ApplyPatch_StripsOnlyManagedFields_AndEnforcesNonEmptyFieldManager()
    {
        var pod = new V1Pod
        {
            ApiVersion = "v1",
            Kind = "Pod",
            Metadata = new V1ObjectMeta
            {
                Name = "ssa-pod",
                NamespaceProperty = "prod",
                Labels = new Dictionary<string, string> { ["app"] = "web" },
                Uid = "uid-server-123",
                ResourceVersion = "4567",
                Generation = 3,
                CreationTimestamp = DateTime.UtcNow,
                DeletionTimestamp = DateTime.UtcNow,
                DeletionGracePeriodSeconds = 30,
                SelfLink = "/api/v1/namespaces/prod/pods/ssa-pod",
                ManagedFields =
                [
                    new V1ManagedFieldsEntry { Manager = "kubelet", Operation = "Update" }
                ]
            },
            Spec = new V1PodSpec
            {
                Containers = [new V1Container { Name = "main", Image = "nginx:1.27" }]
            }
        };

        var ssaJson = JsonNode.Parse(Encoding.UTF8.GetString(new ApplyPatch().Data(pod)))!.AsObject();
        var ssaMeta = ssaJson["metadata"]!.AsObject();
        Assert.Equal("ssa-pod", ssaMeta["name"]!.GetValue<string>());
        Assert.Equal("prod", ssaMeta["namespace"]!.GetValue<string>());
        Assert.Equal("web", ssaMeta["labels"]!["app"]!.GetValue<string>());
        Assert.Null(ssaMeta["managedFields"]);
        Assert.Equal("uid-server-123", ssaMeta["uid"]!.GetValue<string>());
        Assert.NotNull(ssaMeta["creationTimestamp"]);
        Assert.Equal(3, ssaMeta["generation"]!.GetValue<int>());
        Assert.Equal(pod.Metadata.SelfLink, ssaMeta["selfLink"]!.GetValue<string>());
        Assert.NotNull(ssaMeta["deletionTimestamp"]);
        Assert.Equal(30, ssaMeta["deletionGracePeriodSeconds"]!.GetValue<int>());
        Assert.Equal("4567", ssaMeta["resourceVersion"]!.GetValue<string>());
        Assert.NotNull(pod.Metadata.ManagedFields);
        Assert.Equal("4567", pod.Metadata.ResourceVersion);

        var fakeClient = new InMemoryFakeClient();
        await fakeClient.CreateAsync(new V1Pod { Metadata = new V1ObjectMeta { Name = "ssa-pod", NamespaceProperty = "prod" } });

        var fakeMainErr = await Assert.ThrowsAsync<KubeApiException>(() =>
            fakeClient.PatchAsync(pod, new ApplyPatch()));
        Assert.True(KubeErrorHelper.IsInvalid(fakeMainErr));
        Assert.Contains("fieldManager", fakeMainErr.Message, StringComparison.OrdinalIgnoreCase);

        var fakeStatusErr = await Assert.ThrowsAsync<KubeApiException>(() =>
            fakeClient.Status().PatchAsync(pod, new ApplyPatch(), new PatchOptions { FieldManager = "" }));
        Assert.True(KubeErrorHelper.IsInvalid(fakeStatusErr));

        using var neverCalledHandler = new MockApiServerHandler((_, _, _) =>
            throw new InvalidOperationException("HTTP should not be invoked when FieldManager is missing"));
        using var http = new HttpClient(neverCalledHandler);
        using var apiClient = new KubernetesApiClient(http, new Uri("https://kube.mock"));

        await Assert.ThrowsAsync<ArgumentException>(() => apiClient.PatchAsync(pod, new ApplyPatch()));

        await Assert.ThrowsAsync<ArgumentException>(() => apiClient.Status().PatchAsync(pod, new ApplyPatch()));
        Assert.Empty(neverCalledHandler.Calls);
    }

    [Fact]
    public async Task KubeEventRecorder_DeduplicatesEvents_RecreatesOn404_DropsSpamBeyondBurst_AndFlushesOnManagerShutdown()
    {
        var fakeTime = new ManualTimeProvider(new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero));
        var scheme = TestSchemeFactory.Create();
        var fakeClient = InMemoryFakeClient.Builder().WithScheme(scheme).Build();

        var recorder = new KubeEventRecorder(fakeClient, "widget-ctrl", new EventRecorderOptions
        {
            Burst = 5,
            Qps = 1.0, // 1 token per second
            AggregationWindow = TimeSpan.FromMinutes(10),
            TimeProvider = fakeTime
        });

        var widget = new WidgetV1
        {
            Metadata = new V1ObjectMeta { Name = "w-ev", NamespaceProperty = "default", Uid = "uid-w1" }
        };

        // 1. Emit 3 identical events -> only 1 Corev1Event exists with Count == 3 and updated LastTimestamp!
        var t0 = fakeTime.GetUtcNow().UtcDateTime;
        await recorder.EventAsync(widget, EventType.Normal, "Reconciled", "Synced all replicas");
        fakeTime.Advance(TimeSpan.FromMilliseconds(200));
        await recorder.EventAsync(widget, EventType.Normal, "Reconciled", "Synced all replicas");
        fakeTime.Advance(TimeSpan.FromMilliseconds(200));
        await recorder.EventAsync(widget, EventType.Normal, "Reconciled", "Synced all replicas");

        var events = await fakeClient.ListAsync<Corev1Event>(new ListOptions { Namespace = "default" });
        var singleEvent = Assert.Single(events);
        Assert.Equal(3, singleEvent.Count);
        Assert.Equal(t0, singleEvent.FirstTimestamp);
        Assert.Equal(t0, singleEvent.LastTimestamp); // metav1.Time serializes whole seconds.

        // 2. Delete the event on the server (simulating TTL expiry) -> next identical event gets 404 on Patch and falls back to CreateAsync!
        var deletedName = singleEvent.Metadata.Name;
        await fakeClient.DeleteAsync(singleEvent);
        await recorder.EventAsync(widget, EventType.Normal, "Reconciled", "Synced all replicas");

        var afterRecreate = Assert.Single(await fakeClient.ListAsync<Corev1Event>(new ListOptions { Namespace = "default" }));
        Assert.NotEqual(deletedName, afterRecreate.Metadata.Name);
        Assert.Equal(4, afterRecreate.Count);
        Assert.Equal(t0, afterRecreate.FirstTimestamp);

        // 3. We consumed 4 tokens in < 0.5s (less than 1 refilled token out of Burst = 5);
        // emit 4 more events immediately -> 1 succeeds (Count -> 5) and 3 excess spam occurrences are throttled
        // AFTER incrementing local correlation count (observedCount = 4 + 4 = 8).
        for (var i = 0; i < 4; i++)
        {
            recorder.Event(widget, EventType.Normal, "Reconciled", "Synced all replicas");
        }

        await recorder.FlushAsync();
        var afterBurst = Assert.Single(await fakeClient.ListAsync<Corev1Event>(new ListOptions { Namespace = "default" }));
        Assert.Equal(5, afterBurst.Count);

        // Advance 2 seconds -> refills 2 tokens -> next permitted occurrence patches Count to include all 3 suppressed occurrences (4 + 4 + 1 = 9)!
        fakeTime.Advance(TimeSpan.FromSeconds(2));
        await recorder.EventAsync(widget, EventType.Normal, "Reconciled", "Synced all replicas");
        var afterRefill = Assert.Single(await fakeClient.ListAsync<Corev1Event>(new ListOptions { Namespace = "default" }));
        Assert.Equal(9, afterRefill.Count);
        Assert.Equal(t0.AddSeconds(2), afterRefill.LastTimestamp);

        // 4. Manager.GetEventRecorderFor tracks recorders and flushes in-flight events during Manager graceful shutdown
        var slowCreateStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowCreateFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayedClient = new DelayedEventClient(InMemoryFakeClient.Builder().WithScheme(scheme).Build(), slowCreateStarted, allowCreateFinish);

        await using var manager = Ctrl.NewManager(options: new ManagerOptions
        {
            Scheme = scheme,
            Client = delayedClient,
            Cache = delayedClient.Inner.CreateCache(),
            GracefulShutdownTimeout = TimeSpan.FromSeconds(5)
        });

        using var mgrCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var mgrTask = manager.StartAsync(mgrCts.Token);
        await manager.Elected.WaitAsync(mgrCts.Token);

        var mgrRecorder = manager.GetEventRecorderFor("shutdown-flush-ctrl");
        Assert.Same(mgrRecorder, manager.GetEventRecorderFor("shutdown-flush-ctrl"));
        mgrRecorder.Event(widget, EventType.Warning, "ShuttingDown", "Final event before exit");

        await slowCreateStarted.Task.WaitAsync(mgrCts.Token);

        // Initiate Manager shutdown while the event CreateAsync is still in-flight
        using var stopTrigger = new CancellationTokenSource();
        await mgrCts.CancelAsync();
        await Task.Delay(40);
        Assert.False(mgrTask.IsCompleted); // Manager MUST wait for the in-flight event flush!

        allowCreateFinish.TrySetResult();
        await mgrTask.WaitAsync(TimeSpan.FromSeconds(5));

        var flushedEvents = await delayedClient.Inner.ListAsync<Corev1Event>();
        Assert.Single(flushedEvents);
        Assert.Equal("ShuttingDown", flushedEvents[0].Reason);
    }

    [Fact]
    public async Task UpstreamPrometheusMetrics_ExposeLeaderElectionMaxConcurrentWorkQueueWebhookAndRestClientSeries()
    {
        using var registry = new MetricsRegistry(ControllerMetrics.MeterName);
        var id = Guid.NewGuid().ToString("N")[..8];
        var leaseName = $"lease-{id}";
        var ctrlName = $"ctrl-{id}";
        var queueName = $"wq-{id}";
        var webhookPath = $"/validate-{id}";

        // 1. rest_client_requests_total
        using var restHandler = new MockApiServerHandler((_, seq, _) => Task.FromResult(
            seq == 1
                ? Json("""{"apiVersion":"v1","kind":"ConfigMap","metadata":{"name":"m1","namespace":"default"}}""")
                : Json("""{"kind":"Status","code":404,"reason":"NotFound"}""", HttpStatusCode.NotFound)));
        using var restHttp = new HttpClient(restHandler);
        using var apiClient = new KubernetesApiClient(restHttp, new Uri("https://kube.mock"));
        _ = await apiClient.GetAsync<V1ConfigMap>(new NamespacedName("default", "m1"));
        await Assert.ThrowsAsync<KubeApiException>(() => apiClient.GetAsync<V1ConfigMap>(new NamespacedName("default", "missing")));

        // 2. workqueue_queue_duration_seconds, workqueue_work_duration_seconds,
        //    workqueue_unfinished_work_seconds, workqueue_longest_running_processor_seconds
        using var queue = new RateLimitingQueue<string>(name: queueName);
        queue.Add("job-1");
        await Task.Delay(15);
        var (dequeued, _) = await queue.GetAsync();
        Assert.Equal("job-1", dequeued);
        await Task.Delay(25);

        // Scrape WHILE job-1 is in-flight to observe non-zero unfinished_work and longest_running_processor!
        var midWorkScrape = registry.ScrapePrometheusText();
        Assert.Contains($"workqueue_unfinished_work_seconds{{controller=\"{queueName}\",name=\"{queueName}\"}}", midWorkScrape);
        Assert.Contains($"workqueue_longest_running_processor_seconds{{controller=\"{queueName}\",name=\"{queueName}\"}}", midWorkScrape);
        Assert.DoesNotContain($"workqueue_unfinished_work_seconds{{controller=\"{queueName}\",name=\"{queueName}\"}} 0\n", midWorkScrape);

        queue.Done("job-1");
        queue.AddAfter("job-retry", TimeSpan.FromSeconds(30));

        // 3. leader_election_master_status & controller_runtime_max_concurrent_reconciles
        var fakeClient = new InMemoryFakeClient(TestSchemeFactory.Create());
        var elector = new LeaseLeaderElector(fakeClient, new LeaderElectionOptions
        {
            Enabled = true,
            LeaseName = leaseName,
            LeaseNamespace = "default",
            Identity = "node-1",
            LeaseDuration = TimeSpan.FromSeconds(5),
            RenewDeadline = TimeSpan.FromSeconds(3),
            RetryPeriod = TimeSpan.FromMilliseconds(30),
            ReleaseOnCancel = true
        });

        using var leCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var leadingEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leTask = elector.RunAsync(
            async ct =>
            {
                leadingEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            },
            cancellationToken: leCts.Token);

        await leadingEntered.Task.WaitAsync(leCts.Token);
        var whileLeadingScrape = registry.ScrapePrometheusText();
        Assert.Contains($"leader_election_master_status{{name=\"{leaseName}\"}} 1", whileLeadingScrape);

        var controller = new Controller.Controller(
            ctrlName,
            new ReconcileFunc((_, _) => Task.FromResult(ReconcileResult.Empty)),
            new ControllerOptions { MaxConcurrentReconciles = 4 });
        using var ctrlCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ctrlTask = controller.StartAsync(ctrlCts.Token);

        // 4. controller_runtime_webhook_requests_total & controller_runtime_webhook_latency_seconds
        await using var webhookServer = new KestrelWebhookServer(new WebhookServerOptions
        {
            Host = "127.0.0.1",
            Port = 0,
            EnableTls = false
        });
        webhookServer.Register(webhookPath, async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.WriteAsync("ok", ctx.RequestAborted);
        });
        using var whCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var whTask = webhookServer.StartAsync(whCts.Token);
        await webhookServer.Started.WaitAsync(whCts.Token);

        using var whHttp = new HttpClient { BaseAddress = new Uri(webhookServer.BaseUrl) };
        using var whResp = await whHttp.PostAsync(webhookPath, new StringContent("{}"), whCts.Token);
        Assert.Equal(HttpStatusCode.OK, whResp.StatusCode);

        // Stop leader elector -> leader_election_master_status transitions to 0
        await leCts.CancelAsync();
        await leTask;
        await ctrlCts.CancelAsync();
        await ctrlTask;
        await whCts.CancelAsync();
        await whTask;

        var finalScrape = registry.ScrapePrometheusText();
        Assert.Contains($"leader_election_master_status{{name=\"{leaseName}\"}} 0", finalScrape);
        Assert.Contains($"controller_runtime_max_concurrent_reconciles{{controller=\"{ctrlName}\"}} 4", finalScrape);
        Assert.Contains($"workqueue_depth{{controller=\"{queueName}\",name=\"{queueName}\",priority=\"\"}} 0", finalScrape);
        Assert.Contains($"workqueue_adds_total{{controller=\"{queueName}\",name=\"{queueName}\"}} 1", finalScrape);
        Assert.Contains($"workqueue_retries_total{{controller=\"{queueName}\",name=\"{queueName}\"}} 1", finalScrape);
        Assert.Contains($"workqueue_queue_duration_seconds_count{{controller=\"{queueName}\",name=\"{queueName}\"}} 1", finalScrape);
        Assert.Contains($"workqueue_work_duration_seconds_count{{controller=\"{queueName}\",name=\"{queueName}\"}} 1", finalScrape);
        Assert.Contains($"controller_runtime_webhook_requests_total{{code=\"200\",webhook=\"{webhookPath}\"}} 1", finalScrape);
        Assert.Contains($"controller_runtime_webhook_latency_seconds_count{{webhook=\"{webhookPath}\"}} 1", finalScrape);
        Assert.Contains("rest_client_requests_total{code=\"200\",host=\"kube.mock\",method=\"GET\"}", finalScrape);
        Assert.Contains("rest_client_requests_total{code=\"404\",host=\"kube.mock\",method=\"GET\"}", finalScrape);
    }

    [Fact]
    public async Task InformerCache_WildcardAllNamespacesAlongsideExplicitNamespaces_ExcludesOverlapAndStreamsMultiScopeWatch()
    {
        var wildcardWatchReady = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prodWatchReady = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowWatchStreamEnd = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var handler = new MockApiServerHandler(async (req, _, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var query = req.RequestUri.Query;
            var isWatch = query.Contains("watch=true", StringComparison.Ordinal);

            if (path == "/api/v1/configmaps")
            {
                if (!isWatch)
                {
                    return Json("""
                        {
                          "apiVersion": "v1",
                          "kind": "ConfigMapList",
                          "metadata": { "resourceVersion": "100" },
                          "items": [
                            { "apiVersion": "v1", "kind": "ConfigMap", "metadata": { "name": "cm-dev", "namespace": "dev", "resourceVersion": "100" } }
                          ]
                        }
                        """);
                }

                wildcardWatchReady.TrySetResult(query);
                await allowWatchStreamEnd.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"type":"ADDED","object":{"apiVersion":"v1","kind":"ConfigMap","metadata":{"name":"cm-stage","namespace":"stage","resourceVersion":"105"}}}""" + "\n",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            if (path == "/api/v1/namespaces/prod/configmaps")
            {
                if (!isWatch)
                {
                    return Json("""
                        {
                          "apiVersion": "v1",
                          "kind": "ConfigMapList",
                          "metadata": { "resourceVersion": "200" },
                          "items": [
                            { "apiVersion": "v1", "kind": "ConfigMap", "metadata": { "name": "cm-prod-1", "namespace": "prod", "resourceVersion": "200" } }
                          ]
                        }
                        """);
                }

                prodWatchReady.TrySetResult(query);
                await allowWatchStreamEnd.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"type":"ADDED","object":{"apiVersion":"v1","kind":"ConfigMap","metadata":{"name":"cm-prod-2","namespace":"prod","resourceVersion":"205"}}}""" + "\n",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            if (path == "/api/v1/namespaces/kube-system/configmaps")
            {
                if (!isWatch)
                {
                    return Json("""
                        {
                          "apiVersion": "v1",
                          "kind": "ConfigMapList",
                          "metadata": { "resourceVersion": "150" },
                          "items": []
                        }
                        """);
                }

                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return Json("");
            }

            throw new InvalidOperationException($"Unexpected URI: {req.RequestUri}");
        });

        using var http = new HttpClient(handler);
        using var cache = new InformerCache(
            http,
            new Uri("https://kube.mock"),
            Scheme.CreateDefault(),
            new CacheOptions
            {
                ListPageSize = 0,
                SyncPeriod = TimeSpan.Zero,
                DefaultNamespaces = new Dictionary<string, CacheNamespaceConfig>
                {
                    [CacheOptions.AllNamespaces] = new() { FieldSelector = "metadata.name!=ignored" },
                    ["prod"] = new() { LabelSelector = "tier=prod" },
                    ["kube-system"] = new()
                }
            });

        var informer = await cache.GetInformerAsync<V1ConfigMap>();
        var seenFourTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var addedCount = 0;
        informer.AddEventHandler(onAdd: _ =>
        {
            if (Interlocked.Increment(ref addedCount) >= 4)
            {
                seenFourTcs.TrySetResult();
            }
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runTask = cache.StartAsync(cts.Token);
        Assert.True(await cache.WaitForCacheSyncAsync(cts.Token));

        var wildcardWatchQuery = Uri.UnescapeDataString(await wildcardWatchReady.Task.WaitAsync(cts.Token));
        var prodWatchQuery = Uri.UnescapeDataString(await prodWatchReady.Task.WaitAsync(cts.Token));

        // Wildcard ("") scope excludes explicit namespaces sorted ordinally and preserves per-scope resourceVersion ("100")
        Assert.Contains("fieldSelector=metadata.namespace!=kube-system,metadata.namespace!=prod,metadata.name!=ignored", wildcardWatchQuery);
        Assert.Contains("resourceVersion=100", wildcardWatchQuery);

        // Explicit "prod" scope uses its own selector and resourceVersion ("200") without exclusion selector
        Assert.Contains("labelSelector=tier=prod", prodWatchQuery);
        Assert.Contains("resourceVersion=200", prodWatchQuery);
        Assert.DoesNotContain("metadata.namespace!=", prodWatchQuery);

        var wildcardListCall = Assert.Single(
            handler.Calls,
            c => c.Uri.AbsolutePath == "/api/v1/configmaps" && !c.Uri.Query.Contains("watch=true", StringComparison.Ordinal));
        Assert.Contains(
            "fieldSelector=metadata.namespace!=kube-system,metadata.namespace!=prod,metadata.name!=ignored",
            Uri.UnescapeDataString(wildcardListCall.Uri.Query));

        // Deliver multi-scope watch events across both "" and "prod" without ArgumentNullException on _namespaceRvs
        allowWatchStreamEnd.TrySetResult();
        await seenFourTcs.Task.WaitAsync(cts.Token);

        var allCached = await cache.ListAsync<V1ConfigMap>(cancellationToken: cts.Token);
        Assert.Equal(
            ["dev/cm-dev", "prod/cm-prod-1", "prod/cm-prod-2", "stage/cm-stage"],
            allCached.Select(c => $"{c.Metadata.NamespaceProperty}/{c.Metadata.Name}").OrderBy(s => s, StringComparer.Ordinal).ToArray());

        await cts.CancelAsync();
        await runTask;
    }

    [KubeMachinery.Annotations.KubebuilderResource(Group = "mesh.example.io", Version = "v1", Kind = "TrafficPolicy")]
    internal sealed class TrafficPolicy : CustomResource;

    [Fact]
    public async Task InformerCache_RetriesDynamicRestMapperOnRelistAfterInitialDiscoveryMiss()
    {
        var fakeTime = new ManualTimeProvider(new DateTimeOffset(2026, 8, 15, 0, 0, 0, TimeSpan.Zero));
        var crdInstalled = false;
        var firstDiscovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var handler = new MockApiServerHandler(async (req, _, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var isWatch = req.RequestUri.Query.Contains("watch=true", StringComparison.Ordinal);

            if (path == "/apis")
            {
                if (!Volatile.Read(ref crdInstalled))
                {
                    firstDiscovery.TrySetResult();
                    return Json("""{"kind":"APIGroupList","apiVersion":"v1","groups":[]}""");
                }

                return Json("""
                    {
                      "kind": "APIGroupList",
                      "apiVersion": "v1",
                      "groups": [
                        {
                          "name": "mesh.example.io",
                          "versions": [{ "groupVersion": "mesh.example.io/v1", "version": "v1" }],
                          "preferredVersion": { "groupVersion": "mesh.example.io/v1", "version": "v1" }
                        }
                      ]
                    }
                    """);
            }

            if (path == "/apis/mesh.example.io/v1")
            {
                return Json("""
                    {
                      "kind": "APIResourceList",
                      "apiVersion": "v1",
                      "groupVersion": "mesh.example.io/v1",
                      "resources": [
                        { "name": "globaltrafficpolicies", "namespaced": false, "kind": "TrafficPolicy", "verbs": ["get","list","watch"] }
                      ]
                    }
                    """);
            }

            if (path == "/apis/mesh.example.io/v1/globaltrafficpolicies")
            {
                if (!isWatch)
                {
                    return Json("""
                        {
                          "apiVersion": "mesh.example.io/v1",
                          "kind": "TrafficPolicyList",
                          "metadata": { "resourceVersion": "55" },
                          "items": [
                            { "apiVersion": "mesh.example.io/v1", "kind": "TrafficPolicy", "metadata": { "name": "tp-global", "resourceVersion": "55" } }
                          ]
                        }
                        """);
                }

                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return Json("");
            }

            return Json("""{"kind":"Status","code":404,"reason":"NotFound"}""", HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var transport = new KubeHttpTransport(http, new Uri("https://kube.mock"), new KubeTransportOptions
        {
            Qps = 0,
            TimeProvider = fakeTime
        });
        var mapper = new DynamicRestMapper(transport, minRefreshInterval: TimeSpan.FromSeconds(5), timeProvider: fakeTime);
        using var cache = new InformerCache(transport, Scheme.CreateDefault(), new CacheOptions
        {
            SyncPeriod = TimeSpan.Zero,
            RestMapper = mapper
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var informer = await cache.GetInformerAsync<TrafficPolicy>(cts.Token);
        var runTask = cache.StartAsync(cts.Token);
        try
        {
            await firstDiscovery.Task.WaitAsync(cts.Token);
            // Wait for the first discovery response to be processed before advancing the refresh clock.
            Assert.Null(await mapper.TryMapAsync(new GroupVersionKind("mesh.example.io", "v1", "TrafficPolicy"), cts.Token));
            Assert.False(informer.HasSynced);
            Assert.Equal("/apis", Assert.Single(handler.Calls).Uri.AbsolutePath);

            Volatile.Write(ref crdInstalled, true);
            fakeTime.Advance(TimeSpan.FromSeconds(6));
            Assert.True(await informer.WaitForSyncAsync(cts.Token));
            var item = Assert.Single(await cache.ListAsync<TrafficPolicy>(cancellationToken: cts.Token));
            Assert.Equal("tp-global", item.Metadata.Name);
            Assert.Equal("55", item.Metadata.ResourceVersion);
        }
        finally
        {
            await cts.CancelAsync();
            await runTask;
        }

        Assert.DoesNotContain(handler.Calls, call => call.Uri.AbsolutePath == "/apis/mesh.example.io/v1/trafficpolicies");
        Assert.Contains(handler.Calls, call => call.Uri.AbsolutePath == "/apis/mesh.example.io/v1/globaltrafficpolicies"
            && !call.Uri.Query.Contains("watch=true", StringComparison.Ordinal));
    }

    [Fact]
    public async Task KubeHttpTransport_CancellingLeadingOrIntermediateWaiter_NeverViolatesBurstOneLimit()
    {
        var fakeTime = new ManualTimeProvider(new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero));
        using var handler = new MockApiServerHandler((_, _, _) =>
            Task.FromResult(Json("""{"apiVersion":"v1","kind":"ConfigMap","metadata":{"name":"cm","namespace":"default"}}""")));
        using var http = new HttpClient(handler);
        using var transport = new KubeHttpTransport(http, new Uri("https://kube.mock"), new KubeTransportOptions
        {
            Qps = 2.0, // 1 token per 500ms
            Burst = 1,
            TimeProvider = fakeTime
        });
        using var client = new KubernetesApiClient(transport);

        // Request 1 consumes the single burst token immediately at t = 0
        await client.GetAsync<V1ConfigMap>(new NamespacedName("default", "cm"));
        Assert.Single(handler.Calls);

        // Queue leading waiter (req2), intermediate waiter (req3), and subsequent waiters (req4, req5)
        using var cancelReq2 = new CancellationTokenSource();
        using var cancelReq3 = new CancellationTokenSource();
        var req2 = client.GetAsync<V1ConfigMap>(new NamespacedName("default", "cm"), cancelReq2.Token);
        await fakeTime.WaitForActiveTimersAsync(1);
        var req3 = client.GetAsync<V1ConfigMap>(new NamespacedName("default", "cm"), cancelReq3.Token);
        var req4 = client.GetAsync<V1ConfigMap>(new NamespacedName("default", "cm"));
        var req5 = client.GetAsync<V1ConfigMap>(new NamespacedName("default", "cm"));

        // Advance 200ms (t = 200ms): no new request has fired yet
        fakeTime.Advance(TimeSpan.FromMilliseconds(200));
        Assert.Single(handler.Calls);

        // Cancel intermediate waiter (req3) AND leading waiter (req2)
        await cancelReq3.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => req3);
        await cancelReq2.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => req2);

        // req4 now becomes the leading waiter and registers a timer for the remaining 300ms (until t = 500ms)
        await fakeTime.WaitForActiveTimersAsync(1);
        Assert.Single(handler.Calls);
        Assert.False(req4.IsCompleted);
        Assert.False(req5.IsCompleted);

        // Even if time jumps by 2000ms (to t = 2200ms), Burst = 1 guarantees ONLY req4 fires, NOT req4 and req5 simultaneously!
        fakeTime.Advance(TimeSpan.FromMilliseconds(2000));
        await req4.WaitAsync(TimeSpan.FromSeconds(3));
        await fakeTime.WaitForActiveTimersAsync(1);
        Assert.Equal(2, handler.Calls.Count);
        Assert.False(req5.IsCompleted);

        // req5 fires only after another full 500ms token interval
        fakeTime.Advance(TimeSpan.FromMilliseconds(500));
        await req5.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(3, handler.Calls.Count);
    }

    [Fact]
    public void SharedInformer_UnsafeDisableDeepCopy_IsolatesStoreWritesIndexesAndEventHandlers_WhileReturningDirectReferencesOnRead()
    {
        var informer = new SharedInformer<V1ConfigMap>(unsafeDisableDeepCopy: true);
        informer.AddIndex("data.env", cm => cm.Data is not null && cm.Data.TryGetValue("env", out var v) ? [v] : []);

        var observerAddEnvs = new List<string>();
        var observerUpdateNewEnvs = new List<string>();
        var observerDeleteEnvs = new List<string>();

        // Handler 1 mutates every object passed to OnAdd / OnUpdate / OnDelete
        informer.AddEventHandler(
            onAdd: cm =>
            {
                cm.Metadata.Labels!["corrupted"] = "handler-add";
                cm.Data!["env"] = "corrupted-add";
            },
            onUpdate: (oldCm, newCm) =>
            {
                oldCm.Data!["env"] = "corrupted-old";
                newCm.Metadata.Labels!["corrupted"] = "handler-update";
                newCm.Data!["env"] = "corrupted-new";
            },
            onDelete: cm =>
            {
                cm.Data!["env"] = "corrupted-delete";
            });

        // Handler 2 observes the values it receives
        informer.AddEventHandler(
            onAdd: cm => observerAddEnvs.Add(cm.Data!["env"]),
            onUpdate: (_, newCm) => observerUpdateNewEnvs.Add(newCm.Data!["env"]),
            onDelete: cm => observerDeleteEnvs.Add(cm.Data!["env"]));

        // 1. ReplaceStore + post-insertion caller mutation
        var initialInput = new V1ConfigMap
        {
            ApiVersion = "v1",
            Kind = "ConfigMap",
            Metadata = new V1ObjectMeta
            {
                Name = "cm-iso",
                NamespaceProperty = "default",
                ResourceVersion = "1",
                Labels = new Dictionary<string, string> { ["app"] = "safe" }
            },
            Data = new Dictionary<string, string> { ["env"] = "prod" }
        };
        informer.ReplaceStore([initialInput], markSynced: true);
        initialInput.Metadata.Labels["app"] = "caller-mutated";
        initialInput.Data["env"] = "caller-mutated";

        Assert.Equal(["prod"], observerAddEnvs);

        // Read paths (TryGet & List) DO skip deep copy when UnsafeDisableDeepCopy = true
        var key = new NamespacedName("default", "cm-iso");
        Assert.True(informer.TryGet(key, out var read1));
        Assert.True(informer.TryGet(key, out var read2));
        Assert.Same(read1, read2);
        Assert.Equal("safe", read1!.Metadata.Labels["app"]);
        Assert.False(read1.Metadata.Labels.ContainsKey("corrupted"));
        Assert.Equal("prod", read1.Data["env"]);

        var indexedList = informer.List(new ListOptions { FieldSelector = "data.env=prod" });
        Assert.Same(read1, Assert.Single(indexedList));

        // 2. ApplyModified + post-mutation caller tamper + in-handler tamper
        var modifiedInput = new V1ConfigMap
        {
            ApiVersion = "v1",
            Kind = "ConfigMap",
            Metadata = new V1ObjectMeta
            {
                Name = "cm-iso",
                NamespaceProperty = "default",
                ResourceVersion = "2",
                Labels = new Dictionary<string, string> { ["app"] = "safe-v2" }
            },
            Data = new Dictionary<string, string> { ["env"] = "staging" }
        };
        informer.ApplyModified(modifiedInput);
        modifiedInput.Data["env"] = "caller-mutated-v2";

        Assert.Equal(["staging"], observerUpdateNewEnvs);
        Assert.True(informer.TryGet(key, out var afterUpdate));
        Assert.Equal("staging", afterUpdate!.Data["env"]);
        Assert.False(afterUpdate.Metadata.Labels.ContainsKey("corrupted"));
        Assert.Empty(informer.List(new ListOptions { FieldSelector = "data.env=prod" }));
        Assert.Single(informer.List(new ListOptions { FieldSelector = "data.env=staging" }));

        // 3. ApplyDeleted isolates handler copies
        var deleteInput = new V1ConfigMap
        {
            ApiVersion = "v1",
            Kind = "ConfigMap",
            Metadata = new V1ObjectMeta { Name = "cm-iso", NamespaceProperty = "default", ResourceVersion = "3" },
            Data = new Dictionary<string, string> { ["env"] = "staging" }
        };
        informer.ApplyDeleted(deleteInput);
        Assert.Equal(["staging"], observerDeleteEnvs);
    }

    [Fact]
    public async Task InformerCache_PaginationPreservesConsistentSnapshotRv_AndDoesNotOverwriteWithEmptyContinuedPageRv()
    {
        // Scenario 1: Consistent snapshot resourceVersion across all continued pages ("910", "910", "910")
        var consistentPage = 0;
        var consistentWatchQuery = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var consistentHandler = new MockApiServerHandler(async (req, _, ct) =>
        {
            if (req.RequestUri!.Query.Contains("watch=true", StringComparison.Ordinal))
            {
                consistentWatchQuery.TrySetResult(req.RequestUri.Query);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return Json("");
            }

            return Interlocked.Increment(ref consistentPage) switch
            {
                1 => Json("""
                    {
                      "apiVersion": "v1",
                      "kind": "ConfigMapList",
                      "metadata": { "resourceVersion": "910", "continue": "c-2" },
                      "items": [{ "apiVersion": "v1", "kind": "ConfigMap", "metadata": { "name": "a", "namespace": "default", "resourceVersion": "901" } }]
                    }
                    """),
                2 => Json("""
                    {
                      "apiVersion": "v1",
                      "kind": "ConfigMapList",
                      "metadata": { "resourceVersion": "910", "continue": "c-3" },
                      "items": [{ "apiVersion": "v1", "kind": "ConfigMap", "metadata": { "name": "b", "namespace": "default", "resourceVersion": "905" } }]
                    }
                    """),
                _ => Json("""
                    {
                      "apiVersion": "v1",
                      "kind": "ConfigMapList",
                      "metadata": { "resourceVersion": "910" },
                      "items": [{ "apiVersion": "v1", "kind": "ConfigMap", "metadata": { "name": "c", "namespace": "default", "resourceVersion": "910" } }]
                    }
                    """)
            };
        });

        using var http1 = new HttpClient(consistentHandler);
        using var cache1 = new InformerCache(http1, new Uri("https://kube.mock"), Scheme.CreateDefault(), new CacheOptions
        {
            ListPageSize = 1,
            SyncPeriod = TimeSpan.Zero
        });
        _ = await cache1.GetInformerAsync<V1ConfigMap>();
        using var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run1 = cache1.StartAsync(cts1.Token);
        Assert.True(await cache1.WaitForCacheSyncAsync(cts1.Token));
        Assert.Contains("resourceVersion=910", await consistentWatchQuery.Task.WaitAsync(cts1.Token));
        await cts1.CancelAsync();
        await run1;

        // Scenario 2: Page 1 provides snapshot resourceVersion ("920"), while Page 2 omits it and Page 3 returns ""
        var missingRvPage = 0;
        var missingRvWatchQuery = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var missingRvHandler = new MockApiServerHandler(async (req, _, ct) =>
        {
            if (req.RequestUri!.Query.Contains("watch=true", StringComparison.Ordinal))
            {
                missingRvWatchQuery.TrySetResult(req.RequestUri.Query);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return Json("");
            }

            return Interlocked.Increment(ref missingRvPage) switch
            {
                1 => Json("""
                    {
                      "apiVersion": "v1",
                      "kind": "ConfigMapList",
                      "metadata": { "resourceVersion": "920", "continue": "m-2" },
                      "items": [{ "apiVersion": "v1", "kind": "ConfigMap", "metadata": { "name": "p1", "namespace": "default", "resourceVersion": "918" } }]
                    }
                    """),
                2 => Json("""
                    {
                      "apiVersion": "v1",
                      "kind": "ConfigMapList",
                      "metadata": { "continue": "m-3" },
                      "items": [{ "apiVersion": "v1", "kind": "ConfigMap", "metadata": { "name": "p2", "namespace": "default", "resourceVersion": "919" } }]
                    }
                    """),
                _ => Json("""
                    {
                      "apiVersion": "v1",
                      "kind": "ConfigMapList",
                      "metadata": { "resourceVersion": "" },
                      "items": [{ "apiVersion": "v1", "kind": "ConfigMap", "metadata": { "name": "p3", "namespace": "default", "resourceVersion": "920" } }]
                    }
                    """)
            };
        });

        using var http2 = new HttpClient(missingRvHandler);
        using var cache2 = new InformerCache(http2, new Uri("https://kube.mock"), Scheme.CreateDefault(), new CacheOptions
        {
            ListPageSize = 1,
            SyncPeriod = TimeSpan.Zero
        });
        _ = await cache2.GetInformerAsync<V1ConfigMap>();
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run2 = cache2.StartAsync(cts2.Token);
        Assert.True(await cache2.WaitForCacheSyncAsync(cts2.Token));
        Assert.Equal(3, (await cache2.ListAsync<V1ConfigMap>(cancellationToken: cts2.Token)).Count);
        Assert.Contains("resourceVersion=920", await missingRvWatchQuery.Task.WaitAsync(cts2.Token));
        await cts2.CancelAsync();
        await run2;

        // Scenario 3: Page 1 establishes snapshot RV "930", Page 2 supplies different RV "945", Page 3 omits RV -> preserves "930"
        var mixedRvPage = 0;
        var mixedRvWatchQuery = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var mixedRvHandler = new MockApiServerHandler(async (req, _, ct) =>
        {
            if (req.RequestUri!.Query.Contains("watch=true", StringComparison.Ordinal))
            {
                mixedRvWatchQuery.TrySetResult(req.RequestUri.Query);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return Json("");
            }

            return Interlocked.Increment(ref mixedRvPage) switch
            {
                1 => Json("""
                    {
                      "apiVersion": "v1",
                      "kind": "ConfigMapList",
                      "metadata": { "resourceVersion": "930", "continue": "mx-2" },
                      "items": [{ "apiVersion": "v1", "kind": "ConfigMap", "metadata": { "name": "m1", "namespace": "default", "resourceVersion": "929" } }]
                    }
                    """),
                2 => Json("""
                    {
                      "apiVersion": "v1",
                      "kind": "ConfigMapList",
                      "metadata": { "resourceVersion": "945", "continue": "mx-3" },
                      "items": [{ "apiVersion": "v1", "kind": "ConfigMap", "metadata": { "name": "m2", "namespace": "default", "resourceVersion": "930" } }]
                    }
                    """),
                _ => Json("""
                    {
                      "apiVersion": "v1",
                      "kind": "ConfigMapList",
                      "metadata": {},
                      "items": [{ "apiVersion": "v1", "kind": "ConfigMap", "metadata": { "name": "m3", "namespace": "default", "resourceVersion": "930" } }]
                    }
                    """)
            };
        });

        using var http3 = new HttpClient(mixedRvHandler);
        using var cache3 = new InformerCache(http3, new Uri("https://kube.mock"), Scheme.CreateDefault(), new CacheOptions
        {
            ListPageSize = 1,
            SyncPeriod = TimeSpan.Zero
        });
        _ = await cache3.GetInformerAsync<V1ConfigMap>();
        using var cts3 = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run3 = cache3.StartAsync(cts3.Token);
        Assert.True(await cache3.WaitForCacheSyncAsync(cts3.Token));
        Assert.Equal(3, (await cache3.ListAsync<V1ConfigMap>(cancellationToken: cts3.Token)).Count);
        Assert.Contains("resourceVersion=930", await mixedRvWatchQuery.Task.WaitAsync(cts3.Token));
        await cts3.CancelAsync();
        await run3;
    }

    [Fact]
    public async Task InformerCache_ByObjectDefaultingPrecedence_MatchesUpstreamAndRejectsClusterScopedNamespaces()
    {
        // 1. Cluster-scoped resource with non-null ByObject.Namespaces MUST throw ArgumentException immediately
        using var dummyHttp = new HttpClient(new MockApiServerHandler((_, _, _) => Task.FromResult(Json("{}"))));
        var clusterErr = Assert.Throws<CacheConfigurationException>(() => new InformerCache(
            dummyHttp,
            new Uri("https://kube.mock"),
            Scheme.CreateDefault(),
            new CacheOptions
            {
                ByObject = new Dictionary<Type, CacheObjectOptions>
                {
                    [typeof(V1Namespace)] = new()
                    {
                        Namespaces = new Dictionary<string, CacheNamespaceConfig> { ["default"] = new() }
                    }
                }
            }));
        Assert.Contains("V1Namespace", clusterErr.Message, StringComparison.Ordinal);

        // 2. Verify full defaulting precedence:
        //    - Pod: ByObject.Namespaces has "ns-a" (inherits DefaultNamespaces["ns-a"]), "ns-b" (inherits DefaultLabelSelector),
        //           "ns-override" (uses nsCfg.LabelSelector) when ByObject.LabelSelector is null
        //    - ConfigMap: ByObject.Namespaces = empty dict -> overrides DefaultNamespaces and watches cluster-wide AllNamespaces
        using var handler = new MockApiServerHandler(async (req, _, ct) =>
        {
            if (req.RequestUri!.Query.Contains("watch=true", StringComparison.Ordinal))
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return Json("");
            }

            return Json("""{"apiVersion":"v1","kind":"List","metadata":{"resourceVersion":"1"},"items":[]}""");
        });

        using var http = new HttpClient(handler);
        using var cache = new InformerCache(
            http,
            new Uri("https://kube.mock"),
            Scheme.CreateDefault(),
            new CacheOptions
            {
                ListPageSize = 0,
                SyncPeriod = TimeSpan.Zero,
                DefaultLabelSelector = "from=global",
                DefaultFieldSelector = "field=global",
                DefaultNamespaces = new Dictionary<string, CacheNamespaceConfig>
                {
                    ["ns-a"] = new() { LabelSelector = "from=default-ns-a", FieldSelector = "field=default-ns-a" }
                },
                ByObject = new Dictionary<Type, CacheObjectOptions>
                {
                    [typeof(V1Pod)] = new()
                    {
                        Namespaces = new Dictionary<string, CacheNamespaceConfig>
                        {
                            ["ns-a"] = new(),
                            ["ns-b"] = new(),
                            ["ns-override"] = new() { LabelSelector = "from=pod-ns-override" }
                        }
                    },
                    [typeof(V1ConfigMap)] = new()
                    {
                        Namespaces = new Dictionary<string, CacheNamespaceConfig>(),
                        LabelSelector = "from=cm-by-object"
                    }
                }
            });

        _ = await cache.GetInformerAsync<V1Pod>();
        _ = await cache.GetInformerAsync<V1ConfigMap>();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runTask = cache.StartAsync(cts.Token);
        Assert.True(await cache.WaitForCacheSyncAsync(cts.Token));

        var listCalls = handler.Calls.Where(c => !c.Uri.Query.Contains("watch=true", StringComparison.Ordinal)).ToArray();

        var podNsA = Assert.Single(listCalls, c => c.Uri.AbsolutePath == "/api/v1/namespaces/ns-a/pods");
        Assert.Contains("labelSelector=from=default-ns-a", Uri.UnescapeDataString(podNsA.Uri.Query));
        Assert.Contains("fieldSelector=field=default-ns-a", Uri.UnescapeDataString(podNsA.Uri.Query));

        var podNsB = Assert.Single(listCalls, c => c.Uri.AbsolutePath == "/api/v1/namespaces/ns-b/pods");
        Assert.Contains("labelSelector=from=global", Uri.UnescapeDataString(podNsB.Uri.Query));
        Assert.Contains("fieldSelector=field=global", Uri.UnescapeDataString(podNsB.Uri.Query));

        var podNsOverride = Assert.Single(listCalls, c => c.Uri.AbsolutePath == "/api/v1/namespaces/ns-override/pods");
        Assert.Contains("labelSelector=from=pod-ns-override", Uri.UnescapeDataString(podNsOverride.Uri.Query));
        Assert.Contains("fieldSelector=field=global", Uri.UnescapeDataString(podNsOverride.Uri.Query));

        var cmAllNs = Assert.Single(listCalls, c => c.Uri.AbsolutePath == "/api/v1/configmaps");
        Assert.Contains("labelSelector=from=cm-by-object", Uri.UnescapeDataString(cmAllNs.Uri.Query));
        Assert.Contains("fieldSelector=field=global", Uri.UnescapeDataString(cmAllNs.Uri.Query));

        await cts.CancelAsync();
        await runTask;
    }

    [Fact]
    public async Task KubeEventRecorder_IsolatesSpamBucketsByEventType_AndAggregates14SimilarMessagesByReason()
    {
        var fakeTime = new ManualTimeProvider(new DateTimeOffset(2026, 9, 10, 0, 0, 0, TimeSpan.Zero));
        var scheme = TestSchemeFactory.Create();
        var fakeClient = InMemoryFakeClient.Builder().WithScheme(scheme).Build();

        // Part 1: Normal burst exhaustion MUST NOT starve Warning events on the same involvedObject
        using (var typeIsolatedRecorder = new KubeEventRecorder(fakeClient, "iso-ctrl", new EventRecorderOptions
        {
            Burst = 2,
            Qps = 0.0,
            AggregationWindow = TimeSpan.FromMinutes(10),
            TimeProvider = fakeTime
        }))
        {
            var widget = new WidgetV1
            {
                Metadata = new V1ObjectMeta { Name = "w-spam-type", NamespaceProperty = "default", Uid = "uid-st" }
            };

            await typeIsolatedRecorder.EventAsync(widget, EventType.Normal, "Progressing", "step 1");
            await typeIsolatedRecorder.EventAsync(widget, EventType.Normal, "Progressing", "step 2");
            // 3rd Normal event exceeds Normal burst (2) and is dropped
            await typeIsolatedRecorder.EventAsync(widget, EventType.Normal, "Progressing", "step 3");

            // Warning has its own independent Burst = 2 bucket and MUST succeed!
            await typeIsolatedRecorder.EventAsync(widget, EventType.Warning, "Degraded", "replica unhealthy");

            var part1Events = await fakeClient.ListAsync<Corev1Event>(new ListOptions { Namespace = "default" });
            Assert.Equal(2, part1Events.Count(e => e.Type == EventType.Normal));
            var warningEv = Assert.Single(part1Events, e => e.Type == EventType.Warning);
            Assert.Equal("replica unhealthy", warningEv.Message);
        }

        // Part 2: 14 distinct messages sharing one (source, involvedObject, eventType, reason) aggregate at MaxSimilarEvents = 10
        var aggClient = InMemoryFakeClient.Builder().WithScheme(scheme).Build();
        using var aggRecorder = new KubeEventRecorder(aggClient, "agg-ctrl", new EventRecorderOptions
        {
            Burst = 30,
            Qps = 1.0,
            AggregationWindow = TimeSpan.FromMinutes(10),
            MaxSimilarEvents = 10,
            TimeProvider = fakeTime
        });

        var target = new WidgetV1
        {
            Metadata = new V1ObjectMeta { Name = "w-similar", NamespaceProperty = "default", Uid = "uid-sim" }
        };

        for (var i = 1; i <= 14; i++)
        {
            fakeTime.Advance(TimeSpan.FromSeconds(1));
            await aggRecorder.EventAsync(target, EventType.Warning, "FailedMount", $"MountVolume.SetUp failed for vol-{i}");
        }

        var storedEvents = await aggClient.ListAsync<Corev1Event>(new ListOptions { Namespace = "default" });
        // 9 individual events (vol-1..vol-9) + 1 combined event (vol-10..vol-14 with Count == 5) = 10 total events!
        Assert.Equal(10, storedEvents.Count);

        var combinedEvent = Assert.Single(
            storedEvents,
            e => e.Message.StartsWith(KubeEventRecorder.CombinedSimilarEventsPrefix, StringComparison.Ordinal));
        Assert.Equal(5, combinedEvent.Count);
        Assert.Equal("(combined from similar events): MountVolume.SetUp failed for vol-14", combinedEvent.Message);

        var individualEvents = storedEvents
            .Where(e => !e.Message.StartsWith(KubeEventRecorder.CombinedSimilarEventsPrefix, StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(9, individualEvents.Length);
        Assert.All(individualEvents, e => Assert.Equal(1, e.Count));

        // Emitting one of the first 9 messages again increments its individual count without creating an 11th event
        fakeTime.Advance(TimeSpan.FromSeconds(1));
        await aggRecorder.EventAsync(target, EventType.Warning, "FailedMount", "MountVolume.SetUp failed for vol-1");
        var afterRepeatFirst = await aggClient.ListAsync<Corev1Event>(new ListOptions { Namespace = "default" });
        Assert.Equal(10, afterRepeatFirst.Count);
        Assert.Equal(2, Assert.Single(afterRepeatFirst, e => e.Message == "MountVolume.SetUp failed for vol-1").Count);
    }

    [Fact]
    public async Task KubeEventRecorder_BoundedQueueDropsOverflowWithoutBlocking_DrainsOnFlush_AndDisposesCleanly()
    {
        Assert.Equal(1000, new EventRecorderOptions().MaxQueuedEvents);

        var scheme = TestSchemeFactory.Create();
        var createStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowCreateFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayedClient = new DelayedEventClient(
            InMemoryFakeClient.Builder().WithScheme(scheme).Build(),
            createStarted,
            allowCreateFinish);

        using var recorder = new KubeEventRecorder(delayedClient, "bounded-ctrl", new EventRecorderOptions
        {
            Burst = 0,
            AggregationWindow = TimeSpan.Zero,
            MaxQueuedEvents = 8
        });

        var widget = new WidgetV1
        {
            Metadata = new V1ObjectMeta { Name = "w-bounded", NamespaceProperty = "default", Uid = "uid-b" }
        };

        // First event enters the single delivery worker and blocks on CreateAsync
        recorder.Event(widget, EventType.Normal, "Progress", "ev-0");
        await createStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Enqueue 40 more events synchronously while worker is blocked: 8 fit in the bounded channel, 32 are dropped without blocking
        for (var i = 1; i <= 40; i++)
        {
            recorder.Event(widget, EventType.Normal, "Progress", $"ev-{i}");
        }

        allowCreateFinish.TrySetResult();
        await recorder.FlushAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        var recorded = await delayedClient.Inner.ListAsync<Corev1Event>(new ListOptions { Namespace = "default" });
        Assert.Equal(9, recorded.Count); // 1 in-flight + 8 queued capacity
        Assert.Equal(
            Enumerable.Range(0, 9).Select(i => $"ev-{i}").ToArray(),
            recorded.Select(e => e.Message).OrderBy(m => m, StringComparer.Ordinal).ToArray());

        // After Dispose(), further Event submissions are safely ignored and EventAsync throws ObjectDisposedException
        recorder.Dispose();
        recorder.Event(widget, EventType.Normal, "AfterDispose", "ignored");
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            recorder.EventAsync(widget, EventType.Normal, "AfterDispose", "throws"));
        Assert.Equal(9, (await delayedClient.Inner.ListAsync<Corev1Event>(new ListOptions { Namespace = "default" })).Count);
    }

    [Fact]
    public async Task InformerCache_UnregisteredTypedInformer_AdvancesResourceVersionOnBookmarkEvents_SingleAndMultiNamespace()
    {
        // Empty Scheme -> V1ConfigMap has NO registered factory and is resolved dynamically via DynamicRestMapper (/api/v1)
        var emptyScheme = new Scheme();

        // 1. Single-scope watch: BOOKMARK event advances resourceVersion from "100" to "142" across watch reconnects without relisting
        var singleListCalls = 0;
        var singleWatchQueries = new ConcurrentQueue<string>();
        var singleSecondWatchConnected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var singleHandler = new MockApiServerHandler(async (req, _, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var query = req.RequestUri.Query;

            if (path == "/api/v1")
            {
                return Json("""
                    {
                      "kind": "APIResourceList",
                      "apiVersion": "v1",
                      "groupVersion": "v1",
                      "resources": [
                        { "name": "configmaps", "namespaced": true, "kind": "ConfigMap", "verbs": ["get","list","watch"] }
                      ]
                    }
                    """);
            }

            if (path == "/api/v1/configmaps" && !query.Contains("watch=true", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref singleListCalls);
                return Json("""
                    {
                      "apiVersion": "v1",
                      "kind": "ConfigMapList",
                      "metadata": { "resourceVersion": "100" },
                      "items": [
                        { "apiVersion": "v1", "kind": "ConfigMap", "metadata": { "name": "cm-bm", "namespace": "default", "resourceVersion": "100" } }
                      ]
                    }
                    """);
            }

            if (path == "/api/v1/configmaps" && query.Contains("watch=true", StringComparison.Ordinal))
            {
                singleWatchQueries.Enqueue(query);
                if (singleWatchQueries.Count == 1)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"type":"BOOKMARK","object":{"apiVersion":"v1","kind":"ConfigMap","metadata":{"resourceVersion":"142"}}}""" + "\n",
                            Encoding.UTF8,
                            "application/json")
                    };
                }

                singleSecondWatchConnected.TrySetResult(query);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return Json("");
            }

            throw new InvalidOperationException($"Unexpected request: {req.RequestUri}");
        });

        using var singleHttp = new HttpClient(singleHandler);
        using var singleCache = new InformerCache(
            singleHttp,
            new Uri("https://kube.mock"),
            emptyScheme,
            new CacheOptions { SyncPeriod = TimeSpan.Zero });

        _ = await singleCache.GetInformerAsync<V1ConfigMap>();
        using var singleCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var singleRun = singleCache.StartAsync(singleCts.Token);

        var secondQuery = await singleSecondWatchConnected.Task.WaitAsync(singleCts.Token);
        Assert.Contains("resourceVersion=142", secondQuery);
        Assert.Equal(1, singleListCalls);
        Assert.Single(await singleCache.ListAsync<V1ConfigMap>(cancellationToken: singleCts.Token));

        await singleCts.CancelAsync();
        await singleRun;

        // 2. Multi-namespace watch: BOOKMARK event on ns-a advances ns-a's per-namespace resourceVersion cleanly without NRE or factory call
        var nsAWatchQueries = new ConcurrentQueue<string>();
        var nsASecondWatchConnected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var multiHandler = new MockApiServerHandler(async (req, _, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var query = req.RequestUri.Query;

            if (path == "/api/v1")
            {
                return Json("""
                    {
                      "kind": "APIResourceList",
                      "apiVersion": "v1",
                      "groupVersion": "v1",
                      "resources": [
                        { "name": "configmaps", "namespaced": true, "kind": "ConfigMap", "verbs": ["get","list","watch"] }
                      ]
                    }
                    """);
            }

            if (path == "/api/v1/namespaces/ns-a/configmaps")
            {
                if (!query.Contains("watch=true", StringComparison.Ordinal))
                {
                    return Json("""{"apiVersion":"v1","kind":"ConfigMapList","metadata":{"resourceVersion":"200"},"items":[]}""");
                }

                nsAWatchQueries.Enqueue(query);
                if (nsAWatchQueries.Count == 1)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"type":"BOOKMARK","object":{"apiVersion":"v1","kind":"ConfigMap","metadata":{"resourceVersion":"255"}}}""" + "\n",
                            Encoding.UTF8,
                            "application/json")
                    };
                }

                nsASecondWatchConnected.TrySetResult(query);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return Json("");
            }

            if (path == "/api/v1/namespaces/ns-b/configmaps")
            {
                if (!query.Contains("watch=true", StringComparison.Ordinal))
                {
                    return Json("""{"apiVersion":"v1","kind":"ConfigMapList","metadata":{"resourceVersion":"300"},"items":[]}""");
                }

                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return Json("");
            }

            throw new InvalidOperationException($"Unexpected multi-ns request: {req.RequestUri}");
        });

        using var multiHttp = new HttpClient(multiHandler);
        using var multiCache = new InformerCache(
            multiHttp,
            new Uri("https://kube.mock"),
            emptyScheme,
            new CacheOptions
            {
                SyncPeriod = TimeSpan.Zero,
                DefaultNamespaces = new Dictionary<string, CacheNamespaceConfig>
                {
                    ["ns-a"] = new(),
                    ["ns-b"] = new()
                }
            });

        _ = await multiCache.GetInformerAsync<V1ConfigMap>();
        using var multiCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var multiRun = multiCache.StartAsync(multiCts.Token);

        var nsAReconnectQuery = await nsASecondWatchConnected.Task.WaitAsync(multiCts.Token);
        Assert.Contains("resourceVersion=255", nsAReconnectQuery);

        await multiCts.CancelAsync();
        await multiRun;
    }

    [Fact]
    public async Task DynamicRestMapper_PropagatesForbiddenServerErrorAndCancellation_OnRepeatedCallsWithoutFallbackGuessing()
    {
        var fakeTime = new ManualTimeProvider(new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero));
        var customGvk = new GroupVersionKind("ops.example.io", "v1", "Policy");

        // 1. 403 Forbidden on /apis MUST throw on both 1st and immediate 2nd call (never throttled into a guessed plural call!)
        using (var forbiddenHandler = new MockApiServerHandler((req, _, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/apis")
            {
                return Task.FromResult(Json(
                    """{"apiVersion":"v1","kind":"Status","status":"Failure","reason":"Forbidden","code":403,"message":"forbidden"}""",
                    HttpStatusCode.Forbidden));
            }

            throw new InvalidOperationException($"Client must NOT fabricate guessed plural request on 403: {req.RequestUri}");
        }))
        {
            using var http = new HttpClient(forbiddenHandler);
            using var transport = new KubeHttpTransport(http, new Uri("https://kube.mock"), new KubeTransportOptions { Qps = 0, TimeProvider = fakeTime });
            var mapper = new DynamicRestMapper(transport, minRefreshInterval: TimeSpan.FromSeconds(60), timeProvider: fakeTime);
            using var client = new KubernetesApiClient(transport, new Scheme(), mapper);

            var err1 = await Assert.ThrowsAsync<KubeApiException>(() => client.ListAsync(customGvk));
            var err2 = await Assert.ThrowsAsync<KubeApiException>(() => client.ListAsync(customGvk));
            Assert.Equal(HttpStatusCode.Forbidden, err1.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, err2.StatusCode);
            Assert.Equal(2, forbiddenHandler.Calls.Count);
            Assert.All(forbiddenHandler.Calls, c => Assert.Equal("/apis", c.Uri.AbsolutePath));
        }

        // 2. 500 InternalServerError on /apis/{group}/{version} (and /api/v1) MUST throw on both 1st and immediate 2nd call
        using (var serverErrHandler = new MockApiServerHandler((req, _, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/apis")
            {
                return Task.FromResult(Json("""
                    {
                      "kind": "APIGroupList",
                      "apiVersion": "v1",
                      "groups": [{ "name": "ops.example.io", "versions": [{ "groupVersion": "ops.example.io/v1", "version": "v1" }] }]
                    }
                    """));
            }

            if (path is "/apis/ops.example.io/v1" or "/api/v1")
            {
                return Task.FromResult(Json(
                    """{"apiVersion":"v1","kind":"Status","status":"Failure","reason":"InternalError","code":500,"message":"apiserver error"}""",
                    HttpStatusCode.InternalServerError));
            }

            throw new InvalidOperationException($"Client must NOT fabricate guessed plural request on 500: {req.RequestUri}");
        }))
        {
            using var http = new HttpClient(serverErrHandler);
            using var transport = new KubeHttpTransport(http, new Uri("https://kube.mock"), new KubeTransportOptions { Qps = 0, TimeProvider = fakeTime });
            var mapper = new DynamicRestMapper(transport, minRefreshInterval: TimeSpan.FromSeconds(60), timeProvider: fakeTime);
            using var client = new KubernetesApiClient(transport, new Scheme(), mapper);

            var gvErr1 = await Assert.ThrowsAsync<KubeApiException>(() => client.ListAsync(customGvk));
            var gvErr2 = await Assert.ThrowsAsync<KubeApiException>(() => client.ListAsync(customGvk));
            Assert.Equal(HttpStatusCode.InternalServerError, gvErr1.StatusCode);
            Assert.Equal(HttpStatusCode.InternalServerError, gvErr2.StatusCode);

            var coreErr1 = await Assert.ThrowsAsync<KubeApiException>(() => client.ListAsync<V1ConfigMap>());
            var coreErr2 = await Assert.ThrowsAsync<KubeApiException>(() => client.ListAsync<V1ConfigMap>());
            Assert.Equal(HttpStatusCode.InternalServerError, coreErr1.StatusCode);
            Assert.Equal(HttpStatusCode.InternalServerError, coreErr2.StatusCode);
        }

        // 3. OperationCanceledException during discovery MUST NOT commit refresh timestamps:
        //    cancelled calls throw OperationCanceledException, and an immediate uncancelled follow-up succeeds!
        var failWithCancel = true;
        using (var cancelHandler = new MockApiServerHandler(async (req, _, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/apis")
            {
                if (failWithCancel)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }

                return Json("""
                    {
                      "kind": "APIGroupList",
                      "apiVersion": "v1",
                      "groups": [{ "name": "ops.example.io", "versions": [{ "groupVersion": "ops.example.io/v1", "version": "v1" }] }]
                    }
                    """);
            }

            if (path == "/apis/ops.example.io/v1")
            {
                return Json("""
                    {
                      "kind": "APIResourceList",
                      "apiVersion": "v1",
                      "groupVersion": "ops.example.io/v1",
                      "resources": [{ "name": "custompolicies", "namespaced": true, "kind": "Policy", "verbs": ["get","list"] }]
                    }
                    """);
            }

            throw new InvalidOperationException($"Unexpected path: {path}");
        }))
        {
            using var http = new HttpClient(cancelHandler);
            using var transport = new KubeHttpTransport(http, new Uri("https://kube.mock"), new KubeTransportOptions { Qps = 0, TimeProvider = fakeTime });
            var mapper = new DynamicRestMapper(transport, minRefreshInterval: TimeSpan.FromSeconds(60), timeProvider: fakeTime);

            using var cts1 = new CancellationTokenSource();
            var inFlight1 = mapper.TryMapAsync(customGvk, cts1.Token).AsTask();
            await cts1.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inFlight1);

            using var cts2 = new CancellationTokenSource();
            await cts2.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => mapper.TryMapAsync(customGvk, cts2.Token).AsTask());

            // Immediate uncancelled call (0ms elapsed in fakeTime) MUST discover custompolicies rather than being throttled
            failWithCancel = false;
            var mapped = await mapper.TryMapAsync(customGvk);
            Assert.NotNull(mapped);
            Assert.Equal("custompolicies", mapped.Value.Gvr.Resource);
        }
    }

    [Fact]
    public async Task InformerCache_And_Manager_FailFastOnDynamicallyDiscoveredClusterScopedByObjectNamespaces()
    {
        static HttpResponseMessage CoreDiscoveryResponse(HttpRequestMessage req)
        {
            if (req.RequestUri!.AbsolutePath == "/api/v1")
            {
                return Json("""
                    {
                      "kind": "APIResourceList",
                      "apiVersion": "v1",
                      "groupVersion": "v1",
                      "resources": [
                        { "name": "namespaces", "namespaced": false, "kind": "Namespace", "verbs": ["get","list","watch"] },
                        { "name": "configmaps", "namespaced": true, "kind": "ConfigMap", "verbs": ["get","list","watch"] }
                      ]
                    }
                    """);
            }

            throw new InvalidOperationException($"Cluster-scoped misconfiguration must fail before listing/watching: {req.RequestUri}");
        }

        CacheOptions CreateMisconfiguredOptions() => new()
        {
            // Keep default 10-hour SyncPeriod to verify resync loop cleanup does not hang on early fault
            ByObject = new Dictionary<Type, CacheObjectOptions>
            {
                [typeof(V1Namespace)] = new()
                {
                    Namespaces = new Dictionary<string, CacheNamespaceConfig> { ["default"] = new() }
                }
            }
        };

        // 1. InformerCache.WaitForCacheSyncAsync & StartAsync fail fast without backoff retries
        using (var handler1 = new MockApiServerHandler((req, _, _) => Task.FromResult(CoreDiscoveryResponse(req))))
        {
            using var http1 = new HttpClient(handler1);
            using var cache1 = new InformerCache(http1, new Uri("https://kube.mock"), new Scheme(), CreateMisconfiguredOptions());
            _ = await cache1.GetInformerAsync<V1Namespace>();

            using var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var startTask1 = cache1.StartAsync(cts1.Token);

            var syncEx = await Assert.ThrowsAsync<CacheConfigurationException>(() => cache1.WaitForCacheSyncAsync(cts1.Token));
            Assert.Contains("V1Namespace", syncEx.Message, StringComparison.Ordinal);

            var startEx = await Assert.ThrowsAsync<CacheConfigurationException>(() => startTask1);
            Assert.Contains("V1Namespace", startEx.Message, StringComparison.Ordinal);
            Assert.Single(handler1.Calls);
        }

        // 2. InformerCache.GetAsync<V1Namespace> fails fast immediately when lazily starting the informer
        using (var handler2 = new MockApiServerHandler((req, _, _) => Task.FromResult(CoreDiscoveryResponse(req))))
        {
            using var http2 = new HttpClient(handler2);
            using var cache2 = new InformerCache(http2, new Uri("https://kube.mock"), new Scheme(), CreateMisconfiguredOptions());

            using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var startTask2 = cache2.StartAsync(cts2.Token);

            var getEx = await Assert.ThrowsAsync<CacheConfigurationException>(() =>
                cache2.GetAsync<V1Namespace>(new NamespacedName("", "default"), cts2.Token));
            Assert.Contains("V1Namespace", getEx.Message, StringComparison.Ordinal);

            await Assert.ThrowsAsync<CacheConfigurationException>(() => cache2.WaitForCacheSyncAsync(cts2.Token));
            await Assert.ThrowsAsync<CacheConfigurationException>(() => startTask2);
            Assert.Single(handler2.Calls);
        }

        // A blocked sibling must see the same failure even if it was the only informer at sync time.
        var listing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseList = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var http = new HttpClient(new MockApiServerHandler(async (request, _, token) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/configmaps")
            {
                listing.SetResult();
                await releaseList.Task;
                token.ThrowIfCancellationRequested();
            }
            return CoreDiscoveryResponse(request);
        })))
        using (var cache = new InformerCache(http, new Uri("https://kube.mock"), new Scheme(), CreateMisconfiguredOptions()))
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            var handle = await cache.GetInformerAsync<V1ConfigMap>();
            var directSync = handle.WaitForSyncAsync();
            var start = cache.StartAsync(timeout.Token);
            await listing.Task.WaitAsync(timeout.Token);
            var sync = cache.WaitForCacheSyncAsync();
            var list = cache.ListAsync<V1ConfigMap>();
            var get = cache.GetAsync<V1ConfigMap>(new NamespacedName("ns", "cm"));
            var informer = cache.GetInformerAsync<V1ConfigMap>();
            var invalid = cache.GetInformerAsync<V1Namespace>();
            CacheConfigurationException cause;
            try
            {
                cause = await Assert.ThrowsAsync<CacheConfigurationException>(() => invalid.WaitAsync(timeout.Token));
                foreach (var pending in new Task[] { directSync, handle.WaitForSyncAsync(), sync, list, get, informer,
                    cache.WaitForCacheSyncAsync(), cache.ListAsync<V1ConfigMap>(), cache.GetInformerAsync<V1Secret>() })
                {
                    Assert.Same(cause, await Assert.ThrowsAsync<CacheConfigurationException>(() => pending.WaitAsync(timeout.Token)));
                }
                Assert.False(start.IsCompleted);
            }
            finally
            {
                releaseList.TrySetResult();
            }
            Assert.Same(cause, await Assert.ThrowsAsync<CacheConfigurationException>(() => start.WaitAsync(timeout.Token)));
        }

        // Initial sync success must not mask a later terminal failure of another informer.
        using (var http = new HttpClient(new MockApiServerHandler(async (request, _, token) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/configmaps")
            {
                if (request.RequestUri.Query.Contains("watch=true", StringComparison.Ordinal))
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return Json("""{"metadata":{"resourceVersion":"1"},"items":[]}""");
            }
            return CoreDiscoveryResponse(request);
        })))
        using (var cache = new InformerCache(http, new Uri("https://kube.mock"), new Scheme(), CreateMisconfiguredOptions()))
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            var handle = await cache.GetInformerAsync<V1ConfigMap>();
            var start = cache.StartAsync(timeout.Token);
            Assert.True(await handle.WaitForSyncAsync(timeout.Token));
            var cause = await Assert.ThrowsAsync<CacheConfigurationException>(() =>
                cache.GetInformerAsync<V1Namespace>(timeout.Token));
            Assert.Same(cause, await Assert.ThrowsAsync<CacheConfigurationException>(() => start));
            Assert.Same(cause, await Assert.ThrowsAsync<CacheConfigurationException>(() => handle.WaitForSyncAsync()));
            Assert.False(handle.HasSynced);
            Assert.Same(cause, Assert.Throws<CacheConfigurationException>(() => handle.TryGet(new("ns", "cm"), out _)));
            Assert.Same(cause, Assert.Throws<CacheConfigurationException>(() => handle.List()));
            Assert.Same(cause, await Assert.ThrowsAsync<CacheConfigurationException>(() => cache.ListAsync<V1ConfigMap>()));
        }

        // 3. Manager.StartAsync fails fast with ArgumentException instead of retrying until CacheSyncTimeout
        using (var handler3 = new MockApiServerHandler((req, _, _) => Task.FromResult(CoreDiscoveryResponse(req))))
        {
            using var http3 = new HttpClient(handler3);
            using var transport3 = new KubeHttpTransport(http3, new Uri("https://kube.mock"));
            var emptyScheme = new Scheme();
            var mapper3 = new DynamicRestMapper(transport3);
            using var directClient3 = new KubernetesApiClient(transport3, emptyScheme, mapper3);
            using var cache3 = new InformerCache(transport3, emptyScheme, CreateMisconfiguredOptions(), restMapper: mapper3);

            await using var manager = Ctrl.NewManager(options: new ManagerOptions
            {
                Scheme = emptyScheme,
                Client = directClient3,
                Cache = cache3,
                RestMapper = mapper3,
                CacheSyncTimeout = TimeSpan.FromMinutes(2)
            });

            Ctrl.NewControllerManagedBy(manager)
                .Named("ns-misconfigured-ctrl")
                .For<V1Namespace>()
                .Complete(new ReconcileFunc((_, _) => Task.FromResult(ReconcileResult.Empty)));

            using var cts3 = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var mgrEx = await Assert.ThrowsAsync<CacheConfigurationException>(() => manager.StartAsync(cts3.Token));
            Assert.Contains("V1Namespace", mgrEx.Message, StringComparison.Ordinal);
            Assert.Single(handler3.Calls);
        }
    }

    [Fact]
    public async Task DynamicRestMapper_PurgesRemovedResourcesAndStaleGroupVersionsAtomicallyOnRefresh()
    {
        var fakeTime = new ManualTimeProvider(new DateTimeOffset(2026, 10, 5, 0, 0, 0, TimeSpan.Zero));
        var phase = 1;

        using var handler = new MockApiServerHandler((req, _, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/apis")
            {
                var groupsJson = phase < 4
                    ? """
                      {
                        "kind": "APIGroupList",
                        "apiVersion": "v1",
                        "groups": [
                          {
                            "name": "infra.example.io",
                            "versions": [{ "groupVersion": "infra.example.io/v1", "version": "v1" }]
                          },
                          {
                            "name": "legacy.example.io",
                            "versions": [{ "groupVersion": "legacy.example.io/v1alpha1", "version": "v1alpha1" }]
                          }
                        ]
                      }
                      """
                    : """
                      {
                        "kind": "APIGroupList",
                        "apiVersion": "v1",
                        "groups": [
                          {
                            "name": "fresh.example.io",
                            "versions": [{ "groupVersion": "fresh.example.io/v1", "version": "v1" }]
                          }
                        ]
                      }
                      """;
                return Task.FromResult(Json(groupsJson));
            }

            if (path == "/apis/infra.example.io/v1")
            {
                return phase switch
                {
                    1 => Task.FromResult(Json("""
                        {
                          "kind": "APIResourceList",
                          "apiVersion": "v1",
                          "groupVersion": "infra.example.io/v1",
                          "resources": [
                            { "name": "clusterdatabases", "namespaced": false, "kind": "ClusterDatabase", "verbs": ["get","list"] },
                            { "name": "rediscaches", "namespaced": true, "kind": "Redis", "verbs": ["get","list"] }
                          ]
                        }
                        """)),
                    2 => Task.FromResult(Json("""
                        {
                          "kind": "APIResourceList",
                          "apiVersion": "v1",
                          "groupVersion": "infra.example.io/v1",
                          "resources": [
                            { "name": "clusterdatabases", "namespaced": false, "kind": "ClusterDatabase", "verbs": ["get","list"] },
                            { "name": "memcachedclusters", "namespaced": true, "kind": "Memcached", "verbs": ["get","list"] }
                          ]
                        }
                        """)),
                    _ => Task.FromResult(Json("""{"kind":"Status","code":404,"reason":"NotFound"}""", HttpStatusCode.NotFound))
                };
            }

            if (path == "/apis/legacy.example.io/v1alpha1")
            {
                return Task.FromResult(Json("""
                    {
                      "kind": "APIResourceList",
                      "apiVersion": "v1",
                      "groupVersion": "legacy.example.io/v1alpha1",
                      "resources": [
                        { "name": "legacyjobs", "namespaced": true, "kind": "LegacyJob", "verbs": ["get","list"] }
                      ]
                    }
                    """));
            }

            if (path == "/apis/fresh.example.io/v1")
            {
                return Task.FromResult(Json("""
                    {
                      "kind": "APIResourceList",
                      "apiVersion": "v1",
                      "groupVersion": "fresh.example.io/v1",
                      "resources": [
                        { "name": "freshwidgets", "namespaced": true, "kind": "FreshWidget", "verbs": ["get","list"] }
                      ]
                    }
                    """));
            }

            return Task.FromResult(Json("""{"kind":"Status","code":404,"reason":"NotFound"}""", HttpStatusCode.NotFound));
        });

        using var http = new HttpClient(handler);
        using var transport = new KubeHttpTransport(http, new Uri("https://kube.mock"), new KubeTransportOptions
        {
            Qps = 0,
            TimeProvider = fakeTime
        });
        var mapper = new DynamicRestMapper(transport, minRefreshInterval: TimeSpan.FromSeconds(5), timeProvider: fakeTime);

        var dbGvk = new GroupVersionKind("infra.example.io", "v1", "ClusterDatabase");
        var dbGvr = new GroupVersionResource("infra.example.io", "v1", "clusterdatabases");
        var redisGvk = new GroupVersionKind("infra.example.io", "v1", "Redis");
        var redisGvr = new GroupVersionResource("infra.example.io", "v1", "rediscaches");
        var memcachedGvk = new GroupVersionKind("infra.example.io", "v1", "Memcached");
        var memcachedGvr = new GroupVersionResource("infra.example.io", "v1", "memcachedclusters");
        var legacyGvk = new GroupVersionKind("legacy.example.io", "v1alpha1", "LegacyJob");
        var legacyGvr = new GroupVersionResource("legacy.example.io", "v1alpha1", "legacyjobs");

        // Phase 1: Initial discovery populates infra.example.io/v1 (ClusterDatabase + Redis) and legacy.example.io/v1alpha1 (LegacyJob)
        Assert.NotNull(await mapper.TryMapAsync(redisGvk));
        Assert.NotNull(await mapper.TryMapAsync(redisGvr));
        Assert.NotNull(await mapper.TryMapAsync(dbGvk));
        Assert.NotNull(await mapper.TryMapAsync(legacyGvk));
        Assert.NotNull(await mapper.TryMapAsync(legacyGvr));

        // Phase 2: Redis CRD is removed while Memcached CRD is added in infra.example.io/v1 -> refresh purges Redis from BOTH tables
        phase = 2;
        fakeTime.Advance(TimeSpan.FromSeconds(6));
        Assert.NotNull(await mapper.TryMapAsync(memcachedGvk));
        Assert.NotNull(await mapper.TryMapAsync(memcachedGvr));
        Assert.NotNull(await mapper.TryMapAsync(dbGvk));
        Assert.NotNull(await mapper.TryMapAsync(dbGvr));
        Assert.Null(await mapper.TryMapAsync(redisGvk));
        Assert.Null(await mapper.TryMapAsync(redisGvr));

        // Phase 3: /apis/infra.example.io/v1 returns 404 NotFound -> refresh purges ClusterDatabase and Memcached from BOTH tables
        phase = 3;
        fakeTime.Advance(TimeSpan.FromSeconds(6));
        Assert.Null(await mapper.TryMapAsync(new GroupVersionKind("infra.example.io", "v1", "NonExistent")));
        Assert.Null(await mapper.TryMapAsync(dbGvk));
        Assert.Null(await mapper.TryMapAsync(dbGvr));
        Assert.Null(await mapper.TryMapAsync(memcachedGvk));
        Assert.Null(await mapper.TryMapAsync(memcachedGvr));

        // Phase 4: legacy.example.io/v1alpha1 disappears from /apis -> /apis refresh purges LegacyJob from BOTH tables
        phase = 4;
        fakeTime.Advance(TimeSpan.FromSeconds(6));
        Assert.NotNull(await mapper.TryMapAsync(new GroupVersionKind("fresh.example.io", "v1", "FreshWidget")));
        Assert.Null(await mapper.TryMapAsync(legacyGvk));
        Assert.Null(await mapper.TryMapAsync(legacyGvr));
    }

    [Fact]
    public async Task KubeEventRecorder_PreservesSuppressedCountsBeforeInitialCreate_AndOnTransientPatchFailure()
    {
        var fakeTime = new ManualTimeProvider(new DateTimeOffset(2026, 10, 10, 0, 0, 0, TimeSpan.Zero));
        var scheme = TestSchemeFactory.Create();
        var innerClient = InMemoryFakeClient.Builder().WithScheme(scheme).Build();
        var failNextPatch = false;
        var client = new FaultInjectingEventClient(innerClient, () =>
        {
            if (!failNextPatch) return false;
            failNextPatch = false;
            return true;
        });

        using var recorder = new KubeEventRecorder(client, "spam-count-ctrl", new EventRecorderOptions
        {
            Burst = 2,
            Qps = 1.0,
            AggregationWindow = TimeSpan.FromMinutes(10),
            TimeProvider = fakeTime
        });

        var widget = new WidgetV1
        {
            Metadata = new V1ObjectMeta { Name = "w-obs", NamespaceProperty = "default", Uid = "uid-obs" }
        };

        // Consume all 2 burst tokens on ReasonA
        await recorder.EventAsync(widget, EventType.Normal, "ReasonA", "warmup 1");
        await recorder.EventAsync(widget, EventType.Normal, "ReasonA", "warmup 2");

        // Emit 3 occurrences of brand-new ReasonB while spam bucket has 0 tokens -> all 3 are suppressed from API server
        var firstSuppressedTime = fakeTime.GetUtcNow().UtcDateTime;
        await recorder.EventAsync(widget, EventType.Normal, "ReasonB", "throttled msg");
        await recorder.EventAsync(widget, EventType.Normal, "ReasonB", "throttled msg");
        await recorder.EventAsync(widget, EventType.Normal, "ReasonB", "throttled msg");
        Assert.DoesNotContain(await innerClient.ListAsync<Corev1Event>(), e => e.Reason == "ReasonB");

        // Refill 1 token and emit 4th occurrence -> first CreateAsync MUST carry Count == 4 and FirstTimestamp == firstSuppressedTime!
        fakeTime.Advance(TimeSpan.FromSeconds(1));
        var fourthTime = fakeTime.GetUtcNow().UtcDateTime;
        await recorder.EventAsync(widget, EventType.Normal, "ReasonB", "throttled msg");

        var reasonBEvent = Assert.Single(await innerClient.ListAsync<Corev1Event>(), e => e.Reason == "ReasonB");
        Assert.Equal(4, reasonBEvent.Count);
        Assert.Equal(firstSuppressedTime, reasonBEvent.FirstTimestamp);
        Assert.Equal(fourthTime, reasonBEvent.LastTimestamp);

        // Next permitted PatchAsync fails transiently with 500 -> serverSyncedCount MUST NOT advance, so subsequent patch reaches Count == 6!
        fakeTime.Advance(TimeSpan.FromSeconds(2)); // refills 2 tokens
        failNextPatch = true;
        await Assert.ThrowsAsync<KubeApiException>(() =>
            recorder.EventAsync(widget, EventType.Normal, "ReasonB", "throttled msg"));
        Assert.Equal(4, (await innerClient.GetAsync<Corev1Event>(NamespacedName.FromObject(reasonBEvent))).Count);

        await recorder.EventAsync(widget, EventType.Normal, "ReasonB", "throttled msg");
        var afterRecovery = await innerClient.GetAsync<Corev1Event>(NamespacedName.FromObject(reasonBEvent));
        Assert.Equal(6, afterRecovery.Count);
    }

    [Fact]
    public async Task MetricsRegistry_HonorsPerInstrumentHistogramBuckets_AndTracksWebhookRequestsInFlight()
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        var customMeterName = $"CustomOperator.{id}";
        using var customMeter = new Meter(customMeterName);
        var advisedHist = customMeter.CreateHistogram<double>(
            "custom_advised_duration_seconds",
            unit: "s",
            description: "Custom histogram with explicit InstrumentAdvice buckets",
            tags: null,
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.2, 0.8] });
        var defaultHist = customMeter.CreateHistogram<double>(
            "custom_default_duration_seconds",
            unit: "s",
            description: "Custom histogram falling back to DefaultHistogramBuckets");

        using var registry = new MetricsRegistry(ControllerMetrics.MeterName, customMeterName);

        var ctrlName = $"bucket-ctrl-{id}";
        var queueName = $"bucket-wq-{id}";
        var okWebhookPath = $"/mutate-{id}";
        var errWebhookPath = $"/fail-{id}";

        ControllerMetrics.RecordReconcileResult(ctrlName, "success", 0.12);
        ControllerMetrics.RecordWorkQueueQueueDuration(queueName, 5e-7);
        ControllerMetrics.RecordWorkQueueWorkDuration(queueName, 0.004);
        advisedHist.Record(0.35);
        defaultHist.Record(0.04);

        var handlerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var webhookServer = new KestrelWebhookServer(new WebhookServerOptions
        {
            Host = "127.0.0.1",
            Port = 0,
            EnableTls = false
        });
        webhookServer.Register(okWebhookPath, async ctx =>
        {
            handlerEntered.TrySetResult();
            await releaseHandler.Task.WaitAsync(ctx.RequestAborted);
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.WriteAsync("ok", ctx.RequestAborted);
        });
        webhookServer.Register(errWebhookPath, _ => throw new InvalidOperationException("boom"));

        using var whCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var whServerTask = webhookServer.StartAsync(whCts.Token);
        await webhookServer.Started.WaitAsync(whCts.Token);

        using var whHttp = new HttpClient { BaseAddress = new Uri(webhookServer.BaseUrl) };
        var inFlightReqTask = whHttp.PostAsync(okWebhookPath, new StringContent("{}"), whCts.Token);

        await handlerEntered.Task.WaitAsync(whCts.Token);

        // Scrape while webhook request is actively in-flight -> gauge MUST be 1
        var midFlightScrape = registry.ScrapePrometheusText();
        Assert.Contains("# TYPE controller_runtime_webhook_requests_in_flight gauge", midFlightScrape);
        Assert.Contains($"controller_runtime_webhook_requests_in_flight{{webhook=\"{okWebhookPath}\"}} 1", midFlightScrape);

        releaseHandler.TrySetResult();
        using var okResp = await inFlightReqTask;
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);

        // Throwing webhook handler MUST still decrement in-flight gauge back to 0 in finally
        using var errResp = await whHttp.PostAsync(errWebhookPath, new StringContent("{}"), whCts.Token);
        Assert.Equal(HttpStatusCode.InternalServerError, errResp.StatusCode);

        await whCts.CancelAsync();
        await whServerTask;

        var finalScrape = registry.ScrapePrometheusText();
        Assert.Contains($"controller_runtime_webhook_requests_in_flight{{webhook=\"{okWebhookPath}\"}} 0", finalScrape);
        Assert.Contains($"controller_runtime_webhook_requests_in_flight{{webhook=\"{errWebhookPath}\"}} 0", finalScrape);

        static string[] ExtractBuckets(string scrape, string metricPrefix, string requiredLabel)
        {
            var prefix = metricPrefix + "_bucket{";
            var results = new List<string>();
            foreach (var line in scrape.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!line.StartsWith(prefix, StringComparison.Ordinal) ||
                    (!string.IsNullOrEmpty(requiredLabel) && !line.Contains(requiredLabel, StringComparison.Ordinal)))
                {
                    continue;
                }

                var leIdx = line.IndexOf("le=\"", StringComparison.Ordinal);
                Assert.True(leIdx >= 0);
                var start = leIdx + 4;
                var end = line.IndexOf('"', start);
                results.Add(line[start..end]);
            }

            return [.. results];
        }

        string[] expectedExponentialLe =
            ["1e-08", "1e-07", "1e-06", "1e-05", "0.0001", "0.001", "0.01", "0.1", "1", "10", "100", "1000", "+Inf"];

        Assert.Equal(
            expectedExponentialLe,
            ExtractBuckets(finalScrape, "workqueue_queue_duration_seconds", $"name=\"{queueName}\""));
        Assert.Equal(
            expectedExponentialLe,
            ExtractBuckets(finalScrape, "workqueue_work_duration_seconds", $"name=\"{queueName}\""));
        Assert.Equal(
            expectedExponentialLe,
            ExtractBuckets(finalScrape, "controller_runtime_webhook_latency_seconds", $"webhook=\"{okWebhookPath}\""));

        string[] expectedReconcileLe =
        [
            "0.005", "0.01", "0.025", "0.05", "0.1", "0.15", "0.2", "0.25", "0.3", "0.35",
            "0.4", "0.45", "0.5", "0.6", "0.7", "0.8", "0.9", "1", "1.25", "1.5",
            "1.75", "2", "2.5", "3", "3.5", "4", "4.5", "5", "6", "7",
            "8", "9", "10", "15", "20", "25", "30", "40", "50", "60", "+Inf"
        ];
        Assert.Equal(
            expectedReconcileLe,
            ExtractBuckets(finalScrape, "controller_runtime_reconcile_time_seconds", $"controller=\"{ctrlName}\""));

        Assert.Equal(["0.2", "0.8", "+Inf"], ExtractBuckets(finalScrape, "custom_advised_duration_seconds", ""));
        Assert.Equal(
            ["0.005", "0.01", "0.025", "0.05", "0.1", "0.25", "0.5", "1", "2.5", "5", "10", "+Inf"],
            ExtractBuckets(finalScrape, "custom_default_duration_seconds", ""));
    }

    private sealed class FaultInjectingEventClient(InMemoryFakeClient inner, Func<bool> shouldFailPatch) : IKubeClient
    {
        public Scheme Scheme => inner.Scheme;

        public Task CreateAsync<T>(T obj, CreateOptions? options = null, CancellationToken cancellationToken = default)
            where T : class, IKubernetesObject<V1ObjectMeta> => inner.CreateAsync(obj, options, cancellationToken);

        public Task<T> GetAsync<T>(NamespacedName key, CancellationToken cancellationToken = default)
            where T : class, IKubernetesObject<V1ObjectMeta> => inner.GetAsync<T>(key, cancellationToken);

        public Task<IReadOnlyList<T>> ListAsync<T>(ListOptions? options = null, CancellationToken cancellationToken = default)
            where T : class, IKubernetesObject<V1ObjectMeta> => inner.ListAsync<T>(options, cancellationToken);

        public Task UpdateAsync<T>(T obj, UpdateOptions? options = null, CancellationToken cancellationToken = default)
            where T : class, IKubernetesObject<V1ObjectMeta> => inner.UpdateAsync(obj, options, cancellationToken);

        public Task DeleteAsync<T>(T obj, DeleteOptions? options = null, CancellationToken cancellationToken = default)
            where T : class, IKubernetesObject<V1ObjectMeta> => inner.DeleteAsync(obj, options, cancellationToken);

        public Task DeleteAllOfAsync<T>(DeleteAllOfOptions? options = null, CancellationToken cancellationToken = default)
            where T : class, IKubernetesObject<V1ObjectMeta> => inner.DeleteAllOfAsync<T>(options, cancellationToken);

        public Task PatchAsync<T>(T obj, IPatch patch, PatchOptions? options = null, CancellationToken cancellationToken = default)
            where T : class, IKubernetesObject<V1ObjectMeta>
        {
            if (obj is Corev1Event && shouldFailPatch())
            {
                throw new KubeApiException(HttpStatusCode.InternalServerError, "InternalError", "Simulated transient 500 on Event patch");
            }

            return inner.PatchAsync(obj, patch, options, cancellationToken);
        }

        public Task ApplyAsync(KubeMachinery.Apply.IApplyConfiguration applyConfiguration, ApplyOptions? options = null, CancellationToken cancellationToken = default) =>
            inner.ApplyAsync(applyConfiguration, options, cancellationToken);

        public IStatusWriter Status() => inner.Status();
        public ISubResourceClient SubResource(string subResource) => inner.SubResource(subResource);
    }

    private static async Task WaitForCallCountAsync(MockApiServerHandler handler, int expectedCount)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(3);
        while (handler.Calls.Count < expectedCount && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal(expectedCount, handler.Calls.Count);
    }

    private static X509Certificate2 CreateLocalhostTlsCert()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        san.AddIpAddress(IPAddress.IPv6Loopback);
        req.CertificateExtensions.Add(san.Build());
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
    }

    private sealed class DelayedEventClient(
        InMemoryFakeClient inner,
        TaskCompletionSource createStarted,
        TaskCompletionSource allowCreateFinish) : IKubeClient
    {
        public InMemoryFakeClient Inner => inner;
        public Scheme Scheme => inner.Scheme;

        public async Task CreateAsync<T>(T obj, CreateOptions? options = null, CancellationToken cancellationToken = default)
            where T : class, IKubernetesObject<V1ObjectMeta>
        {
            if (obj is Corev1Event)
            {
                createStarted.TrySetResult();
                await allowCreateFinish.Task.WaitAsync(cancellationToken);
            }

            await inner.CreateAsync(obj, options, cancellationToken);
        }

        public Task<T> GetAsync<T>(NamespacedName key, CancellationToken cancellationToken = default)
            where T : class, IKubernetesObject<V1ObjectMeta> => inner.GetAsync<T>(key, cancellationToken);

        public Task<IReadOnlyList<T>> ListAsync<T>(ListOptions? options = null, CancellationToken cancellationToken = default)
            where T : class, IKubernetesObject<V1ObjectMeta> => inner.ListAsync<T>(options, cancellationToken);

        public Task UpdateAsync<T>(T obj, UpdateOptions? options = null, CancellationToken cancellationToken = default)
            where T : class, IKubernetesObject<V1ObjectMeta> => inner.UpdateAsync(obj, options, cancellationToken);

        public Task DeleteAsync<T>(T obj, DeleteOptions? options = null, CancellationToken cancellationToken = default)
            where T : class, IKubernetesObject<V1ObjectMeta> => inner.DeleteAsync(obj, options, cancellationToken);

        public Task DeleteAllOfAsync<T>(DeleteAllOfOptions? options = null, CancellationToken cancellationToken = default)
            where T : class, IKubernetesObject<V1ObjectMeta> => inner.DeleteAllOfAsync<T>(options, cancellationToken);

        public Task PatchAsync<T>(T obj, IPatch patch, PatchOptions? options = null, CancellationToken cancellationToken = default)
            where T : class, IKubernetesObject<V1ObjectMeta> => inner.PatchAsync(obj, patch, options, cancellationToken);

        public Task ApplyAsync(KubeMachinery.Apply.IApplyConfiguration applyConfiguration, ApplyOptions? options = null, CancellationToken cancellationToken = default) =>
            inner.ApplyAsync(applyConfiguration, options, cancellationToken);

        public IStatusWriter Status() => inner.Status();
        public ISubResourceClient SubResource(string subResource) => inner.SubResource(subResource);
    }

    private sealed class ManualTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private readonly Lock _lock = new();
        private readonly List<ManualTimer> _timers = [];
        private readonly List<(int MinCount, TaskCompletionSource Tcs)> _timerWaiters = [];
        private DateTimeOffset _utcNow = startUtc;
        private long _timestampTicks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock) return _utcNow;
        }

        public override long GetTimestamp()
        {
            lock (_lock) return _timestampTicks;
        }

        public Task WaitForActiveTimersAsync(int minCount = 1, TimeSpan? timeout = null)
        {
            TaskCompletionSource tcs;
            lock (_lock)
            {
                if (_timers.Count >= minCount)
                {
                    return Task.CompletedTask;
                }

                tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _timerWaiters.Add((minCount, tcs));
            }

            return tcs.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(5));
        }

        public void Advance(TimeSpan delta)
        {
            List<ManualTimer> due = [];
            lock (_lock)
            {
                _utcNow += delta;
                _timestampTicks += delta.Ticks;
                for (var i = _timers.Count - 1; i >= 0; i--)
                {
                    if (_timers[i].DueTicks <= _timestampTicks)
                    {
                        due.Add(_timers[i]);
                        _timers.RemoveAt(i);
                    }
                }
            }

            foreach (var timer in due)
            {
                timer.Fire();
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        private void Register(ManualTimer timer)
        {
            bool fireNow;
            List<TaskCompletionSource>? satisfied = null;
            lock (_lock)
            {
                _timers.Remove(timer);
                fireNow = timer.DueTicks <= _timestampTicks;
                if (!fireNow && timer.DueTicks != long.MaxValue)
                {
                    _timers.Add(timer);
                    for (var i = _timerWaiters.Count - 1; i >= 0; i--)
                    {
                        if (_timers.Count >= _timerWaiters[i].MinCount)
                        {
                            (satisfied ??= []).Add(_timerWaiters[i].Tcs);
                            _timerWaiters.RemoveAt(i);
                        }
                    }
                }
            }

            if (satisfied is not null)
            {
                foreach (var waiter in satisfied)
                {
                    waiter.TrySetResult();
                }
            }

            if (fireNow)
            {
                Task.Run(timer.Fire);
            }
        }

        private void Unregister(ManualTimer timer)
        {
            lock (_lock) _timers.Remove(timer);
        }

        private sealed class ManualTimer(ManualTimeProvider provider, TimerCallback callback, object? state) : ITimer
        {
            private int _disposed;
            public long DueTicks { get; private set; } = long.MaxValue;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (Volatile.Read(ref _disposed) != 0) return false;
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    DueTicks = long.MaxValue;
                    provider.Unregister(this);
                    return true;
                }

                DueTicks = provider.GetTimestamp() + Math.Max(0, dueTime.Ticks);
                provider.Register(this);
                return true;
            }

            public void Fire()
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    callback(state);
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    provider.Unregister(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
