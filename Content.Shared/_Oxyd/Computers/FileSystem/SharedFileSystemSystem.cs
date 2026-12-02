using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Programs;
using Robust.Shared.Containers;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;

namespace Content.Shared._Oxyd.Computers.FileSystem;

public partial class SharedFileSystemSystem : EntitySystem
{
    [Dependency] private SharedContainerSystem _container = default!;
    [Dependency] private Robust.Shared.Timing.IGameTiming _timing = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private IComponentFactory _compFactory = default!;

    [Dependency] private EntityQuery<TransformComponent> _xformQuery = default!;
    [Dependency] private EntityQuery<MapGridComponent> _gridQuery = default!;
    [Dependency] private EntityQuery<MapComponent> _mapQuery = default!;

    public const string AppExtension = "nte";
    public const string OsExtension = "ntos";
    public const string BootConfigPath = "/sys/boot.cfg";
    private const string DefaultLogHeader = "=== NTOS 1.4™ SYSTEM AUDIT LOG ===\n----------------------------------------";
    private const int MaxLogEntries = 148;
    private const int MaxChangePropagationHops = 8;

    public static bool IsAppExecutable(VirtualFile file)
        => file is ProgramVirtualFile && file.Extension.Equals(AppExtension, StringComparison.OrdinalIgnoreCase);

    public static bool IsOsExecutable(VirtualFile file)
        => file is ProgramVirtualFile && file.Extension.Equals(OsExtension, StringComparison.OrdinalIgnoreCase);

    public static bool IsBootableExecutable(VirtualFile file)
        => IsOsExecutable(file) || IsAppExecutable(file);

