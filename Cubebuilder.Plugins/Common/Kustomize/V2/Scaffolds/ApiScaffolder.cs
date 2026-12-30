using Cubebuilder.Core.Config;
using Cubebuilder.Core.Machinery;
using Cubebuilder.Core.Model;
using Cubebuilder.Core.Plugin;
using Cubebuilder.Plugins.Common.Kustomize.V2.Scaffolds.Templates;
using KubeMachinery.FileSystem;

namespace Cubebuilder.Plugins.Common.Kustomize.V2.Scaffolds;

internal sealed class ApiScaffolder(IConfig config, Resource resource, IBuilder sample)
{
    private const string DefaultKustomizationPath = "config/default/kustomization.yaml";
    private const string RbacKustomizationPath = "config/rbac/kustomization.yaml";

    private readonly IConfig _config = config ?? throw new ArgumentNullException(nameof(config));
    private readonly Resource _resource = resource ?? throw new ArgumentNullException(nameof(resource));

    public void Scaffold(IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);

        if (!_resource.HasApi())
        {
            return;
        }

        if (_config.IsNamespaced() && !_resource.Api!.Namespaced)
        {
            throw new InvalidOperationException("A namespace-scoped project cannot manage cluster-scoped resources.");
        }

        var engine = new ScaffoldEngine(fileSystem, _config, resource: _resource);
        var builders = new List<IBuilder>
        {
            sample,
            new CrdAdminRoleTemplate(),
            new CrdEditorRoleTemplate(),
            new CrdViewerRoleTemplate(),
            new CrdKustomizationTemplate(),
            new CrdKustomizeConfigTemplate()
        };

        if (!string.IsNullOrEmpty(_resource.Group)
            || !string.IsNullOrEmpty(_resource.Version)
            || !string.IsNullOrEmpty(_resource.Kind))
        {
            builders.Add(new SamplesKustomizationTemplate());
        }

        engine.Execute(builders);

        EnableCrdDefaults(fileSystem);

        if (fileSystem.FileExists(RbacKustomizationPath))
        {
            var comment = $"""
                # For each CRD, "Admin", "Editor" and "Viewer" roles are scaffolded by
                # default, aiding admins in cluster management. Those roles are
                # not used by the {_config.ProjectName} itself. You can comment the following lines
                # if you do not want those helpers be installed with your Project.
                """;

            PluginUtil.AppendCodeIfNotExist(fileSystem, RbacKustomizationPath, comment);

            var crdName = _resource.Kind.ToLowerInvariant();
            if (_config.IsMultiGroup() && !string.IsNullOrEmpty(_resource.Group))
            {
                crdName = $"{_resource.Group.ToLowerInvariant()}_{crdName}";
            }

            var roleEntries = $"\n- {crdName}_admin_role.yaml\n- {crdName}_editor_role.yaml\n- {crdName}_viewer_role.yaml";
            PluginUtil.InsertCodeIfNotExist(fileSystem, RbacKustomizationPath, comment, roleEntries);

            var rbacContent = fileSystem.ReadAllText(RbacKustomizationPath);
            if (!rbacContent.EndsWith('\n'))
            {
                fileSystem.WriteAllText(RbacKustomizationPath, rbacContent + "\n");
            }
        }
    }

    internal static void EnableCrdDefaults(IFileSystem fileSystem) =>
        TryUncomment(fileSystem, DefaultKustomizationPath, "#- ../crd", "#");

    private static void TryUncomment(IFileSystem fileSystem, string path, string target, string prefix)
    {
        if (!fileSystem.FileExists(path))
        {
            return;
        }

        if (PluginUtil.HasFileContentWith(fileSystem, path, target))
        {
            PluginUtil.UncommentCode(fileSystem, path, target, prefix);
        }
    }
}
