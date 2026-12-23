using Content.Shared._Oxyd.Damage;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Shared._Oxyd.OxydGunSystem;

/// <summary>
/// This handles...
/// </summary>
public abstract partial class GunChargeDecaySystem : EntitySystem
{
    [Dependency] private IGameTiming _time = default!;
    [Dependency] private IPrototypeManager _protoMan = default!;

    public override void Initialize()
    {
        base.Initialize();
    }

    public float getMultiplier(Entity<OxydGunChargeupComponent?> target)
    {
        var (uid, chargeComp) = target;
        if (!Resolve(uid, ref chargeComp, false))
            return 1f;
        if (chargeComp.charge == 0 || chargeComp.maxCharge == 0)
            return 1f;
        return 1f + (float)(chargeComp.charge / chargeComp.maxCharge) * chargeComp.chargeToMultRatio;

    }

    public void applyMultiplier(IReadOnlyList<Entity<OxydProjectileComponent>> projectiles, float multiplier)
    {
        if (MathF.Abs(multiplier - 1f) < 1e-6f)
            return;

        for (var i = 0; i < projectiles.Count; i++)
        {
            var proj = projectiles[i];
            if (!TryComp<OxydProjectileApplyDamageComponent>(proj.Owner, out var damageComp))
                continue;

            var scaled = OxydDamageHelpers.MultiplyAll(damageComp.Damage.ResolveReadOnly(_protoMan).Span, multiplier);
            damageComp.Damage.SetRuntimeOverride(scaled);
        }
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        var q = EntityQueryEnumerator<ActiveOxydGunChargeupComponent>();
        while (q.MoveNext(out var uid, out var _))
        {
            var c = Comp<OxydGunChargeupComponent>(uid);
            if (c.lastCharge + c.chargeDecayBegin > _time.CurTime)
                continue;
            if (c.lastDecay + c.decayDelay > _time.CurTime)
                continue;
            c.lastDecay = _time.CurTime;
            c.charge = Math.Clamp(c.charge - c.amountPerDecay, 0, c.maxCharge);

        }
    }
}
