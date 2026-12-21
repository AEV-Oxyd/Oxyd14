using Content.Shared._Oxyd.Limbs;

namespace Content.Client._Oxyd.UI;

/// <summary>
/// How an Alt + click-drag gesture is converted into an <see cref="OxydLimb"/>.
/// </summary>
public enum ZoneDragMode : byte
{
    /// <summary>Compass-style: short / long drags in 4 directions (fast combat).</summary>
    Directional,

    /// <summary>Every zone owns an angle; drag towards it to pick that zone.</summary>
    Angle,
}

public static class ZoneTargetExtensions
{
    /// <summary>Name of the matching state inside <c>zone_sel.rsi</c>.</summary>
    public static string SpriteState(this OxydLimb limb) => limb switch
    {
        OxydLimb.Head => "head",
        OxydLimb.Eyes => "eyes",
        OxydLimb.Mouth => "mouth",
        OxydLimb.Chest => "chest",
        OxydLimb.Groin => "groin",
        OxydLimb.LeftArm => "l_arm",
        OxydLimb.RightArm => "r_arm",
        OxydLimb.LeftLeg => "l_leg",
        OxydLimb.RightLeg => "r_leg",
        _ => "chest",
    };
}
