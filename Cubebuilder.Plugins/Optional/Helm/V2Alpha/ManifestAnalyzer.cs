using System.Text.Json.Nodes;
using KubeMachinery.Schema;

namespace Cubebuilder.Plugins.Optional.Helm.V2Alpha;

public sealed class ParsedManifestResources
{
    public UnstructuredObject? Namespace { get; set; }
    public UnstructuredObject? ManagerDeployment { get; set; }
    public List<UnstructuredObject> ExtraDeployments { get; } = [];
    public List<UnstructuredObject> CustomResourceDefinitions { get; } = [];
    public UnstructuredObject? ServiceAccount { get; set; }
    public List<UnstructuredObject> ExtraServiceAccounts { get; } = [];
    public List<UnstructuredObject> Roles { get; } = [];
    public List<UnstructuredObject> ClusterRoles { get; } = [];
    public List<UnstructuredObject> RoleBindings { get; } = [];
    public List<UnstructuredObject> ClusterRoleBindings { get; } = [];
    public List<UnstructuredObject> WebhookConfigurations { get; } = [];
    public List<UnstructuredObject> WebhookServices { get; } = [];
    public List<UnstructuredObject> MetricsServices { get; } = [];
    public List<UnstructuredObject> ExtraServices { get; } = [];
    public List<UnstructuredObject> Certificates { get; } = [];
    public List<UnstructuredObject> Issuers { get; } = [];
    public List<UnstructuredObject> ServiceMonitors { get; } = [];
    public List<UnstructuredObject> NetworkPolicies { get; } = [];
    public List<UnstructuredObject> Other { get; } = [];

    public Dictionary<string, List<UnstructuredObject>> CategorizeByFunction()
    {
        var groups = new Dictionary<string, List<UnstructuredObject>>(StringComparer.Ordinal);

        if (CustomResourceDefinitions.Count > 0)
        {
            groups["crd"] = [.. CustomResourceDefinitions];
        }

        var rbac = new List<UnstructuredObject>();
        if (ServiceAccount is not null) rbac.Add(ServiceAccount);
        rbac.AddRange(ExtraServiceAccounts);
        rbac.AddRange(Roles);
        rbac.AddRange(ClusterRoles);
        rbac.AddRange(RoleBindings);
        rbac.AddRange(ClusterRoleBindings);
        if (rbac.Count > 0)
        {
            groups["rbac"] = rbac;
        }

        if (ManagerDeployment is not null)
        {
            groups["manager"] = [ManagerDeployment];
        }

        if (MetricsServices.Count > 0)
        {
            groups["metrics"] = [.. MetricsServices];
        }

        var webhook = new List<UnstructuredObject>();
        webhook.AddRange(WebhookConfigurations);
        webhook.AddRange(WebhookServices);
        if (webhook.Count > 0)
        {
            groups["webhook"] = webhook;
        }

        var certManager = new List<UnstructuredObject>();
        certManager.AddRange(Issuers);
        certManager.AddRange(Certificates);
        if (certManager.Count > 0)
        {
            groups["cert-manager"] = certManager;
        }

        if (ServiceMonitors.Count > 0)
        {
            groups["prometheus"] = [.. ServiceMonitors];
        }

        if (NetworkPolicies.Count > 0)
        {
            groups["network-policy"] = [.. NetworkPolicies];
        }

        var extras = new List<UnstructuredObject>();
        extras.AddRange(ExtraDeployments);
        extras.AddRange(ExtraServices);
        foreach (var resource in Other)
        {
            if (ManagerDeployment is not null && resource.Kind == "PodDisruptionBudget" &&
                resource.GroupVersionKind.Group == "policy" && resource.Namespace == ManagerDeployment.Namespace &&
                (resource.Name == ManagerDeployment.Name + "-pdb" || HasSameSelectorLabels(resource, ManagerDeployment)))
            {
                groups["manager"].Add(resource);
            }
            else
            {
                extras.Add(resource);
            }
        }
        if (extras.Count > 0)
        {
            groups["extras"] = extras;
        }

        return groups;
    }

