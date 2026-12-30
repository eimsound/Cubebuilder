using System.Collections;
using System.Collections.ObjectModel;
using Cubebuilder.Core.Config;
using Cubebuilder.Core.Machinery;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;
using Scriban.Runtime;
using KubeMachinery.FileSystem;
using Xunit;

namespace Cubebuilder.Core.Tests;

public sealed class MachineryTests
{
    private sealed class SimpleTemplate : TemplateBase
    {
        public string CustomValue { get; set; } = string.Empty;

        public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
        {
            base.PopulateTemplateVariables(variables);
            variables["CustomValue"] = CustomValue;
            variables["custom_value"] = CustomValue;
        }
    }

    private sealed class RichVariablesTemplate : TemplateBase, IHasCustomTemplateFunctions
    {
        public string Mode { get; set; } = string.Empty;
        public List<string> Items { get; set; } = [];
        public bool EnableExtras { get; set; }

        public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
        {
            base.PopulateTemplateVariables(variables);
            // Verify automatic PascalCase -> snake_case aliasing as well as explicit keys.
            variables["Mode"] = Mode;
            variables["Items"] = Items;
            variables["EnableExtras"] = EnableExtras;
        }

        public IDictionary<string, Delegate> GetCustomTemplateFunctions() =>
            new Dictionary<string, Delegate>
            {
                ["version_tag"] = new Func<string>(() => "v1-aot"),
                ["shout"] = new Func<string, string>(s => (s ?? string.Empty).ToUpperInvariant() + "!"),
                ["join_pair"] = new Func<string?, string?, string>((a, b) => $"{a}:{b}"),
                ["wrap3"] = new Func<string?, string?, string?, string>((a, b, c) => $"[{a}|{b}|{c}]"),
                ["varargs_join"] = new Func<object?[], object?>(args =>
                    string.Join(",", args.Select(a => a is bool b ? (b ? "true" : "false") : a?.ToString() ?? "null")))
            };
    }

    private sealed class UnsupportedFuncTemplate : TemplateBase, IHasCustomTemplateFunctions
    {
        public IDictionary<string, Delegate> GetCustomTemplateFunctions() =>
            new Dictionary<string, Delegate>
            {
                ["bad"] = new Func<Guid, int, bool, string, string>((_, _, _, _) => "nope")
            };
    }

    private sealed class ArbitraryClrPayload
    {
        public string Secret { get; set; } = "should-not-reflect";
    }

    private sealed class ArbitraryVariableTemplate : TemplateBase
    {
        public object? Payload { get; set; }

        public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
        {
            base.PopulateTemplateVariables(variables);
            variables["Payload"] = Payload;
        }
    }

    private sealed class ArbitraryFuncReturnTemplate : TemplateBase, IHasCustomTemplateFunctions
    {
        public Func<object?> ReturnFactory { get; set; } = static () => new ArbitraryClrPayload();

        public IDictionary<string, Delegate> GetCustomTemplateFunctions() =>
            new Dictionary<string, Delegate>
            {
                ["get_payload"] = ReturnFactory
            };
    }

    private sealed class CustomFuncTemplate : TemplateBase, IHasCustomTemplateFunctions
    {
        public IDictionary<string, Delegate> GetCustomTemplateFunctions() =>
            new Dictionary<string, Delegate>
            {
                ["shout"] = new Func<string, string>(s => s.ToUpperInvariant() + "!!!")
            };
    }

    private sealed class ValidatedTemplate : TemplateBase, IRequiresValidation
    {
        public bool ShouldFail { get; set; }

        public void Validate()
        {
            if (ShouldFail)
            {
                throw new InvalidOperationException("Template validation failed intentionally.");
            }
        }
    }

    private sealed class SimpleInserter : InserterBase
    {
        private readonly Marker[] _markers;
        private readonly CodeFragmentsMap _fragments;

        public SimpleInserter(string path, Marker[] markers, CodeFragmentsMap fragments, IfNotExistsAction ifNotExists = IfNotExistsAction.Error)
        {
            Path = path;
            _markers = markers;
            _fragments = fragments;
            IfNotExistsAction = ifNotExists;
        }

        public override IReadOnlyList<Marker> GetMarkers() => _markers;

        public override CodeFragmentsMap GetCodeFragments() => _fragments;
    }

    [Theory]
    [InlineData("Program.cs", "imports", "// +kubebuilder:scaffold:imports")]
    [InlineData("main.go", "scheme", "// +kubebuilder:scaffold:scheme")]
    [InlineData("appsettings.json", "sections", "// +kubebuilder:scaffold:sections")]
    [InlineData("config/default/kustomization.yaml", "crdkustomizeresource", "# +kubebuilder:scaffold:crdkustomizeresource")]
    [InlineData("deploy.yml", "resources", "# +kubebuilder:scaffold:resources")]
    [InlineData("Makefile", "targets", "# +kubebuilder:scaffold:targets")]
    [InlineData("Dockerfile", "layers", "# +kubebuilder:scaffold:layers")]
    [InlineData("build/Dockerfile.release", "layers", "# +kubebuilder:scaffold:layers")]
    [InlineData("scripts/setup.sh", "steps", "# +kubebuilder:scaffold:steps")]
    [InlineData("MyOperator.csproj", "packages", "<!-- +kubebuilder:scaffold:packages -->")]
    [InlineData("config/settings.xml", "entries", "<!-- +kubebuilder:scaffold:entries -->")]
    public void Marker_For_SupportsAllExpectedFileTypes(string path, string comment, string expected)
    {
        var marker = Marker.For(path, comment);
        Assert.Equal(Marker.DefaultPrefix, marker.Prefix);
        Assert.Equal(comment, marker.Value);
        Assert.Equal(expected, marker.ToString());
        Assert.True(marker.EqualsLine("    " + expected + "   "));
        Assert.False(marker.EqualsLine("// unrelated"));
    }

