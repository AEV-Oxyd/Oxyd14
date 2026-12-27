using Content.Server.Atmos.Components;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Atmos;
using Content.Shared.Atmos.Components;
using Content.Shared.Maps;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Utility;

namespace Content.Server.Atmos.EntitySystems;

/// <summary>
/// Master-Driven 6-Direction Multi-Z Atmospheric Simulation (Scope A: Same-MultiZGrid + Outside-World MapAtmosphere).
/// Each deck retains its own <see cref="GridAtmosphereComponent.Tiles"/> dictionary so <c>GasTileOverlaySystem</c>
/// and <c>TileAtmosCollectionSerializer</c> (YAML save/load) work natively while the assembly's MasterDeck owns
/// unified scheduling (<c>ActiveTiles</c>, <c>ExcitedGroups</c>, <c>HotspotTiles</c>, <c>SuperconductivityTiles</c>,
/// <c>HighPressureDelta</c>, <c>PipeNets</c>, <c>UpdateCounter</c>, and <c>EqualizationQueueCycleControl</c>).
/// </summary>
public sealed partial class AtmosphereSystem
{
    [Dependency] private SharedZLevelsSystem _zLevels = default!;
    [Dependency] private SharedZPhysicsSystem _zPhysics = default!;
    [Dependency] private TurfSystem _turf = default!;

    [Dependency] private EntityQuery<GasTileOverlayComponent> _gasTileOverlayQuery = default!;
    [Dependency] private EntityQuery<MapGridComponent> _mapGridQuery = default!;
    [Dependency] private EntityQuery<TransformComponent> _xformQuery = default!;
    [Dependency] private EntityQuery<MultiZGridDeckComponent> _multiZDeckQuery = default!;
    [Dependency] private EntityQuery<MultiZGridComponent> _multiZGridQuery = default!;

    private void InitializeMultiZ()
    {
        SubscribeLocalEvent<MultiZGridDeckChangedEvent>(OnMultiZGridDeckChanged);
    }

