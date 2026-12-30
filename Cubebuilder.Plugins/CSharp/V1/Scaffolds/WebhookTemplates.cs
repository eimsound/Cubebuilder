using Cubebuilder.Core.Model;
using Cubebuilder.Core.Machinery;

namespace Cubebuilder.Plugins.CSharp.V1.Scaffolds;

/// <summary>
/// Scaffolds <c>Webhooks/[&lt;Group&gt;/]&lt;Version&gt;/&lt;Kind&gt;Webhook.cs</c> implementing
/// <c>ICustomDefaulter&lt;T&gt;</c> and/or <c>ICustomValidator&lt;T&gt;</c> with <c>[KubebuilderWebhook]</c> markers.
/// </summary>
public sealed class WebhookTemplate : TemplateBase
{
    public bool Extension { get; init; }

    public bool Force { get; set; }

    public string RootNamespace { get; set; } = string.Empty;

    public string ApiNamespace { get; set; } = string.Empty;

    public string WebhookNamespace { get; set; } = string.Empty;

    public string QualifiedGroup { get; set; } = string.Empty;

    public bool DoDefaulting { get; set; }

    public bool DoValidation { get; set; }

    public bool DoConversion { get; set; }

    public string MutatePath { get; set; } = string.Empty;

    public string ValidatePath { get; set; } = string.Empty;

    public bool HasCustomDefaultingPath { get; set; }

    public bool HasCustomValidationPath { get; set; }

    public string MutateWebhookName { get; set; } = string.Empty;

    public string ValidateWebhookName { get; set; } = string.Empty;

    public string InterfaceClause { get; set; } = string.Empty;

