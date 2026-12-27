using System.Numerics;
using Content.Shared._Oxyd.Damage;
using Content.Shared._Oxyd.Framework;
using Content.Shared._Oxyd.ZLevels.Combat;
using Content.Shared._Oxyd.ZLevels.Stairs;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Tag;
using Content.Shared.Wall;
using Content.Shared.Weapons.Hitscan.Components;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Events;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.Shared._Oxyd.OxydGunSystem;

[Serializable, NetSerializable]
public sealed class OxydProjectileFiredEvent : EntityEventArgs
{
    public NetCoordinates shootingPosition;
    public NetCoordinates targetPosition;
    public NetEntity weapon;
    public NetEntity shooter;
    public int projectileKey;
}

[Serializable, NetSerializable]
public class HitscanVisualsData(
    NetCoordinates coordinates,
    Angle angle,
    SpriteSpecifier sprite,
    float scale,
    float startZ = 0.52f,
    float endZ = 0.52f)
{
    public NetCoordinates coordinates = coordinates;
    public Angle angle = angle;
    public SpriteSpecifier sprite = sprite;
    public float scale = scale;
    public float StartZ = startZ;
    public float EndZ = endZ;
}

[Serializable, NetSerializable]
public sealed class DrawHitscanEvent : EntityEventArgs
{
    public required List<HitscanVisualsData> data;
}

/// <summary>
/// Raised on both the projectile and the hit target when an <see cref="OxydProjectileComponent"/> impacts an entity.
/// </summary>
[ByRefEvent]
public record struct OxydProjectileHitEvent(
    Entity<OxydProjectileComponent> Projectile,
    EntityUid Target,
    Vector2 HitWorldPos,
    bool IsWallOrWindow,
    bool Penetrated);

/// <summary>
/// Shared projectile base. Damage and armour mutations are strictly server-authoritative
/// via <see cref="OnProjectileHit"/>; clients only simulate local visuals and send lag-comp hit claims.
/// </summary>
public abstract partial class SharedOxydProjectileSystem : EntitySystem
{
    [Dependency] protected IGameTiming _gameTiming = default!;
    [Dependency] protected SharedTransformSystem _transform = default!;
    [Dependency] protected SharedMapSystem _map = default!;
    [Dependency] protected SharedOxydGunSystem _Guns = default!;
    [Dependency] protected SharedPhysicsSystem _physics = default!;
    [Dependency] protected RayCastSystem _rayCastSystem = default!;
    [Dependency] protected INetManager _netmanager = default!;
    [Dependency] protected OxydDamageSystem _oxydDamage = default!;
    [Dependency] protected IPrototypeManager _protoMan = default!;
    [Dependency] protected SharedOxydHelpers _help = default!;
    [Dependency] protected SharedZLevelsSystem _zLevels = default!;
    [Dependency] protected SharedZBallisticSystem _zBallistic = default!;
    [Dependency] protected SharedZStairSystem _stairs = default!;
    [Dependency] protected TagSystem _tag = default!;

    private EntityQuery<HitscanBasicVisualsComponent> _visualsQuery;
    private EntityQuery<FixturesComponent> _fixturesQuery;
    protected EntityQuery<ZStairComponent> _stairQuery;
    protected EntityQuery<ZStairStepComponent> _stairStepQuery;
    protected EntityQuery<WallComponent> _wallQuery;
    protected EntityQuery<OxydProjectilePenetrationComponent> _penetrationQuery;

    protected static readonly ProtoId<TagPrototype> WindowTag = "Window";

    public const float HitscanTickRange = 100f;

    public List<Entity<OxydProjectileComponent>> FireNextTick = new();
    private readonly List<EntityUid> _pendingDelete = new();

    public override void Initialize()
    {
        base.Initialize();
        _visualsQuery = GetEntityQuery<HitscanBasicVisualsComponent>();
        _fixturesQuery = GetEntityQuery<FixturesComponent>();
        _stairQuery = GetEntityQuery<ZStairComponent>();
        _stairStepQuery = GetEntityQuery<ZStairStepComponent>();
        _wallQuery = GetEntityQuery<WallComponent>();
        _penetrationQuery = GetEntityQuery<OxydProjectilePenetrationComponent>();
    }

