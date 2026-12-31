# Cubebuilder CLI

Install `cubebuilder` from [Getting started](getting-started.md). Run `init` in a new directory. Run the other commands in the operator directory that contains `PROJECT`.

## Set project defaults

```bash
cubebuilder init --domain example.io --project-name cache-operator \
  --owner "Example" --fetch-deps=false
```

By default, `init` runs `dotnet restore`. With `--fetch-deps=false`, configure your NuGet sources and run `dotnet restore CacheOperator.slnx` yourself. If your feed contains a different version, pass `--runtime-version` to `init`. The CLI uses that version for `Cubebuilder.KubeMachinery`, `Cubebuilder.ControllerRuntime` and the Makefile's `CONTROLLER_GEN_VERSION` (defaulting to the running CLI version).

The default `--license apache2` writes an Apache-2.0 header to `hack/boilerplate.cs.txt`. Use `--owner` for the copyright holder or `--license none` to omit the header. A custom `--license-file` takes precedence over `--license`. Supply a C# block comment enclosed in `/*` and `*/`.

Keep `YEAR` in the header template. The C# scaffold replaces standalone `YEAR` with the local year. For APIs created with `--ssa`, `make manifests` regenerates ApplyConfiguration files using the current UTC year for every occurrence of `YEAR`, even inside a word.

## Choose scope and API groups

The manager watches all namespaces by default. To restrict it to one namespace, use `init --namespaced` or `edit --namespaced`. If you run the manager outside its generated Deployment, set `WATCH_NAMESPACE` to the namespace you want to watch.

A new API is namespaced by default. Use `create api --namespaced=false` for a cluster-scoped resource. A local cluster-scoped API prevents switching to a namespaced project even if it has no controller.

Before adding a second local API group, run the following command. For a new project, you can pass `--multigroup` to `init` instead.

```bash
cubebuilder edit --multigroup
```

## Generate code and manifests

`create api` creates a resource type, controller and tests by default. To generate a new resource without a controller, add `--controller=false`. To opt into [server-side apply](server-side-apply.md), pass `--ssa` when you first create the API.

| Command | What runs by default | How to defer it |
| --- | --- | --- |
| `create api` for a new local API | `make generate` | `--make=false` |
| `create webhook` | `make generate` | `--make=false` |
| [Deploy Image](plugins.md) | `make generate` then `make manifests` | `--make=false` and `--manifests=false` control separate targets |

After editing a type, run `make generate` to refresh DeepCopy methods and JSON metadata before testing. Run `make manifests` to refresh CRDs, RBAC and webhook configurations before packaging or deploying. `make publish` runs both targets, then publishes the Native AOT binary with warnings treated as errors (`-warnaserror`).

The Makefile uses `controller-gen` on `PATH` or installs `Cubebuilder.ControllerTools.Cli` in `bin/`. If you also use the Go tool with the same name, point `CONTROLLER_GEN` at the C# executable.

To regenerate just the API directory, run `controller-gen object paths="./Api/..."`. Use `object:mode=metadata` for JSON metadata alone. Both modes resolve references across the project and follow the selected models to their wire types. For example, an `IReadOnlyList<Phase>` member includes `List<Phase>` and `Phase[]` even when `Phase` lives outside `Api/`. Collections used only by controllers, metrics or other unrelated code stay out of the generated context.

For Native AOT, the generator also looks for closed collection types in reachable `[JsonExtensionData]` and `[JsonConverter]` member declarations and converter implementations. If application code supplies another runtime type through an `object` slot, register its source-generated JSON metadata explicitly. Re-run generation after changing the model or its converters.

## Add a conversion webhook

Suppose `cache/v1` already defines `Memcached`. Add another version without a second controller, then use `v1` as the conversion hub.

```bash
cubebuilder create api --group cache --version v1beta1 --kind Memcached --controller=false
cubebuilder create webhook --group cache --version v1 --kind Memcached \
  --conversion --spoke v1beta1
make manifests
```

