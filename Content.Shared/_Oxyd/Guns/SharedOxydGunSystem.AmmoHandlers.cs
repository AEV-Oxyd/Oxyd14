using System.Linq;
using Content.Shared._Oxyd.Framework;
using Content.Shared._Oxyd.Framework.Collections;
using Content.Shared.Interaction;
using Content.Shared.Interaction.Events;
using Content.Shared.Verbs;
using Content.Shared.Whitelist;
using Robust.Shared.GameStates;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.Shared._Oxyd.OxydGunSystem;

public abstract partial class SharedOxydGunSystem
{
    [Dependency] protected EntityWhitelistSystem whitelist = default!;

    private bool _inOptimisticRevolverRemove;

    [SubscribeLocalEvent]
    public void OnAttack(Entity<OxydGunComponent> gun, ref InteractUsingEvent args)
    {
        if (args.Handled)
            return;
        if (TerminatingOrDeleted(args.Used))
            return;
        var ev = new GunTryLoadAmmoEvent(args.Used, true, args.User);
        RaiseLocalEvent(gun, ref ev);
        args.Handled = ev.handled;
    }

    [SubscribeLocalEvent]
    public void MagazineCompInit(Entity<OxydMagazineComponent> ent, ref ComponentInit args)
    {
        if (string.IsNullOrEmpty(ent.Comp.storeKey))
            ent.Comp.storeKey = oxydContents;
        conts.EnsureContainer(ent, ent.Comp.storeKey, (int)ent.Comp.maxBullets);
    }

    [SubscribeLocalEvent]
    public void OnMagazineInteractUsing(Entity<OxydMagazineComponent> mag, ref InteractUsingEvent args)
    {
        if (args.Handled)
            return;
        if (TerminatingOrDeleted(args.Used))
            return;
        if (mag.Comp.whitelist.Components is not null || mag.Comp.whitelist.Tags is not null)
        {
            if (!whitelist.IsWhitelistPass(mag.Comp.whitelist, args.Used))
                return;
        }
        else if (!HasComp<OxydBulletComponent>(args.Used))
        {
            return;
        }

        var storeKey = string.IsNullOrEmpty(mag.Comp.storeKey) ? oxydContents : mag.Comp.storeKey;
        args.Handled = conts.TryInsertEntity(mag.Owner, storeKey, args.Used, ContainerOpMode.Predicted, actor: args.User);
    }

    [SubscribeLocalEvent]
    public void OnMagazineUseInHand(Entity<OxydMagazineComponent> mag, ref UseInHandEvent args)
    {
        if (args.Handled)
            return;
        var storeKey = string.IsNullOrEmpty(mag.Comp.storeKey) ? oxydContents : mag.Comp.storeKey;
        if (!conts.GetContainer(mag.Owner, storeKey, out var cont))
            return;
        if (cont.contained.Count == 0)
            return;
        var target = cont.contained[^1];
        if (conts.TryRemoveEntity(mag.Owner, cont, target, ContainerOpMode.Predicted, actor: args.User))
        {
            _hands.TryPickupAnyHand(args.User, target);
            args.Handled = true;
        }
    }

    [SubscribeLocalEvent]
    public void ChamberInit(Entity<OxydChamberComponent> ent, ref ComponentInit args) => InitializeMappings(ent, ent.Comp.providers);

    [SubscribeLocalEvent]
    public void MagazineInit(Entity<OxydMagazineChamberComponent> ent, ref ComponentInit args) => InitializeMappings(ent, ent.Comp.providers);

    [SubscribeLocalEvent]
    public void RevolverInit(Entity<OxydRevolvingChamberComponent> ent, ref ComponentInit args) => InitializeMappings(ent, ent.Comp.providers);

    public void InitializeMappings(EntityUid uid, Dictionary<string, ChamberData> data)
    {
        foreach (var (key, values) in data)
        {
            if (values.capacity == 0)
                values.capacity = values.basecapacity;
            values.store = $"{key}-{chamberStoreKey}";
            conts.EnsureContainer(uid, values.store, values.capacity);
        }
    }

    public void InitializeMappings(EntityUid uid, Dictionary<string, MagazineData> data)
    {
        foreach (var (key, values) in data)
        {
            if (values.capacity == 0)
                values.capacity = values.basecapacity;
            values.store = $"{key}-{magazineStoreKey}-{chamberStoreKey}";
            conts.EnsureContainer(uid, values.store, values.capacity);
            values.magstore = $"{key}-{magazineStoreKey}";
            conts.EnsureContainer(uid, values.magstore, 1);
        }
    }

    public void InitializeMappings(EntityUid uid, Dictionary<string, RevolverData> data)
    {
        foreach (var (key, values) in data)
        {
            if (values.capacity == 0)
                values.capacity = values.basecapacity;
            values.store = $"{key}-{revolverStoreKey}";
            conts.EnsureContainer(uid, values.store, values.capacity);
            if (values.loaded.Length == 0)
            {
                Array.Resize(ref values.loaded, values.capacity);
                Array.Fill(values.loaded, EntityUid.Invalid);
            }
        }
    }

