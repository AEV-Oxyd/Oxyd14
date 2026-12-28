#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Content.Client.MainMenu;
using Content.Client.Mapping;
using Content.IntegrationTests.Fixtures;
using Content.Server.Light.EntitySystems;
using Content.Server._Oxyd.ZLevels.Pvs;
using Content.Server._Oxyd.ZLevels.Systems;
using Content.Shared._Oxyd;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Ladders;
using Content.Shared._Oxyd.ZLevels.Stairs;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Light.Components;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Client.State;
using Robust.Client.UserInterface;
using Robust.Server.Player;
using Robust.Shared.ContentPack;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Content.IntegrationTests.Tests._Oxyd.ZLevels;

[TestFixture]
public sealed partial class MultiZClientRegressionTests : GameTest
{
    private static readonly ProtoId<ShaderPrototype> ZDeckCompositeId = "ZDeckComposite";
    private static readonly ProtoId<ShaderPrototype> ZDeckLowerCompositeId = "ZDeckLowerComposite";
    private static readonly ProtoId<ShaderPrototype> ZDeckCopyId = "ZDeckCopy";
    private static readonly ProtoId<ShaderPrototype> ZStairPortalCompositeId = "ZStairPortalComposite";
    private static readonly ProtoId<ShaderPrototype> ZLookUpOverlayCompositeId = "ZLookUpOverlayComposite";
    private static readonly ProtoId<ShaderPrototype> ZLightTransmitId = "ZLightTransmit";
    private static readonly ProtoId<ShaderPrototype> ZLightTransmitPointId = "ZLightTransmitPoint";
    private static readonly ProtoId<ShaderPrototype> ZLightTransmitAddId = "ZLightTransmitAdd";
    private static readonly ProtoId<ShaderPrototype> ZLightTransmitMaxId = "ZLightTransmitMax";
    private static readonly ProtoId<ShaderPrototype> ZLightStarlightMaxId = "ZLightStarlightMax";

    public override PoolSettings PoolSettings => new()
    {
        Connected = true,
        Dirty = true,
    };

