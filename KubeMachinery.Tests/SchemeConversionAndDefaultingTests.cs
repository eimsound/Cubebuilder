using System.Text.Json.Serialization;
using k8s;
using k8s.Models;
using KubeMachinery.Schema;
using KubeMachinery.Serialization;
using Xunit;

namespace KubeMachinery.Tests;

internal sealed class WidgetSpecV1
{
    [JsonPropertyName("replicas")]
    public int Replicas { get; set; }

    [JsonPropertyName("image")]
    public string? Image { get; set; }

    [JsonPropertyName("nested")]
    public WidgetNestedV1? Nested { get; set; }
}

internal sealed class WidgetNestedV1
{
    [JsonPropertyName("tag")]
    public string? Tag { get; set; }
}

internal sealed class WidgetSpecV2
{
    [JsonPropertyName("scale")]
    public int Scale { get; set; }

    [JsonPropertyName("containerImage")]
    public string? ContainerImage { get; set; }

    [JsonPropertyName("nested")]
    public WidgetNestedV2? Nested { get; set; }

    [JsonPropertyName("note")]
    public string? Note { get; set; }
}

internal sealed class WidgetNestedV2
{
    [JsonPropertyName("label")]
    public string? Label { get; set; }

    [JsonPropertyName("seenContext")]
    public string? SeenContext { get; set; }
}

internal sealed class WidgetV1 : CustomResource<WidgetSpecV1>, IDeepCopyable<WidgetV1>
{
    public WidgetV1 DeepCopy() => new()
    {
        ApiVersion = ApiVersion,
        Kind = Kind,
        Metadata = KubeMachinery.Meta.KubeDeepCopyHelper.DeepCopy(Metadata),
        Spec = new WidgetSpecV1
        {
            Replicas = Spec.Replicas,
            Image = Spec.Image,
            Nested = Spec.Nested is null ? null : new WidgetNestedV1 { Tag = Spec.Nested.Tag }
        }
    };

    public override object DeepCopyObject() => DeepCopy();
}

internal sealed class WidgetV2 : CustomResource<WidgetSpecV2>, IDeepCopyable<WidgetV2>
{
    public WidgetV2 DeepCopy() => new()
    {
        ApiVersion = ApiVersion,
        Kind = Kind,
        Metadata = KubeMachinery.Meta.KubeDeepCopyHelper.DeepCopy(Metadata),
        Spec = new WidgetSpecV2
        {
            Scale = Spec.Scale,
            ContainerImage = Spec.ContainerImage,
            Note = Spec.Note,
            Nested = Spec.Nested is null ? null : new WidgetNestedV2
            {
                Label = Spec.Nested.Label,
                SeenContext = Spec.Nested.SeenContext
            }
        }
    };

    public override object DeepCopyObject() => DeepCopy();
}

internal sealed class WidgetInternal : CustomResource<WidgetSpecV2>, IDeepCopyable<WidgetInternal>
{
    public WidgetInternal DeepCopy() => new()
    {
        ApiVersion = ApiVersion,
        Kind = Kind,
        Metadata = KubeMachinery.Meta.KubeDeepCopyHelper.DeepCopy(Metadata),
        Spec = new WidgetSpecV2
        {
            Scale = Spec.Scale,
            ContainerImage = Spec.ContainerImage,
            Note = Spec.Note
        }
    };

    public override object DeepCopyObject() => DeepCopy();
}

internal sealed class UnregisteredWidget : CustomResource;

internal sealed class NestedHolderWidget : CustomResource, INestedObjectEncoder, INestedObjectDecoder
{
    [JsonPropertyName("payload")]
    public string? Payload { get; set; }

    [JsonIgnore]
    public bool EncodeNestedCalled { get; set; }

    [JsonIgnore]
    public bool DecodeNestedCalled { get; set; }

    [JsonIgnore]
    public Exception? NestedDecodeError { get; set; }

    [JsonIgnore]
    public Exception? NestedEncodeError { get; set; }

