using System.Linq;
using Content.Shared._Oxyd.Framework;
using Content.Shared._Oxyd.Framework.Collections;
using Content.Shared._Oxyd.Limbs;
using Content.Shared._Oxyd.OxydGunSystem;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Guns;

public partial class ServerOxydGunSystem
{
    public void updateMouseStat(OxydGunComponent gun, bool stat)
    {
#if DEBUG
        if (_debugGunLogging)
            Log.Debug($"Mouse:{stat}");
#endif
        gun.mouseDown = stat;
        gun.lastNetMouseUpdate = _gameTiming.CurTime;
    }

    private enum ClientTickCheckResult : byte
    {
        ExecuteNow = 0,
        QueueAhead = 1,
        Reject = 2,
    }

    /// <summary>
    /// Classifies an incoming client tick safely without uint underflow.
    /// </summary>
    private ClientTickCheckResult CheckClientTick(GameTick clientTick, out uint ticksBehind, out int ticksAhead)
    {
        var signedAhead = TickRollingDictionary<byte>.SignedTickDelta(_gameTiming.CurTick, clientTick);
        if (signedAhead >= MaxTicksAhead)
        {
            ticksBehind = 0;
            ticksAhead = signedAhead;
            return ClientTickCheckResult.Reject;
        }

        if (signedAhead >= 0)
        {
            ticksBehind = 0;
            ticksAhead = signedAhead;
            return ClientTickCheckResult.QueueAhead;
        }

        ticksAhead = 0;
        ticksBehind = (uint)(-signedAhead);
        return ticksBehind > (uint)MaxTicksIncosistencyBehind
            ? ClientTickCheckResult.Reject
            : ClientTickCheckResult.ExecuteNow;
    }

    public void OnClientMouseInform(FiremodeMouseStatus ev, EntitySessionEventArgs sessionArgs)
    {
        var player = sessionArgs.SenderSession;
        if (player.AttachedEntity is null)
            return;
        var gun = GetEntity(ev.gun);
        if (TerminatingOrDeleted(gun))
            return;
        if (!TryComp<OxydGunComponent>(gun, out _))
            return;

        switch (CheckClientTick(ev.clientTick, out var tickDiff, out var ticksAhead))
        {
            case ClientTickCheckResult.QueueAhead:
                queueStatus(ev, ticksAhead);
                return;
            case ClientTickCheckResult.Reject:
                return;
            default:
                DoNetMessage(ev, tickDiff);
                break;
        }
    }

    public void DoNetMessage(FiremodeMouseStatus args, uint tickDiff)
    {
#if DEBUG
        if (_debugGunLogging)
            Log.Debug($"Handling mouse status change at {_gameTiming.CurTime}, td {tickDiff}!");
#endif
        var gun = GetEntity(args.gun);
        if (TerminatingOrDeleted(gun))
            return;
        if (!TryComp<OxydGunComponent>(gun, out var gunComp))
            return;
        if (!TryComp<FiremodeStateHandlerComponent>(gun, out var handler))
            return;
        if (TerminatingOrDeleted(handler.shooterEntity))
            return;
        updateMouseStat(gunComp, args.held);

        if (gunComp.selectedFiremodePrototype.Active)
        {
#if DEBUG
            if (_debugGunLogging)
                Log.Debug($"Immediate interpret ran!");
#endif
            giveTickInterpTime(gunComp.selectedFiremodePrototype);
            TryExecuteFiremodeCycle(gunComp.selectedFiremodePrototype, (gun, gunComp), handler.shooterEntity);
        }
    }

    public void OnClientFiremodeChange(FiremodeChangedEvent ev, EntitySessionEventArgs arg)
    {
        var switcher = GetEntity(ev.switcher);
        var gun = GetEntity(ev.gun);
        if (TerminatingOrDeleted(gun))
            return;
        if (!TryComp<OxydGunComponent>(gun, out var gcomp))
            return;
        if (TerminatingOrDeleted(switcher))
            return;
        if (switcher != arg.SenderSession.AttachedEntity)
        {
            Log.Info($"{arg.SenderSession.Name} {arg.SenderSession.AttachedEntity} has tried to set the firemode for someone else. [EXPLOIT][BUG]");
            return;
        }
        if (!ValidateUserPosition((gun, gcomp), switcher))
            return;
        TryDoFiremodeSwitch((gun, gcomp), switcher);
    }