    private void OnMultiZGridDeckChanged(ref MultiZGridDeckChangedEvent args)
    {
        if (!_multiZGridQuery.TryComp(args.AssemblyUid, out var assembly))
            return;

        if (!args.Added)
        {
            // Deck detached: restore independent simulation on the detached grid and unlink vertical neighbors
            if (_gridAtmosQuery.TryComp(args.DeckGridUid, out var detachedAtmos))
            {
                UnlinkAllVerticalTiles(detachedAtmos);
                detachedAtmos.MultiZMasterGrid = null;
                detachedAtmos.Simulated = true;
                InvalidateAllTiles((args.DeckGridUid, null, detachedAtmos));
            }

            if (assembly.MasterDeck.IsValid() &&
                _gridAtmosQuery.TryComp(assembly.MasterDeck, out var remainingMaster))
            {
                InvalidateAllMultiZDecks(assembly, remainingMaster);
            }

            return;
        }

        // Synchronize all decks in the assembly to share MasterDeck as their unified scheduler
        if (!assembly.MasterDeck.IsValid() || TerminatingOrDeleted(assembly.MasterDeck))
            return;

        var masterUid = assembly.MasterDeck;
        var masterAtmos = EnsureComp<GridAtmosphereComponent>(masterUid);
        EnsureComp<GasTileOverlayComponent>(masterUid);
        masterAtmos.MultiZMasterGrid = null;
        masterAtmos.Simulated = true;

        foreach (var (depth, deckUid) in assembly.Decks)
        {
            if (TerminatingOrDeleted(deckUid))
                continue;

            var deckAtmos = EnsureComp<GridAtmosphereComponent>(deckUid);
            EnsureComp<GasTileOverlayComponent>(deckUid);

            foreach (var tile in deckAtmos.Tiles.Values)
            {
                tile.DeckZ = depth;
            }

            if (deckUid == masterUid)
                continue;

            deckAtmos.MultiZMasterGrid = masterUid;
            deckAtmos.Simulated = false;

            // Migrate any pre-existing PipeNets / active tiles onto MasterDeck
            if (deckAtmos.PipeNets.Count > 0)
            {
                foreach (var pipeNet in deckAtmos.PipeNets)
                {
                    masterAtmos.PipeNets.Add(pipeNet);
                }

                deckAtmos.PipeNets.Clear();
            }

            if (deckAtmos.ActiveTiles.Count > 0)
            {
                foreach (var activeTile in deckAtmos.ActiveTiles)
                {
                    masterAtmos.ActiveTiles.Add(activeTile);
                }

                deckAtmos.ActiveTiles.Clear();
            }

            if (deckAtmos.ExcitedGroups.Count > 0)
            {
                foreach (var group in deckAtmos.ExcitedGroups)
                {
                    masterAtmos.ExcitedGroups.Add(group);
                }

                deckAtmos.ExcitedGroups.Clear();
            }

            if (deckAtmos.HotspotTiles.Count > 0)
            {
                foreach (var hs in deckAtmos.HotspotTiles)
                {
                    masterAtmos.HotspotTiles.Add(hs);
                }

                deckAtmos.HotspotTiles.Clear();
            }

            if (deckAtmos.SuperconductivityTiles.Count > 0)
            {
                foreach (var sc in deckAtmos.SuperconductivityTiles)
                {
                    masterAtmos.SuperconductivityTiles.Add(sc);
                }

                deckAtmos.SuperconductivityTiles.Clear();
            }

            if (deckAtmos.HighPressureDelta.Count > 0)
            {
                foreach (var hp in deckAtmos.HighPressureDelta)
                {
                    masterAtmos.HighPressureDelta.Add(hp);
                }

                deckAtmos.HighPressureDelta.Clear();
            }

            foreach (var invCoord in deckAtmos.InvalidatedCoords)
            {
                masterAtmos.MultiZInvalidatedCoords.Add((deckUid, invCoord));
            }

            deckAtmos.InvalidatedCoords.Clear();
        }

        InvalidateAllMultiZDecks(assembly, masterAtmos);
    }

    private void InvalidateAllMultiZDecks(MultiZGridComponent assembly, GridAtmosphereComponent masterAtmos)
    {
        var masterUid = assembly.MasterDeck;
        foreach (var (_, deckUid) in assembly.Decks)
        {
            if (TerminatingOrDeleted(deckUid) ||
                !_gridAtmosQuery.TryComp(deckUid, out var deckAtmos) ||
                !_mapGridQuery.TryComp(deckUid, out var deckGrid))
            {
                continue;
            }

            if (deckUid == masterUid)
            {
                InvalidateAllTiles((deckUid, deckGrid, deckAtmos));
                continue;
            }

            foreach (var indices in deckAtmos.Tiles.Keys)
            {
                masterAtmos.MultiZInvalidatedCoords.Add((deckUid, indices));
            }

            var enumerator = _map.GetAllTiles(deckUid, deckGrid);
            while (enumerator.MoveNext(out var tileRef))
            {
                masterAtmos.MultiZInvalidatedCoords.Add((deckUid, tileRef.Value.GridIndices));
            }
        }
    }

    /// <summary>
    /// Resolves the unified scheduler <see cref="GridAtmosphereComponent"/> (MasterDeck for MultiZGrids, else self).
    /// </summary>
    private GridAtmosphereComponent ResolveSchedulerAtmosphere(GridAtmosphereComponent gridAtmos)
    {
        if (gridAtmos.MultiZMasterGrid is { } masterUid &&
            _gridAtmosQuery.TryComp(masterUid, out var masterAtmos))
        {
            return masterAtmos;
        }

        return gridAtmos;
    }

