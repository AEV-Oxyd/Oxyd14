using System.Numerics;
using Content.Server._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Access;
using Content.Shared.Access.Components;
using Content.Shared.Lock;
using Content.Shared.StationRecords;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers.Programs;

public sealed partial class TerminalSystem
{
    private void HandlePasswordAuth(EntityUid progUid, EntityUid compUid, TerminalProgramComponent comp, string password, EntityUid actor)
    {
        comp.AwaitingPassword = false;
        var targetGuid = comp.PendingAuthGuid;
        var targetUser = comp.PendingAuthUser ?? "admin";
        comp.PendingAuthGuid = null;
        comp.PendingAuthUser = null;

        EntityUid targetUid;
        if (comp.IsPhysicalLink)
        {
            if (!IsPhysicalLinkActive(compUid, comp, out targetUid, out var physErr))
            {
                comp.IsPhysicalLink = false;
                comp.PhysicalTargetComputer = null;
                comp.History.Add($"jtag: {physErr}");
                return;
            }
        }
        else
        {
            if (string.IsNullOrEmpty(targetGuid) || !_router.TryFindDeviceByGuid(targetGuid, out targetUid))
            {
                comp.History.Add("ssh: Host lost during authentication.");
                return;
            }

            if (!_router.AreEndpointsConnected(compUid, targetUid, out _, out var connErr))
            {
                comp.History.Add($"ssh: {connErr}");
                return;
            }
        }

        if (!_computerQuery.TryComp(targetUid, out var targetOxyd))
        {
            comp.History.Add("Permission denied, please try again.");
            return;
        }

        if (!comp.IsPhysicalLink && !_computer.IsRemoteControlAllowed(targetUid, targetOxyd))
        {
            comp.History.Add($"ssh: connect to {targetGuid} refused (remote control disabled).");
            return;
        }

        if (!comp.IsPhysicalLink && !_dataServer.CanAuthenticateRemotely(targetUid))
        {
            comp.History.Add($"ssh: connect to {targetGuid} refused (server disallows remote authentication).");
            return;
        }

        if (!comp.IsPhysicalLink &&
            _dataServer.TryGetDataServer(targetUid, out var targetDataServer) &&
            !targetDataServer.Comp.AllowRemoteAuth &&
            !_dataServer.HasSystemAdminAccess(compUid, actor))
        {
            comp.History.Add("Permission denied (Data Server requires System Administrator access + password).");
            return;
        }

        var validPassword =
            (!string.IsNullOrEmpty(targetOxyd.SshPassword) && string.Equals(targetOxyd.SshPassword, password, StringComparison.Ordinal)) ||
            (!string.IsNullOrEmpty(targetOxyd.LockPassword) && string.Equals(targetOxyd.LockPassword, password, StringComparison.Ordinal)) ||
            (!string.IsNullOrEmpty(targetOxyd.LockKeySecret) && string.Equals(targetOxyd.LockKeySecret, password, StringComparison.Ordinal));

        if (!validPassword)
        {
            comp.History.Add("Permission denied, please try again.");
            return;
        }

        if (comp.IsPhysicalLink)
        {
            SetConnectedRemoteGuid(progUid, comp, targetGuid);
            comp.ConnectedRemoteUser = targetUser;
            comp.ConnectedRemoteLockEpoch = targetOxyd.LockEpoch;
            comp.SshLocalMode = false;
            comp.RemoteDirectory = "/";
            comp.History.Add($"Physical diagnostic link authenticated to {MetaData(targetUid).EntityName} [{targetGuid}].");
            comp.History.Add("Type 'help' for commands or 'screen open' to stream live display.");
            return;
        }

        EstablishSshSession(progUid, compUid, comp, targetUid, targetGuid!, targetUser);
    }

    private void EstablishSshSession(EntityUid progUid, EntityUid compUid, TerminalProgramComponent comp, EntityUid targetUid, string targetGuid, string user)
    {
        var localGuid = _guid.GetGuid(compUid);

        if (comp.ConnectedRemoteGuid != null && !comp.ConnectedRemoteGuid.Equals(targetGuid, StringComparison.OrdinalIgnoreCase))
        {
            DetachRemoteScreenSession(progUid, comp);
            _router.UnregisterActiveConnection(compUid, $"SSH-{localGuid}-{comp.ConnectedRemoteGuid}");
            _router.UnregisterActiveConnection(compUid, $"SCREEN-{localGuid}-{comp.ConnectedRemoteGuid}");
        }

        comp.IsPhysicalLink = false;
        comp.PhysicalTargetComputer = null;
        SetConnectedRemoteGuid(progUid, comp, targetGuid);
        comp.ConnectedRemoteUser = user;
        comp.ConnectedRemoteLockEpoch = _computerQuery.TryComp(targetUid, out var targetOxydComp)
            ? targetOxydComp.LockEpoch
            : 0;
        comp.SshLocalMode = false;
        comp.RemoteDirectory = "/";

        if (_computerQuery.TryComp(compUid, out var localOxyd))
            localOxyd.AuthenticatedRemoteServerGuids.Add(targetGuid);

        _router.RegisterActiveConnection(compUid, localGuid, targetGuid, "SSH", $"SSH ({user}@{targetGuid})");

        if (_fileSystem.TryFindFileSystem(compUid, out var localDrive, out _))
            _fileSystem.LogSystemActivity(localDrive.Value, "SSH-OUT", $"Opened SSH session to {targetGuid}");
        if (_fileSystem.TryFindFileSystem(targetUid, out var remDrive, out _))
            _fileSystem.LogSystemActivity(remDrive.Value, "SSH-IN", $"Accepted SSH session from {localGuid}");

        comp.History.Add($"Connected to {MetaData(targetUid).EntityName} [{targetGuid}].");
        comp.History.Add("Type 'help' for remote commands or 'screen open' to stream live display.");
    }

