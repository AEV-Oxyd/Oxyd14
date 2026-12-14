using Content.Server._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Packets;
using Content.Shared._Oxyd.Computers.Programs;

namespace Content.Server._Oxyd.Computers.Programs;

public sealed partial class DeviceProgramsSystem
{
    [SubscribeLocalEvent]
    private void OnApcStartup(Entity<ApcControlProgramComponent> ent, ref ProgramStartupEvent args)
    {
        RequestApcStatus(args.ComputerUid, ent.Comp);
        UpdateApcUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnApcActivated(Entity<ApcControlProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        RequestApcStatus(args.ComputerUid, ent.Comp);
        UpdateApcUi(ent.Owner, args.ComputerUid, ent.Comp);
        SendApcAuthStatusToastIfLocked(ent, args.ComputerUid, actor: null);
    }

    [SubscribeLocalEvent]
    private void OnApcDeactivated(Entity<ApcControlProgramComponent> ent, ref ProgramDeactivatedEvent args)
    {
        RevokeAllApcSessionAuth(ent);
        UpdateApcUi(ent.Owner, args.ComputerUid, ent.Comp, skipRemoteStatusSync: true);
    }

    [SubscribeLocalEvent]
    private void OnApcTerminated(Entity<ApcControlProgramComponent> ent, ref ProgramTerminatedEvent args)
    {
        RevokeAllApcSessionAuth(ent);
    }

    private void RevokeAllApcSessionAuth(Entity<ApcControlProgramComponent> ent)
    {
        if (ent.Comp.AuthorizedTargetGuids.Count > 0 || !ent.Comp.Locked || ent.Comp.HasTelemetry)
        {
            ent.Comp.AuthorizedTargetGuids.Clear();
            ent.Comp.Locked = true;
            ent.Comp.HasTelemetry = false;
            ent.Comp.StatusMessage = string.Empty;
        }
    }

    private void SendApcAuthStatusToastIfLocked(Entity<ApcControlProgramComponent> ent, EntityUid compUid, EntityUid? actor)
    {
        GetAvailableApcTargets(compUid, ent.Comp, out var targetApcUid, out var targetGuid);
        if (targetApcUid == null)
            return;

        if (!IsApcTargetAuthorized(compUid, ent.Comp, targetApcUid.Value, targetGuid))
        {
            _computer.SendProgramActionToast(
                ent.Owner,
                "APC locked: authenticate via OS or swipe an authorized Engineering ID card.",
                actor,
                ComputerToastSeverity.Warning);
        }
    }

    private void OnApcBuiOpened(Entity<ApcControlProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        RequestApcStatus(compUid, ent.Comp, args.Actor);
        UpdateApcUi(ent.Owner, compUid, ent.Comp);
        SendApcAuthStatusToastIfLocked(ent, compUid, args.Actor);
    }

    [SubscribeLocalEvent]
    private void OnApcDeviceLink(Entity<ApcControlProgramComponent> ent, ref ProgramDeviceLinkReceivedEvent args)
    {
        if (!ApcStatusPacket.TryMatch(args.Packet, out var pkt))
            return;

        ent.Comp.HasTelemetry = true;
        ent.Comp.AreaName = ApcStatusPacket.GetAreaName(pkt, ent.Comp.AreaName);
        ent.Comp.MainBreakerEnabled = ApcStatusPacket.GetMainBreaker(pkt, ent.Comp.MainBreakerEnabled);
        ent.Comp.BreakerTripped = ApcStatusPacket.GetBreakerTripped(pkt, ent.Comp.BreakerTripped);
        ent.Comp.Locked = ApcStatusPacket.GetLocked(pkt, ent.Comp.Locked);
        ent.Comp.ChargePercent = ApcStatusPacket.GetChargePercent(pkt, ent.Comp.ChargePercent);
        ent.Comp.LoadWatts = ApcStatusPacket.GetLoadWatts(pkt, 0);
        ent.Comp.ExternalPowerState = ApcStatusPacket.GetExternalPower(pkt, "None");
        ent.Comp.StatusMessage = string.Empty;

        UpdateApcUi(ent.Owner, args.ComputerUid, ent.Comp, skipRemoteStatusSync: true);
    }

    [SubscribeLocalEvent]
    private void OnApcNetworkConnectionClosed(Entity<ApcControlProgramComponent> ent, ref NetworkConnectionClosedEvent ev)
    {
        if (ev.ConnectionType != NetworkConnectionType.DeviceControl)
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        var peerGuid = GetDeviceOrHostGuid(ev.PeerUid);
        if (!string.Equals(peerGuid, ent.Comp.SelectedTargetGuid, StringComparison.OrdinalIgnoreCase))
            return;

        ent.Comp.HasTelemetry = false;
        ent.Comp.Locked = true;
        ent.Comp.StatusMessage = $"Remote APC connection closed: {ev.Reason}";
        UpdateApcUi(ent.Owner, compUid, ent.Comp, skipRemoteStatusSync: true);
    }

    [SubscribeLocalEvent]
    private void OnApcCardReaderChanged(Entity<ApcControlProgramComponent> ent, ref ComputerCardReaderChangedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid || compUid != args.ComputerUid)
            return;

        GetAvailableApcTargets(compUid, ent.Comp, out var selectedApcUid, out var selectedGuid);
        if (selectedApcUid != null)
        {
            var isAuth = IsApcTargetAuthorized(compUid, ent.Comp, selectedApcUid.Value, selectedGuid);
            ent.Comp.Locked = !isAuth;
            if (!isAuth && _computer.GetInsertedIdCards(compUid).Count == 0)
                ent.Comp.StatusMessage = "ID card removed from slot — APC control locked.";
        }

        RequestApcStatus(compUid, ent.Comp);
        UpdateApcUi(ent.Owner, compUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnApcCardScanned(Entity<ApcControlProgramComponent> ent, ref ProgramCardScannedEvent relayed)
    {
        if (relayed.Handled)
            return;

        var cardUid = relayed.Card;
        var compUid = relayed.ComputerUid;
        GetAvailableApcTargets(compUid, ent.Comp, out var selectedApcUid, out var selectedGuid);
        if (selectedApcUid == null || string.IsNullOrEmpty(selectedGuid))
            return;

        if (CanIdCardAuthorizeDevice(cardUid, selectedApcUid.Value))
        {
            var cardName = MetaData(cardUid).EntityName;
            if (relayed.Retained)
            {
                ent.Comp.StatusMessage = $"ID card in slot ({cardName}) — authorized to {MetaData(selectedApcUid.Value).EntityName} [{selectedGuid}] while inserted.";
            }
            else
            {
                GrantEngineeringApcAuthorization(compUid, selectedGuid, selectedApcUid.Value, relayed.User);
                ent.Comp.StatusMessage = $"Authorized to {MetaData(selectedApcUid.Value).EntityName} [{selectedGuid}] via swiped ID ({cardName}).";
            }
            _popup.PopupEntity($"Authorized to {MetaData(selectedApcUid.Value).EntityName}.", relayed.HostUid, relayed.User);
        }
        else
        {
            ent.Comp.StatusMessage = $"Authorization denied for {MetaData(selectedApcUid.Value).EntityName}: ID card lacks Engineering/APC access.";
            _popup.PopupEntity("Access denied for selected APC.", relayed.HostUid, relayed.User);
        }

        relayed.Handled = true;
        RequestApcStatus(compUid, ent.Comp, relayed.User);
        UpdateApcUi(ent.Owner, compUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnApcOsAuthChanged(Entity<ApcControlProgramComponent> ent, ref ComputerOsAuthChangedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid || compUid != args.ComputerUid)
            return;

        UpdateApcUi(ent.Owner, compUid, ent.Comp);
        if (_computerQuery.TryComp(compUid, out var cComp) && cComp.ActiveProgram == ent.Owner)
        {
            GetAvailableApcTargets(compUid, ent.Comp, out var targetApcUid, out var targetGuid);
            if (targetApcUid != null)
            {
                var isAuth = IsApcTargetAuthorized(compUid, ent.Comp, targetApcUid.Value, targetGuid);
                _computer.SendProgramActionToast(
                    ent.Owner,
                    isAuth
                        ? $"APC control authorized via OS ({(string.IsNullOrWhiteSpace(cComp.OsAuthLabel) ? "Session" : cComp.OsAuthLabel)})."
                        : "APC control locked — authenticate via OS or swipe an Engineering ID card.",
                    null,
                    isAuth ? ComputerToastSeverity.Info : ComputerToastSeverity.Warning);
            }
        }
    }

    private void OnApcUiAction(Entity<ApcControlProgramComponent> ent, ref ApcControlActionMessage args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out var blockReason, checkHostLock: false))
        {
            ent.Comp.StatusMessage = blockReason;
            _computer.SendProgramActionToast(ent.Owner, blockReason, args.Actor);
            UpdateApcUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        switch (args.Action)
        {
            case ApcControlAction.SelectTarget:
                if (!string.IsNullOrWhiteSpace(args.Argument))
                {
                    var nextGuid = ComputerRateLimitSystem.Clamp(args.Argument.Trim(), 64);
                    if (!string.Equals(ent.Comp.SelectedTargetGuid, nextGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        ent.Comp.AuthorizedTargetGuids.Clear();
                        ent.Comp.Locked = true;
                        ent.Comp.HasTelemetry = false;
                    }
                    ent.Comp.SelectedTargetGuid = nextGuid;
                    ent.Comp.StatusMessage = string.Empty;
                }
                RequestApcStatus(compUid, ent.Comp, args.Actor);
                UpdateApcUi(ent.Owner, compUid, ent.Comp);
                SendApcAuthStatusToastIfLocked(ent, compUid, args.Actor);
                return;

            case ApcControlAction.SelectAccFile:
                ent.Comp.SelectedAccFilePath = string.IsNullOrWhiteSpace(args.Argument)
                    ? null
                    : ComputerRateLimitSystem.Clamp(args.Argument.Trim(), 192);
                UpdateApcUi(ent.Owner, compUid, ent.Comp);
                return;

            case ApcControlAction.AuthorizeWithAcc:
                GetAvailableApcTargets(compUid, ent.Comp, out var authApcUid, out var authApcGuid);
                if (authApcUid == null || string.IsNullOrEmpty(authApcGuid))
                {
                    ent.Comp.StatusMessage = "No target APC found.";
                    UpdateApcUi(ent.Owner, compUid, ent.Comp);
                    return;
                }

                var reqPath = !string.IsNullOrWhiteSpace(args.Argument) ? args.Argument.Trim() : ent.Comp.SelectedAccFilePath;
                if (!_computer.TryResolveAccFile(compUid, reqPath, out _, out var accFile))
                {
                    var accessible = _computer.GetAccessibleAccFiles(compUid);
                    if (accessible.Count == 0)
                    {
                        ent.Comp.StatusMessage = "Authorization failed: No .acc file found in /keys/.";
                        UpdateApcUi(ent.Owner, compUid, ent.Comp);
                        return;
                    }
                    accFile = accessible[0].File;
                }

                ent.Comp.SelectedAccFilePath = accFile.FullPath;
                if (CanAccFileAuthorizeDevice(accFile, authApcUid.Value))
                {
                    GrantEngineeringApcAuthorization(compUid, authApcGuid, authApcUid.Value, args.Actor);
                    ent.Comp.StatusMessage = $"Authorized to {MetaData(authApcUid.Value).EntityName} [{authApcGuid}] via {accFile.FullPath}.";
                }
                else
                {
                    ent.Comp.StatusMessage = $"Access denied: {accFile.FullPath} lacks required Engineering/APC access for {MetaData(authApcUid.Value).EntityName}.";
                }

                _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor);
                RequestApcStatus(compUid, ent.Comp, args.Actor);
                UpdateApcUi(ent.Owner, compUid, ent.Comp);
                SendApcAuthStatusToastIfLocked(ent, compUid, args.Actor);
                return;

            case ApcControlAction.RevokeAuth:
                GetAvailableApcTargets(compUid, ent.Comp, out _, out var revGuid);
                if (!string.IsNullOrEmpty(revGuid))
                {
                    ent.Comp.AuthorizedTargetGuids.Remove(revGuid);
                    ent.Comp.StatusMessage = $"Revoked remote session authorization for [{revGuid}].";
                    _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor);
                }
                UpdateApcUi(ent.Owner, compUid, ent.Comp);
                return;
        }

        GetAvailableApcTargets(compUid, ent.Comp, out var targetApcUid, out var targetGuid);
        var isAuthorized = targetApcUid != null && IsApcTargetAuthorized(compUid, ent.Comp, targetApcUid.Value, targetGuid);
        if (isAuthorized && ent.Comp.Locked)
            ent.Comp.Locked = false;

        if (!isAuthorized || ent.Comp.Locked)
        {
            ent.Comp.StatusMessage = "Action blocked: APC is LOCKED / UNAUTHORIZED. Swipe authorized ID card or authorize with a .acc file.";
            _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor);
            RequestApcStatus(compUid, ent.Comp, args.Actor);
            UpdateApcUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        switch (args.Action)
        {
            case ApcControlAction.Refresh:
                RequestApcStatus(compUid, ent.Comp, args.Actor);
                break;

            case ApcControlAction.ToggleBreaker:
                SendApcDeviceLink(compUid, ent.Comp, "toggle_breaker", string.Empty, args.Actor);
                break;

            case ApcControlAction.SetBreakerOn:
                SendApcDeviceLink(compUid, ent.Comp, "set_breaker", "on", args.Actor);
                break;

            case ApcControlAction.SetBreakerOff:
                SendApcDeviceLink(compUid, ent.Comp, "set_breaker", "off", args.Actor);
                break;

            case ApcControlAction.SaveLog:
                if (_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs))
                {
                    var textFile = new TextVirtualFile
                    {
                        Name = "apc_snapshot",
                        Extension = "txt",
                        Directory = "/logs/",
                        TextContent = $"Area: {ent.Comp.AreaName}\nBreaker: {(ent.Comp.MainBreakerEnabled ? "ENABLED" : "OFF")}\nCharge: {ent.Comp.ChargePercent:0.0}%\nLoad: {ent.Comp.LoadWatts} W\nExternal: {ent.Comp.ExternalPowerState}",
                        Size = 256
                    };
                    _fileSystem.TryWriteFile(driveUid.Value, textFile, fs);
                    ent.Comp.StatusMessage = "Saved APC telemetry snapshot to /logs/apc_snapshot.txt.";
                }
                else
                {
                    ent.Comp.StatusMessage = "Save failed: No hard drive installed.";
                }
                _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor);
                break;
        }

