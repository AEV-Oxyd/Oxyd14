namespace Content.Shared._Oxyd.Computers.Network;

[RegisterComponent]
public sealed partial class NetworkBandwidthComponent : Component
{
    /// <summary>
    /// Maximum download/receive bytes per second this entity (or router) can forward/process.
    /// </summary>
    [DataField]
    public int MaxBps = 32768; // 32 KB/s default

    /// <summary>
    /// Maximum upload/send bytes per second this entity can transmit.
    /// </summary>
    [DataField]
    public int MaxUploadBps = 16384; // 16 KB/s default

    /// <summary>
    /// Current download throughput utilized in the current evaluation window.
    /// </summary>
    [ViewVariables]
    public int CurrentBytesReceived = 0;

    /// <summary>
    /// Current upload throughput utilized in the current evaluation window.
    /// </summary>
    [ViewVariables]
    public int CurrentBytesSent = 0;

    /// <summary>
    /// Maximum number of buffered queued packets before packet drop begins.
    /// </summary>
    [DataField]
    public int BufferQueueLimit = 100;

    /// <summary>
    /// Current packets queued waiting for bandwidth allotment.
    /// </summary>
    [ViewVariables]
    public int CurrentQueuedPackets = 0;

    /// <summary>
    /// Stored data packets retained by this router or network device.
    /// </summary>
    [DataField]
    public List<NetworkDataPacket> StoredPackets = new();

    /// <summary>
    /// Maximum number of data packets this device or router can buffer/store.
    /// </summary>
    [DataField]
    public int MaxStoredPackets = 64;

    /// <summary>
    /// Timestamp for resetting the 1-second rolling rate window.
    /// </summary>
    public TimeSpan NextRateReset = TimeSpan.Zero;
}
