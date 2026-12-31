using Cubebuilder.Core.Config;
using Cubebuilder.Core.Machinery;
using Cubebuilder.Core.Plugin;
using Cubebuilder.Plugins.CSharp.V1.Scaffolds;
using Cubebuilder.Plugins.External;
using KubeMachinery.FileSystem;
using KubeMachinery.Validation;

namespace Cubebuilder.Plugins.CSharp.V1;

/// <summary>
/// <c>init</c> subcommand for <see cref="CSharpV1Plugin"/> (<c>csharp.cubebuilder.io/v1</c>).
/// </summary>
public sealed class CSharpV1InitSubcommand : IInitSubcommand
{
    private IConfig? _config;
    private string _domain = string.Empty;
    private string _repo = string.Empty;
    private string _projectName = string.Empty;
    private string _owner = string.Empty;
    private string _license = CSharpPluginConstants.DefaultLicense;
    private string _licenseFile = string.Empty;
    private bool _fetchDeps = true;
    private bool _force;
    private bool _namespaced;
    private bool _multiGroup;
    private bool _skipDotnetVersionCheck;
    private string _runtimeVersion = CSharpPluginConstants.DefaultRuntimeVersion;
    private string? _customLicenseContent;
    private string? _osWorkingDirectory;
    private string? _solutionPath;

    public void UpdateMetadata(CommandMetadata cliMeta, SubcommandMetadata subcmdMeta)
    {
        var cmd = string.IsNullOrWhiteSpace(cliMeta.CommandName) ? "cubebuilder" : cliMeta.CommandName;
        subcmdMeta.Description =
            "Initialize a new C#/.NET Kubernetes operator project including .csproj, .slnx, Program.cs, Makefile, Dockerfile, CI workflows, and test project.";
        subcmdMeta.Examples =
            $"  # Initialize a new C# operator project\n" +
            $"  {cmd} init --domain example.org --project-name my-operator\n\n" +
            $"  # Initialize with namespace-scoped mode and custom owner\n" +
            $"  {cmd} init --domain example.org --project-name my-operator --namespaced --owner \"Acme Corp\"";
    }

    public void BindFlags(PluginFlagSet flags)
    {
        ArgumentNullException.ThrowIfNull(flags);

        flags.AddString(
            "domain",
            defaultValue: string.Empty,
            description: "Domain for your APIs (e.g., example.org)",
            onSet: v => _domain = v);

        flags.AddString(
            "repo",
            defaultValue: string.Empty,
            description: "Repository or root module identifier (e.g., github.com/user/my-operator)",
            onSet: v => _repo = v);

        flags.AddString(
            "project-name",
            defaultValue: string.Empty,
            description: "Name of this project (used for the C# RootNamespace, .csproj, and .slnx)",
            onSet: v => _projectName = v);

        flags.AddString(
            "owner",
            defaultValue: string.Empty,
            description: "Owner name for copyright license headers",
            onSet: v => _owner = v);

        flags.AddString(
            "license",
            defaultValue: CSharpPluginConstants.DefaultLicense,
            description: "License header to use for boilerplate (apache2 or none)",
            onSet: v => _license = v);

        flags.AddString(
            "license-file",
            defaultValue: string.Empty,
            description: "Path to custom license header file; content copied to hack/boilerplate.cs.txt (overrides --license)",
            onSet: v => _licenseFile = v);

        flags.AddBool(
            "fetch-deps",
            defaultValue: true,
            description: "Restore NuGet dependencies after scaffolding (enabled by default; use --fetch-deps=false to disable)",
            onSet: v => _fetchDeps = v);

        flags.AddBool(
            "force",
            defaultValue: false,
            description: "Allow initializing over pre-existing scaffolded project files (Program.cs, Makefile, .csproj)",
            onSet: v => _force = v);

        flags.AddBool(
            "namespaced",
            defaultValue: false,
            description: "If set, enable namespace-scoped deployment instead of cluster-scoped",
            onSet: v => _namespaced = v);

        flags.AddBool(
            "multigroup",
            defaultValue: false,
            description: "If set, enable multi-group layout (organize APIs and controllers by group)",
            onSet: v => _multiGroup = v);

        flags.AddBool(
            "skip-dotnet-version-check",
            defaultValue: false,
            description: "If set, skip .NET SDK version check",
            onSet: v => _skipDotnetVersionCheck = v);

        flags.AddString(
            "runtime-version",
            defaultValue: CSharpPluginConstants.DefaultRuntimeVersion,
            description: "NuGet package version for Cubebuilder.KubeMachinery and Cubebuilder.ControllerRuntime",
            onSet: v => _runtimeVersion = string.IsNullOrWhiteSpace(v) ? CSharpPluginConstants.DefaultRuntimeVersion : v.Trim());
    }

