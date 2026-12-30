using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using k8s;
using k8s.Models;
using KubeMachinery.Annotations;
using KubeMachinery.Inflection;
using KubeMachinery.Serialization;

namespace KubeMachinery.Schema;

/// <summary>
/// Metadata entry stored in a <see cref="Scheme"/> mapping a CLR type to its GVK, GVR, and scope.
/// </summary>
public sealed record SchemeEntry(
    GroupVersionKind Gvk,
    GroupVersionResource Gvr,
    Type ClrType,
    ResourceScope Scope,
    Type? ListType = null,
    Func<IKubernetesObject<V1ObjectMeta>>? Factory = null,
    bool HasStatusSubresource = false)
{
    public IKubernetesObject<V1ObjectMeta> CreateInstance()
    {
        var instance = Factory?.Invoke() ?? throw new InvalidOperationException(
            $"No factory registered for '{ClrType.FullName}' ({Gvk}). Supply a factory when registering the type.");
        if (!ClrType.IsInstanceOfType(instance))
        {
            throw new InvalidOperationException(
                $"Factory for '{ClrType.FullName}' ({Gvk}) returned '{instance.GetType().FullName}'.");
        }

        return instance;
    }
}

/// <summary>
/// Bidirectional registry mapping Kubernetes GroupVersionKind/GroupVersionResource to C# types,
/// along with explicit AOT-safe conversion, defaulting, and field-label conversion registries.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime.Scheme</c> with built-in REST mapping metadata.
/// </summary>
public sealed partial class Scheme
{
    private sealed record ObjectRegistration(
        GroupVersionKind Gvk,
        Type ClrType,
        Func<IKubernetesObject>? Factory,
        bool IsUnversioned)
    {
        public IKubernetesObject CreateInstance()
        {
            var instance = Factory?.Invoke() ?? throw new InvalidOperationException(
                $"No factory registered for '{ClrType.FullName}' ({Gvk}). Supply a factory when registering the type.");
            if (!ClrType.IsInstanceOfType(instance))
            {
                throw new InvalidOperationException(
                    $"Factory for '{ClrType.FullName}' ({Gvk}) returned '{instance.GetType().FullName}'.");
            }

            return instance;
        }
    }

    private sealed class ConversionScope(Scheme scheme, ConversionMeta meta) : IConversionScope
    {
        public ConversionMeta Meta { get; } = meta;

        public void Convert(object source, object target) =>
            scheme.Convert(source, target, Meta.Context);

        public void Convert<TSource, TTarget>(TSource source, TTarget target)
            where TSource : notnull
            where TTarget : notnull =>
            scheme.Convert(source, target, Meta.Context);
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<Type, SchemeEntry> _byType = new();
    private readonly Dictionary<GroupVersionKind, SchemeEntry> _byGvk = new();
    private readonly Dictionary<GroupVersionResource, SchemeEntry> _byGvr = new();

    private readonly Dictionary<GroupVersionKind, ObjectRegistration> _objectByGvk = new();
    private readonly Dictionary<Type, List<GroupVersionKind>> _objectByType = new();
    private readonly Dictionary<Type, GroupVersionKind> _unversionedTypes = new();
    private readonly Dictionary<string, ObjectRegistration> _unversionedKinds = new(StringComparer.Ordinal);
    private readonly List<GroupVersion> _observedVersions = [];
    private readonly Dictionary<string, List<string>> _versionPriority = new(StringComparer.Ordinal);

    private readonly Dictionary<(Type Source, Type Target), UntypedConversionFunc> _manualConversions = new();
    private readonly Dictionary<(Type Source, Type Target), UntypedConversionFunc> _generatedConversions = new();
    private readonly HashSet<(Type Source, Type Target)> _ignoredConversions = [];
    private readonly Dictionary<Type, Action<object>> _defaulterFuncs = new();
    private readonly Dictionary<GroupVersionKind, FieldLabelConversionFunc> _fieldLabelConversions = new();

    public string Name { get; set; } = "default";

    public Scheme()
    {
        // Built-in byte[] -> byte[] conversion matching upstream conversion.NewConverter.
        _manualConversions[(typeof(byte[]), typeof(byte[]))] = static (src, dst, _) =>
        {
            var source = (byte[])src;
            var target = (byte[])dst;
            if (source.Length != target.Length)
            {
                throw new SchemeConversionException(
                    $"Cannot copy byte[] of length {source.Length} into byte[] of length {target.Length}.",
                    typeof(byte[]), typeof(byte[]));
            }
            Buffer.BlockCopy(source, 0, target, 0, source.Length);
        };
    }

    public IReadOnlyCollection<SchemeEntry> AllEntries
    {
        get { lock (_gate) return _byType.Values.ToArray(); }
    }

    /// <summary>Snapshot of all registered external and internal types, including aliases and non-REST objects.</summary>
    public IReadOnlyDictionary<GroupVersionKind, Type> AllKnownTypes
    {
        get { lock (_gate) return _objectByGvk.ToDictionary(pair => pair.Key, pair => pair.Value.ClrType); }
    }

    /// <summary>
    /// Creates a new Scheme pre-populated with standard Kubernetes built-in types.
    /// </summary>
    public static Scheme CreateDefault()
    {
        var scheme = new Scheme();
        scheme.RegisterBuiltInKubernetesTypes();
        return scheme;
    }

