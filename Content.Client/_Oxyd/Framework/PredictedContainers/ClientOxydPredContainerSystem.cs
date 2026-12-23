using Content.Client._Oxyd.OxydGunSystem;
using Content.Shared;
using Content.Shared._Oxyd.Framework.Collections;
using Content.Shared.Hands.EntitySystems;
using Robust.Client.Player;
using Robust.Client.Timing;
using Robust.Shared.Containers;
using Robust.Shared.Timing;

namespace Content.Client._Oxyd.Framework.PredictedContainers;

/// <summary>
/// Client-side override of <see cref="OxydPredContainerSystem"/> that replays unconfirmed
/// <see cref="ContainerOpMode.Optimistic"/> ops in tick order using the Active Component Pattern.
/// </summary>
public sealed class ClientOxydPredContainerSystem : OxydPredContainerSystem
{
    [Dependency] private IPlayerManager _playerManager = default!;
    [Dependency] private IClientGameTiming _clientTiming = default!;
    [Dependency] private SharedContainerSystem _containers = default!;
    [Dependency] private SharedHandsSystem _hands = default!;

    private EntityQuery<ContainerManagerComponent> _cmq;
    private EntityQuery<OxydPredContComponent> _opcq;

    public override void Initialize()
    {
        base.Initialize();
        UpdatesBefore.Add(typeof(ClientOxydGunSystem));
        _cmq = GetEntityQuery<ContainerManagerComponent>();
        _opcq = GetEntityQuery<OxydPredContComponent>();
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        if (GameTime.ApplyingState)
            return;

        var curTick = GameTime.CurTick;
        var expiryRefTick = GetStateExpiryReferenceTick();
        // On target tick (IsFirstTimePredicted == true), all inputs/Predicted ops for <= CurTick have already run,
        // so replay any remaining pending optimistic ops even if predictionTarget dipped by 1 tick due to ping jitter.
        var maxTick = GameTime.IsFirstTimePredicted ? GameTick.MaxValue : curTick;
        var query = EntityQueryEnumerator<ActiveOxydPredContComponent, OxydPredContComponent>();
        while (query.MoveNext(out var uid, out _, out var comp))
        {
            var hasAnyPending = false;
            foreach (var cont in comp.containers.Values)
            {
                for (var i = cont.pendingOps.Count - 1; i >= 0; i--)
                {
                    if (expiryRefTick != GameTick.Zero &&
                        TickRollingDictionary<byte>.SignedTickDelta(cont.pendingOps[i].SourceTick, expiryRefTick) > MaxPendingOpTicks)
                    {
                        cont.pendingOps.RemoveAt(i);
                    }
                }

                if (cont.pendingOps.Count > 0)
                {
                    ReplayDuePendingOps(uid, cont, maxTick);
                    hasAnyPending = true;
                }
            }

            if (!hasAnyPending)
                RemCompDeferred<ActiveOxydPredContComponent>(uid);
        }
    }

    protected override NetEntity GetLocalActorNetEntity()
    {
        if (_playerManager.LocalEntity is { } local && !TerminatingOrDeleted(local))
            return GetNetEntity(local);
        return NetEntity.Invalid;
    }

    protected override GameTick GetStateExpiryReferenceTick()
    {
        return _clientTiming.LastRealTick != GameTick.Zero
            ? _clientTiming.LastRealTick
            : GameTime.CurTick;
    }

    protected override void OnPendingOpRecorded(EntityUid uid)
    {
        EnsureComp<ActiveOxydPredContComponent>(uid);
    }

