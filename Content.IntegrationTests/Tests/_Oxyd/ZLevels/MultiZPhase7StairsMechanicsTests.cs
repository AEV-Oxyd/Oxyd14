#nullable enable
using System.Linq;
using System.Numerics;
using Content.IntegrationTests.Fixtures;
using Content.Server._Oxyd.ZLevels.Pvs;
using Content.Server._Oxyd.ZLevels.Systems;
using Content.Server.Explosion.EntitySystems;
using Content.Server.Gravity;
using Content.Server.Power.EntitySystems;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Stairs;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.CCVar;
using Content.Shared.Damage.Systems;
using Content.Shared.Gravity;
using Content.Shared.Maps;
using Content.Shared.Movement.Pulling.Components;
using Content.Shared.Movement.Pulling.Systems;
using Content.Shared.Power.Components;
using Content.Shared.Throwing;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Player;

namespace Content.IntegrationTests.Tests._Oxyd.ZLevels;

[TestFixture]
public sealed partial class MultiZPhase7StairsMechanicsTests : GameTest
{
    public override PoolSettings PoolSettings => new()
    {
        Connected = true,
        Dirty = true,
    };

    [Test]
    public async Task TestContinuousStairsPortalClampingPullingThrowingGravityAndExplosions()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var xformSys = server.System<SharedTransformSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var stairSys = server.System<SharedZStairSystem>();
        var pullSys = server.System<PullingSystem>();
        var throwSys = server.System<ThrowingSystem>();
        var explosionSys = server.System<ExplosionSystem>();
        var gravSys = server.System<GravitySystem>();
        var turfSys = server.System<TurfSystem>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        EntityUid mapNeg1Uid = default;
        EntityUid map0Uid = default;
        EntityUid map1Uid = default;
        MapId map0Id = default;
        MapId map1Id = default;
        EntityUid gridNeg1Uid = default;
        EntityUid grid0Uid = default;
        EntityUid grid1Uid = default;
        EntityUid stairLower = default;
        EntityUid stairUpper = default;
        EntityUid puller = default;
        EntityUid pulledCrate = default;
        EntityUid thrownItem = default;

        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(CCVars.PathfindingEnabled, true);
            var platingId = tileDefMan["Plating"].TileId;
            var stairwellId = tileDefMan["StairwellOpen"].TileId;
            var openSpaceId = tileDefMan["OpenSpace"].TileId;

            var net = zLevels.CreateZNetwork();
            mapNeg1Uid = zLevels.EnsureMapAtDepth(net.Owner, -1, "Deck -1").Owner;
            map0Uid = zLevels.EnsureMapAtDepth(net.Owner, 0, "Deck 0").Owner;
            map1Uid = zLevels.EnsureMapAtDepth(net.Owner, 1, "Deck +1").Owner;
            map0Id = entMan.GetComponent<MapComponent>(map0Uid).MapId;
            map1Id = entMan.GetComponent<MapComponent>(map1Uid).MapId;

