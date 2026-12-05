using System.Collections.Frozen;
using Content.Server.Atmos.EntitySystems;
using Content.Shared._Oxyd.Medical;
using Content.Shared.Atmos;
using Content.Shared.Body;
using Content.Shared.Body.Components;
using Content.Shared.Body.Systems;
using Content.Shared.Chemistry.Components;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.Damage.Systems;
using Content.Shared.FixedPoint;
using Content.Shared.Interaction;
using Content.Shared.Medical.Cryogenics;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Components;
using Content.Shared.Mobs.Systems;
using Content.Shared.Nutrition.Components;
using Content.Shared.Nutrition.EntitySystems;
using Content.Shared.Popups;
using Content.Shared.Temperature.Components;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Medical;

/// <summary>
/// Eris organ-death model (resuscitate.tmpl / organs.dm):
/// - Dead bodies and exsanguinated / heartless mobs stop circulating oxygen, so organs accrue
///   anoxic damage until the brain is destroyed (<see cref="OxydTrueDeathComponent"/>).
/// - A destroyed brain always triggers true death even if blood is still pumping.
/// - Freezing a body (cryo pod, stasis bag, sub-zero temperature or atmosphere) pauses anoxic
///   progression and extends <see cref="OxydTimeOfDeathComponent.DiedAt"/> so the revive window
///   does not expire while frozen.
/// - Oxygenating chems in a pumping bloodstream prevent anoxic damage; applying oxygenating or
///   repair reagents directly to an extracted organ oxygenates or repairs it.
/// </summary>
public sealed partial class OxydOrganDeathSystem : EntitySystem
{
    [Dependency] private MobStateSystem _mobState = default!;
    [Dependency] private BloodstreamSystem _bloodstream = default!;
    [Dependency] private OxydWoundSystem _wounds = default!;
    [Dependency] private AtmosphereSystem _atmos = default!;
    [Dependency] private SharedSolutionContainerSystem _solutions = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private OpenableSystem _openable = default!;
    [Dependency] private IGameTiming _timing = default!;

    private const float TickInterval = 2f;
    private const float AnoxiaDamage = 1f;

    /// <summary>Below this fraction of reference blood volume, circulation fails completely.</summary>
    private const float MinPumpingBloodFraction = 0.25f;

    /// <summary>Below this fraction of reference blood volume, normal oxygen transport fails unless
    /// oxygenating reagents are circulating in the bloodstream.</summary>
    private const float NormalBloodFraction = 0.5f;

    private const float DirectApplyMaxUnits = 5f;
    private const float OxygenationSecondsPer5Units = 30f;
    private const float DirectRepairPerUnit = 2f;

    private static readonly FrozenSet<ProtoId<ReagentPrototype>> OxygenationReagents = new ProtoId<ReagentPrototype>[]
    {
        "Dexalin",
        "DexalinPlus",
        "Inaprovaline",
        "OxydMedSynthInaprovaline",
        "OxydMedPeridaxon",
    }.ToFrozenSet();

    private static readonly FrozenSet<ProtoId<ReagentPrototype>> OrganRepairReagents = new ProtoId<ReagentPrototype>[]
    {
        "OxydMedPeridaxon",
        "Tricordrazine",
        "Bicaridine",
        "Dermaline",
        "Dylovene",
        "OxydMedPolystem",
        "OxydMedAlkysine",
    }.ToFrozenSet();

    private float _updateRemaining;

