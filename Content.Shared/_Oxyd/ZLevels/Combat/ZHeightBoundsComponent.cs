using System.Numerics;
using Robust.Shared.GameStates;

namespace Content.Shared._Oxyd.ZLevels.Combat;

/// <summary>
/// Defines the local vertical height interval <c>[ZMin, ZMax]</c> (in Z-level units <c>[0.0, 1.0]</c>)
/// occupied by cover, structures, or mobs for 3D projectile and hitscan Z-checks.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class ZHeightBoundsComponent : Component
{
    /// <summary>
    /// Lower local Z bound (0.0 = deck floor surface).
    /// </summary>
    [DataField, AutoNetworkedField]
    public float ZMin;

    /// <summary>
    /// Upper local Z bound when upright/standing (1.0 = deck ceiling / next deck floor).
    /// </summary>
    [DataField, AutoNetworkedField]
    public float ZMax = 1.0f;

    /// <summary>
    /// Whether this entity can intercept projectiles whose Z falls inside <c>[ZMin, ZMax]</c>.
    /// </summary>
    [DataField, AutoNetworkedField]
    public bool BlocksProjectiles = true;

    /// <summary>
    /// Optional upper local Z bound override when the entity is lying down / prone (<c>StandingState.Standing == false</c>).
    /// </summary>
    [DataField, AutoNetworkedField]
    public float? ProneZMax;
}

/// <summary>
/// Raised on the server whenever a 3D projectile intersects a solid deck floor or ceiling hull boundary.
/// Currently stops the projectile on the first solid deck hull; provides the extension hook for future
/// multi-deck over-penetration mechanics.
/// </summary>
[ByRefEvent]
public record struct ZDeckHullImpactEvent(
    EntityUid Projectile,
    EntityUid GridUid,
    Vector2i TileIndices,
    Vector2 WorldImpactPoint,
    int BoundaryDeckDepth,
    bool GoingUp,
    bool Handled = false);
