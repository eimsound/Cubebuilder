using ControllerTools.Cli;
using ControllerTools.Crd;
using ControllerTools.GenAll;
using ControllerTools.Loader;
using KubeMachinery.FileSystem;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace ControllerTools.Tests;

public sealed class ProjectResolutionTests
{
    private const string Widget = """
        namespace My.Api.V1;
        [KubebuilderResource(Group = "example.io", Version = "v1")]
        public partial class Widget : CustomResource<WidgetSpec> { }
        """;

    private const string ApiUsings = "using KubeMachinery.Annotations;\nusing KubeMachinery.Schema;\n";

    private static InMemoryFileSystem Project(string items = "", string properties = "") => Files(
        ("My.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                {properties}
              </PropertyGroup>
              <ItemGroup>{items}</ItemGroup>
            </Project>
            """));

    private static InMemoryFileSystem Files(params (string Path, string Content)[] files)
    {
        var fs = new InMemoryFileSystem("/repo");
        foreach (var (path, content) in files)
        {
            fs.WriteAllText(path, content);
        }

        return fs;
    }

    private static InMemoryFileSystem With(InMemoryFileSystem fs, params (string Path, string Content)[] files)
    {
        foreach (var (path, content) in files)
        {
            fs.WriteAllText(path, content);
        }

        return fs;
    }

    private static string GenerateYaml(IFileSystem fs, string path = "./Api/...", params string[] references) =>
        Assert.Single(new CrdGenerator().Generate(new CSharpSourceLoader(fs).Load([path], referencePaths: references))).YamlContent;

    private static string LoadError(IFileSystem fs, string path = "./Api/...") =>
        Assert.Throws<InvalidOperationException>(() => GenerateYaml(fs, path)).Message;

    private static byte[] Compile(string assemblyName, string source)
    {
        using var stream = new MemoryStream();
        var result = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            CSharpSourceLoader.GetDefaultReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(stream);
        Assert.True(result.Success, string.Join('\n', result.Diagnostics));
        return stream.ToArray();
    }

    [Fact]
    public void RecursivePathsCheckInternalConverterAgainstRootProject()
    {
        const string project = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """;
        var fs = Files(
            ("A/A.csproj", project),
            ("A/First.cs", "namespace A; public class First { }"),
            ("Z/Z.csproj", project),
            ("Z/Widget.cs", ApiUsings + Widget + """

                public partial class WidgetSpec
                {
                    // +kubebuilder:validation:Type=string
                    [System.Text.Json.Serialization.JsonConverter(typeof(ModeConverter))]
                    public Mode Mode { get; set; }
                }
                public enum Mode { One }
                internal sealed class ModeConverter : System.Text.Json.Serialization.JsonStringEnumConverter<Mode> { }
                """));

        var loaded = new CSharpSourceLoader(fs).Load(["./..."]);
        Assert.Equal(2, loaded.Compilations.Count);
        Assert.NotNull(loaded.Compilations[0].GetTypeByMetadataName("A.First"));
        Assert.Contains("mode:", Assert.Single(new CrdGenerator().Generate(loaded)).YamlContent);
    }

    [Fact]
    public void ProjectUsingsAliasesAndConstantsApplyToASubdirectory()
    {
        var fs = With(
            Project(
                """
                <Using Include="KubeMachinery.Annotations" />
                <Using Include="KubeMachinery.Schema" />
                <Using Include="System.Collections.Generic.List&lt;string&gt;" Alias="Names" />
                <Using Include="My.Constants" Static="true" />
                <Using Remove="System.Net.Http" />
                """,
                "<DefineConstants>$(DefineConstants);WITH_COLOR</DefineConstants>"),
            ("Constants.cs", "namespace My; public static class Constants { public const string DefaultMode = \"fast\"; }"),
            ("Api/V1/Widget.cs", Widget + """
                public partial class WidgetSpec
                {
                    public Names Names { get; set; } = [];
                    [KubebuilderDefault(DefaultMode)] public string Mode { get; set; } = "";
                #if WITH_COLOR && NET11_0
                    public string Color { get; set; } = "";
                #endif
                #if WITHOUT_COLOR
                    public string Absent { get; set; } = "";
                #endif
                }
                """));

        var yaml = GenerateYaml(fs);
        Assert.Contains("default: fast", yaml);
        Assert.Contains("color:", yaml);
        Assert.DoesNotContain("absent:", yaml);
        Assert.Contains("type: array", yaml);
    }

    [Fact]
    public void GlobalUsingsFilesAndTypesOutsideThePathAreVisible()
    {
        var fs = With(
            Project(),
            ("GlobalUsings.cs", "global using KubeMachinery.Annotations;\nglobal using KubeMachinery.Schema;\nglobal using My.Shared;"),
            ("Shared/Port.cs", "namespace My.Shared; public class Port { public int Number { get; set; } }"),
            ("Api/V1/Widget.cs", Widget + "public partial class WidgetSpec { public Port? Port { get; set; } }"));

        Assert.Contains("number:", GenerateYaml(fs));
    }

    [Fact]
    public void DirectoryBuildPropsContributesUsings()
    {
        var fs = With(
            Files(
                ("src/My/My.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />"),
                ("Directory.Build.props", """
                    <Project>
                      <PropertyGroup><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
                      <ItemGroup>
                        <Using Include="KubeMachinery.Annotations" />
                        <Using Include="KubeMachinery.Schema" />
                      </ItemGroup>
                    </Project>
                    """)),
            ("src/My/Api/Widget.cs", Widget + "public partial class WidgetSpec { public List<int> Sizes { get; set; } = []; }"));

        Assert.Contains("sizes:", GenerateYaml(fs, "./src/My/Api/..."));
    }

    [Fact]
    public void ExcludedFilesAndTestProjectsAreNotScannedUnlessNamed()
    {
        const string spec = "public partial class WidgetSpec { }";
        var fs = With(
            Project("<Compile Remove=\"Legacy/**\" />", "<DefaultItemExcludes>$(DefaultItemExcludes);Old/**</DefaultItemExcludes>"),
            ("Api/V1/Widget.cs", ApiUsings + Widget + spec),
            ("Legacy/Legacy.cs", ApiUsings + Widget.Replace("Widget", "Legacy") + spec.Replace("Widget", "Legacy")),
            ("Old/Widget.cs", ApiUsings + Widget + spec),
            ("Tests/Fixture.cs", ApiUsings + Widget.Replace("Widget", "Fixture") + spec.Replace("Widget", "Fixture")),
            ("My.Tests/Other.cs", ApiUsings + Widget.Replace("Widget", "Other") + spec.Replace("Widget", "Other")));

        var loader = new CSharpSourceLoader(fs);
        Assert.Equal(["/repo/Api/V1/Widget.cs"], loader.Load(["./..."]).SourceFiles.Select(f => f.FilePath));
        Assert.Equal(["/repo/Tests/Fixture.cs"], loader.Load(["./Tests/..."]).SourceFiles.Select(f => f.FilePath));
        Assert.Equal(["/repo/My.Tests/Other.cs"], loader.Load(["./My.Tests/..."]).SourceFiles.Select(f => f.FilePath));
        Assert.Equal(["/repo/Legacy/Legacy.cs"], loader.Load(["./Legacy/..."]).SourceFiles.Select(f => f.FilePath));
    }

    [Fact]
    public void ProjectReferencesResolveFromSourcesOrBuildOutput()
    {
        const string port = "namespace Shared; public class Port { public int Number { get; set; } }";
        const string api = "using Shared;\n" + ApiUsings + Widget + "public partial class WidgetSpec { public Port? Port { get; set; } }";
        const string reference = "<ProjectReference Include=\"..\\Shared\\Shared.csproj\" />";
        const string shared = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>";
        var main = $"<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>{reference}</ItemGroup></Project>";

        var fromSource = Files(
            ("Main/Main.csproj", main), ("Shared/Shared.csproj", shared), ("Shared/Port.cs", port), ("Main/Api/Widget.cs", api));
        Assert.Contains("number:", GenerateYaml(fromSource, "./Main/Api/..."));

        var fromOutput = Files(("Main/Main.csproj", main), ("Shared/Shared.csproj", shared), ("Main/Api/Widget.cs", api));
        Assert.Contains("dotnet build", LoadError(fromOutput, "./Main/Api/..."));
        fromOutput.WriteAllBytes("Shared/bin/Debug/net11.0/Shared.dll", Compile("Shared", port));
        Assert.Contains("number:", GenerateYaml(fromOutput, "./Main/Api/..."));
    }

    [Fact]
    public void PackagesResolveThroughAssetsAndMissingRestoreIsExplained()
    {
        var fs = With(
            Project("<PackageReference Include=\"Vendor.Types\" Version=\"1.2.3\" /><PackageReference Include=\"Unused.Runtime\" />"),
            ("Api/V1/Widget.cs", "using Vendor;\n" + ApiUsings + Widget + "public partial class WidgetSpec { public Port? Port { get; set; } }"));

        var error = LoadError(fs);
        Assert.Contains("Port", error);
        Assert.Contains("/repo/Api/V1/Widget.cs:", error);
        Assert.Contains("Vendor.Types", error);
        Assert.Contains("dotnet restore", error);

        fs.WriteAllText("obj/project.assets.json", """
            {
              "version": 3,
              "targets": { "net11.0": { "Vendor.Types/1.2.3": { "type": "package", "compile": { "lib/net11.0/Vendor.Types.dll": {} } } } },
              "libraries": { "Vendor.Types/1.2.3": { "type": "package", "path": "vendor.types/1.2.3" } },
              "packageFolders": { "/packages/": {} }
            }
            """);
        fs.WriteAllBytes(
            "/packages/vendor.types/1.2.3/lib/net11.0/Vendor.Types.dll",
            Compile("Vendor.Types", "namespace Vendor { public class Port { public int Number { get; set; } } }"));
        Assert.Contains("number:", GenerateYaml(fs));
    }

    [Fact]
    public void UnrestoredPackagesAreToleratedWhenNoApiTypeNeedsThem()
    {
        var fs = With(
            Project("<PackageReference Include=\"ControllerRuntime\" /><PackageReference Include=\"Vendor.Types\" />"),
            ("Program.cs", "using Vendor; Vendor.Runner.Run();"),
            ("Api/V1/Widget.cs", ApiUsings + Widget + "public partial class WidgetSpec { }"));

        Assert.Contains("kind: Widget", GenerateYaml(fs));
        Assert.Contains("kind: Widget", GenerateYaml(fs, "./..."));
    }

    [Theory]
    [InlineData("[KubebuilderResource(Group = \"example.io\")] public partial class Widget { }")]
    [InlineData("public class Widget { [KubebuilderValidation(Minimum = 1)] public int A { get; set; } }")]
    [InlineData("public class Widget { [KubeMachinery.Annotations.KubebuilderTypo] public int A { get; set; } }")]
    public void UnresolvedMarkerAttributeIsRejectedWithItsLocation(string source)
    {
        var fs = Files(("Api/Widget.cs", "namespace My;\n" + source));
        var error = Assert.Throws<InvalidOperationException>(() => new CSharpSourceLoader(fs).Load(["./..."])).Message;
        Assert.Contains("/repo/Api/Widget.cs:2", error);
        Assert.Contains("Kubebuilder", error);
    }

    [Fact]
    public void ReferencesOptionLoadsAssembliesAndDirectories()
    {
        var fs = Files(("Api/V1/Widget.cs",
            "using Vendor;\n" + ApiUsings + Widget + "public partial class WidgetSpec { public Port? Port { get; set; } }"));
        fs.WriteAllBytes("libs/Vendor.Types.dll",
            Compile("Vendor.Types", "namespace Vendor { public class Port { public int Number { get; set; } } }"));

        Assert.Contains("references=", LoadError(fs));
        Assert.Contains("number:", GenerateYaml(fs, "./Api/...", "libs"));
        Assert.Contains("number:", GenerateYaml(fs, "./Api/...", "libs/Vendor.Types.dll"));

        var output = new StringWriter();
        var error = new StringWriter();
        Assert.Equal(0, ControllerGenCli.Run(["crd", "paths=./Api/...", "references=libs;libs/Vendor.Types.dll", "output:stdout"], fs, output, error));
        Assert.Contains("number:", output.ToString());
        Assert.Equal(1, ControllerGenCli.Run(["crd", "paths=./Api/...", "references=missing.dll", "output:none"], fs, output, error));
        Assert.Contains("missing.dll", error.ToString());
        Assert.Equal(1, ControllerGenCli.Run(["crd", "references="], fs, output, error));
        Assert.Contains("'references='", error.ToString());
    }

    [Theory]
    [InlineData("./Missing/...")]
    [InlineData("./Empty/...")]
    [InlineData("./Empty/README.md")]
    public void PathWithoutSourcesIsRejected(string path)
    {
        var fs = Files(("Empty/README.md", "nothing"), ("Api/Widget.cs", "class Widget;"));
        Assert.ThrowsAny<Exception>(() => new CSharpSourceLoader(fs).Load(["./Api/...", path]));
        var error = new StringWriter();
        Assert.Equal(1, ControllerGenCli.Run(["crd", $"paths={path}", "output:none"], fs, TextWriter.Null, error));
        Assert.Contains("Error:", error.ToString());
    }

    [Fact]
    public void RegeneratingIgnoresPreviousOutputEvenWhenItIsOutsideThePath()
    {
        var fs = With(
            Project(),
            ("Api/V1/Widget.cs", ApiUsings + Widget + "public partial class WidgetSpec { public List<string> Tags { get; set; } = []; }"));
        var options = new GenAllOptions { GenerateObject = true };
        options.Paths.Add("./Api/...");
        options.OutputRules.Default = new OutputToArtifactConfig("config");

        var first = Assert.Single(new GenAllRunner(fs).Run(options).DeepCopyFiles).Content;
        fs.WriteAllText("Other/DeepCopy.g.cs", first);
        Assert.Equal(first, Assert.Single(new GenAllRunner(fs).Run(options).DeepCopyFiles).Content);
    }

    [Fact]
    public void NuGetAssetsRespectFileSystemConfinementAndRejectTraversalPaths()
    {
        var backing = new InMemoryFileSystem("/");
        backing.WriteAllBytes(
            "/outside/vendor.types/1.0.0/lib/net11.0/Vendor.Types.dll",
            Compile("Vendor.Types", "namespace Vendor { public class Port { public int Number { get; set; } } }"));
        backing.WriteAllText("/repo/My.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
              <ItemGroup><PackageReference Include="Vendor.Types" Version="1.0.0" /></ItemGroup>
            </Project>
            """);
        backing.WriteAllText("/repo/Api/V1/Widget.cs",
            "using Vendor;\n" + ApiUsings + Widget + "public partial class WidgetSpec { public Port? Port { get; set; } }");
        backing.WriteAllText("/repo/obj/project.assets.json", """
            {
              "version": 3,
              "targets": { "net11.0": { "Vendor.Types/1.0.0": { "type": "package", "compile": { "lib/net11.0/Vendor.Types.dll": {} } } } },
              "libraries": { "Vendor.Types/1.0.0": { "type": "package", "path": "vendor.types/1.0.0" } },
              "packageFolders": { "/outside/": {} }
            }
            """);

        // ScopedFileSystem rooted at /repo must NOT read /outside
        var scoped = new ScopedFileSystem(backing, "/repo");
        Assert.Throws<InvalidOperationException>(() => GenerateYaml(scoped, "Api/..."));

        // Traversal in library path or compile asset path is rejected
        var badLibPath = With(
            Project("<PackageReference Include=\"Vendor.Types\" Version=\"1.0.0\" />"),
            ("Api/V1/Widget.cs", ApiUsings + Widget + "public partial class WidgetSpec { }"),
            ("obj/project.assets.json", """
                {
                  "version": 3,
                  "targets": { "net11.0": { "Vendor.Types/1.0.0": { "type": "package", "compile": { "lib/net11.0/Vendor.Types.dll": {} } } } },
                  "libraries": { "Vendor.Types/1.0.0": { "type": "package", "path": "../../outside" } },
                  "packageFolders": { "/packages/": {} }
                }
                """));
        Assert.Contains("library path", LoadError(badLibPath));

        var badCompilePath = With(
            Project("<PackageReference Include=\"Vendor.Types\" Version=\"1.0.0\" />"),
            ("Api/V1/Widget.cs", ApiUsings + Widget + "public partial class WidgetSpec { }"),
            ("obj/project.assets.json", """
                {
                  "version": 3,
                  "targets": { "net11.0": { "Vendor.Types/1.0.0": { "type": "package", "compile": { "../../Vendor.Types.dll": {} } } } },
                  "libraries": { "Vendor.Types/1.0.0": { "type": "package", "path": "vendor.types/1.0.0" } },
                  "packageFolders": { "/packages/": {} }
                }
                """));
        Assert.Contains("compile asset path", LoadError(badCompilePath));
    }

    [Fact]
    public void MultiTargetFrameworkSelectsMatchingNet11AndRejectsMismatchedAssetTarget()
    {
        var fs = Files(
            ("My.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFrameworks>net10.0;net11.0</TargetFrameworks>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                  <ItemGroup Condition="'$(TargetFramework)' == 'net11.0'">
                    <PackageReference Include="Vendor.Types" Version="1.0.0" />
                  </ItemGroup>
                </Project>
                """),
            ("Api/V1/Widget.cs", "using Vendor;\n" + ApiUsings + Widget + """
                public partial class WidgetSpec
                {
                #if NET11_0
                    public Port? ModernPort { get; set; }
                #endif
                }
                """),
            ("obj/project.assets.json", """
                {
                  "version": 3,
                  "targets": { "net8.0": { "Vendor.Types/1.0.0": { "type": "package", "compile": { "lib/net8.0/Vendor.Types.dll": {} } } } },
                  "libraries": { "Vendor.Types/1.0.0": { "type": "package", "path": "vendor.types/1.0.0" } },
                  "packageFolders": { "/packages/": {} }
                }
                """));
        fs.WriteAllBytes(
            "/packages/vendor.types/1.0.0/lib/net8.0/Vendor.Types.dll",
            Compile("Vendor.Types", "namespace Vendor { public class Port { public int Number { get; set; } } }"));

        // Mismatched net8.0 target must NOT silently satisfy net11.0
        var mismatch = LoadError(fs);
        Assert.Contains("net11.0", mismatch);

        fs.WriteAllText("obj/project.assets.json", """
            {
              "version": 3,
              "targets": {
                "net10.0": {},
                "net11.0": { "Vendor.Types/1.0.0": { "type": "package", "compile": { "lib/net11.0/Vendor.Types.dll": {} } } }
              },
              "libraries": { "Vendor.Types/1.0.0": { "type": "package", "path": "vendor.types/1.0.0" } },
              "packageFolders": { "/packages/": {} }
            }
            """);
        fs.WriteAllBytes(
            "/packages/vendor.types/1.0.0/lib/net11.0/Vendor.Types.dll",
            Compile("Vendor.Types", "namespace Vendor { public class Port { public int Number { get; set; } } }"));

        var yaml = GenerateYaml(fs);
        Assert.Contains("modernPort:", yaml);
        Assert.Contains("number:", yaml);
    }

