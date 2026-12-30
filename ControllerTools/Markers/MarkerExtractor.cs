using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using k8s.Models;
using KubeMachinery.Annotations;
using KubeMachinery.Schema;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ControllerTools.Markers;

/// <summary>
/// Extracts and merges Kubebuilder metadata from both C# attributes
/// (<c>KubeMachinery.Annotations.*</c>, <c>System.ComponentModel.DataAnnotations.*</c>,
/// <c>System.Text.Json.Serialization.*</c>) and <c>// +kubebuilder:...</c> / <c>/// +kubebuilder:...</c>
/// syntax trivia marker comments.
/// </summary>
public static class MarkerExtractor
{
    private static readonly string KubebuilderObjectAttr = typeof(KubebuilderObjectAttribute).FullName!;
    private static readonly string KubebuilderResourceAttr = typeof(KubebuilderResourceAttribute).FullName!;
    private static readonly string KubebuilderStorageVersionAttr = typeof(KubebuilderStorageVersionAttribute).FullName!;
    private static readonly string KubebuilderUnservedVersionAttr = typeof(KubebuilderUnservedVersionAttribute).FullName!;
    private static readonly string KubebuilderDeprecatedVersionAttr = typeof(KubebuilderDeprecatedVersionAttribute).FullName!;
    private static readonly string KubebuilderSkipVersionAttr = typeof(KubebuilderSkipVersionAttribute).FullName!;
    private static readonly string KubebuilderSubresourceStatusAttr = typeof(KubebuilderSubresourceStatusAttribute).FullName!;
    private static readonly string KubebuilderSubresourceScaleAttr = typeof(KubebuilderSubresourceScaleAttribute).FullName!;
    private static readonly string KubebuilderPrintColumnAttr = typeof(KubebuilderPrintColumnAttribute).FullName!;
    private static readonly string KubebuilderValidationAttr = typeof(KubebuilderValidationAttribute).FullName!;
    private static readonly string KubebuilderDefaultAttr = typeof(KubebuilderDefaultAttribute).FullName!;
    private static readonly string KubebuilderXValidationAttr = typeof(KubebuilderXValidationAttribute).FullName!;
    private static readonly string KubebuilderRbacAttr = typeof(KubebuilderRbacAttribute).FullName!;
    private static readonly string KubebuilderWebhookAttr = typeof(KubebuilderWebhookAttribute).FullName!;
    private static readonly string KubebuilderWebhookConfigurationAttr = typeof(KubebuilderWebhookConfigurationAttribute).FullName!;
    private static readonly string KubebuilderImmutableAttr = typeof(KubebuilderImmutableAttribute).FullName!;
    private static readonly string KubebuilderExampleAttr = typeof(KubebuilderExampleAttribute).FullName!;
    private static readonly string KubebuilderTitleAttr = typeof(KubebuilderTitleAttribute).FullName!;
    private static readonly string KubebuilderExternalDocsAttr = typeof(KubebuilderExternalDocsAttribute).FullName!;
    private static readonly string KubebuilderSelectableFieldAttr = typeof(KubebuilderSelectableFieldAttribute).FullName!;
    private static readonly string KubebuilderMetadataAttr = typeof(KubebuilderMetadataAttribute).FullName!;
    private static readonly string KubebuilderApplyConfigurationAttr = typeof(KubebuilderApplyConfigurationAttribute).FullName!;

    private static readonly string JsonPropertyNameAttr = typeof(JsonPropertyNameAttribute).FullName!;
    private static readonly string JsonExtensionDataAttr = typeof(JsonExtensionDataAttribute).FullName!;
    private static readonly string JsonRequiredAttr = typeof(JsonRequiredAttribute).FullName!;
    private static readonly string JsonConverterAttr = typeof(JsonConverterAttribute).FullName!;
    private static readonly string JsonPolymorphicAttr = typeof(JsonPolymorphicAttribute).FullName!;
    private static readonly string JsonDerivedTypeAttr = typeof(JsonDerivedTypeAttribute).FullName!;
    private static readonly string JsonConstructorAttr = typeof(JsonConstructorAttribute).FullName!;
    private static readonly string JsonStringEnumMemberNameAttr = typeof(JsonStringEnumMemberNameAttribute).FullName!;
    private static readonly string EnumMemberAttr = typeof(EnumMemberAttribute).FullName!;
    private static readonly string FlagsAttr = typeof(FlagsAttribute).FullName!;
    private static readonly string KubernetesEntityAttr = typeof(KubernetesEntityAttribute).FullName!;

    private static readonly string RequiredAttr = typeof(RequiredAttribute).FullName!;
    private static readonly string RangeAttr = typeof(RangeAttribute).FullName!;
    private static readonly string MinLengthAttr = typeof(MinLengthAttribute).FullName!;
    private static readonly string MaxLengthAttr = typeof(MaxLengthAttribute).FullName!;
    private static readonly string LengthAttr = typeof(LengthAttribute).FullName!;
    private static readonly string StringLengthAttr = typeof(StringLengthAttribute).FullName!;
    private static readonly string RegularExpressionAttr = typeof(RegularExpressionAttribute).FullName!;

    /// <summary>
    /// Attributes outside <c>KubeMachinery.Annotations</c> that change generated output, by full CLR metadata name.
    /// </summary>
    internal static readonly IReadOnlySet<string> ConsumedAttributeFullNames = new HashSet<string>(StringComparer.Ordinal)
    {
        JsonPropertyNameAttr, JsonExtensionDataAttr, JsonRequiredAttr, JsonConverterAttr,
        JsonPolymorphicAttr, JsonDerivedTypeAttr, JsonConstructorAttr, JsonStringEnumMemberNameAttr,
        EnumMemberAttr, FlagsAttr,
        typeof(JsonIgnoreAttribute).FullName!, typeof(JsonIncludeAttribute).FullName!, KubernetesEntityAttr,
        RequiredAttr, RangeAttr, MinLengthAttr, MaxLengthAttr, LengthAttr, StringLengthAttr, RegularExpressionAttr
    };

    /// <summary>
    /// Attributes outside <c>KubeMachinery.Annotations</c> that change generated output, by simple name without the suffix.
    /// </summary>
    internal static readonly IReadOnlySet<string> ConsumedAttributeNames = ConsumedAttributeFullNames
        .Select(n => n[(n.LastIndexOf('.') + 1)..^"Attribute".Length])
        .ToHashSet(StringComparer.Ordinal);

    public static TypeMarkerMetadata ExtractTypeMetadata(INamedTypeSymbol typeSymbol)
    {
        ArgumentNullException.ThrowIfNull(typeSymbol);

        var meta = new TypeMarkerMetadata
        {
            Description = MarkerCommentParser.ExtractDescription(typeSymbol)
        };

        // 1. Parse comment markers on all declaring syntax nodes first
        var commentMarkers = GetSymbolCommentMarkers(typeSymbol);
        foreach (var marker in commentMarkers)
        {
            ApplyMarkerToType(meta, marker);
        }

        // 2. Apply C# attributes (attributes merge with / enrich comment markers)
        foreach (var attr in typeSymbol.GetAttributes())
        {
            ApplyAttributeToType(meta, attr);
        }

        return meta;
    }

