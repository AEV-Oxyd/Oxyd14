using System.Linq;
using Content.Server._Oxyd.Computers.Cameras;
using Content.Server._Oxyd.Computers.Programs;
using Content.Server._Oxyd.Computers.Servers;
using Content.Server.Station.Systems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;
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
/// Record sync &amp; provisioning logic lives in <c>NetworkCoreOsSystem.RecordSync.cs</c>.
/// </summary>
public sealed partial class NetworkCoreOsSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private OxydCameraSystem _cameras = default!;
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

    private const int MaxSyncLogs = 40;

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<NetworkCoreOsProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnCoreBuiOpened);
            subs.Event<BoundUIClosedEvent>(OnCoreBuiClosed);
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

        AppendSyncLog(ent.Comp, "Network Core OS initialized.");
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

    private void OnCoreBuiOpened(Entity<NetworkCoreOsProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        EnsureComp<ActiveOpenNetworkCoreUiComponent>(ent.Owner);
        UpdateCoreUi(ent.Owner);
    }

    private void OnCoreBuiClosed(Entity<NetworkCoreOsProgramComponent> ent, ref BoundUIClosedEvent args)
    {
        if (!_ui.IsUiOpen(ent.Owner, ProgramUiKey.Key))
            RemCompDeferred<ActiveOpenNetworkCoreUiComponent>(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnRefreshUi(Entity<NetworkCoreOsProgramComponent> ent, ref OsShellRefreshUiEvent args)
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
                    ? "Auto-provisioning of new crew ENABLED."
                    : "Auto-provisioning of new crew DISABLED.");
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
                {
                    var routerHostUid = _computerQuery.TryComp(compUid, out var cComp) && cComp.HostMachine is { } hm ? hm : compUid;
                    NotifyOpenRecordProgramsUpdated(routerHostUid, includeManifest: true, includeStationRecords: true, includeCriminalRecords: true, includeWantedList: false);
                }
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

    public void RefreshAllCoreUis(EntityUid? routerUid = null)
    {
        var query = EntityQueryEnumerator<ActiveOpenNetworkCoreUiComponent, NetworkCoreOsProgramComponent>();
        while (query.MoveNext(out var uid, out _, out _))
        {
            if (!_ui.IsUiOpen(uid, ProgramUiKey.Key))
            {
                RemCompDeferred<ActiveOpenNetworkCoreUiComponent>(uid);
                continue;
            }

            if (routerUid is { Valid: true } rUid && !_router.IsProgramAffectedByRouter(uid, rUid))
                continue;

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
            connectedCameras = _cameras.CountCamerasForRouter(routerEnt);
        }

        var (installed, running) = _osPrograms.BuildProgramLists(compUid, comp);
        NetEntity? activeChild = comp.ActiveProgram is { } ap && Exists(ap) && ap != progUid
            ? GetNetEntity(ap)
            : null;

        var hw = _osPrograms.BuildHardwareSummary(compUid, comp, stats);
        var mirroredPorts = _computer.GetMirroredPorts(compUid, comp);
        var authLabel = _computer.GetEffectiveOsAuthDisplayLabel(compUid, comp);
        string? diskName = null;
        if (_computer.TryGetInsertedDisk(compUid, out _, out _, out var insDiskName))
            diskName = insDiskName;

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
