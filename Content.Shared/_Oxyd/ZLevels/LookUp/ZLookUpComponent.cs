using Content.Shared.Actions;
using Robust.Shared.GameStates;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.ZLevels.LookUp;

/// <summary>
/// Visualization mode for player Look-Up (<c>oxyd.zlevels.lookup_mode</c>).
/// </summary>
public enum ZLookUpMode : byte
{
    /// <summary>
    /// Renders Deck +1 overlaid transparently on top of Deck 0 (similar to stair portals).
    /// </summary>
    Overlay = 0,

    /// <summary>
    /// Forces the player's camera eye target onto an aligned anchor entity on Deck +1.
    /// </summary>
    EyeAbove = 1,
}

/// <summary>
/// Tracks whether an entity is actively looking up at Deck <c>z + 1</c>.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class ZLookUpComponent : Component
{
    [DataField]
    public EntProtoId LookUpAction = "ActionZLookUp";

    [DataField, AutoNetworkedField]
    public EntityUid? LookUpActionEntity;

    [DataField, AutoNetworkedField]
    public bool Active;

    /// <summary>
    /// Server-managed invisible unsaved anchor entity on Deck +1 used when <see cref="ZLookUpMode.EyeAbove"/> is selected.
    /// </summary>
    [AutoNetworkedField]
    public EntityUid? EyeAnchor;
}

/// <summary>
/// Active component attached only while <see cref="ZLookUpComponent.Active"/> is true
/// so position synchronization for <see cref="ZLookUpMode.EyeAbove"/> follows the Active Component pattern.
/// </summary>
[RegisterComponent]
public sealed partial class ActiveZLookUpComponent : Component;

public sealed partial class ZLookUpActionEvent : InstantActionEvent;

[Serializable, NetSerializable]
public sealed class ZLookUpToggleRequestEvent : EntityEventArgs;
