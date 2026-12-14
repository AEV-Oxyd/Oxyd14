using Content.Shared._Oxyd.Computers.Network;

namespace Content.Shared._Oxyd.Computers.Hardware;

public enum HardwarePartSize : byte
{
    Small = 0,
    Medium = 1,
    Large = 2
}

[RegisterComponent]
public sealed partial class ComputerCpuComponent : Component
{
    [DataField]
    public int FrequencyMhz = 800;

    [DataField]
    public int MaxConcurrentPrograms = 4;

    /// <summary>
    /// Total dynamic CPU processing units this CPU can sustain at 100% load.
    /// When &lt;= 0, derived automatically from FrequencyMhz / 4f (minimum 50).
    /// </summary>
    [DataField]
    public float CpuCapacity;

    [DataField]
    public HardwarePartSize Size = HardwarePartSize.Small;
}

[RegisterComponent]
public sealed partial class ComputerRamComponent : Component
{
    [DataField]
    public int SizeMb = 512;

    [DataField]
    public HardwarePartSize Size = HardwarePartSize.Small;
}

[RegisterComponent]
public sealed partial class ComputerHardDriveComponent : Component
{
    [DataField]
    public int CapacityBytes = 8388608;

    [DataField]
    public HardwarePartSize Size = HardwarePartSize.Medium;
}

[RegisterComponent]
public sealed partial class ComputerNetworkCardComponent : Component
{
    [DataField]
    public int BandwidthBps = 500000;

    [DataField]
    public int MaxUploadBps = 250000;

    [DataField]
    public int BufferQueueLimit = 50;

    [DataField]
    public bool SupportsWired = true;

    [DataField]
    public bool SupportsWireless = true;

    [DataField]
    public HardwarePartSize Size = HardwarePartSize.Small;

    /// <summary>
    /// Optional grouping tags indexed by routers for cached tag lookups on computer endpoints.
    /// </summary>
    [DataField]
    public List<string> GroupingTags = new();

    /// <summary>
    /// Inbound connection categories permitted through this network card.
    /// Empty means all applicable connection categories are allowed.
    /// </summary>
    [DataField]
    public HashSet<NetworkConnectionType> AllowedInboundConnections = new();

    /// <summary>
    /// Outbound connection categories permitted through this network card.
    /// Empty means all applicable connection categories are allowed.
    /// </summary>
    [DataField]
    public HashSet<NetworkConnectionType> AllowedOutboundConnections = new();
}

[RegisterComponent]
public sealed partial class ComputerBatteryModuleComponent : Component
{
    [DataField]
    public float MaxCharge = 1000f;

    [DataField]
    public float CurrentCharge = 1000f;

    [DataField]
    public HardwarePartSize Size = HardwarePartSize.Small;
}

[RegisterComponent]
public sealed partial class ComputerSensorModuleComponent : Component
{
    [DataField]
    public HardwarePartSize Size = HardwarePartSize.Small;
}

/// <summary>
/// Biometric health scanner sensor hardware module required for MedTek diagnostics.
/// </summary>
[RegisterComponent]
public sealed partial class ComputerHealthScannerModuleComponent : Component
{
    [DataField]
    public HardwarePartSize Size = HardwarePartSize.Small;
}

/// <summary>
/// GPS telemetry transceiver hardware module required for a GPS server to resolve entity positions.
/// </summary>
[RegisterComponent]
public sealed partial class ComputerGpsModuleComponent : Component
{
    [DataField]
    public HardwarePartSize Size = HardwarePartSize.Small;
}

/// <summary>
/// Thermal paper printer hardware module required for printing notes and tasks.
/// </summary>
[RegisterComponent]
public sealed partial class ComputerPrinterModuleComponent : Component
{
    [DataField]
    public HardwarePartSize Size = HardwarePartSize.Small;
}

/// <summary>
/// How an ID card reader hardware module handles cards presented to its computer.
/// </summary>
public enum ComputerCardReaderMode : byte
{
    /// <summary>Swipe-only scanner: reads a card presented to the computer without retaining it.</summary>
    Scanner,

    /// <summary>Card slot: physically holds an inserted ID card until ejected.</summary>
    Slot,
}

/// <summary>
/// ID card scanner / card slot hardware part. Any system that reads ID cards on a computer
/// (swiping, ID modification, camera / APC / atmos authorization) must go through this hardware.
/// </summary>
[RegisterComponent]
public sealed partial class ComputerIdCardSlotModuleComponent : Component
{
    public const string DefaultCardSlotId = "card_slot";

    [DataField]
    public HardwarePartSize Size = HardwarePartSize.Small;

    /// <summary>Scanner reads cards transiently; Slot holds one card in <see cref="CardSlotId"/> on this part.</summary>
    [DataField]
    public ComputerCardReaderMode Mode = ComputerCardReaderMode.Slot;

    /// <summary>Id of the item slot (on this part entity) that holds the card when <see cref="Mode"/> is Slot.</summary>
    [DataField]
    public string CardSlotId = DefaultCardSlotId;
}

[RegisterComponent]
public sealed partial class ComputerDiskSlotModuleComponent : Component
{
    [DataField]
    public HardwarePartSize Size = HardwarePartSize.Small;
}

/// <summary>
/// Attached to computer entities equipped with a physical data port jack,
/// allowing local terminal connection via diagnostic tools (such as the Hardware Debugging Terminal).
/// </summary>
[RegisterComponent]
public sealed partial class ComputerDataPortComponent : Component
{
    [DataField]
    public bool Enabled = true;

    [DataField]
    public string PortLabel = "JTAG-0";

    [DataField]
    public bool RequireMaintenancePanelOpen;
}
