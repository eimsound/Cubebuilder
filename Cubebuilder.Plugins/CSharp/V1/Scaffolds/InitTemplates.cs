using Cubebuilder.Core.Machinery;
using Cubebuilder.Plugins.Common;

namespace Cubebuilder.Plugins.CSharp.V1.Scaffolds;

/// <summary>
/// Scaffolds <c>hack/boilerplate.cs.txt</c>.
/// </summary>
public sealed class BoilerplateTemplate : TemplateBase
{
    public string License { get; set; } = CSharpPluginConstants.DefaultLicense;

    public string Owner { get; set; } = string.Empty;

    public string? CustomContent { get; set; }

    public bool Force { get; set; }

    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = CSharpPluginConstants.BoilerplatePath;
        }

        SetDelimiters("<%", "%>");
        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        var body = CustomContent is not null
            ? CustomContent.TrimEnd()
            : BoilerplateHelper.BuildBoilerplateContent(License, Owner);
        TemplateBody = string.IsNullOrEmpty(body) ? string.Empty : body + "\n";
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["License"] = License;
        variables["Owner"] = Owner;
        variables["Force"] = Force;
    }
}

/// <summary>
/// Scaffolds <c>&lt;RootNamespace&gt;.csproj</c>.
/// </summary>
public sealed class CsprojTemplate : TemplateBase
{
    public string RootNamespace { get; set; } = string.Empty;

    public string RuntimeVersion { get; set; } = CSharpPluginConstants.DefaultRuntimeVersion;

    public string KubernetesClientVersion { get; set; } = CSharpPluginConstants.DefaultKubernetesClientVersion;

    public string LoggingConsoleVersion { get; set; } = CSharpPluginConstants.DefaultLoggingConsoleVersion;

    public string TargetFramework { get; set; } = CSharpPluginConstants.DefaultTargetFramework;

    public bool Force { get; set; }

    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(RootNamespace))
        {
            RootNamespace = CSharpNaming.GetRootNamespace(ProjectName, Repository);
        }

        if (string.IsNullOrEmpty(Path))
        {
            Path = $"{RootNamespace}.csproj";
        }

        SetDelimiters("<%", "%>");
        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        TemplateBody = """
                       <Project Sdk="Microsoft.NET.Sdk">
                         <PropertyGroup>
                           <OutputType>Exe</OutputType>
                           <TargetFramework><% TargetFramework %></TargetFramework>
                           <RootNamespace><% RootNamespace %></RootNamespace>
                           <Nullable>enable</Nullable>
                           <ImplicitUsings>enable</ImplicitUsings>
                           <PublishAot>true</PublishAot>
                           <InvariantGlobalization>true</InvariantGlobalization>
                           <DefaultItemExcludes>$(DefaultItemExcludes);Tests/**</DefaultItemExcludes>
                         </PropertyGroup>

                         <ItemGroup>
                           <PackageReference Include="Cubebuilder.KubeMachinery" Version="<% RuntimeVersion %>" />
                           <PackageReference Include="Cubebuilder.ControllerRuntime" Version="<% RuntimeVersion %>" />
                           <PackageReference Include="KubernetesClient" Version="<% KubernetesClientVersion %>" />
                           <PackageReference Include="Microsoft.Extensions.Logging.Console" Version="<% LoggingConsoleVersion %>" />
                         </ItemGroup>
                       </Project>
                       """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["RootNamespace"] = RootNamespace;
        variables["RuntimeVersion"] = RuntimeVersion;
        variables["KubernetesClientVersion"] = KubernetesClientVersion;
        variables["LoggingConsoleVersion"] = LoggingConsoleVersion;
        variables["TargetFramework"] = TargetFramework;
    }
}

/// <summary>
/// Scaffolds <c>Tests/&lt;RootNamespace&gt;.Tests.csproj</c>.
/// </summary>
public sealed class TestCsprojTemplate : TemplateBase
{
    public string RootNamespace { get; set; } = string.Empty;

    public string TargetFramework { get; set; } = CSharpPluginConstants.DefaultTargetFramework;

    public string TestSdkVersion { get; set; } = CSharpPluginConstants.DefaultTestSdkVersion;

    public string XunitVersion { get; set; } = CSharpPluginConstants.DefaultXunitVersion;

    public string XunitRunnerVersion { get; set; } = CSharpPluginConstants.DefaultXunitRunnerVersion;

    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(RootNamespace))
        {
            RootNamespace = CSharpNaming.GetRootNamespace(ProjectName, Repository);
        }

        if (string.IsNullOrEmpty(Path))
        {
            Path = $"Tests/{RootNamespace}.Tests.csproj";
        }

        SetDelimiters("<%", "%>");
        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
                       <Project Sdk="Microsoft.NET.Sdk">
                         <PropertyGroup>
                           <TargetFramework><% TargetFramework %></TargetFramework>
                           <RootNamespace><% RootNamespace %>.Tests</RootNamespace>
                           <Nullable>enable</Nullable>
                           <ImplicitUsings>enable</ImplicitUsings>
                           <IsPackable>false</IsPackable>
                           <IsTestProject>true</IsTestProject>
                         </PropertyGroup>

                         <ItemGroup>
                           <PackageReference Include="Microsoft.NET.Test.Sdk" Version="<% TestSdkVersion %>" />
                           <PackageReference Include="xunit" Version="<% XunitVersion %>" />
                           <PackageReference Include="xunit.runner.visualstudio" Version="<% XunitRunnerVersion %>" />
                         </ItemGroup>

                         <ItemGroup>
                           <ProjectReference Include="../<% RootNamespace %>.csproj" />
                         </ItemGroup>
                       </Project>
                       """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["RootNamespace"] = RootNamespace;
        variables["TargetFramework"] = TargetFramework;
        variables["TestSdkVersion"] = TestSdkVersion;
        variables["XunitVersion"] = XunitVersion;
        variables["XunitRunnerVersion"] = XunitRunnerVersion;
    }
}

/// <summary>
/// Scaffolds <c>&lt;RootNamespace&gt;.slnx</c>.
/// </summary>
public sealed class SlnxTemplate : TemplateBase
{
    public string RootNamespace { get; set; } = string.Empty;

    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(RootNamespace))
        {
            RootNamespace = CSharpNaming.GetRootNamespace(ProjectName, Repository);
        }

        if (string.IsNullOrEmpty(Path))
        {
            Path = $"{RootNamespace}.slnx";
        }

        SetDelimiters("<%", "%>");
        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
                       <Solution>
                         <Project Path="<% RootNamespace %>.csproj" />
                         <Project Path="Tests/<% RootNamespace %>.Tests.csproj" />
                       </Solution>
                       """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["RootNamespace"] = RootNamespace;
    }
}

