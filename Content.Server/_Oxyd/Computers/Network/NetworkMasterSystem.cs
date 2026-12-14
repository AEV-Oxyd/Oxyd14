using System.Numerics;
using Content.Server._Oxyd.Computers.Cameras;
using Content.Server._Oxyd.Computers.Servers;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Cameras;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.DeviceNetwork.Components;
using Content.Shared.SurveillanceCamera.Components;
using Robust.Shared.Map.Components;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Computers.Network;

/// <summary>
/// Server-side system for the Network Master topology mapper app (<c>/bin/net_master.nte</c>).
/// Requires an operational GPS service (<see cref="DataServerSystem.GpsServiceId"/>) to plot
/// all routers, router-to-router links, and connected devices with their GUIDs on the station map.
/// </summary>
public sealed partial class NetworkMasterSystem : EntitySystem
{
    [Dependency] private NetworkRouterSystem _router = default!;
    [Dependency] private DataServerSystem _dataServer = default!;
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private OxydCameraSystem _cameras = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private IGameTiming _timing = default!;

    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<NetworkRouterComponent> _routerQuery = default!;
    [Dependency] private EntityQuery<DeviceGuidComponent> _guidQuery = default!;
    [Dependency] private EntityQuery<MapGridComponent> _gridQuery = default!;

