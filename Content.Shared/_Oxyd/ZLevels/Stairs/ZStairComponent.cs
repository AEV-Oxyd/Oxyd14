using Robust.Shared.GameStates;

namespace Content.Shared._Oxyd.ZLevels.Stairs;

/// <summary>
/// Marks a continuous cross-Z staircase teleport tile (<c>ZStairLower</c> on Deck <c>z</c> or
/// <c>ZStairUpper</c> on Deck <c>z + 1</c> offset by +1 tile in the stair ascent direction).
/// Together with its non-teleporting approach step (<c>ZStairStepUp</c> behind <c>ZStairLower</c>
/// on Deck <c>z</c>, and <c>ZStairStepDown</c> ahead of <c>ZStairUpper</c> on Deck <c>z + 1</c>),
/// a full staircase consists of 4 entities across the two Z-levels without direct vertical stacking
/// of the teleport tiles. Automatically links with its offset partner on the adjacent deck for
/// visually continuous compound portal insets, cross-stair cursor aiming, projectile passthrough/teleport,
/// and NPC <c>PathPortal</c> routing.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class ZStairComponent : Component
{
    /// <summary>
    /// False for the lower ascending teleport stair on Deck <c>z</c>;
    /// true for the upper descending teleport stair on Deck <c>z + 1</c> (at <c>tile + ascentDir</c>).
    /// </summary>
    [DataField, AutoNetworkedField]
    public bool IsUpper;

    /// <summary>
    /// True when this tile performs cross-deck teleportation (both for mobs ascending/descending
    /// and for projectiles entering the stairwell). Approach steps use <see cref="ZStairStepComponent"/>
    /// and never teleport.
    /// </summary>
    [DataField, AutoNetworkedField]
    public bool IsTeleportTile = true;

    /// <summary>
    /// When true, the server automatically spawns (or adopts) the adjacent non-teleporting approach step:
    /// <c>ZStairStepUp</c> at <c>tile - ascentDir</c> for lower stairs (<c>!IsUpper</c>), or
    /// <c>ZStairStepDown</c> at <c>tile + ascentDir</c> for upper stairs (<c>IsUpper</c>).
    /// </summary>
    [DataField]
    public bool SpawnApproachSteps = true;

    /// <summary>
    /// Auto-linked partner teleport stair entity on <c>z + 1</c> at <c>tile + ascentDir</c> (if lower)
    /// or on <c>z - 1</c> at <c>tile - ascentDir</c> (if upper).
    /// </summary>
    [DataField, AutoNetworkedField]
    public EntityUid? PairedStair;

    /// <summary>
    /// Managed approach step entities owned by this teleport stair (<c>ZStairStepUp</c> on lower,
    /// <c>ZStairStepDown</c> on upper). Serialized so map save/load restores them without spawning duplicates.
    /// </summary>
    [DataField]
    public List<EntityUid> ApproachSteps = new();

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
    /// Defaults to 0.5m (the boundary seam between <c>ZStairLower</c> and the +1 offset <c>ZStairUpper</c>).
    /// </summary>
    [DataField, AutoNetworkedField]
    public float PortalStartOffset = 0.5f;

    /// <summary>
    /// Server-only handle to the registered bidirectional NPC <c>PathPortal</c> (-1 when unregistered).
    /// </summary>
    [ViewVariables]
    public int PathPortalHandle = -1;
}

/// <summary>
/// Marks a non-teleporting approach step tile of a 4-entity multi-Z staircase:
/// <c>ZStairStepUp</c> (<c>IsUpper = false</c>) at <c>tile - ascentDir</c> on Deck <c>z</c>, or
/// <c>ZStairStepDown</c> (<c>IsUpper = true</c>) at <c>tile + ascentDir</c> on Deck <c>z + 1</c>.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class ZStairStepComponent : Component
{
    /// <summary>
    /// The owning <see cref="ZStairComponent"/> teleport tile adjacent to this step.
    /// </summary>
    [DataField, AutoNetworkedField]
    public EntityUid? OwnerStair;

    /// <summary>
    /// False for <c>ZStairStepUp</c> on Deck <c>z</c>; true for <c>ZStairStepDown</c> on Deck <c>z + 1</c>.
    /// </summary>
    [DataField, AutoNetworkedField]
    public bool IsUpper;

    /// <summary>
    /// Step index relative to the owning teleport tile (0 for the entry step).
    /// </summary>
    [DataField, AutoNetworkedField]
    public int StepIndex;
}

/// <summary>
/// Transient server-side marker placed on projectiles that just teleported through a linked
/// staircase to prevent immediate ping-pong back through the paired stair on the destination deck.
/// </summary>
[RegisterComponent]
public sealed partial class ZStairTeleportedProjectileComponent : Component
{
    [ViewVariables]
    public EntityUid LastTargetStair;

    [ViewVariables]
    public TimeSpan CooldownUntil;
}

/// <summary>
/// Raised locally whenever a <see cref="ZStairComponent"/> pair links or unlinks.
/// </summary>
[ByRefEvent]
public readonly record struct ZStairLinkChangedEvent(
    EntityUid LowerStair,
    EntityUid? UpperStair,
    bool Linked);
