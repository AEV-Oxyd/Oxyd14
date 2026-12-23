using Content.Shared._Oxyd.Limbs;
using Content.Shared.Rejuvenate;
using Robust.Shared.GameStates;

namespace Content.Shared._Oxyd.Damage;

/// <summary>
/// Completely detached Oxyd damage system. Collects and runs handlers strictly in
/// <see cref="OxydDamageStage.Shield"/> -> <see cref="OxydDamageStage.Armour"/> -> <see cref="OxydDamageStage.Body"/> order,
/// passing <c>ref OxydDamage[]</c> directly to avoid copies.
/// </summary>
public sealed partial class OxydDamageSystem : EntitySystem
{
    private EntityQuery<OxydDamageableComponent> _damageableQuery;

    private readonly Stack<List<OxydDamageHandlerEntry>> _handlerPool = new(4);
    private OxydDamageHandlerDelegate _bodyCommitHandler = default!;

    public override void Initialize()
    {
        base.Initialize();
        _damageableQuery = GetEntityQuery<OxydDamageableComponent>();
        _bodyCommitHandler = CommitToBody;
    }

    [SubscribeLocalEvent]
    private void OnInit(Entity<OxydDamageableComponent> ent, ref ComponentInit args)
    {
        RecalculateTotals(ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnGetState(Entity<OxydDamageableComponent> ent, ref ComponentGetState args)
    {
        var clonedLimbs = new Dictionary<OxydLimb, OxydLimbDamageState>(ent.Comp.Limbs.Count);
        foreach (var (limb, state) in ent.Comp.Limbs)
            clonedLimbs[limb] = state.Clone();

        args.State = new OxydDamageableComponentState
        {
            UsesLimbs = ent.Comp.UsesLimbs,
            ValidLimbs = ent.Comp.ValidLimbs,
            FallbackLimb = ent.Comp.FallbackLimb,
            AllowedDamageTypes = ent.Comp.AllowedDamageTypes,
            Limbs = clonedLimbs,
            TotalDamage = ent.Comp.TotalDamage,
        };
    }

    [SubscribeLocalEvent]
    private void OnHandleState(Entity<OxydDamageableComponent> ent, ref ComponentHandleState args)
    {
        if (args.Current is not OxydDamageableComponentState state)
            return;

        ent.Comp.UsesLimbs = state.UsesLimbs;
        ent.Comp.ValidLimbs = state.ValidLimbs;
        ent.Comp.FallbackLimb = state.FallbackLimb;
        ent.Comp.AllowedDamageTypes = state.AllowedDamageTypes;
        ent.Comp.TotalDamage = state.TotalDamage;

        ent.Comp.Limbs.Clear();
        foreach (var (limb, limbState) in state.Limbs)
            ent.Comp.Limbs[limb] = limbState.Clone();
    }

    [SubscribeLocalEvent]
    private void OnRejuvenate(Entity<OxydDamageableComponent> ent, ref RejuvenateEvent args)
    {
        ClearAllDamage(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnCollectBodyCommit(Entity<OxydDamageableComponent> ent, ref OxydCollectDamageHandlersEvent args)
    {
        if (!args.Context.SimulateOnly)
            args.Add(OxydDamageStage.Body, int.MinValue, ent.Owner, _bodyCommitHandler);
    }

    public bool TryApplyDamage(
        EntityUid target,
        ReadOnlySpan<OxydDamage> sourceDamages,
        OxydLimb targetLimbs,
        OxydMultiLimbMode multiLimbMode = OxydMultiLimbMode.SplitEqually,
        EntityUid? origin = null,
        EntityUid? source = null,
        bool ignoreShields = false,
        bool ignoreArmor = false,
        bool simulateOnly = false,
        bool interruptsDoAfters = true,
        bool ignoreModifiers = false)
    {
        return ApplyDamage(
            target,
            sourceDamages,
            targetLimbs,
            multiLimbMode,
            origin,
            source,
            ignoreShields,
            ignoreArmor,
            simulateOnly,
            interruptsDoAfters,
            ignoreModifiers).Applied;
    }

    public OxydDamageResult ApplyDamage(
        EntityUid target,
        ReadOnlySpan<OxydDamage> sourceDamages,
        OxydLimb targetLimbs,
        OxydMultiLimbMode multiLimbMode = OxydMultiLimbMode.SplitEqually,
        EntityUid? origin = null,
        EntityUid? source = null,
        bool ignoreShields = false,
        bool ignoreArmor = false,
        bool simulateOnly = false,
        bool interruptsDoAfters = true,
        bool ignoreModifiers = false)
    {
        if (sourceDamages.IsEmpty || !_damageableQuery.TryComp(target, out var damageable))
            return OxydDamageResult.None;

        if (multiLimbMode == OxydMultiLimbMode.SingleOnly && damageable.UsesLimbs && !targetLimbs.IsSingleLimb())
            return OxydDamageResult.None;

        var working = OxydDamageHelpers.CombineByType(sourceDamages);
        if (working.Length == 0)
            return OxydDamageResult.None;

        OxydDamageHelpers.FilterMaskInPlace(ref working, damageable.AllowedDamageTypes);
        if (working.Length == 0)
            return OxydDamageResult.None;

        var before = new OxydBeforeDamageEvent(
            target,
            targetLimbs,
            origin,
            source,
            working,
            ignoreShields,
            ignoreArmor,
            ignoreModifiers,
            simulateOnly);
        RaiseLocalEvent(target, ref before);
        if (before.Cancelled)
            return OxydDamageResult.None;

        if (before.Damages is null || before.Damages.Length == 0)
            return OxydDamageResult.None;

        // Re-sanitize damages & re-validate limb mode after before-event listeners may have modified them.
        working = OxydDamageHelpers.CombineByType(before.Damages);
        if (working.Length == 0)
            return OxydDamageResult.None;

        OxydDamageHelpers.FilterMaskInPlace(ref working, damageable.AllowedDamageTypes);
        if (working.Length == 0)
            return OxydDamageResult.None;

        var effIgnoreShields = before.IgnoreShields;
        var effIgnoreArmor = before.IgnoreArmor;
        var effIgnoreModifiers = before.IgnoreModifiers;
        var effSimulateOnly = before.SimulateOnly;

        if (!damageable.UsesLimbs)
        {
            var prevTotal = damageable.TotalDamage;
            var rem = RunPipelineForLimb(target, OxydLimb.None, working, origin, source, effIgnoreShields, effIgnoreArmor, effIgnoreModifiers, effSimulateOnly);
            var applied = effSimulateOnly ? OxydDamageHelpers.SumAll(rem) : damageable.TotalDamage - prevTotal;
            if (!effSimulateOnly && applied > 0f)
            {
                Dirty(target, damageable);
                var changed = new OxydDamageChangedEvent(target, OxydLimb.None, damageable.TotalDamage, applied, origin, source, interruptsDoAfters);
                RaiseLocalEvent(target, ref changed);
            }

            return new OxydDamageResult(applied > 0f, applied, OxydLimb.None, rem);
        }

        if (multiLimbMode == OxydMultiLimbMode.SingleOnly && !before.TargetLimbs.IsSingleLimb())
            return OxydDamageResult.None;

        var maskedLimbs = (before.TargetLimbs & damageable.ValidLimbs).Sanitize(damageable.FallbackLimb);
        var limbCount = maskedLimbs.CountLimbs();
        if (limbCount == 0)
            return OxydDamageResult.None;

        if (multiLimbMode == OxydMultiLimbMode.SplitEqually && limbCount > 1)
            OxydDamageHelpers.DivideAllInPlace(working, limbCount);

        var totalBefore = damageable.TotalDamage;
        var simulatedTotal = 0f;
        var affectedLimbs = OxydLimb.None;
        OxydDamage[]? aggregateRemaining = null;

        foreach (var limb in maskedLimbs.EnumerateLimbs())
        {
            var limbBuf = limbCount == 1 ? working : OxydDamageHelpers.DeepClone(working);
            var limbPrev = damageable.TotalDamage;
            var rem = RunPipelineForLimb(target, limb, limbBuf, origin, source, effIgnoreShields, effIgnoreArmor, effIgnoreModifiers, effSimulateOnly);
            var limbDelta = effSimulateOnly ? OxydDamageHelpers.SumAll(rem) : damageable.TotalDamage - limbPrev;

            if (limbDelta > 0f)
            {
                affectedLimbs |= limb;
                simulatedTotal += limbDelta;
            }

            if (rem.Length > 0)
            {
                if (aggregateRemaining is null)
                    aggregateRemaining = rem;
                else
                    OxydDamageHelpers.CombineByTypeInPlace(ref aggregateRemaining, rem);
            }
        }

        var totalApplied = effSimulateOnly ? simulatedTotal : damageable.TotalDamage - totalBefore;
        if (!effSimulateOnly && totalApplied > 0f)
        {
            Dirty(target, damageable);
            var changed = new OxydDamageChangedEvent(target, affectedLimbs, damageable.TotalDamage, totalApplied, origin, source, interruptsDoAfters);
            RaiseLocalEvent(target, ref changed);
        }

        return new OxydDamageResult(
            totalApplied > 0f,
            totalApplied,
            affectedLimbs,
            aggregateRemaining ?? Array.Empty<OxydDamage>());
    }

    public bool TryHealDamage(
        EntityUid target,
        float amount,
        OxydLimb targetLimbs = OxydLimb.All,
        OxydDamageType typeMask = OxydDamageType.All,
        EntityUid? origin = null,
        EntityUid? source = null)
    {
        if (amount <= 0f || typeMask == OxydDamageType.None || !_damageableQuery.TryComp(target, out var damageable))
            return false;

        if (damageable.TotalDamage <= 0f || damageable.Limbs.Count == 0)
            return false;

        var healedTotal = 0f;
        var affectedLimbs = OxydLimb.None;
        var remainingBudget = amount;

        if (!damageable.UsesLimbs)
        {
            healedTotal = HealLimbBucket(damageable, OxydLimb.None, typeMask, remainingBudget);
        }
        else
        {
            var limbs = targetLimbs & damageable.ValidLimbs;
            foreach (var limb in limbs.EnumerateLimbs())
            {
                if (remainingBudget <= 0f)
                    break;

                var healed = HealLimbBucket(damageable, limb, typeMask, remainingBudget);
                if (healed > 0f)
                {
                    healedTotal += healed;
                    remainingBudget -= healed;
                    affectedLimbs |= limb;
                }
            }
        }

        if (healedTotal <= 0f)
            return false;

        RecalculateTotals(damageable);
        Dirty(target, damageable);
        var changed = new OxydDamageChangedEvent(target, affectedLimbs, damageable.TotalDamage, -healedTotal, origin, source, interruptsDoAfters: false);
        RaiseLocalEvent(target, ref changed);
        return true;
    }

    public Dictionary<OxydDamageType, float>? TryHealDamageByTypes(
        EntityUid target,
        IReadOnlyDictionary<OxydDamageType, float> healByType,
        OxydLimb targetLimbs = OxydLimb.All,
        EntityUid? origin = null,
        EntityUid? source = null)
    {
        if (healByType.Count == 0 || !_damageableQuery.TryComp(target, out var damageable))
            return null;

        if (damageable.TotalDamage <= 0f || damageable.Limbs.Count == 0)
            return null;

        Dictionary<OxydDamageType, float>? healedPerType = null;
        var healedTotal = 0f;
        var affectedLimbs = OxydLimb.None;

        foreach (var (type, requested) in healByType)
        {
            if (requested <= 0f || !type.IsSingleType())
                continue;

            var remaining = requested;
            var typeHealed = 0f;

            if (!damageable.UsesLimbs)
            {
                typeHealed = HealLimbBucket(damageable, OxydLimb.None, type, remaining);
            }
            else
            {
                var limbs = targetLimbs & damageable.ValidLimbs;
                foreach (var limb in limbs.EnumerateLimbs())
                {
                    if (remaining <= 0f)
                        break;

                    var healed = HealLimbBucket(damageable, limb, type, remaining);
                    if (healed > 0f)
                    {
                        typeHealed += healed;
                        remaining -= healed;
                        affectedLimbs |= limb;
                    }
                }
            }

            if (typeHealed > 0f)
            {
                healedPerType ??= new Dictionary<OxydDamageType, float>();
                healedPerType[type] = healedPerType.GetValueOrDefault(type) + typeHealed;
                healedTotal += typeHealed;
            }
        }

        if (healedTotal <= 0f)
            return null;

        RecalculateTotals(damageable);
        Dirty(target, damageable);
        var changed = new OxydDamageChangedEvent(target, affectedLimbs, damageable.TotalDamage, -healedTotal, origin, source, interruptsDoAfters: false);
        RaiseLocalEvent(target, ref changed);
        return healedPerType;
    }

    public Dictionary<OxydDamageType, float>? HealEvenly(
        EntityUid target,
        float amount,
        OxydDamageType typeMask = OxydDamageType.All,
        OxydLimb targetLimbs = OxydLimb.All,
        EntityUid? origin = null,
        EntityUid? source = null)
    {
        if (amount <= 0f || typeMask == OxydDamageType.None || !_damageableQuery.TryComp(target, out var damageable))
            return null;

        var totalsByType = CollectPositiveDamageByType(damageable, typeMask, targetLimbs);
        if (totalsByType.Count == 0)
            return null;

        var totalDamage = 0f;
        foreach (var v in totalsByType.Values)
            totalDamage += v;

        if (totalDamage <= amount)
            return TryHealDamageByTypes(target, totalsByType, targetLimbs, origin, source);

        var healPlan = new Dictionary<OxydDamageType, float>(totalsByType.Count);
        var keys = new List<OxydDamageType>(totalsByType.Keys);
        var remaining = amount;

        while (remaining > 1e-5f && keys.Count > 0)
        {
            var share = remaining / keys.Count;
            for (var i = keys.Count - 1; i >= 0; i--)
            {
                var type = keys[i];
                var avail = totalsByType[type] - healPlan.GetValueOrDefault(type);
                var take = MathF.Min(avail, share);
                if (take >= remaining)
                {
                    healPlan[type] = healPlan.GetValueOrDefault(type) + remaining;
                    remaining = 0f;
                    break;
                }

                healPlan[type] = healPlan.GetValueOrDefault(type) + take;
                remaining -= take;
                if (avail - take <= 1e-5f)
                    keys.RemoveAt(i);
            }
        }

        return TryHealDamageByTypes(target, healPlan, targetLimbs, origin, source);
    }

    public Dictionary<OxydDamageType, float>? HealDistributed(
        EntityUid target,
        float amount,
        OxydDamageType typeMask = OxydDamageType.All,
        OxydLimb targetLimbs = OxydLimb.All,
        EntityUid? origin = null,
        EntityUid? source = null)
    {
        if (amount <= 0f || typeMask == OxydDamageType.None || !_damageableQuery.TryComp(target, out var damageable))
            return null;

        var totalsByType = CollectPositiveDamageByType(damageable, typeMask, targetLimbs);
        if (totalsByType.Count == 0)
            return null;

        var totalDamage = 0f;
        foreach (var v in totalsByType.Values)
            totalDamage += v;

        if (totalDamage <= amount)
            return TryHealDamageByTypes(target, totalsByType, targetLimbs, origin, source);

        var healPlan = new Dictionary<OxydDamageType, float>(totalsByType.Count);
        foreach (var (type, value) in totalsByType)
            healPlan[type] = (value / totalDamage) * amount;

        return TryHealDamageByTypes(target, healPlan, targetLimbs, origin, source);
    }

    public void ClearAllDamage(EntityUid target, EntityUid? origin = null, EntityUid? source = null)
    {
        if (!_damageableQuery.TryComp(target, out var damageable))
            return;

        var prevTotal = damageable.TotalDamage;
        damageable.Limbs.Clear();
        damageable.TotalDamage = 0f;
        Dirty(target, damageable);

        var changed = new OxydDamageChangedEvent(target, OxydLimb.None, 0f, -prevTotal, origin, source, interruptsDoAfters: false);
        RaiseLocalEvent(target, ref changed);
    }

    public void SetDamage(
        EntityUid target,
        IReadOnlyDictionary<OxydDamageType, float> damages,
        OxydLimb? limb = null,
        EntityUid? origin = null,
        EntityUid? source = null)
    {
        if (!_damageableQuery.TryComp(target, out var damageable))
            return;

        var prevTotal = damageable.TotalDamage;
        damageable.Limbs.Clear();

        var targetLimb = damageable.UsesLimbs
            ? ((limb ?? damageable.FallbackLimb) & damageable.ValidLimbs).Sanitize(damageable.FallbackLimb)
            : OxydLimb.None;

        OxydLimbDamageState? bucket = null;
        foreach (var (type, amount) in damages)
        {
            if (amount <= 0f || !type.IsSingleType() || !type.HasAny(damageable.AllowedDamageTypes))
                continue;

            bucket ??= new OxydLimbDamageState();
            bucket.Damage[type] = amount;
        }

        if (bucket is not null)
            damageable.Limbs[targetLimb] = bucket;

        RecalculateTotals(damageable);
        Dirty(target, damageable);
        var changed = new OxydDamageChangedEvent(
            target,
            bucket is not null ? targetLimb : OxydLimb.None,
            damageable.TotalDamage,
            damageable.TotalDamage - prevTotal,
            origin,
            source,
            interruptsDoAfters: false);
        RaiseLocalEvent(target, ref changed);
    }

    public void SetAllDamage(EntityUid target, float newValue, EntityUid? origin = null, EntityUid? source = null)
    {
        if (newValue < 0f || !_damageableQuery.TryComp(target, out var damageable))
            return;

        if (newValue <= 0f)
        {
            ClearAllDamage(target, origin, source);
            return;
        }

        var prevTotal = damageable.TotalDamage;
        foreach (var (_, state) in damageable.Limbs)
        {
            var types = new List<OxydDamageType>(state.Damage.Keys);
            foreach (var type in types)
                state.Damage[type] = newValue;
        }

        RecalculateTotals(damageable);
        Dirty(target, damageable);
        var changed = new OxydDamageChangedEvent(
            target,
            OxydLimb.None,
            damageable.TotalDamage,
            damageable.TotalDamage - prevTotal,
            origin,
            source,
            interruptsDoAfters: false);
        RaiseLocalEvent(target, ref changed);
    }

    private static Dictionary<OxydDamageType, float> CollectPositiveDamageByType(
        OxydDamageableComponent comp,
        OxydDamageType typeMask,
        OxydLimb targetLimbs)
    {
        var result = new Dictionary<OxydDamageType, float>();
        if (!comp.UsesLimbs)
        {
            if (comp.Limbs.TryGetValue(OxydLimb.None, out var state))
            {
                foreach (var (type, amount) in state.Damage)
                {
                    if (amount > 0f && type.HasAny(typeMask))
                        result[type] = result.GetValueOrDefault(type) + amount;
                }
            }
            return result;
        }

        var limbs = targetLimbs & comp.ValidLimbs;
        foreach (var limb in limbs.EnumerateLimbs())
        {
            if (!comp.Limbs.TryGetValue(limb, out var state))
                continue;

            foreach (var (type, amount) in state.Damage)
            {
                if (amount > 0f && type.HasAny(typeMask))
                    result[type] = result.GetValueOrDefault(type) + amount;
            }
        }

        return result;
    }

    private static float HealLimbBucket(OxydDamageableComponent comp, OxydLimb limb, OxydDamageType typeMask, float budget)
    {
        if (budget <= 0f || !comp.Limbs.TryGetValue(limb, out var state) || state.Total <= 0f)
            return 0f;

        var healed = 0f;
        foreach (var type in typeMask.EnumerateTypes())
        {
            if (budget <= 0f)
                break;

            if (!state.Damage.TryGetValue(type, out var current) || current <= 0f)
                continue;

            var take = MathF.Min(current, budget);
            var next = current - take;
            if (next <= 1e-5f)
                state.Damage.Remove(type);
            else
                state.Damage[type] = next;

            healed += take;
            budget -= take;
        }

        return healed;
    }

    private List<OxydDamageHandlerEntry> RentHandlerList()
    {
        if (_handlerPool.TryPop(out var list))
        {
            list.Clear();
            return list;
        }

        return new List<OxydDamageHandlerEntry>(16);
    }

    private void ReturnHandlerList(List<OxydDamageHandlerEntry> list)
    {
        list.Clear();
        _handlerPool.Push(list);
    }

    private OxydDamage[] RunPipelineForLimb(
        EntityUid target,
        OxydLimb limb,
        OxydDamage[] damages,
        EntityUid? origin,
        EntityUid? source,
        bool ignoreShields,
        bool ignoreArmor,
        bool ignoreModifiers,
        bool simulateOnly)
    {
        var context = new OxydDamageHandlerContext(target, limb, origin, source, ignoreShields, ignoreArmor, simulateOnly, ignoreModifiers);
        var handlers = RentHandlerList();

        try
        {
            var collect = new OxydCollectDamageHandlersEvent(in context, handlers);
            RaiseLocalEvent(target, ref collect);

            // Sort strictly by (Stage ascending, Priority descending).
            handlers.Sort(static (a, b) =>
            {
                var stageCmp = ((byte)a.Stage).CompareTo((byte)b.Stage);
                return stageCmp != 0 ? stageCmp : b.Priority.CompareTo(a.Priority);
            });

            for (var i = 0; i < handlers.Count; i++)
            {
                if (OxydDamageHelpers.IsAllZero(damages))
                    break;

                var entry = handlers[i];
                if (context.IgnoreShields && entry.Stage == OxydDamageStage.Shield)
                    continue;
                if (context.IgnoreArmor && entry.Stage == OxydDamageStage.Armour)
                    continue;

                entry.Handler(entry.HandlerEntity, in context, ref damages);
            }
        }
        finally
        {
            ReturnHandlerList(handlers);
        }

        OxydDamageHelpers.PruneZeroInPlace(ref damages);
        return damages;
    }

    private void CommitToBody(EntityUid target, in OxydDamageHandlerContext context, ref OxydDamage[] damages)
    {
        if (!_damageableQuery.TryComp(target, out var damageable))
            return;

        OxydDamageHelpers.PruneZeroInPlace(ref damages);
        if (damages.Length == 0)
            return;

        if (!damageable.Limbs.TryGetValue(context.Limb, out var limbState))
        {
            limbState = new OxydLimbDamageState();
            damageable.Limbs[context.Limb] = limbState;
        }

        var totalApplied = 0f;
        for (var i = 0; i < damages.Length; i++)
        {
            var d = damages[i];
            if (!d.Type.IsSingleType() || d.Entries is null)
                continue;

            var sum = 0f;
            for (var j = 0; j < d.Entries.Length; j++)
                sum += d.Entries[j].Amount;

            if (sum <= 0f)
                continue;

            limbState.Damage[d.Type] = limbState.Damage.GetValueOrDefault(d.Type) + sum;
            limbState.Total += sum;
            totalApplied += sum;
        }

        if (totalApplied <= 0f)
            return;

        damageable.TotalDamage += totalApplied;

        var applied = new OxydDamageAppliedEvent(target, context.Limb, context.Origin, context.Source, damages, totalApplied);
        RaiseLocalEvent(target, ref applied);
    }

    public static void RecalculateTotals(OxydDamageableComponent comp)
    {
        var total = 0f;
        foreach (var (_, state) in comp.Limbs)
        {
            var limbTotal = 0f;
            foreach (var (_, amount) in state.Damage)
            {
                if (amount > 0f)
                    limbTotal += amount;
            }

            state.Total = limbTotal;
            total += limbTotal;
        }

        comp.TotalDamage = total;
    }

    public float GetTotalDamage(Entity<OxydDamageableComponent?> ent)
        => Resolve(ent, ref ent.Comp, false) ? ent.Comp.TotalDamage : 0f;

    public float GetLimbDamage(Entity<OxydDamageableComponent?> ent, OxydLimb limb)
    {
        if (!Resolve(ent, ref ent.Comp, false))
            return 0f;
        return ent.Comp.Limbs.TryGetValue(limb, out var state) ? state.Total : 0f;
    }

    public float GetDamageByType(Entity<OxydDamageableComponent?> ent, OxydDamageType typeMask)
    {
        if (!Resolve(ent, ref ent.Comp, false) || typeMask == OxydDamageType.None)
            return 0f;

        var total = 0f;
        foreach (var (_, state) in ent.Comp.Limbs)
        {
            foreach (var (type, amount) in state.Damage)
            {
                if (type.HasAny(typeMask))
                    total += amount;
            }
        }

        return total;
    }

    public float GetDamageByGroup(Entity<OxydDamageableComponent?> ent, OxydDamageGroup groupMask)
        => GetDamageByType(ent, groupMask.ToTypeMask());

    public float GetLimbDamageByType(Entity<OxydDamageableComponent?> ent, OxydLimb limb, OxydDamageType typeMask)
    {
        if (!Resolve(ent, ref ent.Comp, false) || typeMask == OxydDamageType.None)
            return 0f;
        if (!ent.Comp.Limbs.TryGetValue(limb, out var state))
            return 0f;

        var total = 0f;
        foreach (var (type, amount) in state.Damage)
        {
            if (type.HasAny(typeMask))
                total += amount;
        }

        return total;
    }
}
