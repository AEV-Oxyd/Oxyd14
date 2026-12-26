using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared._Oxyd.ZLevels.Stairs;
using Content.Shared.Maps;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Map.Events;

namespace Content.Server._Oxyd.ZLevels.Pvs;

/// <summary>
/// Maintains sparse 16x16 <see cref="ZLevelChunkComponent"/> data on <see cref="ChunkEntitySystem"/>
/// chunk entities for every grid's downward tile openings and anchored <see cref="ZStairComponent"/>s.
/// Aligns 1:1 with <c>PvsSystem.ChunkSize = 16</c> and <c>MapGridComponent.DefaultChunkSize = 16</c>.
/// </summary>
public sealed partial class ServerZLevelChunkSystem : EntitySystem
{
    [Dependency] private ChunkEntitySystem _chunkEntities = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private TurfSystem _turf = default!;

    private EntityQuery<ZLevelChunkComponent> _zChunkQuery;
    private EntityQuery<RegisteredZStairChunkComponent> _regStairQuery;
    private EntityQuery<PendingZLevelChunkRebuildComponent> _pendingRebuildQuery;
    private EntityQuery<ChunkContainerComponent> _chunkContainerQuery;
    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<TransformComponent> _xformQuery;
    private EntityQuery<ZStairComponent> _stairQuery;

    private readonly Dictionary<Vector2i, (ZChunkBitMask256 Open, ZChunkBitMask256 NonEmpty)> _rebuildScratch = new(64);
    private readonly List<Vector2i> _existingChunksScratch = new(64);
    private readonly HashSet<Vector2i> _dirtyChunksScratch = new(16);
    private readonly List<Vector2i> _changedEventsScratch = new(16);
    private readonly List<EntityUid> _pendingFlushScratch = new(8);

    public override void Initialize()
    {
        base.Initialize();

        _zChunkQuery = GetEntityQuery<ZLevelChunkComponent>();
        _regStairQuery = GetEntityQuery<RegisteredZStairChunkComponent>();
        _pendingRebuildQuery = GetEntityQuery<PendingZLevelChunkRebuildComponent>();
        _chunkContainerQuery = GetEntityQuery<ChunkContainerComponent>();
        _gridQuery = GetEntityQuery<MapGridComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
        _stairQuery = GetEntityQuery<ZStairComponent>();
    }

    public override void Shutdown()
    {
        base.Shutdown();
        _rebuildScratch.Clear();
        _existingChunksScratch.Clear();
        _dirtyChunksScratch.Clear();
        _changedEventsScratch.Clear();
        _pendingFlushScratch.Clear();
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        _pendingFlushScratch.Clear();
        var query = EntityQueryEnumerator<PendingZLevelChunkRebuildComponent, MapGridComponent>();
        while (query.MoveNext(out var gridUid, out _, out _))
        {
            _pendingFlushScratch.Add(gridUid);
        }

        for (var i = 0; i < _pendingFlushScratch.Count; i++)
        {
            var gridUid = _pendingFlushScratch[i];
            if (TerminatingOrDeleted(gridUid) || !_gridQuery.TryComp(gridUid, out var grid))
                continue;

            RemComp<PendingZLevelChunkRebuildComponent>(gridUid);
            RebuildGridChunks(gridUid, grid);
        }

        _pendingFlushScratch.Clear();
    }

    [SubscribeLocalEvent]
    private void OnGridStartup(GridStartupEvent args)
    {
        if (!_gridQuery.TryComp(args.EntityUid, out var grid))
            return;

        if (ShouldDeferChunkCreation(args.EntityUid))
        {
            EnsureComp<PendingZLevelChunkRebuildComponent>(args.EntityUid);
            return;
        }

        RebuildGridChunks(args.EntityUid, grid);
    }

    [SubscribeLocalEvent]
    private void OnChunkEntityAdded(ref ChunkEntityAddedEvent args)
    {
        if (!_pendingRebuildQuery.HasComp(args.Root))
            return;

        if (ShouldDeferChunkCreation(args.Root))
            return;

        if (_gridQuery.TryComp(args.Root, out var grid))
        {
            RemComp<PendingZLevelChunkRebuildComponent>(args.Root);
            RebuildGridChunks(args.Root, grid);
        }
    }