    [SubscribeLocalEvent]
    public void ChamberGetState(Entity<OxydChamberComponent> gun, ref ComponentGetState args)
    {
        var state = new ChamberComponentState();
        foreach (var (key, data) in gun.Comp.providers)
        {
            state.Providers[key] = new ChamberProviderNetworkData
            {
                Store = data.store,
                OperatingMode = data.operatingMode,
                Pushback = data.pushback,
                Capacity = data.capacity,
                BaseCapacity = data.basecapacity,
            };
        }

        args.State = state;
    }

    [SubscribeLocalEvent]
    public void ChamberHandleState(Entity<OxydChamberComponent> gun, ref ComponentHandleState args)
    {
        if (args.Current is not ChamberComponentState state)
            return;

        foreach (var (key, netData) in state.Providers)
        {
            if (!gun.Comp.providers.TryGetValue(key, out var existing))
            {
                existing = new ChamberData();
                gun.Comp.providers[key] = existing;
            }

            existing.store = netData.Store;
            existing.operatingMode = netData.OperatingMode;
            existing.pushback = netData.Pushback;
            existing.capacity = netData.Capacity;
            existing.basecapacity = netData.BaseCapacity;
        }
    }

    [SubscribeLocalEvent]
    public void MagazineChamberGetState(Entity<OxydMagazineChamberComponent> gun, ref ComponentGetState args)
    {
        var state = new MagazineChamberComponentState
        {
            MagAbove = gun.Comp.magAbove,
            MagInhands = gun.Comp.MagInhands,
        };

        foreach (var (key, data) in gun.Comp.providers)
        {
            state.Providers[key] = new MagazineChamberProviderNetworkData
            {
                Store = data.store,
                MagStore = data.magstore,
                OperatingMode = data.operatingMode,
                Pushback = data.pushback,
                Capacity = data.capacity,
                BaseCapacity = data.basecapacity,
            };
        }

        args.State = state;
    }

    [SubscribeLocalEvent]
    public void MagazineChamberHandleState(Entity<OxydMagazineChamberComponent> gun, ref ComponentHandleState args)
    {
        if (args.Current is not MagazineChamberComponentState state)
            return;

        gun.Comp.magAbove = state.MagAbove;
        gun.Comp.MagInhands = state.MagInhands;

        foreach (var (key, netData) in state.Providers)
        {
            if (!gun.Comp.providers.TryGetValue(key, out var existing))
            {
                existing = new MagazineData();
                gun.Comp.providers[key] = existing;
            }

            existing.store = netData.Store;
            existing.magstore = netData.MagStore;
            existing.operatingMode = netData.OperatingMode;
            existing.pushback = netData.Pushback;
            existing.capacity = netData.Capacity;
            existing.basecapacity = netData.BaseCapacity;
        }
    }

    // Revolver

    [SubscribeLocalEvent]
    public void RevolverGetState(Entity<OxydRevolvingChamberComponent> gun, ref ComponentGetState args)
    {
        var dict = new Dictionary<string, RevolverNetworkData>(gun.Comp.providers.Count);
        foreach (var (key, data) in gun.Comp.providers)
        {
            var netLoaded = new NetEntity[data.loaded.Length];
            for (var i = 0; i < data.loaded.Length; i++)
            {
                var slotEnt = data.loaded[i];
                netLoaded[i] = slotEnt != EntityUid.Invalid && !TerminatingOrDeleted(slotEnt)
                    ? GetNetEntity(slotEnt)
                    : NetEntity.Invalid;
            }

            dict[key] = new RevolverNetworkData
            {
                store = data.store,
                index = data.index,
                capacity = data.capacity,
                basecapacity = data.basecapacity,
                loadedNet = netLoaded,
            };
        }

        args.State = new RevolverDataState
        {
            Ack = gun.Comp.Ack,
            providers = dict,
        };
    }

