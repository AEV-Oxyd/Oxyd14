#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Content.Client._Oxyd.Framework.Bundle;
using Content.IntegrationTests.Fixtures;
using Content.IntegrationTests.Fixtures.Attributes;
using Content.Shared;
using Content.Shared._Oxyd.Framework.Bundles;
using Content.Shared._Oxyd.Limbs;
using Content.Shared._Oxyd.OxydGunSystem;
using Content.Shared.CCVar;
using Content.Shared.Hands;
using Content.Shared.Hands.Components;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction;
using Content.Shared.Item;
using Content.Shared.Mind;
using Content.Shared.Players;
using Robust.Client.GameObjects;
using Robust.Client.Player;
using Robust.Client.Timing;
using Robust.Shared.Configuration;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Timing;
using Robust.UnitTesting;

namespace Content.IntegrationTests.Tests._Oxyd;

/// <summary>
/// Comprehensive client+server prediction, rapid faster-than-tick-sync insertion,
/// hand-swapping/reordering, misprediction recovery, and cross-container tests for Oxyd Bundles.
/// </summary>
[TestFixture]
public sealed class OxydBundlePredictionIntegrationTests : GameTest
{
    public override PoolSettings PoolSettings => new()
    {
        Connected = true,
        Dirty = true,
    };

    [TestPrototypes]
    private const string TestPrototypes = @"
- type: BundleGroup
  id: TestSmallBundleGroup
  volume: 10
  size: Small
  components:
  - type: BundleGenericInteraction

- type: BundleGroup
  id: TestMediumBundleGroup
  volume: 25
  size: Small
  components:
  - type: BundleGenericInteraction

- type: entity
  parent: BaseItem
  id: TestBundableFive
  name: test bundable 5
  components:
  - type: Sprite
    sprite: Objects/Weapons/Guns/Projectiles/projectiles2.rsi
    state: slug
  - type: Item
    size: Small
  - type: Bundable
    group: TestSmallBundleGroup
    volume: 5

- type: entity
  parent: BaseItem
  id: TestBundableMedFive
  name: test medium bundable 5
  components:
  - type: Sprite
    sprite: Objects/Weapons/Guns/Projectiles/projectiles2.rsi
    state: slug
  - type: Item
    size: Small
  - type: Bundable
    group: TestMediumBundleGroup
    volume: 5

- type: entity
  parent: BaseItem
  id: TestEmptyMag6
  name: test empty mag 6
  components:
  - type: Sprite
    sprite: Objects/Weapons/Guns/Ammunition/Magazine/Pistol/pistol_mag.rsi
    state: base
  - type: Item
    size: Small
  - type: OxydMagazine
    capacity: 6
  - type: ContainerContainer
    containers:
      storagebase: !type:Container
        ents: []
";

    private sealed class TestContext
    {
        public required TestMapData Map;
        public EntityUid SPlayer;
        public EntityUid CPlayer;
        public NetEntity NetPlayer;
        public string RightHand = string.Empty;
        public string LeftHand = string.Empty;
    }

