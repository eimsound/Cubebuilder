using Cubebuilder.Core.Machinery;

namespace Cubebuilder.Plugins.Common.Kustomize.V2.Scaffolds.Templates;

internal sealed class CrdKustomizationTemplate : TemplateBase, IInserter
{
    public const string ResourceMarker = "crdkustomizeresource";
    public const string WebhookPatchMarker = "crdkustomizewebhookpatch";

    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/crd/kustomization.yaml";
        }

        if (Resource is not null)
        {
            Path = Resource.ApplyPathTemplate(Path);
        }

        IfExistsAction = IfExistsAction.SkipFile;

        var resMarker = Marker.For(Path, ResourceMarker);
        var webhookMarker = Marker.For(Path, WebhookPatchMarker);

        TemplateBody = $"""
            # This kustomization.yaml is not intended to be run by itself,
            # since it depends on service name and namespace that are out of this kustomize package.
            # It should be run by config/default
            resources:
            {resMarker}

            patches:
            # [WEBHOOK] To enable webhook, uncomment all the sections with [WEBHOOK] prefix.
            # patches here are for enabling the conversion webhook for each CRD
            {webhookMarker}

            # [WEBHOOK] To enable webhook, uncomment the following section
            # the following config is for teaching kustomize how to do kustomization for CRDs.
            #configurations:
            #- kustomizeconfig.yaml

            """;
    }

    public IReadOnlyList<Marker> GetMarkers() =>
    [
        Marker.For(Path, ResourceMarker),
        Marker.For(Path, WebhookPatchMarker)
    ];

    public CodeFragmentsMap GetCodeFragments()
    {
        var fragments = new CodeFragmentsMap();
        if (Resource is null)
        {
            return fragments;
        }

        fragments.Add(
            Marker.For(Path, ResourceMarker),
            $"- bases/{Resource.Gvk.QualifiedGroup()}_{Resource.Plural}.yaml\n");

        var suffix = MultiGroup && !string.IsNullOrEmpty(Resource.Group)
            ? $"{Resource.Group}_{Resource.Plural}"
            : Resource.Plural;

        if (Resource.HasConversionWebhook())
        {
            fragments.Add(
                Marker.For(Path, WebhookPatchMarker),
                $"- path: patches/webhook_in_{suffix}.yaml\n");
        }

        return fragments;
    }
}

internal sealed class CrdKustomizeConfigTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/crd/kustomizeconfig.yaml";
        }

        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
            # This file is for teaching kustomize how to substitute name and namespace reference in CRD
            nameReference:
            - kind: Service
              version: v1
              fieldSpecs:
              - kind: CustomResourceDefinition
                version: v1
                group: apiextensions.k8s.io
                path: spec/conversion/webhook/clientConfig/service/name

            varReference:
            - path: metadata/annotations

            """;
    }
}

internal sealed class EnableWebhookPatchTemplate : TemplateBase
{
    public string QualifiedGroup => Resource?.Gvk.QualifiedGroup() ?? string.Empty;

    public override void SetTemplateDefaults()
    {
        if (Resource is null)
        {
            throw new InvalidOperationException("Resource must be injected before rendering webhook patch.");
        }

        if (string.IsNullOrEmpty(Path))
        {
            Path = MultiGroup && !string.IsNullOrEmpty(Resource.Group)
                ? "config/crd/patches/webhook_in_%[group]_%[plural].yaml"
                : "config/crd/patches/webhook_in_%[plural].yaml";
        }

        Path = Resource.ApplyPathTemplate(Path);
        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
            # The following patch enables a conversion webhook for the CRD
            apiVersion: apiextensions.k8s.io/v1
            kind: CustomResourceDefinition
            metadata:
              name: {{ resource.plural }}.{{ qualified_group }}
            spec:
              conversion:
                strategy: Webhook
                webhook:
                  clientConfig:
                    service:
                      namespace: system
                      name: webhook-service
                      path: /convert
                  conversionReviewVersions:
                  - v1

            """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["QualifiedGroup"] = QualifiedGroup;
    }
}

internal sealed class SamplesKustomizationTemplate : TemplateBase, IInserter
{
    public const string SamplesMarker = "manifestskustomizesamples";

    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = "config/samples/kustomization.yaml";
        }

        IfExistsAction = IfExistsAction.SkipFile;
        var marker = Marker.For(Path, SamplesMarker);
        TemplateBody = $"""
            ## Append samples of your project ##
            resources:
            {marker}

            """;
    }

    public IReadOnlyList<Marker> GetMarkers() => [Marker.For(Path, SamplesMarker)];

    public CodeFragmentsMap GetCodeFragments()
    {
        var fragments = new CodeFragmentsMap();
        if (Resource is null)
        {
            return fragments;
        }

        var fileName = !string.IsNullOrEmpty(Resource.Group)
            ? Resource.ApplyPathTemplate("%[group]_%[version]_%[kind].yaml")
            : Resource.ApplyPathTemplate("%[version]_%[kind].yaml");

        fragments.Add(Marker.For(Path, SamplesMarker), $"- {fileName}\n");
        return fragments;
    }
}

internal sealed class CrdSampleTemplate : TemplateBase
{
    public bool Force { get; set; }

    public string QualifiedGroup => Resource?.Gvk.QualifiedGroup() ?? string.Empty;

    public override void SetTemplateDefaults()
    {
        if (Resource is null)
        {
            throw new InvalidOperationException("Resource must be injected before rendering CRD sample.");
        }

        if (string.IsNullOrEmpty(Path))
        {
            Path = !string.IsNullOrEmpty(Resource.Group)
                ? "config/samples/%[group]_%[version]_%[kind].yaml"
                : "config/samples/%[version]_%[kind].yaml";
        }

        Path = Resource.ApplyPathTemplate(Path);
        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.Error;
        TemplateBody = """
            apiVersion: {{ qualified_group }}/{{ resource.version }}
            kind: {{ resource.kind }}
            metadata:
              labels:
                app.kubernetes.io/name: "{{ project_name }}"
                app.kubernetes.io/managed-by: kustomize
              name: {{ lower resource.kind }}-sample
            spec:
              # TODO(user): Add fields here

            """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["Force"] = Force;
        variables["QualifiedGroup"] = QualifiedGroup;
    }
}
