using System.Net;
using System.Text.Json;
using k8s;
using k8s.Autorest;
using k8s.Models;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using KubeMachinery.Validation;

namespace KubeMachinery.Meta;

/// <summary>
/// Evaluates Kubernetes V1LabelSelector and string label selector expressions against label maps.
/// </summary>
public static class LabelSelectorMatcher
{
    public static bool Matches(V1LabelSelector? selector, IDictionary<string, string>? labels)
    {
        if (selector is null)
        {
            return true;
        }

        labels ??= new Dictionary<string, string>();

        if (selector.MatchLabels is not null)
        {
            foreach (var (key, value) in selector.MatchLabels)
            {
                if (!labels.TryGetValue(key, out var actual) || !string.Equals(actual, value, StringComparison.Ordinal))
                {
                    return false;
                }
            }
        }

        if (selector.MatchExpressions is not null)
        {
            foreach (var expr in selector.MatchExpressions)
            {
                var hasKey = labels.TryGetValue(expr.Key, out var actual);
                var values = expr.Values ?? [];
                var matched = expr.OperatorProperty switch
                {
                    "In" => hasKey && values.Contains(actual!, StringComparer.Ordinal),
                    "NotIn" => !hasKey || !values.Contains(actual!, StringComparer.Ordinal),
                    "Exists" => hasKey,
                    "DoesNotExist" => !hasKey,
                    _ => throw new ArgumentException($"Unsupported label selector operator '{expr.OperatorProperty}'.")
                };

                if (!matched)
                {
                    return false;
                }
            }
        }

        return true;
    }

    public static bool Matches(string? selectorExpression, IDictionary<string, string>? labels)
    {
        if (string.IsNullOrWhiteSpace(selectorExpression))
        {
            return true;
        }

        var selector = Parse(selectorExpression);
        return Matches(selector, labels);
    }

    public static V1LabelSelector Parse(string expression)
    {
        var selector = new V1LabelSelector
        {
            MatchLabels = new Dictionary<string, string>(),
            MatchExpressions = []
        };

        if (string.IsNullOrWhiteSpace(expression))
        {
            return selector;
        }

        foreach (var rawToken in SplitTopLevel(expression, ','))
        {
            var token = rawToken.Trim();
            if (FieldSelectorMatcher.TryParseEquality(token) is { } comparison)
            {
                var key = ValidateKey(comparison.Field);
                var value = ValidateValue(comparison.Value);
                if (!comparison.EqualsOperator || !selector.MatchLabels.TryAdd(key, value))
                {
                    // Requirements are ANDed, including repeated equalities for the same key.
                    selector.MatchExpressions.Add(new V1LabelSelectorRequirement
                    {
                        Key = key, OperatorProperty = comparison.EqualsOperator ? "In" : "NotIn", Values = [value]
                    });
                }
                continue;
            }

            var open = token.IndexOf('(');
            if (open >= 0)
            {
                if (!token.EndsWith(')')) throw new FormatException($"Invalid label selector '{token}'.");
                var parts = token[..open].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                var values = token[(open + 1)..^1];
                if (parts.Length != 2 || parts[1] is not ("in" or "notin") || string.IsNullOrWhiteSpace(values))
                {
                    throw new FormatException($"Invalid label selector '{token}'.");
                }
                selector.MatchExpressions.Add(new V1LabelSelectorRequirement
                {
                    Key = ValidateKey(parts[0]), OperatorProperty = parts[1] == "in" ? "In" : "NotIn",
                    Values = values.Split(',', StringSplitOptions.TrimEntries).Select(ValidateValue).ToList()
                });
                continue;
            }

            var negated = token.StartsWith('!');
            selector.MatchExpressions.Add(new V1LabelSelectorRequirement
            {
                Key = ValidateKey(negated ? token[1..].Trim() : token),
                OperatorProperty = negated ? "DoesNotExist" : "Exists"
            });
        }

        return selector;
    }

    public static string Format(V1LabelSelector? selector)
    {
        if (selector is null)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        if (selector.MatchLabels is not null)
        {
            foreach (var (k, v) in selector.MatchLabels.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                parts.Add($"{k}={v}");
            }
        }

        if (selector.MatchExpressions is not null)
        {
            foreach (var expr in selector.MatchExpressions)
            {
                var formatted = expr.OperatorProperty switch
                {
                    "In" => $"{expr.Key} in ({string.Join(',', expr.Values ?? [])})",
                    "NotIn" => $"{expr.Key} notin ({string.Join(',', expr.Values ?? [])})",
                    "Exists" => expr.Key,
                    "DoesNotExist" => $"!{expr.Key}",
                    _ => throw new ArgumentException($"Unsupported operator '{expr.OperatorProperty}'.")
                };
                parts.Add(formatted);
            }
        }

        return string.Join(',', parts);
    }

