using System.Linq;
using Content.Server._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Packets;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Atmos;

namespace Content.Server._Oxyd.Computers.Programs;

public sealed partial class DeviceProgramsSystem
{
    [SubscribeLocalEvent]
    private void OnAtmosStartup(Entity<AtmosControlProgramComponent> ent, ref ProgramStartupEvent args)
    {
        SendAtmosDeviceLink(args.ComputerUid, ent.Comp, "status", string.Empty, null);
        UpdateAtmosUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    private void SendAtmosAuthStatusToastIfLocked(Entity<AtmosControlProgramComponent> ent, EntityUid compUid, EntityUid? actor)
    {
        GetAvailableAtmosTargets(compUid, ent.Comp, out var targetAlarmUid, out var targetAlarmGuid, out _, out var targetApcGuid);
        if (targetAlarmUid == null)
            return;

        if (!IsAtmosTargetAuthorized(compUid, ent.Comp, targetAlarmUid.Value, targetAlarmGuid, targetApcGuid))
        {
            _computer.SendProgramActionToast(
                ent.Owner,
                "Air Alarm locked: authenticate via OS or swipe an authorized Atmospherics ID card.",
                actor,
                ComputerToastSeverity.Warning);
        }
    }

    [SubscribeLocalEvent]
    private void OnAtmosActivated(Entity<AtmosControlProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        SendAtmosDeviceLink(args.ComputerUid, ent.Comp, "status", string.Empty, null);
        UpdateAtmosUi(ent.Owner, args.ComputerUid, ent.Comp);
        SendAtmosAuthStatusToastIfLocked(ent, args.ComputerUid, actor: null);
    }

    [SubscribeLocalEvent]
    private void OnAtmosDeactivated(Entity<AtmosControlProgramComponent> ent, ref ProgramDeactivatedEvent args)
    {
        RevokeAllAtmosSessionAuth(ent);
        UpdateAtmosUi(ent.Owner, args.ComputerUid, ent.Comp, skipRemoteStatusSync: true);
    }

    [SubscribeLocalEvent]
    private void OnAtmosTerminated(Entity<AtmosControlProgramComponent> ent, ref ProgramTerminatedEvent args)
    {
        RevokeAllAtmosSessionAuth(ent);
    }

    private void RevokeAllAtmosSessionAuth(Entity<AtmosControlProgramComponent> ent)
    {
        if (ent.Comp.AuthorizedTargetGuids.Count > 0 || !ent.Comp.Locked || ent.Comp.HasTelemetry)
        {
            ent.Comp.AuthorizedTargetGuids.Clear();
            ent.Comp.Vents.Clear();
            ent.Comp.Scrubbers.Clear();
            ent.Comp.Sensors.Clear();
            ent.Comp.Locked = true;
            ent.Comp.HasTelemetry = false;
            ent.Comp.StatusMessage = string.Empty;
            Dirty(ent);
        }
    }

    private void OnAtmosBuiOpened(Entity<AtmosControlProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        SendAtmosDeviceLink(compUid, ent.Comp, "status", string.Empty, args.Actor);
        UpdateAtmosUi(ent.Owner, compUid, ent.Comp);
        SendAtmosAuthStatusToastIfLocked(ent, compUid, args.Actor);
    }

    [SubscribeLocalEvent]
    private void OnAtmosDeviceLink(Entity<AtmosControlProgramComponent> ent, ref ProgramDeviceLinkReceivedEvent args)
    {
        if (!AirAlarmStatusPacket.TryMatch(args.Packet, out var pkt))
            return;

        ent.Comp.HasTelemetry = true;
        ent.Comp.AlarmLevel = AirAlarmStatusPacket.GetAlarmLevel(pkt, ent.Comp.AlarmLevel);
        ent.Comp.CurrentMode = AirAlarmStatusPacket.GetMode(pkt, ent.Comp.CurrentMode);
        ent.Comp.AutoMode = AirAlarmStatusPacket.GetAutoMode(pkt, ent.Comp.AutoMode);
        ent.Comp.Locked = AirAlarmStatusPacket.GetLocked(pkt, ent.Comp.Locked);
        ent.Comp.PressureKpa = AirAlarmStatusPacket.GetPressure(pkt, ent.Comp.PressureKpa);
        ent.Comp.TemperatureCelsius = AirAlarmStatusPacket.GetTemperatureC(pkt, ent.Comp.TemperatureCelsius);
        ent.Comp.VentCount = AirAlarmStatusPacket.GetVents(pkt, 0);
        ent.Comp.ScrubberCount = AirAlarmStatusPacket.GetScrubbers(pkt, 0);
        ent.Comp.SensorCount = AirAlarmStatusPacket.GetSensors(pkt, 0);
        ent.Comp.GasSummary = AirAlarmStatusPacket.GetGasSummary(pkt, ent.Comp.GasSummary);
        ent.Comp.Vents = AtmosControlCodec.DecodeVents(AirAlarmStatusPacket.GetVentsRaw(pkt));
        ent.Comp.Scrubbers = AtmosControlCodec.DecodeScrubbers(AirAlarmStatusPacket.GetScrubbersRaw(pkt));
        ent.Comp.Sensors = AtmosControlCodec.DecodeSensors(AirAlarmStatusPacket.GetSensorsRaw(pkt));
        ent.Comp.StatusMessage = string.Empty;
        Dirty(ent);

        UpdateAtmosUi(ent.Owner, args.ComputerUid, ent.Comp, skipRemoteStatusSync: true);
    }

    [SubscribeLocalEvent]
    private void OnAtmosNetworkConnectionClosed(Entity<AtmosControlProgramComponent> ent, ref NetworkConnectionClosedEvent ev)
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
        ent.Comp.StatusMessage = $"Remote Air Alarm connection closed: {ev.Reason}";
        Dirty(ent);
        UpdateAtmosUi(ent.Owner, compUid, ent.Comp, skipRemoteStatusSync: true);
    }

