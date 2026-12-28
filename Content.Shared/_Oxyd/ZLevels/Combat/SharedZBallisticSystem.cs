using System.Numerics;
using Content.Shared._Oxyd.Limbs;
using Content.Shared._Oxyd.OxydGunSystem;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Ladders;
using Content.Shared._Oxyd.ZLevels.Stairs;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Maps;
using Content.Shared.Projectiles;
using Content.Shared.Standing;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Network;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Events;
using Robust.Shared.Physics.Systems;

namespace Content.Shared._Oxyd.ZLevels.Combat;

public enum ZCrossingOutcome : byte
{
    None,
    Transitioned,
    HitSolidHull,
}

public readonly record struct ZCrossingResult(
    ZCrossingOutcome Outcome,
    Vector2 CrossWorldPos,
    MapId NewMapId,
    int BoundaryDeckDepth,
    EntityUid HullGridUid,
    Vector2i HullTileIndices,
    bool GoingUp);

/// <summary>
/// Describes a single deck-level horizontal segment of a linear 3D multi-Z trajectory,
/// including the exact horizontal distance and world position where the trajectory crosses
/// (or attempts to cross) into the next Z-level.
/// </summary>
public readonly record struct ZTrajectorySegment(
    float StartDist,
    float EndDist,
    Vector2 StartWorldPos,
    Vector2 EndWorldPos,
    MapId MapId,
    int Depth,
    bool CrossesBoundary,
    bool GoingUp,
    Vector2 CrossWorldPos);

/// <summary>
/// Callback invoked for each deck-level segment during <see cref="SharedZBallisticSystem.TryTraceMultiZPath"/>.
/// Returning false stops the trace immediately.
/// </summary>
public delegate bool MultiZSegmentVisitor(in ZTrajectorySegment segment);

/// <summary>
/// Unified distance-parameterized 3D ballistic trajectory, UI-free automatic dynamic Z-level aiming,
/// cover &amp; standing/prone Z-checks, and deck floor/ceiling boundary crossing system.
/// </summary>
public sealed partial class SharedZBallisticSystem : EntitySystem
{
    [Dependency] private INetManager _net = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedPhysicsSystem _physics = default!;
    [Dependency] private StandingStateSystem _standing = default!;
    [Dependency] private TurfSystem _turf = default!;
    [Dependency] private SharedZLevelsSystem _zLevels = default!;
    [Dependency] private SharedZStairSystem _stairs = default!;

    private EntityQuery<ZHeightBoundsComponent> _boundsQuery;
    private EntityQuery<StandingStateComponent> _standingQuery;
    private EntityQuery<ZPhysicsComponent> _zPhysQuery;
    private EntityQuery<OxydProjectileComponent> _oxydProjQuery;
    private EntityQuery<ProjectileComponent> _vanillaProjQuery;
    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<TransformComponent> _xformQuery;
    private EntityQuery<PhysicsComponent> _physQuery;
    private EntityQuery<ZLadderComponent> _ladderQuery;

    public const float StandingMuzzleLocalZ = 0.52f;
    public const float ProneMuzzleLocalZ = 0.12f;
    public const float DefaultShipMountLocalZ = 0.50f;
    public const float ProneAimLocalZ = 0.12f;

    public const float DefaultStandingMobZMin = 0.00f;
    public const float DefaultStandingMobZMax = 0.76f;
    public const float DefaultProneMobZMin = 0.00f;
    public const float DefaultProneMobZMax = 0.22f;

    public const float DefaultZTolerance = 0.02f;
    public const float LimbBandMatchTolerance = 0.08f;
    public const float MinAimHorizontalDistance = 0.25f;

    public const float LadderUpEntryLocalZ = 0.02f;
    public const float LadderDownEntryLocalZ = 0.98f;
    public const float LadderMinUpZSlope = 0.52f;
    public const float LadderMinDownZSlope = LadderDownEntryLocalZ / SharedZLadderSystem.LadderShootRadius;

    private const int MaxAutoDescendDecks = 4;
    private const float ClickedTileMobLookupRadius = 0.48f;
    private const float AimedEntityMaxProximity = 0.85f;

