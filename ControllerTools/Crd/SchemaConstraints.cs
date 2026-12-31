using ControllerTools.Markers;
using Microsoft.CodeAnalysis;

namespace ControllerTools.Crd;

/// <summary>
/// The declaration being turned into a schema and its property path from the root type, for diagnostics.
/// </summary>
internal sealed record SchemaSite(ISymbol Declaration, string Path)
{
    public InvalidOperationException Error(string message) =>
        new($"{SourceLocations.Of(Declaration)}: '{Path}': {message}");
}

/// <summary>
/// Applies validation markers to a generated schema with the applicability rules of upstream
/// <c>controller-tools/pkg/crd/markers/validation.go</c>.
/// </summary>
internal static class SchemaConstraints
{
    private const string Validations = "x-kubernetes-validations";
    private static readonly string[] Reasons = ["FieldValueRequired", "FieldValueInvalid", "FieldValueForbidden", "FieldValueDuplicate"];

    public static Dictionary<string, object?> IntOrStringSchema() => new(StringComparer.Ordinal)
    {
        ["anyOf"] = new List<object?>
        {
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["type"] = "integer" },
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["type"] = "string" }
        },
        ["x-kubernetes-int-or-string"] = true
    };

    public static void Apply(Dictionary<string, object?> schema, ValidationMarkerInfo val, SchemaSite site,
        SerializableMember? member = null)
    {
        if (val.MarkedOptional && val.MarkedRequired)
        {
            throw site.Error("conflicting optionality declarations: cannot mark the same target both optional and required.");
        }

        // Comment markers were validated on loading, but attributes accept any string.
        CheckAllowed("kubebuilder:validation:Type", val.Type, site);
        CheckAllowed("listType", val.ListType, site);
        CheckAllowed("mapType", val.MapType, site);
        CheckAllowed("structType", val.StructType, site);

        // The type decides which other constraints are legal, so it goes first. Defaults and examples go last because they are
        // checked against the finished schema.
        ApplyType(schema, val);
        ApplyNumeric(schema, val, site);
        ApplyTextual(schema, val, site);
        ApplyCollection(schema, val, site);
        ApplyExtensions(schema, val, site, member);
        ApplyDocumentation(schema, val);
        ApplyRules(schema, val, site);

        if (val.EnumValues is { Count: > 0 } values)
        {
            schema.Remove("enum");
            schema["enum"] = values.Select(v => SchemaValues.Coerce(v, schema, site, "enum value")).ToList();
        }

        if (val.HasDefault && SchemaValues.Coerce(val.DefaultValue, schema, site, "default") is { } defaultValue)
        {
            schema["default"] = defaultValue;
        }

        if (val.HasExample && SchemaValues.Coerce(val.ExampleValue, schema, site, "example") is { } example)
        {
            schema["example"] = example;
        }
    }

    private static void CheckAllowed(string marker, string? value, SchemaSite site)
    {
        if (!string.IsNullOrEmpty(value) && MarkerRegistry.Find(marker)!.AllowedValues is { } allowed && !allowed.Contains(value))
        {
            throw site.Error($"invalid {marker} '{value}'. Valid values: {string.Join(", ", allowed)}.");
        }
    }

    private static void ApplyType(Dictionary<string, object?> schema, ValidationMarkerInfo val)
    {
        if (!string.IsNullOrEmpty(val.Type))
        {
            schema["type"] = val.Type;

            // Clear structural fields of the inferred CLR type that the explicit type contradicts.
            RemoveAll(schema, "format", "anyOf", "x-kubernetes-int-or-string", "additionalProperties");
            if (val.Type != "object")
            {
                RemoveAll(schema, "properties", "required");
            }

            if (val.Type != "array")
            {
                RemoveAll(schema, "items", "x-kubernetes-list-type", "x-kubernetes-list-map-keys");
            }
        }

        if (val.IntOrString == true)
        {
            RemoveAll(schema, "type", "format", "properties", "required", "additionalProperties", "items");
            foreach (var (key, value) in IntOrStringSchema())
            {
                schema[key] = value;
            }
        }
        else if (val.IntOrString == false)
        {
            schema.Remove("x-kubernetes-int-or-string");
        }

        if (!string.IsNullOrEmpty(val.Format))
        {
            schema["format"] = val.Format;
        }

        SetFlag(schema, "nullable", val.Nullable);
    }

    private static void ApplyNumeric(Dictionary<string, object?> schema, ValidationMarkerInfo val, SchemaSite site)
    {
        if (val.MultipleOf is { } mult && mult <= 0)
        {
            throw site.Error($"multipleOf must be strictly greater than 0, got {mult}.");
        }

        SetNumber("minimum", val.Minimum);
        SetNumber("maximum", val.Maximum);
        SetNumber("multipleOf", val.MultipleOf);
        SetExclusive("exclusiveMinimum", val.ExclusiveMinimum);
        SetExclusive("exclusiveMaximum", val.ExclusiveMaximum);

        var hasMin = TryGetDouble(schema, "minimum", out var min);
        var hasMax = TryGetDouble(schema, "maximum", out var max);
        var exMin = schema.GetValueOrDefault("exclusiveMinimum") is true;
        var exMax = schema.GetValueOrDefault("exclusiveMaximum") is true;

        if (exMin && !hasMin)
        {
            throw site.Error("exclusiveMinimum requires minimum to be specified.");
        }

        if (exMax && !hasMax)
        {
            throw site.Error("exclusiveMaximum requires maximum to be specified.");
        }

        if (hasMin && hasMax)
        {
            if ((exMin || exMax) && min >= max)
            {
                throw site.Error($"minimum ({min}) must be strictly less than maximum ({max}) when an exclusive bound is set.");
            }

            if (min > max)
            {
                throw site.Error($"minimum ({min}) cannot exceed maximum ({max}).");
            }
        }

        void SetNumber(string keyword, double? value)
        {
            if (value is null)
            {
                return;
            }

            RequireNumeric(keyword);
            if (TypeOf(schema) == "integer" && !double.IsInteger(value.Value))
            {
                throw site.Error($"cannot apply non-integral {keyword} ({value}) to an integer value.");
            }

            schema[keyword] = SchemaValues.NormalizeNumber(value.Value);
        }

        void SetExclusive(string keyword, bool? value)
        {
            if (value == true)
            {
                RequireNumeric(keyword);
            }

            SetFlag(schema, keyword, value);
        }

        void RequireNumeric(string keyword)
        {
            if (TypeOf(schema) is not ("integer" or "number"))
            {
                throw site.Error($"{keyword} must be applied to a numeric value, found {DescribeType(schema)}.");
            }
        }
    }

    private static void ApplyTextual(Dictionary<string, object?> schema, ValidationMarkerInfo val, SchemaSite site)
    {
        RequireNonNegative("minLength", val.MinLength, site);
        RequireNonNegative("maxLength", val.MaxLength, site);

        Set("minLength", val.MinLength);
        Set("maxLength", val.MaxLength);
        Set("pattern", string.IsNullOrEmpty(val.Pattern) ? null : val.Pattern);

        if (val.IsK8sRequired && TypeOf(schema) == "string" && !schema.ContainsKey("minLength"))
        {
            schema["minLength"] = 1;
        }

        ValidateMinMax(schema, "minLength", "maxLength", site);

        void Set(string keyword, object? value)
        {
            if (value is null)
            {
                return;
            }

            if (TypeOf(schema) != "string" && !schema.ContainsKey("x-kubernetes-int-or-string"))
            {
                throw site.Error($"{keyword} must be applied to a textual value, found {DescribeType(schema)}.");
            }

            schema[keyword] = value;
        }
    }

    private static void ApplyCollection(Dictionary<string, object?> schema, ValidationMarkerInfo val, SchemaSite site)
    {
        RequireNonNegative("minItems", val.MinItems, site);
        RequireNonNegative("maxItems", val.MaxItems, site);
        RequireNonNegative("minProperties", val.MinProperties, site);
        RequireNonNegative("maxProperties", val.MaxProperties, site);

        Set("array", "minItems", val.MinItems);
        Set("array", "maxItems", val.MaxItems);
        Set("array", "uniqueItems", val.UniqueItems == true ? true : null);
        Set("object", "minProperties", val.MinProperties);
        Set("object", "maxProperties", val.MaxProperties);
        if (val.UniqueItems == false)
        {
            schema.Remove("uniqueItems");
        }

        if (val.IsK8sRequired)
        {
            if (TypeOf(schema) == "array" && !schema.ContainsKey("minItems"))
            {
                schema["minItems"] = 1;
            }
            else if (TypeOf(schema) == "object" && !schema.ContainsKey("minProperties"))
            {
                schema["minProperties"] = 1;
            }
        }

        ValidateMinMax(schema, "minItems", "maxItems", site);
        ValidateMinMax(schema, "minProperties", "maxProperties", site);

        if (val.Items is not null)
        {
            if (TypeOf(schema) != "array" || schema.GetValueOrDefault("items") is not Dictionary<string, object?> items)
            {
                throw site.Error($"validation:items constraints must be applied to an array, found {DescribeType(schema)}.");
            }

            Apply(items, val.Items, site with { Path = site.Path + "[]" });
        }

        void Set(string type, string keyword, object? value)
        {
            if (value is null)
            {
                return;
            }

            if (TypeOf(schema) != type)
            {
                throw site.Error($"{keyword} must be applied to an {type}, found {DescribeType(schema)}.");
            }

            schema[keyword] = value;
        }
    }

    private static void ApplyExtensions(Dictionary<string, object?> schema, ValidationMarkerInfo val, SchemaSite site,
        SerializableMember? member)
    {
        SetFlag(schema, "x-kubernetes-preserve-unknown-fields", val.PreserveUnknownFields);
        SetFlag(schema, "x-kubernetes-embedded-resource", val.EmbeddedResource);
        if (val.PreserveUnknownFields == true)
        {
            // Mutually exclusive in Kubernetes structural schemas.
            schema.Remove("additionalProperties");
        }

        // Only infer list semantics when the wire schema still has typed array items.
        var (listType, keys) = ListTopology.Resolve(schema.ContainsKey("items") ? member : null, val,
            schema.GetValueOrDefault("x-kubernetes-list-type") as string,
            schema.GetValueOrDefault("x-kubernetes-list-map-keys") as IReadOnlyList<string>);
        if (!string.IsNullOrEmpty(listType))
        {
            if (TypeOf(schema) != "array")
            {
                throw site.Error($"must apply listType to an array, found {DescribeType(schema)}.");
            }

            schema["x-kubernetes-list-type"] = listType;
            if (listType != "map")
            {
                schema.Remove("x-kubernetes-list-map-keys");
            }
        }

        if (!string.IsNullOrEmpty(val.MapType))
        {
            if (TypeOf(schema) != "object")
            {
                throw site.Error($"must apply mapType to an object, found {DescribeType(schema)}.");
            }

            schema["x-kubernetes-map-type"] = val.MapType;
        }

        if (!string.IsNullOrEmpty(val.StructType))
        {
            if (TypeOf(schema) != "object")
            {
                throw site.Error($"must apply structType to an object, found {DescribeType(schema)}.");
            }

            schema["x-kubernetes-map-type"] = val.StructType;
        }

        if (keys is { Count: > 0 })
        {
            if (TypeOf(schema) != "array")
            {
                throw site.Error($"must apply listMapKey to an array, found {DescribeType(schema)}.");
            }

            if (schema.GetValueOrDefault("x-kubernetes-list-type") as string != "map")
            {
                throw site.Error("must apply listMapKey to an associative-list (listType=map).");
            }

            var itemProps = (schema.GetValueOrDefault("items") as Dictionary<string, object?>)
                ?.GetValueOrDefault("properties") as Dictionary<string, object?>;
            var distinctKeys = keys.Distinct(StringComparer.Ordinal).ToList();
            foreach (var key in distinctKeys)
            {
                if (itemProps?.ContainsKey(key) != true)
                {
                    throw site.Error($"listMapKey '{key}' does not exist in array item properties.");
                }
            }

            schema["x-kubernetes-list-map-keys"] = distinctKeys;
        }
    }

    private static void ApplyDocumentation(Dictionary<string, object?> schema, ValidationMarkerInfo val)
    {
        SetText(schema, "title", val.Title);
        if (val.ExternalDocs is { } docs)
        {
            var entry = new Dictionary<string, object?>(StringComparer.Ordinal);
            SetText(entry, "description", docs.Description);
            entry["url"] = docs.Url;
            schema["externalDocs"] = entry;
        }
    }

    private static void ApplyRules(Dictionary<string, object?> schema, ValidationMarkerInfo val, SchemaSite site)
    {
        if (val.IsImmutable)
        {
            AddValidationRule(schema, new XValidationRuleInfo
            {
                Rule = "self == oldSelf",
                Message = "field is immutable"
            });
        }

        foreach (var rule in val.XValidations)
        {
            if (!string.IsNullOrEmpty(rule.Reason) && !Reasons.Contains(rule.Reason, StringComparer.Ordinal))
            {
                throw site.Error($"invalid XValidation reason '{rule.Reason}'. Valid values: {string.Join(", ", Reasons)}.");
            }

            AddValidationRule(schema, rule);
        }

        foreach (var fields in val.AtMostOneOf)
        {
            AddOneOf(fields, $"{CountExpression(fields)} <= 1", "at most one of the fields in", "may be set");
        }

        foreach (var fields in val.ExactlyOneOf)
        {
            AddOneOf(fields, $"{CountExpression(fields)} == 1", "exactly one of the fields in", "must be set");
        }

        foreach (var fields in val.AtLeastOneOf)
        {
            AddOneOf(fields, string.Join("||", fields.Select(f => $"has(self.{f})")), "at least one of the fields in", "must be set");
        }

        void AddOneOf(List<string> fields, string rule, string prefix, string suffix)
        {
            var properties = schema.GetValueOrDefault("properties") as Dictionary<string, object?>;
            var required = schema.GetValueOrDefault("required") as List<string>;
            foreach (var field in fields)
            {
                if (properties?.ContainsKey(field) != true)
                {
                    throw site.Error($"OneOf constraint refers to unknown field '{field}'.");
                }

                if (required?.Contains(field) == true)
                {
                    throw site.Error($"field '{field}' is part of a OneOf constraint and cannot be required.");
                }
            }

            AddValidationRule(schema, new XValidationRuleInfo { Rule = rule, Message = $"{prefix} [{string.Join(' ', fields)}] {suffix}" });
        }
    }

    internal static void AddValidationRule(Dictionary<string, object?> schema, XValidationRuleInfo rule)
    {
        var entry = new Dictionary<string, object?>(StringComparer.Ordinal);
        SetText(entry, "fieldPath", rule.FieldPath);
        SetText(entry, "message", rule.Message);
        SetText(entry, "messageExpression", rule.MessageExpression);
        SetFlag(entry, "optionalOldSelf", rule.OptionalOldSelf);
        SetText(entry, "reason", rule.Reason);
        entry["rule"] = rule.Rule;

        if (schema.GetValueOrDefault(Validations) is not List<object?> rules)
        {
            schema[Validations] = rules = [];
        }

        // The same rule may be declared on both the property and its type.
        if (!rules.OfType<Dictionary<string, object?>>().Any(r => r.Count == entry.Count && !r.Except(entry).Any()))
        {
            rules.Add(entry);
        }
    }

    private static void RequireNonNegative(string keyword, int? value, SchemaSite site)
    {
        if (value is < 0)
        {
            throw site.Error($"{keyword} must be non-negative, got {value.Value}.");
        }
    }

    private static void ValidateMinMax(Dictionary<string, object?> schema, string minKey, string maxKey, SchemaSite site)
    {
        if (TryGetLong(schema, minKey, out var min) && TryGetLong(schema, maxKey, out var max) && min > max)
        {
            throw site.Error($"{minKey} ({min}) cannot exceed {maxKey} ({max}).");
        }
    }

    private static bool TryGetDouble(Dictionary<string, object?> schema, string key, out double result)
    {
        switch (schema.GetValueOrDefault(key))
        {
            case double d:
                result = d;
                return true;
            case long l:
                result = l;
                return true;
            case int i:
                result = i;
                return true;
            default:
                result = 0;
                return false;
        }
    }

    private static bool TryGetLong(Dictionary<string, object?> schema, string key, out long result)
    {
        switch (schema.GetValueOrDefault(key))
        {
            case long l:
                result = l;
                return true;
            case int i:
                result = i;
                return true;
            default:
                result = 0;
                return false;
        }
    }

    private static string CountExpression(List<string> fields) =>
        string.Join('+', fields.Select(f => $"(has(self.{f})?1:0)"));

    private static string? TypeOf(Dictionary<string, object?> schema) => schema.GetValueOrDefault("type") as string;

    private static string DescribeType(Dictionary<string, object?> schema) =>
        TypeOf(schema) is { } type ? $"type '{type}'" : "a value without a type";

    private static void SetText(Dictionary<string, object?> target, string key, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            target[key] = value;
        }
    }

    private static void SetFlag(Dictionary<string, object?> target, string key, bool? value)
    {
        if (value == true)
        {
            target[key] = true;
        }
        else if (value == false)
        {
            target.Remove(key);
        }
    }

    private static void RemoveAll(Dictionary<string, object?> schema, params ReadOnlySpan<string> keys)
    {
        foreach (var key in keys)
        {
            schema.Remove(key);
        }
    }
}
