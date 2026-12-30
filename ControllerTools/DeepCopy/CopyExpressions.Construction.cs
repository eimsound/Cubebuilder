using ControllerTools.Markers;
using Microsoft.CodeAnalysis;

namespace ControllerTools.DeepCopy;

internal sealed partial class CopyExpressions
{
    public Dictionary<INamedTypeSymbol, string> Constructions { get; } = new(SymbolEqualityComparer.Default);

    // Emit one exact-runtime-type arm for both statically typed and erased values.
    // Only direct storage is assigned. Arbitrary getters/setters may change state.
    public bool TryConstruct(INamedTypeSymbol type, CopyMember? site = null)
    {
        if (Constructions.ContainsKey(type))
        {
            return true;
        }
        if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct) || type.IsAbstract || JsonMetadata.IsOpen(type) ||
            !json.IsAccessible(type) || JsonMetadata.IsFramework(type) || TypeShapes.HasJsonConverter(type) ||
            !SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, types.Assembly) ||
            SerializableMembers.DeserializationConstructor(type) is not { } constructor || !Accessible(constructor))
        {
            return false;
        }

        var population = PopulateOperation.For(type);
        var state = CopyMembers.Enumerate(type).ToList();
        var arguments = new List<CopyMember>();
        if (population is null)
        {
            if (SerializableMembers.GetWireContractError(type, out var wire) is not null)
            {
                return false;
            }
            var fields = new Dictionary<ISymbol, SerializableMember>(SymbolEqualityComparer.Default);
            if (!constructor.IsImplicitlyDeclared &&
                !(constructor.Parameters.IsEmpty && MemberInitializers.HasEmptyConstructorChain(type)) &&
                !types.Initializers.ForwardsParameters(constructor, wire, fields))
            {
                return false;
            }

            foreach (var bound in wire.Where(m => m.IsConstructorBound).OrderBy(m => m.ConstructorParameter!.Ordinal))
            {
                if (!Accessible(bound.Symbol) || bound.Symbol is IPropertySymbol p && !Accessible(p.GetMethod) ||
                    !SymbolEqualityComparer.IncludeNullability.Equals(bound.Type, bound.ConstructorParameter!.Type))
                {
                    return false;
                }
                arguments.Add(new CopyMember(bound.Symbol, bound.Type, CopyMode.ReadOnly, false));
                state.RemoveAll(m => !m.IsRequired && (SymbolEqualityComparer.Default.Equals(m.Symbol, bound.Symbol) ||
                    fields.GetValueOrDefault(m.Symbol.OriginalDefinition) == bound));
            }
        }

        if (state.Any(m => m.Mode == CopyMode.ReadOnly || !Accessible(m.Symbol) || CopyMembers.IsHidden(m, type) ||
            m.Symbol is IPropertySymbol p && (!CopyMembers.HasImplicitBackingField(p) ||
                !Accessible(p.GetMethod) || !Accessible(p.SetMethod))))
        {
            return false;
        }
        CopyMembers.ValidateOverrides(type);
        NativeAot.Check(constructor);
        foreach (var member in arguments.Concat(state))
        {
            NativeAot.Check(member.Symbol);
            if (member.Symbol is IPropertySymbol property)
            {
                NativeAot.Check(property.GetMethod);
                NativeAot.Check(property.SetMethod);
            }
        }

        // Reserve the arm before descending into recursive element/member types.
        Constructions.Add(type, string.Empty);
        var name = CSharpNames.NonNullable(type);
        string Read(CopyMember member) => Copy($"src.{member.Identifier}", member.Type, member);
        var create = $"new {name}({string.Join(", ", arguments.Select(Read))})";
        if (state.Count != 0)
        {
            create += " { " + string.Join(", ", state.Select(m => $"{m.Identifier} = {Read(m)}")) + " }";
        }
        var statements = new List<string> { $"var src = ({name})value;", $"var dest = {create};" };
        if (population is not null)
        {
            var populationSite = site is not null &&
                (SerializableMembers.HasJsonExtensionData(site.Symbol) || TypeShapes.HasJsonConverter(site.Symbol))
                ? site
                : new CopyMember(type, type, CopyMode.ReadOnly, false);
            statements.AddRange(Populate("src", "dest", population, populationSite));
        }
        statements.Add("copied = dest;");
        statements.Add("return true;");
        Constructions[type] = $"        if (value.GetType() == typeof({CSharpNames.TypeOf(type)}))\n" +
            "        {\n            " + string.Join("\n            ", statements) + "\n        }";
        return true;

        bool Accessible(ISymbol? symbol) => symbol is not null && types.Compilation.IsSymbolAccessibleWithin(symbol, types.Assembly);
    }
}
