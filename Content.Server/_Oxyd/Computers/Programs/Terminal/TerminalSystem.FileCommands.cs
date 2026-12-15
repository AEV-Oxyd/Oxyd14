using System.Linq;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Access;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers.Programs;

public sealed partial class TerminalSystem
{
    private void AppendDirectoryListing(EntityUid compUid, string dir, TerminalProgramComponent comp)
    {
        if (!_fileSystem.TryFindFileSystem(compUid, out _, out var fs))
        {
            comp.History.Add("No hard drive installed.");
            return;
        }

        var normDir = dir.TrimEnd('/');
        var matches = fs.Files
            .Where(kv => dir == "/" || kv.Value.Directory.TrimEnd('/').Equals(normDir, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 0)
        {
            comp.History.Add($"(empty directory: {dir})");
            return;
        }

        foreach (var (path, f) in matches)
            comp.History.Add($"  {path,-28} {f.Size,6} B  [{f.LastModified:hh\\:mm\\:ss}]{(f.IsReadOnly ? " [RO]" : "")}");
    }

    private void AppendCatFile(EntityUid compUid, string path, TerminalProgramComponent comp)
    {
        if (!_fileSystem.TryFindFileSystem(compUid, out _, out var fs) || !fs.Files.TryGetValue(path, out var file))
        {
            comp.History.Add($"cat: {path}: No such file.");
            return;
        }

        var rendered = file.ToCatString(compUid, maxEntries: 20);
        if (string.IsNullOrEmpty(rendered))
            return;

        foreach (var line in rendered.Split('\n'))
            comp.History.Add(line);
    }

    private bool CanModifyProtectedFile(EntityUid targetCompUid, EntityUid authCompUid, EntityUid actor, string path, VirtualFile? existing)
    {
        var isProtected = path.StartsWith("/sys/", StringComparison.OrdinalIgnoreCase) || (existing?.IsReadOnly == true);
        if (!isProtected)
            return true;

        return _computer.IsJailbrokenOs(targetCompUid) ||
               _computer.IsJailbrokenOs(authCompUid) ||
               _computer.HasAnyAccessTag(authCompUid, actor, new[] { new ProtoId<AccessLevelPrototype>("SystemAdmin") }, out _, includeSystemAdmin: true);
    }

    private void WriteTextFileCmd(EntityUid targetCompUid, EntityUid authCompUid, string path, string text, TerminalProgramComponent comp, EntityUid actor)
    {
        if (!_fileSystem.TryFindFileSystem(targetCompUid, out var driveUid, out var fs))
        {
            comp.History.Add("write: No hard drive installed.");
            return;
        }

        fs.Files.TryGetValue(path, out var existing);
        if (!CanModifyProtectedFile(targetCompUid, authCompUid, actor, path, existing))
        {
            comp.History.Add($"write: Permission denied modifying '{path}' (requires System Administrator access or Jailbroken OS).");
            return;
        }

        if (existing is { } rawExisting && rawExisting is not TextVirtualFile)
        {
            comp.History.Add($"write: '{path}' is not a text file.");
            return;
        }

        var idx = path.LastIndexOf('/');
        var dir = idx >= 0 ? path[..(idx + 1)] : "/";
        var fullName = idx >= 0 ? path[(idx + 1)..] : path;
        var dot = fullName.LastIndexOf('.');
        var name = dot > 0 ? fullName[..dot] : fullName;
        var ext = dot > 0 ? fullName[(dot + 1)..] : "txt";

        var preserveRo = existing?.IsReadOnly == true && !path.Equals("/sys/system.log", StringComparison.OrdinalIgnoreCase);
        if (existing != null)
            existing.IsReadOnly = false;

        var newFile = new TextVirtualFile
        {
            Name = name,
            Extension = ext,
            Directory = dir,
            TextContent = text,
            Size = Math.Max(32, text.Length),
            IsReadOnly = preserveRo
        };

        var ok = _fileSystem.TryWriteFile(driveUid.Value, newFile, fs);
        if (ok && path.Equals("/sys/system.log", StringComparison.OrdinalIgnoreCase))
        {
            fs.LogEntries = null;
            fs.LogHeader = null;
        }

        comp.History.Add(ok ? $"Wrote {path}." : "write: Failed (read-only or full).");
    }

    private void DeleteFileCmd(EntityUid targetCompUid, EntityUid authCompUid, string path, TerminalProgramComponent comp, EntityUid actor)
    {
        if (!_fileSystem.TryFindFileSystem(targetCompUid, out var driveUid, out var fs))
        {
            comp.History.Add($"rm: Failed to delete '{path}' (no hard drive).");
            return;
        }

        fs.Files.TryGetValue(path, out var existing);
        if (!CanModifyProtectedFile(targetCompUid, authCompUid, actor, path, existing))
        {
            comp.History.Add($"rm: Permission denied deleting '{path}' (requires System Administrator access or Jailbroken OS).");
            return;
        }

        if (existing != null)
            existing.IsReadOnly = false;

        if (_fileSystem.TryDeleteFile(driveUid.Value, path, fs))
        {
            if (path.Equals("/sys/system.log", StringComparison.OrdinalIgnoreCase))
            {
                fs.LogEntries = null;
                fs.LogHeader = null;
            }
            comp.History.Add($"Deleted {path}.");
        }
        else
        {
            comp.History.Add($"rm: Failed to delete '{path}'.");
        }
    }

    private static string? ResolveExistingFilePath(FileSystemComponent fs, string curDir, string rawArg)
    {
        var curResolved = ResolvePath(curDir, rawArg);
        if (fs.Files.ContainsKey(curResolved))
            return curResolved;

        var rootResolved = ResolvePath("/", rawArg);
        if (fs.Files.ContainsKey(rootResolved))
            return rootResolved;

        if (!rawArg.Contains('/'))
        {
            foreach (var (path, file) in fs.Files)
            {
                var fullName = $"{file.Name}.{file.Extension}";
                if (fullName.Equals(rawArg, StringComparison.OrdinalIgnoreCase))
                    return path;
            }
        }

        return null;
    }

    private void HandleFilePositionCommand(
        EntityUid targetCompUid,
        EntityUid authCompUid,
        string[] args,
        string curDir,
        TerminalProgramComponent comp,
        EntityUid actor)
    {
        if (!_fileSystem.TryFindFileSystem(targetCompUid, out var driveUid, out var fs))
        {
            comp.History.Add("fpos: No hard drive installed.");
            return;
        }

        if (args.Length == 0)
        {
            if (fs.Files.Count == 0)
            {
                comp.History.Add("fpos: Hard drive is empty.");
                return;
            }

            var pos = 1;
            foreach (var (path, f) in fs.Files)
            {
                comp.History.Add($"  {pos,2}: {path,-28} {f.Size,6} B{(f.IsReadOnly ? " [RO]" : "")}");
                pos++;
            }

            comp.History.Add("Usage: fpos <file> <pos|top|bottom|up|down|before <target>|after <target>>");
            return;
        }

        var filePath = ResolveExistingFilePath(fs, curDir, args[0]);
        if (filePath == null)
        {
            comp.History.Add($"fpos: '{args[0]}': No such file.");
            return;
        }

        if (args.Length == 1)
        {
            var curIdx = _fileSystem.GetFilePosition(fs, filePath);
            comp.History.Add($"{filePath}: position {curIdx + 1}/{fs.Files.Count}.");
            return;
        }

        if (filePath.StartsWith("/sys/", StringComparison.OrdinalIgnoreCase) &&
            !CanModifyProtectedFile(targetCompUid, authCompUid, actor, filePath, fs.Files[filePath]))
        {
            comp.History.Add($"fpos: Permission denied reordering '{filePath}' (requires System Administrator access or Jailbroken OS).");
            return;
        }

        var op = args[1].ToLowerInvariant();
        bool ok;
        switch (op)
        {
            case "top":
            case "first":
                ok = _fileSystem.TrySetFilePosition(driveUid.Value, filePath, 0, fs);
                break;

            case "bottom":
            case "last":
                ok = _fileSystem.TrySetFilePosition(driveUid.Value, filePath, fs.Files.Count - 1, fs);
                break;

            case "up":
            {
                var curIdx = _fileSystem.GetFilePosition(fs, filePath);
                ok = _fileSystem.TrySetFilePosition(driveUid.Value, filePath, Math.Max(0, curIdx - 1), fs);
                break;
            }

            case "down":
            {
                var curIdx = _fileSystem.GetFilePosition(fs, filePath);
                ok = _fileSystem.TrySetFilePosition(driveUid.Value, filePath, Math.Min(fs.Files.Count - 1, curIdx + 1), fs);
                break;
            }

            case "before":
            case "above":
            {
                if (args.Length < 3)
                {
                    comp.History.Add("Usage: fpos <file> before <targetFile>");
                    return;
                }

                var targetPath = ResolveExistingFilePath(fs, curDir, args[2]);
                if (targetPath == null)
                {
                    comp.History.Add($"fpos: Target '{args[2]}': No such file.");
                    return;
                }

                ok = _fileSystem.TryMoveFileBefore(driveUid.Value, filePath, targetPath, fs);
                break;
            }

            case "after":
            case "below":
            {
                if (args.Length < 3)
                {
                    comp.History.Add("Usage: fpos <file> after <targetFile>");
                    return;
                }

                var targetPath = ResolveExistingFilePath(fs, curDir, args[2]);
                if (targetPath == null)
                {
                    comp.History.Add($"fpos: Target '{args[2]}': No such file.");
                    return;
                }

                ok = _fileSystem.TryMoveFileAfter(driveUid.Value, filePath, targetPath, fs);
                break;
            }

            default:
                if (!int.TryParse(args[1], out var pos1Based))
                {
                    comp.History.Add("Usage: fpos <file> <pos|top|bottom|up|down|before <target>|after <target>>");
                    return;
                }

                ok = _fileSystem.TrySetFilePosition(driveUid.Value, filePath, pos1Based - 1, fs);
                break;
        }

        if (ok)
        {
            var newIdx = _fileSystem.GetFilePosition(fs, filePath);
            comp.History.Add($"Moved '{filePath}' to position {newIdx + 1}/{fs.Files.Count}.");
        }
        else
        {
            comp.History.Add($"fpos: Failed to reorder '{filePath}'.");
        }
    }

    private static void ApplyDestinationPath(VirtualFile clone, string rawDest, string baseDir)
    {
        var resolvedDest = ResolvePath(baseDir, rawDest);
        if (rawDest.EndsWith('/') || resolvedDest == "/")
        {
            clone.Directory = SharedFileSystemSystem.NormalizeDirectory(resolvedDest);
            return;
        }

        var slash = resolvedDest.LastIndexOf('/');
        var destDir = slash >= 0 ? resolvedDest[..(slash + 1)] : "/";
        var destNameFull = slash >= 0 ? resolvedDest[(slash + 1)..] : resolvedDest;
        var dot = destNameFull.LastIndexOf('.');
        if (dot > 0)
        {
            clone.Directory = destDir;
            clone.Name = destNameFull[..dot];
            clone.Extension = destNameFull[(dot + 1)..];
        }
        else if (!string.IsNullOrWhiteSpace(destNameFull))
        {
            clone.Directory = destDir;
            clone.Name = destNameFull;
        }
    }

    private void HandleDiskCommand(
        EntityUid targetCompUid,
        EntityUid authCompUid,
        string[] args,
        string curDir,
        TerminalProgramComponent comp,
        EntityUid actor)
    {
        if (!_computer.TryGetInsertedDisk(targetCompUid, out var diskUid, out var diskFs, out var diskName))
        {
            comp.History.Add("disk: No data disk inserted.");
            return;
        }

        var sub = args.Length == 0 ? "ls" : args[0].ToLowerInvariant();
        switch (sub)
        {
            case "ls":
            case "dir":
            case "list":
            {
                var filterDir = args.Length > 1 ? SharedFileSystemSystem.NormalizeDirectory(args[1]) : "/";
                var normFilter = filterDir.TrimEnd('/');
                var matches = diskFs.Files
                    .Where(kv => filterDir == "/" || kv.Value.Directory.TrimEnd('/').Equals(normFilter, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                comp.History.Add($"Disk [{diskName}] ({diskFs.UsedStorageBytes}/{diskFs.MaxStorageBytes} B):");
                if (matches.Count == 0)
                {
                    comp.History.Add("  (empty)");
                    return;
                }

                foreach (var (path, f) in matches)
                    comp.History.Add($"  {path,-28} {f.Size,6} B{(f.IsReadOnly ? " [RO]" : "")}");
                break;
            }

            case "cat":
            {
                if (args.Length < 2)
                {
                    comp.History.Add("Usage: disk cat <file>");
                    return;
                }

                var diskPath = ResolveExistingFilePath(diskFs, "/", args[1]);
                if (diskPath == null || !diskFs.Files.TryGetValue(diskPath, out var diskFile))
                {
                    comp.History.Add($"disk cat: '{args[1]}': No such file on disk.");
                    return;
                }

                var rendered = diskFile.ToCatString(diskUid, maxEntries: 20);
                if (!string.IsNullOrEmpty(rendered))
                {
                    foreach (var line in rendered.Split('\n'))
                        comp.History.Add(line);
                }
                break;
            }

            case "pull":
            case "get":
            case "cp":
            {
                if (args.Length < 2)
                {
                    comp.History.Add("Usage: disk pull <diskFile> [hddDest]");
                    return;
                }

                if (!_fileSystem.TryFindFileSystem(targetCompUid, out var hddUid, out var hddFs))
                {
                    comp.History.Add("disk pull: No hard drive installed.");
                    return;
                }

                var srcPath = ResolveExistingFilePath(diskFs, "/", args[1]);
                if (srcPath == null || !diskFs.Files.TryGetValue(srcPath, out var srcFile))
                {
                    comp.History.Add($"disk pull: '{args[1]}': No such file on disk.");
                    return;
                }

                if (_fileSystem.IsCopyProtected(srcFile))
                {
                    comp.History.Add("disk pull: Cannot pull copy-protected file.");
                    return;
                }

                var clone = srcFile.Clone();
                clone.IsReadOnly = false;

                if (args.Length >= 3)
                    ApplyDestinationPath(clone, args[2], curDir);

                var destFullPath = SharedFileSystemSystem.NormalizePath(clone.FullPath);
                hddFs.Files.TryGetValue(destFullPath, out var existingHdd);
                if (!CanModifyProtectedFile(targetCompUid, authCompUid, actor, destFullPath, existingHdd))
                {
                    comp.History.Add($"disk pull: Permission denied writing '{destFullPath}' (requires System Administrator access or Jailbroken OS).");
                    return;
                }

                if (_fileSystem.TryWriteFile(hddUid.Value, clone, hddFs))
                {
                    _fileSystem.LogSystemActivity(hddUid.Value, "DISK-PULL", $"Pulled {srcPath} from {diskName}", fileName: destFullPath);
                    comp.History.Add($"Pulled '{srcPath}' from {diskName} -> '{destFullPath}'.");
                }
                else
                {
                    comp.History.Add($"disk pull: Failed to write '{destFullPath}' (hard drive full or read-only).");
                }
                break;
            }

            case "push":
            case "put":
            {
                if (args.Length < 2)
                {
                    comp.History.Add("Usage: disk push <hddFile> [diskDest]");
                    return;
                }

                if (!_fileSystem.TryFindFileSystem(targetCompUid, out _, out var hddFs))
                {
                    comp.History.Add("disk push: No hard drive installed.");
                    return;
                }

                var srcPath = ResolveExistingFilePath(hddFs, curDir, args[1]);
                if (srcPath == null || !hddFs.Files.TryGetValue(srcPath, out var srcFile))
                {
                    comp.History.Add($"disk push: '{args[1]}': No such file on hard drive.");
                    return;
                }

                if (_fileSystem.IsCopyProtected(srcFile))
                {
                    comp.History.Add("disk push: Cannot copy protected file.");
                    return;
                }

                var clone = srcFile.Clone();
                if (args.Length >= 3)
                    ApplyDestinationPath(clone, args[2], "/");

                var destFullPath = SharedFileSystemSystem.NormalizePath(clone.FullPath);
                if (_fileSystem.TryWriteFile(diskUid, clone, diskFs))
                    comp.History.Add($"Pushed '{srcPath}' -> {diskName}:'{destFullPath}'.");
                else
                    comp.History.Add($"disk push: Failed to write '{destFullPath}' (disk full or read-only).");
                break;
            }

            case "eject":
                if (_computer.TryEjectInsertedDisk(targetCompUid, actor, out var ejectMsg))
                    comp.History.Add(ejectMsg);
                else
                    comp.History.Add($"disk eject: {ejectMsg}");
                break;

            default:
                comp.History.Add("Usage: disk [ls [dir] | pull <diskFile> [hddDest] | push <hddFile> [diskDest] | cat <file> | eject]");
                break;
        }
    }

    private void HandleDownloadAccessCommand(
        EntityUid targetCompUid,
        EntityUid authCompUid,
        string[] args,
        TerminalProgramComponent comp,
        EntityUid actor)
    {
        if (!_dataServer.TryGetDataServer(targetCompUid, out var srv))
        {
            comp.History.Add("dlaccess: Target computer is not a DataServer.");
            return;
        }

        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "list";
        if (sub == "list")
        {
            var rules = _dataServer.GetAllDownloadAccessRules(srv.Owner);
            if (rules.Count == 0)
            {
                comp.History.Add("dlaccess: No download access restrictions configured.");
                return;
            }

            comp.History.Add("=== SERVER DOWNLOAD ACCESS RULES ===");
            foreach (var (path, tags) in rules.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                var summary = tags.Count == 0 ? "PUBLIC" : string.Join(", ", tags.Select(t => t.Id));
                comp.History.Add($"  {path} -> {summary}");
            }
            return;
        }

        if (!_computer.HasAnyAccessTag(authCompUid, actor, new[] { new ProtoId<AccessLevelPrototype>("SystemAdmin") }, out _, includeSystemAdmin: true))
        {
            comp.History.Add("dlaccess: Permission denied (SystemAdmin clearance required).");
            return;
        }

        if (sub == "clear" && args.Length >= 2)
        {
            var path = SharedFileSystemSystem.NormalizePath(args[1]);
            _dataServer.ClearDownloadAccessRule(srv.Owner, path);
            comp.History.Add($"dlaccess: Cleared download access restriction for '{path}' (now PUBLIC).");
            return;
        }

        if (sub == "set" && args.Length >= 3)
        {
            var path = SharedFileSystemSystem.NormalizePath(ComputerRateLimitSystem.Clamp(args[1], 192));
            var rawTags = ComputerRateLimitSystem.Clamp(args[2], 256)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var tags = new List<ProtoId<AccessLevelPrototype>>();
            foreach (var rawTag in rawTags)
            {
                if (!_proto.HasIndex<AccessLevelPrototype>(rawTag))
                {
                    comp.History.Add($"dlaccess: Unknown access level '{rawTag}'.");
                    return;
                }
                tags.Add(new ProtoId<AccessLevelPrototype>(rawTag));
            }
            _dataServer.SetDownloadAccessRule(srv.Owner, path, tags);
            comp.History.Add($"dlaccess: Set '{path}' -> {(tags.Count == 0 ? "PUBLIC" : string.Join(", ", tags.Select(t => t.Id)))}.");
            return;
        }

        if (sub == "add" && args.Length >= 3)
        {
            var path = SharedFileSystemSystem.NormalizePath(ComputerRateLimitSystem.Clamp(args[1], 192));
            var rawTag = ComputerRateLimitSystem.Clamp(args[2].Trim(), 64);
            if (!_proto.HasIndex<AccessLevelPrototype>(rawTag))
            {
                comp.History.Add($"dlaccess: Unknown access level '{rawTag}'.");
                return;
            }
            var tag = new ProtoId<AccessLevelPrototype>(rawTag);
            _dataServer.AddDownloadAccessTag(srv.Owner, path, tag);
            comp.History.Add($"dlaccess: Added '{tag.Id}' to '{path}'.");
            return;
        }

        if (sub == "remove" && args.Length >= 3)
        {
            var path = SharedFileSystemSystem.NormalizePath(ComputerRateLimitSystem.Clamp(args[1], 192));
            var rawTag = ComputerRateLimitSystem.Clamp(args[2].Trim(), 64);
            if (!_proto.HasIndex<AccessLevelPrototype>(rawTag))
            {
                comp.History.Add($"dlaccess: Unknown access level '{rawTag}'.");
                return;
            }
            var tag = new ProtoId<AccessLevelPrototype>(rawTag);
            var removed = _dataServer.RemoveDownloadAccessTag(srv.Owner, path, tag);
            comp.History.Add(removed
                ? $"dlaccess: Removed '{tag.Id}' from '{path}'."
                : $"dlaccess: Tag '{tag.Id}' not found on '{path}'.");
            return;
        }

        comp.History.Add("Usage: dlaccess <list|set <path> <Tag1,Tag2>|add <path> <Tag>|remove <path> <Tag>|clear <path>>");
    }
}
