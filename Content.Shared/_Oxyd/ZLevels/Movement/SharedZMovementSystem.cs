using System.Numerics;
using Content.Shared._Oxyd.ZLevels.Combat;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared._Oxyd.ZLevels.LookUp;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.ActionBlocker;
using Content.Shared.Actions;
using Content.Shared.Buckle;
using Content.Shared.Buckle.Components;
using Content.Shared.Climbing.Components;
using Content.Shared.Climbing.Systems;
using Content.Shared.Clothing;
using Content.Shared.DoAfter;
using Content.Shared.DragDrop;
using Content.Shared.Ghost.Components;
using Content.Shared.Gravity;
using Content.Shared.Inventory;
using Content.Shared.Item.ItemToggle;
using Content.Shared.Maps;
using Content.Shared.Mobs.Systems;
using Content.Shared.Movement.Components;
using Content.Shared.Physics;
using Content.Shared.Popups;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Containers;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Network;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;

namespace Content.Shared._Oxyd.ZLevels.Movement;

/// <summary>
/// Shared gear-based Z-level movement validation and cross-Z climb-down drag-drop handling:
/// <list type="bullet">
///   <item>Magboots: climb adjacent walls up/down.</item>
///   <item>Jetpack: ascend/descend anywhere in space or non-gravity.</item>
///   <item>Zero-G floor push-off: boost up from a solid floor, catching a roof above or tumbling randomly if unroofed.</item>
///   <item>Gravity + climbed support (table/chair/climbable) + Look-Up: click a Deck +1 tile to climb up onto it.</item>
///   <item>Click-drag self from above onto a climbable/chair below an open tile to slowly climb down safely.</item>
/// </list>
/// </summary>
public abstract partial class SharedZMovementSystem : EntitySystem
{
    [Dependency] protected INetManager Net = default!;
    [Dependency] protected SharedActionsSystem Actions = default!;
    [Dependency] protected ActionBlockerSystem ActionBlocker = default!;
    [Dependency] protected SharedAudioSystem Audio = default!;
    [Dependency] protected SharedBuckleSystem Buckle = default!;
    [Dependency] protected ClimbSystem Climb = default!;
    [Dependency] protected SharedContainerSystem Containers = default!;
    [Dependency] protected SharedDoAfterSystem DoAfter = default!;
    [Dependency] protected SharedGravitySystem Gravity = default!;
    [Dependency] protected InventorySystem Inventory = default!;
    [Dependency] protected ItemToggleSystem ItemToggle = default!;
    [Dependency] protected EntityLookupSystem Lookup = default!;
    [Dependency] protected SharedMapSystem Map = default!;
    [Dependency] protected MobStateSystem MobState = default!;
    [Dependency] protected SharedPhysicsSystem Physics = default!;
    [Dependency] protected SharedPopupSystem Popup = default!;
    [Dependency] protected SharedTransformSystem TransformSys = default!;
    [Dependency] protected TurfSystem Turf = default!;
    [Dependency] protected SharedZBallisticSystem ZBallistic = default!;
    [Dependency] protected SharedZLevelsSystem ZLevels = default!;
    [Dependency] protected SharedZPhysicsSystem ZPhysics = default!;

    protected EntityQuery<ZMovementComponent> ZMoveQuery;
    protected EntityQuery<ZLookUpComponent> ZLookUpQuery;
    protected EntityQuery<ZPhysicsComponent> ZPhysQuery;
    protected EntityQuery<ClimbingComponent> ClimbingQuery;
    protected EntityQuery<ClimbableComponent> ClimbableQuery;
    protected EntityQuery<BuckleComponent> BuckleQuery;
    protected EntityQuery<StrapComponent> StrapQuery;
    protected EntityQuery<GhostComponent> GhostQuery;
    protected EntityQuery<JetpackUserComponent> JetpackUserQuery;
    protected EntityQuery<JetpackComponent> JetpackQuery;
    protected EntityQuery<MagbootsComponent> MagbootsQuery;
    protected EntityQuery<PhysicsComponent> PhysQuery;
    protected EntityQuery<FixturesComponent> FixturesQuery;
    protected EntityQuery<MapGridComponent> GridQuery;
    protected EntityQuery<MapComponent> MapQuery;
    protected EntityQuery<MetaDataComponent> MetaQuery;
    protected EntityQuery<TransformComponent> XformQuery;

