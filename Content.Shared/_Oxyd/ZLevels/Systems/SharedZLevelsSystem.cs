using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared.Maps;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Shared._Oxyd.ZLevels.Systems;

/// <summary>
/// Shared core query API for Z-level map stacks (<see cref="ZMapNetworkComponent"/>, <see cref="ZMapComponent"/>)
/// and aligned multi-Z grid assemblies (<see cref="MultiZGridComponent"/>, <see cref="MultiZGridDeckComponent"/>).
/// </summary>
public abstract partial class SharedZLevelsSystem : EntitySystem
{
    [Dependency] protected SharedMapSystem MapSys = default!;
    [Dependency] protected SharedTransformSystem TransformSys = default!;
    [Dependency] protected TurfSystem TurfSys = default!;

    protected EntityQuery<ZMapComponent> ZMapQuery;
    protected EntityQuery<ZMapNetworkComponent> ZNetworkQuery;
    protected EntityQuery<MultiZGridComponent> MultiZGridQuery;
    protected EntityQuery<MultiZGridDeckComponent> MultiZDeckQuery;
    protected EntityQuery<MapGridComponent> GridQuery;
    protected EntityQuery<TransformComponent> XformQuery;

    public const float PhysicalDeckHeightMeters = 2.5f;
    public const int PlayerMaxGridLevels = 6;
    public const int PlayerMaxDepthAboveOrigin = 1;
    public const int PlayerMaxDepthBelowOrigin = 5;
    private const int MaxVerticalScanDecks = 32;

    public override void Initialize()
    {
        base.Initialize();

        ZMapQuery = GetEntityQuery<ZMapComponent>();
        ZNetworkQuery = GetEntityQuery<ZMapNetworkComponent>();
        MultiZGridQuery = GetEntityQuery<MultiZGridComponent>();
        MultiZDeckQuery = GetEntityQuery<MultiZGridDeckComponent>();
        GridQuery = GetEntityQuery<MapGridComponent>();
        XformQuery = GetEntityQuery<TransformComponent>();
    }

    [SubscribeLocalEvent]
    protected virtual void OnNetworkStartup(Entity<ZMapNetworkComponent> ent, ref ComponentStartup args)
    {
        ent.Comp.RebuildDerivedCaches();
    }

    [SubscribeLocalEvent]
    private void OnNetworkAfterHandleState(Entity<ZMapNetworkComponent> ent, ref AfterAutoHandleStateEvent args)
    {
        ent.Comp.RebuildDerivedCaches();
    }

    [SubscribeLocalEvent]
    protected virtual void OnMultiZGridStartup(Entity<MultiZGridComponent> ent, ref ComponentStartup args)
    {
        ent.Comp.RebuildSortedDecks();
    }

    [SubscribeLocalEvent]
    private void OnMultiZGridAfterHandleState(Entity<MultiZGridComponent> ent, ref AfterAutoHandleStateEvent args)
    {
        ent.Comp.RebuildSortedDecks();
    }

    /// <summary>
    /// Resolves the <see cref="ZMapComponent"/> for a given <see cref="MapId"/>.
    /// </summary>
    public bool TryGetZMap(MapId mapId, out Entity<ZMapComponent> zMap)
    {
        zMap = default;
        if (mapId == MapId.Nullspace)
            return false;

        var mapUid = MapSys.GetMapOrInvalid(mapId);
        if (!mapUid.IsValid() || !ZMapQuery.TryComp(mapUid, out var comp))
            return false;

        zMap = (mapUid, comp);
        return true;
    }

    /// <summary>
    /// Resolves the owning <see cref="ZMapNetworkComponent"/> from either a Z-map entity or network entity.
    /// </summary>
    public bool TryGetZNetwork(EntityUid mapOrNetworkUid, out Entity<ZMapNetworkComponent> network)
    {
        if (ZNetworkQuery.TryComp(mapOrNetworkUid, out var directNet))
        {
            network = (mapOrNetworkUid, directNet);
            return true;
        }

        if (ZMapQuery.TryComp(mapOrNetworkUid, out var zMap) &&
            ZNetworkQuery.TryComp(zMap.NetworkUid, out var netComp))
        {
            network = (zMap.NetworkUid, netComp);
            return true;
        }

        network = default;
        return false;
    }

