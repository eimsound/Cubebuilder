using System.Reflection;
using System.Runtime.InteropServices;
using Cubebuilder.Plugins.Common.Kustomize.V2;

namespace Cubebuilder.Cli;

/// <summary>
/// Version and runtime environment metadata for the <c>cubebuilder</c> CLI.
/// </summary>
public sealed record CubebuilderVersion(
    string CliVersion,
    string KustomizeVersion,
    string DotNetVersion,
    string Os,
    string Arch)
{
    public static CubebuilderVersion Current { get; } = CreateCurrent();

    private static CubebuilderVersion CreateCurrent()
    {
        var assembly = typeof(CubebuilderVersion).Assembly;
        var infoVer = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var cliVersion = !string.IsNullOrWhiteSpace(infoVer)
            ? infoVer.Split('+', 2)[0]
            : (assembly.GetName().Version?.ToString(3) ?? "0.1.0");

        var os = OperatingSystem.IsLinux()
            ? "linux"
            : OperatingSystem.IsMacOS()
                ? "darwin"
                : OperatingSystem.IsWindows()
                    ? "windows"
                    : RuntimeInformation.OSDescription;

        return new CubebuilderVersion(
            CliVersion: cliVersion,
            KustomizeVersion: KustomizeV2Plugin.KustomizeVersion,
            DotNetVersion: RuntimeInformation.FrameworkDescription,
            Os: os,
            Arch: RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant());
    }

    public string FormatVersion() =>
        $"Version: main.version{{CubebuilderVersion:\"{CliVersion}\", KustomizeVersion:\"{KustomizeVersion}\", DotNetVersion:\"{DotNetVersion}\", OS:\"{Os}\", Arch:\"{Arch}\"}}";

    public void PrintVersion(TextWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteLine(FormatVersion());
    }
}
