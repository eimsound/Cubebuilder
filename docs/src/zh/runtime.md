# 客户端与序列化

[English](../runtime.md)

## 选择客户端

在日常调谐中使用 `manager.Client`。它从 informer 缓存读取有明确类型的对象，写入请求则直接发给 API 服务器。写入成功后，缓存可能仍然返回旧值。如果下一步操作依赖最新数据，用 `manager.ApiReader` 直接读取服务器上的对象。

默认情况下，客户端读取 `UnstructuredObject` 时会绕过缓存。要缓存动态对象，在 `ManagerOptions` 或 `ClusterOptions` 中设置 `CacheUnstructured = true`。如果某类对象每次都需要从服务器读取，将该类型加入 `UncachedTypes`。

## 连接第二个集群

`Ctrl.GetConfig()` 读取 `KUBECONFIG` 列出的配置文件。未设置该变量时，运行时优先使用集群内配置。如果没有可用的集群内配置，则读取 `~/.kube/config`。

假设控制器需要监听另一个集群中的 ConfigMap。将该集群的 `KubernetesClientConfiguration` 作为 `remoteConfig` 传给 `Ctrl.NewCluster`，创建独立的客户端和缓存。先注册 informer，把集群加入管理器，再启动管理器。

```csharp
using ControllerRuntime;
using k8s.Models;

await using var remote = Ctrl.NewCluster(remoteConfig);
await using var manager = Ctrl.NewManager(Ctrl.GetConfig());
await remote.Cache.GetInformerAsync<V1ConfigMap>(cancellationToken);
manager.Add(remote);
// Register controllers that use remote.Client or remote.ApiReader.
await manager.StartAsync(cancellationToken);
```

管理器等所有已注册的缓存同步完成后才启动控制器。要访问第二个集群中的对象，使用 `remote.Client` 或 `remote.ApiReader`。调用方负责释放自己添加的集群实例和注入的依赖。如果要设置 `ClusterOptions.HttpClient`，先为该客户端配置身份验证和 TLS。

不使用管理器时，按以下顺序操作。

1. 调用一次 `cluster.StartAsync(token)`，保留返回的任务，关闭时再等待它结束。
2. 等 `cluster.Cache.WaitForCacheSyncAsync(token)` 返回 `true` 后再读取缓存。
3. 关闭时，先取消令牌，等待启动任务结束，再释放集群实例。

## 选择 REST 请求和响应格式

对于支持 Kubernetes Protobuf 的内置 .NET 类型，客户端优先使用该格式。自定义资源、非结构化对象以及 `apiextensions.k8s.io` 和 `apiregistration.k8s.io` 两个 API 组默认使用 JSON。[服务端应用](server-side-apply.md)使用 `application/apply-patch+yaml`。客户端根据服务器返回的 `Content-Type` 选择解码器。

将 `ManagerOptions.TransportOptions` 设为 `ControllerRuntime.Client` 中的 `KubeTransportOptions` 实例。

| 选项 | 用法 |
| --- | --- |
| `DisableProtobuf = true` | 未设置 `ContentType` 时默认使用 JSON。 |
| `ContentType` | 指定写入对象时的请求格式。如果服务器支持 CBOR，可使用 `KubeMachinery.Serialization` 中的 `KubeMediaTypes.Cbor`。 |
| `AcceptContentTypes` | 设置 `Accept` 请求头，单独指定期望的响应格式。 |

使用 CBOR 监听资源变化时，响应的媒体类型必须是 `application/cbor-seq`。如果服务器以 HTTP 415 拒绝 CBOR 写入请求，客户端会将错误返回给调用方，由调用方决定是否重试。后续通过同一个传输实例发出的 CBOR 写入请求会改用 JSON。

## 在本地解码对象

用 `Scheme.CreateDefault()` 创建类型注册表，再调用各个生成的 API 中的 `GroupVersionInfo.AddToScheme(scheme)`。如果要转换为自己的领域模型，先注册目标类型，再用 `AddConversionFunc<TSource, TTarget>` 注册转换函数。用 `AddTypeDefaultingFunc<T>` 注册填充默认值的函数。本地类型转换不会自动注册 CRD 转换 Webhook。

用 `var factory = new CodecFactory(scheme)` 创建编解码器工厂。根据需要的版本选择解码器。

| 解码器 | 结果 |
| --- | --- |
| `factory.UniversalDeserializer()` | 按输入数据中的版本解码，不填充默认值。 |
| `factory.UniversalDecoder(new GroupVersion("apps", "v1"))` | 填充默认值，目标版本为 `apps/v1`。 |
| `factory.UniversalDecoder()` | 输入对象带有版本且未指定目标对象时，目标版本为 `__internal`。未注册内部类型会导致解码失败。 |
| `factory.WithoutConversion().DecoderToVersion(raw, version)` | 跳过默认值填充和类型转换，清除对象的类型元数据。原始 API 组、版本和资源类型保留在 `ActualGvk` 中。 |

默认注册表包含外部版本的模型。如果需要 Kubernetes 服务器的内部类型，请自行提供这些类型并注册相应的转换函数。

要检查 JSON 或 YAML 中的重复键和目标类型未定义的字段，使用 `new CodecFactory(scheme, options => options.Strict = true)`。从 `StrictDecodingException.Errors` 查看各项错误。如果解码器能读取部分数据，还可以从异常的 `DecodedObject` 属性查看结果。

直接用 Kubernetes Protobuf 编码前，先调用 `KubeProtobufSerializer.IsSupported(gvk)` 检查该类型。自定义资源实例没有内置的 Protobuf 模式，可使用 JSON 或 CBOR。
