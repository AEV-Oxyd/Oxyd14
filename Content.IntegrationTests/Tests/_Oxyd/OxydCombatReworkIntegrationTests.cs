#nullable enable
using System.Collections.Generic;
using System.Numerics;
using Content.IntegrationTests.Fixtures;
using Content.Server._Oxyd.Guns;
using Content.Server._Oxyd.LagCompensation;
using Content.Shared;
using Content.Shared._Oxyd.Armour;
using Content.Shared._Oxyd.Damage;
using Content.Shared._Oxyd.LagCompensation;
using Content.Shared._Oxyd.Limbs;
using Content.Shared._Oxyd.OxydGunSystem;
using Content.Shared.Damage;
using Content.Shared.Damage.Components;
using Content.Shared.Damage.Systems;
using Content.Shared.Effects;
using Content.Shared.FixedPoint;
using Content.Shared.Inventory;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Components;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._Oxyd;

public sealed class OxydCombatReworkIntegrationTests : GameTest
{
    [Test]
    public async Task OxydDamage_ArmourModels_LimbCoverage_AndMobThresholds()
    {
        var map = await Pair.CreateTestMap();
        var damageSys = Server.System<OxydDamageSystem>();
        var armourSys = Server.System<OxydArmourSystem>();
        var invSys = Server.System<InventorySystem>();

        await Server.WaitAssertion(() =>
        {
            var human = SEntMan.SpawnEntity("MobHumanOxyd", map.GridCoords);
            var vest = SEntMan.SpawnEntity("erisport_operator_armor", map.GridCoords);
            Assert.That(invSys.TryEquip(human, vest, "outerClothing", force: true), Is.True);

            var armourComp = SEntMan.GetComponent<OxydArmourComponent>(vest);
            var startHp = armourComp.Health;
            Assert.That(startHp, Is.GreaterThan(0f));

            // 1. Multi-limb bullet (SingleOnly) MUST be rejected.
            var multiRes = damageSys.ApplyDamage(
                human,
                new[] { new OxydDamage(OxydDamageType.Piercing, new[] { new OxydDamageEntry(20f, 0f) }) },
                OxydLimb.Chest | OxydLimb.Head,
                OxydMultiLimbMode.SingleOnly);
            Assert.That(multiRes.Applied, Is.False);
            Assert.That(damageSys.GetTotalDamage(human), Is.EqualTo(0f));

            // 2. SimulateDamageAfterAllArmour on Chest must NOT degrade armour HP.
            var incoming = new[] { new OxydDamage(OxydDamageType.Piercing, new[] { new OxydDamageEntry(20f, 0f) }) };
            var sim = armourSys.SimulateDamageAfterAllArmour(human, OxydLimb.Chest, incoming);
            Assert.That(armourComp.Health, Is.EqualTo(startHp));
            Assert.That(sim.TotalBlocked, Is.EqualTo(10f).Within(1e-3f)); // operator_armor Kevlar blocks 10 Piercing
            Assert.That(OxydDamageHelpers.SumAll(sim.RemainingDamages), Is.EqualTo(10f).Within(1e-3f));

            // 3. Real hit on Chest applies reduced damage (10) AND degrades Kevlar HP by (20 + 0 = 20).
            var chestHit = damageSys.ApplyDamage(human, incoming, OxydLimb.Chest, OxydMultiLimbMode.SingleOnly);
            Assert.That(chestHit.Applied, Is.True);
            Assert.That(chestHit.TotalApplied, Is.EqualTo(10f).Within(1e-3f));
            Assert.That(armourComp.Health, Is.EqualTo(startHp - 20f).Within(1e-3f));

            // 4. Hit on uncovered LeftLeg takes full 20 damage and does NOT touch vest HP.
            var hpAfterChest = armourComp.Health;
            var legHit = damageSys.ApplyDamage(human, incoming, OxydLimb.LeftLeg, OxydMultiLimbMode.SingleOnly);
            Assert.That(legHit.TotalApplied, Is.EqualTo(20f).Within(1e-3f));
            Assert.That(armourComp.Health, Is.EqualTo(hpAfterChest).Within(1e-3f));

            // 5. MobThresholds transition: Alive -> Critical (100) -> Dead (200) -> Revive via Heal.
            var mobState = SEntMan.GetComponent<MobStateComponent>(human);
            Assert.That(mobState.CurrentState, Is.EqualTo(MobState.Alive));

            damageSys.ApplyDamage(
                human,
                new[] { new OxydDamage(OxydDamageType.Blunt, new[] { new OxydDamageEntry(80f, 0f) }) },
                OxydLimb.LeftLeg,
                OxydMultiLimbMode.SingleOnly);
            Assert.That(mobState.CurrentState, Is.EqualTo(MobState.Critical));

            damageSys.ApplyDamage(
                human,
                new[] { new OxydDamage(OxydDamageType.Blunt, new[] { new OxydDamageEntry(100f, 0f) }) },
                OxydLimb.LeftLeg,
                OxydMultiLimbMode.SingleOnly);
            Assert.That(mobState.CurrentState, Is.EqualTo(MobState.Dead));

            Assert.That(damageSys.TryHealDamage(human, 150f), Is.True);
            Assert.That(mobState.CurrentState, Is.EqualTo(MobState.Alive));
        });
    }

