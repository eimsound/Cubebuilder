using System.CommandLine;
using System.Text;

namespace Cubebuilder.Cli;

/// <summary>
/// Generates shell completion scripts for <c>bash</c>, <c>zsh</c>, <c>fish</c>, and <c>powershell</c>.
/// </summary>
public static class CompletionGenerator
{
    public static string Generate(string shell, string commandName, RootCommand rootCommand)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(shell);
        ArgumentException.ThrowIfNullOrWhiteSpace(commandName);
        ArgumentNullException.ThrowIfNull(rootCommand);

        var topCommands = rootCommand.Subcommands.Select(c => c.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        var globalOptions = CollectGlobalOptions(rootCommand);
        var globalOptionNames = globalOptions.Select(o => o.Name).ToArray();

        return shell.ToLowerInvariant() switch
        {
            "bash" => GenerateBash(commandName, topCommands, globalOptionNames, rootCommand),
            "zsh" => GenerateZsh(commandName, globalOptions, rootCommand),
            "fish" => GenerateFish(commandName, globalOptions, rootCommand),
            "powershell" => GeneratePowerShell(commandName, topCommands, globalOptionNames, rootCommand),
            _ => throw new ArgumentException($"Unsupported shell '{shell}'. Supported shells: bash, zsh, fish, powershell.", nameof(shell))
        };
    }

    /// <summary>
    /// Collects recursive global options from the root command, excluding non-recursive options
    /// such as <c>--version</c> which are only valid at the root level.
    /// </summary>
    private static Option[] CollectGlobalOptions(RootCommand rootCommand)
    {
        return rootCommand.Options
            .Where(opt => opt.Recursive && !string.Equals(opt.Name, "--version", StringComparison.Ordinal))
            .DistinctBy(opt => opt.Name, StringComparer.Ordinal)
            .OrderBy(opt => opt.Name, StringComparer.Ordinal)
            .ToArray();
    }

    private static string[] CollectOptionNames(Command command)
    {
        return command.Options
            .Select(opt => opt.Name)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
    }

    private static Option[] CollectOptions(Command command)
    {
        return command.Options
            .DistinctBy(opt => opt.Name, StringComparer.Ordinal)
            .OrderBy(opt => opt.Name, StringComparer.Ordinal)
            .ToArray();
    }

    private static string GenerateBash(string cmd, string[] topCommands, string[] globalOptions, RootCommand root)
    {
        var safeFn = SanitizeShellIdentifier(cmd);
        var sb = new StringBuilder();
        static string Words(IEnumerable<string> names) => string.Join(' ', names.Select(ShellQuote));
        sb.AppendLine($"# bash completion for {safeFn}");
        sb.AppendLine($"_{safeFn}_completions()");
        sb.AppendLine("{");
        sb.AppendLine("""    local cur="${COMP_WORDS[COMP_CWORD]}" i word top='' nested=''""");
        sb.AppendLine($"    local global_opts=({Words(globalOptions)})");
        sb.AppendLine($"    local candidates=({Words(topCommands)})");
        sb.AppendLine("""
                for ((i=1; i<COMP_CWORD; ++i)); do
                    word="${COMP_WORDS[i]}"
                    case "$word" in
                        --plugins|--project-version)
                            ((i+=1))
                            if [[ ${COMP_WORDS[i]} == '=' ]]; then ((i+=1)); fi
                            continue ;;
                        -*) continue ;;
                    esac
                    if [[ -z $top ]]; then top="$word"; else nested="$word"; break; fi
                done
                case "$top" in
            """);
        foreach (var sub in root.Subcommands.OrderBy(c => c.Name, StringComparer.Ordinal))
        {
            var subOptions = CollectOptionNames(sub);
            var nestedSubs = sub.Subcommands.OrderBy(c => c.Name, StringComparer.Ordinal).ToArray();
            sb.AppendLine($"        {ShellQuote(sub.Name)})");
            sb.AppendLine($"            candidates=({Words(nestedSubs.Select(c => c.Name).Concat(subOptions))})");
            if (nestedSubs.Length > 0)
            {
                sb.AppendLine("            case \"$nested\" in");
                foreach (var nested in nestedSubs)
                {
                    var options = CollectOptionNames(nested).Concat(subOptions).Distinct(StringComparer.Ordinal);
                    sb.AppendLine($"                {ShellQuote(nested.Name)}) candidates=({Words(options)}) ;;");
                }
                sb.AppendLine("            esac");
            }
            sb.AppendLine("            ;;");
        }
        sb.AppendLine("""
                esac
                COMPREPLY=()
                for word in "${candidates[@]}" "${global_opts[@]}"; do
                    if [[ $word == "$cur"* ]]; then COMPREPLY+=("$word"); fi
                done
            }
            """);
        sb.AppendLine($"complete -F _{safeFn}_completions {ShellQuote(cmd)}");
        return sb.ToString();
    }

