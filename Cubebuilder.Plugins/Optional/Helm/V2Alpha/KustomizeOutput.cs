using System.Text;
using System.Text.Json.Nodes;
using Cubebuilder.Plugins.Common.Kustomize.V2;

namespace Cubebuilder.Plugins.Optional.Helm.V2Alpha;

internal static partial class KustomizeManifestBundler
{
    private static string ConfiguredBy(string file, string kind) =>
        $"configuredIn: {file}\nconfiguredBy:\n  apiVersion: builtin\n  kind: {kind}\n";

    private static void RecordTransformations(JsonObject kust, string file, List<BundledResource> resources)
    {
        var entries = new StringBuilder();
        void Record(string kind, int count = 1)
        {
            for (var i = 0; i < count; i++)
                entries.Append("- ").Append(ConfiguredBy(file, kind + "Transformer").TrimEnd().Replace("\n", "\n  ")).Append('\n');
        }

        if (Entries(kust, "patchesStrategicMerge").Count > 0) Record("PatchStrategicMerge");
        Record("Patch", Entries(kust, "patches").Count);
        if (kust["namespace"]?.ToString().Length > 0) Record("Namespace");
        if (kust["namePrefix"]?.ToString().Length > 0) Record("Prefix");
        if (kust["nameSuffix"]?.ToString().Length > 0) Record("Suffix");
        var labels = Entries(kust, "labels").Count;
        if (labels > 0 || kust["commonLabels"] is JsonObject { Count: > 0 }) Record("Label", labels + 1);
        if (kust["commonAnnotations"] is JsonObject { Count: > 0 }) Record("Annotations");
        Record("PatchJson6902", Entries(kust, "patchesJson6902").Count);
        Record("ReplicaCount", Entries(kust, "replicas").Count);
        Record("ImageTag", Entries(kust, "images").Count);
        if (Entries(kust, "replacements").Count > 0) Record("Replacement");
        foreach (var resource in resources) resource.Transformations.Append(entries);
    }

    private static void FinishBuild(List<BundledResource> resources, BuildContext context)
    {
        foreach (var option in context.Metadata)
        {
            foreach (var resource in resources)
            {
                var obj = resource.Object.Content;
                switch (option)
                {
                    case "managedByLabel":
                        EnsureNestedObject(obj, "metadata", "labels").TryAdd("app.kubernetes.io/managed-by", "kustomize-" + KustomizeV2Plugin.KustomizeVersion);
                        break;
                    case "originAnnotations":
                        EnsureNestedObject(obj, "metadata", "annotations")["config.kubernetes.io/origin"] = resource.Origin;
                        break;
                    case "transformerAnnotations":
                        if (resource.Transformations.Length > 0)
                            EnsureNestedObject(obj, "metadata", "annotations")["alpha.config.kubernetes.io/transformations"] =
                                resource.Transformations.ToString();
                        break;
                    default: throw new InvalidOperationException($"Unknown buildMetadata option '{option}'.");
                }
            }
        }

        var options = context.SortOptions;
        if (options is null) return; // The in-process API defaults to insertion order.
        var custom = options["legacySortOptions"] as JsonObject;
        if (options["order"]?.ToString() == "fifo" && custom is null) return;
        if (options["order"]?.ToString() != "legacy")
            throw new InvalidOperationException("Expected sortOptions.order legacy or fifo without legacySortOptions.");

        string[] first = custom is null ?
            ["Namespace", "ResourceQuota", "StorageClass", "CustomResourceDefinition", "ServiceAccount",
             "PodSecurityPolicy", "Role", "ClusterRole", "RoleBinding", "ClusterRoleBinding", "ConfigMap",
             "Secret", "Endpoints", "Service", "LimitRange", "PriorityClass", "PersistentVolume",
             "PersistentVolumeClaim", "Deployment", "StatefulSet", "CronJob", "PodDisruptionBudget"] :
            Entries(custom, "orderFirst").Select(x => x!.GetValue<string>()).ToArray();
        string[] last = custom is null ? ["MutatingWebhookConfiguration", "ValidatingWebhookConfiguration"] :
            Entries(custom, "orderLast").Select(x => x!.GetValue<string>()).ToArray();
        var ranks = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < first.Length; i++) ranks[first[i]] = i - first.Length;
        for (var i = 0; i < last.Length; i++) ranks[last[i]] = i + 1;

        var sorted = resources.OrderBy(r => ranks.GetValueOrDefault(r.Object.Kind))
            .ThenBy(r => r.Object.GroupVersionKind.Group.Length == 0 && r.Object.Kind != "Namespace")
            .ThenBy(r => r.Object.GroupVersionKind.Group, StringComparer.Ordinal)
            .ThenBy(r => r.Object.GroupVersionKind.Version, StringComparer.Ordinal)
            .ThenBy(r => r.Object.Kind, StringComparer.Ordinal)
            .ThenBy(r => r.Object.Namespace.Length == 0)
            .ThenBy(r => r.Object.Namespace, StringComparer.Ordinal)
            .ThenBy(r => r.Object.Name, StringComparer.Ordinal).ToArray();
        resources.Clear();
        resources.AddRange(sorted);
    }
}
