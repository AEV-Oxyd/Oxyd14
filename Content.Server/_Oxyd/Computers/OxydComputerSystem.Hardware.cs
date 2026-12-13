using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Disks;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared.Access.Components;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.DeviceNetwork.Components;
using Content.Shared.PDA;
using Robust.Shared.Containers;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers;

public sealed partial class OxydComputerSystem
{
    private void ClearHardwareParts(EntityUid compUid, OxydComputerComponent comp)
    {
        foreach (var item in GetInstalledHardwareEntities(compUid))
        {
            if (_container.TryGetContainingContainer(compUid, item, out var containing))
                _container.Remove(item, containing, force: true);
            QueueDel(item);
        }

        if (TryComp<ModularComputerComponent>(compUid, out var mod))
        {
            foreach (var item in mod.InstalledParts.ToList())
            {
                if (Exists(item))
                    QueueDel(item);
            }
            mod.InstalledParts.Clear();
            Dirty(compUid, mod);
        }
    }

    private void EnsureHardwareSlotsAndDefaults(EntityUid compUid, OxydComputerComponent comp)
    {
        var hwContainer = _container.EnsureContainer<Container>(compUid, ModularComputerComponent.ContainerHardware);
        if (GetInstalledHardwareEntities(compUid).Count > 0)
            return;

        if (comp.DefaultHardware.Count == 0)
            return;

        comp.InitializingHardware = true;
        try
        {
            var coords = Transform(compUid).Coordinates;
            foreach (var protoId in comp.DefaultHardware)
            {
                if (!_proto.HasIndex<EntityPrototype>(protoId))
                    continue;

                var partUid = Spawn(protoId, coords);
                if (!TryInsertHardwarePartIntoSlot(compUid, partUid))
                    _container.Insert(partUid, hwContainer);
            }
        }
        finally
        {
            comp.InitializingHardware = false;
        }
    }

    public bool TryInsertHardwarePartIntoSlot(EntityUid compUid, EntityUid partUid)
    {
        if (TryComp<ModularComputerComponent>(compUid, out var mod))
        {
            if (TryComp<ComputerCpuComponent>(partUid, out var cpu) && cpu.Size > mod.MaxCpuSize)
                return false;
            if (TryComp<ComputerRamComponent>(partUid, out var ram))
            {
                if (ram.Size > mod.MaxRamSize)
                    return false;
                if (mod.MaxRamSlots > 0 && GetInstalledHardwareEntities(compUid).Count(HasComp<ComputerRamComponent>) >= mod.MaxRamSlots)
                    return false;
            }
            if (TryComp<ComputerHardDriveComponent>(partUid, out var hdd))
            {
                if (hdd.Size > mod.MaxHardDriveSize)
                    return false;
                if (mod.MaxHardDriveSlots > 0 && GetInstalledHardwareEntities(compUid).Count(HasComp<ComputerHardDriveComponent>) >= mod.MaxHardDriveSlots)
                    return false;
            }
            if (TryComp<ComputerNetworkCardComponent>(partUid, out var nic) && nic.Size > mod.MaxNetworkCardSize)
                return false;
            if (TryComp<ComputerBatteryModuleComponent>(partUid, out var bat) && bat.Size > mod.MaxBatterySize)
                return false;
            if (HasComp<ComputerIdCardSlotModuleComponent>(partUid) &&
                mod.MaxIdModuleSlots > 0 &&
                GetInstalledHardwareEntities(compUid).Count(HasComp<ComputerIdCardSlotModuleComponent>) >= mod.MaxIdModuleSlots)
            {
                return false;
            }
        }

        if (!TryComp<ItemSlotsComponent>(compUid, out var itemSlots))
            return false;

        foreach (var slot in itemSlots.Slots.Values)
        {
            if (slot.Item != null)
                continue;

            if (_itemSlots.CanInsert(compUid, slot, partUid, null, swap: false))
                return _itemSlots.TryInsert(compUid, slot, partUid, null);
        }

        return false;
    }

    public List<EntityUid> GetInstalledHardwareEntities(EntityUid compUid)
    {
        var result = new List<EntityUid>();
        if (!TryComp<ContainerManagerComponent>(compUid, out var containerMgr))
            return result;

        foreach (var container in containerMgr.Containers.Values)
        {
            if (container.ID == OxydComputerComponent.ContainerPrograms)
                continue;

            foreach (var ent in container.ContainedEntities)
            {
                if (Exists(ent) && !TerminatingOrDeleted(ent))
                    result.Add(ent);
            }
        }

        return result;
    }

