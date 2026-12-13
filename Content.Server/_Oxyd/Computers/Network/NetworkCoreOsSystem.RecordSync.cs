using System.Globalization;
using System.Linq;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared.CriminalRecords;
using Content.Shared.CriminalRecords.Systems;
using Content.Shared.Forensics.Components;
using Content.Shared.GameTicking;
using Content.Shared.Roles;
using Content.Shared.Security;
using Content.Shared.StationRecords;
using Content.Shared.StationRecords.Events;

namespace Content.Server._Oxyd.Computers.Network;

public sealed partial class NetworkCoreOsSystem
{
    [SubscribeLocalEvent]
    private void OnPlayerSpawnComplete(PlayerSpawnCompleteEvent ev)
    {
        if (TerminatingOrDeleted(ev.Mob) || ev.Station == EntityUid.Invalid)
            return;

        var core = FindOperationalAutoSyncCore(ev.Station);
        if (core == null)
            return;

        var (coreProgEnt, coreCompUid, routerHostUid) = core.Value;
        var profile = ev.Profile;
        var name = !string.IsNullOrWhiteSpace(profile?.Name) ? profile.Name : MetaData(ev.Mob).EntityName;
        var age = profile?.Age ?? 25;
        var species = profile?.Species ?? "Human";
        var gender = profile?.Gender.ToString() ?? "Epicene";
        var jobProtoId = ev.JobId ?? string.Empty;
        var jobTitle = "Passenger";
        var jobIcon = "JobIconUnknown";
        uint? existingRecordId = null;

        if (!string.IsNullOrWhiteSpace(jobProtoId) && _proto.TryIndex<JobPrototype>(jobProtoId, out var jobProto))
        {
            jobTitle = jobProto.LocalizedName;
            jobIcon = jobProto.Icon;
        }

        var fingerprint = TryComp<FingerprintComponent>(ev.Mob, out var fp) ? fp.Fingerprint ?? string.Empty : string.Empty;
        var dna = TryComp<DnaComponent>(ev.Mob, out var dnaComp) ? dnaComp.DNA ?? string.Empty : string.Empty;

        var existingId = _records.GetRecordByName(ev.Station, name);
        if (existingId != null)
        {
            existingRecordId = existingId.Value;
            var key = new StationRecordKey(existingId.Value, ev.Station);
            if (_records.TryGetRecord(key, out GeneralStationRecord? gen))
            {
                name = gen.Name;
                jobTitle = gen.JobTitle;
                jobProtoId = gen.JobPrototype;
                jobIcon = gen.JobIcon;
                age = gen.Age;
                species = gen.Species;
                gender = gen.Gender.ToString();
                if (!string.IsNullOrEmpty(gen.Fingerprint))
                    fingerprint = gen.Fingerprint;
                if (!string.IsNullOrEmpty(gen.DNA))
                    dna = gen.DNA;
            }
        }

        var appended = AppendCrewEntryToDataServers(
            coreProgEnt,
            coreCompUid,
            routerHostUid,
            ev.Station,
            existingRecordId,
            name,
            jobTitle,
            jobProtoId,
            jobIcon,
            age,
            species,
            gender,
            fingerprint,
            dna,
            createIfMissing: false);

        if (appended)
        {
            coreProgEnt.Comp.AutoSyncCount++;
            coreProgEnt.Comp.LastSyncSummary = $"Auto-provisioned {name} ({jobTitle})";
            AppendSyncLog(coreProgEnt.Comp, $"[JOIN] Appended {name} ({jobTitle}) to DataServer records.");
            Dirty(coreProgEnt);
            UpdateCoreUi(coreProgEnt.Owner);
            NotifyOpenRecordProgramsUpdated(routerHostUid, includeManifest: true, includeStationRecords: true, includeCriminalRecords: true, includeWantedList: false);
        }
    }