    [SubscribeLocalEvent]
    private void OnStartup(Entity<FileSystemComponent> ent, ref ComponentStartup args)
    {
        InitializeFileTimestamps(ent.Owner, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnMapInit(Entity<FileSystemComponent> ent, ref MapInitEvent args)
    {
        InitializeFileTimestamps(ent.Owner, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnAfterState(Entity<FileSystemComponent> ent, ref AfterAutoHandleStateEvent args)
    {
        ent.Comp.UsedStorageBytes = ent.Comp.NetworkedHeaders.Sum(h => h.Size);
    }

    public static string NormalizePath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return "/";

        var cleaned = rawPath.Trim().Replace('\\', '/');
        var segments = cleaned.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>(segments.Length);
        foreach (var seg in segments)
        {
            if (seg == ".")
                continue;

            if (seg == "..")
            {
                if (stack.Count > 0)
                    stack.RemoveAt(stack.Count - 1);
                continue;
            }

            stack.Add(seg);
        }

        return stack.Count == 0 ? "/" : "/" + string.Join("/", stack);
    }

    public static string NormalizeDirectory(string rawDir)
    {
        var norm = NormalizePath(rawDir);
        return norm.EndsWith('/') ? norm : norm + "/";
    }

    private void SyncProgramFileMetadata(VirtualFile file)
    {
        if (file is ProgramVirtualFile pvf &&
            !string.IsNullOrWhiteSpace(pvf.ProgramId) &&
            _proto.TryIndex<EntityPrototype>(pvf.ProgramId, out var proto) &&
            proto.TryComp<ProgramComponent>(out var progComp, _compFactory))
        {
            pvf.RamUsageMb = Math.Max(1, progComp.RamUsageMb);
            pvf.CpuUsagePercent = Math.Max(0.5f, progComp.CpuUsagePercent);
            pvf.Extension = progComp.IsOperatingSystem ? OsExtension : AppExtension;
        }

        file.Size = file.CalculateRealSize(_proto, _compFactory);
    }

    private void InitializeFileTimestamps(EntityUid uid, FileSystemComponent comp)
    {
        if (comp.Files.Count == 0)
            return;

        var curTime = _timing.CurTime;
        foreach (var file in comp.Files.Values)
        {
            file.Directory = NormalizeDirectory(file.Directory);
            SyncProgramFileMetadata(file);

            if (file.LastModified == TimeSpan.Zero && curTime > TimeSpan.Zero)
                file.LastModified = curTime;
        }

        RecalculateStorageUsage(comp);
        UpdateNetworkedHeaders(uid, comp);
    }

    /// <summary>
    /// Encrypted or DRM/limited-use recipe blueprint files are hardware-locked to physical recipe disks
    /// and cannot be copied, transferred, uploaded, or duplicated onto computer hard drives.
    /// </summary>
    public bool IsCopyProtectedBlueprint(VirtualFile file)
    {
        return file is RecipeBlueprintFile bp &&
               (bp.IsEncrypted ||
                bp.DrmLocked ||
                bp.RemainingUses != null ||
                !string.IsNullOrWhiteSpace(bp.EncryptionKeyHash));
    }

    /// <summary>
    /// Refreshes storage usage, modification timestamp, networked headers, and change notifications
    /// after an in-place mutation of an existing file (such as decrementing recipe disk DRM uses).
    /// </summary>
    public void NotifyFileModified(EntityUid uid, string fullPath, FileSystemComponent? comp = null)
    {
        if (!Resolve(uid, ref comp))
            return;

        var normPath = NormalizePath(fullPath);
        if (comp.Files.TryGetValue(normPath, out var file))
        {
            SyncProgramFileMetadata(file);
            file.LastModified = _timing.CurTime;
        }

        RecalculateStorageUsage(comp);
        UpdateNetworkedHeaders(uid, comp);
        RaiseFileSystemChanged(uid, normPath);
    }

    public void RecalculateStorageUsage(FileSystemComponent comp)
    {
        if (comp.Files.Count > 0)
            comp.UsedStorageBytes = comp.Files.Values.Sum(f => f.Size);
        else
            comp.UsedStorageBytes = comp.NetworkedHeaders.Sum(h => h.Size);
    }

    public bool TryFindFileSystem(EntityUid entity, [NotNullWhen(true)] out EntityUid? driveUid, [NotNullWhen(true)] out FileSystemComponent? fsComp)
    {
        driveUid = null;
        fsComp = null;

        if (!Exists(entity))
            return false;

        // If passed a program entity, resolve via its parent computer first.
        if (TryComp<ProgramComponent>(entity, out var prog) &&
            prog.Computer is { } progComputer &&
            Exists(progComputer))
        {
            return TryFindFileSystem(progComputer, out driveUid, out fsComp);
        }

        // If passed a host device, resolve its encapsulated computer entity first.
        if (TryComp<EmbeddedComputerHostComponent>(entity, out var host) &&
            host.ComputerEntity is { } hostedComputer &&
            Exists(hostedComputer))
        {
            return TryFindFileSystem(hostedComputer, out driveUid, out fsComp);
        }

        // If passed a computer entity, only resolve its physically installed Hard Drive item entity.
        if (TryComp<OxydComputerComponent>(entity, out var comp))
        {
            if (comp.StorageWireCut)
                return false;

            if (TryComp<Hardware.ComputerStatsComponent>(entity, out var stats) &&
                stats.PrimaryDriveUid is { } cachedDrive &&
                Exists(cachedDrive) &&
                TryComp<FileSystemComponent>(cachedDrive, out fsComp))
            {
                driveUid = cachedDrive;
                return true;
            }

            if (TryComp<ModularComputerComponent>(entity, out var mod) && mod.InstalledParts.Count > 0)
            {
                foreach (var part in mod.InstalledParts)
                {
                    if (HasComp<ComputerHardDriveComponent>(part) && TryComp<FileSystemComponent>(part, out fsComp))
                    {
                        driveUid = part;
                        return true;
                    }
                }
            }

            if (_container.TryGetContainer(entity, ModularComputerComponent.ContainerHardware, out var hwContainer))
            {
                foreach (var part in hwContainer.ContainedEntities)
                {
                    if (HasComp<ComputerHardDriveComponent>(part) && TryComp<FileSystemComponent>(part, out fsComp))
                    {
                        driveUid = part;
                        return true;
                    }
                }
            }

            return false;
        }

        // Direct storage item (HDD, optical disk, standalone data drive).
        if (TryComp<FileSystemComponent>(entity, out fsComp))
        {
            driveUid = entity;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Returns the configured boot executable from /sys/boot.cfg if present and valid,
    /// otherwise prefers the first OS kernel (.ntos) or standalone app (.nte) on the drive.
    /// </summary>
    public bool TryGetFirstExecutable(
        EntityUid driveUid,
        [NotNullWhen(true)] out string? fullPath,
        [NotNullWhen(true)] out ProgramVirtualFile? execFile,
        FileSystemComponent? fs = null)
    {
        fullPath = null;
        execFile = null;

        if (!Resolve(driveUid, ref fs, false))
            return false;

        if (fs.Files.TryGetValue(BootConfigPath, out var cfgRaw) &&
            cfgRaw is TextVirtualFile cfgFile &&
            !string.IsNullOrWhiteSpace(cfgFile.TextContent))
        {
            var configuredPath = NormalizePath(cfgFile.TextContent.Trim().Split('\n')[0].Trim());
            if (fs.Files.TryGetValue(configuredPath, out var cfgTarget) &&
                cfgTarget is ProgramVirtualFile cfgProg &&
                IsBootableExecutable(cfgProg))
            {
                fullPath = configuredPath;
                execFile = cfgProg;
                return true;
            }
        }

        string? firstAppPath = null;
        ProgramVirtualFile? firstAppFile = null;

        foreach (var (path, file) in fs.Files)
        {
            if (file is not ProgramVirtualFile progFile)
                continue;

            if (IsOsExecutable(progFile))
            {
                fullPath = path;
                execFile = progFile;
                return true;
            }

            if (firstAppFile == null && IsAppExecutable(progFile))
            {
                firstAppPath = path;
                firstAppFile = progFile;
            }
        }

        if (firstAppPath != null && firstAppFile != null)
        {
            fullPath = firstAppPath;
            execFile = firstAppFile;
            return true;
        }

        return false;
    }

    public bool TryGetFile<T>(EntityUid uid, string fullPath, [NotNullWhen(true)] out T? file, FileSystemComponent? comp = null) where T : VirtualFile
    {
        file = null;
        if (!Resolve(uid, ref comp))
            return false;

        var normPath = NormalizePath(fullPath);
        if (comp.Files.TryGetValue(normPath, out var raw) && raw is T typed)
        {
            file = typed;
            return true;
        }

        return false;
    }

    public IEnumerable<T> GetFilesByType<T>(EntityUid uid, FileSystemComponent? comp = null) where T : VirtualFile
    {
        if (!Resolve(uid, ref comp))
            yield break;

        foreach (var file in comp.Files.Values)
        {
            if (file is T typed)
                yield return typed;
        }
    }

    public List<string> GetDirectories(FileSystemComponent comp)
    {
        var dirs = new HashSet<string> { "/" };
        foreach (var file in comp.Files.Values)
        {
            var dir = NormalizeDirectory(file.Directory);
            var parts = dir.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var accum = "/";
            foreach (var p in parts)
            {
                accum += p + "/";
                dirs.Add(accum);
            }
        }
        return dirs.OrderBy(d => d).ToList();
    }

    public List<FileHeader> GetHeadersInDirectory(FileSystemComponent comp, string directory)
    {
        var normDir = NormalizeDirectory(directory);
        var list = new List<FileHeader>();
        foreach (var file in comp.Files.Values)
        {
            var fileDir = NormalizeDirectory(file.Directory);
            if (fileDir == normDir)
            {
                list.Add(new FileHeader(
                    file.FullPath,
                    file.Name,
                    file.Extension,
                    file.Size,
                    file.FileTypeTag,
                    file.IsEncrypted,
                    file.IsReadOnly,
                    file.LastModified
                ));
            }
        }
        return list;
    }

    public virtual bool TryWriteFile(EntityUid uid, VirtualFile file, FileSystemComponent? comp = null)
    {
        if (!Resolve(uid, ref comp))
            return false;

        file.Directory = NormalizeDirectory(file.Directory);
        file.Name = (file.Name ?? string.Empty).Replace('/', '_').Replace('\\', '_').Replace("..", "_").Trim();
        file.Extension = (file.Extension ?? string.Empty).Replace('/', '_').Replace('\\', '_').Replace('.', '_').Trim();
        if (string.IsNullOrWhiteSpace(file.Name) || string.IsNullOrWhiteSpace(file.Extension))
            return false;

        if (file is RecipeBlueprintFile bp)
        {
            // Encrypted recipe files are a physical recipe-disk-only concept and cannot be stored on computer hard drives.
            if ((bp.IsEncrypted || !string.IsNullOrWhiteSpace(bp.EncryptionKeyHash)) &&
                HasComp<ComputerHardDriveComponent>(uid))
                return false;
        }

        SyncProgramFileMetadata(file);

        var fullPath = NormalizePath(file.FullPath);
        if (comp.Files.TryGetValue(fullPath, out var existing))
        {
            if (existing.IsReadOnly)
                return false;

            // Never allow a text/data write to corrupt an existing executable program file.
            if (existing is ProgramVirtualFile && file is not ProgramVirtualFile)
                return false;
        }

        // Prevent non-program writes into .nte or .ntos executables.
        if (file is not ProgramVirtualFile &&
            (file.Extension.Equals(AppExtension, StringComparison.OrdinalIgnoreCase) ||
             file.Extension.Equals(OsExtension, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var sizeDelta = file.Size - (existing?.Size ?? 0);
        if (comp.UsedStorageBytes + sizeDelta > comp.MaxStorageBytes)
            return false;

        file.LastModified = _timing.CurTime;
        comp.Files[fullPath] = file;
        RecalculateStorageUsage(comp);
        UpdateNetworkedHeaders(uid, comp);
        RaiseFileSystemChanged(uid, fullPath);
        return true;
    }

    public virtual bool TryDeleteFile(EntityUid uid, string fullPath, FileSystemComponent? comp = null)
    {
        if (!Resolve(uid, ref comp))
            return false;

        var normPath = NormalizePath(fullPath);
        if (!comp.Files.TryGetValue(normPath, out var file) || file.IsReadOnly)
            return false;

        if (comp.Files.Remove(normPath))
        {
            // Rebuild dictionary so subsequent insertions always append at the end instead of reusing freed slots.
            comp.Files = new Dictionary<string, VirtualFile>(comp.Files);
            RecalculateStorageUsage(comp);
            UpdateNetworkedHeaders(uid, comp);
            RaiseFileSystemChanged(uid, normPath);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Returns the 0-based position index of a file in the drive's ordered file table, or -1 if not found.
    /// </summary>
    public int GetFilePosition(FileSystemComponent comp, string fullPath)
    {
        var normPath = NormalizePath(fullPath);
        var idx = 0;
        foreach (var path in comp.Files.Keys)
        {
            if (path == normPath)
                return idx;
            idx++;
        }

        return -1;
    }

    /// <summary>
    /// Moves an existing file to the specified 0-based position in the drive's ordered file table.
    /// </summary>
    public bool TrySetFilePosition(EntityUid uid, string fullPath, int targetIndex, FileSystemComponent? comp = null)
    {
        if (!Resolve(uid, ref comp))
            return false;

        var normPath = NormalizePath(fullPath);
        if (!comp.Files.ContainsKey(normPath))
            return false;

        var ordered = comp.Files.ToList();
        var currentIndex = ordered.FindIndex(kv => kv.Key == normPath);
        if (currentIndex < 0)
            return false;

        var clampedTarget = Math.Clamp(targetIndex, 0, ordered.Count - 1);
        if (currentIndex == clampedTarget)
            return true;

        var entry = ordered[currentIndex];
        ordered.RemoveAt(currentIndex);
        ordered.Insert(clampedTarget, entry);

        var rebuilt = new Dictionary<string, VirtualFile>(ordered.Count);
        foreach (var kv in ordered)
            rebuilt[kv.Key] = kv.Value;

        comp.Files = rebuilt;
        UpdateNetworkedHeaders(uid, comp);
        RaiseFileSystemChanged(uid, normPath);
        return true;
    }

    /// <summary>
    /// Moves <paramref name="sourcePath"/> immediately before <paramref name="targetPath"/> in the drive's file table.
    /// </summary>
    public bool TryMoveFileBefore(EntityUid uid, string sourcePath, string targetPath, FileSystemComponent? comp = null)
    {
        if (!Resolve(uid, ref comp))
            return false;

        var normSrc = NormalizePath(sourcePath);
        var normDst = NormalizePath(targetPath);
        var srcIndex = GetFilePosition(comp, normSrc);
        var dstIndex = GetFilePosition(comp, normDst);
        if (srcIndex < 0 || dstIndex < 0)
            return false;

        if (srcIndex == dstIndex)
            return true;

        var newIndex = srcIndex < dstIndex ? dstIndex - 1 : dstIndex;
        return TrySetFilePosition(uid, normSrc, newIndex, comp);
    }

    /// <summary>
    /// Moves <paramref name="sourcePath"/> immediately after <paramref name="targetPath"/> in the drive's file table.
    /// </summary>
    public bool TryMoveFileAfter(EntityUid uid, string sourcePath, string targetPath, FileSystemComponent? comp = null)
    {
        if (!Resolve(uid, ref comp))
            return false;

        var normSrc = NormalizePath(sourcePath);
        var normDst = NormalizePath(targetPath);
        var srcIndex = GetFilePosition(comp, normSrc);
        var dstIndex = GetFilePosition(comp, normDst);
        if (srcIndex < 0 || dstIndex < 0)
            return false;

        if (srcIndex == dstIndex)
            return true;

        var newIndex = srcIndex < dstIndex ? dstIndex : dstIndex + 1;
        return TrySetFilePosition(uid, normSrc, newIndex, comp);
    }

    private void RaiseFileSystemChanged(EntityUid driveUid, string normPath)
    {
        var ev = new FileSystemChangedEvent(normPath, driveUid);
        RaiseLocalEvent(driveUid, ref ev, broadcast: false);

        var cur = driveUid;
        for (var i = 0; i < MaxChangePropagationHops; i++)
        {
            if (!Exists(cur) || !_container.IsEntityInContainer(cur) || !_xformQuery.TryComp(cur, out var xform))
                break;

            var parent = xform.ParentUid;
            if (!parent.IsValid() || !Exists(parent) || _gridQuery.HasComp(parent) || _mapQuery.HasComp(parent))
                break;

            RaiseLocalEvent(parent, ref ev, broadcast: false);
            cur = parent;
        }
    }

    protected void UpdateNetworkedHeaders(EntityUid uid, FileSystemComponent comp)
    {
        comp.NetworkedHeaders = comp.Files.Values.Select(f => new FileHeader(
            f.FullPath,
            f.Name,
            f.Extension,
            f.Size,
            f.FileTypeTag,
            f.IsEncrypted,
            f.IsReadOnly,
            f.LastModified
        )).ToList();
        Dirty(uid, comp);
    }

    public void LogSystemActivity(
        EntityUid uid,
        string sessionType,
        string command,
        string? fileName = null,
        string? packageName = null,
        string? extra = null,
        FileSystemComponent? comp = null)
    {
        if (!Resolve(uid, ref comp))
            return;

        var timeStr = _timing.CurTime.ToString(@"hh\:mm\:ss");

        var metaParts = new List<string>();
        if (!string.IsNullOrEmpty(fileName))
            metaParts.Add($"[FILE: {fileName}]");
        if (!string.IsNullOrEmpty(packageName))
            metaParts.Add($"[PACKAGE: {packageName}]");

        var metaStr = metaParts.Count > 0 ? " " + string.Join(" ", metaParts) : "";
        var extraStr = !string.IsNullOrEmpty(extra) ? $" -> {extra}" : "";

        var logEntry = $"[{timeStr}] [{sessionType}]{metaStr} {command}{extraStr}";

        if (!TryGetFile<TextVirtualFile>(uid, "/sys/system.log", out var logFile, comp))
        {
            logFile = new TextVirtualFile
            {
                Name = "system",
                Extension = "log",
                Directory = "/sys/",
                Size = 128,
                TextContent = DefaultLogHeader,
                IsReadOnly = false
            };
            comp.LogHeader = DefaultLogHeader;
            comp.LogEntries = new Queue<string>(MaxLogEntries);
        }

        if (comp.LogEntries == null || comp.LogHeader == null)
        {
            var text = logFile.TextContent;
            var queue = new Queue<string>(MaxLogEntries);
            var body = string.Empty;

            if (text.StartsWith(DefaultLogHeader, StringComparison.Ordinal))
            {
                comp.LogHeader = DefaultLogHeader;
                body = text.Length > DefaultLogHeader.Length ? text.Substring(DefaultLogHeader.Length) : string.Empty;
            }
            else
            {
                var firstNl = text.IndexOf('\n');
                var secondNl = firstNl >= 0 ? text.IndexOf('\n', firstNl + 1) : -1;
                if (secondNl >= 0)
                {
                    comp.LogHeader = text.Substring(0, secondNl);
                    body = text.Substring(secondNl + 1);
                }
                else
                {
                    comp.LogHeader = DefaultLogHeader;
                    body = text;
                }
            }

            if (!string.IsNullOrWhiteSpace(body))
            {
                var existingLines = body.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                foreach (var line in existingLines)
                {
                    if (queue.Count >= MaxLogEntries)
                        queue.Dequeue();
                    queue.Enqueue(line);
                }
            }

            comp.LogEntries = queue;
        }

        while (comp.LogEntries.Count >= MaxLogEntries)
            comp.LogEntries.Dequeue();

        comp.LogEntries.Enqueue(logEntry);

        var sb = new StringBuilder(comp.LogHeader.Length + comp.LogEntries.Count * 96);
        sb.Append(comp.LogHeader);
        foreach (var entry in comp.LogEntries)
        {
            sb.Append('\n');
            sb.Append(entry);
        }

        logFile.TextContent = sb.ToString();
        TryWriteFile(uid, logFile, comp);
    }
}

[ByRefEvent]
public readonly record struct FileSystemChangedEvent(string Path, EntityUid DriveUid = default);
