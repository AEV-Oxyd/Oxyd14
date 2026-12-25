using System.Numerics;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared.Gravity;
using Content.Shared.Maps;
using Content.Shared.Movement.Components;
using Robust.Shared.Containers;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Network;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Timing;

namespace Content.Shared._Oxyd.ZLevels.Systems;

/// <summary>
/// Active-component vertical physics simulation for entities with <see cref="ZPhysicsComponent"/>.
/// Handles gravity falling through open floor cutouts, sticky high-ground ramps/stairs,
/// and ship-velocity-preserving cross-deck map transitions.
/// Strictly follows the Active Component pattern and physics UpdateIsTouching safety rules.
/// </summary>
public sealed partial class SharedZPhysicsSystem : EntitySystem
{
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private INetManager _net = default!;
    [Dependency] private SharedZLevelsSystem _zLevels = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedPhysicsSystem _physics = default!;
    [Dependency] private SharedContainerSystem _containers = default!;
    [Dependency] private SharedGravitySystem _gravity = default!;
    [Dependency] private TurfSystem _turf = default!;

    private EntityQuery<ZPhysicsComponent> _zPhysQuery;
    private EntityQuery<ActiveZPhysicsComponent> _activeQuery;
    private EntityQuery<ZLevelHighGroundComponent> _highGroundQuery;
    private EntityQuery<PhysicsComponent> _physicsQuery;
    private EntityQuery<GravityComponent> _gravityQuery;
    private EntityQuery<GravityAffectedComponent> _gravityAffectedQuery;
    private EntityQuery<MovementIgnoreGravityComponent> _ignoreGravityQuery;
    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<TransformComponent> _xformQuery;

    /// <summary>
    /// Gravity acceleration in Z-levels per second squared (~9.8 m/s^2 / 2.5 m per deck ≈ 3.92).
    /// </summary>
    public const float GravityAccelDecksPerSecSq = 3.92f;

    /// <summary>
    /// Terminal falling speed in Z-levels per second.
    /// </summary>
    public const float TerminalVelocityDecksPerSec = 10.0f;

    /// <summary>
    /// Height above cached ground beyond which BodyStatus transitions to InAir.
    /// </summary>
    public const float AirborneHeightThreshold = 0.08f;

    /// <summary>
    /// Minimum downward impact speed (decks/s) to raise <see cref="ZLevelFallImpactEvent"/>.
    /// </summary>
    public const float FallImpactSpeedThreshold = 2.0f;

    private const float SettlePositionEpsilon = 0.004f;
    private const float SettleVelocityEpsilon = 0.01f;
    private const float RampAscentThreshold = 0.85f;
    private const float RampTopOvershootThreshold = 0.70f;

    private readonly List<EntityUid> _toDeactivate = new();

    public override void Initialize()
    {
        base.Initialize();

        _zPhysQuery = GetEntityQuery<ZPhysicsComponent>();
        _activeQuery = GetEntityQuery<ActiveZPhysicsComponent>();
        _highGroundQuery = GetEntityQuery<ZLevelHighGroundComponent>();
        _physicsQuery = GetEntityQuery<PhysicsComponent>();
        _gravityQuery = GetEntityQuery<GravityComponent>();
        _gravityAffectedQuery = GetEntityQuery<GravityAffectedComponent>();
        _ignoreGravityQuery = GetEntityQuery<MovementIgnoreGravityComponent>();
        _gridQuery = GetEntityQuery<MapGridComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
    }

