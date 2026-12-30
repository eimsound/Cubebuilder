using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cubebuilder.Plugins.External;
using KubeMachinery.Meta;
using KubeMachinery.FileSystem;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;

namespace Cubebuilder.Plugins.Optional.Helm.V2Alpha;

/// <summary>
/// Builds a consolidated multi-document Kubernetes YAML manifest from a Kustomize overlay directory
/// (such as <c>config/default</c>). On disk, prefer controller-gen and kustomize from the
/// workspace bin directory or PATH. Validate local inputs before either bundling strategy
/// so missing references cannot replace a previously complete chart.
/// </summary>
internal static partial class KustomizeManifestBundler
{
    public const string DefaultKustomizationDir = "config/default";

    private static readonly string[] KustomizationFileNames =
    [
        "kustomization.yaml",
        "kustomization.yml",
        "Kustomization"
    ];

    private static readonly string[] ReplicaKinds = ["Deployment", "StatefulSet", "ReplicaSet", "ReplicationController"];

    private static readonly HashSet<string> ClusterScopedKinds = new(StringComparer.Ordinal)
    {
        "Namespace",
        "CustomResourceDefinition",
        "ClusterRole",
        "ClusterRoleBinding",
        "MutatingWebhookConfiguration",
        "ValidatingWebhookConfiguration",
        "ClusterIssuer",
        "PersistentVolume",
        "StorageClass",
        "PriorityClass",
        "IngressClass",
        "RuntimeClass",
        "CSIDriver",
        "CSINode",
        "Node",
        "APIService",
        "TokenReview",
        "SubjectAccessReview",
        "SelfSubjectAccessReview",
        "SelfSubjectRulesReview", "SelfSubjectReview", "CertificateSigningRequest", "ComponentStatus",
        "ValidatingAdmissionPolicy", "ValidatingAdmissionPolicyBinding", "MutatingAdmissionPolicy",
        "MutatingAdmissionPolicyBinding", "FlowSchema", "PriorityLevelConfiguration", "VolumeAttachment",
        "VolumeAttributesClass", "DeviceClass", "DeviceTaintRule", "ResourceSlice", "IPAddress", "ServiceCIDR",
        "ClusterTrustBundle", "StorageVersion", "StorageVersionMigration", "APIGroupDiscovery",
        "PodSecurityPolicy", "ClusterCIDR", "ResourceClass",
        "VolumeSnapshotClass", "VolumeSnapshotContent"
    };

    public static bool IsClusterScoped(string kind) => ClusterScopedKinds.Contains(kind);

