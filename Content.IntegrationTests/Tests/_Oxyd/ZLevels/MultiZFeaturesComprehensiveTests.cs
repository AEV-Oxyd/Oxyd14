#nullable enable
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Content.IntegrationTests.Fixtures;
using Content.Server._Oxyd.ZLevels.LookUp;
using Content.Server._Oxyd.ZLevels.Movement;
using Content.Server._Oxyd.ZLevels.Pvs;
using Content.Server._Oxyd.ZLevels.Stairs;
using Content.Server._Oxyd.ZLevels.Systems;
using Content.Server.Hands.Systems;
using Content.Server.Shuttles.Components;
using Content.Server.Shuttles.Systems;
using Content.Server.Weapons.Ranged.Systems;
using Content.Shared._Oxyd;
using Content.Shared._Oxyd.Damage;
using Content.Shared._Oxyd.Limbs;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Ladders;
using Content.Shared._Oxyd.ZLevels.LookUp;
using Content.Shared._Oxyd.ZLevels.Movement;
using Content.Shared._Oxyd.ZLevels.Stairs;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Climbing.Components;
using Content.Shared.Climbing.Systems;
using Content.Shared.DragDrop;
using Content.Shared.Gravity;
using Content.Shared.Inventory;
using Content.Shared.Item.ItemToggle;
using Content.Shared.Movement.Components;
using Content.Shared.Movement.Systems;
using Content.Shared.Projectiles;
using Content.Shared.Shuttles.Components;
using Content.Shared.Stunnable;
using Content.Shared.Throwing;
using Content.Shared.Weapons.Ranged.Components;
using Robust.Server.Player;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;

namespace Content.IntegrationTests.Tests._Oxyd.ZLevels;

[TestFixture]
public sealed partial class MultiZFeaturesComprehensiveTests : GameTest
{
    public override PoolSettings PoolSettings => new()
    {
        Connected = true,
        Dirty = true,
    };

    /// <summary>
    /// Req 1: Multi-Z moving ships FTL to a non-Z destination map (auto-creating destination Z-network
    /// and delivering all sibling decks aligned) and sibling-deck docking control.
    /// </summary>
    [Test]
    public async Task TestMultiZShipFtlToNonZMapAndSiblingDocking()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var xformSys = server.System<SharedTransformSystem>();
        var physSys = server.System<SharedPhysicsSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var shuttleSys = server.System<ShuttleSystem>();
        var dockingSys = server.System<DockingSystem>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        EntityUid assemblyUid = default;
        EntityUid shipDeck0 = default;
        EntityUid shipDeck1 = default;
        EntityUid destMapUid = default;
        MapId destMapId = default;
        EntityUid siblingAirlock = default;
        EntityUid stationAirlock = default;

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;
            var net = zLevels.CreateZNetwork();
            var srcMap0 = zLevels.EnsureMapAtDepth(net.Owner, 0, "Src Deck 0");
            var srcMap1 = zLevels.EnsureMapAtDepth(net.Owner, 1, "Src Deck +1");

