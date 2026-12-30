# Cubebuilder

[简体中文](zh/index.md)

Cubebuilder helps you write Kubernetes operators in C# on .NET 11. You define a resource and write the controller that reconciles it. Cubebuilder generates the Kubernetes manifests and the code that serializes your types under Native AOT.

## Your first operator

Start with [Build an operator](getting-started.md). You'll create a `Memcached` API, generate a custom resource definition (CRD) and run the tests on your machine. You can finish the example without a Kubernetes cluster.

Continue in the same project.

- [Write a controller](controller.md) that records what it observed, then test what happens when Kubernetes sends the same request twice.
- [Add admission rules](webhooks.md) and verify a default value with a server-side dry run.

The example uses a custom resource called `Memcached`. To run a container image and manage a Deployment, try the [Deploy Image plugin](plugins.md).

## Work with an existing project

| Task | Guide |
| --- | --- |
| Add API versions, import types or regenerate a project | [CLI reference](cli.md) |
| Update only the fields your controller owns | [Server-side apply](server-side-apply.md) |
| Read through the cache or connect to another cluster | [Clients and wire formats](runtime.md) |
| Build a Helm chart or add dashboards | [Plugins](plugins.md) |

## Before you deploy

Cubebuilder is in pre-release development. Review the generated RBAC rules and implement the reconciliation and admission logic for your application. Read the [known limitations](https://github.com/eimsound/Cubebuilder/blob/main/CHANGELOG.md#known-limitations) before testing on a cluster.
