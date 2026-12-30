# 编写控制器

[English](../controller.md)

沿用[快速入门](getting-started.md)创建的 `Memcached` API，让控制器将 `spec.foo` 写入 `status.observedFoo`。这个字段只记录控制器读到的值，不能用来判断 Memcached 实例是否健康。

## 添加状态字段

打开 `Api/V1/Memcached.cs`，在 `MemcachedStatus` 类中添加以下属性。保留原有的 `Conditions` 属性。文件已导入 `System.Text.Json.Serialization`。

```csharp
[JsonPropertyName("observedFoo")]
public string? ObservedFoo { get; set; }
```

`Memcached` 上的 `[KubebuilderSubresourceStatus]` 特性启用了 `/status` 子资源。生成的控制器已声明更新它所需的权限。

## 只在值发生变化时更新状态

打开 `Controllers/MemcachedReconciler.cs`。生成的 `ReconcileAsync` 会按命名空间和名称读取对象。对象已删除时，方法会提前返回。用下面的代码替换 `// TODO(user): your logic here` 注释，保留末尾的 `return ReconcileResult.Empty;`。

```csharp
if (resource.Status?.ObservedFoo != resource.Spec.Foo)
{
    resource.Status ??= new();
    resource.Status.ObservedFoo = resource.Spec.Foo;
    await _client.Status().UpdateAsync(resource, cancellationToken: cancellationToken);
}
```

更新状态可能再次触发调谐。先比较两个值，能避免控制器反复写入相同的状态。如果两个字段都没有值，控制器也会跳过写入。

## 验证第二次调谐

打开 `Tests/Controllers/MemcachedReconcilerTests.cs`，找到 `ReconcileAsync_ExistingResource_ReturnsEmptyResult`。在 `var client = new FakeClientBuilder()` 前一行加入 `resource.Spec.Foo = "blue";`。模拟客户端在构建时会复制传入的对象，因此要先赋值。

在 `Assert.Equal(ReconcileResult.Empty, result);` 后面加入以下代码，检查已保存的状态，再调谐一次。

```csharp
var request = new ReconcileRequest("default", "test-resource");
var first = await client.GetAsync<Memcached>(request.NamespacedName);
Assert.Equal("blue", first.Status?.ObservedFoo);

await reconciler.ReconcileAsync(request);
var second = await client.GetAsync<Memcached>(request.NamespacedName);
Assert.Equal(first.Metadata.ResourceVersion, second.Metadata.ResourceVersion);
```

重新生成 C# 代码和清单，让它们包含新增的字段，再运行控制器测试。

```bash
make generate
make manifests
dotnet test DemoOperator.slnx -m:1 -nr:false \
  --filter 'FullyQualifiedName~MemcachedReconcilerTests'
```

第一条断言检查模拟客户端保存的值。第二次调谐后，资源版本保持不变，说明控制器没有重复写入。要验证 API 服务器如何处理请求，请继续阅读[准入 Webhook](webhooks.md)。
