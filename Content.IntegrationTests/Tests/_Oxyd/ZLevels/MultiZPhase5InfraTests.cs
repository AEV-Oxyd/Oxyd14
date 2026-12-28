#nullable enable
using System.Linq;
using System.Numerics;
using Content.IntegrationTests.Fixtures;
using Content.Server._Oxyd.Computers.Network;
using Content.Server._Oxyd.ZLevels.Systems;
using Content.Server.DeviceNetwork.Systems;
using Content.Server.Power.EntitySystems;
using Content.Server.Power.Nodes;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Conveyors;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Conveyor;
using Content.Shared.Construction.Components;
using Content.Shared.Construction.Conditions;
using Content.Shared.DeviceNetwork;
using Content.Shared.DeviceNetwork.Components;
using Content.Shared.Disposal.Holder;
using Content.Shared.Disposal.Unit;
using Content.Shared.Gravity;
using Content.Shared.NodeContainer;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Network;
using Robust.Shared.Placement;

namespace Content.IntegrationTests.Tests._Oxyd.ZLevels;

[TestFixture]
public sealed partial class MultiZPhase5InfraTests : GameTest
{
    public override PoolSettings PoolSettings => new()
    {
        Dirty = true,
    };

    [Test]
    public async Task TestPowerRisersAndFiberBackboneRouting()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var xformSys = server.System<SharedTransformSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var zRisers = server.System<SharedZNetworkRiserSystem>();
        var powerSys = server.System<PowerReceiverSystem>();
        var routerSys = server.System<NetworkRouterSystem>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        EntityUid grid0Uid = default;
        EntityUid grid1Uid = default;
        EntityUid cable0Horiz = default;
        EntityUid cable0Vert = default;
        EntityUid cable1Vert = default;
        EntityUid cable1Horiz = default;
        EntityUid router0 = default;
        EntityUid router1 = default;
        EntityUid ws0Comp = default;
        EntityUid server1Host = default;
        EntityUid fiber0 = default;
        EntityUid fiber1 = default;

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;
            var openSpaceId = tileDefMan["OpenSpace"].TileId;

            var net = zLevels.CreateZNetwork();
            var map0 = zLevels.EnsureMapAtDepth(net.Owner, 0, "Deck 0");
            var map1 = zLevels.EnsureMapAtDepth(net.Owner, 1, "Deck +1");

