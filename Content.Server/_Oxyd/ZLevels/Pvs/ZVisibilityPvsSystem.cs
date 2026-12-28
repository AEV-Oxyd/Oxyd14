using System.Numerics;
using Content.Server._Oxyd.ZLevels.Systems;
using Content.Shared._Oxyd;
using Content.Shared._Oxyd.Visibility;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared._Oxyd.ZLevels.Ladders;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Decals;
using Content.Shared.Ghost.Components;
using Robust.Server.GameObjects;
using Robust.Server.GameStates;
using Robust.Server.Player;
using Robust.Shared.Configuration;
using Robust.Shared.Enums;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Map.Events;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.ZLevels.Pvs;

/// <summary>
/// Chunk-verified, visibility-gated multi-Z PVS controller (zero <c>RobustToolbox/</c> modifications):
/// 1. Consumes the unified shared 8x8 <see cref="ZOpeningCacheComponent"/> bitmasks and stair sets
///    maintained by <see cref="ZOpeningCacheSystem"/>.
/// 2. Verifies downward deck visibility via O(chunk) 64-bit bitwise cascades across aligned decks
///    (and stair chunks for Deck +1 / -1), with zero per-tile shadowcasting and zero airlock dirty storms.
/// 3. Streams at most ONE full-PVS (<c>PvsScale &gt;= 1.0f</c>) grid-parented pooled eye per visible Z-level,
///    eliminating chunk-edge LOD drops, multi-eye <c>GasTileOverlay</c>/<c>PvsSystem</c> amplification,
///    and moving-ship drift, with a movement deadband, hysteresis timer, and hidden visibility layer.
/// </summary>
public sealed partial class ZVisibilityPvsSystem : EntitySystem
{
    // 1. EntitySystem dependencies
    [Dependency] private ServerZLevelsSystem _zLevels = default!;
    [Dependency] private ZOpeningCacheSystem _openingCache = default!;
    [Dependency] private ViewSubscriberSystem _viewSubscriber = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedEyeSystem _eye = default!;
    [Dependency] private VisibilitySystem _visibility = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private ChunkEntitySystem _chunkEntities = default!;
    [Dependency] private IPlayerManager _player = default!;
    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private IGameTiming _timing = default!;

    // 2. EntityQuery dependencies
    [Dependency] private EntityQuery<ActiveZViewerPvsComponent> _viewerQuery = default!;
    [Dependency] private EntityQuery<EyeComponent> _eyeQuery = default!;
    [Dependency] private EntityQuery<TransformComponent> _xformQuery = default!;
    [Dependency] private EntityQuery<MapGridComponent> _gridQuery = default!;
    [Dependency] private EntityQuery<MapComponent> _mapQuery = default!;
    [Dependency] private EntityQuery<MultiZGridDeckComponent> _deckQuery = default!;
    [Dependency] private EntityQuery<DecalChunkComponent> _decalChunkQuery = default!;
    [Dependency] private EntityQuery<ZLadderComponent> _ladderQuery = default!;
    [Dependency] private EntityQuery<GhostComponent> _ghostQuery = default!;

    // 4. Constant values
    public const int ViewRadiusTiles = 15;
    public const ushort ReservedDeckEyeVisibilityLayer = 1 << 15;

    private const int MaxViewRadiusTiles = 36;
    private const int MaxSupportedDepthOffset = 10;
    private const float EyeMoveDeadbandTiles = 2.5f;
    private const float EyeMoveDeadbandSq = EyeMoveDeadbandTiles * EyeMoveDeadbandTiles;
    private const float EyeScaleDeadband = 0.05f;
    private const float DecalChunkExtraMargin = 8.0f;
    private const float PriorityViewSizeDefault = 32.5f;
    private const float WorldContentQueryMargin = 2.0f;
    private const LookupFlags LowerPvsContentFlags =
        LookupFlags.Approximate | LookupFlags.Dynamic | LookupFlags.Static | LookupFlags.Sundries;

    // 5. Variables and fields
    private int _maxBelow = OxydCvars.ZPvsMaxBelow.DefaultValue;
    private float _updateInterval = 1f / OxydCvars.ZPvsUpdateHz.DefaultValue;
    private TimeSpan _hysteresis = TimeSpan.FromSeconds(OxydCvars.ZPvsHysteresisSeconds.DefaultValue);

    private readonly Dictionary<ICommonSession, EntityUid> _sessionToViewer = new();
    private List<Entity<MapGridComponent>> _gridsScratch = new(8);

    // Reusable per-evaluation depth scratch arrays (zero GC churn)
    private readonly EntityUid[] _lowerMapScratch = new EntityUid[MaxSupportedDepthOffset + 1];
    private readonly MapId[] _lowerMapIdScratch = new MapId[MaxSupportedDepthOffset + 1];
    private readonly EntityUid[] _lowerSiblingGridScratch = new EntityUid[MaxSupportedDepthOffset + 1];
    private readonly MapGridComponent?[] _lowerSiblingGridCompScratch = new MapGridComponent?[MaxSupportedDepthOffset + 1];
    private readonly bool[] _lowerVisibleScratch = new bool[MaxSupportedDepthOffset + 1];
    private readonly bool[] _lowerNeedsFallbackScratch = new bool[MaxSupportedDepthOffset + 1];

    // 6. Overrides
    public override void Initialize()
    {
        base.Initialize();

        Subs.CVar(_cfg, OxydCvars.ZPvsMaxBelow, v => _maxBelow = Math.Clamp(v, 0, MaxSupportedDepthOffset), true);
        Subs.CVar(_cfg, OxydCvars.ZPvsUpdateHz, v => _updateInterval = 1f / Math.Clamp(v, 0.5f, 30f), true);
        Subs.CVar(_cfg, OxydCvars.ZPvsHysteresisSeconds, v => _hysteresis = TimeSpan.FromSeconds(Math.Clamp(v, 0f, 30f)), true);

        _player.PlayerStatusChanged += OnPlayerStatusChanged;
    }

