using System.Globalization;
using System.Text;
using Cubebuilder.Core.Machinery;
using Cubebuilder.Core.Model;

namespace Cubebuilder.Plugins.CSharp.DeployImage.V1Alpha1.Scaffolds;

/// <summary>
/// Scaffolds <c>Api/[&lt;Group&gt;/]&lt;Version&gt;/&lt;Kind&gt;.cs</c> with <c>Size</c> (validated 1..5),
/// <c>ContainerPort</c>, and <c>Conditions</c> status for the deploy-image plugin.
/// </summary>
public sealed class DeployImageApiTemplate : TemplateBase
{
    public bool Force { get; set; }

    /// <summary>
    /// Emits <c>// +kubebuilder:ac:generate=false</c> so this kind is excluded from ApplyConfiguration
    /// generation when another kind in the same group/version package has Server-Side Apply enabled.
    /// </summary>
    public bool SkipApplyConfig { get; set; }

    public int DefaultContainerPort { get; set; } = 80;

    public bool HasExplicitPort { get; set; }

    public string RootNamespace { get; set; } = string.Empty;

    public string ApiNamespace { get; set; } = string.Empty;

    public string QualifiedGroup { get; set; } = string.Empty;

    public string ResourceScopeName { get; set; } = "Namespaced";

    public override void SetTemplateDefaults()
    {
        if (Resource is null)
        {
            throw new InvalidOperationException("Resource must be injected before rendering DeployImageApiTemplate.");
        }

        if (string.IsNullOrEmpty(RootNamespace))
        {
            RootNamespace = CSharpNaming.GetRootNamespace(ProjectName, Repository);
        }

        if (string.IsNullOrEmpty(ApiNamespace))
        {
            ApiNamespace = !string.IsNullOrEmpty(Resource.Path)
                ? Resource.Path
                : CSharpNaming.GetApiNamespace(RootNamespace, Resource, MultiGroup);
        }

        QualifiedGroup = Resource.Gvk.QualifiedGroup();
        ResourceScopeName = (Resource.Api?.Namespaced ?? true) ? "Namespaced" : "Cluster";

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
                           /// Size defines the number of <% resource.kind %> Deployment replicas.
                           /// </summary>
                           [KubebuilderValidation(Minimum = 1, Maximum = 5)]
                           [KubebuilderDefault(1)]
                           [JsonPropertyName("size")]
                           public int Size { get; set; } = 1;
                       <%- if HasExplicitPort %>

                           /// <summary>
                           /// ContainerPort defines the port exposed by the <% resource.kind %> operand container.
                           /// </summary>
                           [KubebuilderValidation(Minimum = 1, Maximum = 65535)]
                           [KubebuilderDefault(<% DefaultContainerPort %>)]
                           [JsonPropertyName("containerPort")]
                           public int ContainerPort { get; set; } = <% DefaultContainerPort %>;
                       <%- end %>
                       }

                       /// <summary>
                       /// Defines the observed state of <see cref="<% resource.kind %>"/>.
                       /// </summary>
                       public sealed partial class <% resource.kind %>Status
                       {
                           /// <summary>
                           /// Represents the latest observations of the <% resource.kind %>'s current state.
                           /// </summary>
                           [JsonPropertyName("conditions")]
                           public List<V1Condition> Conditions { get; set; } = [];
                       }

                       /// <summary>
                       /// <% resource.kind %> is the Schema for the <% resource.plural %> API.
                       /// </summary>
                       <%- if SkipApplyConfig %>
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
        variables["DefaultContainerPort"] = DefaultContainerPort;
        variables["HasExplicitPort"] = HasExplicitPort;
        variables["RootNamespace"] = RootNamespace;
        variables["ApiNamespace"] = ApiNamespace;
        variables["QualifiedGroup"] = QualifiedGroup;
        variables["ResourceScopeName"] = ResourceScopeName;
    }
}

/// <summary>
/// Scaffolds <c>config/samples/[&lt;group&gt;_]&lt;version&gt;_&lt;kind&gt;.yaml</c> with valid concrete
/// <c>spec</c> fields (<c>size: 1</c> and optional <c>containerPort</c>) matching upstream deploy-image/v1alpha1.
/// </summary>
public sealed class DeployImageCrdSampleTemplate : TemplateBase
{
    public bool Force { get; init; }

    public int? ImageContainerPort { get; set; }

    public bool HasExplicitPort => ImageContainerPort.HasValue;

    public int ContainerPortValue => ImageContainerPort ?? 0;

    public string QualifiedGroup => Resource?.Gvk.QualifiedGroup() ?? string.Empty;

    public string SampleName { get; set; } = string.Empty;

    public override void SetTemplateDefaults()
    {
        if (Resource is null)
        {
            throw new InvalidOperationException("Resource must be injected before rendering DeployImageCrdSampleTemplate.");
        }

        if (string.IsNullOrEmpty(Path))
        {
            Path = !string.IsNullOrEmpty(Resource.Group)
                ? "config/samples/%[group]_%[version]_%[kind].yaml"
                : "config/samples/%[version]_%[kind].yaml";
        }

        Path = Resource.ApplyPathTemplate(Path);

        if (string.IsNullOrEmpty(SampleName))
        {
            var rawName = $"{Resource.Kind.ToLowerInvariant()}-sample";
            SampleName = rawName.Length <= 63 ? rawName : rawName[..63].TrimEnd('-');
        }

        SetDelimiters("<%", "%>");
        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        TemplateBody = """
                       apiVersion: <% QualifiedGroup %>/<% resource.version %>
                       kind: <% resource.kind %>
                       metadata:
                         labels:
                           app.kubernetes.io/name: "<% ProjectName %>"
                           app.kubernetes.io/managed-by: kustomize
                         name: <% SampleName %>
                       spec:
                         # TODO(user): edit the following value to ensure the number
                         # of Pods/Instances your Operand must have on cluster
                         size: 1
                       <%- if HasExplicitPort %>
                         # TODO(user): edit the following value to ensure the container has the right port to be initialized
                         containerPort: <% ContainerPortValue %>
                       <%- end %>

                       """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["ImageContainerPort"] = ImageContainerPort;
        variables["HasExplicitPort"] = HasExplicitPort;
        variables["ContainerPortValue"] = ContainerPortValue;
        variables["QualifiedGroup"] = QualifiedGroup;
        variables["SampleName"] = SampleName;
    }
}

/// <summary>
/// Scaffolds a production-style Deployment-managing reconciler for the deploy-image plugin.
/// </summary>
public sealed class DeployImageControllerTemplate : TemplateBase
{
    public bool Force { get; set; }

    public string Image { get; set; } = string.Empty;