    [SubscribeLocalEvent]
    public void RevolverApplyState(Entity<OxydRevolvingChamberComponent> gun, ref ComponentHandleState args)
    {
        if (args.Current is not RevolverDataState state)
            return;

        var localActor = GetLocalGunActorNetEntity();
        var refTick = GetRevolverExpiryReferenceTick();

        var epochChanged = state.Ack.ResyncEpoch != gun.Comp.Ack.ResyncEpoch;
        var ackMatchesLocal = localActor != NetEntity.Invalid && state.Ack.LastOpActor == localActor;
        var ownTakeoverAck = epochChanged &&
                             ackMatchesLocal &&
                             gun.Comp.Ack.LastOpActor != localActor &&
                             state.Ack.LastAckedOpId != 0 &&
                             state.Ack.ResyncEpoch == gun.Comp.Ack.ResyncEpoch + 1;
        var otherActorMutated = state.Ack.LastOpActor != NetEntity.Invalid &&
                                localActor != NetEntity.Invalid &&
                                state.Ack.LastOpActor != localActor &&
                                state.Ack.LastOpActor != gun.Comp.Ack.LastOpActor;

        if ((epochChanged && !ownTakeoverAck) || otherActorMutated)
        {
            gun.Comp.PendingOps.Clear();
        }
        else if (gun.Comp.PendingOps.Count > 0)
        {
            for (var i = gun.Comp.PendingOps.Count - 1; i >= 0; i--)
            {
                var op = gun.Comp.PendingOps[i];
                if ((ackMatchesLocal && op.OpId != 0 && state.Ack.LastAckedOpId != 0 && op.OpId <= state.Ack.LastAckedOpId) ||
                    (refTick != GameTick.Zero && TickRollingDictionary<byte>.SignedTickDelta(op.SourceTick, refTick) > OxydPredContainerSystem.MaxPendingOpTicks))
                {
                    gun.Comp.PendingOps.RemoveAt(i);
                }
            }
        }

        gun.Comp.Ack = state.Ack;

        var dictRef = gun.Comp.providers;
        foreach (var (key, netData) in state.providers)
        {
            var loaded = new EntityUid[Math.Max(0, netData.capacity)];
            Array.Fill(loaded, EntityUid.Invalid);
            var copyLen = Math.Min(loaded.Length, netData.loadedNet.Length);
            for (var i = 0; i < copyLen; i++)
            {
                if (netData.loadedNet[i] == NetEntity.Invalid)
                    continue;
                var ent = EnsureEntity<OxydRevolvingChamberComponent>(netData.loadedNet[i], gun.Owner);
                if (ent == EntityUid.Invalid || TerminatingOrDeleted(ent))
                    continue;
                if ((MetaData(ent).Flags & MetaDataFlags.Detached) != 0)
                    continue;
                loaded[i] = ent;
            }

            var existingWhitelist = dictRef.TryGetValue(key, out var existing)
                ? existing.whitelist
                : new EntityWhitelist();

            dictRef[key] = new RevolverData
            {
                store = netData.store,
                index = netData.index,
                capacity = netData.capacity,
                basecapacity = netData.basecapacity,
                whitelist = existingWhitelist,
                loaded = loaded,
            };
        }

        // Reset replay flags so pending optimistic revolver ops replay in tick order during PredictTicks().
        for (var i = 0; i < gun.Comp.PendingOps.Count; i++)
        {
            var op = gun.Comp.PendingOps[i];
            op.AppliedThisPass = false;
            gun.Comp.PendingOps[i] = op;
        }

        if (gun.Comp.PendingOps.Count > 0)
            OnRevolverPendingOpRecorded(gun.Owner);
    }

    public void ReplayDueRevolverOps(Entity<OxydRevolvingChamberComponent> gun, GameTick maxTickInclusive)
    {
        if (_gameTiming.ApplyingState || gun.Comp.PendingOps.Count == 0)
            return;

        var anyApplied = false;
        for (var i = 0; i < gun.Comp.PendingOps.Count; i++)
        {
            var op = gun.Comp.PendingOps[i];
            if (op.AppliedThisPass || op.SourceTick > maxTickInclusive)
                continue;

            op.AppliedThisPass = true;
            gun.Comp.PendingOps[i] = op;

            if (!gun.Comp.providers.TryGetValue(op.ProviderId, out var data) || data.capacity <= 0)
                continue;

            var slot = data.index;
            data.index = (data.index + 1) % data.capacity;
            if (op.ConsumedBullet != EntityUid.Invalid &&
                slot >= 0 &&
                slot < data.loaded.Length &&
                data.loaded[slot] == op.ConsumedBullet)
            {
                data.loaded[slot] = EntityUid.Invalid;
            }

            anyApplied = true;
        }

        if (anyApplied)
            Dirty(gun);
    }

    private void RecordRevolverPendingOp(Entity<OxydRevolvingChamberComponent> gun, PendingRevolverOp op)
    {
        var list = gun.Comp.PendingOps;
        if (list.Count >= OxydPredContainerSystem.MaxPendingOpsPerContainer)
            list.RemoveAt(0);

        if (list.Count > 0)
        {
            var last = list[^1];
            if (op.SourceTick < last.SourceTick || (op.SourceTick == last.SourceTick && op.OpId < last.OpId))
            {
                list.Add(op);
                list.Sort(static (a, b) =>
                {
                    var cmp = a.SourceTick.CompareTo(b.SourceTick);
                    return cmp != 0 ? cmp : a.OpId.CompareTo(b.OpId);
                });
                OnRevolverPendingOpRecorded(gun.Owner);
                return;
            }
        }

        list.Add(op);
        OnRevolverPendingOpRecorded(gun.Owner);
    }

    public void AckGunContainerOps(EntityUid gun, EntityUid actorEntity, uint opId)
    {
        if (!_netManager.IsServer || opId == 0)
            return;

        conts.AckClientOp(gun, actorEntity, opId);

        if (TryComp<OxydMagazineChamberComponent>(gun, out var magChamber))
        {
            foreach (var data in magChamber.providers.Values)
            {
                if (TryGetLoadedMagazine(gun, data, out var mag, out _))
                    conts.AckClientOp(mag.Owner, actorEntity, opId);
            }
        }

        if (TryComp<OxydRevolvingChamberComponent>(gun, out var rev))
        {
            var netActor = GetNetEntity(actorEntity);
            if (rev.Ack.LastOpActor != NetEntity.Invalid && rev.Ack.LastOpActor != netActor)
                rev.Ack.ResyncEpoch++;
            rev.Ack.LastOpActor = netActor;
            rev.Ack.LastAckedOpId = opId;
            Dirty(gun, rev);
        }
    }

