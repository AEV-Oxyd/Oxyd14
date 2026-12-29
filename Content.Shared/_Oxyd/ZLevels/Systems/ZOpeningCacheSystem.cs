using System.Numerics;
using Content.Shared._Oxyd.Visibility;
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
/// Unified event-driven 8x8 <see cref="ZOpeningCacheComponent"/> chunk cache maintained identically on
/// client and server for every <see cref="MapGridComponent"/>.
/// Tracks downward-transparent/open tiles (<c>OpenTileMask</c>), non-space tiles (<c>NonSpaceMask</c>),
/// solid non-space tiles (<c>SolidNonSpaceMask</c> + cached 2D-merged <c>SolidNonSpaceRects</c>),
/// non-empty tiles (<c>NonEmptyMask</c>), enabled anchored 2D visual occluders (<c>OccluderMask</c>),
/// and anchored stairs (<c>LowerStairs</c> / <c>UpperStairs</c>).
/// </summary>
public sealed partial class ZOpeningCacheSystem : EntitySystem
{
    // 1. EntitySystem dependencies
    [Dependency] private INetManager _net = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedZLevelsSystem _zLevels = default!;
    [Dependency] private TileVisibilitySystem _tileVisibility = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private TurfSystem _turf = default!;

    // 2. EntityQuery dependencies
    [Dependency] private EntityQuery<ZOpeningCacheComponent> _cacheQuery = default!;
    [Dependency] private EntityQuery<RegisteredZStairChunkComponent> _regStairQuery = default!;
    [Dependency] private EntityQuery<MapGridComponent> _gridQuery = default!;
    [Dependency] private EntityQuery<MapComponent> _mapQuery = default!;
    [Dependency] private EntityQuery<ZMapComponent> _zMapQuery = default!;
    [Dependency] private EntityQuery<OccluderComponent> _occluderQuery = default!;
    [Dependency] private EntityQuery<ZStairComponent> _stairQuery = default!;
    [Dependency] private EntityQuery<DoorComponent> _doorQuery = default!;
    [Dependency] private EntityQuery<TransformComponent> _xformQuery = default!;

    // 4. Constant values
    private const float LowerContentBoxPadding = 3.0f;
    private const LookupFlags LowerContentLookupFlags =
        LookupFlags.Approximate | LookupFlags.Dynamic | LookupFlags.Static | LookupFlags.Sundries;

    // 5. Variables and fields
    private readonly Dictionary<EntityUid, (EntityUid GridUid, Vector2i Tile)> _trackedOccluders = new();
    private readonly List<Vector2i> _rebuildKeysScratch = new(64);
    private readonly List<Box2> _solidRectScratch = new(32);
    private readonly HashSet<Vector2i> _dirtyOpenChunksScratch = new(16);
    private readonly HashSet<Vector2i> _dirtySolidChunksScratch = new(16);
    private readonly List<Vector2i> _dirtyChunkEventsScratch = new(16);
    private readonly List<Vector2i> _cascadeTilesA = new(128);
    private readonly List<Vector2i> _cascadeTilesB = new(128);
    private readonly List<(EntityUid MapUid, MapId MapId, int Depth, Box2 WorldApertureBounds)> _visibleDecksScratch = new(8);
    private List<Entity<MapGridComponent>> _gridsScratch = new(8);

    // Client per-frame Deck 0 visible-opening cache (filtered from TileVisibilitySystem's shared visible tile list)
    private EntityUid _cachedDeck0GridUid;
    private Vector2i _cachedDeck0EyeTile;
    private int _cachedDeck0NearEdgeMask;
    private Box2i _cachedDeck0Clamp;
    private int _cachedDeck0Revision = -1;
    private int _cachedDeck0OpeningsCount;
    private int _cachedDeck0OpeningsHash;
    private int _visibleDeck0OpeningsVersion;
    private readonly List<Vector2i> _cachedDeck0OpenTiles = new(128);
    private Box2 _cachedDeck0ApertureLocalBox;