    private bool TryResolveDeckAtmosEntity(
        EntityUid gridUid,
        out Entity<GridAtmosphereComponent, GasTileOverlayComponent, MapGridComponent, TransformComponent> deckEnt)
    {
        if (_gridAtmosQuery.TryComp(gridUid, out var atmos) &&
            _gasTileOverlayQuery.TryComp(gridUid, out var overlay) &&
            _mapGridQuery.TryComp(gridUid, out var grid) &&
            _xformQuery.TryComp(gridUid, out var xform))
        {
            deckEnt = (gridUid, atmos, overlay, grid, xform);
            return true;
        }

        deckEnt = default;
        return false;
    }

    /// <summary>
    /// Returns true if <paramref name="deckUid"/> physically covers <paramref name="idx"/> via either
    /// a non-empty grid tile (including <c>OpenSpace</c> / <c>StairwellOpen</c>) or an interior vertical void
    /// sheltered by an airtight floor tile on an upper deck.
    /// </summary>
    private bool HasDeckCoverage(EntityUid deckUid, MapGridComponent deckGrid, Vector2i idx)
    {
        if (_map.TryGetTile(deckGrid, idx, out var tile) && !tile.IsEmpty)
            return true;

        return IsInteriorVerticalVoid(deckUid, idx);
    }

    /// <summary>
    /// Returns true if an empty or <c>MapAtmosphere</c>-flagged tile (e.g. breached plating or indoor <c>Lattice</c>)
    /// at <paramref name="idx"/> on <paramref name="deckUid"/> sits directly above a non-space deck tile on Deck(z-1)
    /// AND is sheltered by an actual airtight floor tile on an upper deck — making it an interior vertical void
    /// instead of outer-space vacuum.
    /// </summary>
    private bool IsInteriorVerticalVoid(EntityUid deckUid, Vector2i idx)
    {
        if (!_multiZDeckQuery.TryComp(deckUid, out var deck) || deck.GridBelow is not { } belowUid)
            return false;

        if (!_zLevels.HasAirtightFloorAbove(deckUid, idx))
            return false;

        if (!_mapGridQuery.TryComp(belowUid, out var belowGrid))
            return false;

        if (!_map.TryGetTile(belowGrid, idx, out var belowTile) || belowTile.IsEmpty)
            return false;

        var belowDef = (ContentTileDefinition) _tileDefinitionManager[belowTile.TypeId];
        return !belowDef.MapAtmosphere;
    }

