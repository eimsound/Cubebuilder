using ControllerTools.ApplyConfiguration;
using ControllerTools.Cli;
using ControllerTools.Crd;
using ControllerTools.GenAll;
using KubeMachinery.FileSystem;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace ControllerTools.Tests;

public sealed class CliEndToEndTests
{
    [Theory]
    [InlineData("crd:year=\"bad\\q\",year=2026 -w", 1, "invalid")]
    [InlineData("crd:year=\"\\uD800\" -w", 1, "invalid")]
    [InlineData("crd:year=\"\\U00110000\" -w", 1, "invalid")]
    [InlineData("crd:year=\"\\400\" -w", 1, "invalid")]
    [InlineData("object:year=\"\\xA\" -w", 1, "invalid")]
    [InlineData("crd= -w", 0, "validation:items:Enum=<[]any>")]
    [InlineData("crd -w", 0, "validation:items:UniqueItems=<bool>")]
    [InlineData("crd -w", 0, "validation:items:XValidation[:fieldPath=<string>]")]
    [InlineData("crd:headerFile=missing", 1, "Header file")]
    [InlineData("crd:headerFile=missing bogus", 1, "bogus")]
    [InlineData("crd output:crd:stdout= -w", 0, "validation:items:Minimum")]
    [InlineData("crd output:crd:none= -w", 0, "validation:items:Maximum")]
    [InlineData("object:headerFile=missing output:stdout= -w", 0, "object:generate")]
    [InlineData("object output:none= -w", 0, "object:root")]
    public void OptionsValidateBeforeReadingHeaders(string command, int code, string message)
    {
        using var stderr = new StringWriter();
        Assert.Equal(code, ControllerGenCli.Run(command.Split(' '), CreateSampleProjectFs(), TextWriter.Null, stderr));
        Assert.Contains(message, stderr.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("-wwww")]
    [InlineData("-w=4")]
    public void ValidationHelpIncludesTypedItems(string flag)
    {
        using var output = new StringWriter();
        Assert.Equal(0, ControllerGenCli.Run(["crd", flag], CreateSampleProjectFs(), output, TextWriter.Null));
        var markers = System.Text.Json.Nodes.JsonNode.Parse(output.ToString())!.AsArray()
            .SelectMany(group => group!["markers"]!.AsArray()).ToList();
        foreach (var prefix in new[] { "kubebuilder:validation:", "kubebuilder:validation:items:" })
        foreach (var target in new[] { "type", "field" })
        {
            var boolean = markers.Single(m => (string?)m!["name"] == prefix + "UniqueItems" && (string?)m["target"] == target);
            Assert.False((bool)boolean!["fields"]![0]!["optional"]!);
            var values = markers.Single(m => (string?)m!["name"] == prefix + "Enum" && (string?)m["target"] == target);
            Assert.Equal("any", (string?)values!["fields"]![0]!["itemType"]!["type"]);
        }
    }

    private static InMemoryFileSystem CreateSampleProjectFs()
    {
        var fs = new InMemoryFileSystem("/repo");

        fs.WriteAllText("hack/boilerplate.cs.txt", "// Licensed under Apache 2.0 (YEAR)\n");

        fs.WriteAllText("Api/V1/GroupVersionInfo.cs", """
            // +groupName=apps.example.io
            // +versionName=v1
            // +kubebuilder:object:generate=true
            """);

        fs.WriteAllText("Api/V1/Memcached.cs", """
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;

            namespace MyOperator.Api.V1;

            /// <summary>
            /// Memcached is the Schema for the memcacheds API.
            /// </summary>
            [KubebuilderObject(Root = true)]
            [KubebuilderStorageVersion]
            [KubebuilderSubresourceStatus]
            public partial class Memcached : CustomResource<MemcachedSpec, MemcachedStatus>
            {
            }

            public partial class MemcachedSpec
            {
                /// <summary>
                /// Size is the size of the memcached deployment.
                /// </summary>
                [KubebuilderValidation(Minimum = 1, Maximum = 5)]
                public int Size { get; set; } = 1;
            }

            public partial class MemcachedStatus
            {
                public string[]? Nodes { get; set; }
            }
            """);

        fs.WriteAllText("Controllers/MemcachedController.cs", """
            using KubeMachinery.Annotations;

            namespace MyOperator.Controllers;

            // +kubebuilder:rbac:groups=apps.example.io,resources=memcacheds,verbs=get;list;watch;create;update;patch;delete
            // +kubebuilder:rbac:groups=apps.example.io,resources=memcacheds/status,verbs=get;update;patch
            // +kubebuilder:rbac:groups=apps,resources=deployments,verbs=get;list;watch;create;update;patch;delete
            public sealed class MemcachedController
            {
            }
            """);

        fs.WriteAllText("Webhooks/MemcachedWebhook.cs", """
            using KubeMachinery.Annotations;

            namespace MyOperator.Webhooks;

            // +kubebuilder:webhook:path=/validate-apps-example-io-v1-memcached,mutating=false,failurePolicy=fail,sideEffects=None,groups=apps.example.io,resources=memcacheds,verbs=create;update,versions=v1,name=vmemcached.kb.io,admissionReviewVersions=v1
            public sealed class MemcachedWebhook
            {
            }
            """);

        // Excluded files that should NOT be parsed
        fs.WriteAllText("obj/Debug/net11.0/Ignored.cs", "this is invalid c# syntax {{{");
        fs.WriteAllText("Api/V1/DeepCopy.g.cs", "// old generated file");

        return fs;
    }

    [Theory]
    [InlineData("object:mode=metadata", false)]
    [InlineData("object:mode=full", true)]
    [InlineData("object", true)]
    public void ObjectModeControlsDeepCopyEmission(string generator, bool full)
    {
        var fs = CreateSampleProjectFs();
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        Assert.Equal(0, ControllerGenCli.Run([generator, "paths=./..."], fs, stdout, stderr));
        var code = fs.ReadAllText("Api/V1/DeepCopy.g.cs");
        Assert.Contains("JsonSerializerContext", code);
        Assert.Contains("ModuleInitializer", code);
        Assert.Contains("RegisterTypeInfoResolver", code);
        Assert.Equal(full, code.Contains("DeepCopy(", StringComparison.Ordinal));
        Assert.Equal(full, code.Contains("DeepCopyInto(", StringComparison.Ordinal));
        Assert.Equal(full, code.Contains("DeepCopyObject(", StringComparison.Ordinal));
    }

    [Fact]
    public void ObjectMetadataSupportsNonPartialRoot()
    {
        var fs = CreateSampleProjectFs();
        const string file = "Api/V1/Memcached.cs";
        fs.WriteAllText(file, fs.ReadAllText(file).Replace("partial class", "class", StringComparison.Ordinal));
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        Assert.Equal(0, ControllerGenCli.Run(["object:mode=metadata", "paths=./..."], fs, stdout, stderr));
        var output = fs.ReadAllText("Api/V1/DeepCopy.g.cs");
        Assert.Contains("typeof(global::MyOperator.Api.V1.Memcached)", output);
        Assert.DoesNotContain("DeepCopy", output);
        using var assembly = GeneratedCode.CompileWithStjGenerator("MetadataOnly",
            [CSharpSyntaxTree.ParseText(fs.ReadAllText(file)),
             CSharpSyntaxTree.ParseText(output)]);
    }

    [Fact]
    public void InvalidObjectModeReportsSupportedValues()
    {
        var fs = CreateSampleProjectFs();
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Assert.Equal(1, ControllerGenCli.Run(["object:mode=invalid", "paths=./..."], fs, stdout, stderr));
        Assert.Contains("Invalid object mode 'invalid'. Expected 'full' or 'metadata'", stderr.ToString());
        Assert.Equal("// old generated file", fs.ReadAllText("Api/V1/DeepCopy.g.cs"));
    }

    [Theory]
    [InlineData("-w")]
    [InlineData("-hh")]
    [InlineData("--help")]
    public void ObjectHelpListsGenerationModes(string help)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Assert.Equal(0, ControllerGenCli.Run(["object", help], CreateSampleProjectFs(), stdout, stderr));
        Assert.Contains("mode=<full|metadata>", (help == "--help" ? stdout : stderr).ToString());
    }

