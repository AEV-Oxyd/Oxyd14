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

            // Stairwell cutout on Deck +1 at (4, 4), solid wall blocking Deck +1 at (4, 6) to test portal clamping!
            mapSys.SetTile(grid1Uid, grid1.Comp, new Vector2i(4, 4), new Tile(stairwellId));
            entMan.SpawnEntity("WallSolid", new EntityCoordinates(grid1Uid, new Vector2(4.5f, 6.5f)));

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

            // 2) Continuous Stair Pair at (4, 4) connecting Deck 0 -> Deck +1 (ascending North, +Y)
            stairLower = entMan.SpawnEntity("ZStairLower", new EntityCoordinates(grid0Uid, new Vector2(4.5f, 4.5f)));
            stairUpper = entMan.SpawnEntity("ZStairUpper", new EntityCoordinates(grid1Uid, new Vector2(4.5f, 4.5f)));

            var lowerComp = entMan.GetComponent<ZStairComponent>(stairLower);
            var upperComp = entMan.GetComponent<ZStairComponent>(stairUpper);

            Assert.Multiple(() =>
            {
                Assert.That(lowerComp.PairedStair, Is.EqualTo(stairUpper),
                    "ZStairLower must auto-link to aligned ZStairUpper on Deck +1.");
                Assert.That(upperComp.PairedStair, Is.EqualTo(stairLower),
                    "ZStairUpper must auto-link back to ZStairLower on Deck 0.");
                Assert.That(lowerComp.PathPortalHandle, Is.GreaterThanOrEqualTo(0),
                    "Linked stair pair must register a bidirectional cross-Z NPC PathPortal.");
            });

            // Verify upward stair portal wall-clamping against WallSolid at (4, 6) on Deck +1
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
                    "Upward stair portal peek depth must clamp before WallSolid at (4, 6) on Deck +1.");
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

            // Ascending North (+Y) at (6, 6)
            entMan.SpawnEntity("ZStairLower", new EntityCoordinates(grid0Uid, new Vector2(6.5f, 6.5f)));
            entMan.SpawnEntity("ZStairUpper", new EntityCoordinates(grid1Uid, new Vector2(6.5f, 6.5f)));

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

            // 5) On Deck +1, try entering ZStairUpper from BEHIND (South, Y < 6.0) heading North -> must be blocked!
            var zPhys = entMan.GetComponent<ZPhysicsComponent>(mob);
            zPhys.LocalPosition = 0f;
            zPhys.Velocity = 0f;
            zPhys.CachedStickyGround = false;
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

            // 6) Entering ZStairUpper from the North top landing -> descends smoothly back onto Deck 0!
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
}
