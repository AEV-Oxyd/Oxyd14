using System.Linq;
using Content.Server._Oxyd.Computers.Network;
using Content.Server.MassMedia.Systems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared.CrewManifest;
using Content.Shared.CriminalRecords;
using Content.Shared.CriminalRecords.Systems;
using Content.Shared.MassMedia.Systems;
using Content.Shared.Security;
using Content.Shared.StationRecords;

namespace Content.Server._Oxyd.Computers.Programs;

public sealed partial class StationAppsSystem
{
    // =========================================================================
    // CREW MANIFEST (Network download from Server/Router local copy -> /records/crew_manifest.db)
    // =========================================================================

    [SubscribeLocalEvent]
    private void OnCrewManifestStartup(Entity<CrewManifestProgramComponent> ent, ref ProgramStartupEvent args)
    {
        SyncAndSendCrewManifest(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnCrewManifestActivated(Entity<CrewManifestProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        SyncAndSendCrewManifest(ent.Owner, args.ComputerUid, ent.Comp);
    }

    private void OnCrewManifestBuiOpened(Entity<CrewManifestProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
            SyncAndSendCrewManifest(ent.Owner, compUid, ent.Comp);
    }

    private void OnCrewManifestBuiClosed(Entity<CrewManifestProgramComponent> ent, ref BoundUIClosedEvent args)
    {
        if (!_ui.IsUiOpen(ent.Owner, ProgramUiKey.Key) &&
            _programQuery.TryComp(ent.Owner, out var prog) &&
            prog.Computer is { } compUid)
        {
            _router.CloseRecordSubscriptionsForProgram(compUid, ent.Owner);
        }
    }

    [SubscribeLocalEvent]
    private void OnCrewManifestDeactivated(Entity<CrewManifestProgramComponent> ent, ref ProgramDeactivatedEvent args)
    {
        _router.CloseRecordSubscriptionsForProgram(args.ComputerUid, ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnCrewManifestTerminated(Entity<CrewManifestProgramComponent> ent, ref ProgramTerminatedEvent args)
    {
        _bandwidth.CancelTransfersForProgram(ent.Owner);
        _router.CloseRecordSubscriptionsForProgram(args.ComputerUid, ent.Owner);
    }

    public void RefreshOpenCrewManifests(EntityUid serverCompUid, EntityUid? excludeProgramUid = null)
    {
        void RefreshProgram(EntityUid progUid, EntityUid compUid, CrewManifestProgramComponent comp)
        {
            if (progUid == excludeProgramUid)
                return;

            var activeTransfers = _bandwidth.GetTransfersForProgram(progUid);
            if (activeTransfers.Count > 0)
            {
                if (activeTransfers.Any(t => t.IsUpload))
                    return;
                _bandwidth.CancelTransfersForProgram(progUid, "Refreshing crew manifest.");
            }

            SyncAndSendCrewManifest(progUid, compUid, comp);
        }

        _computer.ForEachRunningProgramOnHost<CrewManifestProgramComponent>(serverCompUid, RefreshProgram);
        _router.ForEachRecordSubscriber(serverCompUid, (progUid, compUid) =>
        {
            if (TryComp<CrewManifestProgramComponent>(progUid, out var comp))
                RefreshProgram(progUid, compUid, comp);
        });
    }

    private void OnCrewManifestRefresh(Entity<CrewManifestProgramComponent> ent, ref CrewManifestRefreshMessage args)
    {
        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _, checkHostLock: false))
            return;
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
        {
            _bandwidth.CancelTransfersForProgram(ent.Owner);
            SyncAndSendCrewManifest(ent.Owner, compUid, ent.Comp);
        }
    }

    private void SyncAndSendCrewManifest(EntityUid progUid, EntityUid compUid, CrewManifestProgramComponent comp)
    {
        if (_bandwidth.GetTransfersForProgram(progUid).Count > 0)
        {
            SendCrewManifestFromLocalCache(progUid, compUid, true, "Syncing manifest...");
            return;
        }

        var online = false;
        var statusMsg = string.Empty;

        var station = _station.GetOwningStation(compUid) ?? _station.GetStationsSet().FirstOrDefault();
        if (_dataServer.IsLocalServiceProvider(compUid, ServerProtocol.ManifestService) &&
            _dataServer.TryGetLocalRecordCopyFromHost(
                compUid,
                ServerProtocol.ManifestService,
                CrewManifestProgramComponent.CacheFilePath,
                station,
                out var localSrvUid,
                out _,
                out _))
        {
            var localName = _dataServer.GetServerDisplayName(localSrvUid);
            SendCrewManifestFromLocalCache(progUid, compUid, true, $"Synced from local {localName}.");
            return;
        }

        if (_router.HasActiveNetworkCard(compUid) &&
            _router.IsNetworkConnected(compUid))
        {
            var router = _router.FindNearestRouter(compUid);
            var netErr = string.Empty;
            if (router != null &&
                _dataServer.TryGetLocalRecordCopyFromHost(
                    compUid,
                    ServerProtocol.ManifestService,
                    CrewManifestProgramComponent.CacheFilePath,
                    station,
                    out var srvCompUid,
                    out var serverCopy,
                    out netErr))
            {
                _router.EnsureRecordSubscription(compUid, srvCompUid, progUid, "Crew Manifest Subscription");
                var editableEntries = new Dictionary<string, string>();
                var parameters = new Dictionary<string, string>();
                if (serverCopy.Data.TryGetValue("__station", out var stName))
                    parameters["__station"] = stName;

                foreach (var (k, v) in serverCopy.Data)
                {
                    if (!RecordsDbCodec.IsRecordRowKey(k, "row_") || RecordsDbCodec.IsWaitingSlotValue(v))
                        continue;
                    var cols = v.Split('\t');
                    if (cols.Length < 2)
                        continue;

                    var charName = cols[0];
                    var jobTitle = cols[1];
                    var jobProto = cols.Length > 2 ? cols[2] : string.Empty;
                    var jobIcon = cols.Length > 3 ? cols[3] : "JobIconUnknown";
                    editableEntries[charName] = jobTitle;
                    parameters[$"meta:{charName}"] = $"{jobProto}\t{jobIcon}";
                }

                var size = serverCopy.CalculateRealSize(_proto);
                var serverName = _dataServer.GetServerDisplayName(srvCompUid);
                var pkt = new NetworkDataPacket
                {
                    PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
                    SourceAddress = _router.EnsureDeviceGuid(srvCompUid),
                    TargetAddress = _router.EnsureDeviceGuid(compUid),
                    Protocol = "TCP/MANIFEST",
                    PayloadSummary = $"Crew Manifest ({editableEntries.Count} crew) [{serverName}]",
                    RawPayload = string.Join("; ", editableEntries.Select(kv => $"{kv.Key}={kv.Value}")),
                    IsPlayerRelevant = true,
                    IsEditable = true,
                    FilePath = CrewManifestProgramComponent.CacheFilePath,
                    EditableEntries = editableEntries,
                    Parameters = parameters,
                    ByteSize = size,
                    Timestamp = _timing.CurTime
                };

                var transfer = new QueuedRouterTransfer
                {
                    Protocol = pkt.Protocol,
                    TargetPath = CrewManifestProgramComponent.CacheFilePath,
                    Description = "Sync Crew Manifest",
                    IsUpload = false,
                    SourceCompUid = srvCompUid,
                    TargetCompUid = compUid,
                    InitiatorProgramUid = progUid,
                    TotalBytes = Math.Max(64, size),
                    PayloadFile = serverCopy,
                    PacketMetadata = pkt,
                    OnCompleted = _ =>
                    {
                        if (!Exists(progUid))
                            return;
                        if (_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs))
                        {
                            var localFile = (DatabaseVirtualFile) serverCopy.Clone();
                            localFile.RemoveEntry("__tampered");
                            localFile.RemoveEntry("__source_hash");
                            localFile.Size = size;
                            _fileSystem.TryWriteFile(driveUid.Value, localFile, fs);
                        }
                        SendCrewManifestFromLocalCache(progUid, compUid, true, $"Synced from {serverName}.");
                    },
                    OnAborted = (_, reason) =>
                    {
                        if (!Exists(progUid))
                            return;
                        SendCrewManifestFromLocalCache(progUid, compUid, false, $"Sync failed ({reason}) — showing local cache.");
                    }
                };

                if (_bandwidth.EnqueueRouterTransfer(router.Value, transfer))
                {
                    online = true;
                    statusMsg = $"Syncing manifest from {serverName}...";
                }
                else
                {
                    statusMsg = "Network route rejected — showing local cache.";
                }
            }
            else
            {
                statusMsg = $"{(router == null ? "No router" : string.IsNullOrWhiteSpace(netErr) ? "Manifest server unavailable" : netErr)} — showing local cache.";
            }
        }
        else
        {
            statusMsg = "Offline — showing local cache.";
        }

        SendCrewManifestFromLocalCache(progUid, compUid, online, statusMsg);
    }

    public void SendCrewManifestFromLocalCache(EntityUid progUid, EntityUid compUid, bool online, string statusMsg)
    {
        _fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs);

        var stationName = "Unknown Station";
        var loadedEntries = new List<CrewManifestEntry>();
        TimeSpan? fileTimestamp = null;

        if (driveUid != null && fs != null &&
            _fileSystem.TryGetFile<DatabaseVirtualFile>(driveUid.Value, CrewManifestProgramComponent.CacheFilePath, out var db, fs))
        {
            fileTimestamp = db.LastModified;
            if (db.Data.TryGetValue("__station", out var sName) && !string.IsNullOrWhiteSpace(sName))
                stationName = sName;

            foreach (var (k, v) in db.Data.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (!RecordsDbCodec.IsRecordRowKey(k, "row_") || RecordsDbCodec.IsWaitingSlotValue(v))
                    continue;
                var cols = v.Split('\t');
                if (cols.Length >= 4)
                    loadedEntries.Add(new CrewManifestEntry(cols[0], cols[1], cols[3], cols[2]));
                else if (cols.Length >= 2)
                    loadedEntries.Add(new CrewManifestEntry(cols[0], cols[1], "JobIconUnknown", string.Empty));
            }
        }

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
        {
            _ui.SetUiState(progUid, ProgramUiKey.Key, new CrewManifestUiState(
                stationName,
                loadedEntries.Count > 0 ? new CrewManifestEntries { Entries = loadedEntries.ToArray() } : null,
                online,
                statusMsg,
                fileTimestamp));
        }
    }

