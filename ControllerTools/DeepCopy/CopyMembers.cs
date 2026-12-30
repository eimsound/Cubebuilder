using ControllerTools.Markers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ControllerTools.DeepCopy;

internal enum CopyMode
{
    /// <summary>The member can be assigned at any time.</summary>
    Assign,

    /// <summary>The member can only be assigned in an object initializer or <c>with</c> expression.</summary>
    Initialize,

    /// <summary>The member cannot be assigned, but the object it holds may be mutable.</summary>
    ReadOnly
}

/// <summary>
/// A property or field whose value belongs to the state of an object.
/// </summary>
internal sealed record CopyMember(ISymbol Symbol, ITypeSymbol Type, CopyMode Mode, bool IsRequired)
{
    public IPropertySymbol? InterfaceProperty =>
        Symbol is IPropertySymbol { ExplicitInterfaceImplementations: [var property] } ? property : null;
    public string Name => Symbol.Name;
    public string Identifier => CSharpNames.Identifier(Symbol.Name);
    public INamedTypeSymbol DeclaringType => Symbol.ContainingType;
}

/// <summary>
/// Enumerates the members that DeepCopy has to handle.
/// </summary>
internal static class CopyMembers
{
    /// <summary>
    /// All members of the type and its bases, base types first. Forwarding overrides share a storage slot.
    /// </summary>
    public static IEnumerable<CopyMember> Enumerate(INamedTypeSymbol type)
    {
        var members = new Dictionary<ISymbol, CopyMember>(SymbolEqualityComparer.Default);
        foreach (var level in SerializableMembers.EnumerateHierarchy(type))
        {
            foreach (var member in EnumerateDeclared(level))
            {
                members[Slot(member.Symbol)] = member;
            }
        }

        return members.Values;
    }

    // Ignored storage owned by a handwritten method is neither a wire sink
    // nor a generated copy dependency.
    public static IEnumerable<CopyMember> ForDiscovery(INamedTypeSymbol type)
    {
        var manual = CopyExpressions.HasPublicDeepCopy(type) ||
            (DeepCopyTypes.FindHandWritten(type, DeepCopyTypes.DeepCopyInto) is { } into &&
             DeepCopyTypes.IsValidHandWritten(type, into, DeepCopyTypes.DeepCopyInto));
        return Enumerate(type).Where(m => !manual || !SerializableMembers.IsAlwaysIgnored(m.Symbol));
    }

    public static void ValidateOverrides(INamedTypeSymbol type)
    {
        foreach (var property in SerializableMembers.EnumerateHierarchy(type)
                     .SelectMany(level => level.GetMembers().OfType<IPropertySymbol>()).Where(p => p.IsOverride))
        {
            for (var parent = property.OverriddenProperty; parent is not null; parent = parent.OverriddenProperty)
            {
                if (!HasImplicitBackingField(parent))
                {
                    continue;
                }

                if (HasImplicitBackingField(property) || !ForwardsToBase(property))
                {
                    throw new InvalidOperationException(
                        $"{SourceLocations.Of(property)}: '{property.ToDisplayString()}' shadows the backing field of " +
                        $"virtual auto-property '{parent.ToDisplayString()}'. DeepCopy cannot copy independent base storage " +
                        "without reflection. Use an abstract property, forward both accessors to base, or declare a backing field on the base class.");
                }
                break;
            }
        }
    }

