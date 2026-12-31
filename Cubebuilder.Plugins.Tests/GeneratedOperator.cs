using System.Xml.Linq;
using KubeMachinery.FileSystem;

namespace Cubebuilder.Plugins.Tests;

internal static class GeneratedOperator
{
    public static void UseLocalProjects(IFileSystem fs, string project)
    {
        var root = FindRepoRoot();
        var document = XDocument.Parse(fs.ReadAllText(project));
        foreach (var reference in document.Descendants("PackageReference").ToList())
        {
            var name = reference.Attribute("Include")?.Value;
            var projectName = name switch
            {
                "Cubebuilder.KubeMachinery" => "KubeMachinery",
                "Cubebuilder.ControllerRuntime" => "ControllerRuntime",
                _ => null
            };
            if (projectName is not null)
            {
                reference.ReplaceWith(new XElement("ProjectReference",
                    new XAttribute("Include", Path.Combine(root, projectName, projectName + ".csproj"))));
            }
        }
        fs.WriteAllText(project, document.ToString());
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Cubebuilder.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing Cubebuilder.slnx.");
    }
}