    // =========================================================================
    // WANTED LIST (Network download from Server/Router local copy -> /records/wanted_list.db)
    // =========================================================================

    [SubscribeLocalEvent]
    private void OnWantedStartup(Entity<WantedListProgramComponent> ent, ref ProgramStartupEvent args)
    {
        SyncWantedList(ent.Owner, args.ComputerUid);
    }

    [SubscribeLocalEvent]
    private void OnWantedActivated(Entity<WantedListProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        SyncWantedList(ent.Owner, args.ComputerUid);
    }

    private void OnWantedBuiOpened(Entity<WantedListProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
            SyncWantedList(ent.Owner, compUid);
    }

    private void OnWantedBuiClosed(Entity<WantedListProgramComponent> ent, ref BoundUIClosedEvent args)
    {
        if (!_ui.IsUiOpen(ent.Owner, ProgramUiKey.Key) &&
            _programQuery.TryComp(ent.Owner, out var prog) &&
            prog.Computer is { } compUid)
        {
            _router.CloseRecordSubscriptionsForProgram(compUid, ent.Owner);
        }
    }

    [SubscribeLocalEvent]
    private void OnWantedDeactivated(Entity<WantedListProgramComponent> ent, ref ProgramDeactivatedEvent args)
    {
        _router.CloseRecordSubscriptionsForProgram(args.ComputerUid, ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnWantedTerminated(Entity<WantedListProgramComponent> ent, ref ProgramTerminatedEvent args)
    {
        _bandwidth.CancelTransfersForProgram(ent.Owner);
        _router.CloseRecordSubscriptionsForProgram(args.ComputerUid, ent.Owner);
    }

    public void RefreshOpenWantedLists(EntityUid serverCompUid, EntityUid? excludeProgramUid = null)
    {
        void RefreshProgram(EntityUid progUid, EntityUid compUid, WantedListProgramComponent _)
        {
            if (progUid == excludeProgramUid)
                return;

            var activeTransfers = _bandwidth.GetTransfersForProgram(progUid);
            if (activeTransfers.Count > 0)
            {
                if (activeTransfers.Any(t => t.IsUpload))
                    return;
                _bandwidth.CancelTransfersForProgram(progUid, "Refreshing wanted list.");
            }

            SyncWantedList(progUid, compUid);
        }

        _computer.ForEachRunningProgramOnHost<WantedListProgramComponent>(serverCompUid, RefreshProgram);
        _router.ForEachRecordSubscriber(serverCompUid, (progUid, compUid) =>
        {
            if (TryComp<WantedListProgramComponent>(progUid, out var comp))
                RefreshProgram(progUid, compUid, comp);
        });
    }

    private void OnWantedRefresh(Entity<WantedListProgramComponent> ent, ref WantedListRefreshMessage args)
    {
        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _, checkHostLock: false))
            return;
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
        {
            _bandwidth.CancelTransfersForProgram(ent.Owner);
            SyncWantedList(ent.Owner, compUid);
        }
    }