/// <summary>
/// Scaffolds <c>Program.cs</c> with Manager setup, CLI flags, healthz/readyz probes, graceful shutdown,
/// and Kubebuilder scaffold markers.
/// </summary>
public sealed class ProgramTemplate : TemplateBase
{
    internal const string ScopeStart = "// Begin namespace scope";
    internal const string ScopeEnd = "// End namespace scope";
    internal const string CacheBlock = $$"""
            {{ScopeStart}}
            var watchNamespace = Environment.GetEnvironmentVariable("WATCH_NAMESPACE");
            if (string.IsNullOrWhiteSpace(watchNamespace))
            {
                Console.Error.WriteLine("WATCH_NAMESPACE environment variable must be set when running in namespace-scoped mode.");
                Environment.ExitCode = 1;
                return;
            }

            var namespaces = new Dictionary<string, CacheNamespaceConfig>(StringComparer.Ordinal);
            foreach (var ns in watchNamespace.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                namespaces[ns] = new CacheNamespaceConfig();
            }

            if (namespaces.Count == 0)
            {
                Console.Error.WriteLine("WATCH_NAMESPACE environment variable must contain at least one namespace.");
                Environment.ExitCode = 1;
                return;
            }

            var cacheOptions = new CacheOptions { DefaultNamespaces = namespaces };
            {{ScopeEnd}}


            """;

    public string LeaderElectionId { get; set; } = string.Empty;

