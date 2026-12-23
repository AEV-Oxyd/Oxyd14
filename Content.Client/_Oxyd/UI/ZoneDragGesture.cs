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
        IReadOnlyDictionary<OxydLimb, float>? angles = null)
    {
        yield return (OxydLimb.Chest, Vector2.Zero);

        foreach (var (zone, angle) in angles ?? DefaultAngles)
            yield return (zone, FromAngle(angle, AngleMarkerDistance));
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

    public static OxydLimb Resolve(Vector2 delta, IReadOnlyDictionary<OxydLimb, float>? angles = null)
    {
        var dist = delta.Length();
        if (dist < DeadZone)
            return OxydLimb.Chest;

        var angle = AngleOf(delta);
        return ResolveAngle(angle, angles ?? DefaultAngles);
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
