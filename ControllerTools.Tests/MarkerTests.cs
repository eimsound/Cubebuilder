using ControllerTools.Loader;
using ControllerTools.Markers;
using KubeMachinery.Schema;
using Xunit;

namespace ControllerTools.Tests;

public sealed class MarkerTests
{
    [Fact]
    public void ParseLine_HandlesSimpleFlagsAndPositionalValues()
    {
        var opt = MarkerCommentParser.ParseLine("// +optional");
        Assert.NotNull(opt);
        Assert.Equal("optional", opt.Name);
        Assert.Null(opt.PositionalValue);

        var root = MarkerCommentParser.ParseLine("/// +kubebuilder:object:root=true");
        Assert.NotNull(root);
        Assert.Equal("kubebuilder:object:root", root.Name);
        Assert.True(root.GetPositionalBool());

        var min = MarkerCommentParser.ParseLine("// +kubebuilder:validation:Minimum=1");
        Assert.NotNull(min);
        Assert.Equal("kubebuilder:validation:Minimum", min.Name);
        Assert.Equal(1.0, min.GetPositionalDouble());

        var group = MarkerCommentParser.ParseLine("// +groupName=batch.tutorial.kubebuilder.io");
        Assert.NotNull(group);
        Assert.Equal("groupName", group.Name);
        Assert.Equal("batch.tutorial.kubebuilder.io", group.PositionalValue);

        var storage = MarkerCommentParser.ParseLine("// +kubebuilder:storageversion");
        Assert.NotNull(storage);
        Assert.Equal("kubebuilder:storageversion", storage.Name);

        var def = MarkerCommentParser.ParseLine("// +kubebuilder:default:=\"hello-world\"");
        Assert.NotNull(def);
        Assert.Equal("kubebuilder:default", def.Name);
        Assert.Equal("hello-world", ParsedMarker.ParseLiteralValue(def.PositionalValue!));

        Assert.Null(MarkerCommentParser.ParseLine("// Normal comment without marker"));
    }

    [Fact]
    public void ParseLine_HandlesNamedArgumentsListsAndQuotedStrings()
    {
        var rbac = MarkerCommentParser.ParseLine(
            "// +kubebuilder:rbac:groups=apps;core,resources=deployments;pods,verbs=get;list;watch,namespace=prod");
        Assert.NotNull(rbac);
        Assert.Equal("kubebuilder:rbac", rbac.Name);
        Assert.Equal(["apps", "core"], rbac.GetStringList("groups"));
        Assert.Equal(["deployments", "pods"], rbac.GetStringList("resources"));
        Assert.Equal(["get", "list", "watch"], rbac.GetStringList("verbs"));
        Assert.Equal("prod", rbac.GetString("namespace"));

        var coreEmpty = MarkerCommentParser.ParseLine(
            "// +kubebuilder:rbac:groups=\"\",resources=secrets,verbs=get");
        Assert.NotNull(coreEmpty);
        var coreGroups = coreEmpty.GetStringList("groups");
        Assert.NotNull(coreGroups);
        Assert.Single(coreGroups);
        Assert.Equal(string.Empty, coreGroups[0]);

        var xval = MarkerCommentParser.ParseLine(
            "// +kubebuilder:validation:XValidation:rule=\"self.min <= self.max\",message=\"min must not exceed max, really\"");
        Assert.NotNull(xval);
        Assert.Equal("kubebuilder:validation:XValidation", xval.Name);
        Assert.Equal("self.min <= self.max", xval.GetString("rule"));
        Assert.Equal("min must not exceed max, really", xval.GetString("message"));

        var deprecated = MarkerCommentParser.ParseLine(
            "// +kubebuilder:deprecatedversion:warning=\"v1alpha1 is deprecated; migrate to v1\"");
        Assert.NotNull(deprecated);
        Assert.Equal("kubebuilder:deprecatedversion", deprecated.Name);
        Assert.Equal("v1alpha1 is deprecated; migrate to v1", deprecated.GetString("warning"));
    }

