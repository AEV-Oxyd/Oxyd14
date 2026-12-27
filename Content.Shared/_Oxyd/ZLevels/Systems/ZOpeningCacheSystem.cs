using System.Numerics;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared._Oxyd.ZLevels.Stairs;
using Content.Shared.Doors;
using Content.Shared.Doors.Components;
using Content.Shared.Maps;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Network;
using Robust.Shared.Timing;

namespace Content.Shared._Oxyd.ZLevels.Systems;

/// <summary>
/// Maintains event-driven 8x8 <see cref="ZOpeningCacheComponent"/> bitmasks on every <see cref="MapGridComponent"/>.
/// Tracks downward-transparent/open tiles (<c>OpenTileMask</c>), non-space tiles (<c>NonSpaceMask</c>),
/// and enabled anchored 2D visual occluders (<c>OccluderMask</c>).
/// Shared between client (indoor fast-path, FOV-culled lower deck cascade, roof shading, stair portals)
/// and server (visibility-filtered PVS).
/// </summary>
public sealed partial class ZOpeningCacheSystem : EntitySystem
{
    [Dependency] private INetManager _net = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedZLevelsSystem _zLevels = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private TurfSystem _turf = default!;

    private EntityQuery<ZOpeningCacheComponent> _cacheQuery;
    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<MapComponent> _mapQuery;
    private EntityQuery<ZMapComponent> _zMapQuery;
    private EntityQuery<OccluderComponent> _occluderQuery;
    private EntityQuery<ZStairComponent> _stairQuery;
    private EntityQuery<DoorComponent> _doorQuery;
    private EntityQuery<TransformComponent> _xformQuery;

    private const int MaxClientShadowcastRadius = 36;
    private const int ScratchGridSide = (MaxClientShadowcastRadius + 1) * 2 + 1;
    private const float EdgePeekMargin = 0.28f;
    private const float LowerContentBoxPadding = 3.0f;
    private const LookupFlags LowerContentLookupFlags =
        LookupFlags.Approximate | LookupFlags.Dynamic | LookupFlags.Static | LookupFlags.Sundries;

    private static readonly (int XX, int XY, int YX, int YY)[] Octants = new (int, int, int, int)[]
    {
        (1, 0, 0, 1),
        (0, 1, 1, 0),
        (0, -1, 1, 0),
        (-1, 0, 0, 1),
        (-1, 0, 0, -1),
        (0, -1, -1, 0),
        (0, 1, -1, 0),
        (1, 0, 0, -1),
    };

    // Reusable scratch collections (zero per-frame / per-chunk GC allocations)
    private readonly List<Vector2i> _rebuildKeysScratch = new(64);
    private readonly HashSet<Vector2i> _dirtyOpenChunksScratch = new(16);
    private readonly List<Vector2i> _dirtyChunkEventsScratch = new(16);
    private readonly Stack<(int Row, float MinSlope, float MaxSlope)> _shadowStack = new(64);
    private readonly bool[] _visitedScratch = new bool[ScratchGridSide * ScratchGridSide];
    private readonly List<Vector2i> _cascadeTilesA = new(128);
    private readonly List<Vector2i> _cascadeTilesB = new(128);
    private readonly List<(EntityUid MapUid, MapId MapId, int Depth, Box2 WorldApertureBounds)> _visibleDecksScratch = new(8);
    private List<Entity<MapGridComponent>> _gridsScratch = new(8);

    // Client per-frame Deck 0 visible-opening cache (invalidated on eye tile / edge-peek / viewport / cache revision change)
    private EntityUid _cachedDeck0GridUid;
    private Vector2i _cachedDeck0EyeTile;
    private int _cachedDeck0NearEdgeMask;
    private Box2i _cachedDeck0Clamp;
    private int _cachedDeck0Revision = -1;
    private readonly List<Vector2i> _cachedDeck0OpenTiles = new(128);
    private Box2 _cachedDeck0ApertureLocalBox;

    // Same-tick lower-deck cascade cache (eliminates redundant 3-deck cascade work on intermediate 120+ FPS frames)
    private bool _cachedCascadeValid;
    private GameTick _cachedCascadeTick;
    private EntityUid _cachedCascadeMapUid;
    private EntityUid _cachedCascadeGridUid;
    private Vector2i _cachedCascadeEyeTile;
    private int _cachedCascadeNearEdgeMask;
    private Box2i _cachedCascadeClamp;
    private int _cachedCascadeMaxBelow;
    private int _cachedCascadeRevision;
    private Matrix3x2 _cachedCascadeWorldMatrix0;
    private Box2 _cachedCascadeViewportBounds;
    private readonly List<(EntityUid MapUid, MapId MapId, int Depth, Box2 WorldApertureBounds)> _cachedCascadeDecks = new(8);

    public override void Initialize()
    {
        base.Initialize();

        _cacheQuery = GetEntityQuery<ZOpeningCacheComponent>();
        _gridQuery = GetEntityQuery<MapGridComponent>();
        _mapQuery = GetEntityQuery<MapComponent>();
        _zMapQuery = GetEntityQuery<ZMapComponent>();
        _occluderQuery = GetEntityQuery<OccluderComponent>();
        _stairQuery = GetEntityQuery<ZStairComponent>();
        _doorQuery = GetEntityQuery<DoorComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
    }

    public override void Shutdown()
    {
        base.Shutdown();
        InvalidateClientVisibilityCache();
        _rebuildKeysScratch.Clear();
        _dirtyOpenChunksScratch.Clear();
        _dirtyChunkEventsScratch.Clear();
        _shadowStack.Clear();
        _cascadeTilesA.Clear();
        _cascadeTilesB.Clear();
        _visibleDecksScratch.Clear();
        _gridsScratch.Clear();
    }

    private void InvalidateClientVisibilityCache()
    {
        _cachedDeck0GridUid = EntityUid.Invalid;
        _cachedDeck0Revision = -1;
        _cachedDeck0OpenTiles.Clear();
        _cachedDeck0ApertureLocalBox = default;
        _cachedCascadeValid = false;
        _cachedCascadeDecks.Clear();
    }

    [SubscribeLocalEvent]
    private void OnGridStartup(Entity<MapGridComponent> ent, ref GridStartupEvent args)
    {
        var cache = EnsureComp<ZOpeningCacheComponent>(ent.Owner);
        RebuildGridCache(ent.Owner, ent.Comp, cache);
    }

