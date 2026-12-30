using ControllerTools.Markers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace ControllerTools.DeepCopy;

/// <summary>Checks which values are reproduced by construction and which require a copy.</summary>
internal sealed class MemberInitializers(Compilation compilation)
{
    private enum Construction { Unknown, Constant, Fresh }

    private readonly Dictionary<ISymbol, Construction> _construction = new(SymbolEqualityComparer.Default);

    public bool IsConstantWhenConstructed(CopyMember member) =>
        member.Mode == CopyMode.ReadOnly && GetConstruction(member.Symbol) == Construction.Constant;

    public bool CreatesFreshTarget(ISymbol symbol) => GetConstruction(symbol) == Construction.Fresh;

    // A handwritten DeepCopyInto owns the remaining state, including ignored
    // members. Reuse the wire constructor bindings for its read-only inputs.
    public (IMethodSymbol Constructor, List<CopyMember> Arguments)? ParameterizedConstruction(INamedTypeSymbol type)
    {
        if (PrimaryConstruction(type) is { } primary)
        {
            return primary;
        }

        if (DeepCopyTypes.Bases(type).Prepend(type)
                .All(t => DeepCopyTypes.FindHandWritten(t, DeepCopyTypes.DeepCopyInto) is null))
        {
            return null;
        }

        if (SerializableMembers.DeserializationConstructor(type) is { } constructor &&
            SerializableMembers.GetWireContractError(type, out var wire) is null)
        {
            var arguments = new List<CopyMember>();
            var allAccessible = true;
            foreach (var member in wire.Where(m => m.IsConstructorBound).OrderBy(m => m.ConstructorParameter!.Ordinal))
            {
                var reader = member.Symbol is IPropertySymbol property ? property.GetMethod : member.Symbol;
                if (reader is null || !compilation.IsSymbolAccessibleWithin(reader, type) ||
                    !SymbolEqualityComparer.IncludeNullability.Equals(member.Type, member.ConstructorParameter!.Type))
                {
                    allAccessible = false;
                    break;
                }
                arguments.Add(new CopyMember(member.Symbol, member.Type, CopyMode.ReadOnly, false));
            }
            if (allAccessible && arguments.Count == constructor.Parameters.Length)
            {
                return (constructor, arguments);
            }
        }

        return ManualIntoConstructorFallback(type);
    }

    private (IMethodSymbol Constructor, List<CopyMember> Arguments)? ManualIntoConstructorFallback(INamedTypeSymbol type)
    {
        var readableMembers = CopyMembers.Enumerate(type)
            .Where(m =>
            {
                var reader = m.Symbol is IPropertySymbol prop ? prop.GetMethod : m.Symbol;
                return reader is not null && compilation.IsSymbolAccessibleWithin(reader, type);
            })
            .ToList();

        foreach (var candidate in type.InstanceConstructors
                     .Where(c => !c.IsStatic && compilation.IsSymbolAccessibleWithin(c, type) &&
                                 !(type.IsRecord && c.Parameters is [var p] && SymbolEqualityComparer.Default.Equals(p.Type, type)) &&
                                 c.Parameters.All(p => p.RefKind == RefKind.None))
                     .OrderByDescending(c => c.Parameters.Length))
        {
            var args = new List<CopyMember>(candidate.Parameters.Length);
            var matchedAll = true;
            foreach (var param in candidate.Parameters)
            {
                var match = readableMembers.FirstOrDefault(m =>
                    string.Equals(m.Name, param.Name, StringComparison.OrdinalIgnoreCase) &&
                    SymbolEqualityComparer.IncludeNullability.Equals(m.Type, param.Type));
                if (match is null)
                {
                    matchedAll = false;
                    break;
                }
                args.Add(match);
            }
            if (matchedAll)
            {
                return (candidate, args);
            }
        }

        return null;
    }

