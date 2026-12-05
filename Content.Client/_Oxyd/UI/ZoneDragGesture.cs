using System.Numerics;

namespace Content.Client._Oxyd.UI;

/// <summary>
/// Pure logic that converts an Alt + click-drag vector into a <see cref="ZoneTarget"/>.
/// Kept separate from any control so a global input hook can reuse it later.
/// Vectors are in UI units with y pointing down (screen space).
/// </summary>
public static class ZoneDragGesture
{
    /// <summary>Drags shorter than this count as "no movement" and select the chest.</summary>
    public const float DeadZone = 10f;

    /// <summary>Drags at least this long are "drastic" in <see cref="ZoneDragMode.Directional"/>.</summary>
    public const float DrasticDistance = 45f;

    /// <summary>
    /// Default angles (degrees, clockwise, 0 = straight up) for <see cref="ZoneDragMode.Angle"/>.
    /// Chest is the no-movement zone so it has no angle.
    /// </summary>
    public static readonly IReadOnlyDictionary<ZoneTarget, float> DefaultAngles = new Dictionary<ZoneTarget, float>
    {
        { ZoneTarget.Head, 0f },
        { ZoneTarget.Mouth, 45f },
        { ZoneTarget.LeftArm, 90f }, // drawn on the right side of the body
        { ZoneTarget.LeftLeg, 135f },
        { ZoneTarget.Groin, 180f },
        { ZoneTarget.RightLeg, 225f },
        { ZoneTarget.RightArm, 270f }, // drawn on the left side of the body
        { ZoneTarget.Eyes, 315f },
    };

    /// <summary>Distance (UI units) at which Angle mode markers are shown.</summary>
    public const float AngleMarkerDistance = 74f;

    /// <summary>
    /// Where each selectable zone sits relative to the drag start (UI units, y down) for the given mode.
    /// Used to draw limb icons at the spots a drag would select them. The chest sits at the origin.
    /// </summary>
    public static IEnumerable<(ZoneTarget Zone, Vector2 Offset)> Markers(
        ZoneDragMode mode,
        IReadOnlyDictionary<ZoneTarget, float>? angles = null)
    {
        yield return (ZoneTarget.Chest, Vector2.Zero);

        if (mode == ZoneDragMode.Angle)
        {
            foreach (var (zone, angle) in angles ?? DefaultAngles)
            {
                yield return (zone, FromAngle(angle, AngleMarkerDistance));
            }

            yield break;
        }

        // Directional: short drags for head / groin / arms, drastic drags diagonally down for the legs.
        const float low = 36f;
        const float far = DrasticDistance + 25f;
        yield return (ZoneTarget.Head, FromAngle(0f, low));
        yield return (ZoneTarget.Groin, FromAngle(180f, low));
        yield return (ZoneTarget.LeftArm, FromAngle(90f, low + 6f));
        yield return (ZoneTarget.RightArm, FromAngle(270f, low + 6f));
        yield return (ZoneTarget.LeftLeg, FromAngle(135f, far));
        yield return (ZoneTarget.RightLeg, FromAngle(225f, far));
    }

    /// <summary>Offset of the given clockwise angle (0 = up) and distance, in screen space (y down).</summary>
    public static Vector2 FromAngle(float degrees, float distance)
    {
        var rad = degrees * (MathF.PI / 180f);
        return new Vector2(MathF.Sin(rad), -MathF.Cos(rad)) * distance;
    }

    /// <summary>Clockwise angle in degrees in [0, 360), 0 = up, 90 = right.</summary>
    public static float AngleOf(Vector2 delta)
    {
        var deg = MathF.Atan2(delta.X, -delta.Y) * (180f / MathF.PI);
        return deg < 0f ? deg + 360f : deg;
    }

    public static ZoneTarget Resolve(Vector2 delta, ZoneDragMode mode, IReadOnlyDictionary<ZoneTarget, float>? angles = null)
    {
        var dist = delta.Length();
        if (dist < DeadZone)
            return ZoneTarget.Chest;

        var angle = AngleOf(delta);
        return mode == ZoneDragMode.Angle
            ? ResolveAngle(angle, angles ?? DefaultAngles)
            : ResolveDirectional(angle, dist);
    }

    private static ZoneTarget ResolveDirectional(float angle, float dist)
    {
        // Up: head.
        if (angle >= 315f || angle < 45f)
            return ZoneTarget.Head;

        // Down: groin.
        if (angle >= 157.5f && angle < 202.5f)
            return ZoneTarget.Groin;

        var right = angle < 180f;
        var diagonalDown = (angle >= 112.5f && angle < 157.5f) || (angle >= 202.5f && angle < 247.5f);

        // Long drags towards the lower left / lower right pick a leg, everything else sideways is an arm.
        if (diagonalDown && dist >= DrasticDistance)
            return right ? ZoneTarget.LeftLeg : ZoneTarget.RightLeg;

        return right ? ZoneTarget.LeftArm : ZoneTarget.RightArm;
    }

    private static ZoneTarget ResolveAngle(float angle, IReadOnlyDictionary<ZoneTarget, float> angles)
    {
        var best = ZoneTarget.Chest;
        var bestDiff = float.MaxValue;
        foreach (var (zone, zoneAngle) in angles)
        {
            var diff = MathF.Abs(angle - zoneAngle);
            if (diff > 180f)
                diff = 360f - diff;

            if (diff < bestDiff)
            {
                bestDiff = diff;
                best = zone;
            }
        }

        return best;
    }
}
