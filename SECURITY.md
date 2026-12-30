# Security policy

## Project status

Cubebuilder is in pre-release development. There are no tagged releases or maintained release branches yet. Include the affected commit or package version when reporting a problem. If you already checked `main`, include that result too.

## Reporting a vulnerability

Keep suspected vulnerabilities out of public issues, pull requests and discussions. This includes problems in the CLI, generators, runtime, dependencies distributed with Cubebuilder and the operators or deployment manifests it generates.

1. Open this repository on GitHub and select **Security and quality**.
2. Choose **Report a vulnerability** and submit a [private report](https://docs.github.com/en/code-security/how-tos/report-and-fix-vulnerabilities/report-privately).
3. If the button is unavailable, open a blank issue titled **Request for a private security contact**. Ask only for a private channel. Wait for that channel before sharing any details.

## What to include privately

- The affected component, commit or package version, OS and .NET SDK version. Include the Kubernetes version and deployment topology when relevant.
- The expected behavior, what happened and who could be affected. Describe any permissions or configuration needed to trigger it.
- A minimal reproduction using synthetic data in an isolated environment. For scaffolded operators, include the relevant CLI flags and indicate whether you modified the generated files.
- Any workaround you have tested.

Remove tokens, private keys, kubeconfig files, Secret values, internal hostnames and customer data from all examples and logs. If a credential was exposed, revoke or rotate it through its issuer.

Please coordinate disclosure with the maintainers through the private channel.
