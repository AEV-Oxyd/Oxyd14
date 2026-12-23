using System.Diagnostics.CodeAnalysis;
using Robust.Shared.Timing;

namespace Content.Shared._Oxyd.Framework.Collections;

/// <summary>
/// Prediction-specialized bounded sorted dictionary keyed by tick (<see cref="uint"/> or <see cref="GameTick"/>).
/// All delta and pruning helpers are safe against <see cref="uint"/> underflow.
/// </summary>
public sealed class TickRollingDictionary<TValue> : RollingDictionary<uint, TValue>
{
    public TickRollingDictionary(int limit = 25) : base(limit) { }

    public GameTick OldestTick => new(OldestKey);
    public GameTick NewestTick => new(NewestKey);

    public TValue this[GameTick tick]
    {
        get => this[tick.Value];
        set => this[tick.Value] = value;
    }

    public bool Set(GameTick tick, TValue value) => Set(tick.Value, value);
    public bool TryAdd(GameTick tick, TValue value) => TryAdd(tick.Value, value);
    public TValue GetOrAdd(GameTick tick, Func<GameTick, TValue> factory)
    {
        if (TryGetValue(tick.Value, out var existing))
            return existing;

        var created = factory(tick);
        Set(tick.Value, created);
        return created;
    }
    public TValue GetOrAdd(GameTick tick, TValue defaultValue) => GetOrAdd(tick.Value, defaultValue);
    public bool ContainsKey(GameTick tick) => ContainsKey(tick.Value);
    public bool TryGetValue(GameTick tick, [MaybeNullWhen(false)] out TValue value)
        => TryGetValue(tick.Value, out value);
    public TValue? GetValueOrDefault(GameTick tick, TValue? defaultValue = default)
        => GetValueOrDefault(tick.Value, defaultValue);
    public bool Remove(GameTick tick) => Remove(tick.Value);
    public bool Remove(GameTick tick, [MaybeNullWhen(false)] out TValue value)
        => Remove(tick.Value, out value);

    public bool TryGetOldest(out GameTick tick, [MaybeNullWhen(false)] out TValue value)
    {
        if (TryGetOldest(out uint raw, out value))
        {
            tick = new GameTick(raw);
            return true;
        }

        tick = GameTick.Zero;
        return false;
    }

    public bool TryGetNewest(out GameTick tick, [MaybeNullWhen(false)] out TValue value)
    {
        if (TryGetNewest(out uint raw, out value))
        {
            tick = new GameTick(raw);
            return true;
        }

        tick = GameTick.Zero;
        return false;
    }

    public bool TryGetFloor(GameTick tick, out GameTick foundTick, [MaybeNullWhen(false)] out TValue value)
    {
        if (TryGetFloor(tick.Value, out var raw, out value))
        {
            foundTick = new GameTick(raw);
            return true;
        }

        foundTick = GameTick.Zero;
        return false;
    }

    public bool TryGetCeiling(GameTick tick, out GameTick foundTick, [MaybeNullWhen(false)] out TValue value)
    {
        if (TryGetCeiling(tick.Value, out var raw, out value))
        {
            foundTick = new GameTick(raw);
            return true;
        }

        foundTick = GameTick.Zero;
        return false;
    }

    public BracketResult TryGetBracketing(
        GameTick tick,
        out GameTick lowerTick,
        [MaybeNull] out TValue lowerValue,
        out GameTick upperTick,
        [MaybeNull] out TValue upperValue)
    {
        var result = TryGetBracketing(tick.Value, out var rawLower, out lowerValue, out var rawUpper, out upperValue);
        lowerTick = new GameTick(rawLower);
        upperTick = new GameTick(rawUpper);
        return result;
    }

    /// <summary>Nearest stored tick by unsigned tick distance (breaks ties toward older/floor tick).</summary>
    public bool TryGetNearest(uint tick, out uint foundTick, [MaybeNullWhen(false)] out TValue value)
    {
        var bracket = TryGetBracketing(tick, out var lowerKey, out var lowerVal, out var upperKey, out var upperVal);
        if (bracket == BracketResult.Empty)
        {
            foundTick = 0;
            value = default;
            return false;
        }

        if (bracket != BracketResult.Interpolated)
        {
            foundTick = lowerKey;
            value = lowerVal!;
            return true;
        }

        var lowerDist = tick - lowerKey;
        var upperDist = upperKey - tick;
        if (lowerDist <= upperDist)
        {
            foundTick = lowerKey;
            value = lowerVal!;
        }
        else
        {
            foundTick = upperKey;
            value = upperVal!;
        }

        return true;
    }

