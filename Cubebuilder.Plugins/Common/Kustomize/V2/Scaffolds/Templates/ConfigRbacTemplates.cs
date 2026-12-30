using Cubebuilder.Core.Machinery;

namespace Cubebuilder.Plugins.Common.Kustomize.V2.Scaffolds.Templates;

internal sealed class RbacKustomizationTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/rbac/kustomization.yaml";
        }

        IfExistsAction = IfExistsAction.Error;
        TemplateBody = """
            resources:
            # All RBAC will be applied under this service account in
            # the deployment namespace. You may comment out this resource
            # if your manager will use a service account that exists at
            # runtime. Be sure to update RoleBinding and ClusterRoleBinding
            # subjects if changing service account names.
            - service_account.yaml
            - role.yaml
            - role_binding.yaml
            - leader_election_role.yaml
            - leader_election_role_binding.yaml
            # The following RBAC configurations are used to protect
            # the metrics endpoint with authn/authz. These configurations
            # ensure that only authorized users and service accounts
            # can access the metrics endpoint. Comment the following
            # permissions if you want to disable this protection.
            # More info: https://book.kubebuilder.io/reference/metrics.html
            - metrics_auth_role.yaml
            - metrics_auth_role_binding.yaml
            - metrics_reader_role.yaml

            """;
    }
}

internal sealed class ServiceAccountTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/rbac/service_account.yaml";
        }

        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
            apiVersion: v1
            kind: ServiceAccount
            metadata:
              labels:
                app.kubernetes.io/name: "{{ project_name }}"
                app.kubernetes.io/managed-by: kustomize
              name: controller-manager
              namespace: system

            """;
    }
}

internal sealed class ClusterRoleTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/rbac/role.yaml";
        }

        IfExistsAction = IfExistsAction.OverwriteFile;
        TemplateBody = """
            apiVersion: rbac.authorization.k8s.io/v1
            kind: ClusterRole
            metadata:
              labels:
                app.kubernetes.io/name: "{{ project_name }}"
                app.kubernetes.io/managed-by: kustomize
              name: manager-role
            rules:
            - apiGroups: [""]
              resources: ["pods"]
              verbs: ["get", "list", "watch"]

            """;
    }
}

internal sealed class ClusterRoleBindingTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/rbac/role_binding.yaml";
        }

        IfExistsAction = IfExistsAction.OverwriteFile;
        TemplateBody = """
            apiVersion: rbac.authorization.k8s.io/v1
            kind: ClusterRoleBinding
            metadata:
              labels:
                app.kubernetes.io/name: "{{ project_name }}"
                app.kubernetes.io/managed-by: kustomize
              name: manager-rolebinding
            roleRef:
              apiGroup: rbac.authorization.k8s.io
              kind: ClusterRole
              name: manager-role
            subjects:
            - kind: ServiceAccount
              name: controller-manager
              namespace: system

            """;
    }
}

internal sealed class NamespacedRoleTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/rbac/role.yaml";
        }

        IfExistsAction = IfExistsAction.OverwriteFile;
        TemplateBody = """
            apiVersion: rbac.authorization.k8s.io/v1
            kind: Role
            metadata:
              labels:
                app.kubernetes.io/name: "{{ project_name }}"
                app.kubernetes.io/managed-by: kustomize
              name: manager-role
            rules:
            - apiGroups: [""]
              resources: ["pods"]
              verbs: ["get", "list", "watch"]

            """;
    }
}

internal sealed class NamespacedRoleBindingTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/rbac/role_binding.yaml";
        }

        IfExistsAction = IfExistsAction.OverwriteFile;
        TemplateBody = """
            apiVersion: rbac.authorization.k8s.io/v1
            kind: RoleBinding
            metadata:
              labels:
                app.kubernetes.io/name: "{{ project_name }}"
                app.kubernetes.io/managed-by: kustomize
              name: manager-rolebinding
            roleRef:
              apiGroup: rbac.authorization.k8s.io
              kind: Role
              name: manager-role
            subjects:
            - kind: ServiceAccount
              name: controller-manager
              namespace: system

            """;
    }
}

internal sealed class LeaderElectionRoleTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/rbac/leader_election_role.yaml";
        }

        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
            # permissions to do leader election.
            apiVersion: rbac.authorization.k8s.io/v1
            kind: Role
            metadata:
              labels:
                app.kubernetes.io/name: "{{ project_name }}"
                app.kubernetes.io/managed-by: kustomize
              name: leader-election-role
            rules:
            - apiGroups:
              - coordination.k8s.io
              resources:
              - leases
              verbs:
              - get
              - list
              - watch
              - create
              - update
              - patch
              - delete
            - apiGroups:
              - ""
              resources:
              - events
              verbs:
              - create
              - patch

            """;
    }
}

internal sealed class LeaderElectionRoleBindingTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/rbac/leader_election_role_binding.yaml";
        }

        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
            apiVersion: rbac.authorization.k8s.io/v1
            kind: RoleBinding
            metadata:
              labels:
                app.kubernetes.io/name: "{{ project_name }}"
                app.kubernetes.io/managed-by: kustomize
              name: leader-election-rolebinding
            roleRef:
              apiGroup: rbac.authorization.k8s.io
              kind: Role
              name: leader-election-role
            subjects:
            - kind: ServiceAccount
              name: controller-manager
              namespace: system

            """;
    }
}

internal sealed class MetricsAuthRoleTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/rbac/metrics_auth_role.yaml";
        }

        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
            apiVersion: rbac.authorization.k8s.io/v1
            kind: ClusterRole
            metadata:
              name: metrics-auth-role
            rules:
            - apiGroups:
              - authentication.k8s.io
              resources:
              - tokenreviews
              verbs:
              - create
            - apiGroups:
              - authorization.k8s.io
              resources:
              - subjectaccessreviews
              verbs:
              - create

            """;
    }
}

internal sealed class MetricsAuthRoleBindingTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/rbac/metrics_auth_role_binding.yaml";
        }

        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
            apiVersion: rbac.authorization.k8s.io/v1
            kind: ClusterRoleBinding
            metadata:
              name: metrics-auth-rolebinding
            roleRef:
              apiGroup: rbac.authorization.k8s.io
              kind: ClusterRole
              name: metrics-auth-role
            subjects:
            - kind: ServiceAccount
              name: controller-manager
              namespace: system

            """;
    }
}

internal sealed class MetricsReaderRoleTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/rbac/metrics_reader_role.yaml";
        }

        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
            apiVersion: rbac.authorization.k8s.io/v1
            kind: ClusterRole
            metadata:
              name: metrics-reader
            rules:
            - nonResourceURLs:
              - "/metrics"
              verbs:
              - get

            """;
    }
}

internal abstract class CrdRoleTemplateBase : TemplateBase
{
    public string RoleName { get; set; } = string.Empty;

    public string QualifiedGroup => Resource?.Gvk.QualifiedGroup() ?? string.Empty;

    public string RoleKind => Namespaced ? "Role" : "ClusterRole";

    protected abstract string RoleSuffix { get; }

    protected abstract string RoleTemplateBody { get; }

