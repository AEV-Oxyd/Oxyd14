#nullable enable
using System.Linq;
using System.Numerics;
using Content.IntegrationTests.Fixtures;
using Content.Server._Oxyd.Computers.Network;
using Content.Server._Oxyd.ZLevels.Pvs;
using Content.Server._Oxyd.ZLevels.Systems;
using Content.Server.Atmos.EntitySystems;
using Content.Server.Doors.Systems;
using Content.Server.GameTicking;
using Content.Shared._Oxyd;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Ladders;
using Content.Shared._Oxyd.ZLevels.Stairs;
using Content.Shared.CCVar;
using Content.Shared.Doors.Components;
using Content.Shared.Gravity;
using Content.Shared.Light.Components;
using Content.Shared.Maps;
using Content.Shared.Movement.Pulling.Components;
using Content.Shared.Movement.Pulling.Systems;
using Robust.Server.Player;
using Robust.Shared.EntitySerialization;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._Oxyd.ZLevels;

[TestFixture]
public sealed partial class MultiZDebugMapTests : GameTest
{
    public override PoolSettings PoolSettings => new()
    {
        Connected = true,
        Dirty = true,
    };

    private static readonly ProtoId<GameMapPrototype> DevMapId = "Dev";

    [Test]
    public async Task TestDevDebugMapLoadsMultiZWithAtmosStairsLaddersInfraAndPvs()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var xformSys = server.System<SharedTransformSystem>();
        var ticker = server.System<ServerGameTicker>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var atmos = server.System<AtmosphereSystem>();
        var ladderSys = server.System<SharedZLadderSystem>();
        var pullSys = server.System<PullingSystem>();
        var doorSys = server.System<DoorSystem>();
        var routerSys = server.System<NetworkRouterSystem>();
        var pvsSys = server.System<ZVisibilityPvsSystem>();
        var protoMan = server.ResolveDependency<IPrototypeManager>();
        var playerMan = server.ResolveDependency<IPlayerManager>();

        MapId masterMapId = default;
        EntityUid mapNeg1Uid = default;
        EntityUid map0Uid = default;
        EntityUid mapPos1Uid = default;
        EntityUid mapPos2Uid = default;
        EntityUid gridNeg1Uid = default;
        EntityUid grid0Uid = default;
        EntityUid gridPos1Uid = default;
        EntityUid gridPos2Uid = default;
        EntityUid assemblyUid = default;

        EntityUid ladderNeg1 = default;
        EntityUid ladder0 = default;
        EntityUid ladderPos1 = default;
        EntityUid eastLadderPos1 = default;
        EntityUid eastLadderPos2 = default;
        EntityUid stair0To1Lower = default;
        EntityUid stair0To1Upper = default;
        EntityUid stairNeg1To0Lower = default;
        EntityUid stairNeg1To0Upper = default;

        // 1) Load Dev GameMapPrototype using the exact uninitialized -> Map.InitializeMap lifecycle as live round start!
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(CCVars.PathfindingEnabled, true);
            server.CfgMan.SetCVar(CCVars.AtmosMaxProcessTime, 100f);
            var devProto = protoMan.Index(DevMapId);
            Assert.That(devProto.MultiZDebugShowcase, Is.True);

            var opts = new DeserializationOptions { InitializeMaps = false };
            ticker.LoadGameMap(devProto, out masterMapId, opts);

            Assert.That(mapSys.IsInitialized(masterMapId), Is.False,
                "Dev GameMap should remain uninitialized until Map.InitializeMap runs (matching ServerGameTicker).");

            // Initialize master map -> ServerZLevelsSystem must auto-initialize Deck -1, Deck +1, and Deck +2 Roof too!
            mapSys.InitializeMap(masterMapId);

