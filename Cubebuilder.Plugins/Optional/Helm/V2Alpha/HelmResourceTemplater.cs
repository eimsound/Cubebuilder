using System.Text;
using System.Text.Json.Nodes;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;

namespace Cubebuilder.Plugins.Optional.Helm.V2Alpha;

/// <summary>
/// Converts parsed Kubernetes <see cref="UnstructuredObject"/> manifests into Helm template YAML files
/// with proper Helm feature conditionals, resource-name templating, and value substitutions.
/// </summary>
internal sealed class HelmResourceTemplater
{
    private static string ResourceNamePipeline(string chartName, string suffix) =>
        $"include \"{chartName}.resourceName\" (dict \"suffix\" \"{suffix}\" \"context\" $)";

    public static string ChartNameExpression(string chartName) =>
        $"{{{{ include \"{chartName}.name\" . }}}}";

    private readonly Dictionary<(string Group, string Kind, string Namespace, string Name), string?> _namePipelines = new();
    private readonly ManifestAnalysisResult _analysis;
    private readonly string _prefix;

    public HelmResourceTemplater(ManifestAnalysisResult analysis, IEnumerable<UnstructuredObject> resources, string yaml)
    {
        _analysis = analysis;
        // Check decoded values as well as the original input (YAML may contain escaped characters).
        var documents = resources.ToList();
        var decoded = string.Join('\n', documents.Select(doc => doc.Content.ToJsonString()));
        do
        {
            _prefix = $"t{Guid.NewGuid():N}_";
        } while (yaml.Contains(_prefix, StringComparison.Ordinal) || decoded.Contains(_prefix, StringComparison.Ordinal));

        var affix = analysis.DetectedPrefix + "-";
        foreach (var doc in documents)
        {
            string? pipeline = null;
            if (ReferenceEquals(doc, analysis.Resources.ServiceAccount))
                pipeline = $"include \"{analysis.ChartName}.serviceAccountName\" .";
            else if (doc.Kind is not ("CustomResourceDefinition" or "Namespace") &&
                     doc.Name.StartsWith(affix, StringComparison.Ordinal) && doc.Name.Length > affix.Length)
                pipeline = ResourceNamePipeline(analysis.ChartName, doc.Name[affix.Length..]);
            _namePipelines[(doc.GroupVersionKind.Group, doc.Kind, doc.Namespace, doc.Name)] = pipeline;
        }

        // cert-manager creates the Secret unless an explicit Secret already defines its name.
        foreach (var cert in analysis.Resources.Certificates)
        {
            if (cert.GetNestedString("spec", "secretName") is not { Length: > 0 } name) continue;
            var suffix = name.StartsWith(affix, StringComparison.Ordinal) ? name[affix.Length..] : name;
            _namePipelines.TryAdd(("", "Secret", cert.Namespace, name), ResourceNamePipeline(analysis.ChartName, suffix));
        }
    }

    private string Resolve(string kind, string name, string ns, string group = "") =>
        _namePipelines.GetValueOrDefault((group, kind, KustomizeManifestBundler.IsClusterScoped(kind) ? "" : ns, name)) is { } pipeline ? "{{ " + pipeline + " }}" : name;

    public string RenderResourceTemplate(string category, UnstructuredObject resource)
    {
        var analysis = _analysis;
        var copy = resource.DeepCopy();
        bool IsOperatorNamespace(string? value) => !string.IsNullOrEmpty(value) &&
            (value == analysis.ManagerNamespace || value == $"{analysis.ChartName}-system");

        var blocks = new Dictionary<string, (string Condition, string Body)>();
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal);
        var chartName = analysis.ChartName;
        var detectedPrefix = analysis.DetectedPrefix;
        string RegisterToken(string helmExpression)
        {
            var token = $"{_prefix}expression{tokens.Count}_";
            tokens.Add(token, helmExpression);
            return token;
        }

        bool TemplateReference(JsonObject? obj, string field, string kind, string group = "", string? ns = null)
        {
            if (obj?[field] is not JsonValue value || !value.TryGetValue<string>(out var name)) return false;
            var expression = Resolve(kind, name, ns ?? resource.Namespace, group);
            if (expression == name) return false;
            obj[field] = RegisterToken(expression);
            return true;
        }

        var releaseNamespace = RegisterToken("{{ .Release.Namespace }}");
        var metricsPort = RegisterToken("{{ .Values.metrics.port }}");
        var webhookPort = RegisterToken("{{ .Values.webhook.port }}");
        if (!KustomizeManifestBundler.IsClusterScoped(copy.Kind) && IsOperatorNamespace(copy.Namespace))
            copy.Namespace = releaseNamespace;

