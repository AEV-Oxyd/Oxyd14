using Robust.Shared.GameStates;
using Robust.Shared.Prototypes;

namespace Content.Shared._Oxyd.OxydGunSystem;

/// <summary>
/// Generalized wall/window/entity penetration, range limiting, and split-on-penetration support
/// for <see cref="OxydProjectileComponent"/> projectiles (both ballistic and hitscan).
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class OxydProjectilePenetrationComponent : Component
{
    /// <summary>
    /// Maximum number of walls/windows this projectile can penetrate before stopping.
    /// 0 = cannot penetrate walls/windows; negative values = unlimited wall/window penetration.
    /// </summary>
    [DataField, AutoNetworkedField]
    public int MaxWallPenetrations;

    /// <summary>
    /// If true, this projectile penetrates all walls, windows, structures, and entities,
    /// stopping only when <see cref="MaxRange"/> or despawn lifetime is reached.
    /// </summary>
    [DataField, AutoNetworkedField]
    public bool PenetrateAnything;

    /// <summary>
    /// Optional maximum travel distance in meters. 0 or less uses default projectile/hitscan range.
    /// </summary>
    [DataField, AutoNetworkedField]
    public float MaxRange;

    /// <summary>
    /// If true, penetrating a wall/window splits this projectile into child projectiles.
    /// </summary>
    [DataField, AutoNetworkedField]
    public bool SplitOnPenetration;

    /// <summary>
    /// Prototype of the child projectile spawned when <see cref="SplitOnPenetration"/> triggers.
    /// </summary>
    [DataField, AutoNetworkedField]
    public EntProtoId? SplitProjectile;

    /// <summary>
    /// Number of child projectiles spawned on split.
    /// </summary>
    [DataField, AutoNetworkedField]
    public int SplitCount = 3;

    /// <summary>
    /// Total angular spread in degrees across the split child projectiles.
    /// </summary>
    [DataField, AutoNetworkedField]
    public float SplitSpreadDegrees = 35f;

    /// <summary>
    /// Optional max range override for spawned split projectiles (in meters).
    /// </summary>
    [DataField, AutoNetworkedField]
    public float SplitMaxRange = 6f;

    /// <summary>
    /// If true, splitting only occurs on the first wall/window penetrated.
    /// </summary>
    [DataField, AutoNetworkedField]
    public bool SplitOnce = true;

    /// <summary>
    /// Runtime count of walls/windows penetrated so far.
    /// </summary>
    [AutoNetworkedField]
    public int WallsPenetrated;

    /// <summary>
    /// Runtime flag indicating whether this projectile has already split.
    /// </summary>
    [AutoNetworkedField]
    public bool HasSplit;
}