    [SubscribeLocalEvent]
    private void OnGridSplit(ref PostGridSplitEvent args)
    {
        if (_gridQuery.TryComp(args.Grid, out var newGrid))
            RebuildGridChunks(args.Grid, newGrid);

        if (_gridQuery.TryComp(args.OldGrid, out var oldGrid))
            RebuildGridChunks(args.OldGrid, oldGrid);
    }

    [SubscribeLocalEvent]
    private void OnTileChanged(ref TileChangedEvent args)
    {
        var changes = args.Changes;
        if (changes.Length == 0)
            return;

        var gridUid = args.Entity.Owner;
        var grid = args.Entity.Comp;
        if (!_chunkContainerQuery.HasComp(gridUid) || TerminatingOrDeleted(gridUid))
            return;

        if (ShouldDeferChunkCreation(gridUid))
        {
            EnsureComp<PendingZLevelChunkRebuildComponent>(gridUid);
            return;
        }

        if (_pendingRebuildQuery.HasComp(gridUid))
        {
            RemComp<PendingZLevelChunkRebuildComponent>(gridUid);
            RebuildGridChunks(gridUid, grid);
            return;
        }

        // Fast-path single tile edit avoids HashSet overhead
        if (changes.Length == 1)
        {
            var change = changes[0];
            var chunkIdx = SharedMapSystem.GetChunkIndices(change.GridIndices, ZChunkBitMask256.ChunkSize);
            if (ApplySingleTileChange(gridUid, grid, chunkIdx, change.GridIndices, change.OldTile, change.NewTile))
            {
                var ev = new ZLevelChunkChangedEvent(gridUid, chunkIdx);
                RaiseLocalEvent(ref ev);
            }

            return;
        }

        _dirtyChunksScratch.Clear();
        for (var i = 0; i < changes.Length; i++)
        {
            var change = changes[i];
            var chunkIdx = SharedMapSystem.GetChunkIndices(change.GridIndices, ZChunkBitMask256.ChunkSize);
            _dirtyChunksScratch.Add(chunkIdx);
        }

        _changedEventsScratch.Clear();
        foreach (var chunkIdx in _dirtyChunksScratch)
        {
            if (RefreshChunkFromGrid(gridUid, grid, chunkIdx))
                _changedEventsScratch.Add(chunkIdx);
        }

        _dirtyChunksScratch.Clear();

        for (var i = 0; i < _changedEventsScratch.Count; i++)
        {
            var ev = new ZLevelChunkChangedEvent(gridUid, _changedEventsScratch[i]);
            RaiseLocalEvent(ref ev);
        }

        _changedEventsScratch.Clear();
    }

    [SubscribeLocalEvent]
    private void OnZStairStateChanged(ref ZStairStateChangedEvent args)
    {
        if (args.Removed || !_stairQuery.TryComp(args.StairUid, out var stair))
            UnregisterStair(args.StairUid);
        else
            RefreshStairIndex((args.StairUid, stair));
    }

