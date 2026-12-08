using Robust.Shared.GameStates;
using Robust.Shared.Serialization;
using DrawDepthEnum = Content.Shared.DrawDepth.DrawDepth;

namespace Content.Shared._Oxyd.Mobs;

/// <summary>
/// Generalized mob hide ability (CEV-Eris <c>/mob/living/proc/hide()</c>) shared across small
/// antagonists and critters (borers, blitzshells, drones, mice, spiders, etc.).
/// Toggles the entity's sprite draw depth so it slips under floor objects and tables.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class OxydMobHideComponent : Component
{
    /// <summary>Whether the mob is currently hiding.</summary>
    [DataField, AutoNetworkedField]
    public bool Hidden;

    /// <summary>Sprite draw depth applied while <see cref="Hidden"/> is true.</summary>
    [DataField]
    public DrawDepthEnum HiddenDrawDepth = DrawDepthEnum.BelowFloor;

    /// <summary>Sprite draw depth restored while <see cref="Hidden"/> is false.</summary>
    [DataField]
    public DrawDepthEnum NormalDrawDepth = DrawDepthEnum.SmallMobs;

    /// <summary>Optional localization key for the innate verb category.</summary>
    [DataField]
    public LocId? VerbCategory;
}

/// <summary>Appearance data keys driven by <see cref="SharedOxydMobHideSystem"/>.</summary>
[Serializable, NetSerializable]
public enum OxydMobHideVisuals : byte
{
    Hidden,
}

/// <summary>Raised on an entity before toggling <see cref="OxydMobHideComponent.Hidden"/>; cancel to block hiding.</summary>
[ByRefEvent]
public record struct OxydMobHideAttemptEvent(bool TargetHidden, bool Cancelled = false);
