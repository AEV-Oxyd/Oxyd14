#nullable enable
using System.Numerics;
using Content.IntegrationTests.Fixtures;
using Content.Server._Oxyd.ZLevels.Systems;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Gravity;
using Content.Shared.Maps;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;

namespace Content.IntegrationTests.Tests._Oxyd.ZLevels;

[TestFixture]
public sealed partial class MultiZPhase1Tests : GameTest
{
    public override PoolSettings PoolSettings => new()
    {
        Dirty = true,
    };

    [Test]
    public async Task TestMultiZStackAndOpeningCache()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var xformSys = server.System<SharedTransformSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var openingCache = server.System<ZOpeningCacheSystem>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;
            var openSpaceId = tileDefMan["OpenSpace"].TileId;

            var net = zLevels.CreateZNetwork();
            var mapNeg1 = zLevels.EnsureMapAtDepth(net.Owner, -1, "Deck -1");
            var map0 = zLevels.EnsureMapAtDepth(net.Owner, 0, "Deck 0");
            var map1 = zLevels.EnsureMapAtDepth(net.Owner, 1, "Deck +1");

            Assert.Multiple(() =>
            {
                Assert.That(map0.Comp.MapAbove, Is.EqualTo(map1.Owner));
                Assert.That(map0.Comp.MapBelow, Is.EqualTo(mapNeg1.Owner));
                Assert.That(map1.Comp.MapBelow, Is.EqualTo(map0.Owner));
                Assert.That(mapNeg1.Comp.MapAbove, Is.EqualTo(map0.Owner));
                Assert.That(zLevels.TryGetMapAtDepth(net.Owner, -1, out var foundNeg1) && foundNeg1 == mapNeg1.Owner, Is.True);
                Assert.That(zLevels.TryGetMapOffset(map0.Owner, 1, out var found1) && found1 == map1.Owner, Is.True);
            });

