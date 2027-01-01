using System.Collections;

namespace KubeMachinery.Meta;

/// <summary>A single Kubernetes LIST response. Enumeration visits only the items in this page.</summary>
public sealed class ListPage<T>(IReadOnlyList<T> items, string resourceVersion, string? continueToken) : IReadOnlyList<T>
{
    public IReadOnlyList<T> Items { get; } = items ?? throw new ArgumentNullException(nameof(items));

    /// <summary>The list snapshot version, or an empty string if the reader supplies none.</summary>
    public string ResourceVersion { get; } = resourceVersion ?? throw new ArgumentNullException(nameof(resourceVersion));

    /// <summary>
    /// For direct API reads, pass a nonempty token unchanged to the next request, even for an empty page.
    /// Cached reads return the controller-runtime sentinel <c>continue-not-supported</c>.
    /// </summary>
    public string? ContinueToken { get; } = continueToken;

    public int Count => Items.Count;
    public T this[int index] => Items[index];
    public IEnumerator<T> GetEnumerator() => Items.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
