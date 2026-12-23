using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using Robust.Shared.Maths;
using Robust.Shared.Physics;

namespace Content.Shared._Oxyd.Framework.Collections;

public delegate TValue LerpDelegate<TValue>(in TValue from, in TValue to, float t);

/// <summary>
/// Implement on snapshot structs for zero-boilerplate use with <see cref="InterpolatingRollingDictionary.Create{TValue}"/>.
/// </summary>
public interface ILinearInterpolatable<TSelf> where TSelf : ILinearInterpolatable<TSelf>
{
    static abstract TSelf Lerp(in TSelf from, in TSelf to, float t);
}

public enum InterpolationEdgeMode : byte
{
    /// <summary>Return false if timestamp &lt; OldestKey or timestamp &gt; NewestKey.</summary>
    FailOutOfRange = 0,
    /// <summary>Clamp to OldestValue or NewestValue outside stored range.</summary>
    ClampToEdge = 1,
    /// <summary>Linearly extrapolate past edges using outermost pair (bounded by maxExtrapolation).</summary>
    ExtrapolateLinear = 2,
}

/// <summary>
/// Timestamp-keyed (<see cref="TimeSpan"/>) rolling dictionary with linear interpolation,
/// zero reflection, and optional age-based pruning preserving one anchor sample.
/// </summary>
public sealed class InterpolatingRollingDictionary<TValue> : RollingDictionary<TimeSpan, TValue>
{
    private readonly LerpDelegate<TValue> _interpolator;
    private TimeSpan? _maxAge;

    public InterpolatingRollingDictionary(
        LerpDelegate<TValue> interpolator,
        int limit = 64,
        TimeSpan? maxAge = null) : base(limit)
    {
        if (interpolator == null)
            throw new ArgumentException("Interpolator cannot be null.", nameof(interpolator));
        if (maxAge is { } age && age < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maxAge), age, "MaxAge cannot be negative.");