    public bool IsWallOrWindow(EntityUid uid)
    {
        return _wallQuery.HasComp(uid) || _tag.HasTag(uid, WindowTag);
    }

    public float GetEffectiveHitscanRange(EntityUid uid)
    {
        if (_penetrationQuery.TryComp(uid, out var pen) && pen.MaxRange > 0f)
            return pen.MaxRange;

        return HitscanTickRange;
    }

    /// <summary>
    /// Evaluates whether <paramref name="obj"/> should stop after hitting <paramref name="other"/>,
    /// updating penetration counters on <see cref="OxydProjectilePenetrationComponent"/> when present.
    /// </summary>
    public bool ShouldStopAfterHit(Entity<OxydProjectileComponent> obj, EntityUid other, out bool isWallOrWindow, out bool penetratedWall)
    {
        isWallOrWindow = IsWallOrWindow(other);
        penetratedWall = false;

        if (_penetrationQuery.TryComp(obj.Owner, out var pen))
        {
            if (pen.PenetrateAnything)
            {
                if (isWallOrWindow)
                {
                    pen.WallsPenetrated++;
                    penetratedWall = true;
                    Dirty(obj.Owner, pen);
                }

                return false;
            }

            if (isWallOrWindow)
            {
                if (pen.MaxWallPenetrations < 0 || pen.WallsPenetrated < pen.MaxWallPenetrations)
                {
                    pen.WallsPenetrated++;
                    penetratedWall = true;
                    Dirty(obj.Owner, pen);
                    return false;
                }

                return true;
            }

            obj.Comp.NonWallHits++;
            return obj.Comp.NonWallHits > obj.Comp.maxHits;
        }

        if (!isWallOrWindow)
            obj.Comp.NonWallHits++;

        return obj.Comp.hits.Count > obj.Comp.maxHits;
    }

    public override void Update(float deltaTime)
    {
        if (_pendingDelete.Count > 0)
        {
            for (var i = 0; i < _pendingDelete.Count; i++)
            {
                var uid = _pendingDelete[i];
                if (!TerminatingOrDeleted(uid))
                    QueueDel(uid);
            }

            _pendingDelete.Clear();
        }

        processProjectiles(deltaTime);
        FireNextTick.Clear();
    }

