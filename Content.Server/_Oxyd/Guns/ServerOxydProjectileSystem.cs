using System.Numerics;
using Content.Server._Oxyd.Framework;
using Content.Server._Oxyd.LagCompensation;
using Content.Server.Effects;
using Content.Shared._Oxyd;
using Content.Shared._Oxyd.Damage;
using Content.Shared._Oxyd.Framework;
using Content.Shared._Oxyd.Framework.Collections;
using Content.Shared._Oxyd.LagCompensation;
using Content.Shared._Oxyd.Limbs;
using Content.Shared._Oxyd.OxydGunSystem;
using Content.Shared._Oxyd.ZLevels.Combat;
using Content.Shared.Weapons.Hitscan.Components;
using Robust.Server.GameObjects;
using Robust.Shared.Configuration;
using Robust.Shared.Map;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Guns;

/// <summary>
/// Authoritative server projectile system with tick-stepped lag-compensated bullet warp,
/// hardened component-backed hit-claim validation, dormant wall-stop lingering, and active anti-tunneling sweeps.
/// </summary>
public sealed partial class ServerOxydProjectileSystem : SharedOxydProjectileSystem
{
    [Dependency] private PhysicsSystem _physicsSystem = default!;
    [Dependency] private ColorFlashEffectSystem _flashEffectSystem = default!;
    [Dependency] private ServerOxydHelpers _serverHelp = default!;
    [Dependency] private OxydLagCompensationSystem _lagComp = default!;
    [Dependency] private IConfigurationManager _cfg = default!;

    private EntityQuery<ActiveOxydProjectileComponent> _activeQuery;
    private EntityQuery<ServerOxydProjectileClaimComponent> _claimQuery;
    private EntityQuery<ServerOxydShooterProjectilesComponent> _shooterProjectilesQuery;
    private EntityQuery<OxydProjectileComponent> _projectileQuery;
    private EntityQuery<FixturesComponent> _fixturesQuery;
    private EntityQuery<PhysicsComponent> _physQuery;
    private EntityQuery<OxydLagCompensatedComponent> _lagCompTagQuery;

    private const float AntiTunnelDistanceSq = 0.0625f; // 0.25m per tick threshold

    private int _maxHitClaimAgeMs = OxydCvars.MaxHitClaimAgeMs.DefaultValue;
    private int _maxHitClaimTicksBehind = OxydCvars.MaxHitClaimTicksBehind.DefaultValue;
    private float _hitValidationTolerance = OxydCvars.HitValidationTolerance.DefaultValue;
    private int _maxBulletWarpTicks = OxydCvars.MaxBulletWarpTicks.DefaultValue;