    // A primary constructor can seed a new instance from writable or positional members
    // initialized directly from its parameters. DeepCopyInto then replaces the
    // seeds, just as it replaces the initial values of a parameterless instance.
    private (IMethodSymbol Constructor, List<CopyMember> Arguments)? PrimaryConstruction(INamedTypeSymbol type)
    {
        if (type.TypeKind != TypeKind.Class)
        {
            return null;
        }

        var primary = type.InstanceConstructors.FirstOrDefault(c =>
            c.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is ClassDeclarationSyntax or RecordDeclarationSyntax));
        if (primary is null || type.GetMembers().OfType<IFieldSymbol>().Any(f =>
                !f.IsStatic && f.IsImplicitlyDeclared && f.AssociatedSymbol is null))
        {
            return null;
        }

        // A second initializer or a base constructor can observe or mutate a seed
        // even when the member selected below forwards its parameter unchanged.
        foreach (var reference in type.DeclaringSyntaxReferences)
        {
            var model = compilation.GetSemanticModel(reference.SyntaxTree);
            foreach (var name in reference.GetSyntax().DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                if (model.GetSymbolInfo(name).Symbol is IParameterSymbol parameter &&
                    SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol, primary.OriginalDefinition) &&
                    !(name.Parent is EqualsValueClauseSyntax
                      {
                          Parent: PropertyDeclarationSyntax or
                              VariableDeclaratorSyntax { Parent.Parent: FieldDeclarationSyntax }
                      } && model.GetConversion(name).IsIdentity))
                {
                    return null;
                }
            }
        }

        var declared = CopyMembers.EnumerateDeclared(type).ToList();
        var arguments = new List<CopyMember>();
        foreach (var parameter in primary.Parameters)
        {
            if (parameter.RefKind != RefKind.None)
            {
                return null;
            }

            var positionalMatch = type.IsRecord
                ? declared.FirstOrDefault(m =>
                    SymbolEqualityComparer.IncludeNullability.Equals(m.Type, parameter.Type) &&
                    parameter.DeclaringSyntaxReferences.Any(pr =>
                        m.Symbol.DeclaringSyntaxReferences.Any(mr => mr.SyntaxTree == pr.SyntaxTree && mr.Span == pr.Span)))
                : null;
            var member = positionalMatch ?? declared.FirstOrDefault(m =>
                m.Mode != CopyMode.ReadOnly && SymbolEqualityComparer.IncludeNullability.Equals(m.Type, parameter.Type) &&
                m.Symbol.DeclaringSyntaxReferences is [var reference] && Initializer(reference.GetSyntax()) is { } initializer &&
                compilation.GetSemanticModel(initializer.SyntaxTree).GetOperation(initializer) is IParameterReferenceOperation input &&
                SymbolEqualityComparer.Default.Equals(input.Parameter, parameter));
            if (member is null)
            {
                return null;
            }
            arguments.Add(member);
        }
        return (primary, arguments);
    }

    private Construction GetConstruction(ISymbol symbol)
    {
        var definition = symbol.OriginalDefinition;
        if (!_construction.TryGetValue(definition, out var result))
        {
            _construction[definition] = result = Analyze(definition);
        }

        return result;
    }

    private Construction Analyze(ISymbol symbol)
    {
        if (symbol.DeclaringSyntaxReferences is not [var reference] ||
            !compilation.ContainsSyntaxTree(reference.SyntaxTree) ||
            reference.GetSyntax() is not (PropertyDeclarationSyntax or VariableDeclaratorSyntax))
        {
            return Construction.Unknown;
        }

        var initializer = Initializer(reference.GetSyntax());
        var constructors = symbol.ContainingType.InstanceConstructors.Where(c => !c.IsImplicitlyDeclared).ToArray();
        foreach (var constructor in constructors)
        {
            foreach (var declaration in constructor.DeclaringSyntaxReferences)
            {
                var syntax = declaration.GetSyntax();
                var model = compilation.GetSemanticModel(syntax.SyntaxTree);
                if (model.GetOperation(syntax) is not { } body)
                {
                    return Construction.Unknown;
                }

                foreach (var operation in body.DescendantsAndSelf())
                {
                    if (!MayWrite(operation, symbol))
                    {
                        continue;
                    }

                    // Only a single unconditional assignment in the sole parameterless
                    // constructor can supply a missing initializer. Any other write may
                    // change the concrete type or leave a freshly constructed target null.
                    if (initializer is not null || constructors.Length != 1 || constructor.Parameters.Length != 0 ||
                        operation is not ISimpleAssignmentOperation { IsRef: false, Syntax: AssignmentExpressionSyntax assignmentSyntax } ||
                        syntax is not ConstructorDeclarationSyntax ctor || !Unconditional(assignmentSyntax, ctor))
                    {
                        return Construction.Unknown;
                    }

                    initializer = assignmentSyntax.Right;
                }
            }
        }

        if (initializer is null)
        {
            return Construction.Constant;
        }

        var semanticModel = compilation.GetSemanticModel(initializer.SyntaxTree);
        if (semanticModel.GetConversion(initializer).IsUserDefined)
        {
            return Construction.Unknown;
        }

        if (semanticModel.GetConstantValue(initializer).HasValue)
        {
            return Construction.Constant;
        }

        var value = semanticModel.GetOperation(initializer);
        while (value is IConversionOperation { Conversion.IsUserDefined: false } conversion)
        {
            value = conversion.Operand;
        }

        return value is IObjectCreationOperation or ICollectionExpressionOperation
            ? Construction.Fresh : Construction.Unknown;
    }

    // Once a reference escapes, later assignments through the alias are invisible
    // to a scan for direct writes (including ref conditionals and Unsafe.AsRef).
    private static bool MayWrite(IOperation operation, ISymbol symbol) => operation switch
    {
        IAssignmentOperation assignment => Writes(assignment.Target, symbol),
        IIncrementOrDecrementOperation change => Writes(change.Target, symbol),
        IAddressOfOperation address => Writes(address.Reference, symbol),
        IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } argument => Writes(argument.Value, symbol),
        IArgumentOperation { Parameter.RefKind: RefKind.In or RefKind.RefReadOnlyParameter,
            Parent: IInvocationOperation { TargetMethod.ReturnsByRef: true } } argument => Writes(argument.Value, symbol),
        IParameterReferenceOperation input when IsRef(input.Syntax) => Writes(input, symbol),
        IMemberReferenceOperation member when IsRef(member.Syntax) => Writes(member, symbol),
        _ => false
    };

    private static bool IsRef(SyntaxNode syntax)
    {
        while (syntax.Parent is ParenthesizedExpressionSyntax or PostfixUnaryExpressionSyntax)
        {
            syntax = syntax.Parent;
        }
        return syntax.Parent is RefExpressionSyntax;
    }

    private static bool Writes(IOperation target, ISymbol symbol) => target switch
    {
        IFieldReferenceOperation { Field.AssociatedSymbol: { } property } =>
            SymbolEqualityComparer.Default.Equals(property.OriginalDefinition, symbol),
        IMemberReferenceOperation member => SymbolEqualityComparer.Default.Equals(member.Member.OriginalDefinition, symbol),
        IParameterReferenceOperation input => SymbolEqualityComparer.Default.Equals(input.Parameter.OriginalDefinition, symbol),
        IParenthesizedOperation group => Writes(group.Operand, symbol),
        ITupleOperation tuple => tuple.Elements.Any(e => Writes(e, symbol)),
        _ => false
    };

    private static bool Unconditional(AssignmentExpressionSyntax assignment, ConstructorDeclarationSyntax ctor) =>
        ctor.ExpressionBody?.Expression == assignment ||
        (assignment.Parent is ExpressionStatementSyntax statement && statement.Parent == ctor.Body &&
         !ctor.Body!.Statements.TakeWhile(s => s != statement).SelectMany(s => s.DescendantNodesAndSelf())
             .Any(n => n is ReturnStatementSyntax or GotoStatementSyntax));

    private static ExpressionSyntax? Initializer(SyntaxNode declaration) => declaration switch
    {
        PropertyDeclarationSyntax property => property.Initializer?.Value,
        VariableDeclaratorSyntax field => field.Initializer?.Value,
        _ => null
    };

    // STJ consumes constructor-bound values without invoking their setters. Prove
    // every binding as a unit so a later statement cannot mutate an earlier input.
    public bool ForwardsParameters(IMethodSymbol constructor, IReadOnlyCollection<SerializableMember> members,
        Dictionary<ISymbol, SerializableMember> backingFields)
    {
        if (constructor.DeclaringSyntaxReferences is not [var reference] ||
            !compilation.ContainsSyntaxTree(reference.SyntaxTree))
        {
            return false;
        }

        var pending = new Dictionary<ISymbol, IParameterSymbol>(SymbolEqualityComparer.Default);
        foreach (var member in members.Where(m => m.IsConstructorBound))
        {
            var parameter = member.ConstructorParameter!.OriginalDefinition;
            var target = member.Symbol.OriginalDefinition;
            if (target.DeclaringSyntaxReferences is [var declaration] && declaration.GetSyntax() is ParameterSyntax)
            {
                // Synthesized positional record property.
                if (parameter.DeclaringSyntaxReferences is not [var positional] ||
                    declaration.SyntaxTree != positional.SyntaxTree || declaration.Span != positional.Span)
                {
                    return false;
                }
                continue;
            }

            if (target is IPropertySymbol property)
            {
                if (property.DeclaringSyntaxReferences is not [var syntax] ||
                    syntax.GetSyntax() is not PropertyDeclarationSyntax prop)
                {
                    return false;
                }
                var getter = prop.AccessorList?.Accessors.FirstOrDefault(a => a.IsKind(SyntaxKind.GetAccessorDeclaration));
                var read = prop.ExpressionBody?.Expression ?? getter?.ExpressionBody?.Expression ??
                    (getter?.Body?.Statements is [ReturnStatementSyntax statement] ? statement.Expression : null);
                if (read is not null && compilation.GetSemanticModel(read.SyntaxTree).GetOperation(read) is
                    IFieldReferenceOperation { Instance: IInstanceReferenceOperation, Field: var field } &&
                    SymbolEqualityComparer.Default.Equals(field.Type, property.Type))
                {
                    target = field;
                    backingFields[field] = member;
                }
                else if (prop.AccessorList is null || prop.AccessorList.Accessors.Any(a => a.Body != null || a.ExpressionBody != null))
                {
                    return false;
                }
            }
            if (!pending.TryAdd(target, parameter))
            {
                return false;
            }
        }

        bool Forward(ISymbol target, IOperation? input) =>
            input is IParameterReferenceOperation value && pending.Remove(target, out var expected) &&
            SymbolEqualityComparer.Default.Equals(value.Parameter, expected);

        var type = constructor.ContainingType.OriginalDefinition;
        foreach (var field in type.GetMembers().Where(m => !m.IsStatic && m is IFieldSymbol or IPropertySymbol or IEventSymbol))
        {
            foreach (var declaration in field.DeclaringSyntaxReferences)
            {
                if (Initializer(declaration.GetSyntax()) is { } initializer)
                {
                    var model = compilation.GetSemanticModel(initializer.SyntaxTree);
                    var value = model.GetOperation(initializer);
                    if (model.GetConversion(initializer).IsUserDefined || value is null ||
                        !(Forward(field, value) || value is IDefaultValueOperation ||
                          value.ConstantValue.HasValue && !value.DescendantsAndSelf().Any(o => o is IParameterReferenceOperation)))
                    {
                        return false;
                    }
                }
            }
        }

        // Only trivial base construction is provable here. In particular a
        // chained invocation cannot execute arbitrary code on the inputs.
        for (var parent = type.BaseType; parent is { SpecialType: SpecialType.None }; parent = parent.BaseType)
        {
            if (!parent.InstanceConstructors.Any(c => c.IsImplicitlyDeclared && c.Parameters.IsEmpty) ||
                parent.GetMembers().Where(m => !m.IsStatic).SelectMany(m => m.DeclaringSyntaxReferences)
                    .Any(r => Initializer(r.GetSyntax()) != null))
            {
                return false;
            }
        }

        var modelForCtor = compilation.GetSemanticModel(reference.SyntaxTree);
        bool Assignment(ExpressionSyntax expression) =>
            modelForCtor.GetOperation(expression) is ISimpleAssignmentOperation
            {
                IsRef: false, Target: IMemberReferenceOperation { Instance: IInstanceReferenceOperation } target
            } write && Forward(target.Member, write.Value);

        var valid = reference.GetSyntax() switch
        {
            ConstructorDeclarationSyntax ctor when ctor.Initializer is null ||
                ctor.Initializer.IsKind(SyntaxKind.BaseConstructorInitializer) && ctor.Initializer.ArgumentList.Arguments.Count == 0 =>
                ctor.ExpressionBody is { } arrow ? Assignment(arrow.Expression) :
                ctor.Body is { } block && block.Statements.All(s => s is ExpressionStatementSyntax expr && Assignment(expr.Expression)),
            TypeDeclarationSyntax primary => primary.BaseList?.Types.OfType<PrimaryConstructorBaseTypeSyntax>().Any() != true,
            _ => false
        };
        return valid && pending.Count == 0;
    }

    // Follow parameterless construction down to the framework base. For a
    // collection this also proves that no constructor added seed entries.
    public static bool HasEmptyConstructorChain(INamedTypeSymbol type)
    {
        for (var level = type; level is not null && !JsonMetadata.IsFramework(level); level = level.BaseType)
        {
            var ctor = level.InstanceConstructors.FirstOrDefault(c => c.Parameters.IsEmpty);
            if (ctor is null || (!ctor.IsImplicitlyDeclared && !(ctor.DeclaringSyntaxReferences is [var syntax] &&
                syntax.GetSyntax() is ConstructorDeclarationSyntax
                {
                    Body.Statements.Count: 0, Initializer: null or { ArgumentList.Arguments.Count: 0 }
                })))
            {
                return false;
            }
        }
        return true;
    }

    // If STJ omits a null or default, deserialization leaves the constructor's value in place.
    // Follow constructor chaining and source helpers, including writes through ref/out.
    public bool ChangesOmittedValue(INamedTypeSymbol type, SerializableMember member)
    {
        // ForwardsParameters has already proved the assignment. An omitted
        // parameter uses its optional default, independent of field initializers.
        if (member.ConstructorParameter is { } parameter)
        {
            return parameter.HasExplicitDefaultValue && parameter.ExplicitDefaultValue is not null &&
                !IsZero(parameter.ExplicitDefaultValue);
        }

        var symbol = member.Symbol.OriginalDefinition;

        foreach (var reference in symbol.DeclaringSyntaxReferences)
        {
            if (Initializer(reference.GetSyntax()) is { } value && compilation.ContainsSyntaxTree(value.SyntaxTree))
            {
                var initializer = compilation.GetSemanticModel(value.SyntaxTree).GetOperation(value);
                if (!IsDefault(initializer))
                {
                    return true;
                }
            }
        }

        var visited = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var writes = 0;
        var constructor = SerializableMembers.DeserializationConstructor(type);
        return constructor is not null && CanAssign(constructor);

        bool IsDefault(IOperation? value)
        {
            if (value?.ConstantValue is { HasValue: true, Value: null } ||
                value is IDefaultValueOperation && SymbolEqualityComparer.Default.Equals(member.Type, value.Type))
            {
                return true;
            }

            return value?.ConstantValue is { HasValue: true } constant && IsZero(constant.Value);
        }

        bool IsZero(object? value) =>
            member.Type.IsValueType && member.Type.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T &&
            value is false or '\0' or 0 or 0L or 0U or 0UL or 0F or 0D or 0M;

        bool CanAssign(IMethodSymbol method)
        {
            if (!visited.Add(method.OriginalDefinition))
            {
                return false;
            }

            if (method.MethodKind == MethodKind.Constructor && method.IsImplicitlyDeclared &&
                method.ContainingType.BaseType is { } parent &&
                parent.InstanceConstructors.FirstOrDefault(c => c.Parameters.IsEmpty) is { } inherited)
            {
                return CanAssign(inherited);
            }

            foreach (var reference in method.DeclaringSyntaxReferences)
            {
                if (!compilation.ContainsSyntaxTree(reference.SyntaxTree) ||
                    compilation.GetSemanticModel(reference.SyntaxTree).GetOperation(reference.GetSyntax()) is not { } body)
                {
                    continue;
                }

                foreach (var operation in body.DescendantsAndSelf())
                {
                    if (MayWrite(operation, symbol))
                    {
                        if (++writes == 1 && operation is ISimpleAssignmentOperation { IsRef: false } write && IsDefault(write.Value))
                        {
                            continue;
                        }
                        return true;
                    }

                    if (operation is IInvocationOperation call && CanAssign(call.TargetMethod))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
    }
}
