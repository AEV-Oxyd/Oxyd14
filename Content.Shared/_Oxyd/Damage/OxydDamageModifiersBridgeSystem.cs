using Content.Shared._Oxyd.Limbs;
using Content.Shared.Blocking.Components;
using Content.Shared.Clothing;
using Content.Shared.Clothing.Components;
using Content.Shared.Damage.Components;
using Content.Shared.Damage.Systems;
using Content.Shared.Inventory;
using Content.Shared.Mobs.Components;
using Content.Shared.StatusEffectNew.Components;
using Content.Shared.Vehicle.Components;
using Robust.Shared.Audio.Systems;

namespace Content.Shared._Oxyd.Damage;

/// <summary>
/// Bridges base SS14 non-armor damage interceptors (godmode, vehicle damage transfer, shields/blocking,
/// damage modifier status effects, cursed mask, and universal mob damage modifier) into the Oxyd damage pipeline.
/// </summary>
public sealed partial class OxydDamageModifiersBridgeSystem : EntitySystem
{
    [Dependency] private DamageableSystem _damageable = default!;
    [Dependency] private InventorySystem _inventory = default!;
    [Dependency] private OxydDamageSystem _oxydDamage = default!;
    [Dependency] private SharedAudioSystem _audio = default!;

    private EntityQuery<BlockingComponent> _blockingQuery;
    private EntityQuery<CursedMaskComponent> _cursedMaskQuery;
    private EntityQuery<DamageModifierStatusEffectComponent> _statusModQuery;
    private EntityQuery<InventoryComponent> _inventoryQuery;
    private EntityQuery<OxydDamageableComponent> _oxydDamageableQuery;

    private const int ShieldBlockPriority = 100;
    private const int StatusEffectBodyPriority = 80;
    private const int CursedMaskBodyPriority = 70;
    private const int UniversalMobBodyPriority = 50;

    private OxydDamageHandlerDelegate _blockingHandler = default!;
    private OxydDamageHandlerDelegate _statusEffectHandler = default!;
    private OxydDamageHandlerDelegate _cursedMaskHandler = default!;
    private OxydDamageHandlerDelegate _universalMobHandler = default!;

    public override void Initialize()
    {
        base.Initialize();

        _blockingQuery = GetEntityQuery<BlockingComponent>();
        _cursedMaskQuery = GetEntityQuery<CursedMaskComponent>();
        _statusModQuery = GetEntityQuery<DamageModifierStatusEffectComponent>();
        _inventoryQuery = GetEntityQuery<InventoryComponent>();
        _oxydDamageableQuery = GetEntityQuery<OxydDamageableComponent>();

        _blockingHandler = HandleBlocking;
        _statusEffectHandler = HandleStatusEffects;
        _cursedMaskHandler = HandleCursedMask;
        _universalMobHandler = HandleUniversalMobModifier;
    }

    [SubscribeLocalEvent]
    private void OnGodmodeBeforeDamage(Entity<GodmodeComponent> ent, ref OxydBeforeDamageEvent args)
    {
        args.Cancelled = true;
    }

    [SubscribeLocalEvent]
    private void OnVehicleBeforeDamage(Entity<VehicleComponent> ent, ref OxydBeforeDamageEvent args)
    {
        if (args.Cancelled ||
            args.SimulateOnly ||
            !ent.Comp.TransferDamage ||
            ent.Comp.Operator is not { } operatorUid ||
            args.Damages is null ||
            args.Damages.Length == 0)
        {
            return;
        }

        var transferred = OxydDamageHelpers.DeepClone(args.Damages);
        if (ent.Comp.TransferDamageModifier is { } modifierSet)
            OxydDamageMapping.ApplyModifierSetInPlace(transferred, modifierSet);

        OxydDamageHelpers.PruneZeroInPlace(ref transferred);
        if (transferred.Length == 0)
            return;

        if (_oxydDamageableQuery.TryComp(operatorUid, out var opDamageable))
        {
            var limb = opDamageable.UsesLimbs ? opDamageable.FallbackLimb : OxydLimb.None;
            _oxydDamage.ApplyDamage(operatorUid, transferred, limb, OxydMultiLimbMode.SingleOnly, origin: args.Origin, source: args.Source);
        }
        else
        {
            var spec = OxydDamageMapping.ToDamageSpecifier(transferred);
            if (!spec.Empty)
                _damageable.TryChangeDamage(operatorUid, spec, origin: args.Origin);
        }
    }

    [SubscribeLocalEvent]
    private void OnCollectBlocking(Entity<BlockingUserComponent> ent, ref OxydCollectDamageHandlersEvent args)
    {
        if (args.Context.IgnoreShields || ent.Comp.BlockingItem is not { } item)
            return;

        if (!_blockingQuery.HasComp(item))
            return;

        args.Add(OxydDamageStage.Shield, ShieldBlockPriority, item, _blockingHandler);
    }

