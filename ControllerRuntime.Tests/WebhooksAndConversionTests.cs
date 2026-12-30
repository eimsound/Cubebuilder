using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using ControllerRuntime.Builder;
using ControllerRuntime.Client;
using ControllerRuntime.Conversion;
using ControllerRuntime.Manager;
using ControllerRuntime.Webhook;
using KubeMachinery.Serialization;
using Xunit;

namespace ControllerRuntime.Tests;

public sealed class WebhooksAndConversionTests
{
    [Fact]
    public async Task DefaulterWebhookHandler_ComputesRfc6902JsonPatch_AndPreservesUnknownFields()
    {
        var handler = new DefaulterWebhookHandler<WidgetV1>(new WidgetDefaulter());

        var rawObj = JsonNode.Parse("""
            {
              "apiVersion": "apps.example.io/v1",
              "kind": "Widget",
              "metadata": { "name": "w1", "namespace": "default" },
              "spec": { "image": "nginx:1.25" },
              "customUnknown": "preserve-me"
            }
            """)!;

        var review = new V1AdmissionReview
        {
            Request = new V1AdmissionRequest
            {
                Uid = "req-1",
                Operation = "CREATE",
                Object = rawObj
            }
        };

        var result = await handler.HandleReviewAsync(review);
        Assert.NotNull(result.Response);
        Assert.True(result.Response.Allowed);
        Assert.Equal("req-1", result.Response.Uid);
        Assert.Equal("JSONPatch", result.Response.PatchType);
        Assert.False(string.IsNullOrEmpty(result.Response.Patch));

        var patchJson = Encoding.UTF8.GetString(Convert.FromBase64String(result.Response.Patch!));
        var patchOps = JsonNode.Parse(patchJson) as JsonArray;
        Assert.NotNull(patchOps);

        // Apply returned RFC 6902 patch back to rawObj and verify defaults + unknown field preservation
        var patched = JsonPatchHelper.ApplyJsonPatch(rawObj, patchOps!) as JsonObject;
        Assert.NotNull(patched);
        Assert.Equal(3, patched!["spec"]!["replicas"]!.GetValue<int>());
        Assert.Equal("standard", patched["spec"]!["tier"]!.GetValue<string>());
        Assert.Equal("preserve-me", patched["customUnknown"]!.GetValue<string>());

        // DELETE skips mutation
        var deleteReview = await handler.HandleReviewAsync(new V1AdmissionReview
        {
            Request = new V1AdmissionRequest { Uid = "req-del", Operation = "DELETE" }
        });
        Assert.True(deleteReview.Response!.Allowed);
        Assert.Null(deleteReview.Response.Patch);
    }