    public override void Shutdown()
    {
        base.Shutdown();
        _player.PlayerStatusChanged -= OnPlayerStatusChanged;
        _sessionToViewer.Clear();
        _gridsScratch.Clear();
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        var curTime = _timing.CurTime;
        var query = EntityQueryEnumerator<ActiveZViewerPvsComponent>();
        while (query.MoveNext(out var viewerUid, out var viewer))
        {
            if (viewer.Session == null || viewer.Session.Status != SessionStatus.InGame)
                continue;

            EvaluateViewer(viewerUid, viewer, curTime);
            PruneExpiredHysteresisEyes(viewer, curTime, immediate: false);
        }
    }

    private void OnPlayerStatusChanged(object? sender, SessionStatusEventArgs args)
    {
        if (args.NewStatus == SessionStatus.Disconnected)
        {
            if (_sessionToViewer.Remove(args.Session, out var viewerUid) &&
                _viewerQuery.TryComp(viewerUid, out var viewer))
            {
                CleanupViewerEyes(viewer, deleteEntities: true);
            }
        }
    }

    [SubscribeLocalEvent]
    private void OnPlayerAttached(PlayerAttachedEvent args)
    {
        if (TerminatingOrDeleted(args.Entity))
            return;

        if (_sessionToViewer.TryGetValue(args.Player, out var prevUid) &&
            prevUid != args.Entity &&
            _viewerQuery.TryComp(prevUid, out var prevViewer))
        {
            CleanupViewerEyes(prevViewer, deleteEntities: true);
            RemComp<ActiveZViewerPvsComponent>(prevUid);
        }

        var viewer = EnsureComp<ActiveZViewerPvsComponent>(args.Entity);
        viewer.Session = args.Player;
        viewer.ForceDirty = true;
        _sessionToViewer[args.Player] = args.Entity;
    }

    [SubscribeLocalEvent]
    private void OnPlayerDetached(PlayerDetachedEvent args)
    {
        if (_viewerQuery.TryComp(args.Entity, out var viewer))
        {
            CleanupViewerEyes(viewer, deleteEntities: true);
            RemComp<ActiveZViewerPvsComponent>(args.Entity);
        }

        if (_sessionToViewer.TryGetValue(args.Player, out var mapped) && mapped == args.Entity)
            _sessionToViewer.Remove(args.Player);
    }

    [SubscribeLocalEvent]
    private void OnViewerTerminating(Entity<ActiveZViewerPvsComponent> ent, ref EntityTerminatingEvent args)
    {
        CleanupViewerEyes(ent.Comp, deleteEntities: true);
        if (ent.Comp.Session != null &&
            _sessionToViewer.TryGetValue(ent.Comp.Session, out var mapped) &&
            mapped == ent.Owner)
        {
            _sessionToViewer.Remove(ent.Comp.Session);
        }
    }

    [SubscribeLocalEvent]
    private void OnGridSplit(ref PostGridSplitEvent args)
    {
        if (_gridQuery.TryComp(args.Grid, out var newGrid))
        {
            var newCache = EnsureComp<ZOpeningCacheComponent>(args.Grid);
            _openingCache.RebuildGridCache(args.Grid, newGrid, newCache);
        }

        if (_gridQuery.TryComp(args.OldGrid, out var oldGrid))
        {
            var oldCache = EnsureComp<ZOpeningCacheComponent>(args.OldGrid);
            _openingCache.RebuildGridCache(args.OldGrid, oldGrid, oldCache);
        }
    }

    [SubscribeLocalEvent]
    private void OnZOpeningCacheChanged(ref ZOpeningCacheChangedEvent args)
    {
        var changedHasDeck = _deckQuery.TryComp(args.GridUid, out var changedDeck);
        EntityUid? changedMapUid = _xformQuery.TryComp(args.GridUid, out var changedXform)
            ? changedXform.MapUid
            : null;
        var changedHasNet = false;
        var changedNetUid = EntityUid.Invalid;
        var changedDepth = 0;
        if (changedMapUid != null && _zLevels.TryGetZNetwork(changedMapUid.Value, out var changedNet))
        {
            changedHasNet = true;
            changedNetUid = changedNet.Owner;
            changedDepth = _zLevels.GetDepth(changedMapUid.Value);
        }

        var query = EntityQueryEnumerator<ActiveZViewerPvsComponent>();
        while (query.MoveNext(out _, out var viewer))
        {
            if (viewer.LastGridUid is { } viewerGridUid)
            {
                var relevantGrid = viewerGridUid == args.GridUid;
                if (!relevantGrid &&
                    changedHasDeck &&
                    _deckQuery.TryComp(viewerGridUid, out var viewerDeck) &&
                    viewerDeck.AssemblyUid == changedDeck!.AssemblyUid)
                {
                    var delta = changedDeck.Depth - viewerDeck.Depth;
                    relevantGrid = delta <= 1 && delta >= -_maxBelow;
                }

                if (!relevantGrid)
                    continue;

                var dx = Math.Abs(args.ChunkCoords.X - viewer.LastChunkIndices.X);
                var dy = Math.Abs(args.ChunkCoords.Y - viewer.LastChunkIndices.Y);
                if (dx <= viewer.LastChunkViewRadius && dy <= viewer.LastChunkViewRadius)
                    viewer.ForceDirty = true;
            }
            else if (changedHasNet &&
                     viewer.LastMapUid is { } viewerMapUid &&
                     _zLevels.TryGetZNetwork(viewerMapUid, out var viewerNet) &&
                     viewerNet.Owner == changedNetUid)
            {
                var delta = changedDepth - _zLevels.GetDepth(viewerMapUid);
                if (delta <= 1 && delta >= -_maxBelow)
                    viewer.ForceDirty = true;
            }
        }
    }

