using Cubebuilder.Core.Config;
using Cubebuilder.Core.Machinery;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;
using Cubebuilder.Plugins.CSharp.V1.Scaffolds;
using KubeMachinery.FileSystem;

namespace Cubebuilder.Plugins.CSharp.V1;

/// <summary>
/// <c>create api</c> subcommand for <see cref="CSharpV1Plugin"/> (<c>csharp.cubebuilder.io/v1</c>).
/// </summary>
public sealed class CSharpV1CreateApiSubcommand : ICreateApiSubcommand, IWarningAware
{
    private readonly CSharpResourceOptions _options = new()
    {
        DoApi = true,
        DoController = true,
        Namespaced = true
    };

    private IConfig? _config;
    private Resource? _resource;
    private PluginFlag? _ssaFlag;
    private Action<string>? _warn;
    private bool _force;
    private readonly MakeGeneration _generation = new();

    public void SetWarningWriter(Action<string>? warn) => _warn = warn;

    private void EmitWarning(string message)
    {
        if (_warn is not null)
        {
            _warn(message);
        }
        else
        {
            Console.Error.WriteLine($"Warning: {message}");
        }
    }

    public void UpdateMetadata(CommandMetadata cliMeta, SubcommandMetadata subcmdMeta)
    {
        var cmd = string.IsNullOrWhiteSpace(cliMeta.CommandName) ? "cubebuilder" : cliMeta.CommandName;
        subcmdMeta.Description = "Scaffold a C# Kubernetes CustomResource API definition and/or controller reconciler.";
        subcmdMeta.Examples =
            $"  # Create a namespaced API resource and controller\n" +
            $"  {cmd} create api --group cache --version v1 --kind Memcached\n\n" +
            $"  # Create a cluster-scoped API without a controller\n" +
            $"  {cmd} create api --group cache --version v1 --kind Memcached --namespaced=false --controller=false\n\n" +
            $"  # Create an API resource scaffolded with Server-Side Apply support (alpha)\n" +
            $"  {cmd} create api --group crew --version v1 --kind Captain --ssa";
    }

