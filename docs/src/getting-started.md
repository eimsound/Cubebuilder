# Build an operator

Create a project named `demo-operator` with a namespaced resource called `Memcached`. The controller will read that resource. The next guide shows how to update its status.

Use Bash, Git, GNU Make and the .NET 11 SDK. NuGet needs access to the dependencies and runtime packs. You only need a native linker for the optional publish step. These commands use Linux paths.

## Install the CLI

Install the `cubebuilder` .NET global tool from NuGet.org and create an empty directory for the operator. Use `--prerelease` to install the latest available preview from NuGet.org if `0.1.0-preview.3` is not yet listed.

```bash
dotnet tool install --global Cubebuilder --version 0.1.0-preview.3
cubebuilder version

mkdir demo-operator && cd demo-operator
```

Ensure `~/.dotnet/tools` is on your `PATH`. If you are testing an unreleased local checkout instead of NuGet packages, pack the libraries and CLI into a local feed and pass `--runtime-version` as needed.

## Create the API and webhooks

`init` restores `Cubebuilder.KubeMachinery` and `Cubebuilder.ControllerRuntime` from NuGet.org using the CLI's version. Make installs `Cubebuilder.ControllerTools.Cli` (`controller-gen`) in `bin/` on first use. Setting `CONTROLLER_GEN` avoids picking up the Go tool of the same name from your `PATH`.

```bash
cubebuilder init --domain example.io --project-name demo-operator
export CONTROLLER_GEN="$PWD/bin/controller-gen"
cubebuilder create api --group cache --version v1 --kind Memcached
cubebuilder create webhook --group cache --version v1 --kind Memcached \
  --defaulting --programmatic-validation
make manifests
```

The API group is `cache.example.io` and the version is `v1`. Open these files in the operator directory.

| File | What to look for |
| --- | --- |
| `PROJECT` | Project name, API group and plugin settings |
| `Api/V1/Memcached.cs` | The desired state in `MemcachedSpec` and the observed state in `MemcachedStatus` |
| `Controllers/MemcachedReconciler.cs` | A controller that reads the object and handles deletion |
| `Webhooks/V1/MemcachedWebhook.cs` | Methods for defaulting and validation |
| `config/crd/bases/cache.example.io_memcacheds.yaml` | The generated CRD, including its OpenAPI schema |

## Run the tests

```bash
dotnet build DemoOperator.slnx -m:1 -nr:false -warnaserror
dotnet test DemoOperator.slnx --no-build -m:1 -nr:false
```

The local tests use a fake client and call the webhook methods directly. The EnvTest and Kind checks skip when their settings are absent. You can now [write the status update](controller.md) or [set a default value](webhooks.md).

## Publish a native executable

The generated project enables Native AOT by default. On Debian or Ubuntu, install `clang` and `zlib1g-dev` before publishing. This step needs more memory than a managed build.

```bash
make publish
./bin/publish/DemoOperator --help
```

The help output lists the manager's flags. It does not start the controller. Running the manager with webhooks enabled requires a Kubernetes connection and a serving certificate.

The generated Dockerfile runs `/manager` as a non-root user in `mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled` and restores the Cubebuilder packages from NuGet.org during the build stage.