    private void SyncWantedList(EntityUid progUid, EntityUid compUid)
    {
        if (_bandwidth.GetTransfersForProgram(progUid).Count > 0)
        {
            SendWantedListFromLocalCache(progUid, compUid, true, "Syncing wanted list...");
            return;
        }

        var online = false;
        var statusMsg = string.Empty;

        var station = _station.GetOwningStation(compUid) ?? _station.GetStationsSet().FirstOrDefault();
        if (_dataServer.IsLocalServiceProvider(compUid, ServerProtocol.StationRecordsService) &&
            _dataServer.TryGetLocalRecordCopyFromHost(
                compUid,
                ServerProtocol.StationRecordsService,
                WantedListProgramComponent.CacheFilePath,
                station,
                out var localSrvUid,
                out _,
                out _))
        {
            var localName = _dataServer.GetServerDisplayName(localSrvUid);
            SendWantedListFromLocalCache(progUid, compUid, true, $"Synced from local {localName}.");
            return;
        }

        if (_router.HasActiveNetworkCard(compUid) &&
            _router.IsNetworkConnected(compUid))
        {
            var router = _router.FindNearestRouter(compUid);
            if (router != null &&
                _dataServer.TryGetLocalRecordCopyFromHost(
                    compUid,
                    ServerProtocol.StationRecordsService,
                    WantedListProgramComponent.CacheFilePath,
                    station,
                    out var srvCompUid,
                    out var serverCopy,
                    out _))
            {
                _router.EnsureRecordSubscription(compUid, srvCompUid, progUid, "Wanted List Subscription");
                var editableEntries = new Dictionary<string, string>();
                var parameters = new Dictionary<string, string>();
                foreach (var (k, v) in serverCopy.Data)
                {
                    if (!RecordsDbCodec.IsRecordRowKey(k, "rec_") || RecordsDbCodec.IsWaitingSlotValue(v))
                        continue;
                    var cols = v.Split('\t');
                    if (cols.Length < 3)
                        continue;

                    var charName = cols[0];
                    var jobTitle = cols[1];
                    var secStatus = cols[2];
                    var reason = cols.Length > 3 ? cols[3] : string.Empty;
                    var initiator = cols.Length > 4 ? cols[4] : string.Empty;
                    editableEntries[charName] = string.IsNullOrWhiteSpace(reason) ? secStatus : $"{secStatus} | {reason}";
                    parameters[$"meta:{charName}"] = $"{jobTitle}\t{initiator}";
                }

                var size = serverCopy.CalculateRealSize(_proto);
                var serverName = _dataServer.GetServerDisplayName(srvCompUid);
                var pkt = new NetworkDataPacket
                {
                    PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
                    SourceAddress = _router.EnsureDeviceGuid(srvCompUid),
                    TargetAddress = _router.EnsureDeviceGuid(compUid),
                    Protocol = "TCP/RECORDS",
                    PayloadSummary = $"Wanted List ({editableEntries.Count} entries) [{serverName}]",
                    RawPayload = string.Join("; ", editableEntries.Select(kv => $"{kv.Key}={kv.Value}")),
                    IsPlayerRelevant = true,
                    IsEditable = true,
                    FilePath = WantedListProgramComponent.CacheFilePath,
                    EditableEntries = editableEntries,
                    Parameters = parameters,
                    ByteSize = size,
                    Timestamp = _timing.CurTime
                };

                var transfer = new QueuedRouterTransfer
                {
                    Protocol = pkt.Protocol,
                    TargetPath = WantedListProgramComponent.CacheFilePath,
                    Description = "Sync Wanted List",
                    IsUpload = false,
                    SourceCompUid = srvCompUid,
                    TargetCompUid = compUid,
                    InitiatorProgramUid = progUid,
                    TotalBytes = Math.Max(64, size),
                    PayloadFile = serverCopy,
                    PacketMetadata = pkt,
                    OnCompleted = _ =>
                    {
                        if (!Exists(progUid))
                            return;
                        if (_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs))
                        {
                            var localFile = (DatabaseVirtualFile) serverCopy.Clone();
                            localFile.RemoveEntry("__tampered");
                            localFile.RemoveEntry("__source_hash");
                            localFile.Size = size;
                            _fileSystem.TryWriteFile(driveUid.Value, localFile, fs);
                        }
                        SendWantedListFromLocalCache(progUid, compUid, true, $"Synced from {serverName}.");
                    },
                    OnAborted = (_, reason) =>
                    {
                        if (!Exists(progUid))
                            return;
                        SendWantedListFromLocalCache(progUid, compUid, false, $"Sync failed ({reason}) — showing local cache.");
                    }
                };

                if (_bandwidth.EnqueueRouterTransfer(router.Value, transfer))
                {
                    online = true;
                    statusMsg = $"Syncing wanted list from {serverName}...";
                }
                else
                {
                    statusMsg = "Network route rejected — showing local cache.";
                }
            }
            else
            {
                statusMsg = $"{(router == null ? "No router" : "Records server unavailable")} — showing local cache.";
            }
        }
        else
        {
            statusMsg = "Offline — showing local cache.";
        }

