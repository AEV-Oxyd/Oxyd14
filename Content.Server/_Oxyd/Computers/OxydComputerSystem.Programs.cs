using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Shared.Containers;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers;

public sealed partial class OxydComputerSystem
{
    /// <summary>
    /// Relays an event from a computer or any of its installed hardware modules through the OS and
    /// optionally to running programs and/or higher up the hierarchy chain (host machine / parent computer).
    /// The boot OS receives an <see cref="OsRelayEventIntercept{TEvent}"/> first so it may decide whether
    /// to forward the event to child programs or escalate it upward.
    /// </summary>
    public void RelayEvent<TEvent>(
        EntityUid hardwareOrCompUid,
        ref TEvent ev,
        bool relayToPrograms = true,
        bool relayToParent = false)
        where TEvent : notnull
    {
        EntityUid compUid;
        OxydComputerComponent? comp;
        if (_computerQuery.TryComp(hardwareOrCompUid, out comp))
        {
            compUid = hardwareOrCompUid;
        }
        else if (GetComputerOfHardware(hardwareOrCompUid, out var resolved) && resolved != null)
        {
            compUid = resolved.Value.Owner;
            comp = resolved.Value.Comp;
        }
        else
        {
            var parent = Transform(hardwareOrCompUid).ParentUid;
            if (!parent.IsValid() || !_computerQuery.TryComp(parent, out comp))
                return;
            compUid = parent;
        }

        RaiseLocalEvent(compUid, ref ev);

        var forwardPrograms = relayToPrograms;
        var forwardParent = relayToParent;
        if (comp.BootProgram is { Valid: true } bootProg && Exists(bootProg))
        {
            var intercept = new OsRelayEventIntercept<TEvent>(compUid, ev, forwardPrograms, forwardParent);
            RaiseLocalEvent(bootProg, ref intercept);
            ev = intercept.Event;
            forwardPrograms = intercept.RelayToPrograms;
            forwardParent = intercept.RelayToParent;
        }

        if (forwardPrograms)
        {
            var notified = new HashSet<EntityUid>();
            if (comp.BootProgram is { Valid: true } bootUid && Exists(bootUid) && notified.Add(bootUid))
                RaiseLocalEvent(bootUid, ref ev);

            foreach (var progUid in comp.RunningPrograms.ToList())
            {
                if (Exists(progUid) && !TerminatingOrDeleted(progUid) && notified.Add(progUid))
                    RaiseLocalEvent(progUid, ref ev);
            }
        }

        if (forwardParent && comp.HostMachine is { Valid: true } hostUid && Exists(hostUid))
        {
            RaiseLocalEvent(hostUid, ref ev);
            if (GetComputerOfHardware(hostUid, out var parentComp) &&
                parentComp != null &&
                parentComp.Value.Owner != compUid)
            {
                RelayEvent(parentComp.Value.Owner, ref ev, relayToPrograms, relayToParent: true);
            }
        }
    }

    /// <summary>
    /// Updates a running program's dynamic runtime CPU workload bonus and recalculates computer CPU load.
    /// </summary>
    public void SetProgramDynamicCpuBonus(EntityUid progUid, float bonus)
    {
        if (!_programQuery.TryComp(progUid, out var prog) || prog.Computer is not { Valid: true } compUid)
            return;

        var clamped = Math.Max(0f, bonus);
        if (MathF.Abs(prog.DynamicCpuUsageBonus - clamped) < 0.01f)
            return;

        prog.DynamicCpuUsageBonus = clamped;
        Dirty(progUid, prog);
        RecalculateHardwareStats(compUid);
    }

    /// <summary>
    /// Launches an executable .nte file from the computer's hard drive into a program entity
    /// and opens its BoundUserInterface for all current viewers so the Boot OS can parent its UI.
    /// </summary>
    public bool TryLaunchExecutable(
        EntityUid compUid,
        string executablePathOrName,
        [NotNullWhen(true)] out EntityUid? launchedUid,
        out string error,
        EntityUid? actor = null,
        OxydComputerComponent? comp = null)
    {
        launchedUid = null;
        error = string.Empty;

        if (!_computerQuery.Resolve(compUid, ref comp, false) || !comp.IsBooted)
        {
            error = "Computer is not booted.";
            return false;
        }

        if (!_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs))
        {
            error = "No hard drive available.";
            return false;
        }

        if (!TryResolveExecutable(fs, executablePathOrName, out var resolvedPath, out var execFile, allowOs: false))
        {
            if (TryResolveExecutable(fs, executablePathOrName, out var osPath, out _, allowOs: true))
                error = $"'{osPath}' is an operating system kernel (.ntos) and cannot run as a child program. Use 'boot {osPath}' to switch OS.";
            else
                error = $"Executable not found on hard drive: '{executablePathOrName}'.";
            return false;
        }