    public override void SetTemplateDefaults()
    {
        if (Resource is null)
        {
            throw new InvalidOperationException("Resource must be injected before rendering CRD RBAC role templates.");
        }

        if (string.IsNullOrEmpty(Path))
        {
            Path = MultiGroup && !string.IsNullOrEmpty(Resource.Group)
                ? $"config/rbac/%[group]_%[kind]_{RoleSuffix}_role.yaml"
                : $"config/rbac/%[kind]_{RoleSuffix}_role.yaml";
        }

        Path = Resource.ApplyPathTemplate(Path);

        if (string.IsNullOrEmpty(RoleName))
        {
            RoleName = MultiGroup && !string.IsNullOrEmpty(Resource.Group)
                ? $"{Resource.Group.ToLowerInvariant()}-{Resource.Kind.ToLowerInvariant()}-{RoleSuffix}-role"
                : $"{Resource.Kind.ToLowerInvariant()}-{RoleSuffix}-role";
        }

        TemplateBody = RoleTemplateBody;
        IfExistsAction = IfExistsAction.OverwriteFile;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["RoleName"] = RoleName;
        variables["QualifiedGroup"] = QualifiedGroup;
        variables["RoleKind"] = RoleKind;
    }
}

internal sealed class CrdAdminRoleTemplate : CrdRoleTemplateBase
{
    protected override string RoleSuffix => "admin";

    protected override string RoleTemplateBody => """
        # This rule is not used by the project {{ project_name }} itself.
        # It is provided to allow the cluster admin to help manage permissions for users.
        #
        # Grants full permissions ('*') over {{ qualified_group }}.
        # This role is intended for users authorized to modify roles and bindings within the cluster,
        # enabling them to delegate specific permissions to other users or groups as needed.

        apiVersion: rbac.authorization.k8s.io/v1
        kind: {{ role_kind }}
        metadata:
          labels:
            app.kubernetes.io/name: "{{ project_name }}"
            app.kubernetes.io/managed-by: kustomize
          name: {{ role_name }}
        rules:
        - apiGroups:
          - {{ qualified_group }}
          resources:
          - {{ resource.plural }}
          verbs:
          - '*'
        - apiGroups:
          - {{ qualified_group }}
          resources:
          - {{ resource.plural }}/status
          verbs:
          - get

        """;
}

internal sealed class CrdEditorRoleTemplate : CrdRoleTemplateBase
{
    protected override string RoleSuffix => "editor";

    protected override string RoleTemplateBody => """
        # This rule is not used by the project {{ project_name }} itself.
        # It is provided to allow the cluster admin to help manage permissions for users.
        #
        # Grants permissions to create, update, and delete resources within the {{ qualified_group }}.
        # This role is intended for users who need to manage these resources
        # but should not control RBAC or manage permissions for others.

        apiVersion: rbac.authorization.k8s.io/v1
        kind: {{ role_kind }}
        metadata:
          labels:
            app.kubernetes.io/name: "{{ project_name }}"
            app.kubernetes.io/managed-by: kustomize
          name: {{ role_name }}
        rules:
        - apiGroups:
          - {{ qualified_group }}
          resources:
          - {{ resource.plural }}
          verbs:
          - create
          - delete
          - get
          - list
          - patch
          - update
          - watch
        - apiGroups:
          - {{ qualified_group }}
          resources:
          - {{ resource.plural }}/status
          verbs:
          - get

        """;
}

internal sealed class CrdViewerRoleTemplate : CrdRoleTemplateBase
{
    protected override string RoleSuffix => "viewer";

    protected override string RoleTemplateBody => """
        # This rule is not used by the project {{ project_name }} itself.
        # It is provided to allow the cluster admin to help manage permissions for users.
        #
        # Grants read-only access to {{ qualified_group }} resources.
        # This role is intended for users who need visibility into these resources
        # without permissions to modify them. It is ideal for monitoring purposes and limited-access viewing.

        apiVersion: rbac.authorization.k8s.io/v1
        kind: {{ role_kind }}
        metadata:
          labels:
            app.kubernetes.io/name: "{{ project_name }}"
            app.kubernetes.io/managed-by: kustomize
          name: {{ role_name }}
        rules:
        - apiGroups:
          - {{ qualified_group }}
          resources:
          - {{ resource.plural }}
          verbs:
          - get
          - list
          - watch
        - apiGroups:
          - {{ qualified_group }}
          resources:
          - {{ resource.plural }}/status
          verbs:
          - get

        """;
}
