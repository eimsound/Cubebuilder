using System.Text.Json;
using System.Text.Json.Nodes;
using Cubebuilder.Core.Machinery;

namespace Cubebuilder.Plugins.Optional.Grafana.V1Alpha.Templates;

internal sealed class RuntimeMetricsDashboardTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "grafana/controller-runtime-metrics.json";
        }

        SetDelimiters("[[", "]]");
        IfExistsAction = IfExistsAction.OverwriteFile;
        TemplateBody = """
            {
              "__inputs": [
                {
                  "name": "DS_PROMETHEUS",
                  "label": "Prometheus",
                  "description": "",
                  "type": "datasource",
                  "pluginId": "prometheus",
                  "pluginName": "Prometheus"
                }
              ],
              "__requires": [
                {
                  "type": "datasource",
                  "id": "prometheus",
                  "name": "Prometheus",
                  "version": "1.0.0"
                }
              ],
              "editable": true,
              "panels": [
                {
                  "collapsed": false,
                  "gridPos": { "h": 1, "w": 24, "x": 0, "y": 0 },
                  "id": 1,
                  "panels": [],
                  "title": "Reconciliation Metrics",
                  "type": "row"
                },
                {
                  "datasource": "${DS_PROMETHEUS}",
                  "description": "Total number of reconciliations per controller",
                  "fieldConfig": {
                    "defaults": { "unit": "ops" },
                    "overrides": []
                  },
                  "gridPos": { "h": 8, "w": 12, "x": 0, "y": 1 },
                  "id": 2,
                  "targets": [
                    {
                      "datasource": "${DS_PROMETHEUS}",
                      "expr": "sum(rate(controller_runtime_reconcile_total{job=\"$job\", namespace=\"$namespace\"}[5m])) by (controller, result)",
                      "legendFormat": "{{controller}} - {{result}}",
                      "refId": "A"
                    }
                  ],
                  "title": "Controller Reconciliations per Second",
                  "type": "timeseries"
                },
                {
                  "datasource": "${DS_PROMETHEUS}",
                  "description": "Total number of reconciliation errors per controller",
                  "fieldConfig": {
                    "defaults": { "unit": "ops" },
                    "overrides": []
                  },
                  "gridPos": { "h": 8, "w": 12, "x": 12, "y": 1 },
                  "id": 3,
                  "targets": [
                    {
                      "datasource": "${DS_PROMETHEUS}",
                      "expr": "sum(rate(controller_runtime_reconcile_errors_total{job=\"$job\", namespace=\"$namespace\"}[5m])) by (controller)",
                      "legendFormat": "{{controller}}",
                      "refId": "A"
                    }
                  ],
                  "title": "Controller Reconciliation Errors per Second",
                  "type": "timeseries"
                },
                {
                  "datasource": "${DS_PROMETHEUS}",
                  "description": "Length of time per reconciliation per controller (P50, P90, P99)",
                  "fieldConfig": {
                    "defaults": { "unit": "s" },
                    "overrides": []
                  },
                  "gridPos": { "h": 8, "w": 12, "x": 0, "y": 9 },
                  "id": 4,
                  "targets": [
                    {
                      "datasource": "${DS_PROMETHEUS}",
                      "expr": "histogram_quantile(0.50, sum by (controller, le) (rate(controller_runtime_reconcile_time_seconds_bucket{job=\"$job\", namespace=\"$namespace\"}[5m])))",
                      "legendFormat": "p50 {{controller}}",
                      "refId": "A"
                    },
                    {
                      "datasource": "${DS_PROMETHEUS}",
                      "expr": "histogram_quantile(0.90, sum by (controller, le) (rate(controller_runtime_reconcile_time_seconds_bucket{job=\"$job\", namespace=\"$namespace\"}[5m])))",
                      "legendFormat": "p90 {{controller}}",
                      "refId": "B"
                    },
                    {
                      "datasource": "${DS_PROMETHEUS}",
                      "expr": "histogram_quantile(0.99, sum by (controller, le) (rate(controller_runtime_reconcile_time_seconds_bucket{job=\"$job\", namespace=\"$namespace\"}[5m])))",
                      "legendFormat": "p99 {{controller}}",
                      "refId": "C"
                    }
                  ],
                  "title": "Reconcile Duration (P50, P90, P99)",
                  "type": "timeseries"
                },
                {
                  "datasource": "${DS_PROMETHEUS}",
                  "description": "Active reconciliation workers compared to configured maximum concurrent reconciles",
                  "fieldConfig": {
                    "defaults": { "unit": "short" },
                    "overrides": []
                  },
                  "gridPos": { "h": 8, "w": 12, "x": 12, "y": 9 },
                  "id": 5,
                  "targets": [
                    {
                      "datasource": "${DS_PROMETHEUS}",
                      "expr": "controller_runtime_active_workers{job=\"$job\", namespace=\"$namespace\"}",
                      "legendFormat": "active {{controller}} {{instance}}",
                      "refId": "A"
                    },
                    {
                      "datasource": "${DS_PROMETHEUS}",
                      "expr": "controller_runtime_max_concurrent_reconciles{job=\"$job\", namespace=\"$namespace\"}",
                      "legendFormat": "max {{controller}} {{instance}}",
                      "refId": "B"
                    }
                  ],
                  "title": "Active Workers vs Max Concurrent Reconciles",
                  "type": "timeseries"
                },
                {
                  "collapsed": false,
                  "gridPos": { "h": 1, "w": 24, "x": 0, "y": 17 },
                  "id": 6,
                  "panels": [],
                  "title": "Work Queue Metrics",
                  "type": "row"
                },
                {
                  "datasource": "${DS_PROMETHEUS}",
                  "description": "Current depth of workqueue",
                  "fieldConfig": {
                    "defaults": { "unit": "short" },
                    "overrides": []
                  },
                  "gridPos": { "h": 8, "w": 8, "x": 0, "y": 18 },
                  "id": 7,
                  "targets": [
                    {
                      "datasource": "${DS_PROMETHEUS}",
                      "expr": "sum(workqueue_depth{job=\"$job\", namespace=\"$namespace\"}) by (name)",
                      "legendFormat": "{{name}}",
                      "refId": "A"
                    }
                  ],
                  "title": "Workqueue Depth",
                  "type": "timeseries"
                },
                {
                  "datasource": "${DS_PROMETHEUS}",
                  "description": "Rate of items added to workqueue",
                  "fieldConfig": {
                    "defaults": { "unit": "ops" },
                    "overrides": []
                  },
                  "gridPos": { "h": 8, "w": 8, "x": 8, "y": 18 },
                  "id": 8,
                  "targets": [
                    {
                      "datasource": "${DS_PROMETHEUS}",
                      "expr": "sum(rate(workqueue_adds_total{job=\"$job\", namespace=\"$namespace\"}[5m])) by (instance, name)",
                      "legendFormat": "{{name}} {{instance}}",
                      "refId": "A"
                    }
                  ],
                  "title": "Workqueue Add Rate",
                  "type": "timeseries"
                },
                {
                  "datasource": "${DS_PROMETHEUS}",
                  "description": "Rate of retries handled by workqueue",
                  "fieldConfig": {
                    "defaults": { "unit": "ops" },
                    "overrides": []
                  },
                  "gridPos": { "h": 8, "w": 8, "x": 16, "y": 18 },
                  "id": 9,
                  "targets": [
                    {
                      "datasource": "${DS_PROMETHEUS}",
                      "expr": "sum(rate(workqueue_retries_total{job=\"$job\", namespace=\"$namespace\"}[5m])) by (instance, name)",
                      "legendFormat": "{{name}} {{instance}}",
                      "refId": "A"
                    }
                  ],
                  "title": "Workqueue Retries Rate",
                  "type": "timeseries"
                },
                {
                  "datasource": "${DS_PROMETHEUS}",
                  "description": "How long in seconds an item stays in workqueue before being requested",
                  "fieldConfig": {
                    "defaults": { "unit": "s" },
                    "overrides": []
                  },
                  "gridPos": { "h": 8, "w": 8, "x": 0, "y": 26 },
                  "id": 10,
                  "targets": [
                    {
                      "datasource": "${DS_PROMETHEUS}",
                      "expr": "histogram_quantile(0.50, sum(rate(workqueue_queue_duration_seconds_bucket{job=\"$job\", namespace=\"$namespace\"}[5m])) by (instance, name, le))",
                      "legendFormat": "p50 {{name}} {{instance}}",
                      "refId": "A"
                    },
                    {
                      "datasource": "${DS_PROMETHEUS}",
                      "expr": "histogram_quantile(0.90, sum(rate(workqueue_queue_duration_seconds_bucket{job=\"$job\", namespace=\"$namespace\"}[5m])) by (instance, name, le))",
                      "legendFormat": "p90 {{name}} {{instance}}",
                      "refId": "B"
                    },
                    {
                      "datasource": "${DS_PROMETHEUS}",
                      "expr": "histogram_quantile(0.99, sum(rate(workqueue_queue_duration_seconds_bucket{job=\"$job\", namespace=\"$namespace\"}[5m])) by (instance, name, le))",
                      "legendFormat": "p99 {{name}} {{instance}}",
                      "refId": "C"
                    }
                  ],
                  "title": "Workqueue Queue Duration (P50, P90, P99)",
                  "type": "timeseries"
                },
                {
                  "datasource": "${DS_PROMETHEUS}",
                  "description": "How long in seconds processing an item from workqueue takes",
                  "fieldConfig": {
                    "defaults": { "unit": "s" },
                    "overrides": []
                  },
                  "gridPos": { "h": 8, "w": 8, "x": 8, "y": 26 },
                  "id": 11,
                  "targets": [
                    {
                      "datasource": "${DS_PROMETHEUS}",
                      "expr": "histogram_quantile(0.50, sum(rate(workqueue_work_duration_seconds_bucket{job=\"$job\", namespace=\"$namespace\"}[5m])) by (instance, name, le))",
                      "legendFormat": "p50 {{name}} {{instance}}",
                      "refId": "A"
                    },
                    {
                      "datasource": "${DS_PROMETHEUS}",
                      "expr": "histogram_quantile(0.90, sum(rate(workqueue_work_duration_seconds_bucket{job=\"$job\", namespace=\"$namespace\"}[5m])) by (instance, name, le))",
                      "legendFormat": "p90 {{name}} {{instance}}",
                      "refId": "B"
                    },
                    {
                      "datasource": "${DS_PROMETHEUS}",
                      "expr": "histogram_quantile(0.99, sum(rate(workqueue_work_duration_seconds_bucket{job=\"$job\", namespace=\"$namespace\"}[5m])) by (instance, name, le))",
                      "legendFormat": "p99 {{name}} {{instance}}",
                      "refId": "C"
                    }
                  ],
                  "title": "Workqueue Processing Duration (P50, P90, P99)",
                  "type": "timeseries"
                },
                {
                  "datasource": "${DS_PROMETHEUS}",
                  "description": "Seconds of in-progress work not yet observed by work_duration",
                  "fieldConfig": {
                    "defaults": { "unit": "s" },
                    "overrides": []
                  },
                  "gridPos": { "h": 8, "w": 8, "x": 16, "y": 26 },
                  "id": 12,
                  "targets": [
                    {
                      "datasource": "${DS_PROMETHEUS}",
                      "expr": "workqueue_unfinished_work_seconds{job=\"$job\", namespace=\"$namespace\"}",
                      "legendFormat": "{{name}} {{instance}}",
                      "refId": "A"
                    }
                  ],
                  "title": "Workqueue Unfinished Work Seconds",
                  "type": "timeseries"
                },
                {
                  "collapsed": false,
                  "gridPos": { "h": 1, "w": 24, "x": 0, "y": 34 },
                  "id": 13,
                  "panels": [],
                  "title": "Leader Election & Webhook Metrics",
                  "type": "row"
                },
                {
                  "datasource": "${DS_PROMETHEUS}",
                  "description": "Leader election master status (1 = leader, 0 = standby)",
                  "fieldConfig": {
                    "defaults": { "unit": "short" },
                    "overrides": []
                  },
                  "gridPos": { "h": 8, "w": 8, "x": 0, "y": 35 },
                  "id": 14,
                  "targets": [
                    {
                      "datasource": "${DS_PROMETHEUS}",
                      "expr": "leader_election_master_status{job=\"$job\", namespace=\"$namespace\"}",
                      "legendFormat": "{{name}} {{pod}}",
                      "refId": "A"
                    }
                  ],
                  "title": "Leader Election Master Status",
                  "type": "timeseries"
                },
                {
                  "datasource": "${DS_PROMETHEUS}",
                  "description": "Webhook admission request rate by HTTP status code and in-flight requests",
                  "fieldConfig": {
                    "defaults": { "unit": "reqps" },
                    "overrides": []
                  },
                  "gridPos": { "h": 8, "w": 8, "x": 8, "y": 35 },
                  "id": 15,
                  "targets": [
                    {
                      "datasource": "${DS_PROMETHEUS}",
                      "expr": "sum(rate(controller_runtime_webhook_requests_total{job=\"$job\", namespace=\"$namespace\"}[5m])) by (webhook, code)",
                      "legendFormat": "{{webhook}} ({{code}})",
                      "refId": "A"
                    },
                    {
                      "datasource": "${DS_PROMETHEUS}",
                      "expr": "sum(controller_runtime_webhook_requests_in_flight{job=\"$job\", namespace=\"$namespace\"}) by (webhook)",
                      "legendFormat": "in-flight {{webhook}}",
                      "refId": "B"
                    }
                  ],
                  "title": "Webhook Requests Rate & In-Flight",
                  "type": "timeseries"
                },
                {
                  "datasource": "${DS_PROMETHEUS}",
                  "description": "Latency of processing admission webhook requests (P50, P90, P99)",
                  "fieldConfig": {
                    "defaults": { "unit": "s" },
                    "overrides": []
                  },
                  "gridPos": { "h": 8, "w": 8, "x": 16, "y": 35 },
                  "id": 16,
                  "targets": [
                    {
                      "datasource": "${DS_PROMETHEUS}",
                      "expr": "histogram_quantile(0.50, sum(rate(controller_runtime_webhook_latency_seconds_bucket{job=\"$job\", namespace=\"$namespace\"}[5m])) by (webhook, le))",
                      "legendFormat": "p50 {{webhook}}",
                      "refId": "A"
                    },
                    {
                      "datasource": "${DS_PROMETHEUS}",
                      "expr": "histogram_quantile(0.90, sum(rate(controller_runtime_webhook_latency_seconds_bucket{job=\"$job\", namespace=\"$namespace\"}[5m])) by (webhook, le))",
                      "legendFormat": "p90 {{webhook}}",
                      "refId": "B"
                    },
                    {
                      "datasource": "${DS_PROMETHEUS}",
                      "expr": "histogram_quantile(0.99, sum(rate(controller_runtime_webhook_latency_seconds_bucket{job=\"$job\", namespace=\"$namespace\"}[5m])) by (webhook, le))",
                      "legendFormat": "p99 {{webhook}}",
                      "refId": "C"
                    }
                  ],
                  "title": "Webhook Latency (P50, P90, P99)",
                  "type": "timeseries"
                }
              ],
              "schemaVersion": 36,
              "style": "dark",
              "tags": ["cubebuilder", "controller-runtime"],
              "templating": {
                "list": [
                  {
                    "datasource": "${DS_PROMETHEUS}",
                    "definition": "label_values(controller_runtime_reconcile_total, namespace)",
                    "name": "namespace",
                    "query": "label_values(controller_runtime_reconcile_total, namespace)",
                    "refresh": 1,
                    "type": "query"
                  },
                  {
                    "datasource": "${DS_PROMETHEUS}",
                    "definition": "label_values(controller_runtime_reconcile_total{namespace=~\"$namespace\"}, job)",
                    "name": "job",
                    "query": "label_values(controller_runtime_reconcile_total{namespace=~\"$namespace\"}, job)",
                    "refresh": 2,
                    "type": "query"
                  }
                ]
              },
              "time": { "from": "now-15m", "to": "now" },
              "title": "Controller Runtime Metrics"
            }

            """;
    }
}

internal sealed class ResourcesMetricsDashboardTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "grafana/controller-resources-metrics.json";
        }

        SetDelimiters("[[", "]]");
        IfExistsAction = IfExistsAction.OverwriteFile;
        TemplateBody = """
            {
              "__inputs": [
                {
                  "name": "DS_PROMETHEUS",
                  "label": "Prometheus",
                  "description": "",
                  "type": "datasource",
                  "pluginId": "prometheus",
                  "pluginName": "Prometheus"
                }
              ],
              "__requires": [
                {
                  "type": "datasource",
                  "id": "prometheus",
                  "name": "Prometheus",
                  "version": "1.0.0"
                }
              ],
              "editable": true,
              "panels": [
                {
                  "datasource": "${DS_PROMETHEUS}",
                  "gridPos": { "h": 8, "w": 12, "x": 0, "y": 0 },
                  "id": 1,
                  "targets": [
                    {
                      "datasource": "${DS_PROMETHEUS}",
                      "expr": "rate(process_cpu_seconds_total{job=\"$job\", namespace=\"$namespace\"}[5m])",
                      "legendFormat": "{{pod}}",
                      "refId": "A"
                    }
                  ],
                  "title": "CPU Usage",
                  "type": "timeseries"
                },
                {
                  "datasource": "${DS_PROMETHEUS}",
                  "gridPos": { "h": 8, "w": 12, "x": 12, "y": 0 },
                  "id": 2,
                  "targets": [
                    {
                      "datasource": "${DS_PROMETHEUS}",
                      "expr": "process_resident_memory_bytes{job=\"$job\", namespace=\"$namespace\"}",
                      "legendFormat": "{{pod}}",
                      "refId": "A"
                    }
                  ],
                  "title": "Memory Usage (Resident Bytes)",
                  "type": "timeseries"
                },
                {
                  "datasource": "${DS_PROMETHEUS}",
                  "gridPos": { "h": 8, "w": 24, "x": 0, "y": 8 },
                  "id": 3,
                  "targets": [
                    {
                      "datasource": "${DS_PROMETHEUS}",
                      "expr": "process_open_fds{job=\"$job\", namespace=\"$namespace\"}",
                      "legendFormat": "{{pod}}",
                      "refId": "A"
                    }
                  ],
                  "title": "Open File Descriptors",
                  "type": "timeseries"
                }
              ],
              "schemaVersion": 36,
              "style": "dark",
              "tags": ["cubebuilder", "resources"],
              "templating": {
                "list": [
                  {
                    "datasource": "${DS_PROMETHEUS}",
                    "definition": "label_values(process_resident_memory_bytes, namespace)",
                    "name": "namespace",
                    "query": "label_values(process_resident_memory_bytes, namespace)",
                    "refresh": 1,
                    "type": "query"
                  },
                  {
                    "datasource": "${DS_PROMETHEUS}",
                    "definition": "label_values(process_resident_memory_bytes{namespace=~\"$namespace\"}, job)",
                    "name": "job",
                    "query": "label_values(process_resident_memory_bytes{namespace=~\"$namespace\"}, job)",
                    "refresh": 2,
                    "type": "query"
                  }
                ]
              },
              "time": { "from": "now-15m", "to": "now" },
              "title": "Controller Resources Metrics"
            }

            """;
    }
}

