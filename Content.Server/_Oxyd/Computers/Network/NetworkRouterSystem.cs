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
using Content.Shared.Access;
using Content.Shared.Access.Components;
using Content.Shared.Access.Systems;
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
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Map.Events;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Computers.Network;

[ByRefEvent]
public readonly record struct NetworkResearchServiceChangedEvent(EntityUid? ServerUid, bool Added);

public sealed partial class NetworkRouterSystem : EntitySystem
{
    [Dependency] private SharedDeviceGuidSystem _guid = default!;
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

    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;
    [Dependency] private EntityQuery<ComputerStatsComponent> _statsQuery = default!;
    [Dependency] private EntityQuery<ComputerNetworkCardComponent> _nicQuery = default!;
    [Dependency] private EntityQuery<OxydNetworkDeviceComponent> _netDeviceQuery = default!;
    [Dependency] private EntityQuery<ActiveNetworkConnectionsComponent> _activeConnQuery = default!;
    [Dependency] private EntityQuery<RouterDeviceCacheComponent> _routerCacheQuery = default!;
    [Dependency] private EntityQuery<EmbeddedComputerHostComponent> _hostQuery = default!;
    [Dependency] private EntityQuery<ProgramComponent> _programQuery = default!;
    [Dependency] private EntityQuery<NetworkRouterComponent> _routerQuery = default!;
    [Dependency] private EntityQuery<NetworkChunkComponent> _netChunkQuery = default!;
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

    private EntityUid _registryUid;
    private float _mobilePollAccum;
    private FrozenSet<Type> _indexedCompTypes = FrozenSet<Type>.Empty;

#if DEBUG
    private bool _flushingEntities;
#endif

    public override void Initialize()
    {
        base.Initialize();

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
                    MarkDeviceForRouterRemovalOn(prevR, compUid, "Mobile endpoint lost network card or re-anchored.");

                RemCompDeferred<ActiveMobileNetworkEndpointComponent>(compUid);
                RefreshEndpointChunkIndex(compUid);
                continue;
            }

