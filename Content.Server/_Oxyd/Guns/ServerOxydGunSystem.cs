using System.Numerics;
using Content.Server._Oxyd.LagCompensation;
using Content.Shared;
using Content.Shared._Oxyd;
using Content.Shared._Oxyd.Limbs;
using Content.Shared._Oxyd.OxydGunSystem;
using Content.Shared.Containers;
using Content.Shared.Interaction.Events;
using Robust.Server.Player;
using Robust.Shared.Configuration;
using Robust.Shared.Map;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Guns;

public record struct QueuedClientInterpret(ClientSideInterpretingFiremode Args, ICommonSession Session);

/// <summary>
/// This handles...
/// </summary>
///
public sealed partial class ServerOxydGunSystem : SharedOxydGunSystem
{

    [Dependency] private IPlayerManager _playerManager = default!;
    [Dependency] private ServerOxydProjectileSystem _oxydProjectileSystem = default!;
    [Dependency] private OxydLagCompensationSystem _lagComp = default!;

    public static int MaxTicksIncosistencyBehind = OxydCvars.maxPastTicks.DefaultValue;
    public static int MaxTicksAhead = OxydCvars.maxFutureTicks.DefaultValue;
    public List<Queue<object>> delayedMessages = new List<Queue<object>>();
    public List<Queue<object>> immediateStatus = new List<Queue<object>>();
    public int currentMessagesIndex = 0;
    public int currentImmediateIndex = 0;
    public float acceptableOffset = OxydCvars.ShooterPosValidationTolerance.DefaultValue;

    public override void doVisUpdate(EntityUid gun)
    {
        return;
    }

    public override void Initialize()
    {
        base.Initialize();
        Subs.CVar(_cfg, OxydCvars.ShooterPosValidationTolerance, v => acceptableOffset = Math.Max(0.25f, v), true);

        SubscribeLocalEvent<OxydMagazineComponent, MapInitEvent>(onMagazineInitialized, after: new[] { typeof(ContainerFillSystem) });
        SubscribeLocalEvent<RecoilHandlerComponent, ComponentInit>(onAddRecoil);
        SubscribeLocalEvent<OxydHandheldGunComponent, DroppedEvent>(onDrop);
        SubscribeNetworkEvent<ClientSideDoneInterpretingFiremode>(OnClientEndInterpret);
        SubscribeNetworkEvent<ClientSideInterpretingFiremode>(OnClientInterpret);
        SubscribeNetworkEvent<FiremodeClientsideFiredEvent>(OnClientFireGun);
        SubscribeNetworkEvent<FiremodeMouseStatus>(OnClientMouseInform);
        SubscribeNetworkEvent<FiremodeChangedEvent>(OnClientFiremodeChange);
        SubscribeNetworkEvent<GunSafetyChangedEvent>(OnClientSafetyChange);

        for (var i = 0; i < MaxTicksAhead; i++)
            delayedMessages.Add(new Queue<object>());

        for (var i = 0; i < MaxTicksAhead; i++)
            immediateStatus.Add(new Queue<object>());
    }

    public void onDrop(Entity<OxydHandheldGunComponent> ent, ref DroppedEvent args)
    {
        if (!TryComp<OxydGunComponent>(ent, out var gcomp))
            return;
        var c = EnsureComp<FiremodeStateHandlerComponent>(ent);
        var frd = gcomp.selectedFiremodePrototype;
        if (frd.Active)
        {
#if DEBUG
            if (_debugGunLogging)
                Log.Debug($"Resetting thrown weapon");
#endif
            ResetFiremode(frd, (ent.Owner, gcomp), args.User);
            TotalResync((ent, gcomp));
            c.silenceDesyncs = _gameTiming.CurTime + TimeSpan.FromMilliseconds(500);

        }
        else
        {
#if DEBUG
            if (_debugGunLogging)
                Log.Debug($"Thrown but not reset weapon");
#endif
        }
    }


    public void doMessageTick()
    {
        while(delayedMessages[currentMessagesIndex].TryDequeue(out var thing))
        {
            switch (thing)
            {
                case QueuedClientInterpret ev:
                    DoNetMessage(ev.Args, 0, ev.Session);
                    break;
                case ClientSideDoneInterpretingFiremode ev:
                    DoNetMessage(ev, 0);
                    break;
                case  FiremodeClientsideFiredEvent ev:
                    DoNetMessage(ev, 0);
                    break;
                default:
                    Log.Error($"Unimplemented doMessageTick in ServerOxydGunSystem for {thing}");
                    break;
            }

        }
        delayedMessages[currentMessagesIndex].Clear();
        currentMessagesIndex = (currentMessagesIndex + 1) % MaxTicksAhead;
    }

