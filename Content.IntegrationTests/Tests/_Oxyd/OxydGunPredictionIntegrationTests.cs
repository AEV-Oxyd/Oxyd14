#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Content.Client._Oxyd.Framework;
using Content.Client._Oxyd.Framework.PredictedContainers;
using Content.Client._Oxyd.OxydGunSystem;
using Content.IntegrationTests.Fixtures;
using Content.IntegrationTests.Fixtures.Attributes;
using Content.Server._Oxyd.Guns;
using Content.Shared;
using Content.Shared._Oxyd.Framework.Bundles;
using Content.Shared._Oxyd.Limbs;
using Content.Shared._Oxyd.OxydGunSystem;
using Content.Shared.CCVar;
using Content.Shared.Hands;
using Content.Shared.Hands.Components;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Mind;
using Content.Shared.Physics;
using Content.Shared.Players;
using Robust.Client.Player;
using Robust.Shared.Configuration;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Timing;
using Robust.UnitTesting;

namespace Content.IntegrationTests.Tests._Oxyd;

/// <summary>
/// Comprehensive client+server prediction, rapid faster-than-tick-sync loading/unloading/firing,
/// FIFO vs pushback LIFO ordering, magazine swap/eject reordering, revolver fire+load interleaving,
/// and PunishChud/ForceResync recovery tests for the Oxyd gun system.
/// </summary>
[TestFixture]
public sealed partial class OxydGunPredictionIntegrationTests : GameTest
{
    public override PoolSettings PoolSettings => new()
    {
        Connected = true,
        Dirty = true,
    };

    [TestPrototypes]
    private const string TestPrototypes = @"
- type: gunFiremode
  id: TestInstantSemiMag
  icon:
    sprite: /Textures/Oxyd/erisported/gunactions16.rsi
    state: semi
  fireSound:
    path: /Audio/Weapons/Guns/Gunshots/c-20r.ogg
  providerId: defaultMagazine
  addedInaccuracyMaximum: 0
  effects:
  - !type:GunEffectCheckConscious
  - !type:GunEffectCheckAmmo
  - !type:GunEffectCheckHandheld
  - !type:GunEffectTryFireMouseDirection

- type: gunFiremode
  id: TestInstantSemiChamber
  icon:
    sprite: /Textures/Oxyd/erisported/gunactions16.rsi
    state: semi
  fireSound:
    path: /Audio/Weapons/Guns/Gunshots/c-20r.ogg
  providerId: defaultChamber
  addedInaccuracyMaximum: 0
  effects:
  - !type:GunEffectCheckConscious
  - !type:GunEffectCheckAmmo
  - !type:GunEffectCheckHandheld
  - !type:GunEffectTryFireMouseDirection

- type: gunFiremode
  id: TestInstantSemiRevolver
  icon:
    sprite: /Textures/Oxyd/erisported/gunactions16.rsi
    state: semi
  fireSound:
    path: /Audio/Weapons/Guns/Gunshots/c-20r.ogg
  providerId: defaultRevolver
  addedInaccuracyMaximum: 0
  effects:
  - !type:GunEffectCheckConscious
  - !type:GunEffectCheckAmmo
  - !type:GunEffectCheckHandheld
  - !type:GunEffectTryFireMouseDirection

- type: gunFiremode
  id: TestBurst2Revolver
  icon:
    sprite: /Textures/Oxyd/erisported/gunactions16.rsi
    state: semi
  fireSound:
    path: /Audio/Weapons/Guns/Gunshots/c-20r.ogg
  providerId: defaultRevolver
  addedInaccuracyMaximum: 0
  effects:
  - !type:GunEffectCheckConscious
  - !type:GunEffectCheckAmmo
  - !type:GunEffectCheckHandheld
  - !type:GunEffectTryFireMouseDirection
    shots: 2

- type: entity
  parent: BaseItem
  id: TestMagCap3
  name: test mag cap 3
  components:
  - type: Sprite
    sprite: Objects/Weapons/Guns/Ammunition/Magazine/Pistol/pistol_mag.rsi
    state: base
  - type: Item
    size: Small
  - type: OxydMagazine
    capacity: 3
  - type: ContainerContainer
    containers:
      storagebase: !type:Container
        ents: []

- type: entity
  parent: BaseItem
  id: TestMagCap8
  name: test mag cap 8
  components:
  - type: Sprite
    sprite: Objects/Weapons/Guns/Ammunition/Magazine/Pistol/pistol_mag.rsi
    state: base
  - type: Item
    size: Small
  - type: OxydMagazine
    capacity: 8
  - type: ContainerContainer
    containers:
      storagebase: !type:Container
        ents: []

- type: entity
  parent: BaseItem
  id: TestOxydSemiRifle
  name: test oxyd semi rifle
  components:
  - type: Sprite
    sprite: Objects/Weapons/Guns/SMGs/c20r.rsi
    layers:
    - state: base
      map: [""enum.GunVisualLayers.Base""]
    - state: mag-0
      map: [""enum.GunVisualLayers.Mag""]
  - type: Item
    size: Large
  - type: OxydGun
    firemodes:
    - TestInstantSemiMag
  - type: OxydHandheldGun
  - type: OxydMagazineChamber
    providers:
      defaultMagazine:
        basecapacity: 2
        operatingMode: Auto
        whitelist:
          components:
          - OxydBullet
        magwhitelist:
          components:
          - OxydMagazine

- type: entity
  parent: BaseItem
  id: TestOxydFifoChamberGun
  name: test oxyd fifo chamber gun
  components:
  - type: Sprite
    sprite: Objects/Weapons/Guns/SMGs/c20r.rsi
    state: base
  - type: Item
    size: Large
  - type: OxydGun
    firemodes:
    - TestInstantSemiChamber
  - type: OxydHandheldGun
  - type: OxydChamber
    providers:
      defaultChamber:
        basecapacity: 4
        pushback: false
        whitelist:
          components:
          - OxydBullet

- type: entity
  parent: BaseItem
  id: TestOxydLifoShotgun
  name: test oxyd lifo shotgun
  components:
  - type: Sprite
    sprite: Objects/Weapons/Guns/SMGs/c20r.rsi
    state: base
  - type: Item
    size: Large
  - type: OxydGun
    firemodes:
    - TestInstantSemiChamber
  - type: OxydHandheldGun
  - type: OxydChamber
    providers:
      defaultChamber:
        basecapacity: 4
        pushback: true
        whitelist:
          components:
          - OxydBullet

- type: entity
  parent: BaseItem
  id: TestOxydRevolver6
  name: test oxyd revolver 6
  components:
  - type: Sprite
    sprite: Objects/Weapons/Guns/SMGs/c20r.rsi
    state: base
  - type: Item
    size: Large
  - type: OxydGun
    firemodes:
    - TestInstantSemiRevolver
    - TestBurst2Revolver
  - type: OxydHandheldGun
  - type: OxydRevolvingChamber
    providers:
      defaultRevolver:
        basecapacity: 6
        whitelist:
          components:
          - OxydBullet

- type: entity
  id: TestOxydSolidWall
  name: test oxyd solid wall
  components:
  - type: Physics
    bodyType: Static
  - type: Fixtures
    fixtures:
      fix1:
        shape:
          !type:PhysShapeAabb
          bounds: ""-0.5,-1.5,0.5,1.5""
        hard: true
        layer:
        - Impassable
        - BulletImpassable
";

    private sealed class TestContext
    {
        public required TestMapData Map;
        public EntityUid SPlayer;
        public EntityUid CPlayer;
        public NetEntity NetPlayer;
        public string RightHand = string.Empty;
        public string LeftHand = string.Empty;
        public MapCoordinates AimTarget;
    }

    private async Task<TestContext> SetupPlayerAsync()
    {
        var map = await Pair.CreateTestMap();
        var sCfg = Server.ResolveDependency<IConfigurationManager>();
        var sHands = Server.System<SharedHandsSystem>();
        var sMind = Server.System<SharedMindSystem>();

        var ctx = new TestContext
        {
            Map = map,
            AimTarget = new MapCoordinates(map.MapCoords.Position + new Vector2(8f, 0f), map.MapId),
        };

        await Server.WaitPost(() =>
        {
            sCfg.SetCVar(CCVars.InteractionRateLimitCount, 100);
            sMind.WipeMind(ServerSession!.ContentData()?.Mind);
            ctx.SPlayer = SEntMan.SpawnEntity("MobHumanOxyd", map.GridCoords);
            ctx.NetPlayer = SEntMan.GetNetEntity(ctx.SPlayer);
            Server.PlayerMan.SetAttachedEntity(ServerSession, ctx.SPlayer);

            var hands = SEntMan.GetComponent<HandsComponent>(ctx.SPlayer);
            var handNames = hands.SortedHands.ToList();
            Assert.That(handNames.Count, Is.GreaterThanOrEqualTo(2));
            ctx.RightHand = handNames[0];
            ctx.LeftHand = handNames[1];
            sHands.SetActiveHand((ctx.SPlayer, hands), ctx.RightHand);
        });

        await EnsurePredictionBufferReadyAsync();

        await Client.WaitAssertion(() =>
        {
            var cPlayerMan = Client.ResolveDependency<IPlayerManager>();
            ctx.CPlayer = CEntMan.GetEntity(ctx.NetPlayer);
            Assert.That(cPlayerMan.LocalEntity, Is.EqualTo(ctx.CPlayer));
        });

        return ctx;
    }

    private async Task EnsurePredictionBufferReadyAsync()
    {
        await Pair.SyncTicks(targetDelta: 1);
        await Pair.RunTicksSync(12);
        await Client.WaitRunTicks(1);
    }

    private async Task StepPredictionTickAsync()
    {
        await Server.WaitRunTicks(1);
        await Client.WaitRunTicks(1);
    }

    private void RaiseClientUseOnTarget(NetEntity target)
    {
        var cTarget = CEntMan.GetEntity(target);
        var cCoords = CEntMan.GetNetCoordinates(CEntMan.GetComponent<TransformComponent>(cTarget).Coordinates);
        CEntMan.RaisePredictiveEvent(new OxydPointerInteractionEvent(
            OxydPointerInteractionKind.Use,
            cCoords,
            target,
            OxydLimb.Chest));
    }

    private void EnqueueClientFire(TestContext ctx, NetEntity netGun)
    {
        var triggerSys = Client.System<TestClientGunFireTriggerSystem>();
        triggerSys.PendingFires.Enqueue((CEntMan.GetEntity(netGun), ctx.CPlayer, ctx.AimTarget));
    }

    private NetEntity[] GetServerContainerOrder(EntityUid ent, string key)
    {
        var sPred = Server.System<OxydPredContainerSystem>();
        Assert.That(sPred.GetContainer(ent, key, out var cont), Is.True, $"Missing server container {key}");
        return cont!.netContained.ToArray();
    }

    private NetEntity[] GetClientContainerOrder(NetEntity netEnt, string key)
    {
        var cPred = Client.System<OxydPredContainerSystem>();
        var cEnt = CEntMan.GetEntity(netEnt);
        Assert.That(cPred.GetContainer(cEnt, key, out var cont), Is.True, $"Missing client container {key}");
        return cont!.netContained.ToArray();
    }

    private async Task AssertContainerSyncedAsync(
        EntityUid sEnt,
        NetEntity netEnt,
        string key,
        NetEntity[] expectedOrder,
        bool assertNoPendingOps = true)
    {
        await Server.WaitAssertion(() =>
        {
            var sPred = Server.System<OxydPredContainerSystem>();
            var sContSys = Server.System<SharedContainerSystem>();
            Assert.That(sPred.GetContainer(sEnt, key, out var sCont), Is.True, $"Server missing {key}");
            Assert.That(sCont!.netContained.ToArray(), Is.EqualTo(expectedOrder), $"Server container {key} order mismatch");
            Assert.That(sContSys.TryGetContainer(sEnt, key, out var mirror), Is.True);
            Assert.That(mirror!.ContainedEntities.Count, Is.EqualTo(expectedOrder.Length), $"Server mirror {key} count mismatch");
            foreach (var uid in sCont.contained)
                Assert.That(mirror.Contains(uid), Is.True, $"Server mirror {key} missing entity");
        });

        await Client.WaitAssertion(() =>
        {
            var cPred = Client.System<OxydPredContainerSystem>();
            var cLocalContSys = Client.System<SharedContainerSystem>();
            var cEnt = CEntMan.GetEntity(netEnt);
            Assert.That(cPred.GetContainer(cEnt, key, out var cCont), Is.True, $"Client missing {key}");
            Assert.That(cCont!.netContained.ToArray(), Is.EqualTo(expectedOrder), $"Client container {key} order mismatch");
            Assert.That(cLocalContSys.TryGetContainer(cEnt, key, out var mirror), Is.True);
            Assert.That(mirror!.ContainedEntities.Count, Is.EqualTo(expectedOrder.Length), $"Client mirror {key} count mismatch");
            foreach (var uid in cCont.contained)
                Assert.That(mirror.Contains(uid), Is.True, $"Client mirror {key} missing entity");

            if (assertNoPendingOps)
                Assert.That(cCont.pendingOps, Is.Empty, $"Client container {key} still has unacked pendingOps");
        });
    }

