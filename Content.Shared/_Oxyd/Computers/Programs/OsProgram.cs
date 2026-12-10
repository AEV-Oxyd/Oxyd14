using Robust.Shared.GameStates;
using Robust.Shared.Serialization;
using Robust.Shared.Utility;

namespace Content.Shared._Oxyd.Computers.Programs;

[Serializable, NetSerializable]
public enum OsShellView : byte
{
    Home = 0,
    System = 1,
    ActiveApp = 2
}

[RegisterComponent, NetworkedComponent]
public sealed partial class OsProgramComponent : Component
{
    [DataField]
    public OsShellView CurrentView = OsShellView.Home;

    [DataField]
    public bool DefaultAppLaunched;
}

[Serializable, NetSerializable]
public sealed class OsProgramEntryDto
{
    public NetEntity? RunningEntity { get; }
    public string FilePath { get; }
    public string Name { get; }
    public string PrototypeId { get; }
    public SpriteSpecifier? Icon { get; }
    public int RamUsageMb { get; }
    public float CpuUsagePercent { get; }
    public bool IsRunning { get; }
    public bool IsBootProgram { get; }

    public OsProgramEntryDto(
        NetEntity? runningEntity,
        string filePath,
        string name,
        string prototypeId,
        SpriteSpecifier? icon,
        int ramUsageMb,
        float cpuUsagePercent,
        bool isRunning,
        bool isBootProgram)
    {
        RunningEntity = runningEntity;
        FilePath = filePath;
        Name = name;
        PrototypeId = prototypeId;
        Icon = icon;
        RamUsageMb = ramUsageMb;
        CpuUsagePercent = cpuUsagePercent;
        IsRunning = isRunning;
        IsBootProgram = isBootProgram;
    }
}

[Serializable, NetSerializable]
public sealed class OsHardwareComponentDto
{
    public string SlotName { get; }
    public string Category { get; }
    public string Name { get; }
    public string Details { get; }
    public string Status { get; }
    public bool IsHealthy { get; }

    public OsHardwareComponentDto(
        string slotName,
        string category,
        string name,
        string details,
        string status,
        bool isHealthy = true)
    {
        SlotName = slotName;
        Category = category;
        Name = name;
        Details = details;
        Status = status;
        IsHealthy = isHealthy;
    }
}

[Serializable, NetSerializable]
public sealed class OsHardwareSummaryDto
{
    public int CpuMhz { get; }
    public float CpuLoadPercent { get; }
    public int MaxPrograms { get; }
    public int RamUsedMb { get; }
    public int RamTotalMb { get; }
    public int StorageUsedBytes { get; }
    public int StorageTotalBytes { get; }
    public int BandwidthBps { get; }
    public int UploadBandwidthBps { get; }
    public bool HasNetworkCard { get; }
    public bool HasDataPort { get; }
    public bool HasDiskSlot { get; }
    public bool HasIdSlot { get; }
    public bool IsPowered { get; }
    public bool AllowRemoteControl { get; }
    public bool AllowDeviceLink { get; }
    public string DeviceGuid { get; }
    public string HostName { get; }
    public string StatusMessage { get; }
    public string? NetworkLabel { get; }
    public List<OsHardwareComponentDto> InstalledComponents { get; }
    public bool HasBattery { get; }
    public float BatteryCharge { get; }
    public float BatteryMaxCharge { get; }
    public bool HasInsertedIdCard { get; }
    public List<string> AvailableAccFiles { get; }
    public string? SelectedAccFile { get; }
    public string ConfiguredSsid { get; }
    public bool HasNetworkPassword { get; }
    public bool IsNetworkDisconnected { get; }
    public List<OsAvailableNetworkDto> AvailableNetworks { get; }

    public OsHardwareSummaryDto(
        int cpuMhz,
        float cpuLoadPercent,
        int maxPrograms,
        int ramUsedMb,
        int ramTotalMb,
        int storageUsedBytes,
        int storageTotalBytes,
        int bandwidthBps,
        int uploadBandwidthBps,
        bool hasNetworkCard,
        bool hasDataPort,
        bool hasDiskSlot,
        bool hasIdSlot,
        bool isPowered,
        bool allowRemoteControl,
        bool allowDeviceLink,
        string deviceGuid,
        string hostName,
        string statusMessage,
        string? networkLabel = null,
        List<OsHardwareComponentDto>? installedComponents = null,
        bool hasBattery = false,
        float batteryCharge = 0f,
        float batteryMaxCharge = 0f,
        bool hasInsertedIdCard = false,
        List<string>? availableAccFiles = null,
        string? selectedAccFile = null,
        string configuredSsid = "",
        bool hasNetworkPassword = false,
        List<OsAvailableNetworkDto>? availableNetworks = null,
        bool isNetworkDisconnected = false)
    {
        CpuMhz = cpuMhz;
        CpuLoadPercent = cpuLoadPercent;
        MaxPrograms = maxPrograms;
        RamUsedMb = ramUsedMb;
        RamTotalMb = ramTotalMb;
        StorageUsedBytes = storageUsedBytes;
        StorageTotalBytes = storageTotalBytes;
        BandwidthBps = bandwidthBps;
        UploadBandwidthBps = uploadBandwidthBps;
        HasNetworkCard = hasNetworkCard;
        HasDataPort = hasDataPort;
        HasDiskSlot = hasDiskSlot;
        HasIdSlot = hasIdSlot;
        IsPowered = isPowered;
        AllowRemoteControl = allowRemoteControl;
        AllowDeviceLink = allowDeviceLink;
        DeviceGuid = deviceGuid;
        HostName = hostName;
        StatusMessage = statusMessage;
        NetworkLabel = networkLabel;
        InstalledComponents = installedComponents ?? new List<OsHardwareComponentDto>();
        HasBattery = hasBattery;
        BatteryCharge = batteryCharge;
        BatteryMaxCharge = batteryMaxCharge;
        HasInsertedIdCard = hasInsertedIdCard;
        AvailableAccFiles = availableAccFiles ?? new List<string>();
        SelectedAccFile = selectedAccFile;
        ConfiguredSsid = configuredSsid;
        HasNetworkPassword = hasNetworkPassword;
        IsNetworkDisconnected = isNetworkDisconnected;
        AvailableNetworks = availableNetworks ?? new List<OsAvailableNetworkDto>();
    }
}

