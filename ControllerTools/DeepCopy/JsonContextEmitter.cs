using System.Text;
using System.Text.Json.Serialization;
using ControllerTools.Markers;
using Microsoft.CodeAnalysis;

namespace ControllerTools.DeepCopy;

/// <summary>
/// Emits the <see cref="JsonSerializerContext"/> of one namespace and the module initializer that registers it.
/// </summary>
internal sealed class JsonContextEmitter
{
    /// <summary>
    /// Members of <see cref="JsonSerializerContext"/> and of the generated class that a metadata property must not hide.
    /// </summary>
    private static readonly string[] ReservedNames =
    [
        "Default", "Options", "GeneratedSerializerOptions", "GetTypeInfo", "Equals", "GetHashCode", "ToString", "GetType"
    ];

    // Compared without case because the source generator writes one file per type, and hint names are case-insensitive.
    private readonly HashSet<string> _usedPrefixes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _typeNamesByNamespace;
    private readonly JsonMetadata _json;

    public JsonContextEmitter(IEnumerable<INamedTypeSymbol> declaredTypes, JsonMetadata json)
    {
        _json = json;
        _typeNamesByNamespace = declaredTypes
            .Where(t => t.ContainingType is null)
            .GroupBy(CSharpNames.Namespace, t => t.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToHashSet(StringComparer.OrdinalIgnoreCase), StringComparer.Ordinal);
    }

    public void Emit(StringBuilder sb, string namespaceName, IReadOnlyList<ITypeSymbol> types, string indent)
    {
        EmitContext(sb, AllocatePrefix(namespaceName), types, indent, _json.CanRegister);
    }

    public static void EmitContext(StringBuilder sb, string prefix, IReadOnlyList<ITypeSymbol> types, string indent,
        Func<ITypeSymbol, bool> canRegister, string? beforeRegistration = null)
    {
        var contextName = $"{prefix}JsonSerializerContext";
        var reachable = JsonMetadata.ExpandReachable(types);
        var (emittedTypes, names) = AssignPropertyNames(types, reachable, contextName, canRegister);

        sb.Append(indent).AppendLine("[global::System.Text.Json.Serialization.JsonSourceGenerationOptions(");
        sb.Append(indent).AppendLine("    GenerationMode = global::System.Text.Json.Serialization.JsonSourceGenerationMode.Metadata,");
        sb.Append(indent).AppendLine("    PropertyNamingPolicy = global::System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase,");
        sb.Append(indent).AppendLine("    PropertyNameCaseInsensitive = true,");
        sb.Append(indent).AppendLine("    DefaultIgnoreCondition = global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,");
        sb.Append(indent).AppendLine("    UseStringEnumConverter = true)]");
        for (var i = 0; i < emittedTypes.Count; i++)
        {
            var name = names[i] is { } explicitName ? $", TypeInfoPropertyName = \"{explicitName}\"" : string.Empty;
            sb.Append(indent).AppendLine(
                $"[global::System.Text.Json.Serialization.JsonSerializable(typeof({CSharpNames.TypeOf(emittedTypes[i])}){name})]");
        }

        sb.Append(indent).AppendLine($"internal sealed partial class {contextName} : global::System.Text.Json.Serialization.JsonSerializerContext");
        sb.Append(indent).AppendLine("{");
        sb.Append(indent).AppendLine("}");
        sb.AppendLine();
        sb.Append(indent).AppendLine($"internal static class {prefix}AotInitializer");
        sb.Append(indent).AppendLine("{");
        sb.Append(indent).AppendLine("    [global::System.Runtime.CompilerServices.ModuleInitializer]");
        sb.Append(indent).AppendLine("    internal static void Register()");
        sb.Append(indent).AppendLine("    {");
        if (beforeRegistration != null)
        {
            sb.Append(indent).Append("        ").AppendLine(beforeRegistration);
        }
        sb.Append(indent).AppendLine("        global::KubeMachinery.Serialization.KubeJsonSerializer.RegisterTypeInfoResolver(");
        if (reachable.OfType<INamedTypeSymbol>().Any(NeedsConstructorBinding))
        {
            // .NET 11 requires Set even when the value is consumed exclusively by a constructor.
            // Retain IsRequired (including the missing-value check) and guard against unexpected writes.
            sb.Append(indent).AppendLine("            global::System.Text.Json.Serialization.Metadata.JsonTypeInfoResolver.WithAddedModifier(");
            sb.Append(indent).AppendLine($"                {contextName}.Default, static info =>");
            sb.Append(indent).AppendLine("                {");
            sb.Append(indent).AppendLine("                    foreach (var property in info.Properties)");
            sb.Append(indent).AppendLine("                    {");
            sb.Append(indent).AppendLine("                        if (property.IsRequired && property.Set is null && property.AssociatedParameter is not null)");
            sb.Append(indent).AppendLine("                        {");
            sb.Append(indent).AppendLine("                            property.Set = static (_, _) => throw new global::System.InvalidOperationException(\"Constructor-bound property cannot be reassigned.\");");
            sb.Append(indent).AppendLine("                        }");
            sb.Append(indent).AppendLine("                    }");
            sb.Append(indent).AppendLine("                }));");
        }
        else
        {
            sb.Append(indent).AppendLine($"            {contextName}.Default);");
        }
        sb.Append(indent).AppendLine("    }");
        sb.Append(indent).AppendLine("}");
    }