    [Fact]
    public void Marker_For_ThrowsOnUnsupportedExtension()
    {
        Assert.Throws<ArgumentException>(() => Marker.For("binary.exe", "imports"));
        Assert.Throws<ArgumentException>(() => Marker.For("README", "imports"));
    }

    [Fact]
    public void ScaffoldEngine_RendersScribanWithContextAndHelperFunctions()
    {
        var fs = new InMemoryFileSystem();
        var cfg = new ConfigV3
        {
            Domain = "example.io",
            Repository = "MyOrg.MyOperator",
            ProjectName = "my-operator"
        };
        cfg.SetMultiGroup();

        var res = new Resource
        {
            Gvk = new Gvk("cache", "example.io", "v1alpha1", "NetworkPolicy"),
            Plural = Resource.RegularPlural("NetworkPolicy")
        };

        var engine = new ScaffoldEngine(fs, cfg, "// Copyright YEAR Acme Corp.", res);

        var tpl = new CustomFuncTemplate
        {
            Path = "Api/NetworkPolicy.cs",
            IfExistsAction = IfExistsAction.OverwriteFile,
            TemplateBody = """
                {{ boilerplate }}
                // Project: {{ project_name }} ({{ pascal project_name }} / {{ camel project_name }} / {{ snake project_name }} / {{ kebab "MyOperator" }})
                // Resource: {{ lower resource.kind }} / {{ upper resource.group }} / {{ plural resource.kind }} / {{ singular "policies" }}
                // Title: {{ title "hello world" }}
                // Replace: {{ replace project_name "-" "_" }}
                // Trim: {{ trim_prefix "v1alpha1" "v1" }}|{{ trim_suffix "OperatorApp" "App" }}
                // Contains: {{ contains domain "example" }}
                // FNV: {{ hash_fnv "hello" }}
                // Custom: {{ shout "ready" }}
                // MultiGroup: {{ multi_group }}
                """
        };

        engine.Execute(tpl);

        var output = fs.ReadAllText("Api/NetworkPolicy.cs");
        Assert.Contains($"// Copyright {DateTime.Now.Year} Acme Corp.", output);
        Assert.Contains("// Project: my-operator (MyOperator / myOperator / my_operator / my-operator)", output);
        Assert.Contains("// Resource: networkpolicy / CACHE / NetworkPolicies / policy", output);
        Assert.Contains("// Title: Hello World", output);
        Assert.Contains("// Replace: my_operator", output);
        Assert.Contains("// Trim: alpha1|Operator", output);
        Assert.Contains("// Contains: true", output);
        Assert.Contains("// FNV: 4f9f2cab", output);
        Assert.Contains("// Custom: READY!!!", output);
        Assert.Contains("// MultiGroup: true", output);
    }

    [Fact]
    public void ScaffoldEngine_CustomDelimiters_PreservesLiteralHelmTemplates()
    {
        var fs = new InMemoryFileSystem();
        var cfg = new ConfigV3 { ProjectName = "demo-operator", Domain = "acme.io" };
        var engine = new ScaffoldEngine(fs, cfg);

        var helmTemplate = new SimpleTemplate
        {
            Path = "dist/chart/templates/deployment.yaml",
            IfExistsAction = IfExistsAction.OverwriteFile,
            TemplateBody = """
                apiVersion: apps/v1
                kind: Deployment
                metadata:
                  name: {{ include "[[ project_name ]].fullname" . }}
                  labels:
                    {{- include "[[ project_name ]].labels" . | nindent 4 }}
                    domain: [[ domain ]]
                spec:
                  replicas: {{ .Values.controllerManager.replicas }}
                  template:
                    spec:
                      containers:
                      - name: manager
                        image: "{{ .Values.controllerManager.manager.image.repository }}:{{ .Values.controllerManager.manager.image.tag }}"
                """
        };
        helmTemplate.SetDelimiters("[[", "]]");

        engine.Execute(helmTemplate);

        var rendered = fs.ReadAllText("dist/chart/templates/deployment.yaml");
        Assert.Contains("""name: {{ include "demo-operator.fullname" . }}""", rendered);
        Assert.Contains("""{{- include "demo-operator.labels" . | nindent 4 }}""", rendered);
        Assert.Contains("domain: acme.io", rendered);
        Assert.Contains("replicas: {{ .Values.controllerManager.replicas }}", rendered);
        Assert.Contains("""image: "{{ .Values.controllerManager.manager.image.repository }}:{{ .Values.controllerManager.manager.image.tag }}""", rendered);
    }