        _interpolator = interpolator;
        _maxAge = maxAge;
    }

    public TimeSpan? MaxAge
    {
        get => _maxAge;
        set
        {
            if (value is { } age && age < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(value), age, "MaxAge cannot be negative.");

            _maxAge = value;
            if (_maxAge is { } maxAge && Count > 0)
                PruneOlderThanAge(NewestKey, maxAge);
        }
    }

    public TimeSpan StoredSpan => Count >= 2 ? NewestKey - OldestKey : TimeSpan.Zero;

    /// <summary>
    /// Records sample at timestamp and prunes entries strictly too old to bracket [NewestKey - MaxAge, NewestKey].
    /// Keeps 1 anchor sample &lt;= cutoff so interpolation at exactly (NewestKey - MaxAge) stays valid.
    /// Returns false if the sample was rejected by Limit or immediately fell outside MaxAge.
    /// </summary>
    public bool Record(TimeSpan timestamp, TValue value)
    {
        if (_maxAge is { } preAge && KeysList.Count > 0)
        {
            var preCutoff = KeysList[^1] - preAge;
            if (timestamp < preCutoff && KeysList[0] <= preCutoff && timestamp < KeysList[0])
                return false;
        }

        if (!Set(timestamp, value))
            return false;

        if (_maxAge is { } maxAge && Count > 1)
        {
            PruneOlderThanAge(NewestKey, maxAge);
            return KeysList.Count > 0 && Comparer.Compare(timestamp, KeysList[0]) >= 0;
        }

        return true;
    }

    public bool TrySampleAt(
        TimeSpan timestamp,
        [MaybeNullWhen(false)] out TValue value,
        InterpolationEdgeMode edgeMode = InterpolationEdgeMode.ClampToEdge,
        TimeSpan? maxExtrapolation = null)
        => TrySampleAt(timestamp, out value, out _, edgeMode, maxExtrapolation);

    public bool TrySampleAt(
        TimeSpan timestamp,
        [MaybeNullWhen(false)] out TValue value,
        out BracketResult result,
        InterpolationEdgeMode edgeMode = InterpolationEdgeMode.ClampToEdge,
        TimeSpan? maxExtrapolation = null)
    {
        if (maxExtrapolation is { } maxEx && maxEx < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maxExtrapolation), maxEx, "MaxExtrapolation cannot be negative.");

        result = TryGetBracketing(timestamp, out var t0, out var v0, out var t1, out var v1);
        switch (result)
        {
            case BracketResult.Empty:
                value = default;
                return false;

            case BracketResult.Exact:
                value = v0!;
                return true;

            case BracketResult.Interpolated:
            {
                var span = (t1 - t0).TotalSeconds;
                var alpha = span > 1e-9 ? Math.Clamp((float)((timestamp - t0).TotalSeconds / span), 0f, 1f) : 0f;
                value = _interpolator(in v0!, in v1!, alpha);
                return true;
            }

            case BracketResult.ClampedBeforeOldest:
            {
                if (edgeMode == InterpolationEdgeMode.FailOutOfRange)
                {
                    value = default;
                    return false;
                }

                if (edgeMode == InterpolationEdgeMode.ClampToEdge || Count < 2)
                {
                    value = v0!;
                    return true;
                }

                var dt = KeysList[0] - timestamp;
                if (maxExtrapolation is { } max && dt > max)
                    dt = max;

                var span = (KeysList[1] - KeysList[0]).TotalSeconds;
                var alpha = span > 1e-9 ? -(float)(dt.TotalSeconds / span) : 0f;
                var first = ValuesList[0];
                var second = ValuesList[1];
                value = _interpolator(in first, in second, alpha);
                return true;
            }

            case BracketResult.ClampedAfterNewest:
            {
                if (edgeMode == InterpolationEdgeMode.FailOutOfRange)
                {
                    value = default;
                    return false;
                }

                if (edgeMode == InterpolationEdgeMode.ClampToEdge || Count < 2)
                {
                    value = v0!;
                    return true;
                }

                var dt = timestamp - KeysList[^1];
                if (maxExtrapolation is { } max && dt > max)
                    dt = max;

                var span = (KeysList[^1] - KeysList[^2]).TotalSeconds;
                var alpha = span > 1e-9 ? 1f + (float)(dt.TotalSeconds / span) : 1f;
                var prev = ValuesList[^2];
                var last = ValuesList[^1];
                value = _interpolator(in prev, in last, alpha);
                return true;
            }

            default:
                value = default;
                return false;
        }
    }

    /// <summary>
    /// Removes entries strictly older than the single anchor entry &lt;= (currentTime - maxAge).
    /// </summary>
    public int PruneOlderThanAge(TimeSpan currentTime, TimeSpan maxAge)
    {
        if (maxAge < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maxAge), maxAge, "MaxAge cannot be negative.");

        if (KeysList.Count <= 1)
            return 0;

        var cutoff = currentTime - maxAge;
        var idx = KeysList.BinarySearch(cutoff, Comparer);
        var anchorIdx = idx >= 0 ? idx : ~idx - 1;
        if (anchorIdx <= 0)
            return 0;

        KeysList.RemoveRange(0, anchorIdx);
        ValuesList.RemoveRange(0, anchorIdx);
        return anchorIdx;
    }

    public new InterpolatingRollingDictionary<TValue> Clone(Func<TValue, TValue>? valueCloner = null)
    {
        var clone = new InterpolatingRollingDictionary<TValue>(_interpolator, Limit, _maxAge);
        CopyInto(clone, valueCloner);
        return clone;
    }
}

public static class InterpolatingRollingDictionary
{
    public static InterpolatingRollingDictionary<TValue> Create<TValue>(
        int limit = 64,
        TimeSpan? maxAge = null)
        where TValue : ILinearInterpolatable<TValue>
        => new((in TValue a, in TValue b, float t) => TValue.Lerp(in a, in b, t), limit, maxAge);
}

public static class RollingInterpolators
{
    public static float Float(in float a, in float b, float t) => a + (b - a) * t;
    public static double Double(in double a, in double b, float t) => a + (b - a) * t;
    public static Vector2 Vec2(in Vector2 a, in Vector2 b, float t) => Vector2.Lerp(a, b, t);
    public static Vector3 Vec3(in Vector3 a, in Vector3 b, float t) => Vector3.Lerp(a, b, t);
    public static Angle ShortestAngle(in Angle a, in Angle b, float t) => Angle.Lerp(in a, in b, t);
    public static Color ColorLerp(in Color a, in Color b, float t) => Color.InterpolateBetween(a, b, t);
    public static TimeSpan TimeSpanLerp(in TimeSpan a, in TimeSpan b, float t) => MathHelper.Lerp(a, b, t);
    public static Transform PhysicsTransform(in Transform a, in Transform b, float t)
        => new(Vector2.Lerp(a.Position, b.Position, t), Angle.Lerp(a.Quaternion2D.Angle, b.Quaternion2D.Angle, t));
}
