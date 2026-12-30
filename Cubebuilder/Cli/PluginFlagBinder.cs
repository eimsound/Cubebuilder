using System.CommandLine;
using Cubebuilder.Core.Plugin;

namespace Cubebuilder.Cli;

/// <summary>
/// Dynamically binds <see cref="PluginFlagSet"/> definitions from one or more plugin subcommands
/// onto a <see cref="System.CommandLine.Command"/>, deduplicating shared flags across bundled plugins
/// and propagating parsed CLI values back to every plugin flag set that declared each flag.
/// </summary>
public sealed class PluginFlagBinder
{
    private sealed class BoundFlagEntry(
        string normalizedName,
        PluginFlagType flagType,
        Option cliOption)
    {
        public string NormalizedName { get; } = normalizedName;
        public PluginFlagType FlagType { get; } = flagType;
        public Option CliOption { get; } = cliOption;
        public List<PluginFlagSet> Targets { get; } = [];
    }

    private readonly Dictionary<string, BoundFlagEntry> _entries = new(StringComparer.Ordinal);
    private readonly HashSet<string> _usedAliases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Option> _existingOptions = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates a binder inspecting any options already attached to <paramref name="command"/>
    /// (and optionally inherited recursive options from parent commands).
    /// </summary>
    public PluginFlagBinder(Command command, IEnumerable<Option>? inheritedOptions = null)
    {
        ArgumentNullException.ThrowIfNull(command);

        RegisterExisting(command.Options);
        if (inheritedOptions is not null)
        {
            RegisterExisting(inheritedOptions);
        }
    }

    private void RegisterExisting(IEnumerable<Option> options)
    {
        foreach (var opt in options)
        {
            var normalized = opt.Name.TrimStart('-');
            _existingOptions.TryAdd(normalized, opt);
            _usedAliases.Add(opt.Name);
            foreach (var alias in opt.Aliases)
            {
                _usedAliases.Add(alias);
                _existingOptions.TryAdd(alias.TrimStart('-'), opt);
            }
        }
    }

    /// <summary>
    /// Calls <see cref="ISubcommand.BindFlags"/> for <paramref name="subcommand"/> and attaches
    /// any newly discovered flags to <paramref name="command"/>, deduplicating flags shared across plugins.
    /// </summary>
    public PluginFlagSet Bind(Command command, ISubcommand subcommand)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(subcommand);

        var flagSet = new PluginFlagSet();
        subcommand.BindFlags(flagSet);

        foreach (var flag in flagSet.Flags)
        {
            if (_entries.TryGetValue(flag.Name, out var existingEntry))
            {
                if (existingEntry.FlagType != flag.Type)
                {
                    throw new InvalidOperationException(
                        $"Flag '--{flag.Name}' has conflicting types across plugins ({existingEntry.FlagType} vs {flag.Type}).");
                }

                AttachAlias(existingEntry.CliOption, flag.ShortAlias);
                existingEntry.Targets.Add(flagSet);
                continue;
            }

            // If the command already defines this option (e.g., --plural on create api/webhook),
            // verify type compatibility before reusing it so incompatible built-in flags (or --help)
            // fail early with a clear conflict error instead of InvalidCastException at parse time.
            if (_existingOptions.TryGetValue(flag.Name, out var preExistingOption))
            {
                if (!IsCompatibleOptionType(preExistingOption, flag.Type))
                {
                    throw new InvalidOperationException(
                        $"Flag '--{flag.Name}' ({flag.Type}) conflicts with existing CLI option '{preExistingOption.Name}' (type '{preExistingOption.ValueType.Name}').");
                }

                AttachAlias(preExistingOption, flag.ShortAlias);
                var linked = new BoundFlagEntry(flag.Name, flag.Type, preExistingOption);
                linked.Targets.Add(flagSet);
                _entries[flag.Name] = linked;
                continue;
            }

            var cliOption = CreateCliOption(flag);
            command.Add(cliOption);

            var entry = new BoundFlagEntry(flag.Name, flag.Type, cliOption);
            entry.Targets.Add(flagSet);
            _entries[flag.Name] = entry;
            _existingOptions[flag.Name] = cliOption;
        }

