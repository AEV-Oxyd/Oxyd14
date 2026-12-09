using System.Globalization;
using System.Linq;
using Content.Server._Oxyd.Computers.Network;
using Content.Server._Oxyd.Computers.Servers;
using Content.Server.CriminalRecords.Systems;
using Content.Server.Station.Systems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Access;
using Content.Shared.Access.Components;
using Content.Shared.Access.Systems;
using Content.Shared.CriminalRecords;
using Content.Shared.Lock;
using Content.Shared.Preferences;
using Content.Shared.Roles;
using Content.Shared.Security;
using Content.Shared.StationRecords;
using Content.Shared.StationRecords.Systems;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Server runtime for Data-Computer Record Manager programs:
/// - <see cref="StationRecordsProgramComponent"/> (/bin/station_records.nte -> /records/station_records.db)
/// - <see cref="CriminalRecordsProgramComponent"/> (/bin/criminal_records.nte -> /records/criminal_records.db)
/// DataServer HDD .db files are authoritative for all NTOS apps, routed via <see cref="NetworkRouterSystem"/>,
/// cached locally on client HDDs for offline inspection, and synced back to live Security HUD icons on criminal edits.
/// </summary>
public sealed partial class RecordsProgramsSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private SharedFileSystemSystem _fileSystem = default!;
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private NetworkBandwidthSystem _bandwidth = default!;
    [Dependency] private DataServerSystem _dataServer = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private ServerStationSystem _station = default!;
    [Dependency] private StationRecordsSystem _stationRecords = default!;
    [Dependency] private CriminalRecordsSystem _criminalRecords = default!;
    [Dependency] private AccessReaderSystem _accessReader = default!;
    [Dependency] private LockSystem _lock = default!;
    [Dependency] private StationAppsSystem _stationApps = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;

    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;

    private static readonly ProtoId<AccessLevelPrototype> SecurityAccess = "Security";
    private static readonly ProtoId<AccessLevelPrototype> CommandAccess = "Command";
    private static readonly ProtoId<AccessLevelPrototype> HeadOfPersonnelAccess = "HeadOfPersonnel";

    private const int MaxStationRecords = 256;
    private const int MaxCrimeHistoryEntries = 32;
    private const int MaxCrimeNoteLength = 160;

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<StationRecordsProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnStationRecordsBuiOpened);
            subs.Event<StationRecordsActionMessage>(OnStationRecordsAction);
        });

        Subs.BuiEvents<CriminalRecordsProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnCriminalRecordsBuiOpened);
            subs.Event<CriminalRecordsActionMessage>(OnCriminalRecordsAction);
        });
    }

    // =========================================================================
    // STATION RECORDS MANAGER (/bin/station_records.nte)
    // =========================================================================

    [SubscribeLocalEvent]
    private void OnStationRecordsStartup(Entity<StationRecordsProgramComponent> ent, ref ProgramStartupEvent args)
    {
        SyncStationRecords(ent.Owner, args.ComputerUid, ent.Comp, null);
    }

    [SubscribeLocalEvent]
    private void OnStationRecordsActivated(Entity<StationRecordsProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        SyncStationRecords(ent.Owner, args.ComputerUid, ent.Comp, null);
    }

    [SubscribeLocalEvent]
    private void OnStationRecordsOsAuthChanged(Entity<StationRecordsProgramComponent> ent, ref ComputerOsAuthChangedEvent args)
    {
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid && compUid == args.ComputerUid)
            SyncStationRecords(ent.Owner, compUid, ent.Comp, null);
    }

    [SubscribeLocalEvent]
    private void OnCriminalRecordsOsAuthChanged(Entity<CriminalRecordsProgramComponent> ent, ref ComputerOsAuthChangedEvent args)
    {
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid && compUid == args.ComputerUid)
            SyncCriminalRecords(ent.Owner, compUid, ent.Comp, null);
    }

    [SubscribeLocalEvent]
    private void OnStationRecordsTerminated(Entity<StationRecordsProgramComponent> ent, ref ProgramTerminatedEvent args)
    {
        _bandwidth.CancelTransfersForProgram(ent.Owner);
    }

    private void OnStationRecordsBuiOpened(Entity<StationRecordsProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
            SyncStationRecords(ent.Owner, compUid, ent.Comp, args.Actor);
    }

    public void RefreshRecordsForHostLock(EntityUid compUid, bool locked)
    {
        if (!_computerQuery.TryComp(compUid, out var comp))
            return;

        foreach (var progUid in comp.RunningPrograms)
        {
            if (TryComp<StationRecordsProgramComponent>(progUid, out var st))
                SendStationRecordsFromLocalCache(progUid, compUid, st, true, locked ? "Console locked." : "Console unlocked.", null);
            if (TryComp<CriminalRecordsProgramComponent>(progUid, out var cr))
                SendCriminalRecordsFromLocalCache(progUid, compUid, cr, true, locked ? "Console locked." : "Console unlocked.", null);
        }
    }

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
                "StationRecordsService",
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
            if (!_dataServer.TryWriteRecordCopyToHost(compUid, "StationRecordsService", StationRecordsProgramComponent.CacheFilePath, hostCopy, out _, out var writeErr))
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
            _stationApps.RefreshOpenCrewManifests();
            RefreshOpenStationRecords(excludeProgramUid: ent.Owner);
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
            Description = $"Upload Station Records",
            IsUpload = true,
            SourceCompUid = compUid,
            TargetCompUid = hostCompUid,
            InitiatorProgramUid = progUid,
            TotalBytes = Math.Max(64, hostCopy.Size),
            AllowDebugFallback = _dataServer.IsDebugFallbackServer(hostCompUid),
            PayloadFile = hostCopy,
            PacketMetadata = pkt,
            OnCompleted = _transfer =>
            {
                if (!Exists(progUid) || !TryComp<StationRecordsProgramComponent>(progUid, out var liveComp))
                    return;

                if (!_dataServer.TryWriteRecordCopyToHost(compUid, "StationRecordsService", StationRecordsProgramComponent.CacheFilePath, hostCopy, out _, out var writeErr))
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
                _stationApps.RefreshOpenCrewManifests();
                RefreshOpenStationRecords(excludeProgramUid: progUid);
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
                "ManifestService",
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
        _dataServer.TryWriteRecordCopyToHost(compUid, "ManifestService", CrewManifestProgramComponent.CacheFilePath, manifestCopy, out _, out _);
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

        if (_dataServer.IsLocalServiceProvider(compUid, "StationRecordsService") &&
            _dataServer.TryGetLocalRecordCopyFromHost(
                compUid,
                "StationRecordsService",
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

        if (_router.HasActiveNetworkCard(compUid) && _router.IsNetworkConnected(compUid))
        {
            var router = _router.FindNearestRouter(compUid);
            if (router != null &&
                _dataServer.TryGetLocalRecordCopyFromHost(
                    compUid,
                    "StationRecordsService",
                    StationRecordsProgramComponent.CacheFilePath,
                    station,
                    out var srvCompUid,
                    out var serverCopy,
                    out var netErr))
            {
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
                    AllowDebugFallback = _dataServer.IsDebugFallbackServer(srvCompUid),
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

    // =========================================================================
    // CRIMINAL RECORDS MANAGER (/bin/criminal_records.nte)
    // =========================================================================

    [SubscribeLocalEvent]
    private void OnCriminalRecordsStartup(Entity<CriminalRecordsProgramComponent> ent, ref ProgramStartupEvent args)
    {
        SyncCriminalRecords(ent.Owner, args.ComputerUid, ent.Comp, null);
    }

    [SubscribeLocalEvent]
    private void OnCriminalRecordsActivated(Entity<CriminalRecordsProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        SyncCriminalRecords(ent.Owner, args.ComputerUid, ent.Comp, null);
    }

    [SubscribeLocalEvent]
    private void OnCriminalRecordsTerminated(Entity<CriminalRecordsProgramComponent> ent, ref ProgramTerminatedEvent args)
    {
        _bandwidth.CancelTransfersForProgram(ent.Owner);
    }

    private void OnCriminalRecordsBuiOpened(Entity<CriminalRecordsProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
            SyncCriminalRecords(ent.Owner, compUid, ent.Comp, args.Actor);
    }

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
                "StationRecordsService",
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
            if (!_dataServer.TryWriteRecordCopyToHost(compUid, "StationRecordsService", CriminalRecordsProgramComponent.CacheFilePath, hostCopy, out _, out var writeErr))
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
            _stationApps.RefreshOpenWantedLists();
            RefreshOpenCriminalRecords(excludeProgramUid: ent.Owner);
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
            AllowDebugFallback = _dataServer.IsDebugFallbackServer(hostCompUid),
            PayloadFile = hostCopy,
            PacketMetadata = pkt,
            OnCompleted = _transfer =>
            {
                if (!Exists(progUid) || !TryComp<CriminalRecordsProgramComponent>(progUid, out var liveComp))
                    return;

                if (!_dataServer.TryWriteRecordCopyToHost(compUid, "StationRecordsService", CriminalRecordsProgramComponent.CacheFilePath, hostCopy, out _, out var writeErr))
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
                _stationApps.RefreshOpenWantedLists();
                RefreshOpenCriminalRecords(excludeProgramUid: progUid);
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
        _dataServer.TryWriteRecordCopyToHost(compUid, "StationRecordsService", WantedListProgramComponent.CacheFilePath, wantedFile, out _, out _);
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

        if (_dataServer.IsLocalServiceProvider(compUid, "StationRecordsService") &&
            _dataServer.TryGetLocalRecordCopyFromHost(
                compUid,
                "StationRecordsService",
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

        if (_router.HasActiveNetworkCard(compUid) && _router.IsNetworkConnected(compUid))
        {
            var router = _router.FindNearestRouter(compUid);
            if (router != null &&
                _dataServer.TryGetLocalRecordCopyFromHost(
                    compUid,
                    "StationRecordsService",
                    CriminalRecordsProgramComponent.CacheFilePath,
                    station,
                    out var srvCompUid,
                    out var serverCopy,
                    out var netErr))
            {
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
                    AllowDebugFallback = _dataServer.IsDebugFallbackServer(srvCompUid),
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

    public void RefreshOpenStationRecords(EntityUid? excludeProgramUid = null)
    {
        var query = EntityQueryEnumerator<StationRecordsProgramComponent, ProgramComponent>();
        while (query.MoveNext(out var progUid, out var comp, out var prog))
        {
            if (progUid == excludeProgramUid ||
                !_ui.HasUi(progUid, ProgramUiKey.Key) ||
                !_ui.IsUiOpen(progUid, ProgramUiKey.Key) ||
                prog.Computer is not { } compUid ||
                !Exists(compUid))
            {
                continue;
            }

            var activeTransfers = _bandwidth.GetTransfersForProgram(progUid);
            if (activeTransfers.Count > 0)
            {
                if (activeTransfers.Any(t => t.IsUpload))
                    continue;
                _bandwidth.CancelTransfersForProgram(progUid, "Refreshing station records.");
            }

            SyncStationRecords(progUid, compUid, comp, null);
        }
    }

    public void RefreshOpenCriminalRecords(EntityUid? excludeProgramUid = null)
    {
        var query = EntityQueryEnumerator<CriminalRecordsProgramComponent, ProgramComponent>();
        while (query.MoveNext(out var progUid, out var comp, out var prog))
        {
            if (progUid == excludeProgramUid ||
                !_ui.HasUi(progUid, ProgramUiKey.Key) ||
                !_ui.IsUiOpen(progUid, ProgramUiKey.Key) ||
                prog.Computer is not { } compUid ||
                !Exists(compUid))
            {
                continue;
            }

            var activeTransfers = _bandwidth.GetTransfersForProgram(progUid);
            if (activeTransfers.Count > 0)
            {
                if (activeTransfers.Any(t => t.IsUpload))
                    continue;
                _bandwidth.CancelTransfersForProgram(progUid, "Refreshing criminal records.");
            }

            SyncCriminalRecords(progUid, compUid, comp, null);
        }
    }

    public void RefreshRecordProgramsFromLocalCache(EntityUid compUid, string filePath)
    {
        if (filePath.Equals(StationRecordsProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
        {
            var q = EntityQueryEnumerator<StationRecordsProgramComponent, ProgramComponent>();
            while (q.MoveNext(out var progUid, out var comp, out var prog))
            {
                if (prog.Computer == compUid)
                    SendStationRecordsFromLocalCache(progUid, compUid, comp, true, $"Updated from network packet -> {filePath}", null);
            }
        }
        else if (filePath.Equals(CriminalRecordsProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
        {
            var q = EntityQueryEnumerator<CriminalRecordsProgramComponent, ProgramComponent>();
            while (q.MoveNext(out var progUid, out var comp, out var prog))
            {
                if (prog.Computer == compUid)
                    SendCriminalRecordsFromLocalCache(progUid, compUid, comp, true, $"Updated from network packet -> {filePath}", null);
            }
        }
    }

    // =========================================================================
    // HELPERS
    // =========================================================================

    private Dictionary<string, HumanoidCharacterProfile> BuildCharacterProfileLookup(EntityUid station)
    {
        var map = new Dictionary<string, HumanoidCharacterProfile>(StringComparer.OrdinalIgnoreCase);
        if (station == EntityUid.Invalid || !Exists(station))
            return map;

        foreach (var (_, gen) in _stationRecords.GetRecordsOfType<GeneralStationRecord>(station))
        {
            if (string.IsNullOrWhiteSpace(gen.Name) || gen.CharacterProfile == null)
                continue;

            map[gen.Name] = new HumanoidCharacterProfile(gen.CharacterProfile);
        }

        return map;
    }

    private Dictionary<string, (string Species, string Gender, int Age)> BuildStationRecordBioLookup(
        EntityUid compUid,
        EntityUid station,
        EntityUid? driveUid,
        FileSystemComponent? fs)
    {
        var map = new Dictionary<string, (string Species, string Gender, int Age)>(StringComparer.OrdinalIgnoreCase);
        if (station != EntityUid.Invalid && Exists(station))
        {
            foreach (var (_, gen) in _stationRecords.GetRecordsOfType<GeneralStationRecord>(station))
            {
                if (!string.IsNullOrWhiteSpace(gen.Name))
                    map[gen.Name] = (string.IsNullOrWhiteSpace(gen.Species) ? "Human" : gen.Species, gen.Gender.ToString(), gen.Age);
            }
        }

        if (driveUid != null && fs != null &&
            _fileSystem.TryGetFile<DatabaseVirtualFile>(driveUid.Value, StationRecordsProgramComponent.CacheFilePath, out var localDb, fs))
        {
            foreach (var (k, v) in localDb.Data)
            {
                if (!RecordsDbCodec.IsRecordRowKey(k, "rec_") || RecordsDbCodec.IsWaitingSlotValue(v))
                    continue;
                if (RecordsDbCodec.TryDecodeStationRecordRow(k, v, "None", out var stDto) && !string.IsNullOrWhiteSpace(stDto.Name))
                    map[stDto.Name] = (stDto.Species, stDto.Gender, stDto.Age);
            }
        }
        else if (station != EntityUid.Invalid &&
                 _dataServer.TryGetLocalRecordCopyFromHost(compUid, "StationRecordsService", StationRecordsProgramComponent.CacheFilePath, station, out _, out var hostStDb, out _))
        {
            foreach (var (k, v) in hostStDb.Data)
            {
                if (!RecordsDbCodec.IsRecordRowKey(k, "rec_") || RecordsDbCodec.IsWaitingSlotValue(v))
                    continue;
                if (RecordsDbCodec.TryDecodeStationRecordRow(k, v, "None", out var stDto) && !string.IsNullOrWhiteSpace(stDto.Name))
                    map[stDto.Name] = (stDto.Species, stDto.Gender, stDto.Age);
            }
        }

        return map;
    }

    private bool CanViewStationRecords(EntityUid compUid, EntityUid? actor)
    {
        var tags = _computer.CollectAvailableAccessTags(compUid, actor: null);
        return tags.Contains(HeadOfPersonnelAccess) || tags.Contains(CommandAccess);
    }

    private bool CanModifyStationRecords(EntityUid compUid, EntityUid? actor)
    {
        var tags = _computer.CollectAvailableAccessTags(compUid, actor: null);
        return tags.Contains(HeadOfPersonnelAccess);
    }

    [SubscribeLocalEvent]
    private void OnStationRecordsCardScanned(Entity<StationRecordsProgramComponent> ent, ref ProgramCardScannedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        SyncStationRecords(ent.Owner, compUid, ent.Comp, args.User);
    }

    [SubscribeLocalEvent]
    private void OnCriminalRecordsCardScanned(Entity<CriminalRecordsProgramComponent> ent, ref ProgramCardScannedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        SyncCriminalRecords(ent.Owner, compUid, ent.Comp, args.User);
    }

    private bool CanModifyCriminalRecords(EntityUid compUid, EntityUid? actor)
    {
        if (_computerQuery.TryComp(compUid, out var comp) && comp.HostMachine is { } hostUid)
        {
            if (HasComp<LockComponent>(hostUid))
                return !_lock.IsLocked(hostUid);
        }

        return _computer.CheckProgramAccess(
            compUid,
            new[] { SecurityAccess, CommandAccess },
            out _,
            comp: comp);
    }

    private void WriteLocalCache(EntityUid compUid, DatabaseVirtualFile serverCopy)
    {
        if (!_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs))
            return;

        var localFile = (DatabaseVirtualFile) serverCopy.Clone();
        localFile.RemoveEntry("__tampered");
        localFile.RemoveEntry("__source_hash");
        _fileSystem.TryWriteFile(driveUid.Value, localFile, fs);
    }

    private NetworkDataPacket BuildStationRecordsPacket(EntityUid srcComp, EntityUid dstComp, DatabaseVirtualFile db, string summary)
    {
        var editable = new Dictionary<string, string>();
        foreach (var (k, v) in db.Data)
        {
            if (RecordsDbCodec.IsRecordRowKey(k, "rec_") && !RecordsDbCodec.IsWaitingSlotValue(v))
                editable[k] = v;
        }

        return new NetworkDataPacket
        {
            PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            SourceAddress = _router.EnsureDeviceGuid(srcComp),
            TargetAddress = _router.EnsureDeviceGuid(dstComp),
            Protocol = "TCP/STATIONREC",
            PayloadSummary = $"{summary} ({editable.Count} records)",
            RawPayload = string.Join("; ", editable.Select(kv => $"{kv.Key}={kv.Value}")),
            IsPlayerRelevant = true,
            IsEditable = true,
            FilePath = StationRecordsProgramComponent.CacheFilePath,
            EditableEntries = editable,
            ByteSize = Math.Max(128, db.Size),
            Timestamp = _timing.CurTime
        };
    }

    private NetworkDataPacket BuildCriminalRecordsPacket(EntityUid srcComp, EntityUid dstComp, DatabaseVirtualFile db, string summary)
    {
        var editable = new Dictionary<string, string>();
        foreach (var (k, v) in db.Data)
        {
            if (RecordsDbCodec.IsRecordRowKey(k, "crim_") && !RecordsDbCodec.IsWaitingSlotValue(v))
                editable[k] = v;
        }

        return new NetworkDataPacket
        {
            PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            SourceAddress = _router.EnsureDeviceGuid(srcComp),
            TargetAddress = _router.EnsureDeviceGuid(dstComp),
            Protocol = "TCP/CRIMINAL",
            PayloadSummary = $"{summary} ({editable.Count} records)",
            RawPayload = string.Join("; ", editable.Select(kv => $"{kv.Key}={kv.Value}")),
            IsPlayerRelevant = true,
            IsEditable = true,
            FilePath = CriminalRecordsProgramComponent.CacheFilePath,
            EditableEntries = editable,
            ByteSize = Math.Max(128, db.Size),
            Timestamp = _timing.CurTime
        };
    }

    private static int FindNextKey(IReadOnlyDictionary<string, string> data, string prefix)
    {
        var max = -1;
        foreach (var k in data.Keys)
        {
            if (!k.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            if (int.TryParse(k[prefix.Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var num) && num > max)
                max = num;
        }
        return max + 1;
    }
}
