namespace KubeMachinery.Schema;

/// <summary>
/// Carries contextual metadata through nested <see cref="Scheme"/> conversions.
/// Mirrors <c>k8s.io/apimachinery/pkg/conversion.Meta</c>.
/// </summary>
public sealed class ConversionMeta(object? context = null)
{
    /// <summary>
    /// Optional caller-supplied context (for example, the target <see cref="IGroupVersioner"/> during
    /// <see cref="Scheme.ConvertToVersion"/>).
    /// </summary>
    public object? Context { get; set; } = context;
}

/// <summary>
/// Passed to conversion functions registered on a <see cref="Scheme"/> so nested sub-objects can be
/// converted using the same scheme and <see cref="ConversionMeta"/>.
/// Mirrors <c>k8s.io/apimachinery/pkg/conversion.Scope</c>.
/// </summary>
public interface IConversionScope
{
    ConversionMeta Meta { get; }

    void Convert(object source, object target);

    void Convert<TSource, TTarget>(TSource source, TTarget target)
        where TSource : notnull
        where TTarget : notnull;
}

/// <summary>
/// Strongly-typed, AOT-safe conversion delegate between <typeparamref name="TSource"/> and <typeparamref name="TTarget"/>.
/// </summary>
public delegate void ConversionFunc<in TSource, in TTarget>(TSource source, TTarget target, IConversionScope scope);

/// <summary>
/// Untyped conversion delegate operating on object instances.
/// Mirrors <c>k8s.io/apimachinery/pkg/conversion.ConversionFunc</c>.
/// </summary>
public delegate void UntypedConversionFunc(object source, object target, IConversionScope scope);

/// <summary>
/// Converts a field selector label and value for a given <see cref="GroupVersionKind"/>.
/// Mirrors <c>k8s.io/apimachinery/pkg/runtime.FieldLabelConversionFunc</c>.
/// </summary>
public delegate (string Label, string Value) FieldLabelConversionFunc(string label, string value);
