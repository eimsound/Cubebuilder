# Server-side apply

[简体中文](zh/server-side-apply.md)

Use server-side apply to manage specific fields on a Kubernetes object. For example, a controller can own `spec.foo` on a `Worker` and leave the other fields to different controllers. Kubernetes records field ownership in `metadata.managedFields`.

## Generate builders for a custom resource

Follow [Build an operator](getting-started.md) through the NuGet configuration step in a fresh workspace. In the directory containing `NuGet.Config`, create an `apply-demo` project and a `Worker` API.

```bash
"$cli" init --domain example.io --project-name apply-demo
export CONTROLLER_GEN="$PWD/bin/controller-gen"
"$cli" create api --group cache --version v1 --kind Worker --ssa
make manifests
```

The CLI records `ssa: true` in `PROJECT`, adds markers to the API package and type, and adds the `applyconfiguration` generator to the Makefile. For this project, `make manifests` writes the builders to `Api/V1/applyconfiguration/`. Run that target again whenever you change the API.

Use `--ssa` when you create the API. To skip the builders, omit the flag. The CLI rejects `--ssa=false`. You cannot enable it on an existing API with `--force`, on an imported API, or with the DeployImage plugin.

The first time you enable generation in an API package, the CLI marks other tracked kinds that do not use it with `// +kubebuilder:ac:generate=false`. Check the CLI warnings for markers or Makefile entries you need to edit by hand. Replaying `PROJECT` preserves the setting.

## Apply a field in a reconciler

The following example uses an `IKubeClient` named `client`. It sets the sample field `spec.foo` on the `Worker` named `worker` in the `default` namespace.

```csharp
using ApplyDemo.Api.V1.ApplyConfiguration;
using ControllerRuntime.Client;

var desired = WorkerApplyConfiguration.Create("worker", "default")
    .WithSpec(WorkerSpecApplyConfiguration.Create().WithFoo("active"));
await client.ApplyAsync(desired, new ApplyOptions { FieldManager = "worker-controller" });
```

Keep the same `FieldManager` across reconciliations. After a successful write, `ApplyAsync` fills `desired` with the server response. Sending that object again can claim fields that the controller never intended to manage.

For the next write, build a fresh configuration or call `WorkerApplyConfiguration.Extract(live, "worker-controller")` on the live object. The latter recovers the fields that this manager owns. Update those fields before calling `ApplyAsync` again.

| What you send | What Kubernetes does |
| --- | --- |
| An explicit `0` or `false` | Applies that value. |
| A configuration that omits a field this manager previously owned | Releases this manager's ownership. Kubernetes can remove the field if no other manager owns it. |
| A change to a field that another manager owns | Reports a conflict. Check which controller should own the field before using `Force = true` to take ownership. |

## Apply status and scale

Use a separate configuration for status and write it with `client.Status().ApplyAsync`. When the API exposes the relevant subresource, `ExtractStatus` or `ExtractScale` recovers the fields that the manager owns there.

To write the scale subresource, pass the parent configuration and a `KubeMachinery.Apply.Builtins.Autoscaling.V1.ScaleApplyConfiguration` to `client.SubResource("scale").ApplyAsync(parent, scale, options)`.

## Apply a built-in or dynamic resource

`KubeMachinery.Apply.Builtins` provides builders for 158 top-level types, including `APIService`, `Scale` and `DeleteOptions`. The extraction methods follow `client-go/applyconfigurations`. Use `Extract` or `ExtractFrom` for supported types and the subresource helpers where available.

This example sets one entry in the `worker-settings` ConfigMap.

```csharp
using ControllerRuntime.Client;
using KubeMachinery.Apply.Builtins.Core.V1;

var settings = ConfigMapApplyConfiguration.Create("worker-settings", "default")
    .WithData(new Dictionary<string, string> { ["mode"] = "active" });
await client.ApplyAsync(settings, new ApplyOptions { FieldManager = "worker-controller" });
```

For a dynamic resource, pass an `UnstructuredObject` to `KubeMachinery.Apply.ApplyConfiguration.FromUnstructured`. Include only the resource identity and the fields you want to manage.

## Test field ownership

Use `FakeClientBuilder.WithCrdSchemas(...)` for typed CRDs or `WithCrdYaml(...)` for YAML documents. The fake client uses the CRD's OpenAPI v3 schema to decide how to merge lists and maps and track their owners. Test server defaults and admission rules against a real API server.
