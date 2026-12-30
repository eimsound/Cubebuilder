using Cubebuilder.Core.Model;

namespace Cubebuilder.Core.Machinery;

/// <summary>
/// Abstract base class for rendered file templates with pre-wired injectable project/resource context.
/// </summary>
public abstract class TemplateBase :
    ITemplate,
    IHasDomain,
    IHasRepository,
    IHasProjectName,
    IHasMultiGroup,
    IHasNamespaced,
    IHasBoilerplate,
    IHasResource
{
    public string Path { get; set; } = string.Empty;

    public IfExistsAction IfExistsAction { get; set; } = IfExistsAction.SkipFile;

    public string TemplateBody { get; set; } = string.Empty;

    public string LeftDelimiter { get; set; } = "{{";

    public string RightDelimiter { get; set; } = "}}";

    public string Domain { get; set; } = string.Empty;

    public string Repository { get; set; } = string.Empty;

    public string ProjectName { get; set; } = string.Empty;

    public bool MultiGroup { get; set; }

    public bool Namespaced { get; set; }

    public string Boilerplate { get; set; } = string.Empty;

    public Resource? Resource { get; set; }

    public void SetDelimiters(string left, string right)
    {
        LeftDelimiter = left;
        RightDelimiter = right;
    }

    public virtual void SetTemplateDefaults()
    {
    }

    public virtual void InjectDomain(string domain)
    {
        if (string.IsNullOrEmpty(Domain))
        {
            Domain = domain ?? string.Empty;
        }
    }

    public virtual void InjectRepository(string repository)
    {
        if (string.IsNullOrEmpty(Repository))
        {
            Repository = repository ?? string.Empty;
        }
    }

    public virtual void InjectProjectName(string projectName)
    {
        if (string.IsNullOrEmpty(ProjectName))
        {
            ProjectName = projectName ?? string.Empty;
        }
    }

    public virtual void InjectMultiGroup(bool multiGroup) => MultiGroup = multiGroup;

    public virtual void InjectNamespaced(bool namespaced) => Namespaced = namespaced;

    public virtual void InjectBoilerplate(string boilerplate)
    {
        if (string.IsNullOrEmpty(Boilerplate))
        {
            Boilerplate = boilerplate ?? string.Empty;
        }
    }

    public virtual void InjectResource(Resource resource)
    {
        Resource ??= resource;
    }

    /// <summary>
    /// Populates the reflection-free template variable map used by <see cref="ScaffoldEngine"/>.
    /// Subclasses with additional template properties should override this method, call
    /// <c>base.PopulateTemplateVariables(variables)</c>, and add their own entries.
    /// </summary>
    public virtual void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        ArgumentNullException.ThrowIfNull(variables);

        variables["Path"] = Path;
        variables["path"] = Path;
        variables["Domain"] = Domain;
        variables["domain"] = Domain;
        variables["Repository"] = Repository;
        variables["repository"] = Repository;
        variables["ProjectName"] = ProjectName;
        variables["project_name"] = ProjectName;
        variables["MultiGroup"] = MultiGroup;
        variables["multi_group"] = MultiGroup;
        variables["Namespaced"] = Namespaced;
        variables["namespaced"] = Namespaced;
        variables["Boilerplate"] = Boilerplate;
        variables["boilerplate"] = Boilerplate;

        var resourceVars = Resource is null ? null : BuildResourceVariables(Resource);
        variables["Resource"] = resourceVars;
        variables["resource"] = resourceVars;
    }

    internal static Dictionary<string, object?> BuildResourceVariables(Resource resource)
    {
        var qualifiedGroup = resource.Gvk.QualifiedGroup();
        var packageName = resource.PackageName();
        var namespaceName = resource.NamespaceName();
        var hasApi = resource.HasApi();
        var hasController = resource.HasController();
        var hasDefaulting = resource.HasDefaultingWebhook();
        var hasValidation = resource.HasValidationWebhook();
        var hasConversion = resource.HasConversionWebhook();
        var gvkVars = BuildGvkVariables(resource.Gvk);
        var apiVars = resource.Api is null || resource.Api.IsEmpty() ? null : BuildResourceApiVariables(resource.Api);
        var webhooksVars = resource.Webhooks is null || resource.Webhooks.IsEmpty() ? null : BuildResourceWebhooksVariables(resource.Webhooks);
        var controllersVars = resource.Controllers is null ? null : BuildResourceControllersVariables(resource.Controllers);

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Group"] = resource.Group,
            ["group"] = resource.Group,
            ["Domain"] = resource.Domain,
            ["domain"] = resource.Domain,
            ["Version"] = resource.Version,
            ["version"] = resource.Version,
            ["Kind"] = resource.Kind,
            ["kind"] = resource.Kind,
            ["Plural"] = resource.Plural,
            ["plural"] = resource.Plural,
            ["QualifiedGroup"] = qualifiedGroup,
            ["qualified_group"] = qualifiedGroup,
            ["Path"] = resource.Path,
            ["path"] = resource.Path,
            ["Controller"] = resource.Controller,
            ["controller"] = resource.Controller,
            ["External"] = resource.External,
            ["external"] = resource.External,
            ["Package"] = resource.Package,
            ["package"] = resource.Package,
            ["Core"] = resource.Core,
            ["core"] = resource.Core,
            ["PackageName"] = packageName,
            ["package_name"] = packageName,
            ["NamespaceName"] = namespaceName,
            ["namespace_name"] = namespaceName,
            ["HasApi"] = hasApi,
            ["has_api"] = hasApi,
            ["HasController"] = hasController,
            ["has_controller"] = hasController,
            ["HasDefaultingWebhook"] = hasDefaulting,
            ["has_defaulting_webhook"] = hasDefaulting,
            ["HasValidationWebhook"] = hasValidation,
            ["has_validation_webhook"] = hasValidation,
            ["HasConversionWebhook"] = hasConversion,
            ["has_conversion_webhook"] = hasConversion,
            ["Gvk"] = gvkVars,
            ["gvk"] = gvkVars,
            ["Api"] = apiVars,
            ["api"] = apiVars,
            ["Webhooks"] = webhooksVars,
            ["webhooks"] = webhooksVars,
            ["Controllers"] = controllersVars,
            ["controllers"] = controllersVars
        };
    }

    internal static Dictionary<string, object?> BuildGvkVariables(Gvk gvk)
    {
        var qualifiedGroup = gvk.QualifiedGroup();
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Group"] = gvk.Group,
            ["group"] = gvk.Group,
            ["Domain"] = gvk.Domain,
            ["domain"] = gvk.Domain,
            ["Version"] = gvk.Version,
            ["version"] = gvk.Version,
            ["Kind"] = gvk.Kind,
            ["kind"] = gvk.Kind,
            ["QualifiedGroup"] = qualifiedGroup,
            ["qualified_group"] = qualifiedGroup
        };
    }

    internal static Dictionary<string, object?> BuildResourceApiVariables(ResourceApi api) =>
        new(StringComparer.Ordinal)
        {
            ["CrdVersion"] = api.CrdVersion,
            ["crd_version"] = api.CrdVersion,
            ["Namespaced"] = api.Namespaced,
            ["namespaced"] = api.Namespaced,
            ["Ssa"] = api.Ssa,
            ["ssa"] = api.Ssa
        };

    internal static Dictionary<string, object?> BuildResourceWebhooksVariables(ResourceWebhooks webhooks)
    {
        var spoke = webhooks.Spoke is null ? null : new List<string>(webhooks.Spoke);
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["WebhookVersion"] = webhooks.WebhookVersion,
            ["webhook_version"] = webhooks.WebhookVersion,
            ["Defaulting"] = webhooks.Defaulting,
            ["defaulting"] = webhooks.Defaulting,
            ["Validation"] = webhooks.Validation,
            ["validation"] = webhooks.Validation,
            ["Conversion"] = webhooks.Conversion,
            ["conversion"] = webhooks.Conversion,
            ["Spoke"] = spoke,
            ["spoke"] = spoke,
            ["DefaultingPath"] = webhooks.DefaultingPath,
            ["defaulting_path"] = webhooks.DefaultingPath,
            ["ValidationPath"] = webhooks.ValidationPath,
            ["validation_path"] = webhooks.ValidationPath
        };
    }

    internal static Dictionary<string, object?> BuildResourceControllersVariables(ResourceControllers controllers)
    {
        var names = controllers.Names.ToList();
        var entries = new List<Dictionary<string, object?>>(controllers.Count);
        foreach (var entry in controllers.Entries)
        {
            entries.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Name"] = entry.Name,
                ["name"] = entry.Name
            });
        }

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Names"] = names,
            ["names"] = names,
            ["Count"] = controllers.Count,
            ["count"] = controllers.Count,
            ["Entries"] = entries,
            ["entries"] = entries
        };
    }
}

