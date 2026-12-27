using Robust.Shared.GameStates;

namespace Content.Shared._Oxyd.ZLevels.Components;

/// <summary>
/// Tracks an entity's continuous local vertical position within its current Z-level ([0, 1))
/// and vertical velocity for falling, ramps/stairs, and vertical throwing.
/// Uses the Active Component pattern: only entities with <see cref="ActiveZPhysicsComponent"/>
/// are processed in <c>Update()</c>.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class ZPhysicsComponent : Component
{
    /// <summary>
    /// Continuous local height within the current Z-level: 0.0 = floor surface, 1.0 = upper deck boundary.
    /// </summary>
    [DataField, AutoNetworkedField]
    public float LocalPosition;

    /// <summary>
    /// Vertical velocity in Z-levels per second.
    /// </summary>
    [DataField, AutoNetworkedField]
    public float Velocity;

    /// <summary>
    /// Multiplier applied to standard vertical gravity acceleration.
    /// </summary>
    [DataField, AutoNetworkedField]
    public float GravityMultiplier = 1f;

    /// <summary>
    /// Cached ground/ramp height at the entity's current tile & offset.
    /// </summary>
    [AutoNetworkedField]
    public float CachedGroundHeight;

    /// <summary>
    /// True when standing on a sticky high-ground surface (stairs/conveyor ramp) that keeps the entity grounded.
    /// </summary>
    [AutoNetworkedField]
    public bool CachedStickyGround;

    /// <summary>
    /// When true, vertical gravity does not pull this entity downward.
    /// </summary>
    [DataField, AutoNetworkedField]
    public bool NoGravity;

    /// <summary>
    /// Tracks how many decks have been fallen consecutively for fall impact calculations.
    /// </summary>
    [AutoNetworkedField]
    public int DecksFallen;

    /// <summary>
    /// Last tracked grid UID to detect tile/grid changes cheaply on MoveEvent.
    /// </summary>
    [AutoNetworkedField]
    public EntityUid? LastGridUid;

    /// <summary>
    /// Last tracked tile indices on <see cref="LastGridUid"/>.
    /// </summary>
    [AutoNetworkedField]
    public Vector2i LastTileIndices;

    /// <summary>
    /// True right after stepping up from a lower stair teleport tile onto the offset upper teleport tile
    /// so the entity smoothly walks off onto the upper step-down tile without bouncing back down.
    /// </summary>
    [AutoNetworkedField]
    public bool AscendingStair;

    /// <summary>
    /// True right after stepping down from an upper deck onto a lower stair ramp so the entity
    /// smoothly walks down instead of immediately bouncing back up to the upper landing.
    /// </summary>
    [AutoNetworkedField]
    public bool DescendingStair;

    /// <summary>
    /// Simulation timestamp of the last stair deck transition (prevents immediate bounce-back at high speed).
    /// </summary>
    [AutoNetworkedField]
    public TimeSpan LastStairTransitionTime;

    /// <summary>
    /// Direction of the last stair deck transition (+1 ascended, -1 descended, 0 none).
    /// </summary>
    [AutoNetworkedField]
    public sbyte LastStairTransitionDir;
}

/// <summary>
/// Active marker component for <see cref="ZPhysicsComponent"/> entities currently moving vertically,
/// traversing stairs/ramps, or falling over open space. Removed automatically once settled.
/// </summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class ActiveZPhysicsComponent : Component;
