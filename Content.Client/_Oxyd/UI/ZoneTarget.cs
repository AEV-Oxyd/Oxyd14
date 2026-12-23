using Content.Shared._Oxyd.Limbs;

namespace Content.Client._Oxyd.UI;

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
