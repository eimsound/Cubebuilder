using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using k8s.Models;
using KubeMachinery.Meta;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;

namespace ControllerRuntime.Client;

public sealed partial class InMemoryFakeClient
{
    // Mirrors EvictionREST in pkg/registry/core/pod/storage/eviction.go. The
    // disruption controller supplies the budget status independently of eviction.
    private FakeClientWatchEvent? ReserveDisruptionLocked(NamespacedName key, JsonObject pod, bool dryRun)
    {
        if (GetNestedString(pod, "status", "phase") is "Pending" or "Succeeded" or "Failed" ||
            pod["metadata"]?["deletionTimestamp"] is not null) return null;

        var labels = ExtractLabels(pod);
        var budgetGvk = new GroupVersionKind("policy", "v1", "PodDisruptionBudget");
        V1PodDisruptionBudget? budget = null;
        foreach (var ((gvk, candidate), document) in _store)
        {
            if (gvk != budgetGvk || candidate.Namespace != key.Namespace) continue;
            var pdb = DeserializeObject<V1PodDisruptionBudget>(document);
            if (pdb.Spec?.Selector is not { } selector || !MatchesBudget(selector, labels)) continue;
            if (budget is not null)
                throw new KubeApiException(HttpStatusCode.InternalServerError, "InternalError",
                    "The eviction subresource does not support multiple matching PodDisruptionBudgets.");
            budget = pdb;
        }
        if (budget is null) return null;

        var status = budget.Status ?? new V1PodDisruptionBudgetStatus();
        var ready = (pod["status"]?["conditions"] as JsonArray)?.OfType<JsonObject>()
            .FirstOrDefault(c => c["type"]?.ToString() == "Ready")?["status"]?.ToString() == "True";
        // EvictionREST takes both unready shortcuts before checkAndDecrement
        // checks observedGeneration, even for the default IfHealthyBudget policy.
        if (!ready && (budget.Spec.UnhealthyPodEvictionPolicy == "AlwaysAllow" ||
            status.DesiredHealthy > 0 && status.CurrentHealthy >= status.DesiredHealthy)) return null;

        var name = budget.Metadata.Name;
        if ((status.ObservedGeneration ?? 0) < budget.Metadata.Generation)
            throw BudgetDenied(name, "status has not caught up with the latest generation", retryAfterSeconds: 10);
        if (status.DisruptionsAllowed < 0)
            throw BudgetDenied(name, "disruptionsAllowed is negative", forbidden: true);
        if (status.DisruptedPods?.Count > 2000)
            throw BudgetDenied(name, "too many pending disruptions", forbidden: true);
        if (status.DisruptionsAllowed is not > 0)
        {
            var condition = status.Conditions?.FirstOrDefault(c => c?.Type == "DisruptionAllowed");
            throw BudgetDenied(name, condition switch
            {
                { Status: "False", Reason: "SyncFailed", Message.Length: > 0 } =>
                    $"does not allow evicting pods currently because it failed sync: {condition.Message}",
                _ when status.CurrentHealthy <= status.DesiredHealthy =>
                    $"needs {status.DesiredHealthy} healthy pods and has {status.CurrentHealthy} currently",
                { Status: "False", Message.Length: > 0 } =>
                    $"does not allow evicting pods currently ({condition.Reason}): {condition.Message}",
                _ => "does not allow evicting pods currently"
            });
        }
        if (dryRun) return null;

        if (--status.DisruptionsAllowed == 0)
            StatusConditions.SetStatusCondition(status.Conditions ??= [], new V1Condition
            {
                Type = "DisruptionAllowed", Status = "False", Reason = "InsufficientPods",
                Message = "", ObservedGeneration = status.ObservedGeneration
            });
        (status.DisruptedPods ??= new Dictionary<string, DateTime?>())[key.Name] = DateTime.UtcNow;

        var budgetKey = new NamespacedName(key.Namespace, name);
        var existing = _store[(budgetGvk, budgetKey)];
        var updated = existing.DeepClone().AsObject();
        updated["status"] = JsonSerializer.SerializeToNode(status, KubeJsonSerializer.GetTypeInfo<V1PodDisruptionBudgetStatus>());
        return WriteLocked(budget, budgetGvk, budgetKey, existing, updated, dryRun: false);
    }

    private static bool MatchesBudget(V1LabelSelector selector, IDictionary<string, string> labels)
    {
        // LabelSelectorAsSelector skips invalid selectors. A null selector
        // matches nothing in policy/v1, while an empty selector matches all.
        foreach (var requirement in selector.MatchExpressions ?? [])
        {
            if (requirement is null || string.IsNullOrEmpty(requirement.Key) || (requirement.OperatorProperty switch
                {
                    "In" or "NotIn" => requirement.Values is not { Count: > 0 },
                    "Exists" or "DoesNotExist" => requirement.Values is { Count: > 0 },
                    _ => true
                })) return false;
        }
        return LabelSelectorMatcher.Matches(selector, labels);
    }

    private static KubeApiException BudgetDenied(string name, string detail, int retryAfterSeconds = 0, bool forbidden = false)
    {
        var code = forbidden ? HttpStatusCode.Forbidden : HttpStatusCode.TooManyRequests;
        var message = forbidden ? $"PodDisruptionBudget {name}: {detail}."
            : "Cannot evict pod as it would violate the pod's disruption budget.";
        return new KubeApiException(code, code.ToString(), message, new V1Status
        {
            Code = (int)code, Reason = code.ToString(), Status = "Failure", Message = message,
            Details = new()
            {
                RetryAfterSeconds = retryAfterSeconds,
                Causes = [new() { Reason = "DisruptionBudget", Message = $"The disruption budget {name} {detail}." }]
            }
        });
    }
}