    public bool Force { get; set; }

    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = CSharpPluginConstants.ProgramPath;
        }

        if (string.IsNullOrEmpty(LeaderElectionId))
        {
            LeaderElectionId = CSharpNaming.GetLeaderElectionId(ProjectName, Domain);
        }

        SetDelimiters("<%", "%>");
        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        TemplateBody = """"
                       <%- if !is_empty Boilerplate -%><% Boilerplate %>

                       <% end -%>
                       using System.Globalization;
                       using ControllerRuntime;
                       <%- if Namespaced %>
                       using ControllerRuntime.Cache;
                       <%- end %>
                       using ControllerRuntime.Healthz;
                       using ControllerRuntime.LeaderElection;
                       using ControllerRuntime.Manager;
                       using ControllerRuntime.Metrics;
                       using ControllerRuntime.Webhook;
                       using KubeMachinery.Schema;
                       using Microsoft.Extensions.Logging;
                       // +kubebuilder:scaffold:imports

                       OperatorJsonContext.Initialize();

                       string metricsAddr = "0";
                       bool secureMetrics = true;
                       bool enableHttp2 = false;
                       string? metricsCertPath = null;
                       string metricsCertName = "tls.crt";
                       string metricsCertKey = "tls.key";
                       string probeAddr = ":8081";
                       bool enableLeaderElection = false;
                       string? leaderElectionNamespace = null;
                       int webhookPort = 9443;
                       string? webhookCertPath = null;
                       string webhookCertName = "tls.crt";
                       string webhookCertKey = "tls.key";
                       string? webhookClientCAName = null;
                       var webhookDrainDelay = TimeSpan.Zero;

                       if (args is ["--help" or "-h"])
                       {
                           PrintUsage();
                           return;
                       }

                       for (var i = 0; i < args.Length; i++)
                       {
                           var arg = args[i];
                           if (TryReadFlag(args, ref i, "--metrics-bind-address", out var metricsVal))
                           {
                               metricsAddr = metricsVal;
                           }
                           else if (arg is "--metrics-secure" || arg.Equals("--metrics-secure=true", StringComparison.OrdinalIgnoreCase))
                           {
                               secureMetrics = true;
                           }
                           else if (arg.Equals("--metrics-secure=false", StringComparison.OrdinalIgnoreCase))
                           {
                               secureMetrics = false;
                           }
                           else if (arg is "--enable-http2" || arg.Equals("--enable-http2=true", StringComparison.OrdinalIgnoreCase))
                           {
                               enableHttp2 = true;
                           }
                           else if (arg.Equals("--enable-http2=false", StringComparison.OrdinalIgnoreCase))
                           {
                               enableHttp2 = false;
                           }
                           else if (TryReadFlag(args, ref i, "--metrics-cert-path", out var metricsCertPathVal, allowEmpty: true))
                           {
                               metricsCertPath = string.IsNullOrWhiteSpace(metricsCertPathVal) ? null : metricsCertPathVal;
                           }
                           else if (TryReadFlag(args, ref i, "--metrics-cert-name", out var metricsCertNameVal))
                           {
                               metricsCertName = metricsCertNameVal;
                           }
                           else if (TryReadFlag(args, ref i, "--metrics-cert-key", out var metricsCertKeyVal))
                           {
                               metricsCertKey = metricsCertKeyVal;
                           }
                           else if (TryReadFlag(args, ref i, "--health-probe-bind-address", out var probeVal))
                           {
                               probeAddr = probeVal;
                           }
                           else if (arg is "--leader-elect" || arg.Equals("--leader-elect=true", StringComparison.OrdinalIgnoreCase))
                           {
                               enableLeaderElection = true;
                           }
                           else if (arg.Equals("--leader-elect=false", StringComparison.OrdinalIgnoreCase))
                           {
                               enableLeaderElection = false;
                           }
                           else if (TryReadFlag(args, ref i, "--leader-election-namespace", out var leNsVal, allowEmpty: true))
                           {
                               leaderElectionNamespace = string.IsNullOrWhiteSpace(leNsVal) ? null : leNsVal;
                           }
                           else if (TryReadFlag(args, ref i, "--webhook-port", out var webhookPortVal)
                               && int.TryParse(webhookPortVal, out var parsedWebhookPort)
                               && parsedWebhookPort is -1 or (>= 1 and <= 65535))
                           {
                               webhookPort = parsedWebhookPort;
                           }
                           else if (TryReadFlag(args, ref i, "--webhook-cert-path", out var certPathVal, allowEmpty: true))
                           {
                               webhookCertPath = string.IsNullOrWhiteSpace(certPathVal) ? null : certPathVal;
                           }
                           else if (TryReadFlag(args, ref i, "--webhook-cert-name", out var certNameVal))
                           {
                               webhookCertName = certNameVal;
                           }
                           else if (TryReadFlag(args, ref i, "--webhook-cert-key", out var certKeyVal))
                           {
                               webhookCertKey = certKeyVal;
                           }
                           else if (TryReadFlag(args, ref i, "--webhook-client-ca-name", out var clientCAName))
                           {
                               webhookClientCAName = clientCAName;
                           }
                           else if (TryReadFlag(args, ref i, "--webhook-drain-delay", out var delay)
                               && TryParseDrainDelay(delay, out var parsedDelay))
                           {
                               webhookDrainDelay = parsedDelay;
                           }
                           else
                           {
                               Console.Error.WriteLine($"Unknown option or invalid/missing value: {arg}. Use --help for supported options.");
                               Environment.ExitCode = 2;
                               return;
                           }
                       }

                       var webhookServerOptions = new WebhookServerOptions
                       {
                           Port = webhookPort,
                           EnableHttp2 = enableHttp2,
                           CertName = webhookCertName,
                           ClientCAName = webhookClientCAName,
                           DrainDelay = webhookDrainDelay,
                           KeyName = webhookCertKey
                       };
                       if (!string.IsNullOrWhiteSpace(webhookCertPath))
                       {
                           webhookServerOptions.CertDir = webhookCertPath;
                       }

                       using var loggerFactory = LoggerFactory.Create(builder =>
                       {
                           builder.AddConsole();
                           builder.SetMinimumLevel(LogLevel.Information);
                       });
                       var setupLogger = loggerFactory.CreateLogger("Setup");

                       var scheme = Scheme.CreateDefault();
                       // +kubebuilder:scaffold:scheme

                       <%- if Namespaced %>
                       <% CacheBlock %>
                       <%- end %>
                       var managerOptions = new ManagerOptions
                       {
                           Scheme = scheme,
                       <%- if Namespaced %>
                           CacheOptions = cacheOptions,
                       <%- end %>
                           MetricsServerOptions = new MetricsServerOptions
                           {
                               BindAddress = metricsAddr,
                               SecureServing = secureMetrics,
                               EnableAuthenticationAndAuthorization = secureMetrics,
                               EnableHttp2 = enableHttp2,
                               CertDir = metricsCertPath,
                               CertName = metricsCertName,
                               KeyName = metricsCertKey
                           },
                           HealthProbeBindAddress = probeAddr,
                           LoggerFactory = loggerFactory,
                           LeaderElection = enableLeaderElection
                               ? new LeaderElectionOptions
                               {
                                   Enabled = true,
                                   LeaseName = "<% LeaderElectionId %>",
                                   LeaseNamespace = leaderElectionNamespace ?? string.Empty
                               }
                               : null,
                           WebhookServerOptions = webhookServerOptions
                       };

                       // Leave time for workload shutdown after the webhook drain window.
                       var shutdownBudget = webhookDrainDelay + TimeSpan.FromSeconds(15);
                       if (webhookDrainDelay > TimeSpan.Zero && shutdownBudget > managerOptions.GracefulShutdownTimeout)
                       {
                           managerOptions.GracefulShutdownTimeout = shutdownBudget;
                       }

                       await using var mgr = Ctrl.NewManager(Ctrl.GetConfig(), managerOptions);

                       // +kubebuilder:scaffold:builder
                       // +kubebuilder:scaffold:webhooks

                       mgr.AddHealthzCheck("healthz", HealthzChecks.Ping);
                       mgr.AddReadyzCheck("readyz", HealthzChecks.Ping);
                       if (mgr.WebhookServer.HasHandlers)
                       {
                           mgr.AddReadyzCheck("webhook", mgr.WebhookServer.StartedChecker());
                       }

                       using var signalHandler = Ctrl.SetupSignalHandler();

                       setupLogger.LogInformation("Starting manager");
                       await mgr.StartAsync(signalHandler.Token);

                       static bool TryReadFlag(string[] argv, ref int index, string flagName, out string value, bool allowEmpty = false)
                       {
                           var current = argv[index];
                           if (current.StartsWith(flagName + "=", StringComparison.Ordinal))
                           {
                               value = current[(flagName.Length + 1)..];
                               return allowEmpty || !string.IsNullOrWhiteSpace(value);
                           }

                           if (string.Equals(current, flagName, StringComparison.Ordinal) && index + 1 < argv.Length
                               && (allowEmpty || !string.IsNullOrWhiteSpace(argv[index + 1]))
                               && !argv[index + 1].StartsWith("--", StringComparison.Ordinal))
                           {
                               value = argv[++index];
                               return true;
                           }

                           value = string.Empty;
                           return false;
                       }

                       static bool TryParseDrainDelay(string value, out TimeSpan delay)
                       {
                           // Task.Delay must also accept the manager's shutdown budget.
                           var maximum = TimeSpan.FromMilliseconds(uint.MaxValue - 1L) - TimeSpan.FromSeconds(15);
                           delay = TimeSpan.Zero;
                           if (value == "0") return true;
                           if (value.Contains(':'))
                           {
                               return !value.StartsWith('-')
                                   && TimeSpan.TryParseExact(value, "c", CultureInfo.InvariantCulture, out delay)
                                   && delay >= TimeSpan.Zero && delay <= maximum;
                           }

                           var (suffixLength, millisecondsPerUnit) = value switch
                           {
                               [.., 'm', 's'] => (2, 1),
                               [.., 's'] => (1, 1_000),
                               [.., 'm'] => (1, 60_000),
                               _ => (0, 0)
                           };
                           if (suffixLength == 0 || !uint.TryParse(value.AsSpan(..^suffixLength),
                                   NumberStyles.None, CultureInfo.InvariantCulture, out var amount))
                           {
                               return false;
                           }

                           var total = (long)amount * millisecondsPerUnit;
                           if (total > maximum.TotalMilliseconds) return false;
                           delay = TimeSpan.FromMilliseconds(total);
                           return true;
                       }

                       static void PrintUsage()
                       {
                           Console.WriteLine("""
                               Usage: <% ProjectName %> [options]

                               Options:
                                 --metrics-bind-address <addr>        Metrics address (default "0" disables metrics).
                                 --metrics-secure[=true|false]        Serve metrics over HTTPS with authentication and authorization (default true).
                                 --enable-http2[=true|false]          If set, HTTP/2 will be enabled for the metrics and webhook servers (default false).
                                 --metrics-cert-path <dir>            Directory containing the metrics server TLS certificate.
                                 --metrics-cert-name <file>           Metrics server certificate file name (default "tls.crt").
                                 --metrics-cert-key <file>            Metrics server key file name (default "tls.key").
                                 --health-probe-bind-address <addr>   The address the probe endpoint binds to (default ":8081").
                                 --leader-elect[=true|false]          Enable leader election for controller manager.
                                 --leader-election-namespace <ns>     Namespace for the leader election Lease resource.
                                 --webhook-client-ca-name <file>      CA file in the webhook certificate directory for verifying client certificates.
                                 --webhook-drain-delay <duration>     Keep serving during shutdown (e.g. 500ms, 5s, 1m, 00:00:05, default 0).
                                 --webhook-port <port>                Webhook port (1..65535, default 9443; -1 disables).
                                 --webhook-cert-path <dir>            Directory containing the webhook server TLS certificate.
                                 --webhook-cert-name <file>           Webhook server certificate file name (default "tls.crt").
                                 --webhook-cert-key <file>            Webhook server key file name (default "tls.key").
                                 -h, --help                           Display this help message and exit.
                               """);
                       }
                       """";
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["CacheBlock"] = CacheBlock;
        variables["LeaderElectionId"] = LeaderElectionId;
        variables["Force"] = Force;
    }
}

