# Cubebuilder 命令行

请先按[快速入门](getting-started.md)安装 `cubebuilder`。在新目录中运行 `init`，其他命令都在含有 `PROJECT` 文件的 Operator 目录中运行。

## 设置项目默认值

```bash
cubebuilder init --domain example.io --project-name cache-operator \
  --owner "Example" --fetch-deps=false
```

`init` 默认运行 `dotnet restore`。上例用 `--fetch-deps=false` 跳过了这一步。配置好 NuGet 包源后，运行 `dotnet restore CacheOperator.slnx`。如果包源里的版本与当前 CLI 版本不同，请在 `init` 时用 `--runtime-version` 指定版本。这个选项同时设置 `Cubebuilder.KubeMachinery`、`Cubebuilder.ControllerRuntime` 的包版本和 Makefile 里的 `CONTROLLER_GEN_VERSION`。

默认的 `--license apache2` 会把 Apache-2.0 文件头写入 `hack/boilerplate.cs.txt`。用 `--owner` 指定版权人，或用 `--license none` 省略文件头。要自定义文件头，请用 `--license-file` 指定一个文件，内容为以 `/*` 开头、`*/` 结尾的 C# 块注释。这个选项优先于 `--license`。

在文件头模板中保留 `YEAR`。C# 脚手架会把独立的 `YEAR` 替换为本地年份。对于用 `--ssa` 创建的 API，`make manifests` 会重新生成 ApplyConfiguration 文件，把每处 `YEAR` 都替换为当前 UTC 年份，包括单词中的 `YEAR`。

## 选择监听范围和 API 组

管理器默认监听所有命名空间。要限制到单个命名空间，可以在新项目中运行 `init --namespaced`，也可以在已有项目中运行 `edit --namespaced`。如果在生成的 Deployment 之外运行管理器，请用 `WATCH_NAMESPACE` 指定要监听的命名空间。

新 API 默认属于命名空间。要创建集群级资源，请在 `create api` 时传入 `--namespaced=false`。只要项目里还有本地定义的集群级 API，即使它没有控制器，也无法把项目切换到单个命名空间。

添加第二个本地 API 组之前，先运行以下命令。新项目也可以在 `init` 时直接传入 `--multigroup`。

```bash
cubebuilder edit --multigroup
```

## 生成代码和清单

`create api` 默认创建资源类型、控制器和测试。如果只需要新资源类型，传入 `--controller=false`。要使用[服务端应用](server-side-apply.md)，请在首次创建 API 时传入 `--ssa`。

| 命令 | 默认执行 | 延后执行 |
| --- | --- | --- |
| `create api` 创建本地 API | `make generate` | `--make=false` |
| `create webhook` | `make generate` | `--make=false` |
| [Deploy Image 插件](plugins.md) | 先运行 `make generate`，再运行 `make manifests` | `--make=false` 和 `--manifests=false` 分别控制两个目标 |

修改类型后，先运行 `make generate` 更新 DeepCopy 方法和 JSON 元数据，再运行测试。打包或部署前，用 `make manifests` 更新 CRD、RBAC 和 Webhook 配置。`make publish` 会先执行这两个目标，再发布 Native AOT 二进制文件。发布时，`-warnaserror` 会把警告视为错误。

Makefile 优先使用 `PATH` 里的 `controller-gen`，找不到时会把 `Cubebuilder.ControllerTools.Cli` 安装到 `bin/`。如果你也安装了同名的 Go 工具，请把 `CONTROLLER_GEN` 设为 C# 生成器的可执行文件路径。

只更新 API 目录时，运行 `controller-gen object paths="./Api/..."`。如果只需要 JSON 元数据，把 `object` 换成 `object:mode=metadata`。两种模式都会在整个项目中解析引用，并沿所选模型查找序列化所需的类型。例如，模型含有 `IReadOnlyList<Phase>` 成员时，即使 `Phase` 定义在 `Api/` 之外，生成的上下文也会包含 `List<Phase>` 和 `Phase[]`。仅在控制器、指标采集等无关代码中使用的集合不会加入上下文。

为支持 Native AOT，生成器还会在模型引用的 `[JsonExtensionData]`、`[JsonConverter]` 成员声明和转换器实现中查找具体的集合类型。如果应用代码通过 `object` 传入其他运行时类型，请显式注册这些类型由源生成器生成的 JSON 元数据。修改模型或转换器后，重新运行生成命令。

## 添加版本转换 Webhook

假设项目里已有 `cache/v1` 版的 `Memcached`，可以复用现有控制器，添加另一个版本，并把 `v1` 指定为转换中心。

```bash
cubebuilder create api --group cache --version v1beta1 --kind Memcached --controller=false
cubebuilder create webhook --group cache --version v1 --kind Memcached \
  --conversion --spoke v1beta1
make manifests
```