    [SubscribeLocalEvent]
    private void OnGeneralRecordCreated(ref GeneralRecordCreatedEvent ev)
    {
        if (ev.Key.OriginStation == EntityUid.Invalid)
            return;

        var core = FindOperationalAutoSyncCore(ev.Key.OriginStation);
        if (core == null)
            return;

        var (coreProgEnt, coreCompUid, routerHostUid) = core.Value;
        var gen = ev.Record;

        var appended = AppendCrewEntryToDataServers(
            coreProgEnt,
            coreCompUid,
            routerHostUid,
            ev.Key.OriginStation,
            ev.Key.Id,
            gen.Name,
            gen.JobTitle,
            gen.JobPrototype,
            gen.JobIcon,
            gen.Age,
            gen.Species,
            gen.Gender.ToString(),
            gen.Fingerprint ?? string.Empty,
            gen.DNA ?? string.Empty,
            createIfMissing: false);

        if (appended)
        {
            coreProgEnt.Comp.AutoSyncCount++;
            coreProgEnt.Comp.LastSyncSummary = $"Auto-provisioned {gen.Name} ({gen.JobTitle})";
            AppendSyncLog(coreProgEnt.Comp, $"[RECORD] Appended {gen.Name} ({gen.JobTitle}) to DataServer records.");
            Dirty(coreProgEnt);
            UpdateCoreUi(coreProgEnt.Owner);
            NotifyOpenRecordProgramsUpdated(routerHostUid, includeManifest: true, includeStationRecords: true, includeCriminalRecords: true, includeWantedList: false);
        }
    }

    [SubscribeLocalEvent]
    private void OnRecordModified(ref RecordModifiedEvent ev)
    {
        var core = FindOperationalAutoSyncCore(ev.Key.OriginStation);
        if (core == null)
            return;

        if (!_records.TryGetRecord(ev.Key, out GeneralStationRecord? gen))
            return;

        var (coreProgEnt, _, routerHostUid) = core.Value;
        coreProgEnt.Comp.ProvisionedRecordNames[ev.Key.Id] = gen.Name;
        UpdateOrAppendRecordAcrossServers(
            coreProgEnt,
            routerHostUid,
            ev.Key.Id,
            gen,
            overwriteIfUntampered: true);

        AppendSyncLog(coreProgEnt.Comp, $"[SYNC] Updated record for {gen.Name} ({gen.JobTitle}).");
        Dirty(coreProgEnt);
        UpdateCoreUi(coreProgEnt.Owner);
        NotifyOpenRecordProgramsUpdated(routerHostUid, includeManifest: true, includeStationRecords: true, includeCriminalRecords: false, includeWantedList: false);
    }

    [SubscribeLocalEvent]
    private void OnCriminalRecordChanged(ref CriminalRecordChangedEvent ev)
    {
        var core = FindOperationalAutoSyncCore();
        if (core == null)
            return;

        var (coreProgEnt, _, routerHostUid) = core.Value;
        if (!_dataServer.TryGetCoreRecordDrive(routerHostUid, ServerProtocol.StationRecordsService, out var hostCompUid, out var driveUid, out var fs))
            return;

        if (!IsDataServerAutoSyncEnabled(hostCompUid))
            return;

        if (fs.Files.TryGetValue(CriminalRecordsProgramComponent.CacheFilePath, out var raw) &&
            raw is DatabaseVirtualFile crimDb &&
            (!crimDb.Data.TryGetValue("__tampered", out var tVal) || tVal != "1"))
        {
            var station = _station.GetOwningStation(routerHostUid) ?? _station.GetStationsSet().FirstOrDefault();
            if (station != EntityUid.Invalid)
            {
                foreach (var (recId, crim) in _records.GetRecordsOfType<CriminalRecord>(station))
                {
                    if (crim != ev.Record)
                        continue;

                    var key = new StationRecordKey(recId, station);
                    if (!_records.TryGetRecord(key, out GeneralStationRecord? gen))
                        break;

                    var hist = new List<CrimeHistoryEntryDto>();
                    for (var i = 0; i < crim.History.Count; i++)
                    {
                        var h = crim.History[i];
                        var ts = TimeSpan.FromSeconds(Math.Truncate(h.AddTime.TotalSeconds)).ToString(@"hh\:mm\:ss");
                        hist.Add(new CrimeHistoryEntryDto(i, ts, h.Crime, h.InitiatorName ?? string.Empty));
                    }

                    var targetKey = RecordsDbCodec.FindMatchingSlotKey(crimDb.Data, gen.Name, "crim_")
                                    ?? (coreProgEnt.Comp.ProvisionedSlotKeys.TryGetValue(recId, out var trackedKey) ? trackedKey : null)
                                    ?? RecordsDbCodec.AllocateRecordSlotKey(crimDb.Data);

                    crimDb.SetEntry(targetKey, RecordsDbCodec.EncodeCriminalRecordRow(
                        gen.Name,
                        gen.JobTitle,
                        crim.Status,
                        crim.Reason ?? string.Empty,
                        crim.InitiatorName ?? string.Empty,
                        hist));
                    crimDb.Size = Math.Max(128, crimDb.Data.Count * 96);
                    _fileSystem.TryWriteFile(driveUid.Value, crimDb, fs);
                    NotifyOpenRecordProgramsUpdated(routerHostUid, includeManifest: false, includeStationRecords: false, includeCriminalRecords: true, includeWantedList: true, explicitRecordsServerCompUid: hostCompUid);
                    break;
                }
            }
        }

        UpdateCoreUi(coreProgEnt.Owner);
    }

