using System.Numerics;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared._Oxyd.ZLevels.LookUp;
using Content.Shared._Oxyd.ZLevels.Stairs;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Examine;
using Content.Shared.Ghost.Components;
using Content.Shared.Interaction;
using Content.Shared.Popups;
using Content.Shared.Verbs;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Network;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;

namespace Content.Shared._Oxyd.ZLevels.Ladders;

/// <summary>
/// Describes an active 3-tile ladder preview for a player standing on/at a linked ladder.
/// </summary>
public readonly record struct LadderPreviewInfo(
    EntityUid LadderUid,
    EntityUid TargetLadderUid,
    Vector2 LadderWorldPos,
    EntityUid TargetMapUid,
    MapId TargetMapId,
    EntityUid TargetGridUid,
    int TargetDepth,
    int DeltaZ,
    float Radius);

/// <summary>
/// Auto-links aligned <see cref="ZLadderComponent"/> entities across adjacent decks of a
/// <see cref="MultiZGridComponent"/>, handles climbing up and down via interaction and verbs,
/// and provides 3-tile adjacent-deck peeking and cross-Z shooting/throwing through ladders.
/// </summary>
public sealed partial class SharedZLadderSystem : EntitySystem
{
    [Dependency] private INetManager _net = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedPhysicsSystem _physics = default!;
    [Dependency] private SharedAudioSystem _audio = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private SharedZLevelsSystem _zLevels = default!;
    [Dependency] private SharedZStairSystem _stairs = default!;

    private EntityQuery<ZLadderComponent> _ladderQuery;
    private EntityQuery<ZLadderPeekerComponent> _peekerQuery;
    private EntityQuery<ZLookUpComponent> _lookUpQuery;
    private EntityQuery<ZPhysicsComponent> _zPhysQuery;
    private EntityQuery<PhysicsComponent> _physQuery;
    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<MapComponent> _mapQuery;
    private EntityQuery<MetaDataComponent> _metaQuery;
    private EntityQuery<TransformComponent> _xformQuery;
    private EntityQuery<GhostComponent> _ghostQuery;

    public const float LadderPreviewRadius = 3.0f;
    public const float LadderShootRadius = 1.5f;
    public const float LadderSitProximity = 0.85f;
    public const float LadderSelfClickDeadzone = 0.35f;
    public const float LadderSelfClickTileHalfExtent = 0.5f;
    public const float LadderCrossZActionMaxRange = 3.6f;
    public const float LadderPairedClickMaxRange = 1.55f;

    public override void Initialize()
    {
        base.Initialize();

        _ladderQuery = GetEntityQuery<ZLadderComponent>();
        _peekerQuery = GetEntityQuery<ZLadderPeekerComponent>();
        _lookUpQuery = GetEntityQuery<ZLookUpComponent>();
        _zPhysQuery = GetEntityQuery<ZPhysicsComponent>();
        _physQuery = GetEntityQuery<PhysicsComponent>();
        _gridQuery = GetEntityQuery<MapGridComponent>();
        _mapQuery = GetEntityQuery<MapComponent>();
        _metaQuery = GetEntityQuery<MetaDataComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
        _ghostQuery = GetEntityQuery<GhostComponent>();
    }

    [SubscribeLocalEvent]
    private void OnLadderStartup(Entity<ZLadderComponent> ent, ref ComponentStartup args)
    {
        TryAutoLink(ent);
    }

    [SubscribeLocalEvent]
    private void OnLadderShutdown(Entity<ZLadderComponent> ent, ref ComponentShutdown args)
    {
        UnlinkAll(ent);
    }

    [SubscribeLocalEvent]
    private void OnLadderAnchorChanged(Entity<ZLadderComponent> ent, ref AnchorStateChangedEvent args)
    {
        if (args.Anchored)
            TryAutoLink(ent);
        else
            UnlinkAll(ent);
    }