    [SubscribeLocalEvent]
    private void OnTileChanged(ref TileChangedEvent args)
    {
        var changes = args.Changes;
        if (changes.Length == 0)
            return;

        var gridUid = args.Entity.Owner;
        var cache = EnsureCache(gridUid, args.Entity.Comp);

        // Fast-path single tile edit avoids HashSet overhead
        if (changes.Length == 1)
        {
            var change = changes[0];
            if (ApplyTileChangeToChunk(cache, change.GridIndices, change.NewTile, out var chunkCoords, out var openMaskChanged) &&
                openMaskChanged)
            {
                var chunk = cache.Chunks[chunkCoords];
                chunk.RecomputeOpenBounds();
                chunk.Revision++;
                cache.Chunks[chunkCoords] = chunk;
                cache.Revision++;

                var ev = new ZOpeningCacheChangedEvent(gridUid, chunkCoords);
                RaiseLocalEvent(ref ev);
            }

            return;
        }

        // Batched chunk update: avoids recomputing OpenBounds & broadcasting ZOpeningCacheChangedEvent
        // 256+ times per replicated chunk or 4000+ times on map load.
        _dirtyOpenChunksScratch.Clear();
        for (var i = 0; i < changes.Length; i++)
        {
            var change = changes[i];
            if (ApplyTileChangeToChunk(cache, change.GridIndices, change.NewTile, out var chunkCoords, out var openMaskChanged) &&
                openMaskChanged)
            {
                _dirtyOpenChunksScratch.Add(chunkCoords);
            }
        }

        if (_dirtyOpenChunksScratch.Count == 0)
            return;

        _dirtyChunkEventsScratch.Clear();
        foreach (var chunkCoords in _dirtyOpenChunksScratch)
        {
            var chunk = cache.Chunks[chunkCoords];
            chunk.RecomputeOpenBounds();
            chunk.Revision++;
            cache.Chunks[chunkCoords] = chunk;
            _dirtyChunkEventsScratch.Add(chunkCoords);
        }

        _dirtyOpenChunksScratch.Clear();
        cache.Revision++;

        for (var i = 0; i < _dirtyChunkEventsScratch.Count; i++)
        {
            var ev = new ZOpeningCacheChangedEvent(gridUid, _dirtyChunkEventsScratch[i]);
            RaiseLocalEvent(ref ev);
        }

        _dirtyChunkEventsScratch.Clear();
    }

    [SubscribeLocalEvent]
    private void OnOccluderParentChanged(Entity<OccluderComponent> ent, ref EntParentChangedMessage args)
    {
        // Update old grid tile if moved off an old grid
        if (args.OldParent is { } oldParent && _gridQuery.TryComp(oldParent, out var oldGrid))
        {
            var oldTile = _map.LocalToTile(oldParent, oldGrid, args.Transform.Coordinates);
            RecomputeOccluderBitAtTile(oldParent, oldGrid, oldTile, excludeUid: ent.Owner);
        }

        UpdateOccluderForEntity(ent.Owner, ent.Comp, forceRemoved: false);
    }

    [SubscribeLocalEvent]
    private void OnOccluderTerminating(Entity<OccluderComponent> ent, ref EntityTerminatingEvent args)
    {
        UpdateOccluderForEntity(ent.Owner, ent.Comp, forceRemoved: true);
    }

    [SubscribeLocalEvent]
    private void OnOccluderAnchorChanged(Entity<OccluderComponent> ent, ref AnchorStateChangedEvent args)
    {
        UpdateOccluderForEntity(ent.Owner, ent.Comp, forceRemoved: !args.Anchored);
    }

    [SubscribeLocalEvent]
    private void OnDoorStateChanged(Entity<OccluderComponent> ent, ref DoorStateChangedEvent args)
    {
        UpdateOccluderForEntity(ent.Owner, ent.Comp, forceRemoved: false);
    }

    /// <summary>
    /// Full initial rebuild for a grid (called once on GridStartup or on demand if missing).
    /// </summary>
    public void RebuildGridCache(EntityUid gridUid, MapGridComponent grid, ZOpeningCacheComponent cache)
    {
        cache.Chunks.Clear();
        cache.HasAnyTiles = false;
        cache.GridTileBounds = default;

        foreach (var tileRef in _map.GetAllTiles(gridUid, grid, ignoreEmpty: true))
        {
            var indices = tileRef.GridIndices;
            ExpandGridBounds(cache, indices);

            var chunkCoords = ZOpeningCacheComponent.TileToChunk(indices);
            var local = ZOpeningCacheComponent.TileToLocal(indices, chunkCoords);
            var bit = 1UL << ZOpeningCacheComponent.LocalToBitIndex(local.X, local.Y);

            if (!cache.Chunks.TryGetValue(chunkCoords, out var chunk))
            {
                chunk = new ZOpeningChunk
                {
                    OpenTileMask = ulong.MaxValue,
                    NonSpaceMask = 0UL,
                    NonEmptyMask = 0UL,
                    OccluderMask = 0UL,
                    OpenBounds = new Box2i(0, 0, ZOpeningCacheComponent.ChunkSize, ZOpeningCacheComponent.ChunkSize),
                    Revision = 1,
                };
            }

            chunk.NonEmptyMask |= bit;

            if (!_turf.IsTileTransparentZ(tileRef.Tile))
            {
                chunk.OpenTileMask &= ~bit;
            }
            else
            {
                chunk.OpenTileMask |= bit;
            }

            if (!_turf.IsSpace(tileRef.Tile))
            {
                chunk.NonSpaceMask |= bit;
            }

            // Check anchored enabled occluders on this tile (excluding ZStair entities whose partial
            // back-edge occluders block same-deck 2D FOV without occluding cross-deck stair portals).
            var hasOccluder = false;
            var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, indices);
            while (anchored.MoveNext(out var anchoredUid))
            {
                if (_stairQuery.HasComp(anchoredUid.Value))
                    continue;

                if (_occluderQuery.TryComp(anchoredUid.Value, out var occ) && occ.Enabled)
                {
                    hasOccluder = true;
                    break;
                }
            }

            if (hasOccluder)
                chunk.OccluderMask |= bit;

            cache.Chunks[chunkCoords] = chunk;
        }

        // Compute tight OpenBounds for every populated chunk without allocating
        _rebuildKeysScratch.Clear();
        foreach (var key in cache.Chunks.Keys)
        {
            _rebuildKeysScratch.Add(key);
        }

        for (var i = 0; i < _rebuildKeysScratch.Count; i++)
        {
            var key = _rebuildKeysScratch[i];
            var chunk = cache.Chunks[key];
            chunk.RecomputeOpenBounds();
            cache.Chunks[key] = chunk;
        }

