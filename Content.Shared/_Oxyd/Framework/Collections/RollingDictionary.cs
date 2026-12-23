using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace Content.Shared._Oxyd.Framework.Collections;

public enum BracketResult : byte
{
    Empty = 0,
    Exact = 1,
    Interpolated = 2,
    ClampedBeforeOldest = 3,
    ClampedAfterNewest = 4,
}

/// <summary>
/// Bounded sorted key-value collection backed by parallel lists.
/// Provides O(1) monotonic append, O(log N) binary search lookups (floor, ceiling, bracketing),
/// and zero-allocation enumeration after warmup.
/// </summary>
public class RollingDictionary<TKey, TValue> : IEnumerable<KeyValuePair<TKey, TValue>>
    where TKey : IComparable<TKey>
{
    private int _limit;

    protected readonly List<TKey> KeysList;
    protected readonly List<TValue> ValuesList;
    protected readonly IComparer<TKey> Comparer;

    public RollingDictionary(int limit = 25, IComparer<TKey>? comparer = null)
    {
        if (limit < 1)
            throw new ArgumentOutOfRangeException(nameof(limit), limit, "Limit must be at least 1.");

        _limit = limit;
        Comparer = comparer ?? Comparer<TKey>.Default;
        KeysList = new List<TKey>(Math.Min(limit, 64));
        ValuesList = new List<TValue>(Math.Min(limit, 64));
    }

    public int Count => KeysList.Count;
    public bool IsEmpty => KeysList.Count == 0;

    public int Limit
    {
        get => _limit;
        set
        {
            if (value < 1)
                throw new ArgumentOutOfRangeException(nameof(value), value, "Limit must be at least 1.");

            _limit = value;
            PruneToLimit();
        }
    }

    public TKey OldestKey => KeysList.Count > 0
        ? KeysList[0]
        : throw new InvalidOperationException("RollingDictionary is empty.");

    public TKey NewestKey => KeysList.Count > 0
        ? KeysList[^1]
        : throw new InvalidOperationException("RollingDictionary is empty.");

    public IReadOnlyList<TKey> Keys => KeysList;
    public IReadOnlyList<TValue> Values => ValuesList;

    public TValue this[TKey key]
    {
        get
        {
            var idx = KeysList.BinarySearch(key, Comparer);
            if (idx < 0)
                throw new KeyNotFoundException($"The given key '{key}' was not present in the RollingDictionary.");

            return ValuesList[idx];
        }
        set => Set(key, value);
    }

    /// <summary>
    /// Upserts key/value. Never throws on duplicate key.
    /// Fast path: if empty or key &gt; NewestKey, appends in O(1).
    /// If full (Count == Limit) and key &lt; OldestKey, does not mutate and returns false.
    /// </summary>
    public bool Set(TKey key, TValue value)
    {
        var count = KeysList.Count;
        if (count == 0)
        {
            KeysList.Add(key);
            ValuesList.Add(value);
            return true;
        }

        var cmpNewest = Comparer.Compare(key, KeysList[count - 1]);
        if (cmpNewest > 0)
        {
            if (count >= _limit)
            {
                KeysList.RemoveAt(0);
                ValuesList.RemoveAt(0);
            }

            KeysList.Add(key);
            ValuesList.Add(value);
            return true;
        }

        if (cmpNewest == 0)
        {
            ValuesList[count - 1] = value;
            return true;
        }

        var idx = KeysList.BinarySearch(key, Comparer);
        if (idx >= 0)
        {
            ValuesList[idx] = value;
            return true;
        }

        var insertIdx = ~idx;
        if (insertIdx == 0 && count >= _limit)
            return false;

        if (count >= _limit)
        {
            KeysList.RemoveAt(0);
            ValuesList.RemoveAt(0);
            insertIdx--;
        }

        KeysList.Insert(insertIdx, key);
        ValuesList.Insert(insertIdx, value);
        return true;
    }

    /// <summary>
    /// Adds key/value only if the key does not already exist and would not be immediately evicted.
    /// </summary>
    public bool TryAdd(TKey key, TValue value)
    {
        var count = KeysList.Count;
        if (count == 0)
        {
            KeysList.Add(key);
            ValuesList.Add(value);
            return true;
        }

        var cmpNewest = Comparer.Compare(key, KeysList[count - 1]);
        if (cmpNewest > 0)
        {
            if (count >= _limit)
            {
                KeysList.RemoveAt(0);
                ValuesList.RemoveAt(0);
            }

            KeysList.Add(key);
            ValuesList.Add(value);
            return true;
        }

        if (cmpNewest == 0)
            return false;

        var idx = KeysList.BinarySearch(key, Comparer);
        if (idx >= 0)
            return false;

        var insertIdx = ~idx;
        if (insertIdx == 0 && count >= _limit)
            return false;

        if (count >= _limit)
        {
            KeysList.RemoveAt(0);
            ValuesList.RemoveAt(0);
            insertIdx--;
        }

        KeysList.Insert(insertIdx, key);
        ValuesList.Insert(insertIdx, value);
        return true;
    }

    public TValue GetOrAdd(TKey key, Func<TKey, TValue> factory)
    {
        if (TryGetValue(key, out var existing))
            return existing;

        var created = factory(key);
        Set(key, created);
        return created;
    }

    public TValue GetOrAdd(TKey key, TValue defaultValue)
    {
        if (TryGetValue(key, out var existing))
            return existing;

        Set(key, defaultValue);
        return defaultValue;
    }

    public bool Remove(TKey key)
    {
        var idx = KeysList.BinarySearch(key, Comparer);
        if (idx < 0)
            return false;

        KeysList.RemoveAt(idx);
        ValuesList.RemoveAt(idx);
        return true;
    }

    public bool Remove(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        var idx = KeysList.BinarySearch(key, Comparer);
        if (idx < 0)
        {
            value = default;
            return false;
        }

        value = ValuesList[idx];
        KeysList.RemoveAt(idx);
        ValuesList.RemoveAt(idx);
        return true;
    }

    public void Clear()
    {
        KeysList.Clear();
        ValuesList.Clear();
    }

    /// <summary>Removes all keys strictly less than <paramref name="minKeyExclusive"/>.</summary>
    public int PruneOlderThan(TKey minKeyExclusive)
    {
        var count = KeysList.Count;
        if (count == 0)
            return 0;

        var idx = KeysList.BinarySearch(minKeyExclusive, Comparer);
        var removeCount = idx >= 0 ? idx : ~idx;
        if (removeCount <= 0)
            return 0;

        KeysList.RemoveRange(0, removeCount);
        ValuesList.RemoveRange(0, removeCount);
        return removeCount;
    }

    /// <summary>Removes all keys less than or equal to <paramref name="minKeyInclusive"/>.</summary>
    public int PruneOlderThanOrEqual(TKey minKeyInclusive)
    {
        var count = KeysList.Count;
        if (count == 0)
            return 0;

        var idx = KeysList.BinarySearch(minKeyInclusive, Comparer);
        var removeCount = idx >= 0 ? idx + 1 : ~idx;
        if (removeCount <= 0)
            return 0;

        KeysList.RemoveRange(0, removeCount);
        ValuesList.RemoveRange(0, removeCount);
        return removeCount;
    }

    /// <summary>Removes all keys strictly greater than <paramref name="maxKeyExclusive"/>.</summary>
    public int PruneNewerThan(TKey maxKeyExclusive)
    {
        var count = KeysList.Count;
        if (count == 0)
            return 0;

        var idx = KeysList.BinarySearch(maxKeyExclusive, Comparer);
        var firstRemove = idx >= 0 ? idx + 1 : ~idx;
        var removeCount = count - firstRemove;
        if (removeCount <= 0)
            return 0;

        KeysList.RemoveRange(firstRemove, removeCount);
        ValuesList.RemoveRange(firstRemove, removeCount);
        return removeCount;
    }

    /// <summary>Removes excess oldest entries when Count &gt; Limit.</summary>
    public int PruneToLimit()
    {
        var excess = KeysList.Count - _limit;
        if (excess <= 0)
            return 0;

        KeysList.RemoveRange(0, excess);
        ValuesList.RemoveRange(0, excess);
        return excess;
    }

    public bool ContainsKey(TKey key)
        => KeysList.BinarySearch(key, Comparer) >= 0;

    public bool TryGetValue(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        var idx = KeysList.BinarySearch(key, Comparer);
        if (idx < 0)
        {
            value = default;
            return false;
        }

        value = ValuesList[idx];
        return true;
    }

    public TValue? GetValueOrDefault(TKey key, TValue? defaultValue = default)
        => TryGetValue(key, out var value) ? value : defaultValue;

    public bool TryGetOldest(out TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        if (KeysList.Count == 0)
        {
            key = default!;
            value = default;
            return false;
        }

        key = KeysList[0];
        value = ValuesList[0];
        return true;
    }

    public bool TryGetNewest(out TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        var count = KeysList.Count;
        if (count == 0)
        {
            key = default!;
            value = default;
            return false;
        }

        key = KeysList[count - 1];
        value = ValuesList[count - 1];
        return true;
    }

    /// <summary>Greatest key &lt;= target key.</summary>
    public bool TryGetFloor(TKey key, out TKey foundKey, [MaybeNullWhen(false)] out TValue value)
    {
        if (KeysList.Count == 0)
        {
            foundKey = default!;
            value = default;
            return false;
        }

        var idx = KeysList.BinarySearch(key, Comparer);
        if (idx >= 0)
        {
            foundKey = KeysList[idx];
            value = ValuesList[idx];
            return true;
        }

        var floorIdx = ~idx - 1;
        if (floorIdx < 0)
        {
            foundKey = default!;
            value = default;
            return false;
        }

        foundKey = KeysList[floorIdx];
        value = ValuesList[floorIdx];
        return true;
    }

    /// <summary>Smallest key &gt;= target key.</summary>
    public bool TryGetCeiling(TKey key, out TKey foundKey, [MaybeNullWhen(false)] out TValue value)
    {
        if (KeysList.Count == 0)
        {
            foundKey = default!;
            value = default;
            return false;
        }

        var idx = KeysList.BinarySearch(key, Comparer);
        var ceilIdx = idx >= 0 ? idx : ~idx;
        if (ceilIdx >= KeysList.Count)
        {
            foundKey = default!;
            value = default;
            return false;
        }

        foundKey = KeysList[ceilIdx];
        value = ValuesList[ceilIdx];
        return true;
    }

    /// <summary>
    /// Finds the two keys bracketing <paramref name="key"/>.
    /// </summary>
    public BracketResult TryGetBracketing(
        TKey key,
        out TKey lowerKey,
        [MaybeNull] out TValue lowerValue,
        out TKey upperKey,
        [MaybeNull] out TValue upperValue)
    {
        var count = KeysList.Count;
        if (count == 0)
        {
            lowerKey = default!;
            lowerValue = default!;
            upperKey = default!;
            upperValue = default!;
            return BracketResult.Empty;
        }

        var idx = KeysList.BinarySearch(key, Comparer);
        if (idx >= 0)
        {
            lowerKey = KeysList[idx];
            lowerValue = ValuesList[idx];
            upperKey = lowerKey;
            upperValue = ValuesList[idx];
            return BracketResult.Exact;
        }

        var insertIdx = ~idx;
        if (insertIdx == 0)
        {
            lowerKey = KeysList[0];
            lowerValue = ValuesList[0];
            upperKey = lowerKey;
            upperValue = ValuesList[0];
            return BracketResult.ClampedBeforeOldest;
        }

        if (insertIdx == count)
        {
            lowerKey = KeysList[count - 1];
            lowerValue = ValuesList[count - 1];
            upperKey = lowerKey;
            upperValue = ValuesList[count - 1];
            return BracketResult.ClampedAfterNewest;
        }

        lowerKey = KeysList[insertIdx - 1];
        lowerValue = ValuesList[insertIdx - 1];
        upperKey = KeysList[insertIdx];
        upperValue = ValuesList[insertIdx];
        return BracketResult.Interpolated;
    }

    /// <summary>Zero-alloc range query copying entries in [minInclusive, maxInclusive] into destination.</summary>
    public void CopyRange(TKey minInclusive, TKey maxInclusive, List<(TKey Key, TValue Value)> destination)
    {
        var count = KeysList.Count;
        if (count == 0 || Comparer.Compare(minInclusive, maxInclusive) > 0)
            return;

        var startIdx = KeysList.BinarySearch(minInclusive, Comparer);
        if (startIdx < 0)
            startIdx = ~startIdx;

        for (var i = startIdx; i < count; i++)
        {
            var k = KeysList[i];
            if (Comparer.Compare(k, maxInclusive) > 0)
                break;

            destination.Add((k, ValuesList[i]));
        }
    }

    /// <summary>Clones the rolling dictionary (optionally deep-cloning values).</summary>
    public RollingDictionary<TKey, TValue> Clone(Func<TValue, TValue>? valueCloner = null)
    {
        var clone = new RollingDictionary<TKey, TValue>(_limit, Comparer);
        CopyInto(clone, valueCloner);
        return clone;
    }

    protected void CopyInto(RollingDictionary<TKey, TValue> target, Func<TValue, TValue>? valueCloner)
    {
        target.KeysList.EnsureCapacity(KeysList.Count);
        target.ValuesList.EnsureCapacity(ValuesList.Count);
        target.KeysList.AddRange(KeysList);

        if (valueCloner == null)
        {
            target.ValuesList.AddRange(ValuesList);
            return;
        }

        for (var i = 0; i < ValuesList.Count; i++)
        {
            target.ValuesList.Add(valueCloner(ValuesList[i]));
        }
    }

    public Enumerator GetEnumerator() => new(this);

    IEnumerator<KeyValuePair<TKey, TValue>> IEnumerable<KeyValuePair<TKey, TValue>>.GetEnumerator()
        => GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public struct Enumerator : IEnumerator<KeyValuePair<TKey, TValue>>
    {
        private readonly RollingDictionary<TKey, TValue> _dict;
        private int _index;

        internal Enumerator(RollingDictionary<TKey, TValue> dict)
        {
            _dict = dict;
            _index = -1;
        }

        public readonly KeyValuePair<TKey, TValue> Current
            => new(_dict.KeysList[_index], _dict.ValuesList[_index]);

        readonly object IEnumerator.Current => Current;

        public bool MoveNext()
        {
            var next = _index + 1;
            if (next >= _dict.KeysList.Count)
                return false;

            _index = next;
            return true;
        }

        public void Reset() => _index = -1;

        public readonly void Dispose() { }
    }
}