    public override void Initialize()
    {
        base.Initialize();

        _boundsQuery = GetEntityQuery<ZHeightBoundsComponent>();
        _standingQuery = GetEntityQuery<StandingStateComponent>();
        _zPhysQuery = GetEntityQuery<ZPhysicsComponent>();
        _oxydProjQuery = GetEntityQuery<OxydProjectileComponent>();
        _vanillaProjQuery = GetEntityQuery<ProjectileComponent>();
        _gridQuery = GetEntityQuery<MapGridComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
        _physQuery = GetEntityQuery<PhysicsComponent>();
        _ladderQuery = GetEntityQuery<ZLadderComponent>();
    }

    /// <summary>
    /// Box2D narrow-phase Z-height filter for Oxyd 3D projectiles.
    /// Safe during client <c>ApplyingState</c> because it only sets <c>args.Cancelled</c> without destroying contacts.
    /// </summary>
    [SubscribeLocalEvent]
    private void OnOxydProjectilePreventCollide(Entity<OxydProjectileComponent> ent, ref PreventCollideEvent args)
    {
        if (!ent.Comp.HasZTrajectory)
            return;

        var other = args.OtherEntity;
        if (other == ent.Comp.shotBy || ent.Comp.ignoring.Contains(other))
            return;

        var bulletPos = _transform.GetWorldPosition(ent.Owner);
        var dist = Vector2.Distance(ent.Comp.OriginWorldPos, bulletPos);
        var bulletZ = EvaluateProjectileZ(ent.Comp, dist);

        if (!DoesProjectileZIntersectEntity(bulletZ, other, out _))
            args.Cancelled = true;
    }

    /// <summary>
    /// Ensures non-Oxyd vanilla projectiles (assumed standing chest height 0.52) do not falsely snag
    /// on low cover entities like upright tables (0.26..0.36) or flipped tables (0.00..0.46).
    /// Subscribed on <see cref="ZHeightBoundsComponent"/> to avoid duplicating <c>SharedProjectileSystem</c>'s
    /// subscription on <c>ProjectileComponent</c>.
    /// </summary>
    [SubscribeLocalEvent]
    private void OnCoverPreventVanillaProjectileCollide(Entity<ZHeightBoundsComponent> ent, ref PreventCollideEvent args)
    {
        if (!ent.Comp.BlocksProjectiles)
            return;

        if (!_vanillaProjQuery.HasComp(args.OtherEntity) || _oxydProjQuery.HasComp(args.OtherEntity))
            return;

        var localZ = StandingMuzzleLocalZ;
        var isProne = _standingQuery.TryComp(ent.Owner, out var standing) && !standing.Standing;
        var zMax = isProne ? (ent.Comp.ProneZMax ?? DefaultProneMobZMax) : ent.Comp.ZMax;

        if (localZ < ent.Comp.ZMin - DefaultZTolerance || localZ > zMax + DefaultZTolerance)
            args.Cancelled = true;
    }

    /// <summary>
    /// Returns the standing target local Z-height for a single <see cref="OxydLimb"/>.
    /// </summary>
    public static float GetLimbAimLocalZ(OxydLimb limb)
    {
        return limb switch
        {
            OxydLimb.Head or OxydLimb.Eyes => 0.68f,
            OxydLimb.Mouth => 0.62f,
            OxydLimb.Chest or OxydLimb.LeftArm or OxydLimb.RightArm => 0.52f,
            OxydLimb.Groin => 0.34f,
            OxydLimb.LeftLeg or OxydLimb.RightLeg => 0.18f,
            _ => StandingMuzzleLocalZ,
        };
    }

    /// <summary>
    /// Returns the continuous standing Z-band <c>[min, max]</c> for a single <see cref="OxydLimb"/>.
    /// </summary>
    public static (float Min, float Max) GetStandingLimbBand(OxydLimb limb)
    {
        return limb switch
        {
            OxydLimb.Head or OxydLimb.Eyes => (0.60f, 0.76f),
            OxydLimb.Mouth => (0.58f, 0.65f),
            OxydLimb.Chest or OxydLimb.LeftArm or OxydLimb.RightArm => (0.38f, 0.58f),
            OxydLimb.Groin => (0.28f, 0.40f),
            OxydLimb.LeftLeg or OxydLimb.RightLeg => (0.00f, 0.30f),
            _ => (0.38f, 0.58f),
        };
    }