        // If already running, focus existing process entity!
        foreach (var existing in comp.RunningPrograms)
        {
            if (!_programQuery.TryComp(existing, out var exProg))
                continue;

            if (exProg.ExecutablePath == resolvedPath || exProg.Prototype == execFile.ProgramId)
            {
                SwitchActiveProgram(compUid, existing, comp);
                launchedUid = existing;
                return true;
            }
        }

        if (!_proto.TryIndex<EntityPrototype>(execFile.ProgramId, out var progProto))
        {
            error = $"Invalid program prototype '{execFile.ProgramId}'.";
            return false;
        }

        if (progProto.TryComp<ProgramComponent>(out var defComp, EntityManager.ComponentFactory) &&
            defComp.IsOperatingSystem)
        {
            error = $"'{resolvedPath}' is an operating system kernel and cannot run as a child program. Use 'boot {resolvedPath}' to switch OS.";
            return false;
        }

        var ramNeeded = execFile.RamUsageMb;
        var cpuUnitsNeeded = Math.Max(0.5f, execFile.CpuUsagePercent);
        if (defComp != null)
        {
            ramNeeded = Math.Max(1, defComp.RamUsageMb);
            cpuUnitsNeeded = Math.Max(0.5f, defComp.CpuUsagePercent);
        }

        RecalculateHardwareStats(compUid, comp);
        var stats = Comp<ComputerStatsComponent>(compUid);

        var nonBootCount = comp.RunningPrograms.Count(p => p != comp.BootProgram);
        if (stats.MaxConcurrentPrograms > 0 && nonBootCount >= stats.MaxConcurrentPrograms)
        {
            error = $"Maximum concurrent programs reached ({stats.MaxConcurrentPrograms}). Close another app first.";
            return false;
        }

        if (stats.UsedCpuUnits + cpuUnitsNeeded > stats.CpuCapacity)
        {
            error = $"Insufficient CPU capacity: needs {cpuUnitsNeeded:0} units, only {Math.Max(0f, stats.CpuCapacity - stats.UsedCpuUnits):0} available (CPU load {stats.CurrentCpuLoadPercent:0}%).";
            return false;
        }

        if (stats.UsedRamMb + ramNeeded > stats.RamMb)
        {
            error = $"Insufficient RAM: needs {ramNeeded} QB, only {Math.Max(0, stats.RamMb - stats.UsedRamMb)} QB free.";
            return false;
        }

        var progContainer = _container.EnsureContainer<Container>(compUid, OxydComputerComponent.ContainerPrograms);
        var progUid = Spawn(execFile.ProgramId, Transform(compUid).Coordinates);
        _container.Insert(progUid, progContainer);

        var pComp = EnsureComp<ProgramComponent>(progUid);
        pComp.Computer = compUid;
        pComp.Prototype = execFile.ProgramId;
        pComp.ExecutablePath = resolvedPath;
        pComp.IsBootProgram = false;
        if (!string.IsNullOrEmpty(execFile.Title))
            pComp.Title = execFile.Title;
        Dirty(progUid, pComp);

        comp.RunningPrograms.Add(progUid);
        Dirty(compUid, comp);
        RecalculateHardwareStats(compUid, comp);

        _fileSystem.LogSystemActivity(driveUid.Value, "EXEC", $"Launched {resolvedPath} (PID {progUid.Id})");

        var startEv = new ProgramStartupEvent(compUid, progUid);
        RaiseLocalEvent(progUid, ref startEv);

