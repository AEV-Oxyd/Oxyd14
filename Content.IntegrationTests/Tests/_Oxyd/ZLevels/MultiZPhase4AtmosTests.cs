#nullable enable
using System.Linq;
using System.Numerics;
using Content.IntegrationTests.Fixtures;
using Content.Server._Oxyd.ZLevels.Systems;
using Content.Server.Atmos.EntitySystems;
using Content.Server.NodeContainer.Nodes;
using Content.Shared.Atmos;
using Content.Shared.Atmos.Components;
using Content.Shared.Light.Components;
using Content.Shared.NodeContainer;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;

namespace Content.IntegrationTests.Tests._Oxyd.ZLevels;

[TestFixture]
public sealed partial class MultiZPhase4AtmosTests : GameTest
{
    public override PoolSettings PoolSettings => new()
    {
        Dirty = true,
    };

    [Test]
    public async Task TestCrossDeckEqualizationAndOutsideWorldRoofBreach()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var atmos = server.System<AtmosphereSystem>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        EntityUid map0Uid = default;
        EntityUid map1Uid = default;
        EntityUid map2Uid = default;
        EntityUid grid0Uid = default;
        EntityUid grid1Uid = default;
        EntityUid grid2Uid = default;

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;

            var net = zLevels.CreateZNetwork();
            map0Uid = zLevels.EnsureMapAtDepth(net.Owner, 0, "Deck 0").Owner;
            map1Uid = zLevels.EnsureMapAtDepth(net.Owner, 1, "Deck +1").Owner;
            map2Uid = zLevels.EnsureMapAtDepth(net.Owner, 2, "Deck +2 Roof").Owner;