    [SubscribeLocalEvent]
    private void OnMultiZDeckChanged(ref MultiZGridDeckChangedEvent args)
    {
        EntityUid? assemblyNetUid = TryComp<MultiZGridComponent>(args.AssemblyUid, out var asm)
            ? asm.NetworkUid
            : null;

        var query = EntityQueryEnumerator<ActiveZViewerPvsComponent>();
        while (query.MoveNext(out _, out var viewer))
        {
            if (viewer.LastGridUid is { } viewerGridUid &&
                _deckQuery.TryComp(viewerGridUid, out var viewerDeck) &&
                viewerDeck.AssemblyUid == args.AssemblyUid)
            {
                viewer.ForceDirty = true;
            }
            else if (viewer.LastGridUid == null &&
                     assemblyNetUid != null &&
                     viewer.LastMapUid is { } viewerMapUid &&
                     _zLevels.TryGetZNetwork(viewerMapUid, out var viewerNet) &&
                     viewerNet.Owner == assemblyNetUid.Value)
            {
                viewer.ForceDirty = true;
            }
        }
    }

    /// <summary>
    /// Ensures visible decal chunk entities on below/above Z-levels are broadcasted with override priority
    /// before per-tick PVS entity budgets can starve them or deadband/stair-portal distances clip them.
    /// Must remain thread-safe because <see cref="ExpandPvsEvent"/> can run on PVS worker threads.
    /// </summary>
    [SubscribeLocalEvent]
    private void OnExpandPvs(ref ExpandPvsEvent args)
    {
        if (args.Session.AttachedEntity is not { } attached ||
            !_viewerQuery.TryComp(attached, out var viewer) ||
            viewer.EyesByDepth.Count == 0)
        {
            return;
        }

        var anchorUid = _eyeQuery.TryComp(attached, out var viewerEye) &&
                        viewerEye.Target is { } eyeTarget &&
                        !TerminatingOrDeleted(eyeTarget)
            ? eyeTarget
            : attached;

        if (!_xformQuery.TryComp(anchorUid, out var anchorXform))
            return;

        var anchorWorldPos = _transform.GetWorldPosition(anchorXform);
        HashSet<EntityUid>? addedGrids = null;
        List<Entity<MapGridComponent>>? localGrids = null;

        foreach (var (_, eye) in viewer.EyesByDepth)
        {
            if (!eye.Subscribed || TerminatingOrDeleted(eye.EyeUid))
                continue;

            var halfExtent = PriorityViewSizeDefault * MathF.Max(eye.LastPvsScale, 1f) * 0.5f + DecalChunkExtraMargin;

            if (eye.ParentGridUid is { } sibGridUid &&
                !TerminatingOrDeleted(sibGridUid) &&
                _gridQuery.HasComp(sibGridUid))
            {
                AddGridDecalChunksToPvs(sibGridUid, anchorWorldPos, halfExtent, ref args.Entities, ref addedGrids);
            }

            if (eye.LastMapUid is not { } targetMapUid ||
                !_mapQuery.TryComp(targetMapUid, out var targetMapComp))
            {
                continue;
            }

            // Also cover non-sibling grids on that Z-map (e.g., ships below a station or standalone Z-maps).
            var worldBox = new Box2(
                anchorWorldPos.X - halfExtent,
                anchorWorldPos.Y - halfExtent,
                anchorWorldPos.X + halfExtent,
                anchorWorldPos.Y + halfExtent);

            localGrids ??= new List<Entity<MapGridComponent>>(4);
            localGrids.Clear();
            _map.FindGridsIntersecting(targetMapComp.MapId, worldBox, ref localGrids, approx: true);

            for (var i = 0; i < localGrids.Count; i++)
            {
                var gridUid = localGrids[i].Owner;
                if (addedGrids != null && addedGrids.Contains(gridUid))
                    continue;

                AddGridDecalChunksToPvs(gridUid, anchorWorldPos, halfExtent, ref args.Entities, ref addedGrids);
            }
        }
    }

    private void AddGridDecalChunksToPvs(
        EntityUid gridUid,
        Vector2 anchorWorldPos,
        float halfExtent,
        ref List<EntityUid>? entities,
        ref HashSet<EntityUid>? addedGrids)
    {
        var invMatrix = _transform.GetInvWorldMatrix(gridUid);
        var worldBox = new Box2(
            anchorWorldPos.X - halfExtent,
            anchorWorldPos.Y - halfExtent,
            anchorWorldPos.X + halfExtent,
            anchorWorldPos.Y + halfExtent);
        var localBox = TransformBox(worldBox, invMatrix);

        var addedGrid = false;
        foreach (var chunkEnt in _chunkEntities.GetChunksIntersecting(gridUid, localBox, _decalChunkQuery))
        {
            if (TerminatingOrDeleted(chunkEnt.Owner))
                continue;

            entities ??= new List<EntityUid>(16);

            if (!addedGrid)
            {
                addedGrids ??= new HashSet<EntityUid>();
                if (addedGrids.Add(gridUid))
                    entities.Add(gridUid);
                addedGrid = true;
            }

            entities.Add(chunkEnt.Owner);
        }
    }

    /// <summary>
    /// Forces an immediate evaluation for a specific session (useful in tests and after teleports).
    /// </summary>
    public void ForceEvaluateSession(ICommonSession session)
    {
        if (!_sessionToViewer.TryGetValue(session, out var viewerUid) ||
            !_viewerQuery.TryComp(viewerUid, out var viewer))
        {
            return;
        }

        viewer.ForceDirty = true;
        viewer.NextEvalTime = TimeSpan.Zero;
        EvaluateViewer(viewerUid, viewer, _timing.CurTime);
    }

