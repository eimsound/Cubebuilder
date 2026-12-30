using System.Text;
using ControllerTools.Markers;
using Microsoft.CodeAnalysis;

namespace ControllerTools.DeepCopy;

/// <summary>
/// Emits the partial declaration with the DeepCopy methods of one type. Methods that the user wrote by hand are left alone.
/// </summary>
internal sealed class TypeEmitter(INamedTypeSymbol type, DeepCopyTypes types, CopyExpressions expressions)
{
    private const string Copyable = "global::KubeMachinery.Schema.IDeepCopyable";

    private readonly bool _hasManualInto = DeepCopyTypes.FindHandWritten(type, DeepCopyTypes.DeepCopyInto) is not null;
    private readonly bool _hasAnyManualInto = DeepCopyTypes.Bases(type).Prepend(type)
        .Any(t => DeepCopyTypes.FindHandWritten(t, DeepCopyTypes.DeepCopyInto) is not null);
    private readonly string _name = CSharpNames.Declaration(type);
    private readonly StringBuilder _body = new();
    private string _indent = string.Empty;
    private int _populationIndex;

    public void Emit(StringBuilder sb, string indent)
    {
        DeepCopyTypes.ValidateHandWrittenMethods(type);
        CopyMembers.ValidateOverrides(type);
        foreach (var member in CopyMembers.Enumerate(type))
        {
            NativeAot.Check(member.Symbol);
            if (member.Symbol is IPropertySymbol property)
            {
                NativeAot.Check(member.InterfaceProperty?.GetMethod);
                NativeAot.Check(member.InterfaceProperty?.SetMethod);
                NativeAot.Check(property.GetMethod);
                NativeAot.Check(property.SetMethod);
            }
        }

        _indent = indent + "    ";
        foreach (var baseType in DeepCopyTypes.Bases(type).Where(b => b.IsGenericType && types.IsEligible(b)))
        {
            expressions.RegisterTypeArguments(baseType);
        }

        var handWritten = DeepCopyTypes.FindHandWritten(type, DeepCopyTypes.DeepCopy);
        if (handWritten is null && !_hasManualInto)
        {
            foreach (var member in CopyMembers.EnumerateUncovered(type, types))
            {
                expressions.ValidateMemberType(member);
            }
        }

        if (types.GeneratesCopyInto(type))
        {
            EmitDeepCopyInto();
        }

        if (handWritten is null && !type.IsAbstract)
        {
            EmitDeepCopy();
        }

        if (DeepCopyTypes.FindHandWritten(type, DeepCopyTypes.DeepCopyObject) is null)
        {
            EmitDeepCopyObject();
        }

        // IDeepCopyable<T> promises a DeepCopy() that returns T.
        var returnsSelf = handWritten is null
            ? !type.IsAbstract
            : handWritten.DeclaredAccessibility == Accessibility.Public &&
              SymbolEqualityComparer.Default.Equals(handWritten.ReturnType, type);
        var contract = type.TypeKind == TypeKind.Class && returnsSelf ? $"{Copyable}<{_name}>" : Copyable;

        sb.Append(indent).AppendLine($"{CSharpNames.PartialHeader(type)} : {contract}");
        sb.Append(indent).AppendLine("{");
        sb.Append(_body.ToString().TrimEnd()).AppendLine();
        sb.Append(indent).AppendLine("}");
    }

    private void EmitDeepCopyInto()
    {
        Line($"public void DeepCopyInto({_name} target)");
        Line("{");
        Line("    global::System.ArgumentNullException.ThrowIfNull(target);");
        Line("    if (((object)this).GetType() != ((object)target).GetType()) throw new global::System.InvalidOperationException(\"DeepCopyInto requires matching runtime types.\");");
        var root = DeepCopyTypes.Bases(type).LastOrDefault(types.GeneratesCopyInto);
        if (root is not null || !type.IsSealed)
        {
            Line("    DeepCopyIntoCore(target);");
            Line("}");
            _body.AppendLine();

            var modifier = root is null ? "virtual" : "override";
            var parameter = root is null ? _name : CSharpNames.NonNullable(root);
            Line($"protected {modifier} void DeepCopyIntoCore({parameter} target)");
            Line("{");
            Line($"    if (((object)this).GetType() != typeof({_name}) || target is not {_name} typedTarget)");
            Line("        throw new global::System.InvalidOperationException(\"No matching DeepCopyInto implementation for this runtime type.\");");
            Line("    CopyFieldsInto(typedTarget);");
            Line("}");
            _body.AppendLine();

            // Calling the public entry point on base would dispatch back to this override.
            Line($"{(type.IsSealed ? "private" : "protected")} void CopyFieldsInto({_name} target)");
            Line("{");
        }

        EmitCopyFields("target");
        Line("}");
        _body.AppendLine();
    }

