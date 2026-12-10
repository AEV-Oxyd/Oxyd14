using System.Globalization;
using System.Linq;
using Content.Server._Oxyd.Computers.Programs;
using Content.Server._Oxyd.Computers.Servers;
using Content.Server.CriminalRecords.Systems;
using Content.Server.Station.Systems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Cameras;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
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
using Content.Shared.StationRecords.Systems;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Computers.Network;

/// <summary>
/// Server runtime for the Station Network Core OS (<see cref="NetworkCoreOsProgramComponent"/>)
/// running on <c>StationNetworkRouter</c>.
/// Automatically appends newly spawned/joined crew to authoritative DataServer VFS databases
/// (<c>/records/crew_manifest.db</c>, <c>/records/station_records.db</c>, <c>/records/criminal_records.db</c>)
/// without overwriting existing/edited/tampered rows, and removes departed crew from untampered tables.
/// </summary>
public sealed partial class NetworkCoreOsSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private SharedFileSystemSystem _fileSystem = default!;
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private DataServerSystem _dataServer = default!;
    [Dependency] private OsProgramSystem _osPrograms = default!;
    [Dependency] private StationAppsSystem _stationApps = default!;
    [Dependency] private RecordsProgramsSystem _recordsPrograms = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private ServerStationSystem _station = default!;
    [Dependency] private StationRecordsSystem _records = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;

    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<ComputerStatsComponent> _statsQuery = default!;
    [Dependency] private EntityQuery<NetworkRouterComponent> _routerQuery = default!;
    [Dependency] private EntityQuery<DataServerComponent> _dataServerQuery = default!;

    private const int MaxSyncLogs = 40;

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<NetworkCoreOsProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnBuiOpened);
            subs.Event<NetworkCoreOsActionMessage>(OnActionMessage);
        });
    }

    [SubscribeLocalEvent]
    private void OnStartup(Entity<NetworkCoreOsProgramComponent> ent, ref ProgramStartupEvent args)
    {
        if (!ent.Comp.DefaultAppsLaunched)
        {
            ent.Comp.DefaultAppsLaunched = true;
            ent.Comp.CurrentTab = NetworkCoreOsView.Core;
            Dirty(ent);
        }

        AppendSyncLog(ent.Comp, "Network Core OS initialized. Automatic record provisioning armed.");
        if (ent.Comp.AutoSyncRecords)
        {
            var station = _station.GetOwningStation(args.ComputerUid) ?? _station.GetStationsSet().FirstOrDefault();
            if (station != EntityUid.Invalid)
            {
                var synced = SyncAllStationRecordsToDataServers(ent, args.ComputerUid, station);
                if (synced > 0)
                    AppendSyncLog(ent.Comp, $"Provisioned {synced} existing record entry/entries.");
            }
        }

        UpdateCoreUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnActivated(Entity<NetworkCoreOsProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdateCoreUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnComputerHardwareChanged(Entity<NetworkCoreOsProgramComponent> ent, ref ComputerHardwareChangedEvent args)
    {
        UpdateCoreUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnFileSystemChanged(Entity<NetworkCoreOsProgramComponent> ent, ref FileSystemChangedEvent args)
    {
        UpdateCoreUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnComputerOsAuthChanged(Entity<NetworkCoreOsProgramComponent> ent, ref ComputerOsAuthChangedEvent args)
    {
        UpdateCoreUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnActiveChildChanged(Entity<NetworkCoreOsProgramComponent> ent, ref OsActiveChildChangedEvent args)
    {
        if (args.FromClose)
        {
            if (ent.Comp.CurrentTab == NetworkCoreOsView.ActiveApp && args.ActiveChildProgram == null)
            {
                ent.Comp.CurrentTab = NetworkCoreOsView.Apps;
                Dirty(ent);
            }
        }
        else
        {
            if (args.ActiveChildProgram != null)
            {
                ent.Comp.CurrentTab = NetworkCoreOsView.ActiveApp;
                Dirty(ent);
            }
            else if (ent.Comp.CurrentTab == NetworkCoreOsView.ActiveApp)
            {
                ent.Comp.CurrentTab = NetworkCoreOsView.Core;
                Dirty(ent);
            }
        }

        UpdateCoreUi(ent.Owner);
    }

    private void OnBuiOpened(Entity<NetworkCoreOsProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        UpdateCoreUi(ent.Owner);
    }

    private void OnActionMessage(Entity<NetworkCoreOsProgramComponent> ent, ref NetworkCoreOsActionMessage msg)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, msg.Actor, out _))
            return;

        switch (msg.Action)
        {
            case NetworkCoreOsAction.Refresh:
                if (TryResolveRouterHost(compUid, out var rEnt))
                {
                    _router.RefreshDnsDirectory(rEnt);
                    _router.RefreshRouterDevices(rEnt);
                }
                break;

            case NetworkCoreOsAction.SetTab:
                var prevTab = ent.Comp.CurrentTab;
                var nextTab = (NetworkCoreOsView) Math.Clamp(msg.TabIndex, 0, (int) NetworkCoreOsView.ActiveApp);
                ent.Comp.CurrentTab = nextTab;
                Dirty(ent);

                if (_computerQuery.TryComp(compUid, out var coreComp) &&
                    coreComp.ActiveProgram is { Valid: true } activeProg &&
                    activeProg != ent.Owner &&
                    Exists(activeProg))
                {
                    if (prevTab == NetworkCoreOsView.ActiveApp && nextTab != NetworkCoreOsView.ActiveApp)
                    {
                        var deactEv = new ProgramDeactivatedEvent(compUid, activeProg);
                        RaiseLocalEvent(activeProg, ref deactEv);
                    }
                    else if (prevTab != NetworkCoreOsView.ActiveApp && nextTab == NetworkCoreOsView.ActiveApp)
                    {
                        var actEv = new ProgramActivatedEvent(compUid, activeProg);
                        RaiseLocalEvent(activeProg, ref actEv);
                    }
                }
                break;

            case NetworkCoreOsAction.ToggleAutoSync:
                ent.Comp.AutoSyncRecords = !ent.Comp.AutoSyncRecords;
                AppendSyncLog(ent.Comp, ent.Comp.AutoSyncRecords
                    ? "Auto-provisioning of joining crew ENABLED."
                    : "Auto-provisioning of joining crew PAUSED.");
                Dirty(ent);
                break;

            case NetworkCoreOsAction.ForceSyncAllRecords:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyScan))
                    return;
                var station = _station.GetOwningStation(compUid) ?? _station.GetStationsSet().FirstOrDefault();
                var added = SyncAllStationRecordsToDataServers(ent, compUid, station);
                ent.Comp.LastSyncSummary = $"Manual resync completed ({added} new entries provisioned).";
                AppendSyncLog(ent.Comp, ent.Comp.LastSyncSummary);
                Dirty(ent);
                if (added > 0)
                    NotifyOpenRecordProgramsUpdated(includeManifest: true, includeStationRecords: true, includeCriminalRecords: true, includeWantedList: false);
                break;

            case NetworkCoreOsAction.LaunchProgram:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyEntityAction))
                    return;
                var execPath = ComputerRateLimitSystem.Clamp(msg.ExecutablePath, 192);
                if (_computer.TryLaunchExecutable(compUid, execPath, out _, out _, msg.Actor))
                {
                    ent.Comp.CurrentTab = NetworkCoreOsView.ActiveApp;
                    Dirty(ent);
                }
                else
                {
                    _computer.SendComputerToast(compUid, "Unable to launch executable.", ComputerToastSeverity.Error, "NETWORK CORE OS", msg.Actor);
                }
                break;

            case NetworkCoreOsAction.SwitchProgram:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyGeneral))
                    return;
                if (msg.ProgramEntity is { } targetNet && TryGetEntity(targetNet, out var target))
                {
                    if (_computer.SwitchActiveProgram(compUid, target.Value, actor: msg.Actor))
                    {
                        ent.Comp.CurrentTab = NetworkCoreOsView.ActiveApp;
                        Dirty(ent);
                    }
                }
                break;

            case NetworkCoreOsAction.CloseProgram:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyEntityAction))
                    return;
                if (msg.ProgramEntity is { } closeNet && TryGetEntity(closeNet, out var closeTarget))
                {
                    _computer.CloseProgram(compUid, closeTarget.Value);
                }
                if (_computerQuery.TryComp(compUid, out var afterCloseComp) &&
                    (afterCloseComp.ActiveProgram == null || afterCloseComp.ActiveProgram == ent.Owner) &&
                    ent.Comp.CurrentTab == NetworkCoreOsView.ActiveApp)
                {
                    ent.Comp.CurrentTab = NetworkCoreOsView.Apps;
                    Dirty(ent);
                }
                break;

            case NetworkCoreOsAction.ShutDown:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyEntityAction))
                    return;
                _computer.ShutDownComputer(compUid, manualShutdown: true);
                return;

            case NetworkCoreOsAction.SwipeAuth:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyGeneral))
                    return;
                _osPrograms.HandleSharedHardwareAction(compUid, msg.Actor, ComputerActions.SwipeAuth, ComputerRateLimitSystem.Clamp(msg.Argument, 256), "NETWORK CORE OS");
                break;

            case NetworkCoreOsAction.LogoutAuth:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyGeneral))
                    return;
                _osPrograms.HandleSharedHardwareAction(compUid, msg.Actor, ComputerActions.LogoutAuth, ComputerRateLimitSystem.Clamp(msg.Argument, 256), "NETWORK CORE OS");
                break;

            case NetworkCoreOsAction.SelectAcc:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyGeneral))
                    return;
                _osPrograms.HandleSharedHardwareAction(compUid, msg.Actor, ComputerActions.SelectAcc, ComputerRateLimitSystem.Clamp(msg.Argument, 256), "NETWORK CORE OS");
                break;

            case NetworkCoreOsAction.EjectDisk:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyEntityAction))
                    return;
                _osPrograms.HandleSharedHardwareAction(compUid, msg.Actor, ComputerActions.EjectDisk, ComputerRateLimitSystem.Clamp(msg.Argument, 256), "NETWORK CORE OS");
                break;

            case NetworkCoreOsAction.InvokeDevicePort:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyGeneral))
                    return;
                _computer.TryInvokeDeviceLinkPort(
                    compUid,
                    ComputerRateLimitSystem.Clamp(msg.ExecutablePath, 128),
                    msg.IsHostPort,
                    ComputerRateLimitSystem.Clamp(msg.Command, 64),
                    ComputerRateLimitSystem.Clamp(msg.Argument, 256),
                    out _,
                    msg.Actor);
                break;

            case NetworkCoreOsAction.RouterKillConnection:
                _router.TryExecuteRouterAdminAction(ent.Owner, msg.Actor, RouterUiAction.KillConnection, msg.Command, msg.Argument, out _);
                return;

            case NetworkCoreOsAction.RouterBlacklistGuid:
                _router.TryExecuteRouterAdminAction(ent.Owner, msg.Actor, RouterUiAction.BlacklistGuid, msg.Command, msg.Argument, out _);
                return;

            case NetworkCoreOsAction.RouterUnblacklistGuid:
                _router.TryExecuteRouterAdminAction(ent.Owner, msg.Actor, RouterUiAction.UnblacklistGuid, msg.Command, msg.Argument, out _);
                return;

            case NetworkCoreOsAction.RouterSetDns:
                _router.TryExecuteRouterAdminAction(ent.Owner, msg.Actor, RouterUiAction.SetDns, msg.Command, msg.Argument, out _);
                return;

            case NetworkCoreOsAction.RouterRemoveDns:
                _router.TryExecuteRouterAdminAction(ent.Owner, msg.Actor, RouterUiAction.RemoveDns, msg.Command, msg.Argument, out _);
                return;

            case NetworkCoreOsAction.RouterClearPackets:
                _router.TryExecuteRouterAdminAction(ent.Owner, msg.Actor, RouterUiAction.ClearPackets, msg.Command, msg.Argument, out _);
                return;

            case NetworkCoreOsAction.RouterSetNetworkConfig:
                _router.TryExecuteRouterAdminAction(ent.Owner, msg.Actor, RouterUiAction.SetNetworkConfig, msg.Command, msg.Argument, out _);
                return;

            case NetworkCoreOsAction.RouterSetPeerPassword:
                _router.TryExecuteRouterAdminAction(ent.Owner, msg.Actor, RouterUiAction.SetPeerPassword, msg.Command, msg.Argument, out _);
                return;

            case NetworkCoreOsAction.RouterRemovePeerPassword:
                _router.TryExecuteRouterAdminAction(ent.Owner, msg.Actor, RouterUiAction.RemovePeerPassword, msg.Command, msg.Argument, out _);
                return;
        }

        UpdateCoreUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnPlayerSpawnComplete(PlayerSpawnCompleteEvent ev)
    {
        if (TerminatingOrDeleted(ev.Mob) || ev.Station == EntityUid.Invalid)
            return;

        var core = FindOperationalAutoSyncCore();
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

        // If StationRecordsSystem already created a record for this player, reuse its exact ID & data.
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
            NotifyOpenRecordProgramsUpdated(includeManifest: true, includeStationRecords: true, includeCriminalRecords: true, includeWantedList: false);
        }
    }

    [SubscribeLocalEvent]
    private void OnGeneralRecordCreated(ref GeneralRecordCreatedEvent ev)
    {
        if (ev.Key.OriginStation == EntityUid.Invalid)
            return;

        var core = FindOperationalAutoSyncCore();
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
            NotifyOpenRecordProgramsUpdated(includeManifest: true, includeStationRecords: true, includeCriminalRecords: true, includeWantedList: false);
        }
    }

    [SubscribeLocalEvent]
    private void OnRecordModified(ref RecordModifiedEvent ev)
    {
        var core = FindOperationalAutoSyncCore();
        if (core == null)
            return;

        if (!_records.TryGetRecord(ev.Key, out GeneralStationRecord? gen))
            return;

        var (coreProgEnt, coreCompUid, routerHostUid) = core.Value;
        coreProgEnt.Comp.ProvisionedRecordNames[ev.Key.Id] = gen.Name;
        UpdateOrAppendRecordAcrossServers(
            coreProgEnt,
            coreCompUid,
            routerHostUid,
            ev.Key.OriginStation,
            ev.Key.Id,
            gen,
            overwriteIfUntampered: true);

        AppendSyncLog(coreProgEnt.Comp, $"[SYNC] Updated record for {gen.Name} ({gen.JobTitle}).");
        Dirty(coreProgEnt);
        UpdateCoreUi(coreProgEnt.Owner);
        NotifyOpenRecordProgramsUpdated(includeManifest: true, includeStationRecords: true, includeCriminalRecords: false, includeWantedList: false);
    }

    [SubscribeLocalEvent]
    private void OnCriminalRecordChanged(ref CriminalRecordChangedEvent ev)
    {
        var core = FindOperationalAutoSyncCore();
        if (core == null)
            return;

        var (coreProgEnt, coreCompUid, routerHostUid) = core.Value;
        if (!_dataServer.TryGetCoreRecordDrive(routerHostUid, "StationRecordsService", out var hostCompUid, out var driveUid, out var fs))
            return;

        if (!IsDataServerAutoSyncEnabled(hostCompUid))
            return;

        // If the criminal records file is not tampered, keep it aligned with live console changes.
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
                    NotifyOpenRecordProgramsUpdated(includeManifest: false, includeStationRecords: false, includeCriminalRecords: true, includeWantedList: true);
                    break;
                }
            }
        }

        UpdateCoreUi(coreProgEnt.Owner);
    }

    [SubscribeLocalEvent]
    private void OnRecordRemoved(ref RecordRemovedEvent ev)
    {
        var core = FindOperationalAutoSyncCore();
        if (core == null)
            return;

        var (coreProgEnt, _, routerHostUid) = core.Value;
        var keySuffix = ev.Key.Id.ToString(CultureInfo.InvariantCulture);
        coreProgEnt.Comp.ProvisionedRecordNames.TryGetValue(ev.Key.Id, out var removedName);
        coreProgEnt.Comp.ProvisionedSlotKeys.TryGetValue(ev.Key.Id, out var trackedSlotKey);

        if (_dataServer.TryGetCoreRecordDrive(routerHostUid, "StationRecordsService", out var recHostComp, out var recDrive, out var recFs) &&
            IsDataServerAutoSyncEnabled(recHostComp))
        {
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

        if (!string.IsNullOrEmpty(removedName) &&
            _dataServer.TryGetCoreRecordDrive(routerHostUid, "ManifestService", out var manHostComp, out var manDrive, out var manFs) &&
            IsDataServerAutoSyncEnabled(manHostComp) &&
            manFs.Files.TryGetValue(CrewManifestProgramComponent.CacheFilePath, out var rawMan) &&
            rawMan is DatabaseVirtualFile manDb &&
            (!manDb.Data.TryGetValue("__tampered", out var manTamp) || manTamp != "1"))
        {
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
            NotifyOpenRecordProgramsUpdated(includeManifest: true, includeStationRecords: true, includeCriminalRecords: true, includeWantedList: false);
        }
    }

    private void NotifyOpenRecordProgramsUpdated(
        bool includeManifest,
        bool includeStationRecords,
        bool includeCriminalRecords,
        bool includeWantedList)
    {
        if (includeManifest)
            _stationApps.RefreshOpenCrewManifests();
        if (includeStationRecords)
            _recordsPrograms.RefreshOpenStationRecords();
        if (includeCriminalRecords)
            _recordsPrograms.RefreshOpenCriminalRecords();
        if (includeWantedList)
            _stationApps.RefreshOpenWantedLists();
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

        var core = FindOperationalAutoSyncCore();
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
                NotifyOpenRecordProgramsUpdated(includeManifest: true, includeStationRecords: true, includeCriminalRecords: true, includeWantedList: false);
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

        // 1) Claim lowest waiting slot in /records/crew_manifest.db (preserving existing / tampered / deleted state!)
        if (_dataServer.TryGetCoreRecordDrive(routerHostUid, "ManifestService", out var manHostComp, out var manDrive, out var manFs) &&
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

        // 2) Claim lowest waiting slot in /records/station_records.db & /records/criminal_records.db
        if (_dataServer.TryGetCoreRecordDrive(routerHostUid, "StationRecordsService", out var recHostComp, out var recDrive, out var recFs) &&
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
        EntityUid coreCompUid,
        EntityUid routerHostUid,
        EntityUid station,
        uint recordId,
        GeneralStationRecord gen,
        bool overwriteIfUntampered)
    {
        if (_dataServer.TryGetCoreRecordDrive(routerHostUid, "StationRecordsService", out var recHostComp, out var recDrive, out var recFs) &&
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

        if (_dataServer.TryGetCoreRecordDrive(routerHostUid, "ManifestService", out var manHostComp, out var manDrive, out var manFs) &&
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

    private DatabaseVirtualFile LoadOrInitDb(
        EntityUid driveUid,
        FileSystemComponent fs,
        string path,
        string name,
        string dir,
        string tableName)
    {
        if (_fileSystem.TryGetFile<DatabaseVirtualFile>(driveUid, path, out var existing, fs))
            return (DatabaseVirtualFile) existing.Clone();

        return new DatabaseVirtualFile
        {
            Name = name,
            Extension = "db",
            Directory = dir,
            TableName = tableName,
            Size = 128
        };
    }

    private static int FindNextNumericKey(IReadOnlyDictionary<string, string> data, string prefix)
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

    private (Entity<NetworkCoreOsProgramComponent> Prog, EntityUid CompUid, EntityUid RouterHostUid)? FindOperationalAutoSyncCore()
    {
        (Entity<NetworkCoreOsProgramComponent> Prog, EntityUid CompUid, EntityUid RouterHostUid)? debugFallback = null;
        var query = EntityQueryEnumerator<NetworkCoreOsProgramComponent, ProgramComponent>();
        while (query.MoveNext(out var progUid, out var coreComp, out var prog))
        {
            if (!coreComp.AutoSyncRecords || prog.Computer is not { } compUid)
                continue;

            if (!_computerQuery.TryComp(compUid, out var oxyd) || !oxyd.IsBooted || oxyd.NetworkWireCut)
                continue;

            var hostUid = oxyd.HostMachine is { } hm && Exists(hm) ? hm : compUid;
            if (!_router.IsRouterOperational(hostUid))
                continue;

            if (HasComp<DebugFallbackNetworkEntityComponent>(hostUid) || HasComp<DebugFallbackNetworkEntityComponent>(compUid))
            {
                debugFallback ??= ((progUid, coreComp), compUid, hostUid);
                continue;
            }

            return ((progUid, coreComp), compUid, hostUid);
        }

        return debugFallback;
    }

    private bool TryResolveRouterHost(EntityUid compUid, out Entity<NetworkRouterComponent> router)
    {
        router = default;
        if (_computerQuery.TryComp(compUid, out var oxyd) &&
            oxyd.HostMachine is { } hm &&
            _routerQuery.TryComp(hm, out var rComp))
        {
            router = (hm, rComp);
            return true;
        }

        if (_router.FindNearestRouter(compUid) is { } found)
        {
            router = found;
            return true;
        }

        return false;
    }

    private void AppendSyncLog(NetworkCoreOsProgramComponent comp, string line)
    {
        var ts = TimeSpan.FromSeconds(Math.Truncate(_timing.CurTime.TotalSeconds)).ToString(@"hh\:mm\:ss");
        comp.SyncLogs.Add($"[{ts}] {line}");
        while (comp.SyncLogs.Count > MaxSyncLogs)
            comp.SyncLogs.RemoveAt(0);
    }

    public void RefreshAllCoreUis()
    {
        var query = EntityQueryEnumerator<NetworkCoreOsProgramComponent>();
        while (query.MoveNext(out var uid, out _))
        {
            if (_ui.IsUiOpen(uid, ProgramUiKey.Key))
                UpdateCoreUi(uid);
        }
    }

    public void UpdateCoreUi(EntityUid progUid)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        if (!TryComp<NetworkCoreOsProgramComponent>(progUid, out var coreComp) ||
            !_programQuery.TryComp(progUid, out var prog) ||
            prog.Computer is not { } compUid ||
            !_computerQuery.TryComp(compUid, out var comp))
        {
            return;
        }

        var stats = _statsQuery.CompOrNull(compUid) ?? EnsureComp<ComputerStatsComponent>(compUid);
        var hostName = comp.HostMachine is { } hm && Exists(hm) ? MetaData(hm).EntityName : MetaData(compUid).EntityName;
        var guid = _router.EnsureDeviceGuid(compUid);

        var dataServerOnline = false;
        var dataServerSummary = "None online (using local Router HDD)";
        var onlineServerNames = new List<string>();
        foreach (var (sUid, _) in _router.GetReachableDevicesWithComp<DataServerComponent>(compUid))
        {
            if (_dataServer.IsDebugFallbackServer(sUid))
                continue;

            var sComp = _router.UnwrapComputerEntity(sUid);
            if (_router.IsRouterOperational(sUid) && _router.HasActiveNetworkCard(sComp))
            {
                onlineServerNames.Add($"{_dataServer.GetServerDisplayName(sUid)} [{_router.EnsureDeviceGuid(sComp)}]");
            }
        }
        if (onlineServerNames.Count > 0)
        {
            dataServerOnline = true;
            dataServerSummary = string.Join(", ", onlineServerNames);
        }

        var routerAdmin = _router.BuildRouterUiState(compUid, coreComp.LastSyncSummary);

        var connectedDevices = 0;
        var activeConns = 0;
        var blacklisted = 0;
        var packets = 0;
        var connectedCameras = 0;

        if (TryResolveRouterHost(compUid, out var routerEnt))
        {
            connectedDevices = routerEnt.Comp.ConnectedDevices.Count;
            activeConns = routerEnt.Comp.ActiveConnections.Count;
            blacklisted = routerEnt.Comp.BlacklistedGuids.Count;
            packets = routerEnt.Comp.RecordedPackets.Count;
            connectedCameras = EntityManager.System<Cameras.OxydCameraSystem>().CountCamerasForRouter(routerEnt);
        }

        var (installed, running) = BuildProgramLists(compUid, comp);
        NetEntity? activeChild = comp.ActiveProgram is { } ap && Exists(ap) && ap != progUid
            ? GetNetEntity(ap)
            : null;

        var hw = _osPrograms.BuildHardwareSummary(compUid, comp, stats);
        var mirroredPorts = _computer.GetMirroredPorts(compUid, comp);
        var authLabel = _computer.GetEffectiveOsAuthDisplayLabel(compUid, comp);
        string? diskName = null;
        if (_computer.TryGetInsertedDisk(compUid, out _, out _, out var insDiskName))
            diskName = insDiskName;

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
        {
            _ui.SetUiState(progUid, ProgramUiKey.Key, new NetworkCoreOsUiState(
                hostName,
                guid,
                coreComp.CurrentTab,
                coreComp.AutoSyncRecords,
                coreComp.AutoSyncCount,
                coreComp.LastSyncSummary,
                dataServerOnline,
                dataServerSummary,
                connectedDevices,
                connectedCameras,
                activeConns,
                blacklisted,
                packets,
                hw,
                new List<string>(coreComp.SyncLogs),
                installed,
                running,
                activeChild,
                mirroredPorts,
                string.IsNullOrWhiteSpace(authLabel) ? null : authLabel,
                diskName,
                routerAdmin));
        }
    }

    private (List<OsProgramEntryDto> Installed, List<OsProgramEntryDto> Running) BuildProgramLists(EntityUid compUid, OxydComputerComponent comp)
    {
        var installed = new List<OsProgramEntryDto>();
        var running = new List<OsProgramEntryDto>();
        var runningByPath = new Dictionary<string, EntityUid>(StringComparer.OrdinalIgnoreCase);

        foreach (var rUid in comp.RunningPrograms)
        {
            if (!Exists(rUid) || !_programQuery.TryComp(rUid, out var rProg))
                continue;

            var rEntry = new OsProgramEntryDto(
                GetNetEntity(rUid),
                rProg.ExecutablePath,
                rProg.Title,
                rProg.Prototype ?? string.Empty,
                rProg.Icon,
                rProg.RamUsageMb,
                rProg.CpuUsagePercent,
                isRunning: true,
                isBootProgram: rProg.IsBootProgram);
            running.Add(rEntry);
            if (!string.IsNullOrEmpty(rProg.ExecutablePath))
                runningByPath[rProg.ExecutablePath] = rUid;
        }

        if (_fileSystem.TryFindFileSystem(compUid, out _, out var fs))
        {
            foreach (var f in fs.Files.Values)
            {
                if (f is not ProgramVirtualFile pvf || !SharedFileSystemSystem.IsAppExecutable(pvf))
                    continue;

                var isRun = runningByPath.TryGetValue(pvf.FullPath, out var rUid);
                var isBoot = isRun && comp.BootProgram == rUid;
                installed.Add(new OsProgramEntryDto(
                    isRun ? GetNetEntity(rUid) : null,
                    pvf.FullPath,
                    pvf.Title,
                    pvf.ProgramId,
                    null,
                    pvf.RamUsageMb,
                    0f,
                    isRunning: isRun,
                    isBootProgram: isBoot));
            }
        }

        return (installed, running);
    }
}
