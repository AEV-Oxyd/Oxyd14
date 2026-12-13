using System.Linq;
using Content.Server._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Access;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers.Programs;

public sealed partial class TerminalSystem
{
    private void HandleLocalCommand(EntityUid progUid, EntityUid compUid, TerminalProgramComponent comp, string input, EntityUid actor)
    {
        var parts = input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var cmd = parts[0].ToLowerInvariant();
        var localGuid = _guid.GetGuid(compUid);

        switch (cmd)
        {
            case "help":
                comp.History.Add("NTOS Local Commands:");
                comp.History.Add("  ls [dir] | cd <dir> | pwd       - Browse drive");
                comp.History.Add("  cat <f> | write <f> <txt> | rm  - Read, write, delete files");
                comp.History.Add("  fpos <file> <pos|up|down|...>   - Reorder files on drive");
                comp.History.Add("  disk [ls|pull|push|cat|eject]   - Access inserted disk");
                comp.History.Add("  run <f.nte> | ps | kill <id>    - Run/manage programs");
                comp.History.Add("  view [app|pid|boot] | boot <os> - Screen focus / switch OS");
                comp.History.Add("  hw | lock | reboot              - Hardware, lock, reboot");
                comp.History.Add("  devlink | apc | atmos | lathe | cryo | clone - DeviceLink control");
                comp.History.Add("  ifconfig | ping <guid> | scan   - Network diagnostics");
                comp.History.Add("  locate <guid|dns>               - Query GPS grid-local coordinates");
                comp.History.Add("  net [list|auto|<ssid> [pw]]     - Connect to wireless network");
                comp.History.Add("  netprobe | netquery | discoverable - Probe & visibility");
                comp.History.Add("  ssh <guid> | auth <guid> [...]  - Remote shell & ID auth");
                comp.History.Add("  passwd [pass] | keygen          - SSH password & key files");
                comp.History.Add("  switch | clear | exit           - Remote context / clear / exit");
                break;

            case "clear":
                comp.History.Clear();
                break;

            case "switch":
            case "remote":
                if (comp.ConnectedRemoteGuid != null)
                {
                    comp.SshLocalMode = false;
                    comp.History.Add($"Switched context to remote host [{comp.ConnectedRemoteGuid}].");
                }
                else
                {
                    comp.History.Add("No active SSH session.");
                }
                break;

            case "pwd":
                comp.History.Add(comp.CurrentDirectory);
                break;

            case "cd":
                comp.CurrentDirectory = NormalizeDir(comp.CurrentDirectory, parts.Length > 1 ? parts[1] : "/");
                break;

            case "ls":
                var dirFilter = parts.Length > 1 ? NormalizeDir(comp.CurrentDirectory, parts[1]) : comp.CurrentDirectory;
                AppendDirectoryListing(compUid, dirFilter, comp);
                break;

            case "cat" when parts.Length > 1:
                AppendCatFile(compUid, ResolvePath(comp.CurrentDirectory, parts[1]), comp);
                break;

            case "write" when parts.Length >= 3:
                WriteTextFileCmd(compUid, compUid, ResolvePath(comp.CurrentDirectory, parts[1]), string.Join(" ", parts.Skip(2)), comp, actor);
                break;

            case "rm" when parts.Length > 1:
                DeleteFileCmd(compUid, compUid, ResolvePath(comp.CurrentDirectory, parts[1]), comp, actor);
                break;

            case "fpos":
            case "order":
            case "mvpos":
                HandleFilePositionCommand(compUid, compUid, parts.Skip(1).ToArray(), comp.CurrentDirectory, comp, actor);
                break;

            case "disk":
                HandleDiskCommand(compUid, compUid, parts.Skip(1).ToArray(), comp.CurrentDirectory, comp, actor);
                break;

            case "pull":
                HandleDiskCommand(compUid, compUid, new[] { "pull" }.Concat(parts.Skip(1)).ToArray(), comp.CurrentDirectory, comp, actor);
                break;

            case "dlaccess":
                HandleDownloadAccessCommand(compUid, compUid, parts.Skip(1).ToArray(), comp, actor);
                break;

            case "ps":
            case "tasks":
                AppendProcessList(compUid, comp, localGuid);
                break;

            case "kill" when parts.Length > 1:
                if (int.TryParse(parts[1], out var pid) &&
                    _computerQuery.TryComp(compUid, out var kComp))
                {
                    var match = kComp.RunningPrograms.FirstOrDefault(p => p.Id == pid);
                    if (match.IsValid() && _computer.CloseProgram(compUid, match, kComp))
                        comp.History.Add($"Terminated PID {pid}.");
                    else
                        comp.History.Add($"Unable to terminate PID {pid} (boot process is protected).");
                }
                break;

            case "run" when parts.Length > 1:
                if (_computer.TryLaunchExecutable(compUid, parts[1], out var launched, out var runErr, actor))
                    comp.History.Add($"Started {parts[1]} (PID {launched.Value.Id}).");
                else
                    comp.History.Add($"exec: {runErr}");
                break;

            case "view":
            case "fg":
            case "show":
                HandleViewCommand(compUid, comp, parts.Skip(1).ToArray(), actor);
                break;

            case "reboot":
                _computer.RebootComputer(compUid);
                comp.History.Add("System rebooted.");
                break;

            case "lock":
                if (_computerQuery.TryComp(compUid, out var lockComp))
                {
                    if (!OxydComputerSystem.HasSoftwareLockConfigured(lockComp))
                    {
                        comp.History.Add("lock: No password, key, or ID access lock configured.");
                    }
                    else
                    {
                        _computer.EngageSoftwareLock(compUid, lockComp);
                        _computer.UpdateComputerDisplayUi(compUid, lockComp);
                        comp.History.Add("Computer locked.");
                    }
                }
                break;

            case "hw":
            case "top":
            case "stat":
                AppendHardwareMetrics(compUid, comp, localGuid);
                break;

            case "ifconfig":
                var stats = CompOrNull<ComputerStatsComponent>(compUid);
                var nicOn = _router.HasActiveNetworkCard(compUid);
                var rOnline = nicOn && _router.IsNetworkConnected(compUid);
                var netLabel = rOnline ? _router.GetConnectedNetworkLabel(compUid) : null;
                var rText = rOnline ? (string.IsNullOrEmpty(netLabel) ? "ONLINE" : $"ONLINE ({netLabel})") : "OFFLINE";
                comp.History.Add($"eth0: GUID={localGuid} NIC={(nicOn ? "UP" : "MISSING/CUT")} ROUTER={rText}");
                comp.History.Add($"      DL={stats?.NetworkBandwidthBps ?? 0} B/s  UL={stats?.NetworkUploadBandwidthBps ?? 0} B/s");
                break;

            case "net":
            case "wifi":
            case "netconnect":
                HandleNetCommand(compUid, comp, parts, actor);
                break;

            case "ping" when parts.Length > 1:
                if (!RequireNetwork(compUid, comp))
                    break;
                HandlePingCommand(compUid, comp, string.Join(" ", parts.Skip(1)));
                break;

            case "locate":
                if (parts.Length < 2)
                {
                    comp.History.Add("Usage: locate <guid|dns>");
                    break;
                }
                if (!RequireNetwork(compUid, comp))
                    break;
                HandleLocateCommand(compUid, comp, string.Join(" ", parts.Skip(1)));
                break;

            case "scan":
            case "arp":
                if (!RequireNetwork(compUid, comp))
                    break;
                AppendNetworkScan(compUid, comp);
                break;

            case "netprobe":
            case "netquery":
                if (!RequireNetwork(compUid, comp))
                    break;
                AppendNetworkProbeQuery(compUid, comp, parts.Length > 1 ? string.Join(" ", parts.Skip(1)) : null);
                break;

            case "discoverable":
                HandleDiscoverableCommand(compUid, comp, parts.Length > 1 ? parts[1] : null);
                break;

            case "passwd":
                if (_computerQuery.TryComp(compUid, out var pwComp))
                {
                    if (!_computer.IsJailbrokenOs(compUid, pwComp) &&
                        !_computer.HasAnyAccessTag(compUid, actor, new[] { new ProtoId<AccessLevelPrototype>("SystemAdmin") }, out _, comp: pwComp))
                    {
                        comp.History.Add("passwd: System Admin authorization required.");
                        break;
                    }

                    var newPw = parts.Length > 1 ? parts[1] : string.Empty;
                    if (newPw.Length > MaxPasswordLength)
                    {
                        comp.History.Add($"passwd: Password too long (max {MaxPasswordLength} chars).");
                        break;
                    }
                    pwComp.SshPassword = newPw;
                    pwComp.LockPassword = newPw;
                    Dirty(compUid, pwComp);
                    comp.History.Add(string.IsNullOrEmpty(pwComp.SshPassword)
                        ? "Password cleared."
                        : "Password updated.");
                }
                break;

            case "keygen":
                if (_computerQuery.TryComp(compUid, out var keyComp))
                {
                    if (!_computer.IsJailbrokenOs(compUid, keyComp) &&
                        !_computer.HasAnyAccessTag(compUid, actor, new[] { new ProtoId<AccessLevelPrototype>("SystemAdmin") }, out _, comp: keyComp))
                    {
                        comp.History.Add("keygen: System Admin authorization required.");
                        break;
                    }

                    if (!_fileSystem.TryFindFileSystem(compUid, out var kDriveUid, out var kFs) || kDriveUid == null || kFs == null)
                    {
                        comp.History.Add("keygen: No hard drive installed.");
                        break;
                    }

                    var keyLabel = ComputerRateLimitSystem.Clamp(
                        parts.Length > 1 ? string.Join(" ", parts.Skip(1)).Trim() : $"{MetaData(compUid).EntityName} Key",
                        MaxKeyLabelLength);
                    var slug = SecurityLockSystem.SanitizeKeyFileName(keyLabel);
                    var keyId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
                    var keySecret = Guid.NewGuid().ToString("N")[..24].ToUpperInvariant();

                    var keyFile = new PasswordKeyVirtualFile
                    {
                        Name = slug,
                        Extension = "key",
                        Directory = "/keys/",
                        KeyLabel = keyLabel,
                        KeyId = keyId,
                        KeySecret = keySecret,
                        TargetGuid = localGuid,
                        Size = 512
                    };

                    if (_fileSystem.TryWriteFile(kDriveUid.Value, keyFile, kFs))
                    {
                        keyComp.LockKeyLabel = keyLabel;
                        keyComp.LockKeyId = keyId;
                        keyComp.LockKeySecret = keySecret;
                        Dirty(compUid, keyComp);
                        comp.History.Add($"Generated key: {keyFile.FullPath} [{keyId}]");
                    }
                    else
                    {
                        comp.History.Add("keygen: Failed to write key file (insufficient disk space).");
                    }
                }
                break;

            case "boot":
                if (parts.Length <= 1)
                {
                    comp.History.Add("Usage: boot <file.ntos>");
                    break;
                }
                if (_computer.TrySetBootExecutable(compUid, parts[1], out var bootMsg, rebootNow: true))
                    comp.History.Add(bootMsg);
                else
                    comp.History.Add($"boot: {bootMsg}");
                break;

            case "ssh" when parts.Length > 1:
                if (!RequireNetwork(compUid, comp))
                    break;
                InitiateSsh(progUid, compUid, comp, parts[1], localGuid, actor);
                break;

            case "auth":
            case "authorize":
                if (parts.Length < 2)
                {
                    comp.History.Add("Usage: auth <guid|dns> [unlock|lock|toggle|status] [file.acc]");
                    comp.History.Add("  Uses inserted ID card automatically, or an .acc file built with ID Access Encoder.");
                    break;
                }
                if (!RequireNetwork(compUid, comp))
                    break;
                ParseAuthArgs(parts, startIndex: 2, out var localAuthAction, out var localAuthFile);
                HandleRemoteAuthCommand(compUid, comp, parts[1], localAuthAction, localAuthFile);
                break;

            case "exit":
            case "quit":
                if (comp.ConnectedRemoteGuid != null)
                {
                    comp.SshLocalMode = false;
                    HandleRemoteSshCommand(progUid, compUid, comp, "exit", actor);
                }
                else
                {
                    _computer.CloseProgram(compUid, progUid);
                }
                break;

            default:
                if (_computer.ExecuteComputerCommand(compUid, input, out var dlOut, actor) && !string.IsNullOrEmpty(dlOut))
                    comp.History.Add(dlOut);
                else
                    comp.History.Add($"sh: command not found: '{cmd}'.");
                break;
        }
    }

