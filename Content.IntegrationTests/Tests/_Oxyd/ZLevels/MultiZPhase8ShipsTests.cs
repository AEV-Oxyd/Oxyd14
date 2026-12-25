#nullable enable
using System.Linq;
using System.Numerics;
using Content.IntegrationTests.Fixtures;
using Content.Server._Oxyd.ZLevels.Pvs;
using Content.Server._Oxyd.ZLevels.Ships;
using Content.Server._Oxyd.ZLevels.Systems;
using Content.Shared._Oxyd.ZLevels.Combat;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Ships;
using Content.Shared.Maps;
using Content.Shared.Shuttles.Components;
using Robust.Server.Player;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;

namespace Content.IntegrationTests.Tests._Oxyd.ZLevels;

[TestFixture]
public sealed partial class MultiZPhase8ShipsTests : GameTest
{
    public override PoolSettings PoolSettings => new()
    {
        Connected = true,
        Dirty = true,
    };

    [Test]
    public async Task TestThreeDeckSpinningShipAlignmentAndAsteroidCollision()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var xformSys = server.System<SharedTransformSystem>();
        var physSys = server.System<SharedPhysicsSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var shipPhys = server.System<MultiZShipPhysicsController>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        EntityUid assemblyUid = default;
        EntityUid deckNeg1Uid = default;
        EntityUid deck0Uid = default;
        EntityUid deck1Uid = default;
        EntityUid crewDeck0 = default;
        EntityUid crewDeckNeg1 = default;
        Vector2 crewDeck0StartLocal = default;
        Vector2 crewDeckNeg1StartLocal = default;

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;
            var net = zLevels.CreateZNetwork();
            var mapNeg1 = zLevels.EnsureMapAtDepth(net.Owner, -1, "Ship Deck -1");
            var map0 = zLevels.EnsureMapAtDepth(net.Owner, 0, "Ship Deck 0");
            var map1 = zLevels.EnsureMapAtDepth(net.Owner, 1, "Ship Deck +1");