            var router = FindNearestRouter(compUid);
            var newRouterUid = router?.Owner;
            if (mobile.LastRouter != newRouterUid)
            {
                if (mobile.LastRouter is { Valid: true } oldRouter)
                    MarkDeviceForRouterRemovalOn(oldRouter, compUid, "Mobile endpoint moved out of router range.");

                mobile.LastRouter = newRouterUid;
                if (newRouterUid is { Valid: true } nr)
                    AddDeviceToRouterCache(nr, compUid);
            }
        }

        var mobileRouterQuery = EntityQueryEnumerator<ActiveMobileRouterComponent, NetworkRouterComponent>();
        while (mobileRouterQuery.MoveNext(out var mrUid, out var mrActive, out var mrComp))
        {
            if (curTime < mrActive.NextUpdate)
                continue;

            mrActive.NextUpdate = curTime + TimeSpan.FromSeconds(MobileEndpointPollInterval);
            if (!mrComp.IsMobileRouter)
            {
                mrComp.UplinkStaticRouter = null;
                RemCompDeferred<ActiveMobileRouterComponent>(mrUid);
                continue;
            }

            RefreshMobileRouterUplink((mrUid, mrComp));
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
        if (Exists(_registryUid) && !TerminatingOrDeleted(_registryUid) &&
            TryComp<NetworkRouterRegistrySingletonComponent>(_registryUid, out var existing))
        {
            registry = existing;
            return true;
        }

        var query = EntityQueryEnumerator<NetworkRouterRegistrySingletonComponent>();
        while (query.MoveNext(out var uid, out var comp))
        {
            if (TerminatingOrDeleted(uid))
                continue;
            _registryUid = uid;
            registry = comp;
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

        _registryUid = Spawn(null, MapCoordinates.Nullspace);
        return AddComp<NetworkRouterRegistrySingletonComponent>(_registryUid);
    }

    [SubscribeLocalEvent]
    private void OnRoundRestartCleanup(RoundRestartCleanupEvent ev)
    {
        _registryUid = EntityUid.Invalid;
    }

    [SubscribeLocalEvent]
    private void OnPostGridSplit(ref PostGridSplitEvent ev)
    {
        var routerQuery = EntityQueryEnumerator<NetworkRouterComponent, TransformComponent>();
        while (routerQuery.MoveNext(out var rUid, out _, out var rXform))
        {
            if (rXform.GridUid == ev.OldGrid || rXform.GridUid == ev.Grid)
                RefreshRouterChunkIndex(rUid);
        }

        var epQuery = EntityQueryEnumerator<RegisteredEndpointChunkComponent>();
        var toRefresh = new List<EntityUid>();
        while (epQuery.MoveNext(out var epUid, out var reg))
        {
            if (reg.GridUid == ev.OldGrid || reg.GridUid == ev.Grid)
                toRefresh.Add(epUid);
        }

        foreach (var epUid in toRefresh)
            RefreshEndpointChunkIndex(epUid);

        MarkRouterNetworkTopologyDirty(validateActiveRoutes: true);
    }

    [SubscribeLocalEvent]
    private void OnRouterStartup(Entity<NetworkRouterComponent> ent, ref ComponentStartup args)
    {
        if (ent.Comp.IsMobileRouter)
        {
            EnsureComp<ActiveMobileRouterComponent>(ent.Owner);
            RefreshMobileRouterUplink(ent);
            return;
        }

        RefreshRouterChunkIndex(ent.Owner);
        MarkRouterNetworkTopologyDirty();
    }

    [SubscribeLocalEvent]
    private void OnRouterAnchorChanged(Entity<NetworkRouterComponent> ent, ref AnchorStateChangedEvent args)
    {
        if (ent.Comp.IsMobileRouter)
        {
            RefreshMobileRouterUplink(ent);
            return;
        }

        if (!args.Anchored)
            CloseAllConnectionsOnRouter(ent, "Station network router unanchored.");

        RefreshRouterChunkIndex(ent.Owner);
        MarkRouterNetworkTopologyDirty(validateActiveRoutes: true);
    }

    [SubscribeLocalEvent]
    private void OnRouterParentChanged(Entity<NetworkRouterComponent> ent, ref EntParentChangedMessage args)
    {
        if (ent.Comp.IsMobileRouter)
        {
            RefreshMobileRouterUplink(ent);
            return;
        }

        RefreshRouterChunkIndex(ent.Owner);
        MarkRouterNetworkTopologyDirty(validateActiveRoutes: true);
    }

    [SubscribeLocalEvent]
    private void OnRouterMoved(Entity<NetworkRouterComponent> ent, ref MoveEvent args)
    {
        if (ent.Comp.IsMobileRouter)
            return;

        if (!ent.Comp.AllowCrossGridAndSpace && _xformQuery.TryComp(ent.Owner, out var rXform) && rXform.Anchored)
            return;

        if (args.NewPosition.EntityId != args.OldPosition.EntityId ||
            (args.NewPosition.Position - args.OldPosition.Position).LengthSquared() > 0.01f)
        {
            MarkRouterNetworkTopologyDirty(validateActiveRoutes: true);
        }
    }

    [SubscribeLocalEvent]
    private void OnRouterNewLink(Entity<NetworkRouterComponent> ent, ref NewLinkEvent args)
    {
        if (_routerQuery.HasComp(args.Source) && _routerQuery.HasComp(args.Sink))
            MarkRouterNetworkTopologyDirty();
    }

    [SubscribeLocalEvent]
    private void OnRouterSourcePortDisconnected(Entity<NetworkRouterComponent> ent, ref SourcePortDisconnectedEvent args)
    {
        MarkRouterNetworkTopologyDirty(validateActiveRoutes: true);
    }

    [SubscribeLocalEvent]
    private void OnRouterSinkPortDisconnected(Entity<NetworkRouterComponent> ent, ref SinkPortDisconnectedEvent args)
    {
        MarkRouterNetworkTopologyDirty(validateActiveRoutes: true);
    }

    [SubscribeLocalEvent]
    private void OnRouterTerminating(Entity<NetworkRouterComponent> ent, ref EntityTerminatingEvent args)
    {
        CloseAllConnectionsOnRouter(ent, "Station network router terminated.");
        if (ent.Comp.IsMobileRouter)
        {
            ent.Comp.UplinkStaticRouter = null;
            RemCompDeferred<ActiveMobileRouterComponent>(ent.Owner);
            return;
        }

        UnregisterRouterFromChunks(ent.Owner);
        CleanupRouterPeerLinks(ent.Owner, ent.Comp);
        if (TryGetRegistry(out var reg))
        {
            reg!.UnindexedRouters.Remove(ent.Owner);
            UnregisterAnchoredRouterFromMap(reg, ent.Owner);
        }
        MarkRouterNetworkTopologyDirty(validateActiveRoutes: true);
    }

    [SubscribeLocalEvent]
    private void OnRouterShutdown(Entity<NetworkRouterComponent> ent, ref ComponentShutdown args)
    {
        CloseAllConnectionsOnRouter(ent, "Station network router shut down.");
        if (ent.Comp.IsMobileRouter)
        {
            ent.Comp.UplinkStaticRouter = null;
            RemCompDeferred<ActiveMobileRouterComponent>(ent.Owner);
            return;
        }

        UnregisterRouterFromChunks(ent.Owner);
        CleanupRouterPeerLinks(ent.Owner, ent.Comp);
        if (TryGetRegistry(out var reg))
        {
            reg!.UnindexedRouters.Remove(ent.Owner);
            UnregisterAnchoredRouterFromMap(reg, ent.Owner);
        }
        MarkRouterNetworkTopologyDirty(validateActiveRoutes: true);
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
            if (!IsRouterOperational(routerHost))
            {
                CloseAllConnectionsOnRouter((routerHost, hostRouter), "Station network router lost network interface or power.");
                MarkRouterNetworkTopologyDirty(validateActiveRoutes: true);
            }
            else
            {
                MarkRouterNetworkTopologyDirty();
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
            if (routerComp.IsMobileRouter)
            {
                if (!powered)
                {
                    CloseAllConnectionsOnRouter((hostUid, routerComp), "Station network router lost power.");
                    routerComp.UplinkStaticRouter = null;
                }
                else
                {
                    RefreshMobileRouterUplink((hostUid, routerComp));
                }
            }
            else
            {
                if (!powered)
                    CloseAllConnectionsOnRouter((hostUid, routerComp), "Station network router lost power.");
                else
                    RefreshRouterChunkIndex(hostUid);

                MarkRouterNetworkTopologyDirty(validateActiveRoutes: !powered);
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
            MarkDeviceForRouterRemoval(ent.Owner, "Network device lost power.");
        else
            RefreshEndpointChunkIndex(ent.Owner);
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
            RefreshAllPacketSniffers(FindNearestRouter(destCompUid)?.Owner);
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
        RefreshAllPacketSniffers(ent.Owner);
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
        if (_pendingChunkIndexQuery.TryComp(ent.Owner, out var pending))
            TryProcessPendingChunkIndex((ent.Owner, pending));
        MarkRouterNetworkTopologyDirty();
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

        MarkRouterNetworkTopologyDirty(validateActiveRoutes: !args.Powered);
        RefreshAllRouterProgramUis(ent.Owner);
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
