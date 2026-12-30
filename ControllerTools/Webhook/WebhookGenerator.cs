using System.Globalization;
using System.Text.Json;
using ControllerTools.Loader;
using ControllerTools.Markers;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using KubeMachinery.Validation;
using Microsoft.CodeAnalysis;

namespace ControllerTools.Webhook;

/// <summary>
/// Options for <see cref="WebhookGenerator"/>.
/// </summary>
public sealed class WebhookGeneratorOptions
{
    public string FileName { get; set; } = "manifests.yaml";
    public string DefaultServiceName { get; set; } = "webhook-service";
    public string DefaultServiceNamespace { get; set; } = "system";
    public string? HeaderText { get; set; }
}

/// <summary>
/// Output of <see cref="WebhookGenerator"/>.
/// </summary>
public sealed record GeneratedWebhookResult(
    string FileName,
    string YamlContent,
    IReadOnlyList<Dictionary<string, object?>> Manifests);

/// <summary>
/// Generates Kubernetes <c>admissionregistration.k8s.io/v1</c>
/// <c>MutatingWebhookConfiguration</c> and <c>ValidatingWebhookConfiguration</c> manifests
/// from <c>[KubebuilderWebhook]</c> attributes and <c>// +kubebuilder:webhook:...</c> comments.
/// </summary>
public sealed class WebhookGenerator
{
    private const string SupportedWebhookVersion = "v1";
    private static readonly string[] Operations = ["*", "CONNECT", "CREATE", "DELETE", "UPDATE"];

    private static readonly Dictionary<string, string[]> Enums = new(StringComparer.Ordinal)
    {
        ["failurePolicy"] = ["Ignore", "Fail"],
        ["matchPolicy"] = ["Exact", "Equivalent"],
        ["reinvocationPolicy"] = ["Never", "IfNeeded"],
        ["sideEffects"] = ["None", "NoneOnDryRun"]
    };

    private static readonly string[] ValidRuleScopes = ["*", "Cluster", "Namespaced"];

    private static readonly PatchField Text = new(JsonValueKind.String);
    private static readonly PatchField Number = new(JsonValueKind.Number);
    private static readonly PatchField StringList = new(JsonValueKind.Array, ElementKind: JsonValueKind.String, IsPrimitiveList: true);
    private static readonly PatchField StringMap = new(JsonValueKind.Object, MapValueKind: JsonValueKind.String);

    private static readonly PatchField Selector = new(JsonValueKind.Object, new(StringComparer.Ordinal)
    {
        ["matchExpressions"] = new(JsonValueKind.Array, new(StringComparer.Ordinal)
        {
            ["key"] = Text, ["operator"] = Text, ["values"] = StringList
        }),
        ["matchLabels"] = StringMap
    });

    /// <summary>The <c>admissionregistration.k8s.io/v1</c> <c>ValidatingWebhook</c> fields a patch may set.</summary>
    private static readonly Dictionary<string, PatchField> WebhookFields = new(StringComparer.Ordinal)
    {
        ["admissionReviewVersions"] = StringList,
        ["clientConfig"] = new(JsonValueKind.Object, new(StringComparer.Ordinal)
        {
            ["caBundle"] = Text,
            ["service"] = new(JsonValueKind.Object, new(StringComparer.Ordinal)
            {
                ["name"] = Text, ["namespace"] = Text, ["path"] = Text, ["port"] = Number
            }),
            ["url"] = Text
        }),
        ["failurePolicy"] = Text,
        ["matchConditions"] = new(
            JsonValueKind.Array,
            new(StringComparer.Ordinal) { ["expression"] = Text, ["name"] = Text },
            MergeKey: "name"),
        ["matchPolicy"] = Text,
        ["name"] = Text,
        ["namespaceSelector"] = Selector,
        ["objectSelector"] = Selector,
        ["rules"] = new(JsonValueKind.Array, new(StringComparer.Ordinal)
        {
            ["apiGroups"] = StringList,
            ["apiVersions"] = StringList,
            ["operations"] = StringList,
            ["resources"] = StringList,
            ["scope"] = Text
        }),
        ["sideEffects"] = Text,
        ["timeoutSeconds"] = Number
    };

    private static readonly Dictionary<string, PatchField> MutatingWebhookFields = new(WebhookFields, StringComparer.Ordinal)
    {
        ["reinvocationPolicy"] = Text
    };

    private readonly WebhookGeneratorOptions _options;

    public WebhookGenerator(WebhookGeneratorOptions? options = null)
    {
        _options = options ?? new WebhookGeneratorOptions();
    }