    public void OnClientSafetyChange(GunSafetyChangedEvent ev, EntitySessionEventArgs arg)
    {
        var switcher = GetEntity(ev.switcher);
        var gun = GetEntity(ev.gun);
        if (TerminatingOrDeleted(gun))
            return;
        if (!TryComp<OxydGunComponent>(gun, out var gcomp))
            return;
        if (TerminatingOrDeleted(switcher))
            return;
        if (switcher != arg.SenderSession.AttachedEntity)
        {
            Log.Info($"{arg.SenderSession.Name} {arg.SenderSession.AttachedEntity} has tried to set the safety for someone else. [EXPLOIT][BUG]");
            return;
        }
        if (!ValidateUserPosition((gun, gcomp), switcher))
            return;
        TryDoSafetySwitch((gun, gcomp), switcher);
        if (ev.newState != gcomp.safety)
        {
            Log.Error($"State desync on switching firearm safety of gun {gun} , by player {switcher}");
            Dirty(gun, gcomp);
        }
    }

    public void OnClientInterpret(ClientSideInterpretingFiremode args, EntitySessionEventArgs sessionArgs)
    {
#if DEBUG
        if (_debugGunLogging)
            Log.Debug($"Receiving client interpret at {_gameTiming.RealTime}");
#endif
        var player = sessionArgs.SenderSession;
        if (player.AttachedEntity is null)
            return;
        var gun = GetEntity(args.gun);
        if (TerminatingOrDeleted(gun))
            return;
        if (!TryComp<OxydGunComponent>(gun, out var gcomp))
            return;
        if (!ValidateUserPosition((gun, gcomp), player.AttachedEntity.Value))
            return;

        switch (CheckClientTick(args.clientTick, out var tickDiff, out var ticksAhead))
        {
            case ClientTickCheckResult.QueueAhead:
                queueMessage(new QueuedClientInterpret(args, player), ticksAhead);
                return;
            case ClientTickCheckResult.Reject:
                DirtyEntity(gun);
                return;
            default:
                DoNetMessage(args, tickDiff, player);
                break;
        }
    }

    public void DoNetMessage(ClientSideInterpretingFiremode args, uint tickDiff, ICommonSession player)
    {
#if DEBUG
        if (_debugGunLogging)
            Log.Debug($"Interpreting Client-Firemode at {_gameTiming.RealTime}, td {tickDiff}");
#endif
        var gun = GetEntity(args.gun);
        if (player.AttachedEntity is null)
        {
#if DEBUG
            if (_debugGunLogging)
                Log.Debug($"Interpret failed to AttachedEntity");
#endif
            return;
        }

        var shooter = player.AttachedEntity.Value;
        if (!TryComp<OxydGunComponent>(gun, out var gunComp))
        {
#if DEBUG
            if (_debugGunLogging)
                Log.Debug($"Interpret failed to GunComp");
#endif
            return;
        }
        if (TerminatingOrDeleted(gun) || TerminatingOrDeleted(shooter))
        {
#if DEBUG
            if (_debugGunLogging)
                Log.Debug($"Interpret failed to Deletion");
#endif
            return;
        }

        if (gunComp.selectedFiremodePrototype.Active)
        {
            Log.Error($"-555- Tried to start a interpret during an active firemode interp");
            return;
        }

        if (gunComp.jammed)
        {
            gunComp.jammed = false;
            Dirty(gun, gunComp);
        }

        if (gunComp.selectedFiremodePrototype.currentStep != args.clientsideStartingStep)
        {
            Log.Error($"State desync - interpret {gunComp.selectedFiremodePrototype.currentStep} != {args.clientsideStartingStep}");
            PunishChud((gun, gunComp));
            return;
        }

        gunComp.simulateAsTick = _gameTiming.CurTick - tickDiff;
        var c = EnsureComp<FiremodeStateHandlerComponent>(gun);
        c.shooterEntity = shooter;
        c.shooterSession = player;
        c.executedFiringSteps.Clear();
        c.catchupNeeded = (int)tickDiff;
        gunComp.selectedFiremodePrototype.timeBudget = _gameTiming.TickPeriod * (1 + tickDiff) + TimeSpan.FromMilliseconds(25);
        updateMouseStat(gunComp, args.mouseHeld);
        TryExecuteFiremodeCycle(gunComp.selectedFiremodePrototype, (gun, gunComp), shooter);
    }

    public void OnClientEndInterpret(ClientSideDoneInterpretingFiremode args, EntitySessionEventArgs sessionArgs)
    {
#if DEBUG
        if (_debugGunLogging)
            Log.Debug($"Receiving end interpret at {_gameTiming.RealTime}");
#endif
        var player = sessionArgs.SenderSession;
        if (player.AttachedEntity is null)
            return;
        var gun = GetEntity(args.gun);
        if (TerminatingOrDeleted(gun))
            return;
        if (!TryComp<OxydGunComponent>(gun, out var gcomp))
            return;
        if (!ValidateUserPosition((gun, gcomp), player.AttachedEntity.Value))
            return;

        switch (CheckClientTick(args.clientTick, out var tickDiff, out var ticksAhead))
        {
            case ClientTickCheckResult.QueueAhead:
                queueMessage(args, ticksAhead);
                return;
            case ClientTickCheckResult.Reject:
                return;
            default:
                DoNetMessage(args, tickDiff);
                break;
        }
    }

