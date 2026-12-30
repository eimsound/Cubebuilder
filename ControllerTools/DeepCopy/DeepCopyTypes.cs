using ControllerTools.Loader;
using ControllerTools.Markers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ControllerTools.DeepCopy;

/// <summary>
/// The types that receive generated DeepCopy methods and the root types that need serializer metadata.
/// </summary>
internal sealed class DeepCopyTypes
{
    public const string DeepCopy = "DeepCopy";
    public const string DeepCopyInto = "DeepCopyInto";
    public const string DeepCopyObject = "DeepCopyObject";
    private const string DeepCopyableInterface = "KubeMachinery.Schema.IDeepCopyable";

    private readonly LoadedCompilation _loaded;
    private readonly HashSet<INamedTypeSymbol> _declared;
    private readonly HashSet<INamedTypeSymbol> _eligible = new(SymbolEqualityComparer.Default);
    private readonly HashSet<INamedTypeSymbol> _withCopyInto = new(SymbolEqualityComparer.Default);
    private readonly HashSet<INamedTypeSymbol> _fullyPopulated = new(SymbolEqualityComparer.Default);
    private readonly List<INamedTypeSymbol> _roots = [];
    private readonly ILookup<ISymbol, INamedTypeSymbol> _derived;

    public DeepCopyTypes(LoadedCompilation loaded, GenerationMode mode)
    {
        _loaded = loaded;
        Initializers = new MemberInitializers(loaded.Compilation);
        _declared = new HashSet<INamedTypeSymbol>(loaded.DeclaredTypes, SymbolEqualityComparer.Default);
        _derived = loaded.DeclaredTypes
            .SelectMany(t => Bases(t).Concat(t.AllInterfaces).Select(b => (Base: (ISymbol)b.OriginalDefinition, Type: t)))
            .ToLookup(x => x.Base, x => x.Type, SymbolEqualityComparer.Default);

        Discover(mode);
    }

    /// <summary>Types that get generated DeepCopy methods.</summary>
    public IReadOnlyCollection<INamedTypeSymbol> Eligible => _eligible;

    /// <summary>Root API types. They need serializer metadata even when DeepCopy generation is disabled.</summary>
    public IReadOnlyList<INamedTypeSymbol> Roots => _roots;

    public IAssemblySymbol Assembly => _loaded.Compilation.Assembly;

    public MemberInitializers Initializers { get; }

    public bool CanPopulate(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol named || !_fullyPopulated.Contains(named.OriginalDefinition))
        {
            return false;
        }

        var hasConcrete = !named.IsAbstract;
        foreach (var derived in Implementers(named))
        {
            if (!_fullyPopulated.Contains(derived) || !GeneratesCopyInto(named) || !GeneratesCopyInto(derived))
            {
                return false;
            }

            hasConcrete |= !derived.IsAbstract;
        }