    /// <summary>
    /// Full initial rebuild of all 16x16 <see cref="ZLevelChunkComponent"/> tile masks and anchored stairs on a grid.
    /// </summary>
    public void RebuildGridChunks(EntityUid gridUid, MapGridComponent grid)
    {
        if (TerminatingOrDeleted(gridUid) || !_chunkContainerQuery.HasComp(gridUid))
            return;

        _rebuildScratch.Clear();

        foreach (var tileRef in _map.GetAllTiles(gridUid, grid, ignoreEmpty: true))
        {
            var indices = tileRef.GridIndices;
            var chunkIdx = SharedMapSystem.GetChunkIndices(indices, ZChunkBitMask256.ChunkSize);
            var rel = SharedMapSystem.GetChunkRelative(indices, ZChunkBitMask256.ChunkSize);

            if (!_rebuildScratch.TryGetValue(chunkIdx, out var masks))
                masks = (ZChunkBitMask256.AllOnes, ZChunkBitMask256.Zero);

            masks.NonEmpty.SetBit(rel.X, rel.Y);
            if (!_turf.IsTileTransparentZ(tileRef.Tile))
                masks.Open.ClearBit(rel.X, rel.Y);
            else
                masks.Open.SetBit(rel.X, rel.Y);

            _rebuildScratch[chunkIdx] = masks;
        }

        // Snapshot existing ZLevelChunkComponents on this grid so stale chunks can be cleared/pruned
        _existingChunksScratch.Clear();
        foreach (var chunkEnt in _chunkEntities.GetChunks(gridUid))
        {
            if (_zChunkQuery.HasComp(chunkEnt.Owner))
                _existingChunksScratch.Add(chunkEnt.Comp.Chunk);
        }

        // Update existing chunks that are no longer populated with tiles
        for (var i = 0; i < _existingChunksScratch.Count; i++)
        {
            var existingIdx = _existingChunksScratch[i];
            if (_rebuildScratch.ContainsKey(existingIdx))
                continue;

            if (_chunkEntities.TryGetChunk(gridUid, existingIdx, out var chunkEnt) &&
                _zChunkQuery.TryComp(chunkEnt.Value.Owner, out var zChunk))
            {
                zChunk.OpenTileMask = ZChunkBitMask256.AllOnes;
                zChunk.NonEmptyMask = ZChunkBitMask256.Zero;
                zChunk.Revision++;
                TryPruneChunk(chunkEnt.Value, zChunk);
            }
        }

        _existingChunksScratch.Clear();

        // Apply rebuilt tile masks sparsely
        foreach (var (chunkIdx, masks) in _rebuildScratch)
        {
            ApplyChunkMasks(gridUid, chunkIdx, masks.Open, masks.NonEmpty);
        }

        _rebuildScratch.Clear();

        // Ensure any anchored stairs already attached to this grid are indexed
        if (_xformQuery.TryComp(gridUid, out var gridXform))
        {
            var childEnum = gridXform.ChildEnumerator;
            while (childEnum.MoveNext(out var child))
            {
                if (_stairQuery.TryComp(child, out var stair))
                    RefreshStairIndex((child, stair));
            }
        }
    }

    /// <summary>
    /// Retrieves the exact 16x16 <paramref name="openMask"/> and <paramref name="nonEmptyMask"/> for
    /// <paramref name="chunkIdx"/> on <paramref name="gridUid"/> in O(1) without allocating.
    /// </summary>
    public void GetChunkMasks(
        EntityUid gridUid,
        MapGridComponent grid,
        Vector2i chunkIdx,
        out ZChunkBitMask256 openMask,
        out ZChunkBitMask256 nonEmptyMask)
    {
        FlushPendingRebuildIfReady(gridUid, grid);

        if (_chunkEntities.TryGetChunk(gridUid, chunkIdx, out var chunkEnt) &&
            _zChunkQuery.TryComp(chunkEnt.Value.Owner, out var zChunk))
        {
            openMask = zChunk.OpenTileMask;
            nonEmptyMask = zChunk.NonEmptyMask;
            return;
        }

        if (_map.HasChunk(gridUid, grid, chunkIdx))
        {
            // Populated MapChunk with no sparse ZLevelChunkComponent -> 100% solid opaque floor
            openMask = ZChunkBitMask256.Zero;
            nonEmptyMask = ZChunkBitMask256.AllOnes;
            return;
        }

        // No MapChunk -> 100% empty exterior space
        openMask = ZChunkBitMask256.AllOnes;
        nonEmptyMask = ZChunkBitMask256.Zero;
    }

    /// <summary>
    /// Returns the <see cref="ZLevelChunkComponent"/> attached to <paramref name="chunkIdx"/>'s
    /// <see cref="ChunkEntityComponent"/> if present.
    /// </summary>
    public bool TryGetZChunk(EntityUid gridUid, Vector2i chunkIdx, out ZLevelChunkComponent? zChunk)
    {
        if (_pendingRebuildQuery.HasComp(gridUid) && _gridQuery.TryComp(gridUid, out var grid))
            FlushPendingRebuildIfReady(gridUid, grid);

        if (_chunkEntities.TryGetChunk(gridUid, chunkIdx, out var chunkEnt) &&
            _zChunkQuery.TryComp(chunkEnt.Value.Owner, out zChunk))
        {
            return true;
        }

        zChunk = null;
        return false;
    }