    public override void Update(float frameTime)
    {
        _updateRemaining -= frameTime;
        if (_updateRemaining > 0)
            return;
        _updateRemaining = TickInterval;

        var query = EntityQueryEnumerator<OxydActiveOrganDeathComponent, BodyComponent, MobStateComponent>();
        while (query.MoveNext(out var uid, out _, out _, out var mobState))
        {
            if (HasComp<OxydTrueDeathComponent>(uid))
            {
                RemComp<OxydActiveOrganDeathComponent>(uid);
                continue;
            }

            // Freezing pauses anoxic progression AND pauses the resuscitation deadline clock.
            if (IsFrozen(uid))
            {
                if (mobState.CurrentState == MobState.Dead && TryComp<OxydTimeOfDeathComponent>(uid, out var tod))
                    tod.DiedAt += TimeSpan.FromSeconds(TickInterval);
                continue;
            }

            var organs = _wounds.GetOrgans(uid);
            if (organs.Count == 0)
            {
                if (mobState.CurrentState == MobState.Alive)
                    RemComp<OxydActiveOrganDeathComponent>(uid);
                continue;
            }

            // Brain destruction always triggers true death, even if blood is pumping.
            if (IsBrainDestroyed(organs))
            {
                TriggerTrueDeath(uid);
                continue;
            }

            if (IsOxygenated(uid, mobState, organs))
            {
                if (mobState.CurrentState == MobState.Alive && !HasVitalOrganDamage(organs))
                    RemComp<OxydActiveOrganDeathComponent>(uid);
                continue;
            }

            var brainDead = false;
            foreach (var (orgUid, organ, surg) in organs)
            {
                if (surg.Robotic)
                    continue;

                OxydWoundSystem.AddOrganDamage(surg, AnoxiaDamage);
                if (surg.OrganDamage >= OxydOrganSurgeryComponent.OrganMaxDamage)
                {
                    surg.OrganDamage = OxydOrganSurgeryComponent.OrganMaxDamage;
                    if (organ.Category == OxydOrganCategories.Brain)
                        brainDead = true;
                }
                Dirty(orgUid, surg);
                _wounds.SyncActiveState(orgUid, surg);
            }

            if (brainDead)
                TriggerTrueDeath(uid);
        }
    }

    /// <summary>Activates anoxic tracking on a body (e.g. after death, trauma, or organ loss).</summary>
    public void EnsureActive(EntityUid body)
    {
        if (!TerminatingOrDeleted(body) && HasComp<BodyComponent>(body) && !HasComp<OxydTrueDeathComponent>(body))
            EnsureComp<OxydActiveOrganDeathComponent>(body);
    }

    [SubscribeLocalEvent]
    private void OnMobStateChanged(MobStateChangedEvent args)
    {
        if (args.NewMobState != MobState.Alive)
            EnsureActive(args.Target);
    }

    /// <summary>
    /// Allows applying oxygenating or organ-repair reagents directly onto an extracted organ
    /// using an injector/syringe or an open reagent container.
    /// </summary>
    [SubscribeLocalEvent]
    private void OnOrganInteractUsing(Entity<OxydOrganSurgeryComponent> ent, ref InteractUsingEvent args)
    {
        if (args.Handled || ent.Comp.Robotic)
            return;

        if (!TryComp<OrganComponent>(ent.Owner, out var organ) || organ.Body != null)
            return;

        if (!TryGetSourceSolution(args.Used, out var sourceSolEnt, out var sourceSol) ||
            sourceSolEnt is not { } solEnt ||
            sourceSol.Volume <= FixedPoint2.Zero)
            return;

        var take = FixedPoint2.Min(sourceSol.Volume, FixedPoint2.New(DirectApplyMaxUnits));
        if (take <= FixedPoint2.Zero)
            return;

        var oxyUnits = 0f;
        var repairUnits = 0f;
        var scale = take.Float() / sourceSol.Volume.Float();
        foreach (var (reagent, qty) in sourceSol.Contents)
        {
            var protoId = new ProtoId<ReagentPrototype>(reagent.Prototype);
            var portion = qty.Float() * scale;
            if (OxygenationReagents.Contains(protoId))
                oxyUnits += portion;
            if (OrganRepairReagents.Contains(protoId))
                repairUnits += portion;
        }

        args.Handled = true;
        _solutions.SplitSolution(solEnt, take);

        if (oxyUnits <= 0f && repairUnits <= 0f)
        {
            _popup.PopupEntity(Loc.GetString("oxyd-organ-chem-no-effect", ("organ", Name(ent.Owner))),
                ent.Owner, args.User);
            return;
        }

        if (oxyUnits > 0f && !ent.Comp.Decayed)
        {
            var now = _timing.CurTime;
            var baseTime = ent.Comp.OxygenatedUntil > now ? ent.Comp.OxygenatedUntil : now;
            var extension = TimeSpan.FromSeconds(OxygenationSecondsPer5Units * (oxyUnits / DirectApplyMaxUnits));
            ent.Comp.OxygenatedUntil = baseTime + extension;
            _popup.PopupEntity(Loc.GetString("oxyd-organ-chem-oxygenated", ("organ", Name(ent.Owner))),
                ent.Owner, args.User);
        }

        if (repairUnits > 0f && !ent.Comp.Decayed && ent.Comp.OrganDamage > 0f)
        {
            OxydWoundSystem.ReduceOrganDamage(ent.Comp, repairUnits * DirectRepairPerUnit);
            _popup.PopupEntity(Loc.GetString("oxyd-organ-chem-repaired", ("organ", Name(ent.Owner))),
                ent.Owner, args.User);
        }

        Dirty(ent);
    }

