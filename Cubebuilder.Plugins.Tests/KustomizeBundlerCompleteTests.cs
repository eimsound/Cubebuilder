using System.Text.Json.Nodes;
using Cubebuilder.Cli;
using Cubebuilder.Core.Config;
using Cubebuilder.Plugins.External;
using Cubebuilder.Plugins.Optional.Helm.V2Alpha;
using KubeMachinery.FileSystem;
using KubeMachinery.Schema;
using Xunit;

namespace Cubebuilder.Plugins.Tests;

public sealed class KustomizeBundlerCompleteTests
{
    private const string Component = "apiVersion: kustomize.config.k8s.io/v1alpha1\nkind: Component\n";
    private const string Root = "config/default/";

    private static List<UnstructuredObject> Build(IFileSystem fs) =>
        UnstructuredObject.FromYamlDocuments(KustomizeManifestBundler.BuildInProcess(fs));

    private static InMemoryFileSystem Overlay(string kustomization)
    {
        var fs = new InMemoryFileSystem();
        fs.WriteAllText(Root + "kustomization.yaml", kustomization);
        return fs;
    }

    private static InMemoryFileSystem FullOverlay()
    {
        var fs = Overlay("""
            apiVersion: kustomize.config.k8s.io/v1beta1
            kind: Kustomization
            resources: [../base]
            components: [../first, ../second]
            configMapGenerator:
            - name: settings
              literals: [A=foo]
            generatorOptions: {immutable: true}
            namespace: team
            namePrefix: demo-
            nameSuffix: -prod
            labels:
            - pairs: {stage: prod}
              includeTemplates: true
            images: [{name: controller, newName: example.com/operator, newTag: v2}]
            patches:
            - target: {kind: Deployment, name: controller-manager}
              patch: |-
                - op: add
                  path: /spec/minReadySeconds
                  value: 10
            replacements:
            - path: replace.yaml
            configurations: [fields.yaml]
            vars:
            - name: SETTINGS
              objref: {apiVersion: v1, kind: ConfigMap, name: settings}
            - name: VALUE
              objref: {apiVersion: v1, kind: ConfigMap, name: settings}
              fieldref: {fieldpath: data.A}
            sortOptions: {order: legacy}
            """);
        fs.WriteAllText("config/base/kustomization.yaml", "resources: [manager.yaml]");
        fs.WriteAllText("config/base/manager.yaml", """
            apiVersion: apps/v1
            kind: Deployment
            metadata: {name: controller-manager, labels: {control-plane: controller-manager}}
            spec:
              replicas: 1
              selector: {matchLabels: {control-plane: controller-manager}}
              template:
                metadata: {labels: {control-plane: controller-manager}}
                spec:
                  containers:
                  - name: manager
                    image: controller:v1
                    args: ["--config=$(SETTINGS)", "--value=$(VALUE)"]
                    envFrom:
                    - configMapRef: {name: settings}
                    env:
                    - name: TOKEN
                      valueFrom: {secretKeyRef: {name: sec, key: token}}
                  volumes:
                  - name: files
                    configMap: {name: settings}
            """);
        fs.WriteAllText("config/first/kustomization.yaml", Component + """
            resources: [widgets.yaml]
            secretGenerator:
            - name: sec
              envs: [secret.env]
            patches:
            - patch: |-
                apiVersion: v1
                kind: ConfigMap
                metadata: {name: settings}
                data: {B: "123"}
            """);
        fs.WriteAllText("config/first/secret.env", "# Token\ntoken=abc\n");
        fs.WriteAllText("config/first/widgets.yaml", """
            apiVersion: example.io/v1
            kind: Widget
            metadata: {name: primary}
            spec:
              config: settings
              tokens: [{name: sec}]
              message: "found $(VALUE)"
              route: one:old:three
            ---
            apiVersion: example.io/v1
            kind: Widget
            metadata: {name: ignored, labels: {exclude: please}}
            spec: {route: untouched}
            """);
        fs.WriteAllText("config/second/kustomization.yaml", Component + """
            replicas: [{name: controller-manager, count: 4}]
            patches:
            - patch: |-
                apiVersion: example.io/v1
                kind: Widget
                metadata: {name: primary}
                spec: {fromSecond: true}
            """);
        fs.WriteAllText(Root + "replace.yaml", """
            - source: {kind: ConfigMap, name: settings, fieldPath: data.A}
              targets:
              - select: {kind: Widget}
                reject: [{labelSelector: exclude=please}]
                fieldPaths: [spec.route]
                options: {delimiter: ":", index: 1}
            """);
        fs.WriteAllText(Root + "fields.yaml", """
            nameReference:
            - kind: ConfigMap
              version: v1
              fieldSpecs: [{group: example.io, version: v1, kind: Widget, path: spec/config}]
            - kind: Secret
              version: v1
              fieldSpecs: [{kind: Widget, path: spec/tokens/name}]
            varReference:
            - {group: example.io, kind: Widget, path: spec/message}
            """);
        return fs;
    }

