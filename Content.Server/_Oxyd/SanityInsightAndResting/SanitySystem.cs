using Content.Server._Oxyd.Framework;
using Content.Server._Oxyd.Framework.Objectives;
using Content.Server._Oxyd.Framework.RadialMenu;
using Content.Server._Oxyd.Framework.ViewCalc;
using Content.Server._Oxyd.Skill;
using Content.Server.Mind;
using Content.Server.Objectives;
using Content.Shared._Oxyd.Framework.Objectives;
using Content.Shared._Oxyd.Framework.RadialMenu;
using Content.Shared._Oxyd.Sanity;
using Content.Shared._Oxyd.Skills;
using Content.Shared.Eye.Blinding.Components;
using Content.Shared.Eye.Blinding.Systems;
using Content.Shared.Mind;
using Content.Shared.Mind.Components;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Components;
using Content.Shared.Mobs.Systems;
using Content.Shared.Nutrition.EntitySystems;
using Content.Shared.Random;
using Content.Shared.Rejuvenate;
using Robust.Server.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;
using Robust.Shared.Utility;

namespace Content.Server._Oxyd.SanityInsightAndResting;

/// <summary>
/// Manages entity sanity deltas, insight accumulation, resting desires, and oddity/internal focus rewards.
/// </summary>
public sealed partial class SanitySystem : SharedSanitySystem
{
    [Dependency] private ObjectivesSystem _objectives = default!;
    [Dependency] private MindSystem _mind = default!;
    [Dependency] private ServerOxydHelpers _helpers = default!;
    [Dependency] private ServerRadialMenuSystem _radials = default!;
    [Dependency] private ServerSkillSystem _skills = default!;
    [Dependency] private MobStateSystem _mobState = default!;
    [Dependency] private IPlayerManager _players = default!;
    [Dependency] private IRobustRandom _random = default!;

    private EntityQuery<InfluenceSanityOnViewComponent> _influenceQuery;
    private EntityQuery<SanityComponent> _sanityQuery;
    private EntityQuery<MobSkillComponent> _skillQuery;
    private EntityQuery<OddityComponent> _oddityQuery;
    private EntityQuery<BlindableComponent> _blindableQuery;
    private EntityQuery<MobStateComponent> _mobStateQuery;

    private static readonly ProtoId<WeightedRandomPrototype> RestObjectivesProto = "RestObjectives";

    private const float InternalFocusGainModifier = 0.75f;
    private const float SanityDirtyThreshold = 0.1f;
    private const float MaxRestObjectiveDifficulty = 9999f;
    private const int DefaultRestBaseGain = 2;
    private const int DefaultRestTopGain = 6;
    private const int DefaultInternalBaseGain = 1;
    private const int DefaultInternalTopGain = 10;

    private static readonly SpriteSpecifier CancelFocusIcon =
        new SpriteSpecifier.Rsi(new ResPath("/Textures/Oxyd/erisported/gunactions16.rsi"), "safety0");

    public override void Initialize()
    {
        base.Initialize();
        _influenceQuery = GetEntityQuery<InfluenceSanityOnViewComponent>();
        _sanityQuery = GetEntityQuery<SanityComponent>();
        _skillQuery = GetEntityQuery<MobSkillComponent>();
        _oddityQuery = GetEntityQuery<OddityComponent>();
        _blindableQuery = GetEntityQuery<BlindableComponent>();
        _mobStateQuery = GetEntityQuery<MobStateComponent>();
    }

    public SanityModifier GetModifier(SanityComponent comp, SanitySource source)
    {
        return comp.Modifiers.TryGetValue(source, out var mod) ? mod : SanityModifier.Default;
    }

    public void SetModifier(Entity<SanityComponent> ent, SanitySource source, SanityModifier modifier)
    {
        ent.Comp.Modifiers[source] = modifier;
    }

    [SubscribeLocalEvent]
    private void OnSanityInit(Entity<SanityComponent> ent, ref ComponentInit args)
    {
        ent.Comp.Sanity = Math.Clamp(ent.Comp.Sanity, ent.Comp.MinSanity, ent.Comp.MaxSanity);
        ent.Comp.LastNetworkedSanity = ent.Comp.Sanity;
    }

    [SubscribeLocalEvent]
    private void OnSanityStartup(Entity<SanityComponent> ent, ref ComponentStartup args)
    {
        UpdateViewTickerState(ent);
    }