    private bool RequireNetwork(EntityUid compUid, TerminalProgramComponent comp)
    {
        if (!_router.HasActiveNetworkCard(compUid))
        {
            comp.History.Add("net: No active network card installed (or network wire severed).");
            return false;
        }

        if (!_router.IsNetworkConnected(compUid))
        {
            comp.History.Add("net: Network unreachable — router offline or GUID blacklisted.");
            return false;
        }

        return true;
    }

    private void TransferFileAcrossNetwork(EntityUid progUid, EntityUid srcComp, EntityUid dstComp, string srcPath, bool isUpload, TerminalProgramComponent comp)
    {
        if (!_fileSystem.TryFindFileSystem(srcComp, out _, out var srcFs) || !srcFs.Files.TryGetValue(srcPath, out var file))
        {
            comp.History.Add($"transfer: source file '{srcPath}' not found on hard drive.");
            return;
        }

        if (_fileSystem.IsCopyProtected(file))
        {
            comp.History.Add("transfer: copy-protected files cannot be transferred.");
            return;
        }

        if (!_fileSystem.TryFindFileSystem(dstComp, out var dstDriveUid, out var dstFs))
        {
            comp.History.Add("transfer: destination has no hard drive.");
            return;
        }

        if (comp.IsPhysicalLink)
        {
            var directClone = file.Clone();
            var directBytes = Math.Max(64, file.Size);
            if (_fileSystem.TryWriteFile(dstDriveUid.Value, directClone, dstFs))
                comp.History.Add($"Transferred '{srcPath}' ({directBytes} B) over JTAG cable -> destination HDD.");
            else
                comp.History.Add($"transfer: failed writing '{srcPath}' (destination drive missing or full).");
            return;
        }

        if (!_router.AreEndpointsConnected(srcComp, dstComp, out var sharedRouter, out var connErr) || sharedRouter == null)
        {
            comp.History.Add($"transfer: {connErr}");
            return;
        }

        var byteSize = Math.Max(64, file.Size);
        var cloned = file.Clone();
        var pkt = new NetworkDataPacket
        {
            PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            SourceAddress = _guid.GetGuid(srcComp),
            TargetAddress = _guid.GetGuid(dstComp),
            Protocol = isUpload ? "SCP/PUT" : "SCP/GET",
            PayloadSummary = $"{srcPath} ({byteSize} B)",
            ByteSize = byteSize,
            Timestamp = _timing.CurTime
        };

        var transfer = new QueuedRouterTransfer
        {
            Protocol = pkt.Protocol,
            TargetPath = srcPath,
            Description = $"{pkt.Protocol} {srcPath}",
            IsUpload = isUpload,
            SourceCompUid = srcComp,
            TargetCompUid = dstComp,
            InitiatorProgramUid = progUid,
            TotalBytes = byteSize,
            PayloadFile = cloned,
            PacketMetadata = pkt,
            OnCompleted = _ =>
            {
                if (!Exists(progUid) || !TryComp<TerminalProgramComponent>(progUid, out var liveComp))
                    return;

                if (_fileSystem.TryFindFileSystem(dstComp, out var dstDrive, out var liveDstFs) &&
                    _fileSystem.TryWriteFile(dstDrive.Value, cloned, liveDstFs))
                {
                    liveComp.History.Add($"Transferred '{srcPath}' ({byteSize} B) across router -> destination HDD.");
                }
                else
                {
                    liveComp.History.Add($"transfer: failed writing '{srcPath}' (destination drive missing or full).");
                }

                UpdateTerminalUi(progUid);
            },
            OnAborted = (_, reason) =>
            {
                if (!Exists(progUid) || !TryComp<TerminalProgramComponent>(progUid, out var liveComp))
                    return;
                liveComp.History.Add($"transfer aborted '{srcPath}': {reason}");
                UpdateTerminalUi(progUid);
            }
        };

        if (_bandwidth.EnqueueRouterTransfer(sharedRouter.Value, transfer))
            comp.History.Add($"Queued {pkt.Protocol} '{srcPath}' ({byteSize} B) via station router...");
        else
            comp.History.Add("transfer: rejected by router queue.");
    }

