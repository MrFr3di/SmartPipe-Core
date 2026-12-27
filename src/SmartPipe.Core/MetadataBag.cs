#nullable enable

using System.Collections.ObjectModel;
using System.Text.Json.Serialization;

namespace SmartPipe.Core;

/// <summary>Immutable metadata collection carried by pipeline envelopes.</summary>
/// <remarks>
/// Keys use ordinal case-sensitive comparison. Values are strings in the typed runtime so that
/// metadata remains simple to serialize, redact, and expose through diagnostics. Each mutation
/// returns a new <see cref="MetadataBag"/> instance; performance-sensitive callers should avoid
/// adding high-cardinality or large values until benchmark evidence justifies it.
/// </remarks>
public sealed class MetadataBag
{
    private static readonly Dictionary<string, string> EmptyDictionary = new(StringComparer.Ordinal);
    private static readonly ReadOnlyDictionary<string, string> EmptyView = new(EmptyDictionary);

    // Exclusively owned and never mutated after construction. A concrete dictionary permits
    // cloning without boxing an enumerator or recomputing hashes for every existing key.
    private readonly Dictionary<string, string> _items;
    private ReadOnlyDictionary<string, string>? _view;

    /// <summary>Gets an empty metadata bag.</summary>
    public static MetadataBag Empty { get; } = new(EmptyDictionary);

    /// <summary>Creates an empty metadata bag.</summary>
    public MetadataBag()
        : this(items: null) { }

    /// <summary>Creates a metadata bag from serialized items.</summary>
    /// <param name="items">Serialized metadata items.</param>
    [JsonConstructor]
    public MetadataBag(IReadOnlyDictionary<string, string>? items)
        : this(items is null || items.Count == 0
            ? EmptyDictionary
            : new Dictionary<string, string>(items, StringComparer.Ordinal))
    { }

    private MetadataBag(Dictionary<string, string> ownedItems)
    {
        _items = ownedItems;
        if (ownedItems.Count == 0)
            _view = EmptyView;
    }

    /// <summary>Gets the serialized metadata items.</summary>
    public IReadOnlyDictionary<string, string> Items => Volatile.Read(ref _view) ?? CreateView();

    private ReadOnlyDictionary<string, string> CreateView()
    {
        var view = new ReadOnlyDictionary<string, string>(_items);
        return Interlocked.CompareExchange(ref _view, view, null) ?? view;
    }

    /// <summary>Creates a metadata bag from an existing dictionary.</summary>
    /// <param name="metadata">Metadata values to copy.</param>
    /// <returns>A metadata bag containing the copied values.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="metadata"/> is null.</exception>
    public static MetadataBag From(IReadOnlyDictionary<string, string> metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (metadata.Count == 0)
            return Empty;
        return new MetadataBag(metadata);
    }

    /// <summary>Gets a string metadata value.</summary>
    /// <param name="key">Metadata key.</param>
    /// <returns>The value when present; otherwise null.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="key"/> is empty.</exception>
    public string? GetString(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return _items.TryGetValue(key, out var value) ? value : null;
    }

    /// <summary>Returns a new metadata bag with the specified value set.</summary>
    /// <param name="key">Metadata key.</param>
    /// <param name="value">Metadata value.</param>
    /// <returns>A new metadata bag with the updated key/value pair.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="key"/> is empty.</exception>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="value"/> is null.</exception>
    public MetadataBag Set(string key, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);
        var copy = new Dictionary<string, string>(_items, StringComparer.Ordinal) { [key] = value };
        return new MetadataBag(copy);
    }

    /// <summary>Checks whether a metadata key exists.</summary>
    /// <param name="key">Metadata key.</param>
    /// <returns>True when the key exists; otherwise false.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="key"/> is empty.</exception>
    public bool Contains(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return _items.ContainsKey(key);
    }

    /// <summary>Returns a read-only dictionary view of the metadata.</summary>
    /// <returns>Read-only metadata dictionary.</returns>
    public IReadOnlyDictionary<string, string> AsReadOnlyDictionary() => Items;

    /// <summary>Creates a mutable dictionary copy for legacy APIs.</summary>
    /// <returns>A new mutable dictionary with the current metadata.</returns>
    public Dictionary<string, string> ToDictionary() => new(_items, StringComparer.Ordinal);
}
