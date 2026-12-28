using System.Numerics;
using Content.Server.Atmos.EntitySystems;
using Content.Server.Gravity;
using Content.Server.Power.EntitySystems;
using Content.Server.Station.Systems;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Ladders;
using Content.Shared._Oxyd.ZLevels.Stairs;
using Content.Shared.Atmos;
using Content.Shared.Conveyor;
using Content.Shared.Doors.Components;
using Content.Shared.Gravity;
using Content.Shared.Maps;
using Content.Shared.Station.Components;
using Robust.Server.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.ZLevels.Systems;

/// <summary>
/// Builds the aligned 4-deck Multi-Z proof-of-functionality showcase complex (Deck -1, Deck 0, Deck +1, and Deck +2 Roof)
/// inside the Dev debug map's South Test Hall (<c>X=23..43, Y=0..14</c>, immediately south of Captain/Latejoin spawn).
/// Uses zero explicit roof components — every roof is a real airtight floor tile on the deck directly above:
/// <list type="bullet">
///   <item>Deck +1 stamps real plating roof tiles above the rest of <c>dev_map.yml</c> (keeping Spawn &amp; all main rooms pressurized)</item>
///   <item>Deck +2 places real plating roof tiles over Deck +1's pressurized Central Atrium &amp; East Server Room while leaving Deck +1's West Wing completely empty above (exposed to space)</item>
///   <item>2-deck vertical space exposure (Deck +1 open-sky skylight venting a Deck 0 chamber while Deck -1 below stays sealed)</item>
///   <item>Continuous stairs (<c>ZStairLower</c>/<c>ZStairUpper</c>) and 3/4-deck ladders (<c>ZLadder</c>) including exterior roof access to Deck +2</item>
///   <item>Stacked blackening filters &amp; visibility-filtered PVS (open atrium + 2-layer glass deck vs. sealed indoor wing)</item>
///   <item>3D ballistics tactical cover range overlooking Deck 0 from Deck +1</item>
///   <item>Vertical power, gas pipes, cuttable fiber optic backbone, 3-deck disposals, vertical conveyors, and multi-Z ship weapons UI</item>
/// </list>
/// </summary>
public sealed partial class ServerMultiZDebugMapSystem : EntitySystem
{
    [Dependency] private ServerZLevelsSystem _zLevels = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private TurfSystem _turf = default!;
    [Dependency] private AtmosphereSystem _atmos = default!;
    [Dependency] private GravitySystem _gravity = default!;
    [Dependency] private ServerStationSystem _station = default!;
    [Dependency] private MetaDataSystem _meta = default!;
    [Dependency] private PowerReceiverSystem _powerReceiver = default!;
    [Dependency] private SharedZStairSystem _stairs = default!;
    [Dependency] private SharedZLadderSystem _ladders = default!;
    [Dependency] private ITileDefinitionManager _tileDefs = default!;

    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<ZStairComponent> _stairQuery;
    private EntityQuery<ZLadderComponent> _ladderQuery;

    // Footprint matching Dev map's empty South Test Hall (directly south of SpawnPointCaptain at 33.5, 18.5).
    public const int MinX = 23;
    public const int MaxX = 43;
    public const int MinY = 0;
    public const int MaxY = 14;

    private const int WestDividerX = 28;
    private const int WestMidWallY = 7;
    private const int EastDividerX = 39;

    // Pending assemblies whose maps were not yet initialized at PostGameMapLoad time (keyed by NetworkUid).
    private readonly Dictionary<EntityUid, EntityUid> _pendingFinalizeByNetwork = new();

    public override void Initialize()
    {
        base.Initialize();

        _gridQuery = GetEntityQuery<MapGridComponent>();
        _stairQuery = GetEntityQuery<ZStairComponent>();
        _ladderQuery = GetEntityQuery<ZLadderComponent>();
    }

