using System.Text.RegularExpressions;
using Cubebuilder.Core.Config;
using Cubebuilder.Core.Model;
using KubeMachinery.FileSystem;

namespace Cubebuilder.Plugins.CSharp;

/// <summary>
/// Shared Server-Side Apply (<c>--ssa</c>) scaffolding helpers: group/version package opt-in,
/// sibling kind opt-out, untracked kind warnings, and <c>Makefile</c> <c>applyconfiguration</c>
/// / <c>headerFile</c> management matching upstream Kubebuilder <c>pkg/plugins/golang/v4/scaffolds</c>.
/// </summary>
internal static partial class SsaScaffolding
{
    public const string ApplyConfigurationGenerator = "applyconfiguration";

    public const string ManifestsGeneratorsWithoutSsa = "rbac:roleName=manager-role crd webhook";

    public const string ManifestsHelpWithoutSsa =
        "## Generate WebhookConfiguration, ClusterRole and CustomResourceDefinition objects.";

    public const string ManifestsHelpWithSsa =
        "## Generate WebhookConfiguration, ClusterRole and CustomResourceDefinition objects and ApplyConfiguration types.";

    private const string AcGenerateMarkerHint =
        "Add '// +kubebuilder:ac:generate=true' at file scope above the namespace declaration in " +
        "GroupVersionInfo.cs to enable Server-Side Apply for this group/version.";

    private const string MakefileControllerGenPrefix =
        @"(?m)(^\t[ \t]*(?:[^#\r\n]*?(?:&&|\|\|?|;)[ \t]*)?[@+-]*(?:[^\s=#]+=\S*[ \t]+)*" +
        @"[""']?(?:\$\(CONTROLLER_GEN\)|\$\{CONTROLLER_GEN\}|\S*controller-gen)[""']?" +
        @"(?:(?:[ \t]|\\\r?\n)+[^\s&|;#]+)*?(?:[ \t]|\\\r?\n)+)";

    private const string MakefileArgEnd = @"([ \t;&|\r]|$)";

    private static readonly string[] HeaderFileGenerators = ["object", ApplyConfigurationGenerator];

    [GeneratedRegex(@"(?m)^manifests:[^\r\n]*\r?\n((?:\t.*(?:\r?\n|$))+)", RegexOptions.Compiled)]
    private static partial Regex ManifestsRecipeRegex();

    [GeneratedRegex(@"&&|\|\||;|\|", RegexOptions.Compiled)]
    private static partial Regex ShellCommandSeparatorRegex();

    [GeneratedRegex(
        @"(?m)^(manifests:(?:[ \t]+[^\r\n#]*)?[ \t]*)" +
        @"## Generate WebhookConfiguration, ClusterRole and CustomResourceDefinition objects\." +
        @"(\r?\n)(\t[^\r\n]*?)rbac:roleName=manager-role crd webhook(?=[ \t\\\r]|$)",
        RegexOptions.Compiled)]
    private static partial Regex ManifestsTargetUpdateRegex();

    [GeneratedRegex(@"(?m)^([ \t]*)\[KubebuilderObject\(Root = true\)\]", RegexOptions.Compiled)]
    private static partial Regex ObjectRootAttributeRegex();

    [GeneratedRegex(@"(?m)^([ \t]*)// \+kubebuilder:object:root=true", RegexOptions.Compiled)]
    private static partial Regex ObjectRootCommentRegex();

    public static string ManifestsGeneratorsWithSsa(string boilerplatePath)
    {
        var generator = string.IsNullOrEmpty(boilerplatePath)
            ? ApplyConfigurationGenerator
            : $"{ApplyConfigurationGenerator}:headerFile=\"{boilerplatePath}\"";
        return $"{ManifestsGeneratorsWithoutSsa} {generator}";
    }

