using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;
using ControllerTools.ApplyConfiguration;
using ControllerTools.DeepCopy;
using ControllerTools.GenAll;
using ControllerTools.Markers;
using KubeMachinery.FileSystem;
using KubeMachinery.Serialization;

namespace ControllerTools.Cli;

/// <summary>
/// Testable CLI entry point for <c>controller-gen</c>, supporting standard Kubebuilder
/// <c>controller-gen</c> CLI syntax for CRD, RBAC, Webhook, and Object (DeepCopy) generation.
/// </summary>
public static class ControllerGenCli
{
    public static string Version { get; } = ResolveVersion();

    private static string ResolveVersion()
    {
        var assembly = typeof(ControllerGenCli).Assembly;
        var infoVer = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            var semVer = infoVer.Split('+', 2)[0];
            if (!string.IsNullOrWhiteSpace(semVer))
            {
                return semVer;
            }
        }

        return assembly.GetName().Version?.ToString(3) ?? "0.1.0";
    }

    public static int Run(
        string[] args,
        IFileSystem? fs = null,
        TextWriter? stdout = null,
        TextWriter? stderr = null)
    {
        var fileSystem = fs ?? new OsFileSystem();
        var outWriter = stdout ?? Console.Out;
        var errWriter = stderr ?? Console.Error;

        var showVersion = false;
        var showSummaryHelp = false;
        long detailedHelpLevel = 0;
        long whichMarkersLevel = 0;
        var optionArgs = new List<string>(args.Length);

        void Usage(TextWriter writer)
        {
            PrintUsage(writer, detailedHelpLevel is >= 0 and < 4);
            if (detailedHelpLevel is >= 2 and <= 4)
            {
                PrintDetailedHelp(detailedHelpLevel == 4 ? outWriter : writer, detailedHelpLevel);
            }
        }

        GenAllOptions options;
        try
        {
            // Cobra parses the complete flag list before dispatching help or RunE.
            var parseFlags = true;
            foreach (var raw in args)
            {
                var arg = raw.Trim();
                if (!parseFlags || !arg.StartsWith('-') || arg == "-")
                {
                    optionArgs.Add(arg);
                    continue;
                }
                if (arg == "--")
                {
                    parseFlags = false;
                    continue;
                }

                var equals = arg.IndexOf('=');
                var name = equals < 0 ? arg : arg[..equals];
                var value = equals < 0 ? null : arg[(equals + 1)..];
                switch (name)
                {
                    case "--help":
                        showSummaryHelp = BooleanFlag(name, value);
                        break;
                    case "--version":
                        showVersion = BooleanFlag(name, value);
                        break;
                    case "--detailed-help":
                        detailedHelpLevel = CountFlag(name, value, detailedHelpLevel);
                        break;
                    case "--which-markers":
                        whichMarkersLevel = CountFlag(name, value, whichMarkersLevel);
                        break;
                    default:
                        if (name.Length < 2 || name[1] == '-')
                        {
                            throw new ArgumentException($"unknown flag: {name}");
                        }
                        for (var i = 1; i < name.Length; i++)
                        {
                            var count = i == name.Length - 1 ? value : null;
                            switch (name[i])
                            {
                                case 'h': detailedHelpLevel = CountFlag("-h", count, detailedHelpLevel); break;
                                case 'w': whichMarkersLevel = CountFlag("-w", count, whichMarkersLevel); break;
                                default: throw new ArgumentException($"unknown shorthand flag: '{name[i]}' in {arg}");
                            }
                        }
                        break;
                }
            }

            // Cobra's built-in --help redirects the usage writer to stdout.
            if (showSummaryHelp)
            {
                Usage(outWriter);
                return 0;
            }
            if (showVersion)
            {
                outWriter.WriteLine($"Version: v{Version}");
                return 0;
            }
            if (detailedHelpLevel > 0)
            {
                Usage(errWriter);
                return 0;
            }

            options = ParseArguments(optionArgs);
            if (whichMarkersLevel > 0)
            {
                if (whichMarkersLevel <= 4)
                {
                    PrintWhichMarkers(whichMarkersLevel == 4 ? outWriter : errWriter, whichMarkersLevel, options);
                }
                return 0;
            }
            if (!options.GenerateCrd && !options.GenerateSchemaPatch && !options.GenerateRbac && !options.GenerateWebhook && !options.GenerateObject && !options.GenerateApplyConfiguration)
            {
                throw new ArgumentException("no generators specified (specify one or more of: crd, schemapatch, rbac, webhook, object, applyconfiguration).");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            errWriter.WriteLine($"Error: {ex.Message}");
            Usage(errWriter);
            return 1;
        }

        try
        {
            var runner = new GenAllRunner(fileSystem, outWriter);
            runner.Run(options);
            return 0;
        }
        catch (Exception ex)
        {
            errWriter.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static bool BooleanFlag(string name, string? value) => value switch
    {
        null or "true" or "True" or "TRUE" or "t" or "T" or "1" => true,
        "false" or "False" or "FALSE" or "f" or "F" or "0" => false,
        _ => throw new ArgumentException($"invalid argument '{value}' for {name}")
    };

    private static long CountFlag(string name, string? value, long current)
    {
        // pflag uses +1 for a bare flag and ParseInt with base 0 for assignments.
        if (value is null or "+1")
        {
            return unchecked(current + 1);
        }
        var digits = value.AsSpan();
        var negative = digits is ['-', ..];
        if (digits is ['+' or '-', ..]) digits = digits[1..];
        var radix = digits switch
        {
            ['0', 'x' or 'X', ..] => 16,
            ['0', 'b' or 'B', ..] => 2,
            ['0', _, ..] => 8,
            _ => 10
        };
        if (digits is ['0', 'x' or 'X' or 'b' or 'B' or 'o' or 'O', ..])
        {
            digits = digits[2..];
        }

        // Accumulate negatively so MinValue has a representable magnitude.
        long count = 0;
        var limit = negative ? long.MinValue : -long.MaxValue;
        var separatorAllowed = radix != 10;
        foreach (var c in digits)
        {
            if (c == '_' && separatorAllowed)
            {
                separatorAllowed = false;
                continue;
            }
            var digit = c switch
            {
                >= '0' and <= '9' => c - '0',
                >= 'a' and <= 'f' => c - 'a' + 10,
                >= 'A' and <= 'F' => c - 'A' + 10,
                _ => 16
            };
            if (digit >= radix || count < (limit + digit) / radix)
            {
                throw new ArgumentException($"invalid argument '{value}' for {name}");
            }
            count = count * radix - digit;
            separatorAllowed = true;
        }
        if (digits.IsEmpty || !separatorAllowed)
        {
            throw new ArgumentException($"invalid argument '{value}' for {name}");
        }
        return negative ? count : -count;
    }

    public static GenAllOptions ParseArguments(IEnumerable<string> args)
    {
        var options = new GenAllOptions();
        options.CrdOptions.ToolVersion = $"v{Version}";
        options.ApplyConfigurationOptions.ToolVersion = $"v{Version}";
        var invokedGenerators = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in args)
        {
            var arg = raw.Trim();
            if (arg.StartsWith('+')) arg = arg[1..];
            if (arg.StartsWith("paths=", StringComparison.Ordinal))
            {
                options.Paths.AddRange(ParsedMarker.ParseStringList(RequiredValue(arg[6..], "paths")));
                continue;
            }
            if (arg.StartsWith("references=", StringComparison.Ordinal))
            {
                options.References.AddRange(ParsedMarker.ParseStringList(RequiredValue(arg[11..], "references")));
                continue;
            }
            if (arg.StartsWith("output:", StringComparison.Ordinal))
            {
                ParseOutputArg(arg[7..], options.OutputRules);
                continue;
            }

            var colon = arg.IndexOf(':');
            var generator = colon < 0 ? arg : arg[..colon];
            if (colon < 0 && generator.EndsWith('=')) generator = generator[..^1];
            if (!Generators.Any(entry => entry.Name == generator))
            {
                throw new ArgumentException($"Unknown option or generator '{arg}'.");
            }
            if (!invokedGenerators.Add(generator))
            {
                throw new ArgumentException($"Multiple instances of '{generator}' generator specified.");
            }
            ApplyGenerator(generator, colon < 0 ? null : arg[(colon + 1)..], options);
        }

        foreach (var targetGen in options.OutputRules.ByGenerator.Keys)
        {
            if (!invokedGenerators.Contains(targetGen))
            {
                throw new ArgumentException($"Output rule targets non-invoked generator '{targetGen}'.");
            }
        }

        if (options.Paths.Count == 0) options.Paths.Add("./...");
        return options;
    }

    private static void ApplyGenerator(string name, string? args, GenAllOptions options)
    {
        string? header = null, year = null, role = null;
        var crd = options.CrdOptions;
        foreach (var (key, raw) in ParseOptionPairs(args))
        {
            bool Boolean() => raw switch
            {
                "true" => true,
                "false" => false,
                _ => throw new ArgumentException($"Invalid boolean value '{raw}' for '{name}:{key}'.")
            };

            switch (name, key)
            {
                case ("crd" or "rbac" or "webhook" or "object", "year"): year = ParsedMarker.ParseScalarString(raw); break;
                case (not "schemapatch", "headerFile"): header = ParsedMarker.ParseScalarString(raw); break;
                case ("crd", "crdVersions"):
                    var versions = ParsedMarker.ParseStringList(raw);
                    crd.CrdVersions.Clear();
                    crd.CrdVersions.AddRange(versions.Count == 0 ? ["v1"] : versions);
                    break;
                case ("crd" or "schemapatch", "maxDescLen"):
                    var digits = raw.StartsWith('-') ? raw[1..].TrimStart() : raw;
                    if (digits.StartsWith('+') || digits.StartsWith('-') ||
                        (digits.StartsWith('0') && digits.AsSpan().ContainsAny('8', '9')) ||
                        !long.TryParse(raw.StartsWith('-') ? "-" + digits : digits, NumberStyles.AllowLeadingSign,
                            CultureInfo.InvariantCulture, out var length))
                    {
                        throw new ArgumentException($"Invalid integer value '{raw}' for '{name}:maxDescLen'.");
                    }
                    var limit = (int)Math.Clamp(length, int.MinValue, int.MaxValue);
                    if (name == "crd") crd.MaxDescLen = limit;
                    else options.SchemaPatchOptions.MaxDescLen = limit;
                    break;
                case ("schemapatch", "manifests"):
                    options.SchemaPatchOptions.ManifestsPath = ParsedMarker.ParseScalarString(raw);
                    break;
                case ("schemapatch", "generateEmbeddedObjectMeta"):
                    options.SchemaPatchOptions.GenerateEmbeddedObjectMeta = Boolean();
                    break;
                case ("crd", "ignoreUnexportedFields"): crd.IgnoreUnexportedFields = Boolean(); break;
                case ("crd", "allowDangerousTypes"): crd.AllowDangerousTypes = Boolean(); break;
                case ("crd", "generateEmbeddedObjectMeta"): crd.GenerateEmbeddedObjectMeta = Boolean(); break;
                case ("crd", "omitToolVersion"): crd.OmitToolVersion = Boolean(); break;
                case ("crd", "deprecatedV1beta1CompatibilityPreserveUnknownFields"):
                    crd.DeprecatedV1beta1CompatibilityPreserveUnknownFields = Boolean();
                    break;
                case ("rbac", "roleName"): role = ParsedMarker.ParseScalarString(raw); break;
                case ("rbac", "fileName"):
                    var fileName = ParsedMarker.ParseScalarString(raw);
                    options.RbacOptions.FileName = fileName.Length == 0 ? "role.yaml" : fileName;
                    break;
                case ("object", "mode"):
                    options.DeepCopyOptions.Mode = ParsedMarker.ParseScalarString(raw) switch
                    {
                        "full" => GenerationMode.Full,
                        "metadata" => GenerationMode.Metadata,
                        _ => throw new ArgumentException($"Invalid object mode '{raw}'. Expected 'full' or 'metadata'.")
                    };
                    break;
                case ("applyconfiguration", "externalApplyConfigurations"):
                    var mappings = ParsedMarker.ParseStringList(raw);
                    ApplyConfigurationGenerator.ValidateExternalApplyConfigurations(mappings);
                    options.ApplyConfigurationOptions.ExternalApplyConfigurations.AddRange(mappings);
                    break;
                case ("applyconfiguration", "omitToolVersion"):
                    options.ApplyConfigurationOptions.OmitToolVersion = Boolean();
                    break;
                default: throw new ArgumentException($"Unknown option '{key}' for '{name}'.");
            }
        }

        if (!string.IsNullOrEmpty(header)) options.Headers[name] = new GeneratorHeader(header, year);
        switch (name)
        {
            case "schemapatch":
                if (string.IsNullOrWhiteSpace(options.SchemaPatchOptions.ManifestsPath))
                {
                    throw new ArgumentException("Missing required argument 'manifests' for 'schemapatch'. Use schemapatch:manifests=<directory>.");
                }
                options.GenerateSchemaPatch = true;
                break;
            case "crd":
                options.GenerateCrd = true;
                break;
            case "rbac":
                options.GenerateRbac = true;
                options.RbacOptions.RoleName = role ?? throw new ArgumentException("Missing required argument 'roleName' for 'rbac'. Use rbac:roleName=<name>.");
                break;
            case "webhook":
                options.GenerateWebhook = true;
                break;
            case "object":
                options.GenerateObject = true;
                if (year is not null) options.DeepCopyOptions.Year = year;
                break;
            case "applyconfiguration":
                options.GenerateApplyConfiguration = true;
                break;
        }
    }

    private static void ParseOutputArg(string spec, OutputRuleSet rules)
    {
        // Check if per-generator: output:<gen>:<rule>
        string? generatorName = null;
        var rest = spec;

        var firstColon = spec.IndexOf(':');
        if (firstColon > 0)
        {
            var candidate = spec[..firstColon];
            if (Generators.Any(entry => entry.Name == candidate))
            {
                generatorName = candidate;
                rest = spec[(firstColon + 1)..];
            }
        }

        var rule = ParseOutputRuleSpec(rest);
        if (generatorName is not null)
        {
            rules.ByGenerator[generatorName] = rule;
        }
        else
        {
            rules.Default = rule;
        }
    }

    private static IOutputRule ParseOutputRuleSpec(string ruleSpec)
    {
        if (ruleSpec is "stdout" or "stdout=") return OutputToStdout.Instance;
        if (ruleSpec is "none" or "none=") return OutputToNone.Instance;
        if (ruleSpec.StartsWith("dir=", StringComparison.Ordinal))
        {
            return new OutputToDirectory(ParsedMarker.ParseScalarString(RequiredValue(ruleSpec[4..], "output:dir")));
        }
        if (ruleSpec.StartsWith("artifacts:", StringComparison.Ordinal))
        {
            string? config = null, code = null;
            foreach (var (key, raw) in ParseOptionPairs(ruleSpec["artifacts:".Length..]))
            {
                switch (key)
                {
                    case "config": config = ParsedMarker.ParseScalarString(raw); break;
                    case "code": code = ParsedMarker.ParseScalarString(raw); break;
                    default: throw new ArgumentException($"Unknown option '{key}' for 'output:artifacts'.");
                }
            }
            return new OutputToArtifactConfig(config ?? throw new ArgumentException("Missing required argument 'config' for 'output:artifacts'."), code);
        }
        throw new ArgumentException($"Unknown output rule 'output:{ruleSpec}'.");
    }

    private static IEnumerable<(string Key, string Raw)> ParseOptionPairs(string? args)
    {
        if (args is null) yield break;
        foreach (var part in ParsedMarker.SplitArguments(args, key => key is "crdVersions" or "externalApplyConfigurations"))
        {
            var equals = part.IndexOf('=');
            if (equals <= 0) throw new ArgumentException($"Expected a named argument with '=' at '{part}'.");
            yield return (part[..equals].Trim(), part[(equals + 1)..].Trim());
        }
    }

    private static string RequiredValue(string raw, string name) => raw.Length > 0
        ? raw.Trim() : throw new ArgumentException($"Option '{name}=' requires a value.");

    private static void PrintUsage(TextWriter writer, bool showOptions)
    {
        writer.WriteLine($"controller-gen (ControllerTools v{Version}) - Roslyn-powered Kubernetes manifest & DeepCopy generator");
        writer.WriteLine();
        writer.WriteLine("Usage:");
        writer.WriteLine("  controller-gen [generators] [paths] [output rules] [flags]");
        writer.WriteLine();
        writer.WriteLine("Flags:");
        writer.WriteLine("  --help                           Show summary help");
        writer.WriteLine("  -h, --detailed-help              Show summary help (-hh/-hhh for details, -hhhh for JSON)");
        writer.WriteLine("  -w, --which-markers              Print available markers for the requested generators (-ww/-www detail, -wwww JSON)");
        writer.WriteLine("  --version                        Show version");
        if (!showOptions)
        {
            return;
        }
        writer.WriteLine();
        writer.WriteLine("Generators:");
        writer.WriteLine("  crd[:crdVersions=v1,maxDescLen=<n>,ignoreUnexportedFields=<bool>,allowDangerousTypes=<bool>,generateEmbeddedObjectMeta=<bool>,deprecatedV1beta1CompatibilityPreserveUnknownFields=<bool>,omitToolVersion=<bool>,headerFile=<path>,year=<yyyy>]");
        writer.WriteLine("  schemapatch:manifests=<directory>[,maxDescLen=<n>,generateEmbeddedObjectMeta=<bool>]");
        writer.WriteLine("  rbac:roleName=<name>[,fileName=role.yaml,headerFile=<path>,year=<yyyy>]");
        writer.WriteLine("  webhook[:headerFile=<path>,year=<yyyy>]");
        writer.WriteLine("  object[:mode=<full|metadata>,headerFile=<path>,year=<yyyy>]");
        writer.WriteLine("  applyconfiguration[:externalApplyConfigurations=<pkg.Type@acPkg>,omitToolVersion=<bool>,headerFile=<path>]");
        writer.WriteLine();
        writer.WriteLine("Paths:");
        writer.WriteLine("  paths=./...                      Load C# sources recursively (repeatable or ;-separated)");
        writer.WriteLine();
        writer.WriteLine("References:");
        writer.WriteLine("  references=<dll-or-dir>;...      Assemblies for sources outside a restored project (repeatable or ;-separated)");
        writer.WriteLine();
        writer.WriteLine("Output rules (defaults to config/<generator> for manifests and in-place for object):");
        writer.WriteLine("  output:crd:artifacts:config=config/crd/bases");
        writer.WriteLine("  output:schemapatch:dir=<directory>");
        writer.WriteLine("  output:rbac:artifacts:config=config/rbac");
        writer.WriteLine("  output:webhook:artifacts:config=config/webhook");
        writer.WriteLine("  output:dir=<path> | output:stdout | output:none");
        writer.WriteLine();
    }

    private static readonly (string Name, string Summary, (string Option, string Type, string Description)[] Options)[] Generators =
        {
            ("crd", "Generates CustomResourceDefinition OpenAPI v3 YAML manifests.",
            [
                ("crdVersions", "[]string", "Target CRD API versions (default: v1)."),
                ("maxDescLen", "int", "Maximum field description length; 0 drops descriptions, negative means unlimited."),
                ("ignoreUnexportedFields", "bool", "Skip non-public members even when [JsonInclude] is present (default: false)."),
                ("allowDangerousTypes", "bool", "Allow float/double/Half fields in CRD schemas (default: false)."),
                ("generateEmbeddedObjectMeta", "bool", "Emit allow-listed name/namespace/labels/annotations/finalizers schema for nested V1ObjectMeta (default: false)."),
                ("deprecatedV1beta1CompatibilityPreserveUnknownFields", "bool", "Set spec.preserveUnknownFields explicitly for legacy CRDs."),
                ("omitToolVersion", "bool", "Omit controller-gen.kubebuilder.io/version annotation (default: false)."),
                ("headerFile", "string", "Path to license header file to prepend to generated YAML."),
                ("year", "string", "Year substituted for ' YEAR' in headerFile.")
            ]),
            ("schemapatch", "Patches the OpenAPI v3 schemas of existing CustomResourceDefinition versions.",
            [
                ("manifests", "string", "Required. Directory containing CRD YAML files."),
                ("maxDescLen", "int", "Maximum field description length. Zero drops descriptions and negative means unlimited."),
                ("generateEmbeddedObjectMeta", "bool", "Generate nested V1ObjectMeta fields (default: false).")
            ]),
            ("rbac", "Generates ClusterRole and namespaced Role YAML manifests.",
            [
                ("roleName", "string", "Required. Role/ClusterRole name when not overridden on marker."),
                ("fileName", "string", "Output YAML file name (default: role.yaml)."),
                ("headerFile", "string", "Path to license header file."),
                ("year", "string", "Year substituted for ' YEAR' in headerFile.")
            ]),
            ("webhook", "Generates MutatingWebhookConfiguration and ValidatingWebhookConfiguration YAML manifests.",
            [
                ("headerFile", "string", "Path to license header file."),
                ("year", "string", "Year substituted for ' YEAR' in headerFile.")
            ]),
            ("object", "Generates C# DeepCopy partial types and Native AOT System.Text.Json metadata.",
            [
                ("mode", "string", "Use full (default) for DeepCopy and JSON metadata, or metadata for JSON metadata alone."),
                ("headerFile", "string", "Path to license header file."),
                ("year", "string", "Year substituted for ' YEAR' in headerFile.")
            ]),
            ("applyconfiguration", "Generates C# fluent Server-Side Apply configuration builders and Native AOT System.Text.Json metadata.",
            [
                ("externalApplyConfigurations", "[]string", "Mappings from external types to apply configuration packages (<package>.<TypeName>@<applyconfiguration-package>)."),
                ("headerFile", "string", "Path to license header file to prepend to generated C# files."),
                ("omitToolVersion", "bool", "Omit tool version from the generated file header comment (default: false).")
            ])
        };

    private static void PrintDetailedHelp(TextWriter writer, long level)
    {
        if (level == 4)
        {
            var generators = new JsonArray();
            var specific = new JsonArray();
            // The level-four schema describes controller-gen options. Keep
            // Roslyn-specific switches in the executable's text help.
            foreach (var entry in Generators.OrderBy(g => g.Name, StringComparer.Ordinal))
            {
                var fields = entry.Options.Where(o => o.Option != "mode").OrderBy(o => o.Option, StringComparer.Ordinal)
                    .Select(o => Field(o.Option, o.Type, o.Option is not ("roleName" or "manifests"), o.Description));
                generators.Add(Marker(entry.Name, "package", entry.Summary, "", fields));
                foreach (var rule in OutputDocs($"output:{entry.Name}:")) specific.Add(rule);
            }
            var paths = Marker("paths", "package", "Package roots used as input for generation.", "",
                [Field("", "[]string", false)]);
            var docs = new JsonArray(
                Category("", specific),
                Category("generators", generators),
                Category("generic", new JsonArray(paths)),
                Category("output rules (optionally as output:<generator>:...)", new JsonArray(OutputDocs("output:").ToArray())));
            writer.WriteLine(KubeJsonSerializer.Serialize(docs));
            return;
        }

        writer.WriteLine();
        writer.WriteLine("Detailed Generator Options:");
        foreach (var entry in Generators)
        {
            writer.WriteLine($"  {entry.Name} - {entry.Summary}");
            foreach (var opt in entry.Options)
            {
                writer.WriteLine($"    {opt.Option} ({opt.Type}): {opt.Description}");
            }

            writer.WriteLine();
        }
    }

    private static void PrintWhichMarkers(TextWriter writer, long level, GenAllOptions options)
    {
        var selected = new HashSet<string>(StringComparer.Ordinal);
        if (options.GenerateCrd || options.GenerateSchemaPatch) selected.Add("crd");
        if (options.GenerateRbac) selected.Add("rbac");
        if (options.GenerateWebhook) selected.Add("webhook");
        if (options.GenerateObject) selected.Add("object");
        if (options.GenerateApplyConfiguration) selected.Add("applyconfiguration");

        var definitions = MarkerRegistry.HelpDefinitions()
            .Where(d => (level == 4 || d.Category.Length > 0) && d.Generators.Any(selected.Contains))
            .OrderBy(d => d.Category, StringComparer.Ordinal)
            .ThenByDescending(d => d.Name, StringComparer.Ordinal)
            .ToList();

        var aliasesByCanonical = MarkerRegistry.AllAliases
            .GroupBy(kv => kv.Value, kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderBy(a => a, StringComparer.Ordinal).ToList(), StringComparer.OrdinalIgnoreCase);

        if (level == 4)
        {
            var docs = new JsonArray();
            foreach (var group in definitions.GroupBy(d => d.Category, StringComparer.Ordinal))
            {
                var markers = new JsonArray();
                foreach (var def in group)
                {
                    foreach (var target in FormatTargets(def.Targets).Split(','))
                    {
                        var marker = Marker(def.Name, target, def.Summary, def.Category,
                            Fields(def).Select(field => Field(field.Name, field.Type, field.Optional)));
                        var replacement = def.Name switch
                        {
                            "kubebuilder:validation:Optional" => target == "field" ? "optional" : "",
                            "kubebuilder:validation:Required" => target == "field" ? "required" : "",
                            "k8s:deepcopy-gen" => "kubebuilder:object:generate",
                            "k8s:deepcopy-gen:interfaces" => "kubebuilder:object:root",
                            _ => null
                        };
                        if (replacement is not null) marker["deprecatedInFavorOf"] = replacement;
                        markers.Add(marker);
                    }
                }
                docs.Add(Category(group.Key, markers));
            }
            writer.WriteLine(KubeJsonSerializer.Serialize(docs));
            return;
        }

        if (selected.Contains("object"))
        {
            writer.WriteLine("object:mode=<full|metadata> generates DeepCopy and JSON metadata (full, default) or JSON metadata alone.");
        }

        foreach (var category in definitions.GroupBy(d => d.Category, StringComparer.Ordinal))
        {
            writer.WriteLine($"{category.Key}:");
            foreach (var def in category)
            {
                var fields = Fields(def).ToArray();
                var signature = string.Concat(fields.Select((field, i) =>
                {
                    var prefix = field.Name.Length == 0 ? "" : (i == 0 ? ":" : ",") + field.Name;
                    var argument = $"{prefix}=<{field.Type}>";
                    return field.Optional ? $"[{argument}]" : argument;
                }));
                foreach (var target in FormatTargets(def.Targets).Split(','))
                {
                    writer.WriteLine($"  +{def.Name}{signature} [{target}] - {def.Summary}");
                }
                if (level >= 2)
                {
                    if (aliasesByCanonical.TryGetValue(def.Name, out var aliases))
                    {
                        writer.WriteLine($"    aliases: {string.Join(", ", aliases.Select(a => "+" + a))}");
                    }

                    foreach (var field in fields)
                    {
                        var label = field.Name.Length == 0 ? "value" : field.Name;
                        var required = field.Optional ? "optional" : "required";
                        writer.WriteLine($"    {label} ({field.Type}, {required})");
                    }
                    if (def.AllowedValues is { } allowed)
                    {
                        writer.WriteLine($"    values: {string.Join(", ", allowed)}");
                    }
                }
            }

            writer.WriteLine();
        }
    }

    private static JsonObject Category(string name, JsonArray markers) =>
        new() { ["category"] = name, ["markers"] = markers };

    private static JsonObject Marker(string name, string target, string summary, string category,
        IEnumerable<JsonObject>? fields = null)
    {
        var marker = new JsonObject
        {
            ["name"] = name, ["target"] = target, ["summary"] = summary, ["category"] = category
        };
        if (fields?.ToArray() is { Length: > 0 } items) marker["fields"] = new JsonArray(items);
        return marker;
    }

    private static IEnumerable<JsonObject> OutputDocs(string prefix)
    {
        yield return Marker(prefix + "stdout", "package", "Write everything to standard output.", "");
        yield return Marker(prefix + "none", "package", "Skip output.", "");
        yield return Marker(prefix + "dir", "package", "Output artifacts to a directory.", "", [Field("", "string", false)]);
        yield return Marker(prefix + "artifacts", "package", "Use separate configuration and code directories.", "",
            [Field("code", "string", true, "Directory for generated code."),
             Field("config", "string", false, "Directory for generated configuration.")]);
    }

    private static JsonObject Field(string name, string type, bool optional, string summary = "")
    {
        var field = new JsonObject
        {
            ["name"] = name,
            ["type"] = type.StartsWith("[]", StringComparison.Ordinal) ? "slice" : type,
            ["optional"] = optional
        };
        if (type.StartsWith("[]", StringComparison.Ordinal))
        {
            field["itemType"] = new JsonObject { ["type"] = type[2..], ["optional"] = false };
        }
        field["summary"] = summary;
        return field;
    }

    private static IEnumerable<(string Name, string Type, bool Optional)> Fields(MarkerDefinition definition)
    {
        static string TypeName(MarkerValueKind kind) => kind switch
        {
            MarkerValueKind.Bool => "bool",
            MarkerValueKind.Int => "int",
            MarkerValueKind.List => "[]string",
            MarkerValueKind.Literal => "any",
            MarkerValueKind.AnyList => "[]any",
            MarkerValueKind.Raw => "raw",
            MarkerValueKind.Json => "any",
            // ForArgument has no NumberType case, so Go emits the zero string.
            MarkerValueKind.Number => "",
            _ => "string"
        };

        if (definition.Arguments is { } arguments)
        {
            var required = definition.Required.SelectMany(r => r).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, kind) in arguments.OrderBy(arg => arg.Key, StringComparer.Ordinal))
            {
                yield return (name, TypeName(kind), !required.Contains(name));
            }
        }
        else if (definition.Value != MarkerValueKind.Flag)
        {
            yield return (definition.Value == MarkerValueKind.Json ? "value" : "", TypeName(definition.Value), definition.Optional);
        }
    }

    private static string FormatTargets(MarkerTarget targets)
    {
        var list = new List<string>(4);
        if ((targets & MarkerTarget.Package) != 0) list.Add("package");
        if ((targets & MarkerTarget.Type) != 0) list.Add("type");
        if ((targets & MarkerTarget.Field) != 0) list.Add("field");
        if ((targets & MarkerTarget.Method) != 0) list.Add("method");
        return string.Join(",", list);
    }
}
