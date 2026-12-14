using Content.Server._Oxyd.Computers.Network;
using Content.Server._Oxyd.Computers.Servers;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;
using Robust.Server.GameObjects;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Server runtime for <see cref="SimpleServiceProgramComponent"/>, providing an ON/OFF
/// toggle for simple server services such as <c>GpsService</c> and <c>NewsService</c>.
/// </summary>
public sealed partial class SimpleServiceProgramSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;
    [Dependency] private DataServerSystem _dataServer = default!;
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private UserInterfaceSystem _ui = default!;
    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<SimpleServiceProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnBuiOpened);
            subs.Event<SimpleServiceActionMessage>(OnActionMessage);
        });
    }

    [SubscribeLocalEvent]
    private void OnStartup(Entity<SimpleServiceProgramComponent> ent, ref ProgramStartupEvent args)
    {
        UpdateUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnActivated(Entity<SimpleServiceProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdateUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnHardwareChanged(Entity<SimpleServiceProgramComponent> ent, ref ComputerHardwareChangedEvent args)
    {
        UpdateUi(ent.Owner);
    }

    private void OnBuiOpened(Entity<SimpleServiceProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        UpdateUi(ent.Owner);
    }

    private void OnActionMessage(Entity<SimpleServiceProgramComponent> ent, ref SimpleServiceActionMessage msg)
    {
        if (!_computer.CanExecuteProgramAction(ent.Owner, msg.Actor, out var blockReason))
        {
            _computer.SendProgramActionToast(ent.Owner, blockReason, msg.Actor);
            return;
        }

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_dataServer.TryGetDataServer(compUid, out var dsEnt))
        {
            ent.Comp.StatusMessage = "This host is not a Data Server.";
            _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor, ComputerToastSeverity.Warning);
            UpdateUi(ent.Owner);
            return;
        }

        var svcId = ent.Comp.ServiceId;
        var svcName = _proto.TryIndex<ServerServicePrototype>(svcId, out var svcProto) && !string.IsNullOrWhiteSpace(svcProto.Name)
            ? svcProto.Name
            : svcId;

        switch (msg.Action)
        {
            case SimpleServiceAction.Refresh:
                ent.Comp.StatusMessage = "Service status refreshed.";
                break;

            case SimpleServiceAction.ToggleEnabled:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyGeneral))
                    return;

                var enabled = !dsEnt.Comp.ServerProtocols.Contains(svcId);
                if (enabled)
                {
                    if (svcProto != null &&
                        svcProto.UniqueInNetwork &&
                        _router.HasOtherServerWithServiceOnNetwork(dsEnt.Owner, svcId, out _))
                    {
                        ent.Comp.StatusMessage = $"'{svcName}' is already active on another server on this network.";
                        _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor, ComputerToastSeverity.Warning);
                        UpdateUi(ent.Owner);
                        return;
                    }

                    dsEnt.Comp.ServerProtocols.Add(svcId);
                }
                else
                {
                    dsEnt.Comp.ServerProtocols.Remove(svcId);
                }

                _router.UpdateDeviceGroupingTags(dsEnt.Owner);
                if (string.Equals(svcId, DataServerSystem.GpsServiceId, StringComparison.OrdinalIgnoreCase))
                {
                    _router.ReconcileServiceSubscribers(
                        dsEnt.Owner,
                        NetworkConnectionType.GpsSubscription,
                        enabled ? "GPS service enabled." : "GPS service disabled.");
                }
                _router.RefreshAllRouterProgramUis();

                ent.Comp.StatusMessage = enabled ? $"{svcName} ENABLED." : $"{svcName} DISABLED.";
                _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor, ComputerToastSeverity.Info);
                break;
        }

        UpdateUi(ent.Owner);
    }

    public void UpdateUi(EntityUid progUid)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        if (!TryComp<SimpleServiceProgramComponent>(progUid, out var svcComp))
            return;

        var svcId = svcComp.ServiceId;
        var svcName = svcId;
        var description = string.Empty;
        if (_proto.TryIndex<ServerServicePrototype>(svcId, out var svcProto))
        {
            if (!string.IsNullOrWhiteSpace(svcProto.Name))
                svcName = svcProto.Name;
            description = svcProto.Description;
        }

        var supported = false;
        var enabled = false;
        var hasHardware = true;

        if (_programQuery.TryComp(progUid, out var prog) &&
            prog.Computer is { } compUid &&
            _dataServer.TryGetDataServer(compUid, out var dsEnt))
        {
            supported = true;
            enabled = dsEnt.Comp.ServerProtocols.Contains(svcId);
            if (string.Equals(svcId, DataServerSystem.GpsServiceId, StringComparison.OrdinalIgnoreCase))
                hasHardware = TryComp<ComputerStatsComponent>(compUid, out var stats) && stats.HasModuleSink(ComputerDevicePorts.SinkModuleGps);
        }

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
        {
            _ui.SetUiState(progUid, ProgramUiKey.Key, new SimpleServiceUiState(
                svcId,
                svcName,
                description,
                supported,
                enabled,
                hasHardware,
                svcComp.StatusMessage));
        }
    }
}