    public void EncodeNestedObjects(IKubeEncoder encoder)
    {
        EncodeNestedCalled = true;
        if (NestedEncodeError is not null)
        {
            throw NestedEncodeError;
        }
    }

    public void DecodeNestedObjects(IKubeDecoder decoder)
    {
        DecodeNestedCalled = true;
        if (NestedDecodeError is not null)
        {
            throw NestedDecodeError;
        }
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(WidgetV1))]
[JsonSerializable(typeof(WidgetV2))]
[JsonSerializable(typeof(WidgetInternal))]
[JsonSerializable(typeof(WidgetSpecV1))]
[JsonSerializable(typeof(WidgetSpecV2))]
[JsonSerializable(typeof(WidgetNestedV1))]
[JsonSerializable(typeof(WidgetNestedV2))]
[JsonSerializable(typeof(UnregisteredWidget))]
[JsonSerializable(typeof(NestedHolderWidget))]
internal partial class W5TestJsonContext : JsonSerializerContext;

public sealed class SchemeConversionAndDefaultingTests
{
    private static readonly GroupVersion V1 = new("widgets.example.io", "v1");
    private static readonly GroupVersion V2 = new("widgets.example.io", "v2");
    private static readonly GroupVersion InternalGv = new("widgets.example.io", GroupVersion.InternalVersion);

    public SchemeConversionAndDefaultingTests()
    {
        KubeJsonSerializer.RegisterTypeInfoResolver(W5TestJsonContext.Default);
    }

    private static Scheme CreateWidgetScheme()
    {
        var scheme = Scheme.CreateDefault();
        scheme.Name = "widget-test";
        scheme.AddKnownType<WidgetV1>(V1.WithKind("Widget"));
        scheme.AddKnownType<WidgetV2>(V2.WithKind("Widget"));

        scheme.AddGeneratedConversionFunc<WidgetNestedV1, WidgetNestedV2>((src, dst, scope) =>
        {
            dst.Label = $"gen:{src.Tag}";
            dst.SeenContext = scope.Meta.Context?.ToString();
        });

        scheme.AddGeneratedConversionFunc<WidgetV1, WidgetV2>((src, dst, scope) =>
        {
            dst.Metadata = KubeMachinery.Meta.KubeDeepCopyHelper.DeepCopy(src.Metadata);
            dst.Spec.Scale = src.Spec.Replicas;
            dst.Spec.ContainerImage = src.Spec.Image;
            dst.Spec.Note = "generated";
            if (src.Spec.Nested is not null)
            {
                dst.Spec.Nested = new WidgetNestedV2();
                scope.Convert(src.Spec.Nested, dst.Spec.Nested);
            }
        });

        scheme.AddGeneratedConversionFunc<WidgetV2, WidgetV1>((src, dst, _) =>
        {
            dst.Metadata = KubeMachinery.Meta.KubeDeepCopyHelper.DeepCopy(src.Metadata);
            dst.Spec.Replicas = src.Spec.Scale;
            dst.Spec.Image = src.Spec.ContainerImage;
            if (src.Spec.Nested is not null)
            {
                dst.Spec.Nested = new WidgetNestedV1 { Tag = src.Spec.Nested.Label };
            }
        });

        return scheme;
    }

