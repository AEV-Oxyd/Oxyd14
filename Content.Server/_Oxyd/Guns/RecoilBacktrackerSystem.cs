using Content.Shared._Oxyd.Framework.Collections;
using Content.Shared._Oxyd.OxydGunSystem;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Guns;

/// <summary>
/// Tracks historical recoil per tick using <see cref="TickRollingDictionary{TValue}"/>.
/// Safe against uint underflow for future or out-of-order ticks.
/// </summary>
public sealed partial class RecoilBacktrackerSystem : EntitySystem
{
    [Dependency] private IGameTiming _timing = default!;

    [SubscribeLocalEvent]
    private void OnRequestRecoil(Entity<PlayerRecoilBacktrackerComponent> ent, ref GunGetInaccuracyEvent args)
    {
        if (args.simTick == _timing.CurTick)
            return;
        if (!TryComp<RecoilHandlerComponent>(ent, out var rcomp))
            return;
        if (ent.Comp.Recoils.TryGetFloor(args.simTick, out _, out var historicalRecoil))
            args.addedInaccuracy += SharedOxydGunSystem.getRecoilDeviation(historicalRecoil, rcomp.maxRecoil, rcomp.maxDeviation);
    }

    [SubscribeLocalEvent]
    private void OnStart(Entity<PlayerRecoilBacktrackerComponent> ent, ref ComponentStartup args)
    {
        if (!TryComp<RecoilHandlerComponent>(ent, out var recoil))
            return;

        var curTick = _timing.CurTick;
        if (curTick == GameTick.Zero)
        {
            ent.Comp.Recoils.Set(GameTick.Zero, Math.Clamp(recoil.currentRecoil, 0f, recoil.maxRecoil));
            return;
        }

        var ticksToDo = (uint)Math.Max(1, ServerOxydGunSystem.MaxTicksIncosistencyBehind);
        var startTick = curTick.Value > ticksToDo ? new GameTick(curTick.Value - ticksToDo) : GameTick.First;
        ent.Comp.Recoils.FillRange(startTick, curTick, Math.Clamp(recoil.currentRecoil, 0f, recoil.maxRecoil));
    }

    [SubscribeLocalEvent]
    private void OnRecoilChange(Entity<PlayerRecoilBacktrackerComponent> ent, ref RecoilChangedEvent args)
    {
        if (!TryComp<RecoilHandlerComponent>(ent, out var recoilCom))
            return;

        var clampedCurrent = Math.Clamp(args.currentRecoil, 0f, recoilCom.maxRecoil);
        var signedDiff = TickRollingDictionary<float>.SignedTickDelta(args.fromTick, _timing.CurTick);

        if (signedDiff > 0 && ent.Comp.Recoils.TryGetValue(args.fromTick, out var prevRecoil))
        {
            var deltaDiff = clampedCurrent - prevRecoil;
            ent.Comp.Recoils.Set(args.fromTick, clampedCurrent);

            for (var offset = 1; offset < signedDiff; offset++)
            {
                var targetTick = new GameTick(args.fromTick.Value + (uint)offset);
                var recoilLoss = 0f;
                if (offset + 1 < signedDiff &&
                    ent.Comp.Recoils.TryGetValue(targetTick, out var currVal) &&
                    ent.Comp.Recoils.TryGetValue(new GameTick(targetTick.Value + 1), out var nextVal))
                {
                    var stepChange = currVal - nextVal;
                    if (stepChange < recoilCom.lossPerTick)
                        recoilLoss = recoilCom.lossPerTick - stepChange;
                }

                if (ent.Comp.Recoils.TryGetValue(targetTick, out var existing))
                {
                    var applied = deltaDiff > 0f
                        ? MathF.Max(0f, deltaDiff - recoilLoss)
                        : deltaDiff;
                    ent.Comp.Recoils.Set(targetTick, Math.Clamp(existing + applied, 0f, recoilCom.maxRecoil));
                }
            }
        }
        else
        {
            ent.Comp.Recoils.Set(args.fromTick, clampedCurrent);
        }

        ent.Comp.Recoils.PruneOlderThanAge(_timing.CurTick, (uint)Math.Max(1, ServerOxydGunSystem.MaxTicksIncosistencyBehind));
    }
}