    /// <summary>
    /// Updates vertical <see cref="AtmosDirection.Up"/> (index 4) and <see cref="AtmosDirection.Down"/> (index 5)
    /// adjacency links for <paramref name="tile"/>, connecting aligned sibling decks of the same MultiZGrid
    /// or dedicated symmetric outside-world <see cref="MapAtmosphereComponent"/> boundary tiles.
    /// Multi-Z roofs are strictly physical airtight floor tiles on the level above (never <c>RoofComponent</c>).
    /// </summary>
    private void UpdateVerticalAdjacency(
        Entity<GridAtmosphereComponent, GasTileOverlayComponent, MapGridComponent, TransformComponent> deckEnt,
        TileAtmosphere tile,
        bool activate,
        GridAtmosphereComponent scheduler)
    {
        const int upIndex = 4;   // AtmosDirection.Up = 1 << 4
        const int downIndex = 5; // AtmosDirection.Down = 1 << 5

        var deckUid = deckEnt.Owner;
        var deckGrid = deckEnt.Comp3;
        var idx = tile.GridIndices;
        var hasMultiZDeck = _multiZDeckQuery.TryComp(deckUid, out var deckComp);
        var hasSelfCoverage = HasDeckCoverage(deckUid, deckGrid, idx);

        // --- 1) DOWN FACE (z <-> z-1 or open floor -> MapAtmosphere below) ---
        var blockedDown = tile.AirtightData.BlockedDirections.IsFlagSet(AtmosDirection.Down);
        if (!blockedDown && _map.TryGetTile(deckGrid, idx, out var hereTile) && _turf.IsTileAirtightFloor(hereTile))
            blockedDown = true;

        if (blockedDown || !hasSelfCoverage)
        {
            UnlinkVerticalDirection(tile, downIndex);
            RemoveVerticalBoundary(scheduler, deckUid, idx, isUpper: false);
        }
        else if (hasMultiZDeck &&
                 deckComp!.GridBelow is { } belowUid &&
                 TryResolveDeckAtmosEntity(belowUid, out var belowEnt) &&
                 HasDeckCoverage(belowUid, belowEnt.Comp3, idx))
        {
            RemoveVerticalBoundary(scheduler, deckUid, idx, isUpper: false);

            var belowTile = GetOrNewTile(belowUid, belowEnt.Comp1, idx, invalidateNew: false);
            belowTile.DeckZ = deckComp.Depth - 1;
            if (belowTile.Air == null && !belowTile.MapAtmosphere)
            {
                TryComp(belowEnt.Comp4.MapUid, out MapAtmosphereComponent? belowMapAtmos);
                UpdateTileData(belowEnt, belowMapAtmos, belowTile, scheduler);
                UpdateTileAir(belowEnt, belowTile, GetVolumeForTiles(belowEnt.Comp3));
            }

            if (belowTile.AirtightData.BlockedDirections.IsFlagSet(AtmosDirection.Up))
            {
                UnlinkVerticalDirection(tile, downIndex);
            }
            else
            {
                LinkVerticalPair(tile, downIndex, AtmosDirection.Down, belowTile, upIndex, AtmosDirection.Up);
                if (activate)
                    AddActiveTile(scheduler, belowTile);
            }
        }
        else if (!tile.MapAtmosphere && !tile.NoGridTile && deckEnt.Comp4.MapUid is { } lowerSourceMapUid)
        {
            // Open floor / bottom hull breach with no covered deck below -> outside-world MapAtmosphere!
            var boundaryMapUid = _zLevels.TryGetMapOffset(lowerSourceMapUid, -1, out var belowMapUid)
                ? belowMapUid
                : lowerSourceMapUid;
            var boundary = GetOrCreateVerticalBoundary(scheduler, deckUid, idx, isUpper: false, boundaryMapUid);
            LinkVerticalPair(tile, downIndex, AtmosDirection.Down, boundary, upIndex, AtmosDirection.Up);
            if (activate)
                AddActiveTile(scheduler, tile);
        }
        else
        {
            UnlinkVerticalDirection(tile, downIndex);
            RemoveVerticalBoundary(scheduler, deckUid, idx, isUpper: false);
        }

        // --- 2) UP FACE (z <-> z+1 airtight floor roof / open shaft, or exposed top -> MapAtmosphere) ---
        if (!hasMultiZDeck)
        {
            // Standard 2D non-MultiZ single-grid SS14 stations remain sealed upward.
            UnlinkVerticalDirection(tile, upIndex);
            RemoveVerticalBoundary(scheduler, deckUid, idx, isUpper: true);
            return;
        }

        var blockedUpHere = tile.AirtightData.BlockedDirections.IsFlagSet(AtmosDirection.Up);
        if (blockedUpHere || !hasSelfCoverage)
        {
            UnlinkVerticalDirection(tile, upIndex);
            RemoveVerticalBoundary(scheduler, deckUid, idx, isUpper: true);
        }
        else if (deckComp!.GridAbove is { } aboveUid &&
                 TryResolveDeckAtmosEntity(aboveUid, out var aboveEnt) &&
                 HasDeckCoverage(aboveUid, aboveEnt.Comp3, idx))
        {
            RemoveVerticalBoundary(scheduler, deckUid, idx, isUpper: true);

            var upperFloorAirtight = _map.TryGetTile(aboveEnt.Comp3, idx, out var aboveGTile) &&
                                     _turf.IsTileAirtightFloor(aboveGTile);

            if (upperFloorAirtight)
            {
                // Airtight floor on Deck(z + 1) physically roofs this tile -> sealed!
                UnlinkVerticalDirection(tile, upIndex);
            }
            else
            {
                var aboveTile = GetOrNewTile(aboveUid, aboveEnt.Comp1, idx, invalidateNew: false);
                aboveTile.DeckZ = deckComp.Depth + 1;
                if (aboveTile.Air == null && !aboveTile.MapAtmosphere)
                {
                    TryComp(aboveEnt.Comp4.MapUid, out MapAtmosphereComponent? aboveMapAtmos);
                    UpdateTileData(aboveEnt, aboveMapAtmos, aboveTile, scheduler);
                    UpdateTileAir(aboveEnt, aboveTile, GetVolumeForTiles(aboveEnt.Comp3));
                }

                if (aboveTile.AirtightData.BlockedDirections.IsFlagSet(AtmosDirection.Down))
                {
                    UnlinkVerticalDirection(tile, upIndex);
                }
                else
                {
                    LinkVerticalPair(tile, upIndex, AtmosDirection.Up, aboveTile, downIndex, AtmosDirection.Down);
                    if (activate)
                        AddActiveTile(scheduler, aboveTile);
                }
            }
        }
        else
        {
            // Promoted legacy 2D grids preserve their implicit roof unless an explicit cutout exists above.
            if (deckComp!.ImplicitCeiling)
            {
                UnlinkVerticalDirection(tile, upIndex);
                RemoveVerticalBoundary(scheduler, deckUid, idx, isUpper: true);
            }
            // No floor tile covering idx on Deck(z + 1) -> unroofed and open upward to outside-world MapAtmosphere!
            else if (tile.MapAtmosphere || tile.NoGridTile || deckEnt.Comp4.MapUid is not { } currentMapUid)
            {
                UnlinkVerticalDirection(tile, upIndex);
                RemoveVerticalBoundary(scheduler, deckUid, idx, isUpper: true);
            }
            else
            {
                var upperSourceMapUid = _zLevels.TryGetMapOffset(currentMapUid, 1, out var aboveMapUid)
                    ? aboveMapUid
                    : currentMapUid;
                var boundary = GetOrCreateVerticalBoundary(scheduler, deckUid, idx, isUpper: true, upperSourceMapUid);
                LinkVerticalPair(tile, upIndex, AtmosDirection.Up, boundary, downIndex, AtmosDirection.Down);
                if (activate)
                    AddActiveTile(scheduler, tile);
            }
        }
    }