    public void BindFlags(PluginFlagSet flags)
    {
        ArgumentNullException.ThrowIfNull(flags);

        flags.AddBool(
            "resource",
            defaultValue: true,
            description: "Generate the CustomResource API types",
            onSet: v => _options.DoApi = v);

        flags.AddBool(
            "controller",
            defaultValue: true,
            description: "Generate the controller reconciler and unit tests",
            onSet: v => _options.DoController = v);

        flags.AddBool(
            "namespaced",
            defaultValue: true,
            description: "Resource is namespaced by default; pass --namespaced=false for cluster-scoped",
            onSet: v => _options.Namespaced = v);

        _ssaFlag = flags.AddBool(
            "ssa",
            defaultValue: false,
            description: "(ALPHA) If set, scaffold this API with Server-Side Apply support " +
                         "(adds the +genclient and +kubebuilder:ac:generate markers and updates the Makefile manifests target). " +
                         "Alpha feature: may change in future releases",
            onSet: v => _options.Ssa = v);

        flags.AddString(
            "controller-name",
            defaultValue: string.Empty,
            description: "Custom controller name (DNS-1035 label); defaults to lowercase kind",
            onSet: v => _options.ControllerName = v);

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
            description: "Overwrite existing resource/controller files if they already exist",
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

        // Server-Side Apply can only be turned on, so reject an explicit --ssa=false.
        if (_ssaFlag is { IsSet: true } && !_options.Ssa)
        {
            throw new InvalidOperationException(
                "'--ssa=false' is not supported: Server-Side Apply can only be turned on. " +
                "Omit '--ssa' to scaffold without it.");
        }

        // Validate external API flag combinations matching upstream Kubebuilder.
        if (_options.DoApi && _options.HasExternalFlags)
        {
            throw new InvalidOperationException(
                "Cannot use '--external-api-path', '--external-api-domain', or '--external-api-module' " +
                "when creating an API in the project with '--resource=true'. Use '--resource=false' when referencing an external API.");
        }

        if (!string.IsNullOrWhiteSpace(_options.ExternalApiModule) && string.IsNullOrWhiteSpace(_options.ExternalApiPath))
        {
            throw new InvalidOperationException("'--external-api-module' requires '--external-api-path' to be specified.");
        }

        if (!string.IsNullOrWhiteSpace(_options.ExternalApiModule))
        {
            CSharpResourceOptions.ParseExternalModule(_options.ExternalApiModule);
        }

        if (resource.Core || resource.External) _options.DoApi = false;

        Resource? existing;
        if (!_options.DoApi)
        {
            existing = CSharpResourceOptions.FindRecordedResource(
                config,
                resource,
                _options.ExternalApiDomain,
                _options.ExternalApiPath);

            if (!string.IsNullOrWhiteSpace(_options.ExternalApiDomain) &&
                string.IsNullOrWhiteSpace(_options.ExternalApiPath) &&
                existing is null)
            {
                throw new InvalidOperationException("'--external-api-domain' requires '--external-api-path' to be specified.");
            }
        }
        else
        {
            existing = config.HasResource(resource.Gvk) ? config.GetResource(resource.Gvk) : null;
            if (existing is not null)
            {
                if (existing.Api?.Ssa == true)
                {
                    // SSA cannot be disabled, so keep the value tracked in the PROJECT file.
                    _options.Ssa = true;
                }
                else if (_force && _options.Ssa && existing.HasApi())
                {
                    // SSA is chosen when the API is first created, so a forced re-run cannot add it.
                    throw new InvalidOperationException(
                        $"Unable to add '--ssa' to the existing API {resource.Group}/{resource.Version}, Kind={resource.Kind}: " +
                        "Server-Side Apply can only be enabled when the API is first created.");
                }
            }
        }

        // Validate that --ssa requires --resource=true
        if (_options.Ssa && !_options.DoApi)
        {
            throw new InvalidOperationException(
                "'--ssa' can only be used when creating an API resource ('--resource=true').");
        }

        if (existing is not null && string.IsNullOrWhiteSpace(_options.ExternalApiPath))
        {
            resource.Group = existing.Group;
            resource.Domain = existing.Domain;
            resource.Path = existing.Path;
            resource.External = existing.External;
            resource.Core = existing.Core;
            resource.Package = existing.Package;
            if (string.IsNullOrEmpty(resource.Plural)) resource.Plural = existing.Plural;
            if (!_options.DoApi && existing.HasApi()) _options.Namespaced = existing.Api!.Namespaced;
        }

        if (!_options.DoApi && !resource.External && string.IsNullOrWhiteSpace(_options.ExternalApiPath) && existing?.HasApi() != true)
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
            else if (_options.DoController)
            {
                throw new InvalidOperationException($"No API or built-in Kubernetes type found for '{resource.Gvk}'.");
            }
        }

        if (_options.DoController && !string.IsNullOrWhiteSpace(_options.ControllerName))
        {
            new ControllerEntry(_options.ControllerName.Trim()).Validate();
        }

        _options.UpdateResource(_resource, config);
        if (config.IsNamespaced() && !_options.Namespaced)
        {
            throw new InvalidOperationException("A namespace-scoped project cannot manage cluster-scoped resources.");
        }

        _resource.Validate();

        ValidateApi(config, _resource);
        ValidateController(config, _resource);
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

        var hasBoilerplateFile = fileSystem.FileExists(CSharpPluginConstants.BoilerplatePath);
        var boilerplate = BoilerplateHelper.ReadBoilerplate(fileSystem);
        var boilerplatePath = hasBoilerplateFile ? CSharpPluginConstants.BoilerplatePath : string.Empty;

        var doApi = _options.DoApi;
        var doController = _options.DoController;
        var ssaEnabled = doApi && resource.Api?.Ssa == true;

        // Capture prior SSA state before updating PROJECT config.
        var hadSsa = config.HasResource(resource.Gvk) && config.GetResource(resource.Gvk).Api?.Ssa == true;
        var hadSsaInPackage = SsaScaffolding.HasSsaInPackage(config, resource);
        var isFirstSsa = SsaScaffolding.IsFirstSsaApi(config, resource);