    /// <summary>
    /// Extracts metadata from a property or field.
    /// </summary>
    public static PropertyMarkerMetadata ExtractPropertyMetadata(ISymbol member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (type, isRequired) = member switch
        {
            IPropertySymbol property => (property.Type, property.IsRequired),
            IFieldSymbol field => (field.Type, field.IsRequired),
            _ => throw new ArgumentException($"'{member}' is not a property or field.", nameof(member))
        };

        var ignoreCondition = SerializableMembers.GetJsonIgnoreCondition(member);
        var meta = new PropertyMarkerMetadata
        {
            Description = MarkerCommentParser.ExtractDescription(member),
            IsRequiredModifier = isRequired,
            JsonIgnoreCondition = ignoreCondition,
            JsonIgnored = ignoreCondition == JsonIgnoreCondition.Always,
            HasJsonRequired = SerializableMembers.HasJsonRequired(member),
            HasJsonConverter = TypeShapes.HasJsonConverter(member),
            IsNullableAnnotation = SerializableMembers.IsNullableMember(member)
        };

        // 1. Comment markers
        foreach (var marker in GetSymbolCommentMarkers(member))
        {
            ApplyMarkerToValidation(meta.Validation, marker);
        }

        // 2. C# attributes
        foreach (var attr in member.GetAttributes())
        {
            var attrName = GetAttributeFullName(attr);
            if (attrName.Equals(JsonPropertyNameAttr, StringComparison.Ordinal))
            {
                if (attr.ConstructorArguments is [{ Value: string jsonName }, ..])
                {
                    meta.JsonName = jsonName;
                }
            }
            else if (attrName.Equals(JsonExtensionDataAttr, StringComparison.Ordinal))
            {
                meta.IsExtensionData = true;
            }
            else if (attrName.Equals(JsonRequiredAttr, StringComparison.Ordinal))
            {
                meta.HasJsonRequired = true;
            }
            else
            {
                ApplyAttributeToValidation(meta.Validation, attr, type, member);
            }
        }

        return meta;
    }

    public static List<RbacRuleInfo> ExtractRbacRules(ISymbol symbol)
    {
        var rules = new List<RbacRuleInfo>();

        foreach (var marker in GetSymbolCommentMarkers(symbol))
        {
            if (marker.Name.Equals("kubebuilder:rbac", StringComparison.OrdinalIgnoreCase))
            {
                var rule = ParseRbacFromMarker(marker);
                if (rule is not null)
                {
                    rules.Add(rule);
                }
            }
        }

        foreach (var attr in symbol.GetAttributes())
        {
            if (IsRbacAttribute(attr))
            {
                rules.Add(ParseRbacFromAttribute(attr));
            }
        }

        return rules;
    }

    public static List<WebhookMarkerInfo> ExtractWebhooks(ISymbol symbol)
    {
        var webhooks = new List<WebhookMarkerInfo>();

        foreach (var marker in GetSymbolCommentMarkers(symbol))
        {
            if (marker.Name.Equals("kubebuilder:webhook", StringComparison.OrdinalIgnoreCase))
            {
                var wh = ParseWebhookFromMarker(marker);
                if (wh is not null)
                {
                    webhooks.Add(wh);
                }
            }
        }

        foreach (var attr in symbol.GetAttributes())
        {
            if (IsWebhookAttribute(attr))
            {
                webhooks.Add(ParseWebhookFromAttribute(attr));
            }
        }

        return webhooks;
    }

    public static bool IsRbacAttribute(AttributeData attr) =>
        GetAttributeFullName(attr).Equals(KubebuilderRbacAttr, StringComparison.Ordinal);

    public static bool IsWebhookAttribute(AttributeData attr) =>
        GetAttributeFullName(attr).Equals(KubebuilderWebhookAttr, StringComparison.Ordinal);

    public static bool IsWebhookConfigurationAttribute(AttributeData attr) =>
        GetAttributeFullName(attr).Equals(KubebuilderWebhookConfigurationAttr, StringComparison.Ordinal);

    /// <summary>
    /// Returns the JSON name of an enum member. System.Text.Json's <c>JsonStringEnumConverter</c> only honors
    /// <c>[JsonStringEnumMemberName]</c>, so other naming attributes would make the CRD disagree with the wire format.
    /// </summary>
    public static string GetEnumMemberName(IFieldSymbol field)
    {
        string? name = null;
        foreach (var attr in field.GetAttributes())
        {
            var fullName = GetAttributeFullName(attr);
            if (fullName.Equals(EnumMemberAttr, StringComparison.Ordinal) ||
                fullName.Equals(JsonPropertyNameAttr, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"{SourceLocations.Of(attr)}: enum member '{field.ToDisplayString()}' uses [{attr.AttributeClass!.Name[..^"Attribute".Length]}], " +
                    "which System.Text.Json ignores on enum members. Use [JsonStringEnumMemberName] instead.");
            }

            if (fullName.Equals(JsonStringEnumMemberNameAttr, StringComparison.Ordinal) &&
                attr.ConstructorArguments is [{ Value: string value }, ..])
            {
                name = value;
            }
        }

        return name ?? field.Name;
    }

    public static List<ParsedMarker> GetSymbolCommentMarkers(ISymbol symbol)
    {
        var result = new List<ParsedMarker>();
        foreach (var syntaxRef in symbol.DeclaringSyntaxReferences)
        {
            var node = syntaxRef.GetSyntax();
            var excludeDetachedFileGenerate = node is BaseTypeDeclarationSyntax;
            result.AddRange(MarkerCommentParser.CollectLeadingCommentMarkers(node, excludeDetachedFileGenerate));
        }

        return result;
    }