    private static string GenerateZsh(string cmd, Option[] globalOptions, RootCommand root)
    {
        var safeFn = SanitizeShellIdentifier(cmd);
        var sb = new StringBuilder();
        // compinit reads the header as words, without shell quote removal.
        if (cmd.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.'))
            sb.AppendLine($"#compdef {cmd}");
        sb.AppendLine();
        sb.AppendLine($"_{safeFn}() {{");
        sb.AppendLine("    local context state state_descr line");
        sb.AppendLine("    typeset -A opt_args");
        sb.AppendLine("    local -a commands");
        sb.AppendLine("    commands=(");
        foreach (var sub in root.Subcommands.OrderBy(c => c.Name, StringComparer.Ordinal))
        {
            var desc = EscapeZshDescription(FirstLine(sub.Description));
            sb.AppendLine($"        '{sub.Name}:{desc}'");
        }

        sb.AppendLine("    )");
        sb.AppendLine("    _arguments -C \\");
        foreach (var opt in globalOptions)
        {
            var desc = EscapeZshDescription(FirstLine(opt.Description));
            if (string.IsNullOrEmpty(desc))
            {
                desc = "Global option";
            }

            sb.AppendLine($"        {ZshOptionSpec(opt, desc)} \\");
        }

        sb.AppendLine("        '1: :->cmds' \\");
        sb.AppendLine("        '*::arg:->args'");
        sb.AppendLine();
        sb.AppendLine("    case $state in");
        sb.AppendLine("        cmds)");
        sb.AppendLine($"            _describe -t commands {ShellQuote(cmd + " commands")} commands");
        sb.AppendLine("            ;;");
        sb.AppendLine("        args)");
        sb.AppendLine("            case $line[1] in");
        foreach (var sub in root.Subcommands.OrderBy(c => c.Name, StringComparer.Ordinal))
        {
            var subOptions = CollectOptions(sub);
            var nestedSubs = sub.Subcommands.OrderBy(c => c.Name, StringComparer.Ordinal).ToArray();

            sb.AppendLine($"                {sub.Name})");
            if (nestedSubs.Length > 0)
            {
                sb.AppendLine("                    local -a subcommands");
                sb.AppendLine("                    subcommands=(");
                foreach (var nested in nestedSubs)
                {
                    var nestedDesc = EscapeZshDescription(FirstLine(nested.Description));
                    sb.AppendLine($"                        '{nested.Name}:{nestedDesc}'");
                }

                sb.AppendLine("                    )");
                sb.AppendLine("                    _arguments -C \\");
                AppendZshOptionSpecs(sb, subOptions, globalOptions, indent: "                        ", trailingBackslash: true);
                sb.AppendLine("                        '1: :->subcmds' \\");
                sb.AppendLine("                        '*::subarg:->subargs'");
                sb.AppendLine("                    case $state in");
                sb.AppendLine("                        subcmds)");
                sb.AppendLine($"                            _describe -t subcommands '{sub.Name} subcommands' subcommands");
                sb.AppendLine("                            ;;");
                sb.AppendLine("                        subargs)");
                sb.AppendLine("                            case $line[1] in");
                foreach (var nested in nestedSubs)
                {
                    var nestedOptions = CollectOptions(nested)
                        .Concat(subOptions)
                        .DistinctBy(o => o.Name, StringComparer.Ordinal)
                        .OrderBy(o => o.Name, StringComparer.Ordinal)
                        .ToArray();
                    sb.AppendLine($"                                {nested.Name})");
                    sb.AppendLine("                                    _arguments \\");
                    AppendZshOptionSpecs(sb, nestedOptions, globalOptions, indent: "                                        ", trailingBackslash: false);
                    sb.AppendLine("                                    ;;");
                }

                sb.AppendLine("                            esac");
                sb.AppendLine("                            ;;");
                sb.AppendLine("                    esac");
            }
            else
            {
                sb.AppendLine("                    _arguments \\");
                AppendZshOptionSpecs(sb, subOptions, globalOptions, indent: "                        ", trailingBackslash: false);
            }

            sb.AppendLine("                    ;;");
        }

        sb.AppendLine("            esac");
        sb.AppendLine("            ;;");
        sb.AppendLine("    esac");
        sb.AppendLine("}");
        sb.AppendLine($"compdef _{safeFn} {ShellQuote(cmd)}");
        return sb.ToString();
    }

    private static string ZshOptionSpec(Option option, string description)
    {
        var takesValue = option.ValueType != typeof(bool) && option.Arity.MaximumNumberOfValues > 0;
        var name = EscapeZshDescription(option.Name);
        return takesValue ? $"'{name}=[{description}]:value:'" : $"'{name}[{description}]'";
    }

    private static void AppendZshOptionSpecs(
        StringBuilder sb,
        Option[] commandOptions,
        Option[] globalOptions,
        string indent,
        bool trailingBackslash)
    {
        var allOptions = commandOptions
            .Concat(globalOptions)
            .DistinctBy(o => o.Name, StringComparer.Ordinal)
            .OrderBy(o => o.Name, StringComparer.Ordinal)
            .ToArray();

        if (allOptions.Length == 0)
        {
            if (!trailingBackslash)
            {
                sb.AppendLine($"{indent}'*: :_default'");
            }

            return;
        }

        for (var i = 0; i < allOptions.Length; i++)
        {
            var opt = allOptions[i];
            var desc = EscapeZshDescription(FirstLine(opt.Description));
            if (string.IsNullOrEmpty(desc))
            {
                desc = opt.Name;
            }

            var suffix = trailingBackslash || i < allOptions.Length - 1 ? " \\" : string.Empty;
            sb.AppendLine($"{indent}{ZshOptionSpec(opt, desc)}{suffix}");
        }
    }

    private static string GenerateFish(string cmd, Option[] globalOptions, RootCommand root)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# fish completion for {SanitizeShellIdentifier(cmd)}");
        cmd = $"'{EscapeFish(cmd)}'";
        sb.AppendLine($"complete -c {cmd} -f");

        foreach (var opt in globalOptions)
        {
            var longName = EscapeFish(opt.Name.TrimStart('-'));
            var optDesc = EscapeFish(FirstLine(opt.Description));
            sb.AppendLine($"complete -c {cmd} -l '{longName}' -d '{optDesc}'");
        }

        foreach (var sub in root.Subcommands.OrderBy(c => c.Name, StringComparer.Ordinal))
        {
            var desc = EscapeFish(FirstLine(sub.Description));
            sb.AppendLine($"complete -c {cmd} -n '__fish_use_subcommand' -a '{sub.Name}' -d '{desc}'");

            var nestedSubs = sub.Subcommands.OrderBy(c => c.Name, StringComparer.Ordinal).ToArray();
            if (nestedSubs.Length > 0)
            {
                var siblingNames = string.Join(' ', nestedSubs.Select(n => n.Name));
                foreach (var nested in nestedSubs)
                {
                    var nestedDesc = EscapeFish(FirstLine(nested.Description));
                    sb.AppendLine(
                        $"complete -c {cmd} -n '__fish_seen_subcommand_from {sub.Name}; and not __fish_seen_subcommand_from {siblingNames}' -a '{nested.Name}' -d '{nestedDesc}'");
                }

                foreach (var nested in nestedSubs)
                {
                    foreach (var opt in CollectOptions(nested))
                    {
                        var longName = EscapeFish(opt.Name.TrimStart('-'));
                        var optDesc = EscapeFish(FirstLine(opt.Description));
                        sb.AppendLine(
                            $"complete -c {cmd} -n '__fish_seen_subcommand_from {sub.Name}; and __fish_seen_subcommand_from {nested.Name}' -l '{longName}' -d '{optDesc}'");
                    }
                }
            }

            foreach (var opt in CollectOptions(sub))
            {
                var longName = EscapeFish(opt.Name.TrimStart('-'));
                var optDesc = EscapeFish(FirstLine(opt.Description));
                sb.AppendLine($"complete -c {cmd} -n '__fish_seen_subcommand_from {sub.Name}' -l '{longName}' -d '{optDesc}'");
            }
        }

        return sb.ToString();
    }

