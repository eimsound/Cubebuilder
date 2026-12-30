using System.Text;
using k8s;
using k8s.Models;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using Xunit;

namespace KubeMachinery.Tests;

public sealed class CodecFactoryAndNegotiationTests
{
    private static readonly GroupVersion V1 = new("widgets.example.io", "v1");
    private static readonly GroupVersion V2 = new("widgets.example.io", "v2");

    public CodecFactoryAndNegotiationTests()
    {
        KubeJsonSerializer.RegisterTypeInfoResolver(W5TestJsonContext.Default);
    }

    private static Scheme CreateTestScheme()
    {
        var scheme = Scheme.CreateDefault();
        scheme.AddKnownType<WidgetV1>(V1.WithKind("Widget"));
        scheme.AddKnownType<WidgetV2>(V2.WithKind("Widget"));
        scheme.AddKnownType<NestedHolderWidget>(V1.WithKind("NestedHolder"));

        scheme.AddTypeDefaultingFunc<WidgetV1>(w =>
        {
            if (w.Spec.Replicas == 0) w.Spec.Replicas = 3;
            w.Spec.Image ??= "default-image:v1";
        });

        scheme.AddConversionFunc<WidgetV1, WidgetV2>((s, d, _) =>
        {
            d.Metadata = KubeMachinery.Meta.KubeDeepCopyHelper.DeepCopy(s.Metadata);
            d.Spec.Scale = s.Spec.Replicas;
            d.Spec.ContainerImage = s.Spec.Image;
        });

        scheme.AddConversionFunc<WidgetV2, WidgetV1>((s, d, _) =>
        {
            d.Metadata = KubeMachinery.Meta.KubeDeepCopyHelper.DeepCopy(s.Metadata);
            d.Spec.Replicas = s.Spec.Scale;
            d.Spec.Image = s.Spec.ContainerImage;
        });

        return scheme;
    }

    [Fact]
    public async Task ProtobufSupportsUniversalDecodingAndLengthDelimitedRawMessages()
    {
        var factory = new CodecFactory(Scheme.CreateDefault());
        Assert.True(factory.TryGetSerializer(KubeMediaTypes.Protobuf, out var info));
        Assert.False(info.EncodesAsText);
        Assert.Same(info.Serializer, info.StrictSerializer);
        var map = new V1ConfigMap { Metadata = new() { Name = "one" } };
        var bytes = info.Serializer.EncodeToBytes(map);
        Assert.True(KubeProtobufSerializer.RecognizesData(bytes));
        var decoded = factory.UniversalDeserializer().Decode(bytes);
        var gvk = new GroupVersionKind("", "v1", "ConfigMap");
        Assert.Equal(gvk, decoded.ActualGvk);
        Assert.Equal("one", Assert.IsType<V1ConfigMap>(decoded.Object).Metadata.Name);
        Assert.IsType<V1PodList>(factory.UniversalDeserializer().Decode(ProtobufFixtures.PodListPb).Object);

        var (_, raw, framer) = factory.CreateClientNegotiator().GetStreamDecoder(KubeMediaTypes.Protobuf + ";stream=watch");
        using var stream = new MemoryStream();
        using var writer = framer.CreateFrameWriter(stream, leaveOpen: true);
        await writer.WriteFrameAsync(raw.EncodeToBytes(map));
        stream.Position = 0;
        using var reader = framer.CreateFrameReader(stream);
        var frame = Assert.IsType<byte[]>(await reader.ReadFrameAsync());
        Assert.False(KubeProtobufSerializer.RecognizesData(frame));
        Assert.Equal("one", raw.Decode<V1ConfigMap>(frame, gvk).Metadata.Name);
        Assert.Null(await reader.ReadFrameAsync());
    }