    public override void Initialize()
    {
        base.Initialize();
        UpdatesAfter.Add(typeof(SharedPhysicsSystem));

        _activeQuery = GetEntityQuery<ActiveOxydProjectileComponent>();
        _claimQuery = GetEntityQuery<ServerOxydProjectileClaimComponent>();
        _shooterProjectilesQuery = GetEntityQuery<ServerOxydShooterProjectilesComponent>();
        _projectileQuery = GetEntityQuery<OxydProjectileComponent>();
        _fixturesQuery = GetEntityQuery<FixturesComponent>();
        _physQuery = GetEntityQuery<PhysicsComponent>();
        _lagCompTagQuery = GetEntityQuery<OxydLagCompensatedComponent>();

        Subs.CVar(_cfg, OxydCvars.MaxHitClaimAgeMs, v => _maxHitClaimAgeMs = Math.Max(0, v), true);
        Subs.CVar(_cfg, OxydCvars.MaxHitClaimTicksBehind, v => _maxHitClaimTicksBehind = Math.Max(0, v), true);
        Subs.CVar(_cfg, OxydCvars.HitValidationTolerance, v => _hitValidationTolerance = Math.Max(0f, v), true);
        Subs.CVar(_cfg, OxydCvars.MaxBulletWarpTicks, v => _maxBulletWarpTicks = Math.Max(0, v), true);
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        var curTick = _gameTiming.CurTick;

        // Continuous anti-tunneling sweep + post-physics 3D Z deck boundary crossings for active projectiles.
        var activeQuery = EntityQueryEnumerator<ActiveOxydProjectileComponent, OxydProjectileComponent, TransformComponent>();
        while (activeQuery.MoveNext(out var uid, out var active, out var projComp, out var xform))
        {
            if (TerminatingOrDeleted(uid) || xform.MapID == MapId.Nullspace || HasComp<DormantOxydProjectileComponent>(uid))
                continue;

            var curPos = _transform.GetWorldPosition(xform);
            if (xform.MapID == active.MapId)
            {
                var delta = curPos - active.LastWorldPos;
                if (delta.LengthSquared() > AntiTunnelDistanceSq && TryGetProjectileMaskAndRadius(uid, out var mask, out _))
                {
                    var filter = new QueryFilter
                    {
                        MaskBits = mask,
                        LayerBits = 0,
                        IsIgnored = e => e == uid || e == projComp.shotBy || projComp.ignoring.Contains(e) || projComp.hits.Contains(e) || _stairQuery.HasComp(e) || _stairStepQuery.HasComp(e),
                    };

                    var ray = _rayCastSystem.CastRay(active.MapId, active.LastWorldPos, delta, filter);
                    if (ray.Hit)
                    {
                        foreach (var hit in ray.Results)
                        {
                            if (TerminatingOrDeleted(uid) || HasComp<DormantOxydProjectileComponent>(uid))
                                break;

                            if (projComp.HasZTrajectory)
                            {
                                var hitDist = Vector2.Distance(projComp.OriginWorldPos, hit.Point);
                                var hitZ = SharedZBallisticSystem.EvaluateProjectileZ(projComp, hitDist);
                                if (!_zBallistic.DoesProjectileZIntersectEntity(hitZ, hit.Entity, out _))
                                    continue;
                            }

                            ApplyServerProjectileHit((uid, projComp), hit.Entity, hit.Point, isLagCompClaim: false);
                        }
                    }
                }
            }

            if (!TerminatingOrDeleted(uid) && !HasComp<DormantOxydProjectileComponent>(uid))
            {
                if (projComp.HasZTrajectory && xform.MapID == active.MapId)
                {
                    var crossing = _zBallistic.StepProjectileZAndDeckCrossing((uid, projComp), active.LastWorldPos, curPos, xform.MapID);
                    if (crossing.Outcome == ZCrossingOutcome.Transitioned)
                    {
                        active.LastWorldPos = crossing.CrossWorldPos;
                        active.MapId = crossing.NewMapId;
                        continue;
                    }

                    if (crossing.Outcome == ZCrossingOutcome.HitSolidHull)
                    {
                        StopProjectileOnSolidHull((uid, projComp), crossing.CrossWorldPos);
                        continue;
                    }
                }

                active.LastWorldPos = curPos;
                active.MapId = xform.MapID;
            }
        }

        // Expire dormant wall-stopped bullets once their lag-comp claim window has passed.
        var dormantQuery = EntityQueryEnumerator<DormantOxydProjectileComponent>();
        while (dormantQuery.MoveNext(out var uid, out var dormant))
        {
            if (curTick >= dormant.DeleteAtTick)
                CleanupAndDeleteBullet(uid);
        }
    }

    private int GetEffectiveMaxClaimTicks()
    {
        var tickMs = _gameTiming.TickPeriod.TotalMilliseconds;
        var msDerivedTicks = tickMs > 0d ? (int)Math.Ceiling(_maxHitClaimAgeMs / tickMs) : _maxHitClaimTicksBehind;
        return Math.Max(0, Math.Min(_maxHitClaimTicksBehind, msDerivedTicks));
    }

    [SubscribeLocalEvent]
    private void OnShooterPlayerAttached(Entity<ServerOxydShooterProjectilesComponent> ent, ref PlayerAttachedEvent args)
    {
        ent.Comp.Projectiles.Clear();
    }

    [SubscribeNetworkEvent]
    private void OnClientProjectileHitClaim(ClientProjectileHitClaimEvent ev, EntitySessionEventArgs args)
    {
        if (args.SenderSession.AttachedEntity is not { } shooter || TerminatingOrDeleted(shooter))
            return;

        if (ev.ClientProjectileId == 0 || !ev.TargetLimb.IsSingleLimb())
            return;

        if (!_shooterProjectilesQuery.TryComp(shooter, out var shooterProjs))
            return;

        if (!shooterProjs.Projectiles.TryGetValue(ev.ClientProjectileId, out var bulletUid) ||
            TerminatingOrDeleted(bulletUid))
            return;

        if (!_projectileQuery.TryComp(bulletUid, out var projComp))
            return;

        // Verify gun & limb match the authoritative fired projectile (never let claims mutate TargetLimb!).
        if (GetEntity(ev.Gun) != projComp.firedFrom || ev.TargetLimb != projComp.TargetLimb)
            return;

        var target = GetEntity(ev.Target);
        TryValidateAndApplyHitClaim(
            shooter,
            (bulletUid, projComp),
            ev.ClientProjectileId,
            target,
            ev.ClaimedHitPosition,
            ev.TargetTick);
    }