    public Scheme AddKnownType<T>(
        GroupVersionKind gvk,
        string? plural = null,
        ResourceScope scope = ResourceScope.Namespaced,
        Type? listType = null,
        Func<T>? factory = null,
        bool? hasStatusSubresource = null)
        where T : IKubernetesObject<V1ObjectMeta>, new()
    {
        return AddKnownType(typeof(T), gvk, plural, scope, listType,
            factory is null ? static () => new T() : () => factory(), hasStatusSubresource);
    }

    public Scheme AddKnownType(
        Type type,
        GroupVersionKind gvk,
        string? plural = null,
        ResourceScope scope = ResourceScope.Namespaced,
        Type? listType = null,
        Func<IKubernetesObject<V1ObjectMeta>>? factory = null,
        bool? hasStatusSubresource = null)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (string.IsNullOrWhiteSpace(gvk.Version) || string.IsNullOrWhiteSpace(gvk.Kind))
        {
            throw new ArgumentException($"GVK '{gvk}' must have non-empty Version and Kind.", nameof(gvk));
        }

        var gvr = gvk.GroupVersion.WithResource(KubeInflector.ResolveResourcePlural(gvk.Kind, plural));
        var entry = new SchemeEntry(gvk, gvr, type, scope, listType, factory,
            hasStatusSubresource ?? type.GetCustomAttribute<KubebuilderSubresourceStatusAttribute>() is not null);
        Func<IKubernetesObject>? objectFactory = factory is null ? null : () => entry.CreateInstance();

        lock (_gate)
        {
            if (_byType.TryGetValue(type, out var oldType)) Remove(oldType);
            if (_byGvk.TryGetValue(gvk, out var oldKind)) Remove(oldKind);
            if (_byGvr.TryGetValue(gvr, out var oldResource)) Remove(oldResource);
            _byType[type] = entry;
            _byGvk[gvk] = entry;
            _byGvr[gvr] = entry;
            RegisterObjectMappingLocked(new ObjectRegistration(gvk, type, objectFactory, IsUnversioned: false));
            EnsureSelfConversionLocked(type);
        }
        return this;
    }

    /// <summary>
    /// Registers a Kubernetes object type (including list types, meta types, or additional GVK aliases
    /// for an existing CLR type) without creating a REST resource entry in <see cref="AllEntries"/>.
    /// </summary>
    public Scheme AddKnownObjectType<T>(GroupVersionKind gvk, Func<T>? factory = null)
        where T : IKubernetesObject, new() =>
        AddKnownObjectType(typeof(T), gvk, factory is null ? static () => new T() : () => factory());

    /// <summary>
    /// Registers a Kubernetes object type (including list types, meta types, or additional GVK aliases)
    /// without creating a REST resource entry in <see cref="AllEntries"/>.
    /// </summary>
    public Scheme AddKnownObjectType(Type type, GroupVersionKind gvk, Func<IKubernetesObject>? factory = null)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (!typeof(IKubernetesObject).IsAssignableFrom(type))
        {
            throw new ArgumentException($"Type '{type.FullName}' must implement {nameof(IKubernetesObject)}.", nameof(type));
        }

        if (string.IsNullOrWhiteSpace(gvk.Version) || string.IsNullOrWhiteSpace(gvk.Kind))
        {
            throw new ArgumentException($"GVK '{gvk}' must have non-empty Version and Kind.", nameof(gvk));
        }

        lock (_gate)
        {
            if (_objectByGvk.TryGetValue(gvk, out var existing) && existing.ClrType != type)
            {
                throw new InvalidOperationException(
                    $"Double registration of different types for {gvk}: old={existing.ClrType.FullName}, new={type.FullName} in scheme \"{Name}\".");
            }

            RegisterObjectMappingLocked(new ObjectRegistration(gvk, type, factory, IsUnversioned: false));
            EnsureSelfConversionLocked(type);
        }

