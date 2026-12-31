using System.Runtime.Loader;
using System.Text.Json.Nodes;
using ControllerTools.ApplyConfiguration;
using ControllerTools.Cli;
using ControllerTools.Loader;
using KubeMachinery.Apply;
using KubeMachinery.FileSystem;
using KubeMachinery.Serialization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace ControllerTools.Tests;

public sealed class ApplyConfigurationGeneratorTests
{
    private static readonly CSharpParseOptions ParseOptions =
        CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);

    [Fact]
    public void GeneratesCompilesAndExecutes_FluentBuildersForMarkedCrd_WithSparseZeroAndStatusConditions()
    {
        var fs = new InMemoryFileSystem("/repo");
        fs.WriteAllText("Api/V1/Application.cs", """
            using System.Text.Json.Serialization;
            using k8s.Models;
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;

            namespace DemoOperator.Api.V1;

            /// <summary>
            /// Application is the Schema for the applications API.
            /// </summary>
            // +genclient
            // +kubebuilder:ac:generate=true
            [KubebuilderObject(Root = true)]
            [KubebuilderResource(Group = "apps.example.io", Version = "v1", Kind = "Application")]
            [KubebuilderStorageVersion]
            [KubebuilderSubresourceStatus]
            public partial class Application : CustomResource<ApplicationSpec, ApplicationStatus>
            {
            }

            public partial class ApplicationSpec
            {
                public int Replicas { get; set; } = 1;
                public bool Suspend { get; set; } = true;
                [JsonPropertyName("custom_image")]
                public string Image { get; set; } = "nginx:latest";
                [JsonIgnore]
                public string? SecretInternal { get; set; }
                public byte[]? BinaryToken { get; set; }
                public RolloutPolicy Policy { get; set; }
                public NestedSettings? Settings { get; set; }
                public ServiceAccountSpec? ServiceAccount { get; set; }
                public List<PortEntry>? Ports { get; set; }
                public Dictionary<string, string>? ExtraLabels { get; set; }
                public V1LabelSelector? Selector { get; set; }
                public V1PodTemplateSpec? Template { get; set; }
            }

            public enum RolloutPolicy
            {
                Rolling,
                Recreate
            }

            public partial class NestedSettings
            {
                public bool Debug { get; set; }
                public int MaxRetries { get; set; } = 3;
            }

            public sealed partial class ServiceAccountSpec
            {
                public bool Create { get; set; }
                public string? CreateValue { get; set; }
                public string? Name { get; set; }
            }

            public partial class PortEntry
            {
                public string Name { get; set; } = string.Empty;
                public int Port { get; set; }
            }

            public partial class ApplicationStatus
            {
                public bool Ready { get; set; }
                public List<V1Condition>? Conditions { get; set; }
            }
            """);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Assert.Equal(0, ControllerGenCli.Run(["applyconfiguration", "paths=./..."], fs, stdout, stderr));
        Assert.Equal(string.Empty, stderr.ToString());

        Assert.True(fs.FileExists("Api/V1/applyconfiguration/ApplicationApplyConfiguration.g.cs"));
        Assert.True(fs.FileExists("Api/V1/applyconfiguration/ApplicationSpecApplyConfiguration.g.cs"));
        Assert.True(fs.FileExists("Api/V1/applyconfiguration/ApplicationStatusApplyConfiguration.g.cs"));
        Assert.True(fs.FileExists("Api/V1/applyconfiguration/NestedSettingsApplyConfiguration.g.cs"));
        Assert.True(fs.FileExists("Api/V1/applyconfiguration/PortEntryApplyConfiguration.g.cs"));
        Assert.True(fs.FileExists("Api/V1/applyconfiguration/ApplyConfigurationContext.g.cs"));

        var specCode = fs.ReadAllText("Api/V1/applyconfiguration/ApplicationSpecApplyConfiguration.g.cs");
        Assert.DoesNotContain("SecretInternal", specCode);
        Assert.Contains("JsonPropertyName(\"custom_image\")", specCode);
        Assert.Contains("ConditionApplyConfiguration", fs.ReadAllText("Api/V1/applyconfiguration/ApplicationStatusApplyConfiguration.g.cs"));
        Assert.Contains("LabelSelectorApplyConfiguration", specCode);

        // Compile source + ALL generated applyconfiguration files with the real STJ source generator (0 errors, 0 warnings)
        var trees = new List<SyntaxTree>
        {
            CSharpSyntaxTree.ParseText(fs.ReadAllText("Api/V1/Application.cs"), ParseOptions, "/repo/Api/V1/Application.cs")
        };
        foreach (var file in fs.EnumerateFiles("Api/V1/applyconfiguration", "*.cs", SearchOption.TopDirectoryOnly).OrderBy(f => f, StringComparer.Ordinal))
        {
            trees.Add(CSharpSyntaxTree.ParseText(fs.ReadAllText(file), ParseOptions, file));
        }

        using var pe = GeneratedCode.CompileWithStjGenerator(
            "GeneratedApply_" + Guid.NewGuid().ToString("N"),
            trees,
            includeImplicitGlobalUsings: true);

        var alc = new AssemblyLoadContext("GeneratedApplyTest", isCollectible: true);
        try
        {
            var assembly = alc.LoadFromStream(pe);
            var appAcType = assembly.GetType("DemoOperator.Api.V1.ApplyConfiguration.ApplicationApplyConfiguration", throwOnError: true)!;
            var specAcType = assembly.GetType("DemoOperator.Api.V1.ApplyConfiguration.ApplicationSpecApplyConfiguration", throwOnError: true)!;
            var statusAcType = assembly.GetType("DemoOperator.Api.V1.ApplyConfiguration.ApplicationStatusApplyConfiguration", throwOnError: true)!;
            var settingsAcType = assembly.GetType("DemoOperator.Api.V1.ApplyConfiguration.NestedSettingsApplyConfiguration", throwOnError: true)!;
            var accountAcType = assembly.GetType("DemoOperator.Api.V1.ApplyConfiguration.ServiceAccountSpecApplyConfiguration", throwOnError: true)!;
            var portAcType = assembly.GetType("DemoOperator.Api.V1.ApplyConfiguration.PortEntryApplyConfiguration", throwOnError: true)!;
            var policyEnum = assembly.GetType("DemoOperator.Api.V1.RolloutPolicy", throwOnError: true)!;

            // Build fluent spec apply configuration with explicit Replicas = 0 and Debug = false (Suspend omitted!)
            dynamic specAc = specAcType.GetMethod("Create")!.Invoke(null, null)!;
            dynamic settingsAc = settingsAcType.GetMethod("Create")!.Invoke(null, null)!;
            settingsAc.WithDebug(false);
            // The Create factory and the source fields Create and CreateValue must all coexist.
            dynamic accountAc = accountAcType.GetMethod("Create")!.Invoke(null, null)!;
            Assert.Equal("{}", KubeJsonSerializer.Serialize((object)accountAc, accountAcType));
            accountAc.WithCreate(false).WithCreateValue("independent");
            dynamic port1 = portAcType.GetMethod("Create")!.Invoke(null, null)!;
            port1.WithName("http").WithPort(80);
            dynamic port2 = portAcType.GetMethod("Create")!.Invoke(null, null)!;
            port2.WithName("metrics").WithPort(0);

            var portsArr = Array.CreateInstance(portAcType, 1);
            portsArr.SetValue((object)port1, 0);
            var portsArr2 = Array.CreateInstance(portAcType, 1);
            portsArr2.SetValue((object)port2, 0);

            specAc.WithReplicas(0)
                .WithImage("app:v1")
                .WithBinaryToken(new byte[] { 1, 2, 3 })
                .WithPolicy((dynamic)Enum.Parse(policyEnum, "Rolling"))
                .WithSettings(settingsAc)
                .WithServiceAccount(accountAc)
                .WithExtraLabels(new Dictionary<string, string> { ["a"] = "1" })
                .WithExtraLabels(new Dictionary<string, string> { ["b"] = "2" })
                .WithSelector(LabelSelectorApplyConfiguration.Create().WithMatchLabels(new Dictionary<string, string> { ["tier"] = "api" }));
            specAcType.GetMethod("WithPorts")!.Invoke((object)specAc, [portsArr]);
            specAcType.GetMethod("WithPorts")!.Invoke((object)specAc, [portsArr2]);

            dynamic appAc = appAcType.GetMethod("Create")!.Invoke(null, ["my-app", "prod"])!;
            appAc.WithSpec(specAc);

            IApplyConfiguration iface = (IApplyConfiguration)appAc;
            Assert.Equal("apps.example.io/v1", iface.ApiVersion);
            Assert.Equal("Application", iface.Kind);
            Assert.Equal("my-app", iface.Name);
            Assert.Equal("prod", iface.Namespace);

            var json = JsonNode.Parse(KubeJsonSerializer.Serialize((object)appAc, appAcType))!.AsObject();
            Assert.Equal("apps.example.io/v1", json["apiVersion"]!.GetValue<string>());
            Assert.Equal("Application", json["kind"]!.GetValue<string>());
            Assert.Equal("my-app", json["metadata"]!["name"]!.GetValue<string>());
            Assert.Equal("prod", json["metadata"]!["namespace"]!.GetValue<string>());
            Assert.False(json.ContainsKey("status"));

            var specNode = json["spec"]!.AsObject();
            Assert.Equal(0, specNode["replicas"]!.GetValue<int>());
            Assert.False(specNode.ContainsKey("suspend")); // absent!
            Assert.Equal("app:v1", specNode["custom_image"]!.GetValue<string>());
            Assert.Equal(Convert.ToBase64String([1, 2, 3]), specNode["binaryToken"]!.GetValue<string>());
            Assert.Equal("Rolling", specNode["policy"]!.GetValue<string>());
            Assert.False(specNode["settings"]!["debug"]!.GetValue<bool>());
            Assert.False(specNode["settings"]!.AsObject().ContainsKey("maxRetries"));
            var account = specNode["serviceAccount"]!.AsObject();
            Assert.False(account["create"]!.GetValue<bool>());
            Assert.Equal("independent", account["createValue"]!.GetValue<string>());
            Assert.False(account.ContainsKey("name"));
            Assert.Equal(2, specNode["ports"]!.AsArray().Count);
            Assert.Equal(0, specNode["ports"]![1]!["port"]!.GetValue<int>());
            Assert.Equal("1", specNode["extraLabels"]!["a"]!.GetValue<string>());
            Assert.Equal("2", specNode["extraLabels"]!["b"]!.GetValue<string>());
            Assert.Equal("api", specNode["selector"]!["matchLabels"]!["tier"]!.GetValue<string>());

            // Status apply configuration matching ref/kubebuilder SSA book example
            dynamic statusAc = statusAcType.GetMethod("Create")!.Invoke(null, null)!;
            statusAc.WithConditions(ConditionApplyConfiguration.Create()
                .WithType("Available")
                .WithStatus("True")
                .WithReason("Reconciled")
                .WithMessage("Reconciled successfully"));
            dynamic statusRoot = appAcType.GetMethod("Create")!.Invoke(null, ["my-app", "prod"])!;
            statusRoot.WithStatus(statusAc);

            var statusJson = JsonNode.Parse(KubeJsonSerializer.Serialize((object)statusRoot, appAcType))!.AsObject();
            Assert.False(statusJson.ContainsKey("spec"));
            var cond = Assert.Single(statusJson["status"]!["conditions"]!.AsArray())!.AsObject();
            Assert.Equal("Available", cond["type"]!.GetValue<string>());
            Assert.Equal("True", cond["status"]!.GetValue<string>());
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void PackageMarker_NegativeOptOut_ClusterScope_AndCustomOutputPackage_FollowUpstream()
    {
        var fs = new InMemoryFileSystem("/repo");
        fs.WriteAllText("Api/V1/GroupVersionInfo.cs", """
            // +groupName=batch.example.io
            // +versionName=v1
            // +kubebuilder:ac:generate=true
            // +kubebuilder:ac:output:package="other"
            """);

        fs.WriteAllText("Api/V1/Types.cs", """
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;

            namespace BatchOperator.Api.V1;

            [KubebuilderObject(Root = true)]
            [KubebuilderResource(Scope = ResourceScope.Namespaced)]
            public partial class CronTask : CustomResource<CronTaskSpec> {}
            public partial class CronTaskSpec { public string Schedule { get; set; } = string.Empty; }

            // Negative opt-out must skip this CRD even when package marker is true
            // +kubebuilder:ac:generate=false
            [KubebuilderObject(Root = true)]
            [KubebuilderResource]
            public partial class LegacyTask : CustomResource<LegacyTaskSpec> {}
            public partial class LegacyTaskSpec { public string Name { get; set; } = string.Empty; }

            // Cluster-scoped via +kubebuilder:resource:scope=Cluster
            [KubebuilderObject(Root = true)]
            [KubebuilderResource(Scope = ResourceScope.Cluster)]
            public partial class GlobalTask : CustomResource<GlobalTaskSpec> {}
            public partial class GlobalTaskSpec { public bool Enabled { get; set; } }

            // Cluster-scoped via +genclient:nonNamespaced
            // +genclient
            // +genclient:nonNamespaced
            [KubebuilderObject(Root = true)]
            public partial class GenClientClusterTask : CustomResource<GlobalTaskSpec> {}

            // List type must NOT get an applyconfiguration
            [KubebuilderObject(Root = true)]
            public partial class CronTaskList : CustomResourceList<CronTask> {}
            """);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Assert.Equal(0, ControllerGenCli.Run(["applyconfiguration", "paths=./..."], fs, stdout, stderr));
        Assert.Equal(string.Empty, stderr.ToString());

        Assert.True(fs.FileExists("Api/V1/other/CronTaskApplyConfiguration.g.cs"));
        Assert.True(fs.FileExists("Api/V1/other/GlobalTaskApplyConfiguration.g.cs"));
        Assert.True(fs.FileExists("Api/V1/other/GenClientClusterTaskApplyConfiguration.g.cs"));
        Assert.False(fs.FileExists("Api/V1/other/LegacyTaskApplyConfiguration.g.cs"));
        Assert.False(fs.FileExists("Api/V1/other/LegacyTaskSpecApplyConfiguration.g.cs"));
        Assert.False(fs.FileExists("Api/V1/other/CronTaskListApplyConfiguration.g.cs"));

        Assert.Contains("namespace BatchOperator.Api.V1.Other", fs.ReadAllText("Api/V1/other/CronTaskApplyConfiguration.g.cs"));
        Assert.Contains("Create(string name, string @namespace)", fs.ReadAllText("Api/V1/other/CronTaskApplyConfiguration.g.cs"));
        Assert.Contains("Create(string name)", fs.ReadAllText("Api/V1/other/GlobalTaskApplyConfiguration.g.cs"));
        Assert.DoesNotContain("b.WithNamespace(", fs.ReadAllText("Api/V1/other/GlobalTaskApplyConfiguration.g.cs"));
        Assert.Contains("Create(string name)", fs.ReadAllText("Api/V1/other/GenClientClusterTaskApplyConfiguration.g.cs"));
        Assert.DoesNotContain("b.WithNamespace(", fs.ReadAllText("Api/V1/other/GenClientClusterTaskApplyConfiguration.g.cs"));

        // Relative parent directory output package ("../../clients")
        fs.WriteAllText("Api/V1/GroupVersionInfo.cs", """
            // +groupName=batch.example.io
            // +versionName=v1
            // +kubebuilder:ac:generate=true
            // +kubebuilder:ac:output:package="../../clients"
            """);
        Assert.Equal(0, ControllerGenCli.Run(["applyconfiguration", "paths=./..."], fs, stdout, stderr));
        Assert.True(fs.FileExists("clients/CronTaskApplyConfiguration.g.cs"));
        Assert.Contains("namespace BatchOperator.Clients", fs.ReadAllText("clients/CronTaskApplyConfiguration.g.cs"));
    }

    [Fact]
    public void ExternalApplyConfigurations_AndRecursiveTypes_CompileCleanly()
    {
        var fs = new InMemoryFileSystem("/repo");
        fs.WriteAllText("External/ExternalData.cs", """
            namespace MyOrg.External;
            public sealed class ExternalData { public string Value { get; set; } = string.Empty; }
            """);
        fs.WriteAllText("ExternalAc/ExternalDataApplyConfiguration.cs", """
            using System.Text.Json.Serialization;
            namespace MyOrg.External.ApplyConfiguration;
            public sealed class ExternalDataApplyConfiguration
            {
                [JsonPropertyName("value")]
                public string? Value { get; set; }
                public static ExternalDataApplyConfiguration Create() => new();
                public ExternalDataApplyConfiguration WithValue(string? value) { Value = value; return this; }
            }
            """);
        fs.WriteAllText("Api/V1/TreeWidget.cs", """
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;
            using MyOrg.External;

            namespace MyOrg.Api.V1;

            // +kubebuilder:ac:generate=true
            [KubebuilderObject(Root = true)]
            [KubebuilderResource(Group = "tree.example.io", Version = "v1")]
            public partial class TreeWidget : CustomResource<TreeWidgetSpec> {}

            public partial class TreeWidgetSpec
            {
                public ExternalData? External { get; set; }
                public List<ExternalData>? ExternalList { get; set; }
                public Dictionary<string, ExternalData>? ExternalMap { get; set; }
                public TreeNode? Root { get; set; }
            }

            public partial class TreeNode
            {
                public string Name { get; set; } = string.Empty;
                public TreeNode? Next { get; set; }
                public List<TreeNode>? Children { get; set; }
            }
            """);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exit = ControllerGenCli.Run(
            [
                "applyconfiguration:externalApplyConfigurations=MyOrg.External.ExternalData@MyOrg.External.ApplyConfiguration",
                "paths=./..."
            ],
            fs, stdout, stderr);

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, stderr.ToString());

        var specCode = fs.ReadAllText("Api/V1/applyconfiguration/TreeWidgetSpecApplyConfiguration.g.cs");
        Assert.Contains("global::MyOrg.External.ApplyConfiguration.ExternalDataApplyConfiguration? External", specCode);
        Assert.Contains("WithExternal(global::MyOrg.External.ApplyConfiguration.ExternalDataApplyConfiguration? value)", specCode);
        Assert.Contains("WithExternalList(params global::MyOrg.External.ApplyConfiguration.ExternalDataApplyConfiguration[] values)", specCode);
        Assert.Contains("global::System.Collections.Generic.Dictionary<string, global::MyOrg.External.ApplyConfiguration.ExternalDataApplyConfiguration>? ExternalMap", specCode);
        Assert.False(fs.FileExists("Api/V1/applyconfiguration/ExternalDataApplyConfiguration.g.cs"));
        Assert.True(fs.FileExists("Api/V1/applyconfiguration/TreeNodeApplyConfiguration.g.cs"));

        var trees = new List<SyntaxTree>
        {
            CSharpSyntaxTree.ParseText(fs.ReadAllText("External/ExternalData.cs"), ParseOptions, "/repo/External/ExternalData.cs"),
            CSharpSyntaxTree.ParseText(fs.ReadAllText("ExternalAc/ExternalDataApplyConfiguration.cs"), ParseOptions, "/repo/ExternalAc/ExternalDataApplyConfiguration.cs"),
            CSharpSyntaxTree.ParseText(fs.ReadAllText("Api/V1/TreeWidget.cs"), ParseOptions, "/repo/Api/V1/TreeWidget.cs")
        };
        foreach (var file in fs.EnumerateFiles("Api/V1/applyconfiguration", "*.cs", SearchOption.TopDirectoryOnly).OrderBy(f => f, StringComparer.Ordinal))
        {
            trees.Add(CSharpSyntaxTree.ParseText(fs.ReadAllText(file), ParseOptions, file));
        }

        using var pe = GeneratedCode.CompileWithStjGenerator("ExternalAcCompile", trees, includeImplicitGlobalUsings: true);
        Assert.True(pe.Length > 0);
    }

    [Fact]
    public void CombinedCrdWebhookRbacApplyConfiguration_HeaderFile_OmitToolVersion_AndNoPollution()
    {
        var fs = new InMemoryFileSystem("/repo");
        fs.WriteAllText("hack/boilerplate.cs.txt", "// Copyright 2026 Example Corp.\n");
        fs.WriteAllText("Api/V1/GroupVersionInfo.cs", """
            // +groupName=apps.example.io
            // +versionName=v1
            // +kubebuilder:object:generate=true
            // +kubebuilder:ac:generate=true
            """);
        fs.WriteAllText("Api/V1/Widget.cs", """
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;

            namespace Combo.Api.V1;

            // +genclient
            [KubebuilderObject(Root = true)]
            [KubebuilderResource]
            [KubebuilderStorageVersion]
            [KubebuilderSubresourceStatus]
            public partial class Widget : CustomResource<WidgetSpec, WidgetStatus> {}

            public partial class WidgetSpec { public int Replicas { get; set; } = 1; }
            public partial class WidgetStatus { public bool Ready { get; set; } }
            """);
        fs.WriteAllText("Controllers/WidgetController.cs", """
            namespace Combo.Controllers;
            // +kubebuilder:rbac:groups=apps.example.io,resources=widgets,verbs=get;list;watch;patch
            // +kubebuilder:webhook:path=/validate-widget,mutating=false,failurePolicy=fail,sideEffects=None,groups=apps.example.io,resources=widgets,verbs=create;update,versions=v1,name=vwidget.kb.io,admissionReviewVersions=v1
            public sealed class WidgetController {}
            """);

        // Baseline CRD and DeepCopy before applyconfiguration exists
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(0, ControllerGenCli.Run(["crd", "object", "paths=./...", "output:crd:artifacts:config=config/crd/bases"], fs, stdout, stderr));
        }
        var baselineCrd = fs.ReadAllText("config/crd/bases/apps.example.io_widgets.yaml");
        var baselineDeepCopy = fs.ReadAllText("Api/V1/DeepCopy.g.cs");

        // Combined invocation like upstream Makefile manifests target
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var code = ControllerGenCli.Run(
                [
                    "rbac:roleName=manager-role",
                    "crd",
                    "webhook",
                    "applyconfiguration:headerFile=hack/boilerplate.cs.txt",
                    "paths=./...",
                    "output:crd:artifacts:config=config/crd/bases"
                ],
                fs, stdout, stderr);
            Assert.Equal(0, code);
            Assert.Equal(string.Empty, stderr.ToString());
        }

        Assert.True(fs.FileExists("config/crd/bases/apps.example.io_widgets.yaml"));
        Assert.True(fs.FileExists("config/rbac/role.yaml"));
        Assert.True(fs.FileExists("config/webhook/manifests.yaml"));
        Assert.True(fs.FileExists("Api/V1/applyconfiguration/WidgetApplyConfiguration.g.cs"));
        Assert.True(fs.FileExists("Api/V1/applyconfiguration/ApplyConfigurationContext.g.cs"));

        var generatedWithVersion = fs.ReadAllText("Api/V1/applyconfiguration/WidgetApplyConfiguration.g.cs");
        Assert.StartsWith("// Copyright 2026 Example Corp.", generatedWithVersion);
        Assert.Contains($"// Code generated by controller-gen v{ControllerGenCli.Version}. DO NOT EDIT.", generatedWithVersion);

        // OmitToolVersion normalizes banner
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(0, ControllerGenCli.Run(
                ["applyconfiguration:omitToolVersion=true", "paths=./..."],
                fs, stdout, stderr));
        }
        var generatedNoVersion = fs.ReadAllText("Api/V1/applyconfiguration/WidgetApplyConfiguration.g.cs");
        Assert.StartsWith("// Code generated by controller-gen. DO NOT EDIT.", generatedNoVersion);

        // Re-running object and crd AFTER applyconfiguration files exist MUST NOT pollute DeepCopy.g.cs or CRD YAML
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(0, ControllerGenCli.Run(["crd", "object", "paths=./...", "output:crd:artifacts:config=config/crd/bases"], fs, stdout, stderr));
            Assert.Equal(string.Empty, stderr.ToString());
        }
        Assert.Equal(baselineCrd, fs.ReadAllText("config/crd/bases/apps.example.io_widgets.yaml"));
        Assert.Equal(baselineDeepCopy, fs.ReadAllText("Api/V1/DeepCopy.g.cs"));

        // Re-running applyconfiguration is idempotent
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(0, ControllerGenCli.Run(["applyconfiguration:omitToolVersion=true", "paths=./..."], fs, stdout, stderr));
            Assert.Equal(string.Empty, stderr.ToString());
        }
        Assert.Equal(generatedNoVersion, fs.ReadAllText("Api/V1/applyconfiguration/WidgetApplyConfiguration.g.cs"));
    }

    [Theory]
    [InlineData("applyconfiguration:year=2026", "Unknown option 'year'")]
    [InlineData("applyconfiguration:externalApplyConfigurations=badformat", "Invalid external apply configuration format")]
    [InlineData("applyconfiguration:omitToolVersion=maybe", "Invalid boolean value")]
    [InlineData("applyconfiguration:unknown=1", "Unknown option 'unknown'")]
    public void InvalidApplyConfigurationCliOptions_AreRejected(string option, string expectedError)
    {
        var fs = new InMemoryFileSystem("/repo");
        fs.WriteAllText("Empty.cs", "namespace Empty; public class C {}");

        using var stderr = new StringWriter();
        Assert.Equal(1, ControllerGenCli.Run([option, "paths=./..."], fs, TextWriter.Null, stderr));
        Assert.Contains(expectedError, stderr.ToString());
    }

    [Fact]
    public void HelpAndWhichMarkers_ReflectApplyConfiguration()
    {
        var fs = new InMemoryFileSystem("/repo");
        fs.WriteAllText("Empty.cs", "namespace Empty; public class C {}");

        // -hhhh advertises applyconfiguration with exact upstream options (no year)
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(0, ControllerGenCli.Run(["-hhhh"], fs, stdout, stderr));
            var json = JsonNode.Parse(stdout.ToString())!.AsArray();
            var generators = json.Single(g => (string?)g!["category"] == "generators")!["markers"]!.AsArray();
            var ac = generators.Single(m => (string?)m!["name"] == "applyconfiguration")!.AsObject();
            var fieldNames = ac["fields"]!.AsArray().Select(f => (string)f!["name"]!).ToArray();
            Assert.Equal(["externalApplyConfigurations", "headerFile", "omitToolVersion"], fieldNames);
            Assert.DoesNotContain("Go-only", (string)ac["summary"]!);
        }

        // -w and -wwww for applyconfiguration list apply markers
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(0, ControllerGenCli.Run(["applyconfiguration", "-w"], fs, stdout, stderr));
            var text = stderr.ToString();
            Assert.Contains("+kubebuilder:ac:generate", text);
            Assert.Contains("+kubebuilder:ac:output:package", text);
        }

        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(0, ControllerGenCli.Run(["applyconfiguration", "-wwww"], fs, stdout, stderr));
            var json = JsonNode.Parse(stdout.ToString())!.AsArray();
            var applyGroup = Assert.Single(json, g => (string?)g!["category"] == "apply")!;
            var names = applyGroup["markers"]!.AsArray().Select(m => (string)m!["name"]!).ToList();
            Assert.Contains("kubebuilder:ac:generate", names);
            Assert.Contains("kubebuilder:ac:output:package", names);
        }
    }

    [Theory]
    [InlineData("// +genclient:bogus", "unknown marker '+genclient:bogus'")]
    [InlineData("// +genclient:onlyVerbs=invalidVerb", "unsupported verb 'invalidVerb'")]
    [InlineData("// +genclient=true", "does not take a value")]
    public void UnknownOrInvalidGenClientMarkers_AreRejected(string markerLine, string expectedError)
    {
        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/repo/Api/V1/Bad.cs"] = $$"""
                using KubeMachinery.Annotations;
                using KubeMachinery.Schema;
                namespace Bad.Api.V1;
                {{markerLine}}
                // +kubebuilder:ac:generate=true
                [KubebuilderResource(Group = "bad.io", Version = "v1")]
                public partial class Bad : CustomResource {}
                """
        });

        var ex = Assert.Throws<InvalidOperationException>(() => new ApplyConfigurationGenerator().Generate(loaded));
        Assert.Contains(expectedError, ex.Message);
    }

    [Fact]
    public void ValidGenClientMarkers_AreAcceptedOnType_AndRejectedOnField()
    {
        var validLoaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/repo/Api/V1/Good.cs"] = """
                using KubeMachinery.Annotations;
                using KubeMachinery.Schema;
                namespace Good.Api.V1;
                // +genclient
                // +genclient:nonNamespaced
                // +genclient:noStatus
                // +genclient:onlyVerbs=get,list,apply
                // +kubebuilder:ac:generate=true
                [KubebuilderResource(Group = "good.io", Version = "v1")]
                public partial class Good : CustomResource<GoodSpec> {}
                public partial class GoodSpec { public string Name { get; set; } = string.Empty; }
                """
        });

        var files = new ApplyConfigurationGenerator().Generate(validLoaded);
        Assert.NotEmpty(files);
        Assert.Contains("Create(string name)", files.Single(f => f.FileName == "GoodApplyConfiguration.g.cs").Content);

        var misplacedLoaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/repo/Api/V1/Misplaced.cs"] = """
                using KubeMachinery.Annotations;
                using KubeMachinery.Schema;
                namespace Misplaced.Api.V1;
                // +kubebuilder:ac:generate=true
                [KubebuilderResource(Group = "bad.io", Version = "v1")]
                public partial class Misplaced : CustomResource<MisplacedSpec> {}
                public partial class MisplacedSpec
                {
                    // +genclient
                    public string Name { get; set; } = string.Empty;
                }
                """
        });

        var ex = Assert.Throws<InvalidOperationException>(() => new ApplyConfigurationGenerator().Generate(misplacedLoaded));
        Assert.Contains("allowed targets: type", ex.Message);
    }

    [Fact]
    public void HeaderFile_ExpandsUtcYearForBuildersAndContext_OnEachGeneration()
    {
        var fs = new InMemoryFileSystem("/repo");
        fs.WriteAllText("Api/V1/Widget.cs", """
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;
            namespace Demo.Api.V1;
            // +kubebuilder:ac:generate=true
            [KubebuilderResource(Group = "demo.io", Version = "v1")]
            public partial class Widget : CustomResource<WidgetSpec> {}
            public partial class WidgetSpec { public int Size { get; set; } }
            """);

        const string headerPath = "hack/boilerplate.cs.txt";
        const string output = "Api/V1/applyconfiguration/";
        string[] Generate()
        {
            using var stderr = new StringWriter();
            var code = ControllerGenCli.Run([$"applyconfiguration:headerFile={headerPath}", "paths=./..."],
                fs, TextWriter.Null, stderr);
            Assert.True(code == 0, stderr.ToString());
            return [
                fs.ReadAllText(output + "WidgetApplyConfiguration.g.cs"),
                fs.ReadAllText(output + "WidgetSpecApplyConfiguration.g.cs"),
                fs.ReadAllText(output + "ApplyConfigurationContext.g.cs")
            ];
        }

        var year = DateTime.UtcNow.Year.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var separator = Environment.NewLine + Environment.NewLine + "// Code generated by controller-gen ";
        const string original = "/*\nCopyright YEAR Example.\n*/\n";
        fs.WriteAllText(headerPath, original);
        var first = Generate();
        Assert.All(first, source => Assert.StartsWith($"/*\nCopyright {year} Example.\n*/" + separator, source));
        Assert.Equal(original, fs.ReadAllText(headerPath));
        Assert.Equal(first, Generate());

        // gengo.GoBoilerplate replaces every uppercase occurrence, including embedded ones.
        const string custom = "/* 2020-YEAR, (YEAR), FISCAL_YEAR, year */";
        fs.WriteAllText(headerPath, custom);
        Assert.All(Generate(), source => Assert.StartsWith(
            $"/* 2020-{year}, ({year}), FISCAL_{year}, year */" + separator, source));
        Assert.Equal(custom, fs.ReadAllText(headerPath));
    }

    [Fact]
    public void EmptyPackage_WithMissingHeaderFile_IsNoOp_WhileEnabledPackageFails()
    {
        var fs = new InMemoryFileSystem("/repo");
        fs.WriteAllText("Plain.cs", "namespace Plain; public class Helper {}");

        using (var stderr = new StringWriter())
        {
            Assert.Equal(0, ControllerGenCli.Run(["applyconfiguration:headerFile=missing.txt", "paths=./..."], fs, TextWriter.Null, stderr));
            Assert.Empty(stderr.ToString());
        }

        fs.WriteAllText("Api/V1/Marked.cs", """
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;
            namespace Plain.Api.V1;
            // +kubebuilder:ac:generate=true
            [KubebuilderResource(Group = "plain.io", Version = "v1")]
            public partial class Marked : CustomResource {}
            """);

        using (var stderr = new StringWriter())
        {
            Assert.Equal(1, ControllerGenCli.Run(["applyconfiguration:headerFile=missing.txt", "paths=./..."], fs, TextWriter.Null, stderr));
            Assert.Contains("Header file 'missing.txt'", stderr.ToString());
        }
    }
}