    public bool GetComputerOfHardware(EntityUid hardware, [NotNullWhen(true)] out Entity<OxydComputerComponent>? computer)
    {
        computer = null;
        if (_help.GetParentWithComp<OxydComputerComponent>(hardware, out var holder))
        {
            computer = holder;
            return true;
        }
        return false;
    }

    public void RecalculateHardwareStats(EntityUid compUid, OxydComputerComponent? comp = null)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return;

        var stats = EnsureComp<ComputerStatsComponent>(compUid);
        var parts = GetInstalledHardwareEntities(compUid);

        stats.HasCpu = false;
        stats.CpuFrequencyMhz = 0;
        stats.MaxConcurrentPrograms = 0;
        stats.CpuCapacity = 0f;
        stats.UsedCpuUnits = 0f;
        stats.HasRam = false;
        stats.RamMb = 0;
        stats.HasHardDrive = false;
        stats.PrimaryDriveUid = null;
        stats.StorageBytes = 0;
        stats.UsedStorageBytes = 0;
        stats.HasNetworkCard = false;
        stats.NetworkBandwidthBps = 0;
        stats.NetworkUploadBandwidthBps = 0;
        stats.HasBattery = false;
        stats.BatteryCharge = 0f;
        stats.BatteryMaxCharge = 0f;
        stats.HasSensorModule = false;
        stats.HasHealthScannerModule = false;
        stats.HasGpsModule = false;
        stats.HasPrinterModule = false;
        stats.HasIdSlotModule = false;
        stats.HasDiskSlotModule = false;
        stats.HasDataPort = TryComp<ComputerDataPortComponent>(compUid, out var dp) && dp.Enabled;

        var modComp = CompOrNull<ModularComputerComponent>(compUid);
        if (modComp != null)
            modComp.InstalledParts.Clear();

        var nicBufferLimit = 50;

        foreach (var part in parts)
        {
            modComp?.InstalledParts.Add(part);

            if (TryComp<ComputerCpuComponent>(part, out var cpu))
            {
                stats.HasCpu = true;
                stats.CpuFrequencyMhz = Math.Max(stats.CpuFrequencyMhz, cpu.FrequencyMhz);
                stats.MaxConcurrentPrograms += Math.Max(1, cpu.MaxConcurrentPrograms);
                stats.CpuCapacity += ComputerMetricsHelper.GetCpuCapacity(cpu);
            }

            if (TryComp<ComputerRamComponent>(part, out var ram))
            {
                stats.HasRam = true;
                stats.RamMb += Math.Max(0, ram.SizeMb);
            }

            if (HasComp<ComputerHardDriveComponent>(part) && TryComp<FileSystemComponent>(part, out var fs))
            {
                stats.HasHardDrive = true;
                stats.PrimaryDriveUid ??= part;
                stats.StorageBytes += Math.Max(0, fs.MaxStorageBytes);
                stats.UsedStorageBytes += fs.UsedStorageBytes;
            }

            if (TryComp<ComputerNetworkCardComponent>(part, out var nic) && !comp.NetworkWireCut)
            {
                stats.HasNetworkCard = true;
                stats.NetworkBandwidthBps += Math.Max(0, nic.BandwidthBps);
                stats.NetworkUploadBandwidthBps += Math.Max(0, nic.MaxUploadBps);
                nicBufferLimit = Math.Max(nicBufferLimit, nic.BufferQueueLimit);
            }

            if (TryComp<ComputerBatteryModuleComponent>(part, out var bat))
            {
                stats.HasBattery = true;
                stats.BatteryCharge += bat.CurrentCharge;
                stats.BatteryMaxCharge += bat.MaxCharge;
            }

            if (HasComp<ComputerSensorModuleComponent>(part))
                stats.HasSensorModule = true;
            if (HasComp<ComputerHealthScannerModuleComponent>(part))
                stats.HasHealthScannerModule = true;
            if (HasComp<ComputerGpsModuleComponent>(part))
                stats.HasGpsModule = true;
            if (HasComp<ComputerPrinterModuleComponent>(part))
                stats.HasPrinterModule = true;
            if (HasComp<ComputerIdCardSlotModuleComponent>(part))
                stats.HasIdSlotModule = true;
            if (HasComp<ComputerDiskSlotModuleComponent>(part))
                stats.HasDiskSlotModule = true;
        }