    private static void ParseAuthArgs(string[] parts, int startIndex, out string action, out string? fileArg)
    {
        action = "toggle";
        fileArg = null;

        if (parts.Length <= startIndex)
            return;

        var first = parts[startIndex];
        var firstLower = first.ToLowerInvariant();
        if (firstLower is "unlock" or "lock" or "toggle" or "status" or "os" or "login" or "logout")
        {
            action = firstLower;
            if (parts.Length > startIndex + 1)
                fileArg = parts[startIndex + 1];
        }
        else
        {
            fileArg = first;
        }
    }

    private void HandleRemoteAuthCommand(
        EntityUid localCompUid,
        TerminalProgramComponent comp,
        string rawTarget,
        string action,
        string? fileArg)
    {
        var localGuid = _guid.GetGuid(localCompUid);
        var resolvedGuid = _router.ResolveDns(localCompUid, rawTarget) ?? rawTarget.ToUpperInvariant();

        if (_router.IsGuidBlacklisted(localCompUid, localGuid) || _router.IsGuidBlacklisted(localCompUid, resolvedGuid))
        {
            comp.History.Add($"auth: blocked by router blacklist ({resolvedGuid}).");
            return;
        }

        if (!_router.TryFindDeviceByGuid(resolvedGuid, out var targetUid) ||
            !_computerQuery.TryComp(targetUid, out var targetComp))
        {
            comp.History.Add($"auth: Could not resolve host '{rawTarget}'.");
            return;
        }

        if (!_router.AreEndpointsConnected(localCompUid, targetUid, out _, out var authConnErr))
        {
            comp.History.Add($"auth: Host [{resolvedGuid}] unreachable ({authConnErr}).");
            return;
        }

        if (!_computer.IsRemoteControlAllowed(targetUid, targetComp))
        {
            comp.History.Add($"auth: Connection to [{resolvedGuid}] refused (remote control disabled).");
            return;
        }

        EntityUid? targetHostUid = targetComp.HostMachine is { Valid: true } hm && Exists(hm) ? hm : null;
        LockComponent? targetLock = targetHostUid != null && TryComp<LockComponent>(targetHostUid.Value, out var lk) ? lk : null;
        var hostName = targetHostUid != null ? MetaData(targetHostUid.Value).EntityName : MetaData(targetUid).EntityName;

        if (action == "status")
        {
            var osAuth = _computer.GetEffectiveOsAuthDisplayLabel(targetUid, targetComp);
            var osPart = string.IsNullOrWhiteSpace(osAuth) ? "OS=UNAUTHENTICATED" : $"OS={osAuth}";
            var lockPart = targetLock != null ? $", Lock={(targetLock.Locked ? "LOCKED" : "UNLOCKED")}" : string.Empty;
            comp.History.Add($"auth: [{resolvedGuid}] ({hostName}) status: {osPart}{lockPart}.");
            return;
        }

        if (action == "logout")
        {
            if (_computer.ClearOsSession(targetUid, targetComp))
            {
                comp.History.Add($"auth: Logged out OS session on [{resolvedGuid}] ({hostName}).");
                if (_fileSystem.TryFindFileSystem(targetUid, out var remLogDrive, out _))
                    _fileSystem.LogSystemActivity(remLogDrive.Value, "ID-AUTH", $"Remote OS logout by {localGuid}");
            }
            else
            {
                comp.History.Add($"auth: Cannot log out [{resolvedGuid}] ({hostName}): an ID card is physically inserted.");
            }
            return;
        }

        // Resolve credentials: explicit access codes file (.acc) if given, inserted ID card on local device, or local OS session.
        EntityUid? insertedCardUid = null;
        AccessCodesVirtualFile? accFile = null;
        var authTags = new HashSet<ProtoId<AccessLevelPrototype>>();
        var authUser = string.Empty;
        var authJob = string.Empty;
        var authLabel = string.Empty;
        string sourceDesc;
        string packetSummary;

        if (!string.IsNullOrWhiteSpace(fileArg))
        {
            if (!TryResolveAccessCodesFile(localCompUid, comp.CurrentDirectory, fileArg, out var resolvedPath, out accFile, out var resolveErr))
            {
                comp.History.Add(resolveErr);
                return;
            }

            if (accFile!.IsEncrypted)
            {
                comp.History.Add($"auth: Access codes file '{resolvedPath}' is encrypted.");
                return;
            }

            foreach (var t in accFile.AccessTags)
                authTags.Add(t);
            authUser = string.IsNullOrWhiteSpace(accFile.OwnerName) ? accFile.Name : accFile.OwnerName;
            authLabel = string.IsNullOrWhiteSpace(accFile.OwnerName) ? resolvedPath : $"{accFile.OwnerName} (.acc)";
            sourceDesc = $"access file '{resolvedPath}' ({accFile.AccessTags.Count} codes)";
            packetSummary = $"Remote Auth ({action}) via {resolvedPath}";
        }
        else if (_computer.TryGetInsertedIdCard(localCompUid, out var cardUid))
        {
            insertedCardUid = cardUid;
            foreach (var t in _access.FindAccessTags(cardUid))
                authTags.Add(t);
            if (TryComp<IdCardComponent>(cardUid, out var idCard) && !string.IsNullOrWhiteSpace(idCard.FullName))
            {
                authUser = idCard.FullName;
                authJob = idCard.LocalizedJobTitle ?? string.Empty;
                authLabel = !string.IsNullOrWhiteSpace(authJob) ? $"{authUser} ({authJob})" : authUser;
            }
            else
            {
                authUser = MetaData(cardUid).EntityName;
                authLabel = authUser;
            }
            sourceDesc = $"inserted ID ({authLabel})";
            packetSummary = $"Remote Auth ({action}) via inserted ID";
        }
        else
        {
            _computer.GetEffectiveSessionCredentials(localCompUid, out var localTags, out var localLabel);
            if (localTags.Count > 0)
            {
                foreach (var t in localTags)
                    authTags.Add(t);
                authUser = string.IsNullOrWhiteSpace(localLabel) ? localGuid : localLabel;
                authLabel = authUser;
                sourceDesc = $"local OS session ({authLabel})";
                packetSummary = $"Remote Auth ({action}) via local OS session";
            }
            else
            {
                comp.History.Add("auth: No credentials available on local device. Insert an ID card, log into local OS, or pass an access codes file (e.g. auth /keys/engineering.acc).");
                return;
            }
        }

        var pkt = new NetworkDataPacket
        {
            PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            SourceAddress = localGuid,
            TargetAddress = resolvedGuid,
            Protocol = "ID/AUTH",
            PayloadSummary = packetSummary,
            ByteSize = 192,
            Timestamp = _timing.CurTime
        };

        if (!_router.RecordAndValidatePacket(localCompUid, targetUid, pkt))
        {
            comp.History.Add("auth: Authorization packet dropped by router or firewall.");
            return;
        }

        // OS-level remote authentication (explicit `auth os`/`auth login`, or target has no physical LockComponent).
        if (action is "os" or "login" || targetLock == null || targetHostUid == null)
        {
            _computer.SetOsSessionFromCredentials(targetUid, authTags, authUser, authJob, authLabel, targetComp);
            comp.History.Add($"auth: Authenticated OS session on [{resolvedGuid}] ({hostName}) as {authLabel} using {sourceDesc}.");
            if (_fileSystem.TryFindFileSystem(localCompUid, out var localOsDrive, out _))
                _fileSystem.LogSystemActivity(localOsDrive.Value, "ID-AUTH", $"OS-AUTH {resolvedGuid} ({hostName}) via {sourceDesc}");
            if (_fileSystem.TryFindFileSystem(targetUid, out var remOsDrive, out _))
                _fileSystem.LogSystemActivity(remOsDrive.Value, "ID-AUTH", $"Remote OS-AUTH by {localGuid} as {authLabel}");
            return;
        }

        if (targetLock.UseAccess)
        {
            var allowed = false;
            if (insertedCardUid != null)
            {
                allowed = _lock.HasUserAccess((targetHostUid.Value, targetLock), insertedCardUid.Value, quiet: true);
            }
            else if (authTags.Count > 0)
            {
                if (!TryComp<AccessReaderComponent>(targetHostUid.Value, out var reader))
                {
                    allowed = true;
                }
                else if (_access.IsAllowed(authTags, Array.Empty<StationRecordKey>(), targetHostUid.Value, reader))
                {
                    allowed = true;
                    var logAccessor = accFile != null
                        ? (string.IsNullOrWhiteSpace(accFile.OwnerName) ? $"REMOTE-KEY:{accFile.Name}" : $"{accFile.OwnerName} (Remote Key)")
                        : $"{authLabel} (Remote)";
                    _access.LogAccess((targetHostUid.Value, reader), logAccessor);
                }
            }

            if (!allowed)
            {
                comp.History.Add($"auth: ACCESS DENIED on [{resolvedGuid}] ({hostName}) using {sourceDesc}.");
                return;
            }
        }

        var wantLock = action switch
        {
            "lock" => true,
            "unlock" => false,
            _ => !targetLock.Locked
        };

        if (wantLock)
        {
            if (targetLock.Locked)
            {
                comp.History.Add($"auth: [{resolvedGuid}] ({hostName}) is already LOCKED.");
                return;
            }

            if (!targetLock.AllowRepeatedLocking)
            {
                comp.History.Add($"auth: [{resolvedGuid}] ({hostName}) cannot be re-locked.");
                return;
            }

            _lock.Lock(targetHostUid.Value, null, targetLock);
            _computer.ClearOsSession(targetUid, targetComp);
            comp.History.Add($"auth: LOCKED [{resolvedGuid}] ({hostName}) using {sourceDesc}.");
        }
        else
        {
            if (!targetLock.Locked)
            {
                _computer.SetOsSessionFromCredentials(targetUid, authTags, authUser, authJob, authLabel, targetComp);
                comp.History.Add($"auth: [{resolvedGuid}] ({hostName}) is already UNLOCKED; authenticated OS session as {authLabel}.");
                return;
            }

            _lock.Unlock(targetHostUid.Value, null, targetLock);
            _computer.SetOsSessionFromCredentials(targetUid, authTags, authUser, authJob, authLabel, targetComp);
            comp.History.Add($"auth: UNLOCKED & authenticated OS on [{resolvedGuid}] ({hostName}) using {sourceDesc}.");
        }

        var stateVerb = wantLock ? "LOCKED" : "UNLOCKED";
        if (_fileSystem.TryFindFileSystem(localCompUid, out var localDrive, out _))
            _fileSystem.LogSystemActivity(localDrive.Value, "ID-AUTH", $"{stateVerb} {resolvedGuid} ({hostName}) via {sourceDesc}");
        if (_fileSystem.TryFindFileSystem(targetUid, out var remDrive, out _))
            _fileSystem.LogSystemActivity(remDrive.Value, "ID-AUTH", $"Remote {stateVerb} by {localGuid} via {sourceDesc}");
    }

