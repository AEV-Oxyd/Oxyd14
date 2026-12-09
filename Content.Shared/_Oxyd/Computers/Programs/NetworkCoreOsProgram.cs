using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Computers.Programs;

[Serializable, NetSerializable]
public enum NetworkCoreOsView : byte
{
    Core = 0,
    Apps = 1,
    System = 2,
    ActiveApp = 3
}

/// <summary>
/// Specialized boot operating system for <c>StationNetworkRouter</c> (the station network core).
/// Automatically provisions and incrementally updates crew/station/criminal records on online
/// Data Servers when players join or depart, while hosting Router Admin, Camera directory status,
/// and system tools.
/// </summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class NetworkCoreOsProgramComponent : Component
{
    [DataField]
    public NetworkCoreOsView CurrentTab = NetworkCoreOsView.Core;

    [DataField]
    public bool AutoSyncRecords = true;

    [DataField]
    public int AutoSyncCount;

    [DataField]
    public string LastSyncSummary = "Core online — awaiting station events.";

    [DataField]
    public bool DefaultAppsLaunched;

    [ViewVariables]
    public List<string> SyncLogs = new();

    [ViewVariables]
    public Dictionary<uint, string> ProvisionedRecordNames = new();

    [ViewVariables]
    public Dictionary<uint, string> ProvisionedSlotKeys = new();
}

[Serializable, NetSerializable]
public enum NetworkCoreOsAction : byte
{
    Refresh,
    SetTab,
    ToggleAutoSync,
    ForceSyncAllRecords,
    LaunchProgram,
    SwitchProgram,
    CloseProgram,
    ShutDown,
    SwipeAuth,
    LogoutAuth,
    SelectAcc,
    EjectDisk,
    InvokeDevicePort,
    RouterKillConnection,
    RouterBlacklistGuid,
    RouterUnblacklistGuid,
    RouterSetDns,
    RouterRemoveDns,
    RouterClearPackets,
    RouterSetNetworkConfig,
    RouterSetPeerPassword,
    RouterRemovePeerPassword
}

[Serializable, NetSerializable]
public sealed class NetworkCoreOsActionMessage : BoundUserInterfaceMessage
{
    public NetworkCoreOsAction Action { get; }
    public int TabIndex { get; }
    public string ExecutablePath { get; }
    public NetEntity? ProgramEntity { get; }
    public bool IsHostPort { get; }
    public string Command { get; }
    public string Argument { get; }

    public NetworkCoreOsActionMessage(
        NetworkCoreOsAction action,
        int tabIndex = 0,
        string executablePath = "",
        NetEntity? programEntity = null,
        bool isHostPort = false,
        string command = "",
        string argument = "")
    {
        Action = action;
        TabIndex = tabIndex;
        ExecutablePath = executablePath;
        ProgramEntity = programEntity;
        IsHostPort = isHostPort;
        Command = command;
        Argument = argument;
    }
}

[Serializable, NetSerializable]
public sealed class NetworkCoreOsUiState : BoundUserInterfaceState
{
    public string HostName { get; }
    public string DeviceGuid { get; }
    public NetworkCoreOsView CurrentTab { get; }
    public bool AutoSyncRecords { get; }
    public int AutoSyncCount { get; }
    public string LastSyncSummary { get; }
    public bool DataServerOnline { get; }
    public string DataServerSummary { get; }
    public int ConnectedDevicesCount { get; }
    public int ConnectedCamerasCount { get; }
    public int ActiveConnectionsCount { get; }
    public int BlacklistedCount { get; }
    public int RecordedPacketsCount { get; }
    public OsHardwareSummaryDto Hardware { get; }
    public List<string> SyncLogs { get; }
    public List<OsProgramEntryDto> InstalledExecutables { get; }
    public List<OsProgramEntryDto> RunningPrograms { get; }
    public NetEntity? ActiveChildProgram { get; }
    public List<MirroredDevicePortInfo> MirroredPorts { get; }
    public string? OsAuthLabel { get; }
    public string? InsertedDiskName { get; }
    public RouterUiState? RouterAdmin { get; }

    public NetworkCoreOsUiState(
        string hostName,
        string deviceGuid,
        NetworkCoreOsView currentTab,
        bool autoSyncRecords,
        int autoSyncCount,
        string lastSyncSummary,
        bool dataServerOnline,
        string dataServerSummary,
        int connectedDevicesCount,
        int connectedCamerasCount,
        int activeConnectionsCount,
        int blacklistedCount,
        int recordedPacketsCount,
        OsHardwareSummaryDto hardware,
        List<string> syncLogs,
        List<OsProgramEntryDto> installedExecutables,
        List<OsProgramEntryDto> runningPrograms,
        NetEntity? activeChildProgram,
        List<MirroredDevicePortInfo>? mirroredPorts = null,
        string? osAuthLabel = null,
        string? insertedDiskName = null,
        RouterUiState? routerAdmin = null)
    {
        HostName = hostName;
        DeviceGuid = deviceGuid;
        CurrentTab = currentTab;
        AutoSyncRecords = autoSyncRecords;
        AutoSyncCount = autoSyncCount;
        LastSyncSummary = lastSyncSummary;
        DataServerOnline = dataServerOnline;
        DataServerSummary = dataServerSummary;
        ConnectedDevicesCount = connectedDevicesCount;
        ConnectedCamerasCount = connectedCamerasCount;
        ActiveConnectionsCount = activeConnectionsCount;
        BlacklistedCount = blacklistedCount;
        RecordedPacketsCount = recordedPacketsCount;
        Hardware = hardware;
        SyncLogs = syncLogs;
        InstalledExecutables = installedExecutables;
        RunningPrograms = runningPrograms;
        ActiveChildProgram = activeChildProgram;
        MirroredPorts = mirroredPorts ?? new List<MirroredDevicePortInfo>();
        OsAuthLabel = osAuthLabel;
        InsertedDiskName = insertedDiskName;
        RouterAdmin = routerAdmin;
    }
}
