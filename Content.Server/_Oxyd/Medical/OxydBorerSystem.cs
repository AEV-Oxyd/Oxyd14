using Content.Server.DoAfter;
using Content.Shared._Oxyd.Medical;
using Content.Shared._Oxyd.Mobs;
using Content.Shared._Oxyd.NeoTheology.Components;
using Content.Shared.Administration.Logs;
using Content.Shared.Body;
using Content.Shared.Body.Components;
using Content.Shared.Chat;
using Content.Shared.Chemistry.Components;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.Clothing.Components;
using Content.Shared.Containers;
using Content.Shared.Damage;
using Content.Shared.Damage.Prototypes;
using Content.Shared.Damage.Systems;
using Content.Shared.Database;
using Content.Shared.DoAfter;
using Content.Shared.Inventory;
using Content.Shared.Medical;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Components;
using Content.Shared.Mobs.Systems;
using Content.Shared.Nutrition.Components;
using Content.Shared.Nutrition.EntitySystems;
using Content.Shared.Nutrition.Prototypes;
using Content.Shared.Popups;
using Content.Shared.Stunnable;
using Content.Shared.Verbs;
using Robust.Server.Containers;
using Robust.Shared.Containers;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Medical;

/// <summary>
/// Ports Eris mob/living/simple_animal/borer (borer.dm + borer_powers.dm), scoped to its
/// non-mind-control kit: a small slug that infests a humanoid through the ear canal,
/// lives in a container inside the host, and spends its regenerating "chemicals" pool on
/// secreting reagents into the host's bloodstream, paralyzing adjacent victims, and
/// reproduction. Verbs instead of a BUI, mirroring the Eris verb lists:
/// Infest / Paralyze Victim (standalone), Secrete / Reproduce / Release Host (in host).
/// </summary>
public sealed partial class OxydBorerSystem : EntitySystem
{
    [Dependency] private ContainerSystem _container = default!;
    [Dependency] private DoAfterSystem _doAfter = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private MobStateSystem _mobs = default!;
    [Dependency] private SharedStunSystem _stun = default!;
    [Dependency] private SharedSolutionContainerSystem _solutions = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private InventorySystem _inventory = default!;
    [Dependency] private DamageableSystem _damage = default!;
    [Dependency] private VomitSystem _vomit = default!;
    [Dependency] private SatiationSystem _satiation = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private IPrototypeManager _proto = default!;

    /// <summary>Eris "sugar" — host blood sugar makes the borer docile.</summary>
    private static readonly ProtoId<ReagentPrototype> Sugar = "Sugar";
    private static readonly ProtoId<SatiationTypePrototype> ChemicalsType = "Chemicals";