        UpdateApcUi(ent.Owner, compUid, ent.Comp);
    }

    private void RequestApcStatus(EntityUid compUid, ApcControlProgramComponent comp, EntityUid? actor = null)
    {
        SendApcDeviceLink(compUid, comp, "status", string.Empty, actor);
    }

    private void SendApcDeviceLink(EntityUid compUid, ApcControlProgramComponent comp, string cmd, string arg, EntityUid? actor)
    {
        var pkt = new ComputerPacket(cmd);
        pkt.Set("Argument", arg);

        GetAvailableApcTargets(compUid, comp, out var targetApcUid, out var targetGuid);
        var isLocalHostApc = _computerQuery.TryComp(compUid, out var cComp) && cComp.HostMachine == targetApcUid;

        if (!isLocalHostApc && targetApcUid is { Valid: true } remoteApcUid && Exists(remoteApcUid))
        {
            if (!EnsureRemoteDeviceConnection(compUid, remoteApcUid, actor, out var netErr))
            {
                comp.StatusMessage = $"Remote APC unreachable: {netErr}";
                return;
            }

            var isAuth = IsApcTargetAuthorized(compUid, comp, remoteApcUid, targetGuid);
            if (!isAuth)
            {
                comp.StatusMessage = "Authorization required for target APC.";
                return;
            }

            if (cmd is not ("status" or "status_request"))
                pkt.SetReference("RemoteAuthorizedComputer", compUid);

            DispatchPacketToRemoteHost(compUid, remoteApcUid, "ApcCommandSink", pkt, actor);
            SyncApcTelemetryFromTarget(compUid, comp, remoteApcUid, targetGuid);
            return;
        }

        var sent = _computer.TryInvokeDeviceLinkPort(compUid, "ApcCommandSink", isHostPort: true, cmd, arg, out var err, actor, pkt);
        if (!sent)
        {
            // Fallback to MachineCommandReceiver if host only defines generic sink
            sent = _computer.TryInvokeDeviceLinkPort(compUid, "MachineCommandReceiver", isHostPort: true, cmd, arg, out err, actor, pkt);
        }

        if (!sent && targetApcUid == null)
            comp.StatusMessage = $"DeviceLink error: {err}";
    }

    private void UpdateApcUi(EntityUid progUid, EntityUid compUid, ApcControlProgramComponent comp, bool skipRemoteStatusSync = false)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        var dlEnabled = _computerQuery.TryComp(compUid, out var cComp) && cComp.AllowDeviceLink && !cComp.DeviceLinkWireCut;
        var isRemoteConsole = cComp?.HostMachine == null || !_apcQuery.HasComp(cComp.HostMachine.Value);
        var hasGps = _dataServer.IsGpsServiceAvailable(compUid, out _);
        var targets = GetAvailableApcTargets(compUid, comp, out var selectedApcUid, out var selectedGuid, hasGps);
        var accFiles = GetAvailableAccFilePaths(compUid, ref comp.SelectedAccFilePath);
        var isAuthorized = selectedApcUid != null && IsApcTargetAuthorized(compUid, comp, selectedApcUid.Value, selectedGuid);

        if (isRemoteConsole && (!isAuthorized || selectedApcUid == null))
        {
            comp.HasTelemetry = false;
            comp.Locked = true;
            comp.AreaName = "LOCKED";
            comp.MainBreakerEnabled = false;
            comp.BreakerTripped = false;
            comp.ChargePercent = 0f;
            comp.LoadWatts = 0;
            comp.ExternalPowerState = "LOCKED";

            if (selectedApcUid == null && string.IsNullOrEmpty(comp.StatusMessage))
            {
                comp.StatusMessage = _router.HasActiveNetworkCard(compUid) && _router.IsNetworkConnected(compUid)
                    ? "No network-connected APCs reachable."
                    : "Network offline — active Station Network Router connection required.";
            }

            var lockedState = new ApcControlUiState(
                false,
                dlEnabled,
                "LOCKED",
                false,
                false,
                true,
                0f,
                0,
                "LOCKED",
                comp.StatusMessage,
                selectedGuid,
                false,
                comp.SelectedAccFilePath,
                accFiles,
                targets,
                true,
                hasGps);

            if (_ui.HasUi(progUid, ProgramUiKey.Key))
                _ui.SetUiState(progUid, ProgramUiKey.Key, lockedState);
            return;
        }

        if (selectedApcUid != null && !skipRemoteStatusSync && (isRemoteConsole || !comp.HasTelemetry))
        {
            SyncApcTelemetryFromTarget(compUid, comp, selectedApcUid.Value, selectedGuid);
            isAuthorized = IsApcTargetAuthorized(compUid, comp, selectedApcUid.Value, selectedGuid);
        }
        else if (selectedApcUid != null)
        {
            comp.Locked = !isAuthorized;
        }

        var state = new ApcControlUiState(
            comp.HasTelemetry,
            dlEnabled,
            comp.AreaName,
            comp.MainBreakerEnabled,
            comp.BreakerTripped,
            comp.Locked,
            comp.ChargePercent,
            comp.LoadWatts,
            comp.ExternalPowerState,
            comp.StatusMessage,
            selectedGuid,
            isAuthorized,
            comp.SelectedAccFilePath,
            accFiles,
            targets,
            isRemoteConsole,
            hasGps);

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
            _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }
}