    /// <summary>
    /// Returns the number of currently subscribed Z-deck eyes for <paramref name="session"/>.
    /// </summary>
    public int GetActiveApertureEyeCount(ICommonSession session, int? depthFilter = null)
    {
        if (!_sessionToViewer.TryGetValue(session, out var viewerUid) ||
            !_viewerQuery.TryComp(viewerUid, out var viewer))
        {
            return 0;
        }

        var count = 0;
        foreach (var (depth, eye) in viewer.EyesByDepth)
        {
            if (depthFilter != null && depth != depthFilter.Value)
                continue;

            if (eye.Subscribed)
                count++;
        }

        return count;
    }

    /// <summary>
    /// Returns a snapshot of currently subscribed Z-deck eye metadata for inspection/testing.
    /// </summary>
    public List<(int Depth, EntityUid EyeUid, EntityUid? ParentUid, float PvsScale)> GetActiveApertureEyes(ICommonSession session)
    {
        var list = new List<(int, EntityUid, EntityUid?, float)>();
        if (!_sessionToViewer.TryGetValue(session, out var viewerUid) ||
            !_viewerQuery.TryComp(viewerUid, out var viewer))
        {
            return list;
        }

        foreach (var (depth, eye) in viewer.EyesByDepth)
        {
            if (!eye.Subscribed || TerminatingOrDeleted(eye.EyeUid))
                continue;

            var parent = _xformQuery.TryComp(eye.EyeUid, out var xform) ? xform.ParentUid : (EntityUid?) null;
            list.Add((depth, eye.EyeUid, parent, eye.LastPvsScale));
        }

        return list;
    }

    private void EvaluateViewer(EntityUid viewerUid, ActiveZViewerPvsComponent viewer, TimeSpan curTime)
    {
        var session = viewer.Session!;

        // Remote-eye safe spatial anchor: honors SurveillanceCameraProgram, drones, admin spectating!
        var anchorUid = _eyeQuery.TryComp(viewerUid, out var viewerEyeComp) &&
                        viewerEyeComp.Target is { } eyeTarget &&
                        !TerminatingOrDeleted(eyeTarget)
            ? eyeTarget
            : viewerUid;

        if (!_xformQuery.TryComp(anchorUid, out var anchorXform) || anchorXform.MapUid is not { } mapUid)
        {
            PruneExpiredHysteresisEyes(viewer, curTime, immediate: true);
            viewer.LastMapUid = null;
            viewer.LastGridUid = null;
            return;
        }

        var anchorEyeScale = 1f;
        if (_eyeQuery.TryComp(anchorUid, out var anchorEye))
            anchorEyeScale = MathF.Max(1f, MathF.Max(anchorEye.PvsScale, MathF.Max(anchorEye.Zoom.X, anchorEye.Zoom.Y)));
        else if (viewerEyeComp != null)
            anchorEyeScale = MathF.Max(1f, MathF.Max(viewerEyeComp.PvsScale, MathF.Max(viewerEyeComp.Zoom.X, viewerEyeComp.Zoom.Y)));

        var mapChanged = mapUid != viewer.LastMapUid || anchorUid != viewer.LastAnchorUid;
        var gridUid = anchorXform.GridUid;
        var gridChanged = gridUid != viewer.LastGridUid;
        var scaleChanged = MathF.Abs(anchorEyeScale - viewer.LastAnchorPvsScale) > EyeScaleDeadband;
        var lookUpChanged = viewer.LookUpActive != viewer.LastLookUpActive;

        Vector2i anchorTile;
        Vector2i anchorChunk;
        MapGridComponent? grid = null;

        if (gridUid is { } gUid && _gridQuery.TryComp(gUid, out grid))
        {
            anchorTile = _map.LocalToTile(gUid, grid, anchorXform.Coordinates);
            anchorChunk = ZOpeningCacheComponent.TileToChunk(anchorTile);
        }
        else
        {
            // Track world tile for off-grid viewers (e.g. AdminObserver in Mapping Mode) so moving
            // around a map repositions lower-deck PVS eyes and streams lower-deck entities properly.
            var worldPos = _transform.GetWorldPosition(anchorXform);
            anchorTile = new Vector2i((int) MathF.Floor(worldPos.X), (int) MathF.Floor(worldPos.Y));
            anchorChunk = ZOpeningCacheComponent.TileToChunk(anchorTile);
        }

        var movedTile = anchorTile != viewer.LastAnchorTile;

        // Skip evaluation if nothing changed (and rate-limit to ZPvsUpdateHz unless map/anchor changed)
        if (!viewer.ForceDirty && !mapChanged && !gridChanged && !movedTile && !scaleChanged && !lookUpChanged)
            return;

        if (!mapChanged && curTime < viewer.NextEvalTime)
            return;

        var viewRadius = Math.Clamp((int) MathF.Ceiling(ViewRadiusTiles * anchorEyeScale), ViewRadiusTiles, MaxViewRadiusTiles);
        viewer.ForceDirty = false;
        viewer.LastAnchorUid = anchorUid;
        viewer.LastMapUid = mapUid;
        viewer.LastGridUid = gridUid;
        viewer.LastAnchorTile = anchorTile;
        viewer.LastChunkIndices = anchorChunk;
        viewer.LastChunkViewRadius = (viewRadius + ZOpeningCacheComponent.ChunkSize - 1) / ZOpeningCacheComponent.ChunkSize + 1;
        viewer.LastAnchorPvsScale = anchorEyeScale;
        viewer.LastLookUpActive = viewer.LookUpActive;
        viewer.NextEvalTime = curTime + TimeSpan.FromSeconds(_updateInterval);

        if (mapChanged)
        {
            // Immediately detach stale eyes from previous map/stack to avoid leaking old deck chunks
            PruneExpiredHysteresisEyes(viewer, curTime, immediate: true);
        }

        if (!_zLevels.TryGetZNetwork(mapUid, out _))
            return;

        var currentDepth = _zLevels.GetDepth(mapUid);
        ResetSeenFlagsForEval(viewer);

        if (gridUid is { } activeGridUid && grid != null)
        {
            EvaluateGridViewer(
                session,
                viewerUid,
                viewer,
                activeGridUid,
                grid,
                anchorXform,
                mapUid,
                currentDepth,
                anchorTile,
                viewRadius,
                anchorEyeScale,
                curTime);
        }
        else
        {
            EvaluateOffGridViewer(session, viewer, anchorXform, mapUid, currentDepth, anchorEyeScale, curTime);
        }

        MarkUnseenEyesInactive(viewer, curTime);
    }

