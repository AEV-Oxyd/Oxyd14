#nullable enable
using System.Collections.Generic;
using System.Numerics;
using Content.IntegrationTests.Fixtures;
using Content.Server._Oxyd.Guns;
using Content.Server._Oxyd.ZLevels.Systems;
using Content.Server.Atmos.EntitySystems;
using Content.Shared._Oxyd.Damage;
using Content.Shared._Oxyd.LagCompensation;
using Content.Shared._Oxyd.Limbs;
using Content.Shared._Oxyd.OxydGunSystem;
using Content.Shared._Oxyd.ZLevels.Combat;
using Content.Shared._Oxyd.ZLevels.Ladders;
using Content.Shared.Atmos;
using Content.Shared.Interaction;
using Content.Shared.Standing;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._Oxyd.ZLevels;

[TestFixture]
public sealed partial class MultiZPhase6BallisticsTests : GameTest
{
    public override PoolSettings PoolSettings => new()
    {
        Dirty = true,
    };

    private static EntityUid SpawnLoadedTestGun(
        IEntityManager entMan,
        ServerOxydGunSystem gunSys,
        EntityCoordinates coords,
        int bullets = 12)
    {
        var gunUid = entMan.SpawnEntity("WeaponOxydRifle", coords);
        var gunComp = entMan.GetComponent<OxydGunComponent>(gunUid);
        gunComp.safety = false;
        gunComp.selectedFiremodePrototype.baseInaccuracy = Angle.Zero;
        gunComp.selectedFiremodePrototype.addedInaccuracyMaximum = Angle.Zero;
        var magUid = entMan.SpawnEntity("MagazineOxyd", coords);
        var loadEv = new GunTryLoadAmmoEvent(magUid, pred: false);
        entMan.EventBus.RaiseLocalEvent(gunUid, ref loadEv);
        return gunUid;
    }

    private static float GetPiercingDamage(OxydDamageableComponent dmg, OxydLimb? limb = null)
    {
        if (limb is { } specific)
        {
            return dmg.Limbs.TryGetValue(specific, out var state) &&
                   state.Damage.TryGetValue(OxydDamageType.Piercing, out var val)
                ? val
                : 0f;
        }

        var total = 0f;
        foreach (var state in dmg.Limbs.Values)
        {
            if (state.Damage.TryGetValue(OxydDamageType.Piercing, out var val))
                total += val;
        }
        return total;
    }

    private static GasMixture BreathableAir()
    {
        var mix = new GasMixture(Atmospherics.CellVolume) { Temperature = Atmospherics.T20C };
        mix.AdjustMoles(Gas.Nitrogen, Atmospherics.MolesCellStandard * 0.79f);
        mix.AdjustMoles(Gas.Oxygen, Atmospherics.MolesCellStandard * 0.21f);
        return mix;
    }

    [Test]
    public async Task TestAutomaticDynamicAimZProneShiftAndFlippedTableCover()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var atmos = server.System<AtmosphereSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var zBallistic = server.System<SharedZBallisticSystem>();
        var gunSys = server.System<ServerOxydGunSystem>();
        var standingSys = server.System<StandingStateSystem>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        MapId map0Id = default;
        EntityUid grid0Uid = default;
        EntityUid shooter = default;
        EntityUid gunUid = default;
        EntityUid proneVictim = default;
        EntityUid standingBehind = default;
        EntityUid enemyBehindCover = default;

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;
            var net = zLevels.CreateZNetwork();
            var map0 = zLevels.EnsureMapAtDepth(net.Owner, 0, "Combat Deck 0");
            atmos.SetMapAtmosphere(map0.Owner, false, BreathableAir());
            map0Id = entMan.GetComponent<MapComponent>(map0.Owner).MapId;

            var grid0 = mapSys.CreateGridEntity(map0Id);
            grid0Uid = grid0.Owner;