    private static void WithDirectory(IFileSystem fs, string folder, Action<string> run)
    {
        var temp = Directory.CreateTempSubdirectory("cubebuilder-kustomize-");
        try
        {
            var disk = new OsFileSystem(temp.FullName, confineToBasePath: true);
            foreach (var file in fs.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                disk.WriteAllBytes(file, fs.ReadAllBytes(file));
            run(temp.FullName);
        }
        finally { temp.Delete(true); }
    }

    private static void WithKustomize(IFileSystem fs, Action<ExternalProcessResult> check)
    {
        var binary = OperatingSystem.IsWindows() ? "kustomize.exe" : "kustomize";
        var executable = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(dir => Path.Combine(dir, binary)).FirstOrDefault(new OsFileSystem().IsExecutable);
        if (executable is null) return;
        WithDirectory(fs, "config", directory =>
            check(DefaultExternalProcessRunner.Instance.Run(executable, "", ["build", "config/default"], directory)));
    }

    private static void AssertBuildFails(IFileSystem fs, string message)
    {
        Assert.Contains(message, Assert.Throws<InvalidOperationException>(() => Build(fs)).Message);
        WithKustomize(fs, upstream =>
        {
            Assert.False(upstream.Succeeded);
            Assert.Contains(message, upstream.StandardError);
        });
    }

    private static void CompareToKustomize(IFileSystem fs, List<UnstructuredObject> actual)
    {
        WithKustomize(fs, upstream =>
        {
            Assert.True(upstream.Succeeded, upstream.StandardError);
            var expected = UnstructuredObject.FromYamlDocuments(upstream.StandardOutput);
            Assert.Equal(expected.Count, actual.Count);
            foreach (var resource in expected)
            {
                var match = Assert.Single(actual, a => a.GroupVersionKind == resource.GroupVersionKind &&
                    a.Name == resource.Name && a.Namespace == resource.Namespace);
                Assert.True(JsonNode.DeepEquals(resource.Content, match.Content),
                    $"Expected {resource.Content}\nActual {match.Content}");
            }
        });
    }

    [Fact]
    public void MultiLayerComponentsAndTransformersMatchKustomize()
    {
        var fs = FullOverlay();
        var result = Build(fs);
        Assert.Equal(5, result.Count);
        var config = Assert.Single(result, r => r.Kind == "ConfigMap");
        var secret = Assert.Single(result, r => r.Kind == "Secret");
        Assert.Equal("demo-settings-prod-c6t9c5tb86", config.Name);
        Assert.Equal("demo-sec-prod-dbdgd77ct8", secret.Name);
        Assert.True(config.GetNestedBool("immutable"));
        Assert.All(result, r => Assert.Equal("team", r.Namespace));
        var widget = Assert.Single(result, r => r.Name == "demo-primary-prod");
        Assert.Equal("one:foo:three", widget.GetNestedString("spec", "route"));
        Assert.Equal("found foo", widget.GetNestedString("spec", "message"));
        Assert.True(widget.GetNestedBool("spec", "fromSecond"));
        Assert.Equal(config.Name, widget.GetNestedString("spec", "config"));
        Assert.Equal(secret.Name, widget.Content["spec"]!["tokens"]![0]!["name"]!.ToString());
        Assert.Equal("untouched", result.Single(r => r.Name == "demo-ignored-prod").GetNestedString("spec", "route"));
        var deployment = Assert.Single(result, r => r.Kind == "Deployment");
        Assert.Equal(4, deployment.GetNestedInt64("spec", "replicas"));
        var manager = deployment.GetNestedArray("spec", "template", "spec", "containers")![0]!;
        Assert.Equal("example.com/operator:v2", manager["image"]!.ToString());
        Assert.Equal("--config=" + config.Name, manager["args"]![0]!.ToString());
        Assert.Equal(secret.Name, manager["env"]![0]!["valueFrom"]!["secretKeyRef"]!["name"]!.ToString());
        CompareToKustomize(fs, result);
    }

    [Theory]
    [InlineData("", false, "")]
    [InlineData("commonLabels: {team: ops}", true, "")]
    [InlineData("labels: [{includeSelectors: true, pairs: {team: ops}}]", true, "")]
    [InlineData("labels: [{includeSelectors: false, includeTemplates: true, pairs: {team: ops}}]", false, "")]
    [InlineData("", false, "-prod")]
    public void WebhookHaComponent_MatchesKustomizeAndRendersWithHelm(string labels, bool includeSelectors, string suffix)
    {
        var fs = new InMemoryFileSystem("/workspace");
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);
        void Run(params string[] args) => Assert.True(cli.Run(args) == 0, errors.ToString());

        Run("init", "--domain", "example.org", "--project-name", "demo");
        Run("create", "webhook", "--group", "apps", "--version", "v1", "--kind", "Deployment", "--programmatic-validation");
        fs.WriteAllText("config/webhook/manifests.yaml", """
            apiVersion: admissionregistration.k8s.io/v1
            kind: ValidatingWebhookConfiguration
            metadata:
              name: validating-webhook-configuration
            webhooks:
            - name: vdeployment.kb.io
              clientConfig:
                service:
                  name: webhook-service
                  namespace: system
                  path: /validate-apps-v1-deployment
            """);

        var baseline = Build(fs);
        Assert.DoesNotContain(baseline, r => r.Kind == "PodDisruptionBudget");
        Assert.Equal(1, Assert.Single(baseline, r => r.Kind == "Deployment").GetNestedInt64("spec", "replicas"));
        const string overlay = Root + "kustomization.yaml";
        var defaults = fs.ReadAllText(overlay);
        Assert.Contains("# [WEBHOOK-HA]", defaults);
        fs.WriteAllText(overlay, defaults.Replace("#components:", "components:")
            .Replace("#- ../components/webhook-ha", "- ../components/webhook-ha") +
            $"\n{labels}\nnameSuffix: '{suffix}'\n");

        if (labels.Length > 0)
        {
            const string patch = "config/components/webhook-ha/manager_webhook_ha_patch.yaml";
            fs.WriteAllText(patch, fs.ReadAllText(patch) + "\n" + """
                - op: add
                  path: /spec/template/spec/topologySpreadConstraints/-
                  value:
                    maxSkew: 1
                    topologyKey: topology.kubernetes.io/zone
                    whenUnsatisfiable: ScheduleAnyway
                    labelSelector:
                      matchExpressions: [{key: control-plane, operator: Exists}]
                - op: add
                  path: /spec/template/spec/topologySpreadConstraints/-
                  value:
                    maxSkew: 1
                    topologyKey: topology.kubernetes.io/region
                    whenUnsatisfiable: ScheduleAnyway
                """);
        }

        var bundled = Build(fs);
        CompareToKustomize(fs, bundled);
        VerifyHa(bundled, "demo", "demo-system", "demo", suffix, labels.Length > 0, includeSelectors);
        Run("edit", "--plugins=helm/v2-alpha");
        var values = fs.ReadAllText("dist/chart/values.yaml");
        Assert.Contains("replicas: 2", values);
        Assert.Contains("--webhook-drain-delay=5s", values);
        Assert.Contains("kind: PodDisruptionBudget", fs.ReadAllText($"dist/chart/templates/manager/demo-controller-manager-pdb{suffix}.yaml"));

        if (Environment.GetEnvironmentVariable("CUBEBUILDER_HELM") is not { Length: > 0 } helm) return;
        WithDirectory(fs, "dist", directory =>
        {
            var runner = DefaultExternalProcessRunner.Instance;
            var lint = runner.Run(helm, "", ["lint", "dist/chart"], directory);
            Assert.True(lint.Succeeded, lint.StandardError + lint.StandardOutput);
            var render = runner.Run(helm, "", ["template", "release", "dist/chart", "--namespace", "operators",
                "--set", "nameOverride=custom"], directory);
            Assert.True(render.Succeeded, render.StandardError);
            VerifyHa(UnstructuredObject.FromYamlDocuments(render.StandardOutput), "release-custom", "operators", "custom",
                suffix, labels.Length > 0, includeSelectors);
            var disabled = runner.Run(helm, "", ["template", "release", "dist/chart", "--set", "manager.enabled=false"], directory);
            Assert.True(disabled.Succeeded, disabled.StandardError);
            Assert.DoesNotContain("kind: Deployment", disabled.StandardOutput);
            Assert.DoesNotContain("kind: PodDisruptionBudget", disabled.StandardOutput);
        });
    }