        TemplateReference(copy.GetNestedObject("metadata"), "name", copy.Kind, copy.GroupVersionKind.Group);

        // Template app.kubernetes.io/name labels consistently across metadata & selectors
        TemplateAppNameLabels(copy, chartName, detectedPrefix, RegisterToken);

        // Template cert-manager.io/inject-ca-from annotation namespace AND cert name
        if (copy.GetNestedObject("metadata", "annotations") is { } existingAnnotations
            && existingAnnotations["cert-manager.io/inject-ca-from"] is JsonValue caVal
            && caVal.TryGetValue<string>(out var caRef)
            && !string.IsNullOrEmpty(caRef))
        {
            var slashIdx = caRef.IndexOf('/', StringComparison.Ordinal);
            if (slashIdx > 0 && slashIdx + 1 < caRef.Length)
            {
                var nsPart = caRef[..slashIdx];
                var certPart = caRef[(slashIdx + 1)..];
                var templatedNs = IsOperatorNamespace(nsPart) ? "{{ .Release.Namespace }}" : nsPart;
                var templatedCert = Resolve("Certificate", certPart, nsPart, "cert-manager.io");
                if (templatedNs != nsPart || templatedCert != certPart)
                {
                    existingAnnotations["cert-manager.io/inject-ca-from"] = RegisterToken($"{templatedNs}/{templatedCert}");
                }
            }
        }

        // Template roleRef.name and subjects[*].name / subjects[*].namespace in RoleBinding / ClusterRoleBinding
        if (copy.Kind is "RoleBinding" or "ClusterRoleBinding")
        {
            if (copy.GetNestedObject("roleRef") is { } roleRef)
                TemplateReference(roleRef, "name", roleRef["kind"]?.ToString() ?? "Role",
                    roleRef["apiGroup"]?.ToString() ?? "rbac.authorization.k8s.io");

            if (copy.GetNestedArray("subjects") is { } subjects)
            {
                foreach (var item in subjects)
                {
                    if (item is not JsonObject subj)
                    {
                        continue;
                    }

                    var subjectNamespace = subj["namespace"]?.ToString();
                    if (subj["namespace"] is not null && !IsOperatorNamespace(subj["namespace"]?.ToString()))
                    {
                        continue;
                    }

                    if (subj["namespace"] is not null)
                    {
                        subj["namespace"] = releaseNamespace;
                    }

                    if (subj["kind"]?.ToString() == "ServiceAccount")
                        TemplateReference(subj, "name", "ServiceAccount", ns: subjectNamespace);
                }
            }
        }

        // Only change the trust root for services in the operator namespace. A URL or
        // a service in another namespace can have its own, unrelated CA.
        void TemplateWebhookClient(JsonObject client)
        {
            if (client["service"] is not JsonObject service) return;
            var ns = service["namespace"]?.ToString();
            TemplateReference(service, "name", "Service", ns: ns);
            if (!IsOperatorNamespace(ns)) return;
            service["namespace"] = releaseNamespace;

            var body = "caBundle: {{ .Values.webhook.caBundle | quote }}";
            if (client["caBundle"] is { } original)
                body += "\n{{- else }}\n" + Yaml(new JsonObject { ["caBundle"] = original.DeepClone() });
            var token = $"{_prefix}ca{blocks.Count}_";
            blocks[token] = ("not .Values.certManager.enabled", body);
            client["caBundle"] = token;
        }

        if (category == "webhook" && copy.GetNestedArray("webhooks") is { } webhooks)
        {
            foreach (var item in webhooks.OfType<JsonObject>())
                if (item["clientConfig"] is JsonObject client)
                    TemplateWebhookClient(client);
        }

        if (category == "crd" && copy.GetNestedObject("spec", "conversion") is { } conversion
            && conversion["strategy"]?.ToString() == "Webhook")
        {
            if (conversion["webhook"]?["clientConfig"] is JsonObject client)
                TemplateWebhookClient(client);
            blocks[_prefix + "conversion_"] = (WebhookCondition,
                "conversion:\n" + Indent(ExpandBlocks(Yaml(conversion)), 2));
            copy.SetNestedValue(_prefix + "conversion_", "spec", "conversion");
        }

