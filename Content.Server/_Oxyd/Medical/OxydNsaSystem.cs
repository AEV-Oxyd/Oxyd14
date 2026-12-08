using Content.Shared._Oxyd.Medical;
using Content.Shared.Body;
using Content.Shared.Body.Components;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.EntityEffects;
using Content.Shared.Metabolism;
using Content.Shared.Mobs.Systems;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Medical;

/// <summary>
/// Activates NSA tracking on any mob metabolising a reagent with an <see cref="Nsa"/> effect
/// so players receive <see cref="OxydNsaComponent"/> automatically without adding it to every
/// species prototype up front.
/// </summary>
public sealed partial class OxydNsaEntityEffectSystem : EntityEffectSystem<BloodstreamComponent, Nsa>
{
    [Dependency] private OxydNsaSystem _nsa = default!;

    protected override void Effect(Entity<BloodstreamComponent> entity, ref EntityEffectEvent<Nsa> args)
    {
        _nsa.Activate(entity.Owner);
    }
}

/// <summary>
/// Applies <see cref="DamageOrgan"/> entity effects to the first matching organ category on a body.
/// </summary>
public sealed partial class DamageOrganEntityEffectSystem : EntityEffectSystem<BodyComponent, DamageOrgan>
{
    [Dependency] private OxydWoundSystem _wounds = default!;

    protected override void Effect(Entity<BodyComponent> entity, ref EntityEffectEvent<DamageOrgan> args)
    {
        var amount = args.Effect.Amount * args.Scale;
        if (amount <= 0f)
            return;

        foreach (var organ in _wounds.GetOrgans(entity.Owner))
        {
            if (organ.Organ.Category != args.Effect.Organ)
                continue;

            OxydWoundSystem.AddOrganDamage(organ.Surgery, amount);
            Dirty(organ.Uid, organ.Surgery);
            _wounds.SyncActiveState(organ.Uid, organ.Surgery);
            break;
        }
    }
}

/// <summary>
/// Nervous System Accumulation (Eris NSA). Recomputes <see cref="OxydNsaComponent.Current"/>
/// event-driven when bloodstream reagents change (never rebuilt on every tick), caches reagent
/// NSA weights on prototype reload, and drives threshold effects through
/// <see cref="OxydNsaProfilePrototype"/> <see cref="EntityEffect"/> dictionaries.
/// </summary>
public sealed partial class OxydNsaSystem : EntitySystem
{
    [Dependency] private SharedSolutionContainerSystem _solutions = default!;
    [Dependency] private SharedEntityEffectsSystem _effects = default!;
    [Dependency] private MobStateSystem _mobs = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private IPrototypeManager _prototypes = default!;

    private readonly Dictionary<string, float> _nsaWeights = new();

    public override void Initialize()
    {
        base.Initialize();
        RebuildNsaWeights();
    }

    public override void Update(float frameTime)
    {
        var now = _timing.CurTime;
        var query = EntityQueryEnumerator<OxydActiveNsaComponent, OxydNsaComponent>();
        while (query.MoveNext(out var uid, out _, out var comp))
        {
            if (now < comp.NextUpdate)
                continue;
            comp.NextUpdate = now + TimeSpan.FromSeconds(comp.UpdateInterval);

            if (_mobs.IsDead(uid))
                continue;

            // If tolerance just expired, re-evaluate threshold ratio for onset effects without scanning blood.
            if (comp.ToleranceBonus > 0f && comp.ToleranceUntil <= now)
            {
                comp.ToleranceBonus = 0f;
                Dirty(uid, comp);
                EvaluateThresholds(uid, comp);
            }

            var profile = _prototypes.Index(comp.Profile);
            var threshold = EffectiveThreshold(comp);
            var ratio = threshold > 0f ? comp.Current / threshold : 0f;
            var anyTickThreshold = false;

            foreach (var (thresholdKey, effects) in profile.TickEffects)
            {
                if (ratio <= thresholdKey)
                    continue;

                anyTickThreshold = true;
                var excessScale = Math.Clamp((comp.Current - threshold * thresholdKey) / 20f, 0.05f, 1f) * comp.UpdateInterval;
                _effects.ApplyEffects(uid, effects, excessScale);
            }

            if (!anyTickThreshold && comp.ToleranceUntil <= now)
                RemCompDeferred<OxydActiveNsaComponent>(uid);
        }
    }

