using System.Linq;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Shared.GameObjects;

namespace Content.Server._Oxyd.Computers.Network;

public sealed partial class NetworkRouterSystem
{
    [SubscribeLocalEvent]
    private void OnRouterProgramStartup(Entity<RouterProgramComponent> ent, ref ProgramStartupEvent args)
    {
        UpdateRouterProgramUi(ent.Owner);
    }

    private void OnRouterProgramBuiOpened(Entity<RouterProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        EnsureComp<ActiveOpenRouterUiComponent>(ent.Owner);
        UpdateRouterProgramUi(ent.Owner);
    }

    private void OnRouterProgramBuiClosed(Entity<RouterProgramComponent> ent, ref BoundUIClosedEvent args)
    {
        if (!_ui.IsUiOpen(ent.Owner, ProgramUiKey.Key))
            RemCompDeferred<ActiveOpenRouterUiComponent>(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnRouterProgramActivated(Entity<RouterProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdateRouterProgramUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnSnifferStartup(Entity<PacketSnifferProgramComponent> ent, ref ProgramStartupEvent args)
    {
        UpdatePacketSnifferUi(ent.Owner);
    }

    private void OnSnifferBuiOpened(Entity<PacketSnifferProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        EnsureComp<ActiveOpenPacketSnifferUiComponent>(ent.Owner);
        UpdatePacketSnifferUi(ent.Owner);
    }

    private void OnSnifferBuiClosed(Entity<PacketSnifferProgramComponent> ent, ref BoundUIClosedEvent args)
    {
        if (!_ui.IsUiOpen(ent.Owner, ProgramUiKey.Key))
            RemCompDeferred<ActiveOpenPacketSnifferUiComponent>(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnSnifferActivated(Entity<PacketSnifferProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdatePacketSnifferUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnNetNavigatorStartup(Entity<NetNavigatorProgramComponent> ent, ref ProgramStartupEvent args)
    {
        RunNetNavigatorProbe(ent.Owner, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnNetNavigatorActivated(Entity<NetNavigatorProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        RunNetNavigatorProbe(ent.Owner, ent.Comp);
    }

    private void OnNetNavigatorUiMessage(Entity<NetNavigatorProgramComponent> ent, ref NetNavigatorActionMessage msg)
    {
        if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyScan))
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, msg.Actor, out var blockReason))
        {
            ent.Comp.StatusMessage = blockReason;
            _computer.SendProgramActionToast(ent.Owner, blockReason, msg.Actor);
            UpdateNetNavigatorUi(ent.Owner);
            return;
        }

        var compUid = ResolveComputerFromProgram(ent.Owner);
        switch (msg.Action)
        {
            case NetNavigatorAction.Probe:
                RunNetNavigatorProbe(ent.Owner, ent.Comp);
                _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor);
                return;

            case NetNavigatorAction.ToggleLocalDiscoverable:
                if (_computerQuery.TryComp(compUid, out var cComp))
                {
                    cComp.NetworkDiscoverable = !cComp.NetworkDiscoverable;
                    Dirty(compUid, cComp);
                    var toggleMsg = cComp.NetworkDiscoverable
                        ? "Local device discoverability enabled (visible to network probes)."
                        : "Local device discoverability disabled (hidden from network probes).";
                    ent.Comp.StatusMessage = toggleMsg;
                    _computer.SendProgramActionToast(ent.Owner, toggleMsg, msg.Actor);
                }
                RunNetNavigatorProbe(ent.Owner, ent.Comp);
                return;
        }
    }

    private void RunNetNavigatorProbe(EntityUid progUid, NetNavigatorProgramComponent comp)
    {
        var compUid = ResolveComputerFromProgram(progUid);
        var devices = QueryDiscoverableDevices(compUid, out var routerGuid, out var error);
        comp.LastDevices = devices;
        comp.LastProbeTime = _timing.CurTime;
        comp.StatusMessage = string.IsNullOrEmpty(error)
            ? $"Probed {devices.Count} discoverable device(s) on router [{routerGuid}]."
            : error;
        UpdateNetNavigatorUi(progUid);
    }

    public void UpdateNetNavigatorUi(EntityUid progUid)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        if (!TryComp<NetNavigatorProgramComponent>(progUid, out var navComp))
            return;

        var compUid = ResolveComputerFromProgram(progUid);
        var hasNic = HasActiveNetworkCard(compUid);
        var isOnline = hasNic && IsNetworkConnected(compUid);
        var router = isOnline ? FindNearestRouter(compUid) : null;
        var localGuid = EnsureDeviceGuid(compUid);
        var localDiscoverable = _computerQuery.TryComp(compUid, out var cComp) && cComp.NetworkDiscoverable;

        if (!isOnline)
        {
            navComp.LastDevices = new List<DiscoverableNetworkDeviceDto>();
            navComp.StatusMessage = !hasNic
                ? "Network offline — no active network card installed."
                : "Network offline — no operational station router reachable.";
        }

        var state = new NetNavigatorUiState(
            router != null ? EnsureDeviceGuid(router.Value.Owner) : "OFFLINE",
            localGuid,
            hasNic,
            isOnline,
            localDiscoverable,
            new List<DiscoverableNetworkDeviceDto>(navComp.LastDevices),
            navComp.StatusMessage,
            navComp.LastProbeTime);

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
            _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }

    private void OnRouterUiMessage(Entity<RouterProgramComponent> ent, ref RouterActionMessage msg)
    {
        if (TryExecuteRouterAdminAction(ent.Owner, msg.Actor, msg.Action, msg.TargetId, msg.Value, out var statusMessage))
        {
            ent.Comp.StatusMessage = statusMessage;
            UpdateRouterProgramUi(ent.Owner);
        }
        else if (!string.IsNullOrEmpty(statusMessage))
        {
            ent.Comp.StatusMessage = statusMessage;
            UpdateRouterProgramUi(ent.Owner);
        }
    }

    /// <summary>
    /// Shared router administration handler used by both the integrated Network Core OS base view
    /// and the standalone Router Admin program.
    /// </summary>
    public bool TryExecuteRouterAdminAction(
        EntityUid progUid,
        EntityUid actor,
        RouterUiAction action,
        string targetId,
        string value,
        out string statusMessage)
    {
        statusMessage = string.Empty;

        if (!_computer.CanExecuteProgramAction(progUid, actor, out var blockReason))
        {
            statusMessage = blockReason;
            _computer.SendProgramActionToast(progUid, blockReason, actor);
            return false;
        }

        var compUid = ResolveComputerFromProgram(progUid);
        var router = FindActiveRouter(compUid);
        if (router == null)
        {
            statusMessage = "ERROR: No active Network Router found.";
            _computer.SendProgramActionToast(progUid, statusMessage, actor);
            return false;
        }

        var rateKey = action == RouterUiAction.Refresh
            ? ComputerRateLimitSystem.KeyScan
            : ComputerRateLimitSystem.KeyGeneral;
        if (!_rateLimit.TryConsume(actor, rateKey))
            return false;

        var isRouterHost = _computerQuery.TryComp(compUid, out var comp) && comp.HostMachine == router.Value.Owner;
        if (action != RouterUiAction.Refresh && !isRouterHost)
        {
            statusMessage = "Access denied: Router administration must be performed directly on the Station Network Router.";
            _computer.SendProgramActionToast(progUid, statusMessage, actor);
            return false;
        }

        switch (action)
        {
            case RouterUiAction.Refresh:
                RefreshDnsDirectory(router.Value);
                RefreshRouterDevices(router.Value);
                statusMessage = "Router state synchronized.";
                break;

            case RouterUiAction.KillConnection:
                var killId = ComputerRateLimitSystem.Clamp((targetId ?? string.Empty).Trim(), 64);
                CloseConnectionById(router.Value, killId);
                statusMessage = $"Closed connection {killId}.";
                break;

            case RouterUiAction.BlacklistGuid:
                if (router.Value.Comp.BlacklistedGuids.Count >= MaxBlacklistEntries)
                {
                    statusMessage = $"Blacklist full (max {MaxBlacklistEntries} entries).";
                    break;
                }
                var blTarget = (targetId ?? string.Empty).Trim();
                if (blTarget.Length is > 0 and <= 48)
                {
                    BlacklistGuid(router.Value, blTarget);
                    statusMessage = $"Blacklisted GUID {blTarget}.";
                }
                break;

            case RouterUiAction.UnblacklistGuid:
                var unblTarget = ComputerRateLimitSystem.Clamp((targetId ?? string.Empty).Trim(), 48);
                UnblacklistGuid(router.Value, unblTarget);
                statusMessage = $"Removed GUID {unblTarget} from blacklist.";
                break;

            case RouterUiAction.SetDns:
                var dnsKey = (targetId ?? string.Empty).Trim();
                var dnsVal = (value ?? string.Empty).Trim().ToUpperInvariant();
                if (!string.IsNullOrWhiteSpace(dnsKey) && !string.IsNullOrWhiteSpace(dnsVal) &&
                    dnsKey.Length <= 48 && dnsVal.Length <= 48)
                {
                    if (!router.Value.Comp.DnsRecords.ContainsKey(dnsKey) && router.Value.Comp.DnsRecords.Count >= MaxDnsEntries)
                    {
                        statusMessage = $"DNS table full (max {MaxDnsEntries} entries).";
                        break;
                    }
                    if (HasDnsMappingConflictInNetwork(router.Value, dnsKey, dnsVal, out var conflictGuid))
                    {
                        statusMessage = $"DNS entry '{dnsKey}' is already mapped to [{conflictGuid}] on this network.";
                        break;
                    }
                    router.Value.Comp.RemovedDnsKeys.Remove(dnsKey.ToLowerInvariant());
                    SetDnsRecordCaseInsensitive(router.Value.Comp.DnsRecords, dnsKey, dnsVal);
                    if (TryFindDeviceByGuid(dnsVal, out var dnsTargetUid))
                    {
                        var netDev = EnsureComp<OxydNetworkDeviceComponent>(dnsTargetUid);
                        if (!netDev.GroupingTags.Any(t => t.Equals(dnsKey, StringComparison.OrdinalIgnoreCase)))
                        {
                            netDev.GroupingTags.Add(dnsKey);
                            Dirty(dnsTargetUid, netDev);
                            UpdateDeviceGroupingTags(dnsTargetUid);
                        }
                    }
                    Dirty(router.Value);
                    SyncSharedDnsAcrossNetwork(router.Value, GetRouterNetwork(router.Value.Owner));
                    RefreshAllRouterProgramUis(router.Value.Owner);
                    statusMessage = $"DNS set: {dnsKey} -> {dnsVal}";
                }
                break;

            case RouterUiAction.RemoveDns:
                var rmDnsKey = ComputerRateLimitSystem.Clamp((targetId ?? string.Empty).Trim(), 48);
                string? matchedKey = null;
                string? removedTargetGuid = null;
                if (router.Value.Comp.DnsRecords.TryGetValue(rmDnsKey, out removedTargetGuid))
                {
                    matchedKey = rmDnsKey;
                }
                else
                {
                    foreach (var (existingKey, existingGuid) in router.Value.Comp.DnsRecords)
                    {
                        if (existingKey.Equals(rmDnsKey, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedKey = existingKey;
                            removedTargetGuid = existingGuid;
                            break;
                        }
                    }
                }

                if (matchedKey != null && router.Value.Comp.DnsRecords.Remove(matchedKey))
                {
                    router.Value.Comp.RemovedDnsKeys.Add(matchedKey.ToLowerInvariant());
                    if (!string.IsNullOrEmpty(removedTargetGuid) &&
                        TryFindDeviceByGuid(removedTargetGuid, out var rmTargetUid) &&
                        _netDeviceQuery.TryComp(rmTargetUid, out var rmNetDev))
                    {
                        if (rmNetDev.GroupingTags.RemoveAll(t => t.Equals(matchedKey, StringComparison.OrdinalIgnoreCase)) > 0)
                        {
                            Dirty(rmTargetUid, rmNetDev);
                            UpdateDeviceGroupingTags(rmTargetUid);
                        }
                    }
                    Dirty(router.Value);
                    SyncSharedDnsAcrossNetwork(router.Value, GetRouterNetwork(router.Value.Owner));
                    RefreshAllRouterProgramUis(router.Value.Owner);
                    statusMessage = $"DNS entry '{matchedKey}' removed.";
                }
                else
                {
                    statusMessage = $"DNS entry '{rmDnsKey}' not found.";
                }
                break;

            case RouterUiAction.ClearPackets:
                router.Value.Comp.RecordedPackets.Clear();
                Dirty(router.Value);
                statusMessage = "Cleared router packet buffer.";
                break;

            case RouterUiAction.SetNetworkConfig:
                if (!TrySetNetworkConfig(router.Value, targetId ?? string.Empty, value ?? string.Empty, out statusMessage))
                {
                    _computer.SendProgramActionToast(progUid, statusMessage, actor, ComputerToastSeverity.Error);
                    RefreshAllRouterProgramUis(router.Value.Owner);
                    return false;
                }
                break;

            case RouterUiAction.SetPeerPassword:
                var peerId = ComputerRateLimitSystem.Clamp((targetId ?? string.Empty).Trim(), 48);
                var peerPw = ComputerRateLimitSystem.Clamp((value ?? string.Empty).Trim(), 64);
                if (!string.IsNullOrWhiteSpace(peerId))
                {
                    router.Value.Comp.KnownNetworkPasswords[peerId] = peerPw;
                    Dirty(router.Value);
                    MarkRouterTopologyDirty(router.Value.Owner, validateActiveRoutes: true);
                    statusMessage = $"Saved peer password for network '{peerId}'.";
                }
                break;

            case RouterUiAction.RemovePeerPassword:
                var rmPeerId = ComputerRateLimitSystem.Clamp((targetId ?? string.Empty).Trim(), 48);
                if (RemoveCaseInsensitiveKey(router.Value.Comp.KnownNetworkPasswords, rmPeerId, out var removedPeer))
                {
                    Dirty(router.Value);
                    MarkRouterTopologyDirty(router.Value.Owner, validateActiveRoutes: true);
                    statusMessage = $"Removed peer password for '{removedPeer}'.";
                }
                else
                {
                    statusMessage = $"Peer network '{rmPeerId}' not found.";
                }
                break;
        }

        if (action != RouterUiAction.Refresh && !string.IsNullOrEmpty(statusMessage))
            _computer.SendProgramActionToast(progUid, statusMessage, actor);

        RefreshAllRouterProgramUis(router.Value.Owner);
        return true;
    }

    private void OnSnifferUiMessage(Entity<PacketSnifferProgramComponent> ent, ref PacketSnifferActionMessage msg)
    {
        var snifferRateKey = msg.Action switch
        {
            PacketSnifferAction.EmitPacket or PacketSnifferAction.ModifyAndTransmitPacket => ComputerRateLimitSystem.KeyNetworkTransfer,
            PacketSnifferAction.SaveLogsToFile => ComputerRateLimitSystem.KeyEntityAction,
            _ => ComputerRateLimitSystem.KeyGeneral
        };
        if (!_rateLimit.TryConsume(msg.Actor, snifferRateKey))
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, msg.Actor, out var blockReason))
        {
            ent.Comp.StatusMessage = blockReason;
            UpdatePacketSnifferUi(ent.Owner);
            return;
        }

        var compUid = ResolveComputerFromProgram(ent.Owner);
        switch (msg.Action)
        {
            case PacketSnifferAction.Refresh:
                ent.Comp.StatusMessage = "Packet capture refreshed.";
                break;

            case PacketSnifferAction.ClearLogs:
                if (_bwQuery.TryComp(compUid, out var localBw))
                {
                    localBw.StoredPackets.Clear();
                    Dirty(compUid, localBw);
                }
                if (TryGetLocalRouter(compUid, out var localRouter))
                {
                    localRouter.Comp.RecordedPackets.Clear();
                    Dirty(localRouter);
                    if (localRouter.Owner != compUid && _bwQuery.TryComp(localRouter.Owner, out var routerBw))
                    {
                        routerBw.StoredPackets.Clear();
                        Dirty(localRouter.Owner, routerBw);
                    }
                }
                ent.Comp.StatusMessage = "Local packet capture buffer cleared.";
                break;

            case PacketSnifferAction.SaveLogsToFile:
                if (_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs))
                {
                    var packets = GetSnifferCapturedPackets(compUid, HasActiveNetworkCard(compUid));
                    var lines = new List<string> { "=== PACKET CAPTURE DUMP ===" };
                    foreach (var p in packets)
                        lines.Add(GetPacketReadableSummary(p));

                    var dumpFile = new TextVirtualFile
                    {
                        Name = "capture",
                        Extension = "txt",
                        Directory = "/logs/",
                        TextContent = string.Join("\n", lines)
                    };
                    _fileSystem.TryWriteFile(driveUid.Value, dumpFile, fs);
                    ent.Comp.StatusMessage = "Capture saved to /logs/capture.txt.";
                }
                else
                {
                    ent.Comp.StatusMessage = "Cannot save capture: no hard drive installed.";
                }
                break;

            case PacketSnifferAction.EmitPacket:
                HandleEmitPacketToSink(ent.Owner, compUid, ent.Comp, msg);
                break;

            case PacketSnifferAction.ModifyAndTransmitPacket:
                HandleModifyAndTransmitPacket(ent.Owner, compUid, ent.Comp, msg);
                break;

            case PacketSnifferAction.SelectTargetDevice:
                HandleSnifferSelectTarget(compUid, ent.Comp, msg.TargetGuid);
                break;
        }

        UpdatePacketSnifferUi(ent.Owner);
    }

