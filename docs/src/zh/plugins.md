# 插件

下面的例子都在 `cubebuilder init` 创建的项目中运行。安装方式见[快速入门](getting-started.md)。

## 用 Deploy Image 管理 Deployment

如果每个自定义资源实例都要管理一个 Deployment，可以使用 Deploy Image 插件。下例创建 `Worker` API 和运行 Redis 的控制器。请确认项目的 `cache` 组里还没有 `Worker` API。

```bash
cubebuilder create api --plugins=deploy-image/v1-alpha \
  --group cache --version v1 --kind Worker \
  --image=redis:7 --image-container-port=6379
```

插件先运行 `make generate`，再运行 `make manifests`。用 `--make=false` 延后第一个目标，用 `--manifests=false` 延后第二个。查看 `config/samples/` 里的示例，把 `spec.size` 设为期望的副本数。

控制器从管理器的环境变量读取 Redis 镜像。具体变量名见 `config/manager/manager.yaml`。上例在单组项目里使用 `WORKER_IMAGE`，在多组项目里使用 `CACHE_WORKER_IMAGE`。在本地启动管理器时也要设置相应的变量。变量缺失或值为空时，控制器会报告 `ImageNotFound`。

查看 `status.conditions` 时，请分别检查可用性和更新进度。在 Kubernetes 观察到 Deployment 的最新配置之前，`Progressing` 为 `Unknown`，原因为 `DeploymentNotObserved`。随后控制器会报告 Deployment 的更新进度。如果已更新的副本数还未达到期望值，控制器会忽略上一次更新留下的 `NewReplicaSetAvailable` 结果。

## 生成 Helm chart

修改 API 或 Kustomize 配置后，重新生成清单和 chart。安装 Helm 后可以在本地检查结果。

```bash
make manifests
cubebuilder edit --plugins=helm/v2-alpha
helm lint dist/chart
helm template demo dist/chart
```

插件默认将 `config/default` 的内容合并到 `dist/install.yaml`，把 chart 写入 `dist/chart/`，并创建 `.github/workflows/test-chart.yml`。部署前请检查 [Webhook 配置](webhooks.md)。

每次运行都会替换 `dist/chart/templates/` 下自动生成的资源目录和 `_cubebuilder-webhook.tpl`。自定义模板请放在这些目录之外。插件默认保留已有的 `values.yaml` 和 `_helpers.tpl`。传入 `--force` 会覆盖这些文件，但会保留 `Chart.yaml`。

要使用自己合并的清单，请将其保存在 `dist/install.yaml` 以外的路径。下例读取已有文件，把 chart 写入 `charts/chart/`。

```bash
cubebuilder edit --plugins=helm/v2-alpha \
  --manifests=dist/custom.yaml --output-dir=charts
```

[重新生成项目](cli.md)时，CLI 会复用已保存的清单。修改默认 Kustomize 配置后，先重新运行 Helm 插件，再重新生成项目。如果你指定了自定义清单，请先更新对应文件。

### Webhook TLS

对于包含 Webhook 的项目，生成的 chart 默认开启 `webhook.enabled` 和 `certManager.enabled`。请先在集群中安装 cert-manager。此时 chart 使用清单中的 Certificate 和 CA 注入注解，忽略外部 TLS 配置。

要自行管理 TLS，请在 Helm release 所在的命名空间中创建名为 `operator-tls` 的 TLS Secret，包含 `tls.crt` 和 `tls.key`。服务端证书的 DNS 名称必须覆盖 `<渲染后的 Webhook Service 名称>.<命名空间>.svc`。将签发服务端证书的 CA 证书链保存为 PEM 文件，然后运行以下命令。

```bash
helm template demo dist/chart --namespace demo-system \
  --set webhook.enabled=true,certManager.enabled=false \
  --set-string webhook.secretName=operator-tls \
  --set-string webhook.caBundle="$(base64 < ca.pem | tr -d '\r\n')"
```

请将整个 PEM 文件（包括证书的起止标记）编码成单行 Base64 字符串，再填入 `webhook.caBundle`。chart 检查 Secret 名称和 Base64 编码，将该字符串原样传给 Kubernetes，不解析 PEM 或验证证书。安装前请核对 Secret 内容、证书域名和信任链。

管理器以只读方式将已有的 Secret 挂载到配置的证书路径，默认路径为 `/tmp/k8s-webhook-server/serving-certs`。Helm 为变更、验证和 CRD 转换 Webhook 中指向本命名空间 Service 的每个客户端设置 `clientConfig.caBundle`。URL 和跨命名空间 Service 客户端保留原有的 CA 证书链。关闭 cert-manager 也会停用 chart 管理的指标证书。

关闭 cert-manager 后，如果两个外部配置项都省略或设为 `""`，chart 会停用 Webhook。当 `webhook.enabled=true` 时，只提供一项或使用 `false`、`0` 等非字符串值都会导致渲染失败。设置 `webhook.enabled=false` 可以忽略外部配置并停用 Webhook。此时 chart 会移除准入配置、Webhook Service 和 CRD 转换配置，并将管理器的 Webhook 端口设为 `-1`。需要版本转换的 API 应保持 Webhook 开启。

### Kustomize 支持范围

合并默认清单时，插件先在 `bin/` 中查找 `kustomize`，再查找 `PATH`。如果找到可执行文件，就运行 `kustomize build config/default`，否则使用内置实现。

内置实现支持以下 Kustomize v5.8.3 配置。

- `components` 和 `replicas`，其中组件可以使用 `config/components/webhook-ha`
- `configMapGenerator` 和 `secretGenerator`，支持根据内容计算哈希并更新引用
- 内联或文件形式的 `replacements`，支持 `reject` 选择器
- `configurations` 中的 `nameReference` 和 `varReference`，以及 `vars`、`sortOptions` 和 `buildMetadata`

内置实现也会替换 `ephemeralContainers` 中的镜像。如果使用可执行文件或容器形式的 Kustomize 插件，请在外部运行 Kustomize，传入插件所需的参数，再用 `--manifests` 把输出文件交给 Helm 插件。

## 生成 Grafana 仪表盘

```bash
cubebuilder edit --plugins=grafana/v1-alpha
```

将 `grafana/controller-runtime-metrics.json` 和 `grafana/controller-resources-metrics.json` 导入 Grafana，选择已采集相关指标的 Prometheus 数据源。要增加自定义面板，请编辑 `grafana/custom-metrics/config.yaml`，再运行一次命令。配置中有有效指标时，插件会生成 `grafana/custom-metrics/custom-metrics-dashboard.json`。

## 定期更新项目

```bash
cubebuilder edit --plugins=autoupdate/v1-alpha
```

启用前请检查 `.github/workflows/auto_update.yml`。定时任务运行 `alpha update --force --push`，有权写入分支和 Issue。任务只安装一个版本的 CLI。预览版 CLI 生成的工作流带有 `--prerelease`，可以安装更新的预览版。跨版本升级时，请按[升级说明](cli.md)给运行任务的机器准备旧版 CLI。

## 安装外部插件

只安装你信任的插件。Cubebuilder 会在本地运行插件，并向它发送项目文件。插件通过标准输入和输出以 `v1alpha1` JSON 协议与 CLI 通信。

将 `CUBEBUILDER_PLUGINS_PATH` 设为存放插件的目录。每个插件的可执行文件应放在 `$CUBEBUILDER_PLUGINS_PATH/<name>/<version>/<name>`。例如，`$CUBEBUILDER_PLUGINS_PATH/example.io/v1/example.io` 对应的插件名为 `example.io/v1`。在该插件支持的命令中传入 `--plugins=example.io/v1` 即可使用。
