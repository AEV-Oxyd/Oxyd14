using System.Numerics;
using Content.Shared._Oxyd.ZLevels.Combat;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared._Oxyd.ZLevels.Stairs;
using Content.Shared.Conveyor;
using Content.Shared.Gravity;
using Content.Shared.Maps;
using Content.Shared.Movement.Components;
using Content.Shared.Physics;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Containers;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Network;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Events;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Timing;

namespace Content.Shared._Oxyd.ZLevels.Systems;

/// <summary>
/// Active-component vertical physics simulation for entities with <see cref="ZPhysicsComponent"/>.
/// Handles gravity falling through open floor cutouts, solid full-tile entity support from Deck(z-1),
/// predicted sticky high-ground ramps/stairs, and ship-velocity-preserving cross-deck map transitions.
/// Strictly follows the Active Component pattern and physics UpdateIsTouching safety rules.
/// </summary>
public sealed partial class SharedZPhysicsSystem : EntitySystem
{
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private INetManager _net = default!;
    [Dependency] private SharedAudioSystem _audio = default!;
    [Dependency] private SharedZLevelsSystem _zLevels = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedPhysicsSystem _physics = default!;
    [Dependency] private SharedContainerSystem _containers = default!;
    [Dependency] private SharedGravitySystem _gravity = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private TurfSystem _turf = default!;

    private EntityQuery<ZPhysicsComponent> _zPhysQuery;
    private EntityQuery<ActiveZPhysicsComponent> _activeQuery;
    private EntityQuery<ZLevelHighGroundComponent> _highGroundQuery;
    private EntityQuery<ZStairComponent> _stairQuery;
    private EntityQuery<ZStairStepComponent> _stairStepQuery;
    private EntityQuery<ConveyorComponent> _conveyorQuery;
    private EntityQuery<ZHeightBoundsComponent> _zHeightBoundsQuery;
    private EntityQuery<PhysicsComponent> _physicsQuery;
    private EntityQuery<FixturesComponent> _fixturesQuery;
    private EntityQuery<GravityComponent> _gravityQuery;
    private EntityQuery<GravityAffectedComponent> _gravityAffectedQuery;
    private EntityQuery<MovementIgnoreGravityComponent> _ignoreGravityQuery;
    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<MapComponent> _mapQuery;
    private EntityQuery<MetaDataComponent> _metaQuery;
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
    private const float RampAscentThreshold = 0.82f;
    private const float RampTopOvershootThreshold = 0.55f;
    private const float RampDescendClearHeight = 0.65f;
    private const float StairUpperDescentThreshold = 0.62f;
    private const float StairUpperClearThreshold = 0.40f;
    private const float DeliberateUphillSpeedThreshold = 0.60f;
    private const float FullTileMinDimensionRatio = 0.75f;
    private const float FullTileMinAreaRatio = 0.60f;
    private const float FullTileMinCircleAreaRatio = 0.55f;
    private const float FullTileMinHeightZ = 0.85f;
    private const int SolidFloorSupportLayers = (int) (CollisionGroup.Impassable | CollisionGroup.HighImpassable);

    private static readonly TimeSpan StairReentryGrace = TimeSpan.FromSeconds(0.25);
    private static readonly SoundSpecifier FallThroughSound = new SoundPathSpecifier("/Audio/Effects/falling.ogg");

    private readonly List<EntityUid> _activeScratch = new();
    private readonly List<EntityUid> _toDeactivate = new();
    private readonly HashSet<EntityUid> _wakeScratch = new();
    private readonly HashSet<EntityUid> _supportLookupScratch = new();

    public override void Initialize()
    {
        base.Initialize();

        _zPhysQuery = GetEntityQuery<ZPhysicsComponent>();
        _activeQuery = GetEntityQuery<ActiveZPhysicsComponent>();
        _highGroundQuery = GetEntityQuery<ZLevelHighGroundComponent>();
        _stairQuery = GetEntityQuery<ZStairComponent>();
        _stairStepQuery = GetEntityQuery<ZStairStepComponent>();
        _conveyorQuery = GetEntityQuery<ConveyorComponent>();
        _zHeightBoundsQuery = GetEntityQuery<ZHeightBoundsComponent>();
        _physicsQuery = GetEntityQuery<PhysicsComponent>();
        _fixturesQuery = GetEntityQuery<FixturesComponent>();
        _gravityQuery = GetEntityQuery<GravityComponent>();
        _gravityAffectedQuery = GetEntityQuery<GravityAffectedComponent>();
        _ignoreGravityQuery = GetEntityQuery<MovementIgnoreGravityComponent>();
        _gridQuery = GetEntityQuery<MapGridComponent>();
        _mapQuery = GetEntityQuery<MapComponent>();
        _metaQuery = GetEntityQuery<MetaDataComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
    }

    [SubscribeLocalEvent]
    private void OnTileChanged(ref TileChangedEvent args)
    {
        if (_timing.ApplyingState || args.Changes.Length == 0)
            return;

        var gridUid = args.Entity.Owner;
        if (!_xformQuery.TryComp(gridUid, out var gridXform) ||
            gridXform.MapUid is not { } mapUid ||
            !_zLevels.TryGetZNetwork(mapUid, out _))
        {
            return;
        }

        for (var i = 0; i < args.Changes.Length; i++)
        {
            var change = args.Changes[i];
            if (_turf.IsTileOpenFloorZ(change.NewTile))
                WakeEntitiesOnTile(gridUid, change.GridIndices);
        }
    }

