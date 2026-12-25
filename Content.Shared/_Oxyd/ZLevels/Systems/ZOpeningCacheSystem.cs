using System.Numerics;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared.Doors;
using Content.Shared.Maps;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Shared._Oxyd.ZLevels.Systems;

/// <summary>
/// Maintains event-driven 8x8 <see cref="ZOpeningCacheComponent"/> bitmasks on every <see cref="MapGridComponent"/>.
/// Tracks both downward-transparent/open tiles (<c>OpenTileMask</c>) and enabled anchored 2D visual occluders (<c>OccluderMask</c>).
/// Shared between client (Phase 2 indoor fast-path & stair portal checks) and server (Phase 3 visibility-filtered PVS).
/// </summary>
public sealed partial class ZOpeningCacheSystem : EntitySystem
{
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private TurfSystem _turf = default!;

    private EntityQuery<ZOpeningCacheComponent> _cacheQuery;
    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<OccluderComponent> _occluderQuery;
    private EntityQuery<TransformComponent> _xformQuery;

    public override void Initialize()
    {
        base.Initialize();

        _cacheQuery = GetEntityQuery<ZOpeningCacheComponent>();
        _gridQuery = GetEntityQuery<MapGridComponent>();
        _occluderQuery = GetEntityQuery<OccluderComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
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
        var gridUid = args.Entity.Owner;
        var grid = args.Entity.Comp;
        var cache = EnsureComp<ZOpeningCacheComponent>(gridUid);

        foreach (var change in args.Changes)
        {
            UpdateTileOpenBit(gridUid, grid, cache, change.GridIndices, change.NewTile);
        }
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
                    OccluderMask = 0UL,
                    OpenBounds = new Box2i(0, 0, ZOpeningCacheComponent.ChunkSize, ZOpeningCacheComponent.ChunkSize),
                    Revision = 1,
                };
            }

            if (!_turf.IsTileTransparentZ(tileRef.Tile))
            {
                chunk.OpenTileMask &= ~bit;
            }
            else
            {
                chunk.OpenTileMask |= bit;
            }

            // Check anchored enabled occluders on this tile
            var hasOccluder = false;
            var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, indices);
            while (anchored.MoveNext(out var anchoredUid))
            {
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

        // Compute tight OpenBounds for every populated chunk
        var keys = new List<Vector2i>(cache.Chunks.Keys);
        foreach (var key in keys)
        {
            var chunk = cache.Chunks[key];
            chunk.RecomputeOpenBounds();
            cache.Chunks[key] = chunk;
        }

        cache.Revision++;
    }

    private void UpdateTileOpenBit(
        EntityUid gridUid,
        MapGridComponent grid,
        ZOpeningCacheComponent cache,
        Vector2i tileIndices,
        Tile newTile)
    {
        var chunkCoords = ZOpeningCacheComponent.TileToChunk(tileIndices);
        var local = ZOpeningCacheComponent.TileToLocal(tileIndices, chunkCoords);
        var bit = 1UL << ZOpeningCacheComponent.LocalToBitIndex(local.X, local.Y);

        var isOpen = _turf.IsTileTransparentZ(newTile);
        if (!newTile.IsEmpty)
            ExpandGridBounds(cache, tileIndices);

        if (!cache.Chunks.TryGetValue(chunkCoords, out var chunk))
        {
            if (isOpen)
                return; // Unallocated chunk already implies OpenTileMask = ulong.MaxValue

            chunk = new ZOpeningChunk
            {
                OpenTileMask = ulong.MaxValue,
                OccluderMask = 0UL,
                OpenBounds = new Box2i(0, 0, ZOpeningCacheComponent.ChunkSize, ZOpeningCacheComponent.ChunkSize),
                Revision = 0,
            };
        }

        var oldMask = chunk.OpenTileMask;
        if (isOpen)
            chunk.OpenTileMask |= bit;
        else
            chunk.OpenTileMask &= ~bit;

        if (chunk.OpenTileMask == oldMask && chunk.Revision > 0)
            return;

        chunk.RecomputeOpenBounds();
        chunk.Revision++;
        cache.Chunks[chunkCoords] = chunk;
        cache.Revision++;

        var ev = new ZOpeningCacheChangedEvent(gridUid, chunkCoords);
        RaiseLocalEvent(ref ev);
    }

    /// <summary>
    /// Updates the <see cref="ZOpeningChunk.OccluderMask"/> bit for an entity's tile whenever an occluder
    /// starts, shuts down, anchors/unanchors, or changes door open/closed state.
    /// </summary>
    public void UpdateOccluderForEntity(EntityUid uid, OccluderComponent occluder, bool forceRemoved)
    {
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
        if (!_cacheQuery.TryComp(gridUid, out var cache))
            return;

        var chunkCoords = ZOpeningCacheComponent.TileToChunk(tileIndices);
        var local = ZOpeningCacheComponent.TileToLocal(tileIndices, chunkCoords);
        var bit = 1UL << ZOpeningCacheComponent.LocalToBitIndex(local.X, local.Y);

        var hasEnabledOccluder = false;
        var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, tileIndices);
        while (anchored.MoveNext(out var anchoredUid))
        {
            if (anchoredUid.Value == excludeUid)
                continue;

            if (_occluderQuery.TryComp(anchoredUid.Value, out var occ) && occ.Enabled)
            {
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
    /// O(1) indoor fast-path check: returns false if EVERY tile overlapping <paramref name="localTileBounds"/>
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

        var chunkCoords = ZOpeningCacheComponent.TileToChunk(tileIndices);
        if (!cache.Chunks.TryGetValue(chunkCoords, out var chunk))
            return true;

        var local = ZOpeningCacheComponent.TileToLocal(tileIndices, chunkCoords);
        var bit = 1UL << ZOpeningCacheComponent.LocalToBitIndex(local.X, local.Y);
        return (chunk.OpenTileMask & bit) != 0UL;
    }

    /// <summary>
    /// O(1) bit check: true if the tile at <paramref name="tileIndices"/> has an enabled visual occluder.
    /// </summary>
    public bool IsTileOccluded(EntityUid gridUid, Vector2i tileIndices)
    {
        if (!_cacheQuery.TryComp(gridUid, out var cache))
            return false;

        var chunkCoords = ZOpeningCacheComponent.TileToChunk(tileIndices);
        if (!cache.Chunks.TryGetValue(chunkCoords, out var chunk))
            return false;

        var local = ZOpeningCacheComponent.TileToLocal(tileIndices, chunkCoords);
        var bit = 1UL << ZOpeningCacheComponent.LocalToBitIndex(local.X, local.Y);
        return (chunk.OccluderMask & bit) != 0UL;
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
