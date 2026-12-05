using System.Linq;
using Content.Shared._Oxyd;
using Content.Shared._Oxyd.NeoTheology;
using Content.Shared._Oxyd.NeoTheology.Components;
using Content.Shared._Oxyd.NeoTheology.Events;
using Content.Shared._Oxyd.Skills;
using Content.Shared.Actions;
using Content.Shared.Damage;
using Content.Shared.Damage.Systems;
using Content.Server._Oxyd.SanityInsightAndResting;
using Content.Shared._Oxyd.Sanity;
using Content.Shared.DoAfter;
using Content.Shared.Examine;
using Content.Shared.Ghost.Components;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Implants;
using Content.Shared.Implants.Components;
using Content.Shared.Interaction.Events;
using Content.Shared.Item;
using Content.Shared.Mind;
using Content.Shared.Mind.Components;
using Content.Shared.Mobs.Components;
using Content.Shared.Mobs.Systems;
using Content.Shared.Popups;
using Content.Shared.Weapons.Melee.Events;
using Content.Shared.Stunnable;
using Content.Shared.Wieldable.Components;
using Content.Server.Humanoid.Systems;
using Robust.Server.Player;
using Robust.Shared.Containers;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.NeoTheology;

/// <summary>Source faction-item behavior, implemented with native interaction and DoAfter events.</summary>
public sealed partial class NeoTheologyArtifactSystem : EntitySystem
{
    [Dependency] private CruciformSystem _cruciform = default!;
    [Dependency] private EyeOfTheProtectorSystem _eye = default!;
    [Dependency] private NeoTheologyWorldSystem _world = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedContainerSystem _containers = default!;
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private SharedDoAfterSystem _doAfter = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private ExamineSystemShared _examine = default!;
    [Dependency] private SharedStunSystem _stun = default!;
    [Dependency] private SharedSkillSystem _skills = default!;
    [Dependency] private MobStateSystem _mobState = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private DamageableSystem _damage = default!;
    [Dependency] private ActionContainerSystem _actions = default!;
    [Dependency] private CoreModuleSystem _modules = default!;
    [Dependency] private CoreModuleBehaviorSystem _souls = default!;
    [Dependency] private SharedSubdermalImplantSystem _implants = default!;
    [Dependency] private RandomHumanoidSystem _humanoids = default!;
    [Dependency] private IPlayerManager _player = default!;
    [Dependency] private IRobustRandom _random = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private SharedPopupSystem _popup = default!;

    private static readonly ProtoId<LanguagePrototype> Latin = "Latin";

    private const string OfferActionPrototype = "OxydNtLastShelterOfferAction";
    private const string DiscipleSettingsPrototype = "OxydNtLastShelterDisciple";

    public override void Update(float frameTime)
    {
        var query = EntityQueryEnumerator<HolyLightComponent>();
        while (query.MoveNext(out var body, out var light))
        {
            if (_timing.CurTime < light.NextPulse || !_cruciform.IsActiveBearer(body))
                continue;
            light.NextPulse = _timing.CurTime + light.Interval;
            foreach (var (target, _) in _lookup.GetEntitiesInRange<CruciformBearerComponent>(Transform(body).Coordinates, light.Radius))
                if (_cruciform.TryGetCruciform(target, out _, out var targetCruciform) &&
                    _examine.InRangeUnOccluded(body, target, light.Radius, predicate: null))
                    _damage.TryChangeDamage(target, targetCruciform.HolyLightHealing * light.Healing);
        }

        var shelters = EntityQueryEnumerator<ActiveLastShelterOfferComponent, LastShelterComponent>();
        while (shelters.MoveNext(out var uid, out _, out var shelter))
        {
            if (shelter.OfferExpires is not { } expires)
            {
                RemComp<ActiveLastShelterOfferComponent>(uid);
                continue;
            }
            if (_timing.CurTime >= expires)
                ExpireOffer((uid, shelter));
        }
    }

    [SubscribeLocalEvent]
    private void OnSealUsed(Entity<NeoTheologySealComponent> ent, ref OddityUsedEvent args) =>
        EnsureComp<HolyLightComponent>(args.user);

    [SubscribeLocalEvent]
    private void OnSwordDamage(Entity<SwordOfTruthComponent> ent, ref GetMeleeDamageEvent args)
    {
        if (TryComp<NeoTheologyFactionItemComponent>(ent, out var item) && item.CrusadeActivated)
            args.Damage += ent.Comp.CrusadeDamageBonus;
    }

