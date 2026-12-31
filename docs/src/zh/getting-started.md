# 创建 Operator

在 `demo-operator` 项目中创建一种名为 `Memcached` 的命名空间级资源。生成的控制器会读取该资源。下一篇指南介绍如何更新它的状态。

本例使用 Linux 路径。请准备 Bash、Git、GNU Make 和 .NET 11 SDK，确保 NuGet 能获取依赖包和运行时包。只有最后可选的原生发布步骤需要本机链接器。

## 安装命令行工具

从 NuGet.org 安装 `cubebuilder` 全局工具，并新建一个空目录存放 Operator 项目。如果 NuGet.org 上还没有 `0.1.0-preview.2`，可将 `--version 0.1.0-preview.2` 换成 `--prerelease`，安装已发布的最新预览版。

```bash
dotnet tool install --global Cubebuilder --version 0.1.0-preview.2
cubebuilder version

mkdir demo-operator && cd demo-operator
```

请确保 `~/.dotnet/tools` 已加入 `PATH`。如果你要测试尚未发布的本地源码，可将类库和 CLI 打包到本地包源，并在需要时通过 `--runtime-version` 指定版本。

## 创建 API 和 Webhook

`init` 会按当前 CLI 的版本从 NuGet.org 还原 `Cubebuilder.KubeMachinery` 和 `Cubebuilder.ControllerRuntime`。首次运行 Make 时，它会自动把 `Cubebuilder.ControllerTools.Cli`（`controller-gen`）安装到 `bin/`。指定 `CONTROLLER_GEN` 可以避免误用 `PATH` 中同名的 Go 工具。

```bash
cubebuilder init --domain example.io --project-name demo-operator
export CONTROLLER_GEN="$PWD/bin/controller-gen"
cubebuilder create api --group cache --version v1 --kind Memcached
cubebuilder create webhook --group cache --version v1 --kind Memcached \
  --defaulting --programmatic-validation
make manifests
```

生成的 API 组为 `cache.example.io`，版本为 `v1`。在 Operator 目录中查看以下文件。

| 文件 | 主要内容 |
| --- | --- |
| `PROJECT` | 项目名称、API 组和插件设置 |
| `Api/V1/Memcached.cs` | `MemcachedSpec` 定义期望状态，`MemcachedStatus` 记录观察结果 |
| `Controllers/MemcachedReconciler.cs` | 读取对象，处理对象已删除的情况 |
| `Webhooks/V1/MemcachedWebhook.cs` | 设置默认值和校验请求的方法 |
| `config/crd/bases/cache.example.io_memcacheds.yaml` | 生成的 CRD 和 OpenAPI 模式 |

## 运行测试

```bash
dotnet build DemoOperator.slnx -m:1 -nr:false -warnaserror
dotnet test DemoOperator.slnx --no-build -m:1 -nr:false
```

本地测试使用模拟客户端，直接调用 Webhook 方法。未提供环境配置时，测试会跳过 EnvTest 和 Kind 检查。接下来可以[编写状态更新逻辑](controller.md)，或者[设置默认值](webhooks.md)。

## 发布原生可执行文件

生成的项目默认启用 Native AOT。在 Debian 或 Ubuntu 上发布前，先安装 `clang` 和 `zlib1g-dev`。原生发布比普通的 .NET 构建占用更多内存。

```bash
make publish
./bin/publish/DemoOperator --help
```

帮助命令会列出管理器支持的参数，不会启动控制器。启用 Webhook 后，管理器启动时需要连接 Kubernetes 并加载服务端证书。

生成的 Dockerfile 使用 `mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled` 镜像，以非 root 用户运行 `/manager`，并在构建阶段从 NuGet.org 还原 Cubebuilder 依赖包。