        SwitchActiveProgram(compUid, progUid, comp, actor);
        launchedUid = progUid;
        return true;
    }

    public bool SwitchActiveProgram(EntityUid compUid, EntityUid targetProgUid, OxydComputerComponent? comp = null, EntityUid? actor = null)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return false;

        if (!comp.RunningPrograms.Contains(targetProgUid))
            return false;

        if (comp.ActiveProgram is { } oldActive && oldActive != targetProgUid && Exists(oldActive))
        {
            var deactEv = new ProgramDeactivatedEvent(compUid, oldActive);
            RaiseLocalEvent(oldActive, ref deactEv);
        }

        comp.ActiveProgram = targetProgUid == comp.BootProgram ? null : targetProgUid;
        Dirty(compUid, comp);

        OpenProgramUiForAllComputerViewers(compUid, targetProgUid, actor);

        var actEv = new ProgramActivatedEvent(compUid, targetProgUid);
        RaiseLocalEvent(targetProgUid, ref actEv);

        // Notify Boot OS program to switch active viewport and show child UI.
        if (comp.BootProgram is { } bootUid && Exists(bootUid))
        {
            var childEv = new OsActiveChildChangedEvent(compUid, comp.ActiveProgram);
            RaiseLocalEvent(bootUid, ref childEv);
        }

        UpdateComputerDisplayUi(compUid, comp);
        return true;
    }

    public bool CloseProgram(EntityUid compUid, EntityUid targetProgUid, OxydComputerComponent? comp = null)
    {
        if (!_computerQuery.Resolve(compUid, ref comp, false))
            return false;

        if (comp.BootProgram == targetProgUid)
            return false;

        if (!comp.RunningPrograms.Remove(targetProgUid))
            return false;

        if (comp.ActiveProgram == targetProgUid)
        {
            var fallback = comp.RunningPrograms.LastOrDefault(p => p != comp.BootProgram);
            comp.ActiveProgram = fallback != EntityUid.Invalid ? fallback : null;
        }
        Dirty(compUid, comp);

        if (Exists(targetProgUid))
        {
            _remoteScreen.RevokeClosedProgramForRemoteViewers(targetProgUid);
            _ui.CloseUis(targetProgUid);
            var termEv = new ProgramTerminatedEvent(compUid, targetProgUid);
            RaiseLocalEvent(targetProgUid, ref termEv);
            QueueDel(targetProgUid);
        }

        RecalculateHardwareStats(compUid, comp);

        if (comp.BootProgram is { } bootUid && Exists(bootUid))
        {
            var childEv = new OsActiveChildChangedEvent(compUid, comp.ActiveProgram, FromClose: true);
            RaiseLocalEvent(bootUid, ref childEv);
        }

        UpdateComputerDisplayUi(compUid, comp);
        return true;
    }

    private bool TryResolveExecutable(
        FileSystemComponent fs,
        string query,
        [NotNullWhen(true)] out string? fullPath,
        [NotNullWhen(true)] out ProgramVirtualFile? execFile,
        bool allowOs = false)
    {
        fullPath = null;
        execFile = null;

        if (string.IsNullOrWhiteSpace(query))
            return false;

        bool IsAllowed(ProgramVirtualFile prog) =>
            allowOs ? SharedFileSystemSystem.IsBootableExecutable(prog) : SharedFileSystemSystem.IsAppExecutable(prog);

        var trimmed = query.Trim();
        if (fs.Files.TryGetValue(trimmed, out var direct) && direct is ProgramVirtualFile dProg && IsAllowed(dProg))
        {
            fullPath = trimmed;
            execFile = dProg;
            return true;
        }

        var normalizedName = trimmed;
        if (normalizedName.EndsWith(".nte", StringComparison.OrdinalIgnoreCase))
            normalizedName = normalizedName[..^4];
        else if (allowOs && normalizedName.EndsWith(".ntos", StringComparison.OrdinalIgnoreCase))
            normalizedName = normalizedName[..^5];

        foreach (var (path, file) in fs.Files)
        {
            if (file is not ProgramVirtualFile prog || !IsAllowed(prog))
                continue;

            if (path.Equals($"/bin/{normalizedName}.{prog.Extension}", StringComparison.OrdinalIgnoreCase) ||
                prog.Name.Equals(normalizedName, StringComparison.OrdinalIgnoreCase) ||
                prog.ProgramId.Equals(trimmed, StringComparison.OrdinalIgnoreCase) ||
                prog.Title.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                fullPath = path;
                execFile = prog;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Iterates running programs of type <typeparamref name="TProg"/> on the computer embedded in (or equal to)
    /// <paramref name="hostOrCompUid"/> without performing a global entity query.
    /// </summary>
    public void ForEachRunningProgramOnHost<TProg>(
        EntityUid hostOrCompUid,
        Action<EntityUid, EntityUid, TProg> callback,
        bool onlyOpenUi = true)
        where TProg : IComponent
    {
        var compUid = hostOrCompUid;
        if (TryComp<EmbeddedComputerHostComponent>(hostOrCompUid, out var host) &&
            host.ComputerEntity is { Valid: true } embeddedComp)
        {
            compUid = embeddedComp;
        }

        if (!TryComp<OxydComputerComponent>(compUid, out var comp) || comp.RunningPrograms.Count == 0)
            return;

        var progQuery = GetEntityQuery<TProg>();
        foreach (var progUid in comp.RunningPrograms)
        {
            if (!Exists(progUid) || !progQuery.TryComp(progUid, out var progComp))
                continue;

            if (onlyOpenUi && (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key)))
                continue;

            callback(progUid, compUid, progComp);
        }
    }

    /// <summary>
    /// Iterates running programs of type <typeparamref name="TProg"/> across a pre-filtered set of computers
    /// (e.g. from <c>NetworkRouterSystem.GetReachableDevicesWithComp&lt;OxydComputerComponent&gt;</c>)
    /// without performing a global entity query.
    /// </summary>
    public void ForEachRunningProgramOnComputers<TProg>(
        IEnumerable<Entity<OxydComputerComponent>> computers,
        Action<EntityUid, EntityUid, TProg> callback,
        bool onlyOpenUi = true)
        where TProg : IComponent
    {
        var progQuery = GetEntityQuery<TProg>();
        foreach (var (compUid, comp) in computers)
        {
            if (comp.RunningPrograms.Count == 0)
                continue;

            foreach (var progUid in comp.RunningPrograms)
            {
                if (!Exists(progUid) || !progQuery.TryComp(progUid, out var progComp))
                    continue;

                if (onlyOpenUi && (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key)))
                    continue;

                callback(progUid, compUid, progComp);
            }
        }
    }
}