    /// <summary>
    /// Resolves the authoritative impact limb for a projectile striking a mob at <paramref name="bulletLocalZ"/>.
    /// Prone targets have their entire body shifted flat onto <c>[0.00, 0.22]</c> so they ALWAYS receive the
    /// shooter's selected <paramref name="requestedLimb"/> rather than being forced to Legs.
    /// </summary>
    public static OxydLimb ResolveImpactLimb(OxydLimb requestedLimb, float bulletLocalZ, bool targetIsProne)
    {
        if (!requestedLimb.IsSingleLimb())
            requestedLimb = OxydLimb.Chest;

        if (targetIsProne)
            return requestedLimb;

        var (bandMin, bandMax) = GetStandingLimbBand(requestedLimb);
        if (bulletLocalZ >= bandMin - LimbBandMatchTolerance && bulletLocalZ <= bandMax + LimbBandMatchTolerance)
            return requestedLimb;

        if (bulletLocalZ >= 0.59f)
            return OxydLimb.Head;
        if (bulletLocalZ >= 0.37f)
            return OxydLimb.Chest;
        if (bulletLocalZ >= 0.27f)
            return OxydLimb.Groin;

        return OxydLimb.LeftLeg;
    }

    /// <summary>
    /// Evaluates the projectile's continuous world Z coordinate at horizontal travel distance <paramref name="horizontalDistance"/>.
    /// </summary>
    public static float EvaluateProjectileZ(OxydProjectileComponent comp, float horizontalDistance)
    {
        return comp.OriginZ + comp.ZDeltaPerMeter * MathF.Max(0f, horizontalDistance);
    }

    /// <summary>
    /// Returns the local Z-offset (<c>[0, 1)</c>) within the integer deck containing <paramref name="worldZ"/>.
    /// </summary>
    public static float GetLocalZ(float worldZ)
    {
        return worldZ - MathF.Floor(worldZ);
    }

    /// <summary>
    /// Resolves the shooter's continuous world muzzle Z coordinate (standing arms 0.52, prone 0.12, plus ramp elevation).
    /// </summary>
    public float GetShooterMuzzleWorldZ(EntityUid shooter, MapId originMapId)
    {
        var deckDepth = _zLevels.GetDepth(originMapId);
        var localZ = _standingQuery.TryComp(shooter, out var standing) && !standing.Standing
            ? ProneMuzzleLocalZ
            : StandingMuzzleLocalZ;

        if (_zPhysQuery.TryComp(shooter, out var zPhys) && zPhys.LocalPosition > 0.001f)
            localZ += zPhys.LocalPosition;

        return deckDepth + localZ;
    }

    /// <summary>
    /// Computes the continuous world Z interval <c>[worldZMin, worldZMax]</c> for any entity (cover, wall, standing or prone mob).
    /// </summary>
    public bool TryGetWorldZBounds(EntityUid uid, out float worldZMin, out float worldZMax, out bool isProne)
    {
        worldZMin = 0f;
        worldZMax = 1f;
        isProne = false;

        if (TerminatingOrDeleted(uid) || !_xformQuery.TryComp(uid, out var xform) || xform.MapID == MapId.Nullspace)
            return false;

        var depth = _zLevels.GetDepth(xform.MapID);
        var zOffset = _zPhysQuery.TryComp(uid, out var zPhys) ? zPhys.LocalPosition : 0f;

        var hasStanding = _standingQuery.TryComp(uid, out var standing);
        isProne = hasStanding && !standing!.Standing;

        float localMin;
        float localMax;

        if (_boundsQuery.TryComp(uid, out var bounds))
        {
            if (!bounds.BlocksProjectiles)
                return false;

            localMin = bounds.ZMin;
            localMax = isProne ? (bounds.ProneZMax ?? DefaultProneMobZMax) : bounds.ZMax;
        }
        else if (hasStanding)
        {
            localMin = isProne ? DefaultProneMobZMin : DefaultStandingMobZMin;
            localMax = isProne ? DefaultProneMobZMax : DefaultStandingMobZMax;
        }
        else
        {
            localMin = 0.0f;
            localMax = 1.0f;
        }

        worldZMin = depth + zOffset + localMin;
        worldZMax = depth + zOffset + localMax;
        return true;
    }

    /// <summary>
    /// Returns true if a bullet at continuous <paramref name="bulletWorldZ"/> intersects <paramref name="target"/>'s vertical Z-bounds.
    /// </summary>
    public bool DoesProjectileZIntersectEntity(
        float bulletWorldZ,
        EntityUid target,
        out bool targetIsProne,
        float zTolerance = DefaultZTolerance)
    {
        targetIsProne = false;
        if (_boundsQuery.TryComp(target, out var bounds) && !bounds.BlocksProjectiles)
            return false;

        if (!TryGetWorldZBounds(target, out var zMin, out var zMax, out targetIsProne))
            return true;

        return bulletWorldZ >= zMin - zTolerance && bulletWorldZ <= zMax + zTolerance;
    }