    [Test]
    public async Task TestOpenSpaceTilesAndZShadersValidOnClient()
    {
        var client = Pair.Client;

        await client.WaitAssertion(() =>
        {
            var tileDefMan = client.ResolveDependency<ITileDefinitionManager>();
            var resMan = client.ResolveDependency<IResourceManager>();
            var resCache = client.ResolveDependency<IResourceCache>();
            var protoMan = client.ResolveDependency<IPrototypeManager>();

            // Issue 3: OpenSpace and StairwellOpen must specify a valid, fully transparent 32x32 sprite
            // so ClydeTileDefinitionManager includes them in the tile atlas rather than falling back to ErrorTileRegion (pink checkerboard).
            foreach (var tileIdName in new[] { "OpenSpace", "StairwellOpen" })
            {
                var tileDef = tileDefMan[tileIdName];
                Assert.Multiple(() =>
                {
                    Assert.That(tileDef.TileId, Is.Not.EqualTo((ushort) 0),
                        $"{tileIdName} must have a non-zero TileId.");
                    Assert.That(tileDef.Sprite, Is.Not.Null,
                        $"{tileIdName} must define a Sprite path so Clyde does not fall back to noTile.png.");
                });

                var spritePath = tileDef.Sprite!.Value;
                Assert.That(resCache.TryGetResource<TextureResource>(spritePath, out var texRes), Is.True,
                    $"{tileIdName} sprite '{spritePath}' must load as a TextureResource on client.");
                Assert.That(texRes, Is.Not.Null);

                using var stream = resMan.ContentFileRead(spritePath);
                using var image = Image.Load<Rgba32>(stream);
                Assert.Multiple(() =>
                {
                    Assert.That(image.Width, Is.EqualTo(32), $"{spritePath} width must be 32px.");
                    Assert.That(image.Height, Is.EqualTo(32), $"{spritePath} height must be 32px.");
                });

                var anyOpaquePixel = false;
                for (var y = 0; y < image.Height && !anyOpaquePixel; y++)
                {
                    for (var x = 0; x < image.Width; x++)
                    {
                        if (image[x, y].A != 0)
                        {
                            anyOpaquePixel = true;
                            break;
                        }
                    }
                }

                Assert.That(anyOpaquePixel, Is.False,
                    $"{tileIdName} sprite '{spritePath}' must be 100% transparent (RGBA alpha=0) so lower Z-levels composite cleanly.");
            }

            // Issue 2 & compositing: ZDeckComposite and ZStairPortalComposite shaders must parse & instantiate cleanly on client.
            Assert.Multiple(() =>
            {
                Assert.That(protoMan.TryIndex(ZDeckCompositeId, out var deckShaderProto), Is.True,
                    "ZDeckComposite shader prototype must exist.");
                Assert.That(deckShaderProto!.Instance(), Is.Not.Null,
                    "ZDeckComposite shader must instantiate cleanly.");

                Assert.That(protoMan.TryIndex(ZDeckLowerCompositeId, out var lowerDeckShaderProto), Is.True,
                    "ZDeckLowerComposite shader prototype must exist.");
                Assert.That(lowerDeckShaderProto!.InstanceUnique(), Is.Not.Null,
                    "ZDeckLowerComposite shader must instantiate cleanly.");

                Assert.That(protoMan.TryIndex(ZDeckCopyId, out var deckCopyShaderProto), Is.True,
                    "ZDeckCopy shader prototype must exist.");
                Assert.That(deckCopyShaderProto!.Instance(), Is.Not.Null,
                    "ZDeckCopy shader must instantiate cleanly.");

                Assert.That(protoMan.TryIndex(ZStairPortalCompositeId, out var stairShaderProto), Is.True,
                    "ZStairPortalComposite shader prototype must exist.");
                Assert.That(stairShaderProto!.InstanceUnique(), Is.Not.Null,
                    "ZStairPortalComposite shader must instantiate cleanly.");

                Assert.That(protoMan.TryIndex(ZLookUpOverlayCompositeId, out var lookUpShaderProto), Is.True,
                    "ZLookUpOverlayComposite shader prototype must exist.");
                Assert.That(lookUpShaderProto!.InstanceUnique(), Is.Not.Null,
                    "ZLookUpOverlayComposite shader must instantiate cleanly.");

                Assert.That(protoMan.TryIndex(ZLightTransmitId, out var zLightTransmitProto), Is.True,
                    "ZLightTransmit shader prototype must exist.");
                var zLightTransmitInst = zLightTransmitProto!.InstanceUnique();
                Assert.That(zLightTransmitInst, Is.Not.Null,
                    "ZLightTransmit shader must instantiate cleanly.");
                Assert.DoesNotThrow(() => zLightTransmitInst.SetParameter("clampOverscan", 1f),
                    "ZLightTransmit shader must accept clampOverscan parameter for overscanned downward aux viewports.");
                zLightTransmitInst.Dispose();

                Assert.That(protoMan.TryIndex(ZLightTransmitPointId, out var zLightTransmitPointProto), Is.True,
                    "ZLightTransmitPoint shader prototype must exist.");
                Assert.That(zLightTransmitPointProto!.InstanceUnique(), Is.Not.Null,
                    "ZLightTransmitPoint shader must instantiate cleanly.");

                Assert.That(protoMan.TryIndex(ZLightTransmitAddId, out var zLightTransmitAddProto), Is.True,
                    "ZLightTransmitAdd shader prototype must exist.");
                Assert.That(zLightTransmitAddProto!.Instance(), Is.Not.Null,
                    "ZLightTransmitAdd shader must instantiate cleanly.");

                Assert.That(protoMan.TryIndex(ZLightTransmitMaxId, out var zLightTransmitMaxProto), Is.True,
                    "ZLightTransmitMax shader prototype must exist.");
                Assert.That(zLightTransmitMaxProto!.InstanceUnique(), Is.Not.Null,
                    "ZLightTransmitMax shader must instantiate cleanly.");

                Assert.That(protoMan.TryIndex(ZLightStarlightMaxId, out var zLightStarlightMaxProto), Is.True,
                    "ZLightStarlightMax shader prototype must exist.");
                Assert.That(zLightStarlightMaxProto!.InstanceUnique(), Is.Not.Null,
                    "ZLightStarlightMax shader must instantiate cleanly.");

                Assert.That(resMan.ContentFileExists(new ResPath("/Textures/Shaders/zdeck_lower_composite.swsl")), Is.True,
                    "zdeck_lower_composite.swsl must exist in client content resources.");
                Assert.That(resMan.ContentFileExists(new ResPath("/Textures/Shaders/zdeck_copy.swsl")), Is.True,
                    "zdeck_copy.swsl must exist in client content resources.");
                Assert.That(resMan.ContentFileExists(new ResPath("/Textures/Shaders/zstair_portal_composite.swsl")), Is.True,
                    "zstair_portal_composite.swsl must exist in client content resources.");
                Assert.That(resMan.ContentFileExists(new ResPath("/Textures/Shaders/zlookup_overlay.swsl")), Is.True,
                    "zlookup_overlay.swsl must exist in client content resources.");
                Assert.That(resMan.ContentFileExists(new ResPath("/Textures/Shaders/zlight_transmit.swsl")), Is.True,
                    "zlight_transmit.swsl must exist in client content resources.");
                Assert.That(resMan.ContentFileExists(new ResPath("/Textures/Shaders/zlight_transmit_point.swsl")), Is.True,
                    "zlight_transmit_point.swsl must exist in client content resources.");
                Assert.That(resMan.ContentFileExists(new ResPath("/Textures/Shaders/zlight_transmit_add.swsl")), Is.True,
                    "zlight_transmit_add.swsl must exist in client content resources.");
                Assert.That(resMan.ContentFileExists(new ResPath("/Textures/Shaders/zlight_transmit_max.swsl")), Is.True,
                    "zlight_transmit_max.swsl must exist in client content resources.");
                Assert.That(resMan.ContentFileExists(new ResPath("/Textures/Shaders/zlight_starlight_max.swsl")), Is.True,
                    "zlight_starlight_max.swsl must exist in client content resources.");
            });
        });
    }

    [Test]
    public async Task TestCollectVisibleLowerDecksCullingCascadeAndChunkMasks()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var openingCache = server.System<ZOpeningCacheSystem>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;
            var openSpaceId = tileDefMan["OpenSpace"].TileId;
            var latticeId = tileDefMan["Lattice"].TileId;

            var net = zLevels.CreateZNetwork();
            var mapNeg2 = zLevels.EnsureMapAtDepth(net.Owner, -2, "Deck -2");
            var mapNeg1 = zLevels.EnsureMapAtDepth(net.Owner, -1, "Deck -1");
            var map0 = zLevels.EnsureMapAtDepth(net.Owner, 0, "Deck 0");

            var mapNeg2Id = entMan.GetComponent<MapComponent>(mapNeg2.Owner).MapId;
            var mapNeg1Id = entMan.GetComponent<MapComponent>(mapNeg1.Owner).MapId;
            var map0Id = entMan.GetComponent<MapComponent>(map0.Owner).MapId;

            var gridNeg2 = mapSys.CreateGridEntity(mapNeg2Id);
            var gridNeg1 = mapSys.CreateGridEntity(mapNeg1Id);
            var grid0 = mapSys.CreateGridEntity(map0Id);