    private void EvaluateGridViewer(
        ICommonSession session,
        EntityUid viewerUid,
        ActiveZViewerPvsComponent viewer,
        EntityUid gridUid,
        MapGridComponent grid,
        TransformComponent anchorXform,
        EntityUid currentMapUid,
        int currentDepth,
        Vector2i anchorTile,
        int viewRadius,
        float deckPvsScale,
        TimeSpan curTime)
    {
        // Resolve upper deck (+1) metadata once
        MapComponent? upperMapComp = null;
        var hasUpperMap = _zLevels.TryGetMapOffset(currentMapUid, 1, out var upperMapUid) &&
                          _mapQuery.TryComp(upperMapUid, out upperMapComp);
        var upperMapId = hasUpperMap ? upperMapComp!.MapId : MapId.Nullspace;
        EntityUid? upperSiblingGrid = null;
        MapGridComponent? upperSiblingGridComp = null;
        if (hasUpperMap &&
            _zLevels.TryGetDeckGridOffset(gridUid, 1, out var resolvedUpperGrid) &&
            _gridQuery.TryComp(resolvedUpperGrid, out upperSiblingGridComp))
        {
            upperSiblingGrid = resolvedUpperGrid;
        }

        // Resolve lower decks (-1 .. -_maxBelow) metadata once
        var maxSteps = 0;
        var limit = Math.Min(_maxBelow, MaxSupportedDepthOffset);
        for (var step = 1; step <= limit; step++)
        {
            if (!_zLevels.TryGetMapOffset(currentMapUid, -step, out var lowerMapUid) ||
                !_mapQuery.TryComp(lowerMapUid, out var lowerMapComp))
            {
                break;
            }

            maxSteps = step;
            _lowerMapScratch[step] = lowerMapUid;
            _lowerMapIdScratch[step] = lowerMapComp.MapId;
            _lowerVisibleScratch[step] = false;
            _lowerNeedsFallbackScratch[step] = false;

            if (_zLevels.TryGetDeckGridOffset(gridUid, -step, out var siblingGridUid) &&
                _gridQuery.TryComp(siblingGridUid, out var siblingGrid))
            {
                _lowerSiblingGridScratch[step] = siblingGridUid;
                _lowerSiblingGridCompScratch[step] = siblingGrid;
            }
            else
            {
                _lowerSiblingGridScratch[step] = EntityUid.Invalid;
                _lowerSiblingGridCompScratch[step] = null;
            }
        }

        if (!hasUpperMap && maxSteps == 0)
            return;

        var minTileX = anchorTile.X - viewRadius;
        var minTileY = anchorTile.Y - viewRadius;
        var maxTileX = anchorTile.X + viewRadius;
        var maxTileY = anchorTile.Y + viewRadius;

        var seesUpperDeck = false;
        if (viewer.LookUpActive && hasUpperMap)
        {
            // Normal players looking up only stream Deck +1 when there is at least one open/uncovered
            // tile on Deck +1 within view range (ghosts/observers with FOV off always stream Deck +1).
            var bypassLookUpOcclusion = _ghostQuery.HasComp(viewerUid) ||
                                        (_eyeQuery.TryComp(viewerUid, out var vEye) && !vEye.DrawFov);
            if (bypassLookUpOcclusion || upperSiblingGrid is not { } uGridUid || upperSiblingGridComp == null)
            {
                seesUpperDeck = true;
            }
            else
            {
                var tileSize = upperSiblingGridComp.TileSize > 0f ? upperSiblingGridComp.TileSize : 1f;
                var upperLocalBox = new Box2(
                    minTileX * tileSize,
                    minTileY * tileSize,
                    (maxTileX + 1) * tileSize,
                    (maxTileY + 1) * tileSize);
                seesUpperDeck = _openingCache.HasAnyOpeningInLocalBounds(uGridUid, upperSiblingGridComp, upperLocalBox);
            }
        }

        // Ladder 3-tile peeking PVS: if viewer is standing on/adjacent to a linked ladder,
        // stream the linked adjacent deck(s) cleanly without leaking outside ladder proximity.
        if ((hasUpperMap && !seesUpperDeck) || (maxSteps >= 1 && !_lowerVisibleScratch[1]))
        {
            for (var dy = -1; dy <= 1; dy++)
            {
                for (var dx = -1; dx <= 1; dx++)
                {
                    var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, new Vector2i(anchorTile.X + dx, anchorTile.Y + dy));
                    while (anchored.MoveNext(out var candidate))
                    {
                        if (!_ladderQuery.TryComp(candidate.Value, out var ladder))
                            continue;

                        if (hasUpperMap && ladder.CanClimbUp && ladder.LinkedUp != null && !TerminatingOrDeleted(ladder.LinkedUp.Value))
                            seesUpperDeck = true;

                        if (maxSteps >= 1 && ladder.CanClimbDown && ladder.LinkedDown != null && !TerminatingOrDeleted(ladder.LinkedDown.Value))
                            _lowerVisibleScratch[1] = true;
                    }
                }
            }
        }