    [SubscribeLocalEvent]
    private void OnMultiZGameMapLoaded(ref MultiZGameMapLoadedEvent args)
    {
        if (!args.GameMap.MultiZDebugShowcase)
            return;

        if (!_gridQuery.TryComp(args.MasterGridUid, out var grid0))
            return;

        var (masterPos, masterRot) = _transform.GetWorldPositionRotation(args.MasterGridUid);
        TryComp<StationMemberComponent>(args.MasterGridUid, out var stationMember);

        // Create aligned Deck -1 (Lower Sublevel), Deck +1 (Upper Atrium), and Deck +2 (Exterior Roof over pressurized Deck +1 rooms)
        string? lowerName = null;
        string? upperName = null;
        string? roofName = null;
        args.GameMap.MultiZDeckNames?.TryGetValue(-1, out lowerName);
        args.GameMap.MultiZDeckNames?.TryGetValue(1, out upperName);
        args.GameMap.MultiZDeckNames?.TryGetValue(2, out roofName);

        var mapNeg1 = _zLevels.EnsureMapAtDepth(args.NetworkUid, -1, lowerName ?? "Sublevel (Deck -1)", runMapInit: args.IsMapInitialized);
        var mapPos1 = _zLevels.EnsureMapAtDepth(args.NetworkUid, 1, upperName ?? "Upper Deck (Deck +1)", runMapInit: args.IsMapInitialized);
        var mapPos2 = _zLevels.EnsureMapAtDepth(args.NetworkUid, 2, roofName ?? "Roof Deck (Deck +2)", runMapInit: args.IsMapInitialized);

        var gridNeg1 = _map.CreateGridEntity(Comp<MapComponent>(mapNeg1.Owner).MapId);
        var gridPos1 = _map.CreateGridEntity(Comp<MapComponent>(mapPos1.Owner).MapId);
        var gridPos2 = _map.CreateGridEntity(Comp<MapComponent>(mapPos2.Owner).MapId);

        _meta.SetEntityName(gridNeg1.Owner, lowerName ?? "Dev Sublevel (Deck -1)");
        _meta.SetEntityName(gridPos1.Owner, upperName ?? "Dev Upper Deck (Deck +1)");
        _meta.SetEntityName(gridPos2.Owner, roofName ?? "Dev Roof Deck (Deck +2)");

        _transform.SetWorldPositionRotation(gridNeg1.Owner, masterPos, masterRot);
        _transform.SetWorldPositionRotation(gridPos1.Owner, masterPos, masterRot);
        _transform.SetWorldPositionRotation(gridPos2.Owner, masterPos, masterRot);

        EnsureComp<GravityComponent>(gridNeg1.Owner);
        EnsureComp<GravityComponent>(gridPos1.Owner);
        EnsureComp<GravityComponent>(gridPos2.Owner);

        // Build all 4 aligned decks (roofs are strictly physical airtight floor tiles on the level above)
        BuildDeckLower(gridNeg1.Owner, gridNeg1.Comp);
        BuildDeckMain(args.MasterGridUid, grid0);
        BuildDeckUpper(gridPos1.Owner, gridPos1.Comp, args.MasterGridUid, grid0);
        BuildDeckRoof(gridPos2.Owner, gridPos2.Comp);

        // Attach companion decks into the station MultiZGrid assembly (triggers atmos/stair/ladder auto-linking)
        _zLevels.AttachDeckGrid(args.AssemblyUid, gridNeg1.Owner, -1);
        _zLevels.AttachDeckGrid(args.AssemblyUid, gridPos1.Owner, 1);
        _zLevels.AttachDeckGrid(args.AssemblyUid, gridPos2.Owner, 2);

        if (stationMember != null)
        {
            _station.AddGridToStation(stationMember.Station, gridNeg1.Owner);
            _station.AddGridToStation(stationMember.Station, gridPos1.Owner);
            _station.AddGridToStation(stationMember.Station, gridPos2.Owner);
        }

        // Re-run stair & ladder auto-link after all 4 decks are attached
        RelinkAllStairsAndLadders(gridNeg1.Owner, args.MasterGridUid, gridPos1.Owner, gridPos2.Owner);

        if (args.IsMapInitialized)
        {
            FinalizeAtmosphereAndGravity(args.AssemblyUid);
        }
        else
        {
            _pendingFinalizeByNetwork[args.NetworkUid] = args.AssemblyUid;
        }
    }

    [SubscribeLocalEvent]
    private void OnMultiZNetworkInitialized(ref MultiZMapNetworkInitializedEvent args)
    {
        if (!_pendingFinalizeByNetwork.Remove(args.NetworkUid, out var assemblyUid))
            return;

        FinalizeAtmosphereAndGravity(assemblyUid);
    }

