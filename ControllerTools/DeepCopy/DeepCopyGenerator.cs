using System.Text;
using ControllerTools.Loader;
using Microsoft.CodeAnalysis;

namespace ControllerTools.DeepCopy;

/// <summary>Controls whether object generation also emits DeepCopy implementations.</summary>
public enum GenerationMode
{
    Full,
    Metadata
}

/// <summary>
/// Options for <see cref="DeepCopyGenerator"/>.
/// </summary>
public sealed class DeepCopyGeneratorOptions
{
    public GenerationMode Mode { get; set; } = GenerationMode.Full;
    public string OutputFileName { get; set; } = "DeepCopy.g.cs";
    public string? HeaderText { get; set; }
    public string? Year { get; set; }
}

/// <summary>
/// Represents a generated C# DeepCopy source file for a source directory.
/// </summary>
public sealed record GeneratedDeepCopyFile(
    string DirectoryPath,
    string FileName,
    string FullOutputPath,
    string Content,
    IReadOnlyList<string> GeneratedTypeNames);

/// <summary>
/// Generates C# <c>partial</c> class/struct DeepCopy implementations
/// (<c>DeepCopyInto</c>, <c>DeepCopy</c>, and <c>DeepCopyObject</c>)
/// for Kubernetes object types and their nested spec/status types, together with the
/// <c>JsonSerializerContext</c> that Native AOT needs to serialize every root API type.
/// </summary>
public sealed class DeepCopyGenerator
{
    private readonly DeepCopyGeneratorOptions _options;

    public DeepCopyGenerator(DeepCopyGeneratorOptions? options = null)
    {
        _options = options ?? new DeepCopyGeneratorOptions();
    }

    public List<GeneratedDeepCopyFile> Generate(LoadedCompilation loaded)
    {
        ArgumentNullException.ThrowIfNull(loaded);
        loaded.EnsureMarkersValid();

        var results = new List<GeneratedDeepCopyFile>();
        foreach (var unit in loaded.GetProjectUnits())
        {
            var types = new DeepCopyTypes(unit, _options.Mode);
            var json = new JsonMetadata(unit.Compilation, types);
            foreach (var root in types.Roots)
            {
                json.EnsureSerializable(root);
            }

            var contexts = new JsonContextEmitter(unit.DeclaredTypes, json);
            var runtime = new RuntimeTypeDiscovery(types, json);
            runtime.Collect(unit, _options.Mode);

            var byDirectory = types.Eligible
                .Union<INamedTypeSymbol>(types.Roots, SymbolEqualityComparer.Default)
                .GroupBy(t => loaded.GetPrimaryDirectoryForType(t) ?? ".", StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .ToList();

            var pendingFiles = new List<(string DirectoryKey, string Path, string BodyCode, List<string> TypeNames)>(byDirectory.Count);
            foreach (var directory in byDirectory)
            {
                var ordered = directory.OrderBy(t => t.ToDisplayString(), StringComparer.Ordinal).ToList();
                var path = directory.Key == "."
                    ? _options.OutputFileName
                    : $"{directory.Key.TrimEnd('/')}/{_options.OutputFileName}";
                var bodyCode = GenerateDirectoryBody(ordered, types, json, contexts, runtime);
                pendingFiles.Add((
                    directory.Key,
                    path,
                    bodyCode,
                    ordered.Where(types.IsEligible).Select(t => t.ToDisplayString()).ToList()));
            }

            foreach (var pending in pendingFiles)
            {
                results.Add(new GeneratedDeepCopyFile(
                    pending.DirectoryKey,
                    _options.OutputFileName,
                    pending.Path,
                    AssembleFile(pending.BodyCode, json, runtime),
                    pending.TypeNames));
            }
        }

        return results.OrderBy(r => r.DirectoryPath, StringComparer.Ordinal).ToList();
    }

    private static string GenerateDirectoryBody(
        List<INamedTypeSymbol> fileTypes,
        DeepCopyTypes types,
        JsonMetadata json,
        JsonContextEmitter contexts,
        RuntimeTypeDiscovery runtime)
    {
        var body = new StringBuilder();
        foreach (var group in fileTypes.GroupBy(CSharpNames.Namespace, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var hasNamespace = group.Key.Length > 0;
            var indent = hasNamespace ? "    " : string.Empty;
            if (hasNamespace)
            {
                body.AppendLine($"namespace {group.Key}");
                body.AppendLine("{");
            }

            var expressions = runtime.Expressions;
            foreach (var type in group.Where(types.IsEligible))
            {
                EmitWithContainers(body, type, new TypeEmitter(type, types, expressions), indent);
                body.AppendLine();
            }

            runtime.HelperTypes.UnionWith(expressions.RuntimeCollectionTypes);
            runtime.HelperTypes.UnionWith(expressions.InterfaceCollectionArguments);
            // Contexts register globally. Emit the extra roots only once per project.
            var serializable = json.Collect(group, expressions.JsonFallbackTypes.Concat(runtime.JsonFallbackTypes));
            runtime.JsonFallbackTypes.Clear();
            expressions.JsonFallbackTypes.Clear();
            runtime.HelperTypes.UnionWith(serializable);

            if (serializable.Count > 0)
            {
                contexts.Emit(body, group.Key, serializable, indent);
            }

            if (hasNamespace)
            {
                body.AppendLine("}");
            }

            body.AppendLine();
        }

        return body.ToString();
    }

    private string AssembleFile(string code, JsonMetadata json, RuntimeTypeDiscovery runtime)
    {
        var sb = new StringBuilder();
        if (FormatHeader(_options.HeaderText, _options.Year) is { } header)
        {
            sb.AppendLine(header);
        }

        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS0612, CS0618 // Copying obsolete members is intended.");
        sb.AppendLine();
        sb.Append(code.TrimEnd()).AppendLine();
        if (code.Contains(RuntimeHelpers.GenericCopy, StringComparison.Ordinal) ||
            code.Contains(RuntimeHelpers.ExactCopy, StringComparison.Ordinal) ||
            code.Contains(RuntimeHelpers.ArrayCopy, StringComparison.Ordinal) ||
            code.Contains(RuntimeHelpers.ExtensionValueCopy, StringComparison.Ordinal))
        {
            sb.AppendLine();
            var accessibleTypes = runtime.HelperTypes.Where(t => !JsonMetadata.IsOpen(t) && json.IsAccessible(t));
            RuntimeHelpers.Emit(sb, accessibleTypes, runtime.DirectCopies, runtime.Expressions.Constructions);
        }

        return sb.ToString();
    }

    private static void EmitWithContainers(StringBuilder sb, INamedTypeSymbol type, TypeEmitter emitter, string indent)
    {
        var containers = new Stack<INamedTypeSymbol>();
        for (var parent = type.ContainingType; parent is not null; parent = parent.ContainingType)
        {
            containers.Push(parent);
        }

        var closing = new Stack<string>();
        foreach (var container in containers)
        {
            sb.Append(indent).AppendLine(CSharpNames.PartialHeader(container));
            sb.Append(indent).AppendLine("{");
            closing.Push(indent);
            indent += "    ";
        }

        emitter.Emit(sb, indent);
        foreach (var outer in closing)
        {
            sb.Append(outer).AppendLine("}");
        }
    }

    private static string? FormatHeader(string? headerText, string? year)
    {
        if (string.IsNullOrWhiteSpace(headerText))
        {
            return null;
        }

        var replaced = headerText.Replace(" YEAR", " " + (year ?? string.Empty), StringComparison.Ordinal);
        return string.IsNullOrWhiteSpace(replaced) ? null : replaced.TrimEnd();
    }
}
