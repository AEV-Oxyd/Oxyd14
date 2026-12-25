#nullable enable
using System.Linq;
using System.Numerics;
using Content.IntegrationTests.Fixtures;
using Content.Server._Oxyd.ZLevels.Pvs;
using Content.Server._Oxyd.ZLevels.Systems;
using Content.Shared._Oxyd.ZLevels.Components;
using Robust.Server.Player;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Player;

namespace Content.IntegrationTests.Tests._Oxyd.ZLevels;

[TestFixture]
public sealed partial class MultiZPhase3PvsTests : GameTest
{
    public override PoolSettings PoolSettings => new()
    {
        Connected = true,
        Dirty = true,
    };

    [Test]
    public async Task TestVisibilityFilteredPvsIndoorWallCascadeAndShipLockstep()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var xformSys = server.System<SharedTransformSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var pvsSys = server.System<ZVisibilityPvsSystem>();
        var eyeSys = server.System<SharedEyeSystem>();
        var playerMan = server.ResolveDependency<IPlayerManager>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        ICommonSession session = default!;
        EntityUid viewerUid = default;
        EntityUid gridNeg2Uid = default;
        EntityUid gridNeg1Uid = default;
        EntityUid grid0Uid = default;

        await server.WaitAssertion(() =>
        {
            session = playerMan.Sessions.First();
            var platingId = tileDefMan["Plating"].TileId;
            var openSpaceId = tileDefMan["OpenSpace"].TileId;

            var net = zLevels.CreateZNetwork();
            var mapNeg2 = zLevels.EnsureMapAtDepth(net.Owner, -2, "Deck -2");
            var mapNeg1 = zLevels.EnsureMapAtDepth(net.Owner, -1, "Deck -1");
            var map0 = zLevels.EnsureMapAtDepth(net.Owner, 0, "Deck 0");

            var gridNeg2 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(mapNeg2.Owner).MapId);
            var gridNeg1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(mapNeg1.Owner).MapId);
            var grid0 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map0.Owner).MapId);
            gridNeg2Uid = gridNeg2.Owner;
            gridNeg1Uid = gridNeg1.Owner;
            grid0Uid = grid0.Owner;

            var assembly = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: true, name: "PvsTestShip");
            zLevels.AttachDeckGrid(assembly.Owner, grid0Uid, 0, makeMaster: true);
            zLevels.AttachDeckGrid(assembly.Owner, gridNeg1Uid, -1);
            zLevels.AttachDeckGrid(assembly.Owner, gridNeg2Uid, -2);

            // Large 60x60 solid plating deck on all 3 levels so both (20,20) and remote camera (42,42) have zero exterior view
            for (var x = 0; x < 60; x++)
            {
                for (var y = 0; y < 60; y++)
                {
                    mapSys.SetTile(gridNeg2Uid, gridNeg2.Comp, new Vector2i(x, y), new Tile(platingId));
                    mapSys.SetTile(gridNeg1Uid, gridNeg1.Comp, new Vector2i(x, y), new Tile(platingId));
                    mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(x, y), new Tile(platingId));
                }
            }

            // Attach player to a viewer entity in the middle of the sealed room (20, 20)
            viewerUid = entMan.SpawnEntity("MobHuman", new EntityCoordinates(grid0Uid, new Vector2(20.5f, 20.5f)));
            playerMan.SetAttachedEntity(session, viewerUid);

            // 1. Sealed indoor room -> 0 lower-deck aperture eyes!
            pvsSys.ForceEvaluateSession(session);
            Assert.That(pvsSys.GetActiveApertureEyeCount(session), Is.EqualTo(0),
                "Sealed indoor room must stream zero lower-deck aperture eyes.");

            // 2. Cut an OpenSpace hole at (24, 20) BEHIND a wall barrier at x=22 (y=15..25)
            for (var y = 15; y <= 25; y++)
            {
                entMan.SpawnEntity("WallSolid", new EntityCoordinates(grid0Uid, new Vector2(22.5f, y + 0.5f)));
            }

            mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(24, 20), new Tile(openSpaceId));
            pvsSys.ForceEvaluateSession(session);
            Assert.That(pvsSys.GetActiveApertureEyeCount(session), Is.EqualTo(0),
                "Openings behind solid walls must be culled by server 2D shadowcast.");

            // 3. Cut an OpenSpace hole in direct LOS at (18, 20) on Deck 0 only (Deck -1 stays solid!)
            mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(18, 20), new Tile(openSpaceId));
            pvsSys.ForceEvaluateSession(session);

            var activeEyes = pvsSys.GetActiveApertureEyes(session);
            Assert.Multiple(() =>
            {
                Assert.That(pvsSys.GetActiveApertureEyeCount(session, depthFilter: -1), Is.EqualTo(1),
                    "Visible opening on Deck 0 must stream 1 tight aperture eye on Deck -1.");
                Assert.That(pvsSys.GetActiveApertureEyeCount(session, depthFilter: -2), Is.EqualTo(0),
                    "Solid floor on Deck -1 must stop cascade to Deck -2.");
                Assert.That(activeEyes[0].ParentUid, Is.EqualTo(gridNeg1Uid),
                    "Moving-ship lockstep: aperture eye must be parented directly to aligned sibling deck grid.");
                Assert.That(activeEyes[0].PvsScale, Is.GreaterThanOrEqualTo(0.25f).And.LessThan(0.5f),
                    "Single-tile opening must use tight PvsScale >= 0.25 (zero LOD drop) rather than full-screen 1.0.");
            });

            // 4. Cut matching OpenSpace hole on Deck -1 at (18, 20) -> cascades to Deck -2!
            mapSys.SetTile(gridNeg1Uid, gridNeg1.Comp, new Vector2i(18, 20), new Tile(openSpaceId));
            pvsSys.ForceEvaluateSession(session);
            Assert.That(pvsSys.GetActiveApertureEyeCount(session, depthFilter: -2), Is.EqualTo(1),
                "Aligned opening on Deck -1 must cascade PVS aperture eye to Deck -2.");

            // 5. Remote camera anchor test: point EyeComponent.Target at a remote camera in a sealed region (42, 42)
            var remoteCam = entMan.SpawnEntity(null, new EntityCoordinates(grid0Uid, new Vector2(42.5f, 42.5f)));
            eyeSys.SetTarget(viewerUid, remoteCam);
            pvsSys.ForceEvaluateSession(session);
            Assert.That(pvsSys.GetActiveApertureEyeCount(session), Is.EqualTo(0),
                "Remote camera viewing a sealed region must anchor PVS at EyeComponent.Target, streaming 0 lower eyes.");
        });
    }
}