    private static void VerifyHa(List<UnstructuredObject> objects, string prefix, string ns, string app,
        string suffix, bool includeTemplates, bool includeSelectors)
    {
        var deployment = Assert.Single(objects, r => r.Kind == "Deployment");
        Assert.Equal(ns, deployment.Namespace);
        Assert.Equal(prefix + "-controller-manager" + suffix, deployment.Name);
        Assert.Equal(2, deployment.GetNestedInt64("spec", "replicas"));
        Assert.Equal(5, deployment.GetNestedInt64("spec", "minReadySeconds"));
        Assert.Equal("RollingUpdate", deployment.GetNestedString("spec", "strategy", "type"));
        Assert.Equal(0, deployment.GetNestedInt64("spec", "strategy", "rollingUpdate", "maxUnavailable"));
        Assert.Equal(1, deployment.GetNestedInt64("spec", "strategy", "rollingUpdate", "maxSurge"));
        Assert.Equal(30, deployment.GetNestedInt64("spec", "template", "spec", "terminationGracePeriodSeconds"));
        var args = ManifestAnalyzer.FindManagerContainer(deployment)!["args"]!.AsArray().Select(a => a!.ToString()).ToList();
        Assert.Contains("--leader-elect", args);
        Assert.Contains("--webhook-port=9443", args);
        Assert.Contains("--webhook-drain-delay=5s", args);
        var labels = deployment.GetNestedObject("spec", "template", "metadata", "labels")!;
        Assert.Equal(app, labels["app.kubernetes.io/name"]!.ToString());
        Assert.Equal("controller-manager", labels["control-plane"]!.ToString());
        Assert.Equal(includeTemplates ? "ops" : null, labels["team"]?.ToString());
        var selector = deployment.GetNestedObject("spec", "selector", "matchLabels")!;
        var expectedSelector = labels.DeepClone().AsObject();
        if (!includeSelectors) expectedSelector.Remove("team");
        Assert.True(JsonNode.DeepEquals(expectedSelector, selector));
        var constraints = deployment.GetNestedArray("spec", "template", "spec", "topologySpreadConstraints")!;
        Assert.Equal(includeTemplates ? 3 : 1, constraints.Count);
        if (includeTemplates)
        {
            var expressionsOnly = constraints[1]!["labelSelector"]!.AsObject();
            Assert.Single(expressionsOnly["matchExpressions"]!.AsArray());
            Assert.False(expressionsOnly.ContainsKey("matchLabels"));
            Assert.False(constraints[2]!.AsObject().ContainsKey("labelSelector"));
        }
        var spread = constraints[0]!;
        Assert.Equal("kubernetes.io/hostname", spread["topologyKey"]!.ToString());
        Assert.Equal("ScheduleAnyway", spread["whenUnsatisfiable"]!.ToString());
        Assert.True(JsonNode.DeepEquals(selector, spread["labelSelector"]!["matchLabels"]));
        var budget = Assert.Single(objects, r => r.Kind == "PodDisruptionBudget");
        Assert.Equal("policy/v1", budget.ApiVersion);
        Assert.Equal(prefix + "-controller-manager-pdb" + suffix, budget.Name);
        Assert.Equal(ns, budget.Namespace);
        Assert.Equal(1, budget.GetNestedInt64("spec", "minAvailable"));
        Assert.True(JsonNode.DeepEquals(selector, budget.GetNestedObject("spec", "selector", "matchLabels")));
    }

    [Fact]
    public void ManagerBudgetSelectorFallbackRequiresSameNamespaceAndMatchingLabels()
    {
        var resources = ManifestAnalyzer.Analyze("""
            apiVersion: apps/v1
            kind: Deployment
            metadata: {name: controller-manager-prod, namespace: operators}
            spec: {selector: {matchLabels: {app: manager, team: ops}}}
            ---
            apiVersion: policy/v1
            kind: PodDisruptionBudget
            metadata: {name: matching, namespace: operators}
            spec: {selector: {matchLabels: {team: ops, app: manager}}}
            ---
            apiVersion: policy/v1
            kind: PodDisruptionBudget
            metadata: {name: foreign, namespace: elsewhere}
            spec: {selector: {matchLabels: {app: manager, team: ops}}}
            ---
            apiVersion: policy/v1
            kind: PodDisruptionBudget
            metadata: {name: partial, namespace: operators}
            spec: {selector: {matchLabels: {team: ops}}}
            """, "demo").Resources.CategorizeByFunction();

        Assert.Equal(["controller-manager-prod", "matching"], resources["manager"].Select(r => r.Name));
        Assert.Equal(["foreign", "partial"], resources["extras"].Select(r => r.Name));
    }