    [SubscribeLocalEvent]
    private void OnMove(Entity<ZPhysicsComponent> ent, ref MoveEvent args)
    {
        // Never mutate physics or components while applying client state snapshots
        if (_timing.ApplyingState)
            return;

        var xform = args.Component;
        if (xform.Anchored || _containers.IsEntityInContainer(ent.Owner) || _ignoreGravityQuery.HasComp(ent.Owner))
            return;

        // Already active: Update() handles continuous ground sampling
        if (_activeQuery.HasComp(ent.Owner))
            return;

        if (xform.MapUid is not { } mapUid || !_zLevels.TryGetZNetwork(mapUid, out _))
            return;

        // Fast check: if entity stayed on the exact same non-high-ground solid tile, stay asleep!
        if (xform.GridUid is { } gridUid && _gridQuery.TryComp(gridUid, out var grid))
        {
            var tileIndices = _map.LocalToTile(gridUid, grid, xform.Coordinates);
            if (gridUid == ent.Comp.LastGridUid &&
                tileIndices == ent.Comp.LastTileIndices &&
                !ent.Comp.CachedStickyGround &&
                ent.Comp.LocalPosition <= SettlePositionEpsilon)
            {
                return;
            }

            ent.Comp.LastGridUid = gridUid;
            ent.Comp.LastTileIndices = tileIndices;

            // Wake only if tile is open downward, has high ground, or entity is elevated
            if (HasHighGroundOnTile(gridUid, grid, tileIndices) ||
                !HasSolidFloorAtTile(gridUid, grid, tileIndices) ||
                ent.Comp.LocalPosition > SettlePositionEpsilon)
            {
                EnsureComp<ActiveZPhysicsComponent>(ent.Owner);
            }
        }
        else if (xform.GridUid == null)
        {
            // Off-grid in open space on a Z-map: wake if map below exists and entity has gravity
            if (!ent.Comp.NoGravity && _zLevels.TryGetMapOffset(mapUid, -1, out _))
            {
                EnsureComp<ActiveZPhysicsComponent>(ent.Owner);
            }
        }
    }

    /// <summary>
    /// Applies a vertical velocity impulse (in Z-levels/s) and wakes the entity's Z-physics.
    /// </summary>
    public void AddZVelocity(EntityUid uid, float deltaVelocity, ZPhysicsComponent? comp = null)
    {
        if (!Resolve(uid, ref comp, false))
            return;

        comp.Velocity += deltaVelocity;
        EnsureComp<ActiveZPhysicsComponent>(uid);
        Dirty(uid, comp);
    }