    [Fact]
    public async Task ValidatorWebhookHandler_ValidatesCreateUpdateDelete_WithWarningsAndDenials()
    {
        var handler = new ValidatorWebhookHandler<WidgetV1>(new WidgetValidator());

        // Allowed create with warning
        var createOk = await handler.HandleReviewAsync(new V1AdmissionReview
        {
            Request = new V1AdmissionRequest
            {
                Uid = "v-1",
                Operation = "CREATE",
                Object = JsonNode.Parse("""{"apiVersion":"apps.example.io/v1","kind":"Widget","metadata":{"name":"w"},"spec":{"replicas":2,"tier":"legacy"}}""")
            }
        });
        Assert.True(createOk.Response!.Allowed);
        Assert.NotNull(createOk.Response.Warnings);
        Assert.Contains("deprecated", createOk.Response.Warnings![0]);

        // Denied create
        var createDenied = await handler.HandleReviewAsync(new V1AdmissionReview
        {
            Request = new V1AdmissionRequest
            {
                Uid = "v-2",
                Operation = "CREATE",
                Object = JsonNode.Parse("""{"apiVersion":"apps.example.io/v1","kind":"Widget","metadata":{"name":"w"},"spec":{"replicas":-1}}""")
            }
        });
        Assert.False(createDenied.Response!.Allowed);
        Assert.Contains("non-negative", createDenied.Response.Status!.Message);

        // Denied update
        var updateDenied = await handler.HandleReviewAsync(new V1AdmissionReview
        {
            Request = new V1AdmissionRequest
            {
                Uid = "v-3",
                Operation = "UPDATE",
                OldObject = JsonNode.Parse("""{"apiVersion":"apps.example.io/v1","kind":"Widget","metadata":{"name":"w"},"spec":{"replicas":1}}"""),
                Object = JsonNode.Parse("""{"apiVersion":"apps.example.io/v1","kind":"Widget","metadata":{"name":"w"},"spec":{"replicas":200}}""")
            }
        });
        Assert.False(updateDenied.Response!.Allowed);
        Assert.Contains("100", updateDenied.Response.Status!.Message);

        // Denied delete
        var deleteDenied = await handler.HandleReviewAsync(new V1AdmissionReview
        {
            Request = new V1AdmissionRequest
            {
                Uid = "v-4",
                Operation = "DELETE",
                OldObject = JsonNode.Parse("""{"apiVersion":"apps.example.io/v1","kind":"Widget","metadata":{"name":"w","annotations":{"protect-delete":"true"}},"spec":{"replicas":1}}""")
            }
        });
        Assert.False(deleteDenied.Response!.Allowed);
        Assert.Contains("protected", deleteDenied.Response.Status!.Message);
    }

    [Fact]
    public void ConversionWebhookHandler_ConvertsSpokeToHubAndHubToSpoke()
    {
        var scheme = TestSchemeFactory.Create();
        var handler = new ConversionWebhookHandler(scheme);

        // Spoke (v1alpha1) -> Hub (v1)
        var alphaObj = (JsonObject)JsonNode.Parse("""
            {
              "apiVersion": "apps.example.io/v1alpha1",
              "kind": "Widget",
              "metadata": { "name": "conv-1", "namespace": "default" },
              "spec": { "containerImage": "busybox:1", "count": 4 }
            }
            """)!;

        var toHubReview = handler.HandleReview(new ConversionReview
        {
            Request = new ConversionRequest
            {
                Uid = "conv-uid-1",
                DesiredApiVersion = "apps.example.io/v1",
                Objects = [alphaObj]
            }
        });

        Assert.Equal("Success", toHubReview.Response!.Result.Status);
        var hubObj = toHubReview.Response.ConvertedObjects![0];
        Assert.Equal("apps.example.io/v1", hubObj["apiVersion"]!.GetValue<string>());
        Assert.Equal("busybox:1", hubObj["spec"]!["image"]!.GetValue<string>());
        Assert.Equal(4, hubObj["spec"]!["replicas"]!.GetValue<int>());

        // Hub (v1) -> Spoke (v1alpha1)
        var toSpokeReview = handler.HandleReview(new ConversionReview
        {
            Request = new ConversionRequest
            {
                Uid = "conv-uid-2",
                DesiredApiVersion = "apps.example.io/v1alpha1",
                Objects = [hubObj]
            }
        });

        Assert.Equal("Success", toSpokeReview.Response!.Result.Status);
        var spokeObj = toSpokeReview.Response.ConvertedObjects![0];
        Assert.Equal("apps.example.io/v1alpha1", spokeObj["apiVersion"]!.GetValue<string>());
        Assert.Equal("busybox:1", spokeObj["spec"]!["containerImage"]!.GetValue<string>());
        Assert.Equal(4, spokeObj["spec"]!["count"]!.GetValue<int>());
    }

