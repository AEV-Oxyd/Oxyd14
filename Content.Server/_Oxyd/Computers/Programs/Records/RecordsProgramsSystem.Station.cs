using System.Linq;
using Content.Server._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared.Roles;

namespace Content.Server._Oxyd.Computers.Programs;

public sealed partial class RecordsProgramsSystem
{
    private void OnStationRecordsAction(Entity<StationRecordsProgramComponent> ent, ref StationRecordsActionMessage msg)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, msg.Actor, out var blockReason, checkHostLock: false))
        {
            ent.Comp.StatusMessage = blockReason;
            _computer.SendProgramActionToast(ent.Owner, blockReason, msg.Actor);
            SendStationRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, false, blockReason, msg.Actor);
            return;
        }

        var isSoftwareLocked = TryComp<OxydComputerComponent>(compUid, out var oxydComp) && oxydComp.SoftwareLocked;
        if (_computer.IsHostLocked(compUid) || isSoftwareLocked)
        {
            ent.Comp.StatusMessage = "Console locked. Swipe an authorized ID card to unlock.";
            _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor);
            SendStationRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, true, ent.Comp.StatusMessage, msg.Actor);
            return;
        }

        var stRateKey = msg.Action == StationRecordsAction.Refresh
            ? ComputerRateLimitSystem.KeyNetworkTransfer
            : ComputerRateLimitSystem.KeyGeneral;
        if (!_rateLimit.TryConsume(msg.Actor, stRateKey))
            return;

        switch (msg.Action)
        {
            case StationRecordsAction.Refresh:
                SyncStationRecords(ent.Owner, compUid, ent.Comp, msg.Actor);
                return;

            case StationRecordsAction.Select:
                ent.Comp.SelectedKey = ComputerRateLimitSystem.Clamp(msg.Key, 64);
                SendStationRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, true, ent.Comp.StatusMessage, msg.Actor);
                return;

            case StationRecordsAction.SaveEntry:
            case StationRecordsAction.CreateEntry:
            case StationRecordsAction.DeleteEntry:
                HandleStationRecordsMutation(ent, compUid, msg);
                return;
        }
    }

    private void HandleStationRecordsMutation(
        Entity<StationRecordsProgramComponent> ent,
        EntityUid compUid,
        StationRecordsActionMessage msg)
    {
        if (!CanModifyStationRecords(compUid, msg.Actor))
        {
            ent.Comp.StatusMessage = "Access denied: Head of Personnel authorization required to edit records.";
            _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor);
            SendStationRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, true, ent.Comp.StatusMessage, msg.Actor);
            return;
        }

        var station = _station.GetOwningStation(compUid) ?? _station.GetStationsSet().FirstOrDefault();
        if (!_dataServer.TryGetLocalRecordCopyFromHost(
                compUid,
                ServerProtocol.StationRecordsService,
                StationRecordsProgramComponent.CacheFilePath,
                station,
                out var hostCompUid,
                out var hostCopy,
                out var netErr))
        {
            ent.Comp.StatusMessage = $"Write failed: {netErr}";
            _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor);
            SendStationRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, false, ent.Comp.StatusMessage, msg.Actor);
            return;
        }

        string actionSummary;
        string targetKey = msg.Key;
        string? affectedName = null;
        string? affectedJob = null;

        if (msg.Action == StationRecordsAction.DeleteEntry)
        {
            if (string.IsNullOrWhiteSpace(targetKey) ||
                !hostCopy.Data.TryGetValue(targetKey, out var oldVal) ||
                RecordsDbCodec.IsWaitingSlotValue(oldVal))
            {
                ent.Comp.StatusMessage = "Record not found.";
                SendStationRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, true, ent.Comp.StatusMessage, msg.Actor);
                return;
            }

            affectedName = oldVal.Split('\t')[0];
            if (RecordsDbCodec.IsSlotKey(targetKey))
                hostCopy.SetEntry(targetKey, RecordsDbCodec.WaitingSlotValue);
            else
                hostCopy.RemoveEntry(targetKey);
            actionSummary = $"Deleted record '{affectedName}'.";
            if (ent.Comp.SelectedKey == targetKey)
                ent.Comp.SelectedKey = string.Empty;
        }
        else
        {
            var cleanName = RecordsDbCodec.SanitizeField(msg.Name);
            if (string.IsNullOrWhiteSpace(cleanName))
            {
                ent.Comp.StatusMessage = "Name cannot be empty.";
                SendStationRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, true, ent.Comp.StatusMessage, msg.Actor);
                return;
            }

            var cleanJob = string.IsNullOrWhiteSpace(msg.JobTitle) ? "Passenger" : RecordsDbCodec.SanitizeField(msg.JobTitle);
            var existingProto = string.Empty;
            var existingIcon = "JobIconUnknown";
            var existingPhoto = string.Empty;

            if (msg.Action == StationRecordsAction.CreateEntry || string.IsNullOrWhiteSpace(targetKey) || !hostCopy.Data.ContainsKey(targetKey))
            {
                if (hostCopy.Data.Count >= MaxStationRecords)
                {
                    ent.Comp.StatusMessage = $"Station records database is full (max {MaxStationRecords} entries).";
                    SendStationRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, true, ent.Comp.StatusMessage, msg.Actor);
                    return;
                }
                targetKey = RecordsDbCodec.AllocateRecordSlotKey(hostCopy.Data);
            }
            else if (hostCopy.Data.TryGetValue(targetKey, out var existingRaw) && !RecordsDbCodec.IsWaitingSlotValue(existingRaw))
            {
                var cols = existingRaw.Split('\t');
                if (cols.Length > 2) existingProto = cols[2];
                if (cols.Length > 3) existingIcon = cols[3];
                if (cols.Length > 9) existingPhoto = cols[9];
            }

            var cleanPhoto = RecordsDbCodec.SanitizeField(msg.PhotoName);
            if (string.IsNullOrWhiteSpace(cleanPhoto))
                cleanPhoto = !string.IsNullOrWhiteSpace(existingPhoto) ? existingPhoto : cleanName;

            hostCopy.SetEntry(targetKey, RecordsDbCodec.EncodeStationRecordRow(
                cleanName,
                cleanJob,
                existingProto,
                existingIcon,
                Math.Clamp(msg.Age, 1, 200),
                string.IsNullOrWhiteSpace(msg.Species) ? "Human" : msg.Species,
                string.IsNullOrWhiteSpace(msg.Gender) ? "Epicene" : msg.Gender,
                msg.Fingerprint,
                msg.Dna,
                cleanPhoto));

            affectedName = cleanName;
            affectedJob = cleanJob;
            ent.Comp.SelectedKey = targetKey;
            actionSummary = msg.Action == StationRecordsAction.CreateEntry
                ? $"Created record for {cleanName} ({cleanJob})."
                : $"Saved record for {cleanName} ({cleanJob}).";
        }

        hostCopy.Size = hostCopy.CalculateRealSize(_proto);
        if (hostCompUid == compUid)
        {
            if (!_dataServer.TryWriteRecordCopyToHost(compUid, ServerProtocol.StationRecordsService, StationRecordsProgramComponent.CacheFilePath, hostCopy, out var writtenHostComp, out var writeErr))
            {
                ent.Comp.StatusMessage = $"Write failed: {writeErr}";
                SendStationRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, false, ent.Comp.StatusMessage, msg.Actor);
                return;
            }

            SyncCrewManifestFromRecordsMutation(compUid, station, affectedName, affectedJob, msg.Action == StationRecordsAction.DeleteEntry);
            WriteLocalCache(compUid, hostCopy);
            ent.Comp.StatusMessage = actionSummary;
            _computer.SendProgramActionToast(ent.Owner, actionSummary, msg.Actor);
            SendStationRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, true, actionSummary, msg.Actor);
            _stationApps.RefreshOpenCrewManifests(writtenHostComp);
            RefreshOpenStationRecords(writtenHostComp, excludeProgramUid: ent.Owner);
            return;
        }

        var router = _router.FindNearestRouter(compUid);
        if (router == null)
        {
            ent.Comp.StatusMessage = "Write failed: No active Station Network Router.";
            SendStationRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, false, ent.Comp.StatusMessage, msg.Actor);
            return;
        }

        var pkt = BuildStationRecordsPacket(compUid, hostCompUid, hostCopy, $"WRITE: {actionSummary}");
        var progUid = ent.Owner;
        var actor = msg.Actor;
        var isDelete = msg.Action == StationRecordsAction.DeleteEntry;
        var transfer = new QueuedRouterTransfer
        {
            Protocol = pkt.Protocol,
            TargetPath = StationRecordsProgramComponent.CacheFilePath,
            Description = "Upload Station Records",
            IsUpload = true,
            SourceCompUid = compUid,
            TargetCompUid = hostCompUid,
            InitiatorProgramUid = progUid,
            TotalBytes = Math.Max(64, hostCopy.Size),
            PayloadFile = hostCopy,
            PacketMetadata = pkt,
            OnCompleted = _transfer =>
            {
                if (!Exists(progUid) || !TryComp<StationRecordsProgramComponent>(progUid, out var liveComp))
                    return;

                if (!_dataServer.TryWriteRecordCopyToHost(compUid, ServerProtocol.StationRecordsService, StationRecordsProgramComponent.CacheFilePath, hostCopy, out var writtenHostComp, out var writeErr))
                {
                    liveComp.StatusMessage = $"Write failed: {writeErr}";
                    SendStationRecordsFromLocalCache(progUid, compUid, liveComp, false, liveComp.StatusMessage, actor);
                    return;
                }

                SyncCrewManifestFromRecordsMutation(compUid, station, affectedName, affectedJob, isDelete);
                WriteLocalCache(compUid, hostCopy);

                liveComp.StatusMessage = actionSummary;
                _computer.SendProgramActionToast(progUid, actionSummary, actor);
                SendStationRecordsFromLocalCache(progUid, compUid, liveComp, true, actionSummary, actor);
                _stationApps.RefreshOpenCrewManifests(writtenHostComp);
                RefreshOpenStationRecords(writtenHostComp, excludeProgramUid: progUid);
            },
            OnAborted = (_, reason) =>
            {
                if (!Exists(progUid) || !TryComp<StationRecordsProgramComponent>(progUid, out var liveComp))
                    return;
                liveComp.StatusMessage = $"Write aborted: {reason}";
                _computer.SendProgramActionToast(progUid, liveComp.StatusMessage, actor);
                SendStationRecordsFromLocalCache(progUid, compUid, liveComp, false, liveComp.StatusMessage, actor);
            }
        };

        if (_bandwidth.EnqueueRouterTransfer(router.Value, transfer))
        {
            ent.Comp.StatusMessage = "Uploading record update...";
            SendStationRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, true, ent.Comp.StatusMessage, msg.Actor);
        }
        else
        {
            ent.Comp.StatusMessage = "Write failed: Network route rejected.";
            _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor);
            SendStationRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, false, ent.Comp.StatusMessage, msg.Actor);
        }
    }

    private void SyncCrewManifestFromRecordsMutation(EntityUid compUid, EntityUid station, string? name, string? jobTitle, bool deleted)
    {
        if (string.IsNullOrWhiteSpace(name))
            return;

        if (!_dataServer.TryGetLocalRecordCopyFromHost(
                compUid,
                ServerProtocol.ManifestService,
                CrewManifestProgramComponent.CacheFilePath,
                station,
                out _,
                out var manifestCopy,
                out _))
        {
            return;
        }

        var matchKey = RecordsDbCodec.FindMatchingSlotKey(manifestCopy.Data, name, "row_");

        if (deleted)
        {
            if (matchKey == null)
                return;
            if (RecordsDbCodec.IsSlotKey(matchKey))
                manifestCopy.SetEntry(matchKey, RecordsDbCodec.WaitingSlotValue);
            else
                manifestCopy.RemoveEntry(matchKey);
        }
        else
        {
            var job = string.IsNullOrWhiteSpace(jobTitle) ? "Passenger" : jobTitle;
            var proto = string.Empty;
            var icon = "JobIconUnknown";
            if (matchKey != null)
            {
                var cols = manifestCopy.Data[matchKey].Split('\t');
                if (cols.Length > 2) proto = cols[2];
                if (cols.Length > 3) icon = cols[3];
            }

            if (string.IsNullOrWhiteSpace(proto) || string.Equals(icon, "JobIconUnknown", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var jobProto in _proto.EnumeratePrototypes<JobPrototype>())
                {
                    if (string.Equals(jobProto.LocalizedName, job, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(jobProto.ID, job, StringComparison.OrdinalIgnoreCase))
                    {
                        proto = jobProto.ID;
                        icon = jobProto.Icon.Id;
                        break;
                    }
                }
            }

            var writeKey = matchKey ?? RecordsDbCodec.AllocateRecordSlotKey(manifestCopy.Data);
            manifestCopy.SetEntry(writeKey, $"{RecordsDbCodec.SanitizeField(name)}\t{RecordsDbCodec.SanitizeField(job)}\t{proto}\t{icon}");
        }

        manifestCopy.Size = Math.Max(128, manifestCopy.Data.Count * 64);
        _dataServer.TryWriteRecordCopyToHost(compUid, ServerProtocol.ManifestService, CrewManifestProgramComponent.CacheFilePath, manifestCopy, out _, out _);
    }

    private void SyncStationRecords(EntityUid progUid, EntityUid compUid, StationRecordsProgramComponent comp, EntityUid? actor)
    {
        var isSoftwareLocked = TryComp<OxydComputerComponent>(compUid, out var oxydComp) && oxydComp.SoftwareLocked;
        if (_computer.IsHostLocked(compUid) || isSoftwareLocked || !CanViewStationRecords(compUid, actor))
        {
            SendStationRecordsFromLocalCache(progUid, compUid, comp, false, "Authorization required (Head of Personnel / Command).", actor);
            return;
        }

        if (_bandwidth.GetTransfersForProgram(progUid).Count > 0)
        {
            SendStationRecordsFromLocalCache(progUid, compUid, comp, true, "Station records sync already in progress...", actor);
            return;
        }

        var online = false;
        var statusMsg = string.Empty;
        var station = _station.GetOwningStation(compUid) ?? _station.GetStationsSet().FirstOrDefault();

        if (_dataServer.IsLocalServiceProvider(compUid, ServerProtocol.StationRecordsService) &&
            _dataServer.TryGetLocalRecordCopyFromHost(
                compUid,
                ServerProtocol.StationRecordsService,
                StationRecordsProgramComponent.CacheFilePath,
                station,
                out var localSrvUid,
                out _,
                out _))
        {
            var localName = _dataServer.GetServerDisplayName(localSrvUid);
            comp.StatusMessage = $"Synced from local {localName}.";
            SendStationRecordsFromLocalCache(progUid, compUid, comp, true, comp.StatusMessage, actor);
            return;
        }

        // Always register as a RecordSubscription listener so the router automatically binds
        // and notifies this program when connectivity or a DataServer later comes online.
        _router.SubscribeToService(compUid, progUid, NetworkConnectionType.RecordSubscription, "Station Records Subscription");

        if (_router.HasActiveNetworkCard(compUid) && _router.IsNetworkConnected(compUid))
        {
            var router = _router.FindNearestRouter(compUid);
            if (router != null &&
                _dataServer.TryGetLocalRecordCopyFromHost(
                    compUid,
                    ServerProtocol.StationRecordsService,
                    StationRecordsProgramComponent.CacheFilePath,
                    station,
                    out var srvCompUid,
                    out var serverCopy,
                    out _))
            {
                _router.EnsureRecordSubscription(compUid, srvCompUid, progUid, "Station Records Subscription");
                serverCopy.Size = serverCopy.CalculateRealSize(_proto);
                var serverName = _dataServer.GetServerDisplayName(srvCompUid);
                var pkt = BuildStationRecordsPacket(srvCompUid, compUid, serverCopy, $"Station Records [{serverName}]");
                var transfer = new QueuedRouterTransfer
                {
                    Protocol = pkt.Protocol,
                    TargetPath = StationRecordsProgramComponent.CacheFilePath,
                    Description = "Sync Station Records",
                    IsUpload = false,
                    SourceCompUid = srvCompUid,
                    TargetCompUid = compUid,
                    InitiatorProgramUid = progUid,
                    TotalBytes = Math.Max(64, serverCopy.Size),
                    PayloadFile = serverCopy,
                    PacketMetadata = pkt,
                    OnCompleted = _ =>
                    {
                        if (!Exists(progUid) || !TryComp<StationRecordsProgramComponent>(progUid, out var liveComp))
                            return;
                        WriteLocalCache(compUid, serverCopy);
                        liveComp.StatusMessage = $"Synced from {serverName}.";
                        SendStationRecordsFromLocalCache(progUid, compUid, liveComp, true, liveComp.StatusMessage, actor);
                    },
                    OnAborted = (_, reason) =>
                    {
                        if (!Exists(progUid) || !TryComp<StationRecordsProgramComponent>(progUid, out var liveComp))
                            return;
                        liveComp.StatusMessage = $"Sync failed ({reason}) — showing local cache.";
                        SendStationRecordsFromLocalCache(progUid, compUid, liveComp, false, liveComp.StatusMessage, actor);
                    }
                };

                if (_bandwidth.EnqueueRouterTransfer(router.Value, transfer))
                {
                    online = true;
                    statusMsg = $"Syncing records from {serverName}...";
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

        comp.StatusMessage = statusMsg;
        SendStationRecordsFromLocalCache(progUid, compUid, comp, online, statusMsg, actor);
    }

    public void SendStationRecordsFromLocalCache(
        EntityUid progUid,
        EntityUid compUid,
        StationRecordsProgramComponent comp,
        bool online,
        string statusMsg,
        EntityUid? actor)
    {
        var isSoftwareLocked = TryComp<OxydComputerComponent>(compUid, out var oxydComp) && oxydComp.SoftwareLocked;
        if (_computer.IsHostLocked(compUid) || isSoftwareLocked || !CanViewStationRecords(compUid, actor))
        {
            if (_ui.HasUi(progUid, ProgramUiKey.Key))
            {
                _ui.SetUiState(progUid, ProgramUiKey.Key, new StationRecordsUiState(
                    string.Empty,
                    online,
                    false,
                    _computer.IsHostLocked(compUid)
                        ? "LOCKED — Swipe authorized ID card to unlock."
                        : "ACCESS DENIED — Head of Personnel or Command authorization required.",
                    null,
                    string.Empty,
                    new List<StationRecordEntryDto>(),
                    isLocked: true));
            }
            return;
        }

        _fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs);

        var stationName = "Unknown Station";
        var entries = new List<StationRecordEntryDto>();
        TimeSpan? ts = null;
        var station = _station.GetOwningStation(compUid) ?? _station.GetStationsSet().FirstOrDefault();

        // Cross-reference cached criminal status by name if available on local drive.
        var crimStatusByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (driveUid != null && fs != null &&
            _fileSystem.TryGetFile<DatabaseVirtualFile>(driveUid.Value, CriminalRecordsProgramComponent.CacheFilePath, out var crimDb, fs))
        {
            foreach (var (k, v) in crimDb.Data)
            {
                if (!RecordsDbCodec.IsRecordRowKey(k, "crim_") || RecordsDbCodec.IsWaitingSlotValue(v))
                    continue;
                if (RecordsDbCodec.TryDecodeCriminalRecordRow(k, v, out var cDto))
                    crimStatusByName[cDto.Name] = cDto.Status.ToString();
            }
        }

        if (driveUid != null && fs != null &&
            _fileSystem.TryGetFile<DatabaseVirtualFile>(driveUid.Value, StationRecordsProgramComponent.CacheFilePath, out var db, fs))
        {
            ts = db.LastModified;
            if (db.Data.TryGetValue("__station", out var sName) && !string.IsNullOrWhiteSpace(sName))
                stationName = sName;

            foreach (var (k, v) in db.Data.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (!RecordsDbCodec.IsRecordRowKey(k, "rec_") || RecordsDbCodec.IsWaitingSlotValue(v))
                    continue;

                var firstCol = v.Split('\t')[0];
                var crimStatus = crimStatusByName.TryGetValue(firstCol, out var st) ? st : "None";
                if (RecordsDbCodec.TryDecodeStationRecordRow(k, v, crimStatus, out var dto))
                    entries.Add(dto);
            }
        }

        entries.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        var selected = comp.SelectedKey;
        if (string.IsNullOrEmpty(selected) && entries.Count > 0)
            selected = entries[0].Key;

        // Only serialize the CharacterProfile for the currently selected entry to avoid per-click BUI bloat.
        if (!string.IsNullOrEmpty(selected))
        {
            var selIdx = entries.FindIndex(e => e.Key == selected);
            if (selIdx >= 0)
            {
                var sel = entries[selIdx];
                var liveProfilesByName = BuildCharacterProfileLookup(station);
                var photoLookupName = string.IsNullOrWhiteSpace(sel.PhotoName) ? sel.Name : sel.PhotoName;
                if (liveProfilesByName.TryGetValue(photoLookupName, out var profile))
                {
                    entries[selIdx] = new StationRecordEntryDto(
                        sel.Key, sel.Name, sel.JobTitle, sel.JobPrototype, sel.JobIcon,
                        sel.Age, sel.Species, sel.Gender, sel.Fingerprint, sel.Dna,
                        sel.CriminalStatus, profile, sel.PhotoName);
                }
            }
        }

        var canEdit = online && CanModifyStationRecords(compUid, actor);

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
        {
            _ui.SetUiState(progUid, ProgramUiKey.Key, new StationRecordsUiState(
                stationName,
                online,
                canEdit,
                statusMsg,
                ts,
                selected,
                entries,
                isLocked: false));
        }
    }
}
