using System.Numerics;
using Content.Client._Oxyd.Framework;
using Content.Client._Oxyd.ZLevels.Combat;
using Content.Client.Effects;
using Content.Shared._Oxyd.Damage;
using Content.Shared._Oxyd.LagCompensation;
using Content.Shared._Oxyd.Limbs;
using Content.Shared._Oxyd.OxydGunSystem;
using Content.Shared._Oxyd.ZLevels.Combat;
using Content.Shared._Oxyd.ZLevels.Stairs;
using Content.Shared.Damage.Components;
using Content.Shared.Weapons.Hitscan.Components;
using Content.Shared.Weapons.Ranged.Systems;
using Robust.Client.Animations;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.Player;
using Robust.Client.Timing;
using Robust.Shared.Map;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Events;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Client._Oxyd.OxydGunSystem;

/// <summary>
/// Client-side Oxyd projectile visuals and discrete-tick lag-comp hit declaration.
/// NEVER mutates damage or armour locally — all damage resolution is server-authoritative.
/// </summary>
public sealed partial class ClientOxydProjectileSystem : SharedOxydProjectileSystem
{
    [Dependency] private ColorFlashEffectSystem _colorFlashEffect = default!;
    [Dependency] private FixClientsidePhysicsSystem _patcher = default!;
    [Dependency] private OxydClientsidePleaseIgnoreSystem _ignore = default!;
    [Dependency] private SpriteSystem _sprite = default!;
    [Dependency] private AnimationPlayerSystem _animPlayer = default!;
    [Dependency] private IClientGameTiming _clientTiming = default!;
    [Dependency] private IPlayerManager _playerManager = default!;
    [Dependency] private IOverlayManager _overlayManager = default!;
    [Dependency] private IEyeManager _eyeManager = default!;

    private EntityQuery<OxydLagCompensatedComponent> _lagCompQuery;
    private EntityQuery<OxydDamageableComponent> _damageableQuery;
    private EntityQuery<DamageableComponent> _baseDamageableQuery;
    private EntityQuery<SpriteComponent> _spriteQuery;

    private ZProjectileVisualOverlay? _zVisualOverlay;
    private readonly Dictionary<EntityUid, (Vector2 LastPos, MapId MapId, EntityUid? LastStair)> _clientZTracking = new();
    private readonly List<EntityUid> _staleTracking = new();

    public static readonly EntProtoId HitscanProto = "HitscanEffect";

    public override void Initialize()
    {
        base.Initialize();
        _lagCompQuery = GetEntityQuery<OxydLagCompensatedComponent>();
        _damageableQuery = GetEntityQuery<OxydDamageableComponent>();
        _baseDamageableQuery = GetEntityQuery<DamageableComponent>();
        _spriteQuery = GetEntityQuery<SpriteComponent>();

        _zVisualOverlay = new ZProjectileVisualOverlay(EntityManager, _gameTiming, _transform);
        _overlayManager.AddOverlay(_zVisualOverlay);
    }

    public override void Shutdown()
    {
        base.Shutdown();
        if (_zVisualOverlay != null)
        {
            _overlayManager.RemoveOverlay(_zVisualOverlay);
            _zVisualOverlay = null;
        }
        _clientZTracking.Clear();
    }

