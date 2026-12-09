using System.Linq;
using Content.Server._Oxyd.Computers.Servers;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;
using Robust.Server.GameObjects;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Server runtime for the Universal Server OS (<see cref="DataServerOsProgramComponent"/> / <c>/bin/server_os.ntos</c>).
/// Resolves declared <see cref="ServerServicePrototype"/> services from the OS and host <see cref="DataServerComponent"/>,
/// launches all service-bound always-running applications on boot, and prevents closing required service apps.
/// </summary>
public sealed partial class ServerOsSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private OsProgramSystem _osPrograms = default!;
    [Dependency] private DataServerSystem _dataServer = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private UserInterfaceSystem _ui = default!;
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<ComputerStatsComponent> _statsQuery = default!;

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
            IsServiceRequiredApp(ent.Comp, compUid, targetProg.ExecutablePath))
        {
            _computer.SendProgramActionToast(
                ent.Owner,
                $"Cannot close '{targetProg.Title}' — required by an active server service.",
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

    public List<ServerServicePrototype> ResolveDeclaredServices(DataServerOsProgramComponent osComp, EntityUid compUid)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<ServerServicePrototype>();

        void TryAdd(string serviceId)
        {
            if (string.IsNullOrWhiteSpace(serviceId) || !seen.Add(serviceId))
                return;

            if (_proto.TryIndex<ServerServicePrototype>(serviceId, out var svc))
                result.Add(svc);
        }

        foreach (var id in osComp.DeclaredServices)
            TryAdd(id);

        if (_dataServer.TryGetDataServer(compUid, out var dsEnt))
        {
            foreach (var protoId in dsEnt.Comp.ServerProtocols)
                TryAdd(protoId);
        }

        return result;
    }

    private bool IsServiceRequiredApp(DataServerOsProgramComponent osComp, EntityUid compUid, string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            return false;

        foreach (var svc in ResolveDeclaredServices(osComp, compUid))
        {
            foreach (var appPath in svc.AlwaysRunApps)
            {
                if (string.Equals(appPath, executablePath, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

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

        foreach (var svc in ResolveDeclaredServices(osComp, compUid))
        {
            foreach (var appPath in svc.AlwaysRunApps)
                TryLaunch(appPath);
        }

        foreach (var startupPath in comp.EmbeddedStartupApps)
            TryLaunch(startupPath);

        if (!string.IsNullOrWhiteSpace(comp.EmbeddedDefaultAppPath))
            TryLaunch(comp.EmbeddedDefaultAppPath);
    }

    public void UpdateUi(EntityUid progUid)
    {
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

        var authLabel = _computer.GetEffectiveOsAuthDisplayLabel(compUid, comp);
        var services = ResolveDeclaredServices(osComp, compUid)
            .Select(s => new ServerServiceEntryDto(
                s.ID,
                string.IsNullOrWhiteSpace(s.Name) ? s.ID : s.Name,
                s.Description,
                new List<string>(s.AlwaysRunApps)))
            .ToList();

        NetEntity? activeChild = comp.ActiveProgram is { } ap && Exists(ap) && ap != progUid
            ? GetNetEntity(ap)
            : null;

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
        {
            _ui.SetUiState(progUid, ProgramUiKey.Key, new ServerOsUiState(
                comp.HostTitle,
                comp.HostSubtitle,
                comp.BorderColor,
                diskName,
                osComp.CurrentView,
                activeChild,
                services,
                installed,
                running,
                ports,
                hwSummary,
                string.IsNullOrWhiteSpace(authLabel) ? null : authLabel));
        }
    }
}
