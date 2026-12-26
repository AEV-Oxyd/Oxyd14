using System.Numerics;
using Content.Server._Oxyd.Guns;
using Content.Server._Oxyd.ZLevels.Systems;
using Content.Shared._Oxyd.Limbs;
using Content.Shared._Oxyd.OxydGunSystem;
using Content.Shared._Oxyd.ZLevels.Combat;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Ships;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.ZLevels.Ships;

/// <summary>
/// Server-authoritative cross-Z ship weapons firing controller. Validates turret ownership,
/// cooldowns, engagement range, and physical elevation/depression angle limits, then spawns
/// unified 3D distance-parameterized ballistic or hitscan <see cref="OxydProjectileComponent"/> shots
/// that cross Z-levels and detonate on the first solid deck hull intersected.
/// </summary>
public sealed partial class ServerShipWeaponsSystem : EntitySystem
{
    [Dependency] private ServerZLevelsSystem _zLevels = default!;
    [Dependency] private ServerShipSensorsSystem _sensors = default!;
    [Dependency] private ServerOxydProjectileSystem _projectiles = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private IGameTiming _timing = default!;

    private EntityQuery<ShipWeaponMountComponent> _mountQuery;
    private EntityQuery<TransformComponent> _xformQuery;
    private EntityQuery<MultiZGridDeckComponent> _deckQuery;
    private EntityQuery<MapComponent> _mapCompQuery;

    private const float MuzzleClearanceMeters = 0.55f;
    private const float TargetDeckCenterLocalZ = 0.50f;

    public int HullImpactsObserved { get; private set; }

    public override void Initialize()
    {
        base.Initialize();

        _mountQuery = GetEntityQuery<ShipWeaponMountComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
        _deckQuery = GetEntityQuery<MultiZGridDeckComponent>();
        _mapCompQuery = GetEntityQuery<MapComponent>();

        Subs.BuiEvents<ShipWeaponsConsoleComponent>(ShipWeaponsUiKey.Key, subs =>
        {
            subs.Event<ShipWeaponFireRequestMessage>(OnFireRequest);
        });
    }

    [SubscribeLocalEvent]
    private void OnDeckHullImpact(ref ZDeckHullImpactEvent args)
    {
        HullImpactsObserved++;
    }

    private void OnFireRequest(Entity<ShipWeaponsConsoleComponent> ent, ref ShipWeaponFireRequestMessage args)
    {
        if (!_xformQuery.TryComp(ent.Owner, out var consoleXform) || consoleXform.GridUid is not { } consoleGrid)
            return;

        ent.Comp.SelectedTargetDepth = args.TargetDepth;
        Dirty(ent);

        EntityUid? consoleAssembly = _deckQuery.TryComp(consoleGrid, out var cDeck)
            ? cDeck.AssemblyUid
            : null;

        var firedAny = false;
        for (var i = 0; i < args.WeaponUids.Count; i++)
        {
            if (!TryGetEntity(args.WeaponUids[i], out var mountUid) ||
                !_xformQuery.TryComp(mountUid.Value, out var mXform) ||
                !mXform.Anchored ||
                mXform.GridUid is not { } mountGrid)
            {
                continue;
            }

            // Enforce ownership: console can only command weapons on its own ship/assembly
            var sameShip = mountGrid == consoleGrid ||
                           (consoleAssembly != null &&
                            _deckQuery.TryComp(mountGrid, out var mDeck) &&
                            mDeck.AssemblyUid == consoleAssembly.Value);
            if (!sameShip)
                continue;

            if (TryFireShipWeapon(mountUid.Value, args.WorldTargetXY, args.TargetDepth, args.Actor, out _))
                firedAny = true;
        }

        if (firedAny)
            _sensors.PushRadarState(ent.Owner, ent.Comp);
    }

