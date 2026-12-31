# Admission webhooks

[简体中文](zh/webhooks.md)

Use the `demo-operator` project from [Getting started](getting-started.md). This guide sets a default for `Memcached.spec.foo`, checks it through the Kubernetes API and configures two replicas for rolling upgrades.

## Set a default

The walkthrough already created both handlers. If your project only has the `cache.example.io/v1` API, run this command once in the operator directory.

```bash
cubebuilder create webhook --group cache --version v1 --kind Memcached \
  --defaulting --programmatic-validation
```

Open `Webhooks/V1/MemcachedWebhook.cs`. In `DefaultAsync`, replace the defaulting TODO with this line. Keep the existing return statement.

```csharp
obj.Spec.Foo ??= "demo";
```

The mutating webhook runs on create and update. The example preserves any value the caller supplies, including an empty string.

The validating webhook also handles delete requests. Implement your rules in `ValidateCreateAsync`, `ValidateUpdateAsync` and `ValidateDeleteAsync`. Returning a list of warnings allows the request. Throw an exception to reject it. The runtime includes the exception message in the response.

In `Tests/Webhooks/V1/MemcachedWebhookTests.cs`, add this assertion after `await webhook.DefaultAsync(obj);` in `DefaultAsync_AppliesDefaults`.

```csharp
Assert.Equal("demo", obj.Spec.Foo);
```

```bash
make generate
make manifests
dotnet test DemoOperator.slnx --filter 'FullyQualifiedName~MemcachedWebhookTests'
```

These tests call the C# methods directly. The server dry run below also checks the Service, TLS certificate and admission registration.

## Check the certificates and manifests

Use a test cluster with cert-manager installed. The `create webhook` command enables the `[WEBHOOK]` and `[CERTMANAGER]` sections in the default template. If you edited `config/default/kustomization.yaml`, check these entries before deployment.

- `resources` includes `../webhook` and `../certmanager`.
- `patches` applies `manager_webhook_patch.yaml` to the Deployment. It mounts the `webhook-server-cert` Secret and sets the webhook port to `9443`. The Service listens on `443`.
- `replacements` uses the Service name and namespace for the certificate DNS names. Both admission configurations need the `cert-manager.io/inject-ca-from` annotation.

The metrics certificate mount uses a separate patch, `cert_metrics_manager_patch.yaml`. For mutual TLS, `--webhook-client-ca-name` names a CA file in the webhook certificate directory. Enable it only when the API server presents a matching client certificate.

## Keep a replica available during upgrades

Both generated webhooks use `failurePolicy: Fail`. If the API server cannot reach a webhook, it rejects matching requests. A single replica can leave a gap while Kubernetes updates the Service endpoints.

In `config/default/kustomization.yaml`, uncomment both lines under `[WEBHOOK-HA]`.

```yaml
components:
- ../components/webhook-ha
```

Run `kustomize build config/default` and check the output. The following names assume the default project prefix.

| Resource | What to check |
| --- | --- |
| `demo-operator-serving-cert` | The DNS names include `demo-operator-webhook-service.demo-operator-system.svc`. |
| Mutating and validating webhook configurations | Both injection annotations refer to `demo-operator-system/demo-operator-serving-cert`. |
| `demo-operator-controller-manager` | The Deployment requests two replicas, `maxUnavailable: 0`, `maxSurge: 1` and `minReadySeconds: 5`. |
| `demo-operator-controller-manager-pdb` | The disruption budget sets `minAvailable: 1`. |

The component prefers different nodes for the two pods. Kubernetes can still schedule both on the same node. If you package a [Helm chart](plugins.md), rerun `cubebuilder edit --plugins=helm/v2-alpha` after changing the overlay.

## Test admission through the API server

Build an operator image that includes your defaulting change. Set `IMG` to an image reference your test cluster can pull. Check `kubectl config current-context` before proceeding. The deployment step updates the image in `config/manager/kustomization.yaml` and applies the manifests to the current cluster.

```bash
make deploy IMG="${IMG:?Set IMG to your operator image}"
kubectl -n demo-operator-system wait --for=condition=Ready \
  certificate/demo-operator-serving-cert --timeout=120s
kubectl -n demo-operator-system rollout status \
  deployment/demo-operator-controller-manager --timeout=180s
```

Send a create request without storing the object.

```bash
kubectl create --dry-run=server -o jsonpath='{.spec.foo}{"\n"}' -f - <<'YAML'
apiVersion: cache.example.io/v1
kind: Memcached
metadata:
  name: admission-check
  namespace: default
spec: {}
YAML
```

Expect `demo`. Repeat with `spec: {foo: custom}` and expect `custom`. If the API server reports a certificate error, check the DNS names and confirm that cert-manager populated `clientConfig.caBundle` in both webhook configurations.

## Check shutdown behavior

The manager checks the webhook listener on `/readyz`. On `SIGTERM`, `/readyz` returns HTTP 500 while `/healthz` stays at HTTP 200 during the drain delay. The server sends `Connection: close` on HTTP/1.x responses and `GOAWAY` on HTTP/2 connections when HTTP/2 is enabled.

The component sets `--webhook-drain-delay=5s` and `terminationGracePeriodSeconds: 30`. Repeat the dry run during an upgrade. If endpoint updates take longer than five seconds, adjust the delay in `config/components/webhook-ha/manager_webhook_ha_patch.yaml`. Leave enough time in the pod's termination grace period for the manager to finish outstanding requests.

In a Kind v0.33.0 test with Kubernetes v1.37.0, eight workers issued 58,956 create, update and delete requests during an image upgrade and a rolling restart. No admission requests failed in that run. Check the timing on your cluster before relying on these defaults.