    public override void Update(float deltaTime)
    {
        base.Update(deltaTime);

        if (_gameTiming.ApplyingState)
            return;

        // Post-physics client-side stair teleportation & 3D Z deck crossing visuals
        var query = EntityQueryEnumerator<OxydProjectileComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var comp, out var xform))
        {
            if (TerminatingOrDeleted(uid) || xform.MapID == MapId.Nullspace)
                continue;

            var curPos = _transform.GetWorldPosition(xform);
            if (!_clientZTracking.TryGetValue(uid, out var prev) || prev.MapId != xform.MapID)
            {
                _clientZTracking[uid] = (curPos, xform.MapID, null);
                continue;
            }

            // Predict cross-Z staircase teleportation locally so bullets visually traverse stairs
            // and can generate valid lag-comp hit claims on the destination deck.
            var vel = TryComp<PhysicsComponent>(uid, out var phys)
                ? _physics.GetMapLinearVelocity(uid, phys)
                : comp.initialMovement;
            var speedSq = vel.LengthSquared();
            if (speedSq >= SharedZStairSystem.ProjectileMinSpeedSq)
            {
                var velDir = vel / MathF.Sqrt(speedSq);
                if (_stairs.TryFindTeleportStairAlongSegment(
                        xform.MapID,
                        prev.LastPos,
                        curPos,
                        velDir,
                        prev.LastStair,
                        out var stairEnt,
                        out var stairXform,
                        out var pairedUid,
                        out var pairedXform,
                        out _,
                        out _))
                {
                    var stairDeltaZ = stairEnt.Comp.IsUpper ? -1 : 1;
                    if (!comp.HasZTrajectory || comp.ZDeltaPerMeter * stairDeltaZ >= -0.15f)
                    {
                        _stairs.ComputeStairProjectileTransition(
                            stairEnt,
                            stairXform,
                            pairedXform,
                            curPos,
                            out var destWorldPos,
                            out var pairedMouthPos);

                        var savedVel = phys != null ? phys.LinearVelocity : comp.initialMovement;
                        var savedRot = _transform.GetWorldRotation(xform);
                        _transform.SetMapCoordinates(uid, new MapCoordinates(destWorldPos, pairedXform.MapID));
                        _transform.SetWorldRotation(xform, savedRot);
                        if (phys != null)
                            _physics.SetLinearVelocity(uid, savedVel, body: phys);

                        _stairs.ReanchorOxydProjectileZOnDeck(comp, pairedXform.MapID, destWorldPos);
                        _clientZTracking[uid] = (pairedMouthPos, pairedXform.MapID, pairedUid);
                        continue;
                    }
                }
            }

            if (!comp.HasZTrajectory)
            {
                _clientZTracking[uid] = (curPos, xform.MapID, prev.LastStair);
                continue;
            }

            var crossing = _zBallistic.StepProjectileZAndDeckCrossing((uid, comp), prev.LastPos, curPos, xform.MapID);
            if (crossing.Outcome == ZCrossingOutcome.Transitioned)
            {
                _zVisualOverlay?.AddCrossingRipple(prev.MapId, crossing.CrossWorldPos, crossing.GoingUp);
                _zVisualOverlay?.AddCrossingRipple(crossing.NewMapId, crossing.CrossWorldPos, crossing.GoingUp);
                _clientZTracking[uid] = (crossing.CrossWorldPos, crossing.NewMapId, prev.LastStair);
            }
            else if (crossing.Outcome == ZCrossingOutcome.HitSolidHull)
            {
                _zVisualOverlay?.AddCrossingRipple(prev.MapId, crossing.CrossWorldPos, crossing.GoingUp);
                _clientZTracking.Remove(uid);
                QueueDel(uid);
            }
            else
            {
                _clientZTracking[uid] = (curPos, xform.MapID, prev.LastStair);
            }
        }

        if (_clientZTracking.Count > 0)
        {
            _staleTracking.Clear();
            foreach (var uid in _clientZTracking.Keys)
            {
                if (TerminatingOrDeleted(uid))
                    _staleTracking.Add(uid);
            }

            for (var i = 0; i < _staleTracking.Count; i++)
                _clientZTracking.Remove(_staleTracking[i]);
        }
    }

    public override void FrameUpdate(float frameTime)
    {
        base.FrameUpdate(frameTime);

        if (Count<OxydProjectileComponent>() == 0)
            return;

        // Visual bullet Z-level cue: camera-up sprite lift + subtle depth scale (without mutating physics Transform!)
        var eyeRot = _eyeManager.CurrentEye.Rotation;
        var screenUpWorld = (-eyeRot).RotateVec(Vector2.UnitY);

        var query = EntityQueryEnumerator<OxydProjectileComponent, SpriteComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var comp, out var sprite, out var xform))
        {
            if (!comp.HasZTrajectory || xform.MapID == MapId.Nullspace)
                continue;

            var curPos = _transform.GetWorldPosition(xform);
            var dist = Vector2.Distance(comp.OriginWorldPos, curPos);
            var worldZ = SharedZBallisticSystem.EvaluateProjectileZ(comp, dist);
            comp.CurrentZ = worldZ;

            var localZ = Math.Clamp(SharedZBallisticSystem.GetLocalZ(worldZ), 0f, 1f);
            // 16 px / 32 px/m = 0.50 m max offset span; chest (0.52) = 0 offset, prone (0.12) = -0.20m, head/high = +0.08..+0.24m
            var liftMeters = (localZ - SharedZBallisticSystem.StandingMuzzleLocalZ) * 0.50f;
            var worldRot = _transform.GetWorldRotation(xform);
            var localOffset = (-worldRot).RotateVec(screenUpWorld * liftMeters);

            _sprite.SetOffset((uid, sprite), localOffset);

            var scaleFactor = MathHelper.Lerp(0.86f, 1.12f, localZ);
            _sprite.SetScale((uid, sprite), new Vector2(scaleFactor, scaleFactor));
        }
    }

    [SubscribeNetworkEvent]
    private void OnDrawHitscan(DrawHitscanEvent msg)
    {
        DrawHitscans(msg.data);
    }

    public override bool shouldTriggerCollide(Entity<OxydProjectileComponent> obj, ref StartCollideEvent args)
    {
        if (!base.shouldTriggerCollide(obj, ref args))
            return false;
        return !_ignore.shouldIgnore(obj.Owner);
    }

    public override bool shouldTriggerCollide(Entity<OxydProjectileComponent> obj, EntityUid hitting)
    {
        if (!base.shouldTriggerCollide(obj, hitting))
            return false;
        return !_ignore.shouldIgnore(obj.Owner);
    }

    protected override void OnProjectileHit(Entity<OxydProjectileComponent> obj, EntityUid other, Vector2? hitWorldPos)
    {
        obj.Comp.hits.Add(other);

        if (obj.Comp.shotBy == _playerManager.LocalEntity &&
            !HasComp<OxydHitscanProjectileComponent>(obj.Owner) &&
            obj.Comp.ClientProjectileId != 0 &&
            obj.Comp.TargetLimb.IsSingleLimb() &&
            !TerminatingOrDeleted(other) &&
            _lagCompQuery.HasComp(other))
        {
            var mapCoords = hitWorldPos is { } hp
                ? new MapCoordinates(hp, Transform(obj.Owner).MapID)
                : _transform.GetMapCoordinates(obj.Owner);

            RaiseNetworkEvent(new ClientProjectileHitClaimEvent
            {
                ClientProjectileId = obj.Comp.ClientProjectileId,
                Gun = GetNetEntity(obj.Comp.firedFrom),
                Target = GetNetEntity(other),
                ClaimedHitPosition = mapCoords,
                TargetLimb = obj.Comp.TargetLimb,
                TargetTick = _clientTiming.LastRealTick,
                ClaimedMapDepth = _zLevels.GetDepth(mapCoords.MapId),
            });
        }

        if (_damageableQuery.HasComp(other) || _baseDamageableQuery.HasComp(other) || _lagCompQuery.HasComp(other))
            _colorFlashEffect.RaiseEffectLocal(Color.Red, new List<EntityUid> { other });

        if (ShouldStopAfterHit(obj, other, out _, out _))
            obj.Comp.Stopped = true;

        afterBulletCollide(obj, other);
    }

    /// <summary>
    /// Runs a read-only local raycast for a newly fired client hitscan projectile to populate
    /// <see cref="FiremodeClientsideFiredEvent.ImmediateHitscanClaims"/> with lag-compensated hits.
    /// </summary>
    public void CollectImmediateHitscanClaims(Entity<OxydProjectileComponent> proj, List<ClientHitClaimEntry> claims)
    {
        if (proj.Comp.ClientProjectileId == 0 || !HasComp<OxydHitscanProjectileComponent>(proj.Owner))
            return;
        if (!TryComp<PhysicsComponent>(proj.Owner, out var phys))
            return;

        var dirSq = proj.Comp.initialMovement.LengthSquared();
        if (dirSq < 1e-8f)
            return;

        var dir = proj.Comp.initialMovement / MathF.Sqrt(dirSq);
        var projUid = proj.Owner;
        var comp = proj.Comp;
        var filter = new QueryFilter
        {
            MaskBits = phys.CollisionMask,
            LayerBits = 0,
            IsIgnored = e => e == projUid || e == comp.shotBy || comp.ignoring.Contains(e) || _stairQuery.HasComp(e) || _stairStepQuery.HasComp(e),
        };

        var effectiveRange = GetEffectiveHitscanRange(projUid);
        var result = _rayCastSystem.CastRay(comp.initialPosition.MapId, comp.initialPosition.Position, dir * effectiveRange, filter);
        if (!result.Hit)
            return;

        _penetrationQuery.TryComp(projUid, out var pen);
        var nonWallHits = 0;
        var wallsHit = 0;
        var targetTick = _clientTiming.LastRealTick;
        var depth = _zLevels.GetDepth(comp.initialPosition.MapId);
        foreach (var hit in result.Results)
        {
            if (comp.HasZTrajectory)
            {
                var hitS = hit.Fraction * effectiveRange;
                var hitZ = SharedZBallisticSystem.EvaluateProjectileZ(comp, hitS);
                if (!_zBallistic.DoesProjectileZIntersectEntity(hitZ, hit.Entity, out _))
                    continue;
            }

            var isWall = IsWallOrWindow(hit.Entity);
            if (_lagCompQuery.HasComp(hit.Entity))
            {
                claims.Add(new ClientHitClaimEntry
                {
                    ClientProjectileId = comp.ClientProjectileId,
                    Target = GetNetEntity(hit.Entity),
                    ClaimedHitPosition = new MapCoordinates(hit.Point, comp.initialPosition.MapId),
                    TargetTick = targetTick,
                    ClaimedMapDepth = depth,
                });
            }

            if (pen != null)
            {
                if (pen.PenetrateAnything)
                    continue;

                if (isWall)
                {
                    wallsHit++;
                    if (pen.MaxWallPenetrations >= 0 && wallsHit > pen.MaxWallPenetrations)
                        break;
                    continue;
                }

                nonWallHits++;
                if (nonWallHits > comp.maxHits)
                    break;
            }
            else
            {
                nonWallHits++;
                if (nonWallHits > comp.maxHits)
                    break;
            }
        }
    }

    public override void projectileQueued(Entity<OxydProjectileComponent> projectile)
    {
    }

    private void DrawHitscans(List<HitscanVisualsData> scans)
    {
        foreach (var a in scans)
        {
            if (a.sprite is not SpriteSpecifier.Rsi rsi)
                continue;

            var coords = GetCoordinates(a.coordinates);
            if (!TryComp(coords.EntityId, out TransformComponent? relativeXform))
                continue;

            var ent = Spawn(HitscanProto, coords);
            var sprite = Comp<SpriteComponent>(ent);

            var xform = Transform(ent);
            var targetWorldRot = a.angle + _transform.GetWorldRotation(relativeXform);
            var delta = targetWorldRot - _transform.GetWorldRotation(xform);
            _transform.SetLocalRotationNoLerp(ent, xform.LocalRotation + delta, xform);

            sprite[EffectLayers.Unshaded].AutoAnimated = false;
            _sprite.LayerSetSprite((ent, sprite), EffectLayers.Unshaded, rsi);
            _sprite.LayerSetRsiState((ent, sprite), EffectLayers.Unshaded, rsi.RsiState);
            _sprite.SetScale((ent, sprite), new Vector2(a.scale, 1f));
            sprite[EffectLayers.Unshaded].Visible = true;

            // Ground-projected hitscan shadow + vertical lift offset
            var avgLocalZ = Math.Clamp(SharedZBallisticSystem.GetLocalZ((a.StartZ + a.EndZ) * 0.5f), 0f, 1f);
            var liftMeters = (avgLocalZ - SharedZBallisticSystem.StandingMuzzleLocalZ) * 0.50f;
            if (MathF.Abs(liftMeters) > 0.01f)
            {
                var eyeRot = _eyeManager.CurrentEye.Rotation;
                var screenUpWorld = (-eyeRot).RotateVec(Vector2.UnitY);
                _sprite.SetOffset((ent, sprite), (-_transform.GetWorldRotation(xform)).RotateVec(screenUpWorld * liftMeters));
            }

            if (_zVisualOverlay != null && a.scale > 0.5f)
            {
                var worldCenter = _transform.GetWorldPosition(xform);
                var beamDir = targetWorldRot.ToVec();
                var halfLen = a.scale * 0.5f;
                _zVisualOverlay.AddHitscanShadow(xform.MapID, worldCenter - beamDir * halfLen, worldCenter + beamDir * halfLen);
            }

            var anim = new Animation
            {
                Length = TimeSpan.FromSeconds(0.48f),
                AnimationTracks =
                {
                    new AnimationTrackSpriteFlick
                    {
                        LayerKey = EffectLayers.Unshaded,
                        KeyFrames =
                        {
                            new AnimationTrackSpriteFlick.KeyFrame(rsi.RsiState, 0f),
                        },
                    },
                },
            };

            _animPlayer.Play(ent, anim, "hitscan-effect");
        }
    }

    public override void processProjectiles(float deltaTime)
    {
        foreach (var projectile in FireNextTick)
        {
            if (TerminatingOrDeleted(projectile.Owner))
                continue;

            var initPos = projectile.Comp.initialPosition;
            if (initPos.MapId == MapId.Nullspace || !_map.MapExists(initPos.MapId))
            {
                QueueDel(projectile.Owner);
                continue;
            }

            _transform.SetMapCoordinates(projectile.Owner, initPos);
            _transform.SetWorldRotationNoLerp(projectile.Owner, projectile.Comp.initialMovement.ToWorldAngle());
            if (!HasComp<OxydHitscanProjectileComponent>(projectile.Owner))
            {
                var phys = Comp<PhysicsComponent>(projectile.Owner);
                _physics.SetBodyStatus(projectile.Owner, phys, BodyStatus.InAir, false);
                _physics.SetLinearDamping(projectile.Owner, phys, 0f, false);
                _physics.SetAngularDamping(projectile.Owner, phys, 0f, false);
                _physics.SetFriction(projectile.Owner, phys, 0f, false);
                _physics.SetLinearVelocity(projectile.Owner, projectile.Comp.initialMovement);
                _patcher.startForcedPrediction(projectile.Owner);
            }
            else
            {
                var map = _transform.GetMap(projectile.Owner);
                if (map is null || TerminatingOrDeleted(map) || !TryComp<HitscanBasicVisualsComponent>(projectile, out var vizComp))
                    continue;

                var pos = _transform.GetWorldPosition(projectile.Owner);
                var rot = Transform(projectile.Owner).LocalRotation;
                ProcessHitscan(projectile, GetEffectiveHitscanRange(projectile.Owner), out var actualTravel);
                GetHitscanEffect(new EntityCoordinates(map.Value, pos), actualTravel, rot, vizComp, out var data);
                DrawHitscans(data);
            }
        }
    }
}