    private TileAtmosphere GetOrCreateVerticalBoundary(
        GridAtmosphereComponent scheduler,
        EntityUid deckUid,
        Vector2i idx,
        bool isUpper,
        EntityUid sourceMapUid)
    {
        var key = (deckUid, idx, isUpper);
        if (!scheduler.VerticalBoundaryTiles.TryGetValue(key, out var boundary))
        {
            boundary = new TileAtmosphere
            {
                GridIndex = deckUid,
                GridIndices = idx,
                NoGridTile = true,
                MapAtmosphere = true,
                ThermalConductivity = 0.5f,
                HeatCapacity = float.PositiveInfinity,
            };
            scheduler.VerticalBoundaryTiles[key] = boundary;
        }

        TryComp(sourceMapUid, out MapAtmosphereComponent? mapAtmos);
        (boundary.Air, boundary.Space) = GetDefaultMapAtmosphere(mapAtmos);
        boundary.MapAtmosphere = true;
        return boundary;
    }

    private static void RemoveVerticalBoundary(
        GridAtmosphereComponent scheduler,
        EntityUid deckUid,
        Vector2i idx,
        bool isUpper)
    {
        if (!scheduler.VerticalBoundaryTiles.Remove((deckUid, idx, isUpper), out var boundary))
            return;

        UnlinkVerticalDirection(boundary, 4);
        UnlinkVerticalDirection(boundary, 5);
    }

