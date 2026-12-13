using System.Globalization;
using System.Linq;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Packets;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Chemistry;
using Content.Shared.Chemistry.Reagent;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Server logic for <see cref="ChemMasterProgramComponent"/> and
/// <see cref="ChemMixerProgramComponent"/>.
/// </summary>
public sealed partial class ChemMasterProgramSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private ChemDispenserProgramSystem _dispenserProg = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;

    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<ChemMasterProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnChemMasterBuiOpened);
            subs.Event<ChemMasterActionMessage>(OnChemMasterAction);
        });

        Subs.BuiEvents<ChemMixerProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnChemMixerBuiOpened);
            subs.Event<ChemMixerActionMessage>(OnChemMixerAction);
        });
    }

    [SubscribeLocalEvent]
    private void OnChemMasterStartup(Entity<ChemMasterProgramComponent> ent, ref ProgramStartupEvent args)
    {
        RequestStatus(args.ComputerUid);
        UpdateMasterUi(ent.Owner, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnChemMasterActivated(Entity<ChemMasterProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        RequestStatus(args.ComputerUid);
        UpdateMasterUi(ent.Owner, ent.Comp);
    }

    private void OnChemMasterBuiOpened(Entity<ChemMasterProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        RequestStatus(compUid, args.Actor);
        UpdateMasterUi(ent.Owner, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnChemMasterDeviceLink(Entity<ChemMasterProgramComponent> ent, ref ProgramDeviceLinkReceivedEvent args)
    {
        if (!ChemMasterStatusPacket.TryMatch(args.Packet, out var pkt))
            return;

        ApplyStatusPacket(ent.Comp, pkt);
        Dirty(ent);

        if (!string.IsNullOrWhiteSpace(ent.Comp.StatusMessage))
        {
            var isWarn = ent.Comp.StatusMessage.Contains("Insert", StringComparison.OrdinalIgnoreCase) ||
                         ent.Comp.StatusMessage.Contains("Insufficient", StringComparison.OrdinalIgnoreCase) ||
                         ent.Comp.StatusMessage.Contains("Not enough", StringComparison.OrdinalIgnoreCase) ||
                         ent.Comp.StatusMessage.Contains("empty", StringComparison.OrdinalIgnoreCase) ||
                         ent.Comp.StatusMessage.Contains("full", StringComparison.OrdinalIgnoreCase) ||
                         ent.Comp.StatusMessage.Contains("space", StringComparison.OrdinalIgnoreCase) ||
                         ent.Comp.StatusMessage.Contains("Invalid", StringComparison.OrdinalIgnoreCase) ||
                         ent.Comp.StatusMessage.Contains("too long", StringComparison.OrdinalIgnoreCase) ||
                         ent.Comp.StatusMessage.Contains("must be", StringComparison.OrdinalIgnoreCase) ||
                         ent.Comp.StatusMessage.Contains("does not hold", StringComparison.OrdinalIgnoreCase);
            _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage,
                severity: isWarn ? ComputerToastSeverity.Warning : ComputerToastSeverity.Info);
        }

        UpdateMasterUi(ent.Owner, ent.Comp);
    }

    private void OnChemMasterAction(Entity<ChemMasterProgramComponent> ent, ref ChemMasterActionMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
            return;

        switch (args.Action)
        {
            case ChemMasterAction.Refresh:
                RequestStatus(compUid, args.Actor);
                return;
            case ChemMasterAction.SetMode:
            {
                var pkt = new ComputerPacket("set_mode");
                pkt.Set("Mode", args.Amount);
                SendCommand(compUid, "set_mode", string.Empty, args.Actor, pkt);
                return;
            }
            case ChemMasterAction.CycleSort:
                SendCommand(compUid, "cycle_sort", string.Empty, args.Actor, new ComputerPacket("cycle_sort"));
                return;
            case ChemMasterAction.SetPillType:
            {
                var pkt = new ComputerPacket("set_pill_type");
                pkt.Set("PillType", args.Amount);
                SendCommand(compUid, "set_pill_type", string.Empty, args.Actor, pkt);
                return;
            }
            case ChemMasterAction.SetDrawSource:
            {
                var pkt = new ComputerPacket("set_draw_source");
                pkt.Set("DrawSource", args.Amount);
                SendCommand(compUid, "set_draw_source", string.Empty, args.Actor, pkt);
                return;
            }
            case ChemMasterAction.ReagentAction:
            {
                var pkt = new ComputerPacket("reagent_action");
                pkt.Set("ReagentId", ComputerRateLimitSystem.Clamp(args.ReagentId, 64));
                pkt.Set("Amount", args.Amount);
                pkt.Set("FromBuffer", args.FromBuffer);
                SendCommand(compUid, "reagent_action", string.Empty, args.Actor, pkt);
                return;
            }
            case ChemMasterAction.EjectInput:
            {
                var pkt = new ComputerPacket("eject_input");
                pkt.SetReference("ActorUid", args.Actor);
                SendCommand(compUid, "eject_input", string.Empty, args.Actor, pkt);
                return;
            }
            case ChemMasterAction.EjectOutput:
            {
                var pkt = new ComputerPacket("eject_output");
                pkt.SetReference("ActorUid", args.Actor);
                SendCommand(compUid, "eject_output", string.Empty, args.Actor, pkt);
                return;
            }
            case ChemMasterAction.CreatePills:
            {
                var pkt = new ComputerPacket("create_pills");
                pkt.Set("Dosage", (int) args.Dosage);
                pkt.Set("Count", (int) args.Count);
                pkt.Set("Label", ComputerRateLimitSystem.Clamp(args.Label, 32));
                pkt.SetReference("ActorUid", args.Actor);
                SendCommand(compUid, "create_pills", string.Empty, args.Actor, pkt);
                return;
            }
            case ChemMasterAction.OutputBottle:
            {
                var pkt = new ComputerPacket("output_bottle");
                pkt.Set("Dosage", (int) args.Dosage);
                pkt.Set("Label", ComputerRateLimitSystem.Clamp(args.Label, 32));
                pkt.SetReference("ActorUid", args.Actor);
                SendCommand(compUid, "output_bottle", string.Empty, args.Actor, pkt);
                return;
            }
            case ChemMasterAction.OutputSyringe:
            {
                var pkt = new ComputerPacket("output_syringe");
                pkt.Set("Dosage", (int) args.Dosage);
                pkt.Set("Label", ComputerRateLimitSystem.Clamp(args.Label, 32));
                pkt.SetReference("ActorUid", args.Actor);
                SendCommand(compUid, "output_syringe", string.Empty, args.Actor, pkt);
                return;
            }
            case ChemMasterAction.OpenMixer:
            {
                if (!_computer.TryLaunchExecutable(compUid, "/bin/chem_mixer.nte", out _, out var err, args.Actor))
                    _computer.SendProgramActionToast(ent.Owner, string.IsNullOrWhiteSpace(err) ? "Unable to open Chem Mixer." : err, args.Actor, ComputerToastSeverity.Warning);
                return;
            }
        }
    }

    // =========================================================================
    // CHEM MIXER / COMBINER
    // =========================================================================

    [SubscribeLocalEvent]
    private void OnChemMixerStartup(Entity<ChemMixerProgramComponent> ent, ref ProgramStartupEvent args)
    {
        RequestStatus(args.ComputerUid);
        UpdateMixerUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnChemMixerActivated(Entity<ChemMixerProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        RequestStatus(args.ComputerUid);
        UpdateMixerUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnChemMixerFileSystemChanged(Entity<ChemMixerProgramComponent> ent, ref FileSystemChangedEvent args)
    {
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
            UpdateMixerUi(ent.Owner, compUid, ent.Comp);
    }

    private void OnChemMixerBuiOpened(Entity<ChemMixerProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        RequestStatus(compUid, args.Actor);
        UpdateMixerUi(ent.Owner, compUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnChemMixerDeviceLink(Entity<ChemMixerProgramComponent> ent, ref ProgramDeviceLinkReceivedEvent args)
    {
        if (!ChemMasterStatusPacket.TryMatch(args.Packet, out var pkt))
            return;

        ent.Comp.HasTelemetry = true;
        ent.Comp.PillType = (uint) Math.Max(0, pkt.GetInt("PillType", (int) ent.Comp.PillType));
        ent.Comp.PillDosageLimit = (uint) Math.Max(1, pkt.GetInt("PillDosageLimit", (int) ent.Comp.PillDosageLimit));
        ent.Comp.BufferReagents = ParseReagentList(pkt.GetString("BufferReagentsRaw", string.Empty) ?? string.Empty);
        ent.Comp.InputReagents = ParseReagentList(pkt.GetString("InputReagentsRaw", string.Empty) ?? string.Empty);

        var outName = pkt.GetString("OutputContainerName", string.Empty) ?? string.Empty;
        ent.Comp.OutputContainerName = string.IsNullOrWhiteSpace(outName) ? null : outName;
        ent.Comp.OutputVolume = pkt.GetFloat("OutputVolume", 0f);
        ent.Comp.OutputMaxVolume = pkt.GetFloat("OutputMaxVolume", 0f);
        ent.Comp.OutputHoldsReagents = pkt.GetBool("OutputHoldsReagents", false);
        ent.Comp.OutputHoldsEntities = pkt.GetBool("OutputHoldsEntities", false);
        ent.Comp.OutputIsSyringe = pkt.GetBool("OutputIsSyringe", false);

        var feedback = pkt.GetString("StatusFeedback", string.Empty) ?? string.Empty;
        ent.Comp.StatusMessage = feedback;
        Dirty(ent);

        if (!string.IsNullOrWhiteSpace(feedback))
        {
            var isWarn = feedback.Contains("Insert", StringComparison.OrdinalIgnoreCase) ||
                         feedback.Contains("Not enough", StringComparison.OrdinalIgnoreCase) ||
                         feedback.Contains("full", StringComparison.OrdinalIgnoreCase) ||
                         feedback.Contains("exceeds", StringComparison.OrdinalIgnoreCase);
            _computer.SendProgramActionToast(ent.Owner, feedback,
                severity: isWarn ? ComputerToastSeverity.Warning : ComputerToastSeverity.Success);
        }

        UpdateMixerUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    private void OnChemMixerAction(Entity<ChemMixerProgramComponent> ent, ref ChemMixerActionMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
            return;

        switch (args.Action)
        {
            case ChemMixerAction.Refresh:
                RequestStatus(compUid, args.Actor);
                return;

            case ChemMixerAction.ReturnToChemMaster:
                _computer.TryLaunchExecutable(compUid, "/bin/chem_master.nte", out _, out _, args.Actor);
                return;

            case ChemMixerAction.MixCombine:
            {
                var validIngredients = args.Ingredients
                    .Where(i => !string.IsNullOrWhiteSpace(i.ReagentId) && i.Amount > 0f)
                    .Take(32)
                    .ToList();

                if (validIngredients.Count == 0)
                {
                    _computer.SendProgramActionToast(ent.Owner, "Add at least one reagent to mix.", args.Actor, ComputerToastSeverity.Warning);
                    return;
                }

                var raw = string.Join(";", validIngredients.Select(i =>
                    $"{ComputerRateLimitSystem.Clamp(i.ReagentId.Trim(), 64)}={i.Amount.ToString("0.##", CultureInfo.InvariantCulture)}"));

                var pkt = new ComputerPacket("mix_combine");
                pkt.Set("IngredientsRaw", raw);
                pkt.Set("OutputForm", args.OutputForm.ToString());
                pkt.Set("SourceMode", args.SourceMode.ToString());
                pkt.Set("UseAllAvailable", args.UseAllAvailable);
                pkt.Set("BatchCount", Math.Max(1, args.BatchCount));
                pkt.Set("PillType", (int) args.PillType);
                pkt.Set("Label", ComputerRateLimitSystem.Clamp(args.Label, 32));
                pkt.SetReference("ActorUid", args.Actor);
                SendCommand(compUid, "mix_combine", string.Empty, args.Actor, pkt);
                return;
            }
        }
    }

    private void ApplyStatusPacket(ChemMasterProgramComponent comp, ComputerPacket pkt)
    {
        comp.HasTelemetry = true;
        var modeInt = pkt.GetInt("Mode", (int) comp.Mode);
        if (Enum.IsDefined((ChemMasterMode) modeInt))
            comp.Mode = (ChemMasterMode) modeInt;

        var sortInt = pkt.GetInt("SortingType", (int) comp.SortingType);
        if (Enum.IsDefined((ChemMasterSortingType) sortInt))
            comp.SortingType = (ChemMasterSortingType) sortInt;

        var drawInt = pkt.GetInt("DrawSource", (int) comp.DrawSource);
        if (Enum.IsDefined((ChemMasterDrawSource) drawInt))
            comp.DrawSource = (ChemMasterDrawSource) drawInt;

        comp.PillType = (uint) Math.Max(0, pkt.GetInt("PillType", (int) comp.PillType));
        comp.PillDosageLimit = (uint) Math.Max(1, pkt.GetInt("PillDosageLimit", (int) comp.PillDosageLimit));

        comp.BufferVolume = pkt.GetFloat("BufferVolume", 0f);
        comp.BufferReagents = ParseReagentList(pkt.GetString("BufferReagentsRaw", string.Empty) ?? string.Empty);

        var inName = pkt.GetString("InputContainerName", string.Empty) ?? string.Empty;
        comp.InputContainerName = string.IsNullOrWhiteSpace(inName) ? null : inName;
        comp.InputVolume = pkt.GetFloat("InputVolume", 0f);
        comp.InputMaxVolume = pkt.GetFloat("InputMaxVolume", 0f);
        comp.InputReagents = ParseReagentList(pkt.GetString("InputReagentsRaw", string.Empty) ?? string.Empty);

        var outName = pkt.GetString("OutputContainerName", string.Empty) ?? string.Empty;
        comp.OutputContainerName = string.IsNullOrWhiteSpace(outName) ? null : outName;
        comp.OutputVolume = pkt.GetFloat("OutputVolume", 0f);
        comp.OutputMaxVolume = pkt.GetFloat("OutputMaxVolume", 0f);
        comp.OutputHoldsReagents = pkt.GetBool("OutputHoldsReagents", false);
        comp.OutputHoldsEntities = pkt.GetBool("OutputHoldsEntities", false);
        comp.OutputIsSyringe = pkt.GetBool("OutputIsSyringe", false);
        comp.OutputReagents = ParseReagentList(pkt.GetString("OutputReagentsRaw", string.Empty) ?? string.Empty);

        var entities = new List<string>();
        var entRaw = pkt.GetString("OutputEntitiesRaw", string.Empty) ?? string.Empty;
        foreach (var e in entRaw.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = e.Split('|', 2);
            if (parts.Length == 2)
                entities.Add($"{parts[0]} ({parts[1]}u)");
        }
        comp.OutputEntities = entities;
        comp.StatusMessage = pkt.GetString("StatusFeedback", string.Empty) ?? string.Empty;
    }

    private List<ChemReagentEntryDto> ParseReagentList(string raw)
    {
        var list = new List<ChemReagentEntryDto>();
        foreach (var pair in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=', 2);
            if (kv.Length != 2)
                continue;
            if (!float.TryParse(kv[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var qty))
                continue;
            var rid = kv[0].Trim();
            var locName = _proto.TryIndex<ReagentPrototype>(rid, out var rProto) ? rProto.LocalizedName : rid;
            list.Add(new ChemReagentEntryDto(rid, locName, qty));
        }
        return list;
    }

    private void RequestStatus(EntityUid compUid, EntityUid? actor = null)
    {
        SendCommand(compUid, "status_request", string.Empty, actor, new ComputerPacket("status_request"));
    }

    private void SendCommand(EntityUid compUid, string cmd, string arg, EntityUid? actor, ComputerPacket pkt)
    {
        if (!_computer.TryInvokeDeviceLinkPort(compUid, "ChemMasterCommandSink", isHostPort: true, cmd, arg, out _, actor, pkt))
            _computer.TryInvokeDeviceLinkPort(compUid, "MachineCommandReceiver", isHostPort: true, cmd, arg, out _, actor, pkt);
    }

    private void UpdateMasterUi(EntityUid progUid, ChemMasterProgramComponent comp)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        var state = new ChemMasterUiState(
            comp.HasTelemetry,
            comp.Mode,
            comp.SortingType,
            comp.DrawSource,
            comp.PillType,
            comp.PillDosageLimit,
            comp.BufferVolume,
            comp.BufferReagents,
            comp.InputContainerName,
            comp.InputVolume,
            comp.InputMaxVolume,
            comp.InputReagents,
            comp.OutputContainerName,
            comp.OutputVolume,
            comp.OutputMaxVolume,
            comp.OutputHoldsReagents,
            comp.OutputHoldsEntities,
            comp.OutputIsSyringe,
            comp.OutputReagents,
            comp.OutputEntities,
            comp.StatusMessage);
        _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }

    private void UpdateMixerUi(EntityUid progUid, EntityUid compUid, ChemMixerProgramComponent comp)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        var recipes = _dispenserProg.CollectChemRecipes(compUid);
        var state = new ChemMixerUiState(
            comp.HasTelemetry,
            comp.BufferReagents,
            comp.InputReagents,
            recipes,
            comp.PillType,
            comp.PillDosageLimit,
            comp.OutputContainerName,
            comp.OutputVolume,
            comp.OutputMaxVolume,
            comp.OutputHoldsReagents,
            comp.OutputHoldsEntities,
            comp.OutputIsSyringe,
            comp.StatusMessage);
        _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }
}
