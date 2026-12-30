using Cubebuilder.Core.Config;
using Cubebuilder.Core.Model;

namespace Cubebuilder.Plugins.CSharp;

/// <summary>
/// Shared resource scaffolding options for C# <c>create api</c> and <c>create webhook</c> subcommands.
/// Mirrors Kubebuilder's <c>pkg/plugins/golang.Options</c>.
/// </summary>
public sealed class CSharpResourceOptions
{
    public string Plural { get; set; } = string.Empty;

    public bool DoApi { get; set; }

    public bool Namespaced { get; set; } = true;

    public bool Ssa { get; set; }

    public bool DoController { get; set; }

    public string ControllerName { get; set; } = string.Empty;

    public bool DoDefaulting { get; set; }

    public bool DoValidation { get; set; }

    public bool DoConversion { get; set; }

    public List<string> Spoke { get; set; } = [];

    public string DefaultingPath { get; set; } = string.Empty;

    public string ValidationPath { get; set; } = string.Empty;

    public string ExternalApiPath { get; set; } = string.Empty;

    public string ExternalApiDomain { get; set; } = string.Empty;

    public string ExternalApiModule { get; set; } = string.Empty;

    public bool HasExternalFlags =>
        !string.IsNullOrWhiteSpace(ExternalApiPath)
        || !string.IsNullOrWhiteSpace(ExternalApiDomain)
        || !string.IsNullOrWhiteSpace(ExternalApiModule);

    /// <summary>
    /// Updates <paramref name="resource"/> with derived plural, C# namespace path, API metadata,
    /// controller entries, and webhook flags based on these options and <paramref name="config"/>.
    /// </summary>
    public void UpdateResource(Resource resource, IConfig config)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(config);

        if (!string.IsNullOrWhiteSpace(Plural))
        {
            resource.Plural = Plural.Trim().ToLowerInvariant();
        }
        else if (string.IsNullOrEmpty(resource.Plural))
        {
            resource.Plural = Resource.RegularPlural(resource.Kind);
        }

        if (ExternalApiPath.Length > 0)
        {
            resource.External = true;
            resource.Path = CSharpNaming.ParseExternalPath(ExternalApiPath, resource.Kind);
            if (!string.IsNullOrWhiteSpace(ExternalApiDomain))
            {
                resource.Domain = ExternalApiDomain.Trim();
            }

            if (!string.IsNullOrWhiteSpace(ExternalApiModule))
            {
                resource.Package = ExternalApiModule.Trim();
            }
        }
        else if (string.IsNullOrEmpty(resource.Path))
        {
            var rootNs = CSharpNaming.GetRootNamespace(config.ProjectName, config.Repository);
            resource.Path = CSharpNaming.GetApiNamespace(rootNs, resource, config.IsMultiGroup());
        }

        if (resource.External)
        {
            resource.Core = false;
            var settings = CSharpProjectSettings.Read(config);
            Namespaced = settings.IsExternalNamespaced(resource, Namespaced);
            if (settings.ExternalResourceNamespaced.TryAdd(CSharpProjectSettings.ScopeKey(resource), Namespaced))
            {
                config.EncodePluginConfig(CSharpProjectSettings.Key, settings);
            }
        }
        else if (resource.Core && BuiltInKubernetesTypes.TryResolve(resource.Group, resource.Domain, config.Domain,
                     resource.Version, resource.Kind, out var builtIn))
        {
            Namespaced = builtIn.Scope == KubeMachinery.Schema.ResourceScope.Namespaced;
        }

        if (DoApi)
        {
            resource.Api ??= new ResourceApi();
            resource.Api.CrdVersion = ResourceApi.DefaultCrdVersion;
            resource.Api.Namespaced = Namespaced;
            resource.Api.Ssa = Ssa;
        }

        if (DoController)
        {
            var resolvedName = string.IsNullOrWhiteSpace(ControllerName)
                ? ResourceControllers.DefaultControllerName(resource.Kind)
                : ControllerName.Trim();

            resource.Controllers ??= new ResourceControllers();
            if (!resource.Controllers.HasController(resolvedName))
            {
                resource.Controllers.AddController(resolvedName);
            }
        }