    [SubscribeLocalEvent]
    private void OnAtmosCardReaderChanged(Entity<AtmosControlProgramComponent> ent, ref ComputerCardReaderChangedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid || compUid != args.ComputerUid)
            return;

        GetAvailableAtmosTargets(compUid, ent.Comp, out var selectedAlarmUid, out var selectedGuid, out _, out var selectedApcGuid);
        if (selectedAlarmUid != null)
        {
            var isAuth = IsAtmosTargetAuthorized(compUid, ent.Comp, selectedAlarmUid.Value, selectedGuid, selectedApcGuid);
            ent.Comp.Locked = !isAuth;
            if (!isAuth && _computer.GetInsertedIdCards(compUid).Count == 0)
                ent.Comp.StatusMessage = "ID card removed from slot — Air Alarm control locked.";
            Dirty(ent);
        }

        SendAtmosDeviceLink(compUid, ent.Comp, "status", string.Empty, null);
        UpdateAtmosUi(ent.Owner, compUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnAtmosCardScanned(Entity<AtmosControlProgramComponent> ent, ref ProgramCardScannedEvent relayed)
    {
        if (relayed.Handled)
            return;

        var cardUid = relayed.Card;
        var compUid = relayed.ComputerUid;
        GetAvailableAtmosTargets(compUid, ent.Comp, out var selectedAlarmUid, out var selectedGuid, out var selectedApcUid, out var selectedApcGuid);
        if (selectedAlarmUid == null || string.IsNullOrEmpty(selectedGuid))
            return;

        var checkUid = selectedApcUid ?? selectedAlarmUid.Value;
        if (CanIdCardAuthorizeDevice(cardUid, checkUid) ||
            CanIdCardAuthorizeDevice(cardUid, selectedAlarmUid.Value))
        {
            var cardName = MetaData(cardUid).EntityName;
            if (relayed.Retained)
            {
                ent.Comp.StatusMessage = $"ID card in slot ({cardName}) — authorized to {MetaData(selectedAlarmUid.Value).EntityName} [APC {selectedApcGuid}] while inserted.";
            }
            else
            {
                GrantEngineeringApcAuthorization(compUid, selectedApcGuid, checkUid, relayed.User, selectedGuid, selectedAlarmUid.Value);
                ent.Comp.StatusMessage = $"Authorized to {MetaData(selectedAlarmUid.Value).EntityName} [APC {selectedApcGuid}] via swiped ID ({cardName}).";
            }
            _popup.PopupEntity($"Authorized to {MetaData(selectedAlarmUid.Value).EntityName}.", relayed.HostUid, relayed.User);
        }
        else
        {
            ent.Comp.StatusMessage = $"Authorization denied for {MetaData(selectedAlarmUid.Value).EntityName}: ID card lacks Atmos/Engineering access.";
            _popup.PopupEntity("Access denied for selected APC / Air Alarm.", relayed.HostUid, relayed.User);
        }

        relayed.Handled = true;
        Dirty(ent);
        SendAtmosDeviceLink(compUid, ent.Comp, "status", string.Empty, relayed.User);
        UpdateAtmosUi(ent.Owner, compUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnAtmosOsAuthChanged(Entity<AtmosControlProgramComponent> ent, ref ComputerOsAuthChangedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid || compUid != args.ComputerUid)
            return;

        UpdateAtmosUi(ent.Owner, compUid, ent.Comp);
        if (_computerQuery.TryComp(compUid, out var cComp) && cComp.ActiveProgram == ent.Owner)
        {
            GetAvailableAtmosTargets(compUid, ent.Comp, out var targetAlarmUid, out var targetAlarmGuid, out _, out var targetApcGuid);
            if (targetAlarmUid != null)
            {
                var isAuth = IsAtmosTargetAuthorized(compUid, ent.Comp, targetAlarmUid.Value, targetAlarmGuid, targetApcGuid);
                _computer.SendProgramActionToast(
                    ent.Owner,
                    isAuth
                        ? $"Air Alarm control authorized via OS ({(string.IsNullOrWhiteSpace(cComp.OsAuthLabel) ? "Session" : cComp.OsAuthLabel)})."
                        : "Air Alarm control locked — authenticate via OS or swipe an Atmospherics ID card.",
                    null,
                    isAuth ? ComputerToastSeverity.Info : ComputerToastSeverity.Warning);
            }
        }
    }

    private void OnAtmosUiAction(Entity<AtmosControlProgramComponent> ent, ref AtmosControlActionMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out var blockReason, checkHostLock: false))
        {
            ent.Comp.StatusMessage = blockReason;
            Dirty(ent);
            _computer.SendProgramActionToast(ent.Owner, blockReason, args.Actor);
            UpdateAtmosUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        switch (args.Action)
        {
            case AtmosControlAction.SelectTarget:
                if (!string.IsNullOrWhiteSpace(args.Argument))
                {
                    var nextGuid = ComputerRateLimitSystem.Clamp(args.Argument.Trim(), 64);
                    if (!string.Equals(ent.Comp.SelectedTargetGuid, nextGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        ent.Comp.AuthorizedTargetGuids.Clear();
                        ent.Comp.Vents.Clear();
                        ent.Comp.Scrubbers.Clear();
                        ent.Comp.Sensors.Clear();
                        ent.Comp.Locked = true;
                        ent.Comp.HasTelemetry = false;
                    }
                    ent.Comp.SelectedTargetGuid = nextGuid;
                    ent.Comp.StatusMessage = string.Empty;
                    Dirty(ent);
                }
                SendAtmosDeviceLink(compUid, ent.Comp, "status", string.Empty, args.Actor);
                UpdateAtmosUi(ent.Owner, compUid, ent.Comp);
                SendAtmosAuthStatusToastIfLocked(ent, compUid, args.Actor);
                return;

            case AtmosControlAction.SelectAccFile:
                ent.Comp.SelectedAccFilePath = string.IsNullOrWhiteSpace(args.Argument)
                    ? null
                    : ComputerRateLimitSystem.Clamp(args.Argument.Trim(), 192);
                Dirty(ent);
                UpdateAtmosUi(ent.Owner, compUid, ent.Comp);
                return;

            case AtmosControlAction.AuthorizeWithAcc:
                GetAvailableAtmosTargets(compUid, ent.Comp, out var authAlarmUid, out var authAlarmGuid, out var authApcUid, out var authApcGuid);
                if (authAlarmUid == null || string.IsNullOrEmpty(authAlarmGuid))
                {
                    ent.Comp.StatusMessage = "No target Air Alarm / APC found.";
                    UpdateAtmosUi(ent.Owner, compUid, ent.Comp);
                    return;
                }

                var reqPath = !string.IsNullOrWhiteSpace(args.Argument) ? args.Argument.Trim() : ent.Comp.SelectedAccFilePath;
                if (!_computer.TryResolveAccFile(compUid, reqPath, out _, out var accFile))
                {
                    var accessible = _computer.GetAccessibleAccFiles(compUid);
                    if (accessible.Count == 0)
                    {
                        ent.Comp.StatusMessage = "Authorization failed: No .acc file found in /keys/.";
                        UpdateAtmosUi(ent.Owner, compUid, ent.Comp);
                        return;
                    }
                    accFile = accessible[0].File;
                }

                ent.Comp.SelectedAccFilePath = accFile.FullPath;
                var checkUid = authApcUid ?? authAlarmUid.Value;
                if (CanAccFileAuthorizeDevice(accFile, checkUid) ||
                    CanAccFileAuthorizeDevice(accFile, authAlarmUid.Value))
                {
                    GrantEngineeringApcAuthorization(compUid, authApcGuid, checkUid, args.Actor, authAlarmGuid, authAlarmUid.Value);
                    ent.Comp.StatusMessage = $"Authorized to {MetaData(authAlarmUid.Value).EntityName} [APC {authApcGuid}] via {accFile.FullPath}.";
                }
                else
                {
                    ent.Comp.StatusMessage = $"Access denied: {accFile.FullPath} lacks required Atmos/Engineering access for {MetaData(authAlarmUid.Value).EntityName}.";
                }

                Dirty(ent);
                _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor);
                SendAtmosDeviceLink(compUid, ent.Comp, "status", string.Empty, args.Actor);
                UpdateAtmosUi(ent.Owner, compUid, ent.Comp);
                SendAtmosAuthStatusToastIfLocked(ent, compUid, args.Actor);
                return;

            case AtmosControlAction.RevokeAuth:
                GetAvailableAtmosTargets(compUid, ent.Comp, out _, out var revAlarmGuid, out _, out var revApcGuid);
                ent.Comp.AuthorizedTargetGuids.Remove(revAlarmGuid);
                ent.Comp.AuthorizedTargetGuids.Remove(revApcGuid);
                ent.Comp.StatusMessage = $"Revoked remote session authorization for [{revApcGuid}].";
                Dirty(ent);
                _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor);
                UpdateAtmosUi(ent.Owner, compUid, ent.Comp);
                return;
        }

        GetAvailableAtmosTargets(compUid, ent.Comp, out var targetAlarmUid, out var targetAlarmGuid, out _, out var targetApcGuid);
        var isAuthorized = targetAlarmUid != null &&
                           IsAtmosTargetAuthorized(compUid, ent.Comp, targetAlarmUid.Value, targetAlarmGuid, targetApcGuid);
        if (isAuthorized && ent.Comp.Locked)
            ent.Comp.Locked = false;

        if (!isAuthorized || ent.Comp.Locked)
        {
            ent.Comp.StatusMessage = "Action blocked: Air Alarm / APC is LOCKED. Swipe authorized ID card or authorize with a .acc file.";
            _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor);
            SendAtmosDeviceLink(compUid, ent.Comp, "status", string.Empty, args.Actor);
            UpdateAtmosUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        switch (args.Action)
        {
            case AtmosControlAction.Refresh:
                SendAtmosDeviceLink(compUid, ent.Comp, "status", string.Empty, args.Actor);
                break;
            case AtmosControlAction.SetModeFiltering:
                SendAtmosDeviceLink(compUid, ent.Comp, "set_mode", "Filtering", args.Actor);
                break;
            case AtmosControlAction.SetModeWideFiltering:
                SendAtmosDeviceLink(compUid, ent.Comp, "set_mode", "WideFiltering", args.Actor);
                break;
            case AtmosControlAction.SetModeFill:
                SendAtmosDeviceLink(compUid, ent.Comp, "set_mode", "Fill", args.Actor);
                break;
            case AtmosControlAction.SetModePanic:
                SendAtmosDeviceLink(compUid, ent.Comp, "set_mode", "Panic", args.Actor);
                break;
            case AtmosControlAction.SetModeNone:
                SendAtmosDeviceLink(compUid, ent.Comp, "set_mode", "None", args.Actor);
                break;
            case AtmosControlAction.ToggleAutoMode:
                SendAtmosDeviceLink(compUid, ent.Comp, "set_auto_mode", (!ent.Comp.AutoMode).ToString(), args.Actor);
                break;
            case AtmosControlAction.ResyncDevices:
                SendAtmosDeviceLink(compUid, ent.Comp, "resync_devices", string.Empty, args.Actor);
                break;
            case AtmosControlAction.SaveLog:
                if (_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs))
                {
                    var textFile = new TextVirtualFile
                    {
                        Name = "atmos_snapshot",
                        Extension = "txt",
                        Directory = "/logs/",
                        TextContent = $"Alarm: {ent.Comp.AlarmLevel}\nMode: {ent.Comp.CurrentMode} (Auto: {ent.Comp.AutoMode})\nPressure: {ent.Comp.PressureKpa:0.0} kPa | Temp: {ent.Comp.TemperatureCelsius:0.0} C\n{ent.Comp.GasSummary}",
                        Size = 256
                    };
                    _fileSystem.TryWriteFile(driveUid.Value, textFile, fs);
                    ent.Comp.StatusMessage = "Saved Air Alarm telemetry to /logs/atmos_snapshot.txt.";
                }
                else
                {
                    ent.Comp.StatusMessage = "Save failed: No hard drive installed.";
                }
                _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor);
                break;
        }

        UpdateAtmosUi(ent.Owner, compUid, ent.Comp);
    }

    private bool TryAuthorizeAtmosAction(Entity<AtmosControlProgramComponent> ent, EntityUid actor, out EntityUid compUid)
    {
        compUid = EntityUid.Invalid;
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } cu)
            return false;

        if (!_computer.CanExecuteProgramAction(ent.Owner, actor, out _, checkHostLock: false))
            return false;

        compUid = cu;
        GetAvailableAtmosTargets(compUid, ent.Comp, out var targetAlarmUid, out var targetAlarmGuid, out _, out var targetApcGuid);
        var isAuthorized = targetAlarmUid != null &&
                           IsAtmosTargetAuthorized(compUid, ent.Comp, targetAlarmUid.Value, targetAlarmGuid, targetApcGuid);
        if (isAuthorized && ent.Comp.Locked)
            ent.Comp.Locked = false;

        return isAuthorized && !ent.Comp.Locked;
    }

    private static AtmosThresholdDto SanitizeThresholdDto(AtmosThresholdDto? raw)
    {
        if (raw == null)
            return new AtmosThresholdDto(true, false, 0f, false, 0f, false, 0f, false, 0f);

        static float Clean(float v) => float.IsFinite(v) ? Math.Clamp(v, 0f, 100000f) : 0f;
        return new AtmosThresholdDto(
            raw.Ignore,
            raw.LowerDangerEnabled,
            Clean(raw.LowerDanger),
            raw.LowerWarningEnabled,
            Clean(raw.LowerWarning),
            raw.UpperWarningEnabled,
            Clean(raw.UpperWarning),
            raw.UpperDangerEnabled,
            Clean(raw.UpperDanger));
    }

    private void OnAtmosUpdateVent(Entity<AtmosControlProgramComponent> ent, ref AtmosUpdateVentMessage args)
    {
        if (!TryAuthorizeAtmosAction(ent, args.Actor, out var compUid))
            return;

        if (!float.IsFinite(args.ExternalPressureBound) || !float.IsFinite(args.InternalPressureBound))
            return;

        var extBound = Math.Clamp(args.ExternalPressureBound, 0f, 5000f);
        var intBound = Math.Clamp(args.InternalPressureBound, 0f, 5000f);

        var dto = new AtmosVentEntryDto(
            args.AddressId,
            string.Empty,
            args.Enabled,
            args.PumpDirection,
            args.PressureChecks,
            extBound,
            intBound);

        var cmd = args.ApplyToAll ? "set_all_vents" : "set_vent";
        var pkt = new ComputerPacket(cmd);
        pkt.Set("VentRaw", AtmosControlCodec.EncodeVents([dto]));
        SendAtmosDeviceLinkPacket(compUid, ent.Comp, cmd, string.Empty, args.Actor, pkt);
        UpdateAtmosUi(ent.Owner, compUid, ent.Comp);
    }

    private void OnAtmosUpdateScrubber(Entity<AtmosControlProgramComponent> ent, ref AtmosUpdateScrubberMessage args)
    {
        if (!TryAuthorizeAtmosAction(ent, args.Actor, out var compUid))
            return;

        if (!float.IsFinite(args.VolumeRate))
            return;

        var safeVol = Math.Clamp(args.VolumeRate, 0f, 200f);
        var safeGases = new List<Gas>();
        if (args.FilterGases != null)
        {
            foreach (var g in args.FilterGases)
            {
                if (Enum.IsDefined(g) && !safeGases.Contains(g))
                    safeGases.Add(g);
            }
        }

        var dto = new AtmosScrubberEntryDto(
            args.AddressId,
            string.Empty,
            args.Enabled,
            args.PumpDirection,
            safeVol,
            args.WideNet,
            false,
            safeGases);

        var cmd = args.ApplyToAll ? "set_all_scrubbers" : "set_scrubber";
        var pkt = new ComputerPacket(cmd);
        pkt.Set("ScrubberRaw", AtmosControlCodec.EncodeScrubbers([dto]));
        SendAtmosDeviceLinkPacket(compUid, ent.Comp, cmd, string.Empty, args.Actor, pkt);
        UpdateAtmosUi(ent.Owner, compUid, ent.Comp);
    }

    private void OnAtmosUpdateSensorThreshold(Entity<AtmosControlProgramComponent> ent, ref AtmosUpdateSensorThresholdMessage args)
    {
        if (!TryAuthorizeAtmosAction(ent, args.Actor, out var compUid))
            return;

        if (args.Threshold == null || !Enum.IsDefined(args.ThresholdType))
            return;

        if (args.Gas is { } gasVal && !Enum.IsDefined(gasVal))
            return;

        var cleanThreshold = SanitizeThresholdDto(args.Threshold);

        var cmd = args.ApplyToAll ? "set_all_thresholds" : "set_threshold";
        var pkt = new ComputerPacket(cmd);
        pkt.Set("AddressId", args.AddressId);
        pkt.Set("ThresholdType", (int) args.ThresholdType);
        pkt.Set("Gas", args.Gas is { } g ? (int) g : -1);
        pkt.Set("ThresholdRaw", AtmosControlCodec.EncodeThreshold(cleanThreshold));
        SendAtmosDeviceLinkPacket(compUid, ent.Comp, cmd, string.Empty, args.Actor, pkt);
        UpdateAtmosUi(ent.Owner, compUid, ent.Comp);
    }

    private void OnAtmosSaveTemplate(Entity<AtmosControlProgramComponent> ent, ref AtmosSaveTemplateMessage args)
    {
        if (!_rateLimit.TryConsume(args.Actor, ComputerRateLimitSystem.KeyGeneral))
            return;

        if (!TryAuthorizeAtmosAction(ent, args.Actor, out var compUid))
            return;

        var kind = args.Kind;
        var cleanName = (args.Name ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanName))
        {
            cleanName = kind switch
            {
                AtmosTemplateKind.Vent => "Vent",
                AtmosTemplateKind.Scrubber => "Scrubber",
                _ => "Sensor"
            };
        }

        if (cleanName.Length > 24)
            cleanName = cleanName[..24];

        var safeVent = SanitizeVentTemplate(args.Vent);
        var safeScrubber = SanitizeScrubberTemplate(args.Scrubber);
        var safeSensor = SanitizeSensorTemplate(args.Sensor);

        // Single active template slot: saving replaces any previous template.
        ent.Comp.Templates.Clear();
        ent.Comp.Templates.Add(new AtmosTemplateEntryDto(cleanName, kind, safeVent, safeScrubber, safeSensor));
        Dirty(ent);
        UpdateAtmosUi(ent.Owner, compUid, ent.Comp);
    }

    private static float SanitizeFiniteFloat(float value, float min, float max, float fallback = 0f)
        => float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    private static AtmosVentEntryDto? SanitizeVentTemplate(AtmosVentEntryDto? v)
    {
        if (v == null)
            return null;

        return new AtmosVentEntryDto(
            v.AddressId,
            ComputerRateLimitSystem.Clamp(v.DisplayAddress, 64),
            v.Enabled,
            v.PumpDirection,
            v.PressureChecks,
            SanitizeFiniteFloat(v.ExternalPressureBound, 0f, 10000f, 101.325f),
            SanitizeFiniteFloat(v.InternalPressureBound, 0f, 10000f, 0f));
    }

    private static AtmosScrubberEntryDto? SanitizeScrubberTemplate(AtmosScrubberEntryDto? s)
    {
        if (s == null)
            return null;

        var gases = s.FilterGases != null
            ? s.FilterGases.Distinct().Take(16).ToList()
            : new List<Gas>();

        return new AtmosScrubberEntryDto(
            s.AddressId,
            ComputerRateLimitSystem.Clamp(s.DisplayAddress, 64),
            s.Enabled,
            s.PumpDirection,
            SanitizeFiniteFloat(s.VolumeRate, 0f, 2000f, 200f),
            s.WideNet,
            s.PanicWireCut,
            gases);
    }

    private static AtmosSensorTemplateDto? SanitizeSensorTemplate(AtmosSensorTemplateDto? sens)
    {
        if (sens == null)
            return null;

        var gasThresholds = new Dictionary<Gas, AtmosThresholdDto>();
        if (sens.GasThresholds != null)
        {
            foreach (var (gas, thresh) in sens.GasThresholds.Take(16))
                gasThresholds[gas] = SanitizeThresholdDto(thresh);
        }

        return new AtmosSensorTemplateDto(
            SanitizeThresholdDto(sens.PressureThreshold),
            SanitizeThresholdDto(sens.TemperatureThreshold),
            gasThresholds);
    }

    private void OnAtmosDeleteTemplate(Entity<AtmosControlProgramComponent> ent, ref AtmosDeleteTemplateMessage args)
    {
        if (!TryAuthorizeAtmosAction(ent, args.Actor, out var compUid))
            return;

        ent.Comp.Templates.Clear();
        Dirty(ent);
        UpdateAtmosUi(ent.Owner, compUid, ent.Comp);
    }

    private void OnAtmosApplyTemplate(Entity<AtmosControlProgramComponent> ent, ref AtmosApplyTemplateMessage args)
    {
        if (!TryAuthorizeAtmosAction(ent, args.Actor, out var compUid))
            return;

        var kind = args.Kind;
        var template = ent.Comp.Templates.FirstOrDefault(t => t.Kind == kind);
        if (template == null)
            return;

        switch (template.Kind)
        {
            case AtmosTemplateKind.Vent when template.Vent is { } v:
                var ventDto = new AtmosVentEntryDto(
                    args.TargetAddressId ?? v.AddressId,
                    string.Empty,
                    v.Enabled,
                    v.PumpDirection,
                    v.PressureChecks,
                    v.ExternalPressureBound,
                    v.InternalPressureBound);
                var ventCmd = args.ApplyToAll ? "set_all_vents" : "set_vent";
                var ventPkt = new ComputerPacket(ventCmd);
                ventPkt.Set("VentRaw", AtmosControlCodec.EncodeVents([ventDto]));
                SendAtmosDeviceLinkPacket(compUid, ent.Comp, ventCmd, string.Empty, args.Actor, ventPkt);
                break;

            case AtmosTemplateKind.Scrubber when template.Scrubber is { } s:
                var scrubDto = new AtmosScrubberEntryDto(
                    args.TargetAddressId ?? s.AddressId,
                    string.Empty,
                    s.Enabled,
                    s.PumpDirection,
                    s.VolumeRate,
                    s.WideNet,
                    false,
                    new List<Gas>(s.FilterGases));
                var scrubCmd = args.ApplyToAll ? "set_all_scrubbers" : "set_scrubber";
                var scrubPkt = new ComputerPacket(scrubCmd);
                scrubPkt.Set("ScrubberRaw", AtmosControlCodec.EncodeScrubbers([scrubDto]));
                SendAtmosDeviceLinkPacket(compUid, ent.Comp, scrubCmd, string.Empty, args.Actor, scrubPkt);
                break;

            case AtmosTemplateKind.Sensor when template.Sensor is { } sens:
                var sensCmd = args.ApplyToAll ? "apply_sensor_template_all" : "apply_sensor_template";
                var sensPkt = new ComputerPacket(sensCmd);
                if (args.TargetAddressId is { } tid)
                    sensPkt.Set("AddressId", tid);
                sensPkt.Set("PressureThreshold", AtmosControlCodec.EncodeThreshold(sens.PressureThreshold));
                sensPkt.Set("TemperatureThreshold", AtmosControlCodec.EncodeThreshold(sens.TemperatureThreshold));
                var gasRaw = string.Join("~", sens.GasThresholds.Select(kv => $"{(int) kv.Key}={AtmosControlCodec.EncodeThreshold(kv.Value)}"));
                sensPkt.Set("GasThresholds", gasRaw);
                SendAtmosDeviceLinkPacket(compUid, ent.Comp, sensCmd, string.Empty, args.Actor, sensPkt);
                break;
        }

        UpdateAtmosUi(ent.Owner, compUid, ent.Comp);
    }

    private void SendAtmosDeviceLink(EntityUid compUid, AtmosControlProgramComponent comp, string cmd, string arg, EntityUid? actor)
    {
        var pkt = new ComputerPacket(cmd);
        pkt.Set("Argument", arg);
        SendAtmosDeviceLinkPacket(compUid, comp, cmd, arg, actor, pkt);
    }

    private void SendAtmosDeviceLinkPacket(EntityUid compUid, AtmosControlProgramComponent comp, string cmd, string arg, EntityUid? actor, ComputerPacket pkt)
    {
        GetAvailableAtmosTargets(compUid, comp, out var targetAlarmUid, out var targetAlarmGuid, out _, out var targetApcGuid);
        var isLocalHostAlarm = _computerQuery.TryComp(compUid, out var cComp) && cComp.HostMachine == targetAlarmUid;

        if (!isLocalHostAlarm && targetAlarmUid is { Valid: true } remoteAlarmUid && Exists(remoteAlarmUid))
        {
            if (!EnsureRemoteDeviceConnection(compUid, remoteAlarmUid, actor, out var netErr))
            {
                comp.StatusMessage = $"Remote Air Alarm unreachable: {netErr}";
                return;
            }

            var isAuth = IsAtmosTargetAuthorized(compUid, comp, remoteAlarmUid, targetAlarmGuid, targetApcGuid);
            if (!isAuth)
            {
                comp.StatusMessage = "Authorization required for target Air Alarm.";
                return;
            }

            if (cmd is not ("status" or "status_request"))
                pkt.SetReference("RemoteAuthorizedComputer", compUid);

            DispatchPacketToRemoteHost(compUid, remoteAlarmUid, "AirAlarmCommandSink", pkt, actor);
            SyncAtmosTelemetryFromTarget(compUid, comp, remoteAlarmUid, targetAlarmGuid, targetApcGuid);
            return;
        }

        var sent = _computer.TryInvokeDeviceLinkPort(compUid, "AirAlarmCommandSink", isHostPort: true, cmd, arg, out var err, actor, pkt);
        if (!sent)
            sent = _computer.TryInvokeDeviceLinkPort(compUid, "MachineCommandReceiver", isHostPort: true, cmd, arg, out err, actor, pkt);

        if (!sent && targetAlarmUid == null)
            comp.StatusMessage = $"DeviceLink error: {err}";
    }

    private void UpdateAtmosUi(EntityUid progUid, EntityUid compUid, AtmosControlProgramComponent comp, bool skipRemoteStatusSync = false)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        var dlEnabled = _computerQuery.TryComp(compUid, out var cComp) && cComp.AllowDeviceLink && !cComp.DeviceLinkWireCut;
        var isRemoteConsole = cComp?.HostMachine == null || !_airAlarmQuery.HasComp(cComp.HostMachine.Value);
        var hasGps = _dataServer.IsGpsServiceAvailable(compUid, out _);
        var targets = GetAvailableAtmosTargets(compUid, comp, out var selectedAlarmUid, out var selectedAlarmGuid, out _, out var selectedApcGuid, hasGps);
        var accFiles = GetAvailableAccFilePaths(compUid, ref comp.SelectedAccFilePath);
        var isAuthorized = selectedAlarmUid != null &&
                           IsAtmosTargetAuthorized(compUid, comp, selectedAlarmUid.Value, selectedAlarmGuid, selectedApcGuid);

        if (isRemoteConsole && (!isAuthorized || selectedAlarmUid == null))
        {
            comp.HasTelemetry = false;
            comp.Locked = true;
            comp.AlarmLevel = "LOCKED";
            comp.CurrentMode = "LOCKED";
            comp.AutoMode = false;
            comp.PressureKpa = 0f;
            comp.TemperatureCelsius = 0f;
            comp.VentCount = 0;
            comp.ScrubberCount = 0;
            comp.SensorCount = 0;
            comp.GasSummary = string.Empty;
            comp.Vents.Clear();
            comp.Scrubbers.Clear();
            comp.Sensors.Clear();
            comp.Templates.Clear();

            if (selectedAlarmUid == null && string.IsNullOrEmpty(comp.StatusMessage))
            {
                comp.StatusMessage = _router.HasActiveNetworkCard(compUid) && _router.IsNetworkConnected(compUid)
                    ? "No network-connected Air Alarms reachable."
                    : "Network offline — active Station Network Router connection required.";
            }

            var lockedState = new AtmosControlUiState(
                false,
                dlEnabled,
                "LOCKED",
                "LOCKED",
                false,
                true,
                0f,
                0f,
                0,
                0,
                0,
                string.Empty,
                comp.StatusMessage,
                new List<AtmosVentEntryDto>(),
                new List<AtmosScrubberEntryDto>(),
                new List<AtmosSensorEntryDto>(),
                new List<AtmosTemplateEntryDto>(),
                selectedAlarmGuid,
                selectedApcGuid,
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

        if (selectedAlarmUid != null && !skipRemoteStatusSync && (isRemoteConsole || !comp.HasTelemetry))
        {
            SyncAtmosTelemetryFromTarget(compUid, comp, selectedAlarmUid.Value, selectedAlarmGuid, selectedApcGuid);
            isAuthorized = IsAtmosTargetAuthorized(compUid, comp, selectedAlarmUid.Value, selectedAlarmGuid, selectedApcGuid);
        }
        else if (selectedAlarmUid != null)
        {
            comp.Locked = !isAuthorized;
        }

        var state = new AtmosControlUiState(
            comp.HasTelemetry,
            dlEnabled,
            comp.AlarmLevel,
            comp.CurrentMode,
            comp.AutoMode,
            comp.Locked,
            comp.PressureKpa,
            comp.TemperatureCelsius,
            comp.VentCount,
            comp.ScrubberCount,
            comp.SensorCount,
            comp.GasSummary,
            comp.StatusMessage,
            new List<AtmosVentEntryDto>(comp.Vents),
            new List<AtmosScrubberEntryDto>(comp.Scrubbers),
            new List<AtmosSensorEntryDto>(comp.Sensors),
            new List<AtmosTemplateEntryDto>(comp.Templates),
            selectedAlarmGuid,
            selectedApcGuid,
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
