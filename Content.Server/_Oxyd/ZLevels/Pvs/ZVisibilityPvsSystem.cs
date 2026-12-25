using System.Numerics;
using Content.Server._Oxyd.ZLevels.Systems;
using Content.Shared._Oxyd;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared._Oxyd.ZLevels.Stairs;
using Content.Shared._Oxyd.ZLevels.Systems;
using Robust.Server.GameObjects;
using Robust.Server.GameStates;
using Robust.Server.Player;
using Robust.Shared.Configuration;
using Robust.Shared.Enums;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.ZLevels.Pvs;

/// <summary>
/// Four-stage visibility-filtered multi-Z PVS controller (zero <c>RobustToolbox/</c> modifications):
/// 1. Consumes event-driven 8x8 <see cref="ZOpeningCacheComponent"/> (<c>OpenTileMask</c> &amp; <c>OccluderMask</c>).
/// 2. Movement- &amp; revision-triggered bounded 8-octant shadowcasting (5 Hz cap) anchored at <c>EyeComponent.Target ?? AttachedEntity</c>.
/// 3. Recursive multi-level opening cascade (stops immediately below solid decks).
/// 4. Clusters visible openings into &lt;= 4 tight boxes backed by grid-parented pooled <c>ZApertureEye</c>s
///    (<c>PvsScale &gt;= 0.25f</c> preventing LOD drop) plus <c>ExpandPvsEvent</c> for pinpoint stair peeking.
/// </summary>
public sealed partial class ZVisibilityPvsSystem : EntitySystem
{
    [Dependency] private ServerZLevelsSystem _zLevels = default!;
    [Dependency] private ZOpeningCacheSystem _openingCache = default!;
    [Dependency] private SharedZStairSystem _stairs = default!;
    [Dependency] private ViewSubscriberSystem _viewSubscriber = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedEyeSystem _eye = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private IPlayerManager _player = default!;
    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private IGameTiming _timing = default!;

    private EntityQuery<ActiveZViewerPvsComponent> _viewerQuery;
    private EntityQuery<EyeComponent> _eyeQuery;
    private EntityQuery<TransformComponent> _xformQuery;
    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<ZOpeningCacheComponent> _cacheQuery;

    public const int ShadowcastRadius = 15;
    public const int MaxClustersPerDepth = 4;
    private const float ClusterMergeAreaSlack = 1.35f;
    private const float ClusterMarginTiles = 2.0f;
    private const float PriorityViewSizeDefault = 25.0f;
    private const float EyeScaleDeadband = 0.12f;
    private const int EmptyLowerDeckBoundsMarginTiles = 10;
    private const LookupFlags LowerPvsContentFlags =
        LookupFlags.Approximate | LookupFlags.Dynamic | LookupFlags.Static | LookupFlags.Sundries;

    // 8-octant transform matrices (xx, xy, yx, yy)
    private static readonly (int XX, int XY, int YX, int YY)[] Octants =
    [
        (1, 0, 0, 1),
        (0, 1, 1, 0),
        (0, -1, 1, 0),
        (-1, 0, 0, 1),
        (-1, 0, 0, -1),
        (0, -1, -1, 0),
        (0, 1, -1, 0),
        (1, 0, 0, -1),
    ];

    private int _maxBelow = OxydCvars.ZPvsMaxBelow.DefaultValue;
    private float _updateInterval = 1f / OxydCvars.ZPvsUpdateHz.DefaultValue;
    private TimeSpan _hysteresis = TimeSpan.FromSeconds(OxydCvars.ZPvsHysteresisSeconds.DefaultValue);
    private float _minPvsScale = OxydCvars.ZMinAperturePvsScale.DefaultValue;

    // Reusable scratch buffers (zero per-evaluation GC churn)
    private readonly List<Vector2i> _currentOpenTiles = new(128);
    private readonly List<Vector2i> _nextOpenTiles = new(128);
    private readonly List<Box2i> _clusters = new(8);
    private readonly Stack<(int Row, float MinSlope, float MaxSlope)> _shadowStack = new(64);
    private readonly bool[] _visitedScratch = new bool[(ShadowcastRadius * 2 + 1) * (ShadowcastRadius * 2 + 1)];
    private readonly HashSet<int> _activeDepthsThisEval = new(8);
    private readonly Dictionary<ICommonSession, EntityUid> _sessionToViewer = new();
    private List<Entity<MapGridComponent>> _gridsScratch = new(8);

