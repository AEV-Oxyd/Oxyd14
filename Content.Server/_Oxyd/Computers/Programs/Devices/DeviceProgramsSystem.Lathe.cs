using System.Globalization;
using System.Linq;
using Content.Server.Power.EntitySystems;
using Content.Server.Research.Systems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Packets;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Lathe;
using Content.Shared.Research.Components;
using Content.Shared.Research.Prototypes;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers.Programs;

public sealed partial class DeviceProgramsSystem
{
    [SubscribeLocalEvent]
    private void OnLatheStartup(Entity<LatheControlProgramComponent> ent, ref ProgramStartupEvent args)
    {
        SyncNetworkResearchBlueprints(ent.Owner, args.ComputerUid, ent.Comp);
        SendLatheDeviceLink(args.ComputerUid, ent.Comp, "status", string.Empty, null);
        UpdateLatheUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnLatheActivated(Entity<LatheControlProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        SyncNetworkResearchBlueprints(ent.Owner, args.ComputerUid, ent.Comp);
        SendLatheDeviceLink(args.ComputerUid, ent.Comp, "status", string.Empty, null);
        UpdateLatheUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnLatheHardwareChanged(Entity<LatheControlProgramComponent> ent, ref ComputerHardwareChangedEvent args)
    {
        SyncNetworkResearchBlueprints(ent.Owner, args.ComputerUid, ent.Comp);
        UpdateLatheUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnLatheTerminated(Entity<LatheControlProgramComponent> ent, ref ProgramTerminatedEvent args)
    {
        _router.UnsubscribeFromService(args.ComputerUid, ent.Owner, NetworkConnectionType.ResearchSubscription, "Lathe control program terminated.");
    }

    [SubscribeLocalEvent]
    private void OnLatheServiceSubscriptionChanged(
        Entity<LatheControlProgramComponent> ent,
        ref Content.Server._Oxyd.Computers.Network.NetworkServiceSubscriptionChangedEvent args)
    {
        if (args.ServiceType != NetworkConnectionType.ResearchSubscription)
            return;

        if (args.ServerUid == null)
        {
            ent.Comp.ConnectedResearchServerName = string.Empty;
            if (_ui.HasUi(ent.Owner, ProgramUiKey.Key) && _ui.IsUiOpen(ent.Owner, ProgramUiKey.Key))
                UpdateLatheUi(ent.Owner, args.ComputerUid, ent.Comp);
            return;
        }

        var synced = SyncNetworkResearchBlueprints(ent.Owner, args.ComputerUid, ent.Comp);
        if (synced || (_ui.HasUi(ent.Owner, ProgramUiKey.Key) && _ui.IsUiOpen(ent.Owner, ProgramUiKey.Key)))
            UpdateLatheUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnLatheResearchServerUpdated(ref ResearchServerUpdatedEvent ev)
    {
        _router.ForEachServiceSubscriber(
            ev.Server,
            NetworkConnectionType.ResearchSubscription,
            (progUid, compUid) =>
            {
                if (!TryComp<LatheControlProgramComponent>(progUid, out var comp))
                    return;

                var synced = SyncNetworkResearchBlueprints(progUid, compUid, comp);
                if (synced || (_ui.HasUi(progUid, ProgramUiKey.Key) && _ui.IsUiOpen(progUid, ProgramUiKey.Key)))
                    UpdateLatheUi(progUid, compUid, comp);
            },
            requireOpenUi: false);
    }

    private void OnLatheBuiOpened(Entity<LatheControlProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        ent.Comp.ManuallyDisconnected = false;

        var needsResearchLink = _computerQuery.TryComp(compUid, out var cComp) &&
                                cComp.HostMachine is { } hostUid &&
                                TryComp<LatheComponent>(hostUid, out var lathe) &&
                                lathe.DynamicPacks.Count > 0;
        var hadSubscription = _router.HasBoundServiceSubscription(compUid, ent.Owner, NetworkConnectionType.ResearchSubscription);

        SyncNetworkResearchBlueprints(ent.Owner, compUid, ent.Comp);

        if (needsResearchLink && !hadSubscription &&
            !_router.HasBoundServiceSubscription(compUid, ent.Owner, NetworkConnectionType.ResearchSubscription))
        {
            _computer.SendProgramActionToast(
                ent.Owner,
                "Unable to connect to an R&D Server for blueprint updates.",
                args.Actor,
                ComputerToastSeverity.Warning);
        }

        SendLatheDeviceLink(compUid, ent.Comp, "status", string.Empty, args.Actor);
        UpdateLatheUi(ent.Owner, compUid, ent.Comp);
    }

    private bool TryGetInsertedDisk(
        EntityUid compUid,
        LatheControlProgramComponent comp,
        out EntityUid diskUid,
        out FileSystemComponent? diskFs,
        out string? diskName)
    {
        diskUid = EntityUid.Invalid;
        diskFs = null;
        diskName = null;

        if (_computerQuery.TryComp(compUid, out var cComp) &&
            cComp.HostMachine is { } hostUid &&
            TryComp<LatheComponent>(hostUid, out var lathe))
        {
            if (lathe.diskSlot?.Item is { } hostDisk &&
                !TerminatingOrDeleted(hostDisk) &&
                TryComp<FileSystemComponent>(hostDisk, out diskFs))
            {
                diskUid = hostDisk;
                diskName = MetaData(hostDisk).EntityName;
                return true;
            }

            return false;
        }

        if (comp.InsertedDiskUid is { } linkedDisk &&
            Exists(linkedDisk) &&
            !TerminatingOrDeleted(linkedDisk) &&
            TryComp<FileSystemComponent>(linkedDisk, out diskFs))
        {
            diskUid = linkedDisk;
            diskName = comp.InsertedDiskName ?? MetaData(linkedDisk).EntityName;
            return true;
        }

        return false;
    }

    [SubscribeLocalEvent]
    private void OnLatheProgFileSystemChanged(Entity<LatheControlProgramComponent> ent, ref FileSystemChangedEvent args)
    {
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
            UpdateLatheUi(ent.Owner, compUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnLatheDeviceLink(Entity<LatheControlProgramComponent> ent, ref ProgramDeviceLinkReceivedEvent args)
    {
        if (!AutolatheStatusPacket.TryMatch(args.Packet, out var pkt))
            return;

        ent.Comp.HasTelemetry = true;
        ent.Comp.LatheStatus = pkt.GetString("Status", "Standby") ?? "Standby";
        ent.Comp.CurrentPrinting = pkt.GetString("Recipe", string.Empty) ?? string.Empty;
        ent.Comp.SelectedRecipeId = pkt.GetString("SelectedRecipeId", string.Empty) ?? string.Empty;
        ent.Comp.SelectedRecipeFilePath = pkt.GetString("SelectedRecipeFilePath", string.Empty) ?? string.Empty;
        ent.Comp.SelectedRecipeFromDisk = pkt.GetString("SelectedRecipeFromDisk", "False") == "True";

        var startTicksRaw = pkt.GetString("ProdStartTicks", "0");
        var lenTicksRaw = pkt.GetString("ProdLengthTicks", "0");
        ent.Comp.ProductionStartTime = long.TryParse(startTicksRaw, out var sTicks) && sTicks > 0
            ? TimeSpan.FromTicks(sTicks)
            : null;
        ent.Comp.ProductionLength = long.TryParse(lenTicksRaw, out var lTicks) && lTicks > 0
            ? TimeSpan.FromTicks(lTicks)
            : null;

        var multRaw = pkt.GetString("MaterialMultiplier", "1");
        ent.Comp.MaterialUseMultiplier = float.TryParse(multRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedMult) && parsedMult > 0f
            ? parsedMult
            : 1f;

        var matRaw = pkt.GetString("MaterialsRaw", string.Empty);
        ent.Comp.Materials.Clear();
        if (!string.IsNullOrEmpty(matRaw))
        {
            foreach (var entry in matRaw.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = entry.Split('=', 2);
                if (kv.Length == 2 && int.TryParse(kv[1], out var amt))
                    ent.Comp.Materials[kv[0]] = amt;
            }
        }

        var queueRaw = pkt.GetString("QueueRaw", string.Empty);
        ent.Comp.QueueRecipes = string.IsNullOrEmpty(queueRaw)
            ? new List<string>()
            : queueRaw.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();

        ent.Comp.QueueEntries.Clear();
        var queueBatchesRaw = pkt.GetString("QueueBatchesRaw", string.Empty);
        if (!string.IsNullOrEmpty(queueBatchesRaw))
        {
            foreach (var entry in queueBatchesRaw.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = entry.Split('=', 2);
                if (kv.Length == 2 && int.TryParse(kv[1], out var count) && count > 0)
                    ent.Comp.QueueEntries.Add(new LatheQueueEntryDto(kv[0], count));
            }
        }
        else
        {
            foreach (var rId in ent.Comp.QueueRecipes)
                ent.Comp.QueueEntries.Add(new LatheQueueEntryDto(rId, 1));
        }

        var recRaw = pkt.GetString("HostRecipesRaw", string.Empty);
        ent.Comp.HostRecipes = string.IsNullOrEmpty(recRaw)
            ? new List<string>()
            : recRaw.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();

        var diskName = pkt.GetString("DiskName", string.Empty);
        ent.Comp.InsertedDiskName = string.IsNullOrEmpty(diskName) ? null : diskName;
        ent.Comp.InsertedDiskUid = pkt.ProtectedReferences.TryGetValue("DiskUid", out var pktDiskUid) && Exists(pktDiskUid)
            ? pktDiskUid
            : null;
        ent.Comp.StatusMessage = pkt.GetString("StatusMessage", string.Empty) ?? string.Empty;
        Dirty(ent);

        UpdateLatheUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    private void OnLatheUiAction(Entity<LatheControlProgramComponent> ent, ref LatheControlActionMessage args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out var blockReason))
        {
            ent.Comp.StatusMessage = blockReason;
            Dirty(ent);
            _computer.SendProgramActionToast(ent.Owner, blockReason, args.Actor);
            UpdateLatheUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        switch (args.Action)
        {
            case LatheControlAction.Refresh:
                SyncNetworkResearchBlueprints(ent.Owner, compUid, ent.Comp);
                SendLatheDeviceLink(compUid, ent.Comp, "status", string.Empty, args.Actor);
                break;

            case LatheControlAction.CancelAll:
                SendLatheDeviceLink(compUid, ent.Comp, "cancel", string.Empty, args.Actor);
                break;

            case LatheControlAction.EjectMaterial:
                var ejectPkt = new ComputerPacket("eject_material");
                ejectPkt.Set("Material", args.RecipeId);
                ejectPkt.Set("Count", Math.Clamp(args.Amount, 1, 99));
                _computer.TryInvokeDeviceLinkPort(compUid, "AutolatheCommandSink", isHostPort: true, "eject_material", args.RecipeId, out _, args.Actor, ejectPkt);
                break;

            case LatheControlAction.EjectDisk:
                var ejectDiskPkt = new ComputerPacket(ComputerActions.EjectDisk);
                ejectDiskPkt.SetReference("Actor", args.Actor);
                _computer.TryInvokeDeviceLinkPort(compUid, "AutolatheCommandSink", isHostPort: true, ComputerActions.EjectDisk, string.Empty, out _, args.Actor, ejectDiskPkt);
                break;

            case LatheControlAction.SyncResearch:
                ent.Comp.ManuallyDisconnected = false;
                SyncNetworkResearchBlueprints(ent.Owner, compUid, ent.Comp, explicitSync: true);
                _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor);
                break;

            case LatheControlAction.SelectServer:
                var targetGuid = (args.RecipeId ?? string.Empty).Trim().ToUpperInvariant();
                if (string.IsNullOrEmpty(targetGuid))
                    break;

                ent.Comp.ManuallyDisconnected = false;
                ent.Comp.SelectedServerGuid = targetGuid;
                SyncNetworkResearchBlueprints(ent.Owner, compUid, ent.Comp, explicitSync: true);
                _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor);
                break;

            case LatheControlAction.DisconnectServer:
                var onlineServers = DiscoverLatheResearchServers(compUid).FindAll(s => s.Online);
                if (onlineServers.Count == 1)
                {
                    var onlySrv = onlineServers[0];
                    ent.Comp.ManuallyDisconnected = false;
                    ent.Comp.SelectedServerGuid = onlySrv.Guid;
                    SyncNetworkResearchBlueprints(ent.Owner, compUid, ent.Comp);
                    ent.Comp.StatusMessage = $"Reconnected to {onlySrv.Server.ServerName} — only 1 R&D Server available on the network.";
                }
                else
                {
                    ent.Comp.ManuallyDisconnected = true;
                    ent.Comp.ConnectedResearchServerName = string.Empty;
                    _router.UnsubscribeFromService(compUid, ent.Owner, NetworkConnectionType.ResearchSubscription, "Disconnected from R&D Server.");
                    ent.Comp.StatusMessage = "Disconnected from R&D Server.";
                }

                _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor);
                break;

            case LatheControlAction.DecryptBlueprint:
                ent.Comp.StatusMessage = "Encrypted recipe files are copy-protected to their physical disk and cannot be decrypted. Print directly from the inserted disk.";
                _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor);
                break;

            case LatheControlAction.ImportDiskBlueprints:
                var importPkt = new ComputerPacket("sync_disk_to_host");
                if (!string.IsNullOrWhiteSpace(args.FilePath))
                    importPkt.Set("FilePath", args.FilePath);
                _computer.TryInvokeDeviceLinkPort(compUid, "AutolatheBlueprintSink", isHostPort: true, "import_disk", args.FilePath, out _, args.Actor, importPkt);
                break;

            case LatheControlAction.SelectRecipe:
                var selectPkt = new ComputerPacket("set_recipe");
                var selectedId = (args.RecipeId ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(selectedId))
                {
                    EntityUid? selDriveUid = null;
                    RecipeBlueprintFile? selBp = null;
                    var selPath = args.FilePath;
                    var selFromDisk = false;

                    if (args.FromDisk)
                    {
                        if (TryGetInsertedDisk(compUid, ent.Comp, out var diskUid, out var diskFs, out _) && diskFs != null)
                        {
                            if (!string.IsNullOrEmpty(selPath))
                                _fileSystem.TryGetFile(diskUid, selPath, out selBp, diskFs);

                            if (selBp == null)
                            {
                                foreach (var (fPath, f) in diskFs.Files)
                                {
                                    if (f is RecipeBlueprintFile candidate &&
                                        candidate.GetAllRecipes().Any(r => r.Id == selectedId))
                                    {
                                        selBp = candidate;
                                        selPath = fPath;
                                        break;
                                    }
                                }
                            }

                            if (selBp != null)
                            {
                                selDriveUid = diskUid;
                                selFromDisk = true;
                            }
                        }
                    }
                    else if (_fileSystem.TryFindFileSystem(compUid, out var hddUid, out var hddFs))
                    {
                        if (!string.IsNullOrEmpty(selPath))
                            _fileSystem.TryGetFile(hddUid.Value, selPath, out selBp, hddFs);

                        if (selBp == null)
                        {
                            foreach (var (fPath, f) in hddFs.Files)
                            {
                                if (f is RecipeBlueprintFile candidate &&
                                    !candidate.IsEncrypted &&
                                    candidate.GetAllRecipes().Any(r => r.Id == selectedId))
                                {
                                    selBp = candidate;
                                    selPath = fPath;
                                    break;
                                }
                            }
                        }

                        if (selBp != null && !selBp.IsEncrypted)
                            selDriveUid = hddUid.Value;
                    }

                    if (selBp == null || selDriveUid == null)
                        break;

                    selectPkt.Set("Recipe", selectedId);
                    selectPkt.Set("FilePath", selPath);
                    selectPkt.Set("FromDisk", selFromDisk.ToString());
                    selectPkt.SetReference("DriveUid", selDriveUid.Value);
                }
                else
                {
                    selectPkt.Set("Recipe", string.Empty);
                }

                if (!_computer.TryInvokeDeviceLinkPort(compUid, "AutolatheSetRecipeSink", isHostPort: true, "set_recipe", selectedId, out _, args.Actor, selectPkt))
                    _computer.TryInvokeDeviceLinkPort(compUid, "AutolatheCommandSink", isHostPort: true, "set_recipe", selectedId, out _, args.Actor, selectPkt);
                break;

            case LatheControlAction.PrintRecipe:
                var amount = Math.Clamp(args.Amount, 1, 99);
                var requestedRecipeId = args.RecipeId;
                var pointCost = _proto.TryIndex<LatheRecipePrototype>(requestedRecipeId, out var reqProto) && reqProto.pointUsage > 0
                    ? reqProto.pointUsage
                    : 1;
                var requiredUsesLong = (long) pointCost * amount;
                var requiredUses = requiredUsesLong > int.MaxValue ? int.MaxValue : (int) requiredUsesLong;

                var pkt = new ComputerPacket("lathe_print");
                pkt.Set("Recipe", requestedRecipeId);
                pkt.Set("Amount", amount);

                EntityUid? targetDriveUid = null;
                RecipeBlueprintFile? bpFile = null;
                var resolvedPath = args.FilePath;
                var printingFromDisk = false;

                if (args.FromDisk)
                {
                    if (!TryGetInsertedDisk(compUid, ent.Comp, out var diskUid, out var diskFs, out _) || diskFs == null)
                    {
                        ent.Comp.StatusMessage = "Cannot print: recipe disk is no longer inserted.";
                        break;
                    }

                    if (!string.IsNullOrEmpty(resolvedPath))
                        _fileSystem.TryGetFile(diskUid, resolvedPath, out bpFile, diskFs);

                    if (bpFile == null)
                    {
                        foreach (var (fPath, f) in diskFs.Files)
                        {
                            if (f is RecipeBlueprintFile candidate &&
                                candidate.GetAllRecipes().Any(r => r.Id == requestedRecipeId))
                            {
                                bpFile = candidate;
                                resolvedPath = fPath;
                                break;
                            }
                        }
                    }

                    targetDriveUid = diskUid;
                    printingFromDisk = true;
                }
                else
                {
                    // Search embedded HDD memory first, then fall back to inserted disk if present.
                    if (_fileSystem.TryFindFileSystem(compUid, out var bpDrive, out var bpFs))
                    {
                        if (!string.IsNullOrEmpty(resolvedPath))
                            _fileSystem.TryGetFile(bpDrive.Value, resolvedPath, out bpFile, bpFs);

                        if (bpFile == null)
                        {
                            foreach (var (fPath, f) in bpFs.Files)
                            {
                                if (f is RecipeBlueprintFile candidate &&
                                    !candidate.IsEncrypted &&
                                    candidate.GetAllRecipes().Any(r => r.Id == requestedRecipeId))
                                {
                                    bpFile = candidate;
                                    resolvedPath = fPath;
                                    break;
                                }
                            }
                        }

                        if (bpFile != null)
                            targetDriveUid = bpDrive.Value;
                    }

                    if (bpFile == null &&
                        TryGetInsertedDisk(compUid, ent.Comp, out var fallbackDiskUid, out var fallbackDiskFs, out _) &&
                        fallbackDiskFs != null)
                    {
                        if (!string.IsNullOrEmpty(resolvedPath))
                            _fileSystem.TryGetFile(fallbackDiskUid, resolvedPath, out bpFile, fallbackDiskFs);

                        if (bpFile == null)
                        {
                            foreach (var (fPath, f) in fallbackDiskFs.Files)
                            {
                                if (f is RecipeBlueprintFile candidate &&
                                    candidate.GetAllRecipes().Any(r => r.Id == requestedRecipeId))
                                {
                                    bpFile = candidate;
                                    resolvedPath = fPath;
                                    break;
                                }
                            }
                        }

                        if (bpFile != null)
                        {
                            targetDriveUid = fallbackDiskUid;
                            printingFromDisk = true;
                        }
                    }
                }

                if (bpFile == null || targetDriveUid == null)
                {
                    ent.Comp.StatusMessage = $"Blueprint for '{requestedRecipeId}' not found in lathe memory or inserted disk.";
                    break;
                }

                if (bpFile.IsEncrypted && !printingFromDisk)
                {
                    ent.Comp.StatusMessage = $"Encrypted recipe file '{resolvedPath}' can only be printed directly from a recipe disk.";
                    break;
                }

                var requiresUses = bpFile.IsEncrypted || bpFile.DrmLocked || bpFile.RemainingUses != null || pointCost > 1;
                if (requiresUses && (bpFile.RemainingUses == null || bpFile.RemainingUses.Value < requiredUses))
                {
                    ent.Comp.StatusMessage = $"Insufficient uses on '{bpFile.Name}.{bpFile.Extension}' (needs {requiredUses} LP, {bpFile.RemainingUses ?? 0} remaining).";
                    break;
                }

                pkt.SetReference("DriveUid", targetDriveUid.Value);
                pkt.Set("FilePath", resolvedPath);
                if (!_computer.TryInvokeDeviceLinkPort(compUid, "AutolatheBlueprintSink", isHostPort: true, "blueprint_print", requestedRecipeId, out var printErr, args.Actor, pkt))
                {
                    ent.Comp.StatusMessage = $"DeviceLink error: {printErr}";
                    _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor);
                }
                break;
        }

        UpdateLatheUi(ent.Owner, compUid, ent.Comp);
    }

    private void SendLatheDeviceLink(EntityUid compUid, LatheControlProgramComponent comp, string cmd, string arg, EntityUid? actor)
    {
        var pkt = new ComputerPacket(cmd);
        pkt.Set("Argument", arg);
        var sent = _computer.TryInvokeDeviceLinkPort(compUid, "AutolatheCommandSink", isHostPort: true, cmd, arg, out var err, actor, pkt);
        if (!sent)
            sent = _computer.TryInvokeDeviceLinkPort(compUid, "MachineCommandReceiver", isHostPort: true, cmd, arg, out err, actor, pkt);

        if (!sent)
            comp.StatusMessage = $"DeviceLink error: {err}";
    }

    private void AddBlueprintsFromFileSystem(
        FileSystemComponent fs,
        bool fromDisk,
        List<LatheBlueprintEntryDto> targetList,
        HashSet<(bool FromDisk, string RecipeId, string FilePath)> seen)
    {
        foreach (var (path, file) in fs.Files)
        {
            if (file is not RecipeBlueprintFile bp)
                continue;

            // Encrypted recipe blueprints only exist as a concept on physical recipe disks.
            if (!fromDisk && bp.IsEncrypted)
                continue;

            var fileSize = bp.CalculateSize(_proto);
            foreach (var recId in bp.GetAllRecipes())
            {
                if (!seen.Add((fromDisk, recId.Id, path)))
                    continue;

                var recName = recId.Id;
                var pointCost = 1;
                if (_proto.TryIndex<LatheRecipePrototype>(recId, out var rProto))
                {
                    if (!string.IsNullOrWhiteSpace(rProto.Name))
                        recName = Loc.GetString(rProto.Name);
                    else if (rProto.Result is { } res && _proto.TryIndex(res, out var entProto))
                        recName = entProto.Name;

                    if (rProto.pointUsage > 0)
                        pointCost = rProto.pointUsage;
                }

                targetList.Add(new LatheBlueprintEntryDto(
                    recId,
                    recName,
                    path,
                    bp.RemainingUses,
                    bp.DrmLocked,
                    bp.IsEncrypted,
                    fromDisk,
                    fileSize,
                    pointCost));
            }
        }
    }

    private void UpdateLatheUi(EntityUid progUid, EntityUid compUid, LatheControlProgramComponent comp)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        var dlEnabled = _computerQuery.TryComp(compUid, out var cComp) && cComp.AllowDeviceLink && !cComp.DeviceLinkWireCut;
        var recipes = new List<LatheBlueprintEntryDto>();
        var seen = new HashSet<(bool FromDisk, string RecipeId, string FilePath)>();

        // 1. Instantly load all designs from any inserted disk (encrypted or unencrypted).
        var hasDisk = TryGetInsertedDisk(compUid, comp, out _, out var diskFs, out var liveDiskName);
        if (hasDisk && diskFs != null)
            AddBlueprintsFromFileSystem(diskFs, fromDisk: true, recipes, seen);

        // 2. Load non-encrypted blueprints stored in the lathe computer's limited HDD memory.
        var hasHdd = _fileSystem.TryFindFileSystem(compUid, out _, out var hddFs);
        if (hasHdd && hddFs != null)
            AddBlueprintsFromFileSystem(hddFs, fromDisk: false, recipes, seen);

        // Show inserted disk designs first, then in-memory designs alphabetically.
        recipes.Sort((a, b) =>
        {
            var diskCmp = b.FromDisk.CompareTo(a.FromDisk);
            return diskCmp != 0
                ? diskCmp
                : string.Compare(a.RecipeName, b.RecipeName, StringComparison.OrdinalIgnoreCase);
        });

        var hasResearchSync = cComp?.HostMachine is { } hostUid &&
                              TryComp<LatheComponent>(hostUid, out var hostLathe) &&
                              hostLathe.DynamicPacks.Count > 0;

        var isNetConnected = hasResearchSync && _router.IsNetworkConnected(compUid);
        var availableServers = new List<ResearchServerSummaryDto>();
        var connectedGuid = string.Empty;
        if (hasResearchSync)
        {
            var discovered = DiscoverLatheResearchServers(compUid);
            foreach (var s in discovered)
            {
                availableServers.Add(new ResearchServerSummaryDto(
                    s.Guid,
                    s.Server.ServerName,
                    s.Server.Points,
                    s.Db.UnlockedTechnologies.Count,
                    s.Online));
            }

            if (!comp.ManuallyDisconnected && !string.IsNullOrEmpty(comp.ConnectedResearchServerName))
                connectedGuid = comp.SelectedServerGuid;
        }

        var state = new LatheControlUiState(
            comp.HasTelemetry,
            dlEnabled,
            comp.LatheStatus,
            comp.CurrentPrinting,
            new List<string>(comp.QueueRecipes),
            new Dictionary<string, int>(comp.Materials),
            recipes,
            hasDisk ? liveDiskName : null,
            comp.StatusMessage,
            comp.ProductionStartTime,
            comp.ProductionLength,
            comp.MaterialUseMultiplier,
            new List<LatheQueueEntryDto>(comp.QueueEntries),
            hddFs?.UsedStorageBytes ?? 0,
            hddFs?.MaxStorageBytes ?? 0,
            comp.SelectedRecipeId,
            comp.SelectedRecipeFilePath,
            comp.SelectedRecipeFromDisk,
            hasResearchSync,
            comp.ConnectedResearchServerName,
            isNetConnected,
            connectedGuid,
            availableServers);

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
            _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }

