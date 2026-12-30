using System.Formats.Cbor;
using System.Text;
using k8s.Models;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using Xunit;

namespace KubeMachinery.Tests;

public sealed class CborSerializerTests
{
    private static readonly Scheme DefaultScheme = Scheme.CreateDefault();

    public CborSerializerTests()
    {
        KubeJsonSerializer.RegisterTypeInfoResolver(W5TestJsonContext.Default);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("d9", false)]
    [InlineData("d9d9", false)]
    [InlineData("d9d9f7", true)]
    [InlineData("ffffff", false)]
    [InlineData("d9d9f7010203", true)]
    [InlineData("ffffff010203", false)]
    public void RecognizesDataChecksSelfDescribedCborPrefix(string hex, bool expected)
    {
        var serializer = new KubeCborSerializer(DefaultScheme);
        var bytes = Convert.FromHexString(hex);
        var (recognized, unknown) = serializer.RecognizesData(bytes);
        Assert.Equal(expected, recognized);
        Assert.False(unknown);
    }

    [Fact]
    public void ConfigMapEncodingMatchesUpstreamCanonicalCborTag55799ByteStringsAndTag22BinaryData()
    {
        var serializer = new KubeCborSerializer(DefaultScheme);
        var cm = new V1ConfigMap
        {
            ApiVersion = "v1",
            Kind = "ConfigMap",
            Metadata = new V1ObjectMeta
            {
                Name = "abc",
                NamespaceProperty = "default",
                ResourceVersion = "1234",
                Labels = new Dictionary<string, string>
                {
                    ["app"] = "nginx",
                    ["test.example.io/label"] = "hello"
                }
            },
            Data = new Dictionary<string, string>
            {
                ["abc"] = "000",
                ["x"] = "中文✓"
            },
            BinaryData = new Dictionary<string, byte[]>
            {
                ["test"] = [0x00, 0x01, 0x02, 0xFF]
            }
        };

        var encoded = serializer.EncodeToBytes(cm);

        // Must begin with Self-Described CBOR tag 55799 (0xd9 0xd9 0xf7).
        Assert.True(encoded.AsSpan().StartsWith(KubeCborSerializer.SelfDescribedCborPrefix));

        // Verify exact RFC 8949 Section 4.2.1 canonical map key order and byte-string / Tag 22 structure.
        var reader = new CborReader(encoded, CborConformanceMode.Canonical);
        Assert.Equal((CborTag)55799, reader.ReadTag());
        Assert.Equal(5, reader.ReadStartMap());

        // Expected canonical key order: "data"(4), "kind"(4), "metadata"(8), "apiVersion"(10), "binaryData"(10).
        var topKeys = new List<string>();
        byte[]? seenBinaryTag22Bytes = null;
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(CborReaderState.ByteString, reader.PeekState());
            var key = Encoding.UTF8.GetString(reader.ReadByteString());
            topKeys.Add(key);
            if (key == "binaryData")
            {
                Assert.Equal(1, reader.ReadStartMap());
                Assert.Equal("test", Encoding.UTF8.GetString(reader.ReadByteString()));
                Assert.Equal((CborTag)22, reader.ReadTag());
                seenBinaryTag22Bytes = reader.ReadByteString();
                reader.ReadEndMap();
            }
            else
            {
                reader.SkipValue();
            }
        }
        reader.ReadEndMap();

        Assert.Equal(["data", "kind", "metadata", "apiVersion", "binaryData"], topKeys);
        Assert.Equal([0x00, 0x01, 0x02, 0xFF], seenBinaryTag22Bytes);

        // Round-trip into typed V1ConfigMap.
        var decoded = serializer.Decode<V1ConfigMap>(encoded);
        Assert.Equal("abc", decoded.Metadata.Name);
        Assert.Equal("中文✓", decoded.Data["x"]);
        Assert.Equal([0x00, 0x01, 0x02, 0xFF], decoded.BinaryData["test"]);