    [Fact]
    public void UniversalDeserializerDecodesJsonYamlAndCborWithoutDefaultingOrConversion()
    {
        var scheme = CreateTestScheme();
        var codecs = new CodecFactory(scheme);
        var deserializer = codecs.UniversalDeserializer();

        var json = """{"apiVersion":"widgets.example.io/v1","kind":"Widget","metadata":{"name":"j1"},"spec":{}}""";
        var yaml = "apiVersion: widgets.example.io/v1\nkind: Widget\nmetadata:\n  name: y1\nspec: {}\n";

        var cborInfo = codecs.SupportedMediaTypes.Single(s => s.MediaType == KubeMediaTypes.Cbor);
        var cborBytes = cborInfo.Serializer.EncodeToBytes(new WidgetV1
        {
            ApiVersion = "widgets.example.io/v1",
            Kind = "Widget",
            Metadata = new V1ObjectMeta { Name = "c1" },
            Spec = new WidgetSpecV1()
        });

        foreach (var (payload, expectedName) in new[]
        {
            (Encoding.UTF8.GetBytes(json), "j1"),
            (Encoding.UTF8.GetBytes(yaml), "y1"),
            (cborBytes, "c1")
        })
        {
            var decoded = deserializer.Decode(payload);
            var widget = Assert.IsType<WidgetV1>(decoded.Object);
            Assert.Equal(V1.WithKind("Widget"), decoded.ActualGvk);
            Assert.Equal("widgets.example.io/v1", widget.ApiVersion);
            Assert.Equal("Widget", widget.Kind);
            Assert.Equal(expectedName, widget.Metadata.Name);
            // UniversalDeserializer MUST NOT run defaulting.
            Assert.Equal(0, widget.Spec.Replicas);
            Assert.Null(widget.Spec.Image);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnspecifiedDecodeVersionRequiresInternalRegistrationAndDefaultsBeforeConversion(bool universal)
    {
        var scheme = CreateTestScheme();
        var codecs = new CodecFactory(scheme);
        var decoder = universal
            ? codecs.UniversalDecoder()
            : codecs.CodecForVersions(null, codecs.UniversalDeserializer(), null, null);
        const string json = """{"apiVersion":"widgets.example.io/v1","kind":"Widget","spec":{}}""";
        var internalGvk = new GroupVersionKind(V1.Group, GroupVersion.InternalVersion, "Widget");

        var error = Assert.Throws<SchemeNotRegisteredException>(() => decoder.Decode(json));
        Assert.Equal(internalGvk, error.Gvk);

        scheme.AddKnownType<WidgetInternal>(internalGvk);
        scheme.AddConversionFunc<WidgetV1, WidgetInternal>((source, target, _) =>
        {
            target.ApiVersion = source.ApiVersion;
            target.Kind = source.Kind;
            target.Spec.Scale = source.Spec.Replicas;
        });

        var result = decoder.Decode(json);
        var widget = Assert.IsType<WidgetInternal>(result.Object);
        Assert.Equal(3, widget.Spec.Scale);
        Assert.Equal(string.Empty, widget.ApiVersion);
        Assert.Equal(string.Empty, widget.Kind);
        Assert.Equal(V1.WithKind("Widget"), result.ActualGvk);
    }

    [Fact]
    public void UniversalDecoderAppliesDefaultsAndConvertsToRequestedVersions()
    {
        var scheme = CreateTestScheme();
        var codecs = new CodecFactory(scheme);
        var json = """{"apiVersion":"widgets.example.io/v1","kind":"Widget","metadata":{"name":"w-def"},"spec":{}}"""u8;

        var v1Widget = codecs.UniversalDecoder(V1).Decode<WidgetV1>(json);
        Assert.Equal(3, v1Widget.Spec.Replicas);
        Assert.Equal("default-image:v1", v1Widget.Spec.Image);

        var podJson = """{"apiVersion":"v1","kind":"Pod","metadata":{"name":"web"}}"""u8;
        var pod = codecs.UniversalDecoder(new GroupVersion("", "v1")).Decode<V1Pod>(podJson);
        Assert.Equal("web", pod.Metadata.Name);

        // Requested v2: defaults v1 first, then converts v1 -> v2.
        var toV2Decoder = codecs.UniversalDecoder(V2);
        var v2Result = toV2Decoder.Decode(json);
        var v2Widget = Assert.IsType<WidgetV2>(v2Result.Object);
        Assert.Equal(V1.WithKind("Widget"), v2Result.ActualGvk);
        Assert.Equal("widgets.example.io/v2", v2Widget.ApiVersion);
        Assert.Equal("Widget", v2Widget.Kind);
        Assert.Equal(3, v2Widget.Spec.Scale);
        Assert.Equal("default-image:v1", v2Widget.Spec.ContainerImage);

        // DecodeInto converts into caller-supplied target instance.
        var intoV2 = new WidgetV2();
        codecs.UniversalDecoder().DecodeInto(json, intoV2);
        Assert.Equal("w-def", intoV2.Metadata.Name);
        Assert.Equal(3, intoV2.Spec.Scale);
    }

    [Fact]
    public void EncoderForVersionConvertsWithoutMutatingSourceAndWithoutConversionSkipsConversion()
    {
        var scheme = CreateTestScheme();
        var codecs = new CodecFactory(scheme);
        Assert.True(codecs.TryGetSerializer(KubeMediaTypes.Json, out var jsonInfo));

        var src = new WidgetV1
        {
            Metadata = new V1ObjectMeta { Name = "enc-1" },
            Spec = new WidgetSpecV1 { Replicas = 7, Image = "busybox" }
        };

        var toV2Encoder = codecs.EncoderForVersion(jsonInfo.Serializer, V2);
        var encodedJson = toV2Encoder.EncodeToString(src);
        Assert.Contains("\"apiVersion\":\"widgets.example.io/v2\"", encodedJson);
        Assert.Contains("\"kind\":\"Widget\"", encodedJson);
        Assert.Contains("\"scale\":7", encodedJson);
        Assert.Contains("\"containerImage\":\"busybox\"", encodedJson);
        // Source object's ApiVersion/Kind are restored after encode.
        Assert.Equal(string.Empty, src.ApiVersion);
        Assert.Equal(string.Empty, src.Kind);

        // Unsuitable encode version fails cleanly.
        var badEncoder = codecs.EncoderForVersion(jsonInfo.Serializer, new GroupVersion("other.io", "v1"));
        Assert.Throws<SchemeNotRegisteredException>(() => badEncoder.EncodeToBytes(src));

        // WithoutConversion stamps registered GVK without converting even when passed an unrelated version.
        var direct = codecs.WithoutConversion();
        var ignoredGv = new GroupVersion("ignored.example.io", "v99");
        var directEncoder = direct.EncoderForVersion(jsonInfo.Serializer, ignoredGv);
        var directDecoder = direct.DecoderToVersion(jsonInfo.Serializer, ignoredGv);

        var directJson = directEncoder.EncodeToString(src);
        Assert.Contains("\"apiVersion\":\"widgets.example.io/v1\"", directJson);
        Assert.Contains("\"replicas\":7", directJson);
        Assert.Equal(string.Empty, src.ApiVersion);

        var directDecoded = Assert.IsType<WidgetV1>(directDecoder.Decode(directJson).Object);
        Assert.Equal(7, directDecoded.Spec.Replicas);
    }

    [Fact]
    public void WithoutConversionClearsTypeMetaButPreservesWireGvkEvenOnStrictErrors()
    {
        var codecs = new CodecFactory(CreateTestScheme(), options => options.Strict = true);
        var decoder = codecs.WithoutConversion().DecoderToVersion(codecs.UniversalDeserializer(), V2);
        var wireGvk = V1.WithKind("Widget");
        var json = """{"apiVersion":"widgets.example.io/v1","kind":"Widget","spec":{}}"""u8;
        var result = decoder.Decode(json);
        Assert.Equal(wireGvk, result.ActualGvk);
        var widget = Assert.IsType<WidgetV1>(result.Object);
        Assert.Equal(string.Empty, widget.ApiVersion);
        Assert.Equal(string.Empty, widget.Kind);
        Assert.Equal(0, widget.Spec.Replicas);

        var into = new UnstructuredObject();
        var dynamicResult = decoder.Decode(json, into: into);
        Assert.Same(into, dynamicResult.Object);
        Assert.Equal(wireGvk, dynamicResult.ActualGvk);
        Assert.Equal(string.Empty, into.ApiVersion);
        Assert.Equal(string.Empty, into.Kind);

        var error = Assert.Throws<StrictDecodingException>(() => decoder.Decode(
            """{"apiVersion":"widgets.example.io/v1","kind":"Widget","spec":{"bogus":true}}"""));
        Assert.Contains(error.Errors, e => e.Contains("spec.bogus"));
        Assert.Equal(wireGvk, error.ActualGvk);
        var partial = Assert.IsType<WidgetV1>(error.DecodedObject);
        Assert.Equal(string.Empty, partial.ApiVersion);
        Assert.Equal(string.Empty, partial.Kind);
        Assert.Equal(0, partial.Spec.Replicas);
    }

    [Fact]
    public void StrictDecodingReportsUnknownCaseMismatchAndDuplicateKeysWhileReturningDecodedObject()
    {
        var scheme = CreateTestScheme();
        var strictCodecs = new CodecFactory(scheme, o => o.Strict = true);
        var strictDecoder = strictCodecs.UniversalDecoder(V2);

        // Unknown field in JSON -> StrictDecodingException carries converted & defaulted DecodedObject.
        var jsonUnknown = """{"apiVersion":"widgets.example.io/v1","kind":"Widget","metadata":{"name":"s1"},"spec":{"bogus":123}}""";
        var ex = Assert.Throws<StrictDecodingException>(() => strictDecoder.Decode(jsonUnknown));
        Assert.Contains(ex.Errors, e => e.Contains("spec.bogus"));
        var decoded = Assert.IsType<WidgetV2>(ex.DecodedObject);
        Assert.Equal("s1", decoded.Metadata.Name);
        Assert.Equal(3, decoded.Spec.Scale); // Defaulted and converted!
        Assert.Equal(V1.WithKind("Widget"), ex.ActualGvk);

        // Duplicate key in JSON -> StrictDecodingException in strict mode, succeeds in lax mode.
        var jsonDup = """{"apiVersion":"widgets.example.io/v1","kind":"Widget","metadata":{"name":"first","name":"second"},"spec":{}}""";
        var dupEx = Assert.Throws<StrictDecodingException>(() => strictDecoder.Decode(jsonDup));
        Assert.Contains(dupEx.Errors, e => e.Contains("duplicate field") && e.Contains("metadata.name"));
        Assert.Equal("second", Assert.IsType<WidgetV2>(dupEx.DecodedObject).Metadata.Name);

        var laxCodecs = new CodecFactory(scheme);
        var laxDecoded = Assert.IsType<WidgetV1>(laxCodecs.UniversalDeserializer().Decode(jsonDup).Object);
        Assert.Equal("second", laxDecoded.Metadata.Name);

        // Case-mismatched key in JSON -> StrictDecodingException.
        var jsonCase = """{"apiVersion":"widgets.example.io/v1","kind":"Widget","metadata":{"NAME":"upper"},"spec":{}}""";
        var caseEx = Assert.Throws<StrictDecodingException>(() => strictDecoder.Decode(jsonCase));
        Assert.Contains(caseEx.Errors, e => e.Contains("metadata.NAME"));

        // Duplicate key & unknown field in YAML -> StrictDecodingException in strict mode, last-wins in lax mode.
        var yamlDup = """
            apiVersion: widgets.example.io/v1
            kind: Widget
            metadata:
              name: first
              name: second
            spec:
              unknownYamlField: true
            """;
        var yamlStrictEx = Assert.Throws<StrictDecodingException>(() => strictDecoder.Decode(yamlDup));
        Assert.Contains(yamlStrictEx.Errors, e => e.Contains("duplicate field") && e.Contains("metadata.name"));
        Assert.Contains(yamlStrictEx.Errors, e => e.Contains("unknown field") && e.Contains("spec.unknownYamlField"));
        Assert.Equal("second", Assert.IsType<WidgetV2>(yamlStrictEx.DecodedObject).Metadata.Name);

        var yamlLax = Assert.IsType<WidgetV1>(laxCodecs.UniversalDeserializer().Decode(yamlDup).Object);
        Assert.Equal("second", yamlLax.Metadata.Name);

        // V1Status strict decoding catches client-only property "hasObject".
        var statusJson = """{"apiVersion":"v1","kind":"Status","code":404,"hasObject":true}""";
        var statusEx = Assert.Throws<StrictDecodingException>(() => strictCodecs.UniversalDeserializer().Decode(statusJson));
        Assert.Contains(statusEx.Errors, e => e.Contains("hasObject"));
        Assert.Equal(404, Assert.IsType<V1Status>(statusEx.DecodedObject).Code);
    }

    [Fact]
    public void MediaNegotiationAndClientNegotiatorHandleParametersAcceptHeadersAndCustomSerializers()
    {
        var scheme = CreateTestScheme();
        var customSerializer = new KubeJsonYamlSerializer(scheme);
        var codecs = new CodecFactory(scheme, opts =>
        {
            opts.WithSerializer(new SerializerInfo(
                MediaType: "application/vnd.example.custom",
                MediaTypeType: "application",
                MediaTypeSubType: "vnd.example.custom",
                EncodesAsText: true,
                Serializer: customSerializer));
        });

        Assert.Equal(5, codecs.SupportedMediaTypes.Count);
        Assert.True(codecs.TryGetSerializer("application/json; charset=utf-8", out var jsonInfo));
        Assert.Equal(KubeMediaTypes.Json, jsonInfo.MediaType);
        Assert.NotNull(jsonInfo.PrettySerializer);
        Assert.NotNull(jsonInfo.StrictSerializer);

        // Stream media type "application/cbor-seq" maps to CBOR SerializerInfo when matchStreamMediaType=true.
        Assert.False(codecs.TryGetSerializer(KubeMediaTypes.CborSequence, out _));
        Assert.True(codecs.TryGetSerializer(KubeMediaTypes.CborSequence, out var cborStreamInfo, matchStreamMediaType: true));
        Assert.Equal(KubeMediaTypes.Cbor, cborStreamInfo.MediaType);

        // Accept header negotiation with quality weights, specificity, and parameters.
        Assert.True(MediaTypeNegotiator.TryNegotiateAccept(
            codecs.SupportedMediaTypes,
            "application/xml;q=0.9, application/cbor;q=0.8, application/yaml;q=0.5",
            out var negotiated, out _));
        Assert.Equal(KubeMediaTypes.Cbor, negotiated.MediaType);

        Assert.True(MediaTypeNegotiator.TryNegotiateAccept(
            codecs.SupportedMediaTypes,
            "application/json;pretty=1, */*;q=0.1",
            out negotiated, out var negotiatedParams));
        Assert.Equal(KubeMediaTypes.Json, negotiated.MediaType);
        Assert.Equal("1", negotiatedParams["pretty"]);

        Assert.False(MediaTypeNegotiator.TryNegotiateAccept(
            codecs.SupportedMediaTypes,
            "application/xml, application/cbor;q=0",
            out _, out _));

        // ClientNegotiator handles empty contentType default, pretty=1, strict=true, streaming, and errors.
        var negotiator = codecs.CreateClientNegotiator(encodeVersion: V2, decodeVersion: V2);
        var prettyEnc = negotiator.GetEncoder("application/json; pretty=1");
        var prettyOut = prettyEnc.EncodeToString(new WidgetV1 { Spec = new WidgetSpecV1 { Replicas = 2 } });
        Assert.Contains("\n  ", prettyOut);
        Assert.Contains("\"scale\": 2", prettyOut);

        var strictDec = negotiator.GetDecoder(KubeMediaTypes.Json, new Dictionary<string, string> { ["strict"] = "true" });
        Assert.Throws<StrictDecodingException>(() =>
            strictDec.Decode("""{"apiVersion":"widgets.example.io/v1","kind":"Widget","extra":1}"""));

        var (_, _, cborFramer) = negotiator.GetStreamDecoder(KubeMediaTypes.CborSequence);
        Assert.Same(KubeCborFramer.Instance, cborFramer);

        var missing = Assert.Throws<MediaTypeNegotiationException>(() => negotiator.GetEncoder("application/xml"));
        Assert.Equal("application/xml", missing.ContentType);
        Assert.False(missing.IsStream);

        // Custom serializer without StreamSerializer throws stream MediaTypeNegotiationException.
        var noStream = Assert.Throws<MediaTypeNegotiationException>(() =>
            negotiator.GetStreamDecoder("application/vnd.example.custom"));
        Assert.True(noStream.IsStream);
    }

    [Fact]
    public async Task JsonAndYamlFramersRoundTripMultipleFramesAndNestedObjectHooksRun()
    {
        var scheme = CreateTestScheme();
        var codecs = new CodecFactory(scheme);
        Assert.True(codecs.TryGetSerializer(KubeMediaTypes.Json, out var jsonInfo));
        Assert.True(codecs.TryGetSerializer(KubeMediaTypes.Yaml, out var yamlInfo));

        var cm1 = new V1ConfigMap { ApiVersion = "v1", Kind = "ConfigMap", Metadata = new V1ObjectMeta { Name = "cm-1" } };
        var cm2 = new V1ConfigMap { ApiVersion = "v1", Kind = "ConfigMap", Metadata = new V1ObjectMeta { Name = "cm-2" } };

        // JSON stream framing (async).
        using (var jsonStream = new MemoryStream())
        {
            using (var writer = jsonInfo.StreamSerializer!.Framer.CreateFrameWriter(jsonStream, leaveOpen: true))
            {
                await writer.WriteFrameAsync(jsonInfo.Serializer.EncodeToBytes(cm1));
                await writer.WriteFrameAsync(jsonInfo.Serializer.EncodeToBytes(cm2));
            }

            jsonStream.Position = 0;
            using var reader = jsonInfo.StreamSerializer!.Framer.CreateFrameReader(jsonStream, leaveOpen: true);
            var f1 = await reader.ReadFrameAsync();
            var f2 = await reader.ReadFrameAsync();
            var f3 = await reader.ReadFrameAsync();
            Assert.NotNull(f1);
            Assert.NotNull(f2);
            Assert.Null(f3);
            Assert.Equal("cm-1", jsonInfo.Serializer.Decode<V1ConfigMap>(f1!).Metadata.Name);
            Assert.Equal("cm-2", jsonInfo.Serializer.Decode<V1ConfigMap>(f2!).Metadata.Name);
        }

        // YAML stream framing (sync).
        using (var yamlStream = new MemoryStream())
        {
            using (var writer = yamlInfo.StreamSerializer!.Framer.CreateFrameWriter(yamlStream, leaveOpen: true))
            {
                writer.WriteFrame(yamlInfo.Serializer.EncodeToBytes(cm1));
                writer.WriteFrame(yamlInfo.Serializer.EncodeToBytes(cm2));
            }

            yamlStream.Position = 0;
            using var reader = yamlInfo.StreamSerializer!.Framer.CreateFrameReader(yamlStream, leaveOpen: true);
            var f1 = reader.ReadFrame();
            var f2 = reader.ReadFrame();
            Assert.Null(reader.ReadFrame());
            Assert.Equal("cm-1", yamlInfo.Serializer.Decode<V1ConfigMap>(f1!).Metadata.Name);
            Assert.Equal("cm-2", yamlInfo.Serializer.Decode<V1ConfigMap>(f2!).Metadata.Name);
        }

        // NestedObjectEncoder / NestedObjectDecoder hooks (including strict decoding error propagation).
        var holder = new NestedHolderWidget { Payload = "abc" };
        var codec = codecs.CodecForVersions(jsonInfo.Serializer, jsonInfo.Serializer, V1, V1);
        var bytes = codec.EncodeToBytes(holder);
        Assert.True(holder.EncodeNestedCalled);

        var intoHolder = new NestedHolderWidget
        {
            NestedDecodeError = new StrictDecodingException(["nested unknown field"])
        };
        var strictEx = Assert.Throws<StrictDecodingException>(() => codec.Decode(bytes, into: intoHolder));
        Assert.True(intoHolder.DecodeNestedCalled);
        Assert.Same(intoHolder, strictEx.DecodedObject);
        Assert.Contains("nested unknown field", strictEx.Errors);
    }

    [Fact]
    public void InvalidPayloadsAndDefaultGvkFallbackBehavePerUpstream()
    {
        var scheme = CreateTestScheme();
        var codecs = new CodecFactory(scheme);
        var decoder = codecs.UniversalDeserializer();

        Assert.Throws<MissingKindException>(() => decoder.Decode("""{"apiVersion":"v1"}"""));
        Assert.Throws<MissingVersionException>(() => decoder.Decode("""{"kind":"Pod"}"""));
        Assert.Throws<SchemeNotRegisteredException>(() => decoder.Decode("""{"apiVersion":"v1","kind":"UnknownThing"}"""));
        Assert.Throws<FormatException>(() => decoder.Decode("""{"apiVersion":"a/b/c","kind":"Pod"}"""));

        // Default GVK fills missing kind/version.
        var defaulted = decoder.Decode("""{"metadata":{"name":"from-default"}}""", defaultGvk: new GroupVersionKind("", "v1", "Pod"));
        Assert.Equal("from-default", Assert.IsType<V1Pod>(defaulted.Object).Metadata.Name);

        // Empty payload with `into` succeeds (upstream TestBadJSONRejection).
        var emptyInto = new V1Pod();
        decoder.DecodeInto(ReadOnlySpan<byte>.Empty, emptyInto);
        Assert.Null(emptyInto.Metadata);

        // Unstructured encoding converts when encodeVersion differs from object's GVK.
        Assert.True(codecs.TryGetSerializer(KubeMediaTypes.Json, out var jsonInfo));
        var u = UnstructuredObject.FromJson("""{"apiVersion":"widgets.example.io/v1","kind":"Widget","metadata":{"name":"u1"},"spec":{"replicas":4}}""");
        var v2Json = codecs.EncoderForVersion(jsonInfo.Serializer, V2).EncodeToString(u);
        Assert.Contains("\"apiVersion\":\"widgets.example.io/v2\"", v2Json);
        Assert.Contains("\"scale\":4", v2Json);
    }
}
