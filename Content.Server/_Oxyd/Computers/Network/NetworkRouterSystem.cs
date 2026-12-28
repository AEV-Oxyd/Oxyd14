using System.Collections.Frozen;
using Content.Server._Oxyd.Computers.Cameras;
using Content.Server._Oxyd.Computers.Programs;
using Content.Server._Oxyd.Computers.ScreenSharing;
using Content.Server._Oxyd.Computers.Servers;
using Content.Server._Oxyd.Framework;
using Content.Server.Atmos.Monitor.Components;
using Content.Server.Power.Components;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Packets;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Access;
using Content.Shared.Access.Components;
using Content.Shared.Access.Systems;
using Content.Shared.APC;
using Content.Shared.Cloning;
using Content.Shared.DeviceLinking;
using Content.Shared.DeviceLinking.Components;
using Content.Shared.DeviceLinking.Events;
using Content.Shared.DeviceLinking.Systems;
using Content.Shared.DeviceNetwork.Components;
using Content.Shared.GameTicking;
using Content.Shared.Medical.Cryogenics;
using Content.Shared.Power;
using Content.Shared.Research.Components;
using Content.Shared.SurveillanceCamera.Components;
using Robust.Shared.EntitySerialization;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Map.Events;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Computers.Network;

/// <summary>
/// Directed local event raised on a subscribed program entity whenever its network-level service
/// subscription binds to a server, switches servers, or loses its server (<see cref="ServerUid"/> is null).
/// </summary>
[ByRefEvent]
public readonly record struct NetworkServiceSubscriptionChangedEvent(
    NetworkConnectionType ServiceType,
    EntityUid ComputerUid,
    EntityUid? ServerUid,
    string Reason);

public sealed partial class NetworkRouterSystem : EntitySystem
{
    [Dependency] private DeviceGuidSystem _guid = default!;
    [Dependency] private NetworkBandwidthSystem _bandwidth = default!;
    [Dependency] private SharedFileSystemSystem _fileSystem = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private ChunkEntitySystem _chunkEntities = default!;
    [Dependency] private SharedMapSystem _mapSystem = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private DeviceLinkSystem _deviceLink = default!;
    [Dependency] private OxydComputerSystem _computer = default!;
    [Dependency] private OxydCameraSystem _cameras = default!;
    [Dependency] private DataServerSystem _dataServer = default!;
    [Dependency] private AccessReaderSystem _accessReader = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private IComponentFactory _compFactory = default!;
    [Dependency] private ComponentLifecycleDispatchSystem _compLifecycle = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;
    [Dependency] private StationAppsSystem _stationApps = default!;
    [Dependency] private RecordsProgramsSystem _recordsPrograms = default!;
    [Dependency] private ServerRemoteScreenSystem _remoteScreen = default!;
    [Dependency] private TerminalSystem _terminal = default!;
    [Dependency] private NetworkCoreOsSystem _networkCoreOs = default!;
    [Dependency] private SharedZLevelsSystem _zLevels = default!;
    [Dependency] private SharedZNetworkRiserSystem _zRisers = default!;

    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<ComputerStatsComponent> _statsQuery = default!;
    [Dependency] private EntityQuery<ComputerNetworkCardComponent> _nicQuery = default!;
    [Dependency] private EntityQuery<OxydNetworkDeviceComponent> _netDeviceQuery = default!;
    [Dependency] private EntityQuery<ActiveNetworkConnectionsComponent> _activeConnQuery = default!;
    [Dependency] private EntityQuery<NetworkServiceSubscriptionsComponent> _serviceSubQuery = default!;
    [Dependency] private EntityQuery<RouterDeviceCacheComponent> _routerCacheQuery = default!;
    [Dependency] private EntityQuery<EmbeddedComputerHostComponent> _hostQuery = default!;
    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<NetworkRouterComponent> _routerQuery = default!;
    [Dependency] private EntityQuery<StaticRouterComponent> _staticRouterQuery = default!;
    [Dependency] private EntityQuery<CrossGridRouterComponent> _crossGridRouterQuery = default!;
    [Dependency] private EntityQuery<MobileRouterComponent> _mobileRouterQuery = default!;
    [Dependency] private EntityQuery<NetworkChunkComponent> _netChunkQuery = default!;
    [Dependency] private EntityQuery<ChunkContainerComponent> _chunkContainerQuery = default!;
    [Dependency] private EntityQuery<ChunkEntityComponent> _chunkEntityQuery = default!;
    [Dependency] private EntityQuery<RegisteredRouterChunksComponent> _regRouterQuery = default!;
    [Dependency] private EntityQuery<RegisteredEndpointChunkComponent> _regEndpointQuery = default!;
    [Dependency] private EntityQuery<PendingNetworkChunkIndexComponent> _pendingChunkIndexQuery = default!;
    [Dependency] private EntityQuery<MapGridComponent> _gridQuery = default!;
    [Dependency] private EntityQuery<TransformComponent> _xformQuery = default!;
    [Dependency] private EntityQuery<SurveillanceCameraComponent> _camQuery = default!;
    [Dependency] private EntityQuery<DeviceNetworkComponent> _devNetQuery = default!;
    [Dependency] private EntityQuery<AccessReaderComponent> _accessReaderQuery = default!;
    [Dependency] private EntityQuery<ApcPowerReceiverComponent> _powerQuery = default!;
    [Dependency] private EntityQuery<DeviceLinkSourceComponent> _sourceQuery = default!;
    [Dependency] private EntityQuery<DeviceLinkSinkComponent> _sinkQuery = default!;
    [Dependency] private EntityQuery<NetworkBandwidthComponent> _bwQuery = default!;
    [Dependency] private EntityQuery<ActiveOpenPacketSnifferUiComponent> _activeSnifferUiQuery = default!;
    [Dependency] private EntityQuery<ActiveMobileNetworkEndpointComponent> _mobileEndpointQuery = default!;
    [Dependency] private EntityQuery<ActiveRouterTransitConnectionsComponent> _transitConnQuery = default!;

