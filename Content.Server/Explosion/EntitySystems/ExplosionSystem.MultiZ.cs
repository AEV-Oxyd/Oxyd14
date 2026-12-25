using Content.Shared._Oxyd.ZLevels.Combat;
using Content.Shared._Oxyd.ZLevels.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Server.Explosion.EntitySystems;

/// <summary>
/// Cross-Z secondary blast wave propagation and deck plating breach logic for multi-Z explosions.
/// </summary>
public sealed partial class ExplosionSystem
{
    [Dependency] private SharedZLevelsSystem _zLevels = default!;
    [Dependency] private SharedZBallisticSystem _zBallistic = default!;

    private const float MinCrossZIntensity = 12f;
    private const float FloorBreachIntensityThreshold = 30f;
    private const float CeilingBreachIntensityThreshold = 40f;
    private const float OpenSpaceAttenuation = 0.60f;
    private const float BreachedFloorAttenuation = 0.35f;

    private bool _propagatingCrossZ;

    private void TryPropagateCrossZExplosion(
        MapCoordinates epicenter,
        string typeId,
        float totalIntensity,
        float slope,
        float maxTileIntensity,
        EntityUid? cause,
        float tileBreakScale,
        int maxTileBreak,
        bool canCreateVacuum)
    {
        if (_propagatingCrossZ || totalIntensity < MinCrossZIntensity)
            return;

        if (!_zLevels.TryGetZMap(epicenter.MapId, out var zMap))
            return;

        _propagatingCrossZ = true;
        try
        {
            var openSpaceTileId = _tileDefinitionManager["OpenSpace"].TileId;

            // 1) Downward propagation to Deck(z - 1)
            if (_zLevels.TryGetMapOffset(zMap.Owner, -1, out var lowerMapUid) &&
                TryComp<MapComponent>(lowerMapUid, out var lowerMapComp))
            {
                var openDown = _zBallistic.IsWorldPosOpenDownward(epicenter.MapId, epicenter.Position);
                var mult = 0f;

                if (openDown)
                {
                    mult = OpenSpaceAttenuation;
                }
                else if (totalIntensity >= FloorBreachIntensityThreshold &&
                         _map.TryFindGridAt(epicenter.MapId, epicenter.Position, out var srcGridUid, out var srcGrid))
                {
                    // Breach solid floor tile to OpenSpace and punch attenuated blast wave down to Deck(z - 1)!
                    var tileIdx = _map.WorldToTile(srcGridUid, srcGrid, epicenter.Position);
                    _map.SetTile(srcGridUid, srcGrid, tileIdx, new Tile(openSpaceTileId));
                    mult = BreachedFloorAttenuation;
                }

                if (mult > 0f && totalIntensity * mult >= 4f)
                {
                    QueueExplosion(
                        new MapCoordinates(epicenter.Position, lowerMapComp.MapId),
                        typeId,
                        totalIntensity * mult,
                        slope,
                        maxTileIntensity * mult,
                        cause,
                        tileBreakScale,
                        maxTileBreak,
                        canCreateVacuum,
                        addLog: false);
                }
            }

            // 2) Upward propagation to Deck(z + 1)
            if (_zLevels.TryGetMapOffset(zMap.Owner, 1, out var upperMapUid) &&
                TryComp<MapComponent>(upperMapUid, out var upperMapComp))
            {
                var openUp = _zBallistic.IsWorldPosOpenDownward(upperMapComp.MapId, epicenter.Position);
                var mult = 0f;

                if (openUp)
                {
                    mult = OpenSpaceAttenuation;
                }
                else if (totalIntensity >= CeilingBreachIntensityThreshold &&
                         _map.TryFindGridAt(upperMapComp.MapId, epicenter.Position, out var upperGridUid, out var upperGrid))
                {
                    var upperTileIdx = _map.WorldToTile(upperGridUid, upperGrid, epicenter.Position);
                    _map.SetTile(upperGridUid, upperGrid, upperTileIdx, new Tile(openSpaceTileId));
                    mult = BreachedFloorAttenuation;
                }

                if (mult > 0f && totalIntensity * mult >= 4f)
                {
                    QueueExplosion(
                        new MapCoordinates(epicenter.Position, upperMapComp.MapId),
                        typeId,
                        totalIntensity * mult,
                        slope,
                        maxTileIntensity * mult,
                        cause,
                        tileBreakScale,
                        maxTileBreak,
                        canCreateVacuum,
                        addLog: false);
                }
            }
        }
        finally
        {
            _propagatingCrossZ = false;
        }
    }
}
