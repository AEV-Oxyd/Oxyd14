using System.Linq;
using System.Text;
using Content.Server._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Interaction;
using Robust.Shared.Audio;

namespace Content.Server._Oxyd.Computers.Programs;

public sealed partial class StationAppsSystem
{
    // =========================================================================
    // NOTEKEEPER (.txt files on Hard Drive)
    // =========================================================================

    [SubscribeLocalEvent]
    private void OnNotekeeperStartup(Entity<NotekeeperProgramComponent> ent, ref ProgramStartupEvent args)
    {
        EnsureDefaultNote(args.ComputerUid);
        UpdateNotekeeperUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnNotekeeperActivated(Entity<NotekeeperProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdateNotekeeperUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnNotekeeperHardwareChanged(Entity<NotekeeperProgramComponent> ent, ref ComputerHardwareChangedEvent args)
    {
        UpdateNotekeeperUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnNotekeeperOsAuthChanged(Entity<NotekeeperProgramComponent> ent, ref ComputerOsAuthChangedEvent args)
    {
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid && compUid == args.ComputerUid)
            UpdateNotekeeperUi(ent.Owner, compUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnNotekeeperCardReaderChanged(Entity<NotekeeperProgramComponent> ent, ref ComputerCardReaderChangedEvent args)
    {
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid && compUid == args.ComputerUid)
            UpdateNotekeeperUi(ent.Owner, compUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnNotekeeperFileSystemChanged(Entity<NotekeeperProgramComponent> ent, ref FileSystemChangedEvent args)
    {
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
            UpdateNotekeeperUi(ent.Owner, compUid, ent.Comp);
    }

    private bool CanModifyNotekeeperFile(EntityUid compUid, EntityUid? actor, string normPath, VirtualFile? existing)
    {
        var isProtected = normPath.StartsWith("/sys/", StringComparison.OrdinalIgnoreCase) || (existing?.IsReadOnly == true);
        if (!isProtected)
            return true;

        return _computer.IsJailbrokenOs(compUid) ||
               _computer.HasAnyAccessTag(compUid, actor, new[] { SystemAdminAccess }, out _, includeSystemAdmin: true);
    }

    private void OnNotekeeperAction(Entity<NotekeeperProgramComponent> ent, ref NotekeeperActionMessage msg)
    {
        var nkRateKey = msg.Action is NotekeeperUiAction.CreateFile or NotekeeperUiAction.DeleteFile or NotekeeperUiAction.PrintFile
            ? ComputerRateLimitSystem.KeyEntityAction
            : ComputerRateLimitSystem.KeyGeneral;
        if (!_rateLimit.TryConsume(msg.Actor, nkRateKey))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, msg.Actor, out _))
            return;

        if (!_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs))
        {
            UpdateNotekeeperUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        var statusMessage = string.Empty;
        var toastSeverity = ComputerToastSeverity.Info;

        switch (msg.Action)
        {
            case NotekeeperUiAction.OpenFile:
                if (!string.IsNullOrWhiteSpace(msg.Path))
                {
                    var normOpen = SharedFileSystemSystem.NormalizePath(msg.Path);
                    if (fs.Files.TryGetValue(normOpen, out var opened) && opened is TextVirtualFile or DatabaseVirtualFile)
                        ent.Comp.CurrentFilePath = normOpen;
                }
                break;

            case NotekeeperUiAction.SaveFile:
            case NotekeeperUiAction.LiveDraftUpdate:
                var rawSaveTarget = string.IsNullOrWhiteSpace(msg.Path) ? ent.Comp.CurrentFilePath : msg.Path;
                if (!rawSaveTarget.Contains('/'))
                    rawSaveTarget = $"/notes/{rawSaveTarget}";
                var savePath = SharedFileSystemSystem.NormalizePath(rawSaveTarget);

                fs.Files.TryGetValue(savePath, out var existingToWrite);
                var isDbTarget = existingToWrite is DatabaseVirtualFile ||
                                 (existingToWrite == null && savePath.EndsWith(".db", StringComparison.OrdinalIgnoreCase));
                if (existingToWrite != null && existingToWrite is not TextVirtualFile && existingToWrite is not DatabaseVirtualFile)
                {
                    if (msg.Action == NotekeeperUiAction.SaveFile)
                    {
                        statusMessage = $"Cannot write '{savePath}': not a text or database file.";
                        toastSeverity = ComputerToastSeverity.Error;
                    }
                    break;
                }

                if (!CanModifyNotekeeperFile(compUid, msg.Actor, savePath, existingToWrite))
                {
                    if (msg.Action == NotekeeperUiAction.SaveFile)
                    {
                        statusMessage = $"Not authorized to modify '{savePath}' (requires System Administrator access or Jailbroken OS).";
                        toastSeverity = ComputerToastSeverity.Error;
                    }
                    break;
                }

                bool wrote;
                if (isDbTarget)
                {
                    var clampedDbContent = ComputerRateLimitSystem.Clamp(msg.Content, MaxDatabaseEditLength);
                    wrote = WriteDatabaseFileFromEditor(driveUid.Value, fs, savePath, existingToWrite as DatabaseVirtualFile, clampedDbContent);
                    if (wrote)
                    {
                        ent.Comp.CurrentFilePath = savePath;
                        if (msg.Action == NotekeeperUiAction.SaveFile)
                        {
                            statusMessage = $"Saved '{savePath}'.";
                            NotifyRecordDbEdited(compUid, savePath);
                        }
                    }
                    else if (msg.Action == NotekeeperUiAction.SaveFile)
                    {
                        statusMessage = $"Failed to save '{savePath}' (drive full or protected).";
                        toastSeverity = ComputerToastSeverity.Error;
                    }
                    break;
                }

                var isNewSystemLog = savePath.Equals("/sys/system.log", StringComparison.OrdinalIgnoreCase);
                var clampedSaveContent = ComputerRateLimitSystem.Clamp(msg.Content, SharedFileSystemSystem.MaxTextFileLength);
                wrote = WriteTextFileAnyExtension(driveUid.Value, fs, savePath, clampedSaveContent, preserveReadOnly: !isNewSystemLog && existingToWrite?.IsReadOnly == true);
                if (wrote)
                {
                    if (isNewSystemLog)
                    {
                        fs.LogEntries = null;
                        fs.LogHeader = null;
                    }
                    ent.Comp.CurrentFilePath = savePath;
                    if (msg.Action == NotekeeperUiAction.SaveFile)
                        statusMessage = $"Saved '{savePath}'.";
                }
                else if (msg.Action == NotekeeperUiAction.SaveFile)
                {
                    statusMessage = $"Failed to save '{savePath}' (drive full or protected).";
                    toastSeverity = ComputerToastSeverity.Error;
                }
                break;

            case NotekeeperUiAction.CreateFile:
                var rawName = string.IsNullOrWhiteSpace(msg.Path) ? $"note_{_timing.CurTime.Seconds:0}" : msg.Path.Trim();
                var cleanName = rawName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ? rawName[..^4] : rawName;
                cleanName = cleanName.Replace("/", "_").Replace("\\", "_").Replace("..", "_").Replace(" ", "_");
                var createPath = SharedFileSystemSystem.NormalizePath($"/notes/{cleanName}.txt");
                WriteTextNote(driveUid.Value, fs, createPath, ComputerRateLimitSystem.Clamp(msg.Content, SharedFileSystemSystem.MaxTextFileLength));
                ent.Comp.CurrentFilePath = createPath;
                break;

            case NotekeeperUiAction.DeleteFile:
                var delPath = SharedFileSystemSystem.NormalizePath(string.IsNullOrWhiteSpace(msg.Path) ? ent.Comp.CurrentFilePath : msg.Path);
                fs.Files.TryGetValue(delPath, out var existingToDelete);
                if (!CanModifyNotekeeperFile(compUid, msg.Actor, delPath, existingToDelete))
                {
                    statusMessage = $"Not authorized to delete '{delPath}' (requires System Administrator access or Jailbroken OS).";
                    toastSeverity = ComputerToastSeverity.Error;
                    break;
                }

                if (existingToDelete != null)
                    existingToDelete.IsReadOnly = false;

                if (_fileSystem.TryDeleteFile(driveUid.Value, delPath, fs))
                {
                    if (delPath.Equals("/sys/system.log", StringComparison.OrdinalIgnoreCase))
                    {
                        fs.LogEntries = null;
                        fs.LogHeader = null;
                    }
                    ent.Comp.CurrentFilePath = "/notes/shift_notes.txt";
                    statusMessage = $"Deleted '{delPath}'.";
                }
                else
                {
                    statusMessage = $"Failed to delete '{delPath}'.";
                    toastSeverity = ComputerToastSeverity.Error;
                }
                break;

            case NotekeeperUiAction.PrintFile:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyEntityAction))
                    return;

                var hasPrinter = TryComp<ComputerStatsComponent>(compUid, out var printStats) && printStats.HasModuleSink(ComputerDevicePorts.SinkModulePrinter);
                if (!hasPrinter)
                {
                    statusMessage = "Paper printer module required.";
                    break;
                }

                if (_timing.CurTime < ent.Comp.NextPrintAllowedAfter)
                {
                    statusMessage = "Printer busy — please wait.";
                    break;
                }

                var printPath = SharedFileSystemSystem.NormalizePath(string.IsNullOrWhiteSpace(msg.Path) ? ent.Comp.CurrentFilePath : msg.Path);
                var printContent = msg.Content;
                if (string.IsNullOrEmpty(printContent) && fs.Files.TryGetValue(printPath, out var existingNote))
                {
                    if (existingNote is TextVirtualFile noteVf)
                        printContent = noteVf.TextContent;
                    else if (existingNote is DatabaseVirtualFile dbVf)
                        printContent = FormatDatabaseForEditor(dbVf);
                }

                printContent = ComputerRateLimitSystem.Clamp(printContent, Math.Min(MaxPaperPrintContentLength, SharedFileSystemSystem.MaxTextFileLength));
                var rawLabel = printPath.Contains('/') ? printPath[(printPath.LastIndexOf('/') + 1)..] : printPath;
                var labelName = ComputerRateLimitSystem.Clamp(rawLabel, MaxPaperLabelLength);
                ent.Comp.NextPrintAllowedAfter = _timing.CurTime + ent.Comp.PrintDelay;

                var spawnHost = _computerQuery.TryComp(compUid, out var cComp) && cComp.HostMachine is { } hm ? hm : compUid;
                var paper = Spawn("Paper", Transform(spawnHost).Coordinates);
                _label.Label(paper, labelName);
                _paper.SetContent(paper, printContent);
                if (Exists(msg.Actor) && _interaction.InRangeUnobstructed(msg.Actor, spawnHost))
                    _hands.PickupOrDrop(msg.Actor, paper);
                _audio.PlayPvs(new SoundPathSpecifier("/Audio/Machines/printer.ogg"), spawnHost);
                statusMessage = $"Printed {labelName}.";
                break;
        }

        if (!string.IsNullOrWhiteSpace(statusMessage))
            _computer.SendProgramActionToast(ent.Owner, statusMessage, msg.Actor, toastSeverity);

        UpdateNotekeeperUi(ent.Owner, compUid, ent.Comp, statusMessage);
    }

    private void EnsureDefaultNote(EntityUid compUid)
    {
        if (!_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs))
            return;

        if (!fs.Files.Values.Any(f => f is TextVirtualFile))
            WriteTextNote(driveUid.Value, fs, "/notes/shift_notes.txt", "Station shift notes.");
    }

