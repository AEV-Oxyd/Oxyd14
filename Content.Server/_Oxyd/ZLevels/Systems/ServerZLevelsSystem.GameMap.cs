using Content.Server.GameTicking;
using Content.Server.Station.Systems;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared.Maps;
using Content.Shared.Station.Components;
using Robust.Shared.EntitySerialization;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Server._Oxyd.ZLevels.Systems;

/// <summary>
/// Broadcast event raised after a <see cref="GameMapPrototype"/> with Multi-Z configuration
/// has been bound into a <see cref="ZMapNetworkComponent"/> and <see cref="MultiZGridComponent"/> assembly.
/// </summary>
[ByRefEvent]
public readonly record struct MultiZGameMapLoadedEvent(
    GameMapPrototype GameMap,
    EntityUid NetworkUid,
    EntityUid AssemblyUid,
    EntityUid MasterGridUid,
    bool IsMapInitialized);

/// <summary>
/// Broadcast event raised once a <see cref="ZMapNetworkComponent"/> and all of its sibling Z-maps
/// have completed <c>MapInitEvent</c>.
/// </summary>
[ByRefEvent]
public readonly record struct MultiZMapNetworkInitializedEvent(EntityUid NetworkUid);

public sealed partial class ServerZLevelsSystem
{
    [Dependency] private ServerStationSystem _station = default!;

    private bool _initializingSiblingZMaps;

    private void InitializeGameMap()
    {
        SubscribeLocalEvent<PostGameMapLoad>(OnPostGameMapLoad, after: [typeof(ServerStationSystem)]);
    }

    private void OnPostGameMapLoad(PostGameMapLoad ev)
    {
        if (!MapSys.TryGetMap(ev.Map, out var masterMapUid))
            return;

        // If this map was already loaded from a saved multi-Z map file, ZMapNetwork & MultiZGrid already exist.
        if (ZMapQuery.HasComp(masterMapUid.Value))
            return;

        var proto = ev.GameMap;
        var hasCompanionDecks = proto.MultiZDecks is { Count: > 0 };
        if (!hasCompanionDecks && !proto.MultiZDebugShowcase)
            return;

        if (ev.Grids.Count == 0)
            return;

        // Pick primary station grid (prefer BecomesStation / StationMember, else first loaded grid)
        var masterGrid = ev.Grids[0];
        foreach (var candidate in ev.Grids)
        {
            if (HasComp<BecomesStationComponent>(candidate) || HasComp<StationMemberComponent>(candidate))
            {
                masterGrid = candidate;
                break;
            }
        }

        var isInitialized = MapSys.IsInitialized(ev.Map);
        var masterDepth = proto.MultiZMasterDepth;

        string? masterDeckName = null;
        proto.MultiZDeckNames?.TryGetValue(masterDepth, out masterDeckName);
        masterDeckName ??= $"{proto.MapName} (Deck {masterDepth})";

        var network = CreateZNetwork();
        AddMapToNetwork(network.Owner, masterMapUid.Value, masterDepth, masterDeckName);

        var assembly = CreateMultiZGridAssembly(network.Owner, isShip: false, name: proto.MapName);
        AttachDeckGrid(assembly.Owner, masterGrid, masterDepth, makeMaster: true);

        var (masterPos, masterRot) = TransformSys.GetWorldPositionRotation(masterGrid);
        TryComp<StationMemberComponent>(masterGrid, out var stationMember);

        if (hasCompanionDecks)
        {
            var opts = new DeserializationOptions { InitializeMaps = isInitialized };
            var sortedDepths = new List<int>(proto.MultiZDecks!.Keys);
            sortedDepths.Sort();

            foreach (var depth in sortedDepths)
            {
                if (depth == masterDepth)
                    continue;

                var deckPath = proto.MultiZDecks[depth];
                string? deckName = null;
                proto.MultiZDeckNames?.TryGetValue(depth, out deckName);
                deckName ??= $"{proto.MapName} (Deck {depth})";

                var zMap = EnsureMapAtDepth(network.Owner, depth, deckName, runMapInit: isInitialized);
                var deckMapId = Comp<MapComponent>(zMap.Owner).MapId;

                if (!_mapLoader.TryLoadGrid(deckMapId, deckPath, out var loadedGrid, opts, masterPos, masterRot) ||
                    loadedGrid == null)
                {
                    Log.Error($"Failed to load Multi-Z deck {depth} '{deckPath}' for GameMap '{proto.ID}'.");
                    continue;
                }

                AttachDeckGrid(assembly.Owner, loadedGrid.Value.Owner, depth);

                if (stationMember != null)
                    _station.AddGridToStation(stationMember.Station, loadedGrid.Value.Owner);
            }
        }

        var loadedEv = new MultiZGameMapLoadedEvent(proto, network.Owner, assembly.Owner, masterGrid, isInitialized);
        RaiseLocalEvent(ref loadedEv);
    }

    [SubscribeLocalEvent]
    private void OnZMapInit(Entity<ZMapComponent> ent, ref MapInitEvent args)
    {
        if (_initializingSiblingZMaps)
            return;

        if (!ZNetworkQuery.TryComp(ent.Comp.NetworkUid, out var net))
            return;

        _initializingSiblingZMaps = true;
        try
        {
            foreach (var siblingMapUid in net.ZLevels.Values)
            {
                if (siblingMapUid == ent.Owner || TerminatingOrDeleted(siblingMapUid))
                    continue;

                if (!TryComp<MapComponent>(siblingMapUid, out var sibMapComp))
                    continue;

                if (!MapSys.IsInitialized(sibMapComp.MapId))
                    MapSys.InitializeMap(sibMapComp.MapId);
            }
            var initEv = new MultiZMapNetworkInitializedEvent(ent.Comp.NetworkUid);
            RaiseLocalEvent(ref initEv);
        }
        finally
        {
            _initializingSiblingZMaps = false;
        }
    }
}
