using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Cubebuilder.Cli;
using KubeMachinery.FileSystem;
using KubeMachinery.Schema;
using Xunit;

namespace Cubebuilder.Tests;

public sealed partial class EndToEndOperatorTests
{
    private sealed record AdmissionTarget(string Group, string Version, string Kind, string Plural)
    {
        public string Path(string action) => $"/{action}-{Group.Replace('.', '-')}-{Version}-{Kind.ToLowerInvariant()}";
    }

    private static readonly AdmissionTarget[] Targets =
    [
        new("ops.example.io", "v1", "RolloutGuard", "rolloutguards"),
        new("resource.k8s.io", "v1", "ResourceClaim", "resourceclaims"),
        new("networking.k8s.io", "v1beta1", "Ingress", "ingresses")
    ];

    [Fact]
    public async Task WebhookHa_NativeManagers_ServeMutualTlsAdmissionThroughoutRollingUpgrade()
    {
        var directory = Directory.CreateDirectory(Path.Combine(_feed.TempRoot, "ha-operator")).FullName;
        try
        {
            ScaffoldHaOperator(directory);
            var env = _feed.CreateBuildEnvironment();
            BuildOperatorSolution(directory, "HaOperator", env);
            RunGeneratedTests(directory, "HaOperator", Targets.Select(t => t.Kind).ToArray(), null,
                Targets.SelectMany(t => new[]
                {
                    $".{t.Kind}WebhookTests.DefaultAsync_AppliesDefaults",
                    $".{t.Kind}WebhookTests.ValidateCreateAsync_ValidObject_AllowsCreation"
                }).ToArray());
            var binary = PublishNative("HaOperator.csproj", "HaOperator", directory, Path.Combine(directory, "bin", "publish"), env);
            var help = RunProcessOrThrow(binary, ["--help"], directory, 10).Stdout;
            Assert.Contains("--webhook-client-ca-name", help);
            Assert.Contains("--webhook-drain-delay", help);
            RunProcessOrThrow(binary, ["--webhook-drain-delay=-1s"], directory, 10, expectedExitCode: 2);
            await VerifyRolloutAsync(directory, binary);
        }
        finally
        {
            TryDeleteDirectory(directory);
        }
    }

