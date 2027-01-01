using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ControllerRuntime.Cache;
using ControllerRuntime.Client;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed class RestMediaTests
{
    private static readonly Uri Server = new("https://kube.mock");
    private const string ConfigMap = """
        {"apiVersion":"v1","kind":"ConfigMap","metadata":{"name":"cm","namespace":"ns","resourceVersion":"8"},
         "data":{"key":"中文"},"binaryData":{"bytes":"AAH/"}}
        """;
    private const string Gone = """{"apiVersion":"v1","kind":"Status","code":410,"reason":"Expired","message":"old rv"}""";

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            send(request, token);
    }

    private static byte[] Encode(string type, string json) => type switch
    {
        KubeMediaTypes.Protobuf => KubeProtobufSerializer.EncodeFromJson(json),
        KubeMediaTypes.Cbor => new KubeCborSerializer(Scheme.CreateDefault()).EncodeToBytes(UnstructuredObject.FromJson(json)),
        _ => Encoding.UTF8.GetBytes(json)
    };

    private static HttpResponseMessage Response(string type, byte[] data, HttpStatusCode code = HttpStatusCode.OK)
    {
        var content = new ByteArrayContent(data);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(type);
        return new(code) { Content = content };
    }

    [Theory]
    [InlineData(KubeMediaTypes.Json)]
    [InlineData(KubeMediaTypes.Protobuf)]
    [InlineData(KubeMediaTypes.Cbor)]
    public async Task ListPagePreservesOpaqueTokenAcrossEmptyPage(string mediaType)
    {
        const string token = " a+b/c==%2B&?# ";
        var requests = 0;
        using var http = new HttpClient(new Handler((request, _) =>
        {
            var query = request.RequestUri!.Query;
            Assert.Equal("/api/v1/namespaces/ns/pods", request.RequestUri.AbsolutePath);
            Assert.Contains("limit=16", query);
            Assert.Contains("labelSelector=app%3Dbackup", query);
            if (++requests == 1)
            {
                Assert.DoesNotContain("continue=", query);
                return Task.FromResult(Response(mediaType, Encode(mediaType, """
                    {"apiVersion":"v1","kind":"PodList","items":[],"metadata":{"continue":" a+b/c==%2B&?# ","resourceVersion":"42"}}
                    """)));
            }
            Assert.Equal(2, requests);
            Assert.Contains("&continue=" + Uri.EscapeDataString(token), query);
            return Task.FromResult(Response(mediaType, Encode(mediaType, """
                {"apiVersion":"v1","kind":"PodList","metadata":{"resourceVersion":"42"},"items":[{"metadata":{"name":"last"}}]}
                """)));
        }));
        using var transport = new KubeHttpTransport(http, Server, new() { ContentType = mediaType });
        using var client = new KubernetesApiClient(transport);
        IReader reader = client;
        var options = new ListOptions { Namespace = "ns", Limit = 16, LabelSelector = "app=backup" };
        var page = await reader.ListAsync<V1Pod>(options);
        Assert.Equal(1, requests);
        Assert.Empty(page.Items);
        Assert.Equal("42", page.ResourceVersion);
        Assert.Equal(token, page.ContinueToken);
        options.Continue = page.ContinueToken;
        var last = await reader.ListAsync<V1Pod>(options);
        Assert.Equal("last", Assert.Single(last.Items).Metadata.Name);
        Assert.Equal(page.ResourceVersion, last.ResourceVersion);
        Assert.True(string.IsNullOrEmpty(last.ContinueToken));
    }

    [Fact]
    public async Task ListPageExpiredTokenPropagatesGoneWithoutRelisting()
    {
        var requests = 0;
        using var http = new HttpClient(new Handler((request, _) =>
        {
            requests++;
            Assert.Contains("continue=old", request.RequestUri!.Query);
            return Task.FromResult(Response(KubeMediaTypes.Json, Encoding.UTF8.GetBytes(Gone), HttpStatusCode.Gone));
        }));
        using var client = new KubernetesApiClient(http, Server);
        var error = await Assert.ThrowsAsync<KubeApiException>(() =>
            client.ListAsync<V1Pod>(new() { Limit = 16, Continue = "old" }));
        Assert.Equal(HttpStatusCode.Gone, error.StatusCode);
        Assert.Equal("Expired", error.Reason);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task ListPageCacheRejectsContinuationAndDirectReadsRetainMetadata()
    {
        var fake = InMemoryFakeClient.Builder().WithObjects(
            new V1Pod { Metadata = new() { Name = "a", NamespaceProperty = "ns" } },
            new V1Pod { Metadata = new() { Name = "b", NamespaceProperty = "ns" } }).Build();
        var options = new ListOptions { Limit = 1 };
        Assert.Equal(2, (await fake.ListAsync<V1Pod>(options)).Items.Count);
        using var cache = fake.CreateCache();
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(Response(
            KubeMediaTypes.Json, Encoding.UTF8.GetBytes("""
                {"kind":"PodList","apiVersion":"v1","metadata":{"continue":"next","resourceVersion":"7"},"items":[]}
                """)))));
        using var direct = new KubernetesApiClient(http, Server);
        IReader split = new DelegatingClient(direct, cache);
        var cached = await split.ListAsync<V1Pod>(options);
        Assert.Single(cached.Items);
        Assert.Equal("continue-not-supported", cached.ContinueToken);
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            split.ListAsync<V1Pod>(new() { Continue = "next" }));
        var unstructured = await split.ListAsync(new GroupVersionKind("", "v1", "Pod"), options);
        Assert.Equal("next", unstructured.ContinueToken);
        Assert.Equal("7", unstructured.ResourceVersion);
        var uncached = new DelegatingClient(direct, cache, [typeof(V1Pod)]);
        Assert.Equal("next", (await uncached.ListAsync<V1Pod>(options)).ContinueToken);
    }

    [Theory]
    [InlineData(null, false, KubeMediaTypes.Protobuf)]
    [InlineData(null, true, KubeMediaTypes.Json)]
    [InlineData(KubeMediaTypes.Json, false, KubeMediaTypes.Json)]
    [InlineData(KubeMediaTypes.Protobuf, true, KubeMediaTypes.Protobuf)]
    [InlineData(KubeMediaTypes.Cbor, false, KubeMediaTypes.Cbor)]
    public async Task NegotiatesCrudAndPreservesApplyPatch(string? configured, bool disable, string expected)
    {
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            Assert.Equal([expected, "*/*"], request.Headers.Accept.Select(x => x.MediaType));
            if (request.Method == HttpMethod.Get)
                Assert.Null(request.Content);
            else if (request.Method == HttpMethod.Patch)
            {
                Assert.Equal("application/apply-patch+yaml", request.Content!.Headers.ContentType!.MediaType);
                Assert.Contains("fieldManager=owner", request.RequestUri!.Query);
                Assert.Equal("cm", JsonElement.Parse(await request.Content.ReadAsByteArrayAsync(token))
                    .GetProperty("metadata").GetProperty("name").GetString());
            }
            else
            {
                Assert.Equal(expected, request.Content!.Headers.ContentType!.MediaType);
                var bytes = await request.Content.ReadAsByteArrayAsync(token);
                var obj = new CodecFactory(Scheme.CreateDefault()).UniversalDeserializer().Decode(bytes).Object;
                if (request.Method == HttpMethod.Delete)
                    Assert.Equal("uid", Assert.IsType<V1DeleteOptions>(obj).Preconditions.Uid);
                else
                    Assert.Equal(new byte[] { 0, 1, 255 }, Assert.IsType<V1ConfigMap>(obj).BinaryData["bytes"]);
            }
            return Response(expected, Encode(expected, ConfigMap));
        }));
        using var transport = new KubeHttpTransport(http, Server,
            new() { ContentType = configured, DisableProtobuf = disable });
        using var client = new KubernetesApiClient(transport);
        var obj = KubeJsonSerializer.Deserialize<V1ConfigMap>(ConfigMap)!;
        await client.CreateAsync(obj);
        var read = await client.GetAsync<V1ConfigMap>(new("ns", "cm"));
        Assert.Equal("中文", read.Data["key"]);
        await client.UpdateAsync(read);
        await client.PatchAsync(read, new ApplyPatch { FieldManager = "owner" });
        await client.DeleteAsync(read, new() { PreconditionsUid = "uid" });
    }

    [Fact]
    public async Task AcceptIsIndependentOfRequestEncodingAndJsonResponsesRemainReadable()
    {
        var count = 0;
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            Assert.Equal(KubeMediaTypes.Json, request.Content!.Headers.ContentType!.MediaType);
            Assert.Equal(KubeMediaTypes.Protobuf, Assert.Single(request.Headers.Accept).MediaType);
            Assert.Equal("Scale", JsonElement.Parse(await request.Content.ReadAsByteArrayAsync(token)).GetProperty("kind").GetString());
            var type = count++ == 0 ? KubeMediaTypes.Protobuf : KubeMediaTypes.Json;
            return Response(type, Encode(type, """{"apiVersion":"autoscaling/v1","kind":"Scale","spec":{"replicas":5}}"""));
        }));
        using var transport = new KubeHttpTransport(http, Server,
            new() { ContentType = KubeMediaTypes.Json, AcceptContentTypes = KubeMediaTypes.Protobuf });
        using var client = new KubernetesApiClient(transport);
        var deployment = new V1Deployment { Metadata = new() { NamespaceProperty = "ns", Name = "app" } };
        for (var i = 0; i < 2; i++)
        {
            deployment.Spec = new() { Replicas = 3 };
            await client.SubResource("scale").UpdateAsync(deployment);
            Assert.Equal(5, deployment.Spec.Replicas);
        }
    }

    [Fact]
    public async Task DynamicCustomAndExtensionResourcesUseJson()
    {
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            Assert.Equal(KubeMediaTypes.Json, request.Headers.Accept.First().MediaType);
            Assert.Equal(KubeMediaTypes.Json, request.Content!.Headers.ContentType!.MediaType);
            return Response(KubeMediaTypes.Json, await request.Content.ReadAsByteArrayAsync(token));
        }));
        using var client = new KubernetesApiClient(http, Server, TestSchemeFactory.Create());
        await client.CreateAsync(new WidgetV1 { Metadata = new() { Name = "sample", NamespaceProperty = "ns" } });
        await client.CreateAsync(UnstructuredObject.FromJson(ConfigMap));
        await client.CreateAsync(new V1CustomResourceDefinition { Metadata = new() { Name = "widgets.example.io" } });
    }

    [Fact]
    public async Task ExplicitProtobufRejectsUnsupportedTypedWritesBeforeDispatch()
    {
        using var http = new HttpClient(new Handler((_, _) => throw new InvalidOperationException("Unexpected dispatch")));
        using var transport = new KubeHttpTransport(http, Server, new() { ContentType = KubeMediaTypes.Protobuf });
        using var client = new KubernetesApiClient(transport, TestSchemeFactory.Create());
        var widget = new WidgetV1 { Metadata = new() { Name = "sample", NamespaceProperty = "ns" } };
        await Assert.ThrowsAsync<NotSupportedException>(() => client.CreateAsync(widget));
    }

    [Theory]
    [InlineData(KubeMediaTypes.Protobuf)]
    [InlineData(KubeMediaTypes.Cbor)]
    public async Task DecodesStatusOnThrottleAndFailure(string media)
    {
        var count = 0;
        using var http = new HttpClient(new Handler((_, _) =>
        {
            if (count++ == 0)
            {
                var response = Response(media, Encode(media, """
                    {"apiVersion":"v1","kind":"Status","reason":"TooManyRequests","code":429}
                    """), HttpStatusCode.TooManyRequests);
                response.Headers.RetryAfter = new(TimeSpan.Zero);
                return Task.FromResult(response);
            }
            return Task.FromResult(Response(media, Encode(media, Gone), HttpStatusCode.Gone));
        }));
        using var transport = new KubeHttpTransport(http, Server, new() { ContentType = media });
        using var client = new KubernetesApiClient(transport);
        var error = await Assert.ThrowsAsync<KubeApiException>(() => client.GetAsync<V1ConfigMap>(new("ns", "cm")));
        Assert.Equal(2, count);
        Assert.Equal("Expired", error.Reason);
        Assert.Equal("old rv", error.Status!.Message);
    }

    [Fact]
    public async Task UnsupportedCborAffectsLaterRequestsWithoutReplayingTheWrite()
    {
        var count = 0;
        using var http = new HttpClient(new Handler((request, _) =>
        {
            var first = ++count == 1;
            Assert.Equal(first ? KubeMediaTypes.Cbor : KubeMediaTypes.Json, request.Content!.Headers.ContentType!.MediaType);
            return Task.FromResult(first
                ? new HttpResponseMessage(HttpStatusCode.UnsupportedMediaType)
                : Response(KubeMediaTypes.Json, Encoding.UTF8.GetBytes(ConfigMap)));
        }));
        using var transport = new KubeHttpTransport(http, Server, new() { ContentType = KubeMediaTypes.Cbor });
        using var client = new KubernetesApiClient(transport);
        var obj = KubeJsonSerializer.Deserialize<V1ConfigMap>(ConfigMap)!;
        var ex = await Assert.ThrowsAsync<KubeApiException>(() => client.CreateAsync(obj));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, ex.StatusCode);
        Assert.Equal(1, count);
        await client.CreateAsync(obj);
        Assert.Equal(2, count);
    }

    [Theory]
    [InlineData(null, KubeMediaTypes.CborSequence)]
    [InlineData(KubeMediaTypes.Cbor, KubeMediaTypes.Cbor)]
    public async Task WatchRequiresExplicitCborAndSequenceMedia(string? configured, string response)
    {
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(Response(response, []))));
        using var transport = new KubeHttpTransport(http, Server, new() { ContentType = configured });
        var watcher = new InformerCache.KubernetesListWatcher<V1ConfigMap>(transport, Scheme.CreateDefault(), new());
        await using var events = watcher.WatchAsync("", default).GetAsyncEnumerator();
        await Assert.ThrowsAsync<MediaTypeNegotiationException>(() => events.MoveNextAsync().AsTask());
    }

    [Theory]
    [InlineData(KubeMediaTypes.Protobuf, KubeMediaTypes.Protobuf)]
    [InlineData(KubeMediaTypes.Cbor, KubeMediaTypes.CborSequence)]
    public async Task WatchReadTimeoutInterruptsPartialFrames(string media, string streamMedia)
    {
        var pipe = new System.IO.Pipelines.Pipe();
        await pipe.Writer.WriteAsync(new byte[] { 0xd9 });
        using var http = new HttpClient(new Handler((_, _) =>
        {
            var content = new StreamContent(pipe.Reader.AsStream());
            content.Headers.ContentType = new(streamMedia);
            return Task.FromResult(new HttpResponseMessage { Content = content });
        }));
        using var transport = new KubeHttpTransport(http, Server, new() { ContentType = media });
        var watcher = new InformerCache.KubernetesListWatcher<V1ConfigMap>(transport, Scheme.CreateDefault(),
            new() { WatchReadTimeout = TimeSpan.FromMilliseconds(100) });
        await using var events = watcher.WatchAsync("", default).GetAsyncEnumerator();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => events.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        await pipe.Writer.CompleteAsync();
    }

    [Fact]
    public async Task OversizedWatchLengthFailsBeforeReadingTheBody()
    {
        using var http = new HttpClient(new Handler((_, _) =>
            Task.FromResult(Response(KubeMediaTypes.Protobuf, [0xff, 0xff, 0xff, 0xff]))));
        using var transport = new KubeHttpTransport(http, Server);
        var watcher = new InformerCache.KubernetesListWatcher<V1ConfigMap>(transport, Scheme.CreateDefault(), new());
        await using var events = watcher.WatchAsync("", default).GetAsyncEnumerator();
        await Assert.ThrowsAsync<InvalidDataException>(() => events.MoveNextAsync().AsTask());
    }

    [Theory]
    [InlineData(KubeMediaTypes.Protobuf, true)]
    [InlineData(KubeMediaTypes.Protobuf, false)]
    [InlineData(KubeMediaTypes.Cbor, true)]
    [InlineData(KubeMediaTypes.Cbor, false)]
    public async Task WatchHandlesNestedObjectsStatusAndCleanEof(string media, bool error)
    {
        using var frames = new MemoryStream();
        void Append(string type, string obj)
        {
            if (media == KubeMediaTypes.Protobuf)
                new KubeProtobufWatchWriter(frames).WriteEvent(type, Encoding.UTF8.GetBytes(obj));
            else
                frames.Write(Encode(media, $$$"""{"type":"{{{type}}}","object":{{{obj}}}}"""));
        }
        Append("ADDED", ConfigMap);
        Append("BOOKMARK", """{"apiVersion":"v1","kind":"ConfigMap","metadata":{"resourceVersion":"9"}}""");
        if (error) Append("ERROR", Gone);

        using var http = new HttpClient(new Handler((request, _) =>
        {
            Assert.Equal(media, request.Headers.Accept.First().MediaType);
            if (!request.RequestUri!.Query.Contains("watch=true", StringComparison.Ordinal))
                return Task.FromResult(Response(media, Encode(media, """
                    {"apiVersion":"v1","kind":"ConfigMapList","metadata":{"resourceVersion":"7"},"items":[]}
                    """)));
            Assert.Contains("resourceVersion=7", request.RequestUri.Query);
            var streamType = media == KubeMediaTypes.Cbor ? KubeMediaTypes.CborSequence : media + "; stream=watch";
            return Task.FromResult(Response(streamType, frames.ToArray()));
        }));
        using var transport = new KubeHttpTransport(http, Server,
            new() { ContentType = media == KubeMediaTypes.Cbor ? media : null });
        var watcher = new InformerCache.KubernetesListWatcher<V1ConfigMap>(transport, Scheme.CreateDefault(), new());
        var list = await watcher.ListAsync(default);
        Assert.Empty(list.Items);
        await using var watch = watcher.WatchAsync(list.ResourceVersion, default).GetAsyncEnumerator();
        Assert.True(await watch.MoveNextAsync());
        Assert.Equal("中文", watch.Current.Object!.Data["key"]);
        Assert.True(await watch.MoveNextAsync());
        Assert.Equal(k8s.WatchEventType.Bookmark, watch.Current.Type);
        Assert.Equal("9", watch.Current.ResourceVersion);
        if (error)
        {
            var status = await Assert.ThrowsAsync<KubeApiException>(() => watch.MoveNextAsync().AsTask());
            Assert.Equal(HttpStatusCode.Gone, status.StatusCode);
            Assert.Equal("Expired", status.Reason);
        }
        else Assert.False(await watch.MoveNextAsync());
    }
}
