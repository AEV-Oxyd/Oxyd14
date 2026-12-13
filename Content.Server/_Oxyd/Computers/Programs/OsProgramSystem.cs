using System.Linq;
using Content.Server._Oxyd.Computers.Network;
using Content.Server._Oxyd.Computers.Servers;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Packets;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Access;
using Content.Shared.Access.Components;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Lock;
using Content.Shared.PDA;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Unified server shell controller for all interactive Operating System boot programs
/// (<see cref="OsShellComponent"/>): Desktop NTOS (<see cref="OsProgramComponent"/>),
/// Embedded OS (<see cref="EmbeddedOsProgramComponent"/>), PDA OS (<see cref="PdaOsProgramComponent"/>),
/// Server OS (<see cref="DataServerOsProgramComponent"/>), and Network Core OS (<see cref="NetworkCoreOsProgramComponent"/>).
/// Centralizes common BUI messages, child-app lifecycle, hardware/network/auth actions, and UI refresh dispatch.
/// </summary>
public sealed partial class OsProgramSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private SharedFileSystemSystem _fileSystem = default!;
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private DataServerSystem _dataServer = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private LockSystem _lock = default!;
    [Dependency] private ItemSlotsSystem _itemSlots = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;

    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<ComputerStatsComponent> _statsQuery = default!;
    [Dependency] private EntityQuery<OsShellComponent> _shellQuery = default!;
    [Dependency] private EntityQuery<PdaComponent> _pdaQuery = default!;

    private static readonly ProtoId<AccessLevelPrototype> SystemAdminAccess = "SystemAdmin";

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<OsShellComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnShellBuiOpened);
            subs.Event<OsSetViewMessage>(OnShellSetView);
            subs.Event<OsLaunchProgramMessage>(OnShellLaunchProgram);
            subs.Event<OsSwitchProgramMessage>(OnShellSwitchProgram);
            subs.Event<OsCloseProgramMessage>(OnShellCloseProgram);
            subs.Event<OsHardwareActionMessage>(OnShellHardwareAction);
            subs.Event<OsInvokeDevicePortMessage>(OnShellInvokePort);
            subs.Event<OsShutDownMessage>(OnShellShutDown);
            subs.Event<OsLogoutAuthMessage>(OnShellLogoutAuth);
            subs.Event<OsSwipeAuthMessage>(OnShellSwipeAuth);
            subs.Event<OsSetNetworkMessage>(OnShellSetNetwork);
            subs.Event<OsDisconnectNetworkMessage>(OnShellDisconnectNetwork);
        });
    }

    // =========================================================================
    // SHARED OS SHELL LIFECYCLE & EVENTS
    // =========================================================================

    [SubscribeLocalEvent]
    private void OnShellHardwareChanged(Entity<OsShellComponent> ent, ref ComputerHardwareChangedEvent args)
    {
        RequestShellUiRefresh(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnShellAuthChanged(Entity<OsShellComponent> ent, ref ComputerOsAuthChangedEvent args)
    {
        RequestShellUiRefresh(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnShellFileSystemChanged(Entity<OsShellComponent> ent, ref FileSystemChangedEvent args)
    {
        RequestShellUiRefresh(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnShellActivated(Entity<OsShellComponent> ent, ref ProgramActivatedEvent args)
    {
        RequestShellUiRefresh(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnShellDeviceLinkReceived(Entity<OsShellComponent> ent, ref ProgramDeviceLinkReceivedEvent args)
    {
        RequestShellUiRefresh(ent.Owner);
    }

    private void OnShellBuiOpened(Entity<OsShellComponent> ent, ref BoundUIOpenedEvent args)
    {
        RequestShellUiRefresh(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnShellActiveChildChanged(Entity<OsShellComponent> ent, ref OsActiveChildChangedEvent args)
    {
        if (ent.Comp.UseCustomViewTabs)
            return;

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

        RequestShellUiRefresh(ent.Owner);
    }

    // =========================================================================
    // SHARED OS SHELL BUI MESSAGE HANDLERS
    // =========================================================================

    private void OnShellSetView(Entity<OsShellComponent> ent, ref OsSetViewMessage args)
    {
        if (ent.Comp.UseCustomViewTabs)
            return;

        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _, checkHostLock: !ent.Comp.RespectHostLock))
        {
            RequestShellUiRefresh(ent.Owner);
            return;
        }

        if (ent.Comp.RespectHostLock &&
            _programQuery.TryComp(ent.Owner, out var lockProg) &&
            lockProg.Computer is { } lockCompUid &&
            _computer.IsHostLocked(lockCompUid))
        {
            if (ent.Comp.CurrentView != OsShellView.ActiveApp)
            {
                ent.Comp.CurrentView = OsShellView.ActiveApp;
                Dirty(ent);
            }

            RequestShellUiRefresh(ent.Owner);
            return;
        }

        var prevView = ent.Comp.CurrentView;
        var nextView = args.View;
        ent.Comp.CurrentView = nextView;
        Dirty(ent);

        if (_programQuery.TryComp(ent.Owner, out var prog) &&
            prog.Computer is { } compUid &&
            _computerQuery.TryComp(compUid, out var comp))
        {
            if (ent.Comp.SwitchToBootOnNonAppView)
            {
                if (nextView != OsShellView.ActiveApp)
                {
                    _computer.SwitchActiveProgram(compUid, ent.Owner);
                }
                else
                {
                    var child = comp.RunningPrograms.FirstOrDefault(p => p != ent.Owner && Exists(p));
                    if (child != EntityUid.Invalid)
                        _computer.SwitchActiveProgram(compUid, child);
                }
            }
            else if (comp.ActiveProgram is { Valid: true } activeProg &&
                     activeProg != ent.Owner &&
                     Exists(activeProg))
            {
                if (prevView == OsShellView.ActiveApp && nextView != OsShellView.ActiveApp)
                {
                    var deactEv = new ProgramDeactivatedEvent(compUid, activeProg);
                    RaiseLocalEvent(activeProg, ref deactEv);
                }
                else if (prevView != OsShellView.ActiveApp && nextView == OsShellView.ActiveApp)
                {
                    var actEv = new ProgramActivatedEvent(compUid, activeProg);
                    RaiseLocalEvent(activeProg, ref actEv);
                }
            }
        }

        RequestShellUiRefresh(ent.Owner);
    }

    private void OnShellLaunchProgram(Entity<OsShellComponent> ent, ref OsLaunchProgramMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyEntityAction))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
        {
            RequestShellUiRefresh(ent.Owner);
            return;
        }

        var execPath = ComputerRateLimitSystem.Clamp(args.ExecutablePath, 192);
        if (_computer.TryLaunchExecutable(compUid, execPath, out var childUid, out var launchErr, args.Actor) && childUid != null)
        {
            if (ent.Comp.SwitchToBootOnNonAppView)
                _computer.SwitchActiveProgram(compUid, childUid.Value);

            if (!ent.Comp.UseCustomViewTabs)
            {
                ent.Comp.CurrentView = OsShellView.ActiveApp;
                Dirty(ent);
            }
        }
        else if (!string.IsNullOrWhiteSpace(launchErr))
        {
            _computer.SendComputerToast(compUid, launchErr, ComputerToastSeverity.Error, ent.Comp.SourceTitle, args.Actor);
        }

        RequestShellUiRefresh(ent.Owner);
    }

    private void OnShellSwitchProgram(Entity<OsShellComponent> ent, ref OsSwitchProgramMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
        {
            RequestShellUiRefresh(ent.Owner);
            return;
        }

        if (TryGetEntity(args.ProgramEntity, out var target) &&
            _computer.SwitchActiveProgram(compUid, target.Value, actor: args.Actor))
        {
            if (!ent.Comp.UseCustomViewTabs)
            {
                ent.Comp.CurrentView = OsShellView.ActiveApp;
                Dirty(ent);
            }
        }

        RequestShellUiRefresh(ent.Owner);
    }

    private void OnShellCloseProgram(Entity<OsShellComponent> ent, ref OsCloseProgramMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyEntityAction))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
        {
            RequestShellUiRefresh(ent.Owner);
            return;
        }

        if (!TryGetEntity(args.ProgramEntity, out var target) || target.Value == ent.Owner)
            return;

        var beforeEv = new OsShellBeforeCloseProgramEvent(compUid, target.Value, args.Actor);
        RaiseLocalEvent(ent.Owner, ref beforeEv);
        if (beforeEv.Cancelled)
        {
            RequestShellUiRefresh(ent.Owner);
            return;
        }

        _computer.CloseProgram(compUid, target.Value);

        if (!ent.Comp.UseCustomViewTabs &&
            _computerQuery.TryComp(compUid, out var comp) &&
            (comp.ActiveProgram == null || comp.ActiveProgram == ent.Owner) &&
            ent.Comp.CurrentView == OsShellView.ActiveApp)
        {
            ent.Comp.CurrentView = OsShellView.Home;
            Dirty(ent);
        }

        RequestShellUiRefresh(ent.Owner);
    }

    private void OnShellHardwareAction(Entity<OsShellComponent> ent, ref OsHardwareActionMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
        {
            RequestShellUiRefresh(ent.Owner);
            return;
        }

        HandleSharedHardwareAction(compUid, args.Actor, args.Action, args.Argument, ent.Comp.SourceTitle);
        RequestShellUiRefresh(ent.Owner);
    }

    private void OnShellInvokePort(Entity<OsShellComponent> ent, ref OsInvokeDevicePortMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
        {
            RequestShellUiRefresh(ent.Owner);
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
        RequestShellUiRefresh(ent.Owner);
    }

    private void OnShellShutDown(Entity<OsShellComponent> ent, ref OsShutDownMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyEntityAction))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
        {
            RequestShellUiRefresh(ent.Owner);
            return;
        }

        _computer.ShutDownComputer(compUid, manualShutdown: true);
    }

    private void OnShellLogoutAuth(Entity<OsShellComponent> ent, ref OsLogoutAuthMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
        {
            RequestShellUiRefresh(ent.Owner);
            return;
        }

        HandleSharedHardwareAction(compUid, args.Actor, ComputerActions.LogoutAuth, string.Empty, ent.Comp.SourceTitle);
        RequestShellUiRefresh(ent.Owner);
    }

    private void OnShellSwipeAuth(Entity<OsShellComponent> ent, ref OsSwipeAuthMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
        {
            RequestShellUiRefresh(ent.Owner);
            return;
        }

        HandleSharedHardwareAction(compUid, args.Actor, ComputerActions.SwipeAuth, string.Empty, ent.Comp.SourceTitle);
        RequestShellUiRefresh(ent.Owner);
    }

    private void OnShellSetNetwork(Entity<OsShellComponent> ent, ref OsSetNetworkMessage args)
    {
        ApplyNetworkConfig(ent.Owner, args.Actor, args.Ssid, args.Password);
    }

    private void OnShellDisconnectNetwork(Entity<OsShellComponent> ent, ref OsDisconnectNetworkMessage args)
    {
        DisconnectNetwork(ent.Owner, args.Actor);
    }

    // =========================================================================
    // DESKTOP & EMBEDDED OS SPECIFIC STARTUP & UI STATE
    // =========================================================================

    [SubscribeLocalEvent]
    private void OnOsStartup(Entity<OsProgramComponent> ent, ref ProgramStartupEvent args)
    {
        _computer.SendPacketToHost(args.ComputerUid, ComputerDevicePorts.MachineCommandReceiver, new ComputerPacket("status_request"));
        if (_shellQuery.TryComp(ent.Owner, out var shell) &&
            !shell.DefaultAppLaunched &&
            _computerQuery.TryComp(args.ComputerUid, out var comp))
        {
            shell.DefaultAppLaunched = true;
            LaunchStartupPrograms(args.ComputerUid, comp);
        }

        UpdateOsUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnEmbeddedStartup(Entity<EmbeddedOsProgramComponent> ent, ref ProgramStartupEvent args)
    {
        if (_shellQuery.TryComp(ent.Owner, out var shell))
        {
            if (!shell.DefaultAppLaunched && _computerQuery.TryComp(args.ComputerUid, out var comp))
            {
                shell.DefaultAppLaunched = true;
                LaunchStartupPrograms(args.ComputerUid, comp);
            }
            else if (shell.CurrentView == OsShellView.ActiveApp)
            {
                shell.CurrentView = OsShellView.Home;
                Dirty(ent.Owner, shell);
            }
        }

        UpdateOsUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnDesktopOsRefreshUi(Entity<OsProgramComponent> ent, ref OsShellRefreshUiEvent args)
    {
        UpdateOsUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnEmbeddedOsRefreshUi(Entity<EmbeddedOsProgramComponent> ent, ref OsShellRefreshUiEvent args)
    {
        UpdateOsUi(ent.Owner);
    }

    public void RequestShellUiRefresh(EntityUid progUid)
    {
        if (!_programQuery.TryComp(progUid, out var prog) || prog.Computer is not { } compUid)
            return;

        var ev = new OsShellRefreshUiEvent(progUid, compUid);
        RaiseLocalEvent(progUid, ref ev);
    }

    public void UpdateOsUi(EntityUid progUid)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        if (!_programQuery.TryComp(progUid, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computerQuery.TryComp(compUid, out var comp))
            return;

        var currentView = _shellQuery.TryComp(progUid, out var shell) ? shell.CurrentView : OsShellView.Home;
        var stats = _statsQuery.CompOrNull(compUid) ?? EnsureComp<ComputerStatsComponent>(compUid);
        var (installed, running) = BuildProgramLists(compUid, comp);
        var ports = _computer.GetMirroredPorts(compUid, comp);
        var hwSummary = BuildHardwareSummary(compUid, comp, stats);

        NetEntity? activeChild = comp.ActiveProgram is { } ap && Exists(ap) && ap != progUid
            ? GetNetEntity(ap)
            : null;

        if (HasComp<OsProgramComponent>(progUid))
        {
            string? ownerName = null;
            string? ownerJob = null;
            string? diskName = null;
            var flashlightOn = false;

            if (comp.HostMachine is { } hm && _pdaQuery.TryComp(hm, out var pda))
            {
                ownerName = pda.OwnerName;
                if (pda.ContainedId is { } idUid && TryComp<IdCardComponent>(idUid, out var idCard))
                    ownerJob = idCard.LocalizedJobTitle;
                flashlightOn = pda.FlashlightOn;
            }

            if (_computer.TryGetInsertedDisk(compUid, out _, out _, out var insDiskName))
                diskName = insDiskName;

            var authLabel = _computer.GetEffectiveOsAuthDisplayLabel(compUid, comp);
            var state = new OsUiState(
                comp.HostTitle,
                comp.HostSubtitle,
                comp.BorderColor,
                ownerName,
                ownerJob,
                diskName,
                flashlightOn,
                currentView,
                activeChild,
                installed,
                running,
                ports,
                hwSummary,
                string.IsNullOrWhiteSpace(authLabel) ? null : authLabel);

            _ui.SetUiState(progUid, ProgramUiKey.Key, state);
        }
        else if (HasComp<EmbeddedOsProgramComponent>(progUid))
        {
            var hostName = comp.HostMachine is { } hm && Exists(hm)
                ? MetaData(hm).EntityName
                : MetaData(compUid).EntityName;

            var hasLock = comp.HostMachine is { } lockHost && HasComp<LockComponent>(lockHost);
            var isHostLocked = hasLock && _lock.IsLocked(comp.HostMachine!.Value);
            var authLabel = _computer.GetEffectiveOsAuthDisplayLabel(compUid, comp);

            var state = new EmbeddedOsUiState(
                comp.HostTitle,
                comp.HostSubtitle,
                hostName,
                _router.EnsureDeviceGuid(compUid),
                isHostLocked ? OsShellView.ActiveApp : currentView,
                activeChild,
                installed,
                running,
                ports,
                hwSummary,
                hasLock,
                isHostLocked,
                comp.EmbeddedDefaultAppPath,
                string.IsNullOrWhiteSpace(authLabel) ? null : authLabel);

            _ui.SetUiState(progUid, ProgramUiKey.Key, state);
        }
    }

    private void LaunchStartupPrograms(EntityUid compUid, OxydComputerComponent comp)
    {
        var launchedDefault = false;
        foreach (var path in comp.EmbeddedStartupApps)
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;

            _computer.TryLaunchExecutable(compUid, path, out _, out _);
            if (!string.IsNullOrWhiteSpace(comp.EmbeddedDefaultAppPath) &&
                string.Equals(path, comp.EmbeddedDefaultAppPath, StringComparison.OrdinalIgnoreCase))
            {
                launchedDefault = true;
            }
        }

        if (!launchedDefault && !string.IsNullOrWhiteSpace(comp.EmbeddedDefaultAppPath))
            _computer.TryLaunchExecutable(compUid, comp.EmbeddedDefaultAppPath, out _, out _);
    }
}