    [Theory]
    [InlineData("apps/v1", "StatefulSet", "ops")]
    [InlineData("apps/v1", "DaemonSet", null)]
    [InlineData("apps/v1", "ReplicaSet", null)]
    [InlineData("v1", "ReplicationController", null)]
    [InlineData("batch/v1", "Job", null)]
    [InlineData("batch/v1", "CronJob", null)]
    [InlineData("v1", "Pod", null)]
    [InlineData("example.org/v1", "Deployment", null)]
    public void TopologySpreadSelectorLabelsMatchKustomizeByWorkload(string apiVersion, string kind, string? team)
    {
        var fs = Overlay("""
            resources: [workload.yaml]
            commonLabels: {team: ops}
            """);
        const string podSpec = "{topologySpreadConstraints: [{labelSelector: {matchLabels: {app: demo}}}]}";
        var template = "{template: {spec: " + podSpec + "}}";
        var spec = kind switch
        {
            "Pod" => podSpec,
            "CronJob" => "{jobTemplate: {spec: " + template + "}}",
            _ => template
        };
        fs.WriteAllText(Root + "workload.yaml", $"""
            apiVersion: {apiVersion}
            kind: {kind}
            metadata:
              name: demo
            spec: {spec}
            """);

        var bundled = Build(fs);
        CompareToKustomize(fs, bundled);
        var pod = PodSpecReferences.GetPodSpec(Assert.Single(bundled))!;
        var spread = Assert.Single(pod["topologySpreadConstraints"]!.AsArray())!;
        var labels = spread["labelSelector"]!["matchLabels"]!;
        Assert.Equal("demo", labels["app"]!.ToString());
        Assert.Equal(team, labels["team"]?.ToString());
    }

    [Fact]
    public void HelmChartRendersWithComponentsGeneratorsAndReplicas()
    {
        var fs = FullOverlay();
        var edit = new HelmV2AlphaPlugin().GetEditSubcommand();
        edit.InjectConfig(new ConfigV3 { ProjectName = "demo", Domain = "example.io" });
        edit.Scaffold(fs);
        Assert.True(fs.FileExists("dist/chart/Chart.yaml"));
        Assert.Contains("replicas: 4", fs.ReadAllText("dist/chart/values.yaml"));
        Assert.Contains("demo-settings-prod-c6t9c5tb86", fs.ReadAllText("dist/install.yaml"));
        if (Environment.GetEnvironmentVariable("CUBEBUILDER_HELM") is not { Length: > 0 } helm) return;
        WithDirectory(fs, "dist", directory =>
        {
            var runner = DefaultExternalProcessRunner.Instance;
            var lint = runner.Run(helm, "", ["lint", "dist/chart"], directory);
            Assert.True(lint.Succeeded, lint.StandardError + lint.StandardOutput);
            var render = runner.Run(helm, "", ["template", "release", "dist/chart"], directory);
            Assert.True(render.Succeeded, render.StandardError);
            var result = UnstructuredObject.FromYamlDocuments(render.StandardOutput);
            Assert.Equal(4, Assert.Single(result, r => r.Kind == "Deployment").GetNestedInt64("spec", "replicas"));
            var map = Assert.Single(result, r => r.Kind == "ConfigMap");
            Assert.EndsWith("-c6t9c5tb86", map.Name);
        });
    }

    [Fact]
    public void GeneratorInputsAndHashesMatchKustomize()
    {
        var fs = Overlay("""
            namePrefix: p-
            nameSuffix: -s
            generatorOptions:
              immutable: true
              labels: {scope: global, team: test}
              annotations: {team: admin}
            configMapGenerator:
            - name: settings
              literals: [A=foo, B=123]
              options: {labels: {scope: local}, immutable: false, disableNameSuffixHash: false}
            - name: files
              files: [bin, renamed=sample.txt]
              env: settings.env
              literals: ["L='foo=bar'"]
            secretGenerator:
            - name: sec
              literals: [token=abc]
            - name: tls
              type: example/tls
              files: [bin]
            """);
        fs.WriteAllBytes(Root + "bin", [255, 128]);
        fs.WriteAllText(Root + "sample.txt", "abc<&>世界\n");
        fs.WriteAllText(Root + "settings.env", "  # hello\n\n EMPTY=\n FOO=\"one\"\nBARE\n");
        var result = Build(fs);
        var settings = Assert.Single(result, r => r.Name == "p-settings-s-c6t9c5tb86");
        Assert.Equal("local", settings.Labels["scope"]);
        Assert.True(settings.GetNestedBool("immutable"));
        var files = Assert.Single(result, r => r.Name == "p-files-s-f2m227gcb5");
        Assert.Equal("\"one\"", files.GetNestedString("data", "FOO"));
        Assert.Equal("", files.GetNestedString("data", "BARE"));
        Assert.Equal("foo=bar", files.GetNestedString("data", "L"));
        Assert.Equal("/4A=", files.GetNestedString("binaryData", "bin"));
        Assert.Equal("abc<&>世界\n", files.GetNestedString("data", "renamed"));
        var tls = Assert.Single(result, r => r.Name == "p-tls-s-8t9289b6f9");
        Assert.Equal("/4A=", tls.GetNestedString("data", "bin"));
        Assert.Equal("example/tls", tls.GetNestedString("type"));
        Assert.Equal("Opaque", result.Single(r => r.Name == "p-sec-s-dbdgd77ct8").GetNestedString("type"));
        CompareToKustomize(fs, result);
    }

    private static void WithLocalKustomizeStub(IFileSystem fs, Action<OsFileSystem> check)
    {
        WithDirectory(fs, "config", directory =>
        {
            var disk = new OsFileSystem(directory, confineToBasePath: true);
            var tool = OperatingSystem.IsWindows() ? "bin/kustomize.exe" : "bin/kustomize";
            disk.WriteAllText(tool, "");
            disk.SetExecutable(tool);
            check(disk);
        });
    }

    [Theory]
    [InlineData("")]
    [InlineData("apiVersion: \"\"\n")]
    public void ComponentAcceptsOmittedOrEmptyApiVersion(string version)
    {
        var fs = Overlay("resources: [item.yaml]\ncomponents: [../extra]");
        fs.WriteAllText(Root + "item.yaml", "apiVersion: v1\nkind: Service\nmetadata: {name: app}");
        fs.WriteAllText("config/extra/kustomization.yaml", version + "kind: Component\nnamePrefix: pre-");
        var result = Build(fs);
        Assert.Equal("pre-app", Assert.Single(result).Name);
        CompareToKustomize(fs, result);
        WithLocalKustomizeStub(fs, disk =>
        {
            var runner = new DelegateExternalProcessRunner((_, _, _, _) => new ExternalProcessResult(0, "validated", ""));
            Assert.Equal("validated", KustomizeManifestBundler.Build(disk, processRunner: runner));
        });
    }