    private static bool HasSameSelectorLabels(UnstructuredObject budget, UnstructuredObject deployment) =>
        budget.GetNestedObject("spec", "selector", "matchLabels") is { Count: > 0 } labels &&
        JsonNode.DeepEquals(labels, deployment.GetNestedObject("spec", "selector", "matchLabels"));
}

public sealed class ExtractedFeatures
{
    public bool HasCrd { get; set; }
    public bool HasWebhook { get; set; }
    public bool HasCertManager { get; set; }
    public bool HasMetrics { get; set; }
    public bool HasPrometheus { get; set; }
    public bool HasNetworkPolicy { get; set; }
    public bool HasClusterScopedRbac { get; set; }
    public int MetricsPort { get; set; } = 8443;
    public int WebhookPort { get; set; } = 9443;
    public bool MetricsSecure { get; set; } = true;
    public string HealthProbeBindAddress { get; set; } = ":8081";
}

public sealed class ExtractedEnvVar
{
    public string Name { get; set; } = string.Empty;
    public string? Value { get; set; }
    public JsonObject? ValueFrom { get; set; }
}

public sealed class ExtractedManagerConfig
{
    public int Replicas { get; set; } = 1;
    public string ImageRepository { get; set; } = "controller";
    public string ImageTag { get; set; } = "latest";
    public string ImageDigest { get; set; } = string.Empty;
    public string ImagePullPolicy { get; set; } = "IfNotPresent";
    public List<string> Args { get; } = [];
    public List<ExtractedEnvVar> Env { get; } = [];
    public JsonObject? Resources { get; set; }
    public JsonObject? SecurityContext { get; set; }
    public JsonObject? PodSecurityContext { get; set; }
    public long? TerminationGracePeriodSeconds { get; set; }
}

public sealed class ManifestAnalysisResult
{
    public string ChartName { get; set; } = string.Empty;
    public string DetectedPrefix { get; set; } = string.Empty;
    public string ManagerNamespace { get; set; } = string.Empty;
    public string AppVersion { get; set; } = "0.1.0";
    public ParsedManifestResources Resources { get; } = new();
    public ExtractedFeatures Features { get; } = new();
    public ExtractedManagerConfig Manager { get; } = new();
}

/// <summary>
/// Parses multi-document Kubernetes YAML manifests via <see cref="UnstructuredObject.FromYamlDocuments"/>,
/// categorizes resources, detects enabled features, and extracts manager configuration for Helm chart scaffolding.
/// </summary>
public static class ManifestAnalyzer
{
    public static ManifestAnalysisResult Analyze(string multiDocYaml, string projectName)
    {
        ArgumentNullException.ThrowIfNull(multiDocYaml);

        var documents = UnstructuredObject.FromYamlDocuments(multiDocYaml);
        var result = new ManifestAnalysisResult
        {
            ChartName = string.IsNullOrWhiteSpace(projectName) ? "chart" : projectName,
            ManagerNamespace = string.IsNullOrWhiteSpace(projectName) ? "system" : $"{projectName}-system"
        };

        var deployments = new List<UnstructuredObject>();
        var serviceAccounts = new List<UnstructuredObject>();
        var services = new List<UnstructuredObject>();

        foreach (var obj in documents)
        {
            switch (obj.Kind)
            {
                case "Namespace":
                    result.Resources.Namespace ??= obj;
                    break;
                case "Deployment":
                    deployments.Add(obj);
                    break;
                case "CustomResourceDefinition":
                    result.Resources.CustomResourceDefinitions.Add(obj);
                    break;
                case "ServiceAccount":
                    serviceAccounts.Add(obj);
                    break;
                case "Role":
                    result.Resources.Roles.Add(obj);
                    break;
                case "ClusterRole":
                    result.Resources.ClusterRoles.Add(obj);
                    break;
                case "RoleBinding":
                    result.Resources.RoleBindings.Add(obj);
                    break;
                case "ClusterRoleBinding":
                    result.Resources.ClusterRoleBindings.Add(obj);
                    break;
                case "MutatingWebhookConfiguration":
                case "ValidatingWebhookConfiguration":
                    result.Resources.WebhookConfigurations.Add(obj);
                    break;
                case "Service":
                    services.Add(obj);
                    break;
                case "Certificate":
                    result.Resources.Certificates.Add(obj);
                    break;
                case "Issuer":
                case "ClusterIssuer":
                    result.Resources.Issuers.Add(obj);
                    break;
                case "ServiceMonitor":
                    result.Resources.ServiceMonitors.Add(obj);
                    break;
                case "NetworkPolicy":
                    result.Resources.NetworkPolicies.Add(obj);
                    break;
                default:
                    result.Resources.Other.Add(obj);
                    break;
            }
        }

        AssignManagerDeployment(deployments, result);
        AssignServiceAccounts(serviceAccounts, result);
        ClassifyServices(services, result);
        ExtractMetadata(result, projectName);
        ExtractManagerConfig(result);
        DetectFeatures(result);

        return result;
    }