        return this;
    }

    /// <summary>
    /// Registers an unversioned Kubernetes type (such as <see cref="V1Status"/> or <see cref="V1APIGroup"/>)
    /// that is serialized in its declared version without conversion during <see cref="ConvertToVersion"/>.
    /// Mirrors <c>Scheme.AddUnversionedTypes</c>.
    /// </summary>
    public Scheme AddUnversionedType<T>(GroupVersion version, string? kind = null, Func<T>? factory = null)
        where T : IKubernetesObject, new()
    {
        var resolvedKind = string.IsNullOrWhiteSpace(kind)
            ? FirstNonBlank(typeof(T).GetCustomAttribute<KubernetesEntityAttribute>()?.Kind, typeof(T).Name)
            : kind;
        return AddUnversionedType(typeof(T), version.WithKind(resolvedKind),
            factory is null ? static () => new T() : () => factory());
    }

    /// <summary>
    /// Registers an unversioned Kubernetes type at <paramref name="gvk"/>.
    /// </summary>
    public Scheme AddUnversionedType(Type type, GroupVersionKind gvk, Func<IKubernetesObject>? factory = null)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (!typeof(IKubernetesObject).IsAssignableFrom(type))
        {
            throw new ArgumentException($"Type '{type.FullName}' must implement {nameof(IKubernetesObject)}.", nameof(type));
        }

        if (string.IsNullOrWhiteSpace(gvk.Version) || string.IsNullOrWhiteSpace(gvk.Kind))
        {
            throw new ArgumentException($"GVK '{gvk}' must have non-empty Version and Kind.", nameof(gvk));
        }

        lock (_gate)
        {
            if (_unversionedKinds.TryGetValue(gvk.Kind, out var existingKind) && existingKind.ClrType != type)
            {
                throw new InvalidOperationException(
                    $"{existingKind.ClrType.FullName} has already been registered as unversioned kind \"{gvk}\" - kind name must be unique in scheme \"{Name}\".");
            }

            if (_objectByGvk.TryGetValue(gvk, out var existingGvk) && existingGvk.ClrType != type)
            {
                throw new InvalidOperationException(
                    $"Double registration of different types for {gvk}: old={existingGvk.ClrType.FullName}, new={type.FullName} in scheme \"{Name}\".");
            }

            var registration = new ObjectRegistration(gvk, type, factory, IsUnversioned: true);
            RegisterObjectMappingLocked(registration);
            _unversionedTypes[type] = gvk;
            _unversionedKinds[gvk.Kind] = registration;
            EnsureSelfConversionLocked(type);
        }

        return this;
    }

    private void Remove(SchemeEntry entry)
    {
        _byType.Remove(entry.ClrType);
        _byGvk.Remove(entry.Gvk);
        _byGvr.Remove(entry.Gvr);

        if (_objectByGvk.TryGetValue(entry.Gvk, out var reg) && reg.ClrType == entry.ClrType)
        {
            _objectByGvk.Remove(entry.Gvk);
        }

        if (_objectByType.TryGetValue(entry.ClrType, out var gvks))
        {
            gvks.Remove(entry.Gvk);
            if (gvks.Count == 0)
            {
                _objectByType.Remove(entry.ClrType);
            }
        }
    }

    private void RegisterObjectMappingLocked(ObjectRegistration registration)
    {
        AddObservedVersionLocked(registration.Gvk.GroupVersion);
        _objectByGvk[registration.Gvk] = registration;
        if (!_objectByType.TryGetValue(registration.ClrType, out var list))
        {
            list = [];
            _objectByType[registration.ClrType] = list;
        }

        if (!list.Contains(registration.Gvk))
        {
            list.Add(registration.Gvk);
        }
    }

    private void AddObservedVersionLocked(GroupVersion version)
    {
        if (string.IsNullOrEmpty(version.Version) ||
            string.Equals(version.Version, GroupVersion.InternalVersion, StringComparison.Ordinal))
        {
            return;
        }

        if (!_observedVersions.Contains(version))
        {
            _observedVersions.Add(version);
        }
    }

    private void EnsureSelfConversionLocked(Type type)
    {
        if (!typeof(IKubernetesObject).IsAssignableFrom(type))
        {
            return;
        }

        _generatedConversions.TryAdd((type, type), static (src, dst, _) =>
            CopyIntoSameType((IKubernetesObject)src, (IKubernetesObject)dst));
    }

    public Scheme AddKnownTypes(GroupVersion groupVersion, params Type[] types)
    {
        foreach (var type in types)
        {
            RegisterAttributedType(type, groupVersion);
        }
        return this;
    }

    public Scheme AddKnownType<T>(Func<T>? factory = null, bool? hasStatusSubresource = null)
        where T : IKubernetesObject<V1ObjectMeta>, new() =>
        RegisterAttributedType(typeof(T), null, factory is null ? static () => new T() : () => factory(), hasStatusSubresource);

    private Scheme RegisterAttributedType(Type type, GroupVersion? groupVersion,
        Func<IKubernetesObject<V1ObjectMeta>>? factory = null,
        bool? hasStatusSubresource = null)
    {
        var resource = type.GetCustomAttribute<KubebuilderResourceAttribute>();
        var entity = type.GetCustomAttribute<KubernetesEntityAttribute>();
        if (groupVersion is null && resource is null && entity is null)
        {
            throw new InvalidOperationException(
                $"Type '{type.FullName}' has neither [KubebuilderResource] nor [KubernetesEntity]. Use the overload accepting GroupVersionKind.");
        }

        var group = FirstNonBlank(resource?.Group, groupVersion?.Group, entity?.Group);
        var version = FirstNonBlank(resource?.Version, groupVersion?.Version, entity?.ApiVersion);
        var kind = FirstNonBlank(resource?.Kind, entity?.Kind, type.Name);
        var plural = KubeInflector.ResolveResourcePlural(kind, resource?.Plural, FirstNonBlank(resource?.Path, entity?.PluralName));
        return AddKnownType(type, new(group, version, kind), plural, resource?.ScopeValue ?? InferDefaultScope(group, kind),
            factory: factory, hasStatusSubresource: hasStatusSubresource);
    }

    internal static string FirstNonBlank(params string?[] candidates) =>
        candidates.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? string.Empty;

    // -------------------------------------------------------------------------
    // Explicit AOT-safe Conversion Registration
    // -------------------------------------------------------------------------

    /// <summary>
    /// Registers a manual conversion function from <typeparamref name="TSource"/> to <typeparamref name="TTarget"/>.
    /// Manual conversions take precedence over generated conversions.
    /// Mirrors <c>Scheme.AddConversionFunc</c>.
    /// </summary>
    public Scheme AddConversionFunc<TSource, TTarget>(ConversionFunc<TSource, TTarget> convert)
        where TSource : notnull
        where TTarget : notnull
    {
        ArgumentNullException.ThrowIfNull(convert);
        return AddConversionFunc(typeof(TSource), typeof(TTarget), (src, dst, scope) =>
            convert((TSource)src, (TTarget)dst, scope));
    }

    /// <summary>
    /// Registers a manual untyped conversion function from <paramref name="sourceType"/> to <paramref name="targetType"/>.
    /// Manual conversions take precedence over generated conversions.
    /// </summary>
    public Scheme AddConversionFunc(Type sourceType, Type targetType, UntypedConversionFunc convert)
    {
        ArgumentNullException.ThrowIfNull(sourceType);
        ArgumentNullException.ThrowIfNull(targetType);
        ArgumentNullException.ThrowIfNull(convert);
        lock (_gate)
        {
            _manualConversions[(sourceType, targetType)] = convert;
        }
        return this;
    }

    /// <summary>
    /// Registers a generated conversion function from <typeparamref name="TSource"/> to <typeparamref name="TTarget"/>.
    /// Manual conversions registered via <see cref="AddConversionFunc{TSource, TTarget}"/> override generated ones.
    /// Mirrors <c>Scheme.AddGeneratedConversionFunc</c>.
    /// </summary>
    public Scheme AddGeneratedConversionFunc<TSource, TTarget>(ConversionFunc<TSource, TTarget> convert)
        where TSource : notnull
        where TTarget : notnull
    {
        ArgumentNullException.ThrowIfNull(convert);
        return AddGeneratedConversionFunc(typeof(TSource), typeof(TTarget), (src, dst, scope) =>
            convert((TSource)src, (TTarget)dst, scope));
    }

    /// <summary>
    /// Registers a generated untyped conversion function from <paramref name="sourceType"/> to <paramref name="targetType"/>.
    /// </summary>
    public Scheme AddGeneratedConversionFunc(Type sourceType, Type targetType, UntypedConversionFunc convert)
    {
        ArgumentNullException.ThrowIfNull(sourceType);
        ArgumentNullException.ThrowIfNull(targetType);
        ArgumentNullException.ThrowIfNull(convert);
        lock (_gate)
        {
            _generatedConversions[(sourceType, targetType)] = convert;
        }
        return this;
    }

    /// <summary>
    /// Registers a pair of types whose conversion is explicitly a no-op.
    /// Mirrors <c>Scheme.AddIgnoredConversionType</c>.
    /// </summary>
    public Scheme AddIgnoredConversion<TSource, TTarget>() =>
        AddIgnoredConversion(typeof(TSource), typeof(TTarget));

    /// <summary>
    /// Registers a pair of types whose conversion is explicitly a no-op.
    /// </summary>
    public Scheme AddIgnoredConversion(Type sourceType, Type targetType)
    {
        ArgumentNullException.ThrowIfNull(sourceType);
        ArgumentNullException.ThrowIfNull(targetType);
        lock (_gate)
        {
            _ignoredConversions.Add((sourceType, targetType));
        }
        return this;
    }

    // -------------------------------------------------------------------------
    // Defaulting Registration & Execution
    // -------------------------------------------------------------------------

    /// <summary>
    /// Registers a type-specific defaulting callback invoked by <see cref="Default"/>.
    /// Later registrations for the same type replace earlier ones.
    /// Mirrors <c>Scheme.AddTypeDefaultingFunc</c>.
    /// </summary>
    public Scheme AddTypeDefaultingFunc<T>(Action<T> defaulter)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(defaulter);
        return AddTypeDefaultingFunc(typeof(T), obj => defaulter((T)obj));
    }

    /// <summary>
    /// Registers a defaulting callback for <paramref name="type"/>.
    /// </summary>
    public Scheme AddTypeDefaultingFunc(Type type, Action<object> defaulter)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(defaulter);
        lock (_gate)
        {
            _defaulterFuncs[type] = defaulter;
        }
        return this;
    }

    public bool HasDefaultingFunc<T>() => HasDefaultingFunc(typeof(T));

    public bool HasDefaultingFunc(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        lock (_gate)
        {
            return _defaulterFuncs.ContainsKey(type);
        }
    }

    /// <summary>
    /// Applies any registered defaulting function for the runtime type of <paramref name="obj"/>.
    /// Mirrors <c>Scheme.Default</c>.
    /// </summary>
    public void Default(object obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        Action<object>? defaulter;
        lock (_gate)
        {
            _defaulterFuncs.TryGetValue(obj.GetType(), out defaulter);
        }

        defaulter?.Invoke(obj);
    }

    // -------------------------------------------------------------------------
    // Field-Label Conversion
    // -------------------------------------------------------------------------

    /// <summary>
    /// Registers a field selector label conversion function for <paramref name="gvk"/>.
    /// Mirrors <c>Scheme.AddFieldLabelConversionFunc</c>.
    /// </summary>
    public Scheme AddFieldLabelConversionFunc(GroupVersionKind gvk, FieldLabelConversionFunc conversionFunc)
    {
        ArgumentNullException.ThrowIfNull(conversionFunc);
        lock (_gate)
        {
            _fieldLabelConversions[gvk] = conversionFunc;
        }
        return this;
    }

    /// <summary>
    /// Converts a field selector label and value for <paramref name="gvk"/>, falling back to
    /// <see cref="DefaultMetaV1FieldSelectorConversion"/> when no custom function is registered.
    /// Mirrors <c>Scheme.ConvertFieldLabel</c>.
    /// </summary>
    public (string Label, string Value) ConvertFieldLabel(GroupVersionKind gvk, string label, string value)
    {
        FieldLabelConversionFunc? func;
        lock (_gate)
        {
            _fieldLabelConversions.TryGetValue(gvk, out func);
        }

        return func is not null
            ? func(label, value)
            : DefaultMetaV1FieldSelectorConversion(label, value);
    }

    /// <summary>
    /// Default Kubernetes meta/v1 field selector conversion accepting only <c>metadata.name</c>
    /// and <c>metadata.namespace</c>. Mirrors <c>runtime.DefaultMetaV1FieldSelectorConversion</c>.
    /// </summary>
    public static (string Label, string Value) DefaultMetaV1FieldSelectorConversion(string label, string value) =>
        label switch
        {
            "metadata.name" or "metadata.namespace" => (label, value),
            _ => throw new NotSupportedException(
                $"\"{label}\" is not a known field selector: only \"metadata.name\", \"metadata.namespace\"")
        };

    // -------------------------------------------------------------------------
    // Conversion Execution (Convert, ConvertToVersion, UnsafeConvertToVersion)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Converts <paramref name="source"/> into <paramref name="target"/>, supporting explicit registered
    /// conversions (including unregistered nested types), <see cref="UnstructuredObject"/> conversions,
    /// and contextual nested conversion scopes. Mirrors <c>Scheme.Convert</c>.
    /// </summary>
    public void Convert(object source, object target, object? context = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);

        if (source is UnstructuredObject uIn && target is UnstructuredObject uOut)
        {
            // Upstream semantics: Unstructured-to-Unstructured shares the underlying content map.
            uOut.Content = uIn.Content;
            return;
        }

        if (target is UnstructuredObject unstructuredTarget)
        {
            if (source is not IKubernetesObject obj)
            {
                throw new SchemeConversionException(
                    $"Unable to convert object type '{source.GetType().FullName}' to UnstructuredObject; source must implement {nameof(IKubernetesObject)}.",
                    source.GetType(), typeof(UnstructuredObject));
            }

            var (gvks, unversioned) = ObjectKinds(obj);
            var gvk = gvks[0];
            if (unversioned || !string.Equals(gvk.Version, GroupVersion.InternalVersion, StringComparison.Ordinal))
            {
                unstructuredTarget.Content = SerializeToJsonObject(obj);
                unstructuredTarget.GroupVersionKind = gvk;
                return;
            }

            if (context is not IGroupVersioner preferredTarget)
            {
                throw new SchemeConversionException(
                    $"Unable to convert the internal object type '{source.GetType().FullName}' to UnstructuredObject without providing a preferred {nameof(IGroupVersioner)} in context.",
                    source.GetType(), typeof(UnstructuredObject));
            }

            var versioned = UnsafeConvertToVersion(obj, preferredTarget);
            unstructuredTarget.Content = SerializeToJsonObject(versioned);
            return;
        }

        if (source is UnstructuredObject unstructuredSource)
        {
            source = UnstructuredToTyped(unstructuredSource);
        }

        ConvertCore(source, target, new ConversionMeta(context));
    }

    /// <summary>
    /// Converts <paramref name="source"/> to the version selected by <paramref name="target"/>,
    /// performing a safe deep-copy so mutations to the returned object never affect <paramref name="source"/>.
    /// Mirrors <c>Scheme.ConvertToVersion</c>.
    /// </summary>
    public IKubernetesObject ConvertToVersion(IKubernetesObject source, IGroupVersioner target) =>
        ConvertToVersionCore(safeCopy: true, source, target);

    /// <summary>
    /// Strongly-typed convenience overload of <see cref="ConvertToVersion(IKubernetesObject, IGroupVersioner)"/>.
    /// </summary>
    public T ConvertToVersion<T>(IKubernetesObject source, IGroupVersioner target)
        where T : class, IKubernetesObject
    {
        var converted = ConvertToVersion(source, target);
        if (converted is T typed)
        {
            return typed;
        }

        throw new SchemeConversionException(
            $"Converted object has runtime type '{converted.GetType().FullName}', expected '{typeof(T).FullName}'.",
            source.GetType(), typeof(T));
    }

    /// <summary>
    /// Converts <paramref name="source"/> to the version selected by <paramref name="target"/>
    /// without guaranteeing isolation from <paramref name="source"/>.
    /// Mirrors <c>Scheme.UnsafeConvertToVersion</c>.
    /// </summary>
    public IKubernetesObject UnsafeConvertToVersion(IKubernetesObject source, IGroupVersioner target) =>
        ConvertToVersionCore(safeCopy: false, source, target);

    private IKubernetesObject ConvertToVersionCore(bool safeCopy, IKubernetesObject source, IGroupVersioner target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);

        var fromUnstructured = false;
        if (source is UnstructuredObject u)
        {
            source = UnstructuredToTyped(u);
            fromUnstructured = true;
        }

        var sourceType = source.GetType();
        IReadOnlyList<GroupVersionKind> kinds;
        bool isUnversioned;
        GroupVersionKind unversionedGvk;

        lock (_gate)
        {
            if (!_objectByType.TryGetValue(sourceType, out var registered) || registered.Count == 0)
            {
                throw SchemeNotRegisteredException.ForType(Name, sourceType);
            }

            kinds = [.. registered];
            isUnversioned = _unversionedTypes.TryGetValue(sourceType, out unversionedGvk);
        }

        if (!target.TryGetTargetGvk(kinds, out var targetGvk))
        {
            if (isUnversioned)
            {
                var chosen = target.TryGetTargetGvk([unversionedGvk], out var matched) ? matched : unversionedGvk;
                return CopyAndSetTargetKind(safeCopy && !fromUnstructured, source, chosen);
            }

            throw SchemeNotRegisteredException.ForTarget(Name, sourceType, target);
        }

        // Target selects the same GVK as the input type: copy (if safeCopy) and stamp GVK.
        for (var i = 0; i < kinds.Count; i++)
        {
            if (kinds[i] == targetGvk)
            {
                return CopyAndSetTargetKind(safeCopy && !fromUnstructured, source, targetGvk);
            }
        }

        if (isUnversioned)
        {
            var chosen = target.TryGetTargetGvk([unversionedGvk], out var matched) ? matched : unversionedGvk;
            return CopyAndSetTargetKind(safeCopy && !fromUnstructured, source, chosen);
        }

        var output = New(targetGvk);
        var inputForConversion = safeCopy && !fromUnstructured ? DeepCopyObject(source) : source;
        ConvertCore(inputForConversion, output, new ConversionMeta(target));
        SetTargetKind(output, targetGvk);
        return output;
    }

    private void ConvertCore(object source, object target, ConversionMeta meta)
    {
        var pair = (source.GetType(), target.GetType());
        UntypedConversionFunc? fn;
        bool ignored;
        lock (_gate)
        {
            ignored = _ignoredConversions.Contains(pair);
            if (!ignored)
            {
                if (!_manualConversions.TryGetValue(pair, out fn))
                {
                    _generatedConversions.TryGetValue(pair, out fn);
                }
            }
            else
            {
                fn = null;
            }
        }

        if (ignored)
        {
            return;
        }

        if (fn is null)
        {
            throw SchemeConversionException.UnknownConversion(pair.Item1, pair.Item2);
        }

        fn(source, target, new ConversionScope(this, meta));
    }

    private IKubernetesObject UnstructuredToTyped(UnstructuredObject unstructured)
    {
        var (gvks, _) = ObjectKinds(unstructured);
        var targetGvk = gvks[0];
        var prototype = New(targetGvk);
        var targetType = prototype.GetType();
        var json = unstructured.ToJson();
        var deserialized = KubeJsonSerializer.Deserialize(json, targetType) as IKubernetesObject
            ?? throw new SchemeConversionException(
                $"Unable to convert UnstructuredObject to {targetGvk} ('{targetType.FullName}').",
                typeof(UnstructuredObject), targetType);
        return deserialized;
    }

    private static JsonObject SerializeToJsonObject(IKubernetesObject obj)
    {
        var info = KubeJsonSerializer.GetTypeInfo(obj.GetType());
        var node = JsonSerializer.SerializeToNode(obj, info);
        return node as JsonObject ?? throw new SchemeConversionException(
            $"Serialized '{obj.GetType().FullName}' did not produce a JSON object.",
            obj.GetType(), typeof(UnstructuredObject));
    }

    private static IKubernetesObject CopyAndSetTargetKind(bool copy, IKubernetesObject obj, GroupVersionKind kind)
    {
        if (copy)
        {
            obj = DeepCopyObject(obj);
        }

        SetTargetKind(obj, kind);
        return obj;
    }

    private static void SetTargetKind(IKubernetesObject obj, GroupVersionKind kind)
    {
        if (string.Equals(kind.Version, GroupVersion.InternalVersion, StringComparison.Ordinal))
        {
            obj.ApiVersion = string.Empty;
            obj.Kind = string.Empty;
            return;
        }

        obj.ApiVersion = kind.ApiVersion;
        obj.Kind = kind.Kind;
    }

    internal static IKubernetesObject DeepCopyObject(IKubernetesObject obj)
    {
        if (obj is IDeepCopyable copyable)
        {
            return (IKubernetesObject)copyable.DeepCopyObject();
        }

        var type = obj.GetType();
        var json = KubeJsonSerializer.Serialize(obj, type);
        return KubeJsonSerializer.Deserialize(json, type) as IKubernetesObject
            ?? throw new InvalidOperationException($"Failed to deep copy '{type.FullName}'.");
    }

    private static void CopyIntoSameType(IKubernetesObject source, IKubernetesObject target)
    {
        if (ReferenceEquals(source, target))
        {
            return;
        }

        if (source is UnstructuredObject uSrc && target is UnstructuredObject uDst)
        {
            uDst.Content = uSrc.Content.DeepClone().AsObject();
            return;
        }

        var copy = DeepCopyObject(source);
        if (copy is V1Status statusCopy && target is V1Status statusDst)
        {
            statusDst.ApiVersion = statusCopy.ApiVersion;
            statusDst.Kind = statusCopy.Kind;
            statusDst.Metadata = statusCopy.Metadata;
            statusDst.Status = statusCopy.Status;
            statusDst.Message = statusCopy.Message;
            statusDst.Reason = statusCopy.Reason;
            statusDst.Details = statusCopy.Details;
            statusDst.Code = statusCopy.Code;
            return;
        }

        var typeInfo = KubeJsonSerializer.GetTypeInfo(source.GetType());
        if (typeInfo.Kind != JsonTypeInfoKind.Object)
        {
            throw new SchemeConversionException(
                $"Same-type copy for '{source.GetType().FullName}' requires JSON object metadata or an explicit conversion function.",
                source.GetType(), target.GetType());
        }

        KubeJsonSerializer.CopyProperties(copy, target);
    }

    // -------------------------------------------------------------------------
    // ObjectTyper, ObjectCreater & Version Priority Queries
    // -------------------------------------------------------------------------

    /// <summary>
    /// Returns true if this scheme recognizes <paramref name="gvk"/>.
    /// Mirrors <c>Scheme.Recognizes</c>.
    /// </summary>
    public bool Recognizes(GroupVersionKind gvk)
    {
        lock (_gate)
        {
            return _objectByGvk.ContainsKey(gvk) || _byGvk.ContainsKey(gvk);
        }
    }

    /// <summary>
    /// Instantiates a new Kubernetes object for <paramref name="gvk"/> using its registered AOT-safe factory.
    /// Mirrors <c>Scheme.New</c>.
    /// </summary>
    public IKubernetesObject New(GroupVersionKind gvk)
    {
        ObjectRegistration? registration;
        lock (_gate)
        {
            if (!_objectByGvk.TryGetValue(gvk, out registration))
            {
                _unversionedKinds.TryGetValue(gvk.Kind, out registration);
            }
        }

        if (registration is null)
        {
            throw SchemeNotRegisteredException.ForKind(Name, gvk);
        }

        return registration.CreateInstance();
    }

    /// <summary>
    /// Returns all registered <see cref="GroupVersionKind"/>s for <paramref name="obj"/> and whether
    /// its type is unversioned. For <see cref="UnstructuredObject"/>, validates and returns its declared GVK.
    /// Mirrors <c>Scheme.ObjectKinds</c>.
    /// </summary>
    public (IReadOnlyList<GroupVersionKind> Kinds, bool IsUnversioned) ObjectKinds(IKubernetesObject obj)
    {
        ArgumentNullException.ThrowIfNull(obj);

        if (obj is UnstructuredObject unstructured)
        {
            var gvk = unstructured.GroupVersionKind;
            if (string.IsNullOrEmpty(gvk.Kind))
            {
                throw new MissingKindException("unstructured object has no kind");
            }
            if (string.IsNullOrEmpty(gvk.Version))
            {
                throw new MissingVersionException("unstructured object has no version");
            }

            return ([gvk], false);
        }

        var type = obj.GetType();
        lock (_gate)
        {
            if (!_objectByType.TryGetValue(type, out var gvks) || gvks.Count == 0)
            {
                throw SchemeNotRegisteredException.ForType(Name, type);
            }

            var isUnversioned = _unversionedTypes.ContainsKey(type);
            return ([.. gvks], isUnversioned);
        }
    }

    /// <summary>
    /// Returns whether <paramref name="obj"/>'s CLR type is registered as unversioned.
    /// </summary>
    public bool IsUnversioned(IKubernetesObject obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        lock (_gate)
        {
            return _unversionedTypes.ContainsKey(obj.GetType());
        }
    }

    /// <summary>
    /// Sets explicit version priority order for a single API group.
    /// Mirrors <c>Scheme.SetVersionPriority</c>.
    /// </summary>
    public Scheme SetVersionPriority(params GroupVersion[] versions)
    {
        ArgumentNullException.ThrowIfNull(versions);
        string? group = null;
        var order = new List<string>(versions.Length);
        foreach (var version in versions)
        {
            if (string.IsNullOrEmpty(version.Version) ||
                string.Equals(version.Version, GroupVersion.InternalVersion, StringComparison.Ordinal))
            {
                throw new ArgumentException($"Internal or empty versions cannot be prioritized: '{version}'.", nameof(versions));
            }

            if (group is null)
            {
                group = version.Group;
            }
            else if (!string.Equals(group, version.Group, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"Must register version priority for exactly one group: got '{group}' and '{version.Group}'.",
                    nameof(versions));
            }

            order.Add(version.Version);
        }

        if (group is null)
        {
            throw new ArgumentException("At least one GroupVersion is required.", nameof(versions));
        }

        lock (_gate)
        {
            _versionPriority[group] = order;
        }
        return this;
    }

    /// <summary>
    /// Returns registered versions for <paramref name="group"/> in priority order.
    /// Mirrors <c>Scheme.PrioritizedVersionsForGroup</c>.
    /// </summary>
    public IReadOnlyList<GroupVersion> PrioritizedVersionsForGroup(string group)
    {
        group ??= string.Empty;
        lock (_gate)
        {
            return PrioritizedVersionsForGroupLocked(group);
        }
    }

    private List<GroupVersion> PrioritizedVersionsForGroupLocked(string group)
    {
        var result = new List<GroupVersion>();
        if (_versionPriority.TryGetValue(group, out var prioritized))
        {
            foreach (var version in prioritized)
            {
                result.Add(new GroupVersion(group, version));
            }
        }

        foreach (var observed in _observedVersions)
        {
            if (observed.Group == group && !result.Contains(observed))
            {
                result.Add(observed);
            }
        }

        return result;
    }

    /// <summary>
    /// Returns available versions for <paramref name="groupKind"/> in priority order.
    /// Mirrors <c>Scheme.VersionsForGroupKind</c>.
    /// </summary>
    public IReadOnlyList<GroupVersion> VersionsForGroupKind(GroupKind groupKind)
    {
        lock (_gate)
        {
            var available = new HashSet<GroupVersion>();
            foreach (var gvk in _objectByGvk.Keys)
            {
                if (gvk.GroupKind == groupKind)
                {
                    available.Add(gvk.GroupVersion);
                }
            }

            var result = new List<GroupVersion>();
            foreach (var version in PrioritizedVersionsForGroupLocked(groupKind.Group))
            {
                if (available.Contains(version))
                {
                    result.Add(version);
                }
            }

            return result;
        }
    }

    public bool IsGroupRegistered(string group)
    {
        group ??= string.Empty;
        lock (_gate)
        {
            return _observedVersions.Any(v => v.Group == group);
        }
    }

    public bool IsVersionRegistered(GroupVersion version)
    {
        lock (_gate)
        {
            return _observedVersions.Contains(version);
        }
    }

    public bool TryGetEntry(Type type, [NotNullWhen(true)] out SchemeEntry? entry)
    {
        lock (_gate) return _byType.TryGetValue(type, out entry);
    }

    public bool TryGetEntry(GroupVersionKind gvk, [NotNullWhen(true)] out SchemeEntry? entry)
    {
        lock (_gate) return _byGvk.TryGetValue(gvk, out entry);
    }

    public bool TryGetEntry(GroupVersionResource gvr, [NotNullWhen(true)] out SchemeEntry? entry)
    {
        lock (_gate) return _byGvr.TryGetValue(gvr, out entry);
    }

    public bool TryGetGvk(Type type, out GroupVersionKind gvk)
    {
        lock (_gate)
        {
            if (_byType.TryGetValue(type, out var entry))
            {
                gvk = entry.Gvk;
                return true;
            }

            if (_objectByType.TryGetValue(type, out var gvks) && gvks.Count > 0)
            {
                gvk = gvks[0];
                return true;
            }
        }

        gvk = default;
        return false;
    }

    public GroupVersionKind GetGvk<T>() => GetGvk(typeof(T));

    public GroupVersionKind GetGvk(Type type)
    {
        if (TryGetGvk(type, out var gvk))
        {
            return gvk;
        }

        throw new KeyNotFoundException($"Type '{type.FullName}' is not registered in Scheme.");
    }

    public bool TryGetGvr(GroupVersionKind gvk, out GroupVersionResource gvr)
    {
        if (TryGetEntry(gvk, out var entry))
        {
            gvr = entry.Gvr;
            return true;
        }

        gvr = default;
        return false;
    }

    public GroupVersionResource GetGvr<T>() => GetGvr(typeof(T));

    public GroupVersionResource GetGvr(Type type)
    {
        if (TryGetEntry(type, out var entry))
        {
            return entry.Gvr;
        }

        throw new KeyNotFoundException($"Type '{type.FullName}' is not registered in Scheme.");
    }

    public bool TryGetType(GroupVersionKind gvk, out Type? type)
    {
        lock (_gate)
        {
            if (_byGvk.TryGetValue(gvk, out var entry))
            {
                type = entry.ClrType;
                return true;
            }

            if (_objectByGvk.TryGetValue(gvk, out var reg))
            {
                type = reg.ClrType;
                return true;
            }
        }

        type = null;
        return false;
    }

    public bool IsNamespaced<T>() => IsNamespaced(typeof(T));

    public bool IsNamespaced(Type type)
    {
        if (TryGetEntry(type, out var entry))
        {
            return entry.Scope == ResourceScope.Namespaced;
        }

        throw new KeyNotFoundException($"Type '{type.FullName}' is not registered in Scheme.");
    }

    public bool IsNamespaced(GroupVersionKind gvk)
    {
        if (TryGetEntry(gvk, out var entry))
        {
            return entry.Scope == ResourceScope.Namespaced;
        }

        throw new KeyNotFoundException($"GVK '{gvk}' is not registered in Scheme.");
    }

    public void EnsureTypeMeta(IKubernetesObject obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        if (TryGetGvk(obj.GetType(), out var gvk))
        {
            if (string.IsNullOrEmpty(obj.ApiVersion))
            {
                obj.ApiVersion = gvk.ApiVersion;
            }

            if (string.IsNullOrEmpty(obj.Kind))
            {
                obj.Kind = gvk.Kind;
            }
        }
    }
}

