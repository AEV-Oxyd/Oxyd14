using Content.Shared._Oxyd.Framework;
using Robust.Shared.GameStates;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;

namespace Content.Shared;

[Serializable, NetSerializable]
public enum ContainerOpMode : byte
{
    /// <summary>
    /// Standard engine-predicted interaction (CommandBinds / RaisePredictiveEvent: loading/unloading ammo,
    /// mag swaps, OxydBundle insert/remove/use). Rolls back atomically with ContainerManagerComponent
    /// and HandsComponent, then replays deterministically during PredictTicks().
    /// </summary>
    Predicted = 0,

    /// <summary>
    /// Non-predictive client-initiated op (e.g., FiremodeClientsideFiredEvent bullet firing, consumption,
    /// and post-shot auto-chambering). Recorded in the per-container PendingOps journal keyed by
    /// (OpId, SourceTick) and replayed in tick order until server-acked, expired, or epoch-reset.
    /// </summary>
    Optimistic = 1,
}

public enum OxydContainerOpKind : byte
{
    Insert = 0,
    Remove = 1,
    /// <summary>Remove from container AND call QueueDel (predicted detach on client, delete on server).</summary>
    ConsumeRemove = 2,
}

public struct PendingContainerOp
{
    public uint OpId;
    public GameTick SourceTick;
    public OxydContainerOpKind Kind;
    public EntityUid Entity;
    public NetEntity NetEntity;
    public int? TargetIndex;
    public bool Reparent;
    public EntityUid ExpectedSourceOwner;
    public EntityUid ExpectedTargetOwner;
    public bool AppliedThisPass;
}

[Serializable, NetSerializable]
public sealed class PredContState : IComponentState
{
    public Dictionary<string, ContWrap> containers = new();
}

[Serializable, NetSerializable]
public struct ContWrap
{
    public int? CapacityLimit;
    public List<NetEntity> NetContained;
    public OxydTargetedAck Ack;
}

/// <summary>
/// Unified two-mode ordered predicted container component (SessionSpecific => false).
/// Broadcasts uniform full states carrying <see cref="OxydTargetedAck"/> metadata.
/// </summary>
[RegisterComponent, NetworkedComponent, UnsavedComponent]
public sealed partial class OxydPredContComponent : Component
{
    [ViewVariables]
    public Dictionary<string, OxydContainer> containers = new();
}

public sealed class OxydContainer
{
    [ViewVariables] public string key = string.Empty;
    [ViewVariables] public int? capacityLimit;

    /// <summary>Current ordered list of contained entities (live view).</summary>
    [ViewVariables] public List<EntityUid> contained = new();
    [ViewVariables] public List<NetEntity> netContained = new();

    /// <summary>Last authoritative ordered snapshot received from server (client-only).</summary>
    [ViewVariables] public List<NetEntity> serverNetContained = new();

    /// <summary>Uniform broadcast targeted-ack metadata (LastOpActor, LastAckedOpId, ResyncEpoch).</summary>
    [ViewVariables] public OxydTargetedAck ack;

    /// <summary>Client-only journal of unconfirmed Optimistic ops (always empty for Predicted-only containers).</summary>
    [ViewVariables] public List<PendingContainerOp> pendingOps = new();

    public bool CanInsert(EntityUid ent)
    {
        if (contained.Contains(ent))
            return false;
        if (capacityLimit is not null && contained.Count >= capacityLimit.Value)
            return false;
        return true;
    }

    public bool CanRemove(EntityUid ent)
        => contained.Contains(ent);

    public void InsertInternal(EntityUid ent, NetEntity netEnt, int? index = null)
    {
        if (contained.Contains(ent))
            return;

        if (index is { } idx && idx >= 0 && idx <= contained.Count)
        {
            contained.Insert(idx, ent);
            netContained.Insert(idx, netEnt);
        }
        else
        {
            contained.Add(ent);
            netContained.Add(netEnt);
        }
    }

    public void RemoveInternal(EntityUid ent, NetEntity netEnt)
    {
        var idx = contained.IndexOf(ent);
        if (idx >= 0)
        {
            contained.RemoveAt(idx);
            if (idx < netContained.Count)
                netContained.RemoveAt(idx);
        }
        else
        {
            netContained.Remove(netEnt);
        }
    }
}

public record struct PredContInserted(EntityUid uid, Entity<OxydPredContComponent> holder, OxydContainer container, bool realChange = true);
public record struct PredContRemoved(EntityUid uid, Entity<OxydPredContComponent> holder, OxydContainer container, bool realChange = true);
public record struct PredContStateReset(Entity<OxydPredContComponent> container, Dictionary<string, OxydContainer> resetted);