        if (DoDefaulting || DoValidation || DoConversion)
        {
            resource.Webhooks ??= new ResourceWebhooks();
            resource.Webhooks.WebhookVersion = ResourceWebhooks.DefaultWebhookVersion;
            resource.Webhooks.Defaulting = resource.Webhooks.Defaulting || DoDefaulting;
            resource.Webhooks.Validation = resource.Webhooks.Validation || DoValidation;
            resource.Webhooks.Conversion = resource.Webhooks.Conversion || DoConversion;

            if (!string.IsNullOrWhiteSpace(DefaultingPath))
            {
                resource.Webhooks.DefaultingPath = DefaultingPath.Trim();
            }

            if (!string.IsNullOrWhiteSpace(ValidationPath))
            {
                resource.Webhooks.ValidationPath = ValidationPath.Trim();
            }

            foreach (var spoke in Spoke)
            {
                var trimmed = spoke.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    resource.Webhooks.AddSpoke(trimmed);
                }
            }
        }
    }

    /// <summary>
    /// Validates that the controller name for <paramref name="resource"/> does not collide
    /// with any controller already recorded in <paramref name="config"/>.
    /// </summary>
    public void ValidateControllerName(Resource resource, IConfig config)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(config);

        if (!DoController)
        {
            return;
        }

        var candidateName = string.IsNullOrWhiteSpace(ControllerName)
            ? ResourceControllers.DefaultControllerName(resource.Kind)
            : ControllerName.Trim();

        new ControllerEntry(candidateName).Validate();

        var multiGroup = config.IsMultiGroup();
        foreach (var existing in config.GetResources())
        {
            foreach (var existingName in existing.GetControllerNames())
            {
                // Same resource + same controller name is handled separately by --force check.
                if (existing.Gvk.IsEqualTo(resource.Gvk) &&
                    string.Equals(existingName, candidateName, StringComparison.Ordinal))
                {
                    continue;
                }

                if (resource.ControllerCollides(candidateName, existing, existingName, multiGroup))
                {
                    throw new InvalidOperationException(
                        $"Controller name '{candidateName}' for {resource.Kind} collides with existing controller '{existingName}' on {existing.Kind}.");
                }
            }
        }
    }

    /// <summary>
    /// Resolves a previously recorded resource in <paramref name="config"/> matching <paramref name="resource"/>'s
    /// Group, Version, and Kind, using <paramref name="externalDomain"/> to disambiguate when multiple entries share
    /// the same G/V/K across different domains (matching upstream Kubebuilder's <c>findRecordedResource</c>).
    /// </summary>
    public static Resource? FindRecordedResource(
        IConfig config,
        Resource resource,
        string? externalDomain,
        string? externalPath)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(resource);

        var hasNormalizedGroup = BuiltInKubernetesTypes.TryNormalizeGroup(resource.Group, out var normalizedGroup, out _);
        var candidates = config.GetResources()
            .Where(r => r.Version == resource.Version && r.Kind == resource.Kind &&
                        (string.Equals(r.Group, resource.Group, StringComparison.Ordinal) ||
                         (hasNormalizedGroup && string.Equals(r.Group, normalizedGroup, StringComparison.Ordinal))))
            .ToArray();

        if (candidates.Length == 0)
        {
            return null;
        }

        var trimmedDomain = externalDomain?.Trim() ?? string.Empty;
        if (trimmedDomain.Length > 0)
        {
            var exact = candidates.FirstOrDefault(c => string.Equals(c.Domain, trimmedDomain, StringComparison.Ordinal));
            if (exact is not null)
            {
                return exact;
            }

            if (!string.IsNullOrWhiteSpace(externalPath))
            {
                return null;
            }

            var domains = string.Join(", ", candidates.Select(c => string.IsNullOrEmpty(c.Domain) ? "<empty>" : c.Domain));
            throw new InvalidOperationException(
                $"No resource matches --external-api-domain '{trimmedDomain}' for group '{resource.Group}', version '{resource.Version}', kind '{resource.Kind}' (recorded domains: {domains}).");
        }

        if (candidates.Length == 1)
        {
            return candidates[0];
        }

        var nonExternal = candidates.Where(c => !c.External).ToArray();
        if (nonExternal.Length == 1)
        {
            return nonExternal[0];
        }

        if (nonExternal.Length > 1)
        {
            var byProjectDomain = nonExternal.FirstOrDefault(c => string.Equals(c.Domain, resource.Domain, StringComparison.Ordinal));
            if (byProjectDomain is not null)
            {
                return byProjectDomain;
            }
        }

        var allDomains = string.Join(", ", candidates.Select(c => string.IsNullOrEmpty(c.Domain) ? "<empty>" : c.Domain));
        throw new InvalidOperationException(
            $"Group '{resource.Group}', version '{resource.Version}', kind '{resource.Kind}' match more than one resource (domains: {allDomains}): pass --external-api-domain to choose one.");
    }

    /// <summary>
    /// Parses a NuGet package specifier (<c>PackageId</c> or <c>PackageId@Version</c>) and validates its format.
    /// </summary>
    public static (string PackageId, string? Version) ParseExternalModule(string module)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(module);

        var trimmed = module.Trim();
        var atIdx = trimmed.IndexOf('@');
        string packageId;
        string? version = null;
        if (atIdx >= 0)
        {
            if (atIdx != trimmed.LastIndexOf('@') || atIdx == 0 || atIdx == trimmed.Length - 1)
            {
                throw new InvalidOperationException(
                    $"Invalid --external-api-module '{module}'. Expected 'PackageId' or 'PackageId@Version'.");
            }

            packageId = trimmed[..atIdx].Trim();
            version = trimmed[(atIdx + 1)..].Trim();
        }
        else
        {
            packageId = trimmed;
        }

        if (string.IsNullOrEmpty(packageId) || !IsSafeXmlAttributeToken(packageId))
        {
            throw new InvalidOperationException(
                $"Invalid NuGet package ID '{packageId}' in --external-api-module '{module}'.");
        }

        if (version is not null && (string.IsNullOrEmpty(version) || !IsSafeXmlAttributeToken(version)))
        {
            throw new InvalidOperationException(
                $"Invalid package version '{version}' in --external-api-module '{module}'.");
        }

        return (packageId, version);
    }

    private static bool IsSafeXmlAttributeToken(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch) || ch is '<' or '>' or '"' or '\'' or '&')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Returns the effective controller name (explicit <see cref="ControllerName"/> or default lowercase kind).
    /// </summary>
    public string ResolveControllerName(Resource resource) =>
        string.IsNullOrWhiteSpace(ControllerName)
            ? ResourceControllers.DefaultControllerName(resource.Kind)
            : ControllerName.Trim();
}