    private bool TryResolveAccessCodesFile(
        EntityUid compUid,
        string currentDir,
        string rawArg,
        out string resolvedPath,
        out AccessCodesVirtualFile? accFile,
        out string error)
    {
        resolvedPath = string.Empty;
        accFile = null;
        error = string.Empty;

        if (!_fileSystem.TryFindFileSystem(compUid, out _, out var fs) || fs == null)
        {
            error = "auth: No hard drive installed on local device.";
            return false;
        }

        var candidates = new List<string> { ResolvePath(currentDir, rawArg) };
        if (!rawArg.EndsWith(".acc", StringComparison.OrdinalIgnoreCase))
            candidates.Add(ResolvePath(currentDir, rawArg + ".acc"));

        if (!rawArg.StartsWith('/'))
        {
            candidates.Add(AccessEncoderProgramComponent.DefaultDirectory + rawArg);
            if (!rawArg.EndsWith(".acc", StringComparison.OrdinalIgnoreCase))
                candidates.Add(AccessEncoderProgramComponent.DefaultDirectory + rawArg + ".acc");
        }

        VirtualFile? found = null;
        foreach (var candidate in candidates)
        {
            if (fs.Files.TryGetValue(candidate, out found))
            {
                resolvedPath = candidate;
                break;
            }

            foreach (var (k, v) in fs.Files)
            {
                if (k.Equals(candidate, StringComparison.OrdinalIgnoreCase))
                {
                    resolvedPath = k;
                    found = v;
                    break;
                }
            }

            if (found != null)
                break;
        }

        if (found == null)
        {
            error = $"auth: Access codes file '{rawArg}' not found on local hard drive.";
            return false;
        }

        if (found is not AccessCodesVirtualFile typed)
        {
            error = $"auth: '{resolvedPath}' is not an access codes (.acc) file.";
            return false;
        }

        accFile = typed;
        return true;
    }

