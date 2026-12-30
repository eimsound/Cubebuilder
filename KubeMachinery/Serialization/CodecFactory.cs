using KubeMachinery.Schema;

namespace KubeMachinery.Serialization;

/// <summary>
/// Options for constructing a <see cref="CodecFactory"/>.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime/serializer.CodecFactoryOptions</c>.
/// </summary>
public sealed class CodecFactoryOptions
{
    private readonly List<Func<Scheme, SerializerInfo>> _additionalSerializers = [];

    /// <summary>
    /// Configures all built-in serializers to operate in strict mode by default. Defaults to <see langword="false"/>.
    /// </summary>
    public bool Strict { get; set; }

    /// <summary>
    /// Includes a pretty-printing JSON serializer alongside the compact JSON serializer.
    /// Defaults to <see langword="true"/> (matching upstream <c>NewCodecFactory</c>).
    /// </summary>
    public bool Pretty { get; set; } = true;

    /// <summary>
    /// Includes the Kubernetes CBOR serializer (<c>application/cbor</c> and <c>application/cbor-seq</c>).
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool IncludeCbor { get; set; } = true;

    internal IReadOnlyList<Func<Scheme, SerializerInfo>> AdditionalSerializers => _additionalSerializers;

    /// <summary>
    /// Registers an additional format serializer on the factory.
    /// Mirrors <c>serializer.WithSerializer</c>.
    /// </summary>
    public CodecFactoryOptions WithSerializer(Func<Scheme, SerializerInfo> serializerFactory)
    {
        ArgumentNullException.ThrowIfNull(serializerFactory);
        _additionalSerializers.Add(serializerFactory);
        return this;
    }

    /// <summary>
    /// Registers a pre-built <see cref="SerializerInfo"/> on the factory.
    /// </summary>
    public CodecFactoryOptions WithSerializer(SerializerInfo serializerInfo)
    {
        ArgumentNullException.ThrowIfNull(serializerInfo);
        _additionalSerializers.Add(_ => serializerInfo);
        return this;
    }
}

/// <summary>
/// Provides version-aware Kubernetes encoders, decoders, media-type negotiation, universal decoding,
/// and direct (non-converting) serialization for a <see cref="Scheme"/>.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime/serializer.CodecFactory</c>.
/// </summary>
public sealed class CodecFactory : INegotiatedSerializer
{
    private readonly IKubeDecoder _universal;
    private readonly SerializerInfo[] _supportedMediaTypes;

    public Scheme Scheme { get; }
    public IReadOnlyList<SerializerInfo> SupportedMediaTypes => _supportedMediaTypes;

    public CodecFactory(Scheme scheme, Action<CodecFactoryOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(scheme);
        Scheme = scheme;

        var options = new CodecFactoryOptions();
        configure?.Invoke(options);

        var serializers = BuildSerializers(scheme, options);
        var decoders = new List<IKubeDecoder>(serializers.Count);
        var accepts = new List<SerializerInfo>(serializers.Count);
        var seenMediaTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var info in serializers)
        {
            decoders.Add(info.Serializer);
            if (!seenMediaTypes.Add(info.MediaType))
            {
                continue;
            }

            accepts.Add(info);
        }