    public static bool HasDefaultKustomization(IFileSystem fileSystem, string kustomizationDir = DefaultKustomizationDir)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        return FindKustomizationFile(fileSystem, kustomizationDir) is not null;
    }

    public static string Build(
        IFileSystem fileSystem,
        string kustomizationDir = DefaultKustomizationDir,
        IExternalProcessRunner? processRunner = null)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);

        if (fileSystem is OsFileSystem)
        {
            var root = fileSystem.GetCurrentDirectory();
            var runner = processRunner ?? DefaultExternalProcessRunner.Instance;
            if (FindExecutable(fileSystem, "controller-gen") is { } generator)
            {
                var generated = runner.Run(generator, string.Empty,
                    ["crd", "rbac:roleName=manager-role", "webhook", "paths=./...",
                     "output:crd:artifacts:config=config/crd/bases", "output:rbac:artifacts:config=config/rbac",
                     "output:webhook:artifacts:config=config/webhook"], root);
                if (!generated.Succeeded)
                    throw new InvalidOperationException($"controller-gen failed: {generated.StandardError}");
            }

            if (FindExecutable(fileSystem, "kustomize") is { } kustomize)
            {
                BuildLayer(fileSystem, NormalizeDir(kustomizationDir), new BuildContext(kustomizationDir), validateOnly: true);
                var result = runner.Run(kustomize, string.Empty, ["build", kustomizationDir], root);
                if (!result.Succeeded || string.IsNullOrWhiteSpace(result.StandardOutput))
                    throw new InvalidOperationException($"kustomize build failed: {result.StandardError}");
                return result.StandardOutput;
            }
        }

        return BuildInProcess(fileSystem, kustomizationDir);
    }

    public static string BuildInProcess(IFileSystem fileSystem, string kustomizationDir = DefaultKustomizationDir)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);

        var context = new BuildContext(kustomizationDir);
        var resources = BuildLayer(fileSystem, NormalizeDir(kustomizationDir), context);
        foreach (var resource in resources.Where(r => r.NeedsHash))
            resource.Rename($"{resource.Object.Name}-{ContentHash(resource.Object)}");
        RequireUniqueIdentities(resources);
        RewriteReferences(resources, context);
        ExpandVariables(resources, context);
        FinishBuild(resources, context);
        var sb = new StringBuilder(4096);

        for (var i = 0; i < resources.Count; i++)
        {
            if (i > 0)
            {
                sb.AppendLine("---");
            }

            sb.Append(KubeYamlSerializer.Serialize(resources[i].Object.Content, quoteNecessaryStrings: true).TrimEnd());
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static string? FindExecutable(IFileSystem workspace, string name)
    {
        var file = OperatingSystem.IsWindows() ? name + ".exe" : name;
        var local = Path.Combine("bin", file);
        if (workspace.IsExecutable(local)) return workspace.GetFullPath(local);

        var system = new OsFileSystem();
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, file);
            if (system.IsExecutable(candidate)) return system.GetFullPath(candidate);
        }

        return null;
    }

    private sealed class BundledResource(UnstructuredObject obj, string originalName, string originalNamespace)
    {
        public UnstructuredObject Object { get; } = obj;
        public string OriginalName { get; } = originalName;
        public string OriginalNamespace { get; } = originalNamespace;
        public List<string> PreviousNames { get; } = [];
        public bool NeedsHash { get; set; }
        public string? Origin { get; set; }
        public StringBuilder Transformations { get; } = new();
        public List<(string Prefix, string Suffix)> Affixes { get; } = [];

        public void Rename(string name)
        {
            if (Object.Name == name) return;
            PreviousNames.Add(Object.Name);
            Object.Name = name;
        }

        public bool MatchesName(string name) => Object.Name == name || PreviousNames.Contains(name);
    }

    private sealed class BuildContext(string root)
    {
        public HashSet<string> Active { get; } = new(StringComparer.Ordinal);
        public List<JsonObject> NameReferences { get; } = [];
        public List<JsonObject> VarReferences { get; } = [];
        public Dictionary<string, (BundledResource Source, string Path)> Variables { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Metadata { get; } = new(StringComparer.Ordinal);
        public JsonObject? SortOptions { get; set; }
        public string RelativePath(string file) =>
            Path.GetRelativePath(string.IsNullOrEmpty(root) ? "." : root, file).Replace('\\', '/');
    }

    private static List<BundledResource> BuildLayer(
        IFileSystem fileSystem,
        string dir,
        BuildContext context,
        bool validateOnly = false,
        List<BundledResource>? componentInput = null)
    {
        var canonical = fileSystem.GetFullPath(string.IsNullOrEmpty(dir) ? "." : dir);
        if (!context.Active.Add(canonical))
            throw new InvalidOperationException($"Cyclic kustomization reference detected at '{dir}'.");

        var kustFile = FindKustomizationFile(fileSystem, dir)
            ?? throw new FileNotFoundException($"No kustomization.yaml found in '{dir}'.", dir);

        var kustYaml = fileSystem.ReadAllText(kustFile);
        var kustJson = KubeYamlSerializer.YamlToJson(kustYaml);
        if (JsonNode.Parse(kustJson) is not JsonObject kust)
        {
            throw new InvalidOperationException($"Invalid kustomization in '{kustFile}'.");
        }

        if (componentInput is not null)
        {
            // KustTarget.Load checks for an empty component independently of its API version.
            if (kust.All(field => field.Key is "kind" or "apiVersion" || field.Value is null ||
                                  field.Value is JsonValue scalar && scalar.ToString().Length == 0))
                throw new InvalidOperationException($"Component '{dir}': kustomization.yaml is empty");
            if (kust["kind"]?.ToString() != "Component" ||
                kust["apiVersion"]?.ToString() is not (null or "" or "kustomize.config.k8s.io/v1alpha1"))
                throw new InvalidOperationException($"Expected a kustomize.config.k8s.io/v1alpha1 Component in '{dir}'.");
        }
        else if (kust["kind"]?.ToString() == "Component")
            throw new InvalidOperationException($"Component '{dir}' must be listed under components.");

        if (!validateOnly && context.Active.Count == 1)
        {
            context.SortOptions = kust["sortOptions"]?.AsObject();
            foreach (var option in Entries(kust, "buildMetadata"))
                context.Metadata.Add(option!.GetValue<string>());
        }
        var resources = componentInput ?? [];

        foreach (var field in new[] { "resources", "bases", "generators", "transformers", "validators" })
        {
            var plugin = field is "generators" or "transformers" or "validators";
            var checkOnly = validateOnly || plugin;
            foreach (var entry in Entries(kust, field))
            {
                var path = entry?.GetValue<string>();
                if (plugin && IsInlineMapping(path)) continue;
                var resolved = ResolvePath(dir, path);
                if (FindKustomizationFile(fileSystem, resolved) is not null)
                {
                    resources.AddRange(BuildLayer(fileSystem, resolved, context, checkOnly));
                }
                else
                {
                    RequireFile(fileSystem, resolved, kustFile);
                    if (checkOnly) continue;
                    foreach (var obj in UnstructuredObject.FromYamlDocuments(fileSystem.ReadAllText(resolved)))
                        resources.Add(new BundledResource(obj, obj.Name, obj.Namespace)
                        {
                            Origin = $"path: {context.RelativePath(resolved)}\n"
                        });
                }
            }
        }

        ValidateDependencies(fileSystem, dir, kust, validateOnly, context);
        if (!validateOnly)
        {
            RequireUniqueIdentities(resources);
            GenerateResources(fileSystem, dir, kust, resources, context.RelativePath(kustFile));
        }

        // A component transforms the including accumulator in place. A normal base
        // above builds its own accumulator before contributing its output.
        foreach (var component in Entries(kust, "components"))
            BuildLayer(fileSystem, ResolvePath(dir, component?.GetValue<string>()), context, validateOnly, resources);

        var patches = ReadPatches(fileSystem, dir, kust).ToList();
        context.Active.Remove(canonical);
        if (validateOnly) return resources;

        // Kustomize runs unified patches before namespace, name and label transformers.
        // Legacy JSON patches see the transformed metadata.
        foreach (var patch in patches.Where(p => !p.LegacyJson))
            ApplyPatchContent(patch, resources);

        var targetNamespace = kust["namespace"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(targetNamespace))
            ApplyNamespace(targetNamespace, resources);

        var prefix = kust["namePrefix"]?.GetValue<string>() ?? string.Empty;
        var suffix = kust["nameSuffix"]?.GetValue<string>() ?? string.Empty;
        if (prefix.Length > 0 || suffix.Length > 0)
            ApplyNameAffixes(prefix, suffix, resources);

        ApplyLabels(kust, resources);
        if (kust["commonAnnotations"] is JsonObject annotations)
        {
            foreach (var resource in resources)
            {
                var obj = resource.Object;
                CopyFields(annotations, EnsureNestedObject(obj.Content, "metadata", "annotations"));
                if (PodSpecReferences.GetPodTemplate(obj) is { } template)
                    CopyFields(annotations, EnsureNestedObject(template, "metadata", "annotations"));
                if (obj.Kind == "CronJob")
                    CopyFields(annotations, EnsureNestedObject(obj.Content, "spec", "jobTemplate", "metadata", "annotations"));
            }
        }

        foreach (var patch in patches.Where(p => p.LegacyJson))
            ApplyPatchContent(patch, resources);

        foreach (var replica in Entries(kust, "replicas"))
        {
            var name = replica?["name"]?.GetValue<string>() ?? throw new InvalidOperationException("Missing replica target.");
            var count = replica["count"]?.GetValue<long>() ?? 0;
            if (count < 0) throw new InvalidOperationException("Negative replica count.");
            var found = false;
            foreach (var res in resources)
            {
                if (!ReplicaKinds.Contains(res.Object.Kind) || !res.MatchesName(name)) continue;
                EnsureNestedObject(res.Object.Content, "spec")["replicas"] = count;
                found = true;
            }
            if (!found)
            {
                var gvks = string.Join(" ", ReplicaKinds.Select(kind => $"{kind}.[noVer].[noGrp]"));
                throw new InvalidOperationException($"resource with name {name} does not match a config with the following GVK [{gvks}]");
            }
        }
        if (kust["images"] is JsonArray images) ApplyImages(images, resources);
        if (kust["replacements"] is JsonArray replacements)
            ApplyReplacements(ReadReplacements(fileSystem, dir, replacements), resources);
        BindVariables(kust, resources, context);
        if (context.Metadata.Contains("transformerAnnotations"))
            RecordTransformations(kust, context.RelativePath(kustFile), resources);

        return resources;
    }

    private static void RequireUniqueIdentities(List<BundledResource> resources)
    {
        var ids = new HashSet<(string ApiVersion, string Kind, string Namespace, string Name)>();
        foreach (var resource in resources)
        {
            var obj = resource.Object;
            if (!ids.Add((obj.ApiVersion, obj.Kind, EffectiveNamespace(obj.Kind, obj.Namespace), obj.Name)))
                throw new InvalidOperationException($"Duplicate {obj.GroupVersionKind} '{obj.Namespace}/{obj.Name}'.");
        }
    }

    private static JsonArray Entries(JsonObject parent, string field) => parent[field] switch
    {
        null => [],
        JsonArray entries => entries,
        _ => throw new InvalidOperationException($"Expected a list for '{field}'.")
    };

    private static bool IsInlineMapping(string? value) =>
        value is not null && (value.Contains('\n') || value.TrimStart().StartsWith('{') || value.Contains(": ", StringComparison.Ordinal))
        && JsonNode.Parse(KubeYamlSerializer.YamlToJson(value)) is JsonObject;

    private static string ResolvePath(string dir, string? path) =>
        !string.IsNullOrWhiteSpace(path) ? CombineRelativePath(dir, path) :
            throw new InvalidOperationException($"Empty kustomization path in '{dir}'.");

    private static void RequireFile(IFileSystem fileSystem, string path, string source)
    {
        if (!fileSystem.FileExists(path))
            throw new FileNotFoundException($"Missing file '{path}' referenced by '{source}'.", path);
    }

    private static void ValidateDependencies(IFileSystem fs, string dir, JsonObject kust, bool validateOnly, BuildContext context)
    {
        string Check(string? path)
        {
            var resolved = ResolvePath(dir, path);
            RequireFile(fs, resolved, dir);
            return resolved;
        }

        foreach (var field in new[] { "crds", "configurations" })
        {
            foreach (var entry in Entries(kust, field))
            {
                var file = Check(entry?.GetValue<string>());
                if (!validateOnly && field == "configurations")
                    ReadTransformerConfig(fs.ReadAllText(file), file, context);
            }
        }
        if (kust["openapi"]?["path"] is { } schema) Check(schema.GetValue<string>());

        foreach (var field in new[] { "configMapGenerator", "secretGenerator" })
        {
            foreach (var entry in Entries(kust, field))
            {
                var generator = entry?.AsObject() ?? throw new InvalidOperationException($"Empty {field} entry.");
                foreach (var file in Entries(generator, "files"))
                {
                    var spec = file?.GetValue<string>() ?? "";
                    Check(spec[(spec.IndexOf('=') + 1)..]);
                }
                foreach (var file in Entries(generator, "envs")) Check(file?.GetValue<string>());
                if (generator["env"] is { } env) Check(env.GetValue<string>());
            }
        }

        foreach (var chart in Entries(kust, "helmCharts"))
        {
            if (chart is not JsonObject spec) throw new InvalidOperationException("Invalid helmCharts entry.");
            if (spec["valuesFile"] is { } file) Check(file.GetValue<string>());
            foreach (var extra in Entries(spec, "additionalValuesFiles")) Check(extra?.GetValue<string>());
        }
        foreach (var chart in Entries(kust, "helmChartInflationGenerator"))
        {
            if (chart?["values"] is { } file) Check(file.GetValue<string>());
        }

        foreach (var replacement in Entries(kust, "replacements"))
        {
            if (replacement?["path"] is not { } path) continue;
            Check(path.GetValue<string>());
        }

        if (validateOnly) return;
        foreach (var (field, value) in kust)
        {
            if (value is null or JsonArray { Count: 0 } or JsonObject { Count: 0 } ||
                field is "apiVersion" or "kind" or "metadata" or "resources" or "bases" or "configurations"
                    or "patches" or "patchesStrategicMerge" or "patchesJson6902" or "namespace" or "namePrefix"
                    or "nameSuffix" or "labels" or "commonLabels" or "commonAnnotations" or "images" or "replacements"
                    or "components" or "secretGenerator" or "configMapGenerator" or "generatorOptions"
                    or "replicas" or "vars" or "sortOptions" or "buildMetadata")
                continue;
            throw new InvalidOperationException($"'{field}' in '{dir}' requires external kustomize.");
        }
    }

    private sealed record Patch(string Yaml, JsonObject? Target, bool LegacyJson, bool AllowNameChange = false, bool AllowKindChange = false);

    private static IEnumerable<Patch> ReadPatches(
        IFileSystem fileSystem, string dir, JsonObject kust)
    {
        foreach (var field in new[] { "patchesStrategicMerge", "patches", "patchesJson6902" })
        {
            foreach (var patch in Entries(kust, field))
            {
                var obj = patch as JsonObject;
                var target = obj?["target"]?.AsObject();
                var options = obj?["options"] as JsonObject;
                Patch Read(string yaml) => new(yaml, target, field == "patchesJson6902",
                    options?["allowNameChange"]?.GetValue<bool>() == true,
                    options?["allowKindChange"]?.GetValue<bool>() == true);
                if (obj?["patch"] is JsonValue inline && !obj.ContainsKey("path"))
                {
                    yield return Read(inline.GetValue<string>());
                    continue;
                }

                var path = (obj is null ? patch : obj["path"])?.GetValue<string>();
                if (field == "patchesStrategicMerge" && path is not null && IsInlineMapping(path))
                {
                    yield return Read(path);
                    continue;
                }
                var resolved = ResolvePath(dir, path);
                RequireFile(fileSystem, resolved, dir);
                yield return Read(fileSystem.ReadAllText(resolved));
            }
        }
    }

    private static void ApplyPatchContent(Patch patch, List<BundledResource> resources)
    {
        var parsed = JsonNode.Parse(KubeYamlSerializer.YamlToJson(patch.Yaml));
        if (patch.LegacyJson && parsed is not JsonArray)
            throw new InvalidOperationException("patchesJson6902 requires an array of JSON patch operations.");

        if (parsed is JsonArray jsonOps)
        {
            if (patch.Target is null)
                throw new InvalidOperationException("A JSON patch requires a target.");
            var operations = new Json6902Patch(jsonOps);
            foreach (var res in resources.Where(CompileTarget(patch.Target)))
            {
                var oldName = res.Object.Name;
                res.Object.Content = operations.Apply(res.Object.Content);
                if (oldName != res.Object.Name) res.PreviousNames.Add(oldName);
            }
            return;
        }

        if (parsed is not JsonObject merge)
            throw new InvalidOperationException("Expected a strategic merge object or JSON patch array.");

        // A selector may intentionally match zero or many resources. An implicit
        // strategic merge target must resolve to a single resource by identity.
        List<BundledResource> matches;
        if (patch.Target is not null)
        {
            matches = resources.Where(CompileTarget(patch.Target)).ToList();
        }
        else
        {
            var identity = new UnstructuredObject(merge);
            var ns = EffectiveNamespace(identity.Kind, identity.Namespace);
            matches = resources.Where(res => res.Object.GroupVersionKind == identity.GroupVersionKind &&
                ((res.Object.Name == identity.Name && EffectiveNamespace(identity.Kind, res.Object.Namespace) == ns) ||
                 (res.OriginalName == identity.Name && EffectiveNamespace(identity.Kind, res.OriginalNamespace) == ns))).ToList();
            if (matches.Count != 1)
                throw new InvalidOperationException($"Expected a unique target for strategic merge patch {identity.GroupVersionKind} {ns}/{identity.Name}, found {matches.Count}.");
        }

        foreach (var res in matches)
        {
            if (merge["$patch"]?.ToString() == "delete")
            {
                resources.Remove(res);
                continue;
            }

            var obj = res.Object;
            var name = obj.Name;
            var kind = obj.Kind;
            var ns = obj.Namespace;
            MergeJsonObject(obj.Content, merge);
            if (!patch.AllowNameChange) obj.Name = name;
            else if (obj.Name != name) res.PreviousNames.Add(name);
            if (!patch.AllowKindChange) obj.Kind = kind;
            if (ns.Length > 0) obj.Namespace = ns;
            else (obj.Content["metadata"] as JsonObject)?.Remove("namespace");
        }
    }

    // kyaml resid.EffectiveNamespace distinguishes default and cluster-scoped identities.
    private static string EffectiveNamespace(string kind, string value) =>
        IsClusterScoped(kind) ? string.Empty : value.Length == 0 ? "default" : value;

    private static Func<BundledResource, bool> CompileTarget(JsonObject target, bool literal = false)
    {
        Regex? Pattern(string field)
        {
            if (target[field]?.GetValue<string>() is not { Length: > 0 } pattern) return null;
            if (literal) pattern = Regex.Escape(pattern);
            return new Regex($"\\A(?:{pattern})\\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        }

        try
        {
            var group = Pattern("group");
            var version = Pattern("version");
            var kind = Pattern("kind");
            var name = Pattern("name");
            var ns = Pattern("namespace");
            var labels = LabelSelectorMatcher.Parse(target["labelSelector"]?.GetValue<string>() ?? "");
            var annotations = LabelSelectorMatcher.Parse(target["annotationSelector"]?.GetValue<string>() ?? "");

            return resource =>
            {
                var obj = resource.Object;
                var gvk = obj.GroupVersionKind;
                return (group is null || group.IsMatch(gvk.Group))
                    && (version is null || version.IsMatch(gvk.Version))
                    && (kind is null || kind.IsMatch(obj.Kind))
                    && (name is null || name.IsMatch(resource.OriginalName) || name.IsMatch(obj.Name) || resource.PreviousNames.Any(n => name.IsMatch(n)))
                    && (ns is null || ns.IsMatch(EffectiveNamespace(obj.Kind, resource.OriginalNamespace))
                                   || ns.IsMatch(EffectiveNamespace(obj.Kind, obj.Namespace)))
                    && LabelSelectorMatcher.Matches(labels, obj.Labels)
                    && LabelSelectorMatcher.Matches(annotations, obj.Annotations);
            };
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or NotSupportedException)
        {
            throw new InvalidOperationException($"Invalid Kustomize selector: {ex.Message}", ex);
        }
    }

    private static void MergeJsonObject(JsonObject target, JsonObject patch)
    {
        if (patch["$patch"]?.ToString() == "replace") target.Clear();
        foreach (var (key, value) in patch)
        {
            if (key == "$patch") continue;
            if (value is null || value is JsonObject deletion && deletion["$patch"]?.ToString() == "delete")
            {
                target.Remove(key);
            }
            else if (value is JsonObject child)
            {
                if (target[key] is not JsonObject current)
                {
                    current = new JsonObject();
                    target[key] = current;
                }
                MergeJsonObject(current, child);
            }
            else if (value is JsonArray list)
            {
                target[key] = MergeList(key, target[key] as JsonArray, list);
            }
            else
            {
                target[key] = value.DeepClone();
            }
        }
    }

    private static JsonArray MergeList(string field, JsonArray? current, JsonArray patch)
    {
        var key = field switch
        {
            "containers" or "initContainers" or "ephemeralContainers" or "volumes" or "env" or "imagePullSecrets" => "name",
            "volumeMounts" => "mountPath",
            "volumeDevices" => "devicePath",
            "hostAliases" => "ip",
            "ports" when patch.OfType<JsonObject>().Any(item => item.ContainsKey("containerPort")) => "containerPort",
            "ports" when patch.OfType<JsonObject>().Any(item => item.ContainsKey("port")) => "port",
            _ => null
        };
        static bool ReplaceList(JsonNode? item) => item is JsonObject { Count: 1 } directive &&
            directive["$patch"]?.ToString() == "replace";

        var result = key is null || current is null || patch.Any(ReplaceList)
            ? new JsonArray() : (JsonArray)current.DeepClone();
        foreach (var node in patch)
        {
            if (ReplaceList(node)) continue;
            if (key is null)
            {
                result.Add(node?.DeepClone());
                continue;
            }

            if (node is not JsonObject item || item[key] is null)
                throw new InvalidOperationException($"Missing merge key '{key}' in '{field}'.");
            var existing = result.OfType<JsonObject>().FirstOrDefault(other =>
                JsonNode.DeepEquals(other[key], item[key]) &&
                (field != "ports" || (other["protocol"]?.ToString() ?? "TCP") == (item["protocol"]?.ToString() ?? "TCP")));
            if (item["$patch"]?.ToString() == "delete")
            {
                if (existing is not null) result.Remove(existing);
                continue;
            }

            if (existing is null)
            {
                existing = new JsonObject();
                result.Add((JsonNode)existing);
            }
            MergeJsonObject(existing, item);
        }

        return result;
    }

    private static void ApplyImages(JsonArray images, List<BundledResource> resources)
    {
        foreach (var item in images)
        {
            if (item is not JsonObject imgObj)
            {
                continue;
            }

            var matchName = imgObj["name"]?.GetValue<string>();
            if (string.IsNullOrEmpty(matchName))
            {
                continue;
            }

            var newName = imgObj["newName"]?.GetValue<string>();
            var newTag = imgObj["newTag"]?.GetValue<string>();
            var digest = imgObj["digest"]?.GetValue<string>();

            foreach (var res in resources)
            {
                foreach (var container in PodSpecReferences.Containers(res.Object))
                {
                    if (container["image"] is not JsonValue imgVal
                        || !imgVal.TryGetValue<string>(out var currentImage))
                    {
                        continue;
                    }

                    var (repo, tag, currentDigest) = ManifestAnalyzer.SplitImage(currentImage);
                    if (!string.Equals(repo, matchName, StringComparison.Ordinal)
                        && !string.Equals(currentImage, matchName, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var effectiveRepo = string.IsNullOrEmpty(newName) ? repo : newName;
                    if (!string.IsNullOrEmpty(digest))
                    {
                        container["image"] = $"{effectiveRepo}@{digest}";
                    }
                    else if (!string.IsNullOrEmpty(newTag))
                    {
                        container["image"] = $"{effectiveRepo}:{newTag}";
                    }
                    else if (!string.IsNullOrEmpty(currentDigest))
                    {
                        container["image"] = $"{effectiveRepo}@{currentDigest}";
                    }
                    else if (!string.IsNullOrEmpty(tag))
                    {
                        container["image"] = $"{effectiveRepo}:{tag}";
                    }
                    else
                    {
                        container["image"] = effectiveRepo;
                    }
                }
            }
        }
    }

    private static void ApplyLabels(JsonObject kust, List<BundledResource> resources)
    {
        if (kust["commonLabels"] is JsonObject commonLabels)
        {
            ApplyLabelPairs(commonLabels, includeSelectors: true, includeTemplates: true, resources);
        }

        if (kust["labels"] is JsonArray labelBlocks)
        {
            foreach (var item in labelBlocks)
            {
                if (item is JsonObject block && block["pairs"] is JsonObject pairs)
                {
                    var includeSelectors = block["includeSelectors"] is JsonValue bVal && bVal.TryGetValue<bool>(out var b) && b;
                    ApplyLabelPairs(pairs, includeSelectors, includeSelectors || block["includeTemplates"]?.GetValue<bool>() == true, resources);
                }
            }
        }
    }

    private static void ApplyLabelPairs(JsonObject pairs, bool includeSelectors, bool includeTemplates, List<BundledResource> resources)
    {
        void AddLabels(JsonObject labels)
        {
            foreach (var (key, value) in pairs)
                if (value is JsonValue str && str.TryGetValue<string>(out var text))
                    labels[key] = text;
        }

        foreach (var res in resources)
        {
            var obj = res.Object;
            AddLabels(EnsureNestedObject(obj.Content, "metadata", "labels"));
            if (includeTemplates)
            {
                if (PodSpecReferences.GetPodTemplate(obj) is { } template)
                    AddLabels(EnsureNestedObject(template, "metadata", "labels"));
                if (obj.Kind == "CronJob")
                    AddLabels(EnsureNestedObject(obj.Content, "spec", "jobTemplate", "metadata", "labels"));
                if (obj.Kind == "StatefulSet" && obj.GetNestedArray("spec", "volumeClaimTemplates") is { } claims)
                    foreach (var claim in claims.OfType<JsonObject>())
                        AddLabels(EnsureNestedObject(claim, "metadata", "labels"));
            }
            if (!includeSelectors) continue;

            if (obj.Kind is "Deployment" or "StatefulSet" or "DaemonSet" or "ReplicaSet")
                AddLabels(EnsureNestedObject(obj.Content, "spec", "selector", "matchLabels"));
            else if (obj.Kind is "Service" or "ReplicationController")
                AddLabels(EnsureNestedObject(obj.Content, "spec", "selector"));
            else if (obj.Kind is "PodDisruptionBudget" or "Job" &&
                     obj.GetNestedObject("spec", "selector", "matchLabels") is { } selector)
                AddLabels(selector);

            // Kustomize's spread selector field specs use create: false.
            if (obj.Kind is "Deployment" or "StatefulSet" && obj.GroupVersionKind.Group == "apps" &&
                obj.GetNestedArray("spec", "template", "spec", "topologySpreadConstraints") is { } constraints)
            {
                foreach (var constraint in constraints.OfType<JsonObject>())
                {
                    if (constraint["labelSelector"] is JsonObject spreadSelector &&
                        spreadSelector["matchLabels"] is JsonObject matchLabels)
                        AddLabels(matchLabels);
                }
            }
        }
    }

    private static void ApplyNameAffixes(string prefix, string suffix, List<BundledResource> resources)
    {
        foreach (var res in resources)
        {
            if (res.Object.Kind is "Namespace" or "CustomResourceDefinition" or "APIService" || res.Object.Name.Length == 0)
                continue;

            res.Affixes.Add((prefix, suffix));
            if (prefix.Length > 0) res.Rename(prefix + res.Object.Name);
            if (suffix.Length > 0) res.Rename(res.Object.Name + suffix);
        }
    }

    private static void ApplyNamespace(string targetNamespace, List<BundledResource> resources)
    {
        var originalNamespaces = new HashSet<string>(StringComparer.Ordinal) { "system" };
        foreach (var res in resources)
        {
            if (res.Object.Kind == "Namespace" && !string.IsNullOrEmpty(res.Object.Name))
            {
                originalNamespaces.Add(res.Object.Name);
            }
            else if (!string.IsNullOrEmpty(res.Object.Namespace))
            {
                originalNamespaces.Add(res.Object.Namespace);
            }
        }

        var bundledSaNames = new HashSet<string>(
            resources.Where(r => r.Object.Kind == "ServiceAccount").SelectMany(r => new[] { r.Object.Name, r.OriginalName }),
            StringComparer.Ordinal);

        foreach (var res in resources)
        {
            var obj = res.Object;
            if (obj.Kind == "Namespace")
            {
                res.Rename(targetNamespace);
                continue;
            }

            if (!IsClusterScoped(obj.Kind))
            {
                obj.Namespace = targetNamespace;
            }

            if (obj.Kind is "RoleBinding" or "ClusterRoleBinding" && obj.GetNestedArray("subjects") is { } subjects)
            {
                foreach (var item in subjects)
                {
                    if (item is not JsonObject subj) continue;
                    if (!string.Equals(subj["kind"]?.GetValue<string>(), "ServiceAccount", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var subjNs = subj["namespace"]?.GetValue<string>();
                    var subjName = subj["name"]?.GetValue<string>() ?? string.Empty;
                    if (string.IsNullOrEmpty(subjNs)
                        || originalNamespaces.Contains(subjNs)
                        || bundledSaNames.Contains(subjName))
                    {
                        subj["namespace"] = targetNamespace;
                    }
                }
            }
            else if (obj.Kind is "ValidatingWebhookConfiguration" or "MutatingWebhookConfiguration"
                     && obj.GetNestedArray("webhooks") is { } webhooks)
            {
                foreach (var item in webhooks)
                {
                    if (item is JsonObject wh
                        && wh["clientConfig"] is JsonObject cc
                        && cc["service"] is JsonObject svc)
                    {
                        var svcNs = svc["namespace"]?.GetValue<string>();
                        if (string.IsNullOrEmpty(svcNs) || originalNamespaces.Contains(svcNs))
                        {
                            svc["namespace"] = targetNamespace;
                        }
                    }
                }
            }
            else if (obj.Kind == "CustomResourceDefinition"
                     && obj.GetNestedObject("spec", "conversion", "webhook", "clientConfig", "service") is { } convSvc)
            {
                var svcNs = convSvc["namespace"]?.GetValue<string>();
                if (string.IsNullOrEmpty(svcNs) || originalNamespaces.Contains(svcNs))
                {
                    convSvc["namespace"] = targetNamespace;
                }
            }
        }
    }

    private static string[] ParseKustomizeFieldPath(string fieldPath)
    {
        var result = new List<string>();
        var trimmed = fieldPath.Trim();
        var sb = new StringBuilder(trimmed.Length);
        var inBrackets = false;

        for (var i = 0; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];
            if (ch == '\\' && i + 1 < trimmed.Length && trimmed[i + 1] == '.')
            {
                sb.Append(trimmed[++i]);
            }
            else if (ch == '[' && !inBrackets)
            {
                if (sb.Length > 0)
                {
                    result.Add(sb.ToString());
                    sb.Clear();
                }

                inBrackets = true;
            }
            else if (ch == ']' && inBrackets)
            {
                if (sb.Length > 0)
                {
                    result.Add(sb.ToString());
                    sb.Clear();
                }

                inBrackets = false;
            }
            else if (ch == '.' && !inBrackets)
            {
                if (sb.Length > 0)
                {
                    result.Add(sb.ToString());
                    sb.Clear();
                }
            }
            else
            {
                sb.Append(ch);
            }
        }

        if (sb.Length > 0)
        {
            result.Add(sb.ToString());
        }

        return [.. result];
    }

    private static JsonObject EnsureNestedObject(JsonObject root, params string[] path)
    {
        var current = root;
        foreach (var seg in path)
        {
            if (current[seg] is not JsonObject next)
            {
                next = new JsonObject();
                current[seg] = next;
            }

            current = next;
        }

        return current;
    }

    private static string? FindKustomizationFile(IFileSystem fileSystem, string dir)
    {
        var normalized = NormalizeDir(dir);
        foreach (var name in KustomizationFileNames)
        {
            var candidate = string.IsNullOrEmpty(normalized) ? name : $"{normalized}/{name}";
            if (fileSystem.FileExists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string NormalizeDir(string dir) =>
        dir.Replace('\\', '/').TrimEnd('/');

    private static string CombineRelativePath(string baseDir, string relativePath)
    {
        var combined = string.IsNullOrEmpty(baseDir)
            ? relativePath
            : $"{baseDir.TrimEnd('/')}/{relativePath}";

        var parts = combined.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
            }
            else
            {
                stack.Add(part);
            }
        }

        return string.Join('/', stack);
    }
}
