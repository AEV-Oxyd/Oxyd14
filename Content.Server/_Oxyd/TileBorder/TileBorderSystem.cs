using System.Collections.Frozen;
using System.Numerics;
using Content.Server.Decals;
using Content.Shared._Oxyd.TileBorder;
using Content.Shared.Decals;
using Content.Shared.Maps;
using Robust.Server.GameStates;
using Robust.Shared.EntitySerialization;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Map.Events;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.TileBorder;

/// <summary>
/// Server-authored floor rims: one precomposed decal per rim tile, oriented via Decal.Angle.
/// Trusts DecalSystem for storage, chunk ownership, and dirtying — no ChunkEntitySystem /
/// DecalChunkComponent access, no dirty-chunk drain, no ExplosionSystem deferral.
/// No RobustToolbox / engine changes.
/// </summary>
public sealed partial class TileBorderSystem : EntitySystem
{
    // 1. EntitySystem dependencies
    [Dependency] private DecalSystem _decals = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private ITileDefinitionManager _tiles = default!;
    [Dependency] private IPrototypeManager _prototypes = default!;
    [Dependency] private TurfSystem _turf = default!;

    // 2. EntityQuery dependencies
    [Dependency] private EntityQuery<ChunkContainerComponent> _chunkContainerQuery = default!;
    [Dependency] private EntityQuery<MapComponent> _mapQuery = default!;
    [Dependency] private EntityQuery<MapGridComponent> _gridQuery = default!;

    // 4. Constant values
    private static readonly Vector2 StripPad = new(0.5f);

    // 5. Variables and fields
    private FrozenDictionary<int, ContentTileDefinition> _byTypeId = FrozenDictionary<int, ContentTileDefinition>.Empty;
    private FrozenDictionary<int, string> _groupByTypeId = FrozenDictionary<int, string>.Empty;
    private FrozenSet<string> _validProtos = FrozenSet<string>.Empty;
    private int _indexedTileCount = -1;

    private readonly List<Vector2i> _affectedTiles = new(9);
    private readonly List<DecalIndex> _strip = new();
    private readonly List<(EntityUid Uid, MapGridComponent Grid)> _pendingRebuilds = new();
    private readonly HashSet<EntityUid> _serializationStrippedGrids = new();

    // 6. Overrides
    public override void Initialize()
    {
        base.Initialize();
        EnsureIndex();
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        if (_serializationStrippedGrids.Count > 0)
            RestoreStrippedSerializationGrids();

        _pendingRebuilds.Clear();
        var pendingQuery = AllEntityQuery<PendingTileBorderRebuildComponent, MapGridComponent>();
        while (pendingQuery.MoveNext(out var uid, out _, out var grid))
        {
            _pendingRebuilds.Add((uid, grid));
        }

        if (_pendingRebuilds.Count == 0)
            return;

        for (var i = 0; i < _pendingRebuilds.Count; i++)
        {
            var (uid, grid) = _pendingRebuilds[i];
            if (TerminatingOrDeleted(uid) || IsAwaitingSavedChunks(uid))
                continue;

            RemComp<PendingTileBorderRebuildComponent>(uid);
            RebuildGrid(uid, grid);
        }

        _pendingRebuilds.Clear();
    }

    // 7. Methods
    [SubscribeLocalEvent]
    private void OnGridStartup(GridStartupEvent ev)
    {
        // Defer rebuild until after deserialization completes so any saved DecalChunk
        // entities and legacy DecalGridComponents start up first. Uninitialized / paused
        // mapping grids never receive MapInitEvent, so Update drains this active marker.
        EnsureComp<PendingTileBorderRebuildComponent>(ev.EntityUid);
    }

    [SubscribeLocalEvent]
    private void OnGridInit(Entity<MapGridComponent> grid, ref MapInitEvent args)
    {
        if (IsAwaitingSavedChunks(grid))
        {
            EnsureComp<PendingTileBorderRebuildComponent>(grid);
            return;
        }

        RemComp<PendingTileBorderRebuildComponent>(grid);
        RebuildGrid(grid, grid.Comp);
    }