    private bool TryGetSourceSolution(EntityUid item, out Entity<SolutionComponent>? solEnt, out Solution sol)
    {
        solEnt = null;
        sol = default!;

        if (HasComp<InjectorComponent>(item))
            return _solutions.TryGetSolution(item, "injector", out solEnt, out sol!);

        if (TryComp<OpenableComponent>(item, out var openable) && _openable.IsClosed(item, null, openable))
            return false;

        return _solutions.TryGetDrainableSolution(item, out solEnt, out sol!);
    }

    private void TriggerTrueDeath(EntityUid uid)
    {
        EnsureComp<OxydTrueDeathComponent>(uid);
        _mobState.ChangeMobState(uid, MobState.Dead);
        RemComp<OxydActiveOrganDeathComponent>(uid);
    }

    private static bool IsBrainDestroyed(
        List<(EntityUid Uid, OrganComponent Organ, OxydOrganSurgeryComponent Surgery)> organs)
    {
        var hasBrain = false;
        foreach (var (_, organ, surg) in organs)
        {
            if (organ.Category != OxydOrganCategories.Brain)
                continue;
            hasBrain = true;
            if (surg.OrganDamage >= OxydOrganSurgeryComponent.OrganMaxDamage || surg.Decayed)
                return true;
        }

        return !hasBrain;
    }

    private static bool HasVitalOrganDamage(
        List<(EntityUid Uid, OrganComponent Organ, OxydOrganSurgeryComponent Surgery)> organs)
    {
        foreach (var (_, organ, surg) in organs)
        {
            if ((organ.Category == OxydOrganCategories.Brain || organ.Category == OxydOrganCategories.Heart) &&
                surg.OrganDamage > 0f)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Eris "blood still pumping": dead bodies never pump blood; living/critical bodies need a viable
    /// heart and enough blood. Oxygenating chems in a pumping bloodstream oxygenate organs even with
    /// low blood (between 25% and 50%).
    /// </summary>
    private bool IsOxygenated(EntityUid body, MobStateComponent mobState,
        List<(EntityUid Uid, OrganComponent Organ, OxydOrganSurgeryComponent Surgery)> organs)
    {
        if (mobState.CurrentState == MobState.Dead)
            return false;

        if (!TryComp<BloodstreamComponent>(body, out var blood))
            return false;

        var bloodLevel = _bloodstream.GetBloodLevel((body, blood));
        if (bloodLevel < MinPumpingBloodFraction)
            return false;

        var hasViableHeart = false;
        foreach (var (_, organ, surg) in organs)
        {
            if (organ.Category != OxydOrganCategories.Heart)
                continue;
            if (surg.OrganDamage < OxydOrganSurgeryComponent.OrganMaxDamage && !surg.Decayed)
                hasViableHeart = true;
        }

        if (!hasViableHeart)
            return false;

        if (bloodLevel >= NormalBloodFraction)
            return true;

        return HasOxygenationChem(body);
    }

    private bool HasOxygenationChem(EntityUid body)
    {
        if (!_solutions.TryGetSolution(body, BloodstreamComponent.DefaultBloodSolutionName, out _, out var bloodSol))
            return false;

        foreach (var (reagent, qty) in bloodSol.Contents)
        {
            if (qty > FixedPoint2.Zero && OxygenationReagents.Contains(reagent.Prototype))
                return true;
        }

        return false;
    }

    /// <summary>Frozen bodies suspend anoxic progression (cryo pod, stasis, sub-zero
    /// TemperatureComponent on self/ancestors, or sub-zero/vacuum tile atmosphere).</summary>
    private bool IsFrozen(EntityUid uid)
    {
        var parent = uid;
        while (parent.IsValid())
        {
            if (HasComp<InsideCryoPodComponent>(parent) || HasComp<OxydInStasisComponent>(parent))
                return true;
            if (TryComp<TemperatureComponent>(parent, out var temp) && temp.Temperature <= Atmospherics.T0C)
                return true;
            parent = Transform(parent).ParentUid;
        }

        var mix = _atmos.GetContainingMixture(uid);
        return mix != null && mix.Temperature <= Atmospherics.T0C;
    }
}