            var grid0 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map0.Owner).MapId);
            var grid1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map1.Owner).MapId);
            grid0Uid = grid0.Owner;
            grid1Uid = grid1.Owner;

            for (var x = 0; x < 8; x++)
            {
                for (var y = 0; y < 8; y++)
                {
                    mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(x, y), new Tile(platingId));
                    mapSys.SetTile(grid1Uid, grid1.Comp, new Vector2i(x, y), new Tile(platingId));
                }
            }

            // Open Deck +1 riser shaft tiles at (2, 2) and (6, 6) so risers can bridge Deck 0 <-> Deck +1
            mapSys.SetTile(grid1Uid, grid1.Comp, new Vector2i(2, 2), new Tile(openSpaceId));
            mapSys.SetTile(grid1Uid, grid1.Comp, new Vector2i(6, 6), new Tile(openSpaceId));

            var assembly = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: false, name: "InfraStation");
            zLevels.AttachDeckGrid(assembly.Owner, grid0Uid, 0, makeMaster: true);
            zLevels.AttachDeckGrid(assembly.Owner, grid1Uid, 1);

            // 1) Power risers: horizontal HV cable on Deck 0 + vertical risers at (2,2) + horizontal HV cable on Deck +1
            cable0Horiz = entMan.SpawnEntity("CableHV", new EntityCoordinates(grid0Uid, new Vector2(1.5f, 2.5f)));
            cable0Vert = entMan.SpawnEntity("CableHVVertical", new EntityCoordinates(grid0Uid, new Vector2(2.5f, 2.5f)));
            cable1Vert = entMan.SpawnEntity("CableHVVertical", new EntityCoordinates(grid1Uid, new Vector2(2.5f, 2.5f)));
            cable1Horiz = entMan.SpawnEntity("CableHV", new EntityCoordinates(grid1Uid, new Vector2(3.5f, 2.5f)));

            // 2) Oxyd routers + workstation on Deck 0 + DataServer on Deck +1 (NO fiber risers yet!)
            router0 = entMan.SpawnEntity("OxydStationNetworkRouter", new EntityCoordinates(grid0Uid, new Vector2(4.5f, 4.5f)));
            powerSys.SetNeedsPower(router0, false);
            xformSys.AnchorEntity(router0);

            router1 = entMan.SpawnEntity("OxydStationNetworkRouter", new EntityCoordinates(grid1Uid, new Vector2(4.5f, 4.5f)));
            powerSys.SetNeedsPower(router1, false);
            xformSys.AnchorEntity(router1);

            var ws0Host = entMan.SpawnEntity("OxydWorkstationComputer", new EntityCoordinates(grid0Uid, new Vector2(5.5f, 4.5f)));
            powerSys.SetNeedsPower(ws0Host, false);
            ws0Comp = entMan.GetComponent<EmbeddedComputerHostComponent>(ws0Host).ComputerEntity!.Value;

            server1Host = entMan.SpawnEntity("OxydBaseDataServer", new EntityCoordinates(grid1Uid, new Vector2(5.5f, 4.5f)));
            powerSys.SetNeedsPower(server1Host, false);
        });

        await Pair.RunTicksSync(10);

        await server.WaitAssertion(() =>
        {
            // PowerNet must be unified across Deck 0 and Deck +1 via CableHVVertical!
            var n0 = (CableNode) entMan.GetComponent<NodeContainerComponent>(cable0Horiz).Nodes["power"];
            var n1 = (CableNode) entMan.GetComponent<NodeContainerComponent>(cable1Horiz).Nodes["power"];
            Assert.Multiple(() =>
            {
                Assert.That(n0.NodeGroup, Is.Not.Null);
                Assert.That(n1.NodeGroup, Is.EqualTo(n0.NodeGroup),
                    "Horizontal HV cables bridged by VerticalCableNodes must share one unified PowerNet.");
            });

            // Routers MUST remain deck-isolated (MaxZSpread = 0) before physical fiber is laid!
            var net0Before = routerSys.GetRouterNetwork(router0);
            var net1Before = routerSys.GetRouterNetwork(router1);
            var reachableBefore = routerSys.GetReachableDevicesWithComp<DataServerComponent>(ws0Comp);

            Assert.Multiple(() =>
            {
                Assert.That(net0Before, Is.Not.Null);
                Assert.That(net1Before, Is.Not.Null);
                Assert.That(net0Before, Is.Not.EqualTo(net1Before),
                    "Deck routers must NOT merge across Z-levels without physical fiber risers.");
                Assert.That(reachableBefore.Any(d => d.Owner == server1Host), Is.False,
                    "Deck 0 workstation must not discover Deck +1 DataServer without fiber.");
                Assert.That(zRisers.AreDecksFiberConnected(grid0Uid, grid1Uid), Is.False);
            });

            // Delete Deck +1 vertical power cable and verify PowerNet splits; install paired Fiber Risers at (6, 6)!
            entMan.DeleteEntity(cable1Vert);
            fiber0 = entMan.SpawnEntity("NetworkFiberRiser", new EntityCoordinates(grid0Uid, new Vector2(6.5f, 6.5f)));
            fiber1 = entMan.SpawnEntity("NetworkFiberRiser", new EntityCoordinates(grid1Uid, new Vector2(6.5f, 6.5f)));
        });

        await Pair.RunTicksSync(10);

        await server.WaitAssertion(() =>
        {
            var n0 = (CableNode) entMan.GetComponent<NodeContainerComponent>(cable0Horiz).Nodes["power"];
            var n1 = (CableNode) entMan.GetComponent<NodeContainerComponent>(cable1Horiz).Nodes["power"];
            Assert.That(n1.NodeGroup, Is.Not.EqualTo(n0.NodeGroup),
                "Removing vertical power riser must immediately split the cross-deck PowerNet.");

            var net0After = routerSys.GetRouterNetwork(router0);
            var net1After = routerSys.GetRouterNetwork(router1);
            var reachableAfter = routerSys.GetReachableDevicesWithComp<DataServerComponent>(ws0Comp);

            Assert.Multiple(() =>
            {
                Assert.That(zRisers.AreDecksFiberConnected(grid0Uid, grid1Uid), Is.True);
                Assert.That(net0After, Is.EqualTo(net1After),
                    "Installing paired NetworkFiberRisers must merge Deck 0 and Deck +1 into one RouterNetwork.");
                Assert.That(reachableAfter.Any(d => d.Owner == server1Host), Is.True,
                    "Deck 0 workstation must discover Deck +1 DataServer via _router once fiber is intact.");
            });

            // Cut Deck +1 fiber core -> immediate partition!
            zRisers.SetRiserIntact(fiber1, false);
        });

        await Pair.RunTicksSync(5);

        await server.WaitAssertion(() =>
        {
            var net0Cut = routerSys.GetRouterNetwork(router0);
            var net1Cut = routerSys.GetRouterNetwork(router1);
            var reachableCut = routerSys.GetReachableDevicesWithComp<DataServerComponent>(ws0Comp);

            Assert.Multiple(() =>
            {
                Assert.That(zRisers.AreDecksFiberConnected(grid0Uid, grid1Uid), Is.False);
                Assert.That(net0Cut, Is.Not.EqualTo(net1Cut),
                    "Cutting a vertical fiber riser must immediately split RouterNetwork across decks.");
                Assert.That(reachableCut.Any(d => d.Owner == server1Host), Is.False,
                    "Deck +1 DataServer must become unreachable once the vertical fiber trunk is severed.");
            });
        });
    }

    [Test]
    public async Task TestThreeDeckVerticalDisposalsAndConveyors()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var xformSys = server.System<SharedTransformSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var containerSys = server.System<SharedContainerSystem>();
        var holderSys = server.System<SharedDisposalHolderSystem>();
        var powerSys = server.System<PowerReceiverSystem>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        EntityUid mapNeg1Uid = default;
        EntityUid map0Uid = default;
        EntityUid map1Uid = default;
        EntityUid gridNeg1Uid = default;
        EntityUid grid0Uid = default;
        EntityUid grid1Uid = default;
        EntityUid disposedItem = default;
        EntityUid holderUid = default;
        EntityUid liftCargo = default;
        EntityUid rampCargo = default;

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;
            var openSpaceId = tileDefMan["OpenSpace"].TileId;

            var net = zLevels.CreateZNetwork();
            mapNeg1Uid = zLevels.EnsureMapAtDepth(net.Owner, -1, "Deck -1").Owner;
            map0Uid = zLevels.EnsureMapAtDepth(net.Owner, 0, "Deck 0").Owner;
            map1Uid = zLevels.EnsureMapAtDepth(net.Owner, 1, "Deck +1").Owner;

            var gridNeg1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(mapNeg1Uid).MapId);
            var grid0 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map0Uid).MapId);
            var grid1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map1Uid).MapId);
            gridNeg1Uid = gridNeg1.Owner;
            grid0Uid = grid0.Owner;
            grid1Uid = grid1.Owner;

            foreach (var g in new[] { gridNeg1, grid0, grid1 })
            {
                var grav = entMan.EnsureComponent<GravityComponent>(g.Owner);
                grav.Inherent = true;
                grav.Enabled = true;

                for (var x = 0; x < 10; x++)
                {
                    for (var y = 0; y < 10; y++)
                    {
                        mapSys.SetTile(g.Owner, g.Comp, new Vector2i(x, y), new Tile(platingId));
                    }
                }
            }

            // Open floor tiles for vertical disposal shaft (2, 2), vertical lift (4, 5), and ConveyorRamp (6, 5)
            mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(2, 2), new Tile(openSpaceId));
            mapSys.SetTile(grid1Uid, grid1.Comp, new Vector2i(2, 2), new Tile(openSpaceId));
            mapSys.SetTile(grid1Uid, grid1.Comp, new Vector2i(4, 5), new Tile(openSpaceId));
            mapSys.SetTile(grid1Uid, grid1.Comp, new Vector2i(6, 5), new Tile(openSpaceId));

            var assembly = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: false, name: "LogisticsStation");
            zLevels.AttachDeckGrid(assembly.Owner, gridNeg1Uid, -1);
            zLevels.AttachDeckGrid(assembly.Owner, grid0Uid, 0, makeMaster: true);
            zLevels.AttachDeckGrid(assembly.Owner, grid1Uid, 1);

            // --- 1) 3-Deck Vertical Disposal Shaft: Deck -1 -> Deck 0 (PassThrough) -> Deck +1 -> Horizontal Exit ---
            // Deck -1: entry pipe at (2,1) rotated 180° so default exit[0] points North into DisposalChuteUp at (2,2)
            var entryPipe = entMan.SpawnEntity("DisposalPipe", new EntityCoordinates(gridNeg1Uid, new Vector2(2.5f, 1.5f)));
            xformSys.SetLocalRotation(entryPipe, Angle.FromDegrees(180));
            entMan.SpawnEntity("DisposalChuteUp", new EntityCoordinates(gridNeg1Uid, new Vector2(2.5f, 2.5f)));
            // Deck 0: pass-through shaft at (2,2)
            entMan.SpawnEntity("DisposalChuteShaft", new EntityCoordinates(grid0Uid, new Vector2(2.5f, 2.5f)));
            // Deck +1: receiving elbow at (2,2) (exits South) -> straight pipe at (2,1) -> ejects South!
            entMan.SpawnEntity("DisposalChuteDown", new EntityCoordinates(grid1Uid, new Vector2(2.5f, 2.5f)));
            entMan.SpawnEntity("DisposalPipe", new EntityCoordinates(grid1Uid, new Vector2(2.5f, 1.5f)));

            // Spawn DisposalHolder with cargo item and enter entryPipe heading North toward chuteUpNeg1
            holderUid = entMan.SpawnEntity("DisposalHolder", new EntityCoordinates(gridNeg1Uid, new Vector2(2.5f, 1.5f)));
            disposedItem = entMan.SpawnEntity("SheetSteel1", new EntityCoordinates(gridNeg1Uid, new Vector2(2.5f, 1.5f)));
            var holderComp = entMan.GetComponent<DisposalHolderComponent>(holderUid);
            Assert.That(containerSys.Insert(disposedItem, holderComp.Container!), Is.True);
            Assert.That(holderSys.TryEnterTube((holderUid, holderComp), entryPipe), Is.True);

            // --- 2) 1x1 Vertical Conveyor Lift: Deck 0 (4,5) -> Deck +1 (4,5) ---
            var vConv0 = entMan.SpawnEntity("VerticalConveyorUp", new EntityCoordinates(grid0Uid, new Vector2(4.5f, 5.5f)));
            var vConv1 = entMan.SpawnEntity("ConveyorBelt", new EntityCoordinates(grid1Uid, new Vector2(4.5f, 5.5f)));
            powerSys.SetNeedsPower(vConv0, false);
            powerSys.SetNeedsPower(vConv1, false);
            entMan.GetComponent<ConveyorComponent>(vConv0).State = ConveyorState.Forward;
            entMan.GetComponent<ConveyorComponent>(vConv1).State = ConveyorState.Forward;

            liftCargo = entMan.SpawnEntity("SheetSteel1", new EntityCoordinates(grid0Uid, new Vector2(4.5f, 5.5f)));
            entMan.EnsureComponent<ZPhysicsComponent>(liftCargo);

            // --- 3) Inclined ConveyorRamp: Deck 0 (6,5) ascending North into Deck +1 ---
            var ramp0 = entMan.SpawnEntity("ConveyorRamp", new EntityCoordinates(grid0Uid, new Vector2(6.5f, 5.5f)));
            powerSys.SetNeedsPower(ramp0, false);
            entMan.GetComponent<ConveyorComponent>(ramp0).State = ConveyorState.Forward;
            // Conveyor default direction is South (Angle 0 -> South); rotate 180 deg to push North along HeightCurve
            xformSys.SetLocalRotation(ramp0, Angle.FromDegrees(180));

            rampCargo = entMan.SpawnEntity("SheetSteel1", new EntityCoordinates(grid0Uid, new Vector2(6.5f, 5.15f)));
            entMan.EnsureComponent<ZPhysicsComponent>(rampCargo);
            server.System<Robust.Shared.Physics.Systems.SharedPhysicsSystem>().WakeBody(rampCargo);
        });

        // Step enough ticks for disposal transit (3 decks + horizontal exit), vertical lift, and inclined ramp
        await Pair.RunTicksSync(90);

        await server.WaitAssertion(() =>
        {
            var rampXform = entMan.GetComponent<TransformComponent>(rampCargo);
            var rampZ = entMan.GetComponent<ZPhysicsComponent>(rampCargo);
            Assert.Multiple(() =>
            {
                Assert.That(entMan.GetComponent<TransformComponent>(disposedItem).MapUid, Is.EqualTo(map1Uid),
                    "Disposed item must traverse 3 decks (Deck -1 -> PassThrough Deck 0 -> Deck +1) and arrive on Deck +1.");
                Assert.That(entMan.GetComponent<TransformComponent>(liftCargo).MapUid, Is.EqualTo(map1Uid),
                    "1x1 VerticalConveyorUp must elevate cargo cleanly from Deck 0 to Deck +1.");
                Assert.That(rampXform.MapUid, Is.EqualTo(map1Uid),
                    $"Inclined ConveyorRamp must carry cargo smoothly up sticky ramp from Deck 0 onto Deck +1 (pos={rampXform.Coordinates}, z={rampZ.LocalPosition}).");
            });
        });
    }

    [Test]
    public async Task TestRisersRequireOpenTileAndAdjacentSolidPlacement()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var xformSys = server.System<SharedTransformSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var zRisers = server.System<SharedZNetworkRiserSystem>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        EntityUid grid0Uid = default;
        EntityUid grid1Uid = default;
        EntityUid cable0 = default;
        EntityUid cable1 = default;
        EntityUid pipe0 = default;
        EntityUid pipe1 = default;

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;
            var openSpaceId = tileDefMan["OpenSpace"].TileId;

            var net = zLevels.CreateZNetwork();
            var map0 = zLevels.EnsureMapAtDepth(net.Owner, 0, "OpenReq Deck 0");
            var map1 = zLevels.EnsureMapAtDepth(net.Owner, 1, "OpenReq Deck +1");

            var grid0 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map0.Owner).MapId);
            var grid1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map1.Owner).MapId);
            grid0Uid = grid0.Owner;
            grid1Uid = grid1.Owner;

            for (var x = 0; x < 10; x++)
            {
                for (var y = 0; y < 10; y++)
                {
                    mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(x, y), new Tile(platingId));
                    mapSys.SetTile(grid1Uid, grid1.Comp, new Vector2i(x, y), new Tile(platingId));
                }
            }

            // Carve a 3x3 open void at (5..7, 5..7) on Deck +1:
            //   (5, 5) is open and ADJACENT to solid plating (4, 5)/(5, 4) -> placement allowed!
            //   (6, 6) is open and SURROUNDED by open tiles (no solid neighbor) -> placement rejected!
            for (var x = 5; x <= 7; x++)
                for (var y = 5; y <= 7; y++)
                    mapSys.SetTile(grid1Uid, grid1.Comp, new Vector2i(x, y), new Tile(openSpaceId));

            var assembly = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: false, name: "OpenTileStation");
            zLevels.AttachDeckGrid(assembly.Owner, grid0Uid, 0, makeMaster: true);
            zLevels.AttachDeckGrid(assembly.Owner, grid1Uid, 1);

            // Spawn paired Power, Atmos, and Fiber risers separated by SOLID plating on Deck +1 at (1, 1), (2, 1), (3, 1)
            cable0 = entMan.SpawnEntity("CableHVVertical", new EntityCoordinates(grid0Uid, new Vector2(1.5f, 1.5f)));
            cable1 = entMan.SpawnEntity("CableHVVertical", new EntityCoordinates(grid1Uid, new Vector2(1.5f, 1.5f)));
            pipe0 = entMan.SpawnEntity("GasPipeVertical", new EntityCoordinates(grid0Uid, new Vector2(2.5f, 1.5f)));
            pipe1 = entMan.SpawnEntity("GasPipeVertical", new EntityCoordinates(grid1Uid, new Vector2(2.5f, 1.5f)));
            entMan.SpawnEntity("NetworkFiberRiser", new EntityCoordinates(grid0Uid, new Vector2(3.5f, 1.5f)));
            entMan.SpawnEntity("NetworkFiberRiser", new EntityCoordinates(grid1Uid, new Vector2(3.5f, 1.5f)));

            // Verify adjacent-to-solid open tile placement check via AnchorAttemptEvent
            var dummyUser = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(grid1Uid, new Vector2(4.5f, 5.5f)));
            var convAdjacent = entMan.SpawnEntity("ConveyorBelt", new EntityCoordinates(grid1Uid, new Vector2(5.5f, 5.5f)));
            xformSys.Unanchor(convAdjacent);
            var evAdjacent = new AnchorAttemptEvent(dummyUser, convAdjacent);
            entMan.EventBus.RaiseLocalEvent(convAdjacent, evAdjacent);

            var convIsolated = entMan.SpawnEntity("ConveyorBelt", new EntityCoordinates(grid1Uid, new Vector2(6.5f, 6.5f)));
            xformSys.Unanchor(convIsolated);
            var evIsolated = new AnchorAttemptEvent(dummyUser, convIsolated);
            entMan.EventBus.RaiseLocalEvent(convIsolated, evIsolated);

            var riserIsolated = entMan.SpawnEntity("NetworkFiberRiser", new EntityCoordinates(grid1Uid, new Vector2(6.5f, 6.5f)));
            xformSys.Unanchor(riserIsolated);
            var evRiserIsolated = new AnchorAttemptEvent(dummyUser, riserIsolated);
            entMan.EventBus.RaiseLocalEvent(riserIsolated, evRiserIsolated);

            Assert.Multiple(() =>
            {
                Assert.That(evAdjacent.Cancelled, Is.False,
                    "ConveyorBelt must be allowed to anchor on an open tile adjacent to a solid tile.");
                Assert.That(evIsolated.Cancelled, Is.True,
                    "ConveyorBelt must NOT anchor on an open tile with no adjacent solid tile.");
                Assert.That(evRiserIsolated.Cancelled, Is.True,
                    "Multi-Z riser must NOT anchor on an open tile with no adjacent solid tile.");
            });
        });

        await Pair.RunTicksSync(10);

        await server.WaitAssertion(() =>
        {
            var c0 = (CableNode) entMan.GetComponent<NodeContainerComponent>(cable0).Nodes["power"];
            var c1 = (CableNode) entMan.GetComponent<NodeContainerComponent>(cable1).Nodes["power"];
            var p0 = entMan.GetComponent<NodeContainerComponent>(pipe0).Nodes["pipe"];
            var p1 = entMan.GetComponent<NodeContainerComponent>(pipe1).Nodes["pipe"];

            Assert.Multiple(() =>
            {
                Assert.That(c1.NodeGroup, Is.Not.EqualTo(c0.NodeGroup),
                    "Vertical power risers must NOT connect through solid plating.");
                Assert.That(p1.NodeGroup, Is.Not.EqualTo(p0.NodeGroup),
                    "Vertical gas pipes must NOT connect through solid plating.");
                Assert.That(zRisers.AreDecksFiberConnected(grid0Uid, grid1Uid), Is.False,
                    "Vertical fiber risers must NOT connect through solid plating.");
            });

            // Now open Deck +1 tiles (1, 1), (2, 1), (3, 1) -> all three must immediately connect!
            var openSpaceId = tileDefMan["OpenSpace"].TileId;
            var grid1Comp = entMan.GetComponent<MapGridComponent>(grid1Uid);
            mapSys.SetTile(grid1Uid, grid1Comp, new Vector2i(1, 1), new Tile(openSpaceId));
            mapSys.SetTile(grid1Uid, grid1Comp, new Vector2i(2, 1), new Tile(openSpaceId));
            mapSys.SetTile(grid1Uid, grid1Comp, new Vector2i(3, 1), new Tile(openSpaceId));
        });

        await Pair.RunTicksSync(10);

        await server.WaitAssertion(() =>
        {
            var c0 = (CableNode) entMan.GetComponent<NodeContainerComponent>(cable0).Nodes["power"];
            var c1 = (CableNode) entMan.GetComponent<NodeContainerComponent>(cable1).Nodes["power"];
            var p0 = entMan.GetComponent<NodeContainerComponent>(pipe0).Nodes["pipe"];
            var p1 = entMan.GetComponent<NodeContainerComponent>(pipe1).Nodes["pipe"];

            Assert.Multiple(() =>
            {
                Assert.That(c1.NodeGroup, Is.EqualTo(c0.NodeGroup),
                    "Opening Deck +1 tile must immediately connect vertical power risers.");
                Assert.That(p1.NodeGroup, Is.EqualTo(p0.NodeGroup),
                    "Opening Deck +1 tile must immediately connect vertical gas pipes.");
                Assert.That(zRisers.AreDecksFiberConnected(grid0Uid, grid1Uid), Is.True,
                    "Opening Deck +1 tile must immediately connect vertical fiber risers.");
            });
        });
    }

    [Test]
    public async Task TestRisersConnectThroughLatticeAndNonSolidFloors()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var zRisers = server.System<SharedZNetworkRiserSystem>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        EntityUid grid0Uid = default;
        EntityUid grid1Uid = default;
        EntityUid cable0 = default;
        EntityUid cable1 = default;
        EntityUid pipe0 = default;
        EntityUid pipe1 = default;

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;
            var glassId = tileDefMan["FloorGlass"].TileId;

            var net = zLevels.CreateZNetwork();
            var map0 = zLevels.EnsureMapAtDepth(net.Owner, 0, "Lattice Deck 0");
            var map1 = zLevels.EnsureMapAtDepth(net.Owner, 1, "Lattice Deck +1");

            var grid0 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map0.Owner).MapId);
            var grid1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map1.Owner).MapId);
            grid0Uid = grid0.Owner;
            grid1Uid = grid1.Owner;

            for (var x = 0; x < 6; x++)
            {
                for (var y = 0; y < 6; y++)
                {
                    mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(x, y), new Tile(platingId));
                    mapSys.SetTile(grid1Uid, grid1.Comp, new Vector2i(x, y), new Tile(platingId));
                }
            }

            // Glass floor is airtight/solid -> risers must still be blocked by it.
            mapSys.SetTile(grid1Uid, grid1.Comp, new Vector2i(1, 1), new Tile(glassId));
            mapSys.SetTile(grid1Uid, grid1.Comp, new Vector2i(2, 1), new Tile(glassId));
            mapSys.SetTile(grid1Uid, grid1.Comp, new Vector2i(3, 1), new Tile(glassId));

            var assembly = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: false, name: "LatticeStation");
            zLevels.AttachDeckGrid(assembly.Owner, grid0Uid, 0, makeMaster: true);
            zLevels.AttachDeckGrid(assembly.Owner, grid1Uid, 1);

            cable0 = entMan.SpawnEntity("CableHVVertical", new EntityCoordinates(grid0Uid, new Vector2(1.5f, 1.5f)));
            cable1 = entMan.SpawnEntity("CableHVVertical", new EntityCoordinates(grid1Uid, new Vector2(1.5f, 1.5f)));
            pipe0 = entMan.SpawnEntity("GasPipeVertical", new EntityCoordinates(grid0Uid, new Vector2(2.5f, 1.5f)));
            pipe1 = entMan.SpawnEntity("GasPipeVertical", new EntityCoordinates(grid1Uid, new Vector2(2.5f, 1.5f)));
            entMan.SpawnEntity("NetworkFiberRiser", new EntityCoordinates(grid0Uid, new Vector2(3.5f, 1.5f)));
            entMan.SpawnEntity("NetworkFiberRiser", new EntityCoordinates(grid1Uid, new Vector2(3.5f, 1.5f)));
        });

        await Pair.RunTicksSync(10);

        await server.WaitAssertion(() =>
        {
            var c0 = (CableNode) entMan.GetComponent<NodeContainerComponent>(cable0).Nodes["power"];
            var c1 = (CableNode) entMan.GetComponent<NodeContainerComponent>(cable1).Nodes["power"];
            var p0 = entMan.GetComponent<NodeContainerComponent>(pipe0).Nodes["pipe"];
            var p1 = entMan.GetComponent<NodeContainerComponent>(pipe1).Nodes["pipe"];

            Assert.Multiple(() =>
            {
                Assert.That(c1.NodeGroup, Is.Not.EqualTo(c0.NodeGroup),
                    "Vertical power risers must NOT connect through solid airtight FloorGlass.");
                Assert.That(p1.NodeGroup, Is.Not.EqualTo(p0.NodeGroup),
                    "Vertical gas pipes must NOT connect through solid airtight FloorGlass.");
                Assert.That(zRisers.AreDecksFiberConnected(grid0Uid, grid1Uid), Is.False,
                    "Vertical fiber risers must NOT connect through solid airtight FloorGlass.");
            });

            // Replace Deck +1 tiles with Lattice (non-solid, non-airtight floor) -> all risers must connect!
            var latticeId = tileDefMan["Lattice"].TileId;
            var grid1Comp = entMan.GetComponent<MapGridComponent>(grid1Uid);
            mapSys.SetTile(grid1Uid, grid1Comp, new Vector2i(1, 1), new Tile(latticeId));
            mapSys.SetTile(grid1Uid, grid1Comp, new Vector2i(2, 1), new Tile(latticeId));
            mapSys.SetTile(grid1Uid, grid1Comp, new Vector2i(3, 1), new Tile(latticeId));
        });

        await Pair.RunTicksSync(10);

        await server.WaitAssertion(() =>
        {
            var c0 = (CableNode) entMan.GetComponent<NodeContainerComponent>(cable0).Nodes["power"];
            var c1 = (CableNode) entMan.GetComponent<NodeContainerComponent>(cable1).Nodes["power"];
            var p0 = entMan.GetComponent<NodeContainerComponent>(pipe0).Nodes["pipe"];
            var p1 = entMan.GetComponent<NodeContainerComponent>(pipe1).Nodes["pipe"];

            Assert.Multiple(() =>
            {
                Assert.That(c1.NodeGroup, Is.EqualTo(c0.NodeGroup),
                    "Vertical power risers must connect through Lattice.");
                Assert.That(p1.NodeGroup, Is.EqualTo(p0.NodeGroup),
                    "Vertical gas pipes must connect through Lattice.");
                Assert.That(zRisers.AreDecksFiberConnected(grid0Uid, grid1Uid), Is.True,
                    "Vertical fiber risers must connect through Lattice.");
            });
        });
    }

    [Test]
    public async Task TestOnDemandOpenSpaceStampOnNeverTiledEdges()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var zRisers = server.System<SharedZNetworkRiserSystem>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        EntityUid map1Uid = default;
        EntityUid grid0Uid = default;
        EntityUid grid1Uid = default;
        EntityUid cable0 = default;
        EntityUid cable1 = default;
        EntityUid fiber1 = default;

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;
            var latticeId = tileDefMan["Lattice"].TileId;

            var net = zLevels.CreateZNetwork();
            var map0 = zLevels.EnsureMapAtDepth(net.Owner, 0, "Edge Deck 0");
            var map1 = zLevels.EnsureMapAtDepth(net.Owner, 1, "Edge Deck +1");
            map1Uid = map1.Owner;

            var grid0 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map0.Owner).MapId);
            var grid1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map1.Owner).MapId);
            grid0Uid = grid0.Owner;
            grid1Uid = grid1.Owner;

            // Deck 0 covers x=0..5, y=0..5; Deck +1 covers only x=0..4, y=0..5 so x=5 on Deck +1 never had a tile!
            for (var x = 0; x <= 5; x++)
                for (var y = 0; y <= 5; y++)
                    mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(x, y), new Tile(platingId));

            for (var x = 0; x <= 4; x++)
                for (var y = 0; y <= 5; y++)
                    mapSys.SetTile(grid1Uid, grid1.Comp, new Vector2i(x, y), new Tile(platingId));

            // Place Lattice at (4, 0) on Deck +1 to verify TileNotBlocked allows Lattice when allowOpenFloorAdjacentToSolid is enabled.
            mapSys.SetTile(grid1Uid, grid1.Comp, new Vector2i(4, 0), new Tile(latticeId));

            var assembly = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: false, name: "EdgeStampStation");
            zLevels.AttachDeckGrid(assembly.Owner, grid0Uid, 0, makeMaster: true);
            zLevels.AttachDeckGrid(assembly.Owner, grid1Uid, 1);

            // Spawn Deck 0 risers at (5, 2) and (5, 3)
            cable0 = entMan.SpawnEntity("CableHVVertical", new EntityCoordinates(grid0Uid, new Vector2(5.5f, 2.5f)));
            entMan.SpawnEntity("NetworkFiberRiser", new EntityCoordinates(grid0Uid, new Vector2(5.5f, 3.5f)));

            // Simulate mapping placement onto never-tiled Deck +1 edge coordinates (attached to map1Uid, just like PlacementManager in space)
            var edgeCableCoords = new EntityCoordinates(map1Uid, new Vector2(5.5f, 2.5f));
            cable1 = entMan.SpawnAttachedTo("CableHVVertical", edgeCableCoords);
            entMan.EventBus.RaiseEvent(EventSource.Local, new PlacementEntityEvent(cable1, edgeCableCoords, PlacementEventAction.Create, default(NetUserId)));

            var edgeFiberCoords = new EntityCoordinates(map1Uid, new Vector2(5.5f, 3.5f));
            fiber1 = entMan.SpawnAttachedTo("NetworkFiberRiser", edgeFiberCoords);
            entMan.EventBus.RaiseEvent(EventSource.Local, new PlacementEntityEvent(fiber1, edgeFiberCoords, PlacementEventAction.Create, default(NetUserId)));

            // Verify TileNotBlocked with allowOpenFloorAdjacentToSolid accepts both never-tiled edge (5, 1) and Lattice (4, 0)
            var dummyUser = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(grid1Uid, new Vector2(4.5f, 1.5f)));
            var edgeCheck = zLevels.TryFindAdjacentGridForEdgePlacement(
                new EntityCoordinates(map1Uid, new Vector2(5.5f, 1.5f)),
                out var foundGridUid,
                out _,
                out var foundTileIdx);
            var latticeTile = mapSys.GetTileRef(grid1Uid, grid1.Comp, new Vector2i(4, 0));

            Assert.Multiple(() =>
            {
                Assert.That(edgeCheck, Is.True,
                    "Never-tiled edge tile (5, 1) adjacent to solid (4, 1) must resolve to grid1 for edge placement.");
                Assert.That(foundGridUid, Is.EqualTo(grid1Uid));
                Assert.That(foundTileIdx, Is.EqualTo(new Vector2i(5, 1)));
                Assert.That(zLevels.IsVerticalPassageTileOpen(latticeTile.Tile), Is.True,
                    "Lattice must be considered open for vertical passage.");
                Assert.That(dummyUser.IsValid(), Is.True);
            });
        });

        await Pair.RunTicksSync(10);

        await server.WaitAssertion(() =>
        {
            var openSpaceId = tileDefMan["OpenSpace"].TileId;
            var grid1Comp = entMan.GetComponent<MapGridComponent>(grid1Uid);

            var stampedCableTile = mapSys.TryGetTile(grid1Comp, new Vector2i(5, 2), out var cableTileVal);
            var stampedFiberTile = mapSys.TryGetTile(grid1Comp, new Vector2i(5, 3), out var fiberTileVal);
            var untouchedEdgeHasTile = mapSys.TryGetTile(grid1Comp, new Vector2i(5, 4), out var untouchedVal) && !untouchedVal.IsEmpty;

            var c0 = (CableNode) entMan.GetComponent<NodeContainerComponent>(cable0).Nodes["power"];
            var c1 = (CableNode) entMan.GetComponent<NodeContainerComponent>(cable1).Nodes["power"];
            var cable1Xform = entMan.GetComponent<TransformComponent>(cable1);
            var fiber1Xform = entMan.GetComponent<TransformComponent>(fiber1);

            Assert.Multiple(() =>
            {
                Assert.That(stampedCableTile && cableTileVal.TypeId == openSpaceId, Is.True,
                    "Placing a vertical cable riser on a never-tiled edge must stamp OpenSpace on demand.");
                Assert.That(stampedFiberTile && fiberTileVal.TypeId == openSpaceId, Is.True,
                    "Placing a fiber riser on a never-tiled edge must stamp OpenSpace on demand.");
                Assert.That(untouchedEdgeHasTile, Is.False,
                    "Untouched edge tile (5, 4) must remain empty (no global OpenSpace halo).");
                Assert.That(cable1Xform.Anchored && cable1Xform.GridUid == grid1Uid, Is.True,
                    "Edge-placed cable riser must snap and anchor onto grid1.");
                Assert.That(fiber1Xform.Anchored && fiber1Xform.GridUid == grid1Uid, Is.True,
                    "Edge-placed fiber riser must snap and anchor onto grid1.");
                Assert.That(c1.NodeGroup, Is.EqualTo(c0.NodeGroup),
                    "Edge-placed vertical power riser must connect to Deck 0 PowerNet.");
                Assert.That(zRisers.AreDecksFiberConnected(grid0Uid, grid1Uid), Is.True,
                    "Edge-placed fiber riser must connect Deck 0 and Deck +1.");
            });
        });
    }
}
