using System;
using System.Collections.Generic;
using System.Numerics;
using Content.Shared._Oxyd.Framework.Collections;
using NUnit.Framework;
using Robust.Shared.Maths;
using Robust.Shared.Timing;

namespace Content.Tests.Shared._Oxyd;

[TestFixture]
[TestOf(typeof(RollingDictionary<,>))]
[TestOf(typeof(TickRollingDictionary<>))]
[TestOf(typeof(InterpolatingRollingDictionary<>))]
public sealed class RollingDictionaryTests
{
    [Test]
    public void RollingDictionary_SetAndEviction_BehavesCorrectly()
    {
        var dict = new RollingDictionary<int, string>(limit: 3);

        Assert.That(dict.Set(1, "a"), Is.True);
        Assert.That(dict.Set(2, "b"), Is.True);
        Assert.That(dict.Set(3, "c"), Is.True);
        Assert.That(dict.Count, Is.EqualTo(3));

        // Duplicate upsert does not throw and updates value
        Assert.That(dict.Set(2, "b2"), Is.True);
        Assert.That(dict[2], Is.EqualTo("b2"));
        Assert.That(dict.Count, Is.EqualTo(3));

        // TryAdd rejects duplicate
        Assert.That(dict.TryAdd(2, "b3"), Is.False);
        Assert.That(dict[2], Is.EqualTo("b2"));

        // Older than OldestKey when full is rejected
        Assert.That(dict.Set(0, "zero"), Is.False);
        Assert.That(dict.ContainsKey(0), Is.False);

        // Newer key evicts oldest
        Assert.That(dict.Set(4, "d"), Is.True);
        Assert.That(dict.Count, Is.EqualTo(3));
        Assert.That(dict.ContainsKey(1), Is.False);
        Assert.That(dict.OldestKey, Is.EqualTo(2));
        Assert.That(dict.NewestKey, Is.EqualTo(4));

        // Lowering Limit prunes immediately
        dict.Limit = 2;
        Assert.That(dict.Count, Is.EqualTo(2));
        Assert.That(dict.OldestKey, Is.EqualTo(3));
    }

    [Test]
    public void RollingDictionary_FloorCeilingBracketing_CoverAllCases()
    {
        var dict = new RollingDictionary<int, int>(limit: 10);

        Assert.That(dict.TryGetFloor(5, out _, out _), Is.False);
        Assert.That(dict.TryGetCeiling(5, out _, out _), Is.False);
        Assert.That(dict.TryGetBracketing(5, out _, out _, out _, out _), Is.EqualTo(BracketResult.Empty));

        dict.Set(10, 100);
        Assert.That(dict.TryGetBracketing(10, out var lk, out var lv, out var uk, out var uv), Is.EqualTo(BracketResult.Exact));
        Assert.That((lk, lv, uk, uv), Is.EqualTo((10, 100, 10, 100)));
        Assert.That(dict.TryGetBracketing(5, out lk, out lv, out uk, out uv), Is.EqualTo(BracketResult.ClampedBeforeOldest));
        Assert.That(dict.TryGetBracketing(15, out lk, out lv, out uk, out uv), Is.EqualTo(BracketResult.ClampedAfterNewest));

        dict.Set(20, 200);
        Assert.That(dict.TryGetFloor(15, out var fk, out var fv), Is.True);
        Assert.That((fk, fv), Is.EqualTo((10, 100)));
        Assert.That(dict.TryGetCeiling(15, out var ck, out var cv), Is.True);
        Assert.That((ck, cv), Is.EqualTo((20, 200)));

        Assert.That(dict.TryGetBracketing(15, out lk, out lv, out uk, out uv), Is.EqualTo(BracketResult.Interpolated));
        Assert.That((lk, lv, uk, uv), Is.EqualTo((10, 100, 20, 200)));
    }

    [Test]
    public void TickRollingDictionary_GameTickAndUnderflowSafety()
    {
        var ticks = new TickRollingDictionary<float>(limit: 32);
        ticks.FillRange(new GameTick(10), new GameTick(14), 1.5f);
        Assert.That(ticks.Count, Is.EqualTo(5));
        Assert.That(ticks.TryGetValue(new GameTick(12), out var val), Is.True);
        Assert.That(val, Is.EqualTo(1.5f));

        // UpdateExistingRange
        ticks.UpdateExistingRange(new GameTick(11), new GameTick(13), (t, v) => v + t.Value);
        Assert.That(ticks[new GameTick(10)], Is.EqualTo(1.5f));
        Assert.That(ticks[new GameTick(12)], Is.EqualTo(13.5f));
        Assert.That(ticks[new GameTick(14)], Is.EqualTo(1.5f));

        // TryGetNearestWithin (tie breaks toward floor/older)
        ticks.Remove(12u);
        Assert.That(ticks.TryGetNearestWithin(new GameTick(12), 1, out var foundTick, out _), Is.True);
        Assert.That(foundTick, Is.EqualTo(new GameTick(11)));
        Assert.That(ticks.TryGetNearestWithin(new GameTick(20), 2, out _, out _), Is.False);

        // Underflow-safe pruning when currentTick < maxAgeTicks
        Assert.That(ticks.PruneOlderThanAge(new GameTick(5), 20), Is.EqualTo(0));
        Assert.That(ticks.Count, Is.EqualTo(4));

        // IsWithinWindow safety
        Assert.That(TickRollingDictionary<float>.IsWithinWindow(new GameTick(0), new GameTick(3), 10), Is.True);
        Assert.That(TickRollingDictionary<float>.IsWithinWindow(new GameTick(10), new GameTick(20), 5), Is.False);
    }