    [Fact]
    public void UnresolvedMarkerAttributeInReachableSupportSourceIsRejected()
    {
        var fs = With(
            Project(),
            ("Shared/CommonSpec.cs", """
                namespace My.Shared;
                public class CommonSpec
                {
                    [KubebuilderValidation(Minimum = 1)]
                    public int Replicas { get; set; }
                }
                """),
            ("Api/V1/Widget.cs", "using My.Shared;\n" + ApiUsings + """
                namespace My.Api.V1;
                [KubebuilderResource(Group = "example.io", Version = "v1")]
                public partial class Widget : CustomResource<CommonSpec> { }
                """));

        var error = LoadError(fs, "./Api/...");
        Assert.Contains("/repo/Shared/CommonSpec.cs:4", error);
        Assert.Contains("KubebuilderValidation", error);

        // Unresolved [JsonInclude] on a support-source field is caught before field filtering
        var fieldFs = With(
            Project(),
            ("Shared/FieldSpec.cs", """
                namespace My.Shared;
                public class FieldSpec
                {
                    [JsonInclude]
                    public int Count;
                }
                """),
            ("Api/V1/Widget.cs", "using My.Shared;\n" + ApiUsings + """
                namespace My.Api.V1;
                [KubebuilderResource(Group = "example.io", Version = "v1")]
                public partial class Widget : CustomResource<FieldSpec> { }
                """));
        var fieldErr = LoadError(fieldFs, "./Api/...");
        Assert.Contains("/repo/Shared/FieldSpec.cs:4", fieldErr);
        Assert.Contains("JsonInclude", fieldErr);

        // Non-root JSON fallback DTO in support sources with unresolved [JsonInclude] is also caught by DeepCopyGenerator
        var fallbackFs = With(
            Project(),
            ("Shared/FallbackDto.cs", """
                namespace My.Shared;
                public class FallbackDto
                {
                    [JsonInclude]
                    public int Count;
                }
                """),
            ("Api/V1/Holder.cs", "using My.Shared;\n" + ApiUsings + """
                namespace My.Api.V1;
                [KubebuilderObject(Root = false, GenerateDeepCopy = true)]
                public partial class Holder { public FallbackDto? Dto { get; set; } }
                """));
        var fallbackErr = Assert.Throws<InvalidOperationException>(() =>
            new ControllerTools.DeepCopy.DeepCopyGenerator().Generate(new CSharpSourceLoader(fallbackFs).Load(["./Api/..."]))).Message;
        Assert.Contains("/repo/Shared/FallbackDto.cs:4", fallbackErr);
        Assert.Contains("JsonInclude", fallbackErr);
    }

