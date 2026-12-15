using System.Collections.Frozen;
using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Network;

namespace Content.Server._Oxyd.Computers.Network;

/// <summary>
/// Active Component attached to a <see cref="NetworkRouterComponent"/> ONLY while one or more
/// time-based network file/data transfers are queued on that router.
/// </summary>
[RegisterComponent, UnsavedComponent]
public sealed partial class ActiveRouterTransferQueueComponent : Component
{
    public List<QueuedRouterTransfer> Transfers = new();
}

/// <summary>
/// Active Component attached to a program entity (and both transfer endpoints) ONLY while one or more
/// queued router transfers are active for that entity, avoiding full scans of all router queues.
/// </summary>
[RegisterComponent, UnsavedComponent]
public sealed partial class ActiveProgramTransfersComponent : Component
{
    public List<QueuedRouterTransfer> Transfers = new();
}

/// <summary>
/// Represents a single in-flight upload/download routed through a station router's shared bandwidth queue.
/// </summary>
public sealed class QueuedRouterTransfer
{
    public string TransferId = string.Empty;
    public string ConnectionId = string.Empty;
    public string Protocol = "TCP/XFER";
    public string TargetPath = string.Empty;
    public string Description = string.Empty;
    public bool IsUpload;

    public EntityUid RouterUid;
    public IReadOnlyList<EntityUid>? RouteHops;
    public EntityUid SourceCompUid;
    public EntityUid TargetCompUid;
    public EntityUid? InitiatorProgramUid;

    public int TotalBytes;
    public int TransferredBytes;
    public float FractionalBytes;
    public TimeSpan NextProgressUpdate = TimeSpan.Zero;

    public VirtualFile? PayloadFile;
    public NetworkDataPacket? PacketMetadata;

    public Action<QueuedRouterTransfer>? OnProgress;
    public Action<QueuedRouterTransfer>? OnCompleted;
    public Action<QueuedRouterTransfer, string>? OnAborted;
}

/// <summary>
/// Attached to <see cref="Robust.Shared.GameStates.ChunkEntityComponent"/> entities that are
/// covered by one or more anchored routers or anchored networked devices.
/// Eliminates world-wide range scans for router/device discovery.
/// </summary>
[RegisterComponent, UnsavedComponent]
public sealed partial class NetworkChunkComponent : Component
{
    public HashSet<EntityUid> StaticRouters = new();
    public HashSet<EntityUid> StaticDevices = new();
}

/// <summary>
/// Tracks which grid chunks currently index a stationary <see cref="NetworkRouterComponent"/>
/// so moving, unanchoring, or shutting down cleans up O(registered chunks).
/// </summary>
[RegisterComponent, UnsavedComponent]
public sealed partial class RegisteredRouterChunksComponent : Component
{
    public HashSet<(EntityUid GridUid, Vector2i Chunk)> Chunks = new();
}

/// <summary>
/// Tracks the grid chunk that currently indexes an anchored static network device.
/// </summary>
[RegisterComponent, UnsavedComponent]
public sealed partial class RegisteredEndpointChunkComponent : Component
{
    public EntityUid GridUid;
    public Vector2i Chunk;
}

/// <summary>
/// Per-router cache of all connectable/available devices covered by this router's chunks
/// (plus mobile devices currently associated with it) and their grouping tags.
/// Updated incrementally as devices/routers register or change chunks; removals are queued in
/// <see cref="PendingRemovalDevices"/> and flushed on the next Update via
/// <see cref="ActiveRouterCacheCleanupComponent"/>.
/// </summary>
[RegisterComponent, UnsavedComponent]
public sealed partial class RouterDeviceCacheComponent : Component
{
    public bool CacheInitialized;
    [ViewVariables]
    public HashSet<EntityUid> CachedDevices = new();
    [ViewVariables]
    public Dictionary<string, HashSet<EntityUid>> CachedDevicesByTag = new(StringComparer.OrdinalIgnoreCase);
    [ViewVariables]
    public FrozenDictionary<Type, HashSet<EntityUid>> CachedDevicesByCompType = FrozenDictionary<Type, HashSet<EntityUid>>.Empty;
    [ViewVariables]
    public HashSet<EntityUid> PendingRemovalDevices = new();
    [ViewVariables]
    public HashSet<EntityUid> MobileEndpoints = new();
}

/// <summary>
/// Active Component marker attached ONLY to routers that have pending device removals in
/// <see cref="RouterDeviceCacheComponent.PendingRemovalDevices"/> to flush on the next Update().
/// </summary>
[RegisterComponent, UnsavedComponent]
public sealed partial class ActiveRouterCacheCleanupComponent : Component
{
}

/// <summary>
/// Active Component attached ONLY to routers or network endpoints whose grid has not yet reached
/// <see cref="EntityLifeStage.MapInitialized"/> (for example during map deserialization before all
/// serialized chunk entities have started), deferring chunk-entity creation until map init or update.
/// </summary>
[RegisterComponent, UnsavedComponent]
public sealed partial class PendingNetworkChunkIndexComponent : Component
{
    public bool IsRouter;
    public bool IsEndpoint;
}

/// <summary>
/// Singleton entity component storing per-grid/per-map router indices, SSID lookup,
/// unindexed off-grid devices, and consolidated multi-router <see cref="RouterNetwork"/> instances
/// maintained incrementally without global topology rebuilds.
/// </summary>
[RegisterComponent, UnsavedComponent]
public sealed partial class NetworkRouterRegistrySingletonComponent : Component
{
    public HashSet<EntityUid> UnindexedCrossGridRouters = new();
    public HashSet<EntityUid> UnindexedDevices = new();

