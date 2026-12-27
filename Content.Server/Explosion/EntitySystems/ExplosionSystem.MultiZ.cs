using System.Numerics;
using Content.Shared._Oxyd.ZLevels.Combat;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Maps;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Server.Explosion.EntitySystems;

/// <summary>
/// Cross-Z secondary blast wave propagation and deck plating breach logic for multi-Z explosions.
/// Scans all tiles reached by the primary blast flood so waves spread through open stairwells,
/// shafts, and breached plating across multiple decks without vertical ping-ponging.
/// </summary>
public sealed partial class ExplosionSystem
{
    [Dependency] private SharedZLevelsSystem _zLevels = default!;
    [Dependency] private SharedZBallisticSystem _zBallistic = default!;

    private const float MinCrossZSourceIntensity = 6f;
    private const float MinSecondaryExplosionIntensity = 3.5f;
    private const float FloorBreachTotalIntensityThreshold = 30f;
    private const float CeilingBreachTotalIntensityThreshold = 40f;
    private const float TileFloorBreachIntensity = 18f;
    private const float TileCeilingBreachIntensity = 24f;
    private const float OpenSpaceAttenuation = 0.60f;
    private const float BreachedFloorAttenuation = 0.35f;
    private const float PortalClusterRadius = 3.5f;
    private const float PortalClusterRadiusSq = PortalClusterRadius * PortalClusterRadius;
    private const int MaxCrossZPortalsPerDirection = 4;
    private const int MaxCrossZPropagationDepth = 4;

    private readonly record struct CrossZPortalTile(
        Vector2 WorldPos,
        float TileIntensity,
        float Attenuation,
        bool IsEpicenter)
    {
        public float EffectiveEnergy => TileIntensity * Attenuation;
    }

    private sealed class CrossZPortalCluster
    {
        public Vector2 CenterWorldPos;
        public float PeakTileIntensity;
        public float BestAttenuation;
        public float SumEffectiveEnergy;
        public bool ContainsEpicenter;
        public float TargetTotalIntensity;
    }

    private void TryPropagateCrossZExplosion(
        QueuedExplosion queued,
        ExplosionSpaceTileFlood? spaceData,
        Dictionary<EntityUid, ExplosionGridTileFlood> gridData,
        List<float> iterationIntensity,
        Matrix3x2 spaceMatrix)
    {
        if (queued.ZPropagationDepth >= MaxCrossZPropagationDepth ||
            queued.TotalIntensity < MinCrossZSourceIntensity ||
            iterationIntensity.Count == 0)
        {
            return;
        }

        if (!_zLevels.TryGetZMap(queued.Epicenter.MapId, out var zMap))
            return;

        var openSpaceTileId = _tileDefinitionManager["OpenSpace"].TileId;

        // 1) Downward propagation to Deck(z - 1)
        if (queued.ZPropagationDir <= 0 &&
            _zLevels.TryGetMapOffset(zMap.Owner, -1, out var lowerMapUid) &&
            TryComp<MapComponent>(lowerMapUid, out var lowerMapComp))
        {
            PropagateCrossZDirection(
                queued,
                deltaZ: -1,
                lowerMapComp.MapId,
                openSpaceTileId,
                spaceData,
                gridData,
                iterationIntensity,
                spaceMatrix);
        }

        // 2) Upward propagation to Deck(z + 1)
        if (queued.ZPropagationDir >= 0 &&
            _zLevels.TryGetMapOffset(zMap.Owner, 1, out var upperMapUid) &&
            TryComp<MapComponent>(upperMapUid, out var upperMapComp))
        {
            PropagateCrossZDirection(
                queued,
                deltaZ: 1,
                upperMapComp.MapId,
                openSpaceTileId,
                spaceData,
                gridData,
                iterationIntensity,
                spaceMatrix);
        }
    }