            map0Uid = mapSys.GetMap(masterMapId);
            Assert.That(zLevels.TryGetZNetwork(map0Uid, out var net), Is.True,
                "Dev map must be registered in a ZMapNetworkComponent.");
            Assert.Multiple(() =>
            {
                Assert.That(zLevels.TryGetMapAtDepth(net.Owner, -1, out mapNeg1Uid), Is.True);
                Assert.That(zLevels.TryGetMapAtDepth(net.Owner, 1, out mapPos1Uid), Is.True);
                Assert.That(zLevels.TryGetMapAtDepth(net.Owner, 2, out mapPos2Uid), Is.True);
                Assert.That(mapSys.IsInitialized(entMan.GetComponent<MapComponent>(mapNeg1Uid).MapId), Is.True,
                    "Deck -1 map must auto-initialize when Deck 0 map initializes.");
                Assert.That(mapSys.IsInitialized(entMan.GetComponent<MapComponent>(mapPos1Uid).MapId), Is.True,
                    "Deck +1 map must auto-initialize when Deck 0 map initializes.");
                Assert.That(mapSys.IsInitialized(entMan.GetComponent<MapComponent>(mapPos2Uid).MapId), Is.True,
                    "Deck +2 Roof map must auto-initialize when Deck 0 map initializes.");
            });