    [Theory]
    [InlineData("kind: Component")]
    [InlineData(Component)]
    public void ComponentWithOnlyTypeMetadataIsEmpty(string definition)
    {
        var fs = Overlay("components: [../extra]");
        fs.WriteAllText("config/extra/kustomization.yaml", definition);
        AssertBuildFails(fs, "kustomization.yaml is empty");
    }

    [Theory]
    [InlineData("resources", Component)]
    [InlineData("bases", Component)]
    [InlineData("components", "kind: Kustomization")]
    [InlineData("components", "apiVersion: kustomize.config.k8s.io/v1beta1\nkind: Component")]
    public void InvalidComponentPlacementFailsBeforeExternalBuild(string field, string definition)
    {
        var fs = Overlay(field + ": [../extra]");
        fs.WriteAllText("config/extra/kustomization.yaml", definition + "\nnamePrefix: pre-");
        Assert.Contains("Component", Assert.Throws<InvalidOperationException>(() => Build(fs)).Message);
        WithLocalKustomizeStub(fs, disk =>
        {
            var runner = new DelegateExternalProcessRunner((_, _, _, _) => throw new Exception("Unexpected process"));
            Assert.Throws<InvalidOperationException>(() => KustomizeManifestBundler.Build(disk, processRunner: runner));
        });
    }

    [Theory]
    [InlineData("components: [../extra]")]
    [InlineData("resources: [../default]")]
    public void ComponentCyclesFail(string child)
    {
        var fs = Overlay("components: [../extra]");
        fs.WriteAllText("config/extra/kustomization.yaml", Component + child);
        Assert.Contains("Cyclic", Assert.Throws<InvalidOperationException>(() => Build(fs)).Message);
    }

    [Fact]
    public void SharedComponentInIndependentBranchesRewritesLocalPodReferences()
    {
        var fs = Overlay("resources: [../a, ../b]");
        foreach (var branch in new[] { "a", "b" })
            fs.WriteAllText($"config/{branch}/kustomization.yaml", $"namePrefix: {branch}-\ncomponents: [../extra]");
        fs.WriteAllText("config/extra/kustomization.yaml", Component + """
            resources: [pod.yaml]
            configMapGenerator: [{name: settings, literals: [A=foo, B=123]}]
            """);
        fs.WriteAllText("config/extra/pod.yaml", """
            apiVersion: v1
            kind: Pod
            metadata: {name: app}
            spec:
              containers:
              - name: app
                envFrom: [{configMapRef: {name: settings}}]
            """);
        var result = Build(fs);
        Assert.Equal(4, result.Count);
        foreach (var pod in result.Where(r => r.Kind == "Pod"))
            Assert.Equal($"{pod.Name[0]}-settings-c6t9c5tb86",
                pod.Content["spec"]!["containers"]![0]!["envFrom"]![0]!["configMapRef"]!["name"]!.ToString());
        CompareToKustomize(fs, result);
    }

    [Fact]
    public void MergeAndReplacePreserveIdentityAndMetadata()
    {
        var fs = Overlay("""
            resources: [../base]
            generatorOptions: {disableNameSuffixHash: true, labels: {owner: ops}}
            configMapGenerator:
            - name: cfg
              behavior: merge
              literals: [new=added, shared=overridden]
              options: {disableNameSuffixHash: false, annotations: {added: here}}
            secretGenerator:
            - name: token
              behavior: replace
              literals: [new=value]
            """);
        fs.WriteAllText("config/base/kustomization.yaml", """
            namePrefix: base-
            configMapGenerator:
            - name: cfg
              behavior: create
              literals: [kept=old, shared=old]
              options: {annotations: {prev: here}}
            secretGenerator:
            - name: token
              literals: [old=removed]
              options: {labels: {prior: present}}
            """);
        var result = Build(fs);
        var map = Assert.Single(result, r => r.Name == "base-cfg");
        Assert.Equal("old", map.GetNestedString("data", "kept"));
        Assert.Equal("overridden", map.GetNestedString("data", "shared"));
        Assert.Equal("added", map.GetNestedString("data", "new"));
        Assert.Equal("here", map.Annotations["prev"]);
        Assert.Equal("here", map.Annotations["added"]);
        var secret = Assert.Single(result, r => r.Name == "base-token");
        Assert.Null(secret.GetNestedString("data", "old"));
        Assert.Equal("dmFsdWU=", secret.GetNestedString("data", "new"));
        Assert.Equal("present", secret.Labels["prior"]);
        Assert.Equal("ops", secret.Labels["owner"]);
        CompareToKustomize(fs, result);
    }

    [Fact]
    public void LoadedResourcesCanBeReplacedOrMerged()
    {
        var fs = Overlay("""
            resources: [loaded.yaml]
            configMapGenerator:
            - {name: cfg, behavior: replace, literals: [A=foo, B=123]}
            secretGenerator:
            - {name: sec, behavior: merge, literals: [token=abc]}
            """);
        fs.WriteAllText(Root + "loaded.yaml", """
            apiVersion: v1
            kind: ConfigMap
            metadata: {name: cfg}
            data: {gone: old}
            ---
            apiVersion: v1
            kind: Secret
            metadata: {name: sec}
            data: {old: Zm9v}
            """);
        var result = Build(fs);
        Assert.Null(result.Single(r => r.Name == "cfg").GetNestedString("data", "gone"));
        Assert.Equal("Zm9v", result.Single(r => r.Kind == "Secret").GetNestedString("data", "old"));
        CompareToKustomize(fs, result);
    }

