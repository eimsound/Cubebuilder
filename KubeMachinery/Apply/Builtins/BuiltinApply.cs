using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using KubeMachinery.Serialization;

namespace KubeMachinery.Apply.Builtins;

/// <summary>Common identity and fluent object metadata for built-in apply requests.</summary>
public abstract class ResourceApplyConfiguration<T> : TypeMetaApplyConfiguration, IApplyConfiguration
    where T : ResourceApplyConfiguration<T>
{
    private protected ResourceApplyConfiguration() { }

    [JsonPropertyName("metadata")]
    public ObjectMetaApplyConfiguration? Metadata { get; set; }

    [JsonIgnore] public string? Name => Metadata?.Name;
    [JsonIgnore] public string? Namespace => Metadata?.Namespace;

    private ObjectMetaApplyConfiguration Meta => Metadata ??= new();

    public string? GetName() => Name;
    public string? GetNamespace() => Namespace;

    public new T WithKind(string? value) { Kind = value; return (T)this; }
    public new T WithApiVersion(string? value) { ApiVersion = value; return (T)this; }
    public T WithMetadata(ObjectMetaApplyConfiguration? value) { Metadata = value; return (T)this; }
    public T WithName(string? value) { Meta.WithName(value); return (T)this; }
    public T WithNamespace(string? value) { Meta.WithNamespace(value); return (T)this; }
    public T WithGenerateName(string? value) { Meta.WithGenerateName(value); return (T)this; }
    public T WithUid(string? value) { Meta.WithUid(value); return (T)this; }
    public T WithResourceVersion(string? value) { Meta.WithResourceVersion(value); return (T)this; }
    public T WithGeneration(long? value) { Meta.WithGeneration(value); return (T)this; }
    public T WithCreationTimestamp(DateTime? value) { Meta.WithCreationTimestamp(value); return (T)this; }
    public T WithDeletionTimestamp(DateTime? value) { Meta.WithDeletionTimestamp(value); return (T)this; }
    public T WithDeletionGracePeriodSeconds(long? value) { Meta.WithDeletionGracePeriodSeconds(value); return (T)this; }
    public T WithLabels(IEnumerable<KeyValuePair<string, string>>? entries) { Meta.WithLabels(entries); return (T)this; }
    public T WithAnnotations(IEnumerable<KeyValuePair<string, string>>? entries) { Meta.WithAnnotations(entries); return (T)this; }
    public T WithFinalizers(params string[] values) { Meta.WithFinalizers(values); return (T)this; }
    public T WithOwnerReferences(params OwnerReferenceApplyConfiguration[] values) { Meta.WithOwnerReferences(values); return (T)this; }
}

internal static class BuiltinApply
{
    // Triggered only by the first constructed builder. No module initializer
    // means an AOT consumer that doesn't use these bindings can trim the graph.
    static BuiltinApply() => KubeJsonSerializer.RegisterTypeInfoResolver(BuiltinApplyJsonContext.Default);
    internal static void Register() { }

    internal static List<T>? Append<T>(List<T>? list, T[] values)
    {
        foreach (var value in values)
        {
            ArgumentNullException.ThrowIfNull(value);
            (list ??= new(values.Length)).Add(value);
        }

        return list;
    }

    internal static byte[]? Append(byte[]? bytes, byte[] values) =>
        values.Length == 0 ? bytes : [.. bytes ?? [], .. values];

    internal static Dictionary<string, T>? Merge<T>(Dictionary<string, T>? map, IEnumerable<KeyValuePair<string, T>>? entries)
    {
        if (entries is null) return map;
        foreach (var (key, value) in entries)
        {
            (map ??= new(StringComparer.Ordinal))[key] = value;
        }

        return map;
    }
}

// metav1.MicroTime requires exactly six fractional digits, even on whole seconds.
internal sealed class MicroTimeConverter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        reader.GetDateTimeOffset().UtcDateTime;

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
    {
        if (value == default)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStringValue(value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture));
    }
}