    private void InitiateSsh(EntityUid progUid, EntityUid localCompUid, TerminalProgramComponent comp, string rawTarget, string localGuid, EntityUid actor)
    {
        var targetQuery = ComputerRateLimitSystem.Clamp(rawTarget.Contains('@') ? rawTarget.Split('@', 2)[1] : rawTarget, 64);
        var targetUser = ComputerRateLimitSystem.Clamp(rawTarget.Contains('@') ? rawTarget.Split('@', 2)[0] : "admin", MaxRemoteUserLength);
        if (string.IsNullOrWhiteSpace(targetUser))
            targetUser = "admin";

        var resolvedGuid = _router.ResolveDns(localCompUid, targetQuery) ?? targetQuery.ToUpperInvariant();
        if (_router.IsGuidBlacklisted(localCompUid, localGuid) || _router.IsGuidBlacklisted(localCompUid, resolvedGuid))
        {
            comp.History.Add($"ssh: blocked by router blacklist ({resolvedGuid}).");
            return;
        }

        if (!_router.TryFindDeviceByGuid(resolvedGuid, out var targetUid) || !_computerQuery.TryComp(targetUid, out var targetComp))
        {
            comp.History.Add($"ssh: Could not resolve host '{rawTarget}'.");
            return;
        }

        if (targetUid == localCompUid)
        {
            comp.History.Add("ssh: cannot connect to local host.");
            return;
        }

        if (!_router.AreEndpointsConnected(localCompUid, targetUid, out _, out var connErr))
        {
            comp.History.Add($"ssh: host {resolvedGuid} unreachable ({connErr}).");
            return;
        }

        if (!_computer.IsRemoteControlAllowed(targetUid, targetComp))
        {
            comp.History.Add($"ssh: connect to {resolvedGuid} refused (remote control disabled).");
            return;
        }

        if (!_dataServer.CanAuthenticateRemotely(targetUid))
        {
            comp.History.Add($"ssh: connect to {resolvedGuid} refused (Data Server has no remote password configured; physical terminal required).");
            return;
        }

        if (_dataServer.TryGetDataServer(targetUid, out var targetDataServer) && !targetDataServer.Comp.AllowRemoteAuth)
        {
            if (!_dataServer.HasRemoteCredentialsConfigured(targetUid))
            {
                comp.History.Add($"ssh: connect to {resolvedGuid} refused (Data Server requires a configured password + System Administrator access).");
                return;
            }

            if (!_dataServer.HasSystemAdminAccess(localCompUid, actor))
            {
                comp.History.Add("ssh: Permission denied (Data Server remote access requires System Administrator access + password).");
                return;
            }

            if (!string.IsNullOrEmpty(targetComp.LockKeySecret) &&
                _computer.TryFindMatchingKeyFile(localCompUid, targetComp.LockKeySecret, includeLocalHdd: true, out var matchedDataKey))
            {
                comp.History.Add($"Authenticated to Data Server [{resolvedGuid}] via key file '{matchedDataKey}'.");
                EstablishSshSession(progUid, localCompUid, comp, targetUid, resolvedGuid, targetUser);
                return;
            }

            comp.AwaitingPassword = true;
            comp.PendingAuthGuid = resolvedGuid;
            comp.PendingAuthUser = targetUser;
            comp.History.Add(!string.IsNullOrEmpty(targetComp.LockKeySecret)
                ? $"{targetUser}@{resolvedGuid}'s password or key:"
                : $"{targetUser}@{resolvedGuid}'s password:");
            return;
        }

        // If the target computer has a password, key-based password, or ID access lock configured,
        // ALWAYS require satisfying that lock BEFORE establishing an SSH session (never bypass a password lock!).
        if (OxydComputerSystem.HasSoftwareLockConfigured(targetComp))
        {
            if (!string.IsNullOrEmpty(targetComp.LockKeySecret) &&
                _computer.TryFindMatchingKeyFile(localCompUid, targetComp.LockKeySecret, includeLocalHdd: true, out var matchedKeyPath))
            {
                comp.History.Add($"Authenticated to [{resolvedGuid}] via key file '{matchedKeyPath}'.");
                EstablishSshSession(progUid, localCompUid, comp, targetUid, resolvedGuid, targetUser);
                return;
            }

            if (targetComp.RequiredAccessTags.Count > 0)
            {
                var availableTags = _computer.CollectAvailableAccessTags(localCompUid, actor);
                if (OxydComputerSystem.SatisfiesRequiredAccess(targetComp, availableTags))
                {
                    comp.History.Add($"Authenticated to [{resolvedGuid}] via authorized ID access.");
                    EstablishSshSession(progUid, localCompUid, comp, targetUid, resolvedGuid, targetUser);
                    return;
                }
            }

            if (!string.IsNullOrEmpty(targetComp.SshPassword) ||
                !string.IsNullOrEmpty(targetComp.LockPassword) ||
                !string.IsNullOrEmpty(targetComp.LockKeySecret))
            {
                comp.AwaitingPassword = true;
                comp.PendingAuthGuid = resolvedGuid;
                comp.PendingAuthUser = targetUser;
                comp.History.Add(!string.IsNullOrEmpty(targetComp.LockKeySecret)
                    ? $"{targetUser}@{resolvedGuid}'s password or key:"
                    : $"{targetUser}@{resolvedGuid}'s password:");
                return;
            }

            comp.History.Add($"ssh: Permission denied ({resolvedGuid} requires authorized ID access).");
            return;
        }

        // Standard (non-jailbroken) operating systems without a software lock permit remote management
        // by authorized remote access holders (default: SystemAdmin).
        if (!_computer.IsJailbrokenOs(targetUid, targetComp) &&
            _computer.HasAnyAccessTag(localCompUid, actor, targetComp.RemoteAccessTags, out var matchedAdminSource, includeSystemAdmin: true))
        {
            comp.History.Add($"Authenticated to [{resolvedGuid}] via {matchedAdminSource}.");
            EstablishSshSession(progUid, localCompUid, comp, targetUid, resolvedGuid, targetUser);
            return;
        }

        if (targetComp.RemoteLocked)
        {
            comp.History.Add($"ssh: Permission denied ({resolvedGuid} requires remote authorization).");
            return;
        }

        EstablishSshSession(progUid, localCompUid, comp, targetUid, resolvedGuid, targetUser);
    }

