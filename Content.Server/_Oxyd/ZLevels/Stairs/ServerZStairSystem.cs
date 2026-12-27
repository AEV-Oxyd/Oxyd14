using System.Numerics;
using Content.Server._Oxyd.Guns;
using Content.Server.NPC.Pathfinding;
using Content.Shared._Oxyd.OxydGunSystem;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared._Oxyd.ZLevels.Stairs;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Maps;
using Content.Shared.Projectiles;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.ZLevels.Stairs;

/// <summary>
/// Server staircase coordinator:
/// <list type="bullet">
/// <item>Registers bidirectional NPC <see cref="PathPortal"/> links across linked stair pairs.</item>
/// <item>Spawns and manages the non-teleporting approach step tile for each teleport stair:
/// <c>ZStairStepUp</c> at <c>tile - ascentDir</c> behind <c>ZStairLower</c> (Z = 0) and
/// <c>ZStairStepDown</c> at <c>tile + ascentDir</c> ahead of <c>ZStairUpper</c> (Z = 1),
/// forming a 4-entity offset staircase across the two Z-levels.</item>
/// <item>Teleports active bullets/projectiles entering a linked teleport stair tile cleanly onto
/// the paired deck instead of letting stairs absorb them.</item>
/// </list>
/// </summary>
public sealed partial class ServerZStairSystem : EntitySystem
{
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private PathfindingSystem _pathfinding = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedPhysicsSystem _physics = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private TurfSystem _turf = default!;
    [Dependency] private ZOpeningCacheSystem _openingCache = default!;
    [Dependency] private SharedZStairSystem _stairs = default!;

    private EntityQuery<ZStairComponent> _stairQuery;
    private EntityQuery<ZStairStepComponent> _stairStepQuery;
    private EntityQuery<ZStairTeleportedProjectileComponent> _teleportedQuery;
    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<TransformComponent> _xformQuery;
    private EntityQuery<PhysicsComponent> _physQuery;

    private static readonly EntProtoId StairStepUpProto = "ZStairStepUp";
    private static readonly EntProtoId StairStepDownProto = "ZStairStepDown";

    private const float ProjectileMinSpeedSq = 0.25f;
    private const float ProjectileDirDotThreshold = 0.25f;
    private static readonly TimeSpan ProjectileTeleportCooldown = TimeSpan.FromSeconds(0.35);

    public override void Initialize()
    {
        base.Initialize();
        UpdatesAfter.Add(typeof(SharedPhysicsSystem));

        _stairQuery = GetEntityQuery<ZStairComponent>();
        _stairStepQuery = GetEntityQuery<ZStairStepComponent>();
        _teleportedQuery = GetEntityQuery<ZStairTeleportedProjectileComponent>();
        _gridQuery = GetEntityQuery<MapGridComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
        _physQuery = GetEntityQuery<PhysicsComponent>();
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        if (Count<ZStairComponent>() == 0)
            return;

        // 1) Active Oxyd ballistic projectiles (Active Component Pattern: only live flying bullets).
        var oxydQuery = EntityQueryEnumerator<ActiveOxydProjectileComponent, OxydProjectileComponent, PhysicsComponent, TransformComponent>();
        while (oxydQuery.MoveNext(out var uid, out var active, out var oxydProj, out var phys, out var xform))
        {
            if (TerminatingOrDeleted(uid) || xform.MapID == MapId.Nullspace || HasComp<DormantOxydProjectileComponent>(uid))
                continue;

            TryTeleportProjectileThroughStair(uid, xform, phys, oxydProj, active, active.LastWorldPos);
        }

        // 2) Active vanilla projectiles (only live flying bullets carry ProjectileComponent).
        var vanillaQuery = EntityQueryEnumerator<ProjectileComponent, PhysicsComponent, TransformComponent>();
        while (vanillaQuery.MoveNext(out var uid, out _, out var phys, out var xform))
        {
            if (TerminatingOrDeleted(uid) || xform.MapID == MapId.Nullspace)
                continue;

            TryTeleportProjectileThroughStair(uid, xform, phys, null, null, lastWorldPos: null);
        }
    }

    [SubscribeLocalEvent]
    private void OnStairStateChanged(ref ZStairStateChangedEvent args)
    {
        if (!_stairQuery.TryComp(args.StairUid, out var stair))
            return;

        if (args.Removed)
            CleanupApproachSteps((args.StairUid, stair));
        else
            EnsureApproachSteps((args.StairUid, stair));
    }

