using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Access.Components;
using Content.Shared.DeviceNetwork.Components;
using Content.Shared.GPS.Components;
using Content.Shared.Interaction;
using Content.Shared.Medical.HealthAnalyzer;

namespace Content.Server._Oxyd.Computers.Programs;

public sealed partial class StationAppsSystem
{
    // =========================================================================
    // NETPROBE & LOGPROBE (/logs/*.db)
    // =========================================================================

    [SubscribeLocalEvent]
    private void OnNetProbeStartup(Entity<NetProbeProgramComponent> ent, ref ProgramStartupEvent args) => UpdateNetProbeUi(ent.Owner, args.ComputerUid);
    [SubscribeLocalEvent]
    private void OnNetProbeActivated(Entity<NetProbeProgramComponent> ent, ref ProgramActivatedEvent args) => UpdateNetProbeUi(ent.Owner, args.ComputerUid);

    private void OnNetProbeClear(Entity<NetProbeProgramComponent> ent, ref NetProbeClearMessage args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;
        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
            return;
        if (_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs))
            _fileSystem.TryDeleteFile(driveUid.Value, NetProbeProgramComponent.CacheFilePath, fs);
        UpdateNetProbeUi(ent.Owner, compUid);
    }

    [SubscribeLocalEvent]
    private void OnNetProbeInteract(Entity<NetProbeProgramComponent> ent, ref ProgramRelayedEvent<AfterInteractEvent> relayed)
    {
        if (relayed.Args.Handled || !relayed.Args.CanReach || relayed.Args.Target is not { } target)
            return;

        if (!TryComp<DeviceNetworkComponent>(target, out var netComp))
            return;

        if (!_fileSystem.TryFindFileSystem(relayed.ComputerUid, out var driveUid, out var fs))
            return;

        var db = _fileSystem.TryGetFile<DatabaseVirtualFile>(driveUid.Value, NetProbeProgramComponent.CacheFilePath, out var existing, fs)
            ? existing
            : new DatabaseVirtualFile { Name = "netprobe", Extension = "db", Directory = "/logs/", TableName = "netprobe" };

        var netAddr = netComp.Address;
        var addr = netAddr.ToString();
        db.SetEntry(addr, $"{Name(target)}\t{addr}\t{netComp.ReceiveFrequencyId}\t{netComp.DeviceNetId}");
        db.Size = Math.Max(64, db.Data.Count * 64);
        _fileSystem.TryWriteFile(driveUid.Value, db, fs);

        _audio.PlayPvs(ent.Comp.SoundScan, target);
        _popup.PopupEntity(Loc.GetString("net-probe-scan", ("device", target)), target, relayed.Args.User);
        relayed.Args.Handled = true;

        UpdateNetProbeUi(ent.Owner, relayed.ComputerUid);
    }

    private void UpdateNetProbeUi(EntityUid progUid, EntityUid compUid)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        var list = new List<ProbedNetworkDevice>();
        if (_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs) &&
            _fileSystem.TryGetFile<DatabaseVirtualFile>(driveUid.Value, NetProbeProgramComponent.CacheFilePath, out var db, fs))
        {
            foreach (var v in db.Data.Values)
            {
                var cols = v.Split('\t');
                if (cols.Length >= 4)
                    list.Add(new ProbedNetworkDevice(cols[0], cols[1], cols[2], cols[3]));
            }
        }

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
            _ui.SetUiState(progUid, ProgramUiKey.Key, new NetProbeUiState(list));
    }

    [SubscribeLocalEvent]
    private void OnLogProbeStartup(Entity<LogProbeProgramComponent> ent, ref ProgramStartupEvent args) => UpdateLogProbeUi(ent.Owner, args.ComputerUid, ent.Comp);
    [SubscribeLocalEvent]
    private void OnLogProbeActivated(Entity<LogProbeProgramComponent> ent, ref ProgramActivatedEvent args) => UpdateLogProbeUi(ent.Owner, args.ComputerUid, ent.Comp);

    [SubscribeLocalEvent]
    private void OnLogProbeInteract(Entity<LogProbeProgramComponent> ent, ref ProgramRelayedEvent<AfterInteractEvent> relayed)
    {
        if (relayed.Args.Handled || !relayed.Args.CanReach || relayed.Args.Target is not { } target)
            return;

        if (!TryComp<AccessReaderComponent>(target, out var reader))
            return;

        if (!_fileSystem.TryFindFileSystem(relayed.ComputerUid, out var driveUid, out var fs))
            return;

        ent.Comp.EntityName = Name(target);

        var db = new DatabaseVirtualFile(new Dictionary<string, string> { ["__entity"] = ent.Comp.EntityName })
        {
            Name = "logprobe",
            Extension = "db",
            Directory = "/logs/",
            TableName = "access_logs"
        };

        var idx = 0;
        foreach (var rec in reader.AccessLog)
            db.SetEntry($"log_{idx++}", $"{rec.AccessTime.Ticks}\t{rec.Accessor}");
        db.Size = Math.Max(64, db.Data.Count * 48);
        _fileSystem.TryWriteFile(driveUid.Value, db, fs);

        _audio.PlayPvs(ent.Comp.SoundScan, target);
        _popup.PopupEntity(Loc.GetString("log-probe-scan", ("device", target)), target, relayed.Args.User);
        relayed.Args.Handled = true;

        UpdateLogProbeUi(ent.Owner, relayed.ComputerUid, ent.Comp);
    }

    private void OnLogProbePrint(Entity<LogProbeProgramComponent> ent, ref LogProbePrintMessage args)
    {
        if (_timing.CurTime < ent.Comp.NextPrintAllowed || string.IsNullOrEmpty(ent.Comp.EntityName))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out _))
            return;

        ent.Comp.NextPrintAllowed = _timing.CurTime + ent.Comp.PrintCooldown;

        var spawnHost = _computerQuery.TryComp(compUid, out var cComp) && cComp.HostMachine is { } hm ? hm : compUid;
        var paper = Spawn(ent.Comp.PaperPrototype, _transform.GetMapCoordinates(spawnHost));
        _label.Label(paper, ent.Comp.EntityName);
        _audio.PlayPvs(ent.Comp.PrintSound, paper);
        if (Exists(args.Actor) && _interaction.InRangeUnobstructed(args.Actor, spawnHost))
            _hands.PickupOrDrop(args.Actor, paper, checkActionBlocker: false);

        var logs = ReadLogProbeEntries(compUid);
        var lines = new List<string> { $"Access Logs: {ent.Comp.EntityName}" };
        for (var i = 0; i < logs.Count; i++)
            lines.Add($"{i + 1}. [{TimeSpan.FromSeconds(Math.Truncate(logs[i].Time.TotalSeconds))}] {logs[i].Accessor}");
        _paper.SetContent(paper, string.Join("\n", lines));
    }

    private List<PulledAccessLog> ReadLogProbeEntries(EntityUid compUid)
    {
        var list = new List<PulledAccessLog>();
        if (_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs) &&
            _fileSystem.TryGetFile<DatabaseVirtualFile>(driveUid.Value, LogProbeProgramComponent.CacheFilePath, out var db, fs))
        {
            foreach (var (k, v) in db.Data)
            {
                if (!k.StartsWith("log_"))
                    continue;
                var cols = v.Split('\t', 2);
                if (cols.Length == 2 && long.TryParse(cols[0], out var ticks))
                    list.Add(new PulledAccessLog(TimeSpan.FromTicks(ticks), cols[1]));
            }
        }
        list.Reverse();
        return list;
    }

    private void UpdateLogProbeUi(EntityUid progUid, EntityUid compUid, LogProbeProgramComponent comp)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        var entityName = comp.EntityName;
        if (string.IsNullOrEmpty(entityName) &&
            _fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs) &&
            _fileSystem.TryGetFile<DatabaseVirtualFile>(driveUid.Value, LogProbeProgramComponent.CacheFilePath, out var db, fs) &&
            db.Data.TryGetValue("__entity", out var savedName))
        {
            entityName = savedName;
        }

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
            _ui.SetUiState(progUid, ProgramUiKey.Key, new LogProbeUiState(entityName, ReadLogProbeEntries(compUid)));
    }

    // =========================================================================
    // MEDTEK & ASTRONAV
    // =========================================================================

    [SubscribeLocalEvent]
    private void OnMedTekStartup(Entity<MedTekProgramComponent> ent, ref ProgramStartupEvent args)
    {
        UpdateMedTekState(ent.Owner, args.ComputerUid);
    }

    [SubscribeLocalEvent]
    private void OnMedTekActivated(Entity<MedTekProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdateMedTekState(ent.Owner, args.ComputerUid);
    }

    [SubscribeLocalEvent]
    private void OnMedTekHardwareChanged(Entity<MedTekProgramComponent> ent, ref ComputerHardwareChangedEvent args)
    {
        UpdateMedTekState(ent.Owner, args.ComputerUid);
    }

    [SubscribeLocalEvent]
    private void OnMedTekTerminated(Entity<MedTekProgramComponent> ent, ref ProgramTerminatedEvent args)
    {
        var target = _computerQuery.TryComp(args.ComputerUid, out var comp) && comp.HostMachine is { } hm ? hm : args.ComputerUid;
        RemComp<HealthAnalyzerComponent>(target);
    }

    private void UpdateMedTekState(EntityUid progUid, EntityUid compUid)
    {
        var target = _computerQuery.TryComp(compUid, out var comp) && comp.HostMachine is { } hm ? hm : compUid;
        var hasScanner = TryComp<ComputerStatsComponent>(compUid, out var stats) && stats.HasModuleSink(ComputerDevicePorts.SinkModuleHealthScanner);

        if (hasScanner)
        {
            EnsureComp<HealthAnalyzerComponent>(target);
            if (_ui.HasUi(progUid, ProgramUiKey.Key))
                _ui.SetUiState(progUid, ProgramUiKey.Key, new UtilityProgramUiState("MedTek Scanner", "Health scanner module active on host device.", "ACTIVE"));
        }
        else
        {
            RemComp<HealthAnalyzerComponent>(target);
            if (_ui.HasUi(progUid, ProgramUiKey.Key))
                _ui.SetUiState(progUid, ProgramUiKey.Key, new UtilityProgramUiState("MedTek Scanner", "Health scanner module required. Install a Health Scanner Module in the device's sensor slot.", "MISSING HARDWARE"));
        }
    }

    [SubscribeLocalEvent]
    private void OnAstroNavStartup(Entity<AstroNavProgramComponent> ent, ref ProgramStartupEvent args)
    {
        var target = _computerQuery.TryComp(args.ComputerUid, out var comp) && comp.HostMachine is { } hm ? hm : args.ComputerUid;
        EnsureComp<HandheldGPSComponent>(target);
        if (_ui.HasUi(ent.Owner, ProgramUiKey.Key))
            _ui.SetUiState(ent.Owner, ProgramUiKey.Key, new UtilityProgramUiState("AstroNav GPS", "Handheld GPS transponder active on host device.", "ACTIVE"));
    }

    [SubscribeLocalEvent]
    private void OnAstroNavTerminated(Entity<AstroNavProgramComponent> ent, ref ProgramTerminatedEvent args)
    {
        var target = _computerQuery.TryComp(args.ComputerUid, out var comp) && comp.HostMachine is { } hm ? hm : args.ComputerUid;
        RemComp<HandheldGPSComponent>(target);
    }
}