        return hasConcrete;
    }

    public bool GeneratesCopyInto(INamedTypeSymbol type) => _withCopyInto.Contains(type.OriginalDefinition);

    public Compilation Compilation => _loaded.Compilation;

    public string? ResolutionHint => _loaded.ResolutionHint;

    public void ValidateSymbolAttributes(ISymbol symbol) => _loaded.ValidateSymbolAttributes(symbol);

    public bool IsEligible(ITypeSymbol type) => type is INamedTypeSymbol named && _eligible.Contains(named.OriginalDefinition);

    /// <summary>Loaded types that derive from or implement <paramref name="type"/>.</summary>
    public IEnumerable<INamedTypeSymbol> Implementers(ITypeSymbol type) => _derived[type.OriginalDefinition];

    public static IEnumerable<INamedTypeSymbol> Bases(INamedTypeSymbol type)
    {
        for (var current = type.BaseType; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            yield return current;
        }
    }

    public static bool ImplementsDeepCopyable(ITypeSymbol type) =>
        TypeShapes.FullName(type) == DeepCopyableInterface ||
        type.AllInterfaces.Any(i => TypeShapes.FullName(i) == DeepCopyableInterface);

    /// <summary>A method written by the user on the type itself with the exact by-value signature; the generator must not emit it again.</summary>
    public static IMethodSymbol? FindHandWritten(INamedTypeSymbol type, string name) =>
        type.GetMembers(name).OfType<IMethodSymbol>().FirstOrDefault(m =>
            !m.IsImplicitlyDeclared && m.TypeParameters.Length == 0 &&
            (name == DeepCopyInto
                ? m.Parameters is [{ RefKind: RefKind.None, Type: var paramType }] &&
                  SymbolEqualityComparer.Default.Equals(
                      paramType.WithNullableAnnotation(NullableAnnotation.NotAnnotated),
                      type.WithNullableAnnotation(NullableAnnotation.NotAnnotated))
                : m.Parameters.Length == 0));

    public static bool IsValidHandWritten(INamedTypeSymbol type, IMethodSymbol method, string name) => !method.IsStatic && name switch
    {
        DeepCopy => method.DeclaredAccessibility == Accessibility.Public &&
                    !method.ReturnsByRef &&
                    SymbolEqualityComparer.Default.Equals(
                        method.ReturnType.WithNullableAnnotation(NullableAnnotation.NotAnnotated),
                        type.WithNullableAnnotation(NullableAnnotation.NotAnnotated)),
        DeepCopyObject => method.DeclaredAccessibility == Accessibility.Public &&
                          !method.ReturnsByRef &&
                          method.ReturnType.SpecialType == SpecialType.System_Object,
        DeepCopyInto => method.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal &&
                        method.ReturnsVoid,
        _ => false
    };

    // Check the same closed graph for direct calls, inherited methods and runtime dispatch.
    // Explicit IDeepCopyable implementations have a qualified name in Roslyn.
    public static void EnsureAotSafe(INamedTypeSymbol type)
    {
        NativeAot.Check(type);
        foreach (var method in type.GetMembers().OfType<IMethodSymbol>())
        {
            if (method.IsStatic || method.IsImplicitlyDeclared || method.Arity != 0 ||
                !(method.Name is DeepCopy or DeepCopyObject && method.Parameters.IsEmpty ||
                  method.Name == DeepCopyInto && method.Parameters is [{ RefKind: RefKind.None } parameter] &&
                  SymbolEqualityComparer.Default.Equals(parameter.Type, type) ||
                  method.ExplicitInterfaceImplementations.Any(i => i.Name is DeepCopy or DeepCopyObject &&
                      ImplementsDeepCopyable(i.ContainingType))))
            {
                continue;
            }

            NativeAot.Check(method);
        }
    }

    public static void ValidateHandWrittenMethods(INamedTypeSymbol type)
    {
        foreach (var (name, expected) in ((string, string)[])
                 [
                     (DeepCopy, $"public {type.Name} DeepCopy()"),
                     (DeepCopyObject, "public object DeepCopyObject()"),
                     (DeepCopyInto, $"public void DeepCopyInto({type.Name} target)")
                 ])
        {
            if (FindHandWritten(type, name) is { } method && !IsValidHandWritten(type, method, name))
            {
                throw new InvalidOperationException(
                    $"{SourceLocations.Of(method)}: hand-written '{type.ToDisplayString()}.{name}' has an incompatible signature or " +
                    $"accessibility; expected '{expected}'.");
            }
        }
    }

    /// <summary>True when <c>x.DeepCopyInto(y)</c> compiles for two instances of <paramref name="type"/>, counting inherited methods.</summary>
    public bool HasCopyInto(ITypeSymbol type) =>
        type is INamedTypeSymbol named && Bases(named).Prepend(named).Any(DeclaresCopyInto);

    /// <summary>True when the type itself declares a usable <c>DeepCopyInto</c>, whether generated or hand-written.</summary>
    public bool DeclaresCopyInto(INamedTypeSymbol type) =>
        _withCopyInto.Contains(type.OriginalDefinition) ||
        (FindHandWritten(type, DeepCopyInto) is { } method && IsValidHandWritten(type, method, DeepCopyInto));

    private void Discover(GenerationMode mode)
    {
        var queue = new Queue<INamedTypeSymbol>();
        foreach (var type in _loaded.DeclaredTypes)
        {
            if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct))
            {
                continue;
            }

            var metadata = MarkerExtractor.ExtractTypeMetadata(type);
            var isRoot = RootTypes.IsRoot(type, metadata, ResolutionHint);
            var isLegacyObject = type.TypeKind == TypeKind.Class && !type.IsAbstract && !type.IsStatic &&
                                 !type.IsGenericType && metadata.Object?.Root != false &&
                                 metadata.Object?.LegacyIsObject == true;
            var isObjectRoot = isRoot || isLegacyObject;
            if (isObjectRoot)
            {
                UnresolvedTypes.ThrowIfBaseUnresolved(type, ResolutionHint);
                _roots.Add(type);
            }

            if (mode == GenerationMode.Metadata || !(RequestedByMarker(type, metadata) ?? isObjectRoot))
            {
                continue;
            }

            if (WhyNotGeneratable(type) is not { } reason)
            {
                ValidateHandWrittenMethods(type);
                Add(type, queue);
            }
            else if (isObjectRoot || metadata.Object?.GenerateDeepCopy == true || metadata.Object?.LegacyGenerateDeepCopy == true)
            {
                ValidateHandWrittenMethods(type);
                if (FindHandWritten(type, DeepCopy) is null)
                {
                    throw new InvalidOperationException(
                        $"{SourceLocations.Of(type)}: DeepCopy cannot be generated for '{type.ToDisplayString()}': {reason}.");
                }
            }
        }

        DiscoverReferenced(queue);
    }

    public void IncludeRuntimeTypes(IEnumerable<ITypeSymbol> runtimeTypes)
    {
        var queue = new Queue<INamedTypeSymbol>();
        foreach (var type in runtimeTypes)
        {
            AddReferenced(type, queue);
        }

        DiscoverReferenced(queue);
    }

    private void DiscoverReferenced(Queue<INamedTypeSymbol> queue)
    {
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            _loaded.ValidateSymbolAttributes(current);
            UnresolvedTypes.ThrowIfBaseUnresolved(current, ResolutionHint);
            foreach (var baseType in Bases(current))
            {
                _loaded.ValidateSymbolAttributes(baseType);
                AddReferenced(baseType, queue);
            }

            foreach (var member in CopyMembers.ForDiscovery(current))
            {
                _loaded.ValidateSymbolAttributes(member.Symbol);
                UnresolvedTypes.ThrowIfUnresolved(
                    member.Type, $"{current.ToDisplayString()}.{member.Name}", member.Symbol, ResolutionHint);
                AddReferenced(member.Type, queue);
            }

            // A property of this type may hold any derived instance, which must be able to copy itself.
            foreach (var derived in Implementers(current))
            {
                AddReferenced(derived, queue);
            }

            foreach (var derived in TypeShapes.GetJsonDerivedTypes(current))
            {
                AddReferenced(derived, queue);
            }
        }
    }

    private void Add(INamedTypeSymbol type, Queue<INamedTypeSymbol> queue)
    {
        if (_eligible.Add(type))
        {
            queue.Enqueue(type);
        }
    }

    private void AddReferenced(ITypeSymbol type, Queue<INamedTypeSymbol> queue)
    {
        if (type is IArrayTypeSymbol array)
        {
            AddReferenced(array.ElementType, queue);
            return;
        }

        if (type is not INamedTypeSymbol named)
        {
            return;
        }

        for (var container = named; container is not null; container = container.ContainingType)
        {
            foreach (var argument in container.TypeArguments)
            {
                AddReferenced(argument, queue);
            }
        }

        var definition = named.OriginalDefinition;
        _loaded.ValidateSymbolAttributes(definition);
        if (_declared.Contains(definition) && !_eligible.Contains(definition))
        {
            if (RequestedByMarker(definition, MarkerExtractor.ExtractTypeMetadata(definition)) != false &&
                WhyNotGeneratable(definition) is null)
            {
                ValidateHandWrittenMethods(definition);
                Add(definition, queue);
            }
        }
    }

    private bool? RequestedByMarker(INamedTypeSymbol type, TypeMarkerMetadata metadata) =>
        metadata.Object?.GenerateDeepCopy ??
        metadata.Object?.LegacyGenerateDeepCopy ??
        ((metadata.Object?.Root ?? metadata.Object?.LegacyIsObject) == true
            ? true
            : _loaded.GetDirectoryMarkersForType(type)?.EffectiveGenerateDeepCopy);

    private string? WhyNotGeneratable(INamedTypeSymbol type)
    {
        if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct) || type.IsStatic)
        {
            return "only non-static classes and structs can be copied";
        }

        if (type.IsRefLikeType)
        {
            return "it is a ref struct";
        }

        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (current.IsFileLocal)
            {
                return $"'{current.Name}' is file-local";
            }

            if (!IsPartial(current))
            {
                return $"'{current.Name}' is not declared partial";
            }
        }

        return type.TypeKind == TypeKind.Class && !type.IsAbstract &&
               (!type.IsRecord || Bases(type).Prepend(type).Any(t => FindHandWritten(t, DeepCopyInto) is not null)) &&
               !HasParameterlessConstructor(type) && Initializers.ParameterizedConstruction(type) is null &&
               !(FindHandWritten(type, DeepCopy) is { } handWritten && IsValidHandWritten(type, handWritten, DeepCopy))
            ? "it has no parameterless constructor; add one or write DeepCopy() by hand"
            : null;
    }

    private static bool IsPartial(INamedTypeSymbol type) =>
        type.DeclaringSyntaxReferences
            .Select(r => r.GetSyntax())
            .OfType<TypeDeclarationSyntax>()
            .Any(s => s.Modifiers.Any(SyntaxKind.PartialKeyword));

    /// <summary>True when <c>new T()</c> compiles inside the type.</summary>
    public static bool HasParameterlessConstructor(INamedTypeSymbol type) =>
        type.TypeKind == TypeKind.Struct || DefaultConstructor(type) is not null;

    public static IMethodSymbol? DefaultConstructor(INamedTypeSymbol type) =>
        type.InstanceConstructors.FirstOrDefault(c => c.Parameters.IsEmpty) ??
        type.InstanceConstructors.FirstOrDefault(c => c.Parameters.All(p => p.HasExplicitDefaultValue));

    // Getter-only nested objects are copied through their own DeepCopyInto, so the set is computed as a fixed point.
    public void ComputeCopyIntoCoverage()
    {
        bool changed;
        do
        {
            changed = false;
            foreach (var type in _eligible)
            {
                // Empty levels still need a virtual entry point or override when another
                // level in the hierarchy has state to copy.
                changed |= type.TypeKind == TypeKind.Class && !_withCopyInto.Contains(type) &&
                           FindHandWritten(type, DeepCopyInto) is null &&
                           FindHandWritten(type, DeepCopy) is null &&
                           (CopyMembers.HasCopyIntoContent(type, this) ||
                            Bases(type).Any(GeneratesCopyInto) || Implementers(type).Any(GeneratesCopyInto)) &&
                           _withCopyInto.Add(type);
                // An assignable member is enough to emit a method, but a getter-only holder
                // can rely on that method only once every nested slot is covered.
                changed |= type.TypeKind == TypeKind.Class && !_fullyPopulated.Contains(type) &&
                           HasCopyInto(type) && CopyMembers.CoversAllState(type, this) && _fullyPopulated.Add(type);
            }
        }
        while (changed);
    }
}