/// <summary>
/// Abstract base class for marker-based code fragment inserters with pre-wired injectable context.
/// </summary>
public abstract class InserterBase :
    IInserter,
    IHasIfNotExistsAction,
    IHasDomain,
    IHasRepository,
    IHasProjectName,
    IHasMultiGroup,
    IHasNamespaced,
    IHasBoilerplate,
    IHasResource
{
    public string Path { get; set; } = string.Empty;

    public IfExistsAction IfExistsAction { get; set; } = IfExistsAction.OverwriteFile;

    public IfNotExistsAction IfNotExistsAction { get; set; } = IfNotExistsAction.Error;

    public string Domain { get; set; } = string.Empty;

    public string Repository { get; set; } = string.Empty;

    public string ProjectName { get; set; } = string.Empty;

    public bool MultiGroup { get; set; }

    public bool Namespaced { get; set; }

    public string Boilerplate { get; set; } = string.Empty;

    public Resource? Resource { get; set; }

    public abstract IReadOnlyList<Marker> GetMarkers();

    public abstract CodeFragmentsMap GetCodeFragments();

    public virtual void InjectDomain(string domain)
    {
        if (string.IsNullOrEmpty(Domain))
        {
            Domain = domain ?? string.Empty;
        }
    }

    public virtual void InjectRepository(string repository)
    {
        if (string.IsNullOrEmpty(Repository))
        {
            Repository = repository ?? string.Empty;
        }
    }

    public virtual void InjectProjectName(string projectName)
    {
        if (string.IsNullOrEmpty(ProjectName))
        {
            ProjectName = projectName ?? string.Empty;
        }
    }

    public virtual void InjectMultiGroup(bool multiGroup) => MultiGroup = multiGroup;

    public virtual void InjectNamespaced(bool namespaced) => Namespaced = namespaced;

    public virtual void InjectBoilerplate(string boilerplate)
    {
        if (string.IsNullOrEmpty(Boilerplate))
        {
            Boilerplate = boilerplate ?? string.Empty;
        }
    }

    public virtual void InjectResource(Resource resource)
    {
        Resource ??= resource;
    }
}