    [Fact]
    public void ScaffoldEngine_IfExistsActionAndValidation_BehavesCorrectly()
    {
        var fs = new InMemoryFileSystem();
        fs.WriteAllText("existing.cs", "// original");

        var engine = new ScaffoldEngine(fs);

        // SkipFile leaves disk file untouched
        engine.Execute(new SimpleTemplate
        {
            Path = "existing.cs",
            IfExistsAction = IfExistsAction.SkipFile,
            TemplateBody = "// replaced"
        });
        Assert.Equal("// original", fs.ReadAllText("existing.cs"));

        // Error throws FileAlreadyExistsException
        Assert.Throws<FileAlreadyExistsException>(() => engine.Execute(new SimpleTemplate
        {
            Path = "existing.cs",
            IfExistsAction = IfExistsAction.Error,
            TemplateBody = "// replaced"
        }));

        // OverwriteFile replaces file
        engine.Execute(new SimpleTemplate
        {
            Path = "existing.cs",
            IfExistsAction = IfExistsAction.OverwriteFile,
            TemplateBody = "// replaced"
        });
        Assert.Equal("// replaced", fs.ReadAllText("existing.cs"));

        // Duplicate in-memory model with Error throws ModelAlreadyExistsException
        Assert.Throws<ModelAlreadyExistsException>(() => engine.Execute(
            new SimpleTemplate { Path = "new.cs", IfExistsAction = IfExistsAction.OverwriteFile, TemplateBody = "a" },
            new SimpleTemplate { Path = "new.cs", IfExistsAction = IfExistsAction.Error, TemplateBody = "b" }));

        // Validation failure throws ScaffoldValidationException
        Assert.Throws<ScaffoldValidationException>(() => engine.Execute(
            new ValidatedTemplate { Path = "v.cs", ShouldFail = true, TemplateBody = "x" }));
    }