        // Sync running resource footprint.
        var usedRam = 0;
        var cpuUnits = 0f;
        foreach (var progUid in comp.RunningPrograms)
        {
            if (!_programQuery.TryComp(progUid, out var prog))
                continue;

            usedRam += ComputerMetricsHelper.GetProgramRamUsageMb(prog);
            cpuUnits += ComputerMetricsHelper.GetProgramCpuUnits(prog);
        }
        stats.UsedRamMb = usedRam;
        stats.UsedCpuUnits = cpuUnits;
        stats.CurrentCpuLoadPercent = stats.CpuCapacity > 0f
            ? MathF.Min(999f, (cpuUnits / stats.CpuCapacity) * 100f)
            : 0f;

        // Sync NetworkBandwidth & DeviceNetwork state based strictly on physical NetworkCard + NetworkWire.
        if (stats.HasNetworkCard && !comp.NetworkWireCut && comp.IsPowered)
        {
            var bw = EnsureComp<NetworkBandwidthComponent>(compUid);
            bw.MaxBps = Math.Max(1024, stats.NetworkBandwidthBps);
            bw.MaxUploadBps = Math.Max(1024, stats.NetworkUploadBandwidthBps);
            bw.BufferQueueLimit = nicBufferLimit;
            Dirty(compUid, bw);

            EnsureComp<DeviceNetworkComponent>(compUid);
        }
        else
        {
            if (TryComp<NetworkBandwidthComponent>(compUid, out var bw))
            {
                bw.MaxBps = 0;
                bw.MaxUploadBps = 0;
                Dirty(compUid, bw);
            }
        }

        if (comp.HostMachine is { Valid: true } hostUid &&
            _hostQuery.TryComp(hostUid, out var hostComp) &&
            hostComp.HasIdReaderHardware != stats.HasIdSlotModule)
        {
            hostComp.HasIdReaderHardware = stats.HasIdSlotModule;
            Dirty(hostUid, hostComp);
        }

        if (modComp != null)
            Dirty(compUid, modComp);
        Dirty(compUid, stats);

