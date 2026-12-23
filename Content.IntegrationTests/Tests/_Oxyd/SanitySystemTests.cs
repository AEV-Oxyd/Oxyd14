#nullable enable
using System.Collections.Generic;
using System.Linq;
using Content.IntegrationTests.Fixtures;
using Content.IntegrationTests.Fixtures.Attributes;
using Content.Server._Oxyd.Framework.RadialMenu;
using Content.Server._Oxyd.Framework.ViewCalc;
using Content.Server._Oxyd.SanityInsightAndResting;
using Content.Server.Mind;
using Content.Server.Objectives;
using Content.Shared._Oxyd.Framework.RadialMenu;
using Content.Shared._Oxyd.Objectives;
using Content.Shared._Oxyd.Sanity;
using Content.Shared._Oxyd.Skills;
using Content.Shared.Body.Events;
using Content.Shared.EntityEffects;
using Content.Shared.Eye.Blinding.Components;
using Content.Shared.Eye.Blinding.Systems;
using Content.Shared.FixedPoint;
using Content.Shared.Hands.Components;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Components;
using Content.Shared.Mobs.Systems;
using Content.Shared.Nutrition;
using Content.Shared.Nutrition.EntitySystems;
using Content.Shared.Objectives.Components;
using Content.Shared.Players;
using Content.Shared.Random;
using Content.Shared.Rejuvenate;
using Robust.Shared.GameObjects;
using Robust.Shared.Prototypes;
using Robust.UnitTesting;

namespace Content.IntegrationTests.Tests._Oxyd;

[TestFixture]
public sealed class SanitySystemTests : GameTest
{
    public override PoolSettings PoolSettings => new()
    {
        Connected = true,
        Dirty = true,
    };

    [TestPrototypes]
    private const string TestPrototypes = @"
- type: entity
  parent: BaseItem
  id: TestSanityOddity
  name: test oddity
  components:
  - type: Oddity
    giving:
      Rob: 10
      Cog: 4
";

    private static readonly ProtoId<WeightedRandomPrototype> RestObjectivesProto = "RestObjectives";

    private async Task<(TestMapData Map, EntityUid SPlayer, NetEntity NetPlayer)> SpawnAttachedHumanAsync()
    {
        var map = await Pair.CreateTestMap();
        EntityUid sPlayer = default;
        NetEntity netPlayer = default;
        var sMind = Server.System<MindSystem>();

        await Server.WaitPost(() =>
        {
            sMind.WipeMind(ServerSession!.ContentData()?.Mind);
            sPlayer = SEntMan.SpawnAtPosition("MobHumanOxyd", map.GridCoords);
            netPlayer = SEntMan.GetNetEntity(sPlayer);
            var mindId = sMind.CreateMind(ServerSession!.UserId, "SanityTester");
            sMind.TransferTo(mindId, sPlayer);
        });

        await Pair.RunTicksSync(10);
        return (map, sPlayer, netPlayer);
    }