    public void DoNetMessage(ClientSideDoneInterpretingFiremode args, uint tickDiff)
    {
#if DEBUG
        if (_debugGunLogging)
            Log.Debug($"Ending Client-Firemode at {_gameTiming.RealTime}, td {tickDiff}");
#endif
        var gun = GetEntity(args.gun);
        if (TerminatingOrDeleted(gun))
            return;
        if (!TryComp<FiremodeStateHandlerComponent>(gun, out var handler))
        {
            Log.Error($"Sesiunea ---- are packet loss / increase sa termine firemodePrototype-uri neexistente pe arma {gun}");
            return;
        }

        if (!TryComp<OxydGunComponent>(gun, out var gunComp))
            return;
        if (gunComp.selectedFiremodePrototype.currentStep != args.stoppedAt)
        {
            Log.Error($"Sesiunea ------ are un state desync pe arma {gun}, {gunComp.selectedFiremodePrototype.currentStep} != {args.stoppedAt}");
        }
        updateMouseStat(gunComp, args.mouseHeld);
        ResetFiremode(gunComp.selectedFiremodePrototype, (gun, gunComp), handler.shooterEntity);
        if (handler.executedFiringSteps.Values.Sum(t => t.Count) != 0)
            Log.Warning($"Done Interpret on {gun} ended with unconsumed firing steps (client shot rejected or dropped)");
        handler.executedFiringSteps.Clear();
        handler.shooterEntity = EntityUid.Invalid;
        handler.shooterSession = null;
        handler.catchupNeeded = 0;
        handler.ticksFoward = 0;
        Dirty(gun, gunComp);
        RaiseNetworkEvent(new GunCompareFired { firedCount = (int)gunComp.timesFired, target = args.gun });
    }

    public void OnClientFireGun(FiremodeClientsideFiredEvent args, EntitySessionEventArgs sessionArgs)
    {
#if DEBUG
        if (_debugGunLogging)
            Log.Debug($"Receiving fire gun at {_gameTiming.RealTime}");
#endif
        var player = sessionArgs.SenderSession;
        if (player.AttachedEntity is null)
            return;
        var gun = GetEntity(args.gun);
        if (TerminatingOrDeleted(gun))
            return;
        if (!TryComp<OxydGunComponent>(gun, out var gcomp))
            return;
        if (!ValidateUserPosition((gun, gcomp), player.AttachedEntity.Value))
        {
            Log.Warning($"Failed to validate user pos for {gun}");
            PunishChud((gun, gcomp));
            return;
        }

        if (!ValidateFiringPosition((gun, gcomp), player.AttachedEntity.Value, _transformSystem.ToMapCoordinates(args.shotFrom), args.clientTick))
        {
            Log.Warning($"Did not fire {gun} due to failed position validation");
            PunishChud((gun, gcomp));
            return;
        }

        switch (CheckClientTick(args.clientTick, out var tickDiff, out var ticksAhead))
        {
            case ClientTickCheckResult.QueueAhead:
                queueMessage(args, ticksAhead);
                return;
            case ClientTickCheckResult.Reject:
                Log.Warning($"Message discarded for {gun} due to invalid client tick window");
                PunishChud((gun, gcomp));
                return;
            default:
                DoNetMessage(args, tickDiff);
                break;
        }
    }