    private static string ValidateKey(string key) => KubeValidation.IsQualifiedName(key).Count == 0
        ? key : throw new FormatException($"Invalid label key '{key}'.");

    private static string ValidateValue(string value) => KubeValidation.IsValidLabelValue(value).Count == 0
        ? value : throw new FormatException($"Invalid label value '{value}'.");

    private static List<string> SplitTopLevel(string input, char separator)
    {
        var result = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            if (c == '(') depth++;
            else if (c == ')') depth--;
            else if (c == separator && depth == 0)
            {
                result.Add(input[start..i]);
                start = i + 1;
            }
        }

        if (depth != 0) throw new FormatException($"Unbalanced parentheses in selector '{input}'.");
        result.Add(input[start..]);
        return result;
    }
}

/// <summary>
/// Parses and evaluates Kubernetes field selectors (e.g. "metadata.name=foo,status.phase!=Failed").
/// </summary>
public static class FieldSelectorMatcher
{
    public sealed record Requirement(string Field, string Value, bool EqualsOperator);

    public static IReadOnlyList<Requirement> Parse(string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            return [];
        }

        var reqs = new List<Requirement>();
        foreach (var raw in expression.Split(',', StringSplitOptions.TrimEntries))
        {
            var requirement = TryParseEquality(raw);
            if (requirement is null || requirement.Field.Length == 0)
            {
                throw new FormatException($"Invalid field selector requirement '{raw}'.");
            }
            reqs.Add(requirement);
        }

