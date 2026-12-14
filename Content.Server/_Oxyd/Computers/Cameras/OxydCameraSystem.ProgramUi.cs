using System.Linq;
using System.Numerics;
using Content.Server._Oxyd.Computers.Hardware;
using Content.Server._Oxyd.Computers.Network;
using Content.Server.SurveillanceCamera;
using Content.Server.SurveillanceCamera.Systems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Cameras;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.SurveillanceCamera.Components;
using Robust.Shared.Player;

namespace Content.Server._Oxyd.Computers.Cameras;

public sealed partial class OxydCameraSystem
{
    [SubscribeLocalEvent]
    private void OnProgramStartup(Entity<SurveillanceCameraProgramComponent> ent, ref ProgramStartupEvent args)
    {
        _router.SubscribeToService(args.ComputerUid, ent.Owner, NetworkConnectionType.GpsSubscription, "Surveillance Camera GPS Subscription");
        UpdateProgramUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnProgramActivated(Entity<SurveillanceCameraProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        _router.SubscribeToService(args.ComputerUid, ent.Owner, NetworkConnectionType.GpsSubscription, "Surveillance Camera GPS Subscription");
        UpdateProgramUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnProgramDeactivated(Entity<SurveillanceCameraProgramComponent> ent, ref ProgramDeactivatedEvent args)
    {
        _router.UnsubscribeFromService(args.ComputerUid, ent.Owner, NetworkConnectionType.GpsSubscription, "Surveillance camera deactivated.");
        DisconnectAllCameras(ent, args.ComputerUid);
        ent.Comp.IsAuthorized = false;
        ent.Comp.AuthorizedByLabel = string.Empty;
        ent.Comp.StatusMessage = string.Empty;
        UpdateProgramUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnProgramTerminated(Entity<SurveillanceCameraProgramComponent> ent, ref ProgramTerminatedEvent args)
    {
        _router.UnsubscribeFromService(args.ComputerUid, ent.Owner, NetworkConnectionType.GpsSubscription, "Surveillance camera terminated.");
        DisconnectAllCameras(ent, args.ComputerUid);
        ent.Comp.ActiveViewers.Clear();
        ent.Comp.IsAuthorized = false;
        ent.Comp.AuthorizedByLabel = string.Empty;
        ent.Comp.StatusMessage = string.Empty;
    }

    [SubscribeLocalEvent]
    private void OnProgramShutdown(Entity<SurveillanceCameraProgramComponent> ent, ref ComponentShutdown args)
    {
        var compUid = _programQuery.TryComp(ent.Owner, out var prog) ? prog.Computer : null;
        if (compUid != null)
            _router.UnsubscribeFromService(compUid.Value, ent.Owner, NetworkConnectionType.GpsSubscription, "Surveillance camera shutdown.");
        DisconnectAllCameras(ent, compUid);
        ent.Comp.ActiveViewers.Clear();
    }

    [SubscribeLocalEvent]
    private void OnHardwareChanged(Entity<SurveillanceCameraProgramComponent> ent, ref ComputerHardwareChangedEvent args)
    {
        UpdateProgramUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnServiceSubscriptionChanged(Entity<SurveillanceCameraProgramComponent> ent, ref NetworkServiceSubscriptionChangedEvent args)
    {
        if (args.ServiceType != NetworkConnectionType.GpsSubscription)
            return;

        UpdateProgramUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnOsAuthChanged(Entity<SurveillanceCameraProgramComponent> ent, ref ComputerOsAuthChangedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid || compUid != args.ComputerUid)
            return;

        RevalidateActiveCamerasAuth(ent, compUid);
        UpdateProgramUi(ent.Owner, compUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnCardReaderChanged(Entity<SurveillanceCameraProgramComponent> ent, ref ComputerCardReaderChangedEvent args)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid || compUid != args.ComputerUid)
            return;

        RevalidateActiveCamerasAuth(ent, compUid, cardRemoved: args.CardRemoved);
        UpdateProgramUi(ent.Owner, compUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnNetworkConnectionClosed(Entity<SurveillanceCameraProgramComponent> ent, ref NetworkConnectionClosedEvent ev)
    {
        if (ev.ConnectionType != NetworkConnectionType.CameraFeed)
            return;

        var camUid = ev.PeerUid;
        if (!ent.Comp.ActiveCameraUids.Contains(camUid) && ent.Comp.ActiveCameraUid != camUid)
            return;

        var camName = Exists(camUid) ? GetCameraDisplayName(camUid) : "camera";
        DisconnectSingleCamera(ent, camUid, notifyRouter: false);
        ent.Comp.StatusMessage = $"Camera feed closed ({camName}): {ev.Reason}";

        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
            UpdateProgramUi(ent.Owner, compUid, ent.Comp);
    }

    private NetworkConnectionCredentials BuildOsCameraCredentials(EntityUid compUid, out string authLabel, EntityUid? actor = null, EntityUid? progUid = null, string? description = null)
    {
        _computer.GetEffectiveSessionCredentials(compUid, out var heldTags, out var sessionLabel, includeBareMetalPassiveAcc: true);
        authLabel = heldTags.Count > 0
            ? (string.IsNullOrWhiteSpace(sessionLabel) ? "OS Auth" : $"OS Auth ({sessionLabel})")
            : string.Empty;

        return new NetworkConnectionCredentials
        {
            AccessTags = heldTags,
            Actor = actor,
            InitiatorProgramUid = progUid,
            Description = description
        };
    }

    private void RevalidateActiveCamerasAuth(Entity<SurveillanceCameraProgramComponent> ent, EntityUid compUid, bool cardRemoved = false)
    {
        var creds = BuildOsCameraCredentials(compUid, out var authLabel);
        ent.Comp.IsAuthorized = !string.IsNullOrEmpty(authLabel);
        ent.Comp.AuthorizedByLabel = authLabel;

        var disconnectedCount = 0;
        for (var i = ent.Comp.ActiveCameraUids.Count - 1; i >= 0; i--)
        {
            var camUid = ent.Comp.ActiveCameraUids[i];
            if (!Exists(camUid) || !_router.HasDeviceAccess(camUid, creds))
            {
                DisconnectSingleCamera(ent, camUid, compUid);
                disconnectedCount++;
            }
        }

        if (cardRemoved && (disconnectedCount > 0 || !ent.Comp.IsAuthorized))
        {
            ent.Comp.StatusMessage = disconnectedCount > 0
                ? $"ID card removed from slot — disconnected {disconnectedCount} unauthorized camera feed(s)."
                : "ID card removed from slot — camera authorization updated.";
        }
        else if (disconnectedCount > 0)
        {
            ent.Comp.StatusMessage = $"Credentials changed — disconnected {disconnectedCount} unauthorized camera feed(s).";
        }
    }

    [SubscribeLocalEvent]
    private void OnCameraDeactivated(Entity<SurveillanceCameraProgramComponent> ent, ref SurveillanceCameraDeactivateEvent ev)
    {
        if (!ent.Comp.ActiveCameraUids.Contains(ev.Camera) && ent.Comp.ActiveCameraUid != ev.Camera)
            return;

        var camName = Exists(ev.Camera) ? GetCameraDisplayName(ev.Camera) : "camera";
        DisconnectSingleCamera(ent, ev.Camera);
        ent.Comp.StatusMessage = $"Camera signal lost: {camName}.";

        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
            UpdateProgramUi(ent.Owner, compUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnCameraSpeechReceived(Entity<SurveillanceCameraProgramComponent> ent, ref SurveillanceCameraSpeechSendEvent ev)
    {
        var camUid = ev.Camera is { } c && ent.Comp.ActiveCameraUids.Contains(c)
            ? c
            : ent.Comp.ActiveCameraUid;

        if (camUid == null)
            return;

        var speaker = GetSpeakerVoiceName(ev.Speaker);
        var line = new CameraAudioLineDto(_clock.GetStationTime(), speaker, ev.Message);

        if (!ent.Comp.LiveAudioByCamera.TryGetValue(camUid.Value, out var camLines))
        {
            camLines = new List<CameraAudioLineDto>();
            ent.Comp.LiveAudioByCamera[camUid.Value] = camLines;
        }

        camLines.Add(line);
        while (camLines.Count > MaxLiveAudioLines)
            camLines.RemoveAt(0);

        if (ent.Comp.ActiveCameraUid == camUid.Value)
        {
            ent.Comp.LiveAudioFeed.Clear();
            ent.Comp.LiveAudioFeed.AddRange(camLines);
        }

        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
            UpdateProgramUi(ent.Owner, compUid, ent.Comp);
    }

    private void OnProgramBuiOpened(Entity<SurveillanceCameraProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        ent.Comp.ActiveViewers.Add(args.Actor);
        foreach (var camUid in ent.Comp.ActiveCameraUids)
        {
            if (Exists(camUid) && IsCameraOperational(camUid))
                _cameras.AddActiveViewer(camUid, args.Actor, ent.Owner);
        }

        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
        {
            _router.SubscribeToService(compUid, ent.Owner, NetworkConnectionType.GpsSubscription, "Surveillance Camera GPS Subscription");
            UpdateProgramUi(ent.Owner, compUid, ent.Comp);
        }
    }

    private void PruneInvalidViewers(SurveillanceCameraProgramComponent comp)
    {
        comp.ActiveViewers.RemoveWhere(v => !Exists(v) || TerminatingOrDeleted(v) || !HasComp<ActorComponent>(v));
    }

    private void OnProgramBuiClosed(Entity<SurveillanceCameraProgramComponent> ent, ref BoundUIClosedEvent args)
    {
        ent.Comp.ActiveViewers.Remove(args.Actor);
        PruneInvalidViewers(ent.Comp);

        var monitorToRemove = ent.Comp.ActiveViewers.Count == 0 ? ent.Owner : (EntityUid?) null;
        foreach (var camUid in ent.Comp.ActiveCameraUids.ToList())
        {
            if (Exists(camUid))
                _cameras.RemoveActiveViewer(camUid, args.Actor, monitorToRemove);
        }

        if (ent.Comp.ActiveViewers.Count == 0)
        {
            var compUid = _programQuery.TryComp(ent.Owner, out var prog) ? prog.Computer : null;
            if (compUid != null)
                _router.UnsubscribeFromService(compUid.Value, ent.Owner, NetworkConnectionType.GpsSubscription, "Surveillance camera closed.");
            DisconnectAllCameras(ent, compUid);
            if (compUid != null)
                UpdateProgramUi(ent.Owner, compUid.Value, ent.Comp);
        }
    }

    private void OnProgramAction(Entity<SurveillanceCameraProgramComponent> ent, ref SurveillanceCameraActionMessage msg)
    {
        var camRateKey = msg.Action switch
        {
            SurveillanceCameraAction.DownloadLogs => ComputerRateLimitSystem.KeyNetworkTransfer,
            SurveillanceCameraAction.Refresh => ComputerRateLimitSystem.KeyScan,
            _ => ComputerRateLimitSystem.KeyGeneral
        };
        if (!_rateLimit.TryConsume(msg.Actor, camRateKey))
            return;

        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, msg.Actor, out var blockReason))
        {
            ent.Comp.StatusMessage = blockReason;
            _computer.SendProgramActionToast(ent.Owner, blockReason, msg.Actor);
            UpdateProgramUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        ent.Comp.ActiveViewers.Add(msg.Actor);

        switch (msg.Action)
        {
            case SurveillanceCameraAction.Refresh:
                ent.Comp.StatusMessage = "Camera directory refreshed.";
                break;

            case SurveillanceCameraAction.SelectZone:
                ent.Comp.SelectedZone = string.IsNullOrWhiteSpace(msg.Zone)
                    ? "All"
                    : ComputerRateLimitSystem.Clamp(msg.Zone.Trim(), 48);
                break;

            case SurveillanceCameraAction.SelectCamera:
                if (msg.CameraEntity is { } camNet && TryGetEntity(camNet, out var camUid) && Exists(camUid.Value))
                    ConnectToCamera(ent, compUid, camUid.Value, msg.Actor);
                break;

            case SurveillanceCameraAction.SelectSingleCamera:
                if (msg.CameraEntity is { } singleCamNet && TryGetEntity(singleCamNet, out var singleCamUid) && Exists(singleCamUid.Value))
                {
                    if (!ent.Comp.ActiveCameraUids.Contains(singleCamUid.Value))
                        DisconnectAllCameras(ent, compUid);
                    ConnectToCamera(ent, compUid, singleCamUid.Value, msg.Actor);
                }
                break;

            case SurveillanceCameraAction.FocusCamera:
                if (msg.CameraEntity is { } focusNet &&
                    TryGetEntity(focusNet, out var focusUid) &&
                    ent.Comp.ActiveCameraUids.Contains(focusUid.Value))
                {
                    SetFocusedCamera(ent, focusUid.Value);
                    ent.Comp.StatusMessage = $"Focused {GetCameraDisplayName(focusUid.Value)}.";
                }
                break;

            case SurveillanceCameraAction.DisconnectCamera:
                if (msg.CameraEntity is { } discNet &&
                    TryGetEntity(discNet, out var discUid) &&
                    ent.Comp.ActiveCameraUids.Contains(discUid.Value))
                {
                    var name = Exists(discUid.Value) ? GetCameraDisplayName(discUid.Value) : "camera";
                    DisconnectSingleCamera(ent, discUid.Value);
                    ent.Comp.StatusMessage = $"Closed {name} ({ent.Comp.ActiveCameraUids.Count}/{SurveillanceCameraProgramComponent.MaxActiveCameras} active).";
                }
                break;

            case SurveillanceCameraAction.Disconnect:
                DisconnectAllCameras(ent);
                ent.Comp.StatusMessage = "Disconnected from all camera feeds.";
                break;

            case SurveillanceCameraAction.DownloadLogs:
                var dlTarget = ResolveTargetCamera(ent, msg.CameraEntity);
                HandleRemoteDownloadLogs(ent, compUid, dlTarget, msg.Actor);
                break;

            case SurveillanceCameraAction.ClearLogs:
                var clrTarget = ResolveTargetCamera(ent, msg.CameraEntity);
                if (clrTarget is { } clrCam && _logQuery.TryComp(clrCam, out var clrLog))
                {
                    if (!IsCameraOperational(clrCam))
                    {
                        ent.Comp.StatusMessage = "Cannot clear logs: camera is offline.";
                        break;
                    }

                    var clrCreds = BuildOsCameraCredentials(compUid, out _, msg.Actor, ent.Owner);
                    if (!_router.AttemptConnection(
                            compUid,
                            clrCam,
                            NetworkConnectionType.Command,
                            clrCreds,
                            out _,
                            out _,
                            out var clrErr,
                            registerPersistentConnection: false))
                    {
                        ent.Comp.StatusMessage = $"Cannot clear logs: {clrErr}";
                        break;
                    }

                    clrLog.Entries.Clear();
                    clrLog.UsedMemoryBytes = 0;
                    clrLog.DroppedEntries = 0;
                    AppendCameraLog((clrCam, clrLog), "SYS", $"Witness memory cleared remotely by [{_guid.GetGuid(compUid)}].");
                    ent.Comp.StatusMessage = "Cleared camera witness memory.";
                }
                break;
        }

        if (msg.Action != SurveillanceCameraAction.Refresh && msg.Action != SurveillanceCameraAction.SelectZone)
            _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor);
        UpdateProgramUi(ent.Owner, compUid, ent.Comp);
    }

    private EntityUid? ResolveTargetCamera(Entity<SurveillanceCameraProgramComponent> ent, NetEntity? requested)
    {
        if (requested is { } net && TryGetEntity(net, out var uid) && Exists(uid.Value))
            return uid.Value;

        return ent.Comp.ActiveCameraUid;
    }

    private void ConnectToCamera(Entity<SurveillanceCameraProgramComponent> ent, EntityUid compUid, EntityUid camUid, EntityUid actor)
    {
        if (!_cameraQuery.TryComp(camUid, out var camComp) || !IsCameraOperational(camUid, camComp))
        {
            ent.Comp.StatusMessage = "Camera offline, unpowered, or EMP-disabled.";
            return;
        }

        var camName = GetCameraDisplayName(camUid);
        var creds = BuildOsCameraCredentials(compUid, out _, actor, ent.Owner, $"Camera feed: {camName}");
        if (!_router.AttemptConnection(
                compUid,
                camUid,
                NetworkConnectionType.CameraFeed,
                creds,
                out _,
                out _,
                out var connErr,
                registerPersistentConnection: true))
        {
            ent.Comp.StatusMessage = connErr;
            return;
        }

        ent.Comp.ActiveViewers.Add(actor);

        if (ent.Comp.ActiveCameraUids.Contains(camUid))
        {
            SetFocusedCamera(ent, camUid);
            foreach (var viewer in ent.Comp.ActiveViewers)
            {
                if (Exists(viewer))
                    _cameras.AddActiveViewer(camUid, viewer, ent.Owner, camComp);
            }

            ent.Comp.StatusMessage = $"Focused {camName} ({ent.Comp.ActiveCameraUids.Count}/{SurveillanceCameraProgramComponent.MaxActiveCameras} active).";
            return;
        }

        if (ent.Comp.ActiveCameraUids.Count >= SurveillanceCameraProgramComponent.MaxActiveCameras)
        {
            var clientGuidFull = _guid.GetGuid(compUid);
            var camGuidFull = _guid.GetGuid(camUid);
            _router.UnregisterActiveConnection(compUid, $"{NetworkConnectionType.CameraFeed.ToProtocolTag()}-{clientGuidFull}-{camGuidFull}");
            ent.Comp.StatusMessage = $"Camera grid full ({SurveillanceCameraProgramComponent.MaxActiveCameras}/{SurveillanceCameraProgramComponent.MaxActiveCameras}) — close a feed first.";
            return;
        }

        ent.Comp.ActiveCameraUids.Add(camUid);
        ent.Comp.ActiveCameras.Add(GetNetEntity(camUid));
        SetFocusedCamera(ent, camUid);

        foreach (var viewer in ent.Comp.ActiveViewers)
        {
            if (Exists(viewer))
                _cameras.AddActiveViewer(camUid, viewer, ent.Owner, camComp);
        }

        _computer.SetProgramDynamicCpuBonus(ent.Owner, ent.Comp.ActiveCameraUids.Count * 25f);
        ent.Comp.StatusMessage = $"Connected to {camName} ({ent.Comp.ActiveCameraUids.Count}/{SurveillanceCameraProgramComponent.MaxActiveCameras} active).";
    }

    private void SetFocusedCamera(Entity<SurveillanceCameraProgramComponent> ent, EntityUid? camUid)
    {
        ent.Comp.ActiveCameraUid = camUid;
        ent.Comp.ActiveCamera = camUid is { } valid && Exists(valid) ? GetNetEntity(valid) : null;
        ent.Comp.LiveAudioFeed.Clear();
        if (camUid is { } uid && ent.Comp.LiveAudioByCamera.TryGetValue(uid, out var lines))
            ent.Comp.LiveAudioFeed.AddRange(lines);
    }

    private void DisconnectSingleCamera(Entity<SurveillanceCameraProgramComponent> ent, EntityUid camUid, EntityUid? compUid = null, bool notifyRouter = true)
    {
        if (Exists(camUid))
            _cameras.RemoveActiveViewers(camUid, new HashSet<EntityUid>(ent.Comp.ActiveViewers), ent.Owner);

        if (notifyRouter)
        {
            var cu = compUid ?? (_programQuery.TryComp(ent.Owner, out var prog) ? prog.Computer : null);
            if (cu is { Valid: true } validComp && Exists(validComp) && Exists(camUid))
            {
                var clientGuid = _guid.GetGuid(validComp);
                var camGuid = _guid.GetGuid(camUid);
                _router.UnregisterActiveConnection(validComp, $"{NetworkConnectionType.CameraFeed.ToProtocolTag()}-{clientGuid}-{camGuid}");
            }
        }

        ent.Comp.ActiveCameraUids.Remove(camUid);
        ent.Comp.LiveAudioByCamera.Remove(camUid);
        SyncActiveCameraNetList(ent);

        if (ent.Comp.ActiveCameraUid == camUid)
        {
            var nextFocus = ent.Comp.ActiveCameraUids.Count > 0 ? ent.Comp.ActiveCameraUids[^1] : (EntityUid?) null;
            SetFocusedCamera(ent, nextFocus);
        }

        _computer.SetProgramDynamicCpuBonus(ent.Owner, ent.Comp.ActiveCameraUids.Count * 25f);
    }

    private void DisconnectAllCameras(Entity<SurveillanceCameraProgramComponent> ent, EntityUid? compUid = null)
    {
        var cu = compUid ?? (_programQuery.TryComp(ent.Owner, out var prog) ? prog.Computer : null);
        var clientGuid = cu is { Valid: true } validComp && Exists(validComp) ? _guid.GetGuid(validComp) : string.Empty;
        var viewersCopy = new HashSet<EntityUid>(ent.Comp.ActiveViewers);
        foreach (var oldCam in ent.Comp.ActiveCameraUids)
        {
            if (Exists(oldCam))
            {
                _cameras.RemoveActiveViewers(oldCam, viewersCopy, ent.Owner);
                if (!string.IsNullOrEmpty(clientGuid) && cu != null)
                {
                    var camGuid = _guid.GetGuid(oldCam);
                    _router.UnregisterActiveConnection(cu.Value, $"{NetworkConnectionType.CameraFeed.ToProtocolTag()}-{clientGuid}-{camGuid}");
                }
            }
        }

        ent.Comp.ActiveCameraUids.Clear();
        ent.Comp.ActiveCameras.Clear();
        ent.Comp.LiveAudioByCamera.Clear();
        SetFocusedCamera(ent, null);
        _computer.SetProgramDynamicCpuBonus(ent.Owner, 0f);
    }

    private void SyncActiveCameraNetList(Entity<SurveillanceCameraProgramComponent> ent)
    {
        ent.Comp.ActiveCameras.Clear();
        foreach (var uid in ent.Comp.ActiveCameraUids)
        {
            if (Exists(uid))
                ent.Comp.ActiveCameras.Add(GetNetEntity(uid));
        }
    }

    private void HandleRemoteDownloadLogs(Entity<SurveillanceCameraProgramComponent> ent, EntityUid compUid, EntityUid? targetCamUid, EntityUid actor)
    {
        if (targetCamUid is not { } camUid || !_logQuery.TryComp(camUid, out var logComp))
        {
            ent.Comp.StatusMessage = "Connect to a camera first to download its witness logs.";
            return;
        }

        if (!IsCameraOperational(camUid))
        {
            ent.Comp.StatusMessage = "Download failed: camera is offline.";
            return;
        }

        var creds = BuildOsCameraCredentials(compUid, out _, actor, ent.Owner);
        if (!_router.AttemptConnection(
                compUid,
                camUid,
                NetworkConnectionType.FileDownload,
                creds,
                out _,
                out var router,
                out var connErr,
                registerPersistentConnection: false) || router == null)
        {
            ent.Comp.StatusMessage = $"Download failed: {connErr}";
            return;
        }

        if (!_fileSystem.TryFindFileSystem(compUid, out var localDrive, out _))
        {
            ent.Comp.StatusMessage = "Download failed: no local hard drive installed.";
            return;
        }

        if (_bandwidth.GetTransfersForProgram(ent.Owner).Count > 0)
        {
            ent.Comp.StatusMessage = "A camera log download is already in progress.";
            return;
        }

        var camGuid = _guid.GetGuid(camUid);
        var clientGuid = _guid.GetGuid(compUid);
        var byteSize = Math.Max(128, logComp.UsedMemoryBytes);
        var camName = GetCameraDisplayName(camUid);
        var pkt = new NetworkDataPacket
        {
            PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            SourceAddress = camGuid,
            TargetAddress = clientGuid,
            Protocol = "TCP/CAMLOG",
            PayloadSummary = $"Camera Witness Logs ({logComp.Entries.Count} entries) [{camName}]",
            ByteSize = byteSize,
            Timestamp = _timing.CurTime
        };

        var progUid = ent.Owner;
        var driveUid = localDrive.Value;
        var routerCompUid = _router.UnwrapComputerEntity(router.Value.Owner);

        _bandwidth.EnqueueRouterTransfer(router.Value, new QueuedRouterTransfer
        {
            Protocol = "TCP/CAMLOG",
            TargetPath = $"/logs/cam_{camGuid.ToLowerInvariant()}.txt",
            Description = $"Camera Logs [{camName}]",
            IsUpload = false,
            SourceCompUid = routerCompUid,
            TargetCompUid = compUid,
            InitiatorProgramUid = progUid,
            TotalBytes = byteSize,
            PacketMetadata = pkt,
            OnCompleted = _ =>
            {
                if (!Exists(progUid) || !TryComp<SurveillanceCameraProgramComponent>(progUid, out var curProg))
                    return;

                if (!Exists(camUid) || !_logQuery.TryComp(camUid, out var curLog) ||
                    !Exists(driveUid) || !TryComp<FileSystemComponent>(driveUid, out var curFs))
                {
                    curProg.StatusMessage = "Download failed: camera or local hard drive missing.";
                    UpdateProgramUi(progUid, compUid, curProg);
                    return;
                }

                if (TryDumpCameraLogsToDrive((camUid, curLog), driveUid, curFs, out var savedPath))
                    curProg.StatusMessage = $"Downloaded {curLog.Entries.Count} log(s) -> {savedPath}";
                else
                    curProg.StatusMessage = "Download failed: local hard drive full.";

                UpdateProgramUi(progUid, compUid, curProg);
            },
            OnAborted = (_, reason) =>
            {
                if (!Exists(progUid) || !TryComp<SurveillanceCameraProgramComponent>(progUid, out var curProg))
                    return;

                curProg.StatusMessage = $"Log download aborted: {reason}";
                UpdateProgramUi(progUid, compUid, curProg);
            }
        });

        ent.Comp.StatusMessage = $"Queued witness log download from {camName} ({byteSize} B)...";
    }

    public void UpdateProgramUi(EntityUid progUid, EntityUid compUid, SurveillanceCameraProgramComponent comp)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        var online = _router.HasActiveNetworkCard(compUid) && _router.IsNetworkConnected(compUid);
        var hasGps = online && _dataServer.IsGpsServiceAvailable(compUid, out _);
        var routerLabel = "OFFLINE";
        var dirEntries = new List<CameraDirectoryEntryDto>();
        var zoneSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "All" };
        var creds = BuildOsCameraCredentials(compUid, out var effectiveAuthLabel);
        var anyAuthedCamera = false;

        if (online)
        {
            var cams = GetReachableCamerasForComputer(compUid, out var router);
            if (router != null)
            {
                routerLabel = $"{MetaData(router.Value.Owner).EntityName} [{_guid.GetGuid(router.Value.Owner)}]";
            }

            foreach (var cam in cams)
            {
                var zone = GetCameraZone(cam.Owner);
                zoneSet.Add(zone);
                var isOp = IsCameraOperational(cam.Owner, cam.Comp);
                var isAuthed = _router.HasDeviceAccess(cam.Owner, creds);
                if (isAuthed)
                    anyAuthedCamera = true;
                var hasLog = _logQuery.TryComp(cam.Owner, out var lc);
                var hasMic = hasLog ? lc!.HasMicrophoneUpgrade : HasComp<SurveillanceCameraMicrophoneComponent>(cam.Owner);

                NetEntity? camGridNet = null;
                var camLocalPos = Vector2.Zero;
                if (hasGps)
                {
                    var camXform = Transform(cam.Owner);
                    camGridNet = camXform.GridUid is { Valid: true } gUid ? GetNetEntity(gUid) : null;
                    camLocalPos = camXform.GridUid is { Valid: true } g2
                        ? Vector2.Transform(_transform.GetWorldPosition(camXform), _transform.GetInvWorldMatrix(g2))
                        : _transform.GetWorldPosition(camXform);
                }

                dirEntries.Add(new CameraDirectoryEntryDto(
                    GetNetEntity(cam.Owner),
                    _guid.GetGuid(cam.Owner),
                    GetCameraDisplayName(cam.Owner),
                    zone,
                    isOp,
                    hasMic,
                    hasLog ? lc!.Entries.Count : 0,
                    hasLog ? lc!.UsedMemoryBytes : 0,
                    hasLog ? lc!.MaxMemoryBytes : 4096,
                    camGridNet,
                    camLocalPos,
                    isAuthed));
            }
        }
        else if (comp.ActiveCameraUids.Count > 0 || comp.ActiveCameraUid != null)
        {
            DisconnectAllCameras((progUid, comp));
        }

        var zones = zoneSet.OrderBy(z => z == "All" ? string.Empty : z, StringComparer.OrdinalIgnoreCase).ToList();

        if (comp.ActiveCameraUid != null && !comp.ActiveCameraUids.Contains(comp.ActiveCameraUid.Value))
        {
            var fallback = comp.ActiveCameraUids.Count > 0 ? comp.ActiveCameraUids[0] : (EntityUid?) null;
            SetFocusedCamera((progUid, comp), fallback);
        }
        else if (comp.ActiveCameraUid == null && comp.ActiveCameraUids.Count > 0)
        {
            SetFocusedCamera((progUid, comp), comp.ActiveCameraUids[0]);
        }

        var activeFeeds = new List<ActiveCameraFeedDto>(comp.ActiveCameraUids.Count);
        foreach (var camUid in comp.ActiveCameraUids)
        {
            if (!Exists(camUid))
                continue;

            var hasLog = _logQuery.TryComp(camUid, out var lc);
            var hasMic = hasLog ? lc!.HasMicrophoneUpgrade : HasComp<SurveillanceCameraMicrophoneComponent>(camUid);
            var camAudio = comp.LiveAudioByCamera.TryGetValue(camUid, out var lines)
                ? new List<CameraAudioLineDto>(lines)
                : new List<CameraAudioLineDto>();

            activeFeeds.Add(new ActiveCameraFeedDto(
                GetNetEntity(camUid),
                _guid.GetGuid(camUid),
                GetCameraDisplayName(camUid),
                GetCameraZone(camUid),
                hasMic,
                hasLog ? lc!.Entries.Count : 0,
                hasLog ? lc!.UsedMemoryBytes : 0,
                hasLog ? lc!.MaxMemoryBytes : 4096,
                hasLog ? lc!.DroppedEntries : 0,
                camAudio));
        }

        NetEntity? activeNet = null;
        var activeName = string.Empty;
        var activeGuid = string.Empty;
        var activeZone = string.Empty;
        var activeHasMic = false;
        var activeUsed = 0;
        var activeMax = 4096;
        var activeDropped = 0;
        var activeLogs = new List<CameraLogEntryDto>();

        if (comp.ActiveCameraUid is { } aUid && Exists(aUid) && IsCameraOperational(aUid))
        {
            activeNet = GetNetEntity(aUid);
            activeName = GetCameraDisplayName(aUid);
            activeGuid = _guid.GetGuid(aUid);
            activeZone = GetCameraZone(aUid);
            if (_logQuery.TryComp(aUid, out var aLog))
            {
                activeHasMic = aLog.HasMicrophoneUpgrade;
                activeUsed = aLog.UsedMemoryBytes;
                activeMax = aLog.MaxMemoryBytes;
                activeDropped = aLog.DroppedEntries;
                for (var i = aLog.Entries.Count - 1; i >= 0; i--)
                {
                    var e = aLog.Entries[i];
                    activeLogs.Add(new CameraLogEntryDto(e.Timestamp, e.Category, e.Message));
                }
            }
            else
            {
                activeHasMic = HasComp<SurveillanceCameraMicrophoneComponent>(aUid);
            }
        }

        var accFiles = GetAvailableAccFilePaths(compUid, ref comp.SelectedAccFilePath);
        var anchorUid = _computerQuery.TryComp(compUid, out var cComp) && cComp.HostMachine is { } hm ? hm : compUid;
        NetEntity? stationGrid = Transform(anchorUid).GridUid is { Valid: true } anchorGridUid ? GetNetEntity(anchorGridUid) : null;
        var effectiveAuth = anyAuthedCamera || !string.IsNullOrEmpty(effectiveAuthLabel);
        comp.IsAuthorized = effectiveAuth;
        comp.AuthorizedByLabel = effectiveAuthLabel;

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
        {
            _ui.SetUiState(progUid, ProgramUiKey.Key, new SurveillanceCameraUiState(
                online,
                routerLabel,
                comp.StatusMessage,
                comp.SelectedZone,
                activeNet,
                activeName,
                activeGuid,
                activeZone,
                activeHasMic,
                activeUsed,
                activeMax,
                activeDropped,
                zones,
                dirEntries,
                activeLogs,
                new List<CameraAudioLineDto>(comp.LiveAudioFeed),
                activeFeeds,
                SurveillanceCameraProgramComponent.MaxActiveCameras,
                effectiveAuth,
                effectiveAuthLabel,
                comp.SelectedAccFilePath,
                accFiles,
                hasGps ? stationGrid : null,
                hasGps));
        }
    }
}
