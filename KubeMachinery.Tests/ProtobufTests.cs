using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using k8s.Models;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using Xunit;

namespace KubeMachinery.Tests;

public sealed class ProtobufTests
{
    [Fact]
    public void EligibilityPredicateMatchesBuiltInsAndRejectsUnsupportedTypes()
    {
        Assert.Equal("application/vnd.kubernetes.protobuf", KubeProtobufSerializer.ContentType);
        Assert.Equal([0x6b, 0x38, 0x73, 0x00], KubeProtobufSerializer.MagicPrefix.ToArray());
        Assert.True(KubeProtobufSerializer.SupportedGroupVersionKinds.Count > 700);

        // Supported built-in Kubernetes types
        Assert.True(KubeProtobufSerializer.IsSupported(new GroupVersionKind("", "v1", "Pod")));
        Assert.True(KubeProtobufSerializer.IsSupported(new GroupVersionKind("", "v1", "PodList")));
        Assert.True(KubeProtobufSerializer.IsSupported(new GroupVersionKind("apps", "v1", "Deployment")));
        Assert.True(KubeProtobufSerializer.IsSupported(new GroupVersionKind("", "v1", "ConfigMap")));
        Assert.True(KubeProtobufSerializer.IsSupported(new GroupVersionKind("", "v1", "Secret")));
        Assert.True(KubeProtobufSerializer.IsSupported(new GroupVersionKind("", "v1", "Status")));
        Assert.True(KubeProtobufSerializer.IsSupported(new GroupVersionKind("meta.k8s.io", "v1", "Status")));
        Assert.True(KubeProtobufSerializer.IsSupported(new GroupVersionKind("", "v1", "DeleteOptions")));
        Assert.True(KubeProtobufSerializer.IsSupported(new GroupVersionKind("meta.k8s.io", "v1", "PartialObjectMetadata")));
        Assert.True(KubeProtobufSerializer.IsSupported(new GroupVersionKind("meta.k8s.io", "v1", "PartialObjectMetadataList")));
        Assert.True(KubeProtobufSerializer.IsSupported(new GroupVersionKind("apiextensions.k8s.io", "v1", "CustomResourceDefinition")));
        Assert.True(KubeProtobufSerializer.IsSupported("apps/v1", "Deployment"));
        Assert.True(KubeProtobufSerializer.IsSupported("v1", "Pod"));
        Assert.True(KubeProtobufSerializer.IsSupported("authentication.k8s.io/v1", "TokenReview"));

        // Unsupported types: no false advertising
        Assert.False(KubeProtobufSerializer.IsSupported(new GroupVersionKind("cache.example.io", "v1", "Memcached")));
        Assert.False(KubeProtobufSerializer.IsSupported(new GroupVersionKind("meta.k8s.io", "v1", "Table")));
        Assert.False(KubeProtobufSerializer.IsSupported(new GroupVersionKind("apiregistration.k8s.io", "v1", "APIService")));
        Assert.False(KubeProtobufSerializer.IsSupported(new GroupVersionKind("custom.io", "v1", "WatchEvent")));
        Assert.False(KubeProtobufSerializer.IsSupported(default));
        Assert.False(KubeProtobufSerializer.IsSupported("", "Pod"));
        Assert.False(KubeProtobufSerializer.IsSupported("v1", ""));
        Assert.False(KubeProtobufSerializer.IsSupported("a/b/c", "Pod"));
    }

    [Theory]
    [MemberData(nameof(UpstreamFixtures))]
    public void UpstreamWireFixturesDecodeToExactJsonAndRoundTrip(string name, byte[] upstreamPb, string expectedJson, GroupVersionKind expectedGvk)
    {
        Assert.True(KubeProtobufSerializer.RecognizesData(upstreamPb), name);

        // Upstream Go PB -> C# JSON
        var decoded = KubeProtobufSerializer.DecodeToJson(upstreamPb);
        Assert.Equal(expectedGvk, decoded.GroupVersionKind);
        var actualNode = JsonNode.Parse(decoded.JsonUtf8);
        var expectedNode = JsonNode.Parse(expectedJson);
        Assert.True(
            JsonNode.DeepEquals(expectedNode, actualNode),
            $"[{name}] Decoded JSON mismatch.\nExpected: {expectedJson}\nActual:   {decoded.GetJsonString()}");

        // C# JSON -> C# PB -> C# JSON
        var reencoded = KubeProtobufSerializer.EncodeFromJson(decoded.JsonUtf8);
        Assert.True(KubeProtobufSerializer.RecognizesData(reencoded), name);

        var roundTripped = KubeProtobufSerializer.DecodeToJson(reencoded);
        Assert.Equal(expectedGvk, roundTripped.GroupVersionKind);
        var roundTrippedNode = JsonNode.Parse(roundTripped.JsonUtf8);
        Assert.True(
            JsonNode.DeepEquals(expectedNode, roundTrippedNode),
            $"[{name}] Round-trip JSON mismatch.\nExpected: {expectedJson}\nActual:   {roundTripped.GetJsonString()}");
    }

