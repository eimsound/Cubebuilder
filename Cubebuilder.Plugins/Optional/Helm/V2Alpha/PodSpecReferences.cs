using System.Text.Json.Nodes;
using KubeMachinery.Schema;

namespace Cubebuilder.Plugins.Optional.Helm.V2Alpha;

internal static class PodSpecReferences
{
    public static JsonObject? GetPodTemplate(UnstructuredObject resource) => resource.Kind switch
    {
        "CronJob" => resource.GetNestedObject("spec", "jobTemplate", "spec", "template"),
        "Deployment" or "StatefulSet" or "DaemonSet" or "ReplicaSet" or "ReplicationController" or "Job" =>
            resource.GetNestedObject("spec", "template"),
        "PodTemplate" => resource.GetNestedObject("template"),
        _ => null
    };

    public static JsonObject? GetPodSpec(UnstructuredObject resource) => resource.Kind == "Pod"
        ? resource.GetNestedObject("spec")
        : GetPodTemplate(resource)?["spec"] as JsonObject;

    public static IEnumerable<JsonObject> Containers(UnstructuredObject resource)
    {
        var pod = GetPodSpec(resource);
        foreach (var field in new[] { "containers", "initContainers", "ephemeralContainers" })
            if (pod?[field] is JsonArray items)
                foreach (var container in items.OfType<JsonObject>())
                    yield return container;
    }

    public static void Rewrite(UnstructuredObject resource, Func<string, string, string?> resolve)
    {
        var pod = GetPodSpec(resource);
        if (pod is null) return;

        void RewriteName(JsonNode? reference, string kind, string field = "name")
        {
            if (reference is JsonObject obj && obj[field] is JsonValue value &&
                value.TryGetValue<string>(out var name) && resolve(kind, name) is { } replacement)
                obj[field] = replacement;
        }

        static IEnumerable<JsonObject> Items(JsonNode? array) =>
            array is JsonArray items ? items.OfType<JsonObject>() : [];

        RewriteName(pod, "ServiceAccount", "serviceAccountName");
        RewriteName(pod, "ServiceAccount", "serviceAccount");
        RewriteName(pod, "PriorityClass", "priorityClassName");
        foreach (var secret in Items(pod["imagePullSecrets"]))
            RewriteName(secret, "Secret");

        foreach (var volume in Items(pod["volumes"]))
        {
            RewriteName(volume["configMap"], "ConfigMap");
            RewriteName(volume["persistentVolumeClaim"], "PersistentVolumeClaim", "claimName");
            RewriteName(volume["secret"], "Secret", "secretName");
            foreach (var source in Items(volume["projected"]?["sources"]))
            {
                RewriteName(source["configMap"], "ConfigMap");
                RewriteName(source["secret"], "Secret");
            }
        }

        foreach (var container in Containers(resource))
        {
            foreach (var source in Items(container["envFrom"]))
            {
                RewriteName(source["configMapRef"], "ConfigMap");
                RewriteName(source["secretRef"], "Secret");
            }
            foreach (var env in Items(container["env"]))
            {
                RewriteName(env["valueFrom"]?["configMapKeyRef"], "ConfigMap");
                RewriteName(env["valueFrom"]?["secretKeyRef"], "Secret");
            }
        }
    }
}
