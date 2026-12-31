# Plugins

Run these examples in a project created with `cubebuilder init`. See [Getting started](getting-started.md) to install `cubebuilder`.

## Manage a Deployment with Deploy Image

Use Deploy Image when each custom resource should manage a Deployment. This example creates a `Worker` API and a controller that runs Redis. Start with a project that has no `Worker` API in the `cache` group.

```bash
cubebuilder create api --plugins=deploy-image/v1-alpha \
  --group cache --version v1 --kind Worker \
  --image=redis:7 --image-container-port=6379
```

The plugin runs `make generate` and then `make manifests`. Use `--make=false` to defer the first target or `--manifests=false` to defer the second. Review the sample under `config/samples/` and set `spec.size` to the desired replica count.

The controller reads the Redis image from the manager's environment. Check `config/manager/manager.yaml` for the variable name. This example uses `WORKER_IMAGE` in a single-group project and `CACHE_WORKER_IMAGE` in a multi-group project. Set the same variable when running the manager locally. If it is missing or empty, the controller reports `ImageNotFound`.

Inspect `status.conditions` to distinguish availability from rollout progress. While Kubernetes has yet to observe the latest Deployment spec, `Progressing` is `Unknown` with reason `DeploymentNotObserved`. The controller then reports the Deployment's progress. It ignores a previous `NewReplicaSetAvailable` result until the updated replica count reaches the desired count.

## Generate a Helm chart

After editing an API or changing a Kustomize overlay, regenerate the manifests and chart. With Helm installed, check the chart locally.

```bash
make manifests
cubebuilder edit --plugins=helm/v2-alpha
helm lint dist/chart
helm template demo dist/chart
```

By default, the plugin builds `config/default` into `dist/install.yaml`. It writes the chart to `dist/chart/` and creates `.github/workflows/test-chart.yml`. Check [webhook settings](webhooks.md) before deployment.

Each run replaces the generated resource directories and `_cubebuilder-webhook.tpl` under `dist/chart/templates/`. Keep custom templates outside those directories. By default the plugin preserves existing `values.yaml` and `_helpers.tpl`. `--force` replaces those files but preserves `Chart.yaml`.

To supply your own bundle, save it under a different name than `dist/install.yaml`. The following command reads an existing file and writes the chart to `charts/chart/`.

```bash
cubebuilder edit --plugins=helm/v2-alpha \
  --manifests=dist/custom.yaml --output-dir=charts
```

[Project replay](cli.md) reuses the saved bundle. Rerun the Helm command after changing the default overlay and before replay. If you supplied a custom bundle, update that file first.

### Webhook TLS

For a project with webhooks, the generated chart defaults to `webhook.enabled=true` and `certManager.enabled=true`. Install cert-manager in the cluster for this mode. The chart uses the bundled Certificate and CA injection annotations and ignores the external TLS values.

To manage TLS yourself, provision a TLS Secret named `operator-tls` in the release namespace with `tls.crt` and `tls.key`. The serving certificate must cover `<rendered-webhook-service-name>.<namespace>.svc`. Use the PEM CA bundle that signs the serving certificate in the following command.

```bash
helm template demo dist/chart --namespace demo-system \
  --set webhook.enabled=true,certManager.enabled=false \
  --set-string webhook.secretName=operator-tls \
  --set-string webhook.caBundle="$(base64 < ca.pem | tr -d '\r\n')"
```

Supply `webhook.caBundle` as single-line base64 of the entire PEM file, including its certificate headers and footers. The chart checks the Secret name and base64 encoding and passes the value unchanged to Kubernetes. It does not parse the PEM or validate certificates. Verify the Secret contents, certificate names and trust chain before installing.

The manager mounts the existing Secret read-only at the configured certificate path, which defaults to `/tmp/k8s-webhook-server/serving-certs`. Helm sets `clientConfig.caBundle` on each local Service client in the mutating and validating configurations and in CRD conversion webhooks. URL and cross-namespace clients retain their own CA bundles. Disabling cert-manager also disables chart-managed metrics certificates.

With cert-manager off, leaving both external values absent or set to `""` disables webhooks. When `webhook.enabled=true`, supplying only one value or using a non-string such as `false` or `0` fails rendering. Set `webhook.enabled=false` to ignore the external values and disable webhooks. This removes the admission configurations, webhook Service and CRD conversion block and sets the manager's webhook port to `-1`. Keep webhooks enabled for APIs that require conversion.

### Kustomize support

For the default bundle, the plugin looks in `bin/` and then on `PATH` for `kustomize`. If it finds the executable, it runs `kustomize build config/default`. Otherwise it uses the built-in implementation.

The built-in implementation supports the following Kustomize v5.8.3 settings.

- `components`, including `config/components/webhook-ha`, and `replicas`
- `configMapGenerator` and `secretGenerator` with content hashes and reference updates
- Inline and file-based `replacements` with `reject` selectors
- `configurations` with `nameReference` and `varReference`, plus `vars`, `sortOptions` and `buildMetadata`

It also rewrites images in `ephemeralContainers`. For exec or container plugins, use an external Kustomize installation with the flags your plugins require. Pass its output to Helm with `--manifests`.

## Generate Grafana dashboards

```bash
cubebuilder edit --plugins=grafana/v1-alpha
```

Import `grafana/controller-runtime-metrics.json` and `grafana/controller-resources-metrics.json` into Grafana. Use a Prometheus data source that collects the corresponding metrics. For custom panels, edit `grafana/custom-metrics/config.yaml` and rerun the command. With valid metric entries, the plugin writes `grafana/custom-metrics/custom-metrics-dashboard.json`.

## Schedule project updates

```bash
cubebuilder edit --plugins=autoupdate/v1-alpha
```

Review `.github/workflows/auto_update.yml` before enabling it. The scheduled job runs `alpha update --force --push` with permission to write branches and issues. The job installs one CLI version. Workflows generated by a preview CLI include `--prerelease` to allow newer previews. For a cross-version update, make the old CLI available to the runner as described in the [upgrade instructions](cli.md).

## Install an external plugin

Only install plugins you trust. Cubebuilder runs them locally and sends them project files through the `v1alpha1` JSON protocol over standard input and output.

Set `CUBEBUILDER_PLUGINS_PATH` to the directory that holds your plugins. Install each executable at `$CUBEBUILDER_PLUGINS_PATH/<name>/<version>/<name>`. For example, an executable at `$CUBEBUILDER_PLUGINS_PATH/example.io/v1/example.io` provides the plugin key `example.io/v1`. Use `--plugins=example.io/v1` with a command the plugin implements.