    [Fact]
    public void ManualConversionTakesPrecedenceOverGeneratedAndIgnoredOverridesBoth()
    {
        var scheme = CreateWidgetScheme();
        var src = new WidgetV1
        {
            Metadata = new V1ObjectMeta { Name = "w1" },
            Spec = new WidgetSpecV1 { Replicas = 3, Image = "nginx:1", Nested = new WidgetNestedV1 { Tag = "blue" } }
        };

        // Initially generated conversion runs and propagates context to nested conversion.
        var dst1 = new WidgetV2();
        scheme.Convert(src, dst1, context: "ctx-1");
        Assert.Equal("generated", dst1.Spec.Note);
        Assert.Equal("gen:blue", dst1.Spec.Nested!.Label);
        Assert.Equal("ctx-1", dst1.Spec.Nested.SeenContext);

        // Register manual conversion -> takes precedence over generated.
        scheme.AddConversionFunc<WidgetV1, WidgetV2>((s, d, scope) =>
        {
            d.Metadata = KubeMachinery.Meta.KubeDeepCopyHelper.DeepCopy(s.Metadata);
            d.Spec.Scale = s.Spec.Replicas * 2;
            d.Spec.ContainerImage = s.Spec.Image;
            d.Spec.Note = "manual";
            if (s.Spec.Nested is not null)
            {
                d.Spec.Nested = new WidgetNestedV2();
                scope.Convert(s.Spec.Nested, d.Spec.Nested);
            }
        });

        // Re-registering generated afterwards must STILL yield to manual conversion.
        scheme.AddGeneratedConversionFunc<WidgetV1, WidgetV2>((_, d, _) => d.Spec.Note = "generated-later");

        var dst2 = new WidgetV2();
        scheme.Convert(src, dst2, context: "ctx-2");
        Assert.Equal("manual", dst2.Spec.Note);
        Assert.Equal(6, dst2.Spec.Scale);
        Assert.Equal("ctx-2", dst2.Spec.Nested!.SeenContext);

        // Ignored conversion suppresses both manual and generated conversions (no-op).
        scheme.AddIgnoredConversion<WidgetV1, WidgetV2>();
        var dst3 = new WidgetV2 { Spec = new WidgetSpecV2 { Note = "untouched" } };
        scheme.Convert(src, dst3);
        Assert.Equal("untouched", dst3.Spec.Note);
        Assert.Equal(0, dst3.Spec.Scale);
    }

    [Fact]
    public void ConvertToVersionPerformsSafeCopyStampsGvkAndPassesTargetContext()
    {
        var scheme = CreateWidgetScheme();
        // Register a converter that aliases Metadata directly from source to verify safe-copy protects source.
        scheme.AddConversionFunc<WidgetV1, WidgetV2>((s, d, scope) =>
        {
            d.Metadata = s.Metadata; // Intentional alias!
            d.Spec.Scale = s.Spec.Replicas;
            d.Spec.Nested = new WidgetNestedV2 { SeenContext = (scope.Meta.Context as IGroupVersioner)?.Identifier };
        });

        var src = new WidgetV1
        {
            Metadata = new V1ObjectMeta
            {
                Name = "original",
                Labels = new Dictionary<string, string> { ["env"] = "prod" }
            },
            Spec = new WidgetSpecV1 { Replicas = 4 }
        };

        var converted = scheme.ConvertToVersion<WidgetV2>(src, V2);
        Assert.Equal("widgets.example.io/v2", converted.ApiVersion);
        Assert.Equal("Widget", converted.Kind);
        Assert.Equal(4, converted.Spec.Scale);
        Assert.Equal("widgets.example.io/v2", converted.Spec.Nested!.SeenContext);

        // Mutating converted object must NOT affect source because ConvertToVersion deep-copied input.
        converted.Metadata.Labels["env"] = "mutated";
        converted.Metadata.Name = "changed";
        Assert.Equal("prod", src.Metadata.Labels["env"]);
        Assert.Equal("original", src.Metadata.Name);
        Assert.Equal(string.Empty, src.ApiVersion);

        // Identity ConvertToVersion also safe-copies and stamps GVK without mutating source.
        var sameVersionCopy = scheme.ConvertToVersion<WidgetV1>(src, V1);
        Assert.NotSame(src, sameVersionCopy);
        Assert.Equal("widgets.example.io/v1", sameVersionCopy.ApiVersion);
        Assert.Equal("Widget", sameVersionCopy.Kind);
        sameVersionCopy.Metadata.Labels["env"] = "identity-mutated";
        Assert.Equal("prod", src.Metadata.Labels["env"]);
        Assert.Equal(string.Empty, src.ApiVersion);

        // UnsafeConvertToVersion avoids copying for same-version identity.
        var unsafeSame = scheme.UnsafeConvertToVersion(src, V1);
        Assert.Same(src, unsafeSame);
        Assert.Equal("widgets.example.io/v1", src.ApiVersion);
    }

