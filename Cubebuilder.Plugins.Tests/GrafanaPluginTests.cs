using System.Text.Json;
using Cubebuilder.Core.Config;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;
using Cubebuilder.Plugins.Optional.Grafana.V1Alpha;
using KubeMachinery.FileSystem;
using Xunit;

namespace Cubebuilder.Plugins.Tests;

public sealed class GrafanaPluginTests
{
    [Fact]
    public void PluginMetadata_MatchesExpectedContract()
    {
        var plugin = new GrafanaV1AlphaPlugin();

        Assert.Equal("grafana.cubebuilder.io", plugin.Name);
        Assert.Equal(new PluginVersion(1, Stage.Alpha), plugin.Version);
        Assert.Equal("grafana.cubebuilder.io/v1-alpha", PluginKey.KeyFor(plugin));
        Assert.Equal([ProjectVersion.V3], plugin.SupportedProjectVersions);
        Assert.False(string.IsNullOrWhiteSpace(plugin.Description));
    }

    [Fact]
    public void Init_ScaffoldsDashboardsAndConfigAndPersistsPluginMetadata()
    {
        var fs = new InMemoryFileSystem("/workspace/demo");
        var store = new YamlConfigStore(fs);
        store.New(ProjectVersion.V3);
        var config = store.Config!;
        config.Domain = "example.org";
        config.ProjectName = "demo";

        var plugin = new GrafanaV1AlphaPlugin();
        var subcmd = plugin.GetInitSubcommand();
        var subMeta = new SubcommandMetadata();
        subcmd.UpdateMetadata(new CommandMetadata("cubebuilder"), subMeta);
        Assert.Contains("grafana.cubebuilder.io/v1-alpha", subMeta.Examples);

        subcmd.InjectConfig(config);
        subcmd.Scaffold(fs);
        store.Save();

        Assert.True(fs.FileExists("grafana/controller-runtime-metrics.json"));
        Assert.True(fs.FileExists("grafana/controller-resources-metrics.json"));
        Assert.True(fs.FileExists("grafana/custom-metrics/config.yaml"));
        Assert.False(fs.FileExists("grafana/custom-metrics/custom-metrics-dashboard.json"));

        // Validate both dashboards are well-formed JSON with Grafana {{...}} expressions intact
        var runtimeText = fs.ReadAllText("grafana/controller-runtime-metrics.json");
        using var runtimeDoc = JsonDocument.Parse(runtimeText);
        Assert.Equal("Controller Runtime Metrics", runtimeDoc.RootElement.GetProperty("title").GetString());
        Assert.Contains("{{controller}}", runtimeText);

        var resourcesText = fs.ReadAllText("grafana/controller-resources-metrics.json");
        using var resourcesDoc = JsonDocument.Parse(resourcesText);
        Assert.Equal("Controller Resources Metrics", resourcesDoc.RootElement.GetProperty("title").GetString());
        Assert.Contains("{{pod}}", resourcesText);

        // Verify PROJECT file records grafana plugin config
        var reloaded = new YamlConfigStore(fs);
        reloaded.Load();
        Assert.True(reloaded.Config!.HasPluginConfig("grafana.cubebuilder.io/v1-alpha"));
    }

    [Fact]
    public void Edit_WithCustomMetricsConfig_GeneratesCustomMetricsDashboardWithInferredExpressionsAndUnits()
    {
        var fs = new InMemoryFileSystem("/workspace/demo");
        var config = new ConfigV3 { Domain = "example.org", ProjectName = "demo" };

        fs.WriteAllText("grafana/custom-metrics/config.yaml", """
            ---
            customMetrics:
              - metric: my_requests_total
                type: counter
              - metric: my_reconcile_duration_seconds
                type: histogram
              - metric: my_cache_memory_bytes
                type: gauge
              - metric: my_build_info
                type: gauge
                expr: my_build_info{namespace="$namespace"}
              - expr: sum(up{namespace="$namespace"})
              - metric: invalid_missing_type
                type: unknown
            """);

        var plugin = new GrafanaV1AlphaPlugin();
        var editSubcmd = plugin.GetEditSubcommand();
        editSubcmd.InjectConfig(config);
        editSubcmd.Scaffold(fs);

        Assert.True(fs.FileExists("grafana/custom-metrics/custom-metrics-dashboard.json"));
        // Existing custom-metrics/config.yaml is not overwritten
        Assert.Contains("my_requests_total", fs.ReadAllText("grafana/custom-metrics/config.yaml"));

        var jsonText = fs.ReadAllText("grafana/custom-metrics/custom-metrics-dashboard.json");
        using var doc = JsonDocument.Parse(jsonText);
        Assert.Equal(36, doc.RootElement.GetProperty("schemaVersion").GetInt32());

        // Templating list must declare namespace before job (since job depends on $namespace), with query and refresh
        var templateVars = doc.RootElement.GetProperty("templating").GetProperty("list");
        Assert.Equal(2, templateVars.GetArrayLength());
        Assert.Equal("namespace", templateVars[0].GetProperty("name").GetString());
        Assert.Equal(1, templateVars[0].GetProperty("refresh").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(templateVars[0].GetProperty("query").GetString()));
        Assert.Equal("job", templateVars[1].GetProperty("name").GetString());
        Assert.Equal(2, templateVars[1].GetProperty("refresh").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(templateVars[1].GetProperty("query").GetString()));

        var panels = doc.RootElement.GetProperty("panels");
        Assert.Equal(5, panels.GetArrayLength());

        // Panel 0: counter -> rate(), unit none, timeseries
        var p0 = panels[0];
        Assert.Equal("my_requests_total (counter)", p0.GetProperty("title").GetString());
        Assert.Equal("timeseries", p0.GetProperty("type").GetString());
        Assert.Equal("none", p0.GetProperty("fieldConfig").GetProperty("defaults").GetProperty("unit").GetString());
        Assert.Contains("rate(my_requests_total", p0.GetProperty("targets")[0].GetProperty("expr").GetString());

        // Panel 1: histogram with duration -> histogram_quantile(), unit s
        var p1 = panels[1];
        Assert.Equal("s", p1.GetProperty("fieldConfig").GetProperty("defaults").GetProperty("unit").GetString());
        Assert.Contains("histogram_quantile(0.90", p1.GetProperty("targets")[0].GetProperty("expr").GetString());

        // Panel 2: gauge with bytes -> avg(), unit bytes
        var p2 = panels[2];
        Assert.Equal("bytes", p2.GetProperty("fieldConfig").GetProperty("defaults").GetProperty("unit").GetString());
        Assert.Contains("avg(my_cache_memory_bytes", p2.GetProperty("targets")[0].GetProperty("expr").GetString());

        // Panel 3: _info metric -> table with labelsToFields transformation
        var p3 = panels[3];
        Assert.Equal("table", p3.GetProperty("type").GetString());
        Assert.Equal("labelsToFields", p3.GetProperty("transformations")[0].GetProperty("id").GetString());

        // Panel 4: expr-only custom metric has non-empty title without " ()"
        var p4 = panels[4];
        var p4Title = p4.GetProperty("title").GetString();
        Assert.False(string.IsNullOrWhiteSpace(p4Title));
        Assert.DoesNotContain("()", p4Title);
        Assert.Equal("sum(up{namespace=\"$namespace\"})", p4Title);
    }