    [Test]
    public async Task Gun_Magazine_RapidLoadAndUnloadReordering_FasterThanTickSync_AndCapacityMisprediction()
    {
        var ctx = await SetupPlayerAsync();

        EntityUid sMag = default;
        NetEntity netMag = default;
        var sBullets = new EntityUid[4];
        var netBullets = new NetEntity[4];

        await Server.WaitAssertion(() =>
        {
            var sHands = Server.System<SharedHandsSystem>();
            sMag = SEntMan.SpawnEntity("TestMagCap3", ctx.Map.GridCoords);
            netMag = SEntMan.GetNetEntity(sMag);

            for (var i = 0; i < 4; i++)
            {
                sBullets[i] = SEntMan.SpawnEntity("BulletOxyd", ctx.Map.GridCoords);
                netBullets[i] = SEntMan.GetNetEntity(sBullets[i]);
            }

            // Hold B0 in right hand and B1 in left hand; B2, B3 on ground.
            Assert.That(sHands.TryPickup(ctx.SPlayer, sBullets[0], ctx.RightHand, checkActionBlocker: false), Is.True);
            Assert.That(sHands.TryPickup(ctx.SPlayer, sBullets[1], ctx.LeftHand, checkActionBlocker: false), Is.True);
        });

        await EnsurePredictionBufferReadyAsync();

        // 1. Faster than tick sync: insert B0 (right), swap to left & insert B1 in SAME tick,
        //    then next tick pick up B2 & insert B2, then pick up B3 & try to insert B3 (capacity 3 -> rejected!).
        await Client.WaitPost(() =>
        {
            RaiseClientUseOnTarget(netMag); // inserts B0
            CEntMan.RaisePredictiveEvent(new RequestSetHandEvent(ctx.LeftHand));
            RaiseClientUseOnTarget(netMag); // inserts B1
        });

        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientContainerOrder(netMag, SharedOxydGunSystem.oxydContents), Is.EqualTo(new[] { netBullets[0], netBullets[1] }));
        });

        await StepPredictionTickAsync();
        await Client.WaitPost(() =>
        {
            RaiseClientUseOnTarget(netBullets[2]); // pick up B2 into empty active hand
            RaiseClientUseOnTarget(netMag);        // insert B2 -> mag full [B0, B1, B2]
        });

        await StepPredictionTickAsync();
        await Client.WaitPost(() =>
        {
            RaiseClientUseOnTarget(netBullets[3]); // pick up B3
            RaiseClientUseOnTarget(netMag);        // rejected (cap 3) -> B3 stays in hand!
        });

        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientContainerOrder(netMag, SharedOxydGunSystem.oxydContents), Is.EqualTo(new[] { netBullets[0], netBullets[1], netBullets[2] }));
            Assert.That(Client.System<SharedHandsSystem>().GetActiveItem(ctx.CPlayer), Is.EqualTo(CEntMan.GetEntity(netBullets[3])));
        });

        await Pair.RunTicksSync(12);
        await AssertContainerSyncedAsync(sMag, netMag, SharedOxydGunSystem.oxydContents, new[] { netBullets[0], netBullets[1], netBullets[2] });

        // 2. Rapid LIFO unload + hand-swap reorder faster than tick sync:
        await Server.WaitPost(() =>
        {
            var sHands = Server.System<SharedHandsSystem>();
            sHands.TryDrop(ctx.SPlayer, ctx.LeftHand, checkActionBlocker: false);
            sHands.SetActiveHand(ctx.SPlayer, ctx.RightHand);
            Assert.That(sHands.TryPickup(ctx.SPlayer, sMag, ctx.RightHand, checkActionBlocker: false), Is.True);
        });
        await EnsurePredictionBufferReadyAsync();

        // Tick T0: UseInHand on Mag (LIFO pops B2 into left hand) -> mag = [B0, B1], left = B2.
        await Client.WaitPost(() => CEntMan.RaisePredictiveEvent(new RequestUseInHandEvent()));
        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientContainerOrder(netMag, SharedOxydGunSystem.oxydContents), Is.EqualTo(new[] { netBullets[0], netBullets[1] }));
            Assert.That(Client.System<SharedHandsSystem>().GetHeldItem(ctx.CPlayer, ctx.LeftHand), Is.EqualTo(CEntMan.GetEntity(netBullets[2])));
        });

        // Tick T1 (before server processes T0): UseInHand again -> pops B1 (drops to floor since left hand holds B2) -> mag = [B0].
        // Then switch to left hand (B2) and insert B2 back into Mag in right hand -> mag = [B0, B2], left = empty!
        await StepPredictionTickAsync();
        await Client.WaitPost(() =>
        {
            CEntMan.RaisePredictiveEvent(new RequestUseInHandEvent());
            CEntMan.RaisePredictiveEvent(new RequestSetHandEvent(ctx.LeftHand));
            CEntMan.RaisePredictiveEvent(new RequestHandInteractUsingEvent(ctx.RightHand));
        });

        // Tick T2 (still faster than tick sync): pick up B3 into empty left hand and insert into Mag in right hand -> mag = [B0, B2, B3]!
        await StepPredictionTickAsync();
        await Client.WaitPost(() =>
        {
            RaiseClientUseOnTarget(netBullets[3]);
            CEntMan.RaisePredictiveEvent(new RequestHandInteractUsingEvent(ctx.RightHand));
        });

        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientContainerOrder(netMag, SharedOxydGunSystem.oxydContents), Is.EqualTo(new[] { netBullets[0], netBullets[2], netBullets[3] }));
        });

        await Pair.RunTicksSync(15);
        await AssertContainerSyncedAsync(sMag, netMag, SharedOxydGunSystem.oxydContents, new[] { netBullets[0], netBullets[2], netBullets[3] });

        // 3. Capacity misprediction recovery: empty mag to [B0, B2] (1 slot left), client tries to insert B1 then B3,
        //    while server moves B1 out of reach -> client predicts [B0, B2, B1], server produces [B0, B2, B3], client reconciles to [B0, B2, B3]!
        await Server.WaitPost(() =>
        {
            var sPred = Server.System<OxydPredContainerSystem>();
            Assert.That(sPred.TryRemoveEntity(sMag, SharedOxydGunSystem.oxydContents, sBullets[3], ContainerOpMode.Predicted), Is.True);
            Server.System<SharedHandsSystem>().SetActiveHand(ctx.SPlayer, ctx.LeftHand);
        });
        await EnsurePredictionBufferReadyAsync();
        await AssertContainerSyncedAsync(sMag, netMag, SharedOxydGunSystem.oxydContents, new[] { netBullets[0], netBullets[2] });

        // Server silently moves B1 out of reach.
        await Server.WaitPost(() =>
        {
            var xform = Server.System<SharedTransformSystem>();
            xform.SetWorldPosition(sBullets[1], xform.GetWorldPosition(sBullets[1]) + new Vector2(50f, 0f));
        });

        // Client tries B1 (predicts success -> full) then B3 (predicts fail because hand full / mag full).
        await Client.WaitPost(() =>
        {
            RaiseClientUseOnTarget(netBullets[1]);
            CEntMan.RaisePredictiveEvent(new RequestHandInteractUsingEvent(ctx.RightHand));
        });
        await StepPredictionTickAsync();
        await Client.WaitPost(() =>
        {
            RaiseClientUseOnTarget(netBullets[3]);
            CEntMan.RaisePredictiveEvent(new RequestHandInteractUsingEvent(ctx.RightHand));
        });

        await Pair.RunTicksSync(15);
        await AssertContainerSyncedAsync(sMag, netMag, SharedOxydGunSystem.oxydContents, new[] { netBullets[0], netBullets[2], netBullets[3] });
    }

    [Test]
    public async Task Gun_Chamber_FifoVsPushbackLifo_RapidLoadingAndFiringOrder_FasterThanTickSync()
    {
        var ctx = await SetupPlayerAsync();

        EntityUid sFifoGun = default, sLifoGun = default;
        NetEntity netFifoGun = default, netLifoGun = default;
        string fifoStore = string.Empty, lifoStore = string.Empty;
        var fifoBullets = new NetEntity[3];
        var lifoBullets = new NetEntity[3];

        await Server.WaitAssertion(() =>
        {
            var sHands = Server.System<SharedHandsSystem>();
            sFifoGun = SEntMan.SpawnEntity("TestOxydFifoChamberGun", ctx.Map.GridCoords);
            sLifoGun = SEntMan.SpawnEntity("TestOxydLifoShotgun", ctx.Map.GridCoords);
            SEntMan.GetComponent<OxydGunComponent>(sFifoGun).safety = false;
            SEntMan.GetComponent<OxydGunComponent>(sLifoGun).safety = false;
            SEntMan.Dirty(sFifoGun, SEntMan.GetComponent<OxydGunComponent>(sFifoGun));
            SEntMan.Dirty(sLifoGun, SEntMan.GetComponent<OxydGunComponent>(sLifoGun));

            fifoStore = SEntMan.GetComponent<OxydChamberComponent>(sFifoGun).providers["defaultChamber"].store;
            lifoStore = SEntMan.GetComponent<OxydChamberComponent>(sLifoGun).providers["defaultChamber"].store;

            netFifoGun = SEntMan.GetNetEntity(sFifoGun);
            netLifoGun = SEntMan.GetNetEntity(sLifoGun);

            for (var i = 0; i < 3; i++)
            {
                fifoBullets[i] = SEntMan.GetNetEntity(SEntMan.SpawnEntity("BulletOxyd", ctx.Map.GridCoords));
                lifoBullets[i] = SEntMan.GetNetEntity(SEntMan.SpawnEntity("BulletOxyd", ctx.Map.GridCoords));
            }

            Assert.That(sHands.TryPickup(ctx.SPlayer, sFifoGun, ctx.RightHand, checkActionBlocker: false), Is.True);
            sHands.SetActiveHand(ctx.SPlayer, ctx.LeftHand);
        });

        await EnsurePredictionBufferReadyAsync();

        // 1. FIFO chamber (pushback: false): rapid load F0, F1, F2 faster than tick sync -> stored [F0, F1, F2].
        await Client.WaitPost(() =>
        {
            RaiseClientUseOnTarget(fifoBullets[0]);
            CEntMan.RaisePredictiveEvent(new RequestHandInteractUsingEvent(ctx.RightHand));
            RaiseClientUseOnTarget(fifoBullets[1]);
            CEntMan.RaisePredictiveEvent(new RequestHandInteractUsingEvent(ctx.RightHand));
        });
        await StepPredictionTickAsync();
        await Client.WaitPost(() =>
        {
            RaiseClientUseOnTarget(fifoBullets[2]);
            CEntMan.RaisePredictiveEvent(new RequestHandInteractUsingEvent(ctx.RightHand));
        });

        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientContainerOrder(netFifoGun, fifoStore), Is.EqualTo(new[] { fifoBullets[0], fifoBullets[1], fifoBullets[2] }));
        });

        await Pair.RunTicksSync(12);
        await AssertContainerSyncedAsync(sFifoGun, netFifoGun, fifoStore, new[] { fifoBullets[0], fifoBullets[1], fifoBullets[2] });

        // Fire 2 rapid shots from FIFO chamber faster than tick sync -> MUST consume F0 then F1, leaving ONLY [F2]!
        await Server.WaitPost(() => Server.System<SharedHandsSystem>().SetActiveHand(ctx.SPlayer, ctx.RightHand));
        await EnsurePredictionBufferReadyAsync();

        await Client.WaitPost(() => EnqueueClientFire(ctx, netFifoGun));
        await StepPredictionTickAsync();
        await Client.WaitPost(() => EnqueueClientFire(ctx, netFifoGun));
        await StepPredictionTickAsync();

        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientContainerOrder(netFifoGun, fifoStore), Is.EqualTo(new[] { fifoBullets[2] }));
        });

        await Pair.RunTicksSync(15);
        await AssertContainerSyncedAsync(sFifoGun, netFifoGun, fifoStore, new[] { fifoBullets[2] });

        // 2. LIFO chamber (pushback: true, tube shotgun): rapid load L0, L1, L2 faster than tick sync -> stored [L2, L1, L0]!
        await Server.WaitPost(() =>
        {
            var sHands = Server.System<SharedHandsSystem>();
            sHands.TryDrop(ctx.SPlayer, ctx.RightHand, checkActionBlocker: false);
            Assert.That(sHands.TryPickup(ctx.SPlayer, sLifoGun, ctx.RightHand, checkActionBlocker: false), Is.True);
            sHands.SetActiveHand(ctx.SPlayer, ctx.LeftHand);
        });
        await EnsurePredictionBufferReadyAsync();

        await Client.WaitPost(() =>
        {
            RaiseClientUseOnTarget(lifoBullets[0]);
            CEntMan.RaisePredictiveEvent(new RequestHandInteractUsingEvent(ctx.RightHand));
            RaiseClientUseOnTarget(lifoBullets[1]);
            CEntMan.RaisePredictiveEvent(new RequestHandInteractUsingEvent(ctx.RightHand));
        });
        await StepPredictionTickAsync();
        await Client.WaitPost(() =>
        {
            RaiseClientUseOnTarget(lifoBullets[2]);
            CEntMan.RaisePredictiveEvent(new RequestHandInteractUsingEvent(ctx.RightHand));
        });

        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientContainerOrder(netLifoGun, lifoStore), Is.EqualTo(new[] { lifoBullets[2], lifoBullets[1], lifoBullets[0] }));
        });

        await Pair.RunTicksSync(12);
        await AssertContainerSyncedAsync(sLifoGun, netLifoGun, lifoStore, new[] { lifoBullets[2], lifoBullets[1], lifoBullets[0] });

        // Fire 2 rapid shots from LIFO chamber faster than tick sync -> MUST consume L2 then L1, leaving ONLY [L0]!
        await Server.WaitPost(() => Server.System<SharedHandsSystem>().SetActiveHand(ctx.SPlayer, ctx.RightHand));
        await EnsurePredictionBufferReadyAsync();

        await Client.WaitPost(() => EnqueueClientFire(ctx, netLifoGun));
        await StepPredictionTickAsync();
        await Client.WaitPost(() => EnqueueClientFire(ctx, netLifoGun));
        await StepPredictionTickAsync();

        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientContainerOrder(netLifoGun, lifoStore), Is.EqualTo(new[] { lifoBullets[0] }));
        });

        await Pair.RunTicksSync(15);
        await AssertContainerSyncedAsync(sLifoGun, netLifoGun, lifoStore, new[] { lifoBullets[0] });
    }

    [Test]
    public async Task Gun_Rifle_RapidMagSwapAndAutoChamber_FasterThanTickSync()
    {
        var ctx = await SetupPlayerAsync();

        EntityUid sRifle = default, sMag1 = default, sMag2 = default;
        NetEntity netRifle = default, netMag1 = default, netMag2 = default;
        string chamberKey = string.Empty, magStoreKey = string.Empty;
        var mag1Bullets = new NetEntity[4];
        var mag2Bullets = new NetEntity[4];

        await Server.WaitAssertion(() =>
        {
            var sPred = Server.System<OxydPredContainerSystem>();
            var sHands = Server.System<SharedHandsSystem>();

            sRifle = SEntMan.SpawnEntity("TestOxydSemiRifle", ctx.Map.GridCoords);
            sMag1 = SEntMan.SpawnEntity("TestMagCap8", ctx.Map.GridCoords);
            sMag2 = SEntMan.SpawnEntity("TestMagCap8", ctx.Map.GridCoords);

            for (var i = 0; i < 4; i++)
            {
                var b1 = SEntMan.SpawnEntity("BulletOxyd", ctx.Map.GridCoords);
                var b2 = SEntMan.SpawnEntity("BulletOxyd", ctx.Map.GridCoords);
                Assert.That(sPred.TryInsertEntity(sMag1, SharedOxydGunSystem.oxydContents, b1, ContainerOpMode.Predicted), Is.True);
                Assert.That(sPred.TryInsertEntity(sMag2, SharedOxydGunSystem.oxydContents, b2, ContainerOpMode.Predicted), Is.True);
                mag1Bullets[i] = SEntMan.GetNetEntity(b1);
                mag2Bullets[i] = SEntMan.GetNetEntity(b2);
            }

            var magChamber = SEntMan.GetComponent<OxydMagazineChamberComponent>(sRifle);
            chamberKey = magChamber.providers["defaultMagazine"].store;
            magStoreKey = magChamber.providers["defaultMagazine"].magstore;

            // Pre-load Mag1 into rifle (chamber cap 2 auto-chambers M1[3], M1[2]; Mag1 retains [M1[0], M1[1]]).
            var loadEv = new GunTryLoadAmmoEvent(sMag1, true);
            SEntMan.EventBus.RaiseLocalEvent(sRifle, ref loadEv);
            Assert.That(loadEv.handled, Is.True);

            // Remove 1 round from chamber so Mag2 insertion has 1 free chamber slot to auto-chamber M2[3]!
            Assert.That(sPred.TryRemoveEntity(sRifle, chamberKey, SEntMan.GetEntity(mag1Bullets[2]), ContainerOpMode.Predicted), Is.True);

            Assert.That(sHands.TryPickup(ctx.SPlayer, sRifle, ctx.RightHand, checkActionBlocker: false), Is.True);
            Assert.That(sHands.TryPickup(ctx.SPlayer, sMag2, ctx.LeftHand, checkActionBlocker: false), Is.True);

            netRifle = SEntMan.GetNetEntity(sRifle);
            netMag1 = SEntMan.GetNetEntity(sMag1);
            netMag2 = SEntMan.GetNetEntity(sMag2);
        });

        await EnsurePredictionBufferReadyAsync();

        // Faster than tick sync:
        // Tick T0: UseInHand on Rifle (right hand) -> ejects Mag1 (drops to floor because left hand holds Mag2).
        // Tick T1 (before server processes T0!): Switch to left hand (holding Mag2) and insert Mag2 into Rifle (right hand)
        //          -> Mag2 loads into magstore AND auto-chambers M2[3] into chamber alongside M1[3]!
        await Client.WaitPost(() => CEntMan.RaisePredictiveEvent(new RequestUseInHandEvent()));
        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientContainerOrder(netRifle, magStoreKey), Is.Empty);
        });

        await StepPredictionTickAsync();
        await Client.WaitPost(() =>
        {
            CEntMan.RaisePredictiveEvent(new RequestSetHandEvent(ctx.LeftHand));
            CEntMan.RaisePredictiveEvent(new RequestHandInteractUsingEvent(ctx.RightHand));
        });

        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientContainerOrder(netRifle, magStoreKey), Is.EqualTo(new[] { netMag2 }));
            Assert.That(GetClientContainerOrder(netRifle, chamberKey), Is.EqualTo(new[] { mag1Bullets[3], mag2Bullets[3] }));
            Assert.That(GetClientContainerOrder(netMag2, SharedOxydGunSystem.oxydContents), Is.EqualTo(new[] { mag2Bullets[0], mag2Bullets[1], mag2Bullets[2] }));
        });

        await Pair.RunTicksSync(15);
        await AssertContainerSyncedAsync(sRifle, netRifle, magStoreKey, new[] { netMag2 });
        await AssertContainerSyncedAsync(sRifle, netRifle, chamberKey, new[] { mag1Bullets[3], mag2Bullets[3] });
        await AssertContainerSyncedAsync(sMag1, netMag1, SharedOxydGunSystem.oxydContents, new[] { mag1Bullets[0], mag1Bullets[1] });
        await AssertContainerSyncedAsync(sMag2, netMag2, SharedOxydGunSystem.oxydContents, new[] { mag2Bullets[0], mag2Bullets[1], mag2Bullets[2] });
    }

    [Test]
    public async Task Gun_Rifle_RapidOptimisticFiring_MultipleShotsBeforeAck_AndOrderPreservation()
    {
        var ctx = await SetupPlayerAsync();

        EntityUid sRifle = default, sMag = default;
        NetEntity netRifle = default, netMag = default;
        string chamberKey = string.Empty;
        var allBullets = new NetEntity[6]; // [B0, B1, B2, B3, B4, B5] loaded into mag

        await Server.WaitAssertion(() =>
        {
            var sPred = Server.System<OxydPredContainerSystem>();
            var sHands = Server.System<SharedHandsSystem>();

            sRifle = SEntMan.SpawnEntity("TestOxydSemiRifle", ctx.Map.GridCoords);
            var gunComp = SEntMan.GetComponent<OxydGunComponent>(sRifle);
            gunComp.safety = false;
            SEntMan.Dirty(sRifle, gunComp);

            sMag = SEntMan.SpawnEntity("TestMagCap8", ctx.Map.GridCoords);
            for (var i = 0; i < 6; i++)
            {
                var b = SEntMan.SpawnEntity("BulletOxyd", ctx.Map.GridCoords);
                Assert.That(sPred.TryInsertEntity(sMag, SharedOxydGunSystem.oxydContents, b, ContainerOpMode.Predicted), Is.True);
                allBullets[i] = SEntMan.GetNetEntity(b);
            }

            // Load mag -> chamber cap 2 pops LIFO from mag: Chamber = [B5, B4], Mag = [B0, B1, B2, B3].
            chamberKey = SEntMan.GetComponent<OxydMagazineChamberComponent>(sRifle).providers["defaultMagazine"].store;
            var loadEv = new GunTryLoadAmmoEvent(sMag, true);
            SEntMan.EventBus.RaiseLocalEvent(sRifle, ref loadEv);
            Assert.That(loadEv.handled, Is.True);

            Assert.That(sHands.TryPickup(ctx.SPlayer, sRifle, ctx.RightHand, checkActionBlocker: false), Is.True);
            netRifle = SEntMan.GetNetEntity(sRifle);
            netMag = SEntMan.GetNetEntity(sMag);
        });

        await EnsurePredictionBufferReadyAsync();
        await AssertContainerSyncedAsync(sRifle, netRifle, chamberKey, new[] { allBullets[5], allBullets[4] });
        await AssertContainerSyncedAsync(sMag, netMag, SharedOxydGunSystem.oxydContents, new[] { allBullets[0], allBullets[1], allBullets[2], allBullets[3] });

        // Shot 1: consumes B5, auto-chambers B3 -> Chamber [B4, B3], Mag [B0, B1, B2]
        await Client.WaitPost(() => EnqueueClientFire(ctx, netRifle));
        await StepPredictionTickAsync();
        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientContainerOrder(netRifle, chamberKey), Is.EqualTo(new[] { allBullets[4], allBullets[3] }));
            Assert.That(GetClientContainerOrder(netMag, SharedOxydGunSystem.oxydContents), Is.EqualTo(new[] { allBullets[0], allBullets[1], allBullets[2] }));
        });

        // Shot 2 (before Shot 1 executes on server!): consumes B4, auto-chambers B2 -> Chamber [B3, B2], Mag [B0, B1]
        await Client.WaitPost(() => EnqueueClientFire(ctx, netRifle));
        await StepPredictionTickAsync();
        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientContainerOrder(netRifle, chamberKey), Is.EqualTo(new[] { allBullets[3], allBullets[2] }));
            Assert.That(GetClientContainerOrder(netMag, SharedOxydGunSystem.oxydContents), Is.EqualTo(new[] { allBullets[0], allBullets[1] }));
        });

        // Shot 3 (still before Shot 1 is acked on client!): consumes B3, auto-chambers B1 -> Chamber [B2, B1], Mag [B0]
        await Client.WaitPost(() => EnqueueClientFire(ctx, netRifle));
        await StepPredictionTickAsync();
        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientContainerOrder(netRifle, chamberKey), Is.EqualTo(new[] { allBullets[2], allBullets[1] }));
            Assert.That(GetClientContainerOrder(netMag, SharedOxydGunSystem.oxydContents), Is.EqualTo(new[] { allBullets[0] }));
            Assert.That(CEntMan.HasComponent<ActiveOxydPredContComponent>(CEntMan.GetEntity(netRifle)), Is.True);
            Assert.That(CEntMan.HasComponent<ActiveOxydPredContComponent>(CEntMan.GetEntity(netMag)), Is.True);
        });

        // Run step-by-step through reconciliation verifying zero client bounceback on intermediate ticks!
        for (var i = 0; i < 12; i++)
        {
            await StepPredictionTickAsync();
            await Client.WaitAssertion(() =>
            {
                Assert.That(GetClientContainerOrder(netRifle, chamberKey), Is.EqualTo(new[] { allBullets[2], allBullets[1] }), $"Chamber bounced back at sync step {i}");
                Assert.That(GetClientContainerOrder(netMag, SharedOxydGunSystem.oxydContents), Is.EqualTo(new[] { allBullets[0] }), $"Mag bounced back at sync step {i}");
            });
        }

        // Verify final authoritative state, empty pendingOps, and ActiveOxydPredContComponent cleanup!
        await AssertContainerSyncedAsync(sRifle, netRifle, chamberKey, new[] { allBullets[2], allBullets[1] }, assertNoPendingOps: true);
        await AssertContainerSyncedAsync(sMag, netMag, SharedOxydGunSystem.oxydContents, new[] { allBullets[0] }, assertNoPendingOps: true);

        await Client.WaitAssertion(() =>
        {
            Assert.That(CEntMan.HasComponent<ActiveOxydPredContComponent>(CEntMan.GetEntity(netRifle)), Is.False);
            Assert.That(CEntMan.HasComponent<ActiveOxydPredContComponent>(CEntMan.GetEntity(netMag)), Is.False);
        });
    }

    [Test]
    public async Task Gun_Rifle_OptimisticFireFollowedByPredictedMagEject_NormalAndReorderedArrival()
    {
        var ctx = await SetupPlayerAsync();

        EntityUid sRifle = default, sMag = default;
        NetEntity netRifle = default, netMag = default;
        string chamberKey = string.Empty, magStoreKey = string.Empty;
        var bullets = new NetEntity[5];

        await Server.WaitAssertion(() =>
        {
            var sPred = Server.System<OxydPredContainerSystem>();
            var sHands = Server.System<SharedHandsSystem>();

            sRifle = SEntMan.SpawnEntity("TestOxydSemiRifle", ctx.Map.GridCoords);
            var gunComp = SEntMan.GetComponent<OxydGunComponent>(sRifle);
            gunComp.safety = false;
            SEntMan.Dirty(sRifle, gunComp);

            sMag = SEntMan.SpawnEntity("TestMagCap8", ctx.Map.GridCoords);
            for (var i = 0; i < 5; i++)
            {
                var b = SEntMan.SpawnEntity("BulletOxyd", ctx.Map.GridCoords);
                Assert.That(sPred.TryInsertEntity(sMag, SharedOxydGunSystem.oxydContents, b, ContainerOpMode.Predicted), Is.True);
                bullets[i] = SEntMan.GetNetEntity(b);
            }

            var magChamber = SEntMan.GetComponent<OxydMagazineChamberComponent>(sRifle);
            chamberKey = magChamber.providers["defaultMagazine"].store;
            magStoreKey = magChamber.providers["defaultMagazine"].magstore;

            var loadEv = new GunTryLoadAmmoEvent(sMag, true);
            SEntMan.EventBus.RaiseLocalEvent(sRifle, ref loadEv);
            Assert.That(loadEv.handled, Is.True);

            Assert.That(sHands.TryPickup(ctx.SPlayer, sRifle, ctx.RightHand, checkActionBlocker: false), Is.True);
            netRifle = SEntMan.GetNetEntity(sRifle);
            netMag = SEntMan.GetNetEntity(sMag);
        });

        // Chamber: [B4, B3], Mag: [B0, B1, B2]
        await EnsurePredictionBufferReadyAsync();

        // Part A (Normal arrival order): Fire Shot 1 (Optimistic) at T0 -> consumes B4, chambers B2 -> Chamber [B3, B2], Mag [B0, B1].
        // Then at T1 (before server processes T0!): Eject Mag (Predicted UseInHand) -> Mag into left hand!
        await Client.WaitPost(() => EnqueueClientFire(ctx, netRifle));
        await StepPredictionTickAsync();

        await Client.WaitPost(() => CEntMan.RaisePredictiveEvent(new RequestUseInHandEvent()));
        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientContainerOrder(netRifle, chamberKey), Is.EqualTo(new[] { bullets[3], bullets[2] }));
            Assert.That(GetClientContainerOrder(netMag, SharedOxydGunSystem.oxydContents), Is.EqualTo(new[] { bullets[0], bullets[1] }));
            Assert.That(GetClientContainerOrder(netRifle, magStoreKey), Is.Empty);
        });

        await Pair.RunTicksSync(15);
        await AssertContainerSyncedAsync(sRifle, netRifle, chamberKey, new[] { bullets[3], bullets[2] });
        await AssertContainerSyncedAsync(sMag, netMag, SharedOxydGunSystem.oxydContents, new[] { bullets[0], bullets[1] });
        await AssertContainerSyncedAsync(sRifle, netRifle, magStoreKey, Array.Empty<NetEntity>());

        // Part B (Reordered / orphaned magazine pending op regression test!):
        // Re-insert Mag into rifle (Chamber is full [B3, B2], Mag has [B0, B1]).
        await Server.WaitPost(() =>
        {
            var loadEv = new GunTryLoadAmmoEvent(sMag, true);
            SEntMan.EventBus.RaiseLocalEvent(sRifle, ref loadEv);
            Assert.That(loadEv.handled, Is.True);
        });
        await EnsurePredictionBufferReadyAsync();

        // Client fires Shot 2 (Optimistic: predicts consuming B3 and chambering B1 from Mag -> Mag [B0]),
        // AND server flips safety on right before client's shot executes while allowing client's T+1 mag eject!
        // Because server's TryEjectMagazine calls ForceResync(mag), client MUST IMMEDIATELY clear the stale Remove(B1)
        // from Mag (NOT strand B1 missing for 20 ticks!).
        await Client.WaitPost(() => EnqueueClientFire(ctx, netRifle));
        await StepPredictionTickAsync();

        await Server.WaitPost(() =>
        {
            var gunComp = SEntMan.GetComponent<OxydGunComponent>(sRifle);
            gunComp.safety = true;
            SEntMan.Dirty(sRifle, gunComp);
        });

        await Client.WaitPost(() => CEntMan.RaisePredictiveEvent(new RequestUseInHandEvent()));

        // Wait ONLY 8 ticks (strictly LESS than MaxPendingOpTicks = 20!) so this fails if ForceResync didn't clear Mag's pendingOp!
        await Pair.RunTicksSync(8);

        await AssertContainerSyncedAsync(sMag, netMag, SharedOxydGunSystem.oxydContents, new[] { bullets[0], bullets[1] }, assertNoPendingOps: true);
        await AssertContainerSyncedAsync(sRifle, netRifle, chamberKey, new[] { bullets[3], bullets[2] }, assertNoPendingOps: true);
    }

    [Test]
    public async Task Gun_Rifle_ServerForceResyncPunishChud_WipesClientOptimisticPendingOps()
    {
        var ctx = await SetupPlayerAsync();

        EntityUid sRifle = default, sMag = default;
        NetEntity netRifle = default, netMag = default;
        string chamberKey = string.Empty;
        var bullets = new NetEntity[4];

        await Server.WaitAssertion(() =>
        {
            var sPred = Server.System<OxydPredContainerSystem>();
            var sHands = Server.System<SharedHandsSystem>();

            sRifle = SEntMan.SpawnEntity("TestOxydSemiRifle", ctx.Map.GridCoords);
            var gunComp = SEntMan.GetComponent<OxydGunComponent>(sRifle);
            gunComp.safety = false;
            SEntMan.Dirty(sRifle, gunComp);

            sMag = SEntMan.SpawnEntity("TestMagCap8", ctx.Map.GridCoords);
            for (var i = 0; i < 4; i++)
            {
                var b = SEntMan.SpawnEntity("BulletOxyd", ctx.Map.GridCoords);
                Assert.That(sPred.TryInsertEntity(sMag, SharedOxydGunSystem.oxydContents, b, ContainerOpMode.Predicted), Is.True);
                bullets[i] = SEntMan.GetNetEntity(b);
            }

            chamberKey = SEntMan.GetComponent<OxydMagazineChamberComponent>(sRifle).providers["defaultMagazine"].store;
            var loadEv = new GunTryLoadAmmoEvent(sMag, true);
            SEntMan.EventBus.RaiseLocalEvent(sRifle, ref loadEv);
            Assert.That(loadEv.handled, Is.True);
            Assert.That(sHands.TryPickup(ctx.SPlayer, sRifle, ctx.RightHand, checkActionBlocker: false), Is.True);

            netRifle = SEntMan.GetNetEntity(sRifle);
            netMag = SEntMan.GetNetEntity(sMag);
        });

        // Chamber: [B3, B2], Mag: [B0, B1]
        await EnsurePredictionBufferReadyAsync();

        // Advance server 1 tick, then teleport SPlayer far away on server BEFORE client processes that state so
        // client fires Shot 1 and Shot 2 from the old position -> server ValidateFiringPosition fails -> PunishChud!
        await Server.WaitRunTicks(1);
        await Server.WaitPost(() =>
        {
            var xform = Server.System<SharedTransformSystem>();
            xform.SetWorldPosition(ctx.SPlayer, xform.GetWorldPosition(ctx.SPlayer) + new Vector2(20f, 0f));
        });

        await Client.WaitPost(() => EnqueueClientFire(ctx, netRifle));
        await Client.WaitRunTicks(1);

        await Server.WaitRunTicks(1);
        await Client.WaitPost(() => EnqueueClientFire(ctx, netRifle));
        await Client.WaitRunTicks(1);

        // Client optimistically predicted 2 shots before receiving PunishChud.
        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientContainerOrder(netRifle, chamberKey), Is.EqualTo(new[] { bullets[1], bullets[0] }));
            Assert.That(GetClientContainerOrder(netMag, SharedOxydGunSystem.oxydContents), Is.Empty);
        });

        // Reconcile (within 10 ticks < MaxPendingOpTicks=20): PunishChud -> ForceResyncGunContainers bumps ResyncEpoch
        // and immediately restores [B3, B2] in chamber and [B0, B1] in mag!
        await Pair.RunTicksSync(10);
        await AssertContainerSyncedAsync(sRifle, netRifle, chamberKey, new[] { bullets[3], bullets[2] }, assertNoPendingOps: true);
        await AssertContainerSyncedAsync(sMag, netMag, SharedOxydGunSystem.oxydContents, new[] { bullets[0], bullets[1] }, assertNoPendingOps: true);
    }

    [Test]
    public async Task Gun_Revolver_RapidLoadingAndInterleavedLoadFireLoadFire_FasterThanTickSync()
    {
        var ctx = await SetupPlayerAsync();

        EntityUid sRevolver = default;
        NetEntity netRevolver = default;
        string revStore = string.Empty;
        var bullets = new NetEntity[6];

        await Server.WaitAssertion(() =>
        {
            var sHands = Server.System<SharedHandsSystem>();
            sRevolver = SEntMan.SpawnEntity("TestOxydRevolver6", ctx.Map.GridCoords);
            var gunComp = SEntMan.GetComponent<OxydGunComponent>(sRevolver);
            gunComp.safety = false;
            SEntMan.Dirty(sRevolver, gunComp);

            revStore = SEntMan.GetComponent<OxydRevolvingChamberComponent>(sRevolver).providers["defaultRevolver"].store;
            netRevolver = SEntMan.GetNetEntity(sRevolver);

            for (var i = 0; i < 6; i++)
                bullets[i] = SEntMan.GetNetEntity(SEntMan.SpawnEntity("BulletOxyd", ctx.Map.GridCoords));

            Assert.That(sHands.TryPickup(ctx.SPlayer, sRevolver, ctx.RightHand, checkActionBlocker: false), Is.True);
            sHands.SetActiveHand(ctx.SPlayer, ctx.LeftHand);
        });

        await EnsurePredictionBufferReadyAsync();

        // Part A: Rapidly load 4 bullets [B0, B1, B2, B3] into revolver faster than tick sync (same tick + consecutive ticks).
        await Client.WaitPost(() =>
        {
            RaiseClientUseOnTarget(bullets[0]);
            CEntMan.RaisePredictiveEvent(new RequestHandInteractUsingEvent(ctx.RightHand));
            RaiseClientUseOnTarget(bullets[1]);
            CEntMan.RaisePredictiveEvent(new RequestHandInteractUsingEvent(ctx.RightHand));
        });
        await StepPredictionTickAsync();
        await Client.WaitPost(() =>
        {
            RaiseClientUseOnTarget(bullets[2]);
            CEntMan.RaisePredictiveEvent(new RequestHandInteractUsingEvent(ctx.RightHand));
            RaiseClientUseOnTarget(bullets[3]);
            CEntMan.RaisePredictiveEvent(new RequestHandInteractUsingEvent(ctx.RightHand));
        });

        await Pair.RunTicksSync(12);
        await AssertContainerSyncedAsync(sRevolver, netRevolver, revStore, new[] { bullets[0], bullets[1], bullets[2], bullets[3] });

        await AssertRevolverSlotsSyncedAsync(
            sRevolver,
            netRevolver,
            expectedIndex: 0,
            expectedSlots: new[] { bullets[0], bullets[1], bullets[2], bullets[3], NetEntity.Invalid, NetEntity.Invalid });

        // Part B: Interleaved Predicted Load -> Optimistic Fire -> Predicted Load -> Optimistic Fire ALL FASTER THAN TICK SYNC!
        await Server.WaitPost(() =>
        {
            var sPred = Server.System<OxydPredContainerSystem>();
            for (var i = 0; i < 4; i++)
                Assert.That(sPred.TryRemoveEntity(sRevolver, revStore, SEntMan.GetEntity(bullets[i]), ContainerOpMode.Predicted), Is.True);
            Server.System<SharedHandsSystem>().SetActiveHand(ctx.SPlayer, ctx.LeftHand);
        });
        await EnsurePredictionBufferReadyAsync();
        await AssertRevolverSlotsSyncedAsync(
            sRevolver,
            netRevolver,
            expectedIndex: 0,
            expectedSlots: new[] { NetEntity.Invalid, NetEntity.Invalid, NetEntity.Invalid, NetEntity.Invalid, NetEntity.Invalid, NetEntity.Invalid });

        // T0 (Predicted): Pick up B4 in left hand and load into Revolver in right hand -> loaded[0] = B4, index = 0.
        await Client.WaitPost(() =>
        {
            RaiseClientUseOnTarget(bullets[4]);
            CEntMan.RaisePredictiveEvent(new RequestHandInteractUsingEvent(ctx.RightHand));
            CEntMan.RaisePredictiveEvent(new RequestSetHandEvent(ctx.RightHand));
        });
        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientContainerOrder(netRevolver, revStore), Is.EqualTo(new[] { bullets[4] }));
        });

        // T1 (Optimistic, before server processes T0!): Fire Shot 1 -> consumes B4 from slot 0, index -> 1!
        await Client.WaitPost(() => EnqueueClientFire(ctx, netRevolver));
        await StepPredictionTickAsync();
        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientContainerOrder(netRevolver, revStore), Is.Empty);
            var rev = CEntMan.GetComponent<OxydRevolvingChamberComponent>(CEntMan.GetEntity(netRevolver));
            Assert.That(rev.providers["defaultRevolver"].index, Is.EqualTo(1));
            Assert.That(rev.providers["defaultRevolver"].loaded[0], Is.EqualTo(EntityUid.Invalid));
        });

        // T2 (Predicted, still before T0 acked!): Switch to left hand, pick up B5, load into Revolver -> MUST go into loaded[1]!
        await Client.WaitPost(() =>
        {
            CEntMan.RaisePredictiveEvent(new RequestSetHandEvent(ctx.LeftHand));
            RaiseClientUseOnTarget(bullets[5]);
            CEntMan.RaisePredictiveEvent(new RequestHandInteractUsingEvent(ctx.RightHand));
            CEntMan.RaisePredictiveEvent(new RequestSetHandEvent(ctx.RightHand));
        });
        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientContainerOrder(netRevolver, revStore), Is.EqualTo(new[] { bullets[5] }));
            var rev = CEntMan.GetComponent<OxydRevolvingChamberComponent>(CEntMan.GetEntity(netRevolver));
            Assert.That(rev.providers["defaultRevolver"].index, Is.EqualTo(1));
            Assert.That(rev.providers["defaultRevolver"].loaded[1], Is.EqualTo(CEntMan.GetEntity(bullets[5])));
        });

        // T3 (Optimistic): Fire Shot 2 -> consumes B5 from slot 1, index -> 2!
        await Client.WaitPost(() => EnqueueClientFire(ctx, netRevolver));
        await StepPredictionTickAsync();
        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientContainerOrder(netRevolver, revStore), Is.Empty);
            var rev = CEntMan.GetComponent<OxydRevolvingChamberComponent>(CEntMan.GetEntity(netRevolver));
            Assert.That(rev.providers["defaultRevolver"].index, Is.EqualTo(2));
            Assert.That(rev.providers["defaultRevolver"].loaded.All(e => e == EntityUid.Invalid), Is.True, "Phantom bullet left in revolver slot!");
        });

        // Step through full reconciliation and verify ZERO phantom bullets, exact cylinder index 2, and clean PendingOps!
        await Pair.RunTicksSync(15);
        await AssertContainerSyncedAsync(sRevolver, netRevolver, revStore, Array.Empty<NetEntity>(), assertNoPendingOps: true);
        await AssertRevolverSlotsSyncedAsync(
            sRevolver,
            netRevolver,
            expectedIndex: 2,
            expectedSlots: new[] { NetEntity.Invalid, NetEntity.Invalid, NetEntity.Invalid, NetEntity.Invalid, NetEntity.Invalid, NetEntity.Invalid });

        await Client.WaitAssertion(() =>
        {
            var cRev = CEntMan.GetEntity(netRevolver);
            Assert.That(CEntMan.GetComponent<OxydRevolvingChamberComponent>(cRev).PendingOps, Is.Empty);
            Assert.That(CEntMan.HasComponent<ActiveClientRevolverOpsComponent>(cRev), Is.False);
            Assert.That(CEntMan.HasComponent<ActiveOxydPredContComponent>(cRev), Is.False);
        });
    }

    [Test]
    public async Task Gun_Rifle_InterleavedManualChamberLoadAndOptimisticFiring_FasterThanTickSync()
    {
        var ctx = await SetupPlayerAsync();

        EntityUid sRifle = default;
        NetEntity netRifle = default;
        string chamberKey = string.Empty;
        var bullets = new NetEntity[4];

        await Server.WaitAssertion(() =>
        {
            var sHands = Server.System<SharedHandsSystem>();
            var sPred = Server.System<OxydPredContainerSystem>();

            sRifle = SEntMan.SpawnEntity("TestOxydSemiRifle", ctx.Map.GridCoords);
            var gunComp = SEntMan.GetComponent<OxydGunComponent>(sRifle);
            gunComp.safety = false;
            SEntMan.Dirty(sRifle, gunComp);

            chamberKey = SEntMan.GetComponent<OxydMagazineChamberComponent>(sRifle).providers["defaultMagazine"].store;
            for (var i = 0; i < 4; i++)
                bullets[i] = SEntMan.GetNetEntity(SEntMan.SpawnEntity("BulletOxyd", ctx.Map.GridCoords));

            // Pre-load B0 into chamber (no magazine inserted! Chamber cap = 2).
            Assert.That(sPred.TryInsertEntity(sRifle, chamberKey, SEntMan.GetEntity(bullets[0]), ContainerOpMode.Predicted), Is.True);
            Assert.That(sHands.TryPickup(ctx.SPlayer, sRifle, ctx.RightHand, checkActionBlocker: false), Is.True);
            sHands.SetActiveHand(ctx.SPlayer, ctx.LeftHand);
            netRifle = SEntMan.GetNetEntity(sRifle);
        });

        await EnsurePredictionBufferReadyAsync();
        await AssertContainerSyncedAsync(sRifle, netRifle, chamberKey, new[] { bullets[0] });

        // Interleave Predicted manual chamber loads with Optimistic firing on the EXACT SAME chamber container
        // faster than tick sync:
        // T0 (Predicted): Pick up B1 & hand-load into chamber -> chamber = [B0, B1] (2/2 full)
        await Client.WaitPost(() =>
        {
            RaiseClientUseOnTarget(bullets[1]);
            CEntMan.RaisePredictiveEvent(new RequestHandInteractUsingEvent(ctx.RightHand));
            CEntMan.RaisePredictiveEvent(new RequestSetHandEvent(ctx.RightHand));
        });
        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientContainerOrder(netRifle, chamberKey), Is.EqualTo(new[] { bullets[0], bullets[1] }));
        });

        // T1 (Optimistic): Fire Shot 1 -> consumes B0, freeing 1 chamber slot -> chamber = [B1] (1/2)
        await Client.WaitPost(() => EnqueueClientFire(ctx, netRifle));
        await StepPredictionTickAsync();
        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientContainerOrder(netRifle, chamberKey), Is.EqualTo(new[] { bullets[1] }));
        });

        // T2 (Predicted, BEFORE Shot 1 is acked on client!): Switch to left, pick up B2 & hand-load into chamber -> chamber = [B1, B2] (2/2)
        await Client.WaitPost(() =>
        {
            CEntMan.RaisePredictiveEvent(new RequestSetHandEvent(ctx.LeftHand));
            RaiseClientUseOnTarget(bullets[2]);
            CEntMan.RaisePredictiveEvent(new RequestHandInteractUsingEvent(ctx.RightHand));
            CEntMan.RaisePredictiveEvent(new RequestSetHandEvent(ctx.RightHand));
        });
        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientContainerOrder(netRifle, chamberKey), Is.EqualTo(new[] { bullets[1], bullets[2] }));
        });

        // T3 (Optimistic): Fire Shot 2 -> consumes B1 -> chamber = [B2]
        await Client.WaitPost(() => EnqueueClientFire(ctx, netRifle));
        await StepPredictionTickAsync();
        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientContainerOrder(netRifle, chamberKey), Is.EqualTo(new[] { bullets[2] }));
        });

        // T4 (Predicted): Switch to left, pick up B3 & hand-load into chamber -> chamber = [B2, B3]
        await Client.WaitPost(() =>
        {
            CEntMan.RaisePredictiveEvent(new RequestSetHandEvent(ctx.LeftHand));
            RaiseClientUseOnTarget(bullets[3]);
            CEntMan.RaisePredictiveEvent(new RequestHandInteractUsingEvent(ctx.RightHand));
        });

        await Pair.RunTicksSync(15);
        await AssertContainerSyncedAsync(sRifle, netRifle, chamberKey, new[] { bullets[2], bullets[3] }, assertNoPendingOps: true);
    }

    [Test]
    public async Task Gun_ProductionWeaponOxydRifle_AndMagazineOxyd_RapidLoadEjectAndReloadSync()
    {
        var ctx = await SetupPlayerAsync();

        EntityUid sRifle = default, sMag = default;
        NetEntity netRifle = default, netMag = default;
        string chamberKey = string.Empty, magStoreKey = string.Empty;
        NetEntity[] initialMagBullets = Array.Empty<NetEntity>();

        await Server.WaitAssertion(() =>
        {
            var sHands = Server.System<SharedHandsSystem>();
            sRifle = SEntMan.SpawnEntity("WeaponOxydRifle", ctx.Map.GridCoords);
            sMag = SEntMan.SpawnEntity("MagazineOxyd", ctx.Map.GridCoords);

            var magChamber = SEntMan.GetComponent<OxydMagazineChamberComponent>(sRifle);
            chamberKey = magChamber.providers["defaultMagazine"].store;
            magStoreKey = magChamber.providers["defaultMagazine"].magstore;
            initialMagBullets = GetServerContainerOrder(sMag, SharedOxydGunSystem.oxydContents);
            Assert.That(initialMagBullets.Length, Is.EqualTo(30));

            Assert.That(sHands.TryPickup(ctx.SPlayer, sRifle, ctx.RightHand, checkActionBlocker: false), Is.True);
            Assert.That(sHands.TryPickup(ctx.SPlayer, sMag, ctx.LeftHand, checkActionBlocker: false), Is.True);
            sHands.SetActiveHand(ctx.SPlayer, ctx.LeftHand);

            netRifle = SEntMan.GetNetEntity(sRifle);
            netMag = SEntMan.GetNetEntity(sMag);
        });

        await EnsurePredictionBufferReadyAsync();

        // Faster than tick sync:
        // T0: Insert 30-round MagazineOxyd into production WeaponOxydRifle (AttachmentOxydCapacitiy gives chamber cap 9 ->
        //     auto-chambers last 9 rounds in LIFO reverse order [29..21], leaving [0..20] in mag).
        // T1 (before server processes T0!): Switch to right hand (rifle) and eject MagazineOxyd into empty left hand!
        // T2 (still faster than tick sync!): Switch to left hand (ejected mag), pop top bullet [20] via UseInHand (drops since right holds rifle),
        //     and re-insert MagazineOxyd back into rifle!
        var expectedChamber = initialMagBullets.Skip(21).Reverse().ToArray(); // [29, 28, ..., 21]
        var expectedMagAfterEject = initialMagBullets.Take(21).ToArray();     // [0..20]
        var expectedMagFinal = initialMagBullets.Take(20).ToArray();          // [0..19]

        await Client.WaitPost(() =>
        {
            CEntMan.RaisePredictiveEvent(new RequestHandInteractUsingEvent(ctx.RightHand));
        });
        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientContainerOrder(netRifle, magStoreKey), Is.EqualTo(new[] { netMag }));
            Assert.That(GetClientContainerOrder(netRifle, chamberKey), Is.EqualTo(expectedChamber));
            Assert.That(GetClientContainerOrder(netMag, SharedOxydGunSystem.oxydContents), Is.EqualTo(expectedMagAfterEject));
        });

        await StepPredictionTickAsync();
        await Client.WaitPost(() =>
        {
            CEntMan.RaisePredictiveEvent(new RequestSetHandEvent(ctx.RightHand));
            CEntMan.RaisePredictiveEvent(new RequestUseInHandEvent()); // eject mag into left hand
        });
        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientContainerOrder(netRifle, magStoreKey), Is.Empty);
            Assert.That(Client.System<SharedHandsSystem>().GetHeldItem(ctx.CPlayer, ctx.LeftHand), Is.EqualTo(CEntMan.GetEntity(netMag)));
        });

        await StepPredictionTickAsync();
        await Client.WaitPost(() =>
        {
            CEntMan.RaisePredictiveEvent(new RequestSetHandEvent(ctx.LeftHand));
            CEntMan.RaisePredictiveEvent(new RequestUseInHandEvent()); // pop bullet 20 from mag
            CEntMan.RaisePredictiveEvent(new RequestHandInteractUsingEvent(ctx.RightHand)); // re-insert mag
        });

        await Pair.RunTicksSync(15);
        await AssertContainerSyncedAsync(sRifle, netRifle, magStoreKey, new[] { netMag });
        await AssertContainerSyncedAsync(sRifle, netRifle, chamberKey, expectedChamber);
        await AssertContainerSyncedAsync(sMag, netMag, SharedOxydGunSystem.oxydContents, expectedMagFinal);
    }

    [Test]
    public async Task Gun_ProductionWeaponOxydRifle_FullAutoFiring_NoResetContactsCrash()
    {
        var ctx = await SetupPlayerAsync();

        EntityUid sRifle = default, sMag = default;
        NetEntity netRifle = default, netMag = default;
        string chamberKey = string.Empty, magStoreKey = string.Empty;

        await Server.WaitAssertion(() =>
        {
            var sHands = Server.System<SharedHandsSystem>();
            sRifle = SEntMan.SpawnEntity("WeaponOxydRifle", ctx.Map.GridCoords);
            var gunComp = SEntMan.GetComponent<OxydGunComponent>(sRifle);
            gunComp.safety = false;
            SEntMan.Dirty(sRifle, gunComp);

            sMag = SEntMan.SpawnEntity("MagazineOxyd", ctx.Map.GridCoords);
            var magChamber = SEntMan.GetComponent<OxydMagazineChamberComponent>(sRifle);
            chamberKey = magChamber.providers["defaultMagazine"].store;
            magStoreKey = magChamber.providers["defaultMagazine"].magstore;

            var loadEv = new GunTryLoadAmmoEvent(sMag, true);
            SEntMan.EventBus.RaiseLocalEvent(sRifle, ref loadEv);
            Assert.That(loadEv.handled, Is.True);

            Assert.That(sHands.TryPickup(ctx.SPlayer, sRifle, ctx.RightHand, checkActionBlocker: false), Is.True);
            sHands.SetActiveHand(ctx.SPlayer, ctx.RightHand);

            // Spawn a wall 2m ahead so projectiles collide during flight & prediction resets.
            var wallCoords = new MapCoordinates(ctx.Map.MapCoords.Position + new Vector2(2f, 0f), ctx.Map.MapId);
            SEntMan.SpawnEntity("TestOxydSolidWall", wallCoords);

            netRifle = SEntMan.GetNetEntity(sRifle);
            netMag = SEntMan.GetNetEntity(sMag);
        });

        await Pair.SyncTicks(targetDelta: 3);
        await Pair.RunTicksSync(10);

        await Client.WaitPost(() =>
        {
            var mouseSys = Client.System<OxydMouseHandlingSystem>();
            mouseSys.mousedDown = true;
            EnqueueClientFire(ctx, netRifle);
        });

        for (var i = 0; i < 40; i++)
        {
            await StepPredictionTickAsync();
        }

        await Client.WaitPost(() =>
        {
            var mouseSys = Client.System<OxydMouseHandlingSystem>();
            mouseSys.mousedDown = false;
        });

        await Pair.RunTicksSync(20);

        await Server.WaitAssertion(() =>
        {
            var proj = SEntMan.SpawnEntity("ProjectileOxyd", MapCoordinates.Nullspace);
            Assert.That(SEntMan.HasComponent<Content.Shared.Item.ItemComponent>(proj), Is.False,
                "ProjectileOxyd must not inherit BaseItem");
            Assert.That(SEntMan.HasComponent<CollisionWakeComponent>(proj), Is.False,
                "ProjectileOxyd must not have CollisionWakeComponent");
            var fixtures = SEntMan.GetComponent<FixturesComponent>(proj);
            Assert.That(fixtures.Fixtures.ContainsKey("fix1"), Is.False,
                "ProjectileOxyd must not inherit BaseItem's hard fix1 fixture");
            Assert.That(fixtures.Fixtures.ContainsKey("oxyd"), Is.True);
            Assert.That(fixtures.Fixtures["oxyd"].Hard, Is.False);
            SEntMan.DeleteEntity(proj);
        });
    }

    [Test]
    public async Task Gun_ProductionWeaponOxydRifle_ClientPredictsHitsOnMobHumanOxyd_NoPhasingOrCrash()
    {
        var ctx = await SetupPlayerAsync();

        EntityUid sRifle = default, sMag = default, sTarget = default;
        NetEntity netRifle = default, netTarget = default;
        var targetPos = ctx.Map.MapCoords.Position + new Vector2(1.5f, 0f);

        await Server.WaitAssertion(() =>
        {
            var sHands = Server.System<SharedHandsSystem>();
            sRifle = SEntMan.SpawnEntity("WeaponOxydRifle", ctx.Map.GridCoords);
            var gunComp = SEntMan.GetComponent<OxydGunComponent>(sRifle);
            gunComp.safety = false;
            SEntMan.Dirty(sRifle, gunComp);

            sMag = SEntMan.SpawnEntity("MagazineOxyd", ctx.Map.GridCoords);
            var loadEv = new GunTryLoadAmmoEvent(sMag, true);
            SEntMan.EventBus.RaiseLocalEvent(sRifle, ref loadEv);
            Assert.That(loadEv.handled, Is.True);

            Assert.That(sHands.TryPickup(ctx.SPlayer, sRifle, ctx.RightHand, checkActionBlocker: false), Is.True);
            sHands.SetActiveHand(ctx.SPlayer, ctx.RightHand);

            // Spawn MobHumanOxyd 1.5m ahead along +X.
            var targetCoords = new MapCoordinates(targetPos, ctx.Map.MapId);
            sTarget = SEntMan.SpawnEntity("MobHumanOxyd", targetCoords);

            netRifle = SEntMan.GetNetEntity(sRifle);
            netTarget = SEntMan.GetNetEntity(sTarget);
        });

        await Pair.SyncTicks(targetDelta: 3);
        await Pair.RunTicksSync(10);

        // Fire 5 shots in full-auto with server state resets happening every tick.
        await Client.WaitPost(() =>
        {
            var mouseSys = Client.System<OxydMouseHandlingSystem>();
            mouseSys.mousedDown = true;
            EnqueueClientFire(ctx, netRifle);
        });

        var clientObservedBullets = new HashSet<EntityUid>();
        var clientBulletsHitTarget = new HashSet<EntityUid>();
        var clientBulletsPhasedPast = new List<(EntityUid Uid, float X)>();

        for (var i = 0; i < 35; i++)
        {
            await StepPredictionTickAsync();
            await Client.WaitAssertion(() =>
            {
                var cTarget = CEntMan.GetEntity(netTarget);
                var xformSys = Client.System<SharedTransformSystem>();
                var query = CEntMan.EntityQueryEnumerator<OxydProjectileComponent, TransformComponent>();
                while (query.MoveNext(out var uid, out var proj, out var xform))
                {
                    if (!CEntMan.IsClientSide(uid))
                        continue;

                    clientObservedBullets.Add(uid);
                    if (proj.hits.Contains(cTarget))
                        clientBulletsHitTarget.Add(uid);

                    if (xform.MapID == ctx.Map.MapId)
                    {
                        var pos = xformSys.GetWorldPosition(xform);
                        if (pos.X > targetPos.X + 0.6f)
                            clientBulletsPhasedPast.Add((uid, pos.X));
                    }
                }
            });

            if (i == 18)
            {
                await Client.WaitPost(() =>
                {
                    var mouseSys = Client.System<OxydMouseHandlingSystem>();
                    mouseSys.mousedDown = false;
                });
            }
        }

        await Pair.RunTicksSync(20);

        Assert.That(clientObservedBullets.Count, Is.GreaterThanOrEqualTo(3),
            "Expected at least 3 client-side predicted bullets to be fired");
        Assert.That(clientBulletsPhasedPast, Is.Empty,
            "No client-side bullet should phase past MobHumanOxyd during ResetContacts/UpdateIsTouching");

        await Server.WaitAssertion(() =>
        {
            var dmgSys = Server.System<Content.Shared._Oxyd.Damage.OxydDamageSystem>();
            var totalDamage = dmgSys.GetTotalDamage(sTarget);
            Assert.That(totalDamage, Is.GreaterThan(0f),
                "Server must apply Oxyd damage to MobHumanOxyd from predicted rifle shots");
        });
    }

    [Test]
    public async Task Gun_DeferredMouseFire_SameTickWithPredictedMagEject_NeverStealsFromEjectedMag()
    {
        var ctx = await SetupPlayerAsync();

        EntityUid sRifle = default, sMag = default;
        NetEntity netRifle = default, netMag = default;
        string chamberKey = string.Empty, magStoreKey = string.Empty;
        var bullets = new NetEntity[5];

        await Server.WaitAssertion(() =>
        {
            var sPred = Server.System<OxydPredContainerSystem>();
            var sHands = Server.System<SharedHandsSystem>();

            sRifle = SEntMan.SpawnEntity("TestOxydSemiRifle", ctx.Map.GridCoords);
            var gunComp = SEntMan.GetComponent<OxydGunComponent>(sRifle);
            gunComp.safety = false;
            SEntMan.Dirty(sRifle, gunComp);

            sMag = SEntMan.SpawnEntity("TestMagCap8", ctx.Map.GridCoords);
            for (var i = 0; i < 5; i++)
            {
                var b = SEntMan.SpawnEntity("BulletOxyd", ctx.Map.GridCoords);
                Assert.That(sPred.TryInsertEntity(sMag, SharedOxydGunSystem.oxydContents, b, ContainerOpMode.Predicted), Is.True);
                bullets[i] = SEntMan.GetNetEntity(b);
            }

            var magChamber = SEntMan.GetComponent<OxydMagazineChamberComponent>(sRifle);
            chamberKey = magChamber.providers["defaultMagazine"].store;
            magStoreKey = magChamber.providers["defaultMagazine"].magstore;

            var loadEv = new GunTryLoadAmmoEvent(sMag, true, ctx.SPlayer);
            SEntMan.EventBus.RaiseLocalEvent(sRifle, ref loadEv);
            Assert.That(loadEv.handled, Is.True);

            Assert.That(sHands.TryPickup(ctx.SPlayer, sRifle, ctx.RightHand, checkActionBlocker: false), Is.True);
            netRifle = SEntMan.GetNetEntity(sRifle);
            netMag = SEntMan.GetNetEntity(sMag);
        });

        // Chamber: [B4, B3], Mag: [B0, B1, B2]
        await EnsurePredictionBufferReadyAsync();

        // Simulate GameLoop.Input raising UsingMouseDownEvent (deferred into Update!) AND Predicted RequestUseInHandEvent
        // (eject mag!) on the SAME tick before TickUpdate executes.
        await Client.WaitPost(() =>
        {
            var cRifle = CEntMan.GetEntity(netRifle);
            var xformSys = Client.System<SharedTransformSystem>();
            var clickCoords = xformSys.ToCoordinates(ctx.AimTarget);
            var mouseEv = new SyncedEntityEventArgs<UsingMouseDownEvent>
            {
                self = new UsingMouseDownEvent
                {
                    clickedOn = EntityUid.Invalid,
                    holding = new List<EntityUid> { cRifle },
                    user = ctx.CPlayer,
                    clickCoords = clickCoords,
                    activeHeld = cRifle,
                    InViewport = true,
                }
            };
            CEntMan.EventBus.RaiseLocalEvent(cRifle, mouseEv);
            mouseEv.Execute();

            // Must NOT have mutated chamber yet during Input phase — firing is deferred to ClientOxydGunSystem.Update!
            Assert.That(GetClientContainerOrder(netRifle, chamberKey), Is.EqualTo(new[] { bullets[4], bullets[3] }));

            // Same-tick Predicted eject runs BEFORE the deferred fire in Update.
            CEntMan.RaisePredictiveEvent(new RequestUseInHandEvent());
        });

        await StepPredictionTickAsync();

        // After Update runs on that tick: Mag was ejected into left hand FIRST ([B0, B1, B2] untouched!),
        // and the deferred shot consumed B4 from chamber leaving [B3] (no bullet stolen from ejected mag!).
        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientContainerOrder(netRifle, magStoreKey), Is.Empty);
            Assert.That(GetClientContainerOrder(netRifle, chamberKey), Is.EqualTo(new[] { bullets[3] }));
            Assert.That(GetClientContainerOrder(netMag, SharedOxydGunSystem.oxydContents), Is.EqualTo(new[] { bullets[0], bullets[1], bullets[2] }));
            Assert.That(Client.System<SharedHandsSystem>().GetHeldItem(ctx.CPlayer, ctx.LeftHand), Is.EqualTo(CEntMan.GetEntity(netMag)));
        });

        await Pair.RunTicksSync(15);
        await AssertContainerSyncedAsync(sRifle, netRifle, magStoreKey, Array.Empty<NetEntity>());
        await AssertContainerSyncedAsync(sRifle, netRifle, chamberKey, new[] { bullets[3] });
        await AssertContainerSyncedAsync(sMag, netMag, SharedOxydGunSystem.oxydContents, new[] { bullets[0], bullets[1], bullets[2] });
    }

    [Test]
    public async Task Gun_CrossActorServerMutation_InvalidatesShooterPendingOps_AndNeverTeleportsItem()
    {
        var ctx = await SetupPlayerAsync();

        EntityUid sRifle = default, sMag = default, sOtherPlayer = default;
        NetEntity netRifle = default, netMag = default;
        string chamberKey = string.Empty;
        var bullets = new NetEntity[5];

        await Server.WaitAssertion(() =>
        {
            var sPred = Server.System<OxydPredContainerSystem>();
            var sHands = Server.System<SharedHandsSystem>();

            sOtherPlayer = SEntMan.SpawnEntity("MobHumanOxyd", ctx.Map.GridCoords);
            sRifle = SEntMan.SpawnEntity("TestOxydSemiRifle", ctx.Map.GridCoords);
            var gunComp = SEntMan.GetComponent<OxydGunComponent>(sRifle);
            gunComp.safety = false;
            SEntMan.Dirty(sRifle, gunComp);

            sMag = SEntMan.SpawnEntity("TestMagCap8", ctx.Map.GridCoords);
            for (var i = 0; i < 5; i++)
            {
                var b = SEntMan.SpawnEntity("BulletOxyd", ctx.Map.GridCoords);
                Assert.That(sPred.TryInsertEntity(sMag, SharedOxydGunSystem.oxydContents, b, ContainerOpMode.Predicted), Is.True);
                bullets[i] = SEntMan.GetNetEntity(b);
            }

            chamberKey = SEntMan.GetComponent<OxydMagazineChamberComponent>(sRifle).providers["defaultMagazine"].store;
            var loadEv = new GunTryLoadAmmoEvent(sMag, true, ctx.SPlayer);
            SEntMan.EventBus.RaiseLocalEvent(sRifle, ref loadEv);
            Assert.That(loadEv.handled, Is.True);

            Assert.That(sHands.TryPickup(ctx.SPlayer, sRifle, ctx.RightHand, checkActionBlocker: false), Is.True);
            netRifle = SEntMan.GetNetEntity(sRifle);
            netMag = SEntMan.GetNetEntity(sMag);
        });

        // Chamber: [B4, B3], Mag: [B0, B1, B2]
        await EnsurePredictionBufferReadyAsync();

        // Client fires Shot 1 (optimistically removes B4, transfers B2 from Mag -> Chamber).
        await Client.WaitPost(() => EnqueueClientFire(ctx, netRifle));
        await StepPredictionTickAsync();

        // Before Shot 1 reconciles, Player 2 steals B2 out of Mag on server and flips safety so Shot 1 does not chamber B2.
        await Server.WaitPost(() =>
        {
            var sPred = Server.System<OxydPredContainerSystem>();
            var sHands = Server.System<SharedHandsSystem>();
            var sB2 = SEntMan.GetEntity(bullets[2]);
            var gunComp = SEntMan.GetComponent<OxydGunComponent>(sRifle);
            gunComp.safety = true;
            SEntMan.Dirty(sRifle, gunComp);

            Assert.That(sPred.TryRemoveEntity(sMag, SharedOxydGunSystem.oxydContents, sB2, ContainerOpMode.Predicted, actor: sOtherPlayer), Is.True);
            Assert.That(sHands.TryPickupAnyHand(sOtherPlayer, sB2, checkActionBlocker: false), Is.True);
        });

        // Within 8 ticks (< MaxPendingOpTicks=20), Player 1's stale PendingOps MUST be invalidated immediately
        // and B2 MUST stay in Player 2's hand (never visually teleported into Player 1's rifle chamber!).
        await Pair.RunTicksSync(8);

        await AssertContainerSyncedAsync(sMag, netMag, SharedOxydGunSystem.oxydContents, new[] { bullets[0], bullets[1] }, assertNoPendingOps: true);
        await AssertContainerSyncedAsync(sRifle, netRifle, chamberKey, new[] { bullets[4], bullets[3] }, assertNoPendingOps: true);

        await Client.WaitAssertion(() =>
        {
            var cOther = CEntMan.GetEntity(SEntMan.GetNetEntity(sOtherPlayer));
            var cB2 = CEntMan.GetEntity(bullets[2]);
            Assert.That(Client.System<SharedHandsSystem>().IsHolding(cOther, cB2, out _), Is.True, "B2 must stay in other player's hand on client");
        });
    }

    [Test]
    public async Task Gun_ReattachMonotonicOpIds_AndMultiShotRevolverBurstEmptySlot_NoDoubleRotation()
    {
        var ctx = await SetupPlayerAsync();

        EntityUid sRevolver = default;
        NetEntity netRevolver = default;
        string revStore = string.Empty;
        var bullets = new NetEntity[6];

        await Server.WaitAssertion(() =>
        {
            var sHands = Server.System<SharedHandsSystem>();
            sRevolver = SEntMan.SpawnEntity("TestOxydRevolver6", ctx.Map.GridCoords);
            var gunComp = SEntMan.GetComponent<OxydGunComponent>(sRevolver);
            gunComp.safety = false;
            SEntMan.Dirty(sRevolver, gunComp);

            revStore = SEntMan.GetComponent<OxydRevolvingChamberComponent>(sRevolver).providers["defaultRevolver"].store;
            netRevolver = SEntMan.GetNetEntity(sRevolver);

            for (var i = 0; i < 6; i++)
                bullets[i] = SEntMan.GetNetEntity(SEntMan.SpawnEntity("BulletOxyd", ctx.Map.GridCoords));

            for (var i = 0; i < 4; i++)
            {
                var loadEv = new GunTryLoadAmmoEvent(SEntMan.GetEntity(bullets[i]), true, ctx.SPlayer);
                SEntMan.EventBus.RaiseLocalEvent(sRevolver, ref loadEv);
                Assert.That(loadEv.handled, Is.True);
            }

            Assert.That(sHands.TryPickup(ctx.SPlayer, sRevolver, ctx.RightHand, checkActionBlocker: false), Is.True);
        });

        await EnsurePredictionBufferReadyAsync();

        // Part A: Fire 2 shots so server sets LastOpActor = player, LastAckedOpId >= 2.
        await Client.WaitPost(() => EnqueueClientFire(ctx, netRevolver));
        await StepPredictionTickAsync();
        await Client.WaitPost(() => EnqueueClientFire(ctx, netRevolver));
        await Pair.RunTicksSync(12);

        await AssertRevolverSlotsSyncedAsync(
            sRevolver,
            netRevolver,
            expectedIndex: 2,
            expectedSlots: new[] { NetEntity.Invalid, NetEntity.Invalid, bullets[2], bullets[3], NetEntity.Invalid, NetEntity.Invalid });

        // Detach and reattach the player to the SAME entity -> OpId MUST stay strictly above LastAckedOpId!
        await Server.WaitPost(() => Server.PlayerMan.SetAttachedEntity(ServerSession, null));
        await Pair.RunTicksSync(4);
        await Server.WaitPost(() => Server.PlayerMan.SetAttachedEntity(ServerSession, ctx.SPlayer));
        await EnsurePredictionBufferReadyAsync();

        await Client.WaitPost(() => EnqueueClientFire(ctx, netRevolver));
        await StepPredictionTickAsync();
        await Client.WaitAssertion(() =>
        {
            var cRev = CEntMan.GetEntity(netRevolver);
            var rev = CEntMan.GetComponent<OxydRevolvingChamberComponent>(cRev);
            Assert.That(rev.providers["defaultRevolver"].index, Is.EqualTo(3), "Post-reattach shot must not self-prune pending op");
            Assert.That(GetClientContainerOrder(netRevolver, revStore), Is.EqualTo(new[] { bullets[3] }));
        });

        await Pair.RunTicksSync(12);
        await AssertRevolverSlotsSyncedAsync(
            sRevolver,
            netRevolver,
            expectedIndex: 3,
            expectedSlots: new[] { NetEntity.Invalid, NetEntity.Invalid, NetEntity.Invalid, bullets[3], NetEntity.Invalid, NetEntity.Invalid });

        // Part B: Switch to TestBurst2Revolver (shots: 2). Slot 3 has B3, slot 4 is EMPTY!
        // Firing 1 burst MUST fire B3 (index 3 -> 4) AND click empty slot 4 (index 4 -> 5),
        // acking BOTH OpIds so client NEVER double-rotates to index 0 (or 6)!
        await Server.WaitPost(() =>
        {
            var gunComp = SEntMan.GetComponent<OxydGunComponent>(sRevolver);
            gunComp.selectedFiremodeIndex = 1; // TestBurst2Revolver
            SEntMan.Dirty(sRevolver, gunComp);
        });
        await EnsurePredictionBufferReadyAsync();

        await Client.WaitPost(() => EnqueueClientFire(ctx, netRevolver));
        await StepPredictionTickAsync();

        for (var i = 0; i < 10; i++)
        {
            await StepPredictionTickAsync();
            await Client.WaitAssertion(() =>
            {
                var cRev = CEntMan.GetEntity(netRevolver);
                var rev = CEntMan.GetComponent<OxydRevolvingChamberComponent>(cRev);
                Assert.That(rev.providers["defaultRevolver"].index, Is.EqualTo(5), $"Revolver double-rotated at sync step {i}");
            });
        }

        await AssertRevolverSlotsSyncedAsync(
            sRevolver,
            netRevolver,
            expectedIndex: 5,
            expectedSlots: new[] { NetEntity.Invalid, NetEntity.Invalid, NetEntity.Invalid, NetEntity.Invalid, NetEntity.Invalid, NetEntity.Invalid });

        await Client.WaitAssertion(() =>
        {
            var cRev = CEntMan.GetEntity(netRevolver);
            Assert.That(CEntMan.GetComponent<OxydRevolvingChamberComponent>(cRev).PendingOps, Is.Empty);
        });
    }

    [Test]
    public async Task Gun_NestedMagFailedChamberTransfer_NeverTrapsBulletInMagStore()
    {
        var ctx = await SetupPlayerAsync();

        await Server.WaitAssertion(() =>
        {
            var sPred = Server.System<OxydPredContainerSystem>();
            var sCont = Server.System<SharedContainerSystem>();

            var sRifle = SEntMan.SpawnEntity("TestOxydSemiRifle", ctx.Map.GridCoords);
            var sMag = SEntMan.SpawnEntity("TestMagCap8", ctx.Map.GridCoords);
            var bullets = new EntityUid[3];
            for (var i = 0; i < 3; i++)
            {
                bullets[i] = SEntMan.SpawnEntity("BulletOxyd", ctx.Map.GridCoords);
                Assert.That(sPred.TryInsertEntity(sMag, SharedOxydGunSystem.oxydContents, bullets[i], ContainerOpMode.Predicted), Is.True);
            }

            var magChamber = SEntMan.GetComponent<OxydMagazineChamberComponent>(sRifle);
            var chamberKey = magChamber.providers["defaultMagazine"].store;
            var magStoreKey = magChamber.providers["defaultMagazine"].magstore;

            // Load mag -> chamber fills to capacity (2/2: [B2, B1]), mag retains [B0].
            var loadEv = new GunTryLoadAmmoEvent(sMag, true, ctx.SPlayer);
            SEntMan.EventBus.RaiseLocalEvent(sRifle, ref loadEv);
            Assert.That(loadEv.handled, Is.True);

            // Attempt atomic transfer of B0 into FULL chamber -> MUST fail cleanly WITHOUT trapping B0 in gun.magstore!
            var transferOk = sPred.TryTransferEntity(
                sMag,
                SharedOxydGunSystem.oxydContents,
                sRifle,
                chamberKey,
                bullets[0],
                ContainerOpMode.Predicted,
                actor: ctx.SPlayer);
            Assert.That(transferOk, Is.False);

            Assert.That(sCont.TryGetContainer(sRifle, magStoreKey, out var magStoreMirror), Is.True);
            Assert.That(magStoreMirror!.ContainedEntities.Count, Is.EqualTo(1), "gun.magstore mirror must only contain the magazine");
            Assert.That(magStoreMirror.Contains(sMag), Is.True);
            Assert.That(magStoreMirror.Contains(bullets[0]), Is.False, "Failed transfer must NEVER trap bullet in gun.magstore");

            Assert.That(sPred.GetContainer(sMag, SharedOxydGunSystem.oxydContents, out var magCont), Is.True);
            Assert.That(magCont!.contained, Is.EqualTo(new[] { bullets[0] }));
        });
    }

    [Test]
    public async Task Gun_RevolverLoadedViaBundle_FiringIntoWall_EntersDormantLingerWithoutNullspaceCrash()
    {
        var ctx = await SetupPlayerAsync();

        EntityUid sRevolver = default, sBundle = default, sWall = default;
        NetEntity netRevolver = default, netBundle = default;
        string revStore = string.Empty;
        var bullets = new NetEntity[2];

        await Server.WaitAssertion(() =>
        {
            var sHands = Server.System<SharedHandsSystem>();
            var sBundleSys = Server.System<BundleSystem>();

            sRevolver = SEntMan.SpawnEntity("WeaponOxydRevolver", ctx.Map.GridCoords);
            var gunComp = SEntMan.GetComponent<OxydGunComponent>(sRevolver);
            gunComp.safety = false;
            SEntMan.Dirty(sRevolver, gunComp);
            revStore = SEntMan.GetComponent<OxydRevolvingChamberComponent>(sRevolver).providers["defaultRevolver"].store;

            var b0 = SEntMan.SpawnEntity("BulletOxyd", ctx.Map.GridCoords);
            var b1 = SEntMan.SpawnEntity("BulletOxyd", ctx.Map.GridCoords);
            bullets[0] = SEntMan.GetNetEntity(b0);
            bullets[1] = SEntMan.GetNetEntity(b1);

            sBundle = sBundleSys.CreateBundle((b0, SEntMan.GetComponent<BundableComponent>(b0)), ctx.SPlayer);
            Assert.That(sBundle, Is.Not.EqualTo(EntityUid.Invalid));
            Assert.That(
                sBundleSys.TryMerge(
                    (b1, SEntMan.GetComponent<BundableComponent>(b1)),
                    (sBundle, SEntMan.GetComponent<BundleComponent>(sBundle)),
                    ctx.SPlayer),
                Is.True);

            // Spawn a static BulletImpassable wall 2m ahead along the aim ray (+X).
            var wallCoords = new MapCoordinates(ctx.Map.MapCoords.Position + new Vector2(2f, 0f), ctx.Map.MapId);
            sWall = SEntMan.SpawnEntity("TestOxydSolidWall", wallCoords);

            Assert.That(sHands.TryPickup(ctx.SPlayer, sRevolver, ctx.RightHand, checkActionBlocker: false), Is.True);
            Assert.That(sHands.TryPickup(ctx.SPlayer, sBundle, ctx.LeftHand, checkActionBlocker: false), Is.True);
            sHands.SetActiveHand(ctx.SPlayer, ctx.LeftHand);

            netRevolver = SEntMan.GetNetEntity(sRevolver);
            netBundle = SEntMan.GetNetEntity(sBundle);
        });

        await EnsurePredictionBufferReadyAsync();

        // Load both bullets from the bundle into WeaponOxydRevolver via predicted InteractUsing.
        await Client.WaitPost(() =>
        {
            CEntMan.RaisePredictiveEvent(new RequestHandInteractUsingEvent(ctx.RightHand));
            CEntMan.RaisePredictiveEvent(new RequestHandInteractUsingEvent(ctx.RightHand));
            CEntMan.RaisePredictiveEvent(new RequestSetHandEvent(ctx.RightHand));
        });

        await Pair.RunTicksSync(12);
        await AssertContainerSyncedAsync(sRevolver, netRevolver, revStore, new[] { bullets[0], bullets[1] });
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.Deleted(sBundle), Is.True, "Emptied bundle should have been deleted");
            Assert.That(SEntMan.Deleted(sWall), Is.False);
        });

        // Fire WeaponOxydRevolver straight at the wall (live physics StartCollide -> EnterDormantLinger).
        await Client.WaitPost(() => EnqueueClientFire(ctx, netRevolver));

        var observedDormant = false;
        EntityUid dormantBullet = EntityUid.Invalid;
        for (var i = 0; i < 20; i++)
        {
            await Pair.RunTicksSync(1);
            await Server.WaitAssertion(() =>
            {
                var query = SEntMan.EntityQueryEnumerator<DormantOxydProjectileComponent, ServerOxydProjectileClaimComponent, TransformComponent, PhysicsComponent>();
                while (query.MoveNext(out var uid, out _, out var claim, out var xform, out var phys))
                {
                    if (claim.Shooter != ctx.SPlayer)
                        continue;

                    observedDormant = true;
                    dormantBullet = uid;
                    Assert.That(xform.MapID, Is.EqualTo(MapId.Nullspace), "Dormant bullet must be detached into Nullspace");
                    Assert.That(xform.ParentUid, Is.EqualTo(EntityUid.Invalid), "Dormant bullet must have no parent");
                    Assert.That(phys.CanCollide, Is.False, "Dormant bullet must not collide");
                    Assert.That(SEntMan.HasComponent<ActiveOxydProjectileComponent>(uid), Is.False);
                    Assert.That(claim.WallStopPosition, Is.Not.Null);
                }
            });

            if (observedDormant)
                break;
        }

        Assert.That(observedDormant, Is.True, "Server bullet fired from bundle-loaded WeaponOxydRevolver into a wall must enter dormant linger cleanly");

        // Advance past the lag-comp linger window and confirm dormant bullet is cleaned up & unregistered.
        await Pair.RunTicksSync(30);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.Deleted(dormantBullet), Is.True, "Dormant bullet should be deleted after linger expiry");
            if (SEntMan.TryGetComponent<ServerOxydShooterProjectilesComponent>(ctx.SPlayer, out var shooterProjs))
                Assert.That(shooterProjs.Projectiles.Count, Is.EqualTo(0), "Expired bullet must be removed from shooter projectile tracking");
        });

        // Also verify warp-time wall stop (while bullet is still in Nullspace prior to processProjectiles) never throws.
        await Server.WaitAssertion(() =>
        {
            var projSys = Server.System<ServerOxydProjectileSystem>();
            var timing = Server.ResolveDependency<IGameTiming>();

            var b = SEntMan.SpawnEntity("ProjectileOxyd", MapCoordinates.Nullspace);
            var projComp = SEntMan.EnsureComponent<OxydProjectileComponent>(b);
            projComp.shotBy = ctx.SPlayer;
            projComp.firedFrom = sRevolver;
            projComp.ClientProjectileId = 99999u;
            projComp.TargetLimb = OxydLimb.Chest;
            projComp.initialPosition = new MapCoordinates(ctx.Map.MapCoords.Position + new Vector2(0.5f, 0f), ctx.Map.MapId);
            projComp.initialMovement = new Vector2(20f, 0f);

            var claim = SEntMan.EnsureComponent<ServerOxydProjectileClaimComponent>(b);
            claim.Shooter = ctx.SPlayer;
            claim.ClientProjectileId = 99999u;
            claim.FiredServerTick = timing.CurTick;
            claim.SpawnPosition = projComp.initialPosition;

            projSys.LaunchWarpedProjectiles(new[] { new Entity<OxydProjectileComponent>(b, projComp) }, ticksBehind: 6, immediateHitscanClaims: null);

            Assert.That(SEntMan.HasComponent<DormantOxydProjectileComponent>(b), Is.True, "Warp wall-stop must enter dormant linger cleanly");
            var xform = SEntMan.GetComponent<TransformComponent>(b);
            Assert.That(xform.MapID, Is.EqualTo(MapId.Nullspace));
            Assert.That(xform.ParentUid, Is.EqualTo(EntityUid.Invalid));
        });
    }

    private async Task AssertRevolverSlotsSyncedAsync(
        EntityUid sRevolver,
        NetEntity netRevolver,
        int expectedIndex,
        NetEntity[] expectedSlots)
    {
        await Server.WaitAssertion(() =>
        {
            var rev = SEntMan.GetComponent<OxydRevolvingChamberComponent>(sRevolver);
            var data = rev.providers["defaultRevolver"];
            Assert.That(data.index, Is.EqualTo(expectedIndex), "Server revolver cylinder index mismatch");
            var actual = data.loaded.Select(e => e == EntityUid.Invalid ? NetEntity.Invalid : SEntMan.GetNetEntity(e)).ToArray();
            Assert.That(actual, Is.EqualTo(expectedSlots), "Server revolver slots mismatch");
        });

        await Client.WaitAssertion(() =>
        {
            var cRev = CEntMan.GetEntity(netRevolver);
            var rev = CEntMan.GetComponent<OxydRevolvingChamberComponent>(cRev);
            var data = rev.providers["defaultRevolver"];
            Assert.That(data.index, Is.EqualTo(expectedIndex), "Client revolver cylinder index mismatch");
            var actual = data.loaded.Select(e => e == EntityUid.Invalid ? NetEntity.Invalid : CEntMan.GetNetEntity(e)).ToArray();
            Assert.That(actual, Is.EqualTo(expectedSlots), "Client revolver slots mismatch");
        });
    }

    /// <summary>
    /// Helper system that triggers <see cref="ClientOxydGunSystem.DoInterpret"/> inside genuine client
    /// simulation ticks (where InPrediction &amp;&amp; IsFirstTimePredicted match live input firing).
    /// </summary>
    public sealed partial class TestClientGunFireTriggerSystem : EntitySystem
    {
        [Dependency] private IGameTiming _timing = default!;

        public readonly Queue<(EntityUid Gun, EntityUid Shooter, MapCoordinates Target)> PendingFires = new();

        public override void Initialize()
        {
            base.Initialize();
            UpdatesAfter.Add(typeof(OxydPredContainerSystem));
            UpdatesBefore.Add(typeof(SharedOxydGunSystem));
        }

        public override void Update(float frameTime)
        {
            base.Update(frameTime);
            if (!_timing.IsFirstTimePredicted || PendingFires.Count == 0)
                return;

            if (!EntityManager.TrySystem<ClientOxydGunSystem>(out var clientGuns))
            {
                PendingFires.Clear();
                return;
            }

            while (PendingFires.TryDequeue(out var req))
            {
                if (TerminatingOrDeleted(req.Gun) || TerminatingOrDeleted(req.Shooter))
                    continue;
                if (!TryComp<OxydGunComponent>(req.Gun, out var gunComp))
                    continue;

                var mouseData = EnsureComp<OxydMouseDataComponent>(req.Shooter);
                mouseData.mouseMap = req.Target;
                clientGuns.DoInterpret((req.Gun, gunComp), req.Shooter);
            }
        }
    }
}