        return reqs;
    }

    internal static Requirement? TryParseEquality(string token)
    {
        var equal = token.IndexOf('=');
        if (equal < 0) return null;
        var negated = equal > 0 && token[equal - 1] == '!';
        var start = negated ? equal - 1 : equal;
        var end = equal + 1;
        if (!negated && end < token.Length && token[end] == '=') end++;
        return new Requirement(token[..start].Trim(), token[end..].Trim(), !negated);
    }

    public static bool Matches(
        IReadOnlyList<Requirement> requirements,
        Func<string, IEnumerable<string>> fieldValueResolver)
    {
        foreach (var req in requirements)
        {
            var values = fieldValueResolver(req.Field);
            var hasMatch = values.Contains(req.Value, StringComparer.Ordinal);
            if (req.EqualsOperator && !hasMatch)
            {
                return false;
            }

            if (!req.EqualsOperator && hasMatch)
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Port of k8s.io/apimachinery/pkg/api/meta/conditions.go for managing V1Condition lists.
/// </summary>
public static class StatusConditions
{
    public static bool SetStatusCondition(IList<V1Condition> conditions, V1Condition newCondition)
    {
        ArgumentNullException.ThrowIfNull(conditions);
        ArgumentNullException.ThrowIfNull(newCondition);

        var now = DateTime.UtcNow;
        var existing = FindStatusCondition(conditions, newCondition.Type);
        if (existing is null)
        {
            newCondition = KubeDeepCopyHelper.DeepCopy(newCondition);
            if (newCondition.LastTransitionTime == default)
            {
                newCondition.LastTransitionTime = now;
            }

            conditions.Add(newCondition);
            return true;
        }

        var changed = false;
        if (!string.Equals(existing.Status, newCondition.Status, StringComparison.Ordinal))
        {
            existing.Status = newCondition.Status;
            existing.LastTransitionTime = newCondition.LastTransitionTime == default ? now : newCondition.LastTransitionTime;
            changed = true;
        }
        else if (existing.LastTransitionTime == default)
        {
            existing.LastTransitionTime = newCondition.LastTransitionTime == default ? now : newCondition.LastTransitionTime;
            changed = true;
        }

        if (!string.Equals(existing.Reason, newCondition.Reason, StringComparison.Ordinal))
        {
            existing.Reason = newCondition.Reason;
            changed = true;
        }

        if (!string.Equals(existing.Message, newCondition.Message, StringComparison.Ordinal))
        {
            existing.Message = newCondition.Message;
            changed = true;
        }

        if (existing.ObservedGeneration != newCondition.ObservedGeneration)
        {
            existing.ObservedGeneration = newCondition.ObservedGeneration;
            changed = true;
        }

        return changed;
    }

    public static bool RemoveStatusCondition(IList<V1Condition> conditions, string conditionType)
    {
        ArgumentNullException.ThrowIfNull(conditions);
        var idx = -1;
        for (var i = 0; i < conditions.Count; i++)
        {
            if (string.Equals(conditions[i].Type, conditionType, StringComparison.Ordinal))
            {
                idx = i;
                break;
            }
        }

        if (idx < 0)
        {
            return false;
        }

        conditions.RemoveAt(idx);
        return true;
    }

    public static V1Condition? FindStatusCondition(IEnumerable<V1Condition>? conditions, string conditionType) =>
        conditions?.FirstOrDefault(c => string.Equals(c.Type, conditionType, StringComparison.Ordinal));

    public static bool IsStatusConditionTrue(IEnumerable<V1Condition>? conditions, string conditionType) =>
        IsStatusConditionPresentAndEqual(conditions, conditionType, "True");

    public static bool IsStatusConditionFalse(IEnumerable<V1Condition>? conditions, string conditionType) =>
        IsStatusConditionPresentAndEqual(conditions, conditionType, "False");

    public static bool IsStatusConditionPresentAndEqual(IEnumerable<V1Condition>? conditions, string conditionType, string status)
    {
        var found = FindStatusCondition(conditions, conditionType);
        return found is not null && string.Equals(found.Status, status, StringComparison.Ordinal);
    }
}

/// <summary>
/// Helpers for Kubernetes metadata finalizers.
/// </summary>
public static class FinalizerHelper
{
    public static bool ContainsFinalizer(IKubernetesObject<V1ObjectMeta> obj, string finalizer)
    {
        ArgumentNullException.ThrowIfNull(obj);
        return obj.Metadata?.Finalizers?.Contains(finalizer, StringComparer.Ordinal) ?? false;
    }

    public static bool AddFinalizer(IKubernetesObject<V1ObjectMeta> obj, string finalizer)
    {
        ArgumentNullException.ThrowIfNull(obj);
        obj.Metadata ??= new V1ObjectMeta();
        obj.Metadata.Finalizers ??= [];
        if (obj.Metadata.Finalizers.Contains(finalizer, StringComparer.Ordinal))
        {
            return false;
        }

        obj.Metadata.Finalizers.Add(finalizer);
        return true;
    }

    public static bool RemoveFinalizer(IKubernetesObject<V1ObjectMeta> obj, string finalizer)
    {
        ArgumentNullException.ThrowIfNull(obj);
        if (obj.Metadata?.Finalizers is null)
        {
            return false;
        }

        var removed = false;
        for (var i = obj.Metadata.Finalizers.Count - 1; i >= 0; i--)
        {
            if (string.Equals(obj.Metadata.Finalizers[i], finalizer, StringComparison.Ordinal))
            {
                obj.Metadata.Finalizers.RemoveAt(i);
                removed = true;
            }
        }

        return removed;
    }
}

/// <summary>
/// Helpers for Kubernetes OwnerReferences (controller ownership and garbage collection).
/// </summary>
public static class OwnerReferenceHelper
{
    public static V1OwnerReference? GetControllerOf(IKubernetesObject<V1ObjectMeta> obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        return obj.Metadata?.OwnerReferences?.FirstOrDefault(r => r.Controller == true);
    }

    public static bool IsControlledBy(IKubernetesObject<V1ObjectMeta> obj, IKubernetesObject<V1ObjectMeta> owner)
    {
        var ctrl = GetControllerOf(obj);
        return ctrl is not null && !string.IsNullOrEmpty(owner.Metadata?.Uid) && ctrl.Uid == owner.Metadata.Uid;
    }

    public static bool HasOwnerReference(IKubernetesObject<V1ObjectMeta> obj, IKubernetesObject<V1ObjectMeta> owner)
    {
        ArgumentNullException.ThrowIfNull(obj);
        ArgumentNullException.ThrowIfNull(owner);
        var ownerUid = owner.Metadata?.Uid;
        if (string.IsNullOrEmpty(ownerUid))
        {
            return false;
        }

        return obj.Metadata?.OwnerReferences?.Any(r =>
            r.Uid == ownerUid && r.Name == owner.Metadata?.Name) ?? false;
    }

    public static void SetControllerReference(
        IKubernetesObject<V1ObjectMeta> owner,
        IKubernetesObject<V1ObjectMeta> controlled,
        Scheme scheme,
        bool blockOwnerDeletion = true)
    {
        SetOwnerReferenceCore(owner, controlled, scheme, isController: true, blockOwnerDeletion);
    }

    public static void SetOwnerReference(
        IKubernetesObject<V1ObjectMeta> owner,
        IKubernetesObject<V1ObjectMeta> owned,
        Scheme scheme,
        bool? blockOwnerDeletion = null)
    {
        SetOwnerReferenceCore(owner, owned, scheme, isController: false, blockOwnerDeletion);
    }

    public static bool RemoveOwnerReference(IKubernetesObject<V1ObjectMeta> owner, IKubernetesObject<V1ObjectMeta> owned)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(owned);
        var ownerUid = owner.Metadata?.Uid;
        if (owned.Metadata?.OwnerReferences is null || string.IsNullOrEmpty(ownerUid))
        {
            return false;
        }

        var removed = false;
        for (var i = owned.Metadata.OwnerReferences.Count - 1; i >= 0; i--)
        {
            if (owned.Metadata.OwnerReferences[i].Uid == ownerUid)
            {
                owned.Metadata.OwnerReferences.RemoveAt(i);
                removed = true;
            }
        }

        return removed;
    }

    private static void SetOwnerReferenceCore(
        IKubernetesObject<V1ObjectMeta> owner,
        IKubernetesObject<V1ObjectMeta> owned,
        Scheme scheme,
        bool isController,
        bool? blockOwnerDeletion)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(owned);
        ArgumentNullException.ThrowIfNull(scheme);

        if (string.IsNullOrWhiteSpace(owner.Metadata?.Name) || string.IsNullOrWhiteSpace(owner.Metadata.Uid))
        {
            throw new ArgumentException("Owner metadata must include a name and UID.", nameof(owner));
        }

        var ownerGvk = scheme.TryGetGvk(owner.GetType(), out var gvk)
            ? gvk
            : GroupVersionKind.FromApiVersionAndKind(owner.ApiVersion, owner.Kind);

        if (string.IsNullOrEmpty(ownerGvk.Version) || string.IsNullOrEmpty(ownerGvk.Kind))
        {
            throw new InvalidOperationException($"Cannot determine GVK for owner type '{owner.GetType().FullName}'.");
        }

        var ownerNs = owner.Metadata.NamespaceProperty ?? string.Empty;
        var ownedNs = owned.Metadata?.NamespaceProperty ?? string.Empty;
        var namespaced = scheme.TryGetEntry(ownerGvk, out var ownerEntry)
            ? ownerEntry.Scope == ResourceScope.Namespaced : ownerNs.Length != 0;
        if (namespaced)
        {
            var knownScope = scheme.TryGetEntry(owned.GetType(), out var ownedEntry) ||
                             scheme.TryGetEntry(GroupVersionKind.FromApiVersionAndKind(owned.ApiVersion, owned.Kind), out ownedEntry);
            if (knownScope ? ownedEntry!.Scope == ResourceScope.Cluster : ownedNs.Length == 0)
            {
                throw new InvalidOperationException("A cluster-scoped object cannot have a namespaced owner.");
            }
            if (ownerNs != ownedNs)
            {
                throw new InvalidOperationException(
                    $"Cross-namespace owner references are disallowed (owner namespace '{ownerNs}', owned namespace '{ownedNs}').");
            }
        }

        owned.Metadata ??= new V1ObjectMeta();
        owned.Metadata.OwnerReferences ??= [];

        var newRef = new V1OwnerReference
        {
            ApiVersion = ownerGvk.ApiVersion,
            Kind = ownerGvk.Kind,
            Name = owner.Metadata.Name,
            Uid = owner.Metadata.Uid,
            Controller = isController ? true : null,
            BlockOwnerDeletion = blockOwnerDeletion
        };

        var idx = -1;
        for (var i = 0; i < owned.Metadata.OwnerReferences.Count; i++)
        {
            var r = owned.Metadata.OwnerReferences[i];
            var sameObject = GroupVersion.Parse(r.ApiVersion).Group == ownerGvk.Group &&
                             r.Kind == newRef.Kind && r.Name == newRef.Name;
            if (r.Controller == true && (isController || sameObject) && (!sameObject || r.Uid != newRef.Uid))
            {
                throw new InvalidOperationException(
                    $"Object '{owned.Metadata.Name}' is already owned by controller '{r.Kind}/{r.Name}'.");
            }
            if (sameObject) idx = i;
        }

        if (idx >= 0)
        {
            var existing = owned.Metadata.OwnerReferences[idx];
            if (!isController) newRef.Controller = existing.Controller;
            newRef.BlockOwnerDeletion ??= existing.BlockOwnerDeletion;
            owned.Metadata.OwnerReferences[idx] = newRef;
        }
        else
        {
            owned.Metadata.OwnerReferences.Add(newRef);
        }
    }
}

