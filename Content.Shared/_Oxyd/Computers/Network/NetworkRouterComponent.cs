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
    [DataField, AutoNetworkedField]
    public HashSet<string> BlacklistedGuids = new();

    [DataField, AutoNetworkedField]
    public HashSet<string> ConnectedDevices = new();

    [DataField, AutoNetworkedField]
    public Dictionary<string, string> DnsRecords = new();

    /// <summary>
    /// Lowercased DNS keys explicitly removed by a router admin so <c>RefreshDnsDirectory</c>
    /// does not silently re-register them until re-added.
    /// </summary>
    [ViewVariables]
    public HashSet<string> RemovedDnsKeys = new();

    [DataField, AutoNetworkedField]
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
}
