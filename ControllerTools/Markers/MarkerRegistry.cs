using System.Text.Json;

namespace ControllerTools.Markers;

[Flags]
public enum MarkerTarget
{
    None = 0,
    Package = 1,
    Type = 2,
    Field = 4,
    Method = 8
}

public enum MarkerValueKind
{
    /// <summary>The marker is a pure flag and takes no value.</summary>
    Flag,

    Bool,
    Int,
    Number,
    String,
    List,
    AnyList,
    Raw,
    Literal,

    /// <summary>JSON literal (or <c>ref(...)</c> expression), used by <c>+default=...</c>.</summary>
    Json
}

/// <summary>
/// Declares the syntax, valid targets, and documentation of one marker.
/// </summary>
public sealed record MarkerDefinition(
    string Name,
    MarkerValueKind Value,
    MarkerTarget Targets,
    string Category = "",
    string Summary = "")
{
    /// <summary>Named arguments, or <see langword="null"/> when the marker takes a single anonymous value.</summary>
    public IReadOnlyDictionary<string, MarkerValueKind>? Arguments { get; init; }

    /// <summary>Required arguments. Each entry lists interchangeable spellings of the same argument.</summary>
    public IReadOnlyList<string[]> Required { get; init; } = [];

    public bool Optional { get; init; }

    public IReadOnlyList<string>? AllowedValues { get; init; }

    /// <summary>Which generator(s) consume this marker (for <c>controller-gen -w</c>).</summary>
    public IReadOnlyList<string> Generators { get; init; } = ["crd"];
}

/// <summary>
/// The single source of truth for the markers understood by ControllerTools: canonical names, aliases, argument names, and value types.
/// </summary>
public static class MarkerRegistry
{
    public const string ItemsPrefix = "kubebuilder:validation:items:";
    private const string ValidationPrefix = "kubebuilder:validation:";
    private const string KubebuilderPrefix = "kubebuilder:";
    private const string GenClientPrefix = "genclient:";

    private static readonly HashSet<string> SupportedGenClientVerbs = new(StringComparer.Ordinal)
    {
        "create", "update", "updateStatus", "delete", "deleteWithResult", "deleteCollection",
        "get", "list", "watch", "patch", "apply", "applyStatus"
    };

