using ControllerRuntime.Client;
using ControllerRuntime.EnvTest;
using k8s.Models;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed partial class ProductionHardeningTests
{
    [EnvTestFact]
    public async Task EnvTest_ApiReaderPagesSeventeenPodsAtOneResourceVersion()
    {
        await using var environment = new EnvTestEnvironment();
        var config = await environment.StartAsync();
        using var client = new KubernetesApiClient(config);
        await client.CreateAsync(new V1ServiceAccount
        {
            Metadata = new() { Name = "default", NamespaceProperty = "default" }
        });
        for (var i = 0; i < 17; i++)
        {
            await client.CreateAsync(new V1Pod
            {
                Metadata = new() { Name = $"pod-{i:D2}", NamespaceProperty = "default" },
                Spec = new() { Containers = [new() { Name = "worker", Image = "example.invalid/worker:1" }] }
            });
        }

        await using var manager = Ctrl.NewManager(config);
        IReader reader = manager.ApiReader;
        var options = new ListOptions { Namespace = "default", Limit = 16 };
        var first = await reader.ListAsync<V1Pod>(options);
        Assert.Equal(Enumerable.Range(0, 16).Select(i => $"pod-{i:D2}"), first.Items.Select(p => p.Metadata.Name));
        Assert.False(string.IsNullOrEmpty(first.ResourceVersion));
        Assert.False(string.IsNullOrEmpty(first.ContinueToken));
        Assert.Null(options.Continue);

        options.Continue = first.ContinueToken;
        var last = await reader.ListAsync<V1Pod>(options);
        Assert.Equal("pod-16", Assert.Single(last.Items).Metadata.Name);
        Assert.Equal(first.ResourceVersion, last.ResourceVersion);
        Assert.True(string.IsNullOrEmpty(last.ContinueToken));

        var empty = await reader.ListAsync<V1Pod>(new()
        {
            Namespace = "default", Limit = 16, FieldSelector = "metadata.name=absent"
        });
        Assert.Empty(empty.Items);
        Assert.False(string.IsNullOrEmpty(empty.ResourceVersion));
        Assert.True(string.IsNullOrEmpty(empty.ContinueToken));
    }
}