    private static void AssignManagerDeployment(List<UnstructuredObject> deployments, ManifestAnalysisResult result)
    {
        if (deployments.Count == 0)
        {
            return;
        }

        var manager = deployments.FirstOrDefault(d =>
                          d.Name.EndsWith("controller-manager", StringComparison.Ordinal)
                          || d.Labels.TryGetValue("control-plane", out var cp) && cp == "controller-manager")
                      ?? deployments[0];

        result.Resources.ManagerDeployment = manager;
        foreach (var d in deployments)
        {
            if (!ReferenceEquals(d, manager))
            {
                result.Resources.ExtraDeployments.Add(d);
            }
        }
    }

    private static void AssignServiceAccounts(List<UnstructuredObject> serviceAccounts, ManifestAnalysisResult result)
    {
        if (serviceAccounts.Count == 0)
        {
            return;
        }

        var podSaName = result.Resources.ManagerDeployment?.GetNestedString("spec", "template", "spec", "serviceAccountName");
        UnstructuredObject? managerSa = null;

        if (!string.IsNullOrEmpty(podSaName))
        {
            managerSa = serviceAccounts.FirstOrDefault(sa => string.Equals(sa.Name, podSaName, StringComparison.Ordinal));
        }

        managerSa ??= serviceAccounts.FirstOrDefault(sa => sa.Name.EndsWith("controller-manager", StringComparison.Ordinal))
                      ?? (serviceAccounts.Count == 1 ? serviceAccounts[0] : null);

        result.Resources.ServiceAccount = managerSa;
        foreach (var sa in serviceAccounts)
        {
            if (!ReferenceEquals(sa, managerSa))
            {
                result.Resources.ExtraServiceAccounts.Add(sa);
            }
        }
    }

    private static void ClassifyServices(List<UnstructuredObject> services, ManifestAnalysisResult result)
    {
        foreach (var svc in services)
        {
            if (svc.Name.EndsWith("webhook-service", StringComparison.Ordinal))
            {
                result.Resources.WebhookServices.Add(svc);
            }
            else if (svc.Name.EndsWith("metrics-service", StringComparison.Ordinal))
            {
                result.Resources.MetricsServices.Add(svc);
            }
            else
            {
                result.Resources.ExtraServices.Add(svc);
            }
        }
    }

    private static void ExtractMetadata(ManifestAnalysisResult result, string projectName)
    {
        var manager = result.Resources.ManagerDeployment;
        if (manager is not null)
        {
            if (!string.IsNullOrEmpty(manager.Namespace))
            {
                result.ManagerNamespace = manager.Namespace;
            }

            const string suffix = "-controller-manager";
            if (manager.Name.EndsWith(suffix, StringComparison.Ordinal))
            {
                result.DetectedPrefix = manager.Name[..^suffix.Length];
            }
        }
        else if (result.Resources.Namespace is not null && !string.IsNullOrEmpty(result.Resources.Namespace.Name))
        {
            result.ManagerNamespace = result.Resources.Namespace.Name;
        }

        if (string.IsNullOrEmpty(result.DetectedPrefix))
        {
            result.DetectedPrefix = projectName;
        }
    }