    [SubscribeLocalEvent]
    private void OnSwordHit(Entity<SwordOfTruthComponent> ent, ref MeleeHitEvent args)
    {
        if (!args.IsHit || !_hands.IsHolding(args.User, ent.Owner))
            return;
        foreach (var target in args.HitEntities)
            TryDestroyArtifact(ent.Owner, args.User, target);
    }

    public bool TryDestroyArtifact(EntityUid sword, EntityUid user, EntityUid target)
    {
        if (!HasComp<SwordOfTruthComponent>(sword) || !_hands.IsHolding(user, sword) ||
            target == sword || TerminatingOrDeleted(target) || EntityManager.IsQueuedForDeletion(target) ||
            !HasComp<NeoTheologyFactionItemComponent>(target) || !_examine.InRangeUnOccluded(user, target, 1.5f, predicate: null))
            return false;
        var prototype = MetaData(target).EntityPrototype?.ID;
        QueueDel(target);
        if (prototype != null)
            _world.RecordDestruction(user, prototype);
        if (_eye.FindEye(user) is { } eye)
        {
            var state = Comp<EyeOfTheProtectorComponent>(eye);
            _eye.AddObservation(eye, 200);
            state.PowerGainBase *= 2;
            state.MaxObservation *= 1.25f;
            state.ArmamentsRate *= 2;
            state.MaxArmamentsPoints *= 2;
            Dirty(eye, state);
        }
        return true;
    }

    [SubscribeLocalEvent]
    private void OnSwordUse(Entity<SwordOfTruthComponent> ent, ref UseInHandEvent args)
    {
        if (args.Handled || _timing.CurTime < ent.Comp.NextFlash ||
            !_cruciform.IsActiveBearer(args.User) ||
            !TryComp<WieldableComponent>(ent.Owner, out var wield) || !wield.Wielded)
            return;
        args.Handled = _doAfter.TryStartDoAfter(new DoAfterArgs(EntityManager, args.User,
            TimeSpan.FromSeconds(2.5), new SwordOfTruthFlashEvent(), ent.Owner, used: ent.Owner)
        {
            BreakOnMove = true, BreakOnDamage = true, BreakOnDropItem = true, NeedHand = true,
        });
    }

    [SubscribeLocalEvent]
    private void OnSwordFlash(Entity<SwordOfTruthComponent> ent, ref SwordOfTruthFlashEvent args)
    {
        if (!args.Cancelled && !args.Handled && _hands.IsHolding(args.User, ent.Owner) &&
            _cruciform.IsActiveBearer(args.User) &&
            TryComp<WieldableComponent>(ent.Owner, out var wield) && wield.Wielded &&
            _timing.CurTime >= ent.Comp.NextFlash)
        {
            ent.Comp.NextFlash = _timing.CurTime + ent.Comp.Cooldown;
            foreach (var (target, _) in _lookup.GetEntitiesInRange<MobStateComponent>(Transform(args.User).Coordinates, ent.Comp.FlashRange))
            {
                if (_mobState.IsDead(target) || _cruciform.IsActiveBearer(target) ||
                    !_examine.InRangeUnOccluded(args.User, target, ent.Comp.FlashRange, predicate: null))
                    continue;
                _stun.TryKnockdown(target, ent.Comp.FlashStunDuration, force: true);
                if (TryComp<MobSkillComponent>(target, out var skills))
                    foreach (var skill in skills.skills.Keys.ToArray())
                        _skills.SetUniqueBuff((target, skills), ent.Comp.FlashBuffId, ent.Comp.FlashSkillPenalty, skill, ent.Comp.FlashDebuffDuration);
            }
        }
        args.Handled = true;
    }

    [SubscribeLocalEvent]
    private void OnShelterUse(Entity<LastShelterComponent> ent, ref UseInHandEvent args)
    {
        if (args.Handled)
            return;
        args.Handled = true;

        if (_timing.CurTime < ent.Comp.NextRecovery)
        {
            _popup.PopupEntity(Loc.GetString(ent.Comp.OfferExpires > _timing.CurTime
                    ? "oxyd-neotheology-shelter-scanning"
                    : "oxyd-neotheology-shelter-recharge"), args.User, args.User);
            return;
        }

        // Eris active_effect: the scan starts now and consumes the cooldown up
        // front, even when it comes back empty. Ghosts are asked first; loose
        // cruciforms are only the fallback once the offer times out.
        ent.Comp.NextRecovery = _timing.CurTime + ent.Comp.Cooldown;
        _popup.PopupEntity(Loc.GetString("oxyd-neotheology-shelter-scanning"), args.User, args.User);
        StartOffer(ent, args.User);
    }