        return flagSet;
    }

    /// <summary>
    /// Propagates effective CLI values, including shared defaults, from <paramref name="parseResult"/>
    /// into every bound <see cref="PluginFlagSet"/> that declared the corresponding flag.
    /// </summary>
    public void ApplyParsedValues(ParseResult parseResult)
    {
        ArgumentNullException.ThrowIfNull(parseResult);

        foreach (var entry in _entries.Values)
        {
            var optionResult = parseResult.GetResult(entry.CliOption);
            object? parsedValue = entry.FlagType switch
            {
                PluginFlagType.String => parseResult.GetValue((Option<string>)entry.CliOption) ?? string.Empty,
                PluginFlagType.Bool => parseResult.GetValue((Option<bool>)entry.CliOption),
                PluginFlagType.Int => parseResult.GetValue((Option<int>)entry.CliOption),
                PluginFlagType.Float => parseResult.GetValue((Option<double>)entry.CliOption),
                PluginFlagType.StringArray => parseResult.GetValue((Option<string[]>)entry.CliOption) ?? [],
                PluginFlagType.StringSlice => FlattenStringArray(parseResult.GetValue((Option<string[]>)entry.CliOption)),
                _ => throw new InvalidOperationException($"Unsupported plugin flag type '{entry.FlagType}'.")
            };

            foreach (var target in entry.Targets)
            {
                target.SetValue(entry.NormalizedName, parsedValue, isExplicit: optionResult is { Implicit: false });
            }
        }
    }

    private static bool IsCompatibleOptionType(Option option, PluginFlagType flagType) =>
        flagType switch
        {
            PluginFlagType.String => option is Option<string>,
            PluginFlagType.Bool => option is Option<bool>,
            PluginFlagType.Int => option is Option<int>,
            PluginFlagType.Float => option is Option<double>,
            PluginFlagType.StringArray or PluginFlagType.StringSlice => option is Option<string[]>,
            _ => false
        };

    private Option CreateCliOption(PluginFlag flag)
    {
        var longName = "--" + flag.Name;
        var aliases = BuildAliases(flag.ShortAlias);
        _usedAliases.Add(longName);
        foreach (var alias in aliases)
        {
            _usedAliases.Add(alias);
        }

        switch (flag.Type)
        {
            case PluginFlagType.String:
            {
                var defaultStr = flag.DefaultValue as string ?? string.Empty;
                return new Option<string>(longName, aliases)
                {
                    Description = flag.Description,
                    DefaultValueFactory = _ => defaultStr
                };
            }
            case PluginFlagType.Bool:
            {
                var defaultBool = flag.DefaultValue is true;
                return new Option<bool>(longName, aliases)
                {
                    Description = flag.Description,
                    DefaultValueFactory = _ => defaultBool
                };
            }
            case PluginFlagType.Int:
            {
                var defaultInt = flag.DefaultValue is int i ? i : 0;
                return new Option<int>(longName, aliases)
                {
                    Description = flag.Description,
                    DefaultValueFactory = _ => defaultInt
                };
            }
            case PluginFlagType.Float:
            {
                var defaultFloat = flag.DefaultValue switch
                {
                    double d => d,
                    float f => f,
                    int i => i,
                    long l => l,
                    decimal m => (double)m,
                    _ => 0d
                };
                return new Option<double>(longName, aliases)
                {
                    Description = flag.Description,
                    DefaultValueFactory = _ => defaultFloat
                };
            }
            case PluginFlagType.StringSlice:
            case PluginFlagType.StringArray:
            {
                var defaultArr = flag.DefaultValue is string[] arr ? (string[])arr.Clone() : [];
                return new Option<string[]>(longName, aliases)
                {
                    Description = flag.Description,
                    AllowMultipleArgumentsPerToken = false,
                    DefaultValueFactory = _ => (string[])defaultArr.Clone()
                };
            }
            default:
                throw new InvalidOperationException($"Unsupported plugin flag type '{flag.Type}'.");
        }
    }

    private void AttachAlias(Option option, string? shortAlias)
    {
        foreach (var alias in BuildAliases(shortAlias))
        {
            option.Aliases.Add(alias);
            _usedAliases.Add(alias);
        }
    }

    private string[] BuildAliases(string? shortAlias)
    {
        if (string.IsNullOrWhiteSpace(shortAlias))
        {
            return [];
        }

        var candidate = "-" + shortAlias.TrimStart('-');
        return _usedAliases.Contains(candidate) ? [] : [candidate];
    }

    private static string[] FlattenStringArray(string[]? raw)
    {
        if (raw is null || raw.Length == 0)
        {
            return [];
        }

        var items = new List<string>(raw.Length);
        foreach (var entry in raw)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            foreach (var part in entry.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                items.Add(part);
            }
        }

        return items.ToArray();
    }
}