    private static bool ForwardsToBase(IPropertySymbol property)
    {
        bool IsBase(ExpressionSyntax? value) =>
            value is MemberAccessExpressionSyntax { Expression: BaseExpressionSyntax } access &&
            access.Name.Identifier.ValueText == property.Name;

        bool IsWrite(ExpressionSyntax? value) =>
            value is AssignmentExpressionSyntax { Right: IdentifierNameSyntax name } assignment &&
            assignment.OperatorToken.Text == "=" && IsBase(assignment.Left) && name.Identifier.ValueText == "value";

        if (property.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not PropertyDeclarationSyntax declaration)
        {
            return false;
        }

        var accessors = declaration.AccessorList?.Accessors ?? default;
        var getter = accessors.FirstOrDefault(a => a.Keyword.ValueText == "get");
        var setter = accessors.FirstOrDefault(a => a.Keyword.ValueText is "set" or "init");
        var reads = IsBase(declaration.ExpressionBody?.Expression ?? getter?.ExpressionBody?.Expression) ||
            getter?.Body?.Statements is [ReturnStatementSyntax result] && IsBase(result.Expression);
        return reads && (property.OverriddenProperty?.SetMethod is null ||
            IsWrite(setter?.ExpressionBody?.Expression) ||
            setter?.Body is { } body && body.Statements.All(s => s is ExpressionStatementSyntax) &&
            body.Statements.OfType<ExpressionStatementSyntax>().Any(s => IsWrite(s.Expression)));
    }

    private static ISymbol Slot(ISymbol symbol)
    {
        while (symbol is IPropertySymbol { OverriddenProperty: { } overridden })
        {
            symbol = overridden;
        }

        return symbol.OriginalDefinition;
    }

    public static bool IsHidden(CopyMember member, INamedTypeSymbol type) =>
        DeepCopyTypes.Bases(type).Prepend(type)
            .TakeWhile(level => !SymbolEqualityComparer.Default.Equals(level.OriginalDefinition, member.DeclaringType.OriginalDefinition))
            .Any(level => level.GetMembers(member.Name).Length != 0);

    /// <summary>
    /// Include source-declared storage independently of JSON visibility. Private fields in
    /// referenced assemblies belong to their implementation, outside the generated partial type.
    /// </summary>
    public static IEnumerable<CopyMember> EnumerateDeclared(INamedTypeSymbol type)
    {
        // Framework collections are copied by content; their properties (Capacity, Comparer, ...) are not state.
        if (type.ContainingNamespace?.ToDisplayString() is { } ns && (ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal)))
        {
            yield break;
        }