    /// <summary>
    /// Validates a client lag-comp hit claim against historical target snapshots, bullet trajectory,
    /// flight kinematics, and static-world occlusion. Used for both ballistic and immediate hitscan claims.
    /// </summary>
    public bool TryValidateAndApplyHitClaim(
        EntityUid shooter,
        Entity<OxydProjectileComponent> bullet,
        uint clientProjectileId,
        EntityUid target,
        MapCoordinates claimedHitPosition,
        GameTick targetTick)
    {
        var bulletUid = bullet.Owner;
        var projComp = bullet.Comp;

        if (TerminatingOrDeleted(bulletUid) || TerminatingOrDeleted(target))
            return false;
        if (projComp.shotBy != shooter || target == shooter || !projComp.TargetLimb.IsSingleLimb())
            return false;
        if (projComp.hits.Contains(target) || projComp.ignoring.Contains(target))
            return false;
        if (!_claimQuery.TryComp(bulletUid, out var claim))
            return false;
        if (claim.Shooter != shooter || claim.ClientProjectileId != clientProjectileId)
            return false;

        // Check confirmed lag-comp hit budget (allows dormant wall-stopped bullets to resolve valid late claims).
        if (claim.ConfirmedLagCompHits > projComp.maxHits)
            return false;

        // Reject future ticks and claims older than effective max ticks (avoids 30Hz float epsilon bug).
        var curTick = _gameTiming.CurTick;
        if (targetTick > curTick)
            return false;

        var ticksBehind = curTick.Value - targetTick.Value;
        if (ticksBehind > (uint)GetEffectiveMaxClaimTicks())
            return false;

        if (!_zLevels.IsSameZNetwork(claim.SpawnPosition.MapId, claimedHitPosition.MapId, out _, out _))
            return false;

        if (!_lagComp.TryGetSnapshotAtTick(target, targetTick, out var targetSnapshot, 1))
            return false;

        var velSq = projComp.initialMovement.LengthSquared();
        if (velSq < 1e-8f)
            return false;

        var speed = MathF.Sqrt(velSq);
        var dir = projComp.initialMovement / speed;
        var isHitscan = HasComp<OxydHitscanProjectileComponent>(bulletUid);
        var tickSec = (float)_gameTiming.TickPeriod.TotalSeconds;
        var elapsedTicks = Math.Max(0, TickRollingDictionary<byte>.SignedTickDelta(claim.FiredServerTick, targetTick));

        // Build test segment STRICTLY along the server-computed firing ray (never toward client ClaimedHitPosition).
        var segStart = claim.SpawnPosition.Position;
        var maxDist = isHitscan
            ? HitscanTickRange
            : speed * (elapsedTicks + 3f) * tickSec;

        if (claim.WallStopPosition is { } wallStop)
        {
            var wallDist = Vector2.Distance(segStart, wallStop);
            maxDist = MathF.Min(maxDist, wallDist + _hitValidationTolerance);
        }

        if (maxDist <= 0f)
            return false;

        var segEnd = segStart + dir * maxDist;

        if (!TryGetProjectileMaskAndRadius(bulletUid, out var mask, out var projRadius))
            return false;

        if (!_lagComp.TestSweptSegmentAgainstSnapshot(
                in targetSnapshot,
                claimedHitPosition.MapId,
                segStart,
                segEnd,
                projRadius + _hitValidationTolerance,
                mask,
                out _,
                out var validatedHitPos))
        {
            return false;
        }

        // Proximity validation against client's reported impact point.
        if (Vector2.Distance(validatedHitPos, claimedHitPosition.Position) > _hitValidationTolerance * 3f + 0.5f)
            return false;

        // Kinematic flight-time validation for non-hitscan bullets.
        var hitDist = Vector2.Distance(segStart, validatedHitPos);
        if (!isHitscan && speed * tickSec > 1e-6f)
        {
            var expectedFlightTicks = hitDist / (speed * tickSec);
            if (expectedFlightTicks > elapsedTicks + 3f)
                return false;
        }

        // 3D Z-height validation against target's historical standing/prone Z-bounds.
        if (projComp.HasZTrajectory)
        {
            var hitZ = SharedZBallisticSystem.EvaluateProjectileZ(projComp, hitDist);
            const float claimZTol = 0.08f;
            if (hitZ < targetSnapshot.ZMin - claimZTol || hitZ > targetSnapshot.ZMax + claimZTol)
                return false;
        }

        // Multi-Z static-world anti-wallbang & Z-filtered cover occlusion check.
        if (hitDist > 0.05f &&
            !IsMultiZStaticPathClear(bulletUid, shooter, target, projComp, claim.SpawnPosition.MapId, segStart, dir, hitDist, mask))
        {
            return false;
        }

        ApplyServerProjectileHit(bullet, target, validatedHitPos, isLagCompClaim: true);
        return true;
    }