    [SubscribeLocalEvent]
    private void OnStairLinkChanged(ref ZStairLinkChangedEvent args)
    {
        if (!_stairQuery.TryComp(args.LowerStair, out var lowerComp))
            return;

        // Clean up any previous portal handle
        if (lowerComp.PathPortalHandle >= 0)
        {
            _pathfinding.RemovePortal(lowerComp.PathPortalHandle);
            lowerComp.PathPortalHandle = -1;
        }

        if (!args.Linked || args.UpperStair is not { } upperUid || TerminatingOrDeleted(upperUid))
            return;

        if (!_xformQuery.TryComp(args.LowerStair, out var lowerXform) ||
            !_xformQuery.TryComp(upperUid, out var upperXform))
        {
            return;
        }

        // Link lower stair tile to upper landing tile right ahead of the stairwell cutout
        var ascentDir = _stairs.GetStairAscentWorldDir(args.LowerStair);
        var upperLandingCoords = upperXform.Coordinates.Offset(ascentDir * 0.9f);

        if (_pathfinding.TryCreatePortal(lowerXform.Coordinates, upperLandingCoords, out var handle))
        {
            lowerComp.PathPortalHandle = handle;
        }
    }

    /// <summary>
    /// Ensures a teleport staircase tile has its adjacent non-teleporting approach step tile spawned
    /// and linked: <c>ZStairStepUp</c> at <c>tile - ascentDir</c> for <c>ZStairLower</c> (<c>!IsUpper</c>),
    /// or <c>ZStairStepDown</c> at <c>tile + ascentDir</c> for <c>ZStairUpper</c> (<c>IsUpper</c>).
    /// Idempotent across manual placement, rotation, and YAML map save/load cycles.
    /// </summary>
    public void EnsureApproachSteps(Entity<ZStairComponent> ent)
    {
        if (!ent.Comp.IsTeleportTile || !ent.Comp.SpawnApproachSteps || TerminatingOrDeleted(ent.Owner))
            return;

        if (!_xformQuery.TryComp(ent.Owner, out var xform) ||
            !xform.Anchored ||
            xform.GridUid is not { Valid: true } gridUid ||
            !_gridQuery.TryComp(gridUid, out var grid))
        {
            return;
        }

        var forwardTileDir = _stairs.GetLocalForwardTileDir(ent.Owner, xform);
        var baseTile = _map.LocalToTile(gridUid, grid, xform.Coordinates);
        var expectedStepTile = baseTile - forwardTileDir;

        // Prune deleted, stale, wrong-side, or out-of-position steps (e.g. after rotating a stair in mapping mode).
        // Check ParentUid instead of GridUid so steps loaded right after their owner during YAML deserialization
        // (before the step's TransformComponent.Startup populates GridUid) are preserved without duplication.
        for (var i = ent.Comp.ApproachSteps.Count - 1; i >= 0; i--)
        {
            var existing = ent.Comp.ApproachSteps[i];
            if (TerminatingOrDeleted(existing) ||
                !_stairStepQuery.TryComp(existing, out var existingComp) ||
                existingComp.IsUpper != ent.Comp.IsUpper ||
                !_xformQuery.TryComp(existing, out var existingXform) ||
                existingXform.ParentUid != gridUid ||
                _map.LocalToTile(gridUid, grid, existingXform.Coordinates) != expectedStepTile)
            {
                if (!TerminatingOrDeleted(existing) &&
                    _stairStepQuery.TryComp(existing, out var staleComp) &&
                    staleComp.OwnerStair == ent.Owner)
                {
                    QueueDel(existing);
                }

                ent.Comp.ApproachSteps.RemoveAt(i);
            }
        }

        if (ent.Comp.ApproachSteps.Count >= 1)
        {
            var stepUid = ent.Comp.ApproachSteps[0];
            if (_stairStepQuery.TryComp(stepUid, out var stepComp) &&
                (stepComp.OwnerStair != ent.Owner || stepComp.IsUpper != ent.Comp.IsUpper))
            {
                stepComp.OwnerStair = ent.Owner;
                stepComp.IsUpper = ent.Comp.IsUpper;
                Dirty(stepUid, stepComp);
            }

            if (_xformQuery.TryComp(stepUid, out var stepXform) && stepXform.LocalRotation != xform.LocalRotation)
                _transform.SetLocalRotation(stepUid, xform.LocalRotation, stepXform);

            return;
        }

        var protoId = ent.Comp.IsUpper ? StairStepDownProto : StairStepUpProto;
        EnsureSingleStepTile(ent, gridUid, grid, xform.LocalRotation, expectedStepTile, protoId, stepIndex: 0);
    }

