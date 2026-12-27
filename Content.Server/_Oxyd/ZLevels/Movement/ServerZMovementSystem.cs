using System.Numerics;
using Content.Server.Atmos.Components;
using Content.Server.Atmos.EntitySystems;
using Content.Shared.Atmos.Components;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared._Oxyd.ZLevels.Movement;
using Content.Shared.Climbing.Components;
using Content.Shared.DoAfter;
using Content.Shared.Ghost.Components;
using Content.Shared.Movement.Components;
using Content.Shared.Throwing;
using Robust.Shared.Audio;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Random;

namespace Content.Server._Oxyd.ZLevels.Movement;

/// <summary>
/// Authoritative server executor for gear-based Z-level movement (magboots wall climb, jetpack 0G travel,
/// zero-G floor push-off boost, climb-up onto Deck +1 tiles from climbed supports while looking up,
/// and slow drag-down onto climbables below).
/// </summary>
public sealed partial class ServerZMovementSystem : SharedZMovementSystem
{
    [Dependency] private GasTankSystem _gasTank = default!;
    [Dependency] private ThrowingSystem _throwing = default!;
    [Dependency] private IRobustRandom _random = default!;

    private EntityQuery<GasTankComponent> _gasTankQuery;

    private const float JetpackZMoveGasMultiplier = 3f;
    private const float UnroofedBoostThrowDistance = 4.5f;
    private const float UnroofedBoostThrowSpeed = 5.0f;

    public override void Initialize()
    {
        base.Initialize();

        _gasTankQuery = GetEntityQuery<GasTankComponent>();
    }

    [SubscribeLocalEvent]
    private void OnMoveUpAction(Entity<ZMovementComponent> ent, ref ZMoveUpActionEvent args)
    {
        if (args.Handled)
            return;

        args.Handled = TryInitiateZMove(ent.Owner, +1);
    }

    [SubscribeLocalEvent]
    private void OnMoveDownAction(Entity<ZMovementComponent> ent, ref ZMoveDownActionEvent args)
    {
        if (args.Handled)
            return;

        args.Handled = TryInitiateZMove(ent.Owner, -1);
    }

    [SubscribeNetworkEvent]
    private void OnZMoveRequest(ZMoveRequestEvent ev, EntitySessionEventArgs args)
    {
        if (args.SenderSession.AttachedEntity is not { Valid: true } entity)
            return;

        var deltaZ = Math.Clamp(ev.DeltaZ, -1, 1);
        if (deltaZ == 0)
            return;

        // Forward PageUp/PageDown cleanly to Ghost Z-level movement when the player is an observer ghost.
        if (GhostQuery.HasComp(entity))
        {
            if (deltaZ > 0)
            {
                var upEv = new GhostZUpActionEvent();
                RaiseLocalEvent(entity, upEv);
            }
            else
            {
                var downEv = new GhostZDownActionEvent();
                RaiseLocalEvent(entity, downEv);
            }

            return;
        }

        TryInitiateZMove(entity, deltaZ);
    }

    [SubscribeNetworkEvent]
    private void OnClimbUpTileRequest(ZClimbUpTileRequestEvent ev, EntitySessionEventArgs args)
    {
        if (args.SenderSession.AttachedEntity is not { Valid: true } user)
            return;

        var coords = GetCoordinates(ev.TargetCoordinates);
        TryStartSupportClimbUp(user, coords);
    }

    [SubscribeLocalEvent]
    private void OnZMoveDoAfter(Entity<ZMovementComponent> ent, ref ZMoveDoAfterEvent args)
    {
        if (args.Handled || args.Cancelled)
            return;

        args.Handled = true;

        if (args.TargetCoordinates is { } netTarget)
        {
            var coords = GetCoordinates(netTarget);
            if (!CanClimbUpOntoTile(ent.Owner, coords, out var targetMapCoords, out var reason))
            {
                if (!string.IsNullOrEmpty(reason))
                    Popup.PopupEntity(reason, ent.Owner, ent.Owner);
                return;
            }

            UnbuckleIfNeeded(ent.Owner);
            if (TryTransitionEntityToCoords(ent.Owner, targetMapCoords, deltaZ: 1))
            {
                Audio.PlayPvs(PushOffSound, ent.Owner);
                Popup.PopupEntity("You hoist yourself up onto the deck above.", ent.Owner, ent.Owner);
            }

            return;
        }

        if (args.Method == ZMoveMethod.Magboots)
        {
            if (!HasActiveMagboots(ent.Owner) || !HasAdjacentClimbableWall(ent.Owner, args.DeltaZ))
            {
                Popup.PopupEntity("Your magboots lose grip on the wall.", ent.Owner, ent.Owner);
                return;
            }

            if (TryExecuteVerticalStep(ent.Owner, args.DeltaZ, ZMoveMethod.Magboots, jetpackUid: null))
            {
                Audio.PlayPvs(MagbootsClimbSound, ent.Owner, AudioParams.Default.WithVariation(0.1f));
                Popup.PopupEntity(
                    args.DeltaZ > 0 ? "You climb up the wall with your magboots." : "You climb down the wall with your magboots.",
                    ent.Owner,
                    ent.Owner);
            }
        }
    }