    public void ForceResyncGunContainers(EntityUid gun)
    {
        if (!_netManager.IsServer)
            return;

        conts.ForceResync(gun);

        if (TryComp<OxydMagazineChamberComponent>(gun, out var magChamber))
        {
            foreach (var data in magChamber.providers.Values)
            {
                if (TryGetLoadedMagazine(gun, data, out var mag, out _))
                    conts.ForceResync(mag.Owner);
            }
        }

        if (TryComp<OxydRevolvingChamberComponent>(gun, out var rev))
        {
            rev.Ack.ResyncEpoch++;
            Dirty(gun, rev);
        }
    }

    private void RecordServerRevolverPredictedMutation(OxydRevolvingChamberComponent rev, EntityUid? actor)
    {
        if (!_netManager.IsServer)
            return;

        if (actor is not { } actorUid || TerminatingOrDeleted(actorUid))
        {
            rev.Ack.ResyncEpoch++;
            return;
        }

        var netActor = GetNetEntity(actorUid);
        if (rev.Ack.LastOpActor != NetEntity.Invalid && rev.Ack.LastOpActor != netActor)
        {
            rev.Ack.ResyncEpoch++;
            rev.Ack.LastAckedOpId = 0;
        }

        rev.Ack.LastOpActor = netActor;
    }

    [SubscribeLocalEvent]
    public void RevolverApplyMods(Entity<OxydRevolvingChamberComponent> gun, ref ModifiersUpdatedEvent args)
    {
        if (_netManager.IsClient)
            return;
        foreach (var provider in gun.Comp.providers.Values)
        {
            var newCap = Math.Max(0, provider.basecapacity + args.mods.gunCapacityAdd);
            if (newCap == provider.capacity)
                continue;

            // Remove excess bullets from slots being truncated BEFORE resizing the array.
            if (newCap < provider.loaded.Length)
            {
                for (var i = newCap; i < provider.loaded.Length; i++)
                {
                    var excess = provider.loaded[i];
                    if (excess != EntityUid.Invalid && !TerminatingOrDeleted(excess))
                        conts.TryRemoveEntity(gun, provider.store, excess, ContainerOpMode.Predicted);
                }
            }

            var oldLen = provider.loaded.Length;
            Array.Resize(ref provider.loaded, newCap);
            for (var i = oldLen; i < newCap; i++)
                provider.loaded[i] = EntityUid.Invalid;

            provider.capacity = newCap;
            if (provider.capacity == 0 || provider.index >= provider.capacity)
                provider.index = 0;
            conts.SetContainerCapacity(gun, provider.store, provider.capacity);
        }

        gun.Comp.Ack.ResyncEpoch++;
        Dirty(gun);
    }

    [SubscribeLocalEvent]
    public void ChamberApplyMods(Entity<OxydChamberComponent> gun, ref ModifiersUpdatedEvent args)
    {
        if (_netManager.IsClient)
            return;

        var changed = false;
        foreach (var provider in gun.Comp.providers.Values)
        {
            var newCap = Math.Max(0, provider.basecapacity + args.mods.gunCapacityAdd);
            if (newCap == provider.capacity)
                continue;
            provider.capacity = newCap;
            conts.SetContainerCapacity(gun, provider.store, provider.capacity);
            changed = true;
        }

        if (changed)
            Dirty(gun);
    }

    [SubscribeLocalEvent]
    public void MagazineApplyMods(Entity<OxydMagazineChamberComponent> gun, ref ModifiersUpdatedEvent args)
    {
        if (_netManager.IsClient)
            return;

        var changed = false;
        foreach (var provider in gun.Comp.providers.Values)
        {
            var newCap = Math.Max(0, provider.basecapacity + args.mods.gunCapacityAdd);
            if (newCap == provider.capacity)
                continue;
            provider.capacity = newCap;
            conts.SetContainerCapacity(gun, provider.store, provider.capacity);
            changed = true;
        }

        if (changed)
            Dirty(gun);
    }

    [SubscribeLocalEvent]
    public void RevolverContInsert(Entity<OxydRevolvingChamberComponent> gun, ref PredContInserted args)
    {
        if (!args.container.key.Contains(revolverStoreKey))
            return;
        if (!_gameTiming.ApplyingState && gun.Comp.PendingOps.Count > 0 && _gameTiming.CurTick > GameTick.Zero)
            ReplayDueRevolverOps(gun, new GameTick(_gameTiming.CurTick.Value - 1));
        foreach (var (_, data) in gun.Comp.providers)
        {
            if (data.store != args.container.key)
                continue;
            if (data.loaded.Length == 0 || data.capacity <= 0)
                break;

            // Avoid duplicate slot entries during replay.
            if (data.loaded.IndexOf(args.uid) != -1)
                break;

            var index = Math.Clamp(data.index, 0, data.loaded.Length - 1);
            var iterationLimit = Math.Min(data.capacity, data.loaded.Length);
            var iters = 0;
            while (iters++ < iterationLimit)
            {
                if (data.loaded[index] == EntityUid.Invalid || TerminatingOrDeleted(data.loaded[index]))
                {
                    data.loaded[index] = args.uid;
                    Dirty(gun);
                    break;
                }
                index++;
                if (index >= iterationLimit)
                    index = 0;
            }

            break;
        }
    }

