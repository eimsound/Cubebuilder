using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace ControllerTools.Markers;

/// <summary>Validate the symbols referenced by generated code, including generated STJ metadata.</summary>
internal static class NativeAot
{
    public static void Check(ISymbol? symbol)
    {
        for (; symbol is not null; symbol = symbol.ContainingType)
        {
            foreach (var attribute in symbol.GetAttributes())
            {
                if (attribute.AttributeClass?.ToDisplayString() is
                    "System.Diagnostics.CodeAnalysis.RequiresDynamicCodeAttribute" or
                    "System.Diagnostics.CodeAnalysis.RequiresUnreferencedCodeAttribute")
                {
                    throw new InvalidOperationException(
                        $"{SourceLocations.Of(symbol)}: Native AOT cannot safely use '{symbol.ToDisplayString()}' " +
                        $"because it carries [{attribute.AttributeClass.Name}].");
                }
            }
        }
    }

    public static void CheckWireType(ITypeSymbol type, Compilation? compilation)
    {
        if (type is not INamedTypeSymbol named)
        {
            return;
        }

        Check(named);
        if (!named.IsAbstract && !TypeShapes.HasJsonConverter(named))
        {
            var constructor = SerializableMembers.DeserializationConstructor(named);
            if (constructor is null && SerializableMembers.UsesCollectionConstructor(named))
            {
                throw new InvalidOperationException(
                    $"{SourceLocations.Of(named)}: custom collection type '{named.ToDisplayString()}' needs a public parameterless constructor.");
            }
            if (SerializableMembers.UsesCollectionConstructor(named) && !CanPopulate(named, compilation))
            {
                throw new InvalidOperationException(
                    $"{SourceLocations.Of(named)}: System.Text.Json cannot populate collection '{named.ToDisplayString()}'. " +
                    "Implement a mutable collection contract or supply a [JsonConverter].");
            }
            Check(constructor);
        }
    }

    // STJ selects a converter by contract, not by the presence of a public Add method.
    private static bool CanPopulate(INamedTypeSymbol type, Compilation? compilation)
    {
        var pushOrEnqueue = false;
        foreach (var level in SerializableMembers.EnumerateHierarchy(type))
        {
            switch (TypeShapes.FullName(level.OriginalDefinition))
            {
                case "System.Collections.Generic.Stack<T>" or "System.Collections.Generic.Queue<T>" or
                    "System.Collections.Concurrent.ConcurrentStack<T>" or "System.Collections.Concurrent.ConcurrentQueue<T>" or
                    "System.Collections.Stack" or "System.Collections.Queue":
                    pushOrEnqueue = true;
                    break;
                case "System.Collections.ObjectModel.ReadOnlyCollection<T>" or
                    "System.Collections.ObjectModel.ReadOnlyDictionary<TKey, TValue>" or
                    "System.Collections.ObjectModel.ReadOnlySet<T>":
                    return false;
            }
        }

        var contracts = type.AllInterfaces.Where(IsMutableContract).ToList();
        if (!pushOrEnqueue && contracts.Count == 0)
        {
            return false;
        }

        foreach (var contract in contracts)
        {
            foreach (var member in contract.GetMembers().OfType<IPropertySymbol>()
                         .Where(p => p.Name is "IsReadOnly" or "IsFixedSize"))
            {
                if (Implementation(type, member) is not IPropertySymbol property)
                {
                    return false;
                }
                if (!IsFramework(property.ContainingType) && !AlwaysFalse(property, compilation))
                {
                    return false;
                }
            }
        }
        CheckCollectionCalls(type, compilation, copying: false);
        return !SerializableMembers.EnumerateHierarchy(type).Any(t =>
            TypeShapes.FullName(t.OriginalDefinition) == "System.Collections.ObjectModel.Collection<T>" ||
            !IsFramework(t) && (t.InstanceConstructors.Any(c => c.Parameters.Any(p => IsBackingStore(p.Type))) ||
                t.GetMembers().OfType<IFieldSymbol>().Any(f => !f.IsStatic && IsBackingStore(f.Type)))) ||
            MutableBackingStore(SerializableMembers.DeserializationConstructor(type), compilation);
    }

    private static bool IsFramework(INamedTypeSymbol type) =>
        type.ContainingAssembly.Name is "System.Private.CoreLib" or "mscorlib" ||
        type.ContainingAssembly.Name.StartsWith("System.", StringComparison.Ordinal);

