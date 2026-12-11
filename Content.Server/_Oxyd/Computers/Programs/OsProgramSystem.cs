using System.Linq;
using Content.Server._Oxyd.Computers.Network;
using Content.Server.Atmos.Monitor.Components;
using Content.Server.Power.Components;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Packets;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Access.Components;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Lathe;
using Content.Shared.Lock;
using Content.Shared.PDA;
using Content.Shared.PDA.Ringer;
using Content.Shared.Store.Components;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Server logic for both desktop/PDA OS (<see cref="OsProgramComponent"/>) and
/// subsystem Embedded OS (<see cref="EmbeddedOsProgramComponent"/>).
/// Both are entity-based boot programs delivering direct BUI states via ProgramUiKey.Key.
/// </summary>
public sealed partial class OsProgramSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private SharedFileSystemSystem _fileSystem = default!;
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private LockSystem _lock = default!;
    [Dependency] private RecordsProgramsSystem _recordsPrograms = default!;
    [Dependency] private ItemSlotsSystem _itemSlots = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;

    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<ComputerStatsComponent> _statsQuery = default!;
    [Dependency] private EntityQuery<PdaComponent> _pdaQuery = default!;

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<OsProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnOsBuiOpened);
            subs.Event<OsSetViewMessage>(OnOsSetView);
            subs.Event<OsLaunchProgramMessage>(OnOsLaunchProgram);
            subs.Event<OsSwitchProgramMessage>(OnOsSwitchProgram);
            subs.Event<OsCloseProgramMessage>(OnOsCloseProgram);
            subs.Event<OsHardwareActionMessage>(OnOsHardwareAction);
            subs.Event<OsInvokeDevicePortMessage>(OnOsInvokePort);
            subs.Event<OsShutDownMessage>(OnOsShutDown);
            subs.Event<OsLogoutAuthMessage>(OnOsLogoutAuth);
            subs.Event<OsSwipeAuthMessage>(OnOsSwipeAuth);
            subs.Event<OsSetNetworkMessage>(OnOsSetNetwork);
            subs.Event<OsDisconnectNetworkMessage>(OnOsDisconnectNetwork);
        });

        Subs.BuiEvents<EmbeddedOsProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnEmbeddedBuiOpened);
            subs.Event<EmbeddedOsSetViewMessage>(OnEmbeddedSetView);
            subs.Event<EmbeddedOsLaunchProgramMessage>(OnEmbeddedLaunchProgram);
            subs.Event<EmbeddedOsSwitchProgramMessage>(OnEmbeddedSwitchProgram);
            subs.Event<EmbeddedOsCloseProgramMessage>(OnEmbeddedCloseProgram);
            subs.Event<EmbeddedOsInvokePortMessage>(OnEmbeddedInvokePort);
            subs.Event<EmbeddedOsShutDownMessage>(OnEmbeddedShutDown);
            subs.Event<EmbeddedOsSwipeAuthMessage>(OnEmbeddedSwipeAuth);
            subs.Event<EmbeddedOsLogoutAuthMessage>(OnEmbeddedLogoutAuth);
            subs.Event<OsHardwareActionMessage>(OnEmbeddedHardwareAction);
            subs.Event<OsSetNetworkMessage>(OnEmbeddedSetNetwork);
            subs.Event<OsDisconnectNetworkMessage>(OnEmbeddedDisconnectNetwork);
        });
    }

    [SubscribeLocalEvent]
    private void OnOsHardwareChanged(Entity<OsProgramComponent> ent, ref ComputerHardwareChangedEvent args)
    {
        UpdateOsUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnEmbeddedOsHardwareChanged(Entity<EmbeddedOsProgramComponent> ent, ref ComputerHardwareChangedEvent args)
    {
        UpdateOsUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnOsAuthChanged(Entity<OsProgramComponent> ent, ref ComputerOsAuthChangedEvent args)
    {
        UpdateOsUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnEmbeddedOsAuthChanged(Entity<EmbeddedOsProgramComponent> ent, ref ComputerOsAuthChangedEvent args)
    {
        UpdateOsUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnOsFileSystemChanged(Entity<OsProgramComponent> ent, ref FileSystemChangedEvent args)
    {
        UpdateOsUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnEmbeddedOsFileSystemChanged(Entity<EmbeddedOsProgramComponent> ent, ref FileSystemChangedEvent args)
    {
        UpdateOsUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnOsStartup(Entity<OsProgramComponent> ent, ref ProgramStartupEvent args)
    {
        _computer.SendPacketToHost(args.ComputerUid, "MachineCommandReceiver", new ComputerPacket("status_request"));
        if (!ent.Comp.DefaultAppLaunched &&
            _computerQuery.TryComp(args.ComputerUid, out var comp))
        {
            ent.Comp.DefaultAppLaunched = true;
            LaunchStartupPrograms(args.ComputerUid, comp);
        }

        UpdateOsUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnOsActivated(Entity<OsProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdateOsUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnOsDeviceLinkReceived(Entity<OsProgramComponent> ent, ref ProgramDeviceLinkReceivedEvent args)
    {
        UpdateOsUi(ent.Owner);
    }

    private void OnOsBuiOpened(Entity<OsProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        UpdateOsUi(ent.Owner);
    }

    private void OnEmbeddedBuiOpened(Entity<EmbeddedOsProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        UpdateOsUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnOsActiveChildChanged(Entity<OsProgramComponent> ent, ref OsActiveChildChangedEvent args)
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
        UpdateOsUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnEmbeddedActiveChildChanged(Entity<EmbeddedOsProgramComponent> ent, ref OsActiveChildChangedEvent args)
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
        UpdateOsUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnEmbeddedStartup(Entity<EmbeddedOsProgramComponent> ent, ref ProgramStartupEvent args)
    {
        if (!ent.Comp.DefaultAppLaunched &&
            _computerQuery.TryComp(args.ComputerUid, out var comp))
        {
            ent.Comp.DefaultAppLaunched = true;
            LaunchStartupPrograms(args.ComputerUid, comp);
        }
        else if (ent.Comp.CurrentView == OsShellView.ActiveApp)
        {
            ent.Comp.CurrentView = OsShellView.Home;
            Dirty(ent);
        }

        UpdateOsUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnEmbeddedActivated(Entity<EmbeddedOsProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdateOsUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnEmbeddedDeviceLinkReceived(Entity<EmbeddedOsProgramComponent> ent, ref ProgramDeviceLinkReceivedEvent args)
    {
        UpdateOsUi(ent.Owner);
    }

    private void OnOsSetView(Entity<OsProgramComponent> ent, ref OsSetViewMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
            return;

        var prevView = ent.Comp.CurrentView;
        var nextView = args.View;
        ent.Comp.CurrentView = nextView;
        Dirty(ent);

        if (_programQuery.TryComp(ent.Owner, out var prog) &&
            prog.Computer is { } compUid &&
            _computerQuery.TryComp(compUid, out var comp) &&
            comp.ActiveProgram is { Valid: true } activeProg &&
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

        UpdateOsUi(ent.Owner);
    }

    private void OnOsLaunchProgram(Entity<OsProgramComponent> ent, ref OsLaunchProgramMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyEntityAction))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
            return;

        var execPath = ComputerRateLimitSystem.Clamp(args.ExecutablePath, 192);
        if (_computer.TryLaunchExecutable(compUid, execPath, out _, out var launchErr, args.Actor))
        {
            ent.Comp.CurrentView = OsShellView.ActiveApp;
            Dirty(ent);
        }
        else if (!string.IsNullOrWhiteSpace(launchErr))
        {
            _computer.SendComputerToast(compUid, launchErr, ComputerToastSeverity.Error, "NTOS", args.Actor);
        }
        UpdateOsUi(ent.Owner);
    }

    private void OnOsSwitchProgram(Entity<OsProgramComponent> ent, ref OsSwitchProgramMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
            return;

        if (TryGetEntity(args.ProgramEntity, out var target) &&
            _computer.SwitchActiveProgram(compUid, target.Value, actor: args.Actor))
        {
            ent.Comp.CurrentView = OsShellView.ActiveApp;
            Dirty(ent);
        }
        UpdateOsUi(ent.Owner);
    }

    private void OnOsCloseProgram(Entity<OsProgramComponent> ent, ref OsCloseProgramMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyEntityAction))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
            return;

        if (TryGetEntity(args.ProgramEntity, out var target))
            _computer.CloseProgram(compUid, target.Value);
        UpdateOsUi(ent.Owner);
    }

    private void OnOsHardwareAction(Entity<OsProgramComponent> ent, ref OsHardwareActionMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
            return;

        HandleSharedHardwareAction(compUid, args.Actor, args.Action, args.Argument);
        UpdateOsUi(ent.Owner);
    }

    private void OnEmbeddedHardwareAction(Entity<EmbeddedOsProgramComponent> ent, ref OsHardwareActionMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
            return;

        HandleSharedHardwareAction(compUid, args.Actor, args.Action, args.Argument);
        UpdateOsUi(ent.Owner);
    }

    public void HandleSharedHardwareAction(EntityUid compUid, EntityUid actor, string action, string argument, string sourceTitle = "NTOS")
    {
        switch (action)
        {
            case ComputerActions.EjectDisk:
                if (_computer.TryEjectInsertedDisk(compUid, actor, out var ejectMsg))
                    _computer.SendComputerToast(compUid, string.IsNullOrWhiteSpace(ejectMsg) ? "Ejected data disk." : ejectMsg, ComputerToastSeverity.Info, sourceTitle, actor);
                else if (!string.IsNullOrWhiteSpace(ejectMsg))
                    _computer.SendComputerToast(compUid, ejectMsg, ComputerToastSeverity.Warning, sourceTitle, actor);
                return;
            case ComputerActions.SelectAcc:
                var accOk = _computer.TrySelectOsAccFile(compUid, argument, out var accMsg);
                if (!string.IsNullOrWhiteSpace(accMsg))
                    _computer.SendComputerToast(compUid, accMsg, accOk ? ComputerToastSeverity.Success : ComputerToastSeverity.Warning, sourceTitle, actor);
                return;
            case ComputerActions.SwipeAuth:
                var swipeOk = _computer.TryAuthenticateOsSessionFromActor(compUid, actor, out var swipeMsg);
                if (!string.IsNullOrWhiteSpace(swipeMsg))
                    _computer.SendComputerToast(compUid, swipeMsg, swipeOk ? ComputerToastSeverity.Success : ComputerToastSeverity.Warning, sourceTitle, actor);
                return;
            case ComputerActions.LogoutAuth:
            {
                var logoutOk = _computer.TryLogoutOsSession(compUid, actor, out var logoutMsg);
                if (logoutOk && _computerQuery.TryComp(compUid, out var comp) && !string.IsNullOrWhiteSpace(comp.BootExecutableOverride))
                {
                    comp.BootExecutableOverride = null;
                    _computer.RebootComputer(compUid, comp);
                    return;
                }
                _computer.SendComputerToast(
                    compUid,
                    string.IsNullOrWhiteSpace(logoutMsg) ? "OS session logged out." : logoutMsg,
                    logoutOk ? ComputerToastSeverity.Info : ComputerToastSeverity.Warning,
                    sourceTitle,
                    actor);
                return;
            }
            case ComputerActions.SetDownloadAccess:
            {
                if (!_computer.HasAnyAccessTag(
                        compUid,
                        actor,
                        new[] { new Robust.Shared.Prototypes.ProtoId<Content.Shared.Access.AccessLevelPrototype>("SystemAdmin") },
                        out _,
                        includeSystemAdmin: true))
                {
                    _computer.SendComputerToast(compUid, "Permission denied (SystemAdmin clearance required).", ComputerToastSeverity.Error, sourceTitle, actor);
                    return;
                }

                var safeArg = ComputerRateLimitSystem.Clamp(argument, 512);
                var parts = safeArg.Split('|', 2);
                if (parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[0]))
                {
                    var rulePath = ComputerRateLimitSystem.Clamp(parts[0].Trim(), 192);
                    var tags = parts[1]
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Take(32)
                        .Select(t => new Robust.Shared.Prototypes.ProtoId<Content.Shared.Access.AccessLevelPrototype>(ComputerRateLimitSystem.Clamp(t, 64)))
                        .ToList();
                    var ok = EntityManager.System<Content.Server._Oxyd.Computers.Servers.DataServerSystem>()
                        .SetDownloadAccessRule(compUid, rulePath, tags);
                    _computer.SendComputerToast(
                        compUid,
                        ok ? $"Updated download access for {rulePath}." : "Unable to update download access rule.",
                        ok ? ComputerToastSeverity.Success : ComputerToastSeverity.Warning,
                        sourceTitle,
                        actor);
                }
                return;
            }
            case ComputerActions.ClearDownloadAccess:
            {
                if (!_computer.HasAnyAccessTag(
                        compUid,
                        actor,
                        new[] { new Robust.Shared.Prototypes.ProtoId<Content.Shared.Access.AccessLevelPrototype>("SystemAdmin") },
                        out _,
                        includeSystemAdmin: true))
                {
                    _computer.SendComputerToast(compUid, "Permission denied (SystemAdmin clearance required).", ComputerToastSeverity.Error, sourceTitle, actor);
                    return;
                }

                var clearPath = ComputerRateLimitSystem.Clamp((argument ?? string.Empty).Trim(), 192);
                var ok = EntityManager.System<Content.Server._Oxyd.Computers.Servers.DataServerSystem>()
                    .ClearDownloadAccessRule(compUid, clearPath);
                _computer.SendComputerToast(
                    compUid,
                    ok ? $"Cleared download access restriction for {clearPath}." : "Unable to clear download access rule.",
                    ok ? ComputerToastSeverity.Success : ComputerToastSeverity.Warning,
                    sourceTitle,
                    actor);
                return;
            }
            default:
                var safeAction = ComputerRateLimitSystem.Clamp(action, 64);
                var safeDefaultArg = ComputerRateLimitSystem.Clamp(argument, 256);
                var pkt = new ComputerPacket(safeAction);
                pkt.Set("Argument", safeDefaultArg);
                _computer.SendPacketToHost(compUid, "MachineCommandReceiver", pkt, actor);
                return;
        }
    }

    private void OnOsInvokePort(Entity<OsProgramComponent> ent, ref OsInvokeDevicePortMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
            return;

        _computer.TryInvokeDeviceLinkPort(
            compUid,
            ComputerRateLimitSystem.Clamp(args.PortId, 64),
            args.IsHostPort,
            ComputerRateLimitSystem.Clamp(args.Command, 64),
            ComputerRateLimitSystem.Clamp(args.Argument, 256),
            out _,
            args.Actor);
        UpdateOsUi(ent.Owner);
    }

    private void OnOsShutDown(Entity<OsProgramComponent> ent, ref OsShutDownMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyEntityAction))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
            return;

        _computer.ShutDownComputer(compUid, manualShutdown: true);
    }

    private void OnOsLogoutAuth(Entity<OsProgramComponent> ent, ref OsLogoutAuthMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
            return;

        HandleSharedHardwareAction(compUid, args.Actor, ComputerActions.LogoutAuth, string.Empty, "NTOS");
        UpdateOsUi(ent.Owner);
    }

    private void OnOsSwipeAuth(Entity<OsProgramComponent> ent, ref OsSwipeAuthMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
            return;

        HandleSharedHardwareAction(compUid, args.Actor, ComputerActions.SwipeAuth, string.Empty, "NTOS");
        UpdateOsUi(ent.Owner);
    }

    private void OnEmbeddedSwipeAuth(Entity<EmbeddedOsProgramComponent> ent, ref EmbeddedOsSwipeAuthMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
            return;

        _computer.TryAuthenticateOsSessionFromActor(compUid, args.Actor, out _);
        UpdateOsUi(ent.Owner);
    }

    private void OnEmbeddedLogoutAuth(Entity<EmbeddedOsProgramComponent> ent, ref EmbeddedOsLogoutAuthMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
            return;

        if (!_computer.TryLogoutOsSession(compUid, args.Actor, out var logoutMsg))
            _computer.SendComputerToast(compUid, logoutMsg, ComputerToastSeverity.Warning, "OS", args.Actor);
        else if (_computerQuery.TryComp(compUid, out var comp) && !string.IsNullOrWhiteSpace(comp.BootExecutableOverride))
        {
            comp.BootExecutableOverride = null;
            _computer.RebootComputer(compUid, comp);
            return;
        }

        UpdateOsUi(ent.Owner);
    }

    private void OnEmbeddedSetView(Entity<EmbeddedOsProgramComponent> ent, ref EmbeddedOsSetViewMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _, checkHostLock: false))
            return;

        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid && _computer.IsHostLocked(compUid))
        {
            if (ent.Comp.CurrentView != OsShellView.ActiveApp)
            {
                ent.Comp.CurrentView = OsShellView.ActiveApp;
                Dirty(ent);
            }
            UpdateOsUi(ent.Owner);
            return;
        }

        var prevView = ent.Comp.CurrentView;
        var nextView = args.View;
        ent.Comp.CurrentView = nextView;
        Dirty(ent);

        if (_programQuery.TryComp(ent.Owner, out var embProg) &&
            embProg.Computer is { } embCompUid &&
            _computerQuery.TryComp(embCompUid, out var embComp) &&
            embComp.ActiveProgram is { Valid: true } activeProg &&
            activeProg != ent.Owner &&
            Exists(activeProg))
        {
            if (prevView == OsShellView.ActiveApp && nextView != OsShellView.ActiveApp)
            {
                var deactEv = new ProgramDeactivatedEvent(embCompUid, activeProg);
                RaiseLocalEvent(activeProg, ref deactEv);
            }
            else if (prevView != OsShellView.ActiveApp && nextView == OsShellView.ActiveApp)
            {
                var actEv = new ProgramActivatedEvent(embCompUid, activeProg);
                RaiseLocalEvent(activeProg, ref actEv);
            }
        }

        UpdateOsUi(ent.Owner);
    }

    private void OnEmbeddedLaunchProgram(Entity<EmbeddedOsProgramComponent> ent, ref EmbeddedOsLaunchProgramMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyEntityAction))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
        {
            UpdateOsUi(ent.Owner);
            return;
        }

        var execPath = ComputerRateLimitSystem.Clamp(args.ExecutablePath, 192);
        if (_computer.TryLaunchExecutable(compUid, execPath, out _, out var launchErr, args.Actor))
        {
            ent.Comp.CurrentView = OsShellView.ActiveApp;
            Dirty(ent);
        }
        else if (!string.IsNullOrWhiteSpace(launchErr))
        {
            _computer.SendComputerToast(compUid, launchErr, ComputerToastSeverity.Error, "NTOS", args.Actor);
        }
        UpdateOsUi(ent.Owner);
    }

    private void OnEmbeddedSwitchProgram(Entity<EmbeddedOsProgramComponent> ent, ref EmbeddedOsSwitchProgramMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
        {
            UpdateOsUi(ent.Owner);
            return;
        }

        if (TryGetEntity(args.ProgramEntity, out var target) &&
            _computer.SwitchActiveProgram(compUid, target.Value, actor: args.Actor))
        {
            ent.Comp.CurrentView = OsShellView.ActiveApp;
            Dirty(ent);
        }
        UpdateOsUi(ent.Owner);
    }

    private void OnEmbeddedCloseProgram(Entity<EmbeddedOsProgramComponent> ent, ref EmbeddedOsCloseProgramMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
        {
            UpdateOsUi(ent.Owner);
            return;
        }

        if (TryGetEntity(args.ProgramEntity, out var target))
            _computer.CloseProgram(compUid, target.Value);
        UpdateOsUi(ent.Owner);
    }

    private void OnEmbeddedInvokePort(Entity<EmbeddedOsProgramComponent> ent, ref EmbeddedOsInvokePortMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
        {
            UpdateOsUi(ent.Owner);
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
        UpdateOsUi(ent.Owner);
    }

    private void OnEmbeddedShutDown(Entity<EmbeddedOsProgramComponent> ent, ref EmbeddedOsShutDownMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyEntityAction))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
        {
            UpdateOsUi(ent.Owner);
            return;
        }

        _computer.ShutDownComputer(compUid, manualShutdown: true);
    }

    public void UpdateOsUi(EntityUid progUid)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        if (!_programQuery.TryComp(progUid, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computerQuery.TryComp(compUid, out var comp))
            return;

        var stats = _statsQuery.CompOrNull(compUid) ?? EnsureComp<ComputerStatsComponent>(compUid);
        var (installed, running) = BuildProgramLists(compUid, comp);
        var ports = _computer.GetMirroredPorts(compUid, comp);
        var hwSummary = BuildHardwareSummary(compUid, comp, stats);

        NetEntity? activeChild = comp.ActiveProgram is { } ap && Exists(ap) && ap != progUid
            ? GetNetEntity(ap)
            : null;

        if (TryComp<OsProgramComponent>(progUid, out var osComp))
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
                osComp.CurrentView,
                activeChild,
                installed,
                running,
                ports,
                hwSummary,
                string.IsNullOrWhiteSpace(authLabel) ? null : authLabel);

            if (_ui.HasUi(progUid, ProgramUiKey.Key))
                _ui.SetUiState(progUid, ProgramUiKey.Key, state);
        }
        else if (TryComp<EmbeddedOsProgramComponent>(progUid, out var embComp))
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
                isHostLocked ? OsShellView.ActiveApp : embComp.CurrentView,
                activeChild,
                installed,
                running,
                ports,
                hwSummary,
                hasLock,
                isHostLocked,
                comp.EmbeddedDefaultAppPath,
                string.IsNullOrWhiteSpace(authLabel) ? null : authLabel);

            if (_ui.HasUi(progUid, ProgramUiKey.Key))
                _ui.SetUiState(progUid, ProgramUiKey.Key, state);
        }
    }

    internal (List<OsProgramEntryDto> installed, List<OsProgramEntryDto> running) BuildProgramLists(EntityUid compUid, OxydComputerComponent comp)
    {
        var installed = new List<OsProgramEntryDto>();
        var running = new List<OsProgramEntryDto>();
        var runningByPath = new Dictionary<string, EntityUid>(StringComparer.OrdinalIgnoreCase);

        foreach (var rUid in comp.RunningPrograms)
        {
            if (!Exists(rUid) || !_programQuery.TryComp(rUid, out var rProg))
                continue;

            running.Add(new OsProgramEntryDto(
                GetNetEntity(rUid),
                rProg.ExecutablePath,
                rProg.Title,
                rProg.Prototype ?? string.Empty,
                rProg.Icon,
                ComputerMetricsHelper.GetProgramRamUsageMb(rProg),
                ComputerMetricsHelper.GetProgramCpuUsagePercent(rProg),
                true,
                rProg.IsBootProgram));

            if (!string.IsNullOrEmpty(rProg.ExecutablePath))
                runningByPath[rProg.ExecutablePath] = rUid;
        }

        if (_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs))
        {
            foreach (var (path, file) in fs.Files)
            {
                if (file is not ProgramVirtualFile pvf || !SharedFileSystemSystem.IsAppExecutable(pvf))
                    continue;

                runningByPath.TryGetValue(path, out var activeEnt);
                var isBoot = comp.BootProgram == activeEnt && activeEnt.IsValid();

                installed.Add(new OsProgramEntryDto(
                    activeEnt.IsValid() ? GetNetEntity(activeEnt) : null,
                    path,
                    string.IsNullOrEmpty(pvf.Title) ? pvf.Name : pvf.Title,
                    pvf.ProgramId,
                    null,
                    pvf.RamUsageMb,
                    pvf.CpuUsagePercent,
                    activeEnt.IsValid(),
                    isBoot));
            }
        }

        return (installed, running);
    }

    public OsHardwareSummaryDto BuildHardwareSummary(EntityUid compUid, OxydComputerComponent comp, ComputerStatsComponent stats)
    {
        var hostName = comp.HostMachine is { } hm && Exists(hm)
            ? MetaData(hm).EntityName
            : MetaData(compUid).EntityName;

        var networkLabel = _router.GetConnectedNetworkLabel(compUid);
        var installedComponents = BuildInstalledComponentsList(compUid, comp, stats, networkLabel);
        var accFiles = _computer.GetAccessibleAccFiles(compUid).Select(a => a.Key).ToList();

        var availableNetworks = _router.GetAvailableNetworksForComputer(compUid)
            .Select(n => new OsAvailableNetworkDto(n.NetworkId, n.RequiresPassword, n.IsConnected))
            .ToList();

        return new OsHardwareSummaryDto(
            stats.CpuFrequencyMhz,
            stats.CurrentCpuLoadPercent,
            stats.MaxConcurrentPrograms,
            stats.UsedRamMb,
            stats.RamMb,
            stats.UsedStorageBytes,
            stats.StorageBytes,
            stats.NetworkBandwidthBps,
            stats.NetworkUploadBandwidthBps,
            stats.HasNetworkCard,
            stats.HasDataPort,
            stats.HasDiskSlotModule || comp.Template == ComputerTemplate.Pda,
            stats.HasIdSlotModule || comp.Template == ComputerTemplate.Pda,
            comp.IsPowered,
            _computer.IsRemoteControlAllowed(compUid, comp),
            comp.AllowDeviceLink && !comp.DeviceLinkWireCut,
            _router.EnsureDeviceGuid(compUid),
            hostName,
            comp.IsBooted ? "SYSTEM ONLINE" : comp.BootError,
            networkLabel,
            installedComponents,
            stats.HasBattery,
            stats.BatteryCharge,
            stats.BatteryMaxCharge,
            !comp.OsSuppressInsertedIdCards && _computer.TryGetInsertedIdCard(compUid, out _),
            accFiles,
            comp.OsActiveAccFilePath,
            comp.NetworkSsid,
            !string.IsNullOrEmpty(comp.NetworkPassword),
            availableNetworks,
            comp.NetworkDisconnected);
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

    private void OnOsSetNetwork(Entity<OsProgramComponent> ent, ref OsSetNetworkMessage args)
    {
        ApplyNetworkConfig(ent.Owner, args.Actor, args.Ssid, args.Password);
    }

    private void OnEmbeddedSetNetwork(Entity<EmbeddedOsProgramComponent> ent, ref OsSetNetworkMessage args)
    {
        ApplyNetworkConfig(ent.Owner, args.Actor, args.Ssid, args.Password);
    }

    private void OnOsDisconnectNetwork(Entity<OsProgramComponent> ent, ref OsDisconnectNetworkMessage args)
    {
        DisconnectNetwork(ent.Owner, args.Actor);
    }

    private void OnEmbeddedDisconnectNetwork(Entity<EmbeddedOsProgramComponent> ent, ref OsDisconnectNetworkMessage args)
    {
        DisconnectNetwork(ent.Owner, args.Actor);
    }

    public void DisconnectNetwork(EntityUid progUid, EntityUid actor)
    {
        if (!_rateLimit.TryConsume(actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_computer.CanExecuteProgramAction(progUid, actor, out var blockReason))
        {
            _computer.SendProgramActionToast(progUid, blockReason, actor);
            return;
        }

        if (!_programQuery.TryComp(progUid, out var prog) ||
            prog.Computer is not { } compUid ||
            !_computerQuery.TryComp(compUid, out var comp))
        {
            return;
        }

        if (!_computer.IsJailbrokenOs(compUid, comp) &&
            !_computer.HasAnyAccessTag(
                compUid,
                actor,
                new[] { new Robust.Shared.Prototypes.ProtoId<Content.Shared.Access.AccessLevelPrototype>("SystemAdmin") },
                out _,
                comp: comp,
                includeSystemAdmin: true))
        {
            _computer.SendProgramActionToast(progUid, "Permission denied (SystemAdmin clearance required).", actor, ComputerToastSeverity.Error);
            return;
        }

        comp.NetworkDisconnected = true;
        Dirty(compUid, comp);

        _computer.SendProgramActionToast(progUid, "Disconnected from network.", actor);
        _router.RefreshAllRouterProgramUis();
        UpdateOsUi(progUid);
    }

    public void ApplyNetworkConfig(EntityUid progUid, EntityUid actor, string ssid, string password)
    {
        if (!_rateLimit.TryConsume(actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_computer.CanExecuteProgramAction(progUid, actor, out var blockReason))
        {
            _computer.SendProgramActionToast(progUid, blockReason, actor);
            return;
        }

        if (!_programQuery.TryComp(progUid, out var prog) ||
            prog.Computer is not { } compUid ||
            !_computerQuery.TryComp(compUid, out var comp))
        {
            return;
        }

        comp.NetworkSsid = ComputerRateLimitSystem.Clamp((ssid ?? string.Empty).Trim(), 48);
        comp.NetworkPassword = ComputerRateLimitSystem.Clamp((password ?? string.Empty).Trim(), 64);
        comp.NetworkDisconnected = false;
        Dirty(compUid, comp);

        var connected = _router.IsNetworkConnected(compUid);
        var label = _router.GetConnectedNetworkLabel(compUid);
        var msg = string.IsNullOrEmpty(comp.NetworkSsid)
            ? (connected ? $"Network set to Auto (Connected: {label})." : "Network set to Auto (Offline).")
            : (connected ? $"Connected to network '{comp.NetworkSsid}'." : $"Configured SSID '{comp.NetworkSsid}' (Offline / Check password).");

        _computer.SendProgramActionToast(progUid, msg, actor);
        _router.RefreshAllRouterProgramUis();
        UpdateOsUi(progUid);
    }

    private List<OsHardwareComponentDto> BuildInstalledComponentsList(
        EntityUid compUid,
        OxydComputerComponent comp,
        ComputerStatsComponent stats,
        string? networkLabel)
    {
        var list = new List<OsHardwareComponentDto>();
        var visited = new HashSet<EntityUid>();

        if (TryComp<ItemSlotsComponent>(compUid, out var itemSlots))
        {
            foreach (var (slotId, slot) in itemSlots.Slots)
            {
                if (slot.Item is not { Valid: true } partUid ||
                    !Exists(partUid) ||
                    TerminatingOrDeleted(partUid) ||
                    !visited.Add(partUid))
                {
                    continue;
                }

                var slotLabel = !string.IsNullOrWhiteSpace(slot.Name)
                    ? (Loc.TryGetString(slot.Name, out var locName) ? locName : slot.Name)
                    : slotId;

                list.Add(DescribeHardwareComponent(partUid, slotLabel, comp, networkLabel));
            }
        }

        foreach (var partUid in _computer.GetInstalledHardwareEntities(compUid))
        {
            if (visited.Add(partUid))
                list.Add(DescribeHardwareComponent(partUid, "Expansion", comp, networkLabel));
        }

        // Report missing/unreachable buses from the perspective of the OS / UEFI enumerator.
        if (!stats.HasCpu)
            list.Add(new OsHardwareComponentDto("CPU", "CPU", "No CPU Detected", "No processor responded on socket (POST 0x05)", "NO DEVICE", false));

        if (!stats.HasRam || stats.RamMb <= 0)
            list.Add(new OsHardwareComponentDto("RAM", "RAM", "No Memory Detected", "No DIMM modules enumerated on memory bus (POST 0x03)", "NO DEVICE", false));

        if (!stats.HasHardDrive)
        {
            list.Add(new OsHardwareComponentDto(
                "Hard Drive",
                "HDD",
                comp.StorageWireCut ? "UEFI Storage Bus" : "No Storage Device",
                comp.StorageWireCut ? "UEFI Bus Missing — no storage controller response" : "No bootable storage devices connected on bus",
                comp.StorageWireCut ? "UEFI BUS MISSING" : "NO DEVICE",
                false));
        }

        if (comp.RequirePowerToBoot && !comp.IsPowered && (!stats.HasBattery || stats.BatteryCharge <= 0f))
            list.Add(new OsHardwareComponentDto("Power", "PWR", "ACPI Power Bus", "No mains power rail or charged backup cell detected", "NO POWER", false));

        if (TryComp<ComputerDataPortComponent>(compUid, out var dataPort))
        {
            list.Add(new OsHardwareComponentDto(
                "Motherboard",
                "PORT",
                $"Diagnostic Data Port ({dataPort.PortLabel})",
                dataPort.RequireMaintenancePanelOpen ? "Local JTAG interface (panel access required)" : "Local JTAG diagnostic interface",
                dataPort.Enabled ? "ACTIVE" : "DISABLED",
                dataPort.Enabled));
        }

        return list;
    }

    private OsHardwareComponentDto DescribeHardwareComponent(
        EntityUid partUid,
        string slotLabel,
        OxydComputerComponent comp,
        string? networkLabel)
    {
        var partName = MetaData(partUid).EntityName;

        if (TryComp<ComputerCpuComponent>(partUid, out var cpu))
        {
            return new OsHardwareComponentDto(
                slotLabel,
                "CPU",
                partName,
                $"{cpu.FrequencyMhz} MHz  •  {ComputerMetricsHelper.GetCpuCapacity(cpu):0} CPU capacity",
                "ONLINE",
                true);
        }

        if (TryComp<ComputerRamComponent>(partUid, out var ram))
        {
            return new OsHardwareComponentDto(
                slotLabel,
                "RAM",
                partName,
                $"{ComputerSizeFormat.FormatRamQb(ram.SizeMb)} system memory",
                "ONLINE",
                true);
        }

        if (TryComp<ComputerHardDriveComponent>(partUid, out var hdd))
        {
            var details = comp.StorageWireCut
                ? "UEFI storage bus unreachable — no device response"
                : TryComp<FileSystemComponent>(partUid, out var fs)
                    ? $"{ComputerSizeFormat.FormatStorageQb(fs.UsedStorageBytes)} / {ComputerSizeFormat.FormatStorageQb(fs.MaxStorageBytes)} used ({fs.Files.Count} files)"
                    : $"{ComputerSizeFormat.FormatStorageQb(hdd.CapacityBytes)} capacity";
            return new OsHardwareComponentDto(
                slotLabel,
                "HDD",
                partName,
                details,
                comp.StorageWireCut ? "UEFI BUS MISSING" : "ONLINE",
                !comp.StorageWireCut);
        }

        if (TryComp<ComputerNetworkCardComponent>(partUid, out var nic))
        {
            var mode = nic.SupportsWired && nic.SupportsWireless
                ? "Wired / Wireless"
                : nic.SupportsWireless ? "Wireless" : "Wired";
            var netSuffix = !string.IsNullOrWhiteSpace(networkLabel) ? $"  •  {networkLabel}" : string.Empty;
            var details = comp.NetworkWireCut
                ? "UEFI network bus unreachable — no transceiver response"
                : $"Down {ComputerSizeFormat.FormatRateQb(nic.BandwidthBps)}  •  Up {ComputerSizeFormat.FormatRateQb(nic.MaxUploadBps)}  •  {mode}{netSuffix}";
            var status = comp.NetworkWireCut ? "UEFI BUS MISSING" : !string.IsNullOrWhiteSpace(networkLabel) ? "LINK UP" : "NO LINK";
            return new OsHardwareComponentDto(
                slotLabel,
                "NIC",
                partName,
                details,
                status,
                !comp.NetworkWireCut);
        }

        if (TryComp<ComputerBatteryModuleComponent>(partUid, out var bat))
        {
            var pct = bat.MaxCharge > 0f ? Math.Clamp(bat.CurrentCharge / bat.MaxCharge * 100f, 0f, 100f) : 0f;
            return new OsHardwareComponentDto(
                slotLabel,
                "BAT",
                partName,
                $"{bat.CurrentCharge:0}/{bat.MaxCharge:0} charge ({pct:0}%)",
                bat.CurrentCharge > 0f ? "ONLINE" : "DEPLETED",
                bat.CurrentCharge > 0f);
        }

        if (TryComp<ComputerIdCardSlotModuleComponent>(partUid, out var reader))
        {
            string details;
            string status;
            if (reader.Mode == ComputerCardReaderMode.Slot)
            {
                if (TryComp<ItemSlotsComponent>(partUid, out var readerSlots) &&
                    _itemSlots.TryGetSlot((partUid, readerSlots), reader.CardSlotId, out var cardSlot) &&
                    cardSlot.Item is { Valid: true } cardUid &&
                    Exists(cardUid))
                {
                    details = $"Retaining ID Slot  •  Inserted: {MetaData(cardUid).EntityName}";
                    status = "MEDIA PRESENT";
                }
                else
                {
                    details = "Retaining ID Slot  •  No media detected";
                    status = "NO MEDIA";
                }
            }
            else
            {
                details = "ID Scanner";
                status = "READY";
            }

            return new OsHardwareComponentDto(slotLabel, "ID", partName, details, status, true);
        }

        if (HasComp<ComputerDiskSlotModuleComponent>(partUid))
        {
            return new OsHardwareComponentDto(
                slotLabel,
                "DISK",
                partName,
                "Removable data disk drive bay",
                "READY",
                true);
        }

        if (HasComp<ComputerPrinterModuleComponent>(partUid))
        {
            return new OsHardwareComponentDto(
                slotLabel,
                "PRN",
                partName,
                "Thermal paper printer module",
                "READY",
                true);
        }

        if (HasComp<ComputerGpsModuleComponent>(partUid))
        {
            return new OsHardwareComponentDto(
                slotLabel,
                "GPS",
                partName,
                "Station GPS telemetry transceiver module",
                "ONLINE",
                true);
        }

        if (HasComp<ComputerHealthScannerModuleComponent>(partUid))
        {
            return new OsHardwareComponentDto(
                slotLabel,
                "MED",
                partName,
                "Biometric health scanner sensor array",
                "ONLINE",
                true);
        }

        if (HasComp<ComputerSensorModuleComponent>(partUid))
        {
            return new OsHardwareComponentDto(
                slotLabel,
                "SENS",
                partName,
                "Hardware telemetry & sensor interface",
                "ONLINE",
                true);
        }

        return new OsHardwareComponentDto(slotLabel, "HW", partName, "Installed hardware module", "ONLINE", true);
    }
}