    [SubscribeLocalEvent]
    private void OnTileChanged(ref TileChangedEvent args)
    {
        var grid = args.Entity.Owner;
        if (!_gridQuery.TryComp(grid, out var gridComp))
            return;

        if (IsAwaitingSavedChunks(grid))
        {
            EnsureComp<PendingTileBorderRebuildComponent>(grid);
            return;
        }

        // Explosions batch many tile changes into one event. Union the affected
        // neighbourhoods first, then strip+emit once so we never rebuild from a
        // half-applied blast and leave stale rims/lattice links.
        _affectedTiles.Clear();
        foreach (var change in args.Changes)
        {
            TileBorderChunks.AppendAffectedTiles(change.GridIndices, _affectedTiles);
        }

        var seen = new HashSet<Vector2i>();
        var unique = new List<Vector2i>(_affectedTiles.Count);
        foreach (var tile in _affectedTiles)
        {
            if (seen.Add(tile))
                unique.Add(tile);
        }

        foreach (var tile in unique)
            StripGeneratedAt(grid, tile);

        foreach (var tile in unique)
            EmitRims(grid, gridComp, tile);
    }

    [SubscribeLocalEvent]
    private void OnGridSplit(ref PostGridSplitEvent ev)
    {
        if (_gridQuery.TryComp(ev.OldGrid, out var oldGrid))
        {
            if (IsAwaitingSavedChunks(ev.OldGrid))
                EnsureComp<PendingTileBorderRebuildComponent>(ev.OldGrid);
            else
                RebuildGrid(ev.OldGrid, oldGrid);
        }

        if (_gridQuery.TryComp(ev.Grid, out var grid))
        {
            if (IsAwaitingSavedChunks(ev.Grid))
                EnsureComp<PendingTileBorderRebuildComponent>(ev.Grid);
            else
                RebuildGrid(ev.Grid, grid);
        }
    }

    /// <summary>
    /// While deserializing a map YAML that contains saved <see cref="ChunkEntityComponent"/> entities,
    /// grid startup and grid-split events fire before saved chunk entities finish <c>OnChunkStartup</c>.
    /// Creating a decal chunk while <c>SavedChunkCount &gt; ChunkCount</c> would trigger a duplicate chunk
    /// assertion when the saved chunk starts up.
    /// </summary>
    private bool IsAwaitingSavedChunks(EntityUid grid)
    {
        return _chunkContainerQuery.TryComp(grid, out var container) &&
               container.SavedChunkCount > container.ChunkCount;
    }

    [SubscribeLocalEvent]
    private void OnPrototypesReloaded(PrototypesReloadedEventArgs args)
    {
        if (!args.WasModified<ContentTileDefinition>() && !args.WasModified<DecalPrototype>())
            return;

        RebuildIndex();

        var query = AllEntityQuery<MapGridComponent>();
        while (query.MoveNext(out var uid, out var grid))
        {
            RemComp<PendingTileBorderRebuildComponent>(uid);
            RebuildGrid(uid, grid);
        }
    }

    [SubscribeLocalEvent(
        after: [typeof(DecalSystem)],
        before: [typeof(ServerChunkEntitySystem), typeof(ChunkEntitySystem)])]
    private void OnBeforeSerialization(BeforeSerializationEvent ev)
    {
        if (ev.Category != FileCategory.Map &&
            ev.Category != FileCategory.Grid &&
            ev.Category != FileCategory.Save)
        {
            return;
        }

        var targetMaps = new HashSet<EntityUid>();
        foreach (var uid in ev.Entities)
        {
            if (_gridQuery.HasComp(uid))
                _serializationStrippedGrids.Add(uid);

            if (_mapQuery.HasComp(uid))
                targetMaps.Add(uid);
        }

        if (targetMaps.Count > 0)
        {
            var gridQuery = AllEntityQuery<MapGridComponent, TransformComponent>();
            while (gridQuery.MoveNext(out var gridUid, out _, out var xform))
            {
                if (xform.MapUid is { } mapUid && targetMaps.Contains(mapUid))
                    _serializationStrippedGrids.Add(gridUid);
            }
        }

        foreach (var gridUid in _serializationStrippedGrids)
        {
            if (!TerminatingOrDeleted(gridUid))
                _decals.RemoveGeneratedTileBorders(gridUid);
        }

        ev.Entities.RemoveWhere(uid => Deleted(uid));
    }

    [SubscribeLocalEvent]
    private void OnAfterSerialization(AfterSerializationEvent ev)
    {
        RestoreStrippedSerializationGrids();
    }

    private void RestoreStrippedSerializationGrids()
    {
        if (_serializationStrippedGrids.Count == 0)
            return;

        foreach (var gridUid in _serializationStrippedGrids)
        {
            if (TerminatingOrDeleted(gridUid) ||
                !_gridQuery.TryComp(gridUid, out var gridComp))
            {
                continue;
            }

            RemComp<PendingTileBorderRebuildComponent>(gridUid);
            RebuildGrid(gridUid, gridComp);
        }

        _serializationStrippedGrids.Clear();
    }