    /// <summary>
    /// Sets continuous local height within the current Z-level and wakes Z-physics.
    /// </summary>
    public void SetLocalZ(EntityUid uid, float localZ, ZPhysicsComponent? comp = null)
    {
        if (!Resolve(uid, ref comp, false))
            return;

        comp.LocalPosition = localZ;
        EnsureComp<ActiveZPhysicsComponent>(uid);
        Dirty(uid, comp);
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        if (_timing.ApplyingState || frameTime <= 0f)
            return;

        _toDeactivate.Clear();

        var query = EntityQueryEnumerator<ActiveZPhysicsComponent, ZPhysicsComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out var zPhys, out var xform))
        {
            if (TerminatingOrDeleted(uid) || _containers.IsEntityInContainer(uid))
            {
                zPhys.Velocity = 0f;
                zPhys.DecksFallen = 0;
                _toDeactivate.Add(uid);
                continue;
            }

            if (xform.MapUid is not { } mapUid || !_zLevels.TryGetZNetwork(mapUid, out _))
            {
                zPhys.LocalPosition = 0f;
                zPhys.Velocity = 0f;
                zPhys.DecksFallen = 0;
                _toDeactivate.Add(uid);
                continue;
            }

            StepEntity(uid, zPhys, xform, mapUid, frameTime);
        }

        for (var i = 0; i < _toDeactivate.Count; i++)
        {
            var uid = _toDeactivate[i];
            if (!TerminatingOrDeleted(uid))
                RemComp<ActiveZPhysicsComponent>(uid);
        }

        _toDeactivate.Clear();
    }

    private void StepEntity(
        EntityUid uid,
        ZPhysicsComponent zPhys,
        TransformComponent xform,
        EntityUid mapUid,
        float frameTime)
    {
        if (TerminatingOrDeleted(uid) || xform.Anchored || _containers.IsEntityInContainer(uid) || _ignoreGravityQuery.HasComp(uid))
        {
            zPhys.Velocity = 0f;
            zPhys.DecksFallen = 0;
            zPhys.DescendingStair = false;
            _toDeactivate.Add(uid);
            return;
        }
        var origLocalPos = zPhys.LocalPosition;
        var origVel = zPhys.Velocity;
        var origGroundHeight = zPhys.CachedGroundHeight;
        var origSticky = zPhys.CachedStickyGround;

        var wasSticky = zPhys.CachedStickyGround;
        var wasDescendingStair = zPhys.DescendingStair;
        var prevLocalPos = zPhys.LocalPosition;
        var prevGridUid = zPhys.LastGridUid;
        var prevTile = zPhys.LastTileIndices;

        Vector2i curTile = default;
        var hasCurGrid = false;
        if (xform.GridUid is { } curGridUid && _gridQuery.TryComp(curGridUid, out var curGrid))
        {
            hasCurGrid = true;
            curTile = _map.LocalToTile(curGridUid, curGrid, xform.Coordinates);
        }

        var sameGridAdjacent = hasCurGrid &&
                               prevGridUid != null &&
                               xform.GridUid == prevGridUid &&
                               Math.Abs(curTile.X - prevTile.X) <= 1 &&
                               Math.Abs(curTile.Y - prevTile.Y) <= 1;

        var jumpedAcrossMapOrFar = prevGridUid != null &&
                                   (!hasCurGrid ||
                                    xform.GridUid != prevGridUid ||
                                    Math.Abs(curTile.X - prevTile.X) > 2 ||
                                    Math.Abs(curTile.Y - prevTile.Y) > 2);

        if (hasCurGrid)
        {
            zPhys.LastGridUid = xform.GridUid;
            zPhys.LastTileIndices = curTile;
        }
        else
        {
            zPhys.LastGridUid = null;
        }

        var hasSupportFloor = SampleSupportSurface(uid, xform, out var groundHeight, out var sticky, out var ascentDirLocal);
        zPhys.CachedGroundHeight = groundHeight;
        zPhys.CachedStickyGround = sticky;

        // If the entity was externally teleported to another deck/grid or far across the map,
        // clear stale stair/ramp state so it cannot falsely trigger ramp overshoot through a ceiling.
        if (jumpedAcrossMapOrFar)
        {
            wasSticky = false;
            wasDescendingStair = false;
            zPhys.DescendingStair = false;
            zPhys.Velocity = 0f;
            zPhys.DecksFallen = 0;
            zPhys.LocalPosition = hasSupportFloor ? groundHeight : 0f;
            prevLocalPos = zPhys.LocalPosition;
        }

        var hasMapBelow = _zLevels.TryGetMapOffset(mapUid, -1, out var mapBelow);
        var hasMapAbove = _zLevels.TryGetMapOffset(mapUid, 1, out var mapAbove);

        // Clear stair descent lock once the entity leaves the upper rim, steps off the stair, or actively walks back up.
        if (zPhys.DescendingStair)
        {
            var walkingUp = _physicsQuery.TryComp(uid, out var movBody) &&
                            ascentDirLocal.LengthSquared() > 0.01f &&
                            Vector2.Dot(movBody.LinearVelocity, ascentDirLocal) > 0.15f;
            if (!sticky || groundHeight < 0.65f || walkingUp)
                zPhys.DescendingStair = false;
        }

        // High-speed ramp/stair top overshoot: if an entity was near the top of a sticky ramp last tick
        // and stepped off its upper lip onto the next tile in one physics tick (e.g. sprinting or conveyor belt),
        // complete the upward deck transition cleanly instead of falling back onto the lower deck!
        if (wasSticky && !sticky && !wasDescendingStair && sameGridAdjacent && prevLocalPos >= RampTopOvershootThreshold && hasMapAbove)
        {
            if (_net.IsServer && TryTransitionDeck(uid, zPhys, xform, mapUid, mapAbove, +1))
            {
                zPhys.LocalPosition = 0f;
                zPhys.Velocity = 0f;
                zPhys.DecksFallen = 0;
                Dirty(uid, zPhys);
                return;
            }
        }

        var isWeightless = zPhys.NoGravity || IsWeightlessForZ(uid, xform);

        if (sticky && zPhys.Velocity <= 0.1f && zPhys.LocalPosition <= groundHeight + AirborneHeightThreshold)
        {
            // Smoothly follow sticky stair/conveyor ramp surface while staying OnGround
            zPhys.LocalPosition = groundHeight;
            zPhys.Velocity = 0f;
            zPhys.DecksFallen = 0;
        }
        else
        {
            if (!isWeightless)
            {
                zPhys.Velocity = MathF.Max(
                    zPhys.Velocity - GravityAccelDecksPerSecSq * zPhys.GravityMultiplier * frameTime,
                    -TerminalVelocityDecksPerSec);
            }

            zPhys.LocalPosition += zPhys.Velocity * frameTime;
        }

        // Cross UP into deck above (e.g. top of stairs/conveyor ramp or upward launch)
        var reachedRampTop = sticky &&
                             !zPhys.DescendingStair &&
                             groundHeight >= RampAscentThreshold &&
                             zPhys.LocalPosition >= RampAscentThreshold;
        if ((zPhys.LocalPosition >= 1.0f || reachedRampTop) && hasMapAbove)
        {
            if (_net.IsServer)
            {
                if (TryTransitionDeck(uid, zPhys, xform, mapUid, mapAbove, +1, reachedRampTop ? ascentDirLocal : Vector2.Zero))
                {
                    zPhys.LocalPosition = MathF.Max(0f, zPhys.LocalPosition - 1.0f);
                    zPhys.DescendingStair = false;
                    Dirty(uid, zPhys);
                    return;
                }
            }

            // Clamp on client while awaiting authoritative deck transition or if move was cancelled
            zPhys.LocalPosition = 0.999f;
            if (zPhys.Velocity > 0f)
                zPhys.Velocity = 0f;
        }

        // Support surface collision / landing
        if (hasSupportFloor && zPhys.LocalPosition <= groundHeight)
        {
            var impactSpeed = -zPhys.Velocity;
            zPhys.LocalPosition = groundHeight;
            zPhys.Velocity = 0f;

            if (impactSpeed >= FallImpactSpeedThreshold && _net.IsServer)
            {
                var fallEv = new ZLevelFallImpactEvent(impactSpeed, zPhys.DecksFallen);
                RaiseLocalEvent(uid, ref fallEv);
            }

            zPhys.DecksFallen = 0;
            UpdateBodyStatus(uid, zPhys, grounded: true);

            // Sleep if completely settled on flat ground, OR motionless and settled on a sticky ramp/stair
            // (OnMove wakes ActiveZPhysicsComponent immediately the moment horizontal motion resumes).
            var verticallySettled = MathF.Abs(zPhys.Velocity) < SettleVelocityEpsilon &&
                                    MathF.Abs(zPhys.LocalPosition - groundHeight) < SettlePositionEpsilon &&
                                    MathF.Abs(zPhys.LocalPosition - origLocalPos) < SettlePositionEpsilon;
            if (verticallySettled &&
                (!sticky || !_physicsQuery.TryComp(uid, out var settleBody) || settleBody.LinearVelocity.LengthSquared() < 1e-4f))
            {
                _toDeactivate.Add(uid);
            }

            DirtyIfChanged(uid, zPhys, origLocalPos, origVel, origGroundHeight, origSticky);
            return;
        }

        // Cross DOWN into deck below through open floor / void
        if (!hasSupportFloor && zPhys.LocalPosition < 0.0f && hasMapBelow)
        {
            if (_net.IsServer)
            {
                if (TryTransitionDeck(uid, zPhys, xform, mapUid, mapBelow, -1))
                {
                    // If stepping down a stairwell onto a lower stair ramp, engage sticky descent smoothly with zero fall damage!
                    var landedOnStair = SampleSupportSurface(uid, xform, out var lowerHeight, out var lowerSticky, out _);
                    if (landedOnStair && lowerSticky)
                    {
                        zPhys.LocalPosition = lowerHeight;
                        zPhys.Velocity = 0f;
                        zPhys.DecksFallen = 0;
                        zPhys.DescendingStair = true;
                    }
                    else
                    {
                        zPhys.LocalPosition += 1.0f;
                        zPhys.DecksFallen++;
                        zPhys.DescendingStair = false;
                    }

                    Dirty(uid, zPhys);
                    return;
                }
            }

            zPhys.LocalPosition = 0.0f;
            zPhys.Velocity = 0f;
        }
        else if (!hasSupportFloor && !hasMapBelow && zPhys.LocalPosition < 0.0f)
        {
            // Bottom-most map in Z-stack: clamp at floor plane
            zPhys.LocalPosition = 0.0f;
            zPhys.Velocity = 0f;
            zPhys.DecksFallen = 0;
            _toDeactivate.Add(uid);
        }
        else if (isWeightless &&
                 (xform.GridUid == null || zPhys.NoGravity) &&
                 MathF.Abs(zPhys.Velocity) < SettleVelocityEpsilon &&
                 MathF.Abs(zPhys.LocalPosition - origLocalPos) < SettlePositionEpsilon)
        {
            // Weightless entity drifting in space with zero vertical velocity: sleep until MoveEvent or impulse wakes it
            _toDeactivate.Add(uid);
        }

        var isGrounded = sticky || (hasSupportFloor && zPhys.LocalPosition - groundHeight <= AirborneHeightThreshold);
        UpdateBodyStatus(uid, zPhys, isGrounded);
        DirtyIfChanged(uid, zPhys, origLocalPos, origVel, origGroundHeight, origSticky);
    }

    private void DirtyIfChanged(
        EntityUid uid,
        ZPhysicsComponent zPhys,
        float origLocalPos,
        float origVel,
        float origGroundHeight,
        bool origSticky)
    {
        if (MathF.Abs(zPhys.LocalPosition - origLocalPos) > 1e-4f ||
            MathF.Abs(zPhys.Velocity - origVel) > 1e-4f ||
            MathF.Abs(zPhys.CachedGroundHeight - origGroundHeight) > 1e-4f ||
            zPhys.CachedStickyGround != origSticky)
        {
            Dirty(uid, zPhys);
        }
    }

    private bool TryTransitionDeck(
        EntityUid uid,
        ZPhysicsComponent zPhys,
        TransformComponent xform,
        EntityUid oldMapUid,
        EntityUid targetMapUid,
        int deltaZ,
        Vector2 rampAscentDirLocal = default)
    {
        var oldDepth = _zLevels.GetDepth(oldMapUid);
        var newDepth = oldDepth + deltaZ;

        var beforeEv = new ZLevelBeforeMapMoveEvent(oldMapUid, targetMapUid, oldDepth, newDepth);
        RaiseLocalEvent(uid, ref beforeEv);
        if (beforeEv.Cancelled)
            return false;

        // Preserve linear velocity across reparenting
        Vector2 savedLinearVel = default;
        float savedAngularVel = 0f;
        var hasBody = _physicsQuery.TryComp(uid, out var body);
        if (hasBody)
        {
            savedLinearVel = body!.LinearVelocity;
            savedAngularVel = body.AngularVelocity;
        }

        // Fast-path aligned MultiZGrid transition: preserves exact ship-local coordinates even on 60 m/s spinning ships!
        if (xform.GridUid is { } currentGrid &&
            xform.ParentUid == currentGrid &&
            _zLevels.TryGetDeckGridOffset(currentGrid, deltaZ, out var targetGrid))
        {
            var destLocalPos = xform.LocalPosition;
            if (deltaZ > 0 &&
                rampAscentDirLocal.LengthSquared() > 0.01f &&
                _gridQuery.TryComp(targetGrid, out var destGrid))
            {
                var destTile = _map.LocalToTile(targetGrid, destGrid, new EntityCoordinates(targetGrid, destLocalPos));
                if (!HasSolidFloorAtTile(targetGrid, destGrid, destTile))
                {
                    // Step cleanly across the open stairwell/ramp rim onto the solid landing ahead
                    var dir = Vector2.Normalize(rampAscentDirLocal);
                    var tileCenter = _map.GridTileToLocal(targetGrid, destGrid, destTile).Position;
                    destLocalPos = tileCenter + dir * 0.75f;
                }
            }

            _transform.SetCoordinates(uid, xform, new EntityCoordinates(targetGrid, destLocalPos), xform.LocalRotation);
            zPhys.LastGridUid = targetGrid;
            if (_gridQuery.TryComp(targetGrid, out var tGrid))
                zPhys.LastTileIndices = _map.LocalToTile(targetGrid, tGrid, xform.Coordinates);
        }
        else
        {
            var worldPos = _transform.GetWorldPosition(xform);
            var targetMapId = Comp<MapComponent>(targetMapUid).MapId;
            _transform.SetMapCoordinates(uid, new MapCoordinates(worldPos, targetMapId));
            zPhys.LastGridUid = xform.GridUid;
        }

        if (hasBody && body != null)
        {
            _physics.SetLinearVelocity(uid, savedLinearVel, body: body);
            _physics.SetAngularVelocity(uid, savedAngularVel, body: body);
        }

        var afterEv = new ZLevelAfterMapMoveEvent(oldMapUid, targetMapUid, oldDepth, newDepth);
        RaiseLocalEvent(uid, ref afterEv);
        return true;
    }

    private bool IsWeightlessForZ(EntityUid uid, TransformComponent xform)
    {
        if (_ignoreGravityQuery.HasComp(uid))
            return true;

        if (_gravityAffectedQuery.TryComp(uid, out var affected))
            return affected.Weightless;

        if (xform.GridUid is { } gridUid && _gravityQuery.TryComp(gridUid, out var gridGrav))
            return !gridGrav.Enabled;

        if (xform.MapUid is { } mapUid && _gravityQuery.TryComp(mapUid, out var mapGrav))
            return !mapGrav.Enabled;

        return true;
    }

    private void UpdateBodyStatus(EntityUid uid, ZPhysicsComponent zPhys, bool grounded)
    {
        if (!_physicsQuery.TryComp(uid, out var body))
            return;

        var desired = grounded ? BodyStatus.OnGround : BodyStatus.InAir;
        if (body.BodyStatus != desired)
            _physics.SetBodyStatus(uid, body, desired);
    }

    /// <summary>
    /// Samples whether there is physical floor or ramp support directly under <paramref name="uid"/>.
    /// </summary>
    private bool SampleSupportSurface(
        EntityUid uid,
        TransformComponent xform,
        out float groundHeight,
        out bool sticky,
        out Vector2 ascentDirLocal)
    {
        groundHeight = 0f;
        sticky = false;
        ascentDirLocal = Vector2.Zero;

        if (xform.GridUid is not { } gridUid || !_gridQuery.TryComp(gridUid, out var grid))
            return false;

        var tileIndices = _map.LocalToTile(gridUid, grid, xform.Coordinates);
        var tileCenterLocal = _map.GridTileToLocal(gridUid, grid, tileIndices).Position;
        var offsetFromCenter = xform.LocalPosition - tileCenterLocal;

        // Check anchored high-ground / stair ramp entities first
        var foundHighGround = false;
        var maxHeight = 0f;
        var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, tileIndices);
        while (anchored.MoveNext(out var anchoredUid))
        {
            if (!_highGroundQuery.TryComp(anchoredUid.Value, out var hg))
                continue;

            var hgXform = _xformQuery.GetComponent(anchoredUid.Value);
            var sampled = hg.EvaluateHeight(offsetFromCenter, hgXform.LocalRotation);
            if (!foundHighGround || sampled > maxHeight)
            {
                maxHeight = sampled;
                sticky = hg.Stick;
                var localSlopeDir = hg.HeightCurve.Count >= 2 && hg.HeightCurve[^1] < hg.HeightCurve[0]
                    ? new Vector2(0f, -1f)
                    : new Vector2(0f, 1f);
                ascentDirLocal = hgXform.LocalRotation.RotateVec(localSlopeDir);
                foundHighGround = true;
            }
        }

        if (foundHighGround)
        {
            groundHeight = maxHeight;
            return true;
        }

        return HasSolidFloorAtTile(gridUid, grid, tileIndices);
    }

    private bool HasSolidFloorAtTile(EntityUid gridUid, MapGridComponent grid, Vector2i tileIndices)
    {
        if (!_map.TryGetTileRef(gridUid, grid, tileIndices, out var tileRef))
            return false;

        return !_turf.IsTileOpenFloorZ(tileRef.Tile);
    }

    private bool HasHighGroundOnTile(EntityUid gridUid, MapGridComponent grid, Vector2i tileIndices)
    {
        var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, tileIndices);
        while (anchored.MoveNext(out var anchoredUid))
        {
            if (_highGroundQuery.HasComp(anchoredUid.Value))
                return true;
        }

        return false;
    }
}
