using System.Globalization;
using Content.Server.Atmos.Components;
using Content.Server.Decals;
using Content.Shared.Atmos;
using Content.Shared.Atmos.Components;
using Content.Shared.Atmos.Reactions;
using Content.Shared.Database;
using Robust.Shared.Audio;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;

namespace Content.Server.Atmos.EntitySystems;

public sealed partial class AtmosphereSystem
{
    /*
     Handles Hotspots, which are gas-based tile fires that slowly grow and spread
     to adjacent tiles if conditions are met.

     You can think of a hotspot as a small flame on a tile that
     grows by consuming a fuel and oxidizer from the tile's air,
     with a certain volume and temperature.

     This volume grows bigger and bigger as the fire continues,
     until it effectively engulfs the entire tile, at which point
     it starts spreading to adjacent tiles by radiating heat.
     */

    /// <summary>
    /// Collection of hotspot sounds to play.
    /// </summary>
    private static readonly ProtoId<SoundCollectionPrototype> DefaultHotspotSounds = "AtmosHotspot";

    [Dependency] private DecalSystem _decalSystem = default!;
    [Dependency] private IRobustRandom _random = default!;

    /// <summary>
    /// Number of cycles the hotspot system must process before it can play another sound
    /// on a hotspot.
    /// </summary>
    private const int HotspotSoundCooldownCycles = 200;

    /// <summary>
    /// Cooldown counter for hotspot sounds.
    /// </summary>
    private int _hotspotSoundCooldown = 0;

    [ViewVariables(VVAccess.ReadWrite)]
    public SoundSpecifier? HotspotSound = new SoundCollectionSpecifier(DefaultHotspotSounds);