    public override bool shouldTriggerCollide(Entity<OxydProjectileComponent> obj, EntityUid hitting)
    {
        if (!base.shouldTriggerCollide(obj, hitting))
            return false;

        if (HasComp<DormantOxydProjectileComponent>(obj.Owner))
            return false;

        return true;
    }

    protected override void OnProjectileHit(Entity<OxydProjectileComponent> obj, EntityUid other, Vector2? hitWorldPos)
    {
        ApplyServerProjectileHit(obj, other, hitWorldPos ?? _transform.GetWorldPosition(obj.Owner), isLagCompClaim: false);
    }

    /// <summary>
    /// Centralized authoritative server hit handler for live collisions, anti-tunneling sweeps,
    /// bullet future warp, and validated lag-comp claims.
    /// </summary>
    private void ApplyServerProjectileHit(
        Entity<OxydProjectileComponent> bullet,
        EntityUid other,
        Vector2 hitWorldPos,
        bool isLagCompClaim)
    {
        var uid = bullet.Owner;
        var comp = bullet.Comp;
        if (TerminatingOrDeleted(uid) || TerminatingOrDeleted(other))
            return;
        if (comp.hits.Contains(other))
            return;

        comp.hits.Add(other);

        var hasClaim = _claimQuery.TryComp(uid, out var claim);
        if (hasClaim && (isLagCompClaim || _lagCompTagQuery.HasComp(other)))
            claim!.ConfirmedLagCompHits++;

        var appliedDamage = false;
        if (TryComp<OxydProjectileApplyDamageComponent>(uid, out var damage) && comp.TargetLimb.IsSingleLimb())
        {
            var damages = damage.Damage.ResolveReadOnly(_protoMan).Span;
            if (!damages.IsEmpty)
            {
                var impactLimb = comp.TargetLimb;
                if (comp.HasZTrajectory && _zBallistic.TryGetWorldZBounds(other, out _, out _, out var targetIsProne))
                {
                    var hitDist = Vector2.Distance(comp.OriginWorldPos, hitWorldPos);
                    var hitZ = SharedZBallisticSystem.EvaluateProjectileZ(comp, hitDist);
                    impactLimb = SharedZBallisticSystem.ResolveImpactLimb(
                        comp.TargetLimb,
                        SharedZBallisticSystem.GetLocalZ(hitZ),
                        targetIsProne);
                }

                appliedDamage = _oxydDamage.TryApplyDamage(
                    other,
                    damages,
                    impactLimb,
                    OxydMultiLimbMode.SingleOnly,
                    comp.shotBy,
                    uid);
            }
        }

        if (appliedDamage)
        {
            var filter = Filter.Pvs(other).RemoveWhereAttachedEntity(e => e == comp.shotBy);
            _flashEffectSystem.RaiseEffect(Color.Red, new List<EntityUid> { other }, filter);
        }

        var isHitscan = HasComp<OxydHitscanProjectileComponent>(uid);

        // Exhausted confirmed lag-comp hit budget -> hard delete immediately.
        if (hasClaim && claim!.ConfirmedLagCompHits > comp.maxHits)
        {
            CleanupAndDeleteBullet(uid);
            return;
        }

        // Server-sim hit budget reached (e.g., static wall hit before late client claim arrived):
        // linger in Nullspace for the lag-comp claim window on player ballistic bullets.
        if (comp.hits.Count > comp.maxHits)
        {
            if (hasClaim && !isHitscan && claim!.ConfirmedLagCompHits <= comp.maxHits)
            {
                if (!HasComp<DormantOxydProjectileComponent>(uid))
                    EnterDormantLinger(bullet, claim, hitWorldPos);
            }
            else
            {
                CleanupAndDeleteBullet(uid);
            }
        }
    }

    private void StopProjectileOnSolidHull(Entity<OxydProjectileComponent> bullet, Vector2 impactPos)
    {
        var uid = bullet.Owner;
        var comp = bullet.Comp;
        var hasClaim = _claimQuery.TryComp(uid, out var claim);
        var isHitscan = HasComp<OxydHitscanProjectileComponent>(uid);

        if (hasClaim && !isHitscan && claim!.ConfirmedLagCompHits <= comp.maxHits)
        {
            if (!HasComp<DormantOxydProjectileComponent>(uid))
                EnterDormantLinger(bullet, claim, impactPos);
        }
        else
        {
            CleanupAndDeleteBullet(uid);
        }
    }