    [SubscribeLocalEvent]
    private void OnClimbDownOntoClimbableDoAfter(Entity<ZMovementComponent> ent, ref ZClimbDownOntoClimbableDoAfterEvent args)
    {
        if (args.Handled || args.Cancelled)
            return;

        var target = GetEntity(args.SupportTarget);
        if (!target.Valid || TerminatingOrDeleted(target))
            return;

        args.Handled = true;

        if (!IsCrossZClimbDownCandidate(ent.Owner, ent.Owner, target))
            return;

        if (!XformQuery.TryComp(target, out var targetXform))
            return;

        var targetMapPos = TransformSys.GetMapCoordinates(targetXform);
        UnbuckleIfNeeded(ent.Owner);

        if (!TryTransitionEntityToCoords(ent.Owner, targetMapPos, deltaZ: -1))
            return;

        if (ClimbableQuery.HasComp(target) && ClimbingQuery.TryComp(ent.Owner, out var climbing))
        {
            Climb.ForciblySetClimbing(ent.Owner, target, climbing);
        }

        Audio.PlayPvs(PushOffSound, ent.Owner);
        Popup.PopupEntity("You slowly climb down onto the surface below.", ent.Owner, ent.Owner);
    }

    /// <summary>
    /// Initiates a gear/environment-based Z-level move (<c>+1</c> or <c>-1</c>) for <paramref name="user"/>.
    /// </summary>
    public bool TryInitiateZMove(EntityUid user, int deltaZ)
    {
        if (deltaZ != 1 && deltaZ != -1)
            return false;

        if (!ActionBlocker.CanMove(user) || MobState.IsIncapacitated(user) || Containers.IsEntityInContainer(user))
            return false;

        if (!XformQuery.TryComp(user, out var xform) || xform.MapUid is not { } curMapUid)
            return false;

        if (!ZLevels.TryGetMapOffset(curMapUid, deltaZ, out var targetMapUid) ||
            !MapQuery.TryComp(targetMapUid, out var targetMap))
        {
            Popup.PopupEntity(deltaZ > 0 ? "There is no Z-level above." : "There is no Z-level below.", user, user);
            return false;
        }

        var worldPos = TransformSys.GetWorldPosition(xform);
        var isWeightless = Gravity.IsWeightless(user) || !Gravity.EntityGridOrMapHaveGravity(user);

        // 1) Jetpack in space or non-gravity
        if (isWeightless && TryGetUsableJetpack(user, out var jetpackUid, out var jetpackComp, out var gasTank))
        {
            if (!CanPassVertically(xform.MapID, targetMap.MapId, worldPos, deltaZ, user, out var blockReason))
            {
                Popup.PopupEntity(blockReason, user, user);
                return false;
            }

            if (gasTank != null && jetpackComp != null && jetpackComp.MoleUsage > 0f)
                _gasTank.RemoveAir((jetpackUid, gasTank), jetpackComp.MoleUsage * JetpackZMoveGasMultiplier);

            if (TryExecuteVerticalStep(user, deltaZ, ZMoveMethod.Jetpack, jetpackUid))
            {
                Audio.PlayPvs(JetpackBoostSound, user, AudioParams.Default.WithVariation(0.15f));
                Popup.PopupEntity(
                    deltaZ > 0 ? "You fire your jetpack upward." : "You fire your jetpack downward.",
                    user,
                    user);
                return true;
            }

            return false;
        }

        // 2) Magboots wall climbing (up/down)
        if (HasActiveMagboots(user) && HasAdjacentClimbableWall(user, deltaZ))
        {
            if (!CanPassVertically(xform.MapID, targetMap.MapId, worldPos, deltaZ, user, out var blockReason))
            {
                Popup.PopupEntity(blockReason, user, user);
                return false;
            }

            var delay = ZMoveQuery.TryComp(user, out var moveComp) ? moveComp.MagbootsClimbDelay : 0.75f;
            var doAfterArgs = new DoAfterArgs(EntityManager, user, delay, new ZMoveDoAfterEvent(deltaZ, ZMoveMethod.Magboots), user)
            {
                BreakOnMove = true,
                BreakOnDamage = true,
                DuplicateCondition = DuplicateConditions.SameEvent,
            };

            if (DoAfter.TryStartDoAfter(doAfterArgs))
            {
                Audio.PlayPvs(MagbootsClimbSound, user, AudioParams.Default.WithVolume(-4f));
                Popup.PopupEntity(
                    deltaZ > 0 ? "You start climbing up the wall with your magboots..." : "You start climbing down the wall with your magboots...",
                    user,
                    user);
                return true;
            }

            return false;
        }

        // 3) No-gravity & floor below -> Boost up (random throw if no roof above to catch!)
        if (deltaZ > 0 && Gravity.IsWeightless(user) && HasSolidFloorOrSupportUnder(user))
        {
            if (!CanPassVertically(xform.MapID, targetMap.MapId, worldPos, +1, user, out var blockReason))
            {
                Popup.PopupEntity(blockReason, user, user);
                return false;
            }

            if (TryExecuteVerticalStep(user, +1, ZMoveMethod.ZeroGFloorBoost, jetpackUid: null))
            {
                Audio.PlayPvs(PushOffSound, user);

                // Check whether there is a roof above the new deck (z + 2) to catch onto.
                var newXform = Transform(user);
                var hasRoofAbove = HasRoofAbovePosition(newXform.MapUid, newXform.GridUid, TransformSys.GetWorldPosition(newXform));

                if (hasRoofAbove)
                {
                    if (PhysQuery.TryComp(user, out var body))
                        Physics.SetLinearVelocity(user, Vector2.Zero, body: body);

                    Popup.PopupEntity("You push off the floor and catch yourself on the roof above.", user, user);
                }
                else
                {
                    var randomDir = _random.NextAngle().ToVec();
                    _throwing.TryThrow(
                        user,
                        randomDir * UnroofedBoostThrowDistance,
                        baseThrowSpeed: UnroofedBoostThrowSpeed,
                        playSound: false,
                        recoil: false);
                    Popup.PopupEntity("You boost upward with no roof to catch and tumble into open space!", user, user);
                }

                return true;
            }

            return false;
        }

        var hint = deltaZ > 0
            ? "You need active magboots next to a wall, a jetpack in zero-G, a floor to boost off in zero-G, or to look up from a climbed table/chair."
            : "You need active magboots next to a wall, a jetpack in zero-G, or to click-drag yourself onto a climbable below.";
        Popup.PopupEntity(hint, user, user);
        return false;
    }