    [Theory]
    [InlineData("configMapGenerator: [{name: cfg}, {name: cfg}]")]
    [InlineData("secretGenerator: [{name: sec, behavior: merge}]")]
    [InlineData("configMapGenerator: [{name: cfg, behavior: replace}]")]
    [InlineData("secretGenerator: [{name: sec, literals: [a=1, a=2]}]")]
    [InlineData("configMapGenerator: [{name: cfg, literals: [invalid]}]")]
    [InlineData("secretGenerator: [{name: sec, behavior: unexpected}]")]
    public void InvalidGeneratorsFail(string kust) =>
        Assert.Throws<InvalidOperationException>(() => Build(Overlay(kust)));

    [Theory]
    [InlineData("Pod", "spec")]
    [InlineData("CronJob", "spec.jobTemplate.spec.template.spec")]
    [InlineData("Deployment", "spec.template.spec")]
    public void PodReferencesResolveAfterNameAndHashTransformers(string kind, string path)
    {
        var fs = Overlay("""
            resources: [workload.yaml]
            namePrefix: pre-
            nameSuffix: -end
            configMapGenerator: [{name: cfg, literals: [A=foo, B=123]}]
            secretGenerator: [{name: sec, literals: [token=abc]}]
            """);
        var version = kind switch { "Pod" => "v1", "CronJob" => "batch/v1", _ => "apps/v1" };
        var workload = new UnstructuredObject { ApiVersion = version, Kind = kind, Name = "app" };
        var pod = UnstructuredObject.FromYaml("""
            imagePullSecrets: [{name: sec}]
            volumes:
            - secret: {secretName: sec}
            - projected:
                sources:
                - configMap: {name: cfg}
                - secret: {name: sec}
            containers:
            - name: main
              envFrom: [{secretRef: {name: sec}}]
            initContainers:
            - name: init
              env: [{valueFrom: {configMapKeyRef: {name: cfg, key: A}}}]
            ephemeralContainers:
            - name: debug
              envFrom: [{configMapRef: {name: cfg}}]
            """);
        workload.SetNestedValue(pod.Content, path.Split('.'));
        fs.WriteAllText(Root + "workload.yaml", workload.ToYaml());
        var result = Build(fs);
        var spec = result.Single(r => r.Kind == kind).GetNestedObject(path.Split('.'))!;
        const string config = "pre-cfg-end-c6t9c5tb86";
        const string secret = "pre-sec-end-dbdgd77ct8";
        Assert.Equal(secret, spec["imagePullSecrets"]![0]!["name"]!.ToString());
        Assert.Equal(secret, spec["volumes"]![0]!["secret"]!["secretName"]!.ToString());
        Assert.Equal(config, spec["volumes"]![1]!["projected"]!["sources"]![0]!["configMap"]!["name"]!.ToString());
        Assert.Equal(secret, spec["containers"]![0]!["envFrom"]![0]!["secretRef"]!["name"]!.ToString());
        Assert.Equal(config, spec["initContainers"]![0]!["env"]![0]!["valueFrom"]!["configMapKeyRef"]!["name"]!.ToString());
        Assert.Equal(config, spec["ephemeralContainers"]![0]!["envFrom"]![0]!["configMapRef"]!["name"]!.ToString());
    }

    [Fact]
    public void ExternalObjectAndInlineReplacementsPreserveStructuredFields()
    {
        var fs = Overlay("""
            resources: [input.yaml]
            replacements:
            - path: replacement.yaml
            - source: {kind: Example, fieldPath: spec.items}
              targets:
              - select: {kind: Example}
                fieldPaths: [spec.copy]
                options: {create: true}
            - source: {kind: Example, fieldPath: spec.number}
              targets:
              - select: {kind: Example}
                fieldPaths: [spec.count]
            - source: {kind: Example, fieldPath: spec.text}
              targets:
              - select: {kind: Example}
                fieldPaths: ['spec.items.[name=main].route']
                options: {delimiter: ":", index: -2}
            """);
        fs.WriteAllText(Root + "input.yaml", """
            apiVersion: example.io/v1
            kind: Example
            metadata: {name: original}
            spec:
              text: replaced
              items: [{name: main, route: "a:b:c"}, {name: side, route: "x:y:z"}]
              number: 42
              count: 0
              settings: {enabled: true}
              target: {}
            """);
        fs.WriteAllText(Root + "replacement.yaml", """
            source: {kind: Example, fieldPath: spec.settings}
            targets:
            - select: {kind: Example}
              fieldPaths: [spec.target]
            """);
        var result = Build(fs);
        var obj = Assert.Single(result);
        Assert.True(obj.GetNestedBool("spec", "target", "enabled"));
        Assert.Equal(42, obj.GetNestedInt64("spec", "count"));
        Assert.Equal("replaced:a:b:c", obj.Content["spec"]!["items"]![0]!["route"]!.ToString());
        Assert.Equal("x:y:z", obj.Content["spec"]!["items"]![1]!["route"]!.ToString());
        Assert.Equal("a:b:c", obj.Content["spec"]!["copy"]![0]!["route"]!.ToString());
        CompareToKustomize(fs, result);
    }

    [Theory]
    [InlineData("text", -1, "options.index -1 is out of bounds for value a:b:c")]
    [InlineData("text", 3, "options.index 3 is out of bounds for value a:b:c")]
    [InlineData("settings", 0, "delimiter option can only be used with scalar nodes")]
    [InlineData("items", 0, "delimiter option can only be used with scalar nodes")]
    public void InvalidDelimitedReplacementSourceFails(string field, int index, string message)
    {
        var fs = Overlay($$"""
            resources: [input.yaml]
            replacements:
            - source:
                kind: Example
                fieldPath: spec.{{field}}
                options: {delimiter: ":", index: {{index}} }
              targets:
              - select: {kind: Example}
                fieldPaths: [spec.text]
            """);
        fs.WriteAllText(Root + "input.yaml", """
            apiVersion: example.io/v1
            kind: Example
            metadata: {name: example}
            spec: {text: "a:b:c", settings: {enabled: true}, items: [one, two]}
            """);
        AssertBuildFails(fs, message);
    }

