using Content.Server.Atmos.EntitySystems;
using Content.Shared._Oxyd.Medical;
using Content.Shared.Atmos;
using Content.Shared.Body;
using Content.Shared.Examine;
using Content.Shared.Medical.Cryogenics;
using Content.Shared.Random.Helpers;
using Content.Shared.Temperature.Components;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Medical;

/// <summary>
/// Eris organ Process(): an organic organ out of a body decays (prob(5) per
/// tick -> +12 damage) unless it sits in a stasis container (organ freezer,
/// smartfridge, stasis/cryo bag) or was directly bathed in oxygenating chems.
/// Freezing slows degradation significantly (prob(10) -> +2 damage vs 0.6/tick
/// average at room temperature). At max damage the organ dies (ORGAN_DEAD):
/// examine shows "The decay has set in." and transplant is refused.
/// </summary>
public sealed partial class OxydOrganDecaySystem : EntitySystem
{
    [Dependency] private AtmosphereSystem _atmos = default!;
    [Dependency] private OxydOrganDeathSystem _organDeath = default!;
    [Dependency] private IGameTiming _timing = default!;

    private const float TickInterval = 2f;
    private const int DecayChance = 5;
    private const float DecayDamage = 12f;

    /// <summary>Freezing halts metabolic decay and deals slower cold damage instead
    /// (0.2 avg dmg/tick vs 0.6 avg dmg/tick at room temperature).</summary>
    private const int FreezeDamageChance = 10;
    private const float FreezeDamage = 2f;

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        var now = _timing.CurTime;

        var query = EntityQueryEnumerator<OutOfBodyComponent, OxydOrganSurgeryComponent>();
        while (query.MoveNext(out var uid, out _, out var surg))
        {
            if (TryComp<OrganComponent>(uid, out var organ) && organ.Body != null)
            {
                RemComp<OutOfBodyComponent>(uid);
                continue;
            }

            if (surg.Decayed || surg.Robotic)
            {
                RemComp<OutOfBodyComponent>(uid);
                continue;
            }

            if (now < surg.NextDecay)
                continue;

            surg.NextDecay = now + TimeSpan.FromSeconds(TickInterval);

            if (InStasis(uid) || now < surg.OxygenatedUntil)
                continue;

            // Frozen organs skip metabolic decay and take slower cold damage.
            if (IsFrozen(uid))
            {
                if (SharedRandomExtensions.PredictedProb(_timing, FreezeDamageChance / 100f, GetNetEntity(uid)))
                {
                    OxydWoundSystem.AddOrganDamage(surg, FreezeDamage);
                    if (surg.OrganDamage >= OxydOrganSurgeryComponent.OrganMaxDamage)
                    {
                        surg.OrganDamage = OxydOrganSurgeryComponent.OrganMaxDamage;
                        surg.Decayed = true;
                        RemComp<OutOfBodyComponent>(uid);
                    }
                    Dirty(uid, surg);
                }
                continue;
            }

            // OXYD: per-organ scheduled roll on a predicted stream so it doesn't
            // shift the global RNG sequence mid-frame.
            if (!SharedRandomExtensions.PredictedProb(_timing, DecayChance / 100f, GetNetEntity(uid)))
                continue;

            OxydWoundSystem.AddOrganDamage(surg, DecayDamage);
            if (surg.OrganDamage >= OxydOrganSurgeryComponent.OrganMaxDamage)
            {
                surg.OrganDamage = OxydOrganSurgeryComponent.OrganMaxDamage;
                surg.Decayed = true;
                RemComp<OutOfBodyComponent>(uid);
            }
            Dirty(uid, surg);
        }
    }

    [SubscribeLocalEvent]
    private void OnOrganMapInit(Entity<OrganComponent> ent, ref MapInitEvent args)
    {
        if (TerminatingOrDeleted(ent.Owner))
            return;

        var surg = EnsureComp<OxydOrganSurgeryComponent>(ent);
        if (ent.Comp.Body == null && !surg.Decayed && !surg.Robotic)
            EnsureComp<OutOfBodyComponent>(ent);
    }

    [SubscribeLocalEvent]
    private void OnOrganRemoved(Entity<OrganComponent> ent, ref OrganGotRemovedEvent args)
    {
        _organDeath.EnsureActive(args.Target);

        // Body deletion removes organs while they are already terminating. Adding a
        // component there throws and takes the server down.
        if (TerminatingOrDeleted(ent.Owner))
            return;

        var surg = EnsureComp<OxydOrganSurgeryComponent>(ent);
        if (!surg.Decayed && !surg.Robotic)
            EnsureComp<OutOfBodyComponent>(ent);
    }

    [SubscribeLocalEvent]
    private void OnOrganInserted(Entity<OrganComponent> ent, ref OrganGotInsertedEvent args)
    {
        RemComp<OutOfBodyComponent>(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnExamined(Entity<OxydOrganSurgeryComponent> ent, ref ExaminedEvent args)
    {
        if (ent.Comp.Decayed)
            args.PushMarkup(Loc.GetString("oxyd-organ-decayed"));
    }

    /// <summary>True when the organ is cryo-preserved or below freezing —
    /// inside a cryo pod, itself/an ancestor under 0°C, or in sub-zero/vacuum atmosphere.</summary>
    private bool IsFrozen(EntityUid uid)
    {
        var parent = uid;
        while (parent.IsValid())
        {
            if (HasComp<InsideCryoPodComponent>(parent))
                return true;
            if (TryComp<TemperatureComponent>(parent, out var temp) && temp.Temperature <= Atmospherics.T0C)
                return true;
            parent = Transform(parent).ParentUid;
        }

        var mix = _atmos.GetContainingMixture(uid);
        return mix != null && mix.Temperature <= Atmospherics.T0C;
    }

    /// <summary>True when any entity up the container chain suspends organ decay.</summary>
    private bool InStasis(EntityUid uid)
    {
        var parent = Transform(uid).ParentUid;
        while (parent.IsValid())
        {
            if (HasComp<OxydOrganStasisComponent>(parent))
                return true;
            parent = Transform(parent).ParentUid;
        }
        return false;
    }
}