    // =========================================================================
    // DECK -1: LOWER SUBLEVEL (Pressurized Basement + Open-Floor Space Pit)
    // =========================================================================
    private void BuildDeckLower(EntityUid gridUid, MapGridComponent grid)
    {
        var floorSteel = _tileDefs["FloorSteel"].TileId;
        var floorDark = _tileDefs["FloorDark"].TileId;
        var openSpace = _tileDefs["OpenSpace"].TileId;

        // 1) Base tiles
        for (var x = MinX; x <= MaxX; x++)
        {
            for (var y = MinY; y <= MaxY; y++)
            {
                var tileId = IsLowerOpenPit(x, y)
                    ? openSpace
                    : (x >= 29 && x <= 38 && y >= 1 && y <= 13 ? floorSteel : floorDark);
                _map.SetTile(gridUid, grid, new Vector2i(x, y), new Tile(tileId));
            }
        }

        // 2) Perimeter walls
        BuildPerimeterWalls(gridUid, skipNorthDoor: false, skipEastDoor: false);

        // 3) Interior partition walls + labeled airlocks
        BuildWestAndEastPartitions(
            gridUid,
            nwDoorProto: "AirlockExternal",
            nwDoorName: "airlock (Deck -1: OPEN-FLOOR SPACE PIT - VACUUM)",
            swDoorProto: "AirlockGlass",
            swDoorName: "airlock (Deck -1: Pressurized Sub-Vault)",
            eastDoorName: "airlock (Deck -1: Engineering & Power)");

        // 4) Railings around NW Open-Floor Void Pit (25..26, 9..11)
        SpawnPitRailings(gridUid, 25, 26, 9, 11, leaveSouthGapX: null);

        // 5) Stacked stairs UP to Deck 0:
        //    - 1x wide at (37, 10) ascending North (0 deg)
        //    - 2x wide at (30..31, 2) ascending North (0 deg)
        SpawnOnTile(gridUid, "ZStairLower", 37, 10, Angle.Zero, "stairs up (to Deck 0)");
        SpawnOnTile(gridUid, "ZStairLower", 30, 2, Angle.Zero, "2x wide stairs up (to Deck 0)");
        SpawnOnTile(gridUid, "ZStairLower", 31, 2, Angle.Zero, "2x wide stairs up (to Deck 0)");

        // 6) 3-Deck Ladders at (32, 12) and East Wing (41, 12)
        SpawnOnTile(gridUid, "ZLadder", 32, 12, Angle.Zero, "central ladder (Deck -1 -> Deck 0)");
        SpawnOnTile(gridUid, "ZLadder", 41, 12, Angle.Zero, "east ladder (Deck -1 -> Deck 0)");

        // 7) Bright observation props directly under the stacked glass floor at (33..35, 2..3)
        SpawnOnTile(gridUid, "OxygenCanister", 33, 2);
        SpawnOnTile(gridUid, "CrateGenericSteel", 34, 2);
        SpawnOnTile(gridUid, "Table", 35, 2);
        SpawnPoweredLight(gridUid, 34, 4);
        SpawnPoweredLight(gridUid, 31, 11);
        SpawnPoweredLight(gridUid, 26, 4);
        SpawnPoweredLight(gridUid, 24, 12);
        SpawnPoweredLight(gridUid, 41, 10);
        SpawnPoweredLight(gridUid, 41, 4);

        // 8) Multi-Z Utility Risers at X=38 & Engineering Power/Network
        SpawnOnTile(gridUid, "CableHVVertical", 38, 2);
        SpawnOnTile(gridUid, "CableLVVertical", 38, 2);
        SpawnOnTile(gridUid, "CableHV", 39, 2);
        SpawnOnTile(gridUid, "CableHV", 40, 2);
        SpawnOnTile(gridUid, "CableHV", 41, 2);
        SpawnOnTile(gridUid, "GeneratorRTG", 41, 2);
        SpawnOnTile(gridUid, "APCHyperCapacity", 40, 13);
        SpawnOnTile(gridUid, "CableApcExtension", 40, 13);
        SpawnOnTile(gridUid, "CableApcExtension", 39, 13);
        SpawnOnTile(gridUid, "CableApcExtension", 38, 13);

        SpawnOnTile(gridUid, "GasPipeVertical", 38, 3);
        SpawnOnTile(gridUid, "NetworkFiberRiser", 38, 4);
        var routerNeg1 = SpawnOnTile(gridUid, "OxydStationNetworkRouter", 41, 8);
        _powerReceiver.SetNeedsPower(routerNeg1, false);
        _transform.AnchorEntity(routerNeg1);

        // 3-Deck Disposal exit on Deck -1
        SpawnOnTile(gridUid, "DisposalChuteUp", 38, 6);
        SpawnOnTile(gridUid, "DisposalPipe", 38, 5);

        // Hardsuit locker in basement
        SpawnOnTile(gridUid, "LockerAtmosphericsFilledHardsuit", 40, 11);
    }