    public override void Initialize()
    {
        base.Initialize();

        _viewerQuery = GetEntityQuery<ActiveZViewerPvsComponent>();
        _eyeQuery = GetEntityQuery<EyeComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
        _gridQuery = GetEntityQuery<MapGridComponent>();
        _cacheQuery = GetEntityQuery<ZOpeningCacheComponent>();

        Subs.CVar(_cfg, OxydCvars.ZPvsMaxBelow, v => _maxBelow = Math.Clamp(v, 0, 10), true);
        Subs.CVar(_cfg, OxydCvars.ZPvsUpdateHz, v => _updateInterval = 1f / Math.Clamp(v, 0.5f, 30f), true);
        Subs.CVar(_cfg, OxydCvars.ZPvsHysteresisSeconds, v => _hysteresis = TimeSpan.FromSeconds(Math.Clamp(v, 0f, 10f)), true);
        Subs.CVar(_cfg, OxydCvars.ZMinAperturePvsScale, v => _minPvsScale = Math.Clamp(v, 0.2f, 1f), true);

        _player.PlayerStatusChanged += OnPlayerStatusChanged;
    }

    public override void Shutdown()
    {
        base.Shutdown();
        _player.PlayerStatusChanged -= OnPlayerStatusChanged;
        _sessionToViewer.Clear();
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
    private void OnOpeningCacheChanged(ref ZOpeningCacheChangedEvent args)
    {
        // Mark any viewer standing on the modified grid dirty so changes take effect promptly
        var query = EntityQueryEnumerator<ActiveZViewerPvsComponent>();
        while (query.MoveNext(out _, out var viewer))
        {
            if (viewer.LastGridUid == args.GridUid)
                viewer.ForceDirty = true;
        }
    }

    [SubscribeLocalEvent]
    private void OnExpandPvs(Entity<ActiveZViewerPvsComponent> ent, ref ExpandPvsEvent args)
    {
        if (ent.Comp.ExpandPvsEntities.Count == 0)
            return;

        args.Entities ??= new List<EntityUid>(ent.Comp.ExpandPvsEntities.Count);
        for (var i = 0; i < ent.Comp.ExpandPvsEntities.Count; i++)
        {
            var target = ent.Comp.ExpandPvsEntities[i];
            if (!TerminatingOrDeleted(target))
                args.Entities.Add(target);
        }
    }

    /// <summary>
    /// Updates pinpoint entities injected into <see cref="ExpandPvsEvent"/> for a session
    /// (used by Phase 7 continuous upward stairs to stream landing entities without spawning full eyes).
    /// </summary>
    public void SetExpandPvsEntities(ICommonSession session, IReadOnlyList<EntityUid> entities)
    {
        if (!_sessionToViewer.TryGetValue(session, out var viewerUid) ||
            !_viewerQuery.TryComp(viewerUid, out var viewer))
        {
            return;
        }

        viewer.ExpandPvsEntities.Clear();
        for (var i = 0; i < entities.Count; i++)
        {
            if (!TerminatingOrDeleted(entities[i]))
                viewer.ExpandPvsEntities.Add(entities[i]);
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
    /// Returns the number of currently subscribed lower/upper aperture eyes for <paramref name="session"/>.
    /// </summary>
    public int GetActiveApertureEyeCount(ICommonSession session, int? depthFilter = null)
    {
        if (!_sessionToViewer.TryGetValue(session, out var viewerUid) ||
            !_viewerQuery.TryComp(viewerUid, out var viewer))
        {
            return 0;
        }

        var count = 0;
        foreach (var (depth, eyes) in viewer.EyesByDepth)
        {
            if (depthFilter != null && depth != depthFilter.Value)
                continue;

            for (var i = 0; i < eyes.Count; i++)
            {
                if (eyes[i].Subscribed)
                    count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Returns a snapshot of currently subscribed aperture eye metadata for inspection/testing.
    /// </summary>
    public List<(int Depth, EntityUid EyeUid, EntityUid? ParentUid, float PvsScale)> GetActiveApertureEyes(ICommonSession session)
    {
        var list = new List<(int, EntityUid, EntityUid?, float)>();
        if (!_sessionToViewer.TryGetValue(session, out var viewerUid) ||
            !_viewerQuery.TryComp(viewerUid, out var viewer))
        {
            return list;
        }

        foreach (var (depth, eyes) in viewer.EyesByDepth)
        {
            for (var i = 0; i < eyes.Count; i++)
            {
                if (!eyes[i].Subscribed || TerminatingOrDeleted(eyes[i].EyeUid))
                    continue;

                var parent = _xformQuery.TryComp(eyes[i].EyeUid, out var xform) ? xform.ParentUid : (EntityUid?) null;
                list.Add((depth, eyes[i].EyeUid, parent, eyes[i].LastPvsScale));
            }
        }

        return list;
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

    private void EvaluateViewer(EntityUid viewerUid, ActiveZViewerPvsComponent viewer, TimeSpan curTime)
    {
        var session = viewer.Session!;

        // Remote-eye safe spatial anchor: honors SurveillanceCameraProgram, drones, admin spectating!
        var anchorUid = _eyeQuery.TryComp(viewerUid, out var eyeComp) &&
                        eyeComp.Target is { } eyeTarget &&
                        !TerminatingOrDeleted(eyeTarget)
            ? eyeTarget
            : viewerUid;

        if (!_xformQuery.TryComp(anchorUid, out var anchorXform) || anchorXform.MapUid is not { } mapUid)
        {
            PruneExpiredHysteresisEyes(viewer, curTime, immediate: true);
            viewer.LastMapUid = null;
            return;
        }

        var mapChanged = mapUid != viewer.LastMapUid || anchorUid != viewer.LastAnchorUid;
        var gridUid = anchorXform.GridUid;
        var gridChanged = gridUid != viewer.LastGridUid;

        Vector2i anchorTile = default;
        var cacheRevision = -1;
        MapGridComponent? grid = null;

        if (gridUid is { } gUid && _gridQuery.TryComp(gUid, out grid))
        {
            anchorTile = _map.LocalToTile(gUid, grid, anchorXform.Coordinates);
            if (_cacheQuery.TryComp(gUid, out var cache))
                cacheRevision = cache.Revision;
        }

        var movedTile = anchorTile != viewer.LastAnchorTile;
        var cacheChanged = cacheRevision != viewer.LastCacheRevision;

        // Skip evaluation if nothing changed (and rate-limit to ZPvsUpdateHz unless map/anchor changed)
        if (!viewer.ForceDirty && !mapChanged && !gridChanged && !movedTile && !cacheChanged)
            return;

        if (!mapChanged && curTime < viewer.NextEvalTime)
            return;

        viewer.ForceDirty = false;
        viewer.LastAnchorUid = anchorUid;
        viewer.LastMapUid = mapUid;
        viewer.LastGridUid = gridUid;
        viewer.LastAnchorTile = anchorTile;
        viewer.LastCacheRevision = cacheRevision;
        viewer.NextEvalTime = curTime + TimeSpan.FromSeconds(_updateInterval);

        if (mapChanged)
        {
            // Immediately detach stale eyes from previous map/stack to avoid leaking old deck chunks
            PruneExpiredHysteresisEyes(viewer, curTime, immediate: true);
        }

        if (_maxBelow <= 0 || !_zLevels.TryGetZNetwork(mapUid, out _))
            return;

        var currentDepth = _zLevels.GetDepth(mapUid);
        _activeDepthsThisEval.Clear();

        if (gridUid is { } activeGridUid && grid != null)
        {
            EvaluateGridViewer(session, viewer, activeGridUid, grid, mapUid, currentDepth, anchorTile, curTime);
            EvaluateUpwardStairPeek(session, viewer, activeGridUid, grid, mapUid, currentDepth, anchorTile, curTime);
        }
        else
        {
            // Off-grid in open space on a Z-map: stream a single aperture eye directly below
            EvaluateOffGridViewer(session, viewer, anchorXform, mapUid, currentDepth, curTime);
        }
    }

    /// <summary>
    /// Streams a tight 3.5m aperture on Deck +1 around any visible upward <see cref="ZStairComponent"/>
    /// within the viewer's 2D view range so entities at the top of continuous stairs render before ascending.
    /// </summary>
    private void EvaluateUpwardStairPeek(
        ICommonSession session,
        ActiveZViewerPvsComponent viewer,
        EntityUid gridUid,
        MapGridComponent grid,
        EntityUid currentMapUid,
        int currentDepth,
        Vector2i anchorTile,
        TimeSpan curTime)
    {
        if (!_zLevels.TryGetMapOffset(currentMapUid, 1, out var upperMapUid) ||
            !TryComp<MapComponent>(upperMapUid, out var upperMapComp))
        {
            return;
        }

        var hasSiblingUpper = _zLevels.TryGetDeckGridOffset(gridUid, 1, out var siblingUpperGrid) &&
                              _gridQuery.HasComp(siblingUpperGrid);
        var upperDepth = currentDepth + 1;
        var slot = 0;

        var stairQuery = EntityQueryEnumerator<ZStairComponent, TransformComponent>();
        while (stairQuery.MoveNext(out var stairUid, out var stair, out var stairXform))
        {
            if (slot >= MaxClustersPerDepth)
                break;

            if (stair.IsUpper || !stairXform.Anchored || stairXform.GridUid != gridUid)
                continue;

            var stairTile = _map.LocalToTile(gridUid, grid, stairXform.Coordinates);
            var dx = Math.Abs(stairTile.X - anchorTile.X);
            var dy = Math.Abs(stairTile.Y - anchorTile.Y);
            if (dx > ShadowcastRadius || dy > ShadowcastRadius)
                continue;

            // Skip upward stairs hidden behind a wall on Deck 0
            if (!IsTileInDirectLineOfSight(gridUid, anchorTile, stairTile))
                continue;

            _activeDepthsThisEval.Add(upperDepth);
            var pool = GetOrCreatePool(viewer, upperDepth);
            var eyeEntry = EnsurePoolSlot(pool, slot++);

            var ascentDir = _stairs.GetStairAscentWorldDir(stairUid);
            var peekOffsetMeters = MathF.Min(stair.PortalPeekDepth * 0.5f, 1.75f);

            if (hasSiblingUpper)
            {
                var localAscent = (-_transform.GetWorldRotation(gridUid)).RotateVec(ascentDir);
                var peekLocal = stairXform.LocalPosition + localAscent * peekOffsetMeters;
                _transform.SetCoordinates(eyeEntry.EyeUid, new EntityCoordinates(siblingUpperGrid, peekLocal));
                eyeEntry.ParentGridUid = siblingUpperGrid;
            }
            else
            {
                var peekWorld = _transform.GetWorldPosition(stairXform) + ascentDir * peekOffsetMeters;
                _transform.SetMapCoordinates(eyeEntry.EyeUid, new MapCoordinates(peekWorld, upperMapComp.MapId));
                eyeEntry.ParentGridUid = null;
            }

            var pvsScale = ComputeAperturePvsScale(1.75f, 1.75f);
            if (MathF.Abs(eyeEntry.LastPvsScale - pvsScale) > 0.01f)
            {
                _eye.SetPvsScale(eyeEntry.EyeUid, pvsScale);
                eyeEntry.LastPvsScale = pvsScale;
            }

            if (!eyeEntry.Subscribed)
            {
                _viewSubscriber.AddViewSubscriber(eyeEntry.EyeUid, session);
                eyeEntry.Subscribed = true;
            }

            eyeEntry.LastSeenTime = curTime;
        }
    }

    private bool IsTileInDirectLineOfSight(EntityUid gridUid, Vector2i fromTile, Vector2i toTile)
    {
        var x0 = fromTile.X;
        var y0 = fromTile.Y;
        var x1 = toTile.X;
        var y1 = toTile.Y;

        var dx = Math.Abs(x1 - x0);
        var dy = Math.Abs(y1 - y0);
        var sx = x0 < x1 ? 1 : -1;
        var sy = y0 < y1 ? 1 : -1;
        var err = dx - dy;

        while (x0 != x1 || y0 != y1)
        {
            if ((x0 != fromTile.X || y0 != fromTile.Y) &&
                _openingCache.IsTileOccluded(gridUid, new Vector2i(x0, y0)))
            {
                return false;
            }

            var e2 = 2 * err;
            if (e2 > -dy)
            {
                err -= dy;
                x0 += sx;
            }
            if (e2 < dx)
            {
                err += dx;
                y0 += sy;
            }
        }

        return true;
    }

    private void EvaluateGridViewer(
        ICommonSession session,
        ActiveZViewerPvsComponent viewer,
        EntityUid gridUid,
        MapGridComponent grid,
        EntityUid currentMapUid,
        int currentDepth,
        Vector2i anchorTile,
        TimeSpan curTime)
    {
        // Stage 2 Fast-Path: O(1) 8x8 chunk bitmask check over 2D view bounds!
        var localViewBox = new Box2(
            (anchorTile.X - ShadowcastRadius) * grid.TileSize,
            (anchorTile.Y - ShadowcastRadius) * grid.TileSize,
            (anchorTile.X + ShadowcastRadius + 1) * grid.TileSize,
            (anchorTile.Y + ShadowcastRadius + 1) * grid.TileSize);

        if (!_openingCache.HasAnyOpeningInLocalBounds(gridUid, localViewBox))
            return; // 100% enclosed solid floor -> ZERO lower-deck chunks streamed!

        // Stage 2 Shadowcast: bounded 8-octant symmetric shadowcasting over OccluderMask
        ComputeVisibleOpenTiles(gridUid, anchorTile, ShadowcastRadius, _currentOpenTiles);
        if (_currentOpenTiles.Count == 0)
            return; // Openings exist in AABB but all are hidden behind walls -> ZERO lower-deck chunks streamed!

        // Stage 3 & 4: Recursive downward cascade with tight clustering & grid-parented pooled eyes
        var currentGridOnDepth = gridUid;
        for (var step = 1; step <= _maxBelow; step++)
        {
            if (_currentOpenTiles.Count == 0)
                break;

            if (!_zLevels.TryGetMapOffset(currentMapUid, -step, out var targetMapUid))
                break;

            var targetDepth = currentDepth - step;
            var hasSiblingGrid = _zLevels.TryGetDeckGridOffset(gridUid, -step, out var siblingGridUid);
            var targetMapId = Comp<MapComponent>(targetMapUid).MapId;

            ClusterOpenTiles(_currentOpenTiles, _clusters);
            _activeDepthsThisEval.Add(targetDepth);

            var pool = GetOrCreatePool(viewer, targetDepth);
            var usedSlot = 0;
            var gridWorldMatrix = _transform.GetWorldMatrix(gridUid);
            var hasValidSibling = hasSiblingGrid && _gridQuery.HasComp(siblingGridUid);
            ZOpeningCacheComponent? siblingCache = null;
            if (hasValidSibling && _gridQuery.TryComp(siblingGridUid, out var sibGridComp))
                siblingCache = _openingCache.EnsureCache(siblingGridUid, sibGridComp);

            for (var c = 0; c < _clusters.Count; c++)
            {
                var box = _clusters[c];
                var boxLeft = box.Left * grid.TileSize;
                var boxBottom = box.Bottom * grid.TileSize;
                var boxRight = box.Right * grid.TileSize;
                var boxTop = box.Top * grid.TileSize;
                var centerLocal = new Vector2((boxLeft + boxRight) * 0.5f, (boxBottom + boxTop) * 0.5f);
                var halfW = (boxRight - boxLeft) * 0.5f;
                var halfH = (boxTop - boxBottom) * 0.5f;
                var pvsScale = ComputeAperturePvsScale(halfW, halfH);

                // Avoid streaming useless PVS aperture eyes on empty regions of lower maps (e.g. far from any lower deck grid/entities)
                if (!HasLowerDeckPvsContent(targetMapUid, targetMapId, gridWorldMatrix, box, centerLocal, pvsScale, hasValidSibling, siblingCache))
                    continue;

                var eyeEntry = EnsurePoolSlot(pool, usedSlot++);
                if (hasValidSibling)
                {
                    // Deadband: if the already-subscribed eye on this sibling grid still covers the cluster box
                    // and scale hasn't shifted significantly, skip SetCoordinates / SetPvsScale churn!
                    var alreadyCovers = eyeEntry.Subscribed &&
                                        eyeEntry.ParentGridUid == siblingGridUid &&
                                        MathF.Abs(eyeEntry.LastPvsScale - pvsScale) <= EyeScaleDeadband &&
                                        boxLeft >= eyeEntry.LastLocalPos.X - eyeEntry.LastCoveredHalfExtent &&
                                        boxRight <= eyeEntry.LastLocalPos.X + eyeEntry.LastCoveredHalfExtent &&
                                        boxBottom >= eyeEntry.LastLocalPos.Y - eyeEntry.LastCoveredHalfExtent &&
                                        boxTop <= eyeEntry.LastLocalPos.Y + eyeEntry.LastCoveredHalfExtent;

                    if (!alreadyCovers)
                    {
                        // Moving-ship lockstep fix: parent directly to aligned sibling deck grid!
                        _transform.SetCoordinates(eyeEntry.EyeUid, new EntityCoordinates(siblingGridUid, centerLocal));
                        eyeEntry.ParentGridUid = siblingGridUid;
                        eyeEntry.LastLocalPos = centerLocal;

                        if (MathF.Abs(eyeEntry.LastPvsScale - pvsScale) > 0.01f)
                        {
                            _eye.SetPvsScale(eyeEntry.EyeUid, pvsScale);
                            eyeEntry.LastPvsScale = pvsScale;
                        }

                        eyeEntry.LastCoveredHalfExtent = MathF.Max(0f, PriorityViewSizeDefault * eyeEntry.LastPvsScale * 0.5f - ClusterMarginTiles);
                    }
                }
                else
                {
                    var worldCenter = Vector2.Transform(centerLocal, gridWorldMatrix);
                    _transform.SetMapCoordinates(eyeEntry.EyeUid, new MapCoordinates(worldCenter, targetMapId));
                    eyeEntry.ParentGridUid = null;
                    eyeEntry.LastLocalPos = worldCenter;

                    if (MathF.Abs(eyeEntry.LastPvsScale - pvsScale) > 0.01f)
                    {
                        _eye.SetPvsScale(eyeEntry.EyeUid, pvsScale);
                        eyeEntry.LastPvsScale = pvsScale;
                    }

                    eyeEntry.LastCoveredHalfExtent = MathF.Max(0f, PriorityViewSizeDefault * eyeEntry.LastPvsScale * 0.5f - ClusterMarginTiles);
                }

                if (!eyeEntry.Subscribed)
                {
                    _viewSubscriber.AddViewSubscriber(eyeEntry.EyeUid, session);
                    eyeEntry.Subscribed = true;
                }

                eyeEntry.LastSeenTime = curTime;
            }

            // Stage 3 cascade filter: intersect visible openings with Deck(-step)'s OpenTileMask
            if (step < _maxBelow)
            {
                if (hasSiblingGrid && _gridQuery.HasComp(siblingGridUid))
                {
                    _nextOpenTiles.Clear();
                    for (var i = 0; i < _currentOpenTiles.Count; i++)
                    {
                        var tile = _currentOpenTiles[i];
                        if (_openingCache.IsTileOpenDownward(siblingGridUid, tile))
                            _nextOpenTiles.Add(tile);
                    }

                    _currentOpenTiles.Clear();
                    _currentOpenTiles.AddRange(_nextOpenTiles);
                    currentGridOnDepth = siblingGridUid;
                }
                else
                {
                    // Check if lower map has any grid covering these tiles; if not, open space continues down
                    var worldCenter = Vector2.Transform(
                        new Vector2((anchorTile.X + 0.5f) * grid.TileSize, (anchorTile.Y + 0.5f) * grid.TileSize),
                        _transform.GetWorldMatrix(gridUid));
                    if (_map.TryFindGridAt(targetMapId, worldCenter, out var foundGridUid, out var foundGrid))
                    {
                        _nextOpenTiles.Clear();
                        for (var i = 0; i < _currentOpenTiles.Count; i++)
                        {
                            var worldPt = _map.GridTileToWorldPos(gridUid, grid, _currentOpenTiles[i]);
                            var lowerTile = _map.WorldToTile(foundGridUid, foundGrid, worldPt);
                            if (_openingCache.IsTileOpenDownward(foundGridUid, lowerTile))
                                _nextOpenTiles.Add(_currentOpenTiles[i]);
                        }

                        _currentOpenTiles.Clear();
                        _currentOpenTiles.AddRange(_nextOpenTiles);
                    }
                }
            }
        }
    }

    private void EvaluateOffGridViewer(
        ICommonSession session,
        ActiveZViewerPvsComponent viewer,
        TransformComponent anchorXform,
        EntityUid currentMapUid,
        int currentDepth,
        TimeSpan curTime)
    {
        var worldPos = _transform.GetWorldPosition(anchorXform);
        for (var step = 1; step <= _maxBelow; step++)
        {
            if (!_zLevels.TryGetMapOffset(currentMapUid, -step, out var targetMapUid))
                break;

            var targetDepth = currentDepth - step;
            var targetMapId = Comp<MapComponent>(targetMapUid).MapId;

            var pool = GetOrCreatePool(viewer, targetDepth);
            var eyeEntry = EnsurePoolSlot(pool, 0);
            _transform.SetMapCoordinates(eyeEntry.EyeUid, new MapCoordinates(worldPos, targetMapId));
            eyeEntry.ParentGridUid = null;

            if (MathF.Abs(eyeEntry.LastPvsScale - 1f) > 0.01f)
            {
                _eye.SetPvsScale(eyeEntry.EyeUid, 1f);
                eyeEntry.LastPvsScale = 1f;
            }

            if (!eyeEntry.Subscribed)
            {
                _viewSubscriber.AddViewSubscriber(eyeEntry.EyeUid, session);
                eyeEntry.Subscribed = true;
            }

            eyeEntry.LastSeenTime = curTime;
            _activeDepthsThisEval.Add(targetDepth);

            // Stop cascading if a solid grid covers the viewer's position on this lower deck
            if (_map.TryFindGridAt(targetMapId, worldPos, out var lowerGridUid, out var lowerGrid))
            {
                var localBox = new Box2(worldPos - new Vector2(ShadowcastRadius), worldPos + new Vector2(ShadowcastRadius));
                var inv = _transform.GetInvWorldMatrix(lowerGridUid);
                var c0 = Vector2.Transform(localBox.BottomLeft, inv);
                var c1 = Vector2.Transform(localBox.TopRight, inv);
                var min = Vector2.Min(c0, c1);
                var max = Vector2.Max(c0, c1);
                if (!_openingCache.HasAnyOpeningInLocalBounds(lowerGridUid, new Box2(min, max)))
                    break;
            }
        }
    }

    /// <summary>
    /// Bounded 8-octant shadowcasting over <see cref="ZOpeningCacheComponent"/> (<c>OccluderMask</c>),
    /// collecting only open tiles reachable by 2D line of sight from <paramref name="origin"/>.
    /// </summary>
    private void ComputeVisibleOpenTiles(EntityUid gridUid, Vector2i origin, int radius, List<Vector2i> results)
    {
        results.Clear();
        Array.Clear(_visitedScratch, 0, _visitedScratch.Length);

        var side = radius * 2 + 1;
        var radiusSq = radius * radius;

        void VisitTile(Vector2i tile)
        {
            var dx = tile.X - origin.X;
            var dy = tile.Y - origin.Y;
            if (dx * dx + dy * dy > radiusSq)
                return;

            var idx = (dy + radius) * side + (dx + radius);
            if (_visitedScratch[idx])
                return;

            _visitedScratch[idx] = true;
            if (_openingCache.IsTileOpenDownward(gridUid, tile))
                results.Add(tile);
        }

        VisitTile(origin);

        for (var oct = 0; oct < Octants.Length; oct++)
        {
            var (xx, xy, yx, yy) = Octants[oct];
            _shadowStack.Clear();
            _shadowStack.Push((1, 0f, 1f));

            while (_shadowStack.Count > 0)
            {
                var (row, minSlope, maxSlope) = _shadowStack.Pop();
                if (row > radius || minSlope > maxSlope)
                    continue;

                var prevBlocked = false;
                var nextMinSlope = minSlope;

                for (var col = (int) MathF.Floor(row * minSlope + 0.5f); col <= (int) MathF.Ceiling(row * maxSlope - 0.5f); col++)
                {
                    if (col > row)
                        break;

                    var tile = new Vector2i(
                        origin.X + col * xx + row * xy,
                        origin.Y + col * yx + row * yy);

                    var leftSlope = (col - 0.5f) / (row + 0.5f);
                    var rightSlope = (col + 0.5f) / (row - 0.5f);

                    if (rightSlope < minSlope)
                        continue;
                    if (leftSlope > maxSlope)
                        break;

                    VisitTile(tile);

                    var blocked = _openingCache.IsTileOccluded(gridUid, tile);
                    if (blocked)
                    {
                        if (!prevBlocked)
                        {
                            // Push visible gap before this occluder to next row using its far-left corner slope
                            // so diagonally touching room walls never leak visibility around corners.
                            var gapMax = MathF.Min(maxSlope, leftSlope);
                            if (gapMax >= nextMinSlope)
                                _shadowStack.Push((row + 1, nextMinSlope, gapMax));
                        }

                        prevBlocked = true;
                        nextMinSlope = MathF.Max(nextMinSlope, rightSlope);
                    }
                    else
                    {
                        prevBlocked = false;
                    }
                }

                if (!prevBlocked && nextMinSlope <= maxSlope)
                    _shadowStack.Push((row + 1, nextMinSlope, maxSlope));
            }
        }
    }

    /// <summary>
    /// Greedily clusters open tiles into &lt;= <see cref="MaxClustersPerDepth"/> tight axis-aligned boxes
    /// so separated windows do not inflate into a single huge full-screen aperture box.
    /// </summary>
    private static void ClusterOpenTiles(List<Vector2i> tiles, List<Box2i> clusters)
    {
        clusters.Clear();
        for (var i = 0; i < tiles.Count; i++)
        {
            var t = tiles[i];
            var tileBox = new Box2i(t.X, t.Y, t.X + 1, t.Y + 1);

            var bestIdx = -1;
            var bestAddedArea = int.MaxValue;

            for (var c = 0; c < clusters.Count; c++)
            {
                var cur = clusters[c];
                var merged = UnionBox(cur, tileBox);
                var curArea = Math.Max(1, cur.Width * cur.Height);
                var mergedArea = merged.Width * merged.Height;

                // Accept if touching/within 2 tiles OR combined area overhead stays within slack
                var distX = Math.Max(0, Math.Max(cur.Left - tileBox.Right, tileBox.Left - cur.Right));
                var distY = Math.Max(0, Math.Max(cur.Bottom - tileBox.Top, tileBox.Bottom - cur.Top));
                if ((distX <= 2 && distY <= 2) || mergedArea <= curArea * ClusterMergeAreaSlack + 4)
                {
                    var added = mergedArea - curArea;
                    if (added < bestAddedArea)
                    {
                        bestAddedArea = added;
                        bestIdx = c;
                    }
                }
            }

            if (bestIdx >= 0)
            {
                clusters[bestIdx] = UnionBox(clusters[bestIdx], tileBox);
            }
            else
            {
                clusters.Add(tileBox);
            }
        }

        // Collapse closest pair if count exceeds MaxClustersPerDepth
        while (clusters.Count > MaxClustersPerDepth)
        {
            var bestA = 0;
            var bestB = 1;
            var bestCost = int.MaxValue;

            for (var a = 0; a < clusters.Count; a++)
            {
                for (var b = a + 1; b < clusters.Count; b++)
                {
                    var merged = UnionBox(clusters[a], clusters[b]);
                    var cost = merged.Width * merged.Height - clusters[a].Width * clusters[a].Height - clusters[b].Width * clusters[b].Height;
                    if (cost < bestCost)
                    {
                        bestCost = cost;
                        bestA = a;
                        bestB = b;
                    }
                }
            }

            clusters[bestA] = UnionBox(clusters[bestA], clusters[bestB]);
            clusters.RemoveAt(bestB);
        }
    }

    private static Box2i UnionBox(Box2i a, Box2i b)
    {
        return new Box2i(
            Math.Min(a.Left, b.Left),
            Math.Min(a.Bottom, b.Bottom),
            Math.Max(a.Right, b.Right),
            Math.Max(a.Top, b.Top));
    }

    private bool HasLowerDeckPvsContent(
        EntityUid targetMapUid,
        MapId targetMapId,
        in Matrix3x2 gridWorldMatrix,
        Box2i clusterTileBox,
        Vector2 clusterCenterLocal,
        float pvsScale,
        bool hasSiblingGrid,
        ZOpeningCacheComponent? siblingCache)
    {
        if (hasSiblingGrid && siblingCache != null && siblingCache.HasAnyTiles)
        {
            var sb = siblingCache.GridTileBounds;
            if (clusterTileBox.Right + EmptyLowerDeckBoundsMarginTiles >= sb.Left &&
                clusterTileBox.Left - EmptyLowerDeckBoundsMarginTiles <= sb.Right &&
                clusterTileBox.Top + EmptyLowerDeckBoundsMarginTiles >= sb.Bottom &&
                clusterTileBox.Bottom - EmptyLowerDeckBoundsMarginTiles <= sb.Top)
            {
                return true;
            }
        }

        var worldCenter = Vector2.Transform(clusterCenterLocal, gridWorldMatrix);
        var halfExtent = PriorityViewSizeDefault * pvsScale * 0.5f + ClusterMarginTiles;
        var worldBox = new Box2(
            worldCenter.X - halfExtent,
            worldCenter.Y - halfExtent,
            worldCenter.X + halfExtent,
            worldCenter.Y + halfExtent);

        _gridsScratch.Clear();
        _map.FindGridsIntersecting(targetMapId, worldBox, ref _gridsScratch, approx: true);
        if (_gridsScratch.Count > 0)
            return true;

        return _lookup.AnyLocalEntitiesIntersecting(targetMapUid, worldBox, LowerPvsContentFlags);
    }

    private float ComputeAperturePvsScale(float halfW, float halfH)
    {
        var desiredScale = 2f * (MathF.Max(halfW, halfH) + ClusterMarginTiles) / PriorityViewSizeDefault;
        return Math.Clamp(desiredScale, _minPvsScale, 1.0f);
    }

    private static List<PooledApertureEye> GetOrCreatePool(ActiveZViewerPvsComponent viewer, int depth)
    {
        if (!viewer.EyesByDepth.TryGetValue(depth, out var list))
        {
            list = new List<PooledApertureEye>(2);
            viewer.EyesByDepth[depth] = list;
        }

        return list;
    }

    private PooledApertureEye EnsurePoolSlot(List<PooledApertureEye> pool, int index)
    {
        while (pool.Count <= index)
        {
            var eyeUid = Spawn(null, MapCoordinates.Nullspace);
            EnsureComp<EyeComponent>(eyeUid);
            _eye.SetDrawFov(eyeUid, false);
            pool.Add(new PooledApertureEye
            {
                EyeUid = eyeUid,
                Subscribed = false,
                LastPvsScale = 1f,
            });
        }

        var entry = pool[index];
        if (TerminatingOrDeleted(entry.EyeUid))
        {
            var eyeUid = Spawn(null, MapCoordinates.Nullspace);
            EnsureComp<EyeComponent>(eyeUid);
            _eye.SetDrawFov(eyeUid, false);
            entry.EyeUid = eyeUid;
            entry.Subscribed = false;
            entry.LastPvsScale = 1f;
        }

        return entry;
    }

    private void PruneExpiredHysteresisEyes(ActiveZViewerPvsComponent viewer, TimeSpan curTime, bool immediate)
    {
        if (viewer.Session == null)
            return;

        foreach (var (_, pool) in viewer.EyesByDepth)
        {
            for (var i = 0; i < pool.Count; i++)
            {
                var entry = pool[i];
                if (!entry.Subscribed)
                    continue;

                if (!immediate && curTime - entry.LastSeenTime < _hysteresis)
                    continue;

                if (!TerminatingOrDeleted(entry.EyeUid))
                {
                    _viewSubscriber.RemoveViewSubscriber(entry.EyeUid, viewer.Session);
                    _transform.DetachEntity(entry.EyeUid, Transform(entry.EyeUid));
                }

                entry.Subscribed = false;
                entry.ParentGridUid = null;
            }
        }
    }

    private void CleanupViewerEyes(ActiveZViewerPvsComponent viewer, bool deleteEntities)
    {
        foreach (var (_, pool) in viewer.EyesByDepth)
        {
            for (var i = 0; i < pool.Count; i++)
            {
                var entry = pool[i];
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
                pool.Clear();
        }

        if (deleteEntities)
            viewer.EyesByDepth.Clear();

        viewer.ExpandPvsEntities.Clear();
    }
}