        var hwEv = new ComputerHardwareChangedEvent(compUid);
        RaiseLocalEvent(compUid, ref hwEv);
        var notified = new HashSet<EntityUid>();
        if (comp.BootProgram is { } bootUid && Exists(bootUid) && notified.Add(bootUid))
            RaiseLocalEvent(bootUid, ref hwEv);
        foreach (var progUid in comp.RunningPrograms.ToList())
        {
            if (Exists(progUid) && notified.Add(progUid))
                RaiseLocalEvent(progUid, ref hwEv);
        }
    }

    /// <summary>
    /// Resolves an ID card currently inserted into this computer's host PDA, host ID slot,
    /// or modular computer ID slot hardware.
    /// </summary>
    public bool TryGetInsertedIdCard(EntityUid compUid, out EntityUid idCardUid)
    {
        idCardUid = EntityUid.Invalid;
        var cards = GetInsertedIdCards(compUid);
        if (cards.Count == 0)
            return false;

        idCardUid = cards[0];
        return true;
    }

    private bool TryGetSlotSafe(EntityUid uid, string slotId, [NotNullWhen(true)] out ItemSlot? slot)
    {
        slot = null;
        return TryComp<ItemSlotsComponent>(uid, out var slots) &&
               _itemSlots.TryGetSlot((uid, slots), slotId, out slot);
    }

    public List<EntityUid> GetInsertedIdCards(EntityUid compUid)
    {
        var results = new List<EntityUid>();
        if (!_computerQuery.TryComp(compUid, out var comp))
            return results;

        if (comp.HostMachine is { } hostUid && Exists(hostUid))
        {
            if (TryComp<PdaComponent>(hostUid, out var pda))
            {
                var pdaCard = pda.IdSlot.ContainerSlot != null ? pda.IdSlot.Item : pda.ContainedId;
                if (pdaCard is { Valid: true } pId && Exists(pId) && HasComp<IdCardComponent>(pId) && !results.Contains(pId))
                    results.Add(pId);
            }

            if (TryComp<ItemSlotsComponent>(hostUid, out var hostSlots))
            {
                foreach (var slot in hostSlots.Slots.Values)
                {
                    if (slot.Item is { Valid: true } sId && Exists(sId) && HasComp<IdCardComponent>(sId) && !results.Contains(sId))
                        results.Add(sId);
                }
            }
        }

        // ID cards retained by card slot hardware modules (deterministic slot order: SlotIdModule, SlotIdModuleSecondary, then any others).
        var orderedParts = new List<EntityUid>();
        if (TryGetSlotSafe(compUid, ModularComputerComponent.SlotIdModule, out var idMod1) && idMod1.Item is { Valid: true } p1)
            orderedParts.Add(p1);
        if (TryGetSlotSafe(compUid, ModularComputerComponent.SlotIdModuleSecondary, out var idMod2) && idMod2.Item is { Valid: true } p2)
            orderedParts.Add(p2);
        foreach (var extra in GetInstalledHardwareEntities(compUid).OrderBy(e => e.Id))
        {
            if (!orderedParts.Contains(extra))
                orderedParts.Add(extra);
        }

        foreach (var part in orderedParts)
        {
            if (TryComp<ComputerIdCardSlotModuleComponent>(part, out var reader) &&
                reader.Mode == ComputerCardReaderMode.Slot &&
                TryGetSlotSafe(part, reader.CardSlotId, out var cardSlot) &&
                cardSlot.Item is { Valid: true } slotCard &&
                Exists(slotCard) &&
                HasComp<IdCardComponent>(slotCard) &&
                !results.Contains(slotCard))
            {
                results.Add(slotCard);
            }
        }

        return results;
    }

    /// <summary>
    /// Resolves any physical data disk inserted into the computer's modular disk bay,
    /// its host PDA disk slot, or a host machine's <c>disk_slot</c> / <c>disk</c> slot.
    /// </summary>
    public bool TryGetInsertedDisk(
        EntityUid compUid,
        out EntityUid diskUid,
        [NotNullWhen(true)] out FileSystemComponent? diskFs,
        out string diskName)
    {
        diskUid = EntityUid.Invalid;
        diskFs = null;
        diskName = "Data Disk";

        if (!_computerQuery.TryComp(compUid, out var comp))
            return false;

        if (TryGetSlotSafe(compUid, ModularComputerComponent.SlotDiskModule, out var modSlot) &&
            modSlot.Item is { Valid: true } modItem &&
            Exists(modItem))
        {
            if (HasComp<DiskComponent>(modItem) && TryComp<FileSystemComponent>(modItem, out diskFs))
            {
                diskUid = modItem;
                diskName = MetaData(modItem).EntityName;
                return true;
            }

            if (HasComp<ComputerDiskSlotModuleComponent>(modItem) &&
                TryComp<ItemSlotsComponent>(modItem, out var readerSlots))
            {
                foreach (var innerSlot in readerSlots.Slots.Values)
                {
                    if (innerSlot.Item is { Valid: true } innerDisk &&
                        Exists(innerDisk) &&
                        TryComp<FileSystemComponent>(innerDisk, out diskFs))
                    {
                        diskUid = innerDisk;
                        diskName = MetaData(innerDisk).EntityName;
                        return true;
                    }
                }
            }
        }

        if (comp.HostMachine is { Valid: true } hostUid && Exists(hostUid))
        {
            if (TryComp<PdaComponent>(hostUid, out var pda))
            {
                var pdaDisk = pda.DiskSlot.ContainerSlot != null ? pda.DiskSlot.Item : pda.ContainedDisk;
                if (pdaDisk is { Valid: true } pd && Exists(pd) && TryComp<FileSystemComponent>(pd, out diskFs))
                {
                    diskUid = pd;
                    diskName = MetaData(pd).EntityName;
                    return true;
                }
            }

            foreach (var slotId in HostDiskSlotIds)
            {
                if (TryGetSlotSafe(hostUid, slotId, out var hostDiskSlot) &&
                    hostDiskSlot.Item is { Valid: true } hostDisk &&
                    Exists(hostDisk) &&
                    TryComp<FileSystemComponent>(hostDisk, out diskFs))
                {
                    diskUid = hostDisk;
                    diskName = MetaData(hostDisk).EntityName;
                    return true;
                }
            }
        }

        return false;
    }

    public bool TryEjectInsertedDisk(EntityUid compUid, EntityUid? actor, out string message)
    {
        message = string.Empty;
        if (!_computerQuery.TryComp(compUid, out var comp))
        {
            message = "Computer unavailable.";
            return false;
        }

        if (TryGetSlotSafe(compUid, ModularComputerComponent.SlotDiskModule, out var modSlot) &&
            modSlot.Item is { Valid: true } modItem &&
            Exists(modItem))
        {
            if (HasComp<DiskComponent>(modItem) && _itemSlots.TryEjectToHands(compUid, modSlot, actor))
            {
                message = $"Ejected {MetaData(modItem).EntityName}.";
                RecalculateHardwareStats(compUid, comp);
                RaiseOsAuthChanged(compUid, comp);
                return true;
            }

            if (HasComp<ComputerDiskSlotModuleComponent>(modItem) &&
                TryComp<ItemSlotsComponent>(modItem, out var readerSlots))
            {
                foreach (var innerSlot in readerSlots.Slots.Values)
                {
                    if (innerSlot.Item is { Valid: true } innerDisk &&
                        _itemSlots.TryEjectToHands(modItem, innerSlot, actor))
                    {
                        message = $"Ejected {MetaData(innerDisk).EntityName}.";
                        RaiseOsAuthChanged(compUid, comp);
                        return true;
                    }
                }
            }
        }

        if (comp.HostMachine is { Valid: true } hostUid && Exists(hostUid))
        {
            if (TryComp<PdaComponent>(hostUid, out var pda) &&
                pda.DiskSlot.Item is { Valid: true } pdaDisk &&
                _itemSlots.TryEjectToHands(hostUid, pda.DiskSlot, actor))
            {
                message = $"Ejected {MetaData(pdaDisk).EntityName}.";
                RaiseOsAuthChanged(compUid, comp);
                return true;
            }

            foreach (var slotId in HostDiskSlotIds)
            {
                if (TryGetSlotSafe(hostUid, slotId, out var hostSlot) &&
                    hostSlot.Item is { Valid: true } hostDisk &&
                    _itemSlots.TryEjectToHands(hostUid, hostSlot, actor))
                {
                    message = $"Ejected {MetaData(hostDisk).EntityName}.";
                    RaiseOsAuthChanged(compUid, comp);
                    return true;
                }
            }
        }

        message = "No data disk inserted.";
        return false;
    }

    public List<(string Key, AccessCodesVirtualFile File)> GetAccessibleAccFiles(EntityUid compUid)
    {
        var results = new List<(string Key, AccessCodesVirtualFile File)>();

        if (_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs) && driveUid != null && fs != null)
        {
            foreach (var acc in _fileSystem.GetFilesByType<AccessCodesVirtualFile>(driveUid.Value, fs))
            {
                if (!acc.IsEncrypted)
                    results.Add((acc.FullPath, acc));
            }
        }

        if (TryGetInsertedDisk(compUid, out var diskUid, out var diskFs, out _))
        {
            foreach (var acc in _fileSystem.GetFilesByType<AccessCodesVirtualFile>(diskUid, diskFs))
            {
                if (!acc.IsEncrypted)
                    results.Add(($"disk:{acc.FullPath}", acc));
            }
        }

        return results;
    }

    public bool TryResolveAccFile(
        EntityUid compUid,
        string? pathOrKey,
        out string resolvedKey,
        [NotNullWhen(true)] out AccessCodesVirtualFile? accFile)
    {
        resolvedKey = string.Empty;
        accFile = null;
        if (string.IsNullOrWhiteSpace(pathOrKey))
            return false;

        var trimmed = pathOrKey.Trim();
        var entries = GetAccessibleAccFiles(compUid);
        foreach (var (key, file) in entries)
        {
            if (key.Equals(trimmed, StringComparison.OrdinalIgnoreCase) ||
                file.FullPath.Equals(trimmed, StringComparison.OrdinalIgnoreCase) ||
                file.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                resolvedKey = key;
                accFile = file;
                return true;
            }
        }

        return false;
    }
}