        // Single pass over the 8x8 chunks intersecting the player's view range via ZOpeningCacheComponent
        var cache0 = _openingCache.EnsureCache(gridUid, grid);
        var chunkEnum = cache0.EnumerateChunksInTileRange(minTileX, minTileY, maxTileX, maxTileY, includeMissingChunks: true);
        while (chunkEnum.MoveNext(out var slice))
        {
            var chunkIdx = slice.ChunkCoords;

            // 1) Check chunk-indexed stairs (O(1) sparse skip!)
            if (slice.Exists && ((!seesUpperDeck && hasUpperMap) || (maxSteps >= 1 && !_lowerVisibleScratch[1])))
            {
                if (hasUpperMap && !seesUpperDeck && slice.Chunk.HasLowerStairs &&
                    HasAnyStairInTileBox(gridUid, grid, cache0, anchorTile, slice.Chunk.LowerStairs!, minTileX, minTileY, maxTileX, maxTileY))
                {
                    seesUpperDeck = true;
                }

                if (maxSteps >= 1 && !_lowerVisibleScratch[1] && slice.Chunk.HasUpperStairs &&
                    HasAnyStairInTileBox(gridUid, grid, cache0, anchorTile, slice.Chunk.UpperStairs!, minTileX, minTileY, maxTileX, maxTileY))
                {
                    _lowerVisibleScratch[1] = true;
                }
            }

            // 2) Bitwise 64-bit downward opening cascade through aligned lower decks
            if (maxSteps == 0)
                continue;

            var openMask0 = slice.Exists ? slice.Chunk.OpenTileMask : ulong.MaxValue;
            if (openMask0 == 0UL)
                continue;

            var viewMask = ZOpeningChunk.CreateRectMask(slice.Lx0, slice.Ly0, slice.Lx1, slice.Ly1);
            var activeOpen = openMask0 & viewMask;
            if (activeOpen == 0UL)
                continue;

            for (var step = 1; step <= maxSteps; step++)
            {
                if (_lowerSiblingGridCompScratch[step] is { } sibGrid)
                {
                    var sibGridUid = _lowerSiblingGridScratch[step];
                    _openingCache.GetChunkMasks(sibGridUid, sibGrid, chunkIdx, out var sibOpen, out var sibNonEmpty);

                    if (!_lowerVisibleScratch[step])
                    {
                        if ((activeOpen & sibNonEmpty) != 0UL)
                            _lowerVisibleScratch[step] = true;
                        else
                            _lowerNeedsFallbackScratch[step] = true;
                    }

                    activeOpen &= sibOpen;
                    if (activeOpen == 0UL)
                        break; // Solid floor on Deck -step covers 100% of visible openings in this chunk
                }
                else
                {
                    _lowerNeedsFallbackScratch[step] = true;
                }
            }
        }

        // 3) Rare spatial fallback ONLY for depths where openings looked over empty space relative to sibling grids
        //    (e.g. a ship flying underneath a station hull, or a standalone non-sibling grid on a lower Z-map)
        var computedViewWorldBox = false;
        Box2 viewWorldBox = default;

        for (var step = 1; step <= maxSteps; step++)
        {
            if (_lowerVisibleScratch[step] || !_lowerNeedsFallbackScratch[step])
                continue;

            if (!computedViewWorldBox)
            {
                var worldCenter = _transform.GetWorldPosition(anchorXform);
                var halfExtent = PriorityViewSizeDefault * deckPvsScale * 0.5f + WorldContentQueryMargin;
                viewWorldBox = new Box2(
                    worldCenter.X - halfExtent,
                    worldCenter.Y - halfExtent,
                    worldCenter.X + halfExtent,
                    worldCenter.Y + halfExtent);
                computedViewWorldBox = true;
            }

            var ignoreSibling = _lowerSiblingGridCompScratch[step] != null
                ? _lowerSiblingGridScratch[step]
                : (EntityUid?) null;

            if (HasLowerDeckWorldContent(
                    _lowerMapScratch[step],
                    _lowerMapIdScratch[step],
                    viewWorldBox,
                    ignoreSibling,
                    out var blockedFurtherCascade))
            {
                _lowerVisibleScratch[step] = true;
            }

            if (ignoreSibling == null && blockedFurtherCascade)
            {
                // A non-sibling solid grid on Deck -step covers the entire view box -> stop cascading further
                for (var deeper = step + 1; deeper <= maxSteps; deeper++)
                {
                    _lowerVisibleScratch[deeper] = false;
                    _lowerNeedsFallbackScratch[deeper] = false;
                }

                break;
            }
        }

        // 4) Activate at most ONE full-PVS eye per visible deck (above +1 and below -1..-maxSteps)
        if (seesUpperDeck)
        {
            ActivateDeckEye(
                session,
                viewer,
                currentDepth + 1,
                upperMapUid,
                upperMapId,
                upperSiblingGrid,
                anchorXform,
                deckPvsScale,
                curTime);
        }