    /// <summary>
    /// Monotonically incremented whenever the set of 2D-visible Deck 0 openings actually changes
    /// (e.g. stepping past a corner or doorframe to uncover new openings, or opening a door).
    /// Used by <c>ScalingViewport</c> to invalidate cached lower-deck renders immediately when new
    /// openings enter Deck 0's FOV so downward light transmission never lags behind for several frames.
    /// </summary>
    public int VisibleDeck0OpeningsVersion => _visibleDeck0OpeningsVersion;

    // Same-tick lower-deck cascade cache (eliminates redundant multi-deck cascade work on intermediate 120+ FPS frames)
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

    // 6. Overrides
    public override void Initialize()
    {
        base.Initialize();
        EntityManager.EntityInitialized += OnEntityInitialized;
    }

    public override void Shutdown()
    {
        EntityManager.EntityInitialized -= OnEntityInitialized;
        base.Shutdown();
        InvalidateClientVisibilityCache();
        _trackedOccluders.Clear();
        _rebuildKeysScratch.Clear();
        _solidRectScratch.Clear();
        _dirtyOpenChunksScratch.Clear();
        _dirtySolidChunksScratch.Clear();
        _dirtyChunkEventsScratch.Clear();
        _cascadeTilesA.Clear();
        _cascadeTilesB.Clear();
        _visibleDecksScratch.Clear();
        _gridsScratch.Clear();
    }

    // 7. Methods
    private void InvalidateClientVisibilityCache()
    {
        _cachedDeck0GridUid = EntityUid.Invalid;
        _cachedDeck0Revision = -1;
        _cachedDeck0OpeningsCount = 0;
        _cachedDeck0OpeningsHash = 0;
        _visibleDeck0OpeningsVersion++;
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
        var grid = args.Entity.Comp;
        var cache = EnsureCache(gridUid, grid);
        var tileSize = grid.TileSize > 0f ? grid.TileSize : cache.TileSize;

        // Fast-path single tile edit avoids HashSet overhead
        if (changes.Length == 1)
        {
            var change = changes[0];
            if (ApplyTileChangeToChunk(cache, tileSize, change.GridIndices, change.NewTile, out var chunkCoords, out var openMaskChanged, out var solidMaskChanged))
            {
                _cachedCascadeValid = false;
                var chunk = cache.Chunks[chunkCoords];
                if (openMaskChanged)
                    chunk.RecomputeOpenBounds();
                if (solidMaskChanged)
                    chunk.RecomputeSolidNonSpaceRects(tileSize, _solidRectScratch);

                if (openMaskChanged || solidMaskChanged)
                {
                    chunk.Revision++;
                    cache.Chunks[chunkCoords] = chunk;
                    cache.Revision++;

                    if (openMaskChanged)
                    {
                        var ev = new ZOpeningCacheChangedEvent(gridUid, chunkCoords);
                        RaiseLocalEvent(ref ev);
                    }
                }
            }

            return;
        }

        // Batched chunk update: avoids recomputing OpenBounds/SolidRects & broadcasting events per tile on map load.
        _dirtyOpenChunksScratch.Clear();
        _dirtySolidChunksScratch.Clear();
        for (var i = 0; i < changes.Length; i++)
        {
            var change = changes[i];
            if (!ApplyTileChangeToChunk(cache, tileSize, change.GridIndices, change.NewTile, out var chunkCoords, out var openMaskChanged, out var solidMaskChanged))
                continue;

            if (openMaskChanged)
                _dirtyOpenChunksScratch.Add(chunkCoords);
            if (solidMaskChanged)
                _dirtySolidChunksScratch.Add(chunkCoords);
        }

        if (_dirtyOpenChunksScratch.Count == 0 && _dirtySolidChunksScratch.Count == 0)
            return;

        _cachedCascadeValid = false;

        _dirtyChunkEventsScratch.Clear();
        foreach (var chunkCoords in _dirtyOpenChunksScratch)
        {
            var chunk = cache.Chunks[chunkCoords];
            chunk.RecomputeOpenBounds();
            if (_dirtySolidChunksScratch.Remove(chunkCoords))
                chunk.RecomputeSolidNonSpaceRects(tileSize, _solidRectScratch);

            chunk.Revision++;
            cache.Chunks[chunkCoords] = chunk;
            _dirtyChunkEventsScratch.Add(chunkCoords);
        }

        foreach (var chunkCoords in _dirtySolidChunksScratch)
        {
            var chunk = cache.Chunks[chunkCoords];
            chunk.RecomputeSolidNonSpaceRects(tileSize, _solidRectScratch);
            chunk.Revision++;
            cache.Chunks[chunkCoords] = chunk;
        }

        _dirtyOpenChunksScratch.Clear();
        _dirtySolidChunksScratch.Clear();
        cache.Revision++;

        for (var i = 0; i < _dirtyChunkEventsScratch.Count; i++)
        {
            var ev = new ZOpeningCacheChangedEvent(gridUid, _dirtyChunkEventsScratch[i]);
            RaiseLocalEvent(ref ev);
        }

        _dirtyChunkEventsScratch.Clear();
    }

