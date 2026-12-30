# Clients and wire formats

[简体中文](zh/runtime.md)

## Choose a client

Use `manager.Client` for routine reconciliation. It reads typed objects through the informer cache and sends writes directly to the API server. A cached read can still return the previous value after a write. Use `manager.ApiReader` when the next decision needs a fresh read from the server.

By default, the client bypasses the cache for `UnstructuredObject`. Set `CacheUnstructured = true` in `ManagerOptions` or `ClusterOptions` to cache dynamic objects. Add a type to `UncachedTypes` when its reads should always go to the server.

## Connect to a second cluster

`Ctrl.GetConfig()` reads the files listed in `KUBECONFIG`. If you leave it unset, the runtime uses the in-cluster configuration when available. Otherwise it reads `~/.kube/config`.

To watch ConfigMaps in another cluster, supply its `KubernetesClientConfiguration` as `remoteConfig`. Use `Ctrl.NewCluster` to create a separate client and cache. Register the informer and add the cluster to the manager before starting it.

```csharp
using ControllerRuntime;
using k8s.Models;

await using var remote = Ctrl.NewCluster(remoteConfig);
await using var manager = Ctrl.NewManager(Ctrl.GetConfig());
await remote.Cache.GetInformerAsync<V1ConfigMap>(cancellationToken);
manager.Add(remote);
// Register controllers that use remote.Client or remote.ApiReader.
await manager.StartAsync(cancellationToken);
```

The manager waits for all registered caches to synchronize before starting the controllers. Use `remote.Client` and `remote.ApiReader` for objects in the second cluster. Your code must dispose of any clusters you add and any dependencies you supply. If you set `ClusterOptions.HttpClient`, configure authentication and TLS on that client first.

To run a cluster without a manager, follow this sequence.

1. Call `cluster.StartAsync(token)` once. Keep the returned task for shutdown.
2. Wait for `cluster.Cache.WaitForCacheSyncAsync(token)` to return `true` before reading the cache.
3. To stop the cluster, cancel the token and await the start task. Then dispose of the cluster.

## Choose a REST format

The client prefers Kubernetes Protobuf for supported built-in .NET types. It defaults to JSON for custom resources, unstructured objects and the API groups `apiextensions.k8s.io` and `apiregistration.k8s.io`. [Server-side apply](server-side-apply.md) uses `application/apply-patch+yaml`. The client selects the response decoder based on the server's `Content-Type` header.

Set `ManagerOptions.TransportOptions` to a `KubeTransportOptions` instance from `ControllerRuntime.Client`.

| Option | When to use it |
| --- | --- |
| `DisableProtobuf = true` | Default to JSON when you leave `ContentType` unset. |
| `ContentType` | Choose the request format for object writes. Use `KubeMediaTypes.Cbor` from `KubeMachinery.Serialization` if the server accepts CBOR. |
| `AcceptContentTypes` | Set the `Accept` header to express a separate preference for responses. |

CBOR watch responses require `application/cbor-seq`. If the server rejects a CBOR write with HTTP 415, the client returns the error to the caller. The caller decides whether to retry. The same transport uses JSON for subsequent CBOR writes.

## Decode an object locally

Create a scheme with `Scheme.CreateDefault()` and register each generated API with its `GroupVersionInfo.AddToScheme(scheme)`. For a domain model, register the target type and its conversion with `AddConversionFunc<TSource, TTarget>`. Register defaults with `AddTypeDefaultingFunc<T>`. A local conversion does not register a CRD conversion webhook.

Create the factory with `var factory = new CodecFactory(scheme)`. Choose a decoder according to the version you need.

| Decoder | Result |
| --- | --- |
| `factory.UniversalDeserializer()` | Reads the version in the input and skips defaults. |
| `factory.UniversalDecoder(new GroupVersion("apps", "v1"))` | Applies defaults and targets `apps/v1`. |
| `factory.UniversalDecoder()` | Targets `__internal` for a versioned object when you supply no destination. This fails if the scheme lacks the internal type. |
| `factory.WithoutConversion().DecoderToVersion(raw, version)` | Skips defaults and conversion, clears the object's type metadata and returns the original group, version and kind in `ActualGvk`. |

The default scheme contains external models. If you need internal Kubernetes server types, supply those types and register their conversions.

To detect duplicate keys and unknown fields in typed JSON or YAML input, use `new CodecFactory(scheme, options => options.Strict = true)`. Inspect `StrictDecodingException.Errors` for individual errors. The exception also exposes `DecodedObject` if the decoder could read part of the input.

Before encoding an object directly with Kubernetes Protobuf, check `KubeProtobufSerializer.IsSupported(gvk)`. Custom resource instances have no built-in Protobuf schema. Use JSON or CBOR for them.