            var grid0 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map0Uid).MapId);
            var grid1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map1Uid).MapId);
            var grid2 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map2Uid).MapId);
            grid0Uid = grid0.Owner;
            grid1Uid = grid1.Owner;
            grid2Uid = grid2.Owner;

            // Build enclosed 5x5 rooms on Deck 0 and Deck +1, roofed strictly by solid Plating floor tiles on Deck +2 (no RoofComponent!)
            for (var x = 0; x < 5; x++)
            {
                for (var y = 0; y < 5; y++)
                {
                    mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(x, y), new Tile(platingId));
                    mapSys.SetTile(grid1Uid, grid1.Comp, new Vector2i(x, y), new Tile(platingId));
                    mapSys.SetTile(grid2Uid, grid2.Comp, new Vector2i(x, y), new Tile(platingId));

                    var isEdge = x == 0 || y == 0 || x == 4 || y == 4;
                    if (isEdge)
                    {
                        entMan.SpawnEntity("WallSolid", new EntityCoordinates(grid0Uid, new Vector2(x + 0.5f, y + 0.5f)));
                        entMan.SpawnEntity("WallSolid", new EntityCoordinates(grid1Uid, new Vector2(x + 0.5f, y + 0.5f)));
                    }
                }
            }

            // Bind into MultiZGrid assembly (Deck 0 = MasterDeck)
            var assembly = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: false, name: "AtmosStation");
            zLevels.AttachDeckGrid(assembly.Owner, grid0Uid, 0, makeMaster: true);
            zLevels.AttachDeckGrid(assembly.Owner, grid1Uid, 1);
            zLevels.AttachDeckGrid(assembly.Owner, grid2Uid, 2);

            Assert.Multiple(() =>
            {
                Assert.That(entMan.HasComponent<RoofComponent>(grid0Uid), Is.False);
                Assert.That(entMan.HasComponent<ImplicitRoofComponent>(grid0Uid), Is.False);
                Assert.That(entMan.HasComponent<RoofComponent>(grid1Uid), Is.False);
                Assert.That(entMan.HasComponent<ImplicitRoofComponent>(grid1Uid), Is.False);
                Assert.That(entMan.HasComponent<RoofComponent>(grid2Uid), Is.False);
                Assert.That(entMan.HasComponent<ImplicitRoofComponent>(grid2Uid), Is.False);
            });
        });

        // Allow initial revalidation ticks
        await Pair.RunTicksSync(30);

        await server.WaitAssertion(() =>
        {
            // Pressurize Deck 0 interior with high-pressure Oxygen (~200 kPa), keep Deck +1 interior near-vacuum (0 moles)
            for (var x = 1; x <= 3; x++)
            {
                for (var y = 1; y <= 3; y++)
                {
                    var mix0 = atmos.GetTileMixture(grid0Uid, map0Uid, new Vector2i(x, y), excite: true);
                    Assert.That(mix0, Is.Not.Null);
                    mix0!.Clear();
                    mix0.AdjustMoles(Gas.Oxygen, Atmospherics.MolesCellStandard * 2f);
                    mix0.Temperature = Atmospherics.T20C;

                    var mix1 = atmos.GetTileMixture(grid1Uid, map1Uid, new Vector2i(x, y), excite: true);
                    Assert.That(mix1, Is.Not.Null);
                    mix1!.Clear();
                    mix1.Temperature = Atmospherics.T20C;
                }
            }
        });

        await Pair.RunTicksSync(40);

        await server.WaitAssertion(() =>
        {
            // Airtight steel floor between Deck +1 and Deck 0 must keep Deck +1 sealed at 0 moles!
            var mix0 = atmos.GetTileMixture(grid0Uid, map0Uid, new Vector2i(2, 2));
            var mix1 = atmos.GetTileMixture(grid1Uid, map1Uid, new Vector2i(2, 2));
            Assert.Multiple(() =>
            {
                Assert.That(mix0!.TotalMoles, Is.GreaterThan(Atmospherics.MolesCellStandard * 1.5f),
                    "Deck 0 should remain pressurized while Deck +1 floor is airtight.");
                Assert.That(mix1!.TotalMoles, Is.LessThan(1f),
                    "Deck +1 must stay sealed from Deck 0 while airtight plating separates them.");
                Assert.That(atmos.GetAllMixtures(grid1Uid).Any(), Is.True);
            });

            // Now breach Deck +1's center floor tile (2, 2) to OpenSpace -> 3D vertical equalization!
            var openSpaceId = tileDefMan["OpenSpace"].TileId;
            var grid1Comp = entMan.GetComponent<MapGridComponent>(grid1Uid);
            mapSys.SetTile(grid1Uid, grid1Comp, new Vector2i(2, 2), new Tile(openSpaceId));
        });

        await Pair.RunTicksSync(140);

        await server.WaitAssertion(() =>
        {
            var mix0 = atmos.GetTileMixture(grid0Uid, map0Uid, new Vector2i(2, 2));
            var mix1 = atmos.GetTileMixture(grid1Uid, map1Uid, new Vector2i(2, 2));
            var mix1Side = atmos.GetTileMixture(grid1Uid, map1Uid, new Vector2i(1, 2));
            Assert.Multiple(() =>
            {
                Assert.That(mix1!.TotalMoles, Is.GreaterThan(Atmospherics.MolesCellStandard * 0.6f),
                    "Breaching Deck +1 floor to OpenSpace must equalize gas upward from Deck 0.");
                Assert.That(mix1Side!.TotalMoles, Is.GreaterThan(Atmospherics.MolesCellStandard * 0.5f),
                    "Gas flowing vertically into Deck +1 must spread horizontally across Deck +1.");
                Assert.That(MathF.Abs(mix0!.Pressure - mix1.Pressure), Is.LessThan(20f),
                    "Deck 0 and Deck +1 pressures should equalize across the open stairwell/cutout.");
            });

            // Now remove Deck +2's roof floor tile at (2, 2) -> exposes Deck +1 (and Deck 0) directly to outer space!
            var grid2Comp = entMan.GetComponent<MapGridComponent>(grid2Uid);
            mapSys.SetTile(grid2Uid, grid2Comp, new Vector2i(2, 2), Tile.Empty);
        });

        await Pair.RunTicksSync(450);

        await server.WaitAssertion(() =>
        {
            var mix0 = atmos.GetTileMixture(grid0Uid, map0Uid, new Vector2i(2, 2));
            var mix1 = atmos.GetTileMixture(grid1Uid, map1Uid, new Vector2i(2, 2));
            Assert.Multiple(() =>
            {
                Assert.That(mix1!.Pressure, Is.LessThan(20f),
                    "Removing Deck +2's floor tile above Deck +1 in space must vent Deck +1 to space MapAtmosphere.");
                Assert.That(mix0!.Pressure, Is.LessThan(30f),
                    "3D vertical decompression through open floor must also vent Deck 0 through Deck +2's roof breach.");
            });
        });
    }

    [Test]
    public async Task TestPlanetaryAmbientOutsideWorldAndVerticalPipeNet()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var atmos = server.System<AtmosphereSystem>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        EntityUid map0Uid = default;
        EntityUid map1Uid = default;
        EntityUid map2Uid = default;
        EntityUid grid0Uid = default;
        EntityUid grid1Uid = default;
        EntityUid grid2Uid = default;
        EntityUid pipe0Uid = default;
        EntityUid pipe1Uid = default;

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;
            var openSpaceId = tileDefMan["OpenSpace"].TileId;

            var net = zLevels.CreateZNetwork();
            map0Uid = zLevels.EnsureMapAtDepth(net.Owner, 0, "Planet Ground").Owner;
            map1Uid = zLevels.EnsureMapAtDepth(net.Owner, 1, "Planet Upper").Owner;
            map2Uid = zLevels.EnsureMapAtDepth(net.Owner, 2, "Planet Roof").Owner;

            // Give planetary MapAtmosphere (~101.3 kPa Nitrogen/Oxygen) to all maps
            var planetMix = new GasMixture(Atmospherics.CellVolume) { Temperature = Atmospherics.T20C };
            planetMix.AdjustMoles(Gas.Nitrogen, Atmospherics.MolesCellStandard * 0.79f);
            planetMix.AdjustMoles(Gas.Oxygen, Atmospherics.MolesCellStandard * 0.21f);
            atmos.SetMapAtmosphere(map0Uid, false, planetMix.Clone());
            atmos.SetMapAtmosphere(map1Uid, false, planetMix.Clone());
            atmos.SetMapAtmosphere(map2Uid, false, planetMix.Clone());

            var grid0 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map0Uid).MapId);
            var grid1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map1Uid).MapId);
            var grid2 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map2Uid).MapId);
            grid0Uid = grid0.Owner;
            grid1Uid = grid1.Owner;
            grid2Uid = grid2.Owner;

            // Deck +2 has a physical Plating roof EXCEPT an open hole (no tile) at (2, 2) so planetary air flows into both decks!
            for (var x = 0; x < 5; x++)
            {
                for (var y = 0; y < 5; y++)
                {
                    mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(x, y), new Tile(platingId));
                    mapSys.SetTile(grid1Uid, grid1.Comp, new Vector2i(x, y),
                        (x == 2 && y == 2) || (x == 1 && y == 1) ? new Tile(openSpaceId) : new Tile(platingId));

                    if (!(x == 2 && y == 2))
                        mapSys.SetTile(grid2Uid, grid2.Comp, new Vector2i(x, y), new Tile(platingId));

                    var isEdge = x == 0 || y == 0 || x == 4 || y == 4;
                    if (isEdge)
                    {
                        entMan.SpawnEntity("WallSolid", new EntityCoordinates(grid0Uid, new Vector2(x + 0.5f, y + 0.5f)));
                        entMan.SpawnEntity("WallSolid", new EntityCoordinates(grid1Uid, new Vector2(x + 0.5f, y + 0.5f)));
                    }
                }
            }

            var assembly = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: false, name: "PlanetOutpost");
            zLevels.AttachDeckGrid(assembly.Owner, grid0Uid, 0, makeMaster: true);
            zLevels.AttachDeckGrid(assembly.Owner, grid1Uid, 1);
            zLevels.AttachDeckGrid(assembly.Owner, grid2Uid, 2);

            // Spawn aligned vertical gas pipes at (1, 1) on Deck 0 and Deck +1
            pipe0Uid = entMan.SpawnEntity("GasPipeVertical", new EntityCoordinates(grid0Uid, new Vector2(1.5f, 1.5f)));
            pipe1Uid = entMan.SpawnEntity("GasPipeVertical", new EntityCoordinates(grid1Uid, new Vector2(1.5f, 1.5f)));
        });

        await Pair.RunTicksSync(30);

        await server.WaitAssertion(() =>
        {
            // Evacuate interior tiles to vacuum so we verify planetary ambient outside air fills both decks!
            for (var x = 1; x <= 3; x++)
            {
                for (var y = 1; y <= 3; y++)
                {
                    atmos.GetTileMixture(grid0Uid, map0Uid, new Vector2i(x, y), excite: true)?.Clear();
                    atmos.GetTileMixture(grid1Uid, map1Uid, new Vector2i(x, y), excite: true)?.Clear();
                }
            }
        });

        await Pair.RunTicksSync(400);

        await server.WaitAssertion(() =>
        {
            var mix0 = atmos.GetTileMixture(grid0Uid, map0Uid, new Vector2i(2, 2));
            var mix1 = atmos.GetTileMixture(grid1Uid, map1Uid, new Vector2i(2, 2));

            var node0 = (PipeNode) entMan.GetComponent<NodeContainerComponent>(pipe0Uid).Nodes["pipe"];
            var node1 = (PipeNode) entMan.GetComponent<NodeContainerComponent>(pipe1Uid).Nodes["pipe"];

            Assert.Multiple(() =>
            {
                Assert.That(mix1!.Pressure, Is.GreaterThan(75f),
                    "Unroofed top deck tile on a planet must fill Deck +1 from planetary MapAtmosphere.");
                Assert.That(mix0!.Pressure, Is.GreaterThan(70f),
                    "Planetary air entering Deck +1 must equalize downward into Deck 0 via open floor.");
                Assert.That(node0.NodeGroup, Is.Not.Null);
                Assert.That(node1.NodeGroup, Is.EqualTo(node0.NodeGroup),
                    "Aligned VerticalPipeNodes on Deck 0 and Deck +1 must merge into one multi-deck PipeNet.");
            });

            // Delete upper vertical pipe and verify PipeNet splits cleanly
            entMan.DeleteEntity(pipe1Uid);
        });

        await Pair.RunTicksSync(10);

        await server.WaitAssertion(() =>
        {
            var node0 = (PipeNode) entMan.GetComponent<NodeContainerComponent>(pipe0Uid).Nodes["pipe"];
            Assert.That(node0.NodeGroup, Is.Not.Null);
            Assert.That(node0.NodeGroup!.Nodes.Count, Is.EqualTo(1),
                "Deleting upper VerticalPipeNode must leave Deck 0 pipe in its own single-node PipeNet.");
        });
    }

    [Test]
    public async Task TestFireSpreadsVerticallyAcrossOpenFloorsAndRespectsAirtightFloors()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var atmos = server.System<AtmosphereSystem>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        EntityUid map0Uid = default;
        EntityUid map1Uid = default;
        EntityUid map2Uid = default;
        EntityUid grid0Uid = default;
        EntityUid grid1Uid = default;
        EntityUid grid2Uid = default;

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;

            var net = zLevels.CreateZNetwork();
            map0Uid = zLevels.EnsureMapAtDepth(net.Owner, 0, "Fire Deck 0").Owner;
            map1Uid = zLevels.EnsureMapAtDepth(net.Owner, 1, "Fire Deck +1").Owner;
            map2Uid = zLevels.EnsureMapAtDepth(net.Owner, 2, "Fire Deck +2 Roof").Owner;

            var grid0 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map0Uid).MapId);
            var grid1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map1Uid).MapId);
            var grid2 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map2Uid).MapId);
            grid0Uid = grid0.Owner;
            grid1Uid = grid1.Owner;
            grid2Uid = grid2.Owner;

            for (var x = 0; x < 5; x++)
            {
                for (var y = 0; y < 5; y++)
                {
                    mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(x, y), new Tile(platingId));
                    mapSys.SetTile(grid1Uid, grid1.Comp, new Vector2i(x, y), new Tile(platingId));
                    mapSys.SetTile(grid2Uid, grid2.Comp, new Vector2i(x, y), new Tile(platingId));

                    var isEdge = x == 0 || y == 0 || x == 4 || y == 4;
                    if (isEdge)
                    {
                        entMan.SpawnEntity("WallSolid", new EntityCoordinates(grid0Uid, new Vector2(x + 0.5f, y + 0.5f)));
                        entMan.SpawnEntity("WallSolid", new EntityCoordinates(grid1Uid, new Vector2(x + 0.5f, y + 0.5f)));
                    }
                }
            }

            var assembly = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: false, name: "FireStation");
            zLevels.AttachDeckGrid(assembly.Owner, grid0Uid, 0, makeMaster: true);
            zLevels.AttachDeckGrid(assembly.Owner, grid1Uid, 1);
            zLevels.AttachDeckGrid(assembly.Owner, grid2Uid, 2);
        });

        await Pair.RunTicksSync(20);

        // 1) Fill BOTH decks with rich Oxygen + Plasma fuel while solid airtight plating separates them.
        await server.WaitAssertion(() =>
        {
            for (var x = 1; x <= 3; x++)
            {
                for (var y = 1; y <= 3; y++)
                {
                    foreach (var (gridUid, mapUid) in new[] { (grid0Uid, map0Uid), (grid1Uid, map1Uid) })
                    {
                        var mix = atmos.GetTileMixture(gridUid, mapUid, new Vector2i(x, y), excite: true);
                        Assert.That(mix, Is.Not.Null);
                        mix!.Clear();
                        mix.AdjustMoles(Gas.Oxygen, 40f);
                        mix.AdjustMoles(Gas.Plasma, 20f);
                        mix.Temperature = Atmospherics.T20C;
                    }
                }
            }

            // Ignite Deck 0 center tile (2, 2)
            atmos.HotspotExpose(grid0Uid, new Vector2i(2, 2), 1200f, 50f, null, true);
        });

        await Pair.RunTicksSync(40);

        await server.WaitAssertion(() =>
        {
            var mix0 = atmos.GetTileMixture(grid0Uid, map0Uid, new Vector2i(2, 2));
            var mix1 = atmos.GetTileMixture(grid1Uid, map1Uid, new Vector2i(2, 2));

            Assert.Multiple(() =>
            {
                Assert.That(mix0!.Temperature, Is.GreaterThan(500f),
                    "Ignited plasma/oxygen mixture on Deck 0 must burn hot.");
                Assert.That(mix1!.Temperature, Is.LessThan(350f),
                    "Airtight solid floor plating must prevent Deck 0 fire from spreading upward into Deck +1.");
            });

            // 2) Now breach Deck +1 center tile (2, 2) to OpenSpace and re-fuel Deck 0 so fire spreads UPWARD!
            var openSpaceId = tileDefMan["OpenSpace"].TileId;
            var grid1Comp = entMan.GetComponent<MapGridComponent>(grid1Uid);
            mapSys.SetTile(grid1Uid, grid1Comp, new Vector2i(2, 2), new Tile(openSpaceId));

            var mix0Refuel = atmos.GetTileMixture(grid0Uid, map0Uid, new Vector2i(2, 2), excite: true)!;
            mix0Refuel.AdjustMoles(Gas.Oxygen, 40f);
            mix0Refuel.AdjustMoles(Gas.Plasma, 20f);
            atmos.HotspotExpose(grid0Uid, new Vector2i(2, 2), 1400f, 50f, null, true);
        });

        await Pair.RunTicksSync(60);

        await server.WaitAssertion(() =>
        {
            var mix1Center = atmos.GetTileMixture(grid1Uid, map1Uid, new Vector2i(2, 2));
            var mix1Neighbor = atmos.GetTileMixture(grid1Uid, map1Uid, new Vector2i(2, 1));
            Assert.Multiple(() =>
            {
                Assert.That(mix1Center!.Temperature, Is.GreaterThan(500f),
                    "Fire on Deck 0 must spread upward through OpenSpace into Deck +1.");
                Assert.That(mix1Neighbor!.Temperature, Is.GreaterThan(500f),
                    "Fire spreading upward into Deck +1 must ignite adjacent flammable Deck +1 tiles.");
            });

            // 3) Now reset both decks to cold fuel and ignite ONLY Deck +1 to verify DOWNWARD fire spread!
            for (var x = 1; x <= 3; x++)
            {
                for (var y = 1; y <= 3; y++)
                {
                    foreach (var (gridUid, mapUid) in new[] { (grid0Uid, map0Uid), (grid1Uid, map1Uid) })
                    {
                        var mix = atmos.GetTileMixture(gridUid, mapUid, new Vector2i(x, y), excite: true)!;
                        mix.Clear();
                        mix.AdjustMoles(Gas.Oxygen, 40f);
                        mix.AdjustMoles(Gas.Plasma, 20f);
                        mix.Temperature = Atmospherics.T20C;
                    }
                }
            }

            atmos.HotspotExpose(grid1Uid, new Vector2i(2, 2), 1400f, 50f, null, true);
        });

        await Pair.RunTicksSync(60);

        await server.WaitAssertion(() =>
        {
            var mix0Center = atmos.GetTileMixture(grid0Uid, map0Uid, new Vector2i(2, 2));
            Assert.That(mix0Center!.Temperature, Is.GreaterThan(500f),
                "Fire on Deck +1 must spread downward through OpenSpace into Deck 0.");
        });
    }
}