    public GeneratedWebhookResult? Generate(LoadedCompilation loaded)
    {
        ArgumentNullException.ThrowIfNull(loaded);

        loaded.EnsureMarkersValid();
        var (webhooks, configMarkers) = CollectWebhooks(loaded);
        ValidateUniqueWebhookConfigurations(configMarkers);
        if (webhooks.Count == 0)
        {
            return null;
        }

        var mutating = webhooks
            .Where(w => w.Mutating)
            .OrderBy(w => w.Name, StringComparer.Ordinal)
            .ThenBy(w => w.Path ?? w.Url ?? string.Empty, StringComparer.Ordinal)
            .ToList();

        var validating = webhooks
            .Where(w => !w.Mutating)
            .OrderBy(w => w.Name, StringComparer.Ordinal)
            .ThenBy(w => w.Path ?? w.Url ?? string.Empty, StringComparer.Ordinal)
            .ToList();

        var manifests = new List<Dictionary<string, object?>>();
        var yamlDocs = new List<string>();

        if (mutating.Count > 0)
        {
            ValidateUniqueNames(mutating, "MutatingWebhookConfiguration");
            var entries = mutating.Select(BuildWebhookEntry).ToList();
            ValidateUniqueEntryNames(entries, mutating, "MutatingWebhookConfiguration");

            var configName = configMarkers.FirstOrDefault(c => c.Mutating && !string.IsNullOrEmpty(c.Name))?.Name
                             ?? "mutating-webhook-configuration";

            var manifest = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["apiVersion"] = "admissionregistration.k8s.io/v1",
                ["kind"] = "MutatingWebhookConfiguration",
                ["metadata"] = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["name"] = configName
                },
                ["webhooks"] = entries
            };

