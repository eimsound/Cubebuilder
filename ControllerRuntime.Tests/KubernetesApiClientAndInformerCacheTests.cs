using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using ControllerRuntime.Cache;
using ControllerRuntime.Client;
using ControllerRuntime.Metrics;
using k8s;
using k8s.Authentication;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed class KubernetesApiClientAndInformerCacheTests
{
    private sealed record CapturedRequest(
        HttpMethod Method,
        Uri Uri,
        string? ContentType,
        string? Body);

    private sealed class MockKubeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        : DelegatingHandler
    {
        public ConcurrentQueue<CapturedRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = null;
            string? contentType = null;
            if (request.Content is not null)
            {
                contentType = request.Content.Headers.ContentType?.MediaType;
                body = await WireFixture.ReadJsonAsync(request.Content, cancellationToken);
            }

            Requests.Enqueue(new CapturedRequest(request.Method, request.RequestUri!, contentType, body));
            return await responder(request, cancellationToken);
        }
    }

    private static Kubernetes CreateMockKubernetes(MockKubeHandler handler)
    {
        var config = new KubernetesClientConfiguration
        {
            Host = "https://mock-apiserver.local"
        };
        return new Kubernetes(config, handler);
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode statusCode = HttpStatusCode.OK) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    // Return incomplete JSON, then ignore cancellation until the response is disposed.
    private sealed class StalledBody : Stream
    {
        private bool _started;
        private readonly TaskCompletionSource<int> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => !_release.Task.IsCompleted;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_started)
            {
                _started = true;
                buffer.Span[0] = (byte)'{';
                return ValueTask.FromResult(1);
            }

            Waiting.TrySetResult();
            return new ValueTask<int>(_release.Task);
        }

        protected override void Dispose(bool disposing)
        {
            _release.TrySetResult(0);
            base.Dispose(disposing);
        }

        public HttpResponseMessage Response(HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StreamContent(this), Headers = { TransferEncodingChunked = true } };
    }

    private static async Task AssertBodyTimeoutAsync(Task request, StalledBody body)
    {
        var ex = await Assert.ThrowsAsync<TaskCanceledException>(() => request.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsType<TimeoutException>(ex.InnerException);
        Assert.True(body.Waiting.Task.IsCompleted);
        Assert.False(body.CanRead);
    }

    [Fact]
    public async Task InformerList_TimesOutReadingStalledPage()
    {
        using var body = new StalledBody();
        using var http = new HttpClient(new MockKubeHandler((_, _) => Task.FromResult(body.Response())))
            { Timeout = TimeSpan.FromMilliseconds(100) };
        using var transport = new KubeHttpTransport(http, new Uri("https://list.mock"));
        var watcher = new InformerCache.KubernetesListWatcher<V1ConfigMap>(transport, Scheme.CreateDefault(), new());
        await AssertBodyTimeoutAsync(watcher.ListAsync(default), body);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task ClientList_UsesWrappedHttpTimeoutForBodyAndRecordsOnlyHeaderStatus(HttpStatusCode status)
    {
        using var registry = new MetricsRegistry(ControllerMetrics.MeterName);
        using var body = new StalledBody();
        using var kube = CreateMockKubernetes(new MockKubeHandler((_, _) => Task.FromResult(body.Response(status))));
        kube.HttpClient.Timeout = TimeSpan.FromMilliseconds(100);
        using var client = new KubernetesApiClient(kube);
        await AssertBodyTimeoutAsync(client.ListAsync<V1ConfigMap>(), body);
        var scrape = registry.ScrapePrometheusText();
        Assert.Contains($"rest_client_requests_total{{code=\"{(int)status}\",host=\"mock-apiserver.local\",method=\"GET\"}} 1\n", scrape);
        Assert.DoesNotContain("code=\"<error>\",host=\"mock-apiserver.local\"", scrape);
    }

    [Fact]
    public async Task Discovery_TimesOutReadingStalledBodyAndReleasesRefreshLock()
    {
        using var body = new StalledBody();
        var calls = 0;
        using var http = new HttpClient(new MockKubeHandler((_, _) => Task.FromResult(
            ++calls == 1 ? body.Response() : JsonResponse("""
                {"kind":"APIResourceList","groupVersion":"v1","resources":[
                    {"name":"pods","kind":"Pod","namespaced":true}]}
                """)))) { Timeout = TimeSpan.FromMilliseconds(100) };
        using var transport = new KubeHttpTransport(http, new Uri("https://discovery.mock"));
        var mapper = new DynamicRestMapper(transport);
        var kind = new GroupVersionKind("", "v1", "Pod");
        await AssertBodyTimeoutAsync(mapper.TryMapAsync(kind).AsTask(), body);
        var mapping = await mapper.TryMapAsync(kind).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("pods", mapping?.Gvr.Resource);
    }

    [Theory]
    [InlineData(Timeout.Infinite)]
    [InlineData(10000)]
    public async Task ClientList_CallerCancellationClosesStalledBodyAndPreservesToken(int timeoutMs)
    {
        using var body = new StalledBody();
        using var http = new HttpClient(new MockKubeHandler((_, _) => Task.FromResult(body.Response())))
            { Timeout = TimeSpan.FromMilliseconds(timeoutMs) };
        using var client = new KubernetesApiClient(http, new Uri("https://cancel.mock"));
        using var caller = new CancellationTokenSource();
        var list = client.ListAsync<V1ConfigMap>(new() { Limit = 16, Continue = "next" }, caller.Token);
        await body.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await caller.CancelAsync();
        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => list.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(caller.Token, ex.CancellationToken);
        Assert.False(body.CanRead);
    }

    [Fact]
    public async Task WatchBody_CanOutliveHttpRequestTimeout()
    {
        using var body = new StalledBody();
        using var http = new HttpClient(new MockKubeHandler((_, _) => Task.FromResult(body.Response())))
            { Timeout = TimeSpan.FromMilliseconds(100) };
        using var transport = new KubeHttpTransport(http, new Uri("https://watch.mock"));
        var watcher = new InformerCache.KubernetesListWatcher<V1ConfigMap>(transport, Scheme.CreateDefault(), new());
        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var watch = watcher.WatchAsync("", caller.Token).GetAsyncEnumerator();
        var pending = watch.MoveNextAsync().AsTask();
        await body.Waiting.Task.WaitAsync(caller.Token);
        await Task.Delay(200, caller.Token);
        await caller.CancelAsync();
        Assert.False(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(body.CanRead);
    }

    private sealed class FailingTokenProvider(Exception error) : ITokenProvider
    {
        public Task<AuthenticationHeaderValue> GetAuthenticationHeaderAsync(CancellationToken cancellationToken) =>
            Task.FromException<AuthenticationHeaderValue>(error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestMetrics_ExcludeTokenProviderFailures(bool timeout)
    {
        using var registry = new MetricsRegistry(ControllerMetrics.MeterName);
        Exception failure = timeout ? new TimeoutException() : new HttpRequestException();
        using var transport = new KubeHttpTransport(new KubernetesClientConfiguration
        {
            Host = "https://auth.invalid", TokenProvider = new FailingTokenProvider(failure)
        });
        using var client = new KubernetesApiClient(transport);
        var error = await Record.ExceptionAsync(() => client.GetAsync<V1ConfigMap>(new NamespacedName("ns", "item")));

        Assert.Same(failure, error);
        Assert.DoesNotContain("host=\"auth.invalid\"", registry.ScrapePrometheusText());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestMetrics_CountDispatchedCallerCancellationAndHttpFailureOnce(bool cancel)
    {
        using var registry = new MetricsRegistry(ControllerMetrics.MeterName);
        var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new HttpRequestException("connection failed");
        using var handler = new MockKubeHandler(async (_, token) =>
        {
            dispatched.TrySetResult();
            if (cancel)
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw failure;
        });
        using var http = new HttpClient(handler);
        using var client = new KubernetesApiClient(http, new Uri("https://dispatch.mock:8443"));
        using var caller = new CancellationTokenSource();
        var request = client.GetAsync<V1ConfigMap>(new NamespacedName("ns", "item"), caller.Token);
        await dispatched.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (cancel)
        {
            await caller.CancelAsync();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(caller.Token, error.CancellationToken);
        }
        else
        {
            Assert.Same(failure, await Assert.ThrowsAsync<HttpRequestException>(() => request));
        }

        Assert.Single(handler.Requests);
        Assert.Contains("rest_client_requests_total{code=\"<error>\",host=\"dispatch.mock:8443\",method=\"GET\"} 1\n",
            registry.ScrapePrometheusText());
    }

    [Fact]
    public async Task RestMetrics_CountDispatchedTimeoutButExcludeCanceledRateLimitWait()
    {
        using var registry = new MetricsRegistry(ControllerMetrics.MeterName);
        using var handler = new MockKubeHandler(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException();
        });
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(100) };
        using var transport = new KubeHttpTransport(http, new Uri("https://timeout.mock"),
            new KubeTransportOptions { Qps = 0.01, Burst = 1 });
        using var client = new KubernetesApiClient(transport);
        var key = new NamespacedName("ns", "item");
        var ex = await Assert.ThrowsAsync<TaskCanceledException>(() =>
            client.GetAsync<V1ConfigMap>(key).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsType<TimeoutException>(ex.InnerException);

        using var waitingRegistry = new MetricsRegistry(ControllerMetrics.MeterName);
        using var caller = new CancellationTokenSource();
        var waiting = client.GetAsync<V1ConfigMap>(key, caller.Token);
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Single(handler.Requests);
        Assert.DoesNotContain("host=\"timeout.mock\"", waitingRegistry.ScrapePrometheusText());
        Assert.Contains("rest_client_requests_total{code=\"<error>\",host=\"timeout.mock\",method=\"GET\"} 1\n",
            registry.ScrapePrometheusText());
    }

    [Fact]
    public async Task CoreV1_StatusPutAndPatch_UseCoreApiPathAndProperContentTypes()
    {
        var handler = new MockKubeHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Put)
            {
                return Task.FromResult(JsonResponse("""
                    {"apiVersion":"v1","kind":"Pod","metadata":{"name":"web-0","namespace":"prod","resourceVersion":"2"},"status":{"phase":"Running"}}
                    """));
            }

            return Task.FromResult(JsonResponse("""
                {"apiVersion":"v1","kind":"Pod","metadata":{"name":"web-0","namespace":"prod","resourceVersion":"3"},"status":{"phase":"Succeeded"}}
                """));
        });

        using var kube = CreateMockKubernetes(handler);
        var client = new KubernetesApiClient(kube, TestSchemeFactory.Create());

        var pod = new V1Pod
        {
            Metadata = new V1ObjectMeta { Name = "web-0", NamespaceProperty = "prod", ResourceVersion = "1" },
            Status = new V1PodStatus { Phase = "Running" }
        };

        await client.Status().UpdateAsync(pod, new UpdateOptions
        {
            DryRun = ["All"],
            FieldManager = "status-mgr",
            FieldValidation = "Strict"
        });

        Assert.Equal("2", pod.Metadata.ResourceVersion);
        Assert.Equal("Running", pod.Status.Phase);

        var patch = new RawPatch(PatchType.MergePatch, """{"status":{"phase":"Succeeded"}}""");
        await client.Status().PatchAsync(pod, patch, new PatchOptions
        {
            DryRun = ["All"],
            FieldManager = "patch-mgr",
            FieldValidation = "Warn",
            Force = true
        });

        Assert.Equal("3", pod.Metadata.ResourceVersion);
        Assert.Equal("Succeeded", pod.Status.Phase);

        var reqs = handler.Requests.ToArray();
        Assert.Equal(2, reqs.Length);

        Assert.Equal(HttpMethod.Put, reqs[0].Method);
        Assert.Equal("/api/v1/namespaces/prod/pods/web-0/status", reqs[0].Uri.AbsolutePath);
        Assert.Contains("dryRun=All", reqs[0].Uri.Query);
        Assert.Contains("fieldManager=status-mgr", reqs[0].Uri.Query);
        Assert.Contains("fieldValidation=Strict", reqs[0].Uri.Query);

        Assert.Equal(HttpMethod.Patch, reqs[1].Method);
        Assert.Equal("/api/v1/namespaces/prod/pods/web-0/status", reqs[1].Uri.AbsolutePath);
        Assert.Equal("application/merge-patch+json", reqs[1].ContentType);
        Assert.Contains("dryRun=All", reqs[1].Uri.Query);
        Assert.Contains("fieldManager=patch-mgr", reqs[1].Uri.Query);
        Assert.Contains("fieldValidation=Warn", reqs[1].Uri.Query);
        Assert.Contains("force=true", reqs[1].Uri.Query);
    }

    [Fact]
    public async Task CoreV1_CreateUpdatePatchDeleteList_PassAllQueryOptionsAndBodies()
    {
        var handler = new MockKubeHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get)
            {
                return Task.FromResult(JsonResponse("""
                    {"apiVersion":"v1","kind":"ConfigMapList","metadata":{"resourceVersion":"10"},"items":[{"apiVersion":"v1","kind":"ConfigMap","metadata":{"name":"cm-1","namespace":"default"}}]}
                    """));
            }

            if (req.Method == HttpMethod.Delete)
            {
                return Task.FromResult(JsonResponse("""{"apiVersion":"v1","kind":"Status","status":"Success"}"""));
            }

            return Task.FromResult(JsonResponse("""
                {"apiVersion":"v1","kind":"ConfigMap","metadata":{"name":"cm-1","namespace":"default","resourceVersion":"11"},"data":{"k":"v"}}
                """));
        });

        using var kube = CreateMockKubernetes(handler);
        var client = new KubernetesApiClient(kube, TestSchemeFactory.Create());

        var cm = new V1ConfigMap
        {
            Metadata = new V1ObjectMeta { Name = "cm-1", NamespaceProperty = "default" },
            Data = new Dictionary<string, string> { ["k"] = "v" }
        };

        await client.CreateAsync(cm, new CreateOptions
        {
            DryRun = ["All"],
            FieldManager = "creator",
            FieldValidation = "Strict"
        });

        cm.Metadata.Uid = "uid-123";
        await client.PatchAsync(cm, new ApplyPatch(), new PatchOptions
        {
            FieldManager = "ssa-owner",
            Force = true
        });

        var list = await client.ListAsync<V1ConfigMap>(new ListOptions
        {
            Namespace = "default",
            LabelSelector = "app=demo",
            FieldSelector = "metadata.name=cm-1",
            Limit = 25,
            Continue = "tok-1"
        });
        Assert.Single(list);

        await client.DeleteAsync(cm, new DeleteOptions
        {
            DryRun = ["All"],
            GracePeriodSeconds = 30,
            PropagationPolicy = "Foreground",
            PreconditionsUid = "uid-123",
            PreconditionsResourceVersion = "11"
        });

        var reqs = handler.Requests.ToArray();
        Assert.Equal(4, reqs.Length);

        // Create
        Assert.Equal(HttpMethod.Post, reqs[0].Method);
        Assert.Equal("/api/v1/namespaces/default/configmaps", reqs[0].Uri.AbsolutePath);
        Assert.Contains("dryRun=All", reqs[0].Uri.Query);
        Assert.Contains("fieldManager=creator", reqs[0].Uri.Query);
        Assert.Contains("fieldValidation=Strict", reqs[0].Uri.Query);

        // SSA Patch
        Assert.Equal(HttpMethod.Patch, reqs[1].Method);
        Assert.Equal("/api/v1/namespaces/default/configmaps/cm-1", reqs[1].Uri.AbsolutePath);
        Assert.Equal("application/apply-patch+yaml", reqs[1].ContentType);
        var metadata = JsonNode.Parse(reqs[1].Body!)!["metadata"]!;
        Assert.Equal("uid-123", metadata["uid"]!.GetValue<string>());
        Assert.Equal("11", metadata["resourceVersion"]!.GetValue<string>());
        Assert.Contains("fieldManager=ssa-owner", reqs[1].Uri.Query);
        Assert.Contains("force=true", reqs[1].Uri.Query);

        // List
        Assert.Equal(HttpMethod.Get, reqs[2].Method);
        Assert.Equal("/api/v1/namespaces/default/configmaps", reqs[2].Uri.AbsolutePath);
        Assert.Contains("labelSelector=app%3Ddemo", reqs[2].Uri.Query);
        Assert.Contains("fieldSelector=metadata.name%3Dcm-1", reqs[2].Uri.Query);
        Assert.Contains("limit=25", reqs[2].Uri.Query);
        Assert.Contains("continue=tok-1", reqs[2].Uri.Query);

        // Delete
        Assert.Equal(HttpMethod.Delete, reqs[3].Method);
        Assert.Equal("/api/v1/namespaces/default/configmaps/cm-1", reqs[3].Uri.AbsolutePath);
        Assert.Contains("dryRun=All", reqs[3].Uri.Query);
        Assert.Contains("gracePeriodSeconds=30", reqs[3].Uri.Query);
        Assert.Contains("propagationPolicy=Foreground", reqs[3].Uri.Query);
        Assert.NotNull(reqs[3].Body);
        Assert.Contains("uid-123", reqs[3].Body);
        Assert.Contains("Foreground", reqs[3].Body);
    }

    [Fact]
    public async Task SubResource_ScaleAndEviction_RouteToProperSubResourceEndpoints()
    {
        var handler = new MockKubeHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/scale", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("""
                    {"apiVersion":"autoscaling/v1","kind":"Scale","metadata":{"name":"web","namespace":"prod","resourceVersion":"5"},"spec":{"replicas":4}}
                    """));
            }

            return Task.FromResult(JsonResponse("""{"apiVersion":"v1","kind":"Status","status":"Success"}"""));
        });

        using var kube = CreateMockKubernetes(handler);
        var client = new KubernetesApiClient(kube, TestSchemeFactory.Create());

        var dep = new UnstructuredObject();
        dep.GroupVersionKind = new GroupVersionKind("apps", "v1", "Deployment");
        dep.Name = "web";
        dep.Namespace = "prod";

        var scaleObj = await client.SubResource("scale").GetAsync(dep);
        Assert.Equal(4, scaleObj.GetNestedInt64("spec", "replicas"));

        scaleObj.SetNestedValue(JsonValue.Create(6), "spec", "replicas");
        await client.SubResource("scale").UpdateAsync(dep, new UpdateOptions { FieldManager = "scaler" });

        var pod = new UnstructuredObject();
        pod.GroupVersionKind = new GroupVersionKind("", "v1", "Pod");
        pod.Name = "p1";
        pod.Namespace = "prod";

        var eviction = new UnstructuredObject();
        eviction.GroupVersionKind = new GroupVersionKind("policy", "v1", "Eviction");
        eviction.Name = "p1";
        eviction.Namespace = "prod";

        await client.SubResource("eviction").CreateAsync(pod, eviction, new CreateOptions { DryRun = ["All"] });

        var reqs = handler.Requests.ToArray();
        Assert.Equal(3, reqs.Length);

        Assert.Equal(HttpMethod.Get, reqs[0].Method);
        Assert.Equal("/apis/apps/v1/namespaces/prod/deployments/web/scale", reqs[0].Uri.AbsolutePath);

        Assert.Equal(HttpMethod.Put, reqs[1].Method);
        Assert.Equal("/apis/apps/v1/namespaces/prod/deployments/web/scale", reqs[1].Uri.AbsolutePath);
        Assert.Contains("fieldManager=scaler", reqs[1].Uri.Query);

        Assert.Equal(HttpMethod.Post, reqs[2].Method);
        Assert.Equal("/api/v1/namespaces/prod/pods/p1/eviction", reqs[2].Uri.AbsolutePath);
        Assert.Contains("dryRun=All", reqs[2].Uri.Query);
    }

    [Fact]
    public async Task UnstructuredObject_GetAndList_WorkAgainstRestApiAndErrorStatusesParseToKubeApiException()
    {
        var handler = new MockKubeHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/v1/namespaces/default/configmaps/missing")
            {
                return Task.FromResult(JsonResponse("""
                    {"apiVersion":"v1","kind":"Status","status":"Failure","reason":"NotFound","code":404,"message":"configmaps \"missing\" not found"}
                    """, HttpStatusCode.NotFound));
            }

            if (req.RequestUri.AbsolutePath == "/api/v1/namespaces/default/configmaps/found")
            {
                return Task.FromResult(JsonResponse("""
                    {"apiVersion":"v1","kind":"ConfigMap","metadata":{"name":"found","namespace":"default"},"data":{"a":"b"}}
                    """));
            }

            return Task.FromResult(JsonResponse("""
                {"apiVersion":"v1","kind":"ConfigMapList","items":[{"apiVersion":"v1","kind":"ConfigMap","metadata":{"name":"found","namespace":"default"},"data":{"a":"b"}}]}
                """));
        });

        using var kube = CreateMockKubernetes(handler);
        var client = new KubernetesApiClient(kube, TestSchemeFactory.Create());

        var target = new UnstructuredObject { GroupVersionKind = new GroupVersionKind("", "v1", "ConfigMap") };
        await client.GetAsync(new NamespacedName("default", "found"), target);
        Assert.Equal("b", target.GetNestedString("data", "a"));

        var items = await client.ListAsync(new GroupVersionKind("", "v1", "ConfigMap"), new ListOptions { Namespace = "default" });
        Assert.Single(items);
        Assert.Equal("found", items[0].Name);

        var ex = await Assert.ThrowsAsync<KubeApiException>(() =>
            client.GetAsync(new NamespacedName("default", "missing"), new UnstructuredObject { GroupVersionKind = new GroupVersionKind("", "v1", "ConfigMap") }));
        Assert.True(KubeErrorHelper.IsNotFound(ex));
        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
    }

    [Fact]
    public async Task InformerCache_WatchSendsResourceVersionAndSelectors_AndHandlesWatchError410Gone()
    {
        var listCount = 0;
        var watchCount = 0;
        var modifiedSeen = new TaskCompletionSource<V1ConfigMap>(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new MockKubeHandler(async (req, ct) =>
        {
            var isWatch = req.RequestUri!.Query.Contains("watch=true", StringComparison.Ordinal);
            if (!isWatch)
            {
                var n = Interlocked.Increment(ref listCount);
                var rv = n == 1 ? "100" : "200";
                return JsonResponse(
                    "{\"apiVersion\":\"v1\",\"kind\":\"ConfigMapList\",\"metadata\":{\"resourceVersion\":\"" + rv +
                    "\"},\"items\":[{\"apiVersion\":\"v1\",\"kind\":\"ConfigMap\",\"metadata\":{\"name\":\"cm-a\",\"namespace\":\"ns1\",\"resourceVersion\":\"" + rv +
                    "\"},\"data\":{\"v\":\"" + n + "\"}}]}");
            }

            var w = Interlocked.Increment(ref watchCount);
            if (w == 1)
            {
                // Stream a BOOKMARK + MODIFIED + 410 Gone ERROR event
                var ndjson =
                    """{"type":"BOOKMARK","object":{"apiVersion":"v1","kind":"ConfigMap","metadata":{"resourceVersion":"105"}}}""" + "\n" +
                    """{"type":"MODIFIED","object":{"apiVersion":"v1","kind":"ConfigMap","metadata":{"name":"cm-a","namespace":"ns1","resourceVersion":"106"},"data":{"v":"watch-updated"}}}""" + "\n" +
                    """{"type":"ERROR","object":{"apiVersion":"v1","kind":"Status","status":"Failure","reason":"Expired","code":410,"message":"too old resource version"}}""" + "\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(ndjson, Encoding.UTF8, "application/json")
                };
            }

            // Second watch after relist: stay open until cancelled
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return JsonResponse("");
        });

        using var kube = CreateMockKubernetes(handler);
        var cache = new InformerCache(kube, TestSchemeFactory.Create(), new CacheOptions
        {
            DefaultNamespaces = new Dictionary<string, CacheNamespaceConfig>
            {
                ["ns1"] = new() { LabelSelector = "tier=backend", FieldSelector = "metadata.name=cm-a" }
            },
            DefaultLabelSelector = "app=demo",
            SyncPeriod = TimeSpan.Zero
        });

        var informer = await cache.GetInformerAsync<V1ConfigMap>();
        informer.AddEventHandler(onUpdate: (_, newObj) =>
        {
            if (newObj.Data?.TryGetValue("v", out var v) == true && v == "watch-updated")
            {
                modifiedSeen.TrySetResult(newObj);
            }
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var startTask = cache.StartAsync(cts.Token);

        Assert.True(await cache.WaitForCacheSyncAsync(cts.Token));
        var updated = await modifiedSeen.Task.WaitAsync(cts.Token);
        Assert.Equal("106", updated.Metadata.ResourceVersion);

        // Wait until the 410 Gone triggers a second list + second watch
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (Volatile.Read(ref watchCount) < 2 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(20, cts.Token);
        }

        Assert.True(Volatile.Read(ref listCount) >= 2);
        Assert.True(Volatile.Read(ref watchCount) >= 2);

        var reqs = handler.Requests.ToArray();
        var listReqs = reqs.Where(r => !r.Uri.Query.Contains("watch=true")).ToArray();
        var watchReqs = reqs.Where(r => r.Uri.Query.Contains("watch=true")).ToArray();

        // Core v1 list must pass namespace-level labelSelector (overriding DefaultLabelSelector) & fieldSelector
        Assert.All(listReqs, r =>
        {
            Assert.Equal("/api/v1/namespaces/ns1/configmaps", r.Uri.AbsolutePath);
            Assert.Contains("labelSelector=tier%3Dbackend", r.Uri.Query);
            Assert.DoesNotContain("app%3Ddemo", r.Uri.Query);
            Assert.Contains("fieldSelector=metadata.name%3Dcm-a", r.Uri.Query);
        });

        // Watch must send watch=true, allowWatchBookmarks=true, resourceVersion=100 (then 200), and selectors
        Assert.Contains("watch=true", watchReqs[0].Uri.Query);
        Assert.Contains("allowWatchBookmarks=true", watchReqs[0].Uri.Query);
        Assert.Contains("resourceVersion=100", watchReqs[0].Uri.Query);
        Assert.Contains("labelSelector=tier%3Dbackend", watchReqs[0].Uri.Query);
        Assert.DoesNotContain("app%3Ddemo", watchReqs[0].Uri.Query);
        Assert.Contains("fieldSelector=metadata.name%3Dcm-a", watchReqs[0].Uri.Query);
        Assert.Contains("resourceVersion=200", watchReqs[1].Uri.Query);

        await cts.CancelAsync();
        await startTask;
    }

    private static InformerCache.KubernetesListWatcher<V1ConfigMap> CreateMultiNamespaceWatcher(KubeHttpTransport transport) =>
        new(transport, TestSchemeFactory.Create(), new CacheOptions
        {
            DefaultNamespaces = new Dictionary<string, CacheNamespaceConfig>
            {
                ["ns-a"] = new(),
                ["ns-b"] = new()
            }
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MultiNamespaceWatch_AwaitsBothWorkersOnCancellationOrBreak(bool cancel)
    {
        var bothWatching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        var stopped = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        using var http = new HttpClient(new MockKubeHandler(async (_, token) =>
        {
            // One response yields an event. Its replacement and the other namespace stay open.
            var request = Interlocked.Increment(ref requests);
            if (request == 1)
            {
                return JsonResponse("""{"type":"ADDED","object":{"metadata":{"name":"first"}}}""");
            }
            if (request == 3)
            {
                bothWatching.SetResult();
            }
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException();
            }
            finally
            {
                await Task.Yield();
                Interlocked.Increment(ref stopped);
            }
        }));
        using var transport = new KubeHttpTransport(http, new Uri("https://mock-apiserver.local"));
        var watcher = CreateMultiNamespaceWatcher(transport);
        try
        {
            await foreach (var evt in watcher.WatchAsync("", cts.Token))
            {
                Assert.Equal("first", evt.Object!.Metadata.Name);
                await bothWatching.Task.WaitAsync(timeout.Token);
                if (!cancel)
                {
                    break;
                }
                await cts.CancelAsync();
            }
        }
        catch (OperationCanceledException) when (cancel && cts.IsCancellationRequested)
        {
        }

        Assert.False(timeout.IsCancellationRequested);
        Assert.Equal(cancel, cts.IsCancellationRequested);
        Assert.Equal(2, Volatile.Read(ref stopped));
    }

    [Fact]
    public async Task MultiNamespaceWatch_PropagatesWorkerErrors()
    {
        using var http = new HttpClient(new MockKubeHandler((_, _) => Task.FromResult(
            JsonResponse("""{"type":"ERROR","object":{"status":"Failure","reason":"Expired","code":410}}"""))));
        using var transport = new KubeHttpTransport(http, new Uri("https://mock-apiserver.local"));
        var watcher = CreateMultiNamespaceWatcher(transport);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var events = watcher.WatchAsync("", timeout.Token).GetAsyncEnumerator();
        var error = await Assert.ThrowsAsync<KubeApiException>(() => events.MoveNextAsync().AsTask());
        Assert.Equal(HttpStatusCode.Gone, error.StatusCode);
    }

    [Fact]
    public async Task InformerCache_MultiNamespace_NeverEscalatesToClusterWideListOrWatch()
    {
        var nsAWatchObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nsBWatchObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new MockKubeHandler(async (req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var isWatch = req.RequestUri.Query.Contains("watch=true", StringComparison.Ordinal);

            if (!isWatch)
            {
                if (path == "/api/v1/namespaces/ns-a/configmaps")
                {
                    return JsonResponse("""{"apiVersion":"v1","kind":"ConfigMapList","metadata":{"resourceVersion":"10"},"items":[{"apiVersion":"v1","kind":"ConfigMap","metadata":{"name":"a1","namespace":"ns-a","resourceVersion":"10"}}]}""");
                }

                if (path == "/api/v1/namespaces/ns-b/configmaps")
                {
                    return JsonResponse("""{"apiVersion":"v1","kind":"ConfigMapList","metadata":{"resourceVersion":"20"},"items":[{"apiVersion":"v1","kind":"ConfigMap","metadata":{"name":"b1","namespace":"ns-b","resourceVersion":"20"}}]}""");
                }

                throw new InvalidOperationException($"Unexpected list path: {path}");
            }

            if (path == "/api/v1/namespaces/ns-a/configmaps")
            {
                nsAWatchObserved.TrySetResult();
            }
            else if (path == "/api/v1/namespaces/ns-b/configmaps")
            {
                nsBWatchObserved.TrySetResult();
            }
            else
            {
                throw new InvalidOperationException($"Unexpected watch path: {path}");
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return JsonResponse("");
        });

        using var kube = CreateMockKubernetes(handler);
        var cache = new InformerCache(kube, TestSchemeFactory.Create(), new CacheOptions
        {
            DefaultNamespaces = new Dictionary<string, CacheNamespaceConfig>
            {
                ["ns-a"] = new() { LabelSelector = "team=alpha" },
                ["ns-b"] = new() { LabelSelector = "team=beta" }
            },
            SyncPeriod = TimeSpan.Zero
        });

        _ = await cache.GetInformerAsync<V1ConfigMap>();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var startTask = cache.StartAsync(cts.Token);

        Assert.True(await cache.WaitForCacheSyncAsync(cts.Token));
        await Task.WhenAll(nsAWatchObserved.Task, nsBWatchObserved.Task).WaitAsync(cts.Token);

        var items = await cache.ListAsync<V1ConfigMap>(cancellationToken: cts.Token);
        Assert.Equal(2, items.Count);
        Assert.Contains(items, c => c.Metadata.NamespaceProperty == "ns-a" && c.Metadata.Name == "a1");
        Assert.Contains(items, c => c.Metadata.NamespaceProperty == "ns-b" && c.Metadata.Name == "b1");

        var reqs = handler.Requests.ToArray();
        // NEVER issued cluster-wide /api/v1/configmaps!
        Assert.DoesNotContain(reqs, r => r.Uri.AbsolutePath == "/api/v1/configmaps");
        Assert.Contains(reqs, r => r.Uri.AbsolutePath == "/api/v1/namespaces/ns-a/configmaps" && r.Uri.Query.Contains("team%3Dalpha"));
        Assert.Contains(reqs, r => r.Uri.AbsolutePath == "/api/v1/namespaces/ns-b/configmaps" && r.Uri.Query.Contains("team%3Dbeta"));

        await cts.CancelAsync();
        await startTask;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/b")]
    public async Task InvalidIdentity_NeverSendsSingleObjectRequests(string? invalid)
    {
        var handler = new MockKubeHandler((_, _) => throw new InvalidOperationException("Unexpected request"));
        using var kube = CreateMockKubernetes(handler);
        using var client = new KubernetesApiClient(kube);
        foreach (var (ns, name) in new[] { ("prod", invalid), (invalid, "item") })
        {
            var pod = new V1Pod { Metadata = new() { Name = name, NamespaceProperty = ns } };
            var patch = new ApplyPatch { FieldManager = "test" };
            await Assert.ThrowsAsync<ArgumentException>(() => client.GetAsync<V1Pod>(new(ns!, name!)));
            await Assert.ThrowsAsync<ArgumentException>(() => client.DeleteAsync(pod));
            await Assert.ThrowsAsync<ArgumentException>(() => client.UpdateAsync(pod));
            await Assert.ThrowsAsync<ArgumentException>(() => client.PatchAsync(pod, patch));
            await Assert.ThrowsAsync<ArgumentException>(() => client.Status().PatchAsync(pod, patch));
            await Assert.ThrowsAsync<ArgumentException>(() => client.Status().UpdateAsync(pod));
            await Assert.ThrowsAsync<ArgumentException>(() => client.SubResource("status").GetAsync(pod));
            await Assert.ThrowsAsync<ArgumentException>(() => client.SubResource("eviction").CreateAsync(pod, new V1Eviction()));
        }
        await Assert.ThrowsAsync<ArgumentException>(() => client.DeleteAllOfAsync<V1Pod>(new() { Namespace = invalid }));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task DeleteCollection_SendsOneSelectedDeleteAndPreservesStatusDetails()
    {
        const string status = """
            {"kind":"Status","code":429,"metadata":{"resourceVersion":"4"},"reason":"TooManyRequests",
             "details":{"retryAfterSeconds":12,"causes":[{"field":"metadata.name","message":"bad name"}]}}
            """;
        var handler = new MockKubeHandler((_, _) => Task.FromResult(JsonResponse(status, HttpStatusCode.TooManyRequests)));
        using var kube = CreateMockKubernetes(handler);
        using var transport = new KubeHttpTransport(kube, new KubeTransportOptions { MaxThrottleRetries = 0 });
        using var client = new KubernetesApiClient(transport);
        var error = await Assert.ThrowsAsync<KubeApiException>(() => client.DeleteAllOfAsync<V1Pod>(new()
        {
            Namespace = "prod", FieldSelector = "metadata.name=worker", LabelSelector = "tier=api",
            DryRun = ["All"], PropagationPolicy = "Foreground", GracePeriodSeconds = 3
        }));
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Delete, request.Method);
        Assert.Equal("/api/v1/namespaces/prod/pods", request.Uri.AbsolutePath);
        Assert.Contains("fieldSelector=metadata.name%3Dworker", request.Uri.Query);
        Assert.Contains("labelSelector=tier%3Dapi", request.Uri.Query);
        Assert.Contains("dryRun=All", request.Uri.Query);
        Assert.Contains("Foreground", request.Body);
        using var doc = System.Text.Json.JsonDocument.Parse(status);
        foreach (var ex in new[] { error, KubernetesRestHelper.ParseStatusElement(doc.RootElement) })
        {
            Assert.Equal("4", ex.Status!.Metadata.ResourceVersion);
            Assert.Equal(12, ex.Status.Details.RetryAfterSeconds);
            Assert.Equal("metadata.name", Assert.Single(ex.Status.Details.Causes).Field);
        }
    }

    [Fact]
    public async Task TypedSubresources_RouteByParentAndUseSeparateBodies()
    {
        var handler = new MockKubeHandler((req, _) => Task.FromResult(JsonResponse(
            req.RequestUri!.AbsolutePath.EndsWith("/scale", StringComparison.Ordinal)
                ? """{"kind":"Scale","apiVersion":"autoscaling/v1","spec":{"replicas":5}}"""
                : """{"kind":"Status","status":"Success"}""")));
        using var kube = CreateMockKubernetes(handler);
        using var client = new KubernetesApiClient(kube);
        var deployment = new V1Deployment { Metadata = new() { Name = "app", NamespaceProperty = "ns" } };
        var scale = client.SubResource("scale");
        var value = await scale.GetAsync<V1Deployment, V1Scale>(deployment);
        Assert.Equal(5, value.Spec.Replicas);
        value.Spec.Replicas = 7;
        await scale.UpdateAsync(deployment, value);
        await scale.PatchAsync(deployment, new V1Scale { Spec = new() { Replicas = 6 } }, new ApplyPatch(), new PatchOptions { FieldManager = "scaler" });
        await client.SubResource("eviction").CreateAsync(new V1Pod { Metadata = deployment.Metadata }, new V1Eviction());
        var requests = handler.Requests.ToArray();
        Assert.All(requests.Take(3), r => Assert.Equal("/apis/apps/v1/namespaces/ns/deployments/app/scale", r.Uri.AbsolutePath));
        Assert.Contains("\"replicas\":7", requests[1].Body);
        Assert.Contains("\"kind\":\"Scale\"", requests[2].Body);
        Assert.Contains("\"kind\":\"Eviction\"", requests[3].Body);
        Assert.Equal("/api/v1/namespaces/ns/pods/app/eviction", requests[3].Uri.AbsolutePath);
    }

    [Fact]
    public async Task Watcher_RejectsMalformedListsAndReadsMetadataOnlyBookmarks()
    {
        var handler = new MockKubeHandler((req, _) => Task.FromResult(JsonResponse(req.RequestUri!.Query.Contains("watch=true")
            ? """{"type":"BOOKMARK","object":{"metadata":{"resourceVersion":"42"}}}"""
            : """{"items":{}}""")));
        using var kube = CreateMockKubernetes(handler);
        using var transport = new KubeHttpTransport(kube);
        var scheme = Scheme.CreateDefault();
        scheme.AddKnownType<RequiredWidget>(new GroupVersionKind("example.io", "v1", "RequiredWidget"));
        var watcher = new InformerCache.KubernetesListWatcher<RequiredWidget>(transport, scheme,
            new CacheOptions { MinWatchTimeoutSeconds = 311, MaxWatchTimeoutSeconds = 311 });
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => watcher.ListAsync(default));
        var bookmark = await watcher.WatchAsync("7", default).SingleAsync();
        Assert.Equal(WatchEventType.Bookmark, bookmark.Type);
        Assert.Null(bookmark.Object);
        Assert.Equal("42", bookmark.ResourceVersion);
        Assert.Contains("timeoutSeconds=311", handler.Requests.Last().Uri.Query);
    }

    internal sealed class RequiredWidget : CustomResource<WidgetSpec, WidgetStatus>
    {
        [System.Text.Json.Serialization.JsonRequired]
        public string RequiredProperty { get; set; } = "";
    }

    [Fact]
    public async Task UnstructuredCache_SeparatesInformersAndAvoidsDirectReads()
    {
        var handler = new MockKubeHandler(async (req, token) =>
        {
            if (req.RequestUri!.Query.Contains("watch=true")) await Task.Delay(Timeout.Infinite, token);
            var kind = req.RequestUri.AbsolutePath.EndsWith("/pods", StringComparison.Ordinal) ? "Pod" : "ConfigMap";
            return JsonResponse($$$"""
                {"metadata":{"resourceVersion":"2"},"items":[{"apiVersion":"v1","kind":"{{{kind}}}","metadata":{"name":"a","namespace":"ns"}}]}
                """);
        });
        using var kube = CreateMockKubernetes(handler);
        using var cache = new InformerCache(kube);
        var client = new DelegatingClient(new InMemoryFakeClient(), cache, cacheUnstructured: true);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = cache.StartAsync(cts.Token);
        foreach (var kind in new[] { "Pod", "ConfigMap", "Pod" })
        {
            var gvk = new GroupVersionKind("", "v1", kind);
            var obj = await client.GetAsync(new("ns", "a"), new UnstructuredObject { GroupVersionKind = gvk }, cts.Token);
            Assert.Equal(kind, obj.Kind);
            Assert.Equal(kind, Assert.Single(await client.ListAsync(gvk, cancellationToken: cts.Token)).Kind);
        }
        await cts.CancelAsync();
        await run;
        Assert.Equal(2, handler.Requests.Count(r => !r.Uri.Query.Contains("watch=true")));
    }

    [Fact]
    public async Task MetricsReviews_CacheIdentitiesAndDecisionsAndScopeByVerbAndPath()
    {
        var handler = new MockKubeHandler(async (req, ct) =>
        {
            var payload = JsonNode.Parse(await WireFixture.ReadJsonAsync(req.Content!, ct))!;
            if (req.RequestUri!.AbsolutePath.EndsWith("/tokenreviews", StringComparison.Ordinal))
                return JsonResponse(payload["spec"]!["token"]!.ToString() == "valid"
                    ? """{"status":{"authenticated":true,"user":{"username":"sam","uid":"1","groups":["ops"]}}}"""
                    : """{"status":{"authenticated":false}}""");
            var attrs = payload["spec"]!["nonResourceAttributes"]!;
            return JsonResponse(attrs["verb"]!.ToString() == "get" && attrs["path"]!.ToString() == "/metrics"
                ? """{"status":{"allowed":true}}""" : """{"status":{"allowed":false}}""");
        });
        using var kube = CreateMockKubernetes(handler);
        using var client = new KubernetesApiClient(kube);
        var filter = Metrics.MetricsFilters.WithAuthenticationAndAuthorization(client);
        async Task<int> Invoke(string auth, string verb = "GET", string path = "/metrics")
        {
            var ctx = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            ctx.Request.Method = verb;
            ctx.Request.Path = path;
            ctx.Request.Headers.Authorization = auth;
            await filter(ctx, () => { ctx.Response.StatusCode = 204; return Task.CompletedTask; });
            return ctx.Response.StatusCode;
        }
        Assert.Equal(401, await Invoke(""));
        Assert.Equal(401, await Invoke("Basic abc"));
        Assert.Empty(handler.Requests);
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(401, await Invoke("Bearer bad"));
            Assert.Equal(204, await Invoke("Bearer valid"));
            Assert.Equal(403, await Invoke("Bearer valid", "POST"));
            Assert.Equal(403, await Invoke("Bearer valid", "GET", "/other"));
        }
        Assert.Equal(5, handler.Requests.Count);
        Assert.Contains("\"user\":\"sam\"", handler.Requests.Last().Body);
        Assert.Contains("\"groups\":[\"ops\"]", handler.Requests.Last().Body);
    }

    [Fact]
    public async Task ApplyAndCreateOrPatch_EmitTypeMetaAndSeparateStatusPayloads()
    {
        var handler = new MockKubeHandler((req, _) => Task.FromResult(JsonResponse(
            req.RequestUri!.AbsolutePath.EndsWith("/status", StringComparison.Ordinal)
                ? """{"metadata":{"name":"a","namespace":"ns"},"spec":{"replicas":2},"status":{"phase":"Ready"}}"""
                : """{"metadata":{"name":"a","namespace":"ns"},"spec":{}}""")));
        using var kube = CreateMockKubernetes(handler);
        using var client = new KubernetesApiClient(kube, TestSchemeFactory.Create());
        var widget = new WidgetV1 { Metadata = new() { Name = "a", NamespaceProperty = "ns" } };
        await ControllerUtil.CreateOrPatchAsync(client, widget, () =>
        {
            widget.Spec.Replicas = 2;
            widget.Status = new() { Phase = "Ready" };
        });
        await client.PatchAsync(new V1Pod { Metadata = widget.Metadata }, new ApplyPatch(), new PatchOptions { FieldManager = "apply-mgr" });
        var requests = handler.Requests.ToArray();
        Assert.DoesNotContain("status", requests[1].Body);
        Assert.EndsWith("/status", requests[2].Uri.AbsolutePath);
        Assert.DoesNotContain("spec", requests[2].Body);
        Assert.Contains("Ready", requests[2].Body);
        Assert.Contains("\"kind\":\"Pod\"", requests[3].Body);
        Assert.Contains("\"apiVersion\":\"v1\"", requests[3].Body);
    }

    [Fact]
    public async Task MultiNamespaceWatch_BoundsPrefetchWhenConsumerPauses()
    {
        var writes = 0;
        using var http = new HttpClient(new MockKubeHandler((_, _) =>
        {
            Interlocked.Increment(ref writes);
            return Task.FromResult(JsonResponse("""{"type":"ADDED","object":{"metadata":{"name":"item"}}}"""));
        }));
        using var transport = new KubeHttpTransport(http, new Uri("http://localhost"));
        var watcher = new InformerCache.KubernetesListWatcher<V1Pod>(transport, Scheme.CreateDefault(), new()
        {
            WatchChannelCapacity = 1,
            DefaultNamespaces = new Dictionary<string, CacheNamespaceConfig> { ["a"] = new(), ["b"] = new() }
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var stream = watcher.WatchAsync("1", timeout.Token).GetAsyncEnumerator();
        Assert.True(await stream.MoveNextAsync());
        await Task.Delay(50, timeout.Token);
        // One event consumed, one queued and at most one blocked producer per namespace.
        Assert.InRange(Volatile.Read(ref writes), 1, 4);
    }

    [Fact]
    public async Task LeaderRelease_AbortsStalledRequestAfterFiveSeconds()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var reads = 0;
        var stalled = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new MockKubeHandler(async (request, token) =>
        {
            if (request.Method == HttpMethod.Post)
                return JsonResponse(await WireFixture.ReadJsonAsync(request.Content!, token));
            if (Interlocked.Increment(ref reads) == 1)
                return JsonResponse("""{"reason":"NotFound"}""", HttpStatusCode.NotFound);
            stalled.TrySetResult(token);
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { if (token.IsCancellationRequested) aborted.TrySetResult(); }
            throw new InvalidOperationException();
        }));
        using var client = new KubernetesApiClient(http, new Uri("http://localhost"));
        var elector = new LeaderElection.LeaseLeaderElector(
            client,
            new() { LeaseName = "test", LeaseNamespace = "ns", ReleaseOnCancel = true },
            timeProvider: clock);
        using var stop = new CancellationTokenSource();
        var run = elector.RunAsync(async ct =>
        {
            await stop.CancelAsync();
            await Task.Delay(Timeout.Infinite, ct);
        }, cancellationToken: stop.Token);

        var requestToken = await stalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromMilliseconds(4999));
        Assert.False(requestToken.IsCancellationRequested);
        Assert.False(run.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await Task.WhenAll(run, aborted.Task).WaitAsync(TimeSpan.FromSeconds(5));
    }
}
