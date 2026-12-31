# Third-party notices

## Kubernetes projects

Copyright The Kubernetes Authors.

The following projects are licensed under the [Apache License, Version 2.0](LICENSE).
Cubebuilder adapts their APIs, behavior and templates for C# and .NET.

| Upstream project | Use in Cubebuilder |
| --- | --- |
| [Kubebuilder](https://github.com/kubernetes-sigs/kubebuilder/tree/62ae3c253771feda5733faddae9c3b95492d0395) | CLI, project configuration, plugins and scaffolding |
| [controller-runtime](https://github.com/kubernetes-sigs/controller-runtime/tree/2d47743cb31c055d319b7d84e71babc85a0b52e6) | Controller runtime, clients, cache and webhooks |
| [controller-tools](https://github.com/kubernetes-sigs/controller-tools/tree/9fc0e5d79909a49a48698ca4fd58cc144afb195b) | Markers, code generation and manifest generation |
| [structured-merge-diff v7.0.1](https://github.com/kubernetes-sigs/structured-merge-diff/tree/v7.0.1) | Server-side apply schemas and field ownership |
| [Kustomize v5.8.1](https://github.com/kubernetes-sigs/kustomize/tree/kustomize/v5.8.1) | Original source for in-process manifest transformations |

Cubebuilder uses [Kustomize v5.8.3](https://github.com/kubernetes-sigs/kustomize/releases/tag/kustomize%2Fv5.8.3) for CI comparisons and reports that version in the CLI and generated managed-by labels.

### Generated Kubernetes data

Cubebuilder converts Kubernetes API definitions, schemas and wire examples into C# source and test fixtures.
The inputs come from [api](https://github.com/kubernetes/api/tree/v0.38.0),
[apimachinery](https://github.com/kubernetes/apimachinery/tree/v0.38.0),
[client-go](https://github.com/kubernetes/client-go/tree/v0.38.0) and
[apiextensions-api](https://github.com/kubernetes/apiextensions-api/tree/v0.38.0)
at v0.38.0, plus [kube-openapi at ca3452a79603](https://github.com/kubernetes/kube-openapi/tree/ca3452a7960344c2deae56f967aded124a7ca72c).

| Generator in this repository | Generated material |
| --- | --- |
| `tools/BuiltinApply/` | Apply builders, wire models, scheme registrations and JSON metadata in `KubeMachinery` |
| `tools/BuiltinSmd/generate.py` | Embedded schema in `KubeMachinery/StructuredMergeDiff/BuiltInSmdSchema.g.cs` |
| `ControllerRuntime.Tests/GenerateApplySchema.go` | Apply schema tables in `ControllerRuntime/Client/BuiltInApplySchema.g.cs` |
| `KubeMachinery.Tests/GenerateProtobufSchema.go` | Wire descriptors in `KubeMachinery/Serialization/Protobuf/KubeProtobufSchema.g.cs` |
| `KubeMachinery.Tests/GenerateProtobufFixtures.go` | Interoperability examples in `KubeMachinery.Tests/ProtobufFixtures.g.cs` |

## Kubernetes C# client

Copyright 2017 The Kubernetes Project Authors.

Cubebuilder uses [KubernetesClient 21.0.41](https://github.com/kubernetes-client/csharp/tree/d05b908e209ada65bdff74d69b9524794164e1c9)
for .NET models and as an input to the built-in type generator.
It is licensed under the [Apache License, Version 2.0](LICENSE).

These notices cover the source port and generated material. Additional NuGet dependencies retain their own licenses.