    [Fact]
    public async Task LiveKestrelWebhookServer_ServesMutateValidateAndConvertEndpoints()
    {
        var scheme = TestSchemeFactory.Create();
        var fakeClient = InMemoryFakeClient.Builder().WithScheme(scheme).Build();
        var webhookServer = new KestrelWebhookServer(new WebhookServerOptions
        {
            Host = "127.0.0.1",
            Port = 0,
            EnableTls = false
        });

        await using var manager = Ctrl.NewManager(options: new ManagerOptions
        {
            Scheme = scheme,
            Client = fakeClient,
            WebhookServer = webhookServer
        });

        Ctrl.NewWebhookManagedBy(manager)
            .For<WidgetV1>()
            .WithDefaulter(new WidgetDefaulter())
            .WithValidator(new WidgetValidator())
            .Complete();

        Assert.True(webhookServer.IsRegistered("/mutate-apps-example-io-v1-widget"));
        Assert.True(webhookServer.IsRegistered("/validate-apps-example-io-v1-widget"));
        Assert.True(webhookServer.IsRegistered("/convert"));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serverTask = webhookServer.StartAsync(cts.Token);
        await webhookServer.Started.WaitAsync(cts.Token);

        using var http = new HttpClient { BaseAddress = new Uri(webhookServer.BaseUrl) };

        // 1. Live HTTP POST to mutating webhook
        var mutateReq = new V1AdmissionReview
        {
            Request = new V1AdmissionRequest
            {
                Uid = "http-mut-1",
                Operation = "CREATE",
                Object = JsonNode.Parse("""{"apiVersion":"apps.example.io/v1","kind":"Widget","metadata":{"name":"w1"},"spec":{"image":"nginx"}}""")
            }
        };
        using var mutateResp = await http.PostAsync(
            "/mutate-apps-example-io-v1-widget",
            new StringContent(KubeJsonSerializer.Serialize(mutateReq), Encoding.UTF8, "application/json"),
            cts.Token);
        Assert.Equal(HttpStatusCode.OK, mutateResp.StatusCode);
        var mutateBody = await mutateResp.Content.ReadAsStringAsync(cts.Token);
        var mutateReview = KubeJsonSerializer.Deserialize<V1AdmissionReview>(mutateBody);
        Assert.True(mutateReview!.Response!.Allowed);
        Assert.Equal("JSONPatch", mutateReview.Response.PatchType);

        // 2. Live HTTP POST to validating webhook (denied)
        var validateReq = new V1AdmissionReview
        {
            Request = new V1AdmissionRequest
            {
                Uid = "http-val-1",
                Operation = "CREATE",
                Object = JsonNode.Parse("""{"apiVersion":"apps.example.io/v1","kind":"Widget","metadata":{"name":"w1"},"spec":{"replicas":-5}}""")
            }
        };
        using var valResp = await http.PostAsync(
            "/validate-apps-example-io-v1-widget",
            new StringContent(KubeJsonSerializer.Serialize(validateReq), Encoding.UTF8, "application/json"),
            cts.Token);
        Assert.Equal(HttpStatusCode.OK, valResp.StatusCode);
        var valReview = KubeJsonSerializer.Deserialize<V1AdmissionReview>(await valResp.Content.ReadAsStringAsync(cts.Token));
        Assert.False(valReview!.Response!.Allowed);

        // 3. Live HTTP POST to conversion webhook
        var convReq = new ConversionReview
        {
            Request = new ConversionRequest
            {
                Uid = "http-conv-1",
                DesiredApiVersion = "apps.example.io/v1",
                Objects =
                [
                    (JsonObject)JsonNode.Parse("""{"apiVersion":"apps.example.io/v1alpha1","kind":"Widget","metadata":{"name":"w1"},"spec":{"containerImage":"redis","count":2}}""")!
                ]
            }
        };
        using var convResp = await http.PostAsync(
            "/convert",
            new StringContent(KubeJsonSerializer.Serialize(convReq), Encoding.UTF8, "application/json"),
            cts.Token);
        Assert.Equal(HttpStatusCode.OK, convResp.StatusCode);
        var convReview = KubeJsonSerializer.Deserialize<ConversionReview>(await convResp.Content.ReadAsStringAsync(cts.Token));
        Assert.Equal("Success", convReview!.Response!.Result.Status);
        Assert.Equal("redis", convReview.Response.ConvertedObjects![0]["spec"]!["image"]!.GetValue<string>());

        await cts.CancelAsync();
        await serverTask;
    }

