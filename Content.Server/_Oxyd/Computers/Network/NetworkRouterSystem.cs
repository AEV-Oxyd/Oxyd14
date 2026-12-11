using System.Collections.Frozen;
using System.Linq;
using System.Numerics;
using Content.Server._Oxyd.Computers.Cameras;
using Content.Server._Oxyd.Computers.Programs;
using Content.Server._Oxyd.Computers.ScreenSharing;
using Content.Server._Oxyd.Computers.Servers;
using Content.Server._Oxyd.Framework;
using Content.Server.Atmos.Monitor.Components;
using Content.Server.Power.Components;
using Content.Shared.Cloning;
using Content.Server.Power.EntitySystems;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Cameras;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Hardware;
using Content.Shared._Oxyd.Computers.Network;
using Content.Shared._Oxyd.Computers.Packets;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared._Oxyd.Computers.Servers;
using Content.Shared.Access;
using Content.Shared.Access.Components;
using Content.Shared.Access.Systems;
using Content.Shared.DeviceLinking;
using Content.Shared.DeviceLinking.Components;
using Content.Shared.DeviceLinking.Events;
using Content.Shared.DeviceLinking.Systems;
using Content.Shared.DeviceNetwork.Components;
using Content.Shared.GameTicking;
using Content.Shared.Lathe;
using Content.Shared.Lock;
using Content.Shared.Medical.Cryogenics;
using Content.Shared.Power;
using Content.Shared.Research.Components;
using Content.Shared.StationRecords;
using Content.Shared.SurveillanceCamera.Components;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Map.Enumerators;
using Robust.Shared.Map.Events;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Computers.Network;

/// <summary>
/// Marker component identifying entities spawned solely as the #if DEBUG global network fallback.
/// </summary>
[RegisterComponent]
public sealed partial class DebugFallbackNetworkEntityComponent : Component
{
    [DataField]
    public bool IsServer;
}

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
    [Dependency] private SharedContainerSystem _container = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private IComponentFactory _compFactory = default!;
    [Dependency] private ComponentLifecycleDispatchSystem _compLifecycle = default!;
    [Dependency] private ComputerRateLimitSystem _rateLimit = default!;
#if DEBUG
    [Dependency] private PowerReceiverSystem _power = default!;
    [Dependency] private MetaDataSystem _meta = default!;
#endif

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
    [Dependency] private EntityQuery<DebugFallbackNetworkEntityComponent> _debugFallbackQuery = default!;
    [Dependency] private EntityQuery<DeviceLinkSourceComponent> _sourceQuery = default!;
    [Dependency] private EntityQuery<DeviceLinkSinkComponent> _sinkQuery = default!;
    [Dependency] private EntityQuery<ActiveMobileNetworkEndpointComponent> _mobileEndpointQuery = default!;
    [Dependency] private EntityQuery<ActiveRouterTransitConnectionsComponent> _transitConnQuery = default!;

    private static readonly ProtoId<SourcePortPrototype> PortComputerCommandSender = "ComputerCommandSender";
    private static readonly ProtoId<AccessLevelPrototype> SystemAdminAccess = "SystemAdmin";

#if DEBUG
    private static readonly EntProtoId DebugRouterPrototype = "StationNetworkRouter";

    public const string DebugServerDisplayName = "DEV DEBUG SERVER";