    private void RebuildGrid(EntityUid grid, MapGridComponent gridComp)
    {
        EnsureIndex();
        _decals.RemoveGeneratedTileBorders(grid);

        foreach (var tile in _map.GetAllTiles(grid, gridComp, false))
        {
            EmitRims(grid, gridComp, tile.GridIndices);
        }
    }

    private void EnsureIndex()
    {
        // TurfSystem registers tile definitions in its Initialize(), which may run after
        // TileBorderSystem.Initialize() depending on assembly discovery order.
        if (_tiles.Count > 0 && _indexedTileCount != _tiles.Count)
            RebuildIndex();
    }

    /// <summary>
    /// Rebuilds the tile-border lookup tables once tile definitions are registered and on prototype reload.
    /// </summary>
    private void RebuildIndex()
    {
        var byTypeId = new Dictionary<int, ContentTileDefinition>();
        var groupByTypeId = new Dictionary<int, string>();

        foreach (var def in _tiles)
        {
            if (def is not ContentTileDefinition content || content.BorderSprites == null)
                continue;

            byTypeId[def.TileId] = content;
            groupByTypeId[def.TileId] = TileBorderMask.ResolveGroup(content);
        }

        var validProtos = new HashSet<string>();
        foreach (var proto in _prototypes.EnumeratePrototypes<DecalPrototype>())
        {
            if (TileBorderDecals.IsGenerated(proto.ID))
                validProtos.Add(proto.ID);
        }

        _byTypeId = byTypeId.ToFrozenDictionary();
        _groupByTypeId = groupByTypeId.ToFrozenDictionary();
        _validProtos = validProtos.ToFrozenSet();
        _indexedTileCount = _tiles.Count;
    }

    private void EmitRims(EntityUid grid, MapGridComponent gridComp, Vector2i pos)
    {
        EnsureIndex();

        if (!_map.TryGetTile(gridComp, pos, out var tile))
            return;

        if (!_byTypeId.TryGetValue(tile.TypeId, out var def))
            return;

        if (!_groupByTypeId.TryGetValue(tile.TypeId, out var group))
            return;

        var mask = TileBorderMask.Compute(pos, group, neighbour =>
        {
            if (!_map.TryGetTile(gridComp, neighbour, out var other))
                return null;

            // Same borderGroup always links (floors and lattices).
            if (_groupByTypeId.TryGetValue(other.TypeId, out var otherGroup) && otherGroup == group)
                return group;

            // Eris parity (lattice.dm): lattice also links toward non-space solid tiles.
            // Floor-rim (BorderRotate) path stays same-group-only.
            if (!def.BorderRotate && !_turf.IsSpace(other))
                return group;

            return null;
        });

        byte stateKey;
        Angle rotation;
        if (def.BorderRotate)
        {
            // Floor rims: fully 8-neighbour-surrounded → fill sprite only.
            if (TileBorderMask.IsInterior(mask))
                return;

            stateKey = TileBorderMask.Canonicalize(mask, out var cwTurns);
            rotation = Angle.FromDegrees(cwTurns * 90);
        }
        else
        {
            // Absolute cardinal art (Eris lattices): the frame IS the tile art over a
            // transparent fill, so every dir_sum 00..0f is emitted — isolated (00:
            // capped square), partial connections (01..0e) and interiors (0f: full
            // mesh) each render their own state. No Decal.Angle rotation. Requires
            // DecalSystem to allow TileBorder-* on isSpace tiles (Lattice).
            stateKey = TileBorderMask.CardinalDirSum(mask);
            rotation = Angle.Zero;
        }

        var id = TileBorderDecals.PrototypeId(def.BorderSprites!.Value, stateKey);
        if (!_validProtos.Contains(id))
            return;

        var coords = new EntityCoordinates(grid, new Vector2(pos.X, pos.Y));
        _decals.TryAddDecal(
            id,
            coords,
            out _,
            rotation: rotation,
            zIndex: TileBorderDecals.ZIndex,
            cleanable: false);
    }

    private void StripGeneratedAt(EntityUid grid, Vector2i tile)
    {
        var origin = new Vector2(tile.X, tile.Y);
        var bounds = new Box2(origin - StripPad, origin + StripPad);

        _strip.Clear();
        foreach (var (index, decal) in _decals.GetDecalsIntersecting(grid, bounds))
        {
            if (TileBorderDecals.IsGenerated(decal.Id))
                _strip.Add(index);
        }

        foreach (var index in _strip)
        {
            _decals.RemoveDecal(grid, index);
        }
    }
}