    [SubscribeLocalEvent]
    public void RevolverContRemove(Entity<OxydRevolvingChamberComponent> gun, ref PredContRemoved args)
    {
        if (!args.container.key.Contains(revolverStoreKey))
            return;
        if (!_gameTiming.ApplyingState && gun.Comp.PendingOps.Count > 0 && _gameTiming.CurTick > GameTick.Zero)
            ReplayDueRevolverOps(gun, new GameTick(_gameTiming.CurTick.Value - 1));
        foreach (var (_, data) in gun.Comp.providers)
        {
            if (data.store != args.container.key)
                continue;
            var index = data.loaded.IndexOf(args.uid);
            if (index == -1)
                break;
            data.loaded[index] = EntityUid.Invalid;
            if (_netManager.IsServer && !_inOptimisticRevolverRemove)
                RecordServerRevolverPredictedMutation(gun.Comp, null);
            Dirty(gun);
            break;
        }
    }

    [SubscribeLocalEvent]
    public void RevolverLoadAmmo(Entity<OxydRevolvingChamberComponent> gun, ref GunTryLoadAmmoEvent args)
    {
        if (args.handled)
            return;
        foreach (var provider in gun.Comp.providers.Values)
        {
            if (!whitelist.IsWhitelistPass(provider.whitelist, args.ammo))
                continue;
            args.handled = conts.TryInsertEntity(gun.Owner, provider.store, args.ammo, ContainerOpMode.Predicted, actor: args.User);
            if (args.handled)
            {
                RecordServerRevolverPredictedMutation(gun.Comp, args.User);
                Dirty(gun);
                return;
            }
        }
    }

    [SubscribeLocalEvent]
    public void RevolverHasAmmo(Entity<OxydRevolvingChamberComponent> gun, ref GunHasAmmoEvent args)
    {
        if (!_gameTiming.ApplyingState && gun.Comp.PendingOps.Count > 0 && _gameTiming.CurTick > GameTick.Zero)
            ReplayDueRevolverOps(gun, new GameTick(_gameTiming.CurTick.Value - 1));
        if (!gun.Comp.providers.TryGetValue(args.providerId, out var data))
            return;
        if (!conts.GetContainer(gun, data.store, out _))
            return;
        if (data.loaded.Length == 0 || data.index < 0 || data.index >= data.loaded.Length)
            return;
        var slot = data.loaded[data.index];
        args.hasAmmo = slot != EntityUid.Invalid && !TerminatingOrDeleted(slot);
    }

    [SubscribeLocalEvent]
    public void RevolverGetAmmo(Entity<OxydRevolvingChamberComponent> gun, ref GunTryGetAmmoEvent args)
    {
        if (!_gameTiming.ApplyingState && gun.Comp.PendingOps.Count > 0 && _gameTiming.CurTick > GameTick.Zero)
            ReplayDueRevolverOps(gun, new GameTick(_gameTiming.CurTick.Value - 1));
        if (!gun.Comp.providers.TryGetValue(args.providerId, out var data))
            return;
        if (!conts.GetContainer(gun, data.store, out var cont))
            return;
        if (data.loaded.Length == 0 || data.capacity <= 0)
            return;

        var o = data.index;
        data.index = (data.index + 1) % data.capacity;
        Dirty(gun);

        if (o < 0 || o >= data.loaded.Length)
            return;
        var target = data.loaded[o];
        if (target == EntityUid.Invalid || TerminatingOrDeleted(target))
        {
            if (_netManager.IsClient && _gameTiming.IsFirstTimePredicted && args.OpId != 0)
            {
                RecordRevolverPendingOp(gun, new PendingRevolverOp
                {
                    OpId = args.OpId,
                    SourceTick = _gameTiming.CurTick,
                    ProviderId = args.providerId,
                    ConsumedBullet = EntityUid.Invalid,
                    AppliedThisPass = true,
                });
            }
            return;
        }
        if (!TryComp<OxydBulletComponent>(target, out var bullet))
            return;

        bool removed;
        var prevInOptRemove = _inOptimisticRevolverRemove;
        _inOptimisticRevolverRemove = true;
        try
        {
            removed = conts.TryRemoveEntity(gun, cont, target, ContainerOpMode.Optimistic, consumeDelete: true, opId: args.OpId);
        }
        finally
        {
            _inOptimisticRevolverRemove = prevInOptRemove;
        }

        if (!removed)
            return;

        if (_netManager.IsClient && _gameTiming.IsFirstTimePredicted && args.OpId != 0)
        {
            RecordRevolverPendingOp(gun, new PendingRevolverOp
            {
                OpId = args.OpId,
                SourceTick = _gameTiming.CurTick,
                ProviderId = args.providerId,
                ConsumedBullet = target,
                AppliedThisPass = true,
            });
        }

        TrySpawnCasing(gun.Owner, bullet);
        args.ammo = target;
        args.projectile = bullet.projectileEntity;
    }