    private bool WriteTextFileAnyExtension(EntityUid driveUid, FileSystemComponent fs, string fullPath, string content, bool preserveReadOnly)
    {
        if (fs.Files.TryGetValue(fullPath, out var existing))
            existing.IsReadOnly = false;

        var idx = fullPath.LastIndexOf('/');
        var dir = idx >= 0 ? fullPath[..(idx + 1)] : "/notes/";
        var fullName = idx >= 0 ? fullPath[(idx + 1)..] : fullPath;
        var dot = fullName.LastIndexOf('.');
        var name = dot > 0 ? fullName[..dot] : fullName;
        var ext = dot > 0 ? fullName[(dot + 1)..] : "txt";

        return _fileSystem.TryWriteFile(driveUid, new TextVirtualFile
        {
            Name = name,
            Extension = ext,
            Directory = dir,
            TextContent = content,
            Size = Math.Max(32, content.Length),
            IsReadOnly = preserveReadOnly
        }, fs);
    }

    private void WriteTextNote(EntityUid driveUid, FileSystemComponent fs, string fullPath, string content)
    {
        var idx = fullPath.LastIndexOf('/');
        var dir = idx >= 0 ? fullPath[..(idx + 1)] : "/notes/";
        var filePart = idx >= 0 ? fullPath[(idx + 1)..] : fullPath;
        var baseName = filePart.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ? filePart[..^4] : filePart;

        _fileSystem.TryWriteFile(driveUid, new TextVirtualFile
        {
            Name = baseName,
            Extension = "txt",
            Directory = dir,
            TextContent = content,
            Size = Math.Max(32, content.Length)
        }, fs);
    }

