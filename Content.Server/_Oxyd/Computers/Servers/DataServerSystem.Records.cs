using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Text;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared.CriminalRecords;
using Content.Shared.Ghost.Components;
using Content.Shared.Humanoid;
using Content.Shared.Mind.Components;
using Content.Shared.Security;
using Content.Shared.StationRecords;
using Robust.Shared.Map;
using Robust.Shared.Player;

namespace Content.Server._Oxyd.Computers.Servers;

public sealed partial class DataServerSystem
{
    public void EnsureInitialRecordSlotsPrefilled(EntityUid uid, DataServerComponent? srv = null)
    {
        if (!_serverQuery.Resolve(uid, ref srv, false) || srv.RecordSlotsPrefilled || !srv.AutoSyncRecords)
            return;

        var driveUid = GetServerDrive(uid, out var fs);
        if (driveUid == null || fs == null)
            return;

        var station = _station.GetOwningStation(uid)
                      ?? (Transform(uid).GridUid is { } uidGrid ? _station.GetOwningStation(uidGrid) : null)
                      ?? _station.GetStationsSet().FirstOrDefault();
        var targets = new (string Path, string TableName, string Name)[]
        {
            (CrewManifestProgramComponent.CacheFilePath, "crew_manifest", "crew_manifest"),
            (StationRecordsProgramComponent.CacheFilePath, "station_records", "station_records"),
            (CriminalRecordsProgramComponent.CacheFilePath, "criminal_records", "criminal_records")
        };

        foreach (var (path, tableName, fileName) in targets)
        {
            if (fs.Files.ContainsKey(path))
                continue;

            var liveHash = "EMPTY";
            var data = station != EntityUid.Invalid
                ? BuildLiveRecordSnapshot(path, station, out liveHash, out _, out _, out _)
                : null;
            if (string.IsNullOrEmpty(liveHash))
                liveHash = "EMPTY";

            data ??= new Dictionary<string, string>();
            var db = new DatabaseVirtualFile(data)
            {
                Name = fileName,
                Extension = "db",
                Directory = "/records/",
                TableName = tableName
            };
            RecordsDbCodec.EnsurePrefilledSlots(db, srv.PrefilledRecordSlots);
            db.SetEntry("__source_hash", liveHash);
            db.Size = Math.Max(128, db.Data.Count * 48);
            _fileSystem.TryWriteFile(driveUid.Value, db, fs);
        }

        srv.RecordSlotsPrefilled = true;
    }

    /// <summary>
    /// Resolves the online computer-backed network handler (protocol-matching DataServer computer,
    /// general DataServer computer, or operational StationNetworkRouter computer)
    /// that serves local VFS copies of station databases.
    /// </summary>
    public bool TryFindRecordHostComputer(
        EntityUid originCompUid,
        ServerProtocol protocol,
        string filePath,
        out EntityUid hostUid,
        out EntityUid hostCompUid,
        [NotNullWhen(true)] out EntityUid? hostDriveUid,
        [NotNullWhen(true)] out FileSystemComponent? hostFs,
        out string error)
    {
        return TryFindRecordHostComputer(originCompUid, protocol.ToProtocolId(), filePath, out hostUid, out hostCompUid, out hostDriveUid, out hostFs, out error);
    }

