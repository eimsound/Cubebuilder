# Changelog

## 0.1.0-preview.1 - 2026-12-31

First pre-release published to NuGet.org under the `Cubebuilder*` package IDs (`Cubebuilder`, `Cubebuilder.Core`, `Cubebuilder.Plugins`, `Cubebuilder.KubeMachinery`, `Cubebuilder.ControllerRuntime`, `Cubebuilder.ControllerTools`, and `Cubebuilder.ControllerTools.Cli`). See the [quick start](docs/src/getting-started.md) to install the CLI and build an operator.

### Added

- Scaffold .NET 11 operators with `cubebuilder init`, add APIs and webhooks, and replay project configuration from `PROJECT`. Generated managers publish with Native AOT by default.
- Generate CRDs, RBAC, webhook manifests, DeepCopy methods and JSON serialization metadata from C# using the managed `controller-gen` tool.
- Run controllers with cached reads, direct writes, leader election, health probes, metrics and admission or conversion webhooks.
- Use `create api --ssa` to generate typed server-side apply builders and recover fields owned by a manager. Built-in resources also have [apply builders](docs/src/server-side-apply.md).
- Deploy operators with Kustomize overlays or Helm charts. The optional `webhook-ha` component adds a second replica, configures a drain delay and creates a disruption budget.

### Known limitations

- Single-replica webhooks with `failurePolicy: Fail` can interrupt admission during upgrades. Review the [rollout configuration](docs/src/webhooks.md#keep-a-replica-available-during-upgrades) before deployment.
- The controller queue processes ready items in FIFO order. Initial list events can delay new changes during cache startup. [Upstream controller-runtime](https://github.com/kubernetes-sigs/controller-runtime/blob/2d47743cb31c055d319b7d84e71babc85a0b52e6/pkg/controller/controller.go#L271-L287) defaults to a priority queue.
- [`schemapatch`](docs/src/cli.md#patch-existing-crd-schemas) preserves schemas for CRD versions missing from the input code. Review those versions when applying a partial update.
- `alpha generate` uses the default runtime version when replaying a project created with `init --runtime-version`. Check the generated package references and `CONTROLLER_GEN_VERSION` before restoring.
- Cross-version `alpha update` needs the earlier CLI binary. The generated AutoUpdate workflow installs only the current CLI. See [the upgrade instructions](docs/src/cli.md#replay-or-upgrade-a-project) for the local binary layout.