    private async Task<TestContext> SetupPlayerAsync()
    {
        var map = await Pair.CreateTestMap();
        var sCfg = Server.ResolveDependency<IConfigurationManager>();
        var sHands = Server.System<SharedHandsSystem>();
        var sMind = Server.System<SharedMindSystem>();

        var ctx = new TestContext { Map = map };

        await Server.WaitPost(() =>
        {
            sCfg.SetCVar(CCVars.InteractionRateLimitCount, 100);
            sMind.WipeMind(ServerSession!.ContentData()?.Mind);
            ctx.SPlayer = SEntMan.SpawnEntity("MobHumanOxyd", map.GridCoords);
            ctx.NetPlayer = SEntMan.GetNetEntity(ctx.SPlayer);
            Server.PlayerMan.SetAttachedEntity(ServerSession, ctx.SPlayer);

            var hands = SEntMan.GetComponent<HandsComponent>(ctx.SPlayer);
            var handNames = hands.SortedHands.ToList();
            Assert.That(handNames.Count, Is.GreaterThanOrEqualTo(2), "MobHumanOxyd must have at least 2 hands.");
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

    private async Task<(EntityUid SBundle, NetEntity NetBundle)> SpawnSeededBundleAsync(
        TestContext ctx,
        string seedItemProto,
        bool placeInRightHand = true)
    {
        EntityUid sBundle = default;
        NetEntity netBundle = default;
        var sBundles = Server.System<BundleSystem>();
        var sHands = Server.System<SharedHandsSystem>();

        await Server.WaitAssertion(() =>
        {
            var seed = SEntMan.SpawnEntity(seedItemProto, ctx.Map.GridCoords);
            var bundable = SEntMan.GetComponent<BundableComponent>(seed);
            sBundle = sBundles.CreateBundle((seed, bundable), ctx.SPlayer);
            Assert.That(sBundle, Is.Not.EqualTo(EntityUid.Invalid));
            if (placeInRightHand)
                Assert.That(sHands.TryPickup(ctx.SPlayer, sBundle, ctx.RightHand, checkActionBlocker: false), Is.True);
            netBundle = SEntMan.GetNetEntity(sBundle);
        });

        await Pair.RunTicksSync(6);
        return (sBundle, netBundle);
    }

    private NetEntity[] GetServerBundleOrder(EntityUid sBundle)
    {
        var sPred = Server.System<OxydPredContainerSystem>();
        Assert.That(sPred.GetContainer(sBundle, BundleSystem.storeKey, out var cont), Is.True);
        return cont!.netContained.ToArray();
    }

    private NetEntity[] GetClientBundleOrder(NetEntity netBundle)
    {
        var cPred = Client.System<OxydPredContainerSystem>();
        var cBundle = CEntMan.GetEntity(netBundle);
        Assert.That(cPred.GetContainer(cBundle, BundleSystem.storeKey, out var cont), Is.True);
        return cont!.netContained.ToArray();
    }

    private async Task AssertBundleSyncedAsync(EntityUid sBundle, NetEntity netBundle, NetEntity[] expectedOrder, int expectedVolume)
    {
        await Server.WaitAssertion(() =>
        {
            var sPred = Server.System<OxydPredContainerSystem>();
            var sContSys = Server.System<SharedContainerSystem>();
            Assert.That(sPred.GetContainer(sBundle, BundleSystem.storeKey, out var sCont), Is.True);
            Assert.That(sCont!.netContained.ToArray(), Is.EqualTo(expectedOrder), "Server bundle order mismatch");

            Assert.That(sContSys.TryGetContainer(sBundle, BundleSystem.storeKey, out var mirror), Is.True);
            Assert.That(mirror!.ContainedEntities.Count, Is.EqualTo(expectedOrder.Length), "Server ContainerManager mirror count mismatch");
            foreach (var uid in sCont.contained)
                Assert.That(mirror.Contains(uid), Is.True, "Server OxydContainer item missing from mirror Container");

            var sComp = SEntMan.GetComponent<BundleComponent>(sBundle);
            Assert.That(sComp.usedVolume, Is.EqualTo(expectedVolume), "Server bundle usedVolume mismatch");
        });

        await Client.WaitAssertion(() =>
        {
            var cPred = Client.System<OxydPredContainerSystem>();
            var cContSys = Client.System<SharedContainerSystem>();
            var cBundle = CEntMan.GetEntity(netBundle);
            Assert.That(cPred.GetContainer(cBundle, BundleSystem.storeKey, out var cCont), Is.True);
            Assert.That(cCont!.netContained.ToArray(), Is.EqualTo(expectedOrder), "Client bundle order mismatch");

            Assert.That(cContSys.TryGetContainer(cBundle, BundleSystem.storeKey, out var mirror), Is.True);
            Assert.That(mirror!.ContainedEntities.Count, Is.EqualTo(expectedOrder.Length), "Client ContainerManager mirror count mismatch");
            foreach (var uid in cCont.contained)
                Assert.That(mirror.Contains(uid), Is.True, "Client OxydContainer item missing from mirror Container");

            var cComp = CEntMan.GetComponent<BundleComponent>(cBundle);
            Assert.That(cComp.usedVolume, Is.EqualTo(expectedVolume), "Client bundle usedVolume mismatch");
            Assert.That(cCont.pendingOps, Is.Empty, "Predicted bundle should never accumulate Optimistic pendingOps");
        });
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

    [Test]
    public async Task Bundle_RapidSameTickAndConsecutiveTickInserts_FasterThanTickSync_MatchOrderAndVolume()
    {
        var ctx = await SetupPlayerAsync();
        var (sBundle, netBundle) = await SpawnSeededBundleAsync(ctx, "TestBundableMedFive", placeInRightHand: true);

        NetEntity seedNet = default;
        var items = new NetEntity[4];
        await Server.WaitAssertion(() =>
        {
            seedNet = GetServerBundleOrder(sBundle)[0];
            for (var i = 0; i < items.Length; i++)
            {
                var ent = SEntMan.SpawnEntity("TestBundableMedFive", ctx.Map.GridCoords);
                items[i] = SEntMan.GetNetEntity(ent);
            }
        });

        await EnsurePredictionBufferReadyAsync();

        var expectedAfterTwo = new[] { seedNet, items[0], items[1] };
        var expectedAfterThree = new[] { seedNet, items[0], items[1], items[2] };
        var expectedAll = new[] { seedNet, items[0], items[1], items[2], items[3] };

        // Same-tick burst: insert items[0] and items[1] in the EXACT SAME client tick before server sees either.
        await Client.WaitPost(() =>
        {
            RaiseClientUseOnTarget(items[0]);
            RaiseClientUseOnTarget(items[1]);
        });

        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientBundleOrder(netBundle), Is.EqualTo(expectedAfterTwo));
            Assert.That(CEntMan.GetComponent<BundleComponent>(CEntMan.GetEntity(netBundle)).usedVolume, Is.EqualTo(15));
        });

        // Server has NOT processed the burst yet — verify server still only has the seed item.
        await Server.WaitAssertion(() =>
        {
            Assert.That(GetServerBundleOrder(sBundle), Is.EqualTo(new[] { seedNet }));
        });

        // Next tick: advance 1 server tick (still before burst arrives) + 1 client tick (triggers rollback & replay!),
        // then immediately insert items[2] while items[0..1] are still unconfirmed.
        await StepPredictionTickAsync();

        await Server.WaitAssertion(() =>
        {
            Assert.That(GetServerBundleOrder(sBundle), Is.EqualTo(new[] { seedNet }), "Server should not have executed T0 burst yet");
        });

        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientBundleOrder(netBundle), Is.EqualTo(expectedAfterTwo), "Client lost predicted items on rollback/replay");
        });

        await Client.WaitPost(() => RaiseClientUseOnTarget(items[2]));

        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientBundleOrder(netBundle), Is.EqualTo(expectedAfterThree));
            Assert.That(CEntMan.GetComponent<BundleComponent>(CEntMan.GetEntity(netBundle)).usedVolume, Is.EqualTo(20));
        });

        // Another consecutive tick before server catches up: insert items[3].
        await StepPredictionTickAsync();
        await Client.WaitPost(() => RaiseClientUseOnTarget(items[3]));

        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientBundleOrder(netBundle), Is.EqualTo(expectedAll));
            Assert.That(CEntMan.GetComponent<BundleComponent>(CEntMan.GetEntity(netBundle)).usedVolume, Is.EqualTo(25));
        });

        // Step server & client to full reconciliation and verify zero flicker and exact visual layer bake.
        await Pair.RunTicksSync(12);
        await AssertBundleSyncedAsync(sBundle, netBundle, expectedAll, expectedVolume: 25);

        await Client.WaitAssertion(() =>
        {
            var cBundle = CEntMan.GetEntity(netBundle);
            var spriteSys = Client.System<SpriteSystem>();
            var sprite = CEntMan.GetComponent<SpriteComponent>(cBundle);
            Client.System<BundleVisualiserSystem>().FrameUpdate(0.016f);

            var managedLayers = 0;
            while (spriteSys.TryGetLayer((cBundle, sprite), $"bundle_layer_{managedLayers}", out _, false))
                managedLayers++;

            Assert.That(managedLayers, Is.EqualTo(5), "BundleVisualiserSystem should bake one sprite layer per contained bundable");
        });
    }

    [Test]
    public async Task Bundle_RapidHandSwapAndOffhandInserts_WithExtractAndReinsertReordering()
    {
        var ctx = await SetupPlayerAsync();
        var (sBundle, netBundle) = await SpawnSeededBundleAsync(ctx, "TestBundableMedFive", placeInRightHand: true);

        NetEntity itemA = default;
        NetEntity itemB = default;
        NetEntity itemC = default;
        await Server.WaitAssertion(() =>
        {
            var sBundles = Server.System<BundleSystem>();
            itemA = GetServerBundleOrder(sBundle)[0];

            var bEnt = SEntMan.SpawnEntity("TestBundableMedFive", ctx.Map.GridCoords);
            var cEnt = SEntMan.SpawnEntity("TestBundableMedFive", ctx.Map.GridCoords);
            Assert.That(sBundles.TryMerge((bEnt, SEntMan.GetComponent<BundableComponent>(bEnt)), (sBundle, SEntMan.GetComponent<BundleComponent>(sBundle))), Is.True);
            Assert.That(sBundles.TryMerge((cEnt, SEntMan.GetComponent<BundableComponent>(cEnt)), (sBundle, SEntMan.GetComponent<BundleComponent>(sBundle))), Is.True);
            itemB = SEntMan.GetNetEntity(bEnt);
            itemC = SEntMan.GetNetEntity(cEnt);
        });

        await EnsurePredictionBufferReadyAsync();
        await AssertBundleSyncedAsync(sBundle, netBundle, new[] { itemA, itemB, itemC }, expectedVolume: 15);

        // Faster-than-tick-sync reordering sequence across hands:
        // Tick T0: UseInHand on Bundle (right hand) -> FIFO extracts itemA into empty left hand -> bundle = [B, C]
        await Client.WaitPost(() =>
        {
            CEntMan.RaisePredictiveEvent(new RequestUseInHandEvent());
        });

        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientBundleOrder(netBundle), Is.EqualTo(new[] { itemB, itemC }));
            var cHands = Client.System<SharedHandsSystem>();
            var leftHeld = cHands.GetHeldItem(ctx.CPlayer, ctx.LeftHand);
            Assert.That(leftHeld, Is.EqualTo(CEntMan.GetEntity(itemA)));
        });

        // Tick T1 (before server processes T0): Switch active hand to left (holding itemA) and use itemA on Bundle in right hand!
        // Re-inserts itemA at the end -> bundle = [B, C, A], left hand empty again!
        await StepPredictionTickAsync();
        await Client.WaitPost(() =>
        {
            CEntMan.RaisePredictiveEvent(new RequestSetHandEvent(ctx.LeftHand));
            CEntMan.RaisePredictiveEvent(new RequestHandInteractUsingEvent(ctx.RightHand));
        });

        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientBundleOrder(netBundle), Is.EqualTo(new[] { itemB, itemC, itemA }));
            var cHands = Client.System<SharedHandsSystem>();
            Assert.That(cHands.GetHeldItem(ctx.CPlayer, ctx.LeftHand), Is.Null);
        });

        // Tick T2 (still before server catches up): Switch back to right hand (holding Bundle) and extract again -> FIFO pops itemB!
        // Final expected order: [C, A], left hand holds itemB!
        await StepPredictionTickAsync();
        await Client.WaitPost(() =>
        {
            CEntMan.RaisePredictiveEvent(new RequestSetHandEvent(ctx.RightHand));
            CEntMan.RaisePredictiveEvent(new RequestUseInHandEvent());
        });

        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientBundleOrder(netBundle), Is.EqualTo(new[] { itemC, itemA }));
            var cHands = Client.System<SharedHandsSystem>();
            Assert.That(cHands.GetHeldItem(ctx.CPlayer, ctx.LeftHand), Is.EqualTo(CEntMan.GetEntity(itemB)));
        });

        // Sync completely and verify both client & server agree on reordered bundle AND both hands.
        await Pair.RunTicksSync(12);
        await AssertBundleSyncedAsync(sBundle, netBundle, new[] { itemC, itemA }, expectedVolume: 10);

        await Server.WaitAssertion(() =>
        {
            var sHands = Server.System<SharedHandsSystem>();
            Assert.That(sHands.GetActiveItem(ctx.SPlayer), Is.EqualTo(sBundle));
            Assert.That(sHands.GetHeldItem(ctx.SPlayer, ctx.LeftHand), Is.EqualTo(SEntMan.GetEntity(itemB)));
        });

        await Client.WaitAssertion(() =>
        {
            var cHands = Client.System<SharedHandsSystem>();
            Assert.That(cHands.GetActiveItem(ctx.CPlayer), Is.EqualTo(CEntMan.GetEntity(netBundle)));
            Assert.That(cHands.GetHeldItem(ctx.CPlayer, ctx.LeftHand), Is.EqualTo(CEntMan.GetEntity(itemB)));
        });
    }

    [Test]
    public async Task Bundle_CapacityOverflow_AndMidSequenceMispredictionRecovery()
    {
        var ctx = await SetupPlayerAsync();
        // TestSmallBundleGroup has volume 10; each TestBundableFive has volume 5 -> max 2 items total.
        // Start with seed (vol 5): only ONE more item fits!
        // Client spams I1, I2, I3 faster than tick sync:
        // Client predicts [seed, I1] (I2, I3 overflow-rejected).
        // Server moves I1 out of reach before T0 arrives -> I1 fails, I2 succeeds, I3 overflows -> Server = [seed, I2]!
        var (sBundle, netBundle) = await SpawnSeededBundleAsync(ctx, "TestBundableFive", placeInRightHand: true);

        NetEntity seedNet = default;
        EntityUid sItem1 = default;
        EntityUid sItem2 = default;
        EntityUid sItem3 = default;
        NetEntity net1 = default, net2 = default, net3 = default;

        await Server.WaitAssertion(() =>
        {
            seedNet = GetServerBundleOrder(sBundle)[0];
            sItem1 = SEntMan.SpawnEntity("TestBundableFive", ctx.Map.GridCoords);
            sItem2 = SEntMan.SpawnEntity("TestBundableFive", ctx.Map.GridCoords);
            sItem3 = SEntMan.SpawnEntity("TestBundableFive", ctx.Map.GridCoords);
            net1 = SEntMan.GetNetEntity(sItem1);
            net2 = SEntMan.GetNetEntity(sItem2);
            net3 = SEntMan.GetNetEntity(sItem3);
        });

        await EnsurePredictionBufferReadyAsync();

        // Server silently teleports item1 far out of interaction reach BEFORE client's tick arrives
        // (simulating another player grabbing item1 right before our packet reaches server).
        await Server.WaitPost(() =>
        {
            var xform = Server.System<SharedTransformSystem>();
            xform.SetWorldPosition(sItem1, xform.GetWorldPosition(sItem1) + new Vector2(50f, 0f));
        });

        // Client has NOT received the server update yet — rapidly clicks I1, I2, I3 faster than tick sync!
        await Client.WaitPost(() => RaiseClientUseOnTarget(net1));

        await Client.WaitAssertion(() =>
        {
            // Client optimistically predicted [seed, I1] (now full at 10/10).
            Assert.That(GetClientBundleOrder(netBundle), Is.EqualTo(new[] { seedNet, net1 }));
            Assert.That(CEntMan.GetComponent<BundleComponent>(CEntMan.GetEntity(netBundle)).usedVolume, Is.EqualTo(10));
        });

        await StepPredictionTickAsync();
        await Client.WaitPost(() => RaiseClientUseOnTarget(net2));
        await StepPredictionTickAsync();
        await Client.WaitPost(() => RaiseClientUseOnTarget(net3));

        // Now let server & client reconcile completely:
        // Server rejects I1 (out of reach), accepts I2 (5+5=10), rejects I3 (full) -> [seed, I2]!
        await Pair.RunTicksSync(15);
        await AssertBundleSyncedAsync(sBundle, netBundle, new[] { seedNet, net2 }, expectedVolume: 10);

        await Server.WaitAssertion(() =>
        {
            var sCont = Server.System<SharedContainerSystem>();
            Assert.That(sCont.IsEntityInContainer(sItem1), Is.False);
            Assert.That(sCont.IsEntityInContainer(sItem2), Is.True);
            Assert.That(sCont.IsEntityInContainer(sItem3), Is.False);
        });
    }

    [Test]
    public async Task Bundle_BundleToBundlePartialAndFullMerge_SelfGuard_AndEmptyBundleDeletion()
    {
        var ctx = await SetupPlayerAsync();
        // Bundle A (held in right hand): TestSmallBundleGroup (vol 10), starts with 1 item [A1] (5/10).
        // Bundle B (on ground): TestSmallBundleGroup (vol 10), has 2 items [B1, B2] (10/10).
        var (sBundleA, netBundleA) = await SpawnSeededBundleAsync(ctx, "TestBundableFive", placeInRightHand: true);

        EntityUid sBundleB = default;
        NetEntity netBundleB = default;
        NetEntity a1 = default, b1 = default, b2 = default;

        await Server.WaitAssertion(() =>
        {
            var sBundles = Server.System<BundleSystem>();
            a1 = GetServerBundleOrder(sBundleA)[0];

            var entB1 = SEntMan.SpawnEntity("TestBundableFive", ctx.Map.GridCoords);
            var entB2 = SEntMan.SpawnEntity("TestBundableFive", ctx.Map.GridCoords);
            sBundleB = sBundles.CreateBundle((entB1, SEntMan.GetComponent<BundableComponent>(entB1)), ctx.SPlayer);
            Assert.That(sBundles.TryMerge((entB2, SEntMan.GetComponent<BundableComponent>(entB2)), (sBundleB, SEntMan.GetComponent<BundleComponent>(sBundleB))), Is.True);
            netBundleB = SEntMan.GetNetEntity(sBundleB);
            b1 = SEntMan.GetNetEntity(entB1);
            b2 = SEntMan.GetNetEntity(entB2);

            // 1. Self-target AfterInteractEvent on Bundle A must NOT reorder, corrupt, or delete Bundle A.
            var selfEv = new Content.Shared.Interaction.AfterInteractEvent(ctx.SPlayer, sBundleA, sBundleA, ctx.Map.GridCoords, true);
            SEntMan.EventBus.RaiseLocalEvent(sBundleA, selfEv);
            Assert.That(selfEv.Handled, Is.False);
            Assert.That(GetServerBundleOrder(sBundleA), Is.EqualTo(new[] { a1 }));
        });

        await EnsurePredictionBufferReadyAsync();

        // 2. Rapid sequence faster than tick sync:
        //    Tick T0: Use Bundle A on Bundle B -> partial merge transfers ONLY B1 (A becomes [A1, B1] 10/10, B retains [B2] 5/10).
        //    Tick T1: UseInHand on Bundle A -> FIFO extracts A1 into left hand (A becomes [B1] 5/10).
        //    Tick T2: Use Bundle A on Bundle B -> transfers remaining B2 (A becomes [B1, B2] 10/10), Bundle B becomes empty and QueueDel'd!
        //    Tick T2 (same tick duplicate click!): Click Bundle B again while queued for deletion -> safe no-op!
        await Client.WaitPost(() => RaiseClientUseOnTarget(netBundleB));
        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientBundleOrder(netBundleA), Is.EqualTo(new[] { a1, b1 }));
            Assert.That(GetClientBundleOrder(netBundleB), Is.EqualTo(new[] { b2 }));
        });

        await StepPredictionTickAsync();
        await Client.WaitPost(() => CEntMan.RaisePredictiveEvent(new RequestUseInHandEvent()));

        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientBundleOrder(netBundleA), Is.EqualTo(new[] { b1 }));
            Assert.That(Client.System<SharedHandsSystem>().GetHeldItem(ctx.CPlayer, ctx.LeftHand), Is.EqualTo(CEntMan.GetEntity(a1)));
        });

        await StepPredictionTickAsync();
        await Client.WaitPost(() =>
        {
            RaiseClientUseOnTarget(netBundleB);
            RaiseClientUseOnTarget(netBundleB); // Duplicate click on emptied bundle in same tick.
        });

        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientBundleOrder(netBundleA), Is.EqualTo(new[] { b1, b2 }));
        });

        await Pair.RunTicksSync(12);
        await AssertBundleSyncedAsync(sBundleA, netBundleA, new[] { b1, b2 }, expectedVolume: 10);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.Deleted(sBundleB), Is.True, "Emptied source bundle B must be deleted on server");
        });
        await Client.WaitAssertion(() =>
        {
            Assert.That(CEntMan.TryGetEntity(netBundleB, out var cb) && !CEntMan.Deleted(cb), Is.False, "Emptied source bundle B must be deleted on client");
        });

        // 3. Test extracting the LAST item from a 1-item bundle with server-side misprediction recovery:
        //    Drop A1, remove B1 on server so A only has [B2], then block UseInHand on server by filling left hand on server
        //    before client's UseInHand arrives -> client predicts QueueDel(BundleA), then rolls back cleanly when server rejects!
        await Server.WaitPost(() =>
        {
            var sHands = Server.System<SharedHandsSystem>();
            var sBundles = Server.System<BundleSystem>();
            sHands.TryDrop(ctx.SPlayer, ctx.LeftHand, checkActionBlocker: false);
            var b1Ent = SEntMan.GetEntity(b1);
            sBundles.RemoveFromBundle((sBundleA, SEntMan.GetComponent<BundleComponent>(sBundleA)), (b1Ent, SEntMan.GetComponent<BundableComponent>(b1Ent)));
        });
        await EnsurePredictionBufferReadyAsync();
        await AssertBundleSyncedAsync(sBundleA, netBundleA, new[] { b2 }, expectedVolume: 5);

        // Server silently occupies left hand with a dummy item so UseInHand on server cannot extract B2.
        await Server.WaitPost(() =>
        {
            var blocker = SEntMan.SpawnEntity("TestBundableFive", ctx.Map.GridCoords);
            Assert.That(Server.System<SharedHandsSystem>().TryPickup(ctx.SPlayer, blocker, ctx.LeftHand, checkActionBlocker: false), Is.True);
        });

        // Client still sees left hand empty -> predicts extracting B2 and deleting Bundle A!
        await Client.WaitPost(() => CEntMan.RaisePredictiveEvent(new RequestUseInHandEvent()));
        await StepPredictionTickAsync();

        // Reconcile: client MUST restore Bundle A (was predicted-detached) with [B2] intact!
        await Pair.RunTicksSync(12);
        await AssertBundleSyncedAsync(sBundleA, netBundleA, new[] { b2 }, expectedVolume: 5);
    }

    [Test]
    public async Task Bundle_TwoBundablesCreation_FollowedImmediatelyByThirdInsertBeforeSync()
    {
        var ctx = await SetupPlayerAsync();

        EntityUid sItemA = default, sItemB = default, sItemC = default;
        NetEntity netA = default, netB = default, netC = default;

        await Server.WaitAssertion(() =>
        {
            var sHands = Server.System<SharedHandsSystem>();
            sItemA = SEntMan.SpawnEntity("TestBundableMedFive", ctx.Map.GridCoords);
            sItemB = SEntMan.SpawnEntity("TestBundableMedFive", ctx.Map.GridCoords);
            sItemC = SEntMan.SpawnEntity("TestBundableMedFive", ctx.Map.GridCoords);
            Assert.That(sHands.TryPickup(ctx.SPlayer, sItemA, ctx.RightHand, checkActionBlocker: false), Is.True);
            netA = SEntMan.GetNetEntity(sItemA);
            netB = SEntMan.GetNetEntity(sItemB);
            netC = SEntMan.GetNetEntity(sItemC);
        });

        await EnsurePredictionBufferReadyAsync();

        // Tick T0: Click itemB on ground with itemA in hand (triggers server-authoritative CreateBundle -> [B, A] in right hand).
        // Tick T1 (BEFORE server sync!): Click itemC on ground -> once server creates bundle at T0, T1 runs onUseBundle and merges C -> [B, A, C]!
        await Client.WaitPost(() => RaiseClientUseOnTarget(netB));
        await StepPredictionTickAsync();
        await Client.WaitPost(() => RaiseClientUseOnTarget(netC));

        await Pair.RunTicksSync(15);

        EntityUid sCreatedBundle = default;
        NetEntity netCreatedBundle = default;
        await Server.WaitAssertion(() =>
        {
            var held = Server.System<SharedHandsSystem>().GetActiveItem(ctx.SPlayer);
            Assert.That(held, Is.Not.Null, "Player should be holding newly created bundle");
            Assert.That(SEntMan.HasComponent<BundleComponent>(held!.Value), Is.True);
            sCreatedBundle = held.Value;
            netCreatedBundle = SEntMan.GetNetEntity(sCreatedBundle);
        });

        await AssertBundleSyncedAsync(sCreatedBundle, netCreatedBundle, new[] { netB, netA, netC }, expectedVolume: 15);
    }

    [Test]
    public async Task Bundle_RapidLoadBulletsFromBundleIntoMagazine_FasterThanTickSync()
    {
        var ctx = await SetupPlayerAsync();
        // BulletOxyd has Bundable (BundleGroup, volume 5). Create a bundle of 4 distinct bullets and rapid-load into TestEmptyMag6!
        var (sBundle, netBundle) = await SpawnSeededBundleAsync(ctx, "BulletOxyd", placeInRightHand: true);

        EntityUid sMag = default;
        NetEntity netMag = default;
        var bulletOrder = new NetEntity[4];

        await Server.WaitAssertion(() =>
        {
            var sBundles = Server.System<BundleSystem>();
            bulletOrder[0] = GetServerBundleOrder(sBundle)[0];

            for (var i = 1; i < 4; i++)
            {
                var b = SEntMan.SpawnEntity("BulletOxyd", ctx.Map.GridCoords);
                Assert.That(sBundles.TryMerge((b, SEntMan.GetComponent<BundableComponent>(b)), (sBundle, SEntMan.GetComponent<BundleComponent>(sBundle))), Is.True);
                bulletOrder[i] = SEntMan.GetNetEntity(b);
            }

            sMag = SEntMan.SpawnEntity("TestEmptyMag6", ctx.Map.GridCoords);
            netMag = SEntMan.GetNetEntity(sMag);
        });

        await EnsurePredictionBufferReadyAsync();
        await AssertBundleSyncedAsync(sBundle, netBundle, bulletOrder, expectedVolume: 20);

        // Rapidly click the magazine 4 times faster than tick sync (2 in same tick + 2 in consecutive ticks)
        // using the held bundle -> cross-OxydPredContainer transfer [B0, B1, B2, B3] from Bundle -> Magazine,
        // emptying and deleting the bundle on the 4th click!
        await Client.WaitPost(() =>
        {
            RaiseClientUseOnTarget(netMag);
            RaiseClientUseOnTarget(netMag);
        });

        await Client.WaitAssertion(() =>
        {
            var cPred = Client.System<OxydPredContainerSystem>();
            Assert.That(cPred.GetContainer(CEntMan.GetEntity(netMag), SharedOxydGunSystem.oxydContents, out var magCont), Is.True);
            Assert.That(magCont!.netContained.ToArray(), Is.EqualTo(new[] { bulletOrder[0], bulletOrder[1] }));
            Assert.That(GetClientBundleOrder(netBundle), Is.EqualTo(new[] { bulletOrder[2], bulletOrder[3] }));
        });

        await StepPredictionTickAsync();
        await Client.WaitPost(() => RaiseClientUseOnTarget(netMag));

        await StepPredictionTickAsync();
        await Client.WaitPost(() => RaiseClientUseOnTarget(netMag));

        await Pair.RunTicksSync(15);

        // Verify ALL 4 bullets survived in exact FIFO order inside TestEmptyMag6 on BOTH server & client,
        // and the emptied bundle was cleanly deleted on BOTH server & client.
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.Deleted(sBundle), Is.True, "Emptied bullet bundle must be deleted on server");
            var sPred = Server.System<OxydPredContainerSystem>();
            Assert.That(sPred.GetContainer(sMag, SharedOxydGunSystem.oxydContents, out var sMagCont), Is.True);
            Assert.That(sMagCont!.netContained.ToArray(), Is.EqualTo(bulletOrder));
            foreach (var b in sMagCont.contained)
                Assert.That(SEntMan.Deleted(b), Is.False, "Transferred bullet must NOT be deleted when bundle deletes");
        });

        await Client.WaitAssertion(() =>
        {
            Assert.That(CEntMan.TryGetEntity(netBundle, out var cb) && !CEntMan.Deleted(cb), Is.False, "Emptied bullet bundle must be deleted on client");
            var cPred = Client.System<OxydPredContainerSystem>();
            Assert.That(cPred.GetContainer(CEntMan.GetEntity(netMag), SharedOxydGunSystem.oxydContents, out var cMagCont), Is.True);
            Assert.That(cMagCont!.netContained.ToArray(), Is.EqualTo(bulletOrder));
        });
    }

    [Test]
    public async Task Bundle_RapidDuplicateSameItemClicks_AndAlternatingHandInserts_NeverDuplicateOrDrift()
    {
        var ctx = await SetupPlayerAsync();
        var (sBundle, netBundle) = await SpawnSeededBundleAsync(ctx, "TestBundableMedFive", placeInRightHand: false);

        NetEntity seedNet = default;
        var items = new NetEntity[4];
        await Server.WaitAssertion(() =>
        {
            var sHands = Server.System<SharedHandsSystem>();
            seedNet = GetServerBundleOrder(sBundle)[0];
            for (var i = 0; i < 4; i++)
            {
                var ent = SEntMan.SpawnEntity("TestBundableMedFive", ctx.Map.GridCoords);
                items[i] = SEntMan.GetNetEntity(ent);
            }

            // Hold item[0] in right hand, item[1] in left hand; bundle + item[2], item[3] on ground.
            Assert.That(sHands.TryPickup(ctx.SPlayer, SEntMan.GetEntity(items[0]), ctx.RightHand, checkActionBlocker: false), Is.True);
            Assert.That(sHands.TryPickup(ctx.SPlayer, SEntMan.GetEntity(items[1]), ctx.LeftHand, checkActionBlocker: false), Is.True);
        });

        await EnsurePredictionBufferReadyAsync();

        // Tick T0: Click ground bundle TWICE with item[0] in right hand (2nd click has empty right hand -> picks up bundle!),
        // then switch to left hand (holding item[1]) and use item[1] on bundle in right hand (same tick!).
        await Client.WaitPost(() =>
        {
            RaiseClientUseOnTarget(netBundle); // inserts items[0] into ground bundle
            RaiseClientUseOnTarget(netBundle); // right hand now empty -> picks up bundle into right hand
            CEntMan.RaisePredictiveEvent(new RequestSetHandEvent(ctx.LeftHand));
            CEntMan.RaisePredictiveEvent(new RequestHandInteractUsingEvent(ctx.RightHand)); // inserts items[1] into held bundle
        });

        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientBundleOrder(netBundle), Is.EqualTo(new[] { seedNet, items[0], items[1] }));
            Assert.That(CEntMan.GetComponent<BundleComponent>(CEntMan.GetEntity(netBundle)).usedVolume, Is.EqualTo(15));
        });

        // Tick T1 (before server processes T0!): Switch to right hand (bundle) and click items[2] TWICE in the SAME tick,
        // then items[3] TWICE in the SAME tick — duplicate clicks must never duplicate entries or double-count volume!
        await StepPredictionTickAsync();
        await Client.WaitPost(() =>
        {
            CEntMan.RaisePredictiveEvent(new RequestSetHandEvent(ctx.RightHand));
            RaiseClientUseOnTarget(items[2]);
            RaiseClientUseOnTarget(items[2]);
            RaiseClientUseOnTarget(items[3]);
            RaiseClientUseOnTarget(items[3]);
        });

        var expected = new[] { seedNet, items[0], items[1], items[2], items[3] };
        await Client.WaitAssertion(() =>
        {
            Assert.That(GetClientBundleOrder(netBundle), Is.EqualTo(expected));
            Assert.That(CEntMan.GetComponent<BundleComponent>(CEntMan.GetEntity(netBundle)).usedVolume, Is.EqualTo(25));
        });

        await Pair.RunTicksSync(15);
        await AssertBundleSyncedAsync(sBundle, netBundle, expected, expectedVolume: 25);
    }

    [Test]
    public async Task Bundle_SameTickEmptyQueueDel_RejectsFollowUpInsert_NeverVaporizesItem()
    {
        var ctx = await SetupPlayerAsync();
        var (sBundle, _) = await SpawnSeededBundleAsync(ctx, "TestBundableMedFive", placeInRightHand: true);

        EntityUid sExtraItem = default;
        await Server.WaitAssertion(() =>
        {
            var sBundles = Server.System<BundleSystem>();
            var sPred = Server.System<OxydPredContainerSystem>();
            var seedNet = GetServerBundleOrder(sBundle)[0];
            var sSeed = SEntMan.GetEntity(seedNet);
            sExtraItem = SEntMan.SpawnEntity("TestBundableMedFive", ctx.Map.GridCoords);

            // Empty the bundle in this tick -> BundleSystem.OnRemove calls QueueDel(sBundle).
            sBundles.RemoveFromBundle(
                (sBundle, SEntMan.GetComponent<BundleComponent>(sBundle)),
                (sSeed, SEntMan.GetComponent<BundableComponent>(sSeed)),
                ctx.SPlayer);

            Assert.That(SEntMan.IsQueuedForDeletion(sBundle), Is.True, "Emptied bundle must be queued for deletion");

            // Same-tick follow-up insert MUST be rejected so ProcessQueueudDeletions() never vaporizes sExtraItem!
            var mergeOk = sBundles.TryMerge(
                (sExtraItem, SEntMan.GetComponent<BundableComponent>(sExtraItem)),
                (sBundle, SEntMan.GetComponent<BundleComponent>(sBundle)),
                ctx.SPlayer);
            var rawInsertOk = sPred.TryInsertEntity(
                sBundle,
                BundleSystem.storeKey,
                sExtraItem,
                ContainerOpMode.Predicted,
                actor: ctx.SPlayer);

            Assert.That(mergeOk, Is.False, "TryMerge into a queued-for-deletion bundle must fail");
            Assert.That(rawInsertOk, Is.False, "TryInsertEntity into a queued-for-deletion bundle must fail");
        });

        await Pair.RunTicksSync(4);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.Deleted(sBundle), Is.True, "Emptied bundle should be deleted after tick end");
            Assert.That(SEntMan.Deleted(sExtraItem), Is.False, "Follow-up item must NEVER be vaporized with emptied bundle");
        });
    }

    [Test]
    public async Task Bundle_RejectsOtherPlayerHeldAndAnchoredItems_AppliesGroupSize_AndPreservesBaseSpriteLayer()
    {
        var ctx = await SetupPlayerAsync();
        var (sBundle, netBundle) = await SpawnSeededBundleAsync(ctx, "TestBundableMedFive", placeInRightHand: true);

        EntityUid sOtherPlayer = default;
        EntityUid sOtherHeld = default;
        EntityUid sAnchored = default;
        NetEntity netOtherHeld = default;
        NetEntity netAnchored = default;

        await Server.WaitAssertion(() =>
        {
            var sHands = Server.System<SharedHandsSystem>();
            var sXform = Server.System<SharedTransformSystem>();

            // BundleGroup.size = Small must be applied to created bundle's ItemComponent.Size.
            var itemComp = SEntMan.GetComponent<ItemComponent>(sBundle);
            Assert.That(itemComp.Size, Is.EqualTo(new Robust.Shared.Prototypes.ProtoId<ItemSizePrototype>("Small")));

            sOtherPlayer = SEntMan.SpawnEntity("MobHumanOxyd", ctx.Map.GridCoords);
            sOtherHeld = SEntMan.SpawnEntity("TestBundableMedFive", ctx.Map.GridCoords);
            Assert.That(sHands.TryPickupAnyHand(sOtherPlayer, sOtherHeld, checkActionBlocker: false), Is.True);
            netOtherHeld = SEntMan.GetNetEntity(sOtherHeld);

            sAnchored = SEntMan.SpawnEntity("TestBundableMedFive", ctx.Map.GridCoords);
            sXform.AnchorEntity(sAnchored);
            Assert.That(SEntMan.GetComponent<TransformComponent>(sAnchored).Anchored, Is.True);
            netAnchored = SEntMan.GetNetEntity(sAnchored);
        });

        await EnsurePredictionBufferReadyAsync();
        var initialOrder = GetServerBundleOrder(sBundle);

        // Clicking an item held by another player or an anchored item with a bundle must NOT steal or unanchor it.
        await Client.WaitPost(() =>
        {
            RaiseClientUseOnTarget(netOtherHeld);
            RaiseClientUseOnTarget(netAnchored);
        });

        await Pair.RunTicksSync(10);
        await AssertBundleSyncedAsync(sBundle, netBundle, initialOrder, expectedVolume: 5);

        await Server.WaitAssertion(() =>
        {
            var sHands = Server.System<SharedHandsSystem>();
            Assert.That(sHands.IsHolding(sOtherPlayer, sOtherHeld, out _), Is.True, "Item must stay in other player's hand");
            Assert.That(SEntMan.GetComponent<TransformComponent>(sAnchored).Anchored, Is.True, "Anchored item must remain anchored");
        });

        // Verify BundleVisualiserSystem appends managed layers without displacing an existing base layer at index 0.
        await Client.WaitAssertion(() =>
        {
            var cBundle = CEntMan.GetEntity(netBundle);
            var spriteSys = Client.System<SpriteSystem>();
            var sprite = CEntMan.GetComponent<SpriteComponent>(cBundle);
            var vis = Client.System<BundleVisualiserSystem>();

            spriteSys.AddBlankLayer((cBundle, sprite), 0);
            spriteSys.LayerMapSet((cBundle, sprite), "test_base_layer", 0);

            vis.MarkDirty(cBundle);
            vis.FrameUpdate(0.016f);

            Assert.That(spriteSys.LayerMapTryGet((cBundle, sprite), "test_base_layer", out var baseIdx, false), Is.True);
            Assert.That(baseIdx, Is.EqualTo(0), "Existing non-bundle base layer at index 0 must not be displaced");
            Assert.That(spriteSys.LayerMapTryGet((cBundle, sprite), "bundle_layer_0", out var managedIdx, false), Is.True);
            Assert.That(managedIdx, Is.GreaterThan(0), "Managed bundle layer must append after base layer");
        });
    }

    [Test]
    public async Task Bundle_TwoBundablesClientAfterInteract_SetsHandledOnlyWhenCompatible()
    {
        var ctx = await SetupPlayerAsync();

        NetEntity netA = default, netB = default, netWrongGroup = default;
        await Server.WaitAssertion(() =>
        {
            var sHands = Server.System<SharedHandsSystem>();
            var a = SEntMan.SpawnEntity("TestBundableMedFive", ctx.Map.GridCoords);
            var b = SEntMan.SpawnEntity("TestBundableMedFive", ctx.Map.GridCoords);
            var wrong = SEntMan.SpawnEntity("TestBundableFive", ctx.Map.GridCoords);
            Assert.That(sHands.TryPickup(ctx.SPlayer, a, ctx.RightHand, checkActionBlocker: false), Is.True);
            netA = SEntMan.GetNetEntity(a);
            netB = SEntMan.GetNetEntity(b);
            netWrongGroup = SEntMan.GetNetEntity(wrong);
        });

        await EnsurePredictionBufferReadyAsync();

        await Client.WaitAssertion(() =>
        {
            var cA = CEntMan.GetEntity(netA);
            var cB = CEntMan.GetEntity(netB);
            var cWrong = CEntMan.GetEntity(netWrongGroup);
            var coords = CEntMan.GetComponent<TransformComponent>(cB).Coordinates;

            var compatEv = new AfterInteractEvent(ctx.CPlayer, cA, cB, coords, canReach: true);
            CEntMan.EventBus.RaiseLocalEvent(cA, compatEv);
            Assert.That(compatEv.Handled, Is.True, "Compatible two-bundable click must set Handled=true on client");

            var incompatEv = new AfterInteractEvent(ctx.CPlayer, cA, cWrong, coords, canReach: true);
            CEntMan.EventBus.RaiseLocalEvent(cA, incompatEv);
            Assert.That(incompatEv.Handled, Is.False, "Incompatible group two-bundable click must leave Handled=false");
        });
    }
}