    /// <summary>
    /// O(1) chunk-backed check: returns true if any tile intersecting <paramref name="localBounds"/>
    /// is open/transparent downward (including exterior empty space outside populated chunks).
    /// </summary>
    public bool HasAnyOpeningInLocalBounds(EntityUid gridUid, MapGridComponent grid, Box2 localBounds)
    {
        var tileSize = grid.TileSize;
        if (tileSize <= 0f)
            return true;

        var minTileX = (int) MathF.Floor(localBounds.Left / tileSize);
        var minTileY = (int) MathF.Floor(localBounds.Bottom / tileSize);
        var maxTileX = (int) MathF.Floor(localBounds.Right / tileSize);
        var maxTileY = (int) MathF.Floor(localBounds.Top / tileSize);

        var minChunk = SharedMapSystem.GetChunkIndices(new Vector2i(minTileX, minTileY), ZChunkBitMask256.ChunkSize);
        var maxChunk = SharedMapSystem.GetChunkIndices(new Vector2i(maxTileX, maxTileY), ZChunkBitMask256.ChunkSize);

        for (var cy = minChunk.Y; cy <= maxChunk.Y; cy++)
        {
            var baseY = cy * ZChunkBitMask256.ChunkSize;
            var ly0 = Math.Max(0, minTileY - baseY);
            var ly1 = Math.Min(ZChunkBitMask256.ChunkSize - 1, maxTileY - baseY);

            for (var cx = minChunk.X; cx <= maxChunk.X; cx++)
            {
                var baseX = cx * ZChunkBitMask256.ChunkSize;
                var lx0 = Math.Max(0, minTileX - baseX);
                var lx1 = Math.Min(ZChunkBitMask256.ChunkSize - 1, maxTileX - baseX);

                GetChunkMasks(gridUid, grid, new Vector2i(cx, cy), out var openMask, out _);
                if (openMask.IsZero)
                    continue;

                var viewMask = ZChunkBitMask256.CreateRectMask(lx0, ly0, lx1, ly1);
                if (!(openMask & viewMask).IsZero)
                    return true;
            }
        }

        return false;
    }

    private bool ApplySingleTileChange(
        EntityUid gridUid,
        MapGridComponent grid,
        Vector2i chunkIdx,
        Vector2i tileIndices,
        Tile oldTile,
        Tile newTile)
    {
        // If this chunk already has a ZLevelChunkComponent, apply an O(1) bit flip directly
        if (_chunkEntities.TryGetChunk(gridUid, chunkIdx, out var chunkEnt) &&
            _zChunkQuery.TryComp(chunkEnt.Value.Owner, out var zChunk))
        {
            var rel = SharedMapSystem.GetChunkRelative(tileIndices, ZChunkBitMask256.ChunkSize);
            var oldOpen = zChunk.OpenTileMask;
            var oldNonEmpty = zChunk.NonEmptyMask;

            var isNonEmpty = !newTile.IsEmpty;
            var isOpen = _turf.IsTileTransparentZ(newTile);

            if (isNonEmpty)
                zChunk.NonEmptyMask.SetBit(rel.X, rel.Y);
            else
                zChunk.NonEmptyMask.ClearBit(rel.X, rel.Y);

            if (isOpen)
                zChunk.OpenTileMask.SetBit(rel.X, rel.Y);
            else
                zChunk.OpenTileMask.ClearBit(rel.X, rel.Y);

            if (zChunk.OpenTileMask == oldOpen && zChunk.NonEmptyMask == oldNonEmpty)
                return false;

            zChunk.Revision++;
            TryPruneChunk(chunkEnt.Value, zChunk);
            return true;
        }

        // Fast no-op checks when chunk has no sparse ZLevelChunkComponent yet:
        // - Already 100% empty (!HasChunk) and old->new is empty->empty.
        // - Already 100% solid (HasChunk) and old->new is opaque solid -> opaque solid.
        var hasChunk = _map.HasChunk(gridUid, grid, chunkIdx);
        if (!hasChunk && oldTile.IsEmpty && newTile.IsEmpty)
            return false;

        if (hasChunk &&
            !oldTile.IsEmpty && !_turf.IsTileTransparentZ(oldTile) &&
            !newTile.IsEmpty && !_turf.IsTileTransparentZ(newTile))
        {
            return false;
        }

        // Chunk transitioned out of its implicit 100%-solid or 100%-empty state:
        // rebuild its 16x16 masks directly from the MapGridComponent chunk so the bitmask is guaranteed exact.
        return RefreshChunkFromGrid(gridUid, grid, chunkIdx);
    }