    [SubscribeLocalEvent]
    private void OnSolidSupportTerminating(Entity<FixturesComponent> ent, ref EntityTerminatingEvent args)
    {
        if (_timing.ApplyingState)
            return;

        if (!_xformQuery.TryComp(ent.Owner, out var xform) || xform.GridUid == null)
            return;

        if (IsFullTileSolidSupportEntity(ent.Owner, 1f, ent.Comp, requireCanCollide: false, allowTerminating: true))
            WakeEntitiesDirectlyAbove(xform);
    }

    [SubscribeLocalEvent]
    private void OnSolidSupportAnchorChanged(Entity<FixturesComponent> ent, ref AnchorStateChangedEvent args)
    {
        if (_timing.ApplyingState || args.Anchored)
            return;

        if (!_xformQuery.TryComp(ent.Owner, out var xform) || xform.GridUid == null)
            return;

        if (IsFullTileSolidSupportEntity(ent.Owner, 1f, ent.Comp, requireCanCollide: false))
            WakeEntitiesDirectlyAbove(xform);
    }

    [SubscribeLocalEvent]
    private void OnSolidSupportCollisionChanged(Entity<FixturesComponent> ent, ref CollisionChangeEvent args)
    {
        if (_timing.ApplyingState || args.CanCollide)
            return;

        if (!_xformQuery.TryComp(ent.Owner, out var xform) || xform.GridUid == null)
            return;

        if (IsFullTileSolidSupportEntity(ent.Owner, 1f, ent.Comp, requireCanCollide: false))
            WakeEntitiesDirectlyAbove(xform);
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
                !ent.Comp.AscendingStair &&
                !ent.Comp.DescendingStair &&
                ent.Comp.LocalPosition <= SettlePositionEpsilon &&
                !HasHighGroundOrStairOnTile(gridUid, grid, tileIndices))
            {
                return;
            }

            ent.Comp.LastGridUid = gridUid;
            ent.Comp.LastTileIndices = tileIndices;

