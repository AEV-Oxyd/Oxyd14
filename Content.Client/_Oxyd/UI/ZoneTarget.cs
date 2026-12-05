namespace Content.Client._Oxyd.UI;

/// <summary>
/// Body zones that can be targeted through the <see cref="ZoneSelector"/>. UI only for now.
/// Left / Right are anatomical (the character's own left / right), matching the Eris sprite names,
/// so <see cref="RightArm"/> is drawn on the left side of the zone selector body.
/// </summary>
public enum ZoneTarget : byte
{
    Head,
    Eyes,
    Mouth,
    Chest,
    Groin,
    LeftArm,
    RightArm,
    LeftLeg,
    RightLeg,
}

/// <summary>
/// How an Alt + click-drag gesture is converted into a <see cref="ZoneTarget"/>.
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
    public static string SpriteState(this ZoneTarget zone) => zone switch
    {
        ZoneTarget.Head => "head",
        ZoneTarget.Eyes => "eyes",
        ZoneTarget.Mouth => "mouth",
        ZoneTarget.Chest => "chest",
        ZoneTarget.Groin => "groin",
        ZoneTarget.LeftArm => "l_arm",
        ZoneTarget.RightArm => "r_arm",
        ZoneTarget.LeftLeg => "l_leg",
        ZoneTarget.RightLeg => "r_leg",
        _ => "chest",
    };
}
