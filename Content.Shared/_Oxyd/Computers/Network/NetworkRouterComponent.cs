using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Computers.Network;

/// <summary>
/// Marker interface for components that should automatically be indexed in
/// <c>RouterDeviceCacheComponent.CachedDevicesByCompType</c> for O(1) bucket lookup.
/// </summary>
public interface IRouterIndexedComponent
{
}

[Serializable, NetSerializable]
public sealed class ActiveNetworkConnectionRecord
{
    public string ConnectionId = string.Empty;
    public string SourceGuid = string.Empty;
    public string TargetGuid = string.Empty;
    public string ConnectionType = string.Empty;
    public string Description = string.Empty;
}

/// <summary>
/// Attached to router computers (such as StationNetworkRouter).
/// Records routed packets, tracks active connections (Downloads, Uploads, SSH, Screen Shares),
/// maintains DNS service mappings, and enforces GUID blacklists.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class NetworkRouterComponent : Component
{
    [DataField]
    public HashSet<string> BlacklistedGuids = new();

    [DataField]
    public HashSet<string> ConnectedDevices = new();

    [DataField]
    public Dictionary<string, string> DnsRecords = new();

    /// <summary>
    /// Lowercased DNS keys explicitly removed by a router admin so <c>RefreshDnsDirectory</c>
    /// does not silently re-register them until re-added.
    /// </summary>
    [ViewVariables]
    public HashSet<string> RemovedDnsKeys = new();

    [DataField]
    public List<string> ConnectionLogs = new();

    [ViewVariables]
    public List<NetworkDataPacket> RecordedPackets = new();

    [ViewVariables]
    public List<ActiveNetworkConnectionRecord> ActiveConnections = new();

    [DataField]
    public int MaxRecordedPackets = 150;

    [DataField]
    public int MaxConnectionLogs = 150;

    /// <summary>
    /// Wireless/spatial coverage radius (in tiles) for discovering local endpoints covered by this router.
    /// </summary>
    [DataField]
    public float LookupRange = 512f;

    /// <summary>
    /// Automatic wireless router-to-router peering radius (in tiles).
    /// When positive on both routers, operational routers on the same map within the minimum of
    /// their peer ranges automatically form a shared <c>RouterNetwork</c>. Set to 0 to isolate
    /// a router unless explicitly linked via DeviceLink or <see cref="ExplicitPeerRouters"/>.
    /// </summary>
    [DataField]
    public float WirelessPeerRange = 256f;

    /// <summary>
    /// Explicit peer routers directly linked to this router (in addition to DeviceLink and optional wireless peers).
    /// </summary>
    [ViewVariables]
    public HashSet<EntityUid> ExplicitPeerRouters = new();

    /// <summary>
    /// Logical Network ID (SSID) broadcast by this router. Empty = default/unnamed network.
    /// </summary>
    [DataField, AutoNetworkedField]
    public string NetworkId = string.Empty;

    /// <summary>
    /// Optional password required for computers to connect and for other routers to auto-link.
    /// Intentionally server-only (not networked on the component).
    /// </summary>
    [DataField]
    public string NetworkPassword = string.Empty;

    /// <summary>
    /// Mapping of remote Router NetworkID -> Password known by this router for automatic peering.
    /// </summary>
    [DataField]
    public Dictionary<string, string> KnownNetworkPasswords = new();
}

/// <summary>
/// Grid-bound, anchored-only station network router.
/// Indexes chunks strictly on its own grid and participates in <c>RouterNetwork</c> topology.
/// </summary>
[RegisterComponent]
public sealed partial class StaticRouterComponent : Component
{
}

/// <summary>
/// Cross-grid and open-space capable network router.
/// Can serve devices and peer with routers across different grids and in open space on the same map,
/// and participates in <c>RouterNetwork</c> topology.
/// </summary>
[RegisterComponent]
public sealed partial class CrossGridRouterComponent : Component
{
}

/// <summary>
/// Portable/mobile network router that can operate while unanchored and move.
/// Mobile routers do not form their own <c>RouterNetwork</c> or trigger topology updates;
/// instead they uplink to a single reachable <see cref="StaticRouterComponent"/> or
/// <see cref="CrossGridRouterComponent"/>.
/// </summary>
[RegisterComponent]
public sealed partial class MobileRouterComponent : Component
{
    /// <summary>
    /// The single static or cross-grid router this mobile router is currently uplinked to (if any).
    /// </summary>
    [ViewVariables]
    public EntityUid? UplinkStaticRouter;
}