    public override void Initialize()
    {
        base.Initialize();

        Subs.BuiEvents<NetworkMasterProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnBuiOpened);
            subs.Event<BoundUIClosedEvent>(OnBuiClosed);
            subs.Event<NetworkMasterActionMessage>(OnActionMessage);
        });
    }

    [SubscribeLocalEvent]
    private void OnStartup(Entity<NetworkMasterProgramComponent> ent, ref ProgramStartupEvent args)
    {
        _router.SubscribeToService(args.ComputerUid, ent.Owner, NetworkConnectionType.GpsSubscription, "Network Master GPS Subscription");
        ScanAndUpdateUi(ent.Owner, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnActivated(Entity<NetworkMasterProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        _router.SubscribeToService(args.ComputerUid, ent.Owner, NetworkConnectionType.GpsSubscription, "Network Master GPS Subscription");
        if (IsOnScanCooldown(ent.Comp, out _) && ent.Comp.LastScanState != null)
        {
            PushCachedState(ent.Owner, ent.Comp, ent.Comp.StatusMessage);
            return;
        }

        ScanAndUpdateUi(ent.Owner, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnDeactivated(Entity<NetworkMasterProgramComponent> ent, ref ProgramDeactivatedEvent args)
    {
        _router.UnsubscribeFromService(args.ComputerUid, ent.Owner, NetworkConnectionType.GpsSubscription, "Network master deactivated.");
    }

    [SubscribeLocalEvent]
    private void OnTerminated(Entity<NetworkMasterProgramComponent> ent, ref ProgramTerminatedEvent args)
    {
        _router.UnsubscribeFromService(args.ComputerUid, ent.Owner, NetworkConnectionType.GpsSubscription, "Network master terminated.");
    }

    [SubscribeLocalEvent]
    private void OnHardwareChanged(Entity<NetworkMasterProgramComponent> ent, ref ComputerHardwareChangedEvent args)
    {
        ScanAndUpdateUi(ent.Owner, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnServiceSubscriptionChanged(Entity<NetworkMasterProgramComponent> ent, ref NetworkServiceSubscriptionChangedEvent args)
    {
        if (args.ServiceType != NetworkConnectionType.GpsSubscription)
            return;

        ScanAndUpdateUi(ent.Owner, ent.Comp);
    }

    private void OnBuiOpened(Entity<NetworkMasterProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        var compUid = _router.ResolveComputerFromProgram(ent.Owner);
        if (compUid.IsValid())
            _router.SubscribeToService(compUid, ent.Owner, NetworkConnectionType.GpsSubscription, "Network Master GPS Subscription");

        ScanAndUpdateUi(ent.Owner, ent.Comp);
    }

    private void OnBuiClosed(Entity<NetworkMasterProgramComponent> ent, ref BoundUIClosedEvent args)
    {
        if (!_ui.HasUi(ent.Owner, ProgramUiKey.Key) || !_ui.IsUiOpen(ent.Owner, ProgramUiKey.Key))
        {
            var compUid = _router.ResolveComputerFromProgram(ent.Owner);
            if (compUid.IsValid())
                _router.UnsubscribeFromService(compUid, ent.Owner, NetworkConnectionType.GpsSubscription, "Network master closed.");
        }
    }

    private void OnActionMessage(Entity<NetworkMasterProgramComponent> ent, ref NetworkMasterActionMessage msg)
    {
        if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyScan))
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, msg.Actor, out var blockReason, checkHostLock: false))
        {
            ent.Comp.StatusMessage = blockReason;
            _computer.SendProgramActionToast(ent.Owner, blockReason, msg.Actor);
            ScanAndUpdateUi(ent.Owner, ent.Comp);
            return;
        }

        switch (msg.Action)
        {
            case NetworkMasterAction.Refresh:
                if (IsOnScanCooldown(ent.Comp, out var remainingSeconds))
                {
                    var cooldownMsg = $"Scan on cooldown — wait {remainingSeconds}s before scanning again.";
                    ent.Comp.StatusMessage = cooldownMsg;
                    _computer.SendProgramActionToast(ent.Owner, cooldownMsg, msg.Actor);
                    PushCachedState(ent.Owner, ent.Comp, cooldownMsg);
                    break;
                }

                ScanAndUpdateUi(ent.Owner, ent.Comp);
                _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor);
                break;
        }
    }

    private bool IsOnScanCooldown(NetworkMasterProgramComponent comp, out int remainingSeconds)
    {
        remainingSeconds = 0;
        if (comp.LastScanTime is not { } lastScan)
            return false;

        var remaining = NetworkMasterProgramComponent.ScanCooldown - (_timing.CurTime - lastScan);
        if (remaining <= TimeSpan.Zero)
            return false;

        remainingSeconds = Math.Max(1, (int) Math.Ceiling(remaining.TotalSeconds));
        return true;
    }

    private void PushCachedState(EntityUid progUid, NetworkMasterProgramComponent comp, string statusMessage)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        if (comp.LastScanState is not { } cached)
            return;

        _ui.SetUiState(progUid, ProgramUiKey.Key, new NetworkMasterUiState(
            cached.LocalGuid,
            cached.ConnectedRouterGuid,
            cached.HasNetworkCard,
            cached.IsOnline,
            cached.HasGpsService,
            statusMessage,
            cached.StationGrid,
            cached.Devices,
            cached.RouterLinks,
            comp.LastScanTime));
    }

    public void ScanAndUpdateUi(EntityUid progUid, NetworkMasterProgramComponent comp)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        var compUid = _router.ResolveComputerFromProgram(progUid);
        var hasNic = _router.HasActiveNetworkCard(compUid);
        var isOnline = hasNic && _router.IsNetworkConnected(compUid);
        var localGuid = _router.EnsureDeviceGuid(compUid);
        var nearestRouter = isOnline ? _router.FindNearestRouter(compUid) : null;
        var connectedRouterGuid = nearestRouter != null ? _router.EnsureDeviceGuid(nearestRouter.Value.Owner) : "OFFLINE";

        if (!isOnline)
        {
            comp.StatusMessage = !hasNic
                ? "Network offline — no active network card installed."
                : "Network offline — no operational station router reachable.";
            _ui.SetUiState(progUid, ProgramUiKey.Key, new NetworkMasterUiState(
                localGuid,
                connectedRouterGuid,
                hasNic,
                isOnline: false,
                hasGpsService: false,
                comp.StatusMessage,
                stationGrid: null,
                new List<NetworkMasterDeviceNodeDto>(),
                new List<NetworkMasterRouterLinkDto>(),
                comp.LastScanTime));
            return;
        }

        if (!_dataServer.IsGpsServiceAvailable(compUid, out var gpsError))
        {
            comp.StatusMessage = string.IsNullOrWhiteSpace(gpsError)
                ? "GPS service unavailable — requires an operational GPS server on the network."
                : gpsError;
            _ui.SetUiState(progUid, ProgramUiKey.Key, new NetworkMasterUiState(
                localGuid,
                connectedRouterGuid,
                hasNic,
                isOnline: true,
                hasGpsService: false,
                comp.StatusMessage,
                stationGrid: null,
                new List<NetworkMasterDeviceNodeDto>(),
                new List<NetworkMasterRouterLinkDto>(),
                comp.LastScanTime));
            return;
        }

        var anchorUid = _computerQuery.TryComp(compUid, out var selfComp) && selfComp.HostMachine is { Valid: true } hm
            ? hm
            : compUid;
        var anchorXform = Transform(anchorUid);
        EntityUid? fallbackGridUid = anchorXform.GridUid is { Valid: true } ag && _gridQuery.HasComp(ag) ? ag : null;
        NetEntity? stationGridNet = fallbackGridUid is { Valid: true } sg ? GetNetEntity(sg) : null;

        var devices = new List<NetworkMasterDeviceNodeDto>();
        var routerLinks = new List<NetworkMasterRouterLinkDto>();
        var seenRouterUids = new HashSet<EntityUid>();
        var routerGuidByUid = new Dictionary<EntityUid, string>();
        var seenDeviceGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var network = _router.GetNetworkForDevice(compUid);
        var routerCandidates = network != null
            ? (IEnumerable<EntityUid>) network.Routers
            : nearestRouter != null
                ? new[] { nearestRouter.Value.Owner }
                : Array.Empty<EntityUid>();

        // 1) Collect all operational routers in the connected RouterNetwork
        foreach (var routerUid in routerCandidates)
        {
            if (TerminatingOrDeleted(routerUid) || !_router.IsRouterOperational(routerUid))
                continue;

            var rGuid = _router.EnsureDeviceGuid(routerUid);
            if (_router.IsGuidBlacklisted(compUid, rGuid))
                continue;

            seenRouterUids.Add(routerUid);
            routerGuidByUid[routerUid] = rGuid;
            seenDeviceGuids.Add(rGuid);

            var hasCoords = TryGetGridLocalCoords(routerUid, out var gridNet, out var localPos);
            if (hasCoords && gridNet != null)
                stationGridNet ??= gridNet;

            devices.Add(new NetworkMasterDeviceNodeDto(
                rGuid,
                MetaData(routerUid).EntityName,
                "Router",
                isRouter: true,
                connectedRouterGuid: null,
                GetNetEntity(routerUid),
                gridNet,
                localPos,
                hasCoords,
                isLocal: routerUid == anchorUid,
                isOnline: true));
        }

        // 2) Collect all router-to-router connections from RouterNetwork.Adjacency
        if (network != null)
        {
            var seenPairs = new HashSet<(int, int)>();
            foreach (var (routerA, peers) in network.Adjacency)
            {
                if (!routerGuidByUid.TryGetValue(routerA, out var guidA))
                    continue;

                foreach (var routerB in peers)
                {
                    if (routerA == routerB || !routerGuidByUid.TryGetValue(routerB, out var guidB))
                        continue;

                    var idA = routerA.Id;
                    var idB = routerB.Id;
                    var pair = idA < idB ? (idA, idB) : (idB, idA);
                    if (!seenPairs.Add(pair))
                        continue;

                    routerLinks.Add(new NetworkMasterRouterLinkDto(guidA, guidB));
                }
            }
        }

        // 3) Collect all reachable networked computers / consoles / servers / PDAs
        foreach (var (targetCompUid, targetComp) in _router.GetReachableDevicesWithComp<OxydComputerComponent>(compUid))
        {
            if (TerminatingOrDeleted(targetCompUid))
                continue;

            if (!_router.HasActiveNetworkCard(targetCompUid))
                continue;

            if (!targetComp.IsBooted || targetComp.PowerWireCut || targetComp.NetworkWireCut ||
                (targetComp.RequirePowerToBoot && !targetComp.IsPowered))
            {
                continue;
            }

            var hostUid = targetComp.HostMachine is { Valid: true } host && Exists(host) ? host : targetCompUid;
            if (seenRouterUids.Contains(hostUid) || _routerQuery.HasComp(hostUid))
                continue;

            var devRouter = _router.FindNearestRouter(targetCompUid);
            if (devRouter == null || !seenRouterUids.Contains(devRouter.Value.Owner))
                continue;

            var devGuid = _router.EnsureDeviceGuid(targetCompUid);
            if (_router.IsGuidBlacklisted(compUid, devGuid) || !seenDeviceGuids.Add(devGuid))
                continue;

            var devRouterGuid = routerGuidByUid[devRouter.Value.Owner];
            var displayName = MetaData(hostUid).EntityName;
            var deviceType = _router.ClassifyComputerDeviceType(targetCompUid, targetComp, hostUid == targetCompUid ? null : hostUid);
            var hasCoords = TryGetGridLocalCoords(hostUid, out var gridNet, out var localPos);
            if (hasCoords && gridNet != null)
                stationGridNet ??= gridNet;

            devices.Add(new NetworkMasterDeviceNodeDto(
                devGuid,
                displayName,
                deviceType,
                isRouter: false,
                devRouterGuid,
                GetNetEntity(hostUid),
                gridNet,
                localPos,
                hasCoords,
                isLocal: targetCompUid == compUid,
                isOnline: true));
        }

        // 4) Collect all reachable operational Wi-Fi surveillance cameras
        foreach (var (camUid, camComp) in _router.GetReachableDevicesWithComp<SurveillanceCameraComponent>(compUid))
        {
            if (TerminatingOrDeleted(camUid) || !_cameras.IsCameraOperational(camUid, camComp))
                continue;

            var camGuid = _guidQuery.TryComp(camUid, out var guidComp) && !string.IsNullOrEmpty(guidComp.Guid)
                ? guidComp.Guid
                : _router.EnsureDeviceGuid(camUid);
            if (string.IsNullOrEmpty(camGuid) || _router.IsGuidBlacklisted(compUid, camGuid) || !seenDeviceGuids.Add(camGuid))
                continue;

            var camRouter = _router.FindClosestRouterForDevice(camUid);
            if (camRouter == null || !seenRouterUids.Contains(camRouter.Value.Owner))
                continue;

            var camRouterGuid = routerGuidByUid[camRouter.Value.Owner];
            var hasCoords = TryGetGridLocalCoords(camUid, out var gridNet, out var localPos);
            if (hasCoords && gridNet != null)
                stationGridNet ??= gridNet;

            devices.Add(new NetworkMasterDeviceNodeDto(
                camGuid,
                _cameras.GetCameraDisplayName(camUid),
                "Camera",
                isRouter: false,
                camRouterGuid,
                GetNetEntity(camUid),
                gridNet,
                localPos,
                hasCoords,
                isLocal: false,
                isOnline: true));
        }

        comp.LastScanTime = _timing.CurTime;
        var routerCount = seenRouterUids.Count;
        var deviceCount = devices.Count - routerCount;
        comp.StatusMessage = $"GPS Topology Active — {routerCount} router(s), {deviceCount} device(s), {routerLinks.Count} router link(s).";

        var state = new NetworkMasterUiState(
            localGuid,
            connectedRouterGuid,
            hasNic,
            isOnline: true,
            hasGpsService: true,
            comp.StatusMessage,
            stationGridNet,
            devices,
            routerLinks,
            comp.LastScanTime);
        comp.LastScanState = state;
        _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }

    private bool TryGetGridLocalCoords(EntityUid targetUid, out NetEntity? gridNet, out Vector2 localPos)
    {
        gridNet = null;
        localPos = Vector2.Zero;

        if (!Exists(targetUid))
            return false;

        var xform = Transform(targetUid);
        if (xform.GridUid is { Valid: true } gUid && _gridQuery.HasComp(gUid))
        {
            gridNet = GetNetEntity(gUid);
            localPos = Vector2.Transform(_transform.GetWorldPosition(xform), _transform.GetInvWorldMatrix(gUid));
            return true;
        }

        localPos = _transform.GetWorldPosition(xform);
        return true;
    }
}