    public bool TryFindRecordHostComputer(
        EntityUid originCompUid,
        string serviceProtocol,
        string filePath,
        out EntityUid hostUid,
        out EntityUid hostCompUid,
        [NotNullWhen(true)] out EntityUid? hostDriveUid,
        [NotNullWhen(true)] out FileSystemComponent? hostFs,
        out string error)
    {
        hostUid = EntityUid.Invalid;
        hostCompUid = EntityUid.Invalid;
        hostDriveUid = null;
        hostFs = null;
        error = string.Empty;

        if (!string.IsNullOrEmpty(serviceProtocol) &&
            TryGetDataServer(originCompUid, out var selfDs) &&
            selfDs.Comp.ServerProtocols.Contains(serviceProtocol) &&
            _fileSystem.TryFindFileSystem(selfDs.Owner, out var selfDrive, out var selfFs))
        {
            EnsureInitialRecordSlotsPrefilled(selfDs.Owner, selfDs.Comp);
            if (!HasRequiredAppsForService(selfFs, serviceProtocol))
            {
                error = $"Service '{serviceProtocol}' on {GetServerDisplayName(selfDs.Owner)} is missing required application(s).";
                return false;
            }

            hostUid = selfDs.Owner;
            hostCompUid = _router.UnwrapComputerEntity(selfDs.Owner);
            hostDriveUid = selfDrive;
            hostFs = selfFs;
            return true;
        }

        if (!_router.HasActiveNetworkCard(originCompUid))
        {
            error = "No active network card installed.";
            return false;
        }

        var originGuid = _router.EnsureDeviceGuid(originCompUid);
        if (_router.IsGuidBlacklisted(originCompUid, originGuid))
        {
            error = "Station network router unreachable or blacklisted.";
            return false;
        }

        var router = _router.FindNearestRouter(originCompUid);

        // If the active router computer itself has a tampered local override for this file, it serves its own copy!
        if (router != null &&
            _fileSystem.TryFindFileSystem(router.Value.Owner, out var rDrive, out var rFs) &&
            rFs.Files.TryGetValue(filePath, out var rRaw) &&
            rRaw is DatabaseVirtualFile rDb &&
            rDb.Data.TryGetValue("__tampered", out var rTamp) &&
            rTamp == "1")
        {
            hostUid = router.Value.Owner;
            hostCompUid = _router.UnwrapComputerEntity(router.Value.Owner);
            hostDriveUid = rDrive;
            hostFs = rFs;
            return true;
        }

        if (_router.IsNetworkConnected(originCompUid))
        {
            // 1. Prefer an online real DataServer computer tagged with this service protocol.
            //    Unique network services must resolve unambiguously via network DNS.
            string? missingAppServerName = null;
            if (!string.IsNullOrEmpty(serviceProtocol))
            {
                var isUniqueSvc = _router.IsUniqueNetworkService(serviceProtocol);
                var resolvedGuid = isUniqueSvc ? _router.ResolveDns(originCompUid, serviceProtocol) : null;
                if (!isUniqueSvc || !string.IsNullOrEmpty(resolvedGuid))
                {
                    foreach (var (uid, srvComp) in _router.GetReachableDevicesByTagWithComp<DataServerComponent>(originCompUid, serviceProtocol))
                    {
                        var cUid = _router.UnwrapComputerEntity(uid);
                        if (cUid == originCompUid)
                            continue;

                        if (isUniqueSvc &&
                            !string.Equals(_router.EnsureDeviceGuid(cUid), resolvedGuid, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        EnsureInitialRecordSlotsPrefilled(uid, srvComp);

                        if (!_fileSystem.TryFindFileSystem(uid, out var dUid, out var fsComp))
                            continue;

                        if (!HasRequiredAppsForService(fsComp, serviceProtocol))
                        {
                            missingAppServerName ??= GetServerDisplayName(uid);
                            continue;
                        }

                        hostUid = uid;
                        hostCompUid = cUid;
                        hostDriveUid = dUid;
                        hostFs = fsComp;
                        return true;
                    }
                }
            }

            if (missingAppServerName != null)
            {
                error = $"Service '{serviceProtocol}' on {missingAppServerName} is missing required application(s).";
                return false;
            }

            // 2. Any online real DataServer computer with an HDD.
            foreach (var (uid, srvComp) in _router.GetReachableDevicesWithComp<DataServerComponent>(originCompUid))
            {
                var cUid = _router.UnwrapComputerEntity(uid);
                if (cUid == originCompUid)
                    continue;

                EnsureInitialRecordSlotsPrefilled(uid, srvComp);

                if (!_fileSystem.TryFindFileSystem(uid, out var dUid, out var fsComp))
                    continue;

                hostUid = uid;
                hostCompUid = cUid;
                hostDriveUid = dUid;
                hostFs = fsComp;
                return true;
            }

            // 3. Operational real StationNetworkRouter computer acting as local network file handler!
            if (router != null &&
                _fileSystem.TryFindFileSystem(router.Value.Owner, out var routerDrive, out var routerFs))
            {
                hostUid = router.Value.Owner;
                hostCompUid = _router.UnwrapComputerEntity(router.Value.Owner);
                hostDriveUid = routerDrive;
                hostFs = routerFs;
                return true;
            }
        }
        else
        {
            error = "Station network router unreachable or blacklisted.";
            return false;
        }

        error = "No online Data Server or Router computer reachable on station network.";
        return false;
    }

    /// <summary>
    /// Retrieves a clone of the local record database stored on the network server/router computer's own HDD.
    /// Seeds the server/router computer's local copy from live station records on first access (or when live
    /// station records change and the host's local copy has not been manually edited/tampered).
    /// Always serves from the host computer's local VFS copy.
    /// </summary>
    public bool TryGetLocalRecordCopyFromHost(
        EntityUid originCompUid,
        ServerProtocol protocol,
        string filePath,
        EntityUid station,
        out EntityUid hostCompUid,
        [NotNullWhen(true)] out DatabaseVirtualFile? localCopy,
        out string error)
    {
        return TryGetLocalRecordCopyFromHost(originCompUid, protocol.ToProtocolId(), filePath, station, out hostCompUid, out localCopy, out error);
    }

    public bool TryGetLocalRecordCopyFromHost(
        EntityUid originCompUid,
        string serviceProtocol,
        string filePath,
        EntityUid station,
        out EntityUid hostCompUid,
        [NotNullWhen(true)] out DatabaseVirtualFile? localCopy,
        out string error)
    {
        hostCompUid = EntityUid.Invalid;
        localCopy = null;

        if (!TryFindRecordHostComputer(originCompUid, serviceProtocol, filePath, out _, out hostCompUid, out var hostDriveUid, out var hostFs, out error))
            return false;

        var effectiveStation = station;
        if (effectiveStation == EntityUid.Invalid)
        {
            effectiveStation = _station.GetOwningStation(hostCompUid)
                               ?? (Transform(hostCompUid).GridUid is { } hostGrid ? _station.GetOwningStation(hostGrid) : null)
                               ?? _station.GetOwningStation(originCompUid)
                               ?? (Transform(originCompUid).GridUid is { } origGrid ? _station.GetOwningStation(origGrid) : null)
                               ?? _station.GetStationsSet().FirstOrDefault();
        }

        if (hostFs.Files.TryGetValue(filePath, out var existingRaw) && existingRaw is DatabaseVirtualFile existingDb)
        {
            var isTampered = existingDb.Data.TryGetValue("__tampered", out var tVal) && tVal == "1";
            var hasSourceHash = existingDb.Data.TryGetValue("__source_hash", out var prevHash);

            // Fast path: preserve tampered or manually created local copies without running an expensive
            // full-world humanoid/record snapshot scan.
            if (isTampered || !hasSourceHash)
            {
                localCopy = (DatabaseVirtualFile) existingDb.Clone();
                return true;
            }

            var liveSnapshot = BuildLiveRecordSnapshot(filePath, effectiveStation, out var liveHash, out var tableName, out var dir, out var name);
            if (prevHash == liveHash || liveSnapshot == null)
            {
                localCopy = (DatabaseVirtualFile) existingDb.Clone();
                return true;
            }

            // Station records updated naturally on an untampered seeded file -> refresh the host computer's local copy.
            var refreshed = new DatabaseVirtualFile(liveSnapshot)
            {
                Name = name,
                Extension = "db",
                Directory = dir,
                TableName = tableName,
                Size = Math.Max(128, liveSnapshot.Count * 64)
            };
            RecordsDbCodec.EnsurePrefilledSlots(refreshed);
            refreshed.SetEntry("__source_hash", liveHash);
            _fileSystem.TryWriteFile(hostDriveUid.Value, refreshed, hostFs);
            localCopy = (DatabaseVirtualFile) refreshed.Clone();
            return true;
        }

        // Respect deletions of prefilled DataServer /records/*.db files once initial prefill has completed.
        if (TryGetDataServer(hostCompUid, out var hostSrv) &&
            hostSrv.Comp.RecordSlotsPrefilled &&
            (filePath.Equals(CrewManifestProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase) ||
             filePath.Equals(StationRecordsProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase) ||
             filePath.Equals(CriminalRecordsProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase)))
        {
            error = $"Record database '{filePath}' not found on server.";
            return false;
        }

        // First access on this server/router computer: materialize its local VFS copy on its HDD!
        var seedSnapshot = BuildLiveRecordSnapshot(filePath, effectiveStation, out var seedHash, out var seedTableName, out var seedDir, out var seedName);
        var seedData = seedSnapshot ?? new Dictionary<string, string>();
        if (!string.IsNullOrEmpty(seedHash))
            seedData["__source_hash"] = seedHash;

        var created = new DatabaseVirtualFile(seedData)
        {
            Name = seedName,
            Extension = "db",
            Directory = seedDir,
            TableName = seedTableName,
            Size = Math.Max(128, seedData.Count * 64)
        };
        _fileSystem.TryWriteFile(hostDriveUid.Value, created, hostFs);
        localCopy = (DatabaseVirtualFile) created.Clone();
        return true;
    }

    private Dictionary<string, string>? BuildLiveRecordSnapshot(
        string filePath,
        EntityUid station,
        out string sourceHash,
        out string tableName,
        out string dir,
        out string name)
    {
        sourceHash = string.Empty;
        tableName = "records";
        dir = "/records/";
        name = "records";

        if (filePath.Equals(CrewManifestProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
        {
            tableName = "crew_manifest";
            dir = "/records/";
            name = "crew_manifest";

            if (station == EntityUid.Invalid)
                return null;

            var (stName, liveEntries) = _crewManifest.GetCrewManifest(station);
            if (string.IsNullOrWhiteSpace(stName) && Exists(station))
                stName = MetaData(station).EntityName;

            var data = new Dictionary<string, string> { ["__station"] = stName };
            var sb = new StringBuilder(stName);
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rows = new List<string>();

            if (liveEntries?.Entries != null)
            {
                foreach (var entry in liveEntries.Entries)
                {
                    if (string.IsNullOrWhiteSpace(entry.Name) || !seenNames.Add(entry.Name))
                        continue;

                    var row = $"{RecordsDbCodec.SanitizeField(entry.Name)}\t{RecordsDbCodec.SanitizeField(entry.JobTitle)}\t{RecordsDbCodec.SanitizeField(entry.JobPrototype)}\t{RecordsDbCodec.SanitizeField(entry.JobIcon)}";
                    rows.Add(row);
                }
            }

            foreach (var (_, gen) in _records.GetRecordsOfType<GeneralStationRecord>(station).OrderBy(r => r.Item1))
            {
                if (string.IsNullOrWhiteSpace(gen.Name) || !seenNames.Add(gen.Name))
                    continue;

                var row = $"{RecordsDbCodec.SanitizeField(gen.Name)}\t{RecordsDbCodec.SanitizeField(gen.JobTitle)}\t{RecordsDbCodec.SanitizeField(gen.JobPrototype)}\t{RecordsDbCodec.SanitizeField(gen.JobIcon)}";
                rows.Add(row);
            }

            // Also include living player/mind-inhabited or ID-carrying crew physically present on the station
            // (handles dev/sandbox spawns where StationRecords did not formally register the character).
            MapId? stationMap = null;
            if (TryComp<Content.Shared.Station.Components.StationDataComponent>(station, out var stData))
            {
                foreach (var stGrid in stData.Grids)
                {
                    if (Exists(stGrid))
                    {
                        stationMap = Transform(stGrid).MapID;
                        break;
                    }
                }
            }

            var mobQuery = EntityQueryEnumerator<HumanoidProfileComponent, MetaDataComponent>();
            while (mobQuery.MoveNext(out var mobUid, out _, out var mobMeta))
            {
                if (TerminatingOrDeleted(mobUid) || HasComp<GhostComponent>(mobUid))
                    continue;

                var mobStation = _station.GetOwningStation(mobUid);
                if (mobStation != null && mobStation != station)
                    continue;
                if (mobStation == null && (stationMap == null || Transform(mobUid).MapID != stationMap.Value))
                    continue;

                var hasMindOrActor = (TryComp<MindContainerComponent>(mobUid, out var mind) && mind.HasMind) ||
                                     HasComp<ActorComponent>(mobUid);
                var hasCard = _idCard.TryFindIdCard(mobUid, out var cardEnt) &&
                              !string.IsNullOrWhiteSpace(cardEnt.Value.Comp.FullName);
                if (!hasMindOrActor && !hasCard)
                    continue;

                var personName = hasCard ? cardEnt!.Value.Comp.FullName! : mobMeta.EntityName;
                if (string.IsNullOrWhiteSpace(personName) || !seenNames.Add(personName))
                    continue;

                var jobTitle = hasCard && !string.IsNullOrWhiteSpace(cardEnt!.Value.Comp.LocalizedJobTitle)
                    ? cardEnt.Value.Comp.LocalizedJobTitle!
                    : "Passenger";
                var jobIcon = hasCard && !string.IsNullOrWhiteSpace(cardEnt!.Value.Comp.JobIcon.Id)
                    ? cardEnt.Value.Comp.JobIcon.Id
                    : "JobIconPassenger";

                var row = $"{RecordsDbCodec.SanitizeField(personName)}\t{RecordsDbCodec.SanitizeField(jobTitle)}\t\t{RecordsDbCodec.SanitizeField(jobIcon)}";
                rows.Add(row);
            }

            var slotIdx = 1;
            foreach (var row in rows)
            {
                data[(slotIdx++).ToString(CultureInfo.InvariantCulture)] = row;
                sb.Append('\n').Append(row);
            }
            for (; slotIdx <= RecordsDbCodec.DefaultPrefilledRecordSlots; slotIdx++)
                data[slotIdx.ToString(CultureInfo.InvariantCulture)] = RecordsDbCodec.WaitingSlotValue;

            sourceHash = sb.ToString().GetHashCode().ToString("X8");
            return data;
        }

        if (filePath.Equals(WantedListProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
        {
            tableName = "wanted_list";
            dir = "/records/";
            name = "wanted_list";

            if (station == EntityUid.Invalid)
                return null;

            var data = new Dictionary<string, string>();
            var sb = new StringBuilder();
            var records = _records.GetRecordsOfType<CriminalRecord>(station)
                .Where(cr => cr.Item2.Status is not SecurityStatus.None || cr.Item2.History.Count > 0)
                .ToList();

            var idx = 0;
            foreach (var (recId, rec) in records)
            {
                var key = new StationRecordKey(recId, station);
                if (_records.TryGetRecord(key, out GeneralStationRecord? gen))
                {
                    var row = $"{gen.Name}\t{gen.JobTitle}\t{rec.Status}\t{rec.Reason ?? ""}\t{rec.InitiatorName ?? ""}";
                    data[$"rec_{idx++}"] = row;
                    sb.Append('\n').Append(row);
                }
            }

            sourceHash = sb.ToString().GetHashCode().ToString("X8");
            return data;
        }

        if (filePath.Equals(NewsReaderProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
        {
            tableName = "station_news";
            dir = "/news/";
            name = "articles";

            if (station == EntityUid.Invalid || !_news.TryGetNewsArticles(station, out var liveArticles))
                return null;

            var data = new Dictionary<string, string>();
            var sb = new StringBuilder();
            for (var i = 0; i < liveArticles.Count; i++)
            {
                var a = liveArticles[i];
                var row = $"{a.Title}\t{a.Author ?? "Anonymous"}\t{a.ShareTime.Ticks}\t{a.Content.Replace('\t', ' ')}";
                data[$"art_{i}"] = row;
                sb.Append('\n').Append(row);
            }

            sourceHash = sb.ToString().GetHashCode().ToString("X8");
            return data;
        }

        if (filePath.Equals(StationRecordsProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
        {
            tableName = "station_records";
            dir = "/records/";
            name = "station_records";

            if (station == EntityUid.Invalid)
                return null;

            var stName = Exists(station) ? MetaData(station).EntityName : "Unknown Station";
            var data = new Dictionary<string, string> { ["__station"] = stName };
            var sb = new StringBuilder(stName);
            var slotIdx = 1;
            var records = _records.GetRecordsOfType<GeneralStationRecord>(station).OrderBy(r => r.Item1).ToList();
            foreach (var (recId, gen) in records)
            {
                var row = RecordsDbCodec.EncodeStationRecordRow(
                    gen.Name,
                    gen.JobTitle,
                    gen.JobPrototype,
                    gen.JobIcon,
                    gen.Age,
                    gen.Species,
                    gen.Gender.ToString(),
                    gen.Fingerprint ?? string.Empty,
                    gen.DNA ?? string.Empty);
                data[(slotIdx++).ToString(CultureInfo.InvariantCulture)] = row;
                sb.Append('\n').Append(recId).Append(':').Append(row);
            }
            for (; slotIdx <= RecordsDbCodec.DefaultPrefilledRecordSlots; slotIdx++)
                data[slotIdx.ToString(CultureInfo.InvariantCulture)] = RecordsDbCodec.WaitingSlotValue;

            sourceHash = sb.ToString().GetHashCode().ToString("X8");
            return data;
        }

        if (filePath.Equals(CriminalRecordsProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
        {
            tableName = "criminal_records";
            dir = "/records/";
            name = "criminal_records";

            if (station == EntityUid.Invalid)
                return null;

            var data = new Dictionary<string, string>();
            var sb = new StringBuilder();
            var slotIdx = 1;
            var generalRecords = _records.GetRecordsOfType<GeneralStationRecord>(station).OrderBy(r => r.Item1).ToList();
            foreach (var (recId, gen) in generalRecords)
            {
                var key = new StationRecordKey(recId, station);
                var status = SecurityStatus.None;
                var reason = string.Empty;
                var initiator = string.Empty;
                var histList = new List<CrimeHistoryEntryDto>();

                if (_records.TryGetRecord(key, out CriminalRecord? crim))
                {
                    status = crim.Status;
                    reason = crim.Reason ?? string.Empty;
                    initiator = crim.InitiatorName ?? string.Empty;
                    for (var i = 0; i < crim.History.Count; i++)
                    {
                        var h = crim.History[i];
                        var ts = TimeSpan.FromSeconds(Math.Truncate(h.AddTime.TotalSeconds)).ToString(@"hh\:mm\:ss");
                        histList.Add(new CrimeHistoryEntryDto(i, ts, h.Crime, h.InitiatorName ?? string.Empty));
                    }
                }

                var row = RecordsDbCodec.EncodeCriminalRecordRow(gen.Name, gen.JobTitle, status, reason, initiator, histList);
                data[(slotIdx++).ToString(CultureInfo.InvariantCulture)] = row;
                sb.Append('\n').Append(recId).Append(':').Append(row);
            }
            for (; slotIdx <= RecordsDbCodec.DefaultPrefilledRecordSlots; slotIdx++)
                data[slotIdx.ToString(CultureInfo.InvariantCulture)] = RecordsDbCodec.WaitingSlotValue;

            sourceHash = sb.ToString().GetHashCode().ToString("X8");
            return data;
        }

        return null;
    }

    /// <summary>
    /// Writes an updated authoritative record database back to the serving DataServer / Router computer's HDD.
    /// Removes stale <c>__source_hash</c> so manual/app edits persist and are not clobbered by background station snapshots.
    /// </summary>
    public bool TryWriteRecordCopyToHost(
        EntityUid originCompUid,
        ServerProtocol protocol,
        string filePath,
        DatabaseVirtualFile updatedFile,
        out EntityUid hostCompUid,
        out string error)
    {
        return TryWriteRecordCopyToHost(originCompUid, protocol.ToProtocolId(), filePath, updatedFile, out hostCompUid, out error);
    }

    public bool TryWriteRecordCopyToHost(
        EntityUid originCompUid,
        string serviceProtocol,
        string filePath,
        DatabaseVirtualFile updatedFile,
        out EntityUid hostCompUid,
        out string error)
    {
        hostCompUid = EntityUid.Invalid;
        if (!TryFindRecordHostComputer(originCompUid, serviceProtocol, filePath, out _, out hostCompUid, out var hostDriveUid, out var hostFs, out error))
            return false;

        var toWrite = (DatabaseVirtualFile) updatedFile.Clone();
        toWrite.RemoveEntry("__source_hash");
        if (!_fileSystem.TryWriteFile(hostDriveUid.Value, toWrite, hostFs))
        {
            error = "Host data server storage full or read-only.";
            return false;
        }

        _fileSystem.LogSystemActivity(hostDriveUid.Value, "DB-WRITE", $"Updated {filePath} ({toWrite.Size} B)");
        return true;
    }

    /// <summary>
    /// Locates the best operational DataServer HDD for the Network Core OS to write records to,
    /// falling back to the Network Core Router's own HDD if no dedicated DataServer is online.
    /// </summary>
    public bool TryGetCoreRecordDrive(
        EntityUid coreRouterHostOrComp,
        ServerProtocol protocol,
        out EntityUid hostCompUid,
        [NotNullWhen(true)] out EntityUid? hostDriveUid,
        [NotNullWhen(true)] out FileSystemComponent? hostFs)
    {
        var serviceProtocol = protocol.ToProtocolId();
        hostCompUid = EntityUid.Invalid;
        hostDriveUid = null;
        hostFs = null;

        if (!string.IsNullOrEmpty(serviceProtocol))
        {
            var isUniqueSvc = _router.IsUniqueNetworkService(serviceProtocol);
            var resolvedGuid = isUniqueSvc ? _router.ResolveDns(coreRouterHostOrComp, serviceProtocol) : null;
            if (!isUniqueSvc || !string.IsNullOrEmpty(resolvedGuid))
            {
                foreach (var (uid, srvComp) in _router.GetReachableDevicesByTagWithComp<DataServerComponent>(coreRouterHostOrComp, serviceProtocol))
                {
                    var cUid = _router.UnwrapComputerEntity(uid);
                    if (isUniqueSvc &&
                        !string.Equals(_router.EnsureDeviceGuid(cUid), resolvedGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    EnsureInitialRecordSlotsPrefilled(uid, srvComp);

                    if (!_fileSystem.TryFindFileSystem(uid, out var dUid, out var fsComp))
                        continue;

                    hostCompUid = cUid;
                    hostDriveUid = dUid;
                    hostFs = fsComp;
                    return true;
                }
            }
        }

        foreach (var (uid, srvComp) in _router.GetReachableDevicesWithComp<DataServerComponent>(coreRouterHostOrComp))
        {
            var cUid = _router.UnwrapComputerEntity(uid);
            EnsureInitialRecordSlotsPrefilled(uid, srvComp);

            if (!_fileSystem.TryFindFileSystem(uid, out var dUid, out var fsComp))
                continue;

            hostCompUid = cUid;
            hostDriveUid = dUid;
            hostFs = fsComp;
            return true;
        }

        var routerComp = _router.UnwrapComputerEntity(coreRouterHostOrComp);
        if (_fileSystem.TryFindFileSystem(routerComp, out var rDrive, out var rFs))
        {
            hostCompUid = routerComp;
            hostDriveUid = rDrive;
            hostFs = rFs;
            return true;
        }

        return false;
    }
}