    private void HandlePingCommand(EntityUid localCompUid, TerminalProgramComponent comp, string target)
    {
        var guid = _router.ResolveDns(localCompUid, target) ?? target.ToUpperInvariant();
        if (!_router.TryFindDeviceByGuid(guid, out var tUid) || !_router.HasActiveNetworkCard(tUid))
        {
            comp.History.Add($"PING {target}: Request timed out / unreachable.");
            return;
        }

        var pkt = new NetworkDataPacket
        {
            PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            SourceAddress = _guid.GetGuid(localCompUid),
            TargetAddress = guid,
            Protocol = "ICMP/ECHO",
            PayloadSummary = $"Ping {guid}",
            ByteSize = 64,
            Timestamp = _timing.CurTime
        };

        if (_router.RecordAndValidatePacket(localCompUid, tUid, pkt))
            comp.History.Add($"64 bytes from {guid} ({MetaData(tUid).EntityName}): icmp_seq=1 time=1.2 ms");
        else
            comp.History.Add($"PING {guid}: Dropped by router firewall.");
    }

    private void HandleLocateCommand(EntityUid localCompUid, TerminalProgramComponent comp, string rawTarget)
    {
        if (!_dataServer.IsGpsServiceAvailable(localCompUid, out var gpsErr))
        {
            comp.History.Add($"locate: {gpsErr}");
            return;
        }

        var target = rawTarget.Trim();
        var guid = _router.ResolveDns(localCompUid, target) ?? target.ToUpperInvariant();
        if (_router.IsGuidBlacklisted(localCompUid, guid))
        {
            comp.History.Add($"locate: {guid} blocked by router blacklist.");
            return;
        }

        if (!_router.TryFindDeviceByGuid(guid, out var tUid) || !Exists(tUid))
        {
            comp.History.Add($"locate: Could not find entity '{target}'.");
            return;
        }

        if (tUid != localCompUid && !_router.CanConnect(localCompUid, tUid, out _, out _, out var connErr))
        {
            comp.History.Add($"locate: {guid} unreachable ({connErr}).");
            return;
        }

        var physUid = _computerQuery.TryComp(tUid, out var targetComp) &&
                      targetComp.HostMachine is { Valid: true } hostUid &&
                      Exists(hostUid)
            ? hostUid
            : tUid;

        var xform = Transform(physUid);
        var entityName = MetaData(physUid).EntityName;
        if (xform.GridUid is { Valid: true } gridUid && Exists(gridUid))
        {
            var gridName = MetaData(gridUid).EntityName;
            var localPos = Vector2.Transform(_transform.GetWorldPosition(xform), _transform.GetInvWorldMatrix(gridUid));
            comp.History.Add($"GPS [{guid}] {entityName}: Grid '{gridName}' ({localPos.X:0.0}, {localPos.Y:0.0})");
        }
        else
        {
            var mapCoords = _transform.GetMapCoordinates(physUid, xform);
            comp.History.Add($"GPS [{guid}] {entityName}: Space/Map {mapCoords.MapId} ({mapCoords.X:0.0}, {mapCoords.Y:0.0})");
        }
    }

