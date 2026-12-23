using System.Numerics;
using Content.Shared._Oxyd.Damage;
using Content.Shared._Oxyd.Framework;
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
public class HitscanVisualsData(NetCoordinates coordinates, Angle angle, SpriteSpecifier sprite, float scale)
{
    public NetCoordinates coordinates = coordinates;
    public Angle angle = angle;
    public SpriteSpecifier sprite = sprite;
    public float scale = scale;
}

[Serializable, NetSerializable]
public sealed class DrawHitscanEvent : EntityEventArgs
{
    public required List<HitscanVisualsData> data;
}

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

    private EntityQuery<HitscanBasicVisualsComponent> _visualsQuery;
    private EntityQuery<FixturesComponent> _fixturesQuery;

    public const float HitscanTickRange = 100f;

    public List<Entity<OxydProjectileComponent>> FireNextTick = new();
    private readonly List<EntityUid> _pendingDelete = new();

    public override void Initialize()
    {
        base.Initialize();
        _visualsQuery = GetEntityQuery<HitscanBasicVisualsComponent>();
        _fixturesQuery = GetEntityQuery<FixturesComponent>();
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
        if (range <= 0f || !TryComp<PhysicsComponent>(ent, out var phys))
            return false;
        if (ent.Comp.initialPosition.MapId == MapId.Nullspace || !_map.MapExists(ent.Comp.initialPosition.MapId))
            return false;

        var dirSq = ent.Comp.initialMovement.LengthSquared();
        if (dirSq < 1e-8f)
            return false;

        var dir = ent.Comp.initialMovement / MathF.Sqrt(dirSq);
        var finalTranslation = dir * range;
        var projUid = ent.Owner;
        var comp = ent.Comp;

        var filter = new QueryFilter
        {
            MaskBits = phys.CollisionMask,
            LayerBits = 0,
            IsIgnored = e => e == projUid || e == comp.shotBy || comp.ignoring.Contains(e) || comp.hits.Contains(e),
        };

        var result = _rayCastSystem.CastRay(comp.initialPosition.MapId, comp.initialPosition.Position, finalTranslation, filter);
        if (result.Hit)
        {
            foreach (var hit in result.Results)
            {
                if (TerminatingOrDeleted(projUid))
                    return false;

                onCollide(ent, hit.Entity, hit.Point);
                if (TerminatingOrDeleted(projUid) || comp.hits.Count > comp.maxHits)
                {
                    traveled = hit.Fraction * range;
                    return false;
                }
            }
        }

        traveled = range;
        if (!TerminatingOrDeleted(projUid))
            _transform.SetMapCoordinates(projUid, comp.initialPosition.Offset(finalTranslation));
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
        if (obj.Comp.hits.Count > obj.Comp.maxHits)
            return false;
        if (obj.Comp.ignoring.Contains(hitting) || obj.Comp.hits.Contains(hitting))
            return false;
        return true;
    }

    public virtual void afterBulletCollide(Entity<OxydProjectileComponent> obj, EntityUid other)
    {
        if (obj.Comp.hits.Count > obj.Comp.maxHits)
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