    private bool IsMultiZStaticPathClear(
        EntityUid bulletUid,
        EntityUid shooter,
        EntityUid target,
        OxydProjectileComponent projComp,
        MapId startMapId,
        Vector2 originPos,
        Vector2 dir,
        float totalDist,
        int mask)
    {
        var curMapId = startMapId;
        var curDepth = _zLevels.GetDepth(curMapId);
        var sCur = 0f;
        var zSlope = projComp.HasZTrajectory ? projComp.ZDeltaPerMeter : 0f;
        var originZ = projComp.HasZTrajectory ? projComp.OriginZ : curDepth + SharedZBallisticSystem.StandingMuzzleLocalZ;

        for (var slice = 0; slice < 12 && sCur < totalDist - 0.05f; slice++)
        {
            var sEnd = totalDist;
            var crossesBoundary = false;
            var goingUp = false;

            if (projComp.HasZTrajectory && MathF.Abs(zSlope) > 1e-5f)
            {
                goingUp = zSlope > 0f;
                var zNow = originZ + zSlope * sCur;
                var nextPlane = goingUp ? MathF.Floor(zNow) + 1f : MathF.Floor(zNow);
                if (!goingUp && MathF.Abs(zNow - nextPlane) < 1e-4f)
                    nextPlane -= 1f;

                var sBoundary = (nextPlane - originZ) / zSlope;
                if (sBoundary > sCur + 1e-4f && sBoundary < sEnd - 0.05f)
                {
                    sEnd = sBoundary;
                    crossesBoundary = true;
                }
            }

            var segStart = originPos + dir * sCur;
            var segLen = sEnd - sCur;
            var segDelta = dir * segLen;

            var wallFilter = new QueryFilter
            {
                MaskBits = mask,
                LayerBits = 0,
                IsIgnored = uid =>
                    uid == bulletUid ||
                    uid == shooter ||
                    uid == target ||
                    _stairQuery.HasComp(uid) ||
                    _stairStepQuery.HasComp(uid) ||
                    !_physQuery.TryComp(uid, out var p) ||
                    p.BodyType != BodyType.Static,
            };

            var wallRay = _rayCastSystem.CastRay(curMapId, segStart, segDelta, wallFilter);
            if (wallRay.Hit)
            {
                foreach (var hit in wallRay.Results)
                {
                    var hitS = sCur + hit.Fraction * segLen;
                    if (hitS >= totalDist - 0.1f)
                        break;

                    if (projComp.HasZTrajectory)
                    {
                        var hitZ = originZ + zSlope * hitS;
                        if (!_zBallistic.DoesProjectileZIntersectEntity(hitZ, hit.Entity, out _))
                            continue;
                    }

                    return false;
                }
            }

            sCur = sEnd;
            if (!crossesBoundary)
                break;

            var crossWorld = originPos + dir * sCur;
            if (!_zBallistic.IsDeckBoundaryOpen(curMapId, curDepth, crossWorld, goingUp, out var nextMapId, out _, out _))
                return false;

            curMapId = nextMapId;
            curDepth = _zLevels.GetDepth(curMapId);
        }

        return true;
    }

    private void EnterDormantLinger(
        Entity<OxydProjectileComponent> bullet,
        ServerOxydProjectileClaimComponent claim,
        Vector2 wallStopPos)
    {
        var uid = bullet.Owner;
        if (HasComp<DormantOxydProjectileComponent>(uid))
            return;

        claim.WallStopPosition = wallStopPos;

        if (_physQuery.TryComp(uid, out var phys))
        {
            _physicsSystem.SetLinearVelocity(uid, Vector2.Zero, body: phys);
            _physicsSystem.SetCanCollide(uid, false, body: phys);
        }

        _transform.DetachEntity(uid, Transform(uid));
        RemCompDeferred<ActiveOxydProjectileComponent>(uid);

        var dormant = EnsureComp<DormantOxydProjectileComponent>(uid);
        dormant.DeleteAtTick = new GameTick(_gameTiming.CurTick.Value + (uint)(GetEffectiveMaxClaimTicks() + 2));
    }

    private void CleanupAndDeleteBullet(EntityUid bulletUid)
    {
        if (TerminatingOrDeleted(bulletUid))
            return;

        if (_claimQuery.TryComp(bulletUid, out var claim) &&
            claim.ClientProjectileId != 0 &&
            _shooterProjectilesQuery.TryComp(claim.Shooter, out var shooterProjs))
        {
            shooterProjs.Projectiles.Remove(claim.ClientProjectileId);
        }

        RemCompDeferred<ActiveOxydProjectileComponent>(bulletUid);
        RemCompDeferred<DormantOxydProjectileComponent>(bulletUid);
        QueueDel(bulletUid);
    }