    private void EmitCopyFields(string targetName, HashSet<ISymbol>? constructorBound = null)
    {
        if (CopyMembers.CoveringBase(type, types) is { } parent)
        {
            Line(types.GeneratesCopyInto(parent) ? $"    base.CopyFieldsInto({targetName});" : $"    base.DeepCopyInto({targetName});");
        }

        if (CopyMembers.SelfContent(type, types) is { } content)
        {
            Line($"    if (!global::System.Object.ReferenceEquals(this, {targetName}))");
            Block("    ", expressions.Populate("this", targetName, content, new CopyMember(type, type, CopyMode.ReadOnly, false)));
        }

        foreach (var member in CopyMembers.EnumerateUncovered(type, types))
        {
            if (CopyMembers.IsPopulated(member, type, types))
            {
                EmitInPlaceCopy(member, Access(member, "this"), Access(member, targetName));
            }
            else if (member.Mode == CopyMode.Assign && constructorBound?.Contains(member.Symbol) != true)
            {
                EnsureAssignable(member);
                var source = Access(member, "this");
                var target = Access(member, targetName);
                Line($"    {target} = {expressions.Copy(source, member.Type, member)};");
            }
            else if (member.Mode == CopyMode.ReadOnly &&
                     !IsReproducedByConstruction(member) && (!type.IsRecord || !expressions.IsImmutable(member.Type)))
            {
                throw CannotReplace(member);
            }
        }
    }

    private string Access(CopyMember member, string receiver)
    {
        if (member.InterfaceProperty is { } propertySlot)
        {
            if (!types.Compilation.IsSymbolAccessibleWithin(propertySlot, type) ||
                !types.Compilation.IsSymbolAccessibleWithin(propertySlot.ContainingType, type))
            {
                throw CannotReplace(member);
            }

            return $"(({CSharpNames.NonNullable(propertySlot.ContainingType)}){receiver}).{CSharpNames.Identifier(propertySlot.Name)}";
        }

        if (!CopyMembers.IsHidden(member, type))
        {
            return $"{receiver}.{member.Identifier}";
        }

        // A protected accessor cannot be used through a receiver typed as the base class.
        var declaring = member.DeclaringType;
        bool Accessible(ISymbol? symbol) => symbol is null ||
            types.Compilation.IsSymbolAccessibleWithin(symbol, type, declaring);
        if (!Accessible(member.Symbol) || member.Symbol is IPropertySymbol property &&
            (!Accessible(property.GetMethod) || (member.Mode == CopyMode.Assign && !Accessible(property.SetMethod))))
        {
            throw CannotReplace(member);
        }

        return $"(({CSharpNames.NonNullable(declaring)}){receiver}).{member.Identifier}";
    }

    private void EmitInPlaceCopy(CopyMember member, string sourceAccess, string targetAccess)
    {
        var operation = PopulateOperation.For(member.Type);
        var source = $"sourceValue{_populationIndex}";
        var target = $"targetValue{_populationIndex++}";
        Line($"    if ({sourceAccess} is {{ }} {source})");
        Line("    {");
        Line($"        var {target} = {targetAccess} ?? throw new global::System.InvalidOperationException(\"Cannot deep-copy into null member '{member.Name}'.\");");
        Line($"        if (!global::System.Object.ReferenceEquals({source}, {target}))");
        var statements = types.IsEligible(member.Type) || operation is null
            ? new List<string> { $"{source}.DeepCopyInto({target});" }
            : expressions.Populate(source, target, operation, member).ToList();
        if (operation?.MayBeReadOnly == true)
        {
            var contract = operation.ReceiverType is { } receiver ? $"(({CSharpNames.NonNullable(receiver)}){target})" : target;
            statements.Insert(0, $"if ({contract}.IsReadOnly) throw new global::System.InvalidOperationException(\"Cannot deep-copy into read-only collection '{member.Name}'.\");");
        }

        Block("        ", statements);
        Line("    }");
    }