    [Fact]
    public void CertWatcher_LoadsAndReloadsPemCertificates()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"certwatcher-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var certPath = Path.Combine(tempDir, "tls.crt");
            var keyPath = Path.Combine(tempDir, "tls.key");

            WriteSelfSignedPem("CN=cert-v1", certPath, keyPath);
            using var watcher = new CertWatcher(certPath, keyPath);
            watcher.Reload();
            var firstThumbprint = watcher.GetCertificate()!.Thumbprint;
            Assert.False(string.IsNullOrEmpty(firstThumbprint));

            var reloadedCount = 0;
            watcher.OnCertificateReloaded += _ => Interlocked.Increment(ref reloadedCount);

            WriteSelfSignedPem("CN=cert-v2", certPath, keyPath);
            watcher.Reload();
            var secondThumbprint = watcher.GetCertificate()!.Thumbprint;

            Assert.NotEqual(firstThumbprint, secondThumbprint);
            Assert.Equal(1, reloadedCount);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task DefaulterWebhookHandler_PreservesUnknownFieldsInsideModifiedArrays_AndPopulatesFailureStatus()
    {
        var handler = new DefaulterWebhookHandler<ArrayWidget>(new ArrayWidgetDefaulter());

        var rawObj = JsonNode.Parse("""
            {
              "apiVersion": "apps.example.io/v1",
              "kind": "ArrayWidget",
              "metadata": { "name": "aw-1", "namespace": "default" },
              "spec": {
                "containers": [
                  { "name": "app", "unknownExtra": "keep-inside-array", "nestedUnknown": { "k": 1 } }
                ]
              }
            }
            """)!;

        var result = await handler.HandleReviewAsync(new V1AdmissionReview
        {
            Request = new V1AdmissionRequest
            {
                Uid = "arr-1",
                Operation = "CREATE",
                Object = rawObj
            }
        });

        Assert.True(result.Response!.Allowed);
        Assert.Equal("JSONPatch", result.Response.PatchType);

        var patchJson = Encoding.UTF8.GetString(Convert.FromBase64String(result.Response.Patch!));
        var patchOps = JsonNode.Parse(patchJson) as JsonArray;
        var patched = JsonPatchHelper.ApplyJsonPatch(rawObj, patchOps!) as JsonObject;
        Assert.NotNull(patched);

        var container0 = patched!["spec"]!["containers"]![0] as JsonObject;
        Assert.NotNull(container0);
        Assert.Equal("nginx:1.27", container0!["image"]!.GetValue<string>());
        Assert.Equal("keep-inside-array", container0["unknownExtra"]!.GetValue<string>());
        Assert.Equal(1, container0["nestedUnknown"]!["k"]!.GetValue<int>());

        // Error response must set Status="Failure" and Reason
        var errResult = await handler.HandleReviewAsync(new V1AdmissionReview
        {
            Request = new V1AdmissionRequest { Uid = "arr-err", Operation = "CREATE", Object = null }
        });
        Assert.False(errResult.Response!.Allowed);
        Assert.Equal("Failure", errResult.Response.Status!.Status);
        Assert.Equal("BadRequest", errResult.Response.Status.Reason);
    }

    [Fact]
    public async Task ValidatorWebhookHandler_UserFormatExceptionReturns403Forbidden_Not400BadRequest()
    {
        var handler = new ValidatorWebhookHandler<WidgetV1>(new ThrowingFormatValidator());

        var review = await handler.HandleReviewAsync(new V1AdmissionReview
        {
            Request = new V1AdmissionRequest
            {
                Uid = "fmt-1",
                Operation = "CREATE",
                Object = JsonNode.Parse("""{"apiVersion":"apps.example.io/v1","kind":"Widget","metadata":{"name":"w1"},"spec":{"image":"bad"}}""")
            }
        });

        Assert.False(review.Response!.Allowed);
        Assert.Equal(403, review.Response.Status!.Code);
        Assert.Equal("Forbidden", review.Response.Status.Reason);
        Assert.Equal("Failure", review.Response.Status.Status);
        Assert.Contains("invalid image format", review.Response.Status.Message);
    }