    [SubscribeLocalEvent]
    public void ChamberLoadAmmo(Entity<OxydChamberComponent> gun, ref GunTryLoadAmmoEvent args)
    {
        if (args.handled)
            return;
        foreach (var (_, data) in gun.Comp.providers)
        {
            if (!conts.GetContainer(gun, data.store, out var cont))
                continue;
            if (!whitelist.IsWhitelistPass(data.whitelist, args.ammo))
                continue;
            int? targetIndex = data.pushback ? 0 : null;
            args.handled = conts.TryInsertEntity(gun, cont, args.ammo, ContainerOpMode.Predicted, targetIndex, actor: args.User);
            if (args.handled)
                return;
        }
    }

    [SubscribeLocalEvent]
    public void ChamberHasAmmo(Entity<OxydChamberComponent> gun, ref GunHasAmmoEvent args)
    {
        if (!gun.Comp.providers.TryGetValue(args.providerId, out var data))
            return;
        if (!conts.GetContainer(gun, data.store, out var cont))
            return;
        if (!TryComp<OxydGunComponent>(gun, out _))
            return;
        args.hasAmmo = cont.contained.Count > 0;
    }

    [SubscribeLocalEvent]
    public void ChamberGetAmmo(Entity<OxydChamberComponent> gun, ref GunTryGetAmmoEvent args)
    {
        if (!gun.Comp.providers.TryGetValue(args.providerId, out var data))
            return;
        if (!conts.GetContainer(gun, data.store, out var cont))
            return;
        if (!TryComp<OxydGunComponent>(gun, out var gcomp))
            return;
        if (FH.hasAny(data.operatingMode, COM.Boltable) && !gcomp.bolted)
            return;
        if (FH.hasAny(data.operatingMode, COM.Pumpable) && !gcomp.pumped)
            return;
        if (cont.contained.Count == 0)
            return;
        var target = cont.contained[0];
        if (!TryComp<OxydBulletComponent>(target, out var bullet))
            return;
        bool removed;
        var prevInOptRemove = _inOptimisticRevolverRemove;
        _inOptimisticRevolverRemove = true;
        try
        {
            removed = conts.TryRemoveEntity(gun, cont, target, ContainerOpMode.Optimistic, consumeDelete: true, opId: args.OpId);
        }
        finally
        {
            _inOptimisticRevolverRemove = prevInOptRemove;
        }

        if (!removed)
            return;
        TrySpawnCasing(gun.Owner, bullet);
        gcomp.bolted = false;
        gcomp.pumped = false;
        Dirty(gun.Owner, gcomp);
        args.ammo = target;
        args.projectile = bullet.projectileEntity;
    }

    [SubscribeLocalEvent]
    public void ChamberAfterAmmo(Entity<OxydChamberComponent> gun, ref GunAfterUseAmmoEvent args)
    {
        if (!gun.Comp.providers.TryGetValue(args.providerId, out var data))
            return;
        if (!TryComp<OxydGunComponent>(gun, out var gcomp))
            return;
        if (FH.hasAll(data.operatingMode, COM.Boltable | COM.BoltClosedAutoload))
        {
            gcomp.bolted = true;
            Dirty(gun.Owner, gcomp);
        }
    }

    // Magazine Chamber

    public bool TryGetLoadedMagazine(EntityUid gun, MagazineData data, out Entity<OxydMagazineComponent> mag, out OxydContainer magCont)
    {
        mag = default;
        magCont = default!;
        if (!conts.GetContainer(gun, data.magstore, out var magStoreCont))
            return false;
        if (magStoreCont.contained.Count == 0)
            return false;
        var magUid = magStoreCont.contained[0];
        if (!TryComp<OxydMagazineComponent>(magUid, out var magComp))
            return false;
        var storeKey = string.IsNullOrEmpty(magComp.storeKey) ? oxydContents : magComp.storeKey;
        if (!conts.GetContainer(magUid, storeKey, out var foundMagCont))
            return false;
        mag = (magUid, magComp);
        magCont = foundMagCont;
        return true;
    }

    public bool ShouldAutoChamber(EntityUid gun, MagazineData data)
    {
        if (FH.hasAny(data.operatingMode, COM.Auto))
            return true;
        if (TryComp<OxydGunComponent>(gun, out var gcomp) &&
            FH.hasAll(data.operatingMode, COM.Boltable | COM.BoltClosedAutoload) &&
            gcomp.bolted)
            return true;
        return false;
    }

