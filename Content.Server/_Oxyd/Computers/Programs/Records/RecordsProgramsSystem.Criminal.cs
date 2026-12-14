using System.Linq;
using Content.Server._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared.Security;
using Content.Shared.StationRecords;

namespace Content.Server._Oxyd.Computers.Programs;

public sealed partial class RecordsProgramsSystem
{
    private void OnCriminalRecordsAction(Entity<CriminalRecordsProgramComponent> ent, ref CriminalRecordsActionMessage msg)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, msg.Actor, out var blockReason, checkHostLock: false))
        {
            ent.Comp.StatusMessage = blockReason;
            _computer.SendProgramActionToast(ent.Owner, blockReason, msg.Actor);
            SendCriminalRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, false, blockReason, msg.Actor);
            return;
        }

        var isSoftwareLocked = TryComp<OxydComputerComponent>(compUid, out var oxydComp) && oxydComp.SoftwareLocked;
        if (_computer.IsHostLocked(compUid) || isSoftwareLocked)
        {
            ent.Comp.StatusMessage = "Console locked. Swipe an authorized ID card to unlock.";
            _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor);
            SendCriminalRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, true, ent.Comp.StatusMessage, msg.Actor);
            return;
        }

        var crimRateKey = msg.Action == CriminalRecordsAction.Refresh
            ? ComputerRateLimitSystem.KeyNetworkTransfer
            : ComputerRateLimitSystem.KeyGeneral;
        if (!_rateLimit.TryConsume(msg.Actor, crimRateKey))
            return;

        switch (msg.Action)
        {
            case CriminalRecordsAction.Refresh:
                SyncCriminalRecords(ent.Owner, compUid, ent.Comp, msg.Actor);
                return;

            case CriminalRecordsAction.Select:
                ent.Comp.SelectedKey = ComputerRateLimitSystem.Clamp(msg.Key, 64);
                SendCriminalRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, true, ent.Comp.StatusMessage, msg.Actor);
                return;

            case CriminalRecordsAction.SetStatus:
            case CriminalRecordsAction.AddHistory:
            case CriminalRecordsAction.DeleteHistory:
            case CriminalRecordsAction.SetPhoto:
                HandleCriminalRecordsMutation(ent, compUid, msg);
                return;
        }
    }

    private void HandleCriminalRecordsMutation(
        Entity<CriminalRecordsProgramComponent> ent,
        EntityUid compUid,
        CriminalRecordsActionMessage msg)
    {
        if (!CanModifyCriminalRecords(compUid, msg.Actor))
        {
            ent.Comp.StatusMessage = "Access denied: requires Security clearance or an unlocked Criminal Records console.";
            _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor);
            SendCriminalRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, true, ent.Comp.StatusMessage, msg.Actor);
            return;
        }

        var station = _station.GetOwningStation(compUid) ?? _station.GetStationsSet().FirstOrDefault();
        if (!_dataServer.TryGetLocalRecordCopyFromHost(
                compUid,
                ServerProtocol.StationRecordsService,
                CriminalRecordsProgramComponent.CacheFilePath,
                station,
                out var hostCompUid,
                out var hostCopy,
                out var netErr))
        {
            ent.Comp.StatusMessage = $"Write failed: {netErr}";
            _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor);
            SendCriminalRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, false, ent.Comp.StatusMessage, msg.Actor);
            return;
        }

        if (string.IsNullOrWhiteSpace(msg.Key) ||
            !hostCopy.Data.TryGetValue(msg.Key, out var rawRow) ||
            !RecordsDbCodec.TryDecodeCriminalRecordRow(msg.Key, rawRow, out var cur))
        {
            ent.Comp.StatusMessage = "Select a valid personnel record first.";
            SendCriminalRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, true, ent.Comp.StatusMessage, msg.Actor);
            return;
        }

        var actorName = msg.Actor.IsValid() && Exists(msg.Actor) ? MetaData(msg.Actor).EntityName : "Security";
        var newStatus = cur.Status;
        var newReason = cur.Reason;
        var newInitiator = cur.Initiator;
        var newHistory = new List<CrimeHistoryEntryDto>(cur.History);
        var newPhotoName = cur.PhotoName;
        string summary;

        if (msg.Action == CriminalRecordsAction.SetStatus)
        {
            newStatus = msg.Status;
            newReason = newStatus == SecurityStatus.None ? string.Empty : RecordsDbCodec.SanitizeField(msg.Text, MaxCrimeNoteLength);
            newInitiator = newStatus == SecurityStatus.None ? string.Empty : actorName;
            summary = $"Set {cur.Name} status -> {newStatus}";
        }
        else if (msg.Action == CriminalRecordsAction.SetPhoto)
        {
            var cleanPhoto = RecordsDbCodec.SanitizeField(msg.Text);
            newPhotoName = string.IsNullOrWhiteSpace(cleanPhoto) ? cur.Name : cleanPhoto;
            summary = $"Set {cur.Name} photo -> {newPhotoName}";
        }
        else if (msg.Action == CriminalRecordsAction.AddHistory)
        {
            if (newHistory.Count >= MaxCrimeHistoryEntries)
            {
                ent.Comp.StatusMessage = $"Crime history full (max {MaxCrimeHistoryEntries} entries).";
                SendCriminalRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, true, ent.Comp.StatusMessage, msg.Actor);
                return;
            }

            var note = RecordsDbCodec.SanitizeField(msg.Text, MaxCrimeNoteLength);
            if (string.IsNullOrWhiteSpace(note))
            {
                ent.Comp.StatusMessage = "Enter a crime history note first.";
                SendCriminalRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, true, ent.Comp.StatusMessage, msg.Actor);
                return;
            }

            var ts = TimeSpan.FromSeconds(Math.Truncate(_timing.CurTime.TotalSeconds)).ToString(@"hh\:mm\:ss");
            newHistory.Add(new CrimeHistoryEntryDto(newHistory.Count, ts, note, actorName));
            summary = $"Added crime note for {cur.Name}.";
        }
        else
        {
            if (msg.HistoryIndex < 0 || msg.HistoryIndex >= newHistory.Count)
            {
                ent.Comp.StatusMessage = "Invalid history entry.";
                SendCriminalRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, true, ent.Comp.StatusMessage, msg.Actor);
                return;
            }

            newHistory.RemoveAt(msg.HistoryIndex);
            summary = $"Removed history entry for {cur.Name}.";
        }

        hostCopy.SetEntry(msg.Key, RecordsDbCodec.EncodeCriminalRecordRow(
            cur.Name, cur.JobTitle, newStatus, newReason, newInitiator, newHistory, newPhotoName));
        hostCopy.Size = hostCopy.CalculateRealSize(_proto);

        if (hostCompUid == compUid)
        {
            if (!_dataServer.TryWriteRecordCopyToHost(compUid, ServerProtocol.StationRecordsService, CriminalRecordsProgramComponent.CacheFilePath, hostCopy, out var writtenHostComp, out var writeErr))
            {
                ent.Comp.StatusMessage = $"Write failed: {writeErr}";
                SendCriminalRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, false, ent.Comp.StatusMessage, msg.Actor);
                return;
            }

            SyncWantedListDbFromCriminalDb(compUid, hostCopy);
            SyncLiveCriminalRecord(station, cur.Name, msg.Action, newStatus, newReason, actorName, msg.Text, msg.HistoryIndex);
            WriteLocalCache(compUid, hostCopy);
            ent.Comp.SelectedKey = msg.Key;
            ent.Comp.StatusMessage = summary;
            _computer.SendProgramActionToast(ent.Owner, summary, msg.Actor);
            SendCriminalRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, true, summary, msg.Actor);
            _stationApps.RefreshOpenWantedLists(writtenHostComp);
            RefreshOpenCriminalRecords(writtenHostComp, excludeProgramUid: ent.Owner);
            return;
        }

        var router = _router.FindNearestRouter(compUid);
        if (router == null)
        {
            ent.Comp.StatusMessage = "Write failed: No active Station Network Router.";
            SendCriminalRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, false, ent.Comp.StatusMessage, msg.Actor);
            return;
        }

        var pkt = BuildCriminalRecordsPacket(compUid, hostCompUid, hostCopy, $"WRITE: {summary}");
        var progUid = ent.Owner;
        var actor = msg.Actor;
        var targetKey = msg.Key;
        var msgAction = msg.Action;
        var msgText = msg.Text;
        var msgHistIdx = msg.HistoryIndex;
        var targetName = cur.Name;

        var transfer = new QueuedRouterTransfer
        {
            Protocol = pkt.Protocol,
            TargetPath = CriminalRecordsProgramComponent.CacheFilePath,
            Description = "Upload Criminal Records",
            IsUpload = true,
            SourceCompUid = compUid,
            TargetCompUid = hostCompUid,
            InitiatorProgramUid = progUid,
            TotalBytes = Math.Max(64, hostCopy.Size),
            PayloadFile = hostCopy,
            PacketMetadata = pkt,
            OnCompleted = _transfer =>
            {
                if (!Exists(progUid) || !TryComp<CriminalRecordsProgramComponent>(progUid, out var liveComp))
                    return;

                if (!_dataServer.TryWriteRecordCopyToHost(compUid, ServerProtocol.StationRecordsService, CriminalRecordsProgramComponent.CacheFilePath, hostCopy, out var writtenHostComp, out var writeErr))
                {
                    liveComp.StatusMessage = $"Write failed: {writeErr}";
                    SendCriminalRecordsFromLocalCache(progUid, compUid, liveComp, false, liveComp.StatusMessage, actor);
                    return;
                }

                SyncWantedListDbFromCriminalDb(compUid, hostCopy);
                SyncLiveCriminalRecord(station, targetName, msgAction, newStatus, newReason, actorName, msgText, msgHistIdx);
                WriteLocalCache(compUid, hostCopy);

                liveComp.SelectedKey = targetKey;
                liveComp.StatusMessage = summary;
                _computer.SendProgramActionToast(progUid, summary, actor);
                SendCriminalRecordsFromLocalCache(progUid, compUid, liveComp, true, summary, actor);
                _stationApps.RefreshOpenWantedLists(writtenHostComp);
                RefreshOpenCriminalRecords(writtenHostComp, excludeProgramUid: progUid);
            },
            OnAborted = (_, reason) =>
            {
                if (!Exists(progUid) || !TryComp<CriminalRecordsProgramComponent>(progUid, out var liveComp))
                    return;
                liveComp.StatusMessage = $"Write aborted: {reason}";
                _computer.SendProgramActionToast(progUid, liveComp.StatusMessage, actor);
                SendCriminalRecordsFromLocalCache(progUid, compUid, liveComp, false, liveComp.StatusMessage, actor);
            }
        };

        if (_bandwidth.EnqueueRouterTransfer(router.Value, transfer))
        {
            ent.Comp.SelectedKey = msg.Key;
            ent.Comp.StatusMessage = "Uploading security record update...";
            SendCriminalRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, true, ent.Comp.StatusMessage, msg.Actor);
        }
        else
        {
            ent.Comp.StatusMessage = "Write failed: Network route rejected.";
            SendCriminalRecordsFromLocalCache(ent.Owner, compUid, ent.Comp, false, ent.Comp.StatusMessage, msg.Actor);
        }
    }

    private void SyncWantedListDbFromCriminalDb(EntityUid compUid, DatabaseVirtualFile criminalDb)
    {
        var wantedData = new Dictionary<string, string>();
        var idx = 0;
        foreach (var (k, v) in criminalDb.Data.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (!RecordsDbCodec.IsRecordRowKey(k, "crim_") || RecordsDbCodec.IsWaitingSlotValue(v))
                continue;
            if (!RecordsDbCodec.TryDecodeCriminalRecordRow(k, v, out var dto))
                continue;
            if (dto.Status == SecurityStatus.None && dto.History.Count == 0)
                continue;

            wantedData[$"rec_{idx++}"] = $"{dto.Name}\t{dto.JobTitle}\t{dto.Status}\t{dto.Reason}\t{dto.Initiator}";
        }

        var wantedFile = new DatabaseVirtualFile(wantedData)
        {
            Name = "wanted_list",
            Extension = "db",
            Directory = "/records/",
            TableName = "wanted_list",
            Size = Math.Max(128, wantedData.Count * 64)
        };
        _dataServer.TryWriteRecordCopyToHost(compUid, ServerProtocol.StationRecordsService, WantedListProgramComponent.CacheFilePath, wantedFile, out _, out _);
    }

    private void SyncLiveCriminalRecord(
        EntityUid station,
        string characterName,
        CriminalRecordsAction action,
        SecurityStatus newStatus,
        string newReason,
        string initiatorName,
        string rawText,
        int historyIndex)
    {
        if (station == EntityUid.Invalid)
            return;

        var recId = _stationRecords.GetRecordByName(station, characterName);
        if (recId == null)
            return;

        var key = new StationRecordKey(recId.Value, station);
        switch (action)
        {
            case CriminalRecordsAction.SetStatus:
                _criminalRecords.TryChangeStatus(key, newStatus, string.IsNullOrWhiteSpace(newReason) ? null : newReason, initiatorName);
                break;

            case CriminalRecordsAction.AddHistory:
                var safeHistoryNote = RecordsDbCodec.SanitizeField(rawText, MaxCrimeNoteLength);
                if (!string.IsNullOrWhiteSpace(safeHistoryNote))
                    _criminalRecords.TryAddHistory(key, safeHistoryNote, initiatorName);
                break;

            case CriminalRecordsAction.DeleteHistory:
                if (historyIndex >= 0)
                    _criminalRecords.TryDeleteHistory(key, (uint) historyIndex);
                break;
        }
    }

    private void SyncCriminalRecords(EntityUid progUid, EntityUid compUid, CriminalRecordsProgramComponent comp, EntityUid? actor)
    {
        if (_bandwidth.GetTransfersForProgram(progUid).Count > 0)
        {
            SendCriminalRecordsFromLocalCache(progUid, compUid, comp, true, "Criminal records sync already in progress...", actor);
            return;
        }

        var online = false;
        var statusMsg = string.Empty;
        var station = _station.GetOwningStation(compUid) ?? _station.GetStationsSet().FirstOrDefault();

        if (_dataServer.IsLocalServiceProvider(compUid, ServerProtocol.StationRecordsService) &&
            _dataServer.TryGetLocalRecordCopyFromHost(
                compUid,
                ServerProtocol.StationRecordsService,
                CriminalRecordsProgramComponent.CacheFilePath,
                station,
                out var localSrvUid,
                out _,
                out _))
        {
            var localName = _dataServer.GetServerDisplayName(localSrvUid);
            comp.StatusMessage = $"Synced from local {localName}.";
            SendCriminalRecordsFromLocalCache(progUid, compUid, comp, true, comp.StatusMessage, actor);
            return;
        }

        // Always register as a RecordSubscription listener so the router automatically binds
        // and notifies this program when connectivity or a DataServer later comes online.
        _router.SubscribeToService(compUid, progUid, NetworkConnectionType.RecordSubscription, "Criminal Records Subscription");

        if (_router.HasActiveNetworkCard(compUid) && _router.IsNetworkConnected(compUid))
        {
            var router = _router.FindNearestRouter(compUid);
            if (router != null &&
                _dataServer.TryGetLocalRecordCopyFromHost(
                    compUid,
                    ServerProtocol.StationRecordsService,
                    CriminalRecordsProgramComponent.CacheFilePath,
                    station,
                    out var srvCompUid,
                    out var serverCopy,
                    out _))
            {
                _router.EnsureRecordSubscription(compUid, srvCompUid, progUid, "Criminal Records Subscription");
                serverCopy.Size = serverCopy.CalculateRealSize(_proto);
                var serverName = _dataServer.GetServerDisplayName(srvCompUid);
                var pkt = BuildCriminalRecordsPacket(srvCompUid, compUid, serverCopy, $"Criminal Records [{serverName}]");
                var transfer = new QueuedRouterTransfer
                {
                    Protocol = pkt.Protocol,
                    TargetPath = CriminalRecordsProgramComponent.CacheFilePath,
                    Description = "Sync Criminal Records",
                    IsUpload = false,
                    SourceCompUid = srvCompUid,
                    TargetCompUid = compUid,
                    InitiatorProgramUid = progUid,
                    TotalBytes = Math.Max(64, serverCopy.Size),
                    PayloadFile = serverCopy,
                    PacketMetadata = pkt,
                    OnCompleted = _ =>
                    {
                        if (!Exists(progUid) || !TryComp<CriminalRecordsProgramComponent>(progUid, out var liveComp))
                            return;
                        WriteLocalCache(compUid, serverCopy);
                        liveComp.StatusMessage = $"Synced from {serverName}.";
                        SendCriminalRecordsFromLocalCache(progUid, compUid, liveComp, true, liveComp.StatusMessage, actor);
                    },
                    OnAborted = (_, reason) =>
                    {
                        if (!Exists(progUid) || !TryComp<CriminalRecordsProgramComponent>(progUid, out var liveComp))
                            return;
                        liveComp.StatusMessage = $"Sync failed ({reason}) — showing local cache.";
                        SendCriminalRecordsFromLocalCache(progUid, compUid, liveComp, false, liveComp.StatusMessage, actor);
                    }
                };

                if (_bandwidth.EnqueueRouterTransfer(router.Value, transfer))
                {
                    online = true;
                    statusMsg = $"Syncing security records from {serverName}...";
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
        SendCriminalRecordsFromLocalCache(progUid, compUid, comp, online, statusMsg, actor);
    }

    public void SendCriminalRecordsFromLocalCache(
        EntityUid progUid,
        EntityUid compUid,
        CriminalRecordsProgramComponent comp,
        bool online,
        string statusMsg,
        EntityUid? actor)
    {
        var isSoftwareLocked = TryComp<OxydComputerComponent>(compUid, out var oxydComp) && oxydComp.SoftwareLocked;
        if (_computer.IsHostLocked(compUid) || isSoftwareLocked)
        {
            if (_ui.HasUi(progUid, ProgramUiKey.Key))
            {
                _ui.SetUiState(progUid, ProgramUiKey.Key, new CriminalRecordsUiState(
                    online,
                    false,
                    "LOCKED — Swipe Security ID card to unlock.",
                    null,
                    string.Empty,
                    new List<CriminalRecordEntryDto>(),
                    isLocked: true));
            }
            return;
        }

        _fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs);

        var entries = new List<CriminalRecordEntryDto>();
        TimeSpan? ts = null;
        var station = _station.GetOwningStation(compUid) ?? _station.GetStationsSet().FirstOrDefault();
        var bioByName = BuildStationRecordBioLookup(compUid, station, driveUid, fs);

        if (driveUid != null && fs != null &&
            _fileSystem.TryGetFile<DatabaseVirtualFile>(driveUid.Value, CriminalRecordsProgramComponent.CacheFilePath, out var db, fs))
        {
            ts = db.LastModified;
            foreach (var (k, v) in db.Data.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (!RecordsDbCodec.IsRecordRowKey(k, "crim_") || RecordsDbCodec.IsWaitingSlotValue(v))
                    continue;
                if (RecordsDbCodec.TryDecodeCriminalRecordRow(k, v, out var dto))
                {
                    var (species, gender, age) = bioByName.TryGetValue(dto.Name, out var bio)
                        ? bio
                        : ("Human", "Epicene", 25);

                    entries.Add(new CriminalRecordEntryDto(
                        dto.Key,
                        dto.Name,
                        dto.JobTitle,
                        dto.Status,
                        dto.Reason,
                        dto.Initiator,
                        dto.History,
                        species,
                        gender,
                        age,
                        null,
                        dto.PhotoName));
                }
            }
        }

        entries.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        var selected = comp.SelectedKey;
        if (string.IsNullOrEmpty(selected) && entries.Count > 0)
            selected = entries[0].Key;

        // Only serialize the CharacterProfile for the currently selected entry.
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
                    entries[selIdx] = new CriminalRecordEntryDto(
                        sel.Key, sel.Name, sel.JobTitle, sel.Status, sel.Reason,
                        sel.Initiator, sel.History, sel.Species, sel.Gender, sel.Age, profile, sel.PhotoName);
                }
            }
        }

        var canEdit = online && CanModifyCriminalRecords(compUid, actor);

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
        {
            _ui.SetUiState(progUid, ProgramUiKey.Key, new CriminalRecordsUiState(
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