    private void EmitDeepCopy()
    {
        var modifier = HidesBaseDeepCopy() ? "public new " : "public ";
        Line($"{modifier}{_name} DeepCopy()");
        Line("{");
        if (type.TypeKind == TypeKind.Class && !type.IsSealed)
        {
            var polymorphicCopy = DeepCopyTypes.FindHandWritten(type, DeepCopyTypes.DeepCopyObject) is null
                ? $"({_name})(({Copyable})this).DeepCopyObject()"
                : $"({_name})({expressions.CopyDerived(type)})";
            Line($"    if (((object)this).GetType() != typeof({_name}))");
            Line("    {");
            Line($"        return {polymorphicCopy};");
            Line("    }");
            _body.AppendLine();
        }

        var members = CopyMembers.Enumerate(type).ToList();
        var clone = type.TypeKind == TypeKind.Struct ||
            (type.IsRecord && !_hasAnyManualInto && CanCloneWith(members));
        if (members.FirstOrDefault(m => m.InterfaceProperty is not null && m.Mode == CopyMode.Initialize &&
                (!clone || !expressions.IsImmutable(m.Type))) is { } init)
        {
            throw new InvalidOperationException(
                $"{SourceLocations.Of(init.Symbol)}: DeepCopy cannot assign explicit interface init-only property " +
                $"'{init.Symbol.ToDisplayString()}'. Use a setter or implement DeepCopy().");
        }

        if (clone)
        {
            if (type.TypeKind == TypeKind.Class)
            {
                NativeAot.Check(type.InstanceConstructors.FirstOrDefault(c => c.Parameters is [var parameter] &&
                    SymbolEqualityComparer.Default.Equals(parameter.Type, type)));
            }
            EmitWithExpression(members);
        }
        else
        {
            EmitConstruction(members);
        }

        Line("}");
        _body.AppendLine();
    }

    // `with` starts from a member-wise clone that shares every object, so it only works when all mutable members can be replaced.
    private bool CanCloneWith(List<CopyMember> members)
    {
        var shared = members.FirstOrDefault(IsSharedByClone);
        if (shared is null)
        {
            return true;
        }

        return (DeepCopyTypes.HasParameterlessConstructor(type) ||
                types.Initializers.ParameterizedConstruction(type) is not null)
            ? false
            : throw CannotReplace(shared);
    }

    private bool IsReproducedByConstruction(CopyMember member) =>
        types.Initializers.IsConstantWhenConstructed(member) &&
        (expressions.IsImmutable(member.Type) ||
         (member.Type.IsReferenceType && member.Type.NullableAnnotation == NullableAnnotation.Annotated));

    private bool IsSharedByClone(CopyMember member) =>
        !expressions.IsImmutable(member.Type) && !IsReproducedByConstruction(member) &&
        (!CopyMembers.IsAssignable(member, type) || CopyMembers.IsHidden(member, type));

    private string CopyValue(CopyMember member)
    {
        var source = Access(member, "this");
        return _hasAnyManualInto && member.Type.SpecialType == SpecialType.System_Object &&
               SerializableMembers.IsAlwaysIgnored(member.Symbol)
            ? $"{RuntimeHelpers.ExtensionValueCopy}({source})"
            : expressions.Copy(source, member.Type, member);
    }

    private void EmitWithExpression(List<CopyMember> members)
    {
        if (type.TypeKind == TypeKind.Struct && members.FirstOrDefault(IsSharedByClone) is { } shared)
        {
            throw CannotReplace(shared);
        }

        // A class method can replace writable references itself. A by-value struct
        // parameter can only mutate the contents of already independent references.
        var replaced = members.Where(m => (!_hasManualInto || type.IsValueType || m.Mode == CopyMode.Initialize) &&
            CopyMembers.IsAssignable(m, type) && !expressions.IsImmutable(m.Type)).ToList();
        var explicitSlots = replaced.Where(m => m.InterfaceProperty is not null).ToList();
        // Keep one box for a struct so assignments through different interfaces all
        // update the same copy. Ordinary initializers cannot name explicit slots.
        var prefix = explicitSlots.Count != 0 ? "object copy =" : _hasManualInto ? "var copy =" : "return";
        if (replaced.Count == explicitSlots.Count)
        {
            Line(type.TypeKind == TypeKind.Struct ? $"    {prefix} this;" : $"    {prefix} this with {{ }};");
        }
        else
        {
            Line($"    {prefix} this with");
            EmitInitializer(replaced.Where(m => m.InterfaceProperty is null)
                .Select(m => (m, CopyValue(m))));
        }

        if (explicitSlots.Count != 0)
        {
            foreach (var member in explicitSlots)
            {
                Line($"    {Access(member, "copy")} = {CopyValue(member)};");
            }
        }

        var target = explicitSlots.Count == 0 ? "copy" : $"({_name})copy";
        if (_hasManualInto)
        {
            Line($"    DeepCopyInto({target});");
        }
        if (_hasManualInto || explicitSlots.Count != 0)
        {
            Line($"    return {target};");
        }
    }