        if (category is "webhook" or "crd" && copy.GetNestedObject("metadata", "annotations") is { } injectionAnnotations)
        {
            foreach (var key in new[] { "cert-manager.io/inject-ca-from", "cert-manager.io/inject-ca-from-secret", "cert-manager.io/inject-apiserver-ca" })
            {
                if (injectionAnnotations[key] is not { } value) continue;
                var token = $"{_prefix}annotation{blocks.Count}_";
                blocks[token] = (ManagedWebhookCondition, Yaml(new JsonObject { [key] = value.DeepClone() }));
                injectionAnnotations[key] = token;
            }
        }

        // Template Certificate.spec.issuerRef.name, spec.secretName, and spec.dnsNames
        if (copy.Kind == "Certificate")
        {
            if (copy.GetNestedObject("spec", "issuerRef") is { } issuerRef)
                TemplateReference(issuerRef, "name", issuerRef["kind"]?.ToString() ?? "Issuer",
                    issuerRef["group"]?.ToString() ?? "cert-manager.io");

            TemplateReference(copy.GetNestedObject("spec"), "secretName", "Secret");

            if (copy.GetNestedArray("spec", "dnsNames") is { } dnsNames)
            {
                var isMetricsCert = resource.Name.Contains("metrics", StringComparison.OrdinalIgnoreCase);
                for (var i = 0; i < dnsNames.Count; i++)
                {
                    if (dnsNames[i] is JsonValue dnsVal
                        && dnsVal.TryGetValue<string>(out var dnsName)
                        && !string.IsNullOrEmpty(dnsName))
                    {
                        var templatedDns = TemplateClusterServiceDnsName(dnsName, isMetricsCert);
                        if (templatedDns != dnsName)
                        {
                            dnsNames[i] = RegisterToken(templatedDns);
                        }
                    }
                }
            }
        }

        // Template ServiceMonitor endpoints, serverName, secret names, and namespaceSelector
        if (copy.Kind == "ServiceMonitor")
        {
            if (copy.GetNestedArray("spec", "namespaceSelector", "matchNames") is { } matchNames)
            {
                for (var i = 0; i < matchNames.Count; i++)
                {
                    if (matchNames[i] is JsonValue nsVal
                        && nsVal.TryGetValue<string>(out var nsName)
                        && IsOperatorNamespace(nsName))
                    {
                        matchNames[i] = releaseNamespace;
                    }
                }
            }

            if (copy.GetNestedArray("spec", "endpoints") is { } endpoints)
            {
                foreach (var item in endpoints)
                {
                    if (item is not JsonObject ep || ep["tlsConfig"] is not JsonObject tls)
                    {
                        continue;
                    }

                    if (tls["serverName"] is JsonValue snVal
                        && snVal.TryGetValue<string>(out var serverName)
                        && !string.IsNullOrEmpty(serverName))
                    {
                        var templatedServer = TemplateClusterServiceDnsName(serverName, metrics: true);
                        if (templatedServer != serverName)
                        {
                            tls["serverName"] = RegisterToken(templatedServer);
                        }
                    }

                    TemplateReference(tls["ca"]?["secret"] as JsonObject, "name", "Secret");
                    TemplateReference(tls["cert"]?["secret"] as JsonObject, "name", "Secret");
                    TemplateReference(tls["keySecret"] as JsonObject, "name", "Secret");
                }
            }
        }

        // Template NetworkPolicy ingress ports
        if (copy.Kind == "NetworkPolicy" && copy.GetNestedArray("spec", "ingress") is { } ingressRules)
        {
            foreach (var ruleNode in ingressRules)
            {
                if (ruleNode is not JsonObject rule || rule["ports"] is not JsonArray rulePorts)
                {
                    continue;
                }

                foreach (var pNode in rulePorts)
                {
                    if (pNode is not JsonObject pObj || pObj["port"] is not JsonValue pVal)
                    {
                        continue;
                    }

                    int portNum = 0;
                    if (pVal.TryGetValue<int>(out var iPort)) portNum = iPort;
                    else if (pVal.TryGetValue<long>(out var lPort)) portNum = (int)lPort;

                    if (portNum == analysis.Features.MetricsPort)
                    {
                        pObj["port"] = metricsPort;
                    }
                    else if (portNum == analysis.Features.WebhookPort)
                    {
                        pObj["port"] = webhookPort;
                    }
                }
            }
        }

        // Wire metrics.port into metrics Service
        if (category == "metrics" && copy.Kind == "Service" && copy.GetNestedArray("spec", "ports") is { Count: > 0 } metricsPorts
            && metricsPorts[0] is JsonObject firstMetricsPort)
        {
            if (firstMetricsPort["port"] is not null)
            {
                firstMetricsPort["port"] = metricsPort;
            }

            firstMetricsPort["targetPort"] = metricsPort;
        }