/// <summary>
/// Structured Kubernetes API status exception carrying HTTP status code and reason.
/// </summary>
public sealed class KubeApiException : Exception
{
    public HttpStatusCode StatusCode { get; }
    public string Reason { get; }
    public V1Status? Status { get; }

    public KubeApiException(HttpStatusCode statusCode, string reason, string message, V1Status? status = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Reason = reason;
        Status = status;
    }

    public static KubeApiException NotFound(string resource, string name) =>
        new(HttpStatusCode.NotFound, "NotFound", $"{resource} \"{name}\" not found");

    public static KubeApiException AlreadyExists(string resource, string name) =>
        new(HttpStatusCode.Conflict, "AlreadyExists", $"{resource} \"{name}\" already exists");

    public static KubeApiException Conflict(string resource, string name, string? detail = null) =>
        new(HttpStatusCode.Conflict, "Conflict", detail ?? $"Operation cannot be fulfilled on {resource} \"{name}\": resourceVersion mismatch");

    public static KubeApiException Forbidden(string message) =>
        new(HttpStatusCode.Forbidden, "Forbidden", message);

    public static KubeApiException Invalid(string message) =>
        new(HttpStatusCode.UnprocessableEntity, "Invalid", message);

    public static KubeApiException Gone(string message) =>
        new(HttpStatusCode.Gone, "Expired", message);
}