    /// <summary>
    /// Processes a hotspot on a <see cref="TileAtmosphere"/>.
    /// </summary>
    /// <param name="ent">The grid entity that belongs to the tile to process.</param>
    /// <param name="tile">The <see cref="TileAtmosphere"/> to process.</param>
    private void ProcessHotspot(
        Entity<GridAtmosphereComponent, GasTileOverlayComponent, MapGridComponent, TransformComponent> ent,
        TileAtmosphere tile)
    {
        var gridAtmosphere = ent.Comp1;

        // Hotspots that have fizzled out are assigned a new Hotspot struct
        // with Valid set to false, so we can just check that here in
        // one central place instead of manually removing it everywhere.
        if (!tile.Hotspot.Valid)
        {
            gridAtmosphere.HotspotTiles.Remove(tile);
            return;
        }

        AddActiveTile(gridAtmosphere, tile);

        // Prevent the hotspot from processing on the same cycle it was created (???)
        // TODO ATMOS: Is this even necessary anymore? The queue is kept per processing stage
        // and is not updated until tne next cycle, so the condition of a hotspot being created
        // and processed in the same cycle is impossible.
        if (!tile.Hotspot.SkippedFirstProcess)
        {
            tile.Hotspot.SkippedFirstProcess = true;
            return;
        }

        if (tile.ExcitedGroup != null)
            ExcitedGroupResetCooldowns(tile.ExcitedGroup);

        if (tile.Hotspot.Temperature < Atmospherics.FireMinimumTemperatureToExist ||
            tile.Hotspot.Volume <= 1f ||
            tile.Air == null ||
            !IsMixtureIgnitable(tile.Air))
        {
            tile.Hotspot = new Hotspot();
            InvalidateVisuals(ent, tile);
            return;
        }

        PerformHotspotExposure(tile);

        // This tile has now turned into a full-blown tile-fire.
        // Start applying fire effects and spreading to adjacent tiles.
        var prevState = tile.Hotspot.State;
        if (tile.Hotspot.Bypassing)
        {
            tile.Hotspot.State = 3;

            var gridUid = tile.GridIndex;
            var tilePos = tile.GridIndices;

            // Get the existing decals on the tile
            var tileDecals = _decalSystem.GetDecalsInRange(gridUid, tilePos);

            // Count the burnt decals on the tile
            var tileBurntDecals = 0;

            foreach (var set in tileDecals)
            {
                if (Array.IndexOf(_burntDecals, set.Decal.Id) == -1)
                    continue;

                tileBurntDecals++;

                if (tileBurntDecals > 4)
                    break;
            }

            // Add a random burned decal to the tile only if there are less than 4 of them
            if (tileBurntDecals < 4)
            {
                _decalSystem.TryAddDecal(_burntDecals[_random.Next(_burntDecals.Length)],
                    new EntityCoordinates(gridUid, tilePos),
                    out _,
                    cleanable: true);
            }

            if (tile.Air.Temperature > Atmospherics.FireMinimumTemperatureToSpread)
            {
                var radiatedTemperature = tile.Air.Temperature * Atmospherics.FireSpreadRadiosityScale;
                for (var dirIdx = 0; dirIdx < tile.AdjacentTiles.Length; dirIdx++)
                {
                    var otherTile = tile.AdjacentTiles[dirIdx];
                    if (otherTile == null || otherTile.MapAtmosphere)
                        continue;

                    // Hot gases and flames rise readily upward through open shafts/stairwells (index 4 = Up).
                    var spreadTemp = dirIdx == 4
                        ? MathF.Max(tile.Air.Temperature, tile.Hotspot.Temperature)
                        : radiatedTemperature;

                    if (!otherTile.Hotspot.Valid)
                    {
                        HotspotExpose(gridAtmosphere, otherTile, spreadTemp, Atmospherics.CellVolume / 4);
                    }
                    else if (dirIdx == 4)
                    {
                        HotspotExpose(gridAtmosphere, otherTile, spreadTemp, Atmospherics.CellVolume / 4, soh: true);
                    }
                }

                SpreadFireCrossZ(gridAtmosphere, tile, MathF.Max(tile.Air.Temperature, tile.Hotspot.Temperature), radiatedTemperature);
            }
        }
        else
        {
            // Little baby fire. Set the sprite state based on the current size of the fire.
            tile.Hotspot.State = (byte)(tile.Hotspot.Volume > Atmospherics.CellVolume * 0.4f ? 2 : 1);

            // Growing fires radiate heat upward into the deck directly above through open tiles.
            if (tile.Hotspot.State >= 2 && tile.Hotspot.Temperature > Atmospherics.FireMinimumTemperatureToSpread)
            {
                var upwardTemp = tile.Hotspot.Temperature * Atmospherics.FireSpreadRadiosityScale;
                if (tile.AdjacentTiles[4] is { MapAtmosphere: false } upTile && !upTile.Hotspot.Valid)
                {
                    HotspotExpose(gridAtmosphere, upTile, upwardTemp, Atmospherics.CellVolume / 4);
                }
                else
                {
                    TrySpreadFireCrossZDirection(tile, +1, upwardTemp);
                }
            }
        }

        if (tile.Hotspot.State != prevState)
            InvalidateVisuals(ent, tile);

        if (tile.Hotspot.Temperature > tile.MaxFireTemperatureSustained)
            tile.MaxFireTemperatureSustained = tile.Hotspot.Temperature;

        if (_hotspotSoundCooldown++ == 0 && HotspotSound != null)
        {
            var coordinates = _mapSystem.ToCenterCoordinates(tile.GridIndex, tile.GridIndices);

            // A few details on the audio parameters for fire.
            // The greater the fire state, the lesser the pitch variation.
            // The greater the fire state, the greater the volume.
            _audio.PlayPvs(HotspotSound,
                coordinates,
                HotspotSound.Params.WithVariation(0.15f / tile.Hotspot.State)
                    .WithVolume(-5f + 5f * tile.Hotspot.State));
        }

        if (_hotspotSoundCooldown > HotspotSoundCooldownCycles)
            _hotspotSoundCooldown = 0;

        // TODO ATMOS Maybe destroy location here?
    }