        // Wire webhook.port into webhook Service targetPort
        if (category == "webhook" && copy.Kind == "Service" && copy.GetNestedArray("spec", "ports") is { Count: > 0 } webhookPorts
            && webhookPorts[0] is JsonObject firstWebhookPort)
        {
            firstWebhookPort["targetPort"] = webhookPort;
        }

        // For CRDs, add conditional helm.sh/resource-policy: keep annotation marker
        if (category == "crd")
        {
            var annotations = copy.GetNestedObject("metadata", "annotations");
            if (annotations is null)
            {
                copy.SetNestedValue(new JsonObject(), "metadata", "annotations");
                annotations = copy.GetNestedObject("metadata", "annotations")!;
            }

            annotations[_prefix + "crd_keep_"] = "true";
        }

        PodSpecReferences.Rewrite(copy, (kind, name) =>
        {
            var expression = Resolve(kind, name, resource.Namespace);
            return expression == name ? null : RegisterToken(expression);
        });

        string? externalCertPath = null;
        // For the manager Deployment, substitute templated Helm values placeholders
        if (category == "manager" && copy.Kind == "Deployment")
        {
            ApplyManagerDeploymentPlaceholders(copy);
            var pod = copy.GetNestedObject("spec", "template", "spec");
            var manager = ManifestAnalyzer.FindManagerContainer(copy);
            if (manager is not null && pod is not null)
            {
                if (analysis.Features.HasMetrics || analysis.Features.HasWebhook)
                {
                    var ports = manager["ports"] as JsonArray;
                    if (ports is null)
                    {
                        ports = [];
                        manager["ports"] = ports;
                    }

                    void EnsurePort(string name, int port)
                    {
                        if (ports.OfType<JsonObject>().Any(p =>
                            p["containerPort"]?.ToString() == port.ToString() ||
                            p["name"]?.ToString().Contains(name, StringComparison.OrdinalIgnoreCase) == true)) return;
                        ports.Add((JsonNode)new JsonObject { ["name"] = name, ["containerPort"] = port, ["protocol"] = "TCP" });
                    }

                    if (analysis.Features.HasMetrics) EnsurePort("metrics", analysis.Features.MetricsPort);
                    if (analysis.Features.HasWebhook) EnsurePort("webhook", analysis.Features.WebhookPort);
                }
                TemplateList(manager, "ports");
                var certArg = ManifestAnalyzer.NormalizeArgs(analysis.Manager.Args)
                    .LastOrDefault(a => a.StartsWith("--webhook-cert-path=", StringComparison.Ordinal));
                var configuredPath = certArg?["--webhook-cert-path=".Length..];
                var certPath = string.IsNullOrEmpty(configuredPath)
                    ? "/tmp/k8s-webhook-server/serving-certs" : configuredPath;
                var mounts = (manager["volumeMounts"] as JsonArray)?.OfType<JsonObject>();
                var certMount = mounts?.FirstOrDefault(m => m["mountPath"]?.ToString() == certPath);
                if (certMount is null && string.IsNullOrEmpty(configuredPath))
                {
                    certMount = mounts?.FirstOrDefault(m => m["name"]?.ToString() is "webhook-certs" or "serving-certs");
                    certPath = certMount?["mountPath"]?.ToString() ?? certPath;
                }
                var volumeName = certMount?["name"]?.ToString() ?? "webhook-certs";
                TemplateList(manager, "volumeMounts", volumeName);
                TemplateList(pod, "volumes", volumeName);

                // A custom bundle may omit the cert-manager patch entirely. Always supply
                // a required Secret volume, read-only mount and matching path in external mode.
                if (analysis.Features.HasWebhook || certMount is not null || certArg is not null ||
                    analysis.Resources.WebhookServices.Count > 0 || analysis.Resources.WebhookConfigurations.Count > 0)
                {
                    if (string.IsNullOrEmpty(configuredPath))
                        externalCertPath = certPath;
                    AddExternalItem(manager, "volumeMounts", new JsonObject
                    {
                        ["name"] = volumeName, ["mountPath"] = certPath, ["readOnly"] = true
                    });
                    AddExternalItem(pod, "volumes", new JsonObject
                    {
                        ["name"] = volumeName,
                        ["secret"] = new JsonObject { ["secretName"] = RegisterToken("{{ .Values.webhook.secretName | quote }}") }
                    });
                }
            }
        }