/// <summary>
/// Scaffolds <c>Makefile</c> with standard Kubebuilder targets adapted for .NET and <c>controller-gen</c>.
/// </summary>
public sealed class MakefileTemplate : TemplateBase
{
    public string RootNamespace { get; set; } = string.Empty;

    public string ControllerGenVersion { get; init; } = CSharpPluginConstants.DefaultRuntimeVersion;

    public string BoilerplatePath { get; set; } = CSharpPluginConstants.BoilerplatePath;

    public bool Force { get; set; }

    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(RootNamespace))
        {
            RootNamespace = CSharpNaming.GetRootNamespace(ProjectName, Repository);
        }

        if (string.IsNullOrEmpty(Path))
        {
            Path = "Makefile";
        }

        SetDelimiters("<%", "%>");
        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        TemplateBody = """
                       # Image URL to use all building/pushing image targets
                       IMG ?= controller:latest
                       # YEAR defines the year value used for substituting the YEAR placeholder in the boilerplate header.
                       YEAR ?= $(shell date +%Y)

                       # CONTAINER_TOOL defines the container tool to be used for building images.
                       CONTAINER_TOOL ?= docker

                       # Setting SHELL to bash allows bash commands to be executed by recipes.
                       # Options are set to exit when a recipe line exits non-zero or a piped command fails.
                       SHELL = /usr/bin/env bash -o pipefail
                       .SHELLFLAGS = -ec

                       # Tools & local binary cache
                       LOCALBIN ?= $(shell pwd)/bin
                       DOTNET ?= dotnet
                       KUBECTL ?= kubectl
                       KUSTOMIZE ?= kustomize
                       CONTROLLER_GEN ?= $(or $(shell command -v controller-gen),$(LOCALBIN)/controller-gen)
                       CONTROLLER_GEN_VERSION ?= <% ControllerGenVersion %>
                       ENVTEST ?= $(LOCALBIN)/setup-envtest
                       KIND ?= kind
                       KIND_CLUSTER ?= <% ProjectName %>-test-e2e

                       .DEFAULT_GOAL := all
                       .PHONY: all
                       all: build

                       $(LOCALBIN):
                       \tmkdir -p "$(LOCALBIN)"

                       .PHONY: controller-gen
                       controller-gen: | $(LOCALBIN)
                       \t@if ! command -v "$(firstword $(CONTROLLER_GEN))" >/dev/null; then \
                       \t\t$(DOTNET) tool install Cubebuilder.ControllerTools.Cli --version "$(CONTROLLER_GEN_VERSION)" --tool-path "$(LOCALBIN)"; \
                       \tfi

                       ##@ General

                       .PHONY: help
                       help: ## Display this help.
                       \t@awk 'BEGIN {FS = ":.*##"; printf "\nUsage:\n  make \033[36m<target>\033[0m\n"} /^[a-zA-Z_0-9-]+:.*?##/ { printf "  \033[36m%-15s\033[0m %s\n", $$1, $$2 } /^##@/ { printf "\n\033[1m%s\033[0m\n", substr($$0, 5) } ' $(MAKEFILE_LIST)

                       ##@ Development

                       .PHONY: manifests
                       manifests generate: controller-gen
                       manifests: ## Generate WebhookConfiguration, ClusterRole and CustomResourceDefinition objects.
                       \t$(CONTROLLER_GEN) rbac:roleName=manager-role crd webhook paths="./..." output:crd:artifacts:config=config/crd/bases output:rbac:artifacts:config=config/rbac output:webhook:artifacts:config=config/webhook

                       .PHONY: generate
                       generate: ## Generate DeepCopy code and Native AOT serialization metadata for API objects.
                       <%- if !is_empty BoilerplatePath %>
                       \tif [ -f "<% BoilerplatePath %>" ]; then \
                       \t\t$(CONTROLLER_GEN) object:headerFile="<% BoilerplatePath %>",year=$(YEAR) paths="./..."; \
                       \telse \
                       \t\t$(CONTROLLER_GEN) object paths="./..."; \
                       \tfi
                       <%- else %>
                       \t$(CONTROLLER_GEN) object paths="./..."
                       <%- end %>

                       .PHONY: fmt
                       fmt: ## Format C# source files using dotnet format.
                       \t$(DOTNET) format <% RootNamespace %>.slnx

                       .PHONY: lint
                       lint: generate ## Verify formatting and build with warnings treated as errors.
                       \t$(DOTNET) format <% RootNamespace %>.slnx --verify-no-changes
                       \t$(DOTNET) build <% RootNamespace %>.slnx -warnaserror

                       .PHONY: test
                       test: manifests generate ## Run unit tests.
                       \t$(DOTNET) test <% RootNamespace %>.slnx

                       .PHONY: test-e2e
                       test-e2e: manifests generate ## Run end-to-end tests against an isolated Kind cluster.
                       \t@clusters="$$($(KIND) get clusters)"; \
                       \tif ! grep -Fxq -- "$(KIND_CLUSTER)" <<< "$$clusters"; then \
                       \t\t$(KIND) create cluster --name "$(KIND_CLUSTER)"; \
                       \t\ttrap '$(KIND) delete cluster --name "$(KIND_CLUSTER)"' EXIT; \
                       \tfi; \
                       \tCUBEBUILDER_E2E=true KUBECTL="$(KUBECTL)" KIND_CLUSTER="$(KIND_CLUSTER)" $(DOTNET) test <% RootNamespace %>.slnx --filter "FullyQualifiedName~E2eTests"

                       ##@ Build

                       .PHONY: build
                       build: manifests generate ## Build manager binary.
                       \t$(DOTNET) build <% RootNamespace %>.slnx

                       .PHONY: publish
                       publish: manifests generate ## Publish self-contained Native AOT manager binary.
                       \t$(DOTNET) publish <% RootNamespace %>.csproj -c Release -o bin/publish -warnaserror

                       .PHONY: run
                       # Use RUN_ARGS to pass arguments to the manager, e.g. RUN_ARGS="--webhook-port=-1".
                       run: manifests generate ## Run a controller from your host.
                       \t$(DOTNET) run --project <% RootNamespace %>.csproj -- $(RUN_ARGS)

                       .PHONY: docker-build
                       docker-build: manifests generate ## Build docker image with the manager.
                       \t$(CONTAINER_TOOL) build $(if $(BASE_IMAGE),--build-arg BASE_IMAGE=$(BASE_IMAGE)) -t ${IMG} .

                       .PHONY: docker-push
                       docker-push: ## Push docker image with the manager.
                       \t$(CONTAINER_TOOL) push ${IMG}

                       PLATFORMS ?= linux/arm64,linux/amd64
                       .PHONY: docker-buildx
                       docker-buildx: ## Build and push multi-architecture docker image for the manager.
                       \t$(CONTAINER_TOOL) buildx create --name <% ProjectName %>-builder; \
                       \ttrap '$(CONTAINER_TOOL) buildx rm <% ProjectName %>-builder' EXIT; \
                       \t$(CONTAINER_TOOL) buildx build --builder <% ProjectName %>-builder --push --platform=$(PLATFORMS) $(if $(BASE_IMAGE),--build-arg BASE_IMAGE=$(BASE_IMAGE)) --tag ${IMG} .

                       .PHONY: build-installer
                       build-installer: manifests generate ## Generate a consolidated YAML with CRDs and deployment.
                       \tmkdir -p dist && cd config/manager && $(KUSTOMIZE) edit set image controller=${IMG} && cd ../.. && $(KUSTOMIZE) build config/default > dist/install.yaml

                       ##@ Deployment

                       ifndef ignore-not-found
                         ignore-not-found = false
                       endif

                       .PHONY: install
                       install: manifests ## Install CRDs into the K8s cluster specified in ~/.kube/config.
                       \t@if compgen -G 'config/crd/bases/*.yaml' >/dev/null; then \
                       \t\t$(KUSTOMIZE) build config/crd | $(KUBECTL) apply -f -; \
                       \telse echo "No CRDs found; skipping."; fi

                       .PHONY: uninstall
                       uninstall: manifests ## Uninstall CRDs from the K8s cluster specified in ~/.kube/config. Call with ignore-not-found=true to ignore resource not found errors during deletion.
                       \t@if compgen -G 'config/crd/bases/*.yaml' >/dev/null; then \
                       \t\t$(KUSTOMIZE) build config/crd | $(KUBECTL) delete --ignore-not-found=$(ignore-not-found) -f -; \
                       \telse echo "No CRDs found; skipping."; fi

                       .PHONY: deploy
                       deploy: manifests ## Deploy controller to the K8s cluster specified in ~/.kube/config.
                       \tcd config/manager && $(KUSTOMIZE) edit set image controller=${IMG}
                       \t$(KUSTOMIZE) build config/default | $(KUBECTL) apply -f -

                       .PHONY: undeploy
                       undeploy: ## Undeploy controller from the K8s cluster specified in ~/.kube/config. Call with ignore-not-found=true to ignore resource not found errors during deletion.
                       \t$(KUSTOMIZE) build config/default | $(KUBECTL) delete --ignore-not-found=$(ignore-not-found) -f -
                       """.Replace(@"\t", "\t", StringComparison.Ordinal);
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["RootNamespace"] = RootNamespace;
        variables["ControllerGenVersion"] = ControllerGenVersion;
        variables["BoilerplatePath"] = BoilerplatePath;
        variables["Force"] = Force;
    }
}