    public void InjectConfig(IConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));

        if (!string.IsNullOrWhiteSpace(_domain))
        {
            _config.Domain = _domain.Trim();
        }
        else if (string.IsNullOrWhiteSpace(_config.Domain))
        {
            _config.Domain = CSharpPluginConstants.DefaultDomain;
        }

        if (!string.IsNullOrWhiteSpace(_projectName))
        {
            _config.ProjectName = _projectName.Trim();
        }
        else if (string.IsNullOrWhiteSpace(_config.ProjectName) && !string.IsNullOrWhiteSpace(_repo))
        {
            _config.ProjectName = DeriveProjectNameFromRepo(_repo);
        }

        if (!string.IsNullOrWhiteSpace(_repo))
        {
            _config.Repository = _repo.Trim();
        }
        else if (string.IsNullOrWhiteSpace(_config.Repository) && !string.IsNullOrWhiteSpace(_config.ProjectName))
        {
            _config.Repository = CSharpNaming.GetRootNamespace(_config.ProjectName, _repo);
        }

        if (_namespaced)
        {
            _config.SetNamespaced();
        }

        if (_multiGroup)
        {
            _config.SetMultiGroup();
        }
    }

    public void PreScaffold(IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);

        _licenseFile = _licenseFile.Trim();
        if (!string.IsNullOrEmpty(_licenseFile))
        {
            _customLicenseContent = BoilerplateHelper.ReadAndValidateLicenseFile(fileSystem, _licenseFile);
        }
        else
        {
            BoilerplateHelper.ValidateLicense(_license);
            _customLicenseContent = null;
        }

        EnsureProjectNameAndRepository(fileSystem);

        if (!_force)
        {
            CheckPreExistingProjectFiles(fileSystem);
        }

        if (!_skipDotnetVersionCheck)
        {
            CheckDotnetSdk(fileSystem);
        }
    }

    private void CheckPreExistingProjectFiles(IFileSystem fileSystem)
    {
        string[] blockedFiles = [CSharpPluginConstants.ProgramPath, "Makefile"];
        foreach (var file in blockedFiles)
        {
            if (fileSystem.FileExists(file))
            {
                throw new InvalidOperationException(
                    $"Target directory already contains scaffolded file '{file}'. " +
                    "Run 'init' in an empty directory or pass --force to overwrite.");
            }
        }

        var existingCsproj = fileSystem.EnumerateFiles(".", "*.csproj", SearchOption.TopDirectoryOnly).FirstOrDefault();
        if (existingCsproj is not null)
        {
            throw new InvalidOperationException(
                $"Target directory already contains project file '{Path.GetFileName(existingCsproj)}'. " +
                "Run 'init' in an empty directory or pass --force to overwrite.");
        }
    }

    private static void CheckDotnetSdk(IFileSystem fileSystem)
    {
        const string diagnostic = "The .NET 11 SDK or later is required for C# operator scaffolding. " +
            "Pass --skip-dotnet-version-check to bypass this check.";
        ExternalProcessResult result;
        try
        {
            result = DefaultExternalProcessRunner.Instance.Run("dotnet", "", ["--version"], fileSystem.GetCurrentDirectory());
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or TimeoutException)
        {
            throw new InvalidOperationException(diagnostic, ex);
        }

        var version = result.StandardOutput.Trim();
        if (!result.Succeeded || !int.TryParse(version.Split('.')[0], out var major) || major < 11)
        {
            throw new InvalidOperationException($"{diagnostic} Detected SDK: {(result.Succeeded ? version : result.StandardError.Trim())}");
        }
    }

    public void Scaffold(IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        var config = _config ?? throw new InvalidOperationException("InjectConfig must be called before Scaffold.");

        EnsureProjectNameAndRepository(fileSystem);

        var useLicenseNone = string.IsNullOrEmpty(_licenseFile) &&
                             string.Equals(BoilerplateHelper.NormalizeLicense(_license), BoilerplateHelper.LicenseNone, StringComparison.Ordinal);

        if (!useLicenseNone)
        {
            var boilerplateTemplate = new BoilerplateTemplate
            {
                License = _license,
                Owner = _owner,
                CustomContent = _customLicenseContent,
                Force = _force
            };

            var boilerplateEngine = new ScaffoldEngine(fileSystem, config);
            boilerplateEngine.Execute(boilerplateTemplate);
        }

        var boilerplate = useLicenseNone ? string.Empty : BoilerplateHelper.ReadBoilerplate(fileSystem);
        var rootNamespace = CSharpNaming.GetRootNamespace(config.ProjectName, config.Repository);
        var runtimeVersion = string.IsNullOrWhiteSpace(_runtimeVersion)
            ? CSharpPluginConstants.DefaultRuntimeVersion
            : _runtimeVersion;

        _osWorkingDirectory = fileSystem is OsFileSystem ? fileSystem.GetCurrentDirectory() : null;
        _solutionPath = $"{rootNamespace}.slnx";

        var engine = new ScaffoldEngine(fileSystem, config, boilerplate);
        engine.Execute(
            new CsprojTemplate
            {
                RootNamespace = rootNamespace,
                RuntimeVersion = runtimeVersion,
                Force = _force
            },
            new TestCsprojTemplate
            {
                RootNamespace = rootNamespace
            },
            new SlnxTemplate
            {
                RootNamespace = rootNamespace
            },
            new OperatorJsonContextTemplate { Force = _force },
            new ProgramTemplate
            {
                Force = _force
            },
            new MakefileTemplate
            {
                RootNamespace = rootNamespace,
                ControllerGenVersion = runtimeVersion,
                BoilerplatePath = useLicenseNone ? string.Empty : CSharpPluginConstants.BoilerplatePath,
                Force = _force
            },
            new DockerfileTemplate
            {
                RootNamespace = rootNamespace,
                Force = _force
            },
            new EnvTestSuiteTemplate
            {
                RootNamespace = rootNamespace,
                Force = _force
            },
            new E2eTestTemplate
            {
                RootNamespace = rootNamespace,
                Force = _force
            },
            new TestWorkflowTemplate
            {
                Force = _force
            },
            new LintWorkflowTemplate
            {
                Force = _force
            },
            new TestE2eWorkflowTemplate
            {
                Force = _force
            },
            new GitIgnoreTemplate(),
            new DockerIgnoreTemplate(),
            new ReadmeTemplate
            {
                RootNamespace = rootNamespace
            });
    }

    public void PostScaffold()
    {
        if (!_fetchDeps || string.IsNullOrWhiteSpace(_osWorkingDirectory) || string.IsNullOrWhiteSpace(_solutionPath))
        {
            return;
        }

        var result = PluginUtil.RunCommandAsync("dotnet", ["restore", _solutionPath, "-m:4", "-nr:false"], _osWorkingDirectory)
            .GetAwaiter()
            .GetResult();
        if (!result.Succeeded)
        {
            throw new InvalidOperationException(
                $"dotnet restore failed with exit code {result.ExitCode}. {result.StandardOutput} {result.StandardError}".Trim());
        }
    }

    private void EnsureProjectNameAndRepository(IFileSystem fileSystem)
    {
        if (_config is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_config.ProjectName))
        {
            var dirName = Path.GetFileName(fileSystem.GetCurrentDirectory().TrimEnd('/', '\\')).ToLowerInvariant();
            _config.ProjectName = !string.IsNullOrWhiteSpace(dirName)
                ? dirName
                : CSharpPluginConstants.DefaultProjectName;
        }

        if (KubeValidation.IsDns1123Label(_config.ProjectName).Count > 0 ||
            KubeValidation.IsDns1123Label($"{_config.ProjectName}-system").Count > 0)
        {
            throw new ArgumentException($"Invalid project name '{_config.ProjectName}'. Both the project name and its -system namespace must be DNS-1123 labels of at most 63 characters.");
        }

        if (string.IsNullOrWhiteSpace(_config.Repository))
        {
            _config.Repository = CSharpNaming.GetRootNamespace(_config.ProjectName, _repo);
        }
    }

    private static string DeriveProjectNameFromRepo(string repo)
    {
        var parts = repo.Trim().Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 ? parts[^1] : CSharpPluginConstants.DefaultProjectName;
    }
}