    public const float WallClimbCheckRadius = 1.15f;
    public const float SupportClimbUpMaxRange = 1.85f;
    public const float ClimbDownDragMaxRange = 1.85f;

    protected static readonly SoundSpecifier MagbootsClimbSound = new SoundPathSpecifier("/Audio/Effects/metal_scrape1.ogg");
    protected static readonly SoundSpecifier JetpackBoostSound = new SoundPathSpecifier("/Audio/Effects/spray.ogg");
    protected static readonly SoundSpecifier PushOffSound = new SoundPathSpecifier("/Audio/Effects/thudswoosh.ogg");

    private static readonly Vector2i[] AdjacentLedgeOffsets =
    {
        new Vector2i(1, 0),
        new Vector2i(-1, 0),
        new Vector2i(0, 1),
        new Vector2i(0, -1),
    };

    private readonly HashSet<EntityUid> _wallScanScratch = new();

    public override void Initialize()
    {
        base.Initialize();

        ZMoveQuery = GetEntityQuery<ZMovementComponent>();
        ZLookUpQuery = GetEntityQuery<ZLookUpComponent>();
        ZPhysQuery = GetEntityQuery<ZPhysicsComponent>();
        ClimbingQuery = GetEntityQuery<ClimbingComponent>();
        ClimbableQuery = GetEntityQuery<ClimbableComponent>();
        BuckleQuery = GetEntityQuery<BuckleComponent>();
        StrapQuery = GetEntityQuery<StrapComponent>();
        GhostQuery = GetEntityQuery<GhostComponent>();
        JetpackUserQuery = GetEntityQuery<JetpackUserComponent>();
        JetpackQuery = GetEntityQuery<JetpackComponent>();
        MagbootsQuery = GetEntityQuery<MagbootsComponent>();
        PhysQuery = GetEntityQuery<PhysicsComponent>();
        FixturesQuery = GetEntityQuery<FixturesComponent>();
        GridQuery = GetEntityQuery<MapGridComponent>();
        MapQuery = GetEntityQuery<MapComponent>();
        MetaQuery = GetEntityQuery<MetaDataComponent>();
        XformQuery = GetEntityQuery<TransformComponent>();

        SubscribeAllEvent<ZMoveRequestEvent>(OnZMoveRequest);
        SubscribeAllEvent<ZClimbUpTileRequestEvent>(OnClimbUpTileRequest);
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
            TryForwardGhostZMove(entity, deltaZ);
            return;
        }