    public override void SetTemplateDefaults()
    {
        if (Resource is null)
        {
            throw new InvalidOperationException("Resource must be injected before rendering WebhookTemplate.");
        }

        if (string.IsNullOrEmpty(RootNamespace))
        {
            RootNamespace = CSharpNaming.GetRootNamespace(ProjectName, Repository);
        }

        if (string.IsNullOrEmpty(ApiNamespace))
        {
            ApiNamespace = CSharpNaming.GetApiNamespace(RootNamespace, Resource, MultiGroup);
        }

        WebhookNamespace = CSharpNaming.GetWebhookNamespace(RootNamespace, Resource, MultiGroup);
        QualifiedGroup = Resource.Gvk.ToGroupVersionKind().Group;

        DoDefaulting = Resource.HasDefaultingWebhook();
        DoValidation = Resource.HasValidationWebhook();
        DoConversion = Resource.HasConversionWebhook();

        HasCustomDefaultingPath = !string.IsNullOrWhiteSpace(Resource.Webhooks?.DefaultingPath);
        HasCustomValidationPath = !string.IsNullOrWhiteSpace(Resource.Webhooks?.ValidationPath);

        MutatePath = HasCustomDefaultingPath
            ? Resource.Webhooks!.DefaultingPath
            : CSharpNaming.GetDefaultMutatePath(Resource);
        ValidatePath = HasCustomValidationPath
            ? Resource.Webhooks!.ValidationPath
            : CSharpNaming.GetDefaultValidatePath(Resource);

        MutateWebhookName = CSharpNaming.GetMutateWebhookName(Resource);
        ValidateWebhookName = CSharpNaming.GetValidateWebhookName(Resource);

        var interfaces = new List<string>();
        if (DoDefaulting)
        {
            interfaces.Add($"ICustomDefaulter<{Resource.Kind}>");
        }

        if (DoValidation)
        {
            interfaces.Add($"ICustomValidator<{Resource.Kind}>");
        }

        InterfaceClause = interfaces.Count > 0 ? $" : {string.Join(", ", interfaces)}" : string.Empty;

        if (string.IsNullOrEmpty(Path))
        {
            Path = $"{CSharpNaming.GetWebhookDirectory(Resource, MultiGroup)}/{Resource.Kind}Webhook.cs";
        }

        SetDelimiters("<%", "%>");
        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        TemplateBody = """
                       <%- if !Extension %>
                       <%- if !is_empty Boilerplate -%><% Boilerplate %>

                       <%- end -%>
                       using ControllerRuntime;
                       using ControllerRuntime.Manager;
                       using ControllerRuntime.Webhook;
                       using KubeMachinery.Annotations;
                       using Microsoft.Extensions.Logging;
                       using Microsoft.Extensions.Logging.Abstractions;

                       namespace <% WebhookNamespace %>;

                       using <% resource.kind %> = <% ApiType %>;
                       <%- end %>

                       /// <summary>
                       /// Admission and/or conversion webhook handler for <see cref="<% resource.kind %>"/>.
                       /// </summary>
                       <%- if DoDefaulting %>
                       [KubebuilderWebhook(
                           Path = "<% MutatePath %>",
                           Mutating = true,
                           FailurePolicy = "fail",
                           SideEffects = "None",
                           Groups = ["<% QualifiedGroup %>"],
                           Resources = ["<% resource.plural %>"],
                           Verbs = ["create", "update"],
                           Versions = ["<% resource.version %>"],
                           Name = "<% MutateWebhookName %>",
                           AdmissionReviewVersions = ["v1"])]
                       <%- end -%>
                       <%- if DoValidation %>
                       [KubebuilderWebhook(
                           Path = "<% ValidatePath %>",
                           Mutating = false,
                           FailurePolicy = "fail",
                           SideEffects = "None",
                           Groups = ["<% QualifiedGroup %>"],
                           Resources = ["<% resource.plural %>"],
                           Verbs = ["create", "update", "delete"],
                           Versions = ["<% resource.version %>"],
                           Name = "<% ValidateWebhookName %>",
                           AdmissionReviewVersions = ["v1"])]
                       <%- end %>
                       public sealed partial class <% resource.kind %>Webhook<% InterfaceClause %>
                       {
                       <%- if !Extension %>
                           private readonly ILogger<<% resource.kind %>Webhook> _logger;

                           public <% resource.kind %>Webhook(ILogger<<% resource.kind %>Webhook>? logger = null)
                           {
                               _logger = logger ?? NullLogger<<% resource.kind %>Webhook>.Instance;
                           }

                           public static void SetupWebhookWithManager(IManager mgr)
                           {
                               ArgumentNullException.ThrowIfNull(mgr);

                               var webhook = new <% resource.kind %>Webhook(mgr.LoggerFactory.CreateLogger<<% resource.kind %>Webhook>());
                               var builder = Ctrl.NewWebhookManagedBy<<% resource.kind %>>(mgr);
                       <%- if DoDefaulting %>
                               builder.WithDefaulter(webhook);
                       <%- if HasCustomDefaultingPath %>
                               builder.WithDefaulterCustomPath("<% MutatePath %>");
                       <%- end -%>
                       <%- end -%>
                       <%- if DoValidation %>
                               builder.WithValidator(webhook);
                       <%- if HasCustomValidationPath %>
                               builder.WithValidatorCustomPath("<% ValidatePath %>");
                       <%- end -%>
                       <%- end %>
                               // +kubebuilder:scaffold:admission
                               builder.Complete();
                           }
                       <%- end %>
                       <%- if DoDefaulting %>

                           public Task DefaultAsync(<% resource.kind %> obj, CancellationToken cancellationToken = default)
                           {
                               ArgumentNullException.ThrowIfNull(obj);
                               _logger.LogInformation("Defaulting <% resource.kind %> {Name}", obj.Metadata?.Name);

                               // TODO(user): fill in your defaulting logic.
                               return Task.CompletedTask;
                           }
                       <%- end -%>
                       <%- if DoValidation %>

                           public Task<IReadOnlyList<string>?> ValidateCreateAsync(<% resource.kind %> obj, CancellationToken cancellationToken = default)
                           {
                               ArgumentNullException.ThrowIfNull(obj);
                               _logger.LogInformation("Validating create for <% resource.kind %> {Name}", obj.Metadata?.Name);

                               // TODO(user): fill in your validation logic upon object creation.
                               return Task.FromResult<IReadOnlyList<string>?>(null);
                           }

                           public Task<IReadOnlyList<string>?> ValidateUpdateAsync(<% resource.kind %> oldObj, <% resource.kind %> newObj, CancellationToken cancellationToken = default)
                           {
                               ArgumentNullException.ThrowIfNull(oldObj);
                               ArgumentNullException.ThrowIfNull(newObj);
                               _logger.LogInformation("Validating update for <% resource.kind %> {Name}", newObj.Metadata?.Name);

                               // TODO(user): fill in your validation logic upon object update.
                               return Task.FromResult<IReadOnlyList<string>?>(null);
                           }

                           public Task<IReadOnlyList<string>?> ValidateDeleteAsync(<% resource.kind %> obj, CancellationToken cancellationToken = default)
                           {
                               ArgumentNullException.ThrowIfNull(obj);
                               _logger.LogInformation("Validating delete for <% resource.kind %> {Name}", obj.Metadata?.Name);

                               // TODO(user): fill in your validation logic upon object deletion.
                               return Task.FromResult<IReadOnlyList<string>?>(null);
                           }
                       <%- end %>
                       }
                       """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["Extension"] = Extension;
        variables["Force"] = Force;
        variables["RootNamespace"] = RootNamespace;
        variables["ApiType"] = CSharpNaming.ApiType(Resource!, ApiNamespace);
        variables["WebhookNamespace"] = WebhookNamespace;
        variables["QualifiedGroup"] = QualifiedGroup;
        variables["DoDefaulting"] = DoDefaulting;
        variables["DoValidation"] = DoValidation;
        variables["DoConversion"] = DoConversion;
        variables["MutatePath"] = MutatePath;
        variables["ValidatePath"] = ValidatePath;
        variables["HasCustomDefaultingPath"] = HasCustomDefaultingPath;
        variables["HasCustomValidationPath"] = HasCustomValidationPath;
        variables["MutateWebhookName"] = MutateWebhookName;
        variables["ValidateWebhookName"] = ValidateWebhookName;
        variables["InterfaceClause"] = InterfaceClause;
    }
}