    [SubscribeLocalEvent]
    private void OnCollectStatusEffects(Entity<StatusEffectContainerComponent> ent, ref OxydCollectDamageHandlersEvent args)
    {
        if (args.Context.IgnoreModifiers)
            return;

        if (ent.Comp.ActiveStatusEffects?.ContainedEntities is not { Count: > 0 } effects)
            return;

        foreach (var effect in effects)
        {
            if (_statusModQuery.HasComp(effect))
                args.Add(OxydDamageStage.Body, StatusEffectBodyPriority, effect, _statusEffectHandler);
        }
    }

    [SubscribeLocalEvent]
    private void OnCollectMobModifiers(Entity<MobStateComponent> ent, ref OxydCollectDamageHandlersEvent args)
    {
        if (args.Context.IgnoreModifiers)
            return;

        if (_inventoryQuery.TryComp(ent.Owner, out var inv))
        {
            var enumerator = _inventory.GetSlotEnumerator((ent.Owner, inv), ~SlotFlags.POCKET);
            while (enumerator.NextItem(out var item, out _))
            {
                if (_cursedMaskQuery.TryComp(item, out var mask) && mask.CurrentState == CursedMaskExpression.Despair)
                    args.Add(OxydDamageStage.Body, CursedMaskBodyPriority, item, _cursedMaskHandler);
            }
        }

        if (!MathHelper.CloseToPercent(_damageable.UniversalMobDamageModifier, 1f))
            args.Add(OxydDamageStage.Body, UniversalMobBodyPriority, ent.Owner, _universalMobHandler);
    }

    private void HandleBlocking(EntityUid itemUid, in OxydDamageHandlerContext context, ref OxydDamage[] damages)
    {
        if (!_blockingQuery.TryComp(itemUid, out var blocking) || OxydDamageHelpers.IsAllZero(damages))
            return;

        var blockFraction = Math.Clamp(blocking.IsRaised ? blocking.ActiveBlockFraction : blocking.PassiveBlockFraction, 0f, 1f);
        if (blockFraction <= 0f)
            return;

        var split = OxydDamageHelpers.MultiplyAll(damages, blockFraction);
        var shieldDamaged = false;

        if (!context.SimulateOnly && !OxydDamageHelpers.IsAllZero(split))
        {
            if (_oxydDamageableQuery.TryComp(itemUid, out var shieldDamageable))
            {
                var limb = shieldDamageable.UsesLimbs ? shieldDamageable.FallbackLimb : OxydLimb.None;
                shieldDamaged = _oxydDamage.ApplyDamage(itemUid, split, limb, OxydMultiLimbMode.SingleOnly, origin: context.Origin, source: context.Source).Applied;
            }
            else
            {
                var splitSpec = OxydDamageMapping.ToDamageSpecifier(split);
                if (!splitSpec.Empty)
                    shieldDamaged = _damageable.TryChangeDamage(itemUid, splitSpec, origin: context.Origin);
            }
        }

        var modifier = blocking.IsRaised && blocking.ActiveBlockModifier is not null
            ? blocking.ActiveBlockModifier
            : blocking.PassiveBlockModifier;
        OxydDamageMapping.ApplyModifierSetInPlace(split, modifier);

        OxydDamageHelpers.MultiplyAllInPlace(damages, 1f - blockFraction);
        OxydDamageHelpers.CombineByTypeInPlace(ref damages, split);

        if (!context.SimulateOnly && blocking.IsRaised && shieldDamaged)
            _audio.PlayPvs(blocking.BlockSound, context.Target);
    }

    private void HandleStatusEffects(EntityUid effectUid, in OxydDamageHandlerContext context, ref OxydDamage[] damages)
    {
        if (context.IgnoreModifiers || !_statusModQuery.TryComp(effectUid, out var comp))
            return;

        OxydDamageMapping.ApplyModifierSetInPlace(damages, comp.Modifiers);
    }

    private void HandleCursedMask(EntityUid maskUid, in OxydDamageHandlerContext context, ref OxydDamage[] damages)
    {
        if (context.IgnoreModifiers || !_cursedMaskQuery.TryComp(maskUid, out var mask))
            return;

        if (mask.CurrentState != CursedMaskExpression.Despair)
            return;

        OxydDamageMapping.ApplyModifierSetInPlace(damages, mask.DespairDamageModifier);
    }

    private void HandleUniversalMobModifier(EntityUid targetUid, in OxydDamageHandlerContext context, ref OxydDamage[] damages)
    {
        if (context.IgnoreModifiers)
            return;

        OxydDamageHelpers.MultiplyAllInPlace(damages, _damageable.UniversalMobDamageModifier);
    }
}
