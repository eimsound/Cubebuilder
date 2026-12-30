using System.Globalization;

namespace Cubebuilder.Core.Plugin;

public enum PluginFlagType
{
    String = 0,
    Bool = 1,
    Int = 2,
    StringArray = 3,
    Float = 4,
    StringSlice = 5
}

/// <summary>
/// Provider-agnostic CLI flag definition and value holder used by plugins to declare flags
/// without taking a dependency on a specific command-line parser.
/// </summary>
public sealed class PluginFlag
{
    private readonly Action<object?>? _onSet;
    private readonly object? _defaultValue;
    private object? _value;

    public string Name { get; }

    public string? ShortAlias { get; }

    public PluginFlagType Type { get; }

    public string Description { get; }

    public object? DefaultValue => CloneValue(_defaultValue);

    public object? Value
    {
        get => CloneValue(_value);
        internal set => _value = CloneValue(value);
    }

    public bool IsSet { get; internal set; }

    internal PluginFlag(
        string name,
        PluginFlagType type,
        object? defaultValue,
        string description,
        string? shortAlias,
        Action<object?>? onSet)
    {
        Name = name;
        Type = type;
        _defaultValue = CloneValue(defaultValue);
        _value = CloneValue(defaultValue);
        Description = description ?? string.Empty;
        ShortAlias = string.IsNullOrWhiteSpace(shortAlias) ? null : shortAlias.TrimStart('-');
        _onSet = onSet;
    }

    internal void ApplyValue(object? convertedValue, bool isExplicit)
    {
        _value = CloneValue(convertedValue);
        IsSet = isExplicit;
        _onSet?.Invoke(CloneValue(_value));
    }

    private static object? CloneValue(object? value) => value is string[] arr ? (string[])arr.Clone() : value;
}

/// <summary>
/// Lightweight flag declaration and binding container for plugin subcommands.
/// </summary>
public sealed class PluginFlagSet
{
    private readonly Dictionary<string, PluginFlag> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PluginFlag> _byAlias = new(StringComparer.Ordinal);
    private readonly List<PluginFlag> _ordered = [];

    public IReadOnlyList<PluginFlag> Flags => _ordered.AsReadOnly();

    public PluginFlag AddString(
        string name,
        string defaultValue = "",
        string description = "",
        string? shortAlias = null,
        Action<string>? onSet = null)
    {
        return Register(
            name,
            PluginFlagType.String,
            defaultValue ?? string.Empty,
            description,
            shortAlias,
            onSet is null ? null : v => onSet((string)(v ?? string.Empty)));
    }

    public PluginFlag AddBool(
        string name,
        bool defaultValue = false,
        string description = "",
        string? shortAlias = null,
        Action<bool>? onSet = null)
    {
        return Register(
            name,
            PluginFlagType.Bool,
            defaultValue,
            description,
            shortAlias,
            onSet is null ? null : v => onSet(v is true));
    }

    public PluginFlag AddInt(
        string name,
        int defaultValue = 0,
        string description = "",
        string? shortAlias = null,
        Action<int>? onSet = null)
    {
        return Register(
            name,
            PluginFlagType.Int,
            defaultValue,
            description,
            shortAlias,
            onSet is null ? null : v => onSet(v is int i ? i : 0));
    }

    public PluginFlag AddFloat(
        string name,
        double defaultValue = 0.0,
        string description = "",
        string? shortAlias = null,
        Action<double>? onSet = null)
    {
        return Register(
            name,
            PluginFlagType.Float,
            defaultValue,
            description,
            shortAlias,
            onSet is null ? null : v => onSet(v is double d ? d : 0.0));
    }

    public PluginFlag AddStringArray(
        string name,
        IEnumerable<string>? defaultValue = null,
        string description = "",
        string? shortAlias = null,
        Action<string[]>? onSet = null)
    {
        var defaults = defaultValue?.ToArray() ?? [];
        return Register(
            name,
            PluginFlagType.StringArray,
            defaults,
            description,
            shortAlias,
            onSet is null ? null : v => onSet(v as string[] ?? []));
    }

    public PluginFlag AddStringSlice(
        string name,
        IEnumerable<string>? defaultValue = null,
        string description = "",
        string? shortAlias = null,
        Action<string[]>? onSet = null)
    {
        var defaults = defaultValue?.ToArray() ?? [];
        return Register(
            name,
            PluginFlagType.StringSlice,
            defaults,
            description,
            shortAlias,
            onSet is null ? null : v => onSet(v as string[] ?? []));
    }

    public bool Contains(string nameOrAlias) => Find(nameOrAlias) is not null;

    public PluginFlag? Find(string nameOrAlias)
    {
        if (string.IsNullOrWhiteSpace(nameOrAlias))
        {
            return null;
        }

        var normalized = nameOrAlias.TrimStart('-');
        if (string.IsNullOrEmpty(normalized))
        {
            return null;
        }

        if (_byName.TryGetValue(normalized, out var flag))
        {
            return flag;
        }

        return _byAlias.TryGetValue(normalized, out flag) ? flag : null;
    }

