using Content.Server._Oxyd.Computers.Hardware;
using Content.Server.Research.Systems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Access.Components;
using Content.Shared.Access.Systems;
using Content.Shared.DeviceNetwork;
using Content.Shared.Robotics.Components;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Server runtime for /bin/robotics_console.nte (Robotics Control Console).
/// Mirrors the host's <see cref="RoboticsConsoleComponent"/> cyborg telemetry and commands.
/// </summary>
public sealed partial class RoboticsControlProgramSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private RoboticsConsoleSystem _roboticsConsole = default!;
    [Dependency] private AccessReaderSystem _accessReader = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;

    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<RoboticsConsoleComponent> _roboticsQuery = default!;
    [Dependency] private EntityQuery<AccessReaderComponent> _accessQuery = default!;

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<RoboticsControlProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnBuiOpened);
            subs.Event<RoboticsControlActionMessage>(OnUiAction);
        });
    }

    [SubscribeLocalEvent]
    private void OnStartup(Entity<RoboticsControlProgramComponent> ent, ref ProgramStartupEvent args)
    {
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnActivated(Entity<RoboticsControlProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnHardwareChanged(Entity<RoboticsControlProgramComponent> ent, ref ComputerHardwareChangedEvent args)
    {
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnCardReaderChanged(Entity<RoboticsControlProgramComponent> ent, ref ComputerCardReaderChangedEvent args)
    {
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnOsAuthChanged(Entity<RoboticsControlProgramComponent> ent, ref ComputerOsAuthChangedEvent args)
    {
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnRoboticsConsoleUpdated(ref RoboticsConsoleUpdatedEvent ev)
    {
        var query = EntityQueryEnumerator<RoboticsControlProgramComponent, ProgramComponent>();
        while (query.MoveNext(out var progUid, out var comp, out var prog))
        {
            if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
                continue;

            if (prog.Computer is not { } compUid || !_computerQuery.TryComp(compUid, out var cComp))
                continue;

            if (cComp.HostMachine == ev.ConsoleUid)
                UpdateUi(progUid, compUid, comp);
        }
    }

    private void OnBuiOpened(Entity<RoboticsControlProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        UpdateUi(ent.Owner, compUid, ent.Comp, args.Actor);
    }

    private void OnUiAction(Entity<RoboticsControlProgramComponent> ent, ref RoboticsControlActionMessage args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out var blockReason))
        {
            ent.Comp.StatusMessage = blockReason;
            _computer.SendProgramActionToast(ent.Owner, blockReason, args.Actor);
            UpdateUi(ent.Owner, compUid, ent.Comp, args.Actor);
            return;
        }

        if (!_computerQuery.TryComp(compUid, out var cComp) ||
            cComp.HostMachine is not { } hostUid ||
            !_roboticsQuery.TryComp(hostUid, out var robotics))
        {
            ent.Comp.StatusMessage = "No Robotics Console hardware host detected.";
            _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor);
            UpdateUi(ent.Owner, compUid, ent.Comp, args.Actor);
            return;
        }

        var sendToast = true;
        switch (args.Action)
        {
            case RoboticsControlAction.Refresh:
                ent.Comp.StatusMessage = "Synchronized cyborg telemetry.";
                sendToast = false;
                break;

            case RoboticsControlAction.Disable:
            case RoboticsControlAction.Destroy:
                if (!CanActorControlDangerous(hostUid, args.Actor))
                {
                    ent.Comp.StatusMessage = "Access denied: Research Director clearance required.";
                    break;
                }

                if (!_roboticsConsole.TryFindAddress(robotics, args.Address, out var targetAddress))
                {
                    ent.Comp.StatusMessage = "Selected cyborg address not found.";
                    break;
                }

                if (args.Action == RoboticsControlAction.Disable)
                {
                    _roboticsConsole.TryDisableCyborg((hostUid, robotics), targetAddress, args.Actor, out var msg);
                    ent.Comp.StatusMessage = msg;
                }
                else
                {
                    _roboticsConsole.TryDestroyCyborg((hostUid, robotics), targetAddress, args.Actor, out var msg);
                    ent.Comp.StatusMessage = msg;
                }
                break;
        }

        if (sendToast)
            _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor);

        UpdateUi(ent.Owner, compUid, ent.Comp, args.Actor);
    }

    private bool CanActorControlDangerous(EntityUid hostUid, EntityUid actor)
    {
        if (!_accessQuery.TryComp(hostUid, out var access))
            return true;

        return _accessReader.IsAllowed(actor, hostUid, access);
    }

    public void UpdateUi(EntityUid progUid, EntityUid compUid, RoboticsControlProgramComponent comp, EntityUid? actor = null)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        if (!_computerQuery.TryComp(compUid, out var cComp) ||
            cComp.HostMachine is not { } hostUid ||
            !_roboticsQuery.TryComp(hostUid, out var robotics))
        {
            _ui.SetUiState(progUid, ProgramUiKey.Key, new RoboticsControlUiState(
                false,
                false,
                false,
                new List<RoboticsCyborgEntryDto>(),
                "No Robotics Console hardware host detected."));
            return;
        }

        var rawEntries = _roboticsConsole.GetCyborgEntries(robotics);
        var entries = new List<RoboticsCyborgEntryDto>(rawEntries.Count);
        foreach (var (addr, data) in rawEntries)
        {
            entries.Add(new RoboticsCyborgEntryDto(addr, data));
        }

        entries.Sort((a, b) => string.Compare(a.Data.Name, b.Data.Name, StringComparison.OrdinalIgnoreCase));

        var canControl = robotics.AllowBorgControl && (actor == null || CanActorControlDangerous(hostUid, actor.Value));
        var state = new RoboticsControlUiState(
            true,
            robotics.AllowBorgControl,
            canControl,
            entries,
            comp.StatusMessage);

        _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }
}