/// <summary>
/// Scaffolds a multi-stage .NET Native AOT non-root <c>Dockerfile</c> supporting native and cross-arch builds.
/// </summary>
public sealed class DockerfileTemplate : TemplateBase
{
    public string RootNamespace { get; set; } = string.Empty;

    public bool Force { get; set; }

    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(RootNamespace))
        {
            RootNamespace = CSharpNaming.GetRootNamespace(ProjectName, Repository);
        }

        if (string.IsNullOrEmpty(Path))
        {
            Path = "Dockerfile";
        }

        SetDelimiters("<%", "%>");
        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        TemplateBody = """
                       # Build stage
                       ARG BASE_IMAGE=mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled
                       FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS build
                       ARG BUILDPLATFORM
                       ARG BUILDARCH
                       ARG TARGETOS=linux
                       ARG TARGETARCH

                       RUN apt-get update \
                           && apt-get install -y --no-install-recommends clang zlib1g-dev \
                           && if [ "${BUILDARCH}" != "${TARGETARCH}" ]; then \
                                case "${TARGETARCH}" in \
                                  arm64) apt-get install -y --no-install-recommends gcc-aarch64-linux-gnu libc6-dev-arm64-cross ;; \
                                  amd64) apt-get install -y --no-install-recommends gcc-x86-64-linux-gnu libc6-dev-amd64-cross ;; \
                                esac; \
                              fi \
                           && rm -rf /var/lib/apt/lists/*

                       WORKDIR /src

                       COPY ["<% RootNamespace %>.csproj", "*NuGet.Confi[g]", "*nuget.confi[g]", "Directory.Build.prop[s]", "Directory.Packages.prop[s]", "./"]
                       RUN case "${TARGETARCH:-amd64}" in \
                             amd64) DOTNET_ARCH="x64" ;; \
                             arm64) DOTNET_ARCH="arm64" ;; \
                             *) echo "Unsupported TARGETARCH: ${TARGETARCH}" >&2; exit 1 ;; \
                           esac \
                           && RID="${TARGETOS:-linux}-${DOTNET_ARCH}" \
                           && dotnet restore "<% RootNamespace %>.csproj" -r "$RID"

                       COPY . .
                       RUN case "${TARGETARCH:-amd64}" in \
                             amd64) DOTNET_ARCH="x64" ;; \
                             arm64) DOTNET_ARCH="arm64" ;; \
                             *) echo "Unsupported TARGETARCH: ${TARGETARCH}" >&2; exit 1 ;; \
                           esac \
                           && RID="${TARGETOS:-linux}-${DOTNET_ARCH}" \
                           && dotnet publish "<% RootNamespace %>.csproj" -c Release -r "$RID" -p:PublishAot=true --no-restore -o /app/publish

                       # Runtime stage
                       FROM ${BASE_IMAGE} AS runtime
                       WORKDIR /
                       COPY --from=build /app/publish/<% RootNamespace %> /manager

                       USER 65532:65532

                       ENTRYPOINT ["/manager"]
                       """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["RootNamespace"] = RootNamespace;
        variables["Force"] = Force;
    }
}

