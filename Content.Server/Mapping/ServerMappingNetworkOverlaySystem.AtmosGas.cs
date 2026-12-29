using System.Numerics;
using Content.Server.Atmos.EntitySystems;
using Content.Shared.Atmos;
using Content.Shared.Atmos.Components;
using Content.Shared.Mapping;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Server.Mapping;

public sealed partial class ServerMappingNetworkOverlaySystem
{
    // 1. EntitySystem dependencies
    [Dependency] private AtmosphereSystem _atmosphere = default!;

    // 2. EntityQuery dependencies
    [Dependency] private EntityQuery<GridAtmosphereComponent> _gridAtmosQuery = default!;

    // 4. Constant values
    private const int GasOverlayViewHalfRange = 28;
    private const float GasOverlayMaxPressureKpa = 200f;

    // 5. Variables and fields
    private List<Entity<MapGridComponent>> _gasOverlayGrids = new();

    // 7. Methods
    private void PopulateAtmosGasTiles(MapId mapId, EntityUid viewer, MappingNetworkOverlaySnapshotEvent snapshot)
    {
        if (!_xformQuery.TryComp(viewer, out var viewerXform))
            return;

        var mapUid = _maps.GetMapOrInvalid(mapId);
        var viewerPos = _transform.GetWorldPosition(viewerXform);
        var bounds = Box2.CenteredAround(viewerPos, new Vector2(GasOverlayViewHalfRange * 2f, GasOverlayViewHalfRange * 2f));

        _gasOverlayGrids.Clear();
        _maps.FindGridsIntersecting(mapId, bounds, ref _gasOverlayGrids);

        foreach (var grid in _gasOverlayGrids)
        {
            _gridAtmosQuery.TryComp(grid.Owner, out var gridAtmos);
            var gridNet = GetNetEntity(grid.Owner);

            foreach (var tileRef in _maps.GetTilesIntersecting(grid.Owner, grid.Comp, bounds, ignoreEmpty: true))
            {
                var tileIdx = tileRef.GridIndices;
                var worldCenter = _maps.GridTileToWorldPos(grid.Owner, grid.Comp, tileIdx);

                GasMixture? air = null;
                if (gridAtmos != null)
                {
                    air = _atmosphere.GetTileMixture(
                        (grid.Owner, gridAtmos, null),
                        mapUid.IsValid() ? mapUid : null,
                        tileIdx,
                        excite: false);
                }

                if (air == null || air.TotalMoles <= Atmospherics.GasMinMoles)
                {
                    snapshot.GasTiles.Add(new MappingGasTileData
                    {
                        GridEntity = gridNet,
                        TileIndices = tileIdx,
                        WorldCenter = worldCenter,
                        Color = Color.FromHex("#1A103888"),
                        PressureKpa = 0f,
                        TemperatureK = air?.Temperature ?? Atmospherics.TCMB,
                        TotalMoles = 0f,
                        Moles = null,
                        IsVacuum = true,
                    });
                    continue;
                }

                var totalMoles = air.TotalMoles;
                var pressure = air.Pressure;
                var tint = ComputeGasMixtureColor(air, pressure);
                var molesCopy = new float[Atmospherics.TotalNumberOfGases];
                for (var g = 0; g < Atmospherics.TotalNumberOfGases; g++)
                    molesCopy[g] = air.GetMoles(g);

                snapshot.GasTiles.Add(new MappingGasTileData
                {
                    GridEntity = gridNet,
                    TileIndices = tileIdx,
                    WorldCenter = worldCenter,
                    Color = tint,
                    PressureKpa = pressure,
                    TemperatureK = air.Temperature,
                    TotalMoles = totalMoles,
                    Moles = molesCopy,
                    IsVacuum = false,
                });
            }
        }
    }

    private static Color ComputeGasMixtureColor(GasMixture air, float pressureKpa)
    {
        var r = 0f;
        var g = 0f;
        var b = 0f;
        var weightSum = 0f;

        for (var i = 0; i < Atmospherics.TotalNumberOfGases; i++)
        {
            var moles = air.GetMoles(i);
            if (moles <= Atmospherics.GasMinMoles)
                continue;

            var gasColor = GetGasDisplayColor((Gas) i);
            r += gasColor.R * moles;
            g += gasColor.G * moles;
            b += gasColor.B * moles;
            weightSum += moles;
        }

        if (weightSum <= 0f)
            return Color.FromHex("#1A103888");

        var alpha = Math.Clamp(0.22f + (pressureKpa / GasOverlayMaxPressureKpa) * 0.42f, 0.22f, 0.64f);
        return new Color(r / weightSum, g / weightSum, b / weightSum, alpha);
    }

    private static Color GetGasDisplayColor(Gas gas)
    {
        return gas switch
        {
            Gas.Oxygen => Color.FromHex("#4FC3F7"),
            Gas.Nitrogen => Color.FromHex("#66BB6A"),
            Gas.CarbonDioxide => Color.FromHex("#90A4AE"),
            Gas.Plasma => Color.FromHex("#E040FB"),
            Gas.Tritium => Color.FromHex("#76FF03"),
            Gas.WaterVapor => Color.FromHex("#80DEEA"),
            Gas.Ammonia => Color.FromHex("#AED581"),
            Gas.NitrousOxide => Color.FromHex("#FF8A80"),
            Gas.Frezon => Color.FromHex("#18FFFF"),
            _ => Color.FromHex("#CFD8DC"),
        };
    }

    [SubscribeNetworkEvent]
    private void OnSetTileGas(MappingSetTileGasEvent ev, EntitySessionEventArgs args)
    {
        var session = args.SenderSession;
        if (!IsAuthorized(session))
            return;

        if (ev.Tiles == null || ev.Tiles.Count == 0)
        {
            RaiseNetworkEvent(new MappingSetTileGasResultEvent(false, 0, "No tiles selected."), session);
            return;
        }

        if (ev.Moles == null || ev.Moles.Length == 0)
        {
            RaiseNetworkEvent(new MappingSetTileGasResultEvent(false, 0, "No gas mixture specified."), session);
            return;
        }

        var temp = float.IsFinite(ev.TemperatureK)
            ? Math.Clamp(ev.TemperatureK, Atmospherics.TCMB, 10000f)
            : Atmospherics.T20C;

        var updatedTiles = 0;
        var seenTiles = new HashSet<(EntityUid, Vector2i)>();

        for (var i = 0; i < ev.Tiles.Count; i++)
        {
            var target = ev.Tiles[i];
            if (!TryGetEntity(target.GridEntity, out var gridUidNullable) || TerminatingOrDeleted(gridUidNullable.Value))
                continue;

            var gridUid = gridUidNullable.Value;
            if (!seenTiles.Add((gridUid, target.TileIndices)))
                continue;

            if (_atmosphere.SetMappingTileGas(gridUid, target.TileIndices, temp, ev.Moles, ev.Replace))
                updatedTiles++;
        }

        if (updatedTiles == 0)
        {
            RaiseNetworkEvent(new MappingSetTileGasResultEvent(false, 0, "No editable atmos tiles found in selection."), session);
            return;
        }

        if (_subscriptions.TryGetValue(session, out var flags) && flags != MappingNetworkOverlayFlags.None)
            SendSnapshot(session, flags);

        var msg = updatedTiles == 1 ? "Updated gas mixture on 1 tile." : $"Updated gas mixture on {updatedTiles} tiles.";
        RaiseNetworkEvent(new MappingSetTileGasResultEvent(true, updatedTiles, msg), session);
    }
}