    private void ScaffoldHaOperator(string directory)
    {
        _feed.WriteNuGetConfig(directory);
        var fs = new OsFileSystem(directory);
        var errors = new StringWriter();
        var cli = CubebuilderCli.CreateDefault(fs, new StringWriter(), errors, discoverExternalPlugins: false);
        void Run(params string[] args) => Assert.True(cli.Run(args) == 0, errors.ToString());
        Run("init", "--domain", "example.io", "--repo", "example.io/ha-operator", "--project-name", "ha-operator");
        foreach (var target in Targets)
        {
            var local = target.Kind == "RolloutGuard";
            string[] gvk = ["--group", local ? "ops" : target.Group, "--version", target.Version, "--kind", target.Kind];
            Run(["create", "api", .. gvk, local ? "--resource" : "--resource=false", "--controller"]);
            Run(["create", "webhook", .. gvk, "--defaulting", "--programmatic-validation"]);
        }

        var program = fs.ReadAllText("Program.cs");
        Assert.DoesNotContain("scheme.AddKnownType<", program);
        var context = fs.ReadAllText("Serialization/OperatorJsonContext.cs");
        foreach (var (kind, type) in new[]
        {
            ("ResourceClaim", "k8s.Models.Resourcev1ResourceClaim"),
            ("Ingress", "KubeMachinery.Models.Builtins.Networking.V1beta1.Ingress")
        })
        {
            Assert.DoesNotContain(kind, context);
            Assert.Contains(kind + "Reconciler", program);
            Assert.Contains(kind + "Webhook", program);
            Assert.Contains($" = {type};", fs.ReadAllText($"Controllers/{kind}Reconciler.cs"));
            Assert.Contains($" = {type};", fs.ReadAllText($"Webhooks/{(kind == "Ingress" ? "V1beta1" : "V1")}/{kind}Webhook.cs"));
        }

        // Hold one real admission inside the handler across SIGTERM, independently of worker timing.
        const string handler = "Webhooks/V1/RolloutGuardWebhook.cs";
        fs.WriteAllText(handler, fs.ReadAllText(handler).Replace("// TODO(user): fill in your defaulting logic.", """
            if (obj.Metadata?.Name == "in-flight") return HoldAsync(cancellationToken);
                    static async Task HoldAsync(CancellationToken token)
                    {
                        File.WriteAllText("entered", "");
                        while (!File.Exists("release")) await Task.Delay(10, token);
                    }
            """, StringComparison.Ordinal));

        // create webhook already enables the WEBHOOK and CERTMANAGER sections.
        const string overlay = "config/default/kustomization.yaml";
        var defaults = fs.ReadAllText(overlay);
        Assert.Contains("\n- ../webhook", defaults);
        Assert.Contains("\n- ../certmanager", defaults);
        fs.WriteAllText(overlay, defaults.Replace("#components:", "components:", StringComparison.Ordinal)
            .Replace("#- ../components/webhook-ha", "- ../components/webhook-ha", StringComparison.Ordinal));
        MakeManifests(directory);
        var role = Assert.Single(UnstructuredObject.FromYamlDocuments(fs.ReadAllText("config/rbac/role.yaml")),
            item => item.Kind == "ClusterRole");
        var webhooks = UnstructuredObject.FromYamlDocuments(fs.ReadAllText("config/webhook/manifests.yaml"));
        foreach (var target in Targets)
        {
            Assert.True(HasRbacRule(role.GetNestedArray("rules")!, target.Group, target.Plural));
            foreach (var (kind, action) in new[] { ("Mutating", "mutate"), ("Validating", "validate") })
            {
                var config = Assert.Single(webhooks, item => item.Kind == kind + "WebhookConfiguration");
                var name = $"{action[0]}{target.Kind.ToLowerInvariant()}-{target.Version}.{target.Group}";
                var entry = Assert.Single(config.GetNestedArray("webhooks")!.OfType<JsonObject>(), e => e["name"]!.ToString() == name);
                AssertWebhookIdentity(entry, name, target.Path(action), target.Group, target.Version, target.Plural);
            }
        }
        Run("edit", "--plugins=helm/v2-alpha");
        VerifyHaManifests(fs, directory);
    }

    private static void VerifyHaManifests(OsFileSystem fs, string directory)
    {
        static string? OnPath(string tool) => Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator)
            .Select(folder => Path.Combine(folder, tool)).FirstOrDefault(File.Exists);
        var bundle = UnstructuredObject.FromYamlDocuments(fs.ReadAllText("dist/install.yaml"));
        AssertHaResources(bundle);
        if (OnPath("kustomize") is { } kustomize)
        {
            var yaml = RunProcessOrThrow(kustomize, ["build", "config/default"], directory, 30).Stdout;
            var expected = UnstructuredObject.FromYamlDocuments(yaml);
            Assert.Equal(expected.Count, bundle.Count);
            foreach (var obj in expected)
            {
                var match = Assert.Single(bundle, r => r.GroupVersionKind == obj.GroupVersionKind &&
                    r.Namespace == obj.Namespace && r.Name == obj.Name);
                Assert.True(JsonNode.DeepEquals(obj.Content, match.Content), $"Expected {obj.Content}\nActual {match.Content}");
            }
        }

