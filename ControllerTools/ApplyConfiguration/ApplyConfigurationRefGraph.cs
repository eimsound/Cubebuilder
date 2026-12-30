using System.Text.Json.Serialization;
using ControllerTools.DeepCopy;
using ControllerTools.Loader;
using ControllerTools.Markers;
using Microsoft.CodeAnalysis;

namespace ControllerTools.ApplyConfiguration;

/// <summary>
/// Describes a single generated ApplyConfiguration type (either a root CRD or a reachable nested object).
/// </summary>
internal sealed record GeneratedApplyTypeInfo(
    INamedTypeSymbol SourceType,
    string ApplyTypeName,
    string OutputNamespace,
    bool IsRoot,
    string? ApiVersion,
    string? Kind,
    bool IsClusterScoped,
    bool HasStatus,
    bool HasScale,
    IReadOnlyList<SerializableMember> Members);

/// <summary>
/// Maps source CLR types to their corresponding ApplyConfiguration types (local, built-in <c>KubeMachinery.Apply</c>,
/// or external via <c>externalApplyConfigurations</c>) and discovers all reachable nested types for an output group.
/// Mirrors <c>k8s.io/code-generator/cmd/applyconfiguration-gen/generators/refgraph.go</c>.
/// </summary>
internal sealed class ApplyConfigurationRefGraph
{
    internal const string Suffix = "ApplyConfiguration";

    private static readonly Dictionary<string, string> BuiltInApplyTypes = new(StringComparer.Ordinal)
    {
        ["k8s.Models.V1ObjectMeta"] = "global::KubeMachinery.Apply.ObjectMetaApplyConfiguration",
        ["k8s.Models.V1OwnerReference"] = "global::KubeMachinery.Apply.OwnerReferenceApplyConfiguration",
        ["k8s.Models.V1Condition"] = "global::KubeMachinery.Apply.ConditionApplyConfiguration",
        ["k8s.Models.V1LabelSelector"] = "global::KubeMachinery.Apply.LabelSelectorApplyConfiguration",
        ["k8s.Models.V1LabelSelectorRequirement"] = "global::KubeMachinery.Apply.LabelSelectorRequirementApplyConfiguration"
    };

    private static readonly HashSet<string> ExcludedApplyTypes = new(StringComparer.Ordinal)
    {
        "k8s.Models.IntOrString",
        "k8s.Models.ResourceQuantity",
        "k8s.Models.V1Status",
        "KubeMachinery.Schema.UnstructuredObject",
        "System.Text.Json.JsonElement",
        "System.Text.Json.JsonDocument",
        "System.Text.Json.Nodes.JsonNode",
        "System.Text.Json.Nodes.JsonObject",
        "System.Text.Json.Nodes.JsonArray",
        "System.Text.Json.Nodes.JsonValue"
    };

    private readonly LoadedCompilation _unit;
    private readonly string _outputNamespace;
    private readonly IReadOnlyDictionary<string, string> _externalMappings;
    private readonly HashSet<INamedTypeSymbol> _declaredInUnit;
    private readonly Dictionary<INamedTypeSymbol, string> _localApplyNames = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, IReadOnlyList<SerializableMember>> _membersByType = new(SymbolEqualityComparer.Default);
    private readonly List<GeneratedApplyTypeInfo> _orderedTypes = [];

    public IReadOnlyList<GeneratedApplyTypeInfo> Types => _orderedTypes;

    public ApplyConfigurationRefGraph(
        LoadedCompilation unit,
        string outputNamespace,
        IReadOnlyDictionary<string, string> externalMappings)
    {
        _unit = unit;
        _outputNamespace = outputNamespace;
        _externalMappings = externalMappings;
        _declaredInUnit = new HashSet<INamedTypeSymbol>(unit.DeclaredTypes, SymbolEqualityComparer.Default);
    }

