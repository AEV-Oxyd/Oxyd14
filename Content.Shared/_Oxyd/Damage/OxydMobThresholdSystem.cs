using Content.Shared.Mobs;
using Content.Shared.Mobs.Components;
using Content.Shared.Mobs.Systems;

namespace Content.Shared._Oxyd.Damage;

/// <summary>
/// Evaluates <see cref="OxydMobThresholdsComponent"/> whenever <see cref="OxydDamageChangedEvent"/> fires
/// and transitions <see cref="MobStateComponent"/> (Alive -> Critical -> Dead).
/// </summary>
public sealed partial class OxydMobThresholdSystem : EntitySystem
{
    [Dependency] private MobStateSystem _mobState = default!;
    [Dependency] private OxydDamageSystem _oxydDamage = default!;

    private EntityQuery<MobStateComponent> _mobStateQuery;
    private EntityQuery<OxydDamageableComponent> _damageableQuery;

    public override void Initialize()
    {
        base.Initialize();
        _mobStateQuery = GetEntityQuery<MobStateComponent>();
        _damageableQuery = GetEntityQuery<OxydDamageableComponent>();
    }

    [SubscribeLocalEvent]
    private void OnStartup(Entity<OxydMobThresholdsComponent> ent, ref ComponentStartup args)
    {
        if (_damageableQuery.TryComp(ent.Owner, out var damageable))
            EvaluateThresholds(ent, damageable, origin: null);
    }

    [SubscribeLocalEvent]
    private void OnBeforeMobThresholdCheck(Entity<OxydMobThresholdsComponent> ent, ref BeforeMobThresholdCheckEvent args)
    {
        args.Cancelled = true;
    }

    [SubscribeLocalEvent]
    private void OnDamageChanged(Entity<OxydMobThresholdsComponent> ent, ref OxydDamageChangedEvent args)
    {
        if (_damageableQuery.TryComp(ent.Owner, out var damageable))
            EvaluateThresholds(ent, damageable, args.Origin);
    }

    public bool TryGetThresholdForState(Entity<OxydMobThresholdsComponent?> ent, MobState state, out float threshold)
    {
        threshold = 0f;
        if (!Resolve(ent, ref ent.Comp, false))
            return false;

        foreach (var (dmg, mobState) in ent.Comp.Thresholds)
        {
            if (mobState == state)
            {
                threshold = dmg;
                return true;
            }
        }

        return false;
    }

    public void EvaluateThresholds(Entity<OxydMobThresholdsComponent> ent, OxydDamageableComponent damageable, EntityUid? origin)
    {
        if (!_mobStateQuery.TryComp(ent.Owner, out var mobState))
            return;

        var desired = DetermineDesiredState(ent, damageable);
        if (desired is not { } nextState || mobState.CurrentState == nextState)
            return;

        if (mobState.CurrentState != MobState.Dead || ent.Comp.AllowRevives)
            _mobState.ChangeMobState(ent.Owner, nextState, mobState, origin);
    }

    private MobState? DetermineDesiredState(Entity<OxydMobThresholdsComponent> ent, OxydDamageableComponent damageable)
    {
        if (ent.Comp.LimbDeadThresholds is { Count: > 0 } limbDead)
        {
            foreach (var (limb, deadLimit) in limbDead)
            {
                if (_oxydDamage.GetLimbDamage((ent.Owner, damageable), limb) >= deadLimit)
                    return MobState.Dead;
            }
        }

        var total = damageable.TotalDamage;
        MobState? bestState = null;
        var bestThreshold = float.NegativeInfinity;

        foreach (var (threshold, state) in ent.Comp.Thresholds)
        {
            if (total >= threshold && threshold > bestThreshold)
            {
                bestThreshold = threshold;
                bestState = state;
            }
        }

        return bestState;
    }
}
