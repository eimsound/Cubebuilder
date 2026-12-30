using System.Text;
using ControllerTools.Markers;
using Microsoft.CodeAnalysis;

namespace ControllerTools.DeepCopy;

/// <summary>
/// The file-local helper class that generated DeepCopy code calls for values whose type is only known at run time.
/// </summary>
internal static class RuntimeHelpers
{
    public const string GenericCopy = "global::__DeepCopyHelpers.__DeepCopyGeneric";
    public const string ExactCopy = "global::__DeepCopyHelpers.__TryCopyExact";
    public const string ArrayCopy = "global::__DeepCopyHelpers.__DeepCopyMultiArray";
    public const string ExtensionValueCopy = "global::__DeepCopyHelpers.__DeepCopyExtensionValue";

    // Syntax discovery also sees unrelated locals. Every part of a closed helper
    // argument must be nameable in a separate file and legal in a generic call.
    internal static bool IsUsableTypeArgument(ITypeSymbol symbol)
    {
        if (symbol is IArrayTypeSymbol array)
            return IsUsableTypeArgument(array.ElementType);

        if (symbol is not INamedTypeSymbol named || named.TypeKind == TypeKind.Error ||
            named.IsUnboundGenericType || named.IsRefLikeType || named.IsStatic ||
            named.SpecialType is SpecialType.System_Void or SpecialType.System_TypedReference
                or SpecialType.System_ArgIterator or SpecialType.System_RuntimeArgumentHandle)
            return false;

        for (var current = named; current is not null; current = current.ContainingType)
        {
            if (current.IsFileLocal || (current.IsAnonymousType && !current.IsTupleType) ||
                !current.TypeArguments.All(IsUsableTypeArgument))
                return false;
        }

        return named.TypeKind != TypeKind.Interface || !named.AllInterfaces.Prepend(named)
            .Any(i => i.GetMembers().Any(m => m.IsStatic && m.IsAbstract));
    }

    private static readonly string[] Scalars =
    [
        "string", "bool", "byte", "sbyte", "short", "ushort", "int", "uint", "long", "ulong", "nint", "nuint",
        "float", "double", "decimal", "char", "global::System.Half", "global::System.Int128", "global::System.UInt128",
        "global::System.DateTime", "global::System.DateTimeOffset", "global::System.DateOnly", "global::System.TimeOnly",
        "global::System.TimeSpan", "global::System.Guid", "global::System.Uri", "global::System.Version"
    ];