    private static bool IsMutableContract(INamedTypeSymbol type) =>
        type.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_ICollection_T ||
        TypeShapes.FullName(type.OriginalDefinition) is "System.Collections.IList" or "System.Collections.IDictionary" or
            "System.Collections.Generic.IDictionary<TKey, TValue>";

    private static bool AlwaysFalse(IPropertySymbol property, Compilation? compilation)
    {
        if (property.DeclaringSyntaxReferences is not [var reference] ||
            reference.GetSyntax() is not PropertyDeclarationSyntax declaration)
        {
            return false;
        }
        var getter = declaration.AccessorList?.Accessors.FirstOrDefault(a => a.Keyword.ValueText == "get");
        var expression = declaration.ExpressionBody?.Expression ?? getter?.ExpressionBody?.Expression ??
            (getter?.Body?.Statements is [ReturnStatementSyntax ret] ? ret.Expression : null);
        return expression is LiteralExpressionSyntax { Token.Value: false } || expression is not null &&
            compilation?.ContainsSyntaxTree(expression.SyntaxTree) == true &&
            compilation.GetSemanticModel(expression.SyntaxTree).GetConstantValue(expression) is { HasValue: true, Value: false };
    }

    private static bool IsBackingStore(ITypeSymbol type) =>
        TypeShapes.FullName(type.OriginalDefinition) is "System.Collections.Generic.IList<T>" or
            "System.Collections.Generic.IDictionary<TKey, TValue>" or "System.Collections.IList" or
            "System.Collections.IDictionary";

    private static bool IsMutableValue(IOperation value, HashSet<int> mutable)
    {
        while (value is IConversionOperation { Conversion.IsUserDefined: false } cast)
        {
            value = cast.Operand;
        }
        return value switch
        {
            IParameterReferenceOperation parameter => mutable.Contains(parameter.Parameter.Ordinal),
            IObjectCreationOperation { Type: INamedTypeSymbol type } creation => TypeShapes.FullName(type.OriginalDefinition) switch
            {
                "System.Collections.Generic.List<T>" or "System.Collections.Generic.Dictionary<TKey, TValue>" or
                    "System.Collections.ArrayList" or "System.Collections.Hashtable" or
                    "System.Collections.ObjectModel.ObservableCollection<T>" => true,
                "System.Collections.ObjectModel.Collection<T>" => creation.Arguments.IsEmpty ||
                    creation.Arguments is [var list] && IsMutableValue(list.Value, mutable),
                _ => false
            },
            ICollectionExpressionOperation { Type: INamedTypeSymbol type } =>
                TypeShapes.FullName(type.OriginalDefinition) is "System.Collections.Generic.List<T>" or
                    "System.Collections.Generic.IList<T>",
            _ => false
        };
    }

    // Follow the actual initializer overload, including primary constructors.
    // Only a fresh mutable list or a parameter proved to hold one can back Collection<T>.
    private static bool MutableBackingStore(IMethodSymbol? constructor, Compilation? compilation)
    {
        var visited = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var mutable = new HashSet<int>();
        while (constructor is not null && visited.Add(constructor.OriginalDefinition))
        {
            var owner = constructor.ContainingType;
            if (IsFramework(owner))
            {
                return TypeShapes.FullName(owner.OriginalDefinition) != "System.Collections.ObjectModel.Collection<T>" ||
                    constructor.Parameters.IsEmpty || mutable.Contains(0);
            }

            Check(constructor);
            if (constructor.IsImplicitlyDeclared)
            {
                constructor = owner.BaseType?.InstanceConstructors.FirstOrDefault(c => c.Parameters.IsEmpty);
                mutable.Clear();
                continue;
            }
            if (constructor.DeclaringSyntaxReferences is not [var syntax] ||
                compilation?.ContainsSyntaxTree(syntax.SyntaxTree) != true ||
                compilation.GetSemanticModel(syntax.SyntaxTree).GetOperation(syntax.GetSyntax()) is not
                    IConstructorBodyOperation { Initializer: { } initializer } body ||
                initializer.DescendantsAndSelf().OfType<IInvocationOperation>()
                    .FirstOrDefault(i => i.TargetMethod.MethodKind == MethodKind.Constructor) is not { } chain)
            {
                return false;
            }

            foreach (var assignment in body.Descendants().OfType<ISimpleAssignmentOperation>())
            {
                if (assignment.Target is IMemberReferenceOperation { Type: { } storage } && IsBackingStore(storage) &&
                    !IsMutableValue(assignment.Value, mutable))
                {
                    return false;
                }
            }

            var forwarded = new HashSet<int>();
            foreach (var argument in chain.Arguments)
            {
                if (IsMutableValue(argument.Value, mutable))
                {
                    forwarded.Add(argument.Parameter!.Ordinal);
                }
                else if (!IsFramework(chain.TargetMethod.ContainingType) && argument.Parameter is { } parameter &&
                         IsBackingStore(parameter.Type))
                {
                    return false;
                }
            }
            mutable = forwarded;
            constructor = chain.TargetMethod;
        }
        return false;
    }