    [Theory]
    [InlineData("duration_seconds")]
    [InlineData("duration_seconds_bucket")]
    public void Histogram_UsesExactlyOneBucketSuffix(string metric)
    {
        var item = Assert.Single(CustomMetricsValidator.ValidateAndNormalize([new() { Type = "histogram", Metric = metric }]));
        Assert.Contains("rate(duration_seconds_bucket{", item.Expr);
    }

    [Fact]
    public void RuntimeDashboard_CoversReconcileWorkersWorkQueueLeaderElectionAndWebhooks()
    {
        var fs = new InMemoryFileSystem("/workspace/demo");
        var config = new ConfigV3 { Domain = "example.org", ProjectName = "demo" };
        var subcmd = new GrafanaV1AlphaPlugin().GetInitSubcommand();
        subcmd.InjectConfig(config);
        subcmd.Scaffold(fs);

        var runtimeText = fs.ReadAllText("grafana/controller-runtime-metrics.json");
        using var doc = JsonDocument.Parse(runtimeText);
        var root = doc.RootElement;

        // Datasource templating
        var inputs = root.GetProperty("__inputs");
        Assert.Single(inputs.EnumerateArray());
        Assert.Equal("DS_PROMETHEUS", inputs[0].GetProperty("name").GetString());

        var vars = root.GetProperty("templating").GetProperty("list");
        Assert.True(vars.GetArrayLength() >= 2);
        Assert.Equal("namespace", vars[0].GetProperty("name").GetString());
        Assert.Equal("job", vars[1].GetProperty("name").GetString());

        // Validate unique panel IDs, valid types, and collect all PromQL expressions
        var panels = root.GetProperty("panels");
        var panelIds = new HashSet<int>();
        var expressions = new List<string>();
        foreach (var panel in panels.EnumerateArray())
        {
            Assert.True(panelIds.Add(panel.GetProperty("id").GetInt32()), "Panel IDs must be unique.");
            Assert.False(string.IsNullOrWhiteSpace(panel.GetProperty("title").GetString()));
            var panelType = panel.GetProperty("type").GetString();
            Assert.False(string.IsNullOrWhiteSpace(panelType));

            if (panelType == "row")
            {
                continue;
            }

            Assert.Equal("${DS_PROMETHEUS}", panel.GetProperty("datasource").GetString());
            var targets = panel.GetProperty("targets");
            Assert.True(targets.GetArrayLength() > 0);
            foreach (var target in targets.EnumerateArray())
            {
                var expr = target.GetProperty("expr").GetString();
                Assert.False(string.IsNullOrWhiteSpace(expr));
                expressions.Add(expr!);
            }
        }

        var requiredMetrics = new[]
        {
            "controller_runtime_reconcile_total",
            "controller_runtime_reconcile_errors_total",
            "controller_runtime_reconcile_time_seconds_bucket",
            "controller_runtime_active_workers",
            "controller_runtime_max_concurrent_reconciles",
            "workqueue_depth",
            "workqueue_adds_total",
            "workqueue_retries_total",
            "workqueue_queue_duration_seconds_bucket",
            "workqueue_work_duration_seconds_bucket",
            "workqueue_unfinished_work_seconds",
            "leader_election_master_status",
            "controller_runtime_webhook_requests_total",
            "controller_runtime_webhook_requests_in_flight",
            "controller_runtime_webhook_latency_seconds_bucket"
        };

        foreach (var metric in requiredMetrics)
        {
            Assert.Contains(expressions, e => e.Contains(metric, StringComparison.Ordinal));
        }
    }
}