/// <summary>
/// Port of k8s.io/apimachinery/pkg/api/errors helper predicates.
/// Works seamlessly with both <see cref="KubeApiException"/> and KubernetesClient <see cref="HttpOperationException"/>.
/// </summary>
public static class KubeErrorHelper
{
    public static HttpStatusCode? GetStatusCode(Exception? ex) => ex switch
    {
        KubeApiException k => k.StatusCode,
        KubernetesException ke when ke.Status?.Code is int code => (HttpStatusCode)code,
        HttpOperationException h => TryExtractStatus(h.Response?.Content)?.Code is int bodyCode
            ? (HttpStatusCode)bodyCode : h.Response?.StatusCode,
        _ => ex?.InnerException is not null ? GetStatusCode(ex.InnerException) : null
    };

    public static string? GetReason(Exception? ex)
    {
        switch (ex)
        {
            case null:
                return null;
            case KubeApiException k:
                return k.Reason;
            case KubernetesException ke when !string.IsNullOrEmpty(ke.Status?.Reason):
                return ke.Status.Reason;
            case HttpOperationException h:
                var parsedReason = TryExtractStatus(h.Response?.Content)?.Reason;
                if (!string.IsNullOrEmpty(parsedReason))
                {
                    return parsedReason;
                }
                break;
        }

        return ex.InnerException is not null ? GetReason(ex.InnerException) : null;
    }

    public static bool IsNotFound(Exception? ex) =>
        string.Equals(GetReason(ex), "NotFound", StringComparison.Ordinal) ||
        GetStatusCode(ex) == HttpStatusCode.NotFound;

    public static bool IsAlreadyExists(Exception? ex) =>
        string.Equals(GetReason(ex), "AlreadyExists", StringComparison.Ordinal);

    public static bool IsConflict(Exception? ex)
    {
        var reason = GetReason(ex);
        if (string.Equals(reason, "Conflict", StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(reason, "AlreadyExists", StringComparison.Ordinal))
        {
            return false;
        }

        return GetStatusCode(ex) == HttpStatusCode.Conflict;
    }

    public static bool IsForbidden(Exception? ex) =>
        string.Equals(GetReason(ex), "Forbidden", StringComparison.Ordinal) ||
        GetStatusCode(ex) == HttpStatusCode.Forbidden;

    public static bool IsBadRequest(Exception? ex) =>
        string.Equals(GetReason(ex), "BadRequest", StringComparison.Ordinal) ||
        GetStatusCode(ex) == HttpStatusCode.BadRequest;

    public static bool IsInvalid(Exception? ex) =>
        string.Equals(GetReason(ex), "Invalid", StringComparison.Ordinal) ||
        GetStatusCode(ex) == HttpStatusCode.UnprocessableEntity;

    public static bool IsGone(Exception? ex) =>
        string.Equals(GetReason(ex), "Gone", StringComparison.Ordinal) ||
        string.Equals(GetReason(ex), "Expired", StringComparison.Ordinal) ||
        GetStatusCode(ex) == HttpStatusCode.Gone;

    public static Exception? IgnoreNotFound(Exception? ex) => IsNotFound(ex) ? null : ex;

    private static V1Status? TryExtractStatus(string? responseContent)
    {
        if (string.IsNullOrWhiteSpace(responseContent))
        {
            return null;
        }

        try
        {
            return KubeJsonSerializer.Deserialize<V1Status>(responseContent);
        }
        catch (JsonException)
        {
        }

        return null;
    }
}
