using ControllerTools.ApplyConfiguration;
using ControllerTools.Crd;
using ControllerTools.DeepCopy;
using ControllerTools.Loader;
using ControllerTools.Rbac;
using ControllerTools.SchemaPatch;
using ControllerTools.Webhook;
using KubeMachinery.FileSystem;

namespace ControllerTools.GenAll;

public sealed record GeneratorHeader(string Path, string? Year)
{
    internal string Read(IFileSystem fs)
    {
        if (!fs.FileExists(Path)) throw new FileNotFoundException($"Header file '{Path}' not found.", Path);
        var text = fs.ReadAllText(Path);
        return text.Replace(" YEAR", " " + (Year ?? string.Empty), StringComparison.Ordinal);
    }

    internal string ReadRaw(IFileSystem fs)
    {
        if (!fs.FileExists(Path)) throw new FileNotFoundException($"Header file '{Path}' not found.", Path);
        return fs.ReadAllText(Path);
    }
}

/// <summary>
/// Configuration for <see cref="GenAllRunner"/>.
/// </summary>
public sealed class GenAllOptions
{
    public List<string> Paths { get; } = [];

    /// <summary>Assemblies, or directories of assemblies, to resolve types against in addition to the enclosing project's references.</summary>
    public List<string> References { get; } = [];

    public bool GenerateSchemaPatch { get; set; }
    public bool GenerateCrd { get; set; }
    public bool GenerateRbac { get; set; }
    public bool GenerateWebhook { get; set; }
    public bool GenerateObject { get; set; }
    public bool GenerateApplyConfiguration { get; set; }

    public SchemaPatchGeneratorOptions SchemaPatchOptions { get; } = new();
    public CrdGeneratorOptions CrdOptions { get; } = new();
    public RbacGeneratorOptions RbacOptions { get; } = new();
    public WebhookGeneratorOptions WebhookOptions { get; } = new();
    public DeepCopyGeneratorOptions DeepCopyOptions { get; } = new();
    public ApplyConfigurationGeneratorOptions ApplyConfigurationOptions { get; } = new();

    public Dictionary<string, GeneratorHeader> Headers { get; } = new(StringComparer.Ordinal);
    public OutputRuleSet OutputRules { get; } = new();
}

/// <summary>
/// Summary of artifacts produced by a <see cref="GenAllRunner"/> execution.
/// </summary>
public sealed class GenAllResult
{
    public List<PatchedManifest> PatchedManifests { get; } = [];
    public List<GeneratedCrd> Crds { get; } = [];
    public GeneratedRbacResult? Rbac { get; set; }
    public GeneratedWebhookResult? Webhook { get; set; }
    public List<GeneratedDeepCopyFile> DeepCopyFiles { get; } = [];
    public List<GeneratedApplyConfigurationFile> ApplyConfigurationFiles { get; } = [];
    public List<string> WrittenFiles { get; } = [];
}

/// <summary>
/// Loads C# sources once via Roslyn, executes the requested generators and writes
/// their outputs through configured <see cref="IOutputRule"/>s.
/// </summary>
public sealed class GenAllRunner
{
    private readonly IFileSystem _fileSystem;
    private readonly TextWriter _stdout;

    public GenAllRunner(IFileSystem? fileSystem = null, TextWriter? stdout = null)
    {
        _fileSystem = fileSystem ?? new OsFileSystem();
        _stdout = stdout ?? Console.Out;
    }

    public GenAllResult Run(GenAllOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var loader = new CSharpSourceLoader(_fileSystem);
        var excludedFiles = !string.IsNullOrWhiteSpace(options.DeepCopyOptions.OutputFileName)
            ? new[] { options.DeepCopyOptions.OutputFileName }
            : null;
        var loaded = loader.Load(options.Paths, excludedFileNames: excludedFiles, referencePaths: options.References);
        return Run(options, loaded);
    }

    public GenAllResult Run(GenAllOptions options, LoadedCompilation loaded)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(loaded);

        var result = new GenAllResult();

