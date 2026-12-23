using Content.Shared._Oxyd.Limbs;
using Content.Shared.Damage;
using Content.Shared.Damage.Components;
using Content.Shared.Damage.Prototypes;
using Content.Shared.Damage.Systems;
using Robust.Shared.Network;
using Robust.Shared.Prototypes;

namespace Content.Shared._Oxyd.Damage;

/// <summary>
/// Event-driven bridge that routes base <see cref="DamageableSystem"/> write operations into
/// <see cref="OxydDamageSystem"/> and mirrors <see cref="OxydDamageableComponent"/> state back onto
/// <see cref="DamageableComponent"/> so legacy readers, visualizers, and <see cref="DamageDealtEvent"/> /
/// <see cref="DamageChangedEvent"/> listeners remain synchronized.
/// </summary>
public sealed partial class OxydDamageBridgeSystem : EntitySystem
{
    [Dependency] private DamageableSystem _damageable = default!;
    [Dependency] private INetManager _netMan = default!;
    [Dependency] private OxydDamageSystem _oxydDamage = default!;

    private EntityQuery<DamageableComponent> _damageableQuery;
    private EntityQuery<InjurableComponent> _injurableQuery;
    private EntityQuery<OxydDamageableComponent> _oxydDamageableQuery;

    private const int ModifierSetBodyPriority = 100;

    private OxydDamageHandlerDelegate _modifierSetHandler = default!;
    private bool _suppressDealtEvent;

    public override void Initialize()
    {
        base.Initialize();

        _damageableQuery = GetEntityQuery<DamageableComponent>();
        _injurableQuery = GetEntityQuery<InjurableComponent>();
        _oxydDamageableQuery = GetEntityQuery<OxydDamageableComponent>();
        _modifierSetHandler = HandleModifierSet;
    }

    [SubscribeLocalEvent]
    private void OnDamageableStartup(Entity<DamageableComponent> ent, ref ComponentStartup args)
    {
        if (_netMan.IsClient && !IsClientSide(ent.Owner))
            return;

        EnsureOxydDamageable(ent);
    }

    [SubscribeLocalEvent]
    private void OnChangeOverride(Entity<DamageableComponent> ent, ref DamageableChangeOverrideEvent args)
    {
        if (args.Handled || UsesUnmappedTypes(ent.Owner, args.Damage))
            return;

        var oxydComp = EnsureOxydDamageable(ent);
        args.Handled = true;

        var incoming = args.Damage.Clone();
        if (!args.IgnoreGlobalModifiers)
            incoming = _damageable.ApplyUniversalAllModifiers(incoming);

        OxydDamageMapping.SplitDamageSpecifier(incoming, out var positiveDamages, out var healAmounts);

        var netDelta = new DamageSpecifier();

        if (positiveDamages.Length > 0)
        {
            var targetLimb = oxydComp.UsesLimbs ? oxydComp.FallbackLimb : OxydLimb.None;
            var res = _oxydDamage.ApplyDamage(
                ent.Owner,
                positiveDamages,
                targetLimb,
                OxydMultiLimbMode.SingleOnly,
                origin: args.Origin,
                source: null,
                ignoreShields: args.IgnoreResistances,
                ignoreArmor: args.IgnoreResistances,
                simulateOnly: false,
                interruptsDoAfters: args.InterruptsDoAfters,
                ignoreModifiers: args.IgnoreResistances);

            if (res.Applied && res.RemainingDamages.Length > 0)
            {
                var appliedSpec = OxydDamageMapping.ToDamageSpecifier(res.RemainingDamages);
                netDelta += appliedSpec;
            }
        }

        if (healAmounts is { Count: > 0 })
        {
            var healed = _oxydDamage.TryHealDamageByTypes(
                ent.Owner,
                healAmounts,
                OxydLimb.All,
                origin: args.Origin);

            if (healed is { Count: > 0 })
            {
                var healedSpec = OxydDamageMapping.FromHealedDictionary(healed);
                netDelta += healedSpec;
            }
        }

        netDelta.TrimZeros();
        args.Result = netDelta;
    }

    [SubscribeLocalEvent]
    private void OnSetOverride(Entity<DamageableComponent> ent, ref DamageableSetOverrideEvent args)
    {
        if (args.Handled || UsesUnmappedTypes(ent.Owner, args.Damage))
            return;

        EnsureOxydDamageable(ent);
        args.Handled = true;

        var dict = OxydDamageMapping.ToTypeDictionary(args.Damage);
        var prevSuppress = _suppressDealtEvent;
        _suppressDealtEvent = true;
        try
        {
            _oxydDamage.SetDamage(ent.Owner, dict);
        }
        finally
        {
            _suppressDealtEvent = prevSuppress;
        }
    }

    [SubscribeLocalEvent]
    private void OnSetAllOverride(Entity<DamageableComponent> ent, ref DamageableSetAllOverrideEvent args)
    {
        if (args.Handled || UsesUnmappedTypes(ent.Owner, null))
            return;

        EnsureOxydDamageable(ent);
        args.Handled = true;

        var prevSuppress = _suppressDealtEvent;
        _suppressDealtEvent = true;
        try
        {
            _oxydDamage.SetAllDamage(ent.Owner, args.NewValue.Float());
        }
        finally
        {
            _suppressDealtEvent = prevSuppress;
        }
    }