    [Fact]
    public void TypedAndUnstructuredConversionsFollowUpstreamSemantics()
    {
        var scheme = CreateWidgetScheme();
        var src = new WidgetV1
        {
            Metadata = new V1ObjectMeta { Name = "u-widget", NamespaceProperty = "default" },
            Spec = new WidgetSpecV1 { Replicas = 5, Image = "app:v1" }
        };

        // Typed -> Unstructured stamps registered GVK.
        var unstructured = new UnstructuredObject();
        scheme.Convert(src, unstructured);
        Assert.Equal("widgets.example.io/v1", unstructured.ApiVersion);
        Assert.Equal("Widget", unstructured.Kind);
        Assert.Equal("u-widget", unstructured.Name);
        Assert.Equal(5, unstructured.GetNestedInt64("spec", "replicas"));

        // Unstructured -> Unstructured shares underlying content reference.
        var unstructuredCopy = new UnstructuredObject();
        scheme.Convert(unstructured, unstructuredCopy);
        Assert.Same(unstructured.Content, unstructuredCopy.Content);

        // Unstructured -> Typed (same version uses auto-registered self-conversion).
        var backToV1 = new WidgetV1();
        scheme.Convert(unstructured, backToV1);
        Assert.Equal("u-widget", backToV1.Metadata.Name);
        Assert.Equal(5, backToV1.Spec.Replicas);

        // Unstructured -> Typed (cross-version converts v1 -> v2).
        var convertedToV2 = new WidgetV2();
        scheme.Convert(unstructured, convertedToV2, context: "from-unstructured");
        Assert.Equal("u-widget", convertedToV2.Metadata.Name);
        Assert.Equal(5, convertedToV2.Spec.Scale);
        Assert.Equal("app:v1", convertedToV2.Spec.ContainerImage);

        // ConvertToVersion from UnstructuredObject -> typed target version.
        var viaConvertToVersion = scheme.ConvertToVersion<WidgetV2>(unstructured, V2);
        Assert.Equal("widgets.example.io/v2", viaConvertToVersion.ApiVersion);
        Assert.Equal("Widget", viaConvertToVersion.Kind);
        Assert.Equal(5, viaConvertToVersion.Spec.Scale);

        // Missing Kind / Version on UnstructuredObject throws upstream-specific exceptions.
        var emptyUnstructured = new UnstructuredObject();
        Assert.Throws<MissingKindException>(() => scheme.ObjectKinds(emptyUnstructured));
        emptyUnstructured.Kind = "Widget";
        Assert.Throws<MissingVersionException>(() => scheme.ObjectKinds(emptyUnstructured));

        // Non-IKubernetesObject to UnstructuredObject throws SchemeConversionException.
        Assert.Throws<SchemeConversionException>(() => scheme.Convert(new WidgetSpecV1(), new UnstructuredObject()));
    }

    [Fact]
    public void ExplicitInternalVersionClearsTypeMetaAndRequiresPreferredVersionForUnstructured()
    {
        var scheme = CreateWidgetScheme();
        scheme.AddKnownType<WidgetInternal>(InternalGv.WithKind("Widget"));
        scheme.AddConversionFunc<WidgetV1, WidgetInternal>((s, d, _) =>
        {
            d.Metadata = KubeMachinery.Meta.KubeDeepCopyHelper.DeepCopy(s.Metadata);
            d.Spec.Scale = s.Spec.Replicas;
        });
        scheme.AddConversionFunc<WidgetInternal, WidgetV2>((s, d, _) =>
        {
            d.Metadata = KubeMachinery.Meta.KubeDeepCopyHelper.DeepCopy(s.Metadata);
            d.Spec.Scale = s.Spec.Scale;
            d.Spec.Note = "from-internal";
        });

        var v1 = new WidgetV1 { ApiVersion = "widgets.example.io/v1", Kind = "Widget", Spec = new WidgetSpecV1 { Replicas = 2 } };
        var internalObj = scheme.ConvertToVersion<WidgetInternal>(v1, GroupVersioners.Internal);
        Assert.Equal(string.Empty, internalObj.ApiVersion);
        Assert.Equal(string.Empty, internalObj.Kind);
        Assert.Equal(2, internalObj.Spec.Scale);

        // Internal -> Unstructured without target IGroupVersioner fails cleanly.
        var err = Assert.Throws<SchemeConversionException>(() => scheme.Convert(internalObj, new UnstructuredObject()));
        Assert.Contains("IGroupVersioner", err.Message);

        // Internal -> Unstructured with target IGroupVersioner succeeds and stamps target GVK.
        var outUnstructured = new UnstructuredObject();
        scheme.Convert(internalObj, outUnstructured, context: V2);
        Assert.Equal("widgets.example.io/v2", outUnstructured.ApiVersion);
        Assert.Equal("Widget", outUnstructured.Kind);
        Assert.Equal("from-internal", outUnstructured.GetNestedString("spec", "note"));
    }