    private static readonly ProtoId<SourcePortPrototype> PortComputerCommandSender = "ComputerCommandSender";
    private static readonly ProtoId<AccessLevelPrototype> SystemAdminAccess = "SystemAdmin";

    private const float RouterLookupRange = 512f;
    private const float MobileEndpointPollInterval = 1.0f;
    private const int MaxDnsEntries = 64;
    private const int MaxBlacklistEntries = 128;
    private const int MaxSnifferPayloadChars = 8192;
    private const int MaxSnifferEntryCount = 64;

    private static readonly Type[] StaticIndexedComponentTypes =
    {
        typeof(OxydComputerComponent),
        typeof(SurveillanceCameraComponent),
        typeof(ApcComponent),
        typeof(AirAlarmComponent),
        typeof(DataServerComponent),
        typeof(ResearchServerComponent),
        typeof(CryoPodComponent),
        typeof(CloningPodComponent),
    };

    private float _mobilePollAccum;
    private FrozenSet<Type> _indexedCompTypes = FrozenSet<Type>.Empty;

#if DEBUG
    private bool _flushingEntities;
#endif

    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<BeforeSerializationEvent>(OnBeforeSerialization, before: [typeof(ChunkEntitySystem)]);

#if DEBUG
        EntityManager.BeforeEntityFlush += OnBeforeEntityFlush;
        EntityManager.AfterEntityFlush += OnAfterEntityFlush;
#endif