    // =========================================================================
    // DECK 0: MAIN DEBUG LEVEL (Integrated into dev_map.yml South Test Hall)
    // =========================================================================
    private void BuildDeckMain(EntityUid gridUid, MapGridComponent grid)
    {
        var floorSteel = _tileDefs["FloorSteel"].TileId;
        var floorGlass = _tileDefs["FloorGlass"].TileId;
        var openSpace = _tileDefs["OpenSpace"].TileId;
        var stairwellOpen = _tileDefs["StairwellOpen"].TileId;

        // 1) Replace locked Chapel entry door at (34, 14) with an unlocked glass airlock right south of Spawn!
        ClearEntitiesOnTile(gridUid, grid, new Vector2i(34, 14), removeAirlocks: true, removeLights: false);
        SpawnOnTile(gridUid, "AirlockGlass", 34, 14, Angle.Zero, "airlock (Multi-Z Test Complex)");

        // 2) Set showcase floor tiles inside the South Test Hall (leaving perimeter walls at X=23,43 & Y=0,14 intact)
        for (var x = MinX + 1; x <= MaxX - 1; x++)
        {
            for (var y = MinY + 1; y <= MaxY - 1; y++)
            {
                if (IsMainOpenPit(x, y) || IsMainRiserOpenTile(x, y))
                {
                    ClearEntitiesOnTile(gridUid, grid, new Vector2i(x, y), removeAirlocks: false, removeLights: true);
                    _map.SetTile(gridUid, grid, new Vector2i(x, y), new Tile(openSpace));
                }
                else if (IsMainStairwellOpenTile(x, y))
                {
                    ClearEntitiesOnTile(gridUid, grid, new Vector2i(x, y), removeAirlocks: false, removeLights: true);
                    _map.SetTile(gridUid, grid, new Vector2i(x, y), new Tile(stairwellOpen));
                }
                else if (IsGlassWindowTile(x, y))
                {
                    _map.SetTile(gridUid, grid, new Vector2i(x, y), new Tile(floorGlass));
                }
                else
                {
                    _map.SetTile(gridUid, grid, new Vector2i(x, y), new Tile(floorSteel));
                }
            }
        }

        // 3) Clear any conflicting lights along our new interior partition wall lines before spawning walls
        for (var y = MinY + 1; y <= MaxY - 1; y++)
        {
            ClearEntitiesOnTile(gridUid, grid, new Vector2i(WestDividerX, y), removeAirlocks: false, removeLights: true);
            ClearEntitiesOnTile(gridUid, grid, new Vector2i(EastDividerX, y), removeAirlocks: false, removeLights: true);
        }

        for (var x = MinX + 1; x < WestDividerX; x++)
        {
            ClearEntitiesOnTile(gridUid, grid, new Vector2i(x, WestMidWallY), removeAirlocks: false, removeLights: true);
        }

        // 4) Interior partition walls + labeled airlocks
        BuildWestAndEastPartitions(
            gridUid,
            nwDoorProto: "AirlockExternal",
            nwDoorName: "airlock (Deck 0: 3-DECK OPEN-FLOOR SPACE SHAFT - VACUUM)",
            swDoorProto: "AirlockExternal",
            swDoorName: "airlock (Deck 0: UNROOFED SKYLIGHT CHAMBER - VACUUM)",
            eastDoorName: "airlock (Deck 0: Sealed Ops & Multi-Z Console Room)");

        // 5) Railings around NW Open-Floor Space Pit (25..26, 9..11)
        SpawnPitRailings(gridUid, 25, 26, 9, 11, leaveSouthGapX: null);

        // 6) Stacked 4-entity stairs (ZStairUpper directly above ZStairLower over StairwellOpen):
        //    - 1x UP to Deck +1: (30, 10) facing South (0°) <-> Deck +1 (30, 10) facing North (180°)
        //    - 1x DOWN to Deck -1: (37, 10) facing North (180°) <-> Deck -1 (37, 10) facing South (0°)
        //    - 2x wide DOWN to Deck -1: (30..31, 2) facing North (180°) <-> Deck -1 (30..31, 2) facing South (0°)
        //    - 3x wide UP to Deck +1: (33..35, 10) facing South (0°) <-> Deck +1 (33..35, 10) facing North (180°)
        SpawnOnTile(gridUid, "ZStairLower", 30, 10, Angle.Zero, "stairs up (to Deck +1 Atrium)");
        SpawnOnTile(gridUid, "ZStairUpper", 37, 10, Angle.FromDegrees(180), "stairs down (to Deck -1 Sublevel)");
        SpawnOnTile(gridUid, "ZStairUpper", 30, 2, Angle.FromDegrees(180), "2x wide stairs down (to Deck -1 Sublevel)");
        SpawnOnTile(gridUid, "ZStairUpper", 31, 2, Angle.FromDegrees(180), "2x wide stairs down (to Deck -1 Sublevel)");
        SpawnOnTile(gridUid, "ZStairLower", 33, 10, Angle.Zero, "3x wide stairs up (to Deck +1 Atrium)");
        SpawnOnTile(gridUid, "ZStairLower", 34, 10, Angle.Zero, "3x wide stairs up (to Deck +1 Atrium)");
        SpawnOnTile(gridUid, "ZStairLower", 35, 10, Angle.Zero, "3x wide stairs up (to Deck +1 Atrium)");

        // 7) 3-Deck Ladders at (32, 12) and East Wing (41, 12)
        SpawnOnTile(gridUid, "ZLadder", 32, 12, Angle.Zero, "central ladder (Deck -1 <-> Deck 0 <-> Deck +1)");
        SpawnOnTile(gridUid, "ZLadder", 41, 12, Angle.Zero, "east ladder (Deck -1 <-> Deck 0 <-> Deck +1)");

        // 8) 3D Ballistics Tactical Cover Range directly under Deck +1's open balcony (31..35, 5..7)
        SpawnOnTile(gridUid, "LowWallCover", 32, 6);
        SpawnOnTile(gridUid, "TableFlipped", 33, 6);
        SpawnOnTile(gridUid, "LowWallCover", 34, 6);

        // Test gear near entry: hardsuit locker, pistol on table, pullable crate
        SpawnOnTile(gridUid, "LockerAtmosphericsFilledHardsuit", 36, 13);
        SpawnOnTile(gridUid, "Table", 31, 13);
        SpawnOnTile(gridUid, "WeaponPistolMk58", 31, 13);
        SpawnOnTile(gridUid, "CrateGenericSteel", 31, 9);

        // 9) Multi-Z Utility Risers at X=38 & Sealed East Ops Room
        SpawnOnTile(gridUid, "CableHVVertical", 38, 2);
        SpawnOnTile(gridUid, "CableLVVertical", 38, 2);
        SpawnOnTile(gridUid, "GasPipeVertical", 38, 3);
        SpawnOnTile(gridUid, "NetworkFiberRiser", 38, 4);
        SpawnOnTile(gridUid, "DisposalChuteShaft", 38, 6);

        var vertLift = SpawnOnTile(gridUid, "VerticalConveyorUp", 38, 8);
        _powerReceiver.SetNeedsPower(vertLift, false);
        if (TryComp<ConveyorComponent>(vertLift, out var liftComp))
        {
            liftComp.State = ConveyorState.Forward;
            Dirty(vertLift, liftComp);
        }

        // East Sealed Ops Room (Zero PVS leakage + Fiber-linked Workstation + Multi-Z Ship Weapons Console)
        var router0 = SpawnOnTile(gridUid, "OxydStationNetworkRouter", 41, 8);
        _powerReceiver.SetNeedsPower(router0, false);
        _transform.AnchorEntity(router0);

        var ws0 = SpawnOnTile(gridUid, "OxydWorkstationComputer", 41, 6);
        _powerReceiver.SetNeedsPower(ws0, false);

        var weaponsConsole = SpawnOnTile(gridUid, "ComputerShipWeaponsMultiZ", 41, 4);
        _powerReceiver.SetNeedsPower(weaponsConsole, false);

        SpawnPoweredLight(gridUid, 41, 10);
        SpawnPoweredLight(gridUid, 34, 12);
    }