    public static IEnumerable<object[]> UpstreamFixtures()
    {
        yield return ["Pod", ProtobufFixtures.PodPb, ProtobufFixtures.PodJson, new GroupVersionKind("", "v1", "Pod")];
        yield return ["Deployment", ProtobufFixtures.DeploymentPb, ProtobufFixtures.DeploymentJson, new GroupVersionKind("apps", "v1", "Deployment")];
        yield return ["ConfigMap", ProtobufFixtures.ConfigMapPb, ProtobufFixtures.ConfigMapJson, new GroupVersionKind("", "v1", "ConfigMap")];
        yield return ["Secret", ProtobufFixtures.SecretPb, ProtobufFixtures.SecretJson, new GroupVersionKind("", "v1", "Secret")];
        yield return ["PodList", ProtobufFixtures.PodListPb, ProtobufFixtures.PodListJson, new GroupVersionKind("", "v1", "PodList")];
        yield return ["Status", ProtobufFixtures.StatusPb, ProtobufFixtures.StatusJson, new GroupVersionKind("", "v1", "Status")];
        yield return ["DeleteOptions", ProtobufFixtures.DeleteOptionsPb, ProtobufFixtures.DeleteOptionsJson, new GroupVersionKind("", "v1", "DeleteOptions")];
        yield return ["TokenReview", ProtobufFixtures.TokenReviewPb, ProtobufFixtures.TokenReviewJson, new GroupVersionKind("authentication.k8s.io", "v1", "TokenReview")];
        yield return ["CustomResourceDefinition", ProtobufFixtures.CustomResourceDefinitionPb, ProtobufFixtures.CustomResourceDefinitionJson, new GroupVersionKind("apiextensions.k8s.io", "v1", "CustomResourceDefinition")];
    }