            for (var x = 0; x < 24; x++)
            {
                for (var y = 0; y < 16; y++)
                {
                    mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(x, y), new Tile(platingId));
                }
            }

            shooter = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(grid0Uid, new Vector2(2.5f, 4.5f)));
            gunUid = SpawnLoadedTestGun(entMan, gunSys, new EntityCoordinates(grid0Uid, new Vector2(2.5f, 4.5f)));

            // 1) Verify UI-free automatic dynamic Z-level choosing on EMPTY tiles
            var muzzlePos = new MapCoordinates(new Vector2(3.0f, 4.5f), map0Id);
            var emptyClick = new MapCoordinates(new Vector2(11.0f, 4.5f), map0Id);

            zBallistic.ResolveDynamicAimZ(shooter, muzzlePos, emptyClick, OxydLimb.Chest, null,
                out var chestOriginZ, out var chestTargetZ, out var chestSlope, out _);
            zBallistic.ResolveDynamicAimZ(shooter, muzzlePos, emptyClick, OxydLimb.Head, null,
                out _, out var headTargetZ, out var headSlope, out _);
            zBallistic.ResolveDynamicAimZ(shooter, muzzlePos, emptyClick, OxydLimb.LeftLeg, null,
                out _, out var legTargetZ, out var legSlope, out _);

            Assert.Multiple(() =>
            {
                Assert.That(chestOriginZ, Is.EqualTo(0.52f).Within(0.01f));
                Assert.That(chestTargetZ, Is.EqualTo(0.52f).Within(0.01f));
                Assert.That(chestSlope, Is.EqualTo(0f).Within(0.0001f),
                    "Shooting an empty tile with Chest selected from standing must be dead-level (ZDelta = 0).");
                Assert.That(headTargetZ, Is.EqualTo(0.68f).Within(0.01f));
                Assert.That(headSlope, Is.GreaterThan(0.01f),
                    "Shooting an empty tile with Head selected must have positive ZDeltaPerMeter.");
                Assert.That(legTargetZ, Is.EqualTo(0.18f).Within(0.01f));
                Assert.That(legSlope, Is.LessThan(-0.01f),
                    "Shooting an empty tile with Legs selected must have negative ZDeltaPerMeter.");
            });

            // 2) Spawn a prone target at (7.5, 4.5) and a standing target behind them at (12.5, 4.5)
            proneVictim = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(grid0Uid, new Vector2(7.5f, 4.5f)));
            standingBehind = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(grid0Uid, new Vector2(12.5f, 4.5f)));
            Assert.That(standingSys.Down(proneVictim, playSound: false, force: true), Is.True);

            // Verify prone target Z-body is shifted completely to [0.00, 0.22]
            Assert.That(zBallistic.TryGetWorldZBounds(proneVictim, out var pMin, out var pMax, out var isProne), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(isProne, Is.True);
                Assert.That(pMin, Is.EqualTo(0.00f).Within(0.01f));
                Assert.That(pMax, Is.EqualTo(0.22f).Within(0.01f));
            });

            // 3) Clicking BEHIND the prone tile at (12.5, 4.5) with Chest selected -> stays at 0.52 > 0.22,
            // flies cleanly OVER proneVictim and hits standingBehind!
            var gunComp = entMan.GetComponent<OxydGunComponent>(gunUid);
            var overShot = gunSys.TryFireGunAt(
                (gunUid, gunComp),
                shooter,
                new MapCoordinates(new Vector2(12.5f, 4.5f), map0Id),
                new MapCoordinates(new Vector2(3.1f, 4.5f), map0Id),
                1,
                targetLimb: OxydLimb.Chest);
            Assert.That(overShot, Is.Not.Null.And.Count.EqualTo(1));
        });

        await Pair.RunTicksSync(30);

        await server.WaitAssertion(() =>
        {
            var proneDmg = entMan.GetComponent<OxydDamageableComponent>(proneVictim);
            var standingDmg = entMan.GetComponent<OxydDamageableComponent>(standingBehind);

            Assert.Multiple(() =>
            {
                Assert.That(GetPiercingDamage(proneDmg), Is.EqualTo(0f),
                    "Clicking behind a prone target's tile with Chest selected must fly OVER the prone target (0 bullet damage).");
                Assert.That(GetPiercingDamage(standingDmg), Is.GreaterThan(0f),
                    "Bullet passing over the prone target must still hit the standing target behind them.");
            });

            // 4) Now click directly on the prone-only tile (7.5, 4.5) with HEAD selected ->
            // automatic ground-level snap (0.12) hits proneVictim AND damages HEAD directly (not Legs)!
            var gunComp = entMan.GetComponent<OxydGunComponent>(gunUid);
            var proneShot = gunSys.TryFireGunAt(
                (gunUid, gunComp),
                shooter,
                new MapCoordinates(new Vector2(7.5f, 4.5f), map0Id),
                new MapCoordinates(new Vector2(3.1f, 4.5f), map0Id),
                1,
                targetLimb: OxydLimb.Head);
            Assert.That(proneShot, Is.Not.Null.And.Count.EqualTo(1));
            Assert.That(proneShot![0].Comp.ZDeltaPerMeter, Is.LessThan(-0.05f),
                "Clicking a prone-only tile must automatically angle downward toward ground level (0.12).");
        });

        await Pair.RunTicksSync(25);

        await server.WaitAssertion(() =>
        {
            var proneDmg = entMan.GetComponent<OxydDamageableComponent>(proneVictim);
            var headDmg = GetPiercingDamage(proneDmg, OxydLimb.Head);
            var legDmg = GetPiercingDamage(proneDmg, OxydLimb.LeftLeg) + GetPiercingDamage(proneDmg, OxydLimb.RightLeg);

            Assert.Multiple(() =>
            {
                Assert.That(GetPiercingDamage(proneDmg), Is.GreaterThan(0f),
                    "Automatic ground-level aim on a prone-only tile must hit the lying-down target.");
                Assert.That(headDmg, Is.GreaterThan(0f),
                    "Hitting a prone target with Head selected must damage Head directly, not remap to Legs.");
                Assert.That(legDmg, Is.EqualTo(0f));
            });

            // 5) Flipped table cover test on lane y = 10.5:
            // Shooter at (2.5, 10.5), own TableFlipped at (3.5, 10.5), enemy TableFlipped at (8.5, 10.5), standing enemy at (9.5, 10.5)
            entMan.SpawnEntity("TableFlipped", new EntityCoordinates(grid0Uid, new Vector2(3.5f, 10.5f)));
            entMan.SpawnEntity("TableFlipped", new EntityCoordinates(grid0Uid, new Vector2(8.5f, 10.5f)));
            enemyBehindCover = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(grid0Uid, new Vector2(9.5f, 10.5f)));

            // Low-Z Legs shot toward enemyBehindCover must be BLOCKED by flipped table ([0.00, 0.46])!
            var gunComp = entMan.GetComponent<OxydGunComponent>(gunUid);
            var lowShot = gunSys.TryFireGunAt(
                (gunUid, gunComp),
                shooter,
                new MapCoordinates(new Vector2(9.5f, 10.5f), map0Id),
                new MapCoordinates(new Vector2(2.8f, 10.5f), map0Id),
                1,
                targetLimb: OxydLimb.LeftLeg);
            Assert.That(lowShot, Is.Not.Null.And.Count.EqualTo(1));
        });

        await Pair.RunTicksSync(30);

        await server.WaitAssertion(() =>
        {
            var enemyDmg = entMan.GetComponent<OxydDamageableComponent>(enemyBehindCover);
            Assert.That(GetPiercingDamage(enemyDmg), Is.EqualTo(0f),
                "Low-Z leg shot must be blocked by flipped table cover ([0.00, 0.46]).");

            // Standing Chest shot (0.52) clears BOTH own flipped table AND enemy's flipped table -> hits enemy!
            var gunComp = entMan.GetComponent<OxydGunComponent>(gunUid);
            var highShot = gunSys.TryFireGunAt(
                (gunUid, gunComp),
                shooter,
                new MapCoordinates(new Vector2(9.5f, 10.5f), map0Id),
                new MapCoordinates(new Vector2(2.8f, 10.5f), map0Id),
                1,
                targetLimb: OxydLimb.Chest);
            Assert.That(highShot, Is.Not.Null.And.Count.EqualTo(1));
        });

        await Pair.RunTicksSync(30);

        await server.WaitAssertion(() =>
        {
            var enemyDmg = entMan.GetComponent<OxydDamageableComponent>(enemyBehindCover);
            Assert.That(GetPiercingDamage(enemyDmg), Is.GreaterThan(0f),
                "Standing Chest shot (Z=0.52) must cleanly clear flipped tables (ZMax=0.46) and hit standing enemy.");
        });
    }

    [Test]
    public async Task TestCrossZBalconyBallisticsSolidHullStopAndLagComp()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var atmos = server.System<AtmosphereSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var gunSys = server.System<ServerOxydGunSystem>();
        var projSys = server.System<ServerOxydProjectileSystem>();
        var timing = server.ResolveDependency<IGameTiming>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        MapId map0Id = default;
        MapId map1Id = default;
        EntityUid grid0Uid = default;
        EntityUid grid1Uid = default;
        EntityUid shooter = default;
        EntityUid gunUid = default;
        EntityUid lowerTargetOpen = default;
        EntityUid lowerTargetSolid = default;

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;
            var openSpaceId = tileDefMan["OpenSpace"].TileId;

            var net = zLevels.CreateZNetwork();
            var map0 = zLevels.EnsureMapAtDepth(net.Owner, 0, "Deck 0");
            var map1 = zLevels.EnsureMapAtDepth(net.Owner, 1, "Deck +1");
            atmos.SetMapAtmosphere(map0.Owner, false, BreathableAir());
            atmos.SetMapAtmosphere(map1.Owner, false, BreathableAir());
            map0Id = entMan.GetComponent<MapComponent>(map0.Owner).MapId;
            map1Id = entMan.GetComponent<MapComponent>(map1.Owner).MapId;

            var grid0 = mapSys.CreateGridEntity(map0Id);
            var grid1 = mapSys.CreateGridEntity(map1Id);
            grid0Uid = grid0.Owner;
            grid1Uid = grid1.Owner;

            for (var x = 0; x < 14; x++)
            {
                for (var y = 0; y < 12; y++)
                {
                    mapSys.SetTile(grid0Uid, grid0.Comp, new Vector2i(x, y), new Tile(platingId));

                    // Lane y = 4 has an OPEN balcony cutout across x = [4..8] on Deck +1;
                    // Lane y = 9 has SOLID plating all the way across on Deck +1!
                    var isBalconyOpen = y == 4 && x >= 4 && x <= 8;
                    mapSys.SetTile(grid1Uid, grid1.Comp, new Vector2i(x, y),
                        new Tile(isBalconyOpen ? openSpaceId : platingId));
                }
            }

            var assembly = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: false, name: "BalconyArena");
            zLevels.AttachDeckGrid(assembly.Owner, grid0Uid, 0, makeMaster: true);
            zLevels.AttachDeckGrid(assembly.Owner, grid1Uid, 1);

            shooter = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(grid1Uid, new Vector2(2.5f, 4.5f)));
            gunUid = SpawnLoadedTestGun(entMan, gunSys, new EntityCoordinates(grid1Uid, new Vector2(2.5f, 4.5f)));

            lowerTargetOpen = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(grid0Uid, new Vector2(8.5f, 4.5f)));
            entMan.EnsureComponent<OxydLagCompensatedComponent>(lowerTargetOpen);

            lowerTargetSolid = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(grid0Uid, new Vector2(8.5f, 9.5f)));
            entMan.EnsureComponent<OxydLagCompensatedComponent>(lowerTargetSolid);
        });

        // Allow lag-comp history snapshots to record on Deck 0
        await Pair.RunTicksSync(6);

        await server.WaitAssertion(() =>
        {
            var gunComp = entMan.GetComponent<OxydGunComponent>(gunUid);

            // 1) Cross-Z balcony shot: Deck +1 (2.8, 4.5) -> Deck 0 (8.5, 4.5) across open balcony x=[4..8]
            var openShot = gunSys.TryFireGunAt(
                (gunUid, gunComp),
                shooter,
                new MapCoordinates(new Vector2(8.5f, 4.5f), map0Id),
                new MapCoordinates(new Vector2(2.8f, 4.5f), map1Id),
                1,
                targetLimb: OxydLimb.Chest);
            Assert.That(openShot, Is.Not.Null.And.Count.EqualTo(1));
            Assert.That(openShot![0].Comp.ZDeltaPerMeter, Is.LessThan(-0.10f),
                "Firing from Deck +1 to Deck 0 must produce a negative ZDeltaPerMeter.");

            // 2) Cross-Z shot across SOLID floor lane y = 9: Deck +1 (2.8, 9.5) -> Deck 0 (8.5, 9.5)
            // Must STOP on Deck +1's solid hull floor plating (penetration deferred)!
            var solidShot = gunSys.TryFireGunAt(
                (gunUid, gunComp),
                shooter,
                new MapCoordinates(new Vector2(8.5f, 9.5f), map0Id),
                new MapCoordinates(new Vector2(2.8f, 9.5f), map1Id),
                1,
                targetLimb: OxydLimb.Chest);
            Assert.That(solidShot, Is.Not.Null.And.Count.EqualTo(1));
        });

        await Pair.RunTicksSync(35);

        await server.WaitAssertion(() =>
        {
            var openDmg = entMan.GetComponent<OxydDamageableComponent>(lowerTargetOpen);
            var solidDmg = entMan.GetComponent<OxydDamageableComponent>(lowerTargetSolid);

            Assert.Multiple(() =>
            {
                Assert.That(GetPiercingDamage(openDmg), Is.GreaterThan(0f),
                    "Cross-Z shot fired from Deck +1 across an open balcony must descend onto Deck 0 and hit lowerTargetOpen.");
                Assert.That(GetPiercingDamage(solidDmg), Is.EqualTo(0f),
                    "Cross-Z shot intersecting solid floor plating must stop on the first solid hull (0 bullet damage to Deck 0 target).");
            });

            // 3) Cross-Z lag-comp claim validation: valid cross-map hit claim (Deck +1 -> Deck 0 across open balcony)
            var gunComp = entMan.GetComponent<OxydGunComponent>(gunUid);
            var claimShot = gunSys.TryFireGunAt(
                (gunUid, gunComp),
                shooter,
                new MapCoordinates(new Vector2(8.5f, 4.5f), map0Id),
                new MapCoordinates(new Vector2(2.8f, 4.5f), map1Id),
                1,
                baseProjectileId: 42,
                targetLimb: OxydLimb.Chest);
            Assert.That(claimShot, Is.Not.Null.And.Count.EqualTo(1));
            var bullet = claimShot![0];
            var claimComp = entMan.EnsureComponent<ServerOxydProjectileClaimComponent>(bullet.Owner);
            claimComp.Shooter = shooter;
            claimComp.ClientProjectileId = 42;
            claimComp.FiredServerTick = new GameTick(timing.CurTick.Value - 10);
            claimComp.SpawnPosition = bullet.Comp.initialPosition;

            // Validate cross-map hit claim on lowerTargetOpen (Deck 0) from Deck +1 spawn!
            var accepted = projSys.TryValidateAndApplyHitClaim(
                shooter,
                bullet,
                42,
                lowerTargetOpen,
                new MapCoordinates(new Vector2(8.5f, 4.5f), map0Id),
                timing.CurTick);

            Assert.That(accepted, Is.True,
                "Lag-comp hit validation must accept valid cross-Z (Map +1 -> Map 0) hit claims through open floor cutouts.");
        });
    }

    [Test]
    public async Task TestLadderHighAngle3x3BallisticsAndClickThroughClimb()
    {
        var server = Pair.Server;
        var entMan = server.EntMan;
        var mapSys = server.System<SharedMapSystem>();
        var xformSys = server.System<SharedTransformSystem>();
        var atmos = server.System<AtmosphereSystem>();
        var zLevels = server.System<ServerZLevelsSystem>();
        var ladderSys = server.System<SharedZLadderSystem>();
        var interactionSys = server.System<SharedInteractionSystem>();
        var gunSys = server.System<ServerOxydGunSystem>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        EntityUid map0Uid = default;
        EntityUid map1Uid = default;
        MapId map0Id = default;
        MapId map1Id = default;
        EntityUid grid0Uid = default;
        EntityUid grid1Uid = default;
        EntityUid ladder0 = default;
        EntityUid ladder1 = default;
        EntityUid shooter = default;
        EntityUid gunUid = default;
        EntityUid upperTargetInside = default;
        EntityUid upperTargetOutside = default;
        EntityUid lowerTargetInside = default;
        EntityUid lowerTargetOutside = default;

        await server.WaitAssertion(() =>
        {
            var platingId = tileDefMan["Plating"].TileId;

            var net = zLevels.CreateZNetwork();
            var map0 = zLevels.EnsureMapAtDepth(net.Owner, 0, "Ladder Deck 0");
            var map1 = zLevels.EnsureMapAtDepth(net.Owner, 1, "Ladder Deck +1");
            var map2 = zLevels.EnsureMapAtDepth(net.Owner, 2, "Ladder Deck +2 Roof");
            atmos.SetMapAtmosphere(map0.Owner, false, BreathableAir());
            atmos.SetMapAtmosphere(map1.Owner, false, BreathableAir());
            atmos.SetMapAtmosphere(map2.Owner, false, BreathableAir());

            map0Uid = map0.Owner;
            map1Uid = map1.Owner;
            map0Id = entMan.GetComponent<MapComponent>(map0Uid).MapId;
            map1Id = entMan.GetComponent<MapComponent>(map1Uid).MapId;
            var map2Id = entMan.GetComponent<MapComponent>(map2.Owner).MapId;

            var g0 = mapSys.CreateGridEntity(map0Id);
            var g1 = mapSys.CreateGridEntity(map1Id);
            var g2 = mapSys.CreateGridEntity(map2Id);
            grid0Uid = g0.Owner;
            grid1Uid = g1.Owner;

            foreach (var g in new[] { g0, g1, g2 })
            {
                for (var x = 0; x < 14; x++)
                    for (var y = 0; y < 14; y++)
                        mapSys.SetTile(g.Owner, g.Comp, new Vector2i(x, y), new Tile(platingId));
            }

            var asm = zLevels.CreateMultiZGridAssembly(net.Owner, isShip: false, name: "LadderCombatArena");
            zLevels.AttachDeckGrid(asm.Owner, grid0Uid, 0, makeMaster: true);
            zLevels.AttachDeckGrid(asm.Owner, grid1Uid, 1);
            zLevels.AttachDeckGrid(asm.Owner, g2.Owner, 2);

            ladder0 = entMan.SpawnEntity("ZLadder", new EntityCoordinates(grid0Uid, new Vector2(5.5f, 5.5f)));
            ladder1 = entMan.SpawnEntity("ZLadder", new EntityCoordinates(grid1Uid, new Vector2(5.5f, 5.5f)));

            shooter = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(grid0Uid, new Vector2(5.5f, 5.5f)));
            gunUid = SpawnLoadedTestGun(entMan, gunSys, new EntityCoordinates(grid0Uid, new Vector2(5.5f, 5.5f)));

            // Upper deck targets: one INSIDE 3x3 (1 tile east at 6.5, 5.5), one OUTSIDE 3x3 (2.5 tiles south at 5.5, 8.0)
            upperTargetInside = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(grid1Uid, new Vector2(6.5f, 5.5f)));
            upperTargetOutside = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(grid1Uid, new Vector2(5.5f, 8.0f)));

            // Lower deck targets for downward shots from Deck +1
            lowerTargetInside = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(grid0Uid, new Vector2(6.5f, 5.5f)));
            lowerTargetOutside = entMan.SpawnEntity("MobHumanOxyd", new EntityCoordinates(grid0Uid, new Vector2(5.5f, 8.0f)));

            // 1) Fire UP through ladder at target INSIDE 3x3 and target OUTSIDE 3x3
            var gunComp = entMan.GetComponent<OxydGunComponent>(gunUid);
            var handheldComp = entMan.GetComponent<OxydHandheldGunComponent>(gunUid);

            var upInsideTarget = new MapCoordinates(new Vector2(6.5f, 5.5f), map1Id);
            var upInsideOrigin = gunSys.resolveFiringPosition((gunUid, handheldComp), upInsideTarget, shooter);
            Assert.That(upInsideOrigin.MapId, Is.EqualTo(map1Id));

            var upInsideShot = gunSys.TryFireGunAt((gunUid, gunComp), shooter, upInsideTarget, upInsideOrigin, 1, targetLimb: OxydLimb.Chest);
            Assert.That(upInsideShot, Is.Not.Null.And.Count.EqualTo(1));
            Assert.That(upInsideShot![0].Comp.ZDeltaPerMeter, Is.GreaterThanOrEqualTo(SharedZBallisticSystem.LadderMinUpZSlope - 0.001f),
                "Shooting UP through a ladder must impart a high positive Z-slope.");

            var upOutsideTarget = new MapCoordinates(new Vector2(5.5f, 8.0f), map1Id);
            var upOutsideOrigin = gunSys.resolveFiringPosition((gunUid, handheldComp), upOutsideTarget, shooter);
            var upOutsideShot = gunSys.TryFireGunAt((gunUid, gunComp), shooter, upOutsideTarget, upOutsideOrigin, 1, targetLimb: OxydLimb.Chest);
            Assert.That(upOutsideShot, Is.Not.Null.And.Count.EqualTo(1));
            Assert.That(upOutsideShot![0].Comp.ZDeltaPerMeter, Is.GreaterThanOrEqualTo(SharedZBallisticSystem.LadderMinUpZSlope - 0.001f),
                "Shooting UP outside the 3x3 must still keep the steep upward angle and hit the ceiling/roof.");
        });

        await Pair.RunTicksSync(25);

        await server.WaitAssertion(() =>
        {
            Assert.Multiple(() =>
            {
                Assert.That(GetPiercingDamage(entMan.GetComponent<OxydDamageableComponent>(upperTargetInside)), Is.GreaterThan(0f),
                    "Shooting UP through a ladder must hit a target inside the 3x3 ring.");
                Assert.That(GetPiercingDamage(entMan.GetComponent<OxydDamageableComponent>(upperTargetOutside)), Is.EqualTo(0f),
                    "Shooting UP through a ladder must NOT hit a target outside the 3x3 ring (steep angle hits roof/flies over).");
            });

            // 2) Verify cross-Z paired ladder resolution & climbing UP by clicking the paired upper ladder!
            Assert.That(ladderSys.TryResolvePairedLadderForUser(shooter, ladder1, out var resolvedLocalUp, out var localUpCoords, out var dirUp), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(resolvedLocalUp.Owner, Is.EqualTo(ladder0));
                Assert.That(dirUp, Is.EqualTo(1));
            });

            interactionSys.UserInteraction(shooter, localUpCoords, resolvedLocalUp.Owner);
            Assert.That(entMan.GetComponent<TransformComponent>(shooter).MapUid, Is.EqualTo(map1Uid),
                "Clicking the ladder through the overlay must climb UP to Deck +1.");

            // Move shooter slightly onto Deck +1 ladder and shoot DOWN at lower targets!
            xformSys.SetCoordinates(shooter, new EntityCoordinates(grid1Uid, new Vector2(5.5f, 5.5f)));
            var gunComp = entMan.GetComponent<OxydGunComponent>(gunUid);
            var handheldComp = entMan.GetComponent<OxydHandheldGunComponent>(gunUid);

            var downInsideTarget = new MapCoordinates(new Vector2(6.5f, 5.5f), map0Id);
            var downInsideOrigin = gunSys.resolveFiringPosition((gunUid, handheldComp), downInsideTarget, shooter);
            Assert.That(downInsideOrigin.MapId, Is.EqualTo(map0Id));
            var downInsideShot = gunSys.TryFireGunAt((gunUid, gunComp), shooter, downInsideTarget, downInsideOrigin, 1, targetLimb: OxydLimb.Chest);
            Assert.That(downInsideShot, Is.Not.Null.And.Count.EqualTo(1));
            Assert.That(downInsideShot![0].Comp.ZDeltaPerMeter, Is.LessThanOrEqualTo(-SharedZBallisticSystem.LadderMinDownZSlope + 0.001f),
                "Shooting DOWN through a ladder must impart a steep negative Z-slope.");

            var downOutsideTarget = new MapCoordinates(new Vector2(5.5f, 8.0f), map0Id);
            var downOutsideOrigin = gunSys.resolveFiringPosition((gunUid, handheldComp), downOutsideTarget, shooter);
            var downOutsideShot = gunSys.TryFireGunAt((gunUid, gunComp), shooter, downOutsideTarget, downOutsideOrigin, 1, targetLimb: OxydLimb.Chest);
            Assert.That(downOutsideShot, Is.Not.Null.And.Count.EqualTo(1));
            Assert.That(downOutsideShot![0].Comp.ZDeltaPerMeter, Is.LessThanOrEqualTo(-SharedZBallisticSystem.LadderMinDownZSlope + 0.001f),
                "Shooting DOWN outside the 3x3 must hit the floor outside the 3x3.");
        });

        await Pair.RunTicksSync(25);

        await server.WaitAssertion(() =>
        {
            Assert.Multiple(() =>
            {
                Assert.That(GetPiercingDamage(entMan.GetComponent<OxydDamageableComponent>(lowerTargetInside)), Is.GreaterThan(0f),
                    "Shooting DOWN through a ladder must hit a target inside the 3x3 ring.");
                Assert.That(GetPiercingDamage(entMan.GetComponent<OxydDamageableComponent>(lowerTargetOutside)), Is.EqualTo(0f),
                    "Shooting DOWN through a ladder must stop on the floor outside the 3x3 ring (0 damage to target outside).");
            });

            // 3) Verify clicking the paired lower ladder climbs DOWN back to Deck 0!
            Assert.That(ladderSys.TryResolvePairedLadderForUser(shooter, ladder0, out var resolvedLocalDown, out var localDownCoords, out var dirDown), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(resolvedLocalDown.Owner, Is.EqualTo(ladder1));
                Assert.That(dirDown, Is.EqualTo(-1));
            });

            interactionSys.UserInteraction(shooter, localDownCoords, resolvedLocalDown.Owner);
            Assert.That(entMan.GetComponent<TransformComponent>(shooter).MapUid, Is.EqualTo(map0Uid),
                "Clicking the ladder through the downward overlay must climb DOWN back to Deck 0.");
        });
    }
}