    private static void LinkVerticalPair(
        TileAtmosphere a,
        int dirIndexA,
        AtmosDirection dirA,
        TileAtmosphere b,
        int dirIndexB,
        AtmosDirection dirB)
    {
        // Unlink previous partners if changing target
        if (a.AdjacentTiles[dirIndexA] is { } oldA && oldA != b)
            UnlinkVerticalDirection(a, dirIndexA);
        if (b.AdjacentTiles[dirIndexB] is { } oldB && oldB != a)
            UnlinkVerticalDirection(b, dirIndexB);

        a.AdjacentTiles[dirIndexA] = b;
        a.AdjacentBits |= dirA;

        b.AdjacentTiles[dirIndexB] = a;
        b.AdjacentBits |= dirB;

        DebugTools.Assert(!(a.AdjacentBits.IsFlagSet(dirA) ^ b.AdjacentBits.IsFlagSet(dirB)));
    }

    private static void UnlinkVerticalDirection(TileAtmosphere tile, int dirIndex)
    {
        var dir = (AtmosDirection) (1 << dirIndex);
        var oppIndex = dirIndex.ToOppositeIndex();
        var oppDir = (AtmosDirection) (1 << oppIndex);

        if (tile.AdjacentTiles[dirIndex] is { } prev)
        {
            if (prev.AdjacentTiles[oppIndex] == tile)
            {
                prev.AdjacentTiles[oppIndex] = null;
                prev.AdjacentBits &= ~oppDir;
                if (!prev.AdjacentBits.IsFlagSet(prev.MonstermosInfo.CurrentTransferDirection))
                    prev.MonstermosInfo.CurrentTransferDirection = AtmosDirection.Invalid;
            }
        }

        tile.AdjacentTiles[dirIndex] = null;
        tile.AdjacentBits &= ~dir;
        if (!tile.AdjacentBits.IsFlagSet(tile.MonstermosInfo.CurrentTransferDirection))
            tile.MonstermosInfo.CurrentTransferDirection = AtmosDirection.Invalid;
    }

    private static void UnlinkAllVerticalTiles(GridAtmosphereComponent atmos)
    {
        foreach (var tile in atmos.Tiles.Values)
        {
            UnlinkVerticalDirection(tile, 4);
            UnlinkVerticalDirection(tile, 5);
        }

        atmos.VerticalBoundaryTiles.Clear();
    }

    /// <summary>
    /// Ensures a simulated <see cref="TileAtmosphere"/> exists at <paramref name="idx"/> on <paramref name="gridUid"/>
    /// (allocating its <see cref="GasMixture"/> immediately rather than waiting for the next atmos tick) and returns
    /// its mixture. Useful when programmatically constructing multi-Z decks right after map initialization.
    /// </summary>
    public GasMixture? EnsureTileMixture(EntityUid gridUid, Vector2i idx, bool excite = true)
    {
        if (!TryResolveDeckAtmosEntity(gridUid, out var deckEnt))
            return null;

        var scheduler = ResolveSchedulerAtmosphere(deckEnt.Comp1);
        var tile = GetOrNewTile(gridUid, deckEnt.Comp1, idx, invalidateNew: true);
        if (_multiZDeckQuery.TryComp(gridUid, out var deckComp))
            tile.DeckZ = deckComp.Depth;

        TryComp(deckEnt.Comp4.MapUid, out MapAtmosphereComponent? mapAtmos);
        UpdateTileData(deckEnt, mapAtmos, tile, scheduler);
        UpdateTileAir(deckEnt, tile, GetVolumeForTiles(deckEnt.Comp3));

        if (excite && !tile.MapAtmosphere)
        {
            AddActiveTile(scheduler, tile);
            InvalidateVisuals((gridUid, deckEnt.Comp2), idx);
        }

        return tile.Air;
    }

    /// <summary>
    /// Refreshes any vertical boundary tiles attached to a MultiZGrid after MapAtmosphere changes.
    /// </summary>
    private void RefreshVerticalBoundariesForGrid(EntityUid gridUid, GridAtmosphereComponent atmos)
    {
        var scheduler = ResolveSchedulerAtmosphere(atmos);
        if (scheduler.VerticalBoundaryTiles.Count == 0)
            return;

        foreach (var key in scheduler.VerticalBoundaryTiles.Keys)
        {
            if (key.GridUid == gridUid)
                InvalidateTile(gridUid, key.Indices);
        }
    }
}