/// <summary>
/// Collects registration callbacks for a Kubernetes API GroupVersion (mirrors controller-runtime's scheme.Builder).
/// </summary>
public sealed partial class SchemeBuilder(GroupVersion groupVersion)
{
    private readonly List<Action<Scheme>> _registrations = [];

    public GroupVersion GroupVersion { get; } = groupVersion;

    public SchemeBuilder Register(Action<Scheme> registerAction)
    {
        ArgumentNullException.ThrowIfNull(registerAction);
        _registrations.Add(registerAction);
        return this;
    }

    public SchemeBuilder Register<T>(string? plural = null, ResourceScope scope = ResourceScope.Namespaced,
        Func<T>? factory = null,
        bool? hasStatusSubresource = null)
        where T : IKubernetesObject<V1ObjectMeta>, new()
    {
        _registrations.Add(scheme =>
        {
            var type = typeof(T);
            var resAttr = type.GetCustomAttribute<KubebuilderResourceAttribute>();
            var entity = type.GetCustomAttribute<KubernetesEntityAttribute>();
            var kind = Scheme.FirstNonBlank(resAttr?.Kind, entity?.Kind, type.Name);
            var resolvedPlural = KubeInflector.ResolveResourcePlural(kind, Scheme.FirstNonBlank(plural, resAttr?.Plural),
                Scheme.FirstNonBlank(resAttr?.Path, entity?.PluralName));
            scheme.AddKnownType<T>(GroupVersion.WithKind(kind), resolvedPlural, resAttr?.ScopeValue ?? scope,
                factory: factory, hasStatusSubresource: hasStatusSubresource);
        });
        return this;
    }

    public Scheme AddToScheme(Scheme scheme)
    {
        ArgumentNullException.ThrowIfNull(scheme);
        foreach (var registration in _registrations)
        {
            registration(scheme);
        }

        return scheme;
    }
}