    private static bool NeedsConstructorBinding(INamedTypeSymbol type) =>
        type.TypeKind is TypeKind.Class or TypeKind.Struct &&
        SerializableMembers.Enumerate(type).Any(m =>
            !SerializableMembers.HasJsonSetter(m.Symbol) && SerializableMembers.IsStjRequired(m.Symbol));

    // Unique across the compilation: `A.B` and `AB` normalize to the same prefix, and one namespace may span several directories.
    private string AllocatePrefix(string namespaceName)
    {
        var existing = _typeNamesByNamespace.GetValueOrDefault(namespaceName) ?? [];
        var basePrefix = string.Concat(namespaceName.Split('.').Select(Sanitize)
            .Where(s => s.Length > 0)
            .Select(s => char.ToUpperInvariant(s[0]) + s[1..]));
        if (basePrefix.Length == 0)
        {
            basePrefix = "Global";
        }

        for (var suffix = 1; ; suffix++)
        {
            var candidate = suffix == 1 ? basePrefix : $"{basePrefix}_{suffix}";
            if (!existing.Contains($"{candidate}JsonSerializerContext") && !existing.Contains($"{candidate}AotInitializer") &&
                _usedPrefixes.Add(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>
    /// Promotes colliding transitive types into the emitted list and assigns an explicit <c>TypeInfoPropertyName</c> whenever the
    /// default name is ambiguous among all types the source generator will see (SYSLIB1031), is reserved, or is not a valid identifier.
    /// </summary>
    private static (IReadOnlyList<ITypeSymbol> Types, List<string?> Names) AssignPropertyNames(
        IReadOnlyList<ITypeSymbol> types,
        IReadOnlyList<ITypeSymbol> reachable,
        string contextName,
        Func<ITypeSymbol, bool> canRegister)
    {
        var defaults = reachable
            .GroupBy(DefaultName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        bool NeedsExplicitName(string defaultName) =>
            defaults[defaultName] > 1 ||
            ReservedNames.Contains(defaultName, StringComparer.OrdinalIgnoreCase) ||
            string.Equals(defaultName, contextName, StringComparison.OrdinalIgnoreCase) ||
            CSharpNames.IsKeyword(defaultName);

        var explicitSet = types.Select(CSharpNames.TypeOf).ToHashSet(StringComparer.Ordinal);
        var promoted = reachable
            .Where(t => !explicitSet.Contains(CSharpNames.TypeOf(t)) && NeedsExplicitName(DefaultName(t)) && canRegister(t))
            .OrderBy(CSharpNames.TypeOf, StringComparer.Ordinal);
        var emittedTypes = types.Concat(promoted).ToList();

        var used = new HashSet<string>(defaults.Keys.Concat(ReservedNames).Append(contextName), StringComparer.OrdinalIgnoreCase);

        var assigned = emittedTypes.Select(type =>
        {
            var name = DefaultName(type);
            if (!NeedsExplicitName(name))
            {
                return null;
            }

            var qualified = QualifiedName(type);
            var candidate = qualified;
            for (var suffix = 2; !used.Add(candidate); suffix++)
            {
                candidate = $"{qualified}_{suffix}";
            }

            return candidate;
        }).ToList();

        return (emittedTypes, assigned);
    }

    /// <summary>The name that the source generator derives when none is given.</summary>
    private static string DefaultName(ITypeSymbol type) => type switch
    {
        IArrayTypeSymbol array => DefaultName(array.ElementType) + "Array",
        INamedTypeSymbol named => named.Name + string.Concat(named.TypeArguments.Select(DefaultName)),
        _ => type.Name
    };

    private static string QualifiedName(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol array)
        {
            return QualifiedName(array.ElementType) + "_Array";
        }

        var containers = new Stack<string>();
        for (var current = type.ContainingType; current is not null; current = current.ContainingType)
        {
            containers.Push(current.Name);
        }

        var arguments = type is INamedTypeSymbol named ? named.TypeArguments.Select(QualifiedName) : [];
        return string.Join('_', CSharpNames.Namespace(type).Split('.')
            .Concat(containers)
            .Append(type.Name)
            .Concat(arguments)
            .Select(Sanitize)
            .Where(s => s.Length > 0));
    }

    private static string Sanitize(string value) => string.Concat(value.Where(c => char.IsLetterOrDigit(c) || c == '_'));
}
