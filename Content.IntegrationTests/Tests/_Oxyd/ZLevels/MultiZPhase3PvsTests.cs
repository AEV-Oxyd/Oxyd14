#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Content.IntegrationTests.Fixtures;
using Content.Server._Oxyd.Supermatter;
using Content.Server._Oxyd.ZLevels.LookUp;
using Content.Server._Oxyd.ZLevels.Pvs;
using Content.Server._Oxyd.ZLevels.Systems;
using Content.Server.Decals;
using Content.Server.GameTicking;
using Content.Shared._Oxyd.OxydGunSystem;
using Content.Shared._Oxyd.Supermatter;
using Content.Shared._Oxyd.Visibility;
using Content.Shared._Oxyd.ZLevels.Combat;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.LookUp;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Decals;
using Content.Shared.Maps;
using Robust.Server.Player;
using Robust.Shared;
using Robust.Shared.EntitySerialization;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Prototypes;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Player;

namespace Content.IntegrationTests.Tests._Oxyd.ZLevels;

[TestFixture]
public sealed partial class MultiZPhase3PvsTests : GameTest
{
    private static readonly ProtoId<GameMapPrototype> DevMapId = "Dev";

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
        var zChunks = server.System<ZOpeningCacheSystem>();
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

            // 1. Unified shared 8x8 chunk cache: 100% solid interior chunk (2,3) [16..23, 24..31] has zero openings and zero stairs
            Assert.That(zChunks.TryGetChunk(grid0Uid, new Vector2i(2, 3), out var solidChunk) && !solidChunk.HasOpenings && !solidChunk.HasStairs, Is.True,
                "Fully solid stair-free 8x8 chunk must report HasOpenings=false and HasStairs=false.");

            // Attach player to a viewer entity in the sealed interior at (24, 24)
            viewerUid = entMan.SpawnEntity("MobHuman", new EntityCoordinates(grid0Uid, new Vector2(24.5f, 24.5f)));
            playerMan.SetAttachedEntity(session, viewerUid);

            // 2. Sealed solid interior -> 0 deck eyes!
            pvsSys.ForceEvaluateSession(session);
            Assert.That(pvsSys.GetActiveApertureEyeCount(session), Is.EqualTo(0),
                "Sealed solid interior must stream zero extra Z-deck eyes.");