    /// <summary>
    /// Returns the Z-depth of a map entity (0 if not part of a Z-stack).
    /// </summary>
    public int GetDepth(EntityUid mapUid)
    {
        return ZMapQuery.TryComp(mapUid, out var zMap) ? zMap.Depth : 0;
    }

    /// <summary>
    /// Returns the Z-depth of a <see cref="MapId"/> (0 if not part of a Z-stack).
    /// </summary>
    public int GetDepth(MapId mapId)
    {
        return TryGetZMap(mapId, out var zMap) ? zMap.Comp.Depth : 0;
    }

    /// <summary>
    /// Looks up the map entity at an absolute <paramref name="depth"/> in the Z-stack containing <paramref name="mapOrNetworkUid"/>.
    /// </summary>
    public bool TryGetMapAtDepth(EntityUid mapOrNetworkUid, int depth, out EntityUid mapUid)
    {
        mapUid = EntityUid.Invalid;
        if (!TryGetZNetwork(mapOrNetworkUid, out var network))
            return false;

        if (!network.Comp.TryGetMapAtDepth(depth, out var found) || !Exists(found))
            return false;

        mapUid = found;
        return true;
    }

    /// <summary>
    /// Looks up the map entity at a relative <paramref name="deltaZ"/> offset from <paramref name="mapUid"/>.
    /// </summary>
    public bool TryGetMapOffset(EntityUid mapUid, int deltaZ, out EntityUid targetMapUid)
    {
        targetMapUid = EntityUid.Invalid;
        if (!ZMapQuery.TryComp(mapUid, out var zMap))
            return false;

        if (deltaZ == 0)
        {
            targetMapUid = mapUid;
            return true;
        }

        if (deltaZ == 1 && zMap.MapAbove is { } above && Exists(above))
        {
            targetMapUid = above;
            return true;
        }

        if (deltaZ == -1 && zMap.MapBelow is { } below && Exists(below))
        {
            targetMapUid = below;
            return true;
        }

        return TryGetMapAtDepth(zMap.NetworkUid, zMap.Depth + deltaZ, out targetMapUid);
    }

    /// <summary>
    /// Returns true if two maps belong to the same <see cref="ZMapNetworkComponent"/> (or are identical).
    /// </summary>
    public bool IsSameZNetwork(MapId mapA, MapId mapB, out int depthA, out int depthB)
    {
        if (mapA == mapB)
        {
            depthA = GetDepth(mapA);
            depthB = depthA;
            return mapA != MapId.Nullspace;
        }

        if (TryGetZMap(mapA, out var zA) &&
            TryGetZMap(mapB, out var zB) &&
            zA.Comp.NetworkUid == zB.Comp.NetworkUid &&
            zA.Comp.NetworkUid.IsValid())
        {
            depthA = zA.Comp.Depth;
            depthB = zB.Comp.Depth;
            return true;
        }

        depthA = 0;
        depthB = 0;
        return false;
    }

    /// <summary>
    /// Resolves the <see cref="MultiZGridComponent"/> assembly that <paramref name="gridUid"/> belongs to, if any.
    /// </summary>
    public bool TryGetMultiZAssembly(EntityUid gridUid, out Entity<MultiZGridComponent> assembly)
    {
        if (MultiZGridQuery.TryComp(gridUid, out var direct))
        {
            assembly = (gridUid, direct);
            return true;
        }

        if (MultiZDeckQuery.TryComp(gridUid, out var deck) &&
            MultiZGridQuery.TryComp(deck.AssemblyUid, out var comp))
        {
            assembly = (deck.AssemblyUid, comp);
            return true;
        }

        assembly = default;
        return false;
    }