    [Fact]
    public void CustomVarPathsAndDefaultEscapingAreAppliedOnce()
    {
        var fs = Overlay("""
            resources: [pod.yaml]
            namePrefix: prefix-
            configurations: [custom.yaml]
            vars: [{name: APP, objref: {kind: Pod, apiVersion: v1, name: app}}]
            """);
        fs.WriteAllText(Root + "custom.yaml", """
            varReference:
            - path: metadata/annotations
            - {kind: Pod, path: spec/custom}
            """);
        fs.WriteAllText(Root + "pod.yaml", """
            apiVersion: v1
            kind: Pod
            metadata: {name: app, annotations: {message: "$(APP) $$(APP) $(UNKNOWN)"}}
            spec:
              custom: "$(APP)"
              untouched: "$(APP)"
              containers:
              - name: worker
                command: ["$(APP)"]
                args: ["$$(APP)"]
                env: [{name: NAME, value: "$(APP)"}]
            """);
        var pod = Assert.Single(Build(fs));
        Assert.Equal("prefix-app $(APP) $(UNKNOWN)", pod.Annotations["message"]);
        Assert.Equal("prefix-app", pod.GetNestedString("spec", "custom"));
        Assert.Equal("$(APP)", pod.GetNestedString("spec", "untouched"));
        var worker = pod.Content["spec"]!["containers"]![0]!;
        Assert.Equal("prefix-app", worker["command"]![0]!.ToString());
        Assert.Equal("$(APP)", worker["args"]![0]!.ToString());
        Assert.Equal("prefix-app", worker["env"]![0]!["value"]!.ToString());
    }

    [Fact]
    public void SortAndBuildMetadataMatchKustomize()
    {
        var fs = Overlay("""
            resources: [../base]
            buildMetadata: [originAnnotations, transformerAnnotations, managedByLabel]
            namePrefix: pre-
            configMapGenerator: [{name: settings}]
            sortOptions:
              order: legacy
              legacySortOptions: {orderFirst: [ConfigMap], orderLast: [Secret]}
            """);
        fs.WriteAllText("config/base/kustomization.yaml", "resources: [secret.yaml]\nnameSuffix: -base");
        fs.WriteAllText("config/base/secret.yaml", "apiVersion: v1\nkind: Secret\nmetadata: {name: token}");
        var result = Build(fs);
        Assert.Equal("ConfigMap", result[0].Kind);
        Assert.Equal("path: ../base/secret.yaml\n", result[1].Annotations["config.kubernetes.io/origin"]);
        Assert.Contains("PrefixTransformer", result[1].Annotations["alpha.config.kubernetes.io/transformations"]);
        Assert.Equal("kustomize-v5.8.1", result[0].Labels["app.kubernetes.io/managed-by"]);
        CompareToKustomize(fs, result);
    }

    [Fact]
    public void NamespaceDoesNotLeakIntoClusterResources()
    {
        var fs = Overlay("resources: [objects.yaml]\nnamespace: team");
        string[] kinds = ["ValidatingAdmissionPolicy", "ValidatingAdmissionPolicyBinding", "MutatingAdmissionPolicy",
            "MutatingAdmissionPolicyBinding", "FlowSchema", "PriorityLevelConfiguration", "VolumeAttachment",
            "VolumeAttributesClass", "DeviceClass", "DeviceTaintRule", "ResourceSlice", "IPAddress", "ServiceCIDR",
            "ClusterTrustBundle", "StorageVersion", "StorageVersionMigration", "APIGroupDiscovery"];
        fs.WriteAllText(Root + "objects.yaml", string.Join("\n---\n", kinds.Select(kind =>
            $"apiVersion: test.io/v1\nkind: {kind}\nmetadata: {{name: test}}")));
        Assert.All(Build(fs), r => Assert.Null(r.Content["metadata"]!["namespace"]));
    }

    [Fact]
    public void LongBinaryDataUsesUpstreamLineWrappingBeforeHashing()
    {
        var fs = Overlay("""
            configMapGenerator: [{name: cfg, files: [payload]}]
            secretGenerator: [{name: sec, files: [key=payload]}]
            """);
        var bytes = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        fs.WriteAllBytes(Root + "payload", bytes);
        var result = Build(fs);
        var data = result.Single(r => r.Kind == "Secret").GetNestedString("data", "key")!;
        Assert.Equal(data, result.Single(r => r.Kind == "ConfigMap").GetNestedString("binaryData", "payload"));
        Assert.Equal(70, data.IndexOf('\n'));
        Assert.Equal(bytes, Convert.FromBase64String(data));
        CompareToKustomize(fs, result);
    }

    [Fact]
    public void ComponentsSeeEarlierGeneratorsAndEachOthersAffixes()
    {
        var fs = Overlay("""
            components: [../first, ../second]
            nameSuffix: -root
            configMapGenerator: [{name: settings, literals: [A=foo]}]
            """);
        fs.WriteAllText("config/first/kustomization.yaml", Component + """
            namePrefix: first-
            labels: [{pairs: {origin: first}}]
            secretGenerator: [{name: sec, literals: [token=abc]}]
            """);
        fs.WriteAllText("config/second/kustomization.yaml", Component + """
            nameSuffix: -second
            patches:
            - target: {name: first-settings, labelSelector: origin=first}
              patch: |-
                - op: add
                  path: /data/B
                  value: "123"
            """);
        var result = Build(fs);
        Assert.Contains(result, r => r.Name == "first-settings-second-root-c6t9c5tb86");
        Assert.Contains(result, r => r.Name == "first-sec-second-root-dbdgd77ct8");
        CompareToKustomize(fs, result);
    }

    [Fact]
    public void RepeatingComponentWithSameResourceFails()
    {
        var fs = Overlay("components: [../extra, ../extra]");
        fs.WriteAllText("config/extra/kustomization.yaml", Component + "resources: [item.yaml]");
        fs.WriteAllText("config/extra/item.yaml", "apiVersion: v1\nkind: Service\nmetadata: {name: app}");
        Assert.Contains("Duplicate", Assert.Throws<InvalidOperationException>(() => Build(fs)).Message);
    }