    /// <summary>
    /// Launches newly fired player projectiles: processes immediate hitscan claims first (never warps hitscans),
    /// and tick-steps late-arriving ballistic projectiles through historical lag-comp snapshots + static world.
    /// </summary>
    public void LaunchWarpedProjectiles(
        IReadOnlyList<Entity<OxydProjectileComponent>> entities,
        int ticksBehind,
        List<ClientHitClaimEntry>? immediateHitscanClaims)
    {
        var clampedWarp = Math.Clamp(ticksBehind, 0, _maxBulletWarpTicks);
        var tickSec = (float)_gameTiming.TickPeriod.TotalSeconds;

        for (var i = 0; i < entities.Count; i++)
        {
            var ent = entities[i];
            if (TerminatingOrDeleted(ent.Owner))
                continue;

            if (HasComp<OxydHitscanProjectileComponent>(ent.Owner))
            {
                ProcessServerHitscanWithClaims(ent, immediateHitscanClaims, removeFromQueue: true);
                continue;
            }

            if (clampedWarp <= 0)
                continue;

            WarpBallisticProjectile(ent, clampedWarp, tickSec);
        }
    }

    private void ProcessServerHitscanWithClaims(
        Entity<OxydProjectileComponent> ent,
        List<ClientHitClaimEntry>? immediateClaims,
        bool removeFromQueue)
    {
        var uid = ent.Owner;
        var comp = ent.Comp;
        var startPos = comp.initialPosition;
        var velSq = comp.initialMovement.LengthSquared();
        var dir = velSq > 1e-8f ? comp.initialMovement / MathF.Sqrt(velSq) : Vector2.UnitX;

        var claimDist = float.MaxValue;
        if (immediateClaims is { Count: > 0 } && _claimQuery.TryComp(uid, out var claim))
        {
            for (var i = 0; i < immediateClaims.Count; i++)
            {
                var c = immediateClaims[i];
                if (c.ClientProjectileId != comp.ClientProjectileId)
                    continue;

                var target = GetEntity(c.Target);
                if (TryValidateAndApplyHitClaim(claim.Shooter, ent, c.ClientProjectileId, target, c.ClaimedHitPosition, c.TargetTick))
                {
                    var d = Vector2.Distance(startPos.Position, c.ClaimedHitPosition.Position);
                    if (d < claimDist)
                        claimDist = d;
                }

                if (TerminatingOrDeleted(uid))
                    break;
            }
        }

        // If the hitscan still has penetration left after validated client claims, run server-sim sweep.
        var actualTravel = claimDist < float.MaxValue ? claimDist : HitscanTickRange;
        if (!TerminatingOrDeleted(uid) && startPos.MapId != MapId.Nullspace && _map.MapExists(startPos.MapId))
        {
            _transform.SetMapCoordinates(uid, startPos);
            ProcessHitscan(ent, HitscanTickRange, out var simTravel);
            actualTravel = MathF.Min(actualTravel, simTravel);
        }

        // Broadcast hitscan visuals to everyone except the shooter (shooter already drew them locally).
        if (_map.TryGetMap(startPos.MapId, out var mapUid) && TryComp<HitscanBasicVisualsComponent>(uid, out var vizComp))
        {
            var rot = dir.ToAngle();
            GetHitscanEffect(new EntityCoordinates(mapUid.Value, startPos.Position), actualTravel, rot, vizComp, out var data);

            var cPos = startPos.Position;
            var box = SharedOxydHelpers.buildWorldBox(cPos.X, cPos.Y, cPos.X + dir.X * actualTravel, cPos.Y);
            var pvsBox = new Box2Rotated(box, rot, box.Center);
            var targets = _serverHelp.lookupPlayerSessions(startPos.MapId, pvsBox);
            targets.RemoveAll(x => x.AttachedEntity == comp.shotBy);

            var pvf = Filter.Empty();
            pvf.AddPlayers(targets);
            RaiseNetworkEvent(new DrawHitscanEvent { data = data }, pvf);
        }

        if (removeFromQueue)
            FireNextTick.Remove(ent);
        if (!TerminatingOrDeleted(uid))
            CleanupAndDeleteBullet(uid);
    }

