using Content.Server._Oxyd.Computers.Network;
using Content.Server._Oxyd.Computers.Servers;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;
using Robust.Server.GameObjects;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Dedicated always-running application for Crew Manifest and Station Records data servers
/// that controls automatic record synchronization and manual resyncs.
/// </summary>
public sealed partial class RecordSyncProgramSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;
    [Dependency] private DataServerSystem _dataServer = default!;
    [Dependency] private NetworkCoreOsSystem _networkCore = default!;
    [Dependency] private UserInterfaceSystem _ui = default!;
    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<RecordSyncProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnBuiOpened);
            subs.Event<RecordSyncActionMessage>(OnActionMessage);
        });
    }

    [SubscribeLocalEvent]
    private void OnStartup(Entity<RecordSyncProgramComponent> ent, ref ProgramStartupEvent args)
    {
        UpdateUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnActivated(Entity<RecordSyncProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdateUi(ent.Owner);
    }

    private void OnBuiOpened(Entity<RecordSyncProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        UpdateUi(ent.Owner);
    }

    private void OnActionMessage(Entity<RecordSyncProgramComponent> ent, ref RecordSyncActionMessage msg)
    {
        if (!_computer.CanExecuteProgramAction(ent.Owner, msg.Actor, out var blockReason))
        {
            _computer.SendProgramActionToast(ent.Owner, blockReason, msg.Actor);
            return;
        }

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!TryGetRecordSyncServer(compUid, out var dsEnt))
        {
            ent.Comp.StatusMessage = "This host is not a Manifest or Station Records Data Server.";
            _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor, ComputerToastSeverity.Warning);
            UpdateUi(ent.Owner);
            return;
        }

        switch (msg.Action)
        {
            case RecordSyncAction.Refresh:
                ent.Comp.StatusMessage = "Synchronization status refreshed.";
                break;

            case RecordSyncAction.ToggleAutoSync:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyGeneral))
                    return;

                dsEnt.Comp.AutoSyncRecords = !dsEnt.Comp.AutoSyncRecords;
                Dirty(dsEnt);
                ent.Comp.StatusMessage = dsEnt.Comp.AutoSyncRecords
                    ? "Automatic record insertion/update ENABLED."
                    : "Automatic record insertion/update PAUSED.";
                _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor, ComputerToastSeverity.Info);
                break;

            case RecordSyncAction.ResyncRecords:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyScan))
                    return;

                var added = _networkCore.ForceResyncStationRecordsForDataServer(compUid);
                ent.Comp.StatusMessage = $"Manual record resync complete ({added} new entries provisioned).";
                _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor, ComputerToastSeverity.Success);
                break;
        }

        UpdateUi(ent.Owner);
    }

    private bool TryGetRecordSyncServer(EntityUid compUid, out Entity<DataServerComponent> dsEnt)
    {
        if (!_dataServer.TryGetDataServer(compUid, out dsEnt))
            return false;

        return dsEnt.Comp.ServerProtocols.Contains("ManifestService") ||
               dsEnt.Comp.ServerProtocols.Contains("StationRecordsService");
    }

    public void UpdateUi(EntityUid progUid)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        if (!TryComp<RecordSyncProgramComponent>(progUid, out var syncComp))
            return;

        var supported = false;
        var autoSync = false;
        var protocols = new List<string>();

        if (_programQuery.TryComp(progUid, out var prog) &&
            prog.Computer is { } compUid &&
            TryGetRecordSyncServer(compUid, out var dsEnt))
        {
            supported = true;
            autoSync = dsEnt.Comp.AutoSyncRecords;
            protocols = new List<string>(dsEnt.Comp.ServerProtocols);
        }

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
        {
            _ui.SetUiState(progUid, ProgramUiKey.Key, new RecordSyncUiState(
                supported,
                autoSync,
                protocols,
                syncComp.StatusMessage));
        }
    }
}