    private void EmitConstruction(List<CopyMember> members)
    {
        var constructor = DeepCopyTypes.DefaultConstructor(type);
        var arguments = "";
        var constructorBound = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var requiredArguments = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
        if (constructor is null && types.Initializers.ParameterizedConstruction(type) is { } bound)
        {
            constructor = bound.Constructor;
            var setsRequired = constructor.GetAttributes().Any(a => a.AttributeClass is { } attribute &&
                TypeShapes.FullName(attribute) == "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute");
            var required = members.Where(m => m.IsRequired).Select(m => m.Symbol).ToHashSet(SymbolEqualityComparer.Default);
            arguments = string.Join(", ", bound.Arguments.Select(m =>
            {
                constructorBound.Add(m.Symbol);
                var copy = CopyValue(m);
                if (m.Type.TypeKind == TypeKind.Dynamic) copy = $"(global::System.Object?){copy}!";
                if (setsRequired || !required.Contains(m.Symbol)) return copy;

                // C# requires the same value in the argument and the object initializer.
                var local = $"requiredValue{requiredArguments.Count}";
                Line($"    {CSharpNames.Annotated(m.Type)} {local} = {copy};");
                requiredArguments.Add(m.Symbol, local);
                return local;
            }));
        }
        NativeAot.Check(constructor);

        // A base DeepCopyInto populates its own getter-only objects, including private ones.
        var uncovered = CopyMembers.EnumerateUncovered(type, types).ToList();
        var uncoveredSet = uncovered.Select(u => u.Symbol).ToHashSet(SymbolEqualityComparer.Default);
        if (!_hasManualInto && uncovered.FirstOrDefault(m =>
                m.Mode == CopyMode.ReadOnly &&
                !CopyMembers.IsPopulated(m, type, types) && !IsReproducedByConstruction(m)) is { } unpopulated)
        {
            throw CannotReplace(unpopulated);
        }

        var initialized = members
            .Where(m => constructorBound.Contains(m.Symbol)
                ? requiredArguments.ContainsKey(m.Symbol)
                : m.Mode == CopyMode.Initialize || (m.IsRequired && m.Mode == CopyMode.Assign))
            .Select(m =>
            {
                if (CopyMembers.IsHidden(m, type))
                {
                    throw new InvalidOperationException(
                        $"{SourceLocations.Of(m.Symbol)}: '{m.DeclaringType.ToDisplayString()}.{m.Name}' is hidden in " +
                        $"'{type.ToDisplayString()}'. An object initializer cannot assign a hidden init-only or required member.");
                }

                EnsureAssignable(m);
                if (requiredArguments.TryGetValue(m.Symbol, out var local)) return (m, local);
                // Only generated DeepCopyInto is guaranteed to replace a writable slot
                // before touching its contents. User code (including an inherited base DeepCopyInto) may populate it in place.
                if (m.Mode == CopyMode.Initialize || !types.GeneratesCopyInto(type) || !uncoveredSet.Contains(m.Symbol) || _hasAnyManualInto)
                    return (m, CopyValue(m));
                var source = $"this.{m.Identifier}";
                var placeholder = m.Type.TypeKind == TypeKind.Dynamic
                    ? $"({(m.Type.NullableAnnotation == NullableAnnotation.Annotated ? "object?" : "object")}){source}"
                    : source;
                return (m, placeholder);
            })
            .ToList();

        if (initialized.Count == 0)
        {
            Line($"    var copy = new {_name}({arguments});");
        }
        else
        {
            Line($"    var copy = new {_name}" + (arguments.Length == 0 ? "" : $"({arguments})"));
            EmitInitializer(initialized);
        }

        if (types.GeneratesCopyInto(type) && uncovered.Any(m =>
                m.Mode == CopyMode.Assign && constructorBound.Contains(m.Symbol)))
        {
            // Primary construction already installed independent copies. A standalone
            // DeepCopyInto still replaces these members on an existing target.
            EmitCopyFields("copy", constructorBound);
        }
        else if (types.HasCopyInto(type))
        {
            Line("    DeepCopyInto(copy);");
        }

        Line("    return copy;");
    }