    [Test]
    public async Task OxydArmour_MetallicPierce3xAmountOnly_AndInnateSimulation()
    {
        var map = await Pair.CreateTestMap();
        var armourSys = Server.System<OxydArmourSystem>();

        await Server.WaitAssertion(() =>
        {
            var ent = SEntMan.SpawnEntity(null, map.GridCoords);
            var comp = SEntMan.AddComponent<OxydArmourComponent>(ent);
            comp.MaxHealth = 1000f;
            comp.Health = 1000f;
            armourSys.AddRuntimeLayer(
                (ent, comp),
                OxydLimb.Chest,
                new OxydArmourRuntimeLayer
                {
                    DegradationModel = OxydArmourDegradationModel.Metallic,
                },
                new Dictionary<OxydDamageType, float>
                {
                    [OxydDamageType.Piercing] = 15f,
                });

            // Simulation includes innate armour.
            var simNonPierce = armourSys.SimulateDamageAfterAllArmour(
                ent,
                OxydLimb.Chest,
                new[] { new OxydDamage(OxydDamageType.Piercing, new[] { new OxydDamageEntry(10f, 0f) }) });
            Assert.That(simNonPierce.TotalBlocked, Is.EqualTo(10f).Within(1e-3f));
            Assert.That(comp.Health, Is.EqualTo(1000f));

            // Non-pierce metallic hit: baseDeg = 10, non-pierce mult = 0.1 -> degradation = 1.0.
            var applyNonPierce = armourSys.ApplyDamageAfterAllArmour(
                ent,
                OxydLimb.Chest,
                new[] { new OxydDamage(OxydDamageType.Piercing, new[] { new OxydDamageEntry(10f, 0f) }) });
            Assert.That(applyNonPierce.TotalDegraded, Is.EqualTo(1f).Within(1e-3f));
            Assert.That(comp.Health, Is.EqualTo(999f).Within(1e-3f));

            // Piercing metallic hit (Amount=20, ArmorPen=10): MUST degrade 3 * Amount = 60 ONLY (not 3 * 30 = 90!).
            var applyPierce = armourSys.ApplyDamageAfterAllArmour(
                ent,
                OxydLimb.Chest,
                new[] { new OxydDamage(OxydDamageType.Piercing, new[] { new OxydDamageEntry(20f, 10f) }) });
            Assert.That(applyPierce.TotalDegraded, Is.EqualTo(60f).Within(1e-3f));
            Assert.That(comp.Health, Is.EqualTo(939f).Within(1e-3f));
        });
    }