    /// <summary>
    /// Cycles rounds from the inserted magazine into the gun's chamber container up to the chamber's capacity.
    /// Uses atomic <see cref="OxydPredContainerSystem.TryTransferEntity"/> so bullets never reparent into magstore.
    /// </summary>
    public bool TryChamberFromMagazine(
        EntityUid gun,
        MagazineData data,
        ContainerOpMode mode = ContainerOpMode.Predicted,
        uint opId = 0,
        EntityUid? actor = null)
    {
        if (!conts.GetContainer(gun, data.store, out var chamberCont))
            return false;
        if (!TryGetLoadedMagazine(gun, data, out var mag, out var magCont))
            return false;

        var chamberedAny = false;
        while ((chamberCont.capacityLimit is null || chamberCont.contained.Count < chamberCont.capacityLimit) &&
               magCont.contained.Count > 0)
        {
            var bullet = magCont.contained[^1];
            int? targetIndex = data.pushback ? 0 : null;
            if (!conts.TryTransferEntity(mag.Owner, magCont, gun, chamberCont, bullet, mode, targetIndex, opId, actor))
                break;
            chamberedAny = true;
        }

        return chamberedAny;
    }

    [SubscribeLocalEvent]
    public void MagazineLoadAmmo(Entity<OxydMagazineChamberComponent> gun, ref GunTryLoadAmmoEvent args)
    {
        if (args.handled)
            return;

        var isMag = HasComp<OxydMagazineComponent>(args.ammo);
        foreach (var (_, data) in gun.Comp.providers)
        {
            if (isMag)
            {
                if (!conts.GetContainer(gun, data.magstore, out var magStoreCont))
                    continue;
                if (data.magwhitelist.Components is not null || data.magwhitelist.Tags is not null)
                {
                    if (!whitelist.IsWhitelistPass(data.magwhitelist, args.ammo))
                        continue;
                }
                args.handled = conts.TryInsertEntity(gun, magStoreCont, args.ammo, ContainerOpMode.Predicted, actor: args.User);
                if (args.handled)
                {
                    if (ShouldAutoChamber(gun, data))
                        TryChamberFromMagazine(gun, data, ContainerOpMode.Predicted, actor: args.User);
                    doVisUpdate(gun.Owner);
                    return;
                }
            }
            else
            {
                if (!conts.GetContainer(gun, data.store, out var chamberCont))
                    continue;
                if (data.whitelist.Components is not null || data.whitelist.Tags is not null)
                {
                    if (!whitelist.IsWhitelistPass(data.whitelist, args.ammo))
                        continue;
                }
                else if (!HasComp<OxydBulletComponent>(args.ammo))
                {
                    continue;
                }
                int? targetIndex = data.pushback ? 0 : null;
                args.handled = conts.TryInsertEntity(gun, chamberCont, args.ammo, ContainerOpMode.Predicted, targetIndex, actor: args.User);
                if (args.handled)
                    return;
            }
        }
    }

    [SubscribeLocalEvent]
    public void MagazineHasAmmo(Entity<OxydMagazineChamberComponent> gun, ref GunHasAmmoEvent args)
    {
        if (!gun.Comp.providers.TryGetValue(args.providerId, out var data))
            return;
        if (!conts.GetContainer(gun, data.store, out var chamberCont))
            return;
        if (!TryComp<OxydGunComponent>(gun, out var gcomp))
            return;
        if (FH.hasAny(data.operatingMode, COM.Boltable) && !gcomp.bolted)
            return;
        if (FH.hasAny(data.operatingMode, COM.Pumpable) && !gcomp.pumped)
            return;

        if (chamberCont.contained.Count > 0)
        {
            args.hasAmmo = true;
            return;
        }

        if (ShouldAutoChamber(gun, data) &&
            TryGetLoadedMagazine(gun, data, out _, out var magCont) &&
            magCont.contained.Count > 0)
        {
            args.hasAmmo = true;
        }
    }

    [SubscribeLocalEvent]
    public void MagazineGetAmmo(Entity<OxydMagazineChamberComponent> gun, ref GunTryGetAmmoEvent args)
    {
        if (!gun.Comp.providers.TryGetValue(args.providerId, out var data))
            return;
        if (!conts.GetContainer(gun, data.store, out var chamberCont))
            return;
        if (!TryComp<OxydGunComponent>(gun, out var gcomp))
            return;
        if (FH.hasAny(data.operatingMode, COM.Boltable) && !gcomp.bolted)
            return;
        if (FH.hasAny(data.operatingMode, COM.Pumpable) && !gcomp.pumped)
            return;

        if (chamberCont.contained.Count == 0 && ShouldAutoChamber(gun, data))
            TryChamberFromMagazine(gun, data, ContainerOpMode.Optimistic, args.OpId);

        if (chamberCont.contained.Count == 0)
            return;
        var target = chamberCont.contained[0];
        if (!TryComp<OxydBulletComponent>(target, out var bullet))
            return;

        if (!conts.TryRemoveEntity(gun, chamberCont, target, ContainerOpMode.Optimistic, consumeDelete: true, opId: args.OpId))
            return;
        TrySpawnCasing(gun.Owner, bullet);
        if (!FH.hasAny(data.operatingMode, COM.Auto))
            gcomp.bolted = false;
        gcomp.pumped = false;
        Dirty(gun.Owner, gcomp);
        args.ammo = target;
        args.projectile = bullet.projectileEntity;
    }

