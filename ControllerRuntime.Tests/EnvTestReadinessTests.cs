using System.Net;
using ControllerRuntime.Client;
using ControllerRuntime.EnvTest;
using k8s.Models;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed partial class ProductionHardeningTests
{
    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task EnvTest_PollsDefaultNamespaceImmediatelyAndEvery50Milliseconds(HttpStatusCode initialError)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        using var handler = new MockApiServerHandler((_, attempt, _) => Task.FromResult(attempt == 1
            ? Json("{}", initialError)
            : Json("""{"apiVersion":"v1","kind":"Namespace","metadata":{"name":"default"}}""")));
        using var http = new HttpClient(handler);
        using var client = new KubernetesApiClient(http, new Uri("https://kube.mock"));

        var ready = EnvTestEnvironment.WaitForDefaultNamespaceAsync(client, clock, CancellationToken.None);
        Assert.Single(handler.Calls);
        clock.Advance(TimeSpan.FromMilliseconds(49));
        Assert.Single(handler.Calls);
        Assert.False(ready.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await ready.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, handler.Calls.Count);
        Assert.All(handler.Calls, call =>
        {
            Assert.Equal(HttpMethod.Get, call.Method);
            Assert.Equal("/api/v1/namespaces/default", call.Uri.PathAndQuery);
        });
    }

    [Fact]
    public async Task EnvTest_NamespaceDeadlineCancelsPendingReadAfterFiveSeconds()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        using var handler = new MockApiServerHandler(async (_, _, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Json("{}");
        });
        using var http = new HttpClient(handler);
        using var client = new KubernetesApiClient(http, new Uri("https://kube.mock"));

        var ready = EnvTestEnvironment.WaitForDefaultNamespaceAsync(client, clock, CancellationToken.None);
        Assert.Single(handler.Calls);
        clock.Advance(TimeSpan.FromMilliseconds(4999));
        Assert.False(ready.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var error = await Assert.ThrowsAsync<TimeoutException>(() => ready.WaitAsync(guard.Token));
        Assert.Contains("default namespace", error.Message);
        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task EnvTest_CallerCanCancelBetweenNamespaceReads()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        using var http = new HttpClient(new MockApiServerHandler((_, _, _) =>
            Task.FromResult(Json("{}", HttpStatusCode.NotFound))));
        using var client = new KubernetesApiClient(http, new Uri("https://kube.mock"));
        using var cancel = new CancellationTokenSource();

        var ready = EnvTestEnvironment.WaitForDefaultNamespaceAsync(client, clock, cancel.Token);
        Assert.False(ready.IsCompleted);
        cancel.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ready.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(cancel.Token, error.CancellationToken);
    }

    [EnvTestFact]
    public async Task EnvTest_StartReturnsWithDefaultNamespaceReadyForImmediateCreate()
    {
        await using var environment = new EnvTestEnvironment();
        var config = await environment.StartAsync();
        using var client = new KubernetesApiClient(config);
        var map = new V1ConfigMap { Metadata = new() { Name = "ready", NamespaceProperty = "default" } };
        await client.CreateAsync(map);
        Assert.False(string.IsNullOrEmpty(map.Metadata.Uid));
        Assert.Same(config, await environment.StartAsync());
        await environment.StopAsync();
        Assert.Null(environment.Config);
        Assert.False(environment.IsRunning);
    }

    private sealed class EnvTestFactAttribute : FactAttribute
    {
        public EnvTestFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("KUBEBUILDER_ASSETS")))
                Skip = "Set KUBEBUILDER_ASSETS to run EnvTest integration tests.";
        }
    }
}