    private const string Source = """
        file static class __DeepCopyHelpers
        {
            // Copies JSON-compatible extension data or converter-backed object values without symbolic flow analysis.
            [return: global::System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(value))]
            internal static object? __DeepCopyExtensionValue(object? value)
            {
                switch (value)
                {
                    case null:
                        return null;
                    case global::KubeMachinery.Schema.IDeepCopyable copyable:
                        return copyable.DeepCopyObject();
                    case {{SCALARS}} or global::System.Enum:
                        return value;
                    case global::System.Text.Json.JsonElement element:
                        return element.ValueKind == global::System.Text.Json.JsonValueKind.Undefined ? value : element.Clone();
                    case global::System.Text.Json.JsonDocument document:
                        return global::System.Text.Json.JsonDocument.Parse(document.RootElement.GetRawText());
                    case global::System.Text.Json.Nodes.JsonNode node:
                        return node.DeepClone();
                    case global::System.Array array:
                        return CopyExtensionAnyArray(array);
                    default:
                        if (TryCopyConcreteCollection<object>(value, out var concreteExt, extensionOnly: true))
                        {
                            return concreteExt;
                        }
                        return CopyExtensionCollection<object>(value) ??
        {{SCALAR_COLLECTIONS}}
                            CopyExtensionCollection<global::System.Text.Json.JsonElement>(value) ??
                            CopyExtensionCollection<global::System.Text.Json.JsonDocument>(value) ??
                            CopyExtensionCollection<global::System.Text.Json.Nodes.JsonNode>(value) ??
                            CopyExtensionCollection<global::System.Text.Json.Nodes.JsonObject>(value) ??
                            CopyExtensionCollection<global::System.Text.Json.Nodes.JsonArray>(value) ??
                            CopyExtensionCollection<global::System.Text.Json.Nodes.JsonValue>(value) ??
                            CopyExtensionCollection<global::KubeMachinery.Schema.IDeepCopyable>(value) ??
                            throw new global::System.InvalidOperationException(
                                $"Cannot deep-copy unsupported runtime value of type '{value.GetType().FullName}' inside [JsonExtensionData] or [JsonConverter] object member. " +
                                "Use JsonElement, JsonNode, primitive JSON values, or implement KubeMachinery.Schema.IDeepCopyable.");
                }
            }

            [return: global::System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(item))]
            private static TItem CopyElement<TItem>(TItem item, bool extensionOnly) =>
                extensionOnly ? (TItem)__DeepCopyExtensionValue(item)! : __DeepCopyGeneric(item);

            private static global::System.Array CopyExtensionAnyArray(global::System.Array source)
            {
                var result = (global::System.Array)source.Clone();
                if (result.Length == 0)
                {
                    return result;
                }

                var elementType = source.GetType().GetElementType();
                if (elementType is not null && !elementType.IsArray &&
                    (elementType.IsPrimitive || elementType.IsEnum || elementType == typeof(string) ||
                     elementType == typeof(decimal) || elementType == typeof(global::System.Half) ||
                     elementType == typeof(global::System.Int128) || elementType == typeof(global::System.UInt128) ||
                     elementType == typeof(global::System.Guid) || elementType == typeof(global::System.DateTime) ||
                     elementType == typeof(global::System.DateTimeOffset) || elementType == typeof(global::System.DateOnly) ||
                     elementType == typeof(global::System.TimeOnly) || elementType == typeof(global::System.TimeSpan) ||
                     elementType == typeof(global::System.Uri) || elementType == typeof(global::System.Version)))
                {
                    return result;
                }

                if (result.Rank == 1 && result.GetLowerBound(0) == 0)
                {
                    for (var i = 0; i < result.Length; i++)
                    {
                        if (result.GetValue(i) is { } item)
                        {
                            result.SetValue(__DeepCopyExtensionValue(item), i);
                        }
                    }

                    return result;
                }

                var indices = new int[result.Rank];
                for (var dimension = 0; dimension < indices.Length; dimension++)
                {
                    indices[dimension] = result.GetLowerBound(dimension);
                }

                while (true)
                {
                    if (result.GetValue(indices) is { } item)
                    {
                        result.SetValue(__DeepCopyExtensionValue(item), indices);
                    }

                    var current = indices.Length - 1;
                    while (current >= 0 && indices[current] == result.GetUpperBound(current))
                    {
                        indices[current] = result.GetLowerBound(current);
                        current--;
                    }

                    if (current < 0)
                    {
                        return result;
                    }

                    indices[current]++;
                }
            }

            // Closed generic calls keep typed collections available under Native AOT.
            // Exact matches prevent slicing derived containers or covariant arrays.
            private static object? CopyExtensionCollection<T>(object value, bool immutable = false)
            {
                var type = value.GetType();
                if (type == typeof(global::System.Collections.Generic.List<T>))
                {
                    var list = (global::System.Collections.Generic.List<T>)value;
                    return immutable ? new global::System.Collections.Generic.List<T>(list) :
                        list.ConvertAll(static item => (T)__DeepCopyExtensionValue(item)!);
                }
                if (type == typeof(global::System.Collections.Generic.HashSet<T>))
                {
                    var set = (global::System.Collections.Generic.HashSet<T>)value;
                    if (immutable) return new global::System.Collections.Generic.HashSet<T>(set, set.Comparer);
                    var copy = new global::System.Collections.Generic.HashSet<T>(set.Count, set.Comparer);
                    foreach (var item in set)
                    {
                        copy.Add((T)__DeepCopyExtensionValue(item)!);
                    }
                    return copy;
                }
                if (type == typeof(global::System.Collections.Generic.Dictionary<string, T>))
                {
                    var map = (global::System.Collections.Generic.Dictionary<string, T>)value;
                    if (immutable) return new global::System.Collections.Generic.Dictionary<string, T>(map, map.Comparer);
                    var copy = new global::System.Collections.Generic.Dictionary<string, T>(map.Count, map.Comparer);
                    foreach (var entry in map)
                    {
                        copy.Add(entry.Key, (T)__DeepCopyExtensionValue(entry.Value)!);
                    }
                    return copy;
                }
                return null;
            }

            // Dispatches on the runtime type, so that derived instances are never reduced to their static type.
            [return: global::System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(value))]
            internal static T __DeepCopyGeneric<T>(T value)
            {
                if (value is null)
                {
                    return default!;
                }

                if (TryCopyKnown(value, out var copied))
                {
                    return (T)copied;
                }

                if (TryCopyConcreteCollection<T>(value, out var concreteCollection))
                {
                    return concreteCollection!;
                }

                var runtimeType = value.GetType();
                if (typeof(T).IsInterface && TryCopyInterfaceCollection<T>(value, out var typedInterfaceCollection))
                {
                    return typedInterfaceCollection!;
                }

                if (global::KubeMachinery.Serialization.KubeJsonSerializer.TryGetTypeInfo(runtimeType, out var runtimeInfo))
                {
                    return (T)global::System.Text.Json.JsonSerializer.Deserialize(
                        global::System.Text.Json.JsonSerializer.Serialize(value, runtimeInfo), runtimeInfo)!;
                }

                if (TryCopyInterfaceCollection<T>(value, out var interfaceCollection))
                {
                    return interfaceCollection!;
                }

                if (value is global::System.Collections.IDictionary rawDict)
                {
                    var dictCopy = new global::System.Collections.Generic.Dictionary<object, object?>(rawDict.Count);
                    var enumerator = rawDict.GetEnumerator();
                    try
                    {
                        while (enumerator.MoveNext())
                        {
                            var entry = enumerator.Entry;
                            dictCopy[__DeepCopyGeneric(entry.Key)!] = __DeepCopyGeneric(entry.Value);
                        }
                    }
                    finally
                    {
                        (enumerator as global::System.IDisposable)?.Dispose();
                    }

                    if ((object)dictCopy is T asDict)
                    {
                        return asDict;
                    }
                }

                if (value is global::System.Collections.IEnumerable sequence and not string)
                {
                    var items = new global::System.Collections.Generic.List<object?>();
                    foreach (var item in sequence)
                    {
                        items.Add(__DeepCopyGeneric(item));
                    }

                    if ((object)items is T asList)
                    {
                        return asList;
                    }

                    if ((object)items.ToArray() is T asArray)
                    {
                        return asArray;
                    }
                }

                if (typeof(T) != typeof(object) &&
                    typeof(T) != runtimeType &&
                    global::KubeMachinery.Serialization.KubeJsonSerializer.TryGetTypeInfo(typeof(T), out var declaredInfo))
                {
                    return (T)global::System.Text.Json.JsonSerializer.Deserialize(
                        global::System.Text.Json.JsonSerializer.Serialize(value, declaredInfo), declaredInfo)!;
                }

                var fallbackInfo = global::KubeMachinery.Serialization.KubeJsonSerializer.GetTypeInfo(runtimeType);
                return (T)global::System.Text.Json.JsonSerializer.Deserialize(
                    global::System.Text.Json.JsonSerializer.Serialize(value, fallbackInfo), fallbackInfo)!;
            }

            internal static TArray __DeepCopyMultiArray<TArray, TElement>(TArray source, global::System.Func<TElement, TElement> copy)
                where TArray : class
            {
                var result = (global::System.Array)((global::System.Array)(object)source).Clone();
                var indices = new int[result.Rank];
                for (var dimension = 0; dimension < indices.Length; dimension++)
                {
                    if (result.GetLength(dimension) == 0)
                    {
                        return (TArray)(object)result;
                    }

                    indices[dimension] = result.GetLowerBound(dimension);
                }

                while (true)
                {
                    result.SetValue(copy((TElement)result.GetValue(indices)!), indices);

                    var current = indices.Length - 1;
                    while (current >= 0 && indices[current] == result.GetUpperBound(current))
                    {
                        indices[current] = result.GetLowerBound(current);
                        current--;
                    }

                    if (current < 0)
                    {
                        return (TArray)(object)result;
                    }

                    indices[current]++;
                }
            }

            // Inherited DeepCopyObject must not dispatch back through IDeepCopyable.
            internal static bool __TryCopyExact(object value, out object copied)
            {
        {{DIRECT_COPIES}}
                copied = null!;
                return false;
            }

            private static bool TryCopyKnown(object value, out object copied)
            {
                if (__TryCopyExact(value, out copied)) return true;
                switch (value)
                {
                    case global::KubeMachinery.Schema.IDeepCopyable copyable:
                        copied = copyable.DeepCopyObject();
                        return true;
                    case string or bool or byte or sbyte or short or ushort or int or uint or long or ulong
                        or float or double or decimal or char
                        or global::System.Half or global::System.Int128 or global::System.UInt128
                        or global::System.DateTime or global::System.DateTimeOffset
                        or global::System.DateOnly or global::System.TimeOnly
                        or global::System.TimeSpan or global::System.Guid
                        or global::System.Uri or global::System.Version
                        or global::System.Enum or global::System.Delegate:
                        copied = value;
                        return true;
                    case global::System.Text.Json.JsonElement element:
                        copied = element.ValueKind == global::System.Text.Json.JsonValueKind.Undefined ? value : element.Clone();
                        return true;
                    case global::System.Text.Json.JsonDocument document:
                        copied = global::System.Text.Json.JsonDocument.Parse(document.RootElement.GetRawText());
                        return true;
                    case global::System.Text.Json.Nodes.JsonNode node:
                        copied = node.DeepClone();
                        return true;
                    case byte[] bytes:
                        copied = bytes.Clone();
                        return true;
                    case global::System.Memory<byte> memory:
                        copied = new global::System.Memory<byte>(memory.ToArray());
                        return true;
                    case global::System.ReadOnlyMemory<byte> readOnlyMemory:
                        copied = new global::System.ReadOnlyMemory<byte>(readOnlyMemory.ToArray());
                        return true;
                    case global::System.ArraySegment<byte> segment:
                        copied = segment.Array is null
                            ? default(global::System.ArraySegment<byte>)
                            : new global::System.ArraySegment<byte>(segment.ToArray());
                        return true;
                    case global::System.Collections.Generic.Dictionary<string, object?> map
                        when map.GetType() == typeof(global::System.Collections.Generic.Dictionary<string, object?>):
                        var mapCopy = new global::System.Collections.Generic.Dictionary<string, object?>(map.Count, map.Comparer);
                        foreach (var entry in map)
                        {
                            mapCopy.Add(entry.Key, __DeepCopyGeneric(entry.Value));
                        }

                        copied = mapCopy;
                        return true;
                    case global::System.Collections.Generic.Dictionary<string, string> strMap
                        when strMap.GetType() == typeof(global::System.Collections.Generic.Dictionary<string, string>):
                        copied = new global::System.Collections.Generic.Dictionary<string, string>(strMap, strMap.Comparer);
                        return true;
                    case global::System.Collections.Generic.List<object?> list
                        when list.GetType() == typeof(global::System.Collections.Generic.List<object?>):
                        copied = list.ConvertAll(static item => __DeepCopyGeneric(item));
                        return true;
                    case global::System.Collections.Generic.List<string> strList
                        when strList.GetType() == typeof(global::System.Collections.Generic.List<string>):
                        copied = new global::System.Collections.Generic.List<string>(strList);
                        return true;
        {{KUBE_TYPES}}
                    case global::System.Array array:
                        copied = CopyAnyArray(array);
                        return true;
                    default:
                        copied = null!;
                        return false;
                }
            }

            private static global::System.Array CopyAnyArray(global::System.Array source)
            {
                var result = (global::System.Array)source.Clone();
                var elementType = source.GetType().GetElementType();
                if (elementType is not null &&
                    (elementType.IsPrimitive || elementType.IsEnum || elementType == typeof(string) ||
                     elementType == typeof(decimal) || elementType == typeof(global::System.Guid) ||
                     elementType == typeof(global::System.DateTime) || elementType == typeof(global::System.DateTimeOffset) ||
                     elementType == typeof(global::System.TimeSpan)))
                {
                    return result;
                }

                if (result.Rank == 1 && result.GetLowerBound(0) == 0)
                {
                    for (var i = 0; i < result.Length; i++)
                    {
                        if (result.GetValue(i) is { } item)
                        {
                            result.SetValue(__DeepCopyGeneric(item), i);
                        }
                    }

                    return result;
                }

                var indices = new int[result.Rank];
                for (var dimension = 0; dimension < indices.Length; dimension++)
                {
                    if (result.GetLength(dimension) == 0)
                    {
                        return result;
                    }

                    indices[dimension] = result.GetLowerBound(dimension);
                }

                while (true)
                {
                    if (result.GetValue(indices) is { } item)
                    {
                        result.SetValue(__DeepCopyGeneric(item), indices);
                    }

                    var current = indices.Length - 1;
                    while (current >= 0 && indices[current] == result.GetUpperBound(current))
                    {
                        indices[current] = result.GetLowerBound(current);
                        current--;
                    }

                    if (current < 0)
                    {
                        return result;
                    }

                    indices[current]++;
                }
            }

            private static bool TryCopyDictionaryFamilies<TKey, TValue, T>(
                object value,
                [global::System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out T? result,
                bool extensionOnly = false)
                where TKey : notnull
            {
                if (value is global::System.Collections.Generic.Dictionary<TKey, TValue> dict &&
                    dict.GetType() == typeof(global::System.Collections.Generic.Dictionary<TKey, TValue>))
                {
                    var copy = new global::System.Collections.Generic.Dictionary<TKey, TValue>(dict.Count, dict.Comparer);
                    foreach (var kv in dict)
                    {
                        copy[CopyElement(kv.Key, extensionOnly)] = CopyElement(kv.Value, extensionOnly);
                    }

                    if ((object)copy is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.Collections.Generic.SortedDictionary<TKey, TValue> sortedDict &&
                    sortedDict.GetType() == typeof(global::System.Collections.Generic.SortedDictionary<TKey, TValue>))
                {
                    var copy = new global::System.Collections.Generic.SortedDictionary<TKey, TValue>(sortedDict.Comparer);
                    foreach (var kv in sortedDict)
                    {
                        copy[CopyElement(kv.Key, extensionOnly)] = CopyElement(kv.Value, extensionOnly);
                    }

                    if ((object)copy is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.Collections.Generic.SortedList<TKey, TValue> sortedList &&
                    sortedList.GetType() == typeof(global::System.Collections.Generic.SortedList<TKey, TValue>))
                {
                    var copy = new global::System.Collections.Generic.SortedList<TKey, TValue>(sortedList.Count, sortedList.Comparer);
                    foreach (var kv in sortedList)
                    {
                        copy[CopyElement(kv.Key, extensionOnly)] = CopyElement(kv.Value, extensionOnly);
                    }

                    if ((object)copy is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.Collections.Concurrent.ConcurrentDictionary<TKey, TValue> concurrentDict &&
                    concurrentDict.GetType() == typeof(global::System.Collections.Concurrent.ConcurrentDictionary<TKey, TValue>))
                {
                    var copy = new global::System.Collections.Concurrent.ConcurrentDictionary<TKey, TValue>(concurrentDict.Comparer);
                    foreach (var kv in concurrentDict)
                    {
                        copy[CopyElement(kv.Key, extensionOnly)] = CopyElement(kv.Value, extensionOnly);
                    }

                    if ((object)copy is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.Collections.ObjectModel.ReadOnlyDictionary<TKey, TValue> roDict &&
                    roDict.GetType() == typeof(global::System.Collections.ObjectModel.ReadOnlyDictionary<TKey, TValue>))
                {
                    var inner = new global::System.Collections.Generic.Dictionary<TKey, TValue>(roDict.Count);
                    foreach (var kv in roDict)
                    {
                        inner[CopyElement(kv.Key, extensionOnly)] = CopyElement(kv.Value, extensionOnly);
                    }

                    if ((object)new global::System.Collections.ObjectModel.ReadOnlyDictionary<TKey, TValue>(inner) is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.Collections.Immutable.ImmutableDictionary<TKey, TValue> immDict &&
                    immDict.GetType() == typeof(global::System.Collections.Immutable.ImmutableDictionary<TKey, TValue>))
                {
                    var builder = global::System.Collections.Immutable.ImmutableDictionary.CreateBuilder<TKey, TValue>(
                        immDict.KeyComparer, immDict.ValueComparer);
                    foreach (var kv in immDict)
                    {
                        builder[CopyElement(kv.Key, extensionOnly)] = CopyElement(kv.Value, extensionOnly);
                    }

                    if ((object)builder.ToImmutable() is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.Collections.Immutable.ImmutableSortedDictionary<TKey, TValue> immSortedDict &&
                    immSortedDict.GetType() == typeof(global::System.Collections.Immutable.ImmutableSortedDictionary<TKey, TValue>))
                {
                    var builder = global::System.Collections.Immutable.ImmutableSortedDictionary.CreateBuilder<TKey, TValue>(
                        immSortedDict.KeyComparer, immSortedDict.ValueComparer);
                    foreach (var kv in immSortedDict)
                    {
                        builder[CopyElement(kv.Key, extensionOnly)] = CopyElement(kv.Value, extensionOnly);
                    }

                    if ((object)builder.ToImmutable() is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                result = default!;
                return false;
            }

            private static bool TryCopyKeyValuePair<TKey, TValue, T>(
                object value,
                [global::System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out T? result,
                bool extensionOnly = false)
            {
                if (value is global::System.Collections.Generic.KeyValuePair<TKey, TValue> kvp)
                {
                    var copied = new global::System.Collections.Generic.KeyValuePair<TKey, TValue>(
                        CopyElement(kvp.Key, extensionOnly),
                        CopyElement(kvp.Value, extensionOnly));
                    if ((object)copied is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                result = default!;
                return false;
            }

            private static bool TryCopySequenceFamilies<TElement, T>(
                object value,
                [global::System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out T? result,
                bool extensionOnly = false)
            {
                if (value is global::System.Collections.Generic.List<TElement> list &&
                    list.GetType() == typeof(global::System.Collections.Generic.List<TElement>))
                {
                    var copy = new global::System.Collections.Generic.List<TElement>(list.Count);
                    foreach (var item in list)
                    {
                        copy.Add(CopyElement(item, extensionOnly));
                    }

                    if ((object)copy is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.Collections.Generic.HashSet<TElement> set &&
                    set.GetType() == typeof(global::System.Collections.Generic.HashSet<TElement>))
                {
                    var copy = new global::System.Collections.Generic.HashSet<TElement>(set.Comparer);
                    foreach (var item in set)
                    {
                        copy.Add(CopyElement(item, extensionOnly));
                    }

                    if ((object)copy is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.Collections.Generic.SortedSet<TElement> sortedSet &&
                    sortedSet.GetType() == typeof(global::System.Collections.Generic.SortedSet<TElement>))
                {
                    var copy = new global::System.Collections.Generic.SortedSet<TElement>(sortedSet.Comparer);
                    foreach (var item in sortedSet)
                    {
                        copy.Add(CopyElement(item, extensionOnly));
                    }

                    if ((object)copy is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.Collections.Generic.Queue<TElement> queue &&
                    queue.GetType() == typeof(global::System.Collections.Generic.Queue<TElement>))
                {
                    var tmp = new global::System.Collections.Generic.List<TElement>(queue.Count);
                    foreach (var item in queue)
                    {
                        tmp.Add(CopyElement(item, extensionOnly));
                    }

                    if ((object)new global::System.Collections.Generic.Queue<TElement>(tmp) is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.Collections.Generic.Stack<TElement> stack &&
                    stack.GetType() == typeof(global::System.Collections.Generic.Stack<TElement>))
                {
                    var tmp = new global::System.Collections.Generic.List<TElement>(stack.Count);
                    foreach (var item in stack)
                    {
                        tmp.Add(CopyElement(item, extensionOnly));
                    }

                    tmp.Reverse();
                    if ((object)new global::System.Collections.Generic.Stack<TElement>(tmp) is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.Collections.Generic.LinkedList<TElement> linked &&
                    linked.GetType() == typeof(global::System.Collections.Generic.LinkedList<TElement>))
                {
                    var tmp = new global::System.Collections.Generic.List<TElement>(linked.Count);
                    foreach (var item in linked)
                    {
                        tmp.Add(CopyElement(item, extensionOnly));
                    }

                    if ((object)new global::System.Collections.Generic.LinkedList<TElement>(tmp) is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.Collections.ObjectModel.Collection<TElement> col &&
                    col.GetType() == typeof(global::System.Collections.ObjectModel.Collection<TElement>))
                {
                    var tmp = new global::System.Collections.Generic.List<TElement>(col.Count);
                    foreach (var item in col)
                    {
                        tmp.Add(CopyElement(item, extensionOnly));
                    }

                    if ((object)new global::System.Collections.ObjectModel.Collection<TElement>(tmp) is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.Collections.ObjectModel.ReadOnlyCollection<TElement> roCol &&
                    roCol.GetType() == typeof(global::System.Collections.ObjectModel.ReadOnlyCollection<TElement>))
                {
                    var tmp = new global::System.Collections.Generic.List<TElement>(roCol.Count);
                    foreach (var item in roCol)
                    {
                        tmp.Add(CopyElement(item, extensionOnly));
                    }

                    if ((object)new global::System.Collections.ObjectModel.ReadOnlyCollection<TElement>(tmp) is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.Collections.ObjectModel.ReadOnlySet<TElement> roSet &&
                    roSet.GetType() == typeof(global::System.Collections.ObjectModel.ReadOnlySet<TElement>))
                {
                    var innerSet = new global::System.Collections.Generic.HashSet<TElement>(roSet.Count);
                    foreach (var item in roSet)
                    {
                        innerSet.Add(CopyElement(item, extensionOnly));
                    }

                    if ((object)new global::System.Collections.ObjectModel.ReadOnlySet<TElement>(innerSet) is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.Collections.ObjectModel.ObservableCollection<TElement> obsCol &&
                    obsCol.GetType() == typeof(global::System.Collections.ObjectModel.ObservableCollection<TElement>))
                {
                    var tmp = new global::System.Collections.Generic.List<TElement>(obsCol.Count);
                    foreach (var item in obsCol)
                    {
                        tmp.Add(CopyElement(item, extensionOnly));
                    }

                    if ((object)new global::System.Collections.ObjectModel.ObservableCollection<TElement>(tmp) is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.Collections.Concurrent.ConcurrentQueue<TElement> cQueue &&
                    cQueue.GetType() == typeof(global::System.Collections.Concurrent.ConcurrentQueue<TElement>))
                {
                    var tmp = new global::System.Collections.Generic.List<TElement>();
                    foreach (var item in cQueue)
                    {
                        tmp.Add(CopyElement(item, extensionOnly));
                    }

                    if ((object)new global::System.Collections.Concurrent.ConcurrentQueue<TElement>(tmp) is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.Collections.Concurrent.ConcurrentStack<TElement> cStack &&
                    cStack.GetType() == typeof(global::System.Collections.Concurrent.ConcurrentStack<TElement>))
                {
                    var tmp = new global::System.Collections.Generic.List<TElement>();
                    foreach (var item in cStack)
                    {
                        tmp.Add(CopyElement(item, extensionOnly));
                    }

                    tmp.Reverse();
                    if ((object)new global::System.Collections.Concurrent.ConcurrentStack<TElement>(tmp) is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.Collections.Concurrent.ConcurrentBag<TElement> cBag &&
                    cBag.GetType() == typeof(global::System.Collections.Concurrent.ConcurrentBag<TElement>))
                {
                    var tmp = new global::System.Collections.Generic.List<TElement>();
                    foreach (var item in cBag)
                    {
                        tmp.Add(CopyElement(item, extensionOnly));
                    }

                    tmp.Reverse();
                    if ((object)new global::System.Collections.Concurrent.ConcurrentBag<TElement>(tmp) is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.Collections.Immutable.ImmutableArray<TElement> immArr)
                {
                    var copied = immArr.IsDefault
                        ? immArr
                        : global::System.Collections.Immutable.ImmutableArray.CreateRange<TElement>(
                            global::System.Linq.Enumerable.Select(immArr, item => CopyElement(item, extensionOnly)));
                    if ((object)copied is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.Collections.Immutable.ImmutableList<TElement> immList)
                {
                    var copied = global::System.Collections.Immutable.ImmutableList.CreateRange<TElement>(
                        global::System.Linq.Enumerable.Select(immList, item => CopyElement(item, extensionOnly)));
                    if ((object)copied is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.Collections.Immutable.ImmutableHashSet<TElement> immSet)
                {
                    var copied = global::System.Collections.Immutable.ImmutableHashSet.CreateRange<TElement>(
                        immSet.KeyComparer,
                        global::System.Linq.Enumerable.Select(immSet, item => CopyElement(item, extensionOnly)));
                    if ((object)copied is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.Collections.Immutable.ImmutableSortedSet<TElement> immSortedSet)
                {
                    var copied = global::System.Collections.Immutable.ImmutableSortedSet.CreateRange<TElement>(
                        immSortedSet.KeyComparer,
                        global::System.Linq.Enumerable.Select(immSortedSet, item => CopyElement(item, extensionOnly)));
                    if ((object)copied is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.Collections.Immutable.ImmutableQueue<TElement> immQueue)
                {
                    var copied = global::System.Collections.Immutable.ImmutableQueue.CreateRange<TElement>(
                        global::System.Linq.Enumerable.Select(immQueue, item => CopyElement(item, extensionOnly)));
                    if ((object)copied is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.Collections.Immutable.ImmutableStack<TElement> immStack)
                {
                    var copied = global::System.Collections.Immutable.ImmutableStack.CreateRange<TElement>(
                        global::System.Linq.Enumerable.Reverse(
                            global::System.Linq.Enumerable.Select(immStack, item => CopyElement(item, extensionOnly))));
                    if ((object)copied is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.Memory<TElement> mem)
                {
                    var copied = new global::System.Memory<TElement>(
                        global::System.Array.ConvertAll(mem.ToArray(), item => CopyElement(item, extensionOnly)));
                    if ((object)copied is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.ReadOnlyMemory<TElement> roMem)
                {
                    var copied = new global::System.ReadOnlyMemory<TElement>(
                        global::System.Array.ConvertAll(roMem.ToArray(), item => CopyElement(item, extensionOnly)));
                    if ((object)copied is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                if (value is global::System.ArraySegment<TElement> seg)
                {
                    var copied = seg.Array is null
                        ? default(global::System.ArraySegment<TElement>)
                        : new global::System.ArraySegment<TElement>(
                            global::System.Array.ConvertAll(seg.ToArray(), item => CopyElement(item, extensionOnly)));
                    if ((object)copied is T matched)
                    {
                        result = matched;
                        return true;
                    }
                }

                result = default!;
                return false;
            }

            private static bool TryCopyDictionaryInterface<TKey, TValue, T>(
                object value,
                [global::System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out T? result)
                where TKey : notnull
            {
                if (typeof(T) == typeof(global::System.Collections.Immutable.IImmutableDictionary<TKey, TValue>) &&
                    value is global::System.Collections.Generic.IEnumerable<global::System.Collections.Generic.KeyValuePair<TKey, TValue>> immPairs)
                {
                    var builder = global::System.Collections.Immutable.ImmutableDictionary.CreateBuilder<TKey, TValue>();
                    foreach (var kv in immPairs)
                    {
                        builder[__DeepCopyGeneric(kv.Key)] = __DeepCopyGeneric(kv.Value);
                    }

                    if ((object)builder.ToImmutable() is T matchedImm)
                    {
                        result = matchedImm;
                        return true;
                    }
                }

                if ((value is global::System.Collections.Generic.IDictionary<TKey, TValue> or
                        global::System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>) &&
                    value is global::System.Collections.Generic.IEnumerable<global::System.Collections.Generic.KeyValuePair<TKey, TValue>> pairs)
                {
                    var dict = new global::System.Collections.Generic.Dictionary<TKey, TValue>();
                    foreach (var kv in pairs)
                    {
                        dict[__DeepCopyGeneric(kv.Key)] = __DeepCopyGeneric(kv.Value);
                    }

                    if ((object)dict is T matchedDict)
                    {
                        result = matchedDict;
                        return true;
                    }
                }

                result = default!;
                return false;
            }

            private static bool TryCopySequenceInterface<TElement, T>(
                object value,
                [global::System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out T? result)
            {
                if (typeof(T) == typeof(global::System.Collections.Immutable.IImmutableList<TElement>) &&
                    value is global::System.Collections.Generic.IEnumerable<TElement> immListSeq &&
                    (object)global::System.Collections.Immutable.ImmutableList.CreateRange<TElement>(
                        global::System.Linq.Enumerable.Select(immListSeq, static item => __DeepCopyGeneric(item))) is T matchedImmList)
                {
                    result = matchedImmList;
                    return true;
                }

                if (typeof(T) == typeof(global::System.Collections.Immutable.IImmutableQueue<TElement>) &&
                    value is global::System.Collections.Generic.IEnumerable<TElement> immQueueSeq &&
                    (object)global::System.Collections.Immutable.ImmutableQueue.CreateRange<TElement>(
                        global::System.Linq.Enumerable.Select(immQueueSeq, static item => __DeepCopyGeneric(item))) is T matchedImmQueue)
                {
                    result = matchedImmQueue;
                    return true;
                }

                if (typeof(T) == typeof(global::System.Collections.Immutable.IImmutableStack<TElement>) &&
                    value is global::System.Collections.Generic.IEnumerable<TElement> immStackSeq &&
                    (object)global::System.Collections.Immutable.ImmutableStack.CreateRange<TElement>(
                        global::System.Linq.Enumerable.Reverse(
                            global::System.Linq.Enumerable.Select(immStackSeq, static item => __DeepCopyGeneric(item)))) is T matchedImmStack)
                {
                    result = matchedImmStack;
                    return true;
                }

                if (typeof(T) == typeof(global::System.Collections.Immutable.IImmutableSet<TElement>) &&
                    value is global::System.Collections.Generic.IEnumerable<TElement> immSetSeq &&
                    (object)global::System.Collections.Immutable.ImmutableHashSet.CreateRange<TElement>(
                        global::System.Linq.Enumerable.Select(immSetSeq, static item => __DeepCopyGeneric(item))) is T matchedImmSet)
                {
                    result = matchedImmSet;
                    return true;
                }

                if ((typeof(T) == typeof(global::System.Collections.Generic.ISet<TElement>) ||
                     typeof(T) == typeof(global::System.Collections.Generic.IReadOnlySet<TElement>)) &&
                    value is global::System.Collections.Generic.IEnumerable<TElement> setSeq &&
                    (object)new global::System.Collections.Generic.HashSet<TElement>(
                        global::System.Linq.Enumerable.Select(setSeq, static item => __DeepCopyGeneric(item))) is T matchedSet)
                {
                    result = matchedSet;
                    return true;
                }

                if (value is global::System.Collections.Generic.IEnumerable<TElement> seq)
                {
                    var list = new global::System.Collections.Generic.List<TElement>();
                    foreach (var item in seq)
                    {
                        list.Add(__DeepCopyGeneric(item));
                    }

                    if ((object)list is T matchedList)
                    {
                        result = matchedList;
                        return true;
                    }

                    if ((object)list.ToArray() is T matchedArr)
                    {
                        result = matchedArr;
                        return true;
                    }
                }

                result = default!;
                return false;
            }

            // Copies concrete BCL generic collections, tuples, and buffers element-by-element via __DeepCopyGeneric / IDeepCopyable
            // before any JSON fallback so [JsonIgnore] state, comparers, and element ordering are preserved.
            private static bool TryCopyConcreteCollection<T>(
                object value,
                [global::System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out T? result,
                bool extensionOnly = false)
            {
        {{CONCRETE_COLLECTIONS}}
                result = default!;
                return false;
            }

            // Handles compiler-private collection expression wrappers (<>z__ReadOnlySingleElementList<T>, <>z__ReadOnlyArray<T>)
            // and read-only/LINQ/dictionary wrappers without reflection or dynamic code generation (Native AOT safe).
            private static bool TryCopyInterfaceCollection<T>(
                object value,
                [global::System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out T? result)
            {
        {{INTERFACE_COLLECTIONS}}
                result = default!;
                return false;
            }
        }
        """;