    [SubscribeLocalEvent]
    private void OnHealOverride(Entity<DamageableComponent> ent, ref DamageableHealOverrideEvent args)
    {
        if (args.Handled || UsesUnmappedTypes(ent.Owner, null))
            return;

        EnsureOxydDamageable(ent);
        args.Handled = true;

        var healAmount = -args.Amount.Float();
        if (healAmount <= 0f)
        {
            args.Result = new DamageSpecifier();
            return;
        }

        var typeMask = OxydDamageType.All;
        if (args.Group is { } groupId)
        {
            if (OxydDamageMapping.TryToOxydGroup(groupId, out var oxydGroup))
            {
                typeMask = oxydGroup.ToTypeMask();
            }
            else if (ProtoMan.TryIndex(groupId, out var groupProto))
            {
                typeMask = OxydDamageType.None;
                foreach (var typeId in groupProto.DamageTypes)
                {
                    if (OxydDamageMapping.TryToOxydType(typeId, out var t))
                        typeMask |= t;
                }
            }
        }

        var healed = args.Mode == DamageableHealMode.Evenly
            ? _oxydDamage.HealEvenly(ent.Owner, healAmount, typeMask, OxydLimb.All, args.Origin)
            : _oxydDamage.HealDistributed(ent.Owner, healAmount, typeMask, OxydLimb.All, args.Origin);

        args.Result = OxydDamageMapping.FromHealedDictionary(healed);
    }

    [SubscribeLocalEvent]
    private void OnCollectModifierSet(Entity<DamageableComponent> ent, ref OxydCollectDamageHandlersEvent args)
    {
        if (args.Context.IgnoreModifiers || ent.Comp.DamageModifierSetId is null)
            return;

        args.Add(OxydDamageStage.Body, ModifierSetBodyPriority, ent.Owner, _modifierSetHandler);
    }

    [SubscribeLocalEvent]
    private void OnOxydDamageChanged(Entity<DamageableComponent> ent, ref OxydDamageChangedEvent args)
    {
        if (!_oxydDamageableQuery.TryComp(ent.Owner, out var oxydComp))
            return;

        var newTotal = OxydDamageMapping.ToDamageSpecifier(oxydComp);
        var prevTotal = _damageable.GetAllDamage((ent.Owner, ent.Comp));
        var delta = newTotal - prevTotal;
        delta.TrimZeros();

        _damageable.SyncMirroredDamage(
            ent,
            newTotal,
            _suppressDealtEvent ? null : (delta.Empty ? null : delta),
            args.InterruptsDoAfters,
            args.Origin);

        if (!_suppressDealtEvent && !delta.Empty)
        {
            var dealtEv = new DamageDealtEvent(delta, args.Origin, args.InterruptsDoAfters, ManagedExternally: true);
            RaiseLocalEvent(ent.Owner, ref dealtEv);
        }
    }

    private void HandleModifierSet(EntityUid handlerEntity, in OxydDamageHandlerContext context, ref OxydDamage[] damages)
    {
        if (context.IgnoreModifiers || !_damageableQuery.TryComp(handlerEntity, out var damageable))
            return;

        if (_damageable.GetDamageModifierSet((handlerEntity, damageable)) is not { } modifierSet)
            return;

        OxydDamageMapping.ApplyModifierSetInPlace(damages, modifierSet);
    }

    private bool UsesUnmappedTypes(EntityUid uid, DamageSpecifier? spec)
    {
        if (spec is not null && OxydDamageMapping.HasUnmappedDamageTypes(spec))
            return true;

        if (_injurableQuery.TryComp(uid, out var injurable) &&
            injurable.DamageContainer is { } containerId &&
            ProtoMan.TryIndex(containerId, out var containerProto) &&
            OxydDamageMapping.HasUnmappedDamageTypes(containerProto, ProtoMan))
        {
            return true;
        }

        return false;
    }

    private OxydDamageableComponent EnsureOxydDamageable(Entity<DamageableComponent> ent)
    {
        if (_oxydDamageableQuery.TryComp(ent.Owner, out var existing))
            return existing;

        var comp = EnsureComp<OxydDamageableComponent>(ent.Owner);
        comp.UsesLimbs = false;

        if (_injurableQuery.TryComp(ent.Owner, out var injurable) &&
            injurable.DamageContainer is { } containerId &&
            ProtoMan.TryIndex(containerId, out var containerProto))
        {
            comp.AllowedDamageTypes = OxydDamageMapping.FromDamageContainer(containerProto, ProtoMan);
        }

        // Seed any pre-existing YAML damage into the Oxyd component so state starts consistent.
        var initial = _damageable.GetAllDamage((ent.Owner, ent.Comp));
        if (!initial.Empty)
        {
            var dict = OxydDamageMapping.ToTypeDictionary(initial);
            if (dict.Count > 0)
            {
                var bucket = new OxydLimbDamageState();
                foreach (var (type, amount) in dict)
                {
                    if (amount > 0f && type.HasAny(comp.AllowedDamageTypes))
                        bucket.Damage[type] = amount;
                }

                if (bucket.Damage.Count > 0)
                {
                    comp.Limbs[OxydLimb.None] = bucket;
                    OxydDamageSystem.RecalculateTotals(comp);
                }
            }
        }

        Dirty(ent.Owner, comp);
        return comp;
    }
}
