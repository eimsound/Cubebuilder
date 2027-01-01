# 客户端与序列化

## 选择客户端

在日常调谐中使用 `manager.Client`。它从 informer 缓存读取有明确类型的对象，写入请求则直接发给 API 服务器。写入成功后，缓存可能仍然返回旧值。如果下一步操作依赖最新数据，用 `manager.ApiReader` 直接读取服务器上的对象。

默认情况下，客户端读取 `UnstructuredObject` 时会绕过缓存。要缓存动态对象，在 `ManagerOptions` 或 `ClusterOptions` 中设置 `CacheUnstructured = true`。如果某类对象每次都需要从服务器读取，将该类型加入 `UncachedTypes`。

## 分页读取资源

通过 `manager.ApiReader` 向 API 服务器分页查询。每次调用 `ListAsync<T>` 返回一页 `ListPage<T>`。处理完当前页再请求下一页，可以限制内存占用。

```csharp
var options = new ControllerRuntime.Client.ListOptions { Namespace = "default", Limit = 16 };
do
{
    var page = await manager.ApiReader.ListAsync<k8s.Models.V1Pod>(options, cancellationToken);
    foreach (var pod in page.Items)
        Console.WriteLine(pod.Metadata.Name);
    options.Continue = page.ContinueToken;
}
while (!string.IsNullOrEmpty(options.Continue));
```

保持命名空间、选择器和每页上限不变。即使当前页没有对象，也要原样传回非空令牌。只有令牌缺失或为空时才算读完。`ResourceVersion` 标识列表快照。若 API 服务器返回 HTTP 410，`ListAsync` 会抛出 `KubeApiException`。需要一致快照时，丢弃已有结果，从第一页重新读取。取消或出错时，不能把已读部分当作完整结果。

缓存读取会按 `Limit` 限制返回数量，令牌为 `continue-not-supported`，传入非空令牌会报错。内存假客户端返回全部匹配对象。用 EnvTest 验证服务端分页。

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

## 用模拟客户端测试子资源

模拟客户端默认将 `autoscaling/v1` 和 `autoscaling/v2` 的 HorizontalPodAutoscaler 状态写入与主资源写入分开。创建后用 `client.Status().UpdateAsync(hpa)` 写入状态。要模拟已有状态的资源，可用 `WithObjects` 预置对象。

在 scheme 中注册自定义资源的 CLR 类型后，客户端可以读取 `[KubebuilderSubresourceScale]`。运行时读不到 `+kubebuilder:subresource:scale` 等源码注释。可以用 `WithCrdYaml` 或 `WithCrdSchemas` 加载生成的 CRD，也可以直接指定路径。

```csharp
using ControllerRuntime.Client;
using KubeMachinery.Schema;

var client = InMemoryFakeClient.Builder()
    .WithScaleSubresource(new GroupVersionKind("example.org", "v1", "Widget"),
        ".spec.pool.size", ".status.ready", ".status.selector")
    .Build();
```

客户端依次查找显式配置、对应版本的 CRD 和 CLR 特性。路径以 `.spec.` 或 `.status.` 开头，按点号分隔。空格和特殊字符按字段名原样匹配，不支持数组索引或通配符展开。读取自定义资源的 Scale 时，期望副本数字段必须存在且非空，选择器是可选的字符串。只注册 Scale 路径而未提供 OpenAPI 模式时，仍沿用 CLR 类型的合并规则。若只在注释中声明了路径，访问真实服务器时可单独传入 `V1Scale`，由服务器映射 CRD 字段。

要测试冲突，先读取 Scale，通过另一次请求修改工作负载，再提交旧的 Scale。单独传入 Scale 时，父对象用于确定请求地址，Scale 请求体中的 `metadata.resourceVersion` 用于检测并发修改，`metadata.uid` 用于检测同名资源被删除后重建。任一条件不匹配时返回 HTTP 409。省略两者即可无条件更新。使用 `MergeFromPatch` 时，设置 `optimisticLock: true` 可在补丁中带上版本。模拟客户端沿用 controller-runtime 的做法，把对 Scale 的 Apply 记为父对象更新。服务端的字段归属、准入和默认值规则需要用真实 API 服务器验证。

测试驱逐时，预置一个带 Ready 状态的运行中 Pod 和同一命名空间内匹配的 `policy/v1` PodDisruptionBudget。将预算的 `status.observedGeneration` 设为其当前代次，并填写 `status.disruptionsAllowed`。值为 `null` 的选择器不匹配任何 Pod，空对象 `{}` 则匹配同一命名空间内的所有 Pod。状态过期或预算耗尽时，驱逐已就绪的 Pod 会返回 HTTP 429。试运行会检查预算且不扣减。服务器先预留驱逐名额再删除 Pod，因此删除冲突后仍可能保留预留记录。

对于未就绪的 Pod，默认策略 `IfHealthyBudget` 在 `currentHealthy >= desiredHealthy` 且 `desiredHealthy > 0` 时允许直接驱逐，无需预留名额。`AlwaysAllow` 对所有未就绪的 Pod 都允许直接驱逐。Kubernetes [先判断这两种情况，再检查代次](https://github.com/kubernetes/kubernetes/blob/master/pkg/registry/core/pod/storage/eviction.go)，因此预算状态过期时仍可能允许驱逐。处于 Pending、Succeeded、Failed 阶段或正在删除的 Pod 会跳过预算检查。

模拟客户端没有负责计算预算的控制器，需要手动设置可用名额和健康状态，清理过期记录。模拟删除支持终结器，未模拟优雅终止或 Pod 的 DisruptionTarget 状态。将 `KUBEBUILDER_ASSETS` 指向包含 `etcd` 和 `kube-apiserver` 的目录，可运行 `EnvTest_ScalePreconditionsAndEvictionReservations`。EnvTest 中也要手动写入状态。要验证根据 `minAvailable` 或 `maxUnavailable` 调谐预算的过程，请使用运行了控制器管理器的集群。
