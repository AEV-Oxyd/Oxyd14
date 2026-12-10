using Robust.Shared.GameStates;

namespace Content.Shared._Oxyd.Computers.Servers;

[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class DataServerComponent : Component
{
    /// <summary>
    /// Configured protocols/services this server responds to.
    /// Declared in YML prototypes (e.g. "ManifestService", "StationRecordsService", "ResearchService").
    /// </summary>
    [DataField, AutoNetworkedField]
    public HashSet<string> ServerProtocols = new();

    /// <summary>
    /// Optional advertised name for this server shown to Crew Manifest, Records, Downloader, and DNS.
    /// When empty, falls back to the host entity's MetaData name.
    /// </summary>
    [DataField]
    public string ServerName = string.Empty;

    /// <summary>
    /// Authentication master key for this server.
    /// Can be altered mid-round by authorized station heads or engineers.
    /// </summary>
    [DataField]
    public string NetworkMasterKey = "NanotrasenDefaultRoot";

    [DataField, AutoNetworkedField]
    public bool AcceptsPublicReads = true;

    /// <summary>
    /// Whether remote clients are permitted to authenticate/SSH to this DataServer.
    /// Defaults to false so DataServers cannot be remotely authed to or uploaded to unless explicitly enabled.
    /// </summary>
    [DataField, AutoNetworkedField]
    public bool AllowRemoteAuth = false;

    /// <summary>
    /// Whether newly spawned/updated/departed crew records are automatically inserted/updated
    /// into this DataServer's /records/*.db databases.
    /// </summary>
    [DataField, AutoNetworkedField]
    public bool AutoSyncRecords = true;

    /// <summary>
    /// Number of prefilled slot keys ("1", "2", ... => "[WAITING]") maintained in DataServer record databases.
    /// </summary>
    [DataField]
    public int PrefilledRecordSlots = 16;

    /// <summary>
    /// Tracks whether initial prefilled record slot databases have been generated at MapInit
    /// so admin deletions of /records/*.db are never resurrected automatically.
    /// </summary>
    [DataField]
    public bool RecordSlotsPrefilled;
}