    [SubscribeLocalEvent]
    private void OnZStairStateChanged(ref ZStairStateChangedEvent args)
    {
        if (args.Removed || !_stairQuery.TryComp(args.StairUid, out var stair))
            UnregisterStair(args.StairUid);
        else
            RefreshStairIndex((args.StairUid, stair));
    }

    private void OnEntityInitialized(Entity<MetaDataComponent> ent)
    {
        // On the client, PVS-streamed anchored walls run Transform.OnHandleState before Transform.OnCompInit
        // adds them to the grid snap cell (and OnCompInit suppresses AnchorStateChangedEvent because
        // xform.Running is false). Handling EntityInitialized catches every spawned/streamed occluder right
        // after Transform.OnCompInit without duplicating OccluderSystem's ComponentStartup subscription.
        if (_occluderQuery.TryComp(ent.Owner, out var occ))
            UpdateOccluderForEntity(ent.Owner, occ, forceRemoved: false);
    }

    [SubscribeLocalEvent]
    private void OnOccluderParentChanged(Entity<OccluderComponent> ent, ref EntParentChangedMessage args)
    {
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
    /// Full initial rebuild for a grid (called once on GridStartup, GridSplit, or on demand if missing).
    /// </summary>
    public void RebuildGridCache(EntityUid gridUid, MapGridComponent grid, ZOpeningCacheComponent cache)
    {
        cache.Chunks.Clear();
        cache.HasAnyTiles = false;
        cache.GridTileBounds = default;
        _cachedCascadeValid = false;
        var tileSize = grid.TileSize > 0f ? grid.TileSize : 1f;
        cache.TileSize = tileSize;

        foreach (var tileRef in _map.GetAllTiles(gridUid, grid, ignoreEmpty: true))
        {
            var indices = tileRef.GridIndices;
            ExpandGridBounds(cache, indices);

            var chunkCoords = ZOpeningCacheComponent.TileToChunk(indices);
            var local = ZOpeningCacheComponent.TileToLocal(indices, chunkCoords);

            if (!cache.Chunks.TryGetValue(chunkCoords, out var chunk))
            {
                chunk = ZOpeningChunk.CreateEmpty(chunkCoords, tileSize);
                chunk.Revision = 1;
            }

            var isNonSpace = !_turf.IsSpace(tileRef.Tile);
            var isOpen = _turf.IsTileTransparentZ(tileRef.Tile);
            var isSolidNonSpace = isNonSpace && !_turf.IsTileOpenFloorZ(tileRef.Tile);

            ZOpeningChunk.SetBit(ref chunk.NonEmptyMask, local.X, local.Y, true);
            ZOpeningChunk.SetBit(ref chunk.OpenTileMask, local.X, local.Y, isOpen);
            ZOpeningChunk.SetBit(ref chunk.NonSpaceMask, local.X, local.Y, isNonSpace);
            ZOpeningChunk.SetBit(ref chunk.SolidNonSpaceMask, local.X, local.Y, isSolidNonSpace);

            // Check anchored enabled occluders on this tile (excluding ZStair entities whose partial
            // back-edge occluders block same-deck 2D FOV without occluding cross-deck stair portals).
            var hasOccluder = false;
            var isClient = _net.IsClient;
            var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, indices);
            while (anchored.MoveNext(out var anchoredUid))
            {
                if (_stairQuery.HasComp(anchoredUid.Value))
                    continue;

                if (_occluderQuery.TryComp(anchoredUid.Value, out var occ))
                {
                    _trackedOccluders[anchoredUid.Value] = (gridUid, indices);
                    if (occ.Enabled && !(isClient && _doorQuery.TryComp(anchoredUid.Value, out var door) && door.State == DoorState.Opening))
                        hasOccluder = true;
                }
            }

            if (hasOccluder)
                ZOpeningChunk.SetBit(ref chunk.OccluderMask, local.X, local.Y, true);

            cache.Chunks[chunkCoords] = chunk;
        }

        // Compute tight OpenBounds & cached SolidNonSpaceRects for every populated chunk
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
            chunk.RecomputeSolidNonSpaceRects(tileSize, _solidRectScratch);
            cache.Chunks[key] = chunk;
        }