    [Fact]
    public void ConversionWebhookHandler_HandlesNullObjects_RejectsCrossGroup_AndRejectsAmbiguousMultipleHubs()
    {
        var scheme = TestSchemeFactory.Create();
        var handler = new ConversionWebhookHandler(scheme);

        // 1. objects: null returns clean Failure response (no NullReferenceException)
        var nullObjReview = handler.HandleReview(new ConversionReview
        {
            Request = new ConversionRequest
            {
                Uid = "null-objs",
                DesiredApiVersion = "apps.example.io/v1",
                Objects = null
            }
        });
        Assert.Equal("Failure", nullObjReview.Response!.Result.Status);
        Assert.Contains("objects", nullObjReview.Response.Result.Message, StringComparison.OrdinalIgnoreCase);

        // 2. Cross-group conversion is rejected
        var crossGroupReview = handler.HandleReview(new ConversionReview
        {
            Request = new ConversionRequest
            {
                Uid = "cross-group",
                DesiredApiVersion = "other.example.io/v1",
                Objects =
                [
                    (JsonObject)JsonNode.Parse("""{"apiVersion":"apps.example.io/v1alpha1","kind":"Widget","metadata":{"name":"w1"}}""")!
                ]
            }
        });
        Assert.Equal("Failure", crossGroupReview.Response!.Result.Status);
        Assert.Contains("Cross-group", crossGroupReview.Response.Result.Message);

        // 3. Ambiguous multiple IHub registrations rejected cleanly
        var ambiguousScheme = TestSchemeFactory.Create();
        ambiguousScheme.AddKnownType<WidgetV2Hub>(new KubeMachinery.Schema.GroupVersionKind("apps.example.io", "v2", "Widget"), "widgets");
        var ambiguousHandler = new ConversionWebhookHandler(ambiguousScheme);
        var ambiguousReview = ambiguousHandler.HandleReview(new ConversionReview
        {
            Request = new ConversionRequest
            {
                Uid = "ambiguous",
                DesiredApiVersion = "apps.example.io/v1",
                Objects =
                [
                    (JsonObject)JsonNode.Parse("""{"apiVersion":"apps.example.io/v1alpha1","kind":"Widget","metadata":{"name":"w1"}}""")!
                ]
            }
        });
        Assert.Equal("Failure", ambiguousReview.Response!.Result.Status);
        Assert.Contains("Ambiguous", ambiguousReview.Response.Result.Message);
    }

    [Fact]
    public async Task WebhookHandlers_RejectOversizedRequestBodiesWith413()
    {
        var defaulterHandler = new DefaulterWebhookHandler<WidgetV1>(new WidgetDefaulter());
        var oversizedAdmission = new byte[(7 * 1024 * 1024) + 1024];
        Array.Fill(oversizedAdmission, (byte)' ');

        var ctx1 = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        ctx1.Request.ContentType = "application/json";
        ctx1.Request.Body = new MemoryStream(oversizedAdmission);
        ctx1.Response.Body = new MemoryStream();
        await defaulterHandler.HandleAsync(ctx1);
        Assert.Equal(413, ctx1.Response.StatusCode);

        var conversionHandler = new ConversionWebhookHandler(TestSchemeFactory.Create());
        var oversizedConversion = new byte[(4 * 1024 * 1024) + 1024];
        Array.Fill(oversizedConversion, (byte)' ');

        var ctx2 = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        ctx2.Request.ContentType = "application/json";
        ctx2.Request.Body = new MemoryStream(oversizedConversion);
        ctx2.Response.Body = new MemoryStream();
        await conversionHandler.HandleAsync(ctx2);
        Assert.Equal(413, ctx2.Response.StatusCode);
    }

