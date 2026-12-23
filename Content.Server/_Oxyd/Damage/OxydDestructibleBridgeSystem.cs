using Content.Server.Destructible;
using Content.Shared._Oxyd.Damage;
using Content.Shared.Damage.Components;
using Content.Shared.Destructible;
using Content.Shared.Destructible.Thresholds.Triggers;
using Content.Shared.FixedPoint;

namespace Content.Server._Oxyd.Damage;

/// <summary>
/// Bridges <see cref="OxydDamageChangedEvent"/> into server-side <see cref="DestructibleComponent"/>
/// thresholds so machines/structures with <see cref="OxydDamageableComponent"/> break properly when damaged by Oxyd combat.
/// </summary>
public sealed partial class OxydDestructibleBridgeSystem : EntitySystem
{
    [Dependency] private DestructibleSystem _destructible = default!;

    [SubscribeLocalEvent]
    private void OnOxydDamageChanged(Entity<DestructibleComponent> ent, ref OxydDamageChangedEvent args)
    {
        // Entities with DamageableComponent are mirrored by OxydDamageBridgeSystem and handled by base DestructibleSystem.
        if (HasComp<DamageableComponent>(ent.Owner))
            return;

        var (uid, comp) = ent;
        var total = FixedPoint2.New(args.TotalDamage);

        foreach (var threshold in comp.Thresholds)
        {
            if (threshold.Trigger is not DamageTrigger trigger)
                continue;

            var reached = total >= trigger.Damage;
            if (threshold.Triggered && threshold.TriggersOnce)
                continue;

            if (threshold.OldTriggered)
            {
                threshold.OldTriggered = reached;
                continue;
            }

            if (!reached)
                continue;

            threshold.OldTriggered = true;
            RaiseLocalEvent(uid, new DamageThresholdReached(comp, threshold), true);
            _destructible.Execute(threshold, uid, args.Origin);

            if (EntityManager.IsQueuedForDeletion(uid) || Deleted(uid))
                return;
        }
    }
}