        void AddExternalItem(JsonObject parent, string field, JsonObject item)
        {
            if (parent[field] is not JsonArray items)
                parent[field] = items = [];
            var token = $"{_prefix}item{blocks.Count}_";
            blocks[token] = (ExternalWebhookCondition, "- " + Indent(Yaml(item), 2).TrimStart());
            items.Add((JsonNode)token);
        }

        void TemplateList(JsonObject parent, string field, string? certVolume = null)
        {
            if (parent[field] is not JsonArray items) return;
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i] is not JsonObject item) continue;
                var name = item["name"]?.ToString() ?? string.Empty;
                var port = item["containerPort"]?.ToString();
                var webhook = field == "ports"
                    ? name.Contains("webhook", StringComparison.OrdinalIgnoreCase) || port == analysis.Features.WebhookPort.ToString()
                    : name == certVolume;
                var metrics = name.Contains("metrics", StringComparison.OrdinalIgnoreCase)
                    || port == analysis.Features.MetricsPort.ToString();
                if (!metrics && !webhook) continue;
                var condition = webhook ? WebhookCondition : ".Values.metrics.enabled";
                if (field == "ports")
                {
                    item["containerPort"] = webhook ? webhookPort : metricsPort;
                }
                else
                {
                    condition = webhook ? ManagedWebhookCondition : "and .Values.metrics.enabled .Values.certManager.enabled";
                }
                var token = $"{_prefix}item{blocks.Count}_";
                blocks[token] = (condition, "- " + Indent(Yaml(item), 2).TrimStart());
                items[i] = token;
            }
        }

        string ExpandBlocks(string source)
        {
            if (blocks.Count == 0) return source;
            var lines = source.ReplaceLineEndings("\n").Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var token = lines[i].Split(' ')[^1].Trim('"', '\'');
                if (!blocks.TryGetValue(token, out var block)) continue;
                lines[i] = "{{- if " + block.Condition + " }}\n" +
                    Indent(block.Body, GetIndent(lines[i]).Length) + "\n{{- end }}";
            }
            return string.Join('\n', lines);
        }

        var yaml = ExpandBlocks(EscapeLiteral(copy.ToYaml()));

        // Replace registered expression tokens cleanly (stripping any YAML quotes added around the placeholder)
        foreach (var (token, expression) in tokens)
        {
            yaml = yaml
                .Replace($"\"{token}\"", expression, StringComparison.Ordinal)
                .Replace($"'{token}'", expression, StringComparison.Ordinal)
                .Replace(token, expression, StringComparison.Ordinal);
        }

        if (category == "crd")
        {
            yaml = ReplaceCrdKeepPlaceholder(yaml);
        }

        if (category == "manager" && copy.Kind == "Deployment")
        {
            yaml = ReplaceManagerDeploymentPlaceholders(yaml, analysis, externalCertPath);
        }

        var condition = GetConditionForResource(category, resource);
        if (string.IsNullOrEmpty(condition))
        {
            return yaml;
        }

        var sb = new StringBuilder(yaml.Length + 64);
        sb.Append("{{- if ").Append(condition).AppendLine(" }}");
        sb.Append(yaml.TrimEnd());
        sb.AppendLine();
        sb.AppendLine("{{- end }}");
        return sb.ToString();
    }

    private static void TemplateAppNameLabels(
        UnstructuredObject copy,
        string chartName,
        string detectedPrefix,
        Func<string, string> registerToken)
    {
        void TemplateMap(JsonObject? map)
        {
            if (map is null) return;
            if (map["app.kubernetes.io/name"] is JsonValue val
                && val.TryGetValue<string>(out var existing)
                && (string.Equals(existing, chartName, StringComparison.Ordinal)
                    || string.Equals(existing, detectedPrefix, StringComparison.Ordinal)))
            {
                map["app.kubernetes.io/name"] = registerToken(ChartNameExpression(chartName));
            }
        }

        TemplateMap(copy.GetNestedObject("metadata", "labels"));
        TemplateMap(copy.GetNestedObject("spec", "selector"));
        TemplateMap(copy.GetNestedObject("spec", "selector", "matchLabels"));
        TemplateMap(copy.GetNestedObject("spec", "podSelector", "matchLabels"));
        TemplateMap(copy.GetNestedObject("spec", "template", "metadata", "labels"));
        if (copy.GetNestedArray("spec", "template", "spec", "topologySpreadConstraints") is { } constraints)
        {
            foreach (var constraint in constraints.OfType<JsonObject>())
            {
                if (constraint["labelSelector"] is JsonObject selector)
                    TemplateMap(selector["matchLabels"] as JsonObject);
            }
        }
    }

    private string TemplateClusterServiceDnsName(string dnsName, bool metrics)
    {
        var labels = dnsName.Split('.');
        if (labels.Length < 3 || labels[2] != "svc") return dnsName;
        if (labels[0] == "SERVICE_NAME" && labels[1] == "SERVICE_NAMESPACE")
        {
            var services = metrics ? _analysis.Resources.MetricsServices : _analysis.Resources.WebhookServices;
            if (services.Count != 1) return dnsName;
            labels[0] = services[0].Name;
        }
        else if (labels[1] != _analysis.ManagerNamespace) return dnsName;

        labels[0] = Resolve("Service", labels[0], _analysis.ManagerNamespace);
        labels[1] = "{{ .Release.Namespace }}";
        return string.Join('.', labels);
    }

    public static string GetTemplateFileName(string category, UnstructuredObject resource, HashSet<string> usedNames)
    {
        var baseName = SanitizeFileName(string.IsNullOrEmpty(resource.Name) ? resource.Kind : resource.Name);
        var kindPrefix = SanitizeFileName(resource.Kind);
        var candidate = $"{baseName}.yaml";

        if (!usedNames.Add($"{category}/{candidate}"))
        {
            candidate = $"{kindPrefix}-{baseName}.yaml";
            var counter = 2;
            while (!usedNames.Add($"{category}/{candidate}"))
            {
                candidate = $"{kindPrefix}-{baseName}-{counter}.yaml";
                counter++;
            }
        }

        return candidate;
    }

    private string? GetConditionForResource(string category, UnstructuredObject resource) =>
        category switch
        {
            "crd" => ".Values.crd.enabled",
            "manager" => ".Values.manager.enabled",
            "rbac" when resource.Kind == "ServiceAccount" => ".Values.serviceAccount.enabled",
            "rbac" => ".Values.rbac.enabled",
            "metrics" => ".Values.metrics.enabled",
            "webhook" => WebhookCondition,
            "cert-manager" when resource.Kind == "Certificate" =>
                resource.Name.Contains("metrics", StringComparison.OrdinalIgnoreCase)
                    ? "and .Values.certManager.enabled .Values.metrics.enabled"
                    : ManagedWebhookCondition,
            "cert-manager" => ".Values.certManager.enabled",
            "prometheus" => "and .Values.prometheus.enabled .Values.metrics.enabled",
            "network-policy" when resource.Name == "allow-webhook-traffic" ||
                                  resource.Name == _analysis.DetectedPrefix + "-allow-webhook-traffic" =>
                $"and .Values.networkPolicy.enabled ({WebhookCondition})",
            "network-policy" => ".Values.networkPolicy.enabled",
            _ => null
        };

    private string WebhookCondition => $"include \"{_analysis.ChartName}.webhookEnabled\" .";
    private string ExternalWebhookCondition => $"and (not .Values.certManager.enabled) ({WebhookCondition})";
    private const string ManagedWebhookCondition = "and .Values.webhook.enabled .Values.certManager.enabled";

    private static string Indent(string text, int count)
    {
        var spaces = new string(' ', count);
        return spaces + text.TrimEnd().ReplaceLineEndings("\n" + spaces);
    }

    private static string Yaml(JsonNode item) =>
        EscapeLiteral(KubeYamlSerializer.JsonToYaml(item.ToJsonString(), quoteNecessaryStrings: true));

    private static string EscapeLiteral(string yaml) =>
        System.Text.RegularExpressions.Regex.Replace(yaml, @"\{{2,}|\}{2,}", match => "{{ \"" + match.Value + "\" }}");

    internal static IEnumerable<string> AdditionalArgs(IReadOnlyList<string> args) =>
        ManifestAnalyzer.NormalizeArgs(args).Where(arg => !arg.StartsWith("--webhook-port=", StringComparison.Ordinal)
            && !arg.StartsWith("--metrics-bind-address=", StringComparison.Ordinal)
            && !arg.StartsWith("--metrics-cert-", StringComparison.Ordinal)
            && !arg.StartsWith("--webhook-cert-", StringComparison.Ordinal));

    private void ApplyManagerDeploymentPlaceholders(UnstructuredObject deployment)
    {
        deployment.SetNestedValue(_prefix + "manager_replicas_", "spec", "replicas");

        var podSpec = deployment.GetNestedObject("spec", "template", "spec");
        if (podSpec is not null)
        {
            podSpec["securityContext"] = _prefix + "pod_security_context_";
        }

        var container = ManifestAnalyzer.FindManagerContainer(deployment);
        if (container is not null)
        {
            container["image"] = _prefix + "manager_imageValue_";
            container["imagePullPolicy"] = _prefix + "manager_image_pull_policy_";
            container["args"] = _prefix + "manager_args_";
            container["env"] = _prefix + "manager_env_";
            container["resources"] = _prefix + "manager_resources_";
            container["securityContext"] = _prefix + "manager_security_context_";
        }
    }

    private string ReplaceCrdKeepPlaceholder(string yaml)
    {
        var lines = yaml.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var sb = new StringBuilder(yaml.Length + 64);

        foreach (var line in lines)
        {
            if (line.Contains(_prefix + "crd_keep_", StringComparison.Ordinal))
            {
                var indent = GetIndent(line);
                sb.AppendLine("{{- if .Values.crd.keep }}");
                sb.Append(indent).AppendLine("\"helm.sh/resource-policy\": keep");
                sb.AppendLine("{{- end }}");
            }
            else
            {
                sb.AppendLine(line);
            }
        }

        return sb.ToString();
    }

    private void AppendEnvReferences(StringBuilder sb, string kind, string field)
    {
        var names = _namePipelines.Where(pair => pair.Key.Group == "" && pair.Key.Kind == kind &&
            pair.Key.Namespace == _analysis.Resources.ManagerDeployment?.Namespace && pair.Value is not null).ToList();
        if (names.Count == 0) return;

        sb.Append("{{- $").Append(field).Append(" := dict");
        foreach (var (key, pipeline) in names)
            sb.Append(" \"").Append(key.Name).Append("\" (").Append(pipeline).Append(')');
        sb.AppendLine(" }}");
        sb.AppendLine("{{- range $env }}{{- with .valueFrom }}");
        sb.Append("{{- with .").Append(field).AppendLine(" }}");
        sb.Append("{{- if hasKey $").Append(field).AppendLine(" .name }}");
        sb.Append("{{- $_ := set . \"name\" (get $").Append(field).AppendLine(" .name) }}");
        sb.AppendLine("{{- end }}{{- end }}{{- end }}{{- end }}");
    }

    private string ReplaceManagerDeploymentPlaceholders(string yaml, ManifestAnalysisResult analysis, string? externalCertPath)
    {
        var lines = yaml.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var sb = new StringBuilder(yaml.Length + 512);

        foreach (var raw in lines)
        {
            var line = raw;
            var prefix = GetIndent(raw);
            if (raw.AsSpan(prefix.Length).StartsWith("- ", StringComparison.Ordinal) &&
                raw.Contains(_prefix + "manager_", StringComparison.Ordinal) &&
                !raw.Contains(_prefix + "manager_args_", StringComparison.Ordinal))
            {
                // Keep the sequence item even when the first property is conditional.
                sb.Append(prefix).AppendLine("-");
                line = prefix + "  " + raw[(prefix.Length + 2)..];
            }
            if (line.Contains(_prefix + "manager_replicas_", StringComparison.Ordinal))
            {
                var indent = GetIndent(line);
                sb.Append(indent).AppendLine("replicas: {{ .Values.manager.replicas }}");
            }
            else if (line.Contains(_prefix + "manager_imageValue_", StringComparison.Ordinal))
            {
                var indent = GetIndent(line);
                sb.AppendLine("{{- if .Values.manager.image.digest }}");
                sb.Append(indent).AppendLine("image: \"{{ .Values.manager.image.repository }}@{{ .Values.manager.image.digest }}\"");
                sb.AppendLine("{{- else }}");
                sb.Append(indent).AppendLine("image: \"{{ .Values.manager.image.repository }}:{{ .Values.manager.image.tag | default .Chart.AppVersion }}\"");
                sb.AppendLine("{{- end }}");
            }
            else if (line.Contains(_prefix + "manager_image_pull_policy_", StringComparison.Ordinal))
            {
                var indent = GetIndent(line);
                sb.Append(indent).AppendLine("imagePullPolicy: {{ .Values.manager.image.pullPolicy }}");
            }
            else if (line.Contains(_prefix + "manager_args_", StringComparison.Ordinal))
            {
                var indent = GetIndent(line);
                var firstProperty = line.TrimStart().StartsWith("- ", StringComparison.Ordinal);
                sb.Append(indent).AppendLine(firstProperty ? "- args:" : "args:");
                if (firstProperty) indent += "  ";
                sb.AppendLine("{{- with .Values.manager.args }}");
                sb.Append("{{- toYaml . | nindent ").Append(indent.Length + 2).AppendLine(" }}");
                sb.AppendLine("{{- end }}");
                var argPrefix = indent + "  - ";
                sb.Append(argPrefix).AppendLine("--metrics-bind-address={{ if .Values.metrics.enabled }}:{{ .Values.metrics.port }}{{ else }}0{{ end }}");
                sb.Append(argPrefix).AppendLine("--webhook-port={{ if " + WebhookCondition + " }}{{ .Values.webhook.port }}{{ else }}-1{{ end }}");
                if (externalCertPath is not null)
                {
                    sb.Append("{{- if ").Append(ExternalWebhookCondition).AppendLine(" }}");
                    sb.Append(argPrefix).AppendLine(EscapeLiteral(JsonValue.Create("--webhook-cert-path=" + externalCertPath)!.ToJsonString()));
                    sb.AppendLine("{{- end }}");
                }
                foreach (var arg in ManifestAnalyzer.NormalizeArgs(analysis.Manager.Args))
                {
                    var metrics = arg.StartsWith("--metrics-cert-", StringComparison.Ordinal);
                    if (!metrics && !arg.StartsWith("--webhook-cert-", StringComparison.Ordinal)) continue;
                    var condition = metrics ? "and .Values.metrics.enabled .Values.certManager.enabled" : WebhookCondition;
                    if (arg == "--webhook-cert-path=") condition = ManagedWebhookCondition;
                    sb.Append("{{- if ").Append(condition).AppendLine(" }}");
                    sb.Append(argPrefix).AppendLine(EscapeLiteral(JsonValue.Create(arg)!.ToJsonString()));
                    sb.AppendLine("{{- end }}");
                }
            }
            else if (line.Contains(_prefix + "manager_env_", StringComparison.Ordinal))
            {
                var indent = GetIndent(line);
                sb.AppendLine("{{- with .Values.manager.env }}");
                // Manager env is rendered from user-editable values, outside the static PodSpec.
                sb.AppendLine("{{- $env := deepCopy . }}");
                AppendEnvReferences(sb, "ConfigMap", "configMapKeyRef");
                AppendEnvReferences(sb, "Secret", "secretKeyRef");
                sb.Append(indent).AppendLine("env:");
                sb.Append(indent).Append("  {{- toYaml $env | nindent ").Append(indent.Length + 2).AppendLine(" }}");
                sb.AppendLine("{{- end }}");
            }
            else if (line.Contains(_prefix + "manager_resources_", StringComparison.Ordinal))
            {
                var indent = GetIndent(line);
                sb.AppendLine("{{- with .Values.manager.resources }}");
                sb.Append(indent).AppendLine("resources:");
                sb.Append(indent).Append("  {{- toYaml . | nindent ").Append(indent.Length + 2).AppendLine(" }}");
                sb.AppendLine("{{- end }}");
            }
            else if (line.Contains(_prefix + "manager_security_context_", StringComparison.Ordinal))
            {
                var indent = GetIndent(line);
                sb.AppendLine("{{- with .Values.manager.securityContext }}");
                sb.Append(indent).AppendLine("securityContext:");
                sb.Append(indent).Append("  {{- toYaml . | nindent ").Append(indent.Length + 2).AppendLine(" }}");
                sb.AppendLine("{{- end }}");
            }
            else if (line.Contains(_prefix + "pod_security_context_", StringComparison.Ordinal))
            {
                var indent = GetIndent(line);
                sb.AppendLine("{{- with .Values.manager.podSecurityContext }}");
                sb.Append(indent).AppendLine("securityContext:");
                sb.Append(indent).Append("  {{- toYaml . | nindent ").Append(indent.Length + 2).AppendLine(" }}");
                sb.AppendLine("{{- end }}");
            }
            else
            {
                sb.AppendLine(line);
            }
        }

        return sb.ToString();
    }

    private static string GetIndent(string line)
    {
        var i = 0;
        while (i < line.Length && (line[i] == ' ' || line[i] == '\t'))
        {
            i++;
        }

        return i == 0 ? string.Empty : line[..i];
    }

    private static string SanitizeFileName(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.')
            {
                sb.Append(ch);
            }
            else
            {
                sb.Append('-');
            }
        }

        var result = sb.ToString().Trim('-', '.');
        return string.IsNullOrEmpty(result) ? "resource" : result;
    }
}