    // =========================================================================
    // DECK +1: UPPER LEVEL (Pressurized Atrium under Deck +2 + Open-Sky West Wing)
    // =========================================================================
    private void BuildDeckUpper(
        EntityUid gridUid,
        MapGridComponent grid,
        EntityUid deck0Uid,
        MapGridComponent deck0Grid)
    {
        var floorSteel = _tileDefs["FloorSteel"].TileId;
        var floorDark = _tileDefs["FloorDark"].TileId;
        var floorGlass = _tileDefs["FloorGlass"].TileId;
        var openSpace = _tileDefs["OpenSpace"].TileId;
        var stairwellOpen = _tileDefs["StairwellOpen"].TileId;
        var platingId = _tileDefs["Plating"].TileId;
        var latticeId = _tileDefs["Lattice"].TileId;

        // 1) Stamp ALL Deck +1 tiles in a single batch with CanSplit disabled during build:
        //    - Outside showcase: real airtight Plating above every airtight dev_map.yml tile (keeping Spawn & all
        //      main rooms pressurized) and Lattice above Lattice bridges (preserving single-grid connectivity while
        //      keeping outdoor catwalks open to space).
        //    - Showcase East of X=28 (X=28..43): roofed by solid Plating floor tiles on Deck +2 (pressurized!)
        //    - Showcase West of X=28 (X=23..27): NO tiles on Deck +2 above (exposed directly to outer space!)
        var allTiles = new List<(Vector2i, Tile)>(4096);
        var enumerator = _map.GetAllTiles(deck0Uid, deck0Grid);
        while (enumerator.MoveNext(out var tileRef))
        {
            var idx = tileRef.Value.GridIndices;
            if (idx.X is >= MinX and <= MaxX && idx.Y is >= MinY and <= MaxY)
                continue;

            var tileId = _turf.IsTileAirtightFloor(tileRef.Value.Tile) ? platingId : latticeId;
            allTiles.Add((idx, new Tile(tileId)));
        }

        for (var x = MinX; x <= MaxX; x++)
        {
            for (var y = MinY; y <= MaxY; y++)
            {
                ushort tileId;
                if (IsUpperStairwellOpenTile(x, y))
                    tileId = stairwellOpen;
                else if (IsUpperAtriumOpening(x, y) || IsUpperWestOpenPit(x, y) || IsUpperSkylightOpening(x, y) || IsUpperRiserOpenTile(x, y))
                    tileId = openSpace;
                else if (IsGlassWindowTile(x, y))
                    tileId = floorGlass;
                else if (x >= 29 && x <= 38 && y >= 1 && y <= 13)
                    tileId = floorSteel;
                else
                    tileId = floorDark;

                allTiles.Add((new Vector2i(x, y), new Tile(tileId)));
            }
        }

        var prevCanSplit = grid.CanSplit;
        grid.CanSplit = false;
        try
        {
            _map.SetTiles(gridUid, grid, allTiles);
        }
        finally
        {
            grid.CanSplit = prevCanSplit;
        }

        // 2) Perimeter walls
        BuildPerimeterWalls(gridUid, skipNorthDoor: false, skipEastDoor: false);

        // 3) Interior partition walls + labeled airlocks
        BuildWestAndEastPartitions(
            gridUid,
            nwDoorProto: "AirlockExternal",
            nwDoorName: "airlock (Deck +1: OPEN-SKY SPACE TERRACE - VACUUM)",
            swDoorProto: "AirlockExternal",
            swDoorName: "airlock (Deck +1: OPEN-SKY SKYLIGHT ROOM - VACUUM)",
            eastDoorName: "airlock (Deck +1: Sealed Server Room)");

        // 4) Railings around Atrium Overlook (31..35, 5..7) with open drop gap at (33, 4),
        //    plus NW Open Pit (25..26, 9..11) and SW Skylight Cutout (25..26, 3..4)
        SpawnPitRailings(gridUid, 31, 35, 5, 7, leaveSouthGapX: 33);
        SpawnPitRailings(gridUid, 25, 26, 9, 11, leaveSouthGapX: null);
        SpawnPitRailings(gridUid, 25, 26, 3, 4, leaveSouthGapX: null);

        // 5) Stacked upper stair tiles DOWN to Deck 0 directly above their lower counterparts:
        //    - 1x wide at (30, 10), rotated 180° to face its North entry side
        //    - 3x wide at (33..35, 10), rotated 180° to face its North entry side
        SpawnOnTile(gridUid, "ZStairUpper", 30, 10, Angle.FromDegrees(180), "stairs down (to Deck 0)");
        SpawnOnTile(gridUid, "ZStairUpper", 33, 10, Angle.FromDegrees(180), "3x wide stairs down (to Deck 0)");
        SpawnOnTile(gridUid, "ZStairUpper", 34, 10, Angle.FromDegrees(180), "3x wide stairs down (to Deck 0)");
        SpawnOnTile(gridUid, "ZStairUpper", 35, 10, Angle.FromDegrees(180), "3x wide stairs down (to Deck 0)");

        // 6) Ladders at (32, 12) (3-deck) and East Wing (41, 12) (4-deck up to Deck +2 Exterior Roof)
        SpawnOnTile(gridUid, "ZLadder", 32, 12, Angle.Zero, "central ladder (Deck +1 -> Deck 0)");
        SpawnOnTile(gridUid, "ZLadder", 41, 12, Angle.Zero, "east ladder (Deck 0 <-> Deck +1 <-> Deck +2 Roof)");

        // 7) High-ground shooting range pistol overlooking Deck 0 cover + EVA hardsuit locker right by unroofed airlocks
        SpawnOnTile(gridUid, "LockerAtmosphericsFilledHardsuit", 29, 12);
        SpawnOnTile(gridUid, "Table", 36, 9);
        SpawnOnTile(gridUid, "WeaponPistolMk58", 36, 9);

        // 8) Multi-Z Utility Risers at X=38 & Roofed Sealed Server Room
        SpawnOnTile(gridUid, "CableHVVertical", 38, 2);
        SpawnOnTile(gridUid, "CableLVVertical", 38, 2);
        SpawnOnTile(gridUid, "APCHyperCapacity", 40, 13);
        SpawnOnTile(gridUid, "CableApcExtension", 40, 13);
        SpawnOnTile(gridUid, "CableApcExtension", 39, 13);
        SpawnOnTile(gridUid, "CableApcExtension", 38, 13);

        SpawnOnTile(gridUid, "GasPipeVertical", 38, 3);
        SpawnOnTile(gridUid, "NetworkFiberRiser", 38, 4);

        // 3-Deck Disposal inlet on Deck +1: DisposalUnit + Trunk at (38, 7) -> DisposalChuteDown (rot 180) at (38, 6)
        SpawnOnTile(gridUid, "DisposalTrunk", 38, 7);
        SpawnOnTile(gridUid, "DisposalUnit", 38, 7);
        SpawnOnTile(gridUid, "DisposalChuteDown", 38, 6, Angle.FromDegrees(180));

        // Receiving belt on Deck +1 for VerticalConveyorUp at (38, 8) (rotated 180 deg to push North onto clear floor)
        var recvBelt = SpawnOnTile(gridUid, "ConveyorBelt", 38, 8, Angle.FromDegrees(180));
        _powerReceiver.SetNeedsPower(recvBelt, false);
        if (TryComp<ConveyorComponent>(recvBelt, out var beltComp))
        {
            beltComp.State = ConveyorState.Forward;
            Dirty(recvBelt, beltComp);
        }

        // East Sealed Server Room (Zero PVS leakage indoors + Fiber-linked DataServer)
        var router1 = SpawnOnTile(gridUid, "OxydStationNetworkRouter", 41, 8);
        _powerReceiver.SetNeedsPower(router1, false);
        _transform.AnchorEntity(router1);

        var server1 = SpawnOnTile(gridUid, "OxydBaseDataServer", 41, 6);
        _powerReceiver.SetNeedsPower(server1, false);

        // Lighting across Deck +1 (both pressurized atrium/server room and open-sky space walkways)
        SpawnPoweredLight(gridUid, 34, 12);
        SpawnPoweredLight(gridUid, 34, 4);
        SpawnPoweredLight(gridUid, 24, 12);
        SpawnPoweredLight(gridUid, 24, 5);
        SpawnPoweredLight(gridUid, 41, 10);
        SpawnPoweredLight(gridUid, 41, 4);
    }