    public string ImageEnvironmentVariable { get; init; } = string.Empty;

    internal static string GetImageEnvironmentVariable(Resource resource, bool grouped)
    {
        var prefix = grouped && resource.Group.Length != 0
            ? resource.Group.Replace('-', '_').Replace('.', '_') + "_" : string.Empty;
        return $"{prefix}{resource.Kind}_IMAGE".ToUpperInvariant();
    }

    public string ImageContainerCommand { get; set; } = string.Empty;

    public int? ImageContainerPort { get; set; }

    public long? RunAsUser { get; set; }

    public string RootNamespace { get; set; } = string.Empty;

    public string ApiNamespace { get; set; } = string.Empty;

    public string ControllerNamespace { get; set; } = string.Empty;

    public string ReconcilerName { get; set; } = string.Empty;

    public string RuntimeControllerName { get; set; } = string.Empty;

    public string QualifiedGroup { get; set; } = string.Empty;

    public string KindLower { get; set; } = string.Empty;

    public string ContainerName { get; set; } = string.Empty;

    public bool HasCommand { get; set; }

    public string CommandArrayLiteral { get; set; } = string.Empty;

    public bool HasPort { get; set; }

    public bool HasRunAsUser { get; set; }

    public string RunAsUserLiteral { get; set; } = string.Empty;

    public string RbacNamespaceClause { get; set; } = string.Empty;