            var g0 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(srcMap0.Owner).MapId);
            var g1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(srcMap1.Owner).MapId);
            shipDeck0 = g0.Owner;
            shipDeck1 = g1.Owner;

            for (var x = 0; x < 5; x++)
            {
                for (var y = 0; y < 5; y++)
                {
                    mapSys.SetTile(shipDeck0, g0.Comp, new Vector2i(x, y), new Tile(platingId));
                    mapSys.SetTile(shipDeck1, g1.Comp, new Vector2i(x, y), new Tile(platingId));
                }
            }

            foreach (var uid in new[] { shipDeck0, shipDeck1 })
            {
                var body = entMan.GetComponent<PhysicsComponent>(uid);
                physSys.SetBodyType(uid, BodyType.Dynamic, body: body);
                entMan.EnsureComponent<ShuttleComponent>(uid);
            }

            var assembly = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: true, name: "FTL Ship");
            assemblyUid = assembly.Owner;
            zLevels.AttachDeckGrid(assemblyUid, shipDeck0, 0, makeMaster: true);
            zLevels.AttachDeckGrid(assemblyUid, shipDeck1, 1);

            // Spawn sibling airlock on Deck +1 docked to a nearby station grid on srcMap1.
            var stationGrid = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(srcMap1.Owner).MapId);
            mapSys.SetTile(stationGrid.Owner, stationGrid.Comp, new Vector2i(0, 0), new Tile(platingId));
            xformSys.SetWorldPositionRotation(stationGrid.Owner, new Vector2(5f, 2f), Angle.Zero);

            siblingAirlock = entMan.SpawnEntity("AirlockShuttle", new EntityCoordinates(shipDeck1, new Vector2(4.5f, 2.5f)));
            stationAirlock = entMan.SpawnEntity("AirlockShuttle", new EntityCoordinates(stationGrid.Owner, new Vector2(0.5f, 0.5f)));
            var siblingDock = entMan.GetComponent<DockingComponent>(siblingAirlock);
            var stationDock = entMan.GetComponent<DockingComponent>(stationAirlock);
            dockingSys.Dock((siblingAirlock, siblingDock), (stationAirlock, stationDock));
            Assert.That(siblingDock.Docked, Is.True,
                "Deck +1 shuttle airlock should dock cleanly to station airlock.");

            // Calling UndockDocks on MasterDeck (Deck 0) must also undock sibling docks on Deck +1!
            dockingSys.UndockDocks(shipDeck0);
            Assert.That(siblingDock.Docked, Is.False,
                "Undocking from Deck 0 must undock sibling deck airlocks on Deck +1.");

            // Create a brand-new standard (non-Z) destination map and FTL the 2-deck ship to it!
            destMapUid = mapSys.CreateMap(out destMapId);
            var shuttleComp = entMan.GetComponent<ShuttleComponent>(shipDeck0);
            shuttleSys.FTLToCoordinates(
                shipDeck0,
                shuttleComp,
                new EntityCoordinates(destMapUid, new Vector2(20f, 15f)),
                Angle.Zero,
                startupTime: 0.1f,
                hyperspaceTime: 0.2f);
        });

        // FTL startup (0.1s) + travel (0.2s) + DefaultArrivalTime (5s) = ~5.3s (~160 ticks at 30 Hz).
        await Pair.RunTicksSync(210);

        await server.WaitAssertion(() =>
        {
            Assert.That(zLevels.TryGetZNetwork(destMapUid, out var destNet), Is.True,
                "FTL arrival on a non-Z map must auto-promote the destination map into a ZMapNetwork.");
            Assert.That(destNet.Comp.ZLevels.ContainsKey(0), Is.True);
            Assert.That(destNet.Comp.ZLevels.ContainsKey(1), Is.True,
                "Destination ZMapNetwork must auto-create Deck +1 for arriving Multi-Z ship.");

            var deck0Map = entMan.GetComponent<TransformComponent>(shipDeck0).MapUid;
            var deck1Map = entMan.GetComponent<TransformComponent>(shipDeck1).MapUid;
            Assert.Multiple(() =>
            {
                Assert.That(deck0Map, Is.EqualTo(destNet.Comp.ZLevels[0]),
                    "Ship MasterDeck must arrive on destination Deck 0.");
                Assert.That(deck1Map, Is.EqualTo(destNet.Comp.ZLevels[1]),
                    "Ship sibling Deck +1 must arrive on destination Deck +1.");

                var (pos0, rot0) = xformSys.GetWorldPositionRotation(shipDeck0);
                var (pos1, rot1) = xformSys.GetWorldPositionRotation(shipDeck1);
                Assert.That(Vector2.Distance(pos0, pos1), Is.LessThan(0.05f),
                    "Multi-Z ship decks must remain world-aligned after FTL arrival.");
                Assert.That(MathF.Abs((float) Angle.ShortestDistance(rot0, rot1)), Is.LessThan(0.05f));
            });
        });
    }

    /// <summary>
    /// Req 2, 3, 5: Mapping mode grid Z-expansion, 6-level player building cap (+1 above, up to -5 below),
    /// and full single-file Multi-Z YAML save &amp; reload round-trip (excluding transient entities and
    /// never duplicating 3-tile stair approach steps).
    /// </summary>
    [Test]
    public async Task TestMappingExpansionSixLevelPlayerCapAndFullYamlSaveReload()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;
            var stairwellId = tileDefMan["StairwellOpen"].TileId;

            // --- Part A: Player 6-level cap (+1 above, max 6 total levels) ---
            var capMapUid = mapSys.CreateMap(out var capMapId);
            var capGrid = mapSys.CreateGridEntity(capMapId);
            mapSys.SetTile(capGrid.Owner, capGrid.Comp, new Vector2i(0, 0), new Tile(platingId));

            // Expanding +1 above origin (0 -> +1) succeeds.
            Assert.That(zLevels.TryExpandGridZLevel(capGrid.Owner, targetDepth: +1, out var up1, out _, enforcePlayerLimits: true), Is.True);
            // Expanding +2 above origin (targetDepth = +2) is forbidden by player limits (+1 max above base).
            Assert.That(zLevels.TryExpandGridZLevel(up1, targetDepth: +2, out _, out _, enforcePlayerLimits: true), Is.False,
                "Player expansion must not allow more than 1 deck above origin.");

            // Expand downward to -1, -2, -3, -4 (total = 6 levels: +1, 0, -1, -2, -3, -4).
            var cur = capGrid.Owner;
            for (var step = 1; step <= 4; step++)
            {
                Assert.That(zLevels.TryExpandGridZLevel(cur, targetDepth: -step, out cur, out _, enforcePlayerLimits: true), Is.True,
                    $"Player downward expansion step -{step} should succeed within 6-level cap.");
            }

            // 7th level (-5 when +1 already exists) must be rejected by the 6-level total cap!
            Assert.That(zLevels.TryExpandGridZLevel(cur, targetDepth: -5, out _, out _, enforcePlayerLimits: true), Is.False,
                "Player expansion must reject a 7th deck once 6 levels exist.");

            // Separate grid with NO +1 deck can reach 5 decks below (0, -1, -2, -3, -4, -5 = 6 total), then rejects -6.
            var deepMapUid = mapSys.CreateMap(out var deepMapId);
            var deepGrid = mapSys.CreateGridEntity(deepMapId);
            mapSys.SetTile(deepGrid.Owner, deepGrid.Comp, new Vector2i(0, 0), new Tile(platingId));
            var dCur = deepGrid.Owner;
            for (var step = 1; step <= 5; step++)
            {
                Assert.That(zLevels.TryExpandGridZLevel(dCur, targetDepth: -step, out dCur, out _, enforcePlayerLimits: true), Is.True,
                    $"Grid with no upper deck must allow expanding down to -{step}.");
            }

            Assert.That(zLevels.TryExpandGridZLevel(dCur, targetDepth: -6, out _, out _, enforcePlayerLimits: true), Is.False,
                "Player expansion must reject -6 below origin.");

            // --- Part B: Mapping expansion + full Multi-Z YAML save/load round-trip ---
            var map0Uid = mapSys.CreateMap(out var map0Id);
            var grid0 = mapSys.CreateGridEntity(map0Id);
            for (var x = 0; x < 8; x++)
                for (var y = 0; y < 8; y++)
                    mapSys.SetTile(grid0.Owner, grid0.Comp, new Vector2i(x, y), new Tile(platingId));

            // Expand upward & downward like mapping mode does.
            Assert.That(zLevels.TryExpandGridZLevel(grid0.Owner, +1, out var grid1Uid, out _, enforcePlayerLimits: false), Is.True);
            Assert.That(zLevels.TryExpandGridZLevel(grid0.Owner, -1, out var gridNeg1Uid, out _, enforcePlayerLimits: false), Is.True);

            var grid1Comp = entMan.GetComponent<MapGridComponent>(grid1Uid);
            for (var x = 0; x < 8; x++)
                for (var y = 0; y < 8; y++)
                    mapSys.SetTile(grid1Uid, grid1Comp, new Vector2i(x, y), new Tile(platingId));
            mapSys.SetTile(grid1Uid, grid1Comp, new Vector2i(4, 5), new Tile(stairwellId));

            // Spawn 4-entity stacked stairs:
            //   Deck 0: ZStairStepUp (4, 4) + ZStairLower (4, 5) facing South (0°)
            //   Deck +1: ZStairUpper (4, 5) + ZStairStepDown (4, 6) facing North (180°)
            var stairLow = entMan.SpawnAttachedTo("ZStairLower", new EntityCoordinates(grid0.Owner, new Vector2(4.5f, 5.5f)), rotation: Angle.Zero);
            var stairHigh = entMan.SpawnAttachedTo("ZStairUpper", new EntityCoordinates(grid1Uid, new Vector2(4.5f, 5.5f)), rotation: Angle.FromDegrees(180));
            entMan.SpawnEntity("ZLadder", new EntityCoordinates(grid0.Owner, new Vector2(2.5f, 2.5f)));
            entMan.SpawnEntity("ZLadder", new EntityCoordinates(grid1Uid, new Vector2(2.5f, 2.5f)));

            var transientUid = entMan.SpawnEntity(null, new EntityCoordinates(grid0.Owner, new Vector2(1.5f, 1.5f)));
            entMan.AddComponent<ZUnsavedTransientComponent>(transientUid);

            Assert.Multiple(() =>
            {
                Assert.That(entMan.GetComponent<ZStairComponent>(stairLow).ApproachSteps.Count, Is.EqualTo(1),
                    "ZStairLower must spawn 1 ZStairStepUp tile before save.");
                Assert.That(entMan.GetComponent<ZStairComponent>(stairHigh).ApproachSteps.Count, Is.EqualTo(1),
                    "ZStairUpper must spawn 1 ZStairStepDown tile before save.");
            });

            // Serialize entire Multi-Z stack into a single YAML string and reload it!
            Assert.That(zLevels.TrySerializeMultiZMapToYaml(map0Uid, out var yaml), Is.True);
            Assert.That(yaml, Is.Not.Null.And.Not.Empty);

            using var reader = new StringReader(yaml!);
            Assert.That(zLevels.TryLoadMultiZMap(
                reader,
                "test_multiz_roundtrip.yml",
                out var reloadedPrimaryMap,
                out var reloadedGrids,
                out var reloadedNetworkUid), Is.True,
                "Saved Multi-Z YAML must reload cleanly via TryLoadMultiZMap.");

            Assert.That(reloadedNetworkUid, Is.Not.Null);
            var reloadedNet = entMan.GetComponent<ZMapNetworkComponent>(reloadedNetworkUid!.Value);

            Assert.Multiple(() =>
            {
                Assert.That(reloadedNet.ZLevels.ContainsKey(-1), Is.True, "Reloaded network must contain Deck -1.");
                Assert.That(reloadedNet.ZLevels.ContainsKey(0), Is.True, "Reloaded network must contain Deck 0.");
                Assert.That(reloadedNet.ZLevels.ContainsKey(1), Is.True, "Reloaded network must contain Deck +1.");
                Assert.That(reloadedGrids!.Count, Is.EqualTo(3), "Reloaded Multi-Z map must contain all 3 deck grids.");

                var reloadedDeck0Map = reloadedNet.ZLevels[0];
                var reloadedDeck0MapId = entMan.GetComponent<MapComponent>(reloadedDeck0Map).MapId;
                var reloadedDeck1Map = reloadedNet.ZLevels[1];
                var reloadedDeck1MapId = entMan.GetComponent<MapComponent>(reloadedDeck1Map).MapId;

                // Transient entity must NOT be serialized.
                var transientCountOnReloaded = 0;
                var transientQuery = entMan.EntityQueryEnumerator<ZUnsavedTransientComponent, TransformComponent>();
                while (transientQuery.MoveNext(out _, out var xf))
                {
                    if (xf.MapID == reloadedDeck0MapId)
                        transientCountOnReloaded++;
                }

                Assert.That(transientCountOnReloaded, Is.EqualTo(0),
                    "ZUnsavedTransientComponent entities must never be written into saved Multi-Z YAML.");

                // Reloaded offset stairs must re-link and preserve EXACTLY 1 ZStairStepUp on Deck 0
                // and 1 ZStairStepDown on Deck +1 (no duplication on reload!).
                var reloadedLowerStairs = new List<(EntityUid Uid, ZStairComponent Comp)>();
                var stairQuery = entMan.EntityQueryEnumerator<ZStairComponent, TransformComponent>();
                while (stairQuery.MoveNext(out var uid, out var sc, out var xf))
                {
                    if (xf.MapID == reloadedDeck0MapId && !sc.IsUpper)
                        reloadedLowerStairs.Add((uid, sc));
                }

                Assert.That(reloadedLowerStairs.Count, Is.EqualTo(1));
                Assert.That(reloadedLowerStairs[0].Comp.PairedStair, Is.Not.Null,
                    "Reloaded ZStairLower must re-link to offset reloaded ZStairUpper.");

                var stepUpCountOnReloaded = 0;
                var stepDownCountOnReloaded = 0;
                var stepQuery = entMan.EntityQueryEnumerator<ZStairStepComponent, TransformComponent>();
                while (stepQuery.MoveNext(out _, out var stepComp, out var xf))
                {
                    if (xf.MapID == reloadedDeck0MapId && !stepComp.IsUpper)
                        stepUpCountOnReloaded++;
                    else if (xf.MapID == reloadedDeck1MapId && stepComp.IsUpper)
                        stepDownCountOnReloaded++;
                }

                Assert.That(stepUpCountOnReloaded, Is.EqualTo(1),
                    "Reloaded 4-entity staircase must preserve exactly 1 ZStairStepUp on Deck 0 without duplicating it.");
                Assert.That(stepDownCountOnReloaded, Is.EqualTo(1),
                    "Reloaded 4-entity staircase must preserve exactly 1 ZStairStepDown on Deck +1 without duplicating it.");
            });
        });
    }

    /// <summary>
    /// Req 4 &amp; Req 6: All 5 gear-based player Z-movement mechanics (magboots wall climb, jetpack 0G,
    /// 0G floor boost w/ roof catch vs unroofed random throw, gravity climb-support + Look-Up climb-up,
    /// cross-Z drag-down onto climbables) AND both Look-Up modes (Overlay vs EyeAbove).
    /// </summary>
    [Test]
    public async Task TestGearBasedZMovementAndBothLookUpModes()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var xformSys = server.System<SharedTransformSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var zMove = server.System<ServerZMovementSystem>();
        var zLookUp = server.System<ServerZLookUpSystem>();
        var inventory = server.System<InventorySystem>();
        var toggle = server.System<ItemToggleSystem>();
        var jetpackSys = server.System<SharedJetpackSystem>();
        var climbSys = server.System<ClimbSystem>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        EntityUid map0Uid = default;
        EntityUid map1Uid = default;
        EntityUid grid0Uid = default;
        EntityUid grid1Uid = default;
        EntityUid player = default;
        EntityUid tableLower = default;
        EntityUid tableClimbUp = default;
        EntityUid magboots = default;
        EntityUid jetpack = default;

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;
            var openSpaceId = tileDefMan["OpenSpace"].TileId;

            var net = zLevels.CreateZNetwork();
            map0Uid = zLevels.EnsureMapAtDepth(net.Owner, 0, "Move Deck 0").Owner;
            map1Uid = zLevels.EnsureMapAtDepth(net.Owner, 1, "Move Deck +1").Owner;

            var g0 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map0Uid).MapId);
            var g1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map1Uid).MapId);
            grid0Uid = g0.Owner;
            grid1Uid = g1.Owner;

            for (var x = 0; x < 14; x++)
            {
                for (var y = 0; y < 14; y++)
                {
                    mapSys.SetTile(grid0Uid, g0.Comp, new Vector2i(x, y), new Tile(platingId));
                    mapSys.SetTile(grid1Uid, g1.Comp, new Vector2i(x, y), new Tile(openSpaceId));
                }
            }

            // Solid platform on Deck +1 at x=1..4, y=1..4 (roof/catch area & climb-up target);
            // x=8..12, y=8..12 on Deck +1 remains completely OpenSpace (unroofed area for 0G boost throw test!).
            for (var x = 1; x <= 4; x++)
                for (var y = 1; y <= 4; y++)
                    mapSys.SetTile(grid1Uid, g1.Comp, new Vector2i(x, y), new Tile(platingId));

            // Cutout at (2, 2) on Deck +1 directly above tableLower at (2, 2) on Deck 0,
            // adjacent to solid Deck +1 floor at (3, 2).
            mapSys.SetTile(grid1Uid, g1.Comp, new Vector2i(2, 2), new Tile(openSpaceId));

            // Wall on Deck 0 at (6, 2) for magboots wall-climb test, with open space on Deck +1 at (5, 2)
            // and solid catch floor on Deck +1 at (6, 2).
            mapSys.SetTile(grid1Uid, g1.Comp, new Vector2i(6, 2), new Tile(platingId));
            entMan.SpawnEntity("WallSolid", new EntityCoordinates(grid0Uid, new Vector2(6.5f, 2.5f)));

            var asm = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: false, name: "MoveTestStation");
            zLevels.AttachDeckGrid(asm.Owner, grid0Uid, 0, makeMaster: true);
            zLevels.AttachDeckGrid(asm.Owner, grid1Uid, 1);

            tableLower = entMan.SpawnEntity("Table", new EntityCoordinates(grid0Uid, new Vector2(2.5f, 2.5f)));
            tableClimbUp = tableLower;

            // Spawn mob in ZERO GRAVITY initially (no GravityComponent enabled yet).
            player = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(grid0Uid, new Vector2(9.5f, 9.5f)));

            // --- 1) Req 6: Look-Up Mode 0 (Overlay) vs Mode 1 (EyeAbove) ---
            server.CfgMan.SetCVar(OxydCvars.ZLookUpMode, (int) ZLookUpMode.Overlay);
            var lookUpComp = entMan.GetComponent<ZLookUpComponent>(player);
            Assert.That(zLookUp.SetLookUp((player, lookUpComp), true, notify: false), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(lookUpComp.Active, Is.True);
                Assert.That(lookUpComp.EyeAnchor, Is.Null,
                    "Overlay mode must NOT attach an EyeAnchor.");
            });

            // Switch to Mode 1 (EyeAbove) while active -> must spawn unsaved EyeAnchor on Deck +1!
            server.CfgMan.SetCVar(OxydCvars.ZLookUpMode, (int) ZLookUpMode.EyeAbove);
            Assert.Multiple(() =>
            {
                Assert.That(lookUpComp.EyeAnchor, Is.Not.Null,
                    "EyeAbove mode must spawn an EyeAnchor on Deck +1.");
                Assert.That(entMan.HasComponent<ZUnsavedTransientComponent>(lookUpComp.EyeAnchor!.Value), Is.True);
                Assert.That(entMan.GetComponent<TransformComponent>(lookUpComp.EyeAnchor!.Value).MapUid, Is.EqualTo(map1Uid));
                Assert.That(entMan.GetComponent<EyeComponent>(player).Target, Is.EqualTo(lookUpComp.EyeAnchor));
            });

            // Turn off Look-Up -> restores EyeComponent.Target and cleans up EyeAnchor.
            Assert.That(zLookUp.SetLookUp((player, lookUpComp), false, notify: false), Is.True);
            Assert.That(lookUpComp.EyeAnchor, Is.Null);
            Assert.That(entMan.GetComponent<EyeComponent>(player).Target, Is.Null);

            // Switch back to Overlay mode for climb-up testing later.
            server.CfgMan.SetCVar(OxydCvars.ZLookUpMode, (int) ZLookUpMode.Overlay);

            // --- 2) Req 4c: 0G + floor below -> Boost Up with NO roof above -> thrown in random direction! ---
            Assert.That(zMove.TryInitiateZMove(player, +1), Is.True,
                "0G floor boost-up should succeed over solid floor.");
            Assert.Multiple(() =>
            {
                Assert.That(entMan.GetComponent<TransformComponent>(player).MapUid, Is.EqualTo(map1Uid),
                    "0G floor boost-up must move player to Deck +1.");
                Assert.That(entMan.HasComponent<ThrownItemComponent>(player) ||
                            entMan.GetComponent<PhysicsComponent>(player).LinearVelocity.LengthSquared() > 0.1f, Is.True,
                    "0G boost-up without a roof/floor above to catch must launch player in a random direction.");
            });

            // --- 3) Req 4b: Jetpack in 0G -> Move down & up anywhere in space ---
            jetpack = entMan.SpawnEntity("JetpackBlueFilled", new EntityCoordinates(grid1Uid, new Vector2(9.5f, 9.5f)));
            Assert.That(inventory.TryEquip(player, jetpack, "back", force: true), Is.True);
            jetpackSys.SetEnabled((jetpack, entMan.GetComponent<JetpackComponent>(jetpack)), true, player);

            Assert.That(zMove.TryInitiateZMove(player, -1), Is.True,
                "Active jetpack in 0G must descend to Deck 0.");
            Assert.That(entMan.GetComponent<TransformComponent>(player).MapUid, Is.EqualTo(map0Uid));

            Assert.That(zMove.TryInitiateZMove(player, +1), Is.True,
                "Active jetpack in 0G must ascend back to Deck +1.");
            Assert.That(entMan.GetComponent<TransformComponent>(player).MapUid, Is.EqualTo(map1Uid));

            jetpackSys.SetEnabled((jetpack, entMan.GetComponent<JetpackComponent>(jetpack)), false, player);
            inventory.TryUnequip(player, "back", force: true);

            // --- 4) Req 4a: Magboots + adjacent wall -> Climb walls up/down (under gravity) ---
            foreach (var g in new[] { grid0Uid, grid1Uid })
            {
                var grav = entMan.EnsureComponent<GravityComponent>(g);
                grav.Enabled = true;
                grav.Inherent = true;
            }

            // Clear residual velocity/throw state from the unroofed 0G boost before testing magboots wall climb.
            entMan.RemoveComponent<ThrownItemComponent>(player);
            server.System<SharedPhysicsSystem>().SetLinearVelocity(player, Vector2.Zero);

            // Move player right next to WallSolid at (6, 2) on Deck 0.
            xformSys.SetCoordinates(player, new EntityCoordinates(grid0Uid, new Vector2(5.5f, 2.5f)));
            magboots = entMan.SpawnEntity("ClothingShoesBootsMag", new EntityCoordinates(grid0Uid, new Vector2(5.5f, 2.5f)));
            Assert.That(inventory.TryEquip(player, magboots, "shoes", force: true), Is.True);
            toggle.TryActivate(magboots, player);

            Assert.That(zMove.HasActiveMagboots(player), Is.True);
            Assert.That(zMove.HasAdjacentClimbableWall(player, +1), Is.True,
                "Player adjacent to WallSolid must detect climbable wall for magboots.");
            Assert.That(zMove.TryInitiateZMove(player, +1), Is.True,
                "Magboots adjacent to wall must start wall-climb up.");
        });

        // Wait for magboots climb do-after (0.9s = ~30 ticks at 30 Hz).
        // FTL startup (0.1s) + travel (0.2s) + DefaultArrivalTime (5s) = ~5.3s (~160 ticks at 30 Hz).
        await Pair.RunTicksSync(210);

        await server.WaitAssertion(() =>
        {
            Assert.That(entMan.GetComponent<TransformComponent>(player).MapUid, Is.EqualTo(map1Uid),
                "Magboots wall climb do-after must move player onto Deck +1.");

            // Now test Req 4e: Cross-Z click-drag from Deck +1 onto climbable Table on Deck 0!
            xformSys.SetCoordinates(player, new EntityCoordinates(grid1Uid, new Vector2(3.5f, 2.5f)));
            Assert.That(zMove.IsCrossZClimbDownCandidate(player, player, tableLower), Is.True,
                "Standing on Deck +1 next to open cutout above a Table on Deck 0 must allow cross-Z drag-down.");

            var dragEv = new DragDropTargetEvent(player, player);
            entMan.EventBus.RaiseLocalEvent(tableLower, ref dragEv);
            Assert.That(dragEv.Handled, Is.True, "Cross-Z DragDropTargetEvent onto Table below must initiate climb-down.");
        });

        // Wait for slow climb-down do-after (1.5s = 45 ticks; use 60 ticks for comfortable margin).
        await Pair.RunTicksSync(60);

        await server.WaitAssertion(() =>
        {
            Assert.Multiple(() =>
            {
                Assert.That(entMan.GetComponent<TransformComponent>(player).MapUid, Is.EqualTo(map0Uid),
                    "Slow cross-Z drag-down onto Table below must land player safely on Deck 0.");
                Assert.That(entMan.GetComponent<ZPhysicsComponent>(player).DecksFallen, Is.EqualTo(0));
            });

            // --- 5) Req 4d: Gravity + climbed onto Table + Looking Up -> click Deck +1 tile to climb up! ---
            inventory.TryUnequip(player, "shoes", force: true); // remove magboots so only climb-support can climb up
            var climbComp = entMan.EnsureComponent<ClimbingComponent>(player);
            climbComp.IsClimbing = true;
            entMan.Dirty(player, climbComp);
            xformSys.SetCoordinates(player, new EntityCoordinates(grid0Uid, new Vector2(2.5f, 2.5f)));

            var lookUpComp = entMan.GetComponent<ZLookUpComponent>(player);
            Assert.That(zLookUp.SetLookUp((player, lookUpComp), true, notify: false), Is.True);

            var targetUpperTile = new EntityCoordinates(grid1Uid, new Vector2(3.5f, 2.5f));
            Assert.That(zMove.TryStartSupportClimbUp(player, targetUpperTile), Is.True,
                "Climbing onto a Table while Looking Up must allow climbing up to an adjacent Deck +1 tile.");
        });

        // Wait for support climb-up do-after (0.9s).
        // FTL startup (0.1s) + travel (0.2s) + DefaultArrivalTime (5s) = ~5.3s (~160 ticks at 30 Hz).
        await Pair.RunTicksSync(210);

        await server.WaitAssertion(() =>
        {
            Assert.That(entMan.GetComponent<TransformComponent>(player).MapUid, Is.EqualTo(map1Uid),
                "Support climb-up do-after must hoist player onto the clicked Deck +1 tile.");
        });
    }

    /// <summary>
    /// Req 7 (Multi-Z open-space throwing stops &amp; drops below),
    /// Req 8 (Heavy falling item crush &amp; stun scaling: water/fuel tank lethal, wrench conditional on helmet &amp; Z-levels, grenade/bullet 0 stun),
    /// Req 9 (Ladder 3-tile wall-clipped preview + cross-Z shooting &amp; throwing).
    /// </summary>
    [Test]
    public async Task TestOpenSpaceThrowHeavyFallingImpactAndLadderPeekShootThrow()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var xformSys = server.System<SharedTransformSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var handsSys = server.System<HandsSystem>();
        var fallImpactSys = server.System<ServerZFallingImpactSystem>();
        var ladderSys = server.System<SharedZLadderSystem>();
        var gunSys = server.System<GunSystem>();
        var inventory = server.System<InventorySystem>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        EntityUid mapNeg1Uid = default;
        EntityUid map0Uid = default;
        EntityUid map1Uid = default;
        MapId mapNeg1Id = default;
        MapId map0Id = default;
        MapId map1Id = default;
        EntityUid gridNeg1Uid = default;
        EntityUid grid0Uid = default;
        EntityUid grid1Uid = default;
        EntityUid thrownOpenSpaceWrench = default;
        EntityUid tankVictim = default;
        EntityUid grenadeVictim = default;
        EntityUid ladderThrownItem = default;

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;
            var openSpaceId = tileDefMan["OpenSpace"].TileId;

            var net = zLevels.CreateZNetwork();
            mapNeg1Uid = zLevels.EnsureMapAtDepth(net.Owner, -1, "Combat Deck -1").Owner;
            map0Uid = zLevels.EnsureMapAtDepth(net.Owner, 0, "Combat Deck 0").Owner;
            map1Uid = zLevels.EnsureMapAtDepth(net.Owner, 1, "Combat Deck +1").Owner;
            mapNeg1Id = entMan.GetComponent<MapComponent>(mapNeg1Uid).MapId;
            map0Id = entMan.GetComponent<MapComponent>(map0Uid).MapId;
            map1Id = entMan.GetComponent<MapComponent>(map1Uid).MapId;

            var gNeg1 = mapSys.CreateGridEntity(mapNeg1Id);
            var g0 = mapSys.CreateGridEntity(map0Id);
            var g1 = mapSys.CreateGridEntity(map1Id);
            gridNeg1Uid = gNeg1.Owner;
            grid0Uid = g0.Owner;
            grid1Uid = g1.Owner;

            foreach (var g in new[] { gNeg1, g0, g1 })
            {
                var grav = entMan.EnsureComponent<GravityComponent>(g.Owner);
                grav.Enabled = true;
                grav.Inherent = true;
                for (var x = 0; x < 16; x++)
                    for (var y = 0; y < 16; y++)
                        mapSys.SetTile(g.Owner, g.Comp, new Vector2i(x, y), new Tile(platingId));
            }

            // Open-space hole at (6, 3) on Deck 0 (for Req 7 throw test)
            mapSys.SetTile(grid0Uid, g0.Comp, new Vector2i(6, 3), new Tile(openSpaceId));
            // Open-space drop holes on Deck +1 at (10, 3) and (12, 3) (for Req 8 live tank & grenade drops)
            mapSys.SetTile(grid1Uid, g1.Comp, new Vector2i(10, 3), new Tile(openSpaceId));
            mapSys.SetTile(grid1Uid, g1.Comp, new Vector2i(12, 3), new Tile(openSpaceId));

            var asm = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: false, name: "ThrowImpactStation");
            zLevels.AttachDeckGrid(asm.Owner, gridNeg1Uid, -1);
            zLevels.AttachDeckGrid(asm.Owner, grid0Uid, 0, makeMaster: true);
            zLevels.AttachDeckGrid(asm.Owner, grid1Uid, 1);

            // --- Part A: Req 8 generalized impact profile verification ---
            var probeWrench = entMan.SpawnEntity("Wrench", new EntityCoordinates(grid0Uid, new Vector2(1.5f, 1.5f)));
            var probeGrenade = entMan.SpawnEntity("ExGrenade", new EntityCoordinates(grid0Uid, new Vector2(1.5f, 1.5f)));
            var probeBullet = entMan.SpawnEntity("BulletPistol", new EntityCoordinates(grid0Uid, new Vector2(1.5f, 1.5f)));
            var probeWaterTank = entMan.SpawnEntity("WaterTank", new EntityCoordinates(grid0Uid, new Vector2(1.5f, 1.5f)));
            var probeFuelTank = entMan.SpawnEntity("WeldingFuelTank", new EntityCoordinates(grid0Uid, new Vector2(1.5f, 1.5f)));

            var grenadeMass = fallImpactSys.ComputeEffectiveFallingMassKg(probeGrenade);
            var bulletMass = fallImpactSys.ComputeEffectiveFallingMassKg(probeBullet);
            var wrenchMass = fallImpactSys.ComputeEffectiveFallingMassKg(probeWrench);
            var waterTankMass = fallImpactSys.ComputeEffectiveFallingMassKg(probeWaterTank);
            var fuelTankMass = fallImpactSys.ComputeEffectiveFallingMassKg(probeFuelTank);

            var wrenchNoHelm1 = ServerZFallingImpactSystem.ComputeImpactProfile(wrenchMass, 1, hasHelmet: false);
            var wrenchNoHelm2 = ServerZFallingImpactSystem.ComputeImpactProfile(wrenchMass, 2, hasHelmet: false);
            var wrenchNoHelm3 = ServerZFallingImpactSystem.ComputeImpactProfile(wrenchMass, 3, hasHelmet: false);
            var wrenchWithHelm1 = ServerZFallingImpactSystem.ComputeImpactProfile(wrenchMass, 1, hasHelmet: true);
            var waterTankProfile1 = ServerZFallingImpactSystem.ComputeImpactProfile(waterTankMass, 1, hasHelmet: false);
            var fuelTankProfile1 = ServerZFallingImpactSystem.ComputeImpactProfile(fuelTankMass, 1, hasHelmet: false);

            Assert.Multiple(() =>
            {
                Assert.That(grenadeMass, Is.EqualTo(0f), "Simple grenade must be exempt (0 stun).");
                Assert.That(bulletMass, Is.EqualTo(0f), "Bullet must be exempt (0 stun).");
                Assert.That(wrenchNoHelm1.StunChance, Is.GreaterThan(0f).And.LessThan(wrenchNoHelm2.StunChance));
                Assert.That(wrenchNoHelm2.StunChance, Is.LessThan(wrenchNoHelm3.StunChance),
                    "Wrench stun chance without helmet must scale upward with Z-levels fallen.");
                Assert.That(wrenchWithHelm1.StunChance, Is.EqualTo(0f),
                    "Protective helmet must prevent wrench-class falling stun.");
                Assert.That(waterTankProfile1.IsHeavyLethal, Is.True);
                Assert.That(waterTankProfile1.HeadBluntDamage, Is.GreaterThanOrEqualTo(100f),
                    "Water tank falling from above must inflict lethal crush damage.");
                Assert.That(fuelTankProfile1.IsHeavyLethal, Is.True);
                Assert.That(fuelTankProfile1.HeadBluntDamage, Is.GreaterThanOrEqualTo(100f),
                    "Fuel tank falling from above must inflict lethal crush damage.");
            });

            // Verify helmet detection distinguishes real helmet vs bare head.
            var helmetTestMob = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(grid0Uid, new Vector2(1.5f, 10.5f)));
            Assert.That(fallImpactSys.HasProtectiveHelmet(helmetTestMob, out _), Is.False);
            var helmet = entMan.SpawnEntity("ClothingHeadHelmetBasic", new EntityCoordinates(grid0Uid, new Vector2(1.5f, 10.5f)));
            Assert.That(inventory.TryEquip(helmetTestMob, helmet, "head", force: true), Is.True);
            Assert.That(fallImpactSys.HasProtectiveHelmet(helmetTestMob, out _), Is.True);

            // Live drop: WaterTank from Deck +1 onto MobHumanOxyd at (10, 3) on Deck 0; ExGrenade onto (12, 3)
            tankVictim = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(grid0Uid, new Vector2(10.5f, 3.5f)));
            grenadeVictim = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(grid0Uid, new Vector2(12.5f, 3.5f)));

            var fallingTank = entMan.SpawnEntity("WaterTank", new EntityCoordinates(grid1Uid, new Vector2(10.5f, 3.5f)));
            entMan.EnsureComponent<ActiveZPhysicsComponent>(fallingTank);
            var fallingGrenade = entMan.SpawnEntity("ExGrenade", new EntityCoordinates(grid1Uid, new Vector2(12.5f, 3.5f)));
            entMan.EnsureComponent<ActiveZPhysicsComponent>(fallingGrenade);

            // --- Part B: Req 7 Multi-Z throwing onto open-space tile at (6, 3) ---
            var thrower = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(grid0Uid, new Vector2(3.5f, 3.5f)));
            thrownOpenSpaceWrench = entMan.SpawnEntity("Wrench", new EntityCoordinates(grid0Uid, new Vector2(3.5f, 3.5f)));
            Assert.That(handsSys.TryPickupAnyHand(thrower, thrownOpenSpaceWrench), Is.True);
            Assert.That(handsSys.ThrowHeldItem(thrower, new EntityCoordinates(grid0Uid, new Vector2(6.5f, 3.5f))), Is.True);
            Assert.That(entMan.HasComponent<ZThrowDropTargetComponent>(thrownOpenSpaceWrench), Is.True,
                "Throwing at an open-space tile above a lower deck must attach ZThrowDropTargetComponent.");

            // --- Part C: Req 9 Ladder 3-tile preview + cross-Z shoot & throw ---
            entMan.SpawnEntity("ZLadder", new EntityCoordinates(grid0Uid, new Vector2(6.5f, 10.5f)));
            entMan.SpawnEntity("ZLadder", new EntityCoordinates(grid1Uid, new Vector2(6.5f, 10.5f)));
            // Wall 2 tiles north on Deck +1 at (6, 12) to test wall-clipping of the 3-tile ladder preview!
            entMan.SpawnEntity("WallSolid", new EntityCoordinates(grid1Uid, new Vector2(6.5f, 12.5f)));

            var ladderActor = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(grid0Uid, new Vector2(6.5f, 10.5f)));

            Assert.That(ladderSys.TryGetActiveLadderPreview(ladderActor, out var preview), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(preview.TargetMapId, Is.EqualTo(map1Id));
                Assert.That(preview.Radius, Is.EqualTo(3.0f).Within(0.01f));

                // Click 1.5 tiles east inside 3-tile preview -> resolves onto Deck +1!
                Assert.That(ladderSys.TryResolveCursorThroughLadderPreview(
                    ladderActor,
                    new MapCoordinates(new Vector2(8.0f, 10.5f), map0Id),
                    out var resolvedEast), Is.True);
                Assert.That(resolvedEast.MapId, Is.EqualTo(map1Id));

                // Click 2.5 tiles north BEHIND WallSolid at (6, 12) -> blocked by wall!
                Assert.That(ladderSys.TryResolveCursorThroughLadderPreview(
                    ladderActor,
                    new MapCoordinates(new Vector2(6.5f, 13.3f), map0Id),
                    out _), Is.False,
                    "Ladder preview must clip against walls on the adjacent deck.");

                // Click directly on ladder center OR outer corner of the 1x1 ladder tile -> does NOT remap so clicking ladder still climbs it!
                Assert.That(ladderSys.TryResolveCursorThroughLadderPreview(
                    ladderActor,
                    new MapCoordinates(new Vector2(6.5f, 10.5f), map0Id),
                    out _), Is.False);
                Assert.That(ladderSys.TryResolveCursorThroughLadderPreview(
                    ladderActor,
                    new MapCoordinates(new Vector2(6.92f, 10.92f), map0Id),
                    out _), Is.False,
                    "Clicking anywhere on the 1x1 ladder tile outside combat mode must stay on the local deck.");
                Assert.That(ladderSys.IsWithinLadderShootZone(preview, new Vector2(7.5f, 10.5f)), Is.True,
                    "Cardinal neighbor inside 3x3 must lie within the ladder shooting ring.");
                Assert.That(ladderSys.IsWithinLadderShootZone(preview, new Vector2(7.5f, 11.5f)), Is.True,
                    "Diagonal neighbor inside 3x3 must lie within the ladder shooting ring.");
                Assert.That(ladderSys.IsWithinLadderShootZone(preview, new Vector2(8.5f, 10.5f)), Is.False,
                    "Tile 2 meters away must lie outside the 3x3 ladder shooting ring.");
            });

            // Cross-Z throw through ladder onto Deck +1 at (8.5, 10.5)!
            ladderThrownItem = entMan.SpawnEntity("Wrench", new EntityCoordinates(grid0Uid, new Vector2(6.5f, 10.5f)));
            Assert.That(handsSys.TryPickupAnyHand(ladderActor, ladderThrownItem), Is.True);
            Assert.That(handsSys.ThrowHeldItem(ladderActor, new EntityCoordinates(grid1Uid, new Vector2(8.5f, 10.5f))), Is.True);
            Assert.That(entMan.GetComponent<TransformComponent>(ladderThrownItem).MapUid, Is.EqualTo(map1Uid),
                "Throwing through the ladder preview must launch the item onto the adjacent deck.");

            // Cross-Z shoot through ladder onto Deck +1 inside the 3x3 shooting ring!
            var pistol = entMan.SpawnEntity("WeaponPistolMk58", new EntityCoordinates(grid0Uid, new Vector2(6.5f, 10.5f)));
            var bulletAmmo = entMan.SpawnEntity("BulletPistol", new EntityCoordinates(grid0Uid, new Vector2(6.5f, 10.5f)));
            var gunComp = entMan.GetComponent<GunComponent>(pistol);
            gunSys.Shoot(
                (pistol, gunComp),
                bulletAmmo,
                entMan.GetComponent<TransformComponent>(ladderActor).Coordinates,
                new EntityCoordinates(grid1Uid, new Vector2(7.5f, 10.5f)),
                out _,
                user: ladderActor);

            Assert.That(entMan.GetComponent<TransformComponent>(bulletAmmo).MapUid, Is.EqualTo(map1Uid),
                "Shooting inside the 3x3 ladder shooting ring must originate the bullet on the adjacent deck.");
        });

        // Simulate ~2 seconds (60 ticks) for the open-space throw & falling tank/grenade to impact!
        await Pair.RunTicksSync(65);

        await server.WaitAssertion(() =>
        {
            Assert.Multiple(() =>
            {
                // Req 7: wrench thrown at open-space (6, 3) dropped onto Deck -1 near (6, 3)!
                var wrenchXform = entMan.GetComponent<TransformComponent>(thrownOpenSpaceWrench);
                Assert.That(wrenchXform.MapUid, Is.EqualTo(mapNeg1Uid),
                    "Item thrown at an open-space tile must drop cleanly onto the Z-level below.");
                var wrenchWorld = xformSys.GetWorldPosition(wrenchXform);
                Assert.That(Vector2.Distance(wrenchWorld, new Vector2(6.5f, 3.5f)), Is.LessThan(1.6f),
                    "Open-space throw should stop at the open-space target rather than sailing far past.");

                // Req 8: WaterTank dealt lethal Head blunt damage and stunned victim; ExGrenade dealt 0 stun!
                var tankVictimDmg = entMan.GetComponent<OxydDamageableComponent>(tankVictim);
                Assert.That(tankVictimDmg.TotalDamage, Is.GreaterThanOrEqualTo(95f),
                    "Falling WaterTank from Deck +1 must inflict heavy/lethal damage to victim below.");
                Assert.That(entMan.HasComponent<StunnedComponent>(tankVictim) ||
                            entMan.HasComponent<KnockedDownComponent>(tankVictim), Is.True,
                    "Falling WaterTank must stun/knock down victim below.");

                Assert.That(entMan.HasComponent<StunnedComponent>(grenadeVictim), Is.False,
                    "Falling ExGrenade must NOT stun victim.");
            });
        });
    }

    /// <summary>
    /// Req 10 (Stairs teleport/pass bullets instead of absorbing them),
    /// Req 11 (4-entity offset staircase: ZStairStepUp + ZStairLower on Z=0, offset +1 tile ZStairUpper + ZStairStepDown on Z=1;
    ///         directly stacked tele tiles must NOT link),
    /// Req 12 (Adjacent side-by-side stairs merge into ONE compound vision polygon &amp; unified picking).
    /// </summary>
    [Test]
    public async Task TestStairBulletTeleportThreeTileStairsAndCompoundVisionPolygon()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var xformSys = server.System<SharedTransformSystem>();
        var physSys = server.System<SharedPhysicsSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var stairSys = server.System<SharedZStairSystem>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        EntityUid map0Uid = default;
        EntityUid map1Uid = default;
        MapId map0Id = default;
        MapId map1Id = default;
        EntityUid grid0Uid = default;
        EntityUid grid1Uid = default;
        EntityUid walkerOnStepUp = default;
        EntityUid walkerOnStepDown = default;
        EntityUid bulletUpStair = default;
        EntityUid bulletDownStair = default;

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;
            var stairwellId = tileDefMan["StairwellOpen"].TileId;

            var net = zLevels.CreateZNetwork();
            map0Uid = zLevels.EnsureMapAtDepth(net.Owner, 0, "Stair Test Deck 0").Owner;
            map1Uid = zLevels.EnsureMapAtDepth(net.Owner, 1, "Stair Test Deck +1").Owner;
            map0Id = entMan.GetComponent<MapComponent>(map0Uid).MapId;
            map1Id = entMan.GetComponent<MapComponent>(map1Uid).MapId;

            var g0 = mapSys.CreateGridEntity(map0Id);
            var g1 = mapSys.CreateGridEntity(map1Id);
            grid0Uid = g0.Owner;
            grid1Uid = g1.Owner;

            foreach (var g in new[] { g0, g1 })
            {
                var grav = entMan.EnsureComponent<GravityComponent>(g.Owner);
                grav.Enabled = true;
                grav.Inherent = true;
                for (var x = 0; x < 16; x++)
                    for (var y = 0; y < 16; y++)
                        mapSys.SetTile(g.Owner, g.Comp, new Vector2i(x, y), new Tile(platingId));
            }

            // Double-wide side-by-side stacked staircases:
            //   Deck 0: ZStairStepUp (5..6, 5) + ZStairLower (5..6, 6)
            //   Deck +1: ZStairUpper (5..6, 6) [StairwellOpen] + ZStairStepDown (5..6, 7)
            // Isolated stacked staircase at x=10: (10, 5..6) on Deck 0 <-> (10, 6..7) on Deck +1
            // East-ascending stacked staircase at (3, 12)
            mapSys.SetTile(grid1Uid, g1.Comp, new Vector2i(5, 6), new Tile(stairwellId));
            mapSys.SetTile(grid1Uid, g1.Comp, new Vector2i(6, 6), new Tile(stairwellId));
            mapSys.SetTile(grid1Uid, g1.Comp, new Vector2i(10, 6), new Tile(stairwellId));
            mapSys.SetTile(grid1Uid, g1.Comp, new Vector2i(3, 12), new Tile(stairwellId));

            var asm = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: false, name: "CompoundStairStation");
            zLevels.AttachDeckGrid(asm.Owner, grid0Uid, 0, makeMaster: true);
            zLevels.AttachDeckGrid(asm.Owner, grid1Uid, 1);

            var stairLeft = entMan.SpawnAttachedTo("ZStairLower", new EntityCoordinates(grid0Uid, new Vector2(5.5f, 6.5f)), rotation: Angle.Zero);
            var stairRight = entMan.SpawnAttachedTo("ZStairLower", new EntityCoordinates(grid0Uid, new Vector2(6.5f, 6.5f)), rotation: Angle.Zero);
            var stairIsolated = entMan.SpawnAttachedTo("ZStairLower", new EntityCoordinates(grid0Uid, new Vector2(10.5f, 6.5f)), rotation: Angle.Zero);

            var stairLeftUpper = entMan.SpawnAttachedTo("ZStairUpper", new EntityCoordinates(grid1Uid, new Vector2(5.5f, 6.5f)), rotation: Angle.FromDegrees(180));
            var stairRightUpper = entMan.SpawnAttachedTo("ZStairUpper", new EntityCoordinates(grid1Uid, new Vector2(6.5f, 6.5f)), rotation: Angle.FromDegrees(180));
            var stairIsolatedUpper = entMan.SpawnAttachedTo("ZStairUpper", new EntityCoordinates(grid1Uid, new Vector2(10.5f, 6.5f)), rotation: Angle.FromDegrees(180));

            // Stacked pair at (13, 6) WITHOUT an open tile between them (solid plating on Deck +1) MUST NOT link!
            var blockedLower = entMan.SpawnAttachedTo("ZStairLower", new EntityCoordinates(grid0Uid, new Vector2(13.5f, 6.5f)), rotation: Angle.Zero);
            var blockedUpper = entMan.SpawnAttachedTo("ZStairUpper", new EntityCoordinates(grid1Uid, new Vector2(13.5f, 6.5f)), rotation: Angle.FromDegrees(180));

            // East-ascending stacked staircase: lower entered from West (270°) at (3, 12) <-> upper entered from East (90°) at (3, 12)
            var eastLower = entMan.SpawnAttachedTo("ZStairLower", new EntityCoordinates(grid0Uid, new Vector2(3.5f, 12.5f)), rotation: Angle.FromDegrees(270));
            var eastUpper = entMan.SpawnAttachedTo("ZStairUpper", new EntityCoordinates(grid1Uid, new Vector2(3.5f, 12.5f)), rotation: Angle.FromDegrees(90));

            // --- Part A: 4-entity stacked staircase structure, entry-direction sprite rotation & open-tile linking ---
            var leftComp = entMan.GetComponent<ZStairComponent>(stairLeft);
            var leftUpperComp = entMan.GetComponent<ZStairComponent>(stairLeftUpper);
            var eastLowerComp = entMan.GetComponent<ZStairComponent>(eastLower);
            var eastUpperComp = entMan.GetComponent<ZStairComponent>(eastUpper);
            Assert.Multiple(() =>
            {
                Assert.That(leftComp.PairedStair, Is.EqualTo(stairLeftUpper),
                    "ZStairLower at (5, 6, Z=0) must pair with stacked ZStairUpper at (5, 6, Z=1) over open tile.");
                Assert.That(leftUpperComp.PairedStair, Is.EqualTo(stairLeft),
                    "ZStairUpper at (5, 6, Z=1) must pair back to ZStairLower at (5, 6, Z=0).");

                Assert.That(entMan.GetComponent<ZStairComponent>(blockedLower).PairedStair, Is.Null,
                    "Stacked stairs at (13, 6) separated by solid plating MUST NOT pair.");
                Assert.That(entMan.GetComponent<ZStairComponent>(blockedUpper).PairedStair, Is.Null,
                    "Upper stair over solid plating MUST NOT pair.");
                Assert.That(stairSys.TryGetUpwardStairPortal(
                    (blockedLower, entMan.GetComponent<ZStairComponent>(blockedLower)),
                    out _, out _, out _, out _, out _, out _), Is.False,
                    "Stair blocked by solid plating must not open an upward portal view.");

                Assert.That(leftComp.ApproachSteps.Count, Is.EqualTo(1),
                    "ZStairLower must automatically spawn 1 ZStairStepUp tile at -1 tile.");
                Assert.That(leftUpperComp.ApproachSteps.Count, Is.EqualTo(1),
                    "ZStairUpper must automatically spawn 1 ZStairStepDown tile at +1 tile.");

                var stepUpTile = mapSys.LocalToTile(grid0Uid, g0.Comp, entMan.GetComponent<TransformComponent>(leftComp.ApproachSteps[0]).Coordinates);
                var stepDownTile = mapSys.LocalToTile(grid1Uid, g1.Comp, entMan.GetComponent<TransformComponent>(leftUpperComp.ApproachSteps[0]).Coordinates);
                Assert.That(stepUpTile, Is.EqualTo(new Vector2i(5, 5)),
                    "ZStairStepUp for North-ascending stair at (5, 6) must occupy (5, 5) on Deck 0.");
                Assert.That(stepDownTile, Is.EqualTo(new Vector2i(5, 7)),
                    "ZStairStepDown for North-ascending upper stair at (5, 6) must occupy (5, 7) on Deck +1.");
                Assert.That(entMan.GetComponent<TransformComponent>(leftComp.ApproachSteps[0]).LocalRotation.GetCardinalDir(), Is.EqualTo(Direction.South));
                Assert.That(entMan.GetComponent<TransformComponent>(leftUpperComp.ApproachSteps[0]).LocalRotation.GetCardinalDir(), Is.EqualTo(Direction.North));

                // East-ascending staircase checks (entered from West on Deck 0, entered from East on Deck +1)
                Assert.That(eastLowerComp.PairedStair, Is.EqualTo(eastUpper),
                    "East-ascending ZStairLower (entered West 270°) at (3, 12) must pair with stacked ZStairUpper (entered East 90°) at (3, 12).");
                Assert.That(eastUpperComp.PairedStair, Is.EqualTo(eastLower));
                Assert.That(eastLowerComp.ApproachSteps.Count, Is.EqualTo(1));
                Assert.That(eastUpperComp.ApproachSteps.Count, Is.EqualTo(1));
                Assert.That(mapSys.LocalToTile(grid0Uid, g0.Comp, entMan.GetComponent<TransformComponent>(eastLowerComp.ApproachSteps[0]).Coordinates),
                    Is.EqualTo(new Vector2i(2, 12)));
                Assert.That(mapSys.LocalToTile(grid1Uid, g1.Comp, entMan.GetComponent<TransformComponent>(eastUpperComp.ApproachSteps[0]).Coordinates),
                    Is.EqualTo(new Vector2i(4, 12)));
                Assert.That(entMan.GetComponent<TransformComponent>(eastLowerComp.ApproachSteps[0]).LocalRotation.GetCardinalDir(),
                    Is.EqualTo(Direction.West), "East-ascending ZStairStepUp sprite must face West (its entry direction).");
                Assert.That(entMan.GetComponent<TransformComponent>(eastUpperComp.ApproachSteps[0]).LocalRotation.GetCardinalDir(),
                    Is.EqualTo(Direction.East), "East-ascending ZStairStepDown sprite must face East (its entry direction).");
            });

            // Stand mob on ZStairStepUp (5, 5) on Deck 0 and another on ZStairStepDown (5, 7) on Deck +1:
            // neither non-teleport step may teleport entities early!
            walkerOnStepUp = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(grid0Uid, new Vector2(5.5f, 5.8f)));
            entMan.EnsureComponent<ActiveZPhysicsComponent>(walkerOnStepUp);
            walkerOnStepDown = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(grid1Uid, new Vector2(5.5f, 7.2f)));
            entMan.EnsureComponent<ActiveZPhysicsComponent>(walkerOnStepDown);

            // --- Part B: Req 12 (Adjacent stairs compound cleanly into ONE extended vision polygon) ---
            var candidates = new List<Entity<ZStairComponent>>
            {
                (stairLeft, leftComp),
                (stairRight, entMan.GetComponent<ZStairComponent>(stairRight)),
                (stairIsolated, entMan.GetComponent<ZStairComponent>(stairIsolated)),
            };
            var frustums = new List<StairPortalFrustum>();
            stairSys.BuildCompoundStairFrustums(candidates, new Vector2(6.0f, 4.0f), frustums);

            Assert.Multiple(() =>
            {
                Assert.That(frustums.Count, Is.EqualTo(2),
                    "2 side-by-side stairs + 1 isolated stair must produce 2 frustums (1 merged + 1 single), not 3.");

                var merged = frustums.First(f => f.StairCount == 2);
                var single = frustums.First(f => f.StairCount == 1);

                Assert.That(merged.OriginWorld.X, Is.EqualTo(6.0f).Within(0.05f),
                    "Compound frustum of stairs at x=5.5 and x=6.5 must center cleanly at x=6.0.");
                Assert.That(merged.HalfWidth, Is.GreaterThan(0.9f),
                    "Compound 2-wide frustum must extend across both stair tiles.");
                Assert.That(single.HalfWidth, Is.LessThan(0.6f));

                // Cursor right on the shared seam between the two stairs (x=6.0, y=8.0) must resolve to Deck +1!
                Assert.That(stairSys.TryResolveCursorThroughUpwardStairPortal(
                    new MapCoordinates(new Vector2(6.0f, 8.0f), map0Id),
                    new Vector2(6.0f, 4.0f),
                    out var seamResolved), Is.True);
                Assert.That(seamResolved.MapId, Is.EqualTo(map1Id));
            });

            // --- Part C: Req 10 (Bullets fired up/down offset stairs teleport cleanly instead of being absorbed) ---
            bulletUpStair = entMan.SpawnEntity("BulletPistol", new EntityCoordinates(grid0Uid, new Vector2(6.5f, 5.2f)));
            var bulletUpBody = entMan.GetComponent<PhysicsComponent>(bulletUpStair);
            physSys.SetLinearVelocity(bulletUpStair, new Vector2(0f, 14f), body: bulletUpBody);

            bulletDownStair = entMan.SpawnEntity("BulletPistol", new EntityCoordinates(grid1Uid, new Vector2(10.5f, 8.8f)));
            var bulletDownBody = entMan.GetComponent<PhysicsComponent>(bulletDownStair);
            physSys.SetLinearVelocity(bulletDownStair, new Vector2(0f, -14f), body: bulletDownBody);
        });

        await Pair.RunTicksSync(12);

        await server.WaitAssertion(() =>
        {
            Assert.Multiple(() =>
            {
                // Non-teleport approach steps must never teleport early!
                Assert.That(entMan.GetComponent<TransformComponent>(walkerOnStepUp).MapUid, Is.EqualTo(map0Uid),
                    "ZStairStepUp must NOT teleport entities before reaching ZStairLower.");
                Assert.That(entMan.GetComponent<ZPhysicsComponent>(walkerOnStepUp).LocalPosition, Is.GreaterThan(0.25f).And.LessThan(0.55f),
                    "ZStairStepUp must smoothly elevate LocalPosition along the lower ramp.");
                Assert.That(entMan.GetComponent<TransformComponent>(walkerOnStepDown).MapUid, Is.EqualTo(map1Uid),
                    "ZStairStepDown must NOT teleport entities before reaching ZStairUpper.");

                // Req 10: Bullets fired UP and DOWN linked offset stairs teleport cleanly onto the paired deck!
                Assert.That(entMan.Deleted(bulletUpStair), Is.False,
                    "Stairs must NOT absorb upward projectiles entering them.");
                Assert.That(entMan.GetComponent<TransformComponent>(bulletUpStair).MapUid, Is.EqualTo(map1Uid),
                    "Projectile fired up linked offset stairs must teleport onto Deck +1.");
                Assert.That(entMan.GetComponent<PhysicsComponent>(bulletUpStair).LinearVelocity.Y, Is.GreaterThan(5f),
                    "Teleported upward projectile must preserve its velocity on Deck +1.");

                Assert.That(entMan.Deleted(bulletDownStair), Is.False,
                    "Stairs must NOT absorb downward projectiles entering them.");
                Assert.That(entMan.GetComponent<TransformComponent>(bulletDownStair).MapUid, Is.EqualTo(map0Uid),
                    "Projectile fired down linked offset stairs must teleport onto Deck 0.");
                Assert.That(entMan.GetComponent<PhysicsComponent>(bulletDownStair).LinearVelocity.Y, Is.LessThan(-5f),
                    "Teleported downward projectile must preserve its velocity on Deck 0.");
            });
        });
    }
}