    /// <summary>
    /// UI-free automatic dynamic Z-level resolution for handheld guns:
    /// <list type="bullet">
    /// <item>Resolves cross-Z target deck automatically when clicking through open downward cutouts or upward stair portals.</item>
    /// <item>Snaps to ground level (0.12) automatically when clicking directly on a prone mob OR on a tile containing ONLY prone mob(s).</item>
    /// <item>Otherwise defaults to the shooter's selected <see cref="OxydLimb"/> height at the clicked tile (including empty tiles and clicking behind intermediate tiles/mobs).</item>
    /// </list>
    /// </summary>
    public void ResolveDynamicAimZ(
        EntityUid shooter,
        MapCoordinates firingPos,
        MapCoordinates clickedPos,
        OxydLimb targetLimb,
        EntityUid? aimedEntity,
        out float originZ,
        out float targetZ,
        out float zDeltaPerMeter,
        out MapCoordinates resolvedAimPos)
    {
        originZ = GetShooterMuzzleWorldZ(shooter, firingPos.MapId);
        resolvedAimPos = ResolveAutomaticTargetDeck(shooter, firingPos, clickedPos);

        var targetDepth = _zLevels.GetDepth(resolvedAimPos.MapId);
        var targetLocalZ = ResolveAutomaticTargetLocalZ(shooter, resolvedAimPos, targetLimb, aimedEntity);
        targetZ = targetDepth + targetLocalZ;

        var horizDist = MathF.Max(Vector2.Distance(firingPos.Position, resolvedAimPos.Position), MinAimHorizontalDistance);

        // Cross-Z ladder shot: bullets emerge from the narrow ladder hatch at a steep vertical angle.
        // Enforcing the hatch's minimum vertical slope lets shots hit targets inside the 3x3 ring
        // while bullets fired past the 3x3 rise into the ceiling/roof (going up) or strike the floor (going down).
        if (_xformQuery.TryComp(shooter, out var shooterXform) &&
            shooterXform.MapID != MapId.Nullspace &&
            shooterXform.MapID != firingPos.MapId &&
            _zLevels.IsSameZNetwork(shooterXform.MapID, firingPos.MapId, out var shooterDepth, out var firingDepth))
        {
            var deltaZ = firingDepth - shooterDepth;
            if (deltaZ == 1)
            {
                originZ = firingDepth + LadderUpEntryLocalZ;
                var rawSlope = (targetZ - originZ) / horizDist;
                zDeltaPerMeter = MathF.Max(rawSlope, LadderMinUpZSlope);
                return;
            }

            if (deltaZ == -1)
            {
                originZ = firingDepth + LadderDownEntryLocalZ;
                var rawSlope = (targetZ - originZ) / horizDist;
                zDeltaPerMeter = MathF.Min(rawSlope, -LadderMinDownZSlope);
                return;
            }
        }

        // Cross-Z stair shot: when aiming at an adjacent deck through a staircase, keep the bullet's
        // trajectory level on the shooter's deck so it travels cleanly into the stair without striking
        // the hallway ceiling/floor; stair teleportation re-anchors it onto the destination deck at targetLocalZ.
        if (resolvedAimPos.MapId != firingPos.MapId)
        {
            var sourceDepth = _zLevels.GetDepth(firingPos.MapId);
            if (Math.Abs(targetDepth - sourceDepth) == 1)
            {
                var aimVec = resolvedAimPos.Position - firingPos.Position;
                var aimLen = aimVec.Length();
                if (aimLen > 1e-4f &&
                    _stairs.TryFindTeleportStairAlongSegment(
                        firingPos.MapId,
                        firingPos.Position,
                        resolvedAimPos.Position,
                        aimVec / aimLen,
                        ignoreStair: null,
                        out _,
                        out _,
                        out _,
                        out var pairedXform,
                        out _,
                        out _) &&
                    pairedXform.MapID == resolvedAimPos.MapId)
                {
                    zDeltaPerMeter = ((sourceDepth + targetLocalZ) - originZ) / horizDist;
                    return;
                }
            }
        }

        zDeltaPerMeter = (targetZ - originZ) / horizDist;
    }