    public static bool IsSameApiPackage(IConfig config, Resource a, Resource b)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);

        if (!string.Equals(a.Group, b.Group, StringComparison.Ordinal) ||
            !string.Equals(a.Version, b.Version, StringComparison.Ordinal))
        {
            return false;
        }

        var multiGroup = config.IsMultiGroup();
        return string.Equals(
            CSharpNaming.GetApiDirectory(a, multiGroup),
            CSharpNaming.GetApiDirectory(b, multiGroup),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns <see langword="true"/> when another local API kind in the same group/version directory
    /// already has Server-Side Apply enabled.
    /// </summary>
    public static bool HasSsaInPackage(IConfig config, Resource resource)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(resource);

        foreach (var existing in config.GetResources())
        {
            if (existing.Gvk.IsEqualTo(resource.Gvk))
            {
                continue;
            }

            if (!existing.External && !existing.Core && existing.HasApi() && existing.Api!.Ssa &&
                IsSameApiPackage(config, existing, resource))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> when no other API in the project has Server-Side Apply enabled.
    /// </summary>
    public static bool IsFirstSsaApi(IConfig config, Resource resource)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(resource);

        foreach (var existing in config.GetResources())
        {
            if (existing.Gvk.IsEqualTo(resource.Gvk))
            {
                continue;
            }

            if (existing.HasApi() && existing.Api!.Ssa)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Injects <c>// +kubebuilder:ac:generate=true</c> into an existing <c>GroupVersionInfo.cs</c>
    /// when adding the first SSA API to a pre-existing group/version package.
    /// Warns and continues without modifying customized files.
    /// </summary>
    public static void UpdateGroupVersionInfo(
        IFileSystem fileSystem,
        IConfig config,
        Resource resource,
        Action<string> warn)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(warn);

        var multiGroup = config.IsMultiGroup();
        var gvPath = $"{CSharpNaming.GetApiDirectory(resource, multiGroup)}/GroupVersionInfo.cs";
        if (!fileSystem.FileExists(gvPath))
        {
            warn($"unable to check the '+kubebuilder:ac:generate=true' marker in '{gvPath}': file not found. {AcGenerateMarkerHint}");
            return;
        }

        var content = fileSystem.ReadAllText(gvPath);
        if (content.Contains("+kubebuilder:ac:generate=true", StringComparison.Ordinal))
        {
            return;
        }

        var rootNs = CSharpNaming.GetRootNamespace(config.ProjectName, config.Repository);
        var apiNs = CSharpNaming.GetApiNamespace(rootNs, resource, multiGroup);
        var anchorPattern = $@"(?m)^namespace {Regex.Escape(apiNs)};";
        var match = Regex.Match(content, anchorPattern, RegexOptions.CultureInvariant);
        if (!match.Success)
        {
            warn($"the expected namespace declaration 'namespace {apiNs};' was not found in '{gvPath}'. {AcGenerateMarkerHint}");
            return;
        }

        var newline = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var updated = content.Insert(match.Index, $"// +kubebuilder:ac:generate=true{newline}");
        fileSystem.WriteAllText(gvPath, updated);
    }

    /// <summary>
    /// Adds <c>// +kubebuilder:ac:generate=false</c> to existing non-SSA kinds in the same group/version
    /// package when Server-Side Apply is first enabled in that package.
    /// Warns per kind and continues on missing, inaccessible or customized files.
    /// </summary>
    public static void OptOutExistingKinds(
        IFileSystem fileSystem,
        IConfig config,
        Resource resource,
        Action<string> warn)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(warn);

        const string hint = "Add '// +kubebuilder:ac:generate=false' above the kind to exclude it from Server-Side Apply.";
        var multiGroup = config.IsMultiGroup();
        foreach (var existing in config.GetResources())
        {
            if (existing.Gvk.IsEqualTo(resource.Gvk) ||
                existing.External ||
                existing.Core ||
                !existing.HasApi() ||
                existing.Api!.Ssa ||
                !IsSameApiPackage(config, existing, resource))
            {
                continue;
            }

            var typesPath = $"{CSharpNaming.GetApiDirectory(existing, multiGroup)}/{existing.Kind}.cs";
            string content;
            try
            {
                content = fileSystem.ReadAllText(typesPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warn($"unable to check the '+kubebuilder:ac:generate' marker in '{typesPath}': {ex.Message} {hint}");
                continue;
            }

            if (content.Contains("+kubebuilder:ac:generate", StringComparison.Ordinal))
            {
                continue;
            }

            var newline = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            string updated;
            var attrMatch = ObjectRootAttributeRegex().Match(content);
            if (attrMatch.Success)
            {
                var indent = attrMatch.Groups[1].Value;
                updated = content.Insert(attrMatch.Index, $"{indent}// +kubebuilder:ac:generate=false{newline}");
            }
            else
            {
                var commentMatch = ObjectRootCommentRegex().Match(content);
                if (!commentMatch.Success)
                {
                    warn($"the '[KubebuilderObject(Root = true)]' marker was not found in '{typesPath}'. {hint}");
                    continue;
                }

                var indent = commentMatch.Groups[1].Value;
                var insertPos = commentMatch.Index + commentMatch.Length;
                updated = content.Insert(insertPos, $"{newline}{indent}// +kubebuilder:ac:generate=false");
            }

            try
            {
                fileSystem.WriteAllText(typesPath, updated);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warn($"unable to add the '+kubebuilder:ac:generate=false' marker in '{typesPath}': {ex.Message} {hint}");
            }
        }
    }

    /// <summary>
    /// Warns when the group/version package directory contains untracked C# API files not recorded
    /// in <c>PROJECT</c>, since <c>+kubebuilder:ac:generate=false</c> cannot be injected automatically.
    /// </summary>
    public static void WarnUntrackedKinds(
        IFileSystem fileSystem,
        IConfig config,
        Resource resource,
        Action<string> warn)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(warn);

        var multiGroup = config.IsMultiGroup();
        var pkgDir = CSharpNaming.GetApiDirectory(resource, multiGroup);
        if (!fileSystem.DirectoryExists(pkgDir))
        {
            return;
        }

        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "GroupVersionInfo.cs",
            $"{resource.Kind}.cs"
        };

        foreach (var existing in config.GetResources())
        {
            if (!existing.External && !existing.Core && IsSameApiPackage(config, existing, resource))
            {
                known.Add($"{existing.Kind}.cs");
            }
        }

        foreach (var filePath in fileSystem.EnumerateFiles(pkgDir, "*.cs", SearchOption.TopDirectoryOnly))
        {
            var fileName = Path.GetFileName(filePath);
            if (known.Contains(fileName) ||
                fileName.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("zz_generated", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            warn($"found an API file '{pkgDir}/{fileName}' not tracked in the PROJECT file, likely added manually. " +
                 "The '+kubebuilder:ac:generate=false' marker cannot be added automatically. " +
                 "Review this API. If it should not use Server-Side Apply, add '// +kubebuilder:ac:generate=false' above the kind " +
                 "and remove its '+genclient' markers, if any.");
        }
    }

    /// <summary>
    /// Updates the <c>Makefile</c> <c>manifests</c> target to include <c>applyconfiguration</c>.
    /// Warns and continues if the <c>Makefile</c> is missing or customized.
    /// </summary>
    public static void UpdateMakefile(IFileSystem fileSystem, string boilerplatePath, Action<string> warn)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(warn);

        try
        {
            _ = AddApplyConfigGenToMakefile(fileSystem, "Makefile", boilerplatePath);
        }
        catch (Exception ex)
        {
            warn("unable to update the Makefile 'manifests' target for Server-Side Apply. " +
                 "Add 'applyconfiguration' to its controller-gen command, for example change " +
                 $"'$(CONTROLLER_GEN) {ManifestsGeneratorsWithoutSsa} paths=\"./...\"' to " +
                 $"'$(CONTROLLER_GEN) {ManifestsGeneratorsWithSsa(boilerplatePath)} paths=\"./...\"': {ex.Message}");
        }
    }

    /// <summary>
    /// Reports whether any <c>controller-gen</c> command in the <c>manifests</c> target recipe
    /// already runs <c>applyconfiguration</c>.
    /// </summary>
    public static bool ManifestsRecipeRunsApplyConfig(string makefileContent)
    {
        ArgumentNullException.ThrowIfNull(makefileContent);

        var joined = makefileContent
            .Replace("\\\r\n", " ", StringComparison.Ordinal)
            .Replace("\\\n", " ", StringComparison.Ordinal)
            .Replace("\r\n", "\n", StringComparison.Ordinal);

        foreach (Match recipeMatch in ManifestsRecipeRegex().Matches(joined))
        {
            var recipe = recipeMatch.Groups[1].Value;
            foreach (var rawLine in recipe.Split('\n'))
            {
                var hashIdx = rawLine.IndexOf('#');
                var line = hashIdx >= 0 ? rawLine[..hashIdx] : rawLine;
                foreach (var arg in ExtractControllerGenArgs(line))
                {
                    if (string.Equals(arg, ApplyConfigurationGenerator, StringComparison.Ordinal) ||
                        arg.StartsWith(ApplyConfigurationGenerator + ":", StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Atomically updates the <c>manifests</c> target help comment and recipe to include
    /// <c>applyconfiguration</c>. Returns <see langword="false"/> if already present.
    /// Throws if the file does not exist or cannot be matched without partial edits.
    /// </summary>
    public static bool AddApplyConfigGenToMakefile(IFileSystem fileSystem, string makefilePath, string boilerplatePath)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);

        if (!fileSystem.FileExists(makefilePath))
        {
            throw new FileNotFoundException($"Makefile '{makefilePath}' does not exist.", makefilePath);
        }

        var content = fileSystem.ReadAllText(makefilePath);
        if (ManifestsRecipeRunsApplyConfig(content))
        {
            return false;
        }

        var match = ManifestsTargetUpdateRegex().Match(content);
        if (!match.Success)
        {
            throw new InvalidOperationException(
                $"Failed to locate the default 'manifests' target and generators in '{makefilePath}'.");
        }

        var generatorsWithSsa = ManifestsGeneratorsWithSsa(boilerplatePath).Replace("$", "$$", StringComparison.Ordinal);
        var replacement = $"$1{ManifestsHelpWithSsa}$2$3{generatorsWithSsa}";
        var updated = ManifestsTargetUpdateRegex().Replace(content, replacement, count: 1);
        fileSystem.WriteAllText(makefilePath, updated);
        return true;
    }

    /// <summary>
    /// Updates <c>headerFile</c> on both <c>object</c> and <c>applyconfiguration</c> generators in
    /// <c>controller-gen</c> commands inside <paramref name="makefilePath"/>.
    /// Passing an empty <paramref name="boilerplatePath"/> removes the default boilerplate <c>headerFile</c>
    /// (preserving custom header files). Missing <c>Makefile</c> returns <see langword="false"/>.
    /// </summary>
    public static bool SetMakefileHeaderFile(IFileSystem fileSystem, string makefilePath, string boilerplatePath)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);

        if (!fileSystem.FileExists(makefilePath))
        {
            return false;
        }

        var content = fileSystem.ReadAllText(makefilePath);
        var updated = content;

        foreach (var generator in HeaderFileGenerators)
        {
            var (pattern, replacement) = BuildHeaderFileRewrite(generator, boilerplatePath);
            var regex = new Regex(pattern, RegexOptions.CultureInvariant);
            while (regex.IsMatch(updated))
            {
                updated = regex.Replace(updated, replacement);
            }
        }

        if (string.Equals(updated, content, StringComparison.Ordinal))
        {
            return false;
        }

        fileSystem.WriteAllText(makefilePath, updated);
        return true;
    }

    private static (string Pattern, string Replacement) BuildHeaderFileRewrite(string generator, string boilerplatePath)
    {
        var escapedGen = Regex.Escape(generator);
        if (string.IsNullOrEmpty(boilerplatePath))
        {
            var escapedDefaultBp = Regex.Escape(CSharpPluginConstants.BoilerplatePath);
            var pattern = MakefileControllerGenPrefix + escapedGen +
                          $@":headerFile=[""']?{escapedDefaultBp}[""']?(?:,year=[^\s,;&|]+)?" +
                          MakefileArgEnd;
            return (pattern, $"${{1}}{generator}${{2}}");
        }

        var withHeader = generator == "object"
            ? $"{generator}:headerFile=\"{boilerplatePath}\",year=$(YEAR)"
            : $"{generator}:headerFile=\"{boilerplatePath}\"";
        var escapedReplacement = withHeader.Replace("$", "$$", StringComparison.Ordinal);
        return (MakefileControllerGenPrefix + escapedGen + MakefileArgEnd, $"${{1}}{escapedReplacement}${{2}}");
    }

    private static IEnumerable<string> ExtractControllerGenArgs(string line)
    {
        foreach (var segment in ShellCommandSeparatorRegex().Split(line))
        {
            var trimmed = segment.Trim().TrimStart('@', '-', '+').Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            var fields = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var idx = 0;
            while (idx < fields.Length && fields[idx].Contains('=', StringComparison.Ordinal))
            {
                idx++;
            }

            if (idx >= fields.Length)
            {
                continue;
            }

            var cmd = fields[idx].Trim('"', '\'');
            if (!IsControllerGenCommand(cmd))
            {
                continue;
            }

            for (var i = idx + 1; i < fields.Length; i++)
            {
                yield return fields[i];
            }
        }
    }

    private static bool IsControllerGenCommand(string command)
    {
        if (string.Equals(command, "$(CONTROLLER_GEN)", StringComparison.Ordinal) ||
            string.Equals(command, "${CONTROLLER_GEN}", StringComparison.Ordinal))
        {
            return true;
        }

        var slashIdx = command.LastIndexOfAny(['/', '\\']);
        var fileName = slashIdx >= 0 ? command[(slashIdx + 1)..] : command;
        return string.Equals(fileName, "controller-gen", StringComparison.Ordinal);
    }
}