    public bool TryGetNearest(GameTick tick, out GameTick foundTick, [MaybeNullWhen(false)] out TValue value)
    {
        if (TryGetNearest(tick.Value, out var raw, out value))
        {
            foundTick = new GameTick(raw);
            return true;
        }

        foundTick = GameTick.Zero;
        return false;
    }

    /// <summary>Nearest stored tick within maxTickDelta (inclusive); returns false if closest is farther.</summary>
    public bool TryGetNearestWithin(uint tick, uint maxTickDelta, out uint foundTick, [MaybeNullWhen(false)] out TValue value)
    {
        if (!TryGetNearest(tick, out foundTick, out value))
            return false;

        var dist = tick >= foundTick ? tick - foundTick : foundTick - tick;
        if (dist <= maxTickDelta)
            return true;

        foundTick = 0;
        value = default;
        return false;
    }

    public bool TryGetNearestWithin(GameTick tick, uint maxTickDelta, out GameTick foundTick, [MaybeNullWhen(false)] out TValue value)
    {
        if (TryGetNearestWithin(tick.Value, maxTickDelta, out var raw, out value))
        {
            foundTick = new GameTick(raw);
            return true;
        }

        foundTick = GameTick.Zero;
        return false;
    }

    public int PruneBefore(GameTick minTickInclusive) => PruneOlderThan(minTickInclusive.Value);
    public int PruneBefore(uint minTickInclusive) => PruneOlderThan(minTickInclusive);
    public int PruneAfter(GameTick maxTickInclusive) => PruneNewerThan(maxTickInclusive.Value);
    public int PruneAfter(uint maxTickInclusive) => PruneNewerThan(maxTickInclusive);

    /// <summary>Prunes entries older than currentTick - maxAgeTicks safely (no uint underflow when currentTick &lt; maxAgeTicks).</summary>
    public int PruneOlderThanAge(GameTick currentTick, uint maxAgeTicks)
    {
        if (currentTick.Value <= maxAgeTicks)
            return 0;

        return PruneOlderThan(currentTick.Value - maxAgeTicks);
    }

    /// <summary>Safe tick-delta calculation without uint underflow.</summary>
    public static int SignedTickDelta(GameTick from, GameTick to)
        => unchecked((int)(to.Value - from.Value));

    /// <summary>Checks whether targetTick lies within [currentTick - maxPastTicks, currentTick + maxFutureTicks].</summary>
    public static bool IsWithinWindow(GameTick targetTick, GameTick currentTick, uint maxPastTicks, uint maxFutureTicks = 0)
    {
        var minTick = currentTick.Value > maxPastTicks ? currentTick.Value - maxPastTicks : 0u;
        var maxTick = currentTick.Value <= uint.MaxValue - maxFutureTicks ? currentTick.Value + maxFutureTicks : uint.MaxValue;
        return targetTick.Value >= minTick && targetTick.Value <= maxTick;
    }

    /// <summary>Pre-fills contiguous ticks [startTick..endTick], clamped to at most the trailing Limit ticks.</summary>
    public void FillRange(GameTick startTick, GameTick endTick, TValue value)
    {
        if (endTick.Value < startTick.Value)
            return;

        var effectiveStart = startTick.Value;
        var maxSpan = (uint)(Limit - 1);
        if (endTick.Value - effectiveStart > maxSpan)
            effectiveStart = endTick.Value - maxSpan;

        for (var t = effectiveStart; t <= endTick.Value; t++)
        {
            Set(t, value);
            if (t == uint.MaxValue)
                break;
        }
    }

    /// <summary>Updates existing entries in [startTick..endTick] in ascending tick order.</summary>
    public void UpdateExistingRange(GameTick startTick, GameTick endTick, Func<GameTick, TValue, TValue> updater)
    {
        var count = KeysList.Count;
        if (count == 0 || endTick.Value < startTick.Value)
            return;

        var startIdx = KeysList.BinarySearch(startTick.Value, Comparer);
        if (startIdx < 0)
            startIdx = ~startIdx;

        for (var i = startIdx; i < count; i++)
        {
            var tick = KeysList[i];
            if (tick > endTick.Value)
                break;

            ValuesList[i] = updater(new GameTick(tick), ValuesList[i]);
        }
    }

    public new TickRollingDictionary<TValue> Clone(Func<TValue, TValue>? valueCloner = null)
    {
        var clone = new TickRollingDictionary<TValue>(Limit);
        CopyInto(clone, valueCloner);
        return clone;
    }
}
