using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Framework;

/// <summary>
/// Broadcast-safe targeted acknowledgment metadata embedded inside full component states
/// (SessionSpecific => false). Avoids server-side per-session filtering AND avoids
/// _lastStateFullRep rollback poisoning because HandleState always updates its server baseline
/// and only uses Ack to reconcile/prune client-side PendingOps.
/// </summary>
[Serializable, NetSerializable]
public struct OxydTargetedAck
{
    /// <summary>Actor entity (shooter) to whom LastAckedOpId applies (4 bytes).</summary>
    public NetEntity LastOpActor;

    /// <summary>Monotonic optimistic OpId last processed by server for LastOpActor (4 bytes).</summary>
    public uint LastAckedOpId;

    /// <summary>Bumped by server on forced resync, shot rejection, capacity clamp, or actor handover (4 bytes).</summary>
    public uint ResyncEpoch;
}