    public static RbacRuleInfo? ParseRbacFromMarker(ParsedMarker marker)
    {
        if (!marker.Name.Equals("kubebuilder:rbac", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var rule = new RbacRuleInfo
        {
            Location = marker.Location,
            Namespace = marker.GetString("namespace"),
            RoleName = marker.GetString("roleName")
        };

        if (marker.GetStringList("groups") is { } groups)
        {
            rule.Groups.AddRange(groups);
        }

        if (marker.GetStringList("resources") is { } resources)
        {
            rule.Resources.AddRange(resources);
        }

        if (marker.GetStringList("verbs") is { } verbs)
        {
            rule.Verbs.AddRange(verbs);
        }

        if (marker.GetStringList("resourceNames") is { } resourceNames)
        {
            rule.ResourceNames.AddRange(resourceNames);
        }

        if (marker.GetStringList("urls") is { } urls)
        {
            rule.Urls.AddRange(urls);
        }

        return rule;
    }

    public static WebhookMarkerInfo? ParseWebhookFromMarker(ParsedMarker marker)
    {
        if (!marker.Name.Equals("kubebuilder:webhook", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var info = new WebhookMarkerInfo
        {
            Location = marker.Location,
            Path = marker.GetString("path"),
            Url = marker.GetString("url"),
            Mutating = marker.GetBool("mutating") ?? false,
            FailurePolicy = marker.GetString("failurePolicy") ?? string.Empty,
            SideEffects = marker.GetString("sideEffects") ?? string.Empty,
            Name = marker.GetString("name") ?? string.Empty,
            MatchPolicy = marker.GetString("matchPolicy"),
            ReinvocationPolicy = marker.GetString("reinvocationPolicy"),
            TimeoutSeconds = marker.GetInt("timeoutSeconds"),
            ServiceName = marker.GetString("serviceName"),
            ServiceNamespace = marker.GetString("serviceNamespace"),
            ServicePort = marker.GetInt("servicePort"),
            Patch = marker.GetString("patch")
        };

        if (marker.GetStringList("groups") is { } groups) info.Groups.AddRange(groups);
        if (marker.GetStringList("resources") is { } resources) info.Resources.AddRange(resources);
        if (marker.GetStringList("verbs") is { } verbs) info.Verbs.AddRange(verbs);
        if (marker.GetStringList("versions") is { } versions) info.Versions.AddRange(versions);
        if (marker.GetStringList("admissionReviewVersions") is { } arv) info.AdmissionReviewVersions.AddRange(arv);
        if (marker.GetStringList("webhookVersions") is { } wv) info.WebhookVersions.AddRange(wv);

        return info;
    }

    public static WebhookConfigurationMarkerInfo? ParseWebhookConfigurationFromMarker(ParsedMarker marker)
    {
        if (!marker.Name.Equals("kubebuilder:webhookconfiguration", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new WebhookConfigurationMarkerInfo
        {
            Location = marker.Location,
            Mutating = marker.GetBool("mutating") ?? false,
            Name = marker.GetString("name")
        };
    }

    public static WebhookConfigurationMarkerInfo ParseWebhookConfigurationFromAttribute(AttributeData attr) => new()
    {
        Location = SourceLocations.Of(attr),
        Mutating = GetNamedBool(attr, nameof(KubebuilderWebhookConfigurationAttribute.Mutating)) ?? false,
        Name = GetNamedString(attr, nameof(KubebuilderWebhookConfigurationAttribute.Name))
    };

    private static void ApplyMarkerToType(TypeMarkerMetadata meta, ParsedMarker marker)
    {
        var name = marker.Name;

        if (name.Equals("kubebuilder:object:root", StringComparison.OrdinalIgnoreCase))
        {
            meta.Object ??= new ObjectMarkerInfo();
            meta.Object.Root = marker.GetPositionalBool();
            return;
        }

        if (name.Equals("kubebuilder:object:generate", StringComparison.OrdinalIgnoreCase))
        {
            meta.Object ??= new ObjectMarkerInfo();
            meta.Object.GenerateDeepCopy = marker.GetPositionalBool();
            return;
        }

        if (name.Equals("kubebuilder:ac:generate", StringComparison.OrdinalIgnoreCase))
        {
            meta.ApplyConfigGenerate = marker.GetPositionalBool();
            return;
        }

        if (name.Equals("genclient", StringComparison.OrdinalIgnoreCase))
        {
            meta.GenClient ??= new GenClientMarkerInfo();
            meta.GenClient.GenerateClient = true;
            return;
        }

        if (name.Equals("genclient:nonNamespaced", StringComparison.OrdinalIgnoreCase))
        {
            meta.GenClient ??= new GenClientMarkerInfo();
            meta.GenClient.NonNamespaced = true;
            return;
        }

        if (name.Equals("genclient:noStatus", StringComparison.OrdinalIgnoreCase))
        {
            meta.GenClient ??= new GenClientMarkerInfo();
            meta.GenClient.NoStatus = true;
            return;
        }

        if (name.Equals("genclient:noVerbs", StringComparison.OrdinalIgnoreCase))
        {
            meta.GenClient ??= new GenClientMarkerInfo();
            meta.GenClient.NoVerbs = true;
            return;
        }

        if (name.Equals("genclient:readonly", StringComparison.OrdinalIgnoreCase))
        {
            meta.GenClient ??= new GenClientMarkerInfo();
            meta.GenClient.ReadOnly = true;
            return;
        }

        if (name.Equals("genclient:onlyVerbs", StringComparison.OrdinalIgnoreCase))
        {
            meta.GenClient ??= new GenClientMarkerInfo();
            if (marker.PositionalValue is { } rawVerbs)
            {
                meta.GenClient.OnlyVerbs.AddRange(rawVerbs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }
            return;
        }

        if (name.Equals("genclient:skipVerbs", StringComparison.OrdinalIgnoreCase))
        {
            meta.GenClient ??= new GenClientMarkerInfo();
            if (marker.PositionalValue is { } rawVerbs)
            {
                meta.GenClient.SkipVerbs.AddRange(rawVerbs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }
            return;
        }

        if (name.Equals("genclient:method", StringComparison.OrdinalIgnoreCase))
        {
            meta.GenClient ??= new GenClientMarkerInfo();
            return;
        }

        if (name.Equals("k8s:deepcopy-gen", StringComparison.OrdinalIgnoreCase))
        {
            meta.Object ??= new ObjectMarkerInfo();
            meta.Object.LegacyGenerateDeepCopy = string.Equals(marker.PositionalValue?.Trim(), "true", StringComparison.Ordinal);
            return;
        }

        if (name.Equals("k8s:deepcopy-gen:interfaces", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(marker.GetPositionalString(), "k8s.io/apimachinery/pkg/runtime.Object", StringComparison.Ordinal))
            {
                meta.Object ??= new ObjectMarkerInfo();
                meta.Object.LegacyIsObject = true;
            }
            return;
        }

        if (name.Equals("kubebuilder:resource", StringComparison.OrdinalIgnoreCase))
        {
            meta.Resource ??= new ResourceMarkerInfo();
            if (marker.GetString("group") is { } g) meta.Resource.Group = g;
            if (marker.GetString("version") is { } v) meta.Resource.Version = v;
            if (marker.GetString("kind") is { } k) meta.Resource.Kind = k;
            if (marker.GetString("path") is { } p) meta.Resource.Path = p;
            if (marker.GetString("plural") is { } pl) meta.Resource.Plural = pl;
            if (marker.GetString("singular") is { } s) meta.Resource.Singular = s;
            if (marker.GetString("scope") is { } scopeStr)
            {
                meta.Resource.Scope = scopeStr.ToLowerInvariant() switch
                {
                    "cluster" => ResourceScope.Cluster,
                    "namespaced" => ResourceScope.Namespaced,
                    _ => throw marker.Error($"scope must be 'Cluster' or 'Namespaced', got '{scopeStr}'.")
                };
            }
            if (marker.GetStringList("shortName") is { } shortNames)
            {
                meta.Resource.ShortNames.AddRange(shortNames.Where(x => !string.IsNullOrWhiteSpace(x)));
            }
            if (marker.GetStringList("shortNames") is { } shortNames2)
            {
                meta.Resource.ShortNames.AddRange(shortNames2.Where(x => !string.IsNullOrWhiteSpace(x)));
            }
            if (marker.GetStringList("categories") is { } cats)
            {
                meta.Resource.Categories.AddRange(cats.Where(x => !string.IsNullOrWhiteSpace(x)));
            }
            return;
        }

        if (name.Equals("kubebuilder:storageversion", StringComparison.OrdinalIgnoreCase))
        {
            meta.IsStorageVersion = true;
            return;
        }

        if (name.Equals("kubebuilder:skipversion", StringComparison.OrdinalIgnoreCase))
        {
            meta.IsSkipVersion = true;
            return;
        }

        if (name.Equals("kubebuilder:unservedversion", StringComparison.OrdinalIgnoreCase))
        {
            meta.IsUnservedVersion = true;
            return;
        }

        if (name.Equals("kubebuilder:deprecatedversion", StringComparison.OrdinalIgnoreCase))
        {
            meta.IsDeprecated = true;
            if (marker.GetString("warning") is { } warning)
            {
                meta.DeprecationWarning = warning;
            }
            return;
        }

        if (name.Equals("kubebuilder:subresource:status", StringComparison.OrdinalIgnoreCase))
        {
            meta.HasStatusSubresource = true;
            return;
        }

        if (name.Equals("kubebuilder:subresource:scale", StringComparison.OrdinalIgnoreCase))
        {
            meta.ScaleSubresource = new ScaleSubresourceInfo
            {
                SpecReplicasPath = marker.GetString("specpath") ?? marker.GetString("specReplicasPath") ?? string.Empty,
                StatusReplicasPath = marker.GetString("statuspath") ?? marker.GetString("statusReplicasPath") ?? string.Empty,
                LabelSelectorPath = marker.GetString("selectorpath") ?? marker.GetString("labelSelectorPath")
            };
            return;
        }

        if (name.Equals("kubebuilder:printcolumn", StringComparison.OrdinalIgnoreCase))
        {
            AddDistinct(meta.PrintColumns, new PrintColumnInfo
            {
                Name = marker.GetString("name") ?? string.Empty,
                Type = marker.GetString("type") ?? string.Empty,
                JsonPath = marker.GetString("JSONPath") ?? string.Empty,
                Description = marker.GetString("description"),
                Format = marker.GetString("format"),
                Priority = marker.GetInt("priority") ?? 0
            });
            return;
        }

        if (name.Equals("kubebuilder:rbac", StringComparison.OrdinalIgnoreCase))
        {
            if (ParseRbacFromMarker(marker) is { } rbac)
            {
                meta.RbacRules.Add(rbac);
            }
            return;
        }

        if (name.Equals("kubebuilder:webhook", StringComparison.OrdinalIgnoreCase))
        {
            if (ParseWebhookFromMarker(marker) is { } wh)
            {
                meta.Webhooks.Add(wh);
            }
            return;
        }

        if (name.Equals("kubebuilder:selectablefield", StringComparison.OrdinalIgnoreCase))
        {
            AddDistinct(meta.SelectableFields, marker.GetString("JSONPath") ?? string.Empty);
            return;
        }

        if (name.Equals("kubebuilder:metadata", StringComparison.OrdinalIgnoreCase))
        {
            AddKeyValuePairs(meta.Annotations, marker, "annotations");
            AddKeyValuePairs(meta.Labels, marker, "labels");
            return;
        }

        ApplyMarkerToValidation(meta.Validation, marker);
    }

    private static void AddKeyValuePairs(Dictionary<string, string> target, ParsedMarker marker, string argument)
    {
        foreach (var pair in marker.GetStringList(argument) ?? [])
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0)
            {
                throw marker.Error($"'{pair}' in '{argument}' is not in key=value form.");
            }

            target[pair[..eq]] = pair[(eq + 1)..];
        }
    }

    private static void AddAttributeKeyValuePairs(Dictionary<string, string> target, AttributeData attr, string propertyName)
    {
        foreach (var pair in GetNamedStringArray(attr, propertyName) ?? [])
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0)
            {
                throw new InvalidOperationException(
                    $"{SourceLocations.Of(attr)}: '{pair}' in '[KubebuilderMetadata({propertyName} = ...)]' is not in key=value form.");
            }

            target[pair[..eq]] = pair[(eq + 1)..];
        }
    }

    private static void AddDistinct<T>(List<T> list, T item)
    {
        if (!list.Contains(item))
        {
            list.Add(item);
        }
    }

    private static void ApplyAttributeToType(TypeMarkerMetadata meta, AttributeData attr)
    {
        var fullName = GetAttributeFullName(attr);
        if (fullName.Equals(KubebuilderObjectAttr, StringComparison.Ordinal))
        {
            meta.Object ??= new ObjectMarkerInfo();
            var rootArg = GetNamedArgument(attr, nameof(KubebuilderObjectAttribute.Root));
            if (rootArg?.Value is bool rb)
            {
                meta.Object.Root = rb;
            }
            else
            {
                meta.Object.Root ??= true;
            }

            var genArg = GetNamedArgument(attr, nameof(KubebuilderObjectAttribute.GenerateDeepCopy));
            if (genArg?.Value is bool gb)
            {
                meta.Object.GenerateDeepCopy = gb;
            }
            else if (meta.Object.LegacyGenerateDeepCopy is null)
            {
                meta.Object.GenerateDeepCopy ??= true;
            }
        }
        else if (fullName.Equals(KubebuilderResourceAttr, StringComparison.Ordinal))
        {
            meta.Resource ??= new ResourceMarkerInfo();
            if (GetNamedString(attr, nameof(KubebuilderResourceAttribute.Group)) is { } g) meta.Resource.Group = g;
            if (GetNamedString(attr, nameof(KubebuilderResourceAttribute.Version)) is { } v) meta.Resource.Version = v;
            if (GetNamedString(attr, nameof(KubebuilderResourceAttribute.Kind)) is { } k) meta.Resource.Kind = k;
            if (GetNamedString(attr, nameof(KubebuilderResourceAttribute.Plural)) is { } pl) meta.Resource.Plural = pl;
            if (GetNamedString(attr, nameof(KubebuilderResourceAttribute.Singular)) is { } s) meta.Resource.Singular = s;
            if (GetNamedString(attr, nameof(KubebuilderResourceAttribute.Path)) is { } p) meta.Resource.Path = p;
            if (GetNamedArgument(attr, nameof(KubebuilderResourceAttribute.Scope)) is { Value: int scopeVal })
            {
                meta.Resource.Scope = (ResourceScope)scopeVal;
            }
            if (GetNamedStringArray(attr, nameof(KubebuilderResourceAttribute.ShortNames)) is { } shortNames)
            {
                meta.Resource.ShortNames.AddRange(shortNames);
            }
            if (GetNamedStringArray(attr, nameof(KubebuilderResourceAttribute.Categories)) is { } cats)
            {
                meta.Resource.Categories.AddRange(cats);
            }
        }
        else if (fullName.Equals(KubebuilderApplyConfigurationAttr, StringComparison.Ordinal))
        {
            var genArg = GetNamedArgument(attr, nameof(KubebuilderApplyConfigurationAttribute.Generate));
            meta.ApplyConfigGenerate = genArg?.Value is bool gb ? gb : true;
            if (GetNamedString(attr, nameof(KubebuilderApplyConfigurationAttribute.OutputPackage)) is { } outPkg)
            {
                meta.ApplyConfigOutputPackage = outPkg;
            }
        }
        else if (fullName.Equals(KubebuilderStorageVersionAttr, StringComparison.Ordinal))
        {
            meta.IsStorageVersion = true;
        }
        else if (fullName.Equals(KubebuilderUnservedVersionAttr, StringComparison.Ordinal))
        {
            meta.IsUnservedVersion = true;
        }
        else if (fullName.Equals(KubebuilderDeprecatedVersionAttr, StringComparison.Ordinal))
        {
            meta.IsDeprecated = true;
            if (GetNamedString(attr, nameof(KubebuilderDeprecatedVersionAttribute.Warning)) is { } warning)
            {
                meta.DeprecationWarning = warning;
            }
        }
        else if (fullName.Equals(KubebuilderSkipVersionAttr, StringComparison.Ordinal))
        {
            meta.IsSkipVersion = true;
        }
        else if (fullName.Equals(KubebuilderSubresourceStatusAttr, StringComparison.Ordinal))
        {
            meta.HasStatusSubresource = true;
        }
        else if (fullName.Equals(KubebuilderSubresourceScaleAttr, StringComparison.Ordinal))
        {
            meta.ScaleSubresource = new ScaleSubresourceInfo
            {
                SpecReplicasPath = GetNamedString(attr, nameof(KubebuilderSubresourceScaleAttribute.SpecReplicasPath)) ?? string.Empty,
                StatusReplicasPath = GetNamedString(attr, nameof(KubebuilderSubresourceScaleAttribute.StatusReplicasPath)) ?? string.Empty,
                LabelSelectorPath = GetNamedString(attr, nameof(KubebuilderSubresourceScaleAttribute.LabelSelectorPath))
            };
        }
        else if (fullName.Equals(KubebuilderPrintColumnAttr, StringComparison.Ordinal))
        {
            AddDistinct(meta.PrintColumns, new PrintColumnInfo
            {
                Name = GetNamedString(attr, nameof(KubebuilderPrintColumnAttribute.Name)) ?? string.Empty,
                Type = GetNamedString(attr, nameof(KubebuilderPrintColumnAttribute.Type)) ?? string.Empty,
                JsonPath = GetNamedString(attr, nameof(KubebuilderPrintColumnAttribute.JsonPath)) ?? string.Empty,
                Description = GetNamedString(attr, nameof(KubebuilderPrintColumnAttribute.Description)),
                Format = GetNamedString(attr, nameof(KubebuilderPrintColumnAttribute.Format)),
                Priority = GetNamedInt(attr, nameof(KubebuilderPrintColumnAttribute.Priority)) ?? 0
            });
        }
        else if (fullName.Equals(KubebuilderRbacAttr, StringComparison.Ordinal))
        {
            meta.RbacRules.Add(ParseRbacFromAttribute(attr));
        }
        else if (fullName.Equals(KubebuilderWebhookAttr, StringComparison.Ordinal))
        {
            meta.Webhooks.Add(ParseWebhookFromAttribute(attr));
        }
        else if (fullName.Equals(KubebuilderSelectableFieldAttr, StringComparison.Ordinal))
        {
            AddDistinct(meta.SelectableFields, GetNamedString(attr, nameof(KubebuilderSelectableFieldAttribute.JsonPath)) ?? string.Empty);
        }
        else if (fullName.Equals(KubebuilderMetadataAttr, StringComparison.Ordinal))
        {
            AddAttributeKeyValuePairs(meta.Annotations, attr, nameof(KubebuilderMetadataAttribute.Annotations));
            AddAttributeKeyValuePairs(meta.Labels, attr, nameof(KubebuilderMetadataAttribute.Labels));
        }
        else if (fullName.Equals(KubernetesEntityAttr, StringComparison.Ordinal))
        {
            meta.Entity = new ResourceMarkerInfo
            {
                Group = GetNamedString(attr, nameof(KubernetesEntityAttribute.Group)),
                Version = GetNamedString(attr, nameof(KubernetesEntityAttribute.ApiVersion)),
                Kind = GetNamedString(attr, nameof(KubernetesEntityAttribute.Kind)),
                Path = GetNamedString(attr, nameof(KubernetesEntityAttribute.PluralName))
            };
        }
        else
        {
            ApplyAttributeToValidation(meta.Validation, attr, memberType: null);
        }
    }

    private static void ApplyMarkerToValidation(ValidationMarkerInfo val, ParsedMarker marker)
    {
        if (marker.Name.StartsWith(MarkerRegistry.ItemsPrefix, StringComparison.OrdinalIgnoreCase) &&
            MarkerRegistry.Find(marker.Name) is not null)
        {
            val.Items ??= new ValidationMarkerInfo();
            ApplyMarkerToValidation(val.Items, marker with
            {
                Name = "kubebuilder:validation:" + marker.Name[MarkerRegistry.ItemsPrefix.Length..]
            });
            return;
        }

        switch (MarkerRegistry.Find(marker.Name)?.Name)
        {
            case "kubebuilder:validation:Optional":
                val.Optional = true;
                val.MarkedOptional = true;
                break;
            case "kubebuilder:validation:Required":
                val.Required = true;
                val.MarkedRequired = true;
                break;
            case "k8s:required":
                val.Required = true;
                val.MarkedRequired = true;
                val.IsK8sRequired = true;
                break;
            case "k8s:immutable":
                val.IsImmutable = true;
                break;
            case "nullable":
                val.Nullable = true;
                break;
            case "kubebuilder:validation:Minimum":
                val.Minimum = marker.GetPositionalDouble();
                break;
            case "kubebuilder:validation:Maximum":
                val.Maximum = marker.GetPositionalDouble();
                break;
            case "kubebuilder:validation:ExclusiveMinimum":
                val.ExclusiveMinimum = marker.GetPositionalBool();
                break;
            case "kubebuilder:validation:ExclusiveMaximum":
                val.ExclusiveMaximum = marker.GetPositionalBool();
                break;
            case "kubebuilder:validation:MultipleOf":
                val.MultipleOf = marker.GetPositionalDouble();
                break;
            case "kubebuilder:validation:MinLength":
                val.MinLength = marker.GetPositionalInt();
                break;
            case "kubebuilder:validation:MaxLength":
                val.MaxLength = marker.GetPositionalInt();
                break;
            case "kubebuilder:validation:Pattern":
                val.Pattern = marker.GetPositionalString();
                break;
            case "kubebuilder:validation:MinItems":
                val.MinItems = marker.GetPositionalInt();
                break;
            case "kubebuilder:validation:MaxItems":
                val.MaxItems = marker.GetPositionalInt();
                break;
            case "kubebuilder:validation:UniqueItems":
                val.UniqueItems = marker.GetPositionalBool();
                break;
            case "kubebuilder:validation:MinProperties":
                val.MinProperties = marker.GetPositionalInt();
                break;
            case "kubebuilder:validation:MaxProperties":
                val.MaxProperties = marker.GetPositionalInt();
                break;
            case "kubebuilder:validation:Format":
                val.Format = marker.GetPositionalString();
                break;
            case "kubebuilder:validation:Type":
                val.Type = marker.GetPositionalString();
                break;
            case "kubebuilder:validation:Enum":
                val.EnumValues = ParseEnumValues(marker);
                break;
            case "kubebuilder:default":
                val.HasDefault = true;
                val.HasKubebuilderDefault = true;
                val.DefaultValue = marker.GetPositionalLiteral();
                break;
            case "default":
                var (ignoredRef, jsonDefault) = MarkerRegistry.ParseKubernetesDefaultJson(marker);
                if (!ignoredRef && !val.HasKubebuilderDefault)
                {
                    val.HasDefault = true;
                    val.DefaultValue = jsonDefault;
                }
                break;
            case "kubebuilder:example":
                val.HasExample = true;
                val.ExampleValue = marker.GetPositionalLiteral();
                break;
            case "kubebuilder:title":
                val.Title = marker.GetPositionalString();
                break;
            case "kubebuilder:externalDocs":
                val.ExternalDocs = ParseExternalDocs(marker);
                break;
            case "kubebuilder:pruning:PreserveUnknownFields":
                val.PreserveUnknownFields = true;
                break;
            case "kubebuilder:validation:EmbeddedResource":
                val.EmbeddedResource = true;
                break;
            case "kubebuilder:validation:IntOrString":
                val.IntOrString = true;
                break;
            case "kubebuilder:validation:Schemaless":
                val.Schemaless = true;
                break;
            case "kubebuilder:validation:AtMostOneOf":
                val.AtMostOneOf.Add(ParseFieldNames(marker));
                break;
            case "kubebuilder:validation:ExactlyOneOf":
                val.ExactlyOneOf.Add(ParseFieldNames(marker));
                break;
            case "kubebuilder:validation:AtLeastOneOf":
                val.AtLeastOneOf.Add(ParseFieldNames(marker));
                break;
            case "kubebuilder:validation:XValidation" when marker.GetString("rule") is { Length: > 0 } rule:
                AddDistinct(val.XValidations, new XValidationRuleInfo
                {
                    Rule = rule,
                    Message = marker.GetString("message"),
                    MessageExpression = marker.GetString("messageExpression"),
                    Reason = marker.GetString("reason"),
                    FieldPath = marker.GetString("fieldPath"),
                    OptionalOldSelf = NullIfFalse(marker.GetBool("optionalOldSelf"))
                });
                break;
            case "listType":
                val.ListType = marker.GetPositionalString();
                break;
            case "listMapKey" when marker.GetPositionalString() is { } key:
                val.ListMapKeys.Add(key);
                break;
            case "mapType":
                val.MapType = marker.GetPositionalString();
                break;
            case "structType":
                val.StructType = marker.GetPositionalString();
                break;
        }
    }

    // `false` is the default and is never emitted, so it must not make otherwise identical rules differ.
    private static bool? NullIfFalse(bool? value) => value == true ? true : null;

    private static List<object?>? ParseEnumValues(ParsedMarker marker)
    {
        if (marker.PositionalValue is not { } raw)
        {
            return null;
        }

        if (raw.StartsWith('{') || raw.StartsWith('['))
        {
            return marker.GetPositionalLiteral() as List<object?> ?? throw marker.Error("enum values must be a list.");
        }

        return MarkerText.SplitTopLevel(raw, ';')
            .Select(item => (marker with { PositionalValue = item.Trim() }).GetPositionalLiteral())
            .ToList();
    }

    private static List<string> ParseFieldNames(ParsedMarker marker)
    {
        var names = marker.GetPositionalList() ?? [];
        return names.Count > 0 && names.All(n => n.Length > 0)
            ? names
            : throw marker.Error("a non-empty list of field names is required.");
    }

    private static ExternalDocsInfo ParseExternalDocs(ParsedMarker marker)
    {
        var url = marker.GetString("url") ?? string.Empty;
        return Uri.IsWellFormedUriString(url, UriKind.Absolute)
            ? new ExternalDocsInfo(url, marker.GetString("description"))
            : throw marker.Error($"invalid url '{url}'.");
    }

    private static void ApplyAttributeToValidation(ValidationMarkerInfo val, AttributeData attr, ITypeSymbol? memberType, ISymbol? member = null)
    {
        var fullName = GetAttributeFullName(attr);
        if (fullName.Equals(KubebuilderValidationAttr, StringComparison.Ordinal))
        {
            if (GetNamedDouble(attr, nameof(KubebuilderValidationAttribute.Minimum)) is { } min) val.Minimum = min;
            if (GetNamedDouble(attr, nameof(KubebuilderValidationAttribute.Maximum)) is { } max) val.Maximum = max;
            if (GetNamedBool(attr, nameof(KubebuilderValidationAttribute.ExclusiveMinimum)) is { } exMin) val.ExclusiveMinimum = exMin;
            if (GetNamedBool(attr, nameof(KubebuilderValidationAttribute.ExclusiveMaximum)) is { } exMax) val.ExclusiveMaximum = exMax;
            if (GetNamedDouble(attr, nameof(KubebuilderValidationAttribute.MultipleOf)) is { } mult) val.MultipleOf = mult;
            if (GetNamedInt(attr, nameof(KubebuilderValidationAttribute.MinLength)) is { } minLen) val.MinLength = minLen;
            if (GetNamedInt(attr, nameof(KubebuilderValidationAttribute.MaxLength)) is { } maxLen) val.MaxLength = maxLen;
            if (GetNamedString(attr, nameof(KubebuilderValidationAttribute.Pattern)) is { } pat) val.Pattern = pat;
            if (GetNamedInt(attr, nameof(KubebuilderValidationAttribute.MinItems)) is { } minItems) val.MinItems = minItems;
            if (GetNamedInt(attr, nameof(KubebuilderValidationAttribute.MaxItems)) is { } maxItems) val.MaxItems = maxItems;
            if (GetNamedBool(attr, nameof(KubebuilderValidationAttribute.UniqueItems)) is { } uniq) val.UniqueItems = uniq;
            if (GetNamedInt(attr, nameof(KubebuilderValidationAttribute.MinProperties)) is { } minProps) val.MinProperties = minProps;
            if (GetNamedInt(attr, nameof(KubebuilderValidationAttribute.MaxProperties)) is { } maxProps) val.MaxProperties = maxProps;
            if (GetNamedString(attr, nameof(KubebuilderValidationAttribute.Format)) is { } fmt) val.Format = fmt;
            if (GetNamedString(attr, nameof(KubebuilderValidationAttribute.Type)) is { } type) val.Type = type;
            if (GetNamedBool(attr, nameof(KubebuilderValidationAttribute.Optional)) is { } opt)
            {
                val.Optional = opt;
                if (opt) val.MarkedOptional = true;
                else val.MarkedRequired = true;
            }
            if (GetNamedBool(attr, nameof(KubebuilderValidationAttribute.Required)) is { } req)
            {
                val.Required = req;
                if (req) val.MarkedRequired = true;
                else val.MarkedOptional = true;
            }
            if (GetNamedBool(attr, nameof(KubebuilderValidationAttribute.Nullable)) is { } nul) val.Nullable = nul;
            if (GetNamedBool(attr, nameof(KubebuilderValidationAttribute.PreserveUnknownFields)) is { } puf) val.PreserveUnknownFields = puf;
            if (GetNamedBool(attr, nameof(KubebuilderValidationAttribute.EmbeddedResource)) is { } er) val.EmbeddedResource = er;
            if (GetNamedBool(attr, nameof(KubebuilderValidationAttribute.IntOrString)) is { } ios) val.IntOrString = ios;
            if (GetNamedBool(attr, nameof(KubebuilderValidationAttribute.Schemaless)) is { } sch) val.Schemaless = sch;
            if (GetNamedString(attr, nameof(KubebuilderValidationAttribute.ListType)) is { } lt) val.ListType = lt;
            if (GetNamedStringArray(attr, nameof(KubebuilderValidationAttribute.ListMapKeys)) is { } lmk) val.ListMapKeys.AddRange(lmk);
            if (GetNamedString(attr, nameof(KubebuilderValidationAttribute.MapType)) is { } mt) val.MapType = mt;
            if (GetNamedString(attr, nameof(KubebuilderValidationAttribute.StructType)) is { } st) val.StructType = st;
            if (GetNamedObjectArray(attr, nameof(KubebuilderValidationAttribute.EnumValues), member) is { } enums) val.EnumValues = enums;
        }
        else if (fullName.Equals(KubebuilderDefaultAttr, StringComparison.Ordinal))
        {
            val.HasDefault = true;
            val.HasKubebuilderDefault = true;
            if (attr.ConstructorArguments.Length > 0)
            {
                val.DefaultValue = ExtractTypedConstantValue(attr.ConstructorArguments[0], member);
            }
        }
        else if (fullName.Equals(KubebuilderImmutableAttr, StringComparison.Ordinal))
        {
            val.IsImmutable = true;
        }
        else if (fullName.Equals(KubebuilderExampleAttr, StringComparison.Ordinal))
        {
            val.HasExample = true;
            if (attr.ConstructorArguments.Length > 0)
            {
                val.ExampleValue = ExtractTypedConstantValue(attr.ConstructorArguments[0], member);
            }
        }
        else if (fullName.Equals(KubebuilderTitleAttr, StringComparison.Ordinal))
        {
            if (attr.ConstructorArguments is [{ Value: string title }, ..])
            {
                val.Title = title;
            }
        }
        else if (fullName.Equals(KubebuilderExternalDocsAttr, StringComparison.Ordinal))
        {
            var url = GetNamedString(attr, nameof(KubebuilderExternalDocsAttribute.Url)) ?? string.Empty;
            if (!Uri.IsWellFormedUriString(url, UriKind.Absolute))
            {
                throw new InvalidOperationException(
                    $"{SourceLocations.Of(attr)}: invalid url '{url}' in [KubebuilderExternalDocs].");
            }
            val.ExternalDocs = new ExternalDocsInfo(url, GetNamedString(attr, nameof(KubebuilderExternalDocsAttribute.Description)));
        }
        else if (fullName.Equals(KubebuilderXValidationAttr, StringComparison.Ordinal))
        {
            var rule = GetNamedString(attr, nameof(KubebuilderXValidationAttribute.Rule));
            if (!string.IsNullOrEmpty(rule))
            {
                AddDistinct(val.XValidations, new XValidationRuleInfo
                {
                    Rule = rule,
                    Message = GetNamedString(attr, nameof(KubebuilderXValidationAttribute.Message)),
                    MessageExpression = GetNamedString(attr, nameof(KubebuilderXValidationAttribute.MessageExpression)),
                    Reason = GetNamedString(attr, nameof(KubebuilderXValidationAttribute.Reason)),
                    FieldPath = GetNamedString(attr, nameof(KubebuilderXValidationAttribute.FieldPath)),
                    OptionalOldSelf = NullIfFalse(GetNamedBool(attr, nameof(KubebuilderXValidationAttribute.OptionalOldSelf)))
                });
            }
        }
        else if (fullName.Equals(RequiredAttr, StringComparison.Ordinal) ||
                 fullName == "KubeMachinery.Annotations.KubebuilderRequiredAttribute")
        {
            val.Required = true;
            val.MarkedRequired = true;
        }
        else if (fullName.Equals(RangeAttr, StringComparison.Ordinal))
        {
            if (attr.ConstructorArguments.Length == 3 && attr.ConstructorArguments[0].Kind == TypedConstantKind.Type)
            {
                if (TryConvertToDouble(attr.ConstructorArguments[1].Value, out var rMin))
                {
                    val.Minimum = rMin;
                }
                if (TryConvertToDouble(attr.ConstructorArguments[2].Value, out var rMax))
                {
                    val.Maximum = rMax;
                }
            }
            else if (attr.ConstructorArguments.Length >= 2)
            {
                if (TryConvertToDouble(attr.ConstructorArguments[0].Value, out var rMin))
                {
                    val.Minimum = rMin;
                }
                if (TryConvertToDouble(attr.ConstructorArguments[1].Value, out var rMax))
                {
                    val.Maximum = rMax;
                }
            }

            if (GetNamedBool(attr, nameof(RangeAttribute.MinimumIsExclusive)) is { } minEx)
            {
                val.ExclusiveMinimum = minEx;
            }
            if (GetNamedBool(attr, nameof(RangeAttribute.MaximumIsExclusive)) is { } maxEx)
            {
                val.ExclusiveMaximum = maxEx;
            }
        }
        else if (fullName.Equals(MinLengthAttr, StringComparison.Ordinal))
        {
            if (attr.ConstructorArguments is [{ Value: int min }, ..])
            {
                ApplyLength(val, memberType, min, null);
            }
        }
        else if (fullName.Equals(MaxLengthAttr, StringComparison.Ordinal))
        {
            // The parameterless [MaxLength] means "database maximum" and carries no bound.
            if (attr.ConstructorArguments is [{ Value: int max }, ..])
            {
                ApplyLength(val, memberType, null, max);
            }
        }
        else if (fullName.Equals(LengthAttr, StringComparison.Ordinal))
        {
            if (attr.ConstructorArguments is [{ Value: int min }, { Value: int max }])
            {
                ApplyLength(val, memberType, min, max);
            }
        }
        else if (fullName.Equals(StringLengthAttr, StringComparison.Ordinal))
        {
            if (attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is int strMax)
            {
                val.MaxLength = strMax;
            }
            if (GetNamedInt(attr, nameof(StringLengthAttribute.MinimumLength)) is { } strMin)
            {
                val.MinLength = strMin;
            }
        }
        else if (fullName.Equals(RegularExpressionAttr, StringComparison.Ordinal))
        {
            if (attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is string regex)
            {
                val.Pattern = regex;
            }
        }
    }

    // DataAnnotations lengths count characters, elements, or entries depending on the CLR type.
    private static void ApplyLength(ValidationMarkerInfo val, ITypeSymbol? memberType, int? min, int? max)
    {
        var type = memberType is null ? null : TypeShapes.UnwrapNullable(memberType);
        if (type is not null && TypeShapes.IsByteArray(type))
        {
            // byte[] is serialized as base64, which encodes every started group of 3 bytes as 4 characters.
            val.MinLength = min is null ? val.MinLength : Base64Length(min.Value);
            val.MaxLength = max is null ? val.MaxLength : Base64Length(max.Value);
        }
        else if (type is not null && TypeShapes.TryGetDictionaryValueType(type, out _))
        {
            val.MinProperties = min ?? val.MinProperties;
            val.MaxProperties = max ?? val.MaxProperties;
        }
        else if (type is not null && TypeShapes.TryGetSequenceElementType(type, out _))
        {
            val.MinItems = min ?? val.MinItems;
            val.MaxItems = max ?? val.MaxItems;
        }
        else
        {
            val.MinLength = min ?? val.MinLength;
            val.MaxLength = max ?? val.MaxLength;
        }
    }

    private static int Base64Length(int byteCount) => checked((int)((byteCount + 2L) / 3 * 4));

    public static RbacRuleInfo ParseRbacFromAttribute(AttributeData attr)
    {
        var rule = new RbacRuleInfo
        {
            Location = SourceLocations.Of(attr),
            Namespace = GetNamedString(attr, nameof(KubebuilderRbacAttribute.Namespace)),
            RoleName = GetNamedString(attr, nameof(KubebuilderRbacAttribute.RoleName))
        };

        if (GetNamedStringArray(attr, nameof(KubebuilderRbacAttribute.Groups)) is { } groups) rule.Groups.AddRange(groups);
        if (GetNamedStringArray(attr, nameof(KubebuilderRbacAttribute.Resources)) is { } resources) rule.Resources.AddRange(resources);
        if (GetNamedStringArray(attr, nameof(KubebuilderRbacAttribute.Verbs)) is { } verbs) rule.Verbs.AddRange(verbs);
        if (GetNamedStringArray(attr, nameof(KubebuilderRbacAttribute.ResourceNames)) is { } resourceNames) rule.ResourceNames.AddRange(resourceNames);
        if (GetNamedStringArray(attr, nameof(KubebuilderRbacAttribute.Urls)) is { } urls) rule.Urls.AddRange(urls);

        return rule;
    }

    public static WebhookMarkerInfo ParseWebhookFromAttribute(AttributeData attr)
    {
        var info = new WebhookMarkerInfo
        {
            Location = SourceLocations.Of(attr),
            Path = GetNamedString(attr, nameof(KubebuilderWebhookAttribute.Path)),
            Url = GetNamedString(attr, nameof(KubebuilderWebhookAttribute.Url)),
            ServiceName = GetNamedString(attr, nameof(KubebuilderWebhookAttribute.ServiceName)),
            ServiceNamespace = GetNamedString(attr, nameof(KubebuilderWebhookAttribute.ServiceNamespace)),
            ServicePort = GetNamedInt(attr, nameof(KubebuilderWebhookAttribute.ServicePort)),
            Mutating = GetNamedBool(attr, nameof(KubebuilderWebhookAttribute.Mutating)) ?? false,
            FailurePolicy = GetNamedString(attr, nameof(KubebuilderWebhookAttribute.FailurePolicy)) ?? "Fail",
            SideEffects = GetNamedString(attr, nameof(KubebuilderWebhookAttribute.SideEffects)) ?? "None",
            Name = GetNamedString(attr, nameof(KubebuilderWebhookAttribute.Name)) ?? string.Empty,
            MatchPolicy = GetNamedString(attr, nameof(KubebuilderWebhookAttribute.MatchPolicy)),
            ReinvocationPolicy = GetNamedString(attr, nameof(KubebuilderWebhookAttribute.ReinvocationPolicy)),
            TimeoutSeconds = GetNamedInt(attr, nameof(KubebuilderWebhookAttribute.TimeoutSeconds)),
            Patch = GetNamedString(attr, nameof(KubebuilderWebhookAttribute.Patch))
        };

        if (GetNamedStringArray(attr, nameof(KubebuilderWebhookAttribute.Groups)) is { } groups) info.Groups.AddRange(groups);
        if (GetNamedStringArray(attr, nameof(KubebuilderWebhookAttribute.Resources)) is { } resources) info.Resources.AddRange(resources);
        if (GetNamedStringArray(attr, nameof(KubebuilderWebhookAttribute.Verbs)) is { } verbs) info.Verbs.AddRange(verbs);
        if (GetNamedStringArray(attr, nameof(KubebuilderWebhookAttribute.Versions)) is { } versions) info.Versions.AddRange(versions);
        if (GetNamedStringArray(attr, nameof(KubebuilderWebhookAttribute.WebhookVersions)) is { } wv) info.WebhookVersions.AddRange(wv);
        if (GetNamedStringArray(attr, nameof(KubebuilderWebhookAttribute.AdmissionReviewVersions)) is { } arv)
        {
            info.AdmissionReviewVersions.AddRange(arv);
        }
        else
        {
            info.AdmissionReviewVersions.Add("v1");
        }

        return info;
    }

    private static string GetAttributeFullName(AttributeData attr) =>
        attr.AttributeClass?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
            .Replace("global::", string.Empty, StringComparison.Ordinal) ?? string.Empty;

    private static TypedConstant? GetNamedArgument(AttributeData attr, string name)
    {
        foreach (var kv in attr.NamedArguments)
        {
            if (kv.Key.Equals(name, StringComparison.Ordinal))
            {
                return kv.Value;
            }
        }

        return null;
    }

    private static string? GetNamedString(AttributeData attr, string name) =>
        GetNamedArgument(attr, name)?.Value as string;

    private static bool? GetNamedBool(AttributeData attr, string name) =>
        GetNamedArgument(attr, name)?.Value is bool b ? b : null;

    private static int? GetNamedInt(AttributeData attr, string name) =>
        GetNamedArgument(attr, name)?.Value is int i ? i : null;

    private static double? GetNamedDouble(AttributeData attr, string name)
    {
        var arg = GetNamedArgument(attr, name);
        return arg is not null && TryConvertToDouble(arg.Value.Value, out var d) ? d : null;
    }

    private static List<string>? GetNamedStringArray(AttributeData attr, string name)
    {
        var arg = GetNamedArgument(attr, name);
        if (arg is null || arg.Value.IsNull || arg.Value.Kind != TypedConstantKind.Array)
        {
            return null;
        }

        return arg.Value.Values
            .Select(v => v.Value?.ToString() ?? string.Empty)
            .ToList();
    }

    private static List<object?>? GetNamedObjectArray(AttributeData attr, string name, ISymbol? member)
    {
        var arg = GetNamedArgument(attr, name);
        if (arg is null || arg.Value.IsNull || arg.Value.Kind != TypedConstantKind.Array)
        {
            return null;
        }

        return arg.Value.Values.Select(v => ExtractTypedConstantValue(v, member)).ToList();
    }

    internal static object? ExtractTypedConstantValue(TypedConstant tc, ISymbol? member)
    {
        if (tc.IsNull)
        {
            return null;
        }

        if (tc.Kind == TypedConstantKind.Array)
        {
            return tc.Values.Select(v => ExtractTypedConstantValue(v, member)).ToList();
        }

        if (tc.Kind == TypedConstantKind.Enum && tc.Type is INamedTypeSymbol enumType)
        {
            if (TypeShapes.GetEnumWireFormat(enumType, member) == EnumWireFormat.Number)
            {
                return tc.Value;
            }

            var members = enumType.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue).ToList();
            foreach (var field in members)
            {
                if (Equals(field.ConstantValue, tc.Value))
                {
                    return GetEnumMemberName(field);
                }
            }

            if (TypeShapes.IsFlagsEnum(enumType) && TryFormatFlagsEnumValue(members, tc.Value) is { } flagsText)
            {
                return flagsText;
            }
        }

        return tc.Value;
    }

    private static string? TryFormatFlagsEnumValue(List<IFieldSymbol> members, object? rawValue)
    {
        if (rawValue is null)
        {
            return null;
        }

        ulong remaining;
        try
        {
            remaining = rawValue is ulong u ? u : unchecked((ulong)Convert.ToInt64(rawValue, CultureInfo.InvariantCulture));
        }
        catch
        {
            return null;
        }

        if (remaining == 0)
        {
            return null;
        }

        var flagEntries = members
            .Select(m => (Member: m, Bits: m.ConstantValue is ulong mu ? mu : unchecked((ulong)Convert.ToInt64(m.ConstantValue, CultureInfo.InvariantCulture))))
            .Where(x => x.Bits != 0 && (remaining & x.Bits) == x.Bits)
            .OrderByDescending(x => x.Bits)
            .ToList();

        var matched = new List<string>();
        foreach (var (member, bits) in flagEntries)
        {
            if ((remaining & bits) == bits)
            {
                matched.Add(GetEnumMemberName(member));
                remaining &= ~bits;
            }
        }

        if (remaining != 0 || matched.Count == 0)
        {
            return null;
        }

        matched.Reverse();
        return string.Join(", ", matched);
    }

    private static bool TryConvertToDouble(object? value, out double result)
    {
        switch (value)
        {
            case double d:
                result = d;
                return true;
            case float f:
                result = f;
                return true;
            case int i:
                result = i;
                return true;
            case long l:
                result = l;
                return true;
            case decimal m:
                result = (double)m;
                return true;
            case string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed):
                result = parsed;
                return true;
            default:
                result = 0;
                return false;
        }
    }
}