    private static void ExtractManagerConfig(ManifestAnalysisResult result)
    {
        var deployment = result.Resources.ManagerDeployment;
        if (deployment is null)
        {
            return;
        }

        if (deployment.GetNestedInt64("spec", "replicas") is { } replicas)
        {
            result.Manager.Replicas = (int)replicas;
        }

        if (deployment.GetNestedInt64("spec", "template", "spec", "terminationGracePeriodSeconds") is { } grace)
        {
            result.Manager.TerminationGracePeriodSeconds = grace;
        }

        if (deployment.GetNestedObject("spec", "template", "spec", "securityContext") is { } podSc)
        {
            result.Manager.PodSecurityContext = JsonNode.Parse(podSc.ToJsonString()) as JsonObject;
        }

        var container = FindManagerContainer(deployment);
        if (container is null)
        {
            return;
        }

        if (container["image"] is JsonValue imgVal && imgVal.TryGetValue<string>(out var fullImage) && !string.IsNullOrEmpty(fullImage))
        {
            var (repo, tag, digest) = SplitImage(fullImage);
            result.Manager.ImageRepository = repo;
            result.Manager.ImageTag = tag;
            result.Manager.ImageDigest = digest;
            if (!string.IsNullOrEmpty(tag) && !string.Equals(tag, "latest", StringComparison.Ordinal))
            {
                result.AppVersion = tag;
            }
        }

        if (container["imagePullPolicy"] is JsonValue ppVal && ppVal.TryGetValue<string>(out var pullPolicy) && !string.IsNullOrEmpty(pullPolicy))
        {
            result.Manager.ImagePullPolicy = pullPolicy;
        }

        if (container["args"] is JsonArray argsArr)
        {
            foreach (var item in argsArr)
            {
                if (item is JsonValue v && v.TryGetValue<string>(out var arg))
                {
                    result.Manager.Args.Add(arg);
                }
            }
        }

        if (container["env"] is JsonArray envArr)
        {
            foreach (var item in envArr)
            {
                if (item is not JsonObject envObj)
                {
                    continue;
                }

                var name = envObj["name"]?.GetValue<string>();
                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                var extracted = new ExtractedEnvVar { Name = name };
                if (envObj["value"] is JsonValue valNode && valNode.TryGetValue<string>(out var strVal))
                {
                    extracted.Value = strVal;
                }
                else if (envObj["valueFrom"] is JsonObject vfObj)
                {
                    extracted.ValueFrom = JsonNode.Parse(vfObj.ToJsonString()) as JsonObject;
                }

                result.Manager.Env.Add(extracted);
            }
        }

        if (container["resources"] is JsonObject resObj)
        {
            result.Manager.Resources = JsonNode.Parse(resObj.ToJsonString()) as JsonObject;
        }

        if (container["securityContext"] is JsonObject scObj)
        {
            result.Manager.SecurityContext = JsonNode.Parse(scObj.ToJsonString()) as JsonObject;
        }
    }

