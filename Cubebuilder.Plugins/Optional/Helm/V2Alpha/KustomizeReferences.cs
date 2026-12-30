using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;

namespace Cubebuilder.Plugins.Optional.Helm.V2Alpha;

internal static partial class KustomizeManifestBundler
{
    private static void ReadTransformerConfig(string yaml, string path, BuildContext context)
    {
        var config = JsonNode.Parse(KubeYamlSerializer.YamlToJson(yaml))?.AsObject();
        if (config is null) return;
        if (config.Any(pair => pair.Key is not ("nameReference" or "varReference")))
            throw new InvalidOperationException($"Transformer configuration '{path}' requires external kustomize.");
        foreach (var reference in Entries(config, "nameReference"))
        {
            if (reference is not JsonObject rule || rule["kind"] is null)
                throw new InvalidOperationException($"Invalid name reference in '{path}'.");
            context.NameReferences.Add(rule);
        }
        foreach (var spec in Entries(config, "varReference"))
            context.VarReferences.Add(spec?.AsObject() ?? throw new InvalidOperationException($"Invalid var reference in '{path}'."));
    }

    private static bool MatchesGvk(UnstructuredObject obj, JsonObject spec)
    {
        var gvk = obj.GroupVersionKind;
        return (spec["kind"]?.ToString() is not { Length: > 0 } kind || kind == obj.Kind)
            && (spec["group"]?.ToString() is not { Length: > 0 } group || group == gvk.Group)
            && (spec["version"]?.ToString() is not { Length: > 0 } version || version == gvk.Version);
    }

    private static string[] SpecPath(string path) =>
        Regex.Split(path, @"(?<!\\)/").Select(p => p.Replace(@"\/", "/").Replace("[]", "")).ToArray();