    // Injection points and documentation directives that other tools consume.
    private static readonly string[] ForeignPrefixes = ["kubebuilder:scaffold", "kubebuilder:docs-gen:"];

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["optional"] = "kubebuilder:validation:Optional",
        ["k8s:optional"] = "kubebuilder:validation:Optional",
        ["required"] = "kubebuilder:validation:Required",
        ["kubebuilder:validation:Nullable"] = "nullable",
        ["k8s:maxItems"] = "kubebuilder:validation:MaxItems",
        ["k8s:minimum"] = "kubebuilder:validation:Minimum",
        ["k8s:maximum"] = "kubebuilder:validation:Maximum",
        ["k8s:listType"] = "listType",
        ["kubebuilder:listType"] = "listType",
        ["k8s:listMapKey"] = "listMapKey",
        ["kubebuilder:listMapKey"] = "listMapKey",
        ["kubebuilder:mapType"] = "mapType",
        ["kubebuilder:structType"] = "structType",
        ["kubebuilder:validation:XIntOrString"] = "kubebuilder:validation:IntOrString",
        ["kubebuilder:validation:XEmbeddedResource"] = "kubebuilder:validation:EmbeddedResource",
        ["kubebuilder:validation:XPreserveUnknownFields"] = "kubebuilder:pruning:PreserveUnknownFields",
        ["kubebuilder:validation:PreserveUnknownFields"] = "kubebuilder:pruning:PreserveUnknownFields",
        ["kubebuilder:validation:Title"] = "kubebuilder:title",
        ["kubebuilder:validation:Example"] = "kubebuilder:example",
        ["kubebuilder:validation:ExternalDocs"] = "kubebuilder:externalDocs"
    };

    // Upstream pkg/crd/markers/validation.go & package.go restrict short +optional/+required and +k8s:* validation aliases to fields only,
    // whereas +kubebuilder:validation:Optional and +kubebuilder:validation:Required apply to both package/file and field targets.
    private static readonly HashSet<string> FieldOnlyAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        "optional",
        "k8s:optional",
        "required",
        "k8s:maxItems",
        "k8s:minimum",
        "k8s:maximum"
    };

    private static readonly Dictionary<string, MarkerDefinition> Definitions = BuildDefinitions();

    // Longest first, so that a marker never matches a shorter named-argument prefix of another marker.
    private static readonly string[] NamedArgumentPrefixes = Definitions.Values
        .Where(d => d.Arguments is not null)
        .Select(d => d.Name)
        .Concat(Aliases.Where(a => Definitions[a.Value].Arguments is not null).Select(a => a.Key))
        .OrderByDescending(n => n.Length)
        .ThenBy(n => n, StringComparer.Ordinal)
        .ToArray();

    /// <summary>All canonical marker definitions registered in ControllerTools.</summary>
    public static IEnumerable<MarkerDefinition> All => Definitions.Values;

    // controller-gen documents package directives at their Go target even
    // when C# can attach them to the containing class or one of its methods.
    public static IEnumerable<MarkerDefinition> HelpDefinitions()
    {
        foreach (var definition in All)
        {
            if (definition.Name == ValidationPrefix + "IntOrString") continue;
            var target = definition.Name switch
            {
                "groupName" or "versionName" or "kubebuilder:rbac" or "kubebuilder:webhook" or
                    "kubebuilder:webhookconfiguration" => MarkerTarget.Package,
                ValidationPrefix + "EmbeddedResource" => MarkerTarget.Field,
                "k8s:enum" => MarkerTarget.Type,
                _ => definition.Targets
            };
            var arguments = definition.Name switch
            {
                "kubebuilder:resource" => definition.Arguments!.Where(pair =>
                    pair.Key is "categories" or "path" or "scope" or "shortName" or "singular").ToDictionary(),
                "kubebuilder:subresource:scale" => definition.Arguments!.Where(pair =>
                    pair.Key is "specpath" or "statuspath" or "selectorpath").ToDictionary(),
                _ => definition.Arguments
            };
            yield return definition with { Targets = target, Arguments = arguments };
        }
        foreach (var name in FieldOnlyAliases.Concat(["k8s:listType", "k8s:listMapKey",
                     ValidationPrefix + "XPreserveUnknownFields", ValidationPrefix + "XEmbeddedResource", ValidationPrefix + "XIntOrString"]))
        {
            yield return Find(name)! with { Name = name };
        }
        yield return Definitions["k8s:enum"] with { Targets = MarkerTarget.Field, Category = "", Summary = "" };
    }

    /// <summary>All alias -> canonical marker mappings.</summary>
    public static IReadOnlyDictionary<string, string> AllAliases => Aliases;

    /// <summary>
    /// Resolves a marker name to its definition, following aliases.
    /// </summary>
    public static MarkerDefinition? Find(string name)
    {
        var resolved = Definitions.GetValueOrDefault(Aliases.GetValueOrDefault(name, name));
        return resolved is not null && FieldOnlyAliases.Contains(name)
            ? resolved with { Targets = MarkerTarget.Field }
            : resolved;
    }

    /// <summary>True when <paramref name="marker"/> resolves to the canonical marker <paramref name="canonicalName"/>.</summary>
    public static bool Is(ParsedMarker marker, string canonicalName) =>
        Find(marker.Name)?.Name.Equals(canonicalName, StringComparison.Ordinal) == true;

    /// <summary>
    /// Finds the named-argument marker that <paramref name="body"/> starts with
    /// (e.g. <c>kubebuilder:rbac</c> for <c>kubebuilder:rbac:groups=apps</c>).
    /// </summary>
    public static string? FindNamedArgumentPrefix(string body) =>
        NamedArgumentPrefixes.FirstOrDefault(prefix =>
            body.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            (body.Length == prefix.Length || body[prefix.Length] == ':'));

    /// <summary>
    /// Validates the marker name, argument names, required arguments, value types, and optional declaration target.
    /// Unknown <c>+kubebuilder:*</c> or <c>+k8s:*</c> validation markers are rejected; markers of other tools are ignored.
    /// </summary>
    public static void Validate(ParsedMarker marker, MarkerTarget? target = null)
    {
        if (ForeignPrefixes.Any(p => marker.Name.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var definition = Find(marker.Name);
        if (definition is null)
        {
            if (marker.Name.StartsWith(KubebuilderPrefix, StringComparison.OrdinalIgnoreCase) ||
                marker.Name.StartsWith(GenClientPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw marker.Error($"unknown marker '+{marker.Name}'.");
            }

            return;
        }

        try
        {
            if (definition.Arguments is { } arguments)
            {
                ValidateArguments(marker, definition, arguments);
            }
            else
            {
                ValidatePositional(marker, definition);
            }
        }
        catch (FormatException ex)
        {
            throw marker.Error(ex.Message);
        }

        var actualTarget = target ?? MarkerTarget.None;
        if ((definition.Targets & actualTarget) == 0)
        {
            throw marker.Error(
                $"cannot be applied to {DescribeTarget(actualTarget)}; allowed targets: {DescribeAllowedTargets(definition.Targets)}.");
        }
    }

    private static string DescribeTarget(MarkerTarget target) => target switch
    {
        MarkerTarget.None => "an unmatched location (such as inside a method body or statement)",
        MarkerTarget.Package => "package/file scope",
        MarkerTarget.Type => "a type declaration",
        MarkerTarget.Field => "a field/property",
        MarkerTarget.Method => "a method",
        _ => target.ToString()
    };

    private static string DescribeAllowedTargets(MarkerTarget targets)
    {
        var parts = new List<string>(4);
        if ((targets & MarkerTarget.Package) != 0) parts.Add("package/file");
        if ((targets & MarkerTarget.Type) != 0) parts.Add("type");
        if ((targets & MarkerTarget.Field) != 0) parts.Add("field/property");
        if ((targets & MarkerTarget.Method) != 0) parts.Add("method");
        return string.Join(", ", parts);
    }

    private static void ValidateArguments(
        ParsedMarker marker,
        MarkerDefinition definition,
        IReadOnlyDictionary<string, MarkerValueKind> arguments)
    {
        if (!string.IsNullOrEmpty(marker.PositionalValue))
        {
            throw marker.Error($"expected named arguments ({string.Join(", ", arguments.Keys)}).");
        }

        foreach (var key in marker.Arguments.Keys)
        {
            if (!arguments.TryGetValue(key, out var kind))
            {
                throw marker.Error($"unknown argument '{key}'. Supported arguments: {string.Join(", ", arguments.Keys)}.");
            }

            // The typed accessors throw for malformed values.
            _ = kind switch
            {
                MarkerValueKind.Bool => marker.GetBool(key),
                MarkerValueKind.List => marker.GetStringList(key),
                MarkerValueKind.Int => (object?)marker.GetInt(key),
                _ => null
            };
        }

        foreach (var spellings in definition.Required)
        {
            var present = spellings.Where(marker.Arguments.ContainsKey).ToList();
            if (present.Count == 0 ||
                present.All(s => arguments[s] != MarkerValueKind.List && string.IsNullOrWhiteSpace(marker.GetString(s))))
            {
                throw marker.Error($"missing required argument '{spellings[0]}'.");
            }
        }
    }

    private static void ValidatePositional(ParsedMarker marker, MarkerDefinition definition)
    {
        if (marker.Arguments.Count > 0)
        {
            throw marker.Error("named arguments are not supported.");
        }

        if (string.IsNullOrEmpty(marker.PositionalValue))
        {
            if (definition.Value != MarkerValueKind.Flag && !definition.Optional)
            {
                throw marker.Error("a value is required.");
            }

            return;
        }

        switch (definition.Value)
        {
            case MarkerValueKind.Flag:
                throw marker.Error("this marker does not take a value.");
            case MarkerValueKind.Bool:
                marker.GetPositionalBool();
                break;
            case MarkerValueKind.String:
                ParsedMarker.ParseScalarString(marker.PositionalValue);
                break;
            case MarkerValueKind.List:
                marker.GetPositionalList();
                break;
            case MarkerValueKind.Int:
                marker.GetPositionalInt();
                break;
            case MarkerValueKind.Number:
                marker.GetPositionalDouble();
                break;
            case MarkerValueKind.Literal:
                marker.GetPositionalLiteral();
                break;
            case MarkerValueKind.Json:
                ParseKubernetesDefaultJson(marker);
                break;
        }

        if (definition.AllowedValues is { } allowed &&
            !allowed.Contains(marker.GetPositionalString()!, StringComparer.Ordinal))
        {
            throw marker.Error($"value must be one of: {string.Join(", ", allowed)}.");
        }

        if (definition.Name is "genclient:onlyVerbs" or "genclient:skipVerbs")
        {
            ValidateGenClientVerbs(marker);
        }
    }

    private static void ValidateGenClientVerbs(ParsedMarker marker)
    {
        var raw = marker.PositionalValue?.Trim() ?? string.Empty;
        var verbs = raw.Split(',', StringSplitOptions.TrimEntries);
        if (verbs.Length == 0 || verbs.Any(string.IsNullOrEmpty))
        {
            throw marker.Error("expected a comma-separated list of Kubernetes client verbs.");
        }

        foreach (var verb in verbs)
        {
            if (!SupportedGenClientVerbs.Contains(verb))
            {
                throw marker.Error($"unsupported verb '{verb}'. Supported verbs: {string.Join(", ", SupportedGenClientVerbs)}.");
            }
        }
    }

    /// <summary>
    /// Parses a <c>+default=...</c> value as strict JSON (or ignores <c>ref(...)</c> per upstream <c>validation.go:933</c>).
    /// </summary>
    internal static (bool IgnoredRef, object? Value) ParseKubernetesDefaultJson(ParsedMarker marker)
    {
        var raw = marker.PositionalValue?.Trim() ?? string.Empty;
        if (raw.StartsWith("ref(", StringComparison.Ordinal) && raw.EndsWith(')'))
        {
            return (true, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(raw, new JsonDocumentOptions { AllowDuplicateProperties = false });
            return (false, MarkerValueParser.ConvertJson(doc.RootElement));
        }
        catch (JsonException ex)
        {
            throw marker.Error($"expected a valid JSON literal for '+default': {ex.Message}");
        }
    }

    private static Dictionary<string, MarkerDefinition> BuildDefinitions()
    {
        const MarkerTarget Pkg = MarkerTarget.Package;
        const MarkerTarget Typ = MarkerTarget.Type;
        const MarkerTarget Fld = MarkerTarget.Field;
        const MarkerTarget Mtd = MarkerTarget.Method;
        const MarkerTarget TypFld = Typ | Fld;

        var all = new List<MarkerDefinition>
        {
            // Package and object markers
            new("groupName", MarkerValueKind.String, Pkg | Typ, "CRD", "Specifies the API group name for this package/directory.")
            {
                Optional = true,
                Generators = ["crd"]
            },
            new("versionName", MarkerValueKind.String, Pkg | Typ, "CRD", "Overrides the API version name for this package/directory.")
            {
                Generators = ["crd"]
            },
            new("kubebuilder:skip", MarkerValueKind.Flag, Pkg, "CRD", "Excludes this directory from CRD generation.")
            {
                Generators = ["crd"]
            },
            new("kubebuilder:object:root", MarkerValueKind.Bool, Typ, "object", "Marks a type as a Kubernetes root API object.")
            {
                Generators = ["object"]
            },
            new("kubebuilder:object:generate", MarkerValueKind.Bool, Pkg | Typ, "object", "Enables or disables DeepCopy code generation.")
            {
                Generators = ["object"]
            },

            new("k8s:deepcopy-gen", MarkerValueKind.Raw, Pkg | Typ, "object", "Controls DeepCopy generation.") { Generators = ["object"] },
            new("k8s:deepcopy-gen:interfaces", MarkerValueKind.String, Typ, "object", "Specifies object interfaces.") { Generators = ["object"] },
            new("k8s:enum", MarkerValueKind.Flag, TypFld, "CRD", "Marks an enum type."),

            // ApplyConfiguration markers
            new("kubebuilder:ac:generate", MarkerValueKind.Bool, Pkg | Typ, "apply",
                "Overrides enabling or disabling applyconfiguration generation for the package or type.")
            {
                Generators = ["applyconfiguration"]
            },
            new("kubebuilder:ac:output:package", MarkerValueKind.String, Pkg, "apply",
                "Overrides the default output package for applyconfiguration generation (default: \"applyconfiguration\").")
            {
                Generators = ["applyconfiguration"]
            },

            // Upstream Kubernetes code-generator +genclient markers (k8s.io/code-generator/cmd/client-gen/generators/util/tags.go)
            new("genclient", MarkerValueKind.Flag, Typ) { Generators = [] },
            new("genclient:nonNamespaced", MarkerValueKind.Flag, Typ) { Generators = [] },
            new("genclient:noStatus", MarkerValueKind.Flag, Typ) { Generators = [] },
            new("genclient:noVerbs", MarkerValueKind.Flag, Typ) { Generators = [] },
            new("genclient:readonly", MarkerValueKind.Flag, Typ) { Generators = [] },
            new("genclient:onlyVerbs", MarkerValueKind.Raw, Typ) { Generators = [] },
            new("genclient:skipVerbs", MarkerValueKind.Raw, Typ) { Generators = [] },
            new("genclient:method", MarkerValueKind.Raw, Typ) { Generators = [] },

            // CRD root type markers
            new("kubebuilder:storageversion", MarkerValueKind.Flag, Typ, "CRD", "Marks this version as the storage version for conversion."),
            new("kubebuilder:skipversion", MarkerValueKind.Flag, Typ, "CRD", "Omits this version from the generated CRD versions list."),
            new("kubebuilder:unservedversion", MarkerValueKind.Flag, Typ, "CRD", "Marks this version as served: false in the CRD."),
            new("kubebuilder:subresource:status", MarkerValueKind.Flag, Typ, "CRD", "Enables the /status subresource on the CRD."),
            Named("kubebuilder:deprecatedversion", Typ, "CRD", "Marks this CRD version as deprecated.", [],
                ("warning", MarkerValueKind.String)),
            Named("kubebuilder:subresource:scale", Typ, "CRD", "Enables the /scale subresource on the CRD.",
                [["specpath", "specReplicasPath"], ["statuspath", "statusReplicasPath"]],
                ("specpath", MarkerValueKind.String), ("specReplicasPath", MarkerValueKind.String),
                ("statuspath", MarkerValueKind.String), ("statusReplicasPath", MarkerValueKind.String),
                ("selectorpath", MarkerValueKind.String), ("labelSelectorPath", MarkerValueKind.String)),
            Named("kubebuilder:printcolumn", Typ, "CRD", "Adds an additional printer column to kubectl get output.",
                [["name"], ["type"], ["JSONPath"]],
                ("name", MarkerValueKind.String), ("type", MarkerValueKind.String), ("JSONPath", MarkerValueKind.String),
                ("description", MarkerValueKind.String), ("format", MarkerValueKind.String), ("priority", MarkerValueKind.Int)),
            Named("kubebuilder:resource", Typ, "CRD", "Configures CRD naming, scope, shortNames, and categories.", [],
                ("path", MarkerValueKind.String), ("plural", MarkerValueKind.String), ("singular", MarkerValueKind.String),
                ("shortName", MarkerValueKind.List), ("shortNames", MarkerValueKind.List), ("categories", MarkerValueKind.List),
                ("scope", MarkerValueKind.String), ("group", MarkerValueKind.String), ("version", MarkerValueKind.String),
                ("kind", MarkerValueKind.String)) with
            {
                Generators = ["crd", "applyconfiguration"]
            },
            Named("kubebuilder:metadata", Typ, "CRD", "Adds custom annotations or labels to the CRD metadata.", [],
                ("annotations", MarkerValueKind.List), ("labels", MarkerValueKind.List)),
            Named("kubebuilder:selectablefield", Typ, "CRD", "Adds a field path usable with Kubernetes field selectors.",
                [["JSONPath"]], ("JSONPath", MarkerValueKind.String)),

            // Schema optionality & immutability markers
            new("kubebuilder:validation:Optional", MarkerValueKind.Flag, Pkg | Fld, "CRD validation", "Specifies that a field (or package default) is optional."),
            new("kubebuilder:validation:Required", MarkerValueKind.Flag, Pkg | Fld, "CRD validation", "Specifies that a field (or package default) is required."),
            new("k8s:required", MarkerValueKind.Flag, Fld, "CRD validation", "Marks a field required and enforces non-empty minLength/minItems/minProperties."),
            new("k8s:immutable", MarkerValueKind.Flag, Fld, "CRD validation", "Marks a field immutable via CEL x-kubernetes-validations."),
            new("nullable", MarkerValueKind.Flag, Fld, "CRD validation", "Marks a field as accepting null in OpenAPI."),

            // Schema validation markers
            new("kubebuilder:validation:Minimum", MarkerValueKind.Number, TypFld, "CRD validation", "Minimum numeric value."),
            new("kubebuilder:validation:Maximum", MarkerValueKind.Number, TypFld, "CRD validation", "Maximum numeric value."),
            new("kubebuilder:validation:ExclusiveMinimum", MarkerValueKind.Bool, TypFld, "CRD validation", "Makes Minimum exclusive."),
            new("kubebuilder:validation:ExclusiveMaximum", MarkerValueKind.Bool, TypFld, "CRD validation", "Makes Maximum exclusive."),
            new("kubebuilder:validation:MultipleOf", MarkerValueKind.Number, TypFld, "CRD validation", "Requires numeric value to be a multiple of this positive number."),
            new("kubebuilder:validation:MinLength", MarkerValueKind.Int, TypFld, "CRD validation", "Minimum string length."),
            new("kubebuilder:validation:MaxLength", MarkerValueKind.Int, TypFld, "CRD validation", "Maximum string length."),
            new("kubebuilder:validation:Pattern", MarkerValueKind.String, TypFld, "CRD validation", "Regular expression pattern for string values."),
            new("kubebuilder:validation:MinItems", MarkerValueKind.Int, TypFld, "CRD validation", "Minimum array length."),
            new("kubebuilder:validation:MaxItems", MarkerValueKind.Int, TypFld, "CRD validation", "Maximum array length."),
            new("kubebuilder:validation:UniqueItems", MarkerValueKind.Bool, TypFld, "CRD validation", "Requires array elements to be unique."),
            new("kubebuilder:validation:MinProperties", MarkerValueKind.Int, TypFld, "CRD validation", "Minimum number of properties on an object/map."),
            new("kubebuilder:validation:MaxProperties", MarkerValueKind.Int, TypFld, "CRD validation", "Maximum number of properties on an object/map."),
            new("kubebuilder:validation:Enum", MarkerValueKind.AnyList, TypFld, "CRD validation", "Restricts field values to the specified set."),
            new("kubebuilder:validation:Format", MarkerValueKind.String, TypFld, "CRD validation", "OpenAPI format string (e.g. date-time, byte, uri, uuid)."),
            new("kubebuilder:validation:Type", MarkerValueKind.String, TypFld, "CRD validation", "Overrides the inferred OpenAPI schema type.")
            {
                AllowedValues = ["string", "integer", "number", "boolean", "object", "array"]
            },
            new("kubebuilder:validation:Schemaless", MarkerValueKind.Flag, Fld, "CRD validation", "Disables schema introspection and preserves unknown fields."),
            new("kubebuilder:validation:IntOrString", MarkerValueKind.Flag, TypFld, "CRD validation", "Marks value as x-kubernetes-int-or-string."),
            new("kubebuilder:validation:EmbeddedResource", MarkerValueKind.Flag, TypFld, "CRD validation", "Marks value as x-kubernetes-embedded-resource."),
            new("kubebuilder:pruning:PreserveUnknownFields", MarkerValueKind.Flag, TypFld, "CRD processing", "Stops apiserver from pruning unknown fields."),
            new("kubebuilder:validation:AtMostOneOf", MarkerValueKind.List, Typ, "CRD validation", "At most one of the listed fields on this type may be set."),
            new("kubebuilder:validation:ExactlyOneOf", MarkerValueKind.List, Typ, "CRD validation", "Exactly one of the listed fields on this type must be set."),
            new("kubebuilder:validation:AtLeastOneOf", MarkerValueKind.List, Typ, "CRD validation", "At least one of the listed fields on this type must be set."),
            new("kubebuilder:default", MarkerValueKind.Literal, Fld, "CRD validation", "OpenAPI v3 default value (takes priority over +default)."),
            new("default", MarkerValueKind.Json, Fld, "CRD validation", "Kubernetes JSON-formatted default value fallback."),
            new("kubebuilder:example", MarkerValueKind.Literal, Fld, "CRD validation", "OpenAPI v3 example value."),
            new("kubebuilder:title", MarkerValueKind.Literal, TypFld, "CRD validation", "OpenAPI v3 schema title."),
            Named("kubebuilder:externalDocs", TypFld, "CRD", "OpenAPI v3 external documentation link.",
                [["url"]], ("url", MarkerValueKind.String), ("description", MarkerValueKind.String)),
            Named("kubebuilder:validation:XValidation", TypFld, "CRD validation", "CEL x-kubernetes-validations rule.",
                [["rule"]],
                ("rule", MarkerValueKind.String), ("message", MarkerValueKind.String), ("messageExpression", MarkerValueKind.String),
                ("reason", MarkerValueKind.String), ("fieldPath", MarkerValueKind.String), ("optionalOldSelf", MarkerValueKind.Bool)),
            new("listType", MarkerValueKind.String, TypFld, "CRD processing", "Server-Side Apply list topology (map, set, atomic).")
            {
                AllowedValues = ["map", "set", "atomic"]
            },
            new("listMapKey", MarkerValueKind.String, TypFld, "CRD processing", "Associative key property name for listType=map."),
            new("mapType", MarkerValueKind.String, TypFld, "CRD processing", "Server-Side Apply map atomicity (granular, atomic).")
            {
                AllowedValues = ["granular", "atomic"]
            },
            new("structType", MarkerValueKind.String, TypFld, "CRD processing", "Server-Side Apply struct atomicity (granular, atomic).")
            {
                AllowedValues = ["granular", "atomic"]
            },

            // RBAC and webhook markers
            Named("kubebuilder:rbac", Pkg | Typ | Mtd, "RBAC", "Declares RBAC PolicyRule permissions for a Role or ClusterRole.",
                [["verbs"]],
                ("groups", MarkerValueKind.List), ("resources", MarkerValueKind.List), ("verbs", MarkerValueKind.List),
                ("resourceNames", MarkerValueKind.List), ("urls", MarkerValueKind.List),
                ("namespace", MarkerValueKind.String), ("roleName", MarkerValueKind.String)) with
            {
                Generators = ["rbac"]
            },
            Named("kubebuilder:webhook", Pkg | Typ | Mtd, "Webhook", "Declares a mutating or validating admission webhook.",
                [["name"], ["mutating"], ["failurePolicy"], ["groups"], ["resources"], ["verbs"], ["versions"], ["admissionReviewVersions"]],
                ("name", MarkerValueKind.String), ("path", MarkerValueKind.String), ("url", MarkerValueKind.String),
                ("mutating", MarkerValueKind.Bool), ("failurePolicy", MarkerValueKind.String), ("matchPolicy", MarkerValueKind.String),
                ("sideEffects", MarkerValueKind.String), ("timeoutSeconds", MarkerValueKind.Int),
                ("groups", MarkerValueKind.List), ("resources", MarkerValueKind.List), ("verbs", MarkerValueKind.List),
                ("versions", MarkerValueKind.List), ("serviceName", MarkerValueKind.String),
                ("serviceNamespace", MarkerValueKind.String), ("servicePort", MarkerValueKind.Int),
                ("webhookVersions", MarkerValueKind.List), ("admissionReviewVersions", MarkerValueKind.List),
                ("reinvocationPolicy", MarkerValueKind.String), ("patch", MarkerValueKind.String)) with
            {
                Generators = ["webhook"]
            },
            Named("kubebuilder:webhookconfiguration", Pkg | Typ, "Webhook", "Configures the generated Mutating/ValidatingWebhookConfiguration name.",
                [["mutating"]],
                ("mutating", MarkerValueKind.Bool), ("name", MarkerValueKind.String)) with
            {
                Generators = ["webhook"]
            }
        };

        // validation.go registers the same schema constraints for the array
        // element, with identical argument types and both declaration targets.
        var definitions = all.ToDictionary(d => d.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var suffix in new[]
        {
            "Maximum", "Minimum", "ExclusiveMaximum", "ExclusiveMinimum", "MultipleOf",
            "MinProperties", "MaxProperties", "MaxLength", "MinLength", "Pattern",
            "MaxItems", "MinItems", "UniqueItems", "Enum", "Format", "Type",
            "XPreserveUnknownFields", "XEmbeddedResource", "XIntOrString", "XValidation"
        })
        {
            var name = ValidationPrefix + suffix;
            var source = definitions[Aliases.GetValueOrDefault(name, name)];
            definitions.Add(ItemsPrefix + suffix, source with
            {
                Name = ItemsPrefix + suffix, Summary = "For array items. " + source.Summary
            });
        }
        return definitions;
    }

    private static MarkerDefinition Named(
        string name,
        MarkerTarget targets,
        string category,
        string summary,
        string[][] required,
        params (string Name, MarkerValueKind Kind)[] arguments) =>
        new(name, MarkerValueKind.Flag, targets, category, summary)
        {
            Arguments = arguments.ToDictionary(a => a.Name, a => a.Kind, StringComparer.OrdinalIgnoreCase),
            Required = required
        };
}