[Serializable, NetSerializable]
public sealed class OsAvailableNetworkDto
{
    public string NetworkId { get; }
    public bool RequiresPassword { get; }
    public bool IsConnected { get; }

    public OsAvailableNetworkDto(string networkId, bool requiresPassword, bool isConnected)
    {
        NetworkId = networkId;
        RequiresPassword = requiresPassword;
        IsConnected = isConnected;
    }
}

[Serializable, NetSerializable]
public sealed class OsUiState : BoundUserInterfaceState
{
    public string HostTitle { get; }
    public string HostSubtitle { get; }
    public string BorderColor { get; }
    public string? OwnerName { get; }
    public string? OwnerJob { get; }
    public string? InsertedDiskName { get; }
    public bool FlashlightOn { get; }
    public OsShellView CurrentView { get; }
    public NetEntity? ActiveChildProgram { get; }
    public List<OsProgramEntryDto> InstalledExecutables { get; }
    public List<OsProgramEntryDto> RunningPrograms { get; }
    public List<MirroredDevicePortInfo> DevicePorts { get; }
    public OsHardwareSummaryDto Hardware { get; }
    public string? OsAuthLabel { get; }
    public bool IsDataServer { get; }
    public bool DataServerAutoSyncRecords { get; }

    public OsUiState(
        string hostTitle,
        string hostSubtitle,
        string borderColor,
        string? ownerName,
        string? ownerJob,
        string? insertedDiskName,
        bool flashlightOn,
        OsShellView currentView,
        NetEntity? activeChildProgram,
        List<OsProgramEntryDto> installedExecutables,
        List<OsProgramEntryDto> runningPrograms,
        List<MirroredDevicePortInfo> devicePorts,
        OsHardwareSummaryDto hardware,
        string? osAuthLabel = null,
        bool isDataServer = false,
        bool dataServerAutoSyncRecords = true)
    {
        HostTitle = hostTitle;
        HostSubtitle = hostSubtitle;
        BorderColor = borderColor;
        OwnerName = ownerName;
        OwnerJob = ownerJob;
        InsertedDiskName = insertedDiskName;
        FlashlightOn = flashlightOn;
        CurrentView = currentView;
        ActiveChildProgram = activeChildProgram;
        InstalledExecutables = installedExecutables;
        RunningPrograms = runningPrograms;
        DevicePorts = devicePorts;
        Hardware = hardware;
        OsAuthLabel = osAuthLabel;
        IsDataServer = isDataServer;
        DataServerAutoSyncRecords = dataServerAutoSyncRecords;
    }
}

[Serializable, NetSerializable]
public sealed class OsSetViewMessage : BoundUserInterfaceMessage
{
    public OsShellView View { get; }

    public OsSetViewMessage(OsShellView view)
    {
        View = view;
    }
}

[Serializable, NetSerializable]
public sealed class OsLaunchProgramMessage : BoundUserInterfaceMessage
{
    public string ExecutablePath { get; }

    public OsLaunchProgramMessage(string executablePath)
    {
        ExecutablePath = executablePath;
    }
}

[Serializable, NetSerializable]
public sealed class OsSwitchProgramMessage : BoundUserInterfaceMessage
{
    public NetEntity ProgramEntity { get; }

    public OsSwitchProgramMessage(NetEntity programEntity)
    {
        ProgramEntity = programEntity;
    }
}

[Serializable, NetSerializable]
public sealed class OsCloseProgramMessage : BoundUserInterfaceMessage
{
    public NetEntity ProgramEntity { get; }

    public OsCloseProgramMessage(NetEntity programEntity)
    {
        ProgramEntity = programEntity;
    }
}

[Serializable, NetSerializable]
public sealed class OsHardwareActionMessage : BoundUserInterfaceMessage
{
    public string Action { get; }
    public string Argument { get; }

    public OsHardwareActionMessage(string action, string argument = "")
    {
        Action = action;
        Argument = argument;
    }
}

[Serializable, NetSerializable]
public sealed class OsInvokeDevicePortMessage : BoundUserInterfaceMessage
{
    public string PortId { get; }
    public bool IsHostPort { get; }
    public string Command { get; }
    public string Argument { get; }

    public OsInvokeDevicePortMessage(string portId, bool isHostPort, string command = "", string argument = "")
    {
        PortId = portId;
        IsHostPort = isHostPort;
        Command = command;
        Argument = argument;
    }
}

[Serializable, NetSerializable]
public sealed class OsShutDownMessage : BoundUserInterfaceMessage
{
}

[Serializable, NetSerializable]
public sealed class OsLogoutAuthMessage : BoundUserInterfaceMessage
{
}

[Serializable, NetSerializable]
public sealed class OsSwipeAuthMessage : BoundUserInterfaceMessage
{
}

[Serializable, NetSerializable]
public sealed class OsSetNetworkMessage : BoundUserInterfaceMessage
{
    public string Ssid { get; }
    public string Password { get; }

    public OsSetNetworkMessage(string ssid, string password = "")
    {
        Ssid = ssid;
        Password = password;
    }
}

[Serializable, NetSerializable]
public sealed class OsDisconnectNetworkMessage : BoundUserInterfaceMessage
{
}