    [Test]
    public async Task OxydLagCompensation_RoundedPolygonCorners_AndHistoricalHitClaimValidation()
    {
        var map = await Pair.CreateTestMap();
        var lagComp = Server.System<OxydLagCompensationSystem>();

        await Server.WaitAssertion(() =>
        {
            // Verify exact Minkowski rounded corners on a [-0.5, 0.5]^2 square expanded by r = 0.5:
            var boxVerts = new[]
            {
                new Vector2(-0.5f, -0.5f),
                new Vector2(0.5f, -0.5f),
                new Vector2(0.5f, 0.5f),
                new Vector2(-0.5f, 0.5f),
            };
            var boxNormals = new[]
            {
                new Vector2(0f, -1f),
                new Vector2(1f, 0f),
                new Vector2(0f, 1f),
                new Vector2(-1f, 0f),
            };
            var snap = new EntityPhysicsSnapshot(
                map.MapId,
                Vector2.Zero,
                Angle.Zero,
                Vector2.Zero,
                true,
                false,
                new Box2(-0.5f, -0.5f, 0.5f, 0.5f),
                new[]
                {
                    new FixtureSnapshot(ShapeType.Polygon, true, 1, 1, Vector2.Zero, 0f, boxVerts, boxNormals),
                });

            // Point (0.95, 0.95) is inside mitered [-1,1]^2 but OUTSIDE rounded corner (dist from (0.5,0.5) is 0.636 > 0.5).
            var miterMiss = lagComp.TestSweptSegmentAgainstSnapshot(
                in snap,
                map.MapId,
                new Vector2(0.95f, 1.5f),
                new Vector2(1.5f, 0.95f),
                sweptRadius: 0.5f,
                projectileCollisionMask: 1,
                out _,
                out _);
            Assert.That(miterMiss, Is.False);

            // Ray grazing inside the rounded vertex disk at (0.8, 0.8) (dist = 0.424 < 0.5) MUST hit.
            var roundHit = lagComp.TestSweptSegmentAgainstSnapshot(
                in snap,
                map.MapId,
                new Vector2(0.8f, 1.5f),
                new Vector2(0.8f, 0.7f),
                sweptRadius: 0.5f,
                projectileCollisionMask: 1,
                out _,
                out _);
            Assert.That(roundHit, Is.True);
        });
    }