        foreach (var symbol in type.GetMembers())
        {
            if (symbol.IsStatic || symbol.IsImplicitlyDeclared)
            {
                continue;
            }

            if (symbol.DeclaredAccessibility == Accessibility.Private &&
                !SerializableMembers.HasJsonInclude(symbol) &&
                symbol is not IFieldSymbol { DeclaringSyntaxReferences.Length: > 0 } &&
                !(symbol is IPropertySymbol prop && HasImplicitBackingField(prop)))
            {
                continue;
            }

            switch (symbol)
            {
                case IPropertySymbol { IsIndexer: false, GetMethod: not null } property:
                    // Explicit auto-properties own a distinct slot. A forwarding
                    // getter's declared backing field is enumerated separately.
                    if ((property.SetMethod is not null && property.ExplicitInterfaceImplementations.IsEmpty) ||
                        HasImplicitBackingField(property))
                    {
                        var mode = property.SetMethod switch
                        {
                            null => CopyMode.ReadOnly,
                            { IsInitOnly: true } => CopyMode.Initialize,
                            _ => CopyMode.Assign
                        };
                        yield return new CopyMember(property, property.Type, mode, property.IsRequired);
                    }

                    break;
                case IFieldSymbol { IsConst: false, IsFixedSizeBuffer: false } field:
                    yield return new CopyMember(field, field.Type, field.IsReadOnly ? CopyMode.ReadOnly : CopyMode.Assign, field.IsRequired);
                    break;
            }
        }
    }

    public static bool IsReadable(CopyMember member, INamedTypeSymbol owner) =>
        CanAccess(member, (member.Symbol as IPropertySymbol)?.GetMethod, owner);

    /// <summary>Copy assignments need access to both the source getter and the target setter.</summary>
    public static bool IsAssignable(CopyMember member, INamedTypeSymbol owner) =>
        member.Mode != CopyMode.ReadOnly && IsReadable(member, owner) &&
        CanAccess(member, (member.Symbol as IPropertySymbol)?.SetMethod, owner);

    private static bool CanAccess(CopyMember member, IMethodSymbol? accessor, INamedTypeSymbol owner) =>
        (member.InterfaceProperty is { } slot &&
         SymbolEqualityComparer.Default.Equals(owner.FindImplementationForInterfaceMember(slot), member.Symbol)) ||
        SymbolEqualityComparer.Default.Equals(member.DeclaringType.OriginalDefinition, owner.OriginalDefinition) ||
        (IsInheritable(member.Symbol, owner) && (accessor is null || IsInheritable(accessor, owner)));

    /// <summary>
    /// True when <c>DeepCopyInto</c> would have something to do beyond what an inherited <c>DeepCopyInto</c> already does.
    /// </summary>
    public static bool HasCopyIntoContent(INamedTypeSymbol type, DeepCopyTypes types) =>
        SelfContent(type, types) is not null ||
        EnumerateUncovered(type, types).Any(m => m.Mode == CopyMode.Assign || IsPopulated(m, type, types));

    /// <summary>How to copy the elements of a type that is itself a collection, unless an inherited <c>DeepCopyInto</c> does it.</summary>
    public static PopulateOperation? SelfContent(INamedTypeSymbol type, DeepCopyTypes types) =>
        type.IsRecord || CoveringBase(type, types) is not null ? null : PopulateOperation.For(type);

    /// <summary>Members that no inherited <c>DeepCopyInto</c> handles.</summary>
    public static IEnumerable<CopyMember> EnumerateUncovered(INamedTypeSymbol type, DeepCopyTypes types)
    {
        // Each base method can only assign writable slots or refill objects it can read.
        // Follow the whole chain because a private slot may belong to a more distant base.
        var covered = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        for (var owner = CoveringBase(type, types); owner is not null; owner = CoveringBase(owner, types))
        {
            foreach (var member in Enumerate(owner))
            {
                if ((member.Mode == CopyMode.Assign && IsAssignable(member, owner)) || IsPopulated(member, owner, types))
                {
                    covered.Add(Slot(member.Symbol));
                }
            }
        }

        return Enumerate(type).Where(m => !covered.Contains(Slot(m.Symbol)));
    }

    /// <summary>The nearest base type that declares <c>DeepCopyInto</c>.</summary>
    public static INamedTypeSymbol? CoveringBase(INamedTypeSymbol type, DeepCopyTypes types) =>
        DeepCopyTypes.Bases(type).FirstOrDefault(types.DeclaresCopyInto);

    /// <summary>True for members whose object can be filled in place.</summary>
    public static bool IsPopulated(CopyMember member, INamedTypeSymbol owner, DeepCopyTypes types) =>
        member.Mode == CopyMode.ReadOnly && IsReadable(member, owner) && types.Initializers.CreatesFreshTarget(member.Symbol) &&
        (types.IsEligible(member.Type)
            ? types.CanPopulate(member.Type)
            : PopulateOperation.For(member.Type) is not null);

    public static bool CoversAllState(INamedTypeSymbol type, DeepCopyTypes types) =>
        EnumerateUncovered(type, types).All(member => member.Mode switch
        {
            CopyMode.Assign => IsAssignable(member, type),
            CopyMode.ReadOnly => IsPopulated(member, type, types) || types.Initializers.IsConstantWhenConstructed(member),
            _ => false
        });

    private static bool IsInheritable(ISymbol symbol, INamedTypeSymbol owner) => symbol.DeclaredAccessibility switch
    {
        Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal => true,
        Accessibility.Internal or Accessibility.ProtectedAndInternal =>
            SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, owner.ContainingAssembly),
        _ => false
    };

    internal static bool HasImplicitBackingField(IPropertySymbol property) =>
        property.ContainingType.GetMembers().OfType<IFieldSymbol>()
            .Any(f => f.IsImplicitlyDeclared && SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, property)) ||
        // Metadata also marks the computed record equality discriminator CompilerGenerated.
        (property.DeclaringSyntaxReferences.Length == 0 &&
         !(property.ContainingType.IsRecord && property.Name == "EqualityContract") &&
         property.GetMethod?.GetAttributes()
             .Any(a => a.AttributeClass?.Name == nameof(System.Runtime.CompilerServices.CompilerGeneratedAttribute)) == true);
}