    private void EnsureSingleStepTile(
        Entity<ZStairComponent> stair,
        EntityUid gridUid,
        MapGridComponent grid,
        Angle localRotation,
        Vector2i stepTile,
        EntProtoId protoId,
        int stepIndex)
    {
        // Check if we already own a step at this index.
        for (var i = 0; i < stair.Comp.ApproachSteps.Count; i++)
        {
            var existing = stair.Comp.ApproachSteps[i];
            if (_stairStepQuery.TryComp(existing, out var existingComp) && existingComp.StepIndex == stepIndex)
                return;
        }

        if (!_map.TryGetTileRef(gridUid, grid, stepTile, out var tileRef) ||
            _turf.IsTileOpenFloorZ(tileRef.Tile))
        {
            return;
        }

        if (_openingCache.IsTileOccluded(gridUid, stepTile))
            return;

        // Adopt an existing anchored step on this tile (e.g. from manual placement or map reload)
        // or skip if another teleport stair occupies it.
        var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, stepTile);
        while (anchored.MoveNext(out var candidate))
        {
            if (_stairQuery.HasComp(candidate.Value))
                return;

            if (_stairStepQuery.TryComp(candidate.Value, out var foundStep) &&
                foundStep.IsUpper == stair.Comp.IsUpper)
            {
                foundStep.OwnerStair = stair.Owner;
                foundStep.StepIndex = stepIndex;
                Dirty(candidate.Value, foundStep);
                if (_xformQuery.TryComp(candidate.Value, out var foundXform) && foundXform.LocalRotation != localRotation)
                    _transform.SetLocalRotation(candidate.Value, localRotation, foundXform);
                if (!stair.Comp.ApproachSteps.Contains(candidate.Value))
                    stair.Comp.ApproachSteps.Add(candidate.Value);
                return;
            }
        }

        var stepCoords = _map.GridTileToLocal(gridUid, grid, stepTile);
        var stepUid = SpawnAttachedTo(protoId, stepCoords, rotation: localRotation);
        if (_xformQuery.TryComp(stepUid, out var stepXform))
        {
            if (stepXform.LocalRotation != localRotation)
                _transform.SetLocalRotation(stepUid, localRotation, stepXform);
            if (!stepXform.Anchored)
                _transform.AnchorEntity((stepUid, stepXform));
        }

        if (_stairStepQuery.TryComp(stepUid, out var stepComp))
        {
            stepComp.OwnerStair = stair.Owner;
            stepComp.IsUpper = stair.Comp.IsUpper;
            stepComp.StepIndex = stepIndex;
            Dirty(stepUid, stepComp);
        }