    private void AppendNetworkScan(EntityUid localCompUid, TerminalProgramComponent comp)
    {
        var router = _router.FindNearestRouter(localCompUid);
        if (router == null)
        {
            comp.History.Add("scan: No reachable station router.");
            return;
        }

        _router.RefreshRouterDevices(router.Value);
        var netLabel = _router.GetConnectedNetworkLabel(localCompUid);
        var routerGuid = _router.EnsureDeviceGuid(router.Value.Owner);
        var headerPrefix = string.IsNullOrEmpty(netLabel)
            ? $"Router [{routerGuid}]"
            : $"Router [{routerGuid}] ({netLabel})";
        comp.History.Add($"{headerPrefix} Active Network Hosts ({router.Value.Comp.ConnectedDevices.Count}):");
        foreach (var dGuid in router.Value.Comp.ConnectedDevices)
        {
            if (_router.TryFindDeviceByGuid(dGuid, out var dUid))
            {
                var blocked = router.Value.Comp.BlacklistedGuids.Contains(dGuid) ? " [BLACKLISTED]" : "";
                comp.History.Add($"  {dGuid}  {MetaData(dUid).EntityName}{blocked}");
            }
        }
    }

    private void AppendNetworkProbeQuery(EntityUid originCompUid, TerminalProgramComponent comp, string? filter)
    {
        var devices = _router.QueryDiscoverableDevices(originCompUid, out var routerGuid, out var err, filter);
        if (!string.IsNullOrEmpty(err))
        {
            comp.History.Add($"netprobe: {err}");
            return;
        }

        var filterSuffix = string.IsNullOrWhiteSpace(filter) ? string.Empty : $" (filter: '{filter.Trim()}')";
        comp.History.Add($"NETPROBE Router [{routerGuid}] — {devices.Count} discoverable device(s){filterSuffix}:");
        if (devices.Count == 0)
        {
            comp.History.Add("  (no matching discoverable devices responded)");
            return;
        }

        comp.History.Add("  GUID      TYPE          AUTH                NAME | DETAILS");
        foreach (var dev in devices)
        {
            var extraPart = string.IsNullOrEmpty(dev.ExtraInfo) ? string.Empty : $" | {dev.ExtraInfo}";
            comp.History.Add($"  {dev.Guid,-9} {dev.DeviceType,-13} {dev.AuthSummary,-19} {dev.Name}{extraPart}");
        }
    }

