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
    public EntityUid SourceCompUid;
    public EntityUid TargetCompUid;
    public EntityUid? InitiatorProgramUid;

    public int TotalBytes;
    public int TransferredBytes;
    public float FractionalBytes;
    public TimeSpan NextProgressUpdate = TimeSpan.Zero;
    public bool AllowDebugFallback;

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
    public HashSet<EntityUid> CachedDevices = new();
    public Dictionary<string, HashSet<EntityUid>> CachedDevicesByTag = new(StringComparer.OrdinalIgnoreCase);
    public FrozenDictionary<Type, HashSet<EntityUid>> CachedDevicesByCompType = FrozenDictionary<Type, HashSet<EntityUid>>.Empty;
    public HashSet<EntityUid> PendingRemovalDevices = new();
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
/// Singleton entity component storing global unindexed (unanchored/off-grid) routers and devices
/// instead of keeping mutable state directly on <see cref="NetworkRouterSystem"/>.
/// </summary>
[RegisterComponent, UnsavedComponent]
public sealed partial class NetworkRouterRegistrySingletonComponent : Component
{
    public HashSet<EntityUid> UnindexedRouters = new();
    public HashSet<EntityUid> UnindexedDevices = new();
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
