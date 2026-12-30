# Contributing to Cubebuilder

Good first contributions include a regression fix with a focused test, a smaller reproduction of a scaffolding bug, or a correction to the [operator walkthrough](docs/src/getting-started.md).

For a suspected vulnerability, follow the [security policy](SECURITY.md) before opening a public issue or pull request.

## Report a bug or propose a feature

Search existing issues for the same behavior. For a new bug report, include the commit or package version and a minimal example using synthetic data. For a feature request, describe what you want to accomplish and show how the CLI, C# API or generated manifest would look.

## Choose where to make the change

| If the change affects | Start in | Run tests in |
| --- | --- | --- |
| Kubernetes types, schemes, serialization or field ownership | `KubeMachinery` | `KubeMachinery.Tests` |
| Clients, caches, reconciliation, leader election or webhooks | `ControllerRuntime` | `ControllerRuntime.Tests` |
| Markers, CRDs, RBAC or generated C# | `ControllerTools`, `ControllerTools.Cli` | `ControllerTools.Tests` |
| PROJECT files, scaffolding or plugin contracts | `Cubebuilder.Core` | `Cubebuilder.Core.Tests` |
| Operator templates, manifests or optional plugins | `Cubebuilder.Plugins` | `Cubebuilder.Plugins.Tests` |
| CLI commands or full operator workflows | `Cubebuilder` | `Cubebuilder.Tests` |

## Run a focused check

Create a branch from `main` in your fork. Use the .NET 11 SDK and run commands from the repository root. A regular build uses the checked-in generated sources. The Go checkouts under `ref/` are optional for that build.

For example, to check serialization metadata, build the relevant test project and run one test.

```bash
dotnet build KubeMachinery.Tests/KubeMachinery.Tests.csproj -m:1 -nr:false -warnaserror
dotnet test KubeMachinery.Tests/KubeMachinery.Tests.csproj --no-build -m:1 -nr:false \
  --filter 'FullyQualifiedName~AdditionalWireTypesHaveGeneratedMetadata'
```

Replace the project and filter with the ones you need. Rebuild after editing source when using `--no-build`. Omit the filter to run the entire test project.

## Match upstream behavior

- For a behavioral change, identify the corresponding Go implementation or test. Link to the exact upstream revision and describe the observable difference. The [third-party notices](THIRD_PARTY_NOTICES.md#kubernetes-projects) link to the upstream revisions.
- Add a regression test that demonstrates the problem and checks the corrected behavior. For a generator change, include the smallest C# input that reproduces it and check the generated output.
- Keep shared Kubernetes contracts in `KubeMachinery`. Use public APIs across module boundaries. Keep `ControllerRuntime`, `ControllerTools` and `Cubebuilder.Core` independent of each other. During pre-release development, fix incorrect contracts directly and update their callers and templates together.
- For checked-in generated files, edit the [generator or its inputs](THIRD_PARTY_NOTICES.md#generated-kubernetes-data), regenerate the output and include both changes. Record the command and input versions in the pull request.

## Check the affected workflow

The [CI workflow](.github/workflows/ci.yml) builds the solution in Release mode and treats warnings as errors. Pull requests run tests in all six projects, skipping the two classes that publish native binaries. To run the same checks locally, use Git, GNU Make and the .NET 11 SDK.

```bash
dotnet restore Cubebuilder.slnx -warnaserror
dotnet build Cubebuilder.slnx -c Release --no-restore -m:2 -nr:false -warnaserror
dotnet test Cubebuilder.slnx -c Release --no-build -m:1 -nr:false \
  --filter 'FullyQualifiedName!~ControllerTools.Tests.DeepCopyNativeTests&FullyQualifiedName!~Cubebuilder.Tests.EndToEndOperatorTests'
```

Pushes to `main` and manual CI runs include `DeepCopyNativeTests` and `EndToEndOperatorTests`. These tests publish and run the CLI, generated operators and a DeepCopy example with Native AOT. They require more CPU and memory and may download compiler and runtime packs from NuGet.

On Debian or Ubuntu, install `clang` and `zlib1g-dev` for Native AOT. After building the solution, run the full suite with this command.

```bash
dotnet test Cubebuilder.slnx -c Release --no-build -m:1 -nr:false
```

CI runs without EnvTest or Kind. For changes that need additional checks, use the following settings.

- For runtime or serializer changes, check the affected Native AOT path. Keep Roslyn in the build-time generator. Resolve trimming and AOT diagnostics (`IL2xxx` and `IL3xxx`) without suppressing them.
- For CLI or template changes, try the [local package walkthrough](docs/src/getting-started.md) in a fresh directory. Check the generated project, manifests and tests.
- For Kustomize comparisons, put [Kustomize v5.8.1](https://github.com/kubernetes-sigs/kustomize/releases/tag/kustomize%2Fv5.8.1) first on `PATH`. CI uses this version because the generated `app.kubernetes.io/managed-by` label includes the version number.
- For Helm comparisons, set `CUBEBUILDER_HELM` and `CUBEBUILDER_CLI` to absolute executable paths. Some comparisons only run when these tools are present.
- Set `KUBEBUILDER_ASSETS` to the directory containing `kube-apiserver` and `etcd` for EnvTest.
- For Kind, set `CUBEBUILDER_E2E=true`, `KIND_CLUSTER` to the cluster name without the `kind-` prefix, `KUBECTL` to the executable path and `KUBECONFIG` to the cluster configuration. Use an isolated test cluster for live checks. The generated Kind connectivity test only runs `kubectl cluster-info`. Describe any additional operator behavior you verified on the cluster.

To check the CLI as a native executable, run the following commands from the repository root.

```bash
dotnet publish Cubebuilder/Cubebuilder.csproj -c Release -p:PublishAot=true -warnaserror -o bin/cli
./bin/cli/cubebuilder version
```

For documentation changes, follow the [Zensical preview and build instructions](docs/README.md).

## Submit a pull request

Open a pull request against `main` and link any related issue. Keep it focused on one change. Explain the behavior before and after, list the checks you ran and mention anything you could not verify. Update the [unreleased changelog](CHANGELOG.md#unreleased) for user-visible changes. For documentation edits, check the affected instructions and links.

Cubebuilder uses the [Apache License, Version 2.0](LICENSE). Only submit material you have the right to contribute. Preserve applicable upstream notices and identify the source of adapted material.