    public void doStatusTick()
    {
        while(immediateStatus[currentImmediateIndex].TryDequeue(out var thing))
        {
            //Log.Debug($"Dequeqed {thing} at {_gameTiming.CurTime}");
            switch (thing)
            {
                case FiremodeMouseStatus ev:
                    DoNetMessage(ev, 0);
                    break;
                default:
                    Log.Error($"Unimplemented STATUS  in ServerOxydGunSystem for {thing}");
                    break;
            }

        }
        immediateStatus[currentImmediateIndex].Clear();
        currentImmediateIndex = (currentImmediateIndex + 1) % MaxTicksAhead;
    }

    public void queueMessage(object thing, int tickDiff)
    {
        delayedMessages[(currentMessagesIndex + tickDiff) % MaxTicksAhead].Enqueue(thing);
    }

    public void queueStatus(object thing, int tickDiff)
    {
        immediateStatus[(currentImmediateIndex + tickDiff) % MaxTicksAhead].Enqueue(thing);
    }


    public void onAddRecoil(Entity<RecoilHandlerComponent> ent, ref ComponentInit args)
    {
        EnsureComp<PlayerRecoilBacktrackerComponent>(ent);
    }
    // validates the user's position to the gun entity
    public bool ValidateUserPosition(Entity<OxydGunComponent> gun, EntityUid user)
    {
        if (HasComp<OxydHandheldGunComponent>(gun) && !_hands.IsHolding(user, gun.Owner))
        {
#if DEBUG
            if (_debugGunLogging)
                Log.Debug($"Entity {user} failed userPosition check! using gun {gun}");
#endif
            return false;
        }

        return true;
    }
    /// <summary>
    /// Validates the client's firing position against the shooter's lag-compensated historical snapshot
    /// at <paramref name="clientTick"/> (with current world position fallback and same-map enforcement).
    /// </summary>
    public bool ValidateFiringPosition(Entity<OxydGunComponent> gun, EntityUid user, MapCoordinates firingPos, GameTick clientTick)
    {
        if (!HasComp<OxydHandheldGunComponent>(gun))
            return true;

        var serverMapCoords = _transformSystem.GetMapCoordinates(user);
        if (firingPos.MapId == MapId.Nullspace || firingPos.MapId != serverMapCoords.MapId)
            return false;

        if (_lagComp.TryGetSnapshotAtTick(user, clientTick, out var snap, 2) &&
            snap.MapId == firingPos.MapId &&
            Vector2.Distance(snap.WorldPosition, firingPos.Position) <= acceptableOffset)
        {
            return true;
        }

        if (Vector2.Distance(serverMapCoords.Position, firingPos.Position) <= acceptableOffset)
            return true;

#if DEBUG
        if (_debugGunLogging)
            Log.Debug($"Entity {user} failed firingPosition check! using gun {gun}, diff was {Vector2.Distance(serverMapCoords.Position, firingPos.Position)}");
#endif
        return false;
    }



    public void onMagazineInitialized(Entity<OxydMagazineComponent> ent, ref MapInitEvent args)
    {
        var storeKey = string.IsNullOrEmpty(ent.Comp.storeKey) ? oxydContents : ent.Comp.storeKey;
        var cnt = _containerSystem.EnsureContainer<Robust.Shared.Containers.Container>(ent, storeKey);
        if (!conts.GetContainer(ent, storeKey, out var oxydCont))
            oxydCont = conts.EnsureContainer(ent, storeKey, (int)ent.Comp.maxBullets);

        foreach (var bullet in cnt.ContainedEntities)
        {
            oxydCont.InsertInternal(bullet, GetNetEntity(bullet));
        }

        if (TryComp<OxydPredContComponent>(ent, out var predComp))
            Dirty(ent, predComp);
        Dirty(ent);
    }