    /// <summary>
    /// Exposes a tile to a hotspot of given temperature and volume, igniting it if conditions are met.
    /// </summary>
    /// <param name="gridAtmosphere">The <see cref="GridAtmosphereComponent"/> of the grid the tile is on.</param>
    /// <param name="tile">The <see cref="TileAtmosphere"/> to expose.</param>
    /// <param name="exposedTemperature">The temperature of the hotspot to expose.
    /// You can think of this as exposing a temperature of a flame.</param>
    /// <param name="exposedVolume">The volume of the hotspot to expose.
    /// You can think of this as how big the flame is initially.
    /// Bigger flames will ramp a fire faster.</param>
    /// <param name="soh">Whether to "boost" a fire that's currently on the tile already.
    /// Does nothing if the tile isn't already a hotspot.
    /// This clamps the temperature and volume of the hotspot to the maximum
    /// of the provided parameters and whatever's on the tile.</param>
    /// <param name="sparkSourceUid">Entity that started the exposure for admin logging.</param>
    private void HotspotExpose(GridAtmosphereComponent gridAtmosphere,
        TileAtmosphere tile,
        float exposedTemperature,
        float exposedVolume,
        bool soh = false,
        EntityUid? sparkSourceUid = null)
    {
        if (tile.Air == null || tile.MapAtmosphere || tile.Air.Immutable)
            return;

        if (!IsMixtureOxidizer(tile.Air))
            return;

        var isFlammable = IsMixtureFuel(tile.Air);

        if (tile.Hotspot.Valid)
        {
            if (soh)
            {
                if (isFlammable)
                {
                    tile.Hotspot.Temperature = MathF.Max(tile.Hotspot.Temperature, exposedTemperature);
                    tile.Hotspot.Volume = MathF.Max(tile.Hotspot.Volume, exposedVolume);
                }
            }

            return;
        }

        if (exposedTemperature > Atmospherics.PlasmaMinimumBurnTemperature && isFlammable)
        {
            if (sparkSourceUid.HasValue)
            {
                _adminLog.Add(LogType.Flammable,
                    LogImpact.High,
                    $"Heat/spark of {ToPrettyString(sparkSourceUid.Value)} caused atmos ignition of gas: " +
                    $"{tile.Air.ToPrettyString()}");
            }

            tile.Hotspot = new Hotspot
            {
                Volume = exposedVolume * 25f,
                Temperature = exposedTemperature,
                SkippedFirstProcess = tile.CurrentCycle > gridAtmosphere.UpdateCounter,
                Valid = true,
                State = 1
            };

            AddActiveTile(gridAtmosphere, tile);
            gridAtmosphere.HotspotTiles.Add(tile);
            InvalidateVisuals(tile.GridIndex, tile.GridIndices);
        }
    }

    /// <summary>
    /// Handles cross-Z vertical fire effects:
    /// 1) Rising flames through open tiles directly above heat/ignite entities standing over the opening.
    /// 2) Standalone (non-MultiZGrid) stacked Z-map grids that do not share <see cref="TileAtmosphere.AdjacentTiles"/>
    ///    links still spread fire vertically across aligned open floors.
    /// </summary>
    private void SpreadFireCrossZ(
        GridAtmosphereComponent gridAtmosphere,
        TileAtmosphere tile,
        float upwardTemperature,
        float downwardTemperature)
    {
        // Upward rising flame column into Deck(z + 1)
        if (tile.AdjacentTiles[4] is { MapAtmosphere: false } upAdj)
        {
            ExposeRisingFlamesAbove(tile, upAdj.GridIndex, upAdj.GridIndices, upwardTemperature);
        }
        else
        {
            if (TrySpreadFireCrossZDirection(tile, +1, upwardTemperature, out var aboveGrid, out var aboveIdx))
                ExposeRisingFlamesAbove(tile, aboveGrid, aboveIdx, upwardTemperature);
        }

        // Downward embers/radiation into Deck(z - 1) for standalone stacked grids
        if (tile.AdjacentTiles[5] is not { MapAtmosphere: false })
            TrySpreadFireCrossZDirection(tile, -1, downwardTemperature);
    }

    private void ExposeRisingFlamesAbove(TileAtmosphere sourceTile, EntityUid aboveGridUid, Vector2i aboveIdx, float upwardTemperature)
    {
        var risingTemp = upwardTemperature * Atmospherics.FireSpreadRadiosityScale;
        if (risingTemp <= Atmospherics.FireMinimumTemperatureToExist)
            return;

        var risingFireEvent = new TileFireEvent(risingTemp, sourceTile.Hotspot.Volume * 0.75f);
        _entSet.Clear();
        _lookup.GetLocalEntitiesIntersecting(aboveGridUid, aboveIdx, _entSet, 0f);

        foreach (var entity in _entSet)
        {
            RaiseLocalEvent(entity, ref risingFireEvent);
        }
    }