    public override void SetTemplateDefaults()
    {
        if (Resource is null)
        {
            throw new InvalidOperationException("Resource must be injected before rendering DeployImageControllerTemplate.");
        }

        if (string.IsNullOrEmpty(RootNamespace))
        {
            RootNamespace = CSharpNaming.GetRootNamespace(ProjectName, Repository);
        }

        if (string.IsNullOrEmpty(ApiNamespace))
        {
            ApiNamespace = !string.IsNullOrEmpty(Resource.Path)
                ? Resource.Path
                : CSharpNaming.GetApiNamespace(RootNamespace, Resource, MultiGroup);
        }

        ControllerNamespace = CSharpNaming.GetControllerNamespace(RootNamespace, Resource, MultiGroup);
        ReconcilerName = ResourceControllers.NormalizeReconcilerName(null, Resource.Kind);
        RuntimeControllerName = ResourceControllers.GetControllerName(null, Resource.Kind, Resource.Group, MultiGroup);
        QualifiedGroup = Resource.Gvk.QualifiedGroup();
        KindLower = Resource.Kind.ToLowerInvariant();
        ContainerName = TruncateDnsLabel(KindLower, 63, "operand");
        RbacNamespaceClause = Namespaced ? $", Namespace = \"{ProjectName}-system\"" : string.Empty;

        var commandParts = SplitCommand(ImageContainerCommand);
        HasCommand = commandParts.Count > 0;
        CommandArrayLiteral = string.Join(", ", commandParts.Select(p => $"\"{EscapeCSharpString(p)}\""));

        HasPort = ImageContainerPort.HasValue;
        HasRunAsUser = RunAsUser.HasValue;
        RunAsUserLiteral = RunAsUser.HasValue
            ? RunAsUser.Value.ToString(CultureInfo.InvariantCulture) + "L"
            : string.Empty;

        if (string.IsNullOrEmpty(Path))
        {
            Path = $"{CSharpNaming.GetControllerDirectory(Resource, MultiGroup)}/{ReconcilerName}.cs";
        }

        SetDelimiters("<%", "%>");
        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        TemplateBody = """
                       <%- if !is_empty Boilerplate -%><% Boilerplate %>

                       <%- end -%>
                       using System.Text;
                       using ControllerRuntime;
                       using ControllerRuntime.Client;
                       using ControllerRuntime.Manager;
                       using ControllerRuntime.Reconcile;
                       using ControllerRuntime.Recorder;
                       using KubeMachinery.Serialization;
                       using k8s.Models;
                       using KubeMachinery.Annotations;
                       using KubeMachinery.Meta;
                       using KubeMachinery.Schema;
                       using KubeMachinery.Validation;
                       using Microsoft.Extensions.Logging;
                       using Microsoft.Extensions.Logging.Abstractions;

                       namespace <% ControllerNamespace %>;

                       using <% resource.kind %> = <% ApiType %>;

                       /// <summary>
                       /// Reconciles <see cref="<% resource.kind %>"/> objects by managing an owned <see cref="V1Deployment"/>.
                       /// </summary>
                       [KubebuilderRbac(Groups = ["<% QualifiedGroup %>"], Resources = ["<% resource.plural %>"], Verbs = ["get", "list", "watch", "create", "update", "patch", "delete"]<% RbacNamespaceClause %>)]
                       [KubebuilderRbac(Groups = ["<% QualifiedGroup %>"], Resources = ["<% resource.plural %>/status"], Verbs = ["get", "update", "patch"]<% RbacNamespaceClause %>)]
                       [KubebuilderRbac(Groups = ["<% QualifiedGroup %>"], Resources = ["<% resource.plural %>/finalizers"], Verbs = ["update"]<% RbacNamespaceClause %>)]
                       [KubebuilderRbac(Groups = ["apps"], Resources = ["deployments"], Verbs = ["get", "list", "watch", "create", "update", "patch", "delete"]<% RbacNamespaceClause %>)]
                       [KubebuilderRbac(Groups = [""], Resources = ["events"], Verbs = ["create", "patch"]<% RbacNamespaceClause %>)]
                       [KubebuilderRbac(Groups = [""], Resources = ["pods"], Verbs = ["get", "list", "watch"]<% RbacNamespaceClause %>)]
                       public sealed class <% ReconcilerName %> : IReconciler
                       {
                           public const string FinalizerName = "<% QualifiedGroup %>/finalizer";
                           public const string ImageEnvVar = "<% ImageEnvironmentVariable %>";
                           public const string TypeAvailable = "Available";
                           public const string TypeProgressing = "Progressing";
                           public const string TypeDegraded = "Degraded";

                           private readonly IKubeClient _client;
                           private readonly Scheme _scheme;
                           private readonly ILogger<<% ReconcilerName %>> _logger;
                           private readonly Func<string, string?> _getEnvironmentVariable;
                           private IEventRecorder? _recorder;

                           public <% ReconcilerName %>(
                               IKubeClient client,
                               Scheme scheme,
                               ILogger<<% ReconcilerName %>>? logger = null,
                               IEventRecorder? recorder = null,
                               Func<string, string?>? getEnvironmentVariable = null)
                           {
                               _client = client ?? throw new ArgumentNullException(nameof(client));
                               _scheme = scheme ?? throw new ArgumentNullException(nameof(scheme));
                               _logger = logger ?? NullLogger<<% ReconcilerName %>>.Instance;
                               _recorder = recorder;
                               _getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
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

                               // Handle deletion and finalizer cleanup before initializing status conditions.
                               if (resource.Metadata?.DeletionTimestamp is not null)
                               {
                                   if (FinalizerHelper.ContainsFinalizer(resource, FinalizerName))
                                   {
                                       _logger.LogInformation("Performing finalizer cleanup for <% resource.kind %> {Key}", request.NamespacedName);
                                       _recorder?.Event(resource, EventType.Normal, "Deleting", $"Finalizing <% resource.kind %> {resource.Metadata.Name}");

                                       FinalizerHelper.RemoveFinalizer(resource, FinalizerName);
                                       await _client.UpdateAsync(resource, cancellationToken: cancellationToken).ConfigureAwait(false);
                                   }

                                   return ReconcileResult.Empty;
                               }

                               // Initialize status conditions to Unknown the first time this resource is seen.
                               resource.Status ??= new <% ApiType %>Status();
                               resource.Status.Conditions ??= [];
                               if (resource.Status.Conditions.Count == 0)
                               {
                                   foreach (var conditionType in new[] { TypeAvailable, TypeProgressing, TypeDegraded })
                                   {
                                       StatusConditions.SetStatusCondition(resource.Status.Conditions, new V1Condition
                                       {
                                           Type = conditionType,
                                           Status = "Unknown",
                                           Reason = "Reconciling",
                                           Message = "Starting reconciliation",
                                           ObservedGeneration = resource.Metadata?.Generation
                                       });
                                   }

                                   await _client.Status().UpdateAsync(resource, cancellationToken: cancellationToken).ConfigureAwait(false);
                                   resource = await _client.GetAsync<<% resource.kind %>>(request.NamespacedName, cancellationToken).ConfigureAwait(false);
                                   resource.Status ??= new <% ApiType %>Status();
                                   resource.Status.Conditions ??= [];
                               }

                               // Ensure finalizer is attached so cleanup runs before deletion.
                               if (!FinalizerHelper.ContainsFinalizer(resource, FinalizerName))
                               {
                                   FinalizerHelper.AddFinalizer(resource, FinalizerName);
                                   await _client.UpdateAsync(resource, cancellationToken: cancellationToken).ConfigureAwait(false);
                               }

                               var conditions = resource.Status.Conditions;
                               var resolvedImage = _getEnvironmentVariable(ImageEnvVar)?.Trim();
                               if (string.IsNullOrWhiteSpace(resolvedImage))
                               {
                                   var message = $"Operand image is not configured: environment variable '{ImageEnvVar}' is missing or empty.";
                                   _logger.LogError("{Message}", message);
                                   _recorder?.Event(resource, EventType.Warning, "ImageNotFound", message);

                                   var imgChanged = StatusConditions.SetStatusCondition(conditions, new V1Condition
                                   {
                                       Type = TypeAvailable,
                                       Status = "False",
                                       Reason = "ImageNotFound",
                                       Message = message,
                                       ObservedGeneration = resource.Metadata?.Generation
                                   });
                                   imgChanged |= StatusConditions.SetStatusCondition(conditions, new V1Condition
                                   {
                                       Type = TypeProgressing,
                                       Status = "False",
                                       Reason = "ImageNotFound",
                                       Message = message,
                                       ObservedGeneration = resource.Metadata?.Generation
                                   });
                                   imgChanged |= StatusConditions.SetStatusCondition(conditions, new V1Condition
                                   {
                                       Type = TypeDegraded,
                                       Status = "True",
                                       Reason = "ImageNotFound",
                                       Message = message,
                                       ObservedGeneration = resource.Metadata?.Generation
                                   });
                                   if (imgChanged)
                                   {
                                       await _client.Status().UpdateAsync(resource, cancellationToken: cancellationToken).ConfigureAwait(false);
                                   }

                                   throw new InvalidOperationException(message);
                               }

                               var workload = BuildDeployment(resource, resolvedImage);
                               // Check whether the Deployment exists; create if missing.
                               var targetNamespace = string.IsNullOrEmpty(resource.Metadata?.NamespaceProperty)
                                   ? "default"
                                   : resource.Metadata.NamespaceProperty;
                               var deploymentKey = new NamespacedName(targetNamespace, resource.Metadata!.Name);
                               V1Deployment? found = null;
                               try
                               {
                                   found = await _client.GetAsync<V1Deployment>(deploymentKey, cancellationToken).ConfigureAwait(false);
                               }
                               catch (Exception ex) when (KubeErrorHelper.IsNotFound(ex))
                               {
                                   _logger.LogInformation("Creating Deployment {Key} for <% resource.kind %>", deploymentKey);
                                   await _client.CreateAsync(workload, cancellationToken: cancellationToken).ConfigureAwait(false);

                                   SetDeploymentConditions(resource, workload, specChanged: true);
                                   await _client.Status().UpdateAsync(resource, cancellationToken: cancellationToken).ConfigureAwait(false);
                                   return ReconcileResult.RequeueNow();
                               }

                               if (!OwnerReferenceHelper.IsControlledBy(found, resource))
                               {
                                   var message = $"Deployment {deploymentKey} is not controlled by {resource.Metadata.Name}";
                                   _logger.LogError("{Message}", message);
                                   _recorder?.Event(resource, EventType.Warning, "DeploymentCollision", message);
                                   var changed = StatusConditions.SetStatusCondition(conditions, new V1Condition
                                   {
                                       Type = TypeDegraded,
                                       Status = "True",
                                       Reason = "DeploymentCollision",
                                       Message = message,
                                       ObservedGeneration = resource.Metadata.Generation
                                   });
                                   changed |= StatusConditions.SetStatusCondition(conditions, new V1Condition
                                   {
                                       Type = TypeAvailable,
                                       Status = "False",
                                       Reason = "DeploymentCollision",
                                       Message = message,
                                       ObservedGeneration = resource.Metadata.Generation
                                   });
                                   changed |= StatusConditions.SetStatusCondition(conditions, new V1Condition
                                   {
                                       Type = TypeProgressing,
                                       Status = "False",
                                       Reason = "DeploymentCollision",
                                       Message = message,
                                       ObservedGeneration = resource.Metadata.Generation
                                   });
                                   if (changed)
                                   {
                                       await _client.Status().UpdateAsync(resource, cancellationToken: cancellationToken).ConfigureAwait(false);
                                   }
                                   throw new InvalidOperationException(message);
                               }

                               var updatedWorkload = ApplyWorkload(found, workload);
                               if (updatedWorkload)
                               {
                                   await _client.UpdateAsync(found, cancellationToken: cancellationToken).ConfigureAwait(false);
                               }

                               if (SetDeploymentConditions(resource, found, updatedWorkload))
                               {
                                   await _client.Status().UpdateAsync(resource, cancellationToken: cancellationToken).ConfigureAwait(false);
                               }

                               return ReconcileResult.Empty;
                           }

                           private static bool SetDeploymentConditions(<% resource.kind %> resource, V1Deployment found, bool specChanged)
                           {
                               var conditions = resource.Status!.Conditions;
                               var generationObserved = !specChanged &&
                                   (found.Status?.ObservedGeneration ?? 0) >= (found.Metadata.Generation ?? 0);
                               var replicaFailure = generationObserved
                                   ? found.Status?.Conditions?.FirstOrDefault(c =>
                                       string.Equals(c.Type, "ReplicaFailure", StringComparison.Ordinal) &&
                                       string.Equals(c.Status, "True", StringComparison.Ordinal))
                                   : null;
                               // Availability includes old replicas and is independent of the current rollout.
                               var availability = found.Status?.Conditions?.FirstOrDefault(c => c.Type == "Available")?.Status;
                               var statusChanged = StatusConditions.SetStatusCondition(conditions, new V1Condition
                               {
                                   Type = TypeAvailable,
                                   Status = availability is "True" or "False" ? availability : "Unknown",
                                   Reason = availability switch
                                   {
                                       "True" => "DeploymentAvailable",
                                       "False" => "DeploymentUnavailable",
                                       _ => "Reconciling"
                                   },
                                   Message = $"Deployment {found.Metadata.Name} has {found.Status?.AvailableReplicas ?? 0} available replicas",
                                   ObservedGeneration = resource.Metadata.Generation
                               });

                               // The Deployment controller retains the previous success during some rollbacks.
                               // Only trust NewReplicaSetAvailable after all desired replicas have been updated.
                               var progress = generationObserved
                                   ? found.Status?.Conditions?.FirstOrDefault(c => c.Type == "Progressing" &&
                                       (c.Reason != "NewReplicaSetAvailable" || found.Spec.Replicas is null ||
                                        (found.Status.UpdatedReplicas ?? 0) >= found.Spec.Replicas))
                                   : null;
                               statusChanged |= StatusConditions.SetStatusCondition(conditions, new V1Condition
                               {
                                   Type = TypeProgressing,
                                   Status = progress?.Status ?? "Unknown",
                                   Reason = !generationObserved ? "DeploymentNotObserved"
                                       : progress?.Reason is { Length: > 0 } reason ? reason : "Reconciling",
                                   Message = progress is not null ? $"Deployment {found.Metadata.Name}: {progress.Message}"
                                       : !generationObserved ? $"Waiting for Deployment {found.Metadata.Name} to observe the latest spec"
                                       : $"Waiting for Deployment {found.Metadata.Name} to report its progress",
                                   ObservedGeneration = resource.Metadata.Generation
                               });
                               statusChanged |= StatusConditions.SetStatusCondition(conditions, replicaFailure is not null
                                   ? new V1Condition
                                   {
                                       Type = TypeDegraded,
                                       Status = "True",
                                       Reason = "DeploymentReplicaFailure",
                                       Message = $"Deployment {found.Metadata.Name} cannot create its Pods: {replicaFailure.Message}",
                                       ObservedGeneration = resource.Metadata.Generation
                                   }
                                   : new V1Condition
                                   {
                                       Type = TypeDegraded,
                                       Status = "False",
                                       Reason = "Reconciled",
                                       Message = "The <% resource.kind %> was reconciled",
                                       ObservedGeneration = resource.Metadata.Generation
                                   });
                               return statusChanged;
                           }

                           private static bool ApplyWorkload(V1Deployment found, V1Deployment desired)
                           {
                               // Preserve server defaults, immutable selector, sidecars and fields outside this controller's ownership.
                               var before = KubeJsonSerializer.Serialize(found);
                               found.Spec.Replicas = desired.Spec.Replicas;

                               found.Spec.Template.Metadata ??= new V1ObjectMeta();
                               found.Spec.Template.Metadata.Labels ??= new Dictionary<string, string>(StringComparer.Ordinal);
                               found.Spec.Template.Metadata.Labels.Remove("app.kubernetes.io/version");
                               if (desired.Spec.Template.Metadata?.Labels is not null)
                               {
                                   foreach (var (key, value) in desired.Spec.Template.Metadata.Labels)
                                   {
                                       found.Spec.Template.Metadata.Labels[key] = value;
                                   }
                               }

                               var pod = found.Spec.Template.Spec;
                               var target = desired.Spec.Template.Spec;
                               pod.SecurityContext = target.SecurityContext;
                               var container = target.Containers[0];
                               var current = pod.Containers.FirstOrDefault(c => c.Name == container.Name);
                               if (current is null)
                               {
                                   pod.Containers.Add(container);
                               }
                               else
                               {
                                   current.Image = container.Image;
                                   current.Command = container.Command;
                                   current.Ports = container.Ports;
                                   current.SecurityContext = container.SecurityContext;
                               }

                               return before != KubeJsonSerializer.Serialize(found);
                           }

                           public V1Deployment BuildDeployment(<% resource.kind %> resource, string image)
                           {
                               ArgumentNullException.ThrowIfNull(resource);
                               var metadata = resource.Metadata
                                   ?? throw new ArgumentException("<% resource.kind %> metadata is required.", nameof(resource));
                               var resourceName = metadata.Name
                                   ?? throw new ArgumentException("<% resource.kind %> metadata.name is required.", nameof(resource));

                               var selectorLabels = SelectorLabelsFor(resourceName);
                               var podLabels = PodLabelsFor(resourceName, image);

                               var container = new V1Container
                               {
                                   Name = "<% ContainerName %>",
                                   Image = image,
                                   ImagePullPolicy = "IfNotPresent",
                       <%- if HasCommand %>
                                   Command = [<% CommandArrayLiteral %>],
                       <%- end -%>
                       <%- if HasPort %>
                                   Ports =
                                   [
                                       new V1ContainerPort
                                       {
                                           ContainerPort = resource.Spec.ContainerPort,
                                           Name = "<% PortName %>",
                                           Protocol = "TCP"
                                       }
                                   ],
                       <%- end %>
                                   SecurityContext = new V1SecurityContext
                                   {
                                       AllowPrivilegeEscalation = false,
                                       RunAsNonRoot = true,
                       <%- if HasRunAsUser %>
                                       RunAsUser = <% RunAsUserLiteral %>,
                       <%- end %>
                                       Capabilities = new V1Capabilities { Drop = ["ALL"] }
                                   }
                               };

                               var targetNamespace = string.IsNullOrEmpty(metadata.NamespaceProperty)
                                   ? "default"
                                   : metadata.NamespaceProperty;

                               var deployment = new V1Deployment
                               {
                                   ApiVersion = "apps/v1",
                                   Kind = "Deployment",
                                   Metadata = new V1ObjectMeta
                                   {
                                       Name = resourceName,
                                       NamespaceProperty = targetNamespace
                                   },
                                   Spec = new V1DeploymentSpec
                                   {
                                       Replicas = resource.Spec.Size,
                                       // Keep selector labels minimal and immutable across upgrades.
                                       Selector = new V1LabelSelector { MatchLabels = selectorLabels },
                                       Template = new V1PodTemplateSpec
                                       {
                                           Metadata = new V1ObjectMeta { Labels = podLabels },
                                           Spec = new V1PodSpec
                                           {
                                               SecurityContext = new V1PodSecurityContext
                                               {
                                                   RunAsNonRoot = true,
                                                   SeccompProfile = new V1SeccompProfile { Type = "RuntimeDefault" }
                                               },
                                               Containers = [container]
                                           }
                                       }
                                   }
                               };

                               ControllerUtil.SetControllerReference(resource, deployment, _scheme);
                               return deployment;
                           }

                           /// <summary>
                           /// Returns minimal immutable selector labels (<c>app.kubernetes.io/name</c> and
                           /// <c>app.kubernetes.io/instance</c>) safe to use in <c>Deployment.Spec.Selector.MatchLabels</c>.
                           /// </summary>
                           public static Dictionary<string, string> SelectorLabelsFor(string resourceName) =>
                               new(StringComparer.Ordinal)
                               {
                                   ["app.kubernetes.io/name"] = SanitizeLabelValue("<% ProjectName %>"),
                                   ["app.kubernetes.io/instance"] = FormatInstanceLabel(resourceName)
                               };

                           /// <summary>
                           /// Returns Pod template labels (strict superset of <see cref="SelectorLabelsFor"/>) including
                           /// <c>app.kubernetes.io/managed-by</c> and optional <c>app.kubernetes.io/version</c>.
                           /// </summary>
                           public static Dictionary<string, string> PodLabelsFor(string resourceName, string image)
                           {
                               var labels = SelectorLabelsFor(resourceName);
                               labels["app.kubernetes.io/managed-by"] = SanitizeLabelValue("<% ReconcilerName %>");
                               if (TryExtractVersionLabel(image, out var version))
                               {
                                   labels["app.kubernetes.io/version"] = version;
                               }

                               return labels;
                           }

                           public static string FormatInstanceLabel(string resourceName)
                           {
                               var raw = resourceName ?? string.Empty;
                               if (raw.Length <= KubeValidation.LabelValueMaxLength && KubeValidation.IsValidLabelValue(raw).Count == 0)
                               {
                                   return raw;
                               }

                               var hash = ComputeFnv1a32(raw);
                               var prefix = SanitizeLabelValue(raw, maxLength: 54);
                               if (string.IsNullOrEmpty(prefix))
                               {
                                   prefix = "instance";
                               }

                               return $"{prefix}_{hash:x8}";
                           }

                           public static string SanitizeLabelValue(string value, int maxLength = KubeValidation.LabelValueMaxLength)
                           {
                               if (string.IsNullOrEmpty(value))
                               {
                                   return string.Empty;
                               }

                               var sb = new StringBuilder(Math.Min(value.Length, maxLength));
                               foreach (var ch in value)
                               {
                                   if (char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.')
                                   {
                                       sb.Append(ch);
                                   }
                                   else
                                   {
                                       sb.Append('-');
                                   }
                               }

                               var cleaned = sb.ToString();
                               if (cleaned.Length > maxLength)
                               {
                                   cleaned = cleaned[..maxLength];
                               }

                               return cleaned.Trim('-', '_', '.');
                           }

                           private static bool TryExtractVersionLabel(string image, out string version)
                           {
                               version = string.Empty;
                               if (string.IsNullOrWhiteSpace(image))
                               {
                                   return false;
                               }

                               var withoutDigest = image;
                               var atIdx = image.LastIndexOf('@');
                               if (atIdx >= 0)
                               {
                                   withoutDigest = image[..atIdx];
                               }

                               var slashIdx = withoutDigest.LastIndexOf('/');
                               var namePart = slashIdx >= 0 ? withoutDigest[(slashIdx + 1)..] : withoutDigest;
                               var colonIdx = namePart.LastIndexOf(':');
                               if (colonIdx < 0 || colonIdx + 1 >= namePart.Length)
                               {
                                   return false;
                               }

                               var tag = namePart[(colonIdx + 1)..];
                               if (tag.Length > KubeValidation.LabelValueMaxLength || KubeValidation.IsValidLabelValue(tag).Count > 0)
                               {
                                   return false;
                               }

                               version = tag;
                               return true;
                           }

                           private static uint ComputeFnv1a32(string input)
                           {
                               const uint offsetBasis = 2166136261u;
                               const uint prime = 16777619u;
                               var hash = offsetBasis;
                               foreach (var b in Encoding.UTF8.GetBytes(input))
                               {
                                   hash ^= b;
                                   hash *= prime;
                               }

                               return hash;
                           }

                           public void SetupWithManager(IManager mgr)
                           {
                               ArgumentNullException.ThrowIfNull(mgr);
                               _recorder ??= mgr.GetEventRecorderFor("<% KindLower %>-controller");

                               Ctrl.NewControllerManagedBy(mgr)
                                   .For<<% resource.kind %>>()
                                   .Owns<V1Deployment>()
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
        variables["Image"] = Image;
        variables["PortName"] = TruncateDnsLabel(KindLower, 15, "port");
        variables["ContainerName"] = ContainerName;
        variables["ImageEnvironmentVariable"] = string.IsNullOrEmpty(ImageEnvironmentVariable)
            ? GetImageEnvironmentVariable(Resource!, MultiGroup) : ImageEnvironmentVariable;
        variables["ImageContainerCommand"] = ImageContainerCommand;
        variables["ImageContainerPort"] = ImageContainerPort;
        variables["RunAsUser"] = RunAsUser;
        variables["RootNamespace"] = RootNamespace;
        variables["ApiType"] = CSharpNaming.ApiType(Resource!, ApiNamespace);
        variables["ControllerNamespace"] = ControllerNamespace;
        variables["ReconcilerName"] = ReconcilerName;
        variables["RuntimeControllerName"] = RuntimeControllerName;
        variables["QualifiedGroup"] = QualifiedGroup;
        variables["KindLower"] = KindLower;
        variables["HasCommand"] = HasCommand;
        variables["CommandArrayLiteral"] = CommandArrayLiteral;
        variables["HasPort"] = HasPort;
        variables["HasRunAsUser"] = HasRunAsUser;
        variables["RunAsUserLiteral"] = RunAsUserLiteral;
        variables["RbacNamespaceClause"] = RbacNamespaceClause;
    }

    internal static string TruncateDnsLabel(string value, int maxLength, string fallback)
    {
        var sb = new StringBuilder(Math.Min(value.Length, maxLength));
        foreach (var ch in value.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch == '-')
            {
                sb.Append(ch);
            }
            else
            {
                sb.Append('-');
            }
        }

        var cleaned = sb.ToString();
        if (cleaned.Length > maxLength)
        {
            cleaned = cleaned[..maxLength];
        }

        cleaned = cleaned.Trim('-');
        return string.IsNullOrEmpty(cleaned) ? fallback : cleaned;
    }

    internal static List<string> SplitCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return [];
        }

        return command
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static s => !string.IsNullOrEmpty(s))
            .ToList();
    }

    private static string EscapeCSharpString(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(ch); break;
            }
        }

        return sb.ToString();
    }
}

/// <summary>
/// Scaffolds runnable xUnit tests verifying Deployment creation, scaling, status conditions,
/// missing image handling, 63-char DNS labels, and finalizer cleanup using <c>FakeClientBuilder</c>.
/// </summary>
public sealed class DeployImageControllerTestTemplate : TemplateBase
{
    public bool Force { get; set; }

    public string Image { get; set; } = string.Empty;

    public int? ImageContainerPort { get; set; }

    public bool HasPort => ImageContainerPort.HasValue;

    public string RootNamespace { get; set; } = string.Empty;

    public string ApiNamespace { get; set; } = string.Empty;

    public string ControllerNamespace { get; set; } = string.Empty;

    public string TestNamespace { get; set; } = string.Empty;

    public string ReconcilerName { get; set; } = string.Empty;

    public int DefaultContainerPort { get; set; } = 80;

    public override void SetTemplateDefaults()
    {
        if (Resource is null)
        {
            throw new InvalidOperationException("Resource must be injected before rendering DeployImageControllerTestTemplate.");
        }

        if (string.IsNullOrEmpty(RootNamespace))
        {
            RootNamespace = CSharpNaming.GetRootNamespace(ProjectName, Repository);
        }

        if (string.IsNullOrEmpty(ApiNamespace))
        {
            ApiNamespace = !string.IsNullOrEmpty(Resource.Path)
                ? Resource.Path
                : CSharpNaming.GetApiNamespace(RootNamespace, Resource, MultiGroup);
        }

        ControllerNamespace = CSharpNaming.GetControllerNamespace(RootNamespace, Resource, MultiGroup);
        TestNamespace = CSharpNaming.GetControllerTestNamespace(RootNamespace, Resource, MultiGroup);
        ReconcilerName = ResourceControllers.NormalizeReconcilerName(null, Resource.Kind);
        DefaultContainerPort = ImageContainerPort ?? 80;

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
                       using ControllerRuntime.Recorder;
                       using k8s.Models;
                       using KubeMachinery.Meta;
                       using KubeMachinery.Schema;
                       using KubeMachinery.Validation;
                       using <% ControllerNamespace %>;
                       using Xunit;

                       namespace <% TestNamespace %>;

                       using <% resource.kind %> = <% ApiType %>;

                       public sealed class <% ReconcilerName %>Tests
                       {
                           private const string TestImage = "<% Image %>";

                           private static string? GetImage(string name) =>
                               name == <% ReconcilerName %>.ImageEnvVar ? TestImage : null;

                           [Fact]
                           public async Task ReconcileAsync_UnrelatedDeployment_IsNeverModified()
                           {
                               var scheme = Scheme.CreateDefault();
                               global::<% ApiNamespace %>.GroupVersionInfo.AddToScheme(scheme);
                               var key = new NamespacedName("default", "collision");
                               var resource = new <% resource.kind %>
                               {
                                   Metadata = new() { Name = key.Name, NamespaceProperty = key.Namespace, Uid = "owner" }
                               };
                               var client = new FakeClientBuilder()
                                   .WithScheme(scheme)
                                   .WithStatusSubresource<<% resource.kind %>>()
                                   .WithObjects(resource)
                                   .Build();
                               var recorder = new FakeEventRecorder();
                               var reconciler = new <% ReconcilerName %>(client, scheme, recorder: recorder, getEnvironmentVariable: GetImage);
                               var other = reconciler.BuildDeployment(resource, TestImage);
                               other.Metadata.OwnerReferences = [];
                               other.Spec.Replicas = 7;
                               await client.CreateAsync(other);

                               await Assert.ThrowsAsync<InvalidOperationException>(() => reconciler.ReconcileAsync(new ReconcileRequest(key)));
                               var unchanged = await client.GetAsync<V1Deployment>(key);
                               Assert.Equal(7, unchanged.Spec.Replicas);
                               Assert.False(OwnerReferenceHelper.IsControlledBy(unchanged, resource));
                               var updated = await client.GetAsync<<% resource.kind %>>(key);
                               var degraded = StatusConditions.FindStatusCondition(updated.Status!.Conditions, <% ReconcilerName %>.TypeDegraded);
                               Assert.Equal("True", degraded?.Status);
                               Assert.Equal("DeploymentCollision", degraded?.Reason);
                               Assert.Contains(recorder.Events, e => e.EventType == EventType.Warning && e.Reason == "DeploymentCollision");
                           }

                           [Theory]
                           [InlineData(null)]
                           [InlineData("")]
                           public async Task ReconcileAsync_MissingImage_SetsDegradedAndRecordsWarningWithoutCreatingDeployment(string? value)
                           {
                               var scheme = Scheme.CreateDefault();
                               global::<% ApiNamespace %>.GroupVersionInfo.AddToScheme(scheme);
                               var key = new NamespacedName("default", "missing-image-sample");
                               var resource = new <% resource.kind %>
                               {
                                   Metadata = new V1ObjectMeta { Name = key.Name, NamespaceProperty = key.Namespace, Uid = "uid-missing-img" }
                               };
                               var client = new FakeClientBuilder()
                                   .WithScheme(scheme)
                                   .WithStatusSubresource<<% resource.kind %>>()
                                   .WithObjects(resource)
                                   .Build();
                               var recorder = new FakeEventRecorder();
                               var original = Environment.GetEnvironmentVariable(<% ReconcilerName %>.ImageEnvVar);
                               try
                               {
                                   Environment.SetEnvironmentVariable(<% ReconcilerName %>.ImageEnvVar, null);
                                   var reconciler = value is null
                                       ? new <% ReconcilerName %>(client, scheme, recorder: recorder)
                                       : new <% ReconcilerName %>(client, scheme, recorder: recorder, getEnvironmentVariable: _ => value);
                                   await Assert.ThrowsAsync<InvalidOperationException>(() => reconciler.ReconcileAsync(new ReconcileRequest(key)));
                               }
                               finally
                               {
                                   Environment.SetEnvironmentVariable(<% ReconcilerName %>.ImageEnvVar, original);
                               }

                               var updated = await client.GetAsync<<% resource.kind %>>(key);
                               Assert.True(StatusConditions.IsStatusConditionFalse(updated.Status!.Conditions, <% ReconcilerName %>.TypeAvailable));
                               Assert.True(StatusConditions.IsStatusConditionFalse(updated.Status.Conditions, <% ReconcilerName %>.TypeProgressing));
                               Assert.True(StatusConditions.IsStatusConditionTrue(updated.Status.Conditions, <% ReconcilerName %>.TypeDegraded));
                               foreach (var type in new[] { <% ReconcilerName %>.TypeAvailable, <% ReconcilerName %>.TypeProgressing, <% ReconcilerName %>.TypeDegraded })
                                   Assert.Equal("ImageNotFound", StatusConditions.FindStatusCondition(updated.Status.Conditions, type)?.Reason);
                               Assert.Contains(recorder.Events, e => e.EventType == EventType.Warning && e.Reason == "ImageNotFound");

                               var ex = await Assert.ThrowsAsync<KubeApiException>(() => client.GetAsync<V1Deployment>(key));
                               Assert.True(KubeErrorHelper.IsNotFound(ex));
                           }

                           [Fact]
                           public void BuildDeployment_UsesMinimalImmutableSelectorAndTruncatesLongLabelsTo63Chars()
                           {
                               var scheme = Scheme.CreateDefault();
                               global::<% ApiNamespace %>.GroupVersionInfo.AddToScheme(scheme);
                               var longName = "very-long-custom-resource-name-that-exceeds-sixty-three-characters-limit-xyz";
                               var resource = new <% resource.kind %>
                               {
                                   Metadata = new V1ObjectMeta { Name = longName, NamespaceProperty = "default", Uid = "uid-long" }
                               };
                               var client = new FakeClientBuilder().WithScheme(scheme).Build();
                               var reconciler = new <% ReconcilerName %>(client, scheme);

                               var deployment = reconciler.BuildDeployment(resource, TestImage);
                               var matchLabels = deployment.Spec.Selector.MatchLabels;
                               var podLabels = deployment.Spec.Template.Metadata.Labels;

                               Assert.Equal(2, matchLabels.Count);
                               Assert.True(matchLabels.ContainsKey("app.kubernetes.io/name"));
                               Assert.True(matchLabels.ContainsKey("app.kubernetes.io/instance"));
                               Assert.False(matchLabels.ContainsKey("app.kubernetes.io/managed-by"));
                               Assert.False(matchLabels.ContainsKey("app.kubernetes.io/version"));
                               Assert.True(podLabels.ContainsKey("app.kubernetes.io/managed-by"));

                               foreach (var kv in matchLabels)
                               {
                                   Assert.True(kv.Value.Length <= KubeValidation.LabelValueMaxLength);
                                   Assert.Empty(KubeValidation.IsValidLabelValue(kv.Value));
                                   Assert.Equal(kv.Value, podLabels[kv.Key]);
                               }

                               foreach (var kv in podLabels)
                               {
                                   Assert.True(kv.Value.Length <= KubeValidation.LabelValueMaxLength);
                                   Assert.Empty(KubeValidation.IsValidLabelValue(kv.Value));
                               }
                           }

                           [Theory]
                           [InlineData(0, 2, false, "False", "ProgressDeadlineExceeded", "Unknown", "DeploymentNotObserved")]
                           [InlineData(1, 2, false, "False", "ProgressDeadlineExceeded", "False", "ProgressDeadlineExceeded")]
                           [InlineData(1, 2, true, "Unknown", "DeploymentPaused", "Unknown", "DeploymentPaused")]
                           [InlineData(1, 2, false, "True", "ReplicaSetUpdated", "True", "ReplicaSetUpdated")]
                           [InlineData(1, 2, false, "True", "NewReplicaSetAvailable", "Unknown", "Reconciling")]
                           [InlineData(1, 4, false, "True", "NewReplicaSetAvailable", "True", "NewReplicaSetAvailable")]
                           [InlineData(1, 4, false, "True", "", "True", "Reconciling")]
                           public async Task ReconcileAsync_ReflectsDeploymentProgress(
                               long observed, int updated, bool paused, string status, string reason,
                               string expectedStatus, string expectedReason)
                           {
                               var scheme = Scheme.CreateDefault();
                               global::<% ApiNamespace %>.GroupVersionInfo.AddToScheme(scheme);
                               var key = new NamespacedName("default", "rolling");
                               var resource = new <% resource.kind %>
                               {
                                   Metadata = new() { Name = key.Name, NamespaceProperty = key.Namespace, Uid = "rolling" },
                                   Spec = new() { Size = 4 }
                               };
                               var client = new FakeClientBuilder().WithScheme(scheme)
                                   .WithStatusSubresource<<% resource.kind %>>()
                                   .WithStatusSubresource<V1Deployment>()
                                   .WithObjects(resource).Build();
                               var reconciler = new <% ReconcilerName %>(client, scheme, getEnvironmentVariable: GetImage);
                               var deployment = reconciler.BuildDeployment(resource, TestImage);
                               deployment.Spec.Paused = paused;
                               await client.CreateAsync(deployment);
                               Assert.Equal(1, deployment.Metadata.Generation);
                               deployment.Status = new()
                               {
                                   UpdatedReplicas = updated, Replicas = 4, AvailableReplicas = 4, ObservedGeneration = observed,
                                   Conditions =
                                   [
                                       new() { Type = "Available", Status = "True" },
                                       new() { Type = "Progressing", Status = status, Reason = reason, Message = "rollout" }
                                   ]
                               };
                               await client.Status().UpdateAsync(deployment);
                               await reconciler.ReconcileAsync(new ReconcileRequest(key));

                               var latest = await client.GetAsync<<% resource.kind %>>(key);
                               var conditions = latest.Status!.Conditions;
                               var progress = StatusConditions.FindStatusCondition(conditions, <% ReconcilerName %>.TypeProgressing);
                               Assert.Equal(expectedStatus, progress?.Status);
                               Assert.Equal(expectedReason, progress?.Reason);
                               Assert.Equal(paused, (await client.GetAsync<V1Deployment>(key)).Spec.Paused);
                               // Old replicas may remain available throughout a failed or paused rollout.
                               Assert.True(StatusConditions.IsStatusConditionTrue(conditions, <% ReconcilerName %>.TypeAvailable));
                           }

                           [Fact]
                           public async Task ReconcileAsync_CreatesDeployment_Scales_SetsConditions_AndFinalizes()
                           {
                               var scheme = Scheme.CreateDefault();
                               global::<% ApiNamespace %>.GroupVersionInfo.AddToScheme(scheme);

                               var key = new NamespacedName("default", "sample-operand");
                               var resource = new <% resource.kind %>
                               {
                                   Metadata = new V1ObjectMeta
                                   {
                                       Name = key.Name,
                                       NamespaceProperty = key.Namespace,
                                       Uid = "uid-sample-operand"
                                   },
                                   Spec = new <% ApiType %>Spec
                                   {
                                       Size = 2<% if HasPort %>,
                                       ContainerPort = <% DefaultContainerPort %><% end %>
                                   }
                               };

                               var client = new FakeClientBuilder()
                                   .WithScheme(scheme)
                                   .WithStatusSubresource<<% resource.kind %>>()
                                   .WithStatusSubresource<V1Deployment>()
                                   .WithObjects(resource)
                                   .Build();

                               var reconciler = new <% ReconcilerName %>(client, scheme, getEnvironmentVariable: GetImage);

                               // 1. Initial reconcile initializes conditions, adds finalizer, creates Deployment, and waits for the first observation.
                               var firstResult = await reconciler.ReconcileAsync(new ReconcileRequest(key));
                               Assert.True(firstResult.Requeue);

                               var deployment = await client.GetAsync<V1Deployment>(key);
                               Assert.Equal(2, deployment.Spec.Replicas);
                               Assert.Equal(TestImage, deployment.Spec.Template.Spec.Containers[0].Image);
                               Assert.True(OwnerReferenceHelper.IsControlledBy(deployment, resource));

                               var updatedCr = await client.GetAsync<<% resource.kind %>>(key);
                               Assert.True(FinalizerHelper.ContainsFinalizer(updatedCr, <% ReconcilerName %>.FinalizerName));
                               Assert.False(StatusConditions.IsStatusConditionTrue(updatedCr.Status!.Conditions, <% ReconcilerName %>.TypeAvailable));
                               var progress = StatusConditions.FindStatusCondition(updatedCr.Status.Conditions, <% ReconcilerName %>.TypeProgressing);
                               Assert.Equal("Unknown", progress?.Status);
                               Assert.Equal("DeploymentNotObserved", progress?.Reason);
                               Assert.True(StatusConditions.IsStatusConditionFalse(updatedCr.Status.Conditions, <% ReconcilerName %>.TypeDegraded));

                               // 2. Scaling Spec.Size updates the Deployment replicas.
                               var drifted = deployment.Spec.Template.Spec.Containers[0];
                               drifted.Image = "example.invalid/drift:latest";
                               drifted.Command = ["drift"];
                               drifted.SecurityContext = null;
                       <%- if HasPort %>
                               updatedCr.Spec.ContainerPort = 9000;
                       <%- end %>
                               await client.UpdateAsync(deployment);
                               updatedCr.Spec.Size = 4;
                               await client.UpdateAsync(updatedCr);

                               var scaleResult = await reconciler.ReconcileAsync(new ReconcileRequest(key));
                               Assert.Equal(ReconcileResult.Empty, scaleResult);

                               var scaledDeployment = await client.GetAsync<V1Deployment>(key);
                               Assert.Equal(4, scaledDeployment.Spec.Replicas);
                               Assert.Equal(TestImage, scaledDeployment.Spec.Template.Spec.Containers[0].Image);
                               var corrected = scaledDeployment.Spec.Template.Spec.Containers[0];
                               Assert.Equal(reconciler.BuildDeployment(updatedCr, TestImage).Spec.Template.Spec.Containers[0].Command, corrected.Command);
                               Assert.True(corrected.SecurityContext.RunAsNonRoot);
                       <%- if HasPort %>
                               Assert.Equal(9000, Assert.Single(corrected.Ports).ContainerPort);
                       <%- end %>
                               scaledDeployment.Status = new V1DeploymentStatus
                               {
                                   AvailableReplicas = 4,
                                   ReadyReplicas = 4,
                                   UpdatedReplicas = 4,
                                   Replicas = 4,
                                   Conditions =
                                   [
                                       new() { Type = "Available", Status = "True" },
                                       new() { Type = "Progressing", Status = "True", Reason = "NewReplicaSetAvailable" }
                                   ],
                                   ObservedGeneration = scaledDeployment.Metadata.Generation ?? 0
                               };
                               await client.Status().UpdateAsync(scaledDeployment);
                               await reconciler.ReconcileAsync(new ReconcileRequest(key));

                               // 3. A completed Deployment reports NewReplicaSetAvailable.
                               var latestCr = await client.GetAsync<<% resource.kind %>>(key);
                               Assert.True(StatusConditions.IsStatusConditionTrue(latestCr.Status!.Conditions, <% ReconcilerName %>.TypeAvailable));
                               Assert.Equal("NewReplicaSetAvailable", StatusConditions.FindStatusCondition(latestCr.Status.Conditions, <% ReconcilerName %>.TypeProgressing)?.Reason);
                               Assert.True(StatusConditions.IsStatusConditionFalse(latestCr.Status.Conditions, <% ReconcilerName %>.TypeDegraded));

                               // 4. Deleting the CR runs finalizer cleanup and allows deletion to complete.
                               await client.DeleteAsync(latestCr);

                               var deleteResult = await reconciler.ReconcileAsync(new ReconcileRequest(key));
                               Assert.Equal(ReconcileResult.Empty, deleteResult);

                               var ex = await Assert.ThrowsAsync<KubeApiException>(() => client.GetAsync<<% resource.kind %>>(key));
                               Assert.True(KubeErrorHelper.IsNotFound(ex));
                           }
                       }
                       """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["Force"] = Force;
        variables["Image"] = Image;
        variables["ImageContainerPort"] = ImageContainerPort;
        variables["HasPort"] = HasPort;
        variables["RootNamespace"] = RootNamespace;
        variables["ApiType"] = CSharpNaming.ApiType(Resource!, ApiNamespace);
        variables["ApiNamespace"] = ApiNamespace;
        variables["ControllerNamespace"] = ControllerNamespace;
        variables["TestNamespace"] = TestNamespace;
        variables["ReconcilerName"] = ReconcilerName;
        variables["DefaultContainerPort"] = DefaultContainerPort;
    }
}