    public void PunishChud(Entity<OxydGunComponent> target)
    {
        Log.Warning($"Doing total resync for {target.Owner}");
        if (!(TryComp<FiremodeStateHandlerComponent>(target, out var state) &&
              state.silenceDesyncs > _gameTiming.CurTime))
        {
            target.Comp.jammed = true;
            _audio.PlayPvs(_audio.ResolveSound(getJammedSound(false)), new EntityCoordinates(target.Owner, 0, 0));
        }

        TotalResync(target);
    }
    // when the gun desync!!
    public void TotalResync(Entity<OxydGunComponent> target)
    {
        if (TryComp<FiremodeStateHandlerComponent>(target, out var state))
        {
            ResetFiremode(target.Comp.selectedFiremodePrototype,target, state.shooterEntity);
            state.executedFiringSteps.Clear();
            state.shooterSession = null;
        }
        ForceResyncGunContainers(target.Owner);
        Dirty(target);
        if (TryComp<OxydPredContComponent>(target, out var gunPredCont))
            Dirty(target.Owner, gunPredCont);
        foreach(var comp in AllComps<BaseGunProvider>(target.Owner))
            Dirty(target.Owner, comp);
        foreach (var container in _containerSystem.GetAllContainers(target))
        {
            foreach (var ent in container.ContainedEntities)
            {
                if (TryComp<OxydPredContComponent>(ent, out var entPredCont))
                    Dirty(ent, entPredCont);
                foreach(var comp in AllComps<BaseGunProvider>(ent))
                    Dirty(ent, comp);
            }
        }
    }

    public override List<Entity<OxydProjectileComponent>>? TryFireGunAt(Entity<OxydGunComponent> gun, EntityUid shooter,
        MapCoordinates targetCoordinates, MapCoordinates firingCoordinates, int shots,
        uint baseProjectileId = 0, OxydLimb targetLimb = OxydLimb.Chest)
    {
        if (!preFireChecks(gun))
            return null;
        return base.TryFireGunAt(gun, shooter, targetCoordinates, firingCoordinates, shots, baseProjectileId, targetLimb);
    }



    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        doStatusTick();
        foreach (var ent in checkActive)
        {
#if DEBUG
            if (_debugGunLogging)
            {
                Log.Debug($"Active tick on PRE {ent.gun.Owner}");
                if (HasComp<OxydActiveFiremodeUpdatingComponent>(ent.gun) != ent.gun.Comp.keepUpdating)
                    Log.Debug($"Active set for {ent.gun.Owner}, {ent.gun.Comp.keepUpdating}");
            }
#endif
            if (ent.gun.Comp.keepUpdating)
            {
                if (HasComp<OxydActiveFiremodeUpdatingComponent>(ent.gun))
                    continue;
                var c = EnsureComp<OxydActiveFiremodeUpdatingComponent>(ent.gun);
                c.gun = ent.gun;
                c.FiremodePrototype = ent.firemode;
                c.shooter = ent.shooter;
            }
            else
            {
                if (!HasComp<OxydActiveFiremodeUpdatingComponent>(ent.gun))
                    continue;
                RemComp<OxydActiveFiremodeUpdatingComponent>(ent.gun);
            }
        }
        checkActive.Clear();
        var query = EntityQuery<OxydActiveFiremodeUpdatingComponent>();
        foreach (var active in query)
        {
            //Log.Error($"Handling active firemode cycle at {_gameTiming.RealTime}!");
            giveTickInterpTime(active.FiremodePrototype);
            TryExecuteFiremodeCycle(active.FiremodePrototype, active.gun, active.shooter);
            //Dirty(active.gun.Owner, active.gun.Comp);
        }
        doMessageTick();
        foreach (var ent in checkActive)
        {
#if DEBUG
            if (_debugGunLogging)
            {
                Log.Debug($"Active tick on POST {ent.gun.Owner}");
                if (HasComp<OxydActiveFiremodeUpdatingComponent>(ent.gun) != ent.gun.Comp.keepUpdating)
                    Log.Debug($"Active set for {ent.gun.Owner}, {ent.gun.Comp.keepUpdating}");
            }
#endif
            if (ent.gun.Comp.keepUpdating)
            {
                if (HasComp<OxydActiveFiremodeUpdatingComponent>(ent.gun))
                    continue;
                var c = EnsureComp<OxydActiveFiremodeUpdatingComponent>(ent.gun);
                c.gun = ent.gun;
                c.FiremodePrototype = ent.firemode;
                c.shooter = ent.shooter;
            }
            else
            {
                if (!HasComp<OxydActiveFiremodeUpdatingComponent>(ent.gun))
                    continue;
                RemComp<OxydActiveFiremodeUpdatingComponent>(ent.gun);
            }
        }
        checkActive.Clear();
    }

}