/// <summary>
/// Scaffolds <c>Tests/Webhooks/[&lt;Group&gt;/]&lt;Version&gt;/&lt;Kind&gt;WebhookTests.cs</c>.
/// </summary>
public sealed class WebhookTestTemplate : TemplateBase
{
    public bool Extension { get; init; }

    public bool Force { get; set; }

    public string RootNamespace { get; set; } = string.Empty;

    public string ApiNamespace { get; set; } = string.Empty;

    public string WebhookNamespace { get; set; } = string.Empty;

    public string TestNamespace { get; set; } = string.Empty;

    public bool DoDefaulting { get; set; }

    public bool DoValidation { get; set; }

    public override void SetTemplateDefaults()
    {
        if (Resource is null)
        {
            throw new InvalidOperationException("Resource must be injected before rendering WebhookTestTemplate.");
        }

        if (string.IsNullOrEmpty(RootNamespace))
        {
            RootNamespace = CSharpNaming.GetRootNamespace(ProjectName, Repository);
        }

        if (string.IsNullOrEmpty(ApiNamespace))
        {
            ApiNamespace = CSharpNaming.GetApiNamespace(RootNamespace, Resource, MultiGroup);
        }

        WebhookNamespace = CSharpNaming.GetWebhookNamespace(RootNamespace, Resource, MultiGroup);
        TestNamespace = CSharpNaming.GetWebhookTestNamespace(RootNamespace, Resource, MultiGroup);
        DoDefaulting = Resource.HasDefaultingWebhook();
        DoValidation = Resource.HasValidationWebhook();

        if (string.IsNullOrEmpty(Path))
        {
            Path = $"{CSharpNaming.GetWebhookTestDirectory(Resource, MultiGroup)}/{Resource.Kind}WebhookTests.cs";
        }

        SetDelimiters("<%", "%>");
        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        TemplateBody = """
                       <%- if !Extension %>
                       <%- if !is_empty Boilerplate -%><% Boilerplate %>

                       <%- end -%>
                       using k8s.Models;
                       using <% WebhookNamespace %>;
                       using Xunit;

                       namespace <% TestNamespace %>;

                       using <% resource.kind %> = <% ApiType %>;
                       <%- end %>

                       public sealed partial class <% resource.kind %>WebhookTests
                       {
                       <%- if DoDefaulting %>
                           [Fact]
                           public async Task DefaultAsync_AppliesDefaults()
                           {
                               var webhook = new <% resource.kind %>Webhook();
                               var obj = new <% resource.kind %>
                               {
                                   Metadata = new V1ObjectMeta { Name = "sample", NamespaceProperty = "default" }
                               };

                               await webhook.DefaultAsync(obj);

                       <%- if BuiltIn || External %>
                               Assert.NotNull(obj.Metadata);
                       <%- else %>
                               Assert.NotNull(obj.Spec);
                       <%- end %>
                           }
                       <%- end -%>
                       <%- if DoValidation %>

                           [Fact]
                           public async Task ValidateCreateAsync_ValidObject_AllowsCreation()
                           {
                               var webhook = new <% resource.kind %>Webhook();
                               var obj = new <% resource.kind %>
                               {
                                   Metadata = new V1ObjectMeta { Name = "sample", NamespaceProperty = "default" }
                               };

                               var warnings = await webhook.ValidateCreateAsync(obj);

                               Assert.Null(warnings);
                           }

                           [Fact]
                           public async Task ValidateUpdateAsync_ValidObject_AllowsUpdate()
                           {
                               var webhook = new <% resource.kind %>Webhook();
                               var oldObj = new <% resource.kind %>
                               {
                                   Metadata = new V1ObjectMeta { Name = "sample", NamespaceProperty = "default" }
                               };
                               var newObj = new <% resource.kind %>
                               {
                                   Metadata = new V1ObjectMeta { Name = "sample", NamespaceProperty = "default" }
                               };

                               var warnings = await webhook.ValidateUpdateAsync(oldObj, newObj);

                               Assert.Null(warnings);
                           }

                           [Fact]
                           public async Task ValidateDeleteAsync_ValidObject_AllowsDeletion()
                           {
                               var webhook = new <% resource.kind %>Webhook();
                               var obj = new <% resource.kind %>
                               {
                                   Metadata = new V1ObjectMeta { Name = "sample", NamespaceProperty = "default" }
                               };

                               var warnings = await webhook.ValidateDeleteAsync(obj);

                               Assert.Null(warnings);
                           }
                       <%- end %>
                       }
                       """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["Extension"] = Extension;
        variables["Force"] = Force;
        variables["RootNamespace"] = RootNamespace;
        variables["ApiType"] = CSharpNaming.ApiType(Resource!, ApiNamespace);
        variables["BuiltIn"] = Resource?.Core == true;
        variables["External"] = Resource?.External == true;
        variables["WebhookNamespace"] = WebhookNamespace;
        variables["TestNamespace"] = TestNamespace;
        variables["DoDefaulting"] = DoDefaulting;
        variables["DoValidation"] = DoValidation;
    }
}