A multi-version CRD needs exactly one storage version. The conversion command marks the hub as the storage version. The spoke must have the same group, kind and scope. Implement and test `ConvertTo` and `ConvertFrom` before serving the new version. See [Webhooks](webhooks.md) for deployment settings.

## Use an existing type

To watch a built-in type, supply its group, version and kind. For example, this creates a controller for Kubernetes ConfigMaps.

```bash
cubebuilder create api --group core --version v1 --kind ConfigMap --resource=false
```

For an external API, specify the C# namespace and API domain. If a NuGet package provides the type, include its package ID and version. Replace the example values with your own.

```bash
cubebuilder create api --group platform --version v1 --kind Widget --resource=false \
  --external-api-path Acme.Platform.V1 --external-api-domain acme.io \
  --external-api-module Acme.ExternalApi@1.0.0
```

The CLI registers the type directly and skips Make. Add `--controller=false` for registration alone. Each external API needs a distinct CLR type with Kubernetes metadata and source-generated serialization. Webhook files, registrations and routes use the full group, such as `platform.acme.io`.

## CRD status and conditions

Both `crd` and `schemapatch` make direct fields of the root `status` object optional by default, even for non-nullable C# members. This lets a controller [apply part of the status](server-side-apply.md) before another controller writes its fields. Explicit requirements such as C# `required`, `[JsonRequired]`, `[Required]` and field or directory validation markers still apply. Fields in `spec`, nested objects and list items keep their usual rules.

CRD generation and ApplyConfiguration extraction treat a JSON array named `conditions` with elements of type `k8s.Models.V1Condition` as a list map keyed by `type`. This lets controllers own individual conditions. Specifying only `+listType=map` keeps the default key. Specifying only `+listMapKey=reason` changes the key to `reason`. With `[KubebuilderValidation(ListType = "atomic")]`, a manager owns the entire list. These defaults do not apply when a converter controls the list's JSON representation or a marker changes it to a non-array type.

Each `V1Condition` requires `lastTransitionTime`, `message`, `reason`, `status` and `type`. The message may be empty. `observedGeneration` is optional.

## Patch existing CRD schemas

Use `schemapatch` when you maintain your own CRD files. Write the result to a separate directory and review the diff. This example uses the local C# generator. If you installed it on `PATH`, replace `bin/controller-gen` with `controller-gen`.

```bash
bin/controller-gen schemapatch:manifests=config/crd/bases,maxDescLen=0 \
  paths=./... output:schemapatch:dir=./patched
```

The generator reads top-level `.yaml` files containing `apiextensions.k8s.io/v1` CRDs. It updates schemas that match a group, kind and version. It preserves unmatched version schemas, other documents in the file, names, storage settings and subresources.

The generator validates inputs before writing. A filesystem error can still leave a partial update, so commit your files before editing in place. Use `crd` or `make manifests` to generate new CRDs.

## Replay or upgrade a project

To inspect what the CLI would generate from `PROJECT`, choose an empty output directory.

```bash
cubebuilder alpha generate --output-dir ../replayed
```

Without `--output-dir`, the CLI regenerates files in place and can overwrite manual edits. Commit your changes first. If you used `init --runtime-version`, check the package references and `CONTROLLER_GEN_VERSION` after replay. The CLI uses the default version again. For Helm projects, [refresh the manifest bundle](plugins.md) before replay.

To merge regenerated files with your changes, start on a Git branch with a clean working tree. Choose an unused branch name for the result.

```bash
cubebuilder alpha update --output-branch upgraded --dry-run
cubebuilder alpha update --output-branch upgraded
```

The three-way merge uses `cliVersion` in `PROJECT` as the starting version and the running CLI as the target. Place any other required executable at `$CUBEBUILDER_BINARY_DIR/cubebuilder-<version>`. The dry run prints the plan before checking for those binaries. Review conflicts before using `--force`, which can replace an existing output branch and commit conflict markers.