            var gridNeg1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(mapNeg1.Owner).MapId);
            var grid0 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map0.Owner).MapId);
            var grid1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map1.Owner).MapId);

            // Offset & rotate MasterDeck before attaching sibling decks to prove alignment invariant
            xformSys.SetWorldPositionRotation(grid0.Owner, new Vector2(12f, -7f), Angle.FromDegrees(35));

            var assembly = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: true, name: "TestFrigate");
            zLevels.AttachDeckGrid(assembly.Owner, grid0.Owner, 0, makeMaster: true);
            zLevels.AttachDeckGrid(assembly.Owner, gridNeg1.Owner, -1);
            zLevels.AttachDeckGrid(assembly.Owner, grid1.Owner, 1);

            var (pos0, rot0) = xformSys.GetWorldPositionRotation(grid0.Owner);
            var (pos1, rot1) = xformSys.GetWorldPositionRotation(grid1.Owner);
            var (posNeg1, rotNeg1) = xformSys.GetWorldPositionRotation(gridNeg1.Owner);

            Assert.Multiple(() =>
            {
                Assert.That((pos1 - pos0).Length(), Is.LessThan(1e-4f));
                Assert.That((posNeg1 - pos0).Length(), Is.LessThan(1e-4f));
                Assert.That(MathF.Abs((float) (rot1 - rot0)), Is.LessThan(1e-4f));
                Assert.That(MathF.Abs((float) (rotNeg1 - rot0)), Is.LessThan(1e-4f));
                Assert.That(zLevels.TryResolveAlignedTile(grid0.Owner, new Vector2i(4, 4), -1, out var resolvedGrid, out _, out var resolvedTile), Is.True);
                Assert.That(resolvedGrid, Is.EqualTo(gridNeg1.Owner));
                Assert.That(resolvedTile, Is.EqualTo(new Vector2i(4, 4)));
            });

            // Fill 16x16 solid plating on Deck 0
            for (var x = 0; x < 16; x++)
            {
                for (var y = 0; y < 16; y++)
                {
                    mapSys.SetTile(grid0.Owner, grid0.Comp, new Vector2i(x, y), new Tile(platingId));
                }
            }

            // Interior bounds [1..14, 1..14] must have ZERO openings (indoor fast-path)
            Assert.That(openingCache.HasAnyOpeningInLocalBounds(grid0.Owner, new Box2(1f, 1f, 14f, 14f)), Is.False);
            Assert.That(openingCache.IsTileOpenDownward(grid0.Owner, new Vector2i(4, 4)), Is.False);
            // Exterior bounds past grid hull must report open
            Assert.That(openingCache.HasAnyOpeningInLocalBounds(grid0.Owner, new Box2(14f, 14f, 20f, 20f)), Is.True);

            // Cut an OpenSpace hole at (4, 4)
            var revBefore = entMan.GetComponent<ZOpeningCacheComponent>(grid0.Owner).Revision;
            mapSys.SetTile(grid0.Owner, grid0.Comp, new Vector2i(4, 4), new Tile(openSpaceId));

            Assert.Multiple(() =>
            {
                Assert.That(openingCache.IsTileOpenDownward(grid0.Owner, new Vector2i(4, 4)), Is.True);
                Assert.That(openingCache.HasAnyOpeningInLocalBounds(grid0.Owner, new Box2(1f, 1f, 14f, 14f)), Is.True);
                Assert.That(entMan.GetComponent<ZOpeningCacheComponent>(grid0.Owner).Revision, Is.GreaterThan(revBefore));
            });

            // Close the hole back with solid plating
            mapSys.SetTile(grid0.Owner, grid0.Comp, new Vector2i(4, 4), new Tile(platingId));
            Assert.That(openingCache.HasAnyOpeningInLocalBounds(grid0.Owner, new Box2(1f, 1f, 14f, 14f)), Is.False);

            // Place an anchored wall (OccluderComponent) at (5, 5) and verify OccluderMask updates
            var wall = entMan.SpawnEntity("WallSolid", new EntityCoordinates(grid0.Owner, new Vector2(5.5f, 5.5f)));
            Assert.That(openingCache.IsTileOccluded(grid0.Owner, new Vector2i(5, 5)), Is.True);

            entMan.DeleteEntity(wall);
            Assert.That(openingCache.IsTileOccluded(grid0.Owner, new Vector2i(5, 5)), Is.False);
        });
    }

    [Test]
    public async Task TestZPhysicsFallingAndStickyRampAscent()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var xformSys = server.System<SharedTransformSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var zPhysSys = server.System<SharedZPhysicsSystem>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        EntityUid netUid = default;
        EntityUid gridNeg1Uid = default;
        EntityUid grid0Uid = default;
        EntityUid moverUid = default;

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;
            var openSpaceId = tileDefMan["OpenSpace"].TileId;

            netUid = zLevels.CreateZNetwork().Owner;
            var mapNeg1 = zLevels.EnsureMapAtDepth(netUid, -1, "Deck -1");
            var map0 = zLevels.EnsureMapAtDepth(netUid, 0, "Deck 0");

            var gridNeg1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(mapNeg1.Owner).MapId);
            var grid0 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map0.Owner).MapId);
            gridNeg1Uid = gridNeg1.Owner;
            grid0Uid = grid0.Owner;

            // Give both grids gravity so entities fall
            var gravNeg1 = entMan.EnsureComponent<GravityComponent>(gridNeg1Uid);
            gravNeg1.Enabled = true;
            gravNeg1.Inherent = true;
            var grav0 = entMan.EnsureComponent<GravityComponent>(grid0Uid);
            grav0.Enabled = true;
            grav0.Inherent = true;

            var assembly = zLevels.CreateMultiZGridAssembly(netUid, isShip: false, name: "FallTestStation");
            zLevels.AttachDeckGrid(assembly.Owner, grid0Uid, 0, makeMaster: true);
            zLevels.AttachDeckGrid(assembly.Owner, gridNeg1Uid, -1);

            for (var x = 0; x < 6; x++)
            {
                for (var y = 0; y < 6; y++)
                {
                    mapSys.SetTile(gridNeg1Uid, gridNeg1.Comp, new Vector2i(x, y), new Tile(platingId));
                    mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(x, y), new Tile(platingId));
                }
            }

            // Cut hole on Deck 0 at (2, 2)
            mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(2, 2), new Tile(openSpaceId));

            // Spawn entity on solid tile (1.5, 2.5) on Deck 0
            moverUid = entMan.SpawnEntity(null, new EntityCoordinates(grid0Uid, new Vector2(1.5f, 2.5f)));
            entMan.AddComponent<ZPhysicsComponent>(moverUid);

            Assert.That(entMan.HasComponent<ActiveZPhysicsComponent>(moverUid), Is.False);

            // Step onto open cutout at (2.5, 2.5) -> wakes ActiveZPhysicsComponent
            xformSys.SetCoordinates(moverUid, new EntityCoordinates(grid0Uid, new Vector2(2.5f, 2.5f)));
            Assert.That(entMan.HasComponent<ActiveZPhysicsComponent>(moverUid), Is.True);
        });

        // Simulate ticks to fall from Deck 0 through the hole onto Deck -1 solid plating and settle
        await Pair.RunTicksSync(60);

        await server.WaitAssertion(() =>
        {
            var xform = entMan.GetComponent<TransformComponent>(moverUid);
            var zPhys = entMan.GetComponent<ZPhysicsComponent>(moverUid);

            Assert.Multiple(() =>
            {
                Assert.That(xform.GridUid, Is.EqualTo(gridNeg1Uid), "Entity should have fallen to aligned Deck -1 grid.");
                Assert.That((xform.LocalPosition - new Vector2(2.5f, 2.5f)).Length(), Is.LessThan(0.05f));
                Assert.That(zPhys.LocalPosition, Is.EqualTo(0f).Within(0.01f));
                Assert.That(entMan.HasComponent<ActiveZPhysicsComponent>(moverUid), Is.False, "Settled entity should deactivate ActiveZPhysicsComponent.");
            });

            // Now place a sticky ramp (ZLevelHighGroundComponent) at (3, 2) on Deck -1 and walk up it
            var rampUid = entMan.SpawnEntity(null, new EntityCoordinates(gridNeg1Uid, new Vector2(3.5f, 2.5f)));
            var rampXform = entMan.GetComponent<TransformComponent>(rampUid);
            xformSys.AnchorEntity((rampUid, rampXform));
            var hg = entMan.AddComponent<ZLevelHighGroundComponent>(rampUid);
            hg.HeightCurve = [0f, 0.5f, 1f];
            hg.Stick = true;

            // Walk to the top edge of the ramp (LocalY offset = +0.5 -> Height = 1.0 -> transitions up to Deck 0!)
            xformSys.SetCoordinates(moverUid, new EntityCoordinates(gridNeg1Uid, new Vector2(3.5f, 2.99f)));
            zPhysSys.SetLocalZ(moverUid, 1.0f);
        });

        await Pair.RunTicksSync(5);

        await server.WaitAssertion(() =>
        {
            var xform = entMan.GetComponent<TransformComponent>(moverUid);
            Assert.That(xform.GridUid, Is.EqualTo(grid0Uid), "Entity ascending sticky ramp should transition back to Deck 0.");
        });
    }
}
