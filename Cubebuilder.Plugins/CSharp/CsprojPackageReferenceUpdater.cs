using System.Text.RegularExpressions;
using Cubebuilder.Core.Config;
using KubeMachinery.FileSystem;

namespace Cubebuilder.Plugins.CSharp;

/// <summary>
/// Idempotently adds a NuGet <c>&lt;PackageReference /&gt;</c> to the scaffolded operator <c>.csproj</c>
/// when <c>--external-api-module</c> is supplied.
/// </summary>
internal static partial class CsprojPackageReferenceUpdater
{
    public static void EnsurePackageReference(IFileSystem fileSystem, IConfig config, string externalModule)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(externalModule))
        {
            return;
        }

        var (packageId, version) = CSharpResourceOptions.ParseExternalModule(externalModule);
        var rootNamespace = CSharpNaming.GetRootNamespace(config.ProjectName, config.Repository);
        var csprojPath = $"{rootNamespace}.csproj";
        if (!fileSystem.FileExists(csprojPath))
        {
            return;
        }

        var content = fileSystem.ReadAllText(csprojPath);
        var alreadyReferenced = Regex.IsMatch(
            content,
            $"""<PackageReference\s+[^>]*Include\s*=\s*"{Regex.Escape(packageId)}"(?=\s|/?>)""",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (alreadyReferenced)
        {
            return;
        }

        var usesCrLf = content.Contains("\r\n", StringComparison.Ordinal);
        var newline = usesCrLf ? "\r\n" : "\n";
        var referenceElement = string.IsNullOrEmpty(version)
            ? $"<PackageReference Include=\"{packageId}\" Version=\"*\" />"
            : $"<PackageReference Include=\"{packageId}\" Version=\"{version}\" />";

        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal);
        var pkgRefMatch = PackageReferenceBlockEndRegex().Match(normalized);
        string updated;
        if (pkgRefMatch.Success)
        {
            var insertPos = pkgRefMatch.Index;
            updated = normalized.Insert(insertPos, $"    {referenceElement}\n");
        }
        else
        {
            var closeProjectIdx = normalized.LastIndexOf("</Project>", StringComparison.Ordinal);
            if (closeProjectIdx < 0)
            {
                return;
            }

            var group = $"\n  <ItemGroup>\n    {referenceElement}\n  </ItemGroup>\n";
            updated = normalized.Insert(closeProjectIdx, group);
        }

        fileSystem.WriteAllText(csprojPath, usesCrLf ? updated.Replace("\n", newline, StringComparison.Ordinal) : updated);
    }

    [GeneratedRegex(@"(?<=<PackageReference\b[^\n]*\n)\s*</ItemGroup>", RegexOptions.CultureInvariant)]
    private static partial Regex PackageReferenceBlockEndRegex();
}
