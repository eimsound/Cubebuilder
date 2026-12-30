namespace Cubebuilder.Plugins.CSharp;

/// <summary>
/// Shared constants for C# operator scaffolding plugins.
/// </summary>
public static class CSharpPluginConstants
{
    public const string DefaultNameQualifier = "csharp.cubebuilder.io";
    public const string DefaultDomain = "my.domain";
    public const string DefaultProjectName = "operator";
    public const string DefaultTargetFramework = "net11.0";
    public const string DefaultRuntimeVersion = "0.1.0";
    public const string DefaultKubernetesClientVersion = "21.0.41";
    public const string DefaultLoggingConsoleVersion = "11.0.1";
    public const string DefaultTestSdkVersion = "18.13.0";
    public const string DefaultXunitVersion = "2.9.3";
    public const string DefaultXunitRunnerVersion = "4.0.2";

    public const string ProgramPath = "Program.cs";
    public const string BoilerplatePath = "hack/boilerplate.cs.txt";
    public const string DefaultLicense = "apache2";
}
