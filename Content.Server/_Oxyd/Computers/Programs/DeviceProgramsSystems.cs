using System.Globalization;
using System.Linq;
using System.Numerics;
using Content.Server._Oxyd.Computers.Hardware;
using Content.Server._Oxyd.Computers.Network;
using Content.Server._Oxyd.Computers.Servers;
using Content.Server.Atmos.Monitor.Components;
using Content.Server.Power.Components;
using Content.Server.Power.EntitySystems;
using Content.Server.Research.Systems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Packets;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Access;
using Content.Shared.Access.Components;
using Content.Shared.Access.Systems;
using Content.Shared.Atmos;
using Content.Shared.Atmos.Monitor;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.DeviceLinking;
using Content.Shared.DeviceLinking.Components;
using Content.Shared.DeviceLinking.Events;
using Content.Shared.DeviceLinking.Systems;
using Content.Shared.Interaction;
using Content.Shared.Lathe;
using Content.Shared.Lock;
using Content.Shared.PDA;
using Content.Shared.Popups;
using Content.Shared.Research.Components;
using Content.Shared.Research.Prototypes;
using Content.Shared.StationRecords;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers.Programs;

/// <summary>
/// Pure DeviceLink + Hard-Drive file systems for APC Control, Air Alarm Control, and Autolathe Control.
/// Supports both local embedded host control and remote station APC / Atmos control with per-APC
/// authorization via .acc files or ID card swipes.
/// </summary>
public sealed partial class DeviceProgramsSystem : EntitySystem
{
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private SharedFileSystemSystem _fileSystem = default!;
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private DataServerSystem _dataServer = default!;
    [Dependency] private AccessReaderSystem _accessReader = default!;
    [Dependency] private LockSystem _lock = default!;
    [Dependency] private ItemSlotsSystem _itemSlots = default!;
    [Dependency] private DeviceLinkSystem _deviceLink = default!;
    [Dependency] private SharedAudioSystem _audio = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;

    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<ApcComponent> _apcQuery = default!;
    [Dependency] private EntityQuery<AirAlarmComponent> _airAlarmQuery = default!;
    [Dependency] private EntityQuery<IdCardComponent> _idCardQuery = default!;