    [SubscribeLocalEvent]
    private void OnSanityShutdown(Entity<SanityComponent> ent, ref ComponentShutdown args)
    {
        if (ent.Comp.ActiveRadialRequestId is { } reqId)
        {
            _radials.CancelRadial(reqId);
            ent.Comp.ActiveRadialRequestId = null;
        }

        if (HasActiveDesire(ent.Comp))
        {
            QueueDel(ent.Comp.DesireId);
            ent.Comp.DesireId = EntityUid.Invalid;
        }

        if (!TerminatingOrDeleted(ent.Owner))
            RemCompDeferred<ViewTickerComponent>(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnMobStateChanged(Entity<SanityComponent> ent, ref MobStateChangedEvent args)
    {
        UpdateViewTickerState(ent);
    }

    [SubscribeLocalEvent]
    private void OnBlindnessChanged(Entity<SanityComponent> ent, ref BlindnessChangedEvent args)
    {
        UpdateViewTickerState(ent);
    }

    [SubscribeLocalEvent]
    private void OnMindAdded(Entity<SanityComponent> ent, ref MindAddedMessage args)
    {
        if (ent.Comp.RestAccumulated > 0 && !HasActiveDesire(ent.Comp))
            TryGiveRestObjective(ent);
    }

    [SubscribeLocalEvent]
    private void OnRejuvenate(Entity<SanityComponent> ent, ref RejuvenateEvent args)
    {
        if (MathF.Abs(ent.Comp.Sanity - ent.Comp.MaxSanity) <= float.Epsilon)
            return;

        ent.Comp.Sanity = ent.Comp.MaxSanity;
        ent.Comp.LastNetworkedSanity = ent.Comp.Sanity;
        DirtyField(ent.Owner, ent.Comp, nameof(SanityComponent.Sanity));
    }

    [SubscribeLocalEvent]
    private void OnInfluencerInit(Entity<InfluenceSanityOnViewComponent> ent, ref ComponentInit args)
    {
        EnsureComp<ViewRelevantComponent>(ent);
    }

    [SubscribeLocalEvent]
    private void OnBite(Entity<InfluenceSanityOnTasteComponent> ent, ref FlavorProfileModificationEvent args)
    {
        if (_sanityQuery.TryComp(args.User, out var comp))
        {
            ApplySanityDelta((args.User, comp), ent.Comp.SanityType, ent.Comp.SanityDelta);
        }
    }

    [SubscribeLocalEvent]
    private void OnSanityTick(Entity<SanityComponent> ent, ref ViewTickEvent args)
    {
        if (!CanReceiveViewSanity(ent) || args.seen.Count == 0)
            return;

        Span<float> deltas = stackalloc float[SanitySourceCount];
        foreach (var entity in args.seen)
        {
            if (!_influenceQuery.TryComp(entity, out var comp))
                continue;

            var idx = (int)comp.SanityType;
            if ((uint)idx < SanitySourceCount)
                deltas[idx] += comp.SanityDelta;
        }

        for (var i = 0; i < SanitySourceCount; i++)
        {
            if (deltas[i] != 0f)
                ApplySanityDelta(ent, (SanitySource)i, deltas[i]);
        }
    }

    [SubscribeLocalEvent]
    private void OnDesireProgressChanged(Entity<SanityComponent> ent, ref ObjectiveProgressChangedEvent args)
    {
        if (args.Objective != ent.Comp.DesireId)
            return;

        if (MathF.Abs(ent.Comp.DesireProgress - args.Progress) <= float.Epsilon)
            return;

        ent.Comp.DesireProgress = args.Progress;
        DirtyField(ent.Owner, ent.Comp, nameof(SanityComponent.DesireProgress));
    }

    [SubscribeLocalEvent]
    private void ObjectiveGiveInsight(Entity<ObjectiveGiveInsightComponent> ent, ref ObjectiveCompletedEvent args)
    {
        if (args.Mind.Comp.OwnedEntity is { } owned && _sanityQuery.TryComp(owned, out var sanity))
        {
            GiveInsight((owned, sanity), ent.Comp.Amount);
        }
    }

    [SubscribeLocalEvent]
    private void ObjectiveGiveRest(Entity<ObjectiveGiveRestComponent> ent, ref ObjectiveCompletedEvent args)
    {
        var objectiveUid = ent.Owner;
        if (args.Mind.Comp.OwnedEntity is { } owned && _sanityQuery.TryComp(owned, out var sanity))
        {
            sanity.RestCompleted++;
            DirtyField(owned, sanity, nameof(SanityComponent.RestCompleted));

            if (sanity.DesireId == objectiveUid)
                sanity.DesireId = EntityUid.Invalid;

            QueueDel(objectiveUid);

            FulfillRest((owned, sanity), ent.Comp.Mod, ent.Comp.BaseGain, ent.Comp.TopGain);
            TryGiveRestObjective((owned, sanity));
            return;
        }

        QueueDel(objectiveUid);
    }

    [SubscribeNetworkEvent]
    private void HandleInternalFocusRequest(RequestInternalFocusEvent args, EntitySessionEventArgs sesh)
    {
        if (sesh.SenderSession.AttachedEntity is not { } entity || !_sanityQuery.TryComp(entity, out var sanity))
            return;

        if (sanity.RestCompleted > 0)
        {
            // Re-open deferred/banked completed rest without penalty.
            FulfillRest((entity, sanity), 1f, DefaultRestBaseGain, DefaultInternalTopGain, useEarlyFocus: false);
            return;
        }

        if (HasActiveDesire(sanity) || sanity.RestAccumulated > 0)
        {
            // Cash in active desire or accumulated rest early with reduced gain modifier.
            FulfillRest((entity, sanity), InternalFocusGainModifier, DefaultRestBaseGain, DefaultRestTopGain, useEarlyFocus: true);
        }
    }

    public bool FulfillRest(
        Entity<SanityComponent> ent,
        float gainModifier = 1f,
        int baseGain = DefaultRestBaseGain,
        int topGain = DefaultRestTopGain,
        bool useEarlyFocus = false)
    {
        var comp = ent.Comp;
        if (!useEarlyFocus && comp.RestCompleted < 1)
            return false;

        if (useEarlyFocus && !HasActiveDesire(comp) && comp.RestAccumulated < 1)
            return false;

        if (comp.ActiveRadialRequestId != null)
            return false;

        if (!_players.TryGetSessionByEntity(ent, out var sesh))
            return false;

        var oddities = _helpers.GetChildrenWithComp<OddityComponent>(ent);
        var oddityEntities = new List<EntityUid>(oddities.Count);
        var options = new List<RadialMenuOption>(oddities.Count + 2);

        foreach (var oddit in oddities)
        {
            var tooltip = Name(oddit.Owner);
            if (MetaData(oddit.Owner).EntityPrototype?.ID is { } protoId)
            {
                options.Add(new PrototypeRadialMenuOption
                {
                    Prototype = protoId,
                    Tooltip = tooltip,
                });
            }
            else
            {
                options.Add(new EntityRadialMenuOption
                {
                    Entity = GetNetEntity(oddit.Owner),
                    Tooltip = tooltip,
                });
            }

            oddityEntities.Add(oddit.Owner);
        }

        var internalFocusIndex = options.Count;
        options.Add(new EntityRadialMenuOption
        {
            Entity = GetNetEntity(ent),
            Tooltip = Loc.GetString("sanity-radial-focus-internally"),
        });
        options.Add(new SpriteRadialMenuOption
        {
            Sprite = CancelFocusIcon,
            Tooltip = Loc.GetString("sanity-radial-cancel-focus"),
        });

        var owner = ent.Owner;
        var reqId = _radials.ShowRadial(
            sesh,
            options,
            selection =>
            {
                if (TerminatingOrDeleted(owner) || !_sanityQuery.TryComp(owner, out var currentComp))
                    return;

                currentComp.ActiveRadialRequestId = null;

                if (selection.Index < 0 || selection.Index >= options.Count)
                    return;

                if (selection.Index < oddityEntities.Count)
                {
                    var chosenOddity = oddityEntities[selection.Index];
                    if (!CanUseOddity(owner, chosenOddity) || !_skillQuery.HasComp(owner))
                        return;

                    if (!TryConsumeRestCharge((owner, currentComp), useEarlyFocus))
                        return;

                    UseOddity((owner, currentComp), chosenOddity, gainModifier);
                    return;
                }

                if (selection.Index == internalFocusIndex)
                {
                    if (!_skillQuery.HasComp(owner))
                        return;

                    if (!TryConsumeRestCharge((owner, currentComp), useEarlyFocus))
                        return;

                    UseInternalFocus((owner, currentComp), gainModifier, baseGain, topGain);
                }
            },
            owner,
            server: true,
            client: false,
            forceChoice: true,
            onCancel: () =>
            {
                if (!TerminatingOrDeleted(owner) && _sanityQuery.TryComp(owner, out var currentComp))
                    currentComp.ActiveRadialRequestId = null;
            });

        if (reqId is null)
            return false;

        comp.ActiveRadialRequestId = reqId;
        return true;
    }

    public bool UseInternalFocus(
        Entity<SanityComponent> ent,
        float gainMod = 1f,
        int baseGain = DefaultInternalBaseGain,
        int topGain = DefaultInternalTopGain)
    {
        if (!_skillQuery.TryComp(ent, out var skcomp))
            return false;

        var dict = new Dictionary<ProtoId<SkillPrototype>, int>();
        foreach (var skill in ProtoMan.EnumeratePrototypes<SkillPrototype>())
        {
            if (!skcomp.skills.ContainsKey(skill.ID))
                continue;

            var rolled = topGain > baseGain ? _random.Next(baseGain, topGain) : baseGain;
            dict[skill.ID] = (int)(rolled * gainMod);
        }

        _skills.ModifySkills((ent, skcomp), dict);
        var ev = new FocusedInternallyEvent(dict);
        RaiseLocalEvent(ent, ref ev);
        return true;
    }

    public bool UseOddity(Entity<SanityComponent> ent, EntityUid target, float gainMod = 1f, bool requireOwnership = true)
    {
        if (TerminatingOrDeleted(target) || !_oddityQuery.TryComp(target, out var odcomp))
            return false;

        if (requireOwnership && !IsOddityOwnedBy(ent.Owner, target))
            return false;

        if (!_skillQuery.TryComp(ent, out var skcomp))
            return false;

        var giving = new Dictionary<ProtoId<SkillPrototype>, int>(odcomp.Giving.Count);
        foreach (var (skillId, amount) in odcomp.Giving)
        {
            if (!skcomp.skills.ContainsKey(skillId))
                continue;

            giving[skillId] = gainMod == 1f ? amount : (int)(amount * gainMod);
        }

        _skills.ModifySkills((ent, skcomp), giving);
        var ev = new OddityUsedEvent(ent.Owner);
        RaiseLocalEvent(target, ref ev);
        return true;
    }

    public float ApplySanityDelta(Entity<SanityComponent> ent, SanitySource type, float amount)
    {
        if (amount == 0f || !float.IsFinite(amount))
            return 0f;

        var mod = GetModifier(ent.Comp, type);
        amount *= mod.DeltaMult;
        if (amount == 0f)
            return 0f;

        var oldSanity = ent.Comp.Sanity;
        var result = oldSanity + amount;
        var hitBoundary = false;

        if (amount < 0f)
        {
            var floor = MathF.Max(ent.Comp.MinSanity, mod.DamageCap);
            if (oldSanity <= floor)
            {
                amount = 0f;
                result = oldSanity;
            }
            else if (result <= floor)
            {
                result = floor;
                amount = result - oldSanity;
                hitBoundary = true;
            }

            if (amount < 0f && mod.DamageToInsight > 0f)
                GiveInsight(ent, -amount * mod.DamageToInsight);
        }
        else
        {
            if (oldSanity >= ent.Comp.MaxSanity)
            {
                amount = 0f;
                result = oldSanity;
            }
            else if (result >= ent.Comp.MaxSanity)
            {
                result = ent.Comp.MaxSanity;
                amount = result - oldSanity;
                hitBoundary = true;
            }
        }

        ent.Comp.Sanity = result;

        if (amount != 0f && (hitBoundary || MathF.Abs(result - ent.Comp.LastNetworkedSanity) >= SanityDirtyThreshold))
        {
            ent.Comp.LastNetworkedSanity = result;
            DirtyField(ent.Owner, ent.Comp, nameof(SanityComponent.Sanity));
        }

        return amount;
    }

    public bool TryGiveRestObjective(Entity<SanityComponent> ent)
    {
        if (HasActiveDesire(ent.Comp))
            return false;

        if (ent.Comp.RestAccumulated < 1)
        {
            ClearDesireFields(ent);
            return false;
        }

        if (!_mind.TryGetMind(ent.Owner, out var mindId, out var mindComp))
        {
            ClearDesireFields(ent);
            return false;
        }

        var objective = _objectives.GetRandomObjective(mindId, mindComp, RestObjectivesProto, MaxRestObjectiveDifficulty);
        if (objective is not { } existing)
        {
            ClearDesireFields(ent);
            return false;
        }

        ent.Comp.DesireId = existing;
        ent.Comp.DesireDescription = MetaData(existing).EntityDescription;
        ent.Comp.DesireProgress = 0f;
        ent.Comp.RestAccumulated--;

        DirtyFields(
            ent.Owner,
            ent.Comp,
            null,
            nameof(SanityComponent.DesireProgress),
            nameof(SanityComponent.DesireDescription),
            nameof(SanityComponent.RestAccumulated));

        return true;
    }

    public void GiveInsight(Entity<SanityComponent> ent, float amount)
    {
        if (amount <= 0f || !float.IsFinite(amount))
            return;

        ent.Comp.Insight += amount;
        var accumulatedChanged = false;

        while (ent.Comp.Insight >= MaxInsight)
        {
            ent.Comp.Insight -= MaxInsight;
            ent.Comp.RestAccumulated++;
            accumulatedChanged = true;
        }

        if (accumulatedChanged)
        {
            DirtyFields(
                ent.Owner,
                ent.Comp,
                null,
                nameof(SanityComponent.Insight),
                nameof(SanityComponent.RestAccumulated));
            TryGiveRestObjective(ent);
        }
        else
        {
            DirtyField(ent.Owner, ent.Comp, nameof(SanityComponent.Insight));
        }
    }

    public void UpdateDesireData(Entity<SanityComponent> ent)
    {
        if (!HasActiveDesire(ent.Comp))
            return;

        if (!_mind.TryGetMind(ent.Owner, out var mindId, out var mindComp))
            return;

        var prog = _objectives.GetProgress(ent.Comp.DesireId, (mindId, mindComp));
        if (prog is null)
            return;

        var clamped = Math.Clamp(prog.Value, 0f, 1f);
        if (MathF.Abs(ent.Comp.DesireProgress - clamped) <= float.Epsilon)
            return;

        ent.Comp.DesireProgress = clamped;
        DirtyField(ent.Owner, ent.Comp, nameof(SanityComponent.DesireProgress));
    }

    private void ClearDesireFields(Entity<SanityComponent> ent)
    {
        var changed = ent.Comp.DesireDescription != string.Empty || ent.Comp.DesireProgress != 0f;
        ent.Comp.DesireDescription = string.Empty;
        ent.Comp.DesireProgress = 0f;

        if (changed)
        {
            DirtyFields(
                ent.Owner,
                ent.Comp,
                null,
                nameof(SanityComponent.DesireProgress),
                nameof(SanityComponent.DesireDescription));
        }
    }

    private bool TryConsumeRestCharge(Entity<SanityComponent> ent, bool useEarlyFocus)
    {
        var comp = ent.Comp;
        if (!useEarlyFocus)
        {
            if (comp.RestCompleted < 1)
                return false;

            comp.RestCompleted--;
            DirtyField(ent.Owner, comp, nameof(SanityComponent.RestCompleted));
            return true;
        }

        if (HasActiveDesire(comp))
        {
            var oldDesire = comp.DesireId;
            comp.DesireId = EntityUid.Invalid;
            QueueDel(oldDesire);
            ClearDesireFields(ent);

            if (comp.RestAccumulated > 0)
                TryGiveRestObjective(ent);

            return true;
        }

        if (comp.RestAccumulated > 0)
        {
            comp.RestAccumulated--;
            DirtyField(ent.Owner, comp, nameof(SanityComponent.RestAccumulated));
            return true;
        }

        return false;
    }

    private bool HasActiveDesire(SanityComponent comp)
    {
        return !TerminatingOrDeleted(comp.DesireId) && !EntityManager.IsQueuedForDeletion(comp.DesireId);
    }

    private bool CanUseOddity(EntityUid user, EntityUid oddity)
    {
        return !TerminatingOrDeleted(oddity) &&
               _oddityQuery.HasComp(oddity) &&
               IsOddityOwnedBy(user, oddity);
    }

    private bool IsOddityOwnedBy(EntityUid user, EntityUid oddity)
    {
        return _helpers.GetParentWithComp<SanityComponent>(oddity, out var parent) &&
               parent.Value.Owner == user;
    }

    private bool CanReceiveViewSanity(EntityUid uid)
    {
        if (TerminatingOrDeleted(uid))
            return false;

        if (_mobStateQuery.TryComp(uid, out var mobState) && _mobState.IsIncapacitated(uid, mobState))
            return false;

        if (_blindableQuery.TryComp(uid, out var blindable) && blindable.IsBlind)
            return false;

        return true;
    }

    private void UpdateViewTickerState(Entity<SanityComponent> ent)
    {
        if (CanReceiveViewSanity(ent.Owner))
            EnsureComp<ViewTickerComponent>(ent.Owner);
        else
            RemCompDeferred<ViewTickerComponent>(ent.Owner);
    }
}