            var gNeg1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(mapNeg1.Owner).MapId);
            var g0 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map0.Owner).MapId);
            var g1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map1.Owner).MapId);
            deckNeg1Uid = gNeg1.Owner;
            deck0Uid = g0.Owner;
            deck1Uid = g1.Owner;

            // Intentionally ASYMMETRIC deck footprints so each deck has a distinct LocalCenter (c_-1 != c_0 != c_+1)!
            for (var x = 0; x < 6; x++)
                for (var y = 0; y < 6; y++)
                    mapSys.SetTile(deckNeg1Uid, gNeg1.Comp, new Vector2i(x, y), new Tile(platingId));

            for (var x = -2; x < 8; x++)
                for (var y = -1; y < 7; y++)
                    mapSys.SetTile(deck0Uid, g0.Comp, new Vector2i(x, y), new Tile(platingId));

            for (var x = 2; x < 9; x++)
                for (var y = 1; y < 5; y++)
                    mapSys.SetTile(deck1Uid, g1.Comp, new Vector2i(x, y), new Tile(platingId));

            foreach (var uid in new[] { deckNeg1Uid, deck0Uid, deck1Uid })
            {
                var body = entMan.GetComponent<PhysicsComponent>(uid);
                physSys.SetBodyType(uid, BodyType.Dynamic, body: body);
                physSys.SetFixedRotation(uid, false, body: body);
                physSys.SetLinearDamping(uid, body, 0f);
                physSys.SetAngularDamping(uid, body, 0f);
            }

            var assembly = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: true, name: "USS TriDeck");
            assemblyUid = assembly.Owner;
            zLevels.AttachDeckGrid(assemblyUid, deckNeg1Uid, -1);
            zLevels.AttachDeckGrid(assemblyUid, deck0Uid, 0, makeMaster: true);
            zLevels.AttachDeckGrid(assemblyUid, deck1Uid, 1);

            shipPhys.RecomputeCompositeMass(assemblyUid, assembly.Comp);

            var mNeg1 = entMan.GetComponent<PhysicsComponent>(deckNeg1Uid).FixturesMass;
            var m0 = entMan.GetComponent<PhysicsComponent>(deck0Uid).FixturesMass;
            var m1 = entMan.GetComponent<PhysicsComponent>(deck1Uid).FixturesMass;
            var expectedTotalMass = mNeg1 + m0 + m1;
            var sumDeckInertia =
                entMan.GetComponent<PhysicsComponent>(deckNeg1Uid).Inertia +
                entMan.GetComponent<PhysicsComponent>(deck0Uid).Inertia +
                entMan.GetComponent<PhysicsComponent>(deck1Uid).Inertia;

            Assert.Multiple(() =>
            {
                Assert.That(assembly.Comp.TotalMass, Is.EqualTo(expectedTotalMass).Within(1e-2f),
                    "Composite TotalMass must equal sum of all 3 deck masses.");
                Assert.That(assembly.Comp.TotalInertia, Is.GreaterThan(sumDeckInertia),
                    "Parallel Axis Theorem composite TotalInertia must exceed raw sum of deck inertias for asymmetric decks.");
            });

            // Spin rapidly at 3.5 rad/s while translating at (6, 3) m/s!
            shipPhys.SetShipVelocity(assemblyUid, new Vector2(6f, 3f), angularVelocity: 3.5f);
        });

        await Pair.RunTicksSync(30);

        await server.WaitAssertion(() =>
        {
            var (posNeg1, rotNeg1) = xformSys.GetWorldPositionRotation(deckNeg1Uid);
            var (pos0, rot0) = xformSys.GetWorldPositionRotation(deck0Uid);
            var (pos1, rot1) = xformSys.GetWorldPositionRotation(deck1Uid);

            Assert.Multiple(() =>
            {
                Assert.That(Vector2.Distance(pos0, posNeg1), Is.LessThan(1e-3f),
                    "Spinning 3-deck ship Deck -1 must stay aligned within 1e-3m of MasterDeck.");
                Assert.That(Vector2.Distance(pos0, pos1), Is.LessThan(1e-3f),
                    "Spinning 3-deck ship Deck +1 must stay aligned within 1e-3m of MasterDeck.");
                Assert.That(MathF.Abs((float) Angle.ShortestDistance(rot0, rotNeg1)), Is.LessThan(1e-3f),
                    "Spinning 3-deck ship Deck -1 rotation must match MasterDeck.");
                Assert.That(MathF.Abs((float) Angle.ShortestDistance(rot0, rot1)), Is.LessThan(1e-3f),
                    "Spinning 3-deck ship Deck +1 rotation must match MasterDeck.");
                Assert.That(shipPhys.GetFreeFlightCorrectionCount(assemblyUid), Is.EqualTo(0),
                    "Exact-arc chord velocity must eliminate free-flight transform correction churn.");
            });

            // Now reset pose, place massive static asteroid ONLY on Deck +1 at x = 20..30, spawn unbuckled crew on Decks 0 & -1,
            // and drive the 3-deck ship straight East (+X) at 14 m/s into the Deck +1 asteroid!
            var platingId = tileDefMan["Plating"].TileId;
            var map1Id = entMan.GetComponent<TransformComponent>(deck1Uid).MapID;
            var asteroid = mapSys.CreateGridEntity(map1Id);
            for (var x = 0; x < 10; x++)
                for (var y = -4; y < 12; y++)
                    mapSys.SetTile(asteroid.Owner, asteroid.Comp, new Vector2i(x, y), new Tile(platingId));

            xformSys.SetWorldPositionRotation(asteroid.Owner, new Vector2(20f, 0f), Angle.Zero);
            var astBody = entMan.GetComponent<PhysicsComponent>(asteroid.Owner);
            physSys.SetBodyType(asteroid.Owner, BodyType.Static, body: astBody);
            if (entMan.TryGetComponent<ShuttleComponent>(asteroid.Owner, out var astShuttle))
            {
                astShuttle.Invulnerable = true;
                astShuttle.Enabled = false;
            }

            foreach (var uid in new[] { deckNeg1Uid, deck0Uid, deck1Uid })
            {
                xformSys.SetWorldPositionRotation(uid, Vector2.Zero, Angle.Zero);
                if (entMan.TryGetComponent<ShuttleComponent>(uid, out var sh))
                    sh.Invulnerable = true;
            }

            crewDeck0StartLocal = new Vector2(3.5f, 3.5f);
            crewDeckNeg1StartLocal = new Vector2(3.5f, 3.5f);
            crewDeck0 = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(deck0Uid, crewDeck0StartLocal));
            crewDeckNeg1 = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(deckNeg1Uid, crewDeckNeg1StartLocal));

            shipPhys.SetShipVelocity(assemblyUid, new Vector2(14f, 0f), angularVelocity: 0f);
        });

        await Pair.RunTicksSync(45);

        await server.WaitAssertion(() =>
        {
            var (posNeg1, _) = xformSys.GetWorldPositionRotation(deckNeg1Uid);
            var (pos0, _) = xformSys.GetWorldPositionRotation(deck0Uid);
            var (pos1, _) = xformSys.GetWorldPositionRotation(deck1Uid);

            // Deck +1 spans local X in [2, 9], asteroid starts at world X = 20 -> max non-penetrating ship origin X is ~11.0!
            var vel0 = entMan.GetComponent<PhysicsComponent>(deck0Uid).LinearVelocity;
            var crew0Local = entMan.GetComponent<TransformComponent>(crewDeck0).LocalPosition;
            var crewNeg1Local = entMan.GetComponent<TransformComponent>(crewDeckNeg1).LocalPosition;

            Assert.Multiple(() =>
            {
                Assert.That(pos1.X, Is.LessThan(12.2f),
                    "Colliding-deck-only pose projection must NEVER shove Deck +1 into the static asteroid.");
                Assert.That(Vector2.Distance(pos0, pos1), Is.LessThan(0.05f),
                    "Deck 0 must halt in lockstep with colliding Deck +1.");
                Assert.That(Vector2.Distance(posNeg1, pos1), Is.LessThan(0.05f),
                    "Deck -1 must halt in lockstep with colliding Deck +1.");
                Assert.That(vel0.X, Is.LessThan(8f),
                    "Deck +1 asteroid collision must decelerate Deck 0 via composite impulse coupling.");
                Assert.That(Vector2.Distance(crew0Local, crewDeck0StartLocal), Is.GreaterThan(0.15f),
                    "Deck +1 collision must shove unbuckled crew standing on Deck 0.");
                Assert.That(Vector2.Distance(crewNeg1Local, crewDeckNeg1StartLocal), Is.GreaterThan(0.15f),
                    "Deck +1 collision must shove unbuckled crew standing on Deck -1.");
            });
        });
    }

    [Test]
    public async Task TestCrossZShipWeaponsElevationClampsHullImpactAndZeroPvsRadar()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var xformSys = server.System<SharedTransformSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var shipWeapons = server.System<ServerShipWeaponsSystem>();
        var shipSensors = server.System<ServerShipSensorsSystem>();
        var pvsSys = server.System<ZVisibilityPvsSystem>();
        var playerMan = server.ResolveDependency<IPlayerManager>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        EntityUid playerDeck0 = default;
        EntityUid playerDeck1 = default;
        EntityUid enemyDeckNeg1 = default;
        EntityUid enemyDeck0 = default;
        EntityUid enemyDeck1 = default;
        EntityUid consoleUid = default;
        EntityUid railgunUid = default;
        EntityUid broadsideUid = default;
        EntityUid? descendingShot = null;
        EntityUid? hullHitShot = null;
        MapId map0Id = default;
        var hullImpactBaseline = 0;

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;
            var net = zLevels.CreateZNetwork();
            var mapNeg1 = zLevels.EnsureMapAtDepth(net.Owner, -1, "Deck -1");
            var map0 = zLevels.EnsureMapAtDepth(net.Owner, 0, "Deck 0");
            var map1 = zLevels.EnsureMapAtDepth(net.Owner, 1, "Deck +1");
            map0Id = entMan.GetComponent<MapComponent>(map0.Owner).MapId;
            hullImpactBaseline = shipWeapons.HullImpactsObserved;

            // Player 3-deck ship at origin (0..6, 0..6)
            var pNeg1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(mapNeg1.Owner).MapId);
            var p0 = mapSys.CreateGridEntity(map0Id);
            var p1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map1.Owner).MapId);
            playerDeck0 = p0.Owner;
            playerDeck1 = p1.Owner;

            foreach (var g in new[] { pNeg1, p0, p1 })
            {
                for (var x = 0; x < 6; x++)
                    for (var y = 0; y < 6; y++)
                        mapSys.SetTile(g.Owner, g.Comp, new Vector2i(x, y), new Tile(platingId));
            }

            var playerShip = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: true, name: "Player Frigate");
            zLevels.AttachDeckGrid(playerShip.Owner, pNeg1.Owner, -1);
            zLevels.AttachDeckGrid(playerShip.Owner, p0.Owner, 0, makeMaster: true);
            zLevels.AttachDeckGrid(playerShip.Owner, p1.Owner, 1);

            // Enclose the Deck 0 weapons bridge room (x=0..4, y=0..4) with solid hull walls so gunner has zero LOS to open space
            for (var x = 0; x < 5; x++)
            {
                entMan.SpawnEntity("WallSolid", new EntityCoordinates(playerDeck0, new Vector2(x + 0.5f, 0.5f)));
                entMan.SpawnEntity("WallSolid", new EntityCoordinates(playerDeck0, new Vector2(x + 0.5f, 4.5f)));
            }
            for (var y = 1; y < 4; y++)
            {
                entMan.SpawnEntity("WallSolid", new EntityCoordinates(playerDeck0, new Vector2(0.5f, y + 0.5f)));
                entMan.SpawnEntity("WallSolid", new EntityCoordinates(playerDeck0, new Vector2(4.5f, y + 0.5f)));
            }

            consoleUid = entMan.SpawnEntity("ComputerShipWeaponsMultiZ", new EntityCoordinates(playerDeck0, new Vector2(2.5f, 2.5f)));
            railgunUid = entMan.SpawnEntity("ShipWeaponDorsalRailgun", new EntityCoordinates(playerDeck1, new Vector2(5.5f, 2.5f)));
            broadsideUid = entMan.SpawnEntity("ShipWeaponBroadsideAutocannon", new EntityCoordinates(playerDeck0, new Vector2(5.5f, 4.5f)));

            // Enemy 3-deck cruiser at world X = 30..42, Y = 0..8
            var eNeg1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(mapNeg1.Owner).MapId);
            var e0 = mapSys.CreateGridEntity(map0Id);
            var e1 = mapSys.CreateGridEntity(entMan.GetComponent<MapComponent>(map1.Owner).MapId);
            enemyDeckNeg1 = eNeg1.Owner;
            enemyDeck0 = e0.Owner;
            enemyDeck1 = e1.Owner;

            foreach (var g in new[] { eNeg1, e0, e1 })
            {
                for (var x = 0; x < 12; x++)
                    for (var y = 0; y < 8; y++)
                        mapSys.SetTile(g.Owner, g.Comp, new Vector2i(x, y), new Tile(platingId));

                xformSys.SetWorldPositionRotation(g.Owner, new Vector2(30f, 0f), Angle.Zero);
            }

            var enemyShip = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: true, name: "Hostile Cruiser");
            zLevels.AttachDeckGrid(enemyShip.Owner, enemyDeckNeg1, -1);
            zLevels.AttachDeckGrid(enemyShip.Owner, enemyDeck0, 0, makeMaster: true);
            zLevels.AttachDeckGrid(enemyShip.Owner, enemyDeck1, 1);

            // 1) Zero-PVS-leak sensor snapshot sees all 3 enemy decks + hull outlines without streaming enemy PVS!
            var session = Pair.Player ?? playerMan.Sessions.First();
            var gunner = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(playerDeck0, new Vector2(2.5f, 3.5f)));
            playerMan.SetAttachedEntity(session, gunner);
            pvsSys.ForceEvaluateSession(session);

            var consoleComp = entMan.GetComponent<ShipWeaponsConsoleComponent>(consoleUid);
            consoleComp.SelectedTargetDepth = -1;
            var radarState = shipSensors.BuildRadarState(consoleUid, consoleComp);

            var enemyContacts = radarState.Contacts.Where(c => !c.IsSelf).ToList();
            Assert.Multiple(() =>
            {
                Assert.That(pvsSys.GetActiveApertureEyeCount(session), Is.EqualTo(0),
                    "Indoor gunner on sealed Deck 0 must have 0 lower/enemy PVS aperture eyes.");
                Assert.That(radarState.TargetDepth, Is.EqualTo(-1),
                    "Radar state must reflect console's selected TargetDepth.");
                Assert.That(radarState.Decks.Count, Is.EqualTo(3),
                    "Radar state must enumerate all 3 Z-levels (-1, 0, +1).");
                Assert.That(enemyContacts.Count, Is.EqualTo(3),
                    "Zero-PVS-leak radar must report all 3 decks of the enemy multi-Z cruiser.");
                Assert.That(enemyContacts.All(c => c.HullSegments.Length >= 8), Is.True,
                    "Every enemy deck radar contact must include cached simplified perimeter HullSegments.");
                Assert.That(radarState.Weapons.Count, Is.EqualTo(2),
                    "Radar state must list ship weapon batteries mounted across all decks of the player ship.");
            });

            // 2) Elevation/depression clamp: firing Dorsal Railgun (Z+1, min -25 deg) at Z-1 only 3m away (~-59 deg) MUST be rejected!
            var rejectedTooSteep = shipWeapons.TryFireShipWeapon(
                railgunUid,
                new Vector2(8.5f, 2.5f),
                targetDepth: -1,
                gunner,
                out _);
            Assert.That(rejectedTooSteep, Is.False,
                "ShipWeaponMount must reject close-range cross-Z shots exceeding depression angle clamp.");

            // 3) Clear cross-Z shot: Dorsal Railgun at (5.5, 2.5, Z=1.55) aiming at open space + enemy Deck 0 at (26.0, 2.5, Z=0.50)
            // Z crosses 1.00 around X = 16.2m (open space between ships!), descending smoothly onto Deck 0!
            var acceptedClear = shipWeapons.TryFireShipWeapon(
                railgunUid,
                new Vector2(26.0f, 2.5f),
                targetDepth: 0,
                gunner,
                out descendingShot);
            Assert.That(acceptedClear && descendingShot != null, Is.True,
                "Dorsal Railgun must accept cross-Z shot within depression limits.");

            // Reset cooldown and fire a plunging shot whose Z=1.00 boundary crossing lands RIGHT OVER enemy Deck +1 solid roof (X=34, Y=2.5)!
            // Origin X=5.5, Z=1.55; target X=60.0, Z=0.50 -> Z=1.00 crosses at X = 5.5 + (0.55/1.05)*54.5 = 34.0m (solid enemy Deck +1 roof!)
            entMan.GetComponent<ShipWeaponMountComponent>(railgunUid).NextFireTime = TimeSpan.Zero;
            var acceptedRoofHit = shipWeapons.TryFireShipWeapon(
                railgunUid,
                new Vector2(60.0f, 2.5f),
                targetDepth: 0,
                gunner,
                out hullHitShot);
            Assert.That(acceptedRoofHit && hullHitShot != null, Is.True,
                "Dorsal Railgun must accept long-range plunging shot aimed over enemy upper deck.");
        });

        // After 10 ticks (~18m at 55 m/s), descendingShot (X≈23.5m, Z≈0.63) has crossed Z=1.00 in open space onto Deck 0!
        await Pair.RunTicksSync(10);

        await server.WaitAssertion(() =>
        {
            Assert.That(descendingShot != null && entMan.EntityExists(descendingShot.Value) &&
                        entMan.GetComponent<TransformComponent>(descendingShot.Value).MapID == map0Id, Is.True,
                "Cross-Z ship railgun projectile descending through open space must transition onto Deck 0.");
        });

        // After 15 more ticks (~45m total), hullHitShot crosses Z=1.00 directly over enemy Deck +1 solid roof at X=34m!
        await Pair.RunTicksSync(15);

        await server.WaitAssertion(() =>
        {
            Assert.That(shipWeapons.HullImpactsObserved, Is.GreaterThan(hullImpactBaseline),
                "Plunging ship projectile crossing Z=1.00 over solid enemy Deck +1 hull must stop and raise ZDeckHullImpactEvent.");
        });
    }
}
