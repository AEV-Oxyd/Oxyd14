namespace Content.Shared._Oxyd.OxydGunSystem;

/// <summary>
/// This handles...
/// </summary>
public partial class SharedOxydGunSystem : EntitySystem
{
    [SubscribeLocalEvent]
    public void onStart(Entity<RecoilHandlerComponent> ent, ref ComponentStartup args)
    {
        if (ent.Comp.currentRecoil > 0f)
            EnsureComp<ActiveRecoilHandlerComponent>(ent);
    }
    public static Angle getRecoilDeviation(float curRecoil, float maxRecoil , Angle maxDev)
    {
        return (curRecoil + 1) / maxRecoil * maxDev/2;
    }

    [SubscribeLocalEvent]
    public void OnRequestRecoil(Entity<RecoilHandlerComponent> ent, ref GunGetInaccuracyEvent args)
    {
        if(_gameTiming.CurTick.Value - args.simTick.Value == 0)
            args.addedInaccuracy += getRecoilDeviation(ent.Comp.currentRecoil, ent.Comp.maxRecoil, ent.Comp.maxDeviation);
    }

    [SubscribeLocalEvent]
    public void onChange(Entity<RecoilHandlerComponent> ent, ref RecoilChangedEvent args)
    {
        ent.Comp.currentRecoil = Math.Clamp(args.currentRecoil, 0, ent.Comp.maxRecoil);
        if (ent.Comp.currentRecoil > 0f)
            EnsureComp<ActiveRecoilHandlerComponent>(ent);
    }

    [SubscribeLocalEvent]
    public void onFireGun(Entity<RecoilHandlerComponent> ent, ref GunAfterFireIndividualProjectileEvent args)
    {
        if (!TryComp<OxydBulletOnFireRecoilComponent>(args.projectile, out var rec))
            return;
        RaiseLocalEvent(ent, new RecoilChangedEvent()
        {
            oldRecoil = ent.Comp.currentRecoil,
            currentRecoil = ent.Comp.currentRecoil + rec.recoil,
            fromTick = args.simTick
        });
    }
    public void HandleActiveRecoil()
    {
        var entQ = EntityQueryEnumerator<ActiveRecoilHandlerComponent>();
        var recoilCheck = GetEntityQuery<RecoilHandlerComponent>();
        while (entQ.MoveNext(out var id, out _))
        {
            if (!recoilCheck.TryComp(id, out var handler))
            {
                RemCompDeferred<ActiveRecoilHandlerComponent>(id);
                continue;
            }
            var oldR = handler.currentRecoil;
            var ev = new RecoilGetModifiersEvent();
            RaiseLocalEvent(id, ev);
            float newR;
            if (ev.set is not null)
            {
                newR = ev.set.Value;
            }
            else
            {
                newR = ((handler.currentRecoil + ev.add) - handler.lossPerTick) * ev.multiply;
            }
            var clampedNew = Math.Clamp(newR, 0f, handler.maxRecoil);
            RaiseLocalEvent(id, new RecoilChangedEvent()
            {
                oldRecoil = oldR,
                currentRecoil = clampedNew,
                fromTick = _gameTiming.CurTick
            });

            if (clampedNew <= 0f && oldR <= 0f)
                RemCompDeferred<ActiveRecoilHandlerComponent>(id);
        }
    }
}