            var assembly = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: false, name: "PerfRegressionStation");
            zLevels.AttachDeckGrid(assembly.Owner, grid0.Owner, 0, makeMaster: true);
            zLevels.AttachDeckGrid(assembly.Owner, gridNeg1.Owner, -1);
            zLevels.AttachDeckGrid(assembly.Owner, gridNeg2.Owner, -2);

            // Batch-stamp 32x32 solid Plating on Deck 0 and Deck -2, and only X=0..15 on Deck -1 (leaving X=16..31 empty on Deck -1!)
            var deck0Tiles = new List<(Vector2i, Tile)>(32 * 32);
            var deckNeg2Tiles = new List<(Vector2i, Tile)>(32 * 32);
            var deckNeg1Tiles = new List<(Vector2i, Tile)>(16 * 32);

            for (var x = 0; x < 32; x++)
            {
                for (var y = 0; y < 32; y++)
                {
                    var idx = new Vector2i(x, y);
                    deck0Tiles.Add((idx, new Tile(platingId)));
                    deckNeg2Tiles.Add((idx, new Tile(platingId)));
                    if (x < 16)
                        deckNeg1Tiles.Add((idx, new Tile(platingId)));
                }
            }

            mapSys.SetTiles(grid0.Owner, grid0.Comp, deck0Tiles);
            mapSys.SetTiles(gridNeg1.Owner, gridNeg1.Comp, deckNeg1Tiles);
            mapSys.SetTiles(gridNeg2.Owner, gridNeg2.Comp, deckNeg2Tiles);

            // 1) Verify batched SetTiles populated NonSpaceMask, NonEmptyMask, and OpenTileMask cleanly
            Assert.That(openingCache.TryGetChunk(grid0.Owner, new Vector2i(0, 0), out var chunk00), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(chunk00.OpenTileMask, Is.EqualTo(0UL), "Solid 8x8 plating chunk must have OpenTileMask == 0.");
                Assert.That(chunk00.NonSpaceMask, Is.EqualTo(ulong.MaxValue), "Solid 8x8 plating chunk must have NonSpaceMask == MaxValue.");
                Assert.That(chunk00.NonEmptyMask, Is.EqualTo(ulong.MaxValue), "Solid 8x8 plating chunk must have NonEmptyMask == MaxValue.");
            });

            // Verify OpenSpace vs Lattice bitmasks via batched SetTiles on (1, 1) and (2, 1)
            mapSys.SetTiles(grid0.Owner, grid0.Comp, new List<(Vector2i, Tile)>
            {
                (new Vector2i(1, 1), new Tile(openSpaceId)),
                (new Vector2i(2, 1), new Tile(latticeId)),
            });

            Assert.That(openingCache.TryGetChunk(grid0.Owner, new Vector2i(0, 0), out chunk00), Is.True);
            var openBit = 1UL << ZOpeningCacheComponent.LocalToBitIndex(1, 1);
            var latticeBit = 1UL << ZOpeningCacheComponent.LocalToBitIndex(2, 1);
            Assert.Multiple(() =>
            {
                Assert.That((chunk00.OpenTileMask & openBit) != 0UL, Is.True, "OpenSpace must be transparent/open downward.");
                Assert.That((chunk00.NonSpaceMask & openBit) != 0UL, Is.True, "OpenSpace has isSpace=false -> NonSpaceMask bit set.");
                Assert.That((chunk00.NonEmptyMask & openBit) != 0UL, Is.True, "OpenSpace is non-empty -> NonEmptyMask bit set.");

                Assert.That((chunk00.OpenTileMask & latticeBit) != 0UL, Is.True, "Lattice must be transparent/open downward.");
                Assert.That((chunk00.NonSpaceMask & latticeBit) == 0UL, Is.True, "Lattice has isSpace=true -> NonSpaceMask bit clear.");
                Assert.That((chunk00.NonEmptyMask & latticeBit) != 0UL, Is.True, "Lattice is non-empty -> NonEmptyMask bit set.");
            });

            // Restore (1, 1) and (2, 1) back to solid plating for culling tests
            mapSys.SetTiles(grid0.Owner, grid0.Comp, new List<(Vector2i, Tile)>
            {
                (new Vector2i(1, 1), new Tile(platingId)),
                (new Vector2i(2, 1), new Tile(platingId)),
            });

            var visible = new List<(EntityUid MapUid, MapId MapId, int Depth)>();

            // 2) Sealed solid floor room -> 0 lower decks
            openingCache.CollectVisibleLowerDecks(
                map0.Owner,
                map0Id,
                new Vector2(8.5f, 10.5f),
                new Box2(2f, 4f, 15f, 16f),
                drawFov: true,
                maxBelowRender: 5,
                visible);
            Assert.That(visible, Is.Empty, "Sealed solid room must return 0 visible lower decks.");

            // 3) OpenSpace behind a solid wall barrier at x=11 (y=5..15)
            for (var y = 5; y <= 15; y++)
            {
                entMan.SpawnEntity("WallSolid", new EntityCoordinates(grid0.Owner, new Vector2(11.5f, y + 0.5f)));
            }

            mapSys.SetTile(grid0.Owner, grid0.Comp, new Vector2i(13, 10), new Tile(openSpaceId));

            // With FOV enabled (normal player): wall occludes (13, 10) -> 0 lower decks!
            openingCache.CollectVisibleLowerDecks(
                map0.Owner,
                map0Id,
                new Vector2(8.5f, 10.5f),
                new Box2(2f, 4f, 15.5f, 16f),
                drawFov: true,
                maxBelowRender: 5,
                visible);
            Assert.That(visible, Is.Empty, "OpenSpace hidden behind WallSolid must be culled when drawFov is true.");

            // With FOV disabled (ghost/admin): sees through wall to Deck -1 (and stops because Deck -1 is solid over [2..15.5])
            openingCache.CollectVisibleLowerDecks(
                map0.Owner,
                map0Id,
                new Vector2(8.5f, 10.5f),
                new Box2(2f, 4f, 15.5f, 16f),
                drawFov: false,
                maxBelowRender: 5,
                visible);
            Assert.Multiple(() =>
            {
                Assert.That(visible.Count, Is.EqualTo(1), "Ghost (drawFov=false) must see Deck -1 through wall.");
                Assert.That(visible[0].MapUid, Is.EqualTo(mapNeg1.Owner));
                Assert.That(visible[0].Depth, Is.EqualTo(-1));
            });

            // 4) OpenSpace in direct LOS over an EMPTY region of Deck -1 (X=22, where Deck -1 has no tiles/entities, Deck -2 has solid plating)
            mapSys.SetTile(grid0.Owner, grid0.Comp, new Vector2i(22, 10), new Tile(openSpaceId));
            openingCache.CollectVisibleLowerDecks(
                map0.Owner,
                map0Id,
                new Vector2(24.5f, 10.5f),
                new Box2(18f, 4f, 30f, 16f),
                drawFov: true,
                maxBelowRender: 5,
                visible);
            Assert.Multiple(() =>
            {
                Assert.That(visible.Count, Is.EqualTo(1), "Empty Deck -1 must be culled while non-empty Deck -2 is still returned.");
                Assert.That(visible[0].MapUid, Is.EqualTo(mapNeg2.Owner));
                Assert.That(visible[0].Depth, Is.EqualTo(-2), "Skipped empty Deck -1 must preserve exact Depth == -2 for stacked darkening.");
            });

            // 5) OpenSpace in direct LOS over populated SOLID Deck -1 -> returns ONLY Deck -1 (stops cascade to Deck -2)
            mapSys.SetTile(grid0.Owner, grid0.Comp, new Vector2i(6, 10), new Tile(openSpaceId));
            openingCache.CollectVisibleLowerDecks(
                map0.Owner,
                map0Id,
                new Vector2(8.5f, 10.5f),
                new Box2(2f, 4f, 14f, 16f),
                drawFov: true,
                maxBelowRender: 5,
                visible);
            Assert.Multiple(() =>
            {
                Assert.That(visible.Count, Is.EqualTo(1), "Solid floor on Deck -1 under visible opening must stop cascade to Deck -2.");
                Assert.That(visible[0].MapUid, Is.EqualTo(mapNeg1.Owner));
                Assert.That(visible[0].Depth, Is.EqualTo(-1));
            });

            // 6) Cut aligned OpenSpace on Deck -1 at (6, 10) -> cascades to [Deck -1, Deck -2] in shallowest-first order
            //    and verify 4-tuple overload returns tight WorldApertureBounds around (6, 10) rather than full viewport.
            mapSys.SetTile(gridNeg1.Owner, gridNeg1.Comp, new Vector2i(6, 10), new Tile(openSpaceId));
            var visibleWithBounds = new List<(EntityUid MapUid, MapId MapId, int Depth, Box2 WorldApertureBounds)>();
            openingCache.CollectVisibleLowerDecks(
                map0.Owner,
                map0Id,
                new Vector2(8.5f, 10.5f),
                new Box2(2f, 4f, 14f, 16f),
                drawFov: true,
                maxBelowRender: 5,
                visibleWithBounds);
            Assert.Multiple(() =>
            {
                Assert.That(visibleWithBounds.Count, Is.EqualTo(2), "Aligned opening on Deck -1 must cascade to Deck -2.");
                Assert.That(visibleWithBounds[0].MapUid, Is.EqualTo(mapNeg1.Owner));
                Assert.That(visibleWithBounds[0].Depth, Is.EqualTo(-1));
                Assert.That(visibleWithBounds[0].WorldApertureBounds.Width, Is.LessThanOrEqualTo(1.01f),
                    "Single-tile opening must return tight WorldApertureBounds width for cropped aux viewport.");
                Assert.That(visibleWithBounds[0].WorldApertureBounds.Height, Is.LessThanOrEqualTo(1.01f),
                    "Single-tile opening must return tight WorldApertureBounds height for cropped aux viewport.");
                Assert.That(visibleWithBounds[1].MapUid, Is.EqualTo(mapNeg2.Owner));
                Assert.That(visibleWithBounds[1].Depth, Is.EqualTo(-2));
            });

            // 7) Verify VisibleDeck0OpeningsVersion stays stable when moving inside the same visible opening footprint
            //    (preserving 60 Hz lower-deck cache hits) and increments immediately when stepping past an occluder
            //    uncovers a previously FOV-hidden opening (so downward lighting refreshes without lag).
            var versionBeforeMove = openingCache.VisibleDeck0OpeningsVersion;
            openingCache.CollectVisibleLowerDecks(
                map0.Owner,
                map0Id,
                new Vector2(8.6f, 10.5f),
                new Box2(2f, 4f, 14f, 16f),
                drawFov: true,
                maxBelowRender: 5,
                visibleWithBounds);
            Assert.That(openingCache.VisibleDeck0OpeningsVersion, Is.EqualTo(versionBeforeMove),
                "Sub-tile movement without changing visible Deck 0 openings must not invalidate the lower-deck cache.");

            openingCache.CollectVisibleLowerDecks(
                map0.Owner,
                map0Id,
                new Vector2(12.5f, 10.5f),
                new Box2(2f, 4f, 15.5f, 16f),
                drawFov: true,
                maxBelowRender: 5,
                visibleWithBounds);
            Assert.That(openingCache.VisibleDeck0OpeningsVersion, Is.GreaterThan(versionBeforeMove),
                "Uncovering a previously wall-occluded opening on Deck 0 must increment VisibleDeck0OpeningsVersion.");
        });
    }

    [Test]
    public async Task TestStationaryViewerPvsDoesNotExpireAfterHysteresis()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var xformSys = server.System<SharedTransformSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var pvsSys = server.System<ZVisibilityPvsSystem>();
        var playerMan = server.ResolveDependency<IPlayerManager>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        ICommonSession session = default!;
        EntityUid viewerUid = default;
        EntityUid grid0Uid = default;

        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(OxydCvars.ZPvsHysteresisSeconds, 1.5f);
            session = Pair.Player ?? playerMan.Sessions.First();
            var platingId = tileDefMan["Plating"].TileId;
            var openSpaceId = tileDefMan["OpenSpace"].TileId;

            var net = zLevels.CreateZNetwork();
            var mapNeg1 = zLevels.EnsureMapAtDepth(net.Owner, -1, "Deck -1");
            var map0 = zLevels.EnsureMapAtDepth(net.Owner, 0, "Deck 0");

            var gridNeg1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(mapNeg1.Owner).MapId);
            var grid0 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map0.Owner).MapId);
            grid0Uid = grid0.Owner;

            var assembly = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: false, name: "PvsFlickerRegression");
            zLevels.AttachDeckGrid(assembly.Owner, grid0.Owner, 0, makeMaster: true);
            zLevels.AttachDeckGrid(assembly.Owner, gridNeg1.Owner, -1);

            // 80x40 solid plating so (56, 20) is completely sealed and >15 tiles from both (13, 20) and exterior edges
            var tiles = new List<(Vector2i, Tile)>(80 * 40);
            for (var x = 0; x < 80; x++)
            {
                for (var y = 0; y < 40; y++)
                    tiles.Add((new Vector2i(x, y), new Tile(platingId)));
            }

            mapSys.SetTiles(grid0.Owner, grid0.Comp, tiles);
            mapSys.SetTiles(gridNeg1.Owner, gridNeg1.Comp, tiles);

            // OpenSpace hole in view range of (15.5, 20.5)
            mapSys.SetTile(grid0.Owner, grid0.Comp, new Vector2i(13, 20), new Tile(openSpaceId));

            viewerUid = entMan.SpawnEntity("MobHuman", new EntityCoordinates(grid0.Owner, new Vector2(15.5f, 20.5f)));
            playerMan.SetAttachedEntity(session, viewerUid);
            pvsSys.ForceEvaluateSession(session);

            Assert.That(pvsSys.GetActiveApertureEyeCount(session, depthFilter: -1), Is.EqualTo(1),
                "Initial evaluation must stream 1 Deck -1 eye.");
        });

        // Stand completely still for > 2 seconds (well past 1.5s PVS hysteresis):
        // previously PruneExpiredHysteresisEyes detached all eyes here, causing periodic black sublevel flicker!
        await Pair.RunTicksSync(75);

        await server.WaitAssertion(() =>
        {
            Assert.That(pvsSys.GetActiveApertureEyeCount(session, depthFilter: -1), Is.EqualTo(1),
                "Stationary viewer near an opening must retain Deck -1 PVS eye past hysteresis.");

            // Move viewer into sealed interior region (>15 tiles away from opening and exterior borders)
            xformSys.SetCoordinates(viewerUid, new EntityCoordinates(grid0Uid, new Vector2(56.5f, 20.5f)));
        });

        // Wait past 1.5s hysteresis after moving away from openings -> eye must cleanly unsubscribe!
        await Pair.RunTicksSync(75);

        await server.WaitAssertion(() =>
        {
            Assert.That(pvsSys.GetActiveApertureEyeCount(session, depthFilter: -1), Is.EqualTo(0),
                "Viewer moved into sealed solid region must unsubscribe Deck -1 PVS eye after hysteresis.");
        });
    }

    [Test]
    public async Task TestBidirectionalStairPortalsDirectionAndWallClamping()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var stairSys = server.System<SharedZStairSystem>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;
            var stairwellOpenId = tileDefMan["StairwellOpen"].TileId;

            var net = zLevels.CreateZNetwork();
            var mapNeg1 = zLevels.EnsureMapAtDepth(net.Owner, -1, "Deck -1");
            var map0 = zLevels.EnsureMapAtDepth(net.Owner, 0, "Deck 0");
            var mapNeg1Id = entMan.GetComponent<MapComponent>(mapNeg1.Owner).MapId;
            var map0Id = entMan.GetComponent<MapComponent>(map0.Owner).MapId;

            var gridNeg1 = mapSys.CreateGridEntity(mapNeg1Id);
            var grid0 = mapSys.CreateGridEntity(map0Id);

            var assembly = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: false, name: "StairPortalRegression");
            zLevels.AttachDeckGrid(assembly.Owner, grid0.Owner, 0, makeMaster: true);
            zLevels.AttachDeckGrid(assembly.Owner, gridNeg1.Owner, -1);

            var tiles = new List<(Vector2i, Tile)>(24 * 24);
            for (var x = 0; x < 24; x++)
            {
                for (var y = 0; y < 24; y++)
                    tiles.Add((new Vector2i(x, y), new Tile(platingId)));
            }

            mapSys.SetTiles(gridNeg1.Owner, gridNeg1.Comp, tiles);
            mapSys.SetTiles(grid0.Owner, grid0.Comp, tiles);
            mapSys.SetTile(grid0.Owner, grid0.Comp, new Vector2i(10, 10), new Tile(stairwellOpenId));

            // Paired stacked lower ascending North (+Y, entered from South 0°) on Deck -1 at (10, 10)
            // and upper descending South (-Y, entered from North 180°) directly above on Deck 0 at (10, 10)
            var lowerUid = entMan.SpawnAttachedTo("ZStairLower", new EntityCoordinates(gridNeg1.Owner, new Vector2(10.5f, 10.5f)), rotation: Angle.Zero);
            var upperUid = entMan.SpawnAttachedTo("ZStairUpper", new EntityCoordinates(grid0.Owner, new Vector2(10.5f, 10.5f)), rotation: Angle.FromDegrees(180));
            var lowerComp = entMan.GetComponent<ZStairComponent>(lowerUid);
            var upperComp = entMan.GetComponent<ZStairComponent>(upperUid);

            Assert.That(lowerComp.PairedStair, Is.EqualTo(upperUid));
            Assert.That(upperComp.PairedStair, Is.EqualTo(lowerUid));

            // 1) Unobstructed upward & downward portals point in exact opposite directions to opposite decks
            var hasUp = stairSys.TryGetUpwardStairPortal(
                (lowerUid, lowerComp),
                out _,
                out _,
                out var upForward,
                out _,
                out var upDepthClear,
                out var upTargetMap);
            var hasDown = stairSys.TryGetDownwardStairPortal(
                (upperUid, upperComp),
                out _,
                out _,
                out var downForward,
                out _,
                out var downDepthClear,
                out var downTargetMap);

            Assert.Multiple(() =>
            {
                Assert.That(hasUp, Is.True, "Lower stair must resolve upward portal onto Deck 0.");
                Assert.That(upTargetMap, Is.EqualTo(map0Id));
                Assert.That(upForward.Y, Is.GreaterThan(0.99f), "Upward portal must extend North (+Y).");
                Assert.That(upDepthClear, Is.EqualTo(lowerComp.PortalPeekDepth).Within(0.01f));

                Assert.That(hasDown, Is.True, "Upper stair must resolve downward portal onto Deck -1.");
                Assert.That(downTargetMap, Is.EqualTo(mapNeg1Id));
                Assert.That(downForward.Y, Is.LessThan(-0.99f), "Downward portal must extend South (-Y), opposite ascent.");
                Assert.That(downDepthClear, Is.EqualTo(upperComp.PortalPeekDepth).Within(0.01f));
            });

            // 2) Place solid walls 2 tiles ahead on each target deck and verify BOTH portals clamp cleanly
            entMan.SpawnEntity("WallSolid", new EntityCoordinates(grid0.Owner, new Vector2(10.5f, 12.5f)));
            entMan.SpawnEntity("WallSolid", new EntityCoordinates(gridNeg1.Owner, new Vector2(10.5f, 8.5f)));

            var hasUpClamped = stairSys.TryGetUpwardStairPortal(
                (lowerUid, lowerComp),
                out _,
                out _,
                out _,
                out _,
                out var upDepthClamped,
                out _);
            var hasDownClamped = stairSys.TryGetDownwardStairPortal(
                (upperUid, upperComp),
                out _,
                out _,
                out _,
                out _,
                out var downDepthClamped,
                out _);

            Assert.Multiple(() =>
            {
                Assert.That(hasUpClamped, Is.True);
                Assert.That(upDepthClamped, Is.LessThan(upDepthClear).And.LessThan(2.0f),
                    "Upward stair portal must clamp before WallSolid on Deck 0.");
                Assert.That(hasDownClamped, Is.True);
                Assert.That(downDepthClamped, Is.LessThan(downDepthClear).And.LessThan(2.5f),
                    "Downward stair portal must clamp before WallSolid on Deck -1.");
            });

            // 3) Verify viewer-oriented perspective frustum & per-ray target-deck wall occlusion:
            //    Standing straight in front of ZStairLower sees a wide cone where the center ray stops at
            //    WallSolid (10, 12) while angled side rays pass freely around the wall corner!
            Assert.That(stairSys.TryComputeStairPortalFrustum(
                (lowerUid, lowerComp),
                new Vector2(10.5f, 8.5f),
                out var straightUpFrustum), Is.True);

            var centerWallDist = stairSys.RayCastTargetDeckWall(
                straightUpFrustum.TargetGridUid,
                straightUpFrustum.OriginWorld,
                straightUpFrustum.ForwardWorld,
                straightUpFrustum.MaxRange,
                out var centerHitWall);

            var sideAngle = straightUpFrustum.RightAngle * 0.85f;
            var sideDir = straightUpFrustum.ForwardWorld * MathF.Cos(sideAngle) +
                          straightUpFrustum.RightWorld * MathF.Sin(sideAngle);
            var sideRayDist = stairSys.RayCastTargetDeckWall(
                straightUpFrustum.TargetGridUid,
                straightUpFrustum.OriginWorld + straightUpFrustum.RightWorld * straightUpFrustum.HalfWidth,
                sideDir,
                straightUpFrustum.MaxRange,
                out var sideHitWall);

            Assert.That(stairSys.TryComputeStairPortalFrustum(
                (lowerUid, lowerComp),
                new Vector2(12.5f, 9.0f),
                out var rightSideFrustum), Is.True);

            Assert.Multiple(() =>
            {
                Assert.That(centerHitWall, Is.True, "Center ray must hit WallSolid at (10, 12).");
                Assert.That(centerWallDist, Is.LessThan(2.5f), "Wall-stopped center ray must not pass through (10, 12).");
                Assert.That(sideHitWall, Is.False, "Unobstructed angled ray passing right of (10, 12) must not be blocked.");
                Assert.That(sideRayDist, Is.EqualTo(straightUpFrustum.MaxRange).Within(0.01f));

                Assert.That(rightSideFrustum.RightAngle - rightSideFrustum.LeftAngle,
                    Is.LessThan(straightUpFrustum.RightAngle - straightUpFrustum.LeftAngle),
                    "Moving to the right side must narrow the perspective portal cone.");
                Assert.That((rightSideFrustum.LeftAngle + rightSideFrustum.RightAngle) * 0.5f,
                    Is.LessThan(-0.4f),
                    "Moving to the right side must aim the cone toward the opposite (left) side.");

                Assert.That(stairSys.TryComputeStairPortalFrustum(
                    (lowerUid, lowerComp),
                    new Vector2(10.5f, 12.0f),
                    out _), Is.False, "Standing behind ZStairLower must close the upward portal.");

                Assert.That(stairSys.TryComputeStairPortalFrustum(
                    (upperUid, upperComp),
                    new Vector2(10.5f, 8.0f),
                    out _), Is.False, "Standing behind ZStairUpper (South) must close the downward portal.");
            });

            // 4) Spawn an adjacent row of WallSolid tiles at (9, 12), (10, 12), (11, 12) on Deck 0 and verify
            //    angled rays sweeping across the shared seams (x=10, x=11) reach the full wall back face (y≈13.0)
            //    without collapsing into triangular spikes at tile boundaries.
            entMan.SpawnEntity("WallSolid", new EntityCoordinates(grid0.Owner, new Vector2(9.5f, 12.5f)));
            entMan.SpawnEntity("WallSolid", new EntityCoordinates(grid0.Owner, new Vector2(11.5f, 12.5f)));

            for (var i = 0; i <= 24; i++)
            {
                var rayAngle = MathHelper.Lerp(-0.45f, 0.45f, i / 24f);
                var rayDir = straightUpFrustum.ForwardWorld * MathF.Cos(rayAngle) +
                             straightUpFrustum.RightWorld * MathF.Sin(rayAngle);
                var dist = stairSys.RayCastTargetDeckWall(
                    straightUpFrustum.TargetGridUid,
                    straightUpFrustum.OriginWorld,
                    rayDir,
                    straightUpFrustum.MaxRange,
                    out var hitWall);
                var endPos = straightUpFrustum.OriginWorld + rayDir * dist;

                Assert.That(hitWall, Is.True, $"Ray {i} must hit the continuous 3-tile WallSolid row.");
                Assert.That(endPos.Y, Is.InRange(12.98f, 13.00f),
                    $"Ray {i} across shared wall seam collapsed early at y={endPos.Y:F3} instead of full wall back face.");
            }
        });
    }

    [Test]
    public async Task TestSpaceLightPropagatesAcrossMultiZStackAndPreservesPlanetMaps()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var spaceLight = server.System<SpaceLightSystem>();
        var openingCache = server.System<ZOpeningCacheSystem>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        await server.WaitAssertion(() =>
        {
            var floorSteelId = tileDefMan["FloorSteel"].TileId;
            var openSpaceId = tileDefMan["OpenSpace"].TileId;

            // 1) Space-lit 3-deck stack (Deck 0 enclosed room exposed to space through Deck +1 OpenSpace and empty Deck +2)
            var spaceNet = zLevels.CreateZNetwork();
            var spaceMap0 = zLevels.EnsureMapAtDepth(spaceNet.Owner, 0, "Space Deck 0");
            var spaceMap1 = zLevels.EnsureMapAtDepth(spaceNet.Owner, 1, "Space Deck +1");
            var spaceMap2 = zLevels.EnsureMapAtDepth(spaceNet.Owner, 2, "Space Deck +2");

            var spaceMap0Id = entMan.GetComponent<MapComponent>(spaceMap0.Owner).MapId;
            var spaceMap1Id = entMan.GetComponent<MapComponent>(spaceMap1.Owner).MapId;
            var spaceMap2Id = entMan.GetComponent<MapComponent>(spaceMap2.Owner).MapId;

            spaceLight.ApplySpaceLightToMap(spaceMap0.Owner, spaceMap0Id);

            var grid0 = mapSys.CreateGridEntity(spaceMap0Id);
            var grid1 = mapSys.CreateGridEntity(spaceMap1Id);
            var grid2 = mapSys.CreateGridEntity(spaceMap2Id);

            var assembly = zLevels.CreateMultiZGridAssembly(spaceNet.Owner, isShip: false, name: "SpaceLightStack");
            zLevels.AttachDeckGrid(assembly.Owner, grid0.Owner, 0, makeMaster: true);
            zLevels.AttachDeckGrid(assembly.Owner, grid1.Owner, 1);
            zLevels.AttachDeckGrid(assembly.Owner, grid2.Owner, 2);

            // Deck 0 has solid FloorSteel at (5, 5), Deck +1 has OpenSpace at (5, 5), Deck +2 has no tile at (5, 5)
            mapSys.SetTile(grid0.Owner, grid0.Comp, new Vector2i(5, 5), new Tile(floorSteelId));
            mapSys.SetTile(grid1.Owner, grid1.Comp, new Vector2i(5, 5), new Tile(openSpaceId));

            Assert.Multiple(() =>
            {
                Assert.That(entMan.HasComponent<SpaceLightComponent>(spaceMap0.Owner), Is.True,
                    "Deck 0 must carry SpaceLightComponent.");
                Assert.That(entMan.HasComponent<SpaceLightComponent>(spaceMap1.Owner), Is.True,
                    "Deck +1 must inherit SpaceLightComponent when attached to a space-lit Z-network.");
                Assert.That(entMan.HasComponent<SpaceLightComponent>(spaceMap2.Owner), Is.True,
                    "Deck +2 must inherit SpaceLightComponent when attached to a space-lit Z-network.");

                var light0 = entMan.GetComponent<MapLightComponent>(spaceMap0.Owner).AmbientLightColor;
                var light1 = entMan.GetComponent<MapLightComponent>(spaceMap1.Owner).AmbientLightColor;
                var light2 = entMan.GetComponent<MapLightComponent>(spaceMap2.Owner).AmbientLightColor;
                Assert.That(light1, Is.EqualTo(light0), "Deck +1 starlight ambient must match Deck 0.");
                Assert.That(light2, Is.EqualTo(light0), "Deck +2 starlight ambient must match Deck 0.");

                // Verify Deck 0's exposed tile (5, 5) has NonSpaceMask bit set so RoofOverlay shades it black on space maps.
                Assert.That(openingCache.TryGetChunk(grid0.Owner, new Vector2i(0, 0), out var chunk0), Is.True);
                var bit = 1UL << ZOpeningCacheComponent.LocalToBitIndex(5, 5);
                Assert.That((chunk0.NonSpaceMask & bit) != 0UL, Is.True,
                    "Exposed FloorSteel tile in enclosed room must be marked in NonSpaceMask for space roof shading.");
            });

            // 2) Planet/sunlit Multi-Z network with explicit MapLightComponent must NOT receive SpaceLightComponent.
            var planetNet = zLevels.CreateZNetwork();
            var planetMap0 = zLevels.EnsureMapAtDepth(planetNet.Owner, 0, "Planet Deck 0");
            var planetMap1 = zLevels.EnsureMapAtDepth(planetNet.Owner, 1, "Planet Deck +1");
            var planetColor = Robust.Shared.Maths.Color.FromHex("#D8B059");
            var planetLight0 = entMan.EnsureComponent<MapLightComponent>(planetMap0.Owner);
            planetLight0.AmbientLightColor = planetColor;

            spaceLight.PropagateSpaceLightToNetwork(planetNet.Owner);

            Assert.Multiple(() =>
            {
                Assert.That(entMan.HasComponent<SpaceLightComponent>(planetMap0.Owner), Is.False,
                    "Explicit planetary MapLight maps must not be tagged with SpaceLightComponent.");
                Assert.That(entMan.HasComponent<SpaceLightComponent>(planetMap1.Owner), Is.False,
                    "Sibling maps in a planetary Z-network must not be tagged with SpaceLightComponent.");
                Assert.That(entMan.GetComponent<MapLightComponent>(planetMap0.Owner).AmbientLightColor, Is.EqualTo(planetColor),
                    "Explicit planetary AmbientLightColor must remain unmodified.");
            });
        });
    }

    [Test]
    public async Task TestMappingModeEntryReentryAndZLevelToolbar()
    {
        var server = Pair.Server;
        var client = Pair.Client;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var playerMan = server.ResolveDependency<IPlayerManager>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;
            var net = zLevels.CreateZNetwork();
            var map0 = zLevels.EnsureMapAtDepth(net.Owner, 0, "Bridge");
            var map1 = zLevels.EnsureMapAtDepth(net.Owner, 1, "Upper Deck");

            var g0 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map0.Owner).MapId);
            var g1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map1.Owner).MapId);
            mapSys.SetTile(g0.Owner, g0.Comp, new Vector2i(2, 2), new Tile(platingId));
            mapSys.SetTile(g1.Owner, g1.Comp, new Vector2i(2, 2), new Tile(platingId));

            var asm = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: false, name: "MappingTestStation");
            zLevels.AttachDeckGrid(asm.Owner, g0.Owner, 0, makeMaster: true);
            zLevels.AttachDeckGrid(asm.Owner, g1.Owner, 1);

            var session = Pair.Player ?? playerMan.Sessions.First();
            var mapper = entMan.SpawnEntity("AdminObserver", new EntityCoordinates(g1.Owner, new Vector2(2.5f, 2.5f)));
            playerMan.SetAttachedEntity(session, mapper);
        });

        await Pair.RunTicksSync(5);

        var stateMan = client.ResolveDependency<IStateManager>();
        var uiMan = client.ResolveDependency<IUserInterfaceManager>();

        // 1) Entering MappingState must succeed without throwing on ViewportContainer lookup.
        await client.WaitAssertion(() =>
        {
            Assert.DoesNotThrow(() => stateMan.RequestStateChange<MappingState>());
            Assert.That(stateMan.CurrentState, Is.InstanceOf<MappingState>());
            Assert.That(uiMan.ActiveScreen, Is.InstanceOf<MappingScreen>());
        });

        await Pair.RunTicksSync(5);

        await client.WaitAssertion(() =>
        {
            var screen = (MappingScreen) uiMan.ActiveScreen!;
            Assert.That(screen.ZLevelLabel.Text, Does.Contain("+1"),
                "MappingState must update ZLevelLabel to reflect the mapper's current Z-level.");
        });

        // 2) Exiting and re-entering MappingState on the same map must cleanly refresh ZLevelLabel.
        await client.WaitAssertion(() =>
        {
            Assert.DoesNotThrow(() => stateMan.RequestStateChange<MainScreen>());
            Assert.DoesNotThrow(() => stateMan.RequestStateChange<MappingState>());
        });

        await Pair.RunTicksSync(5);

        await client.WaitAssertion(() =>
        {
            var screen = (MappingScreen) uiMan.ActiveScreen!;
            Assert.That(screen.ZLevelLabel.Text, Does.Contain("+1"),
                "Re-entering MappingState on the same map must refresh ZLevelLabel instead of staying stuck at Z: 0.");
            Assert.DoesNotThrow(() => stateMan.RequestStateChange<MainScreen>());
        });
    }
}
