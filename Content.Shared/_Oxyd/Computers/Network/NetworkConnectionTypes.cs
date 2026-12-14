using Content.Shared._Oxyd.Computers.FileSystem;
using Content.Shared.Access;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Computers.Network;

/// <summary>
/// Categories of logical network connections that can be authorized independently on both endpoints.
/// </summary>
[Serializable, NetSerializable]
public enum NetworkConnectionType : byte
{
    Generic = 0,
    Command = 1,
    FileDownload = 2,
    FileUpload = 3,
    FileDelete = 4,
    CameraFeed = 5,
    DeviceControl = 6,
    Ssh = 7,
    ScreenShare = 8,
    ServiceRequest = 9,
    RecordSubscription = 10,
    ResearchSubscription = 11,
    GpsSubscription = 12,
}

public static class NetworkConnectionTypeExtensions
{
    public static string ToProtocolTag(this NetworkConnectionType type) => type switch
    {
        NetworkConnectionType.Command => "CMD",
        NetworkConnectionType.FileDownload => "DOWNLOAD",
        NetworkConnectionType.FileUpload => "UPLOAD",
        NetworkConnectionType.FileDelete => "DELETE",
        NetworkConnectionType.CameraFeed => "CAM",
        NetworkConnectionType.DeviceControl => "DEVCTRL",
        NetworkConnectionType.Ssh => "SSH",
        NetworkConnectionType.ScreenShare => "SCREEN",
        NetworkConnectionType.ServiceRequest => "SVC",
        NetworkConnectionType.RecordSubscription => "RECSUB",
        NetworkConnectionType.ResearchSubscription => "RESSUB",
        NetworkConnectionType.GpsSubscription => "GPSSUB",
        _ => "NET",
    };
}

/// <summary>
/// Attached to non-computer networked devices (e.g. surveillance cameras, standalone network peripherals)
/// to store grouping tags, per-device access requirements, and configurable connection category policies.
/// Computers store their grouping tags and connection policies on their installed <see cref="Hardware.ComputerNetworkCardComponent"/>.
/// </summary>
[RegisterComponent]
public sealed partial class OxydNetworkDeviceComponent : Component
{
    /// <summary>
    /// Grouping tags (e.g. camera zone / frequency IDs such as "SurveillanceCameraSecurity")
    /// indexed by routers for cached tag lookups.
    /// </summary>
    [DataField]
    public List<string> GroupingTags = new();

    /// <summary>
    /// Per-device access codes required to connect to or control this device.
    /// Empty means no additional device-specific access tags are required.
    /// </summary>
    [DataField]
    public List<ProtoId<AccessLevelPrototype>> RequiredAccess = new();

    /// <summary>
    /// Inbound connection categories accepted by this device.
    /// Empty means all applicable connection types are permitted.
    /// </summary>
    [DataField]
    public HashSet<NetworkConnectionType> AllowedInboundConnections = new();

    /// <summary>
    /// Outbound connection categories permitted from this device.
    /// Empty means all applicable connection types are permitted.
    /// </summary>
    [DataField]
    public HashSet<NetworkConnectionType> AllowedOutboundConnections = new();
}

/// <summary>
/// Raised locally on both endpoints (and relayed to running programs on computer endpoints)
/// whenever a tracked network connection is terminated due to power loss, destruction, unanchoring,
/// wire cut, blacklisting, router failure, or explicit disconnect.
/// </summary>
[ByRefEvent]
public readonly record struct NetworkConnectionClosedEvent(
    string ConnectionId,
    EntityUid LocalUid,
    EntityUid PeerUid,
    EntityUid RouterUid,
    NetworkConnectionType ConnectionType,
    EntityUid? ProgramUid,
    string Reason);

/// <summary>
/// Credentials and policy parameters passed to <c>NetworkRouterSystem.AttemptConnection</c>
/// or access-filtered device lookups.
/// </summary>
public struct NetworkConnectionCredentials
{
    public string? AuthToken;
    public EntityUid? Actor;
    public EntityUid? IdCardUid;
    public AccessCodesVirtualFile? AccessFile;
    public IReadOnlyCollection<ProtoId<AccessLevelPrototype>>? AccessTags;
    public bool AllowPublicRead;
    public bool RequirePassword;
    public bool IncludeSystemAdmin;
    public EntityUid? InitiatorProgramUid;
    public string? Description;

    public NetworkConnectionCredentials()
    {
        IncludeSystemAdmin = true;
    }
}
