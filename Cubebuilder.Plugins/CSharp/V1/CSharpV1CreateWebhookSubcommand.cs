using KubeMachinery.Schema;
using Cubebuilder.Core.Config;
using Cubebuilder.Core.Machinery;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;
using Cubebuilder.Plugins.CSharp.V1.Scaffolds;
using KubeMachinery.FileSystem;

namespace Cubebuilder.Plugins.CSharp.V1;

/// <summary>
/// <c>create webhook</c> subcommand for <see cref="CSharpV1Plugin"/> (<c>csharp.cubebuilder.io/v1</c>).
/// </summary>
public sealed class CSharpV1CreateWebhookSubcommand : ICreateWebhookSubcommand
{
    private readonly CSharpResourceOptions _options = new();
    private IConfig? _config;
    private Resource? _resource;
    private bool _force;
    private readonly MakeGeneration _generation = new();
    private bool _mergingIntoExistingWebhook;

    public void UpdateMetadata(CommandMetadata cliMeta, SubcommandMetadata subcmdMeta)
    {
        var cmd = string.IsNullOrWhiteSpace(cliMeta.CommandName) ? "cubebuilder" : cliMeta.CommandName;
        subcmdMeta.Description = "Scaffold defaulting, validating, and/or conversion webhooks for a C# CustomResource API.";
        subcmdMeta.Examples =
            $"  # Create defaulting and validating webhooks\n" +
            $"  {cmd} create webhook --group cache --version v1 --kind Memcached --defaulting --programmatic-validation\n\n" +
            $"  # Create a conversion webhook with spoke version v1beta1\n" +
            $"  {cmd} create webhook --group cache --version v1 --kind Memcached --conversion --spoke v1beta1";
    }

    public void BindFlags(PluginFlagSet flags)
    {
        ArgumentNullException.ThrowIfNull(flags);

        flags.AddBool("namespaced", defaultValue: true,
            description: "Whether an external webhook resource is namespaced",
            onSet: v => _options.Namespaced = v);

        flags.AddBool(
            "defaulting",
            defaultValue: false,
            description: "If set, scaffold a mutating/defaulting webhook (ICustomDefaulter<T>)",
            onSet: v => _options.DoDefaulting = v);

        flags.AddBool(
            "programmatic-validation",
            defaultValue: false,
            description: "If set, scaffold a programmatic validating webhook (ICustomValidator<T>)",
            onSet: v => _options.DoValidation = v);

        flags.AddBool(
            "conversion",
            defaultValue: false,
            description: "If set, scaffold a conversion webhook (IHub and spoke IConvertible partial classes)",
            onSet: v => _options.DoConversion = v);

        flags.AddStringSlice(
            "spoke",
            defaultValue: [],
            description: "Spoke API versions for conversion webhook (e.g., --spoke v1beta1,v2)",
            onSet: v => _options.Spoke = v.Select(s => s.Trim()).Where(s => !string.IsNullOrEmpty(s)).ToList());

        flags.AddString(
            "defaulting-path",
            defaultValue: string.Empty,
            description: "Custom HTTP path for the defaulting webhook (requires --defaulting)",
            onSet: v => _options.DefaultingPath = v);

        flags.AddString(
            "validation-path",
            defaultValue: string.Empty,
            description: "Custom HTTP path for the validating webhook (requires --programmatic-validation)",
            onSet: v => _options.ValidationPath = v);

        flags.AddString(
            "plural",
            defaultValue: string.Empty,
            description: "Irregular plural name for the resource; auto-detected if omitted",
            onSet: v => _options.Plural = v);

        flags.AddString(
            "external-api-path",
            defaultValue: string.Empty,
            description: "C# namespace/package prefix where an external CRD CLR type lives (e.g., CertManager.Api.V1)",
            onSet: v => _options.ExternalApiPath = v);

        flags.AddString(
            "external-api-domain",
            defaultValue: string.Empty,
            description: "API group domain for an external CRD (e.g., cert-manager.io)",
            onSet: v => _options.ExternalApiDomain = v);

        flags.AddString(
            "external-api-module",
            defaultValue: string.Empty,
            description: "NuGet package reference for an external CRD (PackageId or PackageId@Version)",
            onSet: v => _options.ExternalApiModule = v);

        _generation.BindFlags(flags);

        flags.AddBool(
            "force",
            defaultValue: false,
            description: "Overwrite existing webhook files if they already exist",
            onSet: v => _force = v);
    }