        stair.Comp.ApproachSteps.Add(stepUid);
    }

    private void CleanupApproachSteps(Entity<ZStairComponent> ent)
    {
        if (ent.Comp.ApproachSteps.Count == 0)
            return;

        // Avoid modifying sibling entities if the owning grid/map itself is tearing down.
        var gridTerminating = _xformQuery.TryComp(ent.Owner, out var xform) &&
                              xform.GridUid is { Valid: true } g &&
                              TerminatingOrDeleted(g);

        if (!gridTerminating)
        {
            for (var i = 0; i < ent.Comp.ApproachSteps.Count; i++)
            {
                var stepUid = ent.Comp.ApproachSteps[i];
                if (!TerminatingOrDeleted(stepUid) &&
                    _stairStepQuery.TryComp(stepUid, out var stepComp) &&
                    (stepComp.OwnerStair == null || stepComp.OwnerStair == ent.Owner))
                {
                    QueueDel(stepUid);
                }
            }
        }

        ent.Comp.ApproachSteps.Clear();
    }

    private void TryTeleportProjectileThroughStair(
        EntityUid projUid,
        TransformComponent xform,
        PhysicsComponent phys,
        OxydProjectileComponent? oxydProj,
        ActiveOxydProjectileComponent? activeOxyd,
        Vector2? lastWorldPos)
    {
        var worldVel = _physics.GetMapLinearVelocity(projUid, phys);
        var speedSq = worldVel.LengthSquared();
        if (speedSq < ProjectileMinSpeedSq)
            return;

        var velDir = worldVel / MathF.Sqrt(speedSq);
        var curWorldPos = _transform.GetWorldPosition(xform);

        if (!TryFindTeleportStairAlongPath(xform, curWorldPos, lastWorldPos, out var stairEnt, out var stairXform))
            return;

        if (!stairEnt.Comp.IsTeleportTile ||
            stairEnt.Comp.PairedStair is not { Valid: true } pairedUid ||
            TerminatingOrDeleted(pairedUid) ||
            !_xformQuery.TryComp(pairedUid, out var pairedXform) ||
            pairedXform.MapID == MapId.Nullspace ||
            pairedXform.MapID == xform.MapID)
        {
            return;
        }

        if (_teleportedQuery.TryComp(projUid, out var recent) &&
            recent.LastTargetStair == stairEnt.Owner &&
            _timing.CurTime < recent.CooldownUntil)
        {
            return;
        }

        var pointingDir = _stairs.GetStairPointingWorldDir(stairEnt);
        if (Vector2.Dot(velDir, pointingDir) <= ProjectileDirDotThreshold)
            return;

        var deltaZ = stairEnt.Comp.IsUpper ? -1 : 1;

        // If an Oxyd 3D bullet is explicitly pitched steeply AWAY from this stair's destination deck,
        // let its own 3D Z trajectory handle it instead of forcing it opposite its pitch.
        if (oxydProj != null &&
            oxydProj.HasZTrajectory &&
            oxydProj.ZDeltaPerMeter * deltaZ < -0.05f)
        {
            return;
        }

        var stairWorldPos = _transform.GetWorldPosition(stairXform);
        var pairedWorldPos = _transform.GetWorldPosition(pairedXform);
        var relOffset = curWorldPos - stairWorldPos;
        var newWorldPos = pairedWorldPos + relOffset;

        var savedLinearVel = phys.LinearVelocity;
        var savedWorldRot = _transform.GetWorldRotation(xform);

        if (pairedXform.GridUid is { Valid: true } targetGridUid && _gridQuery.HasComp(targetGridUid))
        {
            var localCoords = _transform.ToCoordinates(targetGridUid, new MapCoordinates(newWorldPos, pairedXform.MapID));
            _transform.SetCoordinates(projUid, xform, localCoords);
        }
        else
        {
            _transform.SetMapCoordinates(projUid, new MapCoordinates(newWorldPos, pairedXform.MapID));
        }

        _transform.SetWorldRotation(xform, savedWorldRot);
        _physics.SetLinearVelocity(projUid, savedLinearVel, body: phys);

        var marker = EnsureComp<ZStairTeleportedProjectileComponent>(projUid);
        marker.LastTargetStair = pairedUid;
        marker.CooldownUntil = _timing.CurTime + ProjectileTeleportCooldown;

        if (oxydProj != null)
        {
            if (oxydProj.HasZTrajectory)
            {
                oxydProj.OriginZ += deltaZ;
                oxydProj.CurrentZ += deltaZ;
            }

            Dirty(projUid, oxydProj);
        }

        if (activeOxyd != null)
        {
            activeOxyd.MapId = pairedXform.MapID;
            activeOxyd.LastWorldPos = newWorldPos;
        }
    }

    private bool TryFindTeleportStairAlongPath(
        TransformComponent projXform,
        Vector2 curWorldPos,
        Vector2? lastWorldPos,
        out Entity<ZStairComponent> stairEnt,
        out TransformComponent stairXform)
    {
        if (TryFindAnchoredTeleportStairAtWorldPos(projXform.MapID, curWorldPos, out stairEnt, out stairXform))
            return true;

        // Also check the midpoint between lastWorldPos and curWorldPos so high-velocity rounds never skip a 1m stair tile.
        if (lastWorldPos.HasValue && Vector2.DistanceSquared(lastWorldPos.Value, curWorldPos) > 0.25f)
        {
            var mid = (lastWorldPos.Value + curWorldPos) * 0.5f;
            if (TryFindAnchoredTeleportStairAtWorldPos(projXform.MapID, mid, out stairEnt, out stairXform))
                return true;
        }

        stairEnt = default;
        stairXform = default!;
        return false;
    }

    private bool TryFindAnchoredTeleportStairAtWorldPos(
        MapId mapId,
        Vector2 worldPos,
        out Entity<ZStairComponent> stairEnt,
        out TransformComponent stairXform)
    {
        stairEnt = default;
        stairXform = default!;

        if (!_map.TryFindGridAt(mapId, worldPos, out var gridUid, out var grid))
            return false;

        var tile = _map.WorldToTile(gridUid, grid, worldPos);
        var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, tile);
        while (anchored.MoveNext(out var candidate))
        {
            if (!_stairQuery.TryComp(candidate.Value, out var stair) || !stair.IsTeleportTile)
                continue;

            if (!_xformQuery.TryComp(candidate.Value, out var xform) || !xform.Anchored)
                continue;

            stairEnt = (candidate.Value, stair);
            stairXform = xform;
            return true;
        }

        return false;
    }
}