/// <summary>
/// Scaffolds <c>.gitignore</c>.
/// </summary>
public sealed class GitIgnoreTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = ".gitignore";
        }

        SetDelimiters("<%", "%>");
        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
                       # .NET build artifacts
                       bin/
                       obj/
                       *.user
                       *.suo
                       *.cache
                       .vs/
                       .idea/
                       TestResults/
                       coveragereport/

                       # Local kubeconfig & env
                       kubeconfig
                       .env
                       """;
    }
}

/// <summary>
/// Scaffolds <c>.dockerignore</c>.
/// </summary>
public sealed class DockerIgnoreTemplate : TemplateBase
{
    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = ".dockerignore";
        }

        SetDelimiters("<%", "%>");
        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
                       .git/
                       .github/
                       .vs/
                       .idea/
                       bin/
                       obj/
                       Tests/
                       TestResults/
                       Dockerfile
                       Makefile
                       README.md
                       """;
    }
}

/// <summary>
/// Scaffolds <c>README.md</c>.
/// </summary>
public sealed class ReadmeTemplate : TemplateBase
{
    public string RootNamespace { get; set; } = string.Empty;

    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(RootNamespace))
        {
            RootNamespace = CSharpNaming.GetRootNamespace(ProjectName, Repository);
        }

        if (string.IsNullOrEmpty(Path))
        {
            Path = "README.md";
        }

        SetDelimiters("<%", "%>");
        IfExistsAction = IfExistsAction.SkipFile;
        TemplateBody = """
                       # <% ProjectName %>

                       A Kubernetes operator built with C#/.NET using Cubebuilder, `Cubebuilder.KubeMachinery`, and `Cubebuilder.ControllerRuntime`.
                       Projects default to **.NET Native AOT** (`<PublishAot>true</PublishAot>`) for fast startup, low memory footprint, and a minimal `mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled` container image running `/manager`.

                       ## Getting Started

                       ### Prerequisites
                       - .NET 11 SDK (with Native AOT prerequisites such as `clang` and `zlib1g-dev` for `make publish`)
                       - Make installs `Cubebuilder.ControllerTools.Cli` in `bin/` if `controller-gen` is unavailable on PATH.
                       - `kubectl` and `kustomize`
                       - Access to a Kubernetes cluster

                       ### Build & Test
                       ```sh
                       dotnet build <% RootNamespace %>.slnx
                       dotnet test <% RootNamespace %>.slnx
                       ```

                       ### Publish Native AOT Binary
                       ```sh
                       make publish
                       ```

                       ### Generate Manifests, DeepCopy & AOT Serialization Code
                       ```sh
                       make manifests generate
                       ```

                       ### Run Locally
                       ```sh
                       make install
                       make run
                       ```

                       ### Build & Deploy to Cluster
                       The generated `Dockerfile` compiles a Native AOT `/manager` executable and packages it into a minimal non-root `mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled` (or custom `BASE_IMAGE`) image:
                       ```sh
                       make docker-build IMG=<some-registry>/<% ProjectName %>:tag
                       make deploy IMG=<some-registry>/<% ProjectName %>:tag
                       ```
                       """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["RootNamespace"] = RootNamespace;
    }
}