    private void HandleNetCommand(EntityUid compUid, TerminalProgramComponent comp, string[] parts, EntityUid actor)
    {
        if (!_computerQuery.TryComp(compUid, out var oxydComp))
            return;

        if (!_router.HasActiveNetworkCard(compUid))
        {
            comp.History.Add("net: No active network card installed (or network wire severed).");
            return;
        }

        if (parts.Length == 1 ||
            parts[1].Equals("status", StringComparison.OrdinalIgnoreCase) ||
            parts[1].Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            var ssidText = string.IsNullOrEmpty(oxydComp.NetworkSsid) ? "Auto (Open)" : oxydComp.NetworkSsid;
            var pwTag = string.IsNullOrEmpty(oxydComp.NetworkPassword) ? string.Empty : " [Password Set]";
            var linked = _router.IsNetworkConnected(compUid);
            var linkLabel = oxydComp.NetworkDisconnected
                ? "DISCONNECTED"
                : linked ? (_router.GetConnectedNetworkLabel(compUid) ?? "ONLINE") : "OFFLINE";
            comp.History.Add($"net: Configured SSID={ssidText}{pwTag} | Link={linkLabel}");

            var available = _router.GetAvailableNetworksForComputer(compUid);
            if (available.Count == 0)
            {
                comp.History.Add("  No networks detected in range.");
            }
            else
            {
                comp.History.Add("  Available networks:");
                foreach (var net in available)
                {
                    var lockTag = net.RequiresPassword ? "[SECURED]" : "[OPEN]";
                    var connTag = net.IsConnected ? " *" : string.Empty;
                    comp.History.Add($"    {net.NetworkId} {lockTag}{connTag}");
                }
            }
            return;
        }

        if (parts[1].Equals("disconnect", StringComparison.OrdinalIgnoreCase))
        {
            if (!_computer.IsJailbrokenOs(compUid, oxydComp) &&
                !_computer.HasAnyAccessTag(compUid, actor,
                    new[] { new ProtoId<AccessLevelPrototype>("SystemAdmin") },
                    out _,
                    comp: oxydComp,
                    includeSystemAdmin: true))
            {
                comp.History.Add("net: Permission denied (SystemAdmin clearance required to disconnect).");
                return;
            }

            oxydComp.NetworkDisconnected = true;
            Dirty(compUid, oxydComp);
            _router.RefreshAllRouterProgramUis();
            if (oxydComp.BootProgram is { } dBootUid && Exists(dBootUid))
                RefreshOsUiAfterNetChange(compUid, dBootUid);
            comp.History.Add("net: Disconnected from network.");
            return;
        }

        string newSsid;
        string newPw;
        if (parts[1].Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            newSsid = string.Empty;
            newPw = string.Empty;
        }
        else if (parts[1].Equals("connect", StringComparison.OrdinalIgnoreCase))
        {
            if (parts.Length < 3)
            {
                comp.History.Add("Usage: net [list|auto|disconnect|connect <ssid> [password]|<ssid> [password]]");
                return;
            }
            newSsid = parts[2];
            newPw = parts.Length > 3 ? parts[3] : string.Empty;
        }
        else
        {
            newSsid = parts[1];
            newPw = parts.Length > 2 ? parts[2] : string.Empty;
        }

        oxydComp.NetworkSsid = ComputerRateLimitSystem.Clamp(newSsid.Trim(), 48);
        oxydComp.NetworkPassword = ComputerRateLimitSystem.Clamp(newPw.Trim(), 64);
        oxydComp.NetworkDisconnected = false;
        Dirty(compUid, oxydComp);

        _router.RefreshAllRouterProgramUis();
        if (oxydComp.BootProgram is { } bootUid && Exists(bootUid))
            RefreshOsUiAfterNetChange(compUid, bootUid);

        var connected = _router.IsNetworkConnected(compUid);
        var label = _router.GetConnectedNetworkLabel(compUid);
        comp.History.Add(string.IsNullOrEmpty(oxydComp.NetworkSsid)
            ? (connected ? $"Network set to Auto (Connected: {label})." : "Network set to Auto (Offline).")
            : (connected ? $"Connected to network '{oxydComp.NetworkSsid}'." : $"Configured SSID '{oxydComp.NetworkSsid}' (Offline / Check password)."));
    }

    private void HandleDiscoverableCommand(EntityUid compUid, TerminalProgramComponent comp, string? arg)
    {
        if (!_computerQuery.TryComp(compUid, out var oxydComp))
            return;

        if (string.IsNullOrWhiteSpace(arg) || arg.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            comp.History.Add($"discoverable: {(oxydComp.NetworkDiscoverable ? "ON (visible to netprobe)" : "OFF (hidden from netprobe)")}");
            return;
        }

        if (arg.Equals("on", StringComparison.OrdinalIgnoreCase) || arg.Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            oxydComp.NetworkDiscoverable = true;
            Dirty(compUid, oxydComp);
            comp.History.Add("discoverable: ON — this device now advertises itself to network probes.");
            return;
        }

        if (arg.Equals("off", StringComparison.OrdinalIgnoreCase) || arg.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            oxydComp.NetworkDiscoverable = false;
            Dirty(compUid, oxydComp);
            comp.History.Add("discoverable: OFF — this device is now hidden from network probes.");
            return;
        }

        comp.History.Add("Usage: discoverable [on|off|status]");
    }

    private void RefreshOsUiAfterNetChange(EntityUid compUid, EntityUid bootUid)
    {
        var hwEv = new ComputerHardwareChangedEvent(compUid);
        RaiseLocalEvent(bootUid, ref hwEv);
    }
}
