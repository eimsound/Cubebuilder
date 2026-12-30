using System.Reflection;
using System.Runtime.Loader;
using ControllerTools.DeepCopy;
using ControllerTools.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace ControllerTools.Tests;

/// <summary>
/// Generates DeepCopy code for a source text, compiles both with the real System.Text.Json source generator, and loads the result.
/// </summary>
internal sealed class GeneratedCode : IDisposable
{
    private static readonly Lazy<IIncrementalGenerator> StjSourceGenerator = new(LoadStjSourceGenerator);
    private static readonly CSharpParseOptions ParseOptions =
        CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);

    private readonly AssemblyLoadContext _context;

    public string Content { get; }
    public Assembly Assembly { get; }

    private GeneratedCode(string content, AssemblyLoadContext context, Assembly assembly)
    {
        Content = content;
        _context = context;
        Assembly = assembly;
    }

    public static string Generate(string source, IEnumerable<MetadataReference>? extraReferences = null) =>
        string.Join('\n', new DeepCopyGenerator().Generate(Load(source, extraReferences)).Select(f => f.Content));

    public static LoadedCompilation Load(string source, IEnumerable<MetadataReference>? extraReferences = null) =>
        CSharpSourceLoader.CompileSources(
            new Dictionary<string, string> { ["/workspace/Api/V1/Types.cs"] = source },
            extraReferences: extraReferences);

    /// <summary>Fails the test when the generated code has any compiler or source generator error or warning.</summary>
    public static GeneratedCode Build(
        string source,
        IEnumerable<MetadataReference>? extraReferences = null,
        IEnumerable<byte[]>? runtimeAssemblies = null,
        GenerationMode mode = GenerationMode.Full)
    {
        var refs = (extraReferences ?? []).ToList();
        var generator = new DeepCopyGenerator(new() { Mode = mode });
        var content = string.Join('\n', generator.Generate(Load(source, refs)).Select(f => f.Content));
        using var pe = CompileWithStjGenerator(
            "Generated_" + Guid.NewGuid().ToString("N"),
            [
                CSharpSyntaxTree.ParseText(source, ParseOptions, "/workspace/Api/V1/Types.cs"),
                CSharpSyntaxTree.ParseText(content, ParseOptions, "/workspace/Api/V1/DeepCopy.g.cs")
            ],
            includeImplicitGlobalUsings: true,
            extraReferences: refs);
        var context = new AssemblyLoadContext("GeneratedCode", isCollectible: true);
        foreach (var depBytes in runtimeAssemblies ?? [])
        {
            context.LoadFromStream(new MemoryStream(depBytes, writable: false));
        }

        return new GeneratedCode(content, context, context.LoadFromStream(pe));
    }

    public Type Type(string name) => Assembly.GetType(name, throwOnError: true)!;

    public dynamic New(string name, params object?[] args) => Activator.CreateInstance(Type(name), args)!;

    public void Dispose() => _context.Unload();

    public static MemoryStream CompileWithStjGenerator(
        string assemblyName,
        IEnumerable<SyntaxTree> trees,
        bool includeImplicitGlobalUsings = false,
        IEnumerable<MetadataReference>? extraReferences = null)
    {
        var compilation = CSharpCompilation.Create(
            assemblyName,
            includeImplicitGlobalUsings ? trees.Prepend(CSharpSourceLoader.GetImplicitGlobalUsingsSyntaxTree()) : trees,
            CSharpSourceLoader.GetDefaultReferences().Concat(extraReferences ?? []),
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable,
                specificDiagnosticOptions: new Dictionary<string, ReportDiagnostic>
                {
                    // Standard .NET SDK NoWarn for NuGet packages built against earlier BCL minor/major versions
                    ["CS1701"] = ReportDiagnostic.Suppress,
                    ["CS1702"] = ReportDiagnostic.Suppress
                }));

        CSharpGeneratorDriver
            .Create([StjSourceGenerator.Value.AsSourceGenerator()], parseOptions: ParseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var generatorDiagnostics);

        var pe = new MemoryStream();
        var result = output.Emit(pe);
        var problems = generatorDiagnostics
            .Concat(result.Diagnostics)
            .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
            .ToList();
        Assert.True(
            result.Success && problems.Count == 0,
            "Compilation or STJ source generation produced errors/warnings:\n" + string.Join("\n", problems) +
            "\n\nGenerated trees:\n" +
            string.Join("\n---\n", output.SyntaxTrees.Skip(1).Take(3).Select(t => $"// {t.FilePath}\n{t}")));

        pe.Position = 0;
        return pe;
    }

    private static IIncrementalGenerator LoadStjSourceGenerator()
    {
        var path = typeof(GeneratedCode).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "StjSourceGeneratorPath")
            ?.Value;

        Assert.False(string.IsNullOrWhiteSpace(path), "StjSourceGeneratorPath assembly metadata was not populated.");
        Assert.True(File.Exists(path), $"STJ source generator assembly not found at '{path}'.");

        var generatorType = AssemblyLoadContext.Default.LoadFromAssemblyPath(path)
            .GetType("System.Text.Json.SourceGeneration.JsonSourceGenerator", throwOnError: true)!;
        return (IIncrementalGenerator)Activator.CreateInstance(generatorType)!;
    }
}