    [Test]
    public async Task OxydLagCompensation_LiveHitClaimValidation_StaleRejection_AndAntiWallbang()
    {
        var map = await Pair.CreateTestMap();
        var xformSys = Server.System<SharedTransformSystem>();
        var projSys = Server.System<ServerOxydProjectileSystem>();
        var damageSys = Server.System<OxydDamageSystem>();
        var timing = Server.ResolveDependency<IGameTiming>();

        EntityUid shooter = default;
        EntityUid target = default;
        var wallWorld = map.MapCoords.Position;
        var originPos = new MapCoordinates(wallWorld + new Vector2(-2f, 0f), map.MapId);
        var oldTargetPos = new MapCoordinates(wallWorld + new Vector2(2f, 0f), map.MapId);
        var movedTargetPos = new MapCoordinates(wallWorld + new Vector2(10f, 0f), map.MapId);

        await Server.WaitAssertion(() =>
        {
            shooter = SEntMan.SpawnEntity("MobHumanOxyd", originPos);
            target = SEntMan.SpawnEntity("MobHumanOxyd", oldTargetPos);
            SEntMan.EnsureComponent<OxydLagCompensatedComponent>(target);
        });

        // Advance enough ticks so we can test stale claims (> MaxHitClaimTicksBehind) cleanly.
        await Pair.RunTicksSync(12);

        GameTick snapTick = default;
        await Server.WaitAssertion(() =>
        {
            var history = SEntMan.GetComponent<OxydPositionHistoryComponent>(target);
            Assert.That(history.TickHistory.TryGetNewest(out snapTick, out var latestSnap), Is.True);
            Assert.That(Vector2.Distance(latestSnap.WorldPosition, oldTargetPos.Position), Is.LessThan(0.1f));
            // Move target far away so current-tick physics would miss, while tick snapTick still has target at oldTargetPos.
            xformSys.SetMapCoordinates(target, movedTargetPos);
        });

        await Pair.RunTicksSync(2);

        GameTick firedTick = default;
        float damageBeforeWall = 0f;
        EntityUid wall = default;

        await Server.WaitAssertion(() =>
        {
            var curTick = timing.CurTick;

            Entity<OxydProjectileComponent> SpawnBullet(uint clientId, GameTick fTick)
            {
                var bullet = SEntMan.SpawnEntity("ProjectileOxyd", originPos);
                var proj = SEntMan.EnsureComponent<OxydProjectileComponent>(bullet);
                proj.shotBy = shooter;
                proj.initialMovement = new Vector2(20f, 0f);
                proj.TargetLimb = OxydLimb.Head;
                var claim = SEntMan.EnsureComponent<ServerOxydProjectileClaimComponent>(bullet);
                claim.Shooter = shooter;
                claim.ClientProjectileId = clientId;
                claim.FiredServerTick = fTick;
                claim.SpawnPosition = originPos;
                return (bullet, proj);
            }

            // 1. Stale hit claim (> 200ms / > MaxHitClaimTicksBehind) MUST be rejected.
            var staleTick = new GameTick(curTick.Value > 10 ? curTick.Value - 10 : 1);
            var staleBullet = SpawnBullet(1, staleTick);
            var staleAccepted = projSys.TryValidateAndApplyHitClaim(
                shooter,
                staleBullet,
                1,
                target,
                oldTargetPos,
                staleTick);
            Assert.That(staleAccepted, Is.False);
            Assert.That(damageSys.GetTotalDamage(target), Is.EqualTo(0f));

            // 2. Valid historical lag-comp hit claim at snapTick MUST hit target's Head despite target having moved away.
            firedTick = new GameTick(snapTick.Value > 6 ? snapTick.Value - 6 : 1);
            var validBullet = SpawnBullet(2, firedTick);
            var validAccepted = projSys.TryValidateAndApplyHitClaim(
                shooter,
                validBullet,
                2,
                target,
                oldTargetPos,
                snapTick);
            Assert.That(validAccepted, Is.True);
            Assert.That(damageSys.GetTotalDamage(target), Is.GreaterThan(0f));
            Assert.That(damageSys.GetLimbDamage(target, OxydLimb.Head), Is.GreaterThan(0f));
            Assert.That(damageSys.GetLimbDamage(target, OxydLimb.Chest), Is.EqualTo(0f));

            // 3. Place an anchored static wall directly on the grid tile between shooter and oldTargetPos.
            damageBeforeWall = damageSys.GetTotalDamage(target);
            wall = SEntMan.SpawnEntity("WallSolid", map.GridCoords);
        });

        // Tick once so BroadphaseSystem indexes the newly spawned static wall into StaticTree.
        await Pair.RunTicksSync(1);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<PhysicsComponent>(wall).BodyType, Is.EqualTo(BodyType.Static));

            var wallBullet = SEntMan.SpawnEntity("ProjectileOxyd", originPos);
            var proj = SEntMan.EnsureComponent<OxydProjectileComponent>(wallBullet);
            proj.shotBy = shooter;
            proj.initialMovement = new Vector2(20f, 0f);
            proj.TargetLimb = OxydLimb.Head;
            var claim = SEntMan.EnsureComponent<ServerOxydProjectileClaimComponent>(wallBullet);
            claim.Shooter = shooter;
            claim.ClientProjectileId = 3;
            claim.FiredServerTick = firedTick;
            claim.SpawnPosition = originPos;