    [SubscribeLocalEvent]
    private void OnPrototypesReloaded(PrototypesReloadedEventArgs args)
    {
        if (args.WasModified<ReagentPrototype>())
            RebuildNsaWeights();
    }

    [SubscribeLocalEvent]
    private void OnSolutionChanged(Entity<OxydNsaComponent> ent, ref SolutionChangedEvent args)
    {
        if (TryComp<BloodstreamComponent>(ent.Owner, out var blood) &&
            args.Solution.Comp.Id != blood.BloodSolutionName)
        {
            return;
        }

        RecomputeContribution(ent.Owner, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnReagentMetabolized(Entity<OxydNsaComponent> ent, ref ReagentMetabolizedEvent args)
    {
        if (_nsaWeights.ContainsKey(args.Reagent.ID))
            RecomputeContribution(ent.Owner, ent.Comp);
    }

    /// <summary>Ensures a mob tracks NSA and immediately recalculates its load from the bloodstream.</summary>
    public void Activate(EntityUid uid)
    {
        if (TerminatingOrDeleted(uid))
            return;

        var comp = EnsureComp<OxydNsaComponent>(uid);
        RecomputeContribution(uid, comp);
    }

    /// <summary>Applies a temporary NSA tolerance bonus (Eris detox nanites).</summary>
    public void ApplyTolerance(EntityUid uid, float value, float duration)
    {
        var comp = EnsureComp<OxydNsaComponent>(uid);
        comp.ToleranceBonus = Math.Max(comp.ToleranceBonus, value);
        comp.ToleranceUntil = _timing.CurTime + TimeSpan.FromSeconds(duration);
        Dirty(uid, comp);
        EvaluateThresholds(uid, comp);
        EnsureComp<OxydActiveNsaComponent>(uid);
    }

    private void RebuildNsaWeights()
    {
        _nsaWeights.Clear();
        foreach (var proto in _prototypes.EnumeratePrototypes<ReagentPrototype>())
        {
            if (proto.Metabolisms?.Metabolisms.TryGetValue("Bloodstream", out var entry) != true || entry == null)
                continue;

            var weight = 0f;
            foreach (var effect in entry.Effects)
            {
                if (effect is Nsa nsa)
                    weight += nsa.Value;
            }

            if (weight != 0f)
                _nsaWeights[proto.ID] = weight;
        }
    }

    private void RecomputeContribution(EntityUid uid, OxydNsaComponent comp)
    {
        var solutionName = TryComp<BloodstreamComponent>(uid, out var stream)
            ? stream.BloodSolutionName
            : BloodstreamComponent.DefaultBloodSolutionName;

        var total = 0f;
        if (_solutions.TryGetSolution(uid, solutionName, out _, out var blood))
        {
            foreach (var (reagent, quantity) in blood.Contents)
            {
                if (_nsaWeights.TryGetValue(reagent.Prototype, out var weight))
                    total += weight * quantity.Float();
            }
        }

        if (MathF.Abs(comp.Current - total) > 0.001f)
        {
            comp.Current = total;
            Dirty(uid, comp);
        }

        EvaluateThresholds(uid, comp);
    }

    private void EvaluateThresholds(EntityUid uid, OxydNsaComponent comp)
    {
        var threshold = EffectiveThreshold(comp);
        var ratio = threshold > 0f ? comp.Current / threshold : 0f;
        var previousRatio = comp.LastRatio;
        comp.LastRatio = ratio;

        var profile = _prototypes.Index(comp.Profile);
        if (!_mobs.IsDead(uid))
        {
            foreach (var (thresholdKey, effects) in profile.OnsetEffects)
            {
                if (ratio > thresholdKey && previousRatio <= thresholdKey)
                    _effects.ApplyEffects(uid, effects);
            }
        }

        var needsTick = comp.ToleranceUntil > _timing.CurTime;
        if (!needsTick)
        {
            foreach (var thresholdKey in profile.TickEffects.Keys)
            {
                if (ratio > thresholdKey)
                {
                    needsTick = true;
                    break;
                }
            }
        }

        if (needsTick)
            EnsureComp<OxydActiveNsaComponent>(uid);
        else
            RemCompDeferred<OxydActiveNsaComponent>(uid);
    }

    private float EffectiveThreshold(OxydNsaComponent comp)
    {
        var bonus = comp.ToleranceUntil > _timing.CurTime ? comp.ToleranceBonus : 0f;
        return comp.Threshold + bonus;
    }
}