    // References are resolved after the last layer so later patches can refer
    // to any intermediate affix and generated names include the final hash.
    private static void RewriteReferences(List<BundledResource> resources, BuildContext context)
    {
        var names = resources.SelectMany(r => r.PreviousNames.Append(r.Object.Name).Distinct().Select(n => (Resource: r, Name: n)))
            .ToLookup(x => (x.Resource.Object.Kind, x.Name), x => x.Resource);
        foreach (var res in resources)
        {
            var obj = res.Object;
            BundledResource? Resolve(string kind, string name, JsonObject? rule = null, string? ns = null)
            {
                var candidates = names[(kind, name)].Where(r =>
                    (rule is null ? kind is not ("Secret" or "ConfigMap" or "ServiceAccount" or "Service") ||
                        r.Object.GroupVersionKind.Group.Length == 0 : MatchesGvk(r.Object, rule)) &&
                    (IsClusterScoped(kind) || ns is null && IsClusterScoped(obj.Kind) ||
                     EffectiveNamespace(kind, ns ?? obj.Namespace) == EffectiveNamespace(kind, r.Object.Namespace) ||
                     ns is not null && EffectiveNamespace(kind, ns) == EffectiveNamespace(kind, r.OriginalNamespace))).ToList();
                if (candidates.Count > 1)
                {
                    var local = candidates.Where(r => r.Affixes.SequenceEqual(res.Affixes)).ToList();
                    if (local.Count > 0) candidates = local;
                }
                if (candidates.Count > 1)
                    throw new InvalidOperationException($"Ambiguous reference to {kind} '{name}' on {obj.Kind} '{obj.Name}'.");
                return candidates.SingleOrDefault();
            }

            void Rewrite(Field field, string kind, JsonObject? rule)
            {
                if (field.Value is JsonArray array)
                {
                    for (var i = 0; i < array.Count; i++)
                        Rewrite(new Field(array, i.ToString()), kind, rule);
                }
                else if (field.Value is JsonObject reference)
                {
                    if (reference["kind"] is { } refKind && refKind.ToString() != kind) return;
                    if (reference["name"] is { } name && Resolve(kind, name.ToString(), rule,
                        reference["namespace"]?.ToString()) is { } target)
                    {
                        reference["name"] = target.Object.Name;
                        if (target.Object.Namespace.Length > 0) reference["namespace"] = target.Object.Namespace;
                    }
                }
                else if (field.Value is JsonValue value && value.TryGetValue<string>(out var text) &&
                         Resolve(kind, text, rule) is { } target)
                    field.Set(JsonValue.Create(target.Object.Name));
            }

            void Apply(string kind, string path, JsonObject? rule = null)
            {
                // A nameReference can only rewrite an existing name. Even for
                // create: true, kyaml supplies no creation kind to this filter.
                foreach (var field in Fields(obj.Content, SpecPath(path), implicitLists: true).ToList())
                    Rewrite(field, kind, rule);
            }

            PodSpecReferences.Rewrite(obj, (kind, name) => Resolve(kind, name)?.Object.Name);
            switch (obj.Kind)
            {
                case "RoleBinding" or "ClusterRoleBinding":
                    Apply(obj.Content["roleRef"]?["kind"]?.ToString() ?? "Role", "roleRef/name");
                    Apply("ServiceAccount", "subjects");
                    break;
                case "Role" or "ClusterRole":
                    Apply("Secret", "rules/resourceNames");
                    Apply("ConfigMap", "rules/resourceNames");
                    Apply("PersistentVolume", "rules/resourceNames");
                    break;
                case "MutatingWebhookConfiguration" or "ValidatingWebhookConfiguration":
                    Apply("Service", "webhooks/clientConfig/service");
                    break;
                case "CustomResourceDefinition": Apply("Service", "spec/conversion/webhook/clientConfig/service/name"); break;
                case "APIService": Apply("Service", "spec/service/name"); break;
                case "Certificate":
                    Apply(obj.Content["spec"]?["issuerRef"]?["kind"]?.ToString() ?? "Issuer", "spec/issuerRef/name");
                    Apply("Secret", "spec/secretName");
                    break;
                case "Issuer" or "ClusterIssuer": Apply("Secret", "spec/ca/secretName"); break;
                case "ServiceAccount":
                    Apply("Secret", "imagePullSecrets/name");
                    Apply("Secret", "secrets/name");
                    break;
                case "StatefulSet":
                    Apply("Service", "spec/serviceName");
                    Apply("StorageClass", "spec/volumeClaimTemplates/spec/storageClassName");
                    break;
                case "Ingress":
                    Apply("Service", "spec/backend/serviceName");
                    Apply("Service", "spec/defaultBackend/service/name");
                    Apply("Service", "spec/rules/http/paths/backend/serviceName");
                    Apply("Service", "spec/rules/http/paths/backend/service/name");
                    Apply("Secret", "spec/tls/secretName");
                    Apply("IngressClass", "spec/ingressClassName");
                    Apply("ConfigMap", @"metadata/annotations/nginx.ingress.kubernetes.io\/fastcgi-params-configmap");
                    Apply("Secret", @"metadata/annotations/ingress.kubernetes.io\/auth-secret");
                    Apply("Secret", @"metadata/annotations/nginx.ingress.kubernetes.io\/auth-secret");
                    Apply("Secret", @"metadata/annotations/nginx.ingress.kubernetes.io\/auth-tls-secret");
                    break;
                case "HorizontalPodAutoscaler":
                    if (obj.Content["spec"]?["scaleTargetRef"]?["kind"] is { } kind)
                        Apply(kind.ToString(), "spec/scaleTargetRef/name");
                    break;
                case "ServiceMonitor" or "PodMonitor":
                    var endpoints = obj.Kind == "ServiceMonitor" ? "spec/endpoints/" : "spec/podMetricsEndpoints/";
                    foreach (var path in new[] { "tlsConfig/ca/secret/name", "tlsConfig/cert/secret/name",
                                 "tlsConfig/keySecret/name", "bearerTokenSecret/name", "basicAuth/password/name",
                                 "basicAuth/username/name", "authorization/credentials/name" })
                        Apply("Secret", endpoints + path);
                    Apply("ConfigMap", endpoints + "tlsConfig/ca/configMap/name");
                    Apply("ConfigMap", endpoints + "tlsConfig/cert/configMap/name");
                    break;
                case "Node": Apply("ConfigMap", "spec/configSource/configMap"); break;
                case "PersistentVolumeClaim":
                    Apply("PersistentVolume", "spec/volumeName");
                    Apply("StorageClass", "spec/storageClassName");
                    break;
                case "PersistentVolume":
                    Apply("StorageClass", "spec/storageClassName");
                    Apply("Secret", "spec/azureFile/secretName");
                    break;
                case "StorageClass":
                    foreach (var key in new[] { "secretName", "adminSecretName", "userSecretName", "secretRef" })
                        Apply("Secret", "parameters/" + key);
                    break;
                case "ValidatingAdmissionPolicyBinding": Apply("ValidatingAdmissionPolicy", "spec/policyName"); break;
                case "MutatingAdmissionPolicyBinding": Apply("MutatingAdmissionPolicy", "spec/policyName"); break;
            }

            foreach (var rule in context.NameReferences)
            foreach (var spec in Entries(rule, "fieldSpecs").OfType<JsonObject>())
                if (MatchesGvk(obj, spec))
                    Apply(rule["kind"]!.GetValue<string>(), spec["path"]!.GetValue<string>(), rule);
        }
    }