        SendWantedListFromLocalCache(progUid, compUid, online, statusMsg);
    }

    public void SendWantedListFromLocalCache(EntityUid progUid, EntityUid compUid, bool online, string statusMsg)
    {
        _fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs);

        var output = new List<WantedRecord>();
        TimeSpan? fileTimestamp = null;

        if (driveUid != null &&
            fs != null &&
            _fileSystem.TryGetFile<DatabaseVirtualFile>(driveUid.Value, WantedListProgramComponent.CacheFilePath, out var db, fs))
        {
            fileTimestamp = db.LastModified;
            foreach (var (k, v) in db.Data.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (!RecordsDbCodec.IsRecordRowKey(k, "rec_") || RecordsDbCodec.IsWaitingSlotValue(v))
                    continue;

                var cols = v.Split('\t');
                if (cols.Length < 3)
                    continue;

                var genRec = new GeneralStationRecord { Name = cols[0], JobTitle = cols[1] };
                Enum.TryParse<SecurityStatus>(cols[2], true, out var secStatus);
                output.Add(new WantedRecord(
                    genRec,
                    secStatus,
                    cols.Length > 3 ? cols[3] : null,
                    cols.Length > 4 ? cols[4] : null,
                    new List<CrimeHistory>()));
            }
        }

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
            _ui.SetUiState(progUid, ProgramUiKey.Key, new WantedListUiState(output, online, statusMsg, fileTimestamp));
    }

    /// <summary>
    /// Refreshes any open networked-record UI on a target computer directly from its local HDD file
    /// (for instance, immediately after a modified packet updates its local VFS memory).
    /// </summary>
    public void RefreshRecordProgramsFromLocalCache(EntityUid compUid, string filePath)
    {
        if (filePath.Equals(CrewManifestProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
        {
            _computer.ForEachRunningProgramOnHost<CrewManifestProgramComponent>(
                compUid,
                (progUid, hostCompUid, _) => SendCrewManifestFromLocalCache(progUid, hostCompUid, true, $"Updated from network packet -> {filePath}"),
                onlyOpenUi: false);
        }
        else if (filePath.Equals(WantedListProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
        {
            _computer.ForEachRunningProgramOnHost<WantedListProgramComponent>(
                compUid,
                (progUid, hostCompUid, _) => SendWantedListFromLocalCache(progUid, hostCompUid, true, $"Updated from network packet -> {filePath}"),
                onlyOpenUi: false);
        }
        else if (filePath.Equals(NewsReaderProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
        {
            _newsPrograms.RefreshNewsProgramsFromLocalCache(compUid, filePath);
        }
    }
}