    /// <summary>
    /// Eris request_player(): every ghost gets the offer at once and the first to
    /// accept inside the timeout wins. The offer rides a temporary action so it is
    /// visible to ghosts anywhere on the station, like Eris' alert() dialog.
    /// </summary>
    private void StartOffer(Entity<LastShelterComponent> ent, EntityUid user)
    {
        var comp = ent.Comp;
        comp.OfferUser = user;
        comp.OfferAccepted = false;
        comp.OfferExpires = _timing.CurTime + comp.OfferDuration;
        comp.OfferActions.Clear();

        var offered = false;
        foreach (var session in _player.Sessions)
        {
            if (session.AttachedEntity is not { } ghost || !HasComp<GhostComponent>(ghost) ||
                !TryComp<MindContainerComponent>(ghost, out var holder) || holder.Mind == null)
                continue;
            if (_actions.AddAction(ghost, OfferActionPrototype) is not { } action)
                continue;
            comp.OfferActions[ghost] = action;
            _popup.PopupCursor(Loc.GetString("oxyd-neotheology-shelter-offer"), session);
            offered = true;
        }

        if (!offered)
            ExpireOffer(ent); // Eris: request_player() returns null -> lost cruciforms.
        else
            EnsureComp<ActiveLastShelterOfferComponent>(ent);
    }

    [SubscribeLocalEvent]
    private void OnOfferAction(Entity<GhostComponent> ghost, ref LastShelterOfferActionEvent args)
    {
        var performer = args.Performer;
        var action = args.Action.Owner;
        var query = EntityQueryEnumerator<ActiveLastShelterOfferComponent, LastShelterComponent>();
        while (query.MoveNext(out var uid, out _, out var comp))
        {
            if (comp.OfferExpires is not { } expires || _timing.CurTime >= expires || comp.OfferAccepted ||
                !comp.OfferActions.TryGetValue(performer, out var granted) || granted != action)
                continue;
            comp.OfferAccepted = true;
            ClearOfferActions(comp);
            CloneDisciple((uid, comp), performer);
            return;
        }
    }

    /// <summary>
    /// Eris get_cruciform() mind branch: spawn the disciple body, write it into a
    /// cruciform with the cloning module, bind the accepting ghost's mind and ckey,
    /// then hand the cruciform to the shelter's user and delete the body.
    /// </summary>
    private void CloneDisciple(Entity<LastShelterComponent> ent, EntityUid ghost)
    {
        var comp = ent.Comp;
        var user = comp.OfferUser;
        comp.OfferUser = null;
        comp.OfferExpires = null;
        comp.OfferAccepted = false;
        RemComp<ActiveLastShelterOfferComponent>(ent);

        EntityUid? mindId = null;
        string? ckey = null;
        if (TryComp<MindContainerComponent>(ghost, out var holder) && holder.Mind is { } mid &&
            TryComp<MindComponent>(mid, out var mind))
        {
            mindId = mid;
            if (mind.UserId is { } userId && _player.TryGetSessionById(userId, out var session))
                ckey = session.Name;
        }
        if (mindId == null || user == null)
        {
            DeliverRecoveredOrFail(ent, user);
            return;
        }

        var body = _humanoids.SpawnRandomHumanoid(DiscipleSettingsPrototype,
            Transform(ent.Owner).Coordinates, "NT disciple");
        RandomizeDisciple(body);
        TeachLatin(body);

        if (_implants.AddImplant(body, NeoTheologyPrototypes.CruciformEnt) is not { } cruciform ||
            !TryComp<CruciformComponent>(cruciform, out var cruciformComp) ||
            !TryComp<ImplantedComponent>(body, out var implanted))
        {
            QueueDel(body);
            DeliverRecoveredOrFail(ent, user);
            return;
        }

        cruciformComp.EverActivated = true;
        cruciformComp.LastHolinessUpdate = _timing.CurTime;
        _modules.TryInstall(cruciform, cruciformComp, NeoTheologyPrototypes.CloningModule);
        _souls.WriteSnapshot(cruciform, cruciformComp);
        // Eris: M.ckey = MN.key; M.mind = MN — the saved soul is the ghost's mind.
        if (TryComp<CruciformSoulComponent>(cruciform, out var soul))
        {
            soul.MindId = mindId;
            soul.Ckey = ckey;
        }

        // Free the cruciform without ForceRemove (which would delete it): pull it
        // out of the implant container and clear both implant back-references.
        _containers.Remove(cruciform, implanted.ImplantContainer);
        cruciformComp.ImplantedEntity = null;
        if (TryComp<SubdermalImplantComponent>(cruciform, out var implantComp))
        {
            implantComp.ImplantedEntity = null;
            Dirty(cruciform, implantComp);
        }
        _cruciform.ActivateLooseCruciform(cruciform, cruciformComp);

        QueueDel(body);

        _transform.SetCoordinates(cruciform, Transform(ent.Owner).Coordinates);
        _hands.TryPickupAnyHand(user.Value, cruciform);
        _popup.PopupEntity(Loc.GetString("oxyd-neotheology-shelter-cloned"), user.Value, user.Value);
    }

