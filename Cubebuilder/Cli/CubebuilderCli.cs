using System.CommandLine;
using System.CommandLine.Help;
using Cubebuilder.Core.Config;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;
using Cubebuilder.Plugins.CSharp;
using Cubebuilder.Plugins.External;
using KubeMachinery.FileSystem;
using KubeMachinery.Schema;
using Microsoft.Extensions.Logging;

namespace Cubebuilder.Cli;

/// <summary>
/// Main <c>cubebuilder</c> CLI orchestrator implementing Kubebuilder's 2-phase resolution:
/// pre-parsing <c>--plugins</c> / <c>--project-version</c> (and <c>PROJECT</c> when present),
/// dynamically binding plugin flags via <see cref="PluginFlagBinder"/>, and executing
/// plugin lifecycle hooks in order.
/// </summary>
public sealed class CubebuilderCli
{
    private sealed record PreParsedArgs(
        IReadOnlyList<string> PluginKeys,
        string? ProjectVersionRaw,
        string? TopCommand,
        string? SubCommand,
        bool IsHelpCommand = false,
        IReadOnlyList<string>? HelpTopics = null);

    private sealed record ResolutionState(
        ProjectVersion ProjectVersion,
        IReadOnlyList<string> PluginKeys,
        IReadOnlyList<IPlugin> ResolvedPlugins,
        Exception? ResolutionError,
        string? ActiveCommand = null);

    private sealed record BoundSubcommand(
        string Key,
        string ConfigKey,
        ISubcommand Subcommand,
        PluginFlagSet FlagSet);

    private sealed record BuiltCommandTree(
        RootCommand Root,
        HashSet<Command> PluginCommands,
        Dictionary<Command, Exception> BindErrors);

    private readonly CubebuilderCliOptions _options;

