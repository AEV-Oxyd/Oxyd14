using System.Numerics;
using Content.Shared._Oxyd.Limbs;
using Robust.Shared.GameStates;
using Robust.Shared.Map;


namespace Content.Shared._Oxyd.OxydGunSystem;


/// <summary>
/// This is used for...
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class OxydProjectileComponent : Component
{
    // the gun/entity that actually sents out the bullet
    [AutoNetworkedField]
    public EntityUid firedFrom;
    // whoever pulled the trigger to cause it to fire.
    [AutoNetworkedField]
    public EntityUid shotBy;
    // entities we won't hit
    public HashSet<EntityUid> ignoring = new();
    // entities we have hit
    public List<EntityUid> hits = new();
    // non-wall entities hit (evaluated against maxHits independently of penetrated walls)
    public int NonWallHits;
    // whether this projectile has exhausted its penetration/hit budget and stopped
    public bool Stopped;
    // max entities we can hit
    [DataField]
    public int maxHits = 0;
    // where in the world was this initially aimed at
    public MapCoordinates aimedPosition;
    // initial movement to apply when firing
    public Vector2 initialMovement = Vector2.One;
    // initial pos to fire from on tick
    [AutoNetworkedField]
    public MapCoordinates initialPosition = MapCoordinates.Nullspace;
    // Per-instance monotonic correlation ID assigned at fire time
    public uint ClientProjectileId;
    // Single targeted limb bit (multi-limb bullets are rejected as invalid)
    public OxydLimb TargetLimb = OxydLimb.Chest;

    // Continuous distance-parameterized 3D ballistic trajectory: Z(s) = OriginZ + ZDeltaPerMeter * s
    [AutoNetworkedField]
    public float OriginZ = 0.52f;

    [AutoNetworkedField]
    public float ZDeltaPerMeter;

    [AutoNetworkedField]
    public Vector2 OriginWorldPos;

    [AutoNetworkedField]
    public bool HasZTrajectory;

    public float DistanceTraveled;
    public float CurrentZ = 0.52f;
}
