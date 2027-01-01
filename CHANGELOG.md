# Changelog

## 0.1.0-preview.3 - 2027-01-01

- [Page through Kubernetes collections](docs/src/runtime.md#page-through-a-collection) with `manager.ApiReader.ListAsync<T>`. Each response exposes `Items`, `ResourceVersion` and the opaque `ContinueToken`. An expired token propagates HTTP 410 without an unbounded retry.
- Rebuild callers and update custom `IReader` implementations to return `Task<KubeMachinery.Meta.ListPage<T>>` and custom `IInformer<T>.List` implementations to return `ListPage<T>`. The page implements `IReadOnlyList<T>`. Cache reads reject continuation tokens. The in-memory fake now returns all matches, including when a limit is supplied.

## 0.1.0-preview.2 - 2027-01-01

### Upgrading from preview.1

Once the packages are available on NuGet.org, run `dotnet tool update --global Cubebuilder --version 0.1.0-preview.2`. Update the operator's Cubebuilder package references and `CONTROLLER_GEN_VERSION` to the same version. Make reuses an existing `controller-gen`. If you installed it in `bin/`, run `dotnet tool update Cubebuilder.ControllerTools.Cli --tool-path ./bin --version 0.1.0-preview.2`.

Run `make generate` and `make manifests`. Review the CRD diff before applying it, especially where several controllers own conditions. Updating the CLI alone leaves existing project files and workflows unchanged.

### Changes

- [CRD generation and apply extraction](docs/src/cli.md#crd-status-and-conditions) now agree on `conditions` arrays of `V1Condition`. They default to a list map keyed by `type` and honor explicit overrides. Only `lastTransitionTime`, `message`, `reason`, `status` and `type` are required. Controllers can apply partial root status while explicitly required fields and nested validation remain in force.
- `controller-gen object paths="./Api/..."` follows the selected models, extension data and converters. Unrelated collections from other project code no longer enter the Native AOT JSON context. Register extra runtime types passed through `object` explicitly.
- [Unstructured watches](docs/src/controller.md#watch-secondary-resources-without-a-c-model) now pass the explicit group, version and kind to the correct informer for both `Owns` and `Watches`. Typed registrations stay unchanged.
- [Generated Helm charts](docs/src/plugins.md#webhook-tls) can use an existing TLS Secret and a base64-encoded PEM CA bundle for admission and conversion. Cert-manager remains the default. With cert-manager off, omitting both values disables webhooks. Supplying only one with webhooks enabled fails rendering. Keep webhooks enabled for APIs that need conversion.
- The [fake client](docs/src/runtime.md#test-subresources-with-the-fake-client) uses custom Scale paths and returns a conflict for a stale UID or resource version, separates HPA v2 status writes and checks disruption budgets on eviction. Load the generated CRD or supply paths for comment-only markers. Seed budget status yourself. The fake has no disruption controller.
- Generated `make publish` treats warnings as errors. C# scaffold headers end with a newline. ApplyConfiguration headers expand every `YEAR` using UTC.
- Generated workflows pin checkout v7.0.1, setup-dotnet v6.1.0 and helm/kind-action v1.15.2 by commit. Cluster tests use kind v0.33.0 and chart tests use cert-manager v1.22.0 when enabled. Kustomize comparisons and managed-by labels use v5.8.3. The central package list pins `coverlet.collector` 10.1.1.
- The documentation now has separate [English](https://eimsound.github.io/Cubebuilder/) and [Chinese](https://eimsound.github.io/Cubebuilder/zh/) editions with a language switcher.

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