    private List<(EntityUid ServerUid, ResearchServerComponent Server, TechnologyDatabaseComponent Db, string Guid, bool Online)>
        DiscoverLatheResearchServers(EntityUid compUid)
    {
        var results = new List<(EntityUid, ResearchServerComponent, TechnologyDatabaseComponent, string, bool)>();
        if (!_router.IsNetworkConnected(compUid))
            return results;

        foreach (var (srvUid, srvComp) in _router.GetReachableDevicesWithComp<ResearchServerComponent>(compUid))
        {
            if (!TryComp<TechnologyDatabaseComponent>(srvUid, out var srvDb))
                continue;

            var srvCompUid = _router.UnwrapComputerEntity(srvUid);
            var guid = _router.EnsureDeviceGuid(srvCompUid);
            var powered = this.IsPowered(srvUid, EntityManager);
            var netOk = !HasComp<EmbeddedComputerHostComponent>(srvUid) ||
                        (_router.IsRouterOperational(srvUid) && _router.IsNetworkConnected(srvUid));
            var online = powered && netOk;

            results.Add((srvUid, srvComp, srvDb, guid, online));
        }

        results.Sort((a, b) =>
        {
            var onlineCmp = b.Item5.CompareTo(a.Item5);
            return onlineCmp != 0
                ? onlineCmp
                : string.Compare(a.Item2.ServerName, b.Item2.ServerName, StringComparison.OrdinalIgnoreCase);
        });

        return results;
    }

