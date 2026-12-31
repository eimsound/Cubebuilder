# 准入 Webhook

[English](../webhooks.md)

沿用[快速入门](getting-started.md)中的 `demo-operator` 项目，给 `Memcached.spec.foo` 设置默认值，再通过 Kubernetes API 验证。部署时启用双副本，减少滚动升级期间的准入请求失败。

## 设置默认值

快速入门已经创建了变更和验证两种 Webhook。如果项目中只有 `cache.example.io/v1` API，在 Operator 目录下执行一次以下命令。

```bash
cubebuilder create webhook --group cache --version v1 --kind Memcached \
  --defaulting --programmatic-validation
```

打开 `Webhooks/V1/MemcachedWebhook.cs`，在 `DefaultAsync` 中用下面这行代码替换设置默认值的 TODO 注释。保留原来的返回语句。

```csharp
obj.Spec.Foo ??= "demo";
```

创建和更新资源时，API 服务器会调用变更 Webhook。这个示例保留调用方传入的值，包括空字符串。

验证 Webhook 还会处理删除请求。在 `ValidateCreateAsync`、`ValidateUpdateAsync` 和 `ValidateDeleteAsync` 中编写校验规则。返回警告列表时，请求仍会通过。要拒绝请求，请抛出异常。运行时会把异常消息写入响应。

打开 `Tests/Webhooks/V1/MemcachedWebhookTests.cs`，在 `DefaultAsync_AppliesDefaults` 方法的 `await webhook.DefaultAsync(obj);` 后加一条断言。

```csharp
Assert.Equal("demo", obj.Spec.Foo);
```

```bash
make generate
make manifests
dotnet test DemoOperator.slnx --filter 'FullyQualifiedName~MemcachedWebhookTests'
```

这些测试直接调用 C# 方法。后面的服务端试运行还会检查 Service、TLS 证书和准入配置是否生效。

## 检查证书和清单

请使用已安装 cert-manager 的测试集群。`create webhook` 命令会启用默认模板中的 `[WEBHOOK]` 和 `[CERTMANAGER]` 配置。如果你改过 `config/default/kustomization.yaml`，部署前请检查以下几处。

- `resources` 包含 `../webhook` 和 `../certmanager`。
- `patches` 将 `manager_webhook_patch.yaml` 应用到 Deployment。该补丁挂载 `webhook-server-cert` Secret，并把 Webhook 端口设为 `9443`。Service 监听 `443` 端口。
- `replacements` 用 Service 名称和命名空间填充证书的 DNS 名称。两份准入配置都需要 `cert-manager.io/inject-ca-from` 注解。

指标服务通过单独的 `cert_metrics_manager_patch.yaml` 补丁挂载证书。如果要启用双向 TLS，用 `--webhook-client-ca-name` 指定 Webhook 证书目录中的 CA 文件。只有在 API 服务器提供匹配的客户端证书时才启用这个选项。

## 滚动升级时保留可用副本

两种 Webhook 的默认配置都是 `failurePolicy: Fail`。如果 API 服务器无法连接 Webhook，就会拒绝匹配的请求。单副本升级时，Kubernetes 更新 Service 端点期间可能暂时没有可用副本。

在 `config/default/kustomization.yaml` 中，取消 `[WEBHOOK-HA]` 下两行的注释。

```yaml
components:
- ../components/webhook-ha
```

运行 `kustomize build config/default` 并检查输出。下表使用默认项目名前缀。

| 资源 | 检查项 |
| --- | --- |
| `demo-operator-serving-cert` | DNS 名称包含 `demo-operator-webhook-service.demo-operator-system.svc`。 |
| 变更和验证 Webhook 的配置 | 两处证书注入注解都指向 `demo-operator-system/demo-operator-serving-cert`。 |
| `demo-operator-controller-manager` | Deployment 使用两个副本，设置 `maxUnavailable: 0`、`maxSurge: 1` 和 `minReadySeconds: 5`。 |
| `demo-operator-controller-manager-pdb` | PodDisruptionBudget 设置 `minAvailable: 1`。 |

该组件优先将两个 Pod 分散到不同节点。Kubernetes 仍可能把它们调度到同一节点。如果你使用 [Helm chart](plugins.md)，修改 Kustomize 配置后重新运行 `cubebuilder edit --plugins=helm/v2-alpha`。

## 通过 API 服务器验证准入行为

构建包含默认值逻辑的 Operator 镜像，把 `IMG` 设为测试集群能拉取的镜像地址。先运行 `kubectl config current-context` 确认目标集群。部署命令会修改 `config/manager/kustomization.yaml` 中的镜像配置，并将清单应用到当前集群。

```bash
make deploy IMG="${IMG:?Set IMG to your operator image}"
kubectl -n demo-operator-system wait --for=condition=Ready \
  certificate/demo-operator-serving-cert --timeout=120s
kubectl -n demo-operator-system rollout status \
  deployment/demo-operator-controller-manager --timeout=180s
```

发送一次创建请求。服务端试运行不会保存对象。

```bash
kubectl create --dry-run=server -o jsonpath='{.spec.foo}{"\n"}' -f - <<'YAML'
apiVersion: cache.example.io/v1
kind: Memcached
metadata:
  name: admission-check
  namespace: default
spec: {}
YAML
```

预期输出为 `demo`。改用 `spec: {foo: custom}` 再试一次，预期输出为 `custom`。如果 API 服务器报告证书错误，请检查 DNS 名称，并确认 cert-manager 已填充两份 Webhook 配置中的 `clientConfig.caBundle`。

## 检查停机行为

管理器通过 `/readyz` 检查 Webhook 是否开始监听。收到 `SIGTERM` 后，`/readyz` 立即返回 HTTP 500，`/healthz` 在等待停机期间仍返回 HTTP 200。服务器在 HTTP/1.x 响应中加入 `Connection: close`。如果启用了 HTTP/2，服务器还会向 HTTP/2 连接发送 `GOAWAY`。

该组件设置 `--webhook-drain-delay=5s` 和 `terminationGracePeriodSeconds: 30`。升级期间重复执行服务端试运行。如果端点更新耗时超过五秒，请在 `config/components/webhook-ha/manager_webhook_ha_patch.yaml` 中调整延迟。Pod 的终止宽限期要给管理器留出足够时间处理尚未完成的请求。

在使用 Kind v0.33.0 和 Kubernetes v1.37.0 的一次测试中，8 个并发任务在镜像升级和滚动重启期间共发送了 58,956 次创建、更新和删除请求。该次测试没有准入请求失败。采用默认配置前，请在目标集群上验证端点更新所需的时间。
