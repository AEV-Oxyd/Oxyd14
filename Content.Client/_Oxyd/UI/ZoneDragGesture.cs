using System.Numerics;
using Content.Shared._Oxyd.Limbs;

namespace Content.Client._Oxyd.UI;

/// <summary>
/// Pure logic that converts an Alt + click-drag vector into a single <see cref="OxydLimb"/>.
/// Vectors are in UI units with y pointing down (screen space).
/// </summary>
public static class ZoneDragGesture
{
    public const float DeadZone = 10f;
    public const float DrasticDistance = 45f;
    public const float AngleMarkerDistance = 74f;

    public static readonly IReadOnlyDictionary<OxydLimb, float> DefaultAngles = new Dictionary<OxydLimb, float>
    {
        { OxydLimb.Head, 0f },
        { OxydLimb.Mouth, 45f },
        { OxydLimb.LeftArm, 90f },
        { OxydLimb.LeftLeg, 135f },
        { OxydLimb.Groin, 180f },
        { OxydLimb.RightLeg, 225f },
        { OxydLimb.RightArm, 270f },
        { OxydLimb.Eyes, 315f },
    };

    public static IEnumerable<(OxydLimb Zone, Vector2 Offset)> Markers(
        ZoneDragMode mode,
        IReadOnlyDictionary<OxydLimb, float>? angles = null)
    {
        yield return (OxydLimb.Chest, Vector2.Zero);

        if (mode == ZoneDragMode.Angle)
        {
            foreach (var (zone, angle) in angles ?? DefaultAngles)
                yield return (zone, FromAngle(angle, AngleMarkerDistance));

            yield break;
        }

        const float low = 36f;
        const float far = DrasticDistance + 25f;
        yield return (OxydLimb.Head, FromAngle(0f, low));
        yield return (OxydLimb.Groin, FromAngle(180f, low));
        yield return (OxydLimb.LeftArm, FromAngle(90f, low + 6f));
        yield return (OxydLimb.RightArm, FromAngle(270f, low + 6f));
        yield return (OxydLimb.LeftLeg, FromAngle(135f, far));
        yield return (OxydLimb.RightLeg, FromAngle(225f, far));
    }

    public static Vector2 FromAngle(float degrees, float distance)
    {
        var rad = degrees * (MathF.PI / 180f);
        return new Vector2(MathF.Sin(rad), -MathF.Cos(rad)) * distance;
    }

    public static float AngleOf(Vector2 delta)
    {
        var deg = MathF.Atan2(delta.X, -delta.Y) * (180f / MathF.PI);
        return deg < 0f ? deg + 360f : deg;
    }

    public static OxydLimb Resolve(Vector2 delta, ZoneDragMode mode, IReadOnlyDictionary<OxydLimb, float>? angles = null)
    {
        var dist = delta.Length();
        if (dist < DeadZone)
            return OxydLimb.Chest;

        var angle = AngleOf(delta);
        return mode == ZoneDragMode.Angle
            ? ResolveAngle(angle, angles ?? DefaultAngles)
            : ResolveDirectional(angle, dist);
    }

    private static OxydLimb ResolveDirectional(float angle, float dist)
    {
        if (angle >= 315f || angle < 45f)
            return OxydLimb.Head;
        if (angle >= 157.5f && angle < 202.5f)
            return OxydLimb.Groin;

        var right = angle < 180f;
        var diagonalDown = (angle >= 112.5f && angle < 157.5f) || (angle >= 202.5f && angle < 247.5f);
        if (diagonalDown && dist >= DrasticDistance)
            return right ? OxydLimb.LeftLeg : OxydLimb.RightLeg;

        return right ? OxydLimb.LeftArm : OxydLimb.RightArm;
    }

    private static OxydLimb ResolveAngle(float angle, IReadOnlyDictionary<OxydLimb, float> angles)
    {
        var best = OxydLimb.Chest;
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