    private bool SyncNetworkResearchBlueprints(
        EntityUid progUid,
        EntityUid compUid,
        LatheControlProgramComponent comp,
        bool explicitSync = false)
    {
        var prevServerName = comp.ConnectedResearchServerName;

        if (!_computerQuery.TryComp(compUid, out var cComp) ||
            cComp.HostMachine is not { } hostUid ||
            !TryComp<LatheComponent>(hostUid, out var lathe) ||
            lathe.DynamicPacks.Count == 0)
        {
            comp.ConnectedResearchServerName = string.Empty;
            _router.UnsubscribeFromService(compUid, progUid, NetworkConnectionType.ResearchSubscription, "Lathe has no dynamic research packs.");
            return !string.Equals(prevServerName, comp.ConnectedResearchServerName, StringComparison.Ordinal);
        }

        if (comp.ManuallyDisconnected)
        {
            comp.ConnectedResearchServerName = string.Empty;
            _router.UnsubscribeFromService(compUid, progUid, NetworkConnectionType.ResearchSubscription, "Disconnected from R&D Server.");
            return !string.Equals(prevServerName, comp.ConnectedResearchServerName, StringComparison.Ordinal);
        }

        if (!_router.IsNetworkConnected(compUid))
        {
            comp.ConnectedResearchServerName = string.Empty;
            _router.SubscribeToService(compUid, progUid, NetworkConnectionType.ResearchSubscription, "Lathe R&D Blueprint Subscription");
            if (explicitSync)
                comp.StatusMessage = "Network offline — connect to a station router to sync R&D blueprints.";
            return !string.Equals(prevServerName, comp.ConnectedResearchServerName, StringComparison.Ordinal);
        }

        EntityUid? bestSrvUid = null;
        ResearchServerComponent? bestSrvComp = null;
        TechnologyDatabaseComponent? bestSrvDb = null;
        string bestGuid = string.Empty;

        foreach (var (srvUid, srvComp) in _router.GetReachableDevicesWithComp<ResearchServerComponent>(compUid))
        {
            if (!TryComp<TechnologyDatabaseComponent>(srvUid, out var srvDb))
                continue;

            if (!this.IsPowered(srvUid, EntityManager))
                continue;

            if (HasComp<EmbeddedComputerHostComponent>(srvUid) &&
                (!_router.IsRouterOperational(srvUid) || !_router.IsNetworkConnected(srvUid)))
            {
                continue;
            }

            var srvCompUid = _router.UnwrapComputerEntity(srvUid);
            var guid = _router.EnsureDeviceGuid(srvCompUid);

            if (!string.IsNullOrWhiteSpace(comp.SelectedServerGuid) &&
                string.Equals(guid, comp.SelectedServerGuid, StringComparison.OrdinalIgnoreCase))
            {
                bestSrvUid = srvUid;
                bestSrvComp = srvComp;
                bestSrvDb = srvDb;
                bestGuid = guid;
                break;
            }

            if (bestSrvUid == null)
            {
                bestSrvUid = srvUid;
                bestSrvComp = srvComp;
                bestSrvDb = srvDb;
                bestGuid = guid;
            }
        }

        if (bestSrvUid == null || bestSrvComp == null || bestSrvDb == null)
        {
            comp.ConnectedResearchServerName = string.Empty;
            _router.SubscribeToService(compUid, progUid, NetworkConnectionType.ResearchSubscription, "Lathe R&D Blueprint Subscription");
            if (explicitSync)
                comp.StatusMessage = "No reachable R&D Server found on the network.";
            return !string.Equals(prevServerName, comp.ConnectedResearchServerName, StringComparison.Ordinal);
        }

        comp.SelectedServerGuid = bestGuid;
        comp.ConnectedResearchServerName = bestSrvComp.ServerName;
        _router.SubscribeToService(compUid, progUid, NetworkConnectionType.ResearchSubscription, "Lathe R&D Blueprint Subscription", preferredServerUid: bestSrvUid.Value);

        if (!_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs))
        {
            if (explicitSync)
                comp.StatusMessage = "No hard drive installed to store synced R&D blueprints.";
            return false;
        }

