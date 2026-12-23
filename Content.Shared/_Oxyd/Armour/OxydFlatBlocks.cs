using System.Numerics;
using System.Runtime.CompilerServices;
using Content.Shared._Oxyd.Damage;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Armour;

/// <summary>
/// Compact, ascending-ordered flat-block table indexed by <see cref="OxydDamageType"/> bitmask rank.
/// Values.Length == PopCount((uint)Mask) (minimal length — zero entries are never stored).
/// </summary>
[Serializable, NetSerializable]
public struct OxydFlatBlocks : IEquatable<OxydFlatBlocks>
{
    public OxydDamageType Mask;
    public float[] Values;

    public readonly bool IsEmpty => Mask == OxydDamageType.None || Values is null || Values.Length == 0;
    public readonly int Count => Values?.Length ?? 0;

    public static OxydFlatBlocks Empty => new() { Mask = OxydDamageType.None, Values = Array.Empty<float>() };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool BlocksAny(OxydDamageType typeMask)
        => (Mask & typeMask) != OxydDamageType.None;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool Blocks(OxydDamageType singleType)
        => singleType.IsSingleType() && (Mask & singleType) != OxydDamageType.None;

    /// <summary>O(1) bit-rank index into Values[] for singleType via single POPCNT instruction.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly int GetRankIndex(OxydDamageType singleType)
        => GetRankIndex(Mask, singleType);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetRankIndex(OxydDamageType mask, OxydDamageType singleType)
        => BitOperations.PopCount((uint)mask & ((uint)singleType - 1u));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool TryGetBlock(OxydDamageType singleType, out float block)
    {
        if (!singleType.IsSingleType() || (Mask & singleType) == OxydDamageType.None || Values is null)
        {
            block = 0f;
            return false;
        }

        block = Values[GetRankIndex(singleType)];
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly float GetBlockOrZero(OxydDamageType singleType)
        => singleType.IsSingleType() && (Mask & singleType) != OxydDamageType.None && Values is not null
            ? Values[GetRankIndex(singleType)]
            : 0f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly int CountBlockedBetween(OxydDamageType lowerExclusive, OxydDamageType upperExclusive)
    {
        var rangeMask = ((uint)upperExclusive - 1u) & ~(((uint)lowerExclusive << 1) - 1u);
        return BitOperations.PopCount((uint)Mask & rangeMask);
    }

    public static OxydFlatBlocks FromDictionary(IReadOnlyDictionary<OxydDamageType, float> dict)
    {
        if (dict.Count == 0)
            return Empty;

        var mask = OxydDamageType.None;
        foreach (var (type, val) in dict)
        {
            if (val > 0f && type.IsSingleType())
                mask |= type;
        }

        if (mask == OxydDamageType.None)
            return Empty;

        var values = new float[BitOperations.PopCount((uint)mask)];
        foreach (var (type, val) in dict)
        {
            if (val > 0f && type.IsSingleType())
                values[GetRankIndex(mask, type)] += val;
        }

        return new OxydFlatBlocks { Mask = mask, Values = values };
    }

    public static OxydFlatBlocks FromSpan(ReadOnlySpan<(OxydDamageType Type, float Block)> entries)
    {
        if (entries.IsEmpty)
            return Empty;

        var mask = OxydDamageType.None;
        for (var i = 0; i < entries.Length; i++)
        {
            var (type, val) = entries[i];
            if (val > 0f && type.IsSingleType())
                mask |= type;
        }

        if (mask == OxydDamageType.None)
            return Empty;

        var values = new float[BitOperations.PopCount((uint)mask)];
        for (var i = 0; i < entries.Length; i++)
        {
            var (type, val) = entries[i];
            if (val > 0f && type.IsSingleType())
                values[GetRankIndex(mask, type)] += val;
        }

        return new OxydFlatBlocks { Mask = mask, Values = values };
    }

    public readonly Dictionary<OxydDamageType, float> ToDictionary()
    {
        var dict = new Dictionary<OxydDamageType, float>(Count);
        if (IsEmpty)
            return dict;

        var i = 0;
        foreach (var t in Mask.EnumerateTypes())
            dict[t] = Values[i++];

        return dict;
    }

    public readonly OxydFlatBlocks Clone()
    {
        if (IsEmpty)
            return Empty;

        var copy = new float[Values.Length];
        Array.Copy(Values, copy, Values.Length);
        return new OxydFlatBlocks { Mask = Mask, Values = copy };
    }

    public void Set(OxydDamageType singleType, float value)
    {
        if (!singleType.IsSingleType())
            return;

        if (float.IsNaN(value) || value <= 0f)
        {
            if ((Mask & singleType) == OxydDamageType.None || Values is null)
                return;

            var nextMask = Mask & ~singleType;
            if (nextMask == OxydDamageType.None)
            {
                this = Empty;
                return;
            }

            var removeIdx = GetRankIndex(singleType);
            var nextValues = new float[Values.Length - 1];
            if (removeIdx > 0)
                Array.Copy(Values, 0, nextValues, 0, removeIdx);
            if (removeIdx < Values.Length - 1)
                Array.Copy(Values, removeIdx + 1, nextValues, removeIdx, Values.Length - removeIdx - 1);

            Mask = nextMask;
            Values = nextValues;
            return;
        }

        if ((Mask & singleType) != OxydDamageType.None && Values is not null)
        {
            Values[GetRankIndex(singleType)] = value;
            return;
        }

        var expandedMask = Mask | singleType;
        var insertIdx = GetRankIndex(expandedMask, singleType);
        var oldLen = Values?.Length ?? 0;
        var expandedValues = new float[oldLen + 1];

        if (Values is not null)
        {
            if (insertIdx > 0)
                Array.Copy(Values, 0, expandedValues, 0, insertIdx);
            if (insertIdx < oldLen)
                Array.Copy(Values, insertIdx, expandedValues, insertIdx + 1, oldLen - insertIdx);
        }

        expandedValues[insertIdx] = value;
        Mask = expandedMask;
        Values = expandedValues;
    }

    public void Add(OxydDamageType typeMask, float delta)
    {
        typeMask &= OxydDamageType.All;
        if (typeMask == OxydDamageType.None || float.IsNaN(delta) || MathF.Abs(delta) < 1e-6f)
            return;

        var unionMask = Mask | typeMask;
        var nextMask = OxydDamageType.None;
        foreach (var t in unionMask.EnumerateTypes())
        {
            var cur = GetBlockOrZero(t);
            var next = (typeMask & t) != OxydDamageType.None ? cur + delta : cur;
            if (next > 0f)
                nextMask |= t;
        }

        if (nextMask == OxydDamageType.None)
        {
            this = Empty;
            return;
        }

        // Fast zero-alloc in-place path when active bitmask is unchanged.
        if (nextMask == Mask && Values is not null)
        {
            foreach (var t in typeMask.EnumerateTypes())
                Values[GetRankIndex(t)] += delta;
            return;
        }

        var nextValues = new float[BitOperations.PopCount((uint)nextMask)];
        var outIdx = 0;
        foreach (var t in nextMask.EnumerateTypes())
        {
            var cur = GetBlockOrZero(t);
            nextValues[outIdx++] = (typeMask & t) != OxydDamageType.None ? cur + delta : cur;
        }

        Mask = nextMask;
        Values = nextValues;
    }

    public void MergeAdd(in OxydFlatBlocks other)
    {
        if (other.IsEmpty)
            return;

        if (IsEmpty)
        {
            this = other.Clone();
            return;
        }

        var unionMask = Mask | other.Mask;
        var nextMask = OxydDamageType.None;
        foreach (var t in unionMask.EnumerateTypes())
        {
            var sum = GetBlockOrZero(t) + other.GetBlockOrZero(t);
            if (sum > 0f)
                nextMask |= t;
        }

        if (nextMask == OxydDamageType.None)
        {
            this = Empty;
            return;
        }

        if (nextMask == Mask && Values is not null && !ReferenceEquals(Values, other.Values))
        {
            foreach (var t in other.Mask.EnumerateTypes())
                Values[GetRankIndex(t)] += other.Values[other.GetRankIndex(t)];
            return;
        }

        var nextValues = new float[BitOperations.PopCount((uint)nextMask)];
        var outIdx = 0;
        foreach (var t in nextMask.EnumerateTypes())
            nextValues[outIdx++] = GetBlockOrZero(t) + other.GetBlockOrZero(t);

        Mask = nextMask;
        Values = nextValues;
    }

    public void ScaleAll(float multiplier)
    {
        if (IsEmpty)
            return;

        if (float.IsNaN(multiplier) || multiplier <= 0f)
        {
            this = Empty;
            return;
        }

        var anyZeroed = false;
        for (var i = 0; i < Values.Length; i++)
        {
            Values[i] *= multiplier;
            if (Values[i] <= 0f)
                anyZeroed = true;
        }

        if (!anyZeroed)
            return;

        var nextMask = OxydDamageType.None;
        var idx = 0;
        foreach (var t in Mask.EnumerateTypes())
        {
            if (Values[idx++] > 0f)
                nextMask |= t;
        }

        if (nextMask == OxydDamageType.None)
        {
            this = Empty;
            return;
        }

        var nextValues = new float[BitOperations.PopCount((uint)nextMask)];
        var outIdx = 0;
        idx = 0;
        foreach (var t in Mask.EnumerateTypes())
        {
            var v = Values[idx++];
            if (v > 0f)
                nextValues[outIdx++] = v;
        }

        Mask = nextMask;
        Values = nextValues;
    }

    public readonly Enumerator GetEnumerator() => new(this);

    public readonly FilteredEnumerator EnumerateMatching(OxydDamageType filterMask)
        => new(this, filterMask);

    public readonly bool Equals(OxydFlatBlocks other)
    {
        if (Mask != other.Mask)
            return false;
        var len = Count;
        if (len != other.Count)
            return false;
        for (var i = 0; i < len; i++)
        {
            if (MathF.Abs(Values[i] - other.Values[i]) > 1e-5f)
                return false;
        }
        return true;
    }

    public override readonly bool Equals(object? obj) => obj is OxydFlatBlocks other && Equals(other);

    public override readonly int GetHashCode() => (int)Mask;

    public struct Enumerator
    {
        private readonly OxydFlatBlocks _blocks;
        private uint _remaining;
        private int _index;

        public Enumerator(OxydFlatBlocks blocks)
        {
            _blocks = blocks;
            _remaining = (uint)blocks.Mask;
            _index = 0;
            Current = default;
        }

        public (OxydDamageType Type, float Block) Current { get; private set; }

        public Enumerator GetEnumerator() => this;

        public bool MoveNext()
        {
            if (_remaining == 0 || _blocks.Values is null)
                return false;

            var lsb = _remaining & (0u - _remaining);
            _remaining ^= lsb;
            Current = ((OxydDamageType)lsb, _blocks.Values[_index++]);
            return true;
        }
    }

    public struct FilteredEnumerator
    {
        private readonly OxydFlatBlocks _blocks;
        private uint _remaining;

        public FilteredEnumerator(OxydFlatBlocks blocks, OxydDamageType filterMask)
        {
            _blocks = blocks;
            _remaining = (uint)(blocks.Mask & filterMask);
            Current = default;
        }

        public (OxydDamageType Type, float Block) Current { get; private set; }

        public FilteredEnumerator GetEnumerator() => this;

        public bool MoveNext()
        {
            if (_remaining == 0 || _blocks.Values is null)
                return false;

            var lsb = _remaining & (0u - _remaining);
            _remaining ^= lsb;
            var type = (OxydDamageType)lsb;
            Current = (type, _blocks.Values[_blocks.GetRankIndex(type)]);
            return true;
        }
    }
}