    [SubscribeLocalEvent]
    public void MagazineAfterAmmo(Entity<OxydMagazineChamberComponent> gun, ref GunAfterUseAmmoEvent args)
    {
        if (!gun.Comp.providers.TryGetValue(args.providerId, out var data))
            return;
        if (!TryComp<OxydGunComponent>(gun, out var gcomp))
            return;
        if (FH.hasAny(data.operatingMode, COM.Auto) ||
            FH.hasAll(data.operatingMode, COM.Boltable | COM.BoltClosedAutoload))
        {
            gcomp.bolted = true;
            Dirty(gun.Owner, gcomp);
            TryChamberFromMagazine(gun, data, ContainerOpMode.Optimistic, args.OpId);
        }
    }

    public bool TryEjectMagazine(Entity<OxydMagazineChamberComponent> gun, EntityUid user, bool handlePredict = true)
    {
        foreach (var (_, data) in gun.Comp.providers)
        {
            if (!conts.GetContainer(gun, data.magstore, out var magStoreCont))
                continue;
            if (magStoreCont.contained.Count == 0)
                continue;
            var target = magStoreCont.contained[0];

            if (conts.TryRemoveEntity(gun, magStoreCont, target, ContainerOpMode.Predicted, actor: user))
            {
                if (_netManager.IsServer)
                    conts.ForceResync(target);
                _hands.TryPickupAnyHand(user, target);
                doVisUpdate(gun.Owner);
                return true;
            }
        }

        return false;
    }

    [SubscribeLocalEvent]
    public void MagazineUseInHand(Entity<OxydMagazineChamberComponent> gun, ref UseInHandEvent args)
    {
        if (args.Handled)
            return;
        args.Handled = TryEjectMagazine(gun, args.User, true);
    }

    [SubscribeLocalEvent]
    public void LaserProviderHasAmmo(Entity<OxydGunLaserProviderComponent> gun, ref GunHasAmmoEvent args)
    {
        if (!gun.Comp.providers.TryGetValue(args.providerId, out var data) || string.IsNullOrEmpty(data.laser.Id))
            return;

        args.hasAmmo = data.cost <= 0f || hasDischargeAmount(gun.Owner, data.cost);
    }

    [SubscribeLocalEvent]
    public void LaserProviderGetAmmo(Entity<OxydGunLaserProviderComponent> gun, ref GunTryGetAmmoEvent args)
    {
        if (!gun.Comp.providers.TryGetValue(args.providerId, out var data) || string.IsNullOrEmpty(data.laser.Id))
            return;

        if (data.cost > 0f)
        {
            if (!tryDischargeAmount(gun.Owner, data.cost, out var battery))
                return;

            args.ammo = battery.Value;
        }
        else
        {
            args.ammo = gun.Owner;
        }

        args.projectile = data.laser;
    }

    [SubscribeLocalEvent]
    public void MagazineAltVerbs(Entity<OxydMagazineChamberComponent> gun, ref GetVerbsEvent<AlternativeVerb> args)
    {
        if (!args.CanAccess || !args.CanInteract || args.Hands == null)
            return;

        var hasMag = false;
        foreach (var (_, data) in gun.Comp.providers)
        {
            if (conts.GetContainer(gun, data.magstore, out var magStoreCont) && magStoreCont.contained.Count > 0)
            {
                hasMag = true;
                break;
            }
        }

        if (!hasMag)
            return;

        var user = args.User;
        args.Verbs.Add(new AlternativeVerb
        {
            Act = () => TryEjectMagazine(gun, user, true),
            Text = "Eject Magazine",
        });
    }

    [SubscribeLocalEvent]
    public void MagazineContInsert(Entity<OxydMagazineChamberComponent> gun, ref PredContInserted args)
    {
        foreach (var (_, data) in gun.Comp.providers)
        {
            if (args.container.key == data.magstore)
            {
                doVisUpdate(gun.Owner);
                break;
            }
        }
    }

    [SubscribeLocalEvent]
    public void MagazineContRemove(Entity<OxydMagazineChamberComponent> gun, ref PredContRemoved args)
    {
        foreach (var (_, data) in gun.Comp.providers)
        {
            if (args.container.key == data.magstore)
            {
                doVisUpdate(gun.Owner);
                break;
            }
        }
    }

    [SubscribeLocalEvent]
    public void MagazineContReset(Entity<OxydMagazineChamberComponent> gun, ref PredContStateReset args)
    {
        foreach (var (_, data) in gun.Comp.providers)
        {
            if (args.resetted.ContainsKey(data.magstore))
            {
                doVisUpdate(gun.Owner);
                break;
            }
        }
    }

    private void TrySpawnCasing(EntityUid gun, OxydBulletComponent bullet)
    {
        if (!_netManager.IsServer)
            return;
        if (bullet.casingEntity is not { } casing || string.IsNullOrEmpty(casing.Id))
            return;

        SpawnNextToOrDrop(casing, gun);
    }
}
