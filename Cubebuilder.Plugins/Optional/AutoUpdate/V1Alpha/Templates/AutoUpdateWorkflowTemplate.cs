using Cubebuilder.Core.Machinery;
using Cubebuilder.Plugins.Common;
using Cubebuilder.Plugins.CSharp;

namespace Cubebuilder.Plugins.Optional.AutoUpdate.V1Alpha.Templates;

internal sealed class AutoUpdateWorkflowTemplate : TemplateBase
{
    public bool UseGhModels { get; set; }

    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = ".github/workflows/auto_update.yml";
        }

        SetDelimiters("[[", "]]");
        IfExistsAction = IfExistsAction.OverwriteFile;
        var channel = CSharpPluginConstants.DefaultRuntimeVersion.Contains('-') ? " --prerelease" : "";
        TemplateBody = $$$"""
            name: Auto Update

            # The 'cubebuilder alpha update' command requires write access to the repository to create a branch
            # with the update files and allow you to open a pull request using the link provided in the issue.
            # To protect your codebase, ensure branch protection rules are configured for your main branches.
            permissions: {}

            on:
              workflow_dispatch:
              schedule:
                - cron: "0 0 * * 2" # Every Tuesday at 00:00 UTC

            jobs:
              auto-update:
                permissions:
                  contents: write  # Create and push the update branch
                  issues: write    # Create GitHub Issue with PR link
            [[~ if use_gh_models ~]]
                  models: read     # Allow GitHub Models AI summary generation
            [[~ end ~]]
                runs-on: ubuntu-latest

                steps:
                - name: Checkout repository
                  uses: {{{WorkflowDependencies.Checkout}}}
                  with:
                    token: ${{ secrets.GITHUB_TOKEN }}
                    fetch-depth: 0
                    persist-credentials: true

                - name: Configure Git
                  run: |
                    git config --global user.name "github-actions[bot]"
                    git config --global user.email "github-actions[bot]@users.noreply.github.com"

                - name: Setup .NET
                  uses: {{{WorkflowDependencies.SetupDotNet}}}
                  with:
                    dotnet-version: '11.0.x'

                - name: Install Cubebuilder
                  run: |
                    dotnet tool install --global cubebuilder{{{channel}}} || dotnet tool update --global cubebuilder{{{channel}}}
                    cubebuilder version

                - name: Run cubebuilder alpha update
                  env:
                    GH_TOKEN: ${{ secrets.GITHUB_TOKEN }}
                  run: |
                    cubebuilder alpha update \
                      --force \
                      --push \
                      --restore-path .github/workflows \
            [[~ if use_gh_models ~]]
                      --open-gh-issue \
                      --use-gh-models
            [[~ else ~]]
                      --open-gh-issue
            [[~ end ~]]

            """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["UseGhModels"] = UseGhModels;
    }
}