    private static ISymbol? Implementation(INamedTypeSymbol type, ISymbol member)
    {
        var implementation = type.FindImplementationForInterfaceMember(member);
        foreach (var level in SerializableMembers.EnumerateHierarchy(type))
        {
            foreach (var candidate in level.GetMembers(member.Name).Where(m => m.IsOverride))
            {
                ISymbol? parent = candidate switch
                {
                    IMethodSymbol method => method.OverriddenMethod,
                    IPropertySymbol property => property.OverriddenProperty,
                    _ => null
                };
                if (parent is not null && SymbolEqualityComparer.Default.Equals(parent, implementation))
                {
                    implementation = candidate;
                }
            }
        }
        return implementation;
    }

    public static void CheckCollectionCalls(INamedTypeSymbol type, Compilation? compilation, bool copying, bool seeded = false)
    {
        foreach (var contract in type.AllInterfaces.Where(i => IsMutableContract(i) ||
                     i.OriginalDefinition.SpecialType is SpecialType.System_Collections_Generic_IEnumerable_T or
                         SpecialType.System_Collections_IEnumerable))
        {
            foreach (var member in contract.GetMembers())
            {
                if (member is IPropertySymbol { Name: "IsReadOnly" or "IsFixedSize" })
                {
                    Check((Implementation(type, member) as IPropertySymbol)?.GetMethod);
                }
                else if (member is IPropertySymbol { IsIndexer: true })
                {
                    Check((Implementation(type, member) as IPropertySymbol)?.SetMethod);
                }
                else if (member is IMethodSymbol && (member.Name is "Add" or "GetEnumerator" ||
                    copying && member.Name == "Clear"))
                {
                    CheckTarget(Implementation(type, member) as IMethodSymbol, member.Name == "Clear");
                }
            }
        }

        foreach (var level in SerializableMembers.EnumerateHierarchy(type).Where(t => !IsFramework(t)))
        {
            foreach (var method in level.GetMembers().OfType<IMethodSymbol>().Where(m => m.IsOverride &&
                         (m.Name is "InsertItem" or "SetItem" || copying && m.Name == "ClearItems")))
            {
                CheckTarget(method, method.Name == "ClearItems");
            }
        }

        void CheckTarget(IMethodSymbol? method, bool clears)
        {
            if (method is null)
            {
                return;
            }
            Check(method);
            if (seeded && clears && !IsFramework(method.ContainingType) && !ForwardsClear(method, compilation))
            {
                throw new InvalidOperationException($"{SourceLocations.Of(method)}: cannot prove that " +
                    $"'{method.ToDisplayString()}' clears the seeded collection before DeepCopy.");
            }
        }
    }

    private static bool ForwardsClear(IMethodSymbol method, Compilation? compilation)
    {
        if (method.DeclaringSyntaxReferences is not [var reference] ||
            reference.GetSyntax() is not MethodDeclarationSyntax declaration)
        {
            return false;
        }
        var expression = declaration.ExpressionBody?.Expression ??
            (declaration.Body?.Statements is [ExpressionStatementSyntax statement] ? statement.Expression : null);
        return expression is InvocationExpressionSyntax
        {
            Expression: MemberAccessExpressionSyntax { Expression: BaseExpressionSyntax } access,
            ArgumentList.Arguments.Count: 0
        } && access.Name.Identifier.ValueText == declaration.Identifier.ValueText &&
            compilation?.ContainsSyntaxTree(expression.SyntaxTree) == true &&
            compilation.GetSemanticModel(expression.SyntaxTree).GetOperation(expression) is IInvocationOperation call &&
            (IsFramework(call.TargetMethod.ContainingType) || ForwardsClear(call.TargetMethod, compilation));
    }
}