/// <summary>
/// Scaffolds <c>Api/[&lt;Group&gt;/]&lt;Version&gt;/&lt;Kind&gt;Conversion.cs</c> implementing <c>IHub</c>.
/// </summary>
public sealed class ConversionHubTemplate : TemplateBase
{
    public bool Force { get; set; }

    public string RootNamespace { get; set; } = string.Empty;

    public string ApiNamespace { get; set; } = string.Empty;

    public override void SetTemplateDefaults()
    {
        if (Resource is null)
        {
            throw new InvalidOperationException("Resource must be injected before rendering ConversionHubTemplate.");
        }

        if (string.IsNullOrEmpty(RootNamespace))
        {
            RootNamespace = CSharpNaming.GetRootNamespace(ProjectName, Repository);
        }

        if (string.IsNullOrEmpty(ApiNamespace))
        {
            ApiNamespace = CSharpNaming.GetApiNamespace(RootNamespace, Resource, MultiGroup);
        }

        if (string.IsNullOrEmpty(Path))
        {
            Path = $"{CSharpNaming.GetApiDirectory(Resource, MultiGroup)}/{Resource.Kind}Conversion.cs";
        }

        SetDelimiters("<%", "%>");
        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        TemplateBody = """
                       <%- if !is_empty Boilerplate -%><% Boilerplate %>

                       <%- end -%>
                       using ControllerRuntime.Conversion;
                       using KubeMachinery.Annotations;

                       namespace <% ApiNamespace %>;

                       [KubebuilderStorageVersion]
                       public partial class <% resource.kind %> : IHub
                       {
                           /// <summary>
                           /// Marks this version as the conversion Hub.
                           /// </summary>
                           public void Hub()
                           {
                           }
                       }
                       """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["Force"] = Force;
        variables["RootNamespace"] = RootNamespace;
        variables["ApiNamespace"] = ApiNamespace;
    }
}