    [Fact]
    public void TypedAotSerializeAndDeserializePreserveMapsBytesPointersAndMetadata()
    {
        Assert.False(JsonSerializer.IsReflectionEnabledByDefault);

        // Pod with inline VolumeSource + nested inline ConfigMapVolumeSource.LocalObjectReference + inline ProbeHandler
        var pod = KubeProtobufSerializer.Deserialize<V1Pod>(ProtobufFixtures.PodPb, out var podGvk)!;
        Assert.Equal(new GroupVersionKind("", "v1", "Pod"), podGvk);
        Assert.Equal("web-0", pod.Metadata.Name);
        Assert.Equal("prod", pod.Metadata.NamespaceProperty);
        Assert.Equal("中文✓", pod.Metadata.Annotations["note"]);
        Assert.Equal(0L, pod.Spec.TerminationGracePeriodSeconds);
        Assert.Equal("app-config", pod.Spec.Volumes[0].ConfigMap.Name);
        Assert.Equal(false, pod.Spec.Volumes[0].ConfigMap.Optional);
        Assert.Equal("http", pod.Spec.Containers[0].ReadinessProbe.HttpGet.Port.Value);
        Assert.Equal("8080", pod.Spec.Containers[0].LivenessProbe.HttpGet.Port.Value);
        Assert.Equal(false, pod.Spec.Containers[0].SecurityContext.AllowPrivilegeEscalation);

        var reencodedPod = KubeProtobufSerializer.Serialize(pod, KubeJsonContext.Default.V1Pod);
        var pod2 = KubeProtobufSerializer.Deserialize(reencodedPod, KubeJsonContext.Default.V1Pod)!;
        Assert.Equal("web-0", pod2.Metadata.Name);
        Assert.Equal(0L, pod2.Spec.TerminationGracePeriodSeconds);
        Assert.Equal("app-config", pod2.Spec.Volumes[0].ConfigMap.Name);
        Assert.Equal("http", pod2.Spec.Containers[0].ReadinessProbe.HttpGet.Port.Value);
        Assert.Equal(false, pod2.Spec.Containers[0].SecurityContext.AllowPrivilegeEscalation);

        // Deployment with explicit replicas = 0 pointer
        var dep = KubeProtobufSerializer.Deserialize<V1Deployment>(ProtobufFixtures.DeploymentPb)!;
        Assert.Equal(0, dep.Spec.Replicas);
        Assert.Equal("https", dep.Spec.Template.Spec.Containers[0].ReadinessProbe.HttpGet.Port.Value);
        Assert.Equal("100m", dep.Spec.Template.Spec.Containers[0].Resources.Requests["cpu"].ToString());
        var depRoundTrip = KubeProtobufSerializer.Deserialize<V1Deployment>(KubeProtobufSerializer.Serialize(dep))!;
        Assert.Equal(0, depRoundTrip.Spec.Replicas);
        Assert.Equal("https", depRoundTrip.Spec.Template.Spec.Containers[0].ReadinessProbe.HttpGet.Port.Value);

        // ConfigMap with Unicode string map + binaryData byte[] map
        var cm = KubeProtobufSerializer.Deserialize<V1ConfigMap>(ProtobufFixtures.ConfigMapPb)!;
        Assert.Equal("中文✓", cm.Data["unicode"]);
        Assert.Equal(string.Empty, cm.Data["empty"]);
        Assert.Equal([0x00, 0x01, 0x02, 0xfe, 0xff], cm.BinaryData["bin"]);
        Assert.Empty(cm.BinaryData["empty"]);
        var cmRoundTrip = KubeProtobufSerializer.Deserialize<V1ConfigMap>(KubeProtobufSerializer.Serialize(cm))!;
        Assert.Equal("中文✓", cmRoundTrip.Data["unicode"]);
        Assert.Equal([0x00, 0x01, 0x02, 0xfe, 0xff], cmRoundTrip.BinaryData["bin"]);

        // Secret with binary Data + Immutable=false pointer
        var secret = KubeProtobufSerializer.Deserialize<V1Secret>(ProtobufFixtures.SecretPb)!;
        Assert.Equal(false, secret.Immutable);
        Assert.Equal([0x00, 0xde, 0xad, 0xbe, 0xef], secret.Data["raw"]);
        var secretRoundTrip = KubeProtobufSerializer.Deserialize<V1Secret>(KubeProtobufSerializer.Serialize(secret))!;
        Assert.Equal(false, secretRoundTrip.Immutable);
        Assert.Equal([0x00, 0xde, 0xad, 0xbe, 0xef], secretRoundTrip.Data["raw"]);

        // PodList with ListMeta continue + remainingItemCount
        var list = KubeProtobufSerializer.Deserialize<V1PodList>(ProtobufFixtures.PodListPb)!;
        Assert.Equal("456", list.Metadata.ResourceVersion);
        Assert.Equal("eyJ2IjoibWV0YS5rOHMuaW8vdjEifQ==", list.Metadata.ContinueProperty);
        Assert.Equal(5L, list.Metadata.RemainingItemCount);
        Assert.Single(list.Items);
        Assert.Equal("pod-a", list.Items[0].Metadata.Name);

        // Status
        var status = KubeProtobufSerializer.Deserialize<V1Status>(ProtobufFixtures.StatusPb)!;
        Assert.Equal("Failure", status.Status);
        Assert.Equal(409, status.Code);
        Assert.Equal("AlreadyExists", status.Reason);
        Assert.Equal("77", status.Metadata.ResourceVersion);
        Assert.Equal("metadata.name", status.Details.Causes[0].Field);
    }

    [Fact]
    public void EnvelopeDecodeCopiesRawAndRoundTripsMetadata()
    {
        var copy = ProtobufFixtures.ConfigMapPb.ToArray();
        var env = KubeProtobufSerializer.DecodeEnvelope(copy);
        Assert.Equal("v1", env.ApiVersion);
        Assert.Equal("ConfigMap", env.Kind);
        Assert.Equal(new GroupVersionKind("", "v1", "ConfigMap"), env.GroupVersionKind);
        var originalRaw = env.Raw.ToArray();

        // Mutating the source buffer must not affect decoded envelope.Raw (upstream DeepCopyInto invariant).
        for (var i = 0; i < copy.Length; i++)
        {
            copy[i] ^= 0xFF;
        }

        Assert.Equal(originalRaw, env.Raw.ToArray());

        var customEnv = new KubeProtobufEnvelope("apps/v1", "Deployment", originalRaw, "", KubeProtobufSerializer.ContentType);
        var encoded = KubeProtobufSerializer.EncodeEnvelope(customEnv);
        var decoded = KubeProtobufSerializer.DecodeEnvelope(encoded);
        Assert.Equal("apps/v1", decoded.ApiVersion);
        Assert.Equal("Deployment", decoded.Kind);
        Assert.Equal(KubeProtobufSerializer.ContentType, decoded.ContentType);
        Assert.Equal(originalRaw, decoded.Raw.ToArray());
    }