            var wallAccepted = projSys.TryValidateAndApplyHitClaim(
                shooter,
                (wallBullet, proj),
                3,
                target,
                oldTargetPos,
                snapTick);
            Assert.That(wallAccepted, Is.False);
            Assert.That(damageSys.GetTotalDamage(target), Is.EqualTo(damageBeforeWall));
        });
    }

    [Test]
    public async Task OxydPredContainer_RifleMagazineSync_AndOrderedBullets()
    {
        var map = await Pair.CreateTestMap();

        EntityUid rifle = default;
        EntityUid mag = default;
        string chamberKey = string.Empty;
        NetEntity[] expectedMagOrder = Array.Empty<NetEntity>();
        NetEntity[] expectedChamberOrder = Array.Empty<NetEntity>();

        await Server.WaitAssertion(() =>
        {
            rifle = SEntMan.SpawnEntity("WeaponOxydRifle", map.GridCoords);
            mag = SEntMan.SpawnEntity("MagazineOxyd", map.GridCoords);

            var predCont = Server.System<OxydPredContainerSystem>();
            Assert.That(predCont.GetContainer(mag, "storagebase", out var magCont), Is.True);
            Assert.That(magCont!.contained.Count, Is.EqualTo(30));

            var magChamber = SEntMan.GetComponent<OxydMagazineChamberComponent>(rifle);
            chamberKey = magChamber.providers["defaultMagazine"].store;
            Assert.That(predCont.GetContainer(rifle, chamberKey, out var chamberCont), Is.True);
            // WeaponOxydRifle spawns with AttachmentOxydCapacitiy (+8) on basecapacity 1 => chamber capacity 9.
            Assert.That(chamberCont!.capacityLimit, Is.EqualTo(9));

            var gunSys = Server.System<ServerOxydGunSystem>();
            var loadEv = new GunTryLoadAmmoEvent(mag, true);
            SEntMan.EventBus.RaiseLocalEvent(rifle, ref loadEv);
            Assert.That(loadEv.handled, Is.True);

            // Auto-chambered 9 rounds from 30-round mag -> 21 left in mag, 9 in chamber.
            Assert.That(chamberCont.contained.Count, Is.EqualTo(9));
            Assert.That(magCont.contained.Count, Is.EqualTo(21));
            Assert.That(gunSys.hasProviderAmmo((rifle, SEntMan.GetComponent<OxydGunComponent>(rifle)), "defaultMagazine"), Is.True);

            expectedMagOrder = magCont.netContained.ToArray();
            expectedChamberOrder = chamberCont.netContained.ToArray();
        });

        await Pair.RunTicksSync(5);

        // Verify client booted ClientOxydPredContainerSystem cleanly and received exact ordered bullet state.
        await Client.WaitAssertion(() =>
        {
            var clientPredCont = Client.System<OxydPredContainerSystem>();
            var clientMag = CEntMan.GetEntity(SEntMan.GetNetEntity(mag));
            var clientRifle = CEntMan.GetEntity(SEntMan.GetNetEntity(rifle));

            Assert.That(clientPredCont.GetContainer(clientMag, "storagebase", out var clientMagCont), Is.True);
            Assert.That(clientMagCont!.contained.Count, Is.EqualTo(21));
            Assert.That(clientMagCont.netContained.ToArray(), Is.EqualTo(expectedMagOrder));

            Assert.That(clientPredCont.GetContainer(clientRifle, chamberKey, out var clientChamberCont), Is.True);
            Assert.That(clientChamberCont!.contained.Count, Is.EqualTo(9));
            Assert.That(clientChamberCont.netContained.ToArray(), Is.EqualTo(expectedChamberOrder));
        });
    }

    [Test]
    public async Task BaseDamageable_RoutesThroughOxydDamageAndArmour_MirrorsAndRespectsGodmode()
    {
        var map = await Pair.CreateTestMap();
        var damageableSys = Server.System<DamageableSystem>();
        var oxydDamageSys = Server.System<OxydDamageSystem>();
        var godmodeSys = Server.System<SharedGodmodeSystem>();
        var invSys = Server.System<InventorySystem>();

        await Server.WaitAssertion(() =>
        {
            var human = SEntMan.SpawnEntity("MobHumanOxyd", map.GridCoords);
            var vest = SEntMan.SpawnEntity("erisport_operator_armor", map.GridCoords);
            Assert.That(invSys.TryEquip(human, vest, "outerClothing", force: true), Is.True);

            var armourComp = SEntMan.GetComponent<OxydArmourComponent>(vest);
            var startHp = armourComp.Health;

            // 1. Base DamageableSystem.TryChangeDamage routes through OxydArmour (Chest fallback) and mirrors back.
            var piercing20 = new DamageSpecifier();
            piercing20.DamageDict["Piercing"] = FixedPoint2.New(20);

            Assert.That(damageableSys.TryChangeDamage(human, piercing20, out var dealt), Is.True);
            Assert.That(dealt.GetTotal(), Is.EqualTo(FixedPoint2.New(10)));
            Assert.That(oxydDamageSys.GetTotalDamage(human), Is.EqualTo(10f).Within(1e-3f));
            Assert.That(damageableSys.GetTotalDamage(human), Is.EqualTo(FixedPoint2.New(10)));
            Assert.That(armourComp.Health, Is.EqualTo(startHp - 20f).Within(1e-3f));

            // 2. ignoreResistances: true bypasses OxydArmour and does not degrade vest HP.
            var hpBeforeBypass = armourComp.Health;
            Assert.That(damageableSys.TryChangeDamage(human, piercing20, out var bypassDealt, ignoreResistances: true), Is.True);
            Assert.That(bypassDealt.GetTotal(), Is.EqualTo(FixedPoint2.New(20)));
            Assert.That(oxydDamageSys.GetTotalDamage(human), Is.EqualTo(30f).Within(1e-3f));
            Assert.That(damageableSys.GetTotalDamage(human), Is.EqualTo(FixedPoint2.New(30)));
            Assert.That(armourComp.Health, Is.EqualTo(hpBeforeBypass).Within(1e-3f));

            // 3. HealEvenly heals OxydDamageable and mirrors back to DamageableComponent.
            var healed = damageableSys.HealEvenly(human, FixedPoint2.New(-10));
            Assert.That(healed.GetTotal(), Is.EqualTo(FixedPoint2.New(-10)));
            Assert.That(oxydDamageSys.GetTotalDamage(human), Is.EqualTo(20f).Within(1e-3f));
            Assert.That(damageableSys.GetTotalDamage(human), Is.EqualTo(FixedPoint2.New(20)));

            // 4. Direct OxydDamageSystem.ApplyDamage mirrors into DamageableComponent.
            oxydDamageSys.ApplyDamage(
                human,
                new[] { new OxydDamage(OxydDamageType.Blunt, new[] { new OxydDamageEntry(15f, 0f) }) },
                OxydLimb.LeftLeg,
                OxydMultiLimbMode.SingleOnly);
            Assert.That(oxydDamageSys.GetTotalDamage(human), Is.EqualTo(35f).Within(1e-3f));
            Assert.That(damageableSys.GetTotalDamage(human), Is.EqualTo(FixedPoint2.New(35)));

            // 5. ClearAllDamage clears both systems.
            damageableSys.ClearAllDamage(human);
            Assert.That(oxydDamageSys.GetTotalDamage(human), Is.EqualTo(0f).Within(1e-3f));
            Assert.That(damageableSys.GetTotalDamage(human), Is.EqualTo(FixedPoint2.Zero));

            // 6. Godmode blocks both base DamageableSystem and direct OxydDamageSystem calls.
            godmodeSys.EnableGodmode(human);
            Assert.That(damageableSys.TryChangeDamage(human, piercing20, ignoreResistances: true), Is.False);
            Assert.That(oxydDamageSys.TryApplyDamage(
                human,
                new[] { new OxydDamage(OxydDamageType.Blunt, new[] { new OxydDamageEntry(50f, 0f) }) },
                OxydLimb.Chest,
                OxydMultiLimbMode.SingleOnly), Is.False);
            Assert.That(oxydDamageSys.GetTotalDamage(human), Is.EqualTo(0f).Within(1e-3f));
            Assert.That(damageableSys.GetTotalDamage(human), Is.EqualTo(FixedPoint2.Zero));
        });
    }

    [Test]
    public async Task OxydProjectile_ClientRedFlash_PlaysOnWallWindowIanAndHuman()
    {
        var map = await Pair.CreateTestMap();
        EntityUid sWall = default;
        EntityUid sWindow = default;
        EntityUid sIan = default;
        EntityUid sHuman = default;

        await Server.WaitPost(() =>
        {
            sWall = SEntMan.SpawnEntity("WallSolid", map.GridCoords.Offset(new Vector2(2f, 0f)));
            sWindow = SEntMan.SpawnEntity("Window", map.GridCoords.Offset(new Vector2(0f, 2f)));
            sIan = SEntMan.SpawnEntity("MobCorgiIan", map.GridCoords.Offset(new Vector2(-2f, 0f)));
            sHuman = SEntMan.SpawnEntity("MobHumanOxyd", map.GridCoords.Offset(new Vector2(0f, -2f)));
        });

        await Pair.RunTicksSync(10);

        var targets = new (string Name, EntityUid ServerUid, Vector2 Dir)[]
        {
            ("Wall", sWall, new Vector2(1f, 0f)),
            ("Window", sWindow, new Vector2(0f, 1f)),
            ("Ian", sIan, new Vector2(-1f, 0f)),
            ("Human", sHuman, new Vector2(0f, -1f)),
        };

        foreach (var (name, sTarget, dir) in targets)
        {
            EntityUid cProj = default;
            await Client.WaitPost(() =>
            {
                var cProjSys = Client.System<Content.Client._Oxyd.OxydGunSystem.ClientOxydProjectileSystem>();
                var cXform = Client.System<SharedTransformSystem>();
                var cTarget = Pair.ToClientUid(sTarget);
                var targetPos = cXform.GetMapCoordinates(cTarget);
                var startPos = new MapCoordinates(targetPos.Position - dir * 1.2f, targetPos.MapId);
                cProj = CEntMan.SpawnEntity("ProjectileOxyd", MapCoordinates.Nullspace);
                var comp = CEntMan.EnsureComponent<OxydProjectileComponent>(cProj);
                comp.initialPosition = startPos;
                comp.initialMovement = dir * 20f;
                comp.TargetLimb = OxydLimb.Chest;
                cProjSys.queueProjectile((cProj, comp));
            });

            var flashed = false;
            var hitLogged = false;
            for (var i = 0; i < 15; i++)
            {
                await Pair.RunTicksSync(1);
                await Client.WaitPost(() =>
                {
                    var cTarget = Pair.ToClientUid(sTarget);
                    if (CEntMan.HasComponent<ColorFlashEffectComponent>(cTarget))
                        flashed = true;
                    if (!CEntMan.EntityExists(cProj) ||
                        (CEntMan.TryGetComponent<OxydProjectileComponent>(cProj, out var pc) && pc.hits.Count > 0))
                        hitLogged = true;
                });
                if (flashed)
                    break;
            }

            TestContext.Out.WriteLine($"Target={name} Flashed={flashed} HitLogged={hitLogged}");
            Assert.That(flashed, Is.True, $"Client red flash did NOT play on {name}! HitLogged={hitLogged}");
        }
    }
}