            var gridNeg1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(mapNeg1Uid).MapId);
            var grid0 = mapSys.CreateGridEntity(map0Id);
            var grid1 = mapSys.CreateGridEntity(map1Id);
            gridNeg1Uid = gridNeg1.Owner;
            grid0Uid = grid0.Owner;
            grid1Uid = grid1.Owner;

            foreach (var g in new[] { gridNeg1, grid0, grid1 })
            {
                entMan.EnsureComponent<GravityComponent>(g.Owner);
                for (var x = 0; x < 16; x++)
                {
                    for (var y = 0; y < 16; y++)
                    {
                        mapSys.SetTile(g.Owner, g.Comp, new Vector2i(x, y), new Tile(platingId));
                    }
                }
            }

            // Stacked stairwell cutout on Deck +1 at (4, 4), solid wall blocking Deck +1 at (4, 7) to test portal clamping!
            mapSys.SetTile(grid1Uid, grid1.Comp, new Vector2i(4, 4), new Tile(stairwellId));
            entMan.SpawnEntity("WallSolid", new EntityCoordinates(grid1Uid, new Vector2(4.5f, 7.5f)));

            // Open drop pit on Deck 0 at (10..12, 4) for Z-throwing arc test
            mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(10, 4), new Tile(openSpaceId));
            mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(11, 4), new Tile(openSpaceId));
            mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(12, 4), new Tile(openSpaceId));

            var assembly = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: false, name: "StairStation");
            zLevels.AttachDeckGrid(assembly.Owner, gridNeg1Uid, -1);
            zLevels.AttachDeckGrid(assembly.Owner, grid0Uid, 0, makeMaster: true);
            zLevels.AttachDeckGrid(assembly.Owner, grid1Uid, 1);

            // 1) Assembly-wide gravity: activate an AssemblyWide GravityGenerator on Deck -1 -> enables gravity on ALL 3 decks!
            var gravGen = entMan.SpawnEntity("GravityGenerator", new EntityCoordinates(gridNeg1Uid, new Vector2(2.5f, 2.5f)));
            var evAct = new ChargedMachineActivatedEvent();
            entMan.EventBus.RaiseLocalEvent(gravGen, ref evAct);

            Assert.Multiple(() =>
            {
                Assert.That(entMan.GetComponent<GravityComponent>(gridNeg1Uid).Enabled, Is.True);
                Assert.That(entMan.GetComponent<GravityComponent>(grid0Uid).Enabled, Is.True,
                    "Assembly-wide GravityGenerator on Deck -1 must power gravity on Deck 0.");
                Assert.That(entMan.GetComponent<GravityComponent>(grid1Uid).Enabled, Is.True,
                    "Assembly-wide GravityGenerator on Deck -1 must power gravity on Deck +1.");
            });

            // 2) Stacked 4-Entity Stair Pair: Deck 0 (4, 4) facing South (0°) <-> Deck +1 (4, 4) facing North (180°)
            stairLower = entMan.SpawnAttachedTo("ZStairLower", new EntityCoordinates(grid0Uid, new Vector2(4.5f, 4.5f)), rotation: Angle.Zero);
            stairUpper = entMan.SpawnAttachedTo("ZStairUpper", new EntityCoordinates(grid1Uid, new Vector2(4.5f, 4.5f)), rotation: Angle.FromDegrees(180));

            var lowerComp = entMan.GetComponent<ZStairComponent>(stairLower);
            var upperComp = entMan.GetComponent<ZStairComponent>(stairUpper);

            Assert.Multiple(() =>
            {
                Assert.That(lowerComp.PairedStair, Is.EqualTo(stairUpper),
                    "ZStairLower must auto-link to stacked ZStairUpper directly above on Deck +1.");
                Assert.That(upperComp.PairedStair, Is.EqualTo(stairLower),
                    "ZStairUpper must auto-link back to stacked ZStairLower directly below on Deck 0.");
                Assert.That(lowerComp.PathPortalHandle, Is.GreaterThanOrEqualTo(0),
                    "Linked stair pair must register a bidirectional cross-Z NPC PathPortal.");
            });

            // Verify upward stair portal wall-clamping against WallSolid at (4, 7) on Deck +1
            Assert.That(stairSys.TryGetUpwardStairPortal(
                (stairLower, lowerComp),
                out _,
                out _,
                out _,
                out _,
                out var effectiveDepth,
                out var portalUpperMap), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(portalUpperMap, Is.EqualTo(map1Id));
                Assert.That(effectiveDepth, Is.LessThan(2.2f),
                    "Upward stair portal peek depth must clamp before WallSolid at (4, 7) on Deck +1.");
            });

            // Verify cross-stair cursor resolution onto Deck +1 inside the portal aperture
            var cursorInPortal = new MapCoordinates(new Vector2(4.5f, 5.2f), map0Id);
            Assert.That(stairSys.TryResolveCursorThroughUpwardStairPortal(cursorInPortal, out var resolvedCursor), Is.True);
            Assert.That(resolvedCursor.MapId, Is.EqualTo(map1Id),
                "Clicking inside an upward stair portal aperture must resolve target coordinates onto Deck +1.");

            // 3) Cross-Z Pulling continuity: puller pulls crate up stairs from Deck 0 -> Deck +1
            puller = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(grid0Uid, new Vector2(4.5f, 4.92f)));
            entMan.EnsureComponent<ZPhysicsComponent>(puller);
            pulledCrate = entMan.SpawnEntity("CrateGenericSteel", new EntityCoordinates(grid0Uid, new Vector2(4.5f, 4.2f)));
            Assert.That(pullSys.TryStartPull(puller, pulledCrate), Is.True);
            Assert.That(entMan.GetComponent<PullerComponent>(puller).Pulling, Is.EqualTo(pulledCrate));

            // Wake puller ZPhysics near top of stairs so SharedZPhysicsSystem transitions puller (+ pulled crate!) to Deck +1
            entMan.EnsureComponent<ActiveZPhysicsComponent>(puller);
            entMan.GetComponent<ZPhysicsComponent>(puller).LocalPosition = 0.96f;

            // 4) Z-Throwing arc: throw item across Deck 0 (9.5, 4.5) into open pit (10..12, 4) -> arcs up & falls to Deck -1!
            thrownItem = entMan.SpawnEntity("SheetSteel1", new EntityCoordinates(grid0Uid, new Vector2(9.5f, 4.5f)));
            throwSys.TryThrow(thrownItem, new Vector2(1.5f, 0f), baseThrowSpeed: 2.0f, playSound: false);
            Assert.That(entMan.TryGetComponent<ZPhysicsComponent>(thrownItem, out var thrownZ) && thrownZ.Velocity > 0f, Is.True,
                "ZThrowingSystem must impart upward Z-velocity arc to thrown items.");

            // 5) Cross-Z Explosion breaching Deck 0 solid floor at (12, 12) and propagating secondary wave to Deck -1
            explosionSys.QueueExplosion(
                new MapCoordinates(new Vector2(12.5f, 12.5f), map0Id),
                ExplosionSystem.DefaultExplosionPrototypeId,
                totalIntensity: 60f,
                slope: 2f,
                maxTileIntensity: 20f,
                cause: null,
                addLog: false);
        });

        await Pair.RunTicksSync(65);

        await server.WaitAssertion(() =>
        {
            var grid0Comp = entMan.GetComponent<MapGridComponent>(grid0Uid);
            var breachedTileRef = mapSys.GetTileRef(grid0Uid, grid0Comp, new Vector2i(12, 12));

            Assert.Multiple(() =>
            {
                Assert.That(entMan.GetComponent<TransformComponent>(puller).MapUid, Is.EqualTo(map1Uid),
                    "Puller walking up ZStairLower must ascend onto Deck +1.");
                Assert.That(entMan.GetComponent<TransformComponent>(pulledCrate).MapUid, Is.EqualTo(map1Uid),
                    "ZPullingSystem must bring pulled crate across stairs onto Deck +1.");
                Assert.That(entMan.GetComponent<PullerComponent>(puller).Pulling, Is.EqualTo(pulledCrate),
                    "ZPullingSystem must preserve active pull joint after cross-Z stair transition.");
                Assert.That(entMan.GetComponent<TransformComponent>(thrownItem).MapUid, Is.EqualTo(mapNeg1Uid),
                    "Thrown item arcing over open floor cutout must fall down to Deck -1.");
                Assert.That(turfSys.IsTileOpenFloorZ(breachedTileRef.Tile), Is.True,
                    "High-intensity explosion on Deck 0 must breach solid floor plating into OpenSpace.");
            });
        });

        // 6) Upward stair PVS peeking: viewer on Deck 0 with LOS to ZStairLower gets an upper Deck +1 peek eye;
        // placing a solid wall between viewer and stair removes the upper peek eye!
        var pvsSys = server.System<ZVisibilityPvsSystem>();
        var playerMan = server.ResolveDependency<Robust.Server.Player.IPlayerManager>();
        var session = Pair.Player ?? playerMan.Sessions.First();
        EntityUid viewer = default;
        EntityUid blockerWall = default;

        await server.WaitAssertion(() =>
        {
            viewer = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(grid0Uid, new Vector2(4.5f, 2.5f)));
            playerMan.SetAttachedEntity(session, viewer);
        });

        await Pair.RunTicksSync(3);

        await server.WaitAssertion(() =>
        {
            pvsSys.ForceEvaluateSession(session);
            Assert.That(pvsSys.GetActiveApertureEyeCount(session, depthFilter: 1), Is.GreaterThanOrEqualTo(1),
                "Viewer with clear LOS to ZStairLower on Deck 0 must receive an upward Deck +1 PVS peek aperture eye.");

            // Place solid wall blocking LOS between viewer (4,2) and stair (4,4) at (4,3)
            blockerWall = entMan.SpawnEntity("WallSolid", new EntityCoordinates(grid0Uid, new Vector2(4.5f, 3.5f)));
        });

        await Pair.RunTicksSync(55); // wait past PVS hysteresis (1.5s = 45 ticks)

        await server.WaitAssertion(() =>
        {
            pvsSys.ForceEvaluateSession(session);
            Assert.That(pvsSys.GetActiveApertureEyeCount(session, depthFilter: 1), Is.EqualTo(0),
                "Solid wall blocking LOS to ZStairLower must stop streaming Deck +1 upward stair PVS aperture.");
            Assert.That(entMan.EntityExists(blockerWall), Is.True);
        });
    }

    [Test]
    public async Task TestStairDirectionalBackWallBlockingAndOpenSides()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var xformSys = server.System<SharedTransformSystem>();
        var physSys = server.System<SharedPhysicsSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        EntityUid map0Uid = default;
        EntityUid map1Uid = default;
        EntityUid grid0Uid = default;
        EntityUid grid1Uid = default;
        EntityUid mob = default;

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;
            var stairwellId = tileDefMan["StairwellOpen"].TileId;

            var net = zLevels.CreateZNetwork();
            map0Uid = zLevels.EnsureMapAtDepth(net.Owner, 0, "Deck 0").Owner;
            map1Uid = zLevels.EnsureMapAtDepth(net.Owner, 1, "Deck +1").Owner;
            var map0Id = entMan.GetComponent<MapComponent>(map0Uid).MapId;
            var map1Id = entMan.GetComponent<MapComponent>(map1Uid).MapId;

            var grid0 = mapSys.CreateGridEntity(map0Id);
            var grid1 = mapSys.CreateGridEntity(map1Id);
            grid0Uid = grid0.Owner;
            grid1Uid = grid1.Owner;

            foreach (var g in new[] { grid0, grid1 })
            {
                var grav = entMan.EnsureComponent<GravityComponent>(g.Owner);
                grav.Enabled = true;
                grav.Inherent = true;

                for (var x = 0; x < 14; x++)
                {
                    for (var y = 0; y < 14; y++)
                    {
                        mapSys.SetTile(g.Owner, g.Comp, new Vector2i(x, y), new Tile(platingId));
                    }
                }
            }

            mapSys.SetTile(grid1Uid, grid1.Comp, new Vector2i(6, 6), new Tile(stairwellId));

            var assembly = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: false, name: "StairWallTest");
            zLevels.AttachDeckGrid(assembly.Owner, grid0Uid, 0, makeMaster: true);
            zLevels.AttachDeckGrid(assembly.Owner, grid1Uid, 1);

            // Ascending North (+Y): ZStairLower at (6, 6) facing South (0°) <-> stacked ZStairUpper at (6, 6) facing North (180°)
            entMan.SpawnAttachedTo("ZStairLower", new EntityCoordinates(grid0Uid, new Vector2(6.5f, 6.5f)), rotation: Angle.Zero);
            entMan.SpawnAttachedTo("ZStairUpper", new EntityCoordinates(grid1Uid, new Vector2(6.5f, 6.5f)), rotation: Angle.FromDegrees(180));

            // 1) Try entering ZStairLower from BEHIND (North, Y > 7.0) heading South -> must be blocked!
            mob = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(grid0Uid, new Vector2(6.5f, 7.45f)));
            entMan.EnsureComponent<ZPhysicsComponent>(mob);
        });

        // Push steadily southward from behind ZStairLower (simulating holding S against the back wall)
        for (var i = 0; i < 6; i++)
        {
            await server.WaitAssertion(() => physSys.SetLinearVelocity(mob, new Vector2(0f, -4.0f)));
            await Pair.RunTicksSync(4);
        }

        await server.WaitAssertion(() =>
        {
            var xform = entMan.GetComponent<TransformComponent>(mob);
            Assert.Multiple(() =>
            {
                Assert.That(xform.MapUid, Is.EqualTo(map0Uid),
                    "Approaching ZStairLower from behind must not transition onto Deck +1.");
                Assert.That(xform.LocalPosition.Y, Is.GreaterThan(7.15f),
                    "ZStairLower directional back wall must block entry from behind (North).");
            });

            // 2) Entering ZStairLower from the WEST side -> open!
            xformSys.SetCoordinates(mob, new EntityCoordinates(grid0Uid, new Vector2(5.4f, 6.5f)));
        });

        for (var i = 0; i < 4; i++)
        {
            await server.WaitAssertion(() => physSys.SetLinearVelocity(mob, new Vector2(3.5f, 0f)));
            await Pair.RunTicksSync(4);
        }

        await server.WaitAssertion(() =>
        {
            var xform = entMan.GetComponent<TransformComponent>(mob);
            Assert.That(xform.LocalPosition.X, Is.GreaterThan(6.15f),
                "ZStairLower West side must remain open for entering the stairs.");

            // 3) Entering ZStairLower from the EAST side -> open!
            xformSys.SetCoordinates(mob, new EntityCoordinates(grid0Uid, new Vector2(7.6f, 6.5f)));
        });

        for (var i = 0; i < 4; i++)
        {
            await server.WaitAssertion(() => physSys.SetLinearVelocity(mob, new Vector2(-3.5f, 0f)));
            await Pair.RunTicksSync(4);
        }

        await server.WaitAssertion(() =>
        {
            var xform = entMan.GetComponent<TransformComponent>(mob);
            Assert.That(xform.LocalPosition.X, Is.LessThan(6.85f),
                "ZStairLower East side must remain open for entering the stairs.");

            // 4) Walking UP ZStairLower from the South entrance -> smoothly ascends onto Deck +1!
            xformSys.SetCoordinates(mob, new EntityCoordinates(grid0Uid, new Vector2(6.5f, 5.55f)));
        });

        for (var i = 0; i < 8; i++)
        {
            await server.WaitAssertion(() =>
            {
                if (entMan.GetComponent<TransformComponent>(mob).MapUid == map0Uid)
                    physSys.SetLinearVelocity(mob, new Vector2(0f, 3.5f));
            });
            await Pair.RunTicksSync(4);
        }

        await server.WaitAssertion(() =>
        {
            var xform = entMan.GetComponent<TransformComponent>(mob);
            Assert.That(xform.MapUid, Is.EqualTo(map1Uid),
                $"Walking up ZStairLower from its South entrance must smoothly ascend onto Deck +1 without snagging on the back wall (pos={xform.LocalPosition}).");

            // 5) On Deck +1, try entering ZStairUpper (6, 6) from BEHIND (South, Y < 6.0) heading North -> must be blocked!
            var zPhys = entMan.GetComponent<ZPhysicsComponent>(mob);
            zPhys.LocalPosition = 0f;
            zPhys.Velocity = 0f;
            zPhys.CachedStickyGround = false;
            zPhys.AscendingStair = false;
            zPhys.DescendingStair = false;

            xformSys.SetCoordinates(mob, new EntityCoordinates(grid1Uid, new Vector2(6.5f, 5.55f)));
        });

        for (var i = 0; i < 6; i++)
        {
            await server.WaitAssertion(() => physSys.SetLinearVelocity(mob, new Vector2(0f, 4.0f)));
            await Pair.RunTicksSync(4);
        }

        await server.WaitAssertion(() =>
        {
            var xform = entMan.GetComponent<TransformComponent>(mob);
            Assert.Multiple(() =>
            {
                Assert.That(xform.MapUid, Is.EqualTo(map1Uid),
                    "Approaching ZStairUpper from behind (South) must not fall into the stairwell.");
                Assert.That(xform.LocalPosition.Y, Is.LessThan(5.85f),
                    "ZStairUpper directional back wall must block entry from behind (South).");
            });

            // 6) Entering ZStairUpper (6, 6) from the North ZStairStepDown landing (6, 7) -> descends smoothly back onto Deck 0!
            xformSys.SetCoordinates(mob, new EntityCoordinates(grid1Uid, new Vector2(6.5f, 7.35f)));
        });

        for (var i = 0; i < 8; i++)
        {
            await server.WaitAssertion(() =>
            {
                if (entMan.GetComponent<TransformComponent>(mob).MapUid == map1Uid)
                    physSys.SetLinearVelocity(mob, new Vector2(0f, -3.5f));
            });
            await Pair.RunTicksSync(4);
        }

        await server.WaitAssertion(() =>
        {
            var xform = entMan.GetComponent<TransformComponent>(mob);
            Assert.That(xform.MapUid, Is.EqualTo(map0Uid),
                $"Walking onto ZStairUpper from its North landing must smoothly descend onto Deck 0 (pos={xform.LocalPosition}).");
        });
    }

    [Test]
    public async Task TestFastStairTraversalUpAndDownWithoutTeleportBackAndPrediction()
    {
        var server = Pair.Server;
        var client = Pair.Client;
        var entMan = server.EntMan;
        var cEntMan = client.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var xformSys = server.System<SharedTransformSystem>();
        var physSys = server.System<SharedPhysicsSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var playerMan = server.ResolveDependency<Robust.Server.Player.IPlayerManager>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        EntityUid map0Uid = default;
        EntityUid map1Uid = default;
        EntityUid grid0Uid = default;
        EntityUid grid1Uid = default;
        EntityUid mob = default;

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;
            var stairwellId = tileDefMan["StairwellOpen"].TileId;

            var net = zLevels.CreateZNetwork();
            map0Uid = zLevels.EnsureMapAtDepth(net.Owner, 0, "FastStair Deck 0").Owner;
            map1Uid = zLevels.EnsureMapAtDepth(net.Owner, 1, "FastStair Deck +1").Owner;
            var map0Id = entMan.GetComponent<MapComponent>(map0Uid).MapId;
            var map1Id = entMan.GetComponent<MapComponent>(map1Uid).MapId;

            var grid0 = mapSys.CreateGridEntity(map0Id);
            var grid1 = mapSys.CreateGridEntity(map1Id);
            grid0Uid = grid0.Owner;
            grid1Uid = grid1.Owner;

            foreach (var g in new[] { grid0, grid1 })
            {
                var grav = entMan.EnsureComponent<GravityComponent>(g.Owner);
                grav.Enabled = true;
                grav.Inherent = true;

                for (var x = 0; x < 14; x++)
                {
                    for (var y = 0; y < 14; y++)
                    {
                        mapSys.SetTile(g.Owner, g.Comp, new Vector2i(x, y), new Tile(platingId));
                    }
                }
            }

            mapSys.SetTile(grid1Uid, grid1.Comp, new Vector2i(6, 6), new Tile(stairwellId));

            var assembly = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: false, name: "FastStairStation");
            zLevels.AttachDeckGrid(assembly.Owner, grid0Uid, 0, makeMaster: true);
            zLevels.AttachDeckGrid(assembly.Owner, grid1Uid, 1);

            // Ascending North (+Y): ZStairLower at (6, 6) facing South (0°) <-> stacked ZStairUpper at (6, 6) facing North (180°)
            entMan.SpawnAttachedTo("ZStairLower", new EntityCoordinates(grid0Uid, new Vector2(6.5f, 6.5f)), rotation: Angle.Zero);
            entMan.SpawnAttachedTo("ZStairUpper", new EntityCoordinates(grid1Uid, new Vector2(6.5f, 6.5f)), rotation: Angle.FromDegrees(180));

            mob = entMan.SpawnAtPosition("MobHumanOxyd", new EntityCoordinates(grid0Uid, new Vector2(6.5f, 5.2f)));
            entMan.EnsureComponent<ZPhysicsComponent>(mob);

            var session = Pair.Player ?? playerMan.Sessions.First();
            playerMan.SetAttachedEntity(session, mob);
        });

        await Pair.RunTicksSync(5);

        // 1) Sprint FAST UP (10 m/s north) straight through ZStairLower -> must ascend to Deck +1 and NOT bounce back!
        for (var i = 0; i < 6; i++)
        {
            await server.WaitAssertion(() =>
            {
                if (entMan.GetComponent<TransformComponent>(mob).MapUid == map0Uid)
                    physSys.SetLinearVelocity(mob, new Vector2(0f, 10.0f));
            });
            await Pair.RunTicksSync(2);
        }

        // Let physics settle for 20 ticks to ensure no delayed bounce/teleport back to Deck 0!
        await Pair.RunTicksSync(20);

        await server.WaitAssertion(() =>
        {
            var xform = entMan.GetComponent<TransformComponent>(mob);
            Assert.Multiple(() =>
            {
                Assert.That(xform.MapUid, Is.EqualTo(map1Uid),
                    $"Sprinting fast up stairs must land and stay on Deck +1 without teleporting back (pos={xform.LocalPosition}).");
                Assert.That(xform.LocalPosition.Y, Is.GreaterThanOrEqualTo(6.5f),
                    "After fast ascent, player should be cleanly on the upper half of the stacked stairwell on Deck +1.");
            });
        });

        await client.WaitAssertion(() =>
        {
            var cMob = Pair.ToClientUid(mob);
            var cMap1 = Pair.ToClientUid(map1Uid);
            Assert.That(cEntMan.GetComponent<TransformComponent>(cMob).MapUid, Is.EqualTo(cMap1),
                "Client must agree that the predicted player entity ascended onto Deck +1.");
        });

        // 2) Sprint FAST DOWN (-10 m/s south) straight across ZStairStepDown (6, 7) & ZStairUpper (6, 6) -> must descend to Deck 0 and NOT bounce back up!
        await server.WaitAssertion(() =>
        {
            xformSys.SetCoordinates(mob, new EntityCoordinates(grid1Uid, new Vector2(6.5f, 7.6f)));
            physSys.SetLinearVelocity(mob, Vector2.Zero);
        });

        await Pair.RunTicksSync(3);

        for (var i = 0; i < 6; i++)
        {
            await server.WaitAssertion(() =>
            {
                if (entMan.GetComponent<TransformComponent>(mob).MapUid == map1Uid)
                    physSys.SetLinearVelocity(mob, new Vector2(0f, -10.0f));
            });
            await Pair.RunTicksSync(2);
        }

        await Pair.RunTicksSync(20);

        await server.WaitAssertion(() =>
        {
            var xform = entMan.GetComponent<TransformComponent>(mob);
            Assert.That(xform.MapUid, Is.EqualTo(map0Uid),
                $"Sprinting fast down stairs must land and stay on Deck 0 without teleporting back up (pos={xform.LocalPosition}).");
        });

        await client.WaitAssertion(() =>
        {
            var cMob = Pair.ToClientUid(mob);
            var cMap0 = Pair.ToClientUid(map0Uid);
            Assert.That(cEntMan.GetComponent<TransformComponent>(cMob).MapUid, Is.EqualTo(cMap0),
                "Client must agree that the predicted player entity descended onto Deck 0.");
        });
    }

    [Test]
    public async Task TestSolidFullTileEntitiesActAsFloorSupportFromDeckBelow()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        EntityUid map0Uid = default;
        EntityUid map1Uid = default;
        EntityUid grid0Uid = default;
        EntityUid grid1Uid = default;
        EntityUid wallSupport = default;
        EntityUid crateOverWall = default;
        EntityUid crateOverWindow = default;
        EntityUid crateOverAirlock = default;
        EntityUid crateOverRailing = default;

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;
            var openSpaceId = tileDefMan["OpenSpace"].TileId;

            var net = zLevels.CreateZNetwork();
            map0Uid = zLevels.EnsureMapAtDepth(net.Owner, 0, "Support Deck 0").Owner;
            map1Uid = zLevels.EnsureMapAtDepth(net.Owner, 1, "Support Deck +1").Owner;

            var grid0 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map0Uid).MapId);
            var grid1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map1Uid).MapId);
            grid0Uid = grid0.Owner;
            grid1Uid = grid1.Owner;

            foreach (var g in new[] { grid0, grid1 })
            {
                var grav = entMan.EnsureComponent<GravityComponent>(g.Owner);
                grav.Enabled = true;
                grav.Inherent = true;

                for (var x = 0; x < 14; x++)
                {
                    for (var y = 0; y < 10; y++)
                    {
                        mapSys.SetTile(g.Owner, g.Comp, new Vector2i(x, y), new Tile(platingId));
                    }
                }
            }

            // Open floor strip on Deck +1 directly above our Deck 0 test obstacles
            for (var x = 2; x <= 11; x++)
            {
                mapSys.SetTile(grid1Uid, grid1.Comp, new Vector2i(x, 5), new Tile(openSpaceId));
            }

            var assembly = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: false, name: "FloorSupportStation");
            zLevels.AttachDeckGrid(assembly.Owner, grid0Uid, 0, makeMaster: true);
            zLevels.AttachDeckGrid(assembly.Owner, grid1Uid, 1);

            // Deck 0 entities: full-tile solids (WallSolid, Window, closed Airlock) vs non-full-tile Railing
            wallSupport = entMan.SpawnAtPosition("WallSolid", new EntityCoordinates(grid0Uid, new Vector2(3.5f, 5.5f)));
            entMan.SpawnAtPosition("Window", new EntityCoordinates(grid0Uid, new Vector2(5.5f, 5.5f)));
            entMan.SpawnAtPosition("Airlock", new EntityCoordinates(grid0Uid, new Vector2(7.5f, 5.5f)));
            entMan.SpawnAtPosition("Railing", new EntityCoordinates(grid0Uid, new Vector2(9.5f, 5.5f)));

            // Drop crates onto the OpenSpace tiles of Deck +1 directly above each entity
            crateOverWall = entMan.SpawnAtPosition("CrateGenericSteel", new EntityCoordinates(grid1Uid, new Vector2(3.5f, 5.5f)));
            crateOverWindow = entMan.SpawnAtPosition("CrateGenericSteel", new EntityCoordinates(grid1Uid, new Vector2(5.5f, 5.5f)));
            crateOverAirlock = entMan.SpawnAtPosition("CrateGenericSteel", new EntityCoordinates(grid1Uid, new Vector2(7.5f, 5.5f)));
            crateOverRailing = entMan.SpawnAtPosition("CrateGenericSteel", new EntityCoordinates(grid1Uid, new Vector2(9.5f, 5.5f)));

            foreach (var crate in new[] { crateOverWall, crateOverWindow, crateOverAirlock, crateOverRailing })
            {
                var zPhys = entMan.EnsureComponent<ZPhysicsComponent>(crate);
                zPhys.LocalPosition = 0.25f;
                entMan.EnsureComponent<ActiveZPhysicsComponent>(crate);
            }
        });

        await Pair.RunTicksSync(45);

        await server.WaitAssertion(() =>
        {
            Assert.Multiple(() =>
            {
                Assert.That(entMan.GetComponent<TransformComponent>(crateOverWall).MapUid, Is.EqualTo(map1Uid),
                    "Solid WallSolid on Deck 0 must act as floor support and stop falling crates on Deck +1.");
                Assert.That(entMan.GetComponent<TransformComponent>(crateOverWindow).MapUid, Is.EqualTo(map1Uid),
                    "Full-tile Window on Deck 0 must act as floor support and stop falling crates on Deck +1.");
                Assert.That(entMan.GetComponent<TransformComponent>(crateOverAirlock).MapUid, Is.EqualTo(map1Uid),
                    "Closed full-tile Airlock on Deck 0 must act as floor support and stop falling crates on Deck +1.");
                Assert.That(entMan.GetComponent<TransformComponent>(crateOverRailing).MapUid, Is.EqualTo(map0Uid),
                    "Thin non-full-tile Railing on Deck 0 must NOT stop objects falling from Deck +1.");
            });

            // Now destroy the supporting wall on Deck 0 -> sleeping crate above must wake up and fall to Deck 0!
            entMan.DeleteEntity(wallSupport);
        });

        await Pair.RunTicksSync(45);

        await server.WaitAssertion(() =>
        {
            Assert.That(entMan.GetComponent<TransformComponent>(crateOverWall).MapUid, Is.EqualTo(map0Uid),
                "Deleting the supporting WallSolid on Deck 0 must wake the crate above and let it fall to Deck 0.");
        });
    }

    [Test]
    public async Task TestExplosionsSpreadAcrossOpenStairwellsAndMultiDeckShafts()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var explosionSys = server.System<ExplosionSystem>();
        var damageSys = server.System<DamageableSystem>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        MapId map0Id = default;
        MapId map1Id = default;
        EntityUid gridNeg1Uid = default;
        EntityUid grid0Uid = default;
        EntityUid grid1Uid = default;
        EntityUid crateUpperStair = default;
        EntityUid crateLowerStair = default;
        EntityUid crateDeepShaft = default;

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;
            var openSpaceId = tileDefMan["OpenSpace"].TileId;
            var stairwellId = tileDefMan["StairwellOpen"].TileId;

            var net = zLevels.CreateZNetwork();
            var mapNeg1Uid = zLevels.EnsureMapAtDepth(net.Owner, -1, "Blast Deck -1").Owner;
            var map0Uid = zLevels.EnsureMapAtDepth(net.Owner, 0, "Blast Deck 0").Owner;
            var map1Uid = zLevels.EnsureMapAtDepth(net.Owner, 1, "Blast Deck +1").Owner;
            map0Id = entMan.GetComponent<MapComponent>(map0Uid).MapId;
            map1Id = entMan.GetComponent<MapComponent>(map1Uid).MapId;

            var gridNeg1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(mapNeg1Uid).MapId);
            var grid0 = mapSys.CreateGridEntity(map0Id);
            var grid1 = mapSys.CreateGridEntity(map1Id);
            gridNeg1Uid = gridNeg1.Owner;
            grid0Uid = grid0.Owner;
            grid1Uid = grid1.Owner;

            foreach (var g in new[] { gridNeg1, grid0, grid1 })
            {
                for (var x = 0; x < 18; x++)
                {
                    for (var y = 0; y < 18; y++)
                    {
                        mapSys.SetTile(g.Owner, g.Comp, new Vector2i(x, y), new Tile(platingId));
                    }
                }
            }

            // 1) Offset open stairwell/pit at (6, 8) (2 tiles away from Deck 0 epicenter at (6, 6))
            mapSys.SetTile(grid1Uid, grid1.Comp, new Vector2i(6, 8), new Tile(stairwellId));
            mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(6, 8), new Tile(openSpaceId));

            // 2) Multi-deck vertical open shaft at (13, 13) through Deck +1 and Deck 0 down onto solid Deck -1
            mapSys.SetTile(grid1Uid, grid1.Comp, new Vector2i(13, 13), new Tile(openSpaceId));
            mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(13, 13), new Tile(openSpaceId));

            var assembly = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: false, name: "BlastStation");
            zLevels.AttachDeckGrid(assembly.Owner, gridNeg1Uid, -1);
            zLevels.AttachDeckGrid(assembly.Owner, grid0Uid, 0, makeMaster: true);
            zLevels.AttachDeckGrid(assembly.Owner, grid1Uid, 1);

            // Targets next to the offset stairwell on Deck +1 and Deck -1
            crateUpperStair = entMan.SpawnAtPosition("CrateGenericSteel", new EntityCoordinates(grid1Uid, new Vector2(6.5f, 9.5f)));
            crateLowerStair = entMan.SpawnAtPosition("CrateGenericSteel", new EntityCoordinates(gridNeg1Uid, new Vector2(6.5f, 8.5f)));

            // Target at the bottom of the 3-deck shaft on Deck -1 (2 decks below Deck +1 blast)
            crateDeepShaft = entMan.SpawnAtPosition("CrateGenericSteel", new EntityCoordinates(gridNeg1Uid, new Vector2(13.5f, 13.5f)));

            // Blast A: below solid breach threshold (28 < 30), offset from stairwell (6, 8) -> must spread through open stairwell!
            explosionSys.QueueExplosion(
                new MapCoordinates(new Vector2(6.5f, 7.5f), map0Id),
                ExplosionSystem.DefaultExplosionPrototypeId,
                totalIntensity: 28f,
                slope: 1.2f,
                maxTileIntensity: 12f,
                cause: null,
                addLog: false);

            // Blast B: on Deck +1 directly over 3-deck open shaft at (13.5, 13.5) -> must cascade Deck +1 -> Deck 0 -> Deck -1!
            explosionSys.QueueExplosion(
                new MapCoordinates(new Vector2(13.5f, 13.5f), map1Id),
                ExplosionSystem.DefaultExplosionPrototypeId,
                totalIntensity: 45f,
                slope: 2f,
                maxTileIntensity: 15f,
                cause: null,
                addLog: false);
        });

        await Pair.RunTicksSync(40);

        await server.WaitAssertion(() =>
        {
            var upperHit = entMan.Deleted(crateUpperStair) || damageSys.GetAllDamage(crateUpperStair).GetTotal() > 0;
            var lowerHit = entMan.Deleted(crateLowerStair) || damageSys.GetAllDamage(crateLowerStair).GetTotal() > 0;
            var deepHit = entMan.Deleted(crateDeepShaft) || damageSys.GetAllDamage(crateDeepShaft).GetTotal() > 0;

            Assert.Multiple(() =>
            {
                Assert.That(upperHit, Is.True,
                    "Explosion reaching an offset open stairwell on Deck 0 must spread upward onto Deck +1.");
                Assert.That(lowerHit, Is.True,
                    "Explosion reaching an offset open pit on Deck 0 must spread downward onto Deck -1.");
                Assert.That(deepHit, Is.True,
                    "Explosion over a 3-deck open shaft must cascade from Deck +1 through Deck 0 down onto Deck -1.");
            });
        });
    }
}