            // Wake only if tile is open downward (with no solid full-tile entity directly below),
            // has high ground or a teleport stair, or entity is elevated.
            if (HasHighGroundOrStairOnTile(gridUid, grid, tileIndices) ||
                (!HasSolidFloorAtTile(gridUid, grid, tileIndices) &&
                 !HasSolidEntitySupportBelowTile(gridUid, tileIndices, ent.Owner)) ||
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

        _activeScratch.Clear();
        _toDeactivate.Clear();

        // Snapshot active UIDs first because StepEntity -> SetCoordinates / ZLevelAfterMapMoveEvent
        // (e.g. ZPullingSystem moving a pulled entity onto ZStairUpper) can trigger OnMove ->
        // EnsureComp<ActiveZPhysicsComponent>, which would invalidate a live component enumerator.
        var query = EntityQueryEnumerator<ActiveZPhysicsComponent>();
        while (query.MoveNext(out var activeUid, out _))
        {
            _activeScratch.Add(activeUid);
        }

        for (var i = 0; i < _activeScratch.Count; i++)
        {
            var uid = _activeScratch[i];
            if (TerminatingOrDeleted(uid) ||
                !_activeQuery.HasComp(uid) ||
                !_zPhysQuery.TryComp(uid, out var zPhys) ||
                !_xformQuery.TryComp(uid, out var xform))
            {
                continue;
            }

            if (_containers.IsEntityInContainer(uid))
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

        _activeScratch.Clear();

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
            zPhys.AscendingStair = false;
            zPhys.DescendingStair = false;
            _toDeactivate.Add(uid);
            return;
        }

        var origLocalPos = zPhys.LocalPosition;
        var origVel = zPhys.Velocity;
        var origGroundHeight = zPhys.CachedGroundHeight;
        var origSticky = zPhys.CachedStickyGround;
        var origAscending = zPhys.AscendingStair;
        var origDescending = zPhys.DescendingStair;

        var wasSticky = zPhys.CachedStickyGround;
        var wasAscendingStair = zPhys.AscendingStair;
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

        var hasSupportFloor = SampleSupportSurface(
            uid,
            xform,
            out var groundHeight,
            out var sticky,
            out var ascentDirLocal,
            out var canTeleportUp,
            out var pairedStairUid,
            out var onUpperTeleportStair,
            out var upperDescentProgress);
        zPhys.CachedGroundHeight = groundHeight;
        zPhys.CachedStickyGround = sticky;

        // If the entity was externally teleported to another deck/grid or far across the map,
        // clear stale stair/ramp state so it cannot falsely trigger ramp overshoot through a ceiling.
        if (jumpedAcrossMapOrFar)
        {
            wasSticky = false;
            wasAscendingStair = false;
            wasDescendingStair = false;
            zPhys.AscendingStair = false;
            zPhys.DescendingStair = false;
            zPhys.Velocity = 0f;
            zPhys.DecksFallen = 0;
            zPhys.LocalPosition = hasSupportFloor ? groundHeight : 0f;
            prevLocalPos = zPhys.LocalPosition;
        }

        var hasMapBelow = _zLevels.TryGetMapOffset(mapUid, -1, out var mapBelow);
        var hasMapAbove = _zLevels.TryGetMapOffset(mapUid, 1, out var mapAbove);

        // Clear stair ascent lock once the entity walks onto the north side of ZStairUpper, steps off onto
        // ZStairStepDown/floor, or deliberately walks back downhill after the short transition grace window.
        if (zPhys.AscendingStair)
        {
            var pastGrace = _timing.CurTime >= zPhys.LastStairTransitionTime + StairReentryGrace;
            var walkingDownDeliberately = pastGrace &&
                                          _physicsQuery.TryComp(uid, out var movBodyUp) &&
                                          ascentDirLocal.LengthSquared() > 0.01f &&
                                          Vector2.Dot(movBodyUp.LinearVelocity, -ascentDirLocal) > DeliberateUphillSpeedThreshold;
            if (!onUpperTeleportStair || upperDescentProgress < StairUpperClearThreshold || walkingDownDeliberately)
                zPhys.AscendingStair = false;
        }

        // Clear stair descent lock once the entity leaves the upper ramp section, steps off the stair,
        // or deliberately walks back uphill after the short transition grace window.
        if (zPhys.DescendingStair)
        {
            var pastGrace = _timing.CurTime >= zPhys.LastStairTransitionTime + StairReentryGrace;
            var walkingUpDeliberately = pastGrace &&
                                        _physicsQuery.TryComp(uid, out var movBody) &&
                                        ascentDirLocal.LengthSquared() > 0.01f &&
                                        Vector2.Dot(movBody.LinearVelocity, ascentDirLocal) > DeliberateUphillSpeedThreshold;
            if (!sticky || onUpperTeleportStair || groundHeight < RampDescendClearHeight || walkingUpDeliberately)
                zPhys.DescendingStair = false;
        }

        // High-speed ramp/stair top overshoot: if an entity was ascending a sticky ramp last tick
        // and stepped off its upper lip in the ascent direction in one physics tick (sprinting/conveyor),
        // complete the upward deck transition cleanly onto the offset ZStairUpper (or upper landing)!
        if (wasSticky &&
            !sticky &&
            !wasDescendingStair &&
            sameGridAdjacent &&
            prevLocalPos >= RampTopOvershootThreshold &&
            hasMapAbove &&
            prevGridUid is { } pGridUid &&
            TryGetTileAscentDir(pGridUid, prevTile, out var prevAscentDir, out var prevPairedUpper, requireTeleportCapable: true))
        {
            var stepDelta = new Vector2(curTile.X - prevTile.X, curTile.Y - prevTile.Y);
            if (Vector2.Dot(stepDelta, prevAscentDir) > 0.3f &&
                CanTransitionDeck(uid, xform, mapAbove, +1) &&
                TryTransitionDeck(uid, zPhys, xform, mapUid, mapAbove, +1, prevAscentDir, prevTile, prevPairedUpper))
            {
                zPhys.LocalPosition = 0f;
                zPhys.Velocity = 0f;
                zPhys.DecksFallen = 0;
                zPhys.AscendingStair = prevPairedUpper != null;
                zPhys.DescendingStair = false;
                zPhys.CachedStickyGround = prevPairedUpper != null;
                zPhys.CachedGroundHeight = 0f;
                zPhys.LastStairTransitionTime = _timing.CurTime;
                zPhys.LastStairTransitionDir = 1;
                Dirty(uid, zPhys);
                return;
            }
        }

        // High-speed upper stair descent overshoot: if an entity was on ZStairUpper last tick and sprinted
        // past its South descent lip in one physics tick, complete the downward transition onto ZStairLower!
        if (wasSticky &&
            !onUpperTeleportStair &&
            !wasAscendingStair &&
            sameGridAdjacent &&
            hasMapBelow &&
            prevGridUid is { } prevUpperGridUid &&
            TryGetTileUpperTeleportStair(prevUpperGridUid, prevTile, out var prevUpperAscentDir, out var prevPairedLower))
        {
            var stepDelta = new Vector2(curTile.X - prevTile.X, curTile.Y - prevTile.Y);
            if (Vector2.Dot(stepDelta, -prevUpperAscentDir) > 0.3f &&
                CanTransitionDeck(uid, xform, mapBelow, -1) &&
                TryTransitionDeck(uid, zPhys, xform, mapUid, mapBelow, -1, prevUpperAscentDir, prevTile, prevPairedLower))
            {
                CompleteStairDescentState(uid, zPhys, xform);
                return;
            }
        }

        // Smooth descent on an offset ZStairUpper teleport tile (works on both solid floor and StairwellOpen tiles).
        if (onUpperTeleportStair &&
            !zPhys.AscendingStair &&
            upperDescentProgress >= StairUpperDescentThreshold &&
            zPhys.LocalPosition <= AirborneHeightThreshold &&
            zPhys.Velocity <= 0.1f &&
            hasMapBelow &&
            pairedStairUid is { Valid: true } targetLowerStair)
        {
            if (CanTransitionDeck(uid, xform, mapBelow, -1) &&
                TryTransitionDeck(uid, zPhys, xform, mapUid, mapBelow, -1, ascentDirLocal, curTile, targetLowerStair))
            {
                CompleteStairDescentState(uid, zPhys, xform);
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

        // Cross UP into deck above (e.g. top of linked ZStairLower teleport tile / conveyor ramp or upward launch).
        // Non-teleporting approach steps (ZStairStepComponent) and unlinked lower stairs set canTeleportUp = false.
        var reachedRampTop = sticky &&
                             !onUpperTeleportStair &&
                             canTeleportUp &&
                             !zPhys.DescendingStair &&
                             groundHeight >= RampAscentThreshold &&
                             zPhys.LocalPosition >= RampAscentThreshold;
        if ((zPhys.LocalPosition >= 1.0f || reachedRampTop) && hasMapAbove)
        {
            if (CanTransitionDeck(uid, xform, mapAbove, +1))
            {
                var targetUpperStair = reachedRampTop ? pairedStairUid : null;
                if (TryTransitionDeck(uid, zPhys, xform, mapUid, mapAbove, +1, reachedRampTop ? ascentDirLocal : Vector2.Zero, curTile, targetUpperStair))
                {
                    zPhys.LocalPosition = reachedRampTop ? 0f : MathF.Max(0f, zPhys.LocalPosition - 1.0f);
                    zPhys.Velocity = reachedRampTop ? 0f : zPhys.Velocity;
                    zPhys.DecksFallen = 0;
                    zPhys.AscendingStair = reachedRampTop && targetUpperStair != null;
                    zPhys.DescendingStair = false;
                    zPhys.CachedStickyGround = reachedRampTop && targetUpperStair != null;
                    zPhys.CachedGroundHeight = 0f;
                    if (reachedRampTop)
                    {
                        zPhys.LastStairTransitionTime = _timing.CurTime;
                        zPhys.LastStairTransitionDir = 1;
                    }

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

            DirtyIfChanged(uid, zPhys, origLocalPos, origVel, origGroundHeight, origSticky, origAscending, origDescending);
            return;
        }

        // Cross DOWN into deck below through open floor / stairwell / void
        if (!hasSupportFloor && hasMapBelow)
        {
            var hasStickyRampBelow = TryGetStickyRampBelow(xform, mapBelow, out var belowAscentDir);

            // Prevent immediate re-descent bounce right after ascending onto the upper landing unless
            // the entity is actively moving back down the stairs.
            var blockedByAscendGrace = hasStickyRampBelow &&
                                       zPhys.LastStairTransitionDir == 1 &&
                                       _timing.CurTime < zPhys.LastStairTransitionTime + StairReentryGrace &&
                                       (!_physicsQuery.TryComp(uid, out var graceBody) ||
                                        Vector2.Dot(graceBody.LinearVelocity, -belowAscentDir) <= 0.35f);

            var steppingOntoStairDown = hasStickyRampBelow &&
                                        !blockedByAscendGrace &&
                                        zPhys.LocalPosition <= 0.05f &&
                                        zPhys.Velocity <= 0.1f;

            if ((steppingOntoStairDown || (!blockedByAscendGrace && zPhys.LocalPosition < 0.0f)))
            {
                if (CanTransitionDeck(uid, xform, mapBelow, -1))
                {
                    if (TryTransitionDeck(uid, zPhys, xform, mapUid, mapBelow, -1))
                    {
                        // If stepping down a stairwell onto a lower stair ramp, engage sticky descent smoothly with zero fall damage!
                        var landedOnStair = SampleSupportSurface(
                            uid,
                            xform,
                            out var lowerHeight,
                            out var lowerSticky,
                            out _,
                            out _,
                            out _,
                            out var landedOnUpper,
                            out _);
                        if (landedOnStair && lowerSticky && !landedOnUpper)
                        {
                            zPhys.LocalPosition = lowerHeight;
                            zPhys.Velocity = 0f;
                            zPhys.DecksFallen = 0;
                            zPhys.AscendingStair = false;
                            zPhys.DescendingStair = true;
                            zPhys.CachedGroundHeight = lowerHeight;
                            zPhys.CachedStickyGround = true;
                            zPhys.LastStairTransitionTime = _timing.CurTime;
                            zPhys.LastStairTransitionDir = -1;
                        }
                        else
                        {
                            zPhys.LocalPosition += 1.0f;
                            zPhys.DecksFallen++;
                            zPhys.AscendingStair = false;
                            zPhys.DescendingStair = false;
                            zPhys.CachedStickyGround = false;

                            var pitch = MathF.Max(0.75f, 1.0f - (zPhys.DecksFallen - 1) * 0.06f);
                            _audio.PlayPredicted(
                                FallThroughSound,
                                uid,
                                uid,
                                AudioParams.Default.WithVolume(-3f).WithPitchScale(pitch).WithVariation(0.08f));
                        }

                        Dirty(uid, zPhys);
                        return;
                    }
                }

                zPhys.LocalPosition = 0.0f;
                zPhys.Velocity = 0f;
            }
            else if (blockedByAscendGrace && zPhys.LocalPosition < 0.0f)
            {
                zPhys.LocalPosition = 0.0f;
                zPhys.Velocity = 0f;
            }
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
        DirtyIfChanged(uid, zPhys, origLocalPos, origVel, origGroundHeight, origSticky, origAscending, origDescending);
    }

    private void CompleteStairDescentState(EntityUid uid, ZPhysicsComponent zPhys, TransformComponent xform)
    {
        var landedOnStair = SampleSupportSurface(
            uid,
            xform,
            out var lowerHeight,
            out var lowerSticky,
            out _,
            out _,
            out _,
            out _,
            out _);

        zPhys.LocalPosition = landedOnStair ? lowerHeight : 0.85f;
        zPhys.Velocity = 0f;
        zPhys.DecksFallen = 0;
        zPhys.AscendingStair = false;
        zPhys.DescendingStair = true;
        zPhys.CachedGroundHeight = zPhys.LocalPosition;
        zPhys.CachedStickyGround = lowerSticky;
        zPhys.LastStairTransitionTime = _timing.CurTime;
        zPhys.LastStairTransitionDir = -1;
        Dirty(uid, zPhys);
    }

    private bool CanTransitionDeck(EntityUid uid, TransformComponent xform, EntityUid targetMapUid, int deltaZ)
    {
        if (_net.IsServer)
            return true;

        if (!_physicsQuery.TryComp(uid, out var body) || !body.Predict)
            return false;

        if (!Exists(targetMapUid) ||
            !_mapQuery.TryComp(targetMapUid, out var targetMap) ||
            targetMap.MapId == MapId.Nullspace)
        {
            return false;
        }

        if (xform.GridUid is { } currentGrid &&
            xform.ParentUid == currentGrid &&
            _zLevels.TryGetDeckGridOffset(currentGrid, deltaZ, out var targetGrid))
        {
            if (TerminatingOrDeleted(targetGrid) ||
                !_xformQuery.TryComp(targetGrid, out var targetGridXform) ||
                targetGridXform.MapID == MapId.Nullspace ||
                !_metaQuery.TryComp(targetGrid, out var targetMeta) ||
                (targetMeta.Flags & MetaDataFlags.Detached) != 0)
            {
                return false;
            }
        }

        return true;
    }

    private void DirtyIfChanged(
        EntityUid uid,
        ZPhysicsComponent zPhys,
        float origLocalPos,
        float origVel,
        float origGroundHeight,
        bool origSticky,
        bool origAscending,
        bool origDescending)
    {
        if (MathF.Abs(zPhys.LocalPosition - origLocalPos) > 1e-4f ||
            MathF.Abs(zPhys.Velocity - origVel) > 1e-4f ||
            MathF.Abs(zPhys.CachedGroundHeight - origGroundHeight) > 1e-4f ||
            zPhys.CachedStickyGround != origSticky ||
            zPhys.AscendingStair != origAscending ||
            zPhys.DescendingStair != origDescending)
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
        Vector2 rampAscentDirLocal = default,
        Vector2i sourceRampTile = default,
        EntityUid? pairedStairUid = null)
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
            if (rampAscentDirLocal.LengthSquared() > 0.01f &&
                _gridQuery.TryComp(targetGrid, out var destGrid))
            {
                var dir = Vector2.Normalize(rampAscentDirLocal);
                var perp = new Vector2(-dir.Y, dir.X);
                var sourceCenter = _gridQuery.TryComp(currentGrid, out var srcGrid)
                    ? _map.GridTileToLocal(currentGrid, srcGrid, sourceRampTile).Position
                    : _map.GridTileToLocal(targetGrid, destGrid, sourceRampTile).Position;
                var lateral = Math.Clamp(Vector2.Dot(destLocalPos - sourceCenter, perp), -0.35f, 0.35f);

                if (pairedStairUid is { Valid: true } targetStair &&
                    !TerminatingOrDeleted(targetStair) &&
                    _xformQuery.TryComp(targetStair, out var targetStairXform) &&
                    targetStairXform.GridUid == targetGrid)
                {
                    var targetStairTile = _map.LocalToTile(targetGrid, destGrid, targetStairXform.Coordinates);
                    var targetCenter = _map.GridTileToLocal(targetGrid, destGrid, targetStairTile).Position;
                    var alongInTarget = Vector2.Dot(destLocalPos - targetCenter, dir);

                    if (deltaZ > 0)
                    {
                        // Ascending from ZStairLower onto stacked ZStairUpper directly above:
                        // land cleanly on ZStairUpper's upper exit half (upperDescentProgress <= 0.35 < 0.62)
                        // so players never bounce back down.
                        var destAlong = Math.Clamp(MathF.Max(alongInTarget, 0.15f), 0.15f, 0.42f);
                        destLocalPos = targetCenter + dir * destAlong + perp * lateral;
                    }
                    else
                    {
                        // Descending from ZStairUpper onto stacked ZStairLower directly below:
                        // land cleanly on ZStairLower's lower ramp half (height <= 0.69 < 0.82)
                        // so players never bounce back up.
                        var destAlong = Math.Clamp(MathF.Min(alongInTarget, -0.12f), -0.42f, -0.12f);
                        destLocalPos = targetCenter + dir * destAlong + perp * lateral;
                    }
                }
                else if (deltaZ > 0)
                {
                    // Non-stair high-ground ramp (e.g. VerticalConveyorUp) -> step cleanly onto solid landing ahead.
                    var destTile = _map.LocalToTile(targetGrid, destGrid, new EntityCoordinates(targetGrid, destLocalPos));
                    var offsetFromRamp = destLocalPos - sourceCenter;
                    var along = Vector2.Dot(offsetFromRamp, dir);

                    if (!HasSolidFloorAtTile(targetGrid, destGrid, destTile) || along < 0.72f)
                    {
                        destLocalPos = sourceCenter + dir * MathF.Max(along, 0.78f) + perp * lateral;
                    }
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
    /// Samples whether there is physical floor, ramp, teleport stair, or full-tile solid entity support
    /// from Deck(z-1) directly under <paramref name="uid"/>.
    /// </summary>
    private bool SampleSupportSurface(
        EntityUid uid,
        TransformComponent xform,
        out float groundHeight,
        out bool sticky,
        out Vector2 ascentDirLocal,
        out bool canTeleportUp,
        out EntityUid? pairedStairUid,
        out bool onUpperTeleportStair,
        out float upperDescentProgress)
    {
        groundHeight = 0f;
        sticky = false;
        ascentDirLocal = Vector2.Zero;
        canTeleportUp = false;
        pairedStairUid = null;
        onUpperTeleportStair = false;
        upperDescentProgress = 0f;

        if (xform.GridUid is { } gridUid && _gridQuery.TryComp(gridUid, out var grid))
        {
            var tileIndices = _map.LocalToTile(gridUid, grid, xform.Coordinates);
            var tileCenterLocal = _map.GridTileToLocal(gridUid, grid, tileIndices).Position;
            var offsetFromCenter = xform.LocalPosition - tileCenterLocal;

            // Check anchored high-ground / stair / conveyor entities first
            var foundHighGround = false;
            var hasConveyorSupport = false;
            var maxHeight = 0f;
            var upperAscentDir = Vector2.Zero;
            EntityUid? upperPairedLower = null;

            var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, tileIndices);
            while (anchored.MoveNext(out var anchoredUid))
            {
                if (_conveyorQuery.HasComp(anchoredUid.Value))
                    hasConveyorSupport = true;

                if (_stairQuery.TryComp(anchoredUid.Value, out var upperStair) &&
                    upperStair.IsUpper &&
                    upperStair.IsTeleportTile &&
                    HasValidPairedStair(upperStair, out var pairedLower))
                {
                    var stairXform = _xformQuery.GetComponent(anchoredUid.Value);
                    onUpperTeleportStair = true;
                    upperPairedLower = pairedLower;
                    var upperDescentDir = stairXform.LocalRotation.RotateVec(new Vector2(0f, 1f));
                    upperAscentDir = -upperDescentDir;
                    upperDescentProgress = Math.Clamp(Vector2.Dot(offsetFromCenter, upperDescentDir) + 0.5f, 0f, 1f);
                }

                if (!_highGroundQuery.TryComp(anchoredUid.Value, out var hg))
                    continue;

                var hgXform = _xformQuery.GetComponent(anchoredUid.Value);
                var sampled = hg.EvaluateHeight(offsetFromCenter, hgXform.LocalRotation);
                if (!foundHighGround || sampled > maxHeight)
                {
                    maxHeight = sampled;
                    sticky = hg.Stick;
                    if (_stairStepQuery.HasComp(anchoredUid.Value))
                    {
                        canTeleportUp = false;
                        pairedStairUid = null;
                    }
                    else if (_stairQuery.TryComp(anchoredUid.Value, out var stairComp))
                    {
                        if (!stairComp.IsUpper &&
                            stairComp.IsTeleportTile &&
                            HasValidPairedStair(stairComp, out var pairedUpper))
                        {
                            canTeleportUp = true;
                            pairedStairUid = pairedUpper;
                        }
                        else
                        {
                            canTeleportUp = false;
                            pairedStairUid = null;
                        }
                    }
                    else
                    {
                        // Non-stair high-ground ramp (e.g., ConveyorRamp): requires an open tile above
                        // so cargo cannot pass through solid plating.
                        canTeleportUp = _zLevels.IsVerticalPassageOpen(gridUid, grid, tileIndices, +1);
                        pairedStairUid = null;
                    }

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

            if (onUpperTeleportStair)
            {
                groundHeight = 0f;
                sticky = true;
                ascentDirLocal = upperAscentDir;
                pairedStairUid = upperPairedLower;
                return true;
            }

            if (hasConveyorSupport)
                return true;

            if (HasSolidFloorAtTile(gridUid, grid, tileIndices))
                return true;

            // Walls, full-tile windows, closed airlocks, and other solid full-tile entities on Deck(z-1)
            // act as a floor at LocalPosition = 0.0 on Deck(z), stopping objects falling from above.
            return HasSolidEntitySupportBelowTile(gridUid, tileIndices, uid);
        }

        // Off-grid on Deck(z): still check whether a solid full-tile entity on a grid directly below stops falling.
        if (xform.MapUid is { } mapUid &&
            _zLevels.TryGetMapOffset(mapUid, -1, out var mapBelowUid) &&
            _mapQuery.TryComp(mapBelowUid, out var mapBelowComp))
        {
            var worldPos = _transform.GetWorldPosition(xform);
            if (_map.TryFindGridAt(mapBelowComp.MapId, worldPos, out var belowGridUid, out var belowGrid))
            {
                var belowTile = _map.WorldToTile(belowGridUid, belowGrid, worldPos);
                return HasSolidFullTileEntity(belowGridUid, belowGrid, belowTile, uid);
            }
        }

        return false;
    }

    private bool HasValidPairedStair(ZStairComponent stair, out EntityUid pairedUid)
    {
        if (stair.PairedStair is { Valid: true } paired &&
            !TerminatingOrDeleted(paired) &&
            _stairQuery.HasComp(paired) &&
            _xformQuery.TryComp(paired, out var pairedXform) &&
            pairedXform.Anchored &&
            pairedXform.MapID != MapId.Nullspace)
        {
            pairedUid = paired;
            return true;
        }

        pairedUid = EntityUid.Invalid;
        return false;
    }

    private bool TryGetTileAscentDir(
        EntityUid gridUid,
        Vector2i tileIndices,
        out Vector2 ascentDirLocal,
        out EntityUid? pairedUpperStair,
        bool requireTeleportCapable = false)
    {
        ascentDirLocal = Vector2.Zero;
        pairedUpperStair = null;
        if (!_gridQuery.TryComp(gridUid, out var grid))
            return false;

        var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, tileIndices);
        while (anchored.MoveNext(out var anchoredUid))
        {
            if (!_highGroundQuery.TryComp(anchoredUid.Value, out var hg))
                continue;

            if (requireTeleportCapable)
            {
                if (_stairStepQuery.HasComp(anchoredUid.Value))
                    continue;

                if (_stairQuery.TryComp(anchoredUid.Value, out var stairComp))
                {
                    if (stairComp.IsUpper || !stairComp.IsTeleportTile || !HasValidPairedStair(stairComp, out var pairedUpper))
                        continue;

                    pairedUpperStair = pairedUpper;
                }
                else if (!_zLevels.IsVerticalPassageOpen(gridUid, grid, tileIndices, +1))
                {
                    continue;
                }
            }

            var hgXform = _xformQuery.GetComponent(anchoredUid.Value);
            var localSlopeDir = hg.HeightCurve.Count >= 2 && hg.HeightCurve[^1] < hg.HeightCurve[0]
                ? new Vector2(0f, -1f)
                : new Vector2(0f, 1f);
            ascentDirLocal = hgXform.LocalRotation.RotateVec(localSlopeDir);
            return ascentDirLocal.LengthSquared() > 0.01f;
        }

        return false;
    }

    private bool TryGetTileUpperTeleportStair(
        EntityUid gridUid,
        Vector2i tileIndices,
        out Vector2 ascentDirLocal,
        out EntityUid? pairedLowerStair)
    {
        ascentDirLocal = Vector2.Zero;
        pairedLowerStair = null;
        if (!_gridQuery.TryComp(gridUid, out var grid))
            return false;

        var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, tileIndices);
        while (anchored.MoveNext(out var anchoredUid))
        {
            if (!_stairQuery.TryComp(anchoredUid.Value, out var stairComp) ||
                !stairComp.IsUpper ||
                !stairComp.IsTeleportTile ||
                !HasValidPairedStair(stairComp, out var pairedLower))
            {
                continue;
            }

            var stairXform = _xformQuery.GetComponent(anchoredUid.Value);
            ascentDirLocal = -stairXform.LocalRotation.RotateVec(new Vector2(0f, 1f));
            pairedLowerStair = pairedLower;
            return ascentDirLocal.LengthSquared() > 0.01f;
        }

        return false;
    }

    private bool TryGetStickyRampBelow(TransformComponent xform, EntityUid mapBelowUid, out Vector2 ascentDirLocal)
    {
        ascentDirLocal = Vector2.Zero;

        EntityUid belowGridUid;
        MapGridComponent? belowGrid;
        Vector2i belowTile;

        if (xform.GridUid is { } gridUid && _gridQuery.TryComp(gridUid, out var grid))
        {
            var tile = _map.LocalToTile(gridUid, grid, xform.Coordinates);
            if (!_zLevels.TryResolveAlignedTile(gridUid, tile, -1, out belowGridUid, out belowGrid, out belowTile))
                return false;
        }
        else if (_mapQuery.TryComp(mapBelowUid, out var mapBelowComp))
        {
            var worldPos = _transform.GetWorldPosition(xform);
            if (!_map.TryFindGridAt(mapBelowComp.MapId, worldPos, out belowGridUid, out belowGrid))
                return false;

            belowTile = _map.WorldToTile(belowGridUid, belowGrid, worldPos);
        }
        else
        {
            return false;
        }

        var anchored = _map.GetAnchoredEntitiesEnumerator(belowGridUid, belowGrid, belowTile);
        while (anchored.MoveNext(out var anchoredUid))
        {
            if (!_highGroundQuery.TryComp(anchoredUid.Value, out var hg) || !hg.Stick)
                continue;

            // Only teleport stair tiles (not approach steps) pull descending entities from Deck +1.
            if (_stairStepQuery.HasComp(anchoredUid.Value) ||
                (_stairQuery.TryComp(anchoredUid.Value, out var stairComp) && !stairComp.IsTeleportTile))
            {
                continue;
            }

            var hgXform = _xformQuery.GetComponent(anchoredUid.Value);
            var localSlopeDir = hg.HeightCurve.Count >= 2 && hg.HeightCurve[^1] < hg.HeightCurve[0]
                ? new Vector2(0f, -1f)
                : new Vector2(0f, 1f);
            ascentDirLocal = hgXform.LocalRotation.RotateVec(localSlopeDir);
            return true;
        }

        return false;
    }

    private bool HasSolidFloorAtTile(EntityUid gridUid, MapGridComponent grid, Vector2i tileIndices)
    {
        if (!_map.TryGetTileRef(gridUid, grid, tileIndices, out var tileRef))
            return false;

        return !_turf.IsTileOpenFloorZ(tileRef.Tile);
    }

    /// <summary>
    /// Returns true if the aligned tile directly below <paramref name="tileIndices"/> on Deck(z-1)
    /// contains a solid full-tile occupying entity (wall, full-tile window, closed airlock, girder, etc.)
    /// capable of acting as a floor for objects falling from above.
    /// </summary>
    public bool HasSolidEntitySupportBelowTile(EntityUid gridUid, Vector2i tileIndices, EntityUid? excludeUid = null)
    {
        if (!_zLevels.TryResolveAlignedTile(gridUid, tileIndices, -1, out var belowGridUid, out var belowGrid, out var belowTile))
            return false;

        return HasSolidFullTileEntity(belowGridUid, belowGrid, belowTile, excludeUid);
    }

    /// <summary>
    /// Checks whether <paramref name="tileIndices"/> on <paramref name="gridUid"/> contains a solid,
    /// full-tile occupying entity (wall, full-tile window, closed door/airlock, full-tile solid structure).
    /// </summary>
    public bool HasSolidFullTileEntity(
        EntityUid gridUid,
        MapGridComponent grid,
        Vector2i tileIndices,
        EntityUid? excludeUid = null)
    {
        var tileSize = grid.TileSize;
        if (tileSize <= 0f)
            return false;

        // O(1) fast path: anchored structures (walls, windows, airlocks, girders, pillars)
        var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, tileIndices);
        while (anchored.MoveNext(out var anchoredUid))
        {
            if (anchoredUid.Value == excludeUid)
                continue;

            if (IsFullTileSolidSupportEntity(anchoredUid.Value, tileSize))
                return true;
        }

        // Secondary check for any non-anchored solid full-tile entities resting on that tile
        _supportLookupScratch.Clear();
        var tileCenter = (tileIndices + new Vector2(0.5f, 0.5f)) * tileSize;
        var tileBox = Box2.CenteredAround(tileCenter, new Vector2(tileSize * 0.7f, tileSize * 0.7f));
        _lookup.GetLocalEntitiesIntersecting(gridUid, tileBox, _supportLookupScratch, LookupFlags.Dynamic | LookupFlags.Static);

        foreach (var candidate in _supportLookupScratch)
        {
            if (candidate == excludeUid)
                continue;

            if (_activeQuery.HasComp(candidate))
                continue;

            if (IsFullTileSolidSupportEntity(candidate, tileSize))
            {
                _supportLookupScratch.Clear();
                return true;
            }
        }

        _supportLookupScratch.Clear();
        return false;
    }

    private bool IsFullTileSolidSupportEntity(
        EntityUid uid,
        float tileSize,
        FixturesComponent? fixtures = null,
        bool requireCanCollide = true,
        bool allowTerminating = false)
    {
        if (!allowTerminating && TerminatingOrDeleted(uid))
            return false;

        if (!_physicsQuery.TryComp(uid, out var phys))
            return false;

        if (requireCanCollide && !phys.CanCollide)
            return false;

        if (fixtures == null && !_fixturesQuery.TryComp(uid, out fixtures))
            return false;

        // Low cover entities (e.g. half-walls, flipped tables) do not span full deck height.
        if (_zHeightBoundsQuery.TryComp(uid, out var bounds) && bounds.ZMax < FullTileMinHeightZ)
            return false;

        var minDim = tileSize * FullTileMinDimensionRatio;
        var minArea = tileSize * tileSize * FullTileMinAreaRatio;
        var minCircleArea = tileSize * tileSize * FullTileMinCircleAreaRatio;

        foreach (var fixture in fixtures.Fixtures.Values)
        {
            if (!fixture.Hard)
                continue;

            if ((fixture.CollisionLayer & SolidFloorSupportLayers) == 0)
                continue;

            switch (fixture.Shape)
            {
                case PhysShapeAabb aabb:
                {
                    var w = aabb.LocalBounds.Width;
                    var h = aabb.LocalBounds.Height;
                    if (w >= minDim && h >= minDim && w * h >= minArea)
                        return true;
                    break;
                }
                case PhysShapeCircle circle:
                {
                    var diam = circle.Radius * 2f;
                    var area = MathF.PI * circle.Radius * circle.Radius;
                    if (diam >= minDim && area >= minCircleArea)
                        return true;
                    break;
                }
                case PolygonShape poly when poly.VertexCount >= 3:
                {
                    var minX = float.PositiveInfinity;
                    var minY = float.PositiveInfinity;
                    var maxX = float.NegativeInfinity;
                    var maxY = float.NegativeInfinity;
                    var twiceArea = 0f;
                    var verts = poly.Vertices;
                    var count = poly.VertexCount;

                    for (var i = 0; i < count; i++)
                    {
                        var v0 = verts[i];
                        var v1 = verts[(i + 1) % count];
                        if (v0.X < minX) minX = v0.X;
                        if (v0.Y < minY) minY = v0.Y;
                        if (v0.X > maxX) maxX = v0.X;
                        if (v0.Y > maxY) maxY = v0.Y;
                        twiceArea += v0.X * v1.Y - v1.X * v0.Y;
                    }

                    var w = maxX - minX;
                    var h = maxY - minY;
                    var area = MathF.Abs(twiceArea) * 0.5f;
                    if (w >= minDim && h >= minDim && area >= minArea)
                        return true;
                    break;
                }
            }
        }

        return false;
    }

    private void WakeEntitiesDirectlyAbove(TransformComponent supportXform)
    {
        if (supportXform.GridUid is not { } gridUid || !_gridQuery.TryComp(gridUid, out var grid))
            return;

        var tile = _map.LocalToTile(gridUid, grid, supportXform.Coordinates);
        if (_zLevels.TryResolveAlignedTile(gridUid, tile, +1, out var aboveGridUid, out _, out var aboveTile))
        {
            WakeEntitiesOnTile(aboveGridUid, aboveTile);
            return;
        }

        if (supportXform.MapUid is { } mapUid &&
            _zLevels.TryGetMapOffset(mapUid, +1, out var aboveMapUid) &&
            _mapQuery.TryComp(aboveMapUid, out var aboveMapComp))
        {
            var worldPos = _map.GridTileToWorldPos(gridUid, grid, tile);
            var box = Box2.CenteredAround(worldPos, new Vector2(grid.TileSize, grid.TileSize));
            _wakeScratch.Clear();
            _lookup.GetEntitiesIntersecting(aboveMapComp.MapId, box, _wakeScratch, LookupFlags.Dynamic | LookupFlags.Static);
            WakeCollectedEntities();
        }
    }

    private void WakeEntitiesOnTile(EntityUid gridUid, Vector2i tileIndices)
    {
        _wakeScratch.Clear();
        _lookup.GetLocalEntitiesIntersecting(gridUid, tileIndices, _wakeScratch, 0f, LookupFlags.Dynamic | LookupFlags.Static);
        WakeCollectedEntities();
    }

    private void WakeCollectedEntities()
    {
        foreach (var candidate in _wakeScratch)
        {
            if (TerminatingOrDeleted(candidate) ||
                _activeQuery.HasComp(candidate) ||
                !_zPhysQuery.HasComp(candidate) ||
                _ignoreGravityQuery.HasComp(candidate) ||
                _containers.IsEntityInContainer(candidate))
            {
                continue;
            }

            if (_xformQuery.TryComp(candidate, out var xform) && !xform.Anchored)
                EnsureComp<ActiveZPhysicsComponent>(candidate);
        }

        _wakeScratch.Clear();
    }

    private bool HasHighGroundOrStairOnTile(EntityUid gridUid, MapGridComponent grid, Vector2i tileIndices)
    {
        var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, tileIndices);
        while (anchored.MoveNext(out var anchoredUid))
        {
            if (_highGroundQuery.HasComp(anchoredUid.Value) || _stairQuery.HasComp(anchoredUid.Value))
                return true;
        }

        return false;
    }
}