        for (var step = 1; step <= maxSteps; step++)
        {
            if (!_lowerVisibleScratch[step])
                continue;

            EntityUid? siblingGrid = _lowerSiblingGridCompScratch[step] != null
                ? _lowerSiblingGridScratch[step]
                : null;

            ActivateDeckEye(
                session,
                viewer,
                currentDepth - step,
                _lowerMapScratch[step],
                _lowerMapIdScratch[step],
                siblingGrid,
                anchorXform,
                deckPvsScale,
                curTime);
        }
    }

    private void EvaluateOffGridViewer(
        ICommonSession session,
        ActiveZViewerPvsComponent viewer,
        TransformComponent anchorXform,
        EntityUid currentMapUid,
        int currentDepth,
        float deckPvsScale,
        TimeSpan curTime)
    {
        var worldPos = _transform.GetWorldPosition(anchorXform);
        var halfExtent = PriorityViewSizeDefault * deckPvsScale * 0.5f + WorldContentQueryMargin;
        var worldBox = new Box2(
            worldPos.X - halfExtent,
            worldPos.Y - halfExtent,
            worldPos.X + halfExtent,
            worldPos.Y + halfExtent);

        if (viewer.LookUpActive &&
            _zLevels.TryGetMapOffset(currentMapUid, 1, out var upperMapUid) &&
            _mapQuery.TryComp(upperMapUid, out var upperMapComp) &&
            HasLowerDeckWorldContent(upperMapUid, upperMapComp.MapId, worldBox, ignoreGridUid: null, out _))
        {
            ActivateDeckEye(
                session,
                viewer,
                currentDepth + 1,
                upperMapUid,
                upperMapComp.MapId,
                siblingGridUid: null,
                anchorXform,
                deckPvsScale,
                curTime);
        }

        var limit = Math.Min(_maxBelow, MaxSupportedDepthOffset);
        for (var step = 1; step <= limit; step++)
        {
            if (!_zLevels.TryGetMapOffset(currentMapUid, -step, out var targetMapUid) ||
                !_mapQuery.TryComp(targetMapUid, out var targetMapComp))
            {
                break;
            }

            if (HasLowerDeckWorldContent(targetMapUid, targetMapComp.MapId, worldBox, ignoreGridUid: null, out var blockedFurther))
            {
                ActivateDeckEye(
                    session,
                    viewer,
                    currentDepth - step,
                    targetMapUid,
                    targetMapComp.MapId,
                    siblingGridUid: null,
                    anchorXform,
                    deckPvsScale,
                    curTime);
            }

            if (blockedFurther)
                break;
        }
    }

    private void ActivateDeckEye(
        ICommonSession session,
        ActiveZViewerPvsComponent viewer,
        int targetDepth,
        EntityUid targetMapUid,
        MapId targetMapId,
        EntityUid? siblingGridUid,
        TransformComponent anchorXform,
        float pvsScale,
        TimeSpan curTime)
    {
        var eyeEntry = EnsureDeckEye(viewer, targetDepth);

        if (siblingGridUid is { } sibUid)
        {
            var desiredLocal = anchorXform.LocalPosition;
            var withinDeadband = eyeEntry.Subscribed &&
                                 eyeEntry.ParentGridUid == sibUid &&
                                 MathF.Abs(eyeEntry.LastPvsScale - pvsScale) <= EyeScaleDeadband &&
                                 Vector2.DistanceSquared(eyeEntry.LastLocalPos, desiredLocal) <= EyeMoveDeadbandSq;

            if (!withinDeadband)
            {
                // Moving-ship lockstep: parent directly to aligned sibling deck grid!
                _transform.SetCoordinates(eyeEntry.EyeUid, new EntityCoordinates(sibUid, desiredLocal));
                eyeEntry.ParentGridUid = sibUid;
                eyeEntry.LastMapUid = targetMapUid;
                eyeEntry.LastLocalPos = desiredLocal;

                if (MathF.Abs(eyeEntry.LastPvsScale - pvsScale) > 0.01f)
                {
                    _eye.SetPvsScale(eyeEntry.EyeUid, pvsScale);
                    eyeEntry.LastPvsScale = pvsScale;
                }
            }
        }
        else
        {
            var desiredWorld = _transform.GetWorldPosition(anchorXform);
            var withinDeadband = eyeEntry.Subscribed &&
                                 eyeEntry.ParentGridUid == null &&
                                 eyeEntry.LastMapUid == targetMapUid &&
                                 MathF.Abs(eyeEntry.LastPvsScale - pvsScale) <= EyeScaleDeadband &&
                                 Vector2.DistanceSquared(eyeEntry.LastLocalPos, desiredWorld) <= EyeMoveDeadbandSq;

            if (!withinDeadband)
            {
                _transform.SetMapCoordinates(eyeEntry.EyeUid, new MapCoordinates(desiredWorld, targetMapId));
                eyeEntry.ParentGridUid = null;
                eyeEntry.LastMapUid = targetMapUid;
                eyeEntry.LastLocalPos = desiredWorld;

                if (MathF.Abs(eyeEntry.LastPvsScale - pvsScale) > 0.01f)
                {
                    _eye.SetPvsScale(eyeEntry.EyeUid, pvsScale);
                    eyeEntry.LastPvsScale = pvsScale;
                }
            }
        }

        if (!eyeEntry.Subscribed)
        {
            _viewSubscriber.AddViewSubscriber(eyeEntry.EyeUid, session);
            eyeEntry.Subscribed = true;
        }

        eyeEntry.SeenInCurrentEval = true;
        eyeEntry.Active = true;
        eyeEntry.LastSeenTime = curTime;
    }

    private bool HasAnyStairInTileBox(
        EntityUid gridUid,
        MapGridComponent grid,
        ZOpeningCacheComponent cache,
        Vector2i anchorTile,
        HashSet<EntityUid> stairs,
        int minTileX,
        int minTileY,
        int maxTileX,
        int maxTileY)
    {
        var anchorCenter = new Vector2(anchorTile.X + 0.5f, anchorTile.Y + 0.5f);
        foreach (var stairUid in stairs)
        {
            if (TerminatingOrDeleted(stairUid) || !_xformQuery.TryComp(stairUid, out var stairXform))
                continue;

            var tile = _map.LocalToTile(gridUid, grid, stairXform.Coordinates);
            if (tile.X >= minTileX && tile.X <= maxTileX &&
                tile.Y >= minTileY && tile.Y <= maxTileY &&
                TileVisibilitySystem.HasLineOfSightTileCoords(cache, anchorCenter, new Vector2(tile.X + 0.5f, tile.Y + 0.5f)))
            {
                return true;
            }
        }

        return false;
    }

    private bool HasLowerDeckWorldContent(
        EntityUid targetMapUid,
        MapId targetMapId,
        Box2 worldBox,
        EntityUid? ignoreGridUid,
        out bool blockedFurtherCascade)
    {
        blockedFurtherCascade = false;

        _gridsScratch.Clear();
        _map.FindGridsIntersecting(targetMapId, worldBox, ref _gridsScratch, approx: true);

        var hasAnyGrid = false;
        for (var i = 0; i < _gridsScratch.Count; i++)
        {
            var gridEnt = _gridsScratch[i];
            if (ignoreGridUid != null && gridEnt.Owner == ignoreGridUid.Value)
                continue;

            hasAnyGrid = true;

            if (!blockedFurtherCascade)
            {
                var inv = _transform.GetInvWorldMatrix(gridEnt.Owner);
                var localBox = TransformBox(worldBox, inv);
                if (!_openingCache.HasAnyOpeningInLocalBounds(gridEnt.Owner, gridEnt.Comp, localBox))
                    blockedFurtherCascade = true;
            }
        }

        if (hasAnyGrid)
            return true;

        return _lookup.AnyLocalEntitiesIntersecting(targetMapUid, worldBox, LowerPvsContentFlags);
    }

    private PooledDeckEye EnsureDeckEye(ActiveZViewerPvsComponent viewer, int depth)
    {
        if (viewer.EyesByDepth.TryGetValue(depth, out var entry) && !TerminatingOrDeleted(entry.EyeUid))
            return entry;

        var eyeUid = SpawnDeckEyeEntity();
        if (entry == null)
        {
            entry = new PooledDeckEye
            {
                EyeUid = eyeUid,
                Subscribed = false,
                LastPvsScale = 1f,
            };
            viewer.EyesByDepth[depth] = entry;
        }
        else
        {
            entry.EyeUid = eyeUid;
            entry.Subscribed = false;
            entry.Active = false;
            entry.ParentGridUid = null;
            entry.LastMapUid = null;
            entry.LastPvsScale = 1f;
        }

        return entry;
    }

    private EntityUid SpawnDeckEyeEntity()
    {
        var eyeUid = Spawn(null, MapCoordinates.Nullspace);
        EnsureComp<ZUnsavedTransientComponent>(eyeUid);
        EnsureComp<EyeComponent>(eyeUid);
        _eye.SetDrawFov(eyeUid, false);
        _eye.SetPvsScale(eyeUid, 1f);
        // Hide pooled deck eyes from all other sessions via a reserved PVS visibility layer bit
        // while AddForcedEntities still sends them to the owning subscriber.
        _visibility.SetLayer(eyeUid, ReservedDeckEyeVisibilityLayer);
        return eyeUid;
    }

    private static void ResetSeenFlagsForEval(ActiveZViewerPvsComponent viewer)
    {
        foreach (var (_, entry) in viewer.EyesByDepth)
            entry.SeenInCurrentEval = false;
    }

    private static void MarkUnseenEyesInactive(ActiveZViewerPvsComponent viewer, TimeSpan curTime)
    {
        foreach (var (_, entry) in viewer.EyesByDepth)
        {
            if (!entry.Subscribed || entry.SeenInCurrentEval)
                continue;

            if (entry.Active)
            {
                entry.Active = false;
                entry.InactiveSince = curTime;
            }
        }
    }

    private void PruneExpiredHysteresisEyes(ActiveZViewerPvsComponent viewer, TimeSpan curTime, bool immediate)
    {
        if (viewer.Session == null)
            return;

        foreach (var (_, entry) in viewer.EyesByDepth)
        {
            if (!entry.Subscribed)
                continue;

            if (!immediate && (entry.Active || curTime - entry.InactiveSince < _hysteresis))
                continue;

            if (!TerminatingOrDeleted(entry.EyeUid))
            {
                _viewSubscriber.RemoveViewSubscriber(entry.EyeUid, viewer.Session);
                _transform.DetachEntity(entry.EyeUid, Transform(entry.EyeUid));
            }

            entry.Subscribed = false;
            entry.Active = false;
            entry.SeenInCurrentEval = false;
            entry.ParentGridUid = null;
            entry.LastMapUid = null;
        }
    }

    private void CleanupViewerEyes(ActiveZViewerPvsComponent viewer, bool deleteEntities)
    {
        foreach (var (_, entry) in viewer.EyesByDepth)
        {
            if (TerminatingOrDeleted(entry.EyeUid))
                continue;

            if (entry.Subscribed && viewer.Session != null)
            {
                _viewSubscriber.RemoveViewSubscriber(entry.EyeUid, viewer.Session);
                entry.Subscribed = false;
            }

            if (deleteEntities)
                QueueDel(entry.EyeUid);
        }

        if (deleteEntities)
            viewer.EyesByDepth.Clear();
    }

    private static Box2 TransformBox(Box2 box, in Matrix3x2 matrix)
    {
        var c0 = Vector2.Transform(box.BottomLeft, matrix);
        var c1 = Vector2.Transform(box.BottomRight, matrix);
        var c2 = Vector2.Transform(box.TopLeft, matrix);
        var c3 = Vector2.Transform(box.TopRight, matrix);

        var minX = MathF.Min(MathF.Min(c0.X, c1.X), MathF.Min(c2.X, c3.X));
        var minY = MathF.Min(MathF.Min(c0.Y, c1.Y), MathF.Min(c2.Y, c3.Y));
        var maxX = MathF.Max(MathF.Max(c0.X, c1.X), MathF.Max(c2.X, c3.X));
        var maxY = MathF.Max(MathF.Max(c0.Y, c1.Y), MathF.Max(c2.Y, c3.Y));
        return new Box2(minX, minY, maxX, maxY);
    }
}
