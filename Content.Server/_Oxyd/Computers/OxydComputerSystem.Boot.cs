using System.Linq;
using Content.Server.Power.Components;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Packets;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;
using Robust.Shared.Containers;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers;

public sealed partial class OxydComputerSystem
{
    [SubscribeLocalEvent]
    private void OnRetryBootMessage(Entity<OxydComputerComponent> ent, ref ComputerRetryBootMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyEntityAction))
            return;

        if (ent.Comp.IsBooted || ent.Comp.SoftwareLocked || IsHostLocked(ent.Owner, ent.Comp))
            return;

        ent.Comp.ManuallyShutDown = false;
        RecalculateHardwareStats(ent.Owner, ent.Comp);
        RefreshComputerBootState(ent.Owner, ent.Comp);
        OpenRunningProgramUisForCurrentViewers(ent.Owner, ent.Comp);
    }

    /// <summary>
    /// Returns true if the computer's active BootProgram is a jailbroken OS kernel.
    /// </summary>
    public bool IsJailbrokenOs(EntityUid compUid, OxydComputerComponent? comp = null)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return false;

        return comp.BootProgram is { Valid: true } bootUid &&
               _programQuery.TryComp(bootUid, out var bootProg) &&
               bootProg.IsJailbrokenOs;
    }

    /// <summary>
    /// Returns true if remote control (SSH / remote screen / remote commands) is permitted on this computer.
    /// Jailbroken OS installations always disable all remote control.
    /// </summary>
    public bool IsRemoteControlAllowed(EntityUid compUid, OxydComputerComponent? comp = null)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return false;

        if (!comp.AllowRemoteControl || comp.RemoteControlWireCut || comp.PowerWireCut)
            return false;

        if (IsJailbrokenOs(compUid, comp))
            return false;

        return true;
    }

    /// <summary>
    /// Writes /sys/boot.cfg to select an installed .ntos or .nte executable as the computer's boot target
    /// and optionally triggers a clean reboot.
    /// </summary>
    public bool TrySetBootExecutable(
        EntityUid compUid,
        string executablePathOrName,
        out string message,
        bool rebootNow = true,
        OxydComputerComponent? comp = null)
    {
        message = string.Empty;
        if (!_computerQuery.Resolve(compUid, ref comp, false))
        {
            message = "Computer unavailable.";
            return false;
        }

        if (!_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs) || driveUid == null || fs == null)
        {
            message = "No hard drive available.";
            return false;
        }

        if (!TryResolveExecutable(fs, executablePathOrName, out var resolvedPath, out var execFile, allowOs: true))
        {
            message = $"Executable not found: '{executablePathOrName}'.";
            return false;
        }

        var alwaysRunApps = _fileSystem.GetBootAlwaysRunApps(fs);
        var cfgContent = alwaysRunApps.Count > 0
            ? $"{resolvedPath}\n{string.Join('\n', alwaysRunApps)}"
            : resolvedPath;

        var cfgFile = new TextVirtualFile
        {
            Name = "boot",
            Extension = "cfg",
            Directory = "/sys/",
            TextContent = cfgContent,
            Size = Math.Max(32, cfgContent.Length)
        };

        if (!_fileSystem.TryWriteFile(driveUid.Value, cfgFile, fs))
        {
            message = "Failed to write /sys/boot.cfg (drive full or read-only).";
            return false;
        }

        _fileSystem.LogSystemActivity(driveUid.Value, "BOOT-CFG", $"Set boot executable to {resolvedPath} ({execFile.Title})");
        message = $"Boot executable set to '{resolvedPath}'.";

        if (rebootNow)
        {
            comp.ManuallyShutDown = false;
            RefreshComputerBootState(compUid, comp);
        }

        return true;
    }

    public bool EnsureComputerBoundToHost(Entity<EmbeddedComputerHostComponent> host, out EntityUid compUid)
    {
        if (host.Comp.ComputerEntity is { } existing && Exists(existing))
        {
            compUid = existing;
            if (_computerQuery.TryComp(existing, out var existingComp) && SyncHostPowerState(existing, existingComp))
            {
                RecalculateHardwareStats(existing, existingComp);
                RefreshComputerBootState(existing, existingComp);
            }
            return true;
        }

        // Guard against re-entrant binding on the host component (e.g. remote APC discovery while booting).
        if (host.Comp.BindingInProgress)
        {
            compUid = default;
            return false;
        }

        host.Comp.BindingInProgress = true;
        try
        {
            var slot = _container.EnsureContainer<ContainerSlot>(host.Owner, EmbeddedComputerHostComponent.ContainerBoard);
            if (slot.ContainedEntity is { } contained && Exists(contained))
            {
                compUid = contained;
            }
            else
            {
                compUid = Spawn(host.Comp.ComputerPrototype, Transform(host.Owner).Coordinates);
                _container.Insert(compUid, slot);
            }

            host.Comp.ComputerEntity = compUid;
            Dirty(host.Owner, host.Comp);

            if (_computerQuery.TryComp(compUid, out var comp))
            {
                comp.HostMachine = host.Owner;
                comp.HostTitle = host.Comp.Title;
                comp.HostSubtitle = host.Comp.Subtitle;
                comp.BorderColor = host.Comp.BorderColor;
                comp.AccentHColor = host.Comp.AccentHColor;
                comp.AccentVColor = host.Comp.AccentVColor;
                comp.DockInViewport = ShouldDockInViewport(compUid, comp);

                if (!string.IsNullOrEmpty(host.Comp.EmbeddedDefaultAppPath))
                    comp.EmbeddedDefaultAppPath = host.Comp.EmbeddedDefaultAppPath;

                if (host.Comp.EmbeddedStartupApps.Count > 0)
                    comp.EmbeddedStartupApps = new List<string>(host.Comp.EmbeddedStartupApps);

                if (!string.IsNullOrEmpty(host.Comp.NetworkSsid))
                    comp.NetworkSsid = host.Comp.NetworkSsid;

                if (!string.IsNullOrEmpty(host.Comp.NetworkPassword))
                    comp.NetworkPassword = host.Comp.NetworkPassword;

                if (host.Comp.DefaultHardware.Count > 0)
                {
                    ClearHardwareParts(compUid, comp);
                    comp.DefaultHardware = new List<EntProtoId>(host.Comp.DefaultHardware);
                    EnsureHardwareSlotsAndDefaults(compUid, comp);
                }

                if (TryComp<ApcPowerReceiverComponent>(host.Owner, out var apcRecv))
                    comp.IsPowered = ComputeHostPowerState(host.Owner, apcRecv);

                Dirty(compUid, comp);
                BindHostDeviceLinks(host.Owner, compUid);
                RecalculateHardwareStats(compUid, comp);
                RefreshComputerBootState(compUid, comp);
                SendPacketToHost(compUid, "MachineCommandReceiver", new ComputerPacket("status"));
            }

            return true;
        }
        finally
        {
            host.Comp.BindingInProgress = false;
        }
    }

    public void RefreshComputerBootState(EntityUid compUid, OxydComputerComponent? comp = null)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return;

        SyncHostPowerState(compUid, comp);

        if (!_statsQuery.TryComp(compUid, out var stats))
        {
            RecalculateHardwareStats(compUid, comp);
            stats = Comp<ComputerStatsComponent>(compUid);
        }

        if (comp.ManuallyShutDown)
        {
            comp.BootExecutableOverride = null;
            FailBoot(compUid, comp, ComputerBootState.Off, "System powered off. Click Boot to power on.");
            return;
        }

        if (comp.PowerWireCut)
        {
            comp.BootExecutableOverride = null;
            FailBoot(compUid, comp, ComputerBootState.WireCut, "POST ERROR 0x01: Motherboard power bus severed.");
            return;
        }

        if (comp.RequirePowerToBoot && !comp.IsPowered && stats.BatteryCharge <= 0f)
        {
            comp.BootExecutableOverride = null;
            FailBoot(compUid, comp, ComputerBootState.NoPower, "POST ERROR 0x02: Insufficient power to boot computer.");
            return;
        }

        if (!stats.HasCpu)
        {
            FailBoot(compUid, comp, ComputerBootState.NoCpu, "POST ERROR 0x05: No CPU module installed.");
            return;
        }

        if (!stats.HasRam || stats.RamMb <= 0)
        {
            FailBoot(compUid, comp, ComputerBootState.NoRam, "POST ERROR 0x03: No system memory (RAM) installed.");
            return;
        }

        if (comp.StorageWireCut)
        {
            FailBoot(compUid, comp, ComputerBootState.WireCut, "POST ERROR 0x04: Storage controller wire severed.");
            return;
        }

        if (!stats.HasHardDrive || !_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs))
        {
            FailBoot(compUid, comp, ComputerBootState.NoHardDrive, "BOOT FAILURE: No hard drive installed.");
            return;
        }

        string firstPath;
        ProgramVirtualFile? execFile;
        if (!string.IsNullOrWhiteSpace(comp.BootExecutableOverride) &&
            _fileSystem.TryGetFile<ProgramVirtualFile>(driveUid.Value, comp.BootExecutableOverride, out var overrideExec, fs))
        {
            firstPath = comp.BootExecutableOverride;
            execFile = overrideExec;
        }
        else if (_fileSystem.TryGetFirstExecutable(driveUid.Value, out var firstExecPath, out var firstExec, fs))
        {
            firstPath = firstExecPath;
            execFile = firstExec;
        }
        else
        {
            FailBoot(compUid, comp, ComputerBootState.NoBootProgram, "BOOT FAILURE: No bootable .ntos or .nte executable found on hard drive.");
            return;
        }

        if (!_proto.TryIndex<EntityPrototype>(execFile.ProgramId, out var execProto))
        {
            FailBoot(compUid, comp, ComputerBootState.NoBootProgram, $"BOOT FAILURE: Executable '{firstPath}' references invalid program '{execFile.ProgramId}'.");
            return;
        }

        var bootRam = execFile.RamUsageMb;
        var bootCpuUnits = Math.Max(0.5f, execFile.CpuUsagePercent);
        if (execProto.TryComp<ProgramComponent>(out var defProg, EntityManager.ComponentFactory))
        {
            bootRam = Math.Max(1, defProg.RamUsageMb);
            bootCpuUnits = Math.Max(0.5f, defProg.CpuUsagePercent);
        }

        if (bootRam > stats.RamMb)
        {
            FailBoot(compUid, comp, ComputerBootState.NoRam, $"BOOT FAILURE: '{firstPath}' requires {bootRam} QB RAM ({stats.RamMb} QB installed).");
            return;
        }

        if (bootCpuUnits > stats.CpuCapacity)
        {
            FailBoot(compUid, comp, ComputerBootState.NoCpu, $"BOOT FAILURE: '{firstPath}' requires {bootCpuUnits:0} CPU units ({stats.CpuCapacity:0} available).");
            return;
        }

        // If already booted on the exact same boot file and running, just validate running programs still fit hardware.
        if (comp.IsBooted &&
            comp.BootProgram is { } existingBoot &&
            Exists(existingBoot) &&
            _programQuery.TryComp(existingBoot, out var bootProgComp) &&
            bootProgComp.ExecutablePath == firstPath)
        {
            TrimExcessProgramsToHardware(compUid, comp, stats);
            comp.BootState = ComputerBootState.Running;
            comp.BootError = string.Empty;
            stats.IsBooted = true;
            stats.BootError = string.Empty;
            Dirty(compUid, comp);
            Dirty(compUid, stats);
            UpdateComputerDisplayUi(compUid, comp);
            return;
        }

        // Clean boot of the first .nte program on the hard drive!
        ShutDownComputer(compUid, comp, updateUi: false);

        var progContainer = _container.EnsureContainer<Container>(compUid, OxydComputerComponent.ContainerPrograms);
        var bootUid = Spawn(execFile.ProgramId, Transform(compUid).Coordinates);
        _container.Insert(bootUid, progContainer);

        var pComp = EnsureComp<ProgramComponent>(bootUid);
        pComp.Computer = compUid;
        pComp.Prototype = execFile.ProgramId;
        pComp.IsBootProgram = true;
        pComp.ExecutablePath = firstPath;
        if (!string.IsNullOrEmpty(execFile.Title))
            pComp.Title = execFile.Title;
        Dirty(bootUid, pComp);

        comp.BootProgram = bootUid;
        comp.ActiveProgram = null;
        comp.RunningPrograms.Add(bootUid);
        comp.IsBooted = true;
        comp.BootState = ComputerBootState.Running;
        comp.BootError = string.Empty;

        // Force re-authentication on every clean boot whenever a password/key/ID lock is configured.
        // DataServers have a shift-start SshPassword for remote SSH and use their hardware LockComponent for local access
        // unless an explicit software lock (LockPassword/LockKeySecret/RequiredAccessTags) is configured.
        var isDataServerSshOnly = comp.HostMachine is { } lockHostUid &&
                                  HasComp<DataServerComponent>(lockHostUid) &&
                                  string.IsNullOrEmpty(comp.LockPassword) &&
                                  string.IsNullOrEmpty(comp.LockKeySecret) &&
                                  comp.RequiredAccessTags.Count == 0;
        if (HasSoftwareLockConfigured(comp) && !isDataServerSshOnly)
            EngageSoftwareLock(compUid, comp);

        stats.IsBooted = true;
        stats.BootError = string.Empty;
        stats.UsedRamMb = ComputerMetricsHelper.GetProgramRamUsageMb(pComp);
        stats.UsedCpuUnits = ComputerMetricsHelper.GetProgramCpuUnits(pComp);
        stats.CurrentCpuLoadPercent = stats.CpuCapacity > 0f
            ? MathF.Min(999f, (stats.UsedCpuUnits / stats.CpuCapacity) * 100f)
            : 0f;
        Dirty(compUid, comp);
        Dirty(compUid, stats);

        _fileSystem.LogSystemActivity(driveUid.Value, "BOOT", $"Booted first executable {firstPath} ({pComp.Title})");

        var startEv = new ProgramStartupEvent(compUid, bootUid);
        RaiseLocalEvent(bootUid, ref startEv);
        var actEv = new ProgramActivatedEvent(compUid, bootUid);
        RaiseLocalEvent(bootUid, ref actEv);

        UpdateComputerDisplayUi(compUid, comp);
        OpenRunningProgramUisForCurrentViewers(compUid, comp);
    }

    private void FailBoot(EntityUid compUid, OxydComputerComponent comp, ComputerBootState failState, string message)
    {
        ShutDownComputer(compUid, comp, updateUi: false);

        comp.BootState = failState;
        comp.IsBooted = false;
        comp.BootError = message;
        Dirty(compUid, comp);

        if (_statsQuery.TryComp(compUid, out var stats))
        {
            stats.IsBooted = false;
            stats.BootError = message;
            Dirty(compUid, stats);
        }

        UpdateComputerDisplayUi(compUid, comp);
        if (!IsHostLocked(compUid, comp))
            OpenRunningProgramUisForCurrentViewers(compUid, comp);
    }

    public void ShutDownComputer(EntityUid compUid, OxydComputerComponent? comp = null, bool updateUi = true, bool manualShutdown = false)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return;

        foreach (var progUid in comp.RunningPrograms.ToList())
        {
            if (!Exists(progUid))
                continue;

            _remoteScreen.RevokeClosedProgramForRemoteViewers(progUid);
            _ui.CloseUis(progUid);
            var termEv = new ProgramTerminatedEvent(compUid, progUid);
            RaiseLocalEvent(progUid, ref termEv);
            QueueDel(progUid);
        }

        _remoteScreen.DetachViewer(EntityUid.Invalid, actor: null, targetComputerUid: compUid);
        _router.CloseAllConnectionsForEntity(compUid, "Computer shut down.");
        if (comp.HostMachine is { Valid: true } hostUid && hostUid != compUid)
            _router.CloseAllConnectionsForEntity(hostUid, "Computer shut down.");

        comp.RunningPrograms.Clear();
        comp.BootProgram = null;
        comp.ActiveProgram = null;
        comp.IsBooted = false;
        comp.BootState = ComputerBootState.Off;
        comp.OsAuthUserName = string.Empty;
        comp.OsAuthJobTitle = string.Empty;
        comp.OsAuthLabel = string.Empty;
        comp.OsAuthAccessTags.Clear();
        comp.OsActiveAccFilePath = null;
        comp.OsSuppressInsertedIdCards = false;
        if (manualShutdown)
        {
            comp.ManuallyShutDown = true;
            comp.BootError = "System powered off. Click Boot to power on.";
        }
        Dirty(compUid, comp);

        if (_statsQuery.TryComp(compUid, out var stats))
        {
            stats.UsedRamMb = 0;
            stats.CurrentCpuLoadPercent = 0f;
            stats.IsBooted = false;
            if (manualShutdown)
                stats.BootError = comp.BootError;
            Dirty(compUid, stats);
        }

        if (updateUi)
            UpdateComputerDisplayUi(compUid, comp);
        if (!IsHostLocked(compUid, comp))
            OpenRunningProgramUisForCurrentViewers(compUid, comp);
    }

    public void RebootComputer(EntityUid compUid, OxydComputerComponent? comp = null)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return;

        comp.ManuallyShutDown = false;
        ShutDownComputer(compUid, comp, updateUi: false);
        RecalculateHardwareStats(compUid, comp);
        RefreshComputerBootState(compUid, comp);
    }

    private void TrimExcessProgramsToHardware(EntityUid compUid, OxydComputerComponent comp, ComputerStatsComponent stats)
    {
        var nonBoot = comp.RunningPrograms.Where(p => p != comp.BootProgram).ToList();
        while (nonBoot.Count > 0 &&
               (stats.UsedCpuUnits > stats.CpuCapacity ||
                stats.UsedRamMb > stats.RamMb ||
                (stats.MaxConcurrentPrograms > 0 && nonBoot.Count > stats.MaxConcurrentPrograms)))
        {
            var victim = nonBoot[^1];
            nonBoot.RemoveAt(nonBoot.Count - 1);
            CloseProgram(compUid, victim, comp);
            RecalculateHardwareStats(compUid, comp);
        }
    }
}
