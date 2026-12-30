using Cubebuilder.Core.Model;

namespace Cubebuilder.Core.Machinery;

/// <summary>
/// Base contract for any scaffold file builder.
/// </summary>
public interface IBuilder
{
    string Path { get; }

    IfExistsAction IfExistsAction { get; }
}

/// <summary>
/// File builder requiring explicit validation prior to rendering or insertion.
/// </summary>
public interface IRequiresValidation : IBuilder
{
    void Validate();
}

/// <summary>
/// File builder rendered from a Scriban template body.
/// </summary>
public interface ITemplate : IBuilder, ITemplateVariableProvider
{
    string TemplateBody { get; }

    string LeftDelimiter { get; }

    string RightDelimiter { get; }

    void SetTemplateDefaults();
}

/// <summary>
/// File builder that injects code fragments at scaffold marker positions inside an existing file.
/// </summary>
public interface IInserter : IBuilder
{
    IReadOnlyList<Marker> GetMarkers();

    CodeFragmentsMap GetCodeFragments();
}

/// <summary>
/// Optional contract allowing an inserter to specify behavior when the target file does not exist.
/// </summary>
public interface IHasIfNotExistsAction
{
    IfNotExistsAction IfNotExistsAction { get; }
}

public interface IHasDomain
{
    void InjectDomain(string domain);
}

public interface IHasRepository
{
    void InjectRepository(string repository);
}

public interface IHasProjectName
{
    void InjectProjectName(string projectName);
}

public interface IHasMultiGroup
{
    void InjectMultiGroup(bool multiGroup);
}

public interface IHasNamespaced
{
    void InjectNamespaced(bool namespaced);
}

public interface IHasBoilerplate
{
    void InjectBoilerplate(string boilerplate);
}

public interface IHasResource
{
    void InjectResource(Resource resource);
}

/// <summary>
/// Contract allowing a template to provide its variables explicitly without reflection (Native AOT compatible).
/// </summary>
public interface ITemplateVariableProvider
{
    void PopulateTemplateVariables(IDictionary<string, object?> variables);
}

/// <summary>
/// Contract allowing a template to register custom template functions.
/// </summary>
public interface IHasCustomTemplateFunctions
{
    IDictionary<string, Delegate> GetCustomTemplateFunctions();
}