    // =========================================================================
    // DECK +2: EXTERIOR ROOF DECK (Physical floor tiles roofing Deck +1 East/Center)
    // =========================================================================
    private void BuildDeckRoof(EntityUid gridUid, MapGridComponent grid)
    {
        var platingId = _tileDefs["Plating"].TileId;

        // Place airtight Plating floor tiles strictly over X=28..43, Y=0..14 (roofing Deck +1's Atrium & Server Room).
        // X=23..27 is intentionally left empty (no floor tiles) so Deck +1's West Wing is exposed directly to space!
        var roofTiles = new List<(Vector2i, Tile)>((MaxX - WestDividerX + 1) * (MaxY - MinY + 1));
        for (var x = WestDividerX; x <= MaxX; x++)
        {
            for (var y = MinY; y <= MaxY; y++)
            {
                roofTiles.Add((new Vector2i(x, y), new Tile(platingId)));
            }
        }

        _map.SetTiles(gridUid, grid, roofTiles);

        // West-facing exterior safety railings along X=28 overlooking Deck +1's open-sky West Wing
        for (var y = MinY + 1; y <= MaxY - 1; y++)
        {
            SpawnOnTile(gridUid, "Railing", WestDividerX, y, Angle.FromDegrees(270));
        }

        // Exterior roof-access ladder connecting down into Deck +1 East Wing at (41, 12)
        SpawnOnTile(gridUid, "ZLadder", 41, 12, Angle.Zero, "east roof ladder (Deck +2 Roof -> Deck +1)");

        // Exterior work lights
        SpawnPoweredLight(gridUid, 33, 12);
        SpawnPoweredLight(gridUid, 33, 4);
        SpawnPoweredLight(gridUid, 41, 10);
        SpawnPoweredLight(gridUid, 29, 8);
    }