    private void PropagateCrossZDirection(
        QueuedExplosion queued,
        sbyte deltaZ,
        MapId targetMapId,
        ushort openSpaceTileId,
        ExplosionSpaceTileFlood? spaceData,
        Dictionary<EntityUid, ExplosionGridTileFlood> gridData,
        List<float> iterationIntensity,
        Matrix3x2 spaceMatrix)
    {
        var portals = new List<CrossZPortalTile>();

        foreach (var (gridUid, flood) in gridData)
        {
            if (TerminatingOrDeleted(gridUid))
                continue;

            var tileSize = flood.Grid.Comp.TileSize;
            var halfTile = new Vector2(tileSize * 0.5f);
            var gridWorldMatrix = _transformSystem.GetWorldMatrix(gridUid);

            foreach (var (iter, tileList) in flood.TileLists)
            {
                if (iter < 0 || iter >= iterationIntensity.Count)
                    continue;

                var tileIntensity = iterationIntensity[iter];
                if (tileIntensity <= 0f)
                    continue;

                var isEpicenter = iter == 0;
                for (var i = 0; i < tileList.Count; i++)
                {
                    var tileIdx = tileList[i];
                    var worldPos = Vector2.Transform((Vector2) tileIdx * tileSize + halfTile, gridWorldMatrix);
                    EvaluateCrossZPortalTile(
                        queued,
                        deltaZ,
                        targetMapId,
                        openSpaceTileId,
                        worldPos,
                        tileIntensity,
                        isEpicenter,
                        flood.Grid,
                        tileIdx,
                        portals);
                }
            }
        }

        if (spaceData != null)
        {
            var halfSpace = new Vector2(spaceData.TileSize * 0.5f);
            foreach (var (iter, tileList) in spaceData.TileLists)
            {
                if (iter < 0 || iter >= iterationIntensity.Count)
                    continue;

                var tileIntensity = iterationIntensity[iter];
                if (tileIntensity <= 0f)
                    continue;

                var isEpicenter = iter == 0;
                for (var i = 0; i < tileList.Count; i++)
                {
                    var tileIdx = tileList[i];
                    var worldPos = Vector2.Transform((Vector2) tileIdx * spaceData.TileSize + halfSpace, spaceMatrix);
                    EvaluateCrossZPortalTile(
                        queued,
                        deltaZ,
                        targetMapId,
                        openSpaceTileId,
                        worldPos,
                        tileIntensity,
                        isEpicenter,
                        sourceGrid: null,
                        sourceTileIdx: default,
                        portals);
                }
            }
        }

        if (portals.Count == 0)
            return;

        // Sort highest-energy portals first so clusters anchor on the strongest openings/breaches.
        portals.Sort(static (a, b) =>
        {
            var cmp = b.EffectiveEnergy.CompareTo(a.EffectiveEnergy);
            if (cmp != 0)
                return cmp;

            return b.IsEpicenter.CompareTo(a.IsEpicenter);
        });

        var clusters = new List<CrossZPortalCluster>(MaxCrossZPortalsPerDirection);
        var maxBestAttenuation = 0f;

        for (var i = 0; i < portals.Count; i++)
        {
            var portal = portals[i];
            CrossZPortalCluster? matched = null;

            for (var c = 0; c < clusters.Count; c++)
            {
                if (Vector2.DistanceSquared(clusters[c].CenterWorldPos, portal.WorldPos) <= PortalClusterRadiusSq)
                {
                    matched = clusters[c];
                    break;
                }
            }

            if (matched == null)
            {
                if (clusters.Count >= MaxCrossZPortalsPerDirection)
                    continue;

                matched = new CrossZPortalCluster
                {
                    CenterWorldPos = portal.WorldPos,
                    PeakTileIntensity = portal.TileIntensity,
                    BestAttenuation = portal.Attenuation,
                    SumEffectiveEnergy = portal.EffectiveEnergy,
                    ContainsEpicenter = portal.IsEpicenter,
                };
                clusters.Add(matched);
            }
            else
            {
                matched.SumEffectiveEnergy += portal.EffectiveEnergy;
                if (portal.TileIntensity > matched.PeakTileIntensity)
                    matched.PeakTileIntensity = portal.TileIntensity;
                if (portal.Attenuation > matched.BestAttenuation)
                    matched.BestAttenuation = portal.Attenuation;
                if (portal.IsEpicenter)
                {
                    matched.ContainsEpicenter = true;
                    matched.CenterWorldPos = portal.WorldPos;
                }
            }

            if (matched.BestAttenuation > maxBestAttenuation)
                maxBestAttenuation = matched.BestAttenuation;
        }

        var epicenterIntensity = MathF.Max(iterationIntensity[0], 1f);
        var sumTargetTotal = 0f;

        for (var c = 0; c < clusters.Count; c++)
        {
            var cluster = clusters[c];
            var baseMax = queued.TotalIntensity * cluster.BestAttenuation;
            if (cluster.ContainsEpicenter)
            {
                cluster.TargetTotalIntensity = baseMax;
            }
            else
            {
                var peakRatio = Math.Clamp(cluster.PeakTileIntensity / epicenterIntensity, 0.15f, 1.0f);
                cluster.TargetTotalIntensity = MathF.Min(baseMax, MathF.Max(cluster.SumEffectiveEnergy, baseMax * peakRatio));
            }

            sumTargetTotal += cluster.TargetTotalIntensity;
        }

        // Conserve total blast energy so multi-opening spread never amplifies beyond a direct vertical pass.
        var maxDirectionEnergy = queued.TotalIntensity * maxBestAttenuation;
        var normScale = sumTargetTotal > maxDirectionEnergy && sumTargetTotal > 0f
            ? maxDirectionEnergy / sumTargetTotal
            : 1f;

        for (var c = 0; c < clusters.Count; c++)
        {
            var cluster = clusters[c];
            var secondaryTotal = cluster.TargetTotalIntensity * normScale;
            if (secondaryTotal < MinSecondaryExplosionIntensity)
                continue;

            var secondaryMaxTile = cluster.ContainsEpicenter
                ? queued.MaxTileIntensity * cluster.BestAttenuation
                : MathF.Min(
                    queued.MaxTileIntensity * cluster.BestAttenuation,
                    cluster.PeakTileIntensity * cluster.BestAttenuation);

            if (secondaryMaxTile <= 0.5f)
                continue;

            QueueExplosionInternal(
                new MapCoordinates(cluster.CenterWorldPos, targetMapId),
                queued.Proto.ID,
                secondaryTotal,
                queued.Slope,
                secondaryMaxTile,
                queued.Cause,
                queued.TileBreakScale,
                queued.MaxTileBreak,
                queued.CanCreateVacuum,
                addLog: false,
                zPropagationDir: deltaZ,
                zPropagationDepth: queued.ZPropagationDepth + 1);
        }
    }