#endif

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
    private EntityUid _debugRouter;
    private bool _ensuringDebugRouter;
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
            subs.Event<RouterActionMessage>(OnRouterUiMessage);
        });

        Subs.BuiEvents<PacketSnifferProgramComponent>(ProgramUiKey.Key, subs =>
        {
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
#if DEBUG
        _debugRouter = EntityUid.Invalid;
        _ensuringDebugRouter = false;
#endif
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
            RefreshAllPacketSniffers();
    }

#if DEBUG
    private void OnBeforeEntityFlush()
    {
        _flushingEntities = true;
        _debugRouter = EntityUid.Invalid;
        _ensuringDebugRouter = false;
    }

    private void OnAfterEntityFlush()
    {
        _flushingEntities = false;
    }
#endif

    [SubscribeLocalEvent]
    private void OnRouterPacketRecorded(Entity<NetworkRouterComponent> ent, ref RouterPacketRecordedEvent args)
    {
        RefreshAllPacketSniffers();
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
        RefreshAllRouterProgramUis();
    }

#if DEBUG
    /// <summary>
    /// Returns true if any non-debug DataServer entity exists and has an operational network interface.
    /// </summary>
    public bool HasOperationalRealCentralServer()
    {
        var query = EntityQueryEnumerator<DataServerComponent>();
        while (query.MoveNext(out var sUid, out _))
        {
            if (_debugFallbackQuery.HasComp(sUid) || TerminatingOrDeleted(sUid))
                continue;

            var sComp = UnwrapComputerEntity(sUid);
            if (IsRouterOperational(sUid) && HasActiveNetworkCard(sComp))
                return true;
        }

        return false;
    }

    private bool TryEnsureDebugGlobalRouter(out Entity<NetworkRouterComponent> router)
    {
        router = default;
        if (_ensuringDebugRouter || _flushingEntities)
            return false;

        _ensuringDebugRouter = true;
        try
        {
            if (!Exists(_debugRouter) || TerminatingOrDeleted(_debugRouter))
            {
                _debugRouter = Spawn(DebugRouterPrototype, MapCoordinates.Nullspace);
                _meta.SetEntityName(_debugRouter, DebugServerDisplayName);
                _power.SetNeedsPower(_debugRouter, false);
                var marker = EnsureComp<DebugFallbackNetworkEntityComponent>(_debugRouter);
                marker.IsServer = false;
            }

            var compSys = EntityManager.System<OxydComputerSystem>();
            if (TryComp<EmbeddedComputerHostComponent>(_debugRouter, out var host) &&
                compSys.EnsureComputerBoundToHost((_debugRouter, host), out var routerCompUid) &&
                _computerQuery.TryComp(routerCompUid, out var comp))
            {
                _meta.SetEntityName(routerCompUid, DebugServerDisplayName);
                var compMarker = EnsureComp<DebugFallbackNetworkEntityComponent>(routerCompUid);
                compMarker.IsServer = false;
                comp.IsPowered = true;
                Dirty(routerCompUid, comp);
                compSys.RecalculateHardwareStats(routerCompUid, comp);
                if (!comp.IsBooted)
                    compSys.RefreshComputerBootState(routerCompUid, comp);
            }

            EntityManager.System<DataServerSystem>().EnsureDebugRepositoryServer();

            if (!_routerQuery.TryComp(_debugRouter, out var rComp))
                return false;

            router = (_debugRouter, rComp);
            RefreshDnsDirectory(router);
            return true;
        }
        finally
        {
            _ensuringDebugRouter = false;
        }
    }
#endif

#if DEBUG
    private void EnsureDebugServerIfNeeded(EntityUid context)
    {
        if (_flushingEntities ||
            _ensuringDebugRouter ||
            LifeStage(context) != EntityLifeStage.MapInitialized ||
            TerminatingOrDeleted(context) ||
            HasOperationalRealCentralServer())
        {
            return;
        }

        _ensuringDebugRouter = true;
        try
        {
            EntityManager.System<DataServerSystem>().EnsureDebugRepositoryServer();
        }
        finally
        {
            _ensuringDebugRouter = false;
        }
    }
#endif

    public bool IsUsingDebugFallbackRouter(Entity<NetworkRouterComponent> router)
    {
#if DEBUG
        return router.Owner == _debugRouter || _debugFallbackQuery.HasComp(router.Owner);
#else
        return false;
#endif
    }

    /// <summary>
    /// Returns a clear network/server banner label when a device is connected to an operational
    /// router, or the #if DEBUG global fallback label when no central server is present.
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

#if DEBUG
        if (IsUsingDebugFallbackRouter(router.Value) || !HasOperationalRealCentralServer())
            return DebugServerDisplayName;
#endif
        return string.IsNullOrEmpty(router.Value.Comp.NetworkId)
            ? "(Default Open)"
            : router.Value.Comp.NetworkId;
    }

    [SubscribeLocalEvent]
    private void OnRouterProgramStartup(Entity<RouterProgramComponent> ent, ref ProgramStartupEvent args)
    {
        UpdateRouterProgramUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnRouterProgramActivated(Entity<RouterProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdateRouterProgramUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnSnifferStartup(Entity<PacketSnifferProgramComponent> ent, ref ProgramStartupEvent args)
    {
        UpdatePacketSnifferUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnSnifferActivated(Entity<PacketSnifferProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdatePacketSnifferUi(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnNetNavigatorStartup(Entity<NetNavigatorProgramComponent> ent, ref ProgramStartupEvent args)
    {
        RunNetNavigatorProbe(ent.Owner, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnNetNavigatorActivated(Entity<NetNavigatorProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        RunNetNavigatorProbe(ent.Owner, ent.Comp);
    }

    private void OnNetNavigatorUiMessage(Entity<NetNavigatorProgramComponent> ent, ref NetNavigatorActionMessage msg)
    {
        if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyScan))
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, msg.Actor, out var blockReason))
        {
            ent.Comp.StatusMessage = blockReason;
            _computer.SendProgramActionToast(ent.Owner, blockReason, msg.Actor);
            UpdateNetNavigatorUi(ent.Owner);
            return;
        }

        var compUid = ResolveComputerFromProgram(ent.Owner);
        switch (msg.Action)
        {
            case NetNavigatorAction.Probe:
                RunNetNavigatorProbe(ent.Owner, ent.Comp);
                _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor);
                return;

            case NetNavigatorAction.ToggleLocalDiscoverable:
                if (_computerQuery.TryComp(compUid, out var cComp))
                {
                    cComp.NetworkDiscoverable = !cComp.NetworkDiscoverable;
                    Dirty(compUid, cComp);
                    var toggleMsg = cComp.NetworkDiscoverable
                        ? "Local device discoverability enabled (visible to network probes)."
                        : "Local device discoverability disabled (hidden from network probes).";
                    ent.Comp.StatusMessage = toggleMsg;
                    _computer.SendProgramActionToast(ent.Owner, toggleMsg, msg.Actor);
                }
                RunNetNavigatorProbe(ent.Owner, ent.Comp);
                return;
        }
    }

    private void RunNetNavigatorProbe(EntityUid progUid, NetNavigatorProgramComponent comp)
    {
        var compUid = ResolveComputerFromProgram(progUid);
        var devices = QueryDiscoverableDevices(compUid, out var routerGuid, out var error);
        comp.LastDevices = devices;
        comp.LastProbeTime = _timing.CurTime;
        comp.StatusMessage = string.IsNullOrEmpty(error)
            ? $"Probed {devices.Count} discoverable device(s) on router [{routerGuid}]."
            : error;
        UpdateNetNavigatorUi(progUid);
    }

    public void UpdateNetNavigatorUi(EntityUid progUid)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        if (!TryComp<NetNavigatorProgramComponent>(progUid, out var navComp))
            return;

        var compUid = ResolveComputerFromProgram(progUid);
        var hasNic = HasActiveNetworkCard(compUid);
        var isOnline = hasNic && IsNetworkConnected(compUid);
        var router = isOnline ? FindNearestRouter(compUid) : null;
        var localGuid = EnsureDeviceGuid(compUid);
        var localDiscoverable = _computerQuery.TryComp(compUid, out var cComp) && cComp.NetworkDiscoverable;

        if (!isOnline)
        {
            navComp.LastDevices = new List<DiscoverableNetworkDeviceDto>();
            navComp.StatusMessage = !hasNic
                ? "Network offline — no active network card installed."
                : "Network offline — no operational station router reachable.";
        }

        var state = new NetNavigatorUiState(
            router != null ? EnsureDeviceGuid(router.Value.Owner) : "OFFLINE",
            localGuid,
            hasNic,
            isOnline,
            localDiscoverable,
            new List<DiscoverableNetworkDeviceDto>(navComp.LastDevices),
            navComp.StatusMessage,
            navComp.LastProbeTime);

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
            _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }

    /// <summary>
    /// Queries all reachable devices on the origin computer's active station router that advertise
    /// themselves as discoverable (<see cref="OxydComputerComponent.NetworkDiscoverable"/> or operational Wi-Fi cameras).
    /// Used by both the terminal <c>netprobe</c>/<c>netquery</c> command and the NetNavigator app.
    /// </summary>
    public List<DiscoverableNetworkDeviceDto> QueryDiscoverableDevices(
        EntityUid originCompUid,
        out string routerGuid,
        out string error,
        string? filter = null)
    {
        routerGuid = "OFFLINE";
        error = string.Empty;
        var results = new List<DiscoverableNetworkDeviceDto>();

        var compUid = UnwrapComputerEntity(originCompUid);
        if (!HasActiveNetworkCard(compUid))
        {
            error = "No active network card installed (or network wire severed).";
            return results;
        }

        var router = FindNearestRouter(compUid);
        if (router == null)
        {
            error = "No operational station network router reachable.";
            return results;
        }

        var localGuid = EnsureDeviceGuid(compUid);
        routerGuid = EnsureDeviceGuid(router.Value.Owner);
        if (router.Value.Comp.BlacklistedGuids.Contains(localGuid))
        {
            error = "This device GUID is blacklisted on the station network router.";
            return results;
        }

        RefreshDnsDirectory(router.Value);
        RefreshRouterDevices(router.Value);

        // Build reverse DNS lookup so extra info can display registered DNS aliases cleanly.
        var dnsByGuid = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (alias, targetGuid) in router.Value.Comp.DnsRecords)
        {
            if (!dnsByGuid.TryGetValue(targetGuid, out var list))
            {
                list = new List<string>();
                dnsByGuid[targetGuid] = list;
            }
            if (!list.Contains(alias, StringComparer.OrdinalIgnoreCase))
                list.Add(alias);
        }

        var seenGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cleanFilter = (filter ?? string.Empty).Trim();

        bool MatchesFilter(DiscoverableNetworkDeviceDto dto)
        {
            if (string.IsNullOrEmpty(cleanFilter))
                return true;

            return dto.Guid.Contains(cleanFilter, StringComparison.OrdinalIgnoreCase) ||
                   dto.Name.Contains(cleanFilter, StringComparison.OrdinalIgnoreCase) ||
                   dto.DeviceType.Contains(cleanFilter, StringComparison.OrdinalIgnoreCase) ||
                   dto.AuthSummary.Contains(cleanFilter, StringComparison.OrdinalIgnoreCase) ||
                   dto.ExtraInfo.Contains(cleanFilter, StringComparison.OrdinalIgnoreCase);
        }

        // 1) Reachable discoverable OxydComputer devices on the same router (via router device cache)
        foreach (var (targetCompUid, targetComp) in GetReachableDevicesWithComp<OxydComputerComponent>(compUid))
        {
            if (TerminatingOrDeleted(targetCompUid))
                continue;

            if (_debugFallbackQuery.TryComp(targetCompUid, out var dbgMarker) && !dbgMarker.IsServer)
                continue;

            if (!targetComp.NetworkDiscoverable)
                continue;

            if (!HasActiveNetworkCard(targetCompUid))
                continue;

            if (!targetComp.IsBooted || targetComp.PowerWireCut || targetComp.NetworkWireCut ||
                (targetComp.RequirePowerToBoot && !targetComp.IsPowered))
            {
                continue;
            }

            if (!CanConnect(router.Value, targetCompUid))
                continue;

            var targetGuid = EnsureDeviceGuid(targetCompUid);
            if (!seenGuids.Add(targetGuid))
                continue;

            var hostUid = targetComp.HostMachine is { Valid: true } hm && Exists(hm) ? hm : (EntityUid?) null;
            var displayName = hostUid != null ? MetaData(hostUid.Value).EntityName : MetaData(targetCompUid).EntityName;
            var deviceType = ClassifyComputerDeviceType(targetCompUid, targetComp, hostUid);
            ResolveDeviceAuthMetadata(targetCompUid, targetComp, hostUid, out var authRequired, out var authSummary);

            var sinkCount = _computer.GetMirroredPorts(targetCompUid).Count(p => !p.IsSource);
            var extras = new List<string>();
            if (targetCompUid == compUid)
                extras.Add("SELF");

            if (hostUid != null && TryComp<DataServerComponent>(hostUid.Value, out var srvComp) && srvComp.ServerProtocols.Count > 0)
                extras.Add($"Services: {string.Join(", ", srvComp.ServerProtocols)}");
            else if (TryComp<DataServerComponent>(targetCompUid, out var directSrv) && directSrv.ServerProtocols.Count > 0)
                extras.Add($"Services: {string.Join(", ", directSrv.ServerProtocols)}");

            if (dnsByGuid.TryGetValue(targetGuid, out var aliases))
            {
                var interestingAliases = aliases
                    .Where(a => !a.Equals(displayName, StringComparison.OrdinalIgnoreCase))
                    .Take(3)
                    .ToList();
                if (interestingAliases.Count > 0)
                    extras.Add($"DNS: {string.Join(", ", interestingAliases)}");
            }

            if (sinkCount > 0)
                extras.Add($"Ports: {sinkCount}");

            if (_computer.IsRemoteControlAllowed(targetCompUid, targetComp))
                extras.Add("SSH");

            var dto = new DiscoverableNetworkDeviceDto(
                targetGuid,
                displayName,
                deviceType,
                authRequired,
                authSummary,
                string.Join(" | ", extras),
                sinkCount,
                isLocal: targetCompUid == compUid);

            if (MatchesFilter(dto))
                results.Add(dto);
        }

        // 2) Reachable operational Surveillance Cameras connected to this router (via router device cache)
        foreach (var (camUid, camComp) in GetReachableDevicesWithComp<SurveillanceCameraComponent>(compUid))
        {
            if (TerminatingOrDeleted(camUid) || !_cameras.IsCameraOperational(camUid, camComp))
                continue;

            var camGuid = _guid.GetGuid(camUid);
            if (string.IsNullOrEmpty(camGuid) || !seenGuids.Add(camGuid))
                continue;

            var camName = _cameras.GetCameraDisplayName(camUid);
            var zone = _cameras.GetCameraZone(camUid);
            var hasMic = TryComp<SurveillanceCameraLogComponent>(camUid, out var logComp) && logComp.HasMicrophoneUpgrade;
            var camExtras = new List<string> { $"Zone: {zone}" };
            if (hasMic)
                camExtras.Add("Mic");

            var camDto = new DiscoverableNetworkDeviceDto(
                camGuid,
                camName,
                "Camera",
                authRequired: true,
                authSummary: "ID",
                extraInfo: string.Join(" | ", camExtras),
                sinkPortCount: 0,
                isLocal: false);

            if (MatchesFilter(camDto))
                results.Add(camDto);
        }

        // Log a lightweight NET/PROBE discovery frame on the router bus.
        var probePkt = new NetworkDataPacket
        {
            PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            SourceAddress = localGuid,
            TargetAddress = routerGuid,
            Protocol = "NET/PROBE",
            PayloadSummary = string.IsNullOrEmpty(cleanFilter)
                ? $"Discovery query -> {results.Count} device(s)"
                : $"Discovery query '{cleanFilter}' -> {results.Count} device(s)",
            ByteSize = 96,
            Timestamp = _timing.CurTime
        };
        _bandwidth.LogPacketToSpecificRouter(router.Value, probePkt);

        results.Sort((a, b) =>
        {
            var localCmp = b.IsLocal.CompareTo(a.IsLocal);
            if (localCmp != 0)
                return localCmp;

            var typeCmp = string.Compare(a.DeviceType, b.DeviceType, StringComparison.OrdinalIgnoreCase);
            if (typeCmp != 0)
                return typeCmp;

            var nameCmp = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return nameCmp != 0 ? nameCmp : string.Compare(a.Guid, b.Guid, StringComparison.OrdinalIgnoreCase);
        });

        return results;
    }

    public string ClassifyComputerDeviceType(EntityUid compUid, OxydComputerComponent comp, EntityUid? hostUid)
    {
        if (hostUid is { Valid: true } hm)
        {
            if (_routerQuery.HasComp(hm))
                return "Router";
            if (HasComp<DataServerComponent>(hm))
                return "Data Server";
            if (HasComp<ApcComponent>(hm))
                return "APC";
            if (HasComp<AirAlarmComponent>(hm))
                return "Air Alarm";
            if (HasComp<LatheComponent>(hm))
                return "Autolathe";
        }

        if (_routerQuery.HasComp(compUid))
            return "Router";
        if (HasComp<DataServerComponent>(compUid))
            return "Data Server";

        return comp.Template switch
        {
            ComputerTemplate.Pda => "PDA",
            ComputerTemplate.Desktop => "Workstation",
            _ => "Embedded"
        };
    }

    private void ResolveDeviceAuthMetadata(
        EntityUid compUid,
        OxydComputerComponent comp,
        EntityUid? hostUid,
        out bool authRequired,
        out string authSummary)
    {
        if (!_computer.IsRemoteControlAllowed(compUid, comp))
        {
            authRequired = true;
            authSummary = "DISABLED";
            return;
        }

        var isDataServer = TryComp<DataServerComponent>(compUid, out var srvComp) ||
                           (hostUid is { Valid: true } srvHost && TryComp(srvHost, out srvComp));
        if (isDataServer && srvComp != null && !srvComp.AllowRemoteAuth)
        {
            var hasRemoteCred = !string.IsNullOrEmpty(comp.SshPassword) ||
                                !string.IsNullOrEmpty(comp.LockPassword) ||
                                !string.IsNullOrEmpty(comp.LockKeySecret);
            authRequired = true;
            authSummary = hasRemoteCred ? "PASS + ADMIN" : "LOCAL ONLY";
            return;
        }

        var methods = new List<string>();
        var hasPassword = !string.IsNullOrEmpty(comp.LockPassword) || !string.IsNullOrEmpty(comp.SshPassword);
        var hasKey = !string.IsNullOrEmpty(comp.LockKeySecret);
        var hasHostIdLock = hostUid is { Valid: true } hm &&
                            (HasComp<LockComponent>(hm) || HasComp<AccessReaderComponent>(hm));
        var hasSoftIdLock = comp.RequiredAccessTags.Count > 0;

        if (hasPassword)
            methods.Add("AUTH");
        if (hasKey)
            methods.Add("KEY");
        if (hasHostIdLock || hasSoftIdLock)
            methods.Add("ID");
        else if (!hasPassword && !hasKey && comp.RemoteLocked)
            methods.Add("ID");

        if (methods.Count > 0)
        {
            authRequired = true;
            authSummary = string.Join(" / ", methods);
            return;
        }

        authRequired = false;
        authSummary = "OPEN";
    }

    private void OnRouterUiMessage(Entity<RouterProgramComponent> ent, ref RouterActionMessage msg)
    {
        if (TryExecuteRouterAdminAction(ent.Owner, msg.Actor, msg.Action, msg.TargetId, msg.Value, out var statusMessage))
        {
            ent.Comp.StatusMessage = statusMessage;
            UpdateRouterProgramUi(ent.Owner);
        }
        else if (!string.IsNullOrEmpty(statusMessage))
        {
            ent.Comp.StatusMessage = statusMessage;
            UpdateRouterProgramUi(ent.Owner);
        }
    }

    /// <summary>
    /// Shared router administration handler used by both the integrated Network Core OS base view
    /// and the standalone Router Admin program.
    /// </summary>
    public bool TryExecuteRouterAdminAction(
        EntityUid progUid,
        EntityUid actor,
        RouterUiAction action,
        string targetId,
        string value,
        out string statusMessage)
    {
        statusMessage = string.Empty;

        if (!_computer.CanExecuteProgramAction(progUid, actor, out var blockReason))
        {
            statusMessage = blockReason;
            _computer.SendProgramActionToast(progUid, blockReason, actor);
            return false;
        }

        var compUid = ResolveComputerFromProgram(progUid);
        var router = FindActiveRouter(compUid);
        if (router == null)
        {
            statusMessage = "ERROR: No active Network Router found.";
            _computer.SendProgramActionToast(progUid, statusMessage, actor);
            return false;
        }

        var rateKey = action == RouterUiAction.Refresh
            ? ComputerRateLimitSystem.KeyScan
            : ComputerRateLimitSystem.KeyGeneral;
        if (!_rateLimit.TryConsume(actor, rateKey))
            return false;

        var isRouterHost = _computerQuery.TryComp(compUid, out var comp) && comp.HostMachine == router.Value.Owner;
        if (action != RouterUiAction.Refresh && !isRouterHost)
        {
            statusMessage = "Access denied: Router administration must be performed directly on the Station Network Router.";
            _computer.SendProgramActionToast(progUid, statusMessage, actor);
            return false;
        }

        switch (action)
        {
            case RouterUiAction.Refresh:
                RefreshDnsDirectory(router.Value);
                RefreshRouterDevices(router.Value);
                statusMessage = "Router state synchronized.";
                break;

            case RouterUiAction.KillConnection:
                var killId = ComputerRateLimitSystem.Clamp((targetId ?? string.Empty).Trim(), 64);
                CloseConnectionById(router.Value, killId);
                statusMessage = $"Closed connection {killId}.";
                break;

            case RouterUiAction.BlacklistGuid:
                if (router.Value.Comp.BlacklistedGuids.Count >= MaxBlacklistEntries)
                {
                    statusMessage = $"Blacklist full (max {MaxBlacklistEntries} entries).";
                    break;
                }
                var blTarget = (targetId ?? string.Empty).Trim();
                if (blTarget.Length is > 0 and <= 48)
                {
                    BlacklistGuid(router.Value, blTarget);
                    statusMessage = $"Blacklisted GUID {blTarget}.";
                }
                break;

            case RouterUiAction.UnblacklistGuid:
                var unblTarget = ComputerRateLimitSystem.Clamp((targetId ?? string.Empty).Trim(), 48);
                UnblacklistGuid(router.Value, unblTarget);
                statusMessage = $"Removed GUID {unblTarget} from blacklist.";
                break;

            case RouterUiAction.SetDns:
                var dnsKey = (targetId ?? string.Empty).Trim();
                var dnsVal = (value ?? string.Empty).Trim().ToUpperInvariant();
                if (!string.IsNullOrWhiteSpace(dnsKey) && !string.IsNullOrWhiteSpace(dnsVal) &&
                    dnsKey.Length <= 48 && dnsVal.Length <= 48)
                {
                    if (!router.Value.Comp.DnsRecords.ContainsKey(dnsKey) && router.Value.Comp.DnsRecords.Count >= MaxDnsEntries)
                    {
                        statusMessage = $"DNS table full (max {MaxDnsEntries} entries).";
                        break;
                    }
                    if (HasDnsMappingConflictInNetwork(router.Value, dnsKey, dnsVal, out var conflictGuid))
                    {
                        statusMessage = $"DNS entry '{dnsKey}' is already mapped to [{conflictGuid}] on this network.";
                        break;
                    }
                    router.Value.Comp.RemovedDnsKeys.Remove(dnsKey.ToLowerInvariant());
                    SetDnsRecordCaseInsensitive(router.Value.Comp.DnsRecords, dnsKey, dnsVal);
                    if (TryFindDeviceByGuid(dnsVal, out var dnsTargetUid))
                    {
                        var netDev = EnsureComp<OxydNetworkDeviceComponent>(dnsTargetUid);
                        if (!netDev.GroupingTags.Any(t => t.Equals(dnsKey, StringComparison.OrdinalIgnoreCase)))
                        {
                            netDev.GroupingTags.Add(dnsKey);
                            Dirty(dnsTargetUid, netDev);
                            UpdateDeviceGroupingTags(dnsTargetUid);
                        }
                    }
                    Dirty(router.Value);
                    SyncSharedDnsAcrossNetwork(router.Value, GetRouterNetwork(router.Value.Owner));
                    RefreshAllRouterProgramUis();
                    statusMessage = $"DNS set: {dnsKey} -> {dnsVal}";
                }
                break;

            case RouterUiAction.RemoveDns:
                var rmDnsKey = ComputerRateLimitSystem.Clamp((targetId ?? string.Empty).Trim(), 48);
                string? matchedKey = null;
                string? removedTargetGuid = null;
                if (router.Value.Comp.DnsRecords.TryGetValue(rmDnsKey, out removedTargetGuid))
                {
                    matchedKey = rmDnsKey;
                }
                else
                {
                    foreach (var (existingKey, existingGuid) in router.Value.Comp.DnsRecords)
                    {
                        if (existingKey.Equals(rmDnsKey, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedKey = existingKey;
                            removedTargetGuid = existingGuid;
                            break;
                        }
                    }
                }

                if (matchedKey != null && router.Value.Comp.DnsRecords.Remove(matchedKey))
                {
                    router.Value.Comp.RemovedDnsKeys.Add(matchedKey.ToLowerInvariant());
                    if (!string.IsNullOrEmpty(removedTargetGuid) &&
                        TryFindDeviceByGuid(removedTargetGuid, out var rmTargetUid) &&
                        _netDeviceQuery.TryComp(rmTargetUid, out var rmNetDev))
                    {
                        if (rmNetDev.GroupingTags.RemoveAll(t => t.Equals(matchedKey, StringComparison.OrdinalIgnoreCase)) > 0)
                        {
                            Dirty(rmTargetUid, rmNetDev);
                            UpdateDeviceGroupingTags(rmTargetUid);
                        }
                    }
                    Dirty(router.Value);
                    SyncSharedDnsAcrossNetwork(router.Value, GetRouterNetwork(router.Value.Owner));
                    RefreshAllRouterProgramUis();
                    statusMessage = $"DNS entry '{matchedKey}' removed.";
                }
                else
                {
                    statusMessage = $"DNS entry '{rmDnsKey}' not found.";
                }
                break;

            case RouterUiAction.ClearPackets:
                router.Value.Comp.RecordedPackets.Clear();
                Dirty(router.Value);
                statusMessage = "Cleared router packet buffer.";
                break;

            case RouterUiAction.SetNetworkConfig:
                if (!TrySetNetworkConfig(router.Value, targetId ?? string.Empty, value ?? string.Empty, out statusMessage))
                {
                    _computer.SendProgramActionToast(progUid, statusMessage, actor, ComputerToastSeverity.Error);
                    RefreshAllRouterProgramUis();
                    return false;
                }
                break;

            case RouterUiAction.SetPeerPassword:
                var peerId = ComputerRateLimitSystem.Clamp((targetId ?? string.Empty).Trim(), 48);
                var peerPw = ComputerRateLimitSystem.Clamp((value ?? string.Empty).Trim(), 64);
                if (!string.IsNullOrWhiteSpace(peerId))
                {
                    router.Value.Comp.KnownNetworkPasswords[peerId] = peerPw;
                    Dirty(router.Value);
                    MarkRouterNetworkTopologyDirty(validateActiveRoutes: true);
                    statusMessage = $"Saved peer password for network '{peerId}'.";
                }
                break;

            case RouterUiAction.RemovePeerPassword:
                var rmPeerId = ComputerRateLimitSystem.Clamp((targetId ?? string.Empty).Trim(), 48);
                if (RemoveCaseInsensitiveKey(router.Value.Comp.KnownNetworkPasswords, rmPeerId, out var removedPeer))
                {
                    Dirty(router.Value);
                    MarkRouterNetworkTopologyDirty(validateActiveRoutes: true);
                    statusMessage = $"Removed peer password for '{removedPeer}'.";
                }
                else
                {
                    statusMessage = $"Peer network '{rmPeerId}' not found.";
                }
                break;
        }

        if (action != RouterUiAction.Refresh && !string.IsNullOrEmpty(statusMessage))
            _computer.SendProgramActionToast(progUid, statusMessage, actor);

        RefreshAllRouterProgramUis();
        return true;
    }

    private void OnSnifferUiMessage(Entity<PacketSnifferProgramComponent> ent, ref PacketSnifferActionMessage msg)
    {
        var snifferRateKey = msg.Action switch
        {
            PacketSnifferAction.EmitPacket or PacketSnifferAction.ModifyAndTransmitPacket => ComputerRateLimitSystem.KeyNetworkTransfer,
            PacketSnifferAction.SaveLogsToFile => ComputerRateLimitSystem.KeyEntityAction,
            _ => ComputerRateLimitSystem.KeyGeneral
        };
        if (!_rateLimit.TryConsume(msg.Actor, snifferRateKey))
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, msg.Actor, out var blockReason))
        {
            ent.Comp.StatusMessage = blockReason;
            UpdatePacketSnifferUi(ent.Owner);
            return;
        }

        var compUid = ResolveComputerFromProgram(ent.Owner);
        switch (msg.Action)
        {
            case PacketSnifferAction.Refresh:
                ent.Comp.StatusMessage = "Packet capture refreshed.";
                break;

            case PacketSnifferAction.ClearLogs:
                if (TryComp<NetworkBandwidthComponent>(compUid, out var localBw))
                {
                    localBw.StoredPackets.Clear();
                    Dirty(compUid, localBw);
                }
                if (_computerQuery.TryComp(compUid, out var cComp) &&
                    cComp.HostMachine is { } hm &&
                    _routerQuery.TryComp(hm, out var hostRouter))
                {
                    hostRouter.RecordedPackets.Clear();
                    Dirty(hm, hostRouter);
                }
                ent.Comp.StatusMessage = "Local packet capture buffer cleared.";
                break;

            case PacketSnifferAction.SaveLogsToFile:
                if (_fileSystem.TryFindFileSystem(compUid, out var driveUid, out var fs))
                {
                    var router = FindNearestRouter(compUid);
                    var packets = router?.Comp.RecordedPackets ?? new List<NetworkDataPacket>();
                    var lines = new List<string> { "=== PACKET CAPTURE DUMP ===" };
                    foreach (var p in packets)
                        lines.Add(GetPacketReadableSummary(p));

                    var dumpFile = new TextVirtualFile
                    {
                        Name = "capture",
                        Extension = "txt",
                        Directory = "/logs/",
                        TextContent = string.Join("\n", lines)
                    };
                    _fileSystem.TryWriteFile(driveUid.Value, dumpFile, fs);
                    ent.Comp.StatusMessage = "Capture saved to /logs/capture.txt.";
                }
                else
                {
                    ent.Comp.StatusMessage = "Cannot save capture: no hard drive installed.";
                }
                break;

            case PacketSnifferAction.EmitPacket:
                HandleEmitPacketToSink(ent.Owner, compUid, ent.Comp, msg);
                break;

            case PacketSnifferAction.ModifyAndTransmitPacket:
                HandleModifyAndTransmitPacket(ent.Owner, compUid, ent.Comp, msg);
                break;

            case PacketSnifferAction.SelectTargetDevice:
                HandleSnifferSelectTarget(compUid, ent.Comp, msg.TargetGuid);
                break;
        }

        UpdatePacketSnifferUi(ent.Owner);
    }

    private void HandleSnifferSelectTarget(EntityUid compUid, PacketSnifferProgramComponent snifferComp, string rawTarget)
    {
        var trimmed = ComputerRateLimitSystem.Clamp((rawTarget ?? string.Empty).Trim(), 64);
        var localGuid = EnsureDeviceGuid(compUid);

        if (string.IsNullOrEmpty(trimmed))
        {
            snifferComp.SelectedTargetGuid = string.Empty;
            snifferComp.SelectedTargetName = string.Empty;
            snifferComp.StatusMessage = "Target cleared — enter a target device GUID to inspect its ports.";
            return;
        }

        var isLocalAlias = trimmed.Equals("local", StringComparison.OrdinalIgnoreCase) ||
                           trimmed.Equals("self", StringComparison.OrdinalIgnoreCase) ||
                           trimmed.Equals(localGuid, StringComparison.OrdinalIgnoreCase);

        if (isLocalAlias)
        {
            var localName = _computerQuery.TryComp(compUid, out var localOxyd) &&
                            localOxyd.HostMachine is { Valid: true } hm && Exists(hm)
                ? MetaData(hm).EntityName
                : MetaData(compUid).EntityName;
            var portCount = _computer.GetMirroredPorts(compUid).Count(p => !p.IsSource);
            snifferComp.SelectedTargetGuid = localGuid;
            snifferComp.SelectedTargetName = localName;
            snifferComp.StatusMessage = $"Target [{localGuid}] ({localName}, LOCAL): {portCount} sink port(s) available.";
            return;
        }

        if (!HasActiveNetworkCard(compUid))
        {
            snifferComp.SelectedTargetGuid = string.Empty;
            snifferComp.SelectedTargetName = string.Empty;
            snifferComp.StatusMessage = "Cannot query remote target: no active network card installed.";
            return;
        }

        var resolvedLookup = ResolveDns(compUid, trimmed) ?? trimmed.ToUpperInvariant();
        if (!TryFindDeviceByGuid(resolvedLookup, out var targetCompUid))
        {
            snifferComp.SelectedTargetGuid = string.Empty;
            snifferComp.SelectedTargetName = string.Empty;
            snifferComp.StatusMessage = $"Target device [{resolvedLookup}] not found on network.";
            return;
        }

        if (targetCompUid != compUid && !AreEndpointsConnected(compUid, targetCompUid, out _, out var connErr))
        {
            snifferComp.SelectedTargetGuid = string.Empty;
            snifferComp.SelectedTargetName = string.Empty;
            snifferComp.StatusMessage = $"Target device [{resolvedLookup}] unreachable: {connErr}";
            return;
        }

        var resolvedGuid = EnsureDeviceGuid(targetCompUid);
        var targetName = _computerQuery.TryComp(targetCompUid, out var tOxyd) &&
                         tOxyd.HostMachine is { Valid: true } thm && Exists(thm)
            ? MetaData(thm).EntityName
            : MetaData(targetCompUid).EntityName;
        var portsCount = _computer.GetMirroredPorts(targetCompUid).Count(p => !p.IsSource);

        snifferComp.SelectedTargetGuid = resolvedGuid;
        snifferComp.SelectedTargetName = targetName;
        snifferComp.StatusMessage = $"Target [{resolvedGuid}] ({targetName}): {portsCount} sink port(s) available.";
    }

    private void HandleEmitPacketToSink(EntityUid progUid, EntityUid compUid, PacketSnifferProgramComponent snifferComp, PacketSnifferActionMessage msg)
    {
        if (!TryResolveSinkDeliveryTarget(
                compUid,
                msg.TargetGuid,
                msg.SinkPortId,
                msg.IsHostPort,
                out var destCompUid,
                out var sinkOwnerUid,
                out var sinkPortProto,
                out var destGuid,
                out var isLocal,
                out var resolveErr))
        {
            snifferComp.StatusMessage = $"Cannot send packet to sink port: {resolveErr}";
            return;
        }

        var localGuid = EnsureDeviceGuid(compUid);
        var srcGuid = localGuid;

        var rawProtocol = string.IsNullOrWhiteSpace(msg.Protocol) ? string.Empty : msg.Protocol.Trim();
        var payload = (msg.Payload ?? string.Empty).Trim();
        if (payload.Length > MaxSnifferPayloadChars)
            payload = payload[..MaxSnifferPayloadChars];

        var parsedEntries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var positionalArgs = new List<string>();
        var command = rawProtocol;

        var usePayloadAsCommand = string.IsNullOrEmpty(command) ||
                                  command.Equals("TCP/RAW", StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(payload))
        {
            var tokens = payload.Split(new[] { ' ', '\t', ';' }, StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < tokens.Length; i++)
            {
                var tok = tokens[i];
                var eqIdx = tok.IndexOf('=');
                if (eqIdx > 0)
                {
                    var k = tok[..eqIdx].Trim();
                    var v = tok[(eqIdx + 1)..].Trim();
                    if (k.StartsWith("__", StringComparison.Ordinal) || k.Equals("tampered", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (usePayloadAsCommand && string.IsNullOrEmpty(command) &&
                        (k.Equals("cmd", StringComparison.OrdinalIgnoreCase) || k.Equals("command", StringComparison.OrdinalIgnoreCase)))
                    {
                        command = v;
                    }
                    else if (!string.IsNullOrEmpty(k))
                    {
                        parsedEntries[k] = v;
                    }
                }
                else if (usePayloadAsCommand && (string.IsNullOrEmpty(command) || command.Equals("TCP/RAW", StringComparison.OrdinalIgnoreCase)))
                {
                    command = tok;
                }
                else
                {
                    positionalArgs.Add(tok);
                }
            }
        }

        if (string.IsNullOrWhiteSpace(command))
            command = "status";
        if (command.Length > 48)
            command = command[..48];

        // Prevent raw EmitPacket from forging internal VFS-overwrite packets (must go through editable capture flow).
        if (command.Equals("vfs_packet_write", StringComparison.OrdinalIgnoreCase))
        {
            snifferComp.StatusMessage = "Blocked: raw 'vfs_packet_write' packets cannot be forged directly; modify a captured editable packet instead.";
            return;
        }

        var positionalArg = positionalArgs.Count > 0 ? string.Join(" ", positionalArgs) : string.Empty;
        var compPkt = new ComputerPacket(command);
        if (!string.IsNullOrEmpty(positionalArg))
            compPkt.Set("Argument", positionalArg);

        foreach (var (k, v) in parsedEntries)
            compPkt.Set(k, v);

        if (msg.ModifiedEntries is { Count: > 0 } entries)
        {
            foreach (var (k, v) in entries.Take(MaxSnifferEntryCount))
            {
                if (string.IsNullOrWhiteSpace(k) || k.StartsWith("__", StringComparison.Ordinal) || k.Equals("tampered", StringComparison.OrdinalIgnoreCase))
                    continue;
                var safeK = k.Length > 128 ? k[..128] : k;
                var safeV = (v ?? string.Empty).Length > 2048 ? v![..2048] : (v ?? string.Empty);
                compPkt.Set(safeK, safeV);
            }
        }

        var editableEntries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var argDisplay = new List<string>();
        foreach (var (k, v) in compPkt.Data)
        {
            if (k.StartsWith("__", StringComparison.Ordinal) || k.Equals("tampered", StringComparison.OrdinalIgnoreCase))
                continue;
            editableEntries[k] = v;
            argDisplay.Add($"{k}={v}");
        }

        var argsSuffix = argDisplay.Count > 0 ? $" [{string.Join(", ", argDisplay)}]" : string.Empty;
        var summary = $"Packet sent to {sinkPortProto.Id} ({command}){argsSuffix}";
        var pkt = new NetworkDataPacket
        {
            PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            SourceAddress = srcGuid,
            TargetAddress = $"{destGuid}:{sinkPortProto.Id}",
            Protocol = $"DEVLINK:{sinkPortProto.Id}",
            PayloadSummary = summary,
            RawPayload = payload,
            IsPlayerRelevant = true,
            IsEditable = true,
            Parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["SinkPort"] = sinkPortProto.Id,
                ["Command"] = command
            },
            EditableEntries = editableEntries,
            ByteSize = Math.Max(64, System.Text.Encoding.UTF8.GetByteCount(summary) + 64),
            Timestamp = _timing.CurTime
        };

        if (!isLocal)
        {
            if (!AreEndpointsConnected(compUid, destCompUid, out _, out var connErr))
            {
                snifferComp.StatusMessage = $"Blocked: {connErr}";
                return;
            }

            if (!RecordAndValidatePacket(compUid, destCompUid, pkt))
            {
                snifferComp.StatusMessage = $"Blocked: router denied {command} packet to [{destGuid}]:{sinkPortProto.Id}.";
                return;
            }
        }
        else
        {
            _bandwidth.RecordDataTransmitted(compUid, pkt.ByteSize, isUpload: true);
            _bandwidth.StorePacket(compUid, pkt);
            _bandwidth.LogPacketToRouters(pkt, compUid);
        }

        _deviceLink.EnsureSourcePort(compUid, PortComputerCommandSender);
        _deviceLink.InvokeDirect(compUid, sinkOwnerUid, sinkPortProto, compPkt);
        snifferComp.StatusMessage = $"Sent '{command}' -> [{destGuid}]:{sinkPortProto.Id} ({(isLocal ? "LOCAL" : "REMOTE")}).";
        RefreshAllPacketSniffers();
    }

    private void HandleModifyAndTransmitPacket(EntityUid progUid, EntityUid compUid, PacketSnifferProgramComponent snifferComp, PacketSnifferActionMessage msg)
    {
        var router = FindNearestRouter(compUid);
        NetworkDataPacket? captured = null;

        if (router != null)
        {
            captured = router.Value.Comp.RecordedPackets.LastOrDefault(p =>
                p.PacketId.Equals(msg.PacketId, StringComparison.OrdinalIgnoreCase));
        }

        if (captured == null && TryComp<NetworkBandwidthComponent>(compUid, out var localBw))
        {
            captured = localBw.StoredPackets.LastOrDefault(p =>
                p.PacketId.Equals(msg.PacketId, StringComparison.OrdinalIgnoreCase));
        }

        if (captured == null)
        {
            var safePacketId = ComputerRateLimitSystem.Clamp(msg.PacketId, 32);
            snifferComp.StatusMessage = $"Packet '{safePacketId}' no longer in capture buffer.";
            return;
        }

        if (!captured.IsPlayerRelevant || !captured.IsEditable)
        {
            snifferComp.StatusMessage = $"Packet '{captured.PacketId}' ({captured.Protocol}) is not player-editable.";
            return;
        }

        var targetGuidInput = !string.IsNullOrWhiteSpace(msg.TargetGuid) ? msg.TargetGuid.Trim() : captured.TargetAddress;
        if (!TryResolveSinkDeliveryTarget(
                compUid,
                targetGuidInput,
                msg.SinkPortId,
                msg.IsHostPort,
                out var destCompUid,
                out var sinkOwnerUid,
                out var sinkPortProto,
                out var destGuid,
                out var isLocal,
                out var resolveErr))
        {
            snifferComp.StatusMessage = $"Cannot deliver packet to sink port: {resolveErr}";
            return;
        }

        IEnumerable<KeyValuePair<string, string>> rawModified = msg.ModifiedEntries ?? captured.EditableEntries;

        var modifiedEntries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in rawModified.Take(MaxSnifferEntryCount))
        {
            var safeK = (k ?? string.Empty).Length > 128 ? k![..128] : (k ?? string.Empty);
            var safeV = (v ?? string.Empty).Length > 2048 ? v![..2048] : (v ?? string.Empty);
            if (string.IsNullOrEmpty(safeK) || safeK.StartsWith("__", StringComparison.Ordinal) || safeK.Equals("tampered", StringComparison.OrdinalIgnoreCase))
                continue;
            modifiedEntries[safeK] = safeV;
        }

        var isDeviceLinkCommandPacket =
            string.IsNullOrWhiteSpace(captured.FilePath) &&
            (captured.Protocol.StartsWith("DEVLINK:", StringComparison.OrdinalIgnoreCase) ||
             captured.Parameters.ContainsKey("Command"));

        var rawSummary = string.Join("; ", modifiedEntries.Select(kv => $"{kv.Key}={kv.Value}"));
        var modPkt = captured.Clone();
        modPkt.PacketId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        modPkt.SourceAddress = EnsureDeviceGuid(compUid);
        modPkt.TargetAddress = $"{destGuid}:{sinkPortProto.Id}";
        modPkt.EditableEntries = modifiedEntries;
        modPkt.RawPayload = rawSummary;
        modPkt.ByteSize = Math.Max(128, System.Text.Encoding.UTF8.GetByteCount(rawSummary) + 64);
        modPkt.Timestamp = _timing.CurTime;

        ComputerPacket compPkt;
        if (isDeviceLinkCommandPacket)
        {
            var rawCommandLine = modifiedEntries.TryGetValue("Command", out var editedCmd) && !string.IsNullOrWhiteSpace(editedCmd)
                ? editedCmd.Trim()
                : captured.Parameters.TryGetValue("Command", out var origCmd) && !string.IsNullOrWhiteSpace(origCmd)
                    ? origCmd.Trim()
                    : "status";

            var spaceIdx = rawCommandLine.IndexOf(' ');
            var resolvedCmd = spaceIdx > 0 ? rawCommandLine[..spaceIdx].Trim() : rawCommandLine;
            var inlineArg = spaceIdx > 0 ? rawCommandLine[(spaceIdx + 1)..].Trim() : string.Empty;

            if (resolvedCmd.Equals("vfs_packet_write", StringComparison.OrdinalIgnoreCase))
            {
                snifferComp.StatusMessage = "Blocked: cannot forge 'vfs_packet_write' via DeviceLink command packet.";
                return;
            }

            compPkt = new ComputerPacket(resolvedCmd);
            if (!string.IsNullOrEmpty(inlineArg) && !modifiedEntries.ContainsKey("Argument"))
                compPkt.Set("Argument", inlineArg);

            foreach (var (k, v) in modifiedEntries)
            {
                if (k.Equals("Command", StringComparison.OrdinalIgnoreCase) || k.Equals("SinkPort", StringComparison.OrdinalIgnoreCase))
                    continue;
                compPkt.Set(k, v);
            }

            if (Exists(msg.Actor))
                compPkt.SetReference("Actor", msg.Actor);

            if (_computer.IsJailbrokenOs(compUid) ||
                _computer.CheckProgramTargetAccess(compUid, sinkOwnerUid, out _) ||
                (Exists(msg.Actor) && _accessReader.IsAllowed(msg.Actor, sinkOwnerUid)))
            {
                compPkt.SetReference("RemoteAuthorizedComputer", compUid);
            }

            modPkt.Protocol = $"DEVLINK:{sinkPortProto.Id}";
            modPkt.Parameters["SinkPort"] = sinkPortProto.Id;
            modPkt.Parameters["Command"] = resolvedCmd;
            var normalizedEntries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Command"] = resolvedCmd
            };
            foreach (var (k, v) in compPkt.Data)
            {
                if (k.StartsWith("__", StringComparison.Ordinal) || k.Equals("tampered", StringComparison.OrdinalIgnoreCase))
                    continue;
                normalizedEntries[k] = v;
                modPkt.Parameters[k] = v;
            }
            modPkt.EditableEntries = normalizedEntries;
            var effectiveArg = compPkt.GetString("Argument", string.Empty);
            if (!string.IsNullOrEmpty(effectiveArg))
                modPkt.Parameters["Argument"] = effectiveArg;
            var argsText = compPkt.Data.Count > 0
                ? $" [{string.Join(", ", compPkt.Data.Select(kv => $"{kv.Key}={kv.Value}"))}]"
                : string.Empty;
            modPkt.PayloadSummary = $"Sends '{resolvedCmd}' -> {sinkPortProto.Id}{argsText}";
        }
        else
        {
            modPkt.PayloadSummary = $"[SINK:{sinkPortProto.Id}] {captured.Protocol} ({modifiedEntries.Count} entries) -> {destGuid}";
            compPkt = new ComputerPacket("vfs_packet_write")
            {
                InternalMarkTampered = true
            };
            compPkt.Set("packet_id", modPkt.PacketId);
            compPkt.Set("protocol", modPkt.Protocol);
            compPkt.Set("file_path", captured.FilePath);
            compPkt.Set("source_guid", modPkt.SourceAddress);
            compPkt.Set("target_guid", destGuid);
            compPkt.Set("sink_port", sinkPortProto.Id);
            compPkt.Set("entry_count", modifiedEntries.Count);

            var eIdx = 0;
            foreach (var (k, v) in modifiedEntries)
            {
                compPkt.Set($"ek_{eIdx}", k);
                compPkt.Set($"ev_{eIdx}", v);
                eIdx++;
            }

            compPkt.Set("param_count", captured.Parameters.Count);
            var pIdx = 0;
            foreach (var (k, v) in captured.Parameters)
            {
                compPkt.Set($"pk_{pIdx}", k);
                compPkt.Set($"pv_{pIdx}", v);
                pIdx++;
            }
        }

        if (!isLocal)
        {
            if (!AreEndpointsConnected(compUid, destCompUid, out var xferRouter, out var netErr) || xferRouter == null)
            {
                snifferComp.StatusMessage = $"Blocked: {netErr}";
                return;
            }

            _bandwidth.EnqueueRouterTransfer(xferRouter.Value, new QueuedRouterTransfer
            {
                Protocol = modPkt.Protocol,
                TargetPath = captured.FilePath,
                Description = $"Packet Inject -> [{destGuid}]",
                IsUpload = true,
                SourceCompUid = compUid,
                TargetCompUid = destCompUid,
                InitiatorProgramUid = progUid,
                TotalBytes = modPkt.ByteSize,
                AllowDebugFallback = _debugFallbackQuery.HasComp(destCompUid),
                PacketMetadata = modPkt,
                OnCompleted = _ =>
                {
                    if (!Exists(compUid) || !Exists(sinkOwnerUid))
                        return;

                    _bandwidth.StorePacket(compUid, modPkt);
                    _bandwidth.StorePacket(destCompUid, modPkt);
                    _deviceLink.EnsureSourcePort(compUid, PortComputerCommandSender);
                    _deviceLink.InvokeDirect(compUid, sinkOwnerUid, sinkPortProto, compPkt);
                    if (Exists(progUid) && TryComp<PacketSnifferProgramComponent>(progUid, out var sc))
                    {
                        sc.StatusMessage = isDeviceLinkCommandPacket
                            ? $"Sent command '{compPkt.PacketType}' -> [{destGuid}]:{sinkPortProto.Id} (REMOTE)."
                            : $"Delivered {modPkt.Protocol} packet -> [{destGuid}]:{sinkPortProto.Id} (REMOTE, {modifiedEntries.Count} entries).";
                        UpdatePacketSnifferUi(progUid);
                    }
                    RefreshAllPacketSniffers();
                },
                OnAborted = (_, reason) =>
                {
                    if (Exists(progUid) && TryComp<PacketSnifferProgramComponent>(progUid, out var sc))
                    {
                        sc.StatusMessage = $"Packet delivery aborted: {reason}";
                        UpdatePacketSnifferUi(progUid);
                    }
                }
            });

            snifferComp.StatusMessage = $"Queued {modPkt.Protocol} packet -> [{destGuid}]:{sinkPortProto.Id} on router ({modPkt.ByteSize} B)...";
            return;
        }

        _bandwidth.RecordDataTransmitted(compUid, modPkt.ByteSize, isUpload: true);
        _bandwidth.StorePacket(compUid, modPkt);
        _bandwidth.LogPacketToRouters(modPkt, compUid);
        _deviceLink.EnsureSourcePort(compUid, PortComputerCommandSender);
        _deviceLink.InvokeDirect(compUid, sinkOwnerUid, sinkPortProto, compPkt);

        snifferComp.StatusMessage = isDeviceLinkCommandPacket
            ? $"Sent command '{compPkt.PacketType}' -> [{destGuid}]:{sinkPortProto.Id} (LOCAL)."
            : $"Sent {modPkt.Protocol} packet -> [{destGuid}]:{sinkPortProto.Id} (LOCAL, {modifiedEntries.Count} entries).";
        RefreshAllPacketSniffers();
    }

    private bool TryResolveSinkDeliveryTarget(
        EntityUid originCompUid,
        string requestedGuid,
        string requestedSinkPortId,
        bool preferHostPort,
        out EntityUid destCompUid,
        out EntityUid sinkOwnerUid,
        out ProtoId<SinkPortPrototype> sinkPortProto,
        out string destGuid,
        out bool isLocal,
        out string error)
    {
        destCompUid = EntityUid.Invalid;
        sinkOwnerUid = EntityUid.Invalid;
        sinkPortProto = default;
        destGuid = string.Empty;
        isLocal = false;
        error = string.Empty;

        var originGuid = EnsureDeviceGuid(originCompUid);
        var cleanGuid = ComputerRateLimitSystem.Clamp((requestedGuid ?? string.Empty).Trim(), 64).ToUpperInvariant();
        var colonIdx = cleanGuid.IndexOf(':');
        if (colonIdx > 0)
            cleanGuid = cleanGuid[..colonIdx].Trim();
        if (string.IsNullOrEmpty(cleanGuid) || string.Equals(cleanGuid, originGuid, StringComparison.OrdinalIgnoreCase))
        {
            isLocal = true;
            destCompUid = originCompUid;
            destGuid = originGuid;
        }
        else
        {
            if (!HasActiveNetworkCard(originCompUid))
            {
                error = "no active network card installed for remote machine targeting.";
                return false;
            }

            if (!TryFindDeviceByGuid(cleanGuid, out destCompUid))
            {
                error = $"destination device [{cleanGuid}] not found on network.";
                return false;
            }

            destGuid = EnsureDeviceGuid(destCompUid);
            isLocal = destCompUid == originCompUid;
        }

        var ports = _computer.GetMirroredPorts(destCompUid).Where(p => !p.IsSource).ToList();
        if (ports.Count == 0)
        {
            error = $"machine [{destGuid}] has no DeviceLink sink ports.";
            return false;
        }

        MirroredDevicePortInfo? chosen = null;
        if (!string.IsNullOrWhiteSpace(requestedSinkPortId))
        {
            var cleanPort = ComputerRateLimitSystem.Clamp(requestedSinkPortId.Trim(), 64);
            chosen = ports.FirstOrDefault(p =>
                         p.PortId.Equals(cleanPort, StringComparison.OrdinalIgnoreCase) && p.IsHostPort == preferHostPort)
                     ?? ports.FirstOrDefault(p => p.PortId.Equals(cleanPort, StringComparison.OrdinalIgnoreCase));

            if (chosen == null)
            {
                error = $"sink port '{cleanPort}' does not exist on [{destGuid}].";
                return false;
            }
        }
        else
        {
            chosen = ports.FirstOrDefault(p => p.IsHostPort == preferHostPort) ?? ports[0];
        }

        var hostUid = _computerQuery.TryComp(destCompUid, out var destOxyd) ? destOxyd.HostMachine : null;
        sinkOwnerUid = chosen.IsHostPort && hostUid is { Valid: true } hm ? hm : destCompUid;
        var targetPort = new ProtoId<SinkPortPrototype>(chosen.PortId);
        sinkPortProto = targetPort;

        if (!_sinkQuery.TryComp(sinkOwnerUid, out var sinkComp) ||
            !Array.Exists(_deviceLink.GetSinkPortIds((sinkOwnerUid, sinkComp)), p => p == targetPort))
        {
            error = $"sink port '{chosen.PortId}' is unavailable on [{destGuid}].";
            return false;
        }

        return true;
    }

    private bool ApplyModifiedPacketToComputerVfs(
        EntityUid destCompUid,
        NetworkDataPacket pkt,
        bool markTampered,
        out string error)
    {
        error = string.Empty;
        if (!_fileSystem.TryFindFileSystem(destCompUid, out var driveUid, out var fs))
        {
            error = "no hard drive on target computer";
            return false;
        }

        var path = pkt.FilePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "packet has no associated VFS file path";
            return false;
        }

        if (path.Equals(CrewManifestProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
        {
            var data = new Dictionary<string, string>();
            var stationName = pkt.Parameters.TryGetValue("__station", out var st) && !string.IsNullOrWhiteSpace(st)
                ? st
                : "Unknown Station";

            if (_fileSystem.TryGetFile<DatabaseVirtualFile>(driveUid.Value, path, out var existingDb, fs) &&
                existingDb.Data.TryGetValue("__station", out var existingSt) &&
                !string.IsNullOrWhiteSpace(existingSt))
            {
                stationName = existingSt;
            }

            data["__station"] = stationName;
            if (markTampered)
                data["__tampered"] = "1";

            var idx = 0;
            foreach (var (charName, jobTitle) in pkt.EditableEntries)
            {
                if (string.IsNullOrWhiteSpace(charName))
                    continue;

                var jobProto = string.Empty;
                var jobIcon = "JobIconUnknown";
                if (pkt.Parameters.TryGetValue($"meta:{charName}", out var metaRaw))
                {
                    var mCols = metaRaw.Split('\t');
                    if (mCols.Length >= 1)
                        jobProto = mCols[0];
                    if (mCols.Length >= 2)
                        jobIcon = mCols[1];
                }

                data[(idx + 1).ToString()] = $"{charName.Trim()}\t{jobTitle.Trim()}\t{jobProto}\t{jobIcon}";
                idx++;
            }

            var updated = new DatabaseVirtualFile(data)
            {
                Name = "crew_manifest",
                Extension = "db",
                Directory = "/records/",
                TableName = "crew_manifest",
                Size = Math.Max(128, data.Count * 64)
            };
            RecordsDbCodec.EnsurePrefilledSlots(updated);

            if (!_fileSystem.TryWriteFile(driveUid.Value, updated, fs))
            {
                error = "target storage full or read-only";
                return false;
            }

            _fileSystem.LogSystemActivity(driveUid.Value, "NET-PKT", $"Updated {path} from {pkt.Protocol} ({pkt.PacketId})");
            EntityManager.System<StationAppsSystem>().RefreshRecordProgramsFromLocalCache(destCompUid, path);
            return true;
        }

        if (path.Equals(WantedListProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
        {
            var data = new Dictionary<string, string>();
            if (markTampered)
                data["__tampered"] = "1";

            var idx = 0;
            foreach (var (charName, rawVal) in pkt.EditableEntries)
            {
                if (string.IsNullOrWhiteSpace(charName))
                    continue;

                var parts = rawVal.Split('|', 2);
                var statusStr = parts[0].Trim();
                var reason = parts.Length > 1 ? parts[1].Trim() : string.Empty;
                var jobTitle = "Crew";
                var initiator = "Security";
                if (pkt.Parameters.TryGetValue($"meta:{charName}", out var metaRaw))
                {
                    var mCols = metaRaw.Split('\t');
                    if (mCols.Length >= 1 && !string.IsNullOrWhiteSpace(mCols[0]))
                        jobTitle = mCols[0];
                    if (mCols.Length >= 2)
                        initiator = mCols[1];
                }

                data[$"rec_{idx++}"] = $"{charName.Trim()}\t{jobTitle}\t{statusStr}\t{reason}\t{initiator}";
            }

            var updated = new DatabaseVirtualFile(data)
            {
                Name = "wanted_list",
                Extension = "db",
                Directory = "/records/",
                TableName = "wanted_list",
                Size = Math.Max(128, data.Count * 64)
            };

            if (!_fileSystem.TryWriteFile(driveUid.Value, updated, fs))
            {
                error = "target storage full or read-only";
                return false;
            }

            _fileSystem.LogSystemActivity(driveUid.Value, "NET-PKT", $"Updated {path} from {pkt.Protocol} ({pkt.PacketId})");
            EntityManager.System<StationAppsSystem>().RefreshRecordProgramsFromLocalCache(destCompUid, path);
            return true;
        }

        if (path.Equals(NewsReaderProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
        {
            var data = new Dictionary<string, string>();
            if (markTampered)
                data["__tampered"] = "1";

            var idx = 0;
            foreach (var (title, content) in pkt.EditableEntries)
            {
                if (string.IsNullOrWhiteSpace(title))
                    continue;

                var author = "Anonymous";
                var ticks = _timing.CurTime.Ticks.ToString();
                if (pkt.Parameters.TryGetValue($"meta:{title}", out var metaRaw))
                {
                    var mCols = metaRaw.Split('\t');
                    if (mCols.Length >= 1 && !string.IsNullOrWhiteSpace(mCols[0]))
                        author = mCols[0];
                    if (mCols.Length >= 2 && !string.IsNullOrWhiteSpace(mCols[1]))
                        ticks = mCols[1];
                }

                data[$"art_{idx++}"] = $"{title.Trim()}\t{author}\t{ticks}\t{content.Replace('\t', ' ')}";
            }

            var updated = new DatabaseVirtualFile(data)
            {
                Name = "articles",
                Extension = "db",
                Directory = "/news/",
                TableName = "station_news",
                Size = Math.Max(128, data.Count * 128)
            };

            if (!_fileSystem.TryWriteFile(driveUid.Value, updated, fs))
            {
                error = "target storage full or read-only";
                return false;
            }

            _fileSystem.LogSystemActivity(driveUid.Value, "NET-PKT", $"Updated {path} from {pkt.Protocol} ({pkt.PacketId})");
            EntityManager.System<StationAppsSystem>().RefreshRecordProgramsFromLocalCache(destCompUid, path);
            return true;
        }

        // Generic .db or .txt file override
        var slashIdx = path.LastIndexOf('/');
        var dir = slashIdx >= 0 ? path[..(slashIdx + 1)] : "/";
        var fileWithExt = slashIdx >= 0 ? path[(slashIdx + 1)..] : path;
        var dotIdx = fileWithExt.LastIndexOf('.');
        var fName = dotIdx > 0 ? fileWithExt[..dotIdx] : fileWithExt;
        var fExt = dotIdx > 0 ? fileWithExt[(dotIdx + 1)..] : "db";

        VirtualFile genericFile;
        if (fExt.Equals("txt", StringComparison.OrdinalIgnoreCase))
        {
            var body = pkt.EditableEntries.TryGetValue("content", out var textBody)
                ? textBody
                : string.Join("\n", pkt.EditableEntries.Select(kv => $"{kv.Key}: {kv.Value}"));
            genericFile = new TextVirtualFile
            {
                Name = fName,
                Extension = fExt,
                Directory = dir,
                TextContent = body,
                Size = Math.Max(64, body.Length)
            };
        }
        else
        {
            var dbData = new Dictionary<string, string>(pkt.EditableEntries);
            if (markTampered)
                dbData["__tampered"] = "1";
            genericFile = new DatabaseVirtualFile(dbData)
            {
                Name = fName,
                Extension = fExt,
                Directory = dir,
                TableName = fName,
                Size = Math.Max(128, dbData.Count * 64)
            };
        }

        if (!_fileSystem.TryWriteFile(driveUid.Value, genericFile, fs))
        {
            error = "target storage full or read-only";
            return false;
        }

        _fileSystem.LogSystemActivity(driveUid.Value, "NET-PKT", $"Updated {path} from {pkt.Protocol} ({pkt.PacketId})");
        if (path.Equals(StationRecordsProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase) ||
            path.Equals(CriminalRecordsProgramComponent.CacheFilePath, StringComparison.OrdinalIgnoreCase))
        {
            EntityManager.System<RecordsProgramsSystem>().RefreshRecordProgramsFromLocalCache(destCompUid, path);
        }
        return true;
    }

    public void RefreshDnsDirectory(Entity<NetworkRouterComponent> router)
    {
#if DEBUG
        EnsureDebugServerIfNeeded(router.Owner);
#endif
        var candidates = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var fallbackCandidates = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var keyCase = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void RecordCandidate(string key, string guid, bool isFallback)
        {
            if (string.IsNullOrWhiteSpace(key))
                return;

            keyCase.TryAdd(key, key);
            var targetDict = isFallback ? fallbackCandidates : candidates;
            if (!targetDict.TryGetValue(key, out var guids))
            {
                guids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                targetDict[key] = guids;
            }
            guids.Add(guid);
        }

        foreach (var (sUid, sComp) in GetReachableDevicesWithComp<DataServerComponent>(router.Owner))
        {
            var targetComp = UnwrapComputerEntity(sUid);
            if (!HasActiveNetworkCard(targetComp))
                continue;

            var isFallback = _debugFallbackQuery.HasComp(sUid);
            var guid = EnsureDeviceGuid(targetComp);
            var serverName = _dataServer.GetServerDisplayName(sUid);
            RecordCandidate(serverName, guid, isFallback);
            if (isFallback)
                RecordCandidate("DEV_DEBUG_SERVER", guid, isFallback: true);
            foreach (var proto in sComp.ServerProtocols)
                RecordCandidate(proto, guid, isFallback);
        }

        foreach (var (keyLower, displayKey) in keyCase)
        {
            if (router.Comp.RemovedDnsKeys.Contains(keyLower.ToLowerInvariant()))
                continue;

            if (candidates.TryGetValue(keyLower, out var realGuids) && realGuids.Count > 0)
            {
                foreach (var guid in realGuids)
                {
                    SetDnsRecordCaseInsensitive(router.Comp.DnsRecords, displayKey, guid);
                    break;
                }
            }
            else if (fallbackCandidates.TryGetValue(keyLower, out var fbGuids) && fbGuids.Count > 0)
            {
                foreach (var guid in fbGuids)
                {
                    SetDnsRecordCaseInsensitive(router.Comp.DnsRecords, displayKey, guid);
                    break;
                }
            }
        }

        Dirty(router);
        SyncSharedDnsAcrossNetwork(router, GetRouterNetwork(router.Owner));
    }

    public EntityUid UnwrapComputerEntity(EntityUid uid)
    {
        if (_hostQuery.TryComp(uid, out var host) && host.ComputerEntity is { } cUid && Exists(cUid))
            return cUid;
        return uid;
    }

    public EntityUid ResolveComputerFromProgram(EntityUid uid)
    {
        if (_programQuery.TryComp(uid, out var prog) && prog.Computer is { } cUid && Exists(cUid))
            return cUid;
        return UnwrapComputerEntity(uid);
    }

    public bool HasActiveNetworkCard(EntityUid uid)
    {
        var compUid = UnwrapComputerEntity(uid);
        if (_computerQuery.TryComp(compUid, out var comp))
        {
            if (comp.NetworkWireCut || (comp.RequirePowerToBoot && !comp.IsPowered))
                return false;

            return _statsQuery.TryComp(compUid, out var stats) && stats.HasNetworkCard && stats.NetworkBandwidthBps > 0;
        }

        if (TryComp<NetworkBandwidthComponent>(compUid, out var bw))
            return bw.MaxBps > 0;

        return false;
    }

    public string EnsureDeviceGuid(EntityUid uid)
    {
        var target = UnwrapComputerEntity(uid);
        return _guid.GetGuid(target);
    }

    public bool TryFindDeviceByGuid(string guid, out EntityUid foundUid)
    {
        foundUid = EntityUid.Invalid;
        if (string.IsNullOrWhiteSpace(guid))
            return false;

        var clean = guid.Trim().ToUpperInvariant();
        if (_guid.TryGetEntityByGuid(clean, out var res) && res.HasValue)
        {
            foundUid = UnwrapComputerEntity(res.Value);
            return true;
        }

        return false;
    }

    private EntityUid GetCarrierEntity(EntityUid uid)
    {
        if (_computerQuery.TryComp(uid, out var comp) && comp.HostMachine is { Valid: true } hm && Exists(hm))
            return hm;
        return uid;
    }

    private bool ShouldDeferGridChunkIndexing(EntityUid gridUid, TransformComponent xform)
    {
        if (LifeStage(gridUid) < EntityLifeStage.Initialized)
            return true;

        return LifeStage(gridUid) < EntityLifeStage.MapInitialized &&
               !_mapSystem.IsInitialized(xform.MapID);
    }

    private void ProcessPendingChunkIndexes()
    {
        var query = EntityQueryEnumerator<PendingNetworkChunkIndexComponent>();
        while (query.MoveNext(out var uid, out var pending))
            TryProcessPendingChunkIndex((uid, pending));
    }

    private bool TryProcessPendingChunkIndex(Entity<PendingNetworkChunkIndexComponent> ent)
    {
        if (TerminatingOrDeleted(ent.Owner))
        {
            RemCompDeferred<PendingNetworkChunkIndexComponent>(ent.Owner);
            return true;
        }

        if (!ent.Comp.IsRouter && !ent.Comp.IsEndpoint)
        {
            RemCompDeferred<PendingNetworkChunkIndexComponent>(ent.Owner);
            return true;
        }

        var carrier = GetCarrierEntity(ent.Owner);
        if (_xformQuery.TryComp(carrier, out var xform) &&
            xform.Anchored &&
            xform.GridUid is { Valid: true } gridUid &&
            ShouldDeferGridChunkIndexing(gridUid, xform))
        {
            return false;
        }

        var isRouter = ent.Comp.IsRouter;
        var isEndpoint = ent.Comp.IsEndpoint;
        ent.Comp.IsRouter = false;
        ent.Comp.IsEndpoint = false;
        RemCompDeferred<PendingNetworkChunkIndexComponent>(ent.Owner);

        if (isRouter)
            RefreshRouterChunkIndex(ent.Owner);

        if (isEndpoint)
            RefreshEndpointChunkIndex(ent.Owner);

        return true;
    }

    private static void RegisterAnchoredRouterOnMap(NetworkRouterRegistrySingletonComponent reg, EntityUid routerUid, MapId mapId)
    {
        UnregisterAnchoredRouterFromMap(reg, routerUid);
        if (mapId == MapId.Nullspace)
            return;

        if (!reg.AnchoredRoutersByMap.TryGetValue(mapId, out var set))
        {
            set = new HashSet<EntityUid>();
            reg.AnchoredRoutersByMap[mapId] = set;
        }

        set.Add(routerUid);
        reg.AnchoredRouterMap[routerUid] = mapId;
    }

    private static void UnregisterAnchoredRouterFromMap(NetworkRouterRegistrySingletonComponent reg, EntityUid routerUid)
    {
        if (!reg.AnchoredRouterMap.Remove(routerUid, out var oldMapId))
            return;

        if (reg.AnchoredRoutersByMap.TryGetValue(oldMapId, out var set))
        {
            set.Remove(routerUid);
            if (set.Count == 0)
                reg.AnchoredRoutersByMap.Remove(oldMapId);
        }
    }

    public void RefreshRouterChunkIndex(EntityUid routerUid)
    {
        UnregisterRouterFromChunks(routerUid);
        if (TryGetRegistry(out var existingReg))
        {
            existingReg!.UnindexedRouters.Remove(routerUid);
            UnregisterAnchoredRouterFromMap(existingReg, routerUid);
        }

        if (!Exists(routerUid) || TerminatingOrDeleted(routerUid) || _debugFallbackQuery.HasComp(routerUid))
            return;

        if (!_routerQuery.TryComp(routerUid, out var rComp) || rComp.IsMobileRouter)
            return;

        if (!_xformQuery.TryComp(routerUid, out var xform))
            return;

        if (!xform.Anchored || xform.GridUid is not { Valid: true } gridUid || !_gridQuery.TryComp(gridUid, out var grid))
        {
            if (rComp.AllowCrossGridAndSpace)
                GetOrCreateRegistry()?.UnindexedRouters.Add(routerUid);
            RebuildRouterDeviceCache(routerUid);
            return;
        }

        if (ShouldDeferGridChunkIndexing(gridUid, xform))
        {
            var pending = EnsureComp<PendingNetworkChunkIndexComponent>(routerUid);
            pending.IsRouter = true;
            return;
        }

        var rCoords = _transform.GetMapCoordinates(routerUid, xform);
        if (rComp.AllowCrossGridAndSpace && rCoords.MapId != MapId.Nullspace && GetOrCreateRegistry() is { } regSingleton)
            RegisterAnchoredRouterOnMap(regSingleton, routerUid, rCoords.MapId);

        var worldPos = rCoords.Position;
        var range = GetRouterRange(routerUid);
        var rangeSq = range * range;
        var reg = EnsureComp<RegisteredRouterChunksComponent>(routerUid);

        void IndexGridChunks(EntityUid targetGridUid, MapGridComponent targetGrid)
        {
            if (!_xformQuery.TryComp(targetGridUid, out var targetGridXform) ||
                ShouldDeferGridChunkIndexing(targetGridUid, targetGridXform))
            {
                return;
            }

            var localPos = Vector2.Transform(worldPos, _transform.GetInvWorldMatrix(targetGridUid));
            var enumerator = new ChunkIndicesEnumerator(localPos, range, ChunkEntitySystem.ChunkSize);

            while (enumerator.MoveNext(out var chunkIdxNullable))
            {
                var chunkIdx = chunkIdxNullable.Value;
                if (!_mapSystem.HasChunk(targetGridUid, targetGrid, chunkIdx))
                    continue;

                var chunkMin = new Vector2(chunkIdx.X * ChunkEntitySystem.ChunkSize, chunkIdx.Y * ChunkEntitySystem.ChunkSize);
                var chunkMax = chunkMin + new Vector2(ChunkEntitySystem.ChunkSize, ChunkEntitySystem.ChunkSize);
                var clamped = Vector2.Clamp(localPos, chunkMin, chunkMax);
                if ((clamped - localPos).LengthSquared() > rangeSq)
                    continue;

                var chunkEnt = _chunkEntities.GetOrCreateChunk(targetGridUid, chunkIdx);
                EnsureComp<NetworkChunkComponent>(chunkEnt.Owner).StaticRouters.Add(routerUid);
                reg.Chunks.Add((targetGridUid, chunkIdx));
            }
        }

        IndexGridChunks(gridUid, grid);

        // Also index chunks on any other grids on the same map within range only for special cross-grid routers.
        if (rComp.AllowCrossGridAndSpace && rCoords.MapId != MapId.Nullspace)
        {
            var rangeVec = new Vector2(range, range);
            var worldAabb = new Box2(worldPos - rangeVec, worldPos + rangeVec);
            var nearbyGrids = new List<Entity<MapGridComponent>>();
            _mapSystem.FindGridsIntersecting(rCoords.MapId, worldAabb, ref nearbyGrids);
            foreach (var nearbyGrid in nearbyGrids)
            {
                if (nearbyGrid.Owner == gridUid)
                    continue;

                IndexGridChunks(nearbyGrid.Owner, nearbyGrid.Comp);
            }
        }

        RebuildRouterDeviceCache(routerUid);
    }

    private void UnregisterRouterFromChunks(EntityUid routerUid)
    {
        if (!_regRouterQuery.TryComp(routerUid, out var reg))
            return;

        foreach (var (gridUid, chunkIdx) in reg.Chunks)
        {
            if (!_chunkEntities.TryGetChunk(gridUid, chunkIdx, out var chunkEnt))
                continue;

            if (_netChunkQuery.TryComp(chunkEnt.Value.Owner, out var netChunk))
            {
                netChunk.StaticRouters.Remove(routerUid);
                CleanupEmptyNetworkChunk(chunkEnt.Value.Owner, netChunk);
            }
        }

        reg.Chunks.Clear();
    }

    public void RefreshEndpointChunkIndex(EntityUid deviceUid)
    {
        UnregisterEndpointFromChunk(deviceUid);
        if (TryGetRegistry(out var existingReg))
            existingReg!.UnindexedDevices.Remove(deviceUid);

        if (!Exists(deviceUid) || TerminatingOrDeleted(deviceUid))
            return;

        if (_debugFallbackQuery.HasComp(deviceUid))
            return;

        var isComputer = _computerQuery.HasComp(deviceUid);
        var carrier = GetCarrierEntity(deviceUid);
        if (!_xformQuery.TryComp(carrier, out var xform))
            return;

        if (xform.Anchored && xform.GridUid is { Valid: true } gridUid && _gridQuery.TryComp(gridUid, out var grid))
        {
            if (isComputer)
                RemCompDeferred<ActiveMobileNetworkEndpointComponent>(deviceUid);

            if (ShouldDeferGridChunkIndexing(gridUid, xform))
            {
                var pending = EnsureComp<PendingNetworkChunkIndexComponent>(deviceUid);
                pending.IsEndpoint = true;
                return;
            }

            var localPos = Vector2.Transform(_transform.GetWorldPosition(xform), _transform.GetInvWorldMatrix(gridUid));
            var chunkIdx = ChunkEntitySystem.GetChunkIndices(localPos);
            if (_mapSystem.HasChunk(gridUid, grid, chunkIdx))
            {
                var chunkEnt = _chunkEntities.GetOrCreateChunk(gridUid, chunkIdx);
                var netChunk = EnsureComp<NetworkChunkComponent>(chunkEnt.Owner);
                netChunk.StaticDevices.Add(deviceUid);

                var regEp = EnsureComp<RegisteredEndpointChunkComponent>(deviceUid);
                regEp.GridUid = gridUid;
                regEp.Chunk = chunkIdx;

                EnsureCoveringRoutersRegisteredOnChunk(gridUid, chunkIdx, netChunk);

                foreach (var routerUid in netChunk.StaticRouters)
                    AddDeviceToRouterCache(routerUid, deviceUid);
            }
            else
            {
                GetOrCreateRegistry()?.UnindexedDevices.Add(deviceUid);
                NotifyUnindexedDeviceAdded(deviceUid);
            }
            return;
        }

        if (isComputer)
        {
            if (HasActiveNetworkCard(deviceUid))
            {
                var mobile = EnsureComp<ActiveMobileNetworkEndpointComponent>(deviceUid);
                var nr = FindNearestRouter(deviceUid);
                mobile.LastRouter = nr?.Owner;
                if (nr != null)
                    AddDeviceToRouterCache(nr.Value.Owner, deviceUid);
            }
            else
            {
                RemCompDeferred<ActiveMobileNetworkEndpointComponent>(deviceUid);
            }
        }
        else
        {
            GetOrCreateRegistry()?.UnindexedDevices.Add(deviceUid);
            NotifyUnindexedDeviceAdded(deviceUid);
        }
    }

    private void UnregisterEndpointFromChunk(EntityUid entityUid)
    {
        if (!_regEndpointQuery.TryComp(entityUid, out var reg))
            return;

        if (_chunkEntities.TryGetChunk(reg.GridUid, reg.Chunk, out var chunkEnt) &&
            _netChunkQuery.TryComp(chunkEnt.Value.Owner, out var netChunk))
        {
            netChunk.StaticDevices.Remove(entityUid);

            foreach (var routerUid in netChunk.StaticRouters)
                MarkDeviceForRouterRemovalOn(routerUid, entityUid, "Device moved or unregistered from chunk.");

            CleanupEmptyNetworkChunk(chunkEnt.Value.Owner, netChunk);
        }

        RemCompDeferred<RegisteredEndpointChunkComponent>(entityUid);
    }

    private void EnsureCoveringRoutersRegisteredOnChunk(EntityUid gridUid, Vector2i chunkIdx, NetworkChunkComponent netChunk)
    {
        if (!_xformQuery.TryComp(gridUid, out var gridXform) || gridXform.MapID == MapId.Nullspace)
            return;

        var gridMapId = gridXform.MapID;
        var invGridMatrix = _transform.GetInvWorldMatrix(gridUid);
        var chunkMin = new Vector2(chunkIdx.X * ChunkEntitySystem.ChunkSize, chunkIdx.Y * ChunkEntitySystem.ChunkSize);
        var chunkMax = chunkMin + new Vector2(ChunkEntitySystem.ChunkSize, ChunkEntitySystem.ChunkSize);

        var routerQuery = EntityQueryEnumerator<NetworkRouterComponent, TransformComponent>();
        while (routerQuery.MoveNext(out var rUid, out var rComp, out var rXform))
        {
            if (rComp.IsMobileRouter || _debugFallbackQuery.HasComp(rUid) || !rXform.Anchored || rXform.MapID != gridMapId)
                continue;

            if (!rComp.AllowCrossGridAndSpace && rXform.GridUid != gridUid)
                continue;

            if (netChunk.StaticRouters.Contains(rUid))
                continue;

            var range = GetRouterRange(rUid, rComp);
            var rLocal = Vector2.Transform(_transform.GetWorldPosition(rXform), invGridMatrix);
            var clamped = Vector2.Clamp(rLocal, chunkMin, chunkMax);
            if ((clamped - rLocal).LengthSquared() <= range * range)
            {
                netChunk.StaticRouters.Add(rUid);
                EnsureComp<RegisteredRouterChunksComponent>(rUid).Chunks.Add((gridUid, chunkIdx));
            }
        }
    }

    private void CleanupEmptyNetworkChunk(EntityUid chunkUid, NetworkChunkComponent netChunk)
    {
        if (netChunk.StaticRouters.Count > 0 || netChunk.StaticDevices.Count > 0)
            return;

        RemComp<NetworkChunkComponent>(chunkUid);
        if (TryComp<ChunkEntityComponent>(chunkUid, out var ce))
            _chunkEntities.TryRemoveChunk((chunkUid, ce, MetaData(chunkUid)));
    }

    private void RebuildRouterDeviceCache(EntityUid routerUid)
    {
        if (!Exists(routerUid) || TerminatingOrDeleted(routerUid))
            return;

        var cache = EnsureComp<RouterDeviceCacheComponent>(routerUid);
        cache.CachedDevices.Clear();
        cache.CachedDevicesByTag.Clear();
        EnsureTypedCacheBuckets(cache);
        ComponentTypeSubscriptionHelper.ClearBuckets(cache.CachedDevicesByCompType);
        cache.PendingRemovalDevices.Clear();
        cache.CacheInitialized = true;

        if (_regRouterQuery.TryComp(routerUid, out var reg))
        {
            foreach (var (gridUid, chunkIdx) in reg.Chunks)
            {
                if (!_chunkEntities.TryGetChunk(gridUid, chunkIdx, out var chunkEnt) ||
                    !_netChunkQuery.TryComp(chunkEnt.Value.Owner, out var netChunk))
                {
                    continue;
                }

                foreach (var devUid in netChunk.StaticDevices)
                    AddDeviceToRouterCache(routerUid, devUid, cache);
            }
        }

        if (TryGetRegistry(out var registry))
        {
            foreach (var devUid in registry!.UnindexedDevices)
                AddDeviceToRouterCache(routerUid, devUid, cache);
        }

        var mobileQuery = EntityQueryEnumerator<ActiveMobileNetworkEndpointComponent>();
        while (mobileQuery.MoveNext(out var mobileUid, out var mobile))
        {
            if (mobile.LastRouter == routerUid)
                AddDeviceToRouterCache(routerUid, mobileUid, cache);
        }
    }

    private void NotifyUnindexedDeviceAdded(EntityUid deviceUid)
    {
        foreach (var rEnt in GetRoutersCoveringEntity(deviceUid, RouterLookupRange, requireOperational: false))
            AddDeviceToRouterCache(rEnt.Owner, deviceUid);
    }

    private void AddDeviceToRouterCache(EntityUid routerUid, EntityUid deviceUid, RouterDeviceCacheComponent? cache = null)
    {
        if (!Exists(routerUid) || TerminatingOrDeleted(routerUid) ||
            !Exists(deviceUid) || TerminatingOrDeleted(deviceUid))
        {
            return;
        }

        if (!IsEntityWithinRouterRange(routerUid, deviceUid))
            return;

        cache ??= EnsureComp<RouterDeviceCacheComponent>(routerUid);
        cache.PendingRemovalDevices.Remove(deviceUid);
        cache.CachedDevices.Add(deviceUid);
        EnsureTypedCacheBuckets(cache);
        ComponentTypeSubscriptionHelper.IndexEntity(EntityManager, cache.CachedDevicesByCompType, deviceUid);

        foreach (var tag in GetDeviceGroupingTags(deviceUid))
        {
            if (string.IsNullOrWhiteSpace(tag))
                continue;

            if (!cache.CachedDevicesByTag.TryGetValue(tag, out var set))
            {
                set = new HashSet<EntityUid>();
                cache.CachedDevicesByTag[tag] = set;
            }

            set.Add(deviceUid);
        }
    }

    public void MarkDeviceForRouterRemoval(EntityUid deviceUid, string reason = "Device disconnected.", bool immediateClose = false)
    {
        if (immediateClose)
            CloseAllConnectionsForEntity(deviceUid, reason);

        if (_regEndpointQuery.TryComp(deviceUid, out var reg) &&
            _chunkEntities.TryGetChunk(reg.GridUid, reg.Chunk, out var chunkEnt) &&
            _netChunkQuery.TryComp(chunkEnt.Value.Owner, out var netChunk))
        {
            foreach (var rUid in netChunk.StaticRouters)
                MarkDeviceForRouterRemovalOn(rUid, deviceUid, reason);
        }

        if (_activeConnQuery.TryComp(deviceUid, out var activeConns))
        {
            foreach (var rec in activeConns.Connections)
                MarkDeviceForRouterRemovalOn(rec.RouterUid, deviceUid, reason);
        }

        if (TryGetRegistry(out var registry))
        {
            foreach (var rUid in registry!.UnindexedRouters)
                MarkDeviceForRouterRemovalOn(rUid, deviceUid, reason);
        }
    }

    private void MarkDeviceForRouterRemovalOn(EntityUid routerUid, EntityUid deviceUid, string reason)
    {
        if (!Exists(routerUid) || TerminatingOrDeleted(routerUid))
            return;

        if (!_routerCacheQuery.TryComp(routerUid, out var cache))
            return;

        if (!cache.CachedDevices.Contains(deviceUid) &&
            !(_activeConnQuery.TryComp(deviceUid, out var conns) && conns.Connections.Any(c => c.RouterUid == routerUid)))
        {
            return;
        }

        cache.PendingRemovalDevices.Add(deviceUid);
        EnsureComp<ActiveRouterCacheCleanupComponent>(routerUid);
    }

    private void ProcessPendingRouterCacheCleanups()
    {
        var query = EntityQueryEnumerator<ActiveRouterCacheCleanupComponent, RouterDeviceCacheComponent, NetworkRouterComponent>();
        while (query.MoveNext(out var routerUid, out _, out var cache, out var router))
        {
            if (cache.PendingRemovalDevices.Count > 0)
            {
                var toRemove = cache.PendingRemovalDevices.ToList();
                cache.PendingRemovalDevices.Clear();

                foreach (var devUid in toRemove)
                {
                    RemoveDeviceFromRouterCache(cache, devUid);
                    CloseConnectionsForDeviceOnRouter((routerUid, router), devUid, "Device disconnected from router.");
                }
            }

            RemCompDeferred<ActiveRouterCacheCleanupComponent>(routerUid);
        }
    }

    private static void RemoveDeviceFromRouterCache(RouterDeviceCacheComponent cache, EntityUid devUid)
    {
        cache.CachedDevices.Remove(devUid);
        ComponentTypeSubscriptionHelper.RemoveEntity(cache.CachedDevicesByCompType, devUid);
        List<string>? emptyTags = null;
        foreach (var (tag, set) in cache.CachedDevicesByTag)
        {
            if (set.Remove(devUid) && set.Count == 0)
            {
                emptyTags ??= new List<string>();
                emptyTags.Add(tag);
            }
        }

        if (emptyTags != null)
        {
            foreach (var tag in emptyTags)
                cache.CachedDevicesByTag.Remove(tag);
        }
    }

    private void EnsureTypedCacheBuckets(RouterDeviceCacheComponent cache)
    {
        if (cache.CachedDevicesByCompType.Count == 0 && _indexedCompTypes.Count > 0)
            cache.CachedDevicesByCompType = ComponentTypeSubscriptionHelper.CreateBuckets(_indexedCompTypes);
    }

    private void OnIndexedComponentAdded(EntityUid uid, Type compType, IComponent _)
    {
        UpdateIndexedComponentInRouterCaches(uid, compType, added: true);
    }

    private void OnIndexedComponentRemoved(EntityUid uid, Type compType, IComponent _)
    {
        UpdateIndexedComponentInRouterCaches(uid, compType, added: false);
    }

    private void UpdateIndexedComponentInRouterCaches(EntityUid uid, Type compType, bool added)
    {
        void ApplyToRouter(EntityUid routerUid)
        {
            if (!_routerCacheQuery.TryComp(routerUid, out var cache) || !cache.CacheInitialized)
                return;

            if (added)
            {
                if (!cache.CachedDevices.Contains(uid))
                    return;

                EnsureTypedCacheBuckets(cache);
                ComponentTypeSubscriptionHelper.AddToBucket(cache.CachedDevicesByCompType, compType, uid);
            }
            else
            {
                ComponentTypeSubscriptionHelper.RemoveFromBucket(cache.CachedDevicesByCompType, compType, uid);
            }
        }

        if (_regEndpointQuery.TryComp(uid, out var reg) &&
            _chunkEntities.TryGetChunk(reg.GridUid, reg.Chunk, out var chunkEnt) &&
            _netChunkQuery.TryComp(chunkEnt.Value.Owner, out var netChunk))
        {
            foreach (var rUid in netChunk.StaticRouters)
                ApplyToRouter(rUid);
        }

        if (_mobileEndpointQuery.TryComp(uid, out var mobile) && mobile.LastRouter is { Valid: true } lastRouter)
            ApplyToRouter(lastRouter);

        if (TryGetRegistry(out var registry))
        {
            foreach (var rUid in registry!.UnindexedRouters)
                ApplyToRouter(rUid);
        }
    }

    private void SyncDeviceGroupingTagsFromCamera(EntityUid camUid, SurveillanceCameraComponent cam)
    {
        var netDev = EnsureComp<OxydNetworkDeviceComponent>(camUid);
        if (netDev.GroupingTags.Count > 0)
            return;

        if (_devNetQuery.TryComp(camUid, out var devNet) &&
            devNet.ReceiveFrequencyId is { } freqProto &&
            !string.IsNullOrWhiteSpace(freqProto.Id))
        {
            netDev.GroupingTags.Add(freqProto.Id);
            return;
        }

        if (cam.AvailableNetworks.Count > 0 && !string.IsNullOrWhiteSpace(cam.AvailableNetworks[0].Id))
        {
            netDev.GroupingTags.Add(cam.AvailableNetworks[0].Id);
        }
    }

    public List<string> GetDeviceGroupingTags(EntityUid deviceUid)
    {
        var tags = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddTag(string? tag)
        {
            if (!string.IsNullOrWhiteSpace(tag) && seen.Add(tag))
                tags.Add(tag);
        }

        var compUid = UnwrapComputerEntity(deviceUid);
        if (_computerQuery.HasComp(compUid))
        {
            foreach (var nic in GetInstalledNetworkCards(compUid))
            {
                foreach (var tag in nic.Comp.GroupingTags)
                    AddTag(tag);
            }
        }

        if (_netDeviceQuery.TryComp(deviceUid, out var netDev))
        {
            foreach (var tag in netDev.GroupingTags)
                AddTag(tag);
        }
        else if (compUid != deviceUid && _netDeviceQuery.TryComp(compUid, out var compNetDev))
        {
            foreach (var tag in compNetDev.GroupingTags)
                AddTag(tag);
        }

        if (TryComp<DataServerComponent>(deviceUid, out var dataServer))
        {
            foreach (var proto in dataServer.ServerProtocols)
                AddTag(proto);
        }
        else if (compUid != deviceUid && TryComp<DataServerComponent>(compUid, out var compDataServer))
        {
            foreach (var proto in compDataServer.ServerProtocols)
                AddTag(proto);
        }

        if (tags.Count == 0)
        {
            if (_devNetQuery.TryComp(deviceUid, out var devNet) &&
                devNet.ReceiveFrequencyId is { } freqProto &&
                !string.IsNullOrWhiteSpace(freqProto.Id))
            {
                AddTag(freqProto.Id);
            }
            else if (_camQuery.TryComp(deviceUid, out var cam) && cam.AvailableNetworks.Count > 0)
            {
                AddTag(cam.AvailableNetworks[0].Id);
            }
        }

        return tags;
    }

    public string GetPrimaryGroupingTag(EntityUid deviceUid, string defaultTag = "General")
    {
        var tags = GetDeviceGroupingTags(deviceUid);
        return tags.Count > 0 ? tags[0] : defaultTag;
    }

    public void UpdateDeviceGroupingTags(EntityUid deviceUid)
    {
        if (_regEndpointQuery.TryComp(deviceUid, out var reg) &&
            _chunkEntities.TryGetChunk(reg.GridUid, reg.Chunk, out var chunkEnt) &&
            _netChunkQuery.TryComp(chunkEnt.Value.Owner, out var netChunk))
        {
            foreach (var rUid in netChunk.StaticRouters)
            {
                if (_routerCacheQuery.TryComp(rUid, out var cache))
                {
                    RemoveDeviceFromRouterCache(cache, deviceUid);
                    AddDeviceToRouterCache(rUid, deviceUid, cache);
                }
            }
        }
    }

    public List<Entity<NetworkRouterComponent>> GetRoutersCoveringEntity(
        EntityUid origin,
        float maxRange = RouterLookupRange,
        bool requireOperational = true)
    {
        var results = new List<Entity<NetworkRouterComponent>>();
        var carrier = GetCarrierEntity(origin);
        if (!Exists(carrier) || TerminatingOrDeleted(carrier))
            return results;

        var originCoords = _transform.GetMapCoordinates(carrier);
        if (originCoords.MapId == MapId.Nullspace)
            return results;

        var seen = new HashSet<EntityUid>();
        _xformQuery.TryComp(carrier, out var xform);

        void TryAddRouter(EntityUid rUid)
        {
            if (!seen.Add(rUid) || _debugFallbackQuery.HasComp(rUid) || !_routerQuery.TryComp(rUid, out var rComp))
                return;

            if (requireOperational && !IsRouterOperational(rUid))
                return;

            if (rComp.IsMobileRouter && ResolveMobileRouterUplink((rUid, rComp)) == null)
                return;

            if (!rComp.AllowCrossGridAndSpace)
            {
                if (xform?.GridUid is not { Valid: true } originGridUid ||
                    !_xformQuery.TryComp(rUid, out var rXform) ||
                    rXform.GridUid != originGridUid)
                {
                    return;
                }
            }

            var rCoords = _transform.GetMapCoordinates(rUid);
            if (rCoords.MapId != originCoords.MapId)
                return;

            var effectiveRange = MathF.Min(maxRange, GetRouterRange(rUid, rComp));
            if ((rCoords.Position - originCoords.Position).LengthSquared() <= effectiveRange * effectiveRange)
                results.Add((rUid, rComp));
        }

        if (xform != null && xform.GridUid is { Valid: true } gridUid)
        {
            var localPos = Vector2.Transform(_transform.GetWorldPosition(xform), _transform.GetInvWorldMatrix(gridUid));
            var chunkIdx = ChunkEntitySystem.GetChunkIndices(localPos);
            if (_chunkEntities.TryGetChunk(gridUid, chunkIdx, out var chunkEnt) &&
                _netChunkQuery.TryComp(chunkEnt.Value.Owner, out var netChunk))
            {
                foreach (var rUid in netChunk.StaticRouters)
                    TryAddRouter(rUid);
            }
        }

        if (TryGetRegistry(out var reg))
        {
            foreach (var rUid in reg!.UnindexedRouters)
                TryAddRouter(rUid);

            // Include anchored cross-grid/space routers on other grids on the same map.
            if (reg.AnchoredRoutersByMap.TryGetValue(originCoords.MapId, out var mapRouters))
            {
                foreach (var rUid in mapRouters)
                    TryAddRouter(rUid);
            }
        }

        var mobileRouterQuery = EntityQueryEnumerator<ActiveMobileRouterComponent>();
        while (mobileRouterQuery.MoveNext(out var mrUid, out _))
            TryAddRouter(mrUid);

        return results;
    }

    public Entity<NetworkRouterComponent>? FindClosestRouterForDevice(EntityUid deviceUid, float maxRange = RouterLookupRange)
    {
        var carrier = GetCarrierEntity(deviceUid);
        if (!Exists(carrier) || TerminatingOrDeleted(carrier))
            return null;

        var coords = _transform.GetMapCoordinates(carrier);
        if (coords.MapId == MapId.Nullspace)
            return null;

        Entity<NetworkRouterComponent>? best = null;
        var bestDist = float.MaxValue;

        foreach (var rEnt in GetRoutersCoveringEntity(deviceUid, maxRange))
        {
            if (!CanConnect(rEnt, deviceUid))
                continue;

            var dist = (_transform.GetMapCoordinates(rEnt.Owner).Position - coords.Position).LengthSquared();
            if (dist < bestDist)
            {
                bestDist = dist;
                best = rEnt;
            }
        }

        return best;
    }

    public bool CanConnect(Entity<NetworkRouterComponent> router, EntityUid deviceUid)
    {
        if (!Exists(router.Owner) || TerminatingOrDeleted(router.Owner) || !IsRouterOperational(router.Owner))
            return false;

        if (!Exists(deviceUid) || TerminatingOrDeleted(deviceUid))
            return false;

        var guid = _guid.GetGuid(deviceUid);
        if (!string.IsNullOrEmpty(guid) && router.Comp.BlacklistedGuids.Contains(guid))
            return false;

        var compUid = UnwrapComputerEntity(deviceUid);
        if (compUid != deviceUid)
        {
            var compGuid = _guid.GetGuid(compUid);
            if (!string.IsNullOrEmpty(compGuid) && router.Comp.BlacklistedGuids.Contains(compGuid))
                return false;
        }

        if (_computerQuery.TryComp(compUid, out var oxyd))
        {
            if (oxyd.NetworkWireCut || oxyd.PowerWireCut || oxyd.NetworkDisconnected)
                return false;
            if (!HasActiveNetworkCard(compUid))
                return false;
            if (!CanRouterAcceptCredentials(router, oxyd))
                return false;
        }

        return true;
    }

    private static bool CanRouterAcceptCredentials(Entity<NetworkRouterComponent> router, OxydComputerComponent oxyd)
    {
        if (oxyd.HostMachine == router.Owner)
            return true;

        var routerId = router.Comp.NetworkId;
        var routerPw = router.Comp.NetworkPassword;
        var compSsid = oxyd.NetworkSsid;

        if (!string.IsNullOrEmpty(compSsid))
        {
            if (!string.Equals(routerId, compSsid, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!string.IsNullOrEmpty(routerPw) &&
                !string.Equals(routerPw, oxyd.NetworkPassword, StringComparison.Ordinal))
            {
                return false;
            }

            return true;
        }

        // Unconfigured computers cannot auto-connect to password-protected routers.
        return string.IsNullOrEmpty(routerPw);
    }

    public List<(string NetworkId, bool RequiresPassword, bool IsConnected)> GetAvailableNetworksForComputer(EntityUid compUid)
    {
        var unwrapped = UnwrapComputerEntity(compUid);
        var currentRouter = FindNearestRouter(unwrapped);
        var seen = new Dictionary<string, (string NetworkId, bool RequiresPassword, bool IsConnected)>(StringComparer.OrdinalIgnoreCase);

        foreach (var rEnt in GetRoutersCoveringEntity(unwrapped))
        {
            if (IsDeviceBlacklistedOnRouter(rEnt.Owner, unwrapped))
                continue;

            var netId = string.IsNullOrEmpty(rEnt.Comp.NetworkId) ? "(Default Open)" : rEnt.Comp.NetworkId;
            var reqPw = !string.IsNullOrEmpty(rEnt.Comp.NetworkPassword);
            var isConnected = currentRouter != null && currentRouter.Value.Owner == rEnt.Owner;

            if (seen.TryGetValue(netId, out var existing))
            {
                seen[netId] = (netId, existing.RequiresPassword || reqPw, existing.IsConnected || isConnected);
            }
            else
            {
                seen[netId] = (netId, reqPw, isConnected);
            }
        }

        return seen.Values.OrderBy(v => v.NetworkId, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public float GetRouterRange(EntityUid routerUid, NetworkRouterComponent? comp = null)
    {
        if (_routerQuery.Resolve(routerUid, ref comp, false) && comp.LookupRange > 0f)
            return comp.LookupRange;
        return RouterLookupRange;
    }

    public void SetRouterLookupRange(EntityUid routerUid, float range)
    {
        if (!_routerQuery.TryComp(routerUid, out var router))
            return;

        router.LookupRange = MathF.Max(0.5f, range);
        RefreshRouterChunkIndex(routerUid);
        MarkRouterNetworkTopologyDirty(validateActiveRoutes: true);
    }

    public void SetRouterWirelessPeerRange(EntityUid routerUid, float peerRange)
    {
        if (!_routerQuery.TryComp(routerUid, out var router))
            return;

        router.WirelessPeerRange = MathF.Max(0f, peerRange);
        MarkRouterNetworkTopologyDirty(validateActiveRoutes: true);
    }

    public bool LinkRouters(EntityUid routerA, EntityUid routerB)
    {
        if (routerA == routerB ||
            !Exists(routerA) || TerminatingOrDeleted(routerA) ||
            !Exists(routerB) || TerminatingOrDeleted(routerB))
        {
            return false;
        }

        if (!_routerQuery.TryComp(routerA, out var compA) || !_routerQuery.TryComp(routerB, out var compB))
            return false;

        var added = compA.ExplicitPeerRouters.Add(routerB);
        added |= compB.ExplicitPeerRouters.Add(routerA);
        if (added)
            MarkRouterNetworkTopologyDirty();

        return true;
    }

    public bool UnlinkRouters(EntityUid routerA, EntityUid routerB)
    {
        var removed = false;
        if (_routerQuery.TryComp(routerA, out var compA))
            removed |= compA.ExplicitPeerRouters.Remove(routerB);
        if (_routerQuery.TryComp(routerB, out var compB))
            removed |= compB.ExplicitPeerRouters.Remove(routerA);

        if (removed)
            MarkRouterNetworkTopologyDirty(validateActiveRoutes: true);

        return removed;
    }

    private void CleanupRouterPeerLinks(EntityUid routerUid, NetworkRouterComponent router)
    {
        if (router.ExplicitPeerRouters.Count == 0)
            return;

        foreach (var peerUid in router.ExplicitPeerRouters)
        {
            if (_routerQuery.TryComp(peerUid, out var peerComp))
                peerComp.ExplicitPeerRouters.Remove(routerUid);
        }

        router.ExplicitPeerRouters.Clear();
    }

    private bool IsEntityWithinRouterRange(EntityUid routerUid, EntityUid deviceUid)
    {
        if (_debugFallbackQuery.HasComp(routerUid) || _debugFallbackQuery.HasComp(deviceUid))
            return true;

        var rCoords = _transform.GetMapCoordinates(routerUid);
        if (rCoords.MapId == MapId.Nullspace)
            return true;

        var carrier = GetCarrierEntity(deviceUid);
        if (!Exists(carrier) || TerminatingOrDeleted(carrier))
            return false;

        var dCoords = _transform.GetMapCoordinates(carrier);
        if (dCoords.MapId != rCoords.MapId)
            return false;

        if (_routerQuery.TryComp(routerUid, out var rComp) && !rComp.AllowCrossGridAndSpace)
        {
            var rGrid = Transform(routerUid).GridUid;
            var dGrid = Transform(carrier).GridUid;
            if (rGrid != null && dGrid != rGrid)
                return false;
        }

        var range = GetRouterRange(routerUid);
        return (rCoords.Position - dCoords.Position).LengthSquared() <= range * range;
    }

    public void MarkRouterNetworkTopologyDirty(bool validateActiveRoutes = false)
    {
        if (!TryGetRegistry(out var reg))
            return;

        reg!.TopologyDirty = true;
        if (validateActiveRoutes && HasAnyActiveTransitConnections())
        {
            EnsureRouterNetworksBuilt();
            ValidateActiveCrossRouterConnections();
        }
    }

    private bool HasAnyActiveTransitConnections()
    {
        var query = EntityQueryEnumerator<ActiveRouterTransitConnectionsComponent>();
        return query.MoveNext(out _, out _);
    }

    private void EnsureRouterNetworksBuilt()
    {
        var reg = GetOrCreateRegistry();
        if (reg == null || !reg.TopologyDirty)
            return;

        RebuildRouterNetworks(reg);
    }

    private void RebuildRouterNetworks(NetworkRouterRegistrySingletonComponent reg)
    {
        reg.Networks.Clear();
        reg.RouterToNetwork.Clear();
        reg.TopologyDirty = false;

        var activeRouters = new List<(EntityUid Uid, NetworkRouterComponent Comp, MapCoordinates Coords, EntityUid? GridUid, float PeerRange)>();
        var activeSet = new HashSet<EntityUid>();

        var query = EntityQueryEnumerator<NetworkRouterComponent>();
        while (query.MoveNext(out var rUid, out var rComp))
        {
            if (rComp.IsMobileRouter || TerminatingOrDeleted(rUid) || _debugFallbackQuery.HasComp(rUid) || !IsRouterOperational(rUid))
                continue;

            var cache = EnsureComp<RouterDeviceCacheComponent>(rUid);
            if (!cache.CacheInitialized)
                RebuildRouterDeviceCache(rUid);
            else
                EnsureTypedCacheBuckets(cache);

            var coords = _transform.GetMapCoordinates(rUid);
            var gridUid = _xformQuery.TryComp(rUid, out var rXform) && rXform.GridUid is { Valid: true } g ? g : (EntityUid?) null;
            var peerRange = MathF.Max(0f, rComp.WirelessPeerRange);
            activeRouters.Add((rUid, rComp, coords, gridUid, peerRange));
            activeSet.Add(rUid);
        }

        if (activeRouters.Count == 0)
            return;

        var adj = new Dictionary<EntityUid, HashSet<EntityUid>>(activeRouters.Count);
        foreach (var (rUid, _, _, _, _) in activeRouters)
            adj[rUid] = new HashSet<EntityUid>();

        void Connect(EntityUid a, EntityUid b)
        {
            if (a == b || !activeSet.Contains(a) || !activeSet.Contains(b))
                return;

            adj[a].Add(b);
            adj[b].Add(a);
        }

        // 1) Opt-in wireless router-to-router peering when both routers have WirelessPeerRange > 0
        // and know each other's network password (when password-protected).
        for (var i = 0; i < activeRouters.Count; i++)
        {
            var (aUid, aComp, aCoords, aGrid, aPeerRange) = activeRouters[i];
            if (aPeerRange <= 0f || aCoords.MapId == MapId.Nullspace)
                continue;

            for (var j = i + 1; j < activeRouters.Count; j++)
            {
                var (bUid, bComp, bCoords, bGrid, bPeerRange) = activeRouters[j];
                if (bPeerRange <= 0f || bCoords.MapId != aCoords.MapId)
                    continue;

                if (!aComp.AllowCrossGridAndSpace && !bComp.AllowCrossGridAndSpace &&
                    (aGrid == null || aGrid != bGrid))
                {
                    continue;
                }

                if (!CanRoutersAutoLink(aComp, bComp))
                    continue;

                var minRange = MathF.Min(aPeerRange, bPeerRange);
                if ((aCoords.Position - bCoords.Position).LengthSquared() <= minRange * minRange)
                    Connect(aUid, bUid);
            }
        }

        // 2) Explicit peer links & 3) DeviceLink peer links between routers.
        foreach (var (rUid, rComp, _, _, _) in activeRouters)
        {
            foreach (var peerUid in rComp.ExplicitPeerRouters)
                Connect(rUid, peerUid);

            if (_sourceQuery.TryComp(rUid, out var srcComp))
            {
                foreach (var portId in _deviceLink.GetSourcePortIds((rUid, srcComp)))
                {
                    foreach (var sinkEnt in _deviceLink.GetLinkedSinks((rUid, srcComp), portId))
                    {
                        if (sinkEnt != rUid && activeSet.Contains(sinkEnt))
                            Connect(rUid, sinkEnt);
                    }
                }
            }
        }

        // Partition operational routers into connected components (one RouterNetwork each).
        var visited = new HashSet<EntityUid>(activeRouters.Count);
        var bfs = new Queue<EntityUid>();

        foreach (var (seedUid, _, _, _, _) in activeRouters)
        {
            if (!visited.Add(seedUid))
                continue;

            var network = new RouterNetwork(reg.NextNetworkId++);
            var members = new List<EntityUid>();
            bfs.Enqueue(seedUid);

            while (bfs.Count > 0)
            {
                var cur = bfs.Dequeue();
                members.Add(cur);

                var cache = EnsureComp<RouterDeviceCacheComponent>(cur);
                network.AddRouter(cur, cache);
                reg.RouterToNetwork[cur] = network;

                foreach (var neighbor in adj[cur])
                {
                    if (visited.Add(neighbor))
                        bfs.Enqueue(neighbor);
                }
            }

            foreach (var member in members)
            {
                foreach (var neighbor in adj[member])
                    network.AddLink(member, neighbor);
            }

            SyncMergedDnsRecordsOnNetwork(network);
            reg.Networks[network.NetworkId] = network;
        }
    }

    public RouterNetwork? GetRouterNetwork(EntityUid routerUid)
    {
        if (!Exists(routerUid) || TerminatingOrDeleted(routerUid) || _debugFallbackQuery.HasComp(routerUid))
            return null;

        if (_routerQuery.TryComp(routerUid, out var rComp) && rComp.IsMobileRouter)
        {
            var uplink = ResolveMobileRouterUplink((routerUid, rComp));
            return uplink != null ? GetRouterNetwork(uplink.Value.Owner) : null;
        }

        EnsureRouterNetworksBuilt();
        if (!TryGetRegistry(out var reg))
            return null;

        return reg!.RouterToNetwork.TryGetValue(routerUid, out var net) ? net : null;
    }

    private Entity<NetworkRouterComponent>? ResolveMobileRouterUplink(Entity<NetworkRouterComponent> mobileRouter)
    {
        if (!mobileRouter.Comp.IsMobileRouter || !IsRouterOperational(mobileRouter.Owner))
        {
            mobileRouter.Comp.UplinkStaticRouter = null;
            return null;
        }

        if (mobileRouter.Comp.UplinkStaticRouter is { Valid: true } existingUid &&
            _routerQuery.TryComp(existingUid, out var existingComp) &&
            !existingComp.IsMobileRouter &&
            IsRouterOperational(existingUid) &&
            IsMobileRouterInRangeOfStatic(mobileRouter, (existingUid, existingComp)))
        {
            return (existingUid, existingComp);
        }

        return RefreshMobileRouterUplink(mobileRouter);
    }

    private Entity<NetworkRouterComponent>? RefreshMobileRouterUplink(Entity<NetworkRouterComponent> mobileRouter)
    {
        if (!mobileRouter.Comp.IsMobileRouter || !IsRouterOperational(mobileRouter.Owner))
        {
            mobileRouter.Comp.UplinkStaticRouter = null;
            return null;
        }

        var carrier = GetCarrierEntity(mobileRouter.Owner);
        if (!Exists(carrier) || TerminatingOrDeleted(carrier))
        {
            mobileRouter.Comp.UplinkStaticRouter = null;
            return null;
        }

        var mCoords = _transform.GetMapCoordinates(carrier);
        if (mCoords.MapId == MapId.Nullspace)
        {
            mobileRouter.Comp.UplinkStaticRouter = null;
            return null;
        }

        Entity<NetworkRouterComponent>? best = null;
        var bestDist = float.MaxValue;

        var routerQuery = EntityQueryEnumerator<NetworkRouterComponent>();
        while (routerQuery.MoveNext(out var rUid, out var rComp))
        {
            if (rUid == mobileRouter.Owner || rComp.IsMobileRouter || _debugFallbackQuery.HasComp(rUid) || !IsRouterOperational(rUid))
                continue;

            if (!IsMobileRouterInRangeOfStatic(mobileRouter, (rUid, rComp), out var distSq))
                continue;

            if (distSq < bestDist)
            {
                bestDist = distSq;
                best = (rUid, rComp);
            }
        }

        mobileRouter.Comp.UplinkStaticRouter = best?.Owner;
        return best;
    }

    private bool IsMobileRouterInRangeOfStatic(
        Entity<NetworkRouterComponent> mobileRouter,
        Entity<NetworkRouterComponent> staticRouter)
    {
        return IsMobileRouterInRangeOfStatic(mobileRouter, staticRouter, out _);
    }

    private bool IsMobileRouterInRangeOfStatic(
        Entity<NetworkRouterComponent> mobileRouter,
        Entity<NetworkRouterComponent> staticRouter,
        out float distSq)
    {
        distSq = float.MaxValue;
        var mCarrier = GetCarrierEntity(mobileRouter.Owner);
        if (!_xformQuery.TryComp(mCarrier, out var mXform) || !_xformQuery.TryComp(staticRouter.Owner, out var sXform))
            return false;

        if (!mobileRouter.Comp.AllowCrossGridAndSpace && !staticRouter.Comp.AllowCrossGridAndSpace)
        {
            if (mXform.GridUid is not { Valid: true } mg || sXform.GridUid != mg)
                return false;
        }

        var mCoords = _transform.GetMapCoordinates(mCarrier, mXform);
        var sCoords = _transform.GetMapCoordinates(staticRouter.Owner, sXform);
        if (mCoords.MapId == MapId.Nullspace || mCoords.MapId != sCoords.MapId)
            return false;

        if (!CanRoutersAutoLink(mobileRouter.Comp, staticRouter.Comp))
            return false;

        var range = MathF.Max(GetRouterRange(mobileRouter.Owner, mobileRouter.Comp), GetRouterRange(staticRouter.Owner, staticRouter.Comp));
        distSq = (mCoords.Position - sCoords.Position).LengthSquared();
        return distSq <= range * range;
    }

    public RouterNetwork? GetNetworkForDevice(EntityUid deviceUid)
    {
        var router = FindNearestRouter(deviceUid);
        return router != null ? GetRouterNetwork(router.Value.Owner) : null;
    }

    public IReadOnlyCollection<RouterNetwork> GetAllRouterNetworks()
    {
        EnsureRouterNetworksBuilt();
        if (!TryGetRegistry(out var reg))
            return Array.Empty<RouterNetwork>();

        return reg!.Networks.Values;
    }

    public IReadOnlyCollection<RouterTransitConnectionRef> GetTransitConnections(EntityUid routerUid)
    {
        if (!_transitConnQuery.TryComp(routerUid, out var transit))
            return Array.Empty<RouterTransitConnectionRef>();

        return transit.Connections.Values;
    }

    private bool IsGuidBlacklistedOnRouter(EntityUid routerUid, string? guid)
    {
        if (string.IsNullOrEmpty(guid))
            return false;

        return _routerQuery.TryComp(routerUid, out var router) && router.BlacklistedGuids.Contains(guid);
    }

    private bool IsDeviceBlacklistedOnRouter(EntityUid routerUid, EntityUid deviceUid)
    {
        if (!_routerQuery.TryComp(routerUid, out var router) || router.BlacklistedGuids.Count == 0)
            return false;

        var guid = _guid.GetGuid(deviceUid);
        if (!string.IsNullOrEmpty(guid) && router.BlacklistedGuids.Contains(guid))
            return true;

        var compUid = UnwrapComputerEntity(deviceUid);
        if (compUid != deviceUid)
        {
            var compGuid = _guid.GetGuid(compUid);
            if (!string.IsNullOrEmpty(compGuid) && router.BlacklistedGuids.Contains(compGuid))
                return true;
        }

        return false;
    }

    private bool NetworkHasAnyBlacklist(RouterNetwork network)
    {
        foreach (var rUid in network.Routers)
        {
            if (_routerQuery.TryComp(rUid, out var rComp) && rComp.BlacklistedGuids.Count > 0)
                return true;
        }

        return false;
    }

    public bool TryFindRouteBetweenRouters(
        EntityUid sourceRouter,
        EntityUid targetRouter,
        out RouterRoute? route,
        Func<EntityUid, bool>? routerFilter = null)
    {
        route = null;
        var network = GetRouterNetwork(sourceRouter);
        if (network == null || !network.Routers.Contains(targetRouter))
            return false;

        return network.TryFindRoute(sourceRouter, targetRouter, out route, routerFilter);
    }

    public bool TryFindRouteToDevice(
        EntityUid sourceRouter,
        EntityUid targetDevice,
        out RouterRoute? route,
        Func<EntityUid, bool>? routerFilter = null)
    {
        route = null;
        var network = GetRouterNetwork(sourceRouter);
        if (network == null)
            return false;

        var unwrapped = UnwrapComputerEntity(targetDevice);
        var ownerRouter = _computerQuery.HasComp(unwrapped)
            ? FindNearestRouter(unwrapped)
            : FindClosestRouterForDevice(targetDevice);
        if (ownerRouter != null && network.Routers.Contains(ownerRouter.Value.Owner))
            return network.TryFindRoute(sourceRouter, ownerRouter.Value.Owner, out route, routerFilter);

        if (network.TryFindRouteToDevice(sourceRouter, targetDevice, out route, routerFilter, (rUid, dev) => _routerQuery.TryComp(rUid, out var r) && CanConnect((rUid, r), dev)))
            return true;

        if (unwrapped != targetDevice &&
            network.TryFindRouteToDevice(sourceRouter, unwrapped, out route, routerFilter, (rUid, dev) => _routerQuery.TryComp(rUid, out var r) && CanConnect((rUid, r), dev)))
        {
            return true;
        }

        return false;
    }

    public bool TryFindRoute(
        EntityUid sourceUid,
        EntityUid targetUid,
        out RouterRoute? route,
        out string error)
    {
        route = null;
        error = string.Empty;

        var sComp = UnwrapComputerEntity(sourceUid);
        var tComp = UnwrapComputerEntity(targetUid);

        var sRouter = FindNearestRouter(sComp);
        if (sRouter == null)
        {
            error = "No operational station network router reachable from this computer.";
            return false;
        }

        var isDebugSource = _debugFallbackQuery.HasComp(sComp) || IsUsingDebugFallbackRouter(sRouter.Value);
        var isDebugTarget = _debugFallbackQuery.HasComp(tComp) || _debugFallbackQuery.HasComp(targetUid);
        if (isDebugSource || isDebugTarget)
        {
            route = new RouterRoute(0, new[] { sRouter.Value.Owner });
            return true;
        }

        var targetIsComputer = _computerQuery.HasComp(tComp);
        var tRouter = targetIsComputer
            ? FindNearestRouter(tComp)
            : FindClosestRouterForDevice(targetUid);

        if (tRouter == null)
        {
            error = "Target device is not connected to an operational station network router.";
            return false;
        }

        if (sRouter.Value.Owner == tRouter.Value.Owner)
        {
            if (IsDeviceBlacklistedOnRouter(sRouter.Value.Owner, sComp) ||
                IsDeviceBlacklistedOnRouter(sRouter.Value.Owner, targetUid))
            {
                error = "Device GUID is blacklisted on the station network router.";
                return false;
            }

            var singleNet = GetRouterNetwork(sRouter.Value.Owner);
            route = new RouterRoute(singleNet?.NetworkId ?? 0, new[] { sRouter.Value.Owner });
            return true;
        }

        var sHop = sRouter.Value.Comp.IsMobileRouter
            ? ResolveMobileRouterUplink(sRouter.Value)
            : sRouter;
        var tHop = tRouter.Value.Comp.IsMobileRouter
            ? ResolveMobileRouterUplink(tRouter.Value)
            : tRouter;

        if (sHop == null || tHop == null)
        {
            error = "Mobile router has no active static router uplink.";
            return false;
        }

        var sNet = GetRouterNetwork(sHop.Value.Owner);
        if (sNet == null || !sNet.Routers.Contains(tHop.Value.Owner))
        {
            error = "Target device is on a different network router.";
            return false;
        }

        if (!sNet.TryFindRoute(
                sHop.Value.Owner,
                tHop.Value.Owner,
                out var coreRoute,
                hop => IsRouterOperational(hop) &&
                       !IsDeviceBlacklistedOnRouter(hop, sComp) &&
                       !IsDeviceBlacklistedOnRouter(hop, targetUid)) ||
            coreRoute == null)
        {
            error = "Connection blocked by an intermediate network router firewall.";
            return false;
        }

        if (sHop.Value.Owner == sRouter.Value.Owner && tHop.Value.Owner == tRouter.Value.Owner)
        {
            route = coreRoute;
            return true;
        }

        var fullHops = new List<EntityUid>(coreRoute.Hops.Count + 2);
        if (sHop.Value.Owner != sRouter.Value.Owner)
            fullHops.Add(sRouter.Value.Owner);
        fullHops.AddRange(coreRoute.Hops);
        if (tHop.Value.Owner != tRouter.Value.Owner)
            fullHops.Add(tRouter.Value.Owner);

        route = new RouterRoute(coreRoute.NetworkId, fullHops);
        return true;
    }

    public IReadOnlyList<EntityUid> GetRouteRouters(EntityUid sourceUid, EntityUid targetUid)
    {
        return TryFindRoute(sourceUid, targetUid, out var route, out _) && route != null
            ? route.Hops
            : Array.Empty<EntityUid>();
    }

    public bool IsRouteValid(
        IReadOnlyList<EntityUid> hops,
        string? sourceGuid = null,
        string? targetGuid = null)
    {
        if (hops.Count == 0)
            return false;

        if (_debugFallbackQuery.HasComp(hops[0]))
            return hops.Count == 1 && IsRouterOperational(hops[0]);

        var network = GetRouterNetwork(hops[0]);
        if (network == null)
            return false;

        return network.IsRouteValid(
            hops,
            hop => Exists(hop) &&
                   !TerminatingOrDeleted(hop) &&
                   IsRouterOperational(hop) &&
                   !IsGuidBlacklistedOnRouter(hop, sourceGuid) &&
                   !IsGuidBlacklistedOnRouter(hop, targetGuid));
    }

    private void ValidateActiveCrossRouterConnections()
    {
        var toBreak = new List<(EntityUid RouterUid, string ConnectionId, string Reason)>();
        var checkedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var transitQuery = EntityQueryEnumerator<ActiveRouterTransitConnectionsComponent>();
        while (transitQuery.MoveNext(out var routerUid, out var transit))
        {
            foreach (var (connId, routeRef) in transit.Connections)
            {
                if (!checkedIds.Add(connId))
                    continue;

                if (!IsRouteValid(routeRef.RouteHops, routeRef.SourceGuid, routeRef.TargetGuid))
                    toBreak.Add((routerUid, connId, "Cross-router network route lost."));
            }
        }

        foreach (var (rUid, connId, reason) in toBreak)
            CloseConnection(rUid, connId, reason);
    }

    public bool CanConnect(
        EntityUid sourceUid,
        EntityUid targetUid,
        out Entity<NetworkRouterComponent>? sharedRouter,
        out string error)
    {
        return CanConnect(sourceUid, targetUid, out sharedRouter, out _, out error);
    }

    public bool CanConnect(
        EntityUid sourceUid,
        EntityUid targetUid,
        out Entity<NetworkRouterComponent>? sharedRouter,
        out RouterRoute? route,
        out string error)
    {
        sharedRouter = null;
        route = null;
        error = string.Empty;

        var sComp = UnwrapComputerEntity(sourceUid);
        var tComp = UnwrapComputerEntity(targetUid);

        if (!Exists(sComp) || TerminatingOrDeleted(sComp))
        {
            error = "Source device offline.";
            return false;
        }

        if (!Exists(targetUid) || TerminatingOrDeleted(targetUid))
        {
            error = "Target device offline.";
            return false;
        }

        if (_computerQuery.HasComp(sComp) && !HasActiveNetworkCard(sComp))
        {
            error = "No active network card installed on this computer.";
            return false;
        }

        var targetIsComputer = _computerQuery.TryComp(tComp, out var tOxyd);
        if (targetIsComputer)
        {
            if (!HasActiveNetworkCard(tComp))
            {
                error = "Target device has no active network connection.";
                return false;
            }

            if (!tOxyd!.IsBooted || tOxyd.PowerWireCut || tOxyd.NetworkWireCut || (tOxyd.RequirePowerToBoot && !tOxyd.IsPowered))
            {
                error = "Target device is powered off or disconnected.";
                return false;
            }
        }

        var sRouter = FindNearestRouter(sComp);
        if (sRouter == null)
        {
            error = "No operational station network router reachable from this computer.";
            return false;
        }

        var isDebugSource = _debugFallbackQuery.HasComp(sComp) || IsUsingDebugFallbackRouter(sRouter.Value);
        var isDebugTarget = _debugFallbackQuery.HasComp(tComp) || _debugFallbackQuery.HasComp(targetUid);
        Entity<NetworkRouterComponent>? tRouter;
        if (isDebugSource || isDebugTarget)
        {
            tRouter = sRouter;
        }
        else
        {
            tRouter = targetIsComputer
                ? FindNearestRouter(tComp)
                : FindClosestRouterForDevice(targetUid);
        }

        if (tRouter == null)
        {
            error = "Target device is not connected to an operational station network router.";
            return false;
        }

        if (!CanConnect(sRouter.Value, sComp) || !CanConnect(tRouter.Value, targetUid))
        {
            error = "Device GUID is blacklisted or cannot connect to the station network router.";
            return false;
        }

        if (isDebugSource || isDebugTarget || sRouter.Value.Owner == tRouter.Value.Owner)
        {
            if (!CanConnect(sRouter.Value, targetUid))
            {
                error = "Device GUID is blacklisted or cannot connect to the station network router.";
                return false;
            }

            var singleNet = isDebugSource || isDebugTarget ? null : GetRouterNetwork(sRouter.Value.Owner);
            route = new RouterRoute(singleNet?.NetworkId ?? 0, new[] { sRouter.Value.Owner });
            sharedRouter = sRouter;
            return true;
        }

        var network = GetRouterNetwork(sRouter.Value.Owner);
        if (network == null || !network.Routers.Contains(tRouter.Value.Owner))
        {
            error = "Target device is on a different network router.";
            return false;
        }

        if (!network.TryFindRoute(
                sRouter.Value.Owner,
                tRouter.Value.Owner,
                out route,
                hop => IsRouterOperational(hop) &&
                       !IsDeviceBlacklistedOnRouter(hop, sComp) &&
                       !IsDeviceBlacklistedOnRouter(hop, targetUid)))
        {
            error = "Device GUID is blacklisted or blocked along the network route.";
            return false;
        }

        sharedRouter = sRouter;
        return true;
    }

    public List<Entity<TComp>> GetCachedDevicesForRouterWithComp<TComp>(
        Entity<NetworkRouterComponent> router,
        float maxRange = RouterLookupRange,
        EntityUid? fallbackOrigin = null)
        where TComp : IComponent
    {
        var result = new List<Entity<TComp>>();
        if (!Exists(router.Owner) || TerminatingOrDeleted(router.Owner))
            return result;

        var isDebugNullspace = _transform.GetMapCoordinates(router.Owner).MapId == MapId.Nullspace;
        if (isDebugNullspace && fallbackOrigin is { Valid: true } fbOrigin && Exists(fbOrigin))
        {
            var seen = new HashSet<EntityUid>();
            var fbCarrier = GetCarrierEntity(fbOrigin);
            var fbCoords = _transform.GetMapCoordinates(fbCarrier);
            var rangeSq = maxRange * maxRange;

            void TryAddDebug(EntityUid devUid)
            {
                if (!seen.Add(devUid) || !Exists(devUid) || TerminatingOrDeleted(devUid))
                    return;
                if (!TryComp<TComp>(devUid, out var comp))
                    return;
                if (fbCoords.MapId != MapId.Nullspace)
                {
                    var dCoords = _transform.GetMapCoordinates(GetCarrierEntity(devUid));
                    if (dCoords.MapId != fbCoords.MapId || (dCoords.Position - fbCoords.Position).LengthSquared() > rangeSq)
                        return;
                }
                result.Add((devUid, comp));
            }

            if (_xformQuery.TryComp(fbCarrier, out var fbXform) && fbXform.GridUid is { Valid: true } fbGridUid)
            {
                var fbLocalPos = Vector2.Transform(_transform.GetWorldPosition(fbXform), _transform.GetInvWorldMatrix(fbGridUid));
                var chunkEnum = _chunkEntities.GetChunksInRange(fbGridUid, fbLocalPos, maxRange);
                while (chunkEnum.MoveNext(out var chunkEnt))
                {
                    if (!_netChunkQuery.TryComp(chunkEnt.Value.Owner, out var netChunk))
                        continue;

                    foreach (var devUid in netChunk.StaticDevices)
                        TryAddDebug(devUid);
                }
            }

            if (TryGetRegistry(out var reg))
            {
                foreach (var devUid in reg!.UnindexedDevices)
                    TryAddDebug(devUid);
            }

            var mobileEnum = EntityQueryEnumerator<ActiveMobileNetworkEndpointComponent>();
            while (mobileEnum.MoveNext(out var mUid, out _))
                TryAddDebug(mUid);

            return result;
        }

        var cache = EnsureComp<RouterDeviceCacheComponent>(router.Owner);
        if (!cache.CacheInitialized)
            RebuildRouterDeviceCache(router.Owner);

        var compQuery = GetEntityQuery<TComp>();
        var candidates = cache.CachedDevicesByCompType.TryGetValue(typeof(TComp), out var typedBucket)
            ? typedBucket
            : cache.CachedDevices;

        foreach (var devUid in candidates)
        {
            if (cache.PendingRemovalDevices.Contains(devUid))
                continue;
            if (!Exists(devUid) || TerminatingOrDeleted(devUid))
                continue;
            if (!compQuery.TryComp(devUid, out var comp))
                continue;
            if (!CanConnect(router, devUid))
                continue;

            result.Add((devUid, comp));
        }

        return result;
    }

    public List<Entity<TComp>> GetReachableDevicesWithComp<TComp>(EntityUid originUid)
        where TComp : IComponent
    {
        return GetReachableDevicesWithComp<TComp>(originUid, out _);
    }

    public List<Entity<TComp>> GetReachableDevicesWithComp<TComp>(
        EntityUid originUid,
        out Entity<NetworkRouterComponent>? router)
        where TComp : IComponent
    {
        router = FindNearestRouter(originUid);
        if (router == null)
            return new List<Entity<TComp>>();

        var isDebugNullspace = IsUsingDebugFallbackRouter(router.Value);
        if (isDebugNullspace)
            return GetCachedDevicesForRouterWithComp<TComp>(router.Value, RouterLookupRange, originUid);

        var network = GetRouterNetwork(router.Value.Owner);
        if (network == null)
        {
            var fallbackCandidates = GetCachedDevicesForRouterWithComp<TComp>(router.Value, RouterLookupRange, originUid);
            var fallbackResult = new List<Entity<TComp>>(fallbackCandidates.Count);
            foreach (var candidate in fallbackCandidates)
            {
                var closest = FindClosestRouterForDevice(candidate.Owner);
                if (closest != null && closest.Value.Owner == router.Value.Owner)
                    fallbackResult.Add(candidate);
            }

            return fallbackResult;
        }

        var originComp = UnwrapComputerEntity(originUid);
        if (IsDeviceBlacklistedOnRouter(router.Value.Owner, originComp))
            return new List<Entity<TComp>>();

        var compQuery = GetEntityQuery<TComp>();
        var buckets = network.GetBucketsForCompType(typeof(TComp));
        var hasBlacklist = NetworkHasAnyBlacklist(network);
        var seen = new HashSet<EntityUid>();
        var result = new List<Entity<TComp>>();

        for (var i = 0; i < buckets.Count; i++)
        {
            var bucket = buckets[i];
            if (!_routerQuery.TryComp(bucket.RouterUid, out var bucketRouter))
                continue;

            foreach (var devUid in bucket.Devices)
            {
                if (bucket.Cache.PendingRemovalDevices.Contains(devUid))
                    continue;
                if (!seen.Add(devUid))
                    continue;
                if (!Exists(devUid) || TerminatingOrDeleted(devUid))
                    continue;
                if (!compQuery.TryComp(devUid, out var comp))
                    continue;

                var closest = FindClosestRouterForDevice(devUid);
                if (closest == null || !network.Routers.Contains(closest.Value.Owner))
                    continue;

                if (!CanConnect(closest.Value, devUid))
                    continue;

                if (hasBlacklist)
                {
                    if (!network.TryFindRoute(
                            router.Value.Owner,
                            closest.Value.Owner,
                            out _,
                            hop => IsRouterOperational(hop) &&
                                   !IsDeviceBlacklistedOnRouter(hop, originComp) &&
                                   !IsDeviceBlacklistedOnRouter(hop, devUid)))
                    {
                        continue;
                    }
                }

                result.Add((devUid, comp));
            }
        }

        return result;
    }

    public List<Entity<TComp>> GetReachableDevicesWithComp<TComp>(
        EntityUid originUid,
        NetworkConnectionCredentials credentials)
        where TComp : IComponent
    {
        var all = GetReachableDevicesWithComp<TComp>(originUid);
        var filtered = new List<Entity<TComp>>(all.Count);
        foreach (var dev in all)
        {
            if (HasDeviceAccess(dev.Owner, credentials))
                filtered.Add(dev);
        }

        return filtered;
    }

    public List<EntityUid> GetReachableDevicesByTag(EntityUid originUid, string groupingTag)
    {
        var result = new List<EntityUid>();
        if (string.IsNullOrWhiteSpace(groupingTag))
            return result;

        var router = FindNearestRouter(originUid);
        if (router == null)
            return result;

        if (IsUsingDebugFallbackRouter(router.Value))
        {
            foreach (var (devUid, _) in GetCachedDevicesForRouterWithComp<TransformComponent>(router.Value, RouterLookupRange, originUid))
            {
                if (GetDeviceGroupingTags(devUid).Any(t => t.Equals(groupingTag, StringComparison.OrdinalIgnoreCase)))
                    result.Add(devUid);
            }
            return result;
        }

        var network = GetRouterNetwork(router.Value.Owner);
        if (network == null)
        {
            var cache = EnsureComp<RouterDeviceCacheComponent>(router.Value.Owner);
            if (!cache.CacheInitialized)
                RebuildRouterDeviceCache(router.Value.Owner);

            if (!cache.CachedDevicesByTag.TryGetValue(groupingTag, out var tagged))
                return result;

            foreach (var devUid in tagged)
            {
                if (cache.PendingRemovalDevices.Contains(devUid) || !Exists(devUid) || TerminatingOrDeleted(devUid))
                    continue;
                if (!CanConnect(router.Value, devUid))
                    continue;

                var closest = FindClosestRouterForDevice(devUid);
                if (closest != null && closest.Value.Owner == router.Value.Owner)
                    result.Add(devUid);
            }

            return result;
        }

        var originComp = UnwrapComputerEntity(originUid);
        if (IsDeviceBlacklistedOnRouter(router.Value.Owner, originComp))
            return result;

        var hasBlacklist = NetworkHasAnyBlacklist(network);
        var seen = new HashSet<EntityUid>();

        for (var i = 0; i < network.TagBuckets.Count; i++)
        {
            var bucket = network.TagBuckets[i];
            if (!bucket.DevicesByTag.TryGetValue(groupingTag, out var tagged))
                continue;

            foreach (var devUid in tagged)
            {
                if (bucket.Cache.PendingRemovalDevices.Contains(devUid) || !seen.Add(devUid))
                    continue;
                if (!Exists(devUid) || TerminatingOrDeleted(devUid))
                    continue;

                var closest = FindClosestRouterForDevice(devUid);
                if (closest == null || !network.Routers.Contains(closest.Value.Owner))
                    continue;

                if (!CanConnect(closest.Value, devUid))
                    continue;

                if (hasBlacklist)
                {
                    if (!network.TryFindRoute(
                            router.Value.Owner,
                            closest.Value.Owner,
                            out _,
                            hop => IsRouterOperational(hop) &&
                                   !IsDeviceBlacklistedOnRouter(hop, originComp) &&
                                   !IsDeviceBlacklistedOnRouter(hop, devUid)))
                    {
                        continue;
                    }
                }

                result.Add(devUid);
            }
        }

        return result;
    }

    public List<Entity<TComp>> GetReachableDevicesByTagWithComp<TComp>(EntityUid originUid, string groupingTag)
        where TComp : IComponent
    {
        var result = new List<Entity<TComp>>();
        foreach (var devUid in GetReachableDevicesByTag(originUid, groupingTag))
        {
            if (TryComp<TComp>(devUid, out var comp))
                result.Add((devUid, comp));
        }

        return result;
    }

    public List<Entity<TComp>> GetReachableDevicesByTagWithComp<TComp>(
        EntityUid originUid,
        string groupingTag,
        NetworkConnectionCredentials credentials)
        where TComp : IComponent
    {
        var result = new List<Entity<TComp>>();
        foreach (var devUid in GetReachableDevicesByTag(originUid, groupingTag))
        {
            if (TryComp<TComp>(devUid, out var comp) && HasDeviceAccess(devUid, credentials))
                result.Add((devUid, comp));
        }

        return result;
    }

    public List<Entity<TComp>> GetReachableDevicesByTagWithComp<TComp>(
        EntityUid originUid,
        string groupingTag,
        AccessCodesVirtualFile accessFile)
        where TComp : IComponent
    {
        return GetReachableDevicesByTagWithComp<TComp>(originUid, groupingTag, new NetworkConnectionCredentials { AccessFile = accessFile });
    }

    public List<Entity<TComp>> GetReachableDevicesByTagWithComp<TComp>(
        EntityUid originUid,
        string groupingTag,
        EntityUid idCardUid)
        where TComp : IComponent
    {
        return GetReachableDevicesByTagWithComp<TComp>(originUid, groupingTag, new NetworkConnectionCredentials { IdCardUid = idCardUid });
    }

    public List<Entity<TComp>> GetReachableDevicesByTagWithComp<TComp>(
        EntityUid originUid,
        string groupingTag,
        IReadOnlyCollection<ProtoId<AccessLevelPrototype>> accessTags)
        where TComp : IComponent
    {
        return GetReachableDevicesByTagWithComp<TComp>(originUid, groupingTag, new NetworkConnectionCredentials { AccessTags = accessTags });
    }

    public bool HasDeviceAccess(EntityUid deviceUid, NetworkConnectionCredentials credentials)
    {
        if (!Exists(deviceUid) || TerminatingOrDeleted(deviceUid))
            return false;

        var heldTags = CollectCredentialTags(credentials);
        if (credentials.IncludeSystemAdmin && heldTags.Contains(SystemAdminAccess))
            return true;

        var compUid = UnwrapComputerEntity(deviceUid);
        if (_computerQuery.TryComp(compUid, out var targetComp) && targetComp.RequiredAccessTags.Count > 0)
        {
            if (targetComp.RequiredAccessTags.Any(t => heldTags.Contains(t)))
                return true;
        }

        if (_netDeviceQuery.TryComp(deviceUid, out var netDev) && netDev.RequiredAccess.Count > 0)
        {
            return netDev.RequiredAccess.Any(t => heldTags.Contains(t));
        }

        if (_accessReaderQuery.TryComp(deviceUid, out var reader) && reader.AccessLists.Count > 0)
        {
            if (credentials.IdCardUid is { Valid: true } cardUid && Exists(cardUid) &&
                _accessReader.IsAllowed(cardUid, deviceUid, reader))
            {
                return true;
            }

            return _accessReader.IsAllowed(heldTags, Array.Empty<StationRecordKey>(), deviceUid, reader);
        }

        if (_computerQuery.TryComp(compUid, out var cComp) && cComp.RequiredAccessTags.Count > 0)
            return false;

        return true;
    }

    private HashSet<ProtoId<AccessLevelPrototype>> CollectCredentialTags(NetworkConnectionCredentials credentials)
    {
        var tags = new HashSet<ProtoId<AccessLevelPrototype>>();

        if (credentials.AccessTags != null)
        {
            foreach (var tag in credentials.AccessTags)
                tags.Add(tag);
        }

        if (credentials.AccessFile is { IsEncrypted: false } accFile)
        {
            foreach (var tag in accFile.AccessTags)
                tags.Add(tag);
        }

        if (credentials.IdCardUid is { Valid: true } cardUid && Exists(cardUid))
        {
            foreach (var tag in _accessReader.FindAccessTags(cardUid))
                tags.Add(tag);
        }

        return tags;
    }

    private List<Entity<ComputerNetworkCardComponent>> GetInstalledNetworkCards(EntityUid compUid)
    {
        var cards = new List<Entity<ComputerNetworkCardComponent>>();
        if (!Exists(compUid) || !TryComp<ContainerManagerComponent>(compUid, out var manager))
            return cards;

        foreach (var container in manager.Containers.Values)
        {
            foreach (var ent in container.ContainedEntities)
            {
                if (_nicQuery.TryComp(ent, out var nic))
                    cards.Add((ent, nic));
            }
        }

        return cards;
    }

    private bool IsConnectionTypeAllowed(EntityUid endpointUid, NetworkConnectionType connectionType, bool outbound)
    {
        var compUid = UnwrapComputerEntity(endpointUid);
        if (_computerQuery.HasComp(compUid))
        {
            var cards = GetInstalledNetworkCards(compUid);
            if (cards.Count > 0)
            {
                var anyAllowed = false;
                foreach (var card in cards)
                {
                    var policy = outbound ? card.Comp.AllowedOutboundConnections : card.Comp.AllowedInboundConnections;
                    if (policy.Count == 0 || policy.Contains(connectionType))
                    {
                        anyAllowed = true;
                        break;
                    }
                }

                if (!anyAllowed)
                    return false;
            }
        }

        if (_netDeviceQuery.TryComp(endpointUid, out var netDev))
        {
            var policy = outbound ? netDev.AllowedOutboundConnections : netDev.AllowedInboundConnections;
            if (policy.Count > 0 && !policy.Contains(connectionType))
                return false;
        }

        return true;
    }

    public bool AttemptConnection(
        EntityUid sourceUid,
        EntityUid targetUid,
        NetworkConnectionType connectionType,
        NetworkConnectionCredentials credentials,
        out string connectionId,
        out Entity<NetworkRouterComponent>? sharedRouter,
        out string error,
        bool registerPersistentConnection = true)
    {
        return AttemptConnection(
            sourceUid,
            targetUid,
            connectionType,
            credentials,
            out connectionId,
            out sharedRouter,
            out _,
            out error,
            registerPersistentConnection);
    }

    public bool AttemptConnection(
        EntityUid sourceUid,
        EntityUid targetUid,
        NetworkConnectionType connectionType,
        NetworkConnectionCredentials credentials,
        out string connectionId,
        out Entity<NetworkRouterComponent>? sharedRouter,
        out RouterRoute? route,
        out string error,
        bool registerPersistentConnection = true)
    {
        connectionId = string.Empty;
        sharedRouter = null;
        route = null;
        error = string.Empty;

        var sComp = UnwrapComputerEntity(sourceUid);
        var tComp = UnwrapComputerEntity(targetUid);

        if (!CanConnect(sourceUid, targetUid, out sharedRouter, out route, out error) || sharedRouter == null || route == null)
            return false;

        if (!IsConnectionTypeAllowed(sourceUid, connectionType, outbound: true))
        {
            error = $"Outbound {connectionType} connections are disabled on this network adapter.";
            return false;
        }

        if (!IsConnectionTypeAllowed(targetUid, connectionType, outbound: false))
        {
            error = $"Target device does not permit inbound {connectionType} connections.";
            return false;
        }

        if (_computerQuery.TryComp(tComp, out var targetComp))
        {
            var isDataServer = _dataServer.TryGetDataServer(tComp, out _);

            if (!credentials.AllowPublicRead && !_computer.IsRemoteControlAllowed(tComp, targetComp))
            {
                error = "Remote control is disabled on target device.";
                return false;
            }

            if (connectionType != NetworkConnectionType.DeviceControl && _computer.IsHostLocked(tComp, targetComp))
            {
                error = "Target host machine is physically locked.";
                return false;
            }

            var authed = false;

            if (isDataServer && !credentials.AllowPublicRead)
            {
                if (!_dataServer.CanAuthenticateRemotely(tComp))
                {
                    error = "Target data server does not accept remote authentication.";
                    return false;
                }

                if (Exists(sComp) && _dataServer.IsClientAuthenticatedToServer(sComp, tComp))
                    authed = true;
            }

            if (!authed && credentials.AllowPublicRead)
                authed = true;

            if (!authed && OxydComputerSystem.HasSoftwareLockConfigured(targetComp))
            {
                var tokenMatches =
                    (!string.IsNullOrEmpty(targetComp.SshPassword) && string.Equals(credentials.AuthToken, targetComp.SshPassword, StringComparison.Ordinal)) ||
                    (!string.IsNullOrEmpty(targetComp.LockPassword) && string.Equals(credentials.AuthToken, targetComp.LockPassword, StringComparison.Ordinal)) ||
                    (!string.IsNullOrEmpty(targetComp.LockKeySecret) && string.Equals(credentials.AuthToken, targetComp.LockKeySecret, StringComparison.Ordinal));

                if (tokenMatches)
                {
                    if (isDataServer &&
                        !credentials.AllowPublicRead &&
                        _dataServer.TryGetDataServer(tComp, out var dsEnt) &&
                        !dsEnt.Comp.AllowRemoteAuth)
                    {
                        var hasSysAdmin = (Exists(sComp) && _dataServer.HasSystemAdminAccess(sComp, credentials.Actor)) ||
                                          CollectCredentialTags(credentials).Contains("SystemAdmin");
                        if (!hasSysAdmin)
                        {
                            error = "Access denied: target data server requires System Administrator ID + password.";
                            return false;
                        }
                    }

                    authed = true;
                }
                else
                {
                    error = "Authentication failed: invalid password or access key.";
                    return false;
                }
            }

            if (!authed && credentials.RequirePassword && targetComp.RemoteLocked)
            {
                var heldTags = CollectCredentialTags(credentials);
                if (targetComp.RemoteAccessTags.Count > 0 && targetComp.RemoteAccessTags.Any(t => heldTags.Contains(t)))
                    authed = true;
                else
                {
                    error = "Access denied: target device requires remote authorization.";
                    return false;
                }
            }

            if (!authed && isDataServer)
            {
                if (!Exists(sComp) || !_dataServer.IsClientAuthenticatedToServer(sComp, tComp))
                {
                    error = "Access denied: client session not authenticated to data server.";
                    return false;
                }
                authed = true;
            }

            if (!authed && connectionType == NetworkConnectionType.DeviceControl && !HasDeviceAccess(targetUid, credentials))
            {
                error = "Access denied: insufficient clearance for target device.";
                return false;
            }
        }
        else
        {
            if (!HasDeviceAccess(targetUid, credentials))
            {
                error = "Access denied: insufficient access clearance for target device.";
                return false;
            }
        }

        var srcGuid = EnsureDeviceGuid(sComp);
        var dstGuid = EnsureDeviceGuid(targetUid);
        var protoTag = connectionType.ToProtocolTag();
        var connId = $"{protoTag}-{srcGuid}-{dstGuid}";
        connectionId = connId;

        RegisterDeviceOnRouter(sharedRouter.Value, srcGuid);
        if (_computerQuery.HasComp(tComp))
        {
            if (route.EndRouter != sharedRouter.Value.Owner && _routerQuery.TryComp(route.EndRouter, out var endRouterComp))
                RegisterDeviceOnRouter((route.EndRouter, endRouterComp), dstGuid);
            else
                RegisterDeviceOnRouter(sharedRouter.Value, dstGuid);
        }

        if (registerPersistentConnection)
        {
            var desc = string.IsNullOrWhiteSpace(credentials.Description)
                ? $"{protoTag}: {MetaData(targetUid).EntityName}"
                : credentials.Description;

            RegisterRoutedConnection(
                connId,
                sComp,
                targetUid,
                srcGuid,
                dstGuid,
                connectionType,
                desc,
                route,
                credentials.InitiatorProgramUid,
                protoTag);
        }

        return true;
    }

    public Entity<NetworkRouterComponent>? FindNearestRouter(EntityUid origin)
    {
        var carrier = GetCarrierEntity(origin);
        var originCoords = _transform.GetMapCoordinates(carrier);
        Entity<NetworkRouterComponent>? best = null;
        var bestDist = float.MaxValue;

        if (originCoords.MapId != MapId.Nullspace)
        {
            var compUid = UnwrapComputerEntity(origin);
            _computerQuery.TryComp(compUid, out var oxyd);

            foreach (var rEnt in GetRoutersCoveringEntity(origin))
            {
                if (IsDeviceBlacklistedOnRouter(rEnt.Owner, origin))
                    continue;

                if (oxyd != null && !CanRouterAcceptCredentials(rEnt, oxyd))
                    continue;

                var dist = (_transform.GetMapCoordinates(rEnt.Owner).Position - originCoords.Position).LengthSquared();
                if (dist < bestDist)
                {
                    bestDist = dist;
                    best = rEnt;
                }
            }
        }

#if DEBUG
        if (best == null &&
            !_flushingEntities &&
            !_ensuringDebugRouter &&
            LifeStage(origin) == EntityLifeStage.MapInitialized &&
            !TerminatingOrDeleted(origin) &&
            (_debugFallbackQuery.HasComp(origin) || !HasOperationalRealCentralServer()) &&
            TryEnsureDebugGlobalRouter(out var debugRouter))
        {
            return debugRouter;
        }
#endif

        return best;
    }

    private Entity<NetworkRouterComponent>? FindActiveRouter(EntityUid origin)
    {
        if (TryComp<OxydComputerComponent>(origin, out var oxyd) && oxyd.HostMachine is { } hm && TryComp<NetworkRouterComponent>(hm, out var hmRouter))
            return (hm, hmRouter);

        return FindNearestRouter(origin);
    }

    public bool IsRouterOperational(EntityUid routerHostOrComp)
    {
#if DEBUG
        if (routerHostOrComp == _debugRouter || _debugFallbackQuery.HasComp(routerHostOrComp))
            return true;
#endif
        if (_routerQuery.TryComp(routerHostOrComp, out var rComp) && !rComp.IsMobileRouter)
        {
            if (!_xformQuery.TryComp(routerHostOrComp, out var rXform) || !rXform.Anchored)
                return false;

            if (!rComp.AllowCrossGridAndSpace && rXform.GridUid is not { Valid: true })
                return false;
        }

        if (TryComp<Content.Server.Power.Components.ApcPowerReceiverComponent>(routerHostOrComp, out var apc) && !apc.Powered)
            return false;

        var routerComp = UnwrapComputerEntity(routerHostOrComp);
        if (_computerQuery.TryComp(routerComp, out var comp))
        {
            if (comp.NetworkWireCut || comp.PowerWireCut || comp.NetworkDisconnected)
                return false;

            if (_statsQuery.TryComp(routerComp, out var stats) && !stats.HasNetworkCard)
                return false;
        }

        return true;
    }

    public bool IsNetworkConnected(EntityUid uid)
    {
        var compUid = UnwrapComputerEntity(uid);
        if (!HasActiveNetworkCard(compUid))
            return false;

        var router = FindNearestRouter(compUid);
        if (router == null)
            return false;

        var guid = EnsureDeviceGuid(compUid);
        if (router.Value.Comp.BlacklistedGuids.Contains(guid))
            return false;

        RegisterDeviceOnRouter(router.Value, guid);
        return true;
    }

    public bool IsGuidBlacklisted(EntityUid contextUid, string guid)
    {
        var router = FindNearestRouter(contextUid);
        return router != null && router.Value.Comp.BlacklistedGuids.Contains(guid.Trim().ToUpperInvariant());
    }

    public bool IsUniqueNetworkService(string serviceId)
    {
        if (string.IsNullOrWhiteSpace(serviceId))
            return false;

        if (_proto.TryIndex<ServerServicePrototype>(serviceId, out var svcProto))
            return svcProto.UniqueInNetwork;

        foreach (var proto in _proto.EnumeratePrototypes<ServerServicePrototype>())
        {
            if (string.Equals(proto.ID, serviceId, StringComparison.OrdinalIgnoreCase))
                return proto.UniqueInNetwork;
        }

        return false;
    }

    public bool HasOtherServerWithServiceOnNetwork(EntityUid serverUid, string serviceId, out EntityUid existingServerUid)
    {
        existingServerUid = EntityUid.Invalid;
        if (string.IsNullOrWhiteSpace(serviceId))
            return false;

        var selfComp = UnwrapComputerEntity(serverUid);
        foreach (var (uid, _) in GetReachableDevicesByTagWithComp<DataServerComponent>(serverUid, serviceId))
        {
            if (uid == serverUid || UnwrapComputerEntity(uid) == selfComp)
                continue;

            if (_debugFallbackQuery.HasComp(uid) || TerminatingOrDeleted(uid))
                continue;

            existingServerUid = uid;
            return true;
        }

        return false;
    }

    private static bool TryGetDnsRecordCaseInsensitive(Dictionary<string, string> records, string key, out string value)
    {
        if (records.TryGetValue(key, out value!))
            return true;

        foreach (var (k, v) in records)
        {
            if (k.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                value = v;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static void SetDnsRecordCaseInsensitive(Dictionary<string, string> records, string key, string value)
    {
        RemoveDnsRecordCaseInsensitive(records, key);
        records[key] = value;
    }

    private static void RemoveDnsRecordCaseInsensitive(Dictionary<string, string> records, string key)
    {
        if (records.Remove(key))
            return;

        string? matched = null;
        foreach (var existingKey in records.Keys)
        {
            if (existingKey.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                matched = existingKey;
                break;
            }
        }

        if (matched != null)
            records.Remove(matched);
    }

    private bool IsDnsKeyRemovedInNetwork(Entity<NetworkRouterComponent> originRouter, RouterNetwork? network, string loweredKey)
    {
        if (network == null)
            return originRouter.Comp.RemovedDnsKeys.Contains(loweredKey);

        foreach (var rUid in network.Routers)
        {
            if (_routerQuery.TryComp(rUid, out var rComp) && rComp.RemovedDnsKeys.Contains(loweredKey))
                return true;
        }

        return false;
    }

    private bool HasDnsMappingConflictInNetwork(
        Entity<NetworkRouterComponent> router,
        string dnsKey,
        string targetGuid,
        out string conflictGuid)
    {
        conflictGuid = string.Empty;
        var network = GetRouterNetwork(router.Owner);

        if (network != null)
        {
            foreach (var rUid in network.Routers)
            {
                if (_routerQuery.TryComp(rUid, out var rComp) &&
                    TryGetDnsRecordCaseInsensitive(rComp.DnsRecords, dnsKey, out var existingGuid) &&
                    !string.Equals(existingGuid, targetGuid, StringComparison.OrdinalIgnoreCase))
                {
                    conflictGuid = existingGuid;
                    return true;
                }
            }
        }
        else if (TryGetDnsRecordCaseInsensitive(router.Comp.DnsRecords, dnsKey, out var existingGuid) &&
                 !string.Equals(existingGuid, targetGuid, StringComparison.OrdinalIgnoreCase))
        {
            conflictGuid = existingGuid;
            return true;
        }

        foreach (var (srvUid, _) in GetReachableDevicesByTagWithComp<DataServerComponent>(router.Owner, dnsKey))
        {
            if (_debugFallbackQuery.HasComp(srvUid) || TerminatingOrDeleted(srvUid))
                continue;

            var srvGuid = EnsureDeviceGuid(UnwrapComputerEntity(srvUid));
            if (!string.Equals(srvGuid, targetGuid, StringComparison.OrdinalIgnoreCase))
            {
                conflictGuid = srvGuid;
                return true;
            }
        }

        return false;
    }

    private void SyncMergedDnsRecordsOnNetwork(RouterNetwork network)
    {
        if (network.Routers.Count <= 1)
            return;

        var mergedRemoved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mergedRecords = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rUid in network.Routers)
        {
            if (!_routerQuery.TryComp(rUid, out var rComp))
                continue;

            foreach (var rmKey in rComp.RemovedDnsKeys)
                mergedRemoved.Add(rmKey.ToLowerInvariant());
        }

        foreach (var rUid in network.Routers)
        {
            if (!_routerQuery.TryComp(rUid, out var rComp))
                continue;

            foreach (var (k, v) in rComp.DnsRecords)
            {
                if (mergedRemoved.Contains(k.ToLowerInvariant()))
                    continue;

                mergedRecords.TryAdd(k, v);
            }
        }

        foreach (var rUid in network.Routers)
        {
            if (!_routerQuery.TryComp(rUid, out var rComp))
                continue;

            rComp.RemovedDnsKeys.Clear();
            foreach (var rmKey in mergedRemoved)
                rComp.RemovedDnsKeys.Add(rmKey);

            rComp.DnsRecords.Clear();
            foreach (var (k, v) in mergedRecords)
                rComp.DnsRecords[k] = v;

            Dirty(rUid, rComp);
        }
    }

    private void SyncSharedDnsAcrossNetwork(Entity<NetworkRouterComponent> sourceRouter, RouterNetwork? network)
    {
        if (network == null || network.Routers.Count <= 1)
            return;

        foreach (var rUid in network.Routers)
        {
            if (rUid == sourceRouter.Owner || !_routerQuery.TryComp(rUid, out var rComp))
                continue;

            rComp.RemovedDnsKeys.Clear();
            foreach (var rmKey in sourceRouter.Comp.RemovedDnsKeys)
                rComp.RemovedDnsKeys.Add(rmKey);

            rComp.DnsRecords.Clear();
            foreach (var (k, v) in sourceRouter.Comp.DnsRecords)
                rComp.DnsRecords[k] = v;

            Dirty(rUid, rComp);
        }
    }

    public string? ResolveDns(EntityUid origin, string serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
            return null;

        if (!_routerQuery.HasComp(origin) && !HasActiveNetworkCard(origin))
            return null;

        var router = FindNearestRouter(origin);
        if (router == null)
            return null;

        var trimmed = serviceName.Trim();
        var lowered = trimmed.ToLowerInvariant();
        var network = GetRouterNetwork(router.Value.Owner);

        if (IsDnsKeyRemovedInNetwork(router.Value, network, lowered))
            return null;

        // Check explicit DnsRecords on the router (and synced network) first.
        if (router.Value.Comp.DnsRecords.TryGetValue(lowered, out var explicitGuid) &&
            !string.IsNullOrWhiteSpace(explicitGuid) &&
            TryFindDeviceByGuid(explicitGuid, out var explicitDev) &&
            CanConnect(origin, explicitDev, out _, out _, out _))
        {
            return explicitGuid;
        }

        // Tag-based lookup across the current network (RouterNetwork.TagBuckets).
        // Returns a matching device/server GUID (preferring non-fallback devices; if multiple exist, returns one).
        string? fallbackGuid = null;
        foreach (var devUid in GetReachableDevicesByTag(origin, trimmed))
        {
            var guid = EnsureDeviceGuid(UnwrapComputerEntity(devUid));
            if (IsUsingDebugFallbackRouter(router.Value) || !_debugFallbackQuery.HasComp(devUid))
                return guid;

            fallbackGuid ??= guid;
        }

        return fallbackGuid;
    }

    public void RegisterDeviceOnRouter(Entity<NetworkRouterComponent> router, string guid)
    {
        var clean = guid.Trim().ToUpperInvariant();
        if (!string.IsNullOrEmpty(clean) && !router.Comp.ConnectedDevices.Contains(clean))
        {
            router.Comp.ConnectedDevices.Add(clean);
            Dirty(router);
        }
    }

    public void RefreshRouterDevices(Entity<NetworkRouterComponent> router)
    {
#if DEBUG
        EnsureDebugServerIfNeeded(router.Owner);
#endif

        router.Comp.ConnectedDevices.Clear();

        void TryRegisterEndpoint(EntityUid epCompUid)
        {
            if (!Exists(epCompUid) || TerminatingOrDeleted(epCompUid) || !HasActiveNetworkCard(epCompUid))
                return;

            var guid = EnsureDeviceGuid(epCompUid);
            if (!router.Comp.ConnectedDevices.Contains(guid))
                router.Comp.ConnectedDevices.Add(guid);
        }

        if (_regRouterQuery.TryComp(router.Owner, out var reg))
        {
            foreach (var (gridUid, chunkIdx) in reg.Chunks)
            {
                if (!_chunkEntities.TryGetChunk(gridUid, chunkIdx, out var chunkEnt) ||
                    !_netChunkQuery.TryComp(chunkEnt.Value.Owner, out var netChunk))
                {
                    continue;
                }

                foreach (var epUid in netChunk.StaticDevices)
                {
                    if (_computerQuery.HasComp(epUid))
                        TryRegisterEndpoint(epUid);
                }
            }
        }

        var mobileQuery = EntityQueryEnumerator<ActiveMobileNetworkEndpointComponent, OxydComputerComponent>();
        while (mobileQuery.MoveNext(out var mobileCompUid, out var mobile, out _))
        {
            if (mobile.LastRouter == router.Owner || FindNearestRouter(mobileCompUid)?.Owner == router.Owner)
                TryRegisterEndpoint(mobileCompUid);
        }

        foreach (var (sUid, _) in GetReachableDevicesWithComp<DataServerComponent>(router.Owner))
        {
            var sComp = UnwrapComputerEntity(sUid);
            if (!HasActiveNetworkCard(sComp))
                continue;

            var guid = EnsureDeviceGuid(sComp);
            if (!router.Comp.ConnectedDevices.Contains(guid))
                router.Comp.ConnectedDevices.Add(guid);
        }

        Dirty(router);
    }

    public bool AreEndpointsConnected(
        EntityUid sourceUid,
        EntityUid targetUid,
        out Entity<NetworkRouterComponent>? sharedRouter,
        out string error)
    {
        return AreEndpointsConnected(sourceUid, targetUid, out sharedRouter, out _, out error);
    }

    public bool AreEndpointsConnected(
        EntityUid sourceUid,
        EntityUid targetUid,
        out Entity<NetworkRouterComponent>? sharedRouter,
        out RouterRoute? route,
        out string error)
    {
        sharedRouter = null;
        route = null;
        error = string.Empty;

        var sComp = UnwrapComputerEntity(sourceUid);
        var tComp = UnwrapComputerEntity(targetUid);

        if (!Exists(sComp) || TerminatingOrDeleted(sComp))
        {
            error = "Source computer offline.";
            return false;
        }

        if (!Exists(tComp) || TerminatingOrDeleted(tComp))
        {
            error = "Target device offline.";
            return false;
        }

        if (!HasActiveNetworkCard(sComp))
        {
            error = "No active network card installed on this computer.";
            return false;
        }

        if (!HasActiveNetworkCard(tComp))
        {
            error = "Target device has no active network connection.";
            return false;
        }

        if (_computerQuery.TryComp(tComp, out var tOxyd) &&
            (!tOxyd.IsBooted || tOxyd.PowerWireCut || tOxyd.NetworkWireCut || (tOxyd.RequirePowerToBoot && !tOxyd.IsPowered)))
        {
            error = "Target device is powered off or disconnected.";
            return false;
        }

        var sRouter = FindNearestRouter(sComp);
        var tRouter = _debugFallbackQuery.HasComp(tComp) ? sRouter ?? FindNearestRouter(tComp) : FindNearestRouter(tComp);
        if (sRouter == null)
        {
            error = "No operational station network router reachable from this computer.";
            return false;
        }

        if (tRouter == null)
        {
            error = "Target device is not connected to an operational station network router.";
            return false;
        }

        var sGuid = EnsureDeviceGuid(sComp);
        var tGuid = EnsureDeviceGuid(tComp);

        var isDebug = _debugFallbackQuery.HasComp(sComp) ||
                      _debugFallbackQuery.HasComp(tComp) ||
                      IsUsingDebugFallbackRouter(sRouter.Value);

        if (isDebug || sRouter.Value.Owner == tRouter.Value.Owner)
        {
            if (sRouter.Value.Comp.BlacklistedGuids.Contains(sGuid) || sRouter.Value.Comp.BlacklistedGuids.Contains(tGuid))
            {
                error = "Device GUID is blacklisted on the station network router.";
                return false;
            }

            var singleNet = isDebug ? null : GetRouterNetwork(sRouter.Value.Owner);
            route = new RouterRoute(singleNet?.NetworkId ?? 0, new[] { sRouter.Value.Owner });
            RegisterDeviceOnRouter(sRouter.Value, sGuid);
            RegisterDeviceOnRouter(sRouter.Value, tGuid);
            sharedRouter = sRouter;
            return true;
        }

        if (sRouter.Value.Comp.BlacklistedGuids.Contains(sGuid) ||
            sRouter.Value.Comp.BlacklistedGuids.Contains(tGuid) ||
            tRouter.Value.Comp.BlacklistedGuids.Contains(sGuid) ||
            tRouter.Value.Comp.BlacklistedGuids.Contains(tGuid))
        {
            error = "Device GUID is blacklisted on the station network router.";
            return false;
        }

        var network = GetRouterNetwork(sRouter.Value.Owner);
        if (network == null || !network.Routers.Contains(tRouter.Value.Owner))
        {
            error = "Target device is on a different network router.";
            return false;
        }

        if (!network.TryFindRoute(
                sRouter.Value.Owner,
                tRouter.Value.Owner,
                out route,
                hop => IsRouterOperational(hop) &&
                       !IsGuidBlacklistedOnRouter(hop, sGuid) &&
                       !IsGuidBlacklistedOnRouter(hop, tGuid)))
        {
            error = "Device GUID is blacklisted on an intermediate station network router.";
            return false;
        }

        RegisterDeviceOnRouter(sRouter.Value, sGuid);
        RegisterDeviceOnRouter(tRouter.Value, tGuid);
        sharedRouter = sRouter;
        return true;
    }

    public bool RecordAndValidatePacket(EntityUid sender, EntityUid target, NetworkDataPacket packet)
    {
        var sComp = UnwrapComputerEntity(sender);
        var tComp = UnwrapComputerEntity(target);

        if (!AreEndpointsConnected(sComp, tComp, out var router, out var route, out _) || router == null)
            return false;

        var transferBps = _bandwidth.GetEffectiveTransferRateBps(sComp, tComp, router.Value.Owner, routeHops: route?.Hops);
        if (transferBps <= 0)
            return false;

        _bandwidth.RecordDataTransmitted(sComp, packet.ByteSize, isUpload: true);
        _bandwidth.RecordDataTransmitted(tComp, packet.ByteSize, isUpload: false);
        _bandwidth.StorePacket(sComp, packet);
        _bandwidth.StorePacket(tComp, packet);
        if (route is { HopCount: > 1 })
        {
            foreach (var hopUid in route.Hops)
            {
                if (_routerQuery.TryComp(hopUid, out var hopRouter))
                    _bandwidth.LogPacketToSpecificRouter((hopUid, hopRouter), packet);
            }
        }
        else
        {
            _bandwidth.LogPacketToSpecificRouter(router.Value, packet);
        }

        RefreshAllPacketSniffers();
        return true;
    }

    public void AttachEndpointConnectionRecords(
        string connectionId,
        EntityUid sourceUid,
        EntityUid targetUid,
        EntityUid routerUid,
        NetworkConnectionType connectionType,
        string description,
        EntityUid? programUid = null,
        EntityUid? endRouterUid = null,
        IReadOnlyList<EntityUid>? routeHops = null)
    {
        var targetRouterUid = endRouterUid ?? routerUid;

        void AddRecord(EntityUid localUid, EntityUid peerUid, EntityUid localRouterUid, EntityUid peerRouterUid, bool isInitiator)
        {
            if (!Exists(localUid) || TerminatingOrDeleted(localUid))
                return;

            var comp = EnsureComp<ActiveNetworkConnectionsComponent>(localUid);
            comp.Connections.RemoveAll(c => string.Equals(c.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase));
            comp.Connections.Add(new ActiveNetworkConnectionEndpointRecord
            {
                ConnectionId = connectionId,
                LocalUid = localUid,
                PeerUid = peerUid,
                RouterUid = localRouterUid,
                PeerRouterUid = peerRouterUid,
                RouteHops = routeHops,
                ConnectionType = connectionType,
                Description = description,
                ProgramUid = programUid,
                IsInitiator = isInitiator
            });
        }

        AddRecord(sourceUid, targetUid, routerUid, targetRouterUid, isInitiator: true);
        if (targetUid != sourceUid)
            AddRecord(targetUid, sourceUid, targetRouterUid, routerUid, isInitiator: false);
    }

    public void RegisterRoutedConnection(
        string connectionId,
        EntityUid sourceUid,
        EntityUid targetUid,
        string sourceGuid,
        string targetGuid,
        NetworkConnectionType connectionType,
        string description,
        RouterRoute route,
        EntityUid? programUid = null,
        string? connectionTypeTag = null)
    {
        var protoTag = string.IsNullOrWhiteSpace(connectionTypeTag) ? connectionType.ToProtocolTag() : connectionTypeTag;
        var startRouterUid = route.StartRouter;
        var endRouterUid = route.EndRouter;

        // Clean up any stale transit refs if this connectionId is being re-registered on a new path.
        RemoveConnectionFromAllRouters(startRouterUid, connectionId, cancelTransfers: false, reason: string.Empty);

        void AddRouterRecord(EntityUid rUid)
        {
            if (!_routerQuery.TryComp(rUid, out var rComp))
                return;

            rComp.ActiveConnections.RemoveAll(c => string.Equals(c.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase));
            rComp.ActiveConnections.Add(new ActiveNetworkConnectionRecord
            {
                ConnectionId = connectionId,
                SourceGuid = sourceGuid,
                TargetGuid = targetGuid,
                ConnectionType = protoTag,
                Description = description
            });
            Dirty(rUid, rComp);
        }

        // Startpoint and endpoint routers keep the standard ActiveConnections framework.
        AddRouterRecord(startRouterUid);
        if (endRouterUid != startRouterUid)
            AddRouterRecord(endRouterUid);

        RefreshAllRouterProgramUis();

        // For cross-router routes, attach a shared lightweight ref on all hops.
        // Middle-man routers strictly between start and end ONLY hold this ref (not ActiveConnections).
        if (route.IsCrossRouter)
        {
            var routeRef = new RouterTransitConnectionRef
            {
                ConnectionId = connectionId,
                OwnerRouterUid = startRouterUid,
                EndRouterUid = endRouterUid,
                SourceUid = sourceUid,
                TargetUid = targetUid,
                SourceGuid = sourceGuid,
                TargetGuid = targetGuid,
                RouteHops = route.Hops
            };

            foreach (var hopUid in route.Hops)
            {
                if (!Exists(hopUid) || TerminatingOrDeleted(hopUid))
                    continue;

                var transit = EnsureComp<ActiveRouterTransitConnectionsComponent>(hopUid);
                transit.Connections[connectionId] = routeRef;
            }
        }

        AttachEndpointConnectionRecords(
            connectionId,
            sourceUid,
            targetUid,
            startRouterUid,
            connectionType,
            description,
            programUid,
            endRouterUid,
            route.Hops);
    }

    public void UpdateRoutedConnectionDescription(EntityUid routerUid, string connectionId, string newDescription)
    {
        var routers = CollectRoutersForConnection(routerUid, connectionId, out _);
        foreach (var rUid in routers)
        {
            if (!_routerQuery.TryComp(rUid, out var rComp))
                continue;

            for (var i = 0; i < rComp.ActiveConnections.Count; i++)
            {
                if (string.Equals(rComp.ActiveConnections[i].ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase))
                {
                    rComp.ActiveConnections[i].Description = newDescription;
                    Dirty(rUid, rComp);
                    break;
                }
            }
        }
    }

    public void RemoveRoutedConnectionState(EntityUid routerUid, string connectionId, EntityUid sourceUid, EntityUid targetUid)
    {
        RemoveConnectionFromAllRouters(routerUid, connectionId, cancelTransfers: false, reason: string.Empty);
        DetachEndpointConnectionRecords(connectionId, sourceUid, targetUid);
    }

    private HashSet<EntityUid> CollectRoutersForConnection(
        EntityUid hintRouterUid,
        string connectionId,
        out RouterTransitConnectionRef? routeRef)
    {
        routeRef = null;
        var routers = new HashSet<EntityUid>();
        if (hintRouterUid.Valid)
            routers.Add(hintRouterUid);

        if (hintRouterUid.Valid &&
            _transitConnQuery.TryComp(hintRouterUid, out var transit) &&
            transit.Connections.TryGetValue(connectionId, out var foundRef))
        {
            routeRef = foundRef;
            if (foundRef.OwnerRouterUid.Valid)
                routers.Add(foundRef.OwnerRouterUid);
            if (foundRef.EndRouterUid.Valid)
                routers.Add(foundRef.EndRouterUid);
            foreach (var hop in foundRef.RouteHops)
            {
                if (hop.Valid)
                    routers.Add(hop);
            }
        }

        return routers;
    }

    private RouterTransitConnectionRef? RemoveConnectionFromAllRouters(
        EntityUid hintRouterUid,
        string connectionId,
        bool cancelTransfers,
        string reason)
    {
        var routers = CollectRoutersForConnection(hintRouterUid, connectionId, out var routeRef);

        // Detach transit refs first to prevent any re-entrant loops during transfer cancellation.
        foreach (var rUid in routers)
        {
            if (!Exists(rUid) || !_transitConnQuery.TryComp(rUid, out var transit))
                continue;

            if (transit.Connections.Remove(connectionId) && transit.Connections.Count == 0)
                RemCompDeferred<ActiveRouterTransitConnectionsComponent>(rUid);
        }

        var anyRemoved = false;
        foreach (var rUid in routers)
        {
            if (!Exists(rUid) || !_routerQuery.TryComp(rUid, out var rComp))
                continue;

            if (cancelTransfers)
                _bandwidth.CancelRouterTransferByConnectionId((rUid, rComp), connectionId, reason);

            if (rComp.ActiveConnections.RemoveAll(c => string.Equals(c.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                Dirty(rUid, rComp);
                anyRemoved = true;
            }
        }

        if (anyRemoved)
            RefreshAllRouterProgramUis();

        return routeRef;
    }

    public void DetachEndpointConnectionRecords(string connectionId, EntityUid sourceUid, EntityUid targetUid)
    {
        void RemoveRecord(EntityUid uid)
        {
            if (!Exists(uid) || !_activeConnQuery.TryComp(uid, out var comp))
                return;

            comp.Connections.RemoveAll(c => string.Equals(c.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase));
            if (comp.Connections.Count == 0)
                RemCompDeferred<ActiveNetworkConnectionsComponent>(uid);
        }

        RemoveRecord(sourceUid);
        if (targetUid != sourceUid)
            RemoveRecord(targetUid);
    }

    public bool HasActiveConnection(EntityUid sourceUid, EntityUid targetUid, NetworkConnectionType? connectionType = null)
    {
        var sComp = UnwrapComputerEntity(sourceUid);
        if (!_activeConnQuery.TryComp(sComp, out var conns))
            return false;

        foreach (var rec in conns.Connections)
        {
            if ((rec.PeerUid == targetUid || UnwrapComputerEntity(rec.PeerUid) == UnwrapComputerEntity(targetUid)) &&
                (connectionType == null || rec.ConnectionType == connectionType.Value))
            {
                return true;
            }
        }

        return false;
    }

    public void CloseConnectionsBetween(
        EntityUid sourceUid,
        EntityUid targetUid,
        NetworkConnectionType? connectionType = null,
        string reason = "Connection closed.")
    {
        var sComp = UnwrapComputerEntity(sourceUid);
        if (!_activeConnQuery.TryComp(sComp, out var conns))
            return;

        var tComp = UnwrapComputerEntity(targetUid);
        var toClose = new List<(EntityUid RouterUid, string ConnectionId)>();
        foreach (var rec in conns.Connections)
        {
            if ((rec.PeerUid == targetUid || UnwrapComputerEntity(rec.PeerUid) == tComp) &&
                (connectionType == null || rec.ConnectionType == connectionType.Value))
            {
                toClose.Add((rec.RouterUid, rec.ConnectionId));
            }
        }

        foreach (var (routerUid, connId) in toClose)
            CloseConnection(routerUid, connId, reason);
    }

    public string RegisterActiveConnection(EntityUid origin, string sourceGuid, string targetGuid, string connectionType, string description)
    {
        var router = FindNearestRouter(origin);
        if (router == null)
            return string.Empty;

        var connId = $"{connectionType}-{sourceGuid}-{targetGuid}";
        var srcUid = UnwrapComputerEntity(origin);
        var parsedType = ParseConnectionType(connectionType);

        if (TryFindDeviceByGuid(targetGuid, out var dstUid))
        {
            if (!TryFindRoute(srcUid, dstUid, out var route, out _) || route == null)
            {
                var singleNet = IsUsingDebugFallbackRouter(router.Value) ? null : GetRouterNetwork(router.Value.Owner);
                route = new RouterRoute(singleNet?.NetworkId ?? 0, new[] { router.Value.Owner });
            }

            RegisterRoutedConnection(
                connId,
                srcUid,
                dstUid,
                sourceGuid,
                targetGuid,
                parsedType,
                description,
                route,
                connectionTypeTag: connectionType);
            return connId;
        }

        router.Value.Comp.ActiveConnections.RemoveAll(c => c.ConnectionId == connId);
        router.Value.Comp.ActiveConnections.Add(new ActiveNetworkConnectionRecord
        {
            ConnectionId = connId,
            SourceGuid = sourceGuid,
            TargetGuid = targetGuid,
            ConnectionType = connectionType,
            Description = description
        });
        Dirty(router.Value);
        RefreshAllRouterProgramUis();
        return connId;
    }

    public void UnregisterActiveConnection(EntityUid origin, string connectionId)
    {
        var sComp = UnwrapComputerEntity(origin);
        if (_activeConnQuery.TryComp(sComp, out var conns))
        {
            var match = conns.Connections.FirstOrDefault(c => string.Equals(c.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase));
            if (match != null)
            {
                RemoveRoutedConnectionState(match.RouterUid, connectionId, match.LocalUid, match.PeerUid);
                return;
            }
        }

        var router = FindNearestRouter(origin);
        if (router == null)
            return;

        RemoveConnectionFromAllRouters(router.Value.Owner, connectionId, cancelTransfers: false, reason: string.Empty);
    }

    public void CloseConnection(EntityUid routerUid, string connectionId, string reason = "Connection closed by router.")
    {
        EntityUid? singleHopSource = null;
        EntityUid? singleHopTarget = null;
        if (_routerQuery.TryComp(routerUid, out var rComp))
        {
            foreach (var rec in rComp.ActiveConnections)
            {
                if (!string.Equals(rec.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (TryFindDeviceByGuid(rec.SourceGuid, out var srcUid))
                    singleHopSource = srcUid;
                if (TryFindDeviceByGuid(rec.TargetGuid, out var dstUid))
                    singleHopTarget = dstUid;
                break;
            }
        }

        var routeRef = RemoveConnectionFromAllRouters(routerUid, connectionId, cancelTransfers: true, reason: reason);

        var notified = new List<ActiveNetworkConnectionEndpointRecord>();

        void StripFromEntity(EntityUid uid)
        {
            if (!Exists(uid) || !_activeConnQuery.TryComp(uid, out var activeConns))
                return;

            for (var i = activeConns.Connections.Count - 1; i >= 0; i--)
            {
                var rec = activeConns.Connections[i];
                if (!string.Equals(rec.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase))
                    continue;

                notified.Add(rec);
                activeConns.Connections.RemoveAt(i);
            }

            if (activeConns.Connections.Count == 0)
                RemCompDeferred<ActiveNetworkConnectionsComponent>(uid);
        }

        if (routeRef != null)
        {
            StripFromEntity(routeRef.SourceUid);
            if (routeRef.TargetUid != routeRef.SourceUid)
                StripFromEntity(routeRef.TargetUid);
        }
        else
        {
            if (singleHopSource is { Valid: true } sUid)
                StripFromEntity(sUid);
            if (singleHopTarget is { Valid: true } tUid && tUid != singleHopSource)
                StripFromEntity(tUid);
        }

        if (notified.Count == 0)
        {
            var connQuery = EntityQueryEnumerator<ActiveNetworkConnectionsComponent>();
            while (connQuery.MoveNext(out var uid, out var activeConns))
            {
                for (var i = activeConns.Connections.Count - 1; i >= 0; i--)
                {
                    var rec = activeConns.Connections[i];
                    if (!string.Equals(rec.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase))
                        continue;

                    notified.Add(rec);
                    activeConns.Connections.RemoveAt(i);
                }

                if (activeConns.Connections.Count == 0)
                    RemCompDeferred<ActiveNetworkConnectionsComponent>(uid);
            }
        }

        foreach (var rec in notified)
            NotifyEndpointConnectionClosed(rec, reason);
    }

    public void CloseAllConnectionsForEntity(EntityUid entityUid, string reason = "Endpoint disconnected.")
    {
        if (!Exists(entityUid))
            return;

        _bandwidth.CancelTransfersForEndpoint(entityUid, reason);

        if (!_activeConnQuery.TryComp(entityUid, out var conns) || conns.Connections.Count == 0)
            return;

        var snapshot = conns.Connections.ToList();
        foreach (var rec in snapshot)
        {
            var localUid = rec.LocalUid;
            var peerUid = rec.PeerUid;
            RemoveConnectionFromAllRouters(rec.RouterUid, rec.ConnectionId, cancelTransfers: true, reason: reason);
            DetachEndpointConnectionRecords(rec.ConnectionId, localUid, peerUid);

            NotifyEndpointConnectionClosed(rec, reason);
            if (peerUid != localUid)
            {
                var peerRec = new ActiveNetworkConnectionEndpointRecord
                {
                    ConnectionId = rec.ConnectionId,
                    LocalUid = peerUid,
                    PeerUid = localUid,
                    RouterUid = rec.PeerRouterUid ?? rec.RouterUid,
                    PeerRouterUid = rec.RouterUid,
                    RouteHops = rec.RouteHops,
                    ConnectionType = rec.ConnectionType,
                    Description = rec.Description,
                    ProgramUid = rec.ProgramUid,
                    IsInitiator = !rec.IsInitiator
                };
                NotifyEndpointConnectionClosed(peerRec, reason);
            }
        }
    }

    private void CloseConnectionsForDeviceOnRouter(Entity<NetworkRouterComponent> router, EntityUid deviceUid, string reason)
    {
        if (!_activeConnQuery.TryComp(deviceUid, out var conns) || conns.Connections.Count == 0)
            return;

        var snapshot = conns.Connections.Where(c => c.RouterUid == router.Owner).ToList();
        foreach (var rec in snapshot)
        {
            CloseConnection(router.Owner, rec.ConnectionId, reason);
        }
    }

    private void CloseAllConnectionsOnRouter(Entity<NetworkRouterComponent> router, string reason)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sessionPairs = new List<(string SrcGuid, string DstGuid)>();

        foreach (var conn in router.Comp.ActiveConnections)
        {
            if (ids.Add(conn.ConnectionId))
                sessionPairs.Add((conn.SourceGuid, conn.TargetGuid));
        }

        if (_transitConnQuery.TryComp(router.Owner, out var transit))
        {
            foreach (var (connId, routeRef) in transit.Connections)
            {
                if (ids.Add(connId))
                    sessionPairs.Add((routeRef.SourceGuid, routeRef.TargetGuid));
            }
        }

        foreach (var id in ids)
            CloseConnection(router.Owner, id, reason);

        foreach (var (srcGuid, dstGuid) in sessionPairs)
        {
            if (!string.IsNullOrEmpty(srcGuid) && !string.IsNullOrEmpty(dstGuid))
                TerminateSessionsForConnection(srcGuid, dstGuid);
        }
    }

    private void NotifyEndpointConnectionClosed(ActiveNetworkConnectionEndpointRecord rec, string reason)
    {
        if (!Exists(rec.LocalUid) || TerminatingOrDeleted(rec.LocalUid))
            return;

        var ev = new NetworkConnectionClosedEvent(
            rec.ConnectionId,
            rec.LocalUid,
            rec.PeerUid,
            rec.RouterUid,
            rec.ConnectionType,
            rec.ProgramUid,
            reason);

        var compUid = UnwrapComputerEntity(rec.LocalUid);
        if (_computerQuery.HasComp(compUid))
        {
            _computer.RelayEvent(compUid, ref ev);
        }
        else
        {
            RaiseLocalEvent(rec.LocalUid, ref ev);
        }
    }

    private static NetworkConnectionType ParseConnectionType(string tag) => tag.ToUpperInvariant() switch
    {
        "CMD" => NetworkConnectionType.Command,
        "DOWNLOAD" => NetworkConnectionType.FileDownload,
        "UPLOAD" => NetworkConnectionType.FileUpload,
        "DELETE" => NetworkConnectionType.FileDelete,
        "CAM" => NetworkConnectionType.CameraFeed,
        "DEVCTRL" => NetworkConnectionType.DeviceControl,
        "SSH" => NetworkConnectionType.Ssh,
        "SCREEN" => NetworkConnectionType.ScreenShare,
        "SVC" => NetworkConnectionType.ServiceRequest,
        _ => NetworkConnectionType.Generic
    };

    public void CloseConnectionById(Entity<NetworkRouterComponent> router, string connectionId)
    {
        var sessionPairs = new List<(string SrcGuid, string DstGuid)>();
        foreach (var rec in router.Comp.ActiveConnections)
        {
            if (string.Equals(rec.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase))
                sessionPairs.Add((rec.SourceGuid, rec.TargetGuid));
        }

        if (_transitConnQuery.TryComp(router.Owner, out var transit) &&
            transit.Connections.TryGetValue(connectionId, out var routeRef))
        {
            sessionPairs.Add((routeRef.SourceGuid, routeRef.TargetGuid));
        }

        CloseConnection(router.Owner, connectionId, "Connection terminated by router administrator.");

        foreach (var (srcGuid, dstGuid) in sessionPairs)
            TerminateSessionsForConnection(srcGuid, dstGuid);
    }

    public void BlacklistGuid(Entity<NetworkRouterComponent> router, string guid)
    {
        var clean = guid.Trim().ToUpperInvariant();
        if (router.Comp.BlacklistedGuids.Add(clean))
            Dirty(router);

        _bandwidth.CancelTransfersForGuid(router, clean, "Device blacklisted on station router.");
        if (TryFindDeviceByGuid(clean, out var blacklistedUid))
            CloseConnectionsForDeviceOnRouter(router, blacklistedUid, "Device blacklisted on station router.");

        if (_transitConnQuery.TryComp(router.Owner, out var transit))
        {
            var transitIds = new List<string>();
            foreach (var (connId, routeRef) in transit.Connections)
            {
                if (string.Equals(routeRef.SourceGuid, clean, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(routeRef.TargetGuid, clean, StringComparison.OrdinalIgnoreCase))
                {
                    transitIds.Add(connId);
                }
            }

            foreach (var connId in transitIds)
                CloseConnection(router.Owner, connId, "Device blacklisted on intermediate station router.");
        }

        TerminateAllSessionsForGuid(clean);
    }

    public void UnblacklistGuid(Entity<NetworkRouterComponent> router, string guid)
    {
        var clean = guid.Trim().ToUpperInvariant();
        if (router.Comp.BlacklistedGuids.Remove(clean))
            Dirty(router);
    }

    public void TerminateAllSessionsForGuid(string guid)
    {
        var screenSys = EntityManager.System<ServerRemoteScreenSystem>();
        if (TryFindDeviceByGuid(guid, out var directTarget))
            screenSys.DetachViewer(EntityUid.Invalid, targetComputerUid: directTarget);

        var termQuery = EntityQueryEnumerator<TerminalProgramComponent, ProgramComponent>();
        while (termQuery.MoveNext(out var progUid, out var term, out var prog))
        {
            var localGuid = prog.Computer is { } c ? EnsureDeviceGuid(c) : string.Empty;
            if (term.ConnectedRemoteGuid == guid || localGuid == guid)
            {
                var prevRemote = term.ConnectedRemoteGuid;
                EntityUid? prevTargetUid = prevRemote != null && TryFindDeviceByGuid(prevRemote, out var rt) ? rt : null;

                term.ConnectedRemoteGuid = null;
                term.IsScreenAttached = false;
                term.History.Add($"[NETWORK] Session terminated by router firewall ({guid} blacklisted).");

                if (prevTargetUid != null)
                    screenSys.DetachViewer(progUid, targetComputerUid: prevTargetUid);

                if (localGuid == guid)
                {
                    DetachComputerViewers(screenSys, progUid, prog.Computer, prevTargetUid);
                }

                if (_ui.HasUi(progUid, ProgramUiKey.Key))
                    EntityManager.System<TerminalSystem>().UpdateTerminalUi(progUid);
            }
        }
    }

    private void TerminateSessionsForConnection(string srcGuid, string dstGuid)
    {
        var screenSys = EntityManager.System<ServerRemoteScreenSystem>();
        var termQuery = EntityQueryEnumerator<TerminalProgramComponent, ProgramComponent>();
        while (termQuery.MoveNext(out var progUid, out var term, out var prog))
        {
            var localGuid = prog.Computer is { } c ? EnsureDeviceGuid(c) : string.Empty;
            if ((localGuid == srcGuid && term.ConnectedRemoteGuid == dstGuid) ||
                (localGuid == dstGuid && term.ConnectedRemoteGuid == srcGuid))
            {
                var prevRemote = term.ConnectedRemoteGuid;
                EntityUid? prevTargetUid = prevRemote != null && TryFindDeviceByGuid(prevRemote, out var rt) ? rt : null;

                term.ConnectedRemoteGuid = null;
                term.IsScreenAttached = false;
                term.History.Add("[NETWORK] Connection forcefully dropped by station router.");

                DetachComputerViewers(screenSys, progUid, prog.Computer, prevTargetUid);

                if (_ui.HasUi(progUid, ProgramUiKey.Key))
                    EntityManager.System<TerminalSystem>().UpdateTerminalUi(progUid);
            }
        }
    }

    private void DetachComputerViewers(ServerRemoteScreenSystem screenSys, EntityUid progUid, EntityUid? compUid, EntityUid? targetCompUid)
    {
        var actors = new HashSet<EntityUid>();
        if (TryComp<UserInterfaceComponent>(progUid, out var pUi))
        {
            foreach (var actorSet in pUi.Actors.Values)
            {
                foreach (var act in actorSet)
                    actors.Add(act);
            }
        }

        if (compUid is { } cUid && TryComp<UserInterfaceComponent>(cUid, out var cUi))
        {
            foreach (var actorSet in cUi.Actors.Values)
            {
                foreach (var act in actorSet)
                    actors.Add(act);
            }
        }

        foreach (var act in actors)
            screenSys.DetachViewer(progUid, act, targetCompUid);
    }

    public void RefreshAllRouterProgramUis()
    {
        var q = EntityQueryEnumerator<RouterProgramComponent>();
        while (q.MoveNext(out var uid, out _))
        {
            if (_ui.IsUiOpen(uid, ProgramUiKey.Key))
                UpdateRouterProgramUi(uid);
        }

        EntityManager.System<NetworkCoreOsSystem>().RefreshAllCoreUis();
    }

    public void RefreshAllPacketSniffers()
    {
        var q = EntityQueryEnumerator<PacketSnifferProgramComponent>();
        while (q.MoveNext(out var uid, out _))
        {
            if (_ui.IsUiOpen(uid, ProgramUiKey.Key))
                UpdatePacketSnifferUi(uid);
        }
    }

    public RouterUiState BuildRouterUiState(EntityUid compUid, string statusMessage)
    {
        if (_computer.IsHostLocked(compUid))
        {
            return new RouterUiState(
                "LOCKED",
                false,
                0,
                0,
                new List<RouterConnectedDeviceDto>(),
                new List<ActiveNetworkConnectionRecord>(),
                new List<NetworkDataPacket>(),
                new List<string>(),
                new Dictionary<string, string>(),
                "LOCKED — Swipe authorized ID card to unlock.",
                isLocked: true);
        }

        var router = FindActiveRouter(compUid);
        var bw = router != null ? CompOrNull<NetworkBandwidthComponent>(UnwrapComputerEntity(router.Value.Owner)) : null;

        var devices = new List<RouterConnectedDeviceDto>();
        if (router != null)
        {
            RefreshRouterDevices(router.Value);
            foreach (var guid in router.Value.Comp.ConnectedDevices)
            {
                if (!TryFindDeviceByGuid(guid, out var dUid))
                    continue;

                var dStats = CompOrNull<ComputerStatsComponent>(dUid);
                devices.Add(new RouterConnectedDeviceDto(
                    MetaData(dUid).EntityName,
                    guid,
                    dStats?.NetworkBandwidthBps ?? 0,
                    dStats?.NetworkUploadBandwidthBps ?? 0,
                    HasActiveNetworkCard(dUid),
                    router.Value.Comp.BlacklistedGuids.Contains(guid)));
            }
        }

        return new RouterUiState(
            router != null ? EnsureDeviceGuid(router.Value.Owner) : "NO-ROUTER",
            router != null && IsRouterOperational(router.Value.Owner),
            bw?.MaxBps ?? 0,
            bw?.MaxUploadBps ?? 0,
            devices,
            router != null ? new List<ActiveNetworkConnectionRecord>(router.Value.Comp.ActiveConnections) : new(),
            router != null ? new List<NetworkDataPacket>(router.Value.Comp.RecordedPackets) : new(),
            router?.Comp.BlacklistedGuids.ToList() ?? new(),
            router != null ? new Dictionary<string, string>(router.Value.Comp.DnsRecords) : new(),
            statusMessage,
            isLocked: false,
            networkId: router?.Comp.NetworkId ?? string.Empty,
            networkPassword: router?.Comp.NetworkPassword ?? string.Empty,
            knownNetworkPasswords: router != null
                ? new Dictionary<string, string>(router.Value.Comp.KnownNetworkPasswords)
                : new Dictionary<string, string>());
    }

    /// <summary>
    /// Returns true if any other router currently broadcasts the given non-empty SSID (case-insensitive).
    /// </summary>
    public bool IsSsidInUse(string ssid, EntityUid? excludeRouter = null)
    {
        if (string.IsNullOrWhiteSpace(ssid))
            return false;

        var trimmed = ssid.Trim();
        var query = EntityQueryEnumerator<NetworkRouterComponent>();
        while (query.MoveNext(out var uid, out var comp))
        {
            if (excludeRouter == uid || TerminatingOrDeleted(uid))
                continue;

            if (!string.IsNullOrEmpty(comp.NetworkId) &&
                string.Equals(comp.NetworkId, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Updates a router's SSID and password while enforcing global SSID uniqueness across all routers.
    /// </summary>
    public bool TrySetNetworkConfig(
        Entity<NetworkRouterComponent> router,
        string networkId,
        string networkPassword,
        out string statusMessage)
    {
        var newNetId = ComputerRateLimitSystem.Clamp(networkId.Trim(), 48);
        var newNetPw = ComputerRateLimitSystem.Clamp(networkPassword.Trim(), 64);

        if (!string.IsNullOrEmpty(newNetId) && IsSsidInUse(newNetId, router.Owner))
        {
            statusMessage = $"ERROR: SSID '{newNetId}' is already in use by another router.";
            return false;
        }

        router.Comp.NetworkId = newNetId;
        router.Comp.NetworkPassword = newNetPw;
        Dirty(router);
        MarkRouterNetworkTopologyDirty(validateActiveRoutes: true);
        RefreshRouterDevices(router);
        statusMessage = string.IsNullOrEmpty(newNetId)
            ? "Router set to open/default network."
            : string.IsNullOrEmpty(newNetPw)
                ? $"Router Network ID set to '{newNetId}' (Open)."
                : $"Router Network ID set to '{newNetId}' (Password-protected).";
        return true;
    }

    private static bool CanRoutersAutoLink(NetworkRouterComponent a, NetworkRouterComponent b)
    {
        return RouterKnowsOtherPassword(a, b) && RouterKnowsOtherPassword(b, a);
    }

    private static bool RouterKnowsOtherPassword(NetworkRouterComponent local, NetworkRouterComponent remote)
    {
        if (string.IsNullOrEmpty(remote.NetworkPassword))
            return true;

        if (string.IsNullOrEmpty(remote.NetworkId))
            return false;

        if (string.Equals(local.NetworkId, remote.NetworkId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(local.NetworkPassword, remote.NetworkPassword, StringComparison.Ordinal))
        {
            return true;
        }

        return TryGetCaseInsensitiveValue(local.KnownNetworkPasswords, remote.NetworkId, out var knownPw) &&
               string.Equals(knownPw, remote.NetworkPassword, StringComparison.Ordinal);
    }

    private static bool TryGetCaseInsensitiveValue(Dictionary<string, string> dict, string key, out string value)
    {
        if (dict.TryGetValue(key, out value!))
            return true;

        foreach (var (k, v) in dict)
        {
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
            {
                value = v;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static bool RemoveCaseInsensitiveKey(Dictionary<string, string> dict, string key, out string removedKey)
    {
        if (dict.Remove(key))
        {
            removedKey = key;
            return true;
        }

        foreach (var k in dict.Keys)
        {
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
            {
                dict.Remove(k);
                removedKey = k;
                return true;
            }
        }

        removedKey = string.Empty;
        return false;
    }

    public void UpdateRouterProgramUi(EntityUid progUid)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        if (!TryComp<RouterProgramComponent>(progUid, out var rProg))
            return;

        var compUid = ResolveComputerFromProgram(progUid);
        var state = BuildRouterUiState(compUid, rProg.StatusMessage);

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
            _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }

    public void UpdatePacketSnifferUi(EntityUid progUid)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        if (!TryComp<PacketSnifferProgramComponent>(progUid, out var sProg))
            return;

        var compUid = ResolveComputerFromProgram(progUid);
        var hasNic = HasActiveNetworkCard(compUid);
        var router = hasNic ? FindNearestRouter(compUid) : null;
        var packets = new List<NetworkDataPacket>();

        if (hasNic)
        {
            if (router != null)
                packets.AddRange(router.Value.Comp.RecordedPackets);
            else if (TryComp<NetworkBandwidthComponent>(compUid, out var bw))
                packets.AddRange(bw.StoredPackets);
        }

        var localGuid = EnsureDeviceGuid(compUid);
        var sinkTargets = CollectTargetDeviceSinkPorts(
            compUid,
            localGuid,
            sProg.SelectedTargetGuid,
            hasNic,
            router,
            out var resolvedTargetGuid,
            out var resolvedTargetName);

        var statusMsg = router != null && IsUsingDebugFallbackRouter(router.Value)
            ? $"{sProg.StatusMessage} [Global Net: {MetaData(router.Value.Owner).EntityName}]"
            : sProg.StatusMessage;

        var state = new PacketSnifferUiState(
            router != null ? EnsureDeviceGuid(router.Value.Owner) : localGuid,
            localGuid,
            hasNic,
            packets,
            sinkTargets,
            statusMsg,
            resolvedTargetGuid,
            resolvedTargetName);

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
            _ui.SetUiState(progUid, ProgramUiKey.Key, state);
    }

    private List<SnifferSinkTargetDto> CollectTargetDeviceSinkPorts(
        EntityUid localCompUid,
        string localGuid,
        string selectedTargetGuid,
        bool hasNic,
        Entity<NetworkRouterComponent>? router,
        out string resolvedTargetGuid,
        out string resolvedTargetName)
    {
        var list = new List<SnifferSinkTargetDto>();
        resolvedTargetGuid = string.Empty;
        resolvedTargetName = string.Empty;

        if (string.IsNullOrWhiteSpace(selectedTargetGuid))
            return list;

        var cleanGuid = selectedTargetGuid.Trim().ToUpperInvariant();
        EntityUid targetCompUid;
        bool isLocal;

        if (cleanGuid.Equals(localGuid, StringComparison.OrdinalIgnoreCase))
        {
            targetCompUid = localCompUid;
            isLocal = true;
        }
        else
        {
            if (!hasNic || router == null || !TryFindDeviceByGuid(cleanGuid, out targetCompUid))
                return list;

            if (targetCompUid != localCompUid && !AreEndpointsConnected(localCompUid, targetCompUid, out _, out _))
                return list;

            isLocal = targetCompUid == localCompUid;
        }

        resolvedTargetGuid = EnsureDeviceGuid(targetCompUid);
        resolvedTargetName = _computerQuery.TryComp(targetCompUid, out var comp) &&
                             comp.HostMachine is { Valid: true } hm && Exists(hm)
            ? MetaData(hm).EntityName
            : MetaData(targetCompUid).EntityName;

        foreach (var port in _computer.GetMirroredPorts(targetCompUid))
        {
            if (port.IsSource)
                continue;

            list.Add(new SnifferSinkTargetDto(
                resolvedTargetGuid,
                resolvedTargetName,
                port.PortId,
                port.PortName,
                isLocal,
                port.IsHostPort));
        }

        return list;
    }

    public static string GetPacketReadableSummary(NetworkDataPacket pkt)
    {
        var timeStr = pkt.Timestamp.ToString(@"mm\:ss");
        var flag = pkt.Dropped ? " [DROPPED]" : pkt.IsEncrypted ? " [ENC]" : "";
        return $"[{timeStr}] {pkt.SourceAddress} -> {pkt.TargetAddress} [{pkt.Protocol}] {pkt.ByteSize}B{flag}: {pkt.PayloadSummary}";
    }
}
