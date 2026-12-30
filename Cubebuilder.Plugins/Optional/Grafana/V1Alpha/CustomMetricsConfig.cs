using System.Text.Json.Serialization;

namespace Cubebuilder.Plugins.Optional.Grafana.V1Alpha;

public sealed class CustomMetricsConfig
{
    [JsonPropertyName("customMetrics")]
    public List<CustomMetricItem> CustomMetrics { get; set; } = [];
}

public sealed class CustomMetricItem
{
    [JsonPropertyName("metric")]
    public string Metric { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("expr")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string Expr { get; set; } = string.Empty;

    [JsonPropertyName("unit")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string Unit { get; set; } = string.Empty;
}

internal static class CustomMetricsValidator
{
    public static List<CustomMetricItem> ValidateAndNormalize(IEnumerable<CustomMetricItem>? rawItems)
    {
        var result = new List<CustomMetricItem>();
        if (rawItems is null)
        {
            return result;
        }

        foreach (var item in rawItems)
        {
            if (!HasRequiredFields(item))
            {
                continue;
            }

            var normalized = new CustomMetricItem
            {
                Metric = item.Metric ?? string.Empty,
                Type = item.Type ?? string.Empty,
                Expr = FillMissingExpr(item),
                Unit = FillMissingUnit(item)
            };
            result.Add(normalized);
        }

        return result;
    }

    private static bool HasRequiredFields(CustomMetricItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.Expr))
        {
            return true;
        }

        var metricType = (item.Type ?? string.Empty).ToLowerInvariant();
        return !string.IsNullOrWhiteSpace(item.Metric)
               && metricType is "counter" or "gauge" or "histogram";
    }

    private static string FillMissingExpr(CustomMetricItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.Expr))
        {
            return item.Expr;
        }

        var bucket = item.Metric?.EndsWith("_bucket", StringComparison.Ordinal) == true
            ? item.Metric : $"{item.Metric}_bucket";
        return (item.Type ?? string.Empty).ToLowerInvariant() switch
        {
            "counter" => $"sum(rate({item.Metric}{{job=\"$job\", namespace=\"$namespace\"}}[5m])) by (instance, pod)",
            "histogram" => $"histogram_quantile(0.90, sum by(instance, le) (rate({bucket}{{job=\"$job\", namespace=\"$namespace\"}}[5m])))",
            "gauge" => $"avg({item.Metric}{{job=\"$job\", namespace=\"$namespace\"}}) by (instance, pod)",
            _ => item.Metric ?? string.Empty
        };
    }

    private static string FillMissingUnit(CustomMetricItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.Unit))
        {
            return item.Unit;
        }

        var name = (item.Metric ?? string.Empty).ToLowerInvariant();
        if (name.Contains("second", StringComparison.Ordinal) || name.Contains("duration", StringComparison.Ordinal))
        {
            return "s";
        }

        if (name.Contains("byte", StringComparison.Ordinal))
        {
            return "bytes";
        }

        if (name.Contains("ratio", StringComparison.Ordinal))
        {
            return "percent";
        }

        return "none";
    }
}