    [Fact]
    public void Run_GeneratesCrdRbacWebhookAndDeepCopyIntoConfiguredOutputPaths()
    {
        var fs = CreateSampleProjectFs();
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exitCode = ControllerGenCli.Run(
            [
                "crd:crdVersions=v1",
                "rbac:roleName=manager-role",
                "webhook",
                "object:headerFile=hack/boilerplate.cs.txt,year=2026",
                "paths=./...",
                "output:crd:artifacts:config=config/crd/bases",
                "output:rbac:artifacts:config=config/rbac",
                "output:webhook:artifacts:config=config/webhook"
            ],
            fs,
            stdout,
            stderr);

        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, stderr.ToString());

        Assert.True(fs.FileExists("config/crd/bases/apps.example.io_memcacheds.yaml"));
        Assert.True(fs.FileExists("config/rbac/role.yaml"));
        Assert.True(fs.FileExists("config/webhook/manifests.yaml"));
        Assert.True(fs.FileExists("Api/V1/DeepCopy.g.cs"));

        var crdYaml = fs.ReadAllText("config/crd/bases/apps.example.io_memcacheds.yaml");
        Assert.Contains("kind: CustomResourceDefinition", crdYaml);
        Assert.Contains("name: memcacheds.apps.example.io", crdYaml);

        var rbacYaml = fs.ReadAllText("config/rbac/role.yaml");
        Assert.Contains("kind: ClusterRole", rbacYaml);
        Assert.Contains("name: manager-role", rbacYaml);
        Assert.Contains("memcacheds", rbacYaml);

