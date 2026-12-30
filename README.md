<p align="center">
  <img src="docs/src/assets/cube.svg" width="80" alt="">
</p>

<h1 align="center">Cubebuilder</h1>

<p align="center">
  <a href="https://github.com/eimsound/Cubebuilder/actions/workflows/ci.yml"><img src="https://github.com/eimsound/Cubebuilder/actions/workflows/ci.yml/badge.svg?branch=main" alt="CI on main"></a>
</p>

<p align="center">
  <a href="https://eimsound.github.io/Cubebuilder/">Documentation</a> ·
  <a href="https://eimsound.github.io/Cubebuilder/zh/">中文文档</a> ·
  <a href="CONTRIBUTING.md">Contributing</a> ·
  <a href="CHANGELOG.md">Changelog</a>
</p>

Cubebuilder is a framework for building Kubernetes operators in C# with .NET 11. It brings the [Kubebuilder](https://github.com/kubernetes-sigs/kubebuilder) workflow to .NET. Generated operators publish as native executables by default.

Define a custom resource in C# and write a controller that reconciles it. The CLI creates the project, controller and tests. The C# `controller-gen` tool reads your types and generates custom resource definitions, RBAC rules, webhook configurations and serialization code for Native AOT.

## Getting started

Cubebuilder is in pre-release development. The [quick start](docs/src/getting-started.md) builds the CLI and NuGet packages from this checkout. It walks through a `Memcached` API and its tests without a Kubernetes cluster.

To inspect the generated project first, use the .NET 11 SDK and Bash. Run these commands at the root of the repository.

```bash
dotnet build Cubebuilder/Cubebuilder.csproj
cli="$PWD/Cubebuilder/bin/Debug/net11.0/cubebuilder"
cd "$(mktemp -d)"

"$cli" init --domain example.io --project-name demo-operator --fetch-deps=false
"$cli" create api --group cache --version v1 --kind Memcached --make=false
```

Open `Api/V1/Memcached.cs` to edit the resource and `Controllers/MemcachedReconciler.cs` to implement the controller. These commands defer package restore and code generation. Follow the [quick start](docs/src/getting-started.md) in a fresh directory for a buildable project.

## Documentation

- [Write a controller](docs/src/controller.md) and test that a second reconciliation avoids a redundant write.
- [Add an admission webhook](docs/src/webhooks.md) and check its behavior during a rolling upgrade.
- [Use server-side apply](docs/src/server-side-apply.md) to manage individual fields.
- [Use Deploy Image](docs/src/plugins.md#manage-a-deployment-with-deploy-image) to create a controller that manages a Deployment for a container image.

## Use the libraries

You can use [ControllerRuntime](ControllerRuntime/) in an existing .NET project to run controllers, watch resources and serve webhooks. [KubeMachinery](KubeMachinery/) provides the Kubernetes types, schemes and codecs used by the runtime. See [clients and wire formats](docs/src/runtime.md) for an example that watches a second cluster.

[ControllerTools](ControllerTools/) runs at build time. It supports C# attributes and `+kubebuilder` marker comments. For projects that maintain their own CRD manifests, [`schemapatch`](docs/src/cli.md#patch-existing-crd-schemas) updates the schemas in place or writes a separate copy.

## Contributing

See the [contribution guide](CONTRIBUTING.md) for build instructions and tests. Use [GitHub Issues](https://github.com/eimsound/Cubebuilder/issues) for bugs and feature requests. Report suspected vulnerabilities through the [security policy](SECURITY.md).

## License

Cubebuilder uses the [Apache License, Version 2.0](LICENSE). The [third-party notices](THIRD_PARTY_NOTICES.md) list the Kubernetes projects and data used in this port.