    private void WarpBallisticProjectile(Entity<OxydProjectileComponent> ent, int warpTicks, float tickSec)
    {
        var uid = ent.Owner;
        var comp = ent.Comp;
        var velSq = comp.initialMovement.LengthSquared();
        if (velSq < 1e-8f || !TryGetProjectileMaskAndRadius(uid, out var mask, out var projRadius))
            return;

        var speed = MathF.Sqrt(velSq);
        var dir = comp.initialMovement / speed;
        var stepVec = comp.initialMovement * tickSec;
        var stepDist = speed * tickSec;
        var mapId = comp.initialPosition.MapId;
        if (mapId == MapId.Nullspace || !_map.MapExists(mapId))
            return;
        var curPos = comp.initialPosition.Position;
        var traveledDist = comp.DistanceTraveled;
        var startTick = _claimQuery.TryComp(uid, out var claim)
            ? claim.FiredServerTick
            : new GameTick(_gameTiming.CurTick.Value > (uint)warpTicks ? _gameTiming.CurTick.Value - (uint)warpTicks : 0u);

        for (var step = 0; step < warpTicks; step++)
        {
            if (TerminatingOrDeleted(uid) || HasComp<DormantOxydProjectileComponent>(uid))
                return;

            var nextPos = curPos + stepVec;
            var simTick = new GameTick(startTick.Value + (uint)step);

            // 1. Static + non-lag-compensated dynamic Z-filtered raycast.
            var worldFilter = new QueryFilter
            {
                MaskBits = mask,
                LayerBits = 0,
                IsIgnored = e =>
                    e == uid ||
                    e == comp.shotBy ||
                    comp.ignoring.Contains(e) ||
                    comp.hits.Contains(e) ||
                    _stairQuery.HasComp(e) ||
                    _stairStepQuery.HasComp(e) ||
                    _lagCompTagQuery.HasComp(e),
            };

            var worldHit = _rayCastSystem.CastRay(mapId, curPos, stepVec, worldFilter);
            var bestFrac = float.MaxValue;
            var bestEntity = EntityUid.Invalid;
            var bestPoint = nextPos;
            var bestIsLagComp = false;

            if (worldHit.Hit)
            {
                foreach (var hit in worldHit.Results)
                {
                    if (comp.HasZTrajectory)
                    {
                        var hitZ = SharedZBallisticSystem.EvaluateProjectileZ(comp, traveledDist + hit.Fraction * stepDist);
                        if (!_zBallistic.DoesProjectileZIntersectEntity(hitZ, hit.Entity, out _))
                            continue;
                    }

                    bestFrac = hit.Fraction;
                    bestEntity = hit.Entity;
                    bestPoint = hit.Point;
                    break;
                }
            }

            // 2. Historical lag-compensated entities at simTick (Z-filtered against snapshot bounds).
            var histQuery = EntityQueryEnumerator<ActiveOxydPositionHistoryComponent, OxydPositionHistoryComponent>();
            while (histQuery.MoveNext(out var targetUid, out _, out var history))
            {
                if (targetUid == comp.shotBy || comp.ignoring.Contains(targetUid) || comp.hits.Contains(targetUid))
                    continue;
                if (!history.TickHistory.TryGetValue(simTick, out var snap) &&
                    !history.TickHistory.TryGetNearestWithin(simTick, 1, out _, out snap))
                    continue;

                if (_lagComp.TestSweptSegmentAgainstSnapshot(
                        in snap,
                        mapId,
                        curPos,
                        nextPos,
                        projRadius,
                        mask,
                        out var frac,
                        out var hitPt) &&
                    frac < bestFrac)
                {
                    if (comp.HasZTrajectory)
                    {
                        var hitZ = SharedZBallisticSystem.EvaluateProjectileZ(comp, traveledDist + frac * stepDist);
                        if (hitZ < snap.ZMin - SharedZBallisticSystem.DefaultZTolerance ||
                            hitZ > snap.ZMax + SharedZBallisticSystem.DefaultZTolerance)
                        {
                            continue;
                        }
                    }

                    bestFrac = frac;
                    bestEntity = targetUid;
                    bestPoint = hitPt;
                    bestIsLagComp = true;
                }
            }

            if (bestEntity != EntityUid.Invalid)
            {
                ApplyServerProjectileHit(ent, bestEntity, bestPoint, isLagCompClaim: bestIsLagComp);
                if (TerminatingOrDeleted(uid) || HasComp<DormantOxydProjectileComponent>(uid))
                    return;

                var stepAdvance = MathF.Min(0.05f, stepDist * (1f - bestFrac));
                curPos = bestPoint + dir * stepAdvance;
                traveledDist += bestFrac * stepDist + stepAdvance;
            }
            else
            {
                // Check deck floor/ceiling crossing across this warp step
                if (comp.HasZTrajectory)
                {
                    var prevZ = SharedZBallisticSystem.EvaluateProjectileZ(comp, traveledDist);
                    var nextZ = SharedZBallisticSystem.EvaluateProjectileZ(comp, traveledDist + stepDist);
                    var prevFloor = (int) MathF.Floor(prevZ);
                    var nextFloor = (int) MathF.Floor(nextZ);
                    if (prevFloor != nextFloor && MathF.Abs(nextZ - prevZ) > 1e-6f)
                    {
                        var goingUp = nextZ > prevZ;
                        var planeZ = goingUp ? prevFloor + 1f : (float) prevFloor;
                        var frac = Math.Clamp((planeZ - prevZ) / (nextZ - prevZ), 0f, 1f);
                        var crossPos = Vector2.Lerp(curPos, nextPos, frac);
                        if (_zBallistic.IsDeckBoundaryOpen(mapId, prevFloor, crossPos, goingUp, out var nextMapId, out _, out _))
                        {
                            mapId = nextMapId;
                        }
                        else
                        {
                            StopProjectileOnSolidHull(ent, crossPos);
                            return;
                        }
                    }
                }

                curPos = nextPos;
                traveledDist += stepDist;
            }
        }

        if (!TerminatingOrDeleted(uid) && !HasComp<DormantOxydProjectileComponent>(uid))
        {
            comp.initialPosition = new MapCoordinates(curPos, mapId);
            comp.DistanceTraveled = traveledDist;
            comp.CurrentZ = SharedZBallisticSystem.EvaluateProjectileZ(comp, traveledDist);
            Dirty(ent);
        }
    }

