# Build an operator

[简体中文](zh/getting-started.md)

Create a project named `demo-operator` with a namespaced resource called `Memcached`. The controller will read that resource. The next guide shows how to update its status.

Use Bash, Git, GNU Make and the .NET 11 SDK. NuGet needs access to the dependencies and runtime packs. You only need a native linker for the optional publish step. These commands use Linux paths.

## Build the CLI and packages

Start at the root of a [Cubebuilder checkout](https://github.com/eimsound/Cubebuilder). Keep the same shell open throughout the guide. Until the first release, build the packages locally.

```bash
root=$PWD
workspace=$(mktemp -d)
mkdir -p "$workspace/feed" "$workspace/operator"
dotnet build Cubebuilder/Cubebuilder.csproj -m:1 -nr:false -warnaserror
cli="$root/Cubebuilder/bin/Debug/net11.0/cubebuilder"
"$cli" version

for pkg in KubeMachinery ControllerRuntime ControllerTools.Cli; do
  dotnet pack "$pkg" -c Release -o "$workspace/feed" -m:1 -nr:false -warnaserror
done
cd "$workspace/operator"
```

Keep the operator outside the Cubebuilder checkout. A nested project inherits the repository's central package versions and can fail to restore with `NU1008`. To keep the example, move the whole workspace to a permanent location and update the absolute paths in `NuGet.Config`.

## Configure package restore

Run this in the new operator directory. The package mappings select your local copies of the two libraries and the C# generator. NuGet uses nuget.org for the other dependencies. If you set `NUGET_PACKAGES`, unset it in this shell so the isolated package cache takes effect.

```bash
cat > NuGet.Config <<EOF
<configuration>
  <config><add key="globalPackagesFolder" value="$workspace/packages" /></config>
  <packageSources>
    <clear />
    <add key="workspace" value="$workspace/feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="workspace">
      <package pattern="KubeMachinery" />
      <package pattern="ControllerRuntime" />
      <package pattern="ControllerTools.Cli" />
    </packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
EOF
```

## Create the API and webhooks

`init` restores the project. Make installs the managed `controller-gen` tool in `bin/` on first use. The `CONTROLLER_GEN` setting avoids picking up the Go tool of the same name from your `PATH`.

```bash
"$cli" init --domain example.io --project-name demo-operator
export CONTROLLER_GEN="$PWD/bin/controller-gen"
"$cli" create api --group cache --version v1 --kind Memcached
"$cli" create webhook --group cache --version v1 --kind Memcached \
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

The generated Dockerfile runs `/manager` as a non-root user in `mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled`. For a container build, make the packages available inside the build stage. The temporary host paths above exist only on your machine.