    [Fact]
    public void DefaultingFuncsRunForRegisteredTypeAndLaterRegistrationWins()
    {
        var scheme = CreateWidgetScheme();
        Assert.False(scheme.HasDefaultingFunc<WidgetV1>());

        scheme.AddTypeDefaultingFunc<WidgetV1>(w =>
        {
            if (w.Spec.Replicas == 0) w.Spec.Replicas = 1;
            w.Spec.Image ??= "default:v1";
        });
        Assert.True(scheme.HasDefaultingFunc<WidgetV1>());

        var w = new WidgetV1();
        scheme.Default(w);
        Assert.Equal(1, w.Spec.Replicas);
        Assert.Equal("default:v1", w.Spec.Image);

        // Later registration replaces earlier defaulter.
        scheme.AddTypeDefaultingFunc<WidgetV1>(obj => obj.Spec.Replicas = 9);
        scheme.Default(w);
        Assert.Equal(9, w.Spec.Replicas);

        // Defaulting on a type without a defaulter is a safe no-op.
        var v2 = new WidgetV2 { Spec = new WidgetSpecV2 { Scale = 3 } };
        scheme.Default(v2);
        Assert.Equal(3, v2.Spec.Scale);
    }

    [Fact]
    public void FieldLabelConversionDefaultsToMetaV1AndSupportsCustomPerGvkOverrides()
    {
        var scheme = CreateWidgetScheme();
        var podGvk = new GroupVersionKind("", "v1", "Pod");
        var widgetV1Gvk = V1.WithKind("Widget");

        // Default allows metadata.name and metadata.namespace only.
        Assert.Equal(("metadata.name", "my-pod"), scheme.ConvertFieldLabel(podGvk, "metadata.name", "my-pod"));
        Assert.Equal(("metadata.namespace", "kube-system"), scheme.ConvertFieldLabel(podGvk, "metadata.namespace", "kube-system"));
        var unsupported = Assert.Throws<NotSupportedException>(() => scheme.ConvertFieldLabel(podGvk, "spec.nodeName", "node-1"));
        Assert.Contains("spec.nodeName", unsupported.Message);
        Assert.Contains("metadata.name", unsupported.Message);

        // Register custom field label converter for Widget v1.
        scheme.AddFieldLabelConversionFunc(widgetV1Gvk, (label, value) => label switch
        {
            "spec.image" => ("spec.containerImage", value),
            _ => Scheme.DefaultMetaV1FieldSelectorConversion(label, value)
        });

        Assert.Equal(("spec.containerImage", "nginx"), scheme.ConvertFieldLabel(widgetV1Gvk, "spec.image", "nginx"));
        Assert.Equal(("metadata.name", "w1"), scheme.ConvertFieldLabel(widgetV1Gvk, "metadata.name", "w1"));
        Assert.Throws<NotSupportedException>(() => scheme.ConvertFieldLabel(widgetV1Gvk, "spec.unknown", "x"));
    }