    public bool IsProgramAffectedByRouter(EntityUid progUid, EntityUid routerUid)
    {
        var compUid = ResolveComputerFromProgram(progUid);
        if (!Exists(compUid))
            return false;

        if (_computerQuery.TryComp(compUid, out var comp) && comp.HostMachine == routerUid)
            return true;

        var progRouter = FindActiveRouter(compUid);
        if (progRouter == null)
            return !IsRouterOperational(routerUid);

        if (progRouter.Value.Owner == routerUid)
            return true;

        var targetNet = GetRouterNetwork(routerUid);
        var progNet = GetRouterNetwork(progRouter.Value.Owner);
        return targetNet == null || (progNet != null && progNet.NetworkId == targetNet.NetworkId);
    }

    public void RefreshAllRouterProgramUis(EntityUid? routerUid = null)
    {
        var q = EntityQueryEnumerator<ActiveOpenRouterUiComponent, RouterProgramComponent>();
        while (q.MoveNext(out var uid, out _, out _))
        {
            if (!_ui.IsUiOpen(uid, ProgramUiKey.Key))
            {
                RemCompDeferred<ActiveOpenRouterUiComponent>(uid);
                continue;
            }

            if (routerUid is { Valid: true } rUid && !IsProgramAffectedByRouter(uid, rUid))
                continue;

            UpdateRouterProgramUi(uid);
        }

        _networkCoreOs.RefreshAllCoreUis(routerUid);
    }

