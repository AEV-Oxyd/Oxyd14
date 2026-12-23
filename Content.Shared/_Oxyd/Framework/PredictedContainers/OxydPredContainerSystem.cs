using System.Diagnostics.CodeAnalysis;
using Content.Shared._Oxyd.Framework.Collections;
using Content.Shared.Hands.EntitySystems;
using Robust.Shared.Containers;
using Robust.Shared.GameStates;
using Robust.Shared.Network;
using Robust.Shared.Timing;

namespace Content.Shared;

/// <summary>
/// Unified two-mode ordered container system supporting both engine-predicted (<see cref="ContainerOpMode.Predicted"/>)
/// and non-predictive optimistic (<see cref="ContainerOpMode.Optimistic"/>) operations using uniform broadcast
/// <see cref="Content.Shared._Oxyd.Framework.OxydTargetedAck"/> metadata (no SessionSpecific filtering).
/// </summary>
public abstract partial class OxydPredContainerSystem : EntitySystem
{
    [Dependency] private SharedContainerSystem _containers = default!;
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] protected SharedTransformSystem TransformSys = default!;
    [Dependency] protected IGameTiming GameTime = default!;
    [Dependency] private INetManager _net = default!;

    private EntityQuery<OxydPredContComponent> _opcq;
    private EntityQuery<ContainerManagerComponent> _cmq;
    private EntityQuery<MetaDataComponent> _metaq;
    private EntityQuery<TransformComponent> _xformq;

    public const int MaxPendingOpTicks = 20;
    public const int MaxPendingOpsPerContainer = 64;

    protected bool ReplayingPendingOps;

    public override void Initialize()
    {
        base.Initialize();
        _opcq = GetEntityQuery<OxydPredContComponent>();
        _cmq = GetEntityQuery<ContainerManagerComponent>();
        _metaq = GetEntityQuery<MetaDataComponent>();
        _xformq = GetEntityQuery<TransformComponent>();
    }

    protected virtual NetEntity GetLocalActorNetEntity() => NetEntity.Invalid;

    protected virtual GameTick GetStateExpiryReferenceTick() => GameTime.CurTick;

    protected virtual void OnPendingOpRecorded(EntityUid uid) { }

    protected virtual void ReplayDuePendingOps(EntityUid uid, OxydContainer container, GameTick maxTickInclusive) { }

    [SubscribeLocalEvent]
    public void OnContRemoved(EntityUid uid, OxydPredContComponent comp, EntRemovedFromContainerMessage args)
    {
        if (ReplayingPendingOps)
            return;

        if (args.Container is not Container baseCont ||
            !comp.containers.TryGetValue(baseCont.ID, out var cont) ||
            !cont.contained.Contains(args.Entity))
        {
            return;
        }

        if (GameTime.ApplyingState)
        {
            // Keep local view synced with ContainerManagerComponent when an entity detaches (e.g. PVS departure)
            // without touching serverNetContained or raising gameplay removal side effects.
            cont.RemoveInternal(args.Entity, GetNetEntity(args.Entity));
            RaiseLocalEvent(uid, new PredContStateReset((uid, comp), new Dictionary<string, OxydContainer> { [baseCont.ID] = cont }));
            return;
        }

        cont.RemoveInternal(args.Entity, GetNetEntity(args.Entity));
        if (_net.IsServer)
            cont.ack.ResyncEpoch++;

        RaiseLocalEvent(args.Entity, new PredContRemoved(args.Entity, (uid, comp), cont, GameTime.IsFirstTimePredicted));
        RaiseLocalEvent(uid, new PredContRemoved(args.Entity, (uid, comp), cont, GameTime.IsFirstTimePredicted));
        Dirty(uid, comp);
    }

    [SubscribeLocalEvent]
    public void OnContInserted(EntityUid uid, OxydPredContComponent comp, EntInsertedIntoContainerMessage args)
    {
        if (!GameTime.ApplyingState)
            return;

        if (args.Container is not Container baseCont ||
            !comp.containers.TryGetValue(baseCont.ID, out var cont) ||
            cont.contained.Contains(args.Entity))
        {
            return;
        }

        var netEnt = GetNetEntity(args.Entity);
        if (!cont.serverNetContained.Contains(netEnt))
            return;

        // Reconstruct ordered contained list when a PVS-detached or predicted-detached child re-attaches via
        // ContainerSystem.OnParentChanged after ResetPredictedEntities / PVS re-entry.
        RebuildContainedFromServerSnapshot(uid, cont, args.Entity);
        RaiseLocalEvent(uid, new PredContStateReset((uid, comp), new Dictionary<string, OxydContainer> { [baseCont.ID] = cont }));
    }

    [SubscribeLocalEvent]
    public void GetState(Entity<OxydPredContComponent> ent, ref ComponentGetState args)
    {
        var state = new PredContState();
        foreach (var (key, content) in ent.Comp.containers)
        {
            state.containers[key] = new ContWrap
            {
                CapacityLimit = content.capacityLimit,
                NetContained = new List<NetEntity>(content.netContained),
                Ack = content.ack,
            };
        }

        args.State = state;
    }

    [SubscribeLocalEvent]
    public void HandleState(Entity<OxydPredContComponent> ent, ref ComponentHandleState args)
    {
        if (args.Current is not PredContState state)
            return;

        // Remove container keys deleted on the server.
        List<string>? removedKeys = null;
        foreach (var key in ent.Comp.containers.Keys)
        {
            if (!state.containers.ContainsKey(key))
            {
                removedKeys ??= new List<string>();
                removedKeys.Add(key);
            }
        }

        if (removedKeys != null)
        {
            for (var i = 0; i < removedKeys.Count; i++)
                ent.Comp.containers.Remove(removedKeys[i]);
        }

        var localActor = GetLocalActorNetEntity();
        var refTick = GetStateExpiryReferenceTick();
        Dictionary<string, OxydContainer>? resetted = null;
        var keysRemoved = removedKeys != null && removedKeys.Count > 0;

        foreach (var (key, wrap) in state.containers)
        {
            if (!ent.Comp.containers.TryGetValue(key, out var local))
            {
                local = new OxydContainer { key = key };
                ent.Comp.containers[key] = local;
            }

            var changed = local.capacityLimit != wrap.CapacityLimit ||
                          local.ack.ResyncEpoch != wrap.Ack.ResyncEpoch ||
                          !ListsEqual(local.netContained, wrap.NetContained);

            // Reconcile PendingOps using broadcast OxydTargetedAck.
            var epochChanged = wrap.Ack.ResyncEpoch != local.ack.ResyncEpoch;
            var ackMatchesLocal = localActor != NetEntity.Invalid && wrap.Ack.LastOpActor == localActor;
            var ownTakeoverAck = epochChanged &&
                                 ackMatchesLocal &&
                                 local.ack.LastOpActor != localActor &&
                                 wrap.Ack.LastAckedOpId != 0 &&
                                 wrap.Ack.ResyncEpoch == local.ack.ResyncEpoch + 1;
            var otherActorMutated = wrap.Ack.LastOpActor != NetEntity.Invalid &&
                                    localActor != NetEntity.Invalid &&
                                    wrap.Ack.LastOpActor != localActor &&
                                    (wrap.Ack.LastOpActor != local.ack.LastOpActor || changed);

            if ((epochChanged && !ownTakeoverAck) || otherActorMutated)
            {
                local.pendingOps.Clear();
            }
            else if (local.pendingOps.Count > 0)
            {
                for (var i = local.pendingOps.Count - 1; i >= 0; i--)
                {
                    var op = local.pendingOps[i];
                    if ((ackMatchesLocal && op.OpId != 0 && wrap.Ack.LastAckedOpId != 0 && op.OpId <= wrap.Ack.LastAckedOpId) ||
                        (refTick != GameTick.Zero && TickRollingDictionary<byte>.SignedTickDelta(op.SourceTick, refTick) > MaxPendingOpTicks))
                    {
                        local.pendingOps.RemoveAt(i);
                    }
                }
            }

            local.ack = wrap.Ack;
            local.capacityLimit = wrap.CapacityLimit;

            local.serverNetContained.Clear();
            local.serverNetContained.AddRange(wrap.NetContained);

            RebuildContainedFromServerSnapshot(ent.Owner, local);

            for (var i = 0; i < local.pendingOps.Count; i++)
            {
                var op = local.pendingOps[i];
                op.AppliedThisPass = false;
                local.pendingOps[i] = op;
            }

            if (local.pendingOps.Count > 0)
                OnPendingOpRecorded(ent.Owner);

            if (changed)
            {
                resetted ??= new Dictionary<string, OxydContainer>();
                resetted[key] = local;
            }
        }

        if ((resetted != null && resetted.Count > 0) || keysRemoved)
            RaiseLocalEvent(ent, new PredContStateReset(ent, resetted ?? new Dictionary<string, OxydContainer>()));
    }

    public OxydContainer EnsureContainer(EntityUid entity, string key, int? capacity = null)
    {
        var sc = EnsureComp<ContainerManagerComponent>(entity);
        var oc = EnsureComp<OxydPredContComponent>(entity);
        _containers.EnsureContainer<Container>(entity, key, sc);

        if (oc.containers.TryGetValue(key, out var existing))
        {
            existing.key = key;
            if (existing.capacityLimit == null && capacity != null)
            {
                existing.capacityLimit = capacity;
                Dirty(entity, oc);
            }
            return existing;
        }

        var cont = new OxydContainer
        {
            key = key,
            capacityLimit = capacity,
        };
        oc.containers[key] = cont;
        Dirty(entity, oc);
        return cont;
    }

    public bool GetContainer(EntityUid uid, string key, [NotNullWhen(true)] out OxydContainer? cont)
    {
        cont = null;
        if (!_opcq.TryComp(uid, out var opc))
            return false;
        if (!opc.containers.TryGetValue(key, out cont))
            return false;

        if (!GameTime.ApplyingState && !ReplayingPendingOps && cont.pendingOps.Count > 0 && GameTime.CurTick > GameTick.Zero)
            ReplayDuePendingOps(uid, cont, new GameTick(GameTime.CurTick.Value - 1));

        return true;
    }

    public void SetContainerCapacity(EntityUid uid, string key, int? capacity = null)
    {
        if (!_net.IsServer)
            return;
        if (!GetContainer(uid, key, out var cont) || !_opcq.TryComp(uid, out var oc))
            return;

        if (capacity is { } newCap)
        {
            while (cont.contained.Count > newCap && cont.contained.Count > 0)
            {
                var last = cont.contained[^1];
                if (!TryRemoveEntity(uid, key, last, ContainerOpMode.Predicted))
                    break;
            }
        }

        cont.capacityLimit = capacity;
        cont.ack.ResyncEpoch++;
        Dirty(uid, oc);
    }

    public bool TryInsertEntity(
        EntityUid uid,
        string key,
        EntityUid target,
        ContainerOpMode mode = ContainerOpMode.Predicted,
        int? targetIndex = null,
        uint opId = 0,
        EntityUid? actor = null)
    {
        if (!GetContainer(uid, key, out var container))
            return false;
        return TryInsertEntity(uid, container, target, mode, targetIndex, opId, actor);
    }

    public bool TryInsertEntity(
        EntityUid uid,
        OxydContainer container,
        EntityUid target,
        ContainerOpMode mode = ContainerOpMode.Predicted,
        int? targetIndex = null,
        uint opId = 0,
        EntityUid? actor = null)
    {
        if (TerminatingOrDeleted(uid) || EntityManager.IsQueuedForDeletion(uid))
            return false;
        if (TerminatingOrDeleted(target) || EntityManager.IsQueuedForDeletion(target))
            return false;
        if (!_cmq.TryComp(uid, out var sc) || !_opcq.TryComp(uid, out var oc))
            return false;
        if (!container.CanInsert(target))
            return false;
        if (actor != null && _xformq.TryComp(target, out var targetXform) && targetXform.Anchored)
            return false;

        // If target is already inside another OxydContainer, perform an atomic cross-container transfer so
        // both containers stay consistent (and Optimistic mode records a paired Remove on the source container).
        if (_containers.TryGetContainingContainer(target, out var prevCont) &&
            (prevCont.Owner != uid || prevCont.ID != container.key) &&
            _opcq.TryComp(prevCont.Owner, out var prevOpc) &&
            prevOpc.containers.TryGetValue(prevCont.ID, out var prevOxydCont) &&
            prevOxydCont.contained.Contains(target))
        {
            return TryTransferEntity(prevCont.Owner, prevOxydCont, uid, container, target, mode, targetIndex, opId, actor);
        }

        if (!_containers.TryGetContainer(uid, container.key, out var mirror, sc))
            return false;

        bool inserted;
        if (_hands.IsHeld(target, out var holder))
        {
            if (actor != null && holder.Value != actor.Value)
                return false;
            inserted = _hands.TryDropIntoContainer((holder.Value, null), target, mirror, checkActionBlocker: actor != null) &&
                       mirror.Contains(target);
        }
        else
        {
            inserted = _containers.Insert(target, mirror) && mirror.Contains(target);
        }

        if (!inserted)
            return false;

        var netTarget = GetNetEntity(target);
        container.InsertInternal(target, netTarget, targetIndex);

        if (mode == ContainerOpMode.Predicted && _net.IsServer)
            RecordServerPredictedMutation(container, actor);

        if (mode == ContainerOpMode.Optimistic && _net.IsClient && GameTime.IsFirstTimePredicted)
        {
            RecordPendingOp(uid, container, new PendingContainerOp
            {
                OpId = opId,
                SourceTick = GameTime.CurTick,
                Kind = OxydContainerOpKind.Insert,
                Entity = target,
                NetEntity = netTarget,
                TargetIndex = targetIndex,
                Reparent = false,
                ExpectedSourceOwner = EntityUid.Invalid,
                AppliedThisPass = true,
            });
        }

        if (!TerminatingOrDeleted(target))
        {
            var ev = new PredContInserted(target, (uid, oc), container, GameTime.IsFirstTimePredicted);
            RaiseLocalEvent(target, ev);
            RaiseLocalEvent(uid, ev);
        }

        Dirty(uid, oc);
        return true;
    }

    public bool TryRemoveEntity(
        EntityUid uid,
        string key,
        EntityUid target,
        ContainerOpMode mode = ContainerOpMode.Predicted,
        bool consumeDelete = false,
        uint opId = 0,
        bool reparent = true,
        EntityUid? actor = null)
    {
        if (!GetContainer(uid, key, out var container))
            return false;
        return TryRemoveEntity(uid, container, target, mode, consumeDelete, opId, reparent, actor);
    }

    public bool TryRemoveEntity(
        EntityUid uid,
        OxydContainer container,
        EntityUid target,
        ContainerOpMode mode = ContainerOpMode.Predicted,
        bool consumeDelete = false,
        uint opId = 0,
        bool reparent = true,
        EntityUid? actor = null)
    {
        if (TerminatingOrDeleted(uid) || EntityManager.IsQueuedForDeletion(uid))
            return false;
        if (TerminatingOrDeleted(target) || EntityManager.IsQueuedForDeletion(target))
            return false;
        if (!_cmq.TryComp(uid, out var sc) || !_opcq.TryComp(uid, out var oc))
            return false;
        if (!container.CanRemove(target))
            return false;

        if (!_containers.TryGetContainer(uid, container.key, out var mirror, sc))
            return false;

        var doReparent = reparent && !consumeDelete;
        var prevReplay = ReplayingPendingOps;
        ReplayingPendingOps = true;
        bool removed;
        try
        {
            if (consumeDelete)
            {
                removed = DetachAndRemoveForConsume(target, mirror);
            }
            else
            {
                removed = _containers.Remove(target, mirror, reparent: doReparent);
            }
        }
        finally
        {
            ReplayingPendingOps = prevReplay;
        }

        if (!removed)
            return false;

        var netTarget = GetNetEntity(target);
        container.RemoveInternal(target, netTarget);

        if (mode == ContainerOpMode.Predicted && _net.IsServer)
            RecordServerPredictedMutation(container, actor);

        if (mode == ContainerOpMode.Optimistic && _net.IsClient && GameTime.IsFirstTimePredicted)
        {
            RecordPendingOp(uid, container, new PendingContainerOp
            {
                OpId = opId,
                SourceTick = GameTime.CurTick,
                Kind = consumeDelete ? OxydContainerOpKind.ConsumeRemove : OxydContainerOpKind.Remove,
                Entity = target,
                NetEntity = netTarget,
                Reparent = doReparent,
                AppliedThisPass = true,
            });
        }

        var ev = new PredContRemoved(target, (uid, oc), container, GameTime.IsFirstTimePredicted);
        RaiseLocalEvent(target, ev);
        RaiseLocalEvent(uid, ev);

        if (consumeDelete)
            QueueDel(target);

        Dirty(uid, oc);
        return true;
    }

    public bool TryTransferEntity(
        EntityUid fromUid,
        string fromKey,
        EntityUid toUid,
        string toKey,
        EntityUid target,
        ContainerOpMode mode = ContainerOpMode.Predicted,
        int? targetIndex = null,
        uint opId = 0,
        EntityUid? actor = null)
    {
        if (!GetContainer(fromUid, fromKey, out var fromContainer))
            return false;
        if (!GetContainer(toUid, toKey, out var toContainer))
            return false;
        return TryTransferEntity(fromUid, fromContainer, toUid, toContainer, target, mode, targetIndex, opId, actor);
    }

    public bool TryTransferEntity(
        EntityUid fromUid,
        OxydContainer fromContainer,
        EntityUid toUid,
        OxydContainer toContainer,
        EntityUid target,
        ContainerOpMode mode = ContainerOpMode.Predicted,
        int? targetIndex = null,
        uint opId = 0,
        EntityUid? actor = null)
    {
        if (TerminatingOrDeleted(fromUid) || EntityManager.IsQueuedForDeletion(fromUid))
            return false;
        if (TerminatingOrDeleted(toUid) || EntityManager.IsQueuedForDeletion(toUid))
            return false;
        if (TerminatingOrDeleted(target) || EntityManager.IsQueuedForDeletion(target))
            return false;
        if (fromUid == toUid && fromContainer.key == toContainer.key)
            return false;
        if (!_cmq.TryComp(fromUid, out var fromCm) || !_opcq.TryComp(fromUid, out var fromOc))
            return false;
        if (!_cmq.TryComp(toUid, out var toCm) || !_opcq.TryComp(toUid, out var toOc))
            return false;
        if (!fromContainer.CanRemove(target) || !toContainer.CanInsert(target))
            return false;
        if (!_containers.TryGetContainer(fromUid, fromContainer.key, out var fromMirror, fromCm))
            return false;
        if (!_containers.TryGetContainer(toUid, toContainer.key, out var toMirror, toCm))
            return false;
        if (!_containers.CanRemove(target, fromMirror) || !_containers.CanInsert(target, toMirror))
            return false;

        var prevReplay = ReplayingPendingOps;
        ReplayingPendingOps = true;
        bool moved;
        try
        {
            // SharedContainerSystem.Insert atomically checks CanInsert, removes from oldContainer with reparent: false,
            // and inserts directly into toMirror without ever reparenting to an intermediate parent container or grid.
            moved = _containers.Insert(target, toMirror) && toMirror.Contains(target);
        }
        finally
        {
            ReplayingPendingOps = prevReplay;
        }

        if (!moved)
            return false;

        var netTarget = GetNetEntity(target);
        fromContainer.RemoveInternal(target, netTarget);
        toContainer.InsertInternal(target, netTarget, targetIndex);

        if (mode == ContainerOpMode.Predicted && _net.IsServer)
        {
            RecordServerPredictedMutation(fromContainer, actor);
            RecordServerPredictedMutation(toContainer, actor);
        }

        if (mode == ContainerOpMode.Optimistic && _net.IsClient && GameTime.IsFirstTimePredicted)
        {
            RecordPendingOp(fromUid, fromContainer, new PendingContainerOp
            {
                OpId = opId,
                SourceTick = GameTime.CurTick,
                Kind = OxydContainerOpKind.Remove,
                Entity = target,
                NetEntity = netTarget,
                Reparent = false,
                ExpectedTargetOwner = toUid,
                AppliedThisPass = true,
            });
            RecordPendingOp(toUid, toContainer, new PendingContainerOp
            {
                OpId = opId,
                SourceTick = GameTime.CurTick,
                Kind = OxydContainerOpKind.Insert,
                Entity = target,
                NetEntity = netTarget,
                TargetIndex = targetIndex,
                Reparent = false,
                ExpectedSourceOwner = fromUid,
                AppliedThisPass = true,
            });
        }

        var remEv = new PredContRemoved(target, (fromUid, fromOc), fromContainer, GameTime.IsFirstTimePredicted);
        RaiseLocalEvent(target, remEv);
        RaiseLocalEvent(fromUid, remEv);

        if (!TerminatingOrDeleted(target))
        {
            var insEv = new PredContInserted(target, (toUid, toOc), toContainer, GameTime.IsFirstTimePredicted);
            RaiseLocalEvent(target, insEv);
            RaiseLocalEvent(toUid, insEv);
        }

        Dirty(fromUid, fromOc);
        Dirty(toUid, toOc);
        return true;
    }

    public void AckClientOp(EntityUid uid, EntityUid actorEntity, uint opId, string? key = null)
    {
        if (!_net.IsServer)
            return;
        if (!_opcq.TryComp(uid, out var oc))
            return;

        var netActor = GetNetEntity(actorEntity);
        if (key != null)
        {
            if (oc.containers.TryGetValue(key, out var cont))
                ApplyAck(cont, netActor, opId);
        }
        else
        {
            foreach (var cont in oc.containers.Values)
                ApplyAck(cont, netActor, opId);
        }

        Dirty(uid, oc);
    }

    public void ForceResync(EntityUid uid, string? key = null)
    {
        if (!_net.IsServer)
            return;
        if (!_opcq.TryComp(uid, out var oc))
            return;

        if (key != null)
        {
            if (oc.containers.TryGetValue(key, out var cont))
                cont.ack.ResyncEpoch++;
        }
        else
        {
            foreach (var cont in oc.containers.Values)
                cont.ack.ResyncEpoch++;
        }

        Dirty(uid, oc);
    }

    /// <summary>
    /// Removes an entity that is about to be deleted by detaching it directly to Nullspace first,
    /// so <see cref="SharedContainerSystem.OnParentChanged"/> removes it from the container while
    /// already in Nullspace without waking its physics or inserting it into the grid broadphase.
    /// </summary>
    protected bool DetachAndRemoveForConsume(EntityUid target, BaseContainer mirror)
    {
        if (!_containers.CanRemove(target, mirror))
            return false;

        if (_xformq.TryComp(target, out var xform))
            TransformSys.DetachEntity(target, xform);

        if (mirror.Contains(target))
            return _containers.Remove(target, mirror, reparent: false, force: true);

        return true;
    }

    private void RebuildContainedFromServerSnapshot(EntityUid owner, OxydContainer local, EntityUid? forceInclude = null)
    {
        local.contained.Clear();
        local.netContained.Clear();

        for (var i = 0; i < local.serverNetContained.Count; i++)
        {
            var netEnt = local.serverNetContained[i];
            var thing = EnsureEntity<OxydPredContComponent>(netEnt, owner);
            if (thing == EntityUid.Invalid || TerminatingOrDeleted(thing))
                continue;

            if (thing != forceInclude &&
                _metaq.TryComp(thing, out var meta) &&
                (meta.Flags & MetaDataFlags.Detached) != 0)
            {
                continue;
            }

            local.contained.Add(thing);
            local.netContained.Add(netEnt);
        }
    }

    private void RecordServerPredictedMutation(OxydContainer cont, EntityUid? actor)
    {
        if (!_net.IsServer)
            return;

        if (actor is not { } actorUid || TerminatingOrDeleted(actorUid))
        {
            cont.ack.ResyncEpoch++;
            return;
        }

        var netActor = GetNetEntity(actorUid);
        if (cont.ack.LastOpActor != NetEntity.Invalid && cont.ack.LastOpActor != netActor)
        {
            cont.ack.ResyncEpoch++;
            cont.ack.LastAckedOpId = 0;
        }

        cont.ack.LastOpActor = netActor;
    }

    private static void ApplyAck(OxydContainer cont, NetEntity netActor, uint opId)
    {
        if (cont.ack.LastOpActor != NetEntity.Invalid && cont.ack.LastOpActor != netActor)
            cont.ack.ResyncEpoch++;

        cont.ack.LastOpActor = netActor;
        cont.ack.LastAckedOpId = opId;
    }

    private void RecordPendingOp(EntityUid uid, OxydContainer container, PendingContainerOp op)
    {
        if (container.pendingOps.Count >= MaxPendingOpsPerContainer)
            container.pendingOps.RemoveAt(0);

        var list = container.pendingOps;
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
                OnPendingOpRecorded(uid);
                return;
            }
        }

        list.Add(op);
        OnPendingOpRecorded(uid);
    }

    private static bool ListsEqual(List<NetEntity> a, List<NetEntity> b)
    {
        if (a.Count != b.Count)
            return false;

        for (var i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i])
                return false;
        }

        return true;
    }
}