    public bool ProcessHitscan(Entity<OxydProjectileComponent> ent, float range, out float traveled)
    {
        traveled = 0f;
        range = MathF.Min(range, GetEffectiveHitscanRange(ent.Owner));
        if (range <= 0f || !TryComp<PhysicsComponent>(ent, out var phys))
            return false;
        if (ent.Comp.initialPosition.MapId == MapId.Nullspace || !_map.MapExists(ent.Comp.initialPosition.MapId))
            return false;

        var dirSq = ent.Comp.initialMovement.LengthSquared();
        if (dirSq < 1e-8f)
            return false;

        var dir = ent.Comp.initialMovement / MathF.Sqrt(dirSq);
        var projUid = ent.Owner;
        var comp = ent.Comp;

        var curMapId = comp.initialPosition.MapId;
        var curDepth = _zLevels.GetDepth(curMapId);
        var sCur = 0f;
        var originPos = comp.initialPosition.Position;
        var zSlope = comp.HasZTrajectory ? comp.ZDeltaPerMeter : 0f;
        var originZ = comp.HasZTrajectory ? comp.OriginZ : curDepth + SharedZBallisticSystem.StandingMuzzleLocalZ;

        // Slice ray across integer Z-plane crossings for multi-Z 3D hitscan + Z-filtered cover checks
        for (var slice = 0; slice < 12 && sCur < range; slice++)
        {
            var sEnd = range;
            var crossesBoundary = false;
            var goingUp = false;

            if (comp.HasZTrajectory && MathF.Abs(zSlope) > 1e-5f)
            {
                goingUp = zSlope > 0f;
                var zNow = originZ + zSlope * sCur;
                var nextPlane = goingUp ? MathF.Floor(zNow) + 1f : MathF.Floor(zNow);
                if (!goingUp && MathF.Abs(zNow - nextPlane) < 1e-4f)
                    nextPlane -= 1f;

                var sBoundary = (nextPlane - originZ) / zSlope;
                if (sBoundary > sCur + 1e-4f && sBoundary < sEnd)
                {
                    sEnd = sBoundary;
                    crossesBoundary = true;
                }
            }

            var segStart = originPos + dir * sCur;
            var segDelta = dir * (sEnd - sCur);

            var filter = new QueryFilter
            {
                MaskBits = phys.CollisionMask,
                LayerBits = 0,
                IsIgnored = e => e == projUid || e == comp.shotBy || comp.ignoring.Contains(e) || comp.hits.Contains(e) || _stairQuery.HasComp(e) || _stairStepQuery.HasComp(e),
            };

            var result = _rayCastSystem.CastRay(curMapId, segStart, segDelta, filter);
            if (result.Hit)
            {
                var segLen = sEnd - sCur;
                foreach (var hit in result.Results)
                {
                    if (TerminatingOrDeleted(projUid))
                        return false;

                    var hitS = sCur + hit.Fraction * segLen;
                    var hitZ = originZ + zSlope * hitS;
                    if (comp.HasZTrajectory && !_zBallistic.DoesProjectileZIntersectEntity(hitZ, hit.Entity, out _))
                        continue;

                    comp.DistanceTraveled = hitS;
                    comp.CurrentZ = hitZ;
                    onCollide(ent, hit.Entity, hit.Point);
                    if (TerminatingOrDeleted(projUid) || comp.Stopped)
                    {
                        traveled = hitS;
                        return false;
                    }
                }
            }

            sCur = sEnd;
            traveled = sCur;
            if (!crossesBoundary)
                break;

            var crossWorld = originPos + dir * sCur;
            if (_zBallistic.IsDeckBoundaryOpen(curMapId, curDepth, crossWorld, goingUp, out var nextMapId, out var hullGrid, out var hullTile))
            {
                curMapId = nextMapId;
                curDepth = _zLevels.GetDepth(curMapId);
                if (!TerminatingOrDeleted(projUid))
                    _transform.SetMapCoordinates(projUid, new MapCoordinates(crossWorld, curMapId));
            }
            else
            {
                // Stopped on first solid floor/ceiling hull
                if (_netmanager.IsServer && hullGrid.IsValid())
                {
                    var hullEv = new ZDeckHullImpactEvent(projUid, hullGrid, hullTile, crossWorld, goingUp ? curDepth + 1 : curDepth, goingUp);
                    RaiseLocalEvent(hullGrid, ref hullEv, broadcast: true);
                }

                comp.DistanceTraveled = sCur;
                comp.CurrentZ = originZ + zSlope * sCur;
                return false;
            }
        }

        if (!TerminatingOrDeleted(projUid))
        {
            comp.DistanceTraveled = traveled;
            comp.CurrentZ = originZ + zSlope * traveled;
            _transform.SetMapCoordinates(projUid, new MapCoordinates(originPos + dir * traveled, curMapId));
        }

        return true;
    }

    public virtual bool shouldTriggerCollide(Entity<OxydProjectileComponent> obj, ref StartCollideEvent args)
    {
        if (!args.OtherFixture.Hard)
            return false;
        if (!shouldTriggerCollide(obj, args.OtherEntity))
            return false;
        if (!_fixturesQuery.TryComp(obj, out var fixtures))
            return false;
        if (args.OurFixtureId != "oxyd" && !IsPrimaryFixture(fixtures, args.OurFixture))
            return false;
        return true;
    }

    private static bool IsPrimaryFixture(FixturesComponent fixtures, Fixture fixture)
    {
        foreach (var f in fixtures.Fixtures.Values)
            return ReferenceEquals(f, fixture);
        return false;
    }