            manifests.Add(manifest);
            yamlDocs.Add(KubeYamlSerializer.Serialize(manifest));
        }

        if (validating.Count > 0)
        {
            ValidateUniqueNames(validating, "ValidatingWebhookConfiguration");
            var entries = validating.Select(BuildWebhookEntry).ToList();
            ValidateUniqueEntryNames(entries, validating, "ValidatingWebhookConfiguration");

            var configName = configMarkers.FirstOrDefault(c => !c.Mutating && !string.IsNullOrEmpty(c.Name))?.Name
                             ?? "validating-webhook-configuration";

            var manifest = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["apiVersion"] = "admissionregistration.k8s.io/v1",
                ["kind"] = "ValidatingWebhookConfiguration",
                ["metadata"] = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["name"] = configName
                },
                ["webhooks"] = entries
            };

            manifests.Add(manifest);
            yamlDocs.Add(KubeYamlSerializer.Serialize(manifest));
        }

        var combined = "---\n" + KubeYamlSerializer.JoinYamlDocuments(yamlDocs);
        if (!string.IsNullOrWhiteSpace(_options.HeaderText))
        {
            combined = _options.HeaderText.TrimEnd() + "\n" + combined;
        }

        return new GeneratedWebhookResult(_options.FileName, combined, manifests);
    }

    private static void ValidateUniqueWebhookConfigurations(List<WebhookConfigurationMarkerInfo> configs)
    {
        bool sawMutating = false, sawValidating = false;
        foreach (var cfg in configs)
        {
            if (cfg.Mutating)
            {
                if (sawMutating)
                {
                    throw new InvalidOperationException(
                        $"{cfg.Location}: duplicate mutating kubebuilder:webhookconfiguration (name '{cfg.Name}').");
                }

                sawMutating = true;
            }
            else
            {
                if (sawValidating)
                {
                    throw new InvalidOperationException(
                        $"{cfg.Location}: duplicate validating kubebuilder:webhookconfiguration (name '{cfg.Name}').");
                }

                sawValidating = true;
            }
        }
    }

    private static void ValidateUniqueNames(List<WebhookMarkerInfo> webhooks, string configKind)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var wh in webhooks)
        {
            if (string.IsNullOrWhiteSpace(wh.Name))
            {
                throw new InvalidOperationException($"{wh.Location}: webhook in {configKind} must specify a non-empty 'name'.");
            }

            if (!seen.Add(wh.Name.Trim()))
            {
                throw new InvalidOperationException($"{wh.Location}: Duplicate webhook name '{wh.Name}' in {configKind}.");
            }
        }
    }

    private static void ValidateUniqueEntryNames(
        List<Dictionary<string, object?>> entries,
        List<WebhookMarkerInfo> webhooks,
        string configKind)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < entries.Count; i++)
        {
            var wh = webhooks[i];
            var name = entries[i].TryGetValue("name", out var raw) ? raw as string : null;
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new InvalidOperationException($"{wh.Location}: webhook in {configKind} must specify a non-empty 'name'.");
            }

            if (!seen.Add(name.Trim()))
            {
                throw new InvalidOperationException($"{wh.Location}: Duplicate webhook name '{name}' in {configKind}.");
            }
        }
    }

    private Dictionary<string, object?> BuildWebhookEntry(WebhookMarkerInfo wh)
    {
        var hasPath = !string.IsNullOrWhiteSpace(wh.Path);
        var hasUrl = !string.IsNullOrWhiteSpace(wh.Url);
        if (hasPath == hasUrl)
        {
            throw Error(wh, hasPath
                ? "cannot specify both 'path' and 'url'. Provide exactly one."
                : "must specify either 'path' or 'url'.");
        }

        if (hasPath)
        {
            try
            {
                KubeWebhookPaths.ValidateCustomPath(wh.Path!);
            }
            catch (ArgumentException ex)
            {
                throw Error(wh, $"has invalid path '{wh.Path}': {ex.Message}");
            }
        }

        if (wh.WebhookVersions.FirstOrDefault(v => v != SupportedWebhookVersion) is { } unsupported)
        {
            throw Error(wh, $"has unsupported webhookVersions '{unsupported}'. Only '{SupportedWebhookVersion}' exists since Kubernetes 1.22.");
        }

        if (wh.ServicePort is { } port && KubeValidation.IsValidPortNum(port) is { Count: > 0 } portErrors)
        {
            throw Error(wh, $"has invalid servicePort {port}: {string.Join("; ", portErrors)}");
        }

        var reviewVersions = wh.AdmissionReviewVersions
            .Cast<object?>()
            .ToList();

        var clientConfig = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (hasUrl)
        {
            clientConfig["url"] = wh.Url;
        }
        else
        {
            var service = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["name"] = string.IsNullOrWhiteSpace(wh.ServiceName) ? _options.DefaultServiceName : wh.ServiceName,
                ["namespace"] = string.IsNullOrWhiteSpace(wh.ServiceNamespace) ? _options.DefaultServiceNamespace : wh.ServiceNamespace,
                ["path"] = wh.Path!
            };
            if (wh.ServicePort is not null)
            {
                service["port"] = wh.ServicePort.Value;
            }

            clientConfig["service"] = service;
        }

        var apiGroups = wh.Groups
            .Select(g => g.Trim().Equals("core", StringComparison.OrdinalIgnoreCase) ? string.Empty : g.Trim())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(g => g, StringComparer.Ordinal)
            .Cast<object?>()
            .ToList();

        var apiVersions = wh.Versions
            .Select(v => v.Trim())
            .Where(v => v.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(v => v, StringComparer.Ordinal)
            .Cast<object?>()
            .ToList();

        var operations = wh.Verbs
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => Normalize(wh, "verbs", v, Operations))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(v => v, StringComparer.Ordinal)
            .Cast<object?>()
            .ToList();

        var resources = wh.Resources
            .Select(r => r.Trim())
            .Where(r => r.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(r => r, StringComparer.Ordinal)
            .Cast<object?>()
            .ToList();

        if (apiGroups.Count == 0 || apiVersions.Count == 0 || operations.Count == 0 || resources.Count == 0)
        {
            throw Error(wh, "must specify non-empty groups, versions, verbs, and resources.");
        }

        var rule = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["apiGroups"] = apiGroups,
            ["apiVersions"] = apiVersions,
            ["operations"] = operations,
            ["resources"] = resources
        };

        if (string.IsNullOrWhiteSpace(wh.FailurePolicy))
        {
            throw Error(wh, "must specify 'failurePolicy' ('Fail' or 'Ignore').");
        }

        var entry = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["admissionReviewVersions"] = reviewVersions,
            ["clientConfig"] = clientConfig,
            ["failurePolicy"] = Normalize(wh, "failurePolicy", wh.FailurePolicy, Enums["failurePolicy"]),
            ["name"] = wh.Name
        };

        if (!string.IsNullOrWhiteSpace(wh.MatchPolicy))
        {
            entry["matchPolicy"] = Normalize(wh, "matchPolicy", wh.MatchPolicy, Enums["matchPolicy"]);
        }

        if (!string.IsNullOrWhiteSpace(wh.ReinvocationPolicy))
        {
            if (!wh.Mutating)
            {
                throw Error(wh, "sets reinvocationPolicy, which only exists on mutating webhooks.");
            }

            entry["reinvocationPolicy"] = Normalize(wh, "reinvocationPolicy", wh.ReinvocationPolicy, Enums["reinvocationPolicy"]);
        }

        entry["rules"] = new List<object?> { rule };
        if (!string.IsNullOrWhiteSpace(wh.SideEffects))
        {
            entry["sideEffects"] = Normalize(wh, "sideEffects", wh.SideEffects, Enums["sideEffects"]);
        }

        if (wh.TimeoutSeconds is not null)
        {
            entry["timeoutSeconds"] = wh.TimeoutSeconds.Value;
        }

        // Apply optional JSON strategic merge patch
        if (!string.IsNullOrWhiteSpace(wh.Patch))
        {
            ApplyJsonPatch(entry, wh);
        }

        ValidateEntry(entry, wh);
        return entry;
    }

    private static (List<WebhookMarkerInfo> Webhooks, List<WebhookConfigurationMarkerInfo> Configs) CollectWebhooks(
        LoadedCompilation loaded)
    {
        var webhooks = new List<WebhookMarkerInfo>();
        var configs = new List<WebhookConfigurationMarkerInfo>();

        // 1. All comment markers
        foreach (var marker in loaded.AllCommentMarkers)
        {
            if (marker.Name.Equals("kubebuilder:webhook", StringComparison.OrdinalIgnoreCase))
            {
                if (MarkerExtractor.ParseWebhookFromMarker(marker) is { } wh)
                {
                    webhooks.Add(wh);
                }
            }
            else if (marker.Name.Equals("kubebuilder:webhookconfiguration", StringComparison.OrdinalIgnoreCase))
            {
                if (MarkerExtractor.ParseWebhookConfigurationFromMarker(marker) is { } cfg)
                {
                    configs.Add(cfg);
                }
            }
        }

        // 2. Assembly-level [KubebuilderWebhook] and [KubebuilderWebhookConfiguration] attributes
        foreach (var compilation in loaded.Compilations)
        {
            foreach (var attr in compilation.Assembly.GetAttributes())
            {
                if (MarkerExtractor.IsWebhookAttribute(attr))
                {
                    webhooks.Add(MarkerExtractor.ParseWebhookFromAttribute(attr));
                }
                else if (MarkerExtractor.IsWebhookConfigurationAttribute(attr))
                {
                    configs.Add(MarkerExtractor.ParseWebhookConfigurationFromAttribute(attr));
                }
            }
        }

        // 3. C# [KubebuilderWebhook] and [KubebuilderWebhookConfiguration] attributes on types and methods
        foreach (var type in loaded.DeclaredTypes)
        {
            foreach (var attr in type.GetAttributes())
            {
                if (MarkerExtractor.IsWebhookAttribute(attr))
                {
                    webhooks.Add(MarkerExtractor.ParseWebhookFromAttribute(attr));
                }
                else if (MarkerExtractor.IsWebhookConfigurationAttribute(attr))
                {
                    configs.Add(MarkerExtractor.ParseWebhookConfigurationFromAttribute(attr));
                }
            }

            foreach (var member in type.GetMembers())
            {
                if (member is INamedTypeSymbol)
                {
                    continue;
                }

                foreach (var attr in member.GetAttributes())
                {
                    if (MarkerExtractor.IsWebhookAttribute(attr))
                    {
                        webhooks.Add(MarkerExtractor.ParseWebhookFromAttribute(attr));
                    }
                }
            }
        }

        return (webhooks, configs);
    }

    private static InvalidOperationException Error(WebhookMarkerInfo wh, string message) =>
        new($"{wh.Location}: Webhook '{wh.Name}' {message}");

    /// <summary>Accepts any casing, as upstream does, and returns the spelling the API server requires.</summary>
    private static string Normalize(WebhookMarkerInfo wh, string field, string value, IReadOnlyList<string> allowed) =>
        allowed.FirstOrDefault(a => a.Equals(value.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw InvalidValue(wh, field, value, allowed);

    private static InvalidOperationException InvalidValue(WebhookMarkerInfo wh, string field, object? value, IReadOnlyList<string> allowed) =>
        Error(wh, $"has invalid {field} '{value}' for admissionregistration.k8s.io/v1. Allowed values: {string.Join(", ", allowed)}.");

    private static void ApplyJsonPatch(Dictionary<string, object?> target, WebhookMarkerInfo wh)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(wh.Patch!);
        }
        catch (JsonException ex)
        {
            throw Error(wh, $"has a patch that is not valid JSON: {ex.Message}");
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw Error(wh, $"has a patch that is not a JSON object (found {doc.RootElement.ValueKind}).");
            }

            var schema = wh.Mutating ? MutatingWebhookFields : WebhookFields;
            ValidatePatch(doc.RootElement, schema, MapValueKind: null, "patch", wh, allowDeleteDirective: false);
            MergeJsonObject(target, doc.RootElement, schema, wh);
        }
    }

    /// <summary>
    /// Rejects duplicate JSON keys, misspelled fields, unknown strategic-merge directives, and wrong JSON kinds,
    /// mirroring upstream <c>controller-tools/pkg/webhook/parser.go</c>.
    /// </summary>
    private static void ValidatePatch(
        JsonElement patch,
        Dictionary<string, PatchField>? fields,
        JsonValueKind? MapValueKind,
        string path,
        WebhookMarkerInfo wh,
        bool allowDeleteDirective)
    {
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string>? retainedSet = null;
        if (patch.TryGetProperty("$retainKeys", out var retainProp) && retainProp.ValueKind == JsonValueKind.Array &&
            retainProp.EnumerateArray().All(e => e.ValueKind == JsonValueKind.String))
        {
            retainedSet = retainProp.EnumerateArray().Select(e => e.GetString()!).ToHashSet(StringComparer.Ordinal);
        }

        foreach (var property in patch.EnumerateObject())
        {
            var propertyPath = $"{path}.{property.Name}";
            if (!seenKeys.Add(property.Name))
            {
                throw Error(wh, $"has duplicate JSON key '{propertyPath}' in patch.");
            }

            if (property.Name.StartsWith('$'))
            {
                ValidateDirective(property, fields, propertyPath, wh, allowDeleteDirective);
                continue;
            }

            if (retainedSet is not null && property.Value.ValueKind != JsonValueKind.Null && !retainedSet.Contains(property.Name))
            {
                throw Error(wh, $"sets '{propertyPath}' which is not listed in '$retainKeys'.");
            }

            if (fields is null)
            {
                if (MapValueKind is { } expectedValueKind &&
                    property.Value.ValueKind != JsonValueKind.Null &&
                    property.Value.ValueKind != expectedValueKind)
                {
                    throw Error(wh, $"has field '{propertyPath}' of kind {property.Value.ValueKind}; expected {expectedValueKind}.");
                }

                if (property.Value.ValueKind == JsonValueKind.Object)
                {
                    ValidatePatch(property.Value, null, null, propertyPath, wh, allowDeleteDirective: true);
                }

                continue;
            }

            if (!fields.TryGetValue(property.Name, out var field))
            {
                throw Error(wh, $"has unknown field '{propertyPath}'. Known fields: {string.Join(", ", fields.Keys)}.");
            }

            if (property.Value.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            if (property.Value.ValueKind != field.Kind)
            {
                throw Error(wh, $"has field '{propertyPath}' of kind {property.Value.ValueKind}; expected {field.Kind}.");
            }

            if (field.Kind == JsonValueKind.Object)
            {
                ValidatePatch(property.Value, field.Fields, field.MapValueKind, propertyPath, wh, allowDeleteDirective: true);
                continue;
            }

            if (field.Kind == JsonValueKind.Array)
            {
                var itemAllowsDelete = field.MergeKey is not null;
                foreach (var item in property.Value.EnumerateArray())
                {
                    if (field.ElementKind is { } elemKind)
                    {
                        if (item.ValueKind != elemKind)
                        {
                            throw Error(wh, $"has an entry of kind {item.ValueKind} in '{propertyPath}'; expected {elemKind}.");
                        }
                    }
                    else if (field.Fields is not null)
                    {
                        if (item.ValueKind != JsonValueKind.Object)
                        {
                            throw Error(wh, $"has an entry of kind {item.ValueKind} in '{propertyPath}'; expected Object.");
                        }

                        ValidatePatch(item, field.Fields, null, $"{propertyPath}[]", wh, allowDeleteDirective: itemAllowsDelete);
                    }
                }
            }
        }
    }

    private static void ValidateDirective(
        JsonProperty directive,
        Dictionary<string, PatchField>? fields,
        string propertyPath,
        WebhookMarkerInfo wh,
        bool allowDeleteDirective)
    {
        if (directive.Name == "$patch")
        {
            if (directive.Value.ValueKind != JsonValueKind.String ||
                directive.Value.GetString() is not ("delete" or "replace"))
            {
                throw Error(wh, $"has invalid strategic merge directive '{propertyPath}'; expected \"delete\" or \"replace\".");
            }

            if (directive.Value.GetString() == "delete" && !allowDeleteDirective)
            {
                throw Error(wh, $"cannot use '$patch: \"delete\"' at '{propertyPath}'.");
            }

            return;
        }

        if (directive.Name == "$retainKeys")
        {
            if (directive.Value.ValueKind != JsonValueKind.Array ||
                directive.Value.EnumerateArray().Any(v => v.ValueKind != JsonValueKind.String))
            {
                throw Error(wh, $"has invalid strategic merge directive '{propertyPath}'; expected an array of strings.");
            }

            if (fields is not null)
            {
                foreach (var keyElem in directive.Value.EnumerateArray())
                {
                    var retained = keyElem.GetString()!;
                    if (!fields.ContainsKey(retained))
                    {
                        throw Error(wh, $"has unknown field '{retained}' in '{propertyPath}'.");
                    }
                }
            }

            return;
        }

        if (directive.Name.StartsWith("$setElementOrder/", StringComparison.Ordinal))
        {
            var targetField = directive.Name["$setElementOrder/".Length..];
            if (fields is null || !fields.TryGetValue(targetField, out var sliceField) || sliceField.Kind != JsonValueKind.Array)
            {
                throw Error(wh, $"has invalid directive '{propertyPath}': '{targetField}' is not a list field.");
            }

            if (directive.Value.ValueKind != JsonValueKind.Array)
            {
                throw Error(wh, $"has invalid directive '{propertyPath}'; expected an Array.");
            }

            foreach (var item in directive.Value.EnumerateArray())
            {
                if (sliceField.MergeKey is not null)
                {
                    if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(sliceField.MergeKey, out var k) ||
                        k.ValueKind != JsonValueKind.String)
                    {
                        throw Error(wh, $"has invalid element in '{propertyPath}'; expected object with string '{sliceField.MergeKey}'.");
                    }

                    ValidatePatch(item, sliceField.Fields, null, $"{propertyPath}[]", wh, allowDeleteDirective: false);
                }
                else if (sliceField.ElementKind is { } elemKind && item.ValueKind != elemKind)
                {
                    throw Error(wh, $"has invalid element of kind {item.ValueKind} in '{propertyPath}'; expected {elemKind}.");
                }
            }

            return;
        }

        if (directive.Name.StartsWith("$deleteFromPrimitiveList/", StringComparison.Ordinal))
        {
            var targetField = directive.Name["$deleteFromPrimitiveList/".Length..];
            if (fields is null || !fields.TryGetValue(targetField, out var sliceField) || !sliceField.IsPrimitiveList)
            {
                throw Error(wh, $"has invalid directive '{propertyPath}': '{targetField}' is not a primitive list field.");
            }

            if (directive.Value.ValueKind != JsonValueKind.Array ||
                (sliceField.ElementKind is { } elemKind && directive.Value.EnumerateArray().Any(v => v.ValueKind != elemKind)))
            {
                throw Error(wh, $"has invalid directive '{propertyPath}'; expected an array of primitive elements.");
            }

            return;
        }

        throw Error(wh, $"has unknown strategic merge directive '{propertyPath}'.");
    }

    /// <summary>Checks the finished entry, so that values set by a patch obey the same rules as marker arguments.</summary>
    private static void ValidateEntry(Dictionary<string, object?> entry, WebhookMarkerInfo wh)
    {
        if (!entry.ContainsKey("sideEffects"))
        {
            throw Error(wh, string.IsNullOrWhiteSpace(wh.SideEffects)
                ? "must specify 'sideEffects' ('None' or 'NoneOnDryRun') for v1 WebhookConfiguration."
                : "has a patch that removes the required field 'sideEffects'.");
        }

        foreach (var required in (string[])["admissionReviewVersions", "clientConfig", "name"])
        {
            if (!entry.ContainsKey(required))
            {
                throw Error(wh, $"has a patch that removes the required field '{required}'.");
            }
        }

        if (!wh.Mutating && entry.ContainsKey("reinvocationPolicy"))
        {
            throw Error(wh, "sets reinvocationPolicy, which only exists on mutating webhooks.");
        }

        foreach (var (field, allowed) in Enums)
        {
            if (entry.TryGetValue(field, out var value) && !(value is string text && allowed.Contains(text)))
            {
                throw InvalidValue(wh, field, value, allowed);
            }
        }

        if (entry["name"] is not string webhookName || string.IsNullOrWhiteSpace(webhookName))
        {
            throw Error(wh, "must specify a non-empty 'name'.");
        }

        if (entry.TryGetValue("timeoutSeconds", out var timeout) &&
            (!TryGetIntegral(timeout, out var timeoutInt) || timeoutInt is < 1 or > 30))
        {
            throw Error(wh, $"has invalid timeoutSeconds '{timeout}'. Must be an integer between 1 and 30.");
        }

        if (entry["admissionReviewVersions"] is not IEnumerable<object?> reviewVersions ||
            reviewVersions.Select(v => v as string).ToList() is var versionList &&
            (versionList.Count == 0 || versionList.Any(string.IsNullOrWhiteSpace)))
        {
            throw Error(wh, "must specify at least one non-empty admissionReviewVersions entry.");
        }

        ValidateClientConfig(entry["clientConfig"], wh);

        if (entry.TryGetValue("rules", out var rawRules))
        {
            ValidateRules(rawRules, wh);
        }

        if (entry.TryGetValue("matchConditions", out var rawConditions))
        {
            ValidateMatchConditions(rawConditions, wh);
        }
    }

    private static void ValidateMatchConditions(object? rawConditions, WebhookMarkerInfo wh)
    {
        if (rawConditions is not List<object?> conditions)
        {
            throw Error(wh, "has invalid 'matchConditions'; expected a list.");
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawCondition in conditions)
        {
            if (rawCondition is not Dictionary<string, object?> condition ||
                !condition.TryGetValue("name", out var rawName) || rawName is not string name || string.IsNullOrWhiteSpace(name) ||
                !condition.TryGetValue("expression", out var rawExpr) || rawExpr is not string expr || string.IsNullOrWhiteSpace(expr))
            {
                throw Error(wh, "has an entry in 'matchConditions' missing non-empty 'name' and 'expression'.");
            }

            if (!names.Add(name))
            {
                throw Error(wh, $"has duplicate matchCondition name '{name}'.");
            }
        }
    }

    private static void ValidateClientConfig(object? rawClientConfig, WebhookMarkerInfo wh)
    {
        if (rawClientConfig is not Dictionary<string, object?> clientConfig)
        {
            throw Error(wh, "must specify an object 'clientConfig'.");
        }

        var hasUrl = clientConfig.TryGetValue("url", out var rawUrl) && rawUrl is not null;
        var hasService = clientConfig.TryGetValue("service", out var rawService) && rawService is not null;
        if (hasUrl == hasService)
        {
            throw Error(wh, hasUrl
                ? "cannot specify both 'clientConfig.service' and 'clientConfig.url'. Provide exactly one."
                : "must specify either 'clientConfig.service' or 'clientConfig.url'.");
        }

        if (hasUrl)
        {
            if (rawUrl is not string url || string.IsNullOrWhiteSpace(url))
            {
                throw Error(wh, "has an empty 'clientConfig.url'.");
            }

            return;
        }

        if (rawService is not Dictionary<string, object?> service)
        {
            throw Error(wh, "has invalid 'clientConfig.service'.");
        }

        if (!service.TryGetValue("name", out var svcName) || svcName is not string svcNameStr || string.IsNullOrWhiteSpace(svcNameStr) ||
            !service.TryGetValue("namespace", out var svcNs) || svcNs is not string svcNsStr || string.IsNullOrWhiteSpace(svcNsStr))
        {
            throw Error(wh, "must specify non-empty 'clientConfig.service.name' and 'clientConfig.service.namespace'.");
        }

        if (service.TryGetValue("path", out var rawPath) && rawPath is not null)
        {
            if (rawPath is not string pathStr)
            {
                throw Error(wh, $"has invalid path '{rawPath}'.");
            }

            try
            {
                KubeWebhookPaths.ValidateCustomPath(pathStr);
            }
            catch (ArgumentException ex)
            {
                throw Error(wh, $"has invalid path '{pathStr}': {ex.Message}");
            }
        }

        if (service.TryGetValue("port", out var rawPort) && rawPort is not null)
        {
            if (!TryGetIntegral(rawPort, out var portLong) ||
                portLong is < int.MinValue or > int.MaxValue ||
                KubeValidation.IsValidPortNum((int)portLong) is { Count: > 0 })
            {
                throw Error(wh, $"has invalid servicePort '{rawPort}': must be an integer between 1 and 65535.");
            }
        }
    }

    private static void ValidateRules(object? rawRules, WebhookMarkerInfo wh)
    {
        if (rawRules is not List<object?> rules)
        {
            throw Error(wh, "has invalid 'rules'; expected a list.");
        }

        foreach (var rawRule in rules)
        {
            if (rawRule is not Dictionary<string, object?> rule)
            {
                throw Error(wh, "has an invalid entry in 'rules'; expected an object.");
            }

            ValidateStringList(rule, "apiGroups", allowEmptyElement: true, wh);
            ValidateStringList(rule, "apiVersions", allowEmptyElement: false, wh);
            ValidateStringList(rule, "resources", allowEmptyElement: false, wh);
            var operations = ValidateStringList(rule, "operations", allowEmptyElement: false, wh);
            var normalizedOps = operations
                .Select(op => Normalize(wh, "operations", op, Operations))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            rule["operations"] = normalizedOps.Cast<object?>().ToList();

            if (rule.TryGetValue("scope", out var rawScope) && rawScope is not null)
            {
                if (rawScope is not string scopeStr || !ValidRuleScopes.Contains(scopeStr, StringComparer.Ordinal))
                {
                    throw InvalidValue(wh, "rules[].scope", rawScope, ValidRuleScopes);
                }
            }
        }
    }

    private static List<string> ValidateStringList(
        Dictionary<string, object?> rule,
        string field,
        bool allowEmptyElement,
        WebhookMarkerInfo wh)
    {
        if (!rule.TryGetValue(field, out var raw) || raw is not IEnumerable<object?> items)
        {
            throw Error(wh, $"has a rule missing non-empty '{field}'.");
        }

        var list = new List<string>();
        foreach (var item in items)
        {
            if (item is not string text || (!allowEmptyElement && string.IsNullOrWhiteSpace(text)))
            {
                throw Error(wh, $"has invalid element '{item}' in 'rules[].{field}'.");
            }

            list.Add(text);
        }

        if (list.Count == 0)
        {
            throw Error(wh, $"has empty 'rules[].{field}'.");
        }

        return list;
    }

    private static bool TryGetIntegral(object? value, out long result)
    {
        switch (value)
        {
            case int i:
                result = i;
                return true;
            case long l:
                result = l;
                return true;
            default:
                result = 0;
                return false;
        }
    }

    private static void MergeJsonObject(
        Dictionary<string, object?> target,
        JsonElement patchObj,
        Dictionary<string, PatchField>? fields,
        WebhookMarkerInfo wh)
    {
        if (patchObj.TryGetProperty("$patch", out var patchDirective))
        {
            var action = patchDirective.GetString();
            if (action == "delete")
            {
                target.Clear();
                return;
            }

            if (action == "replace")
            {
                target.Clear();
            }
        }

        if (patchObj.TryGetProperty("$retainKeys", out var retainKeys))
        {
            var keep = retainKeys.EnumerateArray().Select(e => e.GetString()!).ToHashSet(StringComparer.Ordinal);
            foreach (var existingKey in target.Keys.Where(k => !keep.Contains(k)).ToList())
            {
                target.Remove(existingKey);
            }
        }

        // 1. Apply normal field updates and merge-keyed list updates first
        foreach (var prop in patchObj.EnumerateObject())
        {
            if (prop.Name.StartsWith('$'))
            {
                continue;
            }

            if (prop.Value.ValueKind == JsonValueKind.Null)
            {
                target.Remove(prop.Name);
                continue;
            }

            var subField = fields?.GetValueOrDefault(prop.Name);
            if (prop.Value.ValueKind == JsonValueKind.Object &&
                target.TryGetValue(prop.Name, out var existing) &&
                existing is Dictionary<string, object?> existingDict)
            {
                if (prop.Value.TryGetProperty("$patch", out var childDirective) && childDirective.GetString() == "delete")
                {
                    target.Remove(prop.Name);
                }
                else
                {
                    MergeJsonObject(existingDict, prop.Value, subField?.Fields, wh);
                }
            }
            else if (prop.Value.ValueKind == JsonValueKind.Array && subField?.MergeKey is { } mergeKey)
            {
                var currentList = target.TryGetValue(prop.Name, out var existingListObj) && existingListObj is List<object?> list
                    ? list
                    : [];
                target[prop.Name] = MergeKeyedList(currentList, prop.Value, mergeKey, subField.Fields, wh);
            }
            else if (prop.Value.ValueKind == JsonValueKind.Array && subField?.Fields is not null)
            {
                var replacedObjects = new List<object?>();
                foreach (var item in prop.Value.EnumerateArray())
                {
                    var obj = new Dictionary<string, object?>(StringComparer.Ordinal);
                    MergeJsonObject(obj, item, subField.Fields, wh);
                    replacedObjects.Add(obj);
                }

                target[prop.Name] = replacedObjects;
            }
            else if (prop.Value.ValueKind == JsonValueKind.Object)
            {
                var fresh = new Dictionary<string, object?>(StringComparer.Ordinal);
                MergeJsonObject(fresh, prop.Value, subField?.Fields, wh);
                target[prop.Name] = fresh;
            }
            else
            {
                target[prop.Name] = MarkerValueParser.ConvertJson(prop.Value);
            }
        }

        // 2. Apply list directives ($deleteFromPrimitiveList/<field> and $setElementOrder/<field>)
        foreach (var prop in patchObj.EnumerateObject())
        {
            if (prop.Name.StartsWith("$deleteFromPrimitiveList/", StringComparison.Ordinal))
            {
                var fieldName = prop.Name["$deleteFromPrimitiveList/".Length..];
                if (target.TryGetValue(fieldName, out var existing) && existing is List<object?> list)
                {
                    var toDelete = prop.Value.EnumerateArray().Select(MarkerValueParser.ConvertJson).ToHashSet();
                    list.RemoveAll(item => toDelete.Contains(item));
                }
            }
            else if (prop.Name.StartsWith("$setElementOrder/", StringComparison.Ordinal))
            {
                var fieldName = prop.Name["$setElementOrder/".Length..];
                if (target.TryGetValue(fieldName, out var existing) && existing is List<object?> list)
                {
                    var mergeKey = fields?.GetValueOrDefault(fieldName)?.MergeKey;
                    target[fieldName] = ReorderList(list, prop.Value, mergeKey, prop.Name, wh);
                }
            }
        }
    }

    private static List<object?> MergeKeyedList(
        List<object?> existing,
        JsonElement patchArray,
        string mergeKey,
        Dictionary<string, PatchField>? itemFields,
        WebhookMarkerInfo wh)
    {
        var result = existing
            .OfType<Dictionary<string, object?>>()
            .Select(d => new Dictionary<string, object?>(d, StringComparer.Ordinal))
            .ToList();

        foreach (var item in patchArray.EnumerateArray())
        {
            if (!item.TryGetProperty(mergeKey, out var keyElem) || keyElem.ValueKind != JsonValueKind.String)
            {
                throw Error(wh, $"has an element missing string merge key '{mergeKey}'.");
            }

            var keyVal = keyElem.GetString()!;
            var idx = result.FindIndex(d => d.TryGetValue(mergeKey, out var k) && string.Equals(k as string, keyVal, StringComparison.Ordinal));
            if (item.TryGetProperty("$patch", out var directive) && directive.GetString() == "delete")
            {
                if (idx >= 0)
                {
                    result.RemoveAt(idx);
                }

                continue;
            }

            if (idx >= 0)
            {
                MergeJsonObject(result[idx], item, itemFields, wh);
            }
            else
            {
                var added = new Dictionary<string, object?>(StringComparer.Ordinal);
                MergeJsonObject(added, item, itemFields, wh);
                result.Add(added);
            }
        }

        return result.Cast<object?>().ToList();
    }

    private static List<object?> ReorderList(
        List<object?> current,
        JsonElement orderSpec,
        string? mergeKey,
        string directiveName,
        WebhookMarkerInfo wh)
    {
        var remaining = new List<object?>(current);
        var ordered = new List<object?>(current.Count);

        foreach (var specItem in orderSpec.EnumerateArray())
        {
            int idx;
            if (mergeKey is not null)
            {
                var keyVal = specItem.GetProperty(mergeKey).GetString()!;
                idx = remaining.FindIndex(x =>
                    x is Dictionary<string, object?> d &&
                    d.TryGetValue(mergeKey, out var k) &&
                    string.Equals(k as string, keyVal, StringComparison.Ordinal));
                if (idx < 0)
                {
                    throw Error(wh, $"has '{directiveName}' referencing non-existent {mergeKey} '{keyVal}'.");
                }
            }
            else
            {
                var targetVal = MarkerValueParser.ConvertJson(specItem);
                idx = remaining.FindIndex(x => Equals(x, targetVal));
                if (idx < 0)
                {
                    throw Error(wh, $"has '{directiveName}' referencing non-existent element '{targetVal}'.");
                }
            }

            ordered.Add(remaining[idx]);
            remaining.RemoveAt(idx);
        }

        ordered.AddRange(remaining);
        return ordered;
    }

    private sealed record PatchField(
        JsonValueKind Kind,
        Dictionary<string, PatchField>? Fields = null,
        JsonValueKind? ElementKind = null,
        JsonValueKind? MapValueKind = null,
        string? MergeKey = null,
        bool IsPrimitiveList = false);
}
