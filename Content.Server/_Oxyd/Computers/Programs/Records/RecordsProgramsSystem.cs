using System.Linq;
using Content.Server._Oxyd.Computers.Network;
using Content.Server._Oxyd.Computers.Servers;
using Content.Server.CriminalRecords.Systems;
using Content.Server.Station.Systems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Access;
using Content.Shared.Lock;
using Content.Shared.StationRecords.Systems;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Server runtime for Data-Computer Record Manager programs:
/// - <see cref="StationRecordsProgramComponent"/> (/bin/station_records.nte -> /records/station_records.db)
/// - <see cref="CriminalRecordsProgramComponent"/> (/bin/criminal_records.nte -> /records/criminal_records.db)
/// DataServer HDD .db files are authoritative for all NTOS apps, routed via <see cref="NetworkRouterSystem"/>,
/// cached locally on client HDDs for offline inspection, and synced back to live Security HUD icons on criminal edits.
/// </summary>
public sealed partial class RecordsProgramsSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private SharedFileSystemSystem _fileSystem = default!;
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private NetworkBandwidthSystem _bandwidth = default!;
    [Dependency] private DataServerSystem _dataServer = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private ServerStationSystem _station = default!;
    [Dependency] private StationRecordsSystem _stationRecords = default!;
    [Dependency] private CriminalRecordsSystem _criminalRecords = default!;
    [Dependency] private LockSystem _lock = default!;
    [Dependency] private StationAppsSystem _stationApps = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;

    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;

    private static readonly ProtoId<AccessLevelPrototype> SecurityAccess = "Security";
    private static readonly ProtoId<AccessLevelPrototype> CommandAccess = "Command";
    private static readonly ProtoId<AccessLevelPrototype> HeadOfPersonnelAccess = "HeadOfPersonnel";

    private const int MaxStationRecords = 256;
    private const int MaxCrimeHistoryEntries = 32;
    private const int MaxCrimeNoteLength = 160;

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<StationRecordsProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnStationRecordsBuiOpened);
            subs.Event<BoundUIClosedEvent>(OnStationRecordsBuiClosed);
            subs.Event<StationRecordsActionMessage>(OnStationRecordsAction);
        });

        Subs.BuiEvents<CriminalRecordsProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnCriminalRecordsBuiOpened);
            subs.Event<BoundUIClosedEvent>(OnCriminalRecordsBuiClosed);
            subs.Event<CriminalRecordsActionMessage>(OnCriminalRecordsAction);
        });
    }

    [SubscribeLocalEvent]
    private void OnStationRecordsStartup(Entity<StationRecordsProgramComponent> ent, ref ProgramStartupEvent args)
    {
        SyncStationRecords(ent.Owner, args.ComputerUid, ent.Comp, null);
    }

    [SubscribeLocalEvent]
    private void OnStationRecordsActivated(Entity<StationRecordsProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        SyncStationRecords(ent.Owner, args.ComputerUid, ent.Comp, null);
    }

    [SubscribeLocalEvent]
    private void OnStationRecordsOsAuthChanged(Entity<StationRecordsProgramComponent> ent, ref ComputerOsAuthChangedEvent args)
    {
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid && compUid == args.ComputerUid)
            SyncStationRecords(ent.Owner, compUid, ent.Comp, null);
    }

    [SubscribeLocalEvent]
    private void OnStationRecordsHardwareChanged(Entity<StationRecordsProgramComponent> ent, ref ComputerHardwareChangedEvent args)
    {
        SyncStationRecords(ent.Owner, args.ComputerUid, ent.Comp, null);
    }

    [SubscribeLocalEvent]
    private void OnStationRecordsServiceSubscriptionChanged(Entity<StationRecordsProgramComponent> ent, ref NetworkServiceSubscriptionChangedEvent args)
    {
        if (args.ServiceType != NetworkConnectionType.RecordSubscription)
            return;

        SyncStationRecords(ent.Owner, args.ComputerUid, ent.Comp, null);
    }

    [SubscribeLocalEvent]
    private void OnStationRecordsDeactivated(Entity<StationRecordsProgramComponent> ent, ref ProgramDeactivatedEvent args)
    {
        _router.CloseRecordSubscriptionsForProgram(args.ComputerUid, ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnStationRecordsTerminated(Entity<StationRecordsProgramComponent> ent, ref ProgramTerminatedEvent args)
    {
        _bandwidth.CancelTransfersForProgram(ent.Owner);
        _router.CloseRecordSubscriptionsForProgram(args.ComputerUid, ent.Owner);
    }

    private void OnStationRecordsBuiOpened(Entity<StationRecordsProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
            SyncStationRecords(ent.Owner, compUid, ent.Comp, args.Actor);
    }

    private void OnStationRecordsBuiClosed(Entity<StationRecordsProgramComponent> ent, ref BoundUIClosedEvent args)
    {
        if (!_ui.IsUiOpen(ent.Owner, ProgramUiKey.Key) &&
            _programQuery.TryComp(ent.Owner, out var prog) &&
            prog.Computer is { } compUid)
        {
            _router.CloseRecordSubscriptionsForProgram(compUid, ent.Owner);
        }
    }

    [SubscribeLocalEvent]
    private void OnCriminalRecordsStartup(Entity<CriminalRecordsProgramComponent> ent, ref ProgramStartupEvent args)
    {
        SyncCriminalRecords(ent.Owner, args.ComputerUid, ent.Comp, null);
    }

    [SubscribeLocalEvent]
    private void OnCriminalRecordsActivated(Entity<CriminalRecordsProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        SyncCriminalRecords(ent.Owner, args.ComputerUid, ent.Comp, null);
    }

    [SubscribeLocalEvent]
    private void OnCriminalRecordsOsAuthChanged(Entity<CriminalRecordsProgramComponent> ent, ref ComputerOsAuthChangedEvent args)
    {
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid && compUid == args.ComputerUid)
            SyncCriminalRecords(ent.Owner, compUid, ent.Comp, null);
    }

    [SubscribeLocalEvent]
    private void OnCriminalRecordsHardwareChanged(Entity<CriminalRecordsProgramComponent> ent, ref ComputerHardwareChangedEvent args)
    {
        SyncCriminalRecords(ent.Owner, args.ComputerUid, ent.Comp, null);
    }

    [SubscribeLocalEvent]
    private void OnCriminalRecordsServiceSubscriptionChanged(Entity<CriminalRecordsProgramComponent> ent, ref NetworkServiceSubscriptionChangedEvent args)
    {
        if (args.ServiceType != NetworkConnectionType.RecordSubscription)
            return;

        SyncCriminalRecords(ent.Owner, args.ComputerUid, ent.Comp, null);
    }

    [SubscribeLocalEvent]
    private void OnCriminalRecordsDeactivated(Entity<CriminalRecordsProgramComponent> ent, ref ProgramDeactivatedEvent args)
    {
        _router.CloseRecordSubscriptionsForProgram(args.ComputerUid, ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnCriminalRecordsTerminated(Entity<CriminalRecordsProgramComponent> ent, ref ProgramTerminatedEvent args)
    {
        _bandwidth.CancelTransfersForProgram(ent.Owner);
        _router.CloseRecordSubscriptionsForProgram(args.ComputerUid, ent.Owner);
    }

    private void OnCriminalRecordsBuiOpened(Entity<CriminalRecordsProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
            SyncCriminalRecords(ent.Owner, compUid, ent.Comp, args.Actor);
    }

    private void OnCriminalRecordsBuiClosed(Entity<CriminalRecordsProgramComponent> ent, ref BoundUIClosedEvent args)
    {
        if (!_ui.IsUiOpen(ent.Owner, ProgramUiKey.Key) &&
            _programQuery.TryComp(ent.Owner, out var prog) &&
            prog.Computer is { } compUid)
        {
            _router.CloseRecordSubscriptionsForProgram(compUid, ent.Owner);
        }
    }

    public void RefreshRecordsForHostLock(EntityUid compUid, bool locked)
    {
        if (!_computerQuery.TryComp(compUid, out var comp))
            return;

        foreach (var progUid in comp.RunningPrograms)
        {
            if (TryComp<StationRecordsProgramComponent>(progUid, out var st))
            {
                if (locked)
                    SendStationRecordsFromLocalCache(progUid, compUid, st, true, "Console locked.", null);
                else
                    SyncStationRecords(progUid, compUid, st, null);
            }

            if (TryComp<CriminalRecordsProgramComponent>(progUid, out var cr))
            {
                if (locked)
                    SendCriminalRecordsFromLocalCache(progUid, compUid, cr, true, "Console locked.", null);
                else
                    SyncCriminalRecords(progUid, compUid, cr, null);
            }
        }
    }

    public void RefreshOpenStationRecords(EntityUid serverCompUid, EntityUid? excludeProgramUid = null)
    {
        void RefreshProgram(EntityUid progUid, EntityUid compUid, StationRecordsProgramComponent comp)
        {
            if (progUid == excludeProgramUid)
                return;

            var activeTransfers = _bandwidth.GetTransfersForProgram(progUid);
            if (activeTransfers.Count > 0)
            {
                if (activeTransfers.Any(t => t.IsUpload))
                    return;
                _bandwidth.CancelTransfersForProgram(progUid, "Refreshing station records.");
            }

            SyncStationRecords(progUid, compUid, comp, null);
        }

        _computer.ForEachRunningProgramOnHost<StationRecordsProgramComponent>(serverCompUid, RefreshProgram);
        _router.ForEachRecordSubscriber(serverCompUid, (progUid, compUid) =>
        {
            if (TryComp<StationRecordsProgramComponent>(progUid, out var comp))
                RefreshProgram(progUid, compUid, comp);
        });
    }

    public void RefreshOpenCriminalRecords(EntityUid serverCompUid, EntityUid? excludeProgramUid = null)
    {
        void RefreshProgram(EntityUid progUid, EntityUid compUid, CriminalRecordsProgramComponent comp)
        {
            if (progUid == excludeProgramUid)
                return;

            var activeTransfers = _bandwidth.GetTransfersForProgram(progUid);
            if (activeTransfers.Count > 0)
            {
                if (activeTransfers.Any(t => t.IsUpload))
                    return;
                _bandwidth.CancelTransfersForProgram(progUid, "Refreshing criminal records.");
            }

            SyncCriminalRecords(progUid, compUid, comp, null);
        }

        _computer.ForEachRunningProgramOnHost<CriminalRecordsProgramComponent>(serverCompUid, RefreshProgram);
        _router.ForEachRecordSubscriber(serverCompUid, (progUid, compUid) =>
        {
            if (TryComp<CriminalRecordsProgramComponent>(progUid, out var comp))
                RefreshProgram(progUid, compUid, comp);
        });
    }

    public void RefreshRecordProgramsFromLocalCache(EntityUid compUid, string filePath)
    {
        if (filePath.Equals(StationRecordsProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
        {
            _computer.ForEachRunningProgramOnHost<StationRecordsProgramComponent>(
                compUid,
                (progUid, hostCompUid, comp) => SendStationRecordsFromLocalCache(progUid, hostCompUid, comp, true, $"Updated from network packet -> {filePath}", null),
                onlyOpenUi: false);
        }
        else if (filePath.Equals(CriminalRecordsProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
        {
            _computer.ForEachRunningProgramOnHost<CriminalRecordsProgramComponent>(
                compUid,
                (progUid, hostCompUid, comp) => SendCriminalRecordsFromLocalCache(progUid, hostCompUid, comp, true, $"Updated from network packet -> {filePath}", null),
                onlyOpenUi: false);
        }
    }
}