    private const float DefaultInfestResistanceMultiplier = 3f;

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        // Chemical regen is handled by SatiationSystem's linear extrapolation;
        // Update only ticks borers actively nested inside a host for brute regeneration.
        var now = _timing.CurTime;
        var query = EntityQueryEnumerator<OxydActiveNestedBorerComponent, OxydBorerComponent, MobStateComponent>();
        while (query.MoveNext(out var uid, out _, out var comp, out var mobState))
        {
            if (comp.Host == null || mobState.CurrentState == MobState.Dead)
            {
                RemCompDeferred<OxydActiveNestedBorerComponent>(uid);
                continue;
            }

            if (now < comp.NextUpdate)
                continue;
            comp.NextUpdate = now + TimeSpan.FromSeconds(comp.UpdateInterval);

            // Regenerate while nested (Eris adjustBruteLoss(-1) per Life tick).
            _damage.TryChangeDamage(uid,
                new DamageSpecifier(_proto.Index(comp.HostRegenDamageType), -comp.HostRegenBrutePerSecond),
                ignoreResistances: true);
        }
    }

    private float GetChemicals(EntityUid borer)
        => TryComp<SatiationComponent>(borer, out var sat)
            ? _satiation.GetValueOrNull((borer, sat), ChemicalsType) ?? 0f
            : 0f;

    private float GetMaxChemicals(EntityUid borer)
        => TryComp<SatiationComponent>(borer, out var sat)
            ? _satiation.GetMaximumValue((borer, sat), ChemicalsType) ?? 0f
            : 0f;

    private bool TrySpendChemicals(EntityUid borer, float cost)
    {
        if (!TryComp<SatiationComponent>(borer, out var sat))
            return false;

        var current = _satiation.GetValueOrNull((borer, sat), ChemicalsType) ?? 0f;
        if (current < cost)
            return false;

        _satiation.ModifyValue((borer, sat), ChemicalsType, -cost);
        return true;
    }

    private void SyncChemicalsSatiation(EntityUid borer, OxydBorerComponent comp)
    {
        if (TerminatingOrDeleted(borer))
            return;

        var evo = _proto.Index(comp.Evolution);
        var inHost = comp.Host != null;
        ProtoId<SatiationPrototype> targetProto;
        if (comp.BorerLevel > 0 && evo.Levels.Count > 0)
        {
            var tier = evo.Levels[Math.Min(comp.BorerLevel - 1, evo.Levels.Count - 1)];
            targetProto = inHost ? tier.InHostSatiation : tier.OutSatiation;
        }
        else
        {
            targetProto = inHost ? evo.BaseInHostSatiation : evo.BaseOutSatiation;
        }

        _satiation.SetSatiationPrototype((borer, EnsureComp<SatiationComponent>(borer)), ChemicalsType, targetProto, preserveValue: true);
    }

    private IEnumerable<ProtoId<ReagentPrototype>> GetUnlockedReagents(OxydBorerComponent comp)
    {
        var evo = _proto.Index(comp.Evolution);
        foreach (var r in evo.BaseReagents)
            yield return r;

        var unlockedTiers = Math.Min(comp.BorerLevel, evo.Levels.Count);
        for (var i = 0; i < unlockedTiers; i++)
        {
            foreach (var r in evo.Levels[i].Reagents)
                yield return r;
        }
    }

    private string GetBloodSolutionName(EntityUid host)
        => TryComp<BloodstreamComponent>(host, out var blood)
            ? blood.BloodSolutionName
            : BloodstreamComponent.DefaultBloodSolutionName;

    private void RefreshDocility(EntityUid host, EntityUid borer, OxydBorerComponent comp)
    {
        var docile = _solutions.TryGetSolution(host, GetBloodSolutionName(host), out _, out var blood) &&
                     blood.GetTotalPrototypeQuantity(Sugar) > 0;
        if (docile == comp.Docile)
            return;

        comp.Docile = docile;
        Dirty(borer, comp);
        _popup.PopupEntity(
            Loc.GetString(docile ? "oxyd-borer-docile-on" : "oxyd-borer-docile-off"),
            borer, borer);

        // Eris process_host(): docile forced-release of a controlled host.
        if (docile && comp.Controlling)
        {
            _popup.PopupEntity(Loc.GetString("oxyd-borer-docile-control"), host, host, PopupType.LargeCaution);
            DetachControl(borer, comp, host);
        }
    }

    [SubscribeLocalEvent]
    private void OnHostSolutionChanged(Entity<OxydBorerHostComponent> ent, ref SolutionChangedEvent args)
    {
        if (ent.Comp.Borer is not { } borer ||
            !TryComp<OxydBorerComponent>(borer, out var borerComp) ||
            args.Solution.Comp.Id != GetBloodSolutionName(ent.Owner))
        {
            return;
        }

        RefreshDocility(ent.Owner, borer, borerComp);
    }

    [SubscribeLocalEvent]
    private void OnMobHideAttempt(Entity<OxydBorerComponent> ent, ref OxydMobHideAttemptEvent args)
    {
        if (ent.Comp.Host != null)
            args.Cancelled = true;
    }

    [SubscribeLocalEvent]
    private void OnCruciformInfestDelay(Entity<CruciformBearerComponent> ent, ref GetInfestDelayEvent args)
    {
        args.Delay *= DefaultInfestResistanceMultiplier;
        args.ShowImplantNotice = true;
    }

    [SubscribeLocalEvent]
    private void OnInfestProtectionDirect(Entity<OxydInfestProtectionComponent> ent, ref GetInfestDelayEvent args)
    {
        ApplyInfestProtection(ent.Comp, ref args);
    }

    [SubscribeLocalEvent]
    private void OnInfestProtectionRelayed(Entity<OxydInfestProtectionComponent> ent, ref InventoryRelayedEvent<GetInfestDelayEvent> args)
    {
        ApplyInfestProtection(ent.Comp, ref args.Args);
        args.Args.HeadgearHandled = true;
    }

    [SubscribeLocalEvent]
    private void OnDefaultHeadgearInfestDelay(Entity<ClothingComponent> ent, ref InventoryRelayedEvent<GetInfestDelayEvent> args)
    {
        if (args.Args.HeadgearHandled || args.Args.Blocked)
            return;

        if (!_inventory.CanUnequip(args.Args.Host, args.Args.Host, "head", out _))
        {
            args.Args.Blocked = true;
            args.Args.BlockPopup ??= "oxyd-borer-infest-protected";
            args.Args.HeadgearHandled = true;
            return;
        }

        args.Args.Delay *= DefaultInfestResistanceMultiplier;
        args.Args.HeadgearHandled = true;
    }

    private static void ApplyInfestProtection(OxydInfestProtectionComponent comp, ref GetInfestDelayEvent args)
    {
        if (comp.Block)
        {
            args.Blocked = true;
            args.BlockPopup ??= comp.Notice ?? "oxyd-borer-infest-protected";
            return;
        }

        args.Delay *= comp.DelayMultiplier;
    }

    // ------------------------------------------------------------------
    // Verbs
    // ------------------------------------------------------------------
    // Standalone abilities: alt verbs on the potential victim/host, shown to nearby borers
    // (BodyComponent+InteractionVerb is already claimed by OxydSurgerySystem).
    // In-host abilities: self verbs on the borer (it cannot click the host from inside).

    [SubscribeLocalEvent]
    private void AddTargetVerbs(EntityUid uid, BodyComponent comp, GetVerbsEvent<AlternativeVerb> args)
    {
        if (!args.CanInteract || _mobs.IsDead(args.User) || args.User == uid)
            return;

        // A host whose borer is in control (its mind drives this body) gets the
        // psychic verbs — Eris abilities_in_control (psychic_whisper / commune).
        if (TryComp<OxydBorerHostComponent>(args.User, out var userHost) &&
            userHost.Borer is { } driver &&
            TryComp<OxydBorerComponent>(driver, out var driverComp) &&
            driverComp.Controlling)
        {
            AddPsychicVerbs(args, driver, driverComp, uid);
            return;
        }

        // Only a living, free-roaming borer adjacent to the victim sees these.
        if (!TryComp<OxydBorerComponent>(args.User, out var borer) || borer.Host != null)
            return;

        // Eris standalone abilities also include commune/psychic whisper.
        AddPsychicVerbs(args, args.User, borer, uid);

        var target = uid;
        args.Verbs.Add(new AlternativeVerb
        {
            Text = Loc.GetString("oxyd-borer-verb-infest"),
            Act = () => TryStartInfest(args.User, borer, target),
            Priority = -5,
        });

        var paralyzeDisabled = _timing.CurTime < borer.LastParalyze + borer.ParalyzeCooldown;
        args.Verbs.Add(new AlternativeVerb
        {
            Text = Loc.GetString("oxyd-borer-verb-paralyze"),
            Act = () => TryParalyze(args.User, borer, target),
            Disabled = paralyzeDisabled,
            Message = paralyzeDisabled ? Loc.GetString("oxyd-borer-paralyze-cooldown") : null,
            Priority = -6,
        });
    }

    [SubscribeLocalEvent]
    private void AddInHostVerbs(EntityUid uid, OxydBorerComponent comp, GetVerbsEvent<InnateVerb> args)
    {
        if (args.User != uid || _mobs.IsDead(uid))
            return;

        var category = new VerbCategory(Loc.GetString("oxyd-borer-verb-category"), null);

        // Standalone hiding is handled by generalized SharedOxydMobHideSystem.
        if (comp.Host == null)
            return;

        // In-control borers drive the host body; their verbs move to the host.
        if (comp.Controlling)
            return;

        var host = comp.Host.Value;

        foreach (var reagent in GetUnlockedReagents(comp))
        {
            var name = _proto.TryIndex(reagent, out var proto) ? proto.LocalizedName : reagent.Id;
            var id = reagent;
            args.Verbs.Add(new InnateVerb
            {
                Text = Loc.GetString("oxyd-borer-verb-secrete", ("reagent", name)),
                Category = category,
                Act = () => TrySecrete(uid, comp, host, id),
            });
        }

        args.Verbs.Add(new InnateVerb
        {
            Text = Loc.GetString("oxyd-borer-verb-reproduce"),
            Category = category,
            Act = () => TryReproduce(uid, comp, host),
        });

        args.Verbs.Add(new InnateVerb
        {
            Text = Loc.GetString("oxyd-borer-verb-assume-control"),
            Category = category,
            Act = () => TryStartAssumeControl(uid, comp, host),
        });

        args.Verbs.Add(new InnateVerb
        {
            Text = Loc.GetString("oxyd-borer-verb-read-mind"),
            Category = category,
            Act = () => TryReadMind(uid, comp, host),
        });

        args.Verbs.Add(new InnateVerb
        {
            Text = Loc.GetString("oxyd-borer-verb-write-mind"),
            Category = category,
            Act = () => TryWriteMind(uid, comp, host),
        });

        args.Verbs.Add(new InnateVerb
        {
            Text = Loc.GetString("oxyd-borer-verb-speak-to-host"),
            Category = category,
            Act = () => TrySpeakToHost(uid, comp, host),
        });

        args.Verbs.Add(new InnateVerb
        {
            Text = Loc.GetString("oxyd-borer-verb-say-host"),
            Category = category,
            Act = () => TryForceHostSpeech(uid, comp, host, InGameICChatType.Speak),
        });

        args.Verbs.Add(new InnateVerb
        {
            Text = Loc.GetString("oxyd-borer-verb-whisper-host"),
            Category = category,
            Act = () => TryForceHostSpeech(uid, comp, host, InGameICChatType.Whisper),
        });

        args.Verbs.Add(new InnateVerb
        {
            Text = Loc.GetString("oxyd-borer-verb-release"),
            Category = category,
            Act = () => TryStartRelease(uid, comp, host),
        });
    }

    // ------------------------------------------------------------------
    // Infest (Eris: 2.5s do_mob, x3 with headgear or NT implant)
    // ------------------------------------------------------------------

    private void TryStartInfest(EntityUid borer, OxydBorerComponent comp, EntityUid host)
    {
        if (comp.Host != null || _mobs.IsDead(borer))
            return;

        if (_mobs.IsDead(host))
        {
            _popup.PopupEntity(Loc.GetString("oxyd-borer-infest-dead"), borer, borer);
            return;
        }

        // Eris: cannot infest someone already infested.
        if (HasComp<OxydBorerHostComponent>(host))
        {
            _popup.PopupEntity(Loc.GetString("oxyd-borer-infest-occupied"), borer, borer);
            return;
        }

        var delayEv = new GetInfestDelayEvent(borer, host, comp.InfestDelay);
        RaiseLocalEvent(host, ref delayEv);
        if (TryComp<InventoryComponent>(host, out var inv))
            _inventory.RelayEvent((host, inv), ref delayEv);

        if (delayEv.ShowImplantNotice)
            _popup.PopupEntity(Loc.GetString("oxyd-borer-infest-implant"), borer, borer);

        if (delayEv.Blocked)
        {
            _popup.PopupEntity(Loc.GetString(delayEv.BlockPopup ?? "oxyd-borer-infest-protected"), borer, borer);
            return;
        }

        var delay = delayEv.Delay;

        _popup.PopupEntity(Loc.GetString("oxyd-borer-infest-start-host"), host, host, PopupType.MediumCaution);
        _popup.PopupEntity(Loc.GetString("oxyd-borer-infest-start", ("host", host)), borer, borer);

        _doAfter.TryStartDoAfter(new DoAfterArgs(EntityManager, borer, delay,
            new OxydBorerInfestDoAfterEvent(), borer, target: host)
        {
            BreakOnMove = true,
            BreakOnDamage = true,
            NeedHand = false,
        });
    }

    [SubscribeLocalEvent]
    private void OnInfestDone(EntityUid uid, OxydBorerComponent comp, OxydBorerInfestDoAfterEvent args)
    {
        if (args.Handled || args.Cancelled || args.Target is not { } host || comp.Host != null)
            return;
        args.Handled = true;

        if (HasComp<OxydBorerHostComponent>(host) || _mobs.IsDead(uid))
            return;

        var hostComp = EnsureComp<OxydBorerHostComponent>(host);
        hostComp.BorerContainer ??= _container.EnsureContainer<Container>(host, OxydBorerHostComponent.BorerContainerId);
        if (!_container.Insert(uid, hostComp.BorerContainer))
            return;

        comp.Host = host;
        hostComp.Borer = uid;
        EnsureComp<OxydActiveNestedBorerComponent>(uid);
        SyncChemicalsSatiation(uid, comp);
        RefreshDocility(host, uid, comp);
        Dirty(uid, comp);
        Dirty(host, hostComp);

        _adminLogger.Add(LogType.Action, LogImpact.High,
            $"{ToPrettyString(uid):user} infested {ToPrettyString(host):target}");
        _popup.PopupEntity(Loc.GetString("oxyd-borer-infest-done", ("host", host)), uid, uid);
        _popup.PopupEntity(Loc.GetString("oxyd-borer-infest-done-host"), host, host, PopupType.LargeCaution);
    }

    // ------------------------------------------------------------------
    // In-host abilities
    // ------------------------------------------------------------------

    private void TrySecrete(EntityUid borer, OxydBorerComponent comp, EntityUid host, ProtoId<ReagentPrototype> reagent)
    {
        if (comp.Host != host || _mobs.IsDead(borer))
            return;

        if (comp.Docile)
        {
            _popup.PopupEntity(Loc.GetString("oxyd-borer-docile"), borer, borer);
            return;
        }

        if (GetChemicals(borer) < comp.SecreteCost)
        {
            _popup.PopupEntity(Loc.GetString("oxyd-borer-not-enough-chems"), borer, borer);
            return;
        }

        if (!_solutions.TryGetSolution(host, GetBloodSolutionName(host),
                out var bloodEnt, out var blood))
            return;

        if (!_solutions.TryAddReagent(bloodEnt.Value, reagent, comp.SecreteAmount))
            return;

        TrySpendChemicals(borer, comp.SecreteCost);
        _adminLogger.Add(LogType.ForceFeed, LogImpact.Medium,
            $"{ToPrettyString(borer):user} secreted {comp.SecreteAmount}u of {reagent} into {ToPrettyString(host):target}");

        var name = _proto.TryIndex(reagent, out var proto) ? proto.LocalizedName : reagent.Id;
        _popup.PopupEntity(Loc.GetString("oxyd-borer-secreted",
            ("reagent", name), ("amount", blood.GetTotalPrototypeQuantity(reagent).Float())), borer, borer);
    }

    private void TryReproduce(EntityUid borer, OxydBorerComponent comp, EntityUid host)
    {
        if (comp.Host != host || _mobs.IsDead(borer))
            return;

        if (comp.Docile)
        {
            _popup.PopupEntity(Loc.GetString("oxyd-borer-docile"), borer, borer);
            return;
        }

        var cost = MathF.Round(GetMaxChemicals(borer) * comp.ReproduceFraction);
        if (!TrySpendChemicals(borer, cost))
        {
            _popup.PopupEntity(Loc.GetString("oxyd-borer-reproduce-poor", ("cost", cost)), borer, borer);
            return;
        }

        comp.HasReproduced = true;
        Dirty(borer, comp);
        AddExp(borer, comp, comp.ReproduceExp);

        // Eris: host heaves violently, expelling vomit and a wriggling young.
        _vomit.Vomit(host, force: true);
        Spawn(comp.ReproducePrototype, Transform(host).Coordinates);
        _adminLogger.Add(LogType.Action, LogImpact.High,
            $"{ToPrettyString(borer):user} reproduced inside {ToPrettyString(host):target}");
        _popup.PopupEntity(Loc.GetString("oxyd-borer-reproduce-host"), host, host, PopupType.LargeCaution);
        _popup.PopupEntity(Loc.GetString("oxyd-borer-reproduce"), borer, borer);
    }

    // ------------------------------------------------------------------
    // Control-state verbs — on the HOST entity while the borer's mind drives it
    // (Eris abilities_in_control: release_control / talk_host / spawn_larvae)
    // ------------------------------------------------------------------

    [SubscribeLocalEvent]
    private void AddControlVerbs(EntityUid uid, OxydBorerHostComponent comp, GetVerbsEvent<InnateVerb> args)
    {
        if (args.User != uid ||
            comp.Borer is not { } borer ||
            !TryComp<OxydBorerComponent>(borer, out var borerComp) ||
            !borerComp.Controlling)
            return;

        var category = new VerbCategory(Loc.GetString("oxyd-borer-verb-category"), null);

        args.Verbs.Add(new InnateVerb
        {
            Text = Loc.GetString("oxyd-borer-verb-release-control"),
            Category = category,
            Act = () => TryReleaseControl(borer, borerComp, uid),
        });

        args.Verbs.Add(new InnateVerb
        {
            Text = Loc.GetString("oxyd-borer-verb-talk-captive"),
            Category = category,
            Act = () => TryTalkToCaptive(borer, borerComp, uid),
        });

        // Eris abilities_in_control also includes spawn_larvae (same reproduce).
        args.Verbs.Add(new InnateVerb
        {
            Text = Loc.GetString("oxyd-borer-verb-reproduce"),
            Category = category,
            Act = () => TryReproduce(borer, borerComp, uid),
        });
    }

    /// <summary>Captive brain verbs (Eris captive_brain say + process_resist).</summary>
    [SubscribeLocalEvent]
    private void AddCaptiveVerbs(EntityUid uid, OxydBorerCaptiveComponent comp, GetVerbsEvent<InnateVerb> args)
    {
        if (args.User != uid)
            return;

        var category = new VerbCategory(Loc.GetString("oxyd-borer-verb-category"), null);

        args.Verbs.Add(new InnateVerb
        {
            Text = Loc.GetString("oxyd-borer-verb-captive-whisper"),
            Category = category,
            Act = () => TryCaptiveWhisper(uid, comp),
        });

        args.Verbs.Add(new InnateVerb
        {
            Text = Loc.GetString("oxyd-borer-verb-captive-resist"),
            Category = category,
            Act = () => TryStartResist(uid, comp),
        });
    }

    /// <summary>Psychic Whisper + Commune on a victim — usable by a free borer or a
    /// controlled host (Eris commune / psychic_whisper).</summary>
    private void AddPsychicVerbs(GetVerbsEvent<AlternativeVerb> args, EntityUid borerEnt,
        OxydBorerComponent borerComp, EntityUid victim)
    {
        var category = new VerbCategory(Loc.GetString("oxyd-borer-verb-category"), null);
        var user = args.User;
        var target = victim;

        args.Verbs.Add(new AlternativeVerb
        {
            Text = Loc.GetString("oxyd-borer-verb-psychic-whisper"),
            Category = category,
            Act = () => TryPsychicWhisper(user, target),
            Priority = -7,
        });

        args.Verbs.Add(new AlternativeVerb
        {
            Text = Loc.GetString("oxyd-borer-verb-commune"),
            Category = category,
            Act = () => TryCommune(borerEnt, user, target),
            Priority = -8,
        });
    }

    private void TryStartRelease(EntityUid borer, OxydBorerComponent comp, EntityUid host)
    {
        if (comp.Host != host || _mobs.IsDead(borer))
            return;

        if (comp.Docile)
        {
            _popup.PopupEntity(Loc.GetString("oxyd-borer-docile"), borer, borer);
            return;
        }

        _popup.PopupEntity(Loc.GetString("oxyd-borer-release-start"), borer, borer);
        if (!_mobs.IsDead(host))
            _popup.PopupEntity(Loc.GetString("oxyd-borer-release-start-host"), host, host, PopupType.MediumCaution);

        _doAfter.TryStartDoAfter(new DoAfterArgs(EntityManager, borer, comp.ReleaseDelay,
            new OxydBorerReleaseDoAfterEvent(), borer, target: host)
        {
            BreakOnMove = false,
            BreakOnDamage = false,
            NeedHand = false,
        });
    }

    [SubscribeLocalEvent]
    private void OnReleaseDone(EntityUid uid, OxydBorerComponent comp, OxydBorerReleaseDoAfterEvent args)
    {
        if (args.Handled || args.Cancelled)
            return;
        args.Handled = true;

        if (comp.Host is not { } host)
            return;

        LeaveHost(uid, comp, host);

        _popup.PopupEntity(Loc.GetString("oxyd-borer-release-done", ("host", host)), uid, uid);
        _popup.PopupEntity(Loc.GetString("oxyd-borer-release-done-host"), host, host, PopupType.LargeCaution);
    }

    /// <summary>Ejects the borer onto the host's turf and clears both sides of the link.</summary>
    private void LeaveHost(EntityUid borer, OxydBorerComponent comp, EntityUid host)
    {
        // Eris release_host(): detach control first so both minds go home.
        if (comp.Controlling)
            DetachControl(borer, comp, host);

        var coords = Transform(host).Coordinates;
        if (TryComp<OxydBorerHostComponent>(host, out var hostComp))
        {
            if (hostComp.BorerContainer.Contains(borer))
                _container.Remove(borer, hostComp.BorerContainer);
            hostComp.Borer = null;
            RemComp<OxydBorerHostComponent>(host);
        }

        comp.Host = null;
        comp.Docile = false;
        RemCompDeferred<OxydActiveNestedBorerComponent>(borer);
        SyncChemicalsSatiation(borer, comp);
        Dirty(borer, comp);
        _transform.SetCoordinates(borer, coords);
    }

    // ------------------------------------------------------------------
    // Paralyze Victim (Eris: 1min cooldown, 10 chemicals, fear freezes limbs)
    // ------------------------------------------------------------------

    private void TryParalyze(EntityUid borer, OxydBorerComponent comp, EntityUid victim)
    {
        if (_mobs.IsDead(borer) || comp.Host != null)
            return;

        var now = _timing.CurTime;
        if (now < comp.LastParalyze + comp.ParalyzeCooldown)
        {
            var left = (int) (comp.LastParalyze + comp.ParalyzeCooldown - now).TotalSeconds;
            _popup.PopupEntity(Loc.GetString("oxyd-borer-paralyze-cooldown-in", ("seconds", left)), borer, borer);
            return;
        }

        if (GetChemicals(borer) < comp.ParalyzeCost)
        {
            _popup.PopupEntity(Loc.GetString("oxyd-borer-not-enough-chems"), borer, borer);
            return;
        }

        if (_mobs.IsDead(victim) || HasComp<OxydBorerHostComponent>(victim))
            return;

        TrySpendChemicals(borer, comp.ParalyzeCost);
        comp.LastParalyze = now;
        Dirty(borer, comp);
        _adminLogger.Add(LogType.Action, LogImpact.High,
            $"{ToPrettyString(borer):user} paralyzed {ToPrettyString(victim):target}");

        _stun.TryUpdateParalyzeDuration(victim, comp.ParalyzeDuration);
        _stun.TryKnockdown(victim, comp.ParalyzeDuration, force: true);

        _popup.PopupEntity(Loc.GetString("oxyd-borer-paralyze", ("victim", victim)), borer, borer);
        _popup.PopupEntity(Loc.GetString("oxyd-borer-paralyze-victim"), victim, victim, PopupType.LargeCaution);
    }

    // ------------------------------------------------------------------
    // Lifecycle / upkeep
    // ------------------------------------------------------------------

    [SubscribeLocalEvent]
    private void OnBorerStateChanged(EntityUid uid, OxydBorerComponent comp, MobStateChangedEvent args)
    {
        // Eris death(): detach control, then a dead borer falls out of its host.
        if (args.NewMobState == MobState.Dead && comp.Host is { } host)
        {
            if (comp.Controlling)
                DetachControl(uid, comp, host);
            LeaveHost(uid, comp, host);
        }
    }

    [SubscribeLocalEvent]
    private void OnBorerShutdown(EntityUid uid, OxydBorerComponent comp, ComponentShutdown args)
    {
        if (comp.Host is { } host && comp.Controlling)
            DetachControl(uid, comp, host);

        if (comp.Host is { } h && TryComp<OxydBorerHostComponent>(h, out var hostComp))
        {
            hostComp.Borer = null;
            RemCompDeferred<OxydBorerHostComponent>(h);
        }
        comp.Host = null;
    }

    [SubscribeLocalEvent]
    private void OnHostStateChanged(EntityUid uid, OxydBorerHostComponent comp, MobStateChangedEvent args)
    {
        // Eris host_death(): control stops instantly; the borer stays inside the corpse.
        if (args.NewMobState == MobState.Dead && comp.Borer is { } borer)
        {
            if (TryComp<OxydBorerComponent>(borer, out var borerComp) && borerComp.Controlling)
            {
                DetachControl(borer, borerComp, uid);
                _popup.PopupEntity(Loc.GetString("oxyd-borer-control-stopped"), borer, borer, PopupType.LargeCaution);
            }
            _popup.PopupEntity(Loc.GetString("oxyd-borer-host-died"), borer, borer, PopupType.LargeCaution);
        }
    }

    /// <summary>Borer pulled out of the host container by anything other than LeaveHost
    /// (admin verbs, other container ops) — keep both sides consistent.</summary>
    [SubscribeLocalEvent]
    private void OnBorerRemoved(EntityUid uid, OxydBorerHostComponent comp, EntRemovedFromContainerMessage args)
    {
        if (args.Container.ID != OxydBorerHostComponent.BorerContainerId)
            return;

        var borer = args.Entity;
        comp.Borer = null;
        RemCompDeferred<OxydBorerHostComponent>(uid);

        if (TryComp<OxydBorerComponent>(borer, out var borerComp))
        {
            borerComp.Host = null;
            borerComp.Docile = false;
            RemCompDeferred<OxydActiveNestedBorerComponent>(borer);
            SyncChemicalsSatiation(borer, borerComp);
            Dirty(borer, borerComp);
        }
    }

    /// <summary>Gibbed/deleted hosts free the borer instead of deleting it with them.</summary>
    [SubscribeLocalEvent]
    private void OnHostTerminating(EntityUid uid, OxydBorerHostComponent comp, EntityTerminatingEvent args)
    {
        if (comp.Borer is { } borer && !TerminatingOrDeleted(borer))
        {
            _container.Remove(borer, comp.BorerContainer);
            if (TryComp<OxydBorerComponent>(borer, out var borerComp))
            {
                borerComp.Host = null;
                borerComp.Docile = false;
                RemCompDeferred<OxydActiveNestedBorerComponent>(borer);
                SyncChemicalsSatiation(borer, borerComp);
                Dirty(borer, borerComp);
            }
        }
    }
}