    // =========================================================================
    // ATMOSPHERE & GRAVITY FINALIZATION
    // =========================================================================
    private void FinalizeAtmosphereAndGravity(EntityUid assemblyUid)
    {
        if (!TryComp<MultiZGridComponent>(assemblyUid, out var assembly))
            return;

        if (!assembly.Decks.TryGetValue(-1, out var gridNeg1) ||
            !assembly.Decks.TryGetValue(0, out var grid0) ||
            !assembly.Decks.TryGetValue(1, out var gridPos1) ||
            !assembly.Decks.TryGetValue(2, out var gridPos2))
        {
            return;
        }

        // Ensure gravity across all 4 decks matches Deck 0 / station default
        var gravNeg1 = EnsureComp<GravityComponent>(gridNeg1);
        var grav0 = EnsureComp<GravityComponent>(grid0);
        var gravPos1 = EnsureComp<GravityComponent>(gridPos1);
        var gravPos2 = EnsureComp<GravityComponent>(gridPos2);
        _gravity.EnableGravity(gridNeg1, gravNeg1);
        _gravity.EnableGravity(grid0, grav0);
        _gravity.EnableGravity(gridPos1, gravPos1);
        _gravity.EnableGravity(gridPos2, gravPos2);

        var mapNeg1 = Transform(gridNeg1).MapUid;
        var map0 = Transform(grid0).MapUid;
        var mapPos1 = Transform(gridPos1).MapUid;

        // Revalidate 3D vertical adjacencies across the entire showcase footprint
        for (var x = MinX; x <= MaxX; x++)
        {
            for (var y = MinY; y <= MaxY; y++)
            {
                var idx = new Vector2i(x, y);
                _atmos.InvalidateTile(gridNeg1, idx);
                _atmos.InvalidateTile(grid0, idx);
                _atmos.InvalidateTile(gridPos1, idx);
                if (x >= WestDividerX)
                    _atmos.InvalidateTile(gridPos2, idx);
            }
        }

        // Initialize breathable 101.3 kPa O2/N2 air in pressurized rooms and clean vacuum in space-exposed rooms
        for (var x = MinX + 1; x <= MaxX - 1; x++)
        {
            for (var y = MinY + 1; y <= MaxY - 1; y++)
            {
                if (x == WestDividerX || x == EastDividerX || (x < WestDividerX && y == WestMidWallY))
                    continue;

                var idx = new Vector2i(x, y);
                var isWestWing = x < WestDividerX;
                var isNorthWest = isWestWing && y > WestMidWallY;
                var isSouthWest = isWestWing && y < WestMidWallY;

                // Deck -1: NW is open-floor space bay (vacuum); SW sub-vault, Central, and East are pressurized!
                SetRoomAir(gridNeg1, mapNeg1, idx, pressurized: !isNorthWest);

                // Deck 0: NW is open-floor space shaft (vacuum) and SW is under Deck +1 open-sky skylight (vacuum);
                //         Central Hub and East Sealed Ops Room are pressurized!
                SetRoomAir(grid0, map0, idx, pressurized: !isWestWing);

                // Deck +1: West Wing has NO floor tiles on Deck +2 above (vacuum); Central Atrium and East Server Room
                //          sit beneath Deck +2 Plating floor tiles (pressurized)!
                SetRoomAir(gridPos1, mapPos1, idx, pressurized: !isNorthWest && !isSouthWest);
            }
        }
    }

    private void SetRoomAir(EntityUid gridUid, EntityUid? mapUid, Vector2i idx, bool pressurized)
    {
        var mix = _atmos.EnsureTileMixture(gridUid, idx, excite: true);
        if (mix == null || mix.Immutable)
            return;

        mix.Clear();
        mix.Temperature = Atmospherics.T20C;

        if (pressurized)
        {
            mix.AdjustMoles(Gas.Oxygen, Atmospherics.MolesCellStandard * 0.21f);
            mix.AdjustMoles(Gas.Nitrogen, Atmospherics.MolesCellStandard * 0.79f);
        }
    }

    // =========================================================================
    // LAYOUT HELPERS
    // =========================================================================
    private static bool IsLowerOpenPit(int x, int y) => x is >= 25 and <= 26 && y is >= 9 and <= 11;
    private static bool IsMainOpenPit(int x, int y) => x is >= 25 and <= 26 && y is >= 9 and <= 11;
    private static bool IsUpperWestOpenPit(int x, int y) => x is >= 25 and <= 26 && y is >= 9 and <= 11;
    private static bool IsUpperSkylightOpening(int x, int y) => x is >= 25 and <= 26 && y is >= 3 and <= 4;
    private static bool IsUpperAtriumOpening(int x, int y) => x is >= 31 and <= 35 && y is >= 5 and <= 7;
    private static bool IsGlassWindowTile(int x, int y) => x is >= 33 and <= 35 && y is >= 2 and <= 3;
    private static bool IsMainStairwellOpenTile(int x, int y) => (x == 37 && y == 10) || (x is 30 or 31 && y == 2);
    private static bool IsUpperStairwellOpenTile(int x, int y) => (x == 30 || x is >= 33 and <= 35) && y == 10;
    private static bool IsMainRiserOpenTile(int x, int y) => x == 38 && y is 2 or 3 or 4 or 6;
    private static bool IsUpperRiserOpenTile(int x, int y) => x == 38 && y is 2 or 3 or 4 or 6 or 8;

    private void BuildPerimeterWalls(EntityUid gridUid, bool skipNorthDoor, bool skipEastDoor)
    {
        for (var x = MinX; x <= MaxX; x++)
        {
            SpawnOnTile(gridUid, "WallSolid", x, MinY);
            if (!(skipNorthDoor && x == 34))
                SpawnOnTile(gridUid, "WallSolid", x, MaxY);
        }

        for (var y = MinY + 1; y <= MaxY - 1; y++)
        {
            SpawnOnTile(gridUid, "WallSolid", MinX, y);
            if (!(skipEastDoor && y == 12))
                SpawnOnTile(gridUid, "WallSolid", MaxX, y);
        }
    }