    [Fact]
    public void RawSerializerEncodeDecodeAndDefaultGvkResolutionMatchUpstream()
    {
        var gvk = new GroupVersionKind("", "v1", "ConfigMap");
        var rawPb = KubeProtobufSerializer.EncodeRawFromJson(Encoding.UTF8.GetBytes(ProtobufFixtures.ConfigMapJson), gvk);
        Assert.False(KubeProtobufSerializer.RecognizesData(rawPb));

        var withTypeMeta = KubeProtobufSerializer.DecodeRawToJson(rawPb, gvk, includeTypeMeta: true);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(ProtobufFixtures.ConfigMapJson), JsonNode.Parse(withTypeMeta)));

        var withoutTypeMeta = KubeProtobufSerializer.DecodeRawToJson(rawPb, gvk, includeTypeMeta: false);
        var obj = JsonNode.Parse(withoutTypeMeta)!.AsObject();
        Assert.False(obj.ContainsKey("apiVersion"));
        Assert.False(obj.ContainsKey("kind"));
        Assert.Equal("cfg", obj["metadata"]!["name"]!.GetValue<string>());

        // Envelope missing TypeMeta uses defaultGvk
        var untypedEnvelope = KubeProtobufSerializer.EncodeEnvelope(new KubeProtobufEnvelope("", "", rawPb));
        var decoded = KubeProtobufSerializer.DecodeToJson(untypedEnvelope, defaultGvk: gvk);
        Assert.Equal(gvk, decoded.GroupVersionKind);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(ProtobufFixtures.ConfigMapJson), JsonNode.Parse(decoded.JsonUtf8)));

        // copyKindDefaults: when version is already set ("v1"), defaultGvk.Group ("apps") must NOT overwrite empty group
        var versionOnlyEnvelope = KubeProtobufSerializer.EncodeEnvelope(new KubeProtobufEnvelope("v1", "ConfigMap", rawPb));
        var resolved = KubeProtobufSerializer.DecodeToJson(versionOnlyEnvelope, defaultGvk: new GroupVersionKind("apps", "v1", "Deployment"));
        Assert.Equal(new GroupVersionKind("", "v1", "ConfigMap"), resolved.GroupVersionKind);

        // Runtime.Unknown carrying JSON with contentType=application/json
        var jsonBytes = Encoding.UTF8.GetBytes("""{"apiVersion":"v1","kind":"ConfigMap","metadata":{"name":"j"}}""");
        var jsonWrapped = KubeProtobufSerializer.EncodeEnvelope(
            new KubeProtobufEnvelope("v1", "ConfigMap", jsonBytes, "", "application/json"));
        var jsonDecoded = KubeProtobufSerializer.DecodeToJson(jsonWrapped);
        Assert.Equal(gvk, jsonDecoded.GroupVersionKind);
        Assert.Equal("application/json", jsonDecoded.ContentType);
        Assert.Equal("j", JsonNode.Parse(jsonDecoded.JsonUtf8)!["metadata"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task UpstreamLengthDelimitedWatchStreamDecodesAllEventsAndRoundTrips()
    {
        // Use a 1-byte-at-a-time stream to exercise incremental frame header & body reading.
        await using var chunked = new OneByteReadStream(ProtobufFixtures.WatchStreamPb);
        await using var reader = new KubeProtobufWatchReader(chunked);

        var events = new List<KubeProtobufWatchEvent>();
        await foreach (var ev in reader.ReadAllAsync())
        {
            events.Add(ev);
        }

        Assert.Equal(5, events.Count);
        Assert.Equal("ADDED", events[0].Type);
        Assert.Equal(new GroupVersionKind("", "v1", "Pod"), events[0].ObjectGroupVersionKind);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(ProtobufFixtures.PodJson), JsonNode.Parse(events[0].ObjectJsonUtf8)));

        Assert.Equal("MODIFIED", events[1].Type);
        Assert.Equal(new GroupVersionKind("apps", "v1", "Deployment"), events[1].ObjectGroupVersionKind);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(ProtobufFixtures.DeploymentJson), JsonNode.Parse(events[1].ObjectJsonUtf8)));

        Assert.Equal("DELETED", events[2].Type);
        Assert.Equal(new GroupVersionKind("", "v1", "ConfigMap"), events[2].ObjectGroupVersionKind);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(ProtobufFixtures.ConfigMapJson), JsonNode.Parse(events[2].ObjectJsonUtf8)));

        Assert.Equal("BOOKMARK", events[3].Type);
        Assert.Equal(new GroupVersionKind("", "v1", "Pod"), events[3].ObjectGroupVersionKind);
        Assert.Equal("999", JsonNode.Parse(events[3].ObjectJsonUtf8)!["metadata"]!["resourceVersion"]!.GetValue<string>());

        Assert.Equal("ERROR", events[4].Type);
        Assert.Equal(new GroupVersionKind("", "v1", "Status"), events[4].ObjectGroupVersionKind);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(ProtobufFixtures.StatusJson), JsonNode.Parse(events[4].ObjectJsonUtf8)));

        // Re-encode all 5 events with KubeProtobufWatchWriter and read back synchronously
        using var outStream = new MemoryStream();
        var watchWriter = new KubeProtobufWatchWriter(outStream);
        foreach (var ev in events)
        {
            await watchWriter.WriteEventAsync(ev.Type, ev.ObjectJsonUtf8);
        }

        outStream.Position = 0;
        using var syncReader = new KubeProtobufWatchReader(outStream, leaveOpen: true);
        for (var i = 0; i < events.Count; i++)
        {
            var rt = syncReader.ReadNext();
            Assert.NotNull(rt);
            Assert.Equal(events[i].Type, rt!.Value.Type);
            Assert.Equal(events[i].ObjectGroupVersionKind, rt.Value.ObjectGroupVersionKind);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(events[i].ObjectJsonUtf8), JsonNode.Parse(rt.Value.ObjectJsonUtf8)));
        }

        Assert.Null(syncReader.ReadNext());
    }

    [Fact]
    public void WatchEventWithEmbeddedJsonObjectDecodesCleanly()
    {
        var rawJsonObj = Encoding.UTF8.GetBytes("""{"apiVersion":"cache.example.io/v1","kind":"Memcached","metadata":{"name":"m1"}}""");
        var frame = KubeProtobufSerializer.EncodeWatchEventRaw("ADDED", rawJsonObj);
        var ev = KubeProtobufSerializer.DecodeWatchEvent(frame);
        Assert.Equal("ADDED", ev.Type);
        Assert.Equal(new GroupVersionKind("cache.example.io", "v1", "Memcached"), ev.ObjectGroupVersionKind);
        Assert.Equal("m1", JsonNode.Parse(ev.ObjectJsonUtf8)!["metadata"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public void WireEdgeCasesPackedRepeatedMergedSubmessagesNegativeInt32AndUnknownSkipping()
    {
        // Build a raw Pod with:
        // - two separate ObjectMeta occurrences (must merge: name from #1, namespace from #2)
        // - unknown fields of wire types 0 (varint), 1 (fixed64), 2 (bytes), 3/4 (group), 5 (fixed32)
        // - duplicate map key (last wins)
        // - PodSpec with packed repeated int64 supplementalGroups + negative int32 priority
        var meta1 = new MemoryStream();
        WriteProtoString(meta1, 1, "merged-pod");
        WriteProtoBytes(meta1, 11, BuildStringMapEntry("k", "old"));

        var meta2 = new MemoryStream();
        WriteProtoString(meta2, 3, "ns-2");
        WriteProtoBytes(meta2, 11, BuildStringMapEntry("k", "new"));

        var packedInts = new MemoryStream();
        WriteProtoVarint(packedInts, 100);
        WriteProtoVarint(packedInts, 200);
        var psc = new MemoryStream();
        WriteProtoBytes(psc, 4, packedInts.ToArray());

        var spec = new MemoryStream();
        WriteProtoBytes(spec, 14, psc.ToArray());
        WriteProtoVarintField(spec, 25, unchecked((ulong)(long)-5));

        var podRaw = new MemoryStream();
        WriteProtoBytes(podRaw, 1, meta1.ToArray());
        // Unknown fields: varint (99), fixed64 (100), bytes (101), group (102), fixed32 (103)
        WriteProtoVarintField(podRaw, 99, 12345);
        WriteProtoTag(podRaw, 100, 1);
        podRaw.Write(BitConverter.GetBytes(3.14));
        WriteProtoString(podRaw, 101, "ignore-me");
        WriteProtoTag(podRaw, 102, 3);
        WriteProtoVarintField(podRaw, 1, 7);
        WriteProtoTag(podRaw, 102, 4);
        WriteProtoTag(podRaw, 103, 5);
        podRaw.Write([1, 2, 3, 4]);
        WriteProtoBytes(podRaw, 1, meta2.ToArray());
        WriteProtoBytes(podRaw, 2, spec.ToArray());

        var envelope = KubeProtobufSerializer.EncodeEnvelope(
            KubeProtobufEnvelope.FromGroupVersionKind(new GroupVersionKind("", "v1", "Pod"), podRaw.ToArray()));
        var decoded = KubeProtobufSerializer.DecodeToJson(envelope);
        var node = JsonNode.Parse(decoded.JsonUtf8)!;

        Assert.Equal("merged-pod", node["metadata"]!["name"]!.GetValue<string>());
        Assert.Equal("ns-2", node["metadata"]!["namespace"]!.GetValue<string>());
        Assert.Equal("new", node["metadata"]!["labels"]!["k"]!.GetValue<string>());
        Assert.Equal(-5, node["spec"]!["priority"]!.GetValue<int>());
        Assert.Equal([100L, 200L], node["spec"]!["securityContext"]!["supplementalGroups"]!.AsArray().Select(x => x!.GetValue<long>()));
    }

    [Fact]
    public void SpecialTypesTimeMicroTimeQuantityIntOrStringRoundTrip()
    {
        // Event with MicroTime (truncated to microseconds) + pre-epoch Time
        const string eventJson = """
            {"apiVersion":"v1","kind":"Event","metadata":{"name":"ev1","creationTimestamp":"1969-12-31T23:59:59Z"},"eventTime":"2026-05-01T12:34:56.123456Z","count":2}
            """;
        var evPb = KubeProtobufSerializer.EncodeFromJson(eventJson);
        var evDecoded = JsonNode.Parse(KubeProtobufSerializer.DecodeToJson(evPb).JsonUtf8)!;
        Assert.Equal("1969-12-31T23:59:59Z", evDecoded["metadata"]!["creationTimestamp"]!.GetValue<string>());
        Assert.Equal("2026-05-01T12:34:56.123456Z", evDecoded["eventTime"]!.GetValue<string>());

        // Quantity accepts JSON number as well as string
        const string podWithNumQty = """
            {"apiVersion":"v1","kind":"Pod","metadata":{"name":"q"},"spec":{"containers":[{"name":"c","image":"i","resources":{"requests":{"cpu":2}}}]}}
            """;
        var qPb = KubeProtobufSerializer.EncodeFromJson(podWithNumQty);
        var qDecoded = JsonNode.Parse(KubeProtobufSerializer.DecodeToJson(qPb).JsonUtf8)!;
        Assert.Equal("2", qDecoded["spec"]!["containers"]![0]!["resources"]!["requests"]!["cpu"]!.GetValue<string>());
    }

    [Fact]
    public void InvalidAndMalformedInputsFailCleanly()
    {
        // Empty, wrong prefix, prefix-only
        Assert.Throws<InvalidDataException>(() => KubeProtobufSerializer.DecodeToJson([]));
        Assert.Throws<InvalidDataException>(() => KubeProtobufSerializer.DecodeToJson("{}"u8));
        Assert.Throws<InvalidDataException>(() => KubeProtobufSerializer.DecodeToJson([0x6b, 0x38, 0x73]));
        Assert.Throws<InvalidDataException>(() => KubeProtobufSerializer.DecodeToJson(KubeProtobufSerializer.MagicPrefix));

        // Truncated varint & varint overflow
        Assert.Throws<InvalidDataException>(() => KubeProtobufSerializer.DecodeEnvelope([0x6b, 0x38, 0x73, 0x00, 0x80]));
        Assert.Throws<InvalidDataException>(() => KubeProtobufSerializer.DecodeEnvelope(
            [0x6b, 0x38, 0x73, 0x00, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x01]));

        // Field number 0, invalid wire types 6 & 7, stray end-group 4
        Assert.Throws<InvalidDataException>(() => KubeProtobufSerializer.DecodeEnvelope([0x6b, 0x38, 0x73, 0x00, 0x00]));
        Assert.Throws<InvalidDataException>(() => KubeProtobufSerializer.DecodeEnvelope([0x6b, 0x38, 0x73, 0x00, 0x0E])); // f1, wt=6
        Assert.Throws<InvalidDataException>(() => KubeProtobufSerializer.DecodeEnvelope([0x6b, 0x38, 0x73, 0x00, 0x0F])); // f1, wt=7
        Assert.Throws<InvalidDataException>(() => KubeProtobufSerializer.DecodeEnvelope([0x6b, 0x38, 0x73, 0x00, 0x0C])); // f1, wt=4

        // Length exceeding remaining bytes
        Assert.Throws<InvalidDataException>(() => KubeProtobufSerializer.DecodeEnvelope([0x6b, 0x38, 0x73, 0x00, 0x12, 0x10, 0x01, 0x02]));

        // Wrong wire type for known field (ObjectMeta field 1 is string name, pass varint)
        var badMeta = KubeProtobufSerializer.EncodeEnvelope(
            KubeProtobufEnvelope.FromGroupVersionKind(new GroupVersionKind("", "v1", "ConfigMap"), new byte[] { 0x0a, 0x02, 0x08, 0x01 }));
        Assert.Throws<InvalidDataException>(() => KubeProtobufSerializer.DecodeToJson(badMeta));

        // Invalid UTF-8 in string field
        var badUtf8 = KubeProtobufSerializer.EncodeEnvelope(
            KubeProtobufEnvelope.FromGroupVersionKind(new GroupVersionKind("", "v1", "ConfigMap"), new byte[] { 0x0a, 0x04, 0x0a, 0x02, 0xFF, 0xFE }));
        Assert.Throws<InvalidDataException>(() => KubeProtobufSerializer.DecodeToJson(badUtf8));

        // Missing kind / version
        var noKind = KubeProtobufSerializer.EncodeEnvelope(new KubeProtobufEnvelope("v1", "", new byte[] { 0x0a, 0x00 }));
        Assert.Throws<InvalidDataException>(() => KubeProtobufSerializer.DecodeToJson(noKind));
        var noVersion = KubeProtobufSerializer.EncodeEnvelope(new KubeProtobufEnvelope("", "ConfigMap", new byte[] { 0x0a, 0x00 }));
        Assert.Throws<InvalidDataException>(() => KubeProtobufSerializer.DecodeToJson(noVersion));

        // Unsupported GVK (CRD custom resource & Table)
        Assert.Throws<NotSupportedException>(() => KubeProtobufSerializer.EncodeFromJson(
            """{"apiVersion":"cache.example.io/v1","kind":"Memcached","metadata":{"name":"m"}}"""));
        Assert.Throws<NotSupportedException>(() => KubeProtobufSerializer.EncodeFromJson(
            """{"apiVersion":"meta.k8s.io/v1","kind":"Table"}"""));

        // Unsupported contentEncoding / contentType
        var badEnc = KubeProtobufSerializer.EncodeEnvelope(new KubeProtobufEnvelope("v1", "ConfigMap", new byte[] { 0x0a, 0x00 }, "gzip", ""));
        Assert.Throws<NotSupportedException>(() => KubeProtobufSerializer.DecodeToJson(badEnc));
        var badCt = KubeProtobufSerializer.EncodeEnvelope(new KubeProtobufEnvelope("v1", "ConfigMap", new byte[] { 0x0a, 0x00 }, "", "application/cbor"));
        Assert.Throws<NotSupportedException>(() => KubeProtobufSerializer.DecodeToJson(badCt));

        // Invalid WatchEvent type & missing object
        Assert.Throws<InvalidDataException>(() => KubeProtobufSerializer.DecodeWatchEvent([]));
        Assert.Throws<InvalidDataException>(() => KubeProtobufSerializer.EncodeWatchEventRaw("BOGUS", ProtobufFixtures.PodPb));
        Assert.Throws<InvalidDataException>(() => KubeProtobufSerializer.DecodeWatchEvent([0x0a, 0x05, (byte)'A', (byte)'D', (byte)'D', (byte)'E', (byte)'D']));
        Assert.Throws<InvalidDataException>(() => KubeProtobufSerializer.DecodeWatchEvent([0x0a, 0x05, (byte)'B', (byte)'O', (byte)'G', (byte)'U', (byte)'S', 0x12, 0x04, 0x0a, 0x02, (byte)'{', (byte)'}']));

        // Excessively nested RawExtension (> 64)
        byte[] nested = ProtobufFixtures.ConfigMapPb;
        for (var i = 0; i < 66; i++)
        {
            var rawExt = new MemoryStream();
            WriteProtoBytes(rawExt, 1, nested);
            var we = new MemoryStream();
            WriteProtoString(we, 1, "ADDED");
            WriteProtoBytes(we, 2, rawExt.ToArray());
            nested = KubeProtobufSerializer.EncodeEnvelope(
                KubeProtobufEnvelope.FromGroupVersionKind(new GroupVersionKind("", "v1", "WatchEvent"), we.ToArray()));
        }

        Assert.Throws<InvalidDataException>(() => KubeProtobufSerializer.DecodeToJson(nested));
    }

    [Fact]
    public async Task FrameReaderHandlesTruncatedFramesAndDrainsOversizedFrames()
    {
        // Truncated 4-byte length header
        using (var truncatedHeader = new KubeProtobufFrameReader(new MemoryStream([0x00, 0x01])))
        {
            Assert.Throws<EndOfStreamException>(() => truncatedHeader.ReadFrame());
        }

        // Truncated body
        using (var truncatedBody = new KubeProtobufFrameReader(new MemoryStream([0x00, 0x00, 0x00, 0x05, 0x01, 0x02])))
        {
            Assert.Throws<EndOfStreamException>(() => truncatedBody.ReadFrame());
        }

        // Oversized frame followed by a valid frame: oversized frame is drained so the stream remains aligned!
        using var stream = new MemoryStream();
        KubeProtobufFrameWriter.WriteFrame(stream, new byte[64]); // exceeds limit of 32
        var validWatchFrame = KubeProtobufSerializer.EncodeWatchEvent("ADDED", Encoding.UTF8.GetBytes(ProtobufFixtures.ConfigMapJson));
        var bigLimit = validWatchFrame.Length + 10;
        stream.SetLength(0);
        KubeProtobufFrameWriter.WriteFrame(stream, new byte[bigLimit + 20]); // oversized
        KubeProtobufFrameWriter.WriteFrame(stream, validWatchFrame); // valid next frame
        stream.Position = 0;

        await using var watchReader = new KubeProtobufWatchReader(stream, maxFrameBytes: bigLimit);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await watchReader.ReadNextAsync());

        var next = await watchReader.ReadNextAsync();
        Assert.NotNull(next);
        Assert.Equal("ADDED", next!.Value.Type);
        Assert.Equal(new GroupVersionKind("", "v1", "ConfigMap"), next.Value.ObjectGroupVersionKind);
        Assert.Null(await watchReader.ReadNextAsync());

        // Zero-length frame in watch stream fails WatchEvent decode
        var zeroFrame = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(zeroFrame, 0);
        await using var zeroWatch = new KubeProtobufWatchReader(new MemoryStream(zeroFrame));
        await Assert.ThrowsAsync<InvalidDataException>(async () => await zeroWatch.ReadNextAsync());
    }

    private static byte[] BuildStringMapEntry(string key, string value)
    {
        var ms = new MemoryStream();
        WriteProtoString(ms, 1, key);
        WriteProtoString(ms, 2, value);
        return ms.ToArray();
    }

    private static void WriteProtoTag(Stream s, uint fieldNumber, int wireType) =>
        WriteProtoVarint(s, ((ulong)fieldNumber << 3) | (uint)wireType);

    private static void WriteProtoVarint(Stream s, ulong v)
    {
        while (v >= 0x80)
        {
            s.WriteByte((byte)((v & 0x7F) | 0x80));
            v >>= 7;
        }

        s.WriteByte((byte)v);
    }

    private static void WriteProtoVarintField(Stream s, uint fieldNumber, ulong v)
    {
        WriteProtoTag(s, fieldNumber, 0);
        WriteProtoVarint(s, v);
    }

    private static void WriteProtoBytes(Stream s, uint fieldNumber, ReadOnlySpan<byte> data)
    {
        WriteProtoTag(s, fieldNumber, 2);
        WriteProtoVarint(s, (ulong)data.Length);
        s.Write(data);
    }

    private static void WriteProtoString(Stream s, uint fieldNumber, string value) =>
        WriteProtoBytes(s, fieldNumber, Encoding.UTF8.GetBytes(value));

    private sealed class OneByteReadStream(byte[] data) : Stream
    {
        private int _pos;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= data.Length || count == 0)
            {
                return 0;
            }

            buffer[offset] = data[_pos++];
            return 1;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pos >= data.Length || buffer.Length == 0)
            {
                return ValueTask.FromResult(0);
            }

            buffer.Span[0] = data[_pos++];
            return ValueTask.FromResult(1);
        }
    }
}