    private void EvaluateCrossZPortalTile(
        QueuedExplosion queued,
        sbyte deltaZ,
        MapId targetMapId,
        ushort openSpaceTileId,
        Vector2 worldPos,
        float tileIntensity,
        bool isEpicenter,
        Entity<MapGridComponent>? sourceGrid,
        Vector2i sourceTileIdx,
        List<CrossZPortalTile> portals)
    {
        if (deltaZ < 0)
        {
            if (_zBallistic.IsWorldPosOpenDownward(queued.Epicenter.MapId, worldPos))
            {
                portals.Add(new CrossZPortalTile(worldPos, tileIntensity, OpenSpaceAttenuation, isEpicenter));
                return;
            }

            if (queued.MaxTileBreak <= 0 || sourceGrid is not { } srcGrid)
                return;

            var shouldBreach = (isEpicenter && queued.TotalIntensity >= FloorBreachTotalIntensityThreshold) ||
                               tileIntensity * queued.TileBreakScale >= TileFloorBreachIntensity;
            if (!shouldBreach || !CanBreachFloorTile(srcGrid, sourceTileIdx, openSpaceTileId))
                return;

            _map.SetTile(srcGrid.Owner, srcGrid.Comp, sourceTileIdx, new Tile(openSpaceTileId));
            portals.Add(new CrossZPortalTile(worldPos, tileIntensity, BreachedFloorAttenuation, isEpicenter));
            return;
        }

        // deltaZ > 0 (upward into Deck z + 1)
        if (_zBallistic.IsWorldPosOpenDownward(targetMapId, worldPos))
        {
            portals.Add(new CrossZPortalTile(worldPos, tileIntensity, OpenSpaceAttenuation, isEpicenter));
            return;
        }

        if (queued.MaxTileBreak <= 0)
            return;

        var shouldBreachCeiling = (isEpicenter && queued.TotalIntensity >= CeilingBreachTotalIntensityThreshold) ||
                                  tileIntensity * queued.TileBreakScale >= TileCeilingBreachIntensity;
        if (!shouldBreachCeiling ||
            !_map.TryFindGridAt(targetMapId, worldPos, out var upperGridUid, out var upperGrid))
        {
            return;
        }

        var upperTileIdx = _map.WorldToTile(upperGridUid, upperGrid, worldPos);
        if (!CanBreachFloorTile((upperGridUid, upperGrid), upperTileIdx, openSpaceTileId))
            return;

        _map.SetTile(upperGridUid, upperGrid, upperTileIdx, new Tile(openSpaceTileId));
        portals.Add(new CrossZPortalTile(worldPos, tileIntensity, BreachedFloorAttenuation, isEpicenter));
    }

    private bool CanBreachFloorTile(Entity<MapGridComponent> grid, Vector2i tileIdx, ushort openSpaceTileId)
    {
        if (!_map.TryGetTileRef(grid.Owner, grid.Comp, tileIdx, out var tileRef) ||
            tileRef.Tile.IsEmpty ||
            tileRef.Tile.TypeId == openSpaceTileId)
        {
            return false;
        }

        if (_tileDefinitionManager[tileRef.Tile.TypeId] is not ContentTileDefinition tileDef ||
            tileDef.Indestructible)
        {
            return false;
        }

        foreach (var ent in _map.GetAnchoredEntities(grid.Owner, grid.Comp, tileIdx))
        {
            if (IsBlockingTurf(ent))
                return false;
        }

        return true;
    }
}