/// <summary>Scope for imported CRDs, which have no local ResourceApi in PROJECT.</summary>
public sealed class CSharpProjectSettings
{
    public const string Key = CSharpPluginConstants.DefaultNameQualifier + "/v1";
    public Dictionary<string, bool> ExternalResourceNamespaced { get; set; } = [];

    internal static string ScopeKey(Resource resource) =>
        $"{resource.Gvk.ResolveApiGroup()}/{resource.Version}/{resource.Kind}";

    public bool IsExternalNamespaced(Resource resource, bool defaultNamespaced = true)
    {
        if (ExternalResourceNamespaced.TryGetValue(ScopeKey(resource), out var recorded)) return recorded;
        return resource.Api is { } api && !api.IsEmpty() ? api.Namespaced : defaultNamespaced;
    }

    private bool IsClusterScoped(Resource resource, string projectDomain)
    {
        if (resource.External) return !IsExternalNamespaced(resource);
        if (resource.HasApi()) return !resource.Api!.Namespaced;
        return BuiltInKubernetesTypes.TryResolve(resource.Group, resource.Domain, projectDomain,
                   resource.Version, resource.Kind, out var builtIn)
               && builtIn.Scope == KubeMachinery.Schema.ResourceScope.Cluster;
    }

    internal static void ValidateNamespacedEdit(IConfig config)
    {
        if (config.IsNamespaced()) return;

        var settings = Read(config);
        foreach (var resource in config.GetResources())
        {
            if (settings.IsClusterScoped(resource, config.Domain))
            {
                throw new InvalidOperationException(
                    $"A namespace-scoped project cannot manage cluster-scoped resource '{resource.Gvk}'.");
            }
        }
    }

    public static CSharpProjectSettings Read(IConfig config) =>
        config.HasPluginConfig(Key) ? config.DecodePluginConfig<CSharpProjectSettings>(Key) : new();
}