    public static void Emit(StringBuilder sb, IEnumerable<ITypeSymbol> runtimeTypes, IEnumerable<INamedTypeSymbol> directCopies,
        IReadOnlyDictionary<INamedTypeSymbol, string> constructions)
    {
        var cases = CopyExpressions.KubeDeepCopyHelperTypes.Select((type, i) =>
            $"            case global::{type} kube{i}:\n" +
            $"                copied = global::KubeMachinery.Meta.KubeDeepCopyHelper.DeepCopy(kube{i})!;\n" +
            "                return true;");

        // Match exactly so a hand-written, non-virtual method cannot slice a subclass.
        var direct = directCopies.OrderBy(CSharpNames.TypeOf, StringComparer.Ordinal).Select(type =>
        {
            var name = CSharpNames.TypeOf(type);
            var copy = CopyExpressions.HasPublicDeepCopy(type) ? $"(({name})value).DeepCopy()!" : "value";
            return $"        if (value.GetType() == typeof({name})) {{ copied = {copy}; return true; }}";
        });
        direct = direct.Concat(constructions.OrderBy(pair => CSharpNames.TypeOf(pair.Key), StringComparer.Ordinal)
            .Select(pair => pair.Value));
        var (concreteArms, interfaceArms) = BuildCollectionArms(runtimeTypes);
        var scalarCollections = Scalars.Select(t => $"                    CopyExtensionCollection<{t}>(value, immutable: true) ??");
        var emitted = Source
            .Replace("{{SCALARS}}", string.Join(" or ", Scalars), StringComparison.Ordinal)
            .Replace("{{SCALAR_COLLECTIONS}}", string.Join('\n', scalarCollections), StringComparison.Ordinal)
            .Replace("{{DIRECT_COPIES}}", string.Join('\n', direct), StringComparison.Ordinal)
            .Replace("{{KUBE_TYPES}}", string.Join('\n', cases), StringComparison.Ordinal)
            .Replace("{{CONCRETE_COLLECTIONS}}", concreteArms, StringComparison.Ordinal)
            .Replace("{{INTERFACE_COLLECTIONS}}", interfaceArms, StringComparison.Ordinal);
        sb.AppendLine(emitted);
    }