    private bool RefreshChunkFromGrid(EntityUid gridUid, MapGridComponent grid, Vector2i chunkIdx)
    {
        ZChunkBitMask256 openMask;
        ZChunkBitMask256 nonEmptyMask;

        if (!_map.HasChunk(gridUid, grid, chunkIdx))
        {
            openMask = ZChunkBitMask256.AllOnes;
            nonEmptyMask = ZChunkBitMask256.Zero;
        }
        else
        {
            ComputeChunkMasksFromGrid(gridUid, grid, chunkIdx, out openMask, out nonEmptyMask);
        }

        return ApplyChunkMasks(gridUid, chunkIdx, openMask, nonEmptyMask);
    }

    private void ComputeChunkMasksFromGrid(
        EntityUid gridUid,
        MapGridComponent grid,
        Vector2i chunkIdx,
        out ZChunkBitMask256 openMask,
        out ZChunkBitMask256 nonEmptyMask)
    {
        openMask = ZChunkBitMask256.AllOnes;
        nonEmptyMask = ZChunkBitMask256.Zero;

        var tileSize = grid.TileSize;
        if (tileSize <= 0f)
            return;

        var baseX = chunkIdx.X * ZChunkBitMask256.ChunkSize;
        var baseY = chunkIdx.Y * ZChunkBitMask256.ChunkSize;
        var localAabb = new Box2(
            (baseX + 0.01f) * tileSize,
            (baseY + 0.01f) * tileSize,
            (baseX + ZChunkBitMask256.ChunkSize - 0.01f) * tileSize,
            (baseY + ZChunkBitMask256.ChunkSize - 0.01f) * tileSize);

        var enumerator = _map.GetLocalTilesIntersecting(gridUid, grid, localAabb, ignoreEmpty: true);
        while (enumerator.MoveNext(out var tileRef))
        {
            var lx = tileRef.GridIndices.X - baseX;
            var ly = tileRef.GridIndices.Y - baseY;
            if ((uint) lx >= ZChunkBitMask256.ChunkSize || (uint) ly >= ZChunkBitMask256.ChunkSize)
                continue;

            nonEmptyMask.SetBit(lx, ly);
            if (!_turf.IsTileTransparentZ(tileRef.Tile))
                openMask.ClearBit(lx, ly);
        }
    }

    private bool ApplyChunkMasks(
        EntityUid gridUid,
        Vector2i chunkIdx,
        in ZChunkBitMask256 openMask,
        in ZChunkBitMask256 nonEmptyMask)
    {
        var isImplicitSolidOrEmpty =
            (openMask.IsZero && nonEmptyMask.IsAllOnes) ||
            (openMask.IsAllOnes && nonEmptyMask.IsZero);

        if (_chunkEntities.TryGetChunk(gridUid, chunkIdx, out var existingChunkEnt) &&
            _zChunkQuery.TryComp(existingChunkEnt.Value.Owner, out var existing))
        {
            if (existing.OpenTileMask == openMask && existing.NonEmptyMask == nonEmptyMask)
                return false;

            existing.OpenTileMask = openMask;
            existing.NonEmptyMask = nonEmptyMask;
            existing.Revision++;
            TryPruneChunk(existingChunkEnt.Value, existing);
            return true;
        }

        if (isImplicitSolidOrEmpty)
        {
            // Transitioned directly between 100% solid and 100% empty (or unchanged):
            // notify listeners without allocating a ChunkEntity.
            return true;
        }

        var chunkEnt = _chunkEntities.GetOrCreateChunk(gridUid, chunkIdx);
        var zChunk = EnsureComp<ZLevelChunkComponent>(chunkEnt.Owner);
        zChunk.OpenTileMask = openMask;
        zChunk.NonEmptyMask = nonEmptyMask;
        zChunk.Revision++;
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
            !_gridQuery.TryComp(gridUid, out var grid) ||
            !_chunkContainerQuery.HasComp(gridUid))
        {
            return;
        }