        _rebuildKeysScratch.Clear();

        // Index any anchored stairs already attached to this grid
        if (_xformQuery.TryComp(gridUid, out var gridXform))
        {
            var childEnum = gridXform.ChildEnumerator;
            while (childEnum.MoveNext(out var child))
            {
                if (_stairQuery.TryComp(child, out var stair))
                    IndexStairIntoCache(gridUid, grid, cache, (child, stair), raiseEvent: false);
            }
        }

        cache.Revision++;
    }

    private bool ApplyTileChangeToChunk(
        ZOpeningCacheComponent cache,
        float tileSize,
        Vector2i tileIndices,
        Tile newTile,
        out Vector2i chunkCoords,
        out bool openMaskChanged,
        out bool solidMaskChanged)
    {
        chunkCoords = ZOpeningCacheComponent.TileToChunk(tileIndices);
        var local = ZOpeningCacheComponent.TileToLocal(tileIndices, chunkCoords);

        var isNonEmpty = !newTile.IsEmpty;
        var isOpen = _turf.IsTileTransparentZ(newTile);
        var isNonSpace = isNonEmpty && !_turf.IsSpace(newTile);
        var isSolidNonSpace = isNonSpace && !_turf.IsTileOpenFloorZ(newTile);

        if (isNonEmpty)
            ExpandGridBounds(cache, tileIndices);

        if (!cache.Chunks.TryGetValue(chunkCoords, out var chunk))
        {
            if (!isNonEmpty)
            {
                openMaskChanged = false;
                solidMaskChanged = false;
                return false; // Unallocated chunk already implies OpenTileMask = ulong.MaxValue, NonSpaceMask = 0, NonEmptyMask = 0
            }

            chunk = ZOpeningChunk.CreateEmpty(chunkCoords, tileSize);
        }

        var oldOpenMask = chunk.OpenTileMask;
        var oldNonSpaceMask = chunk.NonSpaceMask;
        var oldSolidNonSpaceMask = chunk.SolidNonSpaceMask;
        var oldNonEmptyMask = chunk.NonEmptyMask;

        ZOpeningChunk.SetBit(ref chunk.OpenTileMask, local.X, local.Y, isOpen);
        ZOpeningChunk.SetBit(ref chunk.NonSpaceMask, local.X, local.Y, isNonSpace);
        ZOpeningChunk.SetBit(ref chunk.SolidNonSpaceMask, local.X, local.Y, isSolidNonSpace);
        ZOpeningChunk.SetBit(ref chunk.NonEmptyMask, local.X, local.Y, isNonEmpty);

        var isNewChunk = chunk.Revision == 0;
        openMaskChanged = chunk.OpenTileMask != oldOpenMask || isNewChunk;
        solidMaskChanged = chunk.SolidNonSpaceMask != oldSolidNonSpaceMask || isNewChunk;

        var anyChanged = openMaskChanged || solidMaskChanged ||
                         chunk.NonSpaceMask != oldNonSpaceMask ||
                         chunk.NonEmptyMask != oldNonEmptyMask;
        if (!anyChanged)
            return false;

        cache.Chunks[chunkCoords] = chunk;
        return true;
    }

    private void RefreshStairIndex(Entity<ZStairComponent> ent)
    {
        UnregisterStair(ent.Owner);

        if (TerminatingOrDeleted(ent.Owner) ||
            !_xformQuery.TryComp(ent.Owner, out var xform) ||
            !xform.Anchored ||
            xform.GridUid is not { } gridUid ||
            TerminatingOrDeleted(gridUid) ||
            !_gridQuery.TryComp(gridUid, out var grid))
        {
            return;
        }

        var cache = EnsureCache(gridUid, grid);
        IndexStairIntoCache(gridUid, grid, cache, ent, raiseEvent: true);
    }

    private void IndexStairIntoCache(
        EntityUid gridUid,
        MapGridComponent grid,
        ZOpeningCacheComponent cache,
        Entity<ZStairComponent> ent,
        bool raiseEvent)
    {
        if (TerminatingOrDeleted(ent.Owner) ||
            !_xformQuery.TryComp(ent.Owner, out var xform) ||
            !xform.Anchored ||
            xform.GridUid != gridUid)
        {
            return;
        }

        var tile = _map.LocalToTile(gridUid, grid, xform.Coordinates);
        var chunkCoords = ZOpeningCacheComponent.TileToChunk(tile);

        if (!cache.Chunks.TryGetValue(chunkCoords, out var chunk))
            chunk = ZOpeningChunk.CreateEmpty(chunkCoords, cache.TileSize);

        if (ent.Comp.IsUpper)
        {
            chunk.UpperStairs ??= new HashSet<EntityUid>();
            chunk.UpperStairs.Add(ent.Owner);
        }
        else
        {
            chunk.LowerStairs ??= new HashSet<EntityUid>();
            chunk.LowerStairs.Add(ent.Owner);
        }

        chunk.Revision++;
        cache.Chunks[chunkCoords] = chunk;
        cache.Revision++;
        _cachedCascadeValid = false;

        var reg = EnsureComp<RegisteredZStairChunkComponent>(ent.Owner);
        reg.GridUid = gridUid;
        reg.Chunk = chunkCoords;
        reg.IsUpper = ent.Comp.IsUpper;

        if (raiseEvent)
        {
            var ev = new ZOpeningCacheChangedEvent(gridUid, chunkCoords);
            RaiseLocalEvent(ref ev);
        }
    }

    private void UnregisterStair(EntityUid stairUid)
    {
        if (!_regStairQuery.TryComp(stairUid, out var reg))
            return;

        var oldGrid = reg.GridUid;
        var oldChunk = reg.Chunk;
        var oldIsUpper = reg.IsUpper;

        if (!TerminatingOrDeleted(stairUid))
            RemComp<RegisteredZStairChunkComponent>(stairUid);

        if (!Exists(oldGrid) || TerminatingOrDeleted(oldGrid) || !_cacheQuery.TryComp(oldGrid, out var cache))
            return;

        if (!cache.Chunks.TryGetValue(oldChunk, out var chunk))
            return;

        var set = oldIsUpper ? chunk.UpperStairs : chunk.LowerStairs;
        if (set == null || !set.Remove(stairUid))
            return;

        if (set.Count == 0)
        {
            if (oldIsUpper)
                chunk.UpperStairs = null;
            else
                chunk.LowerStairs = null;
        }

        chunk.Revision++;
        cache.Chunks[oldChunk] = chunk;
        cache.Revision++;

        var ev = new ZOpeningCacheChangedEvent(oldGrid, oldChunk);
        RaiseLocalEvent(ref ev);
    }

    /// <summary>
    /// Updates the <see cref="ZOpeningChunk.OccluderMask"/> bit for an entity's tile whenever an occluder
    /// starts, updates network state, shuts down, anchors/unanchors, reparents, or changes door open/closed state.
    /// </summary>
    public void UpdateOccluderForEntity(EntityUid uid, OccluderComponent occluder, bool forceRemoved)
    {
        if (_stairQuery.HasComp(uid))
            return;

        var hadOld = _trackedOccluders.TryGetValue(uid, out var oldEntry);

        if (forceRemoved ||
            TerminatingOrDeleted(uid) ||
            !_xformQuery.TryComp(uid, out var xform) ||
            !xform.Anchored ||
            xform.GridUid is not { } gridUid ||
            TerminatingOrDeleted(gridUid) ||
            !_gridQuery.TryComp(gridUid, out var grid))
        {
            if (hadOld)
            {
                _trackedOccluders.Remove(uid);
                if (Exists(oldEntry.GridUid) &&
                    !TerminatingOrDeleted(oldEntry.GridUid) &&
                    _gridQuery.TryComp(oldEntry.GridUid, out var oldGrid))
                {
                    RecomputeOccluderBitAtTile(oldEntry.GridUid, oldGrid, oldEntry.Tile, excludeUid: uid);
                }
            }
            else if (_xformQuery.TryComp(uid, out var fallbackXform) &&
                     fallbackXform.GridUid is { } fallbackGridUid &&
                     !TerminatingOrDeleted(fallbackGridUid) &&
                     _gridQuery.TryComp(fallbackGridUid, out var fallbackGrid))
            {
                var fallbackTile = _map.LocalToTile(fallbackGridUid, fallbackGrid, fallbackXform.Coordinates);
                RecomputeOccluderBitAtTile(fallbackGridUid, fallbackGrid, fallbackTile, excludeUid: uid);
            }

            return;
        }

        var tileIndices = _map.LocalToTile(gridUid, grid, xform.Coordinates);
        _trackedOccluders[uid] = (gridUid, tileIndices);

        if (hadOld && (oldEntry.GridUid != gridUid || oldEntry.Tile != tileIndices))
        {
            if (Exists(oldEntry.GridUid) &&
                !TerminatingOrDeleted(oldEntry.GridUid) &&
                _gridQuery.TryComp(oldEntry.GridUid, out var oldGrid))
            {
                RecomputeOccluderBitAtTile(oldEntry.GridUid, oldGrid, oldEntry.Tile, excludeUid: uid);
            }
        }

        var isSelfActiveOccluder = occluder.Enabled &&
                                   !(_net.IsClient && _doorQuery.TryComp(uid, out var door) && door.State == DoorState.Opening);
        RecomputeOccluderBitAtTile(
            gridUid,
            grid,
            tileIndices,
            knownActiveOccluderUid: isSelfActiveOccluder ? uid : null);
    }

    /// <summary>
    /// Explicitly recomputes the occluder bit on a specific tile (excluding an optional shutting-down entity).
    /// </summary>
    public void RecomputeOccluderBitAtTile(
        EntityUid gridUid,
        MapGridComponent grid,
        Vector2i tileIndices,
        EntityUid? excludeUid = null,
        EntityUid? knownActiveOccluderUid = null)
    {
        var cache = EnsureCache(gridUid, grid);

        var chunkCoords = ZOpeningCacheComponent.TileToChunk(tileIndices);
        var local = ZOpeningCacheComponent.TileToLocal(tileIndices, chunkCoords);

        var hasEnabledOccluder = knownActiveOccluderUid != null && knownActiveOccluderUid != excludeUid;
        if (!hasEnabledOccluder)
        {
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
        }

        if (!cache.Chunks.TryGetValue(chunkCoords, out var chunk))
        {
            if (!hasEnabledOccluder)
                return;

            chunk = ZOpeningChunk.CreateEmpty(chunkCoords, cache.TileSize);
        }

        var oldMask = chunk.OccluderMask;
        ZOpeningChunk.SetBit(ref chunk.OccluderMask, local.X, local.Y, hasEnabledOccluder);

        if (chunk.OccluderMask == oldMask)
            return;

        chunk.Revision++;
        cache.Chunks[chunkCoords] = chunk;
        cache.Revision++;
        _cachedCascadeValid = false;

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
    /// Retrieves the exact 8x8 <paramref name="openMask"/> and <paramref name="nonEmptyMask"/> for
    /// <paramref name="chunkCoords"/> on <paramref name="gridUid"/> in O(1) without allocating.
    /// Missing chunks represent empty exterior space (<c>openMask = ulong.MaxValue</c>, <c>nonEmptyMask = 0UL</c>).
    /// </summary>
    public void GetChunkMasks(
        EntityUid gridUid,
        MapGridComponent grid,
        Vector2i chunkCoords,
        out ulong openMask,
        out ulong nonEmptyMask)
    {
        var cache = EnsureCache(gridUid, grid);
        if (cache.Chunks.TryGetValue(chunkCoords, out var chunk))
        {
            openMask = chunk.OpenTileMask;
            nonEmptyMask = chunk.NonEmptyMask;
            return;
        }

        openMask = ulong.MaxValue;
        nonEmptyMask = 0UL;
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
    /// Hooks into <see cref="TileVisibilitySystem"/> for the shared 2D visible tile list and filters purely
    /// via cached chunk <c>OpenTileMask</c> bitmasks.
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
        if (radius > TileVisibilitySystem.MaxShadowcastRadius)
        {
            CollectLowerDecksUnoccluded(currentMapUid, currentZMap.Depth, viewportWorldBounds, maxBelowRender, visibleLowerDecks);
            return;
        }

        var nearEdgeMask = TileVisibilitySystem.ComputeNearEdgeMask(tileCoordX, tileCoordY, eyeTile);

        // Reuse cached Deck 0 visible openings filtered from TileVisibilitySystem when inputs match
        if (_cachedDeck0GridUid != grid0Uid ||
            _cachedDeck0EyeTile != eyeTile ||
            _cachedDeck0NearEdgeMask != nearEdgeMask ||
            _cachedDeck0Clamp != localTileClamp ||
            _cachedDeck0Revision != cache0.Revision)
        {
            var visibleTiles = _tileVisibility.GetVisibleTiles(grid0Uid, cache0, eyeTile, nearEdgeMask, radius, localTileClamp);
            FilterOpenTilesFromVisible(
                cache0,
                visibleTiles,
                tileSize,
                _cachedDeck0OpenTiles,
                out _cachedDeck0ApertureLocalBox,
                out var openHash);

            if (_cachedDeck0GridUid != grid0Uid ||
                _cachedDeck0OpeningsCount != _cachedDeck0OpenTiles.Count ||
                _cachedDeck0OpeningsHash != openHash)
            {
                _cachedDeck0OpeningsCount = _cachedDeck0OpenTiles.Count;
                _cachedDeck0OpeningsHash = openHash;
                _visibleDeck0OpeningsVersion++;
            }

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

    private static void FilterOpenTilesFromVisible(
        ZOpeningCacheComponent cache,
        IReadOnlyList<Vector2i> visibleTiles,
        float tileSize,
        List<Vector2i> openResults,
        out Box2 apertureLocalBox,
        out int orderIndependentHash)
    {
        openResults.Clear();
        apertureLocalBox = default;
        orderIndependentHash = 0;

        var minX = int.MaxValue;
        var minY = int.MaxValue;
        var maxX = int.MinValue;
        var maxY = int.MinValue;

        for (var i = 0; i < visibleTiles.Count; i++)
        {
            var tile = visibleTiles[i];
            if (!IsTileOpenDownward(cache, tile))
                continue;

            openResults.Add(tile);
            orderIndependentHash ^= HashCode.Combine(tile.X, tile.Y);
            if (tile.X < minX) minX = tile.X;
            if (tile.Y < minY) minY = tile.Y;
            if (tile.X > maxX) maxX = tile.X;
            if (tile.Y > maxY) maxY = tile.Y;
        }

        if (openResults.Count > 0)
        {
            apertureLocalBox = new Box2(
                minX * tileSize,
                minY * tileSize,
                (maxX + 1) * tileSize,
                (maxY + 1) * tileSize);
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

        // Fast interior path: entire 3x3 neighborhood lies inside one 8x8 chunk (1 lookup instead of 9)
        if (centerLocal.X is >= 1 and <= 6 && centerLocal.Y is >= 1 and <= 6)
        {
            if (!cache.Chunks.TryGetValue(centerChunkCoord, out var chunk))
                return false;

            var populated = chunk.NonEmptyMask | chunk.OccluderMask;
            return ZOpeningChunk.IsAnyBitSetInRect(populated, centerLocal.X - 1, centerLocal.Y - 1, centerLocal.X + 1, centerLocal.Y + 1);
        }

        var enumerator = cache.EnumerateChunksInTileRange(tile.X - 1, tile.Y - 1, tile.X + 1, tile.Y + 1, includeMissingChunks: false);
        while (enumerator.MoveNext(out var slice))
        {
            var populated = slice.Chunk.NonEmptyMask | slice.Chunk.OccluderMask;
            if (ZOpeningChunk.IsAnyBitSetInRect(populated, slice.Lx0, slice.Ly0, slice.Lx1, slice.Ly1))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Returns true if every tile intersecting <paramref name="localBounds"/> on <paramref name="gridUid"/>
    /// is non-space (<see cref="ZOpeningChunk.NonSpaceMask"/> bit = 1). Used by <c>BeforeLightTargetOverlay</c>
    /// to skip the starlight blur/clamp pipeline when an indoor region has zero exposed space tiles.
    /// </summary>
    public bool IsLocalBoundsCoveredByNonSpace(EntityUid gridUid, MapGridComponent grid, Box2 localBounds)
    {
        var tileSize = grid.TileSize;
        if (tileSize <= 0f)
            return false;

        var cache = EnsureCache(gridUid, grid);
        if (!cache.HasAnyTiles || cache.Chunks.Count == 0)
            return false;

        if (!cache.TryComputeTileRange(localBounds, tileSize, clampToGridBounds: false, out var minTileX, out var minTileY, out var maxTileX, out var maxTileY))
            return false;

        var bounds = cache.GridTileBounds;
        if (minTileX < bounds.Left || maxTileX >= bounds.Right ||
            minTileY < bounds.Bottom || maxTileY >= bounds.Top)
        {
            return false;
        }

        var enumerator = cache.EnumerateChunksInTileRange(minTileX, minTileY, maxTileX, maxTileY, includeMissingChunks: true);
        while (enumerator.MoveNext(out var slice))
        {
            if (!slice.Exists)
                return false;

            if (!ZOpeningChunk.IsRectFullySet(slice.Chunk.NonSpaceMask, slice.Lx0, slice.Ly0, slice.Lx1, slice.Ly1))
                return false;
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
        var enumerator = cache.EnumerateChunksInLocalBounds(localBounds, tileSize, clampToGridBounds: true, includeMissingChunks: false);
        while (enumerator.MoveNext(out var slice))
        {
            if (slice.Chunk.NonEmptyMask != 0UL || slice.Chunk.OccluderMask != 0UL)
                return true;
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
    /// O(chunk) indoor fast-path check: returns false if EVERY tile overlapping <paramref name="localBounds"/>
    /// is solid and opaque (i.e., zero downward visibility in the viewport).
    /// Returns true if any overlapping chunk has non-zero <see cref="ZOpeningChunk.OpenTileMask"/>
    /// or lies outside populated chunks (exterior space).
    /// </summary>
    public bool HasAnyOpeningInLocalBounds(EntityUid gridUid, Box2 localBounds)
    {
        if (!_gridQuery.TryComp(gridUid, out var grid))
            return true;

        return HasAnyOpeningInLocalBounds(gridUid, grid, localBounds);
    }

    /// <summary>
    /// O(chunk) indoor fast-path check using a pre-resolved <see cref="MapGridComponent"/>.
    /// </summary>
    public bool HasAnyOpeningInLocalBounds(EntityUid gridUid, MapGridComponent grid, Box2 localBounds)
    {
        var tileSize = grid.TileSize;
        if (tileSize <= 0f)
            return true;

        var cache = EnsureCache(gridUid, grid);
        var enumerator = cache.EnumerateChunksInLocalBounds(localBounds, tileSize, clampToGridBounds: false, includeMissingChunks: true);
        while (enumerator.MoveNext(out var slice))
        {
            if (!slice.Exists)
                return true; // Exterior empty space chunk -> open downward!

            if (slice.Chunk.OpenTileMask == 0UL)
                continue;

            // Quick reject via cached OpenBounds
            var openBounds = slice.Chunk.OpenBounds;
            if (slice.Lx1 < openBounds.Left || slice.Lx0 >= openBounds.Right ||
                slice.Ly1 < openBounds.Bottom || slice.Ly0 >= openBounds.Top)
            {
                continue;
            }

            if (slice.CoversFullChunk)
                return true;

            if (ZOpeningChunk.IsAnyBitSetInRect(slice.Chunk.OpenTileMask, slice.Lx0, slice.Ly0, slice.Lx1, slice.Ly1))
                return true;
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
        return chunk.IsTileOpen(local.X, local.Y);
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
        return chunk.IsTileOccluded(local.X, local.Y);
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