        var unlockedSet = new HashSet<ProtoId<LatheRecipePrototype>>(bestSrvDb.UnlockedRecipes);
        var updatedPacks = 0;

        foreach (var packId in lathe.DynamicPacks)
        {
            if (!_proto.TryIndex(packId, out var pack) || pack.Recipes.Count == 0)
                continue;

            var unlockedInPack = new List<ProtoId<LatheRecipePrototype>>();
            foreach (var recId in pack.Recipes)
            {
                if (unlockedSet.Contains(recId))
                    unlockedInPack.Add(recId);
            }

            if (unlockedInPack.Count == 0)
                continue;

            var fileName = OxydComputerSystem.SanitizeFileName(packId.Id, "pack", maxLength: 0);
            var fullPath = $"/blueprints/{fileName}.lathe";
            if (fs.Files.TryGetValue(fullPath, out var existing) &&
                existing is RecipeBlueprintFile existingBp &&
                existingBp.Recipes.Count == unlockedInPack.Count &&
                unlockedInPack.All(r => existingBp.Recipes.Contains(r)))
            {
                continue;
            }

            var bpFile = new RecipeBlueprintFile
            {
                Name = fileName,
                Extension = "lathe",
                Directory = "/blueprints/",
                Recipes = unlockedInPack,
                DrmLocked = false,
                RemainingUses = null,
                IsEncrypted = false,
                IsReadOnly = false
            };
            bpFile.Size = bpFile.CalculateSize(_proto);
            if (_fileSystem.TryWriteFile(driveUid.Value, bpFile, fs))
                updatedPacks++;
        }

        if (explicitSync)
        {
            comp.StatusMessage = updatedPacks > 0
                ? $"Synced {updatedPacks} blueprint pack(s) from {bestSrvComp.ServerName}."
                : $"Blueprints up to date with {bestSrvComp.ServerName}.";
        }

        return updatedPacks > 0 || !string.Equals(prevServerName, comp.ConnectedResearchServerName, StringComparison.Ordinal);
    }
}