    private static string FormatDatabaseForEditor(DatabaseVirtualFile db)
    {
        var sb = new StringBuilder();
        var ordered = db.Data
            .Where(kv => !kv.Key.Equals("__source_hash", StringComparison.Ordinal) &&
                         !kv.Key.Equals("__tampered", StringComparison.Ordinal))
            .OrderBy(kv => kv.Key.StartsWith("__", StringComparison.Ordinal) ? 0 : int.TryParse(kv.Key, out _) ? 1 : 2)
            .ThenBy(kv => int.TryParse(kv.Key, out var n) ? n : int.MaxValue)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal);

        var first = true;
        foreach (var (k, v) in ordered)
        {
            if (!first)
                sb.Append('\n');
            first = false;
            sb.Append(k).Append('=').Append(v.Replace("\t", " | "));
        }

        return sb.ToString();
    }

    private bool WriteDatabaseFileFromEditor(
        EntityUid driveUid,
        FileSystemComponent fs,
        string fullPath,
        DatabaseVirtualFile? existing,
        string editorText)
    {
        var parsed = new Dictionary<string, string>();
        if (existing != null && existing.Data.TryGetValue("__station", out var existingStation))
            parsed["__station"] = existingStation;

        var lines = (editorText ?? string.Empty).Replace("\r\n", "\n").Split('\n');
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                continue;

            var eqIdx = line.IndexOf('=');
            if (eqIdx <= 0)
                continue;

            var key = line[..eqIdx].Trim();
            if (string.IsNullOrEmpty(key) ||
                key.Equals("__source_hash", StringComparison.Ordinal) ||
                key.Equals("__tampered", StringComparison.Ordinal))
            {
                continue;
            }

            var val = line[(eqIdx + 1)..];
            if (val.Contains(" | ", StringComparison.Ordinal))
                val = val.Replace(" | ", "\t");
            parsed[key] = val;
        }

        if (fullPath.StartsWith("/records/", StringComparison.OrdinalIgnoreCase))
            parsed["__tampered"] = "1";

        var idx = fullPath.LastIndexOf('/');
        var dir = idx >= 0 ? fullPath[..(idx + 1)] : "/records/";
        var fullName = idx >= 0 ? fullPath[(idx + 1)..] : fullPath;
        var dot = fullName.LastIndexOf('.');
        var name = dot > 0 ? fullName[..dot] : fullName;
        var ext = dot > 0 ? fullName[(dot + 1)..] : "db";

        var db = new DatabaseVirtualFile(parsed)
        {
            Name = name,
            Extension = ext,
            Directory = dir,
            TableName = existing?.TableName ?? name,
            IsReadOnly = false
        };
        db.Size = db.CalculateRealSize(_proto);
        return _fileSystem.TryWriteFile(driveUid, db, fs);
    }

    private void NotifyRecordDbEdited(EntityUid serverCompUid, string savePath)
    {
        if (savePath.Equals(CrewManifestProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
            RefreshOpenCrewManifests(serverCompUid);
        else if (savePath.Equals(WantedListProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
            RefreshOpenWantedLists(serverCompUid);
        else if (savePath.Equals(StationRecordsProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
            _recordsPrograms.RefreshOpenStationRecords(serverCompUid);
        else if (savePath.Equals(CriminalRecordsProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
            _recordsPrograms.RefreshOpenCriminalRecords(serverCompUid);
    }

    private void UpdateNotekeeperUi(EntityUid progUid, EntityUid compUid, NotekeeperProgramComponent comp, string statusMessage = "")
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        var hasPrinter = TryComp<ComputerStatsComponent>(compUid, out var stats) && stats.HasModuleSink(ComputerDevicePorts.SinkModulePrinter);

        if (!_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs))
        {
            _ui.SetUiState(progUid, ProgramUiKey.Key, new NotekeeperUiState(
                false, string.Empty, "No Drive", string.Empty, new(), true, hasPrinter, statusMessage));
            return;
        }

        var files = fs.Files
            .Where(kv => kv.Value is TextVirtualFile or DatabaseVirtualFile)
            .Select(kv => kv.Key)
            .ToList();

        if (!files.Contains(comp.CurrentFilePath) && files.Count > 0)
            comp.CurrentFilePath = files[0];

        var content = string.Empty;
        var ro = false;
        if (fs.Files.TryGetValue(comp.CurrentFilePath, out var cur))
        {
            if (cur is TextVirtualFile tf)
            {
                var rawContent = tf.TextContent ?? string.Empty;
                if (rawContent.Length > SharedFileSystemSystem.MaxTextFileLength)
                {
                    // For logs keep the most recent tail; for regular text files keep the leading slice.
                    content = tf.Extension.Equals("log", StringComparison.OrdinalIgnoreCase)
                        ? rawContent[^SharedFileSystemSystem.MaxTextFileLength..]
                        : rawContent[..SharedFileSystemSystem.MaxTextFileLength];
                }
                else
                {
                    content = rawContent;
                }
                ro = tf.IsReadOnly;
            }
            else if (cur is DatabaseVirtualFile db)
            {
                var rawDb = FormatDatabaseForEditor(db);
                content = rawDb.Length > MaxDatabaseEditLength ? rawDb[..MaxDatabaseEditLength] : rawDb;
                ro = db.IsReadOnly;
            }
        }

        var fileName = comp.CurrentFilePath.Contains('/')
            ? comp.CurrentFilePath[(comp.CurrentFilePath.LastIndexOf('/') + 1)..]
            : comp.CurrentFilePath;

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
            _ui.SetUiState(progUid, ProgramUiKey.Key, new NotekeeperUiState(true, comp.CurrentFilePath, fileName, content, files, ro, hasPrinter, statusMessage));
    }

    // =========================================================================
    // NANOTASK (/tasks/tasks.tsk boot-resistant file on Hard Drive)
    // =========================================================================

    [SubscribeLocalEvent]
    private void OnNanoTaskStartup(Entity<NanoTaskProgramComponent> ent, ref ProgramStartupEvent args)
    {
        UpdateNanoTaskUi(ent.Owner, args.ComputerUid);
    }

    [SubscribeLocalEvent]
    private void OnNanoTaskActivated(Entity<NanoTaskProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdateNanoTaskUi(ent.Owner, args.ComputerUid);
    }

    [SubscribeLocalEvent]
    private void OnNanoTaskHardwareChanged(Entity<NanoTaskProgramComponent> ent, ref ComputerHardwareChangedEvent args)
    {
        UpdateNanoTaskUi(ent.Owner, args.ComputerUid);
    }

    [SubscribeLocalEvent]
    private void OnNanoTaskInteractUsing(Entity<NanoTaskProgramComponent> ent, ref ProgramRelayedEvent<InteractUsingEvent> relayed)
    {
        if (!TryComp<NanoTaskPrintedComponent>(relayed.Args.Used, out var printed) || printed.Task is not { } task)
            return;

        if (!_fileSystem.TryFindFileSystem(relayed.ComputerUid, out var driveUid, out var fs))
            return;

        var file = LoadOrCreateTasksFile(driveUid.Value, fs);
        file.Tasks.Add(new TaskEntryData
        {
            Id = file.NextId++,
            Description = task.Description,
            TaskIsFor = task.TaskIsFor,
            IsTaskDone = task.IsTaskDone,
            Priority = (byte) task.Priority
        });
        _fileSystem.TryWriteFile(driveUid.Value, file, fs);

        relayed.Args.Handled = true;
        QueueDel(relayed.Args.Used);
        UpdateNanoTaskUi(ent.Owner, relayed.ComputerUid);
    }

    private void OnNanoTaskAction(Entity<NanoTaskProgramComponent> ent, ref NanoTaskActionMessage msg)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, msg.Actor, out _))
            return;

        if (!_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs))
        {
            UpdateNanoTaskUi(ent.Owner, compUid);
            return;
        }

        var file = LoadOrCreateTasksFile(driveUid.Value, fs);
        var statusMessage = string.Empty;
        switch (msg.Payload)
        {
            case NanoTaskAddTask add when add.Item != null && add.Item.Validate():
                file.Tasks.Add(new TaskEntryData
                {
                    Id = file.NextId++,
                    Description = add.Item.Description,
                    TaskIsFor = add.Item.TaskIsFor,
                    IsTaskDone = add.Item.IsTaskDone,
                    Priority = (byte) add.Item.Priority
                });
                _fileSystem.TryWriteFile(driveUid.Value, file, fs);
                break;

            case NanoTaskUpdateTask upd when upd.Item?.Data != null && upd.Item.Data.Validate():
                var existing = file.Tasks.FirstOrDefault(t => t.Id == upd.Item.Id);
                if (existing != null)
                {
                    existing.Description = upd.Item.Data.Description;
                    existing.TaskIsFor = upd.Item.Data.TaskIsFor;
                    existing.IsTaskDone = upd.Item.Data.IsTaskDone;
                    existing.Priority = (byte) upd.Item.Data.Priority;
                    _fileSystem.TryWriteFile(driveUid.Value, file, fs);
                }
                break;

            case NanoTaskDeleteTask del:
                file.Tasks.RemoveAll(t => t.Id == del.Id);
                _fileSystem.TryWriteFile(driveUid.Value, file, fs);
                break;

            case NanoTaskPrintTask print when print.Item != null && print.Item.Validate():
                var hasPrinter = TryComp<ComputerStatsComponent>(compUid, out var printStats) && printStats.HasModuleSink(ComputerDevicePorts.SinkModulePrinter);
                if (!hasPrinter)
                {
                    statusMessage = "Paper printer module required.";
                    break;
                }

                if (_timing.CurTime < ent.Comp.NextPrintAllowedAfter)
                {
                    statusMessage = "Printer busy — please wait.";
                    break;
                }

                ent.Comp.NextPrintAllowedAfter = _timing.CurTime + ent.Comp.PrintDelay;

                var spawnHost = _computerQuery.TryComp(compUid, out var cComp) && cComp.HostMachine is { } hm ? hm : compUid;
                var paper = Spawn("PaperNanoTaskItem", Transform(spawnHost).Coordinates);
                if (Exists(msg.Actor) && _interaction.InRangeUnobstructed(msg.Actor, spawnHost))
                    _hands.PickupOrDrop(msg.Actor, paper);
                _audio.PlayPvs(new SoundPathSpecifier("/Audio/Machines/printer.ogg"), spawnHost);

                var printedComp = EnsureComp<NanoTaskPrintedComponent>(paper);
                printedComp.Task = print.Item.Clone();

                _paper.SetContent(paper, $"Task: {print.Item.Description}\nRequester: {print.Item.TaskIsFor}\nPriority: {print.Item.Priority}");
                statusMessage = "Task printed.";
                break;
        }

        UpdateNanoTaskUi(ent.Owner, compUid, statusMessage);
    }

    private TaskListVirtualFile LoadOrCreateTasksFile(EntityUid driveUid, FileSystemComponent fs)
    {
        if (_fileSystem.TryGetFile<TaskListVirtualFile>(driveUid, NanoTaskProgramComponent.DefaultTasksFilePath, out var existing, fs))
            return existing;

        var fresh = new TaskListVirtualFile
        {
            Name = "tasks",
            Extension = "tsk",
            Directory = "/tasks/",
            Size = 512
        };
        _fileSystem.TryWriteFile(driveUid, fresh, fs);
        return fresh;
    }

    private void UpdateNanoTaskUi(EntityUid progUid, EntityUid compUid, string statusMessage = "")
    {
        var hasPrinter = TryComp<ComputerStatsComponent>(compUid, out var stats) && stats.HasModuleSink(ComputerDevicePorts.SinkModulePrinter);
        if (!_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs))
        {
            if (_ui.HasUi(progUid, ProgramUiKey.Key))
                _ui.SetUiState(progUid, ProgramUiKey.Key, new NanoTaskUiState(false, new(), hasPrinter, statusMessage));
            return;
        }

        var file = LoadOrCreateTasksFile(driveUid.Value, fs);
        var items = file.Tasks.Select(t => new NanoTaskItemAndId(
            t.Id,
            new NanoTaskItem(t.Description, t.TaskIsFor, t.IsTaskDone, (NanoTaskPriority) t.Priority)))
            .ToList();

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
            _ui.SetUiState(progUid, ProgramUiKey.Key, new NanoTaskUiState(true, items, hasPrinter, statusMessage));
    }
}