    [Fact]
    public void ScaffoldEngine_Inserter_PreservesIndentationIsIdempotentAndHandlesMissingFiles()
    {
        var fs = new InMemoryFileSystem();
        fs.WriteAllText("Program.cs", """
            public static class Program
            {
                public static void Main()
                {
                    // +kubebuilder:scaffold:controllers
                }
            }
            """);

        var marker = Marker.For("Program.cs", "controllers");
        var ignoredMarker = Marker.For("Program.cs", "undeclared");

        var fragments = new CodeFragmentsMap();
        fragments.Add(marker, "manager.AddController<MemcachedReconciler>();");
        fragments.Add(ignoredMarker, "// should never be inserted");

        var inserter = new SimpleInserter("Program.cs", [marker], fragments);
        var engine = new ScaffoldEngine(fs);

        engine.Execute(inserter);
        var afterFirst = fs.ReadAllText("Program.cs");
        Assert.Contains("        manager.AddController<MemcachedReconciler>();\n        // +kubebuilder:scaffold:controllers", afterFirst);
        Assert.DoesNotContain("should never be inserted", afterFirst);

        // Second execution is idempotent
        engine.Execute(inserter);
        var afterSecond = fs.ReadAllText("Program.cs");
        Assert.Equal(afterFirst, afterSecond);

        // XML/csproj marker insertion
        fs.WriteAllText("App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <!-- +kubebuilder:scaffold:packages -->
              </ItemGroup>
            </Project>
            """);
        var xmlMarker = Marker.For("App.csproj", "packages");
        var xmlFragments = new CodeFragmentsMap();
        xmlFragments.Add(xmlMarker, """<PackageReference Include="Example.Pkg" Version="1.0.0" />""");
        engine.Execute(new SimpleInserter("App.csproj", [xmlMarker], xmlFragments));
        var csproj = fs.ReadAllText("App.csproj");
        Assert.Contains("""    <PackageReference Include="Example.Pkg" Version="1.0.0" />""", csproj);

        // Missing file behaviors
        var missingMarker = Marker.For("missing.yaml", "items");
        var missingFragments = new CodeFragmentsMap();
        missingFragments.Add(missingMarker, "- item1");

        Assert.Throws<FileNotFoundException>(() => engine.Execute(
            new SimpleInserter("missing.yaml", [missingMarker], missingFragments, IfNotExistsAction.Error)));

        engine.Execute(new SimpleInserter("missing.yaml", [missingMarker], missingFragments, IfNotExistsAction.IgnoreFile));
        Assert.False(fs.FileExists("missing.yaml"));

        engine.Execute(new SimpleInserter("created.yaml", [missingMarker], missingFragments, IfNotExistsAction.CreateFile));
        Assert.True(fs.FileExists("created.yaml"));
        Assert.Contains("- item1", fs.ReadAllText("created.yaml"));
    }

    [Fact]
    public void ScaffoldEngine_ChainedTemplateAndMultilineInserter_PreservesRelativeIndentation()
    {
        var fs = new InMemoryFileSystem();
        var engine = new ScaffoldEngine(fs);

        var tpl = new SimpleTemplate
        {
            Path = "Setup.cs",
            IfExistsAction = IfExistsAction.OverwriteFile,
            TemplateBody = """
                public class Setup
                {
                    public void Register()
                    {
                        // +kubebuilder:scaffold:register
                    }
                }
                """
        };

        var marker = Marker.For("Setup.cs", "register");
        var fragments = new CodeFragmentsMap();
        fragments.Add(marker, "if (enabled)\n{\n    AddWidget();\n}");
        var inserter = new SimpleInserter("Setup.cs", [marker], fragments);

        engine.Execute(tpl, inserter);

        var content = fs.ReadAllText("Setup.cs");
        Assert.Contains("        if (enabled)\n        {\n            AddWidget();\n        }\n        // +kubebuilder:scaffold:register", content);

        // Re-running inserter on already-indented multiline block is idempotent
        engine.Execute(inserter);
        Assert.Equal(content, fs.ReadAllText("Setup.cs"));
    }

    [Theory]
    [InlineData("/etc/passwd")]
    [InlineData("../outside.cs")]
    [InlineData("a/b/../../../outside.cs")]
    [InlineData("C:/Windows/evil.cs")]
    public void ScaffoldEngine_RejectsRootedAndTraversalPaths(string maliciousPath)
    {
        var fs = new InMemoryFileSystem();
        var engine = new ScaffoldEngine(fs);

        Assert.Throws<InvalidOperationException>(() => engine.Execute(new SimpleTemplate
        {
            Path = maliciousPath,
            IfExistsAction = IfExistsAction.OverwriteFile,
            TemplateBody = "boom"
        }));

        var marker = Marker.For("Program.cs", "imports");
        var fragments = new CodeFragmentsMap();
        fragments.Add(marker, "using Foo;");
        Assert.Throws<InvalidOperationException>(() => engine.Execute(
            new SimpleInserter(maliciousPath, [marker], fragments, IfNotExistsAction.CreateFile)));
    }

    [Fact]
    public void ScaffoldEngine_NormalizesRelativePathsForCollisionAndChaining()
    {
        var fs = new InMemoryFileSystem();
        var engine = new ScaffoldEngine(fs);

        // Collision detection across equivalent non-canonical paths
        Assert.Throws<ModelAlreadyExistsException>(() => engine.Execute(
            new SimpleTemplate { Path = "./dir/Foo.cs", IfExistsAction = IfExistsAction.OverwriteFile, TemplateBody = "a" },
            new SimpleTemplate { Path = @"dir\sub\..\Foo.cs", IfExistsAction = IfExistsAction.Error, TemplateBody = "b" }));

        // Template-then-inserter chaining across equivalent non-canonical paths
        var marker = Marker.For("Setup.cs", "register");
        var fragments = new CodeFragmentsMap();
        fragments.Add(marker, "RegisterWidget();");

        engine.Execute(
            new SimpleTemplate
            {
                Path = "./src/Setup.cs",
                IfExistsAction = IfExistsAction.OverwriteFile,
                TemplateBody = "    // +kubebuilder:scaffold:register\n"
            },
            new SimpleInserter(@"src\nested\..\Setup.cs", [marker], fragments));

        Assert.Equal(
            "    RegisterWidget();\n    // +kubebuilder:scaffold:register\n",
            fs.ReadAllText("src/Setup.cs"));
    }

    [Fact]
    public void ScaffoldEngine_CustomDelimiters_RespectsQuotedAndEscapedStrings()
    {
        var fs = new InMemoryFileSystem();
        var engine = new ScaffoldEngine(fs);

        var tpl = new SimpleTemplate
        {
            Path = "quoted.txt",
            IfExistsAction = IfExistsAction.OverwriteFile,
            CustomValue = "a]]b\"]]c",
            TemplateBody = """
                Double: [[ replace custom_value "]]" "_" ]]
                Single: [[ replace custom_value ']]' '-' ]]
                Escaped: [[ replace custom_value "\"]]" "!" ]]
                Literal: {{ keep.me }}
                """
        };
        tpl.SetDelimiters("[[", "]]");

        engine.Execute(tpl);

        var output = fs.ReadAllText("quoted.txt");
        Assert.Contains("Double: a_b\"_c", output);
        Assert.Contains("Single: a-b\"-c", output);
        Assert.Contains("Escaped: a]]b!c", output);
        Assert.Contains("Literal: {{ keep.me }}", output);
    }

    [Fact]
    public void ScaffoldEngine_TitleReplaceAndContainsHelpers_HandleEdgeCases()
    {
        var fs = new InMemoryFileSystem();
        var engine = new ScaffoldEngine(fs);

        var tpl = new SimpleTemplate
        {
            Path = "helpers.txt",
            IfExistsAction = IfExistsAction.OverwriteFile,
            TemplateBody = """
                T1: {{ title "foo" }}
                T2: {{ title "foo bar" }}
                T3: {{ title "fooBar" }}
                T4: {{ title "my-operator" }}
                T5: {{ title "v1alpha1" }}
                T6: [{{ title "" }}]
                R1: {{ replace "abc" "" "x" }}
                R2: {{ replace "abc" null "x" }}
                C1: {{ contains "abc" null }}
                C2: {{ contains null "a" }}
                """
        };

        engine.Execute(tpl);

        var output = fs.ReadAllText("helpers.txt");
        Assert.Contains("T1: Foo", output);
        Assert.Contains("T2: Foo Bar", output);
        Assert.Contains("T3: FooBar", output);
        Assert.Contains("T4: My-Operator", output);
        Assert.Contains("T5: V1alpha1", output);
        Assert.Contains("T6: []", output);
        Assert.Contains("R1: abc", output);
        Assert.Contains("R2: abc", output);
        Assert.Contains("C1: false", output);
        Assert.Contains("C2: false", output);
    }

    [Fact]
    public void ScaffoldEngine_AppendIndentedFragment_DedentsPartiallyIndentedMultilineBlocks()
    {
        var fs = new InMemoryFileSystem();
        fs.WriteAllText("Worker.cs", """
            public class Worker
            {
                public void Run()
                {
                    // +kubebuilder:scaffold:run
                }
            }
            """);

        var marker = Marker.For("Worker.cs", "run");
        var fragments = new CodeFragmentsMap();
        // Fragment is partially indented by 4 spaces (less than marker's 8 spaces)
        fragments.Add(marker, "    if (ready)\n    {\n        Execute();\n    }");

        var engine = new ScaffoldEngine(fs);
        engine.Execute(new SimpleInserter("Worker.cs", [marker], fragments));

        var content = fs.ReadAllText("Worker.cs");
        Assert.Contains(
            "        if (ready)\n        {\n            Execute();\n        }\n        // +kubebuilder:scaffold:run",
            content);
    }

    [Theory]
    [InlineData(@"config\default\Makefile", "targets", "# +kubebuilder:scaffold:targets")]
    [InlineData(@"src\Api\Program.cs", "imports", "// +kubebuilder:scaffold:imports")]
    [InlineData(@"build\Dockerfile.release", "layers", "# +kubebuilder:scaffold:layers")]
    public void Marker_For_HandlesWindowsBackslashPathsOnAllPlatforms(string windowsPath, string comment, string expected)
    {
        var marker = Marker.For(windowsPath, comment);
        Assert.Equal(expected, marker.ToString());
    }

    [Fact]
    public void ScaffoldEngine_ReflectionFreeTemplateRendering_SupportsControlFlowLoopsTrimmingPipesAndNestedResource()
    {
        var fs = new InMemoryFileSystem();
        var cfg = new ConfigV3
        {
            Domain = "example.io",
            Repository = "MyOrg.MyOp",
            ProjectName = "my-op"
        };
        cfg.SetMultiGroup();
        cfg.SetNamespaced();

        var resource = new Resource
        {
            Gvk = new Gvk("cache", "example.io", "v1beta1", "RedisCluster"),
            Plural = "redisclusters",
            Path = "MyOrg.MyOp.Api.Cache.V1Beta1",
            Api = new ResourceApi { CrdVersion = "v1", Namespaced = true, Ssa = true },
            Controllers = new ResourceControllers(["redis", "redis-sync"]),
            Webhooks = new ResourceWebhooks
            {
                WebhookVersion = "v1",
                Defaulting = true,
                Validation = true,
                Conversion = true,
                Spoke = ["v1alpha1"],
                DefaultingPath = "/mutate",
                ValidationPath = "/validate"
            }
        };

        var engine = new ScaffoldEngine(fs, cfg, "// Copyright 2026", resource);

        var tpl = new RichVariablesTemplate
        {
            Path = "out/rendered.txt",
            IfExistsAction = IfExistsAction.OverwriteFile,
            Mode = "prod",
            Items = ["alpha", "beta", "gamma"],
            EnableExtras = true,
            TemplateBody = """
                <%- if Mode == "dev" -%>
                MODE=DEV
                <%- else if mode == "prod" && enable_extras -%>
                MODE=PROD+EXTRAS
                <%- else -%>
                MODE=OTHER
                <%- end %>
                GVK=<% resource.qualified_group %>/<% Resource.Version %>/<% resource.kind %>(<% resource.plural %>)
                API=<% resource.api.crd_version %>:<% resource.api.namespaced %>:<% resource.api.ssa %>
                WH=<% resource.webhooks.webhook_version %>:<% resource.webhooks.defaulting %>:<% resource.webhooks.defaulting_path %>:<% resource.webhooks.validation_path %>
                CTRLS=<%~ for c in resource.controllers.names ~%>[<% c %>]<%~ end ~%>
                ITEMS=<%- for item in items -%><% item | upper %>;<%- end %>
                PIPE=<% project_name | replace "-" "_" | shout %>
                FUNCS=<% version_tag %>|<% join_pair "k" "v" %>|<% wrap3 "a" "b" "c" %>|<% varargs_join 1 "two" true %>
                """
        };
        tpl.SetDelimiters("<%", "%>");

        engine.Execute(tpl);

        var rendered = fs.ReadAllText("out/rendered.txt");
        Assert.Contains("MODE=PROD+EXTRAS", rendered);
        Assert.Contains("GVK=cache.example.io/v1beta1/RedisCluster(redisclusters)", rendered);
        Assert.Contains("API=v1:true:true", rendered);
        Assert.Contains("WH=v1:true:/mutate:/validate", rendered);
        Assert.Contains("CTRLS=[redis][redis-sync]", rendered);
        Assert.Contains("ITEMS=ALPHA;BETA;GAMMA;", rendered);
        Assert.Contains("PIPE=MY_OP!", rendered);
        Assert.Contains("FUNCS=v1-aot|k:v|[a|b|c]|1,two,true", rendered);
    }

    [Fact]
    public void ScaffoldEngine_UnsupportedCustomFunctionDelegate_ThrowsNotSupportedException()
    {
        var fs = new InMemoryFileSystem();
        var engine = new ScaffoldEngine(fs);

        var tpl = new UnsupportedFuncTemplate
        {
            Path = "out.txt",
            IfExistsAction = IfExistsAction.OverwriteFile,
            TemplateBody = "{{ bad }}"
        };

        Assert.Throws<NotSupportedException>(() => engine.Execute(tpl));
    }

    [Fact]
    public void ScaffoldEngine_ArbitraryClrTemplateVariable_ThrowsNotSupportedExceptionInsteadOfReflecting()
    {
        var fs = new InMemoryFileSystem();
        var engine = new ScaffoldEngine(fs);

        var directTemplate = new ArbitraryVariableTemplate
        {
            Path = "direct.txt",
            IfExistsAction = IfExistsAction.OverwriteFile,
            Payload = new ArbitraryClrPayload(),
            TemplateBody = "{{ payload.secret }}"
        };

        var ex = Assert.Throws<NotSupportedException>(() => engine.Execute(directTemplate));
        Assert.Contains(nameof(ArbitraryClrPayload), ex.Message, StringComparison.Ordinal);

        var nestedTemplate = new ArbitraryVariableTemplate
        {
            Path = "nested.txt",
            IfExistsAction = IfExistsAction.OverwriteFile,
            Payload = new List<object?> { new ArbitraryClrPayload() },
            TemplateBody = "{{ payload[0].secret }}"
        };

        Assert.Throws<NotSupportedException>(() => engine.Execute(nestedTemplate));
    }

    [Fact]
    public void ScaffoldEngine_ArbitraryClrCustomFunctionReturnValue_ThrowsNotSupportedExceptionInsteadOfReflecting()
    {
        var fs = new InMemoryFileSystem();
        var engine = new ScaffoldEngine(fs);

        var badReturnTemplate = new ArbitraryFuncReturnTemplate
        {
            Path = "fn.txt",
            IfExistsAction = IfExistsAction.OverwriteFile,
            ReturnFactory = static () => new ArbitraryClrPayload(),
            TemplateBody = "{{ (get_payload).secret }}"
        };

        var ex = Assert.Throws<NotSupportedException>(() => engine.Execute(badReturnTemplate));
        Assert.Contains(nameof(ArbitraryClrPayload), ex.Message, StringComparison.Ordinal);

        // Supported models and scalars returned from custom functions are projected cleanly.
        var goodReturnTemplate = new ArbitraryFuncReturnTemplate
        {
            Path = "fn-ok.txt",
            IfExistsAction = IfExistsAction.OverwriteFile,
            ReturnFactory = static () => new Gvk("cache", "example.io", "v1", "Memcached"),
            TemplateBody = "{{ (get_payload).qualified_group }}/{{ (get_payload).kind }}"
        };

        engine.Execute(goodReturnTemplate);
        Assert.Equal("cache.example.io/Memcached", fs.ReadAllText("fn-ok.txt"));
    }

    [Fact]
    public void ScaffoldEngine_SupportsDateTimeDateTimeOffsetAndGuidScalars()
    {
        var fs = new InMemoryFileSystem();
        var engine = new ScaffoldEngine(fs);
        var id = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var dt = new DateTime(2026, 4, 15, 0, 0, 0, DateTimeKind.Utc);
        var dto = new DateTimeOffset(2026, 4, 15, 12, 30, 0, TimeSpan.Zero);

        var tpl = new ArbitraryVariableTemplate
        {
            Path = "scalars.txt",
            IfExistsAction = IfExistsAction.OverwriteFile,
            Payload = new Dictionary<string, object?>
            {
                ["id"] = id,
                ["dt"] = dt,
                ["dto"] = dto
            },
            TemplateBody = "{{ payload.id }}|{{ payload.dt.year }}|{{ payload.dto }}"
        };

        engine.Execute(tpl);
        var output = fs.ReadAllText("scalars.txt");
        Assert.Contains("11111111-2222-3333-4444-555555555555|2026|", output);
    }

    private sealed class MinimalTemplate(string body) : ITemplate
    {
        public string Path => "minimal.txt";
        public IfExistsAction IfExistsAction => IfExistsAction.OverwriteFile;
        public string TemplateBody => body;
        public string LeftDelimiter => "{{";
        public string RightDelimiter => "}}";
        public void SetTemplateDefaults() { }
        public void PopulateTemplateVariables(IDictionary<string, object?> variables) { }
    }

    [Fact]
    public void StrictTemplates_ProvideBaselineEvenWithoutTemplateBaseAndRejectTypos()
    {
        var fs = new InMemoryFileSystem();
        var config = new ConfigV3 { Domain = "example.io", Repository = "test", ProjectName = "App" };
        config.SetMultiGroup();
        var engine = new ScaffoldEngine(fs, config, "header");
        engine.Execute(new MinimalTemplate(
            "{{ Boilerplate }}/{{ boilerplate }}/{{ Domain }}/{{ domain }}/{{ Repository }}/{{ repository }}/" +
            "{{ ProjectName }}/{{ project_name }}/{{ MultiGroup }}/{{ multi_group }}/{{ Namespaced }}/{{ namespaced }}/" +
            "{{ if Resource || resource }}present{{ else }}absent{{ end }}"));
        Assert.Equal("header/header/example.io/example.io/test/test/App/App/true/true/false/false/absent",
            fs.ReadAllText("minimal.txt"));
        var failure = Assert.Throws<TemplateRenderException>(() =>
            engine.Execute(new MinimalTemplate("{{ if resoruce }}fail{{ end }}")));
        Assert.Contains("resoruce", failure.Message);

        var resource = new Resource { Kind = "Widget", Api = new(), Webhooks = new() };
        var withResource = new ScaffoldEngine(fs, resource: resource);
        withResource.Execute(new MinimalTemplate(
            "{{ Resource.Kind }}/{{ resource.kind }}{{ if resource.api || resource.webhooks }}unexpected{{ end }}"));
        Assert.Equal("Widget/Widget", fs.ReadAllText("minimal.txt"));
        Assert.Throws<TemplateRenderException>(() => withResource.Execute(new MinimalTemplate("{{ resource.kiind }}")));
    }

    [Fact]
    public void ScriptValues_FormatTemporalAndOtherScalarsWithoutClrAccess()
    {
        var fs = new InMemoryFileSystem();
        new ScaffoldEngine(fs).Execute(new ArbitraryVariableTemplate
        {
            Path = "dates.txt",
            Payload = new Dictionary<string, object?>
            {
                ["Utc"] = new DateTime(2026, 3, 2, 4, 5, 6, DateTimeKind.Utc),
                ["Offset"] = new DateTimeOffset(2025, 12, 31, 23, 58, 57, TimeSpan.FromHours(-7)),
                ["Date"] = new DateOnly(2026, 1, 2),
                ["Clock"] = new TimeOnly(12, 30, 5),
                ["Duration"] = new TimeSpan(1, 2, 3),
                ["Url"] = new Uri("https://example.io/path")
            },
            TemplateBody = "{{ payload.utc }}|{{ payload.utc.iso }}|{{ payload.offset }}|" +
                "{{ payload.offset.year }}-{{ payload.offset.month }}-{{ payload.offset.day }} " +
                "{{ payload.offset.hour }}:{{ payload.offset.minute }}:{{ payload.offset.second }}|" +
                "{{ payload.date }}|{{ payload.clock }}|{{ payload.duration }}|{{ payload.url }}"
        });
        Assert.Equal("2026-03-02T04:05:06.0000000Z|2026-03-02T04:05:06.0000000Z|2025-12-31T23:58:57.0000000-07:00|" +
            "2025-12-31 23:58:57|2026-01-02|12:30:05.0000000|01:02:03|https://example.io/path",
            fs.ReadAllText("dates.txt"));
    }

    [Fact]
    public void ScriptValues_ApplyAliasesAcrossDictionariesAndRejectHiddenClrObjects()
    {
        var fs = new InMemoryFileSystem();
        var engine = new ScaffoldEngine(fs);
        var template = new ArbitraryVariableTemplate
        {
            Path = "data.txt",
            Payload = new ScriptObject
            {
                ["SomeItems"] = new ScriptArray
                {
                    new Dictionary<string, object?> { ["DisplayName"] = "one" },
                    new Dictionary<string, string> { ["DisplayName"] = "two" },
                    new ReadOnlyDictionary<string, object?>(new Dictionary<string, object?> { ["DisplayName"] = "three" }),
                    new ReadOnlyDictionary<string, string>(new Dictionary<string, string> { ["DisplayName"] = "four" }),
                    new Hashtable { ["DisplayName"] = "five" },
                    new ScriptObject { ["DisplayName"] = "six" }
                }
            },
            TemplateBody = "{{ for item in payload.some_items }}{{ item.display_name }};{{ end }}"
        };
        engine.Execute(template);
        Assert.Equal("one;two;three;four;five;six;", fs.ReadAllText(template.Path));

        template.Payload = new ScriptObject { ["hidden"] = new ScriptArray { new ArbitraryClrPayload() } };
        Assert.Throws<NotSupportedException>(() => engine.Execute(template));
        template.Payload = new ScriptArray { new ScriptObject { ["hidden"] = new ArbitraryClrPayload() } };
        Assert.Throws<NotSupportedException>(() => engine.Execute(template));
    }

    [Fact]
    public void ScriptValues_RejectCyclesButAllowSharedCollections()
    {
        var fs = new InMemoryFileSystem();
        var engine = new ScaffoldEngine(fs);
        var obj = new ScriptObject { ["Name"] = "item" };
        var items = new ScriptArray { obj, obj };
        var template = new ArbitraryVariableTemplate
        {
            Path = "cycle.txt", Payload = items, TemplateBody = "{{ payload[0].name }}{{ payload[1].name }}"
        };
        engine.Execute(template);
        Assert.Equal("itemitem", fs.ReadAllText(template.Path));
        obj["parent"] = items;
        Assert.Throws<NotSupportedException>(() => engine.Execute(template));
    }

    [Fact]
    public void CustomDelimiters_IgnoreQuotesInsideScribanComments()
    {
        var fs = new InMemoryFileSystem();
        var template = new SimpleTemplate
        {
            Path = "test.txt",
            TemplateBody = "[[ # don't remove ]]A[[ # \"comment\n 1 + 1 ]]B[[ \"#]]\" ]]"
        };
        template.SetDelimiters("[[", "]]");
        new ScaffoldEngine(fs).Execute(template);
        Assert.Equal("A2B#]]", fs.ReadAllText(template.Path));
    }

    [Fact]
    public void Inserter_DeduplicatesWithinEachSectionAndPreservesMixedLineEndings()
    {
        const string path = "Setup.cs";
        var fs = new InMemoryFileSystem();
        var first = Marker.For(path, "first");
        var second = Marker.For(path, "second");
        fs.WriteAllText(path, $"header\r\ncall();\n{first}\n  {second}\nend");
        var fragments = new CodeFragmentsMap();
        fragments.AddRange(second, ["call();", "call();", "call();\r\n"]);
        var inserter = new SimpleInserter(path, [second], fragments);
        var engine = new ScaffoldEngine(fs);
        engine.Execute(inserter, inserter);
        engine.Execute(inserter);
        Assert.Equal($"header\r\ncall();\n{first}\n  call();\n  {second}\nend", fs.ReadAllText(path));

        fs.WriteAllText(path, $"{second}\r\n{second}\r\n");
        engine.Execute(inserter);
        Assert.Equal($"call();\r\n{second}\r\ncall();\r\n{second}\r\n", fs.ReadAllText(path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("++:")]
    [InlineData("._-!")]
    public void Marker_RejectsInvalidPrefixesAndSupportsSlnx(string prefix)
    {
        Assert.Equal("<!-- +kubebuilder:scaffold:projects -->", Marker.For("App.slnx", "projects").ToString());
        Assert.Throws<ArgumentException>("prefix", () => Marker.WithPrefixFor(prefix, "App.slnx", "projects"));
        Assert.False(Marker.TryParseWithPrefixFor(prefix, "App.slnx", "projects", out _, out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WorkspaceWrites_RejectEscapingSymlinksBeforeAnyWrite(bool rootDir)
    {
        var sandbox = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N")));
        try
        {
            var project = sandbox.CreateSubdirectory("project");
            var outside = sandbox.CreateSubdirectory("outside");
            Directory.CreateSymbolicLink(Path.Combine(project.FullName, "redirect"), outside.FullName);
            var physical = new OsFileSystem(project.FullName);
            IFileSystem fs = rootDir ? new FailingFileSystem(physical, failOnWrite: 0) : physical;
            const string escape = "redirect/output.txt";
            Assert.Throws<InvalidOperationException>(() => new ScaffoldEngine(fs, rootDir: rootDir).Execute(
                new SimpleTemplate { Path = "first.txt" }, new SimpleTemplate { Path = escape }));
            Assert.False(fs.FileExists("first.txt"));
            var universe = new PluginUniverse { ["first.txt"] = "first", [escape] = "second" };
            Assert.Throws<InvalidOperationException>(() => universe.ApplyTo(fs));
            Assert.False(fs.FileExists("first.txt"));
            Assert.Empty(outside.GetFiles());
        }
        finally
        {
            sandbox.Delete(recursive: true);
        }
    }

    private sealed class FailingFileSystem(IFileSystem storage, int failOnWrite) : IFileSystem
    {
        public int Writes { get; private set; }
        public void WriteAllText(string path, string content)
        {
            storage.WriteAllText(path, content);
            if (++Writes == failOnWrite)
            {
                throw new IOException("Failure after write");
            }
        }

        public bool FileExists(string path) => storage.FileExists(path);
        public bool DirectoryExists(string path) => storage.DirectoryExists(path);
        public string ReadAllText(string path) => storage.ReadAllText(path);
        public byte[] ReadAllBytes(string path) => storage.ReadAllBytes(path);
        public void WriteAllBytes(string path, byte[] bytes) => storage.WriteAllBytes(path, bytes);
        public void CreateDirectory(string path) => storage.CreateDirectory(path);
        public void DeleteFile(string path) => storage.DeleteFile(path);
        public void DeleteDirectory(string path, bool recursive = false) => storage.DeleteDirectory(path, recursive);
        public IEnumerable<string> EnumerateFiles(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly) =>
            storage.EnumerateFiles(path, searchPattern, searchOption);
        public IEnumerable<string> EnumerateDirectories(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly) =>
            storage.EnumerateDirectories(path, searchPattern, searchOption);
        public string GetFullPath(string path) => storage.GetFullPath(path);
        public string GetCurrentDirectory() => storage.GetCurrentDirectory();
        public void SetExecutable(string path) => storage.SetExecutable(path);
        public bool IsExecutable(string path) => storage.IsExecutable(path);
        public string CreateTempDirectory(string prefix = "cubebuilder-") => storage.CreateTempDirectory(prefix);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Execute_PreflightsConflictsAndRollsBackPartialWritesAndDirectories(bool rootDir)
    {
        var storage = new InMemoryFileSystem();
        var fs = new FailingFileSystem(storage, failOnWrite: 3);
        var engine = new ScaffoldEngine(fs, rootDir: rootDir);
        byte[] original = [0xff, 0, 0x80];
        storage.WriteAllBytes("keep/old.cs", original);
        storage.SetExecutable("keep/old.cs");
        var created = new SimpleTemplate { Path = "keep/new/deep/file.cs" };
        var existing = new SimpleTemplate { Path = "keep/old.cs", IfExistsAction = IfExistsAction.Error, TemplateBody = "changed" };
        Assert.Throws<FileAlreadyExistsException>(() => engine.Execute(created, existing));
        Assert.Equal(0, fs.Writes);

        existing.IfExistsAction = IfExistsAction.OverwriteFile;
        Assert.Throws<IOException>(() => engine.Execute(existing, created, new SimpleTemplate { Path = "new/partial.cs" }));
        Assert.Equal(3, fs.Writes);
        Assert.Equal(original, fs.ReadAllBytes("keep/old.cs"));
        Assert.True(fs.IsExecutable("keep/old.cs"));
        Assert.True(fs.DirectoryExists("keep"));
        Assert.False(fs.DirectoryExists("keep/new"));
        Assert.False(fs.DirectoryExists("new"));
    }
}
