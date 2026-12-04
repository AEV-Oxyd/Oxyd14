using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared._Oxyd.Computers.Network;

namespace Content.Server._Oxyd.Computers.Network;

/// <summary>
/// Active Component attached to a <see cref="NetworkRouterComponent"/> ONLY while one or more
/// time-based network file/data transfers are queued on that router.
/// </summary>
[RegisterComponent]
public sealed partial class ActiveRouterTransferQueueComponent : Component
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
/// covered by one or more anchored routers, anchored computer endpoints, or anchored surveillance cameras.
/// Eliminates world-wide range scans for router/device discovery.
/// </summary>
[RegisterComponent]
public sealed partial class NetworkChunkComponent : Component
{
    public HashSet<EntityUid> StaticRouters = new();
    public HashSet<EntityUid> StaticEndpoints = new();
    public HashSet<EntityUid> StaticCameras = new();
}

/// <summary>
/// Tracks which grid chunks currently index a stationary <see cref="NetworkRouterComponent"/>
/// so moving, unanchoring, or shutting down cleans up O(registered chunks).
/// </summary>
[RegisterComponent]
public sealed partial class RegisteredRouterChunksComponent : Component
{
    public HashSet<(EntityUid GridUid, Vector2i Chunk)> Chunks = new();
}

/// <summary>
/// Tracks the grid chunk that currently indexes an anchored static endpoint or camera.
/// </summary>
[RegisterComponent]
public sealed partial class RegisteredEndpointChunkComponent : Component
{
    public EntityUid GridUid;
    public Vector2i Chunk;
    public bool IsCamera;
}

/// <summary>
/// Active Component attached ONLY to unanchored mobile network endpoints (such as PDAs or loose boards
/// with an active NIC) so their current router association is refreshed at a 1.0s cadence without
/// iterating stationary devices.
/// </summary>
[RegisterComponent]
public sealed partial class ActiveMobileNetworkEndpointComponent : Component
{
    public TimeSpan NextUpdate = TimeSpan.Zero;
    public EntityUid? LastRouter;
}