        var webhookYaml = fs.ReadAllText("config/webhook/manifests.yaml");
        Assert.Contains("kind: ValidatingWebhookConfiguration", webhookYaml);
        Assert.Contains("vmemcached.kb.io", webhookYaml);

        var deepCopy = fs.ReadAllText("Api/V1/DeepCopy.g.cs");
        Assert.Contains("Apache 2.0", deepCopy);
        Assert.Contains("public Memcached DeepCopy()", deepCopy);
        Assert.Contains("public override object DeepCopyObject()", deepCopy);
        Assert.Contains("MyOperatorApiV1JsonSerializerContext", deepCopy);
        Assert.Contains("MyOperatorApiV1AotInitializer", deepCopy);
        Assert.Contains("CustomResourceList<global::MyOperator.Api.V1.Memcached>", deepCopy);

        // Idempotency check: re-running controller-gen object must ignore DeepCopy.g.cs and zz_generated.deepcopy.cs
        // while still loading non-DeepCopy *.g.cs files (such as user/third-party generated API partials)
        fs.WriteAllText("Api/V1/zz_generated.deepcopy.cs", "this is invalid c# syntax that must be ignored {{{");
        using var stdout2 = new StringWriter();
        using var stderr2 = new StringWriter();
        var exitCode2 = ControllerGenCli.Run(
            [
                "object:headerFile=hack/boilerplate.cs.txt,year=2026",
                "paths=./..."
            ],
            fs,
            stdout2,
            stderr2);

        Assert.Equal(0, exitCode2);
        Assert.Equal(string.Empty, stderr2.ToString());
        Assert.Equal(deepCopy, fs.ReadAllText("Api/V1/DeepCopy.g.cs"));

        // Non-DeepCopy *.g.cs file MUST NOT be discarded by CSharpSourceLoader
        fs.WriteAllText("Api/V1/GeneratedExtension.g.cs", """
            namespace MyOperator.Api.V1;

            public partial class MemcachedSpec
            {
                public string? GeneratedHint { get; set; }
            }
            """);
        using var stdout3 = new StringWriter();
        using var stderr3 = new StringWriter();
        var exitCode3 = ControllerGenCli.Run(
            [
                "object:headerFile=hack/boilerplate.cs.txt,year=2026",
                "paths=./..."
            ],
            fs,
            stdout3,
            stderr3);