        Subs.BuiEvents<RouterProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnRouterProgramBuiOpened);
            subs.Event<BoundUIClosedEvent>(OnRouterProgramBuiClosed);
            subs.Event<RouterActionMessage>(OnRouterUiMessage);
        });

        Subs.BuiEvents<PacketSnifferProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnSnifferBuiOpened);
            subs.Event<BoundUIClosedEvent>(OnSnifferBuiClosed);
            subs.Event<PacketSnifferActionMessage>(OnSnifferUiMessage);
        });

        Subs.BuiEvents<NetNavigatorProgramComponent>(ProgramUiKey.Key, subs =>
        {
            subs.Event<NetNavigatorActionMessage>(OnNetNavigatorUiMessage);
        });

        _indexedCompTypes = ComponentTypeSubscriptionHelper.DiscoverByInterface<IRouterIndexedComponent>(
            _compFactory,
            StaticIndexedComponentTypes);

        _compLifecycle.Register(
            _indexedCompTypes,
            onAdded: OnIndexedComponentAdded,
            onRemoved: OnIndexedComponentRemoved);
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        ProcessPendingChunkIndexes();
        ProcessPendingRouterCacheCleanups();

        _mobilePollAccum += frameTime;
        if (_mobilePollAccum < MobileEndpointPollInterval)
            return;

        _mobilePollAccum = 0f;
        var curTime = _timing.CurTime;
        var mobileQuery = EntityQueryEnumerator<ActiveMobileNetworkEndpointComponent, OxydComputerComponent>();
        while (mobileQuery.MoveNext(out var compUid, out var mobile, out _))
        {
            if (curTime < mobile.NextUpdate)
                continue;

            mobile.NextUpdate = curTime + TimeSpan.FromSeconds(MobileEndpointPollInterval);

            var carrier = GetCarrierEntity(compUid);
            if ((_xformQuery.TryComp(carrier, out var xform) && xform.Anchored && xform.GridUid != null) ||
                !HasActiveNetworkCard(compUid))
            {
                if (mobile.LastRouter is { Valid: true } prevR)
                {
                    if (_routerCacheQuery.TryComp(prevR, out var prevCache))
                        prevCache.MobileEndpoints.Remove(compUid);
                    MarkDeviceForRouterRemovalOn(prevR, compUid, "Mobile endpoint lost network card or re-anchored.");
                }

                RemCompDeferred<ActiveMobileNetworkEndpointComponent>(compUid);
                RefreshEndpointChunkIndex(compUid);
                continue;
            }

            var router = FindNearestRouter(compUid);
            var newRouterUid = router?.Owner;
            if (mobile.LastRouter != newRouterUid)
            {
                if (mobile.LastRouter is { Valid: true } oldRouter)
                {
                    if (_routerCacheQuery.TryComp(oldRouter, out var oldCache))
                        oldCache.MobileEndpoints.Remove(compUid);
                    MarkDeviceForRouterRemovalOn(oldRouter, compUid, "Mobile endpoint moved out of router range.");
                }

                mobile.LastRouter = newRouterUid;
                if (newRouterUid is { Valid: true } nr)
                {
                    EnsureComp<RouterDeviceCacheComponent>(nr).MobileEndpoints.Add(compUid);
                    AddDeviceToRouterCache(nr, compUid);
                }
            }
        }

        var mobileRouterQuery = EntityQueryEnumerator<ActiveMobileRouterComponent, MobileRouterComponent, NetworkRouterComponent>();
        while (mobileRouterQuery.MoveNext(out var mrUid, out var mrActive, out var mobileComp, out var mrComp))
        {
            if (curTime < mrActive.NextUpdate)
                continue;

            mrActive.NextUpdate = curTime + TimeSpan.FromSeconds(MobileEndpointPollInterval);
            RefreshMobileRouterUplink((mrUid, mobileComp, mrComp));
        }
    }

    public override void Shutdown()
    {
        base.Shutdown();
        _compLifecycle.Unregister(
            _indexedCompTypes,
            onAdded: OnIndexedComponentAdded,
            onRemoved: OnIndexedComponentRemoved);
#if DEBUG
        EntityManager.BeforeEntityFlush -= OnBeforeEntityFlush;
        EntityManager.AfterEntityFlush -= OnAfterEntityFlush;
#endif
    }

    private bool TryGetRegistry(out NetworkRouterRegistrySingletonComponent? registry)
    {
        if (TrySingle<NetworkRouterRegistrySingletonComponent>(out var ent) &&
            !TerminatingOrDeleted(ent.Value.Owner))
        {
            registry = ent.Value.Comp;
            return true;
        }

        registry = null;
        return false;
    }

    private NetworkRouterRegistrySingletonComponent? GetOrCreateRegistry()
    {
        if (TryGetRegistry(out var existing))
            return existing;

#if DEBUG
        if (_flushingEntities)
            return null;
#endif

        var uid = Spawn(null, MapCoordinates.Nullspace);
        return AddComp<NetworkRouterRegistrySingletonComponent>(uid);
    }

    [SubscribeLocalEvent]
    private void OnRoundRestartCleanup(RoundRestartCleanupEvent ev)
    {
    }

    [SubscribeLocalEvent]
    private void OnPostGridSplit(ref PostGridSplitEvent ev)
    {
        var affectedRouters = new HashSet<EntityUid>();
        var affectedEndpoints = new HashSet<EntityUid>();

        void CollectFromGridChunks(EntityUid gridUid)
        {
            if (!gridUid.Valid)
                return;

            var chunks = _chunkEntities.GetChunks(gridUid);
            while (chunks.MoveNext(out var chunkEnt))
            {
                if (!_netChunkQuery.TryComp(chunkEnt.Value.Owner, out var netChunk))
                    continue;

                foreach (var rUid in netChunk.StaticRouters)
                    affectedRouters.Add(rUid);

                foreach (var epUid in netChunk.StaticDevices)
                    affectedEndpoints.Add(epUid);
            }
        }

        CollectFromGridChunks(ev.OldGrid);
        CollectFromGridChunks(ev.Grid);

        if (TryGetRegistry(out var reg))
        {
            if (reg!.StaticRoutersByGrid.TryGetValue(ev.OldGrid, out var oldGridRouters))
            {
                foreach (var rUid in oldGridRouters)
                    affectedRouters.Add(rUid);
            }

            if (reg.StaticRoutersByGrid.TryGetValue(ev.Grid, out var newGridRouters))
            {
                foreach (var rUid in newGridRouters)
                    affectedRouters.Add(rUid);
            }
        }

        foreach (var rUid in affectedRouters)
            RefreshRouterChunkIndex(rUid);

        foreach (var epUid in affectedEndpoints)
            RefreshEndpointChunkIndex(epUid);

        if (affectedRouters.Count > 0)
            MarkRoutersTopologyDirty(affectedRouters, validateActiveRoutes: true);
    }

    [SubscribeLocalEvent]
    private void OnStaticRouterStartup(Entity<StaticRouterComponent> ent, ref ComponentStartup args)
    {
        if (!_routerQuery.TryComp(ent.Owner, out var router))
            return;

        RegisterRouterSsid(ent.Owner, router.NetworkId);
        RefreshRouterChunkIndex((ent.Owner, ent.Comp, router));
        MarkRouterTopologyDirty(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnStaticRouterAnchorChanged(Entity<StaticRouterComponent> ent, ref AnchorStateChangedEvent args)
    {
        if (!_routerQuery.TryComp(ent.Owner, out var router))
            return;

        if (!args.Anchored)
            CloseAllConnectionsOnRouter((ent.Owner, router), "Station network router unanchored.");

        RefreshRouterChunkIndex((ent.Owner, ent.Comp, router));
        MarkRouterTopologyDirty(ent.Owner, validateActiveRoutes: true);
    }

    [SubscribeLocalEvent]
    private void OnStaticRouterParentChanged(Entity<StaticRouterComponent> ent, ref EntParentChangedMessage args)
    {
        if (!_routerQuery.TryComp(ent.Owner, out var router))
            return;

        RefreshRouterChunkIndex((ent.Owner, ent.Comp, router));
        MarkRouterTopologyDirty(ent.Owner, validateActiveRoutes: true);
    }

    [SubscribeLocalEvent]
    private void OnStaticRouterTerminating(Entity<StaticRouterComponent> ent, ref EntityTerminatingEvent args)
    {
        CleanupTopologyRouter(ent.Owner, "Station network router terminated.");
    }

    [SubscribeLocalEvent]
    private void OnStaticRouterShutdown(Entity<StaticRouterComponent> ent, ref ComponentShutdown args)
    {
        CleanupTopologyRouter(ent.Owner, "Station network router shut down.");
    }

    [SubscribeLocalEvent]
    private void OnCrossGridRouterStartup(Entity<CrossGridRouterComponent> ent, ref ComponentStartup args)
    {
        if (!_routerQuery.TryComp(ent.Owner, out var router))
            return;

        RegisterRouterSsid(ent.Owner, router.NetworkId);
        RefreshRouterChunkIndex((ent.Owner, ent.Comp, router));
        MarkRouterTopologyDirty(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnCrossGridRouterAnchorChanged(Entity<CrossGridRouterComponent> ent, ref AnchorStateChangedEvent args)
    {
        if (!_routerQuery.TryComp(ent.Owner, out var router))
            return;

        if (!args.Anchored)
            CloseAllConnectionsOnRouter((ent.Owner, router), "Station network router unanchored.");

        RefreshRouterChunkIndex((ent.Owner, ent.Comp, router));
        MarkRouterTopologyDirty(ent.Owner, validateActiveRoutes: true);
    }

    [SubscribeLocalEvent]
    private void OnCrossGridRouterParentChanged(Entity<CrossGridRouterComponent> ent, ref EntParentChangedMessage args)
    {
        if (!_routerQuery.TryComp(ent.Owner, out var router))
            return;

        RefreshRouterChunkIndex((ent.Owner, ent.Comp, router));
        MarkRouterTopologyDirty(ent.Owner, validateActiveRoutes: true);
    }

    [SubscribeLocalEvent]
    private void OnCrossGridRouterMoved(Entity<CrossGridRouterComponent> ent, ref MoveEvent args)
    {
        if (args.NewPosition.EntityId != args.OldPosition.EntityId ||
            (args.NewPosition.Position - args.OldPosition.Position).LengthSquared() > 0.01f)
        {
            if (_routerQuery.TryComp(ent.Owner, out var router))
                RefreshRouterChunkIndex((ent.Owner, ent.Comp, router));
            MarkRouterTopologyDirty(ent.Owner, validateActiveRoutes: true);
        }
    }

    [SubscribeLocalEvent]
    private void OnCrossGridRouterTerminating(Entity<CrossGridRouterComponent> ent, ref EntityTerminatingEvent args)
    {
        CleanupTopologyRouter(ent.Owner, "Station network router terminated.");
    }

    [SubscribeLocalEvent]
    private void OnCrossGridRouterShutdown(Entity<CrossGridRouterComponent> ent, ref ComponentShutdown args)
    {
        CleanupTopologyRouter(ent.Owner, "Station network router shut down.");
    }

    [SubscribeLocalEvent]
    private void OnMobileRouterStartup(Entity<MobileRouterComponent> ent, ref ComponentStartup args)
    {
        if (!_routerQuery.TryComp(ent.Owner, out var router))
            return;

        RegisterRouterSsid(ent.Owner, router.NetworkId);
        EnsureComp<ActiveMobileRouterComponent>(ent.Owner);
        RefreshMobileRouterUplink((ent.Owner, ent.Comp, router));
    }

    [SubscribeLocalEvent]
    private void OnMobileRouterAnchorChanged(Entity<MobileRouterComponent> ent, ref AnchorStateChangedEvent args)
    {
        if (_routerQuery.TryComp(ent.Owner, out var router))
            RefreshMobileRouterUplink((ent.Owner, ent.Comp, router));
    }

    [SubscribeLocalEvent]
    private void OnMobileRouterParentChanged(Entity<MobileRouterComponent> ent, ref EntParentChangedMessage args)
    {
        if (_routerQuery.TryComp(ent.Owner, out var router))
            RefreshMobileRouterUplink((ent.Owner, ent.Comp, router));
    }

    [SubscribeLocalEvent]
    private void OnMobileRouterTerminating(Entity<MobileRouterComponent> ent, ref EntityTerminatingEvent args)
    {
        CleanupMobileRouter(ent, "Station network router terminated.");
    }

    [SubscribeLocalEvent]
    private void OnMobileRouterShutdown(Entity<MobileRouterComponent> ent, ref ComponentShutdown args)
    {
        CleanupMobileRouter(ent, "Station network router shut down.");
    }

    private void CleanupTopologyRouter(EntityUid routerUid, string reason)
    {
        if (_routerQuery.TryComp(routerUid, out var router))
        {
            CloseAllConnectionsOnRouter((routerUid, router), reason);
            CleanupRouterPeerLinks(routerUid, router);
        }

        UnregisterRouterFromChunks(routerUid);
        if (TryGetRegistry(out var reg))
        {
            reg!.UnindexedCrossGridRouters.Remove(routerUid);
            UnregisterStaticRouterFromGrid(reg, routerUid);
            UnregisterCrossGridRouterFromMap(reg, routerUid);
            UnregisterRouterSsid(reg, routerUid);
        }

        MarkRouterTopologyDirty(routerUid, validateActiveRoutes: true);
    }

    private void CleanupMobileRouter(Entity<MobileRouterComponent> ent, string reason)
    {
        if (_routerQuery.TryComp(ent.Owner, out var router))
            CloseAllConnectionsOnRouter((ent.Owner, router), reason);

        ent.Comp.UplinkStaticRouter = null;
        RemCompDeferred<ActiveMobileRouterComponent>(ent.Owner);

        if (TryGetRegistry(out var reg))
            UnregisterRouterSsid(reg!, ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnRouterNewLink(Entity<NetworkRouterComponent> ent, ref NewLinkEvent args)
    {
        if (_routerQuery.HasComp(args.Source) && _routerQuery.HasComp(args.Sink))
        {
            MarkRouterTopologyDirty(args.Source);
            MarkRouterTopologyDirty(args.Sink);
        }
    }

    [SubscribeLocalEvent]
    private void OnRouterSourcePortDisconnected(Entity<NetworkRouterComponent> ent, ref SourcePortDisconnectedEvent args)
    {
        MarkRouterTopologyDirty(ent.Owner, validateActiveRoutes: true);
    }

    [SubscribeLocalEvent]
    private void OnRouterSinkPortDisconnected(Entity<NetworkRouterComponent> ent, ref SinkPortDisconnectedEvent args)
    {
        MarkRouterTopologyDirty(ent.Owner, validateActiveRoutes: true);
    }

    [SubscribeLocalEvent]
    private void OnEndpointCompStartup(Entity<OxydComputerComponent> ent, ref ComponentStartup args)
    {
        RefreshEndpointChunkIndex(ent.Owner);
        if (ent.Comp.HostMachine is { Valid: true } hm && Exists(hm))
            RefreshEndpointChunkIndex(hm);
    }

    [SubscribeLocalEvent]
    private void OnEndpointCompHardwareChanged(Entity<OxydComputerComponent> ent, ref ComputerHardwareChangedEvent args)
    {
        if (ent.Comp.HostMachine is { Valid: true } routerHost &&
            _routerQuery.TryComp(routerHost, out var hostRouter))
        {
            if (_mobileRouterQuery.TryComp(routerHost, out var mobileRouter))
            {
                if (!IsRouterOperational((routerHost, mobileRouter, hostRouter)))
                {
                    CloseAllConnectionsOnRouter((routerHost, hostRouter), "Station network router lost network interface or power.");
                    mobileRouter.UplinkStaticRouter = null;
                }
                else
                {
                    RefreshMobileRouterUplink((routerHost, mobileRouter, hostRouter));
                }
            }
            else if (!IsRouterOperational(routerHost))
            {
                CloseAllConnectionsOnRouter((routerHost, hostRouter), "Station network router lost network interface or power.");
                MarkRouterTopologyDirty(routerHost, validateActiveRoutes: true);
            }
            else
            {
                MarkRouterTopologyDirty(routerHost);
            }
        }

        if (!HasActiveNetworkCard(ent.Owner) || ent.Comp.NetworkWireCut || ent.Comp.PowerWireCut ||
            (ent.Comp.RequirePowerToBoot && !ent.Comp.IsPowered))
        {
            MarkDeviceForRouterRemoval(ent.Owner, "Computer lost network card or power.");
            if (ent.Comp.HostMachine is { Valid: true } hm)
                MarkDeviceForRouterRemoval(hm, "Host computer lost network card or power.");
            return;
        }

        RefreshEndpointChunkIndex(ent.Owner);
        if (ent.Comp.HostMachine is { Valid: true } hostUid && Exists(hostUid))
            RefreshEndpointChunkIndex(hostUid);
    }

    [SubscribeLocalEvent]
    private void OnEndpointCompTerminating(Entity<OxydComputerComponent> ent, ref EntityTerminatingEvent args)
    {
        MarkDeviceForRouterRemoval(ent.Owner, "Computer terminated.", immediateClose: true);
        UnregisterEndpointFromChunk(ent.Owner);
        if (TryGetRegistry(out var reg))
            reg!.UnindexedDevices.Remove(ent.Owner);
        RemCompDeferred<ActiveMobileNetworkEndpointComponent>(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnHostStartup(Entity<EmbeddedComputerHostComponent> ent, ref ComponentStartup args)
    {
        RefreshEndpointChunkIndex(ent.Owner);
        if (ent.Comp.ComputerEntity is { Valid: true } cUid && Exists(cUid))
            RefreshEndpointChunkIndex(cUid);
    }

    [SubscribeLocalEvent]
    private void OnHostAnchorChanged(Entity<EmbeddedComputerHostComponent> ent, ref AnchorStateChangedEvent args)
    {
        if (!args.Anchored)
            MarkDeviceForRouterRemoval(ent.Owner, "Device unanchored.");
        RefreshEndpointChunkIndex(ent.Owner);

        if (ent.Comp.ComputerEntity is { } cUid && Exists(cUid))
        {
            if (!args.Anchored)
                MarkDeviceForRouterRemoval(cUid, "Host machine unanchored.");
            RefreshEndpointChunkIndex(cUid);
        }
    }

    [SubscribeLocalEvent]
    private void OnHostParentChanged(Entity<EmbeddedComputerHostComponent> ent, ref EntParentChangedMessage args)
    {
        RefreshEndpointChunkIndex(ent.Owner);
        if (ent.Comp.ComputerEntity is { } cUid && Exists(cUid))
            RefreshEndpointChunkIndex(cUid);
    }

    public void NotifyHostPowerChanged(EntityUid hostUid, EntityUid? compUid, bool powered)
    {
        if (_routerQuery.TryComp(hostUid, out var routerComp))
        {
            if (_mobileRouterQuery.TryComp(hostUid, out var mobileComp))
            {
                if (!powered)
                {
                    CloseAllConnectionsOnRouter((hostUid, routerComp), "Station network router lost power.");
                    mobileComp.UplinkStaticRouter = null;
                }
                else
                {
                    RefreshMobileRouterUplink((hostUid, mobileComp, routerComp));
                }
            }
            else
            {
                if (!powered)
                    CloseAllConnectionsOnRouter((hostUid, routerComp), "Station network router lost power.");
                else
                    RefreshRouterChunkIndex(hostUid);

                MarkRouterTopologyDirty(hostUid, validateActiveRoutes: !powered);
            }
        }

        if (!powered)
        {
            MarkDeviceForRouterRemoval(hostUid, "Device lost power.");
            if (compUid is { Valid: true } cUid && Exists(cUid))
                MarkDeviceForRouterRemoval(cUid, "Host device lost power.");
        }
        else
        {
            RefreshEndpointChunkIndex(hostUid);
            if (compUid is { Valid: true } cUid && Exists(cUid))
                RefreshEndpointChunkIndex(cUid);
        }
    }

    [SubscribeLocalEvent]
    private void OnHostTerminating(Entity<EmbeddedComputerHostComponent> ent, ref EntityTerminatingEvent args)
    {
        MarkDeviceForRouterRemoval(ent.Owner, "Device terminated.", immediateClose: true);
        UnregisterEndpointFromChunk(ent.Owner);
        if (TryGetRegistry(out var reg))
            reg!.UnindexedDevices.Remove(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnCameraEndpointStartup(Entity<SurveillanceCameraComponent> ent, ref ComponentStartup args)
    {
        EnsureDeviceGuid(ent.Owner);
        SyncDeviceGroupingTagsFromCamera(ent.Owner, ent.Comp);
        RefreshEndpointChunkIndex(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnCameraEndpointAnchorChanged(Entity<SurveillanceCameraComponent> ent, ref AnchorStateChangedEvent args)
    {
        if (!args.Anchored)
            MarkDeviceForRouterRemoval(ent.Owner, "Camera unanchored.");
        RefreshEndpointChunkIndex(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnCameraEndpointParentChanged(Entity<SurveillanceCameraComponent> ent, ref EntParentChangedMessage args)
    {
        RefreshEndpointChunkIndex(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnCameraEndpointTerminating(Entity<SurveillanceCameraComponent> ent, ref EntityTerminatingEvent args)
    {
        MarkDeviceForRouterRemoval(ent.Owner, "Camera destroyed or removed.", immediateClose: true);
        UnregisterEndpointFromChunk(ent.Owner);
        if (TryGetRegistry(out var reg))
            reg!.UnindexedDevices.Remove(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnNetDeviceStartup(Entity<OxydNetworkDeviceComponent> ent, ref ComponentStartup args)
    {
        EnsureDeviceGuid(ent.Owner);
        RefreshEndpointChunkIndex(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnNetDeviceAnchorChanged(Entity<OxydNetworkDeviceComponent> ent, ref AnchorStateChangedEvent args)
    {
        if (!args.Anchored)
            MarkDeviceForRouterRemoval(ent.Owner, "Network device unanchored.");
        RefreshEndpointChunkIndex(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnNetDevicePowerChanged(Entity<OxydNetworkDeviceComponent> ent, ref PowerChangedEvent args)
    {
        if (!args.Powered)
        {
            MarkDeviceForRouterRemoval(ent.Owner, "Network device lost power.");
        }
        else
        {
            RefreshEndpointChunkIndex(ent.Owner);
            if (FindNearestRouter(ent.Owner) is { } router)
                ReconcileServiceSubscribersOnDeviceAdded(router.Owner, ent.Owner);
        }
    }

    [SubscribeLocalEvent]
    private void OnNetDeviceTerminating(Entity<OxydNetworkDeviceComponent> ent, ref EntityTerminatingEvent args)
    {
        MarkDeviceForRouterRemoval(ent.Owner, "Network device removed.", immediateClose: true);
        UnregisterEndpointFromChunk(ent.Owner);
        if (TryGetRegistry(out var reg))
            reg!.UnindexedDevices.Remove(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnNetDeviceShutdown(Entity<OxydNetworkDeviceComponent> ent, ref ComponentShutdown args)
    {
        MarkDeviceForRouterRemoval(ent.Owner, "Network device component removed.", immediateClose: true);
        UnregisterEndpointFromChunk(ent.Owner);
        if (TryGetRegistry(out var reg))
            reg!.UnindexedDevices.Remove(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnComputerSinkPacket(ComputerSinkPacketReceivedEvent args)
    {
        HandleSinkComputerPacket(args.ReceiverUid, args.Packet);
    }

    private void HandleSinkComputerPacket(EntityUid receiverUid, ComputerPacket pkt)
    {
        if (!pkt.PacketType.Equals("vfs_packet_write", StringComparison.OrdinalIgnoreCase))
            return;

        var filePath = pkt.GetString("file_path");
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        var destCompUid = UnwrapComputerEntity(receiverUid);
        var entries = new Dictionary<string, string>();
        var entryCount = pkt.GetInt("entry_count");
        for (var i = 0; i < entryCount; i++)
        {
            var key = pkt.GetString($"ek_{i}");
            if (string.IsNullOrEmpty(key))
                continue;
            entries[key] = pkt.GetString($"ev_{i}") ?? string.Empty;
        }

        var parameters = new Dictionary<string, string>();
        var paramCount = pkt.GetInt("param_count");
        for (var i = 0; i < paramCount; i++)
        {
            var key = pkt.GetString($"pk_{i}");
            if (string.IsNullOrEmpty(key))
                continue;
            parameters[key] = pkt.GetString($"pv_{i}") ?? string.Empty;
        }

        var synthPkt = new NetworkDataPacket
        {
            PacketId = pkt.GetString("packet_id") ?? "SINKPKT",
            Protocol = pkt.GetString("protocol") ?? "SINK_WRITE",
            FilePath = filePath,
            EditableEntries = entries,
            Parameters = parameters
        };

        if (ApplyModifiedPacketToComputerVfs(destCompUid, synthPkt, pkt.InternalMarkTampered || pkt.GetBool("tampered"), out _))
            RefreshPacketSniffersForComputer(destCompUid);
    }

#if DEBUG
    private void OnBeforeEntityFlush()
    {
        _flushingEntities = true;
    }

    private void OnAfterEntityFlush()
    {
        _flushingEntities = false;
    }
#endif

    [SubscribeLocalEvent]
    private void OnRouterPacketRecorded(Entity<NetworkRouterComponent> ent, ref RouterPacketRecordedEvent args)
    {
        RefreshPacketSniffersForComputer(UnwrapComputerEntity(ent.Owner));
    }

    [SubscribeLocalEvent]
    private void OnComputerPacketStored(Entity<OxydComputerComponent> ent, ref DevicePacketStoredEvent args)
    {
        RefreshPacketSniffersForComputer(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnPendingChunkIndexMapInit(Entity<PendingNetworkChunkIndexComponent> ent, ref MapInitEvent args)
    {
        TryProcessPendingChunkIndex(ent);
    }

    [SubscribeLocalEvent]
    private void OnRouterMapInit(Entity<NetworkRouterComponent> ent, ref MapInitEvent args)
    {
        EnsureDeviceGuid(ent.Owner);
        RegisterRouterSsid(ent.Owner, ent.Comp.NetworkId);
        if (_pendingChunkIndexQuery.TryComp(ent.Owner, out var pending))
            TryProcessPendingChunkIndex((ent.Owner, pending));
        if (!_mobileRouterQuery.HasComp(ent.Owner))
            MarkRouterTopologyDirty(ent.Owner);
        RefreshDnsDirectory(ent);
    }

    [SubscribeLocalEvent]
    private void OnRouterPowerChanged(Entity<NetworkRouterComponent> ent, ref PowerChangedEvent args)
    {
#if DEBUG
        if (_flushingEntities)
            return;
#endif
        if (TerminatingOrDeleted(ent.Owner))
            return;

        if (!args.Powered)
            CloseAllConnectionsOnRouter(ent, "Station network router lost power.");

        if (_mobileRouterQuery.TryComp(ent.Owner, out var mobileComp))
        {
            if (!args.Powered)
                mobileComp.UplinkStaticRouter = null;
            else
                RefreshMobileRouterUplink((ent.Owner, mobileComp, ent.Comp));
        }
        else
        {
            MarkRouterTopologyDirty(ent.Owner, validateActiveRoutes: !args.Powered);
        }

        RefreshAllRouterProgramUis(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnServiceSubscriptionsShutdown(Entity<NetworkServiceSubscriptionsComponent> ent, ref ComponentShutdown args)
    {
        if (!TryGetRegistry(out var reg) || reg == null)
            return;

        foreach (var set in reg.ServiceSubscribersByType.Values)
            set.Remove(ent.Owner);
    }

    /// <summary>
    /// Returns a clear network/server banner label when a device is connected to an operational router.
    /// </summary>
    public string? GetConnectedNetworkLabel(EntityUid origin)
    {
        var compUid = UnwrapComputerEntity(origin);
        if (!HasActiveNetworkCard(compUid))
            return null;

        var router = FindNearestRouter(compUid);
        if (router == null)
            return null;

        var guid = EnsureDeviceGuid(compUid);
        if (router.Value.Comp.BlacklistedGuids.Contains(guid))
            return null;

        return string.IsNullOrEmpty(router.Value.Comp.NetworkId)
            ? "(Default Open)"
            : router.Value.Comp.NetworkId;
    }
}