        if (ShouldDeferChunkCreation(gridUid))
        {
            EnsureComp<PendingZLevelChunkRebuildComponent>(gridUid);
            return;
        }

        var tile = _map.LocalToTile(gridUid, grid, xform.Coordinates);
        var chunkIdx = SharedMapSystem.GetChunkIndices(tile, ZChunkBitMask256.ChunkSize);

        var chunkEnt = _chunkEntities.GetOrCreateChunk(gridUid, chunkIdx);
        var hadZChunk = _zChunkQuery.TryComp(chunkEnt.Owner, out var zChunk);
        if (!hadZChunk || zChunk == null)
        {
            zChunk = EnsureComp<ZLevelChunkComponent>(chunkEnt.Owner);
            if (_map.HasChunk(gridUid, grid, chunkIdx))
            {
                ComputeChunkMasksFromGrid(gridUid, grid, chunkIdx, out var openMask, out var nonEmptyMask);
                zChunk.OpenTileMask = openMask;
                zChunk.NonEmptyMask = nonEmptyMask;
            }
            else
            {
                zChunk.OpenTileMask = ZChunkBitMask256.AllOnes;
                zChunk.NonEmptyMask = ZChunkBitMask256.Zero;
            }
        }

        var set = ent.Comp.IsUpper ? zChunk.UpperStairs : zChunk.LowerStairs;
        set.Add(ent.Owner);
        zChunk.Revision++;

        var reg = EnsureComp<RegisteredZStairChunkComponent>(ent.Owner);
        reg.GridUid = gridUid;
        reg.Chunk = chunkIdx;
        reg.IsUpper = ent.Comp.IsUpper;

        var ev = new ZLevelChunkChangedEvent(gridUid, chunkIdx);
        RaiseLocalEvent(ref ev);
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

        if (!Exists(oldGrid) || TerminatingOrDeleted(oldGrid))
            return;

        if (!_chunkEntities.TryGetChunk(oldGrid, oldChunk, out var chunkEnt) ||
            !_zChunkQuery.TryComp(chunkEnt.Value.Owner, out var zChunk))
        {
            return;
        }

        var set = oldIsUpper ? zChunk.UpperStairs : zChunk.LowerStairs;
        if (!set.Remove(stairUid))
            return;

        zChunk.Revision++;
        TryPruneChunk(chunkEnt.Value, zChunk);

        var ev = new ZLevelChunkChangedEvent(oldGrid, oldChunk);
        RaiseLocalEvent(ref ev);
    }

    private bool ShouldDeferChunkCreation(EntityUid gridUid)
    {
        if (!_chunkContainerQuery.TryComp(gridUid, out var container))
            return true;

        // While deserializing a map YAML that contains saved ChunkEntities (e.g. decal chunks),
        // the grid starts up before its saved ChunkEntities finish OnChunkStartup().
        // Calling GetOrCreateChunk before SavedChunkCount == ChunkCount would create duplicate ChunkEntities.
        return container.SavedChunkCount > container.ChunkCount;
    }

    private void FlushPendingRebuildIfReady(EntityUid gridUid, MapGridComponent grid)
    {
        if (!_pendingRebuildQuery.HasComp(gridUid) || ShouldDeferChunkCreation(gridUid))
            return;

        RemComp<PendingZLevelChunkRebuildComponent>(gridUid);
        RebuildGridChunks(gridUid, grid);
    }

    private void TryPruneChunk(Entity<ChunkEntityComponent> chunkEnt, ZLevelChunkComponent zChunk)
    {
        if (!zChunk.CanPrune || TerminatingOrDeleted(chunkEnt.Owner))
            return;

        RemComp<ZLevelChunkComponent>(chunkEnt.Owner);
        _chunkEntities.TryRemoveChunk((chunkEnt.Owner, chunkEnt.Comp, MetaData(chunkEnt.Owner)));
    }
}