    private bool TryGetProjectileMaskAndRadius(EntityUid bulletUid, out int mask, out float radius)
    {
        mask = 0;
        radius = 0.05f;
        if (!_fixturesQuery.TryComp(bulletUid, out var fixtures) || fixtures.Fixtures.Count == 0)
            return false;

        if (fixtures.Fixtures.TryGetValue("oxyd", out var oxydFix))
        {
            mask = oxydFix.CollisionMask;
            radius = MathF.Max(0.05f, GetFixtureRadius(oxydFix));
            return true;
        }

        if (fixtures.Fixtures.TryGetValue("projectile", out var projFix))
        {
            mask = projFix.CollisionMask;
            radius = MathF.Max(0.05f, GetFixtureRadius(projFix));
            return true;
        }

        foreach (var fix in fixtures.Fixtures.Values)
        {
            mask |= fix.CollisionMask;
            radius = MathF.Max(radius, GetFixtureRadius(fix));
        }

        return mask != 0;
    }

    private static float GetFixtureRadius(Fixture fix)
    {
        return fix.Shape switch
        {
            PhysShapeCircle c => c.Radius,
            PhysShapeAabb a => MathF.Max(a.LocalBounds.Width, a.LocalBounds.Height) * 0.5f,
            _ => fix.Shape.Radius,
        };
    }

    public override void projectileQueued(Entity<OxydProjectileComponent> projectile)
    {
    }

    public override void processProjectiles(float deltaTime)
    {
        for (var i = 0; i < FireNextTick.Count; i++)
        {
            var projectile = FireNextTick[i];
            if (TerminatingOrDeleted(projectile.Owner) || HasComp<DormantOxydProjectileComponent>(projectile.Owner))
                continue;

            var initPos = projectile.Comp.initialPosition;
            if (initPos.MapId == MapId.Nullspace || !_map.MapExists(initPos.MapId))
            {
                CleanupAndDeleteBullet(projectile.Owner);
                continue;
            }

            _transform.SetMapCoordinates(projectile.Owner, initPos);
            if (!HasComp<OxydHitscanProjectileComponent>(projectile.Owner))
            {
                var phys = Comp<PhysicsComponent>(projectile.Owner);
                _physicsSystem.SetBodyStatus(projectile.Owner, phys, BodyStatus.InAir, true);
                _physicsSystem.SetLinearDamping(projectile.Owner, phys, 0f, true);
                _physicsSystem.SetAngularDamping(projectile.Owner, phys, 0f, true);
                _physicsSystem.SetFriction(projectile.Owner, phys, 0f, true);
                _physicsSystem.SetSleepingAllowed(projectile.Owner, phys, false, true);
                _physicsSystem.SetLinearVelocity(projectile.Owner, projectile.Comp.initialMovement, true);

                var active = EnsureComp<ActiveOxydProjectileComponent>(projectile.Owner);
                active.LastWorldPos = projectile.Comp.initialPosition.Position;
                active.MapId = projectile.Comp.initialPosition.MapId;
            }
            else
            {
                ProcessServerHitscanWithClaims(projectile, immediateClaims: null, removeFromQueue: false);
            }
        }
    }
}