    [Test]
    public void InterpolatingRollingDictionary_LinearInterpolationAndEdgeModes()
    {
        var floats = new InterpolatingRollingDictionary<float>(RollingInterpolators.Float, limit: 16);
        floats.Record(TimeSpan.FromSeconds(1), 10f);
        floats.Record(TimeSpan.FromSeconds(3), 30f);

        Assert.That(floats.TrySampleAt(TimeSpan.FromSeconds(1.5), out var fVal, out var fRes), Is.True);
        Assert.That(fRes, Is.EqualTo(BracketResult.Interpolated));
        Assert.That(fVal, Is.EqualTo(15f).Within(1e-4f));

        Assert.That(floats.TrySampleAt(TimeSpan.FromSeconds(0), out _, InterpolationEdgeMode.FailOutOfRange), Is.False);
        Assert.That(floats.TrySampleAt(TimeSpan.FromSeconds(0), out var clamped, InterpolationEdgeMode.ClampToEdge), Is.True);
        Assert.That(clamped, Is.EqualTo(10f));
        Assert.That(floats.TrySampleAt(TimeSpan.FromSeconds(4), out var extrap, InterpolationEdgeMode.ExtrapolateLinear), Is.True);
        Assert.That(extrap, Is.EqualTo(40f).Within(1e-4f));

        // Vector2
        var vecs = new InterpolatingRollingDictionary<Vector2>(RollingInterpolators.Vec2, limit: 16);
        vecs.Record(TimeSpan.Zero, new Vector2(0, 0));
        vecs.Record(TimeSpan.FromSeconds(2), new Vector2(10, 20));
        Assert.That(vecs.TrySampleAt(TimeSpan.FromSeconds(0.5), out var vMid), Is.True);
        Assert.That(vMid.X, Is.EqualTo(2.5f).Within(1e-4f));
        Assert.That(vMid.Y, Is.EqualTo(5f).Within(1e-4f));

        // Angle wraparound: 350 deg -> 10 deg at t=0.5 => 0 deg
        var angles = new InterpolatingRollingDictionary<Angle>(RollingInterpolators.ShortestAngle, limit: 16);
        angles.Record(TimeSpan.Zero, Angle.FromDegrees(350));
        angles.Record(TimeSpan.FromSeconds(1), Angle.FromDegrees(10));
        Assert.That(angles.TrySampleAt(TimeSpan.FromSeconds(0.5), out var aMid), Is.True);
        Assert.That(Math.Abs(aMid.Reduced().Degrees), Is.LessThan(0.5).Or.GreaterThan(359.5));

        // MaxAge keeps 1 anchor sample <= cutoff
        var aged = new InterpolatingRollingDictionary<float>(RollingInterpolators.Float, limit: 16, maxAge: TimeSpan.FromSeconds(2));
        aged.Record(TimeSpan.FromSeconds(0), 0f);
        aged.Record(TimeSpan.FromSeconds(1), 1f);
        aged.Record(TimeSpan.FromSeconds(3), 3f);
        aged.Record(TimeSpan.FromSeconds(4), 4f);
        // Cutoff = 4 - 2 = 2. Anchor <= 2 is t=1; t=0 is pruned.
        Assert.That(aged.OldestKey, Is.EqualTo(TimeSpan.FromSeconds(1)));
        Assert.That(aged.TrySampleAt(TimeSpan.FromSeconds(2), out var agedVal), Is.True);
        Assert.That(agedVal, Is.EqualTo(2f).Within(1e-4f));

        // Recording a sample older than the existing anchor returns false without retaining it
        Assert.That(aged.Record(TimeSpan.FromSeconds(0.5), 0.5f), Is.False);
        Assert.That(aged.OldestKey, Is.EqualTo(TimeSpan.FromSeconds(1)));

        // Clone produces an independent copy
        var cloned = aged.Clone();
        cloned.Record(TimeSpan.FromSeconds(10), 10f);
        Assert.That(aged.NewestKey, Is.EqualTo(TimeSpan.FromSeconds(4)));
        Assert.That(cloned.NewestKey, Is.EqualTo(TimeSpan.FromSeconds(10)));

        // Guardrails: null interpolator throws sandbox-safe ArgumentException; negative maxAge throws ArgumentOutOfRangeException
        Assert.Throws<ArgumentException>(() => new InterpolatingRollingDictionary<float>(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new InterpolatingRollingDictionary<float>(RollingInterpolators.Float, maxAge: TimeSpan.FromSeconds(-1)));
    }

    private readonly struct SampleLerpable : ILinearInterpolatable<SampleLerpable>
    {
        public readonly float Value;
        public SampleLerpable(float value) => Value = value;
        public static SampleLerpable Lerp(in SampleLerpable from, in SampleLerpable to, float t)
            => new(from.Value + (to.Value - from.Value) * t);
    }

    [Test]
    public void InterpolatingRollingDictionary_CreateGenericAndFillRangeClamping()
    {
        var interp = InterpolatingRollingDictionary.Create<SampleLerpable>(limit: 8);
        interp.Record(TimeSpan.FromSeconds(0), new SampleLerpable(0f));
        interp.Record(TimeSpan.FromSeconds(2), new SampleLerpable(20f));
        Assert.That(interp.TrySampleAt(TimeSpan.FromSeconds(0.5), out var sampled), Is.True);
        Assert.That(sampled.Value, Is.EqualTo(5f).Within(1e-4f));

        // FillRange clamps huge ranges to Limit entries cleanly
        var ticks = new TickRollingDictionary<int>(limit: 5);
        ticks.FillRange(new GameTick(0), new GameTick(100_000), 42);
        Assert.That(ticks.Count, Is.EqualTo(5));
        Assert.That(ticks.OldestTick, Is.EqualTo(new GameTick(99_996)));
        Assert.That(ticks.NewestTick, Is.EqualTo(new GameTick(100_000)));
    }
}
