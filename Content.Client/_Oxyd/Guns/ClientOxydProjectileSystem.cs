using System.Numerics;
using Content.Client._Oxyd.Framework;
using Content.Client.Effects;
using Content.Shared._Oxyd.Damage;
using Content.Shared._Oxyd.LagCompensation;
using Content.Shared._Oxyd.Limbs;
using Content.Shared._Oxyd.OxydGunSystem;
using Content.Shared.Damage.Components;
using Content.Shared.Weapons.Hitscan.Components;
using Content.Shared.Weapons.Ranged.Systems;
using Robust.Client.Animations;
using Robust.Client.GameObjects;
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

    private EntityQuery<OxydLagCompensatedComponent> _lagCompQuery;
    private EntityQuery<OxydDamageableComponent> _damageableQuery;
    private EntityQuery<DamageableComponent> _baseDamageableQuery;

    public static readonly EntProtoId HitscanProto = "HitscanEffect";

    public override void Initialize()
    {
        base.Initialize();
        _lagCompQuery = GetEntityQuery<OxydLagCompensatedComponent>();
        _damageableQuery = GetEntityQuery<OxydDamageableComponent>();
        _baseDamageableQuery = GetEntityQuery<DamageableComponent>();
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
            });
        }

        if (_damageableQuery.HasComp(other) || _baseDamageableQuery.HasComp(other) || _lagCompQuery.HasComp(other))
            _colorFlashEffect.RaiseEffectLocal(Color.Red, new List<EntityUid> { other });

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
            IsIgnored = e => e == projUid || e == comp.shotBy || comp.ignoring.Contains(e),
        };

        var result = _rayCastSystem.CastRay(comp.initialPosition.MapId, comp.initialPosition.Position, dir * HitscanTickRange, filter);
        if (!result.Hit)
            return;

        var hitCount = 0;
        var targetTick = _clientTiming.LastRealTick;
        foreach (var hit in result.Results)
        {
            hitCount++;
            if (_lagCompQuery.HasComp(hit.Entity))
            {
                claims.Add(new ClientHitClaimEntry
                {
                    ClientProjectileId = comp.ClientProjectileId,
                    Target = GetNetEntity(hit.Entity),
                    ClaimedHitPosition = new MapCoordinates(hit.Point, comp.initialPosition.MapId),
                    TargetTick = targetTick,
                });
            }

            if (hitCount > comp.maxHits)
                break;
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
                ProcessHitscan(projectile, HitscanTickRange, out var actualTravel);
                GetHitscanEffect(new EntityCoordinates(map.Value, pos), actualTravel, rot, vizComp, out var data);
                DrawHitscans(data);
            }
        }
    }
}