    [Test]
    public async Task ApplySanityDelta_ClampingCapNetworkingAndRejuvenate()
    {
        var (_, sPlayer, netPlayer) = await SpawnAttachedHumanAsync();
        var sSanity = Server.System<SanitySystem>();

        await Server.WaitAssertion(() =>
        {
            var comp = SEntMan.GetComponent<SanityComponent>(sPlayer);
            var ent = new Entity<SanityComponent>(sPlayer, comp);

            // Set an Environmental damageCap of 40 and sanity to 45.
            sSanity.SetModifier(ent, SanitySource.Environmental, new SanityModifier
            {
                DamageToInsight = 0.1f,
                DeltaMult = 1f,
                DamageCap = 40f,
            });
            comp.Sanity = 45f;
            comp.LastNetworkedSanity = 45f;

            // Crossing damageCap must clamp down to 40 (NOT bounce upward) and grant +0.5 insight (NOT negative).
            var applied = sSanity.ApplySanityDelta(ent, SanitySource.Environmental, -20f);
            Assert.That(applied, Is.EqualTo(-5f).Within(1e-4f));
            Assert.That(comp.Sanity, Is.EqualTo(40f).Within(1e-4f));
            Assert.That(comp.Insight, Is.EqualTo(0.5f).Within(1e-4f));

            // Bring sanity below Environmental's damageCap via Witness (cap 0).
            var witnessApplied = sSanity.ApplySanityDelta(ent, SanitySource.Witness, -10f);
            Assert.That(witnessApplied, Is.EqualTo(-10f).Within(1e-4f));
            Assert.That(comp.Sanity, Is.EqualTo(30f).Within(1e-4f));

            // Further Environmental damage while already below cap 40 must be clamped to 0.
            var insightBefore = comp.Insight;
            var belowCapApplied = sSanity.ApplySanityDelta(ent, SanitySource.Environmental, -15f);
            Assert.That(belowCapApplied, Is.EqualTo(0f).Within(1e-4f));
            Assert.That(comp.Sanity, Is.EqualTo(30f).Within(1e-4f));
            Assert.That(comp.Insight, Is.EqualTo(insightBefore).Within(1e-4f));

            // Crossing MinSanity must clamp cleanly to 0 without bouncing.
            var minApplied = sSanity.ApplySanityDelta(ent, SanitySource.Witness, -100f);
            Assert.That(minApplied, Is.EqualTo(-30f).Within(1e-4f));
            Assert.That(comp.Sanity, Is.EqualTo(0f).Within(1e-4f));
        });

        await Pair.RunTicksSync(5);

        await Client.WaitAssertion(() =>
        {
            var cPlayer = CEntMan.GetEntity(netPlayer);
            var cComp = CEntMan.GetComponent<SanityComponent>(cPlayer);
            Assert.That(cComp.Sanity, Is.EqualTo(0f).Within(1e-3f));
        });

        // Positive delta must dirty and sync to client, and clamp to MaxSanity.
        await Server.WaitAssertion(() =>
        {
            var comp = SEntMan.GetComponent<SanityComponent>(sPlayer);
            var ent = new Entity<SanityComponent>(sPlayer, comp);
            var healed = sSanity.ApplySanityDelta(ent, SanitySource.Chemical, 25f);
            Assert.That(healed, Is.EqualTo(25f).Within(1e-4f));
            Assert.That(comp.Sanity, Is.EqualTo(25f).Within(1e-4f));
        });

        await Pair.RunTicksSync(5);

        await Client.WaitAssertion(() =>
        {
            var cPlayer = CEntMan.GetEntity(netPlayer);
            var cComp = CEntMan.GetComponent<SanityComponent>(cPlayer);
            Assert.That(cComp.Sanity, Is.EqualTo(25f).Within(1e-3f));
        });

        // Continuous small -0.05 ticks must accumulate past dirty threshold and network to client.
        await Server.WaitAssertion(() =>
        {
            var comp = SEntMan.GetComponent<SanityComponent>(sPlayer);
            var ent = new Entity<SanityComponent>(sPlayer, comp);
            for (var i = 0; i < 10; i++)
            {
                sSanity.ApplySanityDelta(ent, SanitySource.Witness, -0.05f);
            }
            Assert.That(comp.Sanity, Is.EqualTo(24.5f).Within(1e-3f));
        });

        await Pair.RunTicksSync(5);

        await Client.WaitAssertion(() =>
        {
            var cPlayer = CEntMan.GetEntity(netPlayer);
            var cComp = CEntMan.GetComponent<SanityComponent>(cPlayer);
            Assert.That(cComp.Sanity, Is.EqualTo(24.5f).Within(1e-2f));
        });

        // Rejuvenate restores sanity to MaxSanity and syncs to client.
        await Server.WaitAssertion(() =>
        {
            SEntMan.EventBus.RaiseLocalEvent(sPlayer, new RejuvenateEvent());
            var comp = SEntMan.GetComponent<SanityComponent>(sPlayer);
            Assert.That(comp.Sanity, Is.EqualTo(comp.MaxSanity).Within(1e-4f));
        });

        await Pair.RunTicksSync(5);

        await Client.WaitAssertion(() =>
        {
            var cPlayer = CEntMan.GetEntity(netPlayer);
            var cComp = CEntMan.GetComponent<SanityComponent>(cPlayer);
            Assert.That(cComp.Sanity, Is.EqualTo(cComp.MaxSanity).Within(1e-3f));
        });
    }