/// <summary>
/// Scaffolds <c>Api/[&lt;Group&gt;/]&lt;SpokeVersion&gt;/&lt;Kind&gt;Conversion.cs</c> implementing <c>IConvertible</c>.
/// </summary>
public sealed class ConversionSpokeTemplate : TemplateBase
{
    public bool Force { get; set; }

    public required Resource Spoke { get; init; }

    public string RootNamespace { get; set; } = string.Empty;

    public string SpokeNamespace { get; set; } = string.Empty;

    public string HubNamespace { get; set; } = string.Empty;

    public override void SetTemplateDefaults()
    {
        if (Resource is null)
        {
            throw new InvalidOperationException("Resource must be injected before rendering ConversionSpokeTemplate.");
        }

        if (string.IsNullOrWhiteSpace(Spoke.Version))
        {
            throw new InvalidOperationException("SpokeVersion must be set before rendering ConversionSpokeTemplate.");
        }

        if (string.IsNullOrEmpty(RootNamespace))
        {
            RootNamespace = CSharpNaming.GetRootNamespace(ProjectName, Repository);
        }

        HubNamespace = !string.IsNullOrEmpty(Resource.Path)
            ? Resource.Path
            : CSharpNaming.GetApiNamespace(RootNamespace, Resource, MultiGroup);
        SpokeNamespace = CSharpNaming.GetApiNamespace(RootNamespace, Spoke, MultiGroup);

        if (string.IsNullOrEmpty(Path))
        {
            Path = $"{CSharpNaming.GetApiDirectory(Spoke, MultiGroup)}/{Resource.Kind}Conversion.cs";
        }

        SetDelimiters("<%", "%>");
        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        TemplateBody = """
                       <%- if !is_empty Boilerplate -%><% Boilerplate %>

                       <%- end -%>
                       using ControllerRuntime.Conversion;
                       using KubeMachinery.Meta;

                       namespace <% SpokeNamespace %>;

                       public partial class <% resource.kind %> : ControllerRuntime.Conversion.IConvertible
                       {
                           /// <summary>
                           /// Converts this spoke version into the Hub version (<see cref="<% HubNamespace %>.<% resource.kind %>"/>).
                           /// </summary>
                           public void ConvertTo(IHub dst)
                           {
                               if (dst is not <% HubNamespace %>.<% resource.kind %> hub)
                               {
                                   throw new InvalidOperationException($"Expected Hub type '<% HubNamespace %>.<% resource.kind %>', got '{dst?.GetType().FullName}'.");
                               }

                               // Copy ObjectMeta to preserve name, namespace, labels, annotations, etc.
                               hub.Metadata = KubeDeepCopyHelper.DeepCopy(Metadata);

                               // TODO(user): Implement conversion logic from <% SpokeVersion %> to <% resource.version %>
                               // Example: Copying Spec and Status fields
                               // hub.Spec.Size = Spec.Size;
                           }

                           /// <summary>
                           /// Converts from the Hub version (<see cref="<% HubNamespace %>.<% resource.kind %>"/>) into this spoke version.
                           /// </summary>
                           public void ConvertFrom(IHub src)
                           {
                               if (src is not <% HubNamespace %>.<% resource.kind %> hub)
                               {
                                   throw new InvalidOperationException($"Expected Hub type '<% HubNamespace %>.<% resource.kind %>', got '{src?.GetType().FullName}'.");
                               }

                               // Copy ObjectMeta to preserve name, namespace, labels, annotations, etc.
                               Metadata = KubeDeepCopyHelper.DeepCopy(hub.Metadata);

                               // TODO(user): Implement conversion logic from <% resource.version %> to <% SpokeVersion %>
                               // Example: Copying Spec and Status fields
                               // Spec.Size = hub.Spec.Size;
                           }
                       }
                       """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["Force"] = Force;
        variables["SpokeVersion"] = Spoke.Version;
        variables["RootNamespace"] = RootNamespace;
        variables["SpokeNamespace"] = SpokeNamespace;
        variables["HubNamespace"] = HubNamespace;
    }
}

