using System.Linq;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Programs;

namespace Content.Server._Oxyd.Computers.Programs;

public sealed partial class TerminalSystem
{
    private void AppendProcessList(EntityUid compUid, TerminalProgramComponent comp, string guid)
    {
        if (!_computerQuery.TryComp(compUid, out var oxyd))
            return;

        var viewed = oxyd.ActiveProgram ?? oxyd.BootProgram;
        comp.History.Add($"Processes on [{guid}] ({oxyd.RunningPrograms.Count}):");
        foreach (var pUid in oxyd.RunningPrograms)
        {
            if (!TryComp<ProgramComponent>(pUid, out var p))
                continue;
            var flags = (p.IsBootProgram ? " [BOOT]" : "") + (pUid == viewed ? " [VIEW]" : "");
            comp.History.Add($"  {pUid.Id,-5} {p.Title,-20} {p.RamUsageMb,3}QB{flags,-15} {p.ExecutablePath}");
        }
    }

    private void HandleViewCommand(EntityUid targetCompUid, TerminalProgramComponent comp, string[] args, EntityUid actor)
    {
        if (!_computerQuery.TryComp(targetCompUid, out var oxyd))
        {
            comp.History.Add("view: Computer unavailable.");
            return;
        }

        var current = oxyd.ActiveProgram ?? oxyd.BootProgram;
        if (args.Length == 0)
        {
            var curTitle = current is { } curUid && TryComp<ProgramComponent>(curUid, out var curProg)
                ? $"{curProg.Title} (PID {curUid.Id}, {curProg.ExecutablePath})"
                : "(none)";
            comp.History.Add($"Current view: {curTitle}");
            AppendProcessList(targetCompUid, comp, _guid.GetGuid(targetCompUid));
            comp.History.Add("Usage: view <app|pid|boot>");
            return;
        }

        var query = string.Join(" ", args).Trim();
        EntityUid matched = EntityUid.Invalid;

        if ((query.Equals("boot", StringComparison.OrdinalIgnoreCase) ||
             query.Equals("default", StringComparison.OrdinalIgnoreCase)) &&
            oxyd.BootProgram is { } bootUid &&
            Exists(bootUid))
        {
            matched = bootUid;
        }
        else if (int.TryParse(query, out var pid))
        {
            matched = oxyd.RunningPrograms.FirstOrDefault(p => p.Id == pid);
        }
        else
        {
            var normalizedBin = query.StartsWith("/", StringComparison.Ordinal)
                ? query
                : query.EndsWith(".nte", StringComparison.OrdinalIgnoreCase)
                    ? $"/bin/{query}"
                    : $"/bin/{query}.nte";

            foreach (var pUid in oxyd.RunningPrograms)
            {
                if (!TryComp<ProgramComponent>(pUid, out var p))
                    continue;

                var fileName = p.ExecutablePath.Contains('/')
                    ? p.ExecutablePath[(p.ExecutablePath.LastIndexOf('/') + 1)..]
                    : p.ExecutablePath;
                var stem = fileName.EndsWith(".nte", StringComparison.OrdinalIgnoreCase)
                    ? fileName[..^4]
                    : fileName;

                if (p.ExecutablePath.Equals(query, StringComparison.OrdinalIgnoreCase) ||
                    p.ExecutablePath.Equals(normalizedBin, StringComparison.OrdinalIgnoreCase) ||
                    fileName.Equals(query, StringComparison.OrdinalIgnoreCase) ||
                    stem.Equals(query, StringComparison.OrdinalIgnoreCase) ||
                    p.Title.Equals(query, StringComparison.OrdinalIgnoreCase))
                {
                    matched = pUid;
                    break;
                }
            }

            if (!matched.IsValid())
            {
                foreach (var pUid in oxyd.RunningPrograms)
                {
                    if (!TryComp<ProgramComponent>(pUid, out var p))
                        continue;

                    if (p.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        p.ExecutablePath.Contains(query, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = pUid;
                        break;
                    }
                }
            }
        }

        if (!matched.IsValid() || !TryComp<ProgramComponent>(matched, out var matchedProg))
        {
            comp.History.Add($"view: No running program matching '{query}'. Run 'ps' to list active PIDs.");
            return;
        }

        if (_computer.SwitchActiveProgram(targetCompUid, matched, oxyd, actor))
            comp.History.Add($"Screen view set to '{matchedProg.Title}' (PID {matched.Id}, {matchedProg.ExecutablePath}).");
        else
            comp.History.Add($"view: Failed to switch display to '{query}'.");
    }

    private void AppendHardwareMetrics(EntityUid compUid, TerminalProgramComponent comp, string guid)
    {
        var s = CompOrNull<ComputerStatsComponent>(compUid);
        if (s == null)
        {
            comp.History.Add("Hardware telemetry unavailable.");
            return;
        }

        comp.History.Add($"Hardware Telemetry [{guid}]:");
        comp.History.Add($"  CPU: {(s.HasCpu ? $"{s.CpuFrequencyMhz} MHz (load {s.CurrentCpuLoadPercent:0.#}%, {s.UsedCpuUnits:0.#}/{s.CpuCapacity:0} units)" : "NONE")}");
        comp.History.Add($"  RAM: {s.UsedRamMb} / {s.RamMb} QB");
        comp.History.Add($"  HDD: {ComputerSizeFormat.FormatStorageQb(s.UsedStorageBytes)} / {ComputerSizeFormat.FormatStorageQb(s.StorageBytes)} ({(s.HasHardDrive ? "ONLINE" : "MISSING")})");
        comp.History.Add($"  NIC: {(s.HasNetworkCard ? $"DL={ComputerSizeFormat.FormatRateQb(s.NetworkBandwidthBps)} UL={ComputerSizeFormat.FormatRateQb(s.NetworkUploadBandwidthBps)}" : "NONE")}");
    }

    private static string NormalizeDir(string current, string target)
    {
        if (string.IsNullOrWhiteSpace(target) || target == "/")
            return "/";
        if (target == "~")
            return "/notes/";
        var combined = target.StartsWith('/') ? target : $"{current.TrimEnd('/')}/{target}";
        var segments = combined.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>();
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
        var result = stack.Count == 0 ? "/" : "/" + string.Join('/', stack) + "/";
        return result.Length > MaxDirectoryLength ? "/" : result;
    }

    private static string ResolvePath(string currentDir, string path)
    {
        var combined = path.StartsWith('/')
            ? path
            : (currentDir == "/" ? "/" + path : $"{currentDir.TrimEnd('/')}/{path}");
        return SharedFileSystemSystem.NormalizePath(combined);
    }

    private static string BuildPrompt(string localGuid, TerminalProgramComponent comp)
    {
        if (comp.ConnectedRemoteGuid != null)
        {
            if (comp.SshLocalMode)
                return $"[LOCAL {localGuid}]$ ";
            if (comp.IsPhysicalLink)
                return $"[JTAG:{comp.ConnectedRemoteGuid}:{comp.RemoteDirectory}]$ ";
            return $"{comp.ConnectedRemoteUser ?? "admin"}@{comp.ConnectedRemoteGuid}:{comp.RemoteDirectory}$ ";
        }
        return $"[{localGuid}:{comp.CurrentDirectory}]$ ";
    }
}
