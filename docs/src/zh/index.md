# Cubebuilder

[English](../index.md)

Cubebuilder 是一个基于 .NET 11 的 Kubernetes Operator 开发框架。你可以用 C# 定义资源，编写控制器来处理资源变化。Cubebuilder 会生成 Kubernetes 清单，以及 Native AOT 所需的序列化代码。

## 编写第一个 Operator

从[创建 Operator](getting-started.md) 开始。你会定义 `Memcached` API、生成自定义资源定义（CRD），并在本机运行测试。完成这个示例不需要 Kubernetes 集群。

接下来，在同一个项目里继续练习。

- [编写控制器](controller.md)，记录控制器观察到的值，测试同一请求执行两次时的行为。
- [添加准入规则](webhooks.md)，通过服务端试运行验证默认值。

示例中的 `Memcached` 是一种自定义资源。如果想用容器镜像创建并管理 Deployment，请看 [Deploy Image 插件](plugins.md)。

## 修改现有项目

| 任务 | 指南 |
| --- | --- |
| 添加 API 版本、导入类型或重新生成项目 | [命令行参考](cli.md) |
| 只更新控制器负责的字段 | [服务端应用](server-side-apply.md) |
| 通过缓存读取资源，或连接另一套集群 | [客户端与序列化](runtime.md) |
| 生成 Helm chart 或添加监控面板 | [插件](plugins.md) |

## 部署前检查

Cubebuilder 处于预发布阶段。请检查生成的 RBAC 权限，按应用需求实现控制器和准入逻辑。在集群上测试前，先阅读[已知限制](https://github.com/eimsound/Cubebuilder/blob/main/CHANGELOG.md#known-limitations)。