    private static void BindVariables(JsonObject kust, List<BundledResource> resources, BuildContext context)
    {
        foreach (var variable in Entries(kust, "vars"))
        {
            if (variable?["name"] is not JsonValue key || variable["objref"] is not JsonObject reference)
                throw new InvalidOperationException("Expected name and objref for variable.");
            var name = key.GetValue<string>();
            var sources = resources.Where(r => MatchesGvk(r.Object, reference) &&
                (reference["apiVersion"] is null || r.Object.ApiVersion == reference["apiVersion"]!.ToString()) &&
                r.MatchesName(reference["name"]?.ToString() ?? "") &&
                (reference["namespace"] is null || r.Object.Namespace == reference["namespace"]!.ToString() ||
                 r.OriginalNamespace == reference["namespace"]!.ToString())).ToList();
            if (sources.Count != 1)
                throw new InvalidOperationException($"Expected one source for variable '{name}', found {sources.Count}.");
            var path = variable["fieldref"]?["fieldpath"]?.GetValue<string>() ?? "metadata.name";
            if (!context.Variables.TryAdd(name, (sources[0], path)))
                throw new InvalidOperationException($"Duplicate variable '{name}'.");
        }
    }

    private static void ExpandVariables(List<BundledResource> resources, BuildContext context)
    {
        if (context.Variables.Count == 0) return;
        var values = new Dictionary<string, JsonValue>(StringComparer.Ordinal);
        foreach (var (name, (source, path)) in context.Variables)
        {
            if (!resources.Contains(source) ||
                Fields(source.Object.Content, ParseKustomizeFieldPath(path)).SingleOrDefault()?.Value is not JsonValue value)
                throw new InvalidOperationException($"Missing scalar field '{path}' for variable '{name}'.");
            values[name] = value;
        }

        var pattern = new Regex(@"\$\$|\$\(([^)]*)\)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        var visited = new HashSet<Field>();
        void Expand(Field field)
        {
            if (!visited.Add(field)) return;
            switch (field.Value)
            {
                case JsonObject map:
                    foreach (var key in map.Select(p => p.Key).ToArray()) Expand(new Field(map, key));
                    break;
                case JsonArray array:
                    for (var i = 0; i < array.Count; i++) Expand(new Field(array, i.ToString()));
                    break;
                case JsonValue scalar when scalar.TryGetValue<string>(out var text) && text.Contains('$'):
                    var match = pattern.Match(text);
                    if (match.Length == text.Length && values.TryGetValue(match.Groups[1].Value, out var whole))
                        field.Set(whole.DeepClone());
                    else
                        field.Set(JsonValue.Create(pattern.Replace(text, m => m.Value == "$$" ? "$" :
                            values.TryGetValue(m.Groups[1].Value, out var value) ? value.ToString() : m.Value)));
                    break;
            }
        }

        foreach (var res in resources)
        {
            var obj = res.Object;
            void Apply(JsonObject? root, string path)
            {
                foreach (var field in Fields(root, SpecPath(path), implicitLists: true).ToList()) Expand(field);
            }

            Apply(obj.Content, "metadata/annotations");
            Apply(obj.Content, "metadata/labels");
            foreach (var container in PodSpecReferences.Containers(obj))
            {
                Apply(container, "command");
                Apply(container, "args");
                Apply(container, "env/value");
                Apply(container, "volumeMounts/mountPath");
            }
            Apply(PodSpecReferences.GetPodSpec(obj), "volumes/nfs/server");
            switch (obj.Kind)
            {
                case "Deployment": Apply(obj.Content, "spec/template/metadata/annotations"); break;
                case "Ingress":
                    Apply(obj.Content, "spec/rules/host");
                    Apply(obj.Content, "spec/tls/hosts");
                    Apply(obj.Content, "spec/tls/secretName");
                    break;
                case "Service":
                    Apply(obj.Content, "spec/ports/port");
                    Apply(obj.Content, "spec/ports/targetPort");
                    break;
                case "PersistentVolume": Apply(obj.Content, "spec/nfs/server"); break;
                case "StatefulSet": Apply(obj.Content, "spec/volumeClaimTemplates/spec/nfs/server"); break;
            }
            foreach (var spec in context.VarReferences)
                if (MatchesGvk(obj, spec)) Apply(obj.Content, spec["path"]!.GetValue<string>());
        }
    }
}
