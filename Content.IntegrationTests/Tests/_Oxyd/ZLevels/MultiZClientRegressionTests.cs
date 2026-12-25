#nullable enable
using System.Collections.Generic;
using System.Numerics;
using Content.IntegrationTests.Fixtures;
using Content.Server._Oxyd.ZLevels.Systems;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Systems;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Shared.ContentPack;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Content.IntegrationTests.Tests._Oxyd.ZLevels;

[TestFixture]
public sealed partial class MultiZClientRegressionTests : GameTest
{
    private static readonly ProtoId<ShaderPrototype> ZDeckCompositeId = "ZDeckComposite";
    private static readonly ProtoId<ShaderPrototype> ZStairPortalCompositeId = "ZStairPortalComposite";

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

                Assert.That(protoMan.TryIndex(ZStairPortalCompositeId, out var stairShaderProto), Is.True,
                    "ZStairPortalComposite shader prototype must exist.");
                Assert.That(stairShaderProto!.Instance(), Is.Not.Null,
                    "ZStairPortalComposite shader must instantiate cleanly.");

                Assert.That(resMan.ContentFileExists(new ResPath("/Textures/Shaders/zstair_portal_composite.swsl")), Is.True,
                    "zstair_portal_composite.swsl must exist in client content resources.");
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
            mapSys.SetTile(gridNeg1.Owner, gridNeg1.Comp, new Vector2i(6, 10), new Tile(openSpaceId));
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
                Assert.That(visible.Count, Is.EqualTo(2), "Aligned opening on Deck -1 must cascade to Deck -2.");
                Assert.That(visible[0].MapUid, Is.EqualTo(mapNeg1.Owner));
                Assert.That(visible[0].Depth, Is.EqualTo(-1));
                Assert.That(visible[1].MapUid, Is.EqualTo(mapNeg2.Owner));
                Assert.That(visible[1].Depth, Is.EqualTo(-2));
            });
        });
    }
}