        if (options.GenerateSchemaPatch)
        {
            // Read and validate the entire directory before opening any outputs, including in-place patches.
            var generator = new SchemaPatchGenerator(options.SchemaPatchOptions);
            result.PatchedManifests.AddRange(generator.Generate(loaded, _fileSystem));
            var rule = options.OutputRules.ForGenerator("schemapatch");
            foreach (var manifest in result.PatchedManifests)
            {
                var written = rule.WriteArtifact(_fileSystem, _stdout, null, manifest.FileName, manifest.YamlContent);
                if (written is not null) result.WrittenFiles.Add(written);
            }
        }

        if (options.GenerateCrd)
        {
            var crdGen = new CrdGenerator(options.CrdOptions);
            var crds = crdGen.Generate(loaded, () => options.Headers.GetValueOrDefault("crd")?.Read(_fileSystem));
            var rule = options.OutputRules.ForGenerator("crd");
            foreach (var crd in crds)
            {
                result.Crds.Add(crd);
                var written = rule.WriteArtifact(_fileSystem, _stdout, null, crd.FileName, crd.YamlContent);
                if (written is not null)
                {
                    result.WrittenFiles.Add(written);
                }
            }
        }

        if (options.GenerateRbac)
        {
            var rbacGen = new RbacGenerator(options.RbacOptions);
            var rbac = rbacGen.Generate(loaded);
            if (rbac is not null)
            {
                if (options.Headers.TryGetValue("rbac", out var header))
                {
                    rbac = rbac with { YamlContent = PrependHeader(header.Read(_fileSystem), rbac.YamlContent, "\n") };
                }

                result.Rbac = rbac;
                var rule = options.OutputRules.ForGenerator("rbac");
                var written = rule.WriteArtifact(_fileSystem, _stdout, null, rbac.FileName, rbac.YamlContent);
                if (written is not null)
                {
                    result.WrittenFiles.Add(written);
                }
            }
        }

        if (options.GenerateWebhook)
        {
            var webhookGen = new WebhookGenerator(options.WebhookOptions);
            var webhook = webhookGen.Generate(loaded);
            var headerText = options.Headers.GetValueOrDefault("webhook")?.Read(_fileSystem);
            if (webhook is not null)
            {
                if (headerText is not null)
                {
                    webhook = webhook with { YamlContent = PrependHeader(headerText, webhook.YamlContent, "\n") };
                }

                result.Webhook = webhook;
                var rule = options.OutputRules.ForGenerator("webhook");
                var written = rule.WriteArtifact(_fileSystem, _stdout, null, webhook.FileName, webhook.YamlContent);
                if (written is not null)
                {
                    result.WrittenFiles.Add(written);
                }
            }
        }

        if (options.GenerateObject)
        {
            var headerText = options.Headers.GetValueOrDefault("object")?.Read(_fileSystem);
            var deepCopyGen = new DeepCopyGenerator(options.DeepCopyOptions);
            var files = deepCopyGen.Generate(loaded);
            var rule = options.OutputRules.ForGenerator("object");
            foreach (var rawFile in files)
            {
                var file = headerText is not null
                    ? rawFile with { Content = PrependHeader(headerText, rawFile.Content, Environment.NewLine) }
                    : rawFile;
                result.DeepCopyFiles.Add(file);
                var written = rule.WriteArtifact(_fileSystem, _stdout, file.DirectoryPath, file.FileName, file.Content);
                if (written is not null)
                {
                    result.WrittenFiles.Add(written);
                }
            }
        }

        if (options.GenerateApplyConfiguration)
        {
            var acGen = new ApplyConfigurationGenerator(options.ApplyConfigurationOptions);
            var files = acGen.Generate(loaded, () => options.Headers.GetValueOrDefault("applyconfiguration")?.ReadRaw(_fileSystem));
            var rule = options.OutputRules.ForGenerator("applyconfiguration");
            foreach (var file in files)
            {
                result.ApplyConfigurationFiles.Add(file);
                var written = rule.WriteArtifact(_fileSystem, _stdout, file.DirectoryPath, file.FileName, file.Content);
                if (written is not null)
                {
                    result.WrittenFiles.Add(written);
                }
            }
        }

        return result;
    }

    private static string PrependHeader(string headerText, string content, string newline) =>
        string.IsNullOrWhiteSpace(headerText) ? content : headerText.TrimEnd() + newline + content;
}
