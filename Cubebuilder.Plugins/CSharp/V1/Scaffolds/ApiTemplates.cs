using Cubebuilder.Core.Machinery;
using Cubebuilder.Core.Model;

namespace Cubebuilder.Plugins.CSharp.V1.Scaffolds;

/// <summary>
/// Scaffolds <c>Api/[&lt;Group&gt;/]&lt;Version&gt;/GroupVersionInfo.cs</c> with a <c>SchemeBuilder</c>
/// and <c>// +kubebuilder:scaffold:scheme-types</c> marker.
/// </summary>
public sealed class GroupVersionInfoTemplate : TemplateBase
{
    public string RootNamespace { get; set; } = string.Empty;

    public string ApiNamespace { get; set; } = string.Empty;

    public string QualifiedGroup { get; set; } = string.Empty;

    public bool SsaEnabled { get; set; }

    public override void SetTemplateDefaults()
    {
        if (Resource is null)
        {
            throw new InvalidOperationException("Resource must be injected before rendering GroupVersionInfoTemplate.");
        }

        if (string.IsNullOrEmpty(RootNamespace))
        {
            RootNamespace = CSharpNaming.GetRootNamespace(ProjectName, Repository);
        }

        if (string.IsNullOrEmpty(ApiNamespace))
        {
            ApiNamespace = CSharpNaming.GetApiNamespace(RootNamespace, Resource, MultiGroup);
        }

        if (string.IsNullOrEmpty(QualifiedGroup))
        {
            QualifiedGroup = Resource.Gvk.QualifiedGroup();
        }

        SsaEnabled = Resource.Api?.Ssa == true;

        if (string.IsNullOrEmpty(Path))
        {
            Path = $"{CSharpNaming.GetApiDirectory(Resource, MultiGroup)}/GroupVersionInfo.cs";
        }

        SetDelimiters("<%", "%>");
        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
                       <%- if !is_empty Boilerplate -%><% Boilerplate %>

                       <%- end -%>
                       using KubeMachinery.Schema;

                       <% if SsaEnabled -%>
                       // +kubebuilder:ac:generate=true
                       <% end -%>
                       namespace <% ApiNamespace %>;

                       /// <summary>
                       /// Registers all Kubernetes API types in group <c><% QualifiedGroup %>/<% resource.version %></c> into a <see cref="Scheme"/>.
                       /// </summary>
                       public static partial class GroupVersionInfo
                       {
                           public static readonly GroupVersion GroupVersion = new("<% QualifiedGroup %>", "<% resource.version %>");

                           public static readonly SchemeBuilder SchemeBuilder = new SchemeBuilder(GroupVersion)
                               // +kubebuilder:scaffold:scheme-types
                               ;

                           public static Scheme AddToScheme(Scheme scheme) => SchemeBuilder.AddToScheme(scheme);
                       }
                       """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["RootNamespace"] = RootNamespace;
        variables["ApiNamespace"] = ApiNamespace;
        variables["QualifiedGroup"] = QualifiedGroup;
        variables["SsaEnabled"] = SsaEnabled;
    }
}

/// <summary>
/// Injects <c>.Register&lt;&lt;Kind&gt;&gt;()</c> into <c>GroupVersionInfo.cs</c> at
/// <c>// +kubebuilder:scaffold:scheme-types</c>.
/// </summary>
public sealed class GroupVersionInfoUpdater : InserterBase
{
    public override void InjectMultiGroup(bool multiGroup)
    {
        base.InjectMultiGroup(multiGroup);
        UpdatePath();
    }

    public override void InjectResource(Resource resource)
    {
        base.InjectResource(resource);
        UpdatePath();
    }

    public override IReadOnlyList<Marker> GetMarkers()
    {
        UpdatePath();
        return [Marker.For(Path, "scheme-types")];
    }

    public override CodeFragmentsMap GetCodeFragments()
    {
        UpdatePath();
        if (Resource is null)
        {
            throw new InvalidOperationException("Resource must be injected before updating GroupVersionInfo.");
        }

        var map = new CodeFragmentsMap();
        map.Add(Marker.For(Path, "scheme-types"), $".Register<{Resource.Kind}>()");
        return map;
    }

    private void UpdatePath()
    {
        if (Resource is not null)
        {
            Path = $"{CSharpNaming.GetApiDirectory(Resource, MultiGroup)}/GroupVersionInfo.cs";
        }
    }
}

/// <summary>
/// Scaffolds <c>Api/[&lt;Group&gt;/]&lt;Version&gt;/&lt;Kind&gt;.cs</c> defining <c>&lt;Kind&gt;</c>,
/// <c>&lt;Kind&gt;Spec</c>, and <c>&lt;Kind&gt;Status</c>.
/// </summary>
public sealed class ApiTypesTemplate : TemplateBase
{
    public bool Force { get; set; }

    /// <summary>
    /// Emits <c>// +kubebuilder:ac:generate=false</c> so this kind is excluded from ApplyConfiguration
    /// generation when another kind in the same group/version package has Server-Side Apply enabled.
    /// </summary>
    public bool SkipApplyConfig { get; set; }

    public string RootNamespace { get; set; } = string.Empty;

    public string ApiNamespace { get; set; } = string.Empty;

    public string QualifiedGroup { get; set; } = string.Empty;

    public string ResourceScopeName { get; set; } = "Namespaced";

    public bool SsaEnabled { get; set; }

    public bool IsNamespaced { get; set; } = true;

    public override void SetTemplateDefaults()
    {
        if (Resource is null)
        {
            throw new InvalidOperationException("Resource must be injected before rendering ApiTypesTemplate.");
        }

        if (string.IsNullOrEmpty(RootNamespace))
        {
            RootNamespace = CSharpNaming.GetRootNamespace(ProjectName, Repository);
        }

        if (string.IsNullOrEmpty(ApiNamespace))
        {
            ApiNamespace = CSharpNaming.GetApiNamespace(RootNamespace, Resource, MultiGroup);
        }

        if (string.IsNullOrEmpty(QualifiedGroup))
        {
            QualifiedGroup = Resource.Gvk.QualifiedGroup();
        }

        IsNamespaced = Resource.Api?.Namespaced ?? true;
        SsaEnabled = Resource.Api?.Ssa == true;
        ResourceScopeName = IsNamespaced ? "Namespaced" : "Cluster";

        if (string.IsNullOrEmpty(Path))
        {
            Path = $"{CSharpNaming.GetApiDirectory(Resource, MultiGroup)}/{Resource.Kind}.cs";
        }

        SetDelimiters("<%", "%>");
        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        TemplateBody = """
                       <%- if !is_empty Boilerplate -%><% Boilerplate %>

                       <%- end -%>
                       using System.Text.Json.Serialization;
                       using k8s.Models;
                       using KubeMachinery.Annotations;
                       using KubeMachinery.Schema;

                       namespace <% ApiNamespace %>;

                       /// <summary>
                       /// Defines the desired state of <see cref="<% resource.kind %>"/>.
                       /// </summary>
                       public sealed partial class <% resource.kind %>Spec
                       {
                           /// <summary>
                           /// Foo is an example field of <% resource.kind %>. Edit <% resource.kind %>.cs to remove/update.
                           /// </summary>
                           [JsonPropertyName("foo")]
                           public string? Foo { get; set; }
                       }

                       /// <summary>
                       /// Defines the observed state of <see cref="<% resource.kind %>"/>.
                       /// </summary>
                       public sealed partial class <% resource.kind %>Status
                       {
                           /// <summary>
                           /// Represents the observations of a <% resource.kind %>'s current state.
                           /// </summary>
                           [JsonPropertyName("conditions")]
                           public List<V1Condition> Conditions { get; set; } = [];
                       }

                       /// <summary>
                       /// <% resource.kind %> is the Schema for the <% resource.plural %> API.
                       /// </summary>
                       <%- if SsaEnabled %>
                       // +genclient
                       <%- if !IsNamespaced %>
                       // +genclient:nonNamespaced
                       <%- end %>
                       // +kubebuilder:ac:generate=true
                       <%- else if SkipApplyConfig %>
                       // +kubebuilder:ac:generate=false
                       <%- end %>
                       [KubebuilderObject(Root = true)]
                       [KubebuilderResource(
                           Group = "<% QualifiedGroup %>",
                           Version = "<% resource.version %>",
                           Kind = "<% resource.kind %>",
                           Plural = "<% resource.plural %>",
                           Scope = ResourceScope.<% ResourceScopeName %>)]
                       [KubebuilderSubresourceStatus]
                       public partial class <% resource.kind %> : CustomResource<<% resource.kind %>Spec, <% resource.kind %>Status>
                       {
                           public <% resource.kind %>()
                           {
                               ApiVersion = GroupVersionInfo.GroupVersion.ApiVersion;
                               Kind = "<% resource.kind %>";
                           }
                       }
                       """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["Force"] = Force;
        variables["SkipApplyConfig"] = SkipApplyConfig;
        variables["SsaEnabled"] = SsaEnabled;
        variables["IsNamespaced"] = IsNamespaced;
        variables["RootNamespace"] = RootNamespace;
        variables["ApiNamespace"] = ApiNamespace;
        variables["QualifiedGroup"] = QualifiedGroup;
        variables["ResourceScopeName"] = ResourceScopeName;
    }
}

/// <summary>
/// Scaffolds <c>Controllers/[&lt;Group&gt;/]&lt;ReconcilerName&gt;.cs</c>.
/// </summary>
public sealed class ControllerTemplate : TemplateBase
{
    public bool Force { get; set; }

    public string ControllerName { get; set; } = string.Empty;

    public string RootNamespace { get; set; } = string.Empty;

    public string ApiNamespace { get; set; } = string.Empty;

    public string ControllerNamespace { get; set; } = string.Empty;

    public string ReconcilerName { get; set; } = string.Empty;

    public string RuntimeControllerName { get; set; } = string.Empty;

    public string QualifiedGroup { get; set; } = string.Empty;

    public string RbacNamespaceClause { get; set; } = string.Empty;

    public override void SetTemplateDefaults()
    {
        if (Resource is null)
        {
            throw new InvalidOperationException("Resource must be injected before rendering ControllerTemplate.");
        }

        if (string.IsNullOrEmpty(RootNamespace))
        {
            RootNamespace = CSharpNaming.GetRootNamespace(ProjectName, Repository);
        }

        if (string.IsNullOrEmpty(ApiNamespace))
        {
            ApiNamespace = CSharpNaming.GetApiNamespace(RootNamespace, Resource, MultiGroup);
        }

        if (string.IsNullOrEmpty(ControllerNamespace))
        {
            ControllerNamespace = CSharpNaming.GetControllerNamespace(RootNamespace, Resource, MultiGroup);
        }

        ReconcilerName = ResourceControllers.NormalizeReconcilerName(ControllerName, Resource.Kind);
        RuntimeControllerName = ResourceControllers.GetControllerName(ControllerName, Resource.Kind, Resource.Group, MultiGroup);
        QualifiedGroup = Resource.Gvk.ToGroupVersionKind().Group;
        RbacNamespaceClause = Namespaced ? $", Namespace = \"{ProjectName}-system\"" : string.Empty;

        if (string.IsNullOrEmpty(Path))
        {
            Path = $"{CSharpNaming.GetControllerDirectory(Resource, MultiGroup)}/{ReconcilerName}.cs";
        }

        SetDelimiters("<%", "%>");
        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        TemplateBody = """
                       <%- if !is_empty Boilerplate -%><% Boilerplate %>

                       <%- end -%>
                       using ControllerRuntime;
                       using ControllerRuntime.Client;
                       using ControllerRuntime.Manager;
                       using ControllerRuntime.Reconcile;
                       using KubeMachinery.Annotations;
                       using KubeMachinery.Meta;
                       using KubeMachinery.Schema;
                       using Microsoft.Extensions.Logging;
                       using Microsoft.Extensions.Logging.Abstractions;

                       namespace <% ControllerNamespace %>;

                       using <% resource.kind %> = <% ApiType %>;

                       /// <summary>
                       /// Reconciles <see cref="<% resource.kind %>"/> objects.
                       /// </summary>
                       [KubebuilderRbac(Groups = ["<% QualifiedGroup %>"], Resources = ["<% resource.plural %>"], Verbs = ["get", "list", "watch", "create", "update", "patch", "delete"]<% RbacNamespaceClause %>)]
                       [KubebuilderRbac(Groups = ["<% QualifiedGroup %>"], Resources = ["<% resource.plural %>/status"], Verbs = ["get", "update", "patch"]<% RbacNamespaceClause %>)]
                       [KubebuilderRbac(Groups = ["<% QualifiedGroup %>"], Resources = ["<% resource.plural %>/finalizers"], Verbs = ["update"]<% RbacNamespaceClause %>)]
                       public sealed class <% ReconcilerName %> : IReconciler
                       {
                           private readonly IKubeClient _client;
                           private readonly Scheme _scheme;
                           private readonly ILogger<<% ReconcilerName %>> _logger;

                           public <% ReconcilerName %>(
                               IKubeClient client,
                               Scheme scheme,
                               ILogger<<% ReconcilerName %>>? logger = null)
                           {
                               _client = client ?? throw new ArgumentNullException(nameof(client));
                               _scheme = scheme ?? throw new ArgumentNullException(nameof(scheme));
                               _logger = logger ?? NullLogger<<% ReconcilerName %>>.Instance;
                           }

                           public async Task<ReconcileResult> ReconcileAsync(
                               ReconcileRequest request,
                               CancellationToken cancellationToken = default)
                           {
                               <% resource.kind %> resource;
                               try
                               {
                                   resource = await _client.GetAsync<<% resource.kind %>>(request.NamespacedName, cancellationToken).ConfigureAwait(false);
                               }
                               catch (Exception ex) when (KubeErrorHelper.IsNotFound(ex))
                               {
                                   _logger.LogInformation("<% resource.kind %> {Key} not found; ignoring since object must be deleted.", request.NamespacedName);
                                   return ReconcileResult.Empty;
                               }

                               _logger.LogInformation("Reconciling <% resource.kind %> {Key}", NamespacedName.FromObject(resource));

                               // TODO(user): your logic here
                               _ = _scheme;

                               return ReconcileResult.Empty;
                           }

                           public void SetupWithManager(IManager mgr)
                           {
                               ArgumentNullException.ThrowIfNull(mgr);

                               Ctrl.NewControllerManagedBy(mgr)
                                   .For<<% resource.kind %>>()
                                   .Named("<% RuntimeControllerName %>")
                                   .Complete(this);
                           }
                       }
                       """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["Force"] = Force;
        variables["ControllerName"] = ControllerName;
        variables["RootNamespace"] = RootNamespace;
        variables["ApiType"] = CSharpNaming.ApiType(Resource!, ApiNamespace);
        variables["ControllerNamespace"] = ControllerNamespace;
        variables["ReconcilerName"] = ReconcilerName;
        variables["RuntimeControllerName"] = RuntimeControllerName;
        variables["QualifiedGroup"] = QualifiedGroup;
        variables["RbacNamespaceClause"] = RbacNamespaceClause;
    }
}

/// <summary>
/// Scaffolds <c>Tests/Controllers/[&lt;Group&gt;/]&lt;ReconcilerName&gt;Tests.cs</c> using <c>FakeClientBuilder</c>.
/// </summary>
public sealed class ControllerTestTemplate : TemplateBase
{
    public bool Force { get; set; }

    public string ControllerName { get; set; } = string.Empty;

    public string RootNamespace { get; set; } = string.Empty;

    public string ApiNamespace { get; set; } = string.Empty;

    public string ControllerNamespace { get; set; } = string.Empty;

    public string TestNamespace { get; set; } = string.Empty;

    public string ReconcilerName { get; set; } = string.Empty;

    public string QualifiedGroup { get; set; } = string.Empty;

    public string ResourceScopeName { get; set; } = "Namespaced";

    public bool ResourceNamespaced { get; init; } = true;

    public override void SetTemplateDefaults()
    {
        if (Resource is null)
        {
            throw new InvalidOperationException("Resource must be injected before rendering ControllerTestTemplate.");
        }

        if (string.IsNullOrEmpty(RootNamespace))
        {
            RootNamespace = CSharpNaming.GetRootNamespace(ProjectName, Repository);
        }

        if (string.IsNullOrEmpty(ApiNamespace))
        {
            ApiNamespace = CSharpNaming.GetApiNamespace(RootNamespace, Resource, MultiGroup);
        }

        ControllerNamespace = CSharpNaming.GetControllerNamespace(RootNamespace, Resource, MultiGroup);
        TestNamespace = CSharpNaming.GetControllerTestNamespace(RootNamespace, Resource, MultiGroup);
        ReconcilerName = ResourceControllers.NormalizeReconcilerName(ControllerName, Resource.Kind);
        QualifiedGroup = Resource.Gvk.ToGroupVersionKind().Group;

        ResourceScopeName = ResourceNamespaced ? "Namespaced" : "Cluster";

        if (string.IsNullOrEmpty(Path))
        {
            Path = $"{CSharpNaming.GetControllerTestDirectory(Resource, MultiGroup)}/{ReconcilerName}Tests.cs";
        }

        SetDelimiters("<%", "%>");
        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        TemplateBody = """
                       <%- if !is_empty Boilerplate -%><% Boilerplate %>

                       <%- end -%>
                       using ControllerRuntime.Client;
                       using ControllerRuntime.Reconcile;
                       using k8s.Models;
                       using KubeMachinery.Schema;
                       using <% ControllerNamespace %>;
                       using Xunit;

                       namespace <% TestNamespace %>;

                       using <% resource.kind %> = <% ApiType %>;

                       public sealed class <% ReconcilerName %>Tests
                       {
                           [Fact]
                           public async Task ReconcileAsync_ExistingResource_ReturnsEmptyResult()
                           {
                               var scheme = Scheme.CreateDefault();
                       <%- if External %>
                               scheme.AddKnownType<<% resource.kind %>>(
                                   new GroupVersionKind("<% QualifiedGroup %>", "<% resource.version %>", "<% resource.kind %>"),
                                   "<% resource.plural %>",
                                   ResourceScope.<% ResourceScopeName %>);
                       <%- else if !BuiltIn %>
                               global::<% ApiNamespace %>.GroupVersionInfo.AddToScheme(scheme);
                       <%- end %>

                               var resource = new <% resource.kind %>
                               {
                                   Metadata = new V1ObjectMeta
                                   {
                                       Name = "test-resource",
                                       NamespaceProperty = "default"
                                   }
                               };

                               var client = new FakeClientBuilder()
                                   .WithScheme(scheme)
                                   .WithStatusSubresource<<% resource.kind %>>()
                                   .WithObjects(resource)
                                   .Build();

                               var reconciler = new <% ReconcilerName %>(client, scheme);
                               var result = await reconciler.ReconcileAsync(new ReconcileRequest("default", "test-resource"));

                               Assert.Equal(ReconcileResult.Empty, result);
                           }

                           [Fact]
                           public async Task ReconcileAsync_MissingResource_IgnoresNotFound()
                           {
                               var scheme = Scheme.CreateDefault();
                       <%- if External %>
                               scheme.AddKnownType<<% resource.kind %>>(
                                   new GroupVersionKind("<% QualifiedGroup %>", "<% resource.version %>", "<% resource.kind %>"),
                                   "<% resource.plural %>",
                                   ResourceScope.<% ResourceScopeName %>);
                       <%- else if !BuiltIn %>
                               global::<% ApiNamespace %>.GroupVersionInfo.AddToScheme(scheme);
                       <%- end %>

                               var client = new FakeClientBuilder()
                                   .WithScheme(scheme)
                                   .WithStatusSubresource<<% resource.kind %>>()
                                   .Build();

                               var reconciler = new <% ReconcilerName %>(client, scheme);
                               var result = await reconciler.ReconcileAsync(new ReconcileRequest("default", "does-not-exist"));

                               Assert.Equal(ReconcileResult.Empty, result);
                           }
                       }
                       """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["Force"] = Force;
        variables["ControllerName"] = ControllerName;
        variables["RootNamespace"] = RootNamespace;
        variables["ApiType"] = CSharpNaming.ApiType(Resource!, ApiNamespace);
        variables["BuiltIn"] = Resource?.Core == true;
        variables["External"] = Resource?.External == true;
        variables["ApiNamespace"] = ApiNamespace;
        variables["QualifiedGroup"] = QualifiedGroup;
        variables["ResourceScopeName"] = ResourceScopeName;
        variables["ControllerNamespace"] = ControllerNamespace;
        variables["TestNamespace"] = TestNamespace;
        variables["ReconcilerName"] = ReconcilerName;
    }
}

/// <summary>
/// Updates <c>Program.cs</c> with API scheme registration and controller setup fragments.
/// </summary>
public sealed class ProgramApiUpdater : InserterBase
{
    public bool WireResource { get; set; }

    public bool WireController { get; set; }

    public string ControllerName { get; set; } = string.Empty;

    public bool ResourceNamespaced { get; set; } = true;

    public ProgramApiUpdater()
    {
        Path = CSharpPluginConstants.ProgramPath;
    }

    public override IReadOnlyList<Marker> GetMarkers() =>
    [
        Marker.For(Path, "imports"),
        Marker.For(Path, "scheme"),
        Marker.For(Path, "builder")
    ];

    public override CodeFragmentsMap GetCodeFragments()
    {
        if (Resource is null)
        {
            throw new InvalidOperationException("Resource must be injected before updating Program.cs.");
        }

        var map = new CodeFragmentsMap();
        var rootNs = CSharpNaming.GetRootNamespace(ProjectName, Repository);

        if (WireResource)
        {
            var apiNs = !string.IsNullOrEmpty(Resource.Path)
                ? Resource.Path
                : CSharpNaming.GetApiNamespace(rootNs, Resource, MultiGroup);
            var apiAlias = CSharpNaming.GetApiUsingAlias(Resource);

            map.Add(Marker.For(Path, "imports"), $"using {apiAlias} = {apiNs};");
            map.Add(Marker.For(Path, "scheme"), $"{apiAlias}.GroupVersionInfo.AddToScheme(scheme);");
        }
        else if (Resource.External)
        {
            OperatorJsonContextUpdater.RegisterScheme(map, Resource, ResourceNamespaced);
        }

        if (WireController)
        {
            var controllerNs = CSharpNaming.GetControllerNamespace(rootNs, Resource, MultiGroup);
            var controllerAlias = CSharpNaming.GetControllerUsingAlias(Resource, MultiGroup);
            var reconcilerName = ResourceControllers.NormalizeReconcilerName(ControllerName, Resource.Kind);

            string reconcilerTypeRef;
            if (string.IsNullOrEmpty(controllerAlias))
            {
                map.Add(Marker.For(Path, "imports"), $"using {controllerNs};");
                reconcilerTypeRef = reconcilerName;
            }
            else
            {
                map.Add(Marker.For(Path, "imports"), $"using {controllerAlias} = {controllerNs};");
                reconcilerTypeRef = $"{controllerAlias}.{reconcilerName}";
            }

            map.Add(
                Marker.For(Path, "builder"),
                $"""
                 new {reconcilerTypeRef}(
                     mgr.Client,
                     mgr.Scheme,
                     mgr.LoggerFactory.CreateLogger<{reconcilerTypeRef}>())
                     .SetupWithManager(mgr);
                 """);
        }

        return map;
    }
}
