using Cubebuilder.Core.Machinery;
using KubeMachinery.FileSystem;

namespace Cubebuilder.Plugins.CSharp;

/// <summary>
/// Generates and loads C# license header boilerplate (<c>hack/boilerplate.cs.txt</c>).
/// </summary>
public static class BoilerplateHelper
{
    public const string LicenseApache2 = "apache2";
    public const string LicenseNone = "none";

    public static void ValidateLicense(string? license)
    {
        var normalized = NormalizeLicense(license);
        if (normalized is not (LicenseApache2 or LicenseNone))
        {
            throw new ArgumentException(
                $"Unsupported license '{license}'. Supported values are '{LicenseApache2}' and '{LicenseNone}'.",
                nameof(license));
        }
    }

    public static string NormalizeLicense(string? license) =>
        string.IsNullOrWhiteSpace(license)
            ? LicenseApache2
            : license.Trim().ToLowerInvariant();

    public static string BuildBoilerplateContent(string? license, string? owner)
    {
        ValidateLicense(license);
        var normalized = NormalizeLicense(license);
        if (normalized == LicenseNone)
        {
            return string.Empty;
        }

        var ownerLine = string.IsNullOrWhiteSpace(owner)
            ? "Copyright YEAR."
            : $"Copyright YEAR {owner.Trim()}.";

        return $$"""
                 /*
                 {{ownerLine}}

                 Licensed under the Apache License, Version 2.0 (the "License");
                 you may not use this file except in compliance with the License.
                 You may obtain a copy of the License at

                     http://www.apache.org/licenses/LICENSE-2.0

                 Unless required by applicable law or agreed to in writing, software
                 distributed under the License is distributed on an "AS IS" BASIS,
                 WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
                 See the License for the specific language governing permissions and
                 limitations under the License.
                 */
                 """;
    }

    /// <summary>
    /// Validates and reads a custom license header file from <paramref name="fileSystem"/> (or the host OS
    /// when <paramref name="fileSystem"/> is an <see cref="OsFileSystem"/> and the path points outside the workspace).
    /// Non-empty files must be valid C# block comments starting with <c>/*</c> and ending with <c>*/</c>.
    /// </summary>
    public static string ReadAndValidateLicenseFile(IFileSystem fileSystem, string licenseFilePath)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        var trimmedPath = licenseFilePath.Trim();
        string content;
        if (fileSystem.FileExists(trimmedPath))
        {
            content = fileSystem.ReadAllText(trimmedPath);
        }
        else if (fileSystem is OsFileSystem && File.Exists(trimmedPath))
        {
            content = File.ReadAllText(trimmedPath);
        }
        else
        {
            throw new FileNotFoundException($"License file '{trimmedPath}' does not exist.", trimmedPath);
        }

        if (content.Length > 0)
        {
            var trimmedContent = content.Trim();
            if (!trimmedContent.StartsWith("/*", StringComparison.Ordinal) ||
                !trimmedContent.EndsWith("*/", StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"License file '{trimmedPath}' must be a valid C# block comment (start with /* and end with */).",
                    nameof(licenseFilePath));
            }
        }

        return content;
    }

    /// <summary>
    /// Reads <c>hack/boilerplate.cs.txt</c> from <paramref name="fileSystem"/> if present and substitutes <c>YEAR</c>.
    /// </summary>
    public static string ReadBoilerplate(IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        if (!fileSystem.FileExists(CSharpPluginConstants.BoilerplatePath))
        {
            return string.Empty;
        }

        var raw = fileSystem.ReadAllText(CSharpPluginConstants.BoilerplatePath);
        return ScaffoldEngine.SubstituteYear(raw).TrimEnd();
    }
}