    /// <summary>
    /// Resolves automatic target deck descent when clicking over an open floor cutout with no target on the shooter's deck.
    /// </summary>
    private MapCoordinates ResolveAutomaticTargetDeck(EntityUid shooter, MapCoordinates firingPos, MapCoordinates clickedPos)
    {
        if (clickedPos.MapId == MapId.Nullspace)
            return firingPos;

        // Explicit cross-Z target already resolved (e.g. upward stair portal or ship weapon screen)
        if (clickedPos.MapId != firingPos.MapId)
            return clickedPos;

        if (!_zLevels.TryGetZMap(clickedPos.MapId, out var zMap) || zMap.Comp.MapBelow == null)
            return clickedPos;

        // If the clicked spot on the shooter's own deck has solid floor OR an entity to shoot, stay on shooter's deck!
        if (!IsWorldPosOpenDownward(clickedPos.MapId, clickedPos.Position) ||
            HasAnyTargetableMobAt(clickedPos.MapId, clickedPos.Position, shooter))
        {
            return clickedPos;
        }

        // Descend through stacked openings to find the first visible lower deck with a target or solid floor
        var probeMapUid = zMap.Owner;
        for (var step = 1; step <= MaxAutoDescendDecks; step++)
        {
            if (!_zLevels.TryGetMapOffset(probeMapUid, -1, out var lowerMapUid) ||
                !TryComp<MapComponent>(lowerMapUid, out var lowerMapComp))
            {
                break;
            }

            var lowerMapId = lowerMapComp.MapId;
            if (HasAnyTargetableMobAt(lowerMapId, clickedPos.Position, shooter) ||
                !IsWorldPosOpenDownward(lowerMapId, clickedPos.Position))
            {
                return new MapCoordinates(clickedPos.Position, lowerMapId);
            }

            probeMapUid = lowerMapUid;
        }

        return clickedPos;
    }

    private float ResolveAutomaticTargetLocalZ(
        EntityUid shooter,
        MapCoordinates resolvedAimPos,
        OxydLimb targetLimb,
        EntityUid? aimedEntity)
    {
        // Rule 1a: Direct click on a lying-down / prone mob at the clicked position -> ground level 0.12
        if (aimedEntity is { Valid: true } direct &&
            direct != shooter &&
            !TerminatingOrDeleted(direct) &&
            _standingQuery.TryComp(direct, out var directStanding) &&
            !directStanding.Standing &&
            _xformQuery.TryComp(direct, out var directXform) &&
            directXform.MapID == resolvedAimPos.MapId &&
            Vector2.Distance(_transform.GetWorldPosition(directXform), resolvedAimPos.Position) <= AimedEntityMaxProximity)
        {
            return ProneAimLocalZ;
        }

        // Rule 1b: Clicked tile contains >= 1 lying-down mob and ZERO standing mobs -> ground level 0.12
        var hasProne = false;
        var hasStanding = false;

        var tileBounds = GetClickedTileWorldBounds(resolvedAimPos);
        foreach (var candidate in _lookup.GetEntitiesIntersecting(resolvedAimPos.MapId, tileBounds, LookupFlags.Dynamic))
        {
            if (candidate == shooter || TerminatingOrDeleted(candidate))
                continue;

            if (!_standingQuery.TryComp(candidate, out var standing))
                continue;

            if (standing.Standing)
                hasStanding = true;
            else
                hasProne = true;
        }

        if (hasProne && !hasStanding)
            return ProneAimLocalZ;

        // Rule 2: Empty tiles, standing mobs, mixed standing+prone tiles, or clicking behind a tile ->
        // default to the shooter's selected OxydLimb height!
        return GetLimbAimLocalZ(targetLimb);
    }

    private Box2 GetClickedTileWorldBounds(MapCoordinates pos)
    {
        if (_map.TryFindGridAt(pos.MapId, pos.Position, out var gridUid, out var grid))
        {
            var tileIdx = _map.WorldToTile(gridUid, grid, pos.Position);
            var tileCenterWorld = _map.GridTileToWorldPos(gridUid, grid, tileIdx);
            var half = grid.TileSize * 0.48f;
            return new Box2(tileCenterWorld - new Vector2(half), tileCenterWorld + new Vector2(half));
        }

        return new Box2(
            pos.Position - new Vector2(ClickedTileMobLookupRadius),
            pos.Position + new Vector2(ClickedTileMobLookupRadius));
    }