    public virtual bool shouldTriggerCollide(Entity<OxydProjectileComponent> obj, EntityUid hitting)
    {
        if (hitting == obj.Owner || hitting == obj.Comp.shotBy)
            return false;
        if (obj.Comp.Stopped)
            return false;
        if (obj.Comp.ignoring.Contains(hitting) || obj.Comp.hits.Contains(hitting))
            return false;
        if (obj.Comp.HasZTrajectory)
        {
            var bulletPos = _transform.GetWorldPosition(obj.Owner);
            var dist = Vector2.Distance(obj.Comp.OriginWorldPos, bulletPos);
            var bulletZ = SharedZBallisticSystem.EvaluateProjectileZ(obj.Comp, dist);
            if (!_zBallistic.DoesProjectileZIntersectEntity(bulletZ, hitting, out _))
                return false;
        }
        return true;
    }

    public virtual void afterBulletCollide(Entity<OxydProjectileComponent> obj, EntityUid other)
    {
        if (obj.Comp.Stopped)
        {
            if (_gameTiming.ApplyingState)
                _pendingDelete.Add(obj.Owner);
            else
                QueueDel(obj.Owner);
        }
    }

    [SubscribeLocalEvent]
    private void OnStartCollide(Entity<OxydProjectileComponent> obj, ref StartCollideEvent args)
    {
        if (!shouldTriggerCollide(obj, ref args))
            return;

        var hitPos = _transform.GetWorldPosition(obj.Owner);
        OnProjectileHit(obj, args.OtherEntity, hitPos);
    }

    public void onCollide(Entity<OxydProjectileComponent> obj, EntityUid other, Vector2? hitWorldPos = null)
    {
        if (!shouldTriggerCollide(obj, other))
            return;

        OnProjectileHit(obj, other, hitWorldPos);
    }

    /// <summary>
    /// Overridden by client (claims + local visuals only, zero damage mutation) and
    /// server (authoritative damage + dormant linger / cleanup).
    /// </summary>
    protected abstract void OnProjectileHit(Entity<OxydProjectileComponent> obj, EntityUid other, Vector2? hitWorldPos);

    public void queueProjectile(Entity<OxydProjectileComponent> projectile)
    {
        FireNextTick.Add(projectile);
        projectileQueued(projectile);
    }

    // Taken from HitscanBasicRaycastSystem, modded to work client/server side.
    public bool GetHitscanEffect(EntityCoordinates fromCoordinates, float distance, Angle shotAngle, HitscanBasicVisualsComponent vizComp, out List<HitscanVisualsData> data)
    {
        data = new();
        if (distance <= 0f)
            return false;

        var fromXform = Transform(fromCoordinates.EntityId);
        var gridUid = fromXform.GridUid;
        if (gridUid != fromCoordinates.EntityId && TryComp(gridUid, out TransformComponent? gridXform))
        {
            var (_, gridRot, gridInvMatrix) = _transform.GetWorldPositionRotationInvMatrix(gridXform);
            var map = _transform.ToMapCoordinates(fromCoordinates);
            fromCoordinates = new EntityCoordinates(gridUid.Value, Vector2.Transform(map.Position, gridInvMatrix));
            shotAngle -= gridRot * 2;
        }
        else
        {
            shotAngle -= _transform.GetWorldRotation(fromXform);
        }

        if (distance >= 1f)
        {
            if (vizComp.MuzzleFlash != null)
            {
                var coords = fromCoordinates.Offset(shotAngle.ToVec().Normalized() / 2);
                data.Add(new HitscanVisualsData(GetNetCoordinates(coords), shotAngle, vizComp.MuzzleFlash, 1f));
            }

            if (vizComp.TravelFlash != null)
            {
                var coords = fromCoordinates.Offset(shotAngle.ToVec() * (distance + 0.5f) / 2);
                data.Add(new HitscanVisualsData(GetNetCoordinates(coords), shotAngle, vizComp.TravelFlash, distance - 1.5f));
            }
        }

        if (vizComp.ImpactFlash != null)
        {
            var coords = fromCoordinates.Offset(shotAngle.ToVec() * distance);
            data.Add(new HitscanVisualsData(GetNetCoordinates(coords), shotAngle.FlipPositive(), vizComp.ImpactFlash, 1f));
        }

        return true;
    }

    public abstract void projectileQueued(Entity<OxydProjectileComponent> projectile);
    public abstract void processProjectiles(float deltaTime);
}