    [Fact]
    public void MarkerExtractor_MergesAttributesCommentsAndXmlSummary()
    {
        const string source = """
            using System.ComponentModel.DataAnnotations;
            using System.Text.Json.Serialization;
            using KubeMachinery.Annotations;
            using KubeMachinery.Schema;

            namespace Sample.Api.V1;

            /// <summary>
            /// Widget represents a managed widget resource.
            /// </summary>
            // +kubebuilder:object:root=true
            // +kubebuilder:subresource:status
            // +kubebuilder:printcolumn:name=Phase,type=string,JSONPath=.status.phase,description="Current phase"
            // +kubebuilder:deprecatedversion:warning="Use v2 instead"
            [KubebuilderResource(Group = "widgets.example.com", Version = "v1", Scope = ResourceScope.Cluster, ShortNames = new[] { "wg" })]
            [KubebuilderStorageVersion]
            [KubebuilderXValidation(Rule = "self.spec.count >= 0", Message = "count must be non-negative")]
            public partial class Widget : CustomResource<WidgetSpec, WidgetStatus>
            {
            }

            public partial class WidgetSpec
            {
                /// <summary>
                /// Number of widget instances to run.
                /// </summary>
                // +kubebuilder:validation:Maximum=100
                // +kubebuilder:default:=3
                [KubebuilderValidation(Minimum = 1, MultipleOf = 1)]
                [JsonPropertyName("replicas")]
                public int Count { get; set; }

                // +optional
                [MinLength(2)]
                [MaxLength(64)]
                [RegularExpression("^[a-z0-9-]+$")]
                public string? Label { get; set; }
            }

            public partial class WidgetStatus
            {
                public string? Phase { get; set; }
            }
            """;

        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Api/V1/Widget.cs"] = source
        });

        var widgetType = loaded.DeclaredTypes.Single(t => t.Name == "Widget");
        var typeMeta = MarkerExtractor.ExtractTypeMetadata(widgetType);

        Assert.Equal("Widget represents a managed widget resource.", typeMeta.Description);
        Assert.True(typeMeta.Object?.Root);
        Assert.True(typeMeta.HasStatusSubresource);
        Assert.True(typeMeta.IsStorageVersion);
        Assert.True(typeMeta.IsDeprecated);
        Assert.Equal("Use v2 instead", typeMeta.DeprecationWarning);
        Assert.Equal("widgets.example.com", typeMeta.Resource?.Group);
        Assert.Equal("v1", typeMeta.Resource?.Version);
        Assert.Equal(ResourceScope.Cluster, typeMeta.Resource?.Scope);
        Assert.Contains("wg", typeMeta.Resource!.ShortNames);
        Assert.Single(typeMeta.PrintColumns);
        Assert.Equal("Phase", typeMeta.PrintColumns[0].Name);
        Assert.Equal(".status.phase", typeMeta.PrintColumns[0].JsonPath);
        Assert.Single(typeMeta.Validation.XValidations);
        Assert.Equal("self.spec.count >= 0", typeMeta.Validation.XValidations[0].Rule);

        var specType = loaded.DeclaredTypes.Single(t => t.Name == "WidgetSpec");
        var countProp = specType.GetMembers("Count").OfType<Microsoft.CodeAnalysis.IPropertySymbol>().Single();
        var countMeta = MarkerExtractor.ExtractPropertyMetadata(countProp);

        Assert.Equal("Number of widget instances to run.", countMeta.Description);
        Assert.Equal("replicas", countMeta.JsonName);
        Assert.Equal(1.0, countMeta.Validation.Minimum);
        Assert.Equal(100.0, countMeta.Validation.Maximum);
        Assert.Equal(1.0, countMeta.Validation.MultipleOf);
        Assert.True(countMeta.Validation.HasDefault);
        Assert.Equal(3L, countMeta.Validation.DefaultValue);

        var labelProp = specType.GetMembers("Label").OfType<Microsoft.CodeAnalysis.IPropertySymbol>().Single();
        var labelMeta = MarkerExtractor.ExtractPropertyMetadata(labelProp);

        Assert.True(labelMeta.Validation.Optional);
        Assert.Equal(2, labelMeta.Validation.MinLength);
        Assert.Equal(64, labelMeta.Validation.MaxLength);
        Assert.Equal("^[a-z0-9-]+$", labelMeta.Validation.Pattern);
    }

    [Fact]
    public void ParsedMarker_UnquoteEscapeStateMachineAndNullLiteralAndCommaValues()
    {
        // Single-pass escape handling: \\n -> literal \n (backslash + n), not \<NEWLINE>
        Assert.Equal("\\n", ParsedMarker.Unquote("\"\\\\n\""));
        Assert.Equal("\n", ParsedMarker.Unquote("\"\\n\""));
        Assert.Equal("\\t", ParsedMarker.Unquote("\"\\\\t\""));
        Assert.Equal("a\"b\\c", ParsedMarker.Unquote("\"a\\\"b\\\\c\""));
        Assert.Throws<FormatException>(() => ParsedMarker.Unquote("\"^\\d+$\""));
        Assert.Equal(@"^\d+$", ParsedMarker.Unquote("`^\\d+$`"));
        Assert.Equal("aéλ😀", ParsedMarker.Unquote("\"\\141\\xc3\\xa9\\u03bb\\U0001f600\""));

        // Literal "null" vs quoted "\"null\""
        Assert.Null(ParsedMarker.ParseLiteralValue("null"));
        Assert.Equal("null", ParsedMarker.ParseLiteralValue("\"null\""));

        // Unquoted single-value markers containing commas
        var pattern = MarkerCommentParser.ParseLine("// +kubebuilder:validation:Pattern=^(a,b)$");
        Assert.NotNull(pattern);
        Assert.Equal("kubebuilder:validation:Pattern", pattern.Name);
        Assert.Equal("^(a,b)$", pattern.PositionalValue);
        Assert.Empty(pattern.Arguments);

        var enumComma = MarkerCommentParser.ParseLine("// +kubebuilder:validation:Enum=a,b;c");
        Assert.NotNull(enumComma);
        Assert.Equal("kubebuilder:validation:Enum", enumComma.Name);
        Assert.Equal("a,b;c", enumComma.PositionalValue);

        var enumBrace = MarkerCommentParser.ParseLine("// +kubebuilder:validation:Enum={alpha,beta}");
        Assert.NotNull(enumBrace);
        Assert.Equal("kubebuilder:validation:Enum", enumBrace.Name);
        Assert.Equal("{alpha,beta}", enumBrace.PositionalValue);
    }

    [Fact]
    public void MarkerExtractor_CapturesCommentsBetweenAttributesAnd3ArgRangeAndBraceEnumAndObjectOverride()
    {
        const string source = """
            using System.ComponentModel.DataAnnotations;
            using System.Text.Json.Serialization;
            using KubeMachinery.Annotations;

            namespace Sample.Markers;

            // +kubebuilder:object:generate=false
            [KubebuilderObject(Root = true)]
            // +kubebuilder:subresource:status
            [KubebuilderUnservedVersion]
            // +kubebuilder:storageversion
            [KubebuilderDeprecatedVersion(Warning = "Old API")]
            public partial class InterleavedType
            {
                // +kubebuilder:validation:Minimum=1
                [JsonPropertyName("budget")]
                // +kubebuilder:validation:Maximum=100
                [Range(typeof(decimal), "0.5", "99.5")]
                // +kubebuilder:default:=10
                public decimal Budget { get; set; }

                // +kubebuilder:validation:Enum={fast,slow}
                [KubebuilderValidation(Schemaless = false)]
                // +kubebuilder:validation:Pattern="^(fast,slow|fast|slow)$"
                public string Mode { get; set; } = "fast";

                [KubebuilderValidation(Schemaless = true)]
                public string? RawBlob { get; set; }
            }
            """;

        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Api/V1/Interleaved.cs"] = source
        });

        var type = loaded.DeclaredTypes.Single(t => t.Name == "InterleavedType");
        var meta = MarkerExtractor.ExtractTypeMetadata(type);

        // Explicit comment generate=false must NOT be overwritten by [KubebuilderObject(Root = true)]
        Assert.True(meta.Object?.Root);
        Assert.False(meta.Object?.GenerateDeepCopy);
        // Comments placed between attributes are all collected
        Assert.True(meta.HasStatusSubresource);
        Assert.True(meta.IsStorageVersion);
        Assert.True(meta.IsUnservedVersion);
        Assert.True(meta.IsDeprecated);
        Assert.Equal("Old API", meta.DeprecationWarning);

        var budgetProp = type.GetMembers("Budget").OfType<Microsoft.CodeAnalysis.IPropertySymbol>().Single();
        var budgetMeta = MarkerExtractor.ExtractPropertyMetadata(budgetProp);
        Assert.Equal("budget", budgetMeta.JsonName);
        // 3-arg Range(typeof(decimal), "0.5", "99.5") applies after comments
        Assert.Equal(0.5, budgetMeta.Validation.Minimum);
        Assert.Equal(99.5, budgetMeta.Validation.Maximum);
        Assert.True(budgetMeta.Validation.HasDefault);
        Assert.Equal(10L, budgetMeta.Validation.DefaultValue);

        var modeProp = type.GetMembers("Mode").OfType<Microsoft.CodeAnalysis.IPropertySymbol>().Single();
        var modeMeta = MarkerExtractor.ExtractPropertyMetadata(modeProp);
        Assert.Equal(new object?[] { "fast", "slow" }, modeMeta.Validation.EnumValues);
        Assert.Equal("^(fast,slow|fast|slow)$", modeMeta.Validation.Pattern);

        var rawProp = type.GetMembers("RawBlob").OfType<Microsoft.CodeAnalysis.IPropertySymbol>().Single();
        var rawMeta = MarkerExtractor.ExtractPropertyMetadata(rawProp);
        Assert.True(rawMeta.Validation.Schemaless);
    }

    [Fact]
    public void SourceLoader_ImplicitUsingsResolveWithoutExplicitUsingDirectives()
    {
        // Note: NO `using System;` or `using System.Collections.Generic;`!
        const string source = """
            namespace Modern.Api.V1;

            public partial class ImplicitSpec
            {
                public List<string> Items { get; set; } = [];
                public Dictionary<string, int> Counts { get; set; } = [];
                public DateTime CreatedAt { get; set; }
                public Guid Id { get; set; }
            }
            """;

        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Api/V1/ImplicitSpec.cs"] = source
        });

        var spec = loaded.DeclaredTypes.Single(t => t.Name == "ImplicitSpec");
        foreach (var prop in spec.GetMembers().OfType<Microsoft.CodeAnalysis.IPropertySymbol>())
        {
            Assert.NotEqual(Microsoft.CodeAnalysis.TypeKind.Error, prop.Type.TypeKind);
        }

        var itemsProp = spec.GetMembers("Items").OfType<Microsoft.CodeAnalysis.IPropertySymbol>().Single();
        Assert.Equal("System.Collections.Generic.List<string>", itemsProp.Type.ToDisplayString());
    }

    [Fact]
    public void SourceLoader_FileLevelMarkersDoNotLeakFromClassOrMethodBodyAndSupportPostNamespaceBlankLine()
    {
        const string noHeaderFile = """
            // +kubebuilder:object:generate=false
            public partial class NoHeaderHelper
            {
                public void DoWork()
                {
                    // +groupName=evil.example.com
                    // +versionName=v99
                }
            }
            """;

        const string postNamespaceFile = """
            namespace PostNs.Api.V1;

            // +groupName=postns.example.com
            // +versionName=v1beta1
            // +kubebuilder:object:generate=true

            public partial class PostNsModel
            {
                public string Name { get; set; } = string.Empty;
            }
            """;

        var loaded = CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/DirA/Helper.cs"] = noHeaderFile,
            ["/workspace/DirB/Model.cs"] = postNamespaceFile
        });

        // DirA: class-level generate=false must NOT leak into directory markers, and method-body +groupName/+versionName ignored
        Assert.Null(loaded.DirectoryMarkers["/workspace/DirA"].GenerateDeepCopy);
        Assert.Null(loaded.DirectoryMarkers["/workspace/DirA"].GroupName);
        Assert.Null(loaded.DirectoryMarkers["/workspace/DirA"].VersionName);

        // DirB: post-namespace markers separated by blank line ARE picked up
        Assert.Equal("postns.example.com", loaded.DirectoryMarkers["/workspace/DirB"].GroupName);
        Assert.Equal("v1beta1", loaded.DirectoryMarkers["/workspace/DirB"].VersionName);
        Assert.True(loaded.DirectoryMarkers["/workspace/DirB"].GenerateDeepCopy);
    }

    [Fact]
    public void SourceLoader_SurfacesSyntaxErrorsAndChecksExcludedDirsRelativeToScanRoot()
    {
        Assert.Throws<InvalidOperationException>(() => CSharpSourceLoader.CompileSources(new Dictionary<string, string>
        {
            ["/workspace/Broken.cs"] = "public class Broken { {{"
        }));

        var nonThrowing = CSharpSourceLoader.CompileSources(
            new Dictionary<string, string> { ["/workspace/Broken.cs"] = "public class Broken { {{" },
            throwOnSyntaxErrors: false);
        Assert.Contains(nonThrowing.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);

        // Scan root under /tmp/bin/project MUST NOT reject Api/Foo.cs because `bin` is above the scan root!
        Assert.True(CSharpSourceLoader.IsEligibleCSharpFile("/tmp/bin/project/Api/V1/Foo.cs", "/tmp/bin/project"));
        Assert.False(CSharpSourceLoader.IsEligibleCSharpFile("/tmp/bin/project/bin/Debug/Foo.cs", "/tmp/bin/project"));
        Assert.False(CSharpSourceLoader.IsEligibleCSharpFile("/tmp/bin/project/obj/Foo.cs", "/tmp/bin/project"));
        Assert.False(CSharpSourceLoader.IsEligibleCSharpFile("/tmp/bin/project/Api/V1/DeepCopy.g.cs", "/tmp/bin/project"));
        Assert.False(CSharpSourceLoader.IsEligibleCSharpFile("/tmp/bin/project/Api/V1/zz_generated.deepcopy.cs", "/tmp/bin/project"));
        Assert.True(CSharpSourceLoader.IsEligibleCSharpFile("/tmp/bin/project/Api/V1/ApiModels.g.cs", "/tmp/bin/project"));
        Assert.False(CSharpSourceLoader.IsEligibleCSharpFile(
            "/tmp/bin/project/Api/V1/CustomCopy.g.cs",
            "/tmp/bin/project",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CustomCopy.g.cs" }));

        // End-to-end Load under /tmp/bin/project via InMemoryFileSystem:
        // non-DeepCopy *.g.cs files MUST be loaded, while DeepCopy.g.cs / zz_generated.deepcopy.cs / configured output file are excluded
        var fs = new KubeMachinery.FileSystem.InMemoryFileSystem("/tmp/bin/project");
        fs.WriteAllText("Api/V1/Good.cs", "namespace Demo; public class Good {}");
        fs.WriteAllText("Api/V1/ApiModels.g.cs", "namespace Demo; public class GeneratedModel {}");
        fs.WriteAllText("Api/V1/DeepCopy.g.cs", "this is invalid {{{");
        fs.WriteAllText("Api/V1/zz_generated.deepcopy.cs", "this is invalid {{{");
        fs.WriteAllText("Api/V1/CustomCopy.g.cs", "this is invalid {{{");
        fs.WriteAllText("bin/Debug/Bad.cs", "this is invalid {{{");
        var loadedFromBinRoot = new CSharpSourceLoader(fs).Load(["./..."], excludedFileNames: ["CustomCopy.g.cs"]);
        Assert.Equal(2, loadedFromBinRoot.SourceFiles.Count);
        Assert.Contains(loadedFromBinRoot.DeclaredTypes, t => t.Name == "Good");
        Assert.Contains(loadedFromBinRoot.DeclaredTypes, t => t.Name == "GeneratedModel");
    }
}
