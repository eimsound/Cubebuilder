# 创建 Operator

[English](../getting-started.md)

在 `demo-operator` 项目中创建一种名为 `Memcached` 的命名空间级资源。生成的控制器会读取该资源。下一篇指南介绍如何更新它的状态。

本例使用 Linux 路径。请准备 Bash、Git、GNU Make 和 .NET 11 SDK，确保 NuGet 能获取依赖包和运行时包。只有最后可选的原生发布步骤需要本机链接器。

## 构建命令行工具和包

从 [Cubebuilder 源码](https://github.com/eimsound/Cubebuilder)根目录开始。首个版本发布前，需要在本地打包。请在同一个终端中依次执行下列命令。

```bash
root=$PWD
workspace=$(mktemp -d)
mkdir -p "$workspace/feed" "$workspace/operator"
dotnet build Cubebuilder/Cubebuilder.csproj -m:1 -nr:false -warnaserror
cli="$root/Cubebuilder/bin/Debug/net11.0/cubebuilder"
"$cli" version

for pkg in KubeMachinery ControllerRuntime ControllerTools.Cli; do
  dotnet pack "$pkg" -c Release -o "$workspace/feed" -m:1 -nr:false -warnaserror
done
cd "$workspace/operator"
```

请把 Operator 项目放在 Cubebuilder 仓库之外，否则它会继承仓库的集中包版本设置，还原依赖时可能出现 `NU1008`。如果需要长期保留示例，请将整个工作目录移到固定位置，并同步修改 `NuGet.Config` 中的绝对路径。

## 设置 NuGet 包源

在新建的 Operator 目录中执行下面的命令。NuGet 会从本地包源获取两个库和 C# 生成器，从 nuget.org 获取其他依赖。如果设置过 `NUGET_PACKAGES`，先在当前终端取消它，让项目使用独立的包缓存。

```bash
cat > NuGet.Config <<EOF
<configuration>
  <config><add key="globalPackagesFolder" value="$workspace/packages" /></config>
  <packageSources>
    <clear />
    <add key="workspace" value="$workspace/feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="workspace">
      <package pattern="KubeMachinery" />
      <package pattern="ControllerRuntime" />
      <package pattern="ControllerTools.Cli" />
    </packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
EOF
```

## 创建 API 和 Webhook

`init` 会还原项目依赖。首次运行时，Make 会将 .NET 版 `controller-gen` 安装到 `bin/`。指定 `CONTROLLER_GEN` 可以避免误用 `PATH` 中同名的 Go 工具。

```bash
"$cli" init --domain example.io --project-name demo-operator
export CONTROLLER_GEN="$PWD/bin/controller-gen"
"$cli" create api --group cache --version v1 --kind Memcached
"$cli" create webhook --group cache --version v1 --kind Memcached \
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

生成的 Dockerfile 使用 `mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled` 镜像，以非 root 用户运行 `/manager`。上文的临时包源路径只在本机有效。构建容器时，请确保构建阶段也能访问这些包。