    [Fact]
    public void DirectoryBuildPropsConditionsSeeSelectedMultiTargetFramework()
    {
        var fs = Files(
            ("Directory.Build.props", """
                <Project>
                  <PropertyGroup>
                    <TargetFrameworks>net10.0</TargetFrameworks>
                    <SupportedFrameworks>net10.0;net11.0</SupportedFrameworks>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                  <PropertyGroup Condition="'$(TargetFramework)' == 'net11.0'">
                    <DefineConstants>$(DefineConstants);FROM_PROPS_NET11</DefineConstants>
                  </PropertyGroup>
                </Project>
                """),
            ("src/App/App.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFrameworks>$(SupportedFrameworks)</TargetFrameworks>
                  </PropertyGroup>
                </Project>
                """),
            ("src/App/Api/Widget.cs", ApiUsings + Widget + """
                public partial class WidgetSpec
                {
                #if FROM_PROPS_NET11
                    public int EnabledFromProps { get; set; }
                #endif
                }
                """));

        var yaml = GenerateYaml(fs, "./src/App/Api/...");
        Assert.Contains("enabledFromProps:", yaml);
    }

    // --- Wave 2 Parity: Unresolved Intermediate CRD Base, ProjectReference DeepCopy/IVT, NuGet Precedence, AspNetCore & Multi-Project Isolation ---

    [Fact]
    public void UnresolvedIntermediateCrdBaseThrowsWhileUnresolvedControllerInterfaceIsIgnored()
    {
        // Unresolved non-API interface (e.g. IReconciler before dotnet restore) does not block CRD generation
        var okFs = Files(
            ("Api/V1/Widget.cs", ApiUsings + Widget + "public partial class WidgetSpec { public int Count { get; set; } }"),
            ("Controllers/WidgetReconciler.cs", "namespace My.Controllers; public class WidgetReconciler : IMissingReconciler { }"));
        Assert.Contains("count:", GenerateYaml(okFs, "./..."));

        // Unresolved intermediate CRD base class MUST fail loudly (both with and without explicit [KubebuilderObject(Root = true)])
        var brokenFs = Files(
            ("Api/V1/Widget.cs", ApiUsings + """
                namespace My.Api.V1;
                [KubebuilderObject(Root = true)]
                [KubebuilderResource(Group = "example.io", Version = "v1")]
                public partial class Widget : MissingIntermediateCrdBase { }
                """));
        Assert.Contains("MissingIntermediateCrdBase", LoadError(brokenFs, "./Api/..."));

        var brokenImplicitRootFs = Files(
            ("Api/V1/GroupVersionInfo.cs", "// +groupName=example.io\n// +versionName=v1\n"),
            ("Api/V1/Widget.cs", """
                namespace My.Api.V1;
                public partial class Widget : MissingIntermediateCrdBase { }
                """));
        Assert.Contains("MissingIntermediateCrdBase", LoadError(brokenImplicitRootFs, "./Api/..."));
    }

    [Fact]
    public void ReferencedProjectSourceCompilationIncludesExistingDeepCopyAndInternalsVisibleTo()
    {
        var fs = Files(
            ("Shared/Shared.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net11.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                  <ItemGroup>
                    <InternalsVisibleTo Include="Operator" />
                  </ItemGroup>
                </Project>
                """),
            ("Shared/obj/Debug/net11.0/Shared.AssemblyInfo.cs", """
                [assembly: System.Reflection.AssemblyCompany("Operator")]
                [assembly: System.Reflection.AssemblyMetadata("TestMeta", "1")]
                """),
            ("Shared/SharedItem.cs", """
                using KubeMachinery.Annotations;
                namespace Shared;

                [KubebuilderObject(GenerateDeepCopy = true)]
                public partial class SharedItem
                {
                    public string Label { get; set; } = "";
                }

                [KubebuilderObject(GenerateDeepCopy = true)]
                public sealed partial class SealedSharedItem
                {
                    public string Tag { get; set; } = "";
                }

                internal class InternalPayload
                {
                    public int SecretCode { get; set; }
                }
                """),
            ("Shared/DeepCopy.g.cs", """
                namespace Shared;
                public partial class SharedItem : global::KubeMachinery.Schema.IDeepCopyable<SharedItem>
                {
                    public SharedItem DeepCopy() => new SharedItem { Label = this.Label };
                    public virtual object DeepCopyObject() => DeepCopy();
                }
                public sealed partial class SealedSharedItem : global::KubeMachinery.Schema.IDeepCopyable<SealedSharedItem>
                {
                    public SealedSharedItem DeepCopy() => new SealedSharedItem { Tag = this.Tag };
                    public object DeepCopyObject() => DeepCopy();
                }
                """),
            ("Operator/Operator.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net11.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="../Shared/Shared.csproj" />
                  </ItemGroup>
                </Project>
                """),
            ("Operator/Api/V1/Widget.cs", ApiUsings + """
                using Shared;
                namespace Operator.Api.V1;

                [KubebuilderObject(Root = true)]
                [KubebuilderResource(Group = "example.io", Version = "v1")]
                public partial class Widget : CustomResource<WidgetSpec> { }

                public partial class WidgetSpec
                {
                    public SharedItem? Item { get; set; }
                    public SealedSharedItem? SealedItem { get; set; }
                    internal InternalPayload? InternalInfo { get; set; }
                }
                """),
            // Target project's own stale DeepCopy.g.cs MUST still be excluded!
            ("Operator/Api/V1/DeepCopy.g.cs", "this stale file in target project must be ignored {{{"));

        var loaded = new CSharpSourceLoader(fs).Load(["./Operator/Api/..."]);
        var generated = Assert.Single(new ControllerTools.DeepCopy.DeepCopyGenerator().Generate(loaded)).Content;

        // Because Shared/DeepCopy.g.cs was included in the ProjectReference compilation, SharedItem & SealedSharedItem implement IDeepCopyable<T>
        // instead of falling back to KubeJsonSerializer.Deserialize!
        Assert.Contains("((global::KubeMachinery.Schema.IDeepCopyable)this.Item).DeepCopyObject()", generated);
        Assert.Contains("this.SealedItem.DeepCopy()", generated);
        Assert.DoesNotContain("KubeJsonSerializer.Deserialize<global::Shared.SharedItem>", generated);
        Assert.DoesNotContain("KubeJsonSerializer.Deserialize<global::Shared.SealedSharedItem>", generated);
        // And because <InternalsVisibleTo Include="Operator" /> gave Operator access to Shared's internals, InternalPayload is accessible!
        Assert.Contains("typeof(global::Shared.InternalPayload)", generated);
    }

    [Fact]
    public void UserNuGetOverridesBundledKubernetesClientCrossOsAssetsFallBackAndToolDllsDoNotLeak()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.False(string.IsNullOrWhiteSpace(userProfile));
        var fallbackRoot = Path.Combine(userProfile, ".nuget", "packages").Replace('\\', '/').TrimEnd('/');

        // Compile a synthetic newer KubernetesClient.dll that defines V1FutureWorkload alongside V1ObjectMeta & IKubernetesObject<T>
        var customK8sDll = CompileWithCoreOnly("KubernetesClient", """
            namespace k8s
            {
                public interface IKubernetesObject { string ApiVersion { get; set; } string Kind { get; set; } }
                public interface IKubernetesObject<TMetadata> : IKubernetesObject { TMetadata Metadata { get; set; } }
            }
            namespace k8s.Models
            {
                public class V1ObjectMeta { public string? Name { get; set; } }
                public class KubernetesEntityAttribute : System.Attribute
                {
                    public string Group { get; set; } = "";
                    public string ApiVersion { get; set; } = "";
                    public string Kind { get; set; } = "";
                    public string PluralName { get; set; } = "";
                }
                public class V1FutureWorkload
                {
                    public string QuantumProfile { get; set; } = "";
                }
            }
            """);

        // Windows C:\Users\ci\.nuget\packages\ in project.assets.json must gracefully skip on Linux and fall back to ~/.nuget/packages!
        var fs = With(
            Project("<PackageReference Include=\"KubernetesClient\" Version=\"99.0.0\" />"),
            ("obj/project.assets.json", """
                {
                  "version": 3,
                  "targets": {
                    "net11.0": {
                      "KubernetesClient/99.0.0": {
                        "type": "package",
                        "compile": { "lib/net11.0/KubernetesClient.dll": {} }
                      }
                    }
                  },
                  "libraries": {
                    "KubernetesClient/99.0.0": {
                      "type": "package",
                      "path": "kubernetesclient/99.0.0"
                    }
                  },
                  "packageFolders": {
                    "C:\\Users\\ci\\.nuget\\packages\\": {}
                  }
                }
                """),
            ("Api/V1/Widget.cs", ApiUsings + """
                using k8s.Models;
                namespace My.Api.V1;
                [KubebuilderResource(Group = "example.io", Version = "v1")]
                public partial class Widget : CustomResource<WidgetSpec> { }
                public partial class WidgetSpec
                {
                    public V1FutureWorkload? Future { get; set; }
                }
                """));
        fs.WriteAllBytes($"{fallbackRoot}/kubernetesclient/99.0.0/lib/net11.0/KubernetesClient.dll", customK8sDll);

        var loaded = new CSharpSourceLoader(fs).Load(["./Api/..."]);
        var yaml = Assert.Single(new CrdGenerator().Generate(loaded)).YamlContent;
        Assert.Contains("quantumProfile:", yaml);

        // Verify controller-gen's own internal dependencies (ControllerTools, Microsoft.CodeAnalysis, YamlDotNet) never leak into user compilations
        var comp = loaded.Compilation;
        Assert.Null(comp.GetTypeByMetadataName("ControllerTools.Crd.CrdGenerator"));
        Assert.Null(comp.GetTypeByMetadataName("Microsoft.CodeAnalysis.CSharp.CSharpCompilation"));
        Assert.Null(comp.GetTypeByMetadataName("YamlDotNet.Serialization.Serializer"));
    }

    [Fact]
    public void AspNetCoreSharedFrameworkAndMultiProjectGlobalUsingsIsolationWork()
    {
        // 1. Sdk="Microsoft.NET.Sdk.Web" resolves Microsoft.AspNetCore.App shared framework assemblies when installed on host
        var webFs = Files(
            ("WebOp.csproj", """
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <PropertyGroup>
                    <TargetFramework>net11.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                </Project>
                """),
            ("Api/V1/Widget.cs", ApiUsings + Widget + """
                public partial class WidgetSpec
                {
                    public int HttpOk { get; set; } = Microsoft.AspNetCore.Http.StatusCodes.Status200OK;
                }
                """));
        var webLoaded = new CSharpSourceLoader(webFs).Load(["./Api/..."]);
        Assert.NotNull(webLoaded.Compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Http.StatusCodes"));
        Assert.Contains("httpOk:", Assert.Single(new CrdGenerator().Generate(webLoaded)).YamlContent);

        // 2. Two sibling .csproj files loaded via paths=./... keep conflicting GlobalUsings and internal types completely isolated
        var multiFs = Files(
            ("ProjA/ProjA.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net11.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                </Project>
                """),
            ("ProjA/GlobalUsings.cs", "global using AliasValue = System.String;"),
            ("ProjA/InternalHelper.cs", "namespace SharedInternal; internal class Helper { public string Text { get; set; } = \"\"; }"),
            ("ProjA/Api/Alpha.cs", ApiUsings + """
                namespace Alpha.Api.V1;
                [KubebuilderObject(Root = true)]
                [KubebuilderResource(Group = "alpha.io", Version = "v1")]
                public partial class AlphaRes : CustomResource<AlphaSpec> { }
                public partial class AlphaSpec
                {
                    public AliasValue Val { get; set; } = "";
                }
                """),
            ("ProjB/ProjB.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net11.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                </Project>
                """),
            ("ProjB/GlobalUsings.cs", "global using AliasValue = System.Int32;"),
            ("ProjB/InternalHelper.cs", "namespace SharedInternal; internal class Helper { public int Number { get; set; } }"),
            ("ProjB/Api/Beta.cs", ApiUsings + """
                namespace Beta.Api.V1;
                [KubebuilderObject(Root = true)]
                [KubebuilderResource(Group = "beta.io", Version = "v1")]
                public partial class BetaRes : CustomResource<BetaSpec> { }
                public partial class BetaSpec
                {
                    public AliasValue Val { get; set; }
                }
                """));

        var multiLoaded = new CSharpSourceLoader(multiFs).Load(["./..."]);
        Assert.Equal(2, multiLoaded.Compilations.Count);
        var crds = new CrdGenerator().Generate(multiLoaded);
        Assert.Equal(2, crds.Count);

        var alphaYaml = crds.Single(c => c.Kind == "AlphaRes").YamlContent;
        var betaYaml = crds.Single(c => c.Kind == "BetaRes").YamlContent;
        Assert.Contains("val:\n                type: string", alphaYaml);
        Assert.Contains("val:\n                format: int32\n                type: integer", betaYaml);

        var deepCopies = new ControllerTools.DeepCopy.DeepCopyGenerator().Generate(multiLoaded);
        Assert.Equal(2, deepCopies.Count);
    }

    [Fact]
    public void TransitiveProjectReferenceChainResolvesLeafModelsInIntermediateAndTopProjectsWithoutRedundantRecompilation()
    {
        var fs = Files(
            ("Core/Core.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net11.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                </Project>
                """),
            ("Core/CoreModels.cs", """
                namespace Core.Models;

                public static class CoreDefaults
                {
                    public const int DefaultPort = 8080;
                }

                public enum CoreProtocol
                {
                    Http,
                    Grpc
                }

                public class CoreEndpoint
                {
                    public string Host { get; set; } = "";
                    public CoreProtocol Protocol { get; set; }
                }
                """),
            ("Middle/Middle.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net11.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="../Core/Core.csproj" />
                  </ItemGroup>
                </Project>
                """),
            ("Middle/MiddleModels.cs", """
                using System.ComponentModel.DataAnnotations;
                using Core.Models;
                using KubeMachinery.Annotations;

                namespace Middle.Models;

                public class MiddleService : CoreEndpoint
                {
                    [KubebuilderDefault(CoreDefaults.DefaultPort)]
                    [Range(1, 65535)]
                    public int Port { get; set; }
                }
                """),
            ("Sibling/Sibling.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net11.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="../Core/Core.csproj" />
                  </ItemGroup>
                </Project>
                """),
            ("Sibling/SiblingModels.cs", """
                using Core.Models;

                namespace Sibling.Models;

                public class SiblingRoute
                {
                    public CoreEndpoint Target { get; set; } = new();
                }
                """),
            ("Top/Top.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net11.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="../Middle/Middle.csproj" />
                    <ProjectReference Include="../Sibling/Sibling.csproj" />
                  </ItemGroup>
                </Project>
                """),
            ("Top/Api/V1/Gateway.cs", ApiUsings + """
                using Core.Models;
                using Middle.Models;
                using Sibling.Models;

                namespace Top.Api.V1;

                [KubebuilderObject(Root = true)]
                [KubebuilderResource(Group = "mesh.example.io", Version = "v1")]
                public partial class Gateway : CustomResource<GatewaySpec> { }

                public partial class GatewaySpec
                {
                    public MiddleService Primary { get; set; } = new();
                    public SiblingRoute? SecondaryRoute { get; set; }
                    public CoreEndpoint? Fallback { get; set; }
                }
                """));

        var countingFs = new CountingFileSystem(fs);
        var loaded = new CSharpSourceLoader(countingFs).Load(["./Top/Api/..."]);
        // CoreModels.cs is read and compiled once and cached across Middle, Sibling, and Top
        Assert.Equal(1, countingFs.ReadCount("/repo/Core/CoreModels.cs"));

        var crd = Assert.Single(new CrdGenerator().Generate(loaded));
        Assert.Contains("host:", crd.YamlContent);
        Assert.Contains("protocol:", crd.YamlContent);
        Assert.Contains("secondaryRoute:", crd.YamlContent);
        Assert.Contains("default: 8080", crd.YamlContent);
        Assert.Contains("Grpc", crd.YamlContent);

        var deepCopies = new ControllerTools.DeepCopy.DeepCopyGenerator().Generate(loaded);
        Assert.Single(deepCopies);
        Assert.Contains("typeof(global::Middle.Models.MiddleService)", deepCopies[0].Content);
        Assert.Contains("typeof(global::Sibling.Models.SiblingRoute)", deepCopies[0].Content);
        Assert.Contains("typeof(global::Core.Models.CoreEndpoint)", deepCopies[0].Content);
    }

    private sealed class CountingFileSystem(IFileSystem inner) : IFileSystem
    {
        private readonly Dictionary<string, int> _textReads = new(StringComparer.Ordinal);

        public int ReadCount(string path) => _textReads.GetValueOrDefault(inner.GetFullPath(path));
        public bool FileExists(string path) => inner.FileExists(path);
        public bool DirectoryExists(string path) => inner.DirectoryExists(path);
        public void CreateDirectory(string path) => inner.CreateDirectory(path);
        public string ReadAllText(string path)
        {
            var full = inner.GetFullPath(path);
            _textReads[full] = _textReads.GetValueOrDefault(full) + 1;
            return inner.ReadAllText(path);
        }

        public byte[] ReadAllBytes(string path) => inner.ReadAllBytes(path);
        public void WriteAllText(string path, string content) => inner.WriteAllText(path, content);
        public void WriteAllBytes(string path, byte[] bytes) => inner.WriteAllBytes(path, bytes);
        public void DeleteFile(string path) => inner.DeleteFile(path);
        public void DeleteDirectory(string path, bool recursive = false) => inner.DeleteDirectory(path, recursive);
        public IEnumerable<string> EnumerateFiles(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly) =>
            inner.EnumerateFiles(path, searchPattern, searchOption);
        public IEnumerable<string> EnumerateDirectories(string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly) =>
            inner.EnumerateDirectories(path, searchPattern, searchOption);
        public string GetFullPath(string path) => inner.GetFullPath(path);
        public string GetCurrentDirectory() => inner.GetCurrentDirectory();
        public void SetExecutable(string path) => inner.SetExecutable(path);
        public bool IsExecutable(string path) => inner.IsExecutable(path);
        public string CreateTempDirectory(string prefix = "cubebuilder-") => inner.CreateTempDirectory(prefix);
    }

    private static byte[] CompileWithCoreOnly(string assemblyName, string source)
    {
        var coreRefs = CSharpSourceLoader.GetDefaultReferences()
            .Where(r => r is PortableExecutableReference pe &&
                        !string.IsNullOrEmpty(pe.FilePath) &&
                        !Path.GetFileNameWithoutExtension(pe.FilePath).Equals("KubernetesClient", StringComparison.OrdinalIgnoreCase) &&
                        !Path.GetFileNameWithoutExtension(pe.FilePath).Equals("KubeMachinery", StringComparison.OrdinalIgnoreCase))
            .ToList();
        using var stream = new MemoryStream();
        var result = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            coreRefs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(stream);
        Assert.True(result.Success, string.Join('\n', result.Diagnostics));
        return stream.ToArray();
    }
}