            // Locate the 4-deck MultiZGrid assembly (-1, 0, +1, +2)
            var query = entMan.EntityQueryEnumerator<MultiZGridComponent>();
            Assert.That(query.MoveNext(out assemblyUid, out var assembly), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(assembly.Decks.TryGetValue(-1, out gridNeg1Uid), Is.True);
                Assert.That(assembly.Decks.TryGetValue(0, out grid0Uid), Is.True);
                Assert.That(assembly.Decks.TryGetValue(1, out gridPos1Uid), Is.True);
                Assert.That(assembly.Decks.TryGetValue(2, out gridPos2Uid), Is.True);
                Assert.That(assembly.MasterDeck, Is.EqualTo(grid0Uid));
            });

            // Strict world pose alignment and gravity across all 4 decks
            var (posNeg1, rotNeg1) = xformSys.GetWorldPositionRotation(gridNeg1Uid);
            var (pos0, rot0) = xformSys.GetWorldPositionRotation(grid0Uid);
            var (posPos1, rotPos1) = xformSys.GetWorldPositionRotation(gridPos1Uid);
            var (posPos2, rotPos2) = xformSys.GetWorldPositionRotation(gridPos2Uid);

            Assert.Multiple(() =>
            {
                Assert.That((posNeg1 - pos0).Length(), Is.LessThan(0.001f));
                Assert.That((posPos1 - pos0).Length(), Is.LessThan(0.001f));
                Assert.That((posPos2 - pos0).Length(), Is.LessThan(0.001f));
                Assert.That(MathF.Abs((float) (rotNeg1 - rot0).Theta), Is.LessThan(0.001f));
                Assert.That(MathF.Abs((float) (rotPos1 - rot0).Theta), Is.LessThan(0.001f));
                Assert.That(MathF.Abs((float) (rotPos2 - rot0).Theta), Is.LessThan(0.001f));
                Assert.That(entMan.GetComponent<GravityComponent>(gridNeg1Uid).Enabled, Is.True);
                Assert.That(entMan.GetComponent<GravityComponent>(grid0Uid).Enabled, Is.True);
                Assert.That(entMan.GetComponent<GravityComponent>(gridPos1Uid).Enabled, Is.True);
                Assert.That(entMan.GetComponent<GravityComponent>(gridPos2Uid).Enabled, Is.True);
            });

            // Verify ZERO explicit RoofComponent / ImplicitRoofComponent on all Multi-Z decks:
            // roofs are strictly physical airtight floor tiles on the deck above!
            Assert.Multiple(() =>
            {
                foreach (var deckUid in new[] { gridNeg1Uid, grid0Uid, gridPos1Uid, gridPos2Uid })
                {
                    Assert.That(entMan.HasComponent<RoofComponent>(deckUid), Is.False,
                        $"Multi-Z deck {deckUid} must not carry RoofComponent.");
                    Assert.That(entMan.HasComponent<ImplicitRoofComponent>(deckUid), Is.False,
                        $"Multi-Z deck {deckUid} must not carry ImplicitRoofComponent.");
                }

                Assert.That(zLevels.HasAirtightFloorAbove(grid0Uid, new Vector2i(33, 18)), Is.True,
                    "Deck 0 Spawn Room must be roofed by a real airtight floor tile on Deck +1.");
                Assert.That(zLevels.HasAirtightFloorAbove(gridPos1Uid, new Vector2i(33, 10)), Is.True,
                    "Deck +1 Central Atrium must be roofed by a real airtight floor tile on Deck +2.");
                Assert.That(zLevels.HasAirtightFloorAbove(gridPos1Uid, new Vector2i(41, 6)), Is.True,
                    "Deck +1 Sealed Server Room must be roofed by a real airtight floor tile on Deck +2.");
                Assert.That(zLevels.HasAirtightFloorAbove(gridPos1Uid, new Vector2i(24, 12)), Is.False,
                    "Deck +1 NW Space Terrace must have NO floor tile on Deck +2 above it.");
                Assert.That(zLevels.HasAirtightFloorAbove(gridPos1Uid, new Vector2i(25, 3)), Is.False,
                    "Deck +1 SW Skylight Room must have NO floor tile on Deck +2 above it.");
            });

            // Verify paired stacked 4-entity stairs:
            //   1x Deck -1 <-> Deck 0: ZStairStepUp (37,9) + ZStairLower (37,10) <-> ZStairUpper (37,10) + ZStairStepDown (37,11)
            //   1x Deck 0 <-> Deck +1: ZStairStepUp (30,9) + ZStairLower (30,10) <-> ZStairUpper (30,10) + ZStairStepDown (30,11)
            //   2x Deck -1 <-> Deck 0: (30..31, 2)
            //   3x Deck 0 <-> Deck +1: (33..35, 10)
            stair0To1Lower = FindAnchoredWithComp<ZStairComponent>(entMan, mapSys, grid0Uid, new Vector2i(30, 10));
            stair0To1Upper = FindAnchoredWithComp<ZStairComponent>(entMan, mapSys, gridPos1Uid, new Vector2i(30, 10));
            stairNeg1To0Lower = FindAnchoredWithComp<ZStairComponent>(entMan, mapSys, gridNeg1Uid, new Vector2i(37, 10));
            stairNeg1To0Upper = FindAnchoredWithComp<ZStairComponent>(entMan, mapSys, grid0Uid, new Vector2i(37, 10));

            var stepUp0To1 = FindAnchoredWithComp<ZStairStepComponent>(entMan, mapSys, grid0Uid, new Vector2i(30, 9));
            var stepDown0To1 = FindAnchoredWithComp<ZStairStepComponent>(entMan, mapSys, gridPos1Uid, new Vector2i(30, 11));
            var stepUpNeg1To0 = FindAnchoredWithComp<ZStairStepComponent>(entMan, mapSys, gridNeg1Uid, new Vector2i(37, 9));
            var stepDownNeg1To0 = FindAnchoredWithComp<ZStairStepComponent>(entMan, mapSys, grid0Uid, new Vector2i(37, 11));

            Assert.Multiple(() =>
            {
                Assert.That(entMan.GetComponent<ZStairComponent>(stair0To1Lower).PairedStair, Is.EqualTo(stair0To1Upper));
                Assert.That(entMan.GetComponent<ZStairComponent>(stair0To1Upper).PairedStair, Is.EqualTo(stair0To1Lower));
                Assert.That(entMan.GetComponent<ZStairComponent>(stairNeg1To0Lower).PairedStair, Is.EqualTo(stairNeg1To0Upper));
                Assert.That(entMan.GetComponent<ZStairComponent>(stairNeg1To0Upper).PairedStair, Is.EqualTo(stairNeg1To0Lower));

                // 2x wide stairs (Deck -1 <-> Deck 0) at (30..31, 2)
                for (var x = 30; x <= 31; x++)
                {
                    var low2 = FindAnchoredWithComp<ZStairComponent>(entMan, mapSys, gridNeg1Uid, new Vector2i(x, 2));
                    var up2 = FindAnchoredWithComp<ZStairComponent>(entMan, mapSys, grid0Uid, new Vector2i(x, 2));
                    Assert.That(entMan.GetComponent<ZStairComponent>(low2).PairedStair, Is.EqualTo(up2));
                    Assert.That(entMan.GetComponent<ZStairComponent>(up2).PairedStair, Is.EqualTo(low2));
                }

                // 3x wide stairs (Deck 0 <-> Deck +1) at (33..35, 10)
                for (var x = 33; x <= 35; x++)
                {
                    var low3 = FindAnchoredWithComp<ZStairComponent>(entMan, mapSys, grid0Uid, new Vector2i(x, 10));
                    var up3 = FindAnchoredWithComp<ZStairComponent>(entMan, mapSys, gridPos1Uid, new Vector2i(x, 10));
                    Assert.That(entMan.GetComponent<ZStairComponent>(low3).PairedStair, Is.EqualTo(up3));
                    Assert.That(entMan.GetComponent<ZStairComponent>(up3).PairedStair, Is.EqualTo(low3));
                }

                // Entry-side sprite orientation checks: lower pieces face South (0°), upper pieces face North (180°).
                Assert.That(entMan.GetComponent<TransformComponent>(stair0To1Lower).LocalRotation.GetCardinalDir(), Is.EqualTo(Direction.South));
                Assert.That(entMan.GetComponent<TransformComponent>(stepUp0To1).LocalRotation.GetCardinalDir(), Is.EqualTo(Direction.South));
                Assert.That(entMan.GetComponent<TransformComponent>(stair0To1Upper).LocalRotation.GetCardinalDir(), Is.EqualTo(Direction.North));
                Assert.That(entMan.GetComponent<TransformComponent>(stepDown0To1).LocalRotation.GetCardinalDir(), Is.EqualTo(Direction.North));
                Assert.That(entMan.GetComponent<TransformComponent>(stepUpNeg1To0).LocalRotation.GetCardinalDir(), Is.EqualTo(Direction.South));
                Assert.That(entMan.GetComponent<TransformComponent>(stepDownNeg1To0).LocalRotation.GetCardinalDir(), Is.EqualTo(Direction.North));
            });

            // Verify 3-deck central ladder chain at (32, 12) and 4-deck east ladder up to Deck +2 Roof at (41, 12)
            ladderNeg1 = FindAnchoredWithComp<ZLadderComponent>(entMan, mapSys, gridNeg1Uid, new Vector2i(32, 12));
            ladder0 = FindAnchoredWithComp<ZLadderComponent>(entMan, mapSys, grid0Uid, new Vector2i(32, 12));
            ladderPos1 = FindAnchoredWithComp<ZLadderComponent>(entMan, mapSys, gridPos1Uid, new Vector2i(32, 12));
            eastLadderPos1 = FindAnchoredWithComp<ZLadderComponent>(entMan, mapSys, gridPos1Uid, new Vector2i(41, 12));
            eastLadderPos2 = FindAnchoredWithComp<ZLadderComponent>(entMan, mapSys, gridPos2Uid, new Vector2i(41, 12));

            var lNeg1Comp = entMan.GetComponent<ZLadderComponent>(ladderNeg1);
            var l0Comp = entMan.GetComponent<ZLadderComponent>(ladder0);
            var lPos1Comp = entMan.GetComponent<ZLadderComponent>(ladderPos1);
            var eastL1Comp = entMan.GetComponent<ZLadderComponent>(eastLadderPos1);
            var eastL2Comp = entMan.GetComponent<ZLadderComponent>(eastLadderPos2);

            Assert.Multiple(() =>
            {
                Assert.That(lNeg1Comp.LinkedUp, Is.EqualTo(ladder0));
                Assert.That(l0Comp.LinkedDown, Is.EqualTo(ladderNeg1));
                Assert.That(l0Comp.LinkedUp, Is.EqualTo(ladderPos1));
                Assert.That(lPos1Comp.LinkedDown, Is.EqualTo(ladder0));
                Assert.That(eastL1Comp.LinkedUp, Is.EqualTo(eastLadderPos2));
                Assert.That(eastL2Comp.LinkedDown, Is.EqualTo(eastLadderPos1));
            });
        });

        // 2) Run atmospheric simulation ticks and verify pressurized vs. space-exposed rooms across all 3 decks!
        await Pair.RunTicksSync(120);

        await server.WaitAssertion(() =>
        {
            var spawnAir = atmos.GetTileMixture(grid0Uid, map0Uid, new Vector2i(33, 18));
            var deckPos1Atrium = atmos.GetTileMixture(gridPos1Uid, mapPos1Uid, new Vector2i(33, 10));
            var deckPos1OpenBalcony = atmos.GetTileMixture(gridPos1Uid, mapPos1Uid, new Vector2i(33, 6));
            var deck0Hub = atmos.GetTileMixture(grid0Uid, map0Uid, new Vector2i(33, 6));
            var deckNeg1Hub = atmos.GetTileMixture(gridNeg1Uid, mapNeg1Uid, new Vector2i(33, 6));
            var deckNeg1SwVault = atmos.GetTileMixture(gridNeg1Uid, mapNeg1Uid, new Vector2i(25, 3));

            var deckPos1NwUnroofed = atmos.GetTileMixture(gridPos1Uid, mapPos1Uid, new Vector2i(24, 12));
            var deckPos1SwUnroofed = atmos.GetTileMixture(gridPos1Uid, mapPos1Uid, new Vector2i(24, 3));
            var deck0SwSkylight = atmos.GetTileMixture(grid0Uid, map0Uid, new Vector2i(25, 3));
            var deck0NwOpenPit = atmos.GetTileMixture(grid0Uid, map0Uid, new Vector2i(24, 12));
            var deckNeg1NwVoidBay = atmos.GetTileMixture(gridNeg1Uid, mapNeg1Uid, new Vector2i(24, 12));

            Assert.Multiple(() =>
            {
                // Pressurized rooms stay breathable (~101 kPa)
                Assert.That(spawnAir!.Pressure, Is.GreaterThan(80f),
                    "Deck 0 Spawn Room outside Deck +1's footprint must stay roofed and pressurized.");
                Assert.That(deckPos1Atrium!.Pressure, Is.GreaterThan(80f),
                    "Deck +1 Roofed Atrium must remain pressurized.");
                Assert.That(deckPos1OpenBalcony!.Pressure, Is.GreaterThan(80f),
                    "Deck +1 Roofed Atrium OpenSpace tile must equalize with Deck 0 and remain pressurized.");
                Assert.That(deck0Hub!.Pressure, Is.GreaterThan(80f),
                    "Deck 0 Central Hub must remain pressurized.");
                Assert.That(deckNeg1Hub!.Pressure, Is.GreaterThan(80f),
                    "Deck -1 Central Sublevel must remain pressurized.");
                Assert.That(deckNeg1SwVault!.Pressure, Is.GreaterThan(80f),
                    "Deck -1 SW Sub-Vault shielded by Deck 0's solid floor must remain pressurized.");

                // Space-exposed rooms (unroofed roofs and open floors) stay vacuum
                Assert.That(deckPos1NwUnroofed!.Pressure, Is.LessThan(5f),
                    "Deck +1 NW Unroofed Space Terrace must vent to space.");
                Assert.That(deckPos1SwUnroofed!.Pressure, Is.LessThan(5f),
                    "Deck +1 SW Unroofed Skylight Room must vent to space.");
                Assert.That(deck0SwSkylight!.Pressure, Is.LessThan(5f),
                    "Deck 0 SW Chamber beneath Deck +1's unroofed skylight must vent to space.");
                Assert.That(deck0NwOpenPit!.Pressure, Is.LessThan(5f),
                    "Deck 0 NW Open-Floor Space Shaft must vent to space.");
                Assert.That(deckNeg1NwVoidBay!.Pressure, Is.LessThan(5f),
                    "Deck -1 NW Open-Floor Void Bay (no Deck -2) must vent downward to space.");
            });

            // 3) Verify cross-deck Oxyd fiber network routing across all 3 decks
            var routerNeg1 = FindAnchoredWithComp<NetworkRouterComponent>(entMan, mapSys, gridNeg1Uid, new Vector2i(41, 8));
            var router0 = FindAnchoredWithComp<NetworkRouterComponent>(entMan, mapSys, grid0Uid, new Vector2i(41, 8));
            var routerPos1 = FindAnchoredWithComp<NetworkRouterComponent>(entMan, mapSys, gridPos1Uid, new Vector2i(41, 8));
            var netNeg1 = routerSys.GetRouterNetwork(routerNeg1);
            var net0 = routerSys.GetRouterNetwork(router0);
            var netPos1 = routerSys.GetRouterNetwork(routerPos1);
            Assert.Multiple(() =>
            {
                Assert.That(net0, Is.Not.Null);
                Assert.That(netNeg1, Is.EqualTo(net0), "Fiber riser must unite Deck -1 and Deck 0 routers.");
                Assert.That(netPos1, Is.EqualTo(net0), "Fiber riser must unite Deck +1 and Deck 0 routers.");
            });
        });

        // 4) Verify ladder climbing across all 3 decks (with cross-Z pulling) + smooth stair descent without bounce-back!
        EntityUid climber = default;
        EntityUid crate = default;

        await server.WaitAssertion(() =>
        {
            climber = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(gridNeg1Uid, new Vector2(32.5f, 12.5f)));
            crate = entMan.SpawnEntity("CrateGenericSteel", new EntityCoordinates(gridNeg1Uid, new Vector2(32.5f, 11.8f)));
            Assert.That(pullSys.TryStartPull(climber, crate), Is.True);

            // Climb UP Deck -1 -> Deck 0 -> Deck +1 via central ladder
            var lNeg1Comp = entMan.GetComponent<ZLadderComponent>(ladderNeg1);
            Assert.That(ladderSys.TryClimb(climber, (ladderNeg1, lNeg1Comp), +1), Is.True);
            Assert.That(entMan.GetComponent<TransformComponent>(climber).MapUid, Is.EqualTo(map0Uid));
            Assert.That(entMan.GetComponent<TransformComponent>(crate).MapUid, Is.EqualTo(map0Uid),
                "ZPullingSystem must bring pulled crate up ladder onto Deck 0.");

            var l0Comp = entMan.GetComponent<ZLadderComponent>(ladder0);
            Assert.That(ladderSys.TryClimb(climber, (ladder0, l0Comp), +1), Is.True);
            Assert.That(entMan.GetComponent<TransformComponent>(climber).MapUid, Is.EqualTo(mapPos1Uid));
            Assert.That(entMan.GetComponent<TransformComponent>(crate).MapUid, Is.EqualTo(mapPos1Uid),
                "ZPullingSystem must bring pulled crate up ladder onto Deck +1.");
            Assert.That(entMan.GetComponent<PullerComponent>(climber).Pulling, Is.EqualTo(crate));

            // Now test smooth stair descent: step onto Deck +1 ZStairUpper descent zone at (30, 10) (y=10.25)
            pullSys.TryStopPull(crate, entMan.GetComponent<PullableComponent>(crate), climber);
            xformSys.SetCoordinates(climber, new EntityCoordinates(gridPos1Uid, new Vector2(30.5f, 10.25f)));
            entMan.EnsureComponent<ActiveZPhysicsComponent>(climber);
        });

        await Pair.RunTicksSync(25);

        await server.WaitAssertion(() =>
        {
            Assert.That(entMan.GetComponent<TransformComponent>(climber).MapUid, Is.EqualTo(map0Uid),
                "Stepping onto Deck +1 ZStairUpper stairwell must descend smoothly onto Deck 0 without bouncing back up!");

            // 5) Verify chunk-verified full-PVS gating on the 4-deck Dev showcase:
            //    - Far north of the showcase on Deck 0 (solid floor, >20 tiles from stairs/sublevel): 0 extra deck eyes
            //    - Inside Deck 0 South Test Hall (near ZStairLower & openings): 1 full-PVS eye on Deck +1 and Deck -1
            //    - On Deck +1 Roofed Atrium overlooking Deck 0 OpenSpace & stacked glass floor: 1 full-PVS eye on Deck 0 & Deck -1
            server.CfgMan.SetCVar(OxydCvars.ZPvsHysteresisSeconds, 1.5f);
            var session = Pair.Player ?? playerMan.Sessions.First();
            playerMan.SetAttachedEntity(session, climber);
            xformSys.SetCoordinates(climber, new EntityCoordinates(grid0Uid, new Vector2(33.5f, 35.5f)));
        });

        await Pair.RunTicksSync(55); // exceed PVS hysteresis (1.5s)

        await server.WaitAssertion(() =>
        {
            var session = Pair.Player ?? playerMan.Sessions.First();
            pvsSys.ForceEvaluateSession(session);
            Assert.Multiple(() =>
            {
                Assert.That(pvsSys.GetActiveApertureEyeCount(session, depthFilter: -1), Is.EqualTo(0),
                    "Viewer on Deck 0 far north of the sublevel showcase must receive ZERO Deck -1 PVS eyes.");
                Assert.That(pvsSys.GetActiveApertureEyeCount(session, depthFilter: 1), Is.EqualTo(0),
                    "Viewer on Deck 0 far from upward stairs must receive ZERO Deck +1 PVS eyes.");
            });

            // Move viewer into Deck 0 South Test Hall near upward stair (30, 11) and openings/glass
            xformSys.SetCoordinates(climber, new EntityCoordinates(grid0Uid, new Vector2(31.5f, 11.5f)));
        });

        await Pair.RunTicksSync(3);

        await server.WaitAssertion(() =>
        {
            var session = Pair.Player ?? playerMan.Sessions.First();
            pvsSys.ForceEvaluateSession(session);
            Assert.Multiple(() =>
            {
                Assert.That(pvsSys.GetActiveApertureEyeCount(session, depthFilter: 1), Is.EqualTo(1),
                    "Viewer near Deck 0 ZStairLower must receive 1 full-PVS Deck +1 eye via stair chunk storage.");
                Assert.That(pvsSys.GetActiveApertureEyeCount(session, depthFilter: -1), Is.EqualTo(1),
                    "Viewer in Deck 0 South Test Hall must receive 1 full-PVS Deck -1 eye via opening chunk storage.");
            });

            // Move viewer onto Deck +1 Roofed Atrium overlooking Deck 0 OpenSpace (31..35, 5..7) & stacked glass (33..35, 2..3)
            xformSys.SetCoordinates(climber, new EntityCoordinates(gridPos1Uid, new Vector2(33.5f, 8.5f)));
        });

        await Pair.RunTicksSync(3);

        await server.WaitAssertion(() =>
        {
            var session = Pair.Player ?? playerMan.Sessions.First();
            pvsSys.ForceEvaluateSession(session);
            Assert.Multiple(() =>
            {
                Assert.That(pvsSys.GetActiveApertureEyeCount(session, depthFilter: 0), Is.EqualTo(1),
                    "Viewer on Deck +1 Atrium balcony overlooking OpenSpace must receive 1 full-PVS Deck 0 eye.");
                Assert.That(pvsSys.GetActiveApertureEyeCount(session, depthFilter: -1), Is.EqualTo(1),
                    "Viewer on Deck +1 Atrium overlooking stacked glass floors must cascade 1 full-PVS Deck -1 eye.");
            });

            // 6) Live airlock breach AND live roof-floor breach proofs:
            //    a) Open Deck +1 (28, 3) airlock connecting pressurized Atrium to open-sky SW room
            //    b) Remove Deck +2 Plating floor tile at (41, 6) above Deck +1's sealed East Server Room!
            var airlockUid = FindAnchoredWithComp<DoorComponent>(entMan, mapSys, gridPos1Uid, new Vector2i(28, 3));
            var doorComp = entMan.GetComponent<DoorComponent>(airlockUid);
            doorSys.StartOpening(airlockUid, doorComp);

            var gridPos2Comp = entMan.GetComponent<MapGridComponent>(gridPos2Uid);
            mapSys.SetTile(gridPos2Uid, gridPos2Comp, new Vector2i(41, 6), Tile.Empty);
        });

        await Pair.RunTicksSync(320);

        await server.WaitAssertion(() =>
        {
            var atriumAfterBreach = atmos.GetTileMixture(gridPos1Uid, mapPos1Uid, new Vector2i(29, 3));
            var serverRoomAfterRoofBreach = atmos.GetTileMixture(gridPos1Uid, mapPos1Uid, new Vector2i(41, 6));
            Assert.Multiple(() =>
            {
                Assert.That(atriumAfterBreach!.Pressure, Is.LessThan(70f),
                    "Opening airlock between pressurized Deck +1 room and open-sky space room must depressurize the room.");
                Assert.That(serverRoomAfterRoofBreach!.Pressure, Is.LessThan(35f),
                    "Removing Deck +2's roof floor tile at (41, 6) must physically vent Deck +1's sealed East Server Room to space.");
            });
        });
    }

    private static EntityUid FindAnchoredWithComp<T>(
        IEntityManager entMan,
        SharedMapSystem mapSys,
        EntityUid gridUid,
        Vector2i tile) where T : IComponent
    {
        var grid = entMan.GetComponent<MapGridComponent>(gridUid);
        foreach (var uid in mapSys.GetAnchoredEntities(gridUid, grid, tile))
        {
            if (entMan.HasComponent<T>(uid))
                return uid;
        }

        Assert.Fail($"Expected anchored entity with {typeof(T).Name} on grid {gridUid} tile {tile}.");
        return EntityUid.Invalid;
    }
}