        config.UpdateResource(resource);

        var builders = new List<IBuilder>();

        if (doApi)
        {
            builders.Add(new GroupVersionInfoTemplate());
            builders.Add(new GroupVersionInfoUpdater());
            builders.Add(new ApiTypesTemplate
            {
                Force = _force,
                SkipApplyConfig = !ssaEnabled && hadSsaInPackage
            });
        }

        if (doController)
        {
            var controllerName = _options.ResolveControllerName(resource);
            builders.Add(new ControllerTemplate
            {
                Force = _force,
                ControllerName = controllerName
            });
            builders.Add(new ControllerTestTemplate
            {
                Force = _force,
                ControllerName = controllerName,
                ResourceNamespaced = _options.Namespaced
            });
        }

        if (resource.External) builders.Add(new OperatorJsonContextUpdater());
        if (doApi || doController || resource.External)
        {
            builders.Add(new ProgramApiUpdater
            {
                WireResource = doApi,
                WireController = doController,
                ControllerName = _options.ResolveControllerName(resource),
                ResourceNamespaced = _options.Namespaced
            });
        }

        if (builders.Count > 0)
        {
            var engine = new ScaffoldEngine(fileSystem, config, boilerplate, resource);
            engine.Execute(builders);
        }

        if (ssaEnabled)
        {
            SsaScaffolding.UpdateGroupVersionInfo(fileSystem, config, resource, EmitWarning);

            if (!hadSsa && !hadSsaInPackage)
            {
                SsaScaffolding.OptOutExistingKinds(fileSystem, config, resource, EmitWarning);
            }

            SsaScaffolding.WarnUntrackedKinds(fileSystem, config, resource, EmitWarning);

            if (isFirstSsa)
            {
                SsaScaffolding.UpdateMakefile(fileSystem, boilerplatePath, EmitWarning);
            }
        }

        if (resource.External && !string.IsNullOrWhiteSpace(resource.Package))
        {
            CsprojPackageReferenceUpdater.EnsurePackageReference(fileSystem, config, resource.Package);
        }
    }

    public void PostScaffold()
    {
        if (_resource?.HasApi() == true)
        {
            _generation.Run();
        }
    }

    private void ValidateApi(IConfig config, Resource resource)
    {
        if (!_options.DoApi)
        {
            return;
        }

        if (config.HasResource(resource.Gvk))
        {
            var existing = config.GetResource(resource.Gvk);
            if (existing.HasApi() && !_force)
            {
                throw new InvalidOperationException(
                    $"API resource '{resource.Gvk}' already exists. Use --force to overwrite.");
            }
        }

        if (!config.IsMultiGroup() && config.ResourcesLength() > 0 && !config.HasGroup(resource.Group))
        {
            throw new InvalidOperationException(
                $"Multiple API groups are not allowed in single-group layout (existing group differs from '{resource.Group}'). " +
                "Run 'edit --multigroup' to enable multi-group layout.");
        }
    }

    private void ValidateController(IConfig config, Resource resource)
    {
        if (!_options.DoController)
        {
            return;
        }

        _options.ValidateControllerName(resource, config);

        if (!config.HasResource(resource.Gvk))
        {
            return;
        }

        var existing = config.GetResource(resource.Gvk);
        if (!existing.HasController())
        {
            return;
        }

        var unnamed = string.IsNullOrWhiteSpace(_options.ControllerName);
        var candidateName = _options.ResolveControllerName(resource);

        if (!existing.HasControllerWithName(candidateName))
        {
            if (unnamed && !_options.DoApi)
            {
                throw new InvalidOperationException(
                    $"Resource '{resource.Gvk}' already has controllers defined; pass '--controller-name' to add another controller.");
            }

            return;
        }

        if (!_force)
        {
            throw new InvalidOperationException(
                $"Controller '{candidateName}' already exists for resource '{resource.Gvk}'. Use --force to overwrite.");
        }
    }
}