    private static void DetectFeatures(ManifestAnalysisResult result)
    {
        var r = result.Resources;
        var f = result.Features;

        f.HasCrd = r.CustomResourceDefinitions.Count > 0;
        f.HasWebhook = r.WebhookConfigurations.Count > 0
                       || r.WebhookServices.Count > 0
                       || r.CustomResourceDefinitions.Any(crd =>
                           string.Equals(crd.GetNestedString("spec", "conversion", "strategy"), "Webhook", StringComparison.Ordinal));
        f.HasCertManager = r.Certificates.Count > 0 || r.Issuers.Count > 0;
        f.HasMetrics = r.MetricsServices.Count > 0
                       || result.Manager.Args.Any(a => a.StartsWith("--metrics-bind-address", StringComparison.Ordinal) && !a.EndsWith("=0", StringComparison.Ordinal));
        f.HasPrometheus = r.ServiceMonitors.Count > 0;
        f.HasNetworkPolicy = r.NetworkPolicies.Count > 0;

        f.HasClusterScopedRbac = r.ClusterRoles.Any(cr =>
            !cr.Name.EndsWith("-metrics-auth-role", StringComparison.Ordinal)
            && !cr.Name.EndsWith("-metrics-reader", StringComparison.Ordinal));

        if (r.MetricsServices.Count > 0)
        {
            var port = ExtractFirstPort(r.MetricsServices[0], "port");
            if (port > 0)
            {
                f.MetricsPort = port;
            }
        }

        if (r.WebhookServices.Count > 0)
        {
            var targetPort = ExtractFirstPort(r.WebhookServices[0], "targetPort");
            if (targetPort > 0)
            {
                f.WebhookPort = targetPort;
            }
        }

        foreach (var arg in NormalizeArgs(result.Manager.Args))
        {
            if (arg.StartsWith("--health-probe-bind-address=", StringComparison.Ordinal))
            {
                f.HealthProbeBindAddress = arg["--health-probe-bind-address=".Length..];
            }
            else if (arg.StartsWith("--metrics-secure=", StringComparison.Ordinal)
                     && bool.TryParse(arg["--metrics-secure=".Length..], out var secure))
            {
                f.MetricsSecure = secure;
            }
            else if (arg.StartsWith("--webhook-port=", StringComparison.Ordinal)
                     && int.TryParse(arg["--webhook-port=".Length..], out var wp))
            {
                if (wp == -1) f.HasWebhook = false;
                if (wp is > 0 and <= 65535)
                {
                    f.WebhookPort = wp;
                    f.HasWebhook = true;
                }
            }
            else if (arg.StartsWith("--metrics-bind-address=", StringComparison.Ordinal))
            {
                var address = arg["--metrics-bind-address=".Length..];
                f.HasMetrics = address != "0";
                if (int.TryParse(address[(address.LastIndexOf(':') + 1)..], out var port) && port is > 0 and <= 65535)
                {
                    f.MetricsPort = port;
                }
            }
        }
    }

    internal static IEnumerable<string> NormalizeArgs(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if ((arg is "--webhook-port" or "--metrics-bind-address" ||
                 arg.StartsWith("--metrics-cert-", StringComparison.Ordinal) ||
                 arg.StartsWith("--webhook-cert-", StringComparison.Ordinal)) &&
                !arg.Contains('=') && i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                arg += "=" + args[++i];
            }
            yield return arg;
        }
    }

    internal static JsonObject? FindManagerContainer(UnstructuredObject deployment)
    {
        var containers = deployment.GetNestedArray("spec", "template", "spec", "containers");
        if (containers is null || containers.Count == 0)
        {
            return null;
        }

        var defaultContainerName = deployment.GetNestedString("spec", "template", "metadata", "annotations", "kubectl.kubernetes.io/default-container");
        if (!string.IsNullOrEmpty(defaultContainerName))
        {
            foreach (var item in containers)
            {
                if (item is JsonObject obj && string.Equals(obj["name"]?.GetValue<string>(), defaultContainerName, StringComparison.Ordinal))
                {
                    return obj;
                }
            }
        }

        foreach (var item in containers)
        {
            if (item is JsonObject obj && string.Equals(obj["name"]?.GetValue<string>(), "manager", StringComparison.Ordinal))
            {
                return obj;
            }
        }

        return containers[0] as JsonObject;
    }

    internal static (string Repository, string Tag, string Digest) SplitImage(string image)
    {
        var digest = string.Empty;
        var withoutDigest = image;
        var digestIdx = image.IndexOf('@', StringComparison.Ordinal);
        if (digestIdx >= 0)
        {
            withoutDigest = image[..digestIdx];
            digest = image[(digestIdx + 1)..];
        }

        var lastColon = withoutDigest.LastIndexOf(':');
        var lastSlash = withoutDigest.LastIndexOf('/');
        if (lastColon > lastSlash && lastColon > 0)
        {
            return (withoutDigest[..lastColon], withoutDigest[(lastColon + 1)..], digest);
        }

        return (withoutDigest, string.IsNullOrEmpty(digest) ? "latest" : string.Empty, digest);
    }

    private static int ExtractFirstPort(UnstructuredObject svc, string fieldName)
    {
        var ports = svc.GetNestedArray("spec", "ports");
        if (ports is null || ports.Count == 0 || ports[0] is not JsonObject firstPort)
        {
            return 0;
        }

        if (firstPort[fieldName] is JsonValue val)
        {
            if (val.TryGetValue<int>(out var i)) return i;
            if (val.TryGetValue<long>(out var l)) return (int)l;
        }

        return 0;
    }
}