    [SubscribeLocalEvent]
    private void OnMultiZDeckChanged(ref MultiZGridDeckChangedEvent args)
    {
        var query = EntityQueryEnumerator<ZLadderComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var ladder, out var xform))
        {
            if (xform.GridUid == args.DeckGridUid && xform.Anchored)
                TryAutoLink((uid, ladder));
        }
    }

    [SubscribeLocalEvent]
    private void OnActivate(Entity<ZLadderComponent> ent, ref ActivateInWorldEvent args)
    {
        if (args.Handled)
            return;

        args.Handled = TryClimbDefault(args.User, ent);
    }

    [SubscribeLocalEvent]
    private void OnAfterInteractUsing(Entity<ZLadderComponent> ent, ref AfterInteractUsingEvent args)
    {
        if (args.Handled || !args.CanReach)
            return;

        args.Handled = TryClimbDefault(args.User, ent);
    }

    private bool TryClimbDefault(EntityUid user, Entity<ZLadderComponent> ent)
    {
        // Default activation prefers climbing up when both directions exist, otherwise whichever direction is linked.
        if (CanClimb(ent.Comp, +1))
            return TryClimb(user, ent, +1);

        if (CanClimb(ent.Comp, -1))
            return TryClimb(user, ent, -1);

        return false;
    }

    [SubscribeLocalEvent]
    private void OnGetInteractionVerbs(Entity<ZLadderComponent> ent, ref GetVerbsEvent<InteractionVerb> args)
    {
        var isGhost = _ghostQuery.HasComp(args.User);
        if (!isGhost && (!args.CanAccess || !args.CanInteract))
            return;

        var user = args.User;

        if (CanClimb(ent.Comp, +1))
        {
            args.Verbs.Add(new InteractionVerb
            {
                Text = "Climb Up",
                Priority = 2,
                Act = () => TryClimb(user, ent, +1),
            });
        }

        if (CanClimb(ent.Comp, -1))
        {
            args.Verbs.Add(new InteractionVerb
            {
                Text = "Climb Down",
                Priority = 1,
                Act = () => TryClimb(user, ent, -1),
            });
        }

        if (CanClimb(ent.Comp, +1) && CanClimb(ent.Comp, -1))
        {
            var curPref = _peekerQuery.TryComp(user, out var peeker) ? peeker.PreferredPeekDir : (sbyte) -1;
            var nextDir = curPref > 0 ? (sbyte) -1 : (sbyte) 1;
            args.Verbs.Add(new InteractionVerb
            {
                Text = nextDir > 0 ? "Peek Up Through Ladder" : "Peek Down Through Ladder",
                Priority = 0,
                Act = () =>
                {
                    var p = EnsureComp<ZLadderPeekerComponent>(user);
                    p.PreferredPeekDir = nextDir;
                    Dirty(user, p);
                },
            });
        }
    }

    [SubscribeLocalEvent]
    private void OnGetAlternativeVerbs(Entity<ZLadderComponent> ent, ref GetVerbsEvent<AlternativeVerb> args)
    {
        var isGhost = _ghostQuery.HasComp(args.User);
        if (!isGhost && (!args.CanAccess || !args.CanInteract))
            return;

        var user = args.User;

        // Alt-click provides instant Climb Down when both up and down exist (or Climb Up if only up exists).
        if (CanClimb(ent.Comp, -1))
        {
            args.Verbs.Add(new AlternativeVerb
            {
                Text = "Climb Down",
                Priority = 2,
                Act = () => TryClimb(user, ent, -1),
            });
        }
        else if (CanClimb(ent.Comp, +1))
        {
            args.Verbs.Add(new AlternativeVerb
            {
                Text = "Climb Up",
                Priority = 1,
                Act = () => TryClimb(user, ent, +1),
            });
        }
    }

    [SubscribeLocalEvent]
    private void OnExamined(Entity<ZLadderComponent> ent, ref ExaminedEvent args)
    {
        var up = CanClimb(ent.Comp, +1);
        var down = CanClimb(ent.Comp, -1);

        if (up && down)
            args.PushText("Connects both the deck above and the deck below. Activate to climb up, Alt-click or use verbs to climb down.");
        else if (up)
            args.PushText("Leads up to the deck above.");
        else if (down)
            args.PushText("Leads down to the deck below.");
        else
            args.PushText("Not connected to any adjacent deck.");
    }

    /// <summary>
    /// Attempts to link <paramref name="ent"/> with aligned ladders on <c>z + 1</c> and <c>z - 1</c>.
    /// </summary>
    public void TryAutoLink(Entity<ZLadderComponent> ent)
    {
        if (TerminatingOrDeleted(ent.Owner) || !_xformQuery.TryComp(ent.Owner, out var xform) || !xform.Anchored)
            return;

        if (xform.GridUid is not { } gridUid || !_gridQuery.TryComp(gridUid, out var grid))
            return;

        var tile = _map.LocalToTile(gridUid, grid, xform.Coordinates);
        TryLinkDirection(ent, gridUid, tile, +1);
        TryLinkDirection(ent, gridUid, tile, -1);
    }

    /// <summary>
    /// Moves <paramref name="user"/> vertically along <paramref name="ladder"/> by <paramref name="deltaZ"/> (<c>+1</c> or <c>-1</c>),
    /// firing <see cref="ZLevelBeforeMapMoveEvent"/> and <see cref="ZLevelAfterMapMoveEvent"/> so cross-Z pulling stays intact.
    /// </summary>
    public bool TryClimb(EntityUid user, Entity<ZLadderComponent> ladder, int deltaZ)
    {
        if (deltaZ != 1 && deltaZ != -1)
            return false;

        if (!CanClimb(ladder.Comp, deltaZ))
            return false;

        var targetLadderUid = deltaZ > 0 ? ladder.Comp.LinkedUp!.Value : ladder.Comp.LinkedDown!.Value;
        if (TerminatingOrDeleted(targetLadderUid))
            return false;

        if (!_xformQuery.TryComp(user, out var userXform) ||
            !_xformQuery.TryComp(ladder.Owner, out var srcXform) ||
            !_xformQuery.TryComp(targetLadderUid, out var dstXform))
        {
            return false;
        }

        if (srcXform.MapUid is not { } oldMapUid || dstXform.MapUid is not { } newMapUid)
            return false;

        var oldDepth = _zLevels.GetDepth(oldMapUid);
        var newDepth = _zLevels.GetDepth(newMapUid);

        if (_net.IsServer || CanPredictLadderClimb(user, dstXform))
        {
            var beforeEv = new ZLevelBeforeMapMoveEvent(oldMapUid, newMapUid, oldDepth, newDepth);
            RaiseLocalEvent(user, ref beforeEv);
            if (beforeEv.Cancelled)
                return false;

            if (dstXform.GridUid is { } dstGrid && dstXform.ParentUid == dstGrid)
            {
                _transform.SetCoordinates(user, userXform, new EntityCoordinates(dstGrid, dstXform.LocalPosition), userXform.LocalRotation);
            }
            else
            {
                var worldPos = _transform.GetWorldPosition(dstXform);
                _transform.SetMapCoordinates(user, new MapCoordinates(worldPos, dstXform.MapID));
            }

            if (_physQuery.TryComp(user, out var body))
                _physics.SetLinearVelocity(user, Vector2.Zero, body: body);

            if (_zPhysQuery.TryComp(user, out var zPhys))
            {
                zPhys.LocalPosition = 0f;
                zPhys.Velocity = 0f;
                zPhys.DecksFallen = 0;
                zPhys.DescendingStair = false;
                zPhys.LastGridUid = dstXform.GridUid;
                if (dstXform.GridUid is { } gUid && _gridQuery.TryComp(gUid, out var grid))
                    zPhys.LastTileIndices = _map.LocalToTile(gUid, grid, userXform.Coordinates);
                Dirty(user, zPhys);
            }

            var afterEv = new ZLevelAfterMapMoveEvent(oldMapUid, newMapUid, oldDepth, newDepth);
            RaiseLocalEvent(user, ref afterEv);
        }

        if (ladder.Comp.ClimbSound != null)
            _audio.PlayPredicted(ladder.Comp.ClimbSound, targetLadderUid, user, AudioParams.Default.WithVariation(0.15f));

        _popup.PopupPredicted(deltaZ > 0 ? "You climb up the ladder." : "You climb down the ladder.", user, user);
        return true;
    }

    private bool CanPredictLadderClimb(EntityUid user, TransformComponent dstXform)
    {
        if (!_physQuery.TryComp(user, out var body) || !body.Predict)
            return false;

        if (dstXform.MapID == MapId.Nullspace)
            return false;

        if (dstXform.GridUid is { } dstGrid && dstXform.ParentUid == dstGrid)
        {
            if (TerminatingOrDeleted(dstGrid) ||
                !_xformQuery.TryComp(dstGrid, out var dstGridXform) ||
                dstGridXform.MapID == MapId.Nullspace ||
                !_metaQuery.TryComp(dstGrid, out var dstMeta) ||
                (dstMeta.Flags & MetaDataFlags.Detached) != 0)
            {
                return false;
            }
        }

        return true;
    }

    public bool CanClimb(ZLadderComponent comp, int deltaZ)
    {
        if (deltaZ > 0)
            return comp.CanClimbUp && comp.LinkedUp is { } up && !TerminatingOrDeleted(up);

        if (deltaZ < 0)
            return comp.CanClimbDown && comp.LinkedDown is { } down && !TerminatingOrDeleted(down);

        return false;
    }

    /// <summary>
    /// Checks whether <paramref name="viewer"/> is standing on/at an anchored linked <see cref="ZLadderComponent"/>
    /// and returns the 3-tile preview metadata for the adjacent deck above or below.
    /// </summary>
    public bool TryGetActiveLadderPreview(EntityUid viewer, out LadderPreviewInfo preview, int? forceDeltaZ = null)
    {
        preview = default;
        if (TerminatingOrDeleted(viewer) ||
            !_xformQuery.TryComp(viewer, out var viewerXform) ||
            viewerXform.GridUid is not { Valid: true } gridUid ||
            !_gridQuery.TryComp(gridUid, out var grid))
        {
            return false;
        }

        var viewerWorldPos = _transform.GetWorldPosition(viewerXform);
        var centerTile = _map.LocalToTile(gridUid, grid, viewerXform.Coordinates);

        EntityUid bestLadder = EntityUid.Invalid;
        ZLadderComponent? bestComp = null;
        Vector2 bestWorldPos = default;
        var bestDistSq = LadderSitProximity * LadderSitProximity;

        for (var dy = -1; dy <= 1; dy++)
        {
            for (var dx = -1; dx <= 1; dx++)
            {
                var tile = new Vector2i(centerTile.X + dx, centerTile.Y + dy);
                var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, tile);
                while (anchored.MoveNext(out var candidate))
                {
                    if (!_ladderQuery.TryComp(candidate.Value, out var ladder))
                        continue;

                    if (!CanClimb(ladder, +1) && !CanClimb(ladder, -1))
                        continue;

                    var lPos = _transform.GetWorldPosition(candidate.Value);
                    var distSq = Vector2.DistanceSquared(viewerWorldPos, lPos);
                    if (distSq <= bestDistSq)
                    {
                        bestDistSq = distSq;
                        bestLadder = candidate.Value;
                        bestComp = ladder;
                        bestWorldPos = lPos;
                    }
                }
            }
        }

        if (!bestLadder.IsValid() || bestComp == null)
            return false;

        var canUp = CanClimb(bestComp, +1);
        var canDown = CanClimb(bestComp, -1);

        int deltaZ;
        if (forceDeltaZ is 1 or -1)
        {
            if (!CanClimb(bestComp, forceDeltaZ.Value))
                return false;
            deltaZ = forceDeltaZ.Value;
        }
        else if (canUp && !canDown)
        {
            deltaZ = +1;
        }
        else if (canDown && !canUp)
        {
            deltaZ = -1;
        }
        else if (_lookUpQuery.TryComp(viewer, out var lookUp) && lookUp.Active)
        {
            deltaZ = +1;
        }
        else
        {
            var pref = _peekerQuery.TryComp(viewer, out var peeker) ? peeker.PreferredPeekDir : (sbyte) -1;
            deltaZ = pref > 0 ? +1 : -1;
        }

        var targetLadderUid = deltaZ > 0 ? bestComp.LinkedUp!.Value : bestComp.LinkedDown!.Value;
        if (!_xformQuery.TryComp(targetLadderUid, out var targetXform) ||
            targetXform.MapUid is not { Valid: true } targetMapUid ||
            !_mapQuery.TryComp(targetMapUid, out var targetMapComp))
        {
            return false;
        }

        var targetGridUid = targetXform.GridUid ?? EntityUid.Invalid;
        var targetDepth = _zLevels.GetDepth(targetMapUid);

        preview = new LadderPreviewInfo(
            bestLadder,
            targetLadderUid,
            bestWorldPos,
            targetMapUid,
            targetMapComp.MapId,
            targetGridUid,
            targetDepth,
            deltaZ,
            LadderPreviewRadius);
        return true;
    }

    /// <summary>
    /// Returns true if <paramref name="worldPos"/> falls on the 1x1 grid tile occupied by
    /// <paramref name="info"/>'s local ladder.
    /// </summary>
    public bool IsPointOnLadderTile(LadderPreviewInfo info, Vector2 worldPos)
    {
        if (_xformQuery.TryComp(info.LadderUid, out var ladderXform) &&
            ladderXform.GridUid is { Valid: true } gridUid &&
            _gridQuery.TryComp(gridUid, out var grid))
        {
            var ladderTile = _map.LocalToTile(gridUid, grid, ladderXform.Coordinates);
            var cursorTile = _map.WorldToTile(gridUid, grid, worldPos);
            return cursorTile == ladderTile;
        }

        return MathF.Abs(worldPos.X - info.LadderWorldPos.X) <= LadderSelfClickTileHalfExtent &&
               MathF.Abs(worldPos.Y - info.LadderWorldPos.Y) <= LadderSelfClickTileHalfExtent;
    }

    /// <summary>
    /// Returns true if <paramref name="worldPos"/> lies inside the 3x3 shooting ring (radius 1.5 tiles)
    /// centered on <paramref name="info"/>'s ladder.
    /// </summary>
    public bool IsWithinLadderShootZone(LadderPreviewInfo info, Vector2 worldPos)
    {
        var radius = LadderShootRadius;
        if (info.TargetGridUid.IsValid() &&
            _gridQuery.TryComp(info.TargetGridUid, out var targetGrid) &&
            targetGrid.TileSize > 0f)
        {
            radius *= targetGrid.TileSize;
        }

        return Vector2.DistanceSquared(info.LadderWorldPos, worldPos) <= radius * radius;
    }

    /// <summary>
    /// Resolves an interaction targeting a paired <see cref="ZLadderComponent"/> on an adjacent deck
    /// (for example when clicking through a Look-Up view or see-through overlay) back to the anchored
    /// local ladder on <paramref name="user"/>'s current deck within reach.
    /// </summary>
    public bool TryResolvePairedLadderForUser(
        EntityUid user,
        EntityUid clickedLadder,
        out Entity<ZLadderComponent> localLadder,
        out EntityCoordinates localCoords,
        out int deltaZ)
    {
        localLadder = default;
        localCoords = EntityCoordinates.Invalid;
        deltaZ = 0;

        if (TerminatingOrDeleted(user) ||
            TerminatingOrDeleted(clickedLadder) ||
            !_ladderQuery.TryComp(clickedLadder, out var clickedComp) ||
            !_xformQuery.TryComp(user, out var userXform) ||
            !_xformQuery.TryComp(clickedLadder, out var clickedXform) ||
            userXform.MapID == MapId.Nullspace ||
            clickedXform.MapID == MapId.Nullspace ||
            userXform.MapID == clickedXform.MapID)
        {
            return false;
        }

        var userPos = _transform.GetWorldPosition(userXform);

        if (clickedComp.LinkedDown is { Valid: true } lowerUid &&
            TryMatchLocalLadder(lowerUid, userXform.MapID, userPos, climbDir: +1, out localLadder, out localCoords))
        {
            deltaZ = +1;
            return true;
        }

        if (clickedComp.LinkedUp is { Valid: true } upperUid &&
            TryMatchLocalLadder(upperUid, userXform.MapID, userPos, climbDir: -1, out localLadder, out localCoords))
        {
            deltaZ = -1;
            return true;
        }

        return false;
    }

    private bool TryMatchLocalLadder(
        EntityUid candidateUid,
        MapId userMapId,
        Vector2 userWorldPos,
        int climbDir,
        out Entity<ZLadderComponent> localLadder,
        out EntityCoordinates localCoords)
    {
        localLadder = default;
        localCoords = EntityCoordinates.Invalid;

        if (TerminatingOrDeleted(candidateUid) ||
            !_ladderQuery.TryComp(candidateUid, out var candidateComp) ||
            !_xformQuery.TryComp(candidateUid, out var candidateXform) ||
            candidateXform.MapID != userMapId ||
            !CanClimb(candidateComp, climbDir))
        {
            return false;
        }

        var ladderWorldPos = _transform.GetWorldPosition(candidateXform);
        if (Vector2.DistanceSquared(userWorldPos, ladderWorldPos) > LadderPairedClickMaxRange * LadderPairedClickMaxRange)
            return false;

        localLadder = (candidateUid, candidateComp);
        localCoords = candidateXform.Coordinates;
        return true;
    }

    /// <summary>
    /// Returns true if <paramref name="viewer"/> is standing on a linked ladder and <paramref name="cursorPos"/>
    /// lies inside the wall-clipped 3-tile preview ring (excluding the ladder tile unless
    /// <paramref name="allowLadderTileTarget"/> is true so clicking directly on the ladder climbs it).
    /// </summary>
    public bool TryResolveCursorThroughLadderPreview(
        EntityUid viewer,
        MapCoordinates cursorPos,
        out MapCoordinates targetPos,
        bool allowLadderTileTarget = false)
    {
        targetPos = cursorPos;
        if (cursorPos.MapId == MapId.Nullspace)
            return false;

        if (!TryGetActiveLadderPreview(viewer, out var info))
            return false;

        if (!allowLadderTileTarget && IsPointOnLadderTile(info, cursorPos.Position))
            return false;

        var rel = cursorPos.Position - info.LadderWorldPos;
        var dist = rel.Length();
        if (dist > info.Radius)
            return false;

        if (dist > 1e-4f)
        {
            var dir = rel / dist;
            var wallDist = _stairs.RayCastTargetDeckWall(info.TargetGridUid, info.LadderWorldPos, dir, info.Radius, out _);
            if (dist > wallDist + 0.08f)
                return false;
        }

        targetPos = new MapCoordinates(cursorPos.Position, info.TargetMapId);
        return true;
    }

    /// <summary>
    /// Checks whether <paramref name="actor"/> is sitting at a linked ladder connected to
    /// <paramref name="targetPos"/>'s map within <paramref name="maxRange"/>, and returns
    /// the linked ladder's world origin on <paramref name="targetPos"/>'s map for cross-Z shooting/throwing.
    /// </summary>
    public bool TryGetLadderCrossZOrigin(
        EntityUid actor,
        MapCoordinates targetPos,
        out MapCoordinates originOnTargetDeck,
        out int deltaZ,
        float maxRange = LadderCrossZActionMaxRange)
    {
        originOnTargetDeck = default;
        deltaZ = 0;

        if (TerminatingOrDeleted(actor) ||
            targetPos.MapId == MapId.Nullspace ||
            !_xformQuery.TryComp(actor, out var actorXform) ||
            actorXform.MapID == targetPos.MapId ||
            actorXform.MapUid is not { Valid: true } curMapUid)
        {
            return false;
        }

        if (!_zLevels.IsSameZNetwork(actorXform.MapID, targetPos.MapId, out var depthA, out var depthB))
            return false;

        var diff = depthB - depthA;
        if (diff != 1 && diff != -1)
            return false;

        if (!TryGetActiveLadderPreview(actor, out var info, forceDeltaZ: diff))
            return false;

        if (info.TargetMapId != targetPos.MapId)
            return false;

        if (Vector2.Distance(info.LadderWorldPos, targetPos.Position) > maxRange)
            return false;

        var targetLadderWorldPos = _transform.GetWorldPosition(info.TargetLadderUid);
        originOnTargetDeck = new MapCoordinates(targetLadderWorldPos, info.TargetMapId);
        deltaZ = diff;
        return true;
    }

    /// <summary>
    /// Returns true if the tile at <paramref name="worldPos"/> on <paramref name="mapId"/> contains an
    /// anchored linked <see cref="ZLadderComponent"/> leading in direction <paramref name="deltaZ"/>.
    /// </summary>
    public bool HasLinkedLadderAt(MapId mapId, Vector2 worldPos, int deltaZ)
    {
        if (!_map.TryFindGridAt(mapId, worldPos, out var gridUid, out var grid))
            return false;

        var tile = _map.WorldToTile(gridUid, grid, worldPos);
        var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, tile);
        while (anchored.MoveNext(out var uid))
        {
            if (_ladderQuery.TryComp(uid.Value, out var ladder) && CanClimb(ladder, deltaZ))
                return true;
        }

        return false;
    }

    private void TryLinkDirection(Entity<ZLadderComponent> ent, EntityUid gridUid, Vector2i tile, int deltaZ)
    {
        if (!_zLevels.TryResolveAlignedTile(gridUid, tile, deltaZ, out var targetGridUid, out var targetGrid, out var targetTile))
            return;

        foreach (var candidate in _map.GetAnchoredEntities(targetGridUid, targetGrid, targetTile))
        {
            if (candidate == ent.Owner || TerminatingOrDeleted(candidate))
                continue;

            if (!_ladderQuery.TryComp(candidate, out var other))
                continue;

            if (deltaZ > 0)
            {
                if (ent.Comp.LinkedUp == candidate && other.LinkedDown == ent.Owner)
                    return;

                UnlinkPair(ent.Owner, ent.Comp, isUpperDirection: true);
                UnlinkPair(candidate, other, isUpperDirection: false);

                ent.Comp.LinkedUp = candidate;
                other.LinkedDown = ent.Owner;
                Dirty(ent);
                Dirty(candidate, other);

                var ev = new ZLadderLinkChangedEvent(ent.Owner, candidate, Linked: true);
                RaiseLocalEvent(ref ev);
            }
            else
            {
                if (ent.Comp.LinkedDown == candidate && other.LinkedUp == ent.Owner)
                    return;

                UnlinkPair(ent.Owner, ent.Comp, isUpperDirection: false);
                UnlinkPair(candidate, other, isUpperDirection: true);

                ent.Comp.LinkedDown = candidate;
                other.LinkedUp = ent.Owner;
                Dirty(ent);
                Dirty(candidate, other);

                var ev = new ZLadderLinkChangedEvent(candidate, ent.Owner, Linked: true);
                RaiseLocalEvent(ref ev);
            }

            return;
        }
    }

    private void UnlinkAll(Entity<ZLadderComponent> ent)
    {
        UnlinkPair(ent.Owner, ent.Comp, isUpperDirection: true);
        UnlinkPair(ent.Owner, ent.Comp, isUpperDirection: false);
    }

    private void UnlinkPair(EntityUid uid, ZLadderComponent comp, bool isUpperDirection)
    {
        var partner = isUpperDirection ? comp.LinkedUp : comp.LinkedDown;
        if (partner == null)
            return;

        var lower = isUpperDirection ? uid : partner.Value;
        var upper = isUpperDirection ? partner.Value : uid;

        if (isUpperDirection)
            comp.LinkedUp = null;
        else
            comp.LinkedDown = null;

        if (!TerminatingOrDeleted(uid))
            Dirty(uid, comp);

        if (!TerminatingOrDeleted(partner.Value) && _ladderQuery.TryComp(partner.Value, out var partnerComp))
        {
            if (isUpperDirection)
                partnerComp.LinkedDown = null;
            else
                partnerComp.LinkedUp = null;

            Dirty(partner.Value, partnerComp);
        }

        var ev = new ZLadderLinkChangedEvent(lower, upper, Linked: false);
        RaiseLocalEvent(ref ev);
    }
}