    /// <summary>
    /// Validates elevation/depression limits, range, and cooldown for <paramref name="mountUid"/>,
    /// then fires a 3D cross-Z ballistic or hitscan projectile toward <c>(worldTargetXY, targetDepth)</c>.
    /// </summary>
    public bool TryFireShipWeapon(
        EntityUid mountUid,
        Vector2 worldTargetXY,
        int targetDepth,
        EntityUid? shooter,
        out EntityUid? spawnedProjectile)
    {
        spawnedProjectile = null;

        if (TerminatingOrDeleted(mountUid) ||
            !_mountQuery.TryComp(mountUid, out var mount) ||
            !_xformQuery.TryComp(mountUid, out var mountXform) ||
            mountXform.MapUid is not { } sourceMapUid ||
            !_mapCompQuery.TryComp(sourceMapUid, out var sourceMapComp))
        {
            return false;
        }

        var curTime = _timing.CurTime;
        if (curTime < mount.NextFireTime)
            return false;

        var mountWorldPos = _transform.GetWorldPosition(mountXform);
        var toTarget = worldTargetXY - mountWorldPos;
        var horizDist = toTarget.Length();
        if (horizDist < SharedZBallisticSystem.MinAimHorizontalDistance || horizDist > mount.MaxRange)
            return false;

        var sourceDepth = _zLevels.GetDepth(sourceMapUid);
        var originZ = sourceDepth + mount.MuzzleLocalZ;
        var targetZ = targetDepth + TargetDeckCenterLocalZ;
        var zDeltaPerMeter = (targetZ - originZ) / horizDist;

        // Enforce mount elevation/depression limits (rejects impossible steep close-range fire)
        if (!mount.IsZDeltaWithinLimits(zDeltaPerMeter))
            return false;

        var dir = toTarget / horizDist;
        var spawnOffset = MathF.Min(MuzzleClearanceMeters, horizDist * 0.25f);
        var spawnWorldPos = mountWorldPos + dir * spawnOffset;
        var spawnOriginZ = originZ + zDeltaPerMeter * spawnOffset;

        var targetMapId = sourceMapComp.MapId;
        if (_zLevels.TryGetMapOffset(sourceMapUid, targetDepth - sourceDepth, out var targetMapUid) &&
            _mapCompQuery.TryComp(targetMapUid, out var targetMapComp))
        {
            targetMapId = targetMapComp.MapId;
        }

        var projUid = Spawn(mount.ProjectilePrototype, MapCoordinates.Nullspace);
        var projComp = EnsureComp<OxydProjectileComponent>(projUid);
        projComp.firedFrom = mountUid;
        projComp.shotBy = shooter ?? mountUid;
        projComp.ignoring.Add(mountUid);
        if (mountXform.GridUid is { } ownGrid)
            projComp.ignoring.Add(ownGrid);

        projComp.TargetLimb = OxydLimb.Chest;
        projComp.initialPosition = new MapCoordinates(spawnWorldPos, sourceMapComp.MapId);
        projComp.aimedPosition = new MapCoordinates(worldTargetXY, targetMapId);
        projComp.initialMovement = dir * MathF.Max(1f, mount.ProjectileSpeed);
        projComp.OriginZ = spawnOriginZ;
        projComp.ZDeltaPerMeter = zDeltaPerMeter;
        projComp.OriginWorldPos = spawnWorldPos;
        projComp.CurrentZ = spawnOriginZ;
        projComp.DistanceTraveled = 0f;
        projComp.HasZTrajectory = true;

        _transform.SetWorldRotationNoLerp(projUid, dir.ToAngle());
        Dirty(projUid, projComp);

        if (mount.IsHitscan)
        {
            EnsureComp<OxydHitscanProjectileComponent>(projUid);
            _projectiles.ProcessHitscan((projUid, projComp), MathF.Min(mount.MaxRange, SharedOxydProjectileSystem.HitscanTickRange), out _);
            if (!TerminatingOrDeleted(projUid))
                QueueDel(projUid);
        }
        else
        {
            _projectiles.queueProjectile((projUid, projComp));
        }

        mount.NextFireTime = curTime + TimeSpan.FromSeconds(MathF.Max(0.05f, mount.CooldownSeconds));
        spawnedProjectile = projUid;
        return true;
    }
}
