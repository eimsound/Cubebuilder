using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using ControllerRuntime.Cache;
using ControllerRuntime.Client;
using k8s;
using k8s.Authentication;
using k8s.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Logging;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed class KubeConfigAndTransportTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory().FullName;

    public void Dispose() => Directory.Delete(_home, recursive: true);

    private string Write(string relativePath, string content)
    {
        var path = Path.Combine(_home, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public async Task DefaultConfig_UsesSelectedContextAndBasicAuth()
    {
        await using var server = await StartServerAsync();
        Write(".kube/config", $$"""
            current-context: second
            contexts:
            - name: first
              context: {cluster: other}
            - name: second
              context: {cluster: selected, user: tester, namespace: prod}
            clusters:
            - name: selected
              cluster:
                server: {{server.Urls.Single()}}/proxy/
            users:
            - name: tester
              user: {username: user, password: "p:a:ss"}
            """);

        var config = KubeConfigLoader.Load(null, _home);
        Assert.Equal("second", KubeConfigLoader.Merge([Path.Combine(_home, ".kube", "config")]).CurrentContext);
        Assert.Equal("prod", config.Namespace);
        Assert.Equal("user", config.Username);
        Assert.Equal("p:a:ss", config.Password);
        using var transport = new KubeHttpTransport(config);
        Assert.Equal("/proxy/", transport.BaseUri.AbsolutePath);
        Assert.Equal("/proxy/version Basic " + Base64("user:p:a:ss"), await GetVersionAsync(transport));
    }

    [Fact]
    public void MissingExplicitConfig_DoesNotSelectAnUnrelatedDefaultCluster()
    {
        Write(".kube/config", "current-context: unrelated");
        Assert.Throws<FileNotFoundException>(() => KubeConfigLoader.Load(Path.Combine(_home, "missing"), _home));
    }

    [Fact]
    public async Task SingleConfig_UsesBearerTokenAndExplicitInsecureTls()
    {
        using var serverCert = CreateCertificate("wrong-host");
        await using var server = await StartServerAsync(serverCert);
        var path = Write("config", $$"""
            current-context: main
            contexts: [{name: main, context: {cluster: local, user: tester} }]
            clusters:
            - name: local
              cluster:
                server: {{server.Urls.Single()}}
                insecure-skip-tls-verify: true
            users:
            - name: tester
              user:
                token: first
                tokenFile: missing
            """);

        var config = KubeConfigLoader.Load(path, _home);
        Assert.True(config.SkipTlsVerify);
        Assert.Equal("first", config.AccessToken);
        using var transport = new KubeHttpTransport(config);
        Assert.Equal("/version Bearer first", await GetVersionAsync(transport));

        config.SkipTlsVerify = false;
        using var strict = new KubeHttpTransport(config);
        await Assert.ThrowsAsync<HttpRequestException>(() => GetVersionAsync(strict));
    }

    [Fact]
    public async Task Merge_PreservesFirstNamedEntriesAndReadsRotatingTokenRelativeToUserFile()
    {
        await using var server = await StartServerAsync();
        var first = Write("contexts/main", $$"""
            current-context: main
            contexts: [{name: main, context: {cluster: local, user: tester, namespace: team} }]
            clusters: [{name: local, cluster: {server: "{{server.Urls.Single()}}"} }]
            """);
        var second = Write("credentials/config", """
            current-context: ignored
            contexts: [{name: main, context: {cluster: ignored} }]
            clusters: [{name: local, cluster: {server: "https://ignored"} }]
            users: [{name: tester, user: {tokenFile: token} }]
            """);
        var third = Write("other", """
            users: [{name: tester, user: {token: ignored} }]
            """);
        var token = Write("credentials/token", "one\n");
        var config = KubeConfigLoader.Load(string.Join(Path.PathSeparator, first, first + ".missing", second, third), _home);
        Assert.Equal("team", config.Namespace);
        Assert.Equal("one", config.AccessToken);
        using var transport = new KubeHttpTransport(config);
        Assert.Equal("/version Bearer one", await GetVersionAsync(transport));
        await File.WriteAllTextAsync(token, "two\n");
        Assert.Equal("/version Bearer two", await GetVersionAsync(transport));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeparatePemClientKeyAndCertificates_WorkWithRelativePathsAndInlineData(bool inline)
    {
        using var root = CreateCertificate("test-root", isCa: true);
        using var serverCert = CreateCertificate("server", issuer: root);
        using var clientCert = CreateCertificate("client", issuer: root);
        await using var server = await StartServerAsync(serverCert, clientCert);
        using var key = clientCert.GetECDsaPrivateKey()!;
        var ca = root.ExportCertificatePem();
        var cert = clientCert.ExportCertificatePem();
        var pemKey = key.ExportPkcs8PrivateKeyPem();
        if (!inline)
        {
            Write("cluster/ca.pem", ca);
            Write("auth/cert.pem", cert);
            Write("auth/key.pem", pemKey);
        }

        var cluster = Write("cluster/config", $$"""
            current-context: main
            contexts: [{name: main, context: {cluster: local, user: tester} }]
            clusters:
            - name: local
              cluster:
                server: {{server.Urls.Single()}}
                certificate-authority: ca.pem
                {{(inline ? "certificate-authority-data: " + Base64(ca) : "")}}
            """);
        var user = Write("auth/config", $$"""
            users:
            - name: tester
              user:
                client-certificate: cert.pem
                client-key: key.pem
                {{(inline ? "client-certificate-data: " + Base64(cert) : "")}}
                {{(inline ? "client-key-data: " + Base64(pemKey) : "")}}
            """);
        var config = KubeConfigLoader.Load(string.Join(Path.PathSeparator, cluster, user), _home);
        using var loadedRoot = Assert.Single(config.SslCaCerts.Cast<X509Certificate2>());
        Assert.Equal(root.Thumbprint, loadedRoot.Thumbprint);
        Assert.Equal(Path.Combine(_home, "auth", "cert.pem"), config.ClientCertificateFilePath);
        Assert.Equal(Path.Combine(_home, "auth", "key.pem"), config.ClientKeyFilePath);
        using var transport = new KubeHttpTransport(config);
        Assert.Equal("/version ", await GetVersionAsync(transport));

        // A custom CA must not disable server name validation.
        config.TlsServerName = "mismatch.invalid";
        using var mismatch = new KubeHttpTransport(config);
        await Assert.ThrowsAsync<HttpRequestException>(() => GetVersionAsync(mismatch));
    }

    [Theory]
    [InlineData("pem", false)]
    [InlineData("pem", true)]
    [InlineData("pkcs12", false)]
    [InlineData("pkcs12", true)]
    public async Task SingleClientCertificate_AuthenticatesWithoutSeparateKey(string format, bool inline)
    {
        using var root = CreateCertificate("test-root", isCa: true);
        using var serverCert = CreateCertificate("server", issuer: root);
        using var clientCert = CreateCertificate("client", issuer: root);
        await using var server = await StartServerAsync(serverCert, clientCert);
        using var key = clientCert.GetECDsaPrivateKey()!;
        var data = format == "pem"
            ? Encoding.UTF8.GetBytes(clientCert.ExportCertificatePem() + "\n" + key.ExportPkcs8PrivateKeyPem())
            : clientCert.Export(X509ContentType.Pkcs12);
        var config = new KubernetesClientConfiguration
        {
            Host = server.Urls.Single(),
            SslCaCerts = [root],
            ClientCertificateKeyStoreFlags = X509KeyStorageFlags.Exportable
        };
        if (inline)
        {
            config.ClientCertificateData = Convert.ToBase64String(data);
        }
        else
        {
            config.ClientCertificateFilePath = Path.Combine(_home, "client");
            await File.WriteAllBytesAsync(config.ClientCertificateFilePath, data);
        }

        using var transport = new KubeHttpTransport(config);
        Assert.Equal("/version ", await GetVersionAsync(transport));
    }

    [Fact]
    public async Task SuppliedCertificate_RemainsUsableAfterTransportDisposal()
    {
        using var root = CreateCertificate("test-root", isCa: true);
        using var serverCert = CreateCertificate("server", issuer: root);
        using var clientCert = CreateCertificate("client", issuer: root);
        await using var server = await StartServerAsync(serverCert, clientCert);
        var config = new KubernetesClientConfiguration { Host = server.Urls.Single(), SslCaCerts = [root] };
        using (var transport = new KubeHttpTransport(config, clientCert))
        {
            Assert.Equal("/version ", await GetVersionAsync(transport));
        }
        Assert.True(clientCert.HasPrivateKey);
    }

    [Fact]
    public async Task Cancellation_ReachesTokenProviderBeforeSending()
    {
        var provider = new WaitingProvider();
        using var transport = new KubeHttpTransport(new KubernetesClientConfiguration
        {
            Host = "https://unused.invalid", TokenProvider = provider
        });
        using var cts = new CancellationTokenSource();
        var pending = GetVersionAsync(transport, cts.Token);
        Assert.True(provider.Started);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task ClientAndCache_BorrowExistingHttpClient()
    {
        await using var server = await StartServerAsync();
        using var http = new HttpClient();
        var uri = new Uri(server.Urls.Single());
        using (var cache = new InformerCache(http, uri))
        using (var client = new KubernetesApiClient(http, uri))
        {
            await cache.GetInformerAsync<V1Pod>();
            var pod = await client.GetAsync<V1Pod>(new("team", "web"));
            Assert.Equal("web", pod.Metadata.Name);
        }
        Assert.Equal("/version ", await http.GetStringAsync(new Uri(uri, "/version")));
    }

    [Theory]
    [InlineData("clusters: [")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("clusters: {}")]
    [InlineData("users: false")]
    [InlineData("contexts: null")]
    [InlineData("clusters: [null]")]
    [InlineData("contexts: [wrong]")]
    [InlineData("users: [{name: demo, user: []}]")]
    public void Merge_RejectsMalformedKubeconfig(string yaml)
    {
        var path = Write("config", yaml);
        Assert.Throws<InvalidDataException>(() => KubeConfigLoader.Merge([path]));
    }

    [Theory]
    [InlineData("\"true\"", true)]
    [InlineData("\"false\"", false)]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void Config_ParsesQuotedAndPlainTlsBooleans(string value, bool expected)
    {
        var path = Write("config", $$"""
            current-context: main
            contexts: [{name: main, context: {cluster: local} }]
            clusters:
            - name: local
              cluster:
                server: https://localhost
                insecure-skip-tls-verify: {{value}}
            """);
        Assert.Equal(expected, KubeConfigLoader.Load(path, _home).SkipTlsVerify);
    }

    [Theory]
    [InlineData("current-context: unknown")]
    [InlineData("current-context: main\ncontexts: [{name: main, context: {cluster: missing} }]")]
    [InlineData("""
        current-context: main
        contexts: [{name: main, context: {cluster: local} }]
        clusters: [{name: local, cluster: {server: "https://localhost", certificate-authority-data: aW52YWxpZA==} }]
        """)]
    public void InvalidConfig_RejectsMissingReferencesOrEmptyTrustStore(string yaml)
    {
        var path = Write("config", yaml);
        Assert.Throws<InvalidDataException>(() => KubeConfigLoader.Load(path, _home));
    }

    private sealed class WaitingProvider : ITokenProvider
    {
        public bool Started { get; private set; }

        public async Task<AuthenticationHeaderValue> GetAuthenticationHeaderAsync(CancellationToken cancellationToken)
        {
            Started = true;
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }
    }

    private static string Base64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    private static async Task<string> GetVersionAsync(KubeHttpTransport transport, CancellationToken token = default)
    {
        using var response = await KubernetesRestHelper.SendAsync(transport, HttpMethod.Get, "/version", cancellationToken: token);
        return await response.Content.ReadAsStringAsync(token);
    }

    private static X509Certificate2 CreateCertificate(string name, bool isCa = false, X509Certificate2? issuer = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(isCa, false, 0, true));
        if (name == "server")
        {
            var san = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(san.Build());
        }
        var now = DateTimeOffset.UtcNow;
        if (issuer is null)
        {
            return request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));
        }
        using var leaf = request.Create(issuer, now.AddMinutes(-1), now.AddHours(1), RandomNumberGenerator.GetBytes(16));
        return leaf.CopyWithPrivateKey(key);
    }

    private static async Task<WebApplication> StartServerAsync(X509Certificate2? server = null, X509Certificate2? client = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen =>
        {
            if (server is not null)
            {
                listen.UseHttps(https =>
                {
                    https.ServerCertificate = server;
                    if (client is not null)
                    {
                        https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                        https.ClientCertificateValidation = (cert, _, _) => cert.Thumbprint == client.Thumbprint;
                    }
                });
            }
        }));
        var app = builder.Build();
        app.Run(ctx => ctx.Response.WriteAsync(ctx.Request.Path == "/api/v1/namespaces/team/pods/web"
            ? """{"metadata":{"name":"web"}}"""
            : $"{ctx.Request.Path} {ctx.Request.Headers.Authorization}"));
        await app.StartAsync();
        return app;
    }

    private string PluginConfig(string server, string responseFile) => Write("plugin.yaml", $$"""
        current-context: main
        contexts: [{name: main, context: {cluster: local, user: tester} }]
        clusters: [{name: local, cluster: {server: "{{server}}", insecure-skip-tls-verify: true} }]
        users:
        - name: tester
          user:
            exec:
              command: /bin/cat
              args: ["{{responseFile}}"]
              apiVersion: client.authentication.k8s.io/v1
              interactiveMode: Never
        """);

    [Fact]
    public async Task ExecCredentials_RefreshExpiredTokenThenReuseFreshToken()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var server = await StartServerAsync();
        var response = Write("exec.json", """{"status":{"token":"old","expirationTimestamp":"2000-01-01T00:00:00Z"}}""");
        var config = KubeConfigLoader.Load(PluginConfig(server.Urls.Single(), response), _home);
        using var transport = new KubeHttpTransport(config);
        Assert.Equal("/version Bearer old", await GetVersionAsync(transport));
        Write("exec.json", """{"status":{"token":"fresh","expirationTimestamp":"2099-01-01T00:00:00Z"}}""");
        Assert.Equal("/version Bearer fresh", await GetVersionAsync(transport));
        File.Delete(response);
        Assert.Equal("/version Bearer fresh", await GetVersionAsync(transport));
    }

    [Fact]
    public async Task ExecCredentials_ProvideClientIdentityForMutualTls()
    {
        if (OperatingSystem.IsWindows()) return;
        using var root = CreateCertificate("root", isCa: true);
        using var serverCert = CreateCertificate("server", issuer: root);
        using var clientCert = CreateCertificate("client", issuer: root);
        using var key = clientCert.GetECDsaPrivateKey()!;
        await using var server = await StartServerAsync(serverCert, clientCert);
        var result = new System.Text.Json.Nodes.JsonObject
        {
            ["status"] = new System.Text.Json.Nodes.JsonObject
            {
                ["clientCertificateData"] = clientCert.ExportCertificatePem(),
                ["clientKeyData"] = key.ExportPkcs8PrivateKeyPem()
            }
        };
        var path = PluginConfig(server.Urls.Single(), Write("cert.json", result.ToJsonString()));
        using var transport = new KubeHttpTransport(KubeConfigLoader.Load(path, _home));
        Assert.Equal("/version ", await GetVersionAsync(transport));
    }

    [Fact]
    public async Task ExplicitKubeconfig_UsesProxySniAndTokenFileEvenWithStaticToken()
    {
        var path = Write("config", """
            current-context: main
            contexts: [{name: main, context: {cluster: local, user: tester} }]
            clusters:
            - name: local
              cluster:
                server: https://example.invalid
                proxy-url: http://localhost:8888
                tls-server-name: alternative.invalid
            users: [{name: tester, user: {token: static, tokenFile: live} }]
            """);
        Write("live", "rotating");
        var previous = Environment.GetEnvironmentVariable("KUBECONFIG");
        KubernetesClientConfiguration config;
        try
        {
            Environment.SetEnvironmentVariable("KUBECONFIG", path);
            config = Ctrl.GetConfig();
        }
        finally { Environment.SetEnvironmentVariable("KUBECONFIG", previous); }
        Assert.Equal("rotating", (await config.TokenProvider.GetAuthenticationHeaderAsync(default)).Parameter);
        config.FirstMessageHandlerSetup += handler =>
        {
            Assert.Equal("alternative.invalid", handler.SslOptions.TargetHost);
            Assert.Equal(new Uri("http://localhost:8888"), Assert.IsType<WebProxy>(handler.Proxy).Address);
        };
        using var transport = new KubeHttpTransport(config);
        var legacy = File.ReadAllText(path).Replace("token: static, tokenFile: live", "auth-provider: {name: oidc}");
        Assert.Throws<NotSupportedException>(() => KubeConfigLoader.Load(Write("legacy", legacy), _home));
    }
}
