using Content.Server.Administration.Logs;
using Content.Server.Atmos.Piping.Unary.EntitySystems;
using Content.Server.Power.Components;
using Content.Server.Power.EntitySystems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Atmos;
using Content.Shared.Atmos.Piping.Unary.Components;
using Content.Shared.Atmos.Piping.Unary.Systems;
using Content.Shared.Database;
using Content.Shared.Power;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Server runtime for /bin/thermomachine.nte (Embedded OS for Freezer &amp; Heater units).
/// </summary>
public sealed partial class ThermomachineProgramSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private GasThermoMachineSystem _thermo = default!;
    [Dependency] private PowerReceiverSystem _power = default!;
    [Dependency] private IAdminLogManager _adminLogger = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;

    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<GasThermoMachineComponent> _thermoQuery = default!;
    [Dependency] private EntityQuery<ApcPowerReceiverComponent> _powerQuery = default!;

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<ThermomachineProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnBuiOpened);
            subs.Event<ThermomachineProgramActionMessage>(OnUiAction);
        });
    }

    [SubscribeLocalEvent]
    private void OnStartup(Entity<ThermomachineProgramComponent> ent, ref ProgramStartupEvent args)
    {
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnActivated(Entity<ThermomachineProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnThermoUpdated(GasThermomachineUpdatedEvent ev)
    {
        RefreshOpenUisForHost(ev.MachineUid);
    }

    [SubscribeLocalEvent]
    private void OnHostPowerChanged(Entity<GasThermoMachineComponent> ent, ref PowerChangedEvent args)
    {
        RefreshOpenUisForHost(ent.Owner);
    }

    private void RefreshOpenUisForHost(EntityUid machineUid)
    {
        var query = EntityQueryEnumerator<ThermomachineProgramComponent, ProgramComponent>();
        while (query.MoveNext(out var progUid, out var comp, out var prog))
        {
            if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
                continue;

            if (prog.Computer is not { } compUid || !_computerQuery.TryComp(compUid, out var cComp))
                continue;

            if (cComp.HostMachine == machineUid)
                UpdateUi(progUid, compUid, comp);
        }
    }

    private void OnBuiOpened(Entity<ThermomachineProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        UpdateUi(ent.Owner, compUid, ent.Comp);
    }

    private void OnUiAction(Entity<ThermomachineProgramComponent> ent, ref ThermomachineProgramActionMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out var blockReason, checkHostLock: false))
        {
            ent.Comp.StatusMessage = blockReason;
            UpdateUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        if (!_computerQuery.TryComp(compUid, out var cComp) ||
            cComp.HostMachine is not { Valid: true } hostUid ||
            !_thermoQuery.TryComp(hostUid, out var thermo))
        {
            ent.Comp.StatusMessage = "No Thermomachine host detected.";
            UpdateUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        switch (args.Action)
        {
            case ThermomachineProgramAction.Refresh:
                ent.Comp.StatusMessage = string.Empty;
                break;

            case ThermomachineProgramAction.TogglePower:
                var powerState = _power.TogglePower(hostUid, user: args.Actor);
                _adminLogger.Add(LogType.AtmosPowerChanged,
                    $"{ToPrettyString(args.Actor)} turned {(powerState ? "On" : "Off")} {ToPrettyString(hostUid)}");
                ent.Comp.StatusMessage = string.Empty;
                break;

            case ThermomachineProgramAction.SetTemperature:
                var target = float.IsFinite(args.Temperature) ? args.Temperature : thermo.TargetTemperature;
                if (_thermo.IsHeater(thermo))
                    target = MathF.Min(target, thermo.MaxTemperature);
                else
                    target = MathF.Max(target, thermo.MinTemperature);

                thermo.TargetTemperature = MathF.Max(target, Atmospherics.TCMB);
                _adminLogger.Add(LogType.AtmosTemperatureChanged,
                    $"{ToPrettyString(args.Actor)} set temperature on {ToPrettyString(hostUid)} to {thermo.TargetTemperature}");
                Dirty(hostUid, thermo);
                ent.Comp.StatusMessage = string.Empty;
                break;
        }

        UpdateUi(ent.Owner, compUid, ent.Comp);
    }

    private void UpdateUi(EntityUid progUid, EntityUid compUid, ThermomachineProgramComponent comp)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        if (!_computerQuery.TryComp(compUid, out var cComp) ||
            cComp.HostMachine is not { Valid: true } hostUid ||
            !_thermoQuery.TryComp(hostUid, out var thermo))
        {
            _ui.SetUiState(progUid, ProgramUiKey.Key, new ThermomachineProgramUiState(
                hasHost: false,
                powered: false,
                powerDisabled: true,
                isHeater: false,
                targetTemperature: Atmospherics.T20C,
                minTemperature: 73.15f,
                maxTemperature: 593.15f,
                lastEnergyDelta: 0f,
                statusMessage: string.IsNullOrEmpty(comp.StatusMessage)
                    ? "No Thermomachine host connected."
                    : comp.StatusMessage));
            return;
        }

        var powered = _power.IsPowered(hostUid);
        var powerDisabled = _powerQuery.TryComp(hostUid, out var recv) && recv.PowerDisabled;

        var state = new ThermomachineProgramUiState(
            hasHost: true,
            powered: powered,
            powerDisabled: powerDisabled,
            isHeater: _thermo.IsHeater(thermo),
            targetTemperature: thermo.TargetTemperature,
            minTemperature: thermo.MinTemperature,
            maxTemperature: thermo.MaxTemperature,
            lastEnergyDelta: thermo.LastEnergyDelta,
            statusMessage: comp.StatusMessage);

        _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }
}
