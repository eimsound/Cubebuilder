using System.Net.Http.Headers;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using k8s;
using k8s.Authentication;
using KubeMachinery.Serialization;
using YamlDotNet.Core;

namespace ControllerRuntime;

/// <summary>Merges kubeconfigs before resolving references or reading any credential files.</summary>
internal sealed class KubeConfigLoader
{
    internal sealed record Entry(JsonObject Value, string Directory)
    {
        public string? this[string key] => Value[key]?.ToString();

        public string? ResolvePath(string key) =>
            this[key] is { Length: > 0 } path ? Path.GetFullPath(path, Directory) : null;
    }

    internal string? CurrentContext { get; private set; }
    internal Dictionary<string, Entry> Clusters { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, Entry> Contexts { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, Entry> Users { get; } = new(StringComparer.Ordinal);

    internal static KubernetesClientConfiguration Load(string? kubeconfig, string home)
    {
        if (string.IsNullOrWhiteSpace(kubeconfig))
        {
            return Merge([Path.Combine(home, ".kube", "config")]).Build();
        }

        var paths = kubeconfig.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(File.Exists).ToArray();
        if (paths.Length == 0)
        {
            throw new FileNotFoundException("No files listed in KUBECONFIG were found.");
        }

        return Merge(paths).Build();
    }

    internal static KubeConfigLoader Merge(IEnumerable<string> paths)
    {
        var merged = new KubeConfigLoader();
        foreach (var path in paths)
        {
            JsonObject root;
            try
            {
                root = JsonNode.Parse(KubeYamlSerializer.YamlToJson(File.ReadAllText(path))) as JsonObject
                    ?? throw new InvalidDataException($"Kubeconfig '{path}' must be a mapping.");
            }
            catch (YamlException ex)
            {
                throw new InvalidDataException($"Invalid YAML in kubeconfig '{path}'.", ex);
            }

            var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
            if (string.IsNullOrEmpty(merged.CurrentContext))
            {
                merged.CurrentContext = root["current-context"]?.ToString();
            }

            AddEntries("cluster", merged.Clusters);
            AddEntries("context", merged.Contexts);
            AddEntries("user", merged.Users);

            void AddEntries(string kind, Dictionary<string, Entry> entries)
            {
                var section = kind + "s";
                if (!root.TryGetPropertyValue(section, out var node))
                {
                    return;
                }
                if (node is not JsonArray items)
                {
                    throw new InvalidDataException($"Kubeconfig '{path}' section '{section}' must be a list.");
                }
                foreach (var item in items)
                {
                    if (item is not JsonObject entry || entry["name"]?.ToString() is not { Length: > 0 } name ||
                        entry[kind] is not JsonObject value)
                    {
                        throw new InvalidDataException(
                            $"Each '{section}' entry in kubeconfig '{path}' requires a name and a '{kind}' mapping.");
                    }
                    // client-go takes the entire first entry, including the directory of its source file.
                    entries.TryAdd(name, new Entry(value, directory));
                }
            }
        }
        return merged;
    }

    internal KubernetesClientConfiguration Build()
    {
        if (string.IsNullOrEmpty(CurrentContext) || !Contexts.TryGetValue(CurrentContext, out var context))
        {
            throw new InvalidDataException($"Kubeconfig current-context '{CurrentContext}' is missing or unknown.");
        }
        if (context["cluster"] is not { } name || !Clusters.TryGetValue(name, out var cluster) ||
            cluster["server"] is not { Length: > 0 } server)
        {
            throw new InvalidDataException($"Kubeconfig context '{CurrentContext}' has no matching cluster with a server.");
        }

        var skipTlsVerify = false;
        if (cluster["insecure-skip-tls-verify"] is { } skip && !bool.TryParse(skip, out skipTlsVerify))
        {
            throw new InvalidDataException($"Cluster '{name}' requires a boolean for insecure-skip-tls-verify.");
        }

        var config = new KubernetesClientConfiguration
        {
            Namespace = context["namespace"],
            Host = server,
            SkipTlsVerify = skipTlsVerify,
            TlsServerName = cluster["tls-server-name"]
        };

        if (cluster["proxy-url"] is { Length: > 0 } proxy)
        {
            var uri = new Uri(proxy, UriKind.Absolute);
            if (uri.Scheme is not ("http" or "https" or "socks5"))
                throw new NotSupportedException($"Unsupported kubeconfig proxy scheme: {uri.Scheme}.");
            config.FirstMessageHandlerSetup = handler => handler.Proxy = new WebProxy(uri);
        }

        if (context["user"] is { Length: > 0 } userName)
        {
            if (!Users.TryGetValue(userName, out var user))
            {
                throw new InvalidDataException($"Kubeconfig user '{userName}' was not found.");
            }
            config.Username = user["username"];
            config.Password = user["password"];
            config.ClientCertificateData = user["client-certificate-data"];
            config.ClientCertificateFilePath = user.ResolvePath("client-certificate");
            config.ClientCertificateKeyData = user["client-key-data"];
            config.ClientKeyFilePath = user.ResolvePath("client-key");
            config.AccessToken = user["token"];
            if (user.ResolvePath("tokenFile") is { } tokenPath)
            {
                if (string.IsNullOrEmpty(config.AccessToken))
                    config.AccessToken = File.ReadAllText(tokenPath).Trim();
                config.TokenProvider = new FileTokenProvider(tokenPath, config.AccessToken);
            }

            var hasStaticCredentials = !string.IsNullOrWhiteSpace(config.AccessToken) ||
                !string.IsNullOrWhiteSpace(config.Username) ||
                (config.ClientCertificateData ?? config.ClientCertificateFilePath) is { Length: > 0 };
            if (!hasStaticCredentials && user.Value["exec"] is JsonObject exec)
                config.TokenProvider = new ExecCredentialProvider(exec, user.Directory, cluster);
            else if (!hasStaticCredentials && user.Value["auth-provider"] is not null)
                throw new NotSupportedException("Legacy auth-provider is unsupported. Configure an exec credential plugin.");
        }

        var caPem = cluster["certificate-authority-data"] is { Length: > 0 } data
            ? Encoding.UTF8.GetString(Convert.FromBase64String(data))
            : cluster.ResolvePath("certificate-authority") is { } path ? File.ReadAllText(path) : null;
        if (caPem is not null)
        {
            var roots = new X509Certificate2Collection();
            roots.ImportFromPem(caPem);
            if (roots.Count == 0)
            {
                throw new InvalidDataException("Kubeconfig certificate authority contains no PEM certificates.");
            }
            config.SslCaCerts = roots;
        }
        return config;
    }

    private sealed class FileTokenProvider(string path, string fallback) : ITokenProvider
    {
        public async Task<AuthenticationHeaderValue> GetAuthenticationHeaderAsync(CancellationToken cancellationToken)
        {
            try
            {
                var token = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
                return new AuthenticationHeaderValue("Bearer", token.Trim());
            }
            catch (IOException) when (!string.IsNullOrEmpty(fallback))
            {
                return new AuthenticationHeaderValue("Bearer", fallback);
            }
        }
    }
}
