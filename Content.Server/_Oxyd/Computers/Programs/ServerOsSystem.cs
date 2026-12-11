using System.Linq;
using Content.Server._Oxyd.Computers.Network;
using Content.Server._Oxyd.Computers.Servers;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared.Access;
using Robust.Server.GameObjects;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Server runtime for the Universal Server OS (<see cref="DataServerOsProgramComponent"/> / <c>/bin/server_os.ntos</c>).
/// Resolves declared <see cref="ServerServicePrototype"/> services from the OS and host <see cref="DataServerComponent"/>,
/// launches always-running applications configured in <c>/sys/boot.cfg</c>, and manages server configuration.
/// </summary>
public sealed partial class ServerOsSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;
    [Dependency] private OsProgramSystem _osPrograms = default!;
    [Dependency] private DataServerSystem _dataServer = default!;
    [Dependency] private SharedFileSystemSystem _fileSystem = default!;
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private UserInterfaceSystem _ui = default!;
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<ComputerStatsComponent> _statsQuery = default!;

    private static readonly ProtoId<AccessLevelPrototype> SystemAdminAccess = "SystemAdmin";

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<DataServerOsProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnBuiOpened);
            subs.Event<OsSetViewMessage>(OnSetView);
            subs.Event<OsLaunchProgramMessage>(OnLaunchProgram);
            subs.Event<OsSwitchProgramMessage>(OnSwitchProgram);
            subs.Event<OsCloseProgramMessage>(OnCloseProgram);
            subs.Event<OsHardwareActionMessage>(OnHardwareAction);
            subs.Event<OsInvokeDevicePortMessage>(OnInvokePort);
            subs.Event<OsShutDownMessage>(OnShutDown);
            subs.Event<OsLogoutAuthMessage>(OnLogoutAuth);
            subs.Event<OsSwipeAuthMessage>(OnSwipeAuth);
            subs.Event<OsSetNetworkMessage>(OnSetNetwork);
            subs.Event<OsDisconnectNetworkMessage>(OnDisconnectNetwork);
            subs.Event<ServerOsSetNameMessage>(OnSetServerName);
            subs.Event<ServerOsToggleServiceMessage>(OnToggleService);
            subs.Event<ServerOsToggleBootAppMessage>(OnToggleBootApp);
            subs.Event<ServerOsToggleRemoteControlMessage>(OnToggleRemoteControl);
        });
    }

    [SubscribeLocalEvent]
    private void OnStartup(Entity<DataServerOsProgramComponent> ent, ref ProgramStartupEvent args)
    {
        if (!ent.Comp.DefaultAppsLaunched && _computerQuery.TryComp(args.ComputerUid, out var comp))
        {
            ent.Comp.DefaultAppsLaunched = true;
            LaunchServiceAndStartupApps(ent.Comp, args.ComputerUid, comp);
        }

        UpdateUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnActivated(Entity<DataServerOsProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdateUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnHardwareChanged(Entity<DataServerOsProgramComponent> ent, ref ComputerHardwareChangedEvent args)
    {
        UpdateUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnFileSystemChanged(Entity<DataServerOsProgramComponent> ent, ref FileSystemChangedEvent args)
    {
        UpdateUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnOsAuthChanged(Entity<DataServerOsProgramComponent> ent, ref ComputerOsAuthChangedEvent args)
    {
        UpdateUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnActiveChildChanged(Entity<DataServerOsProgramComponent> ent, ref OsActiveChildChangedEvent args)
    {
        if (args.FromClose)
        {
            if (ent.Comp.CurrentView == OsShellView.ActiveApp && args.ActiveChildProgram == null)
            {
                ent.Comp.CurrentView = OsShellView.Home;
                Dirty(ent);
            }
        }
        else
        {
            if (args.ActiveChildProgram != null)
                ent.Comp.CurrentView = OsShellView.ActiveApp;
            else if (ent.Comp.CurrentView == OsShellView.ActiveApp)
                ent.Comp.CurrentView = OsShellView.Home;
            Dirty(ent);
        }

        UpdateUi(ent.Owner);
    }

    private void OnBuiOpened(Entity<DataServerOsProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        UpdateUi(ent.Owner);
    }

    private void OnSetView(Entity<DataServerOsProgramComponent> ent, ref OsSetViewMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
        {
            UpdateUi(ent.Owner);
            return;
        }

        ent.Comp.CurrentView = args.View;
        Dirty(ent);

        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
        {
            if (args.View != OsShellView.ActiveApp)
                _computer.SwitchActiveProgram(compUid, ent.Owner);
            else if (_computerQuery.TryComp(compUid, out var comp))
            {
                var child = comp.RunningPrograms.FirstOrDefault(p => p != ent.Owner && Exists(p));
                if (child != EntityUid.Invalid)
                    _computer.SwitchActiveProgram(compUid, child);
            }
        }

        UpdateUi(ent.Owner);
    }

    private void OnLaunchProgram(Entity<DataServerOsProgramComponent> ent, ref OsLaunchProgramMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyEntityAction))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
        {
            UpdateUi(ent.Owner);
            return;
        }

        var path = ComputerRateLimitSystem.Clamp(args.ExecutablePath, 192);
        if (_computer.TryLaunchExecutable(compUid, path, out var childUid, out var err, args.Actor) && childUid != null)
        {
            _computer.SwitchActiveProgram(compUid, childUid.Value);
            ent.Comp.CurrentView = OsShellView.ActiveApp;
            Dirty(ent);
        }
        else if (!string.IsNullOrEmpty(err))
        {
            _computer.SendProgramActionToast(ent.Owner, err, args.Actor, ComputerToastSeverity.Error);
        }

        UpdateUi(ent.Owner);
    }

    private void OnSwitchProgram(Entity<DataServerOsProgramComponent> ent, ref OsSwitchProgramMessage args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
        {
            UpdateUi(ent.Owner);
            return;
        }

        if (!TryGetEntity(args.ProgramEntity, out var targetUid) ||
            !_computerQuery.TryComp(compUid, out var comp) ||
            !comp.RunningPrograms.Contains(targetUid.Value))
        {
            return;
        }

        _computer.SwitchActiveProgram(compUid, targetUid.Value);
        ent.Comp.CurrentView = OsShellView.ActiveApp;
        Dirty(ent);
        UpdateUi(ent.Owner);
    }

    private void OnCloseProgram(Entity<DataServerOsProgramComponent> ent, ref OsCloseProgramMessage args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
        {
            UpdateUi(ent.Owner);
            return;
        }

        if (!TryGetEntity(args.ProgramEntity, out var targetUid) || targetUid == ent.Owner)
            return;

        if (!_computerQuery.TryComp(compUid, out var comp) || !comp.RunningPrograms.Contains(targetUid.Value))
            return;

        if (_programQuery.TryComp(targetUid.Value, out var targetProg) &&
            IsBootAlwaysRunApp(compUid, targetProg.ExecutablePath))
        {
            _computer.SendProgramActionToast(
                ent.Owner,
                $"Cannot close '{targetProg.Title}' — configured as an always-run app in /sys/boot.cfg.",
                args.Actor,
                ComputerToastSeverity.Warning);
            return;
        }

        _computer.CloseProgram(compUid, targetUid.Value);
        if (comp.ActiveProgram == null || comp.ActiveProgram == ent.Owner)
        {
            ent.Comp.CurrentView = OsShellView.Home;
            Dirty(ent);
        }

        UpdateUi(ent.Owner);
    }

    private void OnHardwareAction(Entity<DataServerOsProgramComponent> ent, ref OsHardwareActionMessage args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
        {
            UpdateUi(ent.Owner);
            return;
        }

        _osPrograms.HandleSharedHardwareAction(compUid, args.Actor, args.Action, args.Argument, "SERVER OS");

        UpdateUi(ent.Owner);
    }

    private void OnInvokePort(Entity<DataServerOsProgramComponent> ent, ref OsInvokeDevicePortMessage args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
        {
            UpdateUi(ent.Owner);
            return;
        }

        _computer.TryInvokeDeviceLinkPort(
            compUid,
            ComputerRateLimitSystem.Clamp(args.PortId, 64),
            args.IsHostPort,
            ComputerRateLimitSystem.Clamp(args.Command, 64),
            ComputerRateLimitSystem.Clamp(args.Argument, 256),
            out _,
            args.Actor);

        UpdateUi(ent.Owner);
    }

    private void OnShutDown(Entity<DataServerOsProgramComponent> ent, ref OsShutDownMessage args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
        {
            UpdateUi(ent.Owner);
            return;
        }

        _computer.ShutDownComputer(compUid, manualShutdown: true);
    }

    private void OnLogoutAuth(Entity<DataServerOsProgramComponent> ent, ref OsLogoutAuthMessage args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
        {
            UpdateUi(ent.Owner);
            return;
        }

        _computer.TryLogoutOsSession(compUid, args.Actor, out _);
        UpdateUi(ent.Owner);
    }

    private void OnSwipeAuth(Entity<DataServerOsProgramComponent> ent, ref OsSwipeAuthMessage args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
        {
            UpdateUi(ent.Owner);
            return;
        }

        _computer.TryAuthenticateOsSessionFromActor(compUid, args.Actor, out _);
        UpdateUi(ent.Owner);
    }

    private void OnSetNetwork(Entity<DataServerOsProgramComponent> ent, ref OsSetNetworkMessage args)
    {
        _osPrograms.ApplyNetworkConfig(ent.Owner, args.Actor, args.Ssid, args.Password);
        UpdateUi(ent.Owner);
    }

    private void OnDisconnectNetwork(Entity<DataServerOsProgramComponent> ent, ref OsDisconnectNetworkMessage args)
    {
        _osPrograms.DisconnectNetwork(ent.Owner, args.Actor);
        UpdateUi(ent.Owner);
    }

    private void OnSetServerName(Entity<DataServerOsProgramComponent> ent, ref ServerOsSetNameMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _) ||
            !HasServerAdminAccess(compUid, args.Actor, ent.Owner))
        {
            UpdateUi(ent.Owner);
            return;
        }

        if (!_dataServer.TryGetDataServer(compUid, out var dsEnt))
        {
            _computer.SendProgramActionToast(ent.Owner, "No DataServer component bound to this host.", args.Actor, ComputerToastSeverity.Warning);
            return;
        }

        var cleaned = ComputerRateLimitSystem.Clamp((args.ServerName ?? string.Empty).Trim(), 48);
        dsEnt.Comp.ServerName = cleaned;
        Dirty(dsEnt);

        _router.RefreshAllRouterProgramUis();
        var display = _dataServer.GetServerDisplayName(dsEnt.Owner);
        _computer.SendProgramActionToast(
            ent.Owner,
            string.IsNullOrEmpty(cleaned) ? $"Server advertised name reset to '{display}'." : $"Server advertised name set to '{display}'.",
            args.Actor,
            ComputerToastSeverity.Success);
        UpdateUi(ent.Owner);
    }

    private void OnToggleService(Entity<DataServerOsProgramComponent> ent, ref ServerOsToggleServiceMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _) ||
            !HasServerAdminAccess(compUid, args.Actor, ent.Owner))
        {
            UpdateUi(ent.Owner);
            return;
        }

        if (!_proto.TryIndex<ServerServicePrototype>(args.ServiceId, out var svcProto))
            return;

        if (!_dataServer.TryGetDataServer(compUid, out var dsEnt))
        {
            _computer.SendProgramActionToast(ent.Owner, "No DataServer component bound to this host.", args.Actor, ComputerToastSeverity.Warning);
            return;
        }

        var svcName = string.IsNullOrWhiteSpace(svcProto.Name) ? svcProto.ID : svcProto.Name;
        var enabled = !dsEnt.Comp.ServerProtocols.Contains(svcProto.ID);
        if (enabled)
        {
            if (svcProto.UniqueInNetwork &&
                _router.HasOtherServerWithServiceOnNetwork(dsEnt.Owner, svcProto.ID, out _))
            {
                _computer.SendProgramActionToast(
                    ent.Owner,
                    $"Service '{svcName}' is already provided by another server on this network.",
                    args.Actor,
                    ComputerToastSeverity.Warning);
                UpdateUi(ent.Owner);
                return;
            }

            dsEnt.Comp.ServerProtocols.Add(svcProto.ID);
        }
        else
        {
            dsEnt.Comp.ServerProtocols.Remove(svcProto.ID);
            ent.Comp.DeclaredServices.RemoveAll(id => string.Equals(id.Id, svcProto.ID, StringComparison.OrdinalIgnoreCase));
            Dirty(ent);
        }

        Dirty(dsEnt);
        _router.UpdateDeviceGroupingTags(dsEnt.Owner);
        _router.RefreshAllRouterProgramUis();

        _computer.SendProgramActionToast(
            ent.Owner,
            enabled ? $"Enabled service '{svcName}'." : $"Disabled service '{svcName}'.",
            args.Actor,
            ComputerToastSeverity.Info);
        UpdateUi(ent.Owner);
    }

    private void OnToggleBootApp(Entity<DataServerOsProgramComponent> ent, ref ServerOsToggleBootAppMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _) ||
            !HasServerAdminAccess(compUid, args.Actor, ent.Owner))
        {
            UpdateUi(ent.Owner);
            return;
        }

        if (!_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs) || driveUid == null || fs == null)
        {
            _computer.SendProgramActionToast(ent.Owner, "No hard drive available.", args.Actor, ComputerToastSeverity.Error);
            return;
        }

        var normalized = SharedFileSystemSystem.NormalizePath(ComputerRateLimitSystem.Clamp(args.ExecutablePath, 192));
        if (!fs.Files.TryGetValue(normalized, out var file) ||
            file is not ProgramVirtualFile pvf ||
            !SharedFileSystemSystem.IsAppExecutable(pvf))
        {
            _computer.SendProgramActionToast(ent.Owner, $"Executable '{normalized}' not found on drive.", args.Actor, ComputerToastSeverity.Warning);
            return;
        }

        var apps = _fileSystem.GetBootAlwaysRunApps(fs);
        var idx = apps.FindIndex(a => string.Equals(a, normalized, StringComparison.OrdinalIgnoreCase));
        var added = idx < 0;
        if (added)
            apps.Add(normalized);
        else
            apps.RemoveAt(idx);

        if (!_fileSystem.SetBootAlwaysRunApps(driveUid.Value, fs, apps))
        {
            _computer.SendProgramActionToast(ent.Owner, "Failed to update /sys/boot.cfg (drive full or read-only).", args.Actor, ComputerToastSeverity.Error);
            return;
        }

        _computer.SendProgramActionToast(
            ent.Owner,
            added ? $"Added '{normalized}' to /sys/boot.cfg always-run." : $"Removed '{normalized}' from /sys/boot.cfg always-run.",
            args.Actor,
            ComputerToastSeverity.Info);
        UpdateUi(ent.Owner);
    }

    private void OnToggleRemoteControl(Entity<DataServerOsProgramComponent> ent, ref ServerOsToggleRemoteControlMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid ||
            !_computerQuery.TryComp(compUid, out var comp))
        {
            return;
        }

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
        {
            UpdateUi(ent.Owner);
            return;
        }

        if (!_computer.IsJailbrokenOs(compUid, comp) &&
            !_computer.HasAnyAccessTag(
                compUid,
                args.Actor,
                new[] { SystemAdminAccess },
                out _,
                comp: comp,
                includeSystemAdmin: true))
        {
            _computer.SendProgramActionToast(ent.Owner, "Permission denied (SystemAdmin clearance required).", args.Actor, ComputerToastSeverity.Error);
            UpdateUi(ent.Owner);
            return;
        }

        comp.AllowRemoteControl = !comp.AllowRemoteControl;
        Dirty(compUid, comp);

        _computer.SendProgramActionToast(
            ent.Owner,
            comp.AllowRemoteControl ? "Remote control enabled." : "Remote control disabled.",
            args.Actor,
            ComputerToastSeverity.Info);
        UpdateUi(ent.Owner);
    }

    public HashSet<string> ResolveEnabledServiceIds(DataServerOsProgramComponent osComp, EntityUid compUid)
    {
        var enabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var id in osComp.DeclaredServices)
        {
            if (!string.IsNullOrWhiteSpace(id))
                enabled.Add(id);
        }

        if (_dataServer.TryGetDataServer(compUid, out var dsEnt))
        {
            foreach (var protoId in dsEnt.Comp.ServerProtocols)
            {
                if (!string.IsNullOrWhiteSpace(protoId))
                    enabled.Add(protoId);
            }
        }

        return enabled;
    }

    private bool IsBootAlwaysRunApp(EntityUid compUid, string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            return false;

        if (!_fileSystem.TryFindFileSystem(compUid, out _, out var fs) || fs == null)
            return false;

        var normalized = SharedFileSystemSystem.NormalizePath(executablePath);
        foreach (var appPath in _fileSystem.GetBootAlwaysRunApps(fs))
        {
            if (string.Equals(appPath, normalized, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private bool HasServerAdminAccess(EntityUid compUid, EntityUid actor, EntityUid progUid)
    {
        if (_computer.IsJailbrokenOs(compUid) ||
            _computer.HasAnyAccessTag(compUid, actor, new[] { SystemAdminAccess }, out _, includeSystemAdmin: true))
        {
            return true;
        }

        _computer.SendProgramActionToast(progUid, "Permission denied (SystemAdmin clearance required).", actor, ComputerToastSeverity.Error);
        return false;
    }

    private void LaunchServiceAndStartupApps(DataServerOsProgramComponent osComp, EntityUid compUid, OxydComputerComponent comp)
    {
        var launched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryLaunch(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !launched.Add(path))
                return;

            _computer.TryLaunchExecutable(compUid, path, out _, out _);
        }

        if (_fileSystem.TryFindFileSystem(compUid, out _, out var fs) && fs != null)
        {
            foreach (var appPath in _fileSystem.GetBootAlwaysRunApps(fs))
                TryLaunch(appPath);
        }

        foreach (var startupPath in comp.EmbeddedStartupApps)
            TryLaunch(startupPath);

        if (!string.IsNullOrWhiteSpace(comp.EmbeddedDefaultAppPath))
            TryLaunch(comp.EmbeddedDefaultAppPath);
    }

    public void UpdateUi(EntityUid progUid)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        if (!TryComp<DataServerOsProgramComponent>(progUid, out var osComp) ||
            !_programQuery.TryComp(progUid, out var prog) ||
            prog.Computer is not { } compUid ||
            !_computerQuery.TryComp(compUid, out var comp))
        {
            return;
        }

        var stats = _statsQuery.CompOrNull(compUid) ?? EnsureComp<ComputerStatsComponent>(compUid);
        var (installed, running) = _osPrograms.BuildProgramLists(compUid, comp);
        var ports = _computer.GetMirroredPorts(compUid, comp);
        var hwSummary = _osPrograms.BuildHardwareSummary(compUid, comp, stats);

        string? diskName = null;
        if (_computer.TryGetInsertedDisk(compUid, out _, out _, out var insDiskName))
            diskName = insDiskName;

        _fileSystem.TryFindFileSystem(compUid, out _, out var fs);
        var bootAlwaysRunApps = _fileSystem.GetBootAlwaysRunApps(fs);
        var enabledIds = ResolveEnabledServiceIds(osComp, compUid);
        var services = _proto.EnumeratePrototypes<ServerServicePrototype>()
            .OrderBy(s => string.IsNullOrWhiteSpace(s.Name) ? s.ID : s.Name, StringComparer.OrdinalIgnoreCase)
            .Select(s => new ServerServiceEntryDto(
                s.ID,
                string.IsNullOrWhiteSpace(s.Name) ? s.ID : s.Name,
                s.Description,
                new List<string>(s.RequiredApps),
                enabledIds.Contains(s.ID),
                _dataServer.HasRequiredAppsForService(fs, s.ID)))
            .ToList();

        var serverName = _dataServer.TryGetDataServer(compUid, out var dsEnt)
            ? dsEnt.Comp.ServerName
            : string.Empty;

        var authLabel = _computer.GetEffectiveOsAuthDisplayLabel(compUid, comp);

        NetEntity? activeChild = comp.ActiveProgram is { } ap && Exists(ap) && ap != progUid
            ? GetNetEntity(ap)
            : null;

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
        {
            _ui.SetUiState(progUid, ProgramUiKey.Key, new ServerOsUiState(
                comp.HostTitle,
                comp.HostSubtitle,
                comp.BorderColor,
                serverName,
                diskName,
                osComp.CurrentView,
                activeChild,
                services,
                bootAlwaysRunApps,
                installed,
                running,
                ports,
                hwSummary,
                string.IsNullOrWhiteSpace(authLabel) ? null : authLabel));
        }
    }
}