    private static string GeneratePowerShell(string cmd, string[] topCommands, string[] globalOptions, RootCommand root)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# powershell completion for {SanitizeShellIdentifier(cmd)}");
        sb.AppendLine($"Register-ArgumentCompleter -Native -CommandName {PowerShellQuote(cmd)} -ScriptBlock {{");
        sb.AppendLine("    param($wordToComplete, $commandAst, $cursorPosition)");
        sb.AppendLine("    $tokens = @($commandAst.CommandElements | ForEach-Object { $_.Extent.Text })");
        sb.AppendLine("    $completedCount = if ([string]::IsNullOrEmpty($wordToComplete)) { $tokens.Count } else { $tokens.Count - 1 }");
        sb.AppendLine("""
                $commands = @(
                    for ($i = 1; $i -lt $completedCount; $i++) {
                        $token = $tokens[$i]
                        if ($token -in @('--plugins', '--project-version')) { $i++; continue }
                        if (!$token.StartsWith('-')) { $token }
                    }
                )
            """);
        sb.AppendLine($"    $topCommands = @({string.Join(", ", topCommands.Select(PowerShellQuote))})");
        sb.AppendLine($"    $globalOpts = @({string.Join(", ", globalOptions.Select(PowerShellQuote))})");
        sb.AppendLine("    if ($commands.Count -eq 0) {");
        sb.AppendLine("        $candidates = $topCommands + $globalOpts");
        sb.AppendLine("    } elseif ($commands.Count -eq 1) {");
        sb.AppendLine("        $candidates = switch ($commands[0]) {");
        foreach (var sub in root.Subcommands.OrderBy(c => c.Name, StringComparer.Ordinal))
        {
            var subWords = sub.Subcommands.OrderBy(s => s.Name, StringComparer.Ordinal).Select(s => s.Name)
                .Concat(CollectOptionNames(sub))
                .Distinct(StringComparer.Ordinal)
                .Select(PowerShellQuote);
            sb.AppendLine($"            {PowerShellQuote(sub.Name)} {{ @({string.Join(", ", subWords)}) + $globalOpts }}");
        }