    /// <summary>
    /// Starts the DoAfter to climb up from an elevated support onto a clicked Deck <c>z + 1</c> tile while looking up.
    /// </summary>
    public bool TryStartSupportClimbUp(EntityUid user, EntityCoordinates targetCoords)
    {
        if (!CanClimbUpOntoTile(user, targetCoords, out _, out var reason))
        {
            if (!string.IsNullOrEmpty(reason))
                Popup.PopupEntity(reason, user, user);
            return false;
        }

        var delay = ZMoveQuery.TryComp(user, out var moveComp) ? moveComp.SupportClimbUpDelay : 1.0f;
        var doAfterArgs = new DoAfterArgs(
            EntityManager,
            user,
            delay,
            new ZMoveDoAfterEvent(+1, ZMoveMethod.None, GetNetCoordinates(targetCoords)),
            user)
        {
            BreakOnMove = true,
            BreakOnDamage = true,
            DuplicateCondition = DuplicateConditions.SameEvent,
        };

        if (!DoAfter.TryStartDoAfter(doAfterArgs))
            return false;

        Popup.PopupEntity("You reach up and begin climbing to the deck above...", user, user);
        return true;
    }

    private bool TryGetUsableJetpack(
        EntityUid user,
        out EntityUid jetpackUid,
        out JetpackComponent? jetpackComp,
        out GasTankComponent? gasTank)
    {
        jetpackUid = EntityUid.Invalid;
        jetpackComp = null;
        gasTank = null;

        // Fast path: actively enabled jetpack
        if (JetpackUserQuery.TryComp(user, out var jpUser) &&
            !TerminatingOrDeleted(jpUser.Jetpack) &&
            JetpackQuery.TryComp(jpUser.Jetpack, out var activeJp))
        {
            jetpackUid = jpUser.Jetpack;
            jetpackComp = activeJp;
            _gasTankQuery.TryComp(jetpackUid, out gasTank);
            if (gasTank == null || activeJp.MoleUsage <= 0f || gasTank.Air.TotalMoles >= activeJp.MoleUsage)
                return true;
        }

        // Secondary path: non-gravity grid where vanilla ToggleJetpack blocks activation on GravityComponent grids,
        // still allow wearing/holding a fueled jetpack to climb up/down in zero-G!
        foreach (var item in Inventory.GetHandOrInventoryEntities(user))
        {
            if (!JetpackQuery.TryComp(item, out var jp))
                continue;

            _gasTankQuery.TryComp(item, out var tank);
            if (tank == null || jp.MoleUsage <= 0f || tank.Air.TotalMoles >= jp.MoleUsage)
            {
                jetpackUid = item;
                jetpackComp = jp;
                gasTank = tank;
                return true;
            }
        }

        return false;
    }