    private void HandleRemoteSshCommand(EntityUid progUid, EntityUid localCompUid, TerminalProgramComponent comp, string input, EntityUid actor)
    {
        var targetGuid = comp.ConnectedRemoteGuid!;
        var localGuid = _guid.GetGuid(localCompUid);

        EntityUid targetUid;
        OxydComputerComponent? targetOxyd;

        if (comp.IsPhysicalLink)
        {
            if (!IsPhysicalLinkActive(localCompUid, comp, out targetUid, out var physErr) ||
                !_computerQuery.TryComp(targetUid, out targetOxyd))
            {
                comp.History.Add($"jtag: {physErr}");
                DetachRemoteScreenSession(progUid, comp, actor, forceDetachAll: true);
                SetConnectedRemoteGuid(progUid, comp, null);
                comp.IsPhysicalLink = false;
                comp.PhysicalTargetComputer = null;
                return;
            }
        }
        else
        {
            if (!RequireNetwork(localCompUid, comp) ||
                _router.IsGuidBlacklisted(localCompUid, localGuid) ||
                _router.IsGuidBlacklisted(localCompUid, targetGuid))
            {
                comp.History.Add($"ssh: Session to {targetGuid} dropped by network/firewall.");
                DetachRemoteScreenSession(progUid, comp, actor);
                SetConnectedRemoteGuid(progUid, comp, null);
                return;
            }

            if (!_router.TryFindDeviceByGuid(targetGuid, out targetUid) ||
                !_router.AreEndpointsConnected(localCompUid, targetUid, out _, out _) ||
                !_computerQuery.TryComp(targetUid, out targetOxyd) ||
                !_computer.IsRemoteControlAllowed(targetUid, targetOxyd))
            {
                comp.History.Add($"ssh: Connection reset by peer {targetGuid}.");
                DetachRemoteScreenSession(progUid, comp, actor);
                SetConnectedRemoteGuid(progUid, comp, null);
                return;
            }
        }

        var parts = input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var cmd = parts[0].ToLowerInvariant();

        // If the remote host was locked or rebooted into a locked state after this session authenticated,
        // immediately drop the session and refuse all remote commands until re-authenticated!
        if (cmd is not ("exit" or "quit" or "logout" or "local" or "switch") &&
            targetOxyd.SoftwareLocked &&
            comp.ConnectedRemoteLockEpoch != targetOxyd.LockEpoch)
        {
            DetachRemoteScreenSession(progUid, comp, actor, forceDetachAll: true);
            if (!comp.IsPhysicalLink)
            {
                _router.UnregisterActiveConnection(localCompUid, $"SSH-{localGuid}-{targetGuid}");
                _router.UnregisterActiveConnection(localCompUid, $"SCREEN-{localGuid}-{targetGuid}");
            }
            SetConnectedRemoteGuid(progUid, comp, null);
            comp.IsPhysicalLink = false;
            comp.PhysicalTargetComputer = null;
            comp.SshLocalMode = false;
            comp.History.Add($"Remote host [{targetGuid}] is locked — re-authentication required.");
            return;
        }

        switch (cmd)
        {
            case "exit":
            case "quit":
            case "logout":
                DetachRemoteScreenSession(progUid, comp, actor);
                if (!comp.IsPhysicalLink)
                {
                    _router.UnregisterActiveConnection(localCompUid, $"SSH-{localGuid}-{targetGuid}");
                    _router.UnregisterActiveConnection(localCompUid, $"SCREEN-{localGuid}-{targetGuid}");
                }
                comp.History.Add(comp.IsPhysicalLink
                    ? $"Physical diagnostic link to {targetGuid} closed."
                    : $"Connection to {targetGuid} closed.");
                SetConnectedRemoteGuid(progUid, comp, null);
                comp.IsPhysicalLink = false;
                comp.PhysicalTargetComputer = null;
                comp.SshLocalMode = false;
                break;

            case "help":
                comp.History.Add($"Remote Commands on [{targetGuid}]:");
                comp.History.Add("  ls | cd | pwd | cat | write | rm - Manage remote files");
                comp.History.Add("  fpos <file> <pos|up|down|...>    - Reorder remote files");
                comp.History.Add("  disk [ls|pull|push|cat|eject]    - Access remote disk");
                comp.History.Add("  run <f.nte> | ps | kill | view   - Run/manage remote programs");
                comp.History.Add("  screen [open|close|info]         - Live remote GUI stream");
                comp.History.Add("  auth [unlock|lock|status] [acc]  - Authorize via ID or .acc");
                comp.History.Add("  scp <file> | upload <file>       - Transfer files (fetch/put)");
                comp.History.Add("  devlink | apc | atmos | lathe | cryo | clone - Remote DeviceLink");
                comp.History.Add("  top | hw | packets | reboot      - Telemetry, sniff, reboot");
                comp.History.Add("  local | clear | exit             - Local shell / clear / exit");
                break;

            case "clear":
                comp.History.Clear();
                break;

            case "local":
            case "switch":
                comp.SshLocalMode = true;
                comp.History.Add("Switched shell context to [LOCAL] (type 'switch' to return remote).");
                break;

            case "pwd":
                comp.History.Add(comp.RemoteDirectory);
                break;

            case "cd":
                comp.RemoteDirectory = NormalizeDir(comp.RemoteDirectory, parts.Length > 1 ? parts[1] : "/");
                break;

            case "ls":
                AppendDirectoryListing(targetUid, parts.Length > 1 ? NormalizeDir(comp.RemoteDirectory, parts[1]) : comp.RemoteDirectory, comp);
                break;

            case "cat" when parts.Length > 1:
                AppendCatFile(targetUid, ResolvePath(comp.RemoteDirectory, parts[1]), comp);
                break;

            case "write" when parts.Length >= 3:
                WriteTextFileCmd(targetUid, localCompUid, ResolvePath(comp.RemoteDirectory, parts[1]), string.Join(" ", parts.Skip(2)), comp, actor);
                break;

            case "rm" when parts.Length > 1:
                DeleteFileCmd(targetUid, localCompUid, ResolvePath(comp.RemoteDirectory, parts[1]), comp, actor);
                break;

            case "fpos":
            case "order":
            case "mvpos":
                HandleFilePositionCommand(targetUid, localCompUid, parts.Skip(1).ToArray(), comp.RemoteDirectory, comp, actor);
                break;

            case "disk":
                HandleDiskCommand(targetUid, localCompUid, parts.Skip(1).ToArray(), comp.RemoteDirectory, comp, actor);
                break;

            case "pull":
                HandleDiskCommand(targetUid, localCompUid, new[] { "pull" }.Concat(parts.Skip(1)).ToArray(), comp.RemoteDirectory, comp, actor);
                break;

            case "dlaccess":
                HandleDownloadAccessCommand(targetUid, localCompUid, parts.Skip(1).ToArray(), comp, actor);
                break;

            case "ps":
            case "tasks":
                AppendProcessList(targetUid, comp, targetGuid);
                break;

            case "kill" when parts.Length > 1:
                if (int.TryParse(parts[1], out var rPid))
                {
                    var match = targetOxyd.RunningPrograms.FirstOrDefault(p => p.Id == rPid);
                    if (match.IsValid() && _computer.CloseProgram(targetUid, match, targetOxyd))
                        comp.History.Add($"Terminated remote PID {rPid}.");
                    else
                        comp.History.Add($"Unable to terminate remote PID {rPid}.");
                }
                break;

            case "run" when parts.Length > 1:
                if (_computer.TryLaunchExecutable(targetUid, parts[1], out var rLaunched, out var rErr, actor, targetOxyd))
                    comp.History.Add($"Launched '{parts[1]}' on [{targetGuid}] as PID {rLaunched.Value.Id}.");
                else
                    comp.History.Add($"remote exec: {rErr}");
                break;

            case "view":
            case "fg":
            case "show":
                HandleViewCommand(targetUid, comp, parts.Skip(1).ToArray(), actor);
                break;

            case "hw":
            case "top":
            case "stat":
                AppendHardwareMetrics(targetUid, comp, targetGuid);
                break;

            case "netprobe":
            case "netquery":
                AppendNetworkProbeQuery(targetUid, comp, parts.Length > 1 ? string.Join(" ", parts.Skip(1)) : null);
                break;

            case "discoverable":
                HandleDiscoverableCommand(targetUid, comp, parts.Length > 1 ? parts[1] : null);
                break;

            case "packets":
            case "tcpdump":
                if (TryComp<NetworkBandwidthComponent>(targetUid, out var remBw) && remBw.StoredPackets.Count > 0)
                {
                    foreach (var p in remBw.StoredPackets.TakeLast(8))
                        comp.History.Add(NetworkRouterSystem.GetPacketReadableSummary(p));
                }
                else
                {
                    comp.History.Add("Packet buffer empty.");
                }
                break;

            case "reboot":
                _computer.RebootComputer(targetUid, targetOxyd);
                if (targetOxyd.SoftwareLocked)
                {
                    DetachRemoteScreenSession(progUid, comp, actor, forceDetachAll: true);
                    _router.UnregisterActiveConnection(localCompUid, $"SSH-{localGuid}-{targetGuid}");
                    _router.UnregisterActiveConnection(localCompUid, $"SCREEN-{localGuid}-{targetGuid}");
                    SetConnectedRemoteGuid(progUid, comp, null);
                    comp.SshLocalMode = false;
                    comp.IsPhysicalLink = false;
                    comp.PhysicalTargetComputer = null;
                    RemCompDeferred<ActivePhysicalTerminalLinkComponent>(progUid);
                    comp.History.Add($"Remote computer [{targetGuid}] rebooted. Session closed (re-authentication required).");
                }
                else
                {
                    comp.History.Add($"Remote computer [{targetGuid}] rebooted.");
                }
                break;

            case "scp" when parts.Length > 1:
            case "fetch" when parts.Length > 1:
                TransferFileAcrossNetwork(progUid, targetUid, localCompUid, ResolvePath(comp.RemoteDirectory, parts[1]), isUpload: false, comp);
                break;

            case "upload" when parts.Length > 1:
            case "put" when parts.Length > 1:
                TransferFileAcrossNetwork(progUid, localCompUid, targetUid, ResolvePath(comp.CurrentDirectory, parts[1]), isUpload: true, comp);
                break;

            case "screen":
                var sub = parts.Length > 1 ? parts[1].ToLowerInvariant() : "open";
                if (sub is "close" or "off" or "detach")
                {
                    DetachRemoteScreenSession(progUid, comp, actor, forceDetachAll: true);
                    _router.UnregisterActiveConnection(localCompUid, $"SCREEN-{localGuid}-{targetGuid}");
                    comp.History.Add($"Closed remote display stream for [{targetGuid}].");
                }
                else if (sub == "info")
                {
                    comp.History.Add($"Remote Display [{targetGuid}]: Attached={comp.IsScreenAttached}, Booted={targetOxyd.IsBooted}, ActiveProgs={targetOxyd.RunningPrograms.Count}");
                }
                else
                {
                    comp.IsScreenAttached = true;
                    if (Exists(actor))
                        comp.ActiveViewers.Add(actor);
                    _remoteScreen.AttachViewer(progUid, actor, targetUid);
                    _computer.SetProgramDynamicCpuBonus(progUid, 20f);
                    if (!comp.IsPhysicalLink)
                        _router.RegisterActiveConnection(localCompUid, localGuid, targetGuid, "SCREEN", $"Screen ({targetGuid})");
                    comp.History.Add($"Attached live Screen View to {MetaData(targetUid).EntityName} [{targetGuid}].");
                }
                break;

            case "auth":
            case "authorize":
                ParseAuthArgs(parts, startIndex: 1, out var remoteAuthAction, out var remoteAuthFile);
                HandleRemoteAuthCommand(localCompUid, comp, targetGuid, remoteAuthAction, remoteAuthFile);
                break;

            default:
                if (_computer.ExecuteComputerCommand(targetUid, input, out var remOut, actor) && !string.IsNullOrEmpty(remOut))
                    comp.History.Add(remOut);
                else
                    comp.History.Add($"remote sh: command not found: '{cmd}'.");
                break;
        }
    }
}