        var values = fs.ReadAllText("dist/chart/values.yaml");
        Assert.Contains("replicas: 2", values);
        Assert.Contains("--webhook-drain-delay=5s", values);
        Assert.Contains("kind: PodDisruptionBudget", fs.ReadAllText("dist/chart/templates/manager/ha-operator-controller-manager-pdb.yaml"));
        var helm = Environment.GetEnvironmentVariable("CUBEBUILDER_HELM");
        if (string.IsNullOrWhiteSpace(helm)) helm = OnPath("helm");
        if (helm == null) return;
        RunProcessOrThrow(helm, ["lint", "dist/chart"], directory, 30);
        var rendered = RunProcessOrThrow(helm, ["template", "release", "dist/chart"], directory, 30);
        AssertHaResources(UnstructuredObject.FromYamlDocuments(rendered.Stdout));
        var disabled = RunProcessOrThrow(helm, ["template", "release", "dist/chart", "--set", "manager.enabled=false"], directory, 30);
        Assert.DoesNotContain(UnstructuredObject.FromYamlDocuments(disabled.Stdout), r => r.Kind is "Deployment" or "PodDisruptionBudget");
    }

    private static void AssertHaResources(List<UnstructuredObject> objects)
    {
        var deployment = Assert.Single(objects, r => r.Kind == "Deployment");
        Assert.Equal(2, deployment.GetNestedInt64("spec", "replicas"));
        Assert.Equal(5, deployment.GetNestedInt64("spec", "minReadySeconds"));
        Assert.Equal("RollingUpdate", deployment.GetNestedString("spec", "strategy", "type"));
        Assert.Equal(0, deployment.GetNestedInt64("spec", "strategy", "rollingUpdate", "maxUnavailable"));
        Assert.Equal(1, deployment.GetNestedInt64("spec", "strategy", "rollingUpdate", "maxSurge"));
        Assert.Equal(30, deployment.GetNestedInt64("spec", "template", "spec", "terminationGracePeriodSeconds"));
        var manager = Assert.Single(deployment.GetNestedArray("spec", "template", "spec", "containers")!,
            c => c!["name"]!.ToString() == "manager");
        Assert.Contains(manager!["args"]!.AsArray(), a => a!.ToString() == "--webhook-drain-delay=5s");
        var selector = deployment.GetNestedObject("spec", "selector", "matchLabels")!;
        Assert.NotEmpty(selector);
        Assert.True(JsonNode.DeepEquals(selector, deployment.GetNestedObject("spec", "template", "metadata", "labels")));
        var spread = Assert.Single(deployment.GetNestedArray("spec", "template", "spec", "topologySpreadConstraints")!)!;
        Assert.Equal("kubernetes.io/hostname", spread["topologyKey"]!.ToString());
        Assert.Equal("ScheduleAnyway", spread["whenUnsatisfiable"]!.ToString());
        Assert.True(JsonNode.DeepEquals(selector, spread["labelSelector"]!["matchLabels"]));
        var pdb = Assert.Single(objects, r => r.Kind == "PodDisruptionBudget");
        Assert.Equal("policy/v1", pdb.ApiVersion);
        Assert.Equal(deployment.Namespace, pdb.Namespace);
        Assert.Equal(1, pdb.GetNestedInt64("spec", "minAvailable"));
        Assert.True(JsonNode.DeepEquals(selector, pdb.GetNestedObject("spec", "selector", "matchLabels")));
    }

    private static X509Certificate2 IssueClient(string issuer, string? caFile)
    {
        using var rootKey = RSA.Create(2048);
        var root = new CertificateRequest($"CN={issuer}", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        root.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        root.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        var now = DateTimeOffset.UtcNow;
        using var ca = root.CreateSelfSigned(now.AddMinutes(-2), now.AddHours(2));
        if (caFile != null) File.WriteAllText(caFile, ca.ExportCertificatePem());
        using var key = RSA.Create(2048);
        var client = new CertificateRequest("CN=admission", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        client.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        client.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2")], false));
        using var signed = client.Create(ca, now.AddMinutes(-1), now.AddHours(1), RandomNumberGenerator.GetBytes(16));
        return signed.CopyWithPrivateKey(key);
    }

    private static HttpClient AdmissionClient(X509Certificate2? certificate)
    {
        var handler = new HttpClientHandler
        {
            UseProxy = false,
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        };
        if (certificate != null) handler.ClientCertificates.Add(certificate);
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
    }

    private static async Task AdmitAsync(HttpClient client, string url, AdmissionTarget target, string action,
        string name = "sample")
    {
        var request = new JsonObject
        {
            ["kind"] = new JsonObject { ["group"] = target.Group, ["version"] = target.Version, ["kind"] = target.Kind },
            ["resource"] = new JsonObject { ["group"] = target.Group, ["version"] = target.Version, ["resource"] = target.Plural },
            ["name"] = name, ["namespace"] = "default", ["operation"] = "CREATE",
            ["userInfo"] = new JsonObject { ["username"] = "tester" },
            ["object"] = new JsonObject
            {
                ["apiVersion"] = $"{target.Group}/{target.Version}", ["kind"] = target.Kind,
                ["metadata"] = new JsonObject { ["name"] = name, ["namespace"] = "default" },
                ["spec"] = new JsonObject()
            }
        };
        var response = await PostReviewAsync(client, url + target.Path(action), "admission.k8s.io/v1", "AdmissionReview", request);
        Assert.True(response["allowed"]?.GetValue<bool>(), response.ToJsonString());
    }

    private sealed class Replica : IDisposable
    {
        public Process Manager { get; }
        public string Probe { get; }
        public string Webhook { get; }
        public int Hits;
        private readonly Task<string> _stdout;
        private readonly Task<string> _stderr;

        public Replica(string directory, string binary, string kubeconfig, string certs, string delay)
        {
            using var probe = ReservePort();
            using var webhook = ReservePort();
            Probe = $"http://{probe.LocalEndpoint}";
            Webhook = $"https://{webhook.LocalEndpoint}";
            var info = StartInfo(binary, [
                $"--health-probe-bind-address={probe.LocalEndpoint}", "--metrics-bind-address=0",
                $"--webhook-port={((IPEndPoint)webhook.LocalEndpoint).Port}", $"--webhook-cert-path={certs}",
                "--webhook-client-ca-name=ca.crt", $"--webhook-drain-delay={delay}"
            ], directory, new() { ["KUBECONFIG"] = kubeconfig, ["NO_PROXY"] = "127.0.0.1", ["no_proxy"] = "127.0.0.1" });
            probe.Stop();
            webhook.Stop();
            Manager = Process.Start(info)!;
            _stdout = Manager.StandardOutput.ReadToEndAsync();
            _stderr = Manager.StandardError.ReadToEndAsync();
        }

        public async Task WaitReadyAsync(HttpClient client, HttpStatusCode expected, TimeSpan timeout)
        {
            using var deadline = new CancellationTokenSource(timeout);
            while (!Manager.HasExited)
            {
                try
                {
                    using var response = await client.GetAsync(Probe + "/readyz", deadline.Token);
                    if (response.StatusCode == expected) return;
                }
                catch (HttpRequestException) when (expected == HttpStatusCode.OK) { }
                await Task.Delay(10, deadline.Token);
            }
            throw new InvalidOperationException($"Manager exited before readyz returned {expected}\n{await _stdout}\n{await _stderr}");
        }

        public async Task AssertCleanExitAsync()
        {
            await Manager.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(Manager.ExitCode == 0, $"Manager exited {Manager.ExitCode}\n{await _stderr}");
        }

        public void Dispose()
        {
            StopProcess(Manager);
            Manager.Dispose();
        }
    }

    private async Task VerifyRolloutAsync(string directory, string binary)
    {
        var watches = new ConcurrentDictionary<string, bool>();
        await using var api = CreateApiServer(watches);
        await api.StartAsync();
        var kubeconfig = WriteKubeconfig(directory, api);
        var certs = Path.Combine(directory, "certs");
        WriteWebhookCertificate(certs);
        using var trusted = IssueClient("trusted", Path.Combine(certs, "ca.crt"));
        using var untrusted = IssueClient("untrusted", null);
        using var client = AdmissionClient(trusted);
        using var a = new Replica(directory, binary, kubeconfig, certs, "2s");
        await WaitForReplicaAsync(a);
        foreach (var cert in new X509Certificate2?[] { null, untrusted })
        {
            using var rejected = AdmissionClient(cert);
            await Assert.ThrowsAsync<HttpRequestException>(() => AdmitAsync(rejected, a.Webhook, Targets[0], "mutate"));
        }
        foreach (var target in Targets)
        {
            await AdmitAsync(client, a.Webhook, target, "mutate");
            await AdmitAsync(client, a.Webhook, target, "validate");
        }

        Replica[] endpoints = [a];
        var release = Path.Combine(directory, "release");
        Task held = Task.CompletedTask;
        using var stop = new CancellationTokenSource();
        var workers = Enumerable.Range(0, 8).Select(LoadAsync).ToArray();
        Replica? b = null;
        try
        {
            await UntilAsync(() => Volatile.Read(ref a.Hits) >= 30);
            watches.Clear();
            b = new Replica(directory, binary, kubeconfig, certs, "1s");
            await WaitForReplicaAsync(b);
            Volatile.Write(ref endpoints, [a, b]);
            held = AdmitAsync(client, a.Webhook, Targets[0], "mutate", "in-flight");
            await UntilAsync(() => File.Exists(Path.Combine(directory, "entered")));
            Assert.False(held.IsCompleted);
            var elapsed = Stopwatch.StartNew();
            SendSigTerm(a.Manager);
            var readinessTimeout = TimeSpan.FromSeconds(1);
            await a.WaitReadyAsync(client, HttpStatusCode.InternalServerError, readinessTimeout);
            var notReady = elapsed.Elapsed;
            Assert.True(notReady < readinessTimeout, $"A took {notReady} to drop readiness after SIGTERM.");
            using var health = await client.GetAsync(a.Probe + "/healthz");
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            var hitsAtDrain = Volatile.Read(ref a.Hits);
            await AdmitAsync(client, a.Webhook, Targets[1], "validate");
            await AdmitAsync(client, a.Webhook, Targets[0], "mutate");
            await AdmitAsync(client, a.Webhook, Targets[2], "validate");
            // Simulate stale endpoints after readiness drops and require real worker traffic before cutover.
            await UntilAsync(() => elapsed.Elapsed - notReady >= TimeSpan.FromMilliseconds(200) &&
                Volatile.Read(ref a.Hits) > hitsAtDrain && Volatile.Read(ref b.Hits) > 0, TimeSpan.FromSeconds(1));
            Volatile.Write(ref endpoints, [b]);
            var duringLag = Volatile.Read(ref a.Hits) - hitsAtDrain;
            Assert.False(a.Manager.HasExited);
            Assert.False(held.IsCompleted);
            File.WriteAllText(release, "ok");
            await held;
            await a.AssertCleanExitAsync();
            var drained = elapsed.Elapsed;
            Assert.True(drained >= TimeSpan.FromMilliseconds(1850), $"A exited after only {drained} of its 2s drain.");
            var afterExit = Volatile.Read(ref b.Hits);
            await UntilAsync(() => Volatile.Read(ref b.Hits) >= afterExit + 30);
            stop.Cancel();
            await Task.WhenAll(workers);
            SendSigTerm(b.Manager);
            await b.AssertCleanExitAsync();
            output.WriteLine($"A dropped readiness after {notReady.TotalMilliseconds:F0} ms and exited after {drained.TotalMilliseconds:F0} ms.");
            output.WriteLine($"Successful worker admissions on A {a.Hits} ({duringLag} during propagation), B {b.Hits} ({b.Hits - afterExit} after A exited).");
        }
        finally
        {
            stop.Cancel();
            // The normal path observes request failures. Preserve the original failure during cleanup.
            if (!held.IsCompleted)
            {
                try { File.WriteAllText(release, "ok"); } catch { }
            }
            try { await held; } catch { }
            try { await Task.WhenAll(workers); } catch { }
            b?.Dispose();
        }

        async Task WaitForReplicaAsync(Replica replica)
        {
            await replica.WaitReadyAsync(client, HttpStatusCode.OK, TimeSpan.FromSeconds(20));
            await UntilAsync(() => Targets.All(t => watches.ContainsKey($"{t.Group}/{t.Version}/{t.Plural}")));
        }

        async Task LoadAsync(int index)
        {
            var worker = index;
            while (!stop.IsCancellationRequested)
            {
                var active = Volatile.Read(ref endpoints);
                var replica = active[(worker + index / 4) % active.Length];
                await AdmitAsync(client, replica.Webhook, Targets[index % Targets.Length], index % 4 < 2 ? "mutate" : "validate");
                Interlocked.Increment(ref replica.Hits);
                index++;
                await Task.Delay(10);
            }
        }

        static async Task UntilAsync(Func<bool> condition, TimeSpan? timeout = null)
        {
            using var deadline = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(8));
            while (!condition()) await Task.Delay(10, deadline.Token);
        }
    }
}