    public static Dictionary<string, string> ParseExternalMappings(IEnumerable<string> entries)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in entries)
        {
            var entry = raw?.Trim() ?? string.Empty;
            var at = entry.IndexOf('@');
            if (at <= 0 || at != entry.LastIndexOf('@') || at == entry.Length - 1)
            {
                throw new ArgumentException(
                    $"Invalid external apply configuration format '{raw}', expected <package>.<TypeName>@<applyconfiguration-package>.");
            }

            var sourceType = entry[..at].Trim();
            var targetPackage = entry[(at + 1)..].Trim();
            var dot = sourceType.LastIndexOf('.');
            if (dot <= 0 || dot == sourceType.Length - 1 ||
                string.IsNullOrWhiteSpace(targetPackage) ||
                targetPackage.StartsWith('.') || targetPackage.EndsWith('.'))
            {
                throw new ArgumentException(
                    $"Invalid external apply configuration format '{raw}', expected <package>.<TypeName>@<applyconfiguration-package>.");
            }

            result[sourceType] = targetPackage;
        }

        return result;
    }

    public void Build(IReadOnlyList<DiscoveredApplyRoot> roots)
    {
        var reachable = new List<INamedTypeSymbol>();
        var visited = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var rootMap = new Dictionary<INamedTypeSymbol, DiscoveredApplyRoot>(SymbolEqualityComparer.Default);

        foreach (var root in roots)
        {
            rootMap[root.Type] = root;
            VisitType(root.Type, isRoot: true, visited, reachable);
        }

        AssignLocalTypeNames(reachable);

        foreach (var type in reachable)
        {
            var members = _membersByType[type];
            var isRoot = rootMap.TryGetValue(type, out var rootInfo);
            _orderedTypes.Add(new GeneratedApplyTypeInfo(
                type,
                _localApplyNames[type],
                _outputNamespace,
                isRoot,
                rootInfo?.ApiVersion,
                rootInfo?.Kind,
                rootInfo?.IsClusterScoped ?? false,
                rootInfo != null && rootInfo.Metadata.GenClient?.NoStatus != true &&
                    (rootInfo.Metadata.HasStatusSubresource || members.Any(m => m.JsonName == "status")),
                rootInfo?.Metadata.ScaleSubresource != null,
                members));
        }
    }

    // JSON DOM containers implement collection interfaces but must retain their wire converters.
    internal static bool IsDomContainer(ITypeSymbol type) =>
        TypeShapes.FullName(type) is "System.Text.Json.Nodes.JsonObject" or "System.Text.Json.Nodes.JsonArray";

    public bool IsApplyConfigType(ITypeSymbol type)
    {
        var unwrapped = TypeShapes.UnwrapNullable(type);
        if (unwrapped is not INamedTypeSymbol named)
        {
            return false;
        }

        var fullName = TypeShapes.FullName(named);
        return _localApplyNames.ContainsKey(named) ||
               _externalMappings.ContainsKey(fullName) ||
               BuiltInApplyTypes.ContainsKey(fullName);
    }

    /// <summary>
    /// Returns the non-nullable fully-qualified C# type name used inside a generated ApplyConfiguration
    /// (for a scalar, nested ApplyConfiguration, sequence, or dictionary).
    /// </summary>
    public string MapNonNullableType(ITypeSymbol type)
    {
        var unwrapped = TypeShapes.UnwrapNullable(type);

        if (IsDomContainer(unwrapped)) return CSharpNames.NonNullable(unwrapped);
        if (TypeShapes.IsByteArray(unwrapped))
        {
            return "byte[]";
        }

        if (TypeShapes.TryGetDictionaryTypes(unwrapped, out var keyType, out var valueType))
        {
            var mappedKey = CSharpNames.NonNullable(keyType);
            var mappedValue = MapElementType(valueType);
            return $"global::System.Collections.Generic.Dictionary<{mappedKey}, {mappedValue}>";
        }

        if (TypeShapes.TryGetSequenceElementType(unwrapped, out var elemType))
        {
            var mappedElem = MapElementType(elemType);
            return $"global::System.Collections.Generic.List<{mappedElem}>";
        }

        if (unwrapped is INamedTypeSymbol named)
        {
            if (TryResolveApplyConfigTypeName(named, out var acTypeName))
            {
                return acTypeName;
            }
        }

        return CSharpNames.NonNullable(unwrapped);
    }

    public string MapElementType(ITypeSymbol elementType)
    {
        var unwrapped = TypeShapes.UnwrapNullable(elementType);
        if (unwrapped is INamedTypeSymbol named && TryResolveApplyConfigTypeName(named, out var acTypeName))
        {
            return acTypeName;
        }

        if (TypeShapes.IsByteArray(unwrapped))
        {
            return elementType.NullableAnnotation == NullableAnnotation.Annotated ? "byte[]?" : "byte[]";
        }

        if (TypeShapes.TryGetDictionaryTypes(unwrapped, out _, out _) ||
            TypeShapes.TryGetSequenceElementType(unwrapped, out _))
        {
            var mapped = MapNonNullableType(unwrapped);
            return elementType.NullableAnnotation == NullableAnnotation.Annotated ? mapped + "?" : mapped;
        }

        return CSharpNames.Annotated(elementType);
    }

    public bool TryResolveApplyConfigTypeName(INamedTypeSymbol named, out string qualifiedName)
    {
        if (_localApplyNames.TryGetValue(named, out var localName))
        {
            qualifiedName = string.IsNullOrEmpty(_outputNamespace)
                ? $"global::{localName}"
                : $"global::{_outputNamespace}.{localName}";
            return true;
        }

        var fullName = TypeShapes.FullName(named);
        if (_externalMappings.TryGetValue(fullName, out var externalPackage))
        {
            qualifiedName = ResolveExternalTypeName(named, externalPackage);
            return true;
        }

        if (BuiltInApplyTypes.TryGetValue(fullName, out var builtIn))
        {
            qualifiedName = builtIn;
            return true;
        }

        qualifiedName = string.Empty;
        return false;
    }

    private string ResolveExternalTypeName(INamedTypeSymbol sourceType, string externalPackage)
    {
        var defaultCandidate = $"{externalPackage}.{sourceType.Name}{Suffix}";
        if (_unit.Compilation.GetTypeByMetadataName(defaultCandidate) is not null)
        {
            return $"global::{defaultCandidate}";
        }

        // Allow mapping directly to a concrete ApplyConfiguration type name if present in compilation.
        if (_unit.Compilation.GetTypeByMetadataName(externalPackage) is not null)
        {
            return $"global::{externalPackage}";
        }

        // KubernetesClient prefixes built-in models with version tags (e.g. V1LocalObjectReference).
        if (StripKubeVersionPrefix(sourceType.Name) is { } stripped)
        {
            var strippedCandidate = $"{externalPackage}.{stripped}{Suffix}";
            if (_unit.Compilation.GetTypeByMetadataName(strippedCandidate) is not null)
            {
                return $"global::{strippedCandidate}";
            }
        }

        return $"global::{defaultCandidate}";
    }

    private static string? StripKubeVersionPrefix(string name)
    {
        if (name.Length < 3 || name[0] != 'V' || !char.IsDigit(name[1]))
        {
            return null;
        }

        var i = 1;
        while (i < name.Length && char.IsDigit(name[i])) i++;
        if (name.AsSpan(i).StartsWith("alpha", StringComparison.Ordinal))
        {
            i += 5;
            while (i < name.Length && char.IsDigit(name[i])) i++;
        }
        else if (name.AsSpan(i).StartsWith("beta", StringComparison.Ordinal))
        {
            i += 4;
            while (i < name.Length && char.IsDigit(name[i])) i++;
        }

        return i < name.Length && char.IsUpper(name[i]) ? name[i..] : null;
    }

    private void VisitType(
        ITypeSymbol type,
        bool isRoot,
        HashSet<ITypeSymbol> visited,
        List<INamedTypeSymbol> reachable)
    {
        if (TypeShapes.ExceedsTypeArgumentDepth(type))
        {
            return;
        }

        var unwrapped = TypeShapes.UnwrapNullable(type).WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        if (TypeShapes.IsByteArray(unwrapped) || IsDomContainer(unwrapped))
        {
            return;
        }

        if (TypeShapes.TryGetDictionaryTypes(unwrapped, out var keyType, out var valueType))
        {
            VisitType(keyType, isRoot: false, visited, reachable);
            VisitType(valueType, isRoot: false, visited, reachable);
            return;
        }

        if (TypeShapes.TryGetSequenceElementType(unwrapped, out var elementType))
        {
            VisitType(elementType, isRoot: false, visited, reachable);
            return;
        }

        if (unwrapped is not INamedTypeSymbol named)
        {
            return;
        }

        if (!visited.Add(named))
        {
            return;
        }

        var fullName = TypeShapes.FullName(named);
        if (!isRoot)
        {
            if (_externalMappings.ContainsKey(fullName) ||
                BuiltInApplyTypes.ContainsKey(fullName) ||
                !RequiresLocalApplyConfiguration(named))
            {
                return;
            }
        }

        _unit.ValidateSymbolAttributes(named);
        UnresolvedTypes.ThrowIfBaseUnresolved(named, _unit.ResolutionHint);

        if (SerializableMembers.GetWireContractError(named, out var allMembers) is { } contractError)
        {
            throw new InvalidOperationException(
                $"{SourceLocations.Of(contractError.Symbol)}: '{named.ToDisplayString()}': {contractError.Message}.");
        }

        var members = FilterMembers(allMembers);
        if (!isRoot && members.Count == 0)
        {
            return;
        }

        _membersByType[named] = members;
        reachable.Add(named);

        foreach (var member in members)
        {
            _unit.ValidateSymbolAttributes(member.Symbol);
            UnresolvedTypes.ThrowIfUnresolved(
                member.Type, $"{named.ToDisplayString()}.{member.Name}", member.Symbol, _unit.ResolutionHint);

            if (member.Metadata.IsExtensionData || member.Metadata.HasJsonConverter)
            {
                continue;
            }

            if (isRoot && IsRootEnvelopeMember(member))
            {
                continue;
            }

            VisitType(member.Type, isRoot: false, visited, reachable);
        }
    }

    private bool RequiresLocalApplyConfiguration(INamedTypeSymbol named)
    {
        if (named.TypeKind is not (TypeKind.Class or TypeKind.Struct) ||
            named.IsAbstract || named.IsStatic || named.IsRefLikeType || named.IsTupleType ||
            named.IsUnboundGenericType || JsonMetadata.IsOpen(named))
        {
            return false;
        }

        if (!_declaredInUnit.Contains(named.OriginalDefinition))
        {
            return false;
        }

        if (TypeShapes.HasJsonConverter(named) || TypeShapes.HasJsonPolymorphic(named))
        {
            return false;
        }

        var fullName = TypeShapes.FullName(named);
        if (ExcludedApplyTypes.Contains(fullName))
        {
            return false;
        }

        var ns = CSharpNames.Namespace(named);
        if (ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal) ||
            ns == "k8s" || ns.StartsWith("k8s.", StringComparison.Ordinal) ||
            ns == "KubeMachinery" || ns.StartsWith("KubeMachinery.", StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    internal static bool IsRootEnvelopeMember(SerializableMember member)
    {
        var jsonName = member.JsonName;
        if (jsonName is "apiVersion" or "kind")
        {
            return true;
        }

        return jsonName == "metadata" &&
               TypeShapes.FullName(TypeShapes.UnwrapNullable(member.Type)) == "k8s.Models.V1ObjectMeta";
    }

    private static List<SerializableMember> FilterMembers(IReadOnlyCollection<SerializableMember> members)
    {
        var result = new List<SerializableMember>(members.Count);
        foreach (var member in members)
        {
            if (SerializableMembers.IsAlwaysIgnored(member.Symbol) ||
                member.Metadata.JsonIgnoreCondition == JsonIgnoreCondition.WhenWriting)
            {
                continue;
            }

            if (!SerializableMembers.HasJsonInclude(member.Symbol) &&
                member.Symbol is IPropertySymbol { SetMethod: null } &&
                !(member.IsConstructorBound && SerializableMembers.HasJsonGetter(member.Symbol)))
            {
                continue;
            }

            if (!SerializableMembers.HasJsonGetter(member.Symbol))
            {
                continue;
            }

            result.Add(member);
        }

        return result;
    }

    private void AssignLocalTypeNames(IReadOnlyList<INamedTypeSymbol> reachable)
    {
        var simpleNameCounts = reachable
            .GroupBy(BaseApplyName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var type in reachable)
        {
            var baseName = BaseApplyName(type);
            var candidate = simpleNameCounts[baseName] == 1 ? baseName : QualifiedApplyName(type);
            var finalName = candidate;
            for (var i = 2; !used.Add(finalName); i++)
            {
                finalName = $"{candidate}{i}";
            }

            _localApplyNames[type] = finalName;
        }
    }

    private static string BaseApplyName(INamedTypeSymbol type)
    {
        var name = SanitizeIdentifier(type.Name);
        if (type.TypeArguments.Length > 0)
        {
            name += string.Concat(type.TypeArguments.Select(FormatTypeArgName));
        }

        return name + Suffix;
    }

    private static string QualifiedApplyName(INamedTypeSymbol type)
    {
        var parts = new Stack<string>();
        for (var cur = type; cur is not null; cur = cur.ContainingType)
        {
            var segment = SanitizeIdentifier(cur.Name);
            if (cur.TypeArguments.Length > 0)
            {
                segment += string.Concat(cur.TypeArguments.Select(FormatTypeArgName));
            }
            parts.Push(segment);
        }

        return string.Concat(parts) + Suffix;
    }

    private static string FormatTypeArgName(ITypeSymbol arg) => arg switch
    {
        IArrayTypeSymbol arr => FormatTypeArgName(arr.ElementType) + "Array",
        INamedTypeSymbol named => SanitizeIdentifier(named.Name) + string.Concat(named.TypeArguments.Select(FormatTypeArgName)),
        _ => SanitizeIdentifier(arg.Name)
    };

    internal static string SanitizeIdentifier(string value)
    {
        var chars = value.Where(c => char.IsLetterOrDigit(c) || c == '_').ToArray();
        if (chars.Length == 0)
        {
            return "Type";
        }

        var result = new string(chars);
        return char.IsDigit(result[0]) ? "_" + result : result;
    }
}

internal sealed record DiscoveredApplyRoot(
    INamedTypeSymbol Type,
    TypeMarkerMetadata Metadata,
    string Group,
    string Version,
    string Kind,
    bool IsClusterScoped,
    string SourceDirectory,
    string OutputPackage)
{
    public string ApiVersion => string.IsNullOrEmpty(Group) ? Version : $"{Group}/{Version}";
}