        TryInitiateZMove(entity, deltaZ);
    }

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
                    Popup.PopupPredicted(reason, ent.Owner, ent.Owner);
                return;
            }

            UnbuckleIfNeeded(ent.Owner);
            if (TryTransitionEntityToCoords(ent.Owner, targetMapCoords, deltaZ: 1))
            {
                Audio.PlayPredicted(PushOffSound, ent.Owner, ent.Owner);
                Popup.PopupPredicted("You hoist yourself up onto the deck above.", ent.Owner, ent.Owner);
            }

            return;
        }

        if (args.Method == ZMoveMethod.Magboots)
        {
            if (!HasActiveMagboots(ent.Owner) || !HasAdjacentClimbableWall(ent.Owner, args.DeltaZ))
            {
                Popup.PopupPredicted("Your magboots lose grip on the wall.", ent.Owner, ent.Owner);
                return;
            }

            if (TryExecuteVerticalStep(ent.Owner, args.DeltaZ, ZMoveMethod.Magboots, jetpackUid: null))
            {
                Audio.PlayPredicted(MagbootsClimbSound, ent.Owner, ent.Owner, AudioParams.Default.WithVariation(0.1f));
                Popup.PopupPredicted(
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

        Audio.PlayPredicted(PushOffSound, ent.Owner, ent.Owner);
        Popup.PopupPredicted("You slowly climb down onto the surface below.", ent.Owner, ent.Owner);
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
            Popup.PopupPredicted(deltaZ > 0 ? "There is no Z-level above." : "There is no Z-level below.", user, user);
            return false;
        }

        var worldPos = TransformSys.GetWorldPosition(xform);
        var isWeightless = Gravity.IsWeightless(user) || !Gravity.EntityGridOrMapHaveGravity(user);

        // 1) Jetpack in space or non-gravity
        if (isWeightless && TryGetAndConsumeJetpack(user, out var jetpackUid))
        {
            if (!CanPassVertically(xform.MapID, targetMap.MapId, worldPos, deltaZ, user, out var blockReason))
            {
                Popup.PopupPredicted(blockReason, user, user);
                return false;
            }

            if (TryExecuteVerticalStep(user, deltaZ, ZMoveMethod.Jetpack, jetpackUid))
            {
                Audio.PlayPredicted(JetpackBoostSound, user, user, AudioParams.Default.WithVariation(0.15f));
                Popup.PopupPredicted(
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
                Popup.PopupPredicted(blockReason, user, user);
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
                Audio.PlayPredicted(MagbootsClimbSound, user, user, AudioParams.Default.WithVolume(-4f));
                Popup.PopupPredicted(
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
                Popup.PopupPredicted(blockReason, user, user);
                return false;
            }

            if (TryExecuteVerticalStep(user, +1, ZMoveMethod.ZeroGFloorBoost, jetpackUid: null))
            {
                Audio.PlayPredicted(PushOffSound, user, user);

                // Check whether there is a roof above the new deck (z + 2) to catch onto.
                var newXform = Transform(user);
                var hasRoofAbove = HasRoofAbovePosition(newXform.MapUid, newXform.GridUid, TransformSys.GetWorldPosition(newXform));

                if (hasRoofAbove)
                {
                    if (PhysQuery.TryComp(user, out var body))
                        Physics.SetLinearVelocity(user, Vector2.Zero, body: body);

                    Popup.PopupPredicted("You push off the floor and catch yourself on the roof above.", user, user);
                }
                else
                {
                    OnUnroofedZeroGBoost(user);
                    Popup.PopupPredicted("You boost upward with no roof to catch and tumble into open space!", user, user);
                }

                return true;
            }

            return false;
        }

        var hint = deltaZ > 0
            ? "You need active magboots next to a wall, a jetpack in zero-G, a floor to boost off in zero-G, or to look up from a climbed table/chair."
            : "You need active magboots next to a wall, a jetpack in zero-G, or to click-drag yourself onto a climbable below.";
        Popup.PopupPredicted(hint, user, user);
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
                Popup.PopupPredicted(reason, user, user);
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

        Popup.PopupPredicted("You reach up and begin climbing to the deck above...", user, user);
        return true;
    }

    protected virtual bool TryForwardGhostZMove(EntityUid entity, int deltaZ) => false;

    protected virtual bool TryGetAndConsumeJetpack(EntityUid user, out EntityUid jetpackUid)
    {
        jetpackUid = EntityUid.Invalid;

        if (JetpackUserQuery.TryComp(user, out var jpUser) &&
            !TerminatingOrDeleted(jpUser.Jetpack) &&
            JetpackQuery.HasComp(jpUser.Jetpack))
        {
            jetpackUid = jpUser.Jetpack;
            return true;
        }

        foreach (var item in Inventory.GetHandOrInventoryEntities(user))
        {
            if (JetpackQuery.HasComp(item))
            {
                jetpackUid = item;
                return true;
            }
        }

        return false;
    }

    protected virtual void OnUnroofedZeroGBoost(EntityUid user) { }

    protected bool CanPassVertically(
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

    protected bool HasRoofAbovePosition(EntityUid? mapUid, EntityUid? gridUid, Vector2 worldPos)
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

    protected bool TryExecuteVerticalStep(EntityUid user, int deltaZ, ZMoveMethod method, EntityUid? jetpackUid)
    {
        if (!XformQuery.TryComp(user, out var xform) ||
            xform.MapUid is not { } oldMapUid ||
            !ZLevels.TryGetMapOffset(oldMapUid, deltaZ, out var targetMapUid) ||
            !MapQuery.TryComp(targetMapUid, out var targetMap))
        {
            return false;
        }

        EntityUid? dstGridCandidate = null;
        if (xform.GridUid is { Valid: true } srcGridCheck &&
            xform.ParentUid == srcGridCheck &&
            ZLevels.TryGetDeckGridOffset(srcGridCheck, deltaZ, out var resolvedDstGrid))
        {
            dstGridCandidate = resolvedDstGrid;
        }

        if (!Net.IsServer && !CanPredictZTransition(user, targetMapUid, dstGridCandidate))
            return false;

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

        if (method == ZMoveMethod.Magboots &&
            deltaZ > 0 &&
            ZBallistic.IsWorldPosOpenDownward(targetMap.MapId, worldPos) &&
            TryFindAdjacentWalkableLedge(targetMap.MapId, worldPos, user, out var ledgePos))
        {
            destinationPos = ledgePos;
        }

        if (dstGridCandidate is { Valid: true } dstGrid)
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

    protected bool TryFindAdjacentWalkableLedge(MapId targetMapId, Vector2 worldPos, EntityUid user, out Vector2 ledgeWorldPos)
    {
        ledgeWorldPos = worldPos;
        if (!Map.TryFindGridAt(targetMapId, worldPos, out var gridUid, out var grid))
            return false;

        var centerTile = Map.WorldToTile(gridUid, grid, worldPos);

        for (var i = 0; i < AdjacentLedgeOffsets.Length; i++)
        {
            var tile = centerTile + AdjacentLedgeOffsets[i];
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

    protected bool TryTransitionEntityToCoords(EntityUid user, MapCoordinates targetMapPos, int deltaZ)
    {
        if (!XformQuery.TryComp(user, out var xform) ||
            xform.MapUid is not { } oldMapUid ||
            !Map.TryGetMap(targetMapPos.MapId, out var targetMapUid))
        {
            return false;
        }

        EntityUid? dstGridCandidate = null;
        if (Map.TryFindGridAt(targetMapPos, out var foundGridUid, out _))
            dstGridCandidate = foundGridUid;

        if (!Net.IsServer && !CanPredictZTransition(user, targetMapUid.Value, dstGridCandidate))
            return false;

        var oldDepth = ZLevels.GetDepth(oldMapUid);
        var newDepth = oldDepth + deltaZ;

        var beforeEv = new ZLevelBeforeMapMoveEvent(oldMapUid, targetMapUid.Value, oldDepth, newDepth);
        RaiseLocalEvent(user, ref beforeEv);
        if (beforeEv.Cancelled)
            return false;

        if (dstGridCandidate is { Valid: true } dstGridUid)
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

    protected bool CanPredictZTransition(EntityUid user, EntityUid targetMapUid, EntityUid? targetGridUid)
    {
        if (!PhysQuery.TryComp(user, out var body) || !body.Predict)
            return false;

        if (!Exists(targetMapUid) ||
            !MapQuery.TryComp(targetMapUid, out var targetMap) ||
            targetMap.MapId == MapId.Nullspace)
        {
            return false;
        }

        if (targetGridUid is { Valid: true } gridUid)
        {
            if (TerminatingOrDeleted(gridUid) ||
                !XformQuery.TryComp(gridUid, out var gridXform) ||
                gridXform.MapID == MapId.Nullspace ||
                !MetaQuery.TryComp(gridUid, out var gridMeta) ||
                (gridMeta.Flags & MetaDataFlags.Detached) != 0)
            {
                return false;
            }
        }

        return true;
    }

    protected void ResetZPhysicsAfterControlledMove(EntityUid user, TransformComponent xform)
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

    protected void UnbuckleIfNeeded(EntityUid user)
    {
        if (BuckleQuery.TryComp(user, out var buckle) && buckle.Buckled)
            Buckle.TryUnbuckle((user, buckle), user, popup: false);
    }

    [SubscribeLocalEvent]
    private void OnMapInit(Entity<ZMovementComponent> ent, ref MapInitEvent args)
    {
        if (GhostQuery.HasComp(ent.Owner))
            return;

        Actions.AddAction(ent.Owner, ref ent.Comp.MoveUpActionEntity, ent.Comp.MoveUpAction);
        Actions.AddAction(ent.Owner, ref ent.Comp.MoveDownActionEntity, ent.Comp.MoveDownAction);
        Dirty(ent);
    }

    [SubscribeLocalEvent]
    private void OnShutdown(Entity<ZMovementComponent> ent, ref ComponentShutdown args)
    {
        Actions.RemoveAction(ent.Owner, ent.Comp.MoveUpActionEntity);
        Actions.RemoveAction(ent.Owner, ent.Comp.MoveDownActionEntity);
    }

    [SubscribeLocalEvent]
    private void OnCanDropOntoCrossZSupport(Entity<TransformComponent> ent, ref CanDropTargetEvent args)
    {
        if (args.Handled && args.CanDrop)
            return;

        if (!IsCrossZClimbDownCandidate(args.User, args.Dragged, ent.Owner))
            return;

        args.CanDrop = true;
        args.Handled = true;
    }

    [SubscribeLocalEvent]
    private void OnDragDropOntoCrossZSupport(Entity<TransformComponent> ent, ref DragDropTargetEvent args)
    {
        if (args.Handled)
            return;

        if (!IsCrossZClimbDownCandidate(args.User, args.Dragged, ent.Owner))
            return;

        args.Handled = StartClimbDownOntoSupport(args.User, ent.Owner);
    }

    /// <summary>
    /// Returns true if <paramref name="user"/> is dragging themselves from Deck <c>z</c> onto a visible
    /// <see cref="ClimbableComponent"/> or <see cref="StrapComponent"/> on Deck <c>z - 1</c> through an open floor cutout.
    /// </summary>
    public bool IsCrossZClimbDownCandidate(EntityUid user, EntityUid dragged, EntityUid target)
    {
        if (user != dragged || target == user)
            return false;

        if (!ClimbableQuery.HasComp(target) && !StrapQuery.HasComp(target))
            return false;

        if (!XformQuery.TryComp(user, out var userXform) ||
            !XformQuery.TryComp(target, out var targetXform) ||
            userXform.MapUid is not { } userMapUid ||
            targetXform.MapUid is not { } targetMapUid)
        {
            return false;
        }

        if (userMapUid == targetMapUid)
            return false;

        if (!ZLevels.TryGetMapOffset(userMapUid, -1, out var mapBelowUid) || mapBelowUid != targetMapUid)
            return false;

        if (!ActionBlocker.CanMove(user) || Containers.IsEntityInContainer(user))
            return false;

        var userPos = TransformSys.GetWorldPosition(userXform);
        var targetPos = TransformSys.GetWorldPosition(targetXform);
        if (Vector2.DistanceSquared(userPos, targetPos) > ClimbDownDragMaxRange * ClimbDownDragMaxRange)
            return false;

        // Require open floor above the target on the user's deck so players cannot phase through solid flooring.
        if (!ZBallistic.IsWorldPosOpenDownward(userXform.MapID, targetPos) &&
            !ZBallistic.IsWorldPosOpenDownward(userXform.MapID, userPos))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Returns true if <paramref name="user"/> has equipped and activated <see cref="MagbootsComponent"/>.
    /// </summary>
    public bool HasActiveMagboots(EntityUid user)
    {
        var slots = Inventory.GetSlotEnumerator(user, SlotFlags.WITHOUT_POCKET);
        while (slots.NextItem(out var item))
        {
            if (MagbootsQuery.HasComp(item) && ItemToggle.IsActivated(item))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Returns true if <paramref name="user"/> is currently climbed on top of a table/climbable
    /// or standing/buckled on a chair/stool support.
    /// </summary>
    public bool IsOnClimbSupport(EntityUid user)
    {
        if (ClimbingQuery.TryComp(user, out var climbing) && climbing.IsClimbing)
            return true;

        if (BuckleQuery.TryComp(user, out var buckle) &&
            buckle.Buckled &&
            buckle.BuckledTo is { Valid: true } buckledTo &&
            StrapQuery.HasComp(buckledTo))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Returns true if there is an adjacent full-height static wall/structure within <see cref="WallClimbCheckRadius"/>
    /// on either the user's current deck or target deck that magboots can grip while climbing vertically.
    /// </summary>
    public bool HasAdjacentClimbableWall(EntityUid user, int deltaZ)
    {
        if (!XformQuery.TryComp(user, out var xform) || xform.MapUid is not { } curMapUid)
            return false;

        var worldPos = TransformSys.GetWorldPosition(xform);
        if (HasWallNearWorldPos(xform.MapID, worldPos, user))
            return true;

        if (ZLevels.TryGetMapOffset(curMapUid, deltaZ, out var targetMapUid) &&
            MapQuery.TryComp(targetMapUid, out var targetMap))
        {
            if (HasWallNearWorldPos(targetMap.MapId, worldPos, user))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Returns true if the user has a solid floor tile or solid full-tile entity support directly beneath them.
    /// </summary>
    public bool HasSolidFloorOrSupportUnder(EntityUid user)
    {
        if (!XformQuery.TryComp(user, out var xform))
            return false;

        var worldPos = TransformSys.GetWorldPosition(xform);
        if (!ZBallistic.IsWorldPosOpenDownward(xform.MapID, worldPos))
            return true;

        if (xform.GridUid is { Valid: true } gridUid && GridQuery.TryComp(gridUid, out var grid))
        {
            var tile = Map.LocalToTile(gridUid, grid, xform.Coordinates);
            if (ZPhysics.HasSolidEntitySupportBelowTile(gridUid, tile, user))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Returns true if a solid impassable wall blocks standing at <paramref name="worldPos"/> on <paramref name="mapId"/>.
    /// </summary>
    public bool IsDestinationBlockedByWall(MapId mapId, Vector2 worldPos, EntityUid excludeUid)
    {
        _wallScanScratch.Clear();
        var box = Box2.CenteredAround(worldPos, new Vector2(0.55f, 0.55f));
        Lookup.GetEntitiesIntersecting(mapId, box, _wallScanScratch, LookupFlags.Static);

        foreach (var ent in _wallScanScratch)
        {
            if (ent == excludeUid || TerminatingOrDeleted(ent))
                continue;

            if (!PhysQuery.TryComp(ent, out var phys) || !phys.CanCollide || phys.BodyType != BodyType.Static)
                continue;

            if (!FixturesQuery.TryComp(ent, out var fixtures))
                continue;

            foreach (var fix in fixtures.Fixtures.Values)
            {
                if (fix.Hard && (fix.CollisionLayer & (int) CollisionGroup.Impassable) != 0)
                {
                    _wallScanScratch.Clear();
                    return true;
                }
            }
        }

        _wallScanScratch.Clear();
        return false;
    }

    /// <summary>
    /// Validates whether <paramref name="user"/> (in gravity, on a climbed support, looking up)
    /// can climb up onto <paramref name="targetCoords"/> on Deck <c>z + 1</c>.
    /// </summary>
    public bool CanClimbUpOntoTile(EntityUid user, EntityCoordinates targetCoords, out MapCoordinates targetMapCoords, out string? failReason)
    {
        targetMapCoords = default;
        failReason = null;

        if (!XformQuery.TryComp(user, out var userXform) || userXform.MapUid is not { } curMapUid)
        {
            failReason = "Invalid position.";
            return false;
        }

        if (!ActionBlocker.CanMove(user) || MobState.IsIncapacitated(user) || Containers.IsEntityInContainer(user))
            return false;

        if (Gravity.IsWeightless(user))
        {
            failReason = "Use zero-G boost or a jetpack in weightlessness.";
            return false;
        }

        if (!ZLookUpQuery.TryComp(user, out var lookUp) || !lookUp.Active)
            return false;

        if (!IsOnClimbSupport(user))
        {
            failReason = "Climb onto a table, chair, or support first.";
            return false;
        }

        if (!ZLevels.TryGetMapOffset(curMapUid, 1, out var mapAboveUid) ||
            !MapQuery.TryComp(mapAboveUid, out var mapAbove))
        {
            failReason = "There is no Z-level above.";
            return false;
        }

        targetMapCoords = TransformSys.ToMapCoordinates(targetCoords);
        if (targetMapCoords.MapId != mapAbove.MapId)
            return false;

        var userPos = TransformSys.GetWorldPosition(userXform);
        if (Vector2.Distance(userPos, targetMapCoords.Position) > SupportClimbUpMaxRange)
        {
            failReason = "That tile above is too far to reach.";
            return false;
        }

        // Must have an open vertical passage above the player (or halfway) so they aren't phasing through a sealed ceiling!
        var midPos = (userPos + targetMapCoords.Position) * 0.5f;
        if (!ZBallistic.IsWorldPosOpenDownward(mapAbove.MapId, userPos) &&
            !ZBallistic.IsWorldPosOpenDownward(mapAbove.MapId, midPos))
        {
            failReason = "A solid ceiling blocks climbing up there.";
            return false;
        }

        // Target tile above must have a solid floor/ledge to hoist onto and must not be inside a wall.
        if (ZBallistic.IsWorldPosOpenDownward(mapAbove.MapId, targetMapCoords.Position))
        {
            failReason = "There is no solid ledge at that spot to climb onto.";
            return false;
        }

        if (IsDestinationBlockedByWall(mapAbove.MapId, targetMapCoords.Position, user))
        {
            failReason = "Something solid is blocking that spot above.";
            return false;
        }

        return true;
    }

    protected bool StartClimbDownOntoSupport(EntityUid user, EntityUid target)
    {
        var delay = ZMoveQuery.TryComp(user, out var moveComp) ? moveComp.ClimbDownOntoSupportDelay : 1.5f;
        // Omit target on DoAfterArgs because target resides on Deck z - 1 (different MapId), which
        // would fail SharedDoAfterSystem's same-map DistanceThreshold check; instead store SupportTarget
        // on the event and validate cross-Z geometry via IsCrossZClimbDownCandidate on completion.
        var args = new DoAfterArgs(
            EntityManager,
            user,
            delay,
            new ZClimbDownOntoClimbableDoAfterEvent(GetNetEntity(target)),
            user)
        {
            BreakOnMove = true,
            BreakOnDamage = true,
            DuplicateCondition = DuplicateConditions.SameEvent,
        };

        if (!DoAfter.TryStartDoAfter(args))
            return false;

        Popup.PopupPredicted("You begin carefully climbing down...", user, user);
        return true;
    }

    private bool HasWallNearWorldPos(MapId mapId, Vector2 worldPos, EntityUid excludeUid)
    {
        _wallScanScratch.Clear();
        var box = Box2.CenteredAround(worldPos, new Vector2(WallClimbCheckRadius * 2f, WallClimbCheckRadius * 2f));
        Lookup.GetEntitiesIntersecting(mapId, box, _wallScanScratch, LookupFlags.Static);

        foreach (var ent in _wallScanScratch)
        {
            if (ent == excludeUid || TerminatingOrDeleted(ent))
                continue;

            if (!PhysQuery.TryComp(ent, out var phys) || !phys.CanCollide || phys.BodyType != BodyType.Static)
                continue;

            if (!FixturesQuery.TryComp(ent, out var fixtures))
                continue;

            foreach (var fix in fixtures.Fixtures.Values)
            {
                if (fix.Hard && (fix.CollisionLayer & (int) CollisionGroup.Impassable) != 0)
                {
                    _wallScanScratch.Clear();
                    return true;
                }
            }
        }

        _wallScanScratch.Clear();
        return false;
    }
}