    private bool TryGetLocalRouter(EntityUid compUid, out Entity<NetworkRouterComponent> localRouter)
    {
        if (_routerQuery.TryComp(compUid, out var directRouter))
        {
            localRouter = (compUid, directRouter);
            return true;
        }

        if (_computerQuery.TryComp(compUid, out var comp) &&
            comp.HostMachine is { Valid: true } hostUid &&
            _routerQuery.TryComp(hostUid, out var hostRouter))
        {
            localRouter = (hostUid, hostRouter);
            return true;
        }

        localRouter = default;
        return false;
    }

    private List<NetworkDataPacket> GetSnifferCapturedPackets(EntityUid compUid, bool hasNic)
    {
        var packets = new List<NetworkDataPacket>();

        if (TryGetLocalRouter(compUid, out var localRouter))
        {
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pkt in localRouter.Comp.RecordedPackets)
            {
                packets.Add(pkt);
                if (!string.IsNullOrEmpty(pkt.PacketId))
                    seenIds.Add(pkt.PacketId);
            }

            if (_bwQuery.TryComp(compUid, out var routerCompBw))
            {
                foreach (var pkt in routerCompBw.StoredPackets)
                {
                    if (string.IsNullOrEmpty(pkt.PacketId) || seenIds.Add(pkt.PacketId))
                        packets.Add(pkt);
                }
            }

            return packets;
        }

