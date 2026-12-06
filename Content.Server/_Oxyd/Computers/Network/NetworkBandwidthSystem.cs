using System.Linq;
using System.Numerics;
using Content.Server.Power.Components;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared.DeviceNetwork;
using Content.Shared.DeviceNetwork.Components;
using Content.Shared.DeviceNetwork.Events;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Computers.Network;

[ByRefEvent]
public readonly record struct RouterPacketRecordedEvent(NetworkDataPacket Packet);

/// <summary>
/// Active-component network bandwidth manager and per-router time-based transfer queue.
/// Only iterates entities with <see cref="ActiveNetworkBandwidthComponent"/> or
/// <see cref="ActiveRouterTransferQueueComponent"/> during <see cref="Update"/>.
/// </summary>
public sealed partial class NetworkBandwidthSystem : EntitySystem
{
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private SharedDeviceGuidSystem _guid = default!;

    [Dependency] private EntityQuery<NetworkBandwidthComponent> _bwQuery = default!;
    [Dependency] private EntityQuery<NetworkRouterComponent> _routerQuery = default!;
    [Dependency] private EntityQuery<ActiveRouterTransferQueueComponent> _queueQuery = default!;
    [Dependency] private EntityQuery<ActiveProgramTransfersComponent> _progTransfersQuery = default!;
    [Dependency] private EntityQuery<EmbeddedComputerHostComponent> _hostQuery = default!;
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<ComputerStatsComponent> _statsQuery = default!;
    [Dependency] private EntityQuery<ApcPowerReceiverComponent> _powerQuery = default!;
    [Dependency] private EntityQuery<DebugFallbackNetworkEntityComponent> _debugFallbackQuery = default!;

    private const int DefaultRouterFallbackBps = 65536;
    private const int MaxTransfersPerRouter = 32;
    private const int MaxTransfersPerProgram = 4;
    private const int MaxTransfersPerEndpoint = 8;
    private const int MaxTransferDescriptionLength = 128;
    private const int MaxPacketSummaryLength = 512;
    private const int MaxPacketRawPayloadLength = 2048;
    private const int MaxPacketEditableEntries = 32;
    private const int MaxPacketEditableKeyLength = 64;
    private const int MaxPacketEditableValueLength = 256;
    private static readonly TimeSpan ProgressNotifyInterval = TimeSpan.FromSeconds(0.15);

    private readonly Dictionary<EntityUid, int> _senderTransferCounts = new();
    private readonly Dictionary<EntityUid, int> _receiverTransferCounts = new();

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        var curTime = _timing.CurTime;

