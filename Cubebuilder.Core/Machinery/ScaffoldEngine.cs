using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.RegularExpressions;
using Cubebuilder.Core.Config;
using Cubebuilder.Core.Model;
using KubeMachinery.FileSystem;
using KubeMachinery.Inflection;
using Scriban;
using Scriban.Runtime;
using Scriban.Syntax;

namespace Cubebuilder.Core.Machinery;

/// <summary>
/// Scaffolding execution engine that injects project context into builders, renders Scriban templates
/// (including custom delimiters), performs idempotent indentation-preserving marker insertions,
/// and persists files through <see cref="IFileSystem"/>.
/// </summary>
public sealed partial class ScaffoldEngine
{
    [GeneratedRegex(@"\bYEAR\b", RegexOptions.Compiled)]
    private static partial Regex YearPlaceholderRegex();

    [GeneratedRegex(@"\{\{|\}\}", RegexOptions.Compiled)]
    private static partial Regex ScribanDelimiterRegex();

    private readonly IFileSystem _fileSystem;
    private readonly IConfig? _config;
    private readonly string _boilerplate;
    private readonly Resource? _resource;

    public bool RootDir { get; }

    public ScaffoldEngine(
        IFileSystem fileSystem,
        IConfig? config = null,
        string? boilerplate = null,
        Resource? resource = null,
        bool rootDir = false)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        _fileSystem = WorkspacePaths.Confine(fileSystem);
        _config = config;
        _boilerplate = string.IsNullOrEmpty(boilerplate) ? string.Empty : SubstituteYear(boilerplate);
        _resource = resource;
        RootDir = rootDir;
    }

    /// <summary>
    /// Replaces standalone <c>YEAR</c> placeholders with the current year.
    /// </summary>
    public static string SubstituteYear(string boilerplate, int? year = null)
    {
        if (string.IsNullOrEmpty(boilerplate))
        {
            return string.Empty;
        }

        var resolvedYear = (year ?? DateTime.Now.Year).ToString(CultureInfo.InvariantCulture);
        return YearPlaceholderRegex().Replace(boilerplate, resolvedYear);
    }

    public void Execute(params IBuilder[] builders) => Execute((IEnumerable<IBuilder>)builders);

    public void Execute(IEnumerable<IBuilder> builders)
    {
        ArgumentNullException.ThrowIfNull(builders);

        var files = new Dictionary<string, ScaffoldFile>(StringComparer.Ordinal);
        var order = new List<string>();

        foreach (var builder in builders)
        {
            ArgumentNullException.ThrowIfNull(builder);
            InjectInto(builder);

            if (builder is IRequiresValidation requiresValidation)
            {
                try
                {
                    requiresValidation.Validate();
                }
                catch (Exception ex) when (ex is not ScaffoldValidationException)
                {
                    throw new ScaffoldValidationException(
                        $"Validation failed for builder '{builder.GetType().Name}': {ex.Message}", ex);
                }
            }

            if (builder is ITemplate template)
            {
                BuildFileModel(template, files, order);
            }

            if (builder is IInserter inserter)
            {
                UpdateFileModel(inserter, files, order);
            }
        }

        CommitFiles(order.Select(path => files[path]));
    }

    private void InjectInto(IBuilder builder)
    {
        if (_config is not null)
        {
            if (builder is IHasDomain hasDomain)
            {
                hasDomain.InjectDomain(_config.Domain);
            }

            if (builder is IHasRepository hasRepository)
            {
                hasRepository.InjectRepository(_config.Repository);
            }

            if (builder is IHasProjectName hasProjectName)
            {
                hasProjectName.InjectProjectName(_config.ProjectName);
            }

            if (builder is IHasMultiGroup hasMultiGroup)
            {
                hasMultiGroup.InjectMultiGroup(_config.IsMultiGroup());
            }

            if (builder is IHasNamespaced hasNamespaced)
            {
                hasNamespaced.InjectNamespaced(_config.IsNamespaced());
            }
        }

        if (builder is IHasBoilerplate hasBoilerplate)
        {
            hasBoilerplate.InjectBoilerplate(_boilerplate);
        }

        if (_resource is not null && builder is IHasResource hasResource)
        {
            hasResource.InjectResource(_resource);
        }
    }

    private void BuildFileModel(
        ITemplate template,
        Dictionary<string, ScaffoldFile> files,
        List<string> order)
    {
        try
        {
            template.SetTemplateDefaults();
        }
        catch (Exception ex) when (ex is not SetTemplateDefaultsException)
        {
            throw new SetTemplateDefaultsException(
                $"Failed to set template defaults for '{template.GetType().Name}': {ex.Message}", ex);
        }

        var path = ResolvePath(template.Path);

        if (files.ContainsKey(path))
        {
            switch (template.IfExistsAction)
            {
                case IfExistsAction.SkipFile:
                    return;
                case IfExistsAction.Error:
                    throw new ModelAlreadyExistsException(path);
                case IfExistsAction.OverwriteFile:
                    break;
                default:
                    throw new UnknownIfExistsActionException(path, template.IfExistsAction);
            }
        }
        else
        {
            order.Add(path);
        }

        var rendered = RenderTemplate(template, path);
        files[path] = new ScaffoldFile(path, rendered, template.IfExistsAction);
    }

    private string RenderTemplate(ITemplate template, string path)
    {
        var rawBody = template.TemplateBody ?? string.Empty;
        var left = string.IsNullOrEmpty(template.LeftDelimiter) ? "{{" : template.LeftDelimiter;
        var right = string.IsNullOrEmpty(template.RightDelimiter) ? "}}" : template.RightDelimiter;

        var scribanSource = (left == "{{" && right == "}}")
            ? rawBody
            : RewriteCustomDelimiters(rawBody, left, right);

        var parsed = Template.Parse(scribanSource, path);
        if (parsed.HasErrors)
        {
            var messages = string.Join("; ", parsed.Messages.Select(m => m.ToString()));
            throw new TemplateRenderException(path, $"Template parse error: {messages}");
        }

        var globals = CreateDefaultFunctionsScriptObject();
        PopulateTemplateVariablesIntoScriptObject(globals, template);

        if (template is IHasCustomTemplateFunctions customFuncs)
        {
            var funcs = customFuncs.GetCustomTemplateFunctions();
            if (funcs is not null)
            {
                foreach (var (name, del) in funcs)
                {
                    globals[name] = WrapCustomFunction(name, del);
                }
            }
        }

        var context = new TemplateContext(new ScriptObject())
        {
            StrictVariables = true,
            EnableRelaxedMemberAccess = false
        };
        context.PushGlobal(globals);

        try
        {
            return parsed.Render(context);
        }
        catch (NotSupportedException)
        {
            throw;
        }
        catch (ScriptRuntimeException ex) when (ex.InnerException is NotSupportedException notSupported)
        {
            ExceptionDispatchInfo.Capture(notSupported).Throw();
            throw;
        }
        catch (Exception ex) when (ex is not TemplateRenderException)
        {
            throw new TemplateRenderException(path, ex.Message, ex);
        }
    }

    /// <summary>
    /// Translates templates using custom delimiters (e.g. <c>[[</c>/<c>]]</c> or <c>&lt;%</c>/<c>%&gt;</c>)
    /// into Scriban's native <c>{{</c>/<c>}}</c> while escaping any literal <c>{{</c> and <c>}}</c>
    /// so Helm charts and nested templates pass through verbatim.
    /// </summary>
    internal static string RewriteCustomDelimiters(string source, string left, string right)
    {
        var sb = new StringBuilder(source.Length + 64);
        var pos = 0;

        while (pos < source.Length)
        {
            var openIdx = source.IndexOf(left, pos, StringComparison.Ordinal);
            if (openIdx < 0)
            {
                AppendEscapedLiteral(sb, source[pos..]);
                break;
            }

            if (openIdx > pos)
            {
                AppendEscapedLiteral(sb, source[pos..openIdx]);
            }

            var exprStart = openIdx + left.Length;
            var closeIdx = FindClosingDelimiter(source, exprStart, right);
            if (closeIdx < 0)
            {
                // Unclosed custom delimiter: treat remaining text as literal.
                AppendEscapedLiteral(sb, source[openIdx..]);
                break;
            }

            var expr = source[exprStart..closeIdx];
            sb.Append("{{");
            sb.Append(expr);
            sb.Append("}}");
            pos = closeIdx + right.Length;
        }

        return sb.ToString();
    }

    private static int FindClosingDelimiter(string source, int startIndex, string right)
    {
        char? quote = null;
        var lineComment = false;
        for (var i = startIndex; i < source.Length; i++)
        {
            var ch = source[i];
            if (quote.HasValue)
            {
                if (quote.Value == '`')
                {
                    if (ch == '`')
                    {
                        if (i + 1 < source.Length && source[i + 1] == '`')
                        {
                            i++;
                        }
                        else
                        {
                            quote = null;
                        }
                    }
                }
                else
                {
                    if (ch == '\\')
                    {
                        i++;
                        continue;
                    }

                    if (ch == quote.Value)
                    {
                        quote = null;
                    }
                }

                continue;
            }

            if (source.AsSpan(i).StartsWith(right.AsSpan(), StringComparison.Ordinal))
            {
                return i;
            }

            if (lineComment)
            {
                lineComment = ch is not ('\r' or '\n');
                continue;
            }

            if (ch == '#')
            {
                lineComment = true;
                continue;
            }

            if (ch is '"' or '\'' or '`')
            {
                quote = ch;
            }
        }

        return -1;
    }

    private static void AppendEscapedLiteral(StringBuilder sb, string literal)
    {
        var escaped = ScribanDelimiterRegex().Replace(
            literal,
            m => m.Value == "{{" ? "{{ \"{{\" }}" : "{{ \"}}\" }}");
        sb.Append(escaped);
    }

    private static ScriptObject CreateDefaultFunctionsScriptObject()
    {
        var funcs = new ScriptObject();
        funcs["lower"] = new AotScriptFunction(static args => (AsString(ArgAt(args, 0)) ?? string.Empty).ToLowerInvariant());
        funcs["upper"] = new AotScriptFunction(static args => (AsString(ArgAt(args, 0)) ?? string.Empty).ToUpperInvariant());
        funcs["title"] = new AotScriptFunction(static args => TitleCaseNoLower(AsString(ArgAt(args, 0))));
        funcs["pascal"] = new AotScriptFunction(static args => KubeInflector.Pascalize(AsString(ArgAt(args, 0)) ?? string.Empty));
        funcs["camel"] = new AotScriptFunction(static args => KubeInflector.Camelize(AsString(ArgAt(args, 0)) ?? string.Empty));
        funcs["snake"] = new AotScriptFunction(static args => KubeInflector.Underscore(AsString(ArgAt(args, 0)) ?? string.Empty));
        funcs["kebab"] = new AotScriptFunction(static args => KubeInflector.Dasherize(AsString(ArgAt(args, 0)) ?? string.Empty));
        funcs["plural"] = new AotScriptFunction(static args => KubeInflector.Pluralize(AsString(ArgAt(args, 0)) ?? string.Empty));
        funcs["singular"] = new AotScriptFunction(static args => KubeInflector.Singularize(AsString(ArgAt(args, 0)) ?? string.Empty));
        funcs["replace"] = new AotScriptFunction(static args =>
        {
            var str = AsString(ArgAt(args, 0)) ?? string.Empty;
            var oldVal = AsString(ArgAt(args, 1));
            var newVal = AsString(ArgAt(args, 2));
            return string.IsNullOrEmpty(oldVal)
                ? str
                : str.Replace(oldVal, newVal ?? string.Empty, StringComparison.Ordinal);
        });
        funcs["trim_prefix"] = new AotScriptFunction(static args =>
        {
            var str = AsString(ArgAt(args, 0)) ?? string.Empty;
            var prefix = AsString(ArgAt(args, 1));
            return !string.IsNullOrEmpty(prefix) && str.StartsWith(prefix, StringComparison.Ordinal)
                ? str[prefix.Length..]
                : str;
        });
        funcs["trim_suffix"] = new AotScriptFunction(static args =>
        {
            var str = AsString(ArgAt(args, 0)) ?? string.Empty;
            var suffix = AsString(ArgAt(args, 1));
            return !string.IsNullOrEmpty(suffix) && str.EndsWith(suffix, StringComparison.Ordinal)
                ? str[..^suffix.Length]
                : str;
        });
        funcs["contains"] = new AotScriptFunction(static args =>
        {
            var str = AsString(ArgAt(args, 0)) ?? string.Empty;
            var value = AsString(ArgAt(args, 1));
            return value is not null && str.Contains(value, StringComparison.Ordinal);
        });
        funcs["hash_fnv"] = new AotScriptFunction(static args => ComputeFnv1a32Hex(AsString(ArgAt(args, 0))));
        funcs["is_empty"] = new AotScriptFunction(static args => string.IsNullOrEmpty(AsString(ArgAt(args, 0))));
        return funcs;
    }

    /// <summary>
    /// Matches Go's <c>cases.Title(language.Und, cases.NoLower)</c>: upper-cases the first letter of each word
    /// without lower-casing remaining characters, splitting camelCase, or replacing punctuation.
    /// </summary>
    private static string TitleCaseNoLower(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var chars = input.ToCharArray();
        var startOfWord = true;
        for (var i = 0; i < chars.Length; i++)
        {
            var ch = chars[i];
            if (char.IsLetterOrDigit(ch))
            {
                if (startOfWord && char.IsLetter(ch))
                {
                    chars[i] = char.ToUpperInvariant(ch);
                }

                startOfWord = false;
            }
            else if (ch != '_')
            {
                startOfWord = true;
            }
        }

        return new string(chars);
    }

    private void PopulateTemplateVariablesIntoScriptObject(ScriptObject target, ITemplate template)
    {
        var variables = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Boilerplate"] = _boilerplate,
            ["Domain"] = _config?.Domain ?? string.Empty,
            ["Repository"] = _config?.Repository ?? string.Empty,
            ["ProjectName"] = _config?.ProjectName ?? string.Empty,
            ["MultiGroup"] = _config?.IsMultiGroup() ?? false,
            ["Namespaced"] = _config?.IsNamespaced() ?? false,
            ["Resource"] = _resource
        };
        template.PopulateTemplateVariables(variables);
        new ScriptValueConverter().CopyDictionaryToScriptObject(variables, target);
    }

    private static IScriptCustomFunction WrapCustomFunction(string name, Delegate del)
    {
        ArgumentNullException.ThrowIfNull(del);

        return del switch
        {
            Func<string?> fn => new AotScriptFunction(_ => fn()),
            Func<bool> fn => new AotScriptFunction(_ => fn()),
            Func<int> fn => new AotScriptFunction(_ => fn()),
            Func<object?> fn => new AotScriptFunction(_ => fn()),

            Func<object?, string?> fn => new AotScriptFunction(args => fn(ArgAt(args, 0))),
            Func<object?, bool> fn => new AotScriptFunction(args => fn(ArgAt(args, 0))),
            Func<object?, int> fn => new AotScriptFunction(args => fn(ArgAt(args, 0))),
            Func<object?, object?> fn => new AotScriptFunction(args => fn(ArgAt(args, 0))),
            Func<object?[], object?> fn => new AotScriptFunction(args => fn(ToObjectArray(args))),
            Func<string?, string?> fn => new AotScriptFunction(args => fn(AsString(ArgAt(args, 0)))),
            Func<string?, bool> fn => new AotScriptFunction(args => fn(AsString(ArgAt(args, 0)))),
            Func<string?, int> fn => new AotScriptFunction(args => fn(AsString(ArgAt(args, 0)))),
            Func<string?, object?> fn => new AotScriptFunction(args => fn(AsString(ArgAt(args, 0)))),

            Func<object?, object?, object?> fn => new AotScriptFunction(args => fn(ArgAt(args, 0), ArgAt(args, 1))),
            Func<string?, string?, string?> fn => new AotScriptFunction(args => fn(AsString(ArgAt(args, 0)), AsString(ArgAt(args, 1)))),
            Func<string?, string?, bool> fn => new AotScriptFunction(args => fn(AsString(ArgAt(args, 0)), AsString(ArgAt(args, 1)))),
            Func<string?, string?, object?> fn => new AotScriptFunction(args => fn(AsString(ArgAt(args, 0)), AsString(ArgAt(args, 1)))),

            Func<object?, object?, object?, object?> fn => new AotScriptFunction(args => fn(ArgAt(args, 0), ArgAt(args, 1), ArgAt(args, 2))),
            Func<string?, string?, string?, string?> fn => new AotScriptFunction(args => fn(AsString(ArgAt(args, 0)), AsString(ArgAt(args, 1)), AsString(ArgAt(args, 2)))),
            Func<string?, string?, string?, bool> fn => new AotScriptFunction(args => fn(AsString(ArgAt(args, 0)), AsString(ArgAt(args, 1)), AsString(ArgAt(args, 2)))),
            Func<string?, string?, string?, object?> fn => new AotScriptFunction(args => fn(AsString(ArgAt(args, 0)), AsString(ArgAt(args, 1)), AsString(ArgAt(args, 2)))),

            _ => throw new NotSupportedException(
                $"Custom template function '{name}' uses unsupported delegate type '{del.GetType().Name}'. " +
                "Use Func<object?[], object?> or a supported string/object Func<...> signature for Native AOT compatibility.")
        };
    }

    private static object? ArgAt(ScriptArray arguments, int index) =>
        index < arguments.Count ? arguments[index] : null;

    private static object?[] ToObjectArray(ScriptArray arguments)
    {
        var result = new object?[arguments.Count];
        for (var i = 0; i < arguments.Count; i++)
        {
            result[i] = arguments[i];
        }

        return result;
    }

    private static string? AsString(object? value) => value switch
    {
        null => null,
        string s => s,
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString()
    };

    internal static string ToSnakeCase(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return name;
        }

        var sb = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            var ch = name[i];
            if (char.IsUpper(ch))
            {
                if (i > 0 && name[i - 1] != '_' &&
                    (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1]) ||
                     (i + 1 < name.Length && char.IsLower(name[i + 1]))))
                {
                    sb.Append('_');
                }

                sb.Append(char.ToLowerInvariant(ch));
            }
            else
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }

    private sealed class AotScriptFunction(Func<ScriptArray, object?> invoke) : IScriptCustomFunction
    {
        public int RequiredParameterCount => 0;

        public int ParameterCount => 0;

        public ScriptVarParamKind VarParamKind => ScriptVarParamKind.Direct;

        public Type ReturnType => typeof(object);

        public ScriptParameterInfo GetParameterInfo(int index) => new(typeof(object), $"arg{index}");

        public object? Invoke(
            TemplateContext context,
            ScriptNode? callerContext,
            ScriptArray arguments,
            ScriptBlockStatement? blockStatement) =>
            new ScriptValueConverter().ConvertToScriptValue(invoke(arguments));

        public ValueTask<object?> InvokeAsync(
            TemplateContext context,
            ScriptNode? callerContext,
            ScriptArray arguments,
            ScriptBlockStatement? blockStatement) =>
            new(new ScriptValueConverter().ConvertToScriptValue(invoke(arguments)));
    }

    private static string ComputeFnv1a32Hex(string? input)
    {
        const uint offsetBasis = 2166136261u;
        const uint prime = 16777619u;

        var hash = offsetBasis;
        if (!string.IsNullOrEmpty(input))
        {
            var bytes = Encoding.UTF8.GetBytes(input);
            foreach (var b in bytes)
            {
                hash ^= b;
                hash *= prime;
            }
        }

        return hash.ToString("x8", CultureInfo.InvariantCulture);
    }

    private void UpdateFileModel(
        IInserter inserter,
        Dictionary<string, ScaffoldFile> files,
        List<string> order)
    {
        var path = ResolvePath(inserter.Path);
        var ifNotExists = inserter is IHasIfNotExistsAction hasNotExists
            ? hasNotExists.IfNotExistsAction
            : IfNotExistsAction.Error;

        var model = LoadPreviousModel(path, inserter, files, ifNotExists);
        if (model is null)
        {
            return;
        }

        var updated = InsertFragments(model.Contents, GetValidCodeFragments(inserter));
        if (updated == model.Contents)
        {
            return;
        }

        model.Contents = updated;
        model.IfExistsAction = IfExistsAction.OverwriteFile;

        if (!files.ContainsKey(path))
        {
            order.Add(path);
        }

        files[path] = model;
    }

    private ScaffoldFile? LoadPreviousModel(
        string path,
        IInserter inserter,
        Dictionary<string, ScaffoldFile> files,
        IfNotExistsAction ifNotExists)
    {
        if (files.TryGetValue(path, out var inMemory))
        {
            var diskExists = _fileSystem.FileExists(path);
            if (!diskExists)
            {
                return inMemory;
            }

            return inMemory.IfExistsAction switch
            {
                IfExistsAction.SkipFile => new ScaffoldFile(path, _fileSystem.ReadAllText(path), IfExistsAction.OverwriteFile),
                IfExistsAction.Error => throw new FileAlreadyExistsException(path),
                IfExistsAction.OverwriteFile => inMemory,
                _ => throw new UnknownIfExistsActionException(path, inMemory.IfExistsAction)
            };
        }

        if (_fileSystem.FileExists(path))
        {
            return new ScaffoldFile(path, _fileSystem.ReadAllText(path), IfExistsAction.OverwriteFile);
        }

        return ifNotExists switch
        {
            IfNotExistsAction.IgnoreFile => null,
            IfNotExistsAction.CreateFile => CreateSeedModelForMarkers(path, inserter),
            IfNotExistsAction.Error => throw new FileNotFoundException($"File '{path}' does not exist for code insertion.", path),
            _ => throw new FileNotFoundException($"File '{path}' does not exist for code insertion.", path)
        };
    }

    private static ScaffoldFile CreateSeedModelForMarkers(string path, IInserter inserter)
    {
        var sb = new StringBuilder();
        foreach (var marker in inserter.GetMarkers())
        {
            sb.Append(marker.ToString());
            sb.Append('\n');
        }

        return new ScaffoldFile(path, sb.ToString(), IfExistsAction.OverwriteFile);
    }

    private static CodeFragmentsMap GetValidCodeFragments(IInserter inserter)
    {
        var validMarkers = new HashSet<Marker>(inserter.GetMarkers());
        var source = inserter.GetCodeFragments();
        var filtered = new CodeFragmentsMap();

        foreach (var (marker, fragments) in source)
        {
            if (validMarkers.Contains(marker) && fragments.Count > 0)
            {
                filtered[marker] = [.. fragments];
            }
        }

        return filtered;
    }

    private static IEnumerable<string> FilterExistingFragments(List<string> section, List<string> fragments)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var fragment in fragments)
        {
            var lines = SplitLinesTrimmed(fragment);
            if (lines.Length > 0 && seen.Add(string.Join('\n', lines)) && !CodeFragmentExists(section, lines))
            {
                yield return fragment;
            }
        }
    }

    private static bool CodeFragmentExists(List<string> section, string[] lines)
    {
        for (var i = 0; i <= section.Count - lines.Length; i++)
        {
            var j = 0;
            while (j < lines.Length && section[i + j] == lines[j])
            {
                j++;
            }

            if (j == lines.Length)
            {
                return true;
            }
        }

        return false;
    }

    private static string[] SplitLinesTrimmed(string text)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Trim('\n');
        if (string.IsNullOrEmpty(normalized))
        {
            return [];
        }

        return normalized.Split('\n').Select(static l => l.Trim()).ToArray();
    }

    private static string InsertFragments(string content, CodeFragmentsMap codeFragmentsMap)
    {
        if (codeFragmentsMap.Count == 0)
        {
            return content;
        }

        var sb = new StringBuilder(content.Length + 256);
        var section = new List<string>();
        var start = 0;
        var newline = "\n";
        while (start < content.Length)
        {
            var end = content.IndexOf('\n', start);
            if (end >= 0)
            {
                newline = end > start && content[end - 1] == '\r' ? "\r\n" : "\n";
            }

            var next = end < 0 ? content.Length : end + 1;
            var line = content[start..(end < 0 ? next : end)];
            var trimmed = line.Trim();
            var boundary = false;
            foreach (var (marker, fragments) in codeFragmentsMap)
            {
                if (!trimmed.StartsWith(marker.Comment, StringComparison.Ordinal))
                {
                    continue;
                }

                var body = trimmed.AsSpan(marker.Comment.Length).TrimStart();
                boundary |= body.StartsWith(Marker.DefaultPrefix, StringComparison.Ordinal)
                    || body.StartsWith(marker.Prefix, StringComparison.Ordinal);
                if (marker.EqualsLine(line))
                {
                    var indent = GetLeadingWhitespace(line);
                    foreach (var fragment in FilterExistingFragments(section, fragments))
                    {
                        AppendIndentedFragment(sb, fragment, indent, newline);
                    }
                }
            }

            if (boundary)
            {
                section.Clear();
            }
            else
            {
                section.Add(trimmed);
            }

            // Copy the original line verbatim, including mixed endings and a missing final newline.
            sb.Append(content, start, next - start);
            start = next;
        }

        return sb.ToString();
    }

    private static void AppendIndentedFragment(StringBuilder sb, string fragment, string markerIndent, string newline)
    {
        var normalized = fragment.Replace("\r\n", "\n", StringComparison.Ordinal);
        var hadTrailingNewline = normalized.EndsWith('\n');
        var body = hadTrailingNewline ? normalized[..^1] : normalized;
        var lines = body.Split('\n');

        var commonIndent = GetCommonLeadingWhitespace(lines);

        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                sb.Append(newline);
            }
            else
            {
                if (!string.IsNullOrEmpty(markerIndent))
                {
                    sb.Append(markerIndent);
                }

                sb.Append(commonIndent.Length > 0 ? line[commonIndent.Length..] : line);
                sb.Append(newline);
            }
        }
    }

    private static string GetCommonLeadingWhitespace(string[] lines)
    {
        string? common = null;
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var indent = GetLeadingWhitespace(line);
            if (common is null)
            {
                common = indent;
            }
            else
            {
                var minLen = Math.Min(common.Length, indent.Length);
                var matched = 0;
                while (matched < minLen && common[matched] == indent[matched])
                {
                    matched++;
                }

                common = common[..matched];
                if (common.Length == 0)
                {
                    break;
                }
            }
        }

        return common ?? string.Empty;
    }

    private static string GetLeadingWhitespace(string line)
    {
        var i = 0;
        while (i < line.Length && (line[i] == ' ' || line[i] == '\t'))
        {
            i++;
        }

        return i == 0 ? string.Empty : line[..i];
    }

    private void CommitFiles(IEnumerable<ScaffoldFile> files)
    {
        var writes = new List<(ScaffoldFile File, byte[]? Original)>();
        var missingDirectories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var exists = _fileSystem.FileExists(file.Path);
            switch (file.IfExistsAction)
            {
                case IfExistsAction.SkipFile when exists:
                    continue;
                case IfExistsAction.Error when exists:
                    throw new FileAlreadyExistsException(file.Path);
                case IfExistsAction.OverwriteFile or IfExistsAction.SkipFile or IfExistsAction.Error:
                    break;
                default:
                    throw new UnknownIfExistsActionException(file.Path, file.IfExistsAction);
            }

            writes.Add((file, exists ? _fileSystem.ReadAllBytes(file.Path) : null));
            var dir = Path.GetDirectoryName(file.Path);
            while (!string.IsNullOrEmpty(dir) && !_fileSystem.DirectoryExists(dir) && missingDirectories.Add(dir))
            {
                dir = Path.GetDirectoryName(dir);
            }
        }

        var attempted = 0;
        try
        {
            foreach (var (file, _) in writes)
            {
                // A write can fail after creating directories or truncating the target.
                WorkspacePaths.EnsureContained(_fileSystem, file.Path);
                attempted++;
                _fileSystem.WriteAllText(file.Path, file.Contents);
            }
        }
        catch (Exception failure)
        {
            var errors = new List<Exception>();
            for (var i = attempted - 1; i >= 0; i--)
            {
                var (file, original) = writes[i];
                try
                {
                    WorkspacePaths.EnsureContained(_fileSystem, file.Path);
                    if (original is not null)
                    {
                        _fileSystem.WriteAllBytes(file.Path, original);
                    }
                    else if (_fileSystem.FileExists(file.Path))
                    {
                        _fileSystem.DeleteFile(file.Path);
                    }
                }
                catch (Exception rollbackError)
                {
                    errors.Add(rollbackError);
                }
            }

            foreach (var dir in missingDirectories.OrderByDescending(static path => path.Length))
            {
                try
                {
                    WorkspacePaths.EnsureContained(_fileSystem, dir);
                    if (_fileSystem.DirectoryExists(dir))
                    {
                        _fileSystem.DeleteDirectory(dir);
                    }
                }
                catch (Exception rollbackError)
                {
                    errors.Add(rollbackError);
                }
            }

            if (errors.Count > 0)
            {
                throw new AggregateException("Scaffolding failed and rollback was incomplete.", [failure, .. errors]);
            }

            throw;
        }
    }

    private string ResolvePath(string path)
    {
        var normalized = FileSystemPathGuard.NormalizeRelativePath(path, nameof(path));
        WorkspacePaths.EnsureContained(_fileSystem, normalized);
        if (!RootDir)
        {
            return normalized;
        }

        var fullPath = _fileSystem.GetFullPath(normalized);
        FileSystemPathGuard.EnsureContainedInRoot(_fileSystem.GetCurrentDirectory(), fullPath, path);
        return fullPath;
    }
}