        if (!hasNic)
            return packets;

        if (_bwQuery.TryComp(compUid, out var localBw))
            packets.AddRange(localBw.StoredPackets);

        return packets;
    }

    public void RefreshPacketSniffersForComputer(EntityUid compUid)
    {
        var resolvedComp = UnwrapComputerEntity(compUid);
        if (!_computerQuery.TryComp(resolvedComp, out var comp))
            return;

        foreach (var progUid in comp.RunningPrograms)
        {
            if (!_activeSnifferUiQuery.HasComp(progUid))
                continue;

            if (!_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            {
                RemCompDeferred<ActiveOpenPacketSnifferUiComponent>(progUid);
                continue;
            }

            UpdatePacketSnifferUi(progUid);
        }
    }

    public void RefreshAllPacketSniffers(EntityUid? routerUid = null)
    {
        if (routerUid is { Valid: true } rUid)
        {
            RefreshPacketSniffersForComputer(rUid);
            return;
        }

        var q = EntityQueryEnumerator<ActiveOpenPacketSnifferUiComponent, PacketSnifferProgramComponent>();
        while (q.MoveNext(out var uid, out _, out _))
        {
            if (!_ui.IsUiOpen(uid, ProgramUiKey.Key))
            {
                RemCompDeferred<ActiveOpenPacketSnifferUiComponent>(uid);
                continue;
            }

            UpdatePacketSnifferUi(uid);
        }
    }

    public RouterUiState BuildRouterUiState(EntityUid compUid, string statusMessage)
    {
        if (_computer.IsHostLocked(compUid))
        {
            return new RouterUiState(
                "LOCKED",
                false,
                0,
                0,
                new List<RouterConnectedDeviceDto>(),
                new List<ActiveNetworkConnectionRecord>(),
                new List<NetworkDataPacket>(),
                new List<string>(),
                new Dictionary<string, string>(),
                "LOCKED — Swipe authorized ID card to unlock.",
                isLocked: true);
        }

        var router = FindActiveRouter(compUid);
        var bw = router != null ? CompOrNull<NetworkBandwidthComponent>(UnwrapComputerEntity(router.Value.Owner)) : null;

        var devices = new List<RouterConnectedDeviceDto>();
        if (router != null)
        {
            RefreshRouterDevices(router.Value);
            foreach (var guid in router.Value.Comp.ConnectedDevices)
            {
                if (!TryFindDeviceByGuid(guid, out var dUid))
                    continue;

                var dStats = CompOrNull<ComputerStatsComponent>(dUid);
                devices.Add(new RouterConnectedDeviceDto(
                    MetaData(dUid).EntityName,
                    guid,
                    dStats?.NetworkBandwidthBps ?? 0,
                    dStats?.NetworkUploadBandwidthBps ?? 0,
                    HasActiveNetworkCard(dUid),
                    router.Value.Comp.BlacklistedGuids.Contains(guid)));
            }
        }

        return new RouterUiState(
            router != null ? EnsureDeviceGuid(router.Value.Owner) : "NO-ROUTER",
            router != null && IsRouterOperational(router.Value.Owner),
            bw?.MaxBps ?? 0,
            bw?.MaxUploadBps ?? 0,
            devices,
            router != null ? new List<ActiveNetworkConnectionRecord>(router.Value.Comp.ActiveConnections) : new(),
            router != null ? new List<NetworkDataPacket>(router.Value.Comp.RecordedPackets) : new(),
            router?.Comp.BlacklistedGuids.ToList() ?? new(),
            router != null ? new Dictionary<string, string>(router.Value.Comp.DnsRecords) : new(),
            statusMessage,
            isLocked: false,
            networkId: router?.Comp.NetworkId ?? string.Empty,
            networkPassword: router?.Comp.NetworkPassword ?? string.Empty,
            knownNetworkPasswords: router != null
                ? new Dictionary<string, string>(router.Value.Comp.KnownNetworkPasswords)
                : new Dictionary<string, string>());
    }

    /// <summary>
    /// Returns true if any other router currently broadcasts the given non-empty SSID (case-insensitive).
    /// </summary>
    public bool IsSsidInUse(string ssid, EntityUid? excludeRouter = null)
    {
        if (string.IsNullOrWhiteSpace(ssid))
            return false;

        if (!TryGetRegistry(out var reg))
            return false;

        var trimmed = ssid.Trim();
        if (!reg!.RoutersBySsid.TryGetValue(trimmed, out var ownerUid))
            return false;

        if (!Exists(ownerUid) || TerminatingOrDeleted(ownerUid))
        {
            UnregisterRouterSsid(reg, ownerUid);
            return false;
        }

        return excludeRouter != ownerUid;
    }

    /// <summary>
    /// Updates a router's SSID and password while enforcing global SSID uniqueness across all routers.
    /// </summary>
    public bool TrySetNetworkConfig(
        Entity<NetworkRouterComponent> router,
        string networkId,
        string networkPassword,
        out string statusMessage)
    {
        var newNetId = ComputerRateLimitSystem.Clamp(networkId.Trim(), 48);
        var newNetPw = ComputerRateLimitSystem.Clamp(networkPassword.Trim(), 64);

        if (!string.IsNullOrEmpty(newNetId) && IsSsidInUse(newNetId, router.Owner))
        {
            statusMessage = $"ERROR: SSID '{newNetId}' is already in use by another router.";
            return false;
        }

        router.Comp.NetworkId = newNetId;
        router.Comp.NetworkPassword = newNetPw;
        RegisterRouterSsid(router.Owner, newNetId);
        Dirty(router);
        MarkRouterTopologyDirty(router.Owner, validateActiveRoutes: true);
        RefreshRouterDevices(router);
        statusMessage = string.IsNullOrEmpty(newNetId)
            ? "Router set to open/default network."
            : string.IsNullOrEmpty(newNetPw)
                ? $"Router Network ID set to '{newNetId}' (Open)."
                : $"Router Network ID set to '{newNetId}' (Password-protected).";
        return true;
    }

    private static bool CanRoutersAutoLink(NetworkRouterComponent a, NetworkRouterComponent b)
    {
        return RouterKnowsOtherPassword(a, b) && RouterKnowsOtherPassword(b, a);
    }

    private static bool RouterKnowsOtherPassword(NetworkRouterComponent local, NetworkRouterComponent remote)
    {
        if (string.IsNullOrEmpty(remote.NetworkPassword))
            return true;

        if (string.IsNullOrEmpty(remote.NetworkId))
            return false;

        if (string.Equals(local.NetworkId, remote.NetworkId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(local.NetworkPassword, remote.NetworkPassword, StringComparison.Ordinal))
        {
            return true;
        }

        return TryGetCaseInsensitiveValue(local.KnownNetworkPasswords, remote.NetworkId, out var knownPw) &&
               string.Equals(knownPw, remote.NetworkPassword, StringComparison.Ordinal);
    }

    private static bool TryGetCaseInsensitiveValue(Dictionary<string, string> dict, string key, out string value)
    {
        if (dict.TryGetValue(key, out value!))
            return true;

        foreach (var (k, v) in dict)
        {
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
            {
                value = v;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static bool RemoveCaseInsensitiveKey(Dictionary<string, string> dict, string key, out string removedKey)
    {
        if (dict.Remove(key))
        {
            removedKey = key;
            return true;
        }

        foreach (var k in dict.Keys)
        {
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
            {
                dict.Remove(k);
                removedKey = k;
                return true;
            }
        }

        removedKey = string.Empty;
        return false;
    }

    public void UpdateRouterProgramUi(EntityUid progUid)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        if (!TryComp<RouterProgramComponent>(progUid, out var rProg))
            return;

        var compUid = ResolveComputerFromProgram(progUid);
        var state = BuildRouterUiState(compUid, rProg.StatusMessage);

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
            _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }

    public void UpdatePacketSnifferUi(EntityUid progUid)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        if (!TryComp<PacketSnifferProgramComponent>(progUid, out var sProg))
            return;

        var compUid = ResolveComputerFromProgram(progUid);
        var hasNic = HasActiveNetworkCard(compUid);
        var router = hasNic ? FindNearestRouter(compUid) : null;
        var packets = GetSnifferCapturedPackets(compUid, hasNic);

        var localGuid = EnsureDeviceGuid(compUid);
        var sinkTargets = CollectTargetDeviceSinkPorts(
            compUid,
            localGuid,
            sProg.SelectedTargetGuid,
            hasNic,
            router,
            out var resolvedTargetGuid,
            out var resolvedTargetName);

        var statusMsg = sProg.StatusMessage;

        var state = new PacketSnifferUiState(
            router != null ? EnsureDeviceGuid(router.Value.Owner) : localGuid,
            localGuid,
            hasNic,
            packets,
            sinkTargets,
            statusMsg,
            resolvedTargetGuid,
            resolvedTargetName);

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
            _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }

    private List<SnifferSinkTargetDto> CollectTargetDeviceSinkPorts(
        EntityUid localCompUid,
        string localGuid,
        string selectedTargetGuid,
        bool hasNic,
        Entity<NetworkRouterComponent>? router,
        out string resolvedTargetGuid,
        out string resolvedTargetName)
    {
        var list = new List<SnifferSinkTargetDto>();
        resolvedTargetGuid = string.Empty;
        resolvedTargetName = string.Empty;

        if (string.IsNullOrWhiteSpace(selectedTargetGuid))
            return list;

        var cleanGuid = selectedTargetGuid.Trim().ToUpperInvariant();
        EntityUid targetCompUid;
        bool isLocal;

        if (cleanGuid.Equals(localGuid, StringComparison.OrdinalIgnoreCase))
        {
            targetCompUid = localCompUid;
            isLocal = true;
        }
        else
        {
            if (!hasNic || router == null || !TryFindDeviceByGuid(cleanGuid, out targetCompUid))
                return list;

            if (targetCompUid != localCompUid && !AreEndpointsConnected(localCompUid, targetCompUid, out _, out _))
                return list;

            isLocal = targetCompUid == localCompUid;
        }

        resolvedTargetGuid = EnsureDeviceGuid(targetCompUid);
        resolvedTargetName = _computerQuery.TryComp(targetCompUid, out var comp) &&
                             comp.HostMachine is { Valid: true } hm && Exists(hm)
            ? MetaData(hm).EntityName
            : MetaData(targetCompUid).EntityName;

        foreach (var port in _computer.GetMirroredPorts(targetCompUid))
        {
            if (port.IsSource)
                continue;

            list.Add(new SnifferSinkTargetDto(
                resolvedTargetGuid,
                resolvedTargetName,
                port.PortId,
                port.PortName,
                isLocal,
                port.IsHostPort));
        }

        return list;
    }

    public static string GetPacketReadableSummary(NetworkDataPacket pkt)
    {
        var timeStr = pkt.Timestamp.ToString(@"mm\:ss");
        var flag = pkt.Dropped ? " [DROPPED]" : pkt.IsEncrypted ? " [ENC]" : "";
        return $"[{timeStr}] {pkt.SourceAddress} -> {pkt.TargetAddress} [{pkt.Protocol}] {pkt.ByteSize}B{flag}: {pkt.PayloadSummary}";
    }
}
