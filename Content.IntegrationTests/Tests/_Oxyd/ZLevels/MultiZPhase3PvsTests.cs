#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Content.IntegrationTests.Fixtures;
using Content.Server._Oxyd.ZLevels.Pvs;
using Content.Server._Oxyd.ZLevels.Systems;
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
    public async Task TestChunkVerifiedFullPvsCascadeStairsDeadbandAndShipLockstep()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var xformSys = server.System<SharedTransformSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var zChunks = server.System<ServerZLevelChunkSystem>();
        var pvsSys = server.System<ZVisibilityPvsSystem>();
        var eyeSys = server.System<SharedEyeSystem>();
        var playerMan = server.ResolveDependency<IPlayerManager>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        ICommonSession session = default!;
        EntityUid viewerUid = default;
        EntityUid gridNeg2Uid = default;
        EntityUid gridNeg1Uid = default;
        EntityUid grid0Uid = default;
        EntityUid gridPos1Uid = default;

        await server.WaitAssertion(() =>
        {
            session = playerMan.Sessions.First();
            var platingId = tileDefMan["Plating"].TileId;
            var openSpaceId = tileDefMan["OpenSpace"].TileId;

            var net = zLevels.CreateZNetwork();
            var mapNeg2 = zLevels.EnsureMapAtDepth(net.Owner, -2, "Deck -2");
            var mapNeg1 = zLevels.EnsureMapAtDepth(net.Owner, -1, "Deck -1");
            var map0 = zLevels.EnsureMapAtDepth(net.Owner, 0, "Deck 0");
            var mapPos1 = zLevels.EnsureMapAtDepth(net.Owner, 1, "Deck +1");

            var gridNeg2 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(mapNeg2.Owner).MapId);
            var gridNeg1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(mapNeg1.Owner).MapId);
            var grid0 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map0.Owner).MapId);
            var gridPos1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(mapPos1.Owner).MapId);
            gridNeg2Uid = gridNeg2.Owner;
            gridNeg1Uid = gridNeg1.Owner;
            grid0Uid = grid0.Owner;
            gridPos1Uid = gridPos1.Owner;

            var assembly = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: true, name: "PvsTestShip");
            zLevels.AttachDeckGrid(assembly.Owner, grid0Uid, 0, makeMaster: true);
            zLevels.AttachDeckGrid(assembly.Owner, gridNeg1Uid, -1);
            zLevels.AttachDeckGrid(assembly.Owner, gridNeg2Uid, -2);
            zLevels.AttachDeckGrid(assembly.Owner, gridPos1Uid, 1);

            // Large 80x80 solid plating deck on all 4 levels so interior positions (24,24) and (56,56) have zero exterior view
            var tiles = new List<(Vector2i, Tile)>(80 * 80);
            for (var x = 0; x < 80; x++)
            {
                for (var y = 0; y < 80; y++)
                    tiles.Add((new Vector2i(x, y), new Tile(platingId)));
            }

            mapSys.SetTiles(gridNeg2Uid, gridNeg2.Comp, tiles);
            mapSys.SetTiles(gridNeg1Uid, gridNeg1.Comp, tiles);
            mapSys.SetTiles(grid0Uid, grid0.Comp, tiles);
            mapSys.SetTiles(gridPos1Uid, gridPos1.Comp, tiles);

            // 1. Sparse ChunkEntity storage: 100% solid interior chunk (1,1) [16..31, 16..31] must have NO ZLevelChunkComponent
            Assert.That(zChunks.TryGetZChunk(grid0Uid, new Vector2i(1, 1), out _), Is.False,
                "Fully solid stair-free 16x16 chunk must be pruned from ChunkEntity storage.");

            // Attach player to a viewer entity in the sealed interior at (24, 24)
            viewerUid = entMan.SpawnEntity("MobHuman", new EntityCoordinates(grid0Uid, new Vector2(24.5f, 24.5f)));
            playerMan.SetAttachedEntity(session, viewerUid);

            // 2. Sealed solid interior -> 0 deck eyes!
            pvsSys.ForceEvaluateSession(session);
            Assert.That(pvsSys.GetActiveApertureEyeCount(session), Is.EqualTo(0),
                "Sealed solid interior must stream zero extra Z-deck eyes.");

            // 3. Cut an OpenSpace hole at (20, 24) on Deck 0 only (Deck -1 stays solid!)
            mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(20, 24), new Tile(openSpaceId));
            Assert.That(zChunks.TryGetZChunk(grid0Uid, new Vector2i(1, 1), out var chunk11) && chunk11 != null && chunk11.HasOpenings, Is.True,
                "Cutting an OpenSpace tile must populate ZLevelChunkComponent on the 16x16 ChunkEntity.");

            pvsSys.ForceEvaluateSession(session);
            var activeEyes = pvsSys.GetActiveApertureEyes(session);
            Assert.Multiple(() =>
            {
                Assert.That(pvsSys.GetActiveApertureEyeCount(session, depthFilter: -1), Is.EqualTo(1),
                    "Opening on Deck 0 must stream 1 full-PVS eye on Deck -1.");
                Assert.That(pvsSys.GetActiveApertureEyeCount(session, depthFilter: -2), Is.EqualTo(0),
                    "Solid floor on Deck -1 must stop bitwise cascade to Deck -2.");
                Assert.That(activeEyes[0].ParentUid, Is.EqualTo(gridNeg1Uid),
                    "Moving-ship lockstep: deck eye must be parented directly to aligned sibling deck grid.");
                Assert.That(activeEyes[0].PvsScale, Is.EqualTo(1.0f).Within(0.001f),
                    "Deck eye must use full PvsScale >= 1.0 to avoid 16x16 chunk-edge LOD drops.");
                Assert.That((entMan.GetComponent<MetaDataComponent>(activeEyes[0].EyeUid).VisibilityMask & ZVisibilityPvsSystem.ReservedDeckEyeVisibilityLayer) != 0, Is.True,
                    "Pooled deck eye must use reserved visibility mask layer so other players never receive it.");
            });

            // 4. Cut multiple openings in view range -> STILL at most 1 eye per depth (no multi-cluster eye explosion!)
            mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(29, 24), new Tile(openSpaceId));
            mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(24, 19), new Tile(openSpaceId));
            pvsSys.ForceEvaluateSession(session);
            Assert.That(pvsSys.GetActiveApertureEyeCount(session, depthFilter: -1), Is.EqualTo(1),
                "Multiple openings on Deck 0 must share a single full-PVS eye on Deck -1.");

            // 5. Cut a NON-aligned hole on Deck -1 inside the same chunk (1,1) at (22, 24) -> must NOT cascade to Deck -2!
            mapSys.SetTile(gridNeg1Uid, gridNeg1.Comp, new Vector2i(22, 24), new Tile(openSpaceId));
            pvsSys.ForceEvaluateSession(session);
            Assert.That(pvsSys.GetActiveApertureEyeCount(session, depthFilter: -2), Is.EqualTo(0),
                "Non-aligned opening on Deck -1 must not cascade bitwise OpenTileMask to Deck -2.");

            // 6. Cut an ALIGNED hole on Deck -1 at (20, 24) -> bitwise cascade streams 1 full-PVS eye on Deck -2!
            mapSys.SetTile(gridNeg1Uid, gridNeg1.Comp, new Vector2i(20, 24), new Tile(openSpaceId));
            pvsSys.ForceEvaluateSession(session);
            Assert.That(pvsSys.GetActiveApertureEyeCount(session, depthFilter: -2), Is.EqualTo(1),
                "Aligned opening on Deck -1 must cascade 1 full-PVS eye to Deck -2.");

            // 7. Movement deadband: small 1-tile step must not move the Deck -1 eye entity!
            var deckNeg1EyeUid = pvsSys.GetActiveApertureEyes(session).First(e => e.Depth == -1).EyeUid;
            var posBeforeStep = entMan.GetComponent<TransformComponent>(deckNeg1EyeUid).LocalPosition;
            xformSys.SetCoordinates(viewerUid, new EntityCoordinates(grid0Uid, new Vector2(25.5f, 24.5f)));
            pvsSys.ForceEvaluateSession(session);
            var posAfterStep = entMan.GetComponent<TransformComponent>(deckNeg1EyeUid).LocalPosition;
            Assert.That(posAfterStep, Is.EqualTo(posBeforeStep),
                "Small movement within deadband must not churn deck eye coordinates.");

            // 8. Anchored upward stair on Deck 0 -> indexed on ChunkEntity -> streams 1 full-PVS eye on Deck +1!
            var stairUid = entMan.SpawnEntity("ZStairLower", new EntityCoordinates(grid0Uid, new Vector2(26.5f, 24.5f)));
            Assert.That(zChunks.TryGetZChunk(grid0Uid, new Vector2i(1, 1), out var stairChunk) && stairChunk != null && stairChunk.HasLowerStairs, Is.True,
                "Anchored ZStairLower must be indexed in ZLevelChunkComponent on its 16x16 ChunkEntity.");

            pvsSys.ForceEvaluateSession(session);
            Assert.That(pvsSys.GetActiveApertureEyeCount(session, depthFilter: 1), Is.EqualTo(1),
                "Nearby upward stair must stream 1 full-PVS eye on Deck +1.");

            // Deleting the stair and closing all holes on Deck 0 chunk (1,1) prunes ZLevelChunkComponent cleanly!
            entMan.DeleteEntity(stairUid);
            mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(20, 24), new Tile(platingId));
            mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(29, 24), new Tile(platingId));
            mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(24, 19), new Tile(platingId));
            Assert.That(zChunks.TryGetZChunk(grid0Uid, new Vector2i(1, 1), out _), Is.False,
                "Closing all openings and removing stairs must prune ZLevelChunkComponent back off the ChunkEntity.");

            // 9. Remote camera anchor test: point EyeComponent.Target at a remote camera in sealed region (56, 56)
            mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(20, 24), new Tile(openSpaceId));
            pvsSys.ForceEvaluateSession(session);
            Assert.That(pvsSys.GetActiveApertureEyeCount(session, depthFilter: -1), Is.EqualTo(1));

            var remoteCam = entMan.SpawnEntity(null, new EntityCoordinates(grid0Uid, new Vector2(56.5f, 56.5f)));
            eyeSys.SetTarget(viewerUid, remoteCam);
            pvsSys.ForceEvaluateSession(session);
            Assert.That(pvsSys.GetActiveApertureEyeCount(session), Is.EqualTo(0),
                "Remote camera viewing a sealed region must anchor PVS at EyeComponent.Target, streaming 0 extra eyes.");
        });
    }
}