        _universal = new RecognizingDecoder(decoders);
        _supportedMediaTypes = [.. accepts];
    }

    private static List<SerializerInfo> BuildSerializers(Scheme scheme, CodecFactoryOptions options)
    {
        var jsonSerializer = new KubeJsonYamlSerializer(
            scheme,
            new KubeJsonSerializerOptions(Yaml: false, Pretty: false, Strict: options.Strict));
        var strictJsonSerializer = new KubeJsonYamlSerializer(
            scheme,
            new KubeJsonSerializerOptions(Yaml: false, Pretty: false, Strict: true));
        var prettyJsonSerializer = options.Pretty
            ? new KubeJsonYamlSerializer(
                scheme,
                new KubeJsonSerializerOptions(Yaml: false, Pretty: true, Strict: options.Strict))
            : null;

        var yamlSerializer = new KubeJsonYamlSerializer(
            scheme,
            new KubeJsonSerializerOptions(Yaml: true, Pretty: false, Strict: options.Strict));
        var strictYamlSerializer = new KubeJsonYamlSerializer(
            scheme,
            new KubeJsonSerializerOptions(Yaml: true, Pretty: false, Strict: true));

        var protobuf = new ProtobufSerializerAdapter(scheme);
        var list = new List<SerializerInfo>
        {
            new(
                MediaType: KubeMediaTypes.Json,
                MediaTypeType: "application",
                MediaTypeSubType: "json",
                EncodesAsText: true,
                Serializer: jsonSerializer,
                PrettySerializer: prettyJsonSerializer,
                StrictSerializer: strictJsonSerializer,
                StreamSerializer: new StreamSerializerInfo(
                    Serializer: jsonSerializer,
                    Framer: KubeJsonFramer.Instance,
                    EncodesAsText: true,
                    MediaType: KubeMediaTypes.Json)),
            new(
                MediaType: KubeMediaTypes.Yaml,
                MediaTypeType: "application",
                MediaTypeSubType: "yaml",
                EncodesAsText: true,
                Serializer: yamlSerializer,
                PrettySerializer: null,
                StrictSerializer: strictYamlSerializer,
                StreamSerializer: new StreamSerializerInfo(
                    Serializer: yamlSerializer,
                    Framer: KubeYamlFramer.Instance,
                    EncodesAsText: true,
                    MediaType: KubeMediaTypes.Yaml)),
            new(
                MediaType: KubeMediaTypes.Protobuf,
                MediaTypeType: "application",
                MediaTypeSubType: "vnd.kubernetes.protobuf",
                EncodesAsText: false,
                Serializer: protobuf,
                StrictSerializer: protobuf,
                StreamSerializer: new StreamSerializerInfo(
                    Serializer: new ProtobufSerializerAdapter(scheme, raw: true),
                    Framer: ProtobufFramer.Instance,
                    MediaType: KubeMediaTypes.Protobuf))
        };

        if (options.IncludeCbor)
        {
            var cborStandard = new KubeCborSerializer(scheme, new KubeCborSerializerOptions(Strict: options.Strict));
            var cborStrict = new KubeCborSerializer(scheme, new KubeCborSerializerOptions(Strict: true));
            list.Add(new SerializerInfo(
                MediaType: KubeMediaTypes.Cbor,
                MediaTypeType: "application",
                MediaTypeSubType: "cbor",
                EncodesAsText: false,
                Serializer: cborStandard,
                PrettySerializer: null,
                StrictSerializer: cborStrict,
                StreamSerializer: new StreamSerializerInfo(
                    Serializer: cborStandard,
                    Framer: KubeCborFramer.Instance,
                    EncodesAsText: false,
                    MediaType: KubeMediaTypes.CborSequence)));
        }

        foreach (var factory in options.AdditionalSerializers)
        {
            list.Add(factory(scheme));
        }

        return list;
    }

    /// <summary>
    /// Decodes any recognized format into its wire version without conversion or defaulting.
    /// Mirrors <c>CodecFactory.UniversalDeserializer</c>.
    /// </summary>
    public IKubeDecoder UniversalDeserializer() => _universal;

    /// <summary>
    /// Decodes any recognized format, applies defaulting registered on <see cref="Scheme"/>, and
    /// converts objects to the requested <paramref name="versions"/> when supplied.
    /// Without a requested version or destination object, decoding targets the registered internal
    /// version. Use <see cref="UniversalDeserializer"/> to keep the wire version without defaulting.
    /// Mirrors <c>CodecFactory.UniversalDecoder</c>.
    /// </summary>
    public IKubeDecoder UniversalDecoder(params GroupVersion[] versions) =>
        DecoderToVersion(_universal, versions.Length == 0 ? null : new GroupVersions(versions));

    /// <summary>
    /// Decodes any recognized format, applies defaulting, and converts using <paramref name="decodeVersion"/>.
    /// </summary>
    public IKubeDecoder UniversalDecoder(IGroupVersioner? decodeVersion) =>
        DecoderToVersion(_universal, decodeVersion);

    /// <summary>
    /// Creates a versioned codec wrapping <paramref name="encoder"/> and <paramref name="decoder"/>.
    /// A null <paramref name="decodeVersion"/> selects <see cref="GroupVersioners.Internal"/>.
    /// Mirrors <c>CodecFactory.CodecForVersions</c>.
    /// </summary>
    public IKubeSerializer CodecForVersions(
        IKubeEncoder? encoder,
        IKubeDecoder? decoder,
        IGroupVersioner? encodeVersion,
        IGroupVersioner? decodeVersion) =>
        new VersioningCodec(Scheme, encoder, decoder, encodeVersion, decodeVersion);

    /// <summary>
    /// Returns an encoder targeting <paramref name="version"/>.
    /// Mirrors <c>CodecFactory.EncoderForVersion</c>.
    /// </summary>
    public IKubeEncoder EncoderForVersion(IKubeEncoder serializer, IGroupVersioner? version)
    {
        ArgumentNullException.ThrowIfNull(serializer);
        return CodecForVersions(serializer, decoder: null, encodeVersion: version, decodeVersion: null);
    }

    /// <summary>
    /// Returns a decoder targeting <paramref name="version"/> with defaulting enabled.
    /// Mirrors <c>CodecFactory.DecoderToVersion</c>.
    /// </summary>
    public IKubeDecoder DecoderToVersion(IKubeDecoder serializer, IGroupVersioner? version)
    {
        ArgumentNullException.ThrowIfNull(serializer);
        return CodecForVersions(encoder: null, serializer, encodeVersion: null, decodeVersion: version);
    }

    /// <summary>
    /// Returns a negotiated serializer that ignores version conversion requests on both encode and decode
    /// while stamping the wire GVK on encode and clearing it from decoded objects.
    /// Mirrors <c>CodecFactory.WithoutConversion</c>.
    /// </summary>
    public INegotiatedSerializer WithoutConversion() => new WithoutConversionCodecFactory(this);

    /// <summary>
    /// Looks up a registered <see cref="SerializerInfo"/> by media type (ignoring parameters and case).
    /// </summary>
    public bool TryGetSerializer(string? mediaType, out SerializerInfo info, bool matchStreamMediaType = false) =>
        MediaTypeNegotiator.TryFindSerializerInfo(_supportedMediaTypes, mediaType, out info, matchStreamMediaType);

    /// <summary>
    /// Creates an <see cref="IClientNegotiator"/> bound to this factory and optional encode/decode versions.
    /// </summary>
    public IClientNegotiator CreateClientNegotiator(
        IGroupVersioner? encodeVersion = null,
        IGroupVersioner? decodeVersion = null) =>
        MediaTypeNegotiator.CreateClientNegotiator(this, encodeVersion, decodeVersion);

    private sealed class WithoutConversionCodecFactory(CodecFactory inner) : INegotiatedSerializer
    {
        public IReadOnlyList<SerializerInfo> SupportedMediaTypes => inner.SupportedMediaTypes;

        public IKubeEncoder EncoderForVersion(IKubeEncoder serializer, IGroupVersioner? version) =>
            new WithVersionEncoder(serializer, inner.Scheme, version);

        public IKubeDecoder DecoderToVersion(IKubeDecoder serializer, IGroupVersioner? version) =>
            new WithoutVersionDecoder(serializer);
    }
}