    [Test]
    public async Task RestObjectives_AllPrototypesValid_AndLifecycleCleansUpAndSyncs()
    {
        var (_, sPlayer, netPlayer) = await SpawnAttachedHumanAsync();
        var sSanity = Server.System<SanitySystem>();
        var sObjectives = Server.System<ObjectivesSystem>();
        var sMind = Server.System<MindSystem>();
        var sProto = Server.ResolveDependency<IPrototypeManager>();

        // Every prototype listed in RestObjectives weighted tables must exist and have ObjectiveComponent.
        await Server.WaitAssertion(() =>
        {
            var root = sProto.Index(RestObjectivesProto);
            foreach (var groupId in root.Weights.Keys)
            {
                Assert.That(sProto.TryIndex<WeightedRandomPrototype>(groupId, out var group), Is.True, $"Missing group {groupId}");
                foreach (var objId in group!.Weights.Keys)
                {
                    Assert.That(sProto.TryIndex<EntityPrototype>(objId, out var objProto), Is.True, $"Missing objective prototype {objId}");
                    Assert.That(objProto!.HasComp<ObjectiveComponent>(SEntMan.ComponentFactory), Is.True, $"Objective {objId} missing ObjectiveComponent");
                }
            }
        });

        // Exact 100f insight triggers a desire and syncs to client.
        EntityUid assignedDesire = default;
        await Server.WaitAssertion(() =>
        {
            var comp = SEntMan.GetComponent<SanityComponent>(sPlayer);
            sSanity.GiveInsight((sPlayer, comp), 100f);

            Assert.That(comp.Insight, Is.EqualTo(0f).Within(1e-4f));
            Assert.That(comp.RestAccumulated, Is.EqualTo(0));
            Assert.That(comp.DesireId, Is.Not.EqualTo(EntityUid.Invalid));
            Assert.That(comp.DesireDescription, Is.Not.Empty);
            assignedDesire = comp.DesireId;
        });

        await Pair.RunTicksSync(5);

        await Client.WaitAssertion(() =>
        {
            var cPlayer = CEntMan.GetEntity(netPlayer);
            var cComp = CEntMan.GetComponent<SanityComponent>(cPlayer);
            Assert.That(cComp.DesireDescription, Is.Not.Empty);
        });

        // Replace with deterministic flavor objective and complete it event-driven.
        EntityUid flavorObjective = default;
        await Server.WaitAssertion(() =>
        {
            var comp = SEntMan.GetComponent<SanityComponent>(sPlayer);
            SEntMan.QueueDeleteEntity(assignedDesire);
            comp.DesireId = EntityUid.Invalid;

            Assert.That(sMind.TryGetMind(sPlayer, out var mindId, out var mindComp), Is.True);
            var created = sObjectives.TryCreateObjective(mindId, mindComp!, "RestObjectiveExperienceTasteSmokey");
            Assert.That(created, Is.Not.Null);
            flavorObjective = created!.Value;
            comp.DesireId = flavorObjective;
            comp.DesireDescription = SEntMan.GetComponent<MetaDataComponent>(flavorObjective).EntityDescription;
            comp.DesireProgress = 0f;
            SEntMan.Dirty(sPlayer, comp);

            // Initial progress must be 0, not offset.
            Assert.That(sObjectives.GetProgress(flavorObjective, (mindId, mindComp!)), Is.EqualTo(0f).Within(1e-4f));

            // Raise 3 smokey tastings -> completes immediately event-driven.
            var flavors = new HashSet<ProtoId<FlavorPrototype>> { "smokey" };
            SEntMan.EventBus.RaiseLocalEvent(sPlayer, new FlavorProfileModificationEvent(sPlayer, flavors));
            Assert.That(comp.DesireProgress, Is.EqualTo(1f / 3f).Within(1e-3f));

            SEntMan.EventBus.RaiseLocalEvent(sPlayer, new FlavorProfileModificationEvent(sPlayer, flavors));
            Assert.That(comp.DesireProgress, Is.EqualTo(2f / 3f).Within(1e-3f));

            SEntMan.EventBus.RaiseLocalEvent(sPlayer, new FlavorProfileModificationEvent(sPlayer, flavors));

            Assert.That(comp.RestCompleted, Is.EqualTo(1));
            Assert.That(comp.DesireId, Is.EqualTo(EntityUid.Invalid));
            Assert.That(comp.DesireDescription, Is.EqualTo(string.Empty));
            Assert.That(comp.DesireProgress, Is.EqualTo(0f).Within(1e-4f));
            Assert.That(SEntMan.IsQueuedForDeletion(flavorObjective) || SEntMan.Deleted(flavorObjective), Is.True);
        });

        await Pair.RunTicksSync(5);

        // Cleared desire must be synced to client, and tracker component cleaned up.
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.Deleted(flavorObjective), Is.True);
            Assert.That(SEntMan.HasComponent<ExperienceFlavourObjectiveTrackerComponent>(sPlayer), Is.False);
        });

        await Client.WaitAssertion(() =>
        {
            var cPlayer = CEntMan.GetEntity(netPlayer);
            var cComp = CEntMan.GetComponent<SanityComponent>(cPlayer);
            Assert.That(cComp.DesireDescription, Is.EqualTo(string.Empty));
            Assert.That(cComp.DesireProgress, Is.EqualTo(0f).Within(1e-4f));
            Assert.That(cComp.RestCompleted, Is.EqualTo(1));
        });

        // Test MetabolizeReagentObjective via ReagentMetabolizedEvent.
        EntityUid metabObjective = default;
        await Server.WaitAssertion(() =>
        {
            var comp = SEntMan.GetComponent<SanityComponent>(sPlayer);
            Assert.That(sMind.TryGetMind(sPlayer, out var mindId, out var mindComp), Is.True);

            var created = sObjectives.TryCreateObjective(mindId, mindComp!, "RestObjectiveMetabolizeReagentEthanol");
            Assert.That(created, Is.Not.Null);
            metabObjective = created!.Value;
            comp.DesireId = metabObjective;

            // Non-matching reagent must not advance progress.
            var wrongEv = new ReagentMetabolizedEvent("Water", FixedPoint2.New(1));
            SEntMan.EventBus.RaiseLocalEvent(sPlayer, ref wrongEv);
            Assert.That(sObjectives.GetProgress(metabObjective, (mindId, mindComp!)), Is.EqualTo(0f).Within(1e-4f));

            // 10 matching metabolisms complete the objective.
            for (var i = 0; i < 10; i++)
            {
                var ev = new ReagentMetabolizedEvent("Ethanol", FixedPoint2.New(0.5));
                SEntMan.EventBus.RaiseLocalEvent(sPlayer, ref ev);
            }

            Assert.That(comp.RestCompleted, Is.EqualTo(2));
            Assert.That(SEntMan.IsQueuedForDeletion(metabObjective) || SEntMan.Deleted(metabObjective), Is.True);
        });

        await Pair.RunTicksSync(3);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.Deleted(metabObjective), Is.True);
            Assert.That(SEntMan.HasComponent<MetabolizeReagentObjectiveTrackerComponent>(sPlayer), Is.False);
        });
    }

    [Test]
    public async Task OddityScalingOwnershipAndRadialLifecycle()
    {
        var (map, sPlayer, _) = await SpawnAttachedHumanAsync();
        var sSanity = Server.System<SanitySystem>();
        var sHands = Server.System<SharedHandsSystem>();
        var sRadials = Server.System<ServerRadialMenuSystem>();

        EntityUid oddity = default;
        int initialRob = 0;
        int initialCog = 0;

        await Server.WaitAssertion(() =>
        {
            var comp = SEntMan.GetComponent<SanityComponent>(sPlayer);
            var skills = SEntMan.GetComponent<MobSkillComponent>(sPlayer);
            initialRob = skills.skills["Rob"][0];
            initialCog = skills.skills["Cog"][0];

            oddity = SEntMan.SpawnAtPosition("TestSanityOddity", map.GridCoords);
            var oddComp = SEntMan.GetComponent<OddityComponent>(oddity);
            Assert.That(oddComp.Giving["Rob"], Is.EqualTo(10));
            Assert.That(oddComp.Giving["Cog"], Is.EqualTo(4));

            // Oddity on the floor must be rejected by ownership check.
            Assert.That(sSanity.UseOddity((sPlayer, comp), oddity, 0.75f), Is.False);
            Assert.That(skills.skills["Rob"][0], Is.EqualTo(initialRob));

            // Pick up oddity -> gainMod 0.75f must actually scale skills (+7 Rob, +3 Cog).
            var hands = SEntMan.GetComponent<HandsComponent>(sPlayer);
            Assert.That(sHands.TryPickup(sPlayer, oddity, hands.SortedHands.First(), checkActionBlocker: false), Is.True);
            Assert.That(sSanity.UseOddity((sPlayer, comp), oddity, 0.75f), Is.True);

            Assert.That(skills.skills["Rob"][0], Is.EqualTo(initialRob + 7));
            Assert.That(skills.skills["Cog"][0], Is.EqualTo(initialCog + 3));

            // Open radial for a completed rest, then cancel -> must NOT lose RestCompleted or leave ActiveRadialRequestId stuck.
            comp.RestCompleted = 1;
            Assert.That(sSanity.FulfillRest((sPlayer, comp)), Is.True);
            Assert.That(comp.ActiveRadialRequestId, Is.Not.Null);

            // Second FulfillRest while already open must be rejected cleanly.
            Assert.That(sSanity.FulfillRest((sPlayer, comp)), Is.False);

            var reqId = comp.ActiveRadialRequestId!.Value;
            Assert.That(sRadials.CancelRadial(reqId, invokeCancel: true), Is.True);
            Assert.That(comp.ActiveRadialRequestId, Is.Null);
            Assert.That(comp.RestCompleted, Is.EqualTo(1));

            // Can re-open cleanly after cancel.
            Assert.That(sSanity.FulfillRest((sPlayer, comp)), Is.True);
            Assert.That(comp.ActiveRadialRequestId, Is.Not.Null);
            sRadials.CancelRadial(comp.ActiveRadialRequestId!.Value, invokeCancel: true);

            // Reset RestCompleted to 0 and give a desire to test RequestInternalFocusEvent early 0.75x focus.
            comp.RestCompleted = 0;
            sSanity.GiveInsight((sPlayer, comp), 100f);
            Assert.That(comp.DesireId, Is.Not.EqualTo(EntityUid.Invalid));
        });

        await Pair.RunTicksSync(5);

        // Client requests early focus -> server opens radial with 0.75x modifier.
        await Client.WaitPost(() =>
        {
            var net = Client.ResolveDependency<IEntityNetworkManager>();
            net.SendSystemNetworkMessage(new RequestInternalFocusEvent());
        });

        await Pair.RunTicksSync(5);

        Guid earlyReqId = default;
        EntityUid earlyDesire = default;
        await Server.WaitAssertion(() =>
        {
            var comp = SEntMan.GetComponent<SanityComponent>(sPlayer);
            Assert.That(comp.ActiveRadialRequestId, Is.Not.Null);
            earlyReqId = comp.ActiveRadialRequestId!.Value;
            earlyDesire = comp.DesireId;
        });

        // Choosing "Don't use focus" (index 2: [oddity, internal focus, cancel]) must NOT consume desire or softlock.
        await Client.WaitPost(() =>
        {
            var net = Client.ResolveDependency<IEntityNetworkManager>();
            net.SendSystemNetworkMessage(new RadialMenuSelectionEvent
            {
                RequestId = earlyReqId,
                SelectedIndex = 2,
            });
        });

        await Pair.RunTicksSync(5);

        await Server.WaitAssertion(() =>
        {
            var comp = SEntMan.GetComponent<SanityComponent>(sPlayer);
            Assert.That(comp.ActiveRadialRequestId, Is.Null);
            Assert.That(comp.DesireId, Is.EqualTo(earlyDesire));
            Assert.That(SEntMan.Deleted(earlyDesire), Is.False);
        });

        // Re-request early focus and pick the held oddity (index 0) -> consumes desire and grants 0.75x oddity skills!
        await Client.WaitPost(() =>
        {
            var net = Client.ResolveDependency<IEntityNetworkManager>();
            net.SendSystemNetworkMessage(new RequestInternalFocusEvent());
        });

        await Pair.RunTicksSync(5);

        await Server.WaitAssertion(() =>
        {
            var comp = SEntMan.GetComponent<SanityComponent>(sPlayer);
            Assert.That(comp.ActiveRadialRequestId, Is.Not.Null);
            earlyReqId = comp.ActiveRadialRequestId!.Value;
        });

        await Client.WaitPost(() =>
        {
            var net = Client.ResolveDependency<IEntityNetworkManager>();
            net.SendSystemNetworkMessage(new RadialMenuSelectionEvent
            {
                RequestId = earlyReqId,
                SelectedIndex = 0,
            });
        });

        await Pair.RunTicksSync(5);

        await Server.WaitAssertion(() =>
        {
            var comp = SEntMan.GetComponent<SanityComponent>(sPlayer);
            var skills = SEntMan.GetComponent<MobSkillComponent>(sPlayer);
            Assert.That(comp.ActiveRadialRequestId, Is.Null);
            Assert.That(comp.DesireId, Is.EqualTo(EntityUid.Invalid));
            Assert.That(comp.DesireDescription, Is.EqualTo(string.Empty));
            Assert.That(SEntMan.Deleted(earlyDesire), Is.True);
            Assert.That(skills.skills["Rob"][0], Is.EqualTo(initialRob + 14));
            Assert.That(skills.skills["Cog"][0], Is.EqualTo(initialCog + 6));
        });
    }

    [Test]
    public async Task GiveSanityEffect_RespectsScale()
    {
        var (_, sPlayer, _) = await SpawnAttachedHumanAsync();
        var sEffects = Server.System<SharedEntityEffectsSystem>();

        await Server.WaitAssertion(() =>
        {
            var comp = SEntMan.GetComponent<SanityComponent>(sPlayer);
            comp.Sanity = 50f;
            comp.LastNetworkedSanity = 50f;

            var effect = new GiveSanityEffect
            {
                SanityDelta = 10f,
                SanityType = SanitySource.Chemical,
            };

            sEffects.ApplyEffect(sPlayer, effect, scale: 0.25f);
            Assert.That(comp.Sanity, Is.EqualTo(52.5f).Within(1e-4f));
        });
    }

    [Test]
    public async Task ViewCalcStationaryCache_AndDeadBlindGating()
    {
        var (map, sPlayer, _) = await SpawnAttachedHumanAsync();
        var sMobState = Server.System<MobStateSystem>();
        var sBlind = Server.System<BlindableSystem>();

        await Server.WaitPost(() =>
        {
            SEntMan.SpawnAtPosition("SyringeInfluencing", map.GridCoords);
        });

        // Run ~3.5 seconds of ticks while player stands completely still.
        // Before the ViewCalcSystem cache fix, stationary ticks 2..4 passed an empty seen set.
        await Pair.RunTicksSync(110);

        float sanityAfterStationary = 0f;
        await Server.WaitAssertion(() =>
        {
            var comp = SEntMan.GetComponent<SanityComponent>(sPlayer);
            sanityAfterStationary = comp.Sanity;
            // At -0.05/sec over ~3.5s, must have ticked at least 3 times (sanity <= 99.85 + epsilon).
            Assert.That(sanityAfterStationary, Is.LessThanOrEqualTo(99.86f),
                $"Expected multiple stationary view sanity ticks, but sanity was {sanityAfterStationary}");
        });

        // Blinding the mob removes ViewTickerComponent and halts view sanity drain.
        await Server.WaitAssertion(() =>
        {
            var blindable = SEntMan.EnsureComponent<BlindableComponent>(sPlayer);
            sBlind.SetMinDamage((sPlayer, blindable), blindable.MaxDamage);
            sBlind.AdjustEyeDamage((sPlayer, blindable), blindable.MaxDamage);
        });

        await Pair.RunTicksSync(40);

        float sanityWhileBlind = 0f;
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.HasComponent<ViewTickerComponent>(sPlayer), Is.False);
            sanityWhileBlind = SEntMan.GetComponent<SanityComponent>(sPlayer).Sanity;
        });

        await Pair.RunTicksSync(50);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<SanityComponent>(sPlayer).Sanity, Is.EqualTo(sanityWhileBlind).Within(1e-4f));

            // Restoring sight re-enables ViewTickerComponent; killing removes it again.
            var blindable = SEntMan.GetComponent<BlindableComponent>(sPlayer);
            sBlind.SetMinDamage((sPlayer, blindable), 0);
            sBlind.AdjustEyeDamage((sPlayer, blindable), -blindable.EyeDamage);
            Assert.That(SEntMan.HasComponent<ViewTickerComponent>(sPlayer), Is.True);

            var mobState = SEntMan.GetComponent<MobStateComponent>(sPlayer);
            sMobState.ChangeMobState(sPlayer, MobState.Dead, mobState);
        });

        await Pair.RunTicksSync(5);

        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.HasComponent<ViewTickerComponent>(sPlayer), Is.False);
        });
    }
}