        Assert.Equal(0, exitCode3);
        Assert.Equal(string.Empty, stderr3.ToString());
        Assert.Contains("GeneratedHint", fs.ReadAllText("Api/V1/DeepCopy.g.cs"));
    }

    [Fact]
    public void Run_SupportsStdoutDirNoneHelpAndVersion()
    {
        var fs = CreateSampleProjectFs();

        // output:stdout
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var code = ControllerGenCli.Run(["crd", "paths=./Api/...", "output:stdout"], fs, stdout, stderr);
            Assert.Equal(0, code);
            Assert.Contains("kind: CustomResourceDefinition", stdout.ToString());
        }

        // output:dir=...
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var code = ControllerGenCli.Run(["rbac:roleName=custom-role", "paths=./...", "output:dir=out/manifests"], fs, stdout, stderr);
            Assert.Equal(0, code);
            Assert.True(fs.FileExists("out/manifests/role.yaml"));
            Assert.Contains("name: custom-role", fs.ReadAllText("out/manifests/role.yaml"));
        }

        // output:none
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var code = ControllerGenCli.Run(["crd", "paths=./...", "output:none"], fs, stdout, stderr);
            Assert.Equal(0, code);
            Assert.Equal(string.Empty, stdout.ToString());
        }

        // --help and --version
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(0, ControllerGenCli.Run(["--help"], fs, stdout, stderr));
            Assert.Contains("controller-gen", stdout.ToString());
        }

        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(0, ControllerGenCli.Run(["--version"], fs, stdout, stderr));
            var version = $"v{ControllerGenCli.Version}";
            Assert.Contains($"Version: {version}", stdout.ToString());
            Assert.Equal(version, new CrdGeneratorOptions().ToolVersion);
            Assert.Equal(version, new ApplyConfigurationGeneratorOptions().ToolVersion);
        }

        // Error case: unknown option
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(1, ControllerGenCli.Run(["unknown-gen"], fs, stdout, stderr));
            Assert.Contains("Unknown option", stderr.ToString());
        }
    }

    [Fact]
    public void Run_PreservesSubdirectoriesForMultiDirDeepCopyAndRejectsUnknownSubOptionsAndNonExistentPaths()
    {
        var fs = new InMemoryFileSystem("/repo");
        fs.WriteAllText("Api/V1/Widget.cs", """
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;
            namespace Multi.Api.V1;
            [KubebuilderObject(Root = true)]
            [KubebuilderResource(Group = "multi.io", Version = "v1")]
            [KubebuilderStorageVersion]
            public partial class Widget : CustomResource<WidgetSpecV1> {}
            public partial class WidgetSpecV1 { public string V1Field { get; set; } = string.Empty; }
            """);
        fs.WriteAllText("Api/V2/Widget.cs", """
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;
            namespace Multi.Api.V2;
            [KubebuilderObject(Root = true)]
            [KubebuilderResource(Group = "multi.io", Version = "v2")]
            public partial class Widget : CustomResource<WidgetSpecV2> {}
            public partial class WidgetSpecV2 { public string V2Field { get; set; } = string.Empty; }
            """);

        // 1. Multi-directory output:dir= preserves Api/V1 and Api/V2 subdirectories without overwriting!
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var code = ControllerGenCli.Run(["object", "crd", "paths=./...", "output:dir=out"], fs, stdout, stderr);
            Assert.Equal(0, code);
            Assert.Equal(string.Empty, stderr.ToString());

            Assert.True(fs.FileExists("out/Api/V1/DeepCopy.g.cs"));
            Assert.True(fs.FileExists("out/Api/V2/DeepCopy.g.cs"));
            Assert.Contains("WidgetSpecV1", fs.ReadAllText("out/Api/V1/DeepCopy.g.cs"));
            Assert.Contains("WidgetSpecV2", fs.ReadAllText("out/Api/V2/DeepCopy.g.cs"));

            // CLI Version is propagated to CrdGeneratorOptions.ToolVersion
            var crdYaml = fs.ReadAllText("out/multi.io_widgets.yaml");
            Assert.Contains($"controller-gen.kubebuilder.io/version: v{ControllerGenCli.Version}", crdYaml);
        }

        // 2. Multi-directory output:object:artifacts:config=config,code= also preserves relative subdirectories!
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var code = ControllerGenCli.Run(["object", "paths=./...", "output:object:artifacts:config=config,code=gen"], fs, stdout, stderr);
            Assert.Equal(0, code);
            Assert.True(fs.FileExists("gen/Api/V1/DeepCopy.g.cs"));
            Assert.True(fs.FileExists("gen/Api/V2/DeepCopy.g.cs"));
        }

        // 3. Custom file names remain a generator API option.
        var custom = ControllerGenCli.ParseArguments(["object", "paths=./Api/..."]);
        custom.DeepCopyOptions.OutputFileName = "CustomCopy.g.cs";
        var runner = new GenAllRunner(fs);
        runner.Run(custom);
        runner.Run(custom);
        Assert.True(fs.FileExists("Api/V1/CustomCopy.g.cs"));
        Assert.True(fs.FileExists("Api/V2/CustomCopy.g.cs"));

        // 4. Reject unknown sub-options/typos (e.g. rbac:rolName=foo)
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(1, ControllerGenCli.Run(["rbac:rolName=foo", "paths=./..."], fs, stdout, stderr));
            Assert.Contains("Unknown option 'rolName'", stderr.ToString());
        }

        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(1, ControllerGenCli.Run(["crd:badOpt=1", "paths=./..."], fs, stdout, stderr));
            Assert.Contains("Unknown option 'badOpt'", stderr.ToString());
        }

        // 5. Reject non-existent explicit path
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(1, ControllerGenCli.Run(["crd", "paths=./DoesNotExist/..."], fs, stdout, stderr));
            Assert.Contains("does not exist", stderr.ToString());
        }
    }

    [Theory]
    [InlineData("rbac")]
    [InlineData("rbac:fileName=role.yaml")]
    public void RbacRequiresRoleName(string argument)
    {
        using var stderr = new StringWriter();
        Assert.Equal(1, ControllerGenCli.Run([argument], CreateSampleProjectFs(), TextWriter.Null, stderr));
        Assert.Contains("Missing required argument 'roleName'", stderr.ToString());
    }

    [Theory]
    [InlineData("-h")]
    [InlineData("-hh")]
    public void RbacHelpShowsMandatoryRoleName(string flag)
    {
        using var stderr = new StringWriter();
        Assert.Equal(0, ControllerGenCli.Run([flag], CreateSampleProjectFs(), TextWriter.Null, stderr));
        Assert.Contains("rbac:roleName=<name>", stderr.ToString());
        Assert.DoesNotContain("default: manager-role", stderr.ToString());
    }

    [Theory]
    [InlineData("rbac: -w")]
    [InlineData("rbac:roleName -w")]
    [InlineData("rbac:roleName=x,year -w")]
    [InlineData("crd:allowDangerousTypes -w")]
    [InlineData("crd:allowDangerousTypes=True -w")]
    [InlineData("crd:ignoreUnexportedFields=1 -w")]
    [InlineData("crd:allowDangerousTypes=\"true\" -w")]
    [InlineData("crd:maxDescLen=bad,maxDescLen=4 -w")]
    [InlineData("crd:maxDescLen=+4 -w")]
    [InlineData("crd:maxDescLen=1, -w")]
    [InlineData("crd:MaxDescLen=4 -w")]
    [InlineData("crd:crdVersions={v1 -w")]
    [InlineData("crd:deprecatedV1beta1CompatibilityPreserveUnknownFields=maybe -w")]
    [InlineData("webhook:year -w")]
    [InlineData("webhook:fileName=a -w")]
    [InlineData("object:fileName=a -w")]
    [InlineData("object:mode=bad,mode=full -w")]
    [InlineData("paths=a,b -w")]
    [InlineData("paths= -w")]
    [InlineData("output:dir= -w")]
    [InlineData("output:artifacts:code=abc -w")]
    [InlineData("object output:object:artifacts:code=x -w")]
    [InlineData("-h=-9223372036854775809 --version")]
    [InlineData("-w=9223372036854775808 --help")]
    [InlineData("rbac -w")]
    [InlineData("rbac -wwww")]
    [InlineData("rbac:headerFile=missing -w")]
    [InlineData("crd:bogus=true -w")]
    [InlineData("crd:maxDescLen=no -w")]
    [InlineData("webhook:bogus=true -w")]
    [InlineData("object:mode=bad -w")]
    [InlineData("crd -hh --badflag")]
    [InlineData("--help -x")]
    [InlineData("-w --badflag")]
    [InlineData("--version --badflag")]
    [InlineData("-w=abc")]
    [InlineData("crd -w=08")]
    [InlineData("crd -w=2_")]
    [InlineData("-w=abc --version")]
    [InlineData("-v -hh")]
    [InlineData("-h=-1")]
    [InlineData("--which-markers=-2")]
    public void InvalidDocumentationArgumentsFail(string command)
    {
        using var stderr = new StringWriter();
        Assert.Equal(1, ControllerGenCli.Run(command.Split(' '), CreateSampleProjectFs(), TextWriter.Null, stderr));
        Assert.Contains("Error:", stderr.ToString());
    }

    [Theory]
    [InlineData("-w", "")]
    [InlineData("-wwww", "[]")]
    public void EmptyMarkerRegistry(string flag, string expected)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Assert.Equal(0, ControllerGenCli.Run([flag], CreateSampleProjectFs(), stdout, stderr));
        Assert.Equal(expected, stdout.ToString().Trim());
        Assert.Empty(stderr.ToString());
    }

    [Theory]
    [InlineData("crd -w=-1 --help", "rbac:roleName")]
    [InlineData("-h=-1 --version", "Version: v")]
    [InlineData("-h=-9223372036854775808 --version", "Version: v")]
    [InlineData("rbac:roleName= -w", "+kubebuilder:rbac")]
    [InlineData("crd -w=-0b10 -www", "+k8s:immutable")]
    [InlineData("crd:crdVersions={v1},maxDescLen=-1 -w", "+k8s:immutable")]
    [InlineData("-h=2", "Detailed Generator Options")]
    [InlineData("--detailed-help=2", "Detailed Generator Options")]
    [InlineData("crd:headerFile=missing paths=missing -w", "+k8s:immutable")]
    [InlineData("-h -h", "Detailed Generator Options")]
    [InlineData("rbac -hh", "Detailed Generator Options")]
    [InlineData("rbac --help", "rbac:roleName")]
    [InlineData("rbac:roleName=manager -w", "+kubebuilder:rbac")]
    [InlineData("rbac:roleName=manager -ww", "+kubebuilder:rbac")]
    [InlineData("rbac:roleName=manager -www", "+kubebuilder:rbac")]
    [InlineData("rbac:roleName=manager,headerFile=missing -w", "+kubebuilder:rbac")]
    [InlineData("unknown -w --help", "rbac:roleName")]
    [InlineData("unknown -wwh -h", "Detailed Generator Options")]
    [InlineData("unknown -hh --version", "Version: v")]
    [InlineData("-hhhh -h", "Usage:")]
    public void DocumentationFlags(string command, string expected)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Assert.Equal(0, ControllerGenCli.Run(command.Split(' '), CreateSampleProjectFs(), stdout, stderr));
        var useStdout = command.Contains("--help") || command.Contains("--version");
        Assert.Empty((useStdout ? stderr : stdout).ToString());
        Assert.Contains(expected, (useStdout ? stdout : stderr).ToString());
    }

    [Theory]
    [InlineData("crd -w=-1 -wwwww", "CRD validation", "k8s:immutable")]
    [InlineData("-h=4", "generic", "paths")]
    [InlineData("-hhhh", "output rules (optionally as output:<generator>:...)", "output:artifacts")]
    [InlineData("-hhhh", "", "output:object:dir")]
    [InlineData("-hhhh", "generators", "schemapatch")]
    [InlineData("-h=4", "generators", "applyconfiguration")]
    [InlineData("object -wwww", "object", "kubebuilder:object:root")]
    [InlineData("crd -wwww", "CRD processing", "kubebuilder:validation:items:XPreserveUnknownFields")]
    [InlineData("crd --which-markers=4", "CRD validation", "k8s:immutable")]
    [InlineData("crd -w=0x4", "CRD validation", "k8s:immutable")]
    [InlineData("crd -www -w=+1", "CRD validation", "k8s:immutable")]
    [InlineData("crd -w=4", "CRD validation", "k8s:immutable")]
    [InlineData("crd -w=2 -ww", "CRD validation", "k8s:immutable")]
    [InlineData("crd -w -w=4", "CRD validation", "k8s:immutable")]
    [InlineData("crd -w -w -w -w", "CRD validation", "k8s:immutable")]
    [InlineData("crd --which-markers -ww -w", "CRD validation", "k8s:immutable")]
    [InlineData("-hh --detailed-help -h", "generators", "rbac")]
    [InlineData("rbac -hhhh", "generators", "crd")]
    [InlineData("rbac:roleName=manager -wwww", "RBAC", "kubebuilder:rbac")]
    public void FourthDocumentationFlagProducesJson(string command, string category, string expected)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Assert.Equal(0, ControllerGenCli.Run(command.Split(' '), CreateSampleProjectFs(), stdout, stderr));
        Assert.Equal(command.Contains("-h"), stderr.ToString().Contains("Usage:"));
        var json = System.Text.Json.Nodes.JsonNode.Parse(stdout.ToString())!.AsArray();
        var group = Assert.Single(json, entry => (string?)entry?["category"] == category);
        var markers = group!["markers"]!.AsArray();
        Assert.Contains(markers, marker => (string?)marker?["name"] == expected);
        foreach (var marker in markers)
        {
            Assert.NotNull(marker!["target"]);
            Assert.NotNull(marker["category"]);
            Assert.NotNull(marker["summary"]);
            if (marker["fields"] is not { } fields) continue;
            foreach (var field in fields.AsArray())
            {
                Assert.NotNull(field!["name"]);
                Assert.NotNull(field["summary"]);
                Assert.NotNull(field["optional"]!.GetValue<bool?>());
                if ((string?)field["type"] == "slice")
                {
                    var isEnum = ((string)marker["name"]!).EndsWith(":Enum", StringComparison.Ordinal);
                    Assert.Equal(isEnum ? "any" : "string", (string?)field["itemType"]?["type"]);
                    Assert.False((bool)field["itemType"]!["optional"]!);
                }
            }
        }
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public void ExplicitPreserveUnknownFieldsIsWrittenToSpec(string value)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Assert.Equal(0, ControllerGenCli.Run(
            [$"crd:deprecatedV1beta1CompatibilityPreserveUnknownFields={value}", "output:stdout"],
            CreateSampleProjectFs(), stdout, stderr));
        Assert.Contains($"  preserveUnknownFields: {value}", stdout.ToString());
    }

    [Fact]
    public void NamedArgumentsAndListsRespectQuotedDelimiters()
    {
        var options = ControllerGenCli.ParseArguments(
            ["crd:maxDescLen=1,maxDescLen=2", "paths={a,b,}", "paths=c;d", "rbac:roleName=x,fileName=\"a,b.yaml\"",
             "output:artifacts:config=config,code=gen"]);
        Assert.Equal(2, options.CrdOptions.MaxDescLen);
        Assert.Equal(["a", "b", "c", "d"], options.Paths);
        Assert.Equal("a,b.yaml", options.RbacOptions.FileName);
        var rule = Assert.IsType<OutputToArtifactConfig>(options.OutputRules.Default);
        Assert.Equal("config", rule.ConfigDirectory);
        Assert.Equal("gen", rule.CodeDirectory);
    }

    [Fact]
    public void MarkerCountsAboveFourHaveNoOutputAndUnknownGeneratorsFail()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var fs = CreateSampleProjectFs();
        Assert.Equal(0, ControllerGenCli.Run(["rbac:roleName=manager", "-wwww", "--which-markers"], fs, stdout, stderr));
        Assert.Empty(stdout.ToString());
        Assert.Empty(stderr.ToString());
        Assert.Equal(1, ControllerGenCli.Run(["unknown:option=1", "-w"], fs, stdout, stderr));
        Assert.Contains("unknown", stderr.ToString());
    }

    [Fact]
    public void Run_DefaultsToDirectoryPerGeneratorConfigAndSupportsNewFlagsAndValidation()
    {
        var fs = CreateSampleProjectFs();

        // 1. Default output rule when NO global output:... is specified:
        // crd -> config/crd/, rbac -> config/rbac/role.yaml, webhook -> config/webhook/manifests.yaml, object -> in-place Api/V1/DeepCopy.g.cs
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var code = ControllerGenCli.Run(["crd", "rbac:roleName=manager-role", "webhook", "object", "paths=./..."], fs, stdout, stderr);
            Assert.Equal(0, code);
            Assert.Equal(string.Empty, stderr.ToString());
            Assert.True(fs.FileExists("config/crd/apps.example.io_memcacheds.yaml"));
            Assert.True(fs.FileExists("config/rbac/role.yaml"));
            Assert.True(fs.FileExists("config/webhook/manifests.yaml"));
            Assert.True(fs.FileExists("Api/V1/DeepCopy.g.cs"));
        }

        // 2. -w / --which-markers and -hh / --detailed-help
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(0, ControllerGenCli.Run(["crd", "webhook", "-w"], fs, stdout, stderr));
            var text = stderr.ToString();
            Assert.Contains("+k8s:immutable", text);
            Assert.Contains("+kubebuilder:webhookconfiguration", text);
        }

        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(0, ControllerGenCli.Run(["rbac:roleName=manager-role", "--which-markers"], fs, stdout, stderr));
            var text = stderr.ToString();
            Assert.Contains("+kubebuilder:rbac", text);
            Assert.DoesNotContain("+k8s:immutable", text);
        }

        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(0, ControllerGenCli.Run(["-hh"], fs, stdout, stderr));
            var text = stderr.ToString();
            Assert.Contains("allowDangerousTypes", text);
            Assert.Contains("generateEmbeddedObjectMeta", text);
        }

        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(0, ControllerGenCli.Run(["crd", "-ww"], fs, stdout, stderr));
            Assert.Contains("aliases:", stderr.ToString());
        }

        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(0, ControllerGenCli.Run(["-hhhh"], fs, stdout, stderr));
            var helpJson = KubeMachinery.Serialization.KubeJsonSerializer.Deserialize<System.Text.Json.Nodes.JsonArray>(stdout.ToString())!;
            var generators = helpJson.Single(n => (string?)n?["category"] == "generators")!["markers"]!.AsArray();
            var crd = generators.Single(n => (string?)n?["name"] == "crd")!;
            Assert.Contains(crd["fields"]!.AsArray(), f => (string?)f?["name"] == "crdVersions" && (string?)f?["type"] == "slice");
        }

        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(0, ControllerGenCli.Run(["crd", "-wwww"], fs, stdout, stderr));
            var markersJson = KubeMachinery.Serialization.KubeJsonSerializer.Deserialize<System.Text.Json.Nodes.JsonArray>(stdout.ToString())!;
            var validation = markersJson.Single(n => (string?)n?["category"] == "CRD validation")!["markers"]!.AsArray();
            Assert.Contains(validation, n => (string?)n?["name"] == "k8s:immutable" && (string?)n?["target"] == "field");
        }

        // 3. Reject duplicate generator invocations and output rules targeting non-invoked generators
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(1, ControllerGenCli.Run(["crd", "crd:maxDescLen=50"], fs, stdout, stderr));
            Assert.Contains("Multiple instances of 'crd' generator specified", stderr.ToString());
        }

        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(1, ControllerGenCli.Run(["crd", "output:rbac:stdout"], fs, stdout, stderr));
            Assert.Contains("non-invoked generator 'rbac'", stderr.ToString());
        }

        // 4. crd:allowDangerousTypes and crd:generateEmbeddedObjectMeta via CLI
        var dangerFs = new InMemoryFileSystem("/repo");
        dangerFs.WriteAllText("Api/V1/Danger.cs", """
            using k8s.Models;
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;
            namespace Danger.Api.V1;
            [KubebuilderObject(Root = true)]
            [KubebuilderResource(Group = "danger.io", Version = "v1")]
            public partial class Metric : CustomResource<MetricSpec> {}
            public partial class MetricSpec
            {
                public double Threshold { get; set; }
                public V1ObjectMeta? TemplateMeta { get; set; }
            }
            """);

        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(1, ControllerGenCli.Run(["crd", "paths=./...", "output:stdout"], dangerFs, stdout, stderr));
            Assert.Contains("allowDangerousTypes=true", stderr.ToString());
        }

        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(
                0,
                ControllerGenCli.Run(
                    ["crd:allowDangerousTypes=true,generateEmbeddedObjectMeta=true", "paths=./...", "output:stdout"],
                    dangerFs,
                    stdout,
                    stderr));
            var yaml = stdout.ToString();
            Assert.Contains("threshold:", yaml);
            Assert.Contains("finalizers:", yaml);
        }
    }

    [Theory]
    [InlineData("crd:headerFile=missing", 0)]
    [InlineData("rbac:roleName=r,headerFile=missing", 0)]
    [InlineData("webhook:headerFile=missing", 1)]
    [InlineData("object:headerFile=missing", 1)]
    public void EmptyPackageReadsHeadersAccordingToGenerator(string generator, int expected)
    {
        var fs = new InMemoryFileSystem("/repo");
        fs.WriteAllText("Plain.cs", "namespace Empty; public class Helper { }");
        using var stderr = new StringWriter();
        Assert.Equal(expected, ControllerGenCli.Run([generator, "paths=./...", "output:none"], fs, TextWriter.Null, stderr));
        if (expected == 1) Assert.Contains("Header file 'missing'", stderr.ToString());
        else Assert.Empty(stderr.ToString());
    }

    [Theory]
    [InlineData("'apps,batch'", 1)]
    [InlineData("\"apps,batch\"", 0)]
    [InlineData("`apps,batch`", 0)]
    public void RbacGroupDelimitersFollowGoScanner(string groups, int expected)
    {
        var fs = new InMemoryFileSystem("/repo");
        fs.WriteAllText("Types.cs", $"// +kubebuilder:rbac:groups={groups},resources=pods,verbs=get\npublic class Host {{ }}");
        using var stdout = new StringWriter();
        Assert.Equal(expected, ControllerGenCli.Run(["rbac:roleName=r", "paths=./...", "output:stdout"], fs, stdout, TextWriter.Null));
        if (expected == 0) Assert.Contains("apps,batch", stdout.ToString());
    }

    [Fact]
    public void CrdReadsHeaderBeforeBuildingSchemas()
    {
        var fs = new InMemoryFileSystem("/repo");
        fs.WriteAllText("Types.cs", """
            using KubeMachinery.Schema;
            // +kubebuilder:resource:group=example.io,version=v1
            public class Widget : CustomResource { public double Value { get; set; } }
            """);
        using var stderr = new StringWriter();
        Assert.Equal(1, ControllerGenCli.Run(["crd:headerFile=missing", "paths=./...", "output:none"], fs, TextWriter.Null, stderr));
        Assert.Contains("Header file 'missing'", stderr.ToString());
    }

    [Fact]
    public void EmptyYearReplacesPlaceholder()
    {
        var fs = CreateSampleProjectFs();
        fs.WriteAllText("hack/license.txt", "# License YEAR Example\n");

        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(0, ControllerGenCli.Run(["crd:headerFile=hack/license.txt", "paths=./...", "output:stdout"], fs, stdout, stderr));
            Assert.StartsWith("# License  Example\n---", stdout.ToString());
        }

        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(0, ControllerGenCli.Run(["rbac:roleName=r,headerFile=hack/license.txt", "paths=./...", "output:stdout"], fs, stdout, stderr));
            Assert.StartsWith("# License  Example\n---", stdout.ToString());
        }

        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(0, ControllerGenCli.Run(["webhook:headerFile=hack/license.txt", "paths=./...", "output:stdout"], fs, stdout, stderr));
            Assert.StartsWith("# License  Example\n---", stdout.ToString());
        }

        fs.WriteAllText("hack/cs-license.txt", "// License YEAR Example\n");
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            Assert.Equal(0, ControllerGenCli.Run(["object:headerFile=hack/cs-license.txt", "paths=./...", "output:stdout"], fs, stdout, stderr));
            Assert.StartsWith("// License  Example", stdout.ToString());
            Assert.DoesNotContain("YEAR", stdout.ToString());
        }
    }

    [Theory]
    [InlineData("crd:year=abc\"bad\\q\"")]
    [InlineData("crd:year=foo\"bar")]
    [InlineData("crd:headerFile=foo\"bad\\q\".txt")]
    [InlineData("crd:year=\"foo\"bar")]
    [InlineData("crd:year=`foo`bar")]
    [InlineData("crd:year=foo`bar")]
    [InlineData("crd:year=abc\"bad\\q\",year=2026 -w")]
    [InlineData("crd:year=foo\"bar,year=2026 -w")]
    public void MalformedEmbeddedQuotesAndTrailingCharsAfterQuotesAreRejected(string command)
    {
        using var stderr = new StringWriter();
        Assert.Equal(1, ControllerGenCli.Run(command.Split(' '), CreateSampleProjectFs(), TextWriter.Null, stderr));
        Assert.Contains("Error:", stderr.ToString());
    }

    [Theory]
    [InlineData("crd:year={a,b}", 1)]
    [InlineData("crd:year='a,b'", 1)]
    [InlineData("crd:year=`a,b`", 0)]
    [InlineData("crd:year={a}", 1)]
    [InlineData("crd:year=foo[2026,invalid=oops]", 1)]
    [InlineData("crd:year=foo[2026,year=oops]", 0)]
    [InlineData("crd:year=\"a,b\"", 0)]
    [InlineData("paths={./a,./b}", 0)]
    [InlineData("crd:crdVersions={v1,v1beta1},year=2026", 0)]
    public void ScalarDelimitersFollowScannerTokens(string option, int expected)
    {
        Assert.Equal(expected, ControllerGenCli.Run([option, "-w"], CreateSampleProjectFs(), TextWriter.Null, TextWriter.Null));
    }
}