    [Theory]
    [InlineData("Deployment", "apps/v1", "app")]
    [InlineData("StatefulSet", "apps/v1", "pre-app")]
    [InlineData("ReplicaSet", "apps/v1", "app")]
    [InlineData("ReplicationController", "v1", "pre-app")]
    public void ReplicasSelectOriginalOrCurrentName(string kind, string version, string target)
    {
        var fs = Overlay($"resources: [items.yaml]\nnamePrefix: pre-\nreplicas: [{{name: {target}, count: 0}}]");
        fs.WriteAllText(Root + "items.yaml",
            $"apiVersion: {version}\nkind: {kind}\nmetadata: {{name: app}}\n---\napiVersion: v1\nkind: Service\nmetadata: {{name: app}}");
        var result = Build(fs);
        Assert.Equal(0, result.Single(r => r.Kind == kind).GetNestedInt64("spec", "replicas"));
        Assert.Null(result.Single(r => r.Kind == "Service").GetNestedInt64("spec", "replicas"));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("service-only")]
    public void EachReplicaEntryRequiresAMatchingWorkload(string target)
    {
        var fs = Overlay($$"""
            resources: [items.yaml]
            replicas:
            - {name: app, count: 3}
            - {name: {{target}}, count: 2}
            """);
        fs.WriteAllText(Root + "items.yaml", """
            apiVersion: apps/v1
            kind: Deployment
            metadata: {name: app}
            ---
            apiVersion: v1
            kind: Service
            metadata: {name: service-only}
            """);
        AssertBuildFails(fs, $"resource with name {target} does not match a config");
    }

    [Fact]
    public void CustomNameReferencesMatchBothGvksAndTraverseLists()
    {
        var fs = Overlay("""
            resources: [widgets.yaml]
            configurations: [fields.yaml]
            namePrefix: pre-
            namespace: team
            """);
        fs.WriteAllText(Root + "fields.yaml", """
            nameReference:
            - group: example.io
              version: v1
              kind: Backend
              fieldSpecs:
              - {group: example.io, version: v2, kind: Frontend, path: "spec/targets[]/backend"}
              - {kind: Frontend, path: spec/absent/name, create: true}
            """);
        fs.WriteAllText(Root + "widgets.yaml", """
            apiVersion: example.io/v1
            kind: Backend
            metadata: {name: db}
            ---
            apiVersion: example.io/v2
            kind: Frontend
            metadata: {name: web}
            spec:
              targets:
              - backend: db
              - backend: external
              - backend: {name: db, namespace: default}
              - backend: {name: db, namespace: unrelated}
            ---
            apiVersion: other.io/v2
            kind: Frontend
            metadata: {name: other}
            spec: {targets: [{backend: db}]}
            """);
        var result = Build(fs);
        var web = result.Single(r => r.Name == "pre-web").Content["spec"]!;
        Assert.Equal("pre-db", web["targets"]![0]!["backend"]!.ToString());
        Assert.Equal("external", web["targets"]![1]!["backend"]!.ToString());
        var originalDefault = web["targets"]![2]!["backend"]!;
        Assert.Equal("pre-db", originalDefault["name"]!.ToString());
        Assert.Equal("team", originalDefault["namespace"]!.ToString());
        var unrelated = web["targets"]![3]!["backend"]!;
        Assert.Equal("db", unrelated["name"]!.ToString());
        Assert.Equal("unrelated", unrelated["namespace"]!.ToString());
        Assert.Null(web["absent"]);
        Assert.Equal("db", result.Single(r => r.Name == "pre-other").Content["spec"]!["targets"]![0]!["backend"]!.ToString());
        CompareToKustomize(fs, result);
    }

    [Fact]
    public void IngressServiceAccountAndAutoscalerReferencesUseFinalNames()
    {
        var fs = Overlay("""
            resources: [items.yaml]
            namePrefix: p-
            secretGenerator: [{name: sec, literals: [token=abc]}]
            """);
        fs.WriteAllText(Root + "items.yaml", """
            apiVersion: apps/v1
            kind: Deployment
            metadata: {name: app}
            ---
            apiVersion: autoscaling/v2
            kind: HorizontalPodAutoscaler
            metadata: {name: autoscale}
            spec: {scaleTargetRef: {apiVersion: apps/v1, kind: Deployment, name: app}}
            ---
            apiVersion: v1
            kind: ServiceAccount
            metadata: {name: account}
            imagePullSecrets: [{name: sec}]
            ---
            apiVersion: v1
            kind: Service
            metadata: {name: web}
            ---
            apiVersion: networking.k8s.io/v1
            kind: Ingress
            metadata: {name: ingress}
            spec:
              tls: [{secretName: sec}]
              defaultBackend: {service: {name: web}}
              rules: [{http: {paths: [{backend: {service: {name: web}}}]}}]
            """);
        var result = Build(fs);
        Assert.Equal("p-app", result.Single(r => r.Kind == "HorizontalPodAutoscaler").GetNestedString("spec", "scaleTargetRef", "name"));
        Assert.Equal("p-sec-dbdgd77ct8", result.Single(r => r.Kind == "ServiceAccount").Content["imagePullSecrets"]![0]!["name"]!.ToString());
        var ingress = result.Single(r => r.Kind == "Ingress");
        Assert.Equal("p-web", ingress.GetNestedString("spec", "defaultBackend", "service", "name"));
        Assert.Equal("p-sec-dbdgd77ct8", ingress.Content["spec"]!["tls"]![0]!["secretName"]!.ToString());
        CompareToKustomize(fs, result);
    }

    [Theory]
    [InlineData("configMapGenerator: [{name: map, files: [key=plugin.yaml]}]", "ConfigMap", "kind: Plugin")]
    [InlineData("secretGenerator: [{name: sec, literals: [key=value]}]", "Secret", "dmFsdWU=")]
    public void StandaloneGeneratorsBuildWithoutExternalTools(string directive, string kind, string expected)
    {
        var fs = Overlay(directive);
        fs.WriteAllText(Root + "plugin.yaml", "kind: Plugin");
        var result = Assert.Single(UnstructuredObject.FromYamlDocuments(KustomizeManifestBundler.Build(fs)));
        Assert.Equal(kind, result.Kind);
        Assert.Equal(expected, result.GetNestedString("data", "key"));
    }
}
