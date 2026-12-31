using System.Reflection;

namespace ControllerTools;

internal static class GeneratorVersion
{
    public static string Current { get; } = Resolve();

    private static string Resolve()
    {
        var assembly = typeof(GeneratorVersion).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return "v" + (version?.Split('+', 2)[0] ?? assembly.GetName().Version?.ToString(3) ?? "0.0.0");
    }
}