    private bool CanPassVertically(
        MapId curMapId,
        MapId targetMapId,
        Vector2 worldPos,
        int deltaZ,
        EntityUid user,
        out string blockReason)
    {
        blockReason = string.Empty;

        if (deltaZ > 0)
        {
            if (!ZBallistic.IsWorldPosOpenDownward(targetMapId, worldPos))
            {
                blockReason = "A solid floor above blocks you from moving up here.";
                return false;
            }
        }
        else
        {
            if (!ZBallistic.IsWorldPosOpenDownward(curMapId, worldPos))
            {
                blockReason = "The solid floor beneath you blocks moving down here.";
                return false;
            }
        }

        if (IsDestinationBlockedByWall(targetMapId, worldPos, user))
        {
            blockReason = "A wall blocks the destination on that Z-level.";
            return false;
        }

        return true;
    }

    private bool HasRoofAbovePosition(EntityUid? mapUid, EntityUid? gridUid, Vector2 worldPos)
    {
        if (gridUid is { Valid: true } gUid && GridQuery.TryComp(gUid, out var grid))
        {
            var tile = Map.WorldToTile(gUid, grid, worldPos);
            if (ZLevels.HasSolidFloorAbove(gUid, tile))
                return true;
        }

        if (mapUid is { Valid: true } mUid &&
            ZLevels.TryGetMapOffset(mUid, +1, out var aboveMapUid) &&
            MapQuery.TryComp(aboveMapUid, out var aboveMapComp))
        {
            if (!ZBallistic.IsWorldPosOpenDownward(aboveMapComp.MapId, worldPos))
                return true;
        }

        return false;
    }

    private bool TryExecuteVerticalStep(EntityUid user, int deltaZ, ZMoveMethod method, EntityUid? jetpackUid)
    {
        if (!XformQuery.TryComp(user, out var xform) ||
            xform.MapUid is not { } oldMapUid ||
            !ZLevels.TryGetMapOffset(oldMapUid, deltaZ, out var targetMapUid) ||
            !MapQuery.TryComp(targetMapUid, out var targetMap))
        {
            return false;
        }

        var oldDepth = ZLevels.GetDepth(oldMapUid);
        var newDepth = oldDepth + deltaZ;

        var beforeEv = new ZLevelBeforeMapMoveEvent(oldMapUid, targetMapUid, oldDepth, newDepth);
        RaiseLocalEvent(user, ref beforeEv);
        if (beforeEv.Cancelled)
            return false;

        Vector2 savedVel = default;
        var hasBody = PhysQuery.TryComp(user, out var body);
        if (hasBody)
            savedVel = body!.LinearVelocity;

        var worldPos = TransformSys.GetWorldPosition(xform);
        var destinationPos = worldPos;

        // When climbing UP a wall with magboots onto a balcony/roof ledge, if the tile directly above
        // is open space but an adjacent tile on the target deck has solid walkable floor (e.g. top of
        // the wall just climbed), step cleanly onto that solid ledge so gravity does not drop the climber back down.
        if (method == ZMoveMethod.Magboots &&
            deltaZ > 0 &&
            ZBallistic.IsWorldPosOpenDownward(targetMap.MapId, worldPos) &&
            TryFindAdjacentWalkableLedge(targetMap.MapId, worldPos, user, out var ledgePos))
        {
            destinationPos = ledgePos;
        }

        if (xform.GridUid is { Valid: true } srcGrid &&
            xform.ParentUid == srcGrid &&
            ZLevels.TryGetDeckGridOffset(srcGrid, deltaZ, out var dstGrid))
        {
            if (destinationPos == worldPos)
                TransformSys.SetCoordinates(user, xform, new EntityCoordinates(dstGrid, xform.LocalPosition), xform.LocalRotation);
            else
                TransformSys.SetCoordinates(user, xform, Map.MapToGrid(dstGrid, new MapCoordinates(destinationPos, targetMap.MapId)), xform.LocalRotation);
        }
        else
        {
            TransformSys.SetMapCoordinates(user, new MapCoordinates(destinationPos, targetMap.MapId));
        }

        if (hasBody && body != null)
        {
            var targetVel = method == ZMoveMethod.Jetpack ? savedVel : Vector2.Zero;
            Physics.SetLinearVelocity(user, targetVel, body: body);
        }

        ResetZPhysicsAfterControlledMove(user, xform);

        var afterEv = new ZLevelAfterMapMoveEvent(oldMapUid, targetMapUid, oldDepth, newDepth);
        RaiseLocalEvent(user, ref afterEv);
        return true;
    }

