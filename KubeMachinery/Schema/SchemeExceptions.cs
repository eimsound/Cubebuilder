using System.Text;

namespace KubeMachinery.Schema;

/// <summary>
/// Raised when a Kubernetes type, GVK, or conversion target is not registered in a <see cref="Scheme"/>.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime.notRegisteredErr</c>.
/// </summary>
public sealed class SchemeNotRegisteredException : InvalidOperationException
{
    public string SchemeName { get; }
    public GroupVersionKind? Gvk { get; }
    public Type? ClrType { get; }
    public IGroupVersioner? Target { get; }

    private SchemeNotRegisteredException(
        string message,
        string schemeName,
        GroupVersionKind? gvk = null,
        Type? clrType = null,
        IGroupVersioner? target = null)
        : base(message)
    {
        SchemeName = schemeName;
        Gvk = gvk;
        ClrType = clrType;
        Target = target;
    }

    public static SchemeNotRegisteredException ForKind(string schemeName, GroupVersionKind gvk)
    {
        var message = string.IsNullOrEmpty(gvk.Kind)
            ? $"No version \"{gvk.GroupVersion}\" has been registered in scheme \"{schemeName}\"."
            : string.Equals(gvk.Version, GroupVersion.InternalVersion, StringComparison.Ordinal)
                ? $"No kind \"{gvk.Kind}\" is registered for the internal version of group \"{gvk.Group}\" in scheme \"{schemeName}\"."
                : $"No kind \"{gvk.Kind}\" is registered for version \"{gvk.GroupVersion}\" in scheme \"{schemeName}\".";
        return new SchemeNotRegisteredException(message, schemeName, gvk: gvk);
    }

    public static SchemeNotRegisteredException ForType(string schemeName, Type clrType) =>
        new($"No kind is registered for the type {clrType.FullName} in scheme \"{schemeName}\".",
            schemeName, clrType: clrType);

    public static SchemeNotRegisteredException ForTarget(string schemeName, Type clrType, IGroupVersioner target) =>
        new($"{clrType.FullName} is not suitable for converting to \"{target.Identifier}\" in scheme \"{schemeName}\".",
            schemeName, clrType: clrType, target: target);

    public static SchemeNotRegisteredException ForTarget(string schemeName, GroupVersionKind gvk, IGroupVersioner target) =>
        new($"\"{gvk.GroupVersion}\" is not suitable for converting to \"{target.Identifier}\" in scheme \"{schemeName}\".",
            schemeName, gvk: gvk, target: target);
}

/// <summary>
/// Raised when a Kubernetes object or serialized payload is missing its <c>kind</c> field.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime.missingKindErr</c>.
/// </summary>
public sealed class MissingKindException(string detail)
    : FormatException($"Object 'Kind' is missing in '{detail}'.");

/// <summary>
/// Raised when a Kubernetes object or serialized payload is missing its <c>apiVersion</c> field.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime.missingVersionErr</c>.
/// </summary>
public sealed class MissingVersionException(string detail)
    : FormatException($"Object 'apiVersion' is missing in '{detail}'.");

/// <summary>
/// Raised when a <see cref="Scheme"/> cannot perform a requested conversion between two types.
/// </summary>
public sealed class SchemeConversionException : NotSupportedException
{
    public Type? SourceType { get; }
    public Type? TargetType { get; }

    public SchemeConversionException(string message, Type? sourceType = null, Type? targetType = null, Exception? innerException = null)
        : base(message, innerException)
    {
        SourceType = sourceType;
        TargetType = targetType;
    }

    public static SchemeConversionException UnknownConversion(Type sourceType, Type targetType) =>
        new($"Converting ({sourceType.FullName}) to ({targetType.FullName}): unknown conversion.", sourceType, targetType);
}

/// <summary>
/// Raised by strict decoders when unknown or duplicate fields are encountered while the object
/// itself could still be decoded. Callers that treat strict violations as warnings can inspect
/// <see cref="DecodedObject"/> and <see cref="ActualGvk"/>.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime.strictDecodingError</c>.
/// </summary>
public sealed class StrictDecodingException : FormatException
{
    public IReadOnlyList<string> Errors { get; }
    public k8s.IKubernetesObject? DecodedObject { get; }
    public GroupVersionKind? ActualGvk { get; }

    public StrictDecodingException(
        IReadOnlyList<string> errors,
        k8s.IKubernetesObject? decodedObject = null,
        GroupVersionKind? actualGvk = null)
        : base(FormatMessage(errors))
    {
        ArgumentNullException.ThrowIfNull(errors);
        Errors = errors;
        DecodedObject = decodedObject;
        ActualGvk = actualGvk;
    }

    private static string FormatMessage(IReadOnlyList<string> errors)
    {
        var sb = new StringBuilder("strict decoding error: ");
        for (var i = 0; i < errors.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }
            sb.Append(errors[i]);
        }
        return sb.ToString();
    }
}