多版本 CRD 必须有且只有一个存储版本。上面的转换命令会把中心版本标记为存储版本。`--spoke` 指定的版本需要与中心版本具有相同的 API 组、资源种类和作用域。对外提供新版本前，请实现并测试 `ConvertTo` 和 `ConvertFrom`。部署设置见 [Webhook 指南](webhooks.md)。

## 使用已有类型

通过组、版本和资源种类指定 Kubernetes 内置类型。下面的命令为 ConfigMap 创建控制器。

```bash
cubebuilder create api --group core --version v1 --kind ConfigMap --resource=false
```

导入外部 API 时，请指定 C# 命名空间和 API 域名。如果类型来自 NuGet 包，还可以提供包名和版本。请把示例参数替换成自己的类型和包信息。

```bash
cubebuilder create api --group platform --version v1 --kind Widget --resource=false \
  --external-api-path Acme.Platform.V1 --external-api-domain acme.io \
  --external-api-module Acme.ExternalApi@1.0.0
```

命令会直接注册类型，跳过 Make。如果只需注册类型，传入 `--controller=false`。每个外部 API 都要使用不同的 CLR 类型。类型需要包含 Kubernetes 元数据，并支持通过源码生成器实现序列化。Webhook 文件、注册代码和路由都使用包含域名的完整组名，例如 `platform.acme.io`。

## CRD 的状态和条件

`crd` 和 `schemapatch` 默认将根对象 `status` 下的直接字段设为可选，即使对应的 C# 成员不可为空。这样，一个控制器可以先[写入部分状态](server-side-apply.md)，其他控制器随后再写入各自管理的字段。通过 C# `required`、`[JsonRequired]`、`[Required]` 或字段级、目录级校验标记显式声明的必填要求仍然生效。`spec`、嵌套对象和列表项中的字段沿用原有规则。

如果 JSON 数组的字段名为 `conditions`，元素类型为 `k8s.Models.V1Condition`，生成 CRD 和提取 ApplyConfiguration 时都默认以 `type` 为映射列表的键。这样，不同控制器可以分别管理各个条件。只指定 `+listType=map` 会保留默认键，只指定 `+listMapKey=reason` 会将键改为 `reason`。使用 `[KubebuilderValidation(ListType = "atomic")]` 后，Kubernetes 会按整个列表管理字段所有权。如果转换器决定了列表的 JSON 表示形式，或标记将字段改为非数组类型，则不应用这些默认值。

每个 `V1Condition` 都必须包含 `lastTransitionTime`、`message`、`reason`、`status` 和 `type`。`message` 可以是空字符串，`observedGeneration` 可省略。

## 更新已有 CRD 的模式定义

如果你自己维护 CRD 文件，可以用 `schemapatch` 更新模式定义。先把结果写入单独的目录，方便对比改动。下例使用项目内的 C# 生成器。如果已将它加入 `PATH`，请把 `bin/controller-gen` 替换为 `controller-gen`。

```bash
bin/controller-gen schemapatch:manifests=config/crd/bases,maxDescLen=0 \
  paths=./... output:schemapatch:dir=./patched
```

生成器只读取指定目录第一层中包含 `apiextensions.k8s.io/v1` CRD 的 `.yaml` 文件。它按组、资源种类和版本匹配模式定义。未匹配版本的模式定义、同一文件中的其他文档、资源名称、存储设置和子资源都会保留。

生成器写入前会校验输入。文件系统出错时，仍有可能只写入部分文件。要在原处更新，请先提交已有文件。生成新 CRD 请用 `crd` 或 `make manifests`。

## 重新生成或升级项目

要查看命令行工具根据 `PROJECT` 生成的内容，请指定一个空目录。

```bash
cubebuilder alpha generate --output-dir ../replayed
```

省略 `--output-dir` 时，工具会在原目录重新生成文件，可能覆盖手动修改。请先提交改动。如果初始化时指定了 `--runtime-version`，重新生成后需要核对包引用和 `CONTROLLER_GEN_VERSION`，因为工具会重新使用默认版本。使用 Helm 的项目还需先[更新合并后的清单](plugins.md)。

要把新生成的文件和手动修改合并，请先切换到 Git 分支，确保工作区干净，再为合并结果选择一个尚未使用的分支名。

```bash
cubebuilder alpha update --output-branch upgraded --dry-run
cubebuilder alpha update --output-branch upgraded
```

三方合并默认用 `PROJECT` 里的 `cliVersion` 作为起始版本，当前运行的 CLI 版本作为目标版本。需要其他版本时，请将相应的可执行文件放到 `$CUBEBUILDER_BINARY_DIR/cubebuilder-<version>`。`--dry-run` 只显示计划，尚未检查这些文件是否存在。使用 `--force` 前请先检查冲突。该选项允许替换同名输出分支，也可能把冲突标记一并提交。