    private bool HasAnyTargetableMobAt(MapId mapId, Vector2 worldPos, EntityUid shooter)
    {
        var box = new Box2(
            worldPos - new Vector2(ClickedTileMobLookupRadius),
            worldPos + new Vector2(ClickedTileMobLookupRadius));
        foreach (var ent in _lookup.GetEntitiesIntersecting(mapId, box, LookupFlags.Dynamic))
        {
            if (ent == shooter || TerminatingOrDeleted(ent))
                continue;

            if (_standingQuery.HasComp(ent))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Returns true if the floor at <paramref name="worldPos"/> on <paramref name="mapId"/> is open downward
    /// (off-grid space or an open floor tile such as OpenSpace/StairwellOpen).
    /// </summary>
    public bool IsWorldPosOpenDownward(MapId mapId, Vector2 worldPos)
    {
        if (!_map.TryFindGridAt(mapId, worldPos, out var gridUid, out var grid))
            return true;

        var tileIdx = _map.WorldToTile(gridUid, grid, worldPos);
        if (!_map.TryGetTileRef(gridUid, grid, tileIdx, out var tileRef))
            return true;

        return _turf.IsTileOpenFloorZ(tileRef.Tile);
    }

    /// <summary>
    /// Checks whether a horizontal crossing point <paramref name="worldPos"/> crossing integer Z plane
    /// from <paramref name="fromMapId"/> (depth <paramref name="fromDepth"/>) toward <paramref name="goingUp"/>
    /// passes through open space or strikes a solid deck floor/ceiling hull.
    /// </summary>
    public bool IsDeckBoundaryOpen(
        MapId fromMapId,
        int fromDepth,
        Vector2 worldPos,
        bool goingUp,
        out MapId destMapId,
        out EntityUid blockingGridUid,
        out Vector2i blockingTileIdx)
    {
        destMapId = MapId.Nullspace;
        blockingGridUid = EntityUid.Invalid;
        blockingTileIdx = default;

        var deltaZ = goingUp ? 1 : -1;
        MapComponent? destMapComp = null;
        var hasDestMap = _map.TryGetMap(fromMapId, out var fromMapUid) &&
                         _zLevels.TryGetMapOffset(fromMapUid.Value, deltaZ, out var destMapUid) &&
                         TryComp(destMapUid, out destMapComp);
        if (hasDestMap && destMapComp != null)
            destMapId = destMapComp.MapId;

        if (!goingUp)
        {
            // Going DOWN from deck d -> d - 1: check deck d's floor (or linked downward ladder hatch)!
            if (_map.TryFindGridAt(fromMapId, worldPos, out var gridUid, out var grid))
            {
                var tileIdx = _map.WorldToTile(gridUid, grid, worldPos);
                if (HasLinkedLadderOnTile(gridUid, grid, tileIdx, goingUp: false))
                    return hasDestMap;

                if (_map.TryGetTileRef(gridUid, grid, tileIdx, out var tileRef) &&
                    !_turf.IsTileOpenFloorZ(tileRef.Tile))
                {
                    blockingGridUid = gridUid;
                    blockingTileIdx = tileIdx;
                    return false;
                }
            }

            return hasDestMap;
        }
        else
        {
            // Going UP from deck d -> d + 1:
            // Roofs/ceilings are strictly solid floor tiles on deck d + 1 (except linked upward ladder hatches).
            if (hasDestMap)
            {
                if (_map.TryFindGridAt(fromMapId, worldPos, out var srcGridUid, out var srcGrid))
                {
                    var srcTileIdx = _map.WorldToTile(srcGridUid, srcGrid, worldPos);
                    if (HasLinkedLadderOnTile(srcGridUid, srcGrid, srcTileIdx, goingUp: true))
                        return true;
                }

                if (_map.TryFindGridAt(destMapId, worldPos, out var upperGridUid, out var upperGrid))
                {
                    var upperTileIdx = _map.WorldToTile(upperGridUid, upperGrid, worldPos);
                    if (_map.TryGetTileRef(upperGridUid, upperGrid, upperTileIdx, out var upperTileRef) &&
                        !_turf.IsTileOpenFloorZ(upperTileRef.Tile))
                    {
                        blockingGridUid = upperGridUid;
                        blockingTileIdx = upperTileIdx;
                        return false;
                    }
                }

                return true;
            }

            // No deck above -> open sky with no roof; projectile escapes upward cleanly without hull impact.
            return false;
        }
    }

    private bool HasLinkedLadderOnTile(EntityUid gridUid, MapGridComponent grid, Vector2i tileIdx, bool goingUp)
    {
        var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, tileIdx);
        while (anchored.MoveNext(out var uid))
        {
            if (!_ladderQuery.TryComp(uid.Value, out var ladder))
                continue;

            if (goingUp && ladder.CanClimbUp && ladder.LinkedUp != null && !TerminatingOrDeleted(ladder.LinkedUp.Value))
                return true;

            if (!goingUp && ladder.CanClimbDown && ladder.LinkedDown != null && !TerminatingOrDeleted(ladder.LinkedDown.Value))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Computes the exact horizontal distance along a linear 3D trajectory (<c>z(s) = originZ + zDeltaPerMeter * s</c>)
    /// at which the trajectory next intersects an integer Z-level floor/ceiling plane within
    /// <c>(currentDist, maxDist - boundaryMargin)</c>.
    /// </summary>
    public static bool TryGetNextZBoundaryDistance(
        float originZ,
        float zDeltaPerMeter,
        float currentDist,
        float maxDist,
        out float crossingDist,
        out bool goingUp,
        out float boundaryPlaneZ,
        float boundaryMargin = 0.05f)
    {
        crossingDist = maxDist;
        goingUp = false;
        boundaryPlaneZ = 0f;

        if (MathF.Abs(zDeltaPerMeter) <= 1e-5f)
            return false;

        goingUp = zDeltaPerMeter > 0f;
        var zNow = originZ + zDeltaPerMeter * currentDist;
        var nextPlane = goingUp ? MathF.Floor(zNow) + 1f : MathF.Floor(zNow);
        if (!goingUp && MathF.Abs(zNow - nextPlane) < 1e-4f)
            nextPlane -= 1f;

        var sBoundary = (nextPlane - originZ) / zDeltaPerMeter;
        if (sBoundary > currentDist + 1e-4f && sBoundary < maxDist - boundaryMargin)
        {
            crossingDist = sBoundary;
            boundaryPlaneZ = nextPlane;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Precomputes all deck-level trajectory segments and exact Z-move crossing positions along a 3D ray
    /// starting at <paramref name="originPos"/> on <paramref name="startMapId"/>.
    /// Returns true if all encountered Z-level crossings pass through open deck boundaries, or false if a
    /// solid floor/ceiling hull blocks a crossing (segments up to the blocked boundary are still populated).
    /// </summary>
    public bool ComputeZTrajectorySegments(
        MapId startMapId,
        Vector2 originPos,
        Vector2 dir,
        float totalDist,
        float originZ,
        float zDeltaPerMeter,
        bool hasZTrajectory,
        List<ZTrajectorySegment> segments,
        int maxSlices = 12,
        float endTolerance = 0.05f)
    {
        segments.Clear();
        return TryTraceMultiZPath(
            startMapId,
            originPos,
            dir,
            totalDist,
            originZ,
            zDeltaPerMeter,
            hasZTrajectory,
            (in ZTrajectorySegment seg) =>
            {
                segments.Add(seg);
                return true;
            },
            maxSlices,
            endTolerance);
    }

    /// <summary>
    /// Generic multi-Z path tracer usable across ballistics, lasers, sensors, throwing, and 3D LOS checks.
    /// Splits a linear 3D trajectory into per-deck horizontal segments at every integer Z floor/ceiling crossing,
    /// invokes <paramref name="visitor"/> on each segment, and verifies each deck crossing via
    /// <see cref="IsDeckBoundaryOpen"/> before advancing onto the adjacent Z-map.
    /// </summary>
    public bool TryTraceMultiZPath(
        MapId startMapId,
        Vector2 originPos,
        Vector2 dir,
        float totalDist,
        float originZ,
        float zDeltaPerMeter,
        bool hasZTrajectory,
        MultiZSegmentVisitor visitor,
        int maxSlices = 12,
        float endTolerance = 0.05f)
    {
        var curMapId = startMapId;
        var curDepth = _zLevels.GetDepth(curMapId);
        var sCur = 0f;

        for (var slice = 0; slice < maxSlices && sCur < totalDist - endTolerance; slice++)
        {
            var sEnd = totalDist;
            var goingUp = false;
            var crossesBoundary = hasZTrajectory &&
                                  TryGetNextZBoundaryDistance(
                                      originZ,
                                      zDeltaPerMeter,
                                      sCur,
                                      totalDist,
                                      out sEnd,
                                      out goingUp,
                                      out _,
                                      endTolerance);

            if (!crossesBoundary)
                sEnd = totalDist;

            var segStart = originPos + dir * sCur;
            var segEnd = originPos + dir * sEnd;
            var segment = new ZTrajectorySegment(
                sCur,
                sEnd,
                segStart,
                segEnd,
                curMapId,
                curDepth,
                crossesBoundary,
                goingUp,
                segEnd);

            if (!visitor(in segment))
                return false;

            sCur = sEnd;
            if (!crossesBoundary)
                break;

            if (!IsDeckBoundaryOpen(curMapId, curDepth, segEnd, goingUp, out var nextMapId, out _, out _))
                return false;

            curMapId = nextMapId;
            curDepth = _zLevels.GetDepth(curMapId);
        }

        return true;
    }

    /// <summary>
    /// Post-physics update for an active 3D projectile: advances distance &amp; Z coordinate and handles
    /// integer floor/ceiling crossings (reparenting across open tiles or stopping on solid deck hull).
    /// Must NEVER be invoked from inside <c>StartCollideEvent</c> during <c>ApplyingState</c>.
    /// </summary>
    public ZCrossingResult StepProjectileZAndDeckCrossing(
        Entity<OxydProjectileComponent> projectile,
        Vector2 prevWorldPos,
        Vector2 curWorldPos,
        MapId curMapId)
    {
        var comp = projectile.Comp;
        if (!comp.HasZTrajectory)
            return new ZCrossingResult(ZCrossingOutcome.None, curWorldPos, curMapId, _zLevels.GetDepth(curMapId), EntityUid.Invalid, default, false);

        var prevDist = comp.DistanceTraveled;
        var stepDist = Vector2.Distance(prevWorldPos, curWorldPos);
        var newDist = prevDist + stepDist;

        var prevZ = EvaluateProjectileZ(comp, prevDist);
        var newZ = EvaluateProjectileZ(comp, newDist);

        comp.DistanceTraveled = newDist;
        comp.CurrentZ = newZ;

        var prevFloor = (int) MathF.Floor(prevZ);
        var newFloor = (int) MathF.Floor(newZ);

        if (prevFloor == newFloor || MathF.Abs(newZ - prevZ) < 1e-6f)
            return new ZCrossingResult(ZCrossingOutcome.None, curWorldPos, curMapId, prevFloor, EntityUid.Invalid, default, false);

        var goingUp = newZ > prevZ;
        var boundaryZ = goingUp ? prevFloor + 1f : (float) prevFloor;
        var frac = Math.Clamp((boundaryZ - prevZ) / (newZ - prevZ), 0f, 1f);
        var crossPos = Vector2.Lerp(prevWorldPos, curWorldPos, frac);

        if (IsDeckBoundaryOpen(curMapId, prevFloor, crossPos, goingUp, out var destMapId, out var hullGridUid, out var hullTileIdx))
        {
            // Open floor/ceiling cutout -> transition projectile cleanly to destination Z-map preserving velocity!
            var savedVel = _physQuery.TryComp(projectile.Owner, out var body) ? body.LinearVelocity : comp.initialMovement;
            _transform.SetMapCoordinates(projectile.Owner, new MapCoordinates(crossPos, destMapId));
            if (body != null)
                _physics.SetLinearVelocity(projectile.Owner, savedVel, body: body);

            return new ZCrossingResult(ZCrossingOutcome.Transitioned, crossPos, destMapId, goingUp ? prevFloor + 1 : prevFloor - 1, EntityUid.Invalid, default, goingUp);
        }

        // Solid floor or ceiling hull struck -> raise extension hook event and stop projectile!
        var boundaryDeck = goingUp ? prevFloor + 1 : prevFloor;
        if (_net.IsServer && hullGridUid.IsValid())
        {
            var hullEv = new ZDeckHullImpactEvent(
                projectile.Owner,
                hullGridUid,
                hullTileIdx,
                crossPos,
                boundaryDeck,
                goingUp);
            RaiseLocalEvent(hullGridUid, ref hullEv, broadcast: true);
        }

        return new ZCrossingResult(ZCrossingOutcome.HitSolidHull, crossPos, curMapId, boundaryDeck, hullGridUid, hullTileIdx, goingUp);
    }
}