    protected override void ReplayDuePendingOps(EntityUid uid, OxydContainer container, GameTick maxTickInclusive)
    {
        if (GameTime.ApplyingState || container.pendingOps.Count == 0)
            return;
        if (TerminatingOrDeleted(uid) || EntityManager.IsQueuedForDeletion(uid))
            return;
        if (!_cmq.TryComp(uid, out var cm) || !_containers.TryGetContainer(uid, container.key, out var mirror, cm))
            return;

        var localEnt = _playerManager.LocalEntity;
        List<(OxydContainerOpKind Kind, EntityUid Ent)>? appliedEvents = null;
        var anyApplied = false;
        var prev = ReplayingPendingOps;
        ReplayingPendingOps = true;
        try
        {
            for (var i = 0; i < container.pendingOps.Count; i++)
            {
                var op = container.pendingOps[i];
                if (op.AppliedThisPass || op.SourceTick > maxTickInclusive)
                    continue;

                op.AppliedThisPass = true;
                container.pendingOps[i] = op;

                var ent = op.Entity != EntityUid.Invalid ? op.Entity : GetEntity(op.NetEntity);
                if (ent == EntityUid.Invalid || TerminatingOrDeleted(ent) || EntityManager.IsQueuedForDeletion(ent))
                    continue;

                switch (op.Kind)
                {
                    case OxydContainerOpKind.Insert:
                        if (!container.CanInsert(ent))
                            break;

                        if (!mirror.Contains(ent))
                        {
                            // Never yank an entity out of another player's hands or an unrelated container during replay.
                            if (_hands.IsHeld(ent, out var holder) && holder.Value != localEnt)
                                break;
                            if (_containers.TryGetContainingContainer(ent, out var curCont) &&
                                curCont.Owner != uid &&
                                curCont.Owner != op.ExpectedSourceOwner)
                            {
                                break;
                            }
                            if (!_containers.Insert(ent, mirror) || !mirror.Contains(ent))
                                break;
                        }

                        container.InsertInternal(ent, op.NetEntity, op.TargetIndex);
                        appliedEvents ??= new List<(OxydContainerOpKind, EntityUid)>();
                        appliedEvents.Add((op.Kind, ent));
                        anyApplied = true;
                        break;

                    case OxydContainerOpKind.Remove:
                        if (!container.CanRemove(ent))
                            break;

                        // If this Remove is the source half of an optimistic cross-container transfer and the paired
                        // target container still has a pending Insert for the same entity, defer the physical move to
                        // the target's atomic _containers.Insert(ent, toMirror) so the entity never leaves a container
                        // and never wakes physics mid-replay.
                        if (!op.Reparent &&
                            op.ExpectedTargetOwner != EntityUid.Invalid &&
                            HasPendingTransferInsert(op.ExpectedTargetOwner, ent, op.OpId))
                        {
                            container.RemoveInternal(ent, op.NetEntity);
                            appliedEvents ??= new List<(OxydContainerOpKind, EntityUid)>();
                            appliedEvents.Add((op.Kind, ent));
                            anyApplied = true;
                            break;
                        }

                        if (!mirror.Contains(ent) || _containers.Remove(ent, mirror, reparent: op.Reparent))
                        {
                            container.RemoveInternal(ent, op.NetEntity);
                            appliedEvents ??= new List<(OxydContainerOpKind, EntityUid)>();
                            appliedEvents.Add((op.Kind, ent));
                            anyApplied = true;
                        }
                        break;

                    case OxydContainerOpKind.ConsumeRemove:
                        if (container.CanRemove(ent) &&
                            (!mirror.Contains(ent) || DetachAndRemoveForConsume(ent, mirror)))
                        {
                            container.RemoveInternal(ent, op.NetEntity);
                            QueueDel(ent);
                            appliedEvents ??= new List<(OxydContainerOpKind, EntityUid)>();
                            appliedEvents.Add((op.Kind, ent));
                            anyApplied = true;
                        }
                        break;
                }
            }
        }
        finally
        {
            ReplayingPendingOps = prev;
        }

        if (anyApplied && _opcq.TryComp(uid, out var opc))
        {
            if (appliedEvents != null)
            {
                for (var i = 0; i < appliedEvents.Count; i++)
                {
                    var (kind, ent) = appliedEvents[i];
                    if (kind == OxydContainerOpKind.Insert)
                    {
                        if (!TerminatingOrDeleted(ent))
                        {
                            var ev = new PredContInserted(ent, (uid, opc), container, realChange: false);
                            RaiseLocalEvent(ent, ev);
                            RaiseLocalEvent(uid, ev);
                        }
                    }
                    else
                    {
                        var ev = new PredContRemoved(ent, (uid, opc), container, realChange: false);
                        RaiseLocalEvent(ent, ev);
                        RaiseLocalEvent(uid, ev);
                    }
                }
            }

            Dirty(uid, opc);
        }
    }

    private bool HasPendingTransferInsert(EntityUid targetOwner, EntityUid entity, uint opId)
    {
        if (TerminatingOrDeleted(targetOwner) || !_opcq.TryComp(targetOwner, out var targetOpc))
            return false;

        foreach (var targetCont in targetOpc.containers.Values)
        {
            for (var i = 0; i < targetCont.pendingOps.Count; i++)
            {
                var pending = targetCont.pendingOps[i];
                if (pending.Kind == OxydContainerOpKind.Insert &&
                    pending.Entity == entity &&
                    (opId == 0 || pending.OpId == opId))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