    [SubscribeLocalEvent]
    private void OnRecordRemoved(ref RecordRemovedEvent ev)
    {
        var core = FindOperationalAutoSyncCore(ev.Key.OriginStation);
        if (core == null)
            return;

        var (coreProgEnt, _, routerHostUid) = core.Value;
        var keySuffix = ev.Key.Id.ToString(CultureInfo.InvariantCulture);
        coreProgEnt.Comp.ProvisionedRecordNames.TryGetValue(ev.Key.Id, out var removedName);
        coreProgEnt.Comp.ProvisionedSlotKeys.TryGetValue(ev.Key.Id, out var trackedSlotKey);

        EntityUid? recServerComp = null;
        if (_dataServer.TryGetCoreRecordDrive(routerHostUid, ServerProtocol.StationRecordsService, out var recHostComp, out var recDrive, out var recFs) &&
            IsDataServerAutoSyncEnabled(recHostComp))
        {
            recServerComp = recHostComp;
            if (recFs.Files.TryGetValue(StationRecordsProgramComponent.CacheFilePath, out var rawSt) &&
                rawSt is DatabaseVirtualFile stDb &&
                (!stDb.Data.TryGetValue("__tampered", out var stTamp) || stTamp != "1"))
            {
                var stKey = !string.IsNullOrEmpty(removedName)
                    ? RecordsDbCodec.FindMatchingSlotKey(stDb.Data, removedName, "rec_")
                    : null;
                stKey ??= stDb.Data.ContainsKey($"rec_{keySuffix}") ? $"rec_{keySuffix}" : null;
                stKey ??= !string.IsNullOrEmpty(trackedSlotKey) && stDb.Data.ContainsKey(trackedSlotKey) ? trackedSlotKey : null;

                if (stKey != null && stDb.Data.TryGetValue(stKey, out var oldRow) && !RecordsDbCodec.IsWaitingSlotValue(oldRow))
                {
                    var cols = oldRow.Split('\t');
                    if (cols.Length > 0 && string.IsNullOrEmpty(removedName))
                        removedName = cols[0];

                    if (RecordsDbCodec.IsSlotKey(stKey))
                        stDb.SetEntry(stKey, RecordsDbCodec.WaitingSlotValue);
                    else
                        stDb.RemoveEntry(stKey);
                    _fileSystem.TryWriteFile(recDrive.Value, stDb, recFs);
                }
            }

            if (recFs.Files.TryGetValue(CriminalRecordsProgramComponent.CacheFilePath, out var rawCr) &&
                rawCr is DatabaseVirtualFile crDb &&
                (!crDb.Data.TryGetValue("__tampered", out var crTamp) || crTamp != "1"))
            {
                var crKey = !string.IsNullOrEmpty(removedName)
                    ? RecordsDbCodec.FindMatchingSlotKey(crDb.Data, removedName, "crim_")
                    : null;
                crKey ??= crDb.Data.ContainsKey($"crim_{keySuffix}") ? $"crim_{keySuffix}" : null;
                crKey ??= !string.IsNullOrEmpty(trackedSlotKey) && crDb.Data.ContainsKey(trackedSlotKey) ? trackedSlotKey : null;

                if (crKey != null && crDb.Data.TryGetValue(crKey, out var crVal) && !RecordsDbCodec.IsWaitingSlotValue(crVal))
                {
                    if (RecordsDbCodec.IsSlotKey(crKey))
                        crDb.SetEntry(crKey, RecordsDbCodec.WaitingSlotValue);
                    else
                        crDb.RemoveEntry(crKey);
                    _fileSystem.TryWriteFile(recDrive.Value, crDb, recFs);
                }
            }
        }

        EntityUid? manServerComp = null;
        if (!string.IsNullOrEmpty(removedName) &&
            _dataServer.TryGetCoreRecordDrive(routerHostUid, ServerProtocol.ManifestService, out var manHostComp, out var manDrive, out var manFs) &&
            IsDataServerAutoSyncEnabled(manHostComp) &&
            manFs.Files.TryGetValue(CrewManifestProgramComponent.CacheFilePath, out var rawMan) &&
            rawMan is DatabaseVirtualFile manDb &&
            (!manDb.Data.TryGetValue("__tampered", out var manTamp) || manTamp != "1"))
        {
            manServerComp = manHostComp;
            var keysToFree = manDb.Data
                .Where(kv => RecordsDbCodec.IsRecordRowKey(kv.Key, "row_") &&
                             !RecordsDbCodec.IsWaitingSlotValue(kv.Value) &&
                             kv.Value.StartsWith(removedName + "\t", StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv.Key)
                .ToList();
            if (keysToFree.Count > 0)
            {
                foreach (var k in keysToFree)
                {
                    if (RecordsDbCodec.IsSlotKey(k))
                        manDb.SetEntry(k, RecordsDbCodec.WaitingSlotValue);
                    else
                        manDb.RemoveEntry(k);
                }
                _fileSystem.TryWriteFile(manDrive.Value, manDb, manFs);
            }
        }

        coreProgEnt.Comp.ProvisionedRecordNames.Remove(ev.Key.Id);
        coreProgEnt.Comp.ProvisionedSlotKeys.Remove(ev.Key.Id);

        if (!string.IsNullOrEmpty(removedName))
        {
            AppendSyncLog(coreProgEnt.Comp, $"[DEPART] Freed record slot for {removedName}.");
            Dirty(coreProgEnt);
            UpdateCoreUi(coreProgEnt.Owner);
            NotifyOpenRecordProgramsUpdated(
                routerHostUid,
                includeManifest: true,
                includeStationRecords: true,
                includeCriminalRecords: true,
                includeWantedList: false,
                explicitManifestServerCompUid: manServerComp,
                explicitRecordsServerCompUid: recServerComp);
        }
    }

    private void NotifyOpenRecordProgramsUpdated(
        EntityUid routerHostUid,
        bool includeManifest,
        bool includeStationRecords,
        bool includeCriminalRecords,
        bool includeWantedList,
        EntityUid? explicitManifestServerCompUid = null,
        EntityUid? explicitRecordsServerCompUid = null)
    {
        if (includeManifest)
        {
            var manServer = explicitManifestServerCompUid;
            if (manServer == null &&
                _dataServer.TryGetCoreRecordDrive(routerHostUid, ServerProtocol.ManifestService, out var resolvedMan, out _, out _))
            {
                manServer = resolvedMan;
            }

            if (manServer is { Valid: true } validMan)
                _stationApps.RefreshOpenCrewManifests(validMan);
        }

        if (includeStationRecords || includeCriminalRecords || includeWantedList)
        {
            var recServer = explicitRecordsServerCompUid;
            if (recServer == null &&
                _dataServer.TryGetCoreRecordDrive(routerHostUid, ServerProtocol.StationRecordsService, out var resolvedRec, out _, out _))
            {
                recServer = resolvedRec;
            }

            if (recServer is { Valid: true } validRec)
            {
                if (includeStationRecords)
                    _recordsPrograms.RefreshOpenStationRecords(validRec);
                if (includeCriminalRecords)
                    _recordsPrograms.RefreshOpenCriminalRecords(validRec);
                if (includeWantedList)
                    _stationApps.RefreshOpenWantedLists(validRec);
            }
        }
    }

    private bool IsDataServerAutoSyncEnabled(EntityUid hostCompUid)
    {
        return !_dataServer.TryGetDataServer(hostCompUid, out var srv) || srv.Comp.AutoSyncRecords;
    }

    public int ForceResyncStationRecordsForDataServer(EntityUid dataServerCompUid)
    {
        var station = _station.GetOwningStation(dataServerCompUid) ?? _station.GetStationsSet().FirstOrDefault();
        if (station == EntityUid.Invalid)
            return 0;

        var core = FindOperationalAutoSyncCore(station);
        if (core != null)
        {
            var (coreProgEnt, coreCompUid, _) = core.Value;
            var synced = SyncAllStationRecordsToDataServers(coreProgEnt, coreCompUid, station, respectDataServerToggle: false);
            if (synced > 0)
            {
                coreProgEnt.Comp.LastSyncSummary = $"Data Server manual resync ({synced} new entries provisioned).";
                AppendSyncLog(coreProgEnt.Comp, coreProgEnt.Comp.LastSyncSummary);
                Dirty(coreProgEnt);
                UpdateCoreUi(coreProgEnt.Owner);
                NotifyOpenRecordProgramsUpdated(
                    coreCompUid,
                    includeManifest: true,
                    includeStationRecords: true,
                    includeCriminalRecords: true,
                    includeWantedList: false,
                    explicitManifestServerCompUid: dataServerCompUid,
                    explicitRecordsServerCompUid: dataServerCompUid);
            }
            return synced;
        }

        return 0;
    }

    public int SyncAllStationRecordsToDataServers(Entity<NetworkCoreOsProgramComponent> coreProgEnt, EntityUid coreCompUid, EntityUid station, bool respectDataServerToggle = true)
    {
        if (station == EntityUid.Invalid)
            return 0;

        var routerHostUid = _computerQuery.TryComp(coreCompUid, out var comp) && comp.HostMachine is { } hm ? hm : coreCompUid;
        var added = 0;

        foreach (var (recId, gen) in _records.GetRecordsOfType<GeneralStationRecord>(station))
        {
            if (AppendCrewEntryToDataServers(
                coreProgEnt,
                coreCompUid,
                routerHostUid,
                station,
                recId,
                gen.Name,
                gen.JobTitle,
                gen.JobPrototype,
                gen.JobIcon,
                gen.Age,
                gen.Species,
                gen.Gender.ToString(),
                gen.Fingerprint ?? string.Empty,
                gen.DNA ?? string.Empty,
                createIfMissing: true,
                respectDataServerToggle: respectDataServerToggle))
            {
                added++;
            }
        }

        return added;
    }

    private bool AppendCrewEntryToDataServers(
        Entity<NetworkCoreOsProgramComponent> coreProgEnt,
        EntityUid coreCompUid,
        EntityUid routerHostUid,
        EntityUid station,
        uint? recordId,
        string name,
        string jobTitle,
        string jobProto,
        string jobIcon,
        int age,
        string species,
        string gender,
        string fingerprint,
        string dna,
        bool createIfMissing = false,
        bool respectDataServerToggle = true)
    {
        var anyAppended = false;
        var stationName = Exists(station) ? MetaData(station).EntityName : "Unknown Station";

        if (_dataServer.TryGetCoreRecordDrive(routerHostUid, ServerProtocol.ManifestService, out var manHostComp, out var manDrive, out var manFs) &&
            (!respectDataServerToggle || IsDataServerAutoSyncEnabled(manHostComp)) &&
            TryGetOrOptionallyInitDb(manHostComp, manDrive.Value, manFs, CrewManifestProgramComponent.CacheFilePath, "crew_manifest", "/records/", "crew_manifest", createIfMissing, out var manifestDb))
        {
            if (!manifestDb.Data.ContainsKey("__station"))
                manifestDb.SetEntry("__station", stationName);

            var existingManKey = RecordsDbCodec.FindMatchingSlotKey(manifestDb.Data, name, "row_");
            if (existingManKey == null)
            {
                var slotKey = RecordsDbCodec.AllocateRecordSlotKey(manifestDb.Data);
                manifestDb.SetEntry(slotKey, $"{RecordsDbCodec.SanitizeField(name)}\t{RecordsDbCodec.SanitizeField(jobTitle)}\t{RecordsDbCodec.SanitizeField(jobProto)}\t{RecordsDbCodec.SanitizeField(jobIcon)}");
                manifestDb.RemoveEntry("__source_hash");
                manifestDb.Size = Math.Max(128, manifestDb.Data.Count * 64);
                if (_fileSystem.TryWriteFile(manDrive.Value, manifestDb, manFs))
                {
                    anyAppended = true;
                    EmitCoreSyncPacket(coreCompUid, manHostComp, CrewManifestProgramComponent.CacheFilePath, $"APPEND MANIFEST: {name} ({jobTitle})", name, jobTitle);
                }
            }
        }

        if (_dataServer.TryGetCoreRecordDrive(routerHostUid, ServerProtocol.StationRecordsService, out var recHostComp, out var recDrive, out var recFs) &&
            (!respectDataServerToggle || IsDataServerAutoSyncEnabled(recHostComp)))
        {
            if (TryGetOrOptionallyInitDb(recHostComp, recDrive.Value, recFs, StationRecordsProgramComponent.CacheFilePath, "station_records", "/records/", "station_records", createIfMissing, out var stDb))
            {
                if (!stDb.Data.ContainsKey("__station"))
                    stDb.SetEntry("__station", stationName);

                var existingRecKey = RecordsDbCodec.FindMatchingSlotKey(stDb.Data, name, "rec_");
                if (recordId.HasValue && existingRecKey == null && stDb.Data.ContainsKey($"rec_{recordId.Value.ToString(CultureInfo.InvariantCulture)}"))
                    existingRecKey = $"rec_{recordId.Value.ToString(CultureInfo.InvariantCulture)}";

                if (existingRecKey == null)
                {
                    var slotKey = RecordsDbCodec.AllocateRecordSlotKey(stDb.Data);
                    stDb.SetEntry(slotKey, RecordsDbCodec.EncodeStationRecordRow(
                        name, jobTitle, jobProto, jobIcon, age, species, gender, fingerprint, dna));
                    stDb.RemoveEntry("__source_hash");
                    stDb.Size = Math.Max(128, stDb.Data.Count * 96);
                    if (_fileSystem.TryWriteFile(recDrive.Value, stDb, recFs))
                    {
                        anyAppended = true;
                        EmitCoreSyncPacket(coreCompUid, recHostComp, StationRecordsProgramComponent.CacheFilePath, $"APPEND RECORD: {name} ({jobTitle})", name, jobTitle);
                    }

                    if (recordId.HasValue)
                    {
                        coreProgEnt.Comp.ProvisionedRecordNames[recordId.Value] = name;
                        coreProgEnt.Comp.ProvisionedSlotKeys[recordId.Value] = slotKey;
                    }
                }
                else if (recordId.HasValue)
                {
                    coreProgEnt.Comp.ProvisionedRecordNames[recordId.Value] = name;
                    coreProgEnt.Comp.ProvisionedSlotKeys[recordId.Value] = existingRecKey;
                }
            }

            if (TryGetOrOptionallyInitDb(recHostComp, recDrive.Value, recFs, CriminalRecordsProgramComponent.CacheFilePath, "criminal_records", "/records/", "criminal_records", createIfMissing, out var crimDb))
            {
                var existingCrimKey = RecordsDbCodec.FindMatchingSlotKey(crimDb.Data, name, "crim_");
                if (recordId.HasValue && existingCrimKey == null && crimDb.Data.ContainsKey($"crim_{recordId.Value.ToString(CultureInfo.InvariantCulture)}"))
                    existingCrimKey = $"crim_{recordId.Value.ToString(CultureInfo.InvariantCulture)}";

                if (existingCrimKey == null)
                {
                    var slotKey = RecordsDbCodec.AllocateRecordSlotKey(crimDb.Data);
                    var initialStatus = SecurityStatus.None;
                    var initialReason = string.Empty;
                    var initialInit = string.Empty;
                    var initialHist = new List<CrimeHistoryEntryDto>();
                    if (recordId.HasValue && _records.TryGetRecord(new StationRecordKey(recordId.Value, station), out CriminalRecord? liveCrim))
                    {
                        initialStatus = liveCrim.Status;
                        initialReason = liveCrim.Reason ?? string.Empty;
                        initialInit = liveCrim.InitiatorName ?? string.Empty;
                    }

                    crimDb.SetEntry(slotKey, RecordsDbCodec.EncodeCriminalRecordRow(
                        name, jobTitle, initialStatus, initialReason, initialInit, initialHist));
                    crimDb.RemoveEntry("__source_hash");
                    crimDb.Size = Math.Max(128, crimDb.Data.Count * 96);
                    if (_fileSystem.TryWriteFile(recDrive.Value, crimDb, recFs))
                    {
                        anyAppended = true;
                        EmitCoreSyncPacket(coreCompUid, recHostComp, CriminalRecordsProgramComponent.CacheFilePath, $"APPEND CRIMINAL: {name} [{initialStatus}]", name, initialStatus.ToString());
                    }
                }
            }
        }

        return anyAppended;
    }

    private void UpdateOrAppendRecordAcrossServers(
        Entity<NetworkCoreOsProgramComponent> coreProgEnt,
        EntityUid routerHostUid,
        uint recordId,
        GeneralStationRecord gen,
        bool overwriteIfUntampered)
    {
        if (_dataServer.TryGetCoreRecordDrive(routerHostUid, ServerProtocol.StationRecordsService, out var recHostComp, out var recDrive, out var recFs) &&
            IsDataServerAutoSyncEnabled(recHostComp) &&
            TryGetOrOptionallyInitDb(recHostComp, recDrive.Value, recFs, StationRecordsProgramComponent.CacheFilePath, "station_records", "/records/", "station_records", createIfMissing: false, out var stDb))
        {
            var isTampered = stDb.Data.TryGetValue("__tampered", out var tVal) && tVal == "1";
            var existingKey = RecordsDbCodec.FindMatchingSlotKey(stDb.Data, gen.Name, "rec_");
            if (existingKey == null && stDb.Data.ContainsKey($"rec_{recordId.ToString(CultureInfo.InvariantCulture)}"))
                existingKey = $"rec_{recordId.ToString(CultureInfo.InvariantCulture)}";

            if (!isTampered && (overwriteIfUntampered || existingKey == null))
            {
                var targetKey = existingKey ?? RecordsDbCodec.AllocateRecordSlotKey(stDb.Data);
                stDb.SetEntry(targetKey, RecordsDbCodec.EncodeStationRecordRow(
                    gen.Name, gen.JobTitle, gen.JobPrototype, gen.JobIcon,
                    gen.Age, gen.Species, gen.Gender.ToString(),
                    gen.Fingerprint ?? string.Empty, gen.DNA ?? string.Empty));
                stDb.RemoveEntry("__source_hash");
                stDb.Size = Math.Max(128, stDb.Data.Count * 96);
                _fileSystem.TryWriteFile(recDrive.Value, stDb, recFs);
                coreProgEnt.Comp.ProvisionedSlotKeys[recordId] = targetKey;
            }
        }

        if (_dataServer.TryGetCoreRecordDrive(routerHostUid, ServerProtocol.ManifestService, out var manHostComp, out var manDrive, out var manFs) &&
            IsDataServerAutoSyncEnabled(manHostComp) &&
            TryGetOrOptionallyInitDb(manHostComp, manDrive.Value, manFs, CrewManifestProgramComponent.CacheFilePath, "crew_manifest", "/records/", "crew_manifest", createIfMissing: false, out var manDb))
        {
            var isTampered = manDb.Data.TryGetValue("__tampered", out var tVal) && tVal == "1";
            if (!isTampered)
            {
                var existingKey = RecordsDbCodec.FindMatchingSlotKey(manDb.Data, gen.Name, "row_");
                var key = existingKey ?? RecordsDbCodec.AllocateRecordSlotKey(manDb.Data);
                manDb.SetEntry(key, $"{RecordsDbCodec.SanitizeField(gen.Name)}\t{RecordsDbCodec.SanitizeField(gen.JobTitle)}\t{RecordsDbCodec.SanitizeField(gen.JobPrototype)}\t{RecordsDbCodec.SanitizeField(gen.JobIcon)}");
                manDb.RemoveEntry("__source_hash");
                manDb.Size = Math.Max(128, manDb.Data.Count * 64);
                _fileSystem.TryWriteFile(manDrive.Value, manDb, manFs);
            }
        }
    }

    private bool TryGetOrOptionallyInitDb(
        EntityUid hostCompUid,
        EntityUid driveUid,
        FileSystemComponent fs,
        string path,
        string name,
        string dir,
        string tableName,
        bool createIfMissing,
        out DatabaseVirtualFile db)
    {
        if (_fileSystem.TryGetFile<DatabaseVirtualFile>(driveUid, path, out var existing, fs))
        {
            db = (DatabaseVirtualFile) existing.Clone();
            return true;
        }

        if (!createIfMissing &&
            _dataServer.TryGetDataServer(hostCompUid, out var srv) &&
            srv.Comp.RecordSlotsPrefilled)
        {
            db = default!;
            return false;
        }

        db = new DatabaseVirtualFile
        {
            Name = name,
            Extension = "db",
            Directory = dir,
            TableName = tableName,
            Size = 128
        };
        RecordsDbCodec.EnsurePrefilledSlots(db);
        return true;
    }

    private void EmitCoreSyncPacket(EntityUid coreCompUid, EntityUid hostCompUid, string filePath, string summary, string entryKey, string entryVal)
    {
        var pkt = new NetworkDataPacket
        {
            PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            SourceAddress = _router.EnsureDeviceGuid(coreCompUid),
            TargetAddress = _router.EnsureDeviceGuid(hostCompUid),
            Protocol = "TCP/CORESYNC",
            PayloadSummary = summary,
            RawPayload = $"{entryKey}={entryVal}",
            IsPlayerRelevant = true,
            IsEditable = false,
            FilePath = filePath,
            ByteSize = 192,
            Timestamp = _timing.CurTime
        };

        _router.RecordAndValidatePacket(coreCompUid, hostCompUid, pkt);
    }

    private (Entity<NetworkCoreOsProgramComponent> Prog, EntityUid CompUid, EntityUid RouterHostUid)? FindOperationalAutoSyncCore(EntityUid? station = null)
    {
        (Entity<NetworkCoreOsProgramComponent> Prog, EntityUid CompUid, EntityUid RouterHostUid)? fallback = null;
        var query = EntityQueryEnumerator<NetworkCoreOsProgramComponent, ProgramComponent>();
        while (query.MoveNext(out var progUid, out var coreComp, out var prog))
        {
            if (!coreComp.AutoSyncRecords || prog.Computer is not { } compUid)
                continue;

            if (!_computerQuery.TryComp(compUid, out var oxyd) || !oxyd.IsBooted)
                continue;

            var hostUid = oxyd.HostMachine is { } hm && Exists(hm) ? hm : compUid;
            var candidate = ((progUid, coreComp), compUid, hostUid);

            if (station == null || station == EntityUid.Invalid)
                return candidate;

            if (_station.GetOwningStation(hostUid) == station)
                return candidate;

            fallback ??= candidate;
        }

        return fallback;
    }
}