/// <summary>
/// Updates <c>Program.cs</c> with webhook registration at <c>// +kubebuilder:scaffold:webhooks</c>.
/// </summary>
public sealed class ProgramWebhookUpdater : InserterBase
{
    public bool ResourceNamespaced { get; init; }

    public ProgramWebhookUpdater()
    {
        Path = CSharpPluginConstants.ProgramPath;
    }

    public override IReadOnlyList<Marker> GetMarkers() =>
    [
        Marker.For(Path, "imports"),
        Marker.For(Path, "scheme"),
        Marker.For(Path, "webhooks")
    ];

    public override CodeFragmentsMap GetCodeFragments()
    {
        if (Resource is null)
        {
            throw new InvalidOperationException("Resource must be injected before updating Program.cs for webhooks.");
        }

        var rootNs = CSharpNaming.GetRootNamespace(ProjectName, Repository);
        var webhookNs = CSharpNaming.GetWebhookNamespace(rootNs, Resource, MultiGroup);
        var webhookAlias = CSharpNaming.GetWebhookUsingAlias(Resource);

        var map = new CodeFragmentsMap();
        if (Resource.External)
        {
            OperatorJsonContextUpdater.RegisterScheme(map, Resource, ResourceNamespaced);
        }

        map.Add(Marker.For(Path, "imports"), $"using {webhookAlias} = {webhookNs};");
        map.Add(Marker.For(Path, "webhooks"), $"{webhookAlias}.{Resource.Kind}Webhook.SetupWebhookWithManager(mgr);");
        return map;
    }
}

public sealed class ConversionTestTemplate : TemplateBase
{
    public required Resource Spoke { get; init; }
    public bool Force { get; init; }