    public void DoNetMessage(FiremodeClientsideFiredEvent args, uint tickDiff)
    {
#if DEBUG
        if (_debugGunLogging)
            Log.Debug($"Interpreting fire gun at {_gameTiming.RealTime}, td {tickDiff}");
#endif
        var gun = GetEntity(args.gun);
        if (TerminatingOrDeleted(gun))
            return;
        if (!TryComp<OxydGunComponent>(gun, out var gunComp))
            return;
        if (!TryComp<FiremodeStateHandlerComponent>(gun, out var handler))
        {
            Log.Error("Missing state handler");
            PunishChud((gun, gunComp));
            return;
        }
        if (TerminatingOrDeleted(handler.shooterEntity))
            return;

        if (!handler.executedFiringSteps.TryGetValue(args.firemodeStep, out var queue) || queue.Count == 0)
        {
            if (gunComp.selectedFiremodePrototype.Active)
            {
                giveTickInterpTime(gunComp.selectedFiremodePrototype);
                TryExecuteFiremodeCycle(gunComp.selectedFiremodePrototype, (gun, gunComp), handler.shooterEntity);
            }

            if (!handler.executedFiringSteps.TryGetValue(args.firemodeStep, out var queue1) || queue1.Count == 0)
            {
                if (gunComp.selectedFiremodePrototype.Active)
                {
                    gunComp.selectedFiremodePrototype.timeBudget += TimeSpan.FromMilliseconds(10);
                    TryExecuteFiremodeCycle(gunComp.selectedFiremodePrototype, (gun, gunComp), handler.shooterEntity);
#if DEBUG
                    if (_debugGunLogging)
                        Log.Debug($"-000- fire was given 10 ms");
#endif
                }

                if (!handler.executedFiringSteps.TryGetValue(args.firemodeStep, out var queue2) || queue2.Count == 0)
                {
                    Log.Warning($"-111- no fire step. step {args.firemodeStep} at {_gameTiming.RealTime}");
                    PunishChud((gun, gunComp));
                    return;
                }
            }
        }

        if (args.firemodeStep < 0 || args.firemodeStep >= gunComp.selectedFiremodePrototype.Effects.Count)
        {
            PunishChud((gun, gunComp));
            return;
        }

        var s = gunComp.selectedFiremodePrototype.Effects[args.firemodeStep];
        if (s is not OxydFiringGunEffect step)
        {
            Log.Error($"-222- not fire effect. step {args.firemodeStep} at {_gameTiming.RealTime}");
            PunishChud((gun, gunComp));
            return;
        }

        if (!handler.executedFiringSteps[args.firemodeStep].TryDequeue(out var damageMult))
        {
            PunishChud((gun, gunComp));
            Log.Error($"-333- no fire queued. step {args.firemodeStep} at {_gameTiming.RealTime}");
            return;
        }

        if (!args.targetLimb.IsSingleLimb())
        {
            Log.Error($"Rejected fire gun event with invalid multi-limb target: {args.targetLimb}");
            PunishChud((gun, gunComp));
            return;
        }

        var firedServerTick = _gameTiming.CurTick - tickDiff;
        gunComp.simulateAsTick = firedServerTick;
        var projectiles = TryFireGunAt(
            (gun, gunComp),
            handler.shooterEntity,
            _transformSystem.ToMapCoordinates(args.aimedPosition),
            _transformSystem.ToMapCoordinates(args.shotFrom),
            step.shots,
            args.firstProjectileId,
            args.targetLimb);

        if (projectiles is null || projectiles.Count == 0)
        {
#if DEBUG
            if (_debugGunLogging)
                Log.Debug($"-444- no projectile fired {_gameTiming.RealTime}");
#endif
            ForceResyncGunContainers(gun);
            return;
        }

        _charge.applyMultiplier(projectiles, damageMult);

        var shooterProjs = EnsureComp<ServerOxydShooterProjectilesComponent>(handler.shooterEntity);
        var lastAckOpId = 0u;
        if (args.firstProjectileId != 0)
        {
            // Cover ALL attempted shot IDs in the burst (including trailing empty revolver chambers),
            // not only projectiles that actually spawned.
            var idCursor = args.firstProjectileId;
            var attemptedShots = Math.Max(1, step.shots);
            for (var shotIdx = 0; shotIdx < attemptedShots; shotIdx++)
                lastAckOpId = NextNonZeroId(ref idCursor);
        }

        for (var i = 0; i < projectiles.Count; i++)
        {
            var bullet = projectiles[i];
            if (bullet.Comp.ClientProjectileId > lastAckOpId)
                lastAckOpId = bullet.Comp.ClientProjectileId;

            var pvsBlk = EnsureComp<ClientsidePleaseIgnoreComponent>(bullet.Owner);
            pvsBlk.IgnoreActor = GetNetEntity(handler.shooterEntity);
            Dirty(bullet.Owner, pvsBlk);

            var claim = EnsureComp<ServerOxydProjectileClaimComponent>(bullet.Owner);
            claim.Shooter = handler.shooterEntity;
            claim.ClientProjectileId = bullet.Comp.ClientProjectileId;
            claim.FiredServerTick = firedServerTick;
            claim.SpawnPosition = bullet.Comp.initialPosition;
            claim.WarpTicks = tickDiff;
            claim.WarpDurationSeconds = tickDiff * (float)_gameTiming.TickPeriod.TotalSeconds;

            if (!HasComp<OxydHitscanProjectileComponent>(bullet.Owner) && bullet.Comp.ClientProjectileId != 0)
                shooterProjs.Projectiles.Set(bullet.Comp.ClientProjectileId, bullet.Owner);
        }

        // Acknowledge client's optimistic container & revolver ops via uniform broadcast OxydTargetedAck.
        if (lastAckOpId != 0)
            AckGunContainerOps(gun, handler.shooterEntity, lastAckOpId);

        _oxydProjectileSystem.LaunchWarpedProjectiles(projectiles, (int)tickDiff, args.ImmediateHitscanClaims);
#if DEBUG
        if (_debugGunLogging)
            Log.Debug($"Fired Gun, {handler.executedFiringSteps[args.firemodeStep].Count}");
#endif
    }
}