/// <summary>
/// Scaffolds opt-in <c>Tests/EnvTestSuiteTests.cs</c> gated on <c>KUBEBUILDER_ASSETS</c>.
/// </summary>
public sealed class EnvTestSuiteTemplate : TemplateBase
{
    public string RootNamespace { get; set; } = string.Empty;

    public bool Force { get; set; }

    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(RootNamespace))
        {
            RootNamespace = CSharpNaming.GetRootNamespace(ProjectName, Repository);
        }

        if (string.IsNullOrEmpty(Path))
        {
            Path = "Tests/EnvTestSuiteTests.cs";
        }

        SetDelimiters("<%", "%>");
        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        TemplateBody = """
                       <%- if !is_empty Boilerplate -%><% Boilerplate %>

                       <% end -%>
                       using ControllerRuntime.EnvTest;
                       using Xunit;

                       namespace <% RootNamespace %>.Tests;

                       public sealed class EnvTestSuiteTests
                       {
                           [EnvTestFact]
                           public async Task EnvTestEnvironment_StartsLocalControlPlane()
                           {
                               var assetsDir = Environment.GetEnvironmentVariable("KUBEBUILDER_ASSETS");
                               if (string.IsNullOrWhiteSpace(assetsDir))
                               {
                                   return;
                               }

                               await using var env = new EnvTestEnvironment(new EnvTestOptions
                               {
                                   BinaryAssetsDirectory = assetsDir,
                                   ErrorIfCrdPathMissing = false
                               });

                               var config = await env.StartAsync();
                               Assert.NotNull(config);
                               Assert.True(env.IsRunning);
                           }

                           private sealed class EnvTestFactAttribute : FactAttribute
                           {
                               public EnvTestFactAttribute()
                               {
                                   if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("KUBEBUILDER_ASSETS")))
                                   {
                                       Skip = "Set KUBEBUILDER_ASSETS to run EnvTest integration tests.";
                                   }
                               }
                           }
                       }
                       """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["RootNamespace"] = RootNamespace;
        variables["Force"] = Force;
    }
}

/// <summary>
/// Scaffolds opt-in <c>Tests/E2eTests.cs</c> gated on <c>CUBEBUILDER_E2E=true</c>.
/// </summary>
public sealed class E2eTestTemplate : TemplateBase
{
    public string RootNamespace { get; set; } = string.Empty;