    public override void SetTemplateDefaults()
    {
        if (Resource is null) throw new InvalidOperationException("A conversion hub is required.");

        Path = $"Tests/{CSharpNaming.GetApiDirectory(Spoke, MultiGroup)}/{Resource.Kind}ConversionTests.cs";
        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        SetDelimiters("<%", "%>");
        TemplateBody = """
            <%- if !is_empty Boilerplate -%><% Boilerplate %>

            <%- end -%>
            using System.Text;
            using System.Text.Json.Nodes;
            using Xunit;
            using Hub = <% HubNamespace %>.<% resource.kind %>;
            using Spoke = <% SpokeNamespace %>.<% resource.kind %>;

            namespace <% TestNamespace %>;

            public sealed class <% resource.kind %>ConversionTests
            {
                [Fact]
                public void ConvertToAndFromHub_PreservesMetadataWithoutSharingState()
                {
                    var source = new Spoke
                    {
                        Metadata = new()
                        {
                            Name = "sample",
                            NamespaceProperty = "default",
                            Labels = new Dictionary<string, string> { ["app"] = "demo" }
                        }
                    };
                    var hub = new Hub();
                    source.ConvertTo(hub);
                    Assert.Equal("sample", hub.Metadata.Name);
                    Assert.Equal("default", hub.Metadata.NamespaceProperty);
                    Assert.Equal("demo", hub.Metadata.Labels["app"]);
                    Assert.NotSame(source.Metadata, hub.Metadata);
                    Assert.NotSame(source.Metadata.Labels, hub.Metadata.Labels);

                    var result = new Spoke();
                    result.ConvertFrom(hub);
                    Assert.Equal("sample", result.Metadata.Name);
                    Assert.Equal("demo", result.Metadata.Labels["app"]);
                    Assert.NotSame(hub.Metadata, result.Metadata);
                    Assert.NotSame(hub.Metadata.Labels, result.Metadata.Labels);

                    // TODO(user): Add Spec and Status field assertions once you implement ConvertTo / ConvertFrom.
                }

                // Set CUBEBUILDER_WEBHOOK_URL to the running manager's trusted HTTPS origin.
                [LiveWebhookFact]
                public async Task ConversionWebhookHandler_RoundTripsConversionReviews()
                {
                    using var client = new HttpClient
                    {
                        BaseAddress = new Uri(Environment.GetEnvironmentVariable("CUBEBUILDER_WEBHOOK_URL")!)
                    };
                    var spoke = new Spoke();
                    var hub = new Hub();
                    var source = new JsonObject
                    {
                        ["apiVersion"] = spoke.ApiVersion,
                        ["kind"] = spoke.Kind,
                        ["metadata"] = new JsonObject
                        {
                            ["name"] = "sample",
                            ["namespace"] = "default",
                            ["uid"] = "uid-sample-1",
                            ["labels"] = new JsonObject { ["app"] = "demo" }
                        },
                        ["spec"] = new JsonObject()
                    };
                    var converted = await ConvertAsync(source, hub.ApiVersion);
                    await ConvertAsync(converted, spoke.ApiVersion);

                    async Task<JsonNode> ConvertAsync(JsonNode obj, string version)
                    {
                        var uid = Guid.NewGuid().ToString();
                        var review = new JsonObject
                        {
                            ["apiVersion"] = "apiextensions.k8s.io/v1",
                            ["kind"] = "ConversionReview",
                            ["request"] = new JsonObject
                            {
                                ["uid"] = uid, ["desiredAPIVersion"] = version,
                                ["objects"] = new JsonArray(obj.DeepClone())
                            }
                        };
                        using var body = new StringContent(review.ToJsonString(), Encoding.UTF8, "application/json");
                        using var response = await client.PostAsync("/convert", body);
                        response.EnsureSuccessStatusCode();
                        var reply = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["response"]!;
                        Assert.Equal(uid, reply["uid"]!.GetValue<string>());
                        Assert.Equal("Success", reply["result"]!["status"]!.GetValue<string>());
                        var result = Assert.Single(reply["convertedObjects"]!.AsArray())!;
                        Assert.Equal(version, result["apiVersion"]!.GetValue<string>());
                        Assert.Equal(spoke.Kind, result["kind"]!.GetValue<string>());
                        Assert.Equal("sample", result["metadata"]!["name"]!.GetValue<string>());
                        Assert.Equal("uid-sample-1", result["metadata"]!["uid"]!.GetValue<string>());
                        Assert.Equal("demo", result["metadata"]!["labels"]!["app"]!.GetValue<string>());
                        return result;
                    }
                }

                private sealed class LiveWebhookFactAttribute : FactAttribute
                {
                    public LiveWebhookFactAttribute()
                    {
                        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CUBEBUILDER_WEBHOOK_URL")))
                        {
                            Skip = "Set CUBEBUILDER_WEBHOOK_URL to run against a live conversion webhook.";
                        }
                    }
                }
            }
            """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        var root = CSharpNaming.GetRootNamespace(ProjectName, Repository);
        variables["HubNamespace"] = CSharpNaming.GetApiNamespace(root, Resource!, MultiGroup);
        variables["SpokeNamespace"] = CSharpNaming.GetApiNamespace(root, Spoke, MultiGroup);
        variables["TestNamespace"] = CSharpNaming.GetApiNamespace(root + ".Tests", new Resource { Gvk = Spoke.Gvk },
            CSharpNaming.UseGroupFolder(Spoke, MultiGroup));
    }
}
