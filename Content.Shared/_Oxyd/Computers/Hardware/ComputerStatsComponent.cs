using Content.Shared.DeviceLinking;
using Robust.Shared.Prototypes;

namespace Content.Shared._Oxyd.Computers.Hardware;

/// <summary>
/// Cached effective hardware capabilities derived exclusively from the physical
/// hardware item entities installed in the computer's slots/container.
/// </summary>
[RegisterComponent]
public sealed partial class ComputerStatsComponent : Component
{
    [DataField]
    public bool HasCpu;

    [DataField]
    public int CpuFrequencyMhz;

    [DataField]
    public int MaxConcurrentPrograms;

    [DataField]
    public float CpuCapacity;

    [DataField]
    public float UsedCpuUnits;

    [DataField]
    public bool HasRam;

    [DataField]
    public int RamMb;

    [DataField]
    public int UsedRamMb;

    [DataField]
    public bool HasHardDrive;

    [DataField]
    public EntityUid? PrimaryDriveUid;

    [DataField]
    public int StorageBytes;

    [DataField]
    public int UsedStorageBytes;

    [DataField]
    public bool HasNetworkCard;

    [DataField]
    public int NetworkBandwidthBps;

    [DataField]
    public int NetworkUploadBandwidthBps;

    [DataField]
    public bool HasBattery;

    [DataField]
    public float BatteryCharge;

    [DataField]
    public float BatteryMaxCharge;

    [DataField]
    public bool HasDataPort;

    /// <summary>
    /// Generic set of DeviceLink sink ports exposed by all installed peripheral hardware modules.
    /// Programs query this set via <see cref="HasModuleSink"/> instead of relying on hardcoded per-module flags.
    /// </summary>
    [DataField]
    public HashSet<ProtoId<SinkPortPrototype>> ModuleSinkPorts = new();

    public bool HasModuleSink(ProtoId<SinkPortPrototype> port) => ModuleSinkPorts.Contains(port);

    [DataField]
    public float CurrentCpuLoadPercent;

    [DataField]
    public bool IsBooted;

    [DataField]
    public string BootError = string.Empty;
}