        UpdateActiveBandwidthWindows(curTime);
        UpdateRouterTransferQueues(frameTime, curTime);
    }

    [SubscribeLocalEvent]
    private void OnBeforePacketSent(Entity<NetworkBandwidthComponent> ent, ref BeforePacketSentEvent args)
    {
        if (ent.Comp.MaxUploadBps <= 0 || ent.Comp.CurrentBytesSent >= ent.Comp.MaxUploadBps)
            args.Cancelled = true;
    }

    [SubscribeLocalEvent]
    private void OnPacketReceived(Entity<NetworkBandwidthComponent> ent, ref DeviceNetworkPacketEvent<INetworkPayload> args)
    {
        var uid = ent.Owner;
        var comp = ent.Comp;
        if (comp.MaxBps <= 0)
            return;

        var summary = args.Data.GetType().Name;
        var byteSize = Math.Max(64, summary.Length * 4 + 32);

        comp.CurrentQueuedPackets++;
        var dropped = comp.CurrentQueuedPackets > comp.BufferQueueLimit || comp.CurrentBytesReceived + byteSize > comp.MaxBps;
        if (!dropped)
            comp.CurrentBytesReceived += byteSize;

        ActivateBandwidthWindow(uid, comp);

        var localAddr = "LOCAL";
        if (TryComp<DeviceNetworkComponent>(uid, out var netComp))
        {
            var addr = netComp.Address;
            localAddr = addr.ToString();
        }

        var pkt = StorePacket(
            uid,
            args.SenderAddress.ToString(),
            localAddr,
            "DEVNET",
            summary,
            byteSize,
            isEncrypted: false,
            rawPayload: $"sender={args.SenderAddress};type={summary}",
            dropped: dropped,
            comp: comp);

        LogPacketToRouters(pkt, senderUid: args.Sender);
    }

    private void UpdateActiveBandwidthWindows(TimeSpan curTime)
    {
        var query = EntityQueryEnumerator<ActiveNetworkBandwidthComponent, NetworkBandwidthComponent>();
        while (query.MoveNext(out var uid, out _, out var comp))
        {
            if (curTime < comp.NextRateReset)
                continue;

            comp.NextRateReset = curTime + TimeSpan.FromSeconds(1);
            comp.CurrentBytesReceived = 0;
            comp.CurrentBytesSent = 0;

            var drainRate = Math.Max(10, comp.MaxBps / 1024);
            comp.CurrentQueuedPackets = Math.Max(0, comp.CurrentQueuedPackets - drainRate);
            var maxQueue = comp.BufferQueueLimit * 2;
            comp.CurrentQueuedPackets = Math.Min(comp.CurrentQueuedPackets, maxQueue);
            Dirty(uid, comp);

            if (comp.CurrentBytesReceived == 0 &&
                comp.CurrentBytesSent == 0 &&
                comp.CurrentQueuedPackets == 0)
            {
                RemCompDeferred<ActiveNetworkBandwidthComponent>(uid);
            }
        }
    }

    private void UpdateRouterTransferQueues(float frameTime, TimeSpan curTime)
    {
        _senderTransferCounts.Clear();
        _receiverTransferCounts.Clear();

        var countQuery = EntityQueryEnumerator<ActiveRouterTransferQueueComponent, NetworkRouterComponent>();
        while (countQuery.MoveNext(out var countRouterUid, out var countQueue, out _))
        {
            if (countQueue.Transfers.Count == 0 || !IsRouterHostOperational(countRouterUid))
                continue;

            foreach (var xfer in countQueue.Transfers)
            {
                _senderTransferCounts[xfer.SourceCompUid] = _senderTransferCounts.GetValueOrDefault(xfer.SourceCompUid) + 1;
                _receiverTransferCounts[xfer.TargetCompUid] = _receiverTransferCounts.GetValueOrDefault(xfer.TargetCompUid) + 1;
            }
        }

        var queueQuery = EntityQueryEnumerator<ActiveRouterTransferQueueComponent, NetworkRouterComponent>();
        while (queueQuery.MoveNext(out var routerUid, out var queue, out var router))
        {
            if (queue.Transfers.Count == 0)
            {
                RemCompDeferred<ActiveRouterTransferQueueComponent>(routerUid);
                continue;
            }

            if (!IsRouterHostOperational(routerUid))
            {
                AbortAllTransfersOnRouter((routerUid, router), queue, "Station network router went offline.");
                RemCompDeferred<ActiveRouterTransferQueueComponent>(routerUid);
                continue;
            }

            var routerCompUid = UnwrapComputerEntity(routerUid);
            var routerMaxBps = _bwQuery.TryComp(routerCompUid, out var rBw) && rBw.MaxBps > 0
                ? rBw.MaxBps
                : DefaultRouterFallbackBps;
            var activeCount = queue.Transfers.Count;
            var routerShareBps = Math.Max(1, routerMaxBps / activeCount);

            var routerDirty = false;
            for (var i = queue.Transfers.Count - 1; i >= 0; i--)
            {
                var xfer = queue.Transfers[i];
                if (!ValidateTransferEndpoints(routerUid, router, xfer, out var failReason))
                {
                    queue.Transfers.RemoveAt(i);
                    UnregisterTransferFromEndpoints(xfer);
                    routerDirty |= RemoveRouterConnectionRecord(router, xfer.ConnectionId);
                    xfer.OnAborted?.Invoke(xfer, failReason);
                    continue;
                }

                var senderConcurrency = _senderTransferCounts.GetValueOrDefault(xfer.SourceCompUid, 1);
                var receiverConcurrency = _receiverTransferCounts.GetValueOrDefault(xfer.TargetCompUid, 1);
                var pairRate = GetEffectiveTransferRateBps(
                    xfer.SourceCompUid,
                    xfer.TargetCompUid,
                    routerUid,
                    senderConcurrency,
                    receiverConcurrency,
                    xfer.RouteHops);
                var effectiveRate = Math.Min(pairRate, routerShareBps);
                if (effectiveRate <= 0)
                {
                    queue.Transfers.RemoveAt(i);
                    UnregisterTransferFromEndpoints(xfer);
                    routerDirty |= RemoveRouterConnectionRecord(router, xfer.ConnectionId);
                    xfer.OnAborted?.Invoke(xfer, "Transfer stalled: zero available bandwidth.");
                    continue;
                }

                xfer.FractionalBytes += effectiveRate * frameTime;
                var delta = (int) MathF.Floor(xfer.FractionalBytes);
                if (delta > 0)
                {
                    xfer.FractionalBytes -= delta;
                    var applied = Math.Min(delta, Math.Max(0, xfer.TotalBytes - xfer.TransferredBytes));
                    xfer.TransferredBytes += applied;

                    RecordDataTransmitted(xfer.SourceCompUid, applied, isUpload: true);
                    RecordDataTransmitted(xfer.TargetCompUid, applied, isUpload: false);
                    if (routerCompUid != xfer.SourceCompUid && routerCompUid != xfer.TargetCompUid)
                        RecordDataTransmitted(routerCompUid, applied, isUpload: false);
                }

                if (xfer.TransferredBytes >= xfer.TotalBytes)
                {
                    queue.Transfers.RemoveAt(i);
                    UnregisterTransferFromEndpoints(xfer);
                    routerDirty |= RemoveRouterConnectionRecord(router, xfer.ConnectionId);

                    if (xfer.PacketMetadata != null)
                    {
                        if (xfer.RouteHops is { Count: > 1 })
                        {
                            foreach (var hopUid in xfer.RouteHops)
                            {
                                if (_routerQuery.TryComp(hopUid, out var hopRouter))
                                    LogPacketToSpecificRouter((hopUid, hopRouter), xfer.PacketMetadata);
                            }
                        }
                        else
                        {
                            LogPacketToSpecificRouter((routerUid, router), xfer.PacketMetadata);
                        }
                    }

                    xfer.OnCompleted?.Invoke(xfer);
                }
                else if (curTime >= xfer.NextProgressUpdate)
                {
                    var pct = xfer.TotalBytes > 0 ? Math.Clamp(xfer.TransferredBytes * 100 / xfer.TotalBytes, 0, 100) : 100;
                    if (xfer.RouteHops is { Count: > 1 })
                        _router.UpdateRoutedConnectionDescription(routerUid, xfer.ConnectionId, $"{xfer.Description} ({pct}%)");
                    else
                        UpdateRouterConnectionProgress(router, xfer, pct);
                    xfer.NextProgressUpdate = curTime + ProgressNotifyInterval;
                    routerDirty = true;
                    xfer.OnProgress?.Invoke(xfer);
                }
            }

            if (routerDirty)
                Dirty(routerUid, router);

            if (queue.Transfers.Count == 0)
                RemCompDeferred<ActiveRouterTransferQueueComponent>(routerUid);
        }
    }

    public bool EnqueueRouterTransfer(Entity<NetworkRouterComponent> router, QueuedRouterTransfer transfer)
    {
        if (!Exists(router.Owner) || !IsRouterHostOperational(router.Owner))
            return false;

        if (string.IsNullOrEmpty(transfer.TransferId))
            transfer.TransferId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        if (string.IsNullOrEmpty(transfer.ConnectionId))
            transfer.ConnectionId = $"XFER-{transfer.TransferId}";

        transfer.RouterUid = router.Owner;
        transfer.SourceCompUid = UnwrapComputerEntity(transfer.SourceCompUid);
        transfer.TargetCompUid = UnwrapComputerEntity(transfer.TargetCompUid);
        transfer.TotalBytes = Math.Max(64, transfer.TotalBytes);
        transfer.TransferredBytes = 0;
        transfer.FractionalBytes = 0f;
        transfer.NextProgressUpdate = _timing.CurTime + ProgressNotifyInterval;

        RouterRoute? resolvedRoute = null;
        if (transfer.RouteHops is { Count: > 0 })
        {
            var net = _router.GetRouterNetwork(transfer.RouteHops[0]);
            resolvedRoute = new RouterRoute(net?.NetworkId ?? 0, transfer.RouteHops);
        }
        else if (_router.TryFindRoute(transfer.SourceCompUid, transfer.TargetCompUid, out var foundRoute, out _) && foundRoute != null)
        {
            resolvedRoute = foundRoute;
            transfer.RouteHops = foundRoute.Hops;
        }
        else
        {
            var singleNet = _router.GetRouterNetwork(router.Owner);
            resolvedRoute = new RouterRoute(singleNet?.NetworkId ?? 0, new[] { router.Owner });
            transfer.RouteHops = resolvedRoute.Hops;
        }

        if (!ValidateTransferEndpoints(router.Owner, router.Comp, transfer, out _))
            return false;

        transfer.Description = ComputerRateLimitSystem.Clamp(transfer.Description, MaxTransferDescriptionLength);

        var queue = EnsureComp<ActiveRouterTransferQueueComponent>(router.Owner);
        if (queue.Transfers.Count >= MaxTransfersPerRouter)
            return false;

        var progCount = 0;
        var srcCount = 0;
        var dstCount = 0;
        foreach (var existing in queue.Transfers)
        {
            if (transfer.InitiatorProgramUid is { Valid: true } initProg && existing.InitiatorProgramUid == initProg)
            {
                if (++progCount >= MaxTransfersPerProgram)
                    return false;
            }

            if (existing.SourceCompUid == transfer.SourceCompUid && ++srcCount >= MaxTransfersPerEndpoint)
                return false;

            if (existing.TargetCompUid == transfer.TargetCompUid && ++dstCount >= MaxTransfersPerEndpoint)
                return false;
        }

        queue.Transfers.Add(transfer);
        RegisterTransferOnEndpoints(transfer);

        var srcGuid = _guid.GetGuid(transfer.SourceCompUid);
        var dstGuid = _guid.GetGuid(transfer.TargetCompUid);
        var connType = transfer.IsUpload ? NetworkConnectionType.FileUpload : NetworkConnectionType.FileDownload;
        _router.RegisterRoutedConnection(
            transfer.ConnectionId,
            transfer.SourceCompUid,
            transfer.TargetCompUid,
            srcGuid,
            dstGuid,
            connType,
            $"{transfer.Description} (0%)",
            resolvedRoute,
            transfer.InitiatorProgramUid,
            connType.ToProtocolTag());
        Dirty(router);
        return true;
    }

    public bool CancelRouterTransferByConnectionId(Entity<NetworkRouterComponent> router, string connectionId, string reason = "Transfer cancelled.")
    {
        if (!_queueQuery.TryComp(router.Owner, out var queue))
            return false;

        var cancelled = false;
        for (var i = queue.Transfers.Count - 1; i >= 0; i--)
        {
            var xfer = queue.Transfers[i];
            if (!string.Equals(xfer.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase))
                continue;

            queue.Transfers.RemoveAt(i);
            UnregisterTransferFromEndpoints(xfer);
            RemoveRouterConnectionRecord(router.Comp, xfer.ConnectionId);
            xfer.OnAborted?.Invoke(xfer, reason);
            cancelled = true;
        }

        if (cancelled)
            Dirty(router);

        if (queue.Transfers.Count == 0)
            RemCompDeferred<ActiveRouterTransferQueueComponent>(router.Owner);

        return cancelled;
    }

    public int CancelTransfersForProgram(EntityUid programUid, string reason = "Transfer cancelled.")
    {
        if (!_progTransfersQuery.TryComp(programUid, out var pt) || pt.Transfers.Count == 0)
            return 0;

        var snapshot = pt.Transfers.ToList();
        var count = 0;
        foreach (var xfer in snapshot)
        {
            if (xfer.InitiatorProgramUid != programUid)
                continue;

            if (_routerQuery.TryComp(xfer.RouterUid, out var router))
            {
                if (CancelRouterTransferByConnectionId((xfer.RouterUid, router), xfer.ConnectionId, reason))
                    count++;
            }
            else
            {
                UnregisterTransferFromEndpoints(xfer);
                xfer.OnAborted?.Invoke(xfer, reason);
                count++;
            }
        }

        return count;
    }

    public int CancelTransfersForEndpoint(EntityUid endpointUid, string reason = "Endpoint disconnected.")
    {
        var compUid = UnwrapComputerEntity(endpointUid);
        if (!_progTransfersQuery.TryComp(compUid, out var pt) || pt.Transfers.Count == 0)
            return 0;

        var snapshot = pt.Transfers.ToList();
        var count = 0;
        foreach (var xfer in snapshot)
        {
            if (_routerQuery.TryComp(xfer.RouterUid, out var router))
            {
                if (CancelRouterTransferByConnectionId((xfer.RouterUid, router), xfer.ConnectionId, reason))
                    count++;
            }
            else
            {
                UnregisterTransferFromEndpoints(xfer);
                xfer.OnAborted?.Invoke(xfer, reason);
                count++;
            }
        }

        return count;
    }

    public int CancelTransfersForGuid(Entity<NetworkRouterComponent> router, string guid, string reason = "Device blacklisted on router.")
    {
        if (!_queueQuery.TryComp(router.Owner, out var queue))
            return 0;

        var clean = guid.Trim().ToUpperInvariant();
        var count = 0;
        for (var i = queue.Transfers.Count - 1; i >= 0; i--)
        {
            var xfer = queue.Transfers[i];
            var srcGuid = Exists(xfer.SourceCompUid) ? _guid.GetGuid(xfer.SourceCompUid) : string.Empty;
            var dstGuid = Exists(xfer.TargetCompUid) ? _guid.GetGuid(xfer.TargetCompUid) : string.Empty;
            if (!string.Equals(srcGuid, clean, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(dstGuid, clean, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            queue.Transfers.RemoveAt(i);
            UnregisterTransferFromEndpoints(xfer);
            RemoveRouterConnectionRecord(router.Comp, xfer.ConnectionId);
            xfer.OnAborted?.Invoke(xfer, reason);
            count++;
        }

        if (count > 0)
            Dirty(router);

        if (queue.Transfers.Count == 0)
            RemCompDeferred<ActiveRouterTransferQueueComponent>(router.Owner);

        return count;
    }

    public bool HasActiveTransferForProgram(EntityUid programUid)
    {
        return _progTransfersQuery.TryComp(programUid, out var pt) && pt.Transfers.Count > 0;
    }

    public bool HasActiveTransferForProgramPath(EntityUid programUid, string targetPath, bool isUpload)
    {
        if (!_progTransfersQuery.TryComp(programUid, out var pt))
            return false;

        foreach (var xfer in pt.Transfers)
        {
            if (xfer.InitiatorProgramUid == programUid &&
                xfer.IsUpload == isUpload &&
                string.Equals(xfer.TargetPath, targetPath, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public List<QueuedRouterTransfer> GetTransfersForProgram(EntityUid programUid)
    {
        if (!_progTransfersQuery.TryComp(programUid, out var pt) || pt.Transfers.Count == 0)
            return new List<QueuedRouterTransfer>();

        return new List<QueuedRouterTransfer>(pt.Transfers);
    }

    public bool CancelTransferForProgramByPath(EntityUid programUid, string targetPath, string reason = "Transfer cancelled.")
    {
        if (!_progTransfersQuery.TryComp(programUid, out var pt) || pt.Transfers.Count == 0)
            return false;

        var snapshot = pt.Transfers.ToList();
        var cancelled = false;
        foreach (var xfer in snapshot)
        {
            if (xfer.InitiatorProgramUid != programUid ||
                !string.Equals(xfer.TargetPath, targetPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (_routerQuery.TryComp(xfer.RouterUid, out var router))
            {
                cancelled |= CancelRouterTransferByConnectionId((xfer.RouterUid, router), xfer.ConnectionId, reason);
            }
            else
            {
                UnregisterTransferFromEndpoints(xfer);
                xfer.OnAborted?.Invoke(xfer, reason);
                cancelled = true;
            }
        }

        return cancelled;
    }

    public NetworkDataPacket StorePacket(
        EntityUid uid,
        string sourceAddr,
        string targetAddr,
        string protocol,
        string summary,
        int byteSize,
        bool isEncrypted = false,
        string rawPayload = "",
        bool dropped = false,
        NetworkBandwidthComponent? comp = null)
    {
        var pkt = new NetworkDataPacket
        {
            PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            SourceAddress = sourceAddr,
            TargetAddress = targetAddr,
            Protocol = protocol,
            PayloadSummary = summary,
            RawPayload = rawPayload,
            IsEncrypted = isEncrypted,
            ByteSize = byteSize,
            Timestamp = _timing.CurTime,
            Dropped = dropped
        };

        return StorePacket(uid, pkt, comp);
    }

    public NetworkDataPacket StorePacket(
        EntityUid uid,
        NetworkDataPacket packet,
        NetworkBandwidthComponent? comp = null)
    {
        var clone = SanitizePacketForStorage(packet.Clone());
        if (string.IsNullOrEmpty(clone.PacketId))
            clone.PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        if (clone.Timestamp == TimeSpan.Zero)
            clone.Timestamp = _timing.CurTime;

        if (!_bwQuery.Resolve(uid, ref comp, false))
            return clone;

        comp.StoredPackets.Add(clone);
        while (comp.StoredPackets.Count > comp.MaxStoredPackets)
        {
            comp.StoredPackets.RemoveAt(0);
        }

        Dirty(uid, comp);
        return clone;
    }

    private static NetworkDataPacket SanitizePacketForStorage(NetworkDataPacket pkt)
    {
        pkt.PayloadSummary = ComputerRateLimitSystem.Clamp(pkt.PayloadSummary, MaxPacketSummaryLength);
        pkt.RawPayload = ComputerRateLimitSystem.Clamp(pkt.RawPayload, MaxPacketRawPayloadLength);

        if (pkt.EditableEntries is { Count: > 0 })
        {
            var sanitized = new Dictionary<string, string>(Math.Min(pkt.EditableEntries.Count, MaxPacketEditableEntries), StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in pkt.EditableEntries)
            {
                if (sanitized.Count >= MaxPacketEditableEntries)
                    break;
                var cleanKey = ComputerRateLimitSystem.Clamp(k, MaxPacketEditableKeyLength);
                if (string.IsNullOrEmpty(cleanKey))
                    continue;
                sanitized[cleanKey] = ComputerRateLimitSystem.Clamp(v, MaxPacketEditableValueLength);
            }
            pkt.EditableEntries = sanitized;
        }

        return pkt;
    }

    public void LogPacketToRouters(NetworkDataPacket pkt, EntityUid? senderUid = null)
    {
        if (senderUid is { Valid: true } origin && Exists(origin))
        {
            var nearest = FindNearestOperationalRouter(origin);
            if (nearest != null)
            {
                LogPacketToSpecificRouter(nearest.Value, pkt);
                return;
            }
        }

        var routerQuery = EntityQueryEnumerator<NetworkRouterComponent>();
        while (routerQuery.MoveNext(out var rUid, out var netRouter))
        {
            if (!IsRouterHostOperational(rUid))
                continue;

            LogPacketToSpecificRouter((rUid, netRouter), pkt);
        }
    }

    public void LogPacketToSpecificRouter(Entity<NetworkRouterComponent> router, NetworkDataPacket pkt)
    {
        if (string.IsNullOrEmpty(pkt.PacketId))
            pkt.PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        var sanitizedPkt = SanitizePacketForStorage(pkt.Clone());
        var routerCompUid = UnwrapComputerEntity(router.Owner);
        if (_bwQuery.TryComp(router.Owner, out var rBw))
            StorePacket(router.Owner, sanitizedPkt, rBw);
        else if (_bwQuery.TryComp(routerCompUid, out var compBw))
            StorePacket(routerCompUid, sanitizedPkt, compBw);

        router.Comp.RecordedPackets.Add(sanitizedPkt);
        while (router.Comp.RecordedPackets.Count > router.Comp.MaxRecordedPackets)
        {
            router.Comp.RecordedPackets.RemoveAt(0);
        }

        Dirty(router);

        if (sanitizedPkt.IsPlayerRelevant)
        {
            var ev = new RouterPacketRecordedEvent(sanitizedPkt);
            RaiseLocalEvent(router.Owner, ref ev);
        }
    }

    public void RecordDataTransmitted(EntityUid uid, int byteCount, bool isUpload = false, NetworkBandwidthComponent? comp = null)
    {
        var compUid = UnwrapComputerEntity(uid);
        if (!_bwQuery.Resolve(compUid, ref comp, false))
            return;

        if (isUpload)
            comp.CurrentBytesSent += Math.Max(0, byteCount);
        else
            comp.CurrentBytesReceived += Math.Max(0, byteCount);

        var limit = isUpload ? comp.MaxUploadBps : comp.MaxBps;
        if (limit > 0 && (isUpload ? comp.CurrentBytesSent : comp.CurrentBytesReceived) > limit * 2)
        {
            comp.CurrentQueuedPackets++;
        }

        ActivateBandwidthWindow(compUid, comp);
        Dirty(compUid, comp);
    }

    public int GetEffectiveTransferRateBps(
        EntityUid senderUid,
        EntityUid receiverUid,
        EntityUid? explicitRouterHost = null,
        int senderConcurrency = 1,
        int receiverConcurrency = 1,
        IReadOnlyList<EntityUid>? routeHops = null)
    {
        var sComp = UnwrapComputerEntity(senderUid);
        var rComp = UnwrapComputerEntity(receiverUid);

        var up = _bwQuery.TryComp(sComp, out var sBw) && sBw.MaxUploadBps > 0
            ? Math.Max(1, sBw.MaxUploadBps / Math.Max(1, senderConcurrency))
            : 0;
        var down = _bwQuery.TryComp(rComp, out var rBw) && rBw.MaxBps > 0
            ? Math.Max(1, rBw.MaxBps / Math.Max(1, receiverConcurrency))
            : 0;

        if (up <= 0 || down <= 0)
            return 0;

        var rate = Math.Min(up, down);

        void ClampByRouter(EntityUid rHost)
        {
            var routerComp = UnwrapComputerEntity(rHost);
            if (_bwQuery.TryComp(routerComp, out var routerBw) && routerBw.MaxBps > 0)
                rate = Math.Min(rate, routerBw.MaxBps);
            else if (_bwQuery.TryComp(rHost, out var hostBw) && hostBw.MaxBps > 0)
                rate = Math.Min(rate, hostBw.MaxBps);
        }

        if (routeHops is { Count: > 0 })
        {
            for (var i = 0; i < routeHops.Count; i++)
            {
                if (routeHops[i].Valid)
                    ClampByRouter(routeHops[i]);
            }

            return rate;
        }

        EntityUid? routerHost = explicitRouterHost;
        if (routerHost == null)
        {
            var nearest = FindNearestOperationalRouter(sComp) ?? FindNearestOperationalRouter(rComp);
            routerHost = nearest?.Owner;
        }

        if (routerHost is { Valid: true } singleHost)
            ClampByRouter(singleHost);

        return rate;
    }

    public void RecordScreenSharingBandwidth(EntityUid targetUid, EntityUid? viewerTerminalUid = null, int byteCount = 2048)
    {
        var targetComp = UnwrapComputerEntity(targetUid);
        if (!_bwQuery.TryComp(targetComp, out var targetBw) || targetBw.MaxUploadBps <= 0)
            return;

        RecordDataTransmitted(targetComp, byteCount, isUpload: true, targetBw);

        if (viewerTerminalUid is { } term)
        {
            var viewerComp = UnwrapComputerEntity(term);
            if (_bwQuery.TryComp(viewerComp, out var viewerBw))
                RecordDataTransmitted(viewerComp, byteCount, isUpload: false, viewerBw);
        }
    }

    private void RegisterTransferOnEndpoints(QueuedRouterTransfer transfer)
    {
        void AddTo(EntityUid uid)
        {
            if (!Exists(uid) || TerminatingOrDeleted(uid))
                return;
            var pt = EnsureComp<ActiveProgramTransfersComponent>(uid);
            if (!pt.Transfers.Contains(transfer))
                pt.Transfers.Add(transfer);
        }

        AddTo(transfer.SourceCompUid);
        if (transfer.TargetCompUid != transfer.SourceCompUid)
            AddTo(transfer.TargetCompUid);
        if (transfer.InitiatorProgramUid is { Valid: true } progUid)
            AddTo(progUid);
    }

    private void UnregisterTransferFromEndpoints(QueuedRouterTransfer transfer)
    {
        void RemoveFrom(EntityUid uid)
        {
            if (!Exists(uid) || !_progTransfersQuery.TryComp(uid, out var pt))
                return;
            pt.Transfers.Remove(transfer);
            if (pt.Transfers.Count == 0)
                RemCompDeferred<ActiveProgramTransfersComponent>(uid);
        }

        RemoveFrom(transfer.SourceCompUid);
        RemoveFrom(transfer.TargetCompUid);
        if (transfer.InitiatorProgramUid is { Valid: true } progUid)
            RemoveFrom(progUid);

        _router.RemoveRoutedConnectionState(transfer.RouterUid, transfer.ConnectionId, transfer.SourceCompUid, transfer.TargetCompUid);
    }

    private void ActivateBandwidthWindow(EntityUid uid, NetworkBandwidthComponent comp)
    {
        if (comp.NextRateReset <= _timing.CurTime)
            comp.NextRateReset = _timing.CurTime + TimeSpan.FromSeconds(1);

        EnsureComp<ActiveNetworkBandwidthComponent>(uid);
    }

    private EntityUid UnwrapComputerEntity(EntityUid uid)
    {
        if (_hostQuery.TryComp(uid, out var host) && host.ComputerEntity is { } compUid && Exists(compUid))
            return compUid;

        return uid;
    }

    private bool IsRouterHostOperational(EntityUid routerHostOrComp)
    {
        if (!Exists(routerHostOrComp) || TerminatingOrDeleted(routerHostOrComp))
            return false;

        if (_powerQuery.TryComp(routerHostOrComp, out var apc) && !apc.Powered)
            return false;

        var routerComp = UnwrapComputerEntity(routerHostOrComp);
        if (_computerQuery.TryComp(routerComp, out var comp))
        {
            if (comp.NetworkWireCut || comp.PowerWireCut)
                return false;

            if (_statsQuery.TryComp(routerComp, out var stats) && !stats.HasNetworkCard)
                return false;
        }

        return true;
    }

    private Entity<NetworkRouterComponent>? FindNearestOperationalRouter(EntityUid origin)
    {
        return _router.FindNearestRouter(origin);
    }

    private bool ValidateTransferEndpoints(EntityUid routerUid, NetworkRouterComponent router, QueuedRouterTransfer xfer, out string reason)
    {
        if (!Exists(routerUid) || TerminatingOrDeleted(routerUid) || !IsRouterHostOperational(routerUid))
        {
            reason = "Transfer aborted: station network router is offline.";
            return false;
        }

        if (!Exists(xfer.SourceCompUid) || TerminatingOrDeleted(xfer.SourceCompUid) ||
            !Exists(xfer.TargetCompUid) || TerminatingOrDeleted(xfer.TargetCompUid))
        {
            reason = "Transfer aborted: endpoint no longer exists.";
            return false;
        }

        var srcGuid = _guid.GetGuid(xfer.SourceCompUid);
        var dstGuid = _guid.GetGuid(xfer.TargetCompUid);
        if (router.BlacklistedGuids.Contains(srcGuid) || router.BlacklistedGuids.Contains(dstGuid))
        {
            reason = "Transfer aborted: device blacklisted on station router.";
            return false;
        }

        var isDebugTransfer = xfer.AllowDebugFallback ||
                              _debugFallbackQuery.HasComp(routerUid) ||
                              _debugFallbackQuery.HasComp(xfer.SourceCompUid) ||
                              _debugFallbackQuery.HasComp(xfer.TargetCompUid);

        if (isDebugTransfer)
        {
            if (!IsEndpointActive(xfer.SourceCompUid, routerUid, router, xfer.AllowDebugFallback) ||
                !IsEndpointActive(xfer.TargetCompUid, routerUid, router, xfer.AllowDebugFallback))
            {
                reason = "Transfer aborted: endpoint lost power, network card, or router route.";
                return false;
            }
        }
        else
        {
            var srcRouter = _router.FindNearestRouter(xfer.SourceCompUid);
            var dstRouter = _router.FindNearestRouter(xfer.TargetCompUid);
            if (srcRouter == null || dstRouter == null ||
                !IsRouterHostOperational(srcRouter.Value.Owner) ||
                !IsRouterHostOperational(dstRouter.Value.Owner))
            {
                reason = "Transfer aborted: route through station network router was lost.";
                return false;
            }

            if (!IsEndpointActive(xfer.SourceCompUid, srcRouter.Value.Owner, srcRouter.Value.Comp, allowDebugFallback: false) ||
                !IsEndpointActive(xfer.TargetCompUid, dstRouter.Value.Owner, dstRouter.Value.Comp, allowDebugFallback: false))
            {
                reason = "Transfer aborted: endpoint lost power, network card, or router route.";
                return false;
            }

            if (xfer.RouteHops is { Count: > 1 })
            {
                var endpointsMatchRoute =
                    (srcRouter.Value.Owner == xfer.RouteHops[0] && dstRouter.Value.Owner == xfer.RouteHops[^1]) ||
                    (srcRouter.Value.Owner == xfer.RouteHops[^1] && dstRouter.Value.Owner == xfer.RouteHops[0]);

                if (!endpointsMatchRoute || !_router.IsRouteValid(xfer.RouteHops, srcGuid, dstGuid))
                {
                    reason = "Transfer aborted: cross-router route was broken or blocked.";
                    return false;
                }
            }
            else if (srcRouter.Value.Owner != routerUid || dstRouter.Value.Owner != routerUid)
            {
                reason = "Transfer aborted: route through station network router was lost.";
                return false;
            }
        }

        if (xfer.InitiatorProgramUid is { } progUid && (!Exists(progUid) || TerminatingOrDeleted(progUid)))
        {
            reason = "Transfer aborted: initiating program terminated.";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    private bool IsEndpointActive(EntityUid compUid, EntityUid routerUid, NetworkRouterComponent router, bool allowDebugFallback)
    {
        if (allowDebugFallback && _debugFallbackQuery.HasComp(compUid))
            return true;

        if (_computerQuery.TryComp(compUid, out var comp))
        {
            if (comp.NetworkWireCut || comp.PowerWireCut)
                return false;

            if (comp.RequirePowerToBoot && !comp.IsPowered)
                return false;
        }

        if (_statsQuery.TryComp(compUid, out var stats) && !stats.HasNetworkCard)
            return false;

        if (!_router.CanConnect((routerUid, router), compUid))
            return false;

        return true;
    }

    private void AbortAllTransfersOnRouter(Entity<NetworkRouterComponent> router, ActiveRouterTransferQueueComponent queue, string reason)
    {
        var copy = queue.Transfers.ToList();
        queue.Transfers.Clear();
        foreach (var xfer in copy)
        {
            UnregisterTransferFromEndpoints(xfer);
            RemoveRouterConnectionRecord(router.Comp, xfer.ConnectionId);
            xfer.OnAborted?.Invoke(xfer, reason);
        }
        Dirty(router);
    }

    private static bool RemoveRouterConnectionRecord(NetworkRouterComponent router, string connectionId)
    {
        return router.ActiveConnections.RemoveAll(c => c.ConnectionId == connectionId) > 0;
    }

    private static void UpdateRouterConnectionProgress(NetworkRouterComponent router, QueuedRouterTransfer xfer, int pct)
    {
        foreach (var rec in router.ActiveConnections)
        {
            if (rec.ConnectionId == xfer.ConnectionId)
            {
                rec.Description = $"{xfer.Description} ({pct}%)";
                return;
            }
        }
    }
}