    public bool Force { get; set; }

    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(RootNamespace))
        {
            RootNamespace = CSharpNaming.GetRootNamespace(ProjectName, Repository);
        }

        if (string.IsNullOrEmpty(Path))
        {
            Path = "Tests/E2eTests.cs";
        }

        SetDelimiters("<%", "%>");
        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        TemplateBody = """
                       <%- if !is_empty Boilerplate -%><% Boilerplate %>

                       <% end -%>
                       using System.Diagnostics;
                       using Xunit;

                       namespace <% RootNamespace %>.Tests;

                       public sealed class E2eTests
                       {
                           [E2eFact]
                           public async Task KindCluster_IsReachableForEndToEndTesting()
                           {
                               if (!string.Equals(Environment.GetEnvironmentVariable("CUBEBUILDER_E2E"), "true", StringComparison.OrdinalIgnoreCase))
                               {
                                   return;
                               }

                               var kubectl = Environment.GetEnvironmentVariable("KUBECTL") ?? "kubectl";
                               var kindCluster = Environment.GetEnvironmentVariable("KIND_CLUSTER") ?? "<% ProjectName %>-test-e2e";
                               var psi = new ProcessStartInfo(kubectl)
                               {
                                   ArgumentList = { "--context", $"kind-{kindCluster}", "cluster-info" },
                                   UseShellExecute = false
                               };

                               using var process = Process.Start(psi);
                               Assert.NotNull(process);
                               await process!.WaitForExitAsync();
                               Assert.Equal(0, process.ExitCode);
                           }

                           private sealed class E2eFactAttribute : FactAttribute
                           {
                               public E2eFactAttribute()
                               {
                                   if (!string.Equals(Environment.GetEnvironmentVariable("CUBEBUILDER_E2E"), "true", StringComparison.OrdinalIgnoreCase))
                                   {
                                       Skip = "Set CUBEBUILDER_E2E=true to run Kind E2E tests.";
                                   }
                               }
                           }
                       }
                       """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["RootNamespace"] = RootNamespace;
        variables["Force"] = Force;
    }
}

/// <summary>
/// Scaffolds <c>.github/workflows/test.yml</c>.
/// </summary>
public sealed class TestWorkflowTemplate : TemplateBase
{
    public bool Force { get; set; }

    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = ".github/workflows/test.yml";
        }

        SetDelimiters("<%", "%>");
        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        TemplateBody = $$"""
                       name: Tests

                       on:
                         push:
                         pull_request:

                       permissions: {}

                       jobs:
                         test:
                           permissions:
                             contents: read
                           name: Run on Ubuntu
                           runs-on: ubuntu-latest
                           steps:
                             - name: Clone the code
                               uses: {{WorkflowDependencies.Checkout}}
                               with:
                                 persist-credentials: false

                             - name: Setup .NET
                               uses: {{WorkflowDependencies.SetupDotNet}}
                               with:
                                 dotnet-version: '11.0.x'

                             - name: Run tests
                               run: make test
                       """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["Force"] = Force;
    }
}

/// <summary>
/// Scaffolds <c>.github/workflows/lint.yml</c>.
/// </summary>
public sealed class LintWorkflowTemplate : TemplateBase
{
    public bool Force { get; set; }

    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = ".github/workflows/lint.yml";
        }

        SetDelimiters("<%", "%>");
        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        TemplateBody = $$"""
                       name: Lint

                       on:
                         push:
                         pull_request:

                       permissions: {}

                       jobs:
                         lint:
                           permissions:
                             contents: read
                           name: Run on Ubuntu
                           runs-on: ubuntu-latest
                           steps:
                             - name: Clone the code
                               uses: {{WorkflowDependencies.Checkout}}
                               with:
                                 persist-credentials: false

                             - name: Setup .NET
                               uses: {{WorkflowDependencies.SetupDotNet}}
                               with:
                                 dotnet-version: '11.0.x'

                             - name: Run linter
                               run: make lint
                       """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["Force"] = Force;
    }
}

/// <summary>
/// Scaffolds <c>.github/workflows/test-e2e.yml</c>.
/// </summary>
public sealed class TestE2eWorkflowTemplate : TemplateBase
{
    public string KindVersion { get; set; } = WorkflowDependencies.KindVersion;

    public bool Force { get; set; }

    public override void SetTemplateDefaults()
    {
        if (string.IsNullOrEmpty(Path))
        {
            Path = ".github/workflows/test-e2e.yml";
        }

        SetDelimiters("<%", "%>");
        IfExistsAction = Force ? IfExistsAction.OverwriteFile : IfExistsAction.SkipFile;
        TemplateBody = $$"""
                       name: E2E Tests

                       on:
                         push:
                         pull_request:

                       permissions: {}

                       jobs:
                         test-e2e:
                           permissions:
                             contents: read
                           name: Run on Ubuntu
                           runs-on: ubuntu-latest
                           steps:
                             - name: Clone the code
                               uses: {{WorkflowDependencies.Checkout}}
                               with:
                                 persist-credentials: false

                             - name: Setup .NET
                               uses: {{WorkflowDependencies.SetupDotNet}}
                               with:
                                 dotnet-version: '11.0.x'

                             - name: Install kind
                               run: |
                                 curl -Lo ./kind "https://kind.sigs.k8s.io/dl/<% KindVersion %>/kind-linux-amd64"
                                 chmod +x ./kind
                                 sudo mv ./kind /usr/local/bin/kind

                             - name: Verify kind installation
                               run: kind version

                             - name: Run E2E tests
                               run: make test-e2e KIND=kind
                       """;
    }

    public override void PopulateTemplateVariables(IDictionary<string, object?> variables)
    {
        base.PopulateTemplateVariables(variables);
        variables["KindVersion"] = KindVersion;
        variables["Force"] = Force;
    }
}