        // Decode Tag 22 byte string into UnstructuredObject converts to base64 string.
        var unstructured = new UnstructuredObject();
        serializer.DecodeInto(encoded, unstructured);
        Assert.Equal("AAEC/w==", unstructured.GetNestedString("binaryData", "test"));
        Assert.Equal("中文✓", unstructured.GetNestedString("data", "x"));
    }

    [Fact]
    public void DeploymentAndPodListRoundTripPreservesQuantitiesNamedPortsZeroReplicasAndContinue()
    {
        var serializer = new KubeCborSerializer(DefaultScheme);
        var dep = new V1Deployment
        {
            ApiVersion = "apps/v1",
            Kind = "Deployment",
            Metadata = new V1ObjectMeta
            {
                Name = "web",
                NamespaceProperty = "default",
                Labels = new Dictionary<string, string> { ["app"] = "web" }
            },
            Spec = new V1DeploymentSpec
            {
                Replicas = 0,
                Selector = new V1LabelSelector { MatchLabels = new Dictionary<string, string> { ["app"] = "web" } },
                Template = new V1PodTemplateSpec
                {
                    Metadata = new V1ObjectMeta { Labels = new Dictionary<string, string> { ["app"] = "web" } },
                    Spec = new V1PodSpec
                    {
                        Containers =
                        [
                            new V1Container
                            {
                                Name = "app",
                                Image = "example.io/app:v1",
                                Args = ["--test", "中文"],
                                Resources = new V1ResourceRequirements
                                {
                                    Requests = new Dictionary<string, ResourceQuantity>
                                    {
                                        ["cpu"] = new ResourceQuantity("100m"),
                                        ["memory"] = new ResourceQuantity("64Mi")
                                    }
                                },
                                ReadinessProbe = new V1Probe
                                {
                                    HttpGet = new V1HTTPGetAction
                                    {
                                        Path = "/ready",
                                        Port = "https"
                                    }
                                },
                                LivenessProbe = new V1Probe
                                {
                                    HttpGet = new V1HTTPGetAction
                                    {
                                        Path = "/live",
                                        Port = 8080
                                    }
                                }
                            }
                        ]
                    }
                }
            }
        };

        var depBytes = serializer.EncodeToBytes(dep);
        var depDecoded = serializer.Decode<V1Deployment>(depBytes);
        Assert.Equal(0, depDecoded.Spec.Replicas);
        Assert.Equal("100m", depDecoded.Spec.Template.Spec.Containers[0].Resources.Requests["cpu"].ToString());
        Assert.Equal("64Mi", depDecoded.Spec.Template.Spec.Containers[0].Resources.Requests["memory"].ToString());
        Assert.Equal("https", depDecoded.Spec.Template.Spec.Containers[0].ReadinessProbe.HttpGet.Port.Value);
        Assert.Equal("8080", depDecoded.Spec.Template.Spec.Containers[0].LivenessProbe.HttpGet.Port.Value);
        Assert.Equal(["--test", "中文"], depDecoded.Spec.Template.Spec.Containers[0].Args);

        // V1PodList with metadata.continue round-trips cleanly.
        var podList = new V1PodList
        {
            ApiVersion = "v1",
            Kind = "PodList",
            Metadata = new V1ListMeta { ResourceVersion = "456", ContinueProperty = "next-token" },
            Items = [new V1Pod { Metadata = new V1ObjectMeta { Name = "p1" } }]
        };
        var listBytes = serializer.EncodeToBytes(podList);
        var listDecoded = serializer.Decode<V1PodList>(listBytes);
        Assert.Equal("456", listDecoded.Metadata.ResourceVersion);
        Assert.Equal("next-token", listDecoded.Metadata.ContinueProperty);
        Assert.Equal("p1", Assert.Single(listDecoded.Items).Metadata.Name);
    }

    [Fact]
    public void ByteStringsExpectedLaterEncodingTagsAndTimeTagsDecodePerUpstream()
    {
        var serializer = new KubeCborSerializer(DefaultScheme);

        // Untagged base64 byte string into V1Secret.Data decodes base64 (ByteStringExpectedBase64).
        var writer = new CborWriter(CborConformanceMode.Lax);
        writer.WriteTag((CborTag)55799);
        writer.WriteStartMap(4);
        writer.WriteTextString("apiVersion");
        writer.WriteTextString("v1");
        writer.WriteTextString("kind");
        writer.WriteTextString("Secret");
        writer.WriteTextString("metadata");
        writer.WriteStartMap(1);
        writer.WriteTextString("creationTimestamp");
        writer.WriteTag(CborTag.UnixTimeSeconds);
        writer.WriteInt64(1700000000);
        writer.WriteEndMap();
        writer.WriteTextString("data");
        writer.WriteStartMap(2);
        writer.WriteByteString("fromBase64"u8);
        writer.WriteByteString("AQIDBA=="u8);
        writer.WriteByteString("fromTag22"u8);
        writer.WriteTag((CborTag)22);
        writer.WriteByteString([0x05, 0x06, 0x07]);
        writer.WriteEndMap();
        writer.WriteEndMap();

        var secret = serializer.Decode<V1Secret>(writer.Encode());
        Assert.Equal([1, 2, 3, 4], secret.Data["fromBase64"]);
        Assert.Equal([5, 6, 7], secret.Data["fromTag22"]);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700000000).UtcDateTime, secret.Metadata.CreationTimestamp);

        // Tag 21 (base64url), Tag 22 (base64), Tag 23 (base16), Tag 0 (date string), Tag 999 (unrecognized) into Unstructured.
        var tagWriter = new CborWriter(CborConformanceMode.Lax);
        tagWriter.WriteStartMap(7);
        tagWriter.WriteTextString("apiVersion");
        tagWriter.WriteTextString("v1");
        tagWriter.WriteTextString("kind");
        tagWriter.WriteTextString("ConfigMap");
        tagWriter.WriteTextString("b64url");
        tagWriter.WriteTag((CborTag)21);
        tagWriter.WriteByteString([0xFB, 0xFF]);
        tagWriter.WriteTextString("b64");
        tagWriter.WriteTag((CborTag)22);
        tagWriter.WriteByteString([0x01, 0x02]);
        tagWriter.WriteTextString("hex");
        tagWriter.WriteTag((CborTag)23);
        tagWriter.WriteByteString([0xDE, 0xAD, 0xBE, 0xEF]);
        tagWriter.WriteTextString("ts");
        tagWriter.WriteTag(CborTag.DateTimeString);
        tagWriter.WriteTextString("2026-01-01T00:00:00Z");
        tagWriter.WriteTextString("customTag");
        tagWriter.WriteTag((CborTag)999);
        tagWriter.WriteInt64(42);
        tagWriter.WriteEndMap();

        var u = new UnstructuredObject();
        serializer.DecodeInto(tagWriter.Encode(), u);
        Assert.Equal("-_8", u.GetNestedString("b64url"));
        Assert.Equal("AQI=", u.GetNestedString("b64"));
        Assert.Equal("deadbeef", u.GetNestedString("hex"));
        Assert.Equal("2026-01-01T00:00:00Z", u.GetNestedString("ts"));
        Assert.Equal(42, u.GetNestedInt64("customTag"));

        // Indefinite-length map, array, and chunked byte/text strings are accepted on decode.
        var indef = Convert.FromHexString(
            "bf" +
            "7f636170696756657273696f6eff" + "427631" + // (_ "api", "Version"): 'v1'
            "5f426b69426e64ff" + "49436f6e6669674d6170" + // (_ 'ki', 'nd'): 'ConfigMap'
            "4464617461" + "bf" + "4161" + "4131" + "ff" +
            "ff");
        var cm = serializer.Decode<V1ConfigMap>(indef);
        Assert.Equal("1", cm.Data["a"]);
    }

    [Fact]
    public void RejectsDuplicateKeysBignumsNonFiniteFloatsInvalidSimpleValuesInvalidUtf8AndOverflow()
    {
        var lax = new KubeCborSerializer(DefaultScheme, new KubeCborSerializerOptions(Strict: false));
        var strict = new KubeCborSerializer(DefaultScheme, new KubeCborSerializerOptions(Strict: true));

        // Duplicate map keys (mixed byte string + text string) are FATAL (FormatException), NOT StrictDecodingException.
        var dupMixed = Convert.FromHexString("a34a61706956657273696f6e427631446b696e6449436f6e6669674d6170646b696e6449436f6e6669674d6170");
        var dupEx = Assert.Throws<FormatException>(() => lax.Decode(dupMixed));
        Assert.IsNotType<StrictDecodingException>(dupEx);

        // Bignum tag 2 rejected.
        var bignumWriter = new CborWriter(CborConformanceMode.Lax);
        bignumWriter.WriteStartMap(3);
        bignumWriter.WriteTextString("apiVersion");
        bignumWriter.WriteTextString("v1");
        bignumWriter.WriteTextString("kind");
        bignumWriter.WriteTextString("ConfigMap");
        bignumWriter.WriteTextString("big");
        bignumWriter.WriteTag(CborTag.UnsignedBigNum);
        bignumWriter.WriteByteString([0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]);
        bignumWriter.WriteEndMap();
        Assert.Throws<FormatException>(() => lax.Decode(bignumWriter.Encode(), into: new UnstructuredObject()));

        // NaN and Infinity rejected on decode (half, single, double) and encode.
        foreach (var badFloatHex in new[] { "f97e00", "f97c00", "f9fc00", "fa7f800000", "fb7ff8000000000000" })
        {
            var payload = Convert.FromHexString("a36a61706956657273696f6e627631646b696e6469436f6e6669674d61706178" + badFloatHex);
            Assert.Throws<FormatException>(() => lax.Decode(payload, into: new UnstructuredObject()));
        }

        // Unsigned int64 overflow (> long.MaxValue) rejected.
        var overflowHex = "a36a61706956657273696f6e627631646b696e6469436f6e6669674d617061781bffffffffffffffff";
        Assert.Throws<FormatException>(() => lax.Decode(Convert.FromHexString(overflowHex), into: new UnstructuredObject()));

        // Simple value Undefined (0xf7) rejected.
        var undefinedHex = "a36a61706956657273696f6e627631646b696e6469436f6e6669674d61706178f7";
        Assert.Throws<FormatException>(() => lax.Decode(Convert.FromHexString(undefinedHex), into: new UnstructuredObject()));

        // Invalid UTF-8 in CBOR text string rejected.
        var badUtf8Hex = "a36a61706956657273696f6e627631646b696e6469436f6e6669674d617061786180";
        Assert.Throws<FormatException>(() => lax.Decode(Convert.FromHexString(badUtf8Hex), into: new UnstructuredObject()));

        // Case-sensitive field matching: wrong-case key ignored in lax mode, StrictDecodingException in strict mode.
        var caseWriter = new CborWriter(CborConformanceMode.Lax);
        caseWriter.WriteStartMap(3);
        caseWriter.WriteTextString("apiVersion");
        caseWriter.WriteTextString("v1");
        caseWriter.WriteTextString("kind");
        caseWriter.WriteTextString("ConfigMap");
        caseWriter.WriteTextString("metadata");
        caseWriter.WriteStartMap(1);
        caseWriter.WriteTextString("NAME");
        caseWriter.WriteTextString("wrong-case");
        caseWriter.WriteEndMap();
        caseWriter.WriteEndMap();
        var caseBytes = caseWriter.Encode();

        var laxCm = lax.Decode<V1ConfigMap>(caseBytes);
        Assert.Null(laxCm.Metadata?.Name);

        var strictEx = Assert.Throws<StrictDecodingException>(() => strict.Decode(caseBytes));
        Assert.Contains(strictEx.Errors, e => e.Contains("metadata.NAME"));
        Assert.IsType<V1ConfigMap>(strictEx.DecodedObject);
    }

    [Fact]
    public async Task CborSequenceFramerHandlesConsecutiveItemsChunkedReadsAndInvalidStreams()
    {
        var serializer = new KubeCborSerializer(DefaultScheme);
        var items = new[]
        {
            new V1ConfigMap { ApiVersion = "v1", Kind = "ConfigMap", Metadata = new V1ObjectMeta { Name = "first" } },
            new V1ConfigMap { ApiVersion = "v1", Kind = "ConfigMap", Metadata = new V1ObjectMeta { Name = "second" } },
            new V1ConfigMap { ApiVersion = "v1", Kind = "ConfigMap", Metadata = new V1ObjectMeta { Name = "third" } }
        };

        using var sequenceStream = new MemoryStream();
        using (var writer = KubeCborFramer.Instance.CreateFrameWriter(sequenceStream, leaveOpen: true))
        {
            foreach (var item in items)
            {
                await writer.WriteFrameAsync(serializer.EncodeToBytes(item));
            }
        }

        // Read back through a 1-byte-at-a-time stream to stress partial buffer framing.
        sequenceStream.Position = 0;
        using var trickled = new OneByteReadStream(sequenceStream);
        using (var reader = KubeCborFramer.Instance.CreateFrameReader(trickled, leaveOpen: true))
        {
            var decodedNames = new List<string>();
            while (await reader.ReadFrameAsync() is { } frame)
            {
                decodedNames.Add(serializer.Decode<V1ConfigMap>(frame).Metadata.Name);
            }
            Assert.Equal(["first", "second", "third"], decodedNames);
        }

        // Truncated CBOR frame at EOF throws EndOfStreamException.
        var fullFrame = serializer.EncodeToBytes(items[0]);
        using (var truncated = new MemoryStream(fullFrame[..^3]))
        using (var reader = KubeCborFramer.Instance.CreateFrameReader(truncated))
        {
            Assert.Throws<EndOfStreamException>(() => reader.ReadFrame());
        }

        // Invalid CBOR initial byte (0xFF break code at root) throws FormatException.
        using (var invalid = new MemoryStream([0xFF]))
        using (var reader = KubeCborFramer.Instance.CreateFrameReader(invalid))
        {
            Assert.Throws<FormatException>(() => reader.ReadFrame());
        }
    }

    [Fact]
    public void ShortestFloatEncodingSelectsHalfSingleAndDouble()
    {
        var serializer = new KubeCborSerializer(DefaultScheme);
        var u = UnstructuredObject.FromJson("""{"apiVersion":"v1","kind":"ConfigMap","half":1.5,"single":100000.5,"dbl":3.141592653589793}""");
        var encoded = serializer.EncodeToBytes(u);

        var reader = new CborReader(encoded, CborConformanceMode.Canonical);
        Assert.Equal((CborTag)55799, reader.ReadTag());
        var count = reader.ReadStartMap();
        Assert.Equal(5, count);

        var seenKinds = new Dictionary<string, CborReaderState>();
        for (var i = 0; i < count; i++)
        {
            var key = Encoding.UTF8.GetString(reader.ReadByteString());
            seenKinds[key] = reader.PeekState();
            reader.SkipValue();
        }
        reader.ReadEndMap();

        Assert.Equal(CborReaderState.HalfPrecisionFloat, seenKinds["half"]);
        Assert.Equal(CborReaderState.SinglePrecisionFloat, seenKinds["single"]);
        Assert.Equal(CborReaderState.DoublePrecisionFloat, seenKinds["dbl"]);

        var decoded = new UnstructuredObject();
        serializer.DecodeInto(encoded, decoded);
        Assert.Equal(1.5, decoded.Content["half"]!.GetValue<double>());
        Assert.Equal(100000.5, decoded.Content["single"]!.GetValue<double>());
        Assert.Equal(3.141592653589793, decoded.Content["dbl"]!.GetValue<double>());
    }

    private sealed class OneByteReadStream(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, Math.Min(1, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