    /// <summary>Eris: rand(STAT_LEVEL_ADEPT, STAT_LEVEL_PROF) on every stat.</summary>
    private void RandomizeDisciple(EntityUid body)
    {
        if (!TryComp<MobSkillComponent>(body, out var skills))
            return;
        foreach (var skill in _proto.EnumeratePrototypes<SkillPrototype>())
            skills.skills[skill.ID] = new[] { _random.Next(25, 61), 0 };
        // Eris also rolls a random oddity perk plus one of survivor/selfmedicated/
        // vagabond/merchant/inspiration; this fork has no perk system, so the
        // competent-stat spread is the mechanical equivalent.
    }

    private void TeachLatin(EntityUid body)
    {
        if (!TryComp<LanguageKnowledgeComponent>(body, out var languages))
            return;
        languages.speaking.Add(Latin);
        languages.understanding.Add(Latin);
        languages.chosen = Latin;
        Dirty(body, languages);
    }

    private void ClearOfferActions(LastShelterComponent comp)
    {
        foreach (var action in comp.OfferActions.Values)
        {
            if (!TerminatingOrDeleted(action))
                _actions.RemoveAction((action, null));
        }
        comp.OfferActions.Clear();
    }

    /// <summary>Eris request_player() timeout: nobody accepted, fall back to lost cruciforms.</summary>
    private void ExpireOffer(Entity<LastShelterComponent> ent)
    {
        var user = ent.Comp.OfferUser;
        ent.Comp.OfferUser = null;
        ent.Comp.OfferExpires = null;
        ent.Comp.OfferAccepted = false;
        RemComp<ActiveLastShelterOfferComponent>(ent);
        ClearOfferActions(ent.Comp);
        DeliverRecoveredOrFail(ent, user);
    }

    private void DeliverRecoveredOrFail(Entity<LastShelterComponent> ent, EntityUid? user)
    {
        if (user == null || TerminatingOrDeleted(user.Value))
            return;
        if (TryRecoverLoose(ent.Owner, user.Value, out _))
            _popup.PopupEntity(Loc.GetString("oxyd-neotheology-shelter-recovered"), user.Value, user.Value);
        else
            _popup.PopupEntity(Loc.GetString("oxyd-neotheology-shelter-empty"), user.Value, user.Value);
    }

    /// <summary>Recover an existing loose lost soul; do not steal an implant from a living body or machine.</summary>
    public bool TryRecover(EntityUid shelter, EntityUid user, out EntityUid? recovered)
    {
        recovered = null;
        if (!TryComp<LastShelterComponent>(shelter, out var state) || _timing.CurTime < state.NextRecovery ||
            !_hands.IsHolding(user, shelter))
            return false;
        state.NextRecovery = _timing.CurTime + state.Cooldown;
        return TryRecoverLoose(shelter, user, out recovered);
    }

    /// <summary>The lost_cruciforms scan, without the hold/cooldown gates the activation path owns.</summary>
    private bool TryRecoverLoose(EntityUid shelter, EntityUid user, out EntityUid? recovered)
    {
        recovered = null;
        var query = EntityQueryEnumerator<CruciformComponent, CruciformSoulComponent>();
        while (query.MoveNext(out var implant, out var comp, out var soul))
        {
            if (!comp.EverActivated || comp.ImplantedEntity != null || !soul.HasSnapshot || soul.MindId == null ||
                TerminatingOrDeleted(implant) || EntityManager.IsQueuedForDeletion(implant) ||
                _containers.TryGetContainingContainer((implant, null, null), out _))
                continue;
            _transform.SetCoordinates(implant, Transform(shelter).Coordinates);
            _hands.TryPickupAnyHand(user, implant);
            recovered = implant;
            return true;
        }
        return false;
    }
}
