using Content.Server.Cloning;
using Content.Server.Cloning.Components;
using Content.Server.Power.EntitySystems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Cloning.CloningConsole;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Server runtime for /bin/cloning_console.nte (Cloning Console).
/// Interfaces with the host machine's <see cref="CloningConsoleComponent"/>.
/// </summary>
public sealed partial class CloningConsoleProgramSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private CloningConsoleSystem _cloningConsole = default!;
    [Dependency] private PowerReceiverSystem _power = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;

    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<CloningConsoleComponent> _cloningQuery = default!;

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<CloningConsoleProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnBuiOpened);
            subs.Event<CloningConsoleProgramActionMessage>(OnUiAction);
        });
    }

    [SubscribeLocalEvent]
    private void OnStartup(Entity<CloningConsoleProgramComponent> ent, ref ProgramStartupEvent args)
    {
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnActivated(Entity<CloningConsoleProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnCloningConsoleUpdated(CloningConsoleUpdatedEvent ev)
    {
        var query = EntityQueryEnumerator<CloningConsoleProgramComponent, ProgramComponent>();
        while (query.MoveNext(out var progUid, out var comp, out var prog))
        {
            if (prog.Computer is not { } compUid || !_computerQuery.TryComp(compUid, out var cComp))
                continue;

            if (cComp.HostMachine == ev.ConsoleUid)
                UpdateUi(progUid, compUid, comp);
        }
    }

    private void OnBuiOpened(Entity<CloningConsoleProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        UpdateUi(ent.Owner, compUid, ent.Comp);
    }

    private void OnUiAction(Entity<CloningConsoleProgramComponent> ent, ref CloningConsoleProgramActionMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out var blockReason))
        {
            ent.Comp.StatusMessage = blockReason;
            _computer.SendProgramActionToast(ent.Owner, blockReason, args.Actor);
            UpdateUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        if (!_computerQuery.TryComp(compUid, out var cComp) ||
            cComp.HostMachine is not { Valid: true } hostUid ||
            !_cloningQuery.TryComp(hostUid, out var console))
        {
            ent.Comp.StatusMessage = "No Cloning Console hardware host detected.";
            UpdateUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        if (args.Action == CloningConsoleProgramAction.Refresh)
        {
            _cloningConsole.RecheckConnections(hostUid, console.CloningPod, console.GeneticScanner, console);
            ent.Comp.StatusMessage = string.Empty;
            UpdateUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        if (args.Action == CloningConsoleProgramAction.Clone)
        {
            if (!_power.IsPowered(hostUid))
            {
                ent.Comp.StatusMessage = "Cloning console is unpowered.";
                UpdateUi(ent.Owner, compUid, ent.Comp);
                return;
            }

            if (console.GeneticScanner != null && console.CloningPod != null)
            {
                _cloningConsole.TryClone(hostUid, console.CloningPod.Value, console.GeneticScanner.Value, consoleComponent: console);
                _cloningConsole.UpdateUserInterface(hostUid, console);
            }

            ent.Comp.StatusMessage = string.Empty;
            UpdateUi(ent.Owner, compUid, ent.Comp);
        }
    }

    private void UpdateUi(EntityUid progUid, EntityUid compUid, CloningConsoleProgramComponent comp)
    {
        if (!_computerQuery.TryComp(compUid, out var cComp) ||
            cComp.HostMachine is not { Valid: true } hostUid ||
            !_cloningQuery.TryComp(hostUid, out var console))
        {
            _ui.SetUiState(progUid, ProgramUiKey.Key, new CloningConsoleProgramUiState(
                hasHostConsole: false,
                powered: false,
                scannerBodyInfo: null,
                clonerBodyInfo: null,
                mindPresent: false,
                cloningStatus: ClonerStatus.NoClonerDetected,
                scannerConnected: false,
                scannerInRange: false,
                clonerConnected: false,
                clonerInRange: false,
                statusMessage: string.IsNullOrEmpty(comp.StatusMessage)
                    ? "No Cloning Console hardware host connected."
                    : comp.StatusMessage));
            return;
        }

        var powered = _power.IsPowered(hostUid);
        var baseState = _cloningConsole.GetUserInterfaceState(console);
        var state = new CloningConsoleProgramUiState(
            hasHostConsole: true,
            powered: powered,
            scannerBodyInfo: baseState.ScannerBodyInfo,
            clonerBodyInfo: baseState.ClonerBodyInfo,
            mindPresent: baseState.MindPresent,
            cloningStatus: baseState.CloningStatus,
            scannerConnected: baseState.ScannerConnected,
            scannerInRange: baseState.ScannerInRange,
            clonerConnected: baseState.ClonerConnected,
            clonerInRange: baseState.ClonerInRange,
            statusMessage: comp.StatusMessage);

        _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }
}
