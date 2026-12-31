namespace ControllerTools.Markers;

/// <summary>Resolves list markers for both CRD validation and managed-field extraction.</summary>
internal readonly record struct ListTopology(string? Type, IReadOnlyList<string>? Keys)
{
    public static ListTopology Resolve(SerializableMember? member, ValidationMarkerInfo? property,
        string? inheritedType, IReadOnlyList<string>? inheritedKeys)
    {
        var conditions = member?.JsonName == "conditions" &&
            TypeShapes.TryGetSequenceElementType(TypeShapes.UnwrapNullable(member.Type), out var element) &&
            TypeShapes.IsCondition(element);
        var type = property?.ListType ?? inheritedType ?? (conditions ? "map" : null);
        // Explicit keys are validated even on a non-map. Inherited keys only apply to maps.
        if (property?.ListMapKeys.Count > 0) return new(type, property.ListMapKeys);
        if (type != "map") return new(type, null);
        if (inheritedKeys is { Count: > 0 }) return new(type, inheritedKeys);
        return new(type, conditions ? ["type"] : null);
    }
}