        _rebuildKeysScratch.Clear();
        cache.Revision++;
    }

    private bool ApplyTileChangeToChunk(
        ZOpeningCacheComponent cache,
        Vector2i tileIndices,
        Tile newTile,
        out Vector2i chunkCoords,
        out bool openMaskChanged)
    {
        chunkCoords = ZOpeningCacheComponent.TileToChunk(tileIndices);
        var local = ZOpeningCacheComponent.TileToLocal(tileIndices, chunkCoords);
        var bit = 1UL << ZOpeningCacheComponent.LocalToBitIndex(local.X, local.Y);

        var isOpen = _turf.IsTileTransparentZ(newTile);
        var isNonEmpty = !newTile.IsEmpty;
        var isNonSpace = isNonEmpty && !_turf.IsSpace(newTile);

        if (isNonEmpty)
            ExpandGridBounds(cache, tileIndices);

        if (!cache.Chunks.TryGetValue(chunkCoords, out var chunk))
        {
            if (!isNonEmpty)
            {
                openMaskChanged = false;
                return false; // Unallocated chunk already implies OpenTileMask = ulong.MaxValue, NonSpaceMask = 0, NonEmptyMask = 0
            }

            chunk = new ZOpeningChunk
            {
                OpenTileMask = ulong.MaxValue,
                NonSpaceMask = 0UL,
                NonEmptyMask = 0UL,
                OccluderMask = 0UL,
                OpenBounds = new Box2i(0, 0, ZOpeningCacheComponent.ChunkSize, ZOpeningCacheComponent.ChunkSize),
                Revision = 0,
            };
        }

        var oldOpenMask = chunk.OpenTileMask;
        var oldNonSpaceMask = chunk.NonSpaceMask;
        var oldNonEmptyMask = chunk.NonEmptyMask;

        if (isOpen)
            chunk.OpenTileMask |= bit;
        else
            chunk.OpenTileMask &= ~bit;

        if (isNonSpace)
            chunk.NonSpaceMask |= bit;
        else
            chunk.NonSpaceMask &= ~bit;

        if (isNonEmpty)
            chunk.NonEmptyMask |= bit;
        else
            chunk.NonEmptyMask &= ~bit;

        openMaskChanged = chunk.OpenTileMask != oldOpenMask || chunk.Revision == 0;
        var anyChanged = openMaskChanged || chunk.NonSpaceMask != oldNonSpaceMask || chunk.NonEmptyMask != oldNonEmptyMask;
        if (!anyChanged)
            return false;

        cache.Chunks[chunkCoords] = chunk;
        return true;
    }

    /// <summary>
    /// Updates the <see cref="ZOpeningChunk.OccluderMask"/> bit for an entity's tile whenever an occluder
    /// starts, updates network state, shuts down, anchors/unanchors, or changes door open/closed state.
    /// </summary>
    public void UpdateOccluderForEntity(EntityUid uid, OccluderComponent occluder, bool forceRemoved)
    {
        if (_stairQuery.HasComp(uid))
            return;

        if (!_xformQuery.TryComp(uid, out var xform))
            return;

        if (xform.GridUid is not { } gridUid || !_gridQuery.TryComp(gridUid, out var grid))
            return;

        if (!forceRemoved && !xform.Anchored)
            return;

        var tileIndices = _map.LocalToTile(gridUid, grid, xform.Coordinates);
        RecomputeOccluderBitAtTile(gridUid, grid, tileIndices, forceRemoved ? uid : null);
    }

    /// <summary>
    /// Explicitly recomputes the occluder bit on a specific tile (excluding an optional shutting-down entity).
    /// </summary>
    public void RecomputeOccluderBitAtTile(
        EntityUid gridUid,
        MapGridComponent grid,
        Vector2i tileIndices,
        EntityUid? excludeUid = null)
    {
        var cache = EnsureCache(gridUid, grid);

        var chunkCoords = ZOpeningCacheComponent.TileToChunk(tileIndices);
        var local = ZOpeningCacheComponent.TileToLocal(tileIndices, chunkCoords);
        var bit = 1UL << ZOpeningCacheComponent.LocalToBitIndex(local.X, local.Y);

        var hasEnabledOccluder = false;
        var isClient = _net.IsClient;
        var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, tileIndices);
        while (anchored.MoveNext(out var anchoredUid))
        {
            if (anchoredUid.Value == excludeUid || _stairQuery.HasComp(anchoredUid.Value))
                continue;

            if (_occluderQuery.TryComp(anchoredUid.Value, out var occ) && occ.Enabled)
            {
                // On client, SharedDoorSystem disables OccluderComponent mid-open without raising another
                // DoorStateChangedEvent until DoorState.Open; treat actively opening doors as non-occluding
                // so lower decks behind opening airlocks never flicker black during the open animation.
                if (isClient && _doorQuery.TryComp(anchoredUid.Value, out var door) && door.State == DoorState.Opening)
                    continue;

                hasEnabledOccluder = true;
                break;
            }
        }

        if (!cache.Chunks.TryGetValue(chunkCoords, out var chunk))
        {
            if (!hasEnabledOccluder)
                return;

            chunk = new ZOpeningChunk
            {
                OpenTileMask = ulong.MaxValue,
                NonSpaceMask = 0UL,
                OccluderMask = 0UL,
                OpenBounds = new Box2i(0, 0, ZOpeningCacheComponent.ChunkSize, ZOpeningCacheComponent.ChunkSize),
                Revision = 0,
            };
        }

        var oldMask = chunk.OccluderMask;
        if (hasEnabledOccluder)
            chunk.OccluderMask |= bit;
        else
            chunk.OccluderMask &= ~bit;

        if (chunk.OccluderMask == oldMask)
            return;

        chunk.Revision++;
        cache.Chunks[chunkCoords] = chunk;
        cache.Revision++;

        var ev = new ZOpeningCacheChangedEvent(gridUid, chunkCoords);
        RaiseLocalEvent(ref ev);
    }

    private static void ExpandGridBounds(ZOpeningCacheComponent cache, Vector2i tile)
    {
        if (!cache.HasAnyTiles)
        {
            cache.GridTileBounds = new Box2i(tile.X, tile.Y, tile.X + 1, tile.Y + 1);
            cache.HasAnyTiles = true;
            return;
        }

        var b = cache.GridTileBounds;
        var left = Math.Min(b.Left, tile.X);
        var bottom = Math.Min(b.Bottom, tile.Y);
        var right = Math.Max(b.Right, tile.X + 1);
        var top = Math.Max(b.Top, tile.Y + 1);
        cache.GridTileBounds = new Box2i(left, bottom, right, top);
    }

    /// <summary>
    /// Ensures a grid has an initialized <see cref="ZOpeningCacheComponent"/>.
    /// </summary>
    public ZOpeningCacheComponent EnsureCache(EntityUid gridUid, MapGridComponent grid)
    {
        if (_cacheQuery.TryComp(gridUid, out var existing))
            return existing;

        var cache = EnsureComp<ZOpeningCacheComponent>(gridUid);
        RebuildGridCache(gridUid, grid, cache);
        return cache;
    }

    /// <summary>
    /// Populates <paramref name="visibleLowerDecks"/> (ordered Deck -1, Deck -2, ..., up to <paramref name="maxBelowRender"/>)
    /// with only lower Z-levels that are actually visible through 2D line-of-sight downward openings
    /// (respecting <c>OccluderMask</c> when <paramref name="drawFov"/> is true) and contain at least one
    /// populated grid chunk or entity intersecting the visible opening aperture.
    /// </summary>
    public void CollectVisibleLowerDecks(
        EntityUid currentMapUid,
        MapId currentMapId,
        Vector2 eyeWorldPos,
        Box2 viewportWorldBounds,
        bool drawFov,
        int maxBelowRender,
        List<(EntityUid MapUid, MapId MapId, int Depth)> visibleLowerDecks)
    {
        visibleLowerDecks.Clear();
        _visibleDecksScratch.Clear();
        CollectVisibleLowerDecks(
            currentMapUid,
            currentMapId,
            eyeWorldPos,
            viewportWorldBounds,
            drawFov,
            maxBelowRender,
            _visibleDecksScratch);

        for (var i = 0; i < _visibleDecksScratch.Count; i++)
        {
            var entry = _visibleDecksScratch[i];
            visibleLowerDecks.Add((entry.MapUid, entry.MapId, entry.Depth));
        }

        _visibleDecksScratch.Clear();
    }

    /// <summary>
    /// Populates <paramref name="visibleLowerDecks"/> (ordered Deck -1, Deck -2, ..., up to <paramref name="maxBelowRender"/>)
    /// along with each deck's tight visible <c>WorldApertureBounds</c> (clamped to <paramref name="viewportWorldBounds"/>)
    /// so <c>ScalingViewport</c> can crop auxiliary renders to only the visible opening footprint.
    /// Caches Deck 0 shadowcast results across frames when the viewer stays on the same tile and cache revisions are unchanged.
    /// </summary>
    public void CollectVisibleLowerDecks(
        EntityUid currentMapUid,
        MapId currentMapId,
        Vector2 eyeWorldPos,
        Box2 viewportWorldBounds,
        bool drawFov,
        int maxBelowRender,
        List<(EntityUid MapUid, MapId MapId, int Depth, Box2 WorldApertureBounds)> visibleLowerDecks)
    {
        visibleLowerDecks.Clear();
        if (maxBelowRender <= 0 ||
            currentMapId == MapId.Nullspace ||
            !_zMapQuery.TryComp(currentMapUid, out var currentZMap) ||
            currentZMap.MapBelow == null)
        {
            return;
        }

        var hasGrid0 = _map.TryFindGridAt(currentMapId, eyeWorldPos, out var grid0Uid, out var grid0);
        if (!hasGrid0 || grid0 == null || grid0.TileSize <= 0f)
        {
            CollectLowerDecksUnoccluded(currentMapUid, currentZMap.Depth, viewportWorldBounds, maxBelowRender, visibleLowerDecks);
            return;
        }

        var invMatrix0 = _transform.GetInvWorldMatrix(grid0Uid);
        var localBox0 = TransformBox(viewportWorldBounds, invMatrix0);

        // O(1) indoor fast-path: zero transparent/space tiles anywhere in viewport bounds
        if (!HasAnyOpeningInLocalBounds(grid0Uid, localBox0))
            return;

        if (!drawFov)
        {
            CollectLowerDecksUnoccluded(currentMapUid, currentZMap.Depth, viewportWorldBounds, maxBelowRender, visibleLowerDecks);
            return;
        }

        var cache0 = EnsureCache(grid0Uid, grid0);
        var tileSize = grid0.TileSize;
        var minTileX = (int) MathF.Floor(localBox0.Left / tileSize);
        var minTileY = (int) MathF.Floor(localBox0.Bottom / tileSize);
        var maxTileX = (int) MathF.Floor(localBox0.Right / tileSize);
        var maxTileY = (int) MathF.Floor(localBox0.Top / tileSize);
        var localTileClamp = new Box2i(minTileX, minTileY, maxTileX + 1, maxTileY + 1);

        var eyeLocalPos = Vector2.Transform(eyeWorldPos, invMatrix0);
        var tileCoordX = eyeLocalPos.X / tileSize;
        var tileCoordY = eyeLocalPos.Y / tileSize;
        var eyeTile = new Vector2i((int) MathF.Floor(tileCoordX), (int) MathF.Floor(tileCoordY));

        var maxDx = Math.Max(Math.Abs(eyeTile.X - localTileClamp.Left), Math.Abs(localTileClamp.Right - 1 - eyeTile.X));
        var maxDy = Math.Max(Math.Abs(eyeTile.Y - localTileClamp.Bottom), Math.Abs(localTileClamp.Top - 1 - eyeTile.Y));
        var radius = Math.Max(maxDx, maxDy) + 1;
        if (radius > MaxClientShadowcastRadius)
        {
            // Extremely zoomed-out camera (e.g. admin zoom): fall back cleanly without clipping
            CollectLowerDecksUnoccluded(currentMapUid, currentZMap.Depth, viewportWorldBounds, maxBelowRender, visibleLowerDecks);
            return;
        }

        var fx = tileCoordX - eyeTile.X;
        var fy = tileCoordY - eyeTile.Y;
        var nearEdgeMask = 0;
        if (fx < EdgePeekMargin) nearEdgeMask |= 1;
        else if (fx > 1f - EdgePeekMargin) nearEdgeMask |= 2;
        if (fy < EdgePeekMargin) nearEdgeMask |= 4;
        else if (fy > 1f - EdgePeekMargin) nearEdgeMask |= 8;

        // Reuse cached Deck 0 shadowcast results when tile, edge-peek, viewport clamp, and cache revision match
        if (_cachedDeck0GridUid != grid0Uid ||
            _cachedDeck0EyeTile != eyeTile ||
            _cachedDeck0NearEdgeMask != nearEdgeMask ||
            _cachedDeck0Clamp != localTileClamp ||
            _cachedDeck0Revision != cache0.Revision)
        {
            ComputeVisibleOpenTilesInClamp(
                cache0,
                eyeTile,
                nearEdgeMask,
                radius,
                localTileClamp,
                tileSize,
                _cachedDeck0OpenTiles,
                out _cachedDeck0ApertureLocalBox);

            _cachedDeck0GridUid = grid0Uid;
            _cachedDeck0EyeTile = eyeTile;
            _cachedDeck0NearEdgeMask = nearEdgeMask;
            _cachedDeck0Clamp = localTileClamp;
            _cachedDeck0Revision = cache0.Revision;
        }

        // All openings in viewport AABB are occluded behind Deck 0 walls -> vanilla single-pass fast path!
        if (_cachedDeck0OpenTiles.Count == 0)
            return;

        var worldMatrix0 = _transform.GetWorldMatrix(grid0Uid);
        var curTick = _timing.CurTick;
        if (_cachedCascadeValid &&
            _cachedCascadeTick == curTick &&
            _cachedCascadeMapUid == currentMapUid &&
            _cachedCascadeGridUid == grid0Uid &&
            _cachedCascadeEyeTile == eyeTile &&
            _cachedCascadeNearEdgeMask == nearEdgeMask &&
            _cachedCascadeClamp == localTileClamp &&
            _cachedCascadeMaxBelow == maxBelowRender &&
            _cachedCascadeRevision == cache0.Revision &&
            _cachedCascadeWorldMatrix0 == worldMatrix0 &&
            _cachedCascadeViewportBounds == viewportWorldBounds)
        {
            for (var i = 0; i < _cachedCascadeDecks.Count; i++)
            {
                visibleLowerDecks.Add(_cachedCascadeDecks[i]);
            }

            return;
        }

        var activeTiles = _cachedDeck0OpenTiles;
        var activeLocalBox = _cachedDeck0ApertureLocalBox;
        var useBufferAForNext = true;

        var probeMapUid = currentMapUid;
        var probeDepth = currentZMap.Depth;

        for (var step = 1; step <= maxBelowRender; step++)
        {
            if (!_zLevels.TryGetMapOffset(probeMapUid, -1, out var lowerMapUid) ||
                !_mapQuery.TryComp(lowerMapUid, out var lowerMapComp))
            {
                break;
            }

            var lowerDepth = probeDepth - 1;
            var rawApertureWorld = TransformBox(activeLocalBox, worldMatrix0);
            var clampedApertureWorld = rawApertureWorld.Intersect(viewportWorldBounds);
            if (clampedApertureWorld.IsEmpty())
                clampedApertureWorld = viewportWorldBounds;

            var contentQueryBox = rawApertureWorld.Enlarged(LowerContentBoxPadding);
            if (TryComputeTightVisibleLowerDeckAperture(
                    grid0Uid,
                    step,
                    tileSize,
                    worldMatrix0,
                    activeTiles,
                    lowerMapUid,
                    lowerMapComp.MapId,
                    viewportWorldBounds,
                    contentQueryBox,
                    clampedApertureWorld,
                    out var tightApertureWorld))
            {
                visibleLowerDecks.Add((lowerMapUid, lowerMapComp.MapId, lowerDepth, tightApertureWorld));
            }

            if (step < maxBelowRender)
            {
                var nextTiles = useBufferAForNext ? _cascadeTilesA : _cascadeTilesB;
                nextTiles.Clear();

                if (_zLevels.TryGetDeckGridOffset(grid0Uid, -step, out var siblingGridUid) &&
                    _gridQuery.TryComp(siblingGridUid, out var siblingGrid))
                {
                    var sibCache = EnsureCache(siblingGridUid, siblingGrid);
                    var nMinX = int.MaxValue;
                    var nMinY = int.MaxValue;
                    var nMaxX = int.MinValue;
                    var nMaxY = int.MinValue;

                    for (var i = 0; i < activeTiles.Count; i++)
                    {
                        var tile = activeTiles[i];
                        if (!IsTileOpenDownward(sibCache, tile))
                            continue;

                        nextTiles.Add(tile);
                        if (tile.X < nMinX) nMinX = tile.X;
                        if (tile.Y < nMinY) nMinY = tile.Y;
                        if (tile.X > nMaxX) nMaxX = tile.X;
                        if (tile.Y > nMaxY) nMaxY = tile.Y;
                    }

                    if (nextTiles.Count == 0)
                        break; // Solid floor on this lower deck covers 100% of visible openings!

                    activeTiles = nextTiles;
                    activeLocalBox = new Box2(
                        nMinX * tileSize,
                        nMinY * tileSize,
                        (nMaxX + 1) * tileSize,
                        (nMaxY + 1) * tileSize);
                    useBufferAForNext = !useBufferAForNext;
                }
                else if (_gridsScratch.Count > 0)
                {
                    var nMinX = int.MaxValue;
                    var nMinY = int.MaxValue;
                    var nMaxX = int.MinValue;
                    var nMaxY = int.MinValue;

                    for (var i = 0; i < activeTiles.Count; i++)
                    {
                        var tile = activeTiles[i];
                        var localCenter = new Vector2((tile.X + 0.5f) * tileSize, (tile.Y + 0.5f) * tileSize);
                        var worldPt = Vector2.Transform(localCenter, worldMatrix0);

                        var blockedByLowerGrid = false;
                        for (var g = 0; g < _gridsScratch.Count; g++)
                        {
                            var lowerGrid = _gridsScratch[g];
                            var lowerTile = _map.WorldToTile(lowerGrid.Owner, lowerGrid.Comp, worldPt);
                            if (!IsTileOpenDownward(lowerGrid.Owner, lowerTile))
                            {
                                blockedByLowerGrid = true;
                                break;
                            }
                        }

                        if (blockedByLowerGrid)
                            continue;

                        nextTiles.Add(tile);
                        if (tile.X < nMinX) nMinX = tile.X;
                        if (tile.Y < nMinY) nMinY = tile.Y;
                        if (tile.X > nMaxX) nMaxX = tile.X;
                        if (tile.Y > nMaxY) nMaxY = tile.Y;
                    }

                    if (nextTiles.Count == 0)
                        break;

                    activeTiles = nextTiles;
                    activeLocalBox = new Box2(
                        nMinX * tileSize,
                        nMinY * tileSize,
                        (nMaxX + 1) * tileSize,
                        (nMaxY + 1) * tileSize);
                    useBufferAForNext = !useBufferAForNext;
                }
            }

            probeMapUid = lowerMapUid;
            probeDepth = lowerDepth;
        }

        _cachedCascadeValid = true;
        _cachedCascadeTick = curTick;
        _cachedCascadeMapUid = currentMapUid;
        _cachedCascadeGridUid = grid0Uid;
        _cachedCascadeEyeTile = eyeTile;
        _cachedCascadeNearEdgeMask = nearEdgeMask;
        _cachedCascadeClamp = localTileClamp;
        _cachedCascadeMaxBelow = maxBelowRender;
        _cachedCascadeRevision = cache0.Revision;
        _cachedCascadeWorldMatrix0 = worldMatrix0;
        _cachedCascadeViewportBounds = viewportWorldBounds;
        _cachedCascadeDecks.Clear();
        for (var i = 0; i < visibleLowerDecks.Count; i++)
        {
            _cachedCascadeDecks.Add(visibleLowerDecks[i]);
        }
    }

    private void CollectLowerDecksUnoccluded(
        EntityUid currentMapUid,
        int currentDepth,
        Box2 viewportWorldBounds,
        int maxBelowRender,
        List<(EntityUid MapUid, MapId MapId, int Depth, Box2 WorldApertureBounds)> visibleLowerDecks)
    {
        var paddedWorldBox = viewportWorldBounds.Enlarged(LowerContentBoxPadding);
        var probeMapUid = currentMapUid;
        var probeDepth = currentDepth;

        for (var step = 1; step <= maxBelowRender; step++)
        {
            if (!_zLevels.TryGetMapOffset(probeMapUid, -1, out var lowerMapUid) ||
                !_mapQuery.TryComp(lowerMapUid, out var lowerMapComp))
            {
                break;
            }

            var lowerDepth = probeDepth - 1;
            if (HasLowerMapContentInWorldBox(lowerMapUid, lowerMapComp.MapId, paddedWorldBox))
                visibleLowerDecks.Add((lowerMapUid, lowerMapComp.MapId, lowerDepth, viewportWorldBounds));

            if (step < maxBelowRender && IsWorldBoxFullyCoveredOpaque(lowerMapComp.MapId, viewportWorldBounds))
                break;

            probeMapUid = lowerMapUid;
            probeDepth = lowerDepth;
        }
    }

    /// <summary>
    /// Refines lower-deck visibility &amp; aperture bounds against the exact visible open tiles in
    /// <paramref name="activeTiles"/> when the lower map only contains the aligned sibling deck grid.
    /// Prevents false-positive full-viewport auxiliary renders when exterior space windows on Deck 0
    /// surround a smaller Deck -1 footprint without actually overlapping any Deck -1 tile.
    /// </summary>
    private bool TryComputeTightVisibleLowerDeckAperture(
        EntityUid grid0Uid,
        int step,
        float tileSize,
        in Matrix3x2 worldMatrix0,
        List<Vector2i> activeTiles,
        EntityUid lowerMapUid,
        MapId lowerMapId,
        Box2 viewportWorldBounds,
        Box2 contentQueryBox,
        Box2 fallbackApertureWorld,
        out Box2 tightApertureWorld)
    {
        tightApertureWorld = fallbackApertureWorld;

        _gridsScratch.Clear();
        _map.FindGridsIntersecting(lowerMapId, contentQueryBox, ref _gridsScratch, approx: true);

        if (_zLevels.TryGetDeckGridOffset(grid0Uid, -step, out var lowerSibUid) &&
            _gridQuery.TryComp(lowerSibUid, out var lowerSibGrid))
        {
            var hasOtherGrids = false;
            for (var i = 0; i < _gridsScratch.Count; i++)
            {
                if (_gridsScratch[i].Owner != lowerSibUid)
                {
                    hasOtherGrids = true;
                    break;
                }
            }

            if (!hasOtherGrids && !_lookup.AnyLocalEntitiesIntersecting(lowerMapUid, contentQueryBox, LowerContentLookupFlags))
            {
                var sibCache = EnsureCache(lowerSibUid, lowerSibGrid);
                if (!sibCache.HasAnyTiles || sibCache.Chunks.Count == 0)
                {
                    // Fallback: check if any non-tile entity is parented directly to the empty sibling grid.
                    var gInv = _transform.GetInvWorldMatrix(lowerSibUid);
                    var gLocalBox = TransformBox(contentQueryBox, gInv);
                    return _lookup.AnyLocalEntitiesIntersecting(lowerSibUid, gLocalBox, LowerContentLookupFlags);
                }

                var sibBounds = sibCache.GridTileBounds;
                var minX = int.MaxValue;
                var minY = int.MaxValue;
                var maxX = int.MinValue;
                var maxY = int.MinValue;

                for (var i = 0; i < activeTiles.Count; i++)
                {
                    var tile = activeTiles[i];
                    // Fast AABB reject against the sibling grid's populated tile bounds (with 1-tile sprite overhang margin).
                    if (tile.X + 1 < sibBounds.Left || tile.X - 1 >= sibBounds.Right ||
                        tile.Y + 1 < sibBounds.Bottom || tile.Y - 1 >= sibBounds.Top)
                    {
                        continue;
                    }

                    if (!HasPopulatedTileNear(sibCache, tile))
                        continue;

                    if (tile.X < minX) minX = tile.X;
                    if (tile.Y < minY) minY = tile.Y;
                    if (tile.X > maxX) maxX = tile.X;
                    if (tile.Y > maxY) maxY = tile.Y;
                }

                if (minX > maxX)
                    return false;

                var tightLocal = new Box2(
                    minX * tileSize,
                    minY * tileSize,
                    (maxX + 1) * tileSize,
                    (maxY + 1) * tileSize);
                var tightWorld = TransformBox(tightLocal, worldMatrix0).Intersect(viewportWorldBounds);
                tightApertureWorld = tightWorld.IsEmpty() ? fallbackApertureWorld : tightWorld;
                return true;
            }
        }

        // General multi-grid / off-grid entity path (ships passing underneath, floating debris, etc.)
        for (var i = 0; i < _gridsScratch.Count; i++)
        {
            var gridEnt = _gridsScratch[i];
            var gInv = _transform.GetInvWorldMatrix(gridEnt.Owner);
            var gLocalBox = TransformBox(contentQueryBox, gInv);

            if (HasAnyPopulatedChunkInLocalBounds(gridEnt.Owner, gridEnt.Comp, gLocalBox) ||
                _lookup.AnyLocalEntitiesIntersecting(gridEnt.Owner, gLocalBox, LowerContentLookupFlags))
            {
                return true;
            }
        }

        return _lookup.AnyLocalEntitiesIntersecting(lowerMapUid, contentQueryBox, LowerContentLookupFlags);
    }

    private static bool HasPopulatedTileNear(ZOpeningCacheComponent cache, Vector2i tile)
    {
        var centerChunkCoord = ZOpeningCacheComponent.TileToChunk(tile);
        var centerLocal = ZOpeningCacheComponent.TileToLocal(tile, centerChunkCoord);

        // Fast interior path: entire 3x3 neighborhood lies inside one 8x8 chunk (1 dictionary lookup instead of 9)
        if (centerLocal.X is >= 1 and <= 6 && centerLocal.Y is >= 1 and <= 6)
        {
            if (!cache.Chunks.TryGetValue(centerChunkCoord, out var chunk))
                return false;

            var populated = chunk.NonEmptyMask | chunk.OccluderMask;
            if (populated == 0UL)
                return false;

            var shift = ((centerLocal.Y - 1) << 3) + (centerLocal.X - 1);
            return (populated & (0x00070707UL << shift)) != 0UL;
        }

        // Check center chunk first to short-circuit common border hits
        if (cache.Chunks.TryGetValue(centerChunkCoord, out var cChunk))
        {
            var populated = cChunk.NonEmptyMask | cChunk.OccluderMask;
            if (populated != 0UL)
            {
                var x0 = Math.Max(0, centerLocal.X - 1);
                var x1 = Math.Min(7, centerLocal.X + 1);
                var y0 = Math.Max(0, centerLocal.Y - 1);
                var y1 = Math.Min(7, centerLocal.Y + 1);
                var rowMask = (ulong) (((1u << (x1 - x0 + 1)) - 1u) << x0);
                for (var ly = y0; ly <= y1; ly++)
                {
                    if ((populated & (rowMask << (ly << 3))) != 0UL)
                        return true;
                }
            }
        }

        for (var dy = -1; dy <= 1; dy++)
        {
            for (var dx = -1; dx <= 1; dx++)
            {
                var probe = new Vector2i(tile.X + dx, tile.Y + dy);
                var cc = ZOpeningCacheComponent.TileToChunk(probe);
                if (cc == centerChunkCoord)
                    continue;

                if (!cache.Chunks.TryGetValue(cc, out var chunk))
                    continue;

                var local = ZOpeningCacheComponent.TileToLocal(probe, cc);
                var bit = 1UL << ZOpeningCacheComponent.LocalToBitIndex(local.X, local.Y);
                if (((chunk.NonEmptyMask | chunk.OccluderMask) & bit) != 0UL)
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns true if every tile intersecting <paramref name="localBounds"/> on <paramref name="gridUid"/>
    /// is non-space (<see cref="ZOpeningChunk.NonSpaceMask"/> bit = 1). Used by <c>BeforeLightTargetOverlay</c>
    /// to skip the 10-pass starlight blur/clamp pipeline when an indoor region has zero exposed space tiles.
    /// </summary>
    public bool IsLocalBoundsCoveredByNonSpace(EntityUid gridUid, MapGridComponent grid, Box2 localBounds)
    {
        var tileSize = grid.TileSize;
        if (tileSize <= 0f)
            return false;

        var cache = EnsureCache(gridUid, grid);
        if (!cache.HasAnyTiles || cache.Chunks.Count == 0)
            return false;

        var minTileX = (int) MathF.Floor(localBounds.Left / tileSize);
        var minTileY = (int) MathF.Floor(localBounds.Bottom / tileSize);
        var maxTileX = (int) MathF.Floor(localBounds.Right / tileSize);
        var maxTileY = (int) MathF.Floor(localBounds.Top / tileSize);

        var bounds = cache.GridTileBounds;
        if (minTileX < bounds.Left || maxTileX >= bounds.Right ||
            minTileY < bounds.Bottom || maxTileY >= bounds.Top)
        {
            return false;
        }

        var minChunkX = ZOpeningCacheComponent.FloorDiv(minTileX, ZOpeningCacheComponent.ChunkSize);
        var minChunkY = ZOpeningCacheComponent.FloorDiv(minTileY, ZOpeningCacheComponent.ChunkSize);
        var maxChunkX = ZOpeningCacheComponent.FloorDiv(maxTileX, ZOpeningCacheComponent.ChunkSize);
        var maxChunkY = ZOpeningCacheComponent.FloorDiv(maxTileY, ZOpeningCacheComponent.ChunkSize);

        for (var cy = minChunkY; cy <= maxChunkY; cy++)
        {
            var chunkBaseY = cy * ZOpeningCacheComponent.ChunkSize;
            var ly0 = Math.Max(0, minTileY - chunkBaseY);
            var ly1 = Math.Min(ZOpeningCacheComponent.ChunkSize - 1, maxTileY - chunkBaseY);

            for (var cx = minChunkX; cx <= maxChunkX; cx++)
            {
                if (!cache.Chunks.TryGetValue(new Vector2i(cx, cy), out var chunk))
                    return false;

                if (chunk.NonSpaceMask == ulong.MaxValue)
                    continue;

                var chunkBaseX = cx * ZOpeningCacheComponent.ChunkSize;
                var lx0 = Math.Max(0, minTileX - chunkBaseX);
                var lx1 = Math.Min(ZOpeningCacheComponent.ChunkSize - 1, maxTileX - chunkBaseX);

                var rowMask = (ulong) (((1u << (lx1 - lx0 + 1)) - 1u) << lx0);
                for (var ly = ly0; ly <= ly1; ly++)
                {
                    var expected = rowMask << (ly << 3);
                    if ((chunk.NonSpaceMask & expected) != expected)
                        return false;
                }
            }
        }

        return true;
    }

    private bool HasLowerMapContentInWorldBox(EntityUid lowerMapUid, MapId lowerMapId, Box2 worldBox)
    {
        _gridsScratch.Clear();
        _map.FindGridsIntersecting(lowerMapId, worldBox, ref _gridsScratch, approx: true);

        for (var i = 0; i < _gridsScratch.Count; i++)
        {
            var gridEnt = _gridsScratch[i];
            var gInv = _transform.GetInvWorldMatrix(gridEnt.Owner);
            var gLocalBox = TransformBox(worldBox, gInv);

            if (HasAnyPopulatedChunkInLocalBounds(gridEnt.Owner, gridEnt.Comp, gLocalBox) ||
                _lookup.AnyLocalEntitiesIntersecting(gridEnt.Owner, gLocalBox, LowerContentLookupFlags))
            {
                return true;
            }
        }

        return _lookup.AnyLocalEntitiesIntersecting(lowerMapUid, worldBox, LowerContentLookupFlags);
    }

    private bool HasAnyPopulatedChunkInLocalBounds(EntityUid gridUid, MapGridComponent grid, Box2 localBounds)
    {
        var tileSize = grid.TileSize;
        if (tileSize <= 0f)
            return false;

        var cache = EnsureCache(gridUid, grid);
        if (!cache.HasAnyTiles || cache.Chunks.Count == 0)
            return false;

        var minTileX = (int) MathF.Floor(localBounds.Left / tileSize);
        var minTileY = (int) MathF.Floor(localBounds.Bottom / tileSize);
        var maxTileX = (int) MathF.Floor(localBounds.Right / tileSize);
        var maxTileY = (int) MathF.Floor(localBounds.Top / tileSize);

        var bounds = cache.GridTileBounds;
        if (maxTileX < bounds.Left || minTileX >= bounds.Right ||
            maxTileY < bounds.Bottom || minTileY >= bounds.Top)
        {
            return false;
        }

        var minChunkX = ZOpeningCacheComponent.FloorDiv(minTileX, ZOpeningCacheComponent.ChunkSize);
        var minChunkY = ZOpeningCacheComponent.FloorDiv(minTileY, ZOpeningCacheComponent.ChunkSize);
        var maxChunkX = ZOpeningCacheComponent.FloorDiv(maxTileX, ZOpeningCacheComponent.ChunkSize);
        var maxChunkY = ZOpeningCacheComponent.FloorDiv(maxTileY, ZOpeningCacheComponent.ChunkSize);

        for (var cy = minChunkY; cy <= maxChunkY; cy++)
        {
            for (var cx = minChunkX; cx <= maxChunkX; cx++)
            {
                if (cache.Chunks.TryGetValue(new Vector2i(cx, cy), out var chunk) &&
                    (chunk.NonEmptyMask != 0UL || chunk.OccluderMask != 0UL))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool IsWorldBoxFullyCoveredOpaque(MapId mapId, Box2 worldBox)
    {
        if (!_map.TryFindGridAt(mapId, worldBox.Center, out var gridUid, out _))
            return false;

        var inv = _transform.GetInvWorldMatrix(gridUid);
        var localBox = TransformBox(worldBox, inv);
        return !HasAnyOpeningInLocalBounds(gridUid, localBox);
    }

    private void ComputeVisibleOpenTilesInClamp(
        ZOpeningCacheComponent cache,
        Vector2i eyeTile,
        int nearEdgeMask,
        int radius,
        Box2i clamp,
        float tileSize,
        List<Vector2i> results,
        out Box2 apertureLocalBox)
    {
        results.Clear();
        apertureLocalBox = default;

        var arrayRadius = radius + 1;
        var side = arrayRadius * 2 + 1;
        var clearLen = side * side;
        Array.Clear(_visitedScratch, 0, clearLen);

        var minX = int.MaxValue;
        var minY = int.MaxValue;
        var maxX = int.MinValue;
        var maxY = int.MinValue;

        void VisitTile(Vector2i tile)
        {
            if (tile.X < clamp.Left || tile.X >= clamp.Right || tile.Y < clamp.Bottom || tile.Y >= clamp.Top)
                return;

            var dx = tile.X - eyeTile.X;
            var dy = tile.Y - eyeTile.Y;
            if (Math.Abs(dx) > arrayRadius || Math.Abs(dy) > arrayRadius)
                return;

            var idx = (dy + arrayRadius) * side + (dx + arrayRadius);
            if (_visitedScratch[idx])
                return;

            _visitedScratch[idx] = true;
            if (!IsTileOpenDownward(cache, tile))
                return;

            results.Add(tile);
            if (tile.X < minX) minX = tile.X;
            if (tile.Y < minY) minY = tile.Y;
            if (tile.X > maxX) maxX = tile.X;
            if (tile.Y > maxY) maxY = tile.Y;
        }

        void ShadowcastFrom(Vector2i origin, int castRadius)
        {
            VisitTile(origin);

            for (var oct = 0; oct < Octants.Length; oct++)
            {
                var (xx, xy, yx, yy) = Octants[oct];
                _shadowStack.Clear();
                _shadowStack.Push((1, 0f, 1f));

                while (_shadowStack.Count > 0)
                {
                    var (row, minSlope, maxSlope) = _shadowStack.Pop();
                    if (row > castRadius || minSlope > maxSlope)
                        continue;

                    var prevBlocked = false;
                    var nextMinSlope = minSlope;

                    var startCol = (int) MathF.Floor(row * minSlope + 0.5f);
                    var endCol = (int) MathF.Ceiling(row * maxSlope - 0.5f);
                    for (var col = startCol; col <= endCol; col++)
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

                        var blocked = IsTileOccluded(cache, tile);
                        if (blocked)
                        {
                            // Tight-shadow (permissive) wall slopes for client rendering: contiguous solid room
                            // barriers remain 100% blocked, while single pillars/doorframe corners never over-occlude
                            // openings that are still visible in Clyde's continuous FOV.
                            var blockLeft = (col - 0.5f) / MathF.Max(0.5f, row - 0.5f);
                            var blockRight = (col + 0.5f) / (row + 0.5f);
                            if (!prevBlocked)
                            {
                                var gapMax = MathF.Min(maxSlope, blockLeft);
                                if (gapMax >= nextMinSlope)
                                    _shadowStack.Push((row + 1, nextMinSlope, gapMax));
                            }

                            prevBlocked = true;
                            nextMinSlope = MathF.Max(nextMinSlope, blockRight);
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

        ShadowcastFrom(eyeTile, radius);

        // Seed immediate non-occluded cardinal neighbors when eye stands near a tile edge so doorway corner peeks never pop.
        if ((nearEdgeMask & 1) != 0)
        {
            var west = new Vector2i(eyeTile.X - 1, eyeTile.Y);
            if (!IsTileOccluded(cache, west))
                ShadowcastFrom(west, radius);
        }
        else if ((nearEdgeMask & 2) != 0)
        {
            var east = new Vector2i(eyeTile.X + 1, eyeTile.Y);
            if (!IsTileOccluded(cache, east))
                ShadowcastFrom(east, radius);
        }

        if ((nearEdgeMask & 4) != 0)
        {
            var south = new Vector2i(eyeTile.X, eyeTile.Y - 1);
            if (!IsTileOccluded(cache, south))
                ShadowcastFrom(south, radius);
        }
        else if ((nearEdgeMask & 8) != 0)
        {
            var north = new Vector2i(eyeTile.X, eyeTile.Y + 1);
            if (!IsTileOccluded(cache, north))
                ShadowcastFrom(north, radius);
        }

        if (results.Count > 0)
        {
            apertureLocalBox = new Box2(
                minX * tileSize,
                minY * tileSize,
                (maxX + 1) * tileSize,
                (maxY + 1) * tileSize);
        }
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

    /// <summary>
    /// O(1) indoor fast-path check: returns false if EVERY tile overlapping <paramref name="localBounds"/>
    /// is solid and opaque (i.e., zero downward visibility in the viewport).
    /// Returns true if any overlapping chunk has non-zero <see cref="ZOpeningChunk.OpenTileMask"/>
    /// or lies outside populated chunks (exterior space).
    /// </summary>
    public bool HasAnyOpeningInLocalBounds(EntityUid gridUid, Box2 localBounds)
    {
        if (!_gridQuery.TryComp(gridUid, out var grid))
            return true;

        var cache = EnsureCache(gridUid, grid);
        var tileSize = grid.TileSize;
        if (tileSize <= 0f)
            return true;

        var minTileX = (int) MathF.Floor(localBounds.Left / tileSize);
        var minTileY = (int) MathF.Floor(localBounds.Bottom / tileSize);
        var maxTileX = (int) MathF.Floor(localBounds.Right / tileSize);
        var maxTileY = (int) MathF.Floor(localBounds.Top / tileSize);

        var minChunkX = ZOpeningCacheComponent.FloorDiv(minTileX, ZOpeningCacheComponent.ChunkSize);
        var minChunkY = ZOpeningCacheComponent.FloorDiv(minTileY, ZOpeningCacheComponent.ChunkSize);
        var maxChunkX = ZOpeningCacheComponent.FloorDiv(maxTileX, ZOpeningCacheComponent.ChunkSize);
        var maxChunkY = ZOpeningCacheComponent.FloorDiv(maxTileY, ZOpeningCacheComponent.ChunkSize);

        for (var cy = minChunkY; cy <= maxChunkY; cy++)
        {
            for (var cx = minChunkX; cx <= maxChunkX; cx++)
            {
                if (!cache.Chunks.TryGetValue(new Vector2i(cx, cy), out var chunk))
                    return true; // Exterior empty space chunk -> open downward!

                if (chunk.OpenTileMask == 0UL)
                    continue;

                // Check if any open bit actually lies inside [minTile..maxTile]
                var chunkBaseX = cx * ZOpeningCacheComponent.ChunkSize;
                var chunkBaseY = cy * ZOpeningCacheComponent.ChunkSize;
                var lx0 = Math.Max(0, minTileX - chunkBaseX);
                var ly0 = Math.Max(0, minTileY - chunkBaseY);
                var lx1 = Math.Min(ZOpeningCacheComponent.ChunkSize - 1, maxTileX - chunkBaseX);
                var ly1 = Math.Min(ZOpeningCacheComponent.ChunkSize - 1, maxTileY - chunkBaseY);

                // Quick reject via OpenBounds
                if (lx1 < chunk.OpenBounds.Left || lx0 >= chunk.OpenBounds.Right ||
                    ly1 < chunk.OpenBounds.Bottom || ly0 >= chunk.OpenBounds.Top)
                    continue;

                if (lx0 == 0 && ly0 == 0 && lx1 == 7 && ly1 == 7)
                    return true;

                // Row-mask intersection in O(<=8) bit ops
                var rowBits = ((1UL << (lx1 - lx0 + 1)) - 1UL) << lx0;
                for (var ly = ly0; ly <= ly1; ly++)
                {
                    if ((chunk.OpenTileMask & (rowBits << (ly << 3))) != 0UL)
                        return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// O(1) bit check directly on a resolved <see cref="ZOpeningCacheComponent"/>.
    /// </summary>
    public static bool IsTileOpenDownward(ZOpeningCacheComponent cache, Vector2i tileIndices)
    {
        var chunkCoords = ZOpeningCacheComponent.TileToChunk(tileIndices);
        if (!cache.Chunks.TryGetValue(chunkCoords, out var chunk))
            return true;

        var local = ZOpeningCacheComponent.TileToLocal(tileIndices, chunkCoords);
        var bit = 1UL << ZOpeningCacheComponent.LocalToBitIndex(local.X, local.Y);
        return (chunk.OpenTileMask & bit) != 0UL;
    }

    /// <summary>
    /// O(1) bit check directly on a resolved <see cref="ZOpeningCacheComponent"/>.
    /// </summary>
    public static bool IsTileOccluded(ZOpeningCacheComponent cache, Vector2i tileIndices)
    {
        var chunkCoords = ZOpeningCacheComponent.TileToChunk(tileIndices);
        if (!cache.Chunks.TryGetValue(chunkCoords, out var chunk))
            return false;

        var local = ZOpeningCacheComponent.TileToLocal(tileIndices, chunkCoords);
        var bit = 1UL << ZOpeningCacheComponent.LocalToBitIndex(local.X, local.Y);
        return (chunk.OccluderMask & bit) != 0UL;
    }

    /// <summary>
    /// O(1) bit check: true if the tile at <paramref name="tileIndices"/> is transparent/open downward.
    /// Unallocated chunks (outside grid hull) return true.
    /// </summary>
    public bool IsTileOpenDownward(EntityUid gridUid, Vector2i tileIndices)
    {
        if (!_cacheQuery.TryComp(gridUid, out var cache))
        {
            if (!_gridQuery.TryComp(gridUid, out var grid))
                return true;

            cache = EnsureCache(gridUid, grid);
        }

        return IsTileOpenDownward(cache, tileIndices);
    }

    /// <summary>
    /// O(1) bit check: true if the tile at <paramref name="tileIndices"/> has an enabled visual occluder.
    /// </summary>
    public bool IsTileOccluded(EntityUid gridUid, Vector2i tileIndices)
    {
        if (!_cacheQuery.TryComp(gridUid, out var cache))
            return false;

        return IsTileOccluded(cache, tileIndices);
    }

    /// <summary>
    /// Retrieves a cached 8x8 chunk by chunk coordinates.
    /// </summary>
    public bool TryGetChunk(EntityUid gridUid, Vector2i chunkCoords, out ZOpeningChunk chunk)
    {
        chunk = default;
        return _cacheQuery.TryComp(gridUid, out var cache) && cache.Chunks.TryGetValue(chunkCoords, out chunk);
    }
}