    private bool TryFindAdjacentWalkableLedge(MapId targetMapId, Vector2 worldPos, EntityUid user, out Vector2 ledgeWorldPos)
    {
        ledgeWorldPos = worldPos;
        if (!Map.TryFindGridAt(targetMapId, worldPos, out var gridUid, out var grid))
            return false;

        var centerTile = Map.WorldToTile(gridUid, grid, worldPos);
        ReadOnlySpan<Vector2i> offsets =
        [
            new Vector2i(1, 0),
            new Vector2i(-1, 0),
            new Vector2i(0, 1),
            new Vector2i(0, -1),
        ];

        for (var i = 0; i < offsets.Length; i++)
        {
            var tile = centerTile + offsets[i];
            if (!Map.TryGetTileRef(gridUid, grid, tile, out var tileRef) ||
                Turf.IsTileOpenFloorZ(tileRef.Tile))
            {
                continue;
            }

            var candidateWorld = Map.GridTileToWorldPos(gridUid, grid, tile);
            if (!IsDestinationBlockedByWall(targetMapId, candidateWorld, user))
            {
                ledgeWorldPos = candidateWorld;
                return true;
            }
        }

        return false;
    }

    private bool TryTransitionEntityToCoords(EntityUid user, MapCoordinates targetMapPos, int deltaZ)
    {
        if (!XformQuery.TryComp(user, out var xform) ||
            xform.MapUid is not { } oldMapUid ||
            !Map.TryGetMap(targetMapPos.MapId, out var targetMapUid))
        {
            return false;
        }

        var oldDepth = ZLevels.GetDepth(oldMapUid);
        var newDepth = oldDepth + deltaZ;

        var beforeEv = new ZLevelBeforeMapMoveEvent(oldMapUid, targetMapUid.Value, oldDepth, newDepth);
        RaiseLocalEvent(user, ref beforeEv);
        if (beforeEv.Cancelled)
            return false;

        if (Map.TryFindGridAt(targetMapPos, out var dstGridUid, out _))
        {
            var localCoords = Map.MapToGrid(dstGridUid, targetMapPos);
            TransformSys.SetCoordinates(user, xform, localCoords, xform.LocalRotation);
        }
        else
        {
            TransformSys.SetMapCoordinates(user, targetMapPos);
        }

        if (PhysQuery.TryComp(user, out var body))
            Physics.SetLinearVelocity(user, Vector2.Zero, body: body);

        ResetZPhysicsAfterControlledMove(user, xform);

        var afterEv = new ZLevelAfterMapMoveEvent(oldMapUid, targetMapUid.Value, oldDepth, newDepth);
        RaiseLocalEvent(user, ref afterEv);
        return true;
    }

    private void ResetZPhysicsAfterControlledMove(EntityUid user, TransformComponent xform)
    {
        if (!ZPhysQuery.TryComp(user, out var zPhys))
            return;

        zPhys.LocalPosition = 0f;
        zPhys.Velocity = 0f;
        zPhys.DecksFallen = 0;
        zPhys.DescendingStair = false;
        zPhys.CachedStickyGround = false;
        zPhys.LastGridUid = xform.GridUid;
        if (xform.GridUid is { Valid: true } gUid && GridQuery.TryComp(gUid, out var grid))
            zPhys.LastTileIndices = Map.LocalToTile(gUid, grid, xform.Coordinates);
        Dirty(user, zPhys);
    }

    private void UnbuckleIfNeeded(EntityUid user)
    {
        if (BuckleQuery.TryComp(user, out var buckle) && buckle.Buckled)
            Buckle.TryUnbuckle((user, buckle), user, popup: false);
    }
}