    public bool TryGet<T>(string nameOrAlias, out T? value)
    {
        var flag = Find(nameOrAlias);
        if (flag is null)
        {
            value = default;
            return false;
        }

        if (flag.Value is T typed)
        {
            value = typed;
            return true;
        }

        if (flag.Value is string[] arr && typeof(T) == typeof(IReadOnlyList<string>))
        {
            value = (T)(object)arr;
            return true;
        }

        if (flag.Value is string[] arrList && typeof(T) == typeof(List<string>))
        {
            value = (T)(object)arrList.ToList();
            return true;
        }

        value = default;
        return false;
    }

    public T Get<T>(string nameOrAlias)
    {
        if (TryGet<T>(nameOrAlias, out var value) && value is not null)
        {
            return value;
        }

        var flag = Find(nameOrAlias);
        if (flag is null)
        {
            throw new KeyNotFoundException($"Flag '{nameOrAlias}' is not defined in this flag set.");
        }

        throw new InvalidCastException($"Flag '{flag.Name}' of type {flag.Type} cannot be read as {typeof(T).Name}.");
    }

    public void SetValue(string nameOrAlias, object? value, bool isExplicit = true)
    {
        var flag = Find(nameOrAlias)
                   ?? throw new KeyNotFoundException($"Flag '{nameOrAlias}' is not defined in this flag set.");

        var converted = ConvertForFlag(flag, value);
        flag.ApplyValue(converted, isExplicit);
    }

    private PluginFlag Register(
        string name,
        PluginFlagType type,
        object? defaultValue,
        string description,
        string? shortAlias,
        Action<object?>? onSet)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Flag name cannot be empty.", nameof(name));
        }

        var normalizedName = name.Trim().TrimStart('-');
        if (string.IsNullOrEmpty(normalizedName))
        {
            throw new ArgumentException($"Flag name '{name}' cannot consist solely of '-' characters.", nameof(name));
        }

        if (_byName.ContainsKey(normalizedName) || _byAlias.ContainsKey(normalizedName))
        {
            throw new ArgumentException($"Flag '--{normalizedName}' collides with an already registered flag name or alias.", nameof(name));
        }

        string? normalizedAlias = null;
        if (!string.IsNullOrWhiteSpace(shortAlias))
        {
            normalizedAlias = shortAlias.Trim().TrimStart('-');
            if (string.IsNullOrEmpty(normalizedAlias))
            {
                throw new ArgumentException($"Flag short alias '{shortAlias}' cannot consist solely of '-' characters.", nameof(shortAlias));
            }

            if (string.Equals(normalizedAlias, normalizedName, StringComparison.Ordinal)
                || _byAlias.ContainsKey(normalizedAlias)
                || _byName.ContainsKey(normalizedAlias))
            {
                throw new ArgumentException($"Flag short alias '-{normalizedAlias}' collides with an already registered flag name or alias.", nameof(shortAlias));
            }
        }

        var flag = new PluginFlag(normalizedName, type, defaultValue, description, normalizedAlias, onSet);
        _byName[normalizedName] = flag;
        if (normalizedAlias is not null)
        {
            _byAlias[normalizedAlias] = flag;
        }

        _ordered.Add(flag);
        return flag;
    }

    private static object ConvertForFlag(PluginFlag flag, object? value)
    {
        return flag.Type switch
        {
            PluginFlagType.String => value?.ToString() ?? string.Empty,
            PluginFlagType.Bool => value switch
            {
                bool b => b,
                string s when bool.TryParse(s, out var parsed) => parsed,
                _ => throw new FormatException($"Cannot convert '{value}' to bool for flag '--{flag.Name}'.")
            },
            PluginFlagType.Int => value switch
            {
                int i => i,
                long l => checked((int)l),
                string s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => throw new FormatException($"Cannot convert '{value}' to int for flag '--{flag.Name}'.")
            },
            PluginFlagType.Float => value switch
            {
                double d => d,
                float f => (double)f,
                decimal m => (double)m,
                int i => (double)i,
                long l => (double)l,
                string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                    && !double.IsNaN(parsed) && !double.IsInfinity(parsed) => parsed,
                _ => throw new FormatException($"Cannot convert '{value}' to float for flag '--{flag.Name}'.")
            },
            PluginFlagType.StringArray or PluginFlagType.StringSlice => value switch
            {
                null => Array.Empty<string>(),
                string[] arr => (string[])arr.Clone(),
                IEnumerable<string> seq => seq.ToArray(),
                string s when flag.Type == PluginFlagType.StringArray => [s],
                string s => string.IsNullOrEmpty(s)
                    ? Array.Empty<string>()
                    : s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                _ => throw new FormatException($"Cannot convert '{value}' to string[] for flag '--{flag.Name}'.")
            },
            _ => throw new InvalidOperationException($"Unsupported flag type '{flag.Type}'.")
        };
    }
}