    private void BuildWestAndEastPartitions(
        EntityUid gridUid,
        string nwDoorProto,
        string nwDoorName,
        string swDoorProto,
        string swDoorName,
        string eastDoorName)
    {
        // West divider wall at X=28 with two labeled airlocks at Y=10 (NW room) and Y=3 (SW room)
        for (var y = MinY + 1; y <= MaxY - 1; y++)
        {
            if (y == 10)
                SpawnOnTile(gridUid, nwDoorProto, WestDividerX, y, Angle.Zero, nwDoorName);
            else if (y == 3)
                SpawnOnTile(gridUid, swDoorProto, WestDividerX, y, Angle.Zero, swDoorName);
            else
                SpawnOnTile(gridUid, "WallSolid", WestDividerX, y);
        }

        // West mid-divider wall at Y=7 (separating NW and SW test chambers)
        for (var x = MinX + 1; x < WestDividerX; x++)
        {
            SpawnOnTile(gridUid, "WallSolid", x, WestMidWallY);
        }

        // East sealed room divider at X=39 with solid opaque airlock at Y=10 (proves zero PVS leakage when closed)
        for (var y = MinY + 1; y <= MaxY - 1; y++)
        {
            if (y == 10)
                SpawnOnTile(gridUid, "Airlock", EastDividerX, y, Angle.Zero, eastDoorName);
            else
                SpawnOnTile(gridUid, "WallSolid", EastDividerX, y);
        }
    }

    private void SpawnPitRailings(EntityUid gridUid, int pitMinX, int pitMaxX, int pitMinY, int pitMaxY, int? leaveSouthGapX)
    {
        // North rim (y = pitMaxY + 1): Railing at 0 deg sits on South edge of tile facing the pit!
        for (var x = pitMinX; x <= pitMaxX; x++)
            SpawnOnTile(gridUid, "Railing", x, pitMaxY + 1, Angle.Zero);

        // South rim (y = pitMinY - 1): Railing at 180 deg sits on North edge facing the pit
        for (var x = pitMinX; x <= pitMaxX; x++)
        {
            if (leaveSouthGapX != null && x == leaveSouthGapX.Value)
                continue;

            SpawnOnTile(gridUid, "Railing", x, pitMinY - 1, Angle.FromDegrees(180));
        }

        // West rim (x = pitMinX - 1): Railing at 90 deg sits on East edge facing the pit
        for (var y = pitMinY; y <= pitMaxY; y++)
            SpawnOnTile(gridUid, "Railing", pitMinX - 1, y, Angle.FromDegrees(90));

        // East rim (x = pitMaxX + 1): Railing at 270 deg sits on West edge facing the pit
        for (var y = pitMinY; y <= pitMaxY; y++)
            SpawnOnTile(gridUid, "Railing", pitMaxX + 1, y, Angle.FromDegrees(270));
    }

    private EntityUid SpawnOnTile(
        EntityUid gridUid,
        string protoId,
        int x,
        int y,
        Angle rotation = default,
        string? customName = null)
    {
        var coords = new EntityCoordinates(gridUid, new Vector2(x + 0.5f, y + 0.5f));
        var uid = SpawnAttachedTo(protoId, coords, rotation: rotation);

        if (customName != null)
            _meta.SetEntityName(uid, customName);

        return uid;
    }

    private void SpawnPoweredLight(EntityUid gridUid, int x, int y)
    {
        var light = SpawnOnTile(gridUid, "PoweredLightPostSmall", x, y);
        _powerReceiver.SetNeedsPower(light, false);
    }

    private void ClearEntitiesOnTile(
        EntityUid gridUid,
        MapGridComponent grid,
        Vector2i tile,
        bool removeAirlocks,
        bool removeLights)
    {
        var toDelete = new List<EntityUid>();
        var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, tile);
        while (anchored.MoveNext(out var uid))
        {
            if (removeAirlocks && HasComp<AirlockComponent>(uid.Value))
            {
                toDelete.Add(uid.Value);
                continue;
            }

            if (removeLights && HasComp<PointLightComponent>(uid.Value))
            {
                toDelete.Add(uid.Value);
            }
        }

        foreach (var uid in toDelete)
        {
            Del(uid);
        }
    }

    private void RelinkAllStairsAndLadders(EntityUid gridNeg1, EntityUid grid0, EntityUid gridPos1, EntityUid gridPos2)
    {
        var stairQuery = EntityQueryEnumerator<ZStairComponent, TransformComponent>();
        while (stairQuery.MoveNext(out var uid, out var stair, out var xform))
        {
            if (xform.GridUid == gridNeg1 || xform.GridUid == grid0 || xform.GridUid == gridPos1 || xform.GridUid == gridPos2)
                _stairs.TryAutoLink((uid, stair));
        }

        var ladderQuery = EntityQueryEnumerator<ZLadderComponent, TransformComponent>();
        while (ladderQuery.MoveNext(out var uid, out var ladder, out var xform))
        {
            if (xform.GridUid == gridNeg1 || xform.GridUid == grid0 || xform.GridUid == gridPos1 || xform.GridUid == gridPos2)
                _ladders.TryAutoLink((uid, ladder));
        }
    }
}