    private static readonly ProtoId<SourcePortPrototype> PortComputerCommandSender = "ComputerCommandSender";

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<ApcControlProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnApcBuiOpened);
            subs.Event<ApcControlActionMessage>(OnApcUiAction);
        });

        Subs.BuiEvents<AtmosControlProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnAtmosBuiOpened);
            subs.Event<AtmosControlActionMessage>(OnAtmosUiAction);
            subs.Event<AtmosUpdateVentMessage>(OnAtmosUpdateVent);
            subs.Event<AtmosUpdateScrubberMessage>(OnAtmosUpdateScrubber);
            subs.Event<AtmosUpdateSensorThresholdMessage>(OnAtmosUpdateSensorThreshold);
            subs.Event<AtmosSaveTemplateMessage>(OnAtmosSaveTemplate);
            subs.Event<AtmosDeleteTemplateMessage>(OnAtmosDeleteTemplate);
            subs.Event<AtmosApplyTemplateMessage>(OnAtmosApplyTemplate);
        });

        Subs.BuiEvents<LatheControlProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnLatheBuiOpened);
            subs.Event<LatheControlActionMessage>(OnLatheUiAction);
        });
    }

    // =========================================================================
    // APC CONTROL
    // =========================================================================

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
        if (ent.Comp.AuthorizedTargetGuids.Count > 0 || !ent.Comp.Locked)
        {
            ent.Comp.AuthorizedTargetGuids.Clear();
            ent.Comp.Locked = true;
            ent.Comp.StatusMessage = string.Empty;
            Dirty(ent);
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
        Dirty(ent);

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
        Dirty(ent);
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
            Dirty(ent);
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
        Dirty(ent);
        RequestApcStatus(compUid, ent.Comp, relayed.User);
        UpdateApcUi(ent.Owner, compUid, ent.Comp);
    }

    private void OnApcUiAction(Entity<ApcControlProgramComponent> ent, ref ApcControlActionMessage args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out var blockReason, checkHostLock: false))
        {
            ent.Comp.StatusMessage = blockReason;
            Dirty(ent);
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
                    }
                    ent.Comp.SelectedTargetGuid = nextGuid;
                    ent.Comp.StatusMessage = string.Empty;
                    Dirty(ent);
                }
                RequestApcStatus(compUid, ent.Comp, args.Actor);
                UpdateApcUi(ent.Owner, compUid, ent.Comp);
                SendApcAuthStatusToastIfLocked(ent, compUid, args.Actor);
                return;

            case ApcControlAction.SelectAccFile:
                ent.Comp.SelectedAccFilePath = string.IsNullOrWhiteSpace(args.Argument)
                    ? null
                    : ComputerRateLimitSystem.Clamp(args.Argument.Trim(), 192);
                Dirty(ent);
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

                Dirty(ent);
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
                    Dirty(ent);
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
            if (isAuth && cmd is not ("status" or "status_request"))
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

        if (selectedApcUid != null && !skipRemoteStatusSync && (isRemoteConsole || !comp.HasTelemetry))
        {
            SyncApcTelemetryFromTarget(compUid, comp, selectedApcUid.Value, selectedGuid);
            isAuthorized = IsApcTargetAuthorized(compUid, comp, selectedApcUid.Value, selectedGuid);
        }
        else if (selectedApcUid != null)
        {
            comp.Locked = !isAuthorized;
        }
        else if (isRemoteConsole)
        {
            comp.HasTelemetry = false;
            comp.Locked = true;
            if (string.IsNullOrEmpty(comp.StatusMessage))
                comp.StatusMessage = _router.HasActiveNetworkCard(compUid) && _router.IsNetworkConnected(compUid)
                    ? "No network-connected APCs reachable."
                    : "Network offline — active Station Network Router connection required.";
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

    // =========================================================================
    // ATMOS / AIR ALARM CONTROL
    // =========================================================================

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

    // =========================================================================
    // PER-APC / PER-DEVICE AUTHORIZATION & REMOTE DISCOVERY HELPERS
    // =========================================================================

    private string GetDeviceOrHostGuid(EntityUid deviceUid)
    {
        if (TryComp<EmbeddedComputerHostComponent>(deviceUid, out var host) &&
            _computer.EnsureComputerBoundToHost((deviceUid, host), out var compUid))
        {
            return _router.EnsureDeviceGuid(compUid);
        }

        return _router.EnsureDeviceGuid(deviceUid);
    }

    private EntityUid? ResolveGoverningApc(
        EntityUid alarmUid,
        List<(EntityUid Uid, EntityUid? GridUid, Vector2 MapPos)>? cachedApcs = null)
    {
        if (TryComp<ApcPowerReceiverComponent>(alarmUid, out var recv) &&
            recv.Provider is { } provider &&
            Exists(provider.Owner) &&
            _apcQuery.HasComp(provider.Owner))
        {
            return provider.Owner;
        }

        var alarmXform = Transform(alarmUid);
        EntityUid? bestApc = null;
        var bestDistSq = float.MaxValue;
        var alarmCoords = _transform.GetMapCoordinates(alarmUid, alarmXform);

        if (cachedApcs != null)
        {
            foreach (var (apcUid, apcGrid, apcPos) in cachedApcs)
            {
                if (alarmXform.GridUid != null && apcGrid != null && apcGrid != alarmXform.GridUid)
                    continue;

                var dSq = (apcPos - alarmCoords.Position).LengthSquared();
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    bestApc = apcUid;
                }
            }

            return bestApc;
        }

        foreach (var apc in _router.GetReachableDevicesWithComp<ApcComponent>(alarmUid))
        {
            var apcXform = Transform(apc.Owner);
            if (alarmXform.GridUid != null && apcXform.GridUid != null && apcXform.GridUid != alarmXform.GridUid)
                continue;

            var dSq = (_transform.GetMapCoordinates(apc.Owner, apcXform).Position - alarmCoords.Position).LengthSquared();
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                bestApc = apc.Owner;
            }
        }

        return bestApc;
    }

    private bool EnsureRemoteDeviceConnection(EntityUid clientCompUid, EntityUid targetHostUid, EntityUid? actor, out string error)
    {
        error = string.Empty;
        if (_computerQuery.TryComp(clientCompUid, out var cComp) && cComp.HostMachine == targetHostUid)
            return true;

        if (_router.HasActiveConnection(clientCompUid, targetHostUid, NetworkConnectionType.DeviceControl))
        {
            if (_router.CanConnect(clientCompUid, targetHostUid, out _, out error))
                return true;

            _router.CloseConnectionsBetween(clientCompUid, targetHostUid, NetworkConnectionType.DeviceControl, error);
            return false;
        }

        if (TryComp<EmbeddedComputerHostComponent>(targetHostUid, out var host) &&
            _computer.EnsureComputerBoundToHost((targetHostUid, host), out var targetCompUid) &&
            _computerQuery.TryComp(targetCompUid, out var targetComp))
        {
            if (!targetComp.AllowRemoteControl || targetComp.RemoteControlWireCut || targetComp.PowerWireCut)
            {
                error = "Target remote control disabled or wire severed.";
                return false;
            }
        }

        _computer.GetEffectiveSessionCredentials(clientCompUid, out var heldTags, out _, includeBareMetalPassiveAcc: true);
        var creds = new NetworkConnectionCredentials
        {
            AccessTags = heldTags,
            Actor = actor,
            AllowPublicRead = true,
            Description = $"DeviceControl: {MetaData(targetHostUid).EntityName}"
        };

        return _router.AttemptConnection(
            clientCompUid,
            targetHostUid,
            NetworkConnectionType.DeviceControl,
            creds,
            out _,
            out _,
            out error,
            registerPersistentConnection: true);
    }

    private bool IsTargetRemoteControlEnabled(EntityUid clientCompUid, EntityUid targetHostUid)
    {
        if (_computerQuery.TryComp(clientCompUid, out var cComp) && cComp.HostMachine == targetHostUid)
            return true;

        if (TryComp<EmbeddedComputerHostComponent>(targetHostUid, out var host) &&
            _computer.EnsureComputerBoundToHost((targetHostUid, host), out var targetCompUid) &&
            _computerQuery.TryComp(targetCompUid, out var targetComp))
        {
            return targetComp.AllowRemoteControl && !targetComp.RemoteControlWireCut && !targetComp.PowerWireCut;
        }

        return true;
    }

    private List<RemoteApcTargetDto> GetAvailableApcTargets(
        EntityUid compUid,
        ApcControlProgramComponent comp,
        out EntityUid? selectedApcUid,
        out string selectedGuid,
        bool hasGps = true)
    {
        selectedApcUid = null;
        selectedGuid = string.Empty;

        var anchorUid = _computerQuery.TryComp(compUid, out var cComp) && cComp.HostMachine is { } hm ? hm : compUid;
        var anchorXform = Transform(anchorUid);
        var entries = new List<(EntityUid Uid, string Guid, RemoteApcTargetDto Dto)>();
        var seen = new HashSet<EntityUid>();

        // Hoist filesystem/session credential resolution once outside the per-APC loop.
        _computer.GetEffectiveSessionCredentials(compUid, out var heldTags, out _, includeBareMetalPassiveAcc: true, cComp);

        void AddApcCandidate(EntityUid apcUid, ApcComponent apcComp)
        {
            if (!seen.Add(apcUid))
                return;

            if (!IsTargetRemoteControlEnabled(compUid, apcUid))
                return;

            var guid = GetDeviceOrHostGuid(apcUid);
            var isAuth = IsApcTargetAuthorized(compUid, comp, apcUid, guid, heldTags);
            var pct = 0f;
            var load = 0;
            if (TryComp<PowerNetworkBatteryComponent>(apcUid, out var netBat) && netBat.NetworkBattery.Capacity > 0)
            {
                pct = Math.Clamp(netBat.NetworkBattery.CurrentStorage / netBat.NetworkBattery.Capacity * 100f, 0f, 100f);
                load = (int) MathF.Ceiling(netBat.NetworkBattery.CurrentSupply);
            }

            NetEntity? gridNet = null;
            var localPos = Vector2.Zero;
            if (hasGps)
            {
                var apcXform = Transform(apcUid);
                gridNet = apcXform.GridUid is { Valid: true } gUid ? GetNetEntity(gUid) : null;
                localPos = apcXform.GridUid is { Valid: true } g2
                    ? Vector2.Transform(_transform.GetWorldPosition(apcXform), _transform.GetInvWorldMatrix(g2))
                    : _transform.GetWorldPosition(apcXform);
            }

            entries.Add((apcUid, guid, new RemoteApcTargetDto(
                guid,
                MetaData(apcUid).EntityName,
                isAuth,
                apcComp.MainBreakerEnabled,
                pct,
                load,
                GetNetEntity(apcUid),
                gridNet,
                localPos)));
        }

        if (cComp?.HostMachine is { } hostApc && _apcQuery.TryComp(hostApc, out var hostApcComp))
            AddApcCandidate(hostApc, hostApcComp);

        if (_router.HasActiveNetworkCard(compUid) && _router.IsNetworkConnected(compUid))
        {
            foreach (var apc in _router.GetReachableDevicesWithComp<ApcComponent>(compUid))
            {
                var xform = Transform(apc.Owner);
                if (anchorXform.GridUid != null && xform.GridUid != null && xform.GridUid != anchorXform.GridUid)
                    continue;

                AddApcCandidate(apc.Owner, apc.Comp);
            }
        }

        if (entries.Count == 0)
            return new List<RemoteApcTargetDto>();

        var match = entries.FirstOrDefault(e => string.Equals(e.Guid, comp.SelectedTargetGuid, StringComparison.OrdinalIgnoreCase));
        if (match.Uid == EntityUid.Invalid)
        {
            match = entries[0];
            comp.SelectedTargetGuid = match.Guid;
        }

        selectedApcUid = match.Uid;
        selectedGuid = match.Guid;
        return entries.Select(e => e.Dto).ToList();
    }

    private List<RemoteAtmosTargetDto> GetAvailableAtmosTargets(
        EntityUid compUid,
        AtmosControlProgramComponent comp,
        out EntityUid? selectedAlarmUid,
        out string selectedAlarmGuid,
        out EntityUid? selectedApcUid,
        out string selectedApcGuid,
        bool hasGps = true)
    {
        selectedAlarmUid = null;
        selectedAlarmGuid = string.Empty;
        selectedApcUid = null;
        selectedApcGuid = string.Empty;

        var anchorUid = _computerQuery.TryComp(compUid, out var cComp) && cComp.HostMachine is { } hm ? hm : compUid;
        var anchorXform = Transform(anchorUid);
        var entries = new List<(EntityUid AlarmUid, string AlarmGuid, EntityUid? ApcUid, string ApcGuid, RemoteAtmosTargetDto Dto)>();
        var seen = new HashSet<EntityUid>();

        // Hoist session credential lookup once outside the per-alarm loop and lazily cache
        // router-indexed reachable APC positions for alarms without a direct power provider.
        _computer.GetEffectiveSessionCredentials(compUid, out var heldTags, out _, includeBareMetalPassiveAcc: true, cComp);
        List<(EntityUid Uid, EntityUid? GridUid, Vector2 MapPos)>? cachedApcs = null;

        List<(EntityUid Uid, EntityUid? GridUid, Vector2 MapPos)> GetCachedApcs()
        {
            if (cachedApcs != null)
                return cachedApcs;

            cachedApcs = new List<(EntityUid, EntityUid?, Vector2)>();
            foreach (var apc in _router.GetReachableDevicesWithComp<ApcComponent>(compUid))
            {
                var ax = Transform(apc.Owner);
                cachedApcs.Add((apc.Owner, ax.GridUid, _transform.GetMapCoordinates(apc.Owner, ax).Position));
            }
            return cachedApcs;
        }

        void AddAlarmCandidate(EntityUid alarmUid)
        {
            if (!seen.Add(alarmUid))
                return;

            if (!IsTargetRemoteControlEnabled(compUid, alarmUid))
                return;

            var alarmGuid = GetDeviceOrHostGuid(alarmUid);
            EntityUid? apcUid = null;
            if (TryComp<ApcPowerReceiverComponent>(alarmUid, out var recv) &&
                recv.Provider is { } provider &&
                Exists(provider.Owner) &&
                _apcQuery.HasComp(provider.Owner))
            {
                apcUid = provider.Owner;
            }
            else
            {
                apcUid = ResolveGoverningApc(alarmUid, GetCachedApcs());
            }

            var apcGuid = apcUid != null ? GetDeviceOrHostGuid(apcUid.Value) : alarmGuid;
            var isAuth = IsAtmosTargetAuthorized(compUid, comp, alarmUid, alarmGuid, apcGuid, apcUid, heldTags);

            var isLocalHost = cComp?.HostMachine == alarmUid;
            var level = isAuth || isLocalHost ? "Normal" : "LOCKED";
            var pres = 0f;
            var temp = 0f;
            if ((isAuth || isLocalHost) &&
                TryComp<EmbeddedComputerHostComponent>(alarmUid, out var host) &&
                host.ComputerEntity is { } alarmCompUid &&
                _computerQuery.TryComp(alarmCompUid, out var alarmComp))
            {
                foreach (var pUid in alarmComp.RunningPrograms)
                {
                    if (TryComp<AtmosControlProgramComponent>(pUid, out var embeddedAtmos) && embeddedAtmos.HasTelemetry)
                    {
                        level = embeddedAtmos.AlarmLevel;
                        pres = embeddedAtmos.PressureKpa;
                        temp = embeddedAtmos.TemperatureCelsius;
                        break;
                    }
                }
            }

            var areaLabel = MetaData(alarmUid).EntityName;

            NetEntity? gridNet = null;
            var localPos = Vector2.Zero;
            if (hasGps)
            {
                var alarmXform = Transform(alarmUid);
                gridNet = alarmXform.GridUid is { Valid: true } gUid ? GetNetEntity(gUid) : null;
                localPos = alarmXform.GridUid is { Valid: true } g2
                    ? Vector2.Transform(_transform.GetWorldPosition(alarmXform), _transform.GetInvWorldMatrix(g2))
                    : _transform.GetWorldPosition(alarmXform);
            }

            entries.Add((alarmUid, alarmGuid, apcUid, apcGuid, new RemoteAtmosTargetDto(
                alarmGuid,
                apcGuid,
                areaLabel,
                isAuth,
                level,
                pres,
                temp,
                GetNetEntity(alarmUid),
                gridNet,
                localPos)));
        }

        if (cComp?.HostMachine is { } hostAlarm && _airAlarmQuery.HasComp(hostAlarm))
            AddAlarmCandidate(hostAlarm);

        if (_router.HasActiveNetworkCard(compUid) && _router.IsNetworkConnected(compUid))
        {
            foreach (var alarm in _router.GetReachableDevicesWithComp<AirAlarmComponent>(compUid))
            {
                var xform = Transform(alarm.Owner);
                if (anchorXform.GridUid != null && xform.GridUid != null && xform.GridUid != anchorXform.GridUid)
                    continue;

                AddAlarmCandidate(alarm.Owner);
            }
        }

        if (entries.Count == 0)
            return new List<RemoteAtmosTargetDto>();

        var match = entries.FirstOrDefault(e =>
            string.Equals(e.AlarmGuid, comp.SelectedTargetGuid, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(e.ApcGuid, comp.SelectedTargetGuid, StringComparison.OrdinalIgnoreCase));
        if (match.AlarmUid == EntityUid.Invalid)
        {
            match = entries[0];
            comp.SelectedTargetGuid = match.AlarmGuid;
        }

        selectedAlarmUid = match.AlarmUid;
        selectedAlarmGuid = match.AlarmGuid;
        selectedApcUid = match.ApcUid;
        selectedApcGuid = match.ApcGuid;
        return entries.Select(e => e.Dto).ToList();
    }

    private bool IsApcTargetAuthorized(
        EntityUid compUid,
        ApcControlProgramComponent comp,
        EntityUid targetApcUid,
        string targetGuid,
        HashSet<ProtoId<AccessLevelPrototype>>? precomputedHeldTags = null)
    {
        if (_computerQuery.TryComp(compUid, out var cComp) &&
            cComp.HostMachine == targetApcUid &&
            !_lock.IsLocked(targetApcUid))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(targetGuid) && comp.AuthorizedTargetGuids.Contains(targetGuid))
            return true;

        var heldTags = precomputedHeldTags;
        if (heldTags == null)
            _computer.GetEffectiveSessionCredentials(compUid, out heldTags, out _, includeBareMetalPassiveAcc: true, cComp);

        if (heldTags.Count > 0 && CanTagsAuthorizeDevice(heldTags, targetApcUid))
            return true;

        return false;
    }

    private bool IsAtmosTargetAuthorized(
        EntityUid compUid,
        AtmosControlProgramComponent comp,
        EntityUid targetAlarmUid,
        string targetAlarmGuid,
        string apcGuid,
        EntityUid? precomputedApcUid = null,
        HashSet<ProtoId<AccessLevelPrototype>>? precomputedHeldTags = null)
    {
        if (_computerQuery.TryComp(compUid, out var cComp) &&
            cComp.HostMachine == targetAlarmUid &&
            !_lock.IsLocked(targetAlarmUid))
        {
            return true;
        }

        if ((!string.IsNullOrEmpty(apcGuid) && comp.AuthorizedTargetGuids.Contains(apcGuid)) ||
            (!string.IsNullOrEmpty(targetAlarmGuid) && comp.AuthorizedTargetGuids.Contains(targetAlarmGuid)))
        {
            return true;
        }

        var apcUid = precomputedApcUid ?? ResolveGoverningApc(targetAlarmUid);
        var heldTags = precomputedHeldTags;
        if (heldTags == null)
            _computer.GetEffectiveSessionCredentials(compUid, out heldTags, out _, includeBareMetalPassiveAcc: true, cComp);

        if (heldTags.Count > 0 &&
            (CanTagsAuthorizeDevice(heldTags, targetAlarmUid) ||
             (apcUid != null && CanTagsAuthorizeDevice(heldTags, apcUid.Value))))
        {
            return true;
        }

        return false;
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

    private List<ProtoId<AccessLevelPrototype>> GetEmbeddedComputerAccessRequirements(EntityUid targetDeviceUid)
    {
        if (TryComp<EmbeddedComputerHostComponent>(targetDeviceUid, out var host))
        {
            if (host.ComputerEntity is { Valid: true } boundComp && _computerQuery.TryComp(boundComp, out var oxyd))
                return oxyd.RequiredAccessTags.Count > 0 ? oxyd.RequiredAccessTags : oxyd.RemoteAccessTags;

            if (host.ComputerPrototype is { } protoId &&
                _proto.TryIndex<EntityPrototype>(protoId, out var compProto) &&
                compProto.TryComp<OxydComputerComponent>(out var defOxyd, EntityManager.ComponentFactory))
            {
                return defOxyd.RequiredAccessTags.Count > 0 ? defOxyd.RequiredAccessTags : defOxyd.RemoteAccessTags;
            }
        }

        if (_computerQuery.TryComp(targetDeviceUid, out var directOxyd))
            return directOxyd.RequiredAccessTags.Count > 0 ? directOxyd.RequiredAccessTags : directOxyd.RemoteAccessTags;

        return new List<ProtoId<AccessLevelPrototype>>();
    }

    private bool CanTagsAuthorizeDevice(
        ICollection<ProtoId<AccessLevelPrototype>> tags,
        EntityUid targetDeviceUid)
    {
        if (TryComp<AccessReaderComponent>(targetDeviceUid, out var reader) && reader.AccessLists.Count > 0)
            return _accessReader.IsAllowed(tags, Array.Empty<StationRecordKey>(), targetDeviceUid, reader);

        var required = GetEmbeddedComputerAccessRequirements(targetDeviceUid);
        return required.Count == 0 || tags.Any(t => required.Contains(t));
    }

    private void GrantEngineeringApcAuthorization(
        EntityUid compUid,
        string apcGuid,
        EntityUid apcOrDeviceUid,
        EntityUid? actor,
        string? secondaryGuid = null,
        EntityUid? secondaryDeviceUid = null)
    {
        if (!_computerQuery.TryComp(compUid, out var cComp))
            return;

        // Only physically unlock a device if this computer is embedded directly inside that device.
        // Remote console authorization stays strictly session-scoped so wall panels remain locked.
        if (cComp.HostMachine == apcOrDeviceUid && Exists(apcOrDeviceUid) && HasComp<LockComponent>(apcOrDeviceUid) && _lock.IsLocked(apcOrDeviceUid))
            _lock.Unlock(apcOrDeviceUid, actor);

        if (secondaryDeviceUid is { Valid: true } secUid && cComp.HostMachine == secUid && Exists(secUid) && HasComp<LockComponent>(secUid) && _lock.IsLocked(secUid))
            _lock.Unlock(secUid, actor);

        foreach (var progUid in cComp.RunningPrograms)
        {
            if (cComp.ActiveProgram is { Valid: true } activeProg && progUid != activeProg)
                continue;

            if (TryComp<ApcControlProgramComponent>(progUid, out var apcProg))
            {
                if (!string.IsNullOrEmpty(apcGuid))
                    apcProg.AuthorizedTargetGuids.Add(apcGuid);
                if (!string.IsNullOrEmpty(secondaryGuid))
                    apcProg.AuthorizedTargetGuids.Add(secondaryGuid);
                Dirty(progUid, apcProg);
            }

            if (TryComp<AtmosControlProgramComponent>(progUid, out var atmosProg))
            {
                if (!string.IsNullOrEmpty(apcGuid))
                    atmosProg.AuthorizedTargetGuids.Add(apcGuid);
                if (!string.IsNullOrEmpty(secondaryGuid))
                    atmosProg.AuthorizedTargetGuids.Add(secondaryGuid);
                Dirty(progUid, atmosProg);
            }
        }
    }

    private bool CanIdCardAuthorizeDevice(EntityUid cardUid, EntityUid targetDeviceUid)
    {
        if (TryComp<AccessReaderComponent>(targetDeviceUid, out var reader) && reader.AccessLists.Count > 0)
            return _accessReader.IsAllowed(cardUid, targetDeviceUid, reader);

        var tags = _accessReader.FindAccessTags(cardUid);
        var required = GetEmbeddedComputerAccessRequirements(targetDeviceUid);
        return required.Count == 0 || tags.Any(t => required.Contains(t));
    }

    private bool CanAccFileAuthorizeDevice(AccessCodesVirtualFile accFile, EntityUid targetDeviceUid)
    {
        if (accFile.IsEncrypted)
            return false;

        if (TryComp<AccessReaderComponent>(targetDeviceUid, out var reader) && reader.AccessLists.Count > 0)
            return _accessReader.IsAllowed(accFile.AccessTags, Array.Empty<StationRecordKey>(), targetDeviceUid, reader);

        var required = GetEmbeddedComputerAccessRequirements(targetDeviceUid);
        return required.Count == 0 || accFile.AccessTags.Any(t => required.Contains(t));
    }

    private List<string> GetAvailableAccFilePaths(EntityUid compUid, ref string? selectedPath)
    {
        var paths = _computer.GetAccessibleAccFiles(compUid)
            .Select(x => x.Key)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (string.IsNullOrEmpty(selectedPath) && paths.Count > 0)
            selectedPath = paths[0];

        return paths;
    }

    private void DispatchPacketToRemoteHost(EntityUid sourceCompUid, EntityUid remoteHostUid, string sinkPortId, ComputerPacket packet, EntityUid? actor)
    {
        if (!EnsureRemoteDeviceConnection(sourceCompUid, remoteHostUid, actor, out _))
            return;

        if (TryComp<EmbeddedComputerHostComponent>(remoteHostUid, out var host))
            _computer.EnsureComputerBoundToHost((remoteHostUid, host), out _);

        if (actor is { Valid: true } act)
            packet.SetReference("Actor", act);

        var sinkPort = new ProtoId<SinkPortPrototype>(sinkPortId);
        _deviceLink.EnsureSourcePort(sourceCompUid, PortComputerCommandSender);
        _deviceLink.EnsureSinkPort(remoteHostUid, sinkPort);
        _computer.LogDeviceLinkPacketTraffic(sourceCompUid, remoteHostUid, sinkPortId, isOutgoing: true, packet.PacketType, packet);
        _deviceLink.InvokeDirect(sourceCompUid, remoteHostUid, sinkPort, packet);
    }

    private void SyncApcTelemetryFromTarget(EntityUid compUid, ApcControlProgramComponent comp, EntityUid targetApcUid, string targetGuid)
    {
        if (!_apcQuery.TryComp(targetApcUid, out var apcComp))
            return;

        var isAuth = IsApcTargetAuthorized(compUid, comp, targetApcUid, targetGuid);
        var pct = 0f;
        var load = 0;
        if (TryComp<PowerNetworkBatteryComponent>(targetApcUid, out var netBat) && netBat.NetworkBattery.Capacity > 0)
        {
            pct = Math.Clamp(netBat.NetworkBattery.CurrentStorage / netBat.NetworkBattery.Capacity * 100f, 0f, 100f);
            load = (int) MathF.Ceiling(netBat.NetworkBattery.CurrentSupply);
        }

        comp.HasTelemetry = true;
        comp.AreaName = MetaData(targetApcUid).EntityName;
        comp.MainBreakerEnabled = apcComp.MainBreakerEnabled;
        comp.BreakerTripped = apcComp.TripFlag;
        comp.Locked = !isAuth;
        comp.ChargePercent = pct;
        comp.LoadWatts = load;
        comp.ExternalPowerState = apcComp.LastExternalState.ToString();
    }

    private void SyncAtmosTelemetryFromTarget(
        EntityUid compUid,
        AtmosControlProgramComponent comp,
        EntityUid targetAlarmUid,
        string targetAlarmGuid,
        string targetApcGuid)
    {
        if (!Exists(targetAlarmUid))
            return;

        if (TryComp<EmbeddedComputerHostComponent>(targetAlarmUid, out var host) &&
            _computer.EnsureComputerBoundToHost((targetAlarmUid, host), out var alarmCompUid) &&
            _computerQuery.TryComp(alarmCompUid, out var alarmComp))
        {
            // Ensure status packet has been emitted to the alarm's embedded program via DeviceLinkSystem
            DispatchPacketToRemoteHost(compUid, targetAlarmUid, "AirAlarmCommandSink", new ComputerPacket("status"), null);

            foreach (var pUid in alarmComp.RunningPrograms)
            {
                if (!TryComp<AtmosControlProgramComponent>(pUid, out var embedded) || pUid == comp.Owner)
                    continue;

                comp.HasTelemetry = embedded.HasTelemetry;
                comp.AlarmLevel = embedded.AlarmLevel;
                comp.CurrentMode = embedded.CurrentMode;
                comp.AutoMode = embedded.AutoMode;
                comp.PressureKpa = embedded.PressureKpa;
                comp.TemperatureCelsius = embedded.TemperatureCelsius;
                comp.VentCount = embedded.VentCount;
                comp.ScrubberCount = embedded.ScrubberCount;
                comp.SensorCount = embedded.SensorCount;
                comp.GasSummary = embedded.GasSummary;
                comp.Vents = new List<AtmosVentEntryDto>(embedded.Vents);
                comp.Scrubbers = new List<AtmosScrubberEntryDto>(embedded.Scrubbers);
                comp.Sensors = new List<AtmosSensorEntryDto>(embedded.Sensors);
                break;
            }
        }

        comp.Locked = !IsAtmosTargetAuthorized(compUid, comp, targetAlarmUid, targetAlarmGuid, targetApcGuid);
    }

    // =========================================================================
    // AUTOLATHE CONTROL
    // =========================================================================

    [SubscribeLocalEvent]
    private void OnLatheStartup(Entity<LatheControlProgramComponent> ent, ref ProgramStartupEvent args)
    {
        SyncNetworkResearchBlueprints(args.ComputerUid, ent.Comp);
        SendLatheDeviceLink(args.ComputerUid, ent.Comp, "status", string.Empty, null);
        UpdateLatheUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnLatheActivated(Entity<LatheControlProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        SyncNetworkResearchBlueprints(args.ComputerUid, ent.Comp);
        SendLatheDeviceLink(args.ComputerUid, ent.Comp, "status", string.Empty, null);
        UpdateLatheUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnLatheResearchServerUpdated(ref ResearchServerUpdatedEvent ev)
    {
        var reachableComputers = _router.GetReachableDevicesWithComp<OxydComputerComponent>(ev.Server);
        if (reachableComputers.Count == 0)
            return;

        var reachableSet = new HashSet<EntityUid>(reachableComputers.Count);
        foreach (var compEnt in reachableComputers)
            reachableSet.Add(compEnt.Owner);

        var query = EntityQueryEnumerator<LatheControlProgramComponent, ProgramComponent>();
        while (query.MoveNext(out var progUid, out var comp, out var prog))
        {
            if (prog.Computer is not { } compUid || !reachableSet.Contains(compUid))
                continue;

            var synced = SyncNetworkResearchBlueprints(compUid, comp);
            if (synced || (_ui.HasUi(progUid, ProgramUiKey.Key) && _ui.IsUiOpen(progUid, ProgramUiKey.Key)))
                UpdateLatheUi(progUid, compUid, comp);
        }
    }

    private void OnLatheBuiOpened(Entity<LatheControlProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        SyncNetworkResearchBlueprints(compUid, ent.Comp);
        SendLatheDeviceLink(compUid, ent.Comp, "status", string.Empty, args.Actor);
        UpdateLatheUi(ent.Owner, compUid, ent.Comp);
    }

    private bool TryGetInsertedDisk(
        EntityUid compUid,
        LatheControlProgramComponent comp,
        out EntityUid diskUid,
        out FileSystemComponent? diskFs,
        out string? diskName)
    {
        diskUid = EntityUid.Invalid;
        diskFs = null;
        diskName = null;

        if (_computerQuery.TryComp(compUid, out var cComp) &&
            cComp.HostMachine is { } hostUid &&
            TryComp<LatheComponent>(hostUid, out var lathe))
        {
            if (lathe.diskSlot?.Item is { } hostDisk &&
                !TerminatingOrDeleted(hostDisk) &&
                TryComp<FileSystemComponent>(hostDisk, out diskFs))
            {
                diskUid = hostDisk;
                diskName = MetaData(hostDisk).EntityName;
                return true;
            }

            return false;
        }

        if (comp.InsertedDiskUid is { } linkedDisk &&
            Exists(linkedDisk) &&
            !TerminatingOrDeleted(linkedDisk) &&
            TryComp<FileSystemComponent>(linkedDisk, out diskFs))
        {
            diskUid = linkedDisk;
            diskName = comp.InsertedDiskName ?? MetaData(linkedDisk).EntityName;
            return true;
        }

        return false;
    }

    [SubscribeLocalEvent]
    private void OnLatheProgFileSystemChanged(Entity<LatheControlProgramComponent> ent, ref FileSystemChangedEvent args)
    {
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
            UpdateLatheUi(ent.Owner, compUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnLatheDeviceLink(Entity<LatheControlProgramComponent> ent, ref ProgramDeviceLinkReceivedEvent args)
    {
        if (!AutolatheStatusPacket.TryMatch(args.Packet, out var pkt))
            return;

        ent.Comp.HasTelemetry = true;
        ent.Comp.LatheStatus = pkt.GetString("Status", "Standby") ?? "Standby";
        ent.Comp.CurrentPrinting = pkt.GetString("Recipe", string.Empty) ?? string.Empty;
        ent.Comp.SelectedRecipeId = pkt.GetString("SelectedRecipeId", string.Empty) ?? string.Empty;
        ent.Comp.SelectedRecipeFilePath = pkt.GetString("SelectedRecipeFilePath", string.Empty) ?? string.Empty;
        ent.Comp.SelectedRecipeFromDisk = pkt.GetString("SelectedRecipeFromDisk", "False") == "True";

        var startTicksRaw = pkt.GetString("ProdStartTicks", "0");
        var lenTicksRaw = pkt.GetString("ProdLengthTicks", "0");
        ent.Comp.ProductionStartTime = long.TryParse(startTicksRaw, out var sTicks) && sTicks > 0
            ? TimeSpan.FromTicks(sTicks)
            : null;
        ent.Comp.ProductionLength = long.TryParse(lenTicksRaw, out var lTicks) && lTicks > 0
            ? TimeSpan.FromTicks(lTicks)
            : null;

        var multRaw = pkt.GetString("MaterialMultiplier", "1");
        ent.Comp.MaterialUseMultiplier = float.TryParse(multRaw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsedMult) && parsedMult > 0f
            ? parsedMult
            : 1f;

        var matRaw = pkt.GetString("MaterialsRaw", string.Empty);
        ent.Comp.Materials.Clear();
        if (!string.IsNullOrEmpty(matRaw))
        {
            foreach (var entry in matRaw.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = entry.Split('=', 2);
                if (kv.Length == 2 && int.TryParse(kv[1], out var amt))
                    ent.Comp.Materials[kv[0]] = amt;
            }
        }

        var queueRaw = pkt.GetString("QueueRaw", string.Empty);
        ent.Comp.QueueRecipes = string.IsNullOrEmpty(queueRaw)
            ? new List<string>()
            : queueRaw.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();

        ent.Comp.QueueEntries.Clear();
        var queueBatchesRaw = pkt.GetString("QueueBatchesRaw", string.Empty);
        if (!string.IsNullOrEmpty(queueBatchesRaw))
        {
            foreach (var entry in queueBatchesRaw.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = entry.Split('=', 2);
                if (kv.Length == 2 && int.TryParse(kv[1], out var count) && count > 0)
                    ent.Comp.QueueEntries.Add(new LatheQueueEntryDto(kv[0], count));
            }
        }
        else
        {
            foreach (var rId in ent.Comp.QueueRecipes)
                ent.Comp.QueueEntries.Add(new LatheQueueEntryDto(rId, 1));
        }

        var recRaw = pkt.GetString("HostRecipesRaw", string.Empty);
        ent.Comp.HostRecipes = string.IsNullOrEmpty(recRaw)
            ? new List<string>()
            : recRaw.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();

        var diskName = pkt.GetString("DiskName", string.Empty);
        ent.Comp.InsertedDiskName = string.IsNullOrEmpty(diskName) ? null : diskName;
        ent.Comp.InsertedDiskUid = pkt.ProtectedReferences.TryGetValue("DiskUid", out var pktDiskUid) && Exists(pktDiskUid)
            ? pktDiskUid
            : null;
        ent.Comp.StatusMessage = pkt.GetString("StatusMessage", string.Empty) ?? string.Empty;
        Dirty(ent);

        UpdateLatheUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    private void OnLatheUiAction(Entity<LatheControlProgramComponent> ent, ref LatheControlActionMessage args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, args.Actor, out var blockReason))
        {
            ent.Comp.StatusMessage = blockReason;
            Dirty(ent);
            _computer.SendProgramActionToast(ent.Owner, blockReason, args.Actor);
            UpdateLatheUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        switch (args.Action)
        {
            case LatheControlAction.Refresh:
                SyncNetworkResearchBlueprints(compUid, ent.Comp);
                SendLatheDeviceLink(compUid, ent.Comp, "status", string.Empty, args.Actor);
                break;

            case LatheControlAction.CancelAll:
                SendLatheDeviceLink(compUid, ent.Comp, "cancel", string.Empty, args.Actor);
                break;

            case LatheControlAction.EjectMaterial:
                var ejectPkt = new ComputerPacket("eject_material");
                ejectPkt.Set("Material", args.RecipeId);
                ejectPkt.Set("Count", Math.Clamp(args.Amount, 1, 99));
                _computer.TryInvokeDeviceLinkPort(compUid, "AutolatheCommandSink", isHostPort: true, "eject_material", args.RecipeId, out _, args.Actor, ejectPkt);
                break;

            case LatheControlAction.EjectDisk:
                var ejectDiskPkt = new ComputerPacket(ComputerActions.EjectDisk);
                ejectDiskPkt.SetReference("Actor", args.Actor);
                _computer.TryInvokeDeviceLinkPort(compUid, "AutolatheCommandSink", isHostPort: true, ComputerActions.EjectDisk, string.Empty, out _, args.Actor, ejectDiskPkt);
                break;

            case LatheControlAction.SyncResearch:
                SyncNetworkResearchBlueprints(compUid, ent.Comp, explicitSync: true);
                _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor);
                break;

            case LatheControlAction.DecryptBlueprint:
                ent.Comp.StatusMessage = "Encrypted recipe files are copy-protected to their physical disk and cannot be decrypted. Print directly from the inserted disk.";
                _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor);
                break;

            case LatheControlAction.ImportDiskBlueprints:
                var importPkt = new ComputerPacket("sync_disk_to_host");
                if (!string.IsNullOrWhiteSpace(args.FilePath))
                    importPkt.Set("FilePath", args.FilePath);
                _computer.TryInvokeDeviceLinkPort(compUid, "AutolatheBlueprintSink", isHostPort: true, "import_disk", args.FilePath, out _, args.Actor, importPkt);
                break;

            case LatheControlAction.SelectRecipe:
                var selectPkt = new ComputerPacket("set_recipe");
                var selectedId = (args.RecipeId ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(selectedId))
                {
                    EntityUid? selDriveUid = null;
                    RecipeBlueprintFile? selBp = null;
                    var selPath = args.FilePath;
                    var selFromDisk = false;

                    if (args.FromDisk)
                    {
                        if (TryGetInsertedDisk(compUid, ent.Comp, out var diskUid, out var diskFs, out _) && diskFs != null)
                        {
                            if (!string.IsNullOrEmpty(selPath))
                                _fileSystem.TryGetFile(diskUid, selPath, out selBp, diskFs);

                            if (selBp == null)
                            {
                                foreach (var (fPath, f) in diskFs.Files)
                                {
                                    if (f is RecipeBlueprintFile candidate &&
                                        candidate.GetAllRecipes().Any(r => r.Id == selectedId))
                                    {
                                        selBp = candidate;
                                        selPath = fPath;
                                        break;
                                    }
                                }
                            }

                            if (selBp != null)
                            {
                                selDriveUid = diskUid;
                                selFromDisk = true;
                            }
                        }
                    }
                    else if (_fileSystem.TryFindFileSystem(compUid, out var hddUid, out var hddFs))
                    {
                        if (!string.IsNullOrEmpty(selPath))
                            _fileSystem.TryGetFile(hddUid.Value, selPath, out selBp, hddFs);

                        if (selBp == null)
                        {
                            foreach (var (fPath, f) in hddFs.Files)
                            {
                                if (f is RecipeBlueprintFile candidate &&
                                    !candidate.IsEncrypted &&
                                    candidate.GetAllRecipes().Any(r => r.Id == selectedId))
                                {
                                    selBp = candidate;
                                    selPath = fPath;
                                    break;
                                }
                            }
                        }

                        if (selBp != null && !selBp.IsEncrypted)
                            selDriveUid = hddUid.Value;
                    }

                    if (selBp == null || selDriveUid == null)
                        break;

                    selectPkt.Set("Recipe", selectedId);
                    selectPkt.Set("FilePath", selPath);
                    selectPkt.Set("FromDisk", selFromDisk.ToString());
                    selectPkt.SetReference("DriveUid", selDriveUid.Value);
                }
                else
                {
                    selectPkt.Set("Recipe", string.Empty);
                }

                if (!_computer.TryInvokeDeviceLinkPort(compUid, "AutolatheSetRecipeSink", isHostPort: true, "set_recipe", selectedId, out _, args.Actor, selectPkt))
                    _computer.TryInvokeDeviceLinkPort(compUid, "AutolatheCommandSink", isHostPort: true, "set_recipe", selectedId, out _, args.Actor, selectPkt);
                break;

            case LatheControlAction.PrintRecipe:
                var amount = Math.Clamp(args.Amount, 1, 99);
                var requestedRecipeId = args.RecipeId;
                var pointCost = _proto.TryIndex<LatheRecipePrototype>(requestedRecipeId, out var reqProto) && reqProto.pointUsage > 0
                    ? reqProto.pointUsage
                    : 1;
                var requiredUsesLong = (long) pointCost * amount;
                var requiredUses = requiredUsesLong > int.MaxValue ? int.MaxValue : (int) requiredUsesLong;

                var pkt = new ComputerPacket("lathe_print");
                pkt.Set("Recipe", requestedRecipeId);
                pkt.Set("Amount", amount);

                EntityUid? targetDriveUid = null;
                RecipeBlueprintFile? bpFile = null;
                var resolvedPath = args.FilePath;
                var printingFromDisk = false;

                if (args.FromDisk)
                {
                    if (!TryGetInsertedDisk(compUid, ent.Comp, out var diskUid, out var diskFs, out _) || diskFs == null)
                    {
                        ent.Comp.StatusMessage = "Cannot print: recipe disk is no longer inserted.";
                        break;
                    }

                    if (!string.IsNullOrEmpty(resolvedPath))
                        _fileSystem.TryGetFile(diskUid, resolvedPath, out bpFile, diskFs);

                    if (bpFile == null)
                    {
                        foreach (var (fPath, f) in diskFs.Files)
                        {
                            if (f is RecipeBlueprintFile candidate &&
                                candidate.GetAllRecipes().Any(r => r.Id == requestedRecipeId))
                            {
                                bpFile = candidate;
                                resolvedPath = fPath;
                                break;
                            }
                        }
                    }

                    targetDriveUid = diskUid;
                    printingFromDisk = true;
                }
                else
                {
                    // Search embedded HDD memory first, then fall back to inserted disk if present.
                    if (_fileSystem.TryFindFileSystem(compUid, out var bpDrive, out var bpFs))
                    {
                        if (!string.IsNullOrEmpty(resolvedPath))
                            _fileSystem.TryGetFile(bpDrive.Value, resolvedPath, out bpFile, bpFs);

                        if (bpFile == null)
                        {
                            foreach (var (fPath, f) in bpFs.Files)
                            {
                                if (f is RecipeBlueprintFile candidate &&
                                    !candidate.IsEncrypted &&
                                    candidate.GetAllRecipes().Any(r => r.Id == requestedRecipeId))
                                {
                                    bpFile = candidate;
                                    resolvedPath = fPath;
                                    break;
                                }
                            }
                        }

                        if (bpFile != null)
                            targetDriveUid = bpDrive.Value;
                    }

                    if (bpFile == null &&
                        TryGetInsertedDisk(compUid, ent.Comp, out var fallbackDiskUid, out var fallbackDiskFs, out _) &&
                        fallbackDiskFs != null)
                    {
                        if (!string.IsNullOrEmpty(resolvedPath))
                            _fileSystem.TryGetFile(fallbackDiskUid, resolvedPath, out bpFile, fallbackDiskFs);

                        if (bpFile == null)
                        {
                            foreach (var (fPath, f) in fallbackDiskFs.Files)
                            {
                                if (f is RecipeBlueprintFile candidate &&
                                    candidate.GetAllRecipes().Any(r => r.Id == requestedRecipeId))
                                {
                                    bpFile = candidate;
                                    resolvedPath = fPath;
                                    break;
                                }
                            }
                        }

                        if (bpFile != null)
                        {
                            targetDriveUid = fallbackDiskUid;
                            printingFromDisk = true;
                        }
                    }
                }

                if (bpFile == null || targetDriveUid == null)
                {
                    ent.Comp.StatusMessage = $"Blueprint for '{requestedRecipeId}' not found in lathe memory or inserted disk.";
                    break;
                }

                if (bpFile.IsEncrypted && !printingFromDisk)
                {
                    ent.Comp.StatusMessage = $"Encrypted recipe file '{resolvedPath}' can only be printed directly from a recipe disk.";
                    break;
                }

                var requiresUses = bpFile.IsEncrypted || bpFile.DrmLocked || bpFile.RemainingUses != null || pointCost > 1;
                if (requiresUses && (bpFile.RemainingUses == null || bpFile.RemainingUses.Value < requiredUses))
                {
                    ent.Comp.StatusMessage = $"Insufficient uses on '{bpFile.Name}.{bpFile.Extension}' (needs {requiredUses} LP, {bpFile.RemainingUses ?? 0} remaining).";
                    break;
                }

                pkt.SetReference("DriveUid", targetDriveUid.Value);
                pkt.Set("FilePath", resolvedPath);
                if (!_computer.TryInvokeDeviceLinkPort(compUid, "AutolatheBlueprintSink", isHostPort: true, "blueprint_print", requestedRecipeId, out var printErr, args.Actor, pkt))
                {
                    ent.Comp.StatusMessage = $"DeviceLink error: {printErr}";
                    _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, args.Actor);
                }
                break;
        }

        UpdateLatheUi(ent.Owner, compUid, ent.Comp);
    }

    private void SendLatheDeviceLink(EntityUid compUid, LatheControlProgramComponent comp, string cmd, string arg, EntityUid? actor)
    {
        var pkt = new ComputerPacket(cmd);
        pkt.Set("Argument", arg);
        var sent = _computer.TryInvokeDeviceLinkPort(compUid, "AutolatheCommandSink", isHostPort: true, cmd, arg, out var err, actor, pkt);
        if (!sent)
            sent = _computer.TryInvokeDeviceLinkPort(compUid, "MachineCommandReceiver", isHostPort: true, cmd, arg, out err, actor, pkt);

        if (!sent)
            comp.StatusMessage = $"DeviceLink error: {err}";
    }

    private void AddBlueprintsFromFileSystem(
        FileSystemComponent fs,
        bool fromDisk,
        List<LatheBlueprintEntryDto> targetList,
        HashSet<(bool FromDisk, string RecipeId, string FilePath)> seen)
    {
        foreach (var (path, file) in fs.Files)
        {
            if (file is not RecipeBlueprintFile bp)
                continue;

            // Encrypted recipe blueprints only exist as a concept on physical recipe disks.
            if (!fromDisk && bp.IsEncrypted)
                continue;

            var fileSize = bp.CalculateSize(_proto);
            foreach (var recId in bp.GetAllRecipes())
            {
                if (!seen.Add((fromDisk, recId.Id, path)))
                    continue;

                var recName = recId.Id;
                var pointCost = 1;
                if (_proto.TryIndex<LatheRecipePrototype>(recId, out var rProto))
                {
                    if (!string.IsNullOrWhiteSpace(rProto.Name))
                        recName = Loc.GetString(rProto.Name);
                    else if (rProto.Result is { } res && _proto.TryIndex(res, out var entProto))
                        recName = entProto.Name;

                    if (rProto.pointUsage > 0)
                        pointCost = rProto.pointUsage;
                }

                targetList.Add(new LatheBlueprintEntryDto(
                    recId,
                    recName,
                    path,
                    bp.RemainingUses,
                    bp.DrmLocked,
                    bp.IsEncrypted,
                    fromDisk,
                    fileSize,
                    pointCost));
            }
        }
    }

    private void UpdateLatheUi(EntityUid progUid, EntityUid compUid, LatheControlProgramComponent comp)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        var dlEnabled = _computerQuery.TryComp(compUid, out var cComp) && cComp.AllowDeviceLink && !cComp.DeviceLinkWireCut;
        var recipes = new List<LatheBlueprintEntryDto>();
        var seen = new HashSet<(bool FromDisk, string RecipeId, string FilePath)>();

        // 1. Instantly load all designs from any inserted disk (encrypted or unencrypted).
        var hasDisk = TryGetInsertedDisk(compUid, comp, out _, out var diskFs, out var liveDiskName);
        if (hasDisk && diskFs != null)
            AddBlueprintsFromFileSystem(diskFs, fromDisk: true, recipes, seen);

        // 2. Load non-encrypted blueprints stored in the lathe computer's limited HDD memory.
        var hasHdd = _fileSystem.TryFindFileSystem(compUid, out _, out var hddFs);
        if (hasHdd && hddFs != null)
            AddBlueprintsFromFileSystem(hddFs, fromDisk: false, recipes, seen);

        // Show inserted disk designs first, then in-memory designs alphabetically.
        recipes.Sort((a, b) =>
        {
            var diskCmp = b.FromDisk.CompareTo(a.FromDisk);
            return diskCmp != 0
                ? diskCmp
                : string.Compare(a.RecipeName, b.RecipeName, StringComparison.OrdinalIgnoreCase);
        });

        var hasResearchSync = cComp?.HostMachine is { } hostUid &&
                              TryComp<LatheComponent>(hostUid, out var hostLathe) &&
                              hostLathe.DynamicPacks.Count > 0;

        var state = new LatheControlUiState(
            comp.HasTelemetry,
            dlEnabled,
            comp.LatheStatus,
            comp.CurrentPrinting,
            new List<string>(comp.QueueRecipes),
            new Dictionary<string, int>(comp.Materials),
            recipes,
            hasDisk ? liveDiskName : null,
            comp.StatusMessage,
            comp.ProductionStartTime,
            comp.ProductionLength,
            comp.MaterialUseMultiplier,
            new List<LatheQueueEntryDto>(comp.QueueEntries),
            hddFs?.UsedStorageBytes ?? 0,
            hddFs?.MaxStorageBytes ?? 0,
            comp.SelectedRecipeId,
            comp.SelectedRecipeFilePath,
            comp.SelectedRecipeFromDisk,
            hasResearchSync,
            comp.ConnectedResearchServerName);

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
            _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }

    private bool SyncNetworkResearchBlueprints(
        EntityUid compUid,
        LatheControlProgramComponent comp,
        bool explicitSync = false)
    {
        if (!_computerQuery.TryComp(compUid, out var cComp) ||
            cComp.HostMachine is not { } hostUid ||
            !TryComp<LatheComponent>(hostUid, out var lathe) ||
            lathe.DynamicPacks.Count == 0)
        {
            comp.ConnectedResearchServerName = string.Empty;
            return false;
        }

        if (!_router.IsNetworkConnected(compUid))
        {
            comp.ConnectedResearchServerName = string.Empty;
            if (explicitSync)
                comp.StatusMessage = "Network offline — connect to a station router to sync R&D blueprints.";
            return false;
        }

        EntityUid? bestSrvUid = null;
        ResearchServerComponent? bestSrvComp = null;
        TechnologyDatabaseComponent? bestSrvDb = null;
        string bestGuid = string.Empty;

        foreach (var (srvUid, srvComp) in _router.GetReachableDevicesWithComp<ResearchServerComponent>(compUid))
        {
            if (!TryComp<TechnologyDatabaseComponent>(srvUid, out var srvDb))
                continue;

            if (!this.IsPowered(srvUid, EntityManager))
                continue;

            if (HasComp<EmbeddedComputerHostComponent>(srvUid) &&
                (!_router.IsRouterOperational(srvUid) || !_router.IsNetworkConnected(srvUid)))
            {
                continue;
            }

            var srvCompUid = _router.UnwrapComputerEntity(srvUid);
            var guid = _router.EnsureDeviceGuid(srvCompUid);

            if (!string.IsNullOrWhiteSpace(comp.SelectedServerGuid) &&
                string.Equals(guid, comp.SelectedServerGuid, StringComparison.OrdinalIgnoreCase))
            {
                bestSrvUid = srvUid;
                bestSrvComp = srvComp;
                bestSrvDb = srvDb;
                bestGuid = guid;
                break;
            }

            if (bestSrvUid == null)
            {
                bestSrvUid = srvUid;
                bestSrvComp = srvComp;
                bestSrvDb = srvDb;
                bestGuid = guid;
            }
        }

        if (bestSrvUid == null || bestSrvComp == null || bestSrvDb == null)
        {
            comp.ConnectedResearchServerName = string.Empty;
            if (explicitSync)
                comp.StatusMessage = "No reachable R&D Server found on the network.";
            return false;
        }

        comp.SelectedServerGuid = bestGuid;
        comp.ConnectedResearchServerName = bestSrvComp.ServerName;

        if (!_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs))
        {
            if (explicitSync)
                comp.StatusMessage = "No hard drive installed to store synced R&D blueprints.";
            return false;
        }

        var unlockedSet = new HashSet<ProtoId<LatheRecipePrototype>>(bestSrvDb.UnlockedRecipes);
        var updatedPacks = 0;

        foreach (var packId in lathe.DynamicPacks)
        {
            if (!_proto.TryIndex(packId, out var pack) || pack.Recipes.Count == 0)
                continue;

            var unlockedInPack = new List<ProtoId<LatheRecipePrototype>>();
            foreach (var recId in pack.Recipes)
            {
                if (unlockedSet.Contains(recId))
                    unlockedInPack.Add(recId);
            }

            if (unlockedInPack.Count == 0)
                continue;

            var fileName = SanitizeBlueprintPackName(packId.Id);
            var fullPath = $"/blueprints/{fileName}.lathe";
            if (fs.Files.TryGetValue(fullPath, out var existing) &&
                existing is RecipeBlueprintFile existingBp &&
                existingBp.Recipes.Count == unlockedInPack.Count &&
                unlockedInPack.All(r => existingBp.Recipes.Contains(r)))
            {
                continue;
            }

            var bpFile = new RecipeBlueprintFile
            {
                Name = fileName,
                Extension = "lathe",
                Directory = "/blueprints/",
                Recipes = unlockedInPack,
                DrmLocked = false,
                RemainingUses = null,
                IsEncrypted = false,
                IsReadOnly = false
            };
            bpFile.Size = bpFile.CalculateSize(_proto);
            if (_fileSystem.TryWriteFile(driveUid.Value, bpFile, fs))
                updatedPacks++;
        }

        if (explicitSync)
        {
            comp.StatusMessage = updatedPacks > 0
                ? $"Synced {updatedPacks} blueprint pack(s) from {bestSrvComp.ServerName}."
                : $"Blueprints up to date with {bestSrvComp.ServerName}.";
        }

        return updatedPacks > 0;
    }

    private static string SanitizeBlueprintPackName(string packId)
    {
        var sb = new System.Text.StringBuilder(packId.Length);
        foreach (var ch in packId)
        {
            if (char.IsLetterOrDigit(ch) || ch == '_' || ch == '-')
                sb.Append(char.ToLowerInvariant(ch));
            else
                sb.Append('_');
        }

        return sb.Length > 0 ? sb.ToString() : "pack";
    }
}
