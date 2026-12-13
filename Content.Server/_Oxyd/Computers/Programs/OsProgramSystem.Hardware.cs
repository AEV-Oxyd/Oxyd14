using System.Linq;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Packets;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Access;
using Content.Shared.Containers.ItemSlots;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Hardware actions, network configuration, program inventory, and hardware diagnostics helpers
/// shared across all Operating System shells via <see cref="OsProgramSystem"/>.
/// </summary>
public sealed partial class OsProgramSystem
{
    public void HandleSharedHardwareAction(EntityUid compUid, EntityUid actor, string action, string argument, string sourceTitle = "NTOS")
    {
        switch (action)
        {
            case ComputerActions.EjectDisk:
                if (_computer.TryEjectInsertedDisk(compUid, actor, out var ejectMsg))
                    _computer.SendComputerToast(compUid, string.IsNullOrWhiteSpace(ejectMsg) ? "Ejected data disk." : ejectMsg, ComputerToastSeverity.Info, sourceTitle, actor);
                else if (!string.IsNullOrWhiteSpace(ejectMsg))
                    _computer.SendComputerToast(compUid, ejectMsg, ComputerToastSeverity.Warning, sourceTitle, actor);
                return;

            case ComputerActions.SelectAcc:
                var accOk = _computer.TrySelectOsAccFile(compUid, argument, out var accMsg);
                if (!string.IsNullOrWhiteSpace(accMsg))
                    _computer.SendComputerToast(compUid, accMsg, accOk ? ComputerToastSeverity.Success : ComputerToastSeverity.Warning, sourceTitle, actor);
                return;

            case ComputerActions.SwipeAuth:
                var swipeOk = _computer.TryAuthenticateOsSessionFromActor(compUid, actor, out var swipeMsg);
                if (!string.IsNullOrWhiteSpace(swipeMsg))
                    _computer.SendComputerToast(compUid, swipeMsg, swipeOk ? ComputerToastSeverity.Success : ComputerToastSeverity.Warning, sourceTitle, actor);
                return;

            case ComputerActions.LogoutAuth:
            {
                var logoutOk = _computer.TryLogoutOsSession(compUid, actor, out var logoutMsg);
                if (logoutOk && _computerQuery.TryComp(compUid, out var comp) && !string.IsNullOrWhiteSpace(comp.BootExecutableOverride))
                {
                    comp.BootExecutableOverride = null;
                    _computer.RebootComputer(compUid, comp);
                    return;
                }
                _computer.SendComputerToast(
                    compUid,
                    string.IsNullOrWhiteSpace(logoutMsg) ? "OS session logged out." : logoutMsg,
                    logoutOk ? ComputerToastSeverity.Info : ComputerToastSeverity.Warning,
                    sourceTitle,
                    actor);
                return;
            }

            case ComputerActions.SetDownloadAccess:
            {
                if (!_computer.HasAnyAccessTag(
                        compUid,
                        actor,
                        new[] { SystemAdminAccess },
                        out _,
                        includeSystemAdmin: true))
                {
                    _computer.SendComputerToast(compUid, "Permission denied (SystemAdmin clearance required).", ComputerToastSeverity.Error, sourceTitle, actor);
                    return;
                }

                var safeArg = ComputerRateLimitSystem.Clamp(argument, 512);
                var parts = safeArg.Split('|', 2);
                if (parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[0]))
                {
                    var rulePath = ComputerRateLimitSystem.Clamp(parts[0].Trim(), 192);
                    var tags = parts[1]
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Take(32)
                        .Select(t => new ProtoId<AccessLevelPrototype>(ComputerRateLimitSystem.Clamp(t, 64)))
                        .ToList();
                    var ok = _dataServer.SetDownloadAccessRule(compUid, rulePath, tags);
                    _computer.SendComputerToast(
                        compUid,
                        ok ? $"Updated download access for {rulePath}." : "Unable to update download access rule.",
                        ok ? ComputerToastSeverity.Success : ComputerToastSeverity.Warning,
                        sourceTitle,
                        actor);
                }
                return;
            }

            case ComputerActions.ClearDownloadAccess:
            {
                if (!_computer.HasAnyAccessTag(
                        compUid,
                        actor,
                        new[] { SystemAdminAccess },
                        out _,
                        includeSystemAdmin: true))
                {
                    _computer.SendComputerToast(compUid, "Permission denied (SystemAdmin clearance required).", ComputerToastSeverity.Error, sourceTitle, actor);
                    return;
                }

                var clearPath = ComputerRateLimitSystem.Clamp((argument ?? string.Empty).Trim(), 192);
                var ok = _dataServer.ClearDownloadAccessRule(compUid, clearPath);
                _computer.SendComputerToast(
                    compUid,
                    ok ? $"Cleared download access restriction for {clearPath}." : "Unable to clear download access rule.",
                    ok ? ComputerToastSeverity.Success : ComputerToastSeverity.Warning,
                    sourceTitle,
                    actor);
                return;
            }

            default:
                var safeAction = ComputerRateLimitSystem.Clamp(action, 64);
                var safeDefaultArg = ComputerRateLimitSystem.Clamp(argument, 256);
                var pkt = new ComputerPacket(safeAction);
                pkt.Set("Argument", safeDefaultArg);
                _computer.SendPacketToHost(compUid, ComputerDevicePorts.MachineCommandReceiver, pkt, actor);
                return;
        }
    }

    public void DisconnectNetwork(EntityUid progUid, EntityUid actor)
    {
        if (!_rateLimit.TryConsume(actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_computer.CanExecuteProgramAction(progUid, actor, out var blockReason))
        {
            _computer.SendProgramActionToast(progUid, blockReason, actor);
            return;
        }

        if (!_programQuery.TryComp(progUid, out var prog) ||
            prog.Computer is not { } compUid ||
            !_computerQuery.TryComp(compUid, out var comp))
        {
            return;
        }

        if (!_computer.IsJailbrokenOs(compUid, comp) &&
            !_computer.HasAnyAccessTag(
                compUid,
                actor,
                new[] { SystemAdminAccess },
                out _,
                comp: comp,
                includeSystemAdmin: true))
        {
            _computer.SendProgramActionToast(progUid, "Permission denied (SystemAdmin clearance required).", actor, ComputerToastSeverity.Error);
            return;
        }

        comp.NetworkDisconnected = true;
        Dirty(compUid, comp);

        _computer.SendProgramActionToast(progUid, "Disconnected from network.", actor);
        _router.RefreshAllRouterProgramUis();
        RequestShellUiRefresh(progUid);
    }

    public void ApplyNetworkConfig(EntityUid progUid, EntityUid actor, string ssid, string password)
    {
        if (!_rateLimit.TryConsume(actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_computer.CanExecuteProgramAction(progUid, actor, out var blockReason))
        {
            _computer.SendProgramActionToast(progUid, blockReason, actor);
            return;
        }

        if (!_programQuery.TryComp(progUid, out var prog) ||
            prog.Computer is not { } compUid ||
            !_computerQuery.TryComp(compUid, out var comp))
        {
            return;
        }

        comp.NetworkSsid = ComputerRateLimitSystem.Clamp((ssid ?? string.Empty).Trim(), 48);
        comp.NetworkPassword = ComputerRateLimitSystem.Clamp((password ?? string.Empty).Trim(), 64);
        comp.NetworkDisconnected = false;
        Dirty(compUid, comp);

        var connected = _router.IsNetworkConnected(compUid);
        var label = _router.GetConnectedNetworkLabel(compUid);
        var msg = string.IsNullOrEmpty(comp.NetworkSsid)
            ? (connected ? $"Network set to Auto (Connected: {label})." : "Network set to Auto (Offline).")
            : (connected ? $"Connected to network '{comp.NetworkSsid}'." : $"Configured SSID '{comp.NetworkSsid}' (Offline / Check password).");

        _computer.SendProgramActionToast(progUid, msg, actor);
        _router.RefreshAllRouterProgramUis();
        RequestShellUiRefresh(progUid);
    }

    public (List<OsProgramEntryDto> installed, List<OsProgramEntryDto> running) BuildProgramLists(EntityUid compUid, OxydComputerComponent comp)
    {
        var installed = new List<OsProgramEntryDto>();
        var running = new List<OsProgramEntryDto>();
        var runningByPath = new Dictionary<string, EntityUid>(StringComparer.OrdinalIgnoreCase);

        foreach (var rUid in comp.RunningPrograms)
        {
            if (!Exists(rUid) || !_programQuery.TryComp(rUid, out var rProg))
                continue;

            running.Add(new OsProgramEntryDto(
                GetNetEntity(rUid),
                rProg.ExecutablePath,
                rProg.Title,
                rProg.Prototype ?? string.Empty,
                rProg.Icon,
                ComputerMetricsHelper.GetProgramRamUsageMb(rProg),
                ComputerMetricsHelper.GetProgramCpuUsagePercent(rProg),
                true,
                rProg.IsBootProgram));

            if (!string.IsNullOrEmpty(rProg.ExecutablePath))
                runningByPath[rProg.ExecutablePath] = rUid;
        }

        if (_fileSystem.TryFindFileSystem(compUid, out _, out var fs))
        {
            foreach (var (path, file) in fs.Files)
            {
                if (file is not ProgramVirtualFile pvf || !SharedFileSystemSystem.IsAppExecutable(pvf))
                    continue;

                runningByPath.TryGetValue(path, out var activeEnt);
                var isBoot = comp.BootProgram == activeEnt && activeEnt.IsValid();

                installed.Add(new OsProgramEntryDto(
                    activeEnt.IsValid() ? GetNetEntity(activeEnt) : null,
                    path,
                    string.IsNullOrEmpty(pvf.Title) ? pvf.Name : pvf.Title,
                    pvf.ProgramId,
                    null,
                    pvf.RamUsageMb,
                    pvf.CpuUsagePercent,
                    activeEnt.IsValid(),
                    isBoot));
            }
        }

        return (installed, running);
    }

    public OsHardwareSummaryDto BuildHardwareSummary(EntityUid compUid, OxydComputerComponent comp, ComputerStatsComponent stats)
    {
        var hostName = comp.HostMachine is { } hm && Exists(hm)
            ? MetaData(hm).EntityName
            : MetaData(compUid).EntityName;

        var networkLabel = _router.GetConnectedNetworkLabel(compUid);
        var installedComponents = BuildInstalledComponentsList(compUid, comp, stats, networkLabel);
        var accFiles = _computer.GetAccessibleAccFiles(compUid).Select(a => a.Key).ToList();

        var availableNetworks = _router.GetAvailableNetworksForComputer(compUid)
            .Select(n => new OsAvailableNetworkDto(n.NetworkId, n.RequiresPassword, n.IsConnected))
            .ToList();

        return new OsHardwareSummaryDto(
            stats.CpuFrequencyMhz,
            stats.CurrentCpuLoadPercent,
            stats.MaxConcurrentPrograms,
            stats.UsedRamMb,
            stats.RamMb,
            stats.UsedStorageBytes,
            stats.StorageBytes,
            stats.NetworkBandwidthBps,
            stats.NetworkUploadBandwidthBps,
            stats.HasNetworkCard,
            stats.HasDataPort,
            stats.HasModuleSink(ComputerDevicePorts.SinkModuleDiskSlot) || comp.Template == ComputerTemplate.Pda,
            stats.HasModuleSink(ComputerDevicePorts.SinkModuleIdReader) || comp.Template == ComputerTemplate.Pda,
            comp.IsPowered,
            _computer.IsRemoteControlAllowed(compUid, comp),
            comp.AllowDeviceLink && !comp.DeviceLinkWireCut,
            _router.EnsureDeviceGuid(compUid),
            hostName,
            comp.IsBooted ? "SYSTEM ONLINE" : comp.BootError,
            networkLabel,
            installedComponents,
            stats.HasBattery,
            stats.BatteryCharge,
            stats.BatteryMaxCharge,
            !comp.OsSuppressInsertedIdCards && _computer.TryGetInsertedIdCard(compUid, out _),
            accFiles,
            comp.OsActiveAccFilePath,
            comp.NetworkSsid,
            !string.IsNullOrEmpty(comp.NetworkPassword),
            availableNetworks,
            comp.NetworkDisconnected);
    }

    private List<OsHardwareComponentDto> BuildInstalledComponentsList(
        EntityUid compUid,
        OxydComputerComponent comp,
        ComputerStatsComponent stats,
        string? networkLabel)
    {
        var list = new List<OsHardwareComponentDto>();
        var visited = new HashSet<EntityUid>();

        if (TryComp<ItemSlotsComponent>(compUid, out var itemSlots))
        {
            foreach (var (slotId, slot) in itemSlots.Slots)
            {
                if (slot.Item is not { Valid: true } partUid ||
                    !Exists(partUid) ||
                    TerminatingOrDeleted(partUid) ||
                    !visited.Add(partUid))
                {
                    continue;
                }

                var slotLabel = !string.IsNullOrWhiteSpace(slot.Name)
                    ? (Loc.TryGetString(slot.Name, out var locName) ? locName : slot.Name)
                    : slotId;

                list.Add(DescribeHardwareComponent(partUid, slotLabel, comp, networkLabel));
            }
        }

        foreach (var partUid in _computer.GetInstalledHardwareEntities(compUid))
        {
            if (visited.Add(partUid))
                list.Add(DescribeHardwareComponent(partUid, "Expansion", comp, networkLabel));
        }

        if (!stats.HasCpu)
            list.Add(new OsHardwareComponentDto("CPU", "CPU", "No CPU Detected", "No processor responded on socket (POST 0x05)", "NO DEVICE", false));

        if (!stats.HasRam || stats.RamMb <= 0)
            list.Add(new OsHardwareComponentDto("RAM", "RAM", "No Memory Detected", "No DIMM modules enumerated on memory bus (POST 0x03)", "NO DEVICE", false));

        if (!stats.HasHardDrive)
        {
            list.Add(new OsHardwareComponentDto(
                "Hard Drive",
                "HDD",
                comp.StorageWireCut ? "UEFI Storage Bus" : "No Storage Device",
                comp.StorageWireCut ? "UEFI Bus Missing — no storage controller response" : "No bootable storage devices connected on bus",
                comp.StorageWireCut ? "UEFI BUS MISSING" : "NO DEVICE",
                false));
        }

        if (comp.RequirePowerToBoot && !comp.IsPowered && (!stats.HasBattery || stats.BatteryCharge <= 0f))
            list.Add(new OsHardwareComponentDto("Power", "PWR", "ACPI Power Bus", "No mains power rail or charged backup cell detected", "NO POWER", false));

        if (TryComp<ComputerDataPortComponent>(compUid, out var dataPort))
        {
            list.Add(new OsHardwareComponentDto(
                "Motherboard",
                "PORT",
                $"Diagnostic Data Port ({dataPort.PortLabel})",
                dataPort.RequireMaintenancePanelOpen ? "Local JTAG interface (panel access required)" : "Local JTAG diagnostic interface",
                dataPort.Enabled ? "ACTIVE" : "DISABLED",
                dataPort.Enabled));
        }

        return list;
    }

    private OsHardwareComponentDto DescribeHardwareComponent(
        EntityUid partUid,
        string slotLabel,
        OxydComputerComponent comp,
        string? networkLabel)
    {
        var partName = MetaData(partUid).EntityName;

        if (TryComp<ComputerCpuComponent>(partUid, out var cpu))
        {
            return new OsHardwareComponentDto(
                slotLabel,
                "CPU",
                partName,
                $"{cpu.FrequencyMhz} MHz  •  {ComputerMetricsHelper.GetCpuCapacity(cpu):0} CPU capacity",
                "ONLINE",
                true);
        }

        if (TryComp<ComputerRamComponent>(partUid, out var ram))
        {
            return new OsHardwareComponentDto(
                slotLabel,
                "RAM",
                partName,
                $"{ComputerSizeFormat.FormatRamQb(ram.SizeMb)} system memory",
                "ONLINE",
                true);
        }

        if (TryComp<ComputerHardDriveComponent>(partUid, out var hdd))
        {
            var details = comp.StorageWireCut
                ? "UEFI storage bus unreachable — no device response"
                : TryComp<FileSystemComponent>(partUid, out var fs)
                    ? $"{ComputerSizeFormat.FormatStorageQb(fs.UsedStorageBytes)} / {ComputerSizeFormat.FormatStorageQb(fs.MaxStorageBytes)} used ({fs.Files.Count} files)"
                    : $"{ComputerSizeFormat.FormatStorageQb(hdd.CapacityBytes)} capacity";
            return new OsHardwareComponentDto(
                slotLabel,
                "HDD",
                partName,
                details,
                comp.StorageWireCut ? "UEFI BUS MISSING" : "ONLINE",
                !comp.StorageWireCut);
        }

        if (TryComp<ComputerNetworkCardComponent>(partUid, out var nic))
        {
            var mode = nic.SupportsWired && nic.SupportsWireless
                ? "Wired / Wireless"
                : nic.SupportsWireless ? "Wireless" : "Wired";
            var netSuffix = !string.IsNullOrWhiteSpace(networkLabel) ? $"  •  {networkLabel}" : string.Empty;
            var details = comp.NetworkWireCut
                ? "UEFI network bus unreachable — no transceiver response"
                : $"Down {ComputerSizeFormat.FormatRateQb(nic.BandwidthBps)}  •  Up {ComputerSizeFormat.FormatRateQb(nic.MaxUploadBps)}  •  {mode}{netSuffix}";
            var status = comp.NetworkWireCut ? "UEFI BUS MISSING" : !string.IsNullOrWhiteSpace(networkLabel) ? "LINK UP" : "NO LINK";
            return new OsHardwareComponentDto(
                slotLabel,
                "NIC",
                partName,
                details,
                status,
                !comp.NetworkWireCut);
        }

        if (TryComp<ComputerBatteryModuleComponent>(partUid, out var bat))
        {
            var pct = bat.MaxCharge > 0f ? Math.Clamp(bat.CurrentCharge / bat.MaxCharge * 100f, 0f, 100f) : 0f;
            return new OsHardwareComponentDto(
                slotLabel,
                "BAT",
                partName,
                $"{bat.CurrentCharge:0}/{bat.MaxCharge:0} charge ({pct:0}%)",
                bat.CurrentCharge > 0f ? "ONLINE" : "DEPLETED",
                bat.CurrentCharge > 0f);
        }

        if (TryComp<ComputerIdCardSlotModuleComponent>(partUid, out var reader))
        {
            string details;
            string status;
            if (reader.Mode == ComputerCardReaderMode.Slot)
            {
                if (TryComp<ItemSlotsComponent>(partUid, out var readerSlots) &&
                    _itemSlots.TryGetSlot((partUid, readerSlots), reader.CardSlotId, out var cardSlot) &&
                    cardSlot.Item is { Valid: true } cardUid &&
                    Exists(cardUid))
                {
                    details = $"Retaining ID Slot  •  Inserted: {MetaData(cardUid).EntityName}";
                    status = "MEDIA PRESENT";
                }
                else
                {
                    details = "Retaining ID Slot  •  No media detected";
                    status = "NO MEDIA";
                }
            }
            else
            {
                details = "ID Scanner";
                status = "READY";
            }

            return new OsHardwareComponentDto(slotLabel, "ID", partName, details, status, true);
        }

        if (HasComp<ComputerDiskSlotModuleComponent>(partUid))
            return new OsHardwareComponentDto(slotLabel, "DISK", partName, "Removable data disk drive bay", "READY", true);

        if (HasComp<ComputerPrinterModuleComponent>(partUid))
            return new OsHardwareComponentDto(slotLabel, "PRN", partName, "Thermal paper printer module", "READY", true);

        if (HasComp<ComputerGpsModuleComponent>(partUid))
            return new OsHardwareComponentDto(slotLabel, "GPS", partName, "Station GPS telemetry transceiver module", "ONLINE", true);

        if (HasComp<ComputerHealthScannerModuleComponent>(partUid))
            return new OsHardwareComponentDto(slotLabel, "MED", partName, "Biometric health scanner sensor array", "ONLINE", true);

        if (HasComp<ComputerSensorModuleComponent>(partUid))
            return new OsHardwareComponentDto(slotLabel, "SENS", partName, "Hardware telemetry & sensor interface", "ONLINE", true);

        return new OsHardwareComponentDto(slotLabel, "HW", partName, "Installed hardware module", "ONLINE", true);
    }
}
