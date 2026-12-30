using System.Text.RegularExpressions;
using Cubebuilder.Core.Config;
using Cubebuilder.Core.Machinery;
using Cubebuilder.Core.Plugin;
using Cubebuilder.Plugins.CSharp.V1.Scaffolds;
using KubeMachinery.FileSystem;

namespace Cubebuilder.Plugins.CSharp.V1;

/// <summary>
/// <c>edit</c> subcommand for <see cref="CSharpV1Plugin"/> (<c>csharp.cubebuilder.io/v1</c>).
/// </summary>
public sealed partial class CSharpV1EditSubcommand : IEditSubcommand, IWarningAware
{
    private IConfig? _config;
    private PluginFlagSet? _flags;
    private Action<string>? _warn;
    private bool _multiGroup;
    private bool _namespaced;
    private string _license = string.Empty;
    private string _licenseFile = string.Empty;
    private string _owner = string.Empty;
    private string? _customLicenseContent;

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
        subcmdMeta.Description = "Edit project configuration to enable or disable multi-group/namespace-scoped layout or update license boilerplate.";
        subcmdMeta.Examples =
            $"  # Enable multi-group layout\n" +
            $"  {cmd} edit --multigroup\n\n" +
            $"  # Update license header\n" +
            $"  {cmd} edit --license apache2 --owner \"Acme Corp\"\n\n" +
            $"  # Disable multi-group layout\n" +
            $"  {cmd} edit --multigroup=false";
    }

    public void BindFlags(PluginFlagSet flags)
    {
        _flags = flags ?? throw new ArgumentNullException(nameof(flags));

        flags.AddBool(
            "multigroup",
            defaultValue: false,
            description: "Enable or disable multi-group layout (organize APIs and controllers by group)",
            onSet: v => _multiGroup = v);

        flags.AddBool(
            "namespaced",
            defaultValue: false,
            description: "Enable or disable namespace-scoped deployment",
            onSet: v => _namespaced = v);

        flags.AddBool(
            "force",
            defaultValue: false,
            description: "Overwrite scaffolded files when applying configuration changes");

        flags.AddString(
            "license",
            defaultValue: string.Empty,
            description: "License header to use for boilerplate (apache2 or none)",
            onSet: v => _license = v);

        flags.AddString(
            "license-file",
            defaultValue: string.Empty,
            description: "Path to custom license header file; content copied to hack/boilerplate.cs.txt",
            onSet: v => _licenseFile = v);

        flags.AddString(
            "owner",
            defaultValue: string.Empty,
            description: "Owner name for copyright license headers",
            onSet: v => _owner = v);
    }

    public void InjectConfig(IConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        if (_namespaced) CSharpProjectSettings.ValidateNamespacedEdit(config);
    }

    public void PreScaffold(IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);

        _licenseFile = _licenseFile.Trim();
        if (!string.IsNullOrEmpty(_licenseFile))
        {
            _customLicenseContent = BoilerplateHelper.ReadAndValidateLicenseFile(fileSystem, _licenseFile);
        }
        else if (!string.IsNullOrWhiteSpace(_license))
        {
            BoilerplateHelper.ValidateLicense(_license);
            _customLicenseContent = null;
        }
    }

    public void Scaffold(IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        var config = _config ?? throw new InvalidOperationException("InjectConfig must be called before Scaffold.");

        if (_flags?.Find("license")?.IsSet == true ||
            _flags?.Find("license-file")?.IsSet == true ||
            _flags?.Find("owner")?.IsSet == true)
        {
            UpdateBoilerplate(fileSystem, config);
        }

        var multiGroupFlag = _flags?.Find("multigroup");
        if (multiGroupFlag is null || multiGroupFlag.IsSet)
        {
            if (_multiGroup)
            {
                config.SetMultiGroup();
            }
            else if (multiGroupFlag is not null)
            {
                config.ClearMultiGroup();
            }
        }

        var namespacedFlag = _flags?.Find("namespaced");
        if (namespacedFlag is not null && namespacedFlag.IsSet)
        {
            if (_namespaced)
            {
                config.SetNamespaced();
            }
            else
            {
                config.ClearNamespaced();
            }

            UpdateProgramForNamespacedScope(fileSystem, _namespaced);
            UpdateControllerRbac(fileSystem, config.ProjectName, _namespaced);
        }
    }

    private void UpdateBoilerplate(IFileSystem fileSystem, IConfig config)
    {
        if (string.IsNullOrWhiteSpace(_licenseFile) &&
            !string.IsNullOrWhiteSpace(_license) &&
            string.Equals(BoilerplateHelper.NormalizeLicense(_license), BoilerplateHelper.LicenseNone, StringComparison.Ordinal))
        {
            if (fileSystem.FileExists(CSharpPluginConstants.BoilerplatePath))
            {
                fileSystem.DeleteFile(CSharpPluginConstants.BoilerplatePath);
            }

            UpdateMakefileHeaderFile(fileSystem, hasBoilerplate: false);
            return;
        }

        var customContent = _customLicenseContent;
        if (customContent is null && !string.IsNullOrWhiteSpace(_licenseFile))
        {
            customContent = BoilerplateHelper.ReadAndValidateLicenseFile(fileSystem, _licenseFile);
        }

        var effectiveLicense = string.IsNullOrWhiteSpace(_license)
            ? CSharpPluginConstants.DefaultLicense
            : _license;

        var bpTemplate = new BoilerplateTemplate
        {
            License = effectiveLicense,
            Owner = _owner,
            CustomContent = customContent,
            Force = true
        };

        var engine = new ScaffoldEngine(fileSystem, config);
        engine.Execute(bpTemplate);
        UpdateMakefileHeaderFile(fileSystem, hasBoilerplate: true);
    }

    private void UpdateMakefileHeaderFile(IFileSystem fileSystem, bool hasBoilerplate)
    {
        try
        {
            _ = SsaScaffolding.SetMakefileHeaderFile(
                fileSystem,
                "Makefile",
                hasBoilerplate ? CSharpPluginConstants.BoilerplatePath : string.Empty);
        }
        catch (Exception ex)
        {
            EmitWarning(
                "unable to update the controller-gen headerFile in the Makefile. " +
                $"The 'object' and 'applyconfiguration' generators should set headerFile only when {CSharpPluginConstants.BoilerplatePath} exists: {ex.Message}");
        }
    }

    [GeneratedRegex(@"(?m)^[ \t]*\[KubebuilderRbac\((?<args>[^()]*)\)\]")]
    private static partial Regex RbacAttribute();

    [GeneratedRegex(@",\s*Namespace\s*=\s*""(?<ns>[^""]*)""")]
    private static partial Regex NamespaceArgument();

    private static void UpdateControllerRbac(IFileSystem fs, string projectName, bool namespaced)
    {
        if (!fs.DirectoryExists("Controllers")) return;

        var systemNamespace = $"{projectName}-system";
        foreach (var path in fs.EnumerateFiles("Controllers", "*.cs", SearchOption.AllDirectories))
        {
            var source = fs.ReadAllText(path);
            var updated = RbacAttribute().Replace(source, match =>
            {
                var clause = NamespaceArgument().Match(match.Value);
                if (namespaced && !clause.Success)
                {
                    return match.Value.Insert(match.Length - 2, $", Namespace = \"{systemNamespace}\"");
                }

                // Leave explicitly scoped permissions for other namespaces untouched.
                return !namespaced && clause.Success && clause.Groups["ns"].Value == systemNamespace
                    ? match.Value.Remove(clause.Index, clause.Length)
                    : match.Value;
            });

            if (updated != source) fs.WriteAllText(path, updated);
        }
    }

    internal static void UpdateProgramForNamespacedScope(IFileSystem fileSystem, bool namespaced)
    {
        if (!fileSystem.FileExists(CSharpPluginConstants.ProgramPath))
        {
            return;
        }

        var content = fileSystem.ReadAllText(CSharpPluginConstants.ProgramPath);
        var usesCrLf = content.Contains("\r\n", StringComparison.Ordinal);
        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal);

        const string cacheUsing = "using ControllerRuntime.Cache;\n";
        const string cacheOptionsProp = "    CacheOptions = cacheOptions,\n";

        if (namespaced)
        {
            if (!normalized.Contains("using ControllerRuntime.Cache;", StringComparison.Ordinal)
                && normalized.Contains("using ControllerRuntime;\n", StringComparison.Ordinal))
            {
                normalized = normalized.Replace(
                    "using ControllerRuntime;\n",
                    $"using ControllerRuntime;\n{cacheUsing}",
                    StringComparison.Ordinal);
            }

            if (!normalized.Contains(ProgramTemplate.ScopeStart, StringComparison.Ordinal)
                && normalized.Contains("var managerOptions = new ManagerOptions", StringComparison.Ordinal))
            {
                normalized = normalized.Replace(
                    "var managerOptions = new ManagerOptions",
                    $"{ProgramTemplate.CacheBlock}var managerOptions = new ManagerOptions",
                    StringComparison.Ordinal);
            }

            if (!normalized.Contains("CacheOptions = cacheOptions", StringComparison.Ordinal)
                && normalized.Contains("    Scheme = scheme,\n", StringComparison.Ordinal))
            {
                normalized = normalized.Replace(
                    "    Scheme = scheme,\n",
                    $"    Scheme = scheme,\n{cacheOptionsProp}",
                    StringComparison.Ordinal);
            }
        }
        else
        {
            const string start = ProgramTemplate.ScopeStart;
            const string end = ProgramTemplate.ScopeEnd;
            var first = normalized.IndexOf(start, StringComparison.Ordinal);
            if (first >= 0)
            {
                var last = normalized.IndexOf(end, first, StringComparison.Ordinal);
                if (last < 0) throw new InvalidOperationException("Missing end of namespace scope in Program.cs.");
                normalized = normalized[..first] + normalized[(last + end.Length)..].TrimStart('\n');
            }

            normalized = normalized
                .Replace(cacheUsing, string.Empty, StringComparison.Ordinal)
                .Replace(cacheOptionsProp, string.Empty, StringComparison.Ordinal);
        }

        var finalContent = usesCrLf ? normalized.Replace("\n", "\r\n", StringComparison.Ordinal) : normalized;
        fileSystem.WriteAllText(CSharpPluginConstants.ProgramPath, finalContent);
    }
}