    private static (string ConcreteArms, string InterfaceArms) BuildCollectionArms(IEnumerable<ITypeSymbol> runtimeTypes)
    {
        var allTypes = runtimeTypes
            .Select(t => t.WithNullableAnnotation(NullableAnnotation.NotAnnotated))
            .OrderBy(CSharpNames.TypeOf, StringComparer.Ordinal)
            .ToList();

        var pairComparer = Comparer<(string Key, string Val)>.Create(static (a, b) =>
            StringComparer.Ordinal.Compare(a.Key, b.Key) is var c and not 0 ? c : StringComparer.Ordinal.Compare(a.Val, b.Val));

        var sequenceElements = new SortedSet<string>(StringComparer.Ordinal)
        {
            "string",
            "int",
            "long",
            "double",
            "bool",
            "byte",
            "object",
            "string[]",
            "int[]",
            "long[]",
            "double[]",
            "bool[]",
            "byte[]",
            "object[]",
            "global::System.Collections.Generic.List<string>",
            "global::System.Collections.Generic.List<int>"
        };
        var dictPairs = new SortedSet<(string Key, string Val)>(pairComparer)
        {
            ("string", "string"),
            ("string", "int"),
            ("string", "long"),
            ("string", "double"),
            ("string", "bool"),
            ("string", "object"),
            ("string", "string[]"),
            ("string", "int[]"),
            ("string", "long[]"),
            ("string", "double[]"),
            ("string", "bool[]"),
            ("string", "byte[]"),
            ("string", "object[]"),
            ("string", "global::System.Collections.Generic.List<string>"),
            ("string", "global::System.Collections.Generic.List<int>")
        };
        var kvpPairs = new SortedSet<(string Key, string Val)>(pairComparer)
        {
            ("string", "string"),
            ("string", "object")
        };
        var tupleSeen = new HashSet<string>(StringComparer.Ordinal);
        var tupleArms = new List<string>();
        var index = 0;

        void AddSequenceElement(ITypeSymbol elemSymbol)
        {
            if (IsUsableTypeArgument(elemSymbol))
            {
                sequenceElements.Add(CSharpNames.TypeOf(elemSymbol));
            }
        }

        void AddDictPair(ITypeSymbol keySymbol, ITypeSymbol valSymbol)
        {
            if (!IsUsableTypeArgument(keySymbol) || !IsUsableTypeArgument(valSymbol))
            {
                return;
            }

            var pair = (CSharpNames.TypeOf(keySymbol), CSharpNames.TypeOf(valSymbol));
            kvpPairs.Add(pair);
            if (keySymbol.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T)
            {
                dictPairs.Add(pair);
            }
        }

        foreach (var type in allTypes)
        {
            if (type is IArrayTypeSymbol arr)
            {
                AddSequenceElement(arr.ElementType);
                continue;
            }

            if (type is not INamedTypeSymbol named)
            {
                continue;
            }

            var underlyingTuple = named.TupleUnderlyingType ?? named;
            if (underlyingTuple is { Name: "ValueTuple", TypeArguments.Length: >= 1 and <= 8 } vt &&
                CSharpNames.Namespace(vt) == "System" &&
                vt.TypeArguments.All(IsUsableTypeArgument))
            {
                foreach (var arg in vt.TypeArguments)
                {
                    AddSequenceElement(arg);
                }

                var tupleTypeName = $"global::System.ValueTuple<{string.Join(", ", vt.TypeArguments.Select(CSharpNames.TypeOf))}>";
                if (tupleSeen.Add(tupleTypeName))
                {
                    var id = index++;
                    var arity = vt.TypeArguments.Length;
                    var fields = Enumerable.Range(1, Math.Min(arity, 7))
                        .Select(i => $"CopyElement(tup{id}.Item{i}, extensionOnly)");
                    if (arity == 8)
                    {
                        fields = fields.Append($"CopyElement(tup{id}.Rest, extensionOnly)");
                    }

                    tupleArms.Add(
                        $"                if (value is {tupleTypeName} tup{id} && (object)new {tupleTypeName}({string.Join(", ", fields)}) is T tupMatch{id})\n" +
                        "                {\n" +
                        $"                    result = tupMatch{id};\n" +
                        "                    return true;\n" +
                        "                }");
                }

                AddSequenceElement(vt);
                continue;
            }

            var def = TypeShapes.FullName(named.OriginalDefinition);
            if (def == "System.Collections.Generic.KeyValuePair<TKey, TValue>" &&
                named.TypeArguments.Length == 2 &&
                IsUsableTypeArgument(named.TypeArguments[0]) &&
                IsUsableTypeArgument(named.TypeArguments[1]))
            {
                kvpPairs.Add((CSharpNames.TypeOf(named.TypeArguments[0]), CSharpNames.TypeOf(named.TypeArguments[1])));
                AddSequenceElement(named);
                AddSequenceElement(named.TypeArguments[0]);
                AddSequenceElement(named.TypeArguments[1]);
                continue;
            }

            if (TypeShapes.TryGetDictionaryTypes(named, out var dKey, out var dVal))
            {
                AddDictPair(dKey, dVal);
                AddSequenceElement(dKey);
                AddSequenceElement(dVal);
                AddSequenceElement(named);
                continue;
            }

            if (TypeShapes.TryGetSequenceElementType(named, out var seqElem))
            {
                AddSequenceElement(seqElem);
                AddSequenceElement(named);
                continue;
            }

            if (def is "System.Memory<T>" or "System.ReadOnlyMemory<T>" or "System.ArraySegment<T>" &&
                named.TypeArguments.Length == 1)
            {
                AddSequenceElement(named.TypeArguments[0]);
                AddSequenceElement(named);
                continue;
            }

            if (named.SpecialType != SpecialType.System_Object)
            {
                AddSequenceElement(named);
            }
        }

        // Ensure KeyValuePair<K, V> itself is also a sequence element so List<KeyValuePair<K, V>> / KeyValuePair<K, V>[] are covered.
        foreach (var (k, v) in kvpPairs)
        {
            sequenceElements.Add($"global::System.Collections.Generic.KeyValuePair<{k}, {v}>");
        }

        var concreteArms = new List<string>(tupleArms.Count + dictPairs.Count + kvpPairs.Count + sequenceElements.Count);
        concreteArms.AddRange(tupleArms);

        foreach (var (k, v) in dictPairs)
        {
            concreteArms.Add($"                if (TryCopyDictionaryFamilies<{k}, {v}, T>(value, out result, extensionOnly)) return true;");
        }

        foreach (var (k, v) in kvpPairs)
        {
            concreteArms.Add($"                if (TryCopyKeyValuePair<{k}, {v}, T>(value, out result, extensionOnly)) return true;");
        }

        foreach (var elem in sequenceElements)
        {
            concreteArms.Add($"                if (TryCopySequenceFamilies<{elem}, T>(value, out result, extensionOnly)) return true;");
        }

        var interfaceArms = new List<string>(dictPairs.Count + sequenceElements.Count);
        foreach (var (k, v) in dictPairs)
        {
            interfaceArms.Add($"                if (TryCopyDictionaryInterface<{k}, {v}, T>(value, out result)) return true;");
        }

        foreach (var elem in sequenceElements)
        {
            interfaceArms.Add($"                if (TryCopySequenceInterface<{elem}, T>(value, out result)) return true;");
        }

        return (string.Join('\n', concreteArms), string.Join('\n', interfaceArms));
    }
}