            // 3. Cut an OpenSpace hole at (20, 24) on Deck 0 only (Deck -1 stays solid!)
            mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(20, 24), new Tile(openSpaceId));
            Assert.That(zChunks.TryGetChunk(grid0Uid, new Vector2i(2, 3), out var openChunk) && openChunk.HasOpenings, Is.True,
                "Cutting an OpenSpace tile must mark HasOpenings on the shared 8x8 ZOpeningChunk.");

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

            // 8. Anchored upward stair on Deck 0 -> indexed in shared ZOpeningChunk -> streams 1 full-PVS eye on Deck +1!
            var stairUid = entMan.SpawnEntity("ZStairLower", new EntityCoordinates(grid0Uid, new Vector2(26.5f, 24.5f)));
            var stairChunkCoord = ZOpeningCacheComponent.TileToChunk(new Vector2i(26, 24));
            Assert.That(zChunks.TryGetChunk(grid0Uid, stairChunkCoord, out var stairChunk) && stairChunk.HasLowerStairs, Is.True,
                "Anchored ZStairLower must be indexed in ZOpeningChunk on the shared cache.");

            pvsSys.ForceEvaluateSession(session);
            Assert.That(pvsSys.GetActiveApertureEyeCount(session, depthFilter: 1), Is.EqualTo(1),
                "Nearby upward stair must stream 1 full-PVS eye on Deck +1.");

            // Deleting the stair and closing all holes on Deck 0 clears openings & stair sets cleanly!
            entMan.DeleteEntity(stairUid);
            mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(20, 24), new Tile(platingId));
            mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(29, 24), new Tile(platingId));
            mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(24, 19), new Tile(platingId));
            Assert.That(zChunks.TryGetChunk(grid0Uid, stairChunkCoord, out var clearedChunk) && !clearedChunk.HasOpenings && !clearedChunk.HasStairs, Is.True,
                "Closing all openings and removing stairs must clear HasOpenings and HasStairs on the shared ZOpeningChunk.");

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

    [Test]
    public async Task TestMultiZDecalChunksBroadcastedWithPvsEnabled()
    {
        var server = Pair.Server;
        var client = Pair.Client;
        var sEntMan = server.EntMan;
        var cEntMan = client.EntMan;
        var sMapSys = server.System<SharedMapSystem>();
        var sXformSys = server.System<SharedTransformSystem>();
        var sZLevels = server.System<ServerZLevelsSystem>();
        var sPvsSys = server.System<ZVisibilityPvsSystem>();
        var sDecals = server.System<DecalSystem>();
        var sPlayerMan = server.ResolveDependency<IPlayerManager>();
        var sTileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        var cDecals = client.System<Content.Client.Decals.DecalSystem>();
        var cChunks = client.System<ChunkEntitySystem>();

        ICommonSession session = default!;
        EntityUid viewerUid = default;
        EntityUid gridNeg1Uid = default;
        EntityUid grid0Uid = default;
        EntityUid gridPos1Uid = default;

        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            session = Pair.Player ?? sPlayerMan.Sessions.First();
            var platingId = sTileDefMan["Plating"].TileId;
            var openSpaceId = sTileDefMan["OpenSpace"].TileId;

            var net = sZLevels.CreateZNetwork();
            var mapNeg1 = sZLevels.EnsureMapAtDepth(net.Owner, -1, "Deck -1");
            var map0 = sZLevels.EnsureMapAtDepth(net.Owner, 0, "Deck 0");
            var mapPos1 = sZLevels.EnsureMapAtDepth(net.Owner, 1, "Deck +1");

            var gridNeg1 = sMapSys.CreateGridEntity(sEntMan.GetComponent<MapComponent>(mapNeg1.Owner).MapId);
            var grid0 = sMapSys.CreateGridEntity(sEntMan.GetComponent<MapComponent>(map0.Owner).MapId);
            var gridPos1 = sMapSys.CreateGridEntity(sEntMan.GetComponent<MapComponent>(mapPos1.Owner).MapId);
            gridNeg1Uid = gridNeg1.Owner;
            grid0Uid = grid0.Owner;
            gridPos1Uid = gridPos1.Owner;

            var assembly = sZLevels.CreateMultiZGridAssembly(net.Owner, isShip: false, name: "DecalPvsTest");
            sZLevels.AttachDeckGrid(assembly.Owner, grid0Uid, 0, makeMaster: true);
            sZLevels.AttachDeckGrid(assembly.Owner, gridNeg1Uid, -1);
            sZLevels.AttachDeckGrid(assembly.Owner, gridPos1Uid, 1);

            var tiles = new List<(Vector2i, Tile)>(48 * 48);
            for (var x = 0; x < 48; x++)
            {
                for (var y = 0; y < 48; y++)
                    tiles.Add((new Vector2i(x, y), new Tile(platingId)));
            }

            sMapSys.SetTiles(gridNeg1Uid, gridNeg1.Comp, tiles);
            sMapSys.SetTiles(grid0Uid, grid0.Comp, tiles);
            sMapSys.SetTiles(gridPos1Uid, gridPos1.Comp, tiles);

            // Cut opening on Deck 0 at (20, 20) and place stair up at (22, 20)
            sMapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(20, 20), new Tile(openSpaceId));
            sEntMan.SpawnEntity("ZStairLower", new EntityCoordinates(grid0Uid, new Vector2(22.5f, 20.5f)));

            // Place decals on Deck -1 and Deck +1 BEFORE viewer arrives (in chunk (1,1), AND in neighboring chunk (0,1) at x=12,y=20)
            Assert.That(sDecals.TryAddDecal("WoodTrimThinBox", new EntityCoordinates(gridNeg1Uid, new Vector2(20, 20)), out _), Is.True);
            Assert.That(sDecals.TryAddDecal("WoodTrimThinBox", new EntityCoordinates(gridNeg1Uid, new Vector2(12, 20)), out _), Is.True);
            Assert.That(sDecals.TryAddDecal("WoodTrimThinBox", new EntityCoordinates(gridPos1Uid, new Vector2(22, 20)), out _), Is.True);

            viewerUid = sEntMan.SpawnEntity("MobHuman", new EntityCoordinates(grid0Uid, new Vector2(21.5f, 20.5f)));
            sPlayerMan.SetAttachedEntity(session, viewerUid);
            sPvsSys.ForceEvaluateSession(session);
        });

        await Pair.RunTicksSync(15);

        await client.WaitAssertion(() =>
        {
            var cGridNeg1 = Pair.ToClientUid(gridNeg1Uid);
            var cGridPos1 = Pair.ToClientUid(gridPos1Uid);

            var neg1DecalsCenter = cDecals.GetDecalsInRange(cGridNeg1, new Vector2(20, 20));
            var neg1DecalsEdge = cDecals.GetDecalsInRange(cGridNeg1, new Vector2(12, 20));
            var pos1Decals = cDecals.GetDecalsInRange(cGridPos1, new Vector2(22, 20));

            Assert.Multiple(() =>
            {
                Assert.That(neg1DecalsCenter.Count, Is.GreaterThan(0), "Client must receive Deck -1 decal chunk at (20, 20).");
                Assert.That(neg1DecalsEdge.Count, Is.GreaterThan(0), "Client must receive Deck -1 decal chunk at (12, 20).");
                Assert.That(pos1Decals.Count, Is.GreaterThan(0), "Client must receive Deck +1 decal chunk at (22, 20).");
            });
        });

        // Now add a NEW decal on Deck -1 and Deck +1 dynamically while viewer is watching!
        await server.WaitAssertion(() =>
        {
            Assert.That(sDecals.TryAddDecal("WoodTrimThinBox", new EntityCoordinates(gridNeg1Uid, new Vector2(21, 21)), out _), Is.True);
            Assert.That(sDecals.TryAddDecal("WoodTrimThinBox", new EntityCoordinates(gridPos1Uid, new Vector2(23, 21)), out _), Is.True);
        });

        await Pair.RunTicksSync(15);

        await client.WaitAssertion(() =>
        {
            var cGridNeg1 = Pair.ToClientUid(gridNeg1Uid);
            var cGridPos1 = Pair.ToClientUid(gridPos1Uid);

            Assert.Multiple(() =>
            {
                Assert.That(cDecals.GetDecalsInRange(cGridNeg1, new Vector2(21, 21)).Count, Is.GreaterThan(0),
                    "Client must receive newly added Deck -1 decal.");
                Assert.That(cDecals.GetDecalsInRange(cGridPos1, new Vector2(23, 21)).Count, Is.GreaterThan(0),
                    "Client must receive newly added Deck +1 decal.");
            });
        });

        // Now move viewer FAR away (so Deck -1 and Deck +1 eyes detach past hysteresis) and then move BACK!
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(Content.Shared._Oxyd.OxydCvars.ZPvsHysteresisSeconds, 0.2f);
            sXformSys.SetCoordinates(viewerUid, new EntityCoordinates(grid0Uid, new Vector2(44.5f, 44.5f)));
            sPvsSys.ForceEvaluateSession(session);
        });

        await Pair.RunTicksSync(20);

        await server.WaitAssertion(() =>
        {
            Assert.That(sPvsSys.GetActiveApertureEyeCount(session), Is.EqualTo(0), "Eyes should detach when viewer is far away.");
            sXformSys.SetCoordinates(viewerUid, new EntityCoordinates(grid0Uid, new Vector2(21.5f, 20.5f)));
            sPvsSys.ForceEvaluateSession(session);
        });

        await Pair.RunTicksSync(15);

        await client.WaitAssertion(() =>
        {
            var cGridNeg1 = Pair.ToClientUid(gridNeg1Uid);
            var cGridPos1 = Pair.ToClientUid(gridPos1Uid);

            Assert.Multiple(() =>
            {
                Assert.That(cDecals.GetDecalsInRange(cGridNeg1, new Vector2(20, 20)).Count, Is.GreaterThan(0),
                    "Client must re-receive Deck -1 decal chunk after leaving & re-entering PVS.");
                Assert.That(cDecals.GetDecalsInRange(cGridPos1, new Vector2(22, 20)).Count, Is.GreaterThan(0),
                    "Client must re-receive Deck +1 decal chunk after leaving & re-entering PVS.");
            });
        });
    }

    [Test]
    public async Task TestDevMapMultiZDecalChunksBroadcastedWithPvs()
    {
        var server = Pair.Server;
        var client = Pair.Client;
        var sEntMan = server.EntMan;
        var cEntMan = client.EntMan;
        var sMapSys = server.System<SharedMapSystem>();
        var sXformSys = server.System<SharedTransformSystem>();
        var sTicker = server.System<ServerGameTicker>();
        var sPvsSys = server.System<ZVisibilityPvsSystem>();
        var sDecals = server.System<DecalSystem>();
        var sChunks = server.System<ChunkEntitySystem>();
        var sPlayerMan = server.ResolveDependency<IPlayerManager>();
        var sProtoMan = server.ResolveDependency<IPrototypeManager>();

        var cDecals = client.System<Content.Client.Decals.DecalSystem>();
        var cChunks = client.System<ChunkEntitySystem>();

        ICommonSession session = default!;
        EntityUid viewerUid = default;
        EntityUid gridNeg1Uid = default;
        EntityUid grid0Uid = default;
        EntityUid gridPos1Uid = default;

        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            session = Pair.Player ?? sPlayerMan.Sessions.First();
            var devProto = sProtoMan.Index(DevMapId);
            var opts = new DeserializationOptions { InitializeMaps = false };
            sTicker.LoadGameMap(devProto, out var masterMapId, opts);
            sMapSys.InitializeMap(masterMapId);

            var query = sEntMan.EntityQueryEnumerator<MultiZGridComponent>();
            Assert.That(query.MoveNext(out _, out var assembly), Is.True);
            gridNeg1Uid = assembly!.Decks[-1];
            grid0Uid = assembly.Decks[0];
            gridPos1Uid = assembly.Decks[1];

            // Add test decals on Deck -1 and Deck +1 in the showcase area
            Assert.That(sDecals.TryAddDecal("WoodTrimThinBox", new EntityCoordinates(gridNeg1Uid, new Vector2(34, 6)), out _), Is.True);
            Assert.That(sDecals.TryAddDecal("WoodTrimThinBox", new EntityCoordinates(gridPos1Uid, new Vector2(30, 12)), out _), Is.True);

            // Spawn player far north at (33.5, 35.5) where Deck -1 and Deck +1 are NOT streamed initially!
            viewerUid = sEntMan.SpawnEntity("MobHuman", new EntityCoordinates(grid0Uid, new Vector2(33.5f, 35.5f)));
            sPlayerMan.SetAttachedEntity(session, viewerUid);
            sPvsSys.ForceEvaluateSession(session);
        });

        await Pair.RunTicksSync(15);

        // Now walk south into the South Test Hall at (31.5, 11.5) where Deck -1 and Deck +1 enter PVS for the FIRST time!
        await server.WaitAssertion(() =>
        {
            sXformSys.SetCoordinates(viewerUid, new EntityCoordinates(grid0Uid, new Vector2(31.5f, 11.5f)));
            sPvsSys.ForceEvaluateSession(session);
        });

        await Pair.RunTicksSync(20);

        await client.WaitAssertion(() =>
        {
            var cGridNeg1 = Pair.ToClientUid(gridNeg1Uid);
            var cGridPos1 = Pair.ToClientUid(gridPos1Uid);

            var neg1Decals = cDecals.GetDecalsInRange(cGridNeg1, new Vector2(34, 6));
            var pos1Decals = cDecals.GetDecalsInRange(cGridPos1, new Vector2(30, 12));

            // Also count all client DecalChunkComponents whose Root is cGridNeg1 / cGridPos1
            var neg1ChunkCompCount = 0;
            var pos1ChunkCompCount = 0;
            var q = cEntMan.EntityQueryEnumerator<ChunkEntityComponent, DecalChunkComponent>();
            while (q.MoveNext(out _, out var chent, out _))
            {
                if (chent.Root == cGridNeg1) neg1ChunkCompCount++;
                if (chent.Root == cGridPos1) pos1ChunkCompCount++;
            }

            Assert.Multiple(() =>
            {
                Assert.That(neg1Decals.Count, Is.GreaterThan(0),
                    $"Client missing Deck -1 decals at (34,6)! Total DecalChunk ents for gridNeg1={neg1ChunkCompCount}");
                Assert.That(pos1Decals.Count, Is.GreaterThan(0),
                    $"Client missing Deck +1 decals at (30,12)! Total DecalChunk ents for gridPos1={pos1ChunkCompCount}");
            });
        });
    }

    [Test]
    public async Task TestMultiZDecalChunksBroadcastedUnderHeavyEntityBudget()
    {
        var server = Pair.Server;
        var client = Pair.Client;
        var sEntMan = server.EntMan;
        var sMapSys = server.System<SharedMapSystem>();
        var sZLevels = server.System<ServerZLevelsSystem>();
        var sPvsSys = server.System<ZVisibilityPvsSystem>();
        var sDecals = server.System<DecalSystem>();
        var sPlayerMan = server.ResolveDependency<IPlayerManager>();
        var sTileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        var cDecals = client.System<Content.Client.Decals.DecalSystem>();

        ICommonSession session = default!;
        EntityUid gridNeg1Uid = default;
        EntityUid grid0Uid = default;
        EntityUid gridPos1Uid = default;

        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            session = Pair.Player ?? sPlayerMan.Sessions.First();

            var platingId = sTileDefMan["Plating"].TileId;
            var openSpaceId = sTileDefMan["OpenSpace"].TileId;
            var stairwellId = sTileDefMan["StairwellOpen"].TileId;

            var net = sZLevels.CreateZNetwork();
            var mapNeg1Uid = sZLevels.EnsureMapAtDepth(net.Owner, -1, "Budget Deck -1").Owner;
            var map0Uid = sZLevels.EnsureMapAtDepth(net.Owner, 0, "Budget Deck 0").Owner;
            var mapPos1Uid = sZLevels.EnsureMapAtDepth(net.Owner, 1, "Budget Deck +1").Owner;

            var gridNeg1 = sMapSys.CreateGridEntity(sEntMan.GetComponent<MapComponent>(mapNeg1Uid).MapId);
            var grid0 = sMapSys.CreateGridEntity(sEntMan.GetComponent<MapComponent>(map0Uid).MapId);
            var gridPos1 = sMapSys.CreateGridEntity(sEntMan.GetComponent<MapComponent>(mapPos1Uid).MapId);
            gridNeg1Uid = gridNeg1.Owner;
            grid0Uid = grid0.Owner;
            gridPos1Uid = gridPos1.Owner;

            for (var x = 0; x < 48; x++)
            {
                for (var y = 0; y < 48; y++)
                {
                    sMapSys.SetTile(gridNeg1Uid, gridNeg1.Comp, new Vector2i(x, y), new Tile(platingId));
                    sMapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(x, y), new Tile(platingId));
                    sMapSys.SetTile(gridPos1Uid, gridPos1.Comp, new Vector2i(x, y), new Tile(platingId));
                }
            }

            sMapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(20, 20), new Tile(openSpaceId));
            sMapSys.SetTile(gridPos1Uid, gridPos1.Comp, new Vector2i(22, 21), new Tile(stairwellId));

            var assembly = sZLevels.CreateMultiZGridAssembly(net.Owner, isShip: false, name: "BudgetDecalStation");
            sZLevels.AttachDeckGrid(assembly.Owner, gridNeg1Uid, -1);
            sZLevels.AttachDeckGrid(assembly.Owner, grid0Uid, 0, makeMaster: true);
            sZLevels.AttachDeckGrid(assembly.Owner, gridPos1Uid, 1);

            sMapSys.SetTile(gridPos1Uid, gridPos1.Comp, new Vector2i(22, 20), new Tile(openSpaceId));
            sEntMan.SpawnAtPosition("ZStairLower", new EntityCoordinates(grid0Uid, new Vector2(22.5f, 20.5f)));
            sEntMan.SpawnAtPosition("ZStairUpper", new EntityCoordinates(gridPos1Uid, new Vector2(22.5f, 20.5f)), Angle.FromDegrees(180));

            // Place decals in distant chunks on Deck -1 and Deck +1 (15 tiles away, beyond deadband edge)
            Assert.That(sDecals.TryAddDecal("WoodTrimThinBox", new EntityCoordinates(gridNeg1Uid, new Vector2(6, 20)), out _), Is.True);
            Assert.That(sDecals.TryAddDecal("WoodTrimThinBox", new EntityCoordinates(gridPos1Uid, new Vector2(36, 20)), out _), Is.True);

            // Spawn 260 regular entities on Deck 0 around the viewer to saturate per-tick PVS new-entity budget (200/tick)
            for (var i = 0; i < 260; i++)
            {
                var ox = 16.5f + (i % 10);
                var oy = 16.5f + (i / 10) * 0.35f;
                sEntMan.SpawnAtPosition("SheetSteel1", new EntityCoordinates(grid0Uid, new Vector2(ox, oy)));
            }

            var viewerUid = sEntMan.SpawnAtPosition("MobHuman", new EntityCoordinates(grid0Uid, new Vector2(21.5f, 20.5f)));
            sPlayerMan.SetAttachedEntity(session, viewerUid);
            sPvsSys.ForceEvaluateSession(session);
        });

        // Within just 4 ticks (before regular chunk budget finishes draining), priority ExpandPvs must deliver below/above decal chunks!
        await Pair.RunTicksSync(4);

        await client.WaitAssertion(() =>
        {
            var cGridNeg1 = Pair.ToClientUid(gridNeg1Uid);
            var cGridPos1 = Pair.ToClientUid(gridPos1Uid);

            Assert.Multiple(() =>
            {
                Assert.That(cDecals.GetDecalsInRange(cGridNeg1, new Vector2(6, 20)).Count, Is.GreaterThan(0),
                    "Deck -1 decal chunk must be prioritized via ExpandPvs and not starved by per-tick entity budget.");
                Assert.That(cDecals.GetDecalsInRange(cGridPos1, new Vector2(36, 20)).Count, Is.GreaterThan(0),
                    "Deck +1 decal chunk must be prioritized via ExpandPvs and not starved by per-tick entity budget.");
            });
        });
    }

    [Test]
    public async Task TestLookUpViewAngleOcclusionChunkCachingAndSupermatterOxydGun()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var openingCache = server.System<ZOpeningCacheSystem>();
        var pvsSys = server.System<ZVisibilityPvsSystem>();
        var lookUpSys = server.System<ServerZLookUpSystem>();
        var ballisticSys = server.System<SharedZBallisticSystem>();
        var oxydGunSys = server.System<Content.Server._Oxyd.Guns.ServerOxydGunSystem>();
        var playerMan = server.ResolveDependency<IPlayerManager>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        await server.WaitAssertion(() =>
        {
            var session = playerMan.Sessions.First();
            var platingId = tileDefMan["Plating"].TileId;
            var openSpaceId = tileDefMan["OpenSpace"].TileId;

            var net = zLevels.CreateZNetwork();
            var map0 = zLevels.EnsureMapAtDepth(net.Owner, 0, "LookUpDeck0");
            var map1 = zLevels.EnsureMapAtDepth(net.Owner, 1, "LookUpDeck1");

            var grid0 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map0.Owner).MapId);
            var grid1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map1.Owner).MapId);

            var assembly = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: false, name: "LookUpStation");
            zLevels.AttachDeckGrid(assembly.Owner, grid0.Owner, 0, makeMaster: true);
            zLevels.AttachDeckGrid(assembly.Owner, grid1.Owner, 1);

            // Fill 40x40 solid plating on both Deck 0 and Deck +1
            var tiles = new List<(Vector2i, Tile)>(40 * 40);
            for (var x = 0; x < 40; x++)
            {
                for (var y = 0; y < 40; y++)
                    tiles.Add((new Vector2i(x, y), new Tile(platingId)));
            }

            mapSys.SetTiles(grid0.Owner, grid0.Comp, tiles);
            mapSys.SetTiles(grid1.Owner, grid1.Comp, tiles);

            // 1. Verify cached chunk bounds & cached 2D-merged SolidNonSpaceRects + EnumerateChunksInLocalBounds
            var cache0 = openingCache.EnsureCache(grid0.Owner, grid0.Comp);
            Assert.That(cache0.Chunks.TryGetValue(new Vector2i(1, 1), out var solidChunk), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(solidChunk.SolidNonSpaceMask, Is.EqualTo(ulong.MaxValue));
                Assert.That(solidChunk.SolidNonSpaceRects.Length, Is.EqualTo(1));
                Assert.That(solidChunk.SolidNonSpaceRects[0], Is.EqualTo(solidChunk.ChunkLocalBounds));
                Assert.That(cache0.GetChunksInLocalBounds(new Box2(8f, 8f, 15.5f, 15.5f), grid0.Comp.TileSize).Count, Is.EqualTo(1));
            });

            // 2. Sealed solid roof above normal player -> LookUp PVS does NOT stream Deck +1
            var viewerUid = entMan.SpawnAtPosition("MobHuman", new EntityCoordinates(grid0.Owner, new Vector2(20.5f, 20.5f)));
            playerMan.SetAttachedEntity(session, viewerUid);
            var lookUpComp = entMan.EnsureComponent<ZLookUpComponent>(viewerUid);
            Assert.That(lookUpSys.SetLookUp((viewerUid, lookUpComp), true, notify: false), Is.True);
            pvsSys.ForceEvaluateSession(session);
            Assert.That(pvsSys.GetActiveApertureEyeCount(session, depthFilter: 1), Is.EqualTo(0),
                "Normal player looking up under a 100% sealed roof must not stream Deck +1 PVS.");

            // 3. Open an atrium on Deck +1 for x in [16..23], y in [18..22], leaving solid overhang/balcony at x >= 24
            //    and solid roof at x <= 15.
            for (var x = 16; x <= 23; x++)
            {
                for (var y = 18; y <= 22; y++)
                    mapSys.SetTile(grid1.Owner, grid1.Comp, new Vector2i(x, y), new Tile(openSpaceId));
            }

            // Now LookUp PVS DOES stream Deck +1 because open tiles exist within view range
            pvsSys.ForceEvaluateSession(session);
            Assert.That(pvsSys.GetActiveApertureEyeCount(session, depthFilter: 1), Is.EqualTo(1),
                "Opening a skylight/atrium on Deck +1 must allow LookUp PVS to stream Deck +1.");

            var cache1 = openingCache.EnsureCache(grid1.Owner, grid1.Comp);

            // 4a. Standing under solid roof at (14.5, 20.5): roof above head is BLOCKED, nearby open tile (18, 20) is VISIBLE!
            var underRoofEye = new Vector2(14.5f, 20.5f);
            Assert.Multiple(() =>
            {
                Assert.That(TileVisibilitySystem.IsLookUpTileVisible(cache0, cache1, underRoofEye, new Vector2i(14, 20)), Is.False,
                    "Solid roof directly above the player's head must be blocked.");
                Assert.That(TileVisibilitySystem.IsLookUpTileVisible(cache0, cache1, underRoofEye, new Vector2i(18, 20)), Is.True,
                    "Nearby uncovered/open tile on Deck +1 must be visible even when standing under a roof.");
            });

            // 4b. View-angle occlusion: close to the solid balcony overhang at x=24 (standing at x=23.5) blocks (24, 20) & (25, 20);
            //     stepping back to a more obtuse angle (x=19.5) reveals (24, 20) and (25, 20)!
            var closeToEdgeEye = new Vector2(23.5f, 20.5f);
            var obtuseAngleEye = new Vector2(19.5f, 20.5f);
            Assert.Multiple(() =>
            {
                Assert.That(TileVisibilitySystem.IsLookUpTileVisible(cache0, cache1, closeToEdgeEye, new Vector2i(24, 20)), Is.False,
                    "Standing right under the overhang lip must black out solid upper-deck tiles behind the edge.");
                Assert.That(TileVisibilitySystem.IsLookUpTileVisible(cache0, cache1, closeToEdgeEye, new Vector2i(25, 20)), Is.False);
                Assert.That(TileVisibilitySystem.IsLookUpTileVisible(cache0, cache1, obtuseAngleEye, new Vector2i(24, 20)), Is.True,
                    "Stepping back to a more obtuse viewing angle must reveal upper-deck tiles past the overhang edge.");
                Assert.That(TileVisibilitySystem.IsLookUpTileVisible(cache0, cache1, obtuseAngleEye, new Vector2i(25, 20)), Is.True);
                Assert.That(TileVisibilitySystem.IsLookUpTileVisible(cache0, cache1, obtuseAngleEye, new Vector2i(29, 20)), Is.False,
                    "Tiles too far past the overhang for the current view angle must remain blocked.");
            });

            // 4c. Deck 0 wall between player (14.5, 20.5) and open tile (18, 20) blocks looking up through it!
            entMan.SpawnAtPosition("WallSolid", new EntityCoordinates(grid0.Owner, new Vector2(16.5f, 20.5f)));
            Assert.That(TileVisibilitySystem.IsLookUpTileVisible(cache0, cache1, underRoofEye, new Vector2i(18, 20)), Is.False,
                "Deck 0 wall must block looking up at open tiles on the other side of the wall.");

            // 4d. Deck +1 wall on the balcony edge at (24, 20) stays visible itself, while blocking (25, 20) behind it!
            entMan.SpawnAtPosition("WallSolid", new EntityCoordinates(grid1.Owner, new Vector2(24.5f, 20.5f)));
            Assert.Multiple(() =>
            {
                Assert.That(TileVisibilitySystem.IsLookUpTileVisible(cache0, cache1, obtuseAngleEye, new Vector2i(24, 20)), Is.True,
                    "Front face of an upper-deck wall within view angle must remain visible.");
                Assert.That(TileVisibilitySystem.IsLookUpTileVisible(cache0, cache1, obtuseAngleEye, new Vector2i(25, 20)), Is.False,
                    "Tiles behind an upper-deck wall must be occluded.");
            });

            // 5. Generic SharedZBallisticSystem.ComputeZTrajectorySegments helper
            var segments = new List<ZTrajectorySegment>();
            var map0Id = entMan.GetComponent<MapComponent>(map0.Owner).MapId;
            var allOpen = ballisticSys.ComputeZTrajectorySegments(
                map0Id,
                new Vector2(18.5f, 20.5f),
                Vector2.UnitX,
                totalDist: 2.5f,
                originZ: 0.5f,
                zDeltaPerMeter: 0.5f,
                hasZTrajectory: true,
                segments);
            Assert.Multiple(() =>
            {
                Assert.That(allOpen, Is.True);
                Assert.That(segments.Count, Is.EqualTo(2));
                Assert.That(segments[0].CrossesBoundary, Is.True);
                Assert.That(segments[0].GoingUp, Is.True);
                Assert.That(segments[0].EndDist, Is.EqualTo(1.0f).Within(0.01f));
                Assert.That(segments[1].Depth, Is.EqualTo(1));
            });

            // 6. SupermatterEmitter fires via OxydGunComponent + OxydGunLaserProviderComponent & YAML-configured SupermatterCrystal
            var emitterUid = entMan.SpawnAtPosition("SupermatterEmitter", new EntityCoordinates(grid0.Owner, new Vector2(6.5f, 6.5f)));
            var crystalUid = entMan.SpawnAtPosition("SupermatterCrystal", new EntityCoordinates(grid0.Owner, new Vector2(10.5f, 6.5f)));
            Assert.Multiple(() =>
            {
                Assert.That(entMan.TryGetComponent<OxydGunComponent>(emitterUid, out var gunComp), Is.True);
                Assert.That(entMan.HasComponent<OxydGunLaserProviderComponent>(emitterUid), Is.True);
                Assert.That(gunComp!.InstanciatedFiremodes.Count, Is.EqualTo(6));
                Assert.That(entMan.TryGetComponent<SupermatterCrystalComponent>(crystalUid, out var smComp), Is.True);
                Assert.That(smComp!.FrequencyGasMap.Count, Is.EqualTo(6));
                Assert.That(smComp.StageDurations.Length, Is.EqualTo(6));
            });

            var emitterGun = entMan.GetComponent<OxydGunComponent>(emitterUid);
            var spawned = oxydGunSys.TryFireGunAt(
                (emitterUid, emitterGun),
                emitterUid,
                new MapCoordinates(new Vector2(8.0f, 6.5f), map0Id),
                new MapCoordinates(new Vector2(7.0f, 6.5f), map0Id),
                shots: 1);
            Assert.That(spawned, Is.Not.Null);
            Assert.That(spawned!.Count, Is.EqualTo(1));
            Assert.That(entMan.HasComponent<SupermatterLaserFrequencyComponent>(spawned[0].Owner), Is.True);
        });
    }
}