    private bool TrySpreadFireCrossZDirection(TileAtmosphere tile, int deltaZ, float exposedTemperature)
    {
        return TrySpreadFireCrossZDirection(tile, deltaZ, exposedTemperature, out _, out _);
    }

    private bool TrySpreadFireCrossZDirection(
        TileAtmosphere tile,
        int deltaZ,
        float exposedTemperature,
        out EntityUid targetGridUid,
        out Vector2i targetIdx)
    {
        targetGridUid = EntityUid.Invalid;
        targetIdx = default;

        if (deltaZ == 0 || !_mapGridQuery.TryComp(tile.GridIndex, out var srcGrid))
            return false;

        // Check vertical airflow isn't blocked on the source tile
        var srcDir = deltaZ > 0 ? AtmosDirection.Up : AtmosDirection.Down;
        if (tile.AirtightData.BlockedDirections.IsFlagSet(srcDir))
            return false;

        // Downward requires our own floor to be non-airtight
        if (deltaZ < 0 &&
            _map.TryGetTile(srcGrid, tile.GridIndices, out var srcTile) &&
            _turf.IsTileAirtightFloor(srcTile))
        {
            return false;
        }

        if (!_zLevels.TryResolveAlignedTile(tile.GridIndex, tile.GridIndices, deltaZ, out targetGridUid, out var targetGrid, out targetIdx))
            return false;

        // Upward requires the upper deck's floor at targetIdx to be non-airtight
        if (deltaZ > 0 &&
            _map.TryGetTile(targetGrid, targetIdx, out var targetGTile) &&
            _turf.IsTileAirtightFloor(targetGTile))
        {
            return false;
        }

        if (!_gridAtmosQuery.TryComp(targetGridUid, out var targetAtmos) ||
            !targetAtmos.Tiles.TryGetValue(targetIdx, out var targetTile) ||
            targetTile.MapAtmosphere)
        {
            return false;
        }

        var oppDir = deltaZ > 0 ? AtmosDirection.Down : AtmosDirection.Up;
        if (targetTile.AirtightData.BlockedDirections.IsFlagSet(oppDir))
            return false;

        if (!targetTile.Hotspot.Valid)
        {
            HotspotExpose(ResolveSchedulerAtmosphere(targetAtmos), targetTile, exposedTemperature, Atmospherics.CellVolume / 4);
        }

        return true;
    }

    /// <summary>
    /// Performs hotspot exposure processing on a <see cref="TileAtmosphere"/>.
    /// </summary>
    /// <param name="tile">The <see cref="TileAtmosphere"/> to process.</param>
    private void PerformHotspotExposure(TileAtmosphere tile)
    {
        if (tile.Air == null || !tile.Hotspot.Valid)
            return;

        // Determine if the tile has become a full-blown fire if the volume of the fire has effectively reached
        // the volume of the tile's air.
        tile.Hotspot.Bypassing = tile.Hotspot.SkippedFirstProcess && tile.Hotspot.Volume > tile.Air.Volume * 0.95f;

        // If the tile is effectively a full fire, use the tile's air for reactions, don't bother partitioning.
        if (tile.Hotspot.Bypassing)
        {
            tile.Hotspot.Volume = tile.Air.ReactionResults[(byte)GasReaction.Fire] * Atmospherics.FireGrowthRate;
            tile.Hotspot.Temperature = tile.Air.Temperature;
        }
        // Otherwise, pull out a fraction of the tile's air (the current hotspot volume) to perform reactions on.
        else
        {
            var affected = tile.Air.RemoveVolume(tile.Hotspot.Volume);
            affected.Temperature = tile.Hotspot.Temperature;
            React(affected, tile);
            tile.Hotspot.Temperature = affected.Temperature;
            // Scale the fire based on the type of reaction that occured.
            tile.Hotspot.Volume = affected.ReactionResults[(byte)GasReaction.Fire] * Atmospherics.FireGrowthRate;
            Merge(tile.Air, affected);
        }

        var fireEvent = new TileFireEvent(tile.Hotspot.Temperature, tile.Hotspot.Volume);
        _entSet.Clear();
        _lookup.GetLocalEntitiesIntersecting(tile.GridIndex, tile.GridIndices, _entSet, 0f);

        foreach (var entity in _entSet)
        {
            RaiseLocalEvent(entity, ref fireEvent);
        }
    }
}
