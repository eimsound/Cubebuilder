# 服务端应用

[English](../server-side-apply.md)

服务端应用（Server-Side Apply，简称 SSA）让控制器只管理 Kubernetes 对象中的指定字段。例如，一个控制器可以管理 `Worker` 的 `spec.foo`，把其余字段留给其他控制器。Kubernetes 在 `metadata.managedFields` 中记录每个字段的归属。

## 为自定义资源生成构建器

在新的工作目录中按[创建 Operator](getting-started.md) 的步骤操作，完成 NuGet 包源配置后停下。在 `NuGet.Config` 所在的目录中，创建 `apply-demo` 项目和 `Worker` API。

```bash
"$cli" init --domain example.io --project-name apply-demo
export CONTROLLER_GEN="$PWD/bin/controller-gen"
"$cli" create api --group cache --version v1 --kind Worker --ssa
make manifests
```

CLI 在 `PROJECT` 中记录 `ssa: true`，为 API 包和类型添加标记，并在 Makefile 中加入 `applyconfiguration` 生成器。在这个项目中，`make manifests` 会将构建器写入 `Api/V1/applyconfiguration/`。每次修改 API 后，重新运行这条命令。

创建 API 时用 `--ssa` 启用构建器。用不到时省略这个参数，CLI 不接受 `--ssa=false`。不能用 `--force` 为已有的 API 启用 SSA。导入外部 API 或使用 DeployImage 插件时也不能指定 `--ssa`。

首次在某个 API 包中启用构建器时，CLI 会给同包中已登记但未启用 SSA 的其他资源类型加上 `// +kubebuilder:ac:generate=false`。如果需要手动修改标记或 Makefile，CLI 会给出警告。根据 `PROJECT` 重新生成项目时，CLI 会保留这项设置。

## 在调谐循环中写入字段

下例中的 `client` 是一个 `IKubeClient` 实例。控制器要修改 `default` 命名空间中名为 `worker` 的 `Worker` 对象，将示例字段 `spec.foo` 设为 `active`。

```csharp
using ApplyDemo.Api.V1.ApplyConfiguration;
using ControllerRuntime.Client;

var desired = WorkerApplyConfiguration.Create("worker", "default")
    .WithSpec(WorkerSpecApplyConfiguration.Create().WithFoo("active"));
await client.ApplyAsync(desired, new ApplyOptions { FieldManager = "worker-controller" });
```

同一个控制器每次调谐都应使用相同的 `FieldManager`。写入成功后，`ApplyAsync` 会把服务器响应写回 `desired`。如果下次直接提交这个对象，控制器可能会接管原本无意管理的字段。

下次写入时，可以重新构造一份配置，也可以用 `WorkerApplyConfiguration.Extract(live, "worker-controller")` 从集群中的对象提取该管理者拥有的字段。修改提取出的配置后，再调用 `ApplyAsync`。

| 提交的内容 | Kubernetes 的处理方式 |
| --- | --- |
| 显式指定 `0` 或 `false` | 将字段设为该值。 |
| 省略该管理者先前拥有的字段 | 该管理者放弃字段所有权。如果没有其他管理者拥有该字段，Kubernetes 可能会将它删除。 |
| 修改其他管理者拥有的字段 | 返回冲突错误。先确认应由哪个控制器管理该字段，再决定是否用 `Force = true` 接管。 |

## 写入状态和副本数

为状态单独构造配置，用 `client.Status().ApplyAsync` 写入。如果 API 启用了相应的子资源，可以用 `ExtractStatus` 或 `ExtractScale` 提取该管理者在子资源上拥有的字段。

要修改 `scale` 子资源，调用 `client.SubResource("scale").ApplyAsync(parent, scale, options)`。其中，`parent` 是父资源的配置，`scale` 是一个 `KubeMachinery.Apply.Builtins.Autoscaling.V1.ScaleApplyConfiguration` 实例。

## 写入内置资源或动态资源

`KubeMachinery.Apply.Builtins` 为 158 个顶层类型提供构建器，包括 `APIService`、`Scale` 和 `DeleteOptions`。字段提取方法与 `client-go/applyconfigurations` 一致。支持提取的类型可以使用 `Extract` 或 `ExtractFrom`，部分类型还提供子资源专用方法。

下例设置 `worker-settings` 这个 ConfigMap 中的一项数据。

```csharp
using ControllerRuntime.Client;
using KubeMachinery.Apply.Builtins.Core.V1;

var settings = ConfigMapApplyConfiguration.Create("worker-settings", "default")
    .WithData(new Dictionary<string, string> { ["mode"] = "active" });
await client.ApplyAsync(settings, new ApplyOptions { FieldManager = "worker-controller" });
```

对于动态资源，构造一个只包含资源标识和待管理字段的 `UnstructuredObject`，再将其传给 `KubeMachinery.Apply.ApplyConfiguration.FromUnstructured`。

## 测试字段归属

如果手头有 CRD 对象，用 `FakeClientBuilder.WithCrdSchemas(...)` 注册。对于 YAML 文档，使用 `WithCrdYaml(...)`。模拟客户端根据 CRD 的 OpenAPI v3 模式合并列表和映射，并记录字段归属。服务端默认值和准入规则需要用真实的 API 服务器验证。