    public void InjectConfig(IConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    public void InjectResource(Resource resource)
    {
        _resource = resource ?? throw new ArgumentNullException(nameof(resource));
        var config = _config ?? throw new InvalidOperationException("InjectConfig must be called before InjectResource.");

        if (!string.IsNullOrEmpty(_options.DefaultingPath))
        {
            if (!_options.DoDefaulting)
            {
                throw new InvalidOperationException("--defaulting-path can only be used together with --defaulting.");
            }

            KubeWebhookPaths.ValidateCustomPath(_options.DefaultingPath, "--defaulting-path");
        }

        if (!string.IsNullOrEmpty(_options.ValidationPath))
        {
            if (!_options.DoValidation)
            {
                throw new InvalidOperationException("--validation-path can only be used together with --programmatic-validation.");
            }

            KubeWebhookPaths.ValidateCustomPath(_options.ValidationPath, "--validation-path");
        }

        if (_options.Spoke.Count > 0 && !_options.DoConversion)
        {
            throw new InvalidOperationException("--spoke can only be used together with --conversion.");
        }

        if (!string.IsNullOrWhiteSpace(_options.ExternalApiModule) && string.IsNullOrWhiteSpace(_options.ExternalApiPath))
        {
            throw new InvalidOperationException("'--external-api-module' requires '--external-api-path' to be specified.");
        }

        if (!string.IsNullOrWhiteSpace(_options.ExternalApiModule))
        {
            CSharpResourceOptions.ParseExternalModule(_options.ExternalApiModule);
        }

        if (!_options.DoDefaulting && !_options.DoValidation && !_options.DoConversion)
        {
            throw new InvalidOperationException(
                "create webhook requires at least one of --defaulting, --programmatic-validation, or --conversion.");
        }

        var recorded = CSharpResourceOptions.FindRecordedResource(
            config,
            resource,
            _options.ExternalApiDomain,
            _options.ExternalApiPath);

        if (!string.IsNullOrWhiteSpace(_options.ExternalApiDomain) &&
            string.IsNullOrWhiteSpace(_options.ExternalApiPath) &&
            recorded is null)
        {
            throw new InvalidOperationException("'--external-api-domain' requires '--external-api-path' to be specified.");
        }

        if (recorded is not null && (recorded.External || string.IsNullOrWhiteSpace(_options.ExternalApiPath)))
        {
            resource.Group = recorded.Group;
            resource.Domain = recorded.Domain;
            resource.Path = recorded.Path;
            resource.External = recorded.External;
            resource.Core = recorded.Core;
            resource.Package = recorded.Package;
            if (string.IsNullOrEmpty(resource.Plural))
            {
                resource.Plural = recorded.Plural;
            }
        }
        else if (recorded is null && !resource.External && string.IsNullOrWhiteSpace(_options.ExternalApiPath) && !_options.DoConversion)
        {
            if (BuiltInKubernetesTypes.TryResolve(
                    resource.Group,
                    resource.Domain,
                    config.Domain,
                    resource.Version,
                    resource.Kind,
                    out var builtIn))
            {
                resource.Group = builtIn.ShortGroup;
                resource.Domain = builtIn.Domain;
                resource.Core = true;
                resource.Path = builtIn.ClrTypeFullName;
                if (string.IsNullOrWhiteSpace(_options.Plural))
                {
                    resource.Plural = builtIn.Plural;
                }
            }
        }

        var existing = recorded ?? (config.HasResource(resource.Gvk) ? config.GetResource(resource.Gvk) : resource);
        var isExternal = existing.External || resource.External || !string.IsNullOrWhiteSpace(_options.ExternalApiPath);
        var isCore = existing.Core || resource.Core;
        if (!existing.HasApi() && ((!isCore && !isExternal) || _options.DoConversion))
        {
            throw new InvalidOperationException(
                $"No API found for {resource.Gvk}: run 'create api' first before scaffolding webhooks, or pass --external-api-path for an external type.");
        }

        if (string.IsNullOrWhiteSpace(_options.ExternalApiPath))
        {
            resource.Domain = existing.Domain;
            resource.Path = existing.Path;
            if (string.IsNullOrEmpty(resource.Plural))
            {
                resource.Plural = existing.Plural;
            }
        }

        if (_options.DoConversion)
        {
            var versions = config.GetResources().Where(r => r.Kind == resource.Kind &&
                r.Gvk.QualifiedGroup() == resource.Gvk.QualifiedGroup() && r.Version != resource.Version).ToArray();
            if (versions.Any(r => r.HasConversionWebhook()))
            {
                throw new InvalidOperationException($"A conversion hub already exists for {resource.Kind} in {resource.Gvk.QualifiedGroup()}.");
            }

            if (_options.Spoke.Count == 0)
            {
                _options.Spoke.AddRange(versions.Where(r => r.HasApi()).Select(r => r.Version));
            }

            if (_options.Spoke.Count == 0)
            {
                throw new InvalidOperationException("--conversion requires at least one distinct spoke API version.");
            }

            foreach (var version in _options.Spoke)
            {
                var spoke = versions.FirstOrDefault(r => r.Version == version);
                if (spoke?.HasApi() != true || spoke.Api!.Namespaced != existing.Api!.Namespaced)
                {
                    throw new InvalidOperationException($"Invalid spoke version '{version}': expected a distinct API with the same scope as {resource.Gvk}.");
                }
            }
        }

        if (existing.Webhooks is not null && !existing.Webhooks.IsEmpty() && !_force)
        {
            if (_options.DoDefaulting && existing.Webhooks.Defaulting)
            {
                throw new InvalidOperationException($"Defaulting webhook already exists for '{resource.Gvk}'. Use --force to overwrite.");
            }

            if (_options.DoValidation && existing.Webhooks.Validation)
            {
                throw new InvalidOperationException($"Validation webhook already exists for '{resource.Gvk}'. Use --force to overwrite.");
            }

            if (_options.DoConversion && existing.Webhooks.Conversion)
            {
                throw new InvalidOperationException($"Conversion webhook already exists for '{resource.Gvk}'. Use --force to overwrite.");
            }

            _mergingIntoExistingWebhook = _options.DoDefaulting || _options.DoValidation;
        }

        resource.Webhooks = existing.Webhooks?.Copy();
        _options.UpdateResource(resource, config);
        var paths = new HashSet<string>(StringComparer.Ordinal) { "/convert" };
        foreach (var other in config.GetResources().Where(r => !r.Gvk.IsEqualTo(resource.Gvk)))
        {
            paths.UnionWith(AdmissionPaths(other));
        }

        foreach (var path in AdmissionPaths(resource))
        {
            if (!paths.Add(path))
            {
                throw new InvalidOperationException($"Webhook path '{path}' is already in use.");
            }
        }

        resource.Validate();
        config.UpdateResource(resource);
    }

    public void PreScaffold(IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        if (!fileSystem.FileExists(CSharpPluginConstants.ProgramPath))
        {
            throw new FileNotFoundException(
                $"'{CSharpPluginConstants.ProgramPath}' must exist in the project root. Run 'init' first.",
                CSharpPluginConstants.ProgramPath);
        }
    }

    public void Scaffold(IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        var config = _config ?? throw new InvalidOperationException("InjectConfig must be called before Scaffold.");
        var resource = _resource ?? throw new InvalidOperationException("InjectResource must be called before Scaffold.");

        _generation.SetWorkingDirectory(fileSystem);

        var boilerplate = BoilerplateHelper.ReadBoilerplate(fileSystem);
        if (_mergingIntoExistingWebhook)
        {
            AppendAdmissionHandlers(fileSystem, config, resource);
        }


        var builders = new List<IBuilder>
        {
            new WebhookTemplate { Force = _force }
        };

        if (resource.HasDefaultingWebhook() || resource.HasValidationWebhook())
        {
            builders.Add(new WebhookTestTemplate { Force = _force });
        }

        if (resource.HasConversionWebhook())
        {
            builders.Add(new ConversionHubTemplate { Force = _force });

            if (resource.Webhooks?.Spoke is { Count: > 0 } spokes)
            {
                foreach (var spokeVersion in spokes)
                {
                    var spoke = config.GetResources().Single(r => r.Version == spokeVersion &&
                        r.Kind == resource.Kind && r.Gvk.QualifiedGroup() == resource.Gvk.QualifiedGroup());
                    builders.Add(new ConversionSpokeTemplate { Force = _force, Spoke = spoke });
                    builders.Add(new ConversionTestTemplate { Force = _force, Spoke = spoke });
                }
            }
        }

        builders.Add(new ProgramWebhookUpdater { ResourceNamespaced = _options.Namespaced });
        if (resource.External) builders.Add(new OperatorJsonContextUpdater());

        var engine = new ScaffoldEngine(fileSystem, config, boilerplate, resource);
        engine.Execute(builders);

        if (resource.External && !string.IsNullOrWhiteSpace(resource.Package))
        {
            CsprojPackageReferenceUpdater.EnsurePackageReference(fileSystem, config, resource.Package);
        }
    }

    public void PostScaffold() => _generation.Run();

    private static IEnumerable<string> AdmissionPaths(Resource resource)
    {
        if (resource.HasDefaultingWebhook())
            yield return resource.Webhooks!.DefaultingPath is { Length: > 0 } mutate
                ? mutate : CSharpNaming.GetDefaultMutatePath(resource);
        if (resource.HasValidationWebhook())
            yield return resource.Webhooks!.ValidationPath is { Length: > 0 } validate
                ? validate : CSharpNaming.GetDefaultValidatePath(resource);
    }

    private void AppendAdmissionHandlers(IFileSystem fs, IConfig config, Resource resource)
    {
        // Render just the new interfaces and methods. The existing class and tests stay user-owned.
        var addition = resource.Copy();
        addition.Webhooks!.Defaulting = _options.DoDefaulting;
        addition.Webhooks.Validation = _options.DoValidation;
        var temporary = new InMemoryFileSystem();
        var handler = new WebhookTemplate { Extension = true };
        var tests = new WebhookTestTemplate { Extension = true };
        new ScaffoldEngine(temporary, config, resource: addition).Execute(handler, tests);

        if (fs.FileExists(handler.Path))
        {
            var source = fs.ReadAllText(handler.Path);
            const string marker = "        // +kubebuilder:scaffold:admission";
            var index = source.IndexOf(marker, StringComparison.Ordinal);
            if (index < 0)
            {
                throw new InvalidOperationException($"Missing admission marker in {handler.Path}. Restore the marker before adding a webhook.");
            }

            var registration = new List<string>();
            if (_options.DoDefaulting)
            {
                registration.Add("builder.WithDefaulter(webhook);");
                if (handler.HasCustomDefaultingPath) registration.Add($"builder.WithDefaulterCustomPath(\"{handler.MutatePath}\");");
            }
            if (_options.DoValidation)
            {
                registration.Add("builder.WithValidator(webhook);");
                if (handler.HasCustomValidationPath) registration.Add($"builder.WithValidatorCustomPath(\"{handler.ValidatePath}\");");
            }

            var newline = source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            var calls = string.Concat(registration.Select(call => "        " + call + newline));
            fs.WriteAllText(handler.Path, source.Insert(index, calls) + newline +
                temporary.ReadAllText(handler.Path).ReplaceLineEndings(newline));
        }

        if (fs.FileExists(tests.Path))
        {
            fs.WriteAllText(tests.Path, fs.ReadAllText(tests.Path) + "\n" + temporary.ReadAllText(tests.Path));
        }
    }
}
