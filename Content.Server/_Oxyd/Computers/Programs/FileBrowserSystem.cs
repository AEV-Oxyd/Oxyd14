using System.Linq;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Interaction;
using Content.Shared.PDA;
using Robust.Shared.Containers;

namespace Content.Server._Oxyd.Computers.Programs;

public sealed partial class FileBrowserSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private SharedFileSystemSystem _fileSystem = default!;
    [Dependency] private SharedDeviceGuidSystem _guid = default!;
    [Dependency] private ItemSlotsSystem _itemSlots = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private SharedContainerSystem _container = default!;
    [Dependency] private SharedInteractionSystem _interaction = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;

    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<FileBrowserProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<FileBrowserActionMessage>(OnUiAction);
        });
    }

    [SubscribeLocalEvent]
    private void OnStartup(Entity<FileBrowserProgramComponent> ent, ref ProgramStartupEvent args)
    {
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnActivated(Entity<FileBrowserProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnDeviceLink(Entity<FileBrowserProgramComponent> ent, ref ProgramDeviceLinkReceivedEvent args)
    {
        UpdateUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnFileSystemChanged(Entity<FileBrowserProgramComponent> ent, ref FileSystemChangedEvent args)
    {
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
            UpdateUi(ent.Owner, compUid, ent.Comp);
    }

    private bool TryGetInsertedDisk(EntityUid compUid, out EntityUid diskUid, out FileSystemComponent? diskFs, out string diskName)
        => _computer.TryGetInsertedDisk(compUid, out diskUid, out diskFs, out diskName);

    private void OnUiAction(Entity<FileBrowserProgramComponent> ent, ref FileBrowserActionMessage args)
    {
        var fbRateKey = args.Action is FileBrowserAction.CreateFile or FileBrowserAction.DeleteFile or FileBrowserAction.CopyToDisk
            ? ComputerRateLimitSystem.KeyEntityAction
            : ComputerRateLimitSystem.KeyGeneral;
        if (!_rateLimit.TryConsume(args.Actor, fbRateKey))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out var blockReason))
        {
            ent.Comp.StatusMessage = blockReason;
            UpdateUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        _fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fsComp);
        var cleanPath = SharedFileSystemSystem.NormalizePath(ComputerRateLimitSystem.Clamp(args.Path, 192));

        switch (args.Action)
        {
            case FileBrowserAction.ChangeDirectory:
                var dir = string.IsNullOrWhiteSpace(args.Path)
                    ? "/"
                    : SharedFileSystemSystem.NormalizeDirectory(ComputerRateLimitSystem.Clamp(args.Path, SharedFileSystemSystem.MaxDirectoryLength));
                ent.Comp.CurrentDirectory = dir.Length <= SharedFileSystemSystem.MaxDirectoryLength ? dir : "/";
                ent.Comp.ViewedFilePath = null;
                break;

            case FileBrowserAction.ViewFile:
                ent.Comp.ViewedFilePath = cleanPath;
                ent.Comp.ViewedFileIsOnDisk = ent.Comp.CurrentDirectory == "/disk/";
                break;

            case FileBrowserAction.CloseView:
                ent.Comp.ViewedFilePath = null;
                break;

            case FileBrowserAction.DeleteFile:
                if (ent.Comp.CurrentDirectory == "/disk/" && TryGetInsertedDisk(compUid, out var delDisk, out var delDiskFs, out _))
                {
                    ent.Comp.StatusMessage = _fileSystem.TryDeleteFile(delDisk, cleanPath, delDiskFs)
                        ? $"Deleted disk file '{cleanPath}'."
                        : $"Cannot delete '{cleanPath}'.";
                }
                else if (driveUid != null && fsComp != null)
                {
                    ent.Comp.StatusMessage = _fileSystem.TryDeleteFile(driveUid.Value, cleanPath, fsComp)
                        ? $"Deleted '{cleanPath}'."
                        : $"Cannot delete '{cleanPath}' (read-only or missing).";
                }
                break;

            case FileBrowserAction.RunProgram:
                if (_computer.TryLaunchExecutable(compUid, cleanPath, out _, out var err, args.Actor))
                    ent.Comp.StatusMessage = $"Launched '{cleanPath}'.";
                else
                    ent.Comp.StatusMessage = err;
                break;

            case FileBrowserAction.CopyToDisk:
                if (driveUid != null && fsComp != null &&
                    _fileSystem.TryGetFile<VirtualFile>(driveUid.Value, cleanPath, out var srcFile, fsComp) &&
                    TryGetInsertedDisk(compUid, out var dstDisk, out var dstDiskFs, out _))
                {
                    if (_fileSystem.IsCopyProtected(srcFile))
                    {
                        ent.Comp.StatusMessage = "Cannot copy protected file — file is copy-protected.";
                        break;
                    }

                    var clone = srcFile.Clone();
                    clone.IsReadOnly = false;
                    ent.Comp.StatusMessage = _fileSystem.TryWriteFile(dstDisk, clone, dstDiskFs)
                        ? $"Copied '{cleanPath}' to disk."
                        : "Copy failed: Disk full or read-only.";
                }
                else
                {
                    ent.Comp.StatusMessage = "No writable data disk inserted.";
                }
                break;

            case FileBrowserAction.CopyToInternal:
                if (driveUid != null && fsComp != null &&
                    TryGetInsertedDisk(compUid, out var srcDisk, out var srcDiskFs, out _) &&
                    _fileSystem.TryGetFile<VirtualFile>(srcDisk, cleanPath, out var diskFile, srcDiskFs))
                {
                    if (_fileSystem.IsCopyProtected(diskFile))
                    {
                        ent.Comp.StatusMessage = "Cannot copy protected file — file is copy-protected.";
                        break;
                    }

                    var clone = diskFile.Clone();
                    clone.IsReadOnly = false;
                    ent.Comp.StatusMessage = _fileSystem.TryWriteFile(driveUid.Value, clone, fsComp)
                        ? $"Copied '{cleanPath}' to hard drive."
                        : "Copy failed: Hard drive full.";
                }
                else
                {
                    ent.Comp.StatusMessage = "Copy failed: Missing hard drive or file.";
                }
                break;

            case FileBrowserAction.CreateFile:
                if (driveUid != null && fsComp != null)
                {
                    var count = 1;
                    while (_fileSystem.TryGetFile<TextVirtualFile>(driveUid.Value, $"/notes/note_{count}.txt", out _, fsComp))
                        count++;

                    var newFile = new TextVirtualFile
                    {
                        Name = $"note_{count}",
                        Extension = "txt",
                        Directory = "/notes/",
                        TextContent = "Created in File Browser.",
                        Size = 128
                    };
                    ent.Comp.StatusMessage = _fileSystem.TryWriteFile(driveUid.Value, newFile, fsComp)
                        ? $"Created /notes/{newFile.Name}.txt"
                        : "Insufficient drive space.";
                }
                break;

            case FileBrowserAction.EjectDisk:
                if (TryComp<OxydComputerComponent>(compUid, out var oxyd) &&
                    oxyd.HostMachine is { } hostUid &&
                    TryComp<ItemSlotsComponent>(hostUid, out var hostSlots) &&
                    _itemSlots.TryGetSlot((hostUid, hostSlots), PdaComponent.PdaDiskSlotId, out var diskSlot))
                {
                    if (IsHeldOrWornByUser(hostUid, args.Actor) || _interaction.InRangeUnobstructed(args.Actor, hostUid))
                        _itemSlots.TryEjectToHands(hostUid, diskSlot, args.Actor);
                    else
                        _itemSlots.TryEject(hostUid, diskSlot, null, out _);
                }
                break;

            case FileBrowserAction.MoveFileUp:
            case FileBrowserAction.MoveFileDown:
                ent.Comp.StatusMessage = MoveFileInView(
                    compUid,
                    args.Actor,
                    cleanPath,
                    ent.Comp,
                    driveUid,
                    fsComp,
                    moveUp: args.Action == FileBrowserAction.MoveFileUp);
                break;
        }

        UpdateUi(ent.Owner, compUid, ent.Comp);
    }

    private string MoveFileInView(
        EntityUid compUid,
        EntityUid actor,
        string cleanPath,
        FileBrowserProgramComponent comp,
        EntityUid? hddDriveUid,
        FileSystemComponent? hddFs,
        bool moveUp)
    {
        EntityUid targetDrive;
        FileSystemComponent targetFs;
        if (comp.CurrentDirectory == "/disk/")
        {
            if (!TryGetInsertedDisk(compUid, out targetDrive, out var diskFs, out _) || diskFs == null)
                return "No disk inserted.";
            targetFs = diskFs;
        }
        else
        {
            if (hddDriveUid == null || hddFs == null)
                return "No hard drive available.";
            targetDrive = hddDriveUid.Value;
            targetFs = hddFs;
        }

        if (!targetFs.Files.ContainsKey(cleanPath))
            return $"File '{cleanPath}' not found.";

        if (cleanPath.StartsWith("/sys/", StringComparison.OrdinalIgnoreCase) &&
            !_computer.IsJailbrokenOs(compUid) &&
            !_computer.HasAnyAccessTag(compUid, actor, new[] { new Robust.Shared.Prototypes.ProtoId<Content.Shared.Access.AccessLevelPrototype>("SystemAdmin") }, out _, includeSystemAdmin: true))
        {
            return $"Permission denied reordering '{cleanPath}' (requires System Administrator access).";
        }

        var showAll = comp.CurrentDirectory == "/" || comp.CurrentDirectory == "/disk/";
        var curTrimmed = comp.CurrentDirectory.TrimEnd('/');
        var visibleKeys = new List<string>();
        foreach (var kv in targetFs.Files)
        {
            if (showAll || kv.Value.Directory.TrimEnd('/').Equals(curTrimmed, StringComparison.OrdinalIgnoreCase))
                visibleKeys.Add(kv.Key);
        }

        var idx = visibleKeys.IndexOf(cleanPath);
        if (idx < 0)
            return $"File '{cleanPath}' not found in directory.";

        var neighborIdx = moveUp ? idx - 1 : idx + 1;
        if (neighborIdx < 0 || neighborIdx >= visibleKeys.Count)
            return moveUp ? "Already at top." : "Already at bottom.";

        var neighborPath = visibleKeys[neighborIdx];
        var ok = moveUp
            ? _fileSystem.TryMoveFileBefore(targetDrive, cleanPath, neighborPath, targetFs)
            : _fileSystem.TryMoveFileAfter(targetDrive, cleanPath, neighborPath, targetFs);

        return ok
            ? $"Moved '{cleanPath}' {(moveUp ? "up" : "down")}."
            : $"Failed to reorder '{cleanPath}'.";
    }

    private bool IsHeldOrWornByUser(EntityUid entity, EntityUid user)
    {
        var current = entity;
        while (_container.TryGetContainingContainer((current, null), out var container))
        {
            if (container.Owner == user)
                return true;
            current = container.Owner;
        }

        return false;
    }

    public void UpdateUi(EntityUid progUid, EntityUid compUid, FileBrowserProgramComponent comp)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        var files = new List<FileBrowserItemDto>();
        var hasHdd = _fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fsComp);

        if (hasHdd && fsComp != null)
        {
            foreach (var f in fsComp.Files.Values)
            {
                int? uses = f is RecipeBlueprintFile bp ? bp.RemainingUses : null;
                var copyProt = _fileSystem.IsCopyProtected(f);
                files.Add(new FileBrowserItemDto(f.Name, f.Extension, f.Directory, f.Size, f.IsReadOnly, f.IsEncrypted, uses, isOnDisk: false, lastModified: f.LastModified, isCopyProtected: copyProt));
            }
        }

        var hasDisk = TryGetInsertedDisk(compUid, out var diskUid, out var diskFs, out var diskName);
        if (hasDisk && diskFs != null)
        {
            foreach (var f in diskFs.Files.Values)
            {
                int? uses = f is RecipeBlueprintFile bp ? bp.RemainingUses : null;
                var copyProt = _fileSystem.IsCopyProtected(f);
                files.Add(new FileBrowserItemDto(f.Name, f.Extension, f.Directory, f.Size, f.IsReadOnly, f.IsEncrypted, uses, isOnDisk: true, lastModified: f.LastModified, isCopyProtected: copyProt));
            }
        }

        string? viewedName = null;
        string? viewedContent = null;
        TimeSpan? viewedLastModified = null;
        if (!string.IsNullOrEmpty(comp.ViewedFilePath))
        {
            VirtualFile? targetFile = null;
            if (comp.ViewedFileIsOnDisk && diskFs != null)
                diskFs.Files.TryGetValue(comp.ViewedFilePath, out targetFile);
            else if (fsComp != null)
                fsComp.Files.TryGetValue(comp.ViewedFilePath, out targetFile);

            if (targetFile != null)
            {
                viewedName = $"{targetFile.Name}.{targetFile.Extension}";
                viewedContent = FormatFileContent(targetFile);
                viewedLastModified = targetFile.LastModified;
            }
        }

        var stats = CompOrNull<ComputerStatsComponent>(compUid);

        var state = new FileBrowserUiState(
            comp.CurrentDirectory,
            files,
            _guid.GetGuid(compUid),
            stats?.CurrentCpuLoadPercent ?? 0f,
            stats?.UsedRamMb ?? 0,
            stats?.RamMb ?? 0,
            fsComp?.UsedStorageBytes ?? 0,
            fsComp?.MaxStorageBytes ?? 0,
            stats?.NetworkBandwidthBps ?? 0,
            comp.StatusMessage,
            hasHdd,
            viewedName,
            viewedContent,
            comp.ViewedFileIsOnDisk,
            hasDisk,
            hasDisk ? diskName : null,
            diskFs?.UsedStorageBytes,
            diskFs?.MaxStorageBytes,
            viewedLastModified);

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
            _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }

    private static string FormatFileContent(VirtualFile f)
    {
        return f switch
        {
            ProgramVirtualFile pf => $"NTOS Application\nProgram Prototype: {pf.ProgramId}\nTitle: {pf.Title}\nSize: {ComputerSizeFormat.FormatStorageQb(pf.Size)}\nRAM Footprint: {pf.RamUsageMb} QB\nCPU Budget: {pf.CpuUsagePercent:0.#}%",
            RecipeBlueprintFile bf => $"Autolathe Blueprint (.lathe)\nRecipes ({bf.GetAllRecipes().Count()}): {string.Join(", ", bf.GetAllRecipes())}\nSize: {ComputerSizeFormat.FormatStorageQb(bf.Size)}\nCopy-Protected: {(bf.IsCopyProtected || bf.IsEncrypted || bf.DrmLocked || bf.RemainingUses != null ? "Yes" : "No")}\nRemaining Uses: {bf.RemainingUses?.ToString() ?? "Unlimited"}",
            DatabaseVirtualFile df => $"Database Table: {df.TableName}\nEntries: {df.Data.Count}\n{df.ToCatString()}",
            TaskListVirtualFile tk => $"NanoTask Checklist ({tk.Tasks.Count} items)\n{tk.ToCatString()}",
            AccessCodesVirtualFile acc => $"ID Access Codes (.acc)\n{acc.ToCatString()}",
            _ => f.ToCatString()
        };
    }
}
