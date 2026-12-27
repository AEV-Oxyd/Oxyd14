using System.Numerics;
using Content.Shared._Oxyd.ZLevels.Combat;
using Content.Shared._Oxyd.ZLevels.Components;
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
    protected EntityQuery<TransformComponent> XformQuery;

    public const float WallClimbCheckRadius = 1.15f;
    public const float SupportClimbUpMaxRange = 1.85f;
    public const float ClimbDownDragMaxRange = 1.85f;

    protected static readonly SoundSpecifier MagbootsClimbSound = new SoundPathSpecifier("/Audio/Effects/metal_scrape1.ogg");
    protected static readonly SoundSpecifier JetpackBoostSound = new SoundPathSpecifier("/Audio/Effects/spray.ogg");
    protected static readonly SoundSpecifier PushOffSound = new SoundPathSpecifier("/Audio/Effects/thudswoosh.ogg");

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
        XformQuery = GetEntityQuery<TransformComponent>();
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