    [Fact]
    public void UnsupportedConversionsAndUnregisteredTypesProduceMeaningfulErrors()
    {
        var scheme = CreateWidgetScheme();

        // No implicit multi-hop graph solver or unknown conversion.
        var convErr = Assert.Throws<SchemeConversionException>(() =>
            scheme.Convert(new WidgetSpecV1(), new WidgetSpecV2()));
        Assert.Equal(typeof(WidgetSpecV1), convErr.SourceType);
        Assert.Equal(typeof(WidgetSpecV2), convErr.TargetType);
        Assert.Contains("unknown conversion", convErr.Message);

        // Unregistered object fails ConvertToVersion with SchemeNotRegisteredException.
        var notReg = Assert.Throws<SchemeNotRegisteredException>(() =>
            scheme.ConvertToVersion(new UnregisteredWidget(), V1));
        Assert.Equal(typeof(UnregisteredWidget), notReg.ClrType);
        Assert.Equal("widget-test", notReg.SchemeName);

        // Unsuitable target group fails with SchemeNotRegisteredException.
        var wrongGroup = new GroupVersion("other.example.io", "v1");
        var targetErr = Assert.Throws<SchemeNotRegisteredException>(() =>
            scheme.ConvertToVersion(new WidgetV1(), wrongGroup));
        Assert.Equal(wrongGroup, targetErr.Target);

        // Unregistered target version in same group fails when instantiating destination GVK.
        var missingVersion = new GroupVersion("widgets.example.io", "v99");
        var missingErr = Assert.Throws<SchemeNotRegisteredException>(() =>
            scheme.ConvertToVersion(new WidgetV1(), missingVersion));
        Assert.Equal(missingVersion.WithKind("Widget"), missingErr.Gvk);

        // DisabledGroupVersioner rejects conversion.
        Assert.Throws<SchemeNotRegisteredException>(() =>
            scheme.ConvertToVersion(new WidgetV1(), GroupVersioners.Disabled));

        // Built-in unversioned V1Status passes through ConvertToVersion without conversion.
        var status = new V1Status { Status = "Success", Code = 200 };
        var statusOut = scheme.ConvertToVersion<V1Status>(status, V2);
        Assert.NotSame(status, statusOut);
        Assert.Equal("v1", statusOut.ApiVersion);
        Assert.Equal("Status", statusOut.Kind);
        Assert.Equal(200, statusOut.Code);
    }

    [Fact]
    public void VersionPriorityAndGroupVersionersSelectExpectedTargets()
    {
        var scheme = CreateWidgetScheme();
        Assert.Equal([V1, V2], scheme.VersionsForGroupKind(new GroupKind("widgets.example.io", "Widget")));

        scheme.SetVersionPriority(V2, V1);
        Assert.Equal([V2, V1], scheme.PrioritizedVersionsForGroup("widgets.example.io"));
        Assert.Equal([V2, V1], scheme.VersionsForGroupKind(new GroupKind("widgets.example.io", "Widget")));
        Assert.True(scheme.IsGroupRegistered("widgets.example.io"));
        Assert.True(scheme.IsVersionRegistered(V2));
        Assert.False(scheme.IsVersionRegistered(new GroupVersion("widgets.example.io", "v3")));

        // GroupVersions prefers exact match over first match.
        var gvs = new GroupVersions(V2, V1);
        Assert.True(gvs.TryGetTargetGvk([V1.WithKind("Widget")], out var exact));
        Assert.Equal(V1.WithKind("Widget"), exact);

        // MultiGroupVersioner & CoercingMultiGroupVersioner.
        var multi = GroupVersioners.Multi(V2, new GroupKind("legacy.io", "Widget"));
        Assert.True(multi.TryGetTargetGvk([new GroupVersionKind("legacy.io", "v1beta1", "Widget")], out var multiTarget));
        Assert.Equal(V2.WithKind("Widget"), multiTarget);
        Assert.False(multi.TryGetTargetGvk([new GroupVersionKind("other.io", "v1", "Pod")], out _));

        var coercing = GroupVersioners.CoercingMulti(V2, new GroupKind("legacy.io", ""));
        Assert.True(coercing.TryGetTargetGvk([new GroupVersionKind("other.io", "v1", "Thing")], out var coerced));
        Assert.Equal(V2.WithKind("Thing"), coerced);
    }
}
