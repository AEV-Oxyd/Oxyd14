using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Packets;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Access.Components;
using Content.Shared.PDA;
using Content.Shared.PDA.Ringer;
using Content.Server.Instruments;
using Robust.Shared.Maths;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Server runtime for the dedicated handheld PDA Operating System (<see cref="PdaOsProgramComponent"/>).
/// All generic shell actions (views, app launch/switch/close, hardware/network/auth) are handled
/// uniformly by <see cref="OsProgramSystem"/> via <see cref="OsShellComponent"/>; this system only
/// supplies PDA-specific startup and UI state.
/// </summary>
public sealed partial class PdaOsSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private OsProgramSystem _osPrograms = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;

    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<ComputerStatsComponent> _statsQuery = default!;
    [Dependency] private EntityQuery<OsShellComponent> _shellQuery = default!;
    [Dependency] private EntityQuery<PdaComponent> _pdaQuery = default!;
    [Dependency] private EntityQuery<IdCardComponent> _idCardQuery = default!;

    [SubscribeLocalEvent]
    private void OnPdaOsStartup(Entity<PdaOsProgramComponent> ent, ref ProgramStartupEvent args)
    {
        _computer.SendPacketToHost(args.ComputerUid, ComputerDevicePorts.MachineCommandReceiver, new ComputerPacket("status_request"));
        UpdatePdaOsUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnPdaOsRefreshUi(Entity<PdaOsProgramComponent> ent, ref OsShellRefreshUiEvent args)
    {
        UpdatePdaOsUi(ent.Owner);
    }

    public void UpdatePdaOsUi(EntityUid progUid)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        if (!HasComp<PdaOsProgramComponent>(progUid) ||
            !_programQuery.TryComp(progUid, out var prog) ||
            prog.Computer is not { } compUid ||
            !_computerQuery.TryComp(compUid, out var comp))
        {
            return;
        }

        var currentView = _shellQuery.TryComp(progUid, out var shell) ? shell.CurrentView : OsShellView.Home;
        var stats = _statsQuery.CompOrNull(compUid) ?? EnsureComp<ComputerStatsComponent>(compUid);
        var (installed, running) = _osPrograms.BuildProgramLists(compUid, comp);
        var ports = _computer.GetMirroredPorts(compUid, comp);
        var hwSummary = _osPrograms.BuildHardwareSummary(compUid, comp, stats);

        NetEntity? activeChild = comp.ActiveProgram is { } ap && Exists(ap) && ap != progUid
            ? GetNetEntity(ap)
            : null;

        string? ownerName = null;
        string? ownerJob = null;
        string? stationName = null;
        string? alertLevel = null;
        var alertColor = Color.White;
        string? idName = null;
        string? penName = null;
        string? paiName = null;
        string? diskName = null;
        var flashlightOn = false;
        var hasRinger = false;
        var hasInstrument = false;
        var hasUplinkUnlocked = false;

        if (comp.HostMachine is { } hm && Exists(hm))
        {
            hasRinger = HasComp<RingerComponent>(hm);
            hasInstrument = HasComp<InstrumentComponent>(hm);
            hasUplinkUnlocked = TryComp<RingerUplinkComponent>(hm, out var uplink) && uplink.Unlocked;

            if (_pdaQuery.TryComp(hm, out var pda))
            {
                ownerName = pda.OwnerName;
                stationName = pda.StationName;
                alertLevel = pda.StationAlertLevel?.Id;
                alertColor = pda.StationAlertColor;
                flashlightOn = pda.FlashlightOn;

                var idUid = pda.IdSlot.Item ?? pda.ContainedId;
                if (idUid is { Valid: true } id && Exists(id))
                {
                    idName = MetaData(id).EntityName;
                    if (_idCardQuery.TryComp(id, out var idCard))
                    {
                        if (!string.IsNullOrWhiteSpace(idCard.FullName))
                            ownerName = idCard.FullName;
                        ownerJob = idCard.LocalizedJobTitle;
                    }
                }

                if (pda.PenSlot.Item is { Valid: true } pen && Exists(pen))
                    penName = MetaData(pen).EntityName;

                if (pda.PaiSlot.Item is { Valid: true } pai && Exists(pai))
                    paiName = MetaData(pai).EntityName;

                if (_computer.TryGetInsertedDisk(compUid, out _, out _, out var insDiskName))
                    diskName = insDiskName;
            }
        }

        var authLabel = _computer.GetEffectiveOsAuthDisplayLabel(compUid, comp);
        var state = new PdaOsUiState(
            comp.HostTitle,
            comp.HostSubtitle,
            comp.BorderColor,
            ownerName,
            ownerJob,
            stationName,
            alertLevel,
            alertColor,
            idName,
            penName,
            paiName,
            diskName,
            flashlightOn,
            hasRinger,
            hasInstrument,
            hasUplinkUnlocked,
            currentView,
            activeChild,
            installed,
            running,
            ports,
            hwSummary,
            string.IsNullOrWhiteSpace(authLabel) ? null : authLabel);

        _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }
}
