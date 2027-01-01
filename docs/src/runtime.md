# Clients and wire formats

## Choose a client

Use `manager.Client` for routine reconciliation. It reads typed objects through the informer cache and sends writes directly to the API server. A cached read can still return the previous value after a write. Use `manager.ApiReader` when the next decision needs a fresh read from the server.

By default, the client bypasses the cache for `UnstructuredObject`. Set `CacheUnstructured = true` in `ManagerOptions` or `ClusterOptions` to cache dynamic objects. Add a type to `UncachedTypes` when its reads should always go to the server.

## Page through a collection

Use `manager.ApiReader` for server pagination. Each `ListAsync<T>` call returns a single `ListPage<T>`. Process its items before requesting the next page to bound memory use.

```csharp
var options = new ControllerRuntime.Client.ListOptions { Namespace = "default", Limit = 16 };
do
{
    var page = await manager.ApiReader.ListAsync<k8s.Models.V1Pod>(options, cancellationToken);
    foreach (var pod in page.Items)
        Console.WriteLine(pod.Metadata.Name);
    options.Continue = page.ContinueToken;
}
while (!string.IsNullOrEmpty(options.Continue));
```

Keep the namespace, selectors and limit unchanged. Pass the token back verbatim, even after an empty page. Only a missing or empty token ends the scan. `ResourceVersion` identifies the list snapshot. If the server returns HTTP 410, `ListAsync` throws `KubeApiException`. Discard partial results and restart from the first page if you need a consistent snapshot. Cancellation and errors must not count as a completed scan.

Cached reads cap results at `Limit`, return `continue-not-supported` and reject continuation requests. The in-memory fake returns the whole filtered collection. Use EnvTest to verify server pagination.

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

## Test subresources with the fake client

The fake separates status writes for both `autoscaling/v1` and `autoscaling/v2` HorizontalPodAutoscalers. Use `client.Status().UpdateAsync(hpa)` to set status after creation. Use `WithObjects` to seed an existing object with status.

For a custom resource, register its CLR type in the scheme so the client can read `[KubebuilderSubresourceScale]`. Source comments such as `+kubebuilder:subresource:scale` are unavailable at runtime. Load the generated CRD with `WithCrdYaml` or `WithCrdSchemas`, or supply the same paths directly.

```csharp
using ControllerRuntime.Client;
using KubeMachinery.Schema;

var client = InMemoryFakeClient.Builder()
    .WithScaleSubresource(new GroupVersionKind("example.org", "v1", "Widget"),
        ".spec.pool.size", ".status.ready", ".status.selector")
    .Build();
```

The explicit paths take precedence over the CRD for that version, then the client falls back to the CLR attribute. Paths start with `.spec.` or `.status.` and split on dots. Spaces and metacharacters are literal parts of field names. There is no array indexing or wildcard expansion. A custom Scale read requires a non-null desired replica count. The selector is an optional string. Registering scale paths without an OpenAPI schema preserves the CLR merge rules. For a live client with comment-only markers, pass a separate `V1Scale` body so the server projects the CRD fields.

To test a conflict, read a Scale, change the workload through another request, then submit the stale Scale. When you pass a separate Scale, the parent identifies the URL. The Scale body's `metadata.resourceVersion` guards against concurrent edits and its `metadata.uid` guards against deletion and recreation under the same name. A mismatch returns HTTP 409. Omit both for an unconditional update. Use `MergeFromPatch` with `optimisticLock: true` to include the version in a patch. As in controller-runtime's fake, scale apply records an update on the parent. Check server-side field ownership, admission and defaulting on an API server.

For eviction, seed a running Pod with a Ready condition and a matching `policy/v1` PodDisruptionBudget in the same namespace. Set `status.observedGeneration` to the budget generation and populate `status.disruptionsAllowed`. A null selector matches no Pods and an empty selector matches all Pods in the namespace. A stale or exhausted budget blocks a ready Pod with HTTP 429. Dry runs check the budget without consuming it. The server reserves a disruption before deleting the Pod, so a delete conflict can leave a reservation.

For an unready Pod, the default `IfHealthyBudget` policy skips the reservation when `currentHealthy >= desiredHealthy` and `desiredHealthy > 0`. `AlwaysAllow` skips it for any unready Pod. Kubernetes checks both shortcuts [before checking the observed generation](https://github.com/kubernetes/kubernetes/blob/master/pkg/registry/core/pod/storage/eviction.go), so a stale budget can still allow eviction. Pending, terminal and already deleting Pods bypass the budget entirely.

The fake has no disruption controller to calculate allowances from `minAvailable` or `maxUnavailable`, reconcile health or expire reservations. It uses fake deletion and finalizer handling without simulating graceful termination or the Pod's DisruptionTarget condition. Set `KUBEBUILDER_ASSETS` to a directory containing `etcd` and `kube-apiserver` to run `EnvTest_ScalePreconditionsAndEvictionReservations`. EnvTest also needs explicit status writes. Use a cluster with a running controller manager for budget reconciliation.
