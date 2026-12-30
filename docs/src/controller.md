# Write a controller

[简体中文](zh/controller.md)

Use the `Memcached` API from [Build an operator](getting-started.md). You'll make the controller copy `spec.foo` to `status.observedFoo`. The example records what the controller read. It makes no claim about the health of a Memcached instance.

## Add a status field

Open `Api/V1/Memcached.cs` and add the following property inside `MemcachedStatus`. Keep the generated `Conditions` property. The class already imports `System.Text.Json.Serialization`.

```csharp
[JsonPropertyName("observedFoo")]
public string? ObservedFoo { get; set; }
```

The `[KubebuilderSubresourceStatus]` attribute on `Memcached` enables the `/status` endpoint. The generated controller already requests permission to update it.

## Update status only when the value changes

Open `Controllers/MemcachedReconciler.cs`. The generated `ReconcileAsync` reads the object by namespace and name and returns early if it has disappeared. Replace the `// TODO(user): your logic here` comment with this block. Keep the final `return ReconcileResult.Empty;`.

```csharp
if (resource.Status?.ObservedFoo != resource.Spec.Foo)
{
    resource.Status ??= new();
    resource.Status.ObservedFoo = resource.Spec.Foo;
    await _client.Status().UpdateAsync(resource, cancellationToken: cancellationToken);
}
```

A status update can trigger another reconciliation. Comparing the two values prevents repeated writes when the object already matches. If both are absent, the controller has nothing to write.

## Test the second reconciliation

Open `Tests/Controllers/MemcachedReconcilerTests.cs`. In `ReconcileAsync_ExistingResource_ReturnsEmptyResult`, add `resource.Spec.Foo = "blue";` immediately before `var client = new FakeClientBuilder()`. The fake client copies the object when it builds its store.

After `Assert.Equal(ReconcileResult.Empty, result);`, check the stored status and reconcile again.

```csharp
var request = new ReconcileRequest("default", "test-resource");
var first = await client.GetAsync<Memcached>(request.NamespacedName);
Assert.Equal("blue", first.Status?.ObservedFoo);

await reconciler.ReconcileAsync(request);
var second = await client.GetAsync<Memcached>(request.NamespacedName);
Assert.Equal(first.Metadata.ResourceVersion, second.Metadata.ResourceVersion);
```

Regenerate the C# code and manifests to include the new field, then run the controller tests.

```bash
make generate
make manifests
dotnet test DemoOperator.slnx -m:1 -nr:false \
  --filter 'FullyQualifiedName~MemcachedReconcilerTests'
```

The first assertion checks the value written to the fake client. An unchanged resource version on the second pass verifies that the controller avoided another write. To test what the API server accepts, continue with [admission webhooks](webhooks.md).