    private void EmitInitializer(IEnumerable<(CopyMember Member, string Value)> assignments)
    {
        Line("    {");
        foreach (var (member, value) in assignments)
        {
            Line($"        {member.Identifier} = {value},");
        }

        Line("    };");
    }

    private void EmitDeepCopyObject()
    {
        if (type.TypeKind == TypeKind.Struct || type.IsSealed)
        {
            var modifier = type.TypeKind == TypeKind.Struct ? "public object" : ObjectMethodModifier();
            Line($"{modifier} DeepCopyObject() => DeepCopy();");
            return;
        }

        var hasOverridableBase = ObjectMethodModifier() == "public override object";
        if (type.IsAbstract && hasOverridableBase)
        {
            return;
        }

        // A derived type without its own override must not be reduced to this type.
        Line($"{ObjectMethodModifier()} DeepCopyObject()");
        Line("{");
        if (!type.IsAbstract)
        {
            Line($"    if (((object)this).GetType() == typeof({_name}))");
            Line("    {");
            Line("        return DeepCopy();");
            Line("    }");
            _body.AppendLine();
        }

        Line($"    return {expressions.CopyDerived(type)};");
        Line("}");
    }

    private string ObjectMethodModifier()
    {
        foreach (var baseType in DeepCopyTypes.Bases(type))
        {
            var existing = baseType.GetMembers(DeepCopyTypes.DeepCopyObject).OfType<IMethodSymbol>()
                .FirstOrDefault(m => m.Parameters.Length == 0 && m.DeclaredAccessibility == Accessibility.Public);
            if (existing is null && !types.IsEligible(baseType))
            {
                continue;
            }

            return existing is null || ((existing.IsVirtual || existing.IsOverride || existing.IsAbstract) && !existing.IsSealed)
                ? "public override object"
                : type.IsSealed ? "public new object" : "public virtual new object";
        }

        return type.IsSealed ? "public object" : "public virtual object";
    }

    private bool HidesBaseDeepCopy() => DeepCopyTypes.Bases(type).Any(b =>
        (types.IsEligible(b) && !b.IsAbstract) ||
        b.GetMembers(DeepCopyTypes.DeepCopy).OfType<IMethodSymbol>().Any(m =>
            m.Parameters.Length == 0 && !m.IsStatic && m.DeclaredAccessibility != Accessibility.Private));

    private void EnsureAssignable(CopyMember member)
    {
        if (!CopyMembers.IsAssignable(member, type))
        {
            var remedy = member.Mode == CopyMode.Initialize
                ? "DeepCopyInto cannot assign init-only properties. Make both accessors accessible to the derived type."
                : $"Make '{member.DeclaringType.Name}' partial so it copies its own members, or make both accessors accessible.";
            throw new InvalidOperationException(
                $"{SourceLocations.Of(member.Symbol)}: '{member.DeclaringType.ToDisplayString()}.{member.Name}' cannot be assigned from " +
                $"'{type.ToDisplayString()}', so its DeepCopy would lose the value. {remedy}");
        }
    }

    private InvalidOperationException CannotReplace(CopyMember member) => new(
        $"{SourceLocations.Of(member.Symbol)}: '{member.DeclaringType.ToDisplayString()}.{member.Name}' has no setter that DeepCopy can use, so the copy " +
        "would lose or share state. Make the member writable or provide a custom DeepCopy implementation.");

    private void Block(string offset, IEnumerable<string> statements)
    {
        Line(offset + "{");
        foreach (var statement in statements)
        {
            Line($"{offset}    {statement}");
        }

        Line(offset + "}");
    }

    private void Line(string text) => _body.Append(_indent).AppendLine(text);
}
