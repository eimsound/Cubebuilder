using System.Globalization;
using System.Text;
using Cubebuilder.Core.Model;
using KubeMachinery.Inflection;
using KubeMachinery.Schema;

namespace Cubebuilder.Plugins.CSharp;

/// <summary>
/// Deterministic C# namespace, directory, identifier, and webhook path naming helpers
/// for scaffolded operator projects.
/// </summary>
public static class CSharpNaming
{
    private static readonly HashSet<string> CSharpKeywords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked",
        "class", "const", "continue", "decimal", "default", "delegate", "do", "double", "else",
        "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for",
        "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
        "long", "namespace", "new", "null", "object", "operator", "out", "override", "params",
        "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed",
        "short", "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw",
        "true", "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort", "using",
        "virtual", "void", "volatile", "while"
    };

    internal static string ParseExternalPath(string path, string kind)
    {
        foreach (var segment in path.Split('.'))
        {
            var name = segment.AsSpan(segment.StartsWith('@') ? 1 : 0);
            if (name.IsEmpty || CSharpKeywords.Contains(segment) || !(name[0] == '_' || char.IsLetter(name[0])) ||
                HasInvalidIdentifierPart(name[1..]))
            {
                throw new InvalidOperationException($"Invalid --external-api-path '{path}'. Expected a qualified C# namespace.");
            }
        }

        // PROJECT stores CLR namespace names. C# verbatim identifier escapes belong only in source.
        var ns = path.Replace("@", string.Empty, StringComparison.Ordinal);
        // Resource.Path requires a qualified path. For a single namespace segment
        // store a globally qualified type so the namespace remains unambiguous.
        return ns.Contains('.') ? ns : $"global::{ns}.{kind}";
    }

    private static bool HasInvalidIdentifierPart(ReadOnlySpan<char> name)
    {
        foreach (var ch in name)
        {
            if (!char.IsLetterOrDigit(ch) && char.GetUnicodeCategory(ch) is not
                (UnicodeCategory.ConnectorPunctuation or UnicodeCategory.NonSpacingMark or
                 UnicodeCategory.SpacingCombiningMark or UnicodeCategory.Format or UnicodeCategory.LetterNumber))
            {
                return true;
            }
        }
        return false;
    }

    // Core imports already name the model. Local imports name the API namespace.
    internal static string ApiType(Resource resource, string apiNamespace) => resource switch
    {
        { External: true } => ExternalType(resource),
        { Core: true } => apiNamespace,
        _ => $"global::{apiNamespace}.{resource.Kind}"
    };

    internal static string ExternalType(Resource resource) =>
        $"global::{ExternalNamespace(resource.Path)}.{resource.Kind}";

    public static string ExternalNamespace(string path)
    {
        const string global = "global::";
        if (path.StartsWith(global, StringComparison.Ordinal))
        {
            path = path[global.Length..path.LastIndexOf('.')];
        }

        return string.Join('.', path.Split('.').Select(part => CSharpKeywords.Contains(part) ? "@" + part : part));
    }

    /// <summary>
    /// Computes a valid C# root namespace / assembly name from a project name (or fallback).
    /// </summary>
    public static string GetRootNamespace(string? projectName, string? fallback = null)
    {
        var raw = !string.IsNullOrWhiteSpace(projectName)
            ? projectName.Trim()
            : (!string.IsNullOrWhiteSpace(fallback) ? fallback.Trim() : CSharpPluginConstants.DefaultProjectName);

        var segments = raw.Split(['.', '/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        var formatted = new List<string>(segments.Length);

        foreach (var segment in segments)
        {
            var sanitized = SanitizeIdentifier(KubeInflector.Pascalize(segment));
            if (!string.IsNullOrEmpty(sanitized))
            {
                formatted.Add(sanitized);
            }
        }

        return formatted.Count > 0 ? string.Join('.', formatted) : "Operator";
    }

    /// <summary>
    /// Sanitizes an arbitrary string into a valid C# identifier segment.
    /// </summary>
    public static string SanitizeIdentifier(string? value, string fallback = "App")
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch) || ch == '_')
            {
                sb.Append(ch);
            }
        }

        if (sb.Length == 0)
        {
            return fallback;
        }

        if (char.IsDigit(sb[0]))
        {
            sb.Insert(0, '_');
        }

        var result = sb.ToString();
        if (CSharpKeywords.Contains(result))
        {
            return result + "Operator";
        }

        return result;
    }

    /// <summary>
    /// Formats a Kubernetes API version string (e.g. <c>v1alpha1</c>) into a C# PascalCase segment (<c>V1alpha1</c>).
    /// </summary>
    public static string GetVersionSegment(string version) =>
        SanitizeIdentifier(KubeInflector.Pascalize(version), "V1");

    /// <summary>
    /// Formats a Kubernetes API group (e.g. <c>my-cache</c>) into a C# PascalCase directory/namespace segment (<c>MyCache</c>).
    /// </summary>
    public static string GetGroupSegment(string? group)
    {
        if (string.IsNullOrWhiteSpace(group))
        {
            return string.Empty;
        }

        var parts = group.Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => SanitizeIdentifier(KubeInflector.Pascalize(p), string.Empty))
            .Where(static p => !string.IsNullOrEmpty(p));

        return string.Join('.', parts);
    }

    /// <summary>
    /// Formats a Kubernetes API group into a single directory name segment (dots removed).
    /// </summary>
    public static string GetGroupDirectorySegment(string? group)
    {
        if (string.IsNullOrWhiteSpace(group))
        {
            return string.Empty;
        }

        var parts = group.Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => SanitizeIdentifier(KubeInflector.Pascalize(p), string.Empty))
            .Where(static p => !string.IsNullOrEmpty(p));

        return string.Concat(parts);
    }

    private static bool HasGroupedPath(Resource resource) =>
        !string.IsNullOrEmpty(resource.Group) &&
        resource.Path.EndsWith($".Api.{GetGroupSegment(resource.Group)}.{GetVersionSegment(resource.Version)}", StringComparison.Ordinal);

    public static bool UseGroupFolder(Resource resource, bool multiGroup) =>
        HasGroupedPath(resource) || (multiGroup && !string.IsNullOrWhiteSpace(resource.Group) &&
        !resource.Path.EndsWith($".Api.{GetVersionSegment(resource.Version)}", StringComparison.Ordinal));

    public static string GetApiDirectory(Resource resource, bool multiGroup)
    {
        var versionSeg = GetVersionSegment(resource.Version);
        return UseGroupFolder(resource, multiGroup)
            ? $"Api/{GetGroupDirectorySegment(resource.Group)}/{versionSeg}"
            : $"Api/{versionSeg}";
    }

    public static string GetApiNamespace(string rootNamespace, Resource resource, bool multiGroup)
    {
        if (!string.IsNullOrEmpty(resource.Path))
        {
            return resource.External ? ExternalNamespace(resource.Path) : resource.Path;
        }

        var versionSeg = GetVersionSegment(resource.Version);
        return UseGroupFolder(resource, multiGroup)
            ? $"{rootNamespace}.Api.{GetGroupSegment(resource.Group)}.{versionSeg}"
            : $"{rootNamespace}.Api.{versionSeg}";
    }

    public static string GetApiUsingAlias(Resource resource)
    {
        var groupPart = GetGroupDirectorySegment(string.IsNullOrEmpty(resource.Group) ? resource.Domain : resource.Group);
        var versionPart = GetVersionSegment(resource.Version);
        var raw = string.IsNullOrEmpty(groupPart) ? $"{versionPart}Api" : $"{groupPart}{versionPart}";
        if (HasGroupedPath(resource))
        {
            raw += "Grouped";
        }
        return SanitizeIdentifier(raw, "Api");
    }

    public static string GetControllerDirectory(Resource resource, bool multiGroup) =>
        UseGroupFolder(resource, multiGroup)
            ? $"Controllers/{GetGroupDirectorySegment(resource.Group)}"
            : "Controllers";

    public static string GetControllerTestDirectory(Resource resource, bool multiGroup) =>
        UseGroupFolder(resource, multiGroup)
            ? $"Tests/Controllers/{GetGroupDirectorySegment(resource.Group)}"
            : "Tests/Controllers";

    public static string GetControllerNamespace(string rootNamespace, Resource resource, bool multiGroup) =>
        UseGroupFolder(resource, multiGroup)
            ? $"{rootNamespace}.Controllers.{GetGroupSegment(resource.Group)}"
            : $"{rootNamespace}.Controllers";

    public static string GetControllerTestNamespace(string rootNamespace, Resource resource, bool multiGroup) =>
        UseGroupFolder(resource, multiGroup)
            ? $"{rootNamespace}.Tests.Controllers.{GetGroupSegment(resource.Group)}"
            : $"{rootNamespace}.Tests.Controllers";

    public static string GetControllerUsingAlias(Resource resource, bool multiGroup)
    {
        if (!UseGroupFolder(resource, multiGroup))
        {
            return string.Empty;
        }

        var groupPart = GetGroupDirectorySegment(resource.Group);
        return SanitizeIdentifier($"{groupPart}Controllers", "Controllers");
    }

    // Preserve DNS label boundaries and hyphens in external API groups. Pascal casing
    // would merge distinct group names such as a-b.example.io and ab.example.io.
    private static string ExternalWebhookGroup(Resource resource) =>
        "External_" + resource.Gvk.ResolveApiGroup().Replace("-", "__").Replace('.', '_');

    public static string GetWebhookDirectory(Resource resource, bool multiGroup)
    {
        var version = GetVersionSegment(resource.Version);
        if (resource.External) return $"Webhooks/{ExternalWebhookGroup(resource)}/{version}";
        return UseGroupFolder(resource, multiGroup)
            ? $"Webhooks/{GetGroupDirectorySegment(resource.Group)}/{version}"
            : $"Webhooks/{version}";
    }

    public static string GetWebhookTestDirectory(Resource resource, bool multiGroup) =>
        $"Tests/{GetWebhookDirectory(resource, multiGroup)}";

    public static string GetWebhookNamespace(string rootNamespace, Resource resource, bool multiGroup)
    {
        var version = GetVersionSegment(resource.Version);
        if (resource.External) return $"{rootNamespace}.Webhooks.{ExternalWebhookGroup(resource)}.{version}";
        return UseGroupFolder(resource, multiGroup)
            ? $"{rootNamespace}.Webhooks.{GetGroupSegment(resource.Group)}.{version}"
            : $"{rootNamespace}.Webhooks.{version}";
    }

    public static string GetWebhookTestNamespace(string rootNamespace, Resource resource, bool multiGroup) =>
        GetWebhookNamespace($"{rootNamespace}.Tests", resource, multiGroup);

    public static string GetWebhookUsingAlias(Resource resource)
    {
        var versionPart = GetVersionSegment(resource.Version);
        if (resource.External) return $"{ExternalWebhookGroup(resource)}_{versionPart}Webhooks";
        var groupPart = GetGroupDirectorySegment(string.IsNullOrEmpty(resource.Group) ? resource.Domain : resource.Group);
        var raw = $"{groupPart}{versionPart}Webhooks";
        if (HasGroupedPath(resource)) raw += "Grouped";
        return SanitizeIdentifier(raw, "Webhooks");
    }

    public static string GetDefaultMutatePath(Resource resource) =>
        KubeWebhookPaths.GenerateMutatePath(resource.Gvk.ToGroupVersionKind());

    public static string GetDefaultValidatePath(Resource resource) =>
        KubeWebhookPaths.GenerateValidatePath(resource.Gvk.ToGroupVersionKind());

    public static string GetMutateWebhookName(Resource resource) =>
        $"m{resource.Kind.ToLowerInvariant()}-{resource.Version}.{resource.Gvk.QualifiedGroup()}";

    public static string GetValidateWebhookName(Resource resource) =>
        $"v{resource.Kind.ToLowerInvariant()}-{resource.Version}.{resource.Gvk.QualifiedGroup()}";

    public static string GetLeaderElectionId(string projectName, string domain)
    {
        var namePart = KubeInflector.Dasherize(string.IsNullOrWhiteSpace(projectName) ? "operator" : projectName);
        var domainPart = string.IsNullOrWhiteSpace(domain) ? CSharpPluginConstants.DefaultDomain : domain.Trim().ToLowerInvariant();
        return $"{namePart}.{domainPart}";
    }
}