    [Fact]
    public void CertWatcher_DoesNotDisposePreviousCertDuringReload_UntilWatcherDisposed()
    {
        var tempDir1 = Path.Combine(Path.GetTempPath(), $"cw-cert-{Guid.NewGuid():N}");
        var tempDir2 = Path.Combine(Path.GetTempPath(), $"cw-key-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir1);
        Directory.CreateDirectory(tempDir2);
        try
        {
            var certPath = Path.Combine(tempDir1, "tls.crt");
            var keyPath = Path.Combine(tempDir2, "tls.key");

            WriteSelfSignedPem("CN=cert-v1", certPath, keyPath);
            X509Certificate2 oldCert;
            X509Certificate2 newCert;

            using (var watcher = new CertWatcher(certPath, keyPath))
            {
                watcher.Reload();
                oldCert = watcher.GetCertificate()!;
                var reloads = 0;
                watcher.OnCertificateReloaded += _ => Interlocked.Increment(ref reloads);
                Parallel.For(0, 8, _ => watcher.Reload());
                Assert.Equal(0, reloads);
                Assert.Same(oldCert, watcher.GetCertificate());

                WriteSelfSignedPem("CN=cert-v2", certPath, keyPath);
                watcher.Reload();
                newCert = watcher.GetCertificate()!;

                Assert.NotEqual(oldCert.Thumbprint, newCert.Thumbprint);
                // Old cert MUST still be usable (not prematurely disposed) for in-flight Kestrel TLS handshakes!
                Assert.Contains("CN=cert-v1", oldCert.Subject);
                using var rsa = oldCert.GetRSAPrivateKey();
                Assert.NotNull(rsa);
            }

            // After CertWatcher.Dispose(), retired certificates ARE disposed cleanly
            Assert.Throws<CryptographicException>(() => oldCert.Subject);
        }
        finally
        {
            Directory.Delete(tempDir1, recursive: true);
            Directory.Delete(tempDir2, recursive: true);
        }
    }

    internal sealed class ArrayWidget : KubeMachinery.Schema.CustomResource<ArrayWidgetSpec, WidgetStatus>
    {
        public ArrayWidget()
        {
            ApiVersion = "apps.example.io/v1";
            Kind = "ArrayWidget";
        }
    }

    internal sealed class ArrayWidgetSpec
    {
        [System.Text.Json.Serialization.JsonPropertyName("containers")]
        public List<ArrayContainerSpec>? Containers { get; set; }
    }

    internal sealed class ArrayContainerSpec
    {
        [System.Text.Json.Serialization.JsonPropertyName("name")]
        public string? Name { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("image")]
        public string? Image { get; set; }
    }

    private sealed class ArrayWidgetDefaulter : ICustomDefaulter<ArrayWidget>
    {
        public Task DefaultAsync(ArrayWidget obj, CancellationToken cancellationToken = default)
        {
            if (obj.Spec.Containers is { Count: > 0 })
            {
                obj.Spec.Containers[0].Image ??= "nginx:1.27";
            }

            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingFormatValidator : ICustomValidator<WidgetV1>
    {
        public Task<IReadOnlyList<string>?> ValidateCreateAsync(WidgetV1 obj, CancellationToken cancellationToken = default) =>
            throw new FormatException("invalid image format");
        public Task<IReadOnlyList<string>?> ValidateUpdateAsync(WidgetV1 oldObj, WidgetV1 newObj, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>?>(null);
        public Task<IReadOnlyList<string>?> ValidateDeleteAsync(WidgetV1 obj, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>?>(null);
    }

    internal sealed class WidgetV2Hub : KubeMachinery.Schema.CustomResource<WidgetSpec, WidgetStatus>, IHub
    {
        public WidgetV2Hub()
        {
            ApiVersion = "apps.example.io/v2";
            Kind = "Widget";
        }

        public void Hub() { }
    }

    private static void WriteSelfSignedPem(string subject, string certPath, string keyPath)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        File.WriteAllText(certPath, cert.ExportCertificatePem());
        File.WriteAllText(keyPath, rsa.ExportPkcs8PrivateKeyPem());
    }

    private sealed class Reorder : ICustomDefaulter<ArrayWidget>
    {
        public V1AdmissionRequest? Seen { get; private set; }

        public async Task DefaultAsync(ArrayWidget obj, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            Seen = AdmissionContext.Current;
            var containers = obj.Spec.Containers!;
            containers.Reverse();
            containers[0].Image = "v2";
            containers.Insert(0, new() { Name = "new" });
        }
    }

    private sealed class CheckContext : ICustomValidator<WidgetV1>
    {
        public V1AdmissionRequest? Seen { get; private set; }
        public Task<IReadOnlyList<string>?> ValidateCreateAsync(WidgetV1 obj, CancellationToken cancellationToken = default)
        {
            Seen = AdmissionContext.Current;
            return Task.FromResult<IReadOnlyList<string>?>(null);
        }
        public Task<IReadOnlyList<string>?> ValidateUpdateAsync(WidgetV1 oldObj, WidgetV1 newObj, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<string>?> ValidateDeleteAsync(WidgetV1 obj, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task Admission_ContextIsScopedAndUnknownFieldsMoveWithTheirElement()
    {
        var raw = JsonNode.Parse("""
            {"spec":{"containers":[{"name":"a","extension":"A"},{"name":"b","extension":"B"}]}}
            """)!;
        var request = new V1AdmissionRequest { Uid = "1", Operation = "CREATE", Object = raw, DryRun = true, SubResource = "scale" };
        var review = new V1AdmissionReview { Request = request };
        var reorder = new Reorder();
        var mutation = new DefaulterWebhookHandler<ArrayWidget>(reorder);
        var response = (await mutation.HandleReviewAsync(review)).Response!;
        Assert.Same(request, reorder.Seen);
        Assert.Null(AdmissionContext.Current);
        var ops = JsonNode.Parse(Convert.FromBase64String(response.Patch!))!.AsArray();
        var items = JsonPatchHelper.ApplyJsonPatch(raw, ops)!["spec"]!["containers"]!;
        Assert.Null(items[0]!["extension"]);
        Assert.Equal("B", items[1]!["extension"]!.ToString());
        Assert.Equal("A", items[2]!["extension"]!.ToString());
        var check = new CheckContext();
        var validator = new ValidatorWebhookHandler<WidgetV1>(check);
        Assert.True((await validator.HandleReviewAsync(review)).Response!.Allowed);
        Assert.Same(request, check.Seen);
        Assert.Null(AdmissionContext.Current);
        foreach (var invalid in new[] { new V1AdmissionRequest { Uid = "1" }, new V1AdmissionRequest { Operation = "DELETE" } })
        {
            review.Request = invalid;
            Assert.Equal(400, (await mutation.HandleReviewAsync(review)).Response!.Status!.Code);
            Assert.Equal(400, (await validator.HandleReviewAsync(review)).Response!.Status!.Code);
        }
    }

    [Fact]
    public async Task Webhook_RejectsReservedPathsAndUnknownBindHosts()
    {
        await using var manager = Ctrl.NewManager(options: new() { Client = new InMemoryFakeClient() });
        var builder = new WebhookBuilder<WidgetV1>(manager);
        Assert.Throws<ArgumentException>(() => builder.WithDefaulterCustomPath("/convert"));
        Assert.Throws<ArgumentException>(() => builder.WithValidatorCustomPath("/convert"));
        Assert.Equal("/validate--v1-pod", WebhookBuilder<WidgetV1>.GenerateValidatePath(new("core", "v1", "Pod")));
        await using var server = new KestrelWebhookServer(new() { Host = "invalid.invalid", Port = 0, EnableTls = false });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAsync<FormatException>(() => server.StartAsync(timeout.Token));
    }

    internal sealed class MetadataSpoke : KubeMachinery.Schema.CustomResource<WidgetSpec, WidgetStatus>, Conversion.IConvertible
    {
        public void ConvertTo(IHub dst)
        {
            if (Spec.Image == "forge")
            {
                dst.Metadata = Metadata;
                dst.Metadata.Uid = "forged";
            }
        }

        public void ConvertFrom(IHub src) => throw new NotSupportedException();
    }

    [Fact]
    public void Conversion_RejectsUnknownSameVersionAndUidMutationAndRecoversMissingMetadata()
    {
        var scheme = TestSchemeFactory.Create();
        scheme.AddKnownType<MetadataSpoke>(new KubeMachinery.Schema.GroupVersionKind("apps.example.io", "v0", "Widget"));
        var handler = new ConversionWebhookHandler(scheme);
        var raw = JsonNode.Parse("""
            {"apiVersion":"apps.example.io/v0","kind":"Widget","spec":{},
             "metadata":{"name":"example","namespace":"ns","resourceVersion":"5","uid":"original",
             "annotations":{"a":"b"},"labels":{"l":"v"},"finalizers":["hold"]}}
            """)!.AsObject();
        ConversionResponse ConvertObject(string version) => handler.HandleReview(new()
        {
            Request = new() { Uid = "conv", DesiredApiVersion = version, Objects = [raw] }
        }).Response!;
        var converted = ConvertObject("apps.example.io/v1");
        Assert.Equal("Success", converted.Result.Status);
        Assert.True(JsonNode.DeepEquals(raw["metadata"], converted.ConvertedObjects![0]["metadata"]));
        raw["spec"]!["image"] = "forge";
        Assert.Equal("Failure", ConvertObject("apps.example.io/v1").Result.Status);
        raw["kind"] = "Unknown";
        Assert.Equal("Failure", ConvertObject("apps.example.io/v0").Result.Status);
    }

    internal sealed class AnnotatingSpoke : KubeMachinery.Schema.CustomResource<WidgetSpec, WidgetStatus>, Conversion.IConvertible
    {
        public void ConvertTo(IHub dst)
        {
            var hub = (WidgetV1)dst;
            hub.Metadata = KubeMachinery.Meta.KubeDeepCopyHelper.DeepCopy(Metadata);
            hub.Metadata.Annotations ??= new Dictionary<string, string>();
            hub.Metadata.Annotations.Remove("staging-to-delete");
            hub.Metadata.Annotations["conversion.example.io/preserved"] = "yes";
            hub.Metadata.Labels ??= new Dictionary<string, string>();
            hub.Metadata.Labels["converted"] = "true";
        }

        public void ConvertFrom(IHub src) => throw new NotSupportedException();
    }

    [Fact]
    public void Conversion_PreservesConverterAddedAndRemovedAnnotationsWhenUidOrNameIsEmpty()
    {
        var scheme = TestSchemeFactory.Create();
        scheme.AddKnownType<AnnotatingSpoke>(new KubeMachinery.Schema.GroupVersionKind("apps.example.io", "v0", "Widget"));
        var handler = new ConversionWebhookHandler(scheme);
        var raw = JsonNode.Parse("""
            {"apiVersion":"apps.example.io/v0","kind":"Widget","spec":{},
             "metadata":{"generateName":"widget-","namespace":"ns","annotations":{"orig":"1","staging-to-delete":"temp"}}}
            """)!.AsObject();
        var response = handler.HandleReview(new()
        {
            Request = new() { Uid = "conv-pre", DesiredApiVersion = "apps.example.io/v1", Objects = [raw] }
        }).Response!;
        Assert.Equal("Success", response.Result.Status);
        var meta = response.ConvertedObjects![0]["metadata"]!.AsObject();
        Assert.Equal("widget-", meta["generateName"]!.GetValue<string>());
        Assert.Equal("1", meta["annotations"]!["orig"]!.GetValue<string>());
        Assert.Null(meta["annotations"]!["staging-to-delete"]);
        Assert.Equal("yes", meta["annotations"]!["conversion.example.io/preserved"]!.GetValue<string>());
        Assert.Equal("true", meta["labels"]!["converted"]!.GetValue<string>());
    }
}