public sealed class CustomMetricsConfigTemplate : TemplateBase
{
    public const string DefaultConfigPath = "grafana/custom-metrics/config.yaml";

    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = DefaultConfigPath;
        }

        SetDelimiters("[[", "]]");
        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
            ---
            customMetrics:
            #  - metric: # Raw custom metric (required)
            #    type:   # Metric type: counter/gauge/histogram (required)
            #    expr:   # PromQL for the metric (optional)
            #    unit:   # Unit of measurement, examples: s, none, bytes, percent, etc. (optional)
            #
            # Example:
            # ---
            # customMetrics:
            #   - metric: foo_bar
            #     unit: none
            #     type: histogram
            #     expr: histogram_quantile(0.90, sum by(instance, le) (rate(foo_bar_bucket{job="$job", namespace="$namespace"}[5m])))

            """;
    }
}

internal sealed class CustomMetricsDashboardTemplate : TemplateBase
{
    public IReadOnlyList<CustomMetricItem> Items { get; set; } = [];

    public string RenderedJson => BuildDashboardJson();

    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "grafana/custom-metrics/custom-metrics-dashboard.json";
        }

        SetDelimiters("[[", "]]");
        IfExistsAction = IfExistsAction.OverwriteFile;
        TemplateBody = "[[ rendered_json ]]";
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);

        var itemsList = new List<Dictionary<string, object?>>(Items.Count);
        foreach (var item in Items)
        {
            itemsList.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Metric"] = item.Metric,
                ["Type"] = item.Type,
                ["Expr"] = item.Expr,
                ["Unit"] = item.Unit
            });
        }

        variables["Items"] = itemsList;
        variables["RenderedJson"] = RenderedJson;
    }

    private string BuildDashboardJson()
    {
        var panels = new JsonArray();
        for (var i = 0; i < Items.Count; i++)
        {
            var item = Items[i];
            var isInfoTable = item.Metric.EndsWith("_info", StringComparison.Ordinal);
            var title = (!string.IsNullOrWhiteSpace(item.Metric), !string.IsNullOrWhiteSpace(item.Type)) switch
            {
                (true, true) => $"{item.Metric} ({item.Type})",
                (true, false) => item.Metric,
                (false, true) => $"Custom Metric ({item.Type})",
                (false, false) => !string.IsNullOrWhiteSpace(item.Expr) ? item.Expr : $"Custom Metric {i + 1}"
            };

            var panel = new JsonObject
            {
                ["datasource"] = "${DS_PROMETHEUS}",
                ["id"] = i + 1,
                ["fieldConfig"] = new JsonObject
                {
                    ["defaults"] = new JsonObject
                    {
                        ["unit"] = item.Unit
                    },
                    ["overrides"] = new JsonArray()
                },
                ["gridPos"] = new JsonObject
                {
                    ["h"] = 7,
                    ["w"] = 24,
                    ["x"] = 0,
                    ["y"] = i * 7
                },
                ["interval"] = "1m",
                ["targets"] = new JsonArray(
                    new JsonObject
                    {
                        ["datasource"] = "${DS_PROMETHEUS}",
                        ["exemplar"] = true,
                        ["expr"] = item.Expr,
                        ["format"] = "time_series",
                        ["refId"] = "A"
                    }),
                ["title"] = title
            };

            if (isInfoTable)
            {
                panel["transformations"] = new JsonArray(
                    new JsonObject
                    {
                        ["id"] = "labelsToFields",
                        ["options"] = new JsonObject { ["mode"] = "rows" }
                    });
                panel["type"] = "table";
            }
            else
            {
                panel["type"] = "timeseries";
            }

            panels.Add((JsonNode)panel);
        }

        var dashboard = new JsonObject
        {
            ["__inputs"] = new JsonArray(
                new JsonObject
                {
                    ["name"] = "DS_PROMETHEUS",
                    ["label"] = "Prometheus",
                    ["description"] = "",
                    ["type"] = "datasource",
                    ["pluginId"] = "prometheus",
                    ["pluginName"] = "Prometheus"
                }),
            ["__requires"] = new JsonArray(
                new JsonObject
                {
                    ["type"] = "datasource",
                    ["id"] = "prometheus",
                    ["name"] = "Prometheus",
                    ["version"] = "1.0.0"
                }),
            ["editable"] = true,
            ["panels"] = panels,
            ["schemaVersion"] = 36,
            ["style"] = "dark",
            ["tags"] = new JsonArray(JsonValue.Create("cubebuilder"), JsonValue.Create("custom-metrics")),
            ["templating"] = new JsonObject
            {
                ["list"] = new JsonArray(
                    new JsonObject
                    {
                        ["datasource"] = "${DS_PROMETHEUS}",
                        ["definition"] = "label_values(controller_runtime_reconcile_total, namespace)",
                        ["name"] = "namespace",
                        ["query"] = "label_values(controller_runtime_reconcile_total, namespace)",
                        ["refresh"] = 1,
                        ["type"] = "query"
                    },
                    new JsonObject
                    {
                        ["datasource"] = "${DS_PROMETHEUS}",
                        ["definition"] = "label_values(controller_runtime_reconcile_total{namespace=~\"$namespace\"}, job)",
                        ["name"] = "job",
                        ["query"] = "label_values(controller_runtime_reconcile_total{namespace=~\"$namespace\"}, job)",
                        ["refresh"] = 2,
                        ["type"] = "query"
                    })
            },
            ["time"] = new JsonObject
            {
                ["from"] = "now-15m",
                ["to"] = "now"
            },
            ["title"] = "Custom-Metrics"
        };

        return dashboard.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }
}