    public CubebuilderCli(CubebuilderCliOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>
    /// Creates the default <c>cubebuilder</c> CLI with all built-in plugins registered.
    /// </summary>
    public static CubebuilderCli CreateDefault(
        IFileSystem? fileSystem = null,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        IGitCommandRunner? gitRunner = null,
        string? externalPluginsPath = null,
        IExternalProcessRunner? externalProcessRunner = null,
        bool discoverExternalPlugins = true,
        Func<string, IFileSystem, int>? versionedScaffoldRunner = null,
        Func<IFileSystem, int>? postGenerateRunner = null)
    {
        var builder = CubebuilderCliBuilder.CreateDefaultBuilder();
        if (fileSystem is not null)
        {
            builder.WithFileSystem(fileSystem);
        }

        if (stdout is not null || stderr is not null)
        {
            builder.WithOutput(stdout ?? Console.Out, stderr ?? Console.Error);
        }

        if (gitRunner is not null)
        {
            builder.WithGitRunner(gitRunner);
        }

        builder.WithExternalPlugins(externalPluginsPath, externalProcessRunner, discoverExternalPlugins);

        if (versionedScaffoldRunner is not null)
        {
            builder.WithVersionedScaffoldRunner(versionedScaffoldRunner);
        }

        if (postGenerateRunner is not null)
        {
            builder.WithPostGenerateRunner(postGenerateRunner);
        }

        return builder.Build();
    }

    public int Run(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        var earlyExit = PrepareInvocation(args, out var parseResult, out var invocationConfig);
        if (earlyExit.HasValue)
        {
            return earlyExit.Value;
        }

        try
        {
            return parseResult.Invoke(invocationConfig);
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
    }

    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        cancellationToken.ThrowIfCancellationRequested();

        var earlyExit = PrepareInvocation(args, out var parseResult, out var invocationConfig);
        if (earlyExit.HasValue)
        {
            return earlyExit.Value;
        }

        try
        {
            return await parseResult.InvokeAsync(invocationConfig, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
    }

    private int? PrepareInvocation(
        string[] args,
        out ParseResult parseResult,
        out InvocationConfiguration invocationConfig)
    {
        var preParsed = PreParseArguments(args);
        var availablePlugins = _options.CollectAvailablePlugins();
        var resolution = ResolvePluginsForInvocation(preParsed, availablePlugins);

        var activeCommand = preParsed.TopCommand == "create" ? preParsed.SubCommand : preParsed.TopCommand;
        var commandTree = BuildRootCommand(resolution with { ActiveCommand = activeCommand });

        invocationConfig = new InvocationConfiguration
        {
            Output = _options.Stdout,
            Error = _options.Stderr,
            EnableDefaultExceptionHandler = false
        };

        if (preParsed.IsHelpCommand)
        {
            var topics = preParsed.HelpTopics ?? [];
            if (!TryValidateHelpTopics(commandTree.Root, topics))
            {
                parseResult = commandTree.Root.Parse(Array.Empty<string>());
                return Fail($"Unknown help topic '{string.Join(' ', topics)}'.");
            }

            args = RewriteHelpArgs(args, topics);
        }

        parseResult = commandTree.Root.Parse(args);

        // Unmask plugin resolution and flag-binding errors that would otherwise be hidden
        // behind System.CommandLine's "Unrecognized command or argument" parse errors.
        if (parseResult.Errors.Count > 0)
        {
            var targetCommand = parseResult.CommandResult.Command;
            if (commandTree.BindErrors.TryGetValue(targetCommand, out var bindErr))
            {
                return Fail(bindErr.Message);
            }

            if (resolution.ResolutionError is not null && commandTree.PluginCommands.Contains(targetCommand))
            {
                return Fail(resolution.ResolutionError.Message);
            }
        }

        return null;
    }

    private static bool TryValidateHelpTopics(RootCommand root, IReadOnlyList<string> topics)
    {
        Command current = root;
        foreach (var topic in topics)
        {
            var next = current.Subcommands.FirstOrDefault(
                c => string.Equals(c.Name, topic, StringComparison.Ordinal));
            if (next is null)
            {
                return false;
            }

            current = next;
        }

        return true;
    }

    private static string[] RewriteHelpArgs(string[] originalArgs, IReadOnlyList<string> topics)
    {
        var rewritten = new List<string>(originalArgs.Length + 1);
        for (var i = 0; i < originalArgs.Length; i++)
        {
            var arg = originalArgs[i];
            if (arg is "--plugins" or "--project-version")
            {
                rewritten.Add(arg);
                if (i + 1 < originalArgs.Length && !originalArgs[i + 1].StartsWith('-'))
                {
                    rewritten.Add(originalArgs[++i]);
                }

                continue;
            }

            if (arg.StartsWith("--plugins=", StringComparison.Ordinal) ||
                arg.StartsWith("--project-version=", StringComparison.Ordinal))
            {
                rewritten.Add(arg);
            }
        }

        rewritten.AddRange(topics);
        rewritten.Add("--help");
        return rewritten.ToArray();
    }

    private ResolutionState ResolvePluginsForInvocation(
        PreParsedArgs preParsed,
        IReadOnlyList<IPlugin> availablePlugins)
    {
        var skipConfigRead = IsInitOrUtilityCommand(preParsed.TopCommand);
        IConfig? projectConfig = null;
        Exception? configLoadError = null;

        if (!skipConfigRead && _options.FileSystem.FileExists(YamlConfigStore.DefaultFileName))
        {
            try
            {
                var store = new YamlConfigStore(_options.FileSystem);
                store.Load();
                projectConfig = store.Config;
            }
            catch (Exception ex)
            {
                configLoadError = ex;
            }
        }

        ProjectVersion projectVersion;
        try
        {
            if (!string.IsNullOrWhiteSpace(preParsed.ProjectVersionRaw))
            {
                projectVersion = ProjectVersion.Parse(preParsed.ProjectVersionRaw);
                projectVersion.Validate();
            }
            else if (projectConfig is not null && projectConfig.Version.IsSet)
            {
                projectVersion = projectConfig.Version;
            }
            else
            {
                projectVersion = _options.DefaultProjectVersion;
            }
        }
        catch (Exception ex)
        {
            return new ResolutionState(_options.DefaultProjectVersion, [], [], ex);
        }

        IReadOnlyList<string> pluginKeys;
        if (preParsed.PluginKeys.Count > 0)
        {
            pluginKeys = preParsed.PluginKeys;
        }
        else if (projectConfig is not null && projectConfig.PluginChain.Count > 0)
        {
            pluginKeys = projectConfig.PluginChain;
        }
        else if (_options.DefaultPlugins.TryGetValue(projectVersion, out var defaults))
        {
            pluginKeys = defaults;
        }
        else
        {
            pluginKeys = [];
        }

        if (configLoadError is not null && preParsed.PluginKeys.Count == 0)
        {
            return new ResolutionState(projectVersion, pluginKeys, [], configLoadError);
        }

        if (pluginKeys.Count == 0)
        {
            return new ResolutionState(projectVersion, [], [], null);
        }

        try
        {
            var resolved = PluginFilter.ResolvePlugins(availablePlugins, pluginKeys, projectVersion);
            return new ResolutionState(projectVersion, pluginKeys, resolved, null);
        }
        catch (Exception ex)
        {
            return new ResolutionState(projectVersion, pluginKeys, [], ex);
        }
    }

    private BuiltCommandTree BuildRootCommand(ResolutionState resolution)
    {
        var root = new RootCommand(_options.Description);
        ConfigureHelpAction(root);

        var pluginsOption = new Option<string[]>("--plugins")
        {
            Description = "Comma-separated list of plugin keys to use (defaults to PROJECT layout or CLI defaults).",
            Recursive = true,
            AllowMultipleArgumentsPerToken = false
        };

        var projectVersionOption = new Option<string>("--project-version")
        {
            Description = "Project configuration version (e.g., 3).",
            Recursive = true
        };

        root.Add(pluginsOption);
        root.Add(projectVersionOption);

        // Pass all recursive root options (including built-in HelpOption: -h, -?, --help)
        // so plugins cannot shadow built-in help or global flags.
        var inheritedOptions = root.Options
            .Where(o => o.Recursive || o is HelpOption)
            .ToArray();

        var pluginCommands = new HashSet<Command>();
        var bindErrors = new Dictionary<Command, Exception>();

        root.Add(BuildInitCommand(resolution, inheritedOptions, pluginCommands, bindErrors));
        root.Add(BuildCreateCommand(resolution, inheritedOptions, pluginCommands, bindErrors));
        root.Add(BuildEditCommand(resolution, inheritedOptions, pluginCommands, bindErrors));
        root.Add(BuildAlphaCommand());
        root.Add(BuildVersionCommand());

        if (_options.EnableCompletion)
        {
            root.Add(BuildCompletionCommand(root));
        }

        return new BuiltCommandTree(root, pluginCommands, bindErrors);
    }

    private Command BuildInitCommand(
        ResolutionState resolution,
        Option[] inheritedOptions,
        HashSet<Command> pluginCommands,
        Dictionary<Command, Exception> bindErrors)
    {
        var cmd = new Command("init", "Initialize a new Cubebuilder project.");
        pluginCommands.Add(cmd);

        var subcommands = CollectSubcommands(
            resolution.ResolvedPlugins,
            static p => p is IInitPlugin,
            static p => ((IInitPlugin)p).GetInitSubcommand());

        var binder = new PluginFlagBinder(cmd, inheritedOptions);
        var bound = BindSubcommands(cmd, subcommands, binder, resolution.ActiveCommand, out var bindError);
        if (bindError is not null)
        {
            bindErrors[cmd] = bindError;
        }

        cmd.SetAction(parseResult =>
        {
            if (resolution.ResolutionError is not null)
            {
                return Fail(resolution.ResolutionError.Message);
            }

            if (bindError is not null)
            {
                return Fail(bindError.Message);
            }

            if (bound.Count == 0)
            {
                return Fail("Resolved plugins do not provide any init subcommand.");
            }

            if (_options.FileSystem.FileExists(YamlConfigStore.DefaultFileName))
            {
                return Fail(
                    $"Configuration already exists at '{YamlConfigStore.DefaultFileName}': 'init' cannot overwrite an existing project.");
            }

            EmitDeprecationWarnings(resolution.ResolvedPlugins, static p => p is IInitPlugin);

            try
            {
                ApplyArguments(binder, bound, parseResult);

                var store = new YamlConfigStore(_options.FileSystem);
                store.New(resolution.ProjectVersion);
                var config = store.Config!;
                config.CliVersion = _options.CliVersion;
                var activeChain = resolution.ResolvedPlugins.Select(PluginKey.KeyFor).ToArray();
                config.SetPluginChain(activeChain);

                ExecuteLifecycle(bound, config, resource: null, activeChain, store.Save);
                return 0;
            }
            catch (Exception ex)
            {
                return Fail(ex.Message);
            }
        });

        return cmd;
    }

    private Command BuildCreateCommand(
        ResolutionState resolution,
        Option[] inheritedOptions,
        HashSet<Command> pluginCommands,
        Dictionary<Command, Exception> bindErrors)
    {
        var createCmd = new Command("create", "Scaffold a Kubernetes API or webhook.");
        ConfigureHelpAction(createCmd);
        createCmd.Add(BuildCreateApiCommand(resolution, inheritedOptions, pluginCommands, bindErrors));
        createCmd.Add(BuildCreateWebhookCommand(resolution, inheritedOptions, pluginCommands, bindErrors));
        return createCmd;
    }

    private Command BuildCreateApiCommand(
        ResolutionState resolution,
        Option[] inheritedOptions,
        HashSet<Command> pluginCommands,
        Dictionary<Command, Exception> bindErrors)
    {
        var cmd = new Command("api", "Scaffold a Kubernetes API and/or controller.");
        pluginCommands.Add(cmd);
        var (groupOpt, versionOpt, kindOpt, pluralOpt, domainOpt) = AddResourceOptions(cmd);

        var subcommands = CollectSubcommands(
            resolution.ResolvedPlugins,
            static p => p is ICreateApiPlugin,
            static p => ((ICreateApiPlugin)p).GetCreateApiSubcommand());

        var binder = new PluginFlagBinder(cmd, inheritedOptions);
        var bound = BindSubcommands(cmd, subcommands, binder, resolution.ActiveCommand, out var bindError);
        if (bindError is not null)
        {
            bindErrors[cmd] = bindError;
        }

        cmd.SetAction(parseResult =>
        {
            if (resolution.ResolutionError is not null)
            {
                return Fail(resolution.ResolutionError.Message);
            }

            if (bindError is not null)
            {
                return Fail(bindError.Message);
            }

            if (bound.Count == 0)
            {
                return Fail("Resolved plugins do not provide any create api subcommand.");
            }

            EmitDeprecationWarnings(resolution.ResolvedPlugins, static p => p is ICreateApiPlugin);

            try
            {
                var store = LoadExistingConfig();
                var config = store.Config!;

                ApplyArguments(binder, bound, parseResult);
                var resource = BuildResourceFromArgs(parseResult, config, groupOpt, versionOpt, kindOpt, pluralOpt, domainOpt);
                var activeChain = resolution.ResolvedPlugins.Select(PluginKey.KeyFor).ToArray();

                ExecuteLifecycle(bound, config, resource, activeChain, store.Save);
                return 0;
            }
            catch (Exception ex)
            {
                return Fail(ex.Message);
            }
        });

        return cmd;
    }

    private Command BuildCreateWebhookCommand(
        ResolutionState resolution,
        Option[] inheritedOptions,
        HashSet<Command> pluginCommands,
        Dictionary<Command, Exception> bindErrors)
    {
        var cmd = new Command("webhook", "Scaffold a webhook for an API resource.");
        pluginCommands.Add(cmd);
        var (groupOpt, versionOpt, kindOpt, pluralOpt, domainOpt) = AddResourceOptions(cmd);

        var subcommands = CollectSubcommands(
            resolution.ResolvedPlugins,
            static p => p is ICreateWebhookPlugin,
            static p => ((ICreateWebhookPlugin)p).GetCreateWebhookSubcommand());

        var binder = new PluginFlagBinder(cmd, inheritedOptions);
        var bound = BindSubcommands(cmd, subcommands, binder, resolution.ActiveCommand, out var bindError);
        if (bindError is not null)
        {
            bindErrors[cmd] = bindError;
        }

        cmd.SetAction(parseResult =>
        {
            if (resolution.ResolutionError is not null)
            {
                return Fail(resolution.ResolutionError.Message);
            }

            if (bindError is not null)
            {
                return Fail(bindError.Message);
            }

            if (bound.Count == 0)
            {
                return Fail("Resolved plugins do not provide any create webhook subcommand.");
            }

            EmitDeprecationWarnings(resolution.ResolvedPlugins, static p => p is ICreateWebhookPlugin);

            try
            {
                var store = LoadExistingConfig();
                var config = store.Config!;

                ApplyArguments(binder, bound, parseResult);
                var resource = BuildResourceFromArgs(parseResult, config, groupOpt, versionOpt, kindOpt, pluralOpt, domainOpt);
                var activeChain = resolution.ResolvedPlugins.Select(PluginKey.KeyFor).ToArray();

                ExecuteLifecycle(bound, config, resource, activeChain, store.Save);
                return 0;
            }
            catch (Exception ex)
            {
                return Fail(ex.Message);
            }
        });

        return cmd;
    }

    private Command BuildEditCommand(
        ResolutionState resolution,
        Option[] inheritedOptions,
        HashSet<Command> pluginCommands,
        Dictionary<Command, Exception> bindErrors)
    {
        var cmd = new Command("edit", "Update project configuration or apply optional plugins.");
        pluginCommands.Add(cmd);

        var subcommands = CollectSubcommands(
            resolution.ResolvedPlugins,
            static p => p is IEditPlugin,
            static p => ((IEditPlugin)p).GetEditSubcommand());

        var binder = new PluginFlagBinder(cmd, inheritedOptions);
        var bound = BindSubcommands(cmd, subcommands, binder, resolution.ActiveCommand, out var bindError);
        if (bindError is not null)
        {
            bindErrors[cmd] = bindError;
        }

        cmd.SetAction(parseResult =>
        {
            if (resolution.ResolutionError is not null)
            {
                return Fail(resolution.ResolutionError.Message);
            }

            if (bindError is not null)
            {
                return Fail(bindError.Message);
            }

            if (bound.Count == 0)
            {
                return Fail("Resolved plugins do not provide any edit subcommand.");
            }

            EmitDeprecationWarnings(resolution.ResolvedPlugins, static p => p is IEditPlugin);

            try
            {
                var store = LoadExistingConfig();
                var config = store.Config!;

                ApplyArguments(binder, bound, parseResult);
                var activeChain = resolution.ResolvedPlugins.Select(PluginKey.KeyFor).ToArray();

                ExecuteLifecycle(bound, config, resource: null, activeChain, store.Save);
                return 0;
            }
            catch (Exception ex)
            {
                return Fail(ex.Message);
            }
        });

        return cmd;
    }

    private Command BuildAlphaCommand()
    {
        var alphaCmd = new Command("alpha", "Alpha-stage subcommands (generate, update).");
        ConfigureHelpAction(alphaCmd);

        // alpha generate
        var generateCmd = new Command(
            "generate",
            "Re-scaffold a project from its PROJECT file into an output directory.");

        var inputDirOpt = new Option<string>("--input-dir")
        {
            Description = "Directory containing the source PROJECT file (defaults to current directory).",
            DefaultValueFactory = _ => "."
        };
        var outputDirOpt = new Option<string>("--output-dir")
        {
            Description = "Target directory for the re-scaffolded project (defaults to in-place).",
            DefaultValueFactory = _ => string.Empty
        };

        generateCmd.Add(inputDirOpt);
        generateCmd.Add(outputDirOpt);

        generateCmd.SetAction(parseResult =>
        {
            try
            {
                var inputDir = parseResult.GetValue(inputDirOpt);
                var outputDir = parseResult.GetValue(outputDirOpt);
                var runner = new AlphaGenerateRunner(_options);
                runner.Run(inputDir, outputDir);
                return 0;
            }
            catch (Exception ex)
            {
                return Fail(ex.Message);
            }
        });

        // alpha update
        var updateCmd = new Command(
            "update",
            "Update project scaffolding to a newer version using a 3-way git merge.");

        var fromVersionOpt = new Option<string>("--from-version")
        {
            Description = "Current CLI/scaffold version to upgrade from (defaults to PROJECT cliVersion).",
            DefaultValueFactory = _ => string.Empty
        };
        var toVersionOpt = new Option<string>("--to-version")
        {
            Description = "Target CLI/scaffold version to upgrade to (defaults to current CLI version).",
            DefaultValueFactory = _ => string.Empty
        };
        var fromBranchOpt = new Option<string>("--from-branch")
        {
            Description = "Base git branch containing the current project (defaults to active branch).",
            DefaultValueFactory = _ => string.Empty
        };
        var outputBranchOpt = new Option<string>("--output-branch")
        {
            Description = "Branch name to write the merged upgrade result to.",
            DefaultValueFactory = _ => string.Empty
        };
        var forceOpt = new Option<bool>("--force")
        {
            Description = "Allow replacing an existing output branch and committing merge conflict markers.",
            DefaultValueFactory = _ => false
        };
        var dryRunOpt = new Option<bool>("--dry-run")
        {
            Description = "Validate prerequisites and print the upgrade plan without modifying git branches.",
            DefaultValueFactory = _ => false
        };
        var pushOpt = new Option<bool>("--push")
        {
            Description = "Push the output branch to the 'origin' remote after merging.",
            DefaultValueFactory = _ => false
        };
        var restorePathOpt = new Option<string[]>("--restore-path", "--preserve-path")
        {
            Description = "Paths to restore from the base branch onto the merge/output branch (e.g., .github/workflows).",
            AllowMultipleArgumentsPerToken = true,
            DefaultValueFactory = _ => []
        };
        var openGhIssueOpt = new Option<bool>("--open-gh-issue")
        {
            Description = "Open a GitHub issue with update details via the 'gh' CLI.",
            DefaultValueFactory = _ => false
        };
        var useGhModelsOpt = new Option<bool>("--use-gh-models")
        {
            Description = "Include a GitHub Models summary when opening a GitHub issue (--open-gh-issue).",
            DefaultValueFactory = _ => false
        };
        var showCommitsOpt = new Option<bool>("--show-commits")
        {
            Description = "Keep full commit history instead of squashing into a single commit (not compatible with --restore-path).",
            DefaultValueFactory = _ => false
        };
        var mergeMessageOpt = new Option<string>("--merge-message")
        {
            Description = "Custom commit message for clean merges (no conflicts).",
            DefaultValueFactory = _ => string.Empty
        };
        var conflictMessageOpt = new Option<string>("--conflict-message")
        {
            Description = "Custom commit message for merges with conflicts.",
            DefaultValueFactory = _ => string.Empty
        };
        var gitConfigOpt = new Option<string[]>("--git-config")
        {
            Description = "Per-invocation Git config key=value (repeatable; layered on top of defaults, or include 'disable' to omit defaults).",
            AllowMultipleArgumentsPerToken = false,
            DefaultValueFactory = _ => []
        };

        updateCmd.Add(fromVersionOpt);
        updateCmd.Add(toVersionOpt);
        updateCmd.Add(fromBranchOpt);
        updateCmd.Add(outputBranchOpt);
        updateCmd.Add(forceOpt);
        updateCmd.Add(dryRunOpt);
        updateCmd.Add(pushOpt);
        updateCmd.Add(restorePathOpt);
        updateCmd.Add(openGhIssueOpt);
        updateCmd.Add(useGhModelsOpt);
        updateCmd.Add(showCommitsOpt);
        updateCmd.Add(mergeMessageOpt);
        updateCmd.Add(conflictMessageOpt);
        updateCmd.Add(gitConfigOpt);

        updateCmd.SetAction(parseResult =>
        {
            var opts = new AlphaUpdateOptions
            {
                FromVersion = parseResult.GetValue(fromVersionOpt) ?? string.Empty,
                ToVersion = parseResult.GetValue(toVersionOpt) ?? string.Empty,
                FromBranch = parseResult.GetValue(fromBranchOpt) ?? string.Empty,
                OutputBranch = parseResult.GetValue(outputBranchOpt) ?? string.Empty,
                Force = parseResult.GetValue(forceOpt),
                DryRun = parseResult.GetValue(dryRunOpt),
                Push = parseResult.GetValue(pushOpt),
                RestorePaths = parseResult.GetValue(restorePathOpt) ?? [],
                OpenGhIssue = parseResult.GetValue(openGhIssueOpt),
                UseGhModels = parseResult.GetValue(useGhModelsOpt),
                ShowCommits = parseResult.GetValue(showCommitsOpt),
                MergeMessage = parseResult.GetValue(mergeMessageOpt) ?? string.Empty,
                ConflictMessage = parseResult.GetValue(conflictMessageOpt) ?? string.Empty,
                GitConfig = parseResult.GetValue(gitConfigOpt) ?? []
            };

            var runner = new AlphaUpdateRunner(_options);
            return runner.Run(opts);
        });

        alphaCmd.Add(generateCmd);
        alphaCmd.Add(updateCmd);
        return alphaCmd;
    }

    private Command BuildVersionCommand()
    {
        var cmd = new Command("version", $"Print the {_options.CommandName} version.");
        cmd.SetAction(_ =>
        {
            _options.Stdout.WriteLine(_options.Version);
            return 0;
        });
        return cmd;
    }

    private Command BuildCompletionCommand(RootCommand rootCommand)
    {
        var completionCmd = new Command(
            "completion",
            $"Generate shell completion script for {_options.CommandName}.");
        ConfigureHelpAction(completionCmd);

        foreach (var shell in new[] { "bash", "zsh", "fish", "powershell" })
        {
            var shellName = shell;
            var shellCmd = new Command(shellName, $"Generate {shellName} completion script.");
            shellCmd.SetAction(_ =>
            {
                var script = CompletionGenerator.Generate(shellName, _options.CommandName, rootCommand);
                _options.Stdout.Write(script);
                return 0;
            });
            completionCmd.Add(shellCmd);
        }

        return completionCmd;
    }

    private static void ConfigureHelpAction(Command command)
    {
        command.SetAction(parseResult => new HelpAction().Invoke(parseResult));
    }

    private List<BoundSubcommand> BindSubcommands(
        Command cmd,
        IReadOnlyList<(string Key, string ConfigKey, ISubcommand Subcommand)> subcommands,
        PluginFlagBinder binder,
        string? activeCommand,
        out Exception? bindError)
    {
        bindError = null;
        var bound = new List<BoundSubcommand>(subcommands.Count);
        var cliMeta = new CommandMetadata(_options.CommandName);
        var subMeta = new SubcommandMetadata(cmd.Description ?? string.Empty);

        try
        {
            foreach (var (key, configKey, subcommand) in subcommands)
            {
                if (subcommand is IExternalSubcommand external)
                {
                    if (activeCommand != cmd.Name) continue;
                    cmd.TreatUnmatchedTokensAsErrors = false;
                    external.WorkingDirectory = _options.FileSystem.GetCurrentDirectory();
                }

                subcommand.UpdateMetadata(cliMeta, subMeta);
                var flagSet = binder.Bind(cmd, subcommand);
                bound.Add(new BoundSubcommand(key, configKey, subcommand, flagSet));
            }

            if (!string.IsNullOrWhiteSpace(subMeta.Description))
            {
                cmd.Description = subMeta.Description;
            }

            if (!string.IsNullOrWhiteSpace(subMeta.Examples))
            {
                cmd.Description = string.IsNullOrWhiteSpace(cmd.Description)
                    ? $"Examples:\n{subMeta.Examples}"
                    : $"{cmd.Description}\n\nExamples:\n{subMeta.Examples}";
            }
        }
        catch (Exception ex)
        {
            bindError = ex;
        }

        return bound;
    }

    private static void ApplyArguments(PluginFlagBinder binder, IEnumerable<BoundSubcommand> bound, ParseResult result)
    {
        binder.ApplyParsedValues(result);
        foreach (var external in bound.Select(b => b.Subcommand).OfType<IExternalSubcommand>())
        {
            var args = new List<string>();
            foreach (var option in result.CommandResult.Command.Options.OfType<Option<string>>())
            {
                if (result.CommandResult.Command.Name is "api" or "webhook" &&
                    option.Name is "--plural" or "--domain" && result.GetResult(option) is { Implicit: false })
                {
                    args.Add(option.Name);
                    args.Add(result.GetValue(option) ?? string.Empty);
                }
            }
            args.AddRange(result.UnmatchedTokens);
            external.AdditionalArgs = args;
        }
    }

    private void ExecuteLifecycle(
        IReadOnlyList<BoundSubcommand> boundSubcommands,
        IConfig config,
        Resource? resource,
        IReadOnlyList<string> activePluginChain,
        Action saveConfig)
    {
        var skipped = new bool[boundSubcommands.Count];

        // Phase 1: InjectConfig (and pass active resolved plugin chain / warning sink to subcommands)
        for (var i = 0; i < boundSubcommands.Count; i++)
        {
            if (skipped[i]) continue;
            RunHook(boundSubcommands[i], skipped, i, sub =>
            {
                TrySetWarningWriter(sub);
                sub.InjectConfig(config);
                TrySetPluginChain(sub, activePluginChain);
            });
        }

        // Phase 2: InjectResource + mandatory CLI-level Resource validation across all plugins
        if (resource is not null)
        {
            for (var i = 0; i < boundSubcommands.Count; i++)
            {
                if (skipped[i]) continue;
                if (boundSubcommands[i].Subcommand is IUsesResource usesResource)
                {
                    RunHook(boundSubcommands[i], skipped, i, _ => usesResource.InjectResource(resource));
                }
            }

            resource.Validate();
        }

        // Phase 3: Validate
        for (var i = 0; i < boundSubcommands.Count; i++)
        {
            if (skipped[i]) continue;
            if (boundSubcommands[i].Subcommand is IRequiresValidationSubcommand validator)
            {
                RunHook(boundSubcommands[i], skipped, i, _ => validator.Validate());
            }
        }

        // Phase 4: PreScaffold
        for (var i = 0; i < boundSubcommands.Count; i++)
        {
            if (skipped[i]) continue;
            RunHook(boundSubcommands[i], skipped, i, sub => sub.PreScaffold(_options.FileSystem));
        }

        // Phase 5 is one transaction across every plugin and PROJECT persistence.
        var workspace = new ScopedFileSystem(_options.FileSystem, ".");
        WorkspaceSnapshot.RunTransaction(workspace, () =>
        {
            for (var i = 0; i < boundSubcommands.Count; i++)
            {
                if (skipped[i]) continue;
                var bound = boundSubcommands[i];
                _options.Logger?.LogInformation("Scaffolding plugin {Plugin} in {Workspace}", bound.Key, workspace.GetCurrentDirectory());
                RunHook(bound, skipped, i, sub => sub.Scaffold(_options.FileSystem));
            }

            // Upstream saves PROJECT before PostScaffold.
            saveConfig();
        });

        // Phase 6: PostScaffold
        for (var i = 0; i < boundSubcommands.Count; i++)
        {
            if (skipped[i]) continue;
            RunHook(boundSubcommands[i], skipped, i, sub => sub.PostScaffold());
        }
    }

    private static void TrySetPluginChain(ISubcommand subcommand, IReadOnlyList<string> activePluginChain)
    {
        if (subcommand is IPluginChainAware chainAware)
        {
            chainAware.SetPluginChain(activePluginChain);
        }
    }

    private void TrySetWarningWriter(ISubcommand subcommand)
    {
        if (subcommand is IWarningAware warningAware)
        {
            warningAware.SetWarningWriter(msg => _options.Stderr.WriteLine($"Warning: {msg}"));
        }
    }

    private void RunHook(BoundSubcommand bound, bool[] skipped, int index, Action<ISubcommand> hook)
    {
        try
        {
            hook(bound.Subcommand);
        }
        catch (PluginExitException ex)
        {
            skipped[index] = true;
            _options.Stdout.WriteLine($"Plugin '{ex.Plugin}' exited early: {ex.Reason}");
        }
    }

    private YamlConfigStore LoadExistingConfig()
    {
        var store = new YamlConfigStore(_options.FileSystem);
        store.Load();
        return store;
    }

    private static (Option<string> Group, Option<string> Version, Option<string> Kind, Option<string> Plural, Option<string> Domain)
        AddResourceOptions(Command cmd)
    {
        var groupOpt = new Option<string>("--group")
        {
            Description = "Resource Group (e.g., cache, batch).",
            DefaultValueFactory = _ => string.Empty
        };

        var versionOpt = new Option<string>("--version")
        {
            Description = "Resource Version (e.g., v1, v1alpha1).",
            DefaultValueFactory = _ => string.Empty
        };

        var kindOpt = new Option<string>("--kind")
        {
            Description = "Resource Kind (e.g., Memcached, CronJob).",
            DefaultValueFactory = _ => string.Empty
        };

        var pluralOpt = new Option<string>("--plural")
        {
            Description = "Resource irregular plural form; auto-derived from Kind if omitted.",
            DefaultValueFactory = _ => string.Empty
        };

        var domainOpt = new Option<string>("--domain") { Description = "Override the resource API domain." };
        cmd.Add(domainOpt);
        cmd.Add(groupOpt);
        cmd.Add(versionOpt);
        cmd.Add(kindOpt);
        cmd.Add(pluralOpt);
        return (groupOpt, versionOpt, kindOpt, pluralOpt, domainOpt);
    }

    private static Resource BuildResourceFromArgs(
        ParseResult parseResult,
        IConfig config,
        Option<string> groupOpt,
        Option<string> versionOpt,
        Option<string> kindOpt,
        Option<string> pluralOpt,
        Option<string> domainOpt)
    {
        var group = (parseResult.GetValue(groupOpt) ?? string.Empty).Trim();
        var version = (parseResult.GetValue(versionOpt) ?? string.Empty).Trim();
        var kind = (parseResult.GetValue(kindOpt) ?? string.Empty).Trim();
        var plural = (parseResult.GetValue(pluralOpt) ?? string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(version))
        {
            throw new InvalidOperationException("Resource --version is required.");
        }

        if (string.IsNullOrWhiteSpace(kind))
        {
            throw new InvalidOperationException("Resource --kind is required.");
        }

        var domainOverride = parseResult.GetValue(domainOpt)?.Trim();
        var stringOptions = parseResult.CommandResult.Command.Options.OfType<Option<string>>();
        string? ExternalOption(string name) =>
            stringOptions.FirstOrDefault(option => option.Name == name) is { } option &&
            parseResult.GetResult(option) is { Implicit: false }
                ? parseResult.GetValue(option)?.Trim()
                : null;

        var externalPath = ExternalOption("--external-api-path");
        var externalDomain = ExternalOption("--external-api-domain");
        var effectiveGroup = group;
        string? normalizedBuiltInDomain = null;
        if (domainOverride is null && BuiltInKubernetesTypes.IsQualifiedK8sIoGroup(group) &&
            BuiltInKubernetesTypes.TryNormalizeGroup(group, out var shortBuiltInGroup, out var builtInDom))
        {
            effectiveGroup = shortBuiltInGroup;
            normalizedBuiltInDomain = builtInDom;
        }

        var matches = config.GetResources()
            .Where(r => r.Version == version && r.Kind == kind &&
                        (string.Equals(r.Group, effectiveGroup, StringComparison.Ordinal) ||
                         (BuiltInKubernetesTypes.TryNormalizeGroup(effectiveGroup, out var normGroup, out _) &&
                          string.Equals(r.Group, normGroup, StringComparison.Ordinal))))
            .ToArray();
        if (!string.IsNullOrEmpty(externalDomain)) domainOverride = externalDomain;
        var preferredMatch = matches.FirstOrDefault(r => r.Domain == (domainOverride ?? normalizedBuiltInDomain ?? config.Domain))
            ?? (domainOverride is null ? matches.FirstOrDefault() : null);

        var domain = preferredMatch?.Domain ?? domainOverride ?? normalizedBuiltInDomain ?? config.Domain;
        var external = !string.IsNullOrEmpty(externalPath) || preferredMatch?.External == true;
        var core = !external && preferredMatch?.Core == true;
        var path = preferredMatch?.Path ?? string.Empty;
        if (!external && preferredMatch is null && string.IsNullOrEmpty(domainOverride) &&
            (string.Equals(effectiveGroup, "core", StringComparison.OrdinalIgnoreCase) || normalizedBuiltInDomain is not null) &&
            BuiltInKubernetesTypes.TryResolve(effectiveGroup, normalizedBuiltInDomain ?? string.Empty, config.Domain, version, kind, out var builtIn))
        {
            effectiveGroup = builtIn.ShortGroup;
            domain = builtIn.Domain;
            core = true;
            path = builtIn.ClrTypeFullName;
            if (string.IsNullOrEmpty(plural))
            {
                plural = builtIn.Plural;
            }
        }

        string resolvedPlural;
        if (!string.IsNullOrEmpty(plural))
        {
            resolvedPlural = plural.ToLowerInvariant();
        }
        else if (preferredMatch is not null && !string.IsNullOrWhiteSpace(preferredMatch.Plural))
        {
            resolvedPlural = preferredMatch.Plural;
        }
        else
        {
            resolvedPlural = Resource.RegularPlural(kind);
        }

        return new Resource
        {
            Gvk = new Gvk(preferredMatch?.Group ?? effectiveGroup, domain, version, kind),
            Plural = resolvedPlural,
            Core = core,
            External = external,
            Path = path,
            Package = preferredMatch?.Package ?? string.Empty,
            Api = new ResourceApi(),
            Webhooks = new ResourceWebhooks()
        };
    }

    private static IReadOnlyList<(string Key, string ConfigKey, ISubcommand Subcommand)> CollectSubcommands(
        IEnumerable<IPlugin> resolvedPlugins,
        Func<IPlugin, bool> filter,
        Func<IPlugin, ISubcommand> extract)
    {
        var list = new List<(string Key, string ConfigKey, ISubcommand Subcommand)>();
        foreach (var plugin in resolvedPlugins)
        {
            CollectPluginSubcommands(plugin, PluginKey.KeyFor(plugin), filter, extract, list);
        }

        return list;
    }

    private static void CollectPluginSubcommands(
        IPlugin plugin,
        string configKey,
        Func<IPlugin, bool> filter,
        Func<IPlugin, ISubcommand> extract,
        List<(string Key, string ConfigKey, ISubcommand Subcommand)> output)
    {
        if (plugin is IBundle bundle)
        {
            foreach (var member in bundle.Plugins)
            {
                CollectPluginSubcommands(member, configKey, filter, extract, output);
            }

            return;
        }

        if (filter(plugin))
        {
            output.Add((PluginKey.KeyFor(plugin), configKey, extract(plugin)));
        }
    }

    private void EmitDeprecationWarnings(IReadOnlyList<IPlugin> plugins, Func<IPlugin, bool> commandFilter)
    {
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var plugin in plugins)
        {
            EmitDeprecationWarningsForPlugin(plugin, commandFilter, emitted);
        }
    }

    private bool EmitDeprecationWarningsForPlugin(
        IPlugin plugin,
        Func<IPlugin, bool> commandFilter,
        HashSet<string> emitted)
    {
        var participates = false;
        if (plugin is IBundle bundle)
        {
            foreach (var member in bundle.Plugins)
            {
                if (EmitDeprecationWarningsForPlugin(member, commandFilter, emitted))
                {
                    participates = true;
                }
            }
        }
        else
        {
            participates = commandFilter(plugin);
        }

        if (participates && plugin is IDeprecatedPlugin deprecated && !string.IsNullOrWhiteSpace(deprecated.DeprecationWarning))
        {
            var key = PluginKey.KeyFor(plugin);
            if (emitted.Add(key))
            {
                _options.Stderr.WriteLine($"[Deprecation Notice] {deprecated.DeprecationWarning}");
            }
        }

        return participates;
    }

    private static bool IsInitOrUtilityCommand(string? topCommand) =>
        topCommand is null
            or "init"
            or "version"
            or "completion"
            or "alpha"
            or "help";

    private static PreParsedArgs PreParseArguments(string[] args)
    {
        var pluginKeys = new List<string>();
        string? projectVersion = null;
        var positional = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                break;
            }

            if (arg == "--plugins")
            {
                if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                {
                    AddCommaSeparated(pluginKeys, args[++i]);
                }

                continue;
            }

            if (arg.StartsWith("--plugins=", StringComparison.Ordinal))
            {
                AddCommaSeparated(pluginKeys, arg["--plugins=".Length..]);
                continue;
            }

            if (arg == "--project-version")
            {
                if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                {
                    projectVersion = args[++i].Trim();
                }

                continue;
            }

            if (arg.StartsWith("--project-version=", StringComparison.Ordinal))
            {
                projectVersion = arg["--project-version=".Length..].Trim();
                continue;
            }

            if (arg.StartsWith('-'))
            {
                // Skip the following value token for known value-bearing flags when appearing
                // before or between command tokens, without swallowing known subcommands.
                if (!arg.Contains('=', StringComparison.Ordinal) &&
                    i + 1 < args.Length &&
                    !args[i + 1].StartsWith('-') &&
                    !IsKnownCommandToken(args[i + 1]))
                {
                    i++;
                }

                continue;
            }

            positional.Add(arg);
        }

        if (positional.Count > 0 && string.Equals(positional[0], "help", StringComparison.Ordinal))
        {
            var topics = positional.Skip(1).ToArray();
            var helpTop = topics.Length > 0 ? topics[0] : null;
            var helpSub = topics.Length > 1 && helpTop is "create" or "alpha" or "completion" ? topics[1] : null;
            return new PreParsedArgs(pluginKeys, projectVersion, helpTop, helpSub, IsHelpCommand: true, HelpTopics: topics);
        }

        var topCommand = positional.Count > 0 ? positional[0] : null;
        string? subCommand = null;
        if (topCommand is "create" or "alpha" or "completion")
        {
            for (var i = 1; i < positional.Count; i++)
            {
                if (IsKnownSubcommandFor(topCommand, positional[i]))
                {
                    subCommand = positional[i];
                    break;
                }
            }

            subCommand ??= positional.Count > 1 ? positional[1] : null;
        }

        return new PreParsedArgs(pluginKeys, projectVersion, topCommand, subCommand);
    }

    private static bool IsKnownCommandToken(string token) =>
        token is "init" or "create" or "edit" or "alpha" or "version" or "completion" or "help"
            or "api" or "webhook" or "generate" or "update"
            or "bash" or "zsh" or "fish" or "powershell";

    private static bool IsKnownSubcommandFor(string topCommand, string token) =>
        topCommand switch
        {
            "create" => token is "api" or "webhook",
            "alpha" => token is "generate" or "update",
            "completion" => token is "bash" or "zsh" or "fish" or "powershell",
            _ => false
        };

    private static void AddCommaSeparated(List<string> destination, string raw)
    {
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            destination.Add(part);
        }
    }

    private int Fail(string message)
    {
        _options.Logger?.LogError("Command failed: {Reason}", message);
        _options.Stderr.WriteLine($"Error: {message}");
        return 1;
    }
}
