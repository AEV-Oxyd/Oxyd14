using System.Globalization;
using System.Linq;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Packets;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Chemistry.Reagent;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Server logic for <see cref="ChemDispenserProgramComponent"/> and
/// <see cref="ChemRecipeCreatorProgramComponent"/>.
/// </summary>
public sealed partial class ChemDispenserProgramSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private SharedFileSystemSystem _fileSystem = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;

    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<ChemDispenserProgramComponent> _dispenserProgQuery = default!;

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<ChemDispenserProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnDispenserBuiOpened);
            subs.Event<ChemDispenserActionMessage>(OnDispenserAction);
        });

        Subs.BuiEvents<ChemRecipeCreatorProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnCreatorBuiOpened);
            subs.Event<ChemRecipeCreatorActionMessage>(OnCreatorAction);
        });
    }

    [SubscribeLocalEvent]
    private void OnDispenserStartup(Entity<ChemDispenserProgramComponent> ent, ref ProgramStartupEvent args)
    {
        RequestStatus(args.ComputerUid);
        UpdateDispenserUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnDispenserActivated(Entity<ChemDispenserProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        RequestStatus(args.ComputerUid);
        UpdateDispenserUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnDispenserFileSystemChanged(Entity<ChemDispenserProgramComponent> ent, ref FileSystemChangedEvent args)
    {
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
            UpdateDispenserUi(ent.Owner, compUid, ent.Comp);
    }

    private void OnDispenserBuiOpened(Entity<ChemDispenserProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        RequestStatus(compUid, args.Actor);
        UpdateDispenserUi(ent.Owner, compUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnDispenserDeviceLink(Entity<ChemDispenserProgramComponent> ent, ref ProgramDeviceLinkReceivedEvent args)
    {
        if (!ChemDispenserStatusPacket.TryMatch(args.Packet, out var pkt))
            return;

        ent.Comp.HasTelemetry = true;
        ent.Comp.DispenseAmount = pkt.GetInt("DispenseAmount", ent.Comp.DispenseAmount);

        var outName = pkt.GetString("OutputContainerName", string.Empty) ?? string.Empty;
        ent.Comp.OutputContainerName = string.IsNullOrWhiteSpace(outName) ? null : outName;
        ent.Comp.OutputVolume = pkt.GetFloat("OutputVolume", 0f);
        ent.Comp.OutputMaxVolume = pkt.GetFloat("OutputMaxVolume", 0f);

        var outReagents = new List<ChemReagentEntryDto>();
        var outRaw = pkt.GetString("OutputReagentsRaw", string.Empty) ?? string.Empty;
        foreach (var pair in outRaw.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=', 2);
            if (kv.Length != 2)
                continue;
            if (!float.TryParse(kv[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var qty))
                continue;
            var rid = kv[0].Trim();
            var locName = _proto.TryIndex<ReagentPrototype>(rid, out var rProto) ? rProto.LocalizedName : rid;
            outReagents.Add(new ChemReagentEntryDto(rid, locName, qty));
        }
        ent.Comp.OutputReagents = outReagents;

        ent.Comp.Inventory = ParseDispenserInventory(pkt);

        var feedback = pkt.GetString("StatusFeedback", string.Empty) ?? string.Empty;
        ent.Comp.StatusMessage = feedback;
        Dirty(ent);

        if (!string.IsNullOrWhiteSpace(feedback))
        {
            var sev = feedback.Contains("missing", StringComparison.OrdinalIgnoreCase) ||
                      feedback.Contains("Insert", StringComparison.OrdinalIgnoreCase)
                ? ComputerToastSeverity.Warning
                : ComputerToastSeverity.Info;
            _computer.SendProgramActionToast(ent.Owner, feedback, severity: sev);
        }

        UpdateDispenserUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    private void OnDispenserAction(Entity<ChemDispenserProgramComponent> ent, ref ChemDispenserActionMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
            return;

        switch (args.Action)
        {
            case ChemDispenserAction.Refresh:
                RequestStatus(compUid, args.Actor);
                return;
            case ChemDispenserAction.SetAmount:
            {
                var pkt = new ComputerPacket("set_amount");
                pkt.Set("Amount", args.Amount);
                SendCommand(compUid, "set_amount", args.Amount.ToString(CultureInfo.InvariantCulture), args.Actor, pkt);
                return;
            }
            case ChemDispenserAction.Dispense:
            {
                var loc = ComputerRateLimitSystem.Clamp(args.Argument, 64);
                var pkt = new ComputerPacket("dispense");
                pkt.Set("Location", loc);
                SendCommand(compUid, "dispense", loc, args.Actor, pkt);
                return;
            }
            case ChemDispenserAction.EjectJug:
            {
                var loc = ComputerRateLimitSystem.Clamp(args.Argument, 64);
                var pkt = new ComputerPacket("eject_jug");
                pkt.Set("Location", loc);
                pkt.SetReference("ActorUid", args.Actor);
                SendCommand(compUid, "eject_jug", loc, args.Actor, pkt);
                return;
            }
            case ChemDispenserAction.EjectBeaker:
            {
                var pkt = new ComputerPacket("eject_beaker");
                pkt.SetReference("ActorUid", args.Actor);
                SendCommand(compUid, "eject_beaker", string.Empty, args.Actor, pkt);
                return;
            }
            case ChemDispenserAction.ClearBeaker:
            {
                var pkt = new ComputerPacket("clear_beaker");
                SendCommand(compUid, "clear_beaker", string.Empty, args.Actor, pkt);
                return;
            }
            case ChemDispenserAction.ExecuteRecipe:
            {
                var path = ComputerRateLimitSystem.Clamp(args.Argument, 256);
                if (!TryFindRecipeFile(compUid, path, out var recipeFile))
                {
                    _computer.SendProgramActionToast(ent.Owner, "Chem recipe file not found.", args.Actor, ComputerToastSeverity.Warning);
                    return;
                }

                var recipeName = string.IsNullOrWhiteSpace(recipeFile.RecipeName) ? recipeFile.Name : recipeFile.RecipeName;
                var pkt = new ComputerPacket("dispense_recipe");
                pkt.Set("RecipeName", recipeName);
                pkt.Set("StepsRaw", recipeFile.ToNetworkPayloadString());
                SendCommand(compUid, "dispense_recipe", recipeName, args.Actor, pkt);
                return;
            }
            case ChemDispenserAction.OpenRecipeCreator:
            {
                if (!_computer.TryLaunchExecutable(compUid, "/bin/chem_recipe_creator.nte", out _, out var err, args.Actor))
                    _computer.SendProgramActionToast(ent.Owner, string.IsNullOrWhiteSpace(err) ? "Unable to open Chem Recipe Creator." : err, args.Actor, ComputerToastSeverity.Warning);
                return;
            }
        }
    }

    // =========================================================================
    // CHEM RECIPE CREATOR
    // =========================================================================

    [SubscribeLocalEvent]
    private void OnCreatorStartup(Entity<ChemRecipeCreatorProgramComponent> ent, ref ProgramStartupEvent args)
    {
        SeedCreatorInventoryFromRunningDispenser(args.ComputerUid, ent.Comp);
        RequestStatus(args.ComputerUid);
        UpdateCreatorUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnCreatorActivated(Entity<ChemRecipeCreatorProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        SeedCreatorInventoryFromRunningDispenser(args.ComputerUid, ent.Comp);
        RequestStatus(args.ComputerUid);
        UpdateCreatorUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnCreatorDeviceLink(Entity<ChemRecipeCreatorProgramComponent> ent, ref ProgramDeviceLinkReceivedEvent args)
    {
        if (!ChemDispenserStatusPacket.TryMatch(args.Packet, out var pkt))
            return;

        ent.Comp.DispenserInventory = ParseDispenserInventory(pkt);
        Dirty(ent);
        UpdateCreatorUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnCreatorFileSystemChanged(Entity<ChemRecipeCreatorProgramComponent> ent, ref FileSystemChangedEvent args)
    {
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
            UpdateCreatorUi(ent.Owner, compUid, ent.Comp);
    }

    private void OnCreatorBuiOpened(Entity<ChemRecipeCreatorProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
        {
            SeedCreatorInventoryFromRunningDispenser(compUid, ent.Comp);
            RequestStatus(compUid, args.Actor);
            UpdateCreatorUi(ent.Owner, compUid, ent.Comp);
        }
    }

    private void OnCreatorAction(Entity<ChemRecipeCreatorProgramComponent> ent, ref ChemRecipeCreatorActionMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
            return;

        switch (args.Action)
        {
            case ChemRecipeCreatorAction.Refresh:
                RequestStatus(compUid, args.Actor);
                UpdateCreatorUi(ent.Owner, compUid, ent.Comp);
                return;

            case ChemRecipeCreatorAction.ReturnToDispenser:
                _computer.TryLaunchExecutable(compUid, "/bin/chem_dispenser.nte", out _, out _, args.Actor);
                return;

            case ChemRecipeCreatorAction.DeleteRecipe:
            {
                var path = ComputerRateLimitSystem.Clamp(args.FilePath, 256);
                if (_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs) &&
                    _fileSystem.TryDeleteFile(driveUid.Value, path, fs))
                {
                    ent.Comp.StatusMessage = $"Deleted {path}.";
                    _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor, ComputerToastSeverity.Info);
                }
                else
                {
                    ent.Comp.StatusMessage = "Unable to delete recipe file.";
                    _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor, ComputerToastSeverity.Warning);
                }

                Dirty(ent);
                UpdateCreatorUi(ent.Owner, compUid, ent.Comp);
                return;
            }

            case ChemRecipeCreatorAction.SaveRecipe:
            {
                if (!_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs))
                {
                    ent.Comp.StatusMessage = "No hard drive found.";
                    UpdateCreatorUi(ent.Owner, compUid, ent.Comp);
                    return;
                }

                var recipeName = ComputerRateLimitSystem.Clamp(args.RecipeName.Trim(), 64);
                if (string.IsNullOrWhiteSpace(recipeName))
                {
                    ent.Comp.StatusMessage = "Enter a recipe name.";
                    _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor, ComputerToastSeverity.Warning);
                    UpdateCreatorUi(ent.Owner, compUid, ent.Comp);
                    return;
                }

                var validSteps = args.Steps
                    .Where(s => !string.IsNullOrWhiteSpace(s.ReagentId) && s.Amount > 0)
                    .Take(32)
                    .Select(s =>
                    {
                        var rid = ComputerRateLimitSystem.Clamp(s.ReagentId.Trim(), 64);
                        var lbl = _proto.TryIndex<ReagentPrototype>(rid, out var rProto)
                            ? rProto.LocalizedName
                            : (string.IsNullOrWhiteSpace(s.Label) ? rid : s.Label);
                        return new ChemRecipeStep(rid, lbl, Math.Clamp(s.Amount, 1, 1000));
                    })
                    .ToList();

                if (validSteps.Count == 0)
                {
                    ent.Comp.StatusMessage = "Add at least one reagent step.";
                    _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor, ComputerToastSeverity.Warning);
                    UpdateCreatorUi(ent.Owner, compUid, ent.Comp);
                    return;
                }

                var safeFileName = OxydComputerSystem.SanitizeFileName(recipeName, "recipe");
                var file = new ChemRecipeVirtualFile
                {
                    Name = safeFileName,
                    Extension = "chemrecipe",
                    Directory = "/recipes/",
                    RecipeName = recipeName,
                    Steps = validSteps
                };

                _fileSystem.TryDeleteFile(driveUid.Value, file.FullPath, fs);
                if (_fileSystem.TryWriteFile(driveUid.Value, file, fs))
                {
                    ent.Comp.LoadedFilePath = file.FullPath;
                    ent.Comp.StatusMessage = $"Saved {file.FullPath}";
                    _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor, ComputerToastSeverity.Success);
                }
                else
                {
                    ent.Comp.StatusMessage = "Failed to save .chemrecipe (insufficient storage?).";
                    _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor, ComputerToastSeverity.Error);
                }

                Dirty(ent);
                UpdateCreatorUi(ent.Owner, compUid, ent.Comp);
                return;
            }
        }
    }

    private bool TryFindRecipeFile(EntityUid compUid, string path, out ChemRecipeVirtualFile recipeFile)
    {
        recipeFile = default!;
        if (_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs) &&
            _fileSystem.TryGetFile<ChemRecipeVirtualFile>(driveUid.Value, path, out var local, fs))
        {
            recipeFile = local;
            return true;
        }

        if (_computer.TryGetInsertedDisk(compUid, out var diskUid, out var diskFs, out _) &&
            diskFs != null &&
            _fileSystem.TryGetFile<ChemRecipeVirtualFile>(diskUid, path, out var diskFile, diskFs))
        {
            recipeFile = diskFile;
            return true;
        }

        return false;
    }

    public List<ChemRecipeSummaryDto> CollectChemRecipes(EntityUid compUid)
    {
        var list = new List<ChemRecipeSummaryDto>();
        if (_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs) && fs != null)
        {
            foreach (var f in fs.Files.Values.OfType<ChemRecipeVirtualFile>())
            {
                var name = string.IsNullOrWhiteSpace(f.RecipeName) ? f.Name : f.RecipeName;
                list.Add(new ChemRecipeSummaryDto(f.FullPath, name, f.Steps.Select(s => new ChemRecipeStep(s.ReagentId, s.Label, s.Amount)).ToList(), false));
            }
        }

        if (_computer.TryGetInsertedDisk(compUid, out _, out var diskFs, out _) && diskFs != null)
        {
            foreach (var f in diskFs.Files.Values.OfType<ChemRecipeVirtualFile>())
            {
                var name = string.IsNullOrWhiteSpace(f.RecipeName) ? f.Name : f.RecipeName;
                list.Add(new ChemRecipeSummaryDto(f.FullPath, name, f.Steps.Select(s => new ChemRecipeStep(s.ReagentId, s.Label, s.Amount)).ToList(), true));
            }
        }

        return list.OrderBy(r => r.RecipeName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<ChemDispenserInventoryItemDto> ParseDispenserInventory(ComputerPacket pkt)
    {
        var inv = new List<ChemDispenserInventoryItemDto>();
        var invRaw = pkt.GetString("InventoryRaw", string.Empty) ?? string.Empty;
        foreach (var entry in invRaw.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = entry.Split('|');
            if (parts.Length < 5)
                continue;
            var locKey = parts[0];
            var label = parts[1];
            var reagentId = parts[2];
            float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var qty);
            var color = Color.TryFromHex(parts[4], out var parsedCol) ? parsedCol : Color.White;
            inv.Add(new ChemDispenserInventoryItemDto(locKey, label, reagentId, qty, color));
        }

        return inv;
    }

    private void SeedCreatorInventoryFromRunningDispenser(EntityUid compUid, ChemRecipeCreatorProgramComponent creatorComp)
    {
        if (creatorComp.DispenserInventory.Count > 0 || !_computerQuery.TryComp(compUid, out var comp))
            return;

        foreach (var progUid in comp.RunningPrograms)
        {
            if (_dispenserProgQuery.TryComp(progUid, out var dispProg) && dispProg.Inventory.Count > 0)
            {
                creatorComp.DispenserInventory = new List<ChemDispenserInventoryItemDto>(dispProg.Inventory);
                return;
            }
        }
    }

    private void RequestStatus(EntityUid compUid, EntityUid? actor = null)
    {
        SendCommand(compUid, "status_request", string.Empty, actor, new ComputerPacket("status_request"));
    }

    private void SendCommand(EntityUid compUid, string cmd, string arg, EntityUid? actor, ComputerPacket pkt)
    {
        if (!_computer.TryInvokeDeviceLinkPort(compUid, "ChemDispenserCommandSink", isHostPort: true, cmd, arg, out _, actor, pkt))
            _computer.TryInvokeDeviceLinkPort(compUid, "MachineCommandReceiver", isHostPort: true, cmd, arg, out _, actor, pkt);
    }

    private void UpdateDispenserUi(EntityUid progUid, EntityUid compUid, ChemDispenserProgramComponent comp)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        var recipes = CollectChemRecipes(compUid);
        var state = new ChemDispenserUiState(
            comp.HasTelemetry,
            comp.DispenseAmount,
            comp.OutputContainerName,
            comp.OutputVolume,
            comp.OutputMaxVolume,
            comp.OutputReagents,
            comp.Inventory,
            recipes,
            comp.StatusMessage);
        _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }

    private void UpdateCreatorUi(EntityUid progUid, EntityUid compUid, ChemRecipeCreatorProgramComponent comp)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        var recipes = CollectChemRecipes(compUid);
        var state = new ChemRecipeCreatorUiState(
            recipes,
            comp.DispenserInventory,
            comp.LoadedFilePath,
            comp.StatusMessage);
        _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }
}