    public Dictionary<EntityUid, HashSet<EntityUid>> StaticRoutersByGrid = new();
    public Dictionary<EntityUid, EntityUid> StaticRouterGrid = new();

    public Dictionary<Robust.Shared.Map.MapId, HashSet<EntityUid>> CrossGridRoutersByMap = new();
    public Dictionary<EntityUid, Robust.Shared.Map.MapId> CrossGridRouterMap = new();

    public Dictionary<string, EntityUid> RoutersBySsid = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<EntityUid, string> RouterSsid = new();

    public HashSet<EntityUid> DirtyRouters = new();
    public int NextNetworkId = 1;
    public Dictionary<int, RouterNetwork> Networks = new();
    public Dictionary<EntityUid, RouterNetwork> RouterToNetwork = new();

    /// <summary>
    /// Computers that currently hold one or more network-level service subscriptions, indexed by service type
    /// so newly connected servers or merged networks only inspect actual subscribers.
    /// </summary>
    public Dictionary<NetworkConnectionType, HashSet<EntityUid>> ServiceSubscribersByType = new();
}

/// <summary>
/// Represents a program's persistent intent to subscribe to a network service (such as Research or Records),
/// independent of whether a server providing that service is currently online.
/// </summary>
public sealed class NetworkServiceSubscriptionEntry
{
    public EntityUid ProgramUid;
    public NetworkConnectionType ServiceType;
    public string Description = string.Empty;
    public EntityUid? BoundServerUid;
    public EntityUid? PreferredServerUid;
}

/// <summary>
/// Active Component attached to a computer entity ONLY while one or more programs on it
/// hold a network-level service subscription.
/// </summary>
[RegisterComponent, UnsavedComponent]
public sealed partial class NetworkServiceSubscriptionsComponent : Component
{
    public List<NetworkServiceSubscriptionEntry> Subscriptions = new();
}

/// <summary>
/// Lightweight reference stored on routers participating in a cross-router connection.
/// Startpoint and endpoint routers keep their standard <see cref="NetworkRouterComponent.ActiveConnections"/>
/// records, while intermediate middle-man routers only hold this reference in
/// <see cref="ActiveRouterTransitConnectionsComponent"/> and tear down the connection if they
/// depower, lose links, shut down, or blacklist an endpoint.
/// </summary>
public sealed class RouterTransitConnectionRef
{
    public string ConnectionId = string.Empty;
    public EntityUid OwnerRouterUid;
    public EntityUid EndRouterUid;
    public EntityUid SourceUid;
    public EntityUid TargetUid;
    public string SourceGuid = string.Empty;
    public string TargetGuid = string.Empty;
    public IReadOnlyList<EntityUid> RouteHops = Array.Empty<EntityUid>();

    public bool IsMiddleMan(EntityUid routerUid)
    {
        return routerUid != OwnerRouterUid && routerUid != EndRouterUid;
    }
}

/// <summary>
/// Active Component attached ONLY to routers that currently carry one or more cross-router
/// connection references (as startpoint, endpoint, or middle-man transit router).
/// Removed automatically when <see cref="Connections"/> becomes empty.
/// </summary>
[RegisterComponent, UnsavedComponent]
public sealed partial class ActiveRouterTransitConnectionsComponent : Component
{
    [ViewVariables]
    public Dictionary<string, RouterTransitConnectionRef> Connections = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Active Component attached ONLY to unanchored mobile network endpoints (such as PDAs or loose boards
/// with an active NIC) so their current router association is refreshed at a 1.0s cadence without
/// iterating stationary devices.
/// </summary>
[RegisterComponent, UnsavedComponent]
public sealed partial class ActiveMobileNetworkEndpointComponent : Component
{
    public TimeSpan NextUpdate = TimeSpan.Zero;
    public EntityUid? LastRouter;
}

/// <summary>
/// Active Component attached ONLY to mobile routers (<see cref="Content.Shared._Oxyd.Computers.Network.MobileRouterComponent"/>)
/// so their single static/cross-grid router uplink is refreshed at a 1.0s cadence without triggering topology updates.
/// </summary>
[RegisterComponent, UnsavedComponent]
public sealed partial class ActiveMobileRouterComponent : Component
{
    public TimeSpan NextUpdate = TimeSpan.Zero;
}

/// <summary>
/// Active Component marker added to entities with <see cref="NetworkBandwidthComponent"/>
/// only while they have active traffic counters or queued packets to drain.
/// </summary>
[RegisterComponent, UnsavedComponent]
public sealed partial class ActiveNetworkBandwidthComponent : Component
{
}

/// <summary>
/// Per-endpoint record of an active network connection held on both sides of the connection.
/// </summary>
public sealed class ActiveNetworkConnectionEndpointRecord
{
    public string ConnectionId = string.Empty;
    public EntityUid LocalUid;
    public EntityUid PeerUid;
    public EntityUid RouterUid;
    public EntityUid? PeerRouterUid;
    public IReadOnlyList<EntityUid>? RouteHops;
    public NetworkConnectionType ConnectionType;
    public string Description = string.Empty;
    public EntityUid? ProgramUid;
    public bool IsInitiator;
}

/// <summary>
/// Active Component attached to BOTH endpoints (source and target) of any active routed network connection.
/// Removed automatically when <see cref="Connections"/> becomes empty.
/// </summary>
[RegisterComponent, UnsavedComponent]
public sealed partial class ActiveNetworkConnectionsComponent : Component
{
    public List<ActiveNetworkConnectionEndpointRecord> Connections = new();
}