    /// <summary>
    /// O(1) lookup for an aligned sibling deck grid at <paramref name="deltaZ"/> within the same <see cref="MultiZGridComponent"/>.
    /// </summary>
    public bool TryGetDeckGridOffset(EntityUid gridUid, int deltaZ, out EntityUid targetGridUid)
    {
        targetGridUid = EntityUid.Invalid;
        if (deltaZ == 0)
        {
            targetGridUid = gridUid;
            return GridQuery.HasComp(gridUid);
        }

        if (!MultiZDeckQuery.TryComp(gridUid, out var deck))
            return false;

        if (deltaZ == 1 && deck.GridAbove is { } above && Exists(above))
        {
            targetGridUid = above;
            return true;
        }

        if (deltaZ == -1 && deck.GridBelow is { } below && Exists(below))
        {
            targetGridUid = below;
            return true;
        }

        if (MultiZGridQuery.TryComp(deck.AssemblyUid, out var assembly) &&
            assembly.Decks.TryGetValue(deck.Depth + deltaZ, out var target) &&
            Exists(target))
        {
            targetGridUid = target;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Resolves the neighbor grid and exact tile index at <paramref name="deltaZ"/> for a given grid tile.
    /// Fast-path O(1) on aligned <see cref="MultiZGridComponent"/> assemblies; falls back to world-position lookup on static Z-maps.
    /// </summary>
    public bool TryResolveAlignedTile(
        EntityUid gridUid,
        Vector2i tileIndices,
        int deltaZ,
        out EntityUid targetGridUid,
        [NotNullWhen(true)] out MapGridComponent? targetGrid,
        out Vector2i targetTileIndices)
    {
        targetGridUid = EntityUid.Invalid;
        targetGrid = null;
        targetTileIndices = default;

        if (TryGetDeckGridOffset(gridUid, deltaZ, out var siblingGridUid) &&
            GridQuery.TryComp(siblingGridUid, out var siblingGrid))
        {
            targetGridUid = siblingGridUid;
            targetGrid = siblingGrid;
            targetTileIndices = tileIndices;
            return true;
        }

        if (!GridQuery.TryComp(gridUid, out var grid) || !XformQuery.TryComp(gridUid, out var xform))
            return false;

        if (xform.MapUid is not { } mapUid || !TryGetMapOffset(mapUid, deltaZ, out var targetMapUid))
            return false;

        if (!TryComp<MapComponent>(targetMapUid, out var targetMapComp))
            return false;

        var targetMapId = targetMapComp.MapId;
        var worldPos = MapSys.GridTileToWorldPos(gridUid, grid, tileIndices);

        if (!MapSys.TryFindGridAt(targetMapId, worldPos, out var foundGridUid, out var foundGrid))
            return false;

        targetGridUid = foundGridUid;
        targetGrid = foundGrid;
        targetTileIndices = MapSys.WorldToTile(foundGridUid, foundGrid, worldPos);
        return true;
    }

    /// <summary>
    /// Returns true if any aligned deck strictly above <paramref name="deckGridUid"/> in the same
    /// <see cref="MultiZGridComponent"/> has an airtight floor tile at <paramref name="tileIndices"/>
    /// (acting as a physical roof for the column below).
    /// </summary>
    public bool HasAirtightFloorAbove(EntityUid deckGridUid, Vector2i tileIndices)
    {
        var cur = deckGridUid;
        var steps = 0;
        while (steps++ < MaxVerticalScanDecks &&
               MultiZDeckQuery.TryComp(cur, out var deck) &&
               deck.GridAbove is { } aboveUid &&
               GridQuery.TryComp(aboveUid, out var aboveGrid))
        {
            if (MapSys.TryGetTile(aboveGrid, tileIndices, out var aboveTile) &&
                TurfSys.IsTileAirtightFloor(aboveTile))
            {
                return true;
            }

            cur = aboveUid;
        }

        return false;
    }

    /// <summary>
    /// Returns true if any aligned deck strictly above <paramref name="deckGridUid"/> has a non-open
    /// floor tile (including airtight floors and glass floors) covering <paramref name="tileIndices"/>.
    /// </summary>
    public bool HasSolidFloorAbove(EntityUid deckGridUid, Vector2i tileIndices)
    {
        var cur = deckGridUid;
        var steps = 0;
        while (steps++ < MaxVerticalScanDecks &&
               MultiZDeckQuery.TryComp(cur, out var deck) &&
               deck.GridAbove is { } aboveUid &&
               GridQuery.TryComp(aboveUid, out var aboveGrid))
        {
            if (MapSys.TryGetTile(aboveGrid, tileIndices, out var aboveTile) &&
                !aboveTile.IsEmpty &&
                !TurfSys.IsTileOpenFloorZ(aboveTile))
            {
                return true;
            }

            cur = aboveUid;
        }

        return false;
    }

    /// <summary>
    /// Returns true if any aligned deck strictly above <paramref name="deckGridUid"/> has an opaque
    /// (non-transparent) floor tile shading <paramref name="tileIndices"/> from overhead sunlight.
    /// </summary>
    public bool HasOpaqueFloorAbove(EntityUid deckGridUid, Vector2i tileIndices)
    {
        var cur = deckGridUid;
        var steps = 0;
        while (steps++ < MaxVerticalScanDecks &&
               MultiZDeckQuery.TryComp(cur, out var deck) &&
               deck.GridAbove is { } aboveUid &&
               GridQuery.TryComp(aboveUid, out var aboveGrid))
        {
            if (MapSys.TryGetTile(aboveGrid, tileIndices, out var aboveTile) &&
                !aboveTile.IsEmpty &&
                !TurfSys.IsTileTransparentZ(aboveTile))
            {
                return true;
            }

            cur = aboveUid;
        }

        return false;
    }

    /// <summary>
    /// Formats a deck label for UIs/alerts (uses explicit DeckName if configured, else "Deck +1" / "Deck 0" / "Deck -1").
    /// </summary>
    public string GetDeckLabel(EntityUid mapUid)
    {
        if (!ZMapQuery.TryComp(mapUid, out var zMap))
            return "Deck 0";

        if (!string.IsNullOrWhiteSpace(zMap.DeckName))
            return zMap.DeckName;

        return zMap.Depth > 0 ? $"Deck +{zMap.Depth}" : $"Deck {zMap.Depth}";
    }

    /// <summary>
    /// Formats a deck label for a given <see cref="MapId"/>.
    /// </summary>
    public string GetDeckLabel(MapId mapId)
    {
        return TryGetZMap(mapId, out var zMap) ? GetDeckLabel(zMap.Owner) : "Deck 0";
    }

    /// <summary>
    /// Returns true if two grids are identical or belong to the same <see cref="MultiZGridComponent"/> assembly.
    /// </summary>
    public bool AreDecksInSameAssembly(EntityUid gridA, EntityUid gridB)
    {
        if (gridA == gridB)
            return gridA.IsValid();

        if (!MultiZDeckQuery.TryComp(gridA, out var deckA) ||
            !MultiZDeckQuery.TryComp(gridB, out var deckB))
        {
            return false;
        }

        return deckA.AssemblyUid.IsValid() && deckA.AssemblyUid == deckB.AssemblyUid;
    }

    /// <summary>
    /// Checks whether a player is allowed to build or expand a grid to <paramref name="targetDepth"/>,
    /// enforcing the 6-level maximum per grid (at most 1 deck above <c>OriginDepth</c> and 5 decks below).
    /// Returns true immediately if a deck already exists at <paramref name="targetDepth"/>.
    /// </summary>
    public bool CanPlayerExpandGridToDepth(EntityUid gridUid, int targetDepth, out string? failReason)
    {
        failReason = null;
        if (!GridQuery.HasComp(gridUid))
        {
            failReason = "No valid grid to expand.";
            return false;
        }

        if (!TryGetMultiZAssembly(gridUid, out var assembly))
        {
            var baseDepth = XformQuery.TryComp(gridUid, out var xform) && xform.MapUid is { } mapUid
                ? GetDepth(mapUid)
                : 0;

            if (targetDepth > baseDepth + PlayerMaxDepthAboveOrigin)
            {
                failReason = "Cannot build more than 1 Z-level above a grid's base deck.";
                return false;
            }

            if (targetDepth < baseDepth - PlayerMaxDepthBelowOrigin)
            {
                failReason = "Cannot build more than 5 Z-levels below a grid's base deck.";
                return false;
            }

            return true;
        }

        if (assembly.Comp.Decks.TryGetValue(targetDepth, out var existing) && Exists(existing))
            return true;

        var originDepth = assembly.Comp.OriginDepth;
        if (targetDepth > originDepth + PlayerMaxDepthAboveOrigin)
        {
            failReason = "Cannot build more than 1 Z-level above a grid's base deck.";
            return false;
        }

        if (targetDepth < originDepth - PlayerMaxDepthBelowOrigin)
        {
            failReason = "Cannot build more than 5 Z-levels below a grid's base deck.";
            return false;
        }

        if (assembly.Comp.Decks.Count >= PlayerMaxGridLevels)
        {
            failReason = $"This grid has reached the maximum of {PlayerMaxGridLevels} Z-levels (1 above + 5 below).";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Returns true if <paramref name="tile"/> permits vertical risers, conveyors, chutes, stairs, and ramps
    /// to pass through: empty space, open cutouts (<see cref="TurfSystem.IsTileOpenFloorZ"/>),
    /// or non-airtight / non-solid floors such as <c>Lattice</c>.
    /// </summary>
    public bool IsVerticalPassageTileOpen(Tile tile)
    {
        return tile.IsEmpty || TurfSys.IsTileOpenFloorZ(tile) || !TurfSys.IsTileAirtightFloor(tile);
    }

    /// <summary>
    /// Returns true if the vertical passage between <paramref name="tileIndices"/> on <paramref name="gridUid"/>
    /// and the aligned tile on deck <c>z + deltaZ</c> is unobstructed by solid airtight floor plating.
    /// Open cutouts, empty space, and non-solid floors (e.g. <c>Lattice</c>) all permit vertical passage.
    /// For <c>deltaZ &gt; 0</c>, the dividing floor is the aligned tile on deck <c>z + 1</c>;
    /// for <c>deltaZ &lt; 0</c>, the dividing floor is <paramref name="tileIndices"/> on <paramref name="gridUid"/>.
    /// </summary>
    public bool IsVerticalPassageOpen(EntityUid gridUid, MapGridComponent grid, Vector2i tileIndices, int deltaZ)
    {
        if (deltaZ == 0)
            return false;

        if (deltaZ > 0)
        {
            if (!TryResolveAlignedTile(gridUid, tileIndices, deltaZ, out _, out var upperGrid, out var upperTile))
                return false;

            if (!MapSys.TryGetTile(upperGrid, upperTile, out var upperTileVal))
                return true;

            return IsVerticalPassageTileOpen(upperTileVal);
        }

        if (!MapSys.TryGetTile(grid, tileIndices, out var currentTileVal))
            return true;

        return IsVerticalPassageTileOpen(currentTileVal);
    }

    /// <summary>
    /// Returns true if <paramref name="tileIndices"/> on <paramref name="gridUid"/> is a solid (non-open) floor tile.
    /// </summary>
    public bool IsSolidFloorTile(MapGridComponent grid, Vector2i tileIndices)
    {
        return MapSys.TryGetTile(grid, tileIndices, out var tile) &&
               !tile.IsEmpty &&
               !TurfSys.IsTileOpenFloorZ(tile);
    }

    /// <summary>
    /// Returns true if <paramref name="tileIndices"/> on <paramref name="gridUid"/> is either a solid floor tile
    /// or an open/empty tile cardinally adjacent to at least one solid tile.
    /// </summary>
    public bool CanPlaceOnOpenOrSolidTile(EntityUid gridUid, MapGridComponent grid, Vector2i tileIndices)
    {
        if (IsSolidFloorTile(grid, tileIndices))
            return true;

        return IsSolidFloorTile(grid, tileIndices + new Vector2i(1, 0)) ||
               IsSolidFloorTile(grid, tileIndices + new Vector2i(-1, 0)) ||
               IsSolidFloorTile(grid, tileIndices + new Vector2i(0, 1)) ||
               IsSolidFloorTile(grid, tileIndices + new Vector2i(0, -1));
    }

    /// <summary>
    /// Returns true if an aligned deck immediately above or below <paramref name="gridUid"/> has a non-empty tile
    /// at <paramref name="tileIndices"/>, allowing vertical risers/connectors to stack over/under another deck's edge.
    /// </summary>
    public bool HasVerticalDeckSupport(EntityUid gridUid, Vector2i tileIndices)
    {
        return (TryResolveAlignedTile(gridUid, tileIndices, -1, out _, out var belowGrid, out var belowTile) &&
                MapSys.TryGetTile(belowGrid, belowTile, out var belowVal) && !belowVal.IsEmpty) ||
               (TryResolveAlignedTile(gridUid, tileIndices, +1, out _, out var aboveGrid, out var aboveTile) &&
                MapSys.TryGetTile(aboveGrid, aboveTile, out var aboveVal) && !aboveVal.IsEmpty);
    }

    /// <summary>
    /// Resolves a grid and tile index for placing an entity on an open or never-tiled edge tile
    /// cardinally adjacent to a solid floor tile (or, when <paramref name="allowVerticalDeckSupport"/> is true,
    /// vertically aligned with a non-empty tile on an adjacent Multi-Z deck).
    /// </summary>
    public bool TryFindAdjacentGridForEdgePlacement(
        EntityCoordinates coordinates,
        out EntityUid gridUid,
        [NotNullWhen(true)] out MapGridComponent? grid,
        out Vector2i tileIndices,
        bool allowVerticalDeckSupport = false)
    {
        gridUid = EntityUid.Invalid;
        grid = null;
        tileIndices = default;

        if (!coordinates.IsValid(EntityManager))
            return false;

        if (GridQuery.TryComp(coordinates.EntityId, out var directGrid))
        {
            var directTile = MapSys.LocalToTile(coordinates.EntityId, directGrid, coordinates);
            if (CanPlaceOnOpenOrSolidTile(coordinates.EntityId, directGrid, directTile) ||
                (allowVerticalDeckSupport && HasVerticalDeckSupport(coordinates.EntityId, directTile)))
            {
                gridUid = coordinates.EntityId;
                grid = directGrid;
                tileIndices = directTile;
                return true;
            }
        }

        var mapPos = TransformSys.ToMapCoordinates(coordinates);
        if (mapPos.MapId == MapId.Nullspace)
            return false;

        var grids = new List<Entity<MapGridComponent>>(4);
        var searchBox = new Box2(
            mapPos.Position - new Vector2(1.1f, 1.1f),
            mapPos.Position + new Vector2(1.1f, 1.1f));
        MapSys.FindGridsIntersecting(mapPos.MapId, searchBox, ref grids, approx: true);

        for (var i = 0; i < grids.Count; i++)
        {
            var (candUid, candGrid) = grids[i];
            var candTile = MapSys.WorldToTile(candUid, candGrid, mapPos.Position);
            if (CanPlaceOnOpenOrSolidTile(candUid, candGrid, candTile) ||
                (allowVerticalDeckSupport && HasVerticalDeckSupport(candUid, candTile)))
            {
                gridUid = candUid;
                grid = candGrid;
                tileIndices = candTile;
                return true;
            }
        }

        if (!allowVerticalDeckSupport)
            return false;

        var mapUid = MapSys.GetMapOrInvalid(mapPos.MapId);
        if (!mapUid.IsValid())
            return false;

        for (var deltaZ = -1; deltaZ <= 1; deltaZ += 2)
        {
            if (!TryGetMapOffset(mapUid, deltaZ, out var adjMapUid) ||
                !TryComp<MapComponent>(adjMapUid, out var adjMapComp))
            {
                continue;
            }

            if (!MapSys.TryFindGridAt(adjMapComp.MapId, mapPos.Position, out var adjGridUid, out var adjGrid))
                continue;

            if (!TryGetDeckGridOffset(adjGridUid, -deltaZ, out var siblingGridUid) ||
                !GridQuery.TryComp(siblingGridUid, out var siblingGrid))
            {
                continue;
            }

            gridUid = siblingGridUid;
            grid = siblingGrid;
            tileIndices = MapSys.WorldToTile(adjGridUid, adjGrid, mapPos.Position);
            return true;
        }

        return false;
    }
}
