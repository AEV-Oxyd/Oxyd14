using Robust.Shared.GameStates;

namespace Content.Shared._Oxyd.ZLevels.Stairs;

/// <summary>
/// Marks a continuous cross-Z staircase endpoint (lower ascending ramp on Deck <c>z-1</c> or
/// upper cutout frame on Deck <c>z</c>). Automatically links with its aligned partner on the adjacent deck
/// for visually continuous upward portal insets, cross-stair cursor aiming, and NPC <c>PathPortal</c> routing.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class ZStairComponent : Component
{
    /// <summary>
    /// False for the lower ascending ramp on Deck <c>z-1</c>; true for the upper stairwell entry on Deck <c>z</c>.
    /// </summary>
    [DataField, AutoNetworkedField]
    public bool IsUpper;

    /// <summary>
    /// Auto-linked partner stair entity on <c>z + 1</c> (if lower) or <c>z - 1</c> (if upper).
    /// </summary>
    [DataField, AutoNetworkedField]
    public EntityUid? PairedStair;

    /// <summary>
    /// Maximum distance (in meters) the stair portal cone extends onto the adjacent deck
    /// when viewed straight-on (dynamically narrowed by viewing angle and clipped against target walls).
    /// </summary>
    [DataField, AutoNetworkedField]
    public float PortalPeekDepth = 7.0f;

    /// <summary>
    /// Half-width (in meters) of the stair portal mouth aperture.
    /// </summary>
    [DataField, AutoNetworkedField]
    public float PortalHalfWidth = 0.52f;

    /// <summary>
    /// Start offset along the stair pointing direction from stair center where the portal mouth begins.
    /// </summary>
    [DataField, AutoNetworkedField]
    public float PortalStartOffset = 0.0f;

    /// <summary>
    /// Server-only handle to the registered bidirectional NPC <c>PathPortal</c> (-1 when unregistered).
    /// </summary>
    [ViewVariables]
    public int PathPortalHandle = -1;
}

/// <summary>
/// Raised locally whenever a <see cref="ZStairComponent"/> pair links or unlinks.
/// </summary>
[ByRefEvent]
public readonly record struct ZStairLinkChangedEvent(
    EntityUid LowerStair,
    EntityUid? UpperStair,
    bool Linked);
