using k8s.Models;
using KubeMachinery.Meta;

namespace ControllerRuntime.Client;

/// <summary>
/// Filtering and pagination options for <see cref="IReader.ListAsync{T}"/>.
/// Mirrors sigs.k8s.io/controller-runtime/pkg/client.ListOptions.
/// </summary>
public sealed class ListOptions
{
    public string? Namespace { get; set; }
    public string? LabelSelector { get; set; }
    public V1LabelSelector? LabelSelectorObject { get; set; }
    public string? FieldSelector { get; set; }
    public IDictionary<string, string>? FieldSelectorMap { get; set; }
    public int? Limit { get; set; }
    public string? Continue { get; set; }
    public IDictionary<string, string>? RawParameters { get; set; }

    public string? GetEffectiveLabelSelector()
    {
        if (!string.IsNullOrWhiteSpace(LabelSelector))
        {
            return LabelSelector;
        }

        if (LabelSelectorObject is not null)
        {
            return LabelSelectorMatcher.Format(LabelSelectorObject);
        }

        return null;
    }

    public string? GetEffectiveFieldSelector()
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(FieldSelector))
        {
            parts.Add(FieldSelector);
        }

        if (FieldSelectorMap is not null)
        {
            foreach (var (key, value) in FieldSelectorMap)
            {
                parts.Add($"{key}={value}");
            }
        }

        return parts.Count == 0 ? null : string.Join(',', parts);
    }

    public IReadOnlyList<FieldSelectorMatcher.Requirement> GetFieldRequirements()
    {
        var effective = GetEffectiveFieldSelector();
        return string.IsNullOrWhiteSpace(effective) ? [] : FieldSelectorMatcher.Parse(effective);
    }
}

/// <summary>
/// Options for <see cref="IWriter.CreateAsync{T}"/>.
/// </summary>
public sealed class CreateOptions
{
    public IList<string>? DryRun { get; set; }
    public string? FieldManager { get; set; }
    public string? FieldValidation { get; set; }

    public bool IsDryRun => DryRun?.Contains("All", StringComparer.OrdinalIgnoreCase) ?? false;
}

/// <summary>
/// Options for <see cref="IWriter.UpdateAsync{T}"/> and <see cref="IStatusWriter.UpdateAsync{T}"/>.
/// </summary>
public sealed class UpdateOptions
{
    public IList<string>? DryRun { get; set; }
    public string? FieldManager { get; set; }
    public string? FieldValidation { get; set; }

    public bool IsDryRun => DryRun?.Contains("All", StringComparer.OrdinalIgnoreCase) ?? false;
}

/// <summary>
/// Options for <see cref="IWriter.DeleteAsync{T}"/>.
/// </summary>
public sealed class DeleteOptions
{
    public long? GracePeriodSeconds { get; set; }
    public string? PropagationPolicy { get; set; }
    public IList<string>? DryRun { get; set; }
    public string? PreconditionsUid { get; set; }
    public string? PreconditionsResourceVersion { get; set; }

    public bool IsDryRun => DryRun?.Contains("All", StringComparer.OrdinalIgnoreCase) ?? false;
}

/// <summary>
/// Options for <see cref="IWriter.DeleteAllOfAsync{T}"/>.
/// </summary>
public sealed class DeleteAllOfOptions
{
    public string? Namespace { get; set; }
    public string? LabelSelector { get; set; }
    public V1LabelSelector? LabelSelectorObject { get; set; }
    public string? FieldSelector { get; set; }
    public IDictionary<string, string>? FieldSelectorMap { get; set; }
    public long? GracePeriodSeconds { get; set; }
    public string? PropagationPolicy { get; set; }
    public IList<string>? DryRun { get; set; }

    public ListOptions ToListOptions() => new()
    {
        Namespace = Namespace,
        LabelSelector = LabelSelector,
        LabelSelectorObject = LabelSelectorObject,
        FieldSelector = FieldSelector,
        FieldSelectorMap = FieldSelectorMap
    };

    public DeleteOptions ToDeleteOptions() => new()
    {
        GracePeriodSeconds = GracePeriodSeconds,
        PropagationPolicy = PropagationPolicy,
        DryRun = DryRun
    };
}

/// <summary>
/// Options for <see cref="IWriter.PatchAsync{T}"/> and <see cref="IStatusWriter.PatchAsync{T}"/>.
/// </summary>
public sealed class PatchOptions
{
    public IList<string>? DryRun { get; set; }
    public string? FieldManager { get; set; }
    public string? FieldValidation { get; set; }
    public bool? Force { get; set; }

    public bool IsDryRun => DryRun?.Contains("All", StringComparer.OrdinalIgnoreCase) ?? false;
}

/// <summary>
/// Options for Server-Side Apply via <see cref="IWriter.ApplyAsync"/>,
/// <see cref="IStatusWriter.ApplyAsync"/>, and <see cref="ISubResourceClient.ApplyAsync"/>.
/// Mirrors <c>sigs.k8s.io/controller-runtime/pkg/client.ApplyOptions</c>.
/// </summary>
public sealed class ApplyOptions
{
    public IList<string>? DryRun { get; set; }
    public string? FieldManager { get; set; }
    public string? FieldValidation { get; set; }
    public bool? Force { get; set; }

    public bool IsDryRun => DryRun?.Contains("All", StringComparer.OrdinalIgnoreCase) ?? false;

    public PatchOptions ToPatchOptions() => new()
    {
        DryRun = DryRun is null ? null : [.. DryRun],
        FieldManager = FieldManager,
        FieldValidation = FieldValidation,
        Force = Force
    };
}