        sb.AppendLine("            default { $globalOpts }");
        sb.AppendLine("        }");
        sb.AppendLine("    } else {");
        sb.AppendLine("        $candidates = switch ($commands[0]) {");
        foreach (var sub in root.Subcommands.OrderBy(c => c.Name, StringComparer.Ordinal))
        {
            var subOptions = CollectOptionNames(sub);
            var nestedSubs = sub.Subcommands.OrderBy(c => c.Name, StringComparer.Ordinal).ToArray();
            if (nestedSubs.Length > 0)
            {
                sb.AppendLine($"            {PowerShellQuote(sub.Name)} {{");
                sb.AppendLine("                switch ($commands[1]) {");
                foreach (var nested in nestedSubs)
                {
                    var nestedWords = CollectOptionNames(nested)
                        .Concat(subOptions)
                        .Distinct(StringComparer.Ordinal)
                        .OrderBy(w => w, StringComparer.Ordinal)
                        .Select(PowerShellQuote);
                    sb.AppendLine($"                    {PowerShellQuote(nested.Name)} {{ @({string.Join(", ", nestedWords)}) + $globalOpts }}");
                }

                var fallbackWords = nestedSubs.Select(s => s.Name)
                    .Concat(subOptions)
                    .Distinct(StringComparer.Ordinal)
                    .Select(PowerShellQuote);
                sb.AppendLine($"                    default {{ @({string.Join(", ", fallbackWords)}) + $globalOpts }}");
                sb.AppendLine("                }");
                sb.AppendLine("            }");
            }
            else
            {
                var leafWords = subOptions.Select(PowerShellQuote);
                sb.AppendLine($"            {PowerShellQuote(sub.Name)} {{ @({string.Join(", ", leafWords)}) + $globalOpts }}");
            }
        }

        sb.AppendLine("            default { $globalOpts }");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("    $candidates | Where-Object { $_ -like \"$wordToComplete*\" } | ForEach-Object {");
        sb.AppendLine("        [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', $_)");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string SanitizeShellIdentifier(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_');
        }

        return sb.Length == 0 ? "cubebuilder" : sb.ToString();
    }

    private static string FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var idx = text.IndexOfAny(['\r', '\n']);
        return (idx >= 0 ? text[..idx] : text).Trim();
    }

    private static string ShellQuote(string text) => "'" + text.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static string EscapeFish(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal);

    // Backslashes are literal in PowerShell single-quoted strings.
    private static string PowerShellQuote(string text) => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static string EscapeZshDescription(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace(":", "\\:", StringComparison.Ordinal)
            .Replace("[", "\\[", StringComparison.Ordinal)
            .Replace("]", "\\]", StringComparison.Ordinal)
            .Replace("'", "'\\''", StringComparison.Ordinal);
    }
}